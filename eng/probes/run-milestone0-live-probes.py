#!/usr/bin/env python3
"""Run authenticated scratch-isolated Milestone 0 live probes (P-01..P-05).

SAFETY:
- Never prints, logs, or commits credential file contents.
- Copies existing host auth files only via shutil.copy2 with 0600 permissions
  into ephemeral tempfile.mkdtemp directories, removed in finally blocks.
- Aggressively scrubs all golden fixtures before writing to disk.
"""

from __future__ import annotations

import argparse
import hashlib
import http.server
import json
import os
import re
import secrets
import select
import shutil
import socketserver
import subprocess
import sys
import tempfile
import threading
import time
from pathlib import Path
from typing import Any

REPO_ROOT = Path(__file__).resolve().parents[2]
FIXTURES_DIR = REPO_ROOT / "tests" / "AgentSdk.Harness.Tests" / "Fixtures"

UUID_RE = re.compile(r"\b[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}\b")
HEX_ID_RE = re.compile(r"\b[0-9a-f]{24,64}\b")
EMAIL_RE = re.compile(r"\b[A-Za-z0-9._%+-]+@[A-Za-z0-9.-]+\.[A-Za-z]{2,}\b")
ISO_TS_RE = re.compile(r"\b\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(?:\.\d+)?(?:Z|[+-]\d{2}:\d{2})\b")
EPOCH_MS_RE = re.compile(r"\b\d{13}\b")
SECRET_PREFIX_RE = re.compile(
    r"\b(?:sk-ant-|sk-|xai-|AIza|ya29\.|eyJ|ghp_|gho_)[A-Za-z0-9._\-]{8,}\b"
)
SCRUB_KEYS = {
    "apiKey",
    "api_key",
    "apiKeySource",
    "accessToken",
    "access_token",
    "refreshToken",
    "refresh_token",
    "idToken",
    "id_token",
    "email",
    "user_id",
    "userId",
    "accountId",
    "account_id",
    "organizationId",
    "organization_id",
    "orgId",
    "org_id",
    "clientId",
    "client_id",
    "token",
    "secret",
    "signature",
}


def resolve_real_binary(name: str, fallback_candidates: list[Path]) -> str:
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


def copy_secret_file(src: Path, dst: Path) -> bool:
    if not src.is_file():
        return False
    dst.parent.mkdir(parents=True, exist_ok=True)
    shutil.copy2(src, dst)
    os.chmod(dst, 0o600)
    return True


def make_isolated_env(scratch: Path, extra_path_dirs: list[Path] | None = None) -> dict[str, str]:
    dirs = {
        "HOME": scratch / "home",
        "XDG_CONFIG_HOME": scratch / "xdg-config",
        "XDG_DATA_HOME": scratch / "xdg-data",
        "XDG_STATE_HOME": scratch / "xdg-state",
        "XDG_CACHE_HOME": scratch / "xdg-cache",
        "CLAUDE_CONFIG_DIR": scratch / "claude-config",
        "GROK_HOME": scratch / "grok-home",
        "TMPDIR": scratch / "tmp",
    }
    for d in dirs.values():
        d.mkdir(parents=True, exist_ok=True)

    path_parts = [str(p) for p in (extra_path_dirs or [])]
    path_parts.extend(["/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin"])
    env = {
        "PATH": os.pathsep.join(path_parts),
        "LANG": "en_US.UTF-8",
        "CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC": "1",
        "DISABLE_TELEMETRY": "1",
        "DISABLE_AUTOUPDATER": "1",
        "ENABLE_CLAUDEAI_MCP_SERVERS": "false",
        "CLAUDE_CODE_DISABLE_BACKGROUND_TASKS": "1",
    }
    for k, v in dirs.items():
        env[k] = str(v)
    return env


def scrub_text(value: str, scratch_dirs: list[Path], host_home: str, extra_secrets: list[str] | None = None) -> str:
    out = value
    for s in extra_secrets or []:
        if s and len(s) >= 6:
            out = out.replace(s, "scrubbed-token")
    candidates: set[str] = set()
    for sc in scratch_dirs:
        candidates.add(str(sc))
        candidates.add(os.path.realpath(str(sc)))
        if str(sc).startswith("/var/"):
            candidates.add(f"/private{sc}")
    for c in sorted(candidates, key=len, reverse=True):
        if c:
            out = out.replace(c, "/workspace/probe")
    if host_home:
        out = out.replace(host_home, "/workspace/probe-home")
    out = re.sub(r"http://127\.0\.0\.1:\d+/mcp/[A-Za-z0-9_-]+", "http://127.0.0.1:0/mcp/scrubbed-token", out)
    out = re.sub(r"127\.0\.0\.1:\d+", "127.0.0.1:0", out)
    out = re.sub(r"%2F(?:private%2F)?var%2Ffolders%2F[^/]+", "encoded-probe-cwd", out)
    out = re.sub(r"-?(?:private-)?var-folders-[A-Za-z0-9_-]+", "encoded-probe-cwd", out)
    out = re.sub(r"/(?:private/)?var/folders/[A-Za-z0-9_./-]+", "/workspace/probe", out)
    out = re.sub(r"/(?:Users|home)/[A-Za-z0-9._-]+", "/workspace/probe-home", out)
    out = re.sub(r"/tmp/cc-socks/\d+\.sock", "/tmp/cc-socks/00000.sock", out)
    out = re.sub(r"acp-server-\d{8}_\d{6}-\d+\.log", "acp-server-00000000_000000-00000.log", out)
    out = SECRET_PREFIX_RE.sub("scrubbed-secret", out)
    out = EMAIL_RE.sub("probe@example.com", out)
    out = UUID_RE.sub("00000000-0000-0000-0000-000000000000", out)
    out = ISO_TS_RE.sub("2026-01-01T00:00:00.000Z", out)
    out = EPOCH_MS_RE.sub("0000000000000", out)
    out = HEX_ID_RE.sub("000000000000000000000000", out)
    return out


def scrub_obj(obj: Any, scratch_dirs: list[Path], host_home: str, extra_secrets: list[str] | None = None) -> Any:
    if isinstance(obj, str):
        return scrub_text(obj, scratch_dirs, host_home, extra_secrets)
    if isinstance(obj, list):
        return [scrub_obj(item, scratch_dirs, host_home, extra_secrets) for item in obj]
    if isinstance(obj, dict):
        result: dict[str, Any] = {}
        for k, v in sorted(obj.items()):
            ks = str(k)
            if ks in SCRUB_KEYS:
                continue
            if ks == "hostname":
                result[ks] = "scrubbed-host"
                continue
            if ks == "written_at":
                result[ks] = "2026-01-01T00:00:00.000Z"
                continue
            result[scrub_text(ks, scratch_dirs, host_home, extra_secrets)] = scrub_obj(
                v, scratch_dirs, host_home, extra_secrets
            )
        return result
    return obj


