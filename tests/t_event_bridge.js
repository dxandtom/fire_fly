'use strict';

// Standalone synthetic checks. Every hook uses an isolated directory, never the live queue.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { Worker, isMainThread, parentPort, workerData } = require('node:worker_threads');
const bridge = require('../integrations/pet-event.cjs');
const agy = require('../integrations/antigravity-hook.cjs');
const codex = require('../integrations/codex-hook.cjs');

const fileFor = dir => path.join(dir, 'events.jsonl');
const lines = file => fs.readFileSync(file, 'utf8').trimEnd().split('\n').map(line => JSON.parse(line));
const stop = id => ({ hook_event_name: 'Stop', session_id: id });
const append = (dir, id) => bridge.appendEvents([stop(id)], { data: dir });

function checkTurns(dir) {
  const send = (sid, ev, extra = {}, dest = dir) => agy.forward({
    isSubagent: false, conversationId: sid, hookEventName: ev, ...extra,
  }, '', dest);
  const start = (sid, extra) => send(sid, 'PreInvocation', {
    invocationNum: 0, lastUserInput: 'repeat', ...extra,
  });
  const events = sid => lines(fileFor(dir)).filter(e => e.sid === sid).map(e => [e.ev, e.turn]);
  for (const key of ['turn_id', 'turnId', 'turnID', 'turn-id', 'turn']) {
    codex.forward({ ...stop(key), [key]: ' id-1 ' }, '', dir);
    assert.deepEqual(events(key), [['Stop', 'id-1']]);
  }
  assert.equal(bridge.buildEvent({ turn_id: 0 }).turn, '0');
  assert.ok(!('turn' in bridge.buildEvent({
    turn: {}, turnId: ' ', turn_id: false, invocationNum: 2, tool_use_id: 'tool', session_id: 's',
  })));

  // Two identical prompts, a background resume, and a repeated terminal delivery.
  for (let i = 0; i < 2; i++) {
    start('plain');
    send('plain', 'Stop', { fullyIdle: false });
    start('plain');
    send('plain', 'Stop', { fullyIdle: true });
    send('plain', 'Stop', { fullyIdle: true });
  }
  const one = [['UserPromptSubmit', undefined], ['Stop', undefined]];
  assert.deepEqual(events('plain'), [...one, ...one]);

  start('known', { turnId: 'a' });
  send('known', 'Stop', { turnId: 'a', fullyIdle: false });
  start('known', { turn_id: 'a' });
  send('known', 'Stop', { fullyIdle: true });
  start('known', { turnId: 'b' });
  send('known', 'Stop', { turn_id: 'a' }); // late duplicate during the next turn
  send('known', 'Stop', { turnId: 'b', terminationReason: 'USER_CANCELED', fullyIdle: false });
  send('known', 'Stop', { turnId: 'b' });
  send('known', 'Stop', { turnId: 'c' });
  assert.deepEqual(events('known'), [
    ['UserPromptSubmit', 'a'], ['Stop', 'a'], ['UserPromptSubmit', 'b'], ['TaskCanceled', 'b'], ['Stop', 'c'],
  ]);

  start('parent', { turnId: 'parent-turn' });
  fs.writeFileSync(agy.stateFile('parent'), JSON.stringify({
    active: true, activeTurn: 'parent-turn', pendingSubagents: ['Worker'], pendingBg: true,
  }));
  send('child', 'Stop', {
    isSubagent: true, parentConversationId: 'parent', rootConversationId: 'parent',
    turnId: 'child-turn', terminationReason: 'USER_CANCELED',
  });
  assert.deepEqual(events('child'), []);
  assert.deepEqual(JSON.parse(fs.readFileSync(agy.stateFile('parent'), 'utf8')).pendingSubagents, []);
  send('parent', 'Stop', { fullyIdle: true });
  assert.deepEqual(events('parent'), [['UserPromptSubmit', 'parent-turn'], ['Stop', 'parent-turn']]);

  start('retry', { turnId: 'r' });
  assert.equal(send('retry', 'Stop', { turnId: 'r' }, fileFor(dir)), false);
  assert.equal(send('retry', 'Stop', { turnId: 'r' }), true);
  assert.deepEqual(events('retry'), [['UserPromptSubmit', 'r'], ['Stop', 'r']]);
}

