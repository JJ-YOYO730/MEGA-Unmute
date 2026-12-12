"""Read-only inventory of indexed Unmute archives. No application or network calls."""
from __future__ import annotations

import argparse
import hashlib
import json
import os
import sqlite3
import stat
from collections import Counter, defaultdict
from contextlib import closing
from pathlib import Path


def read_entries(file: Path) -> list[dict]:
    try:
        entries = json.loads(file.read_text(encoding="utf-8-sig"))
    except FileNotFoundError:
        return []
    if not isinstance(entries, list):
        raise ValueError(f"Invalid index: {file.name}")
    return entries


def file_state(file: Path, digest: str | None, check_digest: bool = True) -> str:
    # Never follow a replacement junction. Digest streaming only, no audio decode.
    if not file.is_absolute() or str(file).startswith("\\\\") or ".." in file.parts:
        return "unverified"
    try:
        for part in [*reversed(file.parents), file]:
            st = part.lstat()
            if stat.S_ISLNK(st.st_mode) or getattr(st, "st_file_attributes", 0) & stat.FILE_ATTRIBUTE_REPARSE_POINT:
                return "linked"
        if not stat.S_ISREG(st.st_mode):
            return "not-file"
        if not check_digest:
            return "present"
        if not digest or len(digest) != 64:
            return "no-digest"
        value = hashlib.sha256()
        with file.open("rb") as stream:
            for chunk in iter(lambda: stream.read(1024 * 1024), b""):
                value.update(chunk)
        return "verified" if value.hexdigest() == digest.lower() else "changed"
    except FileNotFoundError:
        return "missing"
    except OSError:
        return "unavailable"


def inspect(data: Path, include_paths: bool, hash_audio: bool) -> dict:
    entries = []
    folders = defaultdict(set)
    current = defaultdict(lambda: defaultdict(list))
    pending = Counter()
    db = data / "agent.db"
    if not db.is_file():
        raise FileNotFoundError("Choose an existing Unmute profile containing agent.db")
    with closing(sqlite3.connect(db.as_uri() + "?mode=ro", uri=True)) as conn:
        conn.execute("PRAGMA query_only=ON")
        conn.execute("BEGIN")
        known = {r[0].lower() for r in conn.execute("SELECT id FROM recordings")}
        excluded = {r[0].lower() for r in conn.execute("SELECT recording_id FROM recording_exclusions")}
        sources = conn.execute("""
            SELECT r.id, s.path, json_extract(s.payload,'$.Sha256'),
                coalesce(json_extract(s.payload,'$.ArchivedCopy'),0),
                NOT coalesce(json_extract(s.payload,'$.ImportedContentAlias'),0) AND
                (coalesce(json_extract(s.payload,'$.CapturedByUnmute'),0) OR
                 (s.id=r.id AND json_type(r.payload,'$.Capture')='object'))
            FROM recordings r JOIN sources s ON r.id=s.recording_id
            WHERE r.id NOT IN (SELECT recording_id FROM recording_exclusions)
            ORDER BY r.id,s.id
        """).fetchall()

    def add(owner, kind, file, digest, base=None, check=True):
        owner = owner.lower()
        key = owner.replace("-", "")[:12]
        item = {"meeting": key, "kind": kind, "state": file_state(file, digest, check)}
        if owner not in known:
            item["untracked_id"] = True
        if owner in excluded:
            item["excluded"] = True
        if include_paths:
            item["path"] = str(file)
        entries.append(item)
        if kind in ("markdown", "html", "captured"):
            if kind in ("markdown", "html"):
                folders[file.parent].add(key)
            current[key][kind].append((file.parent, base))

    for owner, name, digest, copied, managed in sources:
        kind = "archive-copy" if copied else "captured" if managed else "import"
        add(owner, kind, Path(name), digest, check=hash_audio)
    for entry in read_entries(data / "transcript-export-index.json"):
        root = Path(entry["Root"])
        folder = root if entry.get("FileName") else root / "原始转写"
        leaf = entry.get("FileName") or "转写稿.md"
        add(entry["RecordingId"], "markdown" if entry.get("FileName") else "legacy-md",
            folder / entry["Week"] / entry["Stem"] / leaf, (entry.get("Digests") or {}).get(leaf), root)
        for key in ("PendingMove", "PendingWrites", "Retired", "Edited", "Preserved"):
            if entry.get(key):
                pending["markdown_" + key] += 1
    for entry in read_entries(data / "minutes-archive-index.json"):
        root, target = Path(entry["Root"]), entry["Current"]
        if entry.get("Hidden"):
            pending["html_hidden_edits"] += 1
            continue
        loc = target["Location"]
        file = root / loc["Week"] / loc["Stem"] / loc["FileName"] if loc.get("FileName") else (
            root / "HTML" / loc["Week"] / (loc["Stem"] + ".html"))
        add(entry["MeetingId"], "html" if loc.get("FileName") else "legacy-html", file, target["Digests"].get("Html"), root)
        for key in ("Retired", "Edited"):
            if entry.get(key):
                pending["html_" + key] += 1
    pairs = []
    for owner, groups in sorted(current.items()):
        for html_dir, html_root in groups["html"]:
            for md_dir, md_root in groups["markdown"]:
                layout = "same-folder" if md_dir == html_dir else "same-root" if md_root == html_root else "separate-roots"
                pairs.append({"meeting": owner, "layout": layout})
    return {
        "summary": {"recordings": len(known), "excluded": len(excluded),
                    "files": dict(Counter(e["kind"] + "_" + e["state"] for e in entries)),
                    "pair_layout": dict(Counter(pair["layout"] for pair in pairs)),
                    "conflicting_folders": sum(len(owners) > 1 for owners in folders.values()),
                    "pending_or_preserved": dict(pending)},
        "pairs": pairs,
        "files": sorted(entries, key=lambda e: (e["meeting"], e["kind"]))
    }


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--data-root", type=Path, required=True, help="Application data folder, not the archive output")
    parser.add_argument("--hash-audio", action="store_true", help="Also stream and verify each unexcluded audio file")
    parser.add_argument("--include-paths", action="store_true", help="Include private paths in local output")
    args = parser.parse_args()
    print(json.dumps(inspect(args.data_root.resolve(strict=True), args.include_paths, args.hash_audio),
                     ensure_ascii=False, indent=2))
