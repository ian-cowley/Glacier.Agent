using System;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using Glacier.Agent.Serialization;

namespace Glacier.Agent.Reporting;

/// <summary>
/// Emits a single-file, zero-CDN, Native AOT-safe interactive HTML5 workbench combining
/// an OTLP span waterfall, interactive SVG CodeGraph blast-radius explorer, BenchSlip A/B charts,
/// ChecklistFirst acceptance cards, SearchSmuggling audit table, and Clavier routing telemetry.
/// </summary>
public static class HtmlTraceWorkbenchRenderer
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>
    /// Renders <paramref name="report"/> into a complete self-contained HTML5 document string.
    /// </summary>
    public static string RenderHtml(HtmlWorkbenchReport report)
    {
        ArgumentNullException.ThrowIfNull(report);

        string titleText = string.IsNullOrWhiteSpace(report.Title)
            ? "Glacier Live Trace & CodeGraph Workbench"
            : report.Title;
        string encodedTitle = WebUtility.HtmlEncode(titleText);

        string rawJson = JsonSerializer.Serialize(report, AdkJsonContext.Default.HtmlWorkbenchReport);
        string safeJson = EscapeJsonForScriptTag(rawJson);

        return string.Concat(HtmlHeadPrefix, encodedTitle, HtmlHeadSuffix, safeJson, HtmlBodySuffix);
    }

    /// <summary>
    /// Renders <paramref name="report"/> and writes it to <paramref name="outputPath"/> as UTF-8 without BOM.
    /// </summary>
    public static void WriteHtmlFile(string outputPath, HtmlWorkbenchReport report)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputPath);
        ArgumentNullException.ThrowIfNull(report);

        string? directory = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string html = RenderHtml(report);
        File.WriteAllText(outputPath, html, Utf8NoBom);
    }

    private static string EscapeJsonForScriptTag(string json)
    {
        var sb = new StringBuilder(json.Length + 64);
        foreach (char c in json)
        {
            switch (c)
            {
                case '<':
                    sb.Append("\\u003c");
                    break;
                case '>':
                    sb.Append("\\u003e");
                    break;
                case '&':
                    sb.Append("\\u0026");
                    break;
                case '\u2028':
                    sb.Append("\\u2028");
                    break;
                case '\u2029':
                    sb.Append("\\u2029");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    private const string HtmlHeadPrefix = """
<!DOCTYPE html>
<html lang="en" data-theme="dark">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>
""";

    private const string HtmlHeadSuffix = """
</title>
<style>
:root {
  --bg: #0b1120;
  --bg-elev: #111a2e;
  --bg-panel: #15213a;
  --bg-hover: #1b2b4a;
  --border: #243554;
  --text: #e6eefc;
  --text-muted: #93a4c3;
  --accent: #38bdf8;
  --accent-strong: #0ea5e9;
  --ok: #22c55e;
  --warn: #f59e0b;
  --err: #ef4444;
  --lead: #8b5cf6;
  --worker: #06b6d4;
  --checklist: #10b981;
  --tool: #3b82f6;
  --verification: #eab308;
  --escalation: #f97316;
  --clavier: #ec4899;
  --general: #64748b;
  --shadow: 0 12px 32px rgba(0, 0, 0, 0.35);
}
[data-theme="light"] {
  --bg: #f4f7fb;
  --bg-elev: #ffffff;
  --bg-panel: #eef3f9;
  --bg-hover: #e2eaf5;
  --border: #cbd5e1;
  --text: #0f172a;
  --text-muted: #475569;
  --accent: #0284c7;
  --accent-strong: #0369a1;
  --shadow: 0 8px 24px rgba(15, 23, 42, 0.08);
}
* { box-sizing: border-box; }
html, body {
  margin: 0;
  padding: 0;
  background: var(--bg);
  color: var(--text);
  font-family: ui-sans-serif, system-ui, -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
  line-height: 1.45;
}
code, pre, .mono {
  font-family: ui-monospace, SFMono-Regular, Menlo, Monaco, Consolas, "Liberation Mono", monospace;
}
.shell {
  max-width: 1480px;
  margin: 0 auto;
  padding: 20px 22px 48px;
}
.topbar {
  display: flex;
  flex-wrap: wrap;
  justify-content: space-between;
  gap: 16px;
  align-items: flex-start;
  padding: 20px 24px;
  background: var(--bg-elev);
  border: 1px solid var(--border);
  border-radius: 16px;
  box-shadow: var(--shadow);
}
.topbar h1 {
  margin: 0 0 6px;
  font-size: 1.45rem;
  letter-spacing: -0.02em;
}
.subtitle {
  margin: 0;
  color: var(--text-muted);
  font-size: 0.92rem;
}
.meta-row {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin-top: 10px;
}
.pill {
  display: inline-flex;
  align-items: center;
  gap: 6px;
  padding: 3px 10px;
  border-radius: 999px;
  border: 1px solid var(--border);
  background: var(--bg-panel);
  font-size: 0.78rem;
  color: var(--text-muted);
}
.pill strong { color: var(--text); }
.pill.ok { border-color: rgba(34, 197, 94, 0.45); color: var(--ok); }
.pill.warn { border-color: rgba(245, 158, 11, 0.45); color: var(--warn); }
.pill.err { border-color: rgba(239, 68, 68, 0.45); color: var(--err); }
.actions {
  display: flex;
  gap: 8px;
  align-items: center;
}
button, select, input[type="search"] {
  font: inherit;
  color: var(--text);
  background: var(--bg-panel);
  border: 1px solid var(--border);
  border-radius: 9px;
  padding: 7px 12px;
  font-size: 0.84rem;
}
button {
  cursor: pointer;
  transition: background 0.14s ease, border-color 0.14s ease;
}
button:hover {
  background: var(--bg-hover);
  border-color: var(--accent);
}
button.active {
  background: var(--accent-strong);
  border-color: var(--accent);
  color: #ffffff;
}
.kpi-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(175px, 1fr));
  gap: 12px;
  margin-top: 16px;
}
.kpi {
  background: var(--bg-elev);
  border: 1px solid var(--border);
  border-radius: 13px;
  padding: 13px 15px;
}
.kpi .label {
  font-size: 0.75rem;
  text-transform: uppercase;
  letter-spacing: 0.06em;
  color: var(--text-muted);
}
.kpi .value {
  font-size: 1.32rem;
  font-weight: 700;
  margin-top: 4px;
}
.kpi .hint {
  font-size: 0.76rem;
  color: var(--text-muted);
  margin-top: 2px;
}
.tabs {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin: 18px 0 14px;
}
.tab-btn {
  padding: 9px 16px;
  font-weight: 600;
  border-radius: 10px;
}
.panel {
  background: var(--bg-elev);
  border: 1px solid var(--border);
  border-radius: 16px;
  box-shadow: var(--shadow);
  padding: 18px;
}
.hidden { display: none !important; }
.toolbar {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  align-items: center;
  margin-bottom: 14px;
}
.toolbar input[type="search"] {
  min-width: 220px;
  flex: 1 1 220px;
  max-width: 340px;
}
.filter-pill {
  padding: 4px 10px;
  font-size: 0.77rem;
  border-radius: 999px;
  display: inline-flex;
  align-items: center;
  gap: 6px;
}
.dot {
  width: 8px;
  height: 8px;
  border-radius: 50%;
  display: inline-block;
}
.split {
  display: grid;
  grid-template-columns: minmax(0, 1fr) 360px;
  gap: 16px;
  align-items: start;
}
@media (max-width: 1060px) {
  .split { grid-template-columns: 1fr; }
}
.inspector {
  background: var(--bg-panel);
  border: 1px solid var(--border);
  border-radius: 12px;
  padding: 14px;
  max-height: 620px;
  overflow: auto;
}
.inspector h3 {
  margin: 0 0 8px;
  font-size: 0.98rem;
}
.inspector .empty {
  color: var(--text-muted);
  font-size: 0.85rem;
}
.kv-table {
  width: 100%;
  border-collapse: collapse;
  font-size: 0.8rem;
  margin-top: 10px;
}
.kv-table th, .kv-table td {
  padding: 6px 8px;
  border-bottom: 1px solid var(--border);
  text-align: left;
  vertical-align: top;
  word-break: break-word;
}
.kv-table th {
  color: var(--text-muted);
  font-weight: 600;
  width: 40%;
}
.waterfall-wrap {
  border: 1px solid var(--border);
  border-radius: 12px;
  overflow: auto;
  background: var(--bg);
}
.wf-header, .wf-row {
  display: grid;
  grid-template-columns: minmax(220px, 34%) minmax(340px, 66%);
  align-items: center;
  border-bottom: 1px solid var(--border);
}
.wf-header {
  background: var(--bg-panel);
  font-size: 0.75rem;
  color: var(--text-muted);
  position: sticky;
  top: 0;
  z-index: 2;
}
.wf-cell-label {
  padding: 8px 12px;
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
  font-size: 0.82rem;
}
.wf-row {
  cursor: pointer;
}
.wf-row:hover { background: var(--bg-hover); }
.wf-row.selected { background: rgba(56, 189, 248, 0.16); }
.wf-ruler {
  position: relative;
  height: 28px;
  padding: 0 12px;
}
.wf-tick {
  position: absolute;
  top: 6px;
  font-size: 0.7rem;
  color: var(--text-muted);
  transform: translateX(-50%);
}
.wf-track {
  position: relative;
  height: 30px;
  margin: 0 12px;
}
.wf-bar {
  position: absolute;
  top: 7px;
  height: 16px;
  border-radius: 5px;
  min-width: 4px;
  opacity: 0.92;
  display: flex;
  align-items: center;
  padding: 0 5px;
  font-size: 0.68rem;
  color: #fff;
  overflow: hidden;
  white-space: nowrap;
}
.wf-bar.status-error { box-shadow: 0 0 0 2px var(--err); }
.wf-bar.status-escalated { box-shadow: 0 0 0 2px var(--warn); }
.graph-stage {
  border: 1px solid var(--border);
  border-radius: 12px;
  background: var(--bg);
  height: 580px;
  position: relative;
  overflow: hidden;
}
.graph-stage svg {
  width: 100%;
  height: 100%;
  display: block;
  cursor: grab;
}
.graph-stage svg:active { cursor: grabbing; }
.graph-legend {
  display: flex;
  flex-wrap: wrap;
  gap: 10px;
  margin-top: 10px;
  font-size: 0.78rem;
  color: var(--text-muted);
}
.node-list {
  list-style: none;
  padding: 0;
  margin: 8px 0 0;
}
.node-list li {
  padding: 6px 8px;
  margin-bottom: 5px;
  background: var(--bg-elev);
  border: 1px solid var(--border);
  border-radius: 8px;
  font-size: 0.79rem;
  cursor: pointer;
}
.node-list li:hover { border-color: var(--accent); }
.section-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(360px, 1fr));
  gap: 16px;
}
.card {
  background: var(--bg-panel);
  border: 1px solid var(--border);
  border-radius: 13px;
  padding: 15px 16px;
}
.card h2 {
  margin: 0 0 10px;
  font-size: 1.02rem;
}
.card-wide {
  grid-column: 1 / -1;
}
.checklist-grid {
  display: grid;
  grid-template-columns: repeat(auto-fit, minmax(230px, 1fr));
  gap: 10px;
}
.check-card {
  background: var(--bg-elev);
  border: 1px solid var(--border);
  border-radius: 10px;
  padding: 10px 12px;
  font-size: 0.84rem;
}
.check-card.fail { border-color: rgba(239, 68, 68, 0.55); }
.check-card.pass { border-color: rgba(34, 197, 94, 0.45); }
.data-table {
  width: 100%;
  border-collapse: collapse;
  font-size: 0.82rem;
}
.data-table th, .data-table td {
  padding: 8px 10px;
  border-bottom: 1px solid var(--border);
  text-align: left;
  vertical-align: top;
}
.data-table th {
  color: var(--text-muted);
  font-size: 0.75rem;
  text-transform: uppercase;
  letter-spacing: 0.04em;
}
.table-scroll { overflow-x: auto; }
.meter {
  width: 90px;
  height: 8px;
  border-radius: 999px;
  background: var(--bg);
  border: 1px solid var(--border);
  overflow: hidden;
  display: inline-block;
  vertical-align: middle;
  margin-right: 6px;
}
.meter-fill { height: 100%; border-radius: 999px; }
.badge {
  display: inline-block;
  padding: 2px 8px;
  border-radius: 999px;
  font-size: 0.73rem;
  font-weight: 600;
}
.badge.ok { background: rgba(34, 197, 94, 0.16); color: var(--ok); }
.badge.warn { background: rgba(245, 158, 11, 0.16); color: var(--warn); }
.badge.err { background: rgba(239, 68, 68, 0.16); color: var(--err); }
.badge.info { background: rgba(56, 189, 248, 0.16); color: var(--accent); }
.notes-list { margin: 8px 0 0; padding-left: 18px; color: var(--text-muted); font-size: 0.85rem; }
.esc-item {
  border-left: 3px solid var(--warn);
  padding: 6px 10px;
  margin-top: 8px;
  background: var(--bg-elev);
  border-radius: 0 8px 8px 0;
  font-size: 0.8rem;
}
</style>
</head>
<body>
<div class="shell">
  <header class="topbar">
    <div>
      <h1 id="wb-title">Glacier Live Trace &amp; CodeGraph Workbench</h1>
      <p class="subtitle" id="wb-subtitle"></p>
      <div class="meta-row" id="wb-meta"></div>
    </div>
    <div class="actions">
      <button id="btn-theme" type="button">Light Theme</button>
      <button id="btn-download" type="button">Download JSON</button>
    </div>
  </header>

  <section class="kpi-grid" id="wb-kpis"></section>

  <nav class="tabs" role="tablist">
    <button class="tab-btn active" type="button" data-tab="waterfall">OTLP Span Waterfall</button>
    <button class="tab-btn" type="button" data-tab="codegraph">CodeGraph &amp; Blast Radius</button>
    <button class="tab-btn" type="button" data-tab="verification">Verification, BenchSlip &amp; Clavier</button>
  </nav>

  <main>
    <section id="tab-waterfall" class="panel">
      <div class="toolbar">
        <input id="wf-search" type="search" placeholder="Filter spans by name, model, or attribute...">
        <div id="wf-filters"></div>
      </div>
      <div class="split">
        <div class="waterfall-wrap" id="wf-container"></div>
        <aside class="inspector" id="wf-inspector">
          <h3>Span Inspector</h3>
          <p class="empty">Click any span bar in the waterfall to inspect timing, linkage, and attributes.</p>
        </aside>
      </div>
    </section>

    <section id="tab-codegraph" class="panel hidden">
      <div class="toolbar">
        <input id="cg-search" type="search" placeholder="Search symbol or file...">
        <select id="cg-kind-filter"><option value="all">All Kinds</option></select>
        <select id="cg-lang-filter"><option value="all">All Languages</option></select>
        <button id="cg-zoom-in" type="button">+</button>
        <button id="cg-zoom-out" type="button">-</button>
        <button id="cg-zoom-reset" type="button">Reset View</button>
        <button id="cg-clear-sel" type="button">Clear Selection</button>
      </div>
      <div class="split">
        <div>
          <div class="graph-stage" id="cg-stage"></div>
          <div class="graph-legend">
            <span><span class="dot" style="background:#38bdf8"></span> Selected</span>
            <span><span class="dot" style="background:#f59e0b"></span> Upstream Callers (Depth 1-3)</span>
            <span><span class="dot" style="background:#2dd4bf"></span> Downstream Impact (Depth 1-3)</span>
            <span><span class="dot" style="background:#64748b"></span> File / Neutral</span>
          </div>
        </div>
        <aside class="inspector" id="cg-inspector">
          <h3>Blast-Radius Inspector</h3>
          <p class="empty">Click a node to highlight upstream callers and downstream impacted symbols up to depth 3.</p>
        </aside>
      </div>
    </section>

    <section id="tab-verification" class="panel hidden">
      <div class="section-grid" id="ver-grid"></div>
    </section>
  </main>
</div>
<script id="glacier-workbench-data" type="application/json">
""";

    private const string HtmlBodySuffix = """
</script>
<script>
(function () {
  "use strict";
  const SVG_NS = ["ht", "tp://www.w3.org/2000/svg"].join("");
  const CAT_COLORS = {
    lead: "#8b5cf6",
    worker: "#06b6d4",
    checklist: "#10b981",
    tool: "#3b82f6",
    verification: "#eab308",
    escalation: "#f97316",
    clavier: "#ec4899",
    general: "#64748b"
  };

  function el(tag, props, children) {
    const node = document.createElement(tag);
    if (props) {
      for (const k of Object.keys(props)) {
        if (k === "className") node.className = props[k];
        else if (k === "text") node.textContent = props[k];
        else if (k === "style") node.setAttribute("style", props[k]);
        else if (k.startsWith("on") && typeof props[k] === "function") node.addEventListener(k.slice(2), props[k]);
        else node.setAttribute(k, props[k]);
      }
    }
    if (children) {
      for (const c of children) {
        if (c !== null && c !== undefined) {
          node.appendChild(typeof c === "string" ? document.createTextNode(c) : c);
        }
      }
    }
    return node;
  }

  function svgEl(tag, attrs, children) {
    const node = document.createElementNS(SVG_NS, tag);
    if (attrs) {
      for (const k of Object.keys(attrs)) node.setAttribute(k, String(attrs[k]));
    }
    if (children) {
      for (const c of children) {
        if (c !== null && c !== undefined) node.appendChild(c);
      }
    }
    return node;
  }

  function clear(node) {
    while (node.firstChild) node.removeChild(node.firstChild);
  }

  function fmtMs(v) {
    const n = Number(v) || 0;
    if (n >= 1000) return (n / 1000).toFixed(2) + " s";
    if (n >= 10) return n.toFixed(1) + " ms";
    return n.toFixed(2) + " ms";
  }

  function parseReport() {
    const raw = document.getElementById("glacier-workbench-data").textContent || "{}";
    try { return JSON.parse(raw); } catch (_) { return {}; }
  }

  const report = parseReport();
  const spans = Array.isArray(report.spans) ? report.spans : [];
  const codeNodes = Array.isArray(report.codeNodes) ? report.codeNodes : [];
  const codeEdges = Array.isArray(report.codeEdges) ? report.codeEdges : [];
  const searchAudits = Array.isArray(report.searchAudits) ? report.searchAudits : [];
  const routingDecisions = Array.isArray(report.routingDecisions) ? report.routingDecisions : [];
  const notes = Array.isArray(report.notes) ? report.notes : [];

  document.getElementById("wb-title").textContent = report.title || "Glacier Live Trace & CodeGraph Workbench";
  document.getElementById("wb-subtitle").textContent = report.subtitle || "";

  const metaEl = document.getElementById("wb-meta");
  if (report.repository) metaEl.appendChild(el("span", { className: "pill" }, ["Repo: ", el("strong", { text: report.repository })]));
  if (report.branchOrRef) metaEl.appendChild(el("span", { className: "pill" }, ["Ref: ", el("strong", { text: report.branchOrRef })]));
  if (report.generatedUtc) metaEl.appendChild(el("span", { className: "pill" }, ["Generated: ", el("strong", { text: report.generatedUtc })]));
  metaEl.appendChild(el("span", { className: "pill ok", text: "Offline / Zero-CDN" }));

  // Theme toggle & JSON export
  const themeBtn = document.getElementById("btn-theme");
  themeBtn.addEventListener("click", function () {
    const root = document.documentElement;
    const next = root.getAttribute("data-theme") === "dark" ? "light" : "dark";
    root.setAttribute("data-theme", next);
    themeBtn.textContent = next === "dark" ? "Light Theme" : "Dark Theme";
  });

  document.getElementById("btn-download").addEventListener("click", function () {
    const blob = new Blob([JSON.stringify(report, null, 2)], { type: "application/json" });
    const url = URL.createObjectURL(blob);
    const a = el("a", { href: url, download: "glacier_workbench_report.json" });
    document.body.appendChild(a);
    a.click();
    a.remove();
    setTimeout(function () { URL.revokeObjectURL(url); }, 1000);
  });

  // KPI strip
  const totalTraceMs = spans.reduce(function (m, s) {
    return Math.max(m, (Number(s.startOffsetMs) || 0) + (Number(s.durationMs) || 0));
  }, 0);
  const flaggedSearches = searchAudits.filter(function (a) { return a.isSmuggled; }).length;
  const fastPathCount = routingDecisions.filter(function (d) { return !d.escalated; }).length;
  const bs = report.benchSlipReport;
  const cl = report.checklistReport;
  const clTotal = cl && Array.isArray(cl.checklistItems) ? cl.checklistItems.length : 0;
  const clFailed = cl && Array.isArray(cl.failedCriteria) ? cl.failedCriteria.length : 0;
  const clPassed = Math.max(0, clTotal - clFailed);

  const kpis = [
    { label: "Total Trace", value: fmtMs(totalTraceMs), hint: spans.length + " span(s)" },
    { label: "CodeGraph", value: codeNodes.length + " nodes", hint: codeEdges.length + " directed edge(s)" },
    {
      label: "BenchSlip Verdict",
      value: bs ? String(bs.verdict || "N/A") : "N/A",
      hint: bs ? ("Delta " + ((Number(bs.passRateDelta) || 0) * 100).toFixed(1) + " pp | " + (Number(bs.tokenOverheadRatio) || 1).toFixed(2) + "x tok") : "No A/B run attached"
    },
    {
      label: "ChecklistFirst",
      value: clTotal > 0 ? (clPassed + "/" + clTotal) : "N/A",
      hint: cl ? ("Remediation rounds: " + (cl.remediationRounds || 0)) : "No checklist attached"
    },
    {
      label: "Search Audits",
      value: flaggedSearches + "/" + searchAudits.length,
      hint: flaggedSearches > 0 ? "flagged for leakage" : "all clean"
    },
    {
      label: "Clavier Fast-Path",
      value: routingDecisions.length > 0 ? Math.round((fastPathCount / routingDecisions.length) * 100) + "%" : "N/A",
      hint: routingDecisions.length > 0 ? (fastPathCount + "/" + routingDecisions.length + " direct") : "No routing steps"
    }
  ];
  const kpiRoot = document.getElementById("wb-kpis");
  for (const k of kpis) {
    kpiRoot.appendChild(el("div", { className: "kpi" }, [
      el("div", { className: "label", text: k.label }),
      el("div", { className: "value", text: k.value }),
      el("div", { className: "hint", text: k.hint })
    ]));
  }

  // Tabs
  const tabBtns = document.querySelectorAll(".tab-btn");
  tabBtns.forEach(function (btn) {
    btn.addEventListener("click", function () {
      const target = btn.getAttribute("data-tab");
      tabBtns.forEach(function (b) { b.classList.toggle("active", b === btn); });
      ["waterfall", "codegraph", "verification"].forEach(function (t) {
        document.getElementById("tab-" + t).classList.toggle("hidden", t !== target);
      });
      if (target === "codegraph" && !graphState.initialized) {
        initCodeGraph();
      }
    });
  });

  // --- Tab 1: Waterfall ---
  const wfState = { category: "all", query: "", selectedId: null };
  const spanMap = new Map();
  for (const s of spans) spanMap.set(s.spanId, s);

  function getSpanDepth(span) {
    let depth = 0;
    let cur = span;
    const seen = new Set();
    while (cur && cur.parentSpanId && spanMap.has(cur.parentSpanId) && !seen.has(cur.parentSpanId) && depth < 12) {
      seen.add(cur.parentSpanId);
      cur = spanMap.get(cur.parentSpanId);
      depth++;
    }
    return depth;
  }

  function renderWaterfallFilters() {
    const root = document.getElementById("wf-filters");
    clear(root);
    const cats = ["all", ...new Set(spans.map(function (s) { return (s.category || "general").toLowerCase(); }))];
    for (const cat of cats) {
      const btn = el("button", {
        type: "button",
        className: "filter-pill" + (wfState.category === cat ? " active" : ""),
        onclick: function () {
          wfState.category = cat;
          renderWaterfallFilters();
          renderWaterfall();
        }
      }, [
        cat !== "all" ? el("span", { className: "dot", style: "background:" + (CAT_COLORS[cat] || CAT_COLORS.general) }) : null,
        cat
      ]);
      root.appendChild(btn);
    }
  }

  function renderSpanInspector(span) {
    const insp = document.getElementById("wf-inspector");
    clear(insp);
    insp.appendChild(el("h3", { text: "Span Inspector" }));
    if (!span) {
      insp.appendChild(el("p", { className: "empty", text: "Click any span bar in the waterfall to inspect timing, linkage, and attributes." }));
    } else {
      const cat = (span.category || "general").toLowerCase();
      insp.appendChild(el("div", { className: "meta-row" }, [
        el("span", { className: "badge info", text: cat }),
        el("span", { className: "badge " + (span.status === "error" ? "err" : span.status === "escalated" ? "warn" : "ok"), text: span.status || "ok" })
      ]));
      const tbl = el("table", { className: "kv-table" });
      const pairs = [
        ["Name", span.name],
        ["Span ID", span.spanId],
        ["Parent ID", span.parentSpanId || "(root)"],
        ["Model", span.model || "-"],
        ["Start Offset", fmtMs(span.startOffsetMs)],
        ["Duration", fmtMs(span.durationMs)]
      ];
      for (const p of pairs) {
        tbl.appendChild(el("tr", null, [el("th", { text: p[0] }), el("td", { className: "mono", text: String(p[1]) })]));
      }
      insp.appendChild(tbl);
      const attrs = span.attributes || {};
      const keys = Object.keys(attrs);
      if (keys.length > 0) {
        insp.appendChild(el("h3", { style: "margin-top:14px", text: "Attributes" }));
        const at = el("table", { className: "kv-table" });
        for (const k of keys) {
          at.appendChild(el("tr", null, [el("th", { className: "mono", text: k }), el("td", { className: "mono", text: String(attrs[k]) })]));
        }
        insp.appendChild(at);
      }
    }

    const lw = report.leadWorkerReport;
    if (lw && Array.isArray(lw.escalations) && lw.escalations.length > 0) {
      insp.appendChild(el("h3", { style: "margin-top:16px", text: "Lead/Worker Escalations (" + lw.escalationCount + ")" }));
      for (const esc of lw.escalations) {
        insp.appendChild(el("div", { className: "esc-item" }, [
          el("strong", { text: "Turn " + esc.turn + ": " }),
          el("span", { className: "mono", text: (esc.fromModel || "") + " -> " + (esc.toModel || "") }),
          el("div", { text: esc.reason || "" })
        ]));
      }
    }
  }

  function renderWaterfall() {
    const container = document.getElementById("wf-container");
    clear(container);
    const q = wfState.query.trim().toLowerCase();
    const filtered = spans.filter(function (s) {
      const cat = (s.category || "general").toLowerCase();
      if (wfState.category !== "all" && cat !== wfState.category) return false;
      if (!q) return true;
      const hay = [s.name, s.model, cat, s.spanId, JSON.stringify(s.attributes || {})].join(" ").toLowerCase();
      return hay.includes(q);
    });

    if (filtered.length === 0) {
      container.appendChild(el("div", { style: "padding:22px;color:var(--text-muted);", text: "No spans match the current filter." }));
      return;
    }

    const maxEnd = Math.max(totalTraceMs, 1);
    const ruler = el("div", { className: "wf-ruler" });
    for (let i = 0; i <= 4; i++) {
      const pct = i * 25;
      ruler.appendChild(el("span", { className: "wf-tick", style: "left:" + pct + "%", text: fmtMs((maxEnd * i) / 4) }));
    }
    container.appendChild(el("div", { className: "wf-header" }, [
      el("div", { className: "wf-cell-label", text: "Span (" + filtered.length + ")" }),
      ruler
    ]));

    for (const s of filtered) {
      const depth = getSpanDepth(s);
      const cat = (s.category || "general").toLowerCase();
      const color = CAT_COLORS[cat] || CAT_COLORS.general;
      const leftPct = Math.min(98, ((Number(s.startOffsetMs) || 0) / maxEnd) * 100);
      const widthPct = Math.max(0.8, Math.min(100 - leftPct, ((Number(s.durationMs) || 0) / maxEnd) * 100));
      const row = el("div", {
        className: "wf-row" + (wfState.selectedId === s.spanId ? " selected" : ""),
        onclick: function () {
          wfState.selectedId = s.spanId;
          renderSpanInspector(s);
          renderWaterfall();
        }
      }, [
        el("div", { className: "wf-cell-label", style: "padding-left:" + (12 + depth * 14) + "px", title: s.name }, [
          el("span", { className: "dot", style: "background:" + color + ";margin-right:7px" }),
          el("span", { text: s.name || "(unnamed)" })
        ]),
        el("div", { className: "wf-track" }, [
          el("div", {
            className: "wf-bar status-" + (s.status || "ok"),
            style: "left:" + leftPct.toFixed(2) + "%;width:" + widthPct.toFixed(2) + "%;background:" + color,
            title: (s.name || "") + " (" + fmtMs(s.durationMs) + ")"
          }, [widthPct > 12 ? fmtMs(s.durationMs) : ""])
        ])
      ]);
      container.appendChild(row);
    }
  }

  document.getElementById("wf-search").addEventListener("input", function (e) {
    wfState.query = e.target.value || "";
    renderWaterfall();
  });
  renderWaterfallFilters();
  renderWaterfall();
  renderSpanInspector(spans.length > 0 ? spans[0] : null);

  // --- Tab 2: CodeGraph & Blast Radius ---
  const graphState = {
    initialized: false,
    zoom: 1,
    panX: 0,
    panY: 0,
    selectedId: null,
    kind: "all",
    lang: "all",
    query: "",
    positions: new Map(),
    svg: null,
    viewport: null
  };

  const nodeMap = new Map();
  for (const n of codeNodes) nodeMap.set(n.id, n);

  function computeLayout() {
    const groups = new Map();
    for (const n of codeNodes) {
      const key = n.kind === "file" ? 0 : (n.kind === "module" ? 0 : (n.kind === "interface" ? 1 : (n.kind === "class" || n.kind === "struct" ? 2 : 3)));
      if (!groups.has(key)) groups.set(key, []);
      groups.get(key).push(n);
    }
    const cols = [0, 1, 2, 3].filter(function (c) { return groups.has(c); });
    const colGap = 250;
    const rowGap = 64;
    cols.forEach(function (c, ci) {
      const list = groups.get(c).slice().sort(function (a, b) {
        return (a.filePath || "").localeCompare(b.filePath || "") || (a.name || "").localeCompare(b.name || "");
      });
      const x = 130 + ci * colGap;
      list.forEach(function (n, ri) {
        const y = 70 + ri * rowGap;
        graphState.positions.set(n.id, { x: x, y: y });
      });
    });
    // Light deterministic relaxation along edges
    for (let iter = 0; iter < 12; iter++) {
      for (const e of codeEdges) {
        const a = graphState.positions.get(e.sourceId);
        const b = graphState.positions.get(e.targetId);
        if (!a || !b) continue;
        const dy = (b.y - a.y) * 0.04;
        a.y += dy;
        b.y -= dy;
      }
    }
  }

  function computeBlastRadius(startId) {
    const upstream = new Map();
    const downstream = new Map();
    if (!startId || !nodeMap.has(startId)) return { upstream: upstream, downstream: downstream };

    function bfs(adjFn, out) {
      const queue = [{ id: startId, depth: 0 }];
      const visited = new Set([startId]);
      while (queue.length > 0) {
        const cur = queue.shift();
        if (cur.depth >= 3) continue;
        const nexts = adjFn(cur.id);
        for (const nxt of nexts) {
          if (!visited.has(nxt.nodeId) && nodeMap.has(nxt.nodeId)) {
            visited.add(nxt.nodeId);
            out.set(nxt.nodeId, { depth: cur.depth + 1, relation: nxt.relation });
            queue.push({ id: nxt.nodeId, depth: cur.depth + 1 });
          }
        }
      }
    }

    bfs(function (id) {
      return codeEdges.filter(function (e) { return e.targetId === id; }).map(function (e) { return { nodeId: e.sourceId, relation: e.relation }; });
    }, upstream);
    bfs(function (id) {
      return codeEdges.filter(function (e) { return e.sourceId === id; }).map(function (e) { return { nodeId: e.targetId, relation: e.relation }; });
    }, downstream);
    return { upstream: upstream, downstream: downstream };
  }

  function applyViewport() {
    if (!graphState.viewport) return;
    graphState.viewport.setAttribute("transform", "translate(" + graphState.panX + "," + graphState.panY + ") scale(" + graphState.zoom + ")");
  }

  function renderCodeGraphInspector(node, blast) {
    const insp = document.getElementById("cg-inspector");
    clear(insp);
    insp.appendChild(el("h3", { text: "Blast-Radius Inspector" }));
    if (!node) {
      insp.appendChild(el("p", { className: "empty", text: "Click a node to highlight upstream callers and downstream impacted symbols up to depth 3." }));
      return;
    }
    insp.appendChild(el("div", { className: "meta-row" }, [
      el("span", { className: "badge info", text: node.kind || "symbol" }),
      el("span", { className: "pill", text: node.language || "" })
    ]));
    const tbl = el("table", { className: "kv-table" });
    [
      ["Name", node.name],
      ["Location", (node.filePath || "") + (node.line ? ":" + node.line : "")],
      ["Summary", node.summary || "-"]
    ].forEach(function (p) {
      tbl.appendChild(el("tr", null, [el("th", { text: p[0] }), el("td", { className: "mono", text: String(p[1]) })]));
    });
    insp.appendChild(tbl);

    function appendList(title, map) {
      insp.appendChild(el("h3", { style: "margin-top:14px", text: title + " (" + map.size + ")" }));
      if (map.size === 0) {
        insp.appendChild(el("p", { className: "empty", text: "None within depth 3." }));
        return;
      }
      const ul = el("ul", { className: "node-list" });
      for (const pair of map.entries()) {
        const target = nodeMap.get(pair[0]);
        if (!target) continue;
        ul.appendChild(el("li", {
          onclick: function () {
            graphState.selectedId = target.id;
            drawCodeGraph();
          }
        }, [
          el("strong", { text: target.name }),
          el("span", { className: "badge info", style: "margin-left:6px", text: "d=" + pair[1].depth + " " + pair[1].relation }),
          el("div", { className: "mono", style: "color:var(--text-muted);font-size:0.74rem", text: (target.filePath || "") + (target.line ? ":" + target.line : "") })
        ]));
      }
      insp.appendChild(ul);
    }

    appendList("Upstream Callers", blast.upstream);
    appendList("Downstream Impact", blast.downstream);
  }

  function drawCodeGraph() {
    const stage = document.getElementById("cg-stage");
    clear(stage);
    if (codeNodes.length === 0) {
      stage.appendChild(el("div", { style: "padding:24px;color:var(--text-muted)", text: "No CodeGraph nodes attached to this report." }));
      return;
    }

    const q = graphState.query.trim().toLowerCase();
    const visibleIds = new Set();
    for (const n of codeNodes) {
      if (graphState.kind !== "all" && n.kind !== graphState.kind) continue;
      if (graphState.lang !== "all" && n.language !== graphState.lang) continue;
      if (q && !(n.name + " " + n.filePath + " " + (n.summary || "")).toLowerCase().includes(q)) continue;
      visibleIds.add(n.id);
    }

    const blast = computeBlastRadius(graphState.selectedId);
    const svg = svgEl("svg", { viewBox: "0 0 1120 600" });
    const defs = svgEl("defs", null, [
      svgEl("marker", { id: "arrow", viewBox: "0 0 10 10", refX: "9", refY: "5", markerWidth: "6", markerHeight: "6", orient: "auto-start-reverse" }, [
        svgEl("path", { d: "M 0 0 L 10 5 L 0 10 z", fill: "#64748b" })
      ])
    ]);
    svg.appendChild(defs);
    const viewport = svgEl("g");
    svg.appendChild(viewport);
    graphState.svg = svg;
    graphState.viewport = viewport;

    // Edges
    for (const e of codeEdges) {
      if (!visibleIds.has(e.sourceId) || !visibleIds.has(e.targetId)) continue;
      const a = graphState.positions.get(e.sourceId);
      const b = graphState.positions.get(e.targetId);
      if (!a || !b) continue;
      let stroke = "#475569";
      let opacity = graphState.selectedId ? "0.18" : "0.52";
      let width = "1.4";
      if (graphState.selectedId) {
        if (e.targetId === graphState.selectedId || (blast.upstream.has(e.sourceId) && (blast.upstream.has(e.targetId) || e.targetId === graphState.selectedId))) {
          stroke = "#f59e0b";
          opacity = "0.95";
          width = "2.2";
        } else if (e.sourceId === graphState.selectedId || (blast.downstream.has(e.targetId) && (blast.downstream.has(e.sourceId) || e.sourceId === graphState.selectedId))) {
          stroke = "#2dd4bf";
          opacity = "0.95";
          width = "2.2";
        }
      }
      viewport.appendChild(svgEl("line", {
        x1: a.x, y1: a.y, x2: b.x, y2: b.y,
        stroke: stroke, "stroke-width": width, "stroke-opacity": opacity,
        "marker-end": "url(#arrow)"
      }));
    }

    // Nodes
    for (const n of codeNodes) {
      if (!visibleIds.has(n.id)) continue;
      const pos = graphState.positions.get(n.id) || { x: 100, y: 100 };
      let fill = "#334155";
      let stroke = "#64748b";
      let opacity = "1";
      if (graphState.selectedId) {
        if (n.id === graphState.selectedId) {
          fill = "#0284c7";
          stroke = "#38bdf8";
        } else if (blast.upstream.has(n.id)) {
          fill = "#92400e";
          stroke = "#f59e0b";
        } else if (blast.downstream.has(n.id)) {
          fill = "#115e59";
          stroke = "#2dd4bf";
        } else {
          opacity = "0.28";
        }
      } else if (n.kind === "file") {
        fill = "#1e293b";
        stroke = "#64748b";
      } else if (n.kind === "interface") {
        fill = "#312e81";
        stroke = "#818cf8";
      } else if (n.kind === "class" || n.kind === "struct") {
        fill = "#0c4a6e";
        stroke = "#38bdf8";
      }

      const label = (n.name || n.id).slice(0, 26);
      const boxW = Math.max(118, Math.min(200, label.length * 7.2 + 24));
      const g = svgEl("g", { transform: "translate(" + pos.x + "," + pos.y + ")", opacity: opacity, style: "cursor:pointer" }, [
        svgEl("rect", { x: -boxW / 2, y: -18, width: boxW, height: 36, rx: 9, fill: fill, stroke: stroke, "stroke-width": n.id === graphState.selectedId ? 2.6 : 1.5 }),
        svgEl("text", { x: 0, y: -1, "text-anchor": "middle", fill: "#f1f5f9", "font-size": 11.5, "font-weight": 600 }, [document.createTextNode(label)]),
        svgEl("text", { x: 0, y: 12, "text-anchor": "middle", fill: "#cbd5e1", "font-size": 9 }, [document.createTextNode(n.kind || "")])
      ]);

      g.addEventListener("pointerdown", function (ev) {
        ev.stopPropagation();
        const startX = ev.clientX;
        const startY = ev.clientY;
        const origX = pos.x;
        const origY = pos.y;
        let moved = false;
        function onMove(mv) {
          const dx = (mv.clientX - startX) / graphState.zoom;
          const dy = (mv.clientY - startY) / graphState.zoom;
          if (Math.abs(dx) > 3 || Math.abs(dy) > 3) moved = true;
          pos.x = origX + dx;
          pos.y = origY + dy;
          drawCodeGraph();
        }
        function onUp() {
          window.removeEventListener("pointermove", onMove);
          window.removeEventListener("pointerup", onUp);
          if (!moved) {
            graphState.selectedId = n.id;
            drawCodeGraph();
          }
        }
        window.addEventListener("pointermove", onMove);
        window.addEventListener("pointerup", onUp);
      });

      viewport.appendChild(g);
    }

    // Background pan
    svg.addEventListener("pointerdown", function (ev) {
      const sx = ev.clientX;
      const sy = ev.clientY;
      const ox = graphState.panX;
      const oy = graphState.panY;
      function onMove(mv) {
        graphState.panX = ox + (mv.clientX - sx);
        graphState.panY = oy + (mv.clientY - sy);
        applyViewport();
      }
      function onUp() {
        window.removeEventListener("pointermove", onMove);
        window.removeEventListener("pointerup", onUp);
      }
      window.addEventListener("pointermove", onMove);
      window.addEventListener("pointerup", onUp);
    });

    applyViewport();
    stage.appendChild(svg);
    renderCodeGraphInspector(graphState.selectedId ? nodeMap.get(graphState.selectedId) : null, blast);
  }

  function initCodeGraph() {
    graphState.initialized = true;
    computeLayout();
    const kindSel = document.getElementById("cg-kind-filter");
    const langSel = document.getElementById("cg-lang-filter");
    [...new Set(codeNodes.map(function (n) { return n.kind; }))].sort().forEach(function (k) {
      kindSel.appendChild(el("option", { value: k, text: k }));
    });
    [...new Set(codeNodes.map(function (n) { return n.language; }))].sort().forEach(function (l) {
      langSel.appendChild(el("option", { value: l, text: l }));
    });
    kindSel.addEventListener("change", function () { graphState.kind = kindSel.value; drawCodeGraph(); });
    langSel.addEventListener("change", function () { graphState.lang = langSel.value; drawCodeGraph(); });
    document.getElementById("cg-search").addEventListener("input", function (e) { graphState.query = e.target.value || ""; drawCodeGraph(); });
    document.getElementById("cg-zoom-in").addEventListener("click", function () { graphState.zoom = Math.min(2.5, graphState.zoom * 1.2); applyViewport(); });
    document.getElementById("cg-zoom-out").addEventListener("click", function () { graphState.zoom = Math.max(0.35, graphState.zoom / 1.2); applyViewport(); });
    document.getElementById("cg-zoom-reset").addEventListener("click", function () { graphState.zoom = 1; graphState.panX = 0; graphState.panY = 0; applyViewport(); });
    document.getElementById("cg-clear-sel").addEventListener("click", function () { graphState.selectedId = null; drawCodeGraph(); });
    drawCodeGraph();
  }

  // --- Tab 3: Verification, BenchSlip & Clavier ---
  function renderVerificationTab() {
    const grid = document.getElementById("ver-grid");
    clear(grid);

    // BenchSlip Card
    const bsCard = el("div", { className: "card card-wide" });
    bsCard.appendChild(el("h2", { text: "BenchSlip A/B Comparison" }));
    if (bs && bs.baseline && bs.candidate) {
      const verdictClass = bs.verdict === "AdoptCandidate" ? "ok" : (bs.verdict === "PruneBloat" ? "err" : "warn");
      bsCard.appendChild(el("div", { className: "meta-row" }, [
        el("span", { className: "badge " + verdictClass, text: String(bs.verdict || "Review") }),
        el("span", { className: "pill" }, ["Pass Delta: ", el("strong", { text: ((Number(bs.passRateDelta) || 0) * 100).toFixed(1) + " pp" })]),
        el("span", { className: "pill" }, ["Token Ratio: ", el("strong", { text: (Number(bs.tokenOverheadRatio) || 1).toFixed(2) + "x" })]),
        el("span", { className: "pill" }, ["Latency Ratio: ", el("strong", { text: (Number(bs.latencyOverheadRatio) || 1).toFixed(2) + "x" })])
      ]));
      if (bs.explanation) bsCard.appendChild(el("p", { style: "color:var(--text-muted);font-size:0.86rem;margin:10px 0", text: bs.explanation }));

      const chart = svgEl("svg", { viewBox: "0 0 780 185", style: "width:100%;max-width:780px;height:auto;display:block;margin-top:8px" });
      const metrics = [
        { label: "Pass Rate (%)", b: (Number(bs.baseline.passRate) || 0) * 100, c: (Number(bs.candidate.passRate) || 0) * 100, fmt: function (v) { return v.toFixed(1) + "%"; } },
        { label: "Mean Total Tokens", b: Number(bs.baseline.meanTotalTokens) || 0, c: Number(bs.candidate.meanTotalTokens) || 0, fmt: function (v) { return Math.round(v) + " tok"; } },
        { label: "Mean Latency (ms)", b: Number(bs.baseline.meanLatencyMs) || 0, c: Number(bs.candidate.meanLatencyMs) || 0, fmt: function (v) { return fmtMs(v); } }
      ];
      metrics.forEach(function (m, idx) {
        const yBase = 24 + idx * 54;
        const maxVal = Math.max(m.b, m.c, 1);
        const bw = (m.b / maxVal) * 430;
        const cw = (m.c / maxVal) * 430;
        chart.appendChild(svgEl("text", { x: 4, y: yBase + 16, fill: "#94a3b8", "font-size": 12 }, [document.createTextNode(m.label)]));
        chart.appendChild(svgEl("rect", { x: 165, y: yBase, width: Math.max(2, bw), height: 15, rx: 4, fill: "#64748b" }));
        chart.appendChild(svgEl("text", { x: 173 + Math.max(2, bw), y: yBase + 12, fill: "#cbd5e1", "font-size": 11 }, [document.createTextNode((bs.baseline.name || "Base") + ": " + m.fmt(m.b))]));
        chart.appendChild(svgEl("rect", { x: 165, y: yBase + 19, width: Math.max(2, cw), height: 15, rx: 4, fill: "#0ea5e9" }));
        chart.appendChild(svgEl("text", { x: 173 + Math.max(2, cw), y: yBase + 31, fill: "#38bdf8", "font-size": 11 }, [document.createTextNode((bs.candidate.name || "Cand") + ": " + m.fmt(m.c))]));
      });
      bsCard.appendChild(chart);

      if (Array.isArray(bs.samples) && bs.samples.length > 0) {
        const tbl = el("table", { className: "data-table", style: "margin-top:12px" });
        tbl.appendChild(el("thead", null, [el("tr", null, ["Task", "Variant", "Rep", "Result", "Tokens", "Latency"].map(function (h) { return el("th", { text: h }); }))]));
        const tbody = el("tbody");
        for (const smp of bs.samples) {
          tbody.appendChild(el("tr", null, [
            el("td", { className: "mono", text: smp.taskId || "" }),
            el("td", { text: smp.variant || "" }),
            el("td", { text: String(smp.repetition || 1) }),
            el("td", null, [el("span", { className: "badge " + (smp.passed ? "ok" : "err"), text: smp.passed ? "PASS" : "FAIL" })]),
            el("td", { className: "mono", text: String(smp.totalTokens || 0) }),
            el("td", { className: "mono", text: fmtMs(smp.latencyMs) })
          ]));
        }
        tbl.appendChild(tbody);
        bsCard.appendChild(el("div", { className: "table-scroll" }, [tbl]));
      }
    } else {
      bsCard.appendChild(el("p", { style: "color:var(--text-muted);font-size:0.86rem", text: "No BenchSlip comparison attached." }));
    }
    grid.appendChild(bsCard);

    // ChecklistFirst Card
    const clCard = el("div", { className: "card card-wide" });
    clCard.appendChild(el("h2", { text: "ChecklistFirst Acceptance Criteria" }));
    if (cl && Array.isArray(cl.checklistItems) && cl.checklistItems.length > 0) {
      const failedSet = new Set((cl.failedCriteria || []).map(function (x) { return String(x).toLowerCase(); }));
      clCard.appendChild(el("div", { className: "meta-row", style: "margin-bottom:10px" }, [
        el("span", { className: "badge " + (cl.allCriteriaPassed ? "ok" : "err"), text: cl.allCriteriaPassed ? "ALL PASSED" : "FAILED CRITERIA" }),
        el("span", { className: "pill" }, ["Remediation rounds: ", el("strong", { text: String(cl.remediationRounds || 0) })])
      ]));
      const cgrid = el("div", { className: "checklist-grid" });
      cl.checklistItems.forEach(function (item, i) {
        const isFail = failedSet.has(String(item).toLowerCase());
        cgrid.appendChild(el("div", { className: "check-card " + (isFail ? "fail" : "pass") }, [
          el("span", { className: "badge " + (isFail ? "err" : "ok"), text: isFail ? "FAIL" : "PASS" }),
          el("div", { style: "margin-top:6px", text: (i + 1) + ". " + item })
        ]));
      });
      clCard.appendChild(cgrid);
    } else {
      clCard.appendChild(el("p", { style: "color:var(--text-muted);font-size:0.86rem", text: "No ChecklistFirst run attached." }));
    }
    grid.appendChild(clCard);

    // SearchSmuggling Card
    const ssCard = el("div", { className: "card" });
    ssCard.appendChild(el("h2", { text: "SearchSmuggling Query Audits" }));
    if (searchAudits.length > 0) {
      const tbl = el("table", { className: "data-table" });
      tbl.appendChild(el("thead", null, [el("tr", null, ["Query", "Risk", "Severity", "Suggested Neutral"].map(function (h) { return el("th", { text: h }); }))]));
      const tbody = el("tbody");
      for (const a of searchAudits) {
        const score = Math.max(0, Math.min(1, Number(a.riskScore) || 0));
        const sev = String(a.severity || "Clean");
        const sevCls = sev === "High" ? "err" : (sev === "Suspicious" ? "warn" : "ok");
        const barColor = sev === "High" ? "#ef4444" : (sev === "Suspicious" ? "#f59e0b" : "#22c55e");
        const tokens = Array.isArray(a.leakedTokens) ? a.leakedTokens : [];
        tbody.appendChild(el("tr", null, [
          el("td", null, [
            el("div", { className: "mono", text: a.query || "" }),
            tokens.length > 0 ? el("div", { style: "margin-top:4px;display:flex;flex-wrap:wrap;gap:4px" }, tokens.map(function (t) { return el("span", { className: "badge warn", text: t }); })) : null
          ]),
          el("td", null, [
            el("span", { className: "meter" }, [el("span", { className: "meter-fill", style: "width:" + Math.round(score * 100) + "%;background:" + barColor })]),
            el("span", { className: "mono", text: score.toFixed(2) })
          ]),
          el("td", null, [el("span", { className: "badge " + sevCls, text: sev })]),
          el("td", { className: "mono", text: a.suggestedNeutralQuery || "-" })
        ]));
      }
      tbl.appendChild(tbody);
      ssCard.appendChild(el("div", { className: "table-scroll" }, [tbl]));
    } else {
      ssCard.appendChild(el("p", { style: "color:var(--text-muted);font-size:0.86rem", text: "No search-smuggling audits attached." }));
    }
    grid.appendChild(ssCard);

    // Clavier Routing Card
    const rvCard = el("div", { className: "card" });
    rvCard.appendChild(el("h2", { text: "Contrastive Action Routing (Clavier)" }));
    if (routingDecisions.length > 0) {
      const tbl = el("table", { className: "data-table" });
      tbl.appendChild(el("thead", null, [el("tr", null, ["#", "Query", "Action", "Score", "Margin", "Path", "Latency"].map(function (h) { return el("th", { text: h }); }))]));
      const tbody = el("tbody");
      for (const d of routingDecisions) {
        tbody.appendChild(el("tr", null, [
          el("td", { className: "mono", text: String(d.step) }),
          el("td", { text: d.query || "" }),
          el("td", { className: "mono", text: d.selectedAction || "" }),
          el("td", { className: "mono", text: (Number(d.score) || 0).toFixed(3) }),
          el("td", { className: "mono", text: (Number(d.margin) || 0).toFixed(3) }),
          el("td", null, [el("span", { className: "badge " + (d.escalated ? "warn" : "ok"), text: d.escalated ? "Escalated" : "Fast-Path" })]),
          el("td", { className: "mono", text: (Number(d.latencyUs) || 0).toFixed(1) + " us" })
        ]));
      }
      tbl.appendChild(tbody);
      rvCard.appendChild(el("div", { className: "table-scroll" }, [tbl]));
    } else {
      rvCard.appendChild(el("p", { style: "color:var(--text-muted);font-size:0.86rem", text: "No Clavier routing steps attached." }));
    }
    grid.appendChild(rvCard);

    if (notes.length > 0) {
      const nCard = el("div", { className: "card card-wide" });
      nCard.appendChild(el("h2", { text: "Notes" }));
      nCard.appendChild(el("ul", { className: "notes-list" }, notes.map(function (n) { return el("li", { text: n }); })));
      grid.appendChild(nCard);
    }
  }

  renderVerificationTab();
})();
</script>
</body>
</html>
""";
}
