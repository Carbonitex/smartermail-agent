using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using SmarterMailAgent.Auth;
using SmarterMailAgent.Llm;
using SmarterMailAgent.Llm.Artifacts;
using SmarterMailAgent.Mcp;
using SmarterMailAgent.Profiles;
using SmarterMailAgent.Server;
using SmarterMailAgent.Storage;
using SmarterMailAgent.Tasks.Approvals;
using SmarterMailAgent.Tasks.Triggers;

namespace SmarterMailAgent.Tasks;

/// <summary>
/// Runs one scheduled task, start to finish: open its definition, borrow its delegated accounts from
/// the profile, run the tool loop under the task's gate, seal the transcript to the profile's public
/// key, optionally mail the report, and record the outcome. Logs task id, outcome and counts only —
/// never prompts, tool arguments, results or accounts.
/// </summary>
public sealed class TaskRunner(
    TaskStore tasks,
    ProfileStore profiles,
    ProfileRegistry registry,
    AccountRestorer restorer,
    ToolCatalog catalog,
    ToolDispatcher dispatcher,
    AgentLoop loop,
    ServerOptions options,
    IServiceProvider services,
    ILogger<TaskRunner> logger)
{
    /// <summary>Consecutive failures that pause a task.</summary>
    public const int PauseAfterFailures = 3;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public sealed record Transcript(
        int Version, string TaskName, string Prompt, string Model, bool DryRun, DateTimeOffset StartedAt,
        string Stop, string? Final, IReadOnlyList<AgentLoop.Step> Steps, string? Error, bool Emailed, string? Note = null);

    /// <summary>Starts a run row and runs it. <paramref name="runId"/> is the row the caller already reported.</summary>
    /// <param name="seed">A condition task's probe evidence: the run's first tool result (never prompt text).</param>
    public async Task RunAsync(TaskRow task, string runId, string trigger, bool dryRun, CancellationToken stopping, TriggerSeed? seed = null)
    {
        var started = DateTimeOffset.UtcNow;
        // Looked up before this run's own row exists; test runs never count as "the previous run".
        var (lastOk, latest) = tasks.PreviousRuns(task.Id, runId);
        tasks.StartRun(new TaskRunRow(runId, task.Id, task.ProfileId, started.ToUnixTimeMilliseconds(), null, "running",
            dryRun, trigger, null, 0, 0, null, null, null, false));

        string status = "failed", code = "ERROR";
        AgentLoop.Result? result = null;
        TaskDefinition? definition = null;
        ProfileRow? profile = null;
        var emailed = false;
        ApprovalQueue? approvals = null;
        ToolGate? gate = null;
        string? note = null;
        long? noteSetAt = null;
        var proposalsRecorded = false;

        try
        {
            (definition, profile, var failure) = Open(task);
            if (failure is not null)
            {
                code = failure;
                return;
            }

            var runtime = registry.AcquireTask(task.ProfileId);
            try
            {
                // The key first: without one there is no point rotating any account's token.
                var key = OpenLlmKey(profile!);
                if (key is null)
                {
                    code = "NO_TASK_KEY";
                    return;
                }

                var (accounts, accountFailure) = await AccountsAsync(runtime, definition!, stopping);
                if (accountFailure is not null)
                {
                    code = accountFailure;
                    return;
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                timeout.CancelAfter(options.TaskTimeout);

                approvals = services.GetRequiredService<ApprovalQueue>();
                ArgumentNullException.ThrowIfNull(definition);
                gate = approvals.GateFor(definition, profile!, task.Id, runId, dryRun);
                var context = new TaskToolContext(accounts, runtime, gate);
                var zone = TaskDefinition.TryParseSchedule(definition.Cron, definition.TimeZone, out _, out var z) ? z : TimeZoneInfo.Utc;
                if (definition.Trigger is not null)
                    zone = TriggerSchedule.ZoneOf(definition.TimeZone);
                var prompt = TaskPrompt.Build(definition.Name, accounts, definition.AllowedWrites, definition.MaxWrites, dryRun,
                    DateTimeOffset.UtcNow, zone, new TaskPrompt.History(
                        lastOk is null ? null : DateTimeOffset.FromUnixTimeMilliseconds(lastOk.StartedAt),
                        latest is not null && latest.Status != "ok" && (lastOk is null || latest.StartedAt > lastOk.StartedAt)
                            ? DateTimeOffset.FromUnixTimeMilliseconds(latest.StartedAt) : null), gate.ApprovalWrites);
                if (seed is not null)
                    prompt += "\n" + TriggerPrompt.Section(seed);

                // The owner's note for the next run: every run sees it, a real run that completes uses it up.
                (note, noteSetAt) = OpenNote(task);
                var tail = string.Join("\n\n", new[]
                {
                    note is null ? null : TaskPrompt.Note(note, DateTimeOffset.FromUnixTimeMilliseconds(noteSetAt!.Value), zone),
                    TaskPrompt.Instructions(OpenInstructions(profile!, task.Id)),
                }.Where(s => s is not null));

                result = await loop.RunAsync(key, definition.Model, prompt, definition.Prompt,
                    ApprovalNote.Inject(ToolsFor(accounts, gate.AllowedWrites), gate.ApprovalWrites),
                    async (name, arguments, ct) =>
                    {
                        var outcome = await dispatcher.DispatchAsync(context, name, arguments, services, ct);
                        return new AgentLoop.ToolResult(ToolInvoker.Flatten(outcome.Result),
                            outcome.Status != ToolDispatcher.Status.Ok || (outcome.Result.IsError ?? false), outcome.Account, outcome.Simulated,
                            outcome.ProposalId);
                    },
                    options.TaskMaxToolRounds, timeout.Token, sessionId: $"sma-task-run-{runId}",
                    analysis: options.TaskAnalysisModel is { } analysisModel ? new ArtifactAnalysis(analysisModel) : null,
                    seed: seed?.ToLoopSeed(), promptTail: tail.Length == 0 ? null : tail);

                (status, code) = result.Stop switch
                {
                    "completed" => ("ok", "ok"),
                    "max_rounds" or "length" or "content_filter" => ("ok", result.Stop.ToUpperInvariant()),
                    _ => ("failed", result.ErrorCode ?? "ERROR"),
                };

                if (status == "ok" && !dryRun && noteSetAt is { } usedAt && tasks.ConsumeNote(task.Id, usedAt))
                    logger.LogInformation("Task {Task}: the note for this run was used and cleared.", task.Id);

                var approvalFooter = approvals.Finish(runId, gate, zone);
                proposalsRecorded = true;
                if (status == "ok" && !dryRun && definition.EmailAccountId is { } emailId &&
                    accounts.FirstOrDefault(a => a.Id == emailId) is { } mailbox)
                {
                    emailed = await EmailAsync(mailbox, definition.Name, ApprovalPrompt.WithFooter(result.Final, approvalFooter), stopping);
                }

                tasks.FinishRun(runId, status, status == "ok" ? (code == "ok" ? null : code) : code, result.ToolCalls, gate.Writes,
                    result.PromptTokens, result.CompletionTokens,
                    SealTranscript(profile!, runId, definition, dryRun, started, result, emailed, note));
                return;
            }
            finally
            {
                await runtime.ReleaseTaskAsync();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
        {
            logger.LogError(ex, "Task {Task} run failed unexpectedly.", task.Id);
            code = "ERROR";
        }
        finally
        {
            // A run that threw after proposing still says how many proposals it made.
            if (!proposalsRecorded && approvals is not null && gate is not null)
            {
                try
                {
                    approvals.Record(runId, gate);
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Task {Task}: could not record the run's proposals.", task.Id);
                }
            }

            if (result is null)
            {
                var transcript = profile is not null && definition is not null
                    ? SealTranscript(profile, runId, definition, dryRun, started,
                        new AgentLoop.Result("error", null, [new AgentLoop.Step("notice", Explain(code))], 0, 0, 0, code, Explain(code)),
                        false)
                    : null;
                tasks.FinishRun(runId, "failed", code, 0, 0, null, null, transcript);
            }

            if (trigger is "schedule" or "condition")
                tasks.RecordOutcome(task.Id, status == "ok", status == "ok" ? "ok" : code, PauseAfterFailures);
            tasks.Prune(task.Id, options.TaskRunRetention);

            logger.LogInformation(
                "Task {Task} {Trigger}{Dry} run finished: {Status} ({Code}), {Calls} tool call(s), {PromptTokens} prompt token(s), {CachedTokens} cached, {Seconds}s.",
                task.Id, trigger, dryRun ? " test" : "", status, code, result?.ToolCalls ?? 0,
                result?.PromptTokens ?? 0, result?.CachedTokens ?? 0,
                (int)(DateTimeOffset.UtcNow - started).TotalSeconds);
        }
    }

    private (TaskDefinition?, ProfileRow?, string?) Open(TaskRow task)
    {
        if (registry.ServerSealer is not { } sealer)
            return (null, null, "TASKS_DISABLED");
        var profile = profiles.GetProfile(task.ProfileId);
        if (profile is null)
            return (null, null, "PROFILE_GONE");
        if (!options.AllowsTasks(profile))
            return (null, profile, TaskInviteStore.NotInvitedCode);
        var definition = TaskDefinition.Open(sealer, task.ProfileId, task.Id, task.Definition);
        return definition is null ? (null, profile, "DEFINITION_UNREADABLE") : (definition, profile, null);
    }

    /// <summary>The task's accounts, live: borrowed from an unlocked browser session, or restored from their server-sealed rows.</summary>
    private async Task<(IReadOnlyList<Account>, string?)> AccountsAsync(ProfileRuntime runtime, TaskDefinition definition, CancellationToken ct)
    {
        var wanted = definition.AccountIds.ToHashSet(StringComparer.Ordinal);
        var live = runtime.Accounts.Accounts.Where(a => wanted.Contains(a.Id)).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        if (live.Count < wanted.Count)
            await runtime.RestoreAsync(restorer, SessionStore.MaxAccounts, ct, wanted.Except(live).ToHashSet(StringComparer.Ordinal));

        var accounts = new List<Account>();
        foreach (var id in definition.AccountIds)
        {
            var row = runtime.Row(id);
            if (row is null)
                return ([], "ACCOUNT_REMOVED");
            if (row.Seal != ProfileStore.SealServer)
                return ([], "ACCOUNT_NOT_DELEGATED");
            if (row.State == "rejected")
                return ([], "NEEDS_SIGN_IN");
            if (row.Entry is null)
                return ([], "ACCOUNT_UNREADABLE");
            if (runtime.Accounts.FindById(id) is not { } account)
                return ([], "ACCOUNT_UNAVAILABLE");
            accounts.Add(account);
        }

        return (accounts, null);
    }

    private string? OpenLlmKey(ProfileRow profile)
    {
        if (profile.TaskLlmKey is null || registry.ServerSealer is not { } sealer)
            return null;
        var plaintext = sealer.OpenString(profile.TaskLlmKey, ProfileCrypto.TaskLlmKeyLabel, profile.Id);
        return plaintext is null ? null : Encoding.UTF8.GetString(plaintext);
    }

    /// <summary>
    /// The profile's standing instructions for tasks, or null. An unreadable copy (another DATA_KEY) is
    /// left out rather than failing the run: they only shape the report.
    /// </summary>
    private string? OpenInstructions(ProfileRow profile, string taskId)
    {
        if (profile.TaskInstructions is null || registry.ServerSealer is not { } sealer)
            return null;
        var plaintext = sealer.OpenString(profile.TaskInstructions, ProfileCrypto.TaskInstructionsLabel, profile.Id);
        if (plaintext is null)
        {
            logger.LogWarning("Task {Task}: the profile's task instructions could not be opened; running without them.", taskId);
            return null;
        }
        return Encoding.UTF8.GetString(plaintext);
    }

    /// <summary>
    /// The task's note for its next run and when it was set, or (null, null). An unreadable note (another
    /// DATA_KEY) is left out and left in place, like the standing instructions.
    /// </summary>
    private (string?, long?) OpenNote(TaskRow task)
    {
        var (sealedNote, setAt) = tasks.Note(task.Id);
        if (sealedNote is null || setAt is null || registry.ServerSealer is not { } sealer)
            return (null, null);
        var plaintext = sealer.OpenString(sealedNote, ProfileCrypto.TaskNoteLabel, NoteContext(task.ProfileId, task.Id));
        if (plaintext is null)
        {
            logger.LogWarning("Task {Task}: its note for this run could not be opened; running without it.", task.Id);
            return (null, null);
        }
        return (Encoding.UTF8.GetString(plaintext), setAt);
    }

    /// <summary>The row context a task's note is sealed with.</summary>
    public static string NoteContext(string profileId, string taskId) => $"{profileId}|{taskId}";

    /// <summary>The function list the model sees: every read the accounts allow, plus the allowlisted writes.</summary>
    private JsonArray ToolsFor(IReadOnlyList<Account> accounts, IReadOnlySet<string> allowedWrites)
    {
        var tools = new JsonArray();
        foreach (var tool in catalog.List(accounts).Where(t => !t.Write || allowedWrites.Contains(t.Name)))
        {
            tools.Add(new JsonObject
            {
                ["type"] = "function",
                ["function"] = new JsonObject
                {
                    ["name"] = tool.Name,
                    ["description"] = tool.Description.Length > 1024 ? tool.Description[..1024] : tool.Description,
                    ["parameters"] = tool.InputSchema.DeepClone(),
                },
            });
        }
        return tools;
    }

    /// <summary>
    /// The report, mailed by the server (not the model) from the delivery account to its own address.
    /// Goes through the dispatcher on a one-account context, so read-only and role rules still apply.
    /// </summary>
    private async Task<bool> EmailAsync(Account mailbox, string taskName, string? report, CancellationToken ct)
    {
        var body = $"{(string.IsNullOrWhiteSpace(report) ? "(The task finished without a report.)" : report)}\n\n" +
                   $"-- \nScheduled task \"{taskName}\", SmarterMail Agent.";
        var arguments = new Dictionary<string, JsonElement>
        {
            ["to"] = JsonSerializer.SerializeToElement(mailbox.EmailAddress),
            ["subject"] = JsonSerializer.SerializeToElement($"[SmarterMail Agent] {taskName}"),
            ["body"] = JsonSerializer.SerializeToElement(body),
            ["cc"] = JsonSerializer.SerializeToElement(""),
            ["bcc"] = JsonSerializer.SerializeToElement(""),
        };

        var outcome = await dispatcher.DispatchAsync(new TaskToolContext([mailbox], null, null), "send_email", arguments, services, ct);
        var ok = outcome.Status == ToolDispatcher.Status.Ok && !(outcome.Result.IsError ?? false) &&
                 !ToolInvoker.PayloadIndicatesFailure(ToolInvoker.Flatten(outcome.Result));
        if (!ok)
            logger.LogWarning("A task report could not be emailed ({Status}).", outcome.Status);
        return ok;
    }

    private static string SealTranscript(
        ProfileRow profile, string runId, TaskDefinition definition, bool dryRun, DateTimeOffset started, AgentLoop.Result result, bool emailed,
        string? note = null)
    {
        var transcript = new Transcript(1, definition.Name, definition.Prompt, definition.Model, dryRun, started,
            result.Stop, result.Final, result.Steps, result.ErrorMessage, emailed, note);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(transcript, Json);
        if (plaintext.Length > 256 * 1024)
        {
            // Keep the report; drop tool output until it fits.
            transcript = transcript with
            {
                Steps = transcript.Steps.Select(s => s with { Content = s.Kind == "tool" ? AgentLoop.Clamp(s.Content ?? "", 500) : s.Content }).ToList(),
            };
            plaintext = JsonSerializer.SerializeToUtf8Bytes(transcript, Json);
        }
        return ProfileCrypto.SealToPublicKey(plaintext, profile.PublicKey, RunContext(profile.Id, runId));
    }

    /// <summary>The associated data a run transcript is sealed with; the browser opens it with the same.</summary>
    public static string RunContext(string profileId, string runId) => $"task-run|{profileId}|{runId}";

    public static string Explain(string code) => code switch
    {
        "NO_TASK_KEY" => "No OpenRouter key is saved for scheduled tasks (Profile menu).",
        "NEEDS_SIGN_IN" => "SmarterMail no longer accepts the saved sign-in for one of the task's accounts. Sign in to it again.",
        "ACCOUNT_REMOVED" => "One of the task's accounts was removed from the profile.",
        "ACCOUNT_NOT_DELEGATED" => "One of the task's accounts no longer allows scheduled tasks.",
        "ACCOUNT_UNAVAILABLE" => "One of the task's mail servers did not answer.",
        "ACCOUNT_UNREADABLE" => "One of the task's accounts could not be opened with this server's key (DATA_KEY changed?).",
        "TASKS_DISABLED" => "Scheduled tasks are switched off on this server.",
        TaskInviteStore.NotInvitedCode => "This profile no longer has access to scheduled tasks on this server (they are by invitation).",
        "DEFINITION_UNREADABLE" => "The task could not be opened with this server's key (DATA_KEY changed?).",
        "LLM_KEY_REJECTED" => "OpenRouter rejected the key saved for scheduled tasks.",
        "NO_CREDITS" => "The OpenRouter account for scheduled tasks is out of credits.",
        "TIMEOUT" => "The run hit its time limit.",
        _ => TriggerCodes.Explain(code) ?? "The run failed.",
    };
}

/// <summary>A task run as a tool context: its own accounts only, lazy refresh, and its gate.</summary>
public sealed class TaskToolContext(IReadOnlyList<Account> accounts, ProfileRuntime? runtime, ToolGate? gate) : IToolContext
{
    public IReadOnlyList<Account> Accounts => accounts;
    public bool RefreshesLazily => true;
    public ToolGate? Gate => gate;

    public Task OnRejectedAsync(Account account) =>
        runtime?.MarkRejectedAsync(account) ?? Task.CompletedTask;
}
