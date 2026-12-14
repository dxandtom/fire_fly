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
const DEFAULT_MAX_STDIN_BYTES = 4 * 1024 * 1024;
const STDIN_CHUNK_BYTES = 64 * 1024;

const TEST_RE = /\b(pytest|jest|vitest|mocha|phpunit|rspec|ctest|tox)\b|\b(go|cargo|dotnet|mvn|gradlew?|swift|deno|bun|mix|flutter)\s+test\b|\b(npm|pnpm|yarn)\s+(run\s+)?test|\bpython\S*\s+-m\s+(pytest|unittest)\b|\bmake\s+(test|check)\b|\bt_\w+\.ps1\b|\btests?[\\/][\w.\\/-]+\.(ps1|sh|py|js|ts)\b/i;
const BUILD_RE = /\b(npm|pnpm|yarn)\s+(run\s+)?build\b|\b(cargo|go|dotnet|swift|zig)\s+build\b|\bmsbuild\b|\bmvn\s+(package|compile|install|verify)\b|\bgradlew?\s+(build|assemble)\b|\bcmake\s+--build\b|(^|[;&|(]\s*)make(\s|$)|\btsc\b|\bnode\s+build\.js\b|\bvite\s+build\b|\bnext\s+build\b|\bwebpack\b|\bcsc(\.exe)?\b/i;

let sleepArr = null;
try {
  sleepArr = new Int32Array(new SharedArrayBuffer(4));
} catch {}

function sleepMs(ms) {
  if (!Number.isFinite(ms) || ms <= 0) return;
  if (sleepArr) {
    try { Atomics.wait(sleepArr, 0, 0, ms); return; } catch {}
  }
  const end = Date.now() + ms;
  while (Date.now() < end) {}
}

function readStdinBounded(maxBytes = DEFAULT_MAX_STDIN_BYTES) {
  const limit = (typeof maxBytes === 'number' && Number.isFinite(maxBytes) && maxBytes >= 0)
    ? Math.floor(maxBytes)
    : DEFAULT_MAX_STDIN_BYTES;
  const bufSize = Math.max(1, Math.min(STDIN_CHUNK_BYTES, limit + 1));
  const buf = Buffer.allocUnsafe(bufSize);
  const chunks = [];
  let total = 0;
  let eagainRetries = 0;

  while (true) {
    const toRead = Math.min(bufSize, (limit - total) + 1);
    let n;
    try {
      n = fs.readSync(0, buf, 0, toRead, null);
    } catch (err) {
      if (err && (err.code === 'EAGAIN' || err.code === 'EWOULDBLOCK') && eagainRetries < 50) {
        eagainRetries++;
        sleepMs(2);
        continue;
      }
      if (err && err.code === 'EINTR' && eagainRetries < 50) {
        eagainRetries++;
        continue;
      }
      if (err && err.code === 'EOF') break;
      return { ok: false, reason: 'read_error', raw: '' };
    }
    eagainRetries = 0;
    if (n <= 0) break;
    total += n;
    if (total > limit) {
      return { ok: false, reason: 'too_large', raw: '' };
    }
    chunks.push(Buffer.from(buf.subarray(0, n)));
  }

  try {
    const combined = chunks.length === 0 ? Buffer.alloc(0) : Buffer.concat(chunks, total);
    const raw = new TextDecoder('utf-8', { fatal: true }).decode(combined);
    return { ok: true, reason: '', raw };
  } catch {
    return { ok: false, reason: 'invalid_utf8', raw: '' };
  }
}

function defaultDataDir() {
  return path.join(os.homedir(), '.claude', 'firefly-pet');
}

function defaultExe() {
  return path.join(defaultDataDir(), 'app', 'FireflyPet.exe');
}

function safeToString(v) {
  if (typeof v === 'string') return v;
  if (typeof v === 'number' || typeof v === 'boolean' || typeof v === 'bigint') return String(v);
  return '';
}

function strVal(obj, key) {
  if (!obj || typeof obj !== 'object') return '';
  if (!Object.prototype.hasOwnProperty.call(obj, key)) return '';
  return safeToString(obj[key]);
}

function shortStr(v, n) {
  const s = safeToString(v).replace(/[\u0000-\u001F\u007F]+/g, ' ').replace(/\s+/g, ' ').trim();
  return s.length > n ? s.slice(0, n - 1) + '…' : s;
}

function normalizeWinPath(p) {
  if (typeof p !== 'string' || !p || p.includes('\0')) return '';
  const uncRe = /^[\\/]{2}\?[\\/]UNC[\\/]/i;
  if (uncRe.test(p)) {
    const remainder = p.replace(uncRe, '').replace(/\//g, '\\');
    if (!remainder || /^\\+$/.test(remainder)) return '';
    return '\\\\' + remainder;
  }
  return p.replace(/^[\\/]{2}\?[\\/]/, '');
}

function baseName(p) {
  if (!p) return '';
  const normalized = normalizeWinPath(safeToString(p));
  if (!normalized) return '';
  const trimmed = normalized.replace(/[\\/]+$/, '');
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
  const s = safeToString(cmd);
  if (TEST_RE.test(s)) return 'test';
  if (BUILD_RE.test(s)) return 'build';
  return '';
}

// Match HookRunner.TurnId. Invocation/tool IDs and timestamps change within a turn.
function turnId(d) {
  for (const key of ['turn_id', 'turnId', 'turnID', 'turn-id', 'turn']) {
    const v = d[key];
    if (typeof v === 'string') {
      const id = v.trim();
      if (id && id.length <= 256) return id;
    } else if (Number.isSafeInteger(v)) {
      return String(v);
    }
  }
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
  const turn = turnId(d);
  if (turn) rec.turn = turn;
  const cwd = normalizeWinPath(strVal(d, 'cwd'));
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
    let errText = '';
    if (typeof d.error === 'string') {
      errText = d.error;
    } else {
      try {
        errText = JSON.stringify(d.error) || '';
      } catch {
        errText = safeToString(d.error);
      }
    }
    const shortErr = shortStr(errText, 60);
    if (shortErr) rec.error = shortErr;
  }
  const agent = strVal(d, 'agent_type');
  if (agent) rec.agent = agent;
  const tp = normalizeWinPath(strVal(d, 'transcript_path'));
  if ((ev === 'Stop' || ev === 'SessionStart') && tp) rec.tp = tp;
  return rec;
}

function staleLock(path) {
  const st = fs.lstatSync(path);
  return st.isFile() && Date.now() - st.mtimeMs > 30000;
}

// Recheck under a separate recovery claim. Two waiters observing one abandoned
// lock must not unlink each other's fresh lock. This runs only on contention.
function recoverEventLock(lock) {
  if (!staleLock(lock)) return;
  const claim = lock + '.recover';
  let fd;
  try {
    fd = fs.openSync(claim, 'wx', 0o600);
  } catch {
    if (staleLock(claim)) fs.unlinkSync(claim);
    return;
  }
  try {
    if (staleLock(lock)) fs.unlinkSync(lock);
  } finally {
    try { fs.closeSync(fd); } catch {}
    try { fs.unlinkSync(claim); } catch {}
  }
}

// Same protocol as HookRunner.AppendEvent. Exclusive creation covers *all*
// writers, including small appends that race a large queue's compaction.
function withEventLock(file, action) {
  const lock = file + '.lock';
  const deadline = Date.now() + 500;
  let fd;
  let delay = 1;
  for (;;) {
    try {
      fd = fs.openSync(lock, 'wx', 0o600);
      break;
    } catch (err) {
      if (!['EEXIST', 'EACCES', 'EBUSY', 'EPERM'].includes(err.code) || Date.now() >= deadline) return false;
      // Only a crashed Node writer leaves a lock. C# uses DeleteOnClose.
      try { recoverEventLock(lock); } catch {}
      sleepMs(delay);
      delay = Math.min(12, delay * 2);
    }
  }
  try {
    return action();
  } catch {
    return false;
  } finally {
    try { fs.closeSync(fd); } catch {}
    try { fs.unlinkSync(lock); } catch {}
  }
}

function compactLocked(file) {
  // A desktop rename and this rename are mutually exclusive. Never rewrite a
  // handle the reader may already have moved to events.processing.jsonl.
  const work = file + '.compacting';
  const pending = fs.existsSync(work);
  // Resume a claimed queue without briefly exposing an oversized original.
  if (!pending || fs.existsSync(file)) {
    try {
      if (fs.statSync(file).size <= MAX_EVENTS_BYTES) return;
      if (pending) throw new Error('Unrecovered event queue');
      fs.renameSync(file, work);
    } catch (err) {
      if (err.code === 'ENOENT') return; // reader won
      throw err;
    }
  }
  try {
    const fd = fs.openSync(work, 'r');
    let out;
    try {
      const size = fs.fstatSync(fd).size;
      if (size <= MAX_EVENTS_BYTES) return;
      // Include the byte before the retained region to preserve an exact line boundary.
      const tail = Buffer.allocUnsafe(KEEP_EVENTS_BYTES + 1);
      for (let n = 0; n < tail.length;) {
        const count = fs.readSync(fd, tail, n, tail.length - n, size - tail.length + n);
        if (!count) throw new Error('Short event queue read');
        n += count;
      }
      const first = tail.indexOf(0x0a);
      const last = tail.lastIndexOf(0x0a);
      out = tail.subarray(first + 1, last + 1);
    } finally {
      fs.closeSync(fd);
    }
    // Only a closed, complete stage can replace the recoverable queue.
    const stage = work + '.tmp';
    try { fs.unlinkSync(stage); } catch (err) { if (err.code !== 'ENOENT') throw err; }
    const dest = fs.openSync(stage, 'wx', 0o600);
    try {
      try {
        for (let n = 0; n < out.length;) {
          const count = fs.writeSync(dest, out, n, out.length - n);
          if (!count) throw new Error('Short event queue write');
          n += count;
        }
      } finally {
        fs.closeSync(dest);
      }
      fs.renameSync(stage, work);
    } catch (err) {
      try { fs.unlinkSync(stage); } catch {}
      throw err;
    }
  } finally {
    fs.renameSync(work, file);
  }
}

function trimEvents(file) {
  return withEventLock(file, () => compactLocked(file));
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

  const wrote = withEventLock(file, () => {
    for (let i = 0; i < 10; i++) {
      try {
        compactLocked(file);
        fs.appendFileSync(file, payload, 'utf8');
        return true;
      } catch (err) {
        if (!['EBUSY', 'EPERM', 'EACCES'].includes(err.code) || i === 9) return false;
        sleepMs(15);
      }
    }
  });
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
  DEFAULT_MAX_STDIN_BYTES,
  defaultDataDir,
  defaultExe,
  sleepMs,
  readStdinBounded,
  safeToString,
  strVal,
  normalizeWinPath,
  shortStr,
  baseName,
  toolDetail,
  commandKind,
  turnId,
  buildEvent,
  trimEvents,
  appendEvents,
};
