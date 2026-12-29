'use strict';

// Standalone synthetic checks. Every hook uses an isolated directory, never the live queue.
const assert = require('node:assert/strict');
const fs = require('node:fs');
const crypto = require('node:crypto');
const { deflateSync } = require('node:zlib');
const childProcess = require('node:child_process');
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

// Independent fixture for PetWindow.HashTurn, including its distinct default marker.
function fingerprints(sid, id) {
  return 'fp1:' + ['', 'claude', 'codex', 'antigravity'].map(app =>
    crypto.createHash('sha256').update(app + '\0' + sid.slice(0, 36) + '\0' + id)
      .digest('hex').slice(0, 32).toUpperCase()).join('');
}

function checkTurns(dir) {
  const send = (sid, ev, extra = {}, dest = dir) => agy.forward({
    isSubagent: false, conversationId: sid, hookEventName: ev, ...extra,
  }, '', dest);
  const start = (sid, extra) => send(sid, 'PreInvocation', {
    invocationNum: 0, lastUserInput: 'repeat', ...extra,
  });
  const events = sid => lines(fileFor(dir)).filter(e => e.sid === sid).map(e => {
    assert.ok(!('turn' in e));
    return [e.ev, e.turnV1];
  });
  for (const key of ['turn_id', 'turnId', 'turnID', 'turn-id', 'turn']) {
    codex.forward({ ...stop(key), [key]: ' id-1 ' }, '', dir);
    assert.deepEqual(events(key), [['Stop', fingerprints(key, 'id-1')]]);
  }
  assert.equal(bridge.buildEvent({ turn_id: 0 }).turnV1, fingerprints('', '0'));
  assert.ok(!('turnV1' in bridge.buildEvent({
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
    ['UserPromptSubmit', fingerprints('known', 'a')], ['Stop', fingerprints('known', 'a')],
    ['UserPromptSubmit', fingerprints('known', 'b')], ['TaskCanceled', fingerprints('known', 'b')],
    ['Stop', fingerprints('known', 'c')],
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
  assert.deepEqual(events('parent'), [['UserPromptSubmit', fingerprints('parent', 'parent-turn')],
    ['Stop', fingerprints('parent', 'parent-turn')]]);

  start('retry', { turnId: 'r' });
  assert.equal(send('retry', 'Stop', { turnId: 'r' }, fileFor(dir)), false);
  assert.equal(send('retry', 'Stop', { turnId: 'r' }), true);
  assert.deepEqual(events('retry'), [['UserPromptSubmit', fingerprints('retry', 'r')], ['Stop', fingerprints('retry', 'r')]]);

  const sid = 'privacy', secret = 'private-turn-1', token = fingerprints(sid, secret);
  start(sid, { turnId: secret });
  const state = () => fs.readFileSync(agy.stateFile(sid), 'utf8');
  assert.ok(!state().includes(secret));
  assert.equal(JSON.parse(state()).activeTurn, token);
  send(sid, 'Stop', { fullyIdle: true });
  assert.ok(!state().includes(secret));
  assert.deepEqual(JSON.parse(state()).finishedTurns, [token]);
  assert.ok(codex.forward({ ...stop(sid), turn_id: secret }, '', dir));
  assert.deepEqual(events(sid), [['UserPromptSubmit', token], ['Stop', token], ['Stop', token]]);
  const disk = fs.readFileSync(fileFor(dir), 'utf8');
  for (const raw of [secret, 'parent-turn', 'child-turn', 'id-1']) assert.ok(!disk.includes(raw));
  assert.equal(bridge.buildEvent({ session_id: sid, turn_id: token }).turnV1, fingerprints(sid, token));
  const long = 'x'.repeat(36) + '-truncated';
  assert.equal(bridge.buildEvent({ session_id: long, turnId: ' 汉字🚀 ' }).turnV1, fingerprints(long, '汉字🚀'));
}

function checkWindowsPaths(tmp) {
  // Keep a short TEMP prefix if Windows supplied one. In this isolated
  // directory also probe the first generated 8.3 name and verify its target.
  const fixture = path.join(tmp, 'BridgeFixture'), short = path.join(tmp, 'BRIDGE~1');
  fs.mkdirSync(fixture);
  const base = fs.existsSync(short) ? short : fixture;
  const real = fs.realpathSync.native(fixture);
  assert.equal(path.relative(real, fs.realpathSync.native(base)), '');
  if (!base.includes('~') || !path.relative(base, real))
    console.log('SKIP 8.3 fixture (no short name available), testing case variation');

  fs.mkdirSync(path.join(real, 'MixedCase'));
  const alias = path.join(base, 'mIXEDcASE'), canonical = path.join(real, 'MixedCase');
  assert.equal(path.relative(canonical, bridge.files.guardDirectory(alias)), '');
  const data = path.join(alias, 'new', 'data');
  assert.ok(append(data, 'first'));
  assert.ok(append(data, 'second'));
  assert.ok(bridge.files.queueEntry(fileFor(data)), 'check the leaf through the original alias');
  assert.deepEqual(lines(fileFor(path.join(canonical, 'new', 'data'))).map(e => e.sid), ['first', 'second']);
  const outside = path.join(canonical, 'outside.jsonl');
  fs.linkSync(fileFor(data), outside);
  const before = fs.readFileSync(outside);
  assert.equal(append(data, 'refused'), false);
  assert.deepEqual(fs.readFileSync(outside), before);
  assert.equal(fs.lstatSync(fileFor(data)).nlink, 2);
  // Exercise the real wake path with both homedir() and tmpdir() under the alias.
  checkWakeAndHierarchy(path.join(alias, 'guards'));
}

// A one-bit grayscale sheet. Compute chunk CRCs bit by bit,
// independently of the table used by the bridge.
function spriteFixture(width = 1536, height = 2288, depth = 1, color = 0, payload, interlace = 0) {
  const chunk = (type, data) => {
    const bytes = Buffer.alloc(12 + data.length);
    bytes.writeUInt32BE(data.length);
    bytes.write(type, 4, 'ascii');
    data.copy(bytes, 8);
    let crc = 0xffffffff;
    for (const byte of bytes.subarray(4, -4)) {
      crc ^= byte;
      for (let i = 0; i < 8; ++i) crc = (crc >>> 1) ^ (crc & 1 ? 0xedb88320 : 0);
    }
    bytes.writeUInt32BE(~crc >>> 0, bytes.length - 4);
    return bytes;
  };
  const header = Buffer.alloc(13);
  header.writeUInt32BE(width);
  header.writeUInt32BE(height, 4);
  header[8] = depth;
  header[9] = color;
  header[12] = interlace;
  const image = payload || deflateSync(Buffer.alloc((Math.ceil(width / 8) + 1) * height));
  return Buffer.concat([Buffer.from('89504e470d0a1a0a', 'hex'), chunk('IHDR', header),
    chunk('IDAT', image.subarray(0, 1)), chunk('IDAT', image.subarray(1, -2)),
    chunk('IDAT', image.subarray(-2)), chunk('IEND', Buffer.alloc(0))]);
}

function invalidSprites() {
  const pixels = Buffer.alloc(193 * 2288), good = deflateSync(pixels), badAdler = Buffer.from(good);
  badAdler[badAdler.length - 1] ^= 1;
  pixels[pixels.length - 193] = 5;
  const payloads = [
    Buffer.from('789c030000000001', 'hex'), deflateSync(Buffer.alloc(pixels.length - 1)),
    deflateSync(Buffer.alloc(pixels.length + 2)), deflateSync(pixels), badAdler,
    Buffer.concat([Buffer.from('7820', 'hex'), good.subarray(2)]), // valid FCHECK but FDICT is forbidden
    Buffer.concat([good.subarray(0, -5), good.subarray(-4)]),
    Buffer.concat([good.subarray(0, -4), Buffer.from([0]), good.subarray(-4)]),
    Buffer.concat([good, Buffer.from([0])]),
    Buffer.concat([good, Buffer.from([0]), good.subarray(-4)]),
  ];
  const fixtures = payloads.map(payload => spriteFixture(1536, 2288, 1, 0, payload));
  fixtures.push(spriteFixture(0x7fffffff, 0x7fffffff, 16, 6, good, 1));
  fixtures.push(spriteFixture(1536, 2288, 1, 0, good, 1));
  return fixtures;
}

// Minimal PE32/PE32+ with a single .rsrc section, RT_VERSION / 1 / language.
// Only the resource bytes matter here. The spawn stub never executes this file.
function petVersionFixture(build, plus = false) {
  const image = Buffer.alloc(1024), pe = 0x80, optional = pe + 24;
  const headerSize = plus ? 240 : 224, section = optional + headerSize;
  image.write('MZ');
  image.writeUInt32LE(pe, 0x3c);
  image.write('PE\0\0', pe);
  image.writeUInt16LE(plus ? 0x8664 : 0x14c, pe + 4);
  image.writeUInt16LE(1, pe + 6);
  image.writeUInt16LE(headerSize, pe + 20);
  image.writeUInt16LE(plus ? 0x20b : 0x10b, optional);
  const table = optional + (plus ? 112 : 96);
  image.writeUInt32LE(16, table - 4);
  image.writeUInt32LE(0x2000, table + 16);
  image.writeUInt32LE(512, table + 20);
  image.write('.rsrc', section);
  image.writeUInt32LE(512, section + 8);
  image.writeUInt32LE(0x2000, section + 12);
  image.writeUInt32LE(512, section + 16);
  image.writeUInt32LE(512, section + 20);
  const resource = image.subarray(512);
  for (const [at, id, child] of [[0, 16, 0x80000018], [24, 1, 0x80000030], [48, 1033, 72]]) {
    resource.writeUInt16LE(1, at + 14);
    resource.writeUInt32LE(id, at + 16);
    resource.writeUInt32LE(child, at + 20);
  }
  resource.writeUInt32LE(0x2060, 72);
  resource.writeUInt32LE(92, 76);
  const info = resource.subarray(0x60);
  info.writeUInt16LE(92);
  info.writeUInt16LE(52, 2);
  info.write('VS_VERSION_INFO\0', 6, 'utf16le');
  info.writeUInt32LE(0xfeef04bd, 40);
  info.writeUInt32LE(0x10000, 44);
  info.writeUInt32LE(0x0001000c, 48);
  info.writeUInt32LE(build * 65536, 52);
  return image;
}

function checkWakeAndHierarchy(root) {
  const home = path.join(root, 'user'), temp = path.join(root, 'container', 'temp');
  const data = path.join(home, '.claude', 'firefly-pet'), app = path.join(data, 'app');
  const exe = path.join(app, 'FireflyPet.exe'), sprite = path.join(app, 'assets', 'firefly-classic.png');
  const sentinel = path.join(root, 'stats.json.bak'), stamp = path.join(temp, 'firefly-pet-wake.txt');
  const original = Buffer.from('{"Xp":831,"Tools":9}');
  const link = (target, name) => fs.symlinkSync(target, name, process.platform === 'win32' ? 'junction' : 'dir');
  const unlinkDir = name => {
    assert.ok(fs.lstatSync(name).isSymbolicLink());
    if (process.platform === 'win32') fs.rmdirSync(name);
    else fs.unlinkSync(name);
  };
  fs.mkdirSync(path.dirname(sprite), { recursive: true });
  fs.mkdirSync(temp, { recursive: true });
  fs.writeFileSync(exe, 'fake image');
  const valid = spriteFixture();
  fs.writeFileSync(sprite, valid);
  fs.writeFileSync(sentinel, original);
  const canonicalExe = fs.realpathSync.native(exe);
  const oldHome = os.homedir, oldTemp = os.tmpdir, spawn = childProcess.spawn;
  const requests = [];
  const wake = (ev = 'SessionStart', executable = exe) => {
    requests.push(ev);
    assert.equal(codex.forward({ hook_event_name: ev, session_id: 'wake' }, executable), true);
  };
  const intact = () => assert.deepEqual(fs.readFileSync(sentinel), original);
  let starts = 0;
  try {
    os.homedir = () => home;
    os.tmpdir = () => temp;
    childProcess.spawn = file => {
      assert.equal(file, canonicalExe);
      starts++;
      return { on() {}, unref() {} };
    };
    fs.linkSync(sentinel, stamp);
    wake();
    wake('UserPromptSubmit');
    intact();
    assert.equal(fs.lstatSync(stamp).nlink, 2);
    assert.equal(starts, 0);
    fs.unlinkSync(stamp);
    link(data, stamp);
    wake();
    unlinkDir(stamp);
    const redirected = path.join(root, 'redirected');
    link(path.dirname(temp), redirected);
    os.tmpdir = () => path.join(redirected, 'temp');
    wake();
    assert.deepEqual(fs.readdirSync(temp), []);
    os.tmpdir = () => temp;
    const pid = path.join(data, 'pet.pid');
    fs.linkSync(sentinel, pid);
    wake();
    fs.unlinkSync(pid);
    fs.writeFileSync(pid, String(process.pid));
    wake();
    fs.unlinkSync(pid);
    const moved = app + '.actual';
    fs.renameSync(app, moved);
    link(moved, app);
    wake();
    unlinkDir(app);
    fs.renameSync(moved, app);
    fs.renameSync(exe, exe + '.real');
    fs.linkSync(sentinel, exe);
    wake();
    intact();
    fs.unlinkSync(exe);
    fs.renameSync(exe + '.real', exe);
    const retired = path.join(app, 'assets', 'firefly-spritesheet.png');
    fs.renameSync(sprite, retired);
    wake();
    assert.equal(starts, 0, 'an unknown EXE cannot wake on the retired sheet alone');
    const malformed = petVersionFixture(0);
    malformed.writeUInt32LE(0xffffffff, 512 + 20); // intact legacy signature outside a valid tree
    for (const image of [petVersionFixture(1), petVersionFixture(2, true), malformed]) {
      fs.writeFileSync(exe, image);
      wake();
      assert.equal(starts, 0, '1.12.1+, or malformed PE resources, require the classic sheet');
    }
    const alternate = path.join(home, 'other', 'FireflyPet.exe'), open = fs.openSync;
    fs.mkdirSync(path.join(home, 'other', 'assets'), { recursive: true });
    fs.writeFileSync(alternate, petVersionFixture(0));
    fs.writeFileSync(path.join(home, 'other', 'assets', path.basename(retired)), valid);
    let probedAlternate = false;
    try {
      fs.openSync = (name, ...args) => {
        if (path.basename(name) === 'FireflyPet.exe') probedAlternate = true;
        return open(name, ...args);
      };
      wake('SessionStart', alternate);
    } finally { fs.openSync = open; }
    assert.equal(probedAlternate, false, 'never inspect version bytes from an arbitrary caller-supplied EXE');
    assert.ok(!fs.existsSync(stamp));
    fs.writeFileSync(exe, 'fake image');
    fs.renameSync(retired, sprite);
    const modified = new Date(1700000000000);
    fs.utimesSync(sprite, modified, modified);
    for (const offset of [0, 29, valid.length - 13, valid.length - 1]) {
      const corrupt = Buffer.from(valid);
      corrupt[offset] ^= 1;
      fs.writeFileSync(sprite, corrupt);
      fs.utimesSync(sprite, modified, modified);
      assert.equal(fs.statSync(sprite).size, valid.length);
      assert.equal(fs.statSync(sprite).mtimeMs, modified.getTime());
      wake();
      assert.equal(starts, 0, 'equal metadata cannot hide a bad signature, IHDR, IDAT or IEND CRC');
      assert.ok(!fs.existsSync(stamp));
    }
    for (const invalid of [valid.subarray(0, 33), valid.subarray(0, -12), spriteFixture(1535),
      spriteFixture(1536, 2287), spriteFixture(1536, 2288, 1, 6), spriteFixture(1536, 2288, 1, 3),
      ...invalidSprites()]) {
      fs.writeFileSync(sprite, invalid);
      wake();
      assert.equal(starts, 0, 'invalid PNG data must not launch the pet');
      assert.ok(!fs.existsSync(stamp), 'invalid PNG data must not reserve the cooldown');
    }
    fs.truncateSync(sprite, 32 * 1024 * 1024 + 1);
    wake();
    fs.writeFileSync(sprite, valid);
    assert.equal(starts, 0);
    assert.ok(!fs.existsSync(stamp));
    const native = fs.realpathSync.native, resolved = [];
    try {
      fs.realpathSync.native = (...args) => {
        const actual = native(...args);
        resolved.push(actual);
        return actual;
      };
      wake();
    } finally { fs.realpathSync.native = native; }
    assert.deepEqual(resolved, [native(data), native(app), native(path.dirname(sprite)), native(temp)]);
    assert.equal(starts, 1);
    assert.match(fs.readFileSync(stamp, 'utf8'), /^[0-9]{13}$/);
    let spriteReads = 0, exeReads = 0;
    try {
      fs.openSync = (name, ...args) => {
        if (path.basename(name) === path.basename(sprite)) ++spriteReads;
        if (path.basename(name) === path.basename(exe)) ++exeReads;
        return open(name, ...args);
      };
      wake('UserPromptSubmit');
      fs.writeFileSync(pid, String(process.pid));
      wake();
      fs.unlinkSync(pid);
    } finally { fs.openSync = open; }
    assert.equal(spriteReads, 0, 'a live process or prompt cooldown skips sprite I/O');
    assert.equal(exeReads, 0, 'a live process or prompt cooldown skips version I/O');
    assert.equal(starts, 1, 'normal cooldown still applies');
    fs.writeFileSync(stamp, '1');
    wake('UserPromptSubmit');
    assert.equal(starts, 2, 'an expired regular stamp can be replaced');
    assert.match(fs.readFileSync(stamp, 'utf8'), /^[0-9]{13}$/);
    const adam7 = Buffer.alloc((25 + 25 + 49) * 286 + (49 + 97) * 572 + (97 + 193) * 1144);
    adam7[adam7.length - 193] = 4;
    fs.writeFileSync(sprite, spriteFixture(1536, 2288, 1, 0, deflateSync(adam7), 1));
    wake();
    assert.equal(starts, 3, 'valid Adam7 data with split IDAT header and trailer');
    adam7[adam7.length - 193] = 5;
    fs.writeFileSync(sprite, spriteFixture(1536, 2288, 1, 0, deflateSync(adam7), 1));
    wake();
    assert.equal(starts, 3, 'verify the last Adam7 scanline filter');
    fs.writeFileSync(exe, petVersionFixture(1));
    fs.copyFileSync(path.join(__dirname, '..', 'plugins', 'firefly-pet', 'bin', 'assets', path.basename(sprite)), sprite);
    wake();
    assert.equal(starts, 4, '1.12.1 wakes with the bundled 45-row firefly-classic.png');
    fs.writeFileSync(sprite, valid);
    fs.renameSync(sprite, retired);
    for (const plus of [false, true]) {
      fs.writeFileSync(exe, petVersionFixture(0, plus));
      wake();
      assert.equal(starts, plus ? 6 : 5, '1.12.0 wakes with its original sheet on either PE format');
    }
    fs.renameSync(retired, sprite);
    fs.writeFileSync(exe, petVersionFixture(1));
    // Replace a regular target while the private file is being written.
    const write = fs.writeSync;
    let swapped = false;
    try {
      fs.writeSync = (fd, bytes, ...rest) => {
        if (Buffer.isBuffer(bytes) && /^[0-9]{13}$/.test(bytes.toString())) {
          fs.unlinkSync(stamp);
          fs.linkSync(sentinel, stamp);
          swapped = true;
        }
        return write(fd, bytes, ...rest);
      };
      wake();
    } finally { fs.writeSync = write; }
    assert.ok(swapped && starts === 6 && fs.lstatSync(stamp).nlink === 2);
    intact();
    assert.deepEqual(fs.readdirSync(temp), [path.basename(stamp)]);
    assert.deepEqual(lines(fileFor(data)).map(row => row.ev), requests, 'wake failures cannot discard events');
    unlinkDir(redirected);
  } finally {
    os.homedir = oldHome;
    os.tmpdir = oldTemp;
    childProcess.spawn = spawn;
  }

  const outside = path.join(root, 'outside'), actual = path.join(outside, 'data');
  fs.mkdirSync(actual, { recursive: true });
  fs.mkdirSync(path.join(root, 'nested'));
  fs.writeFileSync(fileFor(actual), 'untouched');
  fs.writeFileSync(fileFor(actual) + '.hold', 'unrelated lease');
  // A sibling junction has the right canonical parent, just like a short name.
  for (const bad of [path.join(root, 'sibling'), path.join(root, 'nested', 'cross')]) {
    link(outside, bad);
    const redirectedDir = path.join(bad, 'data'), open = fs.openSync;
    let opened = 0;
    try {
      fs.openSync = (...args) => { opened++; return open(...args); };
      assert.equal(bridge.appendEvents([{ hook_event_name: 'PostToolUse' }], { data: redirectedDir }), false);
      assert.equal(bridge.trimEvents(fileFor(redirectedDir)), false);
      assert.equal(append(path.join(bad, 'new', 'tail'), 'missing'), false);
      assert.throws(() => bridge.files.queueEntry(fileFor(redirectedDir)), /Unsafe|Redirected/);
    } finally {
      fs.openSync = open;
      unlinkDir(bad);
    }
    assert.equal(opened, 0, 'a redirected parent must be rejected before even acquiring .lock');
    assert.deepEqual(fs.readdirSync(outside), ['data']);
    assert.deepEqual(fs.readdirSync(actual).sort(), ['events.jsonl', 'events.jsonl.hold']);
    assert.equal(fs.readFileSync(fileFor(actual), 'utf8'), 'untouched');
    assert.equal(fs.readFileSync(fileFor(actual) + '.hold', 'utf8'), 'unrelated lease');
  }
  assert.equal(append(path.join(root, 'normal', 'tail'), 'created'), true);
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

function checkCompaction(dir) {
  fs.mkdirSync(dir);
  const file = fileFor(dir), work = file + '.compacting', stage = work + '.tmp';
  const { MAX_EVENTS_BYTES: max, KEEP_EVENTS_BYTES: keep } = bridge;
  const row = '{"sid":"最近"}\r\n';
  const exact = '{"pad":"' + 'a'.repeat(keep - Buffer.byteLength('{"pad":""}\n' + row)) + '"}\n' + row;
  const prefix = 'x'.repeat(max - 1) + '\n';
  const original = prefix + '多字节'.repeat(keep / 2) + '\n' + row + '{"sid":"partial';
  const same = (name, expected) => assert.ok(fs.readFileSync(name).equals(Buffer.from(expected)), path.basename(name));
  const clean = () => assert.deepEqual(fs.readdirSync(dir), [path.basename(file)]);

  for (const [input, expected] of [
    [prefix, prefix], [prefix + exact, exact], [prefix + 'x' + exact, row],
    [prefix + 'x'.repeat(keep), ''], [prefix + 'x'.repeat(keep + 1), ''], [original, row],
  ]) {
    fs.writeFileSync(file, input);
    bridge.trimEvents(file);
    same(file, expected);
    clean();
  }

  const sid = 'private', raw = 'private-queue-turn', token = fingerprints(sid, raw);
  const legacy = JSON.stringify({ sid, turn: raw, ev: 'Stop', ts: 1 });
  const encoded = JSON.stringify({ sid, turnV1: token, ev: 'PostToolUse', ts: 2 });
  const mixed = prefix + [legacy, encoded + '\r', JSON.stringify({ sid, turn: token }),
    legacy.replace('"turn"', '"tu\\u0072n"'), ''].join('\n');
  for (const name of [file, work]) {
    if (fs.existsSync(file)) fs.unlinkSync(file);
    fs.writeFileSync(name, mixed);
    bridge.trimEvents(file);
    const physical = fs.readFileSync(file, 'utf8');
    assert.ok(!physical.includes(raw) && !physical.includes('"turn"'));
    assert.ok(physical.includes(encoded + '\r\n'));
    assert.deepEqual(lines(file).map(e => e.turnV1), [token, token, fingerprints(sid, token), token]);
    assert.ok(lines(file).every(e => !('turn' in e)));
    clean();
  }
  fs.writeFileSync(file, prefix + (legacy + '\n').repeat(1600) + encoded + '\n');
  bridge.trimEvents(file);
  const compacted = lines(file);
  assert.ok(fs.statSync(file).size <= keep && compacted.length > 1 && compacted[compacted.length - 1].ts === 2);
  assert.ok(compacted.every(row => row.turnV1 === token && !('turn' in row)));

  // Backpressure preserves all bytes, including after a writer dies mid-compaction.
  const lease = pid => 'pid=' + pid + '\nexpires=' + (Date.now() + 30000) + '\n';
  fs.writeFileSync(file + '.hold', lease(process.pid));
  fs.writeFileSync(file, prefix + exact);
  bridge.trimEvents(file);
  same(file, prefix + exact);
  fs.renameSync(file, work);
  fs.writeFileSync(stage, 'partial');
  bridge.trimEvents(file);
  assert.ok(!fs.existsSync(stage));
  same(file, prefix + exact);
  const kill = process.kill;
  try {
    for (const code of ['EPERM', 'ESRCH']) {
      process.kill = (pid, signal) => {
        assert.equal(signal, 0);
        assert.equal(pid, 12345);
        throw Object.assign(new Error(code), { code });
      };
      fs.writeFileSync(file + '.hold', lease(12345));
      fs.renameSync(file, work);
      bridge.trimEvents(file);
      same(file, code === 'EPERM' ? prefix + exact : exact);
      assert.equal(fs.existsSync(file + '.hold'), code === 'EPERM');
    }
  } finally { process.kill = kill; }
  for (const invalid of ['', 'bad', 'pid=' + process.pid + '\nexpires=1\n',
    'pid=' + process.pid + '\nexpires=999999999999999\n']) {
    fs.writeFileSync(file + '.hold', invalid);
    fs.writeFileSync(file, prefix + exact);
    bridge.trimEvents(file);
    assert.ok(!fs.existsSync(file + '.hold'));
    same(file, exact);
    clean();
  }

  const unlink = fs.unlinkSync;
  try {
    fs.unlinkSync = name => {
      if (name === file + '.hold') throw Object.assign(new Error('no DELETE'), { code: 'EPERM' });
      return unlink(name);
    };
    for (const stale of ['', 'pid=' + process.pid + '\nexpires=1\n']) {
      fs.writeFileSync(file + '.hold', stale);
      fs.writeFileSync(file, prefix + exact);
      bridge.trimEvents(file);
      same(file, exact);
      same(file + '.hold', stale);
    }
  } finally { fs.unlinkSync = unlink; }
  unlink(file + '.hold');
  clean();

  // Force errors after partial I/O and at commit. The old queue must survive byte for byte.
  function fault(method, wrap, action) {
    const saved = fs[method];
    try {
      fs[method] = wrap(saved);
      assert.equal(action(), false, method);
    } finally {
      fs[method] = saved;
    }
  }
  fs.writeFileSync(file, original);
  fault('readSync', () => () => 0, () => append(dir, 'read-failed'));
  same(file, original);
  clean();
  let writes = 0;
  fault('writeSync', write => (fd, buf, off) => {
    if (++writes === 1) return write(fd, buf, off, 3);
    return 0;
  }, () => append(dir, 'write-failed'));
  assert.equal(writes, 2);
  same(file, original);
  clean();
  const failRename = source => rename => (from, to) => {
    if (from === source) throw new Error('injected rename failure');
    return rename(from, to);
  };
  fault('renameSync', failRename(stage), () => append(dir, 'replace-failed'));
  same(file, original);
  clean();
  fault('renameSync', failRename(work), () => append(dir, 'publish-failed'));
  assert.equal(fs.existsSync(file), false);
  same(work, row);
  assert.ok(append(dir, 'recovered'));
  assert.deepEqual(lines(file).map(e => e.sid), ['最近', 'recovered']);
  clean();

  // Crash before replacement leaves the original plus an untrusted partial stage.
  fs.renameSync(file, work);
  fs.writeFileSync(work, original);
  fs.writeFileSync(stage, 'broken');
  const rename = fs.renameSync, published = [];
  try {
    fs.renameSync = (from, to) => {
      if (to === file) published.push(fs.statSync(from).size);
      return rename(from, to);
    };
    assert.ok(append(dir, 'after-crash'));
  } finally {
    fs.renameSync = rename;
  }
  assert.deepEqual(published, [Buffer.byteLength(row)]);
  assert.deepEqual(lines(file).map(e => e.sid), ['最近', 'after-crash']);
  clean();
}

function checkOccupiedQueues(root) {
  for (const kind of ['directory', 'junction', 'file', 'hardlink']) {
    const dir = path.join(root, kind);
    fs.mkdirSync(dir, { recursive: true });
    const file = fileFor(dir), work = file + '.compacting', taken = path.join(dir, 'events.processing.jsonl');
    const target = path.join(dir, 'outside');
    const fileTarget = kind === 'file' || kind === 'hardlink';
    const symbolic = kind === 'file' || kind === 'junction';
    if (kind === 'junction') fs.mkdirSync(target);
    const occupy = name => {
      if (kind === 'directory') fs.mkdirSync(name);
      else if (kind === 'hardlink') fs.linkSync(target, name);
      else fs.symlinkSync(target, name, kind === 'file' ? 'file' : process.platform === 'win32' ? 'junction' : 'dir');
    };
    if (fileTarget) fs.writeFileSync(target, 'untouched');
    try { occupy(work); } catch (err) {
      if (kind !== 'file' || !['EPERM', 'EACCES'].includes(err.code)) throw err;
      console.log('SKIP file symlink fixture (requires developer mode or privilege)');
      continue;
    }
    const sentinel = fileTarget ? target : path.join(kind === 'directory' ? work : target, 'keep.txt');
    if (!fileTarget) fs.writeFileSync(sentinel, 'untouched');
    const original = fs.lstatSync(work);
    if (kind === 'hardlink') assert.equal(original.nlink, 2);
    const large = JSON.stringify({ sid: 'keep', pad: 'p'.repeat(bridge.MAX_EVENTS_BYTES) }) + '\n';
    for (const prior of [null, '', '{"sid":"keep"}\n', large]) {
      if (prior !== null) fs.writeFileSync(file, prior);
      const open = fs.openSync;
      try {
        fs.openSync = (name, ...args) => {
          assert.notEqual(name, work, 'never open an occupied compaction slot');
          return open(name, ...args);
        };
        assert.ok(append(dir, 'fresh'), kind);
      } finally { fs.openSync = open; }
      const live = fs.lstatSync(file);
      assert.ok(live.isFile() && !live.isSymbolicLink() && live.nlink === 1);
      fs.renameSync(file, taken);
      assert.deepEqual(lines(taken).map(e => e.sid), prior ? ['keep', 'fresh'] : ['fresh']);
      fs.unlinkSync(taken);
      const after = fs.lstatSync(work);
      assert.equal(after.ino, original.ino);
      assert.equal(after.isSymbolicLink(), symbolic);
      if (kind === 'hardlink') assert.equal(after.nlink, 2);
      assert.equal(fs.readFileSync(sentinel, 'utf8'), 'untouched');
      assert.ok(!fs.existsSync(file + '.lock') && !fs.existsSync(work + '.tmp'));
    }
    if (kind === 'hardlink') fs.unlinkSync(work);
    occupy(file);
    assert.equal(append(dir, 'refused'), false, 'reject a ' + kind + ' live queue');
    assert.equal(fs.lstatSync(file).isSymbolicLink(), symbolic);
    assert.equal(fs.readFileSync(sentinel, 'utf8'), 'untouched');
    if (kind === 'hardlink') {
      fs.writeFileSync(target, large);
      assert.equal(append(dir, 'refused-large'), false);
      assert.ok(!fs.existsSync(work) && !fs.existsSync(file + '.lock'));
      assert.equal(fs.lstatSync(file).ino, original.ino);
      assert.equal(fs.lstatSync(target).nlink, 2);
      assert.ok(fs.readFileSync(target).equals(Buffer.from(large)));
    }
    if (kind === 'file') {
      fs.unlinkSync(target);
      assert.equal(append(dir, 'dangling'), false);
      assert.ok(!fs.existsSync(target) && fs.lstatSync(file).isSymbolicLink());
    }
  }

  // The inode stays the same if another name appears between lstat and fstat.
  for (const slot of ['existing', 'new', 'recover', 'stage']) {
    const dir = path.join(root, slot), file = fileFor(dir), outside = path.join(dir, 'outside');
    const name = slot === 'recover' ? file + '.compacting' : slot === 'stage' ? file + '.compacting.tmp' : file;
    fs.mkdirSync(dir);
    if (slot === 'stage') fillQueue(dir);
    else if (slot !== 'new') fs.writeFileSync(name, 'untouched');
    const original = slot === 'stage' ? fs.readFileSync(file) : null;
    const open = fs.openSync;
    try {
      fs.openSync = (entry, ...args) => {
        const fd = open(entry, ...args);
        if (entry === name) {
          try { fs.linkSync(name, outside); }
          catch (err) { fs.closeSync(fd); throw err; }
        }
        return fd;
      };
      assert.equal(append(dir, 'refused'), false, slot);
    } finally { fs.openSync = open; }
    assert.equal(fs.lstatSync(name).nlink, 2);
    assert.equal(fs.readFileSync(outside, 'utf8'), slot === 'new' || slot === 'stage' ? '' : 'untouched');
    if (slot === 'recover') assert.ok(!fs.existsSync(file));
    if (slot === 'stage') assert.ok(fs.readFileSync(file).equals(original));
  }
}

function checkLockRetries(dir) {
  fs.mkdirSync(dir);
  const file = fileFor(dir), lock = file + '.lock', root = path.parse(dir).root;
  fs.writeFileSync(file, '');
  fs.writeFileSync(lock, 'live');
  const native = fs.realpathSync.native, lstat = fs.lstatSync, open = fs.openSync, now = Date.now;
  let clock = now(), attempts = 0, probes = 0, walks = 0, resolutions = 0;
  try {
    // Keep three collisions inside one probe interval, independent of host load.
    Date.now = () => ++clock;
    fs.realpathSync.native = (...args) => { resolutions++; return native(...args); };
    fs.lstatSync = (name, ...args) => {
      if (name === root) walks++;
      if (name === lock && attempts < 4) probes++;
      return lstat(name, ...args);
    };
    fs.openSync = (name, ...args) => {
      if (name === lock && ++attempts === 4) fs.unlinkSync(lock);
      return open(name, ...args);
    };
    assert.ok(append(dir, 'after-wait'));
  } finally {
    Date.now = now;
    fs.openSync = open;
    fs.lstatSync = lstat;
    fs.realpathSync.native = native;
  }
  assert.deepEqual({ attempts, probes, walks, resolutions }, { attempts: 4, probes: 1, walks: 1, resolutions: 1 });
  assert.deepEqual(lines(file).map(e => e.sid), ['after-wait']);

  // Replacing the checked directory while a writer waits must not redirect
  // even an exclusive lock creation into a different directory.
  const target = dir + '-outside';
  fs.mkdirSync(target);
  fs.writeFileSync(fileFor(target), 'untouched');
  let swapped = false, retriedOpen = false;
  try {
    fs.openSync = (name, ...args) => {
      if (name === lock && !swapped) {
        fs.renameSync(dir, dir + '-original');
        fs.symlinkSync(target, dir, process.platform === 'win32' ? 'junction' : 'dir');
        swapped = true;
        throw Object.assign(new Error('busy'), { code: 'EEXIST' });
      }
      retriedOpen = true;
      return open(name, ...args);
    };
    assert.equal(append(dir, 'refused'), false);
  } finally {
    fs.openSync = open;
    if (swapped) {
      assert.ok(fs.lstatSync(dir).isSymbolicLink());
      if (process.platform === 'win32') fs.rmdirSync(dir);
      else fs.unlinkSync(dir);
    }
  }
  assert.ok(swapped && !retriedOpen);
  assert.deepEqual(fs.readdirSync(target), ['events.jsonl']);
  assert.equal(fs.readFileSync(fileFor(target), 'utf8'), 'untouched');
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
    if (!process.argv.includes('--queue-only')) checkTurns(path.join(tmp, 'turns'));
    if (process.platform === 'win32') checkWindowsPaths(tmp);
    else checkWakeAndHierarchy(path.join(tmp, 'guards'));
    // Fault injection matches the exact names passed to open/rename/unlink.
    const canonical = fs.realpathSync.native(tmp);
    checkCompaction(path.join(canonical, 'compaction'));
    checkOccupiedQueues(path.join(canonical, 'occupied'));
    checkHandoff(path.join(canonical, 'handoff'));
    checkLockRetries(path.join(canonical, 'lock-retries'));
    await checkConcurrent(path.join(tmp, 'concurrent'));
  } finally {
    fs.rmSync(tmp, { recursive: true, force: true });
  }
}

if (isMainThread && process.argv[2] === '--pipeline-append') {
  const data = process.argv[3];
  assert.ok(data && path.isAbsolute(data));
  assert.ok(bridge.appendEvents({ hook_event_name: 'PostToolUse', session_id: 'node' }, { data }));
} else if (isMainThread) {
  run().then(() => console.log('event bridge OK'), error => { console.error(error); process.exitCode = 1; });
} else {
  parentPort.once('message', () => {
    const { dir, index, perWorker } = workerData;
    for (let j = 0; j < perWorker; j++) assert.ok(append(dir, index + '-' + j));
  });
  parentPort.postMessage('ready');
}
