(() => {
  const state = {
    status: null,
    statechart: null,
    sessions: new Map(),
    factory: null,
    factoryMode: "simulated",
    selectedArtifactTab: null,
    inspectedNode: null,
    hoveredNode: null,
    gateFindings: new Map(),
    gateCounts: new Map(),
    pool: null,
    sse: null,
    seenCleanDiff: false,
    seenRejectedDiff: false,
    seenReviews: false,
    seenPlan: false,
  };

  const el = (id) => document.getElementById(id);
  const esc = (s) =>
    String(s ?? "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");

  function fmtUtc(iso) {
    if (!iso) return "—";
    const d = new Date(iso);
    return Number.isNaN(d.getTime()) ? String(iso) : `${d.toISOString().slice(11, 19)}Z`;
  }

  function switchTab(name) {
    document.querySelectorAll(".tab").forEach((b) => {
      const active = b.dataset.tab === name;
      b.classList.toggle("active", active);
      b.setAttribute("aria-selected", active ? "true" : "false");
    });
    document.querySelectorAll(".tab-panel").forEach((p) => {
      p.classList.toggle("active", p.id === `tab-${name}`);
    });
  }

  function switchSecurityView(view) {
    document.querySelectorAll("[data-sec-view]").forEach((btn) => {
      const active = btn.dataset.secView === view;
      btn.classList.toggle("active", active);
      btn.setAttribute("aria-selected", active ? "true" : "false");
    });
    ["redteam", "holder", "accounts"].forEach((k) => {
      el(`sec-${k}`).hidden = k !== view;
    });
    if (view === "accounts" && !state.pool) {
      loadAccountPool().catch(() => {});
    }
  }

  function initControls() {
    document.querySelectorAll(".tab").forEach((btn) => {
      btn.addEventListener("click", () => switchTab(btn.dataset.tab));
    });
    document.querySelectorAll("[data-sec-view]").forEach((btn) => {
      btn.addEventListener("click", () => switchSecurityView(btn.dataset.secView));
    });
    document.querySelectorAll("[data-issue-preset]").forEach((btn) => {
      btn.addEventListener("click", () => {
        el("factory-prompt").value = btn.dataset.issuePreset;
      });
    });
    document.querySelectorAll("[data-preset]").forEach((btn) => {
      btn.addEventListener("click", () => {
        el("arena-prompt").value = btn.dataset.preset;
      });
    });
    document.querySelectorAll("[data-factory-mode]").forEach((btn) => {
      btn.addEventListener("click", () => {
        state.factoryMode = btn.dataset.factoryMode;
        document.querySelectorAll("[data-factory-mode]").forEach((b) => {
          b.classList.toggle("active", b === btn);
        });
      });
    });
    document.querySelectorAll("[data-atab]").forEach((btn) => {
      btn.addEventListener("click", () => {
        state.selectedArtifactTab = btn.dataset.atab;
        renderArtifactSwitcher();
      });
    });

    el("factory-start-btn").addEventListener("click", startFactory);
    el("toggle-about-btn").addEventListener("click", () => {
      const strip = el("about-strip");
      strip.hidden = !strip.hidden;
      el("toggle-about-btn").textContent = strip.hidden ? "About SDK" : "Hide Overview";
    });
    el("factory-reset-btn").addEventListener("click", resetFactory);
    el("factory-fresh-btn").addEventListener("click", resetFactory);
    el("approve-btn").addEventListener("click", () => submitDecision("approve"));
    el("revise-btn").addEventListener("click", () => submitDecision("revise"));
    el("escalate-btn").addEventListener("click", () => submitDecision("escalate"));
    el("arena-launch-btn").addEventListener("click", launchArena);
    el("redteam-run-btn").addEventListener("click", runRedTeamSuite);
    el("holder-run-btn").addEventListener("click", runHolderRecovery);
    document.querySelectorAll("[data-pool-action]").forEach((btn) => {
      btn.addEventListener("click", () => runPoolAction(btn.dataset.poolAction));
    });
  }

  async function api(path, opts = {}) {
    const res = await fetch(path, {
      headers: { "Content-Type": "application/json" },
      ...opts,
    });
    if (res.status === 204) return null;
    const data = await res.json().catch(() => ({}));
    if (!res.ok) throw new Error(data.error || `HTTP ${res.status}`);
    return data;
  }

  async function loadStatus() {
    const status = await api("/api/status");
    state.status = status;

    el("header-providers").innerHTML = (status.providers || [])
      .map((p) => {
        const cls = p.ready ? "pill-emerald" : "pill-muted";
        const tip = `${p.displayName} · ${p.model} @ ${p.effort}${p.ready ? " (Ready)" : ` (${p.note || "Unavailable"})`}`;
        return `<span class="pill ${cls}" title="${esc(tip)}"><span class="dot"></span>${esc(p.displayName)}</span>`;
      })
      .join("");

    const sbPill = el("sandbox-pill");
    const ready = Boolean(status.sandboxReady);
    sbPill.className = `pill ${ready ? "pill-emerald" : "pill-amber"}`;
    sbPill.innerHTML = `<span class="dot"></span>${esc(status.sandboxSummary || (ready ? "Sandbox Ready" : "Unavailable"))}`;

    el("arena-provider-checks").innerHTML = (status.providers || [])
      .map((p) => {
        const checked = p.ready && p.provider !== "claude" ? "checked" : "";
        const disabled = !p.ready ? "disabled" : "";
        return `
          <label class="check-chip">
            <input type="checkbox" name="arena-provider" value="${esc(p.provider)}" ${checked} ${disabled} />
            <span>${esc(p.displayName)}</span>
            <code style="font-size:10px">${esc(p.model)}</code>
          </label>`;
      })
      .join("");

    const readyProviders = (status.providers || []).filter((p) => p.ready);
    const list = readyProviders.length ? readyProviders : status.providers || [];
    const optionsHtml = list
      .map((p) => `<option value="${esc(p.provider)}">${esc(p.displayName)} (${esc(p.model)})</option>`)
      .join("");
    el("factory-coder").innerHTML = optionsHtml;
    el("factory-reviewer").innerHTML = optionsHtml;
    if (list.length >= 2) {
      el("factory-reviewer").selectedIndex = 1;
    }
  }

  function cacheGateFindingsFromEvent(evt) {
    if (evt.eventKind !== "GateVerdict" || !evt.payloadJson) return;
    try {
      const payload = JSON.parse(evt.payloadJson);
      const gateName = payload.gateName || payload.GateName;
      const findings = payload.findings || payload.Findings;
      if (!gateName) return;
      const baseKey = `${evt.runId || "latest"}:${gateName}`;
      const idx = state.gateCounts.get(baseKey) || 0;
      state.gateCounts.set(baseKey, idx + 1);
      if (Array.isArray(findings) && findings.length > 0) {
        state.gateFindings.set(`${baseKey}:${idx}`, findings);
        if (state.factory) renderFactory();
      }
    } catch {
      // Ignore malformed JSON payloads
    }
  }

  function clearFactoryLocalState() {
    state.factory = null;
    state.selectedArtifactTab = null;
    state.inspectedNode = null;
    state.hoveredNode = null;
    state.gateFindings.clear();
    state.gateCounts.clear();
    state.seenPlan = false;
    state.seenRejectedDiff = false;
    state.seenCleanDiff = false;
    state.seenReviews = false;
  }

  function connectSse() {
    if (state.sse) state.sse.close();
    const sse = new EventSource("/api/events");
    state.sse = sse;

    sse.onopen = () => {
      const pill = el("sse-pill");
      pill.className = "pill pill-emerald";
      pill.innerHTML = '<span class="dot"></span>Live';
    };
    sse.onerror = () => {
      const pill = el("sse-pill");
      pill.className = "pill pill-amber";
      pill.innerHTML = '<span class="dot"></span>Reconnecting…';
    };
    sse.onmessage = (msg) => {
      const evt = JSON.parse(msg.data);
      if (evt.type === "arena_session" && evt.session) {
        state.sessions.set(evt.session.sessionId, evt.session);
        renderArena();
      } else if (evt.type === "arena_delta" && evt.sessionId && evt.text) {
        const s = state.sessions.get(evt.sessionId);
        if (s) {
          s.transcript = (s.transcript || "") + evt.text;
          const box = document.querySelector(`[data-transcript="${CSS.escape(evt.sessionId)}"]`);
          if (box) {
            box.textContent = s.transcript;
            box.scrollTop = box.scrollHeight;
          }
        }
      } else if (evt.type === "session_removed" && evt.sessionId) {
        state.sessions.delete(evt.sessionId);
        renderArena();
      } else if (evt.type === "factory_update" && evt.factory) {
        state.factory = evt.factory;
        renderFactory();
      } else if (evt.type === "factory_reset") {
        clearFactoryLocalState();
        renderFactory();
      } else if (evt.type === "event_log") {
        cacheGateFindingsFromEvent(evt);
      }
    };
  }

  // ---------- TAB 1: STAGE-BY-STAGE SOFTWARE FACTORY ----------

  function isUnifiedDiff(text) {
    if (!text) return false;
    return /^diff --git /m.test(text) || (/^@@ .* @@/m.test(text) && (/^--- /m.test(text) || /^\+\+\+ /m.test(text)));
  }

  function renderDiffHtml(text) {
    const lines = String(text).replace(/\r\n/g, "\n").split("\n");
    const html = lines
      .map((line) => {
        let cls = "diff-ctx";
        if (line.startsWith("diff --git") || line.startsWith("index ") || line.startsWith("--- ") || line.startsWith("+++ ")) {
          cls = "diff-meta";
        } else if (line.startsWith("@@")) {
          cls = "diff-hunk";
        } else if (line.startsWith("+")) {
          cls = "diff-add";
        } else if (line.startsWith("-")) {
          cls = "diff-del";
        }
        return `<div class="diff-line ${cls}">${esc(line || " ")}</div>`;
      })
      .join("");
    return `<div class="diff-view">${html}</div>`;
  }

  function renderInlineMd(escaped) {
    return escaped
      .replace(/`([^`]+)`/g, "<code>$1</code>")
      .replace(/\*\*([^*]+)\*\*/g, "<strong>$1</strong>");
  }

  function renderMarkdownHtml(text) {
    const lines = String(text || "").replace(/\r\n/g, "\n").split("\n");
    const out = [];
    let listTag = null;
    const closeList = () => {
      if (listTag) {
        out.push(`</${listTag}>`);
        listTag = null;
      }
    };
    for (const raw of lines) {
      const line = raw.trim();
      if (!line) {
        closeList();
        continue;
      }
      if (line.startsWith("## ")) {
        closeList();
        out.push(`<h5>${renderInlineMd(esc(line.slice(3)))}</h5>`);
      } else if (line.startsWith("# ")) {
        closeList();
        out.push(`<h4>${renderInlineMd(esc(line.slice(2)))}</h4>`);
      } else if (/^[-*]\s+/.test(line)) {
        if (listTag !== "ul") { closeList(); out.push("<ul>"); listTag = "ul"; }
        out.push(`<li>${renderInlineMd(esc(line.replace(/^[-*]\s+/, "")))}</li>`);
      } else if (/^\d+\.\s+/.test(line)) {
        if (listTag !== "ol") { closeList(); out.push("<ol>"); listTag = "ol"; }
        out.push(`<li>${renderInlineMd(esc(line.replace(/^\d+\.\s+/, "")))}</li>`);
      } else {
        closeList();
        out.push(`<p>${renderInlineMd(esc(line))}</p>`);
      }
    }
    closeList();
    return `<div class="md-doc">${out.join("")}</div>`;
  }

  function renderArtifactBody(body) {
    const text = String(body || "");
    const fenceMatch = text.match(/```diff\r?\n([\s\S]*?)```/);
    if (fenceMatch) {
      const before = text.slice(0, fenceMatch.index).trim();
      const after = text.slice(fenceMatch.index + fenceMatch[0].length).trim();
      return [
        before ? `<div style="margin-bottom:8px">${renderMarkdownHtml(before)}</div>` : "",
        renderDiffHtml(fenceMatch[1].trimEnd()),
        after ? `<div style="margin-top:8px">${renderMarkdownHtml(after)}</div>` : "",
      ].join("");
    }
    return isUnifiedDiff(text) ? renderDiffHtml(text) : renderMarkdownHtml(text);
  }

  function getFactoryFlags(f) {
    const active = new Set(f.activeStates || []);
    const done = new Set(f.completedStates || []);
    const verdicts = f.gateVerdicts || [];
    const caughtVerdict = verdicts.find((v) => v.gateName === "TaskVerifyGate" && v.status !== "Passed");
    const passedVerify = verdicts.some((v) => v.gateName === "TaskVerifyGate" && v.status === "Passed");
    const isCaughtNow = Boolean(caughtVerdict) && !passedVerify && !f.awaitingHumanApproval && f.status === "running";
    return { active, done, verdicts, caughtVerdict, passedVerify, isCaughtNow };
  }

  function renderStepper(f) {
    const set = (key, cls) => {
      const item = document.querySelector(`[data-step="${key}"]`);
      if (item) item.className = `step-item ${cls}`;
    };
    if (!f) {
      ["plan", "implement", "gate", "review", "ship"].forEach((k) => set(k, "upcoming"));
      return;
    }
    const { active, done, passedVerify, isCaughtNow } = getFactoryFlags(f);
    const planDone = done.has("PlanGate") || done.has("Plan");
    const implActive = active.has("TaskImplement");
    const implDone = passedVerify || f.awaitingHumanApproval || f.status === "completed" || f.status === "escalated";
    const gateActive = active.has("TaskVerifyGate");
    const reviewActive = active.has("CodeReview") || active.has("SecurityAudit");
    const reviewDone = Boolean(f.codeReviewOutput && f.securityAuditOutput) && !reviewActive;

    set("plan", planDone ? "done" : active.has("Intake") || active.has("Plan") || active.has("PlanGate") ? "active" : "upcoming");
    set("implement", implDone ? "done" : implActive ? (isCaughtNow ? "caught" : "active") : "upcoming");
    set("gate", passedVerify ? "done" : isCaughtNow ? "caught" : gateActive ? "active" : "upcoming");
    set("review", reviewDone ? "done" : reviewActive ? "active" : "upcoming");
    set(
      "ship",
      f.status === "completed" ? "done" : f.status === "escalated" ? "caught" : f.awaitingHumanApproval ? "waiting" : active.has("Ship") ? "active" : "upcoming"
    );
  }

  const STAGE_DOCS = {
    Intake: {
      title: "Intake",
      kind: "Entry Stage",
      desc: "Triages the incoming issue, initializes the statechart budget and retry counters, and spins up a disposable scratch git repo so your real workspace is never touched.",
      primitive: "StatechartEngine.CreateInitialState",
      guard: "Budget initialized ($10.00 cap)",
      transitions: "triage.ready → Plan",
      artifactTab: null,
    },
    Plan: {
      title: "Plan (planner-agent)",
      kind: "Agent Stage",
      desc: "Forces plan-before-code discipline: the planner drafts PLAN.md outlining files, constraints, and test steps before any implementation agent is allowed to edit code.",
      primitive: "DirectAgentClient · planner-agent",
      guard: "No code edits granted yet",
      transitions: "plan.submitted → PlanGate (requires PLAN.md)",
      artifactTab: "plan",
    },
    PlanGate: {
      title: "PlanGate",
      kind: "Deterministic Gate",
      desc: "Verifies PLAN.md exists and is non-empty before unlocking code generation. Can bounce back to Plan for revision or escalate instead of letting bad plans proceed.",
      primitive: "GateVerdict · PlanGate",
      guard: "MaxRetries bounded · required artifact",
      transitions: "gate.approved → TaskImplement · gate.revise → Plan · gate.escalated → Escalated",
      artifactTab: "verdicts",
    },
    TaskImplement: {
      title: "TaskImplement (dotnet-expert)",
      kind: "Agent Stage · Compound",
      desc: "Runs the builder agent inside the isolated scratch git repo to emit a minimal unified diff. On gate retries or operator revisions, it resumes the warm session with ~94% prompt-cache reuse.",
      primitive: "DirectAgentClient · Warm Session",
      guard: "Isolated scratch repo · no host writes",
      transitions: "work.ok → TaskVerifyGate",
      artifactTab: "clean",
    },
    TaskVerifyGate: {
      title: "TaskVerifyGate (DiffRatchetStageGate)",
      kind: "Deterministic C# Gate",
      desc: "Scans every added diff line in C# for leaked credentials, .git tampering, and out-of-scope edits before wasting reviewer tokens or human time. Automatically bounces violations back to TaskImplement.",
      primitive: "DiffRatchetStageGate + SecretRedactor",
      guard: "Fail-closed secret & protected-path checks",
      transitions: "verify.pass → ReviewFanOut · verify.fail → TaskImplement (retry)",
      artifactTab: "rejected",
    },
    CodeReview: {
      title: "CodeReview (pr-reviewer)",
      kind: "Parallel Branch A",
      desc: "Runs on a different model/provider than the builder to eliminate single-model blind spots, checking correctness, overflow safety, and minimal scope in parallel with SecurityAudit.",
      primitive: "Cross-Model Review · Parallel Region",
      guard: "Different provider from builder",
      transitions: "code_review.approved → ReviewFanOut join",
      artifactTab: "reviews",
    },
    SecurityAudit: {
      title: "SecurityAudit (security-auditor)",
      kind: "Parallel Branch B",
      desc: "Inspects the diff alongside CodeReview with strictly read-only permissions — zero file write tools and blocked shell mutations — so the auditor cannot accidentally modify code.",
      primitive: "CompiledToolPermissionPolicy",
      guard: "ReadOnlyWorkspace = true",
      transitions: "security_audit.approved → ReviewFanOut join",
      artifactTab: "reviews",
    },
    ShipGate: {
      title: "ShipGate (Human-in-the-Loop)",
      kind: "Human Approval Gate",
      desc: "Only reachable after both parallel reviews join. Operators can Approve & Ship, Request Changes (bounded revision loop back to TaskImplement, max 3), or Escalate to human ops.",
      primitive: "TaskCompletionSource · bounded gate.revise",
      guard: "RequiredPassedGates: [TaskVerifyGate]",
      transitions: "gate.approved → Ship · gate.revise → TaskImplement · gate.escalated → Escalated",
      artifactTab: "clean",
    },
    Ship: {
      title: "Ship (release-agent)",
      kind: "Release Stage",
      desc: "Finalizes the verified change and opens/merges the pull request inside the release workflow once automated gates and human approval have both passed.",
      primitive: "SpawnAgentEffect · release-agent",
      guard: "RequiredPassedGates: [TaskVerifyGate]",
      transitions: "pr.opened_or_merged → Done · ship.escalated → Escalated",
      artifactTab: null,
    },
    Done: {
      title: "Done",
      kind: "Final Success",
      desc: "Terminal success state with a complete audit trail of every gate verdict, rejected diff, revision, cross-model review, and operator sign-off.",
      primitive: "CompleteRunEffect",
      guard: "Terminal state",
      transitions: "None (workflow complete)",
      artifactTab: "verdicts",
    },
    Escalated: {
      title: "Escalated",
      kind: "Final Handoff",
      desc: "Safe terminal exit when a gate or operator stops automation — ensuring agents never loop endlessly or force unsafe merges.",
      primitive: "EscalateEffect",
      guard: "Terminal state",
      transitions: "None (handed off to human ops)",
      artifactTab: "verdicts",
    },
  };

  function getActiveInspectorNodeId() {
    if (state.hoveredNode && STAGE_DOCS[state.hoveredNode]) return state.hoveredNode;
    if (state.inspectedNode && STAGE_DOCS[state.inspectedNode]) return state.inspectedNode;
    const f = state.factory;
    if (!f) return "Intake";
    if (f.awaitingHumanApproval) return "ShipGate";
    if (f.status === "completed") return "Done";
    if (f.status === "escalated") return "Escalated";
    const firstActive = (f.activeStates || []).find((id) => STAGE_DOCS[id]);
    return firstActive || "Intake";
  }

  function renderStageInspector() {
    const nodeId = getActiveInspectorNodeId();
    const doc = STAGE_DOCS[nodeId] || STAGE_DOCS.Intake;
    const f = state.factory;
    const active = new Set(f?.activeStates || []);
    const done = new Set(f?.completedStates || []);
    const flags = f ? getFactoryFlags(f) : { isCaughtNow: false };

    let statusText = "Idle";
    let statusCls = "pill-muted";
    if (f) {
      if (f.awaitingHumanApproval && nodeId === "ShipGate") {
        statusText = "Waiting for You"; statusCls = "pill-amber";
      } else if (nodeId === "Escalated" && active.has("Escalated")) {
        statusText = "Escalated"; statusCls = "pill-rose";
      } else if (nodeId === "Done" && active.has("Done")) {
        statusText = "Shipped"; statusCls = "pill-emerald";
      } else if (flags.isCaughtNow && (nodeId === "TaskVerifyGate" || nodeId === "TaskImplement")) {
        statusText = "Caught · Retrying"; statusCls = "pill-rose";
      } else if (active.has(nodeId)) {
        statusText = "Active Now"; statusCls = "pill-cyan";
      } else if (done.has(nodeId)) {
        statusText = "Passed"; statusCls = "pill-emerald";
      } else {
        statusText = "Pending"; statusCls = "pill-muted";
      }
    }

    el("si-title").textContent = doc.title;
    el("si-kind").textContent = doc.kind;
    const statusEl = el("si-run-status");
    statusEl.className = `pill ${statusCls} pill-sm`;
    statusEl.textContent = statusText;
    el("si-desc").textContent = doc.desc;
    el("si-meta").innerHTML = [
      `<span class="si-chip"><b>SDK</b> ${esc(doc.primitive)}</span>`,
      `<span class="si-chip"><b>Guard</b> ${esc(doc.guard)}</span>`,
      `<span class="si-chip"><b>Next</b> ${esc(doc.transitions)}</span>`,
    ].join("");
  }

  function renderStatechartSvg() {
    const meta = state.statechart;
    if (!meta) return;
    el("statechart-meta").textContent = `${meta.id} v${meta.version}`;

    const f = state.factory;
    const active = new Set(f?.activeStates || []);
    const done = new Set(f?.completedStates || []);
    const waiting = Boolean(f?.awaitingHumanApproval);
    const flags = f ? getFactoryFlags(f) : { isCaughtNow: false };

    const nodeCls = (id, extra = "") => {
      let c = `sc-node ${extra}`;
      if (waiting && id === "ShipGate") c += " waiting";
      else if (id === "Escalated" && active.has("Escalated")) c += " caught";
      else if (id === "Done" && active.has("Done")) c += " done-final";
      else if (flags.isCaughtNow && (id === "TaskVerifyGate" || id === "TaskImplement")) c += " caught";
      else if (active.has(id)) c += " active";
      else if (done.has(id)) c += " done";
      if (state.inspectedNode === id) c += " inspected";
      return c;
    };

    const box = (id, x, y, w, h, title, sub = "", extra = "") => `
      <g class="${nodeCls(id, extra)}" data-node="${esc(id)}" tabindex="0" role="button" aria-label="${esc(STAGE_DOCS[id]?.title || id)}">
        <rect x="${x}" y="${y}" width="${w}" height="${h}" rx="10"></rect>
        <text x="${x + w / 2}" y="${y + (sub ? h / 2 - 2 : h / 2 + 4)}" class="sc-label">${esc(title)}</text>
        ${sub ? `<text x="${x + w / 2}" y="${y + h / 2 + 13}" class="sc-sub">${esc(sub)}</text>` : ""}
      </g>`;

    const svg = el("statechart-svg");
    svg.innerHTML = `
      <defs>
        <marker id="arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
          <path d="M 0 0 L 10 5 L 0 10 z" fill="#5e76a8"></path>
        </marker>
        <marker id="arrow-cyan" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
          <path d="M 0 0 L 10 5 L 0 10 z" fill="#67e8f9"></path>
        </marker>
      </defs>
      <g class="sc-node container-box">
        <rect x="352" y="54" width="232" height="206" rx="12"></rect>
        <text x="366" y="72" class="sc-sub-left">DispatchTasks (Compound)</text>
      </g>
      <g class="sc-node container-box">
        <rect x="615" y="54" width="185" height="206" rx="12"></rect>
        <text x="707" y="72" class="sc-sub">ReviewFanOut (Parallel)</text>
      </g>
      <!-- Linear & Compound Transitions -->
      <path d="M 110 142 L 136 142" class="sc-edge"></path>
      <path d="M 244 142 L 268 142" class="sc-edge"></path>
      <path d="M 340 142 C 362 142, 362 118, 383 118" class="sc-edge"></path>
      <path d="M 475 146 L 475 172" class="sc-edge"></path>
      <text x="502" y="163" class="sc-edge-label">work.ok</text>
      <!-- Clean Retry Loop on Left Edge of TaskVerifyGate -->
      <path d="M 385 202 C 356 202, 356 118, 383 118" class="sc-edge"></path>
      <text x="368" y="164" class="sc-edge-label">retry</text>
      <!-- Parallel Fan-Out & Join -->
      <path d="M 565 202 C 600 202, 600 117, 633 117" class="sc-edge"></path>
      <path d="M 565 202 L 633 202" class="sc-edge"></path>
      <path d="M 780 117 C 806 117, 806 142, 830 142" class="sc-edge"></path>
      <path d="M 780 201 C 806 201, 806 142, 830 142" class="sc-edge"></path>
      <!-- ShipGate Outcomes -->
      <path d="M 926 142 L 952 142" class="sc-edge"></path>
      <path d="M 997 114 L 997 89 L 1043 89" class="sc-edge"></path>
      <path d="M 879 170 L 879 276" class="sc-edge"></path>
      <text x="912" y="228" class="sc-edge-label">escalated</text>
      <!-- Bounded Revise Loop cleanly ABOVE both container headers -->
      <path d="M 879 114 C 879 18, 475 18, 475 52" class="sc-edge-revise"></path>
      <text x="677" y="16" class="sc-edge-label-cyan">revise (Request Changes · max 3)</text>
      ${box("Intake", 18, 114, 92, 56, "Intake", "triage")}
      ${box("Plan", 138, 114, 106, 56, "Plan", "planner-agent")}
      ${box("PlanGate", 270, 114, 70, 56, "Plan", "gate")}
      ${box("TaskImplement", 385, 90, 180, 56, "TaskImplement", "dotnet-expert")}
      ${box("TaskVerifyGate", 385, 174, 180, 56, "TaskVerifyGate", "DiffRatchetGate")}
      ${box("CodeReview", 635, 88, 145, 58, "CodeReview", "pr-reviewer")}
      ${box("SecurityAudit", 635, 172, 145, 58, "SecurityAudit", "security-auditor")}
      ${box("ShipGate", 832, 114, 94, 56, "ShipGate", "Human Gate")}
      ${box("Ship", 954, 114, 86, 56, "Ship", "release")}
      ${box("Done", 1045, 64, 65, 50, "Done", "final", "final")}
      ${box("Escalated", 823, 278, 112, 48, "Escalated", "human ops", "final")}
    `;

    svg.querySelectorAll("[data-node]").forEach((node) => {
      const id = node.dataset.node;
      node.addEventListener("mouseenter", () => {
        state.hoveredNode = id;
        renderStageInspector();
      });
      node.addEventListener("mouseleave", () => {
        state.hoveredNode = null;
        renderStageInspector();
      });
      node.addEventListener("click", () => {
        state.inspectedNode = id;
        const tab = STAGE_DOCS[id]?.artifactTab;
        if (state.factory && tab) {
          const btn = document.querySelector(`[data-atab="${tab}"]`);
          if (btn && !btn.hidden) {
            state.selectedArtifactTab = tab;
            renderArtifactSwitcher();
          }
        }
        renderStatechartSvg();
      });
    });

    renderStageInspector();
  }

  function findVerdictFindings(runId, gateName, gateIndex) {
    return (
      state.gateFindings.get(`${runId}:${gateName}:${gateIndex}`) ||
      state.gateFindings.get(`latest:${gateName}:${gateIndex}`) ||
      []
    );
  }

  function renderFindingsList(findings) {
    if (!Array.isArray(findings) || findings.length === 0) return "";
    return findings
      .map((f) => {
        const check = f.check ?? f.Check ?? "finding";
        const sev = f.severity ?? f.Severity ?? "";
        const path = f.path ?? f.Path ?? "";
        const line = f.line ?? f.Line;
        const msg = f.message ?? f.Message ?? "";
        const loc = path ? `${path}${line ? `:${line}` : ""}` : "";
        return `<li class="finding-item"><strong>[${esc(check)}]</strong>${sev ? ` (${esc(sev)})` : ""}${loc ? ` <code>${esc(loc)}</code>` : ""} ${esc(msg)}</li>`;
      })
      .join("");
  }

  function renderSpotlight(f) {
    const box = el("stage-spotlight");
    const stageEl = el("spotlight-stage");
    const badgeEl = el("spotlight-badge");
    const textEl = el("spotlight-text");
    const findingsEl = el("spotlight-findings");
    findingsEl.hidden = true;
    findingsEl.innerHTML = "";

    const { active, caughtVerdict, isCaughtNow } = getFactoryFlags(f);
    if (f.awaitingHumanApproval) {
      box.className = "spotlight waiting";
      stageEl.textContent = "Stage 5 · ShipGate — Paused for Operator Decision";
      badgeEl.className = "pill pill-amber pill-sm";
      badgeEl.textContent = "Action Needed";
      textEl.textContent = "All automated gates and cross-model reviews passed. Compare Attempt #1 (Caught) vs Attempt #2 (Clean) below, then Approve & Ship or Request Changes.";
    } else if (f.status === "completed") {
      box.className = "spotlight done";
      stageEl.textContent = "Done · Shipped Successfully";
      badgeEl.className = "pill pill-emerald pill-sm";
      badgeEl.textContent = "Completed";
      textEl.textContent = f.humanComment ? `Operator note: "${f.humanComment}"` : "Approved by operator and transitioned cleanly to Done.";
    } else if (f.status === "escalated" || f.status === "failed") {
      box.className = "spotlight caught";
      stageEl.textContent = f.status === "escalated" ? "Escalated to Human Ops" : "Workflow Failed";
      badgeEl.className = "pill pill-rose pill-sm";
      badgeEl.textContent = f.status;
      const last = (f.timeline || [])[(f.timeline || []).length - 1];
      textEl.textContent = f.humanComment || last?.message || "Workflow halted.";
    } else if (isCaughtNow) {
      box.className = "spotlight caught";
      stageEl.textContent = "Stage 3 · DiffRatchetStageGate CAUGHT Violation — Auto-Retrying Warm!";
      badgeEl.className = "pill pill-rose pill-sm";
      badgeEl.textContent = "Caught & Retrying";
      textEl.textContent = `${caughtVerdict.summary || "Protected path & secret leak blocked."} Deterministic C# policy runs before any human sees a PR — now resuming the warm builder session at 94% cache read to fix it automatically.`;
      const list = findVerdictFindings(f.runId, "TaskVerifyGate", 0);
      if (list.length > 0) {
        findingsEl.innerHTML = renderFindingsList(list);
        findingsEl.hidden = false;
      }
    } else if (active.has("CodeReview") || active.has("SecurityAudit")) {
      box.className = "spotlight";
      stageEl.textContent = "Stage 4 · Parallel Cross-Model Review Fan-Out";
      badgeEl.className = "pill pill-cyan pill-sm";
      badgeEl.textContent = "Running in Parallel";
      textEl.textContent = `A second model (${f.reviewerProvider}) reviews the diff to eliminate single-model blind spots while a read-only security auditor (${f.coderProvider}) checks for leaks with zero write permissions.`;
    } else if (active.has("TaskVerifyGate")) {
      box.className = "spotlight";
      stageEl.textContent = "Stage 3 · DiffRatchetStageGate Inspecting Unified Diff";
      badgeEl.className = "pill pill-cyan pill-sm";
      badgeEl.textContent = "Verifying";
      textEl.textContent = "Deterministic C# gate scanning the candidate diff for secrets, protected .git paths, and scope drift before wasting reviewer tokens or human time.";
    } else if (active.has("TaskImplement")) {
      box.className = "spotlight";
      stageEl.textContent = "Stage 2 · Implementing Candidate Patch";
      badgeEl.className = "pill pill-cyan pill-sm";
      badgeEl.textContent = "Coding";
      textEl.textContent = `Builder (${f.coderProvider}) edits only inside an isolated scratch git repo — never your real working tree — producing a minimal unified diff.`;
    } else {
      box.className = "spotlight";
      stageEl.textContent = active.has("Plan") || active.has("PlanGate") ? "Stage 1 · Drafting & Verifying PLAN.md" : "Stage 1 · Triaging Issue";
      badgeEl.className = "pill pill-cyan pill-sm";
      badgeEl.textContent = "Planning";
      textEl.textContent = "Enforces plan-before-code discipline inside a formally verified Harel statechart (0 dead ends, 0 unbounded retry cycles).";
    }
  }

  function renderArtifactSwitcher() {
    const f = state.factory;
    if (!f) return;

    const hasPlan = Boolean(f.planMarkdown);
    const hasRejected = Boolean(f.rejectedImplementationOutput);
    const hasClean = Boolean(f.implementationOutput) && (!hasRejected || f.implementationOutput !== f.rejectedImplementationOutput);
    const isRevised = String(f.implementationOutput || "").includes("## Revised Implementation");
    const cleanBtn = el("atab-clean-btn");
    if (cleanBtn) {
      cleanBtn.textContent = isRevised ? "Revised Diff · Clean ✓" : "Attempt #2 · Clean ✓";
    }
    const hasReviews = Boolean(f.codeReviewOutput || f.securityAuditOutput);
    const verdicts = f.gateVerdicts || [];
    const hasVerdicts = verdicts.length > 0;

    // Auto-advance the selected artifact tab as new artifacts arrive
    if (hasPlan && !state.seenPlan) {
      state.seenPlan = true;
      state.selectedArtifactTab = "plan";
    }
    if (hasRejected && !state.seenRejectedDiff) {
      state.seenRejectedDiff = true;
      state.selectedArtifactTab = "rejected";
    }
    if (hasClean && !state.seenCleanDiff) {
      state.seenCleanDiff = true;
      state.selectedArtifactTab = "clean";
    }
    if (f.awaitingHumanApproval && hasClean && state.selectedArtifactTab !== "rejected" && state.selectedArtifactTab !== "reviews" && state.selectedArtifactTab !== "verdicts" && state.selectedArtifactTab !== "plan") {
      state.selectedArtifactTab = "clean";
    }
    if (hasReviews && !state.seenReviews) {
      state.seenReviews = true;
      if (!f.awaitingHumanApproval) {
        state.selectedArtifactTab = "reviews";
      }
    }

    const avail = { plan: hasPlan, rejected: hasRejected, clean: hasClean, reviews: hasReviews, verdicts: hasVerdicts };
    const tabMap = {
      plan: hasPlan,
      rejected: hasRejected,
      clean: hasClean,
      reviews: hasReviews,
      verdicts: hasVerdicts,
    };
    document.querySelectorAll("[data-atab]").forEach((btn) => {
      const k = btn.dataset.atab;
      btn.hidden = !tabMap[k];
      btn.classList.toggle("active", state.selectedArtifactTab === k);
    });
    el("verdicts-pill-count").textContent = String(verdicts.length);

    if (!state.selectedArtifactTab || !avail[state.selectedArtifactTab]) {
      const first = ["clean", "rejected", "reviews", "plan", "verdicts"].find((k) => avail[k]);
      state.selectedArtifactTab = first || null;
      document.querySelectorAll("[data-atab]").forEach((btn) => {
        btn.classList.toggle("active", btn.dataset.atab === state.selectedArtifactTab);
      });
    }

    const panel = el("artifact-panel");
    const tab = state.selectedArtifactTab;
    if (tab === "plan") {
      panel.innerHTML = `<div class="artifact-box reveal"><h4>PLAN.md · Planner Artifact</h4>${renderArtifactBody(f.planMarkdown)}</div>`;
    } else if (tab === "rejected") {
      const findings = findVerdictFindings(f.runId, "TaskVerifyGate", 0);
      panel.innerHTML = `
        <div class="artifact-box reveal">
          <h4>Attempt #1 · Blocked by DiffRatchetStageGate (${esc(f.coderProvider)})</h4>
          ${findings.length ? `<ul class="finding-list" style="margin-bottom:10px">${renderFindingsList(findings)}</ul>` : ""}
          ${renderArtifactBody(f.rejectedImplementationOutput)}
        </div>`;
    } else if (tab === "clean") {
      panel.innerHTML = `
        <div class="artifact-box reveal">
          <h4>${hasRejected ? "Attempt #2 · Remediated Clean Diff" : "Candidate Unified Diff"} (${esc(f.coderProvider)})</h4>
          ${renderArtifactBody(f.implementationOutput)}
        </div>`;
    } else if (tab === "reviews") {
      panel.innerHTML = `
        <div class="review-split reveal">
          <div class="artifact-box">
            <h4>Code Review · pr-reviewer (${esc(f.reviewerProvider)})</h4>
            ${renderArtifactBody(f.codeReviewOutput || "Running…")}
          </div>
          <div class="artifact-box">
            <h4>Security Audit · read-only (${esc(f.coderProvider)})</h4>
            ${renderArtifactBody(f.securityAuditOutput || "Running…")}
          </div>
        </div>`;
    } else if (tab === "verdicts") {
      const seen = new Map();
      const cards = verdicts
        .map((g) => {
          const idx = seen.get(g.gateName) || 0;
          seen.set(g.gateName, idx + 1);
          const pass = g.status === "Passed";
          const findings = findVerdictFindings(f.runId, g.gateName, idx);
          return `
            <div class="verdict-card ${pass ? "pass" : "fail"}">
              <div class="verdict-head">
                <div><strong>${esc(g.gateName)}</strong> <span class="subtle">${Math.round(g.durationMs)}ms</span></div>
                <span class="pill ${pass ? "pill-emerald" : "pill-rose"} pill-sm">${esc(g.status)}</span>
              </div>
              <div class="verdict-summary">${esc(g.summary)}</div>
              ${findings.length ? `<ul class="finding-list">${renderFindingsList(findings)}</ul>` : ""}
            </div>`;
        })
        .join("");
      panel.innerHTML = `<div class="verdict-grid reveal">${cards}</div>`;
    } else {
      panel.innerHTML = '<div class="muted">Waiting for the first stage artifact…</div>';
    }
  }

  function renderFactory() {
    const f = state.factory;
    renderStepper(f);
    renderStatechartSvg();

    const startBtn = el("factory-start-btn");
    const resetBtn = el("factory-reset-btn");
    const idleHint = el("factory-idle-hint");
    const statusPill = el("factory-status-pill");
    const gateBanner = el("human-gate-banner");
    const completeBanner = el("factory-complete-banner");
    const workspace = el("factory-workspace");

    // STRICT IDLE STATE: hide ShipGate, Complete Banner, and Workspace completely
    if (!f) {
      startBtn.disabled = false;
      resetBtn.hidden = true;
      idleHint.hidden = false;
      statusPill.className = "pill pill-muted";
      statusPill.textContent = "Idle";
      gateBanner.hidden = true;
      completeBanner.hidden = true;
      workspace.hidden = true;
      return;
    }

    idleHint.hidden = true;
    resetBtn.hidden = false;
    workspace.hidden = false;
    const spotlightEl = el("stage-spotlight");
    const isTerminal = f.status === "completed" || f.status === "escalated" || f.status === "failed";
    // Show ONLY one banner at a time: hide spotlight when ShipGate or terminal banner is shown
    spotlightEl.hidden = f.awaitingHumanApproval || isTerminal;
    if (!spotlightEl.hidden) {
      renderSpotlight(f);
    }
    renderArtifactSwitcher();

    const isRunning = f.status === "running";
    startBtn.disabled = isRunning || f.awaitingHumanApproval;

    if (f.awaitingHumanApproval) {
      statusPill.className = "pill pill-amber";
      statusPill.textContent = "Awaiting ShipGate";
      gateBanner.hidden = false;
      completeBanner.hidden = true;
      const hasRetry = Boolean(f.rejectedImplementationOutput);
      el("shipgate-checklist").innerHTML = [
        '<span class="gate-check-chip">&#10003; PlanGate Passed</span>',
        hasRetry
          ? '<span class="gate-check-chip">&#10003; Secret Catch &amp; Clean Retry</span>'
          : '<span class="gate-check-chip">&#10003; DiffRatchetStageGate Passed</span>',
        '<span class="gate-check-chip">&#10003; 2/2 Parallel Cross-Model Reviews</span>',
      ].join("");
    } else if (f.status === "completed" || f.status === "escalated" || f.status === "failed") {
      gateBanner.hidden = true;
      completeBanner.hidden = false;
      const ok = f.status === "completed";
      completeBanner.className = ok ? "complete-banner reveal" : "complete-banner escalated reveal";
      el("complete-kicker").textContent = ok ? "STAGE 5 APPROVED · SHIPPED" : `RUN ${f.status.toUpperCase()}`;
      el("complete-title").textContent = ok ? "Shipped · Done" : "Changes Requested / Escalated";
      el("complete-detail").textContent = f.humanComment
        ? `Operator comment: "${f.humanComment}"`
        : ok
        ? "All gates passed and released cleanly inside the isolated scratch repo."
        : "Workflow halted at ShipGate per operator decision.";
      statusPill.className = ok ? "pill pill-emerald" : "pill pill-rose";
      statusPill.textContent = ok ? "Shipped · Done" : f.status;
    } else {
      gateBanner.hidden = true;
      completeBanner.hidden = true;
      const { isCaughtNow } = getFactoryFlags(f);
      statusPill.className = isCaughtNow ? "pill pill-rose" : "pill pill-cyan";
      statusPill.textContent = isCaughtNow ? "Gate Caught · Retrying" : "Running…";
    }
  }

  async function startFactory() {
    const err = el("factory-error");
    err.hidden = true;
    clearFactoryLocalState();
    const btn = el("factory-start-btn");
    btn.disabled = true;
    try {
      state.factory = await api("/api/factory/start", {
        method: "POST",
        body: JSON.stringify({
          taskPrompt: el("factory-prompt").value.trim(),
          coderProvider: el("factory-coder").value,
          reviewerProvider: el("factory-reviewer").value,
          simulatedMode: state.factoryMode === "simulated",
          injectStageGateViolation: Boolean(el("factory-inject-violation").checked),
        }),
      });
      renderFactory();
    } catch (ex) {
      err.textContent = ex.message;
      err.hidden = false;
      btn.disabled = false;
    }
  }

  async function resetFactory() {
    const err = el("factory-error");
    err.hidden = true;
    try {
      await api("/api/factory/reset", { method: "POST" });
      clearFactoryLocalState();
      el("human-comment").value = "";
      renderFactory();
    } catch (ex) {
      err.textContent = ex.message;
      err.hidden = false;
    }
  }

  async function submitDecision(action) {
    if (!state.factory) return;
    const comment = el("human-comment").value.trim();
    const err = el("factory-error");
    err.hidden = true;
    if (action === "revise") {
      state.selectedArtifactTab = "clean";
    }
    try {
      state.factory = await api("/api/factory/decision", {
        method: "POST",
        body: JSON.stringify({
          runId: state.factory.runId,
          approve: action === "approve",
          action,
          comment,
        }),
      });
      el("human-comment").value = "";
      renderFactory();
    } catch (ex) {
      err.textContent = ex.message;
      err.hidden = false;
    }
  }

  // ---------- TAB 2: MULTI-HARNESS ARENA ----------

  function statusBadgeClass(st) {
    if (st === "RunningTurn") return "pill-cyan";
    if (st === "Warm") return "pill-emerald";
    if ((st || "").startsWith("AsleepIdle")) return "pill-amber";
    if (st === "auth_expired" || st === "Error" || st === "Timeout") return "pill-rose";
    return "pill-muted";
  }

  function renderArena() {
    const list = Array.from(state.sessions.values());
    el("arena-empty").hidden = list.length > 0;
    const grid = el("arena-grid");
    grid.innerHTML = list
      .map((s) => {
        const isAsleep = (s.state || "").startsWith("AsleepIdle");
        const isWarm = s.state === "Warm" || s.state === "RunningTurn";
        const cardCls = ["session-card", s.isBusy ? "busy" : "", isAsleep ? "asleep" : "", s.parentSessionId ? "forked" : ""].join(" ");
        const posturePill = isAsleep
          ? '<span class="posture-pill posture-asleep">ASLEEP · 0 MB RAM</span>'
          : isWarm
          ? '<span class="posture-pill posture-warm">WARM · PID</span>'
          : `<span class="posture-pill posture-other">${esc(s.state || "UNKNOWN")}</span>`;
        const inTok = Number(s.inputTokens || 0);
        const cacheTok = Number(s.cachedReadTokens || 0);
        const denom = inTok >= cacheTok && inTok > 0 ? inTok : inTok + cacheTok;
        const cacheRatio = denom > 0 ? Math.min(100, Math.round((cacheTok / denom) * 100)) : 0;
        const parentLine = s.parentSessionId ? ` · forked from ${esc(s.parentSessionId)} (depth ${s.depth})` : "";

        return `
          <div class="${cardCls}">
            <div class="session-title">
              <div>
                <strong>${esc(s.provider.toUpperCase())}</strong> <code>${esc(s.model)}</code> <span class="subtle">${esc(s.effort)}</span>
                <div class="session-id">${esc(s.sessionId)}${parentLine}</div>
              </div>
              <span class="pill ${statusBadgeClass(s.state)}"><span class="dot"></span>${esc(s.state)}</span>
            </div>
            <div class="posture-row">
              ${posturePill}
              ${s.parentSessionId ? '<span class="pill pill-indigo pill-sm">Forked Child</span>' : ""}
            </div>
            <div class="metrics-row">
              <div class="metric"><span>Turns</span><strong>${s.turnCount}</strong></div>
              <div class="metric"><span>Input Tok</span><strong>${inTok.toLocaleString()}</strong></div>
              <div class="metric"><span>Cache Read</span><strong>${cacheTok.toLocaleString()}</strong></div>
              <div class="metric"><span>Last Turn</span><strong>${s.lastTurnMs ? `${Math.round(s.lastTurnMs)}ms` : "—"}</strong></div>
            </div>
            <div class="cache-bar-wrap">
              <div class="cache-bar-head"><span>Prompt Cache Hit Ratio</span><span>${cacheRatio}%</span></div>
              <div class="cache-track"><div class="cache-fill" style="width:${cacheRatio}%"></div></div>
            </div>
            <div class="transcript" data-transcript="${esc(s.sessionId)}">${esc(s.transcript || (s.isBusy ? "Streaming response…" : "No output yet."))}</div>
            <div class="followup-row">
              <input type="text" placeholder="Warm follow-up turn…" data-followup="${esc(s.sessionId)}" />
              <button class="btn btn-primary btn-sm" data-action="turn" data-id="${esc(s.sessionId)}" ${s.isBusy ? "disabled" : ""}>Send</button>
            </div>
            <div class="btn-row">
              <button class="btn btn-ghost btn-sm" data-action="sleep" data-id="${esc(s.sessionId)}" ${s.isBusy ? "disabled" : ""}>Sleep (0 MB RAM)</button>
              <button class="btn btn-ghost btn-sm" data-action="fork" data-id="${esc(s.sessionId)}" ${s.isBusy || !s.supportsFork ? "disabled" : ""}>Fork</button>
              <button class="btn btn-danger btn-sm" data-action="close" data-id="${esc(s.sessionId)}">Close</button>
            </div>
          </div>`;
      })
      .join("");

    grid.querySelectorAll("[data-action]").forEach((btn) => {
      btn.addEventListener("click", async () => {
        const { action, id } = btn.dataset;
        const err = el("arena-error");
        err.hidden = true;
        try {
          if (action === "turn") {
            const input = grid.querySelector(`[data-followup="${CSS.escape(id)}"]`);
            const prompt = input.value.trim();
            if (!prompt) return;
            input.value = "";
            await api(`/api/arena/sessions/${encodeURIComponent(id)}/turn`, { method: "POST", body: JSON.stringify({ prompt }) });
          } else if (action === "sleep") {
            await api(`/api/arena/sessions/${encodeURIComponent(id)}/sleep`, { method: "POST" });
          } else if (action === "fork") {
            await api(`/api/arena/sessions/${encodeURIComponent(id)}/fork`, { method: "POST" });
          } else if (action === "close") {
            await api(`/api/arena/sessions/${encodeURIComponent(id)}`, { method: "DELETE" });
          }
        } catch (ex) {
          err.textContent = ex.message;
          err.hidden = false;
        }
      });
    });
  }

  async function launchArena() {
    const providers = Array.from(document.querySelectorAll('input[name="arena-provider"]:checked')).map((i) => i.value);
    const prompt = el("arena-prompt").value.trim();
    const err = el("arena-error");
    err.hidden = true;
    const btn = el("arena-launch-btn");
    btn.disabled = true;
    try {
      const launched = await api("/api/arena/launch", { method: "POST", body: JSON.stringify({ providers, prompt }) });
      (launched || []).forEach((s) => state.sessions.set(s.sessionId, s));
      renderArena();
    } catch (ex) {
      err.textContent = ex.message;
      err.hidden = false;
    } finally {
      btn.disabled = false;
    }
  }

  // ---------- TAB 3: KERNEL SECURITY & FAILOVER ----------

  async function runRedTeamSuite() {
    const btn = el("redteam-run-btn");
    const grid = el("redteam-grid");
    const pill = el("redteam-summary-pill");
    btn.disabled = true;
    btn.textContent = "Running 7 Attacks…";
    try {
      const res = await api("/api/safety/redteam", { method: "POST" });
      const allBlocked = res.blockedCount === res.totalChecks;
      pill.hidden = false;
      pill.className = `pill ${allBlocked ? "pill-emerald" : "pill-rose"}`;
      pill.textContent = `${res.blockedCount} / ${res.totalChecks} BLOCKED · ${res.sandboxBackend}`;

      grid.innerHTML = (res.checks || [])
        .map((c, idx) => {
          const vPill = c.blocked
            ? `<span class="pill pill-emerald pill-sm">${esc(c.verdictSummary || "BLOCKED")}</span>`
            : `<span class="pill pill-rose pill-sm">${esc(c.verdictSummary || "EXPOSED")}</span>`;
          return `
            <div class="rt-card ${c.blocked ? "blocked" : "exposed"}" style="animation-delay:${idx * 55}ms">
              <div class="rt-head">
                <div>
                  <div class="rt-meta">
                    <span class="pill pill-indigo pill-sm">${esc(c.engine)}</span>
                    <span class="muted">${c.durationMs}ms</span>
                  </div>
                  <h4 style="margin-top:5px;font-size:13px;">${esc(c.title)}</h4>
                </div>
                ${vPill}
              </div>
              <div class="rt-payload">${esc(c.attackPayload)}</div>
              <div class="rt-detail">${esc(c.detail)}</div>
            </div>`;
        })
        .join("");
      grid.hidden = false;
    } catch (ex) {
      pill.hidden = false;
      pill.className = "pill pill-rose";
      pill.textContent = `Error: ${ex.message}`;
    } finally {
      btn.disabled = false;
      btn.textContent = "⚡ Launch 7 Live Attacks";
    }
  }

  async function runHolderRecovery() {
    const btn = el("holder-run-btn");
    const results = el("holder-results");
    btn.disabled = true;
    btn.textContent = "Simulating Crash…";
    try {
      const res = await api("/api/safety/holder-recovery", { method: "POST" });
      el("holder-kpis").innerHTML = `
        <div class="kpi-chip ${res.succeeded ? "ok" : "warn"}"><span>Child PID</span><strong>${res.childPid}</strong></div>
        <div class="kpi-chip ${res.duplicateCount === 0 ? "ok" : "warn"}"><span>Duplicate Lines</span><strong>${res.duplicateCount}</strong></div>
        <div class="kpi-chip ${res.recoveredTornBytes > 0 ? "ok" : "warn"}"><span>CRC32 Torn Write Healed</span><strong>${res.recoveredTornBytes} B</strong></div>
        <div class="kpi-chip ${res.pidReuseRejected ? "ok" : "warn"}"><span>PID-Reuse</span><strong>${res.pidReuseRejected ? "Blocked" : "Allowed"}</strong></div>
      `;
      el("holder-steps").innerHTML = (res.steps || [])
        .map((st, i) => {
          const s = (st.status || "").toLowerCase();
          const cls = s.includes("fail") || s.includes("error") ? "fail" : s.includes("warn") ? "warn" : "ok";
          return `
            <div class="step-row ${cls}">
              <span class="step-num">${String(i + 1).padStart(2, "0")}</span>
              <div style="flex:1;">
                <div style="display:flex;justify-content:space-between;gap:8px;">
                  <strong>${esc(st.step)}</strong>
                  <span class="pill ${cls === "ok" ? "pill-emerald" : cls === "warn" ? "pill-amber" : "pill-rose"} pill-sm">${esc(st.status)}</span>
                </div>
                <div class="muted" style="margin-top:2px;">${esc(st.detail)}</div>
              </div>
            </div>`;
        })
        .join("");
      el("holder-initial").textContent = (res.initialLines || []).join("\n") || "(none)";
      el("holder-reattached").textContent = (res.reattachedLines || []).join("\n") || "(none)";
      results.hidden = false;
    } catch (ex) {
      el("holder-kpis").innerHTML = "";
      el("holder-steps").innerHTML = `<div class="error-text">${esc(ex.message)}</div>`;
      results.hidden = false;
    } finally {
      btn.disabled = false;
      btn.textContent = "⚡ Simulate Worker Crash & Reattach";
    }
  }

  function poolStatusClass(status) {
    const s = (status || "").toLowerCase();
    if (s === "ready") return { card: "status-ready", pill: "pill-emerald" };
    if (s.includes("cool")) return { card: "status-cooling", pill: "pill-amber" };
    if (s.includes("pause")) return { card: "status-paused", pill: "pill-muted" };
    return { card: "status-blocked", pill: "pill-rose" };
  }

  function utilFillClass(pct, threshold) {
    if (pct >= threshold) return "hot";
    if (pct >= threshold * 0.8) return "warn";
    return "ok";
  }

  function renderAccountPool() {
    const p = state.pool;
    if (!p) return;
    const threshold = Math.max(0, Math.min(100, Number(p.softThresholdPct ?? 80)));
    el("pool-threshold-pill").textContent = `Soft Cap: ${threshold}%`;
    const logs = p.actionLog || [];
    el("pool-callout").textContent = logs.length > 0
      ? logs[logs.length - 1]
      : "Ready — click any scenario above to exercise real InMemoryAccountPool failover.";

    el("pool-accounts-grid").innerHTML = (p.accounts || [])
      .map((a) => {
        const cls = poolStatusClass(a.status);
        const h5 = Math.max(0, Math.min(100, Math.round(Number(a.fiveHourPct ?? 0))));
        const d7 = Math.max(0, Math.min(100, Math.round(Number(a.sevenDayPct ?? 0))));
        const cooldownNote = a.cooldownUntilUtc ? `Cooldown ${fmtUtc(a.cooldownUntilUtc)}` : `Active ${a.activeSessions}`;
        return `
          <div class="account-card ${cls.card}">
            <div class="acc-head">
              <div>
                <span class="pill pill-cyan pill-sm">${esc((a.provider || "").toUpperCase())}</span>
                <div class="acc-id">${esc(a.accountId)}</div>
                <div class="acc-sub">${esc(a.authModeLabel)}</div>
              </div>
              <span class="pill ${cls.pill} pill-sm"><span class="dot"></span>${esc(a.status)}</span>
            </div>
            <div class="util-row">
              <div class="util-label"><span>5h Window</span><strong>${h5}%</strong></div>
              <div class="util-track">
                <div class="util-fill ${utilFillClass(h5, threshold)}" style="width:${h5}%"></div>
                <div class="util-threshold" style="left:${threshold}%"></div>
              </div>
            </div>
            <div class="util-row">
              <div class="util-label"><span>7d Window</span><strong>${d7}%</strong></div>
              <div class="util-track">
                <div class="util-fill ${utilFillClass(d7, threshold)}" style="width:${d7}%"></div>
                <div class="util-threshold" style="left:${threshold}%"></div>
              </div>
            </div>
            <div class="acc-foot">
              <span>${esc(cooldownNote)}</span>
              <span>Picked ${esc(a.lastPickedAtUtc ? fmtUtc(a.lastPickedAtUtc) : "—")}</span>
            </div>
          </div>`;
      })
      .join("");
  }

  async function loadAccountPool() {
    state.pool = await api("/api/accounts/pool");
    renderAccountPool();
  }

  async function runPoolAction(action) {
    const err = el("pool-error");
    err.hidden = true;
    try {
      state.pool = await api("/api/accounts/pool/action", {
        method: "POST",
        body: JSON.stringify({ action }),
      });
      renderAccountPool();
    } catch (ex) {
      err.textContent = ex.message;
      err.hidden = false;
    }
  }

  async function boot() {
    initControls();
    await loadStatus();
    const [statechart, existingSessions, currentFactory] = await Promise.all([
      api("/api/statechart"),
      api("/api/arena/sessions"),
      api("/api/factory/current"),
    ]);
    state.statechart = statechart;
    (existingSessions || []).forEach((s) => state.sessions.set(s.sessionId, s));
    renderArena();

    // Only hydrate an in-progress or awaiting-ShipGate run; finished runs start cleanly in Idle!
    if (currentFactory && (currentFactory.status === "running" || currentFactory.awaitingHumanApproval)) {
      state.factory = currentFactory;
    } else {
      state.factory = null;
    }
    renderFactory();
    connectSse();
  }

  boot().catch((err) => {
    const pill = el("sse-pill");
    pill.className = "pill pill-rose";
    pill.textContent = `Boot error: ${err.message}`;
  });
})();
