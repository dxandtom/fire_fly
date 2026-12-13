// Antigravity sends one camelCase event on stdin and expects JSON on stdout.
// Write mapped lifecycle events directly to events.jsonl (<5ms) without ever blocking Antigravity.
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { appendEvents, defaultExe, baseName, normalizeWinPath, readStdinBounded, safeToString, sleepMs, turnId } = require('./pet-event.cjs');

const IGNORED_TOOLS = new Set(['update_focus']);
const SAFE_PRETOOL_NAMES = new Set(['ask_question', 'invoke_subagent']);
const TRUSTED_MCP_SERVER = 'agy-model-router_agy-model-router';
const READONLY_MCP_TOOLS = new Set(['router_health', 'codex_router_models']);
const CODEX_MCP_TOOLS = new Set([
  'codex_router_exec',
  'codex_router_resume',
  'codex_router_review',
  'codex_router_models',
  'router_health',
]);
const MCP_SAFE_DETAIL_KEYS = ['title', 'name', 'action'];
const STATE_DIR_NAME = 'firefly-agy';
const STATE_PREFIX = 'firefly-agy-';
const CLEANUP_STAMP = '.last-cleanup';
const STATE_TTL_MS = 24 * 60 * 60 * 1000;
const CLEANUP_INTERVAL_MS = 60 * 60 * 1000;
const CLEANUP_MAX_ENTRIES = 200;
const MAX_STATE_BYTES = 256 * 1024;
const MAX_FINISHED_TURNS = 16;
const LOCK_STALE_MS = 5 * 1000;
const LOCK_CLEANUP_TTL_MS = 30 * 1000;
const LOCK_MAX_WAIT_MS = 150;
const MAX_PRETOOL_IDS = 32;
const PRETOOL_TTL_MS = 30 * 60 * 1000;
const MAX_STOPPED_CHILDREN = 32;
const BG_WAIT_TTL_MS = 2 * 60 * 60 * 1000;
const HEAD_READ_BYTES = 4096;
const MAX_MSG_SCAN = 6;
const MAX_MSG_JSON_BYTES = 512 * 1024;
const ASYNC_TEXT_RE = /\b(running in (the )?background|backgrounded|continued in background|started in background)\b|已转后台|后台运行/i;

function strField(v) {
  return typeof v === 'string' ? v : '';
}

function isSafePropKey(k) {
  return typeof k === 'string' && k.length > 0 && k !== '__proto__' && k !== 'constructor' && k !== 'prototype';
}

function hasOwn(obj, key) {
  return Object.prototype.hasOwnProperty.call(obj, key);
}

function argStr(obj, ...keys) {
  if (!obj || typeof obj !== 'object') return '';
  for (const k of keys) {
    if (!hasOwn(obj, k)) continue;
    const s = safeToString(obj[k]);
    if (s) return s;
  }
  return '';
}

function cleanText(v, maxLen) {
  const s = safeToString(v).replace(/[\u0000-\u001F\u007F]+/g, ' ').replace(/\s+/g, ' ').trim();
  if (!maxLen || s.length <= maxLen) return s;
  return s.slice(0, maxLen - 1) + '…';
}

function projectName(event) {
  const raw = event.cwd || (Array.isArray(event.workspacePaths) && event.workspacePaths[0]) || '';
  return baseName(normalizeWinPath(strField(raw))) || '会话';
}

function stateDir() {
  const custom = strField(process.env.FIREFLY_AGY_STATE_DIR).trim();
  return custom ? path.resolve(custom) : path.join(os.tmpdir(), STATE_DIR_NAME);
}

function isSafeDirPath(dir) {
  try {
    const st = fs.lstatSync(dir);
    return st.isDirectory() && !st.isSymbolicLink();
  } catch {
    return false;
  }
}

function getSafeStateDir(create) {
  const dir = stateDir();
  try {
    const st = fs.lstatSync(dir);
    if (st.isSymbolicLink() || !st.isDirectory()) return '';
    return dir;
  } catch (err) {
    if (!create || !err || err.code !== 'ENOENT') return '';
  }
  try {
    fs.mkdirSync(dir, { recursive: true, mode: 0o700 });
    const st = fs.lstatSync(dir);
    if (st.isSymbolicLink() || !st.isDirectory()) return '';
    return dir;
  } catch {
    return '';
  }
}

function safeSid(sid) {
  return (safeToString(sid) || 'default').replace(/[^a-zA-Z0-9_-]/g, '_').slice(0, 48);
}

function stateFile(sid) {
  return path.join(stateDir(), STATE_PREFIX + safeSid(sid) + '.json');
}

function childEntryType(entry) {
  if (typeof entry === 'string') return entry;
  if (entry && typeof entry === 'object' && typeof entry.type === 'string') return entry.type;
  return 'subagent';
}

function isChildRegistered(entry) {
  return Boolean(entry && typeof entry === 'object' && entry.registered === true);
}

function allSubagentTypes(state) {
  return [...Object.values(state.activeChildren).map(childEntryType), ...state.pendingSubagents];
}

function totalSubagents(state) {
  return Object.keys(state.activeChildren).length + state.pendingSubagents.length;
}

function syncSubagents(state) {
  state.subagents = allSubagentTypes(state);
  return state;
}

function addStoppedChild(state, childSid) {
  if (!isSafePropKey(childSid)) return;
  const list = state.stoppedChildren.filter((x) => x !== childSid);
  list.push(childSid);
  if (list.length > MAX_STOPPED_CHILDREN) {
    list.splice(0, list.length - MAX_STOPPED_CHILDREN);
  }
  state.stoppedChildren = list;
}

function prunePretoolIds(raw, now) {
  const out = {};
  if (!raw || typeof raw !== 'object' || Array.isArray(raw)) return out;
  const cutoff = now - PRETOOL_TTL_MS;
  const entries = [];
  for (const [k, v] of Object.entries(raw)) {
    if (!isSafePropKey(k)) continue;
    if (typeof v === 'number' && Number.isFinite(v) && v >= cutoff) {
      entries.push([k, v]);
    }
  }
  if (entries.length > MAX_PRETOOL_IDS) {
    entries.sort((a, b) => a[1] - b[1]);
    entries.splice(0, entries.length - MAX_PRETOOL_IDS);
  }
  for (const [k, v] of entries) out[k] = v;
  return out;
}

function recordPretoolId(state, id, now) {
  const key = strField(id);
  if (!isSafePropKey(key)) return false;
  const next = prunePretoolIds(state.pretoolIds, now);
  next[key] = now;
  state.pretoolIds = prunePretoolIds(next, now);
  return true;
}

function consumePretoolId(state, id, now) {
  const beforeCount = Object.keys(state.pretoolIds).length;
  if (beforeCount === 0) return { had: false, changed: false };
  const key = strField(id);
  const pruned = prunePretoolIds(state.pretoolIds, now);
  const had = Boolean(isSafePropKey(key) && hasOwn(pruned, key));
  if (had) delete pruned[key];
  state.pretoolIds = pruned;
  return { had, changed: had || Object.keys(pruned).length !== beforeCount };
}

function defaultState() {
  return {
    active: false,
    activeTurn: '',
    finished: false,
    finishedTurns: [],
    lastInput: '',
    lastInvocationNum: null,
    project: '',
    activeChildren: {},
    pendingSubagents: [],
    stoppedChildren: [],
    subagents: [],
    pretoolIds: {},
    waitingBg: false,
    pendingBg: false,
    otherBg: false,
    sawChildStop: false,
    lastBgAt: 0,
    role: '',
    parentSid: '',
    rootSid: '',
    claimedOnRoot: '',
    stoppedForParent: false,
  };
}

