// Antigravity sends one camelCase event on stdin and expects JSON on stdout.
// Write mapped lifecycle events directly to events.jsonl (<5ms) without ever blocking Antigravity.
const crypto = require('node:crypto');
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { appendEvents, defaultExe, baseName, normalizeWinPath, readStdinBounded, safeToString,
  sleepMs, turnId, encodeTurn, encodedTurn, files } = require('./pet-event.cjs');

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
// Covers the 500 ms queue lock, append retries and the short completion merge.
const SETTLEMENT_MS = 2000;
// Never serialized. null = confirmed absent, false = unreadable, stat = observed file.
const STATE_ENTRY = Symbol('observed state file');
const READ_ERROR = Symbol('failed observation');
const PRIOR_GEN = Symbol('generation before publication');
const LEGACY_OWNER = Symbol('owner predates generations');
const MAX_PREDECESSORS = 3;
const REGISTRATION = Symbol('subagent registration');
const LEGACY_REGISTRATIONS = Symbol('migrating or compact registration list');
const RECEIPTS = Symbol('committed deliveries pending publication');
const REJECTED_TOOL = Symbol('tool no longer belongs to this owner');
const STATE_RETRIES = [2, 5, 10, 20];
const MAX_PRETOOL_IDS = 32;
const PRETOOL_TTL_MS = 30 * 60 * 1000;
const MAX_STOPPED_CHILDREN = 32;
// Keep space for concurrent individual claims and anonymous-to-named moves.
// Charge the actual escaped names and all live claims on every publication.
// A child using this reserve must still leave room for the parent to settle.
const CHILD_CLAIM_RESERVE = 16 * 1024;
// encodedTurn accepts at most 186 ASCII bytes, including a custom domain.
// Project every field that can grow in a reservation, rollback or completion.
// A named tombstone replaces its larger activeChildren entry, including the
// very same escaped key. A parent never adds a registration during delivery.
const MAX_SETTLEMENT_FIELDS = {
  ownerGen: 'f'.repeat(64), activeTurn: 'x'.repeat(186), turnBoundByStop: true,
  finishedTurns: Array(MAX_FINISHED_TURNS).fill('x'.repeat(186)),
  sameGenFrom: Array(MAX_PREDECESSORS).fill('f'.repeat(24)),
  stopClaim: { claimId: 'f'.repeat(64), claimUntil: -Number.MAX_SAFE_INTEGER, mode: 'all', batch: 'f'.repeat(64) },
  role: 'subagent', lastBgAt: -Number.MAX_VALUE, lastInvocationNum: -Number.MAX_VALUE,
  active: false, finished: false, waitingBg: false, pendingBg: false, otherBg: false, sawChildStop: false,
  stoppedForParent: false,
};
const SETTLEMENT_FIELD_BYTES = Buffer.byteLength(JSON.stringify(MAX_SETTLEMENT_FIELDS));
const BG_WAIT_TTL_MS = 2 * 60 * 60 * 1000;
const HEAD_READ_BYTES = 4096;
const MAX_MSG_SCAN = 6;
const MAX_MSG_JSON_BYTES = 512 * 1024;
const ASYNC_TEXT_RE = /\b(running in (the )?background|backgrounded|continued in background|started in background)\b|已转后台|后台运行/i;

function strField(v) {
  return typeof v === 'string' ? v : '';
}

// Preserve the original exact comparison, including whitespace and the empty-input sentinel.
function inputHash(input) {
  return input ? crypto.createHash('sha256').update(input, 'utf8').digest('hex') : '';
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
  return baseName(strField(raw)) || '会话';
}

function stateDirectoryInput() {
  return strField(process.env.FIREFLY_AGY_STATE_DIR).trim() || path.join(os.tmpdir(), STATE_DIR_NAME);
}

function stateDir() {
  return path.resolve(stateDirectoryInput());
}

// Share one checked directory across this hook's state operations. Each read
// still takes a fresh snapshot, especially after acquiring a state lock.
function stateSession() {
  let access, detectedSid, detectedRoot;
  function directory(create) {
    if (access === null) return false;
    try {
      return files.retryDirectoryAccess(attempt => {
        if (attempt || !access) access = files.prepareDirectory(stateDirectoryInput());
        return access(create);
      });
    } catch {
      access = null;
      return false;
    }
  }
  const session = {
    preparePostTool(options) {
      const hook = files.prepareToolHook(stateDirectoryInput(), options);
      access = hook.state;
      return hook.append;
    },
    readOnce: (sid, reset, completing, staged) => readStateFile(directory(false), sid, { reset, completing, staged }),
    readForQueue(sid) {
      // Walk again after waiting for the queue, but never follow a change
      // of directory identity, even to another regular directory.
      const prior = directory(false);
      const fresh = files.directory(stateDirectoryInput());
      if (!prior || fresh.dev !== prior.dev || fresh.ino !== prior.ino) return;
      return readStateFile(fresh, sid, { forQueue: true });
    },
    guardDelivery: (sid, settlement) => guardDelivery(directory(false), sid, settlement),
    readState(sid, reset, turn) {
      // Atomic replacement between lstat and open is not absence. Only retry
      // a failed observation. Valid and absent snapshots cost exactly one read.
      let state = session.readOnce(sid, reset), first;
      for (let i = 0; readFailed(state) && state[READ_ERROR] && i < 2; i++) {
        // Even a failed open can have seen a real predecessor. Keep the
        // earliest one across all retries, including intervening ENOENT.
        if (!first) first = state[READ_ERROR].entry;
        sleepMs(STATE_RETRIES[i]);
        state = session.readOnce(sid, reset);
      }
      // A wire ID supplied for the first time proves nothing about the
      // replacement. An existing binding or history can stand on its own.
      if (first && !readFailed(state) && !files.sameSnapshot(first, state[STATE_ENTRY]) &&
          !state.sameGenFrom?.includes(fileKey(first)) &&
          !knowsTurn(state, turn)) return null;
      return state;
    },
    // Root discovery can itself be the first observation of A. Reuse it
    // for the owner comparison, then take the usual fresh staged snapshot.
    readForRole(sid) {
      detectedSid = sid;
      detectedRoot = session.readState(sid);
      return detectedRoot;
    },
    observeRoot: sid => detectedSid === sid ? detectedRoot : session.readState(sid),
    writeState: (sid, state, retireOnFailure) => withStateStage(directory(true), sid,
      publish => publish(state, retireOnFailure)),
    withStateStage: (sid, fn) => withStateStage(directory(true), sid, fn),
    clearState: (sid, entry) => {
      const dir = directory(false);
      if (entry) withStateStage(dir, sid, () => dir.removeOwned(stateName(sid), entry, true));
    },
    withStateLock: (sid, fn) => lockStateFile(directory(true), sid, fn),
    cleanupOldStates: now => cleanupStateFiles(directory(false), now),
    claimChildOnRoot: (root, child, state) => claimChildOnRoot(session, root, child, state),
    applyDetectedRole: (event, sid, state) => applyDetectedRole(event, sid, state, session.readForRole),
  };
  return session;
}

function safeSid(sid) {
  return (safeToString(sid) || 'default').replace(/[^a-zA-Z0-9_-]/g, '_').slice(0, 48);
}

function stateName(sid) {
  return STATE_PREFIX + safeSid(sid) + '.json';
}

function stateFile(sid) {
  return path.join(stateDir(), stateName(sid));
}

function childEntryType(entry) {
  if (typeof entry === 'string') return entry;
  if (entry && typeof entry === 'object' && typeof entry.type === 'string') return entry.type;
  return 'subagent';
}

function isChildRegistered(entry) {
  return Boolean(entry && typeof entry === 'object' && entry.registered === true);
}

function registrations(state) {
  return [...Object.values(state.activeChildren), ...state.pendingSubagents];
}

function totalSubagents(state) {
  return Object.keys(state.activeChildren).length + state.pendingSubagents.length;
}

function syncSubagents(state) {
  state.subagents = registrations(state).map(childEntryType);
  return state;
}

function opaqueId() {
  return crypto.randomBytes(12).toString('hex');
}

function storedId(id) {
  return typeof id === 'string' && /^[a-f0-9]{16,64}$/.test(id) ? id : '';
}

function newRegistration(type, registered) {
  return { type, registered, [REGISTRATION]: opaqueId() };
}

function legacyId(entry, slot) {
  return crypto.createHash('sha256').update([entry.dev, entry.ino, entry.mtimeNs, entry.size, slot].join('/'))
    .digest('hex').slice(0, 24);
}

// Hash the BigInt snapshot already supplied by the checked read. Including
// the timestamps and size keeps a reused inode from proving continuity.
function fileKey(entry) {
  return legacyId(entry, 'file-' + entry.birthtimeNs);
}

// One opaque id per live registration, in the same order as subagents. Move
// the object (including its id) when a child borrows or returns a pending slot.
// For older files, two readers of the same snapshot must assign the same ids.
function restoreRegistrations(state, ids, entry) {
  let index = 0;
  for (const child of registrations(state)) {
    const id = Array.isArray(ids) && ids[index];
    child[REGISTRATION] = typeof id === 'string' && /^[a-f0-9]{24}$/.test(id) ? id : legacyId(entry, index);
    index++;
  }
}