function fillQueue(dir) {
  fs.mkdirSync(dir, { recursive: true });
  const line = JSON.stringify({ ev: 'PostToolUse', sid: 'old', detail: '多字节'.repeat(25) }) + '\n';
  const count = Math.ceil(bridge.MAX_EVENTS_BYTES / Buffer.byteLength(line));
  fs.writeFileSync(fileFor(dir), line.repeat(count) + '{"ev":"Stop","sid":"recent"}\n');
}

function checkHandoff(dir) {
  fillQueue(dir);
  const file = fileFor(dir);
  const taken = path.join(dir, 'events.processing.jsonl');
  // Deterministically give the desktop the rename between the size check and compaction.
  const rename = fs.renameSync;
  try {
    fs.renameSync = (from, to) => {
      if (from === file) rename(file, taken);
      return rename(from, to);
    };
    assert.ok(append(dir, 'new'));
  } finally {
    fs.renameSync = rename;
  }
  assert.deepEqual(lines(file).map(e => e.sid), ['new']);
  assert.equal(lines(taken).pop().sid, 'recent');

  // Simulate a writer dying after taking ownership of an oversized queue.
  const lock = file + '.lock';
  fs.writeFileSync(lock, '');
  fs.utimesSync(lock, new Date(0), new Date(0));
  rename(file, file + '.compacting');
  assert.ok(append(dir, 'recovered'));
  assert.deepEqual(lines(file).map(e => e.sid), ['new', 'recovered']);
  assert.ok(!fs.existsSync(lock) && !fs.existsSync(file + '.compacting'));
}

async function checkConcurrent(dir) {
  fillQueue(dir);
  const abandoned = fileFor(dir) + '.lock';
  fs.writeFileSync(abandoned, '');
  fs.utimesSync(abandoned, new Date(0), new Date(0));
  const count = 8, perWorker = 24;
  const workers = Array.from({ length: count }, (_, index) =>
    new Worker(__filename, { workerData: { dir, index, perWorker } }));
  const done = workers.map(worker => new Promise((resolve, reject) => {
    worker.once('error', reject);
    worker.once('exit', code => code === 0 ? resolve() : reject(new Error('worker failed ' + code)));
  }));
  await Promise.all(workers.map(worker => new Promise(resolve => worker.once('message', resolve))));
  workers.forEach(worker => worker.postMessage('start'));
  await Promise.all(done);
  const file = fileFor(dir);
  const ids = lines(file).map(e => e.sid).filter(id => id !== 'old');
  const expected = ['recent'];
  for (let i = 0; i < count; i++) {
    for (let j = 0; j < perWorker; j++) expected.push(i + '-' + j);
  }
  assert.deepEqual(ids.sort(), expected.sort());
  assert.ok(fs.statSync(file).size < bridge.KEEP_EVENTS_BYTES + 32768);
  assert.deepEqual(fs.readdirSync(dir), ['events.jsonl']);
}

async function run() {
  const tmp = fs.mkdtempSync(path.join(os.tmpdir(), 'ff-bridge-'));
  process.env.FIREFLY_AGY_STATE_DIR = path.join(tmp, 'state');
  try {
    checkTurns(path.join(tmp, 'turns'));
    checkHandoff(path.join(tmp, 'handoff'));
    await checkConcurrent(path.join(tmp, 'concurrent'));
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
}

if (isMainThread) {
  run().then(() => console.log('event bridge OK'), error => { console.error(error); process.exitCode = 1; });
} else {
  parentPort.once('message', () => {
    const { dir, index, perWorker } = workerData;
    for (let j = 0; j < perWorker; j++) assert.ok(append(dir, index + '-' + j));
  });
  parentPort.postMessage('ready');
}
