#!/usr/bin/env python3
"""Extract and validate curated release notes from CHANGELOG.md.

Fail-closed helper used by scripts/verify-oss-hygiene.sh and
.github/workflows/publish.yml so no GitHub Release ships without a
meaningful summary and categorized highlights.
"""

from __future__ import annotations

import argparse
import re
import subprocess
import sys
from pathlib import Path

UNRELEASED_RE = re.compile(r"^##\s+\[Unreleased\]\s*$", re.MULTILINE)
SECTION_RE = re.compile(r"^##\s+\[([^\]]+)\](?:\s*-\s*(\S+))?\s*$", re.MULTILINE)
DATE_RE = re.compile(r"^\d{4}-\d{2}-\d{2}$")
REF_LINK_RE = re.compile(r"^\[([^\]]+)\]:\s*(https?://\S+)\s*$", re.MULTILINE)
PLACEHOLDER_RE = re.compile(r"\b(?:TODO|TBD|FIXME|TBA)\b", re.IGNORECASE)
BULLET_RE = re.compile(r"^\s*[-*]\s+\S+", re.MULTILINE)
MIN_NON_WS_CHARS = 80


def normalize_version(raw: str) -> str:
    value = raw.strip()
    if value.startswith("v") and len(value) > 1 and value[1].isdigit():
        return value[1:]
    return value


def parse_changelog(text: str) -> tuple[dict[str, tuple[str | None, str]], dict[str, str]]:
    ref_links: dict[str, str] = {}
    for match in REF_LINK_RE.finditer(text):
        ref_links[match.group(1)] = match.group(2)

    sections: dict[str, tuple[str | None, str]] = {}
    matches = list(SECTION_RE.finditer(text))
    for idx, match in enumerate(matches):
        name = match.group(1)
        date = match.group(2)
        start = match.end()
        end = matches[idx + 1].start() if idx + 1 < len(matches) else len(text)
        raw_body = text[start:end]

        # Trim trailing reference link definitions if this is the final section.
        if idx + 1 == len(matches):
            lines = raw_body.splitlines()
            while lines and (not lines[-1].strip() or REF_LINK_RE.match(lines[-1])):
                lines.pop()
            raw_body = "\n".join(lines)

        if name in sections:
            raise ValueError(f"Duplicate changelog section heading: ## [{name}]")
        sections[name] = (date, raw_body.strip())

    return sections, ref_links


def validate_section(version: str, date: str | None, body: str) -> list[str]:
    errors: list[str] = []
    if date is None or not DATE_RE.match(date):
        errors.append(f"[{version}] missing valid ISO date (expected '## [{version}] - YYYY-MM-DD').")

    non_ws_len = len(re.sub(r"\s+", "", body))
    if non_ws_len < MIN_NON_WS_CHARS:
        errors.append(
            f"[{version}] body is too short ({non_ws_len} non-whitespace chars; minimum is {MIN_NON_WS_CHARS})."
        )

    # Check for a prose summary paragraph before the first '### ' subsection.
    prefix_lines: list[str] = []
    in_fence = False
    for line in body.splitlines():
        stripped = line.strip()
        if stripped.startswith(("```", "~~~")):
            in_fence = not in_fence
            continue
        if in_fence:
            continue
        if stripped.startswith("### "):
            break
        prefix_lines.append(stripped)

    has_prose_summary = any(
        line
        and not line.startswith("#")
        and not line.startswith(("- ", "* "))
        and not re.match(r"^\d+\.\s+", line)
        for line in prefix_lines
    )
    if not has_prose_summary:
        errors.append(
            f"[{version}] missing an opening prose summary paragraph before the first '### ' subsection."
        )

    if not BULLET_RE.search(body):
        errors.append(f"[{version}] must include at least one bullet item ('- ' or '* ').")

    placeholder = PLACEHOLDER_RE.search(body)
    if placeholder:
        errors.append(f"[{version}] contains unresolved placeholder token '{placeholder.group(0)}'.")

    return errors


