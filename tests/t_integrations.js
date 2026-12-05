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
const dummyExe = path.join(tmpDir, 'nonexistent-FireflyPet.exe');

try {
  // 1) pet-event: commandKind & toolDetail & trimEvents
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
  const sid = 'agy-test-' + Date.now();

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
    agy.forward({ hookEventName: 'Stop', conversationId: sid, cwd: 'D:\\work\\claude-pet' }, dummyExe, agyDir);
    lines = readLines(agyDir);
    assert.equal(lines.length, beforeStop + 2);
    assert.equal(lines[beforeStop].ev, 'SubagentStop');
    assert.equal(lines[beforeStop].agent, 'Code Reviewer');
    assert.equal(lines[beforeStop + 1].ev, 'Stop');
    assert.ok(lines[beforeStop + 1].ts > lines[beforeStop].ts);
  });

  check('antigravity: Stop 取消与错误分支', () => {
    const before = readLines(agyDir).length;
    agy.forward({ hookEventName: 'Stop', conversationId: sid, terminationReason: 'USER_CANCELED' }, dummyExe, agyDir);
    assert.equal(readLines(agyDir).length, before);

    agy.forward({ hookEventName: 'Stop', conversationId: sid, terminationReason: 'ERROR', error: 'API timeout' }, dummyExe, agyDir);
    const lines = readLines(agyDir);
    assert.equal(lines.length, before + 1);
    assert.equal(lines[before].ev, 'StopFailure');
    assert.equal(lines[before].error, 'API timeout');
  });

  check('antigravity: 清理 os.tmpdir() 中超过 24 小时的旧状态文件', () => {
    const stale = path.join(os.tmpdir(), 'firefly-agy-stale-test-' + Date.now() + '.json');
    fs.writeFileSync(stale, '{"active":true}', 'utf8');
    const oldTime = new Date(Date.now() - 26 * 60 * 60 * 1000);
    fs.utimesSync(stale, oldTime, oldTime);
    agy.cleanupOldStates();
    assert.equal(fs.existsSync(stale), false, 'stale state file should be deleted');
  });

  check('antigravity: stdout 协议（Stop -> allow，其余 -> {}）', () => {
    assert.deepEqual(agy.responseFor('Stop'), { decision: 'allow' });
    assert.deepEqual(agy.responseFor('SessionStart'), {});
    assert.deepEqual(agy.responseFor('PreInvocation'), {});
    assert.deepEqual(agy.responseFor('PostToolUse'), {});

    const resStop = spawnSync(process.execPath, [path.join(ROOT, 'integrations', 'antigravity-hook.cjs')], {
      input: JSON.stringify({ hookEventName: 'Stop', terminationReason: 'USER_CANCELED', conversationId: 'cli-proto-test' }),
      encoding: 'utf8',
    });
    assert.equal(resStop.status, 0);
    assert.deepEqual(JSON.parse(resStop.stdout.trim()), { decision: 'allow' });

    const resOther = spawnSync(process.execPath, [path.join(ROOT, 'integrations', 'antigravity-hook.cjs')], {
      input: JSON.stringify({ hookEventName: 'NoOpEvent' }),
      encoding: 'utf8',
    });
    assert.equal(resOther.status, 0);
    assert.deepEqual(JSON.parse(resOther.stdout.trim()), {});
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
      cwd: 'D:\\repo\\my-proj',
      transcript_path: 'C:\\Users\\demo\\cx-1.jsonl',
    }, dummyExe, codexDir);

    const lines = readLines(codexDir);
    assert.equal(lines.length, before + 3);
    assert.equal(lines[before].ntype, 'permission_prompt');
    assert.equal(lines[before].msg, 'Need approval to run command');
    assert.equal(lines[before + 1].ev, 'PostToolUseFailure');
    assert.equal(lines[before + 1].detail, 'a.txt');
    assert.ok(lines[before + 1].error.startsWith('{"code":13'));
    assert.equal(lines[before + 2].ev, 'Stop');
    assert.equal(lines[before + 2].tp, 'C:\\Users\\demo\\cx-1.jsonl');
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
        input: JSON.stringify({ hook_event_name: 'PreToolUse', session_id: 'h1', cwd: 'D:\\p\\demo', app: 'antigravity', tool_name: 'Read', tool_input: { file_path: 'a.cs' } }),
      });
      assert.equal(r1.status, 0);
      const r2 = spawnSync(builtExe, ['--hook', '--data', hookDir], {
        input: JSON.stringify({ hook_event_name: 'PreToolUse', session_id: 'h2', cwd: 'D:\\p\\demo', tool_name: 'Read', tool_input: { file_path: 'b.cs' } }),
      });
      assert.equal(r2.status, 0);
      const lines = readLines(hookDir);
      assert.equal(lines.length, 2);
      assert.equal(lines[0].app, 'antigravity');
      assert.equal(lines[1].app, undefined);
    });
  }
} finally {
  fs.rmSync(tmpDir, { recursive: true, force: true });
}

if (fails > 0) {
  console.error(fails + ' 项失败');
  process.exit(1);
}
console.log('全部通过');