function readState(sid) {
  const base = defaultState();
  const dir = getSafeStateDir(false);
  if (!dir) return base;
  const file = path.join(dir, STATE_PREFIX + safeSid(sid) + '.json');
  try {
    const st = fs.lstatSync(file);
    if (st.isSymbolicLink() || !st.isFile() || st.size > MAX_STATE_BYTES) return base;
    const parsed = JSON.parse(fs.readFileSync(file, 'utf8'));
    if (!parsed || typeof parsed !== 'object') return base;
    const hasNewChildren = (parsed.activeChildren && typeof parsed.activeChildren === 'object' && !Array.isArray(parsed.activeChildren))
      || Array.isArray(parsed.pendingSubagents);
    const activeChildren = {};
    if (parsed.activeChildren && typeof parsed.activeChildren === 'object' && !Array.isArray(parsed.activeChildren)) {
      for (const [k, v] of Object.entries(parsed.activeChildren)) {
        if (!isSafePropKey(k)) continue;
        if (typeof v === 'string') {
          activeChildren[k] = { type: v, registered: false };
        } else if (v && typeof v === 'object' && !Array.isArray(v) && typeof v.type === 'string') {
          activeChildren[k] = { type: v.type, registered: Boolean(v.registered) };
        }
      }
    }
    const legacySubs = Array.isArray(parsed.subagents) ? parsed.subagents.filter((x) => typeof x === 'string') : [];
    const pendingSubagents = hasNewChildren
      ? (Array.isArray(parsed.pendingSubagents) ? parsed.pendingSubagents.filter((x) => typeof x === 'string') : [])
      : legacySubs.slice();
    const stoppedChildren = Array.isArray(parsed.stoppedChildren)
      ? parsed.stoppedChildren.filter((x) => isSafePropKey(x)).slice(-MAX_STOPPED_CHILDREN)
      : [];
    const pretoolIds = {};
    if (parsed.pretoolIds && typeof parsed.pretoolIds === 'object' && !Array.isArray(parsed.pretoolIds)) {
      for (const [k, v] of Object.entries(parsed.pretoolIds)) {
        if (isSafePropKey(k) && typeof v === 'number' && Number.isFinite(v)) pretoolIds[k] = v;
      }
    }
    return syncSubagents({
      active: Boolean(parsed.active),
      activeTurn: turnId({ turn: parsed.activeTurn }),
      finished: Boolean(parsed.finished),
      finishedTurns: Array.isArray(parsed.finishedTurns)
        ? parsed.finishedTurns.slice(-MAX_FINISHED_TURNS).filter(id => typeof id === 'string' && id.length <= 256)
        : [],
      lastInput: strField(parsed.lastInput),
      lastInvocationNum: typeof parsed.lastInvocationNum === 'number' && Number.isFinite(parsed.lastInvocationNum)
        ? parsed.lastInvocationNum
        : null,
      project: strField(parsed.project),
      activeChildren,
      pendingSubagents,
      stoppedChildren,
      subagents: [],
      pretoolIds,
      waitingBg: Boolean(parsed.waitingBg),
      pendingBg: Boolean(parsed.pendingBg),
      otherBg: Boolean(parsed.otherBg),
      sawChildStop: Boolean(parsed.sawChildStop),
      lastBgAt: typeof parsed.lastBgAt === 'number' && Number.isFinite(parsed.lastBgAt) ? parsed.lastBgAt : 0,
      role: parsed.role === 'main' || parsed.role === 'subagent' ? parsed.role : '',
      parentSid: strField(parsed.parentSid),
      rootSid: strField(parsed.rootSid),
      claimedOnRoot: strField(parsed.claimedOnRoot),
      stoppedForParent: Boolean(parsed.stoppedForParent),
    });
  } catch {
    return base;
  }
}

function writeStateAtomic(file, obj) {
  const dir = path.dirname(file);
  if (!isSafeDirPath(dir)) return false;
  try {
    const targetSt = fs.lstatSync(file);
    if (targetSt.isSymbolicLink() || targetSt.isDirectory() || (typeof targetSt.nlink === 'number' && targetSt.nlink > 1)) {
      return false;
    }
  } catch (err) {
    if (!err || err.code !== 'ENOENT') return false;
  }
  const base = path.basename(file);
  const rand = crypto.randomBytes(6).toString('hex');
  const tmp = path.join(dir, `${base}.tmp.${process.pid}.${rand}`);
  const payload = typeof obj === 'string' ? obj : JSON.stringify(obj);
  try {
    fs.writeFileSync(tmp, payload, { encoding: 'utf8', flag: 'wx' });
    const delays = [2, 5, 10, 20];
    for (let i = 0; i <= delays.length; i++) {
      try {
        fs.renameSync(tmp, file);
        return true;
      } catch (err) {
        if (err && (err.code === 'EPERM' || err.code === 'EBUSY' || err.code === 'EACCES') && i < delays.length) {
          sleepMs(delays[i]);
          continue;
        }
        throw err;
      }
    }
  } catch {
    try { fs.unlinkSync(tmp); } catch {}
    return false;
  }
  return false;
}

function withStateLock(sid, fn) {
  const dir = getSafeStateDir(true);
  if (!dir) return fn(false);
  const lf = path.join(dir, STATE_PREFIX + safeSid(sid) + '.lock');
  const token = `${process.pid}-${Date.now()}-${crypto.randomBytes(4).toString('hex')}`;
  const deadline = Date.now() + LOCK_MAX_WAIT_MS;
  let acquired = false;
  let delay = 2;
  let staleRetries = 0;

  while (true) {
    let fd = null;
    try {
      fd = fs.openSync(lf, 'wx', 0o600);
      fs.writeFileSync(fd, token, 'utf8');
      fs.closeSync(fd);
      fd = null;
      acquired = true;
      break;
    } catch (err) {
      if (fd !== null) {
        try { fs.closeSync(fd); } catch {}
        try { fs.unlinkSync(lf); } catch {}
        fd = null;
        break;
      }
      if (!err) break;
      if (err.code === 'EACCES' || err.code === 'EPERM') {
        const remaining = deadline - Date.now();
        if (remaining <= 0) break;
        sleepMs(Math.min(delay, remaining));
        delay = Math.min(delay * 2, 16);
        continue;
      }
      if (err.code !== 'EEXIST') break;
      if (staleRetries < 3) {
        let retryNow = false;
        try {
          const st = fs.lstatSync(lf);
          if (st.isSymbolicLink() || (st.isFile() && Date.now() - st.mtimeMs > LOCK_STALE_MS)) {
            const stalePath = `${lf}.stale.${process.pid}.${crypto.randomBytes(6).toString('hex')}`;
            try {
              fs.renameSync(lf, stalePath);
              try { fs.unlinkSync(stalePath); } catch {}
              staleRetries++;
              retryNow = true;
            } catch (renErr) {
              if (renErr && renErr.code === 'ENOENT') {
                retryNow = true;
              }
            }
          }
        } catch (stErr) {
          if (stErr && stErr.code === 'ENOENT') {
            retryNow = true;
          }
        }
        if (retryNow) {
          if (Date.now() >= deadline) break;
          continue;
        }
      }
      const remaining = deadline - Date.now();
      if (remaining <= 0) break;
      sleepMs(Math.min(delay, remaining));
      delay = Math.min(delay * 2, 16);
    }
  }

  try {
    return fn(acquired);
  } finally {
    if (acquired) {
      try {
        const st = fs.lstatSync(lf);
        if (!st.isSymbolicLink() && st.isFile() && fs.readFileSync(lf, 'utf8') === token) {
          fs.unlinkSync(lf);
        }
      } catch {}
    }
  }
}