function registrationIds(state) {
  return registrations(state).map(child => child[REGISTRATION]);
}

// The lease ID is part of the exclusive name. Reserve all space before
// appending. Only the original, checked descriptor may flip the commit byte.
// A parent records exactly its frozen subset, even if a foreign lease lapses.
const DELIVERY_PREFIX = '{"delivered":';
// An unverified partial tail must keep its exact lease, even after the
// writer exits. It cannot authorize accounting for the unconfirmed suffix.
const UNCERTAIN_DELIVERY = 2;
const CHILD_MARKER_BYTES = 512;

function deliveryName(sid, id) {
  return stateName(sid) + '.tmp.delivery.' + id;
}

function guardDelivery(dir, sid, settlement) {
  const { owner, lease, ids, terminal, child } = settlement;
  const name = deliveryName(sid, lease.claimId);
  const bytes = Buffer.from(JSON.stringify({ delivered: 0, pid: process.pid, ownerGen: owner.ownerGen,
    claimUntil: lease.claimUntil, terminal, ids: [...ids] }));
  if (bytes.length > (child ? CHILD_MARKER_BYTES : MAX_STATE_BYTES)) throw new Error('Oversized delivery');
  const marker = dir.exclusive(name);
  const release = () => { try { dir.removeOwned(name, marker.stat); } catch {} };
  try {
    files.writeAll(marker.fd, bytes);
    const pending = dir.verifyOpen(marker.fd, name, marker.stat);
    return {
      mark(outcome) {
        const flag = Buffer.from(String(outcome));
        bytes[DELIVERY_PREFIX.length] = flag[0];
        for (let i = 0; ; i++) {
          try {
            if (!files.sameSnapshot(pending, dir.verifyOpen(marker.fd, name, pending))) return false;
            return fs.writeSync(marker.fd, flag, 0, 1, DELIVERY_PREFIX.length) === 1;
          } catch (err) {
            if (i >= 2 || !['EBUSY', 'EPERM', 'EACCES', 'EAGAIN'].includes(err.code)) return false;
            sleepMs(STATE_RETRIES[i]);
          }
        }
      },
      close() { try { fs.closeSync(marker.fd); } catch {} },
      replacePending() {
        // Windows requires closing the handle before rename. Replace only
        // our original pending snapshot with the same attempted outcome.
        try { return dir.writePrivate(name, bytes, undefined, STATE_RETRIES, pending); }
        catch { return false; }
      },
      release,
    };
  } catch (err) {
    try { fs.closeSync(marker.fd); } finally { release(); }
    throw err;
  }
}

function liveWriter(pid) {
  if (!Number.isInteger(pid) || pid <= 0 || pid > 2147483647) return false;
  if (pid === process.pid) return true;
  try { process.kill(pid, 0); return true; }
  catch (err) { return err.code === 'EPERM'; }
}

function batchHash(ids) {
  return crypto.createHash('sha256').update(ids.join('')).digest('hex');
}

// Only staged writers inspect markers. A normal PostToolUse must never probe
// one, including when its read-only snapshot contains an expired claim.
function inspectDelivery(dir, sid, state, claim, registrationId, now) {
  const name = deliveryName(sid, claim.claimId);
  const entry = dir.queueEntry(name);
  // Exclusive creation precedes the first write and queue validation.
  // A zero-length marker has no delivery yet. The lease still applies.
  if (entry === undefined || entry?.size === 0n) return false;
  const proof = JSON.parse(dir.readSmall(name, registrationId ? CHILD_MARKER_BYTES : MAX_STATE_BYTES, entry));
  if (typeof proof === 'number') return now < claim.claimUntil + STATE_TTL_MS && liveWriter(proof);
  if (proof.ownerGen !== state.ownerGen || proof.claimUntil !== claim.claimUntil)
    throw new Error('Mismatched delivery');
  if (proof.delivered === 0) return now < claim.claimUntil + STATE_TTL_MS && liveWriter(proof.pid);
  const { ids, terminal } = proof;
  if ((proof.delivered !== 1 && proof.delivered !== UNCERTAIN_DELIVERY) ||
      typeof terminal !== 'boolean' || !Array.isArray(ids) ||
      !ids.every(id => storedId(id).length === 24) || new Set(ids).size !== ids.length ||
      (registrationId ? terminal || ids.length !== 1 || ids[0] !== registrationId :
        claim.mode !== 'all' || claim.batch !== batchHash(ids))) throw new Error('Invalid delivery');
  if (proof.delivered === UNCERTAIN_DELIVERY) return true;
  (state[RECEIPTS] ||= []).push({ ids, terminal, registrationId,
    release() { try { dir.removeOwned(name, entry, true); } catch {} } });
  return true;
}

function restoreClaim(claim, now, completing, inspect, registrationId) {
  // Expiry permits a new claimant. A late completion can still remove its
  // exact old lease if no one has replaced it in the meantime.
  if (claim && storedId(claim.claimId) && Number.isSafeInteger(claim.claimUntil) &&
      (claim.claimId === completing || (inspect && inspect(claim, registrationId)) ||
       (claim.claimUntil > now && claim.claimUntil <= now + SETTLEMENT_MS))) {
    const lease = { claimId: claim.claimId, claimUntil: claim.claimUntil };
    if (claim.mode === 'all' && storedId(claim.batch)) {
      lease.mode = 'all';
      lease.batch = claim.batch;
    }
    return lease;
  }
}

function claimed(state, child) {
  return state.settlementClaims && state.settlementClaims[child[REGISTRATION]];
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

function pendingPretoolChange(state, id, now) {
  const beforeCount = Object.keys(state.pretoolIds).length;
  if (beforeCount === 0) return;
  const key = strField(id);
  const pruned = prunePretoolIds(state.pretoolIds, now);
  const had = Boolean(isSafePropKey(key) && hasOwn(pruned, key));
  if (had) delete pruned[key];
  if (had || Object.keys(pruned).length !== beforeCount) return { had, ids: pruned };
}

function defaultState() {
  return {
    active: false,
    ownerGen: '',
    activeTurn: '',
    finished: false,
    finishedTurns: [],
    lastInputHash: '',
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
    parentOwnerGen: '',
    parentRegistrationId: '',
    stoppedForParent: false,
  };
}

function readStateFile(dir, sid, { reset, completing, staged, forQueue }) {
  let entry;
  try {
    const name = stateName(sid);
    entry = dir && dir.queueEntry(name);
    // An explicitly reset or out-of-format oversized file may be replaced
    // only by matching its observed entry. Never read beyond the size cap.
    if (!entry || reset || entry.size > MAX_STATE_BYTES) {
      const base = defaultState();
      base[STATE_ENTRY] = entry === undefined ? null : entry;
      return base;
    }
    const parsed = JSON.parse(dir.readSmall(name, MAX_STATE_BYTES, entry, forQueue));
    if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) throw new Error('Invalid state');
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
    const pendingSubagents = hasNewChildren
      ? (Array.isArray(parsed.pendingSubagents) ? parsed.pendingSubagents.filter((x) => typeof x === 'string') : [])
      : (Array.isArray(parsed.subagents) ? parsed.subagents.filter((x) => typeof x === 'string') : []);
    const stoppedChildren = Array.isArray(parsed.stoppedChildren)
      ? parsed.stoppedChildren.filter((x) => isSafePropKey(x)).slice(-MAX_STOPPED_CHILDREN)
      : [];
    const pretoolIds = {};
    if (parsed.pretoolIds && typeof parsed.pretoolIds === 'object' && !Array.isArray(parsed.pretoolIds)) {
      for (const [k, v] of Object.entries(parsed.pretoolIds)) {
        if (isSafePropKey(k) && typeof v === 'number' && Number.isFinite(v)) pretoolIds[k] = v;
      }
    }
    // Convert old state at the read boundary, including parent turns used by
    // child callbacks. A legacy raw id that resembles a token is still raw.
    const restoreTurn = parsed.turnFormat === 1 ? encodedTurn :
      value => encodeTurn(sid, turnId({ turn: value }), 'antigravity');
    const state = syncSubagents({
      [STATE_ENTRY]: entry,
      active: Boolean(parsed.active),
      ownerGen: storedId(parsed.ownerGen),
      activeTurn: restoreTurn(parsed.activeTurn),
      finished: Boolean(parsed.finished),
      finishedTurns: Array.isArray(parsed.finishedTurns)
        ? parsed.finishedTurns.slice(-MAX_FINISHED_TURNS).map(restoreTurn).filter(Boolean)
        : [],
      lastInputHash: /^[0-9a-f]{64}$/.test(strField(parsed.lastInputHash)) ? parsed.lastInputHash :
        inputHash(strField(parsed.lastInput) || strField(parsed.lastUserInput)),
      lastInvocationNum: typeof parsed.lastInvocationNum === 'number' && Number.isFinite(parsed.lastInvocationNum)
        ? parsed.lastInvocationNum
        : null,
      project: strField(parsed.project),
      activeChildren,
      pendingSubagents: pendingSubagents.length ? pendingSubagents.map(type => ({ type, registered: false })) : pendingSubagents,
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
      parentOwnerGen: storedId(parsed.parentOwnerGen),
      parentRegistrationId: storedId(parsed.parentRegistrationId),
      stoppedForParent: Boolean(parsed.stoppedForParent),
    });
    // Two readers of a legacy owner must agree before its first write,
    // including a child that arrives before its registration.
    if (state.active && !state.ownerGen) {
      state[LEGACY_OWNER] = true;
      state.ownerGen = legacyId(entry, 'owner');
    }
    state[PRIOR_GEN] = state.ownerGen;
    if (state.ownerGen && Array.isArray(parsed.sameGenFrom))
      state.sameGenFrom = parsed.sameGenFrom.slice(-MAX_PREDECESSORS).filter(key => storedId(key).length === 24);
    if (state.activeTurn && parsed.turnBoundByStop === true) state.turnBoundByStop = true;
    if (parsed.parentRejected === true) state.parentRejected = true;
    if (state.subagents.length) {
      restoreRegistrations(state, parsed.registrationIds, entry);
      if (!Array.isArray(parsed.registrationIds) || !Array.isArray(parsed.subagents))
        state[LEGACY_REGISTRATIONS] = true;
    }
    if (parsed.stopClaim || parsed.settlementClaims) {
      const now = Date.now();
      const inspect = staged && ((claim, id) => inspectDelivery(dir, sid, state, claim, id, now));
      state.stopClaim = restoreClaim(parsed.stopClaim, now, completing, inspect);
      // Never retain an orphan claim, or more claims than live registrations.
      if (parsed.settlementClaims) {
        for (const id of registrationIds(state)) {
          const claim = restoreClaim(parsed.settlementClaims[id], now, completing, inspect, id);
          if (claim) (state.settlementClaims ||= {})[id] = claim;
        }
      }
    }
    return state;
  } catch (err) {
    const base = defaultState();
    base[READ_ERROR] = { entry, code: err.code };
    base[STATE_ENTRY] = false;
    return base;
  }
}

