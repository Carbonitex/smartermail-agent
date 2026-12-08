/**
 * task-tools.test.mjs — the chat's scheduled-task tools (js/task-tools.js) against a fake api: what the
 * model sees, which calls change anything, and that a note is saved only as the user left it on the card.
 */

import { test } from 'node:test';
import assert from 'node:assert/strict';
import {
  TASK_TOOLS, TASK_TOOL_NAMES, TASK_PROMPT_LINES, createTaskTools, isTaskToolWrite, cleanNote, MAX_NOTE
} from '../../js/task-tools.js';
import { buildSystemPrompt, toolsToOpenAI } from '../../js/llm.js';

const TASKS = [
  {
    id: 't1', enabled: true, status: 'ok', nextRunAt: '2026-12-09T13:00:00Z', lastRunAt: '2026-12-08T13:00:00Z',
    definition: {
      name: 'Follow-ups', prompt: 'Remind people who have not answered.', cron: '0 7 * * *', timeZone: 'America/Chicago',
      accountIds: ['a1'], allowedWrites: ['send_email', 'move_emails'], approvals: { writes: ['send_email'] }, emailAccountId: 'a1'
    },
    note: null
  },
  {
    id: 't2', enabled: true, status: 'ok', nextRunAt: null, lastRunAt: null,
    definition: { name: 'Disk alert', prompt: '', cron: '', timeZone: 'UTC', accountIds: ['a2'], allowedWrites: [], trigger: { everyMinutes: 15, action: 'alert' } },
    note: { text: 'old note', setAt: '2026-12-08T10:00:00Z' }
  }
];

function fakeApi(overrides = {}) {
  const calls = [];
  const api = {
    calls,
    tasks: async () => ({ tasks: structuredClone(TASKS), unread: 1, pending: 1 }),
    taskRuns: async (taskId) => [
      { id: 'r1', taskId: 't1', startedAt: '2026-12-08T13:00:00Z', status: 'ok', trigger: 'schedule', dryRun: false, toolCalls: 3, writes: 0 }
    ].filter((r) => !taskId || r.taskId === taskId),
    taskRun: async (id) => ({ id, transcript: 'sealed' }),
    proposals: async () => [{ id: 'p1', taskId: 't1', runId: 'r1', status: 'pending', needsPasskey: true, createdAt: 'x', expiresAt: 'y', display: 'sealed' }],
    pauseTask: async (id) => { calls.push(['pause', id]); return {}; },
    skipTaskRun: async (id) => { calls.push(['skip', id]); return { skipped: '2026-12-09T13:00:00Z', task: { nextRunAt: '2026-12-10T13:00:00Z' } }; },
    setTaskNote: async (id, text) => { calls.push(['note', id, text]); return { note: text ? { text } : null }; },
    denyProposal: async (id) => { calls.push(['deny', id]); },
    denyRunProposals: async (id) => { calls.push(['denyRun', id]); return { denied: 2 }; },
    ...overrides
  };
  return api;
}

function tools({ api = fakeApi(), confirm = async () => ({ outcome: 'cancel' }), locked = false } = {}) {
  let changed = 0;
  const confirms = [];
  const handlers = createTaskTools({
    api,
    openTranscript: async () => { if (locked) throw new Error('locked'); return { final: 'Will follow up with Dana tomorrow.', note: null }; },
    openProposal: async () => { if (locked) throw new Error('locked'); return { tool: 'send_email', accountLogin: 'me@example.com', argsJson: '{"to":"dana@example.com"}', note: 'No answer in 3 days', taskName: 'Follow-ups' }; },
    confirmNote: async (info) => { confirms.push(info); return confirm(info); },
    onChange: () => { changed++; },
    formatTime: (v) => `T(${v})`
  });
  return { handlers, api, confirms, changed: () => changed };
}

const parse = (r) => JSON.parse(r.content);