def build_release_notes(version: str, body: str, ref_links: dict[str, str]) -> str:
    notes = body.strip()
    compare_url = ref_links.get(version)
    if compare_url and "**Full Changelog**:" not in notes:
        notes = f"{notes}\n\n**Full Changelog**: {compare_url}"
    return f"{notes}\n"


def check_git_tags(repo_root: Path, sections: dict[str, tuple[str | None, str]]) -> tuple[int, list[str]]:
    if not (repo_root / ".git").exists():
        return 0, []
    try:
        proc = subprocess.run(
            ["git", "tag", "-l", "v*"],
            cwd=repo_root,
            check=True,
            capture_output=True,
            text=True,
        )
    except (FileNotFoundError, subprocess.CalledProcessError):
        return 0, []

    tags = [line.strip() for line in proc.stdout.splitlines() if line.strip()]
    errors: list[str] = []
    for tag in tags:
        ver = normalize_version(tag)
        if ver not in sections:
            errors.append(f"Git tag '{tag}' has no matching '## [{ver}] - YYYY-MM-DD' section in CHANGELOG.md.")
    return len(tags), errors


def main() -> int:
    parser = argparse.ArgumentParser(description="Extract and validate release notes from CHANGELOG.md.")
    parser.add_argument("version", nargs="?", help="Version or tag to extract (e.g., v0.1.0-preview.4 or 0.1.0-preview.4).")
    parser.add_argument("--changelog", default="CHANGELOG.md", help="Path to CHANGELOG.md (default: CHANGELOG.md).")
    parser.add_argument("--output", help="Optional output file path for extracted release notes.")
    parser.add_argument("--check", action="store_true", help="Validate all dated changelog sections and local v* git tags.")
    args = parser.parse_args()

    if args.check and args.version:
        parser.error("Pass either --check or a version/tag, not both.")
    if not args.check and not args.version:
        parser.error("Pass either --check or a version/tag to extract.")

    changelog_path = Path(args.changelog).resolve()
    if not changelog_path.is_file():
        print(f"Release notes check FAILED: missing {changelog_path}", file=sys.stderr)
        return 1

    text = changelog_path.read_text(encoding="utf-8")
    try:
        sections, ref_links = parse_changelog(text)
    except ValueError as exc:
        print(f"Release notes check FAILED: {exc}", file=sys.stderr)
        return 1

    if args.check:
        errors: list[str] = []
        if not UNRELEASED_RE.search(text):
            errors.append("CHANGELOG.md must contain a '## [Unreleased]' section.")

        versioned = [(name, data) for name, data in sections.items() if name != "Unreleased"]
        if not versioned:
            errors.append("CHANGELOG.md must contain at least one dated release section.")

        for version, (date, body) in versioned:
            errors.extend(validate_section(version, date, body))
            if version not in ref_links:
                errors.append(f"[{version}] missing reference compare link '[{version}]: https://...' at bottom of CHANGELOG.md.")

        tag_count, tag_errors = check_git_tags(changelog_path.parent, sections)
        errors.extend(tag_errors)

        if errors:
            print("Release notes check FAILED:", file=sys.stderr)
            for err in errors:
                print(f"  - {err}", file=sys.stderr)
            return 1

        print(f"Release notes check passed ({len(versioned)} releases validated, {tag_count} git tags verified).")
        return 0

    version = normalize_version(args.version)
    if version not in sections:
        print(
            f"Release notes extraction FAILED: no '## [{version}] - YYYY-MM-DD' section found in {changelog_path}.",
            file=sys.stderr,
        )
        return 1

    date, body = sections[version]
    errors = validate_section(version, date, body)
    if errors:
        print(f"Release notes extraction FAILED for '{version}':", file=sys.stderr)
        for err in errors:
            print(f"  - {err}", file=sys.stderr)
        return 1

    notes = build_release_notes(version, body, ref_links)
    if args.output:
        out_path = Path(args.output)
        out_path.parent.mkdir(parents=True, exist_ok=True)
        out_path.write_text(notes, encoding="utf-8")
    else:
        sys.stdout.write(notes)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
