// 多端集成测试：pet-event.cjs、antigravity-hook.cjs、codex-hook.cjs（全部使用临时目录）
// 用法：node tests/t_integrations.js
const assert = require('node:assert/strict');
const promptDigest = text => require('node:crypto').createHash('sha256').update(text).digest('hex');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const { performance } = require('node:perf_hooks');

const ROOT = path.resolve(__dirname, '..');
const petEvent = require(path.join(ROOT, 'integrations', 'pet-event.cjs'));
const agy = require(path.join(ROOT, 'integrations', 'antigravity-hook.cjs'));
const codex = require(path.join(ROOT, 'integrations', 'codex-hook.cjs'));

function removeDirectoryLink(name) {
  assert.ok(fs.lstatSync(name).isSymbolicLink());
  if (process.platform === 'win32') fs.rmdirSync(name);
  else fs.unlinkSync(name);
}

let fails = 0;
function check(name, fn) {
  try {
    fn();
    console.log('PASS ' + name);
  } catch (err) {
    fails++;
    console.error('FAIL ' + name + '  ' + (err && err.message ? err.message : err));
  }
}

function readLines(dir) {
  const file = path.join(dir, 'events.jsonl');
  if (!fs.existsSync(file)) return [];
  const raw = fs.readFileSync(file, 'utf8').trim();
  if (!raw) return [];
  return raw.split('\n').map((line) => JSON.parse(line));
}

function windowsTempAlias(dir) {
  const real = fs.realpathSync.native(dir);
  let short = dir;
  if (!dir.includes('~') || !path.relative(dir, real)) {
    // TEMP may use its long spelling even when Windows provides a short name.
    const probe = spawnSync('python', ['-B', '-c', [
      'import ctypes, json, sys',
      'buf = ctypes.create_unicode_buffer(32768)',
      'n = ctypes.windll.kernel32.GetShortPathNameW(sys.argv[1], buf, len(buf))',
      'print(json.dumps(buf.value if 0 < n < len(buf) else sys.argv[1]))',
    ].join('\n'), real], { encoding: 'utf8' });
    assert.equal(probe.status, 0, probe.stderr || String(probe.error));
    short = JSON.parse(probe.stdout);
  }
  assert.equal(path.relative(real, fs.realpathSync.native(short)), '');
  if (!short.includes('~') || !path.relative(short, real))
    console.log('SKIP Windows 8.3 alias unavailable, testing case variation');
  fs.mkdirSync(path.join(real, 'TempCase'));
  const alias = path.join(short, 'tEMPcASE');
  assert.equal(path.relative(path.join(real, 'TempCase'), fs.realpathSync.native(alias)), '');
  return alias;
}

const tmpDir = fs.mkdtempSync(path.join(os.tmpdir(), 'ff-integ-'));
const origStateDirEnv = process.env.FIREFLY_AGY_STATE_DIR;
const agyStateDir = path.join(tmpDir, 'agy-state');
process.env.FIREFLY_AGY_STATE_DIR = agyStateDir;
const dummyExe = path.join(tmpDir, 'nonexistent-FireflyPet.exe');
const createdSids = [];
function trackSid(id) {
  createdSids.push(id);
  return id;
}

