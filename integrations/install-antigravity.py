"""Register the Antigravity bridge in ~/.gemini/config/hooks.json on Windows."""
import json
import os
from pathlib import Path
import shutil
import sys
import tempfile

HOOK_NAME = "firefly-pet"
home = Path(os.environ.get("ANTIGRAVITY_CONFIG_HOME") or Path.home() / ".gemini" / "config")
config = home / "hooks.json"
uninstall = "--uninstall" in sys.argv[1:]

if not uninstall:
    exe = Path.home() / ".claude/firefly-pet/app/FireflyPet.exe"
    node = shutil.which("node")
    if not exe.is_file() or not node:
        raise SystemExit("Install FireflyPet and Node.js first.")

bridge = Path(__file__).with_name("antigravity-hook.cjs").resolve()
command = f'node "{bridge.as_posix()}"'
handler = {"type": "command", "command": command, "timeout": 5}
hook_entry = {
    "enabled": True,
    "SessionStart": [handler],
    "PreInvocation": [handler],
    "PostToolUse": [{"matcher": "*", "hooks": [handler]}],
    "Stop": [handler],
}

original = config.read_bytes() if config.exists() else None
settings = json.loads(original.decode("utf-8-sig")) if original else {}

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

home.mkdir(parents=True, exist_ok=True)
if original:
    with tempfile.NamedTemporaryFile(dir=home, prefix="hooks.before-firefly-", suffix=".bak", delete=False) as backup:
        backup.write(original)
with tempfile.NamedTemporaryFile(dir=home, suffix=".tmp", delete=False, mode="w", encoding="utf-8") as temp:
    json.dump(settings, temp, ensure_ascii=False, indent=2)
    temp.write("\n")
if (config.read_bytes() if config.exists() else None) != original:
    Path(temp.name).unlink()
    raise SystemExit("Hooks changed during installation. Retry.")
os.replace(temp.name, config)
print("Uninstalled FireflyPet Antigravity hooks." if uninstall else "Installed FireflyPet Antigravity hooks.")