test('the tool set: names, write flags, and nothing that creates, edits, resumes or approves', () => {
  assert.deepEqual([...TASK_TOOL_NAMES], [
    'scheduled_tasks_list', 'scheduled_task_results', 'scheduled_task_approvals',
    'scheduled_task_pause', 'scheduled_task_skip_next_run', 'scheduled_task_deny_approval', 'scheduled_task_set_note'
  ]);
  assert.deepEqual(TASK_TOOLS.filter((t) => !t.write).map((t) => t.name),
    ['scheduled_tasks_list', 'scheduled_task_results', 'scheduled_task_approvals']);
  for (const name of TASK_TOOL_NAMES) assert.doesNotMatch(name, /create|update|edit|resume|enable|approve_|delete/);
  assert.equal(isTaskToolWrite('scheduled_task_pause'), true);
  assert.equal(isTaskToolWrite('scheduled_tasks_list'), false);
  assert.equal(isTaskToolWrite('get_emails'), undefined);
  // Every one survives toolsToOpenAI and keeps its schema.
  const sent = toolsToOpenAI(TASK_TOOLS);
  assert.equal(sent.length, TASK_TOOLS.length);
  assert.deepEqual(sent.find((t) => t.function.name === 'scheduled_task_set_note').function.parameters.required, ['taskId', 'note']);
  // Handlers exist for exactly these names.
  assert.deepEqual(Object.keys(tools().handlers).sort(), [...TASK_TOOL_NAMES].sort());
});

