// Antigravity sends one camelCase event on stdin and expects JSON on stdout.
// Write mapped lifecycle events directly to events.jsonl (<5ms) without ever blocking Antigravity.
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { appendEvents, defaultExe, baseName } = require('./pet-event.cjs');

const IGNORED_TOOLS = new Set(['update_focus']);
const STATE_PREFIX = 'firefly-agy-';
const STATE_TTL_MS = 24 * 60 * 60 * 1000;
const BG_WAIT_TTL_MS = 2 * 60 * 60 * 1000;
const HEAD_READ_BYTES = 1024;
const MAX_MSG_SCAN = 6;
const MAX_MSG_JSON_BYTES = 512 * 1024;

function strField(v) {
  return typeof v === 'string' ? v : '';
}

function projectName(event) {
  const dir = event.cwd || (Array.isArray(event.workspacePaths) && event.workspacePaths[0]) || '';
  return baseName(dir) || '会话';
}

function stateFile(sid) {
  const safe = String(sid || 'default').replace(/[^a-zA-Z0-9_-]/g, '_').slice(0, 48);
  return path.join(os.tmpdir(), STATE_PREFIX + safe + '.json');
}

function defaultState() {
  return {
    active: false,
    lastInput: '',
    lastInvocationNum: null,
    project: '',
    subagents: [],
    waitingBg: false,
    pendingBg: false,
    otherBg: false,
    sawChildStop: false,
    lastBgAt: 0,
    role: '',
    parentSid: '',
    rootSid: '',
    stoppedForParent: false,
  };
}

function readState(sid) {
  const base = defaultState();
  try {
    const parsed = JSON.parse(fs.readFileSync(stateFile(sid), 'utf8'));
    if (!parsed || typeof parsed !== 'object') return base;
    return {
      active: Boolean(parsed.active),
      lastInput: strField(parsed.lastInput),
      lastInvocationNum: typeof parsed.lastInvocationNum === 'number' && Number.isFinite(parsed.lastInvocationNum)
        ? parsed.lastInvocationNum
        : null,
      project: strField(parsed.project),
      subagents: Array.isArray(parsed.subagents) ? parsed.subagents.filter((x) => typeof x === 'string') : [],
      waitingBg: Boolean(parsed.waitingBg),
      pendingBg: Boolean(parsed.pendingBg),
      otherBg: Boolean(parsed.otherBg),
      sawChildStop: Boolean(parsed.sawChildStop),
      lastBgAt: typeof parsed.lastBgAt === 'number' && Number.isFinite(parsed.lastBgAt) ? parsed.lastBgAt : 0,
      role: parsed.role === 'main' || parsed.role === 'subagent' ? parsed.role : '',
      parentSid: strField(parsed.parentSid),
      rootSid: strField(parsed.rootSid),
      stoppedForParent: Boolean(parsed.stoppedForParent),
    };
  } catch {
    return base;
  }
}

function cleanupOldStates(nowMs) {
  try {
    const dir = os.tmpdir();
    const entries = fs.readdirSync(dir);
    const cutoff = (Number.isFinite(nowMs) ? nowMs : Date.now()) - STATE_TTL_MS;
    for (const name of entries) {
      if (!name.startsWith(STATE_PREFIX) || !name.endsWith('.json')) continue;
      const full = path.join(dir, name);
      try {
        const st = fs.statSync(full);
        if (st.mtimeMs < cutoff) fs.unlinkSync(full);
      } catch {}
    }
  } catch {}
}

function writeState(sid, state) {
  try {
    fs.writeFileSync(stateFile(sid), JSON.stringify(state), 'utf8');
  } catch {}
  cleanupOldStates();
}

function clearState(sid) {
  try {
    fs.unlinkSync(stateFile(sid));
  } catch {}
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
  const art = strField(event.artifactDirectoryPath);
  if (art) return art;
  const tp = strField(event.transcriptPath);
  if (!tp) return '';
  const logsDir = path.dirname(tp);
  const sysDir = path.dirname(logsDir);
  if (path.basename(logsDir) === 'logs' && path.basename(sysDir) === '.system_generated') {
    return path.dirname(sysDir);
  }
  return '';
}