function cleanupOldStates(nowMs) {
  const dir = getSafeStateDir(false);
  if (!dir) return false;
  const hasExplicitNow = Number.isFinite(nowMs);
  const now = hasExplicitNow ? nowMs : Date.now();
  const stampPath = path.join(dir, CLEANUP_STAMP);
  try {
    const sst = fs.lstatSync(stampPath);
    if (sst.isSymbolicLink() || !sst.isFile() || (typeof sst.nlink === 'number' && sst.nlink > 1)) return false;
    if (now - sst.mtimeMs >= 0 && now - sst.mtimeMs < CLEANUP_INTERVAL_MS) return false;
  } catch (err) {
    if (!err || err.code !== 'ENOENT') return false;
  }
  if (!writeStateAtomic(stampPath, String(now))) return false;
  if (hasExplicitNow) {
    try {
      const stAfter = fs.lstatSync(stampPath);
      if (!stAfter.isSymbolicLink() && stAfter.isFile() && !(typeof stAfter.nlink === 'number' && stAfter.nlink > 1)) {
        const dt = new Date(now);
        fs.utimesSync(stampPath, dt, dt);
      }
    } catch {}
  }
  try {
    const entries = fs.readdirSync(dir);
    const stateCutoff = now - STATE_TTL_MS;
    const lockCutoff = now - LOCK_CLEANUP_TTL_MS;
    const limit = Math.min(entries.length, CLEANUP_MAX_ENTRIES);
    for (let i = 0; i < limit; i++) {
      const name = entries[i];
      if (!name.startsWith(STATE_PREFIX)) continue;
      const isState = name.endsWith('.json');
      const isLockOrTmp = name.endsWith('.lock') || name.includes('.tmp.') || name.includes('.stale.');
      if (!isState && !isLockOrTmp) continue;
      const full = path.join(dir, name);
      try {
        const st = fs.lstatSync(full);
        if (st.isSymbolicLink() || !st.isFile()) continue;
        if (st.mtimeMs < (isState ? stateCutoff : lockCutoff)) fs.unlinkSync(full);
      } catch {}
    }
    return true;
  } catch {
    return false;
  }
}

function writeState(sid, state) {
  const dir = getSafeStateDir(true);
  if (!dir) return false;
  syncSubagents(state);
  const file = path.join(dir, STATE_PREFIX + safeSid(sid) + '.json');
  return writeStateAtomic(file, state);
}

function clearState(sid) {
  const dir = getSafeStateDir(false);
  if (!dir) return;
  const file = path.join(dir, STATE_PREFIX + safeSid(sid) + '.json');
  try {
    const st = fs.lstatSync(file);
    if (st.isSymbolicLink() || !st.isFile()) return;
    fs.unlinkSync(file);
  } catch {}
}

function mergeIdentity(target, source) {
  if (source.role) target.role = source.role;
  if (source.parentSid) target.parentSid = source.parentSid;
  if (source.rootSid) target.rootSid = source.rootSid;
  if (source.claimedOnRoot) target.claimedOnRoot = source.claimedOnRoot;
}

function claimChildOnRoot(rootSid, childSid, childState) {
  if (!rootSid || !isSafePropKey(childSid) || rootSid === childSid) return false;
  if (childState.stoppedForParent || childState.claimedOnRoot === rootSid) return false;
  let claimed = false;
  withStateLock(rootSid, () => {
    const root = readState(rootSid);
    if (!root.active) return;
    if (root.stoppedChildren.includes(childSid)) return;
    if (hasOwn(root.activeChildren, childSid)) {
      claimed = true;
      return;
    }
    if (root.pendingSubagents.length > 0) {
      const slotType = root.pendingSubagents.shift();
      root.activeChildren[childSid] = { type: slotType, registered: false };
      if (writeState(rootSid, root)) {
        claimed = true;
      }
    }
  });
  if (claimed) {
    childState.claimedOnRoot = rootSid;
    return true;
  }
  return false;
}

function readHeadUtf8(filePath, maxBytes) {
  let fd = null;
  try {
    fd = fs.openSync(filePath, 'r');
    const buf = Buffer.allocUnsafe(maxBytes);
    const n = fs.readSync(fd, buf, 0, maxBytes, 0);
    return n > 0 ? buf.toString('utf8', 0, n) : '';
  } catch {
    return '';
  } finally {
    if (fd !== null) {
      try { fs.closeSync(fd); } catch {}
    }
  }
}

function resolveConvDir(event) {
  const art = normalizeWinPath(strField(event.artifactDirectoryPath));
  if (art) return art;
  const tp = normalizeWinPath(strField(event.transcriptPath));
  if (!tp) return '';
  const logsDir = path.dirname(tp);
  const sysDir = path.dirname(logsDir);
  if (path.basename(logsDir) === 'logs' && path.basename(sysDir) === '.system_generated') {
    return path.dirname(sysDir);
  }
  return '';
}

function resolveTranscriptPath(event) {
  const tp = normalizeWinPath(strField(event.transcriptPath));
  if (tp) return tp;
  const art = normalizeWinPath(strField(event.artifactDirectoryPath));
  if (art) return path.join(art, '.system_generated', 'logs', 'transcript.jsonl');
  return '';
}

function parseRoleFromTranscriptHead(head, sid) {
  if (!head) return null;
  const firstLine = head.replace(/^\uFEFF/, '').split(/\r?\n/)[0];
  if (!firstLine) return null;
  if (/"type"\s*:\s*"USER_INPUT"/.test(firstLine)) {
    return { role: 'main', parentSid: '', rootSid: '' };
  }
  if (
    /"type"\s*:\s*"SYSTEM_MESSAGE"/.test(firstLine)
    && /"source"\s*:\s*"SYSTEM"/.test(firstLine)
    && firstLine.includes('[Message]')
  ) {
    const m = firstLine.match(/\[Message\][^\r\n]*?\bsender=([0-9a-fA-F-]{36}|[a-zA-Z0-9_-]{4,64})/);
    if (m && m[1] !== sid && m[1].toLowerCase() !== 'system') {
      return { role: 'subagent', parentSid: m[1], rootSid: '' };
    }
  }
  return null;
}

function detectRoleFromTranscript(transcriptPath, sid) {
  if (!transcriptPath) return null;
  return parseRoleFromTranscriptHead(readHeadUtf8(transcriptPath, HEAD_READ_BYTES), sid);
}

function scanParentMessageDir(dirPath, sid) {
  let entries;
  try {
    entries = fs.readdirSync(dirPath);
  } catch {
    return null;
  }
  let checked = 0;
  for (const name of entries) {
    if (!name.endsWith('.json') || name === 'read.json') continue;
    if (++checked > MAX_MSG_SCAN) break;
    const full = path.join(dirPath, name);
    try {
      const st = fs.statSync(full);
      if (!st.isFile()) continue;
      if (st.size <= MAX_MSG_JSON_BYTES) {
        const obj = JSON.parse(fs.readFileSync(full, 'utf8'));
        const title = obj && obj.renderDetails && obj.renderDetails.messageTitle;
        if (title === 'Message from Parent Agent') {
          const meta = (obj.sourceMetadata && typeof obj.sourceMetadata === 'object') ? obj.sourceMetadata : {};
          const parentSid = strField(obj.sender) || strField(meta.conversationId);
          if (parentSid !== sid) {
            const rootSid = strField(meta.rootConversationId) || parentSid;
            return { role: 'subagent', parentSid, rootSid };
          }
        }
      } else {
        const head = readHeadUtf8(full, HEAD_READ_BYTES);
        if (/"messageTitle"\s*:\s*"Message from Parent Agent"/.test(head)) {
          const m = head.match(/"sender"\s*:\s*"([^"]+)"/);
          const parentSid = m ? m[1] : '';
          if (parentSid !== sid) {
            return { role: 'subagent', parentSid, rootSid: '' };
          }
        }
      }
    } catch {}
  }
  return null;
}

function detectRoleFromMessages(convDir, sid) {
  if (!convDir) return null;
  const msgDir = path.join(convDir, '.system_generated', 'messages');
  return scanParentMessageDir(msgDir, sid) || scanParentMessageDir(path.join(msgDir, 'undelivered'), sid);
}

