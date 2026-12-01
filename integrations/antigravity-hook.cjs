// Antigravity sends one camelCase event on stdin and expects JSON on stdout.
// Forward mapped lifecycle events to FireflyPet.exe --hook without ever blocking Antigravity.
const fs = require('node:fs');
const os = require('node:os');
const path = require('node:path');
const { spawnSync } = require('node:child_process');

const IGNORED_TOOLS = new Set(['update_focus']);

function projectTag(event) {
  const dir = event.cwd || (Array.isArray(event.workspacePaths) && event.workspacePaths[0]) || '';
  return '[Antigravity] ' + (path.basename(dir) || '会话');
}

function stateFile(sid) {
  const safe = String(sid || 'default').replace(/[^a-zA-Z0-9_-]/g, '_').slice(0, 48);
  return path.join(os.tmpdir(), 'firefly-agy-' + safe + '.json');
}

function readState(sid) {
  try {
    return JSON.parse(fs.readFileSync(stateFile(sid), 'utf8'));
  } catch {
    return { active: false, lastInput: '' };
  }
}

function writeState(sid, state) {
  try {
    fs.writeFileSync(stateFile(sid), JSON.stringify(state), 'utf8');
  } catch {}
}

function clearState(sid) {
  try {
    fs.unlinkSync(stateFile(sid));
  } catch {}
}

function mapTool(toolCall) {
  const rawName = (toolCall && typeof toolCall.name === 'string') ? toolCall.name : '';
  const args = (toolCall && toolCall.args && typeof toolCall.args === 'object') ? toolCall.args : {};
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
      return {
        tool_name: 'Read',
        tool_input: { file_path: String(args.Path || args.AbsolutePath || '') },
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
    case 'read_url_content':
      return {
        tool_name: 'WebFetch',
        tool_input: { url: String(args.Url || '') },
      };
    case 'invoke_subagent':
      return {
        tool_name: 'Agent',
        tool_input: { description: String(args.Role || args.TypeName || '') },
      };
    case 'update_steps':
      return { tool_name: 'TodoWrite', tool_input: {} };
    default:
      return {
        tool_name: rawName,
        tool_input: { description: String(args.toolSummary || args.description || args.Path || '') },
      };
  }
}

function sendRecord(record, exe, data) {
  const args = ['--hook'];
  if (data) args.push('--data', data);
  const result = spawnSync(exe, args, {
    input: JSON.stringify(record),
    windowsHide: true,
    timeout: 4000,
    stdio: ['pipe', 'ignore', 'ignore'],
  });
  return result.status === 0;
}

function responseFor(eventName) {
  if (eventName === 'Stop') return { decision: 'allow' };
  return {};
}

function forward(event, exe, data) {
  const ev = typeof event.hookEventName === 'string' ? event.hookEventName : '';
  const sid = typeof event.conversationId === 'string' ? event.conversationId : '';
  const base = { session_id: sid, cwd: projectTag(event) };

  if (ev === 'SessionStart') {
    clearState(sid);
    return sendRecord({ ...base, hook_event_name: 'SessionStart', source: 'startup' }, exe, data);
  }

  if (ev === 'PreInvocation') {
    const state = readState(sid);
    const input = typeof event.lastUserInput === 'string' ? event.lastUserInput : '';
    const isNewTurn = !state.active
      || (typeof event.invocationNum === 'number' && event.invocationNum <= 1)
      || (input !== '' && input !== state.lastInput);
    if (!isNewTurn) return true;
    writeState(sid, { active: true, lastInput: input });
    return sendRecord({ ...base, hook_event_name: 'UserPromptSubmit' }, exe, data);
  }

  if (ev === 'PostToolUse') {
    const tc = event.toolCall;
    if (!tc || typeof tc.name !== 'string' || IGNORED_TOOLS.has(tc.name)) return true;
    const mapped = mapTool(tc);
    if (event.error) {
      const rec = {
        ...base,
        hook_event_name: 'PostToolUseFailure',
        tool_name: mapped.tool_name,
        tool_input: mapped.tool_input,
        error: event.error,
      };
      if (mapped.tool_name === 'Bash') rec.tool_response = { exit_code: 1 };
      return sendRecord(rec, exe, data);
    }
    const ok1 = sendRecord({
      ...base,
      hook_event_name: 'PreToolUse',
      tool_name: mapped.tool_name,
      tool_input: mapped.tool_input,
    }, exe, data);
    const ok2 = sendRecord({
      ...base,
      hook_event_name: 'PostToolUse',
      tool_name: mapped.tool_name,
      tool_input: mapped.tool_input,
    }, exe, data);
    return ok1 && ok2;
  }

  if (ev === 'Stop') {
    clearState(sid);
    if (event.terminationReason === 'USER_CANCELED') return true;
    if (event.terminationReason === 'ERROR' || event.error) {
      return sendRecord({
        ...base,
        hook_event_name: 'StopFailure',
        error: event.error || event.terminationReason || '执行出错',
      }, exe, data);
    }
    return sendRecord({ ...base, hook_event_name: 'Stop' }, exe, data);
  }

  return true;
}

if (require.main === module) {
  let eventName = '';
  try {
    const raw = fs.readFileSync(0, 'utf8');
    const event = raw.trim() ? JSON.parse(raw) : {};
    eventName = typeof event.hookEventName === 'string' ? event.hookEventName : '';
    const exe = path.join(os.homedir(), '.claude', 'firefly-pet', 'app', 'FireflyPet.exe');
    if (fs.existsSync(exe)) forward(event, exe);
  } catch {
    // Never break Antigravity execution on hook bridge errors.
  }
  process.stdout.write(JSON.stringify(responseFor(eventName)) + '\n');
}

module.exports = { forward, mapTool, responseFor };
