"""Preserve 0.32-only options during a local downgrade. No settings change on initial installation."""
import hashlib
import json
import os
from pathlib import Path
import stat
import uuid

NEW_FIELDS = ("MinutesGlossary", "TextBackupModel", "EnableLongMeetingSplit")


def _ordinary(path):
    if path.lstat().st_file_attributes & stat.FILE_ATTRIBUTE_REPARSE_POINT:
        raise ValueError("Unexpected link")


def _digest(raw):
    return hashlib.sha256(raw).hexdigest()


def _binding(root):
    key = root / "text-credential.dpapi"
    if not key.exists():
        return None
    _ordinary(key)
    return _digest(key.read_bytes())


def _store(file, data, expected=None):
    tmp = file.with_name(file.name + "." + uuid.uuid4().hex + ".tmp")
    try:
        with tmp.open("xb") as stream:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        if expected is not None and file.read_bytes() != expected:
            raise ValueError("Settings changed during upgrade")
        os.replace(tmp, file)
    finally:
        tmp.unlink(missing_ok=True)


def _snapshot(folder, raw):
    name = _digest(raw) + ".json"
    saved = folder / name
    if saved.exists():
        _ordinary(saved)
        if saved.read_bytes() != raw:
            raise ValueError("Configuration backup mismatch")
    else:
        _store(saved, raw)
    return name


def keep_options(root, *, rollback):
    """Preserve the exact JSON. Only fill missing fields when the same text service is in use."""
    folder = root / "settings-backups"
    pointer = folder / "unmute-032-downgrade.json"
    current = root / "settings.json"
    if not rollback and not pointer.exists():
        return "no-previous-downgrade"
    _ordinary(root)
    if not current.exists():
        return "settings-missing"
    _ordinary(current)
    folder.mkdir(exist_ok=True)
    _ordinary(folder)
    raw = current.read_bytes()
    actual = json.loads(raw.decode("utf-8-sig"))
    if not isinstance(actual, dict):
        raise ValueError("Invalid local settings")
    if rollback:
        entry = dict(snapshot=_snapshot(folder, raw), binding=_binding(root))
        _store(pointer, json.dumps(entry, sort_keys=True).encode())
        return "snapshot-saved"
    _ordinary(pointer)
    record = json.loads(pointer.read_bytes())
    name = record["snapshot"]
    if not isinstance(name, str) or len(name) != 69 or not name.endswith(".json") or any(
            char not in "0123456789abcdef" for char in name[:-5]):
        raise ValueError("Invalid settings backup name")
    saved = folder / name
    _ordinary(saved)
    before = saved.read_bytes()
    if _digest(before) + ".json" != name:
        raise ValueError("Settings backup is incomplete")
    prior = json.loads(before.decode("utf-8-sig"))
    extras = {k: prior[k] for k in NEW_FIELDS if k in prior and k not in actual}
    if not extras:
        return "already-preserved"
    if any(prior.get(k) != actual.get(k) for k in ("TextApiBaseUrl", "TextApiModel")) or record["binding"] != _binding(root):
        return "service-changed"
    if any(type(v) is not (bool if k == "EnableLongMeetingSplit" else str) for k, v in extras.items()):
        raise ValueError("Invalid 0.32 options in backup")
    # Preserve all old-version bytes including escaped text and numeric literals.
    at = raw.index(b"{") + 1
    insertion = json.dumps(extras, ensure_ascii=True, separators=(",", ":"))[1:-1].encode()
    updated = raw[:at] + insertion + (b"," if actual else b"") + raw[at:]
    if json.loads(updated.decode("utf-8-sig")) != {**actual, **extras}:
        raise ValueError("Rehydrated settings do not match the original")
    _snapshot(folder, raw)
    _store(current, updated, expected=raw)
    return "options-restored"