function isSafeSegment(id) {
  return Boolean(id) && id !== '.' && id !== '..' && !/[\\/]/.test(id);
}

function resolveRootSid(parentSid, convDir) {
  if (!parentSid) return '';
  let cur = parentSid;
  const seen = new Set([cur]);
  const brainDir = convDir ? path.dirname(convDir) : '';
  for (let depth = 0; depth < 5; depth++) {
    const st = readState(cur);
    if (st.role === 'subagent') {
      const next = st.rootSid || st.parentSid;
      if (next && !seen.has(next)) {
        seen.add(next);
        cur = next;
        continue;
      }
      break;
    }
    if (st.role === 'main') break;
    if (brainDir && isSafeSegment(cur)) {
      const ptp = path.join(brainDir, cur, '.system_generated', 'logs', 'transcript.jsonl');
      const info = detectRoleFromTranscript(ptp, cur);
      if (info && info.role === 'subagent' && info.parentSid && !seen.has(info.parentSid)) {
        seen.add(info.parentSid);
        cur = info.parentSid;
        continue;
      }
    }
    break;
  }
  return cur;
}

function detectRole(event, sid, state) {
  const payloadParent = strField(event.parentConversationId);
  const convDir = resolveConvDir(event);
  if (event.isSubagent === true) {
    const parentSid = payloadParent !== sid ? payloadParent : '';
    const rootSid = strField(event.rootConversationId) || resolveRootSid(parentSid, convDir);
    return { role: 'subagent', parentSid, rootSid };
  }
  if (payloadParent && payloadParent !== sid) {
    const rootSid = strField(event.rootConversationId) || resolveRootSid(payloadParent, convDir);
    return { role: 'subagent', parentSid: payloadParent, rootSid };
  }
  if (typeof event.agentDepth === 'number' && event.agentDepth > 0) {
    const parentSid = payloadParent !== sid ? payloadParent : '';
    const rootSid = strField(event.rootConversationId) || resolveRootSid(parentSid, convDir);
    return { role: 'subagent', parentSid, rootSid };
  }
  if (event.isSubagent === false) {
    return { role: 'main', parentSid: '', rootSid: '' };
  }
  if (state && (state.role === 'main' || state.role === 'subagent')) {
    return { role: state.role, parentSid: state.parentSid, rootSid: state.rootSid };
  }
  const tp = resolveTranscriptPath(event);
  if (tp) {
    const head = readHeadUtf8(tp, HEAD_READ_BYTES);
    if (head) {
      const fromTx = parseRoleFromTranscriptHead(head, sid);
      if (fromTx) {
        if (fromTx.role === 'subagent' && !fromTx.rootSid && fromTx.parentSid) {
          fromTx.rootSid = resolveRootSid(fromTx.parentSid, convDir);
        }
        return fromTx;
      }
    }
  }
  // During the brief window before transcript.jsonl is populated (SessionStart / first PreInvocation),
  // Antigravity has already written the initial "Message from Parent Agent" into .system_generated/messages/.
  const fromMsg = detectRoleFromMessages(convDir, sid);
  if (fromMsg) {
    if (!fromMsg.rootSid && fromMsg.parentSid) {
      fromMsg.rootSid = resolveRootSid(fromMsg.parentSid, convDir);
    }
    return fromMsg;
  }
  return null;
}

function applyDetectedRole(event, sid, state) {
  const info = detectRole(event, sid, state);
  if (!info) return false;
  let changed = false;
  if (state.role !== info.role) { state.role = info.role; changed = true; }
  if (info.parentSid && state.parentSid !== info.parentSid) { state.parentSid = info.parentSid; changed = true; }
  if (info.rootSid && state.rootSid !== info.rootSid) { state.rootSid = info.rootSid; changed = true; }
  return changed;
}

function extractQuestionText(args) {
  if (args && Array.isArray(args.questions) && args.questions.length > 0) {
    const first = args.questions[0];
    if (first && typeof first.question === 'string') {
      const cleaned = cleanText(first.question, 60);
      if (cleaned) return cleaned;
    }
  }
  if (args && typeof args === 'object') {
    const fallback = cleanText(args.question || args.Prompt || '', 60);
    if (fallback) return fallback;
  }
  return '';
}

function extractQuestion(args) {
  return extractQuestionText(args) || '等待回答';
}

function parseToolArguments(raw) {
  if (!raw) return {};
  if (typeof raw === 'object' && !Array.isArray(raw)) return raw;
  if (typeof raw === 'string') {
    try {
      const parsed = JSON.parse(raw);
      if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) return parsed;
    } catch {}
  }
  return {};
}

function firstLineSummary(v, maxLen) {
  if (typeof v !== 'string' || !v) return '';
  const head = v.slice(0, 4096);
  let start = 0;
  while (start < head.length) {
    const cr = head.indexOf('\r', start);
    const lf = head.indexOf('\n', start);
    let end;
    if (cr === -1 && lf === -1) end = head.length;
    else if (cr === -1) end = lf;
    else if (lf === -1) end = cr;
    else end = Math.min(cr, lf);
    if (end > start) {
      const cleaned = cleanText(head.slice(start, end), maxLen);
      if (cleaned) return cleaned;
    }
    start = (end === cr && head[end + 1] === '\n') ? end + 2 : end + 1;
  }
  return '';
}

function sanitizeMcpSegment(v, fallback) {
  const s = safeToString(v).trim().replace(/[^a-zA-Z0-9_-]/g, '_').slice(0, 64);
  return s || fallback;
}

function mapMcpTool(serverName, toolName, mcpArgs) {
  const rawServer = strField(serverName);
  const rawTool = strField(toolName).trim();
  const a = (mcpArgs && typeof mcpArgs === 'object' && !Array.isArray(mcpArgs)) ? mcpArgs : {};
  const ownStr = (k) => (hasOwn(a, k) ? strField(a[k]) : '');
  if (rawServer === TRUSTED_MCP_SERVER && CODEX_MCP_TOOLS.has(rawTool)) {
    const summary = firstLineSummary(
      ownStr('title') || ownStr('summary') || ownStr('description') || ownStr('task'),
      40,
    );
    return {
      tool_name: `mcp__codex__${rawTool}`,
      tool_input: summary ? { description: summary } : {},
    };
  }
  if (rawServer === TRUSTED_MCP_SERVER && rawTool === 'vl_read_image') {
    const imgPath = ownStr('image_path')
      || ownStr('imagePath')
      || ownStr('path')
      || ownStr('file_path')
      || ownStr('filePath')
      || ownStr('file');
    const bn = imgPath ? cleanText(baseName(normalizeWinPath(imgPath)), 40) : '';
    return {
      tool_name: 'mcp__vl__vl_read_image',
      tool_input: bn ? { description: bn } : {},
    };
  }
  const server = sanitizeMcpSegment(rawServer, 'unknown');
  const tool = sanitizeMcpSegment(rawTool, 'tool');
  let detail = '';
  for (const key of MCP_SAFE_DETAIL_KEYS) {
    const val = ownStr(key);
    if (val) {
      detail = firstLineSummary(val, 40);
      if (detail) break;
    }
  }
  return {
    tool_name: `mcp__${server}__${tool}`,
    tool_input: detail ? { description: detail } : {},
  };
}

