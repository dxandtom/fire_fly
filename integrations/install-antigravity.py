"""Register the Antigravity bridge in ~/.gemini/config/hooks.json on Windows."""
import json
import os
from pathlib import Path
import shutil
import sys
sys.dont_write_bytecode = True
from _hook_files import publish_settings, read_snapshot

HOOK_NAME = "firefly-pet"
# Per Antigravity hooks.md, matcher regexes match full tool names (e.g. "run_command|view_file").
DEFAULT_PRETOOL_MATCHER = "ask_question|invoke_subagent"
MCP_PRETOOL_MATCHER = "ask_question|invoke_subagent|call_mcp_tool"
UNSAFE_CMD_CHARS = set('%"!$&`\r\n\0')


args = sys.argv[1:]
unknown = [a for a in args if a not in ("--uninstall", "--with-mcp-pretool")]
if unknown:
    raise SystemExit(f"Unknown argument(s): {' '.join(unknown)}")

home = Path(os.path.abspath(os.environ.get("ANTIGRAVITY_CONFIG_HOME") or Path.home() / ".gemini" / "config"))
config = home / "hooks.json"
uninstall = "--uninstall" in args
with_mcp_pretool = "--with-mcp-pretool" in args

hook_entry = None
if not uninstall:
    exe = Path.home() / ".claude/firefly-pet/app/FireflyPet.exe"
    node = shutil.which("node")
    if not exe.is_file() or not node:
        raise SystemExit("Install FireflyPet and Node.js first.")

    bridge = Path(__file__).with_name("antigravity-hook.cjs").resolve()
    bridge_posix = bridge.as_posix()
    if not bridge.is_file():
        raise SystemExit(f"Hook bridge not found: {bridge_posix}")
    if any(ch in UNSAFE_CMD_CHARS for ch in bridge_posix):
        raise SystemExit(f"Unsafe character in hook bridge path: {bridge_posix}")

    command = f'node "{bridge_posix}"'

    def make_handler(event_name: str) -> dict:
        return {"type": "command", "command": f"{command} --event {event_name}", "timeout": 5}

    pretool_matcher = MCP_PRETOOL_MATCHER if with_mcp_pretool else DEFAULT_PRETOOL_MATCHER
    hook_entry = {
        "enabled": True,
        "SessionStart": [make_handler("SessionStart")],
        "PreInvocation": [make_handler("PreInvocation")],
        "PreToolUse": [{"matcher": pretool_matcher, "hooks": [make_handler("PreToolUse")]}],
        "PostToolUse": [{"matcher": "*", "hooks": [make_handler("PostToolUse")]}],
        "Stop": [make_handler("Stop")],
    }

original_meta, original = read_snapshot(config)
settings = json.loads(original.decode("utf-8-sig")) if (original is not None and original.strip()) else {}
if not isinstance(settings, dict):
    raise SystemExit("Invalid hooks.json: top-level value must be a JSON object.")

if uninstall:
    if HOOK_NAME not in settings:
        print("Not installed.")
        raise SystemExit(0)
    del settings[HOOK_NAME]
else:
    if settings.get(HOOK_NAME) == hook_entry:
        print("Already installed.")
        raise SystemExit(0)
    settings[HOOK_NAME] = hook_entry

publish_settings(config, settings, original_meta, original)
print("Uninstalled FireflyPet Antigravity hooks." if uninstall else "Installed FireflyPet Antigravity hooks.")