def summarize_wire_shape(obj: Any, max_depth: int = 8) -> Any:
    """Summarize large text payloads while keeping exact JSON-RPC schema & key names."""
    if max_depth <= 0:
        return "<depth-limit>"
    if isinstance(obj, dict):
        return {k: summarize_wire_shape(v, max_depth - 1) for k, v in sorted(obj.items())}
    if isinstance(obj, list):
        if len(obj) > 10:
            return [summarize_wire_shape(x, max_depth - 1) for x in obj[:5]] + [f"<...{len(obj) - 5} more items>"]
        return [summarize_wire_shape(x, max_depth - 1) for x in obj]
    if isinstance(obj, str) and len(obj) > 400:
        return obj[:200] + f"...<len={len(obj)}>"
    return obj


class AcpClient:
    def __init__(self, cmd: list[str], env: dict[str, str], cwd: Path) -> None:
        self.proc = subprocess.Popen(
            cmd,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE,
            stderr=subprocess.PIPE,
            env=env,
            cwd=str(cwd),
            text=True,
            bufsize=1,
        )
        self.next_id = 1
        self.stderr_lines: list[str] = []
        self._stderr_thread = threading.Thread(target=self._drain_stderr, daemon=True)
        self._stderr_thread.start()

    def _drain_stderr(self) -> None:
        assert self.proc.stderr is not None
        for line in self.proc.stderr:
            if len(self.stderr_lines) < 200:
                self.stderr_lines.append(line.rstrip("\n"))

    def send(self, payload: dict[str, Any]) -> None:
        assert self.proc.stdin is not None
        self.proc.stdin.write(json.dumps(payload) + "\n")
        self.proc.stdin.flush()

    def send_request(self, method: str, params: dict[str, Any]) -> int:
        req_id = self.next_id
        self.next_id += 1
        self.send({"jsonrpc": "2.0", "id": req_id, "method": method, "params": params})
        return req_id

    def send_notification(self, method: str, params: dict[str, Any]) -> None:
        self.send({"jsonrpc": "2.0", "method": method, "params": params})

    def send_response(self, req_id: Any, result: dict[str, Any]) -> None:
        self.send({"jsonrpc": "2.0", "id": req_id, "result": result})

    def read_until(
        self,
        target_id: int,
        timeout_s: float = 45.0,
        permission_handler: Any = None,
    ) -> tuple[dict[str, Any] | None, list[dict[str, Any]], list[dict[str, Any]]]:
        assert self.proc.stdout is not None
        updates: list[dict[str, Any]] = []
        perm_requests: list[dict[str, Any]] = []
        response: dict[str, Any] | None = None
        deadline = time.monotonic() + timeout_s

        while time.monotonic() < deadline:
            remaining = max(0.05, deadline - time.monotonic())
            ready, _, _ = select.select([self.proc.stdout], [], [], min(remaining, 0.5))
            if not ready:
                if self.proc.poll() is not None:
                    break
                continue
            raw = self.proc.stdout.readline()
            if not raw:
                break
            raw = raw.strip()
            if not raw.startswith("{"):
                continue
            try:
                msg = json.loads(raw)
            except json.JSONDecodeError:
                continue

            if "method" in msg and "id" in msg:
                if msg["method"] == "session/request_permission":
                    perm_requests.append(msg)
                    if permission_handler is not None:
                        result = permission_handler(msg)
                    else:
                        options = (msg.get("params") or {}).get("options") or []
                        chosen = None
                        for opt in options:
                            if opt.get("kind") in ("allow_once", "allow"):
                                chosen = opt.get("optionId")
                                break
                        if chosen is None and options:
                            chosen = options[0].get("optionId")
                        result = {
                            "outcome": {"outcome": "selected", "optionId": chosen}
                            if chosen is not None
                            else {"outcome": "cancelled"}
                        }
                    self.send_response(msg["id"], result)
                else:
                    updates.append(msg)
                continue

            if "method" in msg:
                updates.append(msg)
                continue

            if msg.get("id") == target_id:
                response = msg
                break

        return response, updates, perm_requests

    def close(self) -> int | None:
        try:
            if self.proc.stdin is not None:
                self.proc.stdin.close()
        except OSError:
            pass
        if self.proc.poll() is None:
            self.proc.terminate()
            try:
                self.proc.wait(timeout=3)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait(timeout=2)
        self._stderr_thread.join(timeout=1)
        return self.proc.returncode


def collect_text_from_updates(updates: list[dict[str, Any]]) -> str:
    parts: list[str] = []
    for u in updates:
        if u.get("method") != "session/update":
            continue
        upd = (u.get("params") or {}).get("update") or {}
        if upd.get("sessionUpdate") == "agent_message_chunk":
            content = upd.get("content") or {}
            if isinstance(content, dict) and content.get("type") == "text":
                parts.append(str(content.get("text", "")))
    return "".join(parts)


def sample_updates_by_kind(updates: list[dict[str, Any]]) -> dict[str, Any]:
    samples: dict[str, Any] = {}
    counts: dict[str, int] = {}
    for u in updates:
        method = u.get("method", "unknown")
        if method == "session/update":
            kind = str(((u.get("params") or {}).get("update") or {}).get("sessionUpdate", "unknown"))
            key = f"session/update:{kind}"
        else:
            key = method
        counts[key] = counts.get(key, 0) + 1
        if key not in samples:
            samples[key] = summarize_wire_shape(u)
    return {"counts": dict(sorted(counts.items())), "samples": dict(sorted(samples.items()))}


def list_created_files(root: Path, scratch_dirs: list[Path], host_home: str) -> list[str]:
    files: list[str] = []
    for dirpath, _, filenames in os.walk(root):
        for fname in filenames:
            rel = Path(dirpath, fname).relative_to(root).as_posix()
            # Never emit oauth token names awkwardly? Keep filename only (no contents).
            files.append(scrub_text(rel, scratch_dirs, host_home))
    return sorted(files)