test('the prompt section appears only when the tools are offered', () => {
  const s = { username: 'me', emailAddress: 'me@example.com', baseUrl: 'https://mail.example.com', readOnly: false };
  assert.doesNotMatch(buildSystemPrompt(s), /# Scheduled tasks/);
  const on = buildSystemPrompt(s, { scheduledTasks: true });
  assert.match(on, /# Scheduled tasks/);
  for (const line of TASK_PROMPT_LINES) assert.ok(on.includes(line));
  assert.match(on, /not the SmarterMail Tasks/);
});

test('list: prompt, schedule, next run, changes split by approval, the note', async () => {
  const { handlers } = tools();
  const r = parse(await handlers.scheduled_tasks_list({}));
  assert.equal(r.waitingForApproval, 1);
  const [a, b] = r.tasks;
  assert.equal(a.name, 'Follow-ups');
  assert.equal(a.prompt, 'Remind people who have not answered.');
  assert.deepEqual(a.schedule, { cron: '0 7 * * *' });
  assert.equal(a.nextRun, 'T(2026-12-09T13:00:00Z)');
  assert.deepEqual(a.changesItMakes, ['move_emails']);
  assert.deepEqual(a.changesItProposes, ['send_email']);
  assert.equal(a.emailsItsReport, true);
  assert.equal(a.noteForNextRun, null);
  assert.deepEqual(b.schedule, { condition: true, checkEveryMinutes: 15, action: 'email an alert' });
  assert.deepEqual(b.noteForNextRun, { text: 'old note', setAt: 'T(2026-12-08T10:00:00Z)' });
});

test('results carry the report; a locked profile says so instead of failing', async () => {
  let r = parse(await tools().handlers.scheduled_task_results({ taskId: 'Follow-ups' }));
  assert.equal(r.runs[0].report, 'Will follow up with Dana tomorrow.');
  assert.equal(r.runs[0].task, 'Follow-ups');
  r = parse(await tools({ locked: true }).handlers.scheduled_task_results({}));
  assert.equal(r.runs[0].report, null);
  assert.match(r.reports, /unlock/);
  const bad = await tools().handlers.scheduled_task_results({ taskId: 'nope' });
  assert.equal(bad.isError, true);
  assert.match(bad.content, /t1 \("Follow-ups"\)/);
});

test('approvals: the exact arguments, and no way to approve', async () => {
  const r = parse(await tools().handlers.scheduled_task_approvals({}));
  assert.deepEqual(r.waiting[0], {
    proposalId: 'p1', runId: 'r1', task: 'Follow-ups', tool: 'send_email', account: 'me@example.com',
    arguments: { to: 'dana@example.com' }, runNote: 'No answer in 3 days', needsPasskey: true, created: 'T(x)', expires: 'T(y)'
  });
});

test('pause, skip and deny call the server and report back', async () => {
  const t = tools();
  assert.equal(parse(await t.handlers.scheduled_task_pause({ taskId: 't1' })).paused, true);
  const skip = parse(await t.handlers.scheduled_task_skip_next_run({ taskId: 'follow-ups' }));   // name, any case
  assert.equal(skip.skippedRun, 'T(2026-12-09T13:00:00Z)');
  assert.equal(skip.nextRun, 'T(2026-12-10T13:00:00Z)');
  assert.equal(parse(await t.handlers.scheduled_task_deny_approval({ proposalId: 'p1' })).denied, 1);
  assert.equal(parse(await t.handlers.scheduled_task_deny_approval({ runId: 'r1' })).denied, 2);
  assert.equal((await t.handlers.scheduled_task_deny_approval({})).isError, true);
  assert.deepEqual(t.api.calls, [['pause', 't1'], ['skip', 't1'], ['deny', 'p1'], ['denyRun', 'r1']]);
  assert.equal(t.changed(), 4);
});

test('a server refusal comes back as the tool error', async () => {
  const api = fakeApi({ skipTaskRun: async () => { const e = new Error('409'); e.body = { error: 'Only an enabled task on a schedule has a next run to skip.' }; throw e; } });
  const r = await tools({ api }).handlers.scheduled_task_skip_next_run({ taskId: 't2' });
  assert.equal(r.isError, true);
  assert.match(r.content, /next run to skip/);
});

test('a note is saved only from the card, as the user left it', async () => {
  // Cancelled: nothing saved, the model is told not to retry.
  let t = tools();
  let r = await t.handlers.scheduled_task_set_note({ taskId: 't1', note: 'Skip Dana.' });
  assert.equal(r.isError, true);
  assert.match(r.content, /did not save/);
  assert.deepEqual(t.api.calls, []);
  assert.equal(t.confirms[0].text, 'Skip Dana.');
  assert.equal(t.confirms[0].task.id, 't1');
  assert.equal(t.confirms[0].current, null);

  // Edited on the card: the edited text is saved, and the model hears it.
  t = tools({ confirm: async () => ({ outcome: 'save', text: ' Leave out the follow-up with Dana; she replied by phone.\r\n' }) });
  r = parse(await t.handlers.scheduled_task_set_note({ taskId: 't1', note: 'Skip Dana.' }));
  assert.deepEqual(t.api.calls, [['note', 't1', 'Leave out the follow-up with Dana; she replied by phone.']]);
  assert.equal(r.editedByUser, true);
  assert.equal(r.note, 'Leave out the follow-up with Dana; she replied by phone.');
  assert.match(r.appliesTo, /T\(2026-12-09T13:00:00Z\)/);

  // Replacing an existing note shows it on the card.
  t = tools({ confirm: async () => ({ outcome: 'save', text: 'new' }) });
  await t.handlers.scheduled_task_set_note({ taskId: 't2', note: 'new' });
  assert.equal(t.confirms[0].current, 'old note');

  // A draft longer than the cap is cut for the card.
  t = tools();
  await t.handlers.scheduled_task_set_note({ taskId: 't1', note: 'x'.repeat(MAX_NOTE + 50) });
  assert.equal(t.confirms[0].text.length, MAX_NOTE);
});

test('an empty note clears without a card; nothing to clear is a no-op', async () => {
  let t = tools();
  let r = parse(await t.handlers.scheduled_task_set_note({ taskId: 't2', note: '  ' }));
  assert.equal(r.note, null);
  assert.deepEqual(t.api.calls, [['note', 't2', null]]);
  assert.equal(t.confirms.length, 0);
  t = tools();
  r = parse(await t.handlers.scheduled_task_set_note({ taskId: 't1', note: '' }));
  assert.match(r.message, /no note/);
  assert.deepEqual(t.api.calls, []);
});

test('cleanNote matches the server', () => {
  assert.equal(cleanNote('  a\r\nb\u0007\tc  '), 'a\nb\tc');
  assert.equal(cleanNote(null), '');
});