function readFailed(state) {
  return state[STATE_ENTRY] === false;
}

function publishState(writePrivate, name, obj, modified, prior) {
  try {
    const payload = typeof obj === 'string' ? obj : JSON.stringify(obj);
    if (Buffer.byteLength(payload) > MAX_STATE_BYTES) return false;
    return writePrivate(name, payload, modified, STATE_RETRIES, prior);
  } catch { return false; }
}

function statePayload(record, settling) {
  const payload = JSON.stringify(record);
  const bytes = Buffer.byteLength(payload);
  const limit = MAX_STATE_BYTES - (settling ? 0 : CHILD_CLAIM_RESERVE);
  if (bytes > limit) return;
  // Only the boundary needs a second serialization. Replacing the variable
  // fields makes the bound invariant across successive claims and retries.
  if (bytes + SETTLEMENT_FIELD_BYTES > limit &&
      Buffer.byteLength(JSON.stringify({ ...record, ...MAX_SETTLEMENT_FIELDS })) > limit) return;
  return payload;
}

function lockStateFile(dir, sid, fn) {
  if (!dir) return fn(false);
  const lf = STATE_PREFIX + safeSid(sid) + '.lock';
  const token = process.pid + '-' + Date.now() + '-' + crypto.randomBytes(8).toString('hex');
  const deadline = Date.now() + LOCK_MAX_WAIT_MS;
  let owner, delay = 2, staleRetries = 0, nextProbe = 0;
  while (true) {
    try {
      owner = dir.exclusive(lf);
      try { files.writeAll(owner.fd, Buffer.from(token)); }
      finally { fs.closeSync(owner.fd); }
      break;
    } catch (err) {
      if (owner) {
        try { dir.removeOwned(lf, owner.stat); } catch {}
        owner = null;
        break;
      }
      const now = Date.now();
      if (!['EEXIST', 'EACCES', 'EPERM', 'EBUSY'].includes(err.code) || now >= deadline) break;
      if (err.code === 'EEXIST' && staleRetries < 3 && now >= nextProbe) {
        nextProbe = now + 32;
        try {
          const st = dir.queueEntry(lf);
          if (st === false) break;
          if (!st || now - Number(st.mtimeMs) > LOCK_STALE_MS) {
            staleRetries++;
            dir.removeOwned(lf, st, true);
            continue;
          }
        } catch {}
      }
      sleepMs(Math.min(delay, deadline - Date.now()));
      delay = Math.min(delay * 2, 16);
    }
  }

  try { return fn(Boolean(owner)); }
  finally {
    if (owner) {
      try {
        const current = dir.queueEntry(lf);
        if (current && dir.readSmall(lf, 96, current) === token)
          dir.removeOwned(lf, owner.stat);
      } catch {}
    }
  }
}

// A committed receipt may outlive both its process and the short claim.
// Keep it while the matching state still needs it. Unreferenced receipts
// use the ordinary temporary-file cutoff, even when the PID is reused.
function retainDelivery(dir, name, entry, now) {
  const match = /^(firefly-agy-[a-zA-Z0-9_-]+\.json)\.tmp\.delivery\.([a-f0-9]{16,64})$/.exec(name);
  if (!match) return false;
  const raw = dir.readSmall(match[1], MAX_STATE_BYTES);
  if (!raw) return false;
  const owner = JSON.parse(raw);
  const lease = owner.stopClaim?.claimId === match[2] ? owner.stopClaim :
    Object.values(owner.settlementClaims || {}).find(value => value?.claimId === match[2]);
  if (!lease) return false;
  const rawProof = dir.readSmall(name, MAX_STATE_BYTES, entry);
  // A process can die while preparing the marker, before queue validation.
  if (!rawProof) return false;
  let proof;
  try { proof = JSON.parse(rawProof); } catch { return false; }
  if (typeof proof === 'number') return now < lease.claimUntil + STATE_TTL_MS && liveWriter(proof);
  return proof.ownerGen === owner.ownerGen && proof.claimUntil === lease.claimUntil &&
    (proof.delivered === 1 || proof.delivered === UNCERTAIN_DELIVERY ||
      (now < lease.claimUntil + STATE_TTL_MS && liveWriter(proof.pid)));
}

function cleanupStateFiles(dir, nowMs) {
  if (!dir) return false;
  const hasExplicitNow = Number.isFinite(nowMs);
  const now = hasExplicitNow ? nowMs : Date.now();
  try {
    const sst = dir.queueEntry(CLEANUP_STAMP);
    if (sst === false) return false;
    if (sst && now >= Number(sst.mtimeMs) && now - Number(sst.mtimeMs) < CLEANUP_INTERVAL_MS) return false;
    if (!publishState(dir.writePrivate.bind(dir), CLEANUP_STAMP, String(now), hasExplicitNow ? new Date(now) : undefined)) return false;
    dir.checkIdentity();
    const entries = [];
    const stream = fs.opendirSync(dir.path);
    try {
      while (entries.length < CLEANUP_MAX_ENTRIES) {
        const item = stream.readSync();
        if (!item) break;
        entries.push(item.name);
      }
    } finally { stream.closeSync(); }
    const stateCutoff = now - STATE_TTL_MS;
    const lockCutoff = now - LOCK_CLEANUP_TTL_MS;
    for (const name of entries) {
      if (!name.startsWith(STATE_PREFIX)) continue;
      const isState = name.endsWith('.json');
      const isLockOrTmp = name.endsWith('.lock') || name.includes('.tmp.') || name.includes('.stale.');
      if (!isState && !isLockOrTmp) continue;
      try {
        const st = dir.queueEntry(name);
        if (st && st.mtimeMs < (isState ? stateCutoff : lockCutoff)) {
          if (name.includes('.tmp.delivery.') && retainDelivery(dir, name, st, now)) continue;
          dir.removeOwned(name, st, true);
        }
      } catch {}
    }
    return true;
  } catch {
    return false;
  }
}