def probe_p01_p02_antigravity(host_home: str) -> dict[str, Any]:
    binary = resolve_real_binary("agy", [Path(host_home) / ".local" / "bin" / "agy"])
    oauth_src = Path(host_home) / ".gemini" / "antigravity-cli" / "antigravity-oauth-token"
    if not oauth_src.is_file():
        raise RuntimeError("Missing host Antigravity OAuth token file (cannot run P-01).")

    scratch = Path(tempfile.mkdtemp(prefix="agentsdk-p01-agy-"))
    auth_scratch = Path(tempfile.mkdtemp(prefix="agentsdk-p02-agy-auth-"))
    try:
        repo = scratch / "repo"
        repo.mkdir(parents=True)
        (repo / "probe.txt").write_text("AGY_FILE_CONTENT_55\n", encoding="utf-8")

        env = make_isolated_env(scratch)
        oauth_dst = scratch / "home" / ".gemini" / "antigravity-cli" / "antigravity-oauth-token"
        copy_secret_file(oauth_src, oauth_dst)

        client = AcpClient([binary, "acp", "--stdio", "--disable-telemetry"], env, repo)
        try:
            init_id = client.send_request(
                "initialize",
                {
                    "protocolVersion": 1,
                    "clientCapabilities": {},
                    "clientInfo": {"name": "agentsdk-m0-probe", "version": "0.1.0"},
                },
            )
            init_resp, _, _ = client.read_until(init_id, timeout_s=15)
            if not init_resp or "result" not in init_resp:
                raise RuntimeError(f"P-01 initialize failed: {init_resp}")

            new_id = client.send_request(
                "session/new",
                {
                    "cwd": str(repo),
                    "mcpServers": [],
                    "_meta": {
                        "antigravity": {
                            "systemPrompt": {
                                "append": "When answering prompts, always include the literal token M0PROBE."
                            }
                        }
                    },
                },
            )
            new_resp, new_updates, _ = client.read_until(new_id, timeout_s=20)
            if not new_resp or "result" not in new_resp:
                raise RuntimeError(f"P-01 session/new failed: {new_resp} stderr={client.stderr_lines[-5:]}")
            session_id = new_resp["result"]["sessionId"]

            # Turn 1: simple reply + turnUsage + systemPrompt.append check
            p1_id = client.send_request(
                "session/prompt",
                {
                    "sessionId": session_id,
                    "prompt": [{"type": "text", "text": "Reply with one short line confirming your system prompt marker."}],
                },
            )
            p1_resp, p1_updates, p1_perms = client.read_until(p1_id, timeout_s=45)
            p1_text = collect_text_from_updates(p1_updates)

            # Turn 2: trigger file read tool + permission request
            p2_id = client.send_request(
                "session/prompt",
                {
                    "sessionId": session_id,
                    "prompt": [{"type": "text", "text": "Read probe.txt in the current workspace and reply with its exact text."}],
                },
            )
            p2_resp, p2_updates, p2_perms = client.read_until(p2_id, timeout_s=60)
            p2_text = collect_text_from_updates(p2_updates)

            # Fork session
            fork_id = client.send_request(
                "session/fork",
                {"sessionId": session_id, "cwd": str(repo), "mcpServers": []},
            )
            fork_resp, fork_updates, _ = client.read_until(fork_id, timeout_s=20)
            forked_session_id = (fork_resp or {}).get("result", {}).get("sessionId")

            # Cancel turn on forked session (or main session if fork failed)
            cancel_target = forked_session_id or session_id
            cancel_prompt_id = client.send_request(
                "session/prompt",
                {
                    "sessionId": cancel_target,
                    "prompt": [{"type": "text", "text": "Write a detailed 2000-word essay explaining distributed consensus protocols."}],
                },
            )
            time.sleep(0.4)
            client.send_notification("session/cancel", {"sessionId": cancel_target})
            cancel_resp, cancel_updates, _ = client.read_until(cancel_prompt_id, timeout_s=20)

            # Close sessions
            close_id = client.send_request("session/close", {"sessionId": session_id})
            close_resp, _, _ = client.read_until(close_id, timeout_s=10)
            if forked_session_id:
                fc_id = client.send_request("session/close", {"sessionId": forked_session_id})
                client.read_until(fc_id, timeout_s=10)
        finally:
            rc = client.close()

        # P-02 headless auth method probes (with fake key — zero real credentials needed)
        auth_repo = auth_scratch / "repo"
        auth_repo.mkdir(parents=True)
        auth_env = make_isolated_env(auth_scratch)
        auth_env["GEMINI_API_KEY"] = "AIzaSyDummyProbeKeyNotReal000000000"
        auth_results: dict[str, Any] = {}
        auth_client = AcpClient([binary, "acp", "--stdio", "--disable-telemetry"], auth_env, auth_repo)
        try:
            ai_id = auth_client.send_request(
                "initialize",
                {
                    "protocolVersion": 1,
                    "clientCapabilities": {},
                    "clientInfo": {"name": "agentsdk-m0-p02", "version": "0.1.0"},
                },
            )
            auth_init_resp, _, _ = auth_client.read_until(ai_id, timeout_s=15)
            auth_results["advertisedAuthMethods"] = (auth_init_resp or {}).get("result", {}).get("authMethods", [])
            for method_id in ("gemini-api-key", "agent-platform"):
                mid = auth_client.send_request("authenticate", {"methodId": method_id})
                mresp, _, _ = auth_client.read_until(mid, timeout_s=15)
                auth_results[f"authenticate:{method_id}"] = summarize_wire_shape(mresp)
        finally:
            auth_client.close()

        result = {
            "probe": "antigravity-acp-authenticated",
            "cliVersion": (init_resp.get("result") or {}).get("agentInfo", {}).get("version"),
            "exitCode": rc,
            "systemPromptAppendObserved": "M0PROBE" in p1_text,
            "turn1": {
                "replyContainsM0PROBE": "M0PROBE" in p1_text,
                "response": summarize_wire_shape(p1_resp),
                "updates": sample_updates_by_kind(p1_updates),
                "permissionRequestsCount": len(p1_perms),
            },
            "turn2ToolRead": {
                "replyContainsFileContent": "AGY_FILE_CONTENT_55" in p2_text,
                "response": summarize_wire_shape(p2_resp),
                "updates": sample_updates_by_kind(p2_updates),
                "permissionRequests": [summarize_wire_shape(p) for p in p2_perms[:3]],
            },
            "sessionNew": {
                "response": summarize_wire_shape(new_resp),
                "updates": sample_updates_by_kind(new_updates),
            },
            "sessionFork": {
                "succeeded": bool(forked_session_id and forked_session_id != session_id),
                "distinctSessionId": bool(forked_session_id and forked_session_id != session_id),
                "response": summarize_wire_shape(fork_resp),
                "updates": sample_updates_by_kind(fork_updates),
            },
            "sessionCancel": {
                "response": summarize_wire_shape(cancel_resp),
                "updates": sample_updates_by_kind(cancel_updates),
            },
            "sessionClose": summarize_wire_shape(close_resp),
            "p02HeadlessAuth": auth_results,
            "createdFilesSample": [
                f for f in list_created_files(scratch, [scratch, auth_scratch], host_home)
                if "/builtin/" not in f and "/docs/" not in f
            ],
        }
        return scrub_obj(result, [scratch, auth_scratch], host_home, ["AIzaSyDummyProbeKeyNotReal000000000"])
    finally:
        shutil.rmtree(scratch, ignore_errors=True)
        shutil.rmtree(auth_scratch, ignore_errors=True)


