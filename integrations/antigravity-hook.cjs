// Antigravity sends one camelCase event on stdin and expects JSON on stdout.
// Write mapped lifecycle events directly to events.jsonl (<5ms) without ever blocking Antigravity.
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { appendEvents, defaultExe, baseName } = require('./pet-event.cjs');

const IGNORED_TOOLS = new Set(['update_focus']);
const STATE_PREFIX = 'firefly-agy-';
const STATE_TTL_MS = 24 * 60 * 60 * 1000;

function projectName(event) {
  const dir = event.cwd || (Array.isArray(event.workspacePaths) && event.workspacePaths[0]) || '';
  return baseName(dir) || '会话';
}

function stateFile(sid) {
  const safe = String(sid || 'default').replace(/[^a-zA-Z0-9_-]/g, '_').slice(0, 48);
  return path.join(os.tmpdir(), STATE_PREFIX + safe + '.json');
}

function readState(sid) {
  try {
    const parsed = JSON.parse(fs.readFileSync(stateFile(sid), 'utf8'));
    return {
      active: Boolean(parsed && parsed.active),
      lastInput: typeof (parsed && parsed.lastInput) === 'string' ? parsed.lastInput : '',
      subagents: Array.isArray(parsed && parsed.subagents) ? parsed.subagents : [],
    };
  } catch {
    return { active: false, lastInput: '', subagents: [] };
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

function forward(event, exe, data) {
  const ev = typeof event.hookEventName === 'string' ? event.hookEventName : '';
  const sid = typeof event.conversationId === 'string' ? event.conversationId : '';
  const base = { session_id: sid, cwd: projectName(event), app: 'antigravity' };
  const opts = { exe, data };

  if (ev === 'SessionStart') {
    clearState(sid);
    return appendEvents([{ ...base, hook_event_name: 'SessionStart', source: 'startup' }], opts);
  }

  if (ev === 'PreInvocation') {
    const state = readState(sid);
    const input = typeof event.lastUserInput === 'string' ? event.lastUserInput : '';
    const isNewTurn = !state.active
      || (typeof event.invocationNum === 'number' && event.invocationNum <= 1)
      || (input !== '' && input !== state.lastInput);
    if (!isNewTurn) return true;
    writeState(sid, { active: true, lastInput: input, subagents: state.subagents });
    return appendEvents([{ ...base, hook_event_name: 'UserPromptSubmit' }], opts);
  }

  if (ev === 'PostToolUse') {
    const tc = event.toolCall;
    if (!tc || typeof tc.name !== 'string' || IGNORED_TOOLS.has(tc.name)) return true;
    const mapped = mapTool(tc);
    const toolResp = mapped.tool_name === 'Bash' ? extractToolResponse(event) : undefined;
    if (event.error) {
      const rec = {
        ...base,
        hook_event_name: 'PostToolUseFailure',
        tool_name: mapped.tool_name,
        tool_input: mapped.tool_input,
        error: event.error,
      };
      if (mapped.tool_name === 'Bash') rec.tool_response = toolResp || { exit_code: 1 };
      return appendEvents([rec], opts);
    }
    const batch = [
      {
        ...base,
        hook_event_name: 'PreToolUse',
        tool_name: mapped.tool_name,
        tool_input: mapped.tool_input,
      },
      {
        ...base,
        hook_event_name: 'PostToolUse',
        tool_name: mapped.tool_name,
        tool_input: mapped.tool_input,
        ...(toolResp ? { tool_response: toolResp } : {}),
      },
    ];
    if (tc.name === 'invoke_subagent') {
      const args = (tc.args && typeof tc.args === 'object') ? tc.args : {};
      const agentType = String(args.Role || args.TypeName || 'subagent');
      batch.push({ ...base, hook_event_name: 'SubagentStart', agent_type: agentType });
      const state = readState(sid);
      state.subagents.push(agentType);
      writeState(sid, state);
    }
    return appendEvents(batch, opts);
  }

  if (ev === 'Stop') {
    const state = readState(sid);
    clearState(sid);
    if (event.terminationReason === 'USER_CANCELED') return true;
    const batch = [];
    for (const agentType of state.subagents) {
      batch.push({ ...base, hook_event_name: 'SubagentStop', agent_type: agentType });
    }
    if (event.terminationReason === 'ERROR' || event.error) {
      batch.push({
        ...base,
        hook_event_name: 'StopFailure',
        error: event.error || event.terminationReason || '执行出错',
      });
      return appendEvents(batch, opts);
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
    eventName = typeof event.hookEventName === 'string' ? event.hookEventName : '';
    const exe = defaultExe();
    forward(event, exe);
  } catch {
    // Never break Antigravity execution on hook bridge errors.
  }
  process.stdout.write(JSON.stringify(responseFor(eventName)) + '\n');
}

module.exports = { forward, mapTool, responseFor, cleanupOldStates, stateFile };
