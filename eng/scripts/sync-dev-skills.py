#!/usr/bin/env python3
"""Vendor and pin curated MIT-licensed developer agent skills into .agents/skills/."""

from __future__ import annotations

import hashlib
import io
import json
import os
import shutil
import sys
import tarfile
import urllib.request
from pathlib import Path, PurePosixPath

REPO_ROOT = Path(__file__).resolve().parents[2]
SKILLS_ROOT = REPO_ROOT / ".agents" / "skills"
LOCK_FILE = REPO_ROOT / "skills-lock.json"
NOTICES_FILE = SKILLS_ROOT / "THIRD-PARTY-NOTICES.md"
CLAUDE_DIR = REPO_ROOT / ".claude"
CLAUDE_SKILLS_LINK = CLAUDE_DIR / "skills"

SOURCES: list[dict[str, object]] = [
    {
        "repository": "dotnet/skills",
        "commit": "33c0c744b09ba5c8c0f73b0ec12cbedbc8806412",
        "license": "MIT",
        "copyright": "Copyright (c) .NET Foundation and Contributors",
        "skills": [
            ("plugins/dotnet/skills/csharp-expert", "csharp-expert"),
            ("plugins/dotnet11/skills/process-api-net11", "process-api-net11"),
            ("plugins/dotnet11/skills/system-text-json-net11", "system-text-json-net11"),
            ("plugins/dotnet-advanced/skills/dotnet-pinvoke", "dotnet-pinvoke"),
            ("plugins/dotnet-advanced/skills/nuget-trusted-publishing", "nuget-trusted-publishing"),
            ("plugins/dotnet-upgrade/skills/dotnet-aot-compat", "dotnet-aot-compat"),
            ("plugins/dotnet-diag/skills/analyzing-dotnet-performance", "analyzing-dotnet-performance"),
            ("plugins/dotnet-diag/skills/microbenchmarking", "microbenchmarking"),
            ("plugins/dotnet-msbuild/skills/directory-build-organization", "directory-build-organization"),
            ("plugins/dotnet-msbuild/skills/msbuild-antipatterns", "msbuild-antipatterns"),
            ("plugins/dotnet-nuget/skills/convert-to-cpm", "convert-to-cpm"),
            ("plugins/dotnet-test/skills/dotnet-test-runner", "dotnet-test-runner"),
            ("plugins/dotnet-test/skills/dotnet-testability", "dotnet-testability"),
            ("plugins/dotnet-test/skills/test-authoring", "test-authoring"),
        ],
    },
    {
        "repository": "thomhurst/TUnit",
        "commit": "d188be5efcb52b19fc678e79ce6f87e21b700af2",
        "license": "MIT",
        "copyright": "Copyright (c) Tom Longhurst",
        "skills": [
            ("skills/tunit", "tunit"),
        ],
    },
    {
        "repository": "statelyai/skills",
        "commit": "8a7657b1df3e013421ca4ff9824e8e6da90f3e98",
        "license": "MIT",
        "copyright": "Copyright (c) Stately AI",
        "skills": [
            ("plugins/stately-agent/skills/graph-engineering", "graph-engineering"),
            ("skills/model-based-testing", "model-based-testing"),
        ],
    },
]

MIT_TEMPLATE = """Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE."""


def validate_safe_relative(rel_str: str) -> PurePosixPath:
    posix = PurePosixPath(rel_str)
    if posix.is_absolute() or ".." in posix.parts:
        raise ValueError(f"Unsafe archive entry path: {rel_str}")
    return posix


def fetch_tarball(repository: str, commit: str) -> bytes:
    url = f"https://codeload.github.com/{repository}/tar.gz/{commit}"
    req = urllib.request.Request(url, headers={"User-Agent": "AgentSDK.NET-skill-sync"})
    with urllib.request.urlopen(req, timeout=60) as resp:
        return resp.read()


