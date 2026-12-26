"""Register or remove the Codex bridge alongside existing user hooks on Windows."""
import json
import os
from pathlib import Path
import shutil
import sys
sys.dont_write_bytecode = True
from _hook_files import publish_settings, read_snapshot

EVENTS = (
    "SessionStart",
    "UserPromptSubmit",
    "PreToolUse",
    "PostToolUse",
    "PostToolUseFailure",
    "PermissionRequest",
    "Notification",
    "SubagentStart",
    "SubagentStop",
    "PreCompact",
    "Stop",
    "StopFailure",
    "SessionEnd",
)

home = Path(os.path.abspath(os.environ.get("CODEX_HOME") or Path.home() / ".codex"))
config = home / "hooks.json"
uninstall = "--uninstall" in sys.argv[1:]

if not uninstall:
    exe = Path.home() / ".claude/firefly-pet/app/FireflyPet.exe"
    node = shutil.which("node")
    if not exe.is_file() or not node:
        raise SystemExit("Install FireflyPet and Node.js first.")

bridge = Path(__file__).with_name("codex-hook.cjs").resolve()
command = f'node "{bridge.as_posix()}"'
original_meta, original = read_snapshot(config)
settings = json.loads(original.decode("utf-8-sig")) if original else {}

if uninstall:
    hooks = settings.get("hooks")
    if not isinstance(hooks, dict):
        print("Not installed.")
        raise SystemExit(0)
    removed = False
    for event in list(hooks.keys()):
        groups = hooks.get(event)
        if not isinstance(groups, list):
            continue
        new_groups = []
        for g in groups:
            if not isinstance(g, dict) or not isinstance(g.get("hooks"), list):
                new_groups.append(g)
                continue
            kept = [
                h for h in g["hooks"]
                if not (isinstance(h, dict) and (
                    h.get("command") == command
                    or (isinstance(h.get("command"), str) and "codex-hook.cjs" in h["command"])
                ))
            ]
            if len(kept) != len(g["hooks"]):
                removed = True
            if kept:
                g2 = dict(g)
                g2["hooks"] = kept
                new_groups.append(g2)
        if new_groups:
            hooks[event] = new_groups
        else:
            del hooks[event]
    if not removed:
        print("Not installed.")
        raise SystemExit(0)
else:
    hooks = settings.setdefault("hooks", {})
    for event in EVENTS:
        groups = hooks.setdefault(event, [])
        if any(
            isinstance(g, dict) and isinstance(g.get("hooks"), list)
            and any(isinstance(h, dict) and h.get("command") == command for h in g["hooks"])
            for g in groups
        ):
            continue
        groups.append({
            "hooks": [{
                "type": "command",
                "command": command,
                "timeout": 5,
                "async": event != "SessionEnd",
            }]
        })
    if original and settings == json.loads(original.decode("utf-8-sig")):
        print("Already installed.")
        raise SystemExit(0)

publish_settings(config, settings, original_meta, original)
print("Uninstalled FireflyPet Codex hooks." if uninstall else "Installed FireflyPet Codex hooks.")
