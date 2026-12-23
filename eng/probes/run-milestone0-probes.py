#!/usr/bin/env python3
"""Run scratch-isolated Milestone 0 handshake & isolation probes for claude, agy, and grok.

Writes scrubbed, deterministic golden JSON fixtures to tests/AgentSdk.Harness.Tests/Fixtures/.
"""

from __future__ import annotations

import json
import os
import re
import select
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[2]
FIXTURES_DIR = REPO_ROOT / "tests" / "AgentSdk.Harness.Tests" / "Fixtures"
UUID_RE = re.compile(r"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")
EPOCH_MS_RE = re.compile(r"\b\d{13}\b")
VERSION_BUNDLE_RE = re.compile(r"@[0-9a-f0-9]+\.[0-9a-f0-9]+")


def resolve_real_binary(name: str, fallback_candidates: list[Path]) -> str:
    """Resolve underlying real CLI binary against host HOME before scratch isolation."""
    for candidate in fallback_candidates:
        if candidate.exists():
            resolved = os.path.realpath(candidate)
            if os.access(resolved, os.X_OK):
                return resolved
    found = shutil.which(name)
    if found:
        resolved = os.path.realpath(found)
        if os.access(resolved, os.X_OK):
            return resolved
    raise FileNotFoundError(f"Unable to locate executable for '{name}'")


def make_isolated_env(scratch: Path) -> dict[str, str]:
    dirs = {
        "HOME": scratch / "home",
        "XDG_CONFIG_HOME": scratch / "xdg-config",
        "XDG_DATA_HOME": scratch / "xdg-data",
        "XDG_STATE_HOME": scratch / "xdg-state",
        "XDG_CACHE_HOME": scratch / "xdg-cache",
        "CLAUDE_CONFIG_DIR": scratch / "claude-config",
        "GROK_HOME": scratch / "grok-home",
    }
    for d in dirs.values():
        d.mkdir(parents=True, exist_ok=True)
    env = {
        "PATH": os.environ.get("PATH", "/usr/bin:/bin"),
        "TMPDIR": str(scratch / "tmp"),
        "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC": "1",
        "DISABLE_TELEMETRY": "1",
        "DISABLE_AUTOUPDATER": "1",
        "ENABLE_CLAUDEAI_MCP_SERVERS": "false",
        "CLAUDE_CODE_DISABLE_BACKGROUND_TASKS": "1",
    }
    (scratch / "tmp").mkdir(parents=True, exist_ok=True)
    for k, v in dirs.items():
        env[k] = str(v)
    return env


def scrub_text(value: str, scratch: Path, host_home: str) -> str:
    candidates = {
        str(scratch),
        os.path.realpath(str(scratch)),
        f"/private{scratch}" if str(scratch).startswith("/var/") else str(scratch),
    }
    out = value
    for c in sorted(candidates, key=len, reverse=True):
        if c:
            out = out.replace(c, "/workspace/probe")
    if host_home:
        out = out.replace(host_home, "/workspace/probe-home")
    # Scrub encoded cwd directory slugs generated from temp paths
    out = re.sub(r"%2F(?:private%2F)?var%2Ffolders%2F[^/]+", "encoded-probe-cwd", out)
    out = re.sub(r"-?(?:private-)?var-folders-[A-Za-z0-9_-]+", "encoded-probe-cwd", out)
    out = re.sub(r"/(?:private/)?var/folders/[A-Za-z0-9_./-]+", "/workspace/probe", out)
    out = re.sub(r"/(?:Users|home)/[A-Za-z0-9._-]+", "/workspace/probe-home", out)
    out = re.sub(r"/tmp/cc-socks/\d+\.sock", "/tmp/cc-socks/00000.sock", out)
    out = re.sub(r"acp-server-\d{8}_\d{6}-\d+\.log", "acp-server-00000000_000000-00000.log", out)
    out = UUID_RE.sub("00000000-0000-0000-0000-000000000000", out)
    out = EPOCH_MS_RE.sub("0000000000000", out)
    out = VERSION_BUNDLE_RE.sub("@scrubbed", out)
    return out


