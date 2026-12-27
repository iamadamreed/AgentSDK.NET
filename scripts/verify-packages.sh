#!/usr/bin/env bash
set -euo pipefail

PKG_DIR="${1:-artifacts/package/release}"
EXPECTED_VERSION="${2:-}"

PYTHON_BIN="$(command -v python3 || command -v python)"

"$PYTHON_BIN" - "$PKG_DIR" "$EXPECTED_VERSION" <<'PY'
from __future__ import annotations

import sys
import zipfile
from pathlib import Path

pkg_dir = Path(sys.argv[1]).resolve()
expected_version = sys.argv[2].strip()
repo_root = Path(".").resolve()

expected_ids = sorted(
    p.name for p in (repo_root / "src").iterdir() if p.is_dir() and (p / f"{p.name}.csproj").is_file()
)

if len(expected_ids) != 18:
    print(f"ERROR: Expected 18 library projects under src/, found {len(expected_ids)}.", file=sys.stderr)
    sys.exit(1)

if not pkg_dir.is_dir():
    print(f"ERROR: Package directory not found: {pkg_dir}", file=sys.stderr)
    sys.exit(1)

nupkgs = sorted(pkg_dir.glob("*.nupkg"))
snupkgs = sorted(pkg_dir.glob("*.snupkg"))
errors: list[str] = []

if len(nupkgs) != len(expected_ids):
    errors.append(f"Expected {len(expected_ids)} .nupkg files, found {len(nupkgs)}.")
if len(snupkgs) != len(expected_ids):
    errors.append(f"Expected {len(expected_ids)} .snupkg files, found {len(snupkgs)}.")

nupkg_by_id: dict[str, Path] = {}
for path in nupkgs:
    matched_id = None
    for pkg_id in expected_ids:
        prefix = f"{pkg_id}."
        if path.name.startswith(prefix):
            matched_id = pkg_id
            break
    if matched_id is None:
        errors.append(f"Unexpected .nupkg filename: {path.name}")
        continue
    if expected_version and path.name != f"{matched_id}.{expected_version}.nupkg":
        errors.append(
            f"Version mismatch for {path.name}: expected {matched_id}.{expected_version}.nupkg"
        )
    nupkg_by_id[matched_id] = path

snupkg_by_id: dict[str, Path] = {}
for path in snupkgs:
    matched_id = None
    for pkg_id in expected_ids:
        prefix = f"{pkg_id}."
        if path.name.startswith(prefix):
            matched_id = pkg_id
            break
    if matched_id is None:
        errors.append(f"Unexpected .snupkg filename: {path.name}")
        continue
    if expected_version and path.name != f"{matched_id}.{expected_version}.snupkg":
        errors.append(
            f"Version mismatch for {path.name}: expected {matched_id}.{expected_version}.snupkg"
        )
    snupkg_by_id[matched_id] = path

for pkg_id in expected_ids:
    if pkg_id not in nupkg_by_id:
        errors.append(f"Missing .nupkg for {pkg_id}")
    else:
        with zipfile.ZipFile(nupkg_by_id[pkg_id], "r") as zf:
            names = set(zf.namelist())
        required_nupkg = [
            "README.md",
            f"lib/net10.0/{pkg_id}.dll",
            f"lib/net10.0/{pkg_id}.xml",
            f"lib/net11.0/{pkg_id}.dll",
            f"lib/net11.0/{pkg_id}.xml",
        ]
        if pkg_id == "AgentSdk.Abstractions":
            required_nupkg.append("analyzers/dotnet/cs/AgentSdk.Identifiers.SourceGenerator.dll")
        elif pkg_id == "AgentSdk.Mcp":
            required_nupkg.append("analyzers/dotnet/cs/AgentSdk.Mcp.SourceGenerator.dll")
        elif pkg_id == "AgentSdk.BehaviorTree":
            required_nupkg.append("analyzers/dotnet/cs/AgentSdk.BehaviorTree.SourceGenerator.dll")
        for req in required_nupkg:
            if req not in names:
                errors.append(f"{nupkg_by_id[pkg_id].name} missing '{req}'")

    if pkg_id not in snupkg_by_id:
        errors.append(f"Missing .snupkg for {pkg_id}")
    else:
        with zipfile.ZipFile(snupkg_by_id[pkg_id], "r") as zf:
            names = set(zf.namelist())
        required_snupkg = [
            f"lib/net10.0/{pkg_id}.pdb",
            f"lib/net11.0/{pkg_id}.pdb",
        ]
        for req in required_snupkg:
            if req not in names:
                errors.append(f"{snupkg_by_id[pkg_id].name} missing '{req}'")

if errors:
    print("Package verification FAILED:", file=sys.stderr)
    for err in errors:
        print(f"  - {err}", file=sys.stderr)
    sys.exit(1)

version_note = f" (version {expected_version})" if expected_version else ""
print(f"Package verification passed: {len(nupkgs)} .nupkg + {len(snupkgs)} .snupkg{version_note}.")
PY