def main() -> int:
    SKILLS_ROOT.mkdir(parents=True, exist_ok=True)
    lock_entries: list[dict[str, object]] = []

    for source in SOURCES:
        repo = str(source["repository"])
        commit = str(source["commit"])
        license_id = str(source["license"])
        skill_specs: list[tuple[str, str]] = source["skills"]  # type: ignore[assignment]

        print(f"Fetching {repo}@{commit[:12]} ...")
        tar_bytes = fetch_tarball(repo, commit)

        extracted: dict[str, list[tuple[str, bytes]]] = {dest: [] for _, dest in skill_specs}

        with tarfile.open(fileobj=io.BytesIO(tar_bytes), mode="r:gz") as tf:
            for member in tf.getmembers():
                if not member.isfile():
                    continue
                if "/" not in member.name:
                    continue
                _, raw_rel = member.name.split("/", 1)
                safe_rel = validate_safe_relative(raw_rel)
                if "evals" in safe_rel.parts:
                    continue
                rel_posix = safe_rel.as_posix()

                for src_prefix, dest_name in skill_specs:
                    prefix_slash = f"{src_prefix}/"
                    if not rel_posix.startswith(prefix_slash):
                        continue
                    inner_rel = validate_safe_relative(rel_posix[len(prefix_slash):]).as_posix()
                    file_obj = tf.extractfile(member)
                    if file_obj is None:
                        continue
                    raw_data = file_obj.read()
                    try:
                        text = raw_data.decode("utf-8")
                    except UnicodeDecodeError as exc:
                        raise RuntimeError(
                            f"Refusing binary file in skill {repo}:{rel_posix}"
                        ) from exc
                    normalized = text.replace("\r\n", "\n").replace("\r", "\n").encode("utf-8")
                    extracted[dest_name].append((inner_rel, normalized))
                    break

        for src_prefix, dest_name in skill_specs:
            files = sorted(extracted[dest_name], key=lambda item: item[0])
            if not any(path == "SKILL.md" for path, _ in files):
                raise RuntimeError(
                    f"Missing SKILL.md for {repo}:{src_prefix} (found {len(files)} files)"
                )

            dest_dir = SKILLS_ROOT / dest_name
            if dest_dir.exists():
                shutil.rmtree(dest_dir)
            dest_dir.mkdir(parents=True, exist_ok=True)

            file_records: list[dict[str, str]] = []
            for inner_rel, content in files:
                out_path = (dest_dir / inner_rel).resolve()
                if not str(out_path).startswith(str(dest_dir.resolve()) + os.sep):
                    raise ValueError(f"Path traversal blocked for {out_path}")
                out_path.parent.mkdir(parents=True, exist_ok=True)
                out_path.write_bytes(content)
                digest = hashlib.sha256(content).hexdigest()
                file_records.append({"path": inner_rel, "sha256": digest})

            lock_entries.append(
                {
                    "commit": commit,
                    "files": file_records,
                    "license": license_id,
                    "name": dest_name,
                    "repository": repo,
                    "sourcePath": src_prefix,
                }
            )
            print(f"  vendored {dest_name} ({len(file_records)} files)")

    lock_entries.sort(key=lambda item: str(item["name"]))
    lock_payload = {
        "schemaVersion": 1,
        "skills": lock_entries,
    }
    LOCK_FILE.write_text(json.dumps(lock_payload, indent=2, sort_keys=True) + "\n", encoding="utf-8")

    notice_lines = [
        "# Third-Party Notices (Vendored Developer Skills)",
        "",
        "The directories alongside this file under `.agents/skills/` contain curated,",
        "commit-pinned developer skills vendored strictly from official upstream",
        "repositories under the MIT License.",
        "",
        "To refresh or audit checksums, inspect `skills-lock.json` or re-run",
        "`python3 eng/scripts/sync-dev-skills.py`.",
        "",
    ]
    for source in SOURCES:
        repo = str(source["repository"])
        commit = str(source["commit"])
        copyright_line = str(source["copyright"])
        skill_names = sorted(dest for _, dest in source["skills"])  # type: ignore[union-attr]
        notice_lines.extend(
            [
                f"## {repo}",
                "",
                f"- **Repository:** `https://github.com/{repo}`",
                f"- **Pinned Commit:** `{commit}`",
                "- **License:** MIT",
                f"- **Skills:** {', '.join(f'`{s}`' for s in skill_names)}",
                "",
                "```text",
                "MIT License",
                "",
                copyright_line,
                "",
                MIT_TEMPLATE,
                "```",
                "",
            ]
        )
    NOTICES_FILE.write_text("\n".join(notice_lines), encoding="utf-8")

    CLAUDE_DIR.mkdir(parents=True, exist_ok=True)
    if CLAUDE_SKILLS_LINK.is_symlink() or CLAUDE_SKILLS_LINK.exists():
        if CLAUDE_SKILLS_LINK.is_symlink():
            CLAUDE_SKILLS_LINK.unlink()
        else:
            raise RuntimeError(f"{CLAUDE_SKILLS_LINK} exists and is not a symlink")
    CLAUDE_SKILLS_LINK.symlink_to("../.agents/skills")

    print(f"Wrote {LOCK_FILE.relative_to(REPO_ROOT)}, {NOTICES_FILE.relative_to(REPO_ROOT)}, and {CLAUDE_SKILLS_LINK.relative_to(REPO_ROOT)} -> ../.agents/skills")
    print(f"Total vendored skills: {len(lock_entries)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
