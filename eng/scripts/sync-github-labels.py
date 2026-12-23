#!/usr/bin/env python3
"""Sync declarative GitHub labels from .github/labels.yml to a target repository."""

from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
import urllib.parse
from pathlib import Path
from typing import Any

import yaml

REPO_ROOT = Path(__file__).resolve().parents[2]
LABELS_FILE = REPO_ROOT / ".github" / "labels.yml"


def gh_api(endpoint: str, method: str = "GET", payload: dict[str, Any] | None = None) -> Any:
    cmd = ["gh", "api", endpoint, "--method", method]
    stdin_data = None
    if payload is not None:
        cmd.extend(["--input", "-"])
        stdin_data = json.dumps(payload)
    proc = subprocess.run(cmd, input=stdin_data, text=True, capture_output=True, check=False)
    if proc.returncode != 0:
        raise RuntimeError(f"gh api {method} {endpoint} failed ({proc.returncode}): {proc.stderr.strip()}")
    return json.loads(proc.stdout) if proc.stdout.strip() else None


def main() -> int:
    parser = argparse.ArgumentParser(description="Sync .github/labels.yml to a GitHub repository.")
    parser.add_argument("--repo", required=True, help="Target owner/repo slug (e.g., iamadamreed/AgentSDK.NET)")
    args = parser.parse_args()

    if not os.environ.get("GH_TOKEN"):
        print("ERROR: GH_TOKEN environment variable must be set.", file=sys.stderr)
        return 1

    desired = yaml.safe_load(LABELS_FILE.read_text(encoding="utf-8"))
    if not isinstance(desired, list) or not desired:
        print("ERROR: .github/labels.yml must be a non-empty list of label objects.", file=sys.stderr)
        return 1

    existing_raw = gh_api(f"repos/{args.repo}/labels?per_page=100")
    existing = {item["name"]: item for item in existing_raw}

    created = 0
    updated = 0
    for item in desired:
        name = str(item["name"])
        color = str(item["color"]).lstrip("#")
        description = str(item.get("description", ""))
        if name in existing:
            encoded = urllib.parse.quote(name, safe="")
            gh_api(
                f"repos/{args.repo}/labels/{encoded}",
                "PATCH",
                {"name": name, "color": color, "description": description},
            )
            updated += 1
        else:
            gh_api(
                f"repos/{args.repo}/labels",
                "POST",
                {"name": name, "color": color, "description": description},
            )
            created += 1

    print(f"Synced {len(desired)} labels on {args.repo} (created={created}, updated={updated}).")
    return 0


if __name__ == "__main__":
    sys.exit(main())
