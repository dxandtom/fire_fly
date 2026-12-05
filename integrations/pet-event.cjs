// Shared fast event writer for FireflyPet integrations (Antigravity / Codex).
// Writes compact JSONL records directly into <dataDir>/events.jsonl (<5ms)
// matching the exact protocol in src/Hook/HookRunner.cs (Hook.Handle).
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawn } = require('node:child_process');

const MAX_EVENTS_BYTES = 1024 * 1024;
const KEEP_EVENTS_BYTES = 128 * 1024;
const WAKE_COOLDOWN_MS = 60 * 1000;

const TEST_RE = /\b(pytest|jest|vitest|mocha|phpunit|rspec|ctest|tox)\b|\b(go|cargo|dotnet|mvn|gradlew?|swift|deno|bun|mix|flutter)\s+test\b|\b(npm|pnpm|yarn)\s+(run\s+)?test|\bpython\S*\s+-m\s+(pytest|unittest)\b|\bmake\s+(test|check)\b|\bt_\w+\.ps1\b|\btests?[\\/][\w.\\/-]+\.(ps1|sh|py|js|ts)\b/i;
const BUILD_RE = /\b(npm|pnpm|yarn)\s+(run\s+)?build\b|\b(cargo|go|dotnet|swift|zig)\s+build\b|\bmsbuild\b|\bmvn\s+(package|compile|install|verify)\b|\bgradlew?\s+(build|assemble)\b|\bcmake\s+--build\b|(^|[;&|(]\s*)make(\s|$)|\btsc\b|\bnode\s+build\.js\b|\bvite\s+build\b|\bnext\s+build\b|\bwebpack\b|\bcsc(\.exe)?\b/i;

let sleepArr = null;
try {
  sleepArr = new Int32Array(new SharedArrayBuffer(4));
} catch {}

function sleepMs(ms) {
  if (sleepArr) {
    try { Atomics.wait(sleepArr, 0, 0, ms); return; } catch {}
  }
  const end = Date.now() + ms;
  while (Date.now() < end) {}
}

function defaultDataDir() {
  return path.join(os.homedir(), '.claude', 'firefly-pet');
}

function defaultExe() {
  return path.join(defaultDataDir(), 'app', 'FireflyPet.exe');
}

function strVal(obj, key) {
  if (!obj || typeof obj !== 'object') return '';
  const v = obj[key];
  return v == null ? '' : String(v);
}

function shortStr(v, n) {
  const s = String(v == null ? '' : v).replace(/\s+/g, ' ').trim();
  return s.length > n ? s.slice(0, n - 1) + '…' : s;
}

function baseName(p) {
  if (!p) return '';
  const trimmed = String(p).replace(/[\\/]+$/, '');
  const idx = Math.max(trimmed.lastIndexOf('/'), trimmed.lastIndexOf('\\'));
  return idx >= 0 ? trimmed.slice(idx + 1) : trimmed;
}

function toolDetail(tool, input) {
  if (!input || typeof input !== 'object') return '';
  const s = (k) => strVal(input, k);
  switch (tool) {
    case 'Bash':
    case 'PowerShell':
      return shortStr(s('description') || s('command'), 40);
    case 'Read':
    case 'Write':
    case 'Edit':
    case 'MultiEdit':
    case 'NotebookEdit':
      return baseName(s('file_path') || s('notebook_path'));
    case 'Grep':
    case 'Glob':
      return shortStr(s('pattern'), 30);
    case 'WebFetch':
      try { return new URL(s('url')).hostname || ''; } catch { return ''; }
    case 'WebSearch':
      return shortStr(s('query'), 30);
    case 'Task':
    case 'Agent':
      return shortStr(s('description') || s('subagent_type'), 30);
    default:
      return shortStr(s('description') || s('file_path'), 30);
  }
}

function commandKind(cmd) {
  if (!cmd) return '';
  const s = String(cmd);
  if (TEST_RE.test(s)) return 'test';
  if (BUILD_RE.test(s)) return 'build';
  return '';
}

function buildEvent(record, tsMs) {
  const d = (record && typeof record === 'object') ? record : {};
  const ev = strVal(d, 'hook_event_name') || 'Unknown';
  const rec = {
    ts: Number.isFinite(tsMs) ? Math.floor(tsMs) : Date.now(),
    ev,
    sid: strVal(d, 'session_id').slice(0, 36),
  };
  const cwd = strVal(d, 'cwd');
  if (cwd) rec.cwd = baseName(cwd);
  const app = strVal(d, 'app');
  if (app) rec.app = app;
  const tool = strVal(d, 'tool_name');
  if (tool) {
    rec.tool = tool;
    const input = (d.tool_input && typeof d.tool_input === 'object') ? d.tool_input : null;
    const det = toolDetail(tool, input);
    if (det) rec.detail = det;
    if (tool === 'Bash' || tool === 'PowerShell') {
      const kind = commandKind(strVal(input, 'command'));
      if (kind) rec.kind = kind;
      const resp = (d.tool_response && typeof d.tool_response === 'object') ? d.tool_response : null;
      if (resp) {
        for (const k of ['exitCode', 'exit_code', 'returnCode']) {
          if (resp[k] != null && resp[k] !== '') {
            const code = Number(resp[k]);
            if (Number.isFinite(code) && code !== 0) {
              rec.fail = 1;
              break;
            }
          }
        }
      }
    }
  }
  const ntype = strVal(d, 'notification_type');
  if (ntype) rec.ntype = ntype;
  const msg = strVal(d, 'message');
  if (msg) rec.msg = shortStr(msg, 60);
  const source = strVal(d, 'source');
  if (source) rec.source = source;
  const reason = strVal(d, 'reason');
  if (reason) rec.reason = reason;
  if (d.error != null && d.error !== '') {
    const errText = typeof d.error === 'string' ? d.error : JSON.stringify(d.error);
    const shortErr = shortStr(errText, 60);
    if (shortErr) rec.error = shortErr;
  }
  const agent = strVal(d, 'agent_type');
  if (agent) rec.agent = agent;
  const tp = strVal(d, 'transcript_path');
  if ((ev === 'Stop' || ev === 'SessionStart') && tp) rec.tp = tp;
  return rec;
}

function trimEvents(file) {
  let fd = null;
  try {
    const stat = fs.statSync(file);
    if (stat.size <= MAX_EVENTS_BYTES) return;
    fd = fs.openSync(file, 'r+');
    const curSize = fs.fstatSync(fd).size;
    if (curSize <= MAX_EVENTS_BYTES) return;
    const keep = Math.min(KEEP_EVENTS_BYTES, curSize);
    const tail = Buffer.allocUnsafe(keep);
    const read = fs.readSync(fd, tail, 0, keep, curSize - keep);
    const slice = tail.subarray(0, read);
    const nl = slice.indexOf(0x0a);
    const out = nl >= 0 ? slice.subarray(nl + 1) : Buffer.alloc(0);
    fs.ftruncateSync(fd, 0);
    if (out.length > 0) fs.writeSync(fd, out, 0, out.length, 0);
  } catch {
    // Ignore missing or transiently locked file
  } finally {
    if (fd !== null) {
      try { fs.closeSync(fd); } catch {}
    }
  }
}

function isProcessAlive(pid) {
  if (!Number.isInteger(pid) || pid <= 0) return false;
  try {
    process.kill(pid, 0);
    return true;
  } catch (err) {
    return Boolean(err && err.code === 'EPERM');
  }
}

function readAutoStart(dataDir) {
  try {
    const raw = fs.readFileSync(path.join(dataDir, 'config.json'), 'utf8').replace(/^\uFEFF/, '');
    const cfg = JSON.parse(raw);
    if (cfg && typeof cfg.AutoStart === 'boolean') return cfg.AutoStart;
  } catch {}
  return true;
}

function maybeWakePet(ev, exe, dataDir) {
  if (ev !== 'SessionStart' && ev !== 'UserPromptSubmit') return;
  if (!exe || !fs.existsSync(exe)) return;
  if (!readAutoStart(dataDir)) return;
  try {
    const pidText = fs.readFileSync(path.join(dataDir, 'pet.pid'), 'utf8').trim();
    const pid = parseInt(pidText, 10);
    if (isProcessAlive(pid)) return;
  } catch {}
  const stampFile = path.join(os.tmpdir(), 'firefly-pet-wake.txt');
  const now = Date.now();
  if (ev !== 'SessionStart') {
    try {
      const last = parseInt(fs.readFileSync(stampFile, 'utf8').trim(), 10);
      if (Number.isFinite(last) && now - last < WAKE_COOLDOWN_MS) return;
    } catch {}
  }
  try { fs.writeFileSync(stampFile, String(now), 'utf8'); } catch {}
  try {
    const child = spawn(exe, [], { detached: true, windowsHide: true, stdio: 'ignore' });
    child.unref();
  } catch {}
}

function appendEvents(records, options) {
  const list = Array.isArray(records) ? records : [records];
  if (list.length === 0) return true;
  const opts = options || {};
  const isTestData = Boolean(opts.data);
  const dir = opts.data || defaultDataDir();
  try {
    fs.mkdirSync(dir, { recursive: true });
  } catch {
    return false;
  }
  const file = path.join(dir, 'events.jsonl');
  const baseTs = Number.isFinite(opts.ts) ? Math.floor(opts.ts) : Date.now();
  const payload = list.map((rec, i) => JSON.stringify(buildEvent(rec, baseTs + i)) + '\n').join('');

  trimEvents(file);
  let wrote = false;
  for (let i = 0; i < 10; i++) {
    try {
      fs.appendFileSync(file, payload, 'utf8');
      wrote = true;
      break;
    } catch (err) {
      if (err && (err.code === 'EBUSY' || err.code === 'EPERM' || err.code === 'EACCES') && i < 9) {
        sleepMs(15);
        continue;
      }
      return false;
    }
  }
  if (!wrote) return false;

  if (!isTestData && opts.allowWake !== false) {
    for (const rec of list) {
      const ev = strVal(rec, 'hook_event_name');
      if (ev === 'SessionStart' || ev === 'UserPromptSubmit') {
        maybeWakePet(ev, opts.exe || defaultExe(), dir);
        break;
      }
    }
  }
  return true;
}

module.exports = {
  MAX_EVENTS_BYTES,
  KEEP_EVENTS_BYTES,
  defaultDataDir,
  defaultExe,
  shortStr,
  baseName,
  toolDetail,
  commandKind,
  buildEvent,
  trimEvents,
  appendEvents,
};