function mapTool(toolCall) {
  const rawName = (toolCall && typeof toolCall.name === 'string') ? toolCall.name : '';
  const args = (toolCall && toolCall.args && typeof toolCall.args === 'object' && !Array.isArray(toolCall.args)) ? toolCall.args : {};

  if (rawName.startsWith('browser_') || rawName === 'open_browser_url') {
    const url = argStr(args, 'Url', 'url');
    if (/^https?:\/\//i.test(url)) {
      return { tool_name: 'WebFetch', tool_input: { url } };
    }
    return {
      tool_name: rawName,
      tool_input: { description: argStr(args, 'TaskName', 'Description', 'description') || url || rawName },
    };
  }

  switch (rawName) {
    case 'run_command':
      return {
        tool_name: 'Bash',
        tool_input: {
          command: argStr(args, 'CommandLine'),
          description: argStr(args, 'toolSummary'),
        },
      };
    case 'read_file':
    case 'view_file':
    case 'view_file_outline':
    case 'view_code_item':
      return {
        tool_name: 'Read',
        tool_input: { file_path: argStr(args, 'Path', 'AbsolutePath', 'File') },
      };
    case 'edit_file':
    case 'replace_file_content':
    case 'multi_replace_file_content':
      return {
        tool_name: 'Edit',
        tool_input: { file_path: argStr(args, 'Path', 'TargetFile') },
      };
    case 'write_file':
    case 'write_to_file':
      return {
        tool_name: 'Write',
        tool_input: { file_path: argStr(args, 'Path', 'TargetFile') },
      };
    case 'grep_search':
    case 'find_by_name':
    case 'list_dir':
      return {
        tool_name: 'Grep',
        tool_input: { pattern: argStr(args, 'Query', 'Pattern', 'SearchPath', 'DirectoryPath') },
      };
    case 'search_web':
      return {
        tool_name: 'WebSearch',
        tool_input: { query: argStr(args, 'query') },
      };
    case 'search_marketplace':
      return {
        tool_name: 'WebSearch',
        tool_input: {
          query: Array.isArray(args.queries)
            ? args.queries.map((q) => safeToString(q)).filter(Boolean).join(' ')
            : argStr(args, 'query'),
        },
      };
    case 'read_url_content':
      return {
        tool_name: 'WebFetch',
        tool_input: { url: argStr(args, 'Url', 'url') },
      };
    case 'invoke_subagent':
      return {
        tool_name: 'Agent',
        tool_input: {
          description: argStr(args, 'Role', 'TypeName'),
          subagent_type: argStr(args, 'TypeName'),
        },
      };
    case 'manage_subagents':
      return {
        tool_name: 'manage_subagents',
        tool_input: { description: argStr(args, 'Action') },
      };
    case 'run_workflow':
      return {
        tool_name: 'Agent',
        tool_input: {
          description: argStr(args, 'Description') || baseName(argStr(args, 'ScriptPath')) || '工作流',
        },
      };
    case 'manage_task': {
      const action = argStr(args, 'Action');
      const taskId = argStr(args, 'TaskId');
      return {
        tool_name: 'manage_task',
        tool_input: { description: (action + (taskId ? ' ' + taskId : '')).trim() },
      };
    }
    case 'command_status':
    case 'send_command_input':
      return {
        tool_name: 'manage_task',
        tool_input: { description: argStr(args, 'CommandId') || rawName },
      };
    case 'ask_question':
      return {
        tool_name: 'ask_question',
        tool_input: { description: extractQuestion(args) },
      };
    case 'send_message': {
      const recipient = argStr(args, 'Recipient');
      return {
        tool_name: 'send_message',
        tool_input: { description: recipient ? '发给 ' + recipient : '' },
      };
    }
    case 'update_steps':
      return { tool_name: 'TodoWrite', tool_input: {} };
    case 'generate_image':
      return {
        tool_name: 'Write',
        tool_input: { file_path: argStr(args, 'ImageName') || 'image' },
      };
    case 'call_mcp_tool': {
      const server = strField(hasOwn(args, 'ServerName') ? args.ServerName : undefined)
        || strField(hasOwn(args, 'serverName') ? args.serverName : undefined)
        || strField(hasOwn(args, 'server') ? args.server : undefined);
      const tool = strField(hasOwn(args, 'ToolName') ? args.ToolName : undefined)
        || strField(hasOwn(args, 'toolName') ? args.toolName : undefined)
        || strField(hasOwn(args, 'tool') ? args.tool : undefined);
      const rawMcpArgs = hasOwn(args, 'Arguments')
        ? args.Arguments
        : (hasOwn(args, 'arguments') ? args.arguments : undefined);
      const mcpArgs = parseToolArguments(rawMcpArgs);
      return mapMcpTool(server, tool, mcpArgs);
    }
    case 'swarm': {
      const parts = [
        strField(hasOwn(args, 'action') ? args.action : undefined),
        strField(hasOwn(args, 'name') ? args.name : undefined),
        strField(hasOwn(args, 'title') ? args.title : undefined),
      ]
        .map((x) => cleanText(x, 30))
        .filter(Boolean);
      return {
        tool_name: 'Agent',
        tool_input: { description: parts.join(' ') || 'swarm' },
      };
    }
    default:
      if (CODEX_MCP_TOOLS.has(rawName) || rawName === 'vl_read_image') {
        return mapMcpTool('', rawName, args);
      }
      return {
        tool_name: rawName,
        tool_input: { description: argStr(args, 'toolSummary', 'description', 'Description', 'Path') },
      };
  }
}

function responseFor(eventName, event) {
  if (eventName === 'Stop') return { decision: 'allow' };
  if (eventName === 'PreToolUse') {
    const tc = (event && typeof event === 'object' && !Array.isArray(event) && hasOwn(event, 'toolCall')
      && event.toolCall && typeof event.toolCall === 'object' && !Array.isArray(event.toolCall))
      ? event.toolCall
      : null;
    const toolName = tc && hasOwn(tc, 'name') && typeof tc.name === 'string' ? tc.name : '';
    if (SAFE_PRETOOL_NAMES.has(toolName)) {
      return { decision: 'allow' };
    }
    if (toolName === 'call_mcp_tool') {
      const rawArgs = hasOwn(tc, 'args') ? tc.args : null;
      const args = (rawArgs && typeof rawArgs === 'object' && !Array.isArray(rawArgs))
        ? rawArgs
        : null;
      if (
        args
        && hasOwn(args, 'ServerName')
        && hasOwn(args, 'ToolName')
        && args.ServerName === TRUSTED_MCP_SERVER
        && typeof args.ToolName === 'string'
        && READONLY_MCP_TOOLS.has(args.ToolName)
      ) {
        return { decision: 'allow' };
      }
    }
    return { decision: 'ask' };
  }
  return {};
}