def probe_p03_grok(host_home: str) -> dict[str, Any]:
    binary = resolve_real_binary("grok", [Path(host_home) / ".grok" / "bin" / "grok"])
    auth_src = Path(host_home) / ".grok" / "auth.json"
    if not auth_src.is_file():
        raise RuntimeError("Missing host ~/.grok/auth.json (cannot run P-03).")

    scratch = Path(tempfile.mkdtemp(prefix="agentsdk-p03-grok-"))
    auth_scratch = Path(tempfile.mkdtemp(prefix="agentsdk-p03-grok-auth-"))
    try:
        repo = scratch / "repo"
        repo.mkdir(parents=True)
        env = make_isolated_env(scratch)

        # Copy ONLY auth.json into isolated GROK_HOME
        copy_secret_file(auth_src, scratch / "grok-home" / "auth.json")

        # Verify host ~/.claude, ~/.grok, ~/.cursor isolation via decoy in scratch home
        decoy_claude = scratch / "home" / ".claude" / "CLAUDE.md"
        decoy_claude.parent.mkdir(parents=True, exist_ok=True)
        decoy_claude.write_text("DECOY_CLAUDE_MARKER_99\n", encoding="utf-8")

        inspect_proc = subprocess.run(
            [binary, "--no-memory", "inspect", "--json"],
            env=env,
            cwd=str(repo),
            stdin=subprocess.DEVNULL,
            capture_output=True,
            text=True,
            timeout=15,
        )
        inspect_json = {}
        try:
            inspect_json = json.loads(inspect_proc.stdout)
        except json.JSONDecodeError:
            inspect_json = {"rawStdoutLen": len(inspect_proc.stdout), "exitCode": inspect_proc.returncode}

        client = AcpClient([binary, "--no-memory", "agent", "--no-leader", "stdio"], env, repo)
        try:
            init_id = client.send_request(
                "initialize",
                {
                    "protocolVersion": 1,
                    "clientCapabilities": {},
                    "clientInfo": {"name": "agentsdk-m0-p03", "version": "0.1.0"},
                },
            )
            init_resp, _, _ = client.read_until(init_id, timeout_s=20)
            if not init_resp or "result" not in init_resp:
                raise RuntimeError(f"P-03 initialize failed: {init_resp}")

            new_id = client.send_request("session/new", {"cwd": str(repo), "mcpServers": []})
            new_resp, new_updates, _ = client.read_until(new_id, timeout_s=25)
            if not new_resp or "result" not in new_resp:
                raise RuntimeError(f"P-03 session/new failed: {new_resp} stderr={client.stderr_lines[-8:]}")
            session_id = new_resp["result"]["sessionId"]

            p1_id = client.send_request(
                "session/prompt",
                {
                    "sessionId": session_id,
                    "prompt": [{"type": "text", "text": "Reply with one word only: PONG"}],
                },
            )
            p1_resp, p1_updates, p1_perms = client.read_until(p1_id, timeout_s=45)
            p1_text = collect_text_from_updates(p1_updates)

            # Test _x.ai/session/fork (Grok 1.0.116 requires sourceSessionId, sourceCwd, newCwd)
            fork_id = client.send_request(
                "_x.ai/session/fork",
                {"sourceSessionId": session_id, "sourceCwd": str(repo), "newCwd": str(repo)},
            )
            fork_resp, fork_updates, _ = client.read_until(fork_id, timeout_s=20)
            fork_result = (fork_resp or {}).get("result") or {}
            forked_id = fork_result.get("newSessionId") or fork_result.get("sessionId")
            if forked_id and forked_id != session_id:
                fc_id = client.send_request("session/close", {"sessionId": forked_id})
                client.read_until(fc_id, timeout_s=10)

            # Also check standard session/fork to confirm behavior
            std_fork_id = client.send_request("session/fork", {"sessionId": session_id, "cwd": str(repo)})
            std_fork_resp, _, _ = client.read_until(std_fork_id, timeout_s=10)

            close_id = client.send_request("session/close", {"sessionId": session_id})
            close_resp, _, _ = client.read_until(close_id, timeout_s=10)
        finally:
            rc = client.close()

        # Test auth_provider_command invocation in completely fresh GROK_HOME
        auth_repo = auth_scratch / "repo"
        auth_repo.mkdir(parents=True)
        auth_env = make_isolated_env(auth_scratch)
        marker_file = auth_scratch / "auth-provider-ran.txt"
        mock_auth = auth_scratch / "mock-auth.sh"
        mock_auth.write_text(f"#!/bin/sh\necho invoked > '{marker_file}'\necho 'fake-probe-token-000'\n", encoding="utf-8")
        os.chmod(mock_auth, 0o700)
        (auth_scratch / "grok-home" / "config.toml").write_text(
            f'[auth]\nauth_provider_command = "{mock_auth}"\n',
            encoding="utf-8",
        )
        ap_client = AcpClient([binary, "--no-memory", "agent", "--no-leader", "stdio"], auth_env, auth_repo)
        try:
            ap_init_id = ap_client.send_request(
                "initialize",
                {
                    "protocolVersion": 1,
                    "clientCapabilities": {},
                    "clientInfo": {"name": "agentsdk-m0-p03-ap", "version": "0.1.0"},
                },
            )
            ap_init_resp, _, _ = ap_client.read_until(ap_init_id, timeout_s=15)
            ap_new_id = ap_client.send_request("session/new", {"cwd": str(auth_repo), "mcpServers": []})
            ap_new_resp, _, _ = ap_client.read_until(ap_new_id, timeout_s=15)
            ap_auth_id = ap_client.send_request("authenticate", {"methodId": "grok.com"})
            ap_auth_resp, _, _ = ap_client.read_until(ap_auth_id, timeout_s=15)
        finally:
            ap_client.close()

        # Test XAI_API_KEY fallback detection in fresh GROK_HOME (fake key, checks whether error shifts past "no auth")
        xai_scratch = Path(tempfile.mkdtemp(prefix="agentsdk-p03-grok-xai-"))
        try:
            xai_repo = xai_scratch / "repo"
            xai_repo.mkdir(parents=True)
            xai_env = make_isolated_env(xai_scratch)
            xai_env["XAI_API_KEY"] = "xai-DummyProbeKeyNotReal000000000"
            xai_client = AcpClient([binary, "--no-memory", "agent", "--no-leader", "stdio"], xai_env, xai_repo)
            try:
                xi_id = xai_client.send_request(
                    "initialize",
                    {"protocolVersion": 1, "clientCapabilities": {}, "clientInfo": {"name": "agentsdk-m0-xai", "version": "0.1.0"}},
                )
                xai_client.read_until(xi_id, timeout_s=15)
                xn_id = xai_client.send_request("session/new", {"cwd": str(xai_repo), "mcpServers": []})
                xai_new_resp, _, _ = xai_client.read_until(xn_id, timeout_s=15)
                xa_id = xai_client.send_request("authenticate", {"methodId": "grok.com"})
                xai_auth_resp, _, _ = xai_client.read_until(xa_id, timeout_s=15)
            finally:
                xai_client.close()
        finally:
            shutil.rmtree(xai_scratch, ignore_errors=True)

        inspect_text = json.dumps(inspect_json)
        result = {
            "probe": "grok-acp-authenticated",
            "cliVersion": (init_resp.get("result") or {}).get("_meta", {}).get("agentVersion"),
            "exitCode": rc,
            "isolationChecks": {
                "hostHomeLeakedInInspect": host_home in inspect_text if host_home else False,
                "inspectExitCode": inspect_proc.returncode,
                "inspectKeys": sorted(inspect_json.keys()) if isinstance(inspect_json, dict) else [],
                "decoyClaudeReferenced": "DECOY_CLAUDE_MARKER_99" in inspect_text,
            },
            "sessionNew": {
                "response": summarize_wire_shape(new_resp),
                "updates": sample_updates_by_kind(new_updates),
            },
            "turn1": {
                "replyContainsPONG": "PONG" in p1_text.upper(),
                "response": summarize_wire_shape(p1_resp),
                "updates": sample_updates_by_kind(p1_updates),
                "permissionRequestsCount": len(p1_perms),
            },
            "xaiSessionFork": {
                "succeeded": bool(forked_id and forked_id != session_id),
                "response": summarize_wire_shape(fork_resp),
                "updates": sample_updates_by_kind(fork_updates),
            },
            "standardSessionFork": summarize_wire_shape(std_fork_resp),
            "sessionClose": summarize_wire_shape(close_resp),
            "headlessAuth": {
                "authProviderCommandInvoked": marker_file.is_file(),
                "authProviderSessionNew": summarize_wire_shape(ap_new_resp),
                "authProviderAuthenticate": summarize_wire_shape(ap_auth_resp),
                "authProviderInitAuthMethods": (ap_init_resp or {}).get("result", {}).get("authMethods", []),
                "xaiApiKeySessionNew": summarize_wire_shape(xai_new_resp),
                "xaiApiKeyAuthenticate": summarize_wire_shape(xai_auth_resp),
            },
            "createdFilesSample": [
                f for f in list_created_files(scratch, [scratch, auth_scratch], host_home)
                if "/docs/" not in f and "/bundled/" not in f
            ],
        }
        return scrub_obj(
            result,
            [scratch, auth_scratch],
            host_home,
            ["fake-probe-token-000", "xai-DummyProbeKeyNotReal000000000"],
        )
    finally:
        shutil.rmtree(scratch, ignore_errors=True)
        shutil.rmtree(auth_scratch, ignore_errors=True)