// The long-lived state lock may time out while Stop waits for the queue.
// Use the exclusive staging file itself to serialize the short check + rename
// even for unlocked writers. Never hold it across an event append.
function withStateStage(dir, sid, fn) {
  if (!dir) return false;
  const file = stateName(sid);
  const tmp = file + '.tmp.publish';
  const run = write => fn((state, retireOnFailure, settling = false) => {
    if (readFailed(state)) return false;
    const prior = state[STATE_ENTRY] === undefined ? null : state[STATE_ENTRY];
    if (state.active && !state.ownerGen) state.ownerGen = opaqueId();
    if (Object.keys(state.pretoolIds).length) state.pretoolIds = prunePretoolIds(state.pretoolIds, Date.now());
    syncSubagents(state);
    const record = { ...state, turnFormat: 1 };
    if (prior && state.ownerGen && state.ownerGen === state[PRIOR_GEN])
      record.sameGenFrom = (state.sameGenFrom || []).concat(fileKey(prior)).slice(-MAX_PREDECESSORS);
    else delete record.sameGenFrom;
    if (state.subagents.length) {
      record.registrationIds = registrationIds(state);
      record.pendingSubagents = state.pendingSubagents.map(childEntryType);
    }
    let payload = statePayload(record, settling);
    if (!payload && state.subagents.length && (settling || state[LEGACY_REGISTRATIONS])) {
      // subagents is only a projection of activeChildren + pendingSubagents.
      // Drop the redundant copy, never a role, its position or its opaque ID.
      // The same admission reserve and worst-case settlement bound still apply.
      delete record.subagents;
      payload = statePayload(record, settling);
    }
    if (!payload) return false;
    let saved = false;
    try { saved = write(file, payload, undefined, STATE_RETRIES, prior); }
    catch (err) {
      // Keep the claim and its receipt together through sharing violations.
      if (settling && ['EBUSY', 'EPERM', 'EACCES'].includes(err.code)) return false;
    }
    // Retire only the unchanged snapshot, under both the state lock and the
    // stage. A winning publisher owns a different entry, even on lock timeout.
    if (!saved && retireOnFailure && prior) dir.removeOwned(file, prior, true);
    return saved;
  });
  try {
    for (let i = 0; ; i++) {
      try { return dir.withPrivateStage(tmp, run); }
      catch (err) {
        if (err.code !== 'EEXIST' || i >= STATE_RETRIES.length) return false;
        const prior = dir.queueEntry(tmp);
        if (prior === false) return false;
        if (prior && Date.now() - Number(prior.mtimeMs) > LOCK_CLEANUP_TTL_MS)
          dir.removeOwned(tmp, prior, true);
        else sleepMs(STATE_RETRIES[i]);
      }
    }
  } catch { return false; }
}

function mergeIdentity(target, source) {
  if (source.role) target.role = source.role;
  if (source.parentSid) target.parentSid = source.parentSid;
  if (source.rootSid) target.rootSid = source.rootSid;
  if (source.parentRejected) target.parentRejected = true;
  if (source.claimedOnRoot) {
    target.claimedOnRoot = source.claimedOnRoot;
    target.parentOwnerGen = source.parentOwnerGen;
    target.parentRegistrationId = source.parentRegistrationId;
  }
}

function rememberFinishedTurn(state, turn) {
  if (!turn || state.finishedTurns.includes(turn)) return false;
  state.finishedTurns = state.finishedTurns.concat(turn).slice(-MAX_FINISHED_TURNS);
  return true;
}

// A cold terminal reservation has a verified wire ID before it has ever
// been active. Preserve it on every handoff, including a SessionStart reset.
function archiveDisplacedTurn(sid, prior, nextTurn) {
  if (prior.active && (!prior.activeTurn || prior.turnBoundByStop)) {
    const alias = encodeTurn(sid, prior.ownerGen, 'antigravity');
    if (alias !== nextTurn) rememberFinishedTurn(prior, alias);
  }
  if (prior.activeTurn !== nextTurn && (prior.active || prior.stopClaim || prior.turnBoundByStop || prior.finished))
    rememberFinishedTurn(prior, prior.activeTurn);
}

function sameTurn(a, b) {
  // A turn can acquire a wire id after its prompt. That binding does not
  // change the generation, whereas a reset with identical input always does.
  if (a.ownerGen && b.ownerGen)
    return a.ownerGen === b.ownerGen && (!a.activeTurn || !b.activeTurn || a.activeTurn === b.activeTurn);
  return a.activeTurn || b.activeTurn ? a.activeTurn === b.activeTurn : a.lastInputHash === b.lastInputHash;
}

function sameOwner(latest, observed) {
  return Boolean(latest[STATE_ENTRY]) === Boolean(observed[STATE_ENTRY]) &&
    latest.active === observed.active && latest.finished === observed.finished && sameTurn(latest, observed);
}

function knowsTurn(state, turn) {
  return turn && (state.activeTurn === turn || state.finishedTurns.includes(turn));
}

function staleTurn(state, turn) {
  return turn && (state.finishedTurns.includes(turn) || (state.activeTurn && state.activeTurn !== turn));
}

// A failed read or conditional publication needs a new stage and snapshot.
// Only false retries. A no-op returns undefined, a commit can return its effects.
function withLatestState(session, sid, action, { completing, attempts = 3, nextTurn } = {}) {
  // A recovery consumes a stage. Reopen the published snapshot before
  // deciding on the next action, even if that action would be a no-op.
  let recoveries = 0;
  for (let attempt = 0; attempt < attempts; attempt++) {
    const result = session.withStateStage(sid, publish => {
      const latest = session.readOnce(sid, false, completing, true);
      if (readFailed(latest)) return false;
      const receipts = latest[RECEIPTS];
      if (!receipts) return action(latest, publish);
      const ids = new Set();
      for (const receipt of receipts) {
        clearClaim(latest, receipt.registrationId);
        for (const id of receipt.ids) ids.add(id);
      }
      const terminal = receipts.some(r => r.terminal);
      if (terminal && nextTurn !== undefined) archiveDisplacedTurn(sid, latest, nextTurn);
      const next = applyDelivery(latest, ids, terminal, latest.activeTurn);
      if (!publish(next, false, true)) return false;
      for (const receipt of receipts) receipt.release();
      return RECEIPTS;
    });
    if (result === RECEIPTS) {
      if (++recoveries >= 3) return false;
      attempt--;
      continue;
    }
    if (result !== false) return result;
  }
  return false;
}

// The long lock orders callbacks. The stage also excludes publishers whose
// lock timed out. Rebase changes within one owner, never onto a successor.
function withOwnerState(session, sid, observed, action, onMismatch) {
  return session.withStateLock(sid, () => withLatestState(session, sid, (owner, publish) => {
    if (!sameOwner(owner, observed)) return onMismatch?.(owner);
    return action(owner, publish);
  }));
}

function saveToolMetadata(session, sid, state, tcId) {
  withOwnerState(session, sid, state, (fresh, publish) => {
    mergeIdentity(fresh, state);
    if (tcId) recordPretoolId(fresh, tcId, Date.now());
    return publish(fresh);
  });
}

// A parent freezes registration changes (selectChild, spawn and kill all
// check stopClaim). Foreign child leases can still finish or roll back. Pin
// the exact original targets by their fixed-width opaque IDs, never by role,
// array position, or the set of unclaimed slots at completion time.
function stageSettlement(owner, publish, terminal, turn, child) {
  const targets = child ? [child] : registrations(owner).filter(slot => !claimed(owner, slot));
  if (!terminal && !targets.length) return;
  const ids = new Set(targets.map(slot => slot[REGISTRATION]));
  if (ids.size !== targets.length) return false;
  const lease = { claimId: opaqueId(), claimUntil: Date.now() + SETTLEMENT_MS };
  owner.ownerGen ||= opaqueId();
  if (child) {
    (owner.settlementClaims ||= {})[child[REGISTRATION]] = lease;
  } else {
    lease.mode = 'all';
    lease.batch = batchHash([...ids]);
    owner.stopClaim = lease;
    // Keep the verified wire binding even on rollback. Only a successful
    // completion or an actual handoff records it in finishedTurns.
    if (terminal && turn && !owner.activeTurn) {
      owner.activeTurn = turn;
      owner.turnBoundByStop = true;
    }
  }
  if (!publish(owner, false, true)) return false;
  return { owner, targets, ids, lease, terminal, turn, child };
}

function ownsLease(latest, settlement) {
  const { owner, lease, child } = settlement;
  if (latest.ownerGen !== owner.ownerGen) return false;
  const current = child ? claimed(latest, child) : latest.stopClaim;
  return current && current.claimId === lease.claimId && current.claimUntil === lease.claimUntil &&
    (Boolean(child) || (current.mode === 'all' && current.batch === lease.batch));
}

// This runs under events.jsonl.lock, without acquiring a state lock. A new
// prompt publishes its generation before contending for this same queue.
function validateSettlement(session, sid, settlement) {
  const { lease, ids, child } = settlement;
  for (let attempt = 0; ; attempt++) {
    if (Date.now() >= lease.claimUntil) return { ok: false, reason: 'expired' };
    let latest, code;
    try { latest = session.readForQueue(sid); }
    catch (err) { code = err.code; }
    if (!latest || readFailed(latest) || !latest[STATE_ENTRY]) {
      if (latest) code = latest[STATE_ENTRY] === null ? 'ENOENT' : latest[READ_ERROR]?.code;
      if (attempt >= 2 || !['ESTALE', 'ENOENT', 'EBUSY', 'EPERM'].includes(code))
        return { ok: false, reason: 'unreadable' };
      sleepMs(STATE_RETRIES[attempt]);
      continue;
    }
    if (!ownsLease(latest, settlement)) return { ok: false, reason: 'superseded' };
    if (!child && ids.size) {
      let count = 0;
      for (const slot of registrations(latest)) {
        if (!ids.has(slot[REGISTRATION])) continue;
        if (claimed(latest, slot)) return { ok: false, reason: 'superseded' };
        count++;
      }
      if (count !== ids.size) return { ok: false, reason: 'superseded' };
    }
    return Date.now() < lease.claimUntil || { ok: false, reason: 'expired' };
  }
}