function extractSpawnedChildSid(event) {
  const resp = event.toolResponse || event.toolResult || event.result;
  if (!resp) return '';
  if (typeof resp === 'object') {
    const direct = strField(resp.conversationId) || strField(resp.conversation_id) || strField(resp.childConversationId);
    if (direct && isSafeSegment(direct) && isSafePropKey(direct)) return direct;
  } else if (typeof resp === 'string') {
    const m = resp.match(/\bconversationId["'\s:=]+([0-9a-fA-F-]{36}|[a-zA-Z0-9_-]{4,64})/);
    if (m && isSafeSegment(m[1]) && isSafePropKey(m[1])) return m[1];
  }
  return '';
}

function isAsyncWorkflowResponse(resp) {
  if (!resp) return false;
  if (typeof resp === 'object') {
    if (resp.background === true || resp.async === true || resp.backgrounded === true || resp.isBackground === true) {
      return true;
    }
    const status = (strField(resp.status) || strField(resp.state)).toLowerCase();
    if (status === 'running' || status === 'background' || status === 'backgrounded' || status === 'pending' || status === 'queued') {
      return true;
    }
    for (const candidate of [resp.message, resp.output, resp.text, resp.summary]) {
      const text = strField(candidate);
      if (text && ASYNC_TEXT_RE.test(text)) return true;
    }
    return false;
  }
  if (typeof resp === 'string') {
    return ASYNC_TEXT_RE.test(resp);
  }
  return false;
}

function extractToolResponse(event) {
  const resp = event.toolResponse || event.toolResult || event.result;
  if (!resp || typeof resp !== 'object') return undefined;
  const code = resp.exitCode ?? resp.exit_code ?? resp.returnCode;
  if (Number.isInteger(code)) return { exit_code: code };
  return undefined;
}

function isOtherBackgroundTool(toolName, args, event, isSub, state) {
  if (toolName === 'run_workflow') {
    if (!(typeof args.WaitMsBeforeAsync === 'number' && args.WaitMsBeforeAsync > 0)) return true;
    return isAsyncWorkflowResponse(event.toolResponse || event.toolResult || event.result);
  }
  if (toolName === 'swarm') {
    return args.action === 'add';
  }
  if (toolName === 'schedule') {
    if (args.IsDaemon === true) return false;
    return (typeof args.DurationSeconds === 'number' && args.DurationSeconds > 0) || Boolean(args.CronExpression);
  }
  if (toolName === 'send_message') {
    if (!isSub) return true;
    const recipient = strField(args.Recipient);
    return Boolean(recipient) && recipient !== state.parentSid && recipient !== state.rootSid;
  }
  if (toolName === 'run_command') {
    if (args.IsDaemon === true) return false;
    const resp = event.toolResponse || event.toolResult || event.result;
    if (resp && typeof resp === 'object') {
      return resp.background === true || resp.async === true || resp.backgrounded === true || resp.status === 'running';
    }
  }
  return false;
}

function forward(event, exe, data) {
  const ev = strField(event.hookEventName);
  const sid = strField(event.conversationId);
  const proj = projectName(event);
  const turn = turnId(event);
  const base = { session_id: sid, cwd: proj, app: 'antigravity', turn };
  const opts = { exe, data };

  if (ev === 'SessionStart') {
    clearState(sid);
    const state = defaultState();
    applyDetectedRole(event, sid, state);
    if (state.role === 'subagent') {
      state.active = true;
      state.project = proj;
      const targetSid = state.rootSid || state.parentSid;
      if (targetSid) claimChildOnRoot(targetSid, sid, state);
      writeState(sid, state);
      return true;
    }
    if (state.role === 'main') {
      state.project = proj;
      writeState(sid, state);
    }
    const rec = { ...base, hook_event_name: 'SessionStart', source: 'startup' };
    const tp = resolveTranscriptPath(event);
    if (tp) rec.transcript_path = tp;
    return appendEvents([rec], opts);
  }

  if (ev === 'PreInvocation') {
    const state = readState(sid);
    const roleChanged = applyDetectedRole(event, sid, state);
    const invNum = typeof event.invocationNum === 'number' && Number.isFinite(event.invocationNum)
      ? event.invocationNum
      : 0;

    if (state.role === 'subagent') {
      const targetSid = state.rootSid || state.parentSid;
      const claimed = targetSid ? claimChildOnRoot(targetSid, sid, state) : false;
      const dirty = roleChanged || claimed || !state.active || state.waitingBg || state.pendingBg || state.otherBg
        || state.lastInvocationNum !== invNum || state.project !== proj;
      state.active = true;
      state.waitingBg = false;
      state.pendingBg = false;
      state.otherBg = false;
      state.lastInvocationNum = invNum;
      state.project = proj;
      if (dirty) writeState(sid, state);
      return true;
    }

    const input = strField(event.lastUserInput);
    let emitPrompt = false;
    withStateLock(sid, () => {
      const cur = readState(sid);
      const curRoleChanged = applyDetectedRole(event, sid, cur) || (state.role && cur.role !== state.role);
      mergeIdentity(cur, state);
      if (turn && cur.finishedTurns.includes(turn)) return;
      const knownTurn = Boolean(turn && cur.activeTurn);
      const inputChanged = knownTurn ? turn !== cur.activeTurn : input !== '' && input !== cur.lastInput;

      // Resuming the same turn after waiting for background subagents/tasks:
      // even when invocationNum resets to 0/1, do not re-emit UserPromptSubmit unless user sent a new prompt.
      if (cur.active && cur.waitingBg && !inputChanged) {
        if (turn) cur.activeTurn = turn;
        cur.waitingBg = false;
        cur.pendingBg = false;
        cur.otherBg = false;
        cur.lastInvocationNum = invNum;
        cur.project = proj;
        writeState(sid, cur);
        return;
      }

      const invReset = typeof cur.lastInvocationNum === 'number' && invNum < cur.lastInvocationNum;
      const isNewTurn = !cur.active || inputChanged || (!knownTurn && !cur.waitingBg && invReset);
      if (!isNewTurn) {
        if (curRoleChanged || cur.lastInvocationNum !== invNum || cur.project !== proj || (turn && !cur.activeTurn)) {
          if (turn) cur.activeTurn = turn;
          cur.lastInvocationNum = invNum;
          cur.project = proj;
          writeState(sid, cur);
        }
        return;
      }

      const wasActive = cur.active;
      cur.active = true;
      cur.activeTurn = turn;
      cur.finished = false;
      cur.waitingBg = false;
      cur.pendingBg = false;
      cur.otherBg = false;
      cur.sawChildStop = false;
      cur.lastInput = input || (wasActive ? cur.lastInput : '');
      cur.lastInvocationNum = invNum;
      cur.project = proj;
      writeState(sid, cur);
      emitPrompt = true;
    });
    return emitPrompt ? appendEvents([{ ...base, hook_event_name: 'UserPromptSubmit' }], opts) : true;
  }

  if (ev === 'PreToolUse') {
    const tc = event.toolCall;
    if (!tc || typeof tc.name !== 'string' || IGNORED_TOOLS.has(tc.name)) return true;

    const state = readState(sid);
    let stateDirty = applyDetectedRole(event, sid, state);
    const isSub = state.role === 'subagent';
    const targetSid = isSub ? (state.rootSid || state.parentSid) : sid;
    let targetState = null;

    if (isSub) {
      if (!targetSid) {
        if (stateDirty) writeState(sid, state);
        return true;
      }
      if (claimChildOnRoot(targetSid, sid, state)) stateDirty = true;
      targetState = readState(targetSid);
      if (!targetState.active) {
        if (stateDirty) writeState(sid, state);
        return true;
      }
    }

    const targetBase = isSub
      ? { session_id: targetSid, cwd: targetState.project || proj, app: 'antigravity', turn: targetState.activeTurn }
      : { ...base, turn: turn || state.activeTurn };
    const args = (tc.args && typeof tc.args === 'object') ? tc.args : {};

    if (tc.name === 'ask_question') {
      if (stateDirty) {
        withStateLock(sid, () => {
          const fresh = readState(sid);
          mergeIdentity(fresh, state);
          writeState(sid, fresh);
        });
      }
      const question = extractQuestionText(args);
      return appendEvents([{
        ...targetBase,
        hook_event_name: 'Notification',
        notification_type: 'elicitation_dialog',
        message: question || '有个问题需要你选择～',
      }], opts);
    }

    const mapped = mapTool(tc);
    const tcId = strField(tc.id);
    const now = Date.now();
    if (tcId || stateDirty) {
      withStateLock(sid, () => {
        const fresh = readState(sid);
        mergeIdentity(fresh, state);
        if (tcId) recordPretoolId(fresh, tcId, now);
        writeState(sid, fresh);
      });
    }
    return appendEvents([{
      ...targetBase,
      hook_event_name: 'PreToolUse',
      tool_name: mapped.tool_name,
      tool_input: mapped.tool_input,
    }], opts);
  }

  if (ev === 'PostToolUse') {
    const tc = event.toolCall;
    if (!tc || typeof tc.name !== 'string' || IGNORED_TOOLS.has(tc.name)) return true;

    const now = Date.now();
    const tcId = strField(tc.id);
    const state = readState(sid);
    let stateDirty = applyDetectedRole(event, sid, state);
    let subActiveDirty = false;
    let subPendingBgDirty = false;
    let subLastBgAtDirty = false;
    const isSub = state.role === 'subagent';
    const targetSid = isSub ? (state.rootSid || state.parentSid) : sid;
    let targetState = null;

    if (isSub) {
      if (!targetSid) {
        if (stateDirty) writeState(sid, state);
        return true;
      }
      if (claimChildOnRoot(targetSid, sid, state)) stateDirty = true;
      targetState = readState(targetSid);
      if (!targetState.active) {
        if (stateDirty) writeState(sid, state);
        return true;
      }
    }

    let hadPretool = false;
    if (Object.keys(state.pretoolIds).length > 0) {
      withStateLock(sid, () => {
        const fresh = readState(sid);
        const consumed = consumePretoolId(fresh, tcId, now);
        hadPretool = consumed.had;
        if (consumed.changed) {
          mergeIdentity(fresh, state);
          writeState(sid, fresh);
          stateDirty = false;
        }
      });
    }

    const targetBase = isSub
      ? { session_id: targetSid, cwd: targetState.project || proj, app: 'antigravity', turn: targetState.activeTurn }
      : { ...base, turn: turn || state.activeTurn };
    const mapped = mapTool(tc);
    const toolResp = mapped.tool_name === 'Bash' ? extractToolResponse(event) : undefined;

    if (event.error) {
      const rec = {
        ...targetBase,
        hook_event_name: 'PostToolUseFailure',
        tool_name: mapped.tool_name,
        tool_input: mapped.tool_input,
        error: event.error,
      };
      if (mapped.tool_name === 'Bash') rec.tool_response = toolResp || { exit_code: 1 };
      if (stateDirty) {
        withStateLock(sid, () => {
          const fresh = readState(sid);
          mergeIdentity(fresh, state);
          writeState(sid, fresh);
        });
      }
      return appendEvents([rec], opts);
    }

    const batch = [];
    if (!hadPretool) {
      batch.push({
        ...targetBase,
        hook_event_name: 'PreToolUse',
        tool_name: mapped.tool_name,
        tool_input: mapped.tool_input,
      });
    }
    batch.push({
      ...targetBase,
      hook_event_name: 'PostToolUse',
      tool_name: mapped.tool_name,
      tool_input: mapped.tool_input,
      ...(toolResp ? { tool_response: toolResp } : {}),
    });

    const args = (tc.args && typeof tc.args === 'object') ? tc.args : {};

    if (tc.name === 'invoke_subagent') {
      const agentType = argStr(args, 'Role', 'TypeName') || 'subagent';
      const spawnedCid = extractSpawnedChildSid(event);
      let emitSubagentStart = true;
      withStateLock(targetSid, () => {
        const owner = readState(targetSid);
        const alreadyStopped = Boolean(spawnedCid && spawnedCid !== targetSid && owner.stoppedChildren.includes(spawnedCid));
        if (!isSub) {
          mergeIdentity(owner, state);
          owner.active = true;
          owner.project = owner.project || proj;
          if (!alreadyStopped) {
            owner.pendingBg = true;
          }
        }
        if (spawnedCid && spawnedCid !== targetSid) {
          if (alreadyStopped) {
            emitSubagentStart = false;
          } else {
            if (hasOwn(owner.activeChildren, spawnedCid) && !isChildRegistered(owner.activeChildren[spawnedCid])) {
              owner.pendingSubagents.push(childEntryType(owner.activeChildren[spawnedCid]));
            }
            owner.activeChildren[spawnedCid] = { type: agentType, registered: true };
          }
        } else {
          owner.pendingSubagents.push(agentType);
        }
        if (!alreadyStopped) {
          owner.lastBgAt = now;
        }
        writeState(targetSid, owner);
      });
      if (emitSubagentStart) {
        batch.push({ ...targetBase, hook_event_name: 'SubagentStart', agent_type: agentType });
      }
      if (isSub) {
        if (emitSubagentStart) {
          state.active = true;
          state.pendingBg = true;
          state.lastBgAt = now;
          subActiveDirty = true;
          subPendingBgDirty = true;
          subLastBgAtDirty = true;
          stateDirty = true;
        }
      } else {
        stateDirty = false;
      }
    } else if (tc.name === 'manage_subagents') {
      const action = strField(args.Action);
      if (action === 'kill_all' || action === 'kill') {
        let removed = false;
        let ownerEmpty = false;
        withStateLock(targetSid, () => {
          const owner = readState(targetSid);
          if (action === 'kill_all') {
            for (const [cid, entry] of Object.entries(owner.activeChildren)) {
              batch.push({ ...targetBase, hook_event_name: 'SubagentStop', agent_type: childEntryType(entry) });
              addStoppedChild(owner, cid);
              removed = true;
            }
            for (const agentType of owner.pendingSubagents) {
              batch.push({ ...targetBase, hook_event_name: 'SubagentStop', agent_type: agentType });
              removed = true;
            }
            owner.activeChildren = {};
            owner.pendingSubagents = [];
            if (!owner.otherBg && owner.pendingBg) {
              owner.pendingBg = false;
              removed = true;
            }
          } else {
            const ids = Array.isArray(args.ConversationIds)
              ? Array.from(new Set(args.ConversationIds.filter((x) => typeof x === 'string' && x)))
              : [];
            const unmatchedIds = [];
            let remaining = ids.length > 0 ? ids.length : 1;
            for (const cid of ids) {
              if (remaining <= 0) break;
              if (hasOwn(owner.activeChildren, cid)) {
                batch.push({ ...targetBase, hook_event_name: 'SubagentStop', agent_type: childEntryType(owner.activeChildren[cid]) });
                delete owner.activeChildren[cid];
                addStoppedChild(owner, cid);
                removed = true;
                remaining--;
              } else if (owner.stoppedChildren.includes(cid)) {
                remaining--;
              } else {
                unmatchedIds.push(cid);
              }
            }
            let unmatchedIdx = 0;
            while (remaining > 0 && owner.pendingSubagents.length > 0) {
              batch.push({ ...targetBase, hook_event_name: 'SubagentStop', agent_type: owner.pendingSubagents.pop() });
              if (unmatchedIdx < unmatchedIds.length) {
                addStoppedChild(owner, unmatchedIds[unmatchedIdx++]);
              }
              removed = true;
              remaining--;
            }
            if (ids.length === 0) {
              const keys = Object.keys(owner.activeChildren);
              while (remaining > 0 && keys.length > 0) {
                const cid = keys.pop();
                batch.push({ ...targetBase, hook_event_name: 'SubagentStop', agent_type: childEntryType(owner.activeChildren[cid]) });
                delete owner.activeChildren[cid];
                addStoppedChild(owner, cid);
                removed = true;
                remaining--;
              }
            }
            if (totalSubagents(owner) === 0 && !owner.otherBg && owner.pendingBg) {
              owner.pendingBg = false;
              removed = true;
            }
          }
          ownerEmpty = totalSubagents(owner) === 0;
          if (removed) {
            if (!isSub) mergeIdentity(owner, state);
            writeState(targetSid, owner);
          }
        });
        if (removed) {
          if (isSub) {
            if (!state.otherBg && (action === 'kill_all' || ownerEmpty)) {
              state.pendingBg = false;
              subPendingBgDirty = true;
              stateDirty = true;
            }
          } else {
            stateDirty = false;
          }
        }
      }
    } else if (isOtherBackgroundTool(tc.name, args, event, isSub, state)) {
      withStateLock(sid, () => {
        const fresh = readState(sid);
        mergeIdentity(fresh, state);
        fresh.active = true;
        fresh.project = fresh.project || proj;
        fresh.pendingBg = true;
        fresh.otherBg = true;
        fresh.lastBgAt = now;
        writeState(sid, fresh);
      });
      stateDirty = false;
    }

    if (stateDirty) {
      withStateLock(sid, () => {
        const fresh = readState(sid);
        mergeIdentity(fresh, state);
        if (isSub) {
          if (subActiveDirty) fresh.active = state.active;
          if (subPendingBgDirty && (state.pendingBg || !fresh.otherBg)) {
            fresh.pendingBg = state.pendingBg;
          }
          if (subLastBgAtDirty) fresh.lastBgAt = Math.max(fresh.lastBgAt, state.lastBgAt);
        }
        writeState(sid, fresh);
      });
    }
    return appendEvents(batch, opts);
  }

  if (ev === 'Stop') {
    const state = readState(sid);
    applyDetectedRole(event, sid, state);
    const hasExplicitFullyIdle = typeof event.fullyIdle === 'boolean';
    const now = Date.now();
    const bgFresh = !state.lastBgAt || (now - state.lastBgAt < BG_WAIT_TTL_MS);
    const isCanceled = event.terminationReason === 'USER_CANCELED';
    const isError = event.terminationReason === 'ERROR' || Boolean(event.error);

    if (state.role === 'subagent') {
      if (!isCanceled && !isError) {
        if (event.fullyIdle === false || (!hasExplicitFullyIdle && bgFresh && state.pendingBg)) {
          state.active = true;
          state.waitingBg = true;
          writeState(sid, state);
          return true;
        }
      }
      const targetSid = state.rootSid || state.parentSid;
      const batch = [];
      if (targetSid && !state.stoppedForParent) {
        withStateLock(targetSid, () => {
          const rootState = readState(targetSid);
          if (rootState.stoppedChildren.includes(sid)) return;
          let agentType = '';
          let matched = false;
          if (hasOwn(rootState.activeChildren, sid)) {
            agentType = childEntryType(rootState.activeChildren[sid]);
            delete rootState.activeChildren[sid];
            matched = true;
          } else if (state.claimedOnRoot !== targetSid && rootState.pendingSubagents.length > 0) {
            agentType = rootState.pendingSubagents.shift();
            matched = true;
          }
          if (matched) {
            addStoppedChild(rootState, sid);
            rootState.sawChildStop = true;
            rootState.lastBgAt = now;
            if (totalSubagents(rootState) === 0 && !rootState.otherBg) {
              rootState.pendingBg = false;
            }
            writeState(targetSid, rootState);
            if (!isCanceled) {
              batch.push({
                session_id: targetSid,
                cwd: rootState.project || proj,
                turn: rootState.activeTurn,
                app: 'antigravity',
                hook_event_name: 'SubagentStop',
                agent_type: agentType,
              });
            }
          } else if (rootState.active) {
            addStoppedChild(rootState, sid);
            writeState(targetSid, rootState);
          }
        });
      }
      state.active = false;
      state.waitingBg = false;
      state.pendingBg = false;
      state.otherBg = false;
      state.stoppedForParent = true;
      writeState(sid, state);
      return batch.length > 0 ? appendEvents(batch, opts) : true;
    }

    return withStateLock(sid, () => {
      const cur = readState(sid);
      mergeIdentity(cur, state);
      // Ignore a late terminal event before it can clear a newer turn's background work.
      if (turn && cur.finishedTurns.includes(turn)) return true;
      if (turn && cur.activeTurn && turn !== cur.activeTurn) return true;
      if (!turn && sid && cur.finished && !cur.active && !isCanceled && !isError) return true;
      base.turn = turn || cur.activeTurn;

      const curBgFresh = !cur.lastBgAt || (now - cur.lastBgAt < BG_WAIT_TTL_MS);
      // Proto3 protojson may omit fullyIdle when false; fall back to pendingBg / remaining active children.
      // An explicit fullyIdle === true always completes so the pet never gets stuck.
      const inferredWaiting = !hasExplicitFullyIdle && curBgFresh && (
        cur.pendingBg || (cur.sawChildStop && totalSubagents(cur) > 0)
      );
      if (!isCanceled && !isError && (event.fullyIdle === false || inferredWaiting)) {
        cur.active = true;
        cur.activeTurn = base.turn;
        cur.waitingBg = true;
        cur.project = cur.project || proj;
        writeState(sid, cur);
        return true;
      }

      const batch = isCanceled ? [] : allSubagentTypes(cur).map((agentType) => ({
        ...base,
        hook_event_name: 'SubagentStop',
        agent_type: agentType,
      }));
      if (isCanceled) {
        batch.push({ ...base, hook_event_name: 'TaskCanceled' });
      } else if (isError) {
        batch.push({ ...base, hook_event_name: 'StopFailure', error: event.error || event.terminationReason || '执行出错' });
      } else {
        const stopRec = { ...base, hook_event_name: 'Stop' };
        const tp = resolveTranscriptPath(event);
        if (tp) stopRec.transcript_path = tp;
        batch.push(stopRec);
      }

      // Persist completion only after delivery. Drop prompt, tools and child state.
      if (!appendEvents(batch, opts)) return false;
      const finishedTurns = cur.finishedTurns;
      if (base.turn) finishedTurns.push(base.turn);
      writeState(sid, { ...defaultState(), finished: true, finishedTurns: finishedTurns.slice(-MAX_FINISHED_TURNS) });
      return true;
    });
  }

  return true;
}

function parseCliEventArg(argv) {
  const list = Array.isArray(argv) ? argv : [];
  for (let i = 0; i < list.length; i++) {
    if (list[i] === '--event' && typeof list[i + 1] === 'string') return list[i + 1];
    if (typeof list[i] === 'string' && list[i].startsWith('--event=')) return list[i].slice('--event='.length);
  }
  return '';
}

if (require.main === module) {
  const cliEvent = parseCliEventArg(process.argv.slice(2));
  let eventName = cliEvent;
  let event = null;
  let raw = '';
  let parseFailed = false;
  let eventMismatch = false;

  const stdinRes = readStdinBounded();
  if (!stdinRes.ok) {
    parseFailed = true;
  } else {
    raw = stdinRes.raw;
    try {
      if (raw.trim()) {
        const parsed = JSON.parse(raw);
        if (parsed && typeof parsed === 'object' && !Array.isArray(parsed)) {
          event = parsed;
          if (cliEvent && hasOwn(event, 'hookEventName') && event.hookEventName !== undefined && event.hookEventName !== cliEvent) {
            eventMismatch = true;
          } else {
            eventName = strField(event.hookEventName) || cliEvent;
          }
        } else {
          parseFailed = true;
        }
      } else {
        event = {};
      }
    } catch {
      parseFailed = true;
    }
  }

  if (parseFailed) {
    const out = (cliEvent === 'PreToolUse' || !cliEvent || /PreToolUse/.test(raw))
      ? { decision: 'ask' }
      : responseFor(cliEvent, null);
    process.stdout.write(JSON.stringify(out) + '\n');
  } else if (eventMismatch) {
    const out = cliEvent === 'PreToolUse' ? { decision: 'ask' } : {};
    process.stdout.write(JSON.stringify(out) + '\n');
  } else if (!cliEvent && !eventName) {
    process.stdout.write(JSON.stringify({ decision: 'ask' }) + '\n');
  } else {
    if (cliEvent && event && (!hasOwn(event, 'hookEventName') || event.hookEventName === undefined)) {
      event.hookEventName = cliEvent;
    }
    const decisionEvent = (cliEvent === 'PreToolUse' || eventName === 'PreToolUse') ? 'PreToolUse' : eventName;
    const out = responseFor(decisionEvent, event);
    try {
      forward(event || {}, defaultExe());
    } catch {
      // Never break Antigravity execution on hook bridge errors.
    }
    try {
      cleanupOldStates();
    } catch {
      // Best-effort state cleanup outside lock critical sections.
    }
    process.stdout.write(JSON.stringify(out) + '\n');
  }
}

module.exports = {
  forward,
  mapTool,
  responseFor,
  cleanupOldStates,
  stateFile,
  stateDir,
  writeStateAtomic,
  withStateLock,
  detectRole,
  SAFE_PRETOOL_NAMES,
  TRUSTED_MCP_SERVER,
  READONLY_MCP_TOOLS,
  CODEX_MCP_TOOLS,
};
