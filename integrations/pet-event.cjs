// Shared fast event writer for FireflyPet integrations (Antigravity / Codex).
// Writes compact JSONL records directly into <dataDir>/events.jsonl (<5ms)
// matching the exact protocol in src/Hook/HookRunner.cs (Hook.Handle).
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const childProcess = require('node:child_process');
const crypto = require('node:crypto');

const MAX_EVENTS_BYTES = 1024 * 1024;
const KEEP_EVENTS_BYTES = 128 * 1024;
const WAKE_COOLDOWN_MS = 60 * 1000;
const MAX_SPRITE_BYTES = 32 * 1024 * 1024;
const MAX_PET_EXE_BYTES = 4 * 1024 * 1024;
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
  return p ? normalizedBaseName(normalizeWinPath(safeToString(p))) : '';
}

function normalizedBaseName(normalized) {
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
const turnKeys = ['turn_id', 'turnId', 'turnID', 'turn-id', 'turn'];
function turnId(d) {
  for (const key of turnKeys) {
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

// The desktop keys a turn by SHA256(app + NUL + sid + NUL + id)[0..16].
// Keep each supported domain, including the empty default marker. This lets a
// later tool identify the app without retaining the original id or hashing twice.
const turnDomains = ['', 'claude', 'codex', 'antigravity'];
function encodeTurn(sid, id, app) {
  if (!id) return '';
  const session = sid.slice(0, 36);
  const digest = domain => crypto.createHash('sha256').update(domain + '\0' + session + '\0' + id)
    .digest('hex').slice(0, 32).toUpperCase();
  const key = (app || '').toLowerCase().replace(/[^a-z0-9_-]/g, '').slice(0, 20);
  const custom = !turnDomains.includes(key) && !['agy', 'claudecode', 'claude-code', 'claude_code'].includes(key);
  return 'fp1:' + turnDomains.map(digest).join('') + (custom ? ':' + key + ':' + digest(key) : '');
}

function encodedTurn(value) {
  return typeof value === 'string' && /^fp1:[0-9A-F]{128}(?::[a-z0-9_-]{1,20}:[0-9A-F]{32})?$/.test(value) ? value : '';
}

function buildEvent(record, tsMs) {
  const d = (record && typeof record === 'object') ? record : {};
  const ev = strVal(d, 'hook_event_name') || 'Unknown';
  const rec = {
    ts: Number.isFinite(tsMs) ? Math.floor(tsMs) : Date.now(),
    ev,
    sid: strVal(d, 'session_id').slice(0, 36),
  };
  const app = strVal(d, 'app');
  const turn = encodeTurn(rec.sid, turnId(d), app) || encodedTurn(d.turnV1);
  if (turn) rec.turnV1 = turn;
  const cwd = normalizeWinPath(strVal(d, 'cwd'));
  if (cwd) rec.cwd = normalizedBaseName(cwd);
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
  if (ev === 'Stop' || ev === 'SessionStart') {
    const tp = normalizeWinPath(strVal(d, 'transcript_path'));
    if (tp) rec.tp = tp;
  }
  return rec;
}

function directoryEntry(st, dev) {
  if (!st || st.isSymbolicLink() || !st.isDirectory() || (dev !== undefined && st.dev !== dev))
    throw new Error('Unsafe directory');
  return st;
}

// Only the two branches of one synchronous hook preflight share this walk.
// Use the exact path spelling, including short names. No leaf file, missing
// directory or I/O-boundary identity check is cached.
function directoryStat(name, walk) {
  const seen = walk && walk.get(name);
  if (seen) return seen;
  const st = fs.lstatSync(name, { bigint: true, throwIfNoEntry: false });
  if (walk && st) walk.set(name, st);
  return st;
}

// Only OS sharing/resource errors warrant a fresh walk. A rejected component,
// device path, redirect or changed identity must never get a second chance.
function retryDirectoryAccess(prepare) {
  for (let attempt = 0; ; attempt++) {
    try { return prepare(attempt); }
    catch (err) {
      if (attempt >= 2 || !['EBUSY', 'EACCES', 'EPERM', 'EMFILE', 'ENFILE', 'EAGAIN'].includes(err.code))
        throw err;
      sleepMs(attempt ? 5 : 2);
    }
  }
}

// Check the input components before following anything. Resolve the entire
// existing prefix once, then prove the identity of each expanded 8.3 name.
function prepareDirectory(dir, walk) {
  if (/(?:^|[\\/])\.\.(?:[\\/]|$)/.test(dir)) throw new Error('Unsafe directory traversal');
  const full = path.resolve(dir);
  const root = path.parse(full).root;
  if (process.platform === 'win32' && (/^\\\\[?.]\\/.test(root) || full.slice(root.length).includes(':')))
    throw new Error('Unsafe device path');
  const parts = full.slice(root.length).split(path.sep).filter(Boolean);
  const entries = [];
  let prefix = root;
  let parent = directoryEntry(directoryStat(root, walk));
  for (const part of parts) {
    // full has already been resolved. Avoid normalizing each prefix again.
    const next = prefix.endsWith(path.sep) ? prefix + part : prefix + path.sep + part;
    const st = directoryStat(next, walk);
    if (!st) break;
    parent = directoryEntry(st, parent.dev);
    entries.push(parent);
    prefix = next;
  }

  const actual = fs.realpathSync.native(prefix);
  if (!path.isAbsolute(actual)) throw new Error('Redirected directory');
  // The checked absolute prefix already has these components. Only a
  // different spelling (including 8.3 aliases) needs a second parse.
  if (actual !== prefix) {
    const anchor = path.parse(actual).root;
    const resolved = actual.slice(anchor.length).split(path.sep).filter(Boolean);
    if (path.relative(root, anchor) || resolved.length !== entries.length)
      throw new Error('Redirected directory');
    for (let i = 0; i < resolved.length; i++) {
      if (parts[i] === resolved[i] ||
          (process.platform === 'win32' && parts[i].toLowerCase() === resolved[i].toLowerCase())) continue;
      const expanded = path.join(anchor, ...resolved.slice(0, i + 1));
      const st = directoryEntry(directoryStat(expanded, walk), parent.dev);
      if (!sameEntry(st, entries[i])) throw new Error('Redirected directory');
    }
  }

  // A read can precede the first write in the same hook. Defer creation
  // until that write without walking the existing prefix a second time.
  let checked = new CheckedDirectory(actual, parent);
  let i = entries.length;
  return (create = false) => {
    if (i < parts.length && !create) return null;
    while (i < parts.length) {
      checked.checkIdentity();
      const child = checked.file(parts[i]);
      try { fs.mkdirSync(child, { mode: 0o700 }); }
      catch (err) { if (err.code !== 'EEXIST') throw err; }
      const st = directoryEntry(fs.lstatSync(child, { bigint: true }), checked.dev);
      checked = new CheckedDirectory(child, st);
      i++;
    }
    return checked;
  };
}

function guardDirectory(dir, create = false) {
  const checked = prepareDirectory(dir)(create);
  if (!checked) throw new Error('Missing directory');
  return checked;
}

function regular(st) {
  return st && st.isFile() && !st.isSymbolicLink() && st.nlink === 1n;
}

function sameEntry(a, b) {
  return a && b && a.dev === b.dev && a.ino === b.ino;
}

function sameSnapshot(a, b) {
  return sameEntry(a, b) && a.size === b.size && a.mtimeNs === b.mtimeNs;
}

function writeAll(fd, bytes) {
  for (let n = 0; n < bytes.length;) {
    const count = fs.writeSync(fd, bytes, n, bytes.length - n);
    if (!count) throw new Error('Short write');
    n += count;
  }
}

// A directory belongs to one synchronous operation. Only accept individual
// leaf names here. Recheck the directory ID at I/O boundaries, including after
// lock waits, without resolving its entire ancestry again.
class CheckedDirectory {
  constructor(name, stat) {
    this.path = name;
    this.prefix = name.endsWith(path.sep) ? name : name + path.sep;
    this.dev = stat.dev;
    this.ino = stat.ino;
    Object.freeze(this);
  }

  checkIdentity() {
    const st = directoryEntry(fs.lstatSync(this.path, { bigint: true }), this.dev);
    if (!sameEntry(st, this)) throw new Error('Replaced directory');
  }

  file(name) {
    if (!name || name === '.' || name === '..' || path.basename(name) !== name ||
        (process.platform === 'win32' && name.includes(':'))) throw new Error('Unsafe file name');
    return this.prefix + name;
  }

  // undefined = missing, false = occupied by something we must leave untouched.
  queueEntry(name) {
    const st = fs.lstatSync(this.file(name), { bigint: true, throwIfNoEntry: false });
    if (!st) return undefined;
    return regular(st) && st.dev === this.dev ? st : false;
  }

  verifyOpen(fd, name, expected, afterRead = false) {
    this.checkIdentity();
    const opened = fs.fstatSync(fd, { bigint: true });
    // Replacing a regular file can leave the old descriptor with zero
    // links. It can only trigger a fresh observation, never supply bytes.
    const detached = afterRead && opened.nlink === 0n && opened.isFile() && !opened.isSymbolicLink();
    if ((!regular(opened) && !detached) || opened.dev !== this.dev) throw new Error('Unsafe file');
    const current = this.queueEntry(name);
    if (current === false) throw new Error('Unsafe file');
    // Only a race between checked regular entries permits a fresh read.
    // Never accept the replacement through the original descriptor.
    if (detached || (expected && !sameEntry(opened, expected)) || !sameEntry(opened, current))
      throw Object.assign(new Error('Replaced file'), { code: 'ESTALE' });
    if (afterRead && !sameSnapshot(opened, current)) throw new Error('File changed');
    return opened;
  }

  exclusive(name, append = false) {
    this.checkIdentity();
    const c = fs.constants;
    const fd = fs.openSync(this.file(name), c.O_CREAT | c.O_EXCL | c.O_WRONLY | (append ? c.O_APPEND : 0), 0o600);
    try { return { fd, stat: this.verifyOpen(fd, name) }; }
    catch (err) { fs.closeSync(fd); throw err; }
  }

  removeOwned(name, owner, unchanged = false) {
    if (!owner) return;
    this.checkIdentity();
    const entry = this.queueEntry(name);
    if (unchanged ? sameSnapshot(owner, entry) : sameEntry(owner, entry)) fs.unlinkSync(this.file(name));
  }

  // Both names are in a validated directory. Recheck both immediately before
  // renaming. A changed target, including a newly inserted link, aborts publication.
  moveChecked(from, owner, to, prior) {
    this.checkIdentity();
    if (!sameSnapshot(owner, this.queueEntry(from))) throw new Error('Source changed');
    const target = this.queueEntry(to);
    if (prior ? !sameSnapshot(prior, target) : target !== undefined) throw new Error('Destination changed');
    fs.renameSync(this.file(from), this.file(to));
  }

  openQueueFile(name, append, entry = this.queueEntry(name), withStat = false) {
    if (append && entry === undefined) {
      const opened = this.exclusive(name, true);
      return withStat ? opened : opened.fd;
    }
    if (!entry) throw new Error('Missing or unsafe file');
    this.checkIdentity();
    const flags = append ? fs.constants.O_WRONLY | fs.constants.O_APPEND : fs.constants.O_RDONLY;
    const fd = fs.openSync(this.file(name), flags | (fs.constants.O_NOFOLLOW || 0));
    try {
      const stat = this.verifyOpen(fd, name, entry);
      return withStat ? { fd, stat } : fd;
    } catch (err) {
      fs.closeSync(fd);
      throw err;
    }
  }

  readBytes(name, limit, entry = this.queueEntry(name), forQueue = false) {
    if (entry === undefined) return null;
    if (!entry || entry.size > limit) throw new Error('Unsafe or oversized file');
    const fd = this.openQueueFile(name, false, entry);
    try {
      const bytes = Buffer.allocUnsafe(Number(entry.size));
      for (let pos = 0; pos < bytes.length;) {
        const n = fs.readSync(fd, bytes, pos, bytes.length - pos, null);
        if (!n) throw new Error('Short read');
        pos += n;
      }
      const end = forQueue ? this.verifyOpen(fd, name, entry, true) : fs.fstatSync(fd, { bigint: true });
      if (!sameSnapshot(entry, end)) throw new Error('File changed');
      return bytes;
    } finally { fs.closeSync(fd); }
  }

  readSmall(name, limit, entry, forQueue) {
    const bytes = this.readBytes(name, limit, entry, forQueue);
    return bytes === null ? null : bytes.toString('utf8');
  }

  // null requires an absent destination. Only callers without an observation
  // may take a new snapshot here. Keep that same prior through every retry.
  writePrivate(name, payload, modified, delays = [], prior = this.queueEntry(name)) {
    if (prior === false) return false;
    const tmp = name + '.tmp.' + process.pid + '.' + crypto.randomBytes(12).toString('hex');
    return this.withPrivateStage(tmp, publish => publish(name, payload, modified, delays, prior));
  }

  // The caller can reserve a shared staging name before a read-modify-write.
  // Only this scope owns the descriptor and may publish it, at most once.
  withPrivateStage(tmp, action) {
    const stage = this.exclusive(tmp);
    let open = true, published = false;
    const publish = (name, payload, modified, delays, prior) => {
      if (!open || prior === false) return false;
      try {
        writeAll(stage.fd, Buffer.from(payload, 'utf8'));
        this.verifyOpen(stage.fd, tmp, stage.stat);
        if (modified !== undefined) fs.futimesSync(stage.fd, modified, modified);
      } finally { open = false; fs.closeSync(stage.fd); }
      const complete = this.queueEntry(tmp);
      if (!sameEntry(complete, stage.stat)) return false;
      for (let i = 0; ; i++) {
        try {
          this.moveChecked(tmp, complete, name, prior);
          published = true;
          return true;
        } catch (err) {
          if (i >= delays.length || !['EPERM', 'EBUSY', 'EACCES'].includes(err.code)) throw err;
          sleepMs(delays[i]);
        }
      }
    };
    try { return action(publish); }
    finally {
      try { if (open) { open = false; fs.closeSync(stage.fd); } }
      finally { if (!published) this.removeOwned(tmp, stage.stat); }
    }
  }
}

// Standalone callers supply a full path. Never accept a caller-provided flag
// to skip validation or carry a directory over to the next hook invocation.
function inParent(method) {
  return (name, ...args) => {
    const dir = guardDirectory(path.dirname(name));
    return dir[method](path.basename(name), ...args);
  };
}

function staleLock(dir, name) {
  const st = dir.queueEntry(name);
  return st && Date.now() - Number(st.mtimeMs) > 30000 ? st : null;
}

function recoverEventLock(dir, lock, stale) {
  const claim = lock + '.recover';
  let owner;
  try { owner = dir.exclusive(claim); }
  catch {
    dir.removeOwned(claim, staleLock(dir, claim), true);
    return;
  }
  // Only reclaim the exact stale snapshot that triggered this attempt.
  try { dir.removeOwned(lock, stale, true); }
  finally {
    try { fs.closeSync(owner.fd); } finally { dir.removeOwned(claim, owner.stat); }
  }
}

// Same protocol as HookRunner.AppendEvent. Exclusive creation covers *all*
// writers, including small appends that race a large queue's compaction.
function withEventLock(dir, file, action) {
  const lock = file + '.lock';
  const deadline = Date.now() + 500;
  let owner, delay = 1, nextProbe = 0;
  for (;;) {
    try {
      owner = dir.exclusive(lock);
      break;
    } catch (err) {
      const now = Date.now();
      if (!['EEXIST', 'EACCES', 'EBUSY', 'EPERM'].includes(err.code) || now >= deadline) return false;
      if (now >= nextProbe) {
        // Probe once on contention, then skip the short backoff retries.
        nextProbe = now + 32;
        try {
          const stale = staleLock(dir, lock);
          if (stale) recoverEventLock(dir, lock, stale);
        } catch {}
      }
      sleepMs(Math.min(delay, deadline - now));
      delay = Math.min(12, delay * 2);
    }
  }
  try { return action(owner.stat); }
  catch { return false; }
  finally {
    try { fs.closeSync(owner.fd); } catch {}
    try { dir.removeOwned(lock, owner.stat); } catch {}
  }
}

// Called only under the same queue lock as the desktop's claim and renewal.
function queueHeldLocked(dir, file) {
  const name = file + '.hold';
  try {
    const stat = dir.queueEntry(name);
    if (!stat) return false;
    const text = stat.size <= 96 ? dir.readSmall(name, 96, stat) : '';
    const match = /^pid=([1-9][0-9]{0,9})\r?\nexpires=([1-9][0-9]{0,14})\r?\n?$/.exec(text);
    const now = Date.now();
    if (match && Number(match[1]) <= 2147483647 && Number(match[2]) > now && Number(match[2]) <= now + 120000) {
      try {
        process.kill(Number(match[1]), 0);
        return true;
      } catch (err) {
        if (err.code !== 'ESRCH') return true;
      }
    }
    try { dir.removeOwned(name, stat, true); } catch {} // Undeletable invalid leases never block trimming.
    return false;
  } catch (err) {
    return err.code !== 'ENOENT';
  }
}

function normalizedQueueTail(bytes) {
  if (!bytes.includes('"turn"') && !bytes.includes('\\u')) return bytes;
  const lines = bytes.toString('utf8').split('\n');
  const retained = [];
  let size = 0;
  // The slice ends at LF. Work backwards so token expansion cannot exceed the cap.
  for (let i = lines.length - 2; i >= 0; --i) {
    let line = lines[i];
    if (line.includes('"turn"') || line.includes('\\u')) {
      let row;
      try { row = JSON.parse(line.replace(/^\uFEFF/, '')); }
      catch { continue; }
      if (!row || typeof row !== 'object' || Array.isArray(row)) continue;
      if (Object.prototype.hasOwnProperty.call(row, 'turn')) {
        const raw = strVal(row, 'turn');
        delete row.turn;
        if (raw) row.turnV1 = encodeTurn(strVal(row, 'sid'), raw, strVal(row, 'app'));
        line = JSON.stringify(row);
      }
    }
    size += Buffer.byteLength(line) + 1;
    if (size > KEEP_EVENTS_BYTES) break;
    retained.push(line + '\n');
  }
  return Buffer.from(retained.reverse().join(''));
}

function compactLocked(dir, file, appending = false) {
  // A desktop rename and this rename are mutually exclusive. Never rewrite a
  // handle the reader may already have moved to events.processing.jsonl.
  const work = file + '.compacting';
  const current = dir.queueEntry(file);
  if (current === false) throw new Error('Unsafe event queue');
  // An existing small queue cannot be reclaimed or trimmed. Reuse the
  // checked entry for open + fstat + name verification under this same lock.
  if (appending && current && current.size <= MAX_EVENTS_BYTES) return current;
  const held = queueHeldLocked(dir, file);
  let pending = dir.queueEntry(work);
  if (pending === false) return; // Leave the obstacle intact and append to the live queue.
  // Resume a claimed queue without briefly exposing an oversized original.
  if (!pending || current) {
    if (!current || current.size <= MAX_EVENTS_BYTES || held) return;
    if (pending) throw new Error('Unrecovered event queue');
    try {
      dir.moveChecked(file, current, work);
      pending = current;
    } catch (err) {
      if (err.code === 'ENOENT') return; // reader won
      throw err;
    }
  }
  try {
    const stage = work + '.tmp';
    const partial = dir.queueEntry(stage);
    if (partial === false) return;
    if (partial) dir.removeOwned(stage, partial, true);
    const fd = dir.openQueueFile(work, false, pending);
    let out;
    try {
      const size = fs.fstatSync(fd).size;
      // Desktop backpressure also protects a queue left mid-compaction by a previous writer.
      if (size <= MAX_EVENTS_BYTES || held) return;
      // Include the byte before the retained region to preserve an exact line boundary.
      const tail = Buffer.allocUnsafe(KEEP_EVENTS_BYTES + 1);
      for (let n = 0; n < tail.length;) {
        const count = fs.readSync(fd, tail, n, tail.length - n, size - tail.length + n);
        if (!count) throw new Error('Short event queue read');
        n += count;
      }
      const first = tail.indexOf(0x0a);
      const last = tail.lastIndexOf(0x0a);
      out = normalizedQueueTail(tail.subarray(first + 1, last + 1));
    } finally {
      fs.closeSync(fd);
    }
    // Only a closed, complete stage can replace the recoverable queue.
    const dest = dir.exclusive(stage);
    try {
      try {
        writeAll(dest.fd, out);
        dir.verifyOpen(dest.fd, stage, dest.stat);
      } finally {
        fs.closeSync(dest.fd);
      }
      const complete = dir.queueEntry(stage);
      if (!sameEntry(complete, dest.stat)) throw new Error('Compaction stage changed');
      dir.moveChecked(stage, complete, work, pending);
      pending = complete;
    } catch (err) {
      try { dir.removeOwned(stage, dest.stat); } catch {}
      throw err;
    }
  } finally {
    if (sameSnapshot(pending, dir.queueEntry(work)) && dir.queueEntry(file) === undefined) dir.moveChecked(work, pending, file);
  }
}

function trimEvents(file) {
  try {
    const full = path.resolve(file);
    const dir = guardDirectory(path.dirname(full));
    const name = path.basename(full);
    return withEventLock(dir, name, () => compactLocked(dir, name));
  } catch { return false; }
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
  const text = dataDir.readSmall('config.json', 256 * 1024);
  if (text === null) return true;
  try {
    const raw = text.replace(/^\uFEFF/, '');
    const cfg = JSON.parse(raw);
    if (cfg && typeof cfg.AutoStart === 'boolean') return cfg.AutoStart;
  } catch {}
  return true;
}

// Same preflight as Program.SpritePng. Defer the table and file read until
// the process and wake cooldown checks have both passed.
let pngCrcTable;
function validImageData(idat, width, height, depth, color, interlace) {
  if (idat.length < 8) return false;
  const header = idat.readUInt16BE(0);
  if ((header & 0x0f20) !== 0x0800 || header >= 0x8000 || header % 31 !== 0) return false;
  const bits = depth * (color === 6 ? 4 : color === 2 ? 3 : color === 4 ? 2 : 1);
  const passes = interlace ? [
    [0, 0, 8, 8], [4, 0, 8, 8], [0, 4, 4, 8], [2, 0, 4, 4],
    [0, 2, 2, 4], [1, 0, 2, 2], [0, 1, 1, 2],
  ] : [[0, 0, 1, 1]];
  const layout = [];
  let expected = 0;
  for (const [x, y, dx, dy] of passes) {
    const rows = Math.ceil((height - y) / dy);
    const stride = 1 + Math.ceil(Math.ceil((width - x) / dx) * bits / 8);
    if (stride > Math.floor((64 * 1024 * 1024 - expected) / rows)) return false;
    expected += stride * rows;
    layout.push([stride, expected]);
  }
  try {
    const { buffer, engine } = require('node:zlib').inflateSync(idat, { info: true, maxOutputLength: expected + 1 });
    if (engine.bytesWritten !== idat.length || buffer.length !== expected) return false;
    let pos = 0;
    for (const [stride, end] of layout)
      for (; pos < end; pos += stride) if (buffer[pos] > 4) return false;
    return true;
  } catch { return false; }
}

function validSprite(bytes) {
  if (!bytes || bytes.length < 33 || bytes.length > MAX_SPRITE_BYTES ||
      bytes.toString('hex', 0, 8) !== '89504e470d0a1a0a') return false;
  if (!pngCrcTable) {
    pngCrcTable = new Uint32Array(256);
    for (let i = 0; i < 256; ++i) {
      let value = i;
      for (let bit = 0; bit < 8; ++bit) value = (value >>> 1) ^ ((value & 1) ? 0xedb88320 : 0);
      pngCrcTable[i] = value;
    }
  }
  const width = bytes.readUInt32BE(16), height = bytes.readUInt32BE(20);
  const depth = bytes[24], color = bytes[25], interlace = bytes[28];
  let compressed = 0, palette = false, image = false, ended = false;
  for (let pos = 8; pos <= bytes.length - 12;) {
    const len = bytes.readUInt32BE(pos), end = pos + 8 + len;
    if (end > bytes.length - 4) return false;
    const type = bytes.toString('latin1', pos + 4, pos + 8);
    if (!/^[A-Za-z]{2}[A-Z][A-Za-z]$/.test(type)) return false;
    let crc = 0xffffffff;
    for (let i = pos + 4; i < end; ++i) crc = pngCrcTable[(crc ^ bytes[i]) & 255] ^ (crc >>> 8);
    if ((~crc >>> 0) !== bytes.readUInt32BE(end)) return false;
    if (pos === 8) {
      const validDepth = (color === 0 || color === 3)
        ? [1, 2, 4, 8].includes(depth) || (color === 0 && depth === 16)
        : [2, 4, 6].includes(color) && [8, 16].includes(depth);
      if (type !== 'IHDR' || len !== 13 || width < 192 * 8 || height < 208 * 11 ||
          width > 0x7fffffff || height > 0x7fffffff || !validDepth ||
          bytes[26] !== 0 || bytes[27] !== 0 || bytes[28] > 1) return false;
    } else if (type === 'PLTE') {
      if (palette || image || color === 0 || color === 4 || !len || len > 768 || len % 3 ||
          (color === 3 && len / 3 > (1 << depth))) return false;
      palette = true;
    } else if (type === 'IDAT') {
      if (ended || (color === 3 && !palette)) return false;
      image = true;
      // Reuse the private file buffer without retaining a slice per IDAT.
      bytes.copy(bytes, compressed, pos + 8, end);
      compressed += len;
    } else if (type === 'IEND') {
      return len === 0 && end + 4 === bytes.length &&
        validImageData(bytes.subarray(0, compressed), width, height, depth, color, interlace);
    } else {
      if (!(bytes[pos + 4] & 32)) return false;
      if (image) ended = true;
    }
    pos = end + 4;
  }
  return false;
}

// Only a well-formed FileVersion in the executable's RT_VERSION resource can
// opt into the old sheet. Ignore version-like strings or signatures elsewhere.
function usesLegacySheet(image) {
  if (image.length < 64 || image.readUInt16LE(0) !== 0x5a4d) return false;
  const pe = image.readUInt32LE(0x3c), optional = pe + 24;
  if (pe < 64 || optional + 2 > image.length || image.readUInt32LE(pe) !== 0x4550) return false;
  const count = image.readUInt16LE(pe + 6), sections = optional + image.readUInt16LE(pe + 20);
  const magic = image.readUInt16LE(optional);
  if (magic !== 0x10b && magic !== 0x20b) return false;
  const directories = optional + (magic === 0x10b ? 96 : 112);
  if (!count || count > 96 || sections + count * 40 > image.length ||
      directories + 24 > sections || image.readUInt32LE(directories - 4) < 3) return false;
  const rva = image.readUInt32LE(directories + 16), size = image.readUInt32LE(directories + 20);
  if (!rva || size < 16) return false;
  let resource;
  for (let i = 0; i < count; i++) {
    const section = sections + 40 * i;
    const offset = rva - image.readUInt32LE(section + 12);
    if (offset < 0 || offset + size > image.readUInt32LE(section + 16)) continue;
    const raw = image.readUInt32LE(section + 20);
    if (resource || raw < sections + count * 40 || raw + offset + size > image.length) return false;
    resource = image.subarray(raw + offset, raw + offset + size);
  }
  if (!resource) return false;

  // Resource offsets are relative to the directory root, except the final data RVA.
  // The bundled C# executable has one numeric version ID and one language.
  let dir = 0;
  for (const id of [16, 1, null]) {
    if (dir + 16 > size) return false;
    const entries = resource.readUInt16LE(dir + 12) + resource.readUInt16LE(dir + 14);
    if (!entries || entries > 256 || dir + 16 + entries * 8 > size || (id !== 16 && entries !== 1)) return false;
    let child;
    for (let i = 0; i < entries; i++) {
      const pos = dir + 16 + 8 * i;
      if (id !== null && resource.readUInt32LE(pos) !== id) continue;
      if (child !== undefined) return false;
      child = resource.readUInt32LE(pos + 4);
    }
    if (child === undefined || (child >= 0x80000000) !== (id !== null)) return false;
    dir = child & 0x7fffffff;
  }
  if (dir + 16 > size) return false;
  const start = resource.readUInt32LE(dir) - rva, length = resource.readUInt32LE(dir + 4);
  if (start < 0 || length < 92 || start + length > size) return false;
  const info = resource.subarray(start, start + length);
  if (info.readUInt16LE(0) < 92 || info.readUInt16LE(0) > length || info.readUInt16LE(2) !== 52 ||
      info.readUInt16LE(4) !== 0 || info.toString('utf16le', 6, 38) !== 'VS_VERSION_INFO\0' ||
      info.readUInt32LE(40) !== 0xfeef04bd || info.readUInt32LE(44) !== 0x10000) return false;
  const majorMinor = info.readUInt32LE(48), buildRevision = info.readUInt32LE(52);
  if (!majorMinor && !buildRevision) return false;
  const v112 = (1 << 16) + 12;
  return majorMinor < v112 || (majorMinor === v112 && buildRevision < (1 << 16));
}

function maybeWakePet(ev, exe, dataDir) {
  if (ev !== 'SessionStart' && ev !== 'UserPromptSubmit') return;
  try {
    dataDir.checkIdentity();
    if (!exe || !readAutoStart(dataDir)) return;
    const pid = dataDir.readSmall('pet.pid', 64);
    if (pid && isProcessAlive(Number(pid.trim()))) return;
    exe = path.resolve(exe);
    const app = guardDirectory(path.dirname(exe)), binaryName = path.basename(exe);
    const binary = app.queueEntry(binaryName);
    if (!binary || !binary.size) return;
    const assets = guardDirectory(path.join(app.path, 'assets'));
    const temp = guardDirectory(os.tmpdir()), stampFile = 'firefly-pet-wake.txt';
    const now = Date.now();
    if (ev !== 'SessionStart') {
      const last = Number(temp.readSmall(stampFile, 64));
      if (Number.isFinite(last) && now - last < WAKE_COOLDOWN_MS) return;
    }
    // Never inspect arbitrary caller-supplied executable paths. Keep version I/O
    // behind both fast exits and bind it to the same snapshot checked at spawn.
    const installed = path.join(dataDir.path, 'app', 'FireflyPet.exe');
    const legacy = !path.relative(installed, app.file(binaryName)) && binary.size <= MAX_PET_EXE_BYTES &&
      usesLegacySheet(app.readBytes(binaryName, MAX_PET_EXE_BYTES, binary));
    const sheet = legacy ? 'firefly-spritesheet.png' : 'firefly-classic.png';
    const sprite = assets.queueEntry(sheet);
    if (!sprite || !sprite.size || sprite.size > MAX_SPRITE_BYTES) return;
    if (!validSprite(assets.readBytes(sheet, MAX_SPRITE_BYTES, sprite))) return;
    if (!temp.writePrivate(stampFile, String(now))) return;
    assets.checkIdentity();
    app.checkIdentity();
    if (!sameSnapshot(sprite, assets.queueEntry(sheet)) || !sameSnapshot(binary, app.queueEntry(binaryName))) return;
    const child = childProcess.spawn(app.file(binaryName), [], { detached: true, windowsHide: true, stdio: 'ignore' });
    child.on('error', () => {});
    child.unref();
  } catch {}
}

// Check both branches before state I/O. Each still gets its own native
// resolution and identity checks, including after waiting for either lock.
// Never create a queue for a suppressed tool or reuse the walk on another hook.
function prepareToolHook(stateDir, options) {
  const walk = new Map();
  function prepare(name) {
    return retryDirectoryAccess(attempt => {
      if (attempt) walk.clear();
      return prepareDirectory(name, walk);
    });
  }
  let state = null, queue = null;
  try { state = prepare(stateDir); } catch { walk.clear(); }
  try { queue = prepare(options.data || defaultDataDir()); } catch {}
  return {
    state,
    append(records) {
      if (!queue) return false;
      const access = queue;
      queue = null;
      return appendChecked(records, options, access);
    },
  };
}

function appendEvents(records, options) {
  return appendChecked(records, options, undefined, options?.beforeWrite ? guardedAppend : directAppend);
}

// buildEvent returns a private row. Reserve its timestamp until we own the
// queue so a writer delayed on the lock cannot predate its predecessor.
function queueRow(record) {
  return buildEvent(record, 0);
}

function stampRow(row, ts) {
  row.ts = ts;
  return row;
}

function eventBytes(records, opts, toRow) {
  // Sample under the queue lock. The desktop stably sorts equal times by
  // original line order and drains processing before claiming the next file.
  const supplied = opts.ts;
  const ts = Number.isFinite(supplied) ? Math.floor(supplied) : Date.now();
  let jsonl = '';
  for (const record of records) jsonl += JSON.stringify(toRow(record, ts)) + '\n';
  return Buffer.from(jsonl);
}

function writeLocked(dir, file, bytes) {
  const entry = compactLocked(dir, file, true);
  const fd = dir.openQueueFile(file, true, entry);
  try { writeAll(fd, bytes); }
  finally { fs.closeSync(fd); }
  return true;
}

function retryableAppend(err, guarded) {
  return ['EBUSY', 'EPERM', 'EACCES'].includes(err.code) || (guarded && err.code === 'EAGAIN');
}

function appendWithRetry(dir, file, attempt, guarded = false) {
  return withEventLock(dir, file, lock => {
    for (let i = 0; i < 10; i++) {
      try { return attempt(lock); }
      catch (err) {
        if (!retryableAppend(err, guarded) || i === 9) return false;
        sleepMs(15);
      }
    }
  });
}

// Prepared tools always take this path, with no validation callback lookup.
function directAppend(dir, file, list, opts) {
  // Normalize outside the lock. All append attempts share one lock and
  // one stamped payload, but each opens and verifies the queue afresh.
  let rows, bytes;
  try { rows = list.map(queueRow); } catch { return false; }
  return appendWithRetry(dir, file, () => {
    bytes ||= eventBytes(rows, opts, stampRow);
    return writeLocked(dir, file, bytes);
  });
}

function guardedTail(dir, file, lock, fd, start, written) {
  const end = dir.verifyOpen(fd, file, start);
  if (!sameSnapshot(lock, dir.queueEntry(file + '.lock'))) throw new Error('Lost queue lock');
  if (end.size !== start.size + BigInt(written)) throw new Error('Queue tail changed');
  return end;
}

// The desktop cannot claim this prefix while we hold the queue lock. Undo
// only our exact tail, including any incomplete UTF-8 or JSON line. Never
// truncate a replacement, a linked file, or bytes belonging to another writer.
function rewindGuarded(dir, file, lock, fd, start, prefix) {
  if (start.size + BigInt(prefix.length) > Number.MAX_SAFE_INTEGER) return false;
  for (let i = 0; ; i++) {
    let truncateFd;
    try {
      const end = guardedTail(dir, file, lock, fd, start, prefix.length);
      // The append handle cannot read back the tail. Reopen without
      // O_TRUNC, verify the descriptor, and compare in bounded chunks.
      truncateFd = fs.openSync(dir.file(file), fs.constants.O_RDWR | (fs.constants.O_NOFOLLOW || 0));
      if (!sameSnapshot(end, dir.verifyOpen(truncateFd, file, end))) return false;
      const buffer = Buffer.allocUnsafe(Math.min(prefix.length, 64 * 1024));
      for (let pos = 0; pos < prefix.length;) {
        const n = fs.readSync(truncateFd, buffer, 0, Math.min(buffer.length, prefix.length - pos), Number(start.size) + pos);
        if (!n || !buffer.subarray(0, n).equals(prefix.subarray(pos, pos + n))) return false;
        pos += n;
      }
      if (!sameSnapshot(end, guardedTail(dir, file, lock, truncateFd, start, prefix.length))) return false;
      fs.ftruncateSync(truncateFd, Number(start.size));
      return true;
    } catch (err) {
      if (i >= 2 || !retryableAppend(err, true)) return false;
    } finally {
      if (truncateFd !== undefined) try { fs.closeSync(truncateFd); } catch {}
    }
    sleepMs(15);
  }
}

function writeGuarded(dir, file, lock, bytes) {
  const entry = compactLocked(dir, file, true);
  const { fd, stat } = dir.openQueueFile(file, true, entry, true);
  let offset = 0;
  try {
    for (let failures = 0; offset < bytes.length;) {
      const rest = offset ? bytes.subarray(offset) : bytes;
      try {
        if (offset) guardedTail(dir, file, lock, fd, stat, offset);
        const n = fs.writeSync(fd, rest, 0, rest.length);
        if (!n) throw new Error('Short write');
        offset += n;
      } catch (err) {
        // Before the first byte the outer retry must revalidate the lease.
        // Once started, retain this lock, descriptor, timestamp and offset.
        if (!offset || failures++ >= 9 || !retryableAppend(err, true)) throw err;
        sleepMs(15);
      }
    }
    return true;
  } catch (err) {
    if (!offset) throw err;
    if (rewindGuarded(dir, file, lock, fd, stat, bytes.subarray(0, offset))) return false;
    return { written: false, partial: true };
  } finally {
    // A close error cannot invalidate a successful write or restart a batch.
    try { fs.closeSync(fd); } catch {}
  }
}

function guardedAppend(dir, file, list, opts) {
  return appendWithRetry(dir, file, lock => {
    const check = opts.beforeWrite();
    if (!check || check.ok === false)
      return { written: false, aborted: true, reason: check?.reason };
    // Large settlements can encode one row at a time after validation.
    const result = writeGuarded(dir, file, lock, eventBytes(list, opts, buildEvent));
    // Record the outcome before unlocking. A receipt failure after append
    // must never replay the bytes on retry.
    try {
      if (result === true) opts.afterWrite?.();
      else if (result?.partial) opts.onPartial?.();
    } catch {}
    return result;
  }, true);
}

function appendChecked(records, options, access, append = directAppend) {
  const list = Array.isArray(records) ? records : [records];
  if (list.length === 0) return true;
  const opts = options || {};
  const isTestData = Boolean(opts.data);
  let dir;
  try {
    dir = retryDirectoryAccess(attempt => access && !attempt ? access(true) : guardDirectory(opts.data || defaultDataDir(), true));
  } catch {
    return false;
  }
  const wrote = append(dir, 'events.jsonl', list, opts);
  if (wrote !== true) return wrote;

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
  files: {
    guardDirectory: (dir, create) => guardDirectory(dir, create).path,
    directory: guardDirectory,
    prepareDirectory: dir => prepareDirectory(dir),
    retryDirectoryAccess,
    prepareToolHook,
    queueEntry: inParent('queueEntry'),
    readSmall: inParent('readSmall'),
    exclusive: inParent('exclusive'),
    removeOwned: inParent('removeOwned'),
    sameSnapshot,
    writePrivate: inParent('writePrivate'),
    writeAll,
  },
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
  encodeTurn,
  encodedTurn,
  buildEvent,
  trimEvents,
  appendEvents,
};