function clearClaim(latest, registrationId) {
  if (!registrationId) delete latest.stopClaim;
  else {
    delete latest.settlementClaims[registrationId];
    if (!Object.keys(latest.settlementClaims).length) delete latest.settlementClaims;
  }
}

// Immediate completion and recovery share exactly the same accounting.
function applyDelivery(latest, ids, terminal, turn) {
  const settled = slot => ids.has(slot[REGISTRATION]) && !claimed(latest, slot);
  for (const [cid, slot] of Object.entries(latest.activeChildren)) {
    if (!settled(slot)) continue;
    delete latest.activeChildren[cid];
    addStoppedChild(latest, cid);
  }
  latest.pendingSubagents = latest.pendingSubagents.filter(slot => !settled(slot));
  const remaining = totalSubagents(latest);
  if (terminal || latest.finished) {
    if (terminal) rememberFinishedTurn(latest, turn);
    const done = { ...defaultState(), [STATE_ENTRY]: latest[STATE_ENTRY], ownerGen: latest.ownerGen,
      [PRIOR_GEN]: latest.ownerGen, sameGenFrom: latest.sameGenFrom, stopClaim: latest.stopClaim,
      finished: true, finishedTurns: latest.finishedTurns };
    // A child can still be delivering its own batch. Retain its binding and
    // lease even after the parent is done, including for a failed-write retry.
    if (remaining) {
      done.activeTurn = turn || latest.activeTurn;
      done.project = latest.project;
      done.activeChildren = latest.activeChildren;
      done.pendingSubagents = latest.pendingSubagents;
      done.settlementClaims = latest.settlementClaims;
    }
    return done;
  }
  latest.sawChildStop = true;
  latest.lastBgAt = Date.now();
  if (!remaining && !latest.otherBg) latest.pendingBg = false;
  return latest;
}

function mergeDeliveredStop(session, sid, settlement, delivered, locked) {
  const { owner, ids, lease, terminal, turn, child } = settlement;
  return withLatestState(session, sid, (latest, publish) => {
    if (latest[STATE_ENTRY]?.size > MAX_STATE_BYTES) return false;
    if (!sameTurn(latest, owner) || latest.ownerGen !== owner.ownerGen) {
      // Legacy publishers did not record the displaced wire id on handoff.
      if (latest[LEGACY_OWNER] && latest.activeTurn !== turn &&
          delivered && terminal && rememberFinishedTurn(latest, turn))
        return publish(latest);
      return latest.ownerGen !== owner.ownerGen;
    }
    if (!ownsLease(latest, settlement))
      return !delivered || ((!terminal || latest.finished) && !registrationIds(latest).some(id => ids.has(id)));
    clearClaim(latest, child?.[REGISTRATION]);
    // A same-generation prompt may have bound its first wire ID while we
    // waited for the queue. Receipt recovery uses this same validated ID.
    const next = delivered ? applyDelivery(latest, ids, terminal, turn || latest.activeTurn) : latest;
    return publish(next, delivered && terminal && locked && latest.active && !totalSubagents(next), true);
  }, { completing: lease.claimId });
}

function deliverSettlement(session, sid, settlement, batch, opts, locked) {
  let delivered = false, marked = false, partial = false, marker;
  try {
    const beforeWrite = () => {
      if (Date.now() >= settlement.lease.claimUntil) return { ok: false, reason: 'expired' };
      marker ||= session.guardDelivery(sid, settlement);
      return validateSettlement(session, sid, settlement);
    };
    const afterWrite = () => { marked = marker.mark(1); };
    const onPartial = () => {
      partial = true;
      marked = marker.mark(UNCERTAIN_DELIVERY);
    };
    const result = batch.length ? appendEvents(batch, { ...opts, beforeWrite, afterWrite, onPartial }) :
      validateSettlement(session, sid, settlement);
    delivered = result === true;
    if (result?.reason === 'superseded') return;
    return delivered;
  } finally {
    marker?.close();
    // Only an intact queue permits rollback. Keep an uncertain receipt
    // attached to the original claim until that owner is displaced.
    const merged = !partial && mergeDeliveredStop(session, sid, settlement, delivered, locked);
    if (marker && !partial && (!delivered || merged === true)) marker.release();
    else if (marker && !marked) marker.replacePending();
  }
}

function bindChild(state, rootSid, root, child) {
  delete state.parentRejected;
  state.claimedOnRoot = rootSid;
  state.parentOwnerGen = root.ownerGen;
  state.parentRegistrationId = child ? child[REGISTRATION] : '';
}

function matchesParent(root, sid, state) {
  if (state.parentRejected) return false;
  if (state.claimedOnRoot && state.claimedOnRoot !== (state.rootSid || state.parentSid)) return false;
  if (state.parentOwnerGen && state.parentOwnerGen !== root.ownerGen) return false;
  return !state.parentRegistrationId || (hasOwn(root.activeChildren, sid) &&
    root.activeChildren[sid][REGISTRATION] === state.parentRegistrationId);
}

// A named spawn is the explicit rebind point for a reused child session.
// Recheck the root while staging the child so an older publisher cannot
// overwrite a later binding or resurrect an already settled registration.
function publishChildBinding(session, rootSid, parentSid, sid, registration) {
  if (stateName(rootSid) === stateName(sid)) return;
  withLatestState(session, sid, (child, publish) => {
    if (child.role === 'main' || (child.rootSid && child.rootSid !== rootSid)) return;
    const root = session.readState(rootSid);
    if (!root) return;
    if (readFailed(root)) return false;
    const slot = root.activeChildren[sid];
    if (!root.active || !slot || slot[REGISTRATION] !== registration[REGISTRATION]) return;
    if (child.parentRegistrationId === slot[REGISTRATION]) return;
    // A live SessionStart with no slot yet still belongs to its original
    // parent. Only a fresh SessionStart can move that early child to B.
    if (child.active && !child.parentRegistrationId && child.parentOwnerGen && child.parentOwnerGen !== root.ownerGen) return;
    if (child.parentRejected || child.stoppedForParent || child.parentRegistrationId || (child.parentOwnerGen && child.parentOwnerGen !== root.ownerGen))
      child = { ...defaultState(), [STATE_ENTRY]: child[STATE_ENTRY] };
    child.active = true;
    child.ownerGen = slot[REGISTRATION];
    child.role = 'subagent';
    child.parentSid = parentSid;
    child.rootSid = rootSid;
    bindChild(child, rootSid, root, slot);
    return publish(child);
  });
}

// false means stale or busy, null means a genuine early Stop before spawn.
// Never exchange an observed named slot for another one on a stage retry.
function selectChild(root, observed, sid, state) {
  if (root.stopClaim || root.stoppedChildren.includes(sid) || !matchesParent(root, sid, state)) return false;
  const named = hasOwn(root.activeChildren, sid) && root.activeChildren[sid];
  const prior = hasOwn(observed.activeChildren, sid) && observed.activeChildren[sid];
  if (state.stoppedForParent && (state.parentOwnerGen || state.parentRegistrationId || !isChildRegistered(named))) return false;
  if (prior && (!named || prior[REGISTRATION] !== named[REGISTRATION])) return false;
  const mayBorrow = !state.claimedOnRoot || (state.parentOwnerGen && !state.parentRegistrationId);
  const child = named || (mayBorrow && root.pendingSubagents[0]);
  if (!child) return null;
  if (claimed(root, child) || (!prior && !observed.pendingSubagents.some(x => x[REGISTRATION] === child[REGISTRATION])))
    return false;
  if (!named) root.activeChildren[sid] = root.pendingSubagents.shift();
  return child;
}

function claimChildOnRoot(session, rootSid, childSid, childState) {
  if (!rootSid || !isSafePropKey(childSid) || rootSid === childSid) return false;
  if (childState.parentRejected || childState.stoppedForParent || childState.parentRegistrationId ||
      (childState.claimedOnRoot && childState.claimedOnRoot !== rootSid)) return false;
  const observed = session.observeRoot(rootSid);
  // An absent root has a valid empty snapshot. A rejected observation must
  // survive the child write and cannot be retried as an anonymous borrower.
  if (!observed || readFailed(observed) || (observed.finished && !observed.ownerGen)) {
    if (childState.parentOwnerGen) return false;
    childState.parentRejected = true;
    return true;
  }
  if (!matchesParent(observed, childSid, childState)) return false;
  // Pin the first observation even if there is no slot or another generation
  // wins the root stage. The child may borrow a slot later within this owner.
  const pinned = Boolean(observed.ownerGen && !childState.parentOwnerGen);
  if (pinned) bindChild(childState, rootSid, observed);
  if (observed.finished || (!observed.active && observed.ownerGen)) return pinned;
  const binding = session.withStateLock(rootSid, () => withLatestState(session, rootSid, (root, publish) => {
    // Two children may even have observed the same absent file. Only the
    // unopened generation reservation can bridge that absence.
    if (!sameOwner(root, observed) && (observed[STATE_ENTRY] || root.active || !root.ownerGen)) return;
    if (!root.active) {
      // SessionStart may precede the first parent prompt. Reserve only its
      // generation, without inventing an active turn or consuming a slot.
      if (root.finished || root.stopClaim || root.turnBoundByStop || root.role === 'subagent') return;
      if (root.ownerGen) return { root };
      root.ownerGen = opaqueId();
      return publish(root) && { root };
    }
    const named = hasOwn(root.activeChildren, childSid);
    const child = selectChild(root, observed, childSid, childState);
    if (!child) return;
    if (!named && !publish(root)) return false;
    return { root, child };
  }));
  if (!binding) {
    if (!childState.parentOwnerGen) childState.parentRejected = true;
    return pinned || Boolean(childState.parentRejected);
  }
  bindChild(childState, rootSid, binding.root, binding.child);
  return true;
}

