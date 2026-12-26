"""Checked snapshots and private publication shared by the two hook installers."""
import json
import os
from pathlib import Path
import secrets
import stat


LIMIT = 8 * 1024 * 1024


def _redirected(info):
    reparse = getattr(stat, "FILE_ATTRIBUTE_REPARSE_POINT", 0x400)
    return stat.S_ISLNK(info.st_mode) or bool(getattr(info, "st_file_attributes", 0) & reparse)


def _canonical(path, info, parent=None):
    # Only the current component may expand from an 8.3 name. The anchor
    # and any previously resolved parent must still resolve to themselves.
    resolved = path.resolve(strict=True)
    moved = resolved != path if parent is None else resolved.parent != parent
    if moved or not os.path.samestat(info, os.stat(resolved)):
        raise SystemExit("Redirected hooks path.")
    return resolved


def _directory(directory, create=False):
    full = Path(os.path.abspath(directory))
    if os.name == "nt" and (full.anchor.startswith(("\\\\?\\", "\\\\.\\"))
                            or any(":" in part for part in full.parts[1:])):
        raise SystemExit("Invalid hooks directory.")
    parent = parent_info = None
    for part in full.parts:
        current = Path(part) if parent is None else parent / part
        try:
            info = os.lstat(current)
        except FileNotFoundError:
            if not create:
                return None
            if parent is None:
                raise
            _canonical(parent, parent_info)
            current.mkdir(mode=0o700, exist_ok=True)
            info = os.lstat(current)
        if (_redirected(info) or not stat.S_ISDIR(info.st_mode)
                or (parent_info is not None and info.st_dev != parent_info.st_dev)):
            raise SystemExit("Unsafe hooks directory.")
        parent = _canonical(current, info, parent)
        parent_info = info
    return parent


def _stamp(info):
    if _redirected(info) or not stat.S_ISREG(info.st_mode) or info.st_nlink != 1:
        raise SystemExit("Unsafe hooks file.")
    return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns


def _entry(target):
    parent = _directory(target.parent)
    if parent is None:
        return None
    try:
        info = os.lstat(target)
    except FileNotFoundError:
        return None
    stamp = _stamp(info)
    _canonical(target, info, parent)
    return stamp


def read_snapshot(target):
    before = _entry(target)
    if before is None:
        return None, None
    with target.open("rb") as stream:
        if _stamp(os.fstat(stream.fileno())) != before or before[2] > LIMIT:
            raise SystemExit("Hooks changed or too large.")
        data = stream.read(before[2] + 1)
    if len(data) != before[2] or _entry(target) != before:
        raise SystemExit("Hooks changed during installation. Retry.")
    return before, data


def _discard(target, owner):
    try:
        current = _entry(target)
        if current and current[:2] == owner[:2]:
            target.unlink()
    except (OSError, SystemExit):
        pass  # Never clean up a replacement or follow a redirected parent.


def _private(directory, suffix, data):
    directory = _directory(directory, create=True)
    prefix = "hooks.before-firefly-" if suffix == ".bak" else ".hooks-"
    target = directory / (prefix + secrets.token_hex(16) + suffix)
    owner = None
    try:
        with target.open("xb") as stream:
            owner = _stamp(os.fstat(stream.fileno()))
            current = _entry(target)
            if not current or current[:2] != owner[:2]:
                raise SystemExit("Temporary file changed.")
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
            _stamp(os.fstat(stream.fileno()))
        current = _entry(target)
        if not current or current[:2] != owner[:2] or current[2] != len(data):
            raise SystemExit("Temporary file changed.")
        return target, current
    except BaseException:
        if owner:
            _discard(target, owner)
        raise


def publish_settings(target, settings, original_meta, original):
    data = (json.dumps(settings, ensure_ascii=False, indent=2) + "\n").encode("utf-8")
    if len(data) > LIMIT:
        raise SystemExit("Hooks too large.")
    stage, owner = _private(target.parent, ".tmp", data)
    target = stage.parent / target.name
    backup = None
    try:
        if original:
            backup = _private(target.parent, ".bak", original)
        if _entry(stage) != owner or read_snapshot(target) != (original_meta, original):
            raise SystemExit("Hooks changed during installation. Retry.")
        os.replace(stage, target)
    except BaseException:
        _discard(stage, owner)
        if backup:
            _discard(*backup)
        raise
