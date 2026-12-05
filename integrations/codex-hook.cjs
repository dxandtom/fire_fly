// Codex sends one event on stdin. Write directly to events.jsonl (<5ms).
const fs = require('node:fs');
const { appendEvents, defaultExe, baseName } = require('./pet-event.cjs');

const STRING_FIELDS = [
  'hook_event_name',
  'session_id',
  'tool_name',
  'source',
  'reason',
  'agent_type',
  'notification_type',
  'message',
  'transcript_path',
];

function forward(event, exe, data) {
  const ev = (event && typeof event === 'object') ? event : {};
  const record = {
    cwd: baseName(ev.cwd || '') || '会话',
    app: 'codex',
  };
  for (const key of STRING_FIELDS) {
    if (typeof ev[key] === 'string' && ev[key] !== '') record[key] = ev[key];
  }
  if (ev.error != null && ev.error !== '') record.error = ev.error;
  if (ev.tool_input && typeof ev.tool_input === 'object') {
    record.tool_input = ev.tool_input;
  }
  if (record.tool_name === 'Bash' || record.tool_name === 'PowerShell') {
    const resp = ev.tool_response;
    if (resp && typeof resp === 'object') {
      const code = resp.exit_code ?? resp.exitCode ?? resp.returnCode;
      if (Number.isInteger(code)) record.tool_response = { exit_code: code };
    }
  }
  return appendEvents([record], { exe, data });
}

if (require.main === module) {
  try {
    const raw = fs.readFileSync(0, 'utf8');
    const event = raw.trim() ? JSON.parse(raw) : {};
    if (!forward(event, defaultExe())) process.exitCode = 1;
  } catch {
    process.exitCode = 1;
  }
}

module.exports = { forward };
