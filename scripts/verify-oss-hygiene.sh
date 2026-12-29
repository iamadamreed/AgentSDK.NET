#!/usr/bin/env bash
set -euo pipefail

REPO_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
cd "$REPO_ROOT"

python3 - <<'PY'
from __future__ import annotations

import os
import re
import sys
from pathlib import Path

root = Path(".").resolve()
errors: list[str] = []

skip_dirs = {".git", "artifacts", "bin", "obj", "TestResults", "stryker-output", "StrykerOutput", "BenchmarkDotNet.Artifacts"}
skip_self = Path("scripts/verify-oss-hygiene.sh")
skip_doc_name_roots = {"docs", "src", "samples", "tests"}
forbidden_doc_names = re.compile(r"^(AGENTS|CLAUDE|GEMINI)\.md$", re.IGNORECASE)

patterns: list[tuple[str, re.Pattern[str]]] = [
    (
        "workstation-unix-home-path",
        re.compile(r"/(?:Users|home)/(?!runner\b)[A-Za-z0-9._-]+/"),
    ),
    (
        "workstation-windows-home-path",
        re.compile(r"C:\\Users\\[A-Za-z0-9._-]+", re.IGNORECASE),
    ),
    (
        "private-or-tailscale-ipv4",
        re.compile(
            r"\b(?:100\.(?:6[4-9]|[7-9]\d|1[01]\d|12[0-7])\.\d{1,3}\.\d{1,3}"
            r"|192\.168\.\d{1,3}\.\d{1,3}"
            r"|10\.\d{1,3}\.\d{1,3}\.\d{1,3})\b"
        ),
    ),
    (
        "internal-host-tld",
        re.compile(r"\.(?:corp|internal|lan|tail[0-9a-f]{3,})\b", re.IGNORECASE),
    ),
]

extra_env = os.environ.get("OSS_EXTRA_DENY_REGEX", "").strip()
if extra_env:
    patterns.append(("oss-extra-deny-env", re.compile(extra_env, re.IGNORECASE)))

local_deny_file = root / ".oss-deny-patterns.local"
if local_deny_file.is_file():
    for idx, raw_line in enumerate(local_deny_file.read_text(encoding="utf-8").splitlines(), 1):
        line = raw_line.strip()
        if line and not line.startswith("#"):
            patterns.append((f"local-deny:{idx}", re.compile(line, re.IGNORECASE)))


def should_skip_dir(rel_path: Path) -> bool:
    if any(part in skip_dirs for part in rel_path.parts):
        return True
    if rel_path.as_posix() == ".claude/skills":
        return True
    return False


for dirpath, dirnames, filenames in os.walk(root, followlinks=False):
    cur = Path(dirpath)
    rel_dir = cur.relative_to(root)

    pruned: list[str] = []
    for d in sorted(dirnames):
        child_rel = rel_dir / d if rel_dir != Path(".") else Path(d)
        child_abs = root / child_rel
        if child_abs.is_symlink() or should_skip_dir(child_rel):
            continue
        pruned.append(d)
    dirnames[:] = pruned

    for filename in sorted(filenames):
        rel = rel_dir / filename if rel_dir != Path(".") else Path(filename)
        abs_path = root / rel

        if abs_path.is_symlink():
            continue

        if rel.parts and rel.parts[0] in skip_doc_name_roots and forbidden_doc_names.match(filename):
            errors.append(f"Forbidden doc filename: {rel.as_posix()}")

        if rel == skip_self or rel == Path(".git"):
            continue

        if rel.as_posix() == ".oss-deny-patterns.local":
            continue

        try:
            text = abs_path.read_text(encoding="utf-8")
        except (UnicodeDecodeError, OSError):
            continue

        for line_no, line in enumerate(text.splitlines(), 1):
            for label, regex in patterns:
                match = regex.search(line)
                if match:
                    errors.append(
                        f"Hygiene match [{label}] in {rel.as_posix()}:{line_no}: {match.group(0)}"
                    )

# Check relative markdown links in root docs, docs/*.md, docs/adr/*.md, templates/**/README.md, and deploy/**/README.md
link_targets: list[Path] = []
for name in ("README.md", "CLAUDE.md", "CONTRIBUTING.md", "CHANGELOG.md"):
    p = root / name
    if p.is_file():
        link_targets.append(p)
docs_dir = root / "docs"
if docs_dir.is_dir():
    link_targets.extend(sorted(docs_dir.glob("*.md")))
adr_dir = docs_dir / "adr"
if adr_dir.is_dir():
    link_targets.extend(sorted(adr_dir.glob("*.md")))
for sub_name in ("templates", "deploy"):
    sub_dir = root / sub_name
    if sub_dir.is_dir():
        link_targets.extend(sorted(sub_dir.rglob("README.md")))

md_link_re = re.compile(r"\[[^\]]*\]\(([^)]+)\)")
fence_re = re.compile(r"^\s*(`{3,}|~{3,})")

for md_file in link_targets:
    rel_md = md_file.relative_to(root).as_posix()
    in_fence = False
    fence_char = ""
    for line_no, line in enumerate(md_file.read_text(encoding="utf-8").splitlines(), 1):
        fence_match = fence_re.match(line)
        if fence_match:
            marker = fence_match.group(1)
            if not in_fence:
                in_fence = True
                fence_char = marker[0]
            elif marker[0] == fence_char:
                in_fence = False
            continue
        if in_fence:
            continue
        for match in md_link_re.finditer(line):
            raw_target = match.group(1).strip()
            if not raw_target or raw_target.startswith(("#", "http://", "https://", "mailto:")):
                continue
            target_no_title = raw_target.split()[0].strip("<>")
            path_part = target_no_title.split("#", 1)[0]
            if not path_part:
                continue
            resolved = (md_file.parent / path_part).resolve()
            if not resolved.exists():
                errors.append(
                    f"Broken relative markdown link in {rel_md}:{line_no}: {raw_target}"
                )

if errors:
    print("OSS hygiene check FAILED:", file=sys.stderr)
    for err in errors:
        print(f"  - {err}", file=sys.stderr)
    sys.exit(1)

print(f"OSS hygiene check passed ({len(link_targets)} markdown docs link-checked).")
PY

if command -v gitleaks >/dev/null 2>&1; then
  gitleaks dir . --config .gitleaks.toml --no-banner
else
  echo "gitleaks not found on PATH; skipping gitleaks directory scan."
fi

python3 "$REPO_ROOT/scripts/extract-release-notes.py" --check