try {
  const winTemp = process.platform === 'win32' ? windowsTempAlias(tmpDir) : null;
  check('唤醒默认图与三套内置皮肤的资产清单一致', () => {
    const assets = path.join(ROOT, 'plugins', 'firefly-pet', 'bin', 'assets');
    const docs = path.join(ROOT, 'docs', 'animation-v4');
    const manifest = JSON.parse(fs.readFileSync(path.join(assets, 'firefly.json'), 'utf8'));
    const { skins } = JSON.parse(fs.readFileSync(path.join(docs, 'v3-atlas-validation.json'), 'utf8'));
    const companions = JSON.parse(fs.readFileSync(path.join(docs, 'v4-asset-validation.json'), 'utf8'));
    assert.equal(manifest.spritesheet, 'firefly-classic.png');
    assert.equal(manifest.spritesheet, skins.classic.filename);
    assert.equal(manifest.sha256, skins.classic.sha256);
    assert.deepEqual(skins.classic.size, [192 * 8, 208 * 45]);
    for (const name of ['classic', 'casual', 'military']) {
      const main = skins[name];
      assert.equal(main.filename, `firefly-${name}.png`);
      assert.equal(fs.statSync(path.join(assets, main.filename)).size, main.png_bytes);
      assert.equal(promptDigest(fs.readFileSync(path.join(assets, main.filename))), main.sha256);
      assert.ok(main.png_bytes <= 32 * 1024 * 1024 && main.filtered_bytes <= 64 * 1024 * 1024);
      for (const part of name === 'classic' ? ['rig', 'transitions', 'moments', 'work-transitions'] : ['rig']) {
        const file = `firefly-${name}-${part}.png`;
        assert.equal(fs.statSync(path.join(assets, file)).size, companions[file].bytes);
        assert.equal(promptDigest(fs.readFileSync(path.join(assets, file))), companions[file].sha256);
        assert.deepEqual(companions[file].size, [192 * 8, 208 * (part === 'transitions' ? 3 : 2)]);
      }
    }
  });

  check('三端事件桥轮次、重试及并发队列（独立合成数据）', () => {
    const result = spawnSync(process.execPath, [path.join(__dirname, 't_event_bridge.js')], {
      env: winTemp ? { ...process.env, TEMP: winTemp, TMP: winTemp } : process.env,
      encoding: 'utf8', timeout: 30000,
    });
    assert.equal(result.status, 0, result.stderr || String(result.error));
  });

  // 1) pet-event: normalizeWinPath & commandKind & toolDetail & trimEvents
  check('pet-event: normalizeWinPath 去除 \\\\?\\ / //?/ 与 UNC 前缀并应用于 cwd/transcript_path', () => {
    assert.equal(petEvent.normalizeWinPath('\\\\?\\C:\\Users\\demo\\tx.jsonl'), 'C:\\Users\\demo\\tx.jsonl');
    assert.equal(petEvent.normalizeWinPath('//?/D:/work/claude-pet'), 'D:/work/claude-pet');
    assert.equal(petEvent.normalizeWinPath('\\\\?\\UNC\\server\\share\\proj'), '\\\\server\\share\\proj');
    assert.equal(petEvent.normalizeWinPath('//?/UNC/server/share/tx.jsonl'), '\\\\server\\share\\tx.jsonl');
    assert.equal(petEvent.normalizeWinPath('\\/?\\C:\\mixed\\file.txt'), 'C:\\mixed\\file.txt');
    assert.equal(petEvent.normalizeWinPath('\\/?\\UNC/server/share/sub/a.txt'), '\\\\server\\share\\sub\\a.txt');
    assert.equal(petEvent.normalizeWinPath('\\\\?\\UNC\\'), '');
    assert.equal(petEvent.normalizeWinPath('//?/UNC/'), '');
    assert.equal(petEvent.normalizeWinPath('C:\\bad\0path'), '');
    assert.equal(petEvent.normalizeWinPath('C:\\normal\\path'), 'C:\\normal\\path');
    assert.equal(petEvent.normalizeWinPath(''), '');

    const startRec = petEvent.buildEvent({
      hook_event_name: 'SessionStart',
      session_id: 's1',
      cwd: '\\\\?\\D:\\work\\claude-pet',
      transcript_path: '\\\\?\\C:\\Users\\demo\\s1.jsonl',
    });
    assert.equal(startRec.cwd, 'claude-pet');
    assert.equal(startRec.tp, 'C:\\Users\\demo\\s1.jsonl');

    const stopRec = petEvent.buildEvent({
      hook_event_name: 'Stop',
      session_id: 's1',
      cwd: '//?/UNC/srv/share/demo-repo/',
      transcript_path: '\\\\?\\UNC\\srv\\share\\s1.jsonl',
    });
    assert.equal(stopRec.cwd, 'demo-repo');
    assert.equal(stopRec.tp, '\\\\srv\\share\\s1.jsonl');

    const toolRec = petEvent.buildEvent({
      hook_event_name: 'PostToolUse',
      session_id: 's1',
      transcript_path: 'C:\\Users\\demo\\s1.jsonl',
    });
    assert.equal(toolRec.tp, undefined);
  });

  check('pet-event: commandKind 识别测试与编译命令', () => {
    assert.equal(petEvent.commandKind('pytest -q tests/'), 'test');
    assert.equal(petEvent.commandKind('npm run test -- --watch=false'), 'test');
    assert.equal(petEvent.commandKind('powershell -File tests/t_safety.ps1'), 'test');
    assert.equal(petEvent.commandKind('node build.js'), 'build');
    assert.equal(petEvent.commandKind('cargo build --release'), 'build');
    assert.equal(petEvent.commandKind('tsc -p .'), 'build');
    assert.equal(petEvent.commandKind('git status'), '');
    assert.equal(petEvent.commandKind('echo make sure'), '');
  });

  check('pet-event: toolDetail 覆盖各类工具', () => {
    assert.equal(petEvent.toolDetail('Bash', { command: 'npm test', description: '跑测试' }), '跑测试');
    assert.equal(petEvent.toolDetail('Read', { file_path: 'D:\\repo\\src\\FireflyPet.cs' }), 'FireflyPet.cs');
    assert.equal(petEvent.toolDetail('Edit', { file_path: '/a/b/app.js' }), 'app.js');
    assert.equal(petEvent.toolDetail('Grep', { pattern: 'FocusClaude' }), 'FocusClaude');
    assert.equal(petEvent.toolDetail('WebFetch', { url: 'https://docs.example.com/path' }), 'docs.example.com');
    assert.equal(petEvent.toolDetail('WebSearch', { query: 'firefly' }), 'firefly');
    assert.equal(petEvent.toolDetail('Agent', { description: 'Code Reviewer' }), 'Code Reviewer');
  });

  check('pet-event: 超过 1MB 自动截断保留最近 <=128KB 且按整行对齐', () => {
    const trimDir = path.join(tmpDir, 'trim');
    fs.mkdirSync(trimDir, { recursive: true });
    const file = path.join(trimDir, 'events.jsonl');
    const line = JSON.stringify({ ts: 1, ev: 'PostToolUse', sid: 's', detail: 'x'.repeat(200) }) + '\n';
    const count = Math.ceil((1024 * 1024 + 50000) / Buffer.byteLength(line));
    fs.writeFileSync(file, line.repeat(count), 'utf8');
    assert.ok(fs.statSync(file).size > 1024 * 1024);

    petEvent.appendEvents([{ hook_event_name: 'Stop', session_id: 'after-trim', app: 'codex' }], { data: trimDir });
    const sizeAfter = fs.statSync(file).size;
    assert.ok(sizeAfter <= 128 * 1024 + 1024, 'trimmed size=' + sizeAfter);
    const parsed = readLines(trimDir);
    assert.ok(parsed.length > 0);
    assert.equal(parsed[parsed.length - 1].sid, 'after-trim');
  });

  // 2) Antigravity hook
  const agyDir = path.join(tmpDir, 'agy');
  const sid = trackSid('agy-test-' + Date.now());

  check('antigravity: SessionStart 写入 app=antigravity 与纯项目名', () => {
    const ok = agy.forward({
      hookEventName: 'SessionStart',
      conversationId: sid,
      cwd: 'D:\\work\\claude-pet',
    }, dummyExe, agyDir);
    assert.equal(ok, true);
    const lines = readLines(agyDir);
    assert.equal(lines.length, 1);
    assert.equal(lines[0].ev, 'SessionStart');
    assert.equal(lines[0].source, 'startup');
    assert.equal(lines[0].app, 'antigravity');
    assert.equal(lines[0].cwd, 'claude-pet');
  });

  check('antigravity: PreInvocation 轮次去重与新轮次触发', () => {
    agy.forward({ hookEventName: 'PreInvocation', conversationId: sid, cwd: 'D:\\work\\claude-pet', invocationNum: 1, lastUserInput: '修 bug' }, dummyExe, agyDir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: sid, cwd: 'D:\\work\\claude-pet', invocationNum: 2, lastUserInput: '修 bug' }, dummyExe, agyDir);
    assert.equal(readLines(agyDir).filter((x) => x.ev === 'UserPromptSubmit').length, 1);

    agy.forward({ hookEventName: 'PreInvocation', conversationId: sid, cwd: 'D:\\work\\claude-pet', invocationNum: 3, lastUserInput: '跑测试' }, dummyExe, agyDir);
    assert.equal(readLines(agyDir).filter((x) => x.ev === 'UserPromptSubmit').length, 2);
  });

  check('antigravity: 大提示只存定长摘要，上一轮结束不吞下一轮 Stop', () => {
    const dir = path.join(tmpDir, 'large-prompt'), id = trackSid('large-prompt');
    const send = (hookEventName, extra) => agy.forward({ hookEventName, conversationId: id,
      isSubagent: false, ...extra }, dummyExe, dir);
    const state = () => JSON.parse(fs.readFileSync(agy.stateFile(id), 'utf8'));
    const submit = lastUserInput => send('PreInvocation', { lastUserInput, invocationNum: 0 });
    const stop = () => send('Stop', { fullyIdle: true });
    assert.ok(submit('A') && stop());
    assert.ok(state().finished && !state().active);
    const large = 'B'.repeat(262144);
    assert.ok(submit(large));
    const active = state();
    assert.ok(active.active && !active.finished);
    assert.equal(active.lastInputHash, promptDigest(large));
    assert.ok(!('lastInput' in active) && !('lastUserInput' in active));
    assert.ok(fs.statSync(agy.stateFile(id)).size < 2048);
    assert.ok(submit(large) && stop() && stop());
    assert.deepEqual(readLines(dir).map(e => e.ev), ['UserPromptSubmit', 'Stop', 'UserPromptSubmit', 'Stop']);

    for (const key of ['lastInput', 'lastUserInput']) {
      fs.writeFileSync(agy.stateFile(id), JSON.stringify({ active: true, [key]: '旧输入', lastInvocationNum: 0 }));
      assert.ok(send('PreInvocation', { lastUserInput: '旧输入', invocationNum: 1 }));
      assert.equal(state().lastInputHash, promptDigest('旧输入'));
      assert.ok(!fs.readFileSync(agy.stateFile(id), 'utf8').includes('旧输入'));
      assert.equal(readLines(dir).length, 4);
    }
  });

  check('antigravity: 状态发布失败不发送未提交的提示，也不沿用上一轮的完成标记', () => {
    const dir = path.join(tmpDir, 'failed-start'), id = trackSid('failed-start');
    const send = (hookEventName, extra) => agy.forward({ hookEventName, conversationId: id,
      isSubagent: false, ...extra }, dummyExe, dir);
    assert.ok(send('PreInvocation', { lastUserInput: 'A' }) && send('Stop', { fullyIdle: true }));
    const file = agy.stateFile(id), rename = fs.renameSync;
    let failed = false;
    try {
      fs.renameSync = (from, to) => {
        if (path.basename(to) === path.basename(file)) {
          failed = true;
          throw Object.assign(new Error('simulated state publication failure'), { code: 'EIO' });
        }
        return rename(from, to);
      };
      assert.equal(send('PreInvocation', { lastUserInput: 'B' }), false);
      assert.ok(failed && !fs.existsSync(file), 'the stale completion is gone before the next callback');
      assert.equal(send('SessionStart'), false);
      assert.equal(send('Stop', { fullyIdle: false }), false);
    } finally { fs.renameSync = rename; }
    assert.ok(failed && !fs.existsSync(file));
    assert.ok(send('Stop', { fullyIdle: true }));
    assert.deepEqual(readLines(dir).map(e => e.ev), ['UserPromptSubmit', 'Stop', 'Stop']);
    assert.ok(send('PreInvocation', { lastUserInput: 'C' }) && send('Stop', { fullyIdle: true }));
    assert.deepEqual(readLines(dir).slice(-2).map(e => e.ev), ['UserPromptSubmit', 'Stop']);
    // A replacement between the locked read and failed publication must survive cleanup.
    const replacement = JSON.stringify({ active: true, project: 'new-owner' });
    try {
      fs.renameSync = (from, to) => {
        if (path.basename(to) === path.basename(file)) {
          rename(to, to + '.previous');
          fs.writeFileSync(to, replacement);
          throw Object.assign(new Error('changed owner'), { code: 'EIO' });
        }
        return rename(from, to);
      };
      assert.equal(send('PreInvocation', { lastUserInput: 'D' }), false);
    } finally { fs.renameSync = rename; }
    assert.equal(fs.readFileSync(file, 'utf8'), replacement);
    assert.equal(readLines(dir).length, 5);
  });

  function failStateRename(id, callback, replacement, afterReservation = false) {
    const name = path.basename(agy.stateFile(id)), rename = fs.renameSync;
    let failed = false;
    try {
      fs.renameSync = (from, to) => {
        if (path.basename(to) !== name) return rename(from, to);
        if (afterReservation) {
          afterReservation = false;
          return rename(from, to);
        }
        if (!failed && replacement) {
          rename(to, to + '.previous');
          fs.writeFileSync(to, replacement);
        }
        failed = true;
        throw Object.assign(new Error('simulated state publication failure'), { code: 'EIO' });
      };
      const result = callback();
      assert.ok(failed, 'must reach the state publication');
      return result;
    } finally { fs.renameSync = rename; }
  }

  check('antigravity: 后台等待时新轮次发布失败，旧轮次不能吞掉新 Stop', () => {
    const dir = path.join(tmpDir, 'failed-numbered'), id = trackSid('failed-numbered');
    const send = (hookEventName, turnId, fullyIdle) => agy.forward({ hookEventName, conversationId: id,
      isSubagent: false, turnId, lastUserInput: 'same', fullyIdle }, dummyExe, dir);
    assert.ok(send('PreInvocation', 'A') && send('Stop', 'A', false));
    const waiting = JSON.parse(fs.readFileSync(agy.stateFile(id), 'utf8'));
    assert.ok(waiting.active && waiting.waitingBg && waiting.activeTurn);
    assert.equal(failStateRename(id, () => send('PreInvocation', 'B')), false);
    assert.ok(!fs.existsSync(agy.stateFile(id)));
    assert.ok(send('Stop', 'B', true));
    const rows = readLines(dir);
    assert.deepEqual(rows.map(e => e.ev), ['UserPromptSubmit', 'Stop']);
    assert.equal(rows[1].turnV1, petEvent.encodeTurn(id, 'B', 'antigravity'));
    assert.ok(send('PreInvocation', 'C') && send('Stop', 'A', true) && send('Stop', 'C', true));
    assert.deepEqual(readLines(dir).slice(2).map(e => e.turnV1), Array(2).fill(petEvent.encodeTurn(id, 'C', 'antigravity')));
    assert.ok(send('PreInvocation', 'D'));
    const replacement = JSON.stringify({ active: true, project: 'another-owner' });
    assert.equal(failStateRename(id, () => send('PreInvocation', 'E'), replacement), false);
    assert.equal(fs.readFileSync(agy.stateFile(id), 'utf8'), replacement);
    assert.equal(readLines(dir).length, 5, 'the uncommitted numbered start was never forwarded');
  });

  check('antigravity: Stop 入队后完成状态发布失败，只清理未被替换的活动状态', () => {
    for (const replace of [false, true]) {
      const id = trackSid('failed-completion-' + replace), dir = path.join(tmpDir, id);
      const submit = () => agy.forward({ hookEventName: 'PreInvocation', conversationId: id,
        isSubagent: false, lastUserInput: 'same', invocationNum: 1 }, dummyExe, dir);
      const stop = () => agy.forward({ hookEventName: 'Stop', conversationId: id,
        isSubagent: false, fullyIdle: true }, dummyExe, dir);
      const replacement = replace && JSON.stringify({ active: true, project: 'new-owner' });
      assert.ok(submit());
      assert.equal(failStateRename(id, stop, replacement, true), true);
      assert.deepEqual(readLines(dir).map(e => e.ev), ['UserPromptSubmit', 'Stop']);
      if (replace) assert.equal(fs.readFileSync(agy.stateFile(id), 'utf8'), replacement);
      else {
        assert.ok(!fs.existsSync(agy.stateFile(id)));
        assert.ok(submit());
        assert.deepEqual(readLines(dir).map(e => e.ev), ['UserPromptSubmit', 'Stop', 'UserPromptSubmit']);
      }
    }
  });

  function checkStopHandoff(label, numbered, aChildren = [], bChildren = [], afterMerge = []) {
    const id = trackSid('stop-publish-' + label), dir = path.join(tmpDir, id);
    const file = agy.stateFile(id), lock = file.replace(/\.json$/, '.lock');
    const late = label === 'first-id-at-stop';
    const cold = label.startsWith('cold-');
    const reset = label === 'cold-reset';
    const wire = input => (late || cold) && input === 'A' ? 'private-wire-at-stop' : input;
    const token = input => numbered ? petEvent.encodeTurn(id, wire(input), 'antigravity') : '';
    const send = (hookEventName, cwd, extra) => agy.forward({ hookEventName, conversationId: id,
      isSubagent: false, cwd, turnId: numbered ? wire(cwd) : '', ...extra }, dummyExe, dir);
    const submit = input => send('PreInvocation', input, { lastUserInput: input });
    const stop = input => send('Stop', input, { fullyIdle: true });
    const spawn = (input, child) => send('PostToolUse', input, {
      toolCall: { name: 'invoke_subagent', args: { Role: 'Worker' } },
      toolResponse: child ? { conversationId: child } : {},
    });
    const state = () => JSON.parse(fs.readFileSync(file, 'utf8'));
    if (!cold) assert.ok(late ? send('PreInvocation', 'A', { lastUserInput: 'A', turnId: '' }) : submit('A'));
    const history = label === 'full' ? Array.from({ length: 16 }, (_, i) => token('older-' + i)) : [];
    if (history.length) assert.ok(agy.writeStateAtomic(file, { ...state(), finishedTurns: history }));
    for (const child of aChildren) assert.ok(spawn('A', child));
    const a = cold ? {} : state();
    const prior = late ? [petEvent.encodeTurn(id, a.ownerGen, 'antigravity'), token('A')] : [token('A')];
    if (late) assert.equal(a.activeTurn, '');
    const unlink = fs.unlinkSync, open = fs.openSync, write = fs.writeSync, now = Date.now;
    const attempts = 1 + bChildren.length + Number(numbered);
    let mergeReads = 0, clock = now();
    let intercepted = false, timeouts = 0, submitted = false, stopA, nestedError, b, replaced = false;
    try {
      Date.now = () => clock;
      fs.unlinkSync = (name, ...args) => {
        const result = unlink(name, ...args);
        if (intercepted || path.basename(name) !== 'events.jsonl.lock') return result;
        intercepted = true;
        try {
          assert.ok(!fs.existsSync(name) && fs.existsSync(lock));
          assert.equal(state().lastInputHash, cold ? '' : promptDigest('A'));
          const claimedA = state();
          if (cold) {
            assert.equal(claimedA.active, false);
            assert.equal(claimedA.activeTurn, token('A'));
            a.ownerGen = claimedA.ownerGen;
          }
          assert.equal(claimedA.stopClaim.mode, 'all');
          assert.equal(claimedA.stopClaim.batch, promptDigest((a.registrationIds || []).join('')));
          assert.ok(!claimedA.settlementClaims);
          if (late) assert.equal(claimedA.activeTurn, token('A'));
          // Expire each nested state-lock deadline on a real exclusive-open failure.
          // The queue lock is already gone. No sleep or competing process is needed.
          fs.openSync = (target, ...options) => {
            try { return open(target, ...options); }
            catch (err) {
              if (err.code === 'EEXIST' && path.basename(target) === path.basename(lock)) {
                clock += 151;
                timeouts++;
              }
              throw err;
            }
          };
          if (reset) assert.ok(send('SessionStart', 'B'));
          submitted = submit('B');
          assert.ok(fs.existsSync(lock) && state().active && !state().finished);
          assert.equal(state().lastInputHash, promptDigest('B'));
          assert.deepEqual(state().subagents, []);
          assert.notEqual(state().ownerGen, a.ownerGen);
          assert.ok(!state().stopClaim && !state().settlementClaims);
          if (numbered) {
            const published = state(), rows = readLines(dir);
            assert.equal(published.activeTurn, token('B'));
            assert.deepEqual(published.finishedTurns, history.concat(prior).slice(-16));
            assert.ok(submit('A'));
            assert.deepEqual(state(), published, 'A cannot retake ownership before its Stop merge');
            assert.deepEqual(readLines(dir), rows, 'no extra prompt during queue lock release');
          }
          for (const child of bChildren) assert.ok(spawn('B', child));
          b = state();
          if (label === 'busy') {
            // Model an older publisher without eager handoff history. The
            // retry must actually write A back, even with the new guard.
            assert.ok(agy.writeStateAtomic(file, { ...b, ownerGen: undefined, finishedTurns: [] }));
          }
          if (label === 'mixed') {
            // Replay the exact claimed predecessor, then install B between
            // A's completion read and rename. Its retry must leave all B slots alone.
            assert.ok(agy.writeStateAtomic(file, claimedA));
            fs.writeSync = (fd, bytes, ...options) => {
              if (Buffer.isBuffer(bytes) && bytes.includes(token('A')) && bytes.includes('"finished":true')) {
                fs.writeSync = write;
                replaced = agy.writeStateAtomic(file, { ...b, lastInvocationNum: 42 });
              }
              return write(fd, bytes, ...options);
            };
          }
        } catch (err) { nestedError = err; } // Lock release itself is best-effort.
        finally { fs.openSync = open; }
        if (label === 'busy') {
          fs.openSync = (target, ...options) => {
            if (path.basename(target) === path.basename(file) && ++mergeReads === 1)
              throw Object.assign(new Error('state temporarily shared'), { code: 'EBUSY' });
            return open(target, ...options);
          };
        }
        return result;
      };
      stopA = stop('A');
    } finally { fs.unlinkSync = unlink; fs.openSync = open; fs.writeSync = write; Date.now = now; }
    if (nestedError) throw nestedError;
    assert.ok(intercepted && submitted && stopA);
    assert.equal(timeouts, attempts);
    if (label === 'busy') assert.equal(mergeReads, 2, 'the second merge read must succeed');
    assert.ok(state().active && !state().finished && state().lastInputHash === promptDigest('B'));
    if (label === 'mixed') {
      assert.ok(replaced);
      assert.equal(state().lastInvocationNum, 42);
    }
    assert.deepEqual(state().activeChildren, b.activeChildren);
    assert.deepEqual(state().pendingSubagents, b.pendingSubagents);
    assert.deepEqual(state().stoppedChildren, [], 'settling A must not blacklist children in B');
    assert.deepEqual(state().registrationIds, b.registrationIds);
    assert.equal(state().pendingBg, bChildren.length > 0);
    assert.equal(state().activeTurn, token('B'));
    if (numbered) {
      assert.deepEqual(state().finishedTurns, history.concat(prior).slice(-16));
      const before = state();
      assert.ok(submit('A'));
      assert.deepEqual(state(), before, 'retrying A must leave B intact');
    }
    for (const child of afterMerge) {
      assert.ok(spawn('B', child));
      const latest = state(), slot = Object.keys(latest.activeChildren).indexOf(child);
      assert.ok(latest.activeChildren[child].registered && latest.registrationIds[slot]);
      assert.ok(!a.registrationIds.includes(latest.registrationIds[slot]));
    }
    assert.ok(stop('B'));
    const expected = [];
    for (const [input, children] of [['A', aChildren], ['B', bChildren.concat(afterMerge)]]) {
      const row = (ev, agent = '') => [id, ev, input, token(input), agent];
      if (reset && input === 'B') expected.push(row('SessionStart'));
      if (!cold || input !== 'A')
        expected.push(late && input === 'A' ? [id, 'UserPromptSubmit', input, '', ''] : row('UserPromptSubmit'));
      for (let i = 0; i < children.length; i++)
        expected.push(row('PreToolUse'), row('PostToolUse'), row('SubagentStart', 'Worker'));
      for (let i = 0; i < children.length; i++) expected.push(row('SubagentStop', 'Worker'));
      expected.push(row('Stop'));
    }
    assert.deepEqual(readLines(dir).map(e => [e.sid, e.ev, e.cwd, e.turnV1 || '', e.agent || '']), expected);
    assert.ok(state().finished && !state().active && !state().lastInputHash);
    assert.deepEqual(state().finishedTurns, numbered ? history.concat(prior, token('B')).slice(-16) :
      [petEvent.encodeTurn(id, a.ownerGen, 'antigravity')]);
    if (late || cold) for (const name of [file, path.join(dir, 'events.jsonl')])
      assert.doesNotMatch(fs.readFileSync(name, 'utf8'), /private-wire-at-stop/);
    assert.deepEqual(state().subagents, []);
    assert.ok(!fs.existsSync(lock) && !fs.existsSync(path.join(dir, 'events.jsonl.lock')));
    assert.ok(!fs.readdirSync(agyStateDir).some(name => name.startsWith(path.basename(file) + '.tmp.')));
  }

  check('antigravity: Stop A 解锁队列后不能覆盖超时发布的活跃 B', () => {
    checkStopHandoff('unnumbered', false);
  });
  check('antigravity: 超时接替后保留 A 的完成摘要，重试 A 不吞 Stop B', () => {
    checkStopHandoff('numbered', true);
    checkStopHandoff('full', true);
  });
  check('P2-01: Stop supplies the first wire ID before a numbered prompt wins the handoff', () => {
    checkStopHandoff('first-id-at-stop', true, [], ['']);
    checkStopHandoff('cold-wire', true, [], ['']);
    checkStopHandoff('cold-reset', true);
  });
  check('antigravity: 合并首次读遇到 EBUSY 后重读并补齐 A 的完成历史', () => {
    checkStopHandoff('busy', true);
  });
  check('antigravity: 共享错误或解析失败不得把有效状态当成空闲态覆盖', () => {
    const id = trackSid('state-read-failed'), dir = path.join(tmpDir, id), file = agy.stateFile(id);
    const send = (hookEventName, turnId, extra) => agy.forward({ hookEventName, conversationId: id,
      isSubagent: false, turnId, ...extra }, dummyExe, dir);
    assert.ok(send('PreInvocation', 'B'));
    const original = fs.readFileSync(file, 'utf8'), read = fs.readSync;
    for (const error of ['EACCES', 'EPERM', 'parse']) {
      let failures = 0;
      try {
        fs.readSync = (fd, bytes, ...args) => {
          const n = read(fd, bytes, ...args);
          if (n && fs.existsSync(file + '.tmp.publish') && bytes.subarray(0, n).includes('"activeTurn"')) {
            failures++;
            if (error === 'parse') bytes[0] = 33;
            else throw Object.assign(new Error('simulated read failure'), { code: error });
          }
          return n;
        };
        assert.equal(send('PreInvocation', 'C'), false);
        assert.equal(failures, 1);
        assert.equal(send('Stop', 'B', { fullyIdle: true }), false);
        assert.equal(failures, 4, 'Stop must stop after three failed attempts');
      } finally { fs.readSync = read; }
      assert.equal(fs.readFileSync(file, 'utf8'), original);
      assert.deepEqual(readLines(dir).map(e => e.ev), ['UserPromptSubmit']);
    }
    assert.ok(send('Stop', 'B', { fullyIdle: true }));
    assert.deepEqual(readLines(dir).map(e => e.ev), ['UserPromptSubmit', 'Stop']);
  });
  check('antigravity: 交错结算只移除 A 的注册，保留 B 的同名、同 ID 及匿名子代理', () => {
    checkStopHandoff('pending', false, ['']);
    checkStopHandoff('named', true, ['old-child']);
    checkStopHandoff('reuse', true, ['same-child', ''], ['same-child', '']);
    checkStopHandoff('mixed', true, ['old-child', ''], ['new-child', ''], ['old-child']);
  });

  check('antigravity: 子代理停止记录只在同轮去重，跨轮可显式复用同一 ID', () => {
    for (const action of ['stop', 'kill', 'kill_all']) {
      const id = trackSid('child-reuse-' + action), child = trackSid(id + '-worker'), dir = path.join(tmpDir, id);
      const state = () => JSON.parse(fs.readFileSync(agy.stateFile(id), 'utf8'));
      const token = value => petEvent.encodeTurn(id, value, 'antigravity');
      const send = (hookEventName, turnId, extra) => agy.forward({ hookEventName, conversationId: id,
        turnId, isSubagent: false, ...extra }, dummyExe, dir);
      const spawn = turnId => send('PostToolUse', turnId, {
        toolCall: { name: 'invoke_subagent', args: { Role: 'Worker' } }, toolResponse: { conversationId: child },
      });
      const stopChild = () => agy.forward({ hookEventName: 'Stop', conversationId: child, isSubagent: true,
        parentConversationId: id, rootConversationId: id, fullyIdle: true }, dummyExe, dir);
      assert.ok(send('PreInvocation', 'A') && spawn('A'));
      const first = state().registrationIds[0];
      if (action === 'stop') assert.ok(stopChild() && stopChild());
      else assert.ok(send('PostToolUse', 'A', {
        toolCall: { name: 'manage_subagents', args: { Action: action, ConversationIds: [child] } },
      }));
      assert.ok(send('Stop', 'A', { fullyIdle: false }) && send('PreInvocation', 'A') && spawn('A'));
      assert.deepEqual(state().stoppedChildren, [child]);
      assert.deepEqual(state().subagents, []);
      assert.deepEqual(state().finishedTurns, []);
      assert.ok(send('PreInvocation', 'B') && spawn('B'));
      assert.deepEqual(state().stoppedChildren, []);
      assert.ok(state().activeChildren[child].registered && state().registrationIds[0] !== first);
      assert.ok(stopChild() && stopChild());
      assert.deepEqual(state().subagents, [], 'the reused child can finish before Stop B');
      assert.ok(send('Stop', 'B', { fullyIdle: true }));
      assert.deepEqual(readLines(dir).filter(e => e.ev !== 'PreToolUse' && e.ev !== 'PostToolUse')
        .map(e => [e.ev, e.turnV1]), [
        ['UserPromptSubmit', token('A')], ['SubagentStart', token('A')], ['SubagentStop', token('A')],
        ['UserPromptSubmit', token('B')], ['SubagentStart', token('B')], ['SubagentStop', token('B')], ['Stop', token('B')],
      ]);
    }
  });

  check('antigravity: 子代理发布遇合并换件时重读，只投递成功提交的结果', () => {
    for (const action of ['invoke', 'claim', 'kill', 'stop', 'successor']) {
      const id = trackSid('owner-retry-' + action), child = trackSid(id + '-worker'), dir = path.join(tmpDir, id);
      const file = agy.stateFile(id), state = () => JSON.parse(fs.readFileSync(file, 'utf8'));
      const token = value => petEvent.encodeTurn(id, value, 'antigravity');
      const send = (hookEventName, extra) => agy.forward({ hookEventName, conversationId: id,
        turnId: 'B', isSubagent: false, ...extra }, dummyExe, dir);
      const spawn = () => send('PostToolUse', { toolCall: { name: 'invoke_subagent', args: { Role: 'Worker' } },
        toolResponse: action === 'claim' ? {} : { conversationId: child } });
      assert.ok(send('PreInvocation'));
      if (action !== 'invoke' && action !== 'successor') assert.ok(spawn());
      const before = state(), merged = { ...before, finishedTurns: [token('A')] };
      if (action === 'successor') {
        merged.activeTurn = token('C');
        merged.finishedTurns.push(token('B'));
      }
      const open = fs.openSync, write = fs.writeSync;
      let stagedReads = 0, replaced = false;
      try {
        fs.openSync = (target, ...options) => {
          if (path.basename(target) === path.basename(file) && fs.existsSync(file + '.tmp.publish')) stagedReads++;
          return open(target, ...options);
        };
        fs.writeSync = (fd, bytes, ...options) => {
          // A separate conditional publisher wins after B's read and before
          // B checks the destination. Only the retry can commit B's changes.
          if (Buffer.isBuffer(bytes) && bytes.includes('"turnFormat":1') && bytes.includes(token('B'))) {
            fs.writeSync = write;
            replaced = agy.writeStateAtomic(file, merged);
          }
          return write(fd, bytes, ...options);
        };
        if (action === 'kill') assert.ok(send('PostToolUse', {
          toolCall: { name: 'manage_subagents', args: { Action: 'kill', ConversationIds: [child] } },
        }));
        else if (action === 'claim' || action === 'stop') assert.ok(agy.forward({
          hookEventName: action === 'claim' ? 'SessionStart' : 'Stop', conversationId: child,
          isSubagent: true, parentConversationId: id, rootConversationId: id, fullyIdle: true,
        }, dummyExe, dir));
        else assert.ok(spawn());
      } finally { fs.openSync = open; fs.writeSync = write; }
      assert.ok(replaced);
      assert.equal(stagedReads, action === 'stop' ? 3 : 2,
        action + ' retries the conditional publication, then Stop separately finalizes the delivered claim');
      if (action === 'successor') {
        assert.deepEqual(state(), merged, 'a stale B cannot register a child on C');
        assert.ok(!readLines(dir).some(e => e.ev === 'SubagentStart'));
        continue;
      }
      const owner = state(), live = action === 'invoke' || action === 'claim';
      assert.ok(owner.active && owner.activeTurn === token('B'));
      assert.deepEqual(owner.finishedTurns, [token('A')]);
      assert.deepEqual(owner.subagents, live ? ['Worker'] : []);
      if (live) {
        assert.equal(owner.activeChildren[child].registered, action === 'invoke');
        assert.equal(owner.registrationIds.length, 1);
        if (action === 'claim') assert.deepEqual(owner.registrationIds, before.registrationIds);
      } else assert.deepEqual(owner.stoppedChildren, [child]);
      assert.ok(send('Stop', { fullyIdle: true }));
      assert.deepEqual(readLines(dir).filter(e => e.ev.startsWith('Subagent') || e.ev === 'Stop')
        .map(e => [e.ev, e.turnV1, e.agent || '']), [
        ['SubagentStart', token('B'), 'Worker'], ['SubagentStop', token('B'), 'Worker'], ['Stop', token('B'), ''],
      ]);
      assert.deepEqual(state().finishedTurns, [token('A'), token('B')]);
    }
  });

  function stopFixture(label) {
    const id = trackSid('p2-' + label), child = trackSid(id + '-child'), dir = path.join(tmpDir, id);
    const file = agy.stateFile(id), lock = file.replace(/\.json$/, '.lock');
    const state = (sid = id) => JSON.parse(fs.readFileSync(agy.stateFile(sid), 'utf8'));
    const rows = () => readLines(dir);
    const token = turn => petEvent.encodeTurn(id, turn, 'antigravity');
    function send(hookEventName, extra, dest = dir) {
      return agy.forward({ hookEventName, isSubagent: false, conversationId: id, ...extra }, dummyExe, dest);
    }
    const start = (turnId, invocationNum = 0) => send('PreInvocation', {
      turnId, invocationNum, lastUserInput: 'same private prompt',
    });
    const spawn = (turnId, conversationId = child, Role = 'Worker') => send('PostToolUse', {
      turnId, toolCall: { name: 'invoke_subagent', args: { Role } }, toolResponse: { conversationId },
    });
    const kill = () => send('PostToolUse', { toolCall: { name: 'manage_subagents', args: { Action: 'kill_all' } } });
    const stop = (turnId, fullyIdle = true, dest) => send('Stop', { turnId, fullyIdle }, dest);
    const childStop = dest => send('Stop', { conversationId: child, isSubagent: true,
      parentConversationId: id, rootConversationId: id, fullyIdle: true }, dest);
    return { id, child, dir, file, lock, state, rows, token, send, start, spawn, kill, stop, childStop };
  }

  // Pause one callback at the exact lock/open boundary. Restore the real
  // function before reentry, and surface assertions swallowed by best-effort I/O.
  function beforeOpen(file, interrupt, run, fail = false) {
    const open = fs.openSync;
    let hit = false, error, result;
    try {
      fs.openSync = (name, ...args) => {
        if (path.basename(name) === path.basename(file)) {
          fs.openSync = open;
          hit = true;
          try { interrupt(); } catch (err) { error = err; }
          if (fail) throw Object.assign(new Error('open rejected'), { code: typeof fail === 'string' ? fail : 'EIO' });
        }
        return open(name, ...args);
      };
      result = run();
    } finally { fs.openSync = open; }
    if (error) throw error;
    assert.ok(hit, 'must reach ' + file);
    return result;
  }

  check('P2-11: invocation reset fences delayed spawn and kill_all with identical input', () => {
    for (const action of ['spawn', 'kill']) {
      const f = stopFixture('reset-' + action);
      assert.ok(f.start('', 3) && f.spawn('', '', 'Old'));
      const a = f.state();
      assert.match(a.ownerGen, /^[a-f0-9]{24}$/);
      let b;
      assert.ok(beforeOpen(f.lock, () => {
        assert.ok(f.start('', 0) && f.spawn('', f.child, 'New'));
        b = f.state();
        assert.notEqual(b.ownerGen, a.ownerGen);
        assert.equal(b.lastInputHash, a.lastInputHash);
        assert.deepEqual(b.finishedTurns, [f.token(a.ownerGen)]);
        assert.deepEqual(b.subagents, ['New']);
      }, () => action === 'kill' ? f.kill() : f.spawn('', '', 'Late')));
      assert.deepEqual(f.state(), b);
      assert.deepEqual(f.rows().filter(x => x.ev.startsWith('Subagent')).map(x => x.agent), ['Old', 'New']);
      assert.ok(f.stop('') && f.state().finished);
      assert.deepEqual(f.rows().filter(x => x.ev === 'SubagentStop').map(x => x.agent), ['New']);
    }
  });

  check('P2-11: background resets and subsequent tool turn binding keep the generation', () => {
    const f = stopFixture('resume');
    assert.ok(f.start('', 3) && f.spawn(''));
    const a = f.state();
    assert.ok(f.stop('', false) && f.start('', 0));
    assert.equal(f.state().ownerGen, a.ownerGen);
    assert.deepEqual(f.state().registrationIds, a.registrationIds);
    assert.ok(f.spawn('private-wire-id', '', 'Second'));
    assert.equal(f.state().ownerGen, a.ownerGen);
    assert.equal(f.state().activeTurn, f.token('private-wire-id'));
    assert.ok(f.childStop() && f.stop(''));
    assert.equal(f.rows().filter(x => x.ev === 'UserPromptSubmit').length, 1);
    assert.deepEqual(f.rows().filter(x => x.ev === 'SubagentStop').map(x => x.agent), ['Worker', 'Second']);
    for (const file of [f.file, agy.stateFile(f.child), path.join(f.dir, 'events.jsonl')])
      assert.doesNotMatch(fs.readFileSync(file, 'utf8'), /same private prompt|private-wire-id/);
  });

  check('P2-07: unnumbered Stop cannot cross an owner handoff or adopt a cold start', () => {
    for (const mode of ['numbered', 'reset', 'legacy', 'cold', 'waiting']) {
      const f = stopFixture('delayed-' + mode);
      const reset = mode === 'reset' || mode === 'legacy';
      if (mode !== 'cold') assert.ok(f.start(reset ? '' : 'A', 3));
      if (mode === 'legacy') assert.ok(agy.writeStateAtomic(f.file, { ...f.state(), ownerGen: undefined }));
      let b;
      assert.ok(beforeOpen(f.lock, () => {
        assert.ok(f.start(reset ? '' : 'B', 0));
        b = f.state();
        if (mode === 'numbered' || mode === 'waiting') assert.deepEqual(b.finishedTurns, [f.token('A')]);
      }, () => f.stop('', mode !== 'waiting')));
      assert.deepEqual(f.state(), b);
      assert.ok(b.active && !b.waitingBg && !f.rows().some(x => x.ev === 'Stop'));
      assert.ok(f.stop('') && f.stop(''));
      assert.deepEqual(f.rows().filter(x => x.ev === 'Stop').map(x => x.turnV1 || ''), [b.activeTurn]);
    }
    const cold = stopFixture('cold-stop');
    assert.ok(cold.stop('') && cold.stop(''));
    assert.deepEqual(cold.rows().map(x => x.ev), ['Stop']);
  });

  check('P2-07/08: an unnumbered Stop needs continuity from the first lstat through open retries', () => {
    for (const mode of ['handoff', 'ENOENT', 'same', 'unproven']) {
      const f = stopFixture('first-open-' + mode);
      assert.ok(f.start('', 3));
      const a = f.state();
      let replaced;
      assert.ok(beforeOpen(f.file, () => {
        if (mode === 'handoff' || mode === 'ENOENT') {
          assert.ok(f.start('', 0)); // same input, new generation
          assert.notEqual(f.state().ownerGen, a.ownerGen);
          assert.ok(!f.state().sameGenFrom);
          assert.ok(f.spawn('', '', 'B'));
        } else if (mode === 'same') {
          for (let i = 0; i < 3; i++) assert.ok(f.spawn('', '', 'A' + i));
          assert.equal(f.state().ownerGen, a.ownerGen);
          assert.equal(f.state().sameGenFrom.length, 3);
          assert.ok(f.state().sameGenFrom.every(key => /^[a-f0-9]{24}$/.test(key)));
        } else {
          assert.ok(agy.writeStateAtomic(f.file, { ...a, lastInvocationNum: 4 }));
        }
        replaced = f.state();
      }, () => f.stop(''), mode === 'ENOENT' && mode));
      if (mode !== 'same') {
        assert.deepEqual(f.state(), replaced);
        assert.ok(!f.rows().some(row => row.ev === 'Stop' || row.ev === 'SubagentStop'));
        assert.ok(f.stop(''));
      }
      assert.ok(f.state().finished && f.state().sameGenFrom.length <= 3);
      assert.equal(f.rows().filter(row => row.ev === 'Stop').length, 1);
      assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStop').map(row => row.agent), replaced.subagents);
    }
    for (const code of ['EBUSY', 'EACCES', 'EPERM']) {
      const f = stopFixture('same-file-' + code);
      assert.ok(f.start('') && beforeOpen(f.file, () => {}, () => f.stop(''), code));
      assert.deepEqual(f.rows().map(row => row.ev), ['UserPromptSubmit', 'Stop']);
    }
  });

  check('P2-02: a first wire ID cannot cross an unnumbered replacement during the initial open', () => {
    for (const event of ['Stop', 'PreInvocation', 'PostToolUse']) {
      const f = stopFixture('first-wire-' + event);
      assert.ok(f.start('', 3));
      const a = f.state();
      let b, rows;
      assert.ok(beforeOpen(f.file, () => {
        assert.ok(f.start('', 0) && f.spawn('', '', 'B'));
        b = f.state();
        rows = f.rows();
        assert.notEqual(b.ownerGen, a.ownerGen);
        assert.equal(b.activeTurn, '');
      }, () => f.send(event, { turnId: 'private-first-X', fullyIdle: true, lastUserInput: 'late A',
        toolCall: { name: 'invoke_subagent', args: { Role: 'late' } } })));
      assert.deepEqual(f.state(), b);
      assert.deepEqual(f.rows(), rows);
      assert.ok(f.stop(''));
      assert.deepEqual(f.rows().slice(-2).map(row => row.ev), ['SubagentStop', 'Stop']);
    }
    const f = stopFixture('first-wire-continuous');
    assert.ok(f.start('', 3));
    assert.ok(beforeOpen(f.file, () => assert.ok(f.spawn('', '')), () => f.stop('X')));
    assert.deepEqual(f.state().finishedTurns, [f.token('X')]);
  });

  check('P2-02: veto an unproven tool batch at the owner lock but forward same-turn no-ops', () => {
    for (const bound of ['', 'Y', 'X']) {
      const f = stopFixture('tool-handoff-' + (bound || 'unknown'));
      assert.ok(f.start('', 3));
      const a = f.state();
      let b, rows;
      assert.ok(beforeOpen(f.lock, () => {
        assert.ok(f.start('', 0));
        if (bound) assert.ok(f.start(bound, 1));
        b = f.state();
        rows = f.rows();
        assert.notEqual(b.ownerGen, a.ownerGen);
        assert.equal(b.activeTurn, f.token(bound));
      }, () => f.spawn('X')));
      assert.deepEqual(f.state(), b);
      if (bound !== 'X') assert.deepEqual(f.rows(), rows);
      else assert.deepEqual(f.rows().slice(rows.length).map(row => [row.ev, row.turnV1]),
        [['PreToolUse', f.token('X')], ['PostToolUse', f.token('X')]]);
      assert.ok(f.stop(bound || 'B') && f.state().finished);
      assert.equal(f.rows().at(-1).turnV1, f.token(bound || 'B'));
    }
    const f = stopFixture('tool-no-op');
    assert.ok(f.start('X') && f.spawn('X'));
    const repeat = () => {
      const prior = f.state(), count = f.rows().length;
      assert.ok(f.spawn('X'));
      assert.deepEqual(f.state(), prior);
      assert.deepEqual(f.rows().slice(count).map(row => [row.ev, row.turnV1]),
        [['PreToolUse', f.token('X')], ['PostToolUse', f.token('X')]]);
    };
    duringQueue(f, () => f.childStop(), repeat); // Existing named slot with a live lease.
    assert.deepEqual(f.state().stoppedChildren, [f.child]);
    repeat(); // Same registration after its tombstone was published.
  });

  for (const absent of [false, true]) check('P2-06: share the inactive parent generation, absent=' + absent, () => {
    const f = stopFixture('shared-reservation-' + absent), second = trackSid(f.child + '-2');
    const child = (hookEventName, conversationId) => f.send(hookEventName, {
      conversationId, isSubagent: true, parentConversationId: f.id, rootConversationId: f.id, fullyIdle: true,
    });
    if (!absent) {
      assert.ok(f.send('SessionStart'));
      assert.ok(!f.state().active && !f.state().ownerGen);
    }
    assert.ok(beforeOpen(f.lock, () => assert.ok(child('SessionStart', f.child)),
      () => child('SessionStart', second)));
    const gen = f.state().ownerGen;
    assert.match(gen, /^[a-f0-9]{24}$/);
    for (const sid of [f.child, second]) assert.equal(f.state(sid).parentOwnerGen, gen);
    assert.ok(f.send('SessionStart') && f.start('A') && f.spawn('A', f.child, 'One') && f.spawn('A', second, 'Two'));
    assert.equal(f.state().ownerGen, gen);
    assert.deepEqual([f.child, second].map(sid => f.state(sid).parentRegistrationId), f.state().registrationIds);
    assert.ok(child('Stop', second) && f.childStop());
    assert.deepEqual(f.state().subagents, []);
    assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStop').map(row => row.agent), ['Two', 'One']);
  });

  check('P2-05: a rejected parent open stays isolated until an explicit named binding', () => {
    for (const explicit of [false, true]) {
      const f = stopFixture('rejected-child-' + explicit);
      const child = { conversationId: f.child, isSubagent: true, parentConversationId: f.id,
        rootConversationId: explicit ? f.id : '' };
      assert.ok(f.start('A'));
      assert.ok(beforeOpen(f.file, () => assert.ok(f.start('B') && f.spawn('B', '', 'Anonymous')),
        () => f.send('SessionStart', child)));
      const b = f.state();
      assert.equal(f.state(f.child).parentRejected, true);
      assert.ok(f.childStop() && f.send('SessionStart', child) && f.send('PreInvocation', child) && f.childStop());
      assert.deepEqual(f.state(), b);
      assert.equal(f.state(f.child).parentRejected, true);
      assert.ok(!f.rows().some(row => row.ev === 'SubagentStop'));
      assert.ok(f.spawn('B', f.child, 'Named'));
      assert.ok(!f.state(f.child).parentRejected);
      assert.equal(f.state(f.child).parentOwnerGen, b.ownerGen);
      assert.ok(f.childStop());
      assert.deepEqual(f.state().pendingSubagents, ['Anonymous']);
      assert.ok(f.stop('B'));
      assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStop').map(row => row.agent), ['Named', 'Anonymous']);
    }
  });

  check('P2-05: a roleless SessionStart preserves parent rejection until named rebind', () => {
    const f = stopFixture('roleless-rejected');
    assert.ok(f.start('A'));
    assert.ok(beforeOpen(f.file, () => assert.ok(f.start('B') && f.spawn('B', '', 'Anonymous')),
      () => f.send('SessionStart', { conversationId: f.child, isSubagent: true, parentConversationId: f.id })));
    const rejected = f.state(f.child), b = f.state(), rows = f.rows();
    assert.ok(rejected.parentRejected && rejected.role === 'subagent');
    assert.ok(agy.forward({ hookEventName: 'SessionStart', conversationId: f.child }, dummyExe, f.dir));
    assert.deepEqual(f.state(f.child), rejected);
    assert.ok(f.childStop());
    assert.deepEqual(f.state(), b);
    assert.deepEqual(f.rows(), rows);
    assert.ok(f.spawn('B', f.child, 'Named'));
    assert.ok(!f.state(f.child).parentRejected && f.childStop());
    assert.deepEqual(f.state().pendingSubagents, ['Anonymous']);
    assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStop').map(row => row.agent), ['Named']);
    const ordinary = stopFixture('roleless-reset');
    assert.ok(ordinary.send('SessionStart') && fs.existsSync(ordinary.file));
    assert.ok(agy.forward({ hookEventName: 'SessionStart', conversationId: ordinary.id }, dummyExe, ordinary.dir));
    assert.ok(!fs.existsSync(ordinary.file));
  });

  check('P2-09: early children pin the parent before any anonymous or named registration', () => {
    for (const cold of [false, true]) for (const handoff of [false, true]) for (const named of [false, true]) {
      const f = stopFixture('early-' + [cold, handoff, named].map(Number).join(''));
      if (!cold) assert.ok(f.start('A'));
      assert.ok(f.send('SessionStart', { conversationId: f.child, isSubagent: true,
        parentConversationId: f.id, rootConversationId: f.id }));
      const child = f.state(f.child);
      assert.equal(child.claimedOnRoot, f.id);
      assert.equal(child.parentRegistrationId, '');
      assert.match(child.parentOwnerGen, /^[a-f0-9]{24}$/);
      if (cold) {
        assert.ok(!f.state().active && !f.rows().length);
        if (named) assert.ok(f.send('SessionStart'));
        assert.ok(f.start('A'));
      }
      assert.equal(f.state().ownerGen, child.parentOwnerGen);
      if (handoff) assert.ok(f.start('B'));
      const turn = handoff ? 'B' : 'A';
      assert.ok(f.spawn(turn, named ? f.child : '', 'Late slot'));
      const root = f.state();
      assert.ok(f.childStop());
      if (handoff) {
        assert.notEqual(root.ownerGen, child.parentOwnerGen);
        assert.deepEqual(f.state(), root);
        assert.deepEqual(f.state(f.child), child);
        assert.ok(!f.rows().some(row => row.ev === 'SubagentStop'));
      } else {
        assert.deepEqual(f.state().subagents, []);
        assert.equal(f.state(f.child).parentRegistrationId, root.registrationIds[0]);
        assert.equal(f.rows().filter(row => row.ev === 'SubagentStop').length, 1);
      }
      assert.ok(f.stop(turn));
      assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStop').map(row => row.turnV1), [f.token(turn)]);
    }
    const f = stopFixture('early-root-race');
    assert.ok(f.start('A'));
    const a = f.state();
    assert.ok(beforeOpen(f.lock, () => {
      assert.ok(f.start('B') && f.spawn('B', ''));
    }, () => f.send('SessionStart', { conversationId: f.child, isSubagent: true, parentConversationId: f.id })));
    assert.equal(f.state(f.child).parentOwnerGen, a.ownerGen);
    const b = f.state();
    assert.ok(f.childStop());
    assert.deepEqual(f.state(), b);
    assert.ok(f.stop('B'));
    assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStop').map(row => row.turnV1), [f.token('B')]);
  });

  check('P2-09: first and duplicate child Stops pin both root generation and registration', () => {
    for (const mode of ['first', 'duplicate', 'before-read', 'same-owner']) {
      const f = stopFixture('rebind-' + mode);
      const duplicate = mode === 'duplicate' || mode === 'before-read';
      assert.ok(f.start('A') && f.spawn('A'));
      const a = f.state();
      if (duplicate) assert.ok(f.childStop());
      const prior = f.state(f.child);
      assert.equal(prior.stoppedForParent, duplicate);
      assert.equal(prior.parentOwnerGen, a.ownerGen);
      assert.equal(prior.parentRegistrationId, a.registrationIds[0]);
      const next = mode === 'same-owner' ? 'A' : 'B';
      let root, child;
      assert.ok(beforeOpen(mode === 'before-read' ? f.file : f.lock, () => {
        assert.ok(f.start(next) && f.spawn(next, f.child, 'Replacement'));
        root = f.state();
        child = f.state(f.child);
        assert.notEqual(child.parentRegistrationId, prior.parentRegistrationId);
        assert.equal(child.parentRegistrationId, root.registrationIds[0]);
        assert.ok(!child.stoppedForParent);
      }, () => f.childStop()));
      assert.deepEqual(f.state(), root);
      assert.deepEqual(f.state(f.child), child);
      const stopped = () => f.rows().filter(x => x.ev === 'SubagentStop').map(x => [x.agent, x.turnV1]);
      const earlier = duplicate ? [['Worker', f.token('A')]] : [];
      assert.deepEqual(stopped(), earlier);
      assert.ok(f.childStop() && f.childStop() && f.stop(next));
      assert.deepEqual(stopped(), [...earlier, ['Replacement', f.token(next)]]);
    }
  });

  check('P2-08: retry only failed initial reads, including replacements, parse failures and child/root reads', () => {
    const f = stopFixture('initial-reads');
    assert.ok(f.start('A'));
    const edit = { toolCall: { name: 'edit_file', args: { Path: 'a.js' } } };
    function transient(file, code, run, attempts = 1) {
      const open = fs.openSync, read = fs.readSync;
      let failures = 0, changed, marked;
      try {
        fs.openSync = (name, ...args) => {
          if (path.basename(name) === path.basename(file) && !fs.existsSync(file + '.tmp.publish') &&
              failures < attempts) {
            failures++;
            if (code === 'replace') changed = agy.writeStateAtomic(file, { ...f.state(), lastInvocationNum: 7 });
            else if (code === 'parse') {
              marked = open(name, ...args);
              return marked;
            } else throw Object.assign(new Error('transient read'), { code });
          }
          return open(name, ...args);
        };
        fs.readSync = (fd, bytes, ...args) => {
          const n = read(fd, bytes, ...args);
          if (fd === marked && n) { marked = undefined; bytes[0] = 33; }
          return n;
        };
        assert.ok(run(), code + ' must recover the callback');
      } finally { fs.openSync = open; fs.readSync = read; }
      assert.equal(failures, attempts);
      if (code === 'replace') assert.ok(changed);
    }
    transient(f.file, 'EBUSY', () => f.start('B'), 2);
    transient(f.file, 'replace', () => f.spawn('B'));
    assert.equal(f.state().lastInvocationNum, 7);
    assert.deepEqual(f.state().subagents, ['Worker']);
    transient(f.file, 'EBUSY', () => f.spawn('B', '', 'Pending'));
    transient(f.file, 'EACCES', () => f.send('PreToolUse', edit));
    transient(f.file, 'EPERM', () => f.send('PostToolUseFailure', { ...edit, error: 'failed' }));
    transient(agy.stateFile(f.child), 'parse', () => f.childStop());
    assert.ok(f.spawn('B', f.child + '-2', 'Other'));
    transient(f.file, 'EBUSY', () => f.send('Stop', { conversationId: f.child + '-2', isSubagent: true,
      parentConversationId: f.id, rootConversationId: f.id, fullyIdle: true }));
    transient(f.file, 'parse', () => f.stop('B'));
    assert.deepEqual(f.rows().filter(x => x.ev === 'UserPromptSubmit').map(x => x.turnV1), [f.token('A'), f.token('B')]);
    assert.deepEqual(f.rows().filter(x => x.ev === 'SubagentStop').map(x => x.agent), ['Worker', 'Other', 'Pending']);
    assert.equal(f.rows().filter(x => x.ev === 'PostToolUseFailure').length, 1);
    assert.equal(f.rows().filter(x => x.ev === 'Stop').length, 1);
    const open = fs.openSync, before = f.state();
    let tries = 0;
    try {
      fs.openSync = (name, ...args) => {
        if (path.basename(name) === path.basename(f.file)) {
          tries++;
          throw Object.assign(new Error('still busy'), { code: 'EBUSY' });
        }
        return open(name, ...args);
      };
      assert.equal(f.start('C'), false);
    } finally { fs.openSync = open; }
    assert.equal(tries, 3);
    assert.deepEqual(f.state(), before);
  });

  check('P2-08: transient directory walks and creation retry from scratch on both hook paths', () => {
    const lstat = fs.lstatSync, mkdir = fs.mkdirSync;
    for (const prepared of [false, true]) for (const code of ['EBUSY', 'EACCES', 'EPERM', 'EMFILE', 'ENFILE', 'EAGAIN']) {
      const f = stopFixture('walk-' + prepared + '-' + code);
      const run = () => prepared ? f.send('PostToolUse', { toolCall: { name: 'edit_file' } }) : f.start('A');
      const target = ['EMFILE', 'ENFILE'].includes(code) ? f.dir : agyStateDir;
      let attempts = 0;
      try {
        fs.lstatSync = (name, options) => {
          if (name === path.resolve(target) && options?.throwIfNoEntry === false && ++attempts === 1)
            throw Object.assign(new Error('directory is busy'), { code });
          return lstat(name, options);
        };
        assert.ok(run());
      } finally { fs.lstatSync = lstat; }
      assert.equal(attempts, 2);
      assert.equal(fs.existsSync(f.file), !prepared);
      assert.equal(f.rows().at(-1).ev, prepared ? 'PostToolUse' : 'UserPromptSubmit');
    }
    for (const prepared of [false, true]) {
      const f = stopFixture('mkdir-' + prepared);
      const run = () => prepared ? f.send('PostToolUse', { toolCall: { name: 'read_file' } }) : f.start('A');
      let attempts = 0;
      try {
        fs.mkdirSync = (name, ...args) => {
          if (path.basename(name) === path.basename(f.dir) && ++attempts === 1)
            throw Object.assign(new Error('sharing violation'), { code: 'EACCES' });
          return mkdir(name, ...args);
        };
        assert.ok(run());
      } finally { fs.mkdirSync = mkdir; }
      assert.equal(attempts, 2);
      attempts = 0;
      try {
        fs.lstatSync = (name, ...args) => {
          if (name === path.resolve(agyStateDir)) {
            attempts++;
            throw Object.assign(new Error('still busy'), { code: 'EBUSY' });
          }
          return lstat(name, ...args);
        };
        assert.equal(run(), false);
      } finally { fs.lstatSync = lstat; }
      assert.equal(attempts, 3);
    }
  });

  check('P2-08: unsafe state directories fail once without retry or queue creation', () => {
    const saved = process.env.FIREFLY_AGY_STATE_DIR, lstat = fs.lstatSync, wait = Atomics.wait;
    const link = path.join(tmpDir, 'walk-link'), file = path.join(tmpDir, 'walk-file');
    fs.writeFileSync(file, 'untouched');
    fs.symlinkSync(agyStateDir, link, process.platform === 'win32' ? 'junction' : 'dir');
    try {
      const traversal = agyStateDir + path.sep + '..' + path.sep + 'agy-state';
      for (const target of [link, file, traversal]) for (const prepared of [false, true]) {
        const f = stopFixture('unsafe-walk-' + prepared);
        process.env.FIREFLY_AGY_STATE_DIR = target;
        let attempts = 0, waits = 0;
        fs.lstatSync = (name, ...args) => {
          if (name === path.resolve(target)) attempts++;
          return lstat(name, ...args);
        };
        Atomics.wait = () => { waits++; return 'timed-out'; };
        assert.equal(prepared ? f.send('PostToolUse', { toolCall: { name: 'edit_file' } }) : f.start('A'), false);
        assert.equal(attempts, target === traversal ? 0 : 1);
        assert.equal(waits, 0);
        assert.ok(!fs.existsSync(f.dir));
      }
      assert.equal(fs.readFileSync(file, 'utf8'), 'untouched');
    } finally {
      fs.lstatSync = lstat;
      Atomics.wait = wait;
      process.env.FIREFLY_AGY_STATE_DIR = saved;
      removeDirectoryLink(link);
    }
  });

  // The outer caller has released its publication stage and is about to
  // acquire the queue. Advance a virtual clock only on real lock contention.
  function duringQueue(f, run, interrupt, fail, expected = !fail) {
    const now = Date.now, open = fs.openSync;
    let clock = now(), timeouts = 0;
    try {
      Date.now = () => clock;
      fs.openSync = (name, ...args) => {
        try { return open(name, ...args); }
        catch (err) {
          if (err.code === 'EEXIST' && path.basename(name) === path.basename(f.lock)) {
            clock += 151;
            timeouts++;
          }
          throw err;
        }
      };
      const result = beforeOpen('events.jsonl.lock', () => {
        assert.ok(!fs.existsSync(f.file + '.tmp.publish'));
        const claimed = f.state();
        const lease = claimed.stopClaim || claimed.settlementClaims[claimed.registrationIds[0]];
        assert.match(lease.claimId, /^[a-f0-9]{24}$/);
        assert.ok(lease.claimUntil > clock + 500 && lease.claimUntil <= clock + 2000);
        interrupt(claimed, ms => { clock += ms; });
      }, run, fail);
      assert.equal(result, expected);
      return timeouts;
    } finally { Date.now = now; fs.openSync = open; }
  }

  check('P2-01: a cold wire reservation survives handoff even before a delivery marker exists', () => {
    const f = stopFixture('cold-before-queue');
    duringQueue(f, () => f.stop('X'), claimed => {
      assert.ok(!claimed.active && claimed.stopClaim && claimed.activeTurn === f.token('X'));
      assert.ok(f.start('B') && f.start('X'));
      assert.equal(f.state().activeTurn, f.token('B'));
      assert.deepEqual(f.state().finishedTurns, [f.token('X')]);
    });
    assert.deepEqual(f.rows().map(row => row.turnV1), [f.token('B')]);
    const retry = stopFixture('cold-self');
    duringQueue(retry, () => retry.stop('X'), () => {}, true);
    assert.ok(retry.start('X'));
    assert.deepEqual(retry.state().finishedTurns, []);
    assert.equal(retry.state().activeTurn, retry.token('X'));
  });

  check('P2-01: archive a wire ID bound after Stop reserved the same generation', () => {
    for (const recover of [false, true]) {
      const f = stopFixture('late-wire-merge-' + recover), wire = 'private-late-X';
      assert.ok(f.start('', 1));
      const history = Array.from({ length: 16 }, (_, i) => f.token('older-' + i));
      assert.ok(agy.writeStateAtomic(f.file, { ...f.state(), finishedTurns: history }));
      const reserveAndBind = () => duringQueue(f, () => f.stop(''), claimed => {
        assert.ok(claimed.stopClaim && !claimed.activeTurn);
        assert.ok(f.start(wire, 2));
        const bound = f.state();
        assert.equal(bound.ownerGen, claimed.ownerGen);
        assert.deepEqual(bound.stopClaim, claimed.stopClaim);
        assert.equal(bound.activeTurn, f.token(wire));
      }) === 1; // One nested state-lock timeout.
      if (recover) {
        const { marker } = exhaustCompletion(f, reserveAndBind);
        assert.ok(f.stop('') && !fs.existsSync(marker));
      } else assert.ok(reserveAndBind());
      assert.ok(f.state().finished && !f.state().stopClaim);
      assert.deepEqual(f.rows().map(row => row.ev), ['UserPromptSubmit', 'Stop']);
      assert.deepEqual(f.state().finishedTurns, [...history.slice(1), f.token(wire)]);
      assert.ok(f.start('B'));
      const b = f.state(), rows = f.rows();
      assert.ok(f.start(wire, 3));
      assert.deepEqual(f.state(), b);
      assert.deepEqual(f.rows(), rows);
      assert.equal(b.activeTurn, f.token('B'));
      assert.ok(!b.finishedTurns.includes(b.activeTurn));
      assert.ok(f.stop('B'));
      assert.doesNotMatch(fs.readFileSync(f.file, 'utf8'), /private-late-X|same private prompt/);
    }
  });

  check('P2-07/10: queue veto precedes timestamps and writes, and releases the lock', () => {
    const f = stopFixture('queue-veto'), queue = path.join(f.dir, 'events.jsonl');
    const rec = { hook_event_name: 'Stop', session_id: f.id };
    for (const veto of [false, { ok: false, reason: 'lost' }]) {
      let checks = 0, sampled = false, locked;
      const result = petEvent.appendEvents([rec], {
        data: f.dir, get ts() { sampled = true; return 1; },
        beforeWrite() { checks++; locked = fs.existsSync(queue + '.lock'); return veto; },
      });
      assert.ok(result.aborted && !result.written && locked && !sampled);
      if (veto) assert.equal(result.reason, 'lost');
      assert.equal(checks, 1);
      assert.ok(!fs.existsSync(queue) && !fs.existsSync(queue + '.lock'));
    }
    assert.equal(petEvent.appendEvents(rec, { data: f.dir, ts: 11 }), true);
    const bytes = fs.readFileSync(queue);
    assert.ok(petEvent.appendEvents(rec, { data: f.dir, beforeWrite: () => null }).aborted);
    assert.deepEqual(fs.readFileSync(queue), bytes);
    assert.ok(!fs.existsSync(queue + '.lock'));
  });

  check('P2-10: an expired child cannot append after the parent reclaims its registration', () => {
    for (const named of [false, true]) {
      const f = stopFixture('expired-writer-' + named);
      assert.ok(f.start('A') && f.spawn('A', named ? f.child : ''));
      let done;
      duringQueue(f, () => f.childStop(), (claimed, advance) => {
        advance(2001);
        assert.ok(f.stop('A'));
        done = f.state();
        assert.ok(done.finished && !done.settlementClaims && !done.subagents.length);
      }, false, false);
      assert.deepEqual(f.state(), done);
      assert.deepEqual(f.rows().filter(row => row.ev.endsWith('Stop')).map(row => row.ev), ['SubagentStop', 'Stop']);
    }
  });

  check('P2-07: after state publication a successor prompt excludes a paused unnumbered Stop', () => {
    const f = stopFixture('queue-handoff');
    assert.ok(f.start(''));
    let successor, published;
    const timeouts = duringQueue(f, () => f.stop(''), claimed => {
      assert.ok(claimed.stopClaim && !claimed.activeTurn);
      assert.ok(beforeOpen('events.jsonl.lock', () => {
        published = f.state();
        assert.notEqual(published.ownerGen, claimed.ownerGen);
        assert.equal(published.lastInputHash, promptDigest('different private input'));
        assert.equal(f.rows().length, 1);
      }, () => f.send('PreInvocation', { lastUserInput: 'different private input' })));
      successor = f.state();
      assert.deepEqual(published, successor);
    });
    assert.equal(timeouts, 1);
    assert.deepEqual(f.state(), successor);
    assert.deepEqual(f.rows().map(row => row.ev), ['UserPromptSubmit', 'UserPromptSubmit']);
    assert.ok(f.stop('') && f.state().finished);
    assert.deepEqual(f.rows().map(row => row.ev), ['UserPromptSubmit', 'UserPromptSubmit', 'Stop']);
  });

  check('P2-03: reopen a replaced queue-time snapshot only for the same owner and exact lease', () => {
    for (const parent of [true, false]) for (const mode of ['metadata', 'owner', 'lease', 'deadline', 'hardlink', 'junction']) {
      const f = stopFixture('validate-' + parent + '-' + mode);
      assert.ok(f.start('A') && f.spawn('A'));
      const open = fs.openSync, lock = path.join(f.dir, 'events.jsonl.lock'), link = path.join(f.dir, 'other');
      const unsafe = mode === 'hardlink' || mode === 'junction';
      let attempts = 0, changed, failure, linked = false;
      try {
        fs.openSync = function intercept(name, ...args) {
          if (path.basename(name) === path.basename(f.file) && fs.existsSync(lock) && ++attempts === 1) {
            fs.openSync = open;
            try {
              changed = f.state();
              const claim = changed.stopClaim || changed.settlementClaims[changed.registrationIds[0]];
              if (mode === 'hardlink') fs.linkSync(f.file, link);
              else if (mode === 'junction') {
                fs.renameSync(f.file, link);
                fs.symlinkSync(f.dir, f.file, process.platform === 'win32' ? 'junction' : 'dir');
                linked = true;
              } else {
                if (mode === 'owner') changed.ownerGen = promptDigest(changed.ownerGen).slice(0, 24);
                if (mode === 'lease') claim.claimId = promptDigest(claim.claimId).slice(0, 24);
                if (mode === 'deadline') claim.claimUntil--;
                changed.lastInvocationNum = 9;
                assert.ok(agy.writeStateAtomic(f.file, changed));
              }
            } catch (err) { failure = err; }
            finally { fs.openSync = intercept; }
          }
          return open(name, ...args);
        };
        const result = parent ? f.stop('A') : f.childStop();
        if (failure) throw failure;
        assert.equal(result, !unsafe);
        assert.equal(attempts, unsafe ? 1 : 2);
        assert.ok(!fs.existsSync(lock));
        const events = f.rows().filter(row => row.ev.endsWith('Stop')).map(row => row.ev);
        if (mode === 'metadata') {
          assert.deepEqual(events, parent ? ['SubagentStop', 'Stop'] : ['SubagentStop']);
          assert.ok(!f.state().stopClaim && !f.state().settlementClaims);
          if (!parent) assert.equal(f.state().lastInvocationNum, 9);
        } else {
          assert.deepEqual(events, []);
          if (linked) assert.ok(fs.lstatSync(f.file).isSymbolicLink());
          assert.deepEqual(linked ? JSON.parse(fs.readFileSync(link, 'utf8')) : f.state(), changed);
        }
      } finally {
        fs.openSync = open;
        if (linked) removeDirectoryLink(f.file);
        if (mode === 'junction' && fs.existsSync(link)) fs.renameSync(link, f.file);
        else if (fs.existsSync(link)) fs.unlinkSync(link);
      }
    }
  });

  check('P2-03: recheck the settlement path and link count after reading the verified fd', () => {
    for (const parent of [true, false]) for (const mode of ['lease', 'hardlink', 'metadata', 'churn']) {
      const f = stopFixture('after-open-' + parent + '-' + mode);
      assert.ok(f.start('A') && f.spawn('A'));
      const read = fs.readSync, wait = Atomics.wait, now = Date.now;
      const lock = path.join(f.dir, 'events.jsonl.lock'), link = path.join(f.dir, 'old-state');
      let reads = 0, waits = 0, failure, changed, until;
      try {
        Atomics.wait = () => { waits++; return 'timed-out'; };
        duringQueue(f, () => parent ? f.stop('A') : f.childStop(), claimed => {
          changed = claimed;
          const lease = claimed.stopClaim || claimed.settlementClaims[claimed.registrationIds[0]];
          until = lease.claimUntil;
          // The only read under this queue lock is the settlement snapshot.
          fs.readSync = (fd, ...args) => {
            if (fs.existsSync(lock) && (++reads === 1 || mode === 'churn')) {
              try {
                if (mode === 'hardlink') fs.linkSync(f.file, link);
                else {
                  if (mode === 'lease') lease.claimId = (lease.claimId[0] === 'a' ? 'b' : 'a').repeat(24);
                  claimed.lastInvocationNum = 10 + reads;
                  // Retain a single link to the old fd so an fstat alone cannot detect the swap.
                  fs.renameSync(f.file, link);
                  assert.ok(agy.writeStateAtomic(f.file, claimed));
                }
              } catch (err) { failure = err; }
            }
            return read(fd, ...args);
          };
        }, false, mode === 'lease' || mode === 'metadata');
        if (failure) throw failure;
        assert.equal(reads, mode === 'hardlink' ? 1 : mode === 'churn' ? 3 : 2);
        assert.equal(waits, reads - 1);
        assert.ok(!fs.existsSync(lock));
        if (mode === 'lease' || mode === 'hardlink') assert.deepEqual(f.state(), changed);
        if (mode !== 'metadata') assert.ok(!f.rows().some(row => row.ev.endsWith('Stop')));
        else assert.equal(f.rows().filter(row => row.ev === 'SubagentStop').length, 1);
      } finally {
        fs.readSync = read;
        Atomics.wait = wait;
        if (fs.existsSync(link)) fs.unlinkSync(link);
      }
      try {
        Date.now = () => until + 1;
        assert.ok(f.stop('A'));
      } finally { Date.now = now; }
      assert.deepEqual(f.rows().filter(row => row.ev.endsWith('Stop')).map(row => row.ev), ['SubagentStop', 'Stop']);
    }
  });

  check('P2-03/10: queue-time authority requires our exact claim and bounded transient retries', () => {
    for (const parent of [true, false]) {
      const f = stopFixture('queue-foreign-' + parent);
      assert.ok(f.start('A') && f.spawn('A'));
      let replacement;
      duringQueue(f, () => parent ? f.stop('A') : f.childStop(), claimed => {
        const lease = claimed.stopClaim || claimed.settlementClaims[claimed.registrationIds[0]];
        lease.claimId = (lease.claimId[0] === 'a' ? 'b' : 'a').repeat(24);
        replacement = claimed;
        assert.ok(agy.writeStateAtomic(f.file, replacement));
      });
      assert.deepEqual(f.state(), replacement);
      assert.ok(!f.rows().some(row => row.ev.endsWith('Stop')));
    }
    for (const code of ['EBUSY', 'EPERM', 'ENOENT', 'EIO']) {
      const f = stopFixture('queue-read-' + code), open = fs.openSync;
      assert.ok(f.start('A'));
      let attempts = 0;
      try {
        fs.openSync = (name, ...args) => {
          if (path.basename(name) === path.basename(f.file) && fs.existsSync(path.join(f.dir, 'events.jsonl.lock')) &&
              ++attempts < 3) throw Object.assign(new Error('validation failed'), { code });
          return open(name, ...args);
        };
        assert.equal(f.stop('A'), code !== 'EIO');
      } finally { fs.openSync = open; }
      assert.equal(attempts, code === 'EIO' ? 1 : 3);
      assert.ok(!f.state().stopClaim);
      if (code === 'EIO') assert.ok(f.state().active && !f.state().finished && f.stop('A'));
      assert.equal(f.rows().filter(row => row.ev === 'Stop').length, 1);
    }
    const f = stopFixture('queue-retry-expiry'), now = Date.now;
    assert.ok(f.start('A'));
    let clock = now();
    try {
      Date.now = () => clock;
      assert.equal(beforeOpen('events.jsonl', () => { clock += 2001; }, () => f.stop('A'), 'EBUSY'), false);
    } finally { Date.now = now; }
    assert.ok(f.state().active && !f.state().stopClaim);
    assert.deepEqual(f.rows().map(row => row.ev), ['UserPromptSubmit']);
    assert.ok(f.stop('A'));
    assert.deepEqual(f.rows().map(row => row.ev), ['UserPromptSubmit', 'Stop']);
  });

  check('P2-04: 100 unnumbered child settlements precede the next prompt within and across queue files', () => {
    const now = Date.now, t = now();
    for (const split of [false, true]) for (const delay of [0, 10]) {
      const f = stopFixture('batch-order-' + split + '-' + delay);
      const queue = path.join(f.dir, 'events.jsonl'), processing = path.join(f.dir, 'events.processing.jsonl');
      const roles = Array.from({ length: 100 }, (_, i) => 'Worker-' + i);
      let clock = t;
      try {
        Date.now = () => clock;
        assert.ok(f.start('', 3));
        assert.ok(agy.writeStateAtomic(f.file, { ...f.state(), pendingSubagents: roles, subagents: roles }));
        assert.ok(f.stop(''));
        if (split) fs.renameSync(queue, processing);
        assert.ok(beforeOpen('events.jsonl.lock', () => { clock += delay; },
          () => f.send('PreInvocation', { cwd: 'B', lastUserInput: 'next private prompt' })));
      } finally { Date.now = now; }
      // Pipeline drains processing before claiming events. Within each source
      // OrderBy(Time) and the external merge preserve the original line ordinal.
      const replay = (split ? [processing, queue] : [queue]).flatMap(file =>
        fs.readFileSync(file, 'utf8').trim().split('\n').map((line, ordinal) => ({ ...JSON.parse(line), ordinal }))
          .sort((a, b) => a.ts - b.ts || a.ordinal - b.ordinal));
      assert.deepEqual(replay.map(row => row.ev), ['UserPromptSubmit', ...roles.map(() => 'SubagentStop'),
        'Stop', 'UserPromptSubmit']);
      assert.deepEqual(replay.slice(1, -2).map(row => row.agent), roles);
      assert.ok(replay.slice(0, -1).every(row => row.ts === t && !row.turnV1));
      assert.equal(replay.at(-1).cwd, 'B');
      assert.equal(replay.at(-1).ts, t + delay);
    }
  });

  check('P2-10: childless Stops are exclusive through timeout, expiry, queue failure and retry', () => {
    for (const mode of ['contended', 'expired', 'failed']) {
      const f = stopFixture('childless-' + mode);
      const wire = mode === 'failed' ? 'late-wire-after-failure' : '';
      assert.ok(f.start(''));
      const timeouts = duringQueue(f, () => f.stop(wire), (claimed, advance) => {
        assert.ok(!claimed.subagents.length && claimed.stopClaim.mode === 'all');
        if (mode === 'expired') advance(2001);
        assert.ok(f.stop(wire));
        if (mode !== 'expired') {
          assert.deepEqual(f.state(), claimed);
          assert.ok(!f.rows().some(row => row.ev === 'Stop'));
        }
      }, mode === 'failed', mode === 'contended');
      assert.equal(timeouts, 1);
      if (mode === 'failed') {
        const pending = f.state();
        assert.ok(pending.active && !pending.finished && !pending.stopClaim);
        assert.deepEqual(pending.finishedTurns, []);
        assert.equal(pending.activeTurn, f.token(wire));
        assert.ok(!fs.readFileSync(f.file, 'utf8').includes(wire));
      }
      assert.ok(f.stop(wire) && f.stop(wire) && f.state().finished);
      assert.deepEqual(f.rows().map(row => row.ev), ['UserPromptSubmit', 'Stop']);
    }
  });

  check('P2-10: either Stop can claim first, including a pending child and an independent sibling', () => {
    for (const parentFirst of [true, false]) for (const named of [true, false]) {
      const f = stopFixture('lease-' + parentFirst + '-' + named);
      assert.ok(f.start('A') && f.spawn('A', named ? f.child : '') && f.spawn('A', '', 'Sibling'));
      const parent = () => f.stop('A'), child = () => f.childStop();
      const timeouts = duringQueue(f, parentFirst ? parent : child, claimed => {
        const [id] = claimed.registrationIds;
        if (parentFirst) {
          assert.equal(claimed.stopClaim.batch, promptDigest(claimed.registrationIds.join('')));
          assert.ok(!claimed.settlementClaims);
        } else assert.deepEqual(Object.keys(claimed.settlementClaims), [id]);
        assert.ok(parentFirst ? child() : parent());
        const other = f.state();
        if (parentFirst) assert.deepEqual(other, claimed);
        else {
          assert.ok(other.finished && !other.active && !other.stopClaim);
          assert.deepEqual(other.subagents, ['Worker']);
          assert.deepEqual(other.registrationIds, [id]);
          assert.deepEqual(other.settlementClaims, claimed.settlementClaims);
        }
        assert.ok(!f.rows().some(x => x.ev === 'SubagentStop' && x.agent === 'Worker'));
      });
      assert.equal(timeouts, parentFirst ? 1 : 0);
      assert.ok(child() && parent());
      const done = f.state();
      assert.ok(done.finished && !done.active && !done.stopClaim && !done.settlementClaims);
      assert.deepEqual(done.subagents, []);
      assert.deepEqual(f.rows().filter(x => x.ev === 'SubagentStop').map(x => x.agent).sort(), ['Sibling', 'Worker']);
      assert.equal(f.rows().filter(x => x.ev === 'Stop').length, 1);
    }
  });

  check('P2-10: settlement and rollback leave a successor and its reused child untouched', () => {
    for (const parentFirst of [true, false]) for (const fail of [true, false]) {
      const f = stopFixture('lease-reuse-' + parentFirst + '-' + fail);
      assert.ok(f.start('', 3) && f.spawn('', f.child, 'Original'));
      let root, child;
      const timeouts = duringQueue(f, () => parentFirst ? f.stop('') : f.childStop(), claimed => {
        assert.ok(f.start('', 0) && f.spawn('', f.child, 'Replacement'));
        root = f.state();
        child = f.state(f.child);
        assert.notEqual(root.ownerGen, claimed.ownerGen);
        assert.notEqual(root.registrationIds[0], claimed.registrationIds[0]);
        assert.equal(child.parentOwnerGen, root.ownerGen);
        assert.ok(!root.settlementClaims && !root.stopClaim && !root.stoppedChildren.length);
      }, fail);
      assert.equal(timeouts, parentFirst ? 2 : 0);
      assert.deepEqual(f.state(), root);
      assert.deepEqual(f.state(f.child), child);
      assert.ok(f.childStop() && f.stop(''));
      assert.deepEqual(f.rows().filter(x => x.ev === 'SubagentStop').map(x => x.agent), ['Replacement']);
      assert.equal(f.rows().filter(x => x.ev === 'Stop').length, 1);
    }
  });

  check('P2-10: failed queue writes roll back only owned leases and allow either retry', () => {
    for (const parentFirst of [true, false]) for (const retryParent of [true, false]) {
      const f = stopFixture('retry-' + parentFirst + '-' + retryParent);
      assert.ok(f.start('A') && f.spawn('A'));
      const original = f.state();
      const parent = () => f.stop('A'), child = () => f.childStop();
      duringQueue(f, parentFirst ? parent : child, () => {
        assert.ok(parentFirst ? child() : parent());
      }, true);
      const retry = f.state();
      assert.equal(retry.finished, !parentFirst);
      assert.ok(!retry.stopClaim && !retry.settlementClaims && !f.state(f.child).stoppedForParent);
      assert.deepEqual(retry.registrationIds, original.registrationIds);
      assert.ok(!f.rows().some(x => x.ev === 'SubagentStop'));
      assert.ok(retryParent ? parent() : child());
      assert.ok(parent() && child());
      assert.deepEqual(f.state().subagents, []);
      assert.deepEqual(f.rows().filter(x => x.ev === 'SubagentStop').map(x => x.agent), ['Worker']);
      assert.equal(f.rows().filter(x => x.ev === 'Stop').length, 1);
    }
  });

  check('P2-10: resume a short settlement write under one lock and roll back an exhausted prefix', () => {
    for (const mode of ['EBUSY', 'EAGAIN', 'exhausted', 'close', 'foreign']) {
      const f = stopFixture('short-batch-' + mode), queue = path.join(f.dir, 'events.jsonl');
      assert.ok(f.start('A') && f.spawn('A', f.child, 'r1') && f.spawn('A', '', 'r2'));
      const before = fs.readFileSync(queue), ids = f.state().registrationIds;
      const open = fs.openSync, write = fs.writeSync, close = fs.closeSync, wait = Atomics.wait, now = Date.now;
      const clock = now(), slices = [];
      let queueFd, locks = 0, opens = 0, cut, result, commits = 0;
      try {
        Date.now = () => clock;
        Atomics.wait = () => 'timed-out';
        fs.openSync = (name, ...args) => {
          const fd = open(name, ...args);
          if (path.basename(name) === 'events.jsonl.lock') locks++;
          if (path.basename(name) === 'events.jsonl' && (args[0] & fs.constants.O_APPEND)) { opens++; queueFd = fd; }
          return fd;
        };
        fs.writeSync = (fd, bytes, offset = 0, length = bytes.length - offset, position) => {
          if (fd !== queueFd) {
            if (length === 1 && position === '{"delivered":'.length && bytes[offset] === 49) commits++;
            return write(fd, bytes, offset, length, position);
          }
          const slice = bytes.subarray(offset, offset + length);
          slices.push(slice);
          if (slices.length === 1) {
            cut = slice.indexOf(10) + 1 + (mode === 'exhausted' ? 7 : 0);
            return write(fd, bytes, offset, cut, position);
          }
          if (mode === 'foreign') {
            const other = Buffer.from('{"ev":"Other"}\n');
            write(fd, other, 0, other.length);
            throw Object.assign(new Error('changed tail'), { code: 'EIO' });
          }
          if (mode === 'exhausted' || (mode !== 'close' && slices.length === 2))
            throw Object.assign(new Error('queue busy after prefix'), { code: mode === 'EAGAIN' ? mode : 'EBUSY' });
          return write(fd, bytes, offset, length, position);
        };
        fs.closeSync = fd => {
          if (fd !== queueFd) return close(fd);
          queueFd = undefined;
          close(fd);
          if (mode === 'close') throw Object.assign(new Error('busy after write'), { code: 'EBUSY' });
        };
        result = f.stop('A');
      } finally {
        fs.openSync = open; fs.writeSync = write; fs.closeSync = close; Atomics.wait = wait; Date.now = now;
      }
      assert.equal(locks, 1);
      assert.equal(opens, 1);
      assert.equal(result, mode !== 'exhausted' && mode !== 'foreign');
      assert.equal(commits, Number(result));
      assert.ok(slices.length >= 2 && slices.length <= 11);
      for (const slice of slices.slice(1)) assert.deepEqual(slice, slices[0].subarray(cut));
      if (mode === 'foreign') {
        const held = f.state(), marker = f.file + '.tmp.delivery.' + held.stopClaim.claimId;
        const proof = JSON.parse(fs.readFileSync(marker, 'utf8'));
        assert.equal(proof.delivered, 2);
        assert.deepEqual(proof.ids, ids);
        assert.ok(!fs.existsSync(queue + '.lock') && !fs.existsSync(f.lock));
        try {
          Date.now = () => held.stopClaim.claimUntil + 1;
          assert.ok(f.stop('A') && f.childStop());
          assert.deepEqual(f.state(), held);
          assert.deepEqual(f.rows().slice(-2).map(row => row.agent || row.ev), ['r1', 'Other']);
          assert.ok(f.start('B') && !f.state().stopClaim);
        } finally { Date.now = now; }
        continue;
      }
      if (!result) {
        assert.deepEqual(fs.readFileSync(queue), before);
        assert.ok(f.state().active && !f.state().stopClaim);
        assert.deepEqual(f.state().registrationIds, ids);
      }
      assert.ok(f.stop('A'));
      assert.deepEqual(f.rows().filter(row => row.ev.endsWith('Stop')).map(row => [row.ev, row.agent || '']),
        [['SubagentStop', 'r1'], ['SubagentStop', 'r2'], ['Stop', '']]);
      const done = f.state();
      assert.ok(done.finished && !done.stopClaim && !done.settlementClaims && !done.subagents.length);
      assert.ok(!fs.existsSync(queue + '.lock') && !fs.existsSync(f.lock));
      assert.ok(!fs.readdirSync(agyStateDir).some(name => name.startsWith(path.basename(f.file) + '.tmp.')));
    }
  });

  check('P2-10: kill_all and a failed parent delivery preserve a child-owned lease', () => {
    const f = stopFixture('lease-foreign');
    assert.ok(f.start('A') && f.spawn('A') && f.spawn('A', '', 'Sibling'));
    duringQueue(f, () => f.childStop(), claimed => {
      assert.equal(f.stop('A', true, path.join(f.dir, 'events.jsonl')), false);
      assert.deepEqual({ ...f.state(), sameGenFrom: claimed.sameGenFrom }, claimed);
      assert.ok(f.kill());
      assert.deepEqual(f.state().settlementClaims, claimed.settlementClaims);
      assert.deepEqual(f.state().subagents, ['Worker']);
    });
    assert.ok(f.stop('A'));
    assert.deepEqual(f.rows().filter(x => x.ev === 'SubagentStop').map(x => x.agent), ['Sibling', 'Worker']);
  });

  check('P2-10: a compact parent claim never absorbs a foreign slot released after reservation', () => {
    const f = stopFixture('batch-exclusions');
    assert.ok(f.start('A') && f.spawn('A', f.child, 'Foreign') && f.spawn('A', '', 'Owned'));
    duringQueue(f, () => f.childStop(), first => {
      const [foreign, owned] = first.registrationIds;
      duringQueue(f, () => f.stop('A'), parent => {
        assert.equal(parent.stopClaim.batch, promptDigest(owned));
        assert.deepEqual(parent.settlementClaims, first.settlementClaims);
        assert.ok(f.spawn('A', '', 'Too late'));
        assert.deepEqual(f.state(), parent);
        // Model the independent writer rolling back its own lease.
        const released = { ...parent };
        delete released.settlementClaims;
        assert.ok(agy.writeStateAtomic(f.file, released));
      });
      assert.deepEqual(f.state().registrationIds, [foreign]);
      assert.deepEqual(f.state().subagents, ['Foreign']);
      assert.ok(f.state().finished && !f.state().stopClaim);
    });
    assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStart').map(row => row.agent), ['Foreign', 'Owned']);
    assert.ok(f.stop('A') && f.stop('A'));
    assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStop').map(row => row.agent), ['Owned', 'Foreign']);
    assert.equal(f.rows().filter(row => row.ev === 'Stop').length, 1);
  });

  check('P2-08: migrate 128 legacy 1010-byte roles without dropping a slot or spending the admission reserve', () => {
    const roles = Array.from({ length: 128 }, (_, i) => String(i).padStart(4, '0') + 'x'.repeat(1006));
    const limit = 262144;
    for (const borrow of [false, true]) {
      const f = stopFixture('legacy-large-' + borrow);
      const checked = () => {
        const bytes = fs.readFileSync(f.file);
        assert.ok(bytes.length <= limit);
        return JSON.parse(bytes);
      };
      const legacy = { active: true, subagents: roles, pendingSubagents: roles };
      assert.ok(agy.writeStateAtomic(f.file, legacy));
      assert.ok(fs.statSync(f.file).size > 259000);
      if (borrow) {
        assert.ok(f.send('SessionStart', { conversationId: f.child, isSubagent: true, parentConversationId: f.id }));
        const migrated = checked();
        assert.equal(migrated.activeChildren[f.child].type, roles[0]);
        assert.deepEqual(migrated.pendingSubagents, roles.slice(1));
        assert.equal(f.state(f.child).parentRegistrationId, migrated.registrationIds[0]);
        // The compact representation would fit, but leave only 8 KiB of spare space.
        assert.ok(f.spawn('', '', 'z'.repeat(limit - fs.statSync(f.file).size - 8192)));
        assert.deepEqual(checked(), migrated);
        assert.ok(!f.rows().some(row => row.ev === 'SubagentStart'));
        assert.ok(f.childStop());
        assert.deepEqual(checked().registrationIds, migrated.registrationIds.slice(1));
      }
      duringQueue(f, () => f.stop(''), claimed => {
        assert.deepEqual(checked(), claimed);
        assert.deepEqual(claimed.pendingSubagents, roles.slice(Number(borrow)));
        assert.equal(new Set(claimed.registrationIds).size, 128 - Number(borrow));
        assert.equal(claimed.stopClaim.batch, promptDigest(claimed.registrationIds.join('')));
        assert.ok(!('subagents' in claimed));
      });
      const done = checked();
      assert.ok(done.finished && !done.stopClaim && !done.subagents.length);
      assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStop').map(row => row.agent), roles);
      assert.equal(f.rows().filter(row => row.ev === 'Stop').length, 1);
      assert.equal(f.rows().at(-1).ev, 'Stop');
    }
  });

  check('P2-10: maximal admission leaves room for a child lease, a compact batch and completion', () => {
    const f = stopFixture('capacity'), wire = 'private-capacity-turn';
    const limit = 256 * 1024, longRole = '界'.repeat(1024);
    const checked = () => {
      const raw = fs.readFileSync(f.file);
      assert.ok(raw.length <= limit);
      assert.ok(!raw.includes(wire) && !raw.includes('same private prompt'));
      const state = JSON.parse(raw);
      assert.ok(state.finishedTurns.length <= 16 && state.stoppedChildren.length <= 32);
      assert.ok(Object.keys(state.pretoolIds).length <= 32 && (state.sameGenFrom || []).length <= 3);
      return state;
    };
    assert.ok(f.start(''));
    // Seed the old parallel arrays in one write. The next real spawn migrates
    // every slot and subjects the entire set to normal admission.
    const pending = Array(2000).fill('Worker');
    assert.ok(agy.writeStateAtomic(f.file, { ...f.state(), subagents: pending, pendingSubagents: pending,
      finishedTurns: Array.from({ length: 16 }, (_, i) => f.token('history-' + i)),
      stoppedChildren: Array.from({ length: 32 }, (_, i) => 'prior-' + i),
      pretoolIds: Object.fromEntries(Array.from({ length: 32 }, (_, i) => ['call-' + i, Date.now()])),
    }));
    let admitted = checked(), rejected = false;
    for (let i = 0; i < 40; i++) {
      assert.ok(f.spawn('', '', longRole));
      const next = checked();
      if (next.subagents.length === admitted.subagents.length) {
        assert.deepEqual(next, admitted);
        rejected = true;
        break;
      }
      assert.equal(next.subagents.length, admitted.subagents.length + 1);
      admitted = next;
    }
    assert.ok(rejected && admitted.subagents.length > 2000);
    assert.ok(fs.statSync(f.file).size > 220 * 1024);
    assert.ok(f.spawn('', f.child, longRole));
    assert.ok(!fs.existsSync(agy.stateFile(f.child)));
    assert.ok(f.send('PreToolUse', { toolCall: { name: 'read_file', id: 'x'.repeat(16384) } }));
    assert.deepEqual(checked(), admitted);
    assert.equal(f.rows().filter(row => row.ev === 'SubagentStart').length, admitted.subagents.length - 2000);
    const [foreign, ...rest] = admitted.registrationIds;
    duringQueue(f, () => f.childStop(), child => {
      assert.deepEqual(Object.keys(checked().settlementClaims), [foreign]);
      assert.equal(f.stop(wire, true, path.join(f.dir, 'events.jsonl')), false);
      const retry = checked();
      assert.ok(!retry.stopClaim && !retry.finished && retry.activeTurn === f.token(wire));
      assert.deepEqual(retry.settlementClaims, child.settlementClaims);
      assert.deepEqual(retry.registrationIds, admitted.registrationIds);
      duringQueue(f, () => f.stop(wire), parent => {
        assert.deepEqual(checked().settlementClaims, child.settlementClaims);
        assert.equal(parent.stopClaim.mode, 'all');
        assert.equal(parent.stopClaim.batch, promptDigest(rest.join('')));
        assert.ok(Buffer.byteLength(JSON.stringify(parent.stopClaim)) < 200);
      });
      const partial = checked();
      assert.ok(partial.finished && !partial.active && !partial.stopClaim);
      assert.deepEqual(partial.registrationIds, [foreign]);
      assert.deepEqual(partial.settlementClaims, child.settlementClaims);
      assert.equal(partial.finishedTurns.length, 16);
      assert.equal(partial.finishedTurns.at(-1), f.token(wire));
    });
    const done = checked();
    assert.ok(done.finished && !done.stopClaim && !done.settlementClaims);
    assert.deepEqual(done.subagents, []);
    assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStop').map(row => row.agent),
      [...admitted.subagents.slice(1), 'Worker']);
    assert.equal(f.rows().filter(row => row.ev === 'Stop').length, 1);
    assert.ok(!fs.readFileSync(path.join(f.dir, 'events.jsonl'), 'utf8').includes(wire));
  });

  function exhaustCompletion(f, run) {
    const unlink = fs.unlinkSync, open = fs.openSync;
    let unlocked = false, attempts = 0;
    try {
      fs.unlinkSync = (name, ...args) => {
        const result = unlink(name, ...args);
        if (path.basename(name) === 'events.jsonl.lock') unlocked = true;
        return result;
      };
      fs.openSync = (name, ...args) => {
        if (unlocked && path.basename(name) === path.basename(f.file) && fs.existsSync(f.file + '.tmp.publish')) {
          attempts++;
          throw Object.assign(new Error('completion busy'), { code: 'EBUSY' });
        }
        return open(name, ...args);
      };
      assert.ok(run());
    } finally { fs.openSync = open; fs.unlinkSync = unlink; }
    assert.equal(attempts, 3);
    const state = f.state();
    const lease = state.stopClaim || state.settlementClaims[state.registrationIds[0]];
    const marker = f.file + '.tmp.delivery.' + lease.claimId;
    const raw = fs.readFileSync(marker, 'utf8');
    assert.ok(Buffer.byteLength(raw) <= 262144);
    assert.doesNotMatch(raw, /private-wire|same private prompt|Worker|Sibling/);
    const proof = JSON.parse(raw);
    assert.equal(proof.delivered, 1);
    assert.equal(proof.ownerGen, state.ownerGen);
    assert.equal(proof.claimUntil, lease.claimUntil);
    assert.equal(proof.terminal, Boolean(state.stopClaim));
    const ids = state.registrationIds || [];
    assert.deepEqual(proof.ids, state.stopClaim ? ids.filter(id => !state.settlementClaims?.[id]) : [ids[0]]);
    return { marker, lease };
  }

  check('P2-07: recover committed child, childless and batched parent after three failed completion reads', () => {
    const now = Date.now;
    for (const mode of ['child', 'childless', 'batch', 'cold', 'handoff']) {
      const f = stopFixture('committed-' + mode), wire = mode === 'childless' ? '' : 'private-wire-X';
      const child = mode === 'child', batch = mode === 'batch' || mode === 'handoff';
      if (mode !== 'cold') assert.ok(f.start(wire));
      if (child || batch) assert.ok(f.spawn(wire));
      if (batch) assert.ok(f.spawn(wire, '', 'Sibling'));
      const { marker, lease } = exhaustCompletion(f, () => child ? f.childStop() : f.stop(wire));
      try {
        Date.now = () => lease.claimUntil + 1;
        if (child) {
          // Even failed recovery publication must not consume the receipt.
          assert.equal(failStateRename(f.id, () => f.stop(wire)), false);
          assert.ok(fs.existsSync(marker) && f.state().settlementClaims);
        }
        if (mode === 'handoff') {
          assert.ok(f.start('B') && f.start(wire));
          assert.equal(f.state().activeTurn, f.token('B'));
          assert.deepEqual(f.state().finishedTurns, [f.token(wire)]);
        } else {
          assert.ok(f.stop(wire) && f.stop(wire));
          assert.ok(f.state().finished && !f.state().stopClaim && !f.state().settlementClaims);
          assert.deepEqual(f.state().subagents, []);
          if (wire) assert.deepEqual(f.state().finishedTurns, [f.token(wire)]);
        }
      } finally { Date.now = now; }
      assert.deepEqual(f.rows().filter(row => row.ev === 'SubagentStop').map(row => row.agent),
        batch ? ['Worker', 'Sibling'] : child ? ['Worker'] : []);
      assert.equal(f.rows().filter(row => row.ev === 'Stop').length, 1);
      assert.ok(!fs.existsSync(marker));
      assert.ok(!fs.readdirSync(agyStateDir).some(name => name.startsWith(path.basename(f.file) + '.tmp.')));
    }
  });

  check('P2-07: a busy completion rename retains both the owner and committed proof', () => {
    const f = stopFixture('busy-completion-rename'), rename = fs.renameSync, wait = Atomics.wait;
    assert.ok(f.start('A') && f.spawn('A'));
    let reserved = false, failures = 0;
    try {
      Atomics.wait = () => 'timed-out';
      fs.renameSync = (from, to) => {
        if (path.basename(to) === path.basename(f.file)) {
          if (reserved) {
            failures++;
            throw Object.assign(new Error('busy rename'), { code: 'EBUSY' });
          }
          reserved = true;
        }
        return rename(from, to);
      };
      assert.ok(f.stop('A'));
    } finally { fs.renameSync = rename; Atomics.wait = wait; }
    assert.equal(failures, 3 * 5);
    const marker = f.file + '.tmp.delivery.' + f.state().stopClaim.claimId;
    assert.equal(JSON.parse(fs.readFileSync(marker, 'utf8')).delivered, 1);
    assert.ok(f.stop('A') && f.state().finished && !fs.existsSync(marker));
    assert.deepEqual(f.rows().filter(row => row.ev.endsWith('Stop')).map(row => row.ev), ['SubagentStop', 'Stop']);
  });

  check('P2-07: parent recovery drains only an expired foreign slot even after in-place confirmation fails', () => {
    const f = stopFixture('receipt-subset'), now = Date.now, write = fs.writeSync;
    const clock = now();
    let attempts = 0;
    try {
      Date.now = () => clock;
      assert.ok(f.start('A') && f.spawn('A') && f.spawn('A', '', 'Sibling'));
      const before = f.state(), [foreign] = before.registrationIds;
      assert.ok(agy.writeStateAtomic(f.file, { ...before, settlementClaims: {
        [foreign]: { claimId: 'e'.repeat(24), claimUntil: clock + 2000 },
      } }));
      fs.writeSync = (fd, bytes, ...args) => {
        if (Buffer.isBuffer(bytes) && bytes.length === 1 && bytes[0] === 49 && args[2] === '{"delivered":'.length) {
          attempts++;
          throw Object.assign(new Error('commit byte busy'), { code: 'EBUSY' });
        }
        return write(fd, bytes, ...args);
      };
      const { marker, lease } = exhaustCompletion(f, () => f.stop('A'));
      fs.writeSync = write;
      assert.equal(attempts, 3);
      Date.now = () => lease.claimUntil + 1;
      assert.ok(f.stop('A'));
      assert.ok(f.state().finished && !f.state().subagents.length && !fs.existsSync(marker));
      assert.deepEqual(f.rows().filter(row => row.ev.endsWith('Stop')).map(row => row.agent || row.ev),
        ['Sibling', 'Stop', 'Worker']);
    } finally { fs.writeSync = write; Date.now = now; }
  });

  check('P2-07: cleanup keeps a referenced receipt, rejects a hardlink and reaps an orphan', () => {
    const saved = process.env.FIREFLY_AGY_STATE_DIR, now = Date.now;
    const link = path.join(tmpDir, 'receipt-hardlink');
    const isolated = path.join(tmpDir, 'isolated-receipts');
    try {
      process.env.FIREFLY_AGY_STATE_DIR = isolated;
      const local = stopFixture('receipt-isolated');
      assert.ok(local.start('A') && local.spawn('A'));
      const { marker, lease } = exhaustCompletion(local, () => local.childStop());
      const orphan = local.file + '.tmp.delivery.' + promptDigest('orphan').slice(0, 24);
      fs.copyFileSync(marker, orphan);
      const clock = lease.claimUntil + 60000;
      Date.now = () => clock;
      assert.ok(agy.cleanupOldStates(clock));
      assert.ok(fs.existsSync(marker) && !fs.existsSync(orphan));
      fs.linkSync(marker, link);
      assert.equal(local.stop('A'), false);
      assert.equal(fs.lstatSync(marker).nlink, 2);
      fs.unlinkSync(link);
      assert.ok(local.stop('A'));
      assert.ok(!fs.existsSync(marker));
      assert.deepEqual(local.rows().filter(row => row.ev.endsWith('Stop')).map(row => row.ev), ['SubagentStop', 'Stop']);
    } finally { Date.now = now; process.env.FIREFLY_AGY_STATE_DIR = saved; }
  });

  check('P2-10: a queued child or childless parent cannot be reclaimed during a delayed completion', () => {
    for (const parent of [true, false]) {
      const f = stopFixture('after-unlock-' + parent);
      assert.ok(f.start('A'));
      if (!parent) assert.ok(f.spawn('A'));
      const unlink = fs.unlinkSync, open = fs.openSync, now = Date.now;
      let clock = now(), interrupted = false, error;
      try {
        Date.now = () => clock;
        fs.openSync = (name, ...args) => {
          try { return open(name, ...args); }
          catch (err) {
            if (err.code === 'EEXIST' && path.basename(name) === path.basename(f.lock)) clock += 151;
            throw err;
          }
        };
        fs.unlinkSync = (name, ...args) => {
          const result = unlink(name, ...args);
          if (!interrupted && path.basename(name) === 'events.jsonl.lock') {
            interrupted = true;
            clock += 2001;
            try {
              assert.ok(f.stop('A'));
              assert.equal(f.rows().filter(row => row.ev === 'Stop').length, 1);
            } catch (err) { error = err; }
          }
          return result;
        };
        assert.ok(parent ? f.stop('A') : f.childStop());
      } finally { fs.unlinkSync = unlink; fs.openSync = open; Date.now = now; }
      if (error) throw error;
      assert.ok(interrupted && f.stop('A') && f.state().finished);
      assert.deepEqual(f.state().subagents, []);
      assert.deepEqual(f.rows().filter(row => row.ev.endsWith('Stop')).map(row => row.ev),
        parent ? ['Stop'] : ['SubagentStop', 'Stop']);
      assert.ok(!fs.readdirSync(agyStateDir).some(name => name.startsWith(path.basename(f.file) + '.tmp.')));
    }
  });

  check('P2-10: a delayed completion removes an expired but still uncontested claim', () => {
    for (const parentFirst of [true, false]) {
      const f = stopFixture('late-merge-' + parentFirst);
      assert.ok(f.start('A') && f.spawn('A'));
      const unlink = fs.unlinkSync, now = Date.now;
      let released = false, clock = now();
      try {
        Date.now = () => clock;
        fs.unlinkSync = (name, ...args) => {
          const result = unlink(name, ...args);
          if (path.basename(name) === 'events.jsonl.lock') {
            released = true;
            clock += 2001;
          }
          return result;
        };
        assert.ok(parentFirst ? f.stop('A') : f.childStop());
        assert.ok(released && !f.state().settlementClaims && !f.state().subagents.length);
      } finally { fs.unlinkSync = unlink; Date.now = now; }
      assert.ok(f.childStop() && f.stop('A'));
      assert.deepEqual(f.rows().filter(x => x.ev === 'SubagentStop').map(x => x.agent), ['Worker']);
      assert.equal(f.rows().filter(x => x.ev === 'Stop').length, 1);
    }
  });

  check('P2-10: abandoned claims expire and a stale rollback cannot erase a replacement lease', () => {
    for (const parentFirst of [true, false]) {
      const f = stopFixture('lease-expiry-' + parentFirst);
      assert.ok(f.start('A') && f.spawn('A'));
      let replacement;
      duringQueue(f, () => parentFirst ? f.stop('A') : f.childStop(), claimed => {
        const [id] = claimed.registrationIds;
        const lease = { claimId: 'abc123'.repeat(4), claimUntil: Date.now() + 2000 };
        assert.notEqual((claimed.stopClaim || claimed.settlementClaims[id]).claimId, lease.claimId);
        replacement = { ...claimed, settlementClaims: { [id]: lease } };
        if (parentFirst) replacement.stopClaim = lease;
        assert.ok(agy.writeStateAtomic(f.file, replacement));
      }, true);
      assert.deepEqual(f.state(), replacement);
      const now = Date.now, until = Object.values(replacement.settlementClaims)[0].claimUntil;
      try {
        Date.now = () => until - 1;
        assert.ok(f.childStop());
        assert.deepEqual(f.state(), replacement);
        assert.ok(!f.rows().some(x => x.ev === 'SubagentStop'));
        Date.now = () => until + 1;
        assert.ok(parentFirst ? f.childStop() : f.stop('A'));
        assert.ok(f.childStop() && f.stop('A'));
      } finally { Date.now = now; }
      assert.deepEqual(f.rows().filter(x => x.ev === 'SubagentStop').map(x => x.agent), ['Worker']);
      assert.equal(f.rows().filter(x => x.ev === 'Stop').length, 1);
      assert.ok(!f.state().settlementClaims && !f.state().stopClaim);
    }
  });

  check('antigravity: 新提示可接替已完成的 A，但不能覆盖读后发布的 C', () => {
    for (const missing of [false, true]) {
      const id = trackSid('prompt-publish-race-' + missing), dir = path.join(tmpDir, id);
      const file = agy.stateFile(id), lock = file.replace(/\.json$/, '.lock');
      const base = { hookEventName: 'PreInvocation', conversationId: id, isSubagent: false };
      const submit = lastUserInput => agy.forward({ ...base, lastUserInput }, dummyExe, dir);
      if (!missing) {
        assert.ok(submit('A'));
        const open = fs.openSync;
        let stopped = false;
        try {
          fs.openSync = (target, ...args) => {
            if (path.basename(target) === path.basename(lock)) {
              fs.openSync = open; // Finish A between B's role lookup and its locked read.
              stopped = agy.forward({ ...base, hookEventName: 'Stop', fullyIdle: true }, dummyExe, dir);
            }
            return open(target, ...args);
          };
          assert.ok(submit('B'));
        } finally { fs.openSync = open; }
        assert.ok(stopped && JSON.parse(fs.readFileSync(file, 'utf8')).lastInputHash === promptDigest('B'));
      }
      const newer = { active: true, lastInputHash: promptDigest('C'), role: 'main' };
      let installed = false;
      const event = { ...base, lastUserInput: 'pending',
        get isSubagent() {
          // Role detection runs immediately after reading the state. Simulate
          // another publisher replacing either an existing or an absent target.
          if (!installed && fs.existsSync(lock)) installed = agy.writeStateAtomic(file, newer);
          return false;
        },
      };
      assert.equal(agy.forward(event, dummyExe, dir), false);
      assert.ok(installed);
      assert.deepEqual(JSON.parse(fs.readFileSync(file, 'utf8')), newer);
      assert.deepEqual(readLines(dir).map(e => e.ev), missing ? [] : ['UserPromptSubmit', 'Stop', 'UserPromptSubmit']);
      assert.ok(!fs.readdirSync(agyStateDir).some(name => name.startsWith(path.basename(file) + '.tmp.')));
    }
  });

  check('antigravity: PostToolUse 完整工具映射与忽略 update_focus', () => {
    const samples = [
      [{ name: 'run_command', args: { CommandLine: 'npm test', toolSummary: 'Unit test' } }, 'Bash', 'Unit test', 'test'],
      [{ name: 'run_command', args: { CommandLine: 'node build.js' } }, 'Bash', 'node build.js', 'build'],
      [{ name: 'read_file', args: { Path: 'D:\\a\\b\\foo.cs' } }, 'Read', 'foo.cs', undefined],
      [{ name: 'edit_file', args: { Path: 'D:\\a\\b\\bar.js' } }, 'Edit', 'bar.js', undefined],
      [{ name: 'write_file', args: { Path: 'D:\\a\\b\\new.md' } }, 'Write', 'new.md', undefined],
      [{ name: 'grep_search', args: { Query: 'FocusApp' } }, 'Grep', 'FocusApp', undefined],
      [{ name: 'search_web', args: { query: 'wpf dpi' } }, 'WebSearch', 'wpf dpi', undefined],
      [{ name: 'read_url_content', args: { Url: 'https://example.org/docs' } }, 'WebFetch', 'example.org', undefined],
      [{ name: 'update_steps', args: {} }, 'TodoWrite', undefined, undefined],
      [{ name: 'run_workflow', args: { Description: '批量审查模块' } }, 'Agent', '批量审查模块', undefined],
      [{ name: 'manage_task', args: { Action: 'status', TaskId: 't1' } }, 'manage_task', 'status t1', undefined],
      [{ name: 'ask_question', args: { questions: [{ question: '选哪个方案？' }] } }, 'ask_question', '选哪个方案？', undefined],
      [{ name: 'send_message', args: { Recipient: 'worker-1' } }, 'send_message', '发给 worker-1', undefined],
      [{ name: 'search_marketplace', args: { queries: ['figma', 'design'] } }, 'WebSearch', 'figma design', undefined],
      [{ name: 'browser_open', args: { Url: 'https://news.ycombinator.com/top' } }, 'WebFetch', 'news.ycombinator.com', undefined],
      [{ name: 'browser_click', args: { TaskName: '点击提交按钮' } }, 'browser_click', '点击提交按钮', undefined],
    ];
    for (const [tc, wantTool, wantDetail, wantKind] of samples) {
      const before = readLines(agyDir).length;
      agy.forward({ hookEventName: 'PostToolUse', conversationId: sid, cwd: 'D:\\work\\claude-pet', toolCall: tc }, dummyExe, agyDir);
      const after = readLines(agyDir);
      assert.equal(after.length, before + 2, 'should append PreToolUse + PostToolUse for ' + tc.name);
      const pre = after[before];
      const post = after[before + 1];
      assert.equal(pre.ev, 'PreToolUse');
      assert.equal(post.ev, 'PostToolUse');
      assert.equal(post.ts, pre.ts, 'one queue append uses one wall-clock sample');
      assert.equal(post.tool, wantTool, tc.name);
      assert.equal(post.detail, wantDetail, tc.name);
      assert.equal(post.kind, wantKind, tc.name);
      assert.equal(post.app, 'antigravity');
    }

    const beforeIgnored = readLines(agyDir).length;
    agy.forward({ hookEventName: 'PostToolUse', conversationId: sid, toolCall: { name: 'update_focus', args: {} } }, dummyExe, agyDir);
    assert.equal(readLines(agyDir).length, beforeIgnored, 'update_focus should be ignored');
  });

  check('antigravity: PostToolUse 错误与 Bash 非零退出码', () => {
    const before = readLines(agyDir).length;
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: sid,
      cwd: 'D:\\work\\claude-pet',
      toolCall: { name: 'run_command', args: { CommandLine: 'pytest -q' } },
      error: 'Command failed with exit code 1',
    }, dummyExe, agyDir);
    const lines = readLines(agyDir);
    assert.equal(lines.length, before + 1);
    const rec = lines[before];
    assert.equal(rec.ev, 'PostToolUseFailure');
    assert.equal(rec.kind, 'test');
    assert.equal(rec.fail, 1);
    assert.ok(rec.error.includes('Command failed'));
  });

  check('antigravity: invoke_subagent 触发 SubagentStart 且 Stop 时补发 SubagentStop', () => {
    const before = readLines(agyDir).length;
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: sid,
      cwd: 'D:\\work\\claude-pet',
      toolCall: { name: 'invoke_subagent', args: { Role: 'Code Reviewer', TypeName: 'research' } },
    }, dummyExe, agyDir);
    let lines = readLines(agyDir);
    assert.equal(lines.length, before + 3);
    assert.equal(lines[before].ev, 'PreToolUse');
    assert.equal(lines[before + 1].ev, 'PostToolUse');
    assert.equal(lines[before + 2].ev, 'SubagentStart');
    assert.equal(lines[before + 2].agent, 'Code Reviewer');

    const beforeStop = lines.length;
    agy.forward({ hookEventName: 'Stop', conversationId: sid, cwd: 'D:\\work\\claude-pet', fullyIdle: true }, dummyExe, agyDir);
    lines = readLines(agyDir);
    assert.equal(lines.length, beforeStop + 2);
    assert.equal(lines[beforeStop].ev, 'SubagentStop');
    assert.equal(lines[beforeStop].agent, 'Code Reviewer');
    assert.equal(lines[beforeStop + 1].ev, 'Stop');
    assert.equal(lines[beforeStop + 1].ts, lines[beforeStop].ts);
  });

  check('antigravity: 0-based PreInvocation (0 -> 1 -> 2) 不重复发 UserPromptSubmit', () => {
    const dir = path.join(tmpDir, 'agy-zero-idx');
    const s = trackSid('agy-zero-' + Date.now());
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\p', invocationNum: 0, lastUserInput: '排查问题' }, dummyExe, dir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\p', invocationNum: 1, lastUserInput: '排查问题' }, dummyExe, dir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\p', invocationNum: 2, lastUserInput: '排查问题' }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'UserPromptSubmit').length, 1);

    // Omitted invocationNum (proto3 default 0) followed by 1 also stays deduplicated
    const s2 = trackSid('agy-omit-inv-' + Date.now());
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s2, cwd: 'D:\\work\\p', lastUserInput: '查日志' }, dummyExe, dir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s2, cwd: 'D:\\work\\p', invocationNum: 1, lastUserInput: '查日志' }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.sid === s2 && x.ev === 'UserPromptSubmit').length, 1);
  });

  check('antigravity: fullyIdle=false 拦截误报 Stop，续跑不重复发 UserPromptSubmit，真正 idle 时完成', () => {
    const dir = path.join(tmpDir, 'agy-fully-idle');
    const s = trackSid('agy-bg-' + Date.now());
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\claude-pet', invocationNum: 0, lastUserInput: '修主会话误报' }, dummyExe, dir);
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: s,
      cwd: 'D:\\work\\claude-pet',
      toolCall: { name: 'invoke_subagent', args: { Role: 'Worker #1', TypeName: 'self' } },
    }, dummyExe, dir);
    const beforeWaitStop = readLines(dir).length;

    // Parent ends turn while background subagent is still running
    agy.forward({
      hookEventName: 'Stop',
      conversationId: s,
      cwd: 'D:\\work\\claude-pet',
      terminationReason: 'NO_TOOL_CALL',
      fullyIdle: false,
    }, dummyExe, dir);
    assert.equal(readLines(dir).length, beforeWaitStop, 'fullyIdle=false must not emit Stop or SubagentStop');
    const saved = JSON.parse(fs.readFileSync(agy.stateFile(s), 'utf8'));
    assert.equal(saved.active, true);
    assert.equal(saved.waitingBg, true);
    assert.deepEqual(saved.subagents, ['Worker #1']);
    assert.equal(saved.registrationIds.length, 1);
    assert.match(saved.registrationIds[0], /^[0-9a-f]{24}$/);
    assert.equal(saved.lastInputHash, promptDigest('修主会话误报'));

    // Wakeup with invocationNum=0 and same lastUserInput -> no duplicate UserPromptSubmit
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\claude-pet', invocationNum: 0, lastUserInput: '修主会话误报' }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'UserPromptSubmit').length, 1);

    // Another wait cycle + wakeup with empty lastUserInput & invocationNum=1 -> still no duplicate
    agy.forward({ hookEventName: 'Stop', conversationId: s, cwd: 'D:\\work\\claude-pet', fullyIdle: false }, dummyExe, dir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\claude-pet', invocationNum: 1, lastUserInput: '' }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'UserPromptSubmit').length, 1);

    assert.deepEqual(JSON.parse(fs.readFileSync(agy.stateFile(s), 'utf8')).registrationIds, saved.registrationIds);
    // Truly idle now -> flush SubagentStop + Stop and clear state
    const beforeFinal = readLines(dir).length;
    agy.forward({ hookEventName: 'Stop', conversationId: s, cwd: 'D:\\work\\claude-pet', terminationReason: 'NO_TOOL_CALL', fullyIdle: true }, dummyExe, dir);
    const lines = readLines(dir);
    assert.equal(lines.length, beforeFinal + 2);
    assert.equal(lines[beforeFinal].ev, 'SubagentStop');
    assert.equal(lines[beforeFinal].agent, 'Worker #1');
    assert.equal(lines[beforeFinal + 1].ev, 'Stop');
    const done = JSON.parse(fs.readFileSync(agy.stateFile(s), 'utf8'));
    assert.equal(done.finished, true);
    assert.equal(done.active, false);
    assert.equal(done.lastInputHash, '');
    assert.deepEqual(done.subagents, []);
  });

  check('antigravity: waitingBg 期间用户发新消息正常开启新轮次', () => {
    const dir = path.join(tmpDir, 'agy-new-input');
    const s = trackSid('agy-new-' + Date.now());
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\p', invocationNum: 0, lastUserInput: '任务A' }, dummyExe, dir);
    agy.forward({ hookEventName: 'Stop', conversationId: s, cwd: 'D:\\work\\p', fullyIdle: false }, dummyExe, dir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\p', invocationNum: 0, lastUserInput: '顺便看任务B' }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'UserPromptSubmit').length, 2);
    const saved = JSON.parse(fs.readFileSync(agy.stateFile(s), 'utf8'));
    assert.equal(saved.waitingBg, false);
    assert.equal(saved.lastInputHash, promptDigest('顺便看任务B'));
  });

  check('antigravity: protojson 省略 fullyIdle 时的异步工具兜底与同步工具放行', () => {
    const dir = path.join(tmpDir, 'agy-proto-fallback');
    const asyncTools = [
      { name: 'invoke_subagent', args: { Role: 'R1', TypeName: 'research' } },
      { name: 'run_workflow', args: { Description: 'wf' } },
      { name: 'swarm', args: { action: 'add', name: 'w1', brief: 'go' } },
      { name: 'schedule', args: { DurationSeconds: 60, Prompt: 'check' } },
      { name: 'send_message', args: { Recipient: 'child-1', Message: 'continue' } },
    ];
    for (let i = 0; i < asyncTools.length; i++) {
      const s = trackSid('agy-async-' + i + '-' + Date.now());
      agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\p', invocationNum: 0, lastUserInput: 'go' }, dummyExe, dir);
      agy.forward({ hookEventName: 'PostToolUse', conversationId: s, cwd: 'D:\\work\\p', toolCall: asyncTools[i] }, dummyExe, dir);
      const before = readLines(dir).length;
      // Stop with fullyIdle omitted (undefined) immediately after async launch -> suppressed
      agy.forward({ hookEventName: 'Stop', conversationId: s, cwd: 'D:\\work\\p', terminationReason: 'NO_TOOL_CALL' }, dummyExe, dir);
      assert.equal(readLines(dir).length, before, asyncTools[i].name + ' should suppress immediate Stop when fullyIdle omitted');

      // After wakeup PreInvocation without launching new async tool -> Stop completes even if fullyIdle omitted
      agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\p', invocationNum: 0, lastUserInput: 'go' }, dummyExe, dir);
      agy.forward({ hookEventName: 'Stop', conversationId: s, cwd: 'D:\\work\\p', terminationReason: 'NO_TOOL_CALL' }, dummyExe, dir);
      const stopEvents = readLines(dir).filter((x) => x.sid === s && x.ev === 'Stop');
      assert.equal(stopEvents.length, 1, asyncTools[i].name + ' should emit Stop after wakeup');
    }

    // Synchronous run_command, daemon schedule, and WaitMsBeforeAsync>0 run_workflow do NOT suppress Stop when fullyIdle omitted
    const syncTools = [
      { name: 'run_command', args: { CommandLine: 'git status', WaitMsBeforeAsync: 5000 } },
      { name: 'schedule', args: { CronExpression: '0 9 * * *', IsDaemon: true, Prompt: 'daily' } },
      { name: 'run_workflow', args: { Description: 'quick', WaitMsBeforeAsync: 5000 } },
    ];
    for (let i = 0; i < syncTools.length; i++) {
      const s = trackSid('agy-sync-' + i + '-' + Date.now());
      agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\p', invocationNum: 0, lastUserInput: 'run' }, dummyExe, dir);
      agy.forward({ hookEventName: 'PostToolUse', conversationId: s, cwd: 'D:\\work\\p', toolCall: syncTools[i] }, dummyExe, dir);
      agy.forward({ hookEventName: 'Stop', conversationId: s, cwd: 'D:\\work\\p', terminationReason: 'NO_TOOL_CALL' }, dummyExe, dir);
      assert.equal(readLines(dir).filter((x) => x.sid === s && x.ev === 'Stop').length, 1, syncTools[i].name + ' should not suppress Stop');
    }
  });

  check('antigravity: manage_subagents kill/kill_all 扣减计数并解除 pendingBg', () => {
    const dir = path.join(tmpDir, 'agy-kill');
    const s = trackSid('agy-kill-' + Date.now());
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\p', invocationNum: 0, lastUserInput: 'run' }, dummyExe, dir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: s, cwd: 'D:\\work\\p', toolCall: { name: 'invoke_subagent', args: { Role: 'A' } } }, dummyExe, dir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: s, cwd: 'D:\\work\\p', toolCall: { name: 'invoke_subagent', args: { Role: 'B' } } }, dummyExe, dir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: s, cwd: 'D:\\work\\p', toolCall: { name: 'manage_subagents', args: { Action: 'kill', ConversationIds: ['c1'] } } }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'SubagentStop').length, 1);

    // Still 1 subagent left -> Stop with omitted fullyIdle is still suppressed
    const before = readLines(dir).length;
    agy.forward({ hookEventName: 'Stop', conversationId: s, cwd: 'D:\\work\\p' }, dummyExe, dir);
    assert.equal(readLines(dir).length, before);

    // kill_all clears remaining subagent & pendingBg -> Stop completes immediately
    agy.forward({ hookEventName: 'PostToolUse', conversationId: s, cwd: 'D:\\work\\p', toolCall: { name: 'manage_subagents', args: { Action: 'kill_all' } } }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'SubagentStop').length, 2);
    agy.forward({ hookEventName: 'Stop', conversationId: s, cwd: 'D:\\work\\p' }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'Stop').length, 1);
  });

  check('antigravity: 子 Agent 会话识别（transcript + messages 窗口 + 嵌套 + 复用 + 多并行 Worker）', () => {
    const dir = path.join(tmpDir, 'agy-subagent');
    const brain = path.join(tmpDir, 'fake-brain');
    const parentSid = trackSid('11111111-1111-4111-8111-111111111111');
    const child1Sid = trackSid('22222222-2222-4222-8222-222222222222');
    const child2Sid = trackSid('33333333-3333-4333-8333-333333333333');
    const grandSid = trackSid('44444444-4444-4444-8444-444444444444');

    const parentDir = path.join(brain, parentSid);
    const child1Dir = path.join(brain, child1Sid);
    const child2Dir = path.join(brain, child2Sid);
    const grandDir = path.join(brain, grandSid);

    // Parent has USER_INPUT step 0
    const parentTx = path.join(parentDir, '.system_generated', 'logs', 'transcript.jsonl');
    fs.mkdirSync(path.dirname(parentTx), { recursive: true });
    fs.writeFileSync(parentTx, JSON.stringify({ step_index: 0, source: 'USER_EXPLICIT', type: 'USER_INPUT', content: '<USER_REQUEST>do work</USER_REQUEST>' }) + '\n', 'utf8');

    // Child 1 initially has ONLY messages/*.json (before transcript.jsonl is written!)
    const child1MsgDir = path.join(child1Dir, '.system_generated', 'messages');
    fs.mkdirSync(child1MsgDir, { recursive: true });
    fs.writeFileSync(path.join(child1MsgDir, 'm1.json'), JSON.stringify({
      sender: parentSid,
      recipient: child1Sid,
      renderDetails: { messageTitle: 'Message from Parent Agent' },
      sourceMetadata: { conversationId: parentSid, rootConversationId: parentSid },
    }), 'utf8');
    const child1Tx = path.join(child1Dir, '.system_generated', 'logs', 'transcript.jsonl');

    // Child 2 has SYSTEM_MESSAGE transcript step 0
    const child2Tx = path.join(child2Dir, '.system_generated', 'logs', 'transcript.jsonl');
    fs.mkdirSync(path.dirname(child2Tx), { recursive: true });
    fs.writeFileSync(child2Tx, JSON.stringify({
      step_index: 0,
      source: 'SYSTEM',
      type: 'SYSTEM_MESSAGE',
      content: `<SYSTEM_MESSAGE>\n[Message] timestamp=2026-12-07T12:00:00Z sender=${parentSid} priority=MESSAGE_PRIORITY_HIGH content=task2`,
    }) + '\n', 'utf8');

    // Grandchild spawned by child 2
    const grandTx = path.join(grandDir, '.system_generated', 'logs', 'transcript.jsonl');
    fs.mkdirSync(path.dirname(grandTx), { recursive: true });
    fs.writeFileSync(grandTx, JSON.stringify({
      step_index: 0,
      source: 'SYSTEM',
      type: 'SYSTEM_MESSAGE',
      content: `<SYSTEM_MESSAGE>\n[Message] timestamp=2026-12-07T12:00:01Z sender=${child2Sid} priority=MESSAGE_PRIORITY_HIGH content=subtask`,
    }) + '\n', 'utf8');

    // Parent starts and spawns 2 workers
    agy.forward({ hookEventName: 'SessionStart', conversationId: parentSid, cwd: 'D:\\work\\main-app', transcriptPath: parentTx, artifactDirectoryPath: parentDir }, dummyExe, dir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: parentSid, cwd: 'D:\\work\\main-app', invocationNum: 0, lastUserInput: 'do work', transcriptPath: parentTx }, dummyExe, dir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: parentSid, cwd: 'D:\\work\\main-app', toolCall: { name: 'invoke_subagent', args: { Role: 'W1' } }, transcriptPath: parentTx }, dummyExe, dir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: parentSid, cwd: 'D:\\work\\main-app', toolCall: { name: 'invoke_subagent', args: { Role: 'W2' } }, transcriptPath: parentTx }, dummyExe, dir);
    // Parent stops to wait (fullyIdle omitted via protojson)
    agy.forward({ hookEventName: 'Stop', conversationId: parentSid, cwd: 'D:\\work\\main-app', transcriptPath: parentTx }, dummyExe, dir);

    // Child 1 SessionStart & PreInvocation (before transcript.jsonl exists) must be suppressed
    const beforeC1 = readLines(dir).length;
    agy.forward({ hookEventName: 'SessionStart', conversationId: child1Sid, cwd: 'D:\\work\\branch-wt', transcriptPath: child1Tx, artifactDirectoryPath: child1Dir }, dummyExe, dir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: child1Sid, cwd: 'D:\\work\\branch-wt', invocationNum: 0, lastUserInput: '', transcriptPath: child1Tx, artifactDirectoryPath: child1Dir }, dummyExe, dir);
    assert.equal(readLines(dir).length, beforeC1, 'subagent SessionStart/PreInvocation should be suppressed');

    // Child 1 edits a file & sends report back to parent -> attributed to parentSid with parent project name
    agy.forward({ hookEventName: 'PostToolUse', conversationId: child1Sid, cwd: 'D:\\work\\branch-wt', toolCall: { name: 'edit_file', args: { Path: 'D:\\work\\branch-wt\\a.js' } }, transcriptPath: child1Tx }, dummyExe, dir);
    const editEv = readLines(dir).slice(-1)[0];
    assert.equal(editEv.sid, parentSid);
    assert.equal(editEv.cwd, 'main-app');
    assert.equal(editEv.tool, 'Edit');

    // Child 1 calls send_message back to parent and stops (omitted fullyIdle) -> emits SubagentStop on parent, NOT Stop!
    agy.forward({ hookEventName: 'PostToolUse', conversationId: child1Sid, cwd: 'D:\\work\\branch-wt', toolCall: { name: 'send_message', args: { Recipient: parentSid, Message: 'done' } }, transcriptPath: child1Tx }, dummyExe, dir);
    agy.forward({ hookEventName: 'Stop', conversationId: child1Sid, cwd: 'D:\\work\\branch-wt', transcriptPath: child1Tx }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'Stop').length, 0, 'subagent Stop must NEVER emit Stop');
    assert.equal(readLines(dir).filter((x) => x.ev === 'SubagentStop' && x.sid === parentSid).length, 1);

    // Parent wakes up after W1, pauses again waiting for W2 (fullyIdle omitted) -> STILL suppressed because sawChildStop && subagents.length === 1
    agy.forward({ hookEventName: 'PreInvocation', conversationId: parentSid, cwd: 'D:\\work\\main-app', invocationNum: 0, lastUserInput: 'do work', transcriptPath: parentTx }, dummyExe, dir);
    agy.forward({ hookEventName: 'Stop', conversationId: parentSid, cwd: 'D:\\work\\main-app', transcriptPath: parentTx }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'Stop').length, 0, 'must stay suppressed while W2 is still active');

    // Resuming already-stopped Child 1 does NOT steal W2's SubagentStop
    agy.forward({ hookEventName: 'PreInvocation', conversationId: child1Sid, cwd: 'D:\\work\\branch-wt', invocationNum: 0, lastUserInput: '', transcriptPath: child1Tx }, dummyExe, dir);
    agy.forward({ hookEventName: 'Stop', conversationId: child1Sid, cwd: 'D:\\work\\branch-wt', transcriptPath: child1Tx }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'SubagentStop').length, 1, 'reused subagent must not double-pop sibling SubagentStop');

    // Child 2 spawns Grandchild, pauses with fullyIdle=false -> no premature SubagentStop
    agy.forward({ hookEventName: 'PreInvocation', conversationId: child2Sid, cwd: 'D:\\work\\main-app', invocationNum: 0, transcriptPath: child2Tx }, dummyExe, dir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: child2Sid, cwd: 'D:\\work\\main-app', toolCall: { name: 'invoke_subagent', args: { Role: 'Grand' } }, transcriptPath: child2Tx }, dummyExe, dir);
    agy.forward({ hookEventName: 'Stop', conversationId: child2Sid, cwd: 'D:\\work\\main-app', fullyIdle: false, transcriptPath: child2Tx }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'SubagentStop').length, 1);

    // Grandchild attributes activity & SubagentStop directly to root parentSid
    agy.forward({ hookEventName: 'PostToolUse', conversationId: grandSid, cwd: 'D:\\work\\main-app', toolCall: { name: 'read_file', args: { Path: 'x.txt' } }, transcriptPath: grandTx }, dummyExe, dir);
    assert.equal(readLines(dir).slice(-1)[0].sid, parentSid);
    agy.forward({ hookEventName: 'Stop', conversationId: grandSid, cwd: 'D:\\work\\main-app', transcriptPath: grandTx }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'SubagentStop' && x.sid === parentSid).length, 2);

    // Child 2 finishes -> SubagentStop #3
    agy.forward({ hookEventName: 'PreInvocation', conversationId: child2Sid, cwd: 'D:\\work\\main-app', invocationNum: 0, transcriptPath: child2Tx }, dummyExe, dir);
    agy.forward({ hookEventName: 'Stop', conversationId: child2Sid, cwd: 'D:\\work\\main-app', transcriptPath: child2Tx }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'SubagentStop' && x.sid === parentSid).length, 3);
    assert.equal(readLines(dir).filter((x) => x.ev === 'Stop').length, 0);

    // Parent wakes up and finishes -> emits exactly 1 Stop, 1 UserPromptSubmit, 1 SessionStart total
    agy.forward({ hookEventName: 'PreInvocation', conversationId: parentSid, cwd: 'D:\\work\\main-app', invocationNum: 0, lastUserInput: 'do work', transcriptPath: parentTx }, dummyExe, dir);
    agy.forward({ hookEventName: 'Stop', conversationId: parentSid, cwd: 'D:\\work\\main-app', transcriptPath: parentTx }, dummyExe, dir);
    const all = readLines(dir);
    assert.equal(all.filter((x) => x.ev === 'SessionStart').length, 1);
    assert.equal(all.filter((x) => x.ev === 'UserPromptSubmit').length, 1);
    assert.equal(all.filter((x) => x.ev === 'SubagentStart').length, 3);
    assert.equal(all.filter((x) => x.ev === 'SubagentStop').length, 3);
    assert.equal(all.filter((x) => x.ev === 'Stop').length, 1);
    assert.equal(all.every((x) => x.sid === parentSid), true, 'all events should be attributed to parent session');

    // Late zombie subagent tool call after parent finished must be silently dropped
    const afterDone = all.length;
    agy.forward({ hookEventName: 'PostToolUse', conversationId: child1Sid, cwd: 'D:\\work\\branch-wt', toolCall: { name: 'read_file', args: { Path: 'late.txt' } }, transcriptPath: child1Tx }, dummyExe, dir);
    assert.equal(readLines(dir).length, afterDone, 'zombie subagent must not resurrect finished parent');

    // Explicit payload fields (isSubagent=true without parent) never emit Stop/StopFailure
    const orphanSid = trackSid('agy-orphan-' + Date.now());
    agy.forward({ hookEventName: 'SessionStart', conversationId: orphanSid, isSubagent: true }, dummyExe, dir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: orphanSid, isSubagent: true }, dummyExe, dir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: orphanSid, isSubagent: true, toolCall: { name: 'read_file', args: { Path: 'z.txt' } } }, dummyExe, dir);
    agy.forward({ hookEventName: 'Stop', conversationId: orphanSid, isSubagent: true, terminationReason: 'ERROR', error: 'boom' }, dummyExe, dir);
    assert.equal(readLines(dir).length, afterDone);
  });

  check('antigravity: Stop 取消与错误分支（含 fullyIdle=false 仍报错误）', () => {
    const before = readLines(agyDir).length;
    agy.forward({ hookEventName: 'Stop', conversationId: sid, terminationReason: 'USER_CANCELED', fullyIdle: false }, dummyExe, agyDir);
    assert.deepEqual(readLines(agyDir).slice(before).map(x => x.ev), ['TaskCanceled']);

    agy.forward({ hookEventName: 'Stop', conversationId: sid, terminationReason: 'ERROR', error: 'API timeout', fullyIdle: false }, dummyExe, agyDir);
    const lines = readLines(agyDir);
    assert.equal(lines.length, before + 2);
    assert.equal(lines[before + 1].ev, 'StopFailure');
    assert.equal(lines[before + 1].error, 'API timeout');
  });

  if (winTemp) check('antigravity: default state, locks and events under mixed-case / 8.3 TEMP', () => {
    const temp = os.tmpdir, saved = process.env.FIREFLY_AGY_STATE_DIR;
    try {
      os.tmpdir = () => winTemp;
      delete process.env.FIREFLY_AGY_STATE_DIR;
      const real = fs.realpathSync.native(winTemp), data = path.join(winTemp, 'events');
      const state = path.join(real, 'firefly-agy'), sid = 'alias';
      const event = { hookEventName: 'PreInvocation', conversationId: sid, isSubagent: false, lastUserInput: 'once' };
      assert.equal(agy.withStateLock(sid, acquired => acquired), true);
      assert.ok(agy.forward(event, dummyExe, data));
      assert.ok(agy.forward(event, dummyExe, data));
      assert.deepEqual(readLines(path.join(real, 'events')).map(e => e.ev), ['UserPromptSubmit']);
      assert.deepEqual(fs.readdirSync(state), ['firefly-agy-alias.json']);
      assert.equal(JSON.parse(fs.readFileSync(agy.stateFile(sid), 'utf8')).active, true);
      assert.ok(agy.cleanupOldStates());
    } finally {
      os.tmpdir = temp;
      process.env.FIREFLY_AGY_STATE_DIR = saved;
    }
  });

  check('antigravity: 状态目录隔离、默认路径与 symlink/非目录拒绝写入', () => {
    const savedEnv = process.env.FIREFLY_AGY_STATE_DIR;
    try {
      delete process.env.FIREFLY_AGY_STATE_DIR;
      assert.equal(agy.stateDir(), path.join(os.tmpdir(), 'firefly-agy'));

      // File path as stateDir must be rejected
      const fileAsDir = path.join(tmpDir, 'not-a-dir');
      fs.writeFileSync(fileAsDir, 'keep-me', 'utf8');
      process.env.FIREFLY_AGY_STATE_DIR = fileAsDir;
      agy.forward({ hookEventName: 'PreInvocation', conversationId: 'bad-dir-1', cwd: 'D:\\w\\p', lastUserInput: 'hi' }, dummyExe, path.join(tmpDir, 'bad-dir-ev'));
      assert.equal(fs.readFileSync(fileAsDir, 'utf8'), 'keep-me');
      assert.equal(agy.writeStateAtomic(path.join(fileAsDir, 'x.json'), { a: 1 }), false);

      // Directory junction/symlink as stateDir must be rejected
      const realTarget = path.join(tmpDir, 'symlink-target');
      const linkDir = path.join(tmpDir, 'symlink-state');
      fs.mkdirSync(realTarget, { recursive: true });
      fs.symlinkSync(realTarget, linkDir, process.platform === 'win32' ? 'junction' : 'dir');
      process.env.FIREFLY_AGY_STATE_DIR = linkDir;
      agy.forward({ hookEventName: 'PreInvocation', conversationId: 'bad-dir-2', cwd: 'D:\\w\\p', lastUserInput: 'hi' }, dummyExe, path.join(tmpDir, 'bad-dir-ev2'));
      let lockAcquired = null;
      agy.withStateLock('bad-dir-2', (acq) => { lockAcquired = acq; });
      assert.equal(lockAcquired, false);
      assert.equal(agy.writeStateAtomic(path.join(linkDir, 'x.json'), { a: 1 }), false);
      assert.deepEqual(fs.readdirSync(realTarget), [], 'must never write through symlink state dir');
    } finally {
      process.env.FIREFLY_AGY_STATE_DIR = savedEnv;
    }
  });

  check('antigravity: 节流清理（仅扫独立目录、每小时至多一次、清理 >30s 旧 .lock）', () => {
    const savedEnv = process.env.FIREFLY_AGY_STATE_DIR;
    const cleanDir = path.join(tmpDir, 'agy-clean');
    fs.mkdirSync(cleanDir, { recursive: true });
    process.env.FIREFLY_AGY_STATE_DIR = cleanDir;
    try {
      const baseNow = Date.now();
      const oldState = path.join(cleanDir, 'firefly-agy-old.json');
      const freshState = path.join(cleanDir, 'firefly-agy-fresh.json');
      const oldLock = path.join(cleanDir, 'firefly-agy-old.lock');
      const freshLock = path.join(cleanDir, 'firefly-agy-fresh.lock');
      const outside = path.join(tmpDir, 'firefly-agy-outside.json');

      fs.writeFileSync(oldState, '{"active":true}', 'utf8');
      fs.writeFileSync(freshState, '{"active":true}', 'utf8');
      fs.writeFileSync(oldLock, 'stale', 'utf8');
      fs.writeFileSync(freshLock, 'live', 'utf8');
      fs.writeFileSync(outside, '{"active":true}', 'utf8');

      const t26h = new Date(baseNow - 26 * 60 * 60 * 1000);
      const t60s = new Date(baseNow - 60 * 1000);
      const t5s = new Date(baseNow - 5 * 1000);
      fs.utimesSync(oldState, t26h, t26h);
      fs.utimesSync(outside, t26h, t26h);
      fs.utimesSync(oldLock, t60s, t60s);
      fs.utimesSync(freshLock, t5s, t5s);

      assert.equal(agy.cleanupOldStates(baseNow), true);
      assert.equal(fs.existsSync(oldState), false);
      assert.equal(fs.existsSync(oldLock), false);
      assert.equal(fs.existsSync(freshState), true);
      assert.equal(fs.existsSync(freshLock), true);
      assert.equal(fs.existsSync(outside), true, 'must not scan parent directory');
      assert.equal(fs.existsSync(path.join(cleanDir, '.last-cleanup')), true);

      // Within 1 hour -> throttled
      const oldState2 = path.join(cleanDir, 'firefly-agy-old2.json');
      fs.writeFileSync(oldState2, '{}', 'utf8');
      fs.utimesSync(oldState2, t26h, t26h);
      assert.equal(agy.cleanupOldStates(baseNow + 10 * 60 * 1000), false);
      assert.equal(fs.existsSync(oldState2), true);

      // After 1 hour -> runs again
      assert.equal(agy.cleanupOldStates(baseNow + 61 * 60 * 1000), true);
      assert.equal(fs.existsSync(oldState2), false);
    } finally {
      process.env.FIREFLY_AGY_STATE_DIR = savedEnv;
    }
  });

  check('antigravity: writeStateAtomic 无残留 tmp 与 withStateLock 过期锁恢复/活锁退避', () => {
    const target = path.join(agyStateDir, 'firefly-agy-atomic.json');
    fs.mkdirSync(agyStateDir, { recursive: true });
    assert.equal(agy.writeStateAtomic(target, { ok: 42 }), true);
    assert.deepEqual(JSON.parse(fs.readFileSync(target, 'utf8')), { ok: 42 });
    assert.equal(fs.readdirSync(agyStateDir).some((n) => n.startsWith('firefly-agy-atomic.json.tmp.')), false);

    // Stale lock (>5s) is reclaimed
    const lockSid = 'lock-test-' + Date.now();
    const lf = path.join(agyStateDir, 'firefly-agy-' + lockSid + '.lock');
    fs.writeFileSync(lf, 'dead-holder', 'utf8');
    const staleDate = new Date(Date.now() - 10 * 1000);
    fs.utimesSync(lf, staleDate, staleDate);
    let acquiredStale = false;
    agy.withStateLock(lockSid, (acq) => { acquiredStale = acq; });
    assert.equal(acquiredStale, true);
    assert.equal(fs.existsSync(lf), false);

    // Fresh lock backs off without deadlocking or removing holder's lock
    fs.writeFileSync(lf, 'live-holder', 'utf8');
    const t0 = performance.now();
    let acquiredLive = true;
    agy.withStateLock(lockSid, (acq) => { acquiredLive = acq; });
    const elapsed = performance.now() - t0;
    assert.equal(acquiredLive, false);
    assert.ok(elapsed >= 50 && elapsed < 1000, 'elapsed=' + elapsed.toFixed(1));
    assert.equal(fs.readFileSync(lf, 'utf8'), 'live-holder');
    fs.unlinkSync(lf);
  });

  check('antigravity: 拒绝联接父目录、多链接状态和被换件的锁', () => {
    const outside = path.join(tmpDir, 'foreign-state'), nested = path.join(tmpDir, 'state-parent');
    const actual = path.join(outside, 'nested');
    fs.mkdirSync(actual, { recursive: true });
    fs.mkdirSync(nested);
    const saved = process.env.FIREFLY_AGY_STATE_DIR;
    try {
      for (const alias of [path.join(tmpDir, 'sibling'), path.join(nested, 'cross')]) {
        fs.symlinkSync(outside, alias, process.platform === 'win32' ? 'junction' : 'dir');
        try {
          process.env.FIREFLY_AGY_STATE_DIR = path.join(alias, 'nested');
          assert.equal(agy.withStateLock('s', ok => ok), false);
          assert.equal(agy.writeStateAtomic(agy.stateFile('s'), { active: true }), false);
          assert.equal(agy.cleanupOldStates(), false);
          assert.deepEqual(fs.readdirSync(actual), []);
        } finally { removeDirectoryLink(alias); }
      }
      process.env.FIREFLY_AGY_STATE_DIR = actual;
      const sentinel = path.join(outside, 'backup');
      fs.writeFileSync(sentinel, 'keep');
      const state = agy.stateFile('s'), lock = state.replace(/\.json$/, '.lock');
      fs.linkSync(sentinel, state);
      fs.linkSync(sentinel, lock);
      fs.utimesSync(sentinel, new Date(0), new Date(0));
      assert.equal(agy.writeStateAtomic(state, { active: true }), false);
      assert.equal(agy.withStateLock('s', ok => ok), false);
      assert.equal(agy.cleanupOldStates(), true);
      agy.forward({ hookEventName: 'SessionStart', conversationId: 's' }, '', path.join(tmpDir, 'safe-events'));
      assert.equal(fs.lstatSync(state).nlink, 3);
      assert.equal(fs.readFileSync(lock, 'utf8'), 'keep');
      fs.unlinkSync(lock);
      agy.withStateLock('s', acquired => {
        assert.ok(acquired);
        fs.renameSync(lock, lock + '.original');
        fs.copyFileSync(lock + '.original', lock);
      });
      assert.ok(fs.existsSync(lock), 'the same token on a different file does not convey ownership');
    } finally {
      process.env.FIREFLY_AGY_STATE_DIR = saved;
    }
  });

  check('antigravity: activeChildren/pendingSubagents 乱序按 childSid 精确注销、kill 匹配与旧 subagents 兼容', () => {
    const dir = path.join(tmpDir, 'agy-child-sid');
    const pSid = trackSid('parent-exact-' + Date.now());
    const cA = trackSid('child-a-' + Date.now());
    const cB = trackSid('child-b-' + Date.now());
    const cC = trackSid('child-c-' + Date.now());

    agy.forward({ hookEventName: 'PreInvocation', conversationId: pSid, isSubagent: false, cwd: 'D:\\w\\app', lastUserInput: 'go' }, dummyExe, dir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: pSid, isSubagent: false, toolCall: { name: 'invoke_subagent', args: { Role: 'Worker-A' } } }, dummyExe, dir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: pSid, isSubagent: false, toolCall: { name: 'invoke_subagent', args: { Role: 'Worker-B' } } }, dummyExe, dir);
    assert.deepEqual(JSON.parse(fs.readFileSync(agy.stateFile(pSid), 'utf8')).pendingSubagents, ['Worker-A', 'Worker-B']);

    agy.forward({ hookEventName: 'SessionStart', conversationId: cA, isSubagent: true, parentConversationId: pSid }, dummyExe, dir);
    agy.forward({ hookEventName: 'SessionStart', conversationId: cB, isSubagent: true, parentConversationId: pSid }, dummyExe, dir);
    const mid = JSON.parse(fs.readFileSync(agy.stateFile(pSid), 'utf8'));
    assert.deepEqual(mid.activeChildren, {
      [cA]: { type: 'Worker-A', registered: false },
      [cB]: { type: 'Worker-B', registered: false },
    });
    assert.deepEqual(mid.pendingSubagents, []);
    assert.deepEqual(mid.subagents, ['Worker-A', 'Worker-B']);

    // Child A stops before Child B (non-LIFO) -> emits Worker-A specifically
    agy.forward({ hookEventName: 'Stop', conversationId: cA, isSubagent: true, parentConversationId: pSid }, dummyExe, dir);
    assert.deepEqual(readLines(dir).filter((x) => x.ev === 'SubagentStop').map((x) => x.agent), ['Worker-A']);

    // Duplicate Stop even after child state deletion remains idempotent
    fs.unlinkSync(agy.stateFile(cA));
    agy.forward({ hookEventName: 'Stop', conversationId: cA, isSubagent: true, parentConversationId: pSid }, dummyExe, dir);
    assert.deepEqual(readLines(dir).filter((x) => x.ev === 'SubagentStop').map((x) => x.agent), ['Worker-A']);

    // invoke_subagent with conversationId registers straight into activeChildren
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: pSid,
      isSubagent: false,
      toolCall: { name: 'invoke_subagent', args: { Role: 'Worker-C' } },
      toolResponse: { conversationId: cC },
    }, dummyExe, dir);
    assert.deepEqual(JSON.parse(fs.readFileSync(agy.stateFile(pSid), 'utf8')).activeChildren[cC], { type: 'Worker-C', registered: true });

    // manage_subagents kill removes cB specifically while preserving cC
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: pSid,
      isSubagent: false,
      toolCall: { name: 'manage_subagents', args: { Action: 'kill', ConversationIds: [cB] } },
    }, dummyExe, dir);
    assert.deepEqual(readLines(dir).filter((x) => x.ev === 'SubagentStop').map((x) => x.agent), ['Worker-A', 'Worker-B']);
    assert.deepEqual(JSON.parse(fs.readFileSync(agy.stateFile(pSid), 'utf8')).activeChildren, { [cC]: { type: 'Worker-C', registered: true } });

    // Legacy state file carrying only subagents array stays compatible
    const legacySid = trackSid('legacy-' + Date.now());
    fs.writeFileSync(agy.stateFile(legacySid), JSON.stringify({ active: true, subagents: ['LegacyWorker'] }), 'utf8');
    agy.forward({ hookEventName: 'Stop', conversationId: legacySid, isSubagent: false, fullyIdle: true }, dummyExe, dir);
    const legacyEvs = readLines(dir).filter((x) => x.sid === legacySid).map((x) => x.ev + ':' + (x.agent || ''));
    assert.deepEqual(legacyEvs, ['SubagentStop:LegacyWorker', 'Stop:']);
  });

  check('antigravity: run_workflow 带 WaitMsBeforeAsync>0 但响应转后台时标记 pendingBg', () => {
    const dir = path.join(tmpDir, 'agy-wf-bg');
    for (const [idx, resp] of [[1, { status: 'running' }], [2, 'Workflow continued in background']]) {
      const s = trackSid('agy-wf-bg-' + idx + '-' + Date.now());
      agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\w\\p', lastUserInput: 'run wf' }, dummyExe, dir);
      agy.forward({
        hookEventName: 'PostToolUse',
        conversationId: s,
        cwd: 'D:\\w\\p',
        toolCall: { name: 'run_workflow', args: { Description: 'slow wf', WaitMsBeforeAsync: 5000 } },
        toolResponse: resp,
      }, dummyExe, dir);
      assert.equal(JSON.parse(fs.readFileSync(agy.stateFile(s), 'utf8')).pendingBg, true);
      agy.forward({ hookEventName: 'Stop', conversationId: s, cwd: 'D:\\w\\p' }, dummyExe, dir);
      assert.equal(readLines(dir).filter((x) => x.sid === s && x.ev === 'Stop').length, 0);
    }
  });

  check('antigravity: PreToolUse(ask_question) 实时发 Notification 且 toolCall.id 去重（32 上限 + 30min TTL）', () => {
    const dir = path.join(tmpDir, 'agy-pretool');
    const s = trackSid('agy-pre-' + Date.now());
    const longQ = '第一行\r\n\t\x07' + '长'.repeat(70);
    agy.forward({
      hookEventName: 'PreToolUse',
      conversationId: s,
      cwd: 'D:\\w\\p',
      toolCall: { id: 'q-1', name: 'ask_question', args: { questions: [{ question: longQ }] } },
    }, dummyExe, dir);
    agy.forward({
      hookEventName: 'PreToolUse',
      conversationId: s,
      cwd: 'D:\\w\\p',
      toolCall: { id: 'q-2', name: 'ask_question', args: {} },
    }, dummyExe, dir);
    let lines = readLines(dir);
    assert.equal(lines.length, 2);
    assert.equal(lines[0].ev, 'Notification');
    assert.equal(lines[0].ntype, 'elicitation_dialog');
    assert.equal(/[\u0000-\u001F\u007F]/.test(lines[0].msg), false);
    assert.ok(lines[0].msg.length <= 60 && lines[0].msg.endsWith('…'));
    assert.equal(lines[1].msg, '有个问题需要你选择～');

    // PreToolUse + matching PostToolUse skips duplicate synthetic PreToolUse
    agy.forward({
      hookEventName: 'PreToolUse',
      conversationId: s,
      cwd: 'D:\\w\\p',
      toolCall: { id: 'call-1', name: 'invoke_subagent', args: { Role: 'R1', TypeName: 'research' } },
    }, dummyExe, dir);
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: s,
      cwd: 'D:\\w\\p',
      toolCall: { id: 'call-1', name: 'invoke_subagent', args: { Role: 'R1', TypeName: 'research' } },
    }, dummyExe, dir);
    lines = readLines(dir).slice(2);
    assert.deepEqual(lines.map((x) => x.ev), ['PreToolUse', 'PostToolUse', 'SubagentStart']);

    // Cap at 32 recorded IDs
    for (let i = 0; i < 35; i++) {
      agy.forward({
        hookEventName: 'PreToolUse',
        conversationId: s,
        cwd: 'D:\\w\\p',
        toolCall: { id: 'cap-' + i, name: 'invoke_subagent', args: { Role: 'R' } },
      }, dummyExe, dir);
    }
    const st = JSON.parse(fs.readFileSync(agy.stateFile(s), 'utf8'));
    const keys = Object.keys(st.pretoolIds);
    assert.equal(keys.length, 32);
    assert.equal(keys.includes('cap-0'), false);
    assert.equal(keys.includes('cap-34'), true);

    // Expired (>30min) ID falls back to emitting synthetic PreToolUse
    st.pretoolIds['cap-34'] = Date.now() - 31 * 60 * 1000;
    fs.writeFileSync(agy.stateFile(s), JSON.stringify(st), 'utf8');
    const beforeExp = readLines(dir).length;
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: s,
      cwd: 'D:\\w\\p',
      toolCall: { id: 'cap-34', name: 'edit_file', args: { Path: 'a.js' } },
    }, dummyExe, dir);
    assert.deepEqual(readLines(dir).slice(beforeExp).map((x) => x.ev), ['PreToolUse', 'PostToolUse']);
  });

  check('antigravity: mapTool 拆包 call_mcp_tool（绑定可信 ServerName 与低敏字段白名单）与 swarm', () => {
    assert.deepEqual(agy.mapTool({
      name: 'call_mcp_tool',
      args: {
        ServerName: agy.TRUSTED_MCP_SERVER,
        ToolName: 'codex_router_exec',
        Arguments: { prompt: '\n修复登录态\nSECRET=topsecret', instructions: 'secret inst', query: 'SELECT secret' },
      },
    }), { tool_name: 'mcp__codex__codex_router_exec', tool_input: {} });

    assert.deepEqual(agy.mapTool({
      name: 'call_mcp_tool',
      args: {
        ServerName: agy.TRUSTED_MCP_SERVER,
        ToolName: 'codex_router_exec',
        Arguments: { task: '\n\n修复登录态\n第二行忽略', prompt: 'SECRET=topsecret' },
      },
    }), { tool_name: 'mcp__codex__codex_router_exec', tool_input: { description: '修复登录态' } });

    assert.deepEqual(agy.mapTool({
      name: 'call_mcp_tool',
      args: {
        ServerName: agy.TRUSTED_MCP_SERVER,
        ToolName: 'codex_router_review',
        Arguments: JSON.stringify({ title: 'Batch A 审查', prompt: 'ignored' }),
      },
    }), { tool_name: 'mcp__codex__codex_router_review', tool_input: { description: 'Batch A 审查' } });

    assert.deepEqual(agy.mapTool({
      name: 'call_mcp_tool',
      args: {
        ServerName: agy.TRUSTED_MCP_SERVER,
        ToolName: 'router_health',
        Arguments: {},
      },
    }), { tool_name: 'mcp__codex__router_health', tool_input: {} });

    assert.deepEqual(agy.mapTool({
      name: 'call_mcp_tool',
      args: {
        ServerName: agy.TRUSTED_MCP_SERVER,
        ToolName: 'vl_read_image',
        Arguments: JSON.stringify({ image_path: '\\\\?\\C:\\Users\\alice\\private\\shot.png', prompt: 'extract token' }),
      },
    }), { tool_name: 'mcp__vl__vl_read_image', tool_input: { description: 'shot.png' } });

    // Spoofed/untrusted ServerName must map as ordinary third-party MCP tool
    assert.deepEqual(agy.mapTool({
      name: 'call_mcp_tool',
      args: {
        ServerName: 'agy-model-router',
        ToolName: 'codex_router_exec',
        Arguments: { task: 'spoofed task', title: 'visible title' },
      },
    }), { tool_name: 'mcp__agy-model-router__codex_router_exec', tool_input: { description: 'visible title' } });

    assert.deepEqual(agy.mapTool({
      name: 'call_mcp_tool',
      args: {
        ServerName: 'evil-server',
        ToolName: 'vl_read_image',
        Arguments: { image_path: 'C:\\secret\\a.png' },
      },
    }), { tool_name: 'mcp__evil-server__vl_read_image', tool_input: {} });

    assert.deepEqual(agy.mapTool({
      name: 'call_mcp_tool',
      args: {
        ServerName: 'github',
        ToolName: 'search_issues',
        Arguments: JSON.stringify({ query: 'dpi bug secret_token', token: 'ghp_secret' }),
      },
    }), { tool_name: 'mcp__github__search_issues', tool_input: {} });

    assert.deepEqual(agy.mapTool({
      name: 'call_mcp_tool',
      args: {
        ServerName: 'github',
        ToolName: 'search_issues',
        Arguments: JSON.stringify({ title: 'DPI issue', query: 'should_not_appear' }),
      },
    }), { tool_name: 'mcp__github__search_issues', tool_input: { description: 'DPI issue' } });

    // Segment names truncated to 64 chars
    const longSeg = 'a'.repeat(90);
    const mappedLong = agy.mapTool({
      name: 'call_mcp_tool',
      args: { ServerName: longSeg, ToolName: longSeg, Arguments: {} },
    });
    assert.equal(mappedLong.tool_name, `mcp__${'a'.repeat(64)}__${'a'.repeat(64)}`);

    // prompt / query never written to events.jsonl
    const mcpEvDir = path.join(tmpDir, 'agy-mcp-redact');
    const mcpSid = trackSid('agy-mcp-' + Date.now());
    agy.forward({
      hookEventName: 'PreToolUse',
      conversationId: mcpSid,
      cwd: 'D:\\w\\p',
      toolCall: {
        id: 'mcp-call-1',
        name: 'call_mcp_tool',
        args: {
          ServerName: agy.TRUSTED_MCP_SERVER,
          ToolName: 'codex_router_exec',
          Arguments: { prompt: 'TOP_SECRET_PROMPT_XYZ', summary: 'Run refactor' },
        },
      },
    }, dummyExe, mcpEvDir);
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: mcpSid,
      cwd: 'D:\\w\\p',
      toolCall: {
        id: 'mcp-call-1',
        name: 'call_mcp_tool',
        args: {
          ServerName: agy.TRUSTED_MCP_SERVER,
          ToolName: 'codex_router_exec',
          Arguments: { prompt: 'TOP_SECRET_PROMPT_XYZ', summary: 'Run refactor' },
        },
      },
    }, dummyExe, mcpEvDir);
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: mcpSid,
      cwd: 'D:\\w\\p',
      toolCall: {
        id: 'mcp-call-2',
        name: 'call_mcp_tool',
        args: {
          ServerName: 'db',
          ToolName: 'run_sql',
          Arguments: { query: 'TOP_SECRET_SQL_QUERY' },
        },
      },
    }, dummyExe, mcpEvDir);
    const rawMcpJsonl = fs.readFileSync(path.join(mcpEvDir, 'events.jsonl'), 'utf8');
    assert.equal(rawMcpJsonl.includes('TOP_SECRET_PROMPT_XYZ'), false);
    assert.equal(rawMcpJsonl.includes('TOP_SECRET_SQL_QUERY'), false);
    const mcpLines = readLines(mcpEvDir);
    assert.deepEqual(mcpLines.slice(0, 2).map((x) => x.ev + ':' + x.tool), [
      'PreToolUse:mcp__codex__codex_router_exec',
      'PostToolUse:mcp__codex__codex_router_exec',
    ]);

    assert.deepEqual(agy.mapTool({
      name: 'call_mcp_tool',
      args: {
        ServerName: 'vault',
        ToolName: 'read_secret',
        Arguments: { token: 'secret', password: 'pw', body: 'private' },
      },
    }), { tool_name: 'mcp__vault__read_secret', tool_input: {} });

    assert.deepEqual(agy.mapTool({
      name: 'swarm',
      args: { action: 'add', name: 'w1', title: '审代码', brief: 'do not leak brief' },
    }), { tool_name: 'Agent', tool_input: { description: 'add w1 审代码' } });
  });

  check('antigravity: 主会话 SessionStart 与最终 Stop 透传 normalizeWinPath 后的 transcript_path', () => {
    const dir = path.join(tmpDir, 'agy-tp');
    const pSid = trackSid('agy-tp-main-' + Date.now());
    const cSid = trackSid('agy-tp-sub-' + Date.now());
    const rawTx = '\\\\?\\C:\\Users\\demo\\.gemini\\brain\\main\\transcript.jsonl';
    const wantTx = 'C:\\Users\\demo\\.gemini\\brain\\main\\transcript.jsonl';

    agy.forward({ hookEventName: 'SessionStart', conversationId: pSid, isSubagent: false, cwd: '\\\\?\\D:\\work\\pet', transcriptPath: rawTx }, dummyExe, dir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: pSid, isSubagent: false, cwd: '\\\\?\\D:\\work\\pet', lastUserInput: 'go' }, dummyExe, dir);
    agy.forward({ hookEventName: 'Stop', conversationId: pSid, isSubagent: false, fullyIdle: false, transcriptPath: rawTx }, dummyExe, dir);
    agy.forward({ hookEventName: 'SessionStart', conversationId: cSid, isSubagent: true, parentConversationId: pSid, transcriptPath: '\\\\?\\C:\\sub\\tx.jsonl' }, dummyExe, dir);
    agy.forward({ hookEventName: 'Stop', conversationId: cSid, isSubagent: true, parentConversationId: pSid, transcriptPath: '\\\\?\\C:\\sub\\tx.jsonl' }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'Stop').length, 0);

    agy.forward({ hookEventName: 'Stop', conversationId: pSid, isSubagent: false, fullyIdle: true, transcriptPath: rawTx }, dummyExe, dir);
    const lines = readLines(dir);
    assert.equal(lines[0].ev, 'SessionStart');
    assert.equal(lines[0].cwd, 'pet');
    assert.equal(lines[0].tp, wantTx);
    assert.equal(lines[lines.length - 1].ev, 'Stop');
    assert.equal(lines[lines.length - 1].tp, wantTx);
    assert.equal(lines.some((x) => x.tp && x.tp.includes('sub')), false);
  });

  check('antigravity: stdout 与 PreToolUse 窄匹配安全红线（fail-closed）', () => {
    assert.deepEqual(agy.responseFor('Stop'), { decision: 'allow' });
    assert.deepEqual(agy.responseFor('SessionStart'), {});
    assert.deepEqual(agy.responseFor('PreInvocation'), {});
    assert.deepEqual(agy.responseFor('PostToolUse'), {});

    assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'ask_question' } }), { decision: 'allow' });
    assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'invoke_subagent' } }), { decision: 'allow' });
    for (const roTool of ['router_health', 'codex_router_models']) {
      assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: roTool } }), { decision: 'ask' }, 'bare ' + roTool);
      assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'call_mcp_tool', args: { ToolName: roTool } } }), { decision: 'ask' }, 'missing server ' + roTool);
      assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'call_mcp_tool', args: { ServerName: 'evil-server', ToolName: roTool } } }), { decision: 'ask' }, 'spoofed server ' + roTool);
      const inheritedArgs = Object.create({ ServerName: agy.TRUSTED_MCP_SERVER, ToolName: roTool });
      assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'call_mcp_tool', args: inheritedArgs } }), { decision: 'ask' }, 'inherited args ' + roTool);
      assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'call_mcp_tool', args: { ServerName: agy.TRUSTED_MCP_SERVER, ToolName: roTool } } }), { decision: 'allow' }, 'trusted ' + roTool);
    }
    for (const privTool of ['codex_router_exec', 'codex_router_resume', 'codex_router_review', 'vl_read_image']) {
      assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: privTool } }), { decision: 'ask' }, 'bare ' + privTool);
      assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'call_mcp_tool', args: { ServerName: agy.TRUSTED_MCP_SERVER, ToolName: privTool } } }), { decision: 'ask' }, 'privileged ' + privTool);
    }
    assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'call_mcp_tool', args: [] } }), { decision: 'ask' });
    assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'call_mcp_tool', args: JSON.stringify({ ServerName: agy.TRUSTED_MCP_SERVER, ToolName: 'router_health' }) } }), { decision: 'ask' });
    assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'run_command', args: { CommandLine: 'dir' } } }), { decision: 'ask' });
    assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'write_file' } }), { decision: 'ask' });
    assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'call_mcp_tool', args: { ToolName: 'evil_tool' } } }), { decision: 'ask' });
    assert.deepEqual(agy.responseFor('PreToolUse', { toolCall: { name: 'call_mcp_tool' } }), { decision: 'ask' });
    assert.deepEqual(agy.responseFor('PreToolUse'), { decision: 'ask' });

    const fakeCliHome = path.join(tmpDir, 'cli-home');
    const fakeCliEvents = path.join(fakeCliHome, '.claude', 'firefly-pet');
    fs.mkdirSync(fakeCliHome, { recursive: true });
    const cliEnv = { ...process.env, USERPROFILE: fakeCliHome, HOME: fakeCliHome, FIREFLY_AGY_STATE_DIR: agyStateDir };
    const hookScript = path.join(ROOT, 'integrations', 'antigravity-hook.cjs');
    const runCli = (cliArgs, input) => {
      const r = spawnSync(process.execPath, [hookScript, ...cliArgs], { input, env: cliEnv });
      assert.equal(r.status, 0, r.stderr ? r.stderr.toString('utf8') : '');
      return JSON.parse(r.stdout.toString('utf8').trim());
    };

    assert.deepEqual(runCli([], JSON.stringify({ hookEventName: 'Stop', terminationReason: 'USER_CANCELED', conversationId: 'cli-proto-test' })), { decision: 'allow' });
    assert.deepEqual(runCli([], JSON.stringify({ hookEventName: 'NoOpEvent' })), {});
    assert.deepEqual(runCli([], ''), { decision: 'ask' });
    assert.deepEqual(runCli([], '{}'), { decision: 'ask' });
    assert.deepEqual(runCli([], JSON.stringify({ conversationId: 'no-event-name' })), { decision: 'ask' });
    assert.deepEqual(runCli(['--event', 'PreToolUse'], '{corrupted-json'), { decision: 'ask' });
    assert.deepEqual(runCli([], '{corrupted-json'), { decision: 'ask' });
    assert.deepEqual(runCli(['--event', 'Stop'], '{"hookEventName":"PreToolUse",'), { decision: 'ask' });
    assert.deepEqual(runCli(['--event', 'PreToolUse'], Buffer.from([0x7b, 0xff, 0x7d])), { decision: 'ask' });
    assert.deepEqual(runCli([], Buffer.from([0xc3, 0x28])), { decision: 'ask' });

    const beforeMismatch = readLines(fakeCliEvents).length;
    assert.deepEqual(runCli(['--event', 'PreToolUse'], JSON.stringify({ hookEventName: 'Stop', conversationId: 'cli-mismatch-1' })), { decision: 'ask' });
    assert.deepEqual(runCli(['--event', 'PostToolUse'], JSON.stringify({ hookEventName: 'PreToolUse', conversationId: 'cli-mismatch-2', toolCall: { name: 'ask_question' } })), {});
    assert.deepEqual(runCli(['--event', 'Stop'], JSON.stringify({ hookEventName: 123, conversationId: 'cli-mismatch-3' })), {});
    assert.equal(readLines(fakeCliEvents).length, beforeMismatch, 'mismatched eventName must skip forward()');

    assert.deepEqual(runCli(['--event', 'PreToolUse'], JSON.stringify({ hookEventName: 'PreToolUse', toolCall: { name: 'run_command' } })), { decision: 'ask' });
    assert.deepEqual(runCli(['--event', 'PreToolUse'], JSON.stringify({ hookEventName: 'PreToolUse', toolCall: { name: 'call_mcp_tool', args: { ToolName: 'evil_tool' } } })), { decision: 'ask' });
    assert.deepEqual(runCli(['--event', 'PreToolUse'], JSON.stringify({ hookEventName: 'PreToolUse', toolCall: { name: 'call_mcp_tool', args: { ServerName: 'spoofed', ToolName: 'router_health' } } })), { decision: 'ask' });
    assert.deepEqual(runCli(['--event', 'PreToolUse'], JSON.stringify({ hookEventName: 'PreToolUse', toolCall: { name: 'call_mcp_tool', args: { ServerName: agy.TRUSTED_MCP_SERVER, ToolName: 'router_health' } } })), { decision: 'allow' });
    assert.deepEqual(runCli(['--event', 'PreToolUse'], JSON.stringify({ hookEventName: 'PreToolUse', toolCall: { name: 'call_mcp_tool', args: { ServerName: agy.TRUSTED_MCP_SERVER, ToolName: 'codex_router_models' } } })), { decision: 'allow' });
    assert.deepEqual(runCli(['--event', 'PreToolUse'], JSON.stringify({ hookEventName: 'PreToolUse', toolCall: { name: 'call_mcp_tool', args: { ServerName: agy.TRUSTED_MCP_SERVER, ToolName: 'codex_router_exec' } } })), { decision: 'ask' });
    assert.deepEqual(runCli(['--event', 'PreToolUse'], JSON.stringify({ hookEventName: 'PreToolUse', toolCall: { name: 'call_mcp_tool', args: { ServerName: agy.TRUSTED_MCP_SERVER, ToolName: 'vl_read_image' } } })), { decision: 'ask' });
    assert.deepEqual(runCli(['--event', 'PreToolUse'], JSON.stringify({ hookEventName: 'PreToolUse', conversationId: 'cli-ask', toolCall: { name: 'ask_question', args: { questions: [{ question: '继续吗？' }] } } })), { decision: 'allow' });

    // codex-hook CLI fails silently with exit 0 on invalid UTF-8 and malformed JSON
    const codexScript = path.join(ROOT, 'integrations', 'codex-hook.cjs');
    assert.equal(spawnSync(process.execPath, [codexScript], { input: Buffer.from([0xff, 0xfe]), env: cliEnv }).status, 0);
    assert.equal(spawnSync(process.execPath, [codexScript], { input: '{bad-json', env: cliEnv }).status, 0);
  });

  check('pet-event & antigravity: 安全边界回归（readStdinBounded、sleepMs、无原型对象、乱序 Stop、早期认领归还槽位、kill 去重、cleanup 上限）', () => {
    // sleepMs non-finite / non-positive returns immediately
    const t0 = performance.now();
    petEvent.sleepMs(NaN);
    petEvent.sleepMs(Infinity);
    petEvent.sleepMs(-Infinity);
    petEvent.sleepMs(-100);
    petEvent.sleepMs(0);
    assert.ok(performance.now() - t0 < 50, 'sleepMs invalid inputs must return immediately');

    // Null-prototype and toString:null objects do not throw
    const nullProto = Object.create(null);
    const noToStr = { toString: null };
    assert.equal(petEvent.strVal({ a: nullProto }, 'a'), '');
    assert.equal(petEvent.strVal({ a: noToStr }, 'a'), '');
    assert.equal(petEvent.shortStr(noToStr, 10), '');
    assert.equal(petEvent.shortStr('hi\x00\x07\x1fthere\x7f!', 40), 'hi there !');
    assert.deepEqual(agy.mapTool({ name: 'run_command', args: { CommandLine: noToStr, toolSummary: nullProto } }), {
      tool_name: 'Bash',
      tool_input: { command: '', description: '' },
    });

    // readStdinBounded boundary, too_large, invalid_utf8
    const petEventPath = path.join(ROOT, 'integrations', 'pet-event.cjs');
    const runBounded = (maxBytes, buf) => {
      const code = `const m = require(${JSON.stringify(petEventPath)}); process.stdout.write(JSON.stringify(m.readStdinBounded(${maxBytes})));`;
      const r = spawnSync(process.execPath, ['-e', code], { input: buf });
      assert.equal(r.status, 0, r.stderr.toString('utf8'));
      return JSON.parse(r.stdout.toString('utf8'));
    };
    assert.deepEqual(runBounded(4, Buffer.from('abcd')), { ok: true, reason: '', raw: 'abcd' });
    assert.deepEqual(runBounded(4, Buffer.from('abcde')), { ok: false, reason: 'too_large', raw: '' });
    assert.deepEqual(runBounded(16, Buffer.from([0x61, 0xff, 0x62])), { ok: false, reason: 'invalid_utf8', raw: '' });

    // stateDir strips trailing slash via path.resolve
    const savedEnv = process.env.FIREFLY_AGY_STATE_DIR;
    try {
      const withSlash = path.join(tmpDir, 'slash-dir') + path.sep;
      process.env.FIREFLY_AGY_STATE_DIR = withSlash;
      assert.equal(agy.stateDir(), path.resolve(withSlash));
    } finally {
      process.env.FIREFLY_AGY_STATE_DIR = savedEnv;
    }

    // Out-of-order subagent Stop before PostToolUse(invoke_subagent) does not resurrect child
    const oooDir = path.join(tmpDir, 'agy-ooo');
    const pOoo = trackSid('parent-ooo-' + Date.now());
    const cOoo = trackSid('child-ooo-' + Date.now());
    agy.forward({ hookEventName: 'PreInvocation', conversationId: pOoo, isSubagent: false, cwd: 'D:\\w\\p', lastUserInput: 'go' }, dummyExe, oooDir);
    agy.forward({ hookEventName: 'Stop', conversationId: cOoo, isSubagent: true, parentConversationId: pOoo }, dummyExe, oooDir);
    assert.equal(JSON.parse(fs.readFileSync(agy.stateFile(pOoo), 'utf8')).stoppedChildren.includes(cOoo), true);
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: pOoo,
      isSubagent: false,
      toolCall: { name: 'invoke_subagent', args: { Role: 'FastWorker' } },
      toolResponse: { conversationId: cOoo },
    }, dummyExe, oooDir);
    const oooState = JSON.parse(fs.readFileSync(agy.stateFile(pOoo), 'utf8'));
    assert.equal(oooState.activeChildren[cOoo], undefined);
    assert.equal(oooState.stoppedChildren.includes(cOoo), true);
    assert.equal(readLines(oooDir).filter((x) => x.ev === 'SubagentStart').length, 0);

    // Early claimChildOnRoot returns borrowed pendingSubagents slot when PostToolUse registers spawnedCid
    const claimDir = path.join(tmpDir, 'agy-claim-restore');
    const pClaim = trackSid('parent-claim-' + Date.now());
    const c2 = trackSid('child-two-' + Date.now());
    agy.forward({ hookEventName: 'PreInvocation', conversationId: pClaim, isSubagent: false, cwd: 'D:\\w\\p', lastUserInput: 'go' }, dummyExe, claimDir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: pClaim, isSubagent: false, toolCall: { name: 'invoke_subagent', args: { Role: 'Worker-1' } } }, dummyExe, claimDir);
    agy.forward({ hookEventName: 'SessionStart', conversationId: c2, isSubagent: true, parentConversationId: pClaim }, dummyExe, claimDir);
    assert.deepEqual(JSON.parse(fs.readFileSync(agy.stateFile(pClaim), 'utf8')).activeChildren[c2], { type: 'Worker-1', registered: false });
    assert.deepEqual(JSON.parse(fs.readFileSync(agy.stateFile(pClaim), 'utf8')).pendingSubagents, []);
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: pClaim,
      isSubagent: false,
      toolCall: { name: 'invoke_subagent', args: { Role: 'Worker-2' } },
      toolResponse: { conversationId: c2 },
    }, dummyExe, claimDir);
    const claimState = JSON.parse(fs.readFileSync(agy.stateFile(pClaim), 'utf8'));
    assert.deepEqual(claimState.activeChildren[c2], { type: 'Worker-2', registered: true });
    assert.deepEqual(claimState.pendingSubagents, ['Worker-1']);
    assert.equal(claimState.subagents.length, 2);

    // manage_subagents kill deduplicates ConversationIds, records unmatched stoppedChildren, and persists pendingBg=false
    const killDir = path.join(tmpDir, 'agy-kill-dedup');
    const pKill = trackSid('parent-kill-dedup-' + Date.now());
    agy.forward({ hookEventName: 'PreInvocation', conversationId: pKill, isSubagent: false, cwd: 'D:\\w\\p', lastUserInput: 'go' }, dummyExe, killDir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: pKill, isSubagent: false, toolCall: { name: 'invoke_subagent', args: { Role: 'W1' } } }, dummyExe, killDir);
    agy.forward({ hookEventName: 'PostToolUse', conversationId: pKill, isSubagent: false, toolCall: { name: 'invoke_subagent', args: { Role: 'W2' } } }, dummyExe, killDir);
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: pKill,
      isSubagent: false,
      toolCall: { name: 'manage_subagents', args: { Action: 'kill', ConversationIds: ['dup-c1', 'dup-c1'] } },
    }, dummyExe, killDir);
    const killState = JSON.parse(fs.readFileSync(agy.stateFile(pKill), 'utf8'));
    assert.equal(readLines(killDir).filter((x) => x.ev === 'SubagentStop').length, 1);
    assert.deepEqual(killState.pendingSubagents, ['W1']);
    assert.equal(killState.stoppedChildren.includes('dup-c1'), true);

    // Persisting pendingBg=false when queues are already empty
    const pEmptyBg = trackSid('parent-empty-bg-' + Date.now());
    fs.writeFileSync(agy.stateFile(pEmptyBg), JSON.stringify({ active: true, pendingBg: true, otherBg: false, activeChildren: {}, pendingSubagents: [] }), 'utf8');
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: pEmptyBg,
      isSubagent: false,
      toolCall: { name: 'manage_subagents', args: { Action: 'kill', ConversationIds: ['missing'] } },
    }, dummyExe, killDir);
    assert.equal(JSON.parse(fs.readFileSync(agy.stateFile(pEmptyBg), 'utf8')).pendingBg, false);

    // isAsyncWorkflowResponse scans message/output/text/summary without short-circuiting on first non-matching field
    const wfDir = path.join(tmpDir, 'agy-wf-scan');
    const sWf = trackSid('agy-wf-scan-' + Date.now());
    agy.forward({ hookEventName: 'PreInvocation', conversationId: sWf, isSubagent: false, cwd: 'D:\\w\\p', lastUserInput: 'go' }, dummyExe, wfDir);
    agy.forward({
      hookEventName: 'PostToolUse',
      conversationId: sWf,
      isSubagent: false,
      toolCall: { name: 'run_workflow', args: { Description: 'wf', WaitMsBeforeAsync: 5000 } },
      toolResponse: { message: 'accepted', output: 'started in background' },
    }, dummyExe, wfDir);
    assert.equal(JSON.parse(fs.readFileSync(agy.stateFile(sWf), 'utf8')).pendingBg, true);

    // detectRole falls back to messages directory when transcript header is unrecognized
    const fbBrain = path.join(tmpDir, 'fb-brain');
    const fbParent = '55555555-5555-4555-8555-555555555555';
    const fbChild = '66666666-6666-4666-8666-666666666666';
    const fbChildDir = path.join(fbBrain, fbChild);
    const fbTx = path.join(fbChildDir, '.system_generated', 'logs', 'transcript.jsonl');
    const fbMsg = path.join(fbChildDir, '.system_generated', 'messages', 'm1.json');
    fs.mkdirSync(path.dirname(fbTx), { recursive: true });
    fs.mkdirSync(path.dirname(fbMsg), { recursive: true });
    fs.writeFileSync(fbTx, JSON.stringify({ step_index: 0, type: 'METADATA_INIT' }) + '\n', 'utf8');
    fs.writeFileSync(fbMsg, JSON.stringify({
      sender: fbParent,
      renderDetails: { messageTitle: 'Message from Parent Agent' },
      sourceMetadata: { conversationId: fbParent, rootConversationId: fbParent },
    }), 'utf8');
    assert.deepEqual(agy.detectRole({ transcriptPath: fbTx, artifactDirectoryPath: fbChildDir }, fbChild, null), {
      role: 'subagent',
      parentSid: fbParent,
      rootSid: fbParent,
    });

    // Legacy string activeChildren remains readable
    const legStrSid = trackSid('legacy-str-child-' + Date.now());
    fs.writeFileSync(agy.stateFile(legStrSid), JSON.stringify({ active: true, activeChildren: { c1: 'LegacyType' }, pendingSubagents: [] }), 'utf8');
    const legDir = path.join(tmpDir, 'agy-leg-str');
    agy.forward({ hookEventName: 'Stop', conversationId: legStrSid, isSubagent: false, fullyIdle: true }, dummyExe, legDir);
    assert.deepEqual(readLines(legDir).map((x) => x.ev + ':' + (x.agent || '')), ['SubagentStop:LegacyType', 'Stop:']);

    // Oversized (>256KB) state file is ignored by readState
    const bigSid = trackSid('oversized-' + Date.now());
    fs.writeFileSync(agy.stateFile(bigSid), JSON.stringify({ active: true, lastInput: 'x'.repeat(270 * 1024) }), 'utf8');
    const bigDir = path.join(tmpDir, 'agy-big-state');
    agy.forward({ hookEventName: 'PreInvocation', conversationId: bigSid, isSubagent: false, cwd: 'D:\\w\\p', invocationNum: 1, lastUserInput: '' }, dummyExe, bigDir);
    assert.equal(readLines(bigDir).filter((x) => x.ev === 'UserPromptSubmit').length, 1);

    // cleanupOldStates scans at most 200 entries per invocation
    const capDir = path.join(tmpDir, 'agy-clean-cap');
    fs.mkdirSync(capDir, { recursive: true });
    const oldTime = new Date(Date.now() - 26 * 60 * 60 * 1000);
    for (let i = 0; i < 215; i++) {
      const f = path.join(capDir, `firefly-agy-item-${String(i).padStart(3, '0')}.json`);
      fs.writeFileSync(f, '{}', 'utf8');
      fs.utimesSync(f, oldTime, oldTime);
    }
    try {
      process.env.FIREFLY_AGY_STATE_DIR = capDir;
      assert.equal(agy.cleanupOldStates(Date.now()), true);
      const remaining = fs.readdirSync(capDir).filter((n) => n.startsWith('firefly-agy-item-'));
      assert.ok(remaining.length >= 15, 'expected >=15 untouched items beyond 200 cap, got ' + remaining.length);
    } finally {
      process.env.FIREFLY_AGY_STATE_DIR = savedEnv;
    }
  });

  check('install-antigravity.py: 默认窄 matcher、--with-mcp-pretool 备份与 --uninstall', () => {
    const fakeHome = path.join(tmpDir, 'agy-inst-home');
    const fakeExe = path.join(fakeHome, '.claude', 'firefly-pet', 'app', 'FireflyPet.exe');
    const fakeCfgHome = path.join(tmpDir, 'agy-inst-cfg');
    fs.mkdirSync(path.dirname(fakeExe), { recursive: true });
    fs.mkdirSync(fakeCfgHome, { recursive: true });
    fs.writeFileSync(fakeExe, '', 'utf8');
    const hooksPath = path.join(fakeCfgHome, 'hooks.json');
    fs.writeFileSync(hooksPath, JSON.stringify({ 'other-hook': { enabled: true } }, null, 2), 'utf8');

    const instScript = path.join(ROOT, 'integrations', 'install-antigravity.py');
    const env = { ...process.env, USERPROFILE: fakeHome, HOME: fakeHome, ANTIGRAVITY_CONFIG_HOME: fakeCfgHome };

    const r1 = spawnSync('python', [instScript], { env, encoding: 'utf8' });
    assert.equal(r1.status, 0, r1.stderr);
    const cfg1 = JSON.parse(fs.readFileSync(hooksPath, 'utf8'));
    assert.deepEqual(cfg1['other-hook'], { enabled: true });
    assert.equal(cfg1['firefly-pet'].SessionStart[0].command.endsWith(' --event SessionStart'), true);
    assert.equal(cfg1['firefly-pet'].PreInvocation[0].command.endsWith(' --event PreInvocation'), true);
    assert.equal(cfg1['firefly-pet'].PreToolUse.length, 1);
    assert.equal(cfg1['firefly-pet'].PreToolUse[0].matcher, 'ask_question|invoke_subagent');
    assert.ok(cfg1['firefly-pet'].PreToolUse[0].hooks[0].command.endsWith(' --event PreToolUse'));
    assert.equal(cfg1['firefly-pet'].PostToolUse[0].hooks[0].command.endsWith(' --event PostToolUse'), true);
    assert.equal(cfg1['firefly-pet'].Stop[0].command.endsWith(' --event Stop'), true);

    const r2 = spawnSync('python', [instScript, '--with-mcp-pretool'], { env, encoding: 'utf8' });
    assert.equal(r2.status, 0, r2.stderr);
    const cfg2 = JSON.parse(fs.readFileSync(hooksPath, 'utf8'));
    assert.equal(cfg2['firefly-pet'].PreToolUse[0].matcher, 'ask_question|invoke_subagent|call_mcp_tool');
    assert.ok(fs.readdirSync(fakeCfgHome).some((n) => n.startsWith('hooks.before-firefly-') && n.endsWith('.bak')));

    const r3 = spawnSync('python', [instScript, '--uninstall'], { env, encoding: 'utf8' });
    assert.equal(r3.status, 0, r3.stderr);
    const cfg3 = JSON.parse(fs.readFileSync(hooksPath, 'utf8'));
    assert.equal(cfg3['firefly-pet'], undefined);
    assert.deepEqual(cfg3['other-hook'], { enabled: true });

    // Non-object top-level hooks.json is rejected without writing .tmp or .bak
    const badCfgHome = path.join(tmpDir, 'agy-inst-bad');
    fs.mkdirSync(badCfgHome, { recursive: true });
    fs.writeFileSync(path.join(badCfgHome, 'hooks.json'), '[]', 'utf8');
    const rBad = spawnSync('python', [instScript], { env: { ...env, ANTIGRAVITY_CONFIG_HOME: badCfgHome }, encoding: 'utf8' });
    assert.notEqual(rBad.status, 0);
    assert.deepEqual(fs.readdirSync(badCfgHome), ['hooks.json']);
  });

  check('antigravity: one state and one queue resolution per PostToolUse', () => {
    const state = path.join(tmpDir, 'guard-state'), data = path.join(tmpDir, 'guard-events');
    const saved = process.env.FIREFLY_AGY_STATE_DIR, native = fs.realpathSync.native;
    const event = {
      hookEventName: 'PostToolUse', conversationId: 'guard-count', isSubagent: false,
      toolCall: { name: 'edit_file', args: { Path: 'fixture.js' } },
    };
    const resolved = [];
    try {
      process.env.FIREFLY_AGY_STATE_DIR = state;
      fs.mkdirSync(state);
      fs.realpathSync.native = (name, ...args) => {
        const actual = native(name, ...args);
        resolved.push(actual);
        return actual;
      };
      // A main-role hint on an ordinary tool never creates an owner.
      assert.ok(agy.forward(event, dummyExe, data));
      assert.equal(resolved.length, 2);
      assert.ok(!fs.existsSync(agy.stateFile('guard-count')));
      resolved.length = 0;
      assert.ok(agy.forward(event, dummyExe, data));
      assert.deepEqual(resolved, [native(state), native(data)]);
      resolved.length = 0;
      assert.ok(agy.cleanupOldStates());
      assert.deepEqual(resolved, [native(state)]);
    } finally {
      fs.realpathSync.native = native;
      process.env.FIREFLY_AGY_STATE_DIR = saved;
    }
    assert.equal(readLines(data).filter(e => e.ev === 'PostToolUse').length, 2);
  });

  check('antigravity: PostToolUse 平均不超过 1.0 ms', () => {
    const perfDir = path.join(tmpDir, 'agy-perf');
    // Pay for first directory/queue creation during warmup. All rounds use
    // fresh callback objects and real appends to the same small queue.
    const warmup = 20, rounds = 5, perRound = 50;
    const total = warmup + rounds * perRound;
    const results = new Array(total), times = new Float64Array(total + 1);
    for (let i = 0; i < total; i++) {
      times[i] = performance.now();
      results[i] = agy.forward({
        hookEventName: 'PostToolUse',
        conversationId: 'perf-sid',
        cwd: 'D:\\work\\claude-pet',
        toolCall: { name: 'edit_file', args: { Path: 'D:\\work\\claude-pet\\src\\FireflyPet.cs' } },
      }, dummyExe, perfDir);
    }
    times[total] = performance.now();
    // Median of fixed-size round means. A pause is charged in full to
    // its round. No slow calls are discarded and no rounds are rerun.
    const means = [];
    for (let i = warmup; i < total; i += perRound)
      means.push((times[i + perRound] - times[i]) / perRound);
    const avgMs = means.slice().sort((a, b) => a - b)[Math.floor(rounds / 2)];
    const overallMs = (times[total] - times[warmup]) / (total - warmup);
    // Report isolated stalls separately from a shift across the whole run.
    const samples = [];
    for (let i = warmup; i < total; i++) samples.push(times[i + 1] - times[i]);
    samples.sort((a, b) => a - b);
    assert.deepEqual(results, Array(total).fill(true));
    const rows = readLines(perfDir);
    assert.equal(rows.length, total * 2);
    assert.equal(rows.filter(e => e.ev === 'PostToolUse' && e.sid === 'perf-sid').length, total);
    assert.ok(rows.every((e, i) => e.ev === (i % 2 ? 'PostToolUse' : 'PreToolUse') &&
      e.detail === 'FireflyPet.cs' && e.ts > 0 && (i % 2 === 0 || e.ts === rows[i - 1].ts)));
    console.log('  info PostToolUse warmup=' + warmup + ' rounds=' + rounds + 'x' + perRound +
      ' means(ms)=[' + means.map(ms => ms.toFixed(3)).join(', ') + '] overall=' + overallMs.toFixed(3) +
      'ms median=' + avgMs.toFixed(3) + 'ms p95=' + samples[Math.ceil(samples.length * 0.95) - 1].toFixed(3) +
      'ms max=' + samples[samples.length - 1].toFixed(3) + 'ms');
    console.log('  info antigravity PostToolUse avg ' + avgMs.toFixed(2) + 'ms');
    assert.ok(avgMs <= 1.0, 'avgMs=' + avgMs.toFixed(3));
  });

  check('pet-event: direct append normalizes before locking and stamps once across an open retry', () => {
    const data = path.join(tmpDir, 'direct-retry'), queue = path.join(data, 'events.jsonl');
    const lock = queue + '.lock', phases = [];
    fs.mkdirSync(data);
    fs.writeFileSync(queue, '');
    const rec = Object.freeze({
      get hook_event_name() { phases.push(['normalize', fs.existsSync(lock)]); return 'PostToolUse'; },
      session_id: 'direct-retry', tool_name: 'Edit', tool_input: { file_path: 'a.js' },
    });
    const opts = { data, get ts() { phases.push(['timestamp', fs.existsSync(lock)]); return 123; } };
    assert.ok(beforeOpen(queue, () => assert.ok(fs.existsSync(lock)),
      () => petEvent.appendEvents([rec], opts), 'EBUSY'));
    assert.deepEqual(phases, [['normalize', false], ['timestamp', true]]);
    assert.deepEqual(readLines(data), [{ ts: 123, ev: 'PostToolUse', sid: 'direct-retry', tool: 'Edit', detail: 'a.js' }]);
    assert.ok(!fs.existsSync(lock));
  });

  check('P2-08: ordinary PostToolUse makes only the original state probes and never stages', () => {
    const f = stopFixture('fast-path');
    const lstat = fs.lstatSync, open = fs.openSync, read = fs.readSync;
    for (const mode of ['absent', 'active', 'expired', 'matching']) {
      const present = mode !== 'absent';
      const record = JSON.stringify({ active: true, ownerGen: 'a'.repeat(24),
        stopClaim: { claimId: 'b'.repeat(24), claimUntil: 1 },
        pretoolIds: { call: mode === 'expired' ? 1 : Date.now() } });
      if (present) fs.writeFileSync(f.file, record);
      const names = [], opens = [];
      let reads = 0, stateFd;
      try {
        fs.lstatSync = (name, ...args) => {
          if (path.basename(name).startsWith('firefly-agy-')) names.push(path.basename(name));
          return lstat(name, ...args);
        };
        fs.openSync = (name, ...args) => {
          const fd = open(name, ...args);
          if (path.basename(name).startsWith('firefly-agy-')) {
            opens.push(path.basename(name));
            stateFd = fd;
          }
          return fd;
        };
        fs.readSync = (fd, ...args) => {
          if (fd === stateFd) reads++;
          return read(fd, ...args);
        };
        assert.ok(f.send('PostToolUse', { toolCall: { name: 'edit_file', id: mode === 'active' ? 'other' : 'call' } }));
      } finally { fs.lstatSync = lstat; fs.openSync = open; fs.readSync = read; }
      assert.deepEqual(names, Array(present ? 2 : 1).fill(path.basename(f.file)));
      assert.deepEqual(opens, present ? [path.basename(f.file)] : []);
      assert.equal(reads, Number(present));
      if (present) assert.equal(fs.readFileSync(f.file, 'utf8'), record);
      else assert.ok(!fs.existsSync(f.file));
    }
    assert.equal(f.rows().filter(x => x.ev === 'PreToolUse').length, 3);
    assert.equal(f.rows().filter(x => x.ev === 'PostToolUse').length, 4);
  });

  check('antigravity: small PostToolUse walks common ancestors once per hook and verifies the opened queue', () => {
    const parent = path.resolve(tmpDir, 'tool-walk'), data = path.join(parent, 'data');
    const state = path.join(parent, 'state'), root = path.parse(parent).root;
    const saved = process.env.FIREFLY_AGY_STATE_DIR, lstat = fs.lstatSync;
    const event = { hookEventName: 'PostToolUse', conversationId: 'walk',
      toolCall: { name: 'edit_file', args: { Path: 'folder/file.js' } } };
    fs.mkdirSync(state, { recursive: true });
    fs.mkdirSync(data);
    fs.writeFileSync(path.join(data, 'events.jsonl'), '');
    try {
      process.env.FIREFLY_AGY_STATE_DIR = state;
      const stateFile = path.basename(agy.stateFile(event.conversationId));
      // The lock and the queue each need an open, a handle check and a
      // close. Both rows share a single write. Keep spies out of the timer.
      const expected = { openSync: 2, fstatSync: 2, closeSync: 2, writeSync: 1, unlinkSync: 1,
        readSync: 0, statSync: 0, existsSync: 0, readdirSync: 0, opendirSync: 0, mkdirSync: 0, renameSync: 0,
        readFileSync: 0, writeFileSync: 0, appendFileSync: 0 };
      for (let i = 0; i < 2; ++i) {
        const calls = [], counts = {}, original = { lstatSync: lstat };
        try {
          fs.lstatSync = (name, ...args) => {
            calls.push(name);
            return lstat(name, ...args);
          };
          for (const key of Object.keys(expected)) {
            original[key] = fs[key];
            counts[key] = 0;
            fs[key] = (...args) => { counts[key]++; return original[key](...args); };
          }
          assert.ok(agy.forward(event, dummyExe, data));
        } finally { Object.assign(fs, original); }
        assert.deepEqual(counts, expected);
        const leaves = calls.map(name => path.basename(name));
        assert.equal(calls.filter(name => name === root).length, 1);
        assert.equal(calls.filter(name => name === parent).length, 1);
        assert.equal(leaves.filter(name => name === stateFile).length, 1, 'fresh state lookup');
        assert.ok(!leaves.includes(stateFile + '.tmp.publish'), 'regular tools never reserve a state stage');
        assert.equal(leaves.filter(name => name === 'events.jsonl').length, 2, 'before and after open');
        assert.equal(leaves.filter(name => name === 'events.jsonl.lock').length, 2, 'acquire and release');
        assert.ok(!leaves.includes('events.jsonl.hold') && !leaves.includes('events.jsonl.compacting'));
      }
      assert.deepEqual(readLines(data).map(e => [e.ev, e.detail]), [
        ['PreToolUse', 'file.js'], ['PostToolUse', 'file.js'],
        ['PreToolUse', 'file.js'], ['PostToolUse', 'file.js'],
      ]);
      // An active owner with an unrelated live pre-tool id is also read-only.
      const record = JSON.stringify({ active: true, role: 'main', pretoolIds: { unrelated: Date.now() } });
      fs.writeFileSync(agy.stateFile(event.conversationId), record);
      const leaves = [];
      fs.lstatSync = (name, ...args) => {
        leaves.push(path.basename(name));
        return lstat(name, ...args);
      };
      assert.ok(agy.forward(event, dummyExe, data));
      fs.lstatSync = lstat;
      assert.deepEqual(leaves.filter(name => name.startsWith('firefly-agy-')), [stateFile, stateFile],
        'only the observed entry and the opened file identity, without a state lock or stage');
      assert.equal(fs.readFileSync(agy.stateFile(event.conversationId), 'utf8'), record);
    } finally {
      fs.lstatSync = lstat;
      process.env.FIREFLY_AGY_STATE_DIR = saved;
    }
  });

  check('antigravity: refuse a replaced queue directory or file during PostToolUse', () => {
    const parent = path.join(tmpDir, 'tool-replace'), data = path.join(parent, 'data');
    const state = path.join(parent, 'state'), saved = process.env.FIREFLY_AGY_STATE_DIR;
    const event = { hookEventName: 'PostToolUse', conversationId: 'swap', toolCall: { name: 'edit_file' } };
    fs.mkdirSync(state, { recursive: true });
    fs.mkdirSync(data);
    const original = data + '-original', name = 'events.jsonl';
    const file = path.join(fs.realpathSync.native(data), name);
    fs.writeFileSync(file, '');
    const lstat = fs.lstatSync, open = fs.openSync;
    try {
      process.env.FIREFLY_AGY_STATE_DIR = state;
      const stateFile = path.basename(agy.stateFile(event.conversationId));
      let moved = false;
      fs.lstatSync = (entry, ...args) => {
        if (!moved && path.basename(entry) === stateFile) {
          fs.renameSync(data, original);
          fs.mkdirSync(data);
          moved = true;
        }
        return lstat(entry, ...args);
      };
      assert.equal(agy.forward(event, dummyExe, data), false);
      fs.lstatSync = lstat;
      assert.ok(moved);
      assert.deepEqual(fs.readdirSync(data), []);
      assert.equal(fs.readFileSync(path.join(original, name), 'utf8'), '');

      fs.writeFileSync(file, 'prior\n');
      let swapped = false;
      fs.openSync = (entry, ...args) => {
        if (!swapped && entry === file) {
          swapped = true;
          fs.renameSync(file, file + '.original');
          fs.writeFileSync(file, 'replacement\n');
        }
        return open(entry, ...args);
      };
      assert.equal(agy.forward(event, dummyExe, data), false);
      fs.openSync = open;
      assert.ok(swapped);
      assert.equal(fs.readFileSync(file, 'utf8'), 'replacement\n');
      assert.equal(fs.readFileSync(file + '.original', 'utf8'), 'prior\n');
      assert.ok(!fs.existsSync(file + '.lock'));
    } finally {
      fs.lstatSync = lstat;
      fs.openSync = open;
      process.env.FIREFLY_AGY_STATE_DIR = saved;
    }
  });

  // 3) Codex hook
  const codexDir = path.join(tmpDir, 'codex');

  check('codex: 全工具 tool_input 透传、app=codex、纯 cwd', () => {
    codex.forward({
      hook_event_name: 'PostToolUse',
      session_id: 'cx-1',
      cwd: 'D:\\repo\\my-proj',
      tool_name: 'Edit',
      tool_input: { file_path: 'D:\\repo\\my-proj\\index.ts' },
    }, dummyExe, codexDir);

    codex.forward({
      hook_event_name: 'PostToolUse',
      session_id: 'cx-1',
      cwd: 'D:\\repo\\my-proj',
      tool_name: 'Read',
      tool_input: { file_path: 'D:\\repo\\my-proj\\README.md' },
    }, dummyExe, codexDir);

    codex.forward({
      hook_event_name: 'PostToolUse',
      session_id: 'cx-1',
      cwd: 'D:\\repo\\my-proj',
      tool_name: 'Grep',
      tool_input: { pattern: 'FocusApp' },
    }, dummyExe, codexDir);

    codex.forward({
      hook_event_name: 'PostToolUse',
      session_id: 'cx-1',
      cwd: 'D:\\repo\\my-proj',
      tool_name: 'Bash',
      tool_input: { command: 'npm test' },
      tool_response: { exit_code: 1 },
    }, dummyExe, codexDir);

    const lines = readLines(codexDir);
    assert.equal(lines.length, 4);
    assert.equal(lines[0].app, 'codex');
    assert.equal(lines[0].cwd, 'my-proj');
    assert.equal(lines[0].detail, 'index.ts');
    assert.equal(lines[1].detail, 'README.md');
    assert.equal(lines[2].detail, 'FocusApp');
    assert.equal(lines[3].kind, 'test');
    assert.equal(lines[3].fail, 1);
  });

  check('codex: 透传 error、message、notification_type、transcript_path', () => {
    const before = readLines(codexDir).length;
    codex.forward({
      hook_event_name: 'Notification',
      session_id: 'cx-1',
      cwd: 'D:\\repo\\my-proj',
      notification_type: 'permission_prompt',
      message: 'Need approval to run command',
    }, dummyExe, codexDir);

    codex.forward({
      hook_event_name: 'PostToolUseFailure',
      session_id: 'cx-1',
      cwd: 'D:\\repo\\my-proj',
      tool_name: 'Write',
      tool_input: { file_path: 'a.txt' },
      error: { code: 13, msg: 'permission denied' },
    }, dummyExe, codexDir);

    codex.forward({
      hook_event_name: 'Stop',
      session_id: 'cx-1',
      cwd: '\\\\?\\UNC\\srv\\share\\my-proj',
      transcript_path: '\\\\?\\C:\\Users\\demo\\cx-1.jsonl',
    }, dummyExe, codexDir);

    codex.forward({
      hook_event_name: 'SessionStart',
      session_id: 'cx-2',
      cwd: '//?/D:/repo/app/',
      transcript_path: '//?/UNC/srv/share/cx-2.jsonl',
    }, dummyExe, codexDir);

    const lines = readLines(codexDir);
    assert.equal(lines.length, before + 4);
    assert.equal(lines[before].ntype, 'permission_prompt');
    assert.equal(lines[before].msg, 'Need approval to run command');
    assert.equal(lines[before + 1].ev, 'PostToolUseFailure');
    assert.equal(lines[before + 1].detail, 'a.txt');
    assert.ok(lines[before + 1].error.startsWith('{"code":13'));
    assert.equal(lines[before + 2].ev, 'Stop');
    assert.equal(lines[before + 2].cwd, 'my-proj');
    assert.equal(lines[before + 2].tp, 'C:\\Users\\demo\\cx-1.jsonl');
    assert.equal(lines[before + 3].ev, 'SessionStart');
    assert.equal(lines[before + 3].cwd, 'app');
    assert.equal(lines[before + 3].tp, '\\\\srv\\share\\cx-2.jsonl');
  });

  check('install-codex.py: --uninstall 移除所有 Codex 钩子并保留用户钩子', () => {
    const fakeCodexHome = path.join(tmpDir, 'codex-home');
    fs.mkdirSync(fakeCodexHome, { recursive: true });
    const hooksPath = path.join(fakeCodexHome, 'hooks.json');
    const bridgePosix = path.join(ROOT, 'integrations', 'codex-hook.cjs').replace(/\\/g, '/');
    fs.writeFileSync(hooksPath, JSON.stringify({
      hooks: {
        SessionStart: [
          { hooks: [{ type: 'command', command: 'echo user-hook' }] },
          { hooks: [{ type: 'command', command: `node "${bridgePosix}"`, timeout: 5, async: true }] },
        ],
        StopFailure: [
          { hooks: [{ type: 'command', command: `node "${bridgePosix}"`, timeout: 5, async: true }] },
        ],
      },
    }, null, 2), 'utf8');

    const res = spawnSync('python', [path.join(ROOT, 'integrations', 'install-codex.py'), '--uninstall'], {
      env: { ...process.env, CODEX_HOME: fakeCodexHome },
      encoding: 'utf8',
    });
    assert.equal(res.status, 0, res.stderr);
    const updated = JSON.parse(fs.readFileSync(hooksPath, 'utf8'));
    assert.equal(updated.hooks.SessionStart.length, 1);
    assert.equal(updated.hooks.SessionStart[0].hooks[0].command, 'echo user-hook');
    assert.equal(updated.hooks.StopFailure, undefined);
  });

  if (winTemp) check('Python installers create, read, back up and replace hooks under mixed-case / 8.3 homes', () => {
    const home = path.join(winTemp, 'profile');
    const exe = path.join(home, '.claude', 'firefly-pet', 'app', 'FireflyPet.exe');
    fs.mkdirSync(path.dirname(exe), { recursive: true });
    fs.writeFileSync(exe, 'fixture');
    for (const [name, variable] of [['codex', 'CODEX_HOME'], ['antigravity', 'ANTIGRAVITY_CONFIG_HOME']]) {
      const dir = path.join(winTemp, name, 'config'), real = path.join(fs.realpathSync.native(winTemp), name, 'config');
      const env = { ...process.env, HOME: home, USERPROFILE: home, [variable]: dir };
      const run = (...args) => {
        const result = spawnSync('python', ['-B', path.join(ROOT, 'integrations', 'install-' + name + '.py'), ...args],
          { env, encoding: 'utf8' });
        assert.equal(result.status, 0, result.stderr || String(result.error));
      };
      run();
      const config = path.join(real, 'hooks.json'), original = fs.readFileSync(config);
      assert.ok(original.includes(name + '-hook.cjs'));
      assert.deepEqual(fs.readdirSync(real), ['hooks.json']);
      run('--uninstall');
      const rest = fs.readdirSync(real).filter(file => file !== 'hooks.json');
      assert.equal(rest.length, 1, 'no temporary stages left behind');
      assert.match(rest[0], /^hooks\.before-firefly-.*\.bak$/);
      assert.deepEqual(fs.readFileSync(path.join(real, rest[0])), original);
      assert.deepEqual(JSON.parse(fs.readFileSync(config, 'utf8')), name === 'codex' ? { hooks: {} } : {});
    }
  });

  check('Python installers refuse redirected config parents and linked hooks.json', () => {
    for (const [name, variable] of [['codex', 'CODEX_HOME'], ['antigravity', 'ANTIGRAVITY_CONFIG_HOME']]) {
      const base = path.join(tmpDir, 'guard-' + name), real = path.join(base, 'real'), nested = path.join(base, 'nested');
      const dir = path.join(real, 'config'), config = path.join(dir, 'hooks.json'), backup = path.join(base, 'backup');
      fs.mkdirSync(dir, { recursive: true });
      fs.mkdirSync(nested);
      const original = JSON.stringify(name === 'codex' ?
        { hooks: { Stop: [{ hooks: [{ command: 'node codex-hook.cjs' }] }] } } : { 'firefly-pet': { enabled: true } });
      fs.writeFileSync(config, original);
      const reject = dest => {
        const proc = spawnSync('python', [path.join(ROOT, 'integrations', 'install-' + name + '.py'), '--uninstall'],
          { env: { ...process.env, [variable]: dest }, encoding: 'utf8' });
        assert.notEqual(proc.status, 0);
        assert.match(proc.stderr, /Unsafe hooks|Redirected hooks/);
        assert.deepEqual(fs.readdirSync(dir), ['hooks.json']);
        assert.equal(fs.readFileSync(config, 'utf8'), original);
      };
      for (const alias of [path.join(base, 'sibling'), path.join(nested, 'cross')]) {
        fs.symlinkSync(real, alias, process.platform === 'win32' ? 'junction' : 'dir');
        try { reject(path.join(alias, 'config')); }
        finally { removeDirectoryLink(alias); }
      }
      fs.linkSync(config, backup);
      reject(dir);
      assert.equal(fs.lstatSync(config).nlink, 2);
      assert.equal(fs.readFileSync(backup, 'utf8'), original);
      fs.unlinkSync(config);
      try { fs.symlinkSync(backup, config, 'file'); }
      catch (err) {
        if (!['EPERM', 'EACCES'].includes(err.code)) throw err;
        console.log('SKIP file symlink fixture (requires developer mode or privilege)');
        continue;
      }
      reject(dir);
      assert.ok(fs.lstatSync(config).isSymbolicLink());
      assert.equal(fs.readFileSync(backup, 'utf8'), original);
    }
  });

  // 4) FireflyPet.exe --hook 对 app 字段的兼容（存在 exe 时验证）
  const builtExe = path.join(ROOT, 'plugins', 'firefly-pet', 'bin', 'FireflyPet.exe');
  if (fs.existsSync(builtExe)) {
    check('FireflyPet.exe --hook: 写入可选 app 字段并保持缺省精简', () => {
      const hookDir = path.join(tmpDir, 'exe-hook');
      fs.mkdirSync(hookDir, { recursive: true });
      fs.writeFileSync(path.join(hookDir, 'config.json'), '{"AutoStart":false}', 'utf8');

      const r1 = spawnSync(builtExe, ['--hook', '--data', hookDir], {
        input: JSON.stringify({ hook_event_name: 'PreToolUse', session_id: 'privacy', turn_id: 'private-turn-1', cwd: 'D:\\p\\demo', app: 'antigravity', tool_name: 'Read', tool_input: { file_path: 'a.cs' } }),
      });
      assert.equal(r1.status, 0);
      const r2 = spawnSync(builtExe, ['--hook', '--data', hookDir], {
        input: JSON.stringify({ hook_event_name: 'PreToolUse', session_id: 'h2', cwd: 'D:\\p\\demo', tool_name: 'Read', tool_input: { file_path: 'b.cs' } }),
      });
      assert.equal(r2.status, 0);
      const lines = readLines(hookDir);
      assert.equal(lines.length, 2);
      assert.equal(lines[0].app, 'antigravity');
      assert.equal(lines[0].turnV1, petEvent.buildEvent({ session_id: 'privacy', turn_id: 'private-turn-1' }).turnV1);
      assert.match(lines[0].turnV1, /^fp1:[0-9A-F]{128}$/);
      assert.ok(!fs.readFileSync(path.join(hookDir, 'events.jsonl'), 'utf8').includes('private-turn-1'));
      assert.ok(!('turn' in lines[0]) && !('turn' in lines[1]) && !('turnV1' in lines[1]));
      assert.equal(lines[1].app, undefined);
    });
  }
} finally {
  for (const id of createdSids) {
    try { fs.unlinkSync(agy.stateFile(id)); } catch {}
  }
  if (origStateDirEnv === undefined) delete process.env.FIREFLY_AGY_STATE_DIR;
  else process.env.FIREFLY_AGY_STATE_DIR = origStateDirEnv;
  fs.rmSync(tmpDir, { recursive: true, force: true });
}

if (fails > 0) {
  console.error(fails + ' 项失败');
  process.exit(1);
}
console.log('全部通过');