def scrub_obj(obj: Any, scratch: Path, host_home: str) -> Any:
    if isinstance(obj, str):
        return scrub_text(obj, scratch, host_home)
    if isinstance(obj, list):
        return [scrub_obj(item, scratch, host_home) for item in obj]
    if isinstance(obj, dict):
        result: dict[str, Any] = {}
        for k, v in sorted(obj.items()):
            if k in {"apiKeySource", "user_id"}:
                continue
            if k == "hostname":
                result[k] = "scrubbed-host"
                continue
            if k == "written_at":
                result[k] = "2026-01-01T00:00:00.000Z"
                continue
            result[scrub_text(str(k), scratch, host_home)] = scrub_obj(v, scratch, host_home)
        return result
    return obj


def list_created_files(scratch: Path, host_home: str) -> list[str]:
    files: list[str] = []
    for dirpath, _, filenames in os.walk(scratch):
        for fname in filenames:
            rel = Path(dirpath, fname).relative_to(scratch).as_posix()
            files.append(scrub_text(rel, scratch, host_home))
    return sorted(files)


def acp_exchange(
    cmd: list[str],
    env: dict[str, str],
    cwd: Path,
    timeout_s: float = 10.0,
) -> tuple[dict[str, Any] | None, dict[str, Any] | None, list[str], int | None]:
    proc = subprocess.Popen(
        cmd,
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
        stderr=subprocess.PIPE,
        env=env,
        cwd=str(cwd),
        text=True,
        bufsize=1,
    )
    init_result: dict[str, Any] | None = None
    session_new_error: dict[str, Any] | None = None
    setup_steps: list[str] = []
    assert proc.stdin is not None and proc.stdout is not None

    def send(payload: dict[str, Any]) -> None:
        proc.stdin.write(json.dumps(payload) + "\n")
        proc.stdin.flush()

    deadline = time.monotonic() + timeout_s
    try:
        send(
            {
                "jsonrpc": "2.0",
                "id": 1,
                "method": "initialize",
                "params": {
                    "protocolVersion": 1,
                    "clientCapabilities": {},
                    "clientInfo": {"name": "agentsdk-probe", "version": "0.1.0"},
                },
            }
        )
        sent_session_new = False
        while time.monotonic() < deadline:
            remaining = max(0.05, deadline - time.monotonic())
            ready, _, _ = select.select([proc.stdout], [], [], min(remaining, 0.5))
            if not ready:
                if proc.poll() is not None:
                    break
                continue
            line = proc.stdout.readline()
            if not line:
                break
            line = line.strip()
            if not line.startswith("{"):
                continue
            try:
                msg = json.loads(line)
            except json.JSONDecodeError:
                continue

            if msg.get("id") == 1 and "result" in msg:
                init_result = msg["result"]
                if not sent_session_new:
                    sent_session_new = True
                    send(
                        {
                            "jsonrpc": "2.0",
                            "id": 2,
                            "method": "session/new",
                            "params": {"cwd": str(cwd), "mcpServers": []},
                        }
                    )
            elif msg.get("method") == "_x.ai/session/setup":
                params = msg.get("params") or {}
                step = params.get("step") or params.get("name") or params.get("phase")
                if isinstance(step, str) and step not in setup_steps:
                    setup_steps.append(step)
            elif msg.get("id") == 2:
                if "error" in msg:
                    session_new_error = msg["error"]
                elif "result" in msg:
                    session_new_error = {"unexpectedResult": True}
                break
    finally:
        try:
            proc.stdin.close()
        except OSError:
            pass
        if proc.poll() is None:
            proc.terminate()
            try:
                proc.wait(timeout=3)
            except subprocess.TimeoutExpired:
                proc.kill()
                proc.wait(timeout=2)
    return init_result, session_new_error, setup_steps, proc.returncode