// Collect effects per attempt. Only a successful publication may emit them.
function stopManagedChildren(owner, action, conversationIds) {
  if (owner.stopClaim) return;
  const stopped = [];
  const stopNamed = cid => {
    if (claimed(owner, owner.activeChildren[cid])) return;
    stopped.push(childEntryType(owner.activeChildren[cid]));
    delete owner.activeChildren[cid];
    addStoppedChild(owner, cid);
  };
  if (action === 'kill_all') {
    for (const cid of Object.keys(owner.activeChildren)) stopNamed(cid);
    owner.pendingSubagents = owner.pendingSubagents.filter(child => {
      if (claimed(owner, child)) return true;
      stopped.push(childEntryType(child));
      return false;
    });
  } else {
    const ids = Array.isArray(conversationIds)
      ? [...new Set(conversationIds.filter(x => typeof x === 'string' && x))] : [];
    const unmatched = [];
    for (const cid of ids) {
      if (hasOwn(owner.activeChildren, cid)) stopNamed(cid);
      else if (!owner.stoppedChildren.includes(cid)) unmatched.push(cid);
    }
    // Without an explicit id, kill the last pending slot or the last named one.
    if (!ids.length) {
      if (owner.pendingSubagents.length) unmatched.push('');
      else {
        const last = Object.keys(owner.activeChildren).pop();
        if (last) stopNamed(last);
      }
    }
    for (const cid of unmatched) {
      if (!owner.pendingSubagents.length || claimed(owner, owner.pendingSubagents[owner.pendingSubagents.length - 1])) break;
      stopped.push(childEntryType(owner.pendingSubagents.pop()));
      if (cid) addStoppedChild(owner, cid);
    }
  }
  const empty = totalSubagents(owner) === 0;
  if (empty && !owner.otherBg && owner.pendingBg) owner.pendingBg = false;
  else if (!stopped.length) return;
  return { stopped, empty };
}

