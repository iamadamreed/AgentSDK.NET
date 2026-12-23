#!/usr/bin/env python3
"""Verify vendored developer skills match pinned SHA-256 digests in skills-lock.json."""

from __future__ import annotations

import hashlib
import json
import sys
from pathlib import Path

REPO_ROOT = Path(__file__).resolve().parents[2]
LOCK_FILE = REPO_ROOT / "skills-lock.json"
SKILLS_ROOT = REPO_ROOT / ".agents" / "skills"
CLAUDE_SKILLS_LINK = REPO_ROOT / ".claude" / "skills"


def main() -> int:
    errors: list[str] = []

    if not LOCK_FILE.is_file():
        print(f"ERROR: Missing lockfile at {LOCK_FILE}", file=sys.stderr)
        return 1

    if not CLAUDE_SKILLS_LINK.is_symlink():
        errors.append(".claude/skills must be a symlink pointing to ../.agents/skills")
    else:
        resolved_link = CLAUDE_SKILLS_LINK.resolve()
        if resolved_link != SKILLS_ROOT.resolve():
            errors.append(
                f".claude/skills resolves to {resolved_link}, expected {SKILLS_ROOT.resolve()}"
            )

    data = json.loads(LOCK_FILE.read_text(encoding="utf-8"))
    skills = data.get("skills", [])
    if not isinstance(skills, list) or not skills:
        print("ERROR: skills-lock.json contains no skills entries.", file=sys.stderr)
        return 1

    expected_skill_names: set[str] = set()
    total_files = 0

    for entry in skills:
        name = entry["name"]
        expected_skill_names.add(name)
        skill_dir = SKILLS_ROOT / name
        if not skill_dir.is_dir():
            errors.append(f"Missing vendored skill directory: .agents/skills/{name}")
            continue

        expected_files: dict[str, str] = {}
        for file_entry in entry.get("files", []):
            rel = file_entry["path"]
            expected_files[rel] = file_entry["sha256"]
            total_files += 1
            file_path = skill_dir / rel
            if not file_path.is_file():
                errors.append(f"Missing pinned skill file: .agents/skills/{name}/{rel}")
                continue
            raw_bytes = file_path.read_bytes()
            try:
                normalized_bytes = raw_bytes.decode("utf-8").replace("\r\n", "\n").replace("\r", "\n").encode("utf-8")
            except UnicodeDecodeError:
                normalized_bytes = raw_bytes
            actual_sha = hashlib.sha256(normalized_bytes).hexdigest()
            if actual_sha != expected_files[rel]:
                errors.append(
                    f"SHA-256 mismatch for .agents/skills/{name}/{rel}: "
                    f"expected {expected_files[rel]}, got {actual_sha}"
                )

        for actual_path in sorted(p for p in skill_dir.rglob("*") if p.is_file()):
            rel_actual = actual_path.relative_to(skill_dir).as_posix()
            if rel_actual not in expected_files:
                errors.append(f"Unpinned extra file in vendored skill: .agents/skills/{name}/{rel_actual}")

    if SKILLS_ROOT.is_dir():
        for child in sorted(SKILLS_ROOT.iterdir()):
            if child.is_dir() and child.name not in expected_skill_names:
                errors.append(f"Unpinned extra skill directory: .agents/skills/{child.name}")

    if errors:
        print("skills-lock verification FAILED:", file=sys.stderr)
        for err in errors:
            print(f"  - {err}", file=sys.stderr)
        return 1

    print(f"skills-lock verification passed ({len(skills)} skills, {total_files} pinned files).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