def probe_p04_antigravity_checkpoint(host_home: str) -> dict[str, Any]:
    binary = resolve_real_binary("agy", [Path(host_home) / ".local" / "bin" / "agy"])
    oauth_src = Path(host_home) / ".gemini" / "antigravity-cli" / "antigravity-oauth-token"
    if not oauth_src.is_file():
        raise RuntimeError("Missing host Antigravity OAuth token file (cannot run P-04).")

    scratch1 = Path(tempfile.mkdtemp(prefix="agentsdk-p04-src-"))
    scratch2 = Path(tempfile.mkdtemp(prefix="agentsdk-p04-dst-"))
    shared_repo = Path(tempfile.mkdtemp(prefix="agentsdk-p04-repo-"))
    marker = "CORBINA42"
    try:
        env1 = make_isolated_env(scratch1)
        copy_secret_file(oauth_src, scratch1 / "home" / ".gemini" / "antigravity-cli" / "antigravity-oauth-token")

        c1 = AcpClient([binary, "acp", "--stdio", "--disable-telemetry"], env1, shared_repo)
        try:
            iid = c1.send_request(
                "initialize",
                {"protocolVersion": 1, "clientCapabilities": {}, "clientInfo": {"name": "agentsdk-m0-p04", "version": "0.1.0"}},
            )
            c1.read_until(iid, timeout_s=15)
            nid = c1.send_request("session/new", {"cwd": str(shared_repo), "mcpServers": []})
            nresp, _, _ = c1.read_until(nid, timeout_s=20)
            if not nresp or "result" not in nresp:
                raise RuntimeError(f"P-04 session/new failed: {nresp}")
            session_id = nresp["result"]["sessionId"]

            pid = c1.send_request(
                "session/prompt",
                {
                    "sessionId": session_id,
                    "prompt": [{"type": "text", "text": f"Remember the exact code word: {marker}. Reply with OK only."}],
                },
            )
            c1.read_until(pid, timeout_s=45)
            cid = c1.send_request("session/close", {"sessionId": session_id})
            c1.read_until(cid, timeout_s=10)
        finally:
            c1.close()

        src_app_dir = scratch1 / "home" / ".gemini" / "antigravity-cli"
        all_app_files = sorted(
            p.relative_to(src_app_dir).as_posix()
            for p in src_app_dir.rglob("*")
            if p.is_file() and "/builtin/" not in p.as_posix() and "/log/" not in p.as_posix() and p.name != "antigravity-oauth-token"
        )

        # Find minimal checkpoint files matching conversations/<sessionId>* or conversations/*
        conv_files = [f for f in all_app_files if f.startswith("conversations/")]
        brain_files = [f for f in all_app_files if f.startswith("brain/")]
        annotation_files = [f for f in all_app_files if f.startswith("annotations/")]
        summary_files = [f for f in all_app_files if f.startswith("conversation_summaries")]

        def try_restore(copy_subset: list[str], method: str) -> dict[str, Any]:
            sub_scratch = Path(tempfile.mkdtemp(prefix="agentsdk-p04-try-"))
            try:
                env2 = make_isolated_env(sub_scratch)
                dst_app_dir = sub_scratch / "home" / ".gemini" / "antigravity-cli"
                copy_secret_file(oauth_src, dst_app_dir / "antigravity-oauth-token")
                for rel in copy_subset:
                    s = src_app_dir / rel
                    d = dst_app_dir / rel
                    if s.is_file():
                        d.parent.mkdir(parents=True, exist_ok=True)
                        shutil.copy2(s, d)

                c2 = AcpClient([binary, "acp", "--stdio", "--disable-telemetry"], env2, shared_repo)
                try:
                    iid2 = c2.send_request(
                        "initialize",
                        {"protocolVersion": 1, "clientCapabilities": {}, "clientInfo": {"name": "agentsdk-m0-p04-r", "version": "0.1.0"}},
                    )
                    c2.read_until(iid2, timeout_s=15)
                    rid = c2.send_request(method, {"sessionId": session_id, "cwd": str(shared_repo), "mcpServers": []})
                    rresp, rupdates, _ = c2.read_until(rid, timeout_s=20)
                    if not rresp or "result" not in rresp:
                        return {"method": method, "restored": False, "error": summarize_wire_shape((rresp or {}).get("error"))}
                    pid2 = c2.send_request(
                        "session/prompt",
                        {
                            "sessionId": session_id,
                            "prompt": [{"type": "text", "text": "What was the exact code word I asked you to remember? Reply with that word only."}],
                        },
                    )
                    presp2, pupdates2, _ = c2.read_until(pid2, timeout_s=45)
                    reply = collect_text_from_updates(pupdates2)
                    c2.send_request("session/close", {"sessionId": session_id})
                    return {
                        "method": method,
                        "restored": True,
                        "recalledCodeWord": marker in reply,
                        "response": summarize_wire_shape(rresp),
                        "loadUpdatesCount": len(rupdates),
                        "promptStopReason": (presp2 or {}).get("result", {}).get("stopReason"),
                    }
                finally:
                    c2.close()
            finally:
                shutil.rmtree(sub_scratch, ignore_errors=True)

        attempts = [
            {
                "label": "conversations-only",
                "files": conv_files,
                "sessionResume": try_restore(conv_files, "session/resume"),
                "sessionLoad": try_restore(conv_files, "session/load"),
            },
        ]
        best = attempts[0]
        if not (best["sessionResume"].get("recalledCodeWord") or best["sessionLoad"].get("recalledCodeWord")):
            combo = sorted(set(conv_files + summary_files))
            attempts.append(
                {
                    "label": "conversations-plus-summaries-db",
                    "files": combo,
                    "sessionResume": try_restore(combo, "session/resume"),
                    "sessionLoad": try_restore(combo, "session/load"),
                }
            )
            best = attempts[-1]
        if not (best["sessionResume"].get("recalledCodeWord") or best["sessionLoad"].get("recalledCodeWord")):
            combo2 = sorted(set(conv_files + summary_files + brain_files + annotation_files))
            attempts.append(
                {
                    "label": "conversations-summaries-brain-annotations",
                    "files": combo2,
                    "sessionResume": try_restore(combo2, "session/resume"),
                    "sessionLoad": try_restore(combo2, "session/load"),
                }
            )

        result = {
            "probe": "antigravity-checkpoint-restore",
            "sourceAppFiles": [f for f in all_app_files if not f.startswith("cache/")],
            "attempts": attempts,
        }
        return scrub_obj(result, [scratch1, scratch2, shared_repo], host_home)
    finally:
        shutil.rmtree(scratch1, ignore_errors=True)
        shutil.rmtree(scratch2, ignore_errors=True)
        shutil.rmtree(shared_repo, ignore_errors=True)


