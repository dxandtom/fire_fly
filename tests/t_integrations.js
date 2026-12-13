// 多端集成测试：pet-event.cjs、antigravity-hook.cjs、codex-hook.cjs（全部使用临时目录）
// 用法：node tests/t_integrations.js
const assert = require('node:assert/strict');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');
const { performance } = require('node:perf_hooks');

const ROOT = path.resolve(__dirname, '..');
const petEvent = require(path.join(ROOT, 'integrations', 'pet-event.cjs'));
const agy = require(path.join(ROOT, 'integrations', 'antigravity-hook.cjs'));
const codex = require(path.join(ROOT, 'integrations', 'codex-hook.cjs'));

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
  check('三端事件桥轮次、重试及并发队列（独立合成数据）', () => {
    const result = spawnSync(process.execPath, [path.join(__dirname, 't_event_bridge.js')], {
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
      assert.equal(post.ts, pre.ts + 1, 'PostToolUse ts should be PreToolUse ts + 1');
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
    assert.ok(lines[beforeStop + 1].ts > lines[beforeStop].ts);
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
    assert.equal(saved.lastInput, '修主会话误报');

    // Wakeup with invocationNum=0 and same lastUserInput -> no duplicate UserPromptSubmit
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\claude-pet', invocationNum: 0, lastUserInput: '修主会话误报' }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'UserPromptSubmit').length, 1);

    // Another wait cycle + wakeup with empty lastUserInput & invocationNum=1 -> still no duplicate
    agy.forward({ hookEventName: 'Stop', conversationId: s, cwd: 'D:\\work\\claude-pet', fullyIdle: false }, dummyExe, dir);
    agy.forward({ hookEventName: 'PreInvocation', conversationId: s, cwd: 'D:\\work\\claude-pet', invocationNum: 1, lastUserInput: '' }, dummyExe, dir);
    assert.equal(readLines(dir).filter((x) => x.ev === 'UserPromptSubmit').length, 1);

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
    assert.equal(done.lastInput, '');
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
    assert.equal(saved.lastInput, '顺便看任务B');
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

  check('antigravity: PostToolUse 性能 < 50ms（实际单次 <5ms）', () => {
    const perfDir = path.join(tmpDir, 'agy-perf');
    const t0 = performance.now();
    const N = 30;
    for (let i = 0; i < N; i++) {
      agy.forward({
        hookEventName: 'PostToolUse',
        conversationId: 'perf-sid',
        cwd: 'D:\\work\\claude-pet',
        toolCall: { name: 'edit_file', args: { Path: 'D:\\work\\claude-pet\\src\\FireflyPet.cs' } },
      }, dummyExe, perfDir);
    }
    const avgMs = (performance.now() - t0) / N;
    assert.ok(avgMs < 50, 'avgMs=' + avgMs.toFixed(2));
    console.log('  info antigravity PostToolUse avg ' + avgMs.toFixed(2) + 'ms');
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

  // 4) FireflyPet.exe --hook 对 app 字段的兼容（存在 exe 时验证）
  const builtExe = path.join(ROOT, 'plugins', 'firefly-pet', 'bin', 'FireflyPet.exe');
  if (fs.existsSync(builtExe)) {
    check('FireflyPet.exe --hook: 写入可选 app 字段并保持缺省精简', () => {
      const hookDir = path.join(tmpDir, 'exe-hook');
      fs.mkdirSync(hookDir, { recursive: true });
      fs.writeFileSync(path.join(hookDir, 'config.json'), '{"AutoStart":false}', 'utf8');

      const r1 = spawnSync(builtExe, ['--hook', '--data', hookDir], {
        input: JSON.stringify({ hook_event_name: 'PreToolUse', session_id: 'h1', turn_id: 'turn-h1', cwd: 'D:\\p\\demo', app: 'antigravity', tool_name: 'Read', tool_input: { file_path: 'a.cs' } }),
      });
      assert.equal(r1.status, 0);
      const r2 = spawnSync(builtExe, ['--hook', '--data', hookDir], {
        input: JSON.stringify({ hook_event_name: 'PreToolUse', session_id: 'h2', cwd: 'D:\\p\\demo', tool_name: 'Read', tool_input: { file_path: 'b.cs' } }),
      });
      assert.equal(r2.status, 0);
      const lines = readLines(hookDir);
      assert.equal(lines.length, 2);
      assert.equal(lines[0].app, 'antigravity');
      assert.equal(lines[0].turn, 'turn-h1');
      assert.ok(!('turn' in lines[1]));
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