function readHeadUtf8(filePath, maxBytes, dir, entry) {
  let fd = null;
  try {
    fd = dir ? dir.openQueueFile(filePath, false, entry) : fs.openSync(filePath, 'r');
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
  let dir, entries;
  try {
    dir = files.directory(dirPath);
    entries = fs.readdirSync(dir.path);
  } catch {
    return null;
  }
  let checked = 0;
  for (const name of entries) {
    if (!name.endsWith('.json') || name === 'read.json') continue;
    if (++checked > MAX_MSG_SCAN) break;
    try {
      const st = dir.queueEntry(name);
      if (!st) continue;
      if (st.size <= MAX_MSG_JSON_BYTES) {
        const obj = JSON.parse(dir.readSmall(name, MAX_MSG_JSON_BYTES, st));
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
        const head = readHeadUtf8(name, HEAD_READ_BYTES, dir, st);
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

function resolveRootSid(parentSid, convDir, readState) {
  if (!parentSid) return '';
  let cur = parentSid;
  const seen = new Set([cur]);
  const brainDir = convDir ? path.dirname(convDir) : '';
  for (let depth = 0; depth < 5; depth++) {
    const st = readState(cur);
    if (!st) break;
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

function detectRole(event, sid, state, readState = stateSession().readState) {
  const payloadParent = strField(event.parentConversationId);
  const convDir = resolveConvDir(event);
  if (event.isSubagent === true) {
    const parentSid = payloadParent !== sid ? payloadParent : '';
    const rootSid = strField(event.rootConversationId) || resolveRootSid(parentSid, convDir, readState);
    return { role: 'subagent', parentSid, rootSid };
  }
  if (payloadParent && payloadParent !== sid) {
    const rootSid = strField(event.rootConversationId) || resolveRootSid(payloadParent, convDir, readState);
    return { role: 'subagent', parentSid: payloadParent, rootSid };
  }
  if (typeof event.agentDepth === 'number' && event.agentDepth > 0) {
    const parentSid = payloadParent !== sid ? payloadParent : '';
    const rootSid = strField(event.rootConversationId) || resolveRootSid(parentSid, convDir, readState);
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
          fromTx.rootSid = resolveRootSid(fromTx.parentSid, convDir, readState);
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
      fromMsg.rootSid = resolveRootSid(fromMsg.parentSid, convDir, readState);
    }
    return fromMsg;
  }
  return null;
}

function applyDetectedRole(event, sid, state, readState) {
  const info = detectRole(event, sid, state, readState);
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

function forward(event, exe, data, session = stateSession()) {
  const { readState, writeState, clearState, withStateLock, claimChildOnRoot, applyDetectedRole } = session;
  const ev = strField(event.hookEventName);
  const sid = strField(event.conversationId);
  const proj = projectName(event);
  const turn = encodeTurn(sid, turnId(event), 'antigravity');
  const base = { session_id: sid, cwd: proj, app: 'antigravity', turnV1: turn };
  const opts = { exe, data };

  if (ev === 'SessionStart') {
    // Reset the contents, but keep the entry observed before role discovery.
    const state = readState(sid, true);
    if (readFailed(state)) return false;
    applyDetectedRole(event, sid, state);
    const prior = state[STATE_ENTRY] && session.readOnce(sid, false, undefined, true);
    if (state[STATE_ENTRY] && (!prior || !files.sameSnapshot(state[STATE_ENTRY], prior[STATE_ENTRY]))) return false;
    // An empty transcript on a repeated startup cannot lift child isolation.
    if (!state.role && prior?.role === 'subagent' && prior.parentRejected) return true;
    const saveReset = () => {
      if (!writeState(sid, state)) return false;
      if (prior?.[RECEIPTS]) for (const receipt of prior[RECEIPTS]) receipt.release();
      return true;
    };
    if (state.role === 'subagent') {
      state.active = true;
      state.project = proj;
      if (prior?.parentRejected) state.parentRejected = true;
      const targetSid = state.rootSid || state.parentSid;
      if (targetSid) claimChildOnRoot(targetSid, sid, state);
      return saveReset();
    }
    // The parent SessionStart can itself follow an early child's reservation.
    // Carry only the unopened generation, never data from an active turn.
    if (prior && prior.role !== 'subagent') {
      if (turn && (prior.finishedTurns.includes(turn) || (prior.stopClaim && prior.activeTurn === turn))) return true;
      archiveDisplacedTurn(sid, prior, turn);
      state.finishedTurns = prior.finishedTurns;
      if (prior.ownerGen && !prior.active && !prior.finished && !prior.stopClaim && !prior.turnBoundByStop) {
        state.ownerGen = state[PRIOR_GEN] = prior.ownerGen;
        state.sameGenFrom = prior.sameGenFrom;
      }
    }
    if (state.role === 'main' || state.ownerGen || state.finishedTurns.length || prior?.[RECEIPTS]) {
      state.project = proj;
      if (!saveReset()) return false;
    } else clearState(sid, state[STATE_ENTRY]);
    const rec = { ...base, hook_event_name: 'SessionStart', source: 'startup' };
    const tp = resolveTranscriptPath(event);
    if (tp) rec.transcript_path = tp;
    return appendEvents([rec], opts);
  }

  if (ev === 'PreInvocation') {
    const state = readState(sid, false, turn);
    if (!state) return true;
    if (readFailed(state)) return false;
    const roleChanged = applyDetectedRole(event, sid, state);
    const invNum = typeof event.invocationNum === 'number' && Number.isFinite(event.invocationNum)
      ? event.invocationNum
      : 0;

    if (state.role === 'subagent') {
      const targetSid = state.rootSid || state.parentSid;
      const claimed = targetSid ? claimChildOnRoot(targetSid, sid, state) : false;
      const dirty = roleChanged || claimed || !state.active || state.waitingBg || state.pendingBg || state.otherBg
        || state.lastInvocationNum !== invNum || state.project !== proj;
      if (!dirty) return true;
      return withOwnerState(session, sid, state, (child, publish) => {
        mergeIdentity(child, state);
        child.active = true;
        child.waitingBg = false;
        child.pendingBg = false;
        child.otherBg = false;
        child.lastInvocationNum = invNum;
        child.project = proj;
        return publish(child);
      }) !== false;
    }

    const input = inputHash(strField(event.lastUserInput));
    let emitPrompt = false;
    const saved = withStateLock(sid, locked => withLatestState(session, sid, (cur, publish) => {
      // Read inside the publication slot: a completion already committed by A
      // is a valid predecessor for B, but no later writer can slip past B.
      if (state.ownerGen && state.ownerGen !== cur.ownerGen && !knowsTurn(cur, turn)) return true;
      const curRoleChanged = applyDetectedRole(event, sid, cur) || (state.role && cur.role !== state.role);
      mergeIdentity(cur, state);
      if (turn && (cur.finishedTurns.includes(turn) || (cur.stopClaim && cur.activeTurn === turn))) return true;
      const knownTurn = Boolean(turn && cur.activeTurn);
      const inputChanged = knownTurn ? turn !== cur.activeTurn : input !== '' && input !== cur.lastInputHash;

      // Resuming the same turn after waiting for background subagents/tasks:
      // even when invocationNum resets to 0/1, do not re-emit UserPromptSubmit unless user sent a new prompt.
      if (cur.active && cur.waitingBg && !inputChanged) {
        if (turn) cur.activeTurn = turn;
        cur.waitingBg = false;
        cur.pendingBg = false;
        cur.otherBg = false;
        cur.lastInvocationNum = invNum;
        cur.project = proj;
        return publish(cur);
      }

      const invReset = typeof cur.lastInvocationNum === 'number' && invNum < cur.lastInvocationNum;
      const isNewTurn = !cur.active || inputChanged || (!knownTurn && !cur.waitingBg && invReset);
      if (!isNewTurn) {
        if (curRoleChanged || cur.lastInvocationNum !== invNum || cur.project !== proj || (turn && !cur.activeTurn)) {
          if (turn) cur.activeTurn = turn;
          cur.lastInvocationNum = invNum;
          cur.project = proj;
          return publish(cur);
        }
        return true;
      }

      const wasActive = cur.active;
      // Publish the displaced turn with its successor. A retry can arrive
      // before the old Stop has returned from releasing the queue lock.
      archiveDisplacedTurn(sid, cur, turn);
      // An inactive, unfinished owner can be reserved by an early child.
      if (wasActive || cur.finished || cur.stopClaim || cur.turnBoundByStop || !cur.ownerGen) cur.ownerGen = opaqueId();
      delete cur.turnBoundByStop;
      cur.activeChildren = {};
      cur.pendingSubagents = [];
      cur.stoppedChildren = [];
      delete cur.stopClaim;
      delete cur.settlementClaims;
      cur.pretoolIds = {};
      cur.active = true;
      cur.activeTurn = turn;
      cur.finished = false;
      cur.waitingBg = false;
      cur.pendingBg = false;
      cur.otherBg = false;
      cur.sawChildStop = false;
      cur.lastInputHash = input || (wasActive ? cur.lastInputHash : '');
      cur.lastInvocationNum = invNum;
      cur.project = proj;
      if (!publish(cur, locked)) return false;
      emitPrompt = true;
      return true;
    }, { attempts: 1, nextTurn: turn }));
    return saved && (!emitPrompt || appendEvents([{ ...base, hook_event_name: 'UserPromptSubmit' }], opts));
  }

  if (ev === 'PreToolUse') {
    const tc = event.toolCall;
    if (!tc || typeof tc.name !== 'string' || IGNORED_TOOLS.has(tc.name)) return true;

    const state = readState(sid, false, turn);
    if (!state) return true;
    if (readFailed(state)) return false;
    let stateDirty = applyDetectedRole(event, sid, state);
    const isSub = state.role === 'subagent';
    const targetSid = isSub ? (state.rootSid || state.parentSid) : sid;
    let targetState = null;

    if (isSub) {
      if (!targetSid) {
        if (stateDirty) saveToolMetadata(session, sid, state);
        return true;
      }
      if (claimChildOnRoot(targetSid, sid, state)) stateDirty = true;
      targetState = readState(targetSid);
      if (!targetState) return true;
      if (readFailed(targetState)) return false;
      if (!targetState.active || !matchesParent(targetState, sid, state)) {
        if (stateDirty) saveToolMetadata(session, sid, state);
        return true;
      }
    }

    const targetBase = isSub
      ? { session_id: targetSid, cwd: targetState.project || proj, app: 'antigravity', turnV1: targetState.activeTurn }
      : { ...base, turnV1: turn || state.activeTurn };
    const args = (tc.args && typeof tc.args === 'object') ? tc.args : {};

    if (tc.name === 'ask_question') {
      if (stateDirty) saveToolMetadata(session, sid, state);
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
    if (tcId || stateDirty) saveToolMetadata(session, sid, state, tcId);
    return appendEvents([{
      ...targetBase,
      hook_event_name: 'PreToolUse',
      tool_name: mapped.tool_name,
      tool_input: mapped.tool_input,
    }], opts);
  }

  if (ev === 'PostToolUse' || ev === 'PostToolUseFailure') {
    const tc = event.toolCall;
    if (!tc || typeof tc.name !== 'string' || IGNORED_TOOLS.has(tc.name)) return true;

    const append = session.preparePostTool(opts);
    const now = Date.now();
    const tcId = strField(tc.id);
    const state = readState(sid, false, turn);
    if (!state) return true;
    if (readFailed(state)) return false;
    // A main-role hint alone is not a state transition. Keep an ordinary
    // PostToolUse read-only even when the state file does not exist yet.
    let stateDirty = applyDetectedRole(event, sid, state) && state.role === 'subagent';
    let childBackground;
    const isSub = state.role === 'subagent';
    const targetSid = isSub ? (state.rootSid || state.parentSid) : sid;
    let targetState = null;

    if (isSub) {
      if (!targetSid) {
        if (stateDirty) saveToolMetadata(session, sid, state);
        return true;
      }
      if (claimChildOnRoot(targetSid, sid, state)) stateDirty = true;
      targetState = readState(targetSid);
      if (!targetState) return true;
      if (readFailed(targetState)) return false;
      if (!targetState.active || !matchesParent(targetState, sid, state)) {
        if (stateDirty) saveToolMetadata(session, sid, state);
        return true;
      }
    }

    // A main-session tool can check its call id without a publication just
    // to prune metadata. Every state writer prunes the bounded pre-tool list.
    const consumes = isSub || tc.name === 'invoke_subagent' || tc.name === 'manage_subagents';
    let hadPretool = !consumes && isSafePropKey(tcId) && hasOwn(state.pretoolIds, tcId) &&
      state.pretoolIds[tcId] >= now - PRETOOL_TTL_MS;
    const pending = consumes && pendingPretoolChange(state, tcId, now);
    if (pending) {
      const consumed = withOwnerState(session, sid, state, (fresh, publish) => {
        const change = pendingPretoolChange(fresh, tcId, now);
        if (!change) return;
        fresh.pretoolIds = change.ids;
        mergeIdentity(fresh, state);
        return publish(fresh) && change;
      });
      hadPretool = consumed === false ? pending.had : Boolean(consumed && consumed.had);
      if (consumed) stateDirty = false;
    }

    if (!isSub) base.turnV1 ||= state.activeTurn;
    const targetBase = isSub
      ? { session_id: targetSid, cwd: targetState.project || proj, app: 'antigravity', turnV1: targetState.activeTurn }
      : base;
    const mapped = mapTool(tc);
    const toolResp = mapped.tool_name === 'Bash' ? extractToolResponse(event) : undefined;

    if (event.error || ev === 'PostToolUseFailure') {
      const rec = {
        ...targetBase,
        hook_event_name: 'PostToolUseFailure',
        tool_name: mapped.tool_name,
        tool_input: mapped.tool_input,
        error: event.error,
      };
      if (mapped.tool_name === 'Bash') rec.tool_response = toolResp || { exit_code: 1 };
      if (stateDirty) saveToolMetadata(session, sid, state);
      return append([rec]);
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
    const post = {
      ...targetBase,
      hook_event_name: 'PostToolUse',
      tool_name: mapped.tool_name,
      tool_input: mapped.tool_input,
    };
    if (toolResp) post.tool_response = toolResp;
    batch.push(post);

    const args = (tc.args && typeof tc.args === 'object') ? tc.args : {};

    if (tc.name === 'invoke_subagent') {
      const agentType = argStr(args, 'Role', 'TypeName') || 'subagent';
      const spawnedCid = extractSpawnedChildSid(event);
      const named = spawnedCid && spawnedCid !== targetSid && isSafePropKey(spawnedCid);
      const registration = withOwnerState(session, targetSid, targetState || state, (owner, publish) => {
        if (staleTurn(owner, targetBase.turnV1) || (isSub && !matchesParent(owner, sid, state))) return REJECTED_TOOL;
        if (owner.finished || owner.stopClaim) return;
        if (named && owner.stoppedChildren.includes(spawnedCid)) return;
        if (named && hasOwn(owner.activeChildren, spawnedCid) && claimed(owner, owner.activeChildren[spawnedCid])) return;
        if (!isSub) {
          mergeIdentity(owner, state);
          owner.active = true;
          owner.activeTurn = owner.activeTurn || turn;
          owner.project = owner.project || proj;
          owner.pendingBg = true;
        }
        const child = newRegistration(agentType, Boolean(named));
        if (named) {
          if (hasOwn(owner.activeChildren, spawnedCid) && !isChildRegistered(owner.activeChildren[spawnedCid])) {
            owner.pendingSubagents.push(owner.activeChildren[spawnedCid]);
          }
          owner.activeChildren[spawnedCid] = child;
        } else {
          owner.pendingSubagents.push(child);
        }
        owner.lastBgAt = now;
        return publish(owner) && child;
      }, owner => {
        // Never register on a successor. Only its own live binding can
        // authorize forwarding the prepared tool rows across a handoff.
        if (!owner.active || owner.finished || !targetBase.turnV1 || owner.activeTurn !== targetBase.turnV1 ||
            owner.finishedTurns.includes(targetBase.turnV1) || (isSub && !matchesParent(owner, sid, state)))
          return REJECTED_TOOL;
      });
      if (registration === REJECTED_TOOL) return true;
      if (registration) {
        if (named) publishChildBinding(session, targetSid, sid, spawnedCid, registration);
        batch.push({ ...targetBase, hook_event_name: 'SubagentStart', agent_type: agentType });
        if (isSub) {
          childBackground = true;
          stateDirty = true;
        }
      }
      if (!isSub) stateDirty = false;
    } else if (tc.name === 'manage_subagents') {
      const action = strField(args.Action);
      if (action === 'kill_all' || action === 'kill') {
        const result = withOwnerState(session, targetSid, targetState || state, (owner, publish) => {
          if (owner.finished || staleTurn(owner, targetBase.turnV1) || (isSub && !matchesParent(owner, sid, state))) return;
          const changes = stopManagedChildren(owner, action, args.ConversationIds);
          if (!changes) return;
          if (!isSub) {
            mergeIdentity(owner, state);
            owner.activeTurn = owner.activeTurn || turn;
          }
          return publish(owner) && changes;
        });
        if (result) {
          for (const agentType of result.stopped)
            batch.push({ ...targetBase, hook_event_name: 'SubagentStop', agent_type: agentType });
          if (!isSub) stateDirty = false;
          else if (!state.otherBg && (action === 'kill_all' || result.empty)) {
            childBackground = false;
            stateDirty = true;
          }
        }
      }
    } else if (isOtherBackgroundTool(tc.name, args, event, isSub, state)) {
      withOwnerState(session, sid, state, (fresh, publish) => {
        if (fresh.stopClaim || (!isSub && (fresh.finished || staleTurn(fresh, turn)))) return;
        mergeIdentity(fresh, state);
        fresh.active = true;
        if (!isSub) fresh.activeTurn = fresh.activeTurn || turn;
        fresh.project = fresh.project || proj;
        fresh.pendingBg = true;
        fresh.otherBg = true;
        fresh.lastBgAt = now;
        return publish(fresh);
      });
      stateDirty = false;
    }

    if (stateDirty) {
      withOwnerState(session, sid, state, (fresh, publish) => {
        mergeIdentity(fresh, state);
        if (childBackground) {
          fresh.active = true;
          fresh.pendingBg = true;
          fresh.lastBgAt = Math.max(fresh.lastBgAt, now);
        } else if (childBackground === false && !fresh.otherBg) fresh.pendingBg = false;
        return publish(fresh);
      });
    }
    return append(batch);
  }

  if (ev === 'Stop') {
    const state = readState(sid, false, turn);
    if (!state) return true;
    if (readFailed(state)) return false;
    applyDetectedRole(event, sid, state);
    const hasExplicitFullyIdle = typeof event.fullyIdle === 'boolean';
    const now = Date.now();
    const isCanceled = event.terminationReason === 'USER_CANCELED';
    const isError = event.terminationReason === 'ERROR' || Boolean(event.error);
    // Proto3 may omit fullyIdle=false. An explicit true always completes.
    const waiting = cur => !isCanceled && !isError && (event.fullyIdle === false ||
      (!hasExplicitFullyIdle && (!cur.lastBgAt || now - cur.lastBgAt < BG_WAIT_TTL_MS) &&
        (cur.pendingBg || (cur.sawChildStop && totalSubagents(cur) > 0))));

    if (state.role === 'subagent') {
      const targetSid = state.rootSid || state.parentSid;
      if (waiting(state)) {
        return withOwnerState(session, sid, state, (child, publish) => {
          mergeIdentity(child, state);
          child.active = true;
          child.waitingBg = true;
          return publish(child);
        }) !== false;
      }
      if (targetSid) {
        if (!isSafePropKey(sid) || targetSid === sid) return true;
        const observed = session.observeRoot(targetSid);
        if (!observed) return true;
        if (readFailed(observed)) return false;
        const settlement = withOwnerState(session, targetSid, observed, (root, publish) => {
          // An initially missing or legacy child can have acquired an explicit
          // binding even before the first root read. Do not adopt it retroactively.
          if (!state.parentOwnerGen && !state.parentRegistrationId) {
            const current = readState(sid);
            if (!current) return;
            if (readFailed(current)) return false;
            if (!sameOwner(current, state) || current.parentOwnerGen || current.parentRegistrationId) return;
          }
          const child = selectChild(root, observed, sid, state);
          if (child === false) return;
          if (child) return stageSettlement(root, publish, false, root.activeTurn, child);
          if (!root.active) return;
          // An early Stop without a registration leaves a same-turn tombstone.
          addStoppedChild(root, sid);
          return publish(root) && { owner: root, targets: [] };
        });
        if (!settlement) return settlement !== false;
        const child = settlement.targets[0];
        if (child) {
          const batch = isCanceled ? [] : [{
            session_id: targetSid, cwd: settlement.owner.project || proj, turnV1: settlement.turn,
            app: 'antigravity', hook_event_name: 'SubagentStop', agent_type: childEntryType(child),
          }];
          const delivered = deliverSettlement(session, targetSid, settlement, batch, opts);
          if (!delivered) return delivered !== false;
        }
        bindChild(state, targetSid, settlement.owner, child);
      }
      withOwnerState(session, sid, state, (child, publish) => {
        mergeIdentity(child, state);
        child.active = false;
        child.waitingBg = false;
        child.pendingBg = false;
        child.otherBg = false;
        child.stoppedForParent = true;
        return publish(child);
      });
      return true;
    }

    return withStateLock(sid, locked => {
      const settlement = withLatestState(session, sid, (latest, publish) => {
        // A cold Stop can complete an absent owner, never a prompt published
        // during lock acquisition. This also fences unnumbered waits/errors.
        if (latest.stopClaim) return;
        if (latest.finished && !latest.active && totalSubagents(latest)) {
          // Recovering the terminal receipt may have just closed this exact
          // generation, leaving a previously foreign child lease to drain.
          if (!sameOwner(latest, state) && !(state.ownerGen && state.ownerGen === latest.ownerGen && sameTurn(latest, state))) return;
          if ((turn && turn !== latest.activeTurn) || waiting(latest)) return;
          // Recover a failed/expired child lease without repeating the parent.
          return stageSettlement(latest, publish, false, latest.activeTurn);
        }
        if (!sameOwner(latest, state) || staleTurn(latest, turn)) return;
        if (!turn && sid && latest.finished && !latest.active && !isCanceled && !isError) return;
        mergeIdentity(latest, state);
        if (!waiting(latest)) return stageSettlement(latest, publish, true, turn || latest.activeTurn);
        latest.active = true;
        latest.activeTurn = turn || latest.activeTurn;
        latest.waitingBg = true;
        latest.project = latest.project || proj;
        return publish(latest);
      });
      if (!settlement || settlement === true) return settlement !== false;
      base.turnV1 = settlement.turn;

      const batch = isCanceled ? [] : settlement.targets.map(child => ({
        ...base,
        hook_event_name: 'SubagentStop',
        agent_type: childEntryType(child),
      }));
      if (!settlement.terminal) return deliverSettlement(session, sid, settlement, batch, opts, locked) !== false;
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

      return deliverSettlement(session, sid, settlement, batch, opts, locked) !== false;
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
    const session = stateSession();
    try {
      forward(event || {}, defaultExe(), undefined, session);
    } catch {
      // Never break Antigravity execution on hook bridge errors.
    }
    try {
      session.cleanupOldStates();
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
  cleanupOldStates: now => stateSession().cleanupOldStates(now),
  stateFile,
  stateDir,
  writeStateAtomic: (file, obj, modified) => publishState(files.writePrivate, file, obj, modified),
  withStateLock: (sid, fn) => stateSession().withStateLock(sid, fn),
  detectRole,
  SAFE_PRETOOL_NAMES,
  TRUSTED_MCP_SERVER,
  READONLY_MCP_TOOLS,
  CODEX_MCP_TOOLS,
};