function resolveTranscriptPath(event) {
  const tp = strField(event.transcriptPath);
  if (tp) return tp;
  const art = strField(event.artifactDirectoryPath);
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
      return null;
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

function extractQuestion(args) {
  if (Array.isArray(args.questions) && args.questions.length > 0) {
    const first = args.questions[0];
    if (first && typeof first.question === 'string' && first.question) return first.question;
  }
  return String(args.question || args.Prompt || '等待回答');
}

function mapTool(toolCall) {
  const rawName = (toolCall && typeof toolCall.name === 'string') ? toolCall.name : '';
  const args = (toolCall && toolCall.args && typeof toolCall.args === 'object') ? toolCall.args : {};

  if (rawName.startsWith('browser_') || rawName === 'open_browser_url') {
    const url = String(args.Url || args.url || '');
    if (/^https?:\/\//i.test(url)) {
      return { tool_name: 'WebFetch', tool_input: { url } };
    }
    return {
      tool_name: rawName,
      tool_input: { description: String(args.TaskName || args.Description || args.description || url || rawName) },
    };
  }

  switch (rawName) {
    case 'run_command':
      return {
        tool_name: 'Bash',
        tool_input: {
          command: String(args.CommandLine || ''),
          description: String(args.toolSummary || ''),
        },
      };
    case 'read_file':
    case 'view_file':
    case 'view_file_outline':
    case 'view_code_item':
      return {
        tool_name: 'Read',
        tool_input: { file_path: String(args.Path || args.AbsolutePath || args.File || '') },
      };
    case 'edit_file':
    case 'replace_file_content':
    case 'multi_replace_file_content':
      return {
        tool_name: 'Edit',
        tool_input: { file_path: String(args.Path || args.TargetFile || '') },
      };
    case 'write_file':
    case 'write_to_file':
      return {
        tool_name: 'Write',
        tool_input: { file_path: String(args.Path || args.TargetFile || '') },
      };
    case 'grep_search':
    case 'find_by_name':
    case 'list_dir':
      return {
        tool_name: 'Grep',
        tool_input: { pattern: String(args.Query || args.Pattern || args.SearchPath || args.DirectoryPath || '') },
      };
    case 'search_web':
      return {
        tool_name: 'WebSearch',
        tool_input: { query: String(args.query || '') },
      };
    case 'search_marketplace':
      return {
        tool_name: 'WebSearch',
        tool_input: {
          query: Array.isArray(args.queries) ? args.queries.join(' ') : String(args.query || ''),
        },
      };
    case 'read_url_content':
      return {
        tool_name: 'WebFetch',
        tool_input: { url: String(args.Url || args.url || '') },
      };
    case 'invoke_subagent':
      return {
        tool_name: 'Agent',
        tool_input: {
          description: String(args.Role || args.TypeName || ''),
          subagent_type: String(args.TypeName || ''),
        },
      };
    case 'manage_subagents':
      return {
        tool_name: 'manage_subagents',
        tool_input: { description: String(args.Action || '') },
      };
    case 'run_workflow':
      return {
        tool_name: 'Agent',
        tool_input: {
          description: String(args.Description || baseName(String(args.ScriptPath || '')) || '工作流'),
        },
      };
    case 'manage_task': {
      const action = String(args.Action || '');
      const taskId = String(args.TaskId || '');
      return {
        tool_name: 'manage_task',
        tool_input: { description: (action + (taskId ? ' ' + taskId : '')).trim() },
      };
    }
    case 'command_status':
    case 'send_command_input':
      return {
        tool_name: 'manage_task',
        tool_input: { description: String(args.CommandId || rawName) },
      };
    case 'ask_question':
      return {
        tool_name: 'ask_question',
        tool_input: { description: extractQuestion(args) },
      };
    case 'send_message':
      return {
        tool_name: 'send_message',
        tool_input: { description: String(args.Recipient ? '发给 ' + args.Recipient : '') },
      };
    case 'update_steps':
      return { tool_name: 'TodoWrite', tool_input: {} };
    case 'generate_image':
      return {
        tool_name: 'Write',
        tool_input: { file_path: String(args.ImageName || 'image') },
      };
    default:
      return {
        tool_name: rawName,
        tool_input: { description: String(args.toolSummary || args.description || args.Description || args.Path || '') },
      };
  }
}

function responseFor(eventName) {
  if (eventName === 'Stop') return { decision: 'allow' };
  return {};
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
    return !(typeof args.WaitMsBeforeAsync === 'number' && args.WaitMsBeforeAsync > 0);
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
  const base = { session_id: sid, cwd: proj, app: 'antigravity' };
  const opts = { exe, data };

  if (ev === 'SessionStart') {
    clearState(sid);
    const state = defaultState();
    applyDetectedRole(event, sid, state);
    if (state.role === 'subagent') {
      state.active = true;
      state.project = proj;
      writeState(sid, state);
      return true;
    }
    if (state.role === 'main') {
      state.project = proj;
      writeState(sid, state);
    }
    return appendEvents([{ ...base, hook_event_name: 'SessionStart', source: 'startup' }], opts);
  }

  if (ev === 'PreInvocation') {
    const state = readState(sid);
    const roleChanged = applyDetectedRole(event, sid, state);
    const invNum = typeof event.invocationNum === 'number' && Number.isFinite(event.invocationNum)
      ? event.invocationNum
      : 0;

    if (state.role === 'subagent') {
      const dirty = roleChanged || !state.active || state.waitingBg || state.pendingBg || state.otherBg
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
    const inputChanged = input !== '' && input !== state.lastInput;

    // Resuming the same turn after waiting for background subagents/tasks:
    // even when invocationNum resets to 0/1, do not re-emit UserPromptSubmit unless user sent a new prompt.
    if (state.active && state.waitingBg && !inputChanged) {
      state.waitingBg = false;
      state.pendingBg = false;
      state.otherBg = false;
      state.lastInvocationNum = invNum;
      state.project = proj;
      writeState(sid, state);
      return true;
    }

    const invReset = typeof state.lastInvocationNum === 'number' && invNum < state.lastInvocationNum;
    const isNewTurn = !state.active || inputChanged || (!state.waitingBg && invReset);
    if (!isNewTurn) {
      if (roleChanged || state.lastInvocationNum !== invNum || state.project !== proj) {
        state.lastInvocationNum = invNum;
        state.project = proj;
        writeState(sid, state);
      }
      return true;
    }

    const wasActive = state.active;
    state.active = true;
    state.waitingBg = false;
    state.pendingBg = false;
    state.otherBg = false;
    state.sawChildStop = false;
    state.lastInput = input || (wasActive ? state.lastInput : '');
    state.lastInvocationNum = invNum;
    state.project = proj;
    writeState(sid, state);
    return appendEvents([{ ...base, hook_event_name: 'UserPromptSubmit' }], opts);
  }

  if (ev === 'PostToolUse') {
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
      targetState = readState(targetSid);
      if (!targetState.active) {
        if (stateDirty) writeState(sid, state);
        return true;
      }
    }

    const targetBase = isSub
      ? { session_id: targetSid, cwd: targetState.project || proj, app: 'antigravity' }
      : base;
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
      if (stateDirty) writeState(sid, state);
      return appendEvents([rec], opts);
    }

    const batch = [
      {
        ...targetBase,
        hook_event_name: 'PreToolUse',
        tool_name: mapped.tool_name,
        tool_input: mapped.tool_input,
      },
      {
        ...targetBase,
        hook_event_name: 'PostToolUse',
        tool_name: mapped.tool_name,
        tool_input: mapped.tool_input,
        ...(toolResp ? { tool_response: toolResp } : {}),
      },
    ];

    const args = (tc.args && typeof tc.args === 'object') ? tc.args : {};
    const now = Date.now();

    if (tc.name === 'invoke_subagent') {
      const agentType = String(args.Role || args.TypeName || 'subagent');
      batch.push({ ...targetBase, hook_event_name: 'SubagentStart', agent_type: agentType });
      if (isSub) {
        targetState.subagents.push(agentType);
        targetState.lastBgAt = now;
        writeState(targetSid, targetState);
        state.active = true;
        state.pendingBg = true;
        state.lastBgAt = now;
        stateDirty = true;
      } else {
        state.active = true;
        state.project = state.project || proj;
        state.subagents.push(agentType);
        state.pendingBg = true;
        state.lastBgAt = now;
        stateDirty = true;
      }
    } else if (tc.name === 'manage_subagents') {
      const action = strField(args.Action);
      const owner = isSub ? targetState : state;
      let removed = false;
      if (action === 'kill_all') {
        for (const agentType of owner.subagents) {
          batch.push({ ...targetBase, hook_event_name: 'SubagentStop', agent_type: agentType });
        }
        if (owner.subagents.length > 0 || owner.pendingBg) removed = true;
        owner.subagents = [];
        if (!owner.otherBg) owner.pendingBg = false;
      } else if (action === 'kill') {
        const count = Array.isArray(args.ConversationIds) && args.ConversationIds.length > 0
          ? args.ConversationIds.length
          : 1;
        const n = Math.min(count, owner.subagents.length);
        for (let i = 0; i < n; i++) {
          batch.push({ ...targetBase, hook_event_name: 'SubagentStop', agent_type: owner.subagents.pop() });
        }
        if (n > 0) removed = true;
        if (owner.subagents.length === 0 && !owner.otherBg) owner.pendingBg = false;
      }
      if (removed) {
        if (isSub) {
          writeState(targetSid, targetState);
          if (!state.otherBg && (action === 'kill_all' || owner.subagents.length === 0)) {
            state.pendingBg = false;
            stateDirty = true;
          }
        } else {
          stateDirty = true;
        }
      }
    } else if (isOtherBackgroundTool(tc.name, args, event, isSub, state)) {
      state.active = true;
      state.project = state.project || proj;
      state.pendingBg = true;
      state.otherBg = true;
      state.lastBgAt = now;
      stateDirty = true;
    }

    if (stateDirty) writeState(sid, state);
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
        const rootState = readState(targetSid);
        if (rootState.subagents.length > 0) {
          const agentType = rootState.subagents.pop();
          rootState.sawChildStop = true;
          rootState.lastBgAt = now;
          writeState(targetSid, rootState);
          if (!isCanceled) {
            batch.push({
              session_id: targetSid,
              cwd: rootState.project || proj,
              app: 'antigravity',
              hook_event_name: 'SubagentStop',
              agent_type: agentType,
            });
          }
        }
      }
      state.active = false;
      state.waitingBg = false;
      state.pendingBg = false;
      state.otherBg = false;
      state.stoppedForParent = true;
      writeState(sid, state);
      return batch.length > 0 ? appendEvents(batch, opts) : true;
    }

    if (isCanceled) {
      clearState(sid);
      return true;
    }

    if (isError) {
      clearState(sid);
      const batch = [];
      for (const agentType of state.subagents) {
        batch.push({ ...base, hook_event_name: 'SubagentStop', agent_type: agentType });
      }
      batch.push({
        ...base,
        hook_event_name: 'StopFailure',
        error: event.error || event.terminationReason || '执行出错',
      });
      return appendEvents(batch, opts);
    }

    // Proto3 protojson may omit fullyIdle when false; fall back to pendingBg / remaining active children.
    // An explicit fullyIdle === true always completes so the pet never gets stuck.
    const inferredWaiting = !hasExplicitFullyIdle && bgFresh && (
      state.pendingBg || (state.sawChildStop && state.subagents.length > 0)
    );
    if (event.fullyIdle === false || inferredWaiting) {
      state.active = true;
      state.waitingBg = true;
      state.project = state.project || proj;
      writeState(sid, state);
      return true;
    }

    clearState(sid);
    const batch = [];
    for (const agentType of state.subagents) {
      batch.push({ ...base, hook_event_name: 'SubagentStop', agent_type: agentType });
    }
    batch.push({ ...base, hook_event_name: 'Stop' });
    return appendEvents(batch, opts);
  }

  return true;
}

if (require.main === module) {
  let eventName = '';
  try {
    const raw = fs.readFileSync(0, 'utf8');
    const event = raw.trim() ? JSON.parse(raw) : {};
    eventName = strField(event.hookEventName);
    const exe = defaultExe();
    forward(event, exe);
  } catch {
    // Never break Antigravity execution on hook bridge errors.
  }
  process.stdout.write(JSON.stringify(responseFor(eventName)) + '\n');
}

module.exports = { forward, mapTool, responseFor, cleanupOldStates, stateFile, detectRole };