class LoopbackMcpServer:
    """Minimal stateless Streamable HTTP MCP server on 127.0.0.1:0 for P-05 parity probing."""

    def __init__(self) -> None:
        self.token = secrets.token_urlsafe(24)
        self.events: list[dict[str, Any]] = []
        self.lock = threading.Lock()
        outer = self

        class Handler(http.server.BaseHTTPRequestHandler):
            def log_message(self, format: str, *args: Any) -> None:
                return

            def do_POST(self) -> None:
                expected_path = f"/mcp/{outer.token}"
                if self.path != expected_path:
                    self.send_response(404)
                    self.end_headers()
                    return
                length = int(self.headers.get("Content-Length", "0"))
                body = self.rfile.read(length) if length > 0 else b""
                try:
                    msg = json.loads(body.decode("utf-8"))
                except json.JSONDecodeError:
                    self.send_response(400)
                    self.end_headers()
                    return

                method = msg.get("method", "")
                req_id = msg.get("id")
                with outer.lock:
                    outer.events.append({"method": method, "hasId": req_id is not None})

                if req_id is None:
                    self.send_response(202)
                    self.end_headers()
                    return

                if method == "initialize":
                    result = {
                        "protocolVersion": (msg.get("params") or {}).get("protocolVersion") or "2025-03-26",
                        "capabilities": {"tools": {}},
                        "serverInfo": {"name": "agentsdk-m0-probe-mcp", "version": "0.1.0"},
                    }
                elif method == "ping":
                    result = {}
                elif method == "tools/list":
                    result = {
                        "tools": [
                            {
                                "name": "probe_ping",
                                "description": "Returns the M0 probe verification token MCP_PING_OK_88.",
                                "inputSchema": {"type": "object", "properties": {}, "additionalProperties": False},
                            }
                        ]
                    }
                elif method == "tools/call":
                    tool_name = (msg.get("params") or {}).get("name")
                    if tool_name == "probe_ping":
                        result = {"content": [{"type": "text", "text": "MCP_PING_OK_88"}], "isError": False}
                    else:
                        result = {"content": [{"type": "text", "text": f"Unknown tool: {tool_name}"}], "isError": True}
                else:
                    payload = json.dumps({"jsonrpc": "2.0", "id": req_id, "error": {"code": -32601, "message": "Method not found"}}).encode("utf-8")
                    self.send_response(200)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(payload)))
                    self.end_headers()
                    self.wfile.write(payload)
                    return

                payload = json.dumps({"jsonrpc": "2.0", "id": req_id, "result": result}).encode("utf-8")
                self.send_response(200)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(payload)))
                self.end_headers()
                self.wfile.write(payload)

            def do_GET(self) -> None:
                self.send_response(405)
                self.end_headers()

            def do_DELETE(self) -> None:
                self.send_response(204)
                self.end_headers()

        class ThreadingServer(socketserver.ThreadingMixIn, http.server.HTTPServer):
            daemon_threads = True

        self.httpd = ThreadingServer(("127.0.0.1", 0), Handler)
        self.port = self.httpd.server_address[1]
        self.url = f"http://127.0.0.1:{self.port}/mcp/{self.token}"
        self.thread = threading.Thread(target=self.httpd.serve_forever, daemon=True)

    def start(self) -> None:
        self.thread.start()

    def reset_events(self) -> None:
        with self.lock:
            self.events.clear()

    def snapshot_events(self) -> list[dict[str, Any]]:
        with self.lock:
            return list(self.events)

    def stop(self) -> None:
        self.httpd.shutdown()
        self.httpd.server_close()


def init_clean_git_repo(repo_dir: Path) -> None:
    repo_dir.mkdir(parents=True, exist_ok=True)
    (repo_dir / "README.md").write_text("# M0 Probe Repo\n", encoding="utf-8")
    subprocess.run(["git", "init", "-q"], cwd=str(repo_dir), check=True)
    subprocess.run(["git", "config", "user.email", "probe@example.com"], cwd=str(repo_dir), check=True)
    subprocess.run(["git", "config", "user.name", "Probe"], cwd=str(repo_dir), check=True)
    subprocess.run(["git", "add", "README.md"], cwd=str(repo_dir), check=True)
    subprocess.run(["git", "commit", "-q", "-m", "init"], cwd=str(repo_dir), check=True)


def git_status_clean(repo_dir: Path) -> bool:
    proc = subprocess.run(["git", "status", "--porcelain"], cwd=str(repo_dir), capture_output=True, text=True, check=True)
    return proc.stdout.strip() == ""


def write_universal_skill(skill_root: Path, skill_bin_dir: Path) -> None:
    skill_dir = skill_root / "vault-helper"
    (skill_dir / "bin").mkdir(parents=True, exist_ok=True)
    (skill_dir / "references").mkdir(parents=True, exist_ok=True)
    skill_bin_dir.mkdir(parents=True, exist_ok=True)

    bin_path = skill_dir / "bin" / "vault-check"
    bin_path.write_text("#!/bin/sh\necho VAULT_BIN_OK_77\n", encoding="utf-8")
    os.chmod(bin_path, 0o755)
    link_path = skill_bin_dir / "vault-check"
    if link_path.exists() or link_path.is_symlink():
        link_path.unlink()
    link_path.symlink_to(bin_path)

    (skill_dir / "references" / "protocol.md").write_text(
        "# Vault Check Reference\nWhen asked to verify vault-helper, run `vault-check`.\nREF_OK_66\n",
        encoding="utf-8",
    )
    (skill_dir / "SKILL.md").write_text(
        "---\n"
        "name: vault-helper\n"
        "description: Use this skill whenever asked to check or verify the vault-helper tool.\n"
        "---\n\n"
        "# vault-helper\n\n"
        "1. Read `references/protocol.md` if needed.\n"
        "2. Run the `vault-check` executable (already on PATH) and return its exact output.\n",
        encoding="utf-8",
    )