def probe_claude(host_home: str) -> dict[str, Any]:
    binary = resolve_real_binary(
        "claude",
        [Path(host_home) / ".local" / "bin" / "claude"],
    )
    scratch = Path(tempfile.mkdtemp(prefix="agentsdk-probe-claude-"))
    try:
        env = make_isolated_env(scratch)
        version_proc = subprocess.run(
            [binary, "--version"], env=env, cwd=str(scratch), capture_output=True, text=True, timeout=5
        )
        msg = json.dumps({"type": "user", "message": {"role": "user", "content": "ping"}}) + "\n"
        proc = subprocess.run(
            [binary, "-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose"],
            input=msg,
            env=env,
            cwd=str(scratch),
            capture_output=True,
            text=True,
            timeout=10,
        )
        init_frame: dict[str, Any] | None = None
        for raw_line in proc.stdout.splitlines():
            raw_line = raw_line.strip()
            if not raw_line.startswith("{"):
                continue
            try:
                parsed = json.loads(raw_line)
            except json.JSONDecodeError:
                continue
            if parsed.get("type") == "system" and parsed.get("subtype") == "init":
                init_frame = parsed
                break
        if init_frame is None:
            raise RuntimeError(f"Claude probe did not emit system/init frame (rc={proc.returncode}, stderr={proc.stderr[:300]})")

        created = list_created_files(scratch, host_home)
        return scrub_obj(
            {
                "probe": "claude-stream-json-handshake",
                "cliVersion": version_proc.stdout.strip(),
                "isolated": True,
                "exitCode": proc.returncode,
                "initFrame": init_frame,
                "createdFiles": created,
            },
            scratch,
            host_home,
        )
    finally:
        shutil.rmtree(scratch, ignore_errors=True)


def probe_antigravity(host_home: str) -> dict[str, Any]:
    binary = resolve_real_binary(
        "agy",
        [Path(host_home) / ".local" / "bin" / "agy"],
    )
    scratch = Path(tempfile.mkdtemp(prefix="agentsdk-probe-agy-"))
    try:
        env = make_isolated_env(scratch)
        init_result, session_new_error, _, _ = acp_exchange(
            [binary, "acp", "--stdio", "--disable-telemetry"],
            env=env,
            cwd=scratch,
            timeout_s=10.0,
        )
        if init_result is None:
            raise RuntimeError("Antigravity ACP probe did not receive initialize result.")
        created = list_created_files(scratch, host_home)
        return scrub_obj(
            {
                "probe": "antigravity-acp-handshake",
                "isolated": True,
                "isolationRule": "HOME=<sessionHomeDir> with default HOME-relative --gemini-dir (.gemini) and --app-data-dir (antigravity-cli)",
                "initializeResult": init_result,
                "unauthenticatedSessionNewError": session_new_error,
                "createdFiles": created,
            },
            scratch,
            host_home,
        )
    finally:
        shutil.rmtree(scratch, ignore_errors=True)


def probe_grok(host_home: str) -> dict[str, Any]:
    binary = resolve_real_binary(
        "grok",
        [Path(host_home) / ".grok" / "bin" / "grok"],
    )
    scratch = Path(tempfile.mkdtemp(prefix="agentsdk-probe-grok-"))
    try:
        env = make_isolated_env(scratch)
        init_result, session_new_error, setup_steps, _ = acp_exchange(
            [binary, "agent", "stdio"],
            env=env,
            cwd=scratch,
            timeout_s=10.0,
        )
        if init_result is None:
            raise RuntimeError("Grok ACP probe did not receive initialize result.")
        created = list_created_files(scratch, host_home)
        return scrub_obj(
            {
                "probe": "grok-acp-handshake",
                "isolated": True,
                "isolationRule": "HOME=<sessionHomeDir> and GROK_HOME=<sessionGrokHome>",
                "initializeResult": init_result,
                "sessionSetupSteps": setup_steps,
                "unauthenticatedSessionNewError": session_new_error,
                "createdFiles": created,
            },
            scratch,
            host_home,
        )
    finally:
        shutil.rmtree(scratch, ignore_errors=True)


def main() -> int:
    host_home = os.environ.get("HOME", "")
    FIXTURES_DIR.mkdir(parents=True, exist_ok=True)

    suites = [
        ("claude-stream-json-handshake.golden.json", probe_claude),
        ("antigravity-acp-handshake.golden.json", probe_antigravity),
        ("grok-acp-handshake.golden.json", probe_grok),
    ]
    for filename, fn in suites:
        print(f"Running {filename} ...")
        payload = fn(host_home)
        out_path = FIXTURES_DIR / filename
        out_path.write_text(json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8")
        print(f"  wrote {out_path.relative_to(REPO_ROOT)} ({len(payload.get('createdFiles', []))} scratch files)")
    return 0


if __name__ == "__main__":
    sys.exit(main())
