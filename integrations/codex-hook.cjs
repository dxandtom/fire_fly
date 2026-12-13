// Codex sends one event on stdin. Write directly to events.jsonl (<5ms).
const { appendEvents, defaultExe, baseName, normalizeWinPath, readStdinBounded, turnId } = require('./pet-event.cjs');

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
  const rawCwd = typeof ev.cwd === 'string' ? normalizeWinPath(ev.cwd) : '';
  const record = {
    cwd: baseName(rawCwd) || '会话',
    app: 'codex',
    turn: turnId(ev),
  };
  for (const key of STRING_FIELDS) {
    if (typeof ev[key] === 'string' && ev[key] !== '') {
      const val = key === 'transcript_path' ? normalizeWinPath(ev[key]) : ev[key];
      if (val) record[key] = val;
    }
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
    const input = readStdinBounded();
    if (input.ok) {
      const trimmed = input.raw.trim();
      const event = trimmed ? JSON.parse(trimmed) : {};
      if (event && typeof event === 'object' && !Array.isArray(event)) {
        forward(event, defaultExe());
      }
    }
  } catch {
    // Fail silently with exit code 0 to avoid breaking Codex hooks.
  }
}

module.exports = { forward };