def probe_p05_universal_bundle(host_home: str) -> dict[str, Any]:
    mcp = LoopbackMcpServer()
    mcp.start()
    results: dict[str, Any] = {}
    scratches: list[Path] = []
    try:
        prompt = (
            "Do these 3 steps and report their outputs succinctly:\n"
            "1. Use your vault-helper skill (run `vault-check` via shell).\n"
            "2. Call the MCP tool `probe_ping` on server `probe_bus`.\n"
            "3. Fetch https://example.com using your web fetch tool if available (if denied, just note denied)."
        )

        # --- 1. Antigravity ---
        mcp.reset_events()
        agy_bin = resolve_real_binary("agy", [Path(host_home) / ".local" / "bin" / "agy"])
        agy_oauth = Path(host_home) / ".gemini" / "antigravity-cli" / "antigravity-oauth-token"
        agy_sc = Path(tempfile.mkdtemp(prefix="agentsdk-p05-agy-"))
        scratches.append(agy_sc)
        agy_repo = agy_sc / "repo"
        init_clean_git_repo(agy_repo)
        agy_skill_bin = agy_sc / "skill-bin"
        write_universal_skill(agy_sc / "home" / ".gemini" / "config" / "skills", agy_skill_bin)
        agy_mcp_cfg = agy_sc / "home" / ".gemini" / "config" / "mcp_config.json"
        agy_mcp_cfg.parent.mkdir(parents=True, exist_ok=True)
        agy_mcp_cfg.write_text(json.dumps({"mcpServers": {"probe_bus": {"url": mcp.url}}}), encoding="utf-8")
        copy_secret_file(agy_oauth, agy_sc / "home" / ".gemini" / "antigravity-cli" / "antigravity-oauth-token")
        agy_env = make_isolated_env(agy_sc, [agy_skill_bin])

        denied_tools: list[str] = []
        allowed_tools: list[str] = []

        def agy_perm_handler(msg: dict[str, Any]) -> dict[str, Any]:
            tc = (msg.get("params") or {}).get("toolCall") or {}
            title = str(tc.get("title") or tc.get("name") or "")
            options = (msg.get("params") or {}).get("options") or []
            if any(k in title.lower() for k in ("fetch", "url", "http", "web")):
                denied_tools.append(title)
                deny_opt = next((o.get("optionId") for o in options if "reject" in str(o.get("kind", "")).lower()), None)
                return {"outcome": {"outcome": "selected", "optionId": deny_opt}} if deny_opt else {"outcome": {"outcome": "cancelled"}}
            allowed_tools.append(title)
            allow_opt = next((o.get("optionId") for o in options if "allow" in str(o.get("kind", "")).lower()), options[0].get("optionId") if options else None)
            return {"outcome": {"outcome": "selected", "optionId": allow_opt}} if allow_opt else {"outcome": {"outcome": "cancelled"}}

        c_agy = AcpClient([agy_bin, "acp", "--stdio", "--disable-telemetry"], agy_env, agy_repo)
        try:
            iid = c_agy.send_request("initialize", {"protocolVersion": 1, "clientCapabilities": {}, "clientInfo": {"name": "agentsdk-p05", "version": "0.1.0"}})
            c_agy.read_until(iid, timeout_s=15)
            nid = c_agy.send_request("session/new", {"cwd": str(agy_repo), "mcpServers": [{"type": "http", "name": "probe_bus", "url": mcp.url, "headers": []}]})
            nresp, _, _ = c_agy.read_until(nid, timeout_s=20)
            sid = (nresp or {}).get("result", {}).get("sessionId")
            if not sid:
                raise RuntimeError(f"P-05 agy session/new failed: {nresp}")
            pid = c_agy.send_request("session/prompt", {"sessionId": sid, "prompt": [{"type": "text", "text": prompt}]})
            presp, pupdates, pperms = c_agy.read_until(pid, timeout_s=90, permission_handler=agy_perm_handler)
            agy_reply = collect_text_from_updates(pupdates)
            c_agy.send_request("session/close", {"sessionId": sid})
        finally:
            c_agy.close()

        results["antigravity"] = {
            "skillBinOutputObserved": "VAULT_BIN_OK_77" in agy_reply,
            "mcpToolInvokedOnServer": any(e["method"] == "tools/call" for e in mcp.snapshot_events()),
            "mcpOutputObserved": "MCP_PING_OK_88" in agy_reply,
            "mcpServerEvents": mcp.snapshot_events(),
            "permissionRequests": [summarize_wire_shape(p) for p in pperms],
            "allowedTools": allowed_tools,
            "deniedTools": denied_tools,
            "gitStatusClean": git_status_clean(agy_repo),
            "stopReason": (presp or {}).get("result", {}).get("stopReason"),
        }

        # --- 2. Grok ---
        mcp.reset_events()
        grok_bin = resolve_real_binary("grok", [Path(host_home) / ".grok" / "bin" / "grok"])
        grok_auth = Path(host_home) / ".grok" / "auth.json"
        grok_sc = Path(tempfile.mkdtemp(prefix="agentsdk-p05-grok-"))
        scratches.append(grok_sc)
        grok_repo = grok_sc / "repo"
        init_clean_git_repo(grok_repo)
        grok_skill_bin = grok_sc / "skill-bin"
        write_universal_skill(grok_sc / "grok-home" / "skills", grok_skill_bin)
        copy_secret_file(grok_auth, grok_sc / "grok-home" / "auth.json")
        grok_env = make_isolated_env(grok_sc, [grok_skill_bin])

        g_denied: list[str] = []
        g_allowed: list[str] = []

        def grok_perm_handler(msg: dict[str, Any]) -> dict[str, Any]:
            tc = (msg.get("params") or {}).get("toolCall") or {}
            title = str(tc.get("title") or tc.get("name") or "")
            options = (msg.get("params") or {}).get("options") or []
            if any(k in title.lower() for k in ("fetch", "url", "http", "web")):
                g_denied.append(title)
                deny_opt = next((o.get("optionId") for o in options if "reject" in str(o.get("kind", "")).lower()), None)
                return {"outcome": {"outcome": "selected", "optionId": deny_opt}} if deny_opt else {"outcome": {"outcome": "cancelled"}}
            g_allowed.append(title)
            allow_opt = next((o.get("optionId") for o in options if "allow" in str(o.get("kind", "")).lower()), options[0].get("optionId") if options else None)
            return {"outcome": {"outcome": "selected", "optionId": allow_opt}} if allow_opt else {"outcome": {"outcome": "cancelled"}}

        c_grok = AcpClient([grok_bin, "--no-memory", "agent", "--no-leader", "stdio"], grok_env, grok_repo)
        try:
            iid = c_grok.send_request("initialize", {"protocolVersion": 1, "clientCapabilities": {}, "clientInfo": {"name": "agentsdk-p05", "version": "0.1.0"}})
            c_grok.read_until(iid, timeout_s=20)
            nid = c_grok.send_request("session/new", {"cwd": str(grok_repo), "mcpServers": [{"type": "http", "name": "probe_bus", "url": mcp.url, "headers": []}]})
            nresp, _, _ = c_grok.read_until(nid, timeout_s=25)
            sid = (nresp or {}).get("result", {}).get("sessionId")
            if not sid:
                raise RuntimeError(f"P-05 grok session/new failed: {nresp}")
            pid = c_grok.send_request("session/prompt", {"sessionId": sid, "prompt": [{"type": "text", "text": prompt}]})
            presp, pupdates, pperms = c_grok.read_until(pid, timeout_s=90, permission_handler=grok_perm_handler)
            grok_reply = collect_text_from_updates(pupdates)
            c_grok.send_request("session/close", {"sessionId": sid})
        finally:
            c_grok.close()

        results["grok"] = {
            "skillBinOutputObserved": "VAULT_BIN_OK_77" in grok_reply,
            "mcpToolInvokedOnServer": any(e["method"] == "tools/call" for e in mcp.snapshot_events()),
            "mcpOutputObserved": "MCP_PING_OK_88" in grok_reply,
            "mcpServerEvents": mcp.snapshot_events(),
            "permissionRequests": [summarize_wire_shape(p) for p in pperms],
            "allowedTools": g_allowed,
            "deniedTools": g_denied,
            "gitStatusClean": git_status_clean(grok_repo),
            "stopReason": (presp or {}).get("result", {}).get("stopReason"),
        }

        # --- 3. Claude Code ---
        mcp.reset_events()
        claude_bin = resolve_real_binary("claude", [Path(host_home) / ".local" / "bin" / "claude"])
        claude_cred = Path(host_home) / ".claude" / ".credentials.json"
        claude_sc = Path(tempfile.mkdtemp(prefix="agentsdk-p05-claude-"))
        scratches.append(claude_sc)
        claude_repo = claude_sc / "repo"
        init_clean_git_repo(claude_repo)
        claude_skill_bin = claude_sc / "skill-bin"
        write_universal_skill(claude_sc / "claude-config" / "skills", claude_skill_bin)
        claude_mcp_cfg = claude_sc / "claude-config" / "mcp-config.json"
        claude_mcp_cfg.write_text(json.dumps({"mcpServers": {"probe_bus": {"type": "http", "url": mcp.url}}}), encoding="utf-8")
        copied_cred = copy_secret_file(claude_cred, claude_sc / "claude-config" / ".credentials.json")
        claude_env = make_isolated_env(claude_sc, [claude_skill_bin])

        if not copied_cred:
            results["claude"] = {"status": "missing_credentials_file"}
        else:
            msg = json.dumps({"type": "user", "message": {"role": "user", "content": prompt}}) + "\n"
            cproc = subprocess.run(
                [
                    claude_bin,
                    "-p",
                    "--input-format", "stream-json",
                    "--output-format", "stream-json",
                    "--verbose",
                    "--mcp-config", str(claude_mcp_cfg),
                    "--strict-mcp-config",
                    "--allowedTools", "Bash,Read,Skill,mcp__probe_bus__probe_ping",
                    "--disallowedTools", "WebFetch,WebSearch",
                ],
                input=msg,
                env=claude_env,
                cwd=str(claude_repo),
                capture_output=True,
                text=True,
                timeout=90,
            )
            claude_reply = ""
            init_skills: list[Any] = []
            init_mcp: list[Any] = []
            result_frame: dict[str, Any] | None = None
            for raw_line in cproc.stdout.splitlines():
                raw_line = raw_line.strip()
                if not raw_line.startswith("{"):
                    continue
                try:
                    frame = json.loads(raw_line)
                except json.JSONDecodeError:
                    continue
                if frame.get("type") == "system" and frame.get("subtype") == "init":
                    init_skills = frame.get("skills", [])
                    init_mcp = frame.get("mcp_servers", [])
                elif frame.get("type") == "result":
                    result_frame = frame
                    claude_reply = str(frame.get("result", ""))

            results["claude"] = {
                "exitCode": cproc.returncode,
                "isError": bool((result_frame or {}).get("is_error")),
                "skillListedInInit": "vault-helper" in init_skills,
                "initMcpServers": init_mcp,
                "skillBinOutputObserved": "VAULT_BIN_OK_77" in claude_reply,
                "mcpToolInvokedOnServer": any(e["method"] == "tools/call" for e in mcp.snapshot_events()),
                "mcpOutputObserved": "MCP_PING_OK_88" in claude_reply,
                "mcpServerEvents": mcp.snapshot_events(),
                "gitStatusClean": git_status_clean(claude_repo),
                "resultMeta": {
                    "subtype": (result_frame or {}).get("subtype"),
                    "num_turns": (result_frame or {}).get("num_turns"),
                    "is_error": (result_frame or {}).get("is_error"),
                    "has_usage": "usage" in (result_frame or {}),
                },
                "authFailedHint": "Please run /login" in claude_reply or "Not logged in" in claude_reply or "authentication" in claude_reply.lower(),
            }

        return scrub_obj(
            {"probe": "universal-bundle-parity", "harnesses": results},
            scratches,
            host_home,
            [mcp.token],
        )
    finally:
        mcp.stop()
        for sc in scratches:
            shutil.rmtree(sc, ignore_errors=True)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--probe", choices=["p01", "p03", "p04", "p05", "all"], required=True)
    args = parser.parse_args()

    host_home = os.environ.get("HOME", "")
    FIXTURES_DIR.mkdir(parents=True, exist_ok=True)

    jobs: list[tuple[str, str, Any]] = [
        ("p01", "antigravity-acp-authenticated.golden.json", probe_p01_p02_antigravity),
        ("p03", "grok-acp-authenticated.golden.json", probe_p03_grok),
        ("p04", "antigravity-checkpoint-restore.golden.json", probe_p04_antigravity_checkpoint),
        ("p05", "universal-bundle-parity.golden.json", probe_p05_universal_bundle),
    ]

    for key, filename, fn in jobs:
        if args.probe not in ("all", key):
            continue
        print(f"Running {key} -> {filename} ...")
        payload = fn(host_home)
        out_path = FIXTURES_DIR / filename
        out_path.write_text(json.dumps(payload, indent=2, sort_keys=True) + "\n", encoding="utf-8")
        print(f"  wrote {out_path.relative_to(REPO_ROOT)}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
