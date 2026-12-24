const state = {
  route: "overview",
  config: null,
  diagnostics: null,
  telemetry: null,
  driveGuard: null,
  history: [],
  showRawPm: false,
  rawFilter: "",
  pollTimer: null,
  supportCooldownTimer: null,
  supportEvaluated: false,
};

const pendingRequests = new Map();
let reqCounter = 0;

function escapeHtml(str) {
  return String(str ?? "")
    .replace(/&/g, "&amp;")
    .replace(/</g, "&lt;")
    .replace(/>/g, "&gt;")
    .replace(/"/g, "&quot;")
    .replace(/'/g, "&#39;");
}

function rpc(action, payload = null) {
  return new Promise((resolve, reject) => {
    const id = String(++reqCounter);
    pendingRequests.set(id, { resolve, reject });
    window.chrome.webview.postMessage({ id, action, payload });
  });
}

window.chrome.webview.addEventListener("message", (ev) => {
  const msg = ev.data;
  if (msg.event === "telemetry") {
    applyTelemetrySnapshot(msg.data, true);
    return;
  }
  if (msg.event === "driveGuardTelemetry") {
    state.driveGuard = msg.data;
    if (state.route === "overview") {
      const host = document.getElementById("driveguard-card-host");
      if (host) {
        const st = (msg.data?.status || "OFFLINE").toUpperCase();
        host.classList.toggle("crit", st === "CRITICAL");
        host.classList.toggle("warn", st === "WARNING");
        host.innerHTML = renderDriveGuardCardInner();
        bindDriveGuardLink();
      }
    }
    return;
  }
  if (msg.event === "scenarioTriggered") {
    if (msg.data?.currentTuning && state.config) {
      state.config.currentTuning = msg.data.currentTuning;
      if (["cpu", "gpu", "power"].includes(state.route)) {
        renderScreen();
        updateChrome();
      }
    }
    toast(`${msg.data.trigger}: ${msg.data.message}`, "ok");
    return;
  }
  if (msg.id && pendingRequests.has(msg.id)) {
    const { resolve, reject } = pendingRequests.get(msg.id);
    pendingRequests.delete(msg.id);
    if (msg.ok) resolve(msg.data);
    else reject(new Error(msg.data?.error || "Unknown error"));
  }
});

function toast(text, type = "ok") {
  const container = document.getElementById("toast-container");
  const el = document.createElement("div");
  el.className = `toast ${type}`;
  el.textContent = text;
  container.appendChild(el);
  setTimeout(() => el.remove(), 4000);
}

const ROUTE_META = {
  overview: ["System Overview", "WMI-only thermal & processor telemetry · Safe powercfg + Signed PawnIO"],
  cpu: ["CPU & Thermal Control", "Strictly bounded Cezanne limits (70–95 °C, 15–45 W / 15000–45000 mW)"],
  gpu: ["GPU & Infinity Fabric", "Read-only / Disabled — SMU clock writes are permanently forbidden"],
  power: ["Power & VRM Limits", "Read-only / Disabled — VRM & PSI0 SMU writes are permanently forbidden"],
  presets: ["Presets & Scenarios", "Save clamped profiles and automate switching on AC, Battery, Start & Resume"],
  settings: ["System & Settings", "Dry-Run safety mode, anti-cheat guard, startup behavior & PawnIO diagnostics"],
};

const TUNING_DEFS = {
  cpu: [
    { key: "tctlTemp", en: "tctlTempEnabled", label: "Temperature Limit (°C)", desc: "Strict safe range 70–95 °C before boost clocks throttle back.", min: 70, max: 95, step: 1, unit: "°C" },
    { key: "stapmLimit", en: "stapmLimitEnabled", label: "CPU TDP / STAPM Limit (W)", desc: "Sustained package power limit (15–45 W / 15000–45000 mW).", min: 15, max: 45, step: 1, unit: "W" },
    { key: "fastLimit", en: "fastLimitEnabled", label: "Fast Boost TDP (W)", desc: "Short-burst package power draw (15–45 W / 15000–45000 mW).", min: 15, max: 45, step: 1, unit: "W" },
    { key: "slowLimit", en: "slowLimitEnabled", label: "Slow Boost TDP (W)", desc: "Steady-state power limit (15–45 W / 15000–45000 mW).", min: 15, max: 45, step: 1, unit: "W" },
    { key: "stapmTime", en: "stapmTimeEnabled", label: "Long Boost Duration (s)", desc: "Time constant for STAPM thermal/power averaging (10–1800 s).", min: 10, max: 1800, step: 1, unit: "s" },
    { key: "slowTime", en: "slowTimeEnabled", label: "Short Boost Duration (s)", desc: "Duration window for slow PPT power averaging (5–300 s).", min: 5, max: 300, step: 1, unit: "s" },
    { key: "apuSkinTemp", en: "apuSkinTempEnabled", label: "APU Skin Temp Limit (°C)", desc: "Chassis skin thermal target used by AMD STT (35–65 °C).", min: 35, max: 65, step: 1, unit: "°C" },
    { key: "coAll", en: "coAllEnabled", label: "Curve Optimizer All-Core", desc: "Bounded curve offset (-20 to +10). Negative values reduce heat.", min: -20, max: 10, step: 1, unit: "" },
  ],
  gpu: [
    { key: "minGfxClk", en: "minGfxClkEnabled", label: "Min Vega iGPU Clock (MHz)", desc: "Minimum integrated graphics clock floor (200–2400 MHz).", min: 200, max: 2400, step: 10, unit: "MHz" },
    { key: "maxGfxClk", en: "maxGfxClkEnabled", label: "Max Vega iGPU Clock (MHz)", desc: "Maximum integrated graphics clock ceiling (200–2400 MHz).", min: 200, max: 2400, step: 10, unit: "MHz" },
    { key: "minFclk", en: "minFclkEnabled", label: "Min Infinity Fabric Clock (MHz)", desc: "Minimum FCLK bus frequency connecting CPU & GPU (400–2000 MHz).", min: 400, max: 2000, step: 10, unit: "MHz" },
    { key: "maxFclk", en: "maxFclkEnabled", label: "Max Infinity Fabric Clock (MHz)", desc: "Maximum FCLK bus frequency (400–2000 MHz).", min: 400, max: 2000, step: 10, unit: "MHz" },
  ],
  power: [
    { key: "vrmMaxCurrent", en: "vrmMaxCurrentEnabled", label: "VRM Max Current (A)", desc: "Bounded current delivered to CPU cores (20–120 A).", min: 20, max: 120, step: 1, unit: "A" },
    { key: "vrmSocMaxCurrent", en: "vrmSocMaxCurrentEnabled", label: "VRM SoC Max Current (A)", desc: "Bounded current delivered to the SoC rail (10–50 A).", min: 10, max: 50, step: 1, unit: "A" },
    { key: "psi0Current", en: "psi0CurrentEnabled", label: "PSI0 Current Limit (A)", desc: "Low-power phase shedding current threshold (10–60 A).", min: 10, max: 60, step: 1, unit: "A" },
  ],
};

const ALL_TUNING_DEFS = Object.values(TUNING_DEFS).flat();

function clampTuningValue(key, raw) {
  const def = ALL_TUNING_DEFS.find((d) => d.key === key);
  if (!def) return raw;
  const parsed = Number.isFinite(raw) ? Math.round(raw) : def.min;
  return Math.min(def.max, Math.max(def.min, parsed));
}

function applyTheme(theme) {
  document.documentElement.setAttribute("data-theme", theme);
  document.getElementById("theme-label").textContent = theme === "dark" ? "Dark Mode" : "Light Mode";
}

function updatePowerBadge(telemetry = state.telemetry) {
  const chip = document.getElementById("power-source-chip");
  if (!chip) return;
  const isAc = typeof telemetry?.isAcPower === "boolean"
    ? telemetry.isAcPower
    : (state.diagnostics?.powerSource ? state.diagnostics.powerSource === "AC" : true);
  chip.textContent = isAc ? "AC Power" : "Battery";
}

function updateChrome() {
  updatePowerBadge(state.telemetry);
  const d = state.diagnostics;
  if (!d) return;
  document.getElementById("cpu-badge").textContent = d.cpuName.replace("with Radeon Graphics", "").trim();
  document.getElementById("admin-chip").textContent = d.isElevated ? "Administrator" : "Standard User";

  const dot = document.getElementById("driver-dot");
  const title = document.getElementById("driver-pill-title");
  const sub = document.getElementById("driver-pill-sub");

  const acBlocked = Boolean(d.antiCheatRunning || state.telemetry?.antiCheatBlocked);
  const dryRun = Boolean(state.config?.settings?.dryRun ?? d.dryRun);

  if (acBlocked) {
    dot.className = "status-dot warn";
    title.textContent = "Anti-Cheat Guard";
    sub.textContent = `Blocked: ${d.antiCheatProcesses || state.telemetry?.antiCheatProcesses || "vgc/faceit"}`;
  } else if (dryRun) {
    dot.className = "status-dot warn";
    title.textContent = "Dry-Run Mode";
    sub.textContent = "Safe preview (no CLI writes)";
  } else if (state.telemetry?.connected) {
    dot.className = "status-dot ok";
    title.textContent = d.pawnIoAvailable ? "PawnIO + PowerCfg Ready" : "PowerCfg + WMI";
    sub.textContent = `${state.telemetry.codeName || "Ryzen"} · WMI Live`;
  } else {
    dot.className = "status-dot warn";
    title.textContent = "WMI Standby";
    sub.textContent = "Polling WMI sensors...";
  }

  const tuningRoutes = ["cpu", "gpu", "power"];
  const applyBar = document.getElementById("apply-bar");
  if (tuningRoutes.includes(state.route)) {
    applyBar.classList.remove("hidden");
    const t = state.config.currentTuning;
    const count = ALL_TUNING_DEFS.filter((x) => t[x.en]).length;
    document.getElementById("enabled-count-text").textContent = `${count} parameter(s) enabled`;
  } else {
    applyBar.classList.add("hidden");
  }
}

function navigate(route) {
  state.route = route;
  document.querySelectorAll(".nav-item").forEach((b) => b.classList.toggle("active", b.dataset.route === route));
  const [title, sub] = ROUTE_META[route];
  document.getElementById("page-title").textContent = title;
  document.getElementById("page-subtitle").textContent = sub;

  const loader = document.getElementById("screen-loader");
  const container = document.getElementById("screen-container");
  container.classList.add("hidden");
  loader.classList.remove("hidden");

  setTimeout(() => {
    loader.classList.add("hidden");
    container.classList.remove("hidden");
    renderScreen();
    updateChrome();
  }, 140);
}

function svgGauge(value, max, unit, color) {
  const pct = Math.max(0, Math.min(1, max > 0 ? value / max : 0));
  const r = 68;
  const circ = Math.PI * r;
  const dash = circ * pct;
  const decimals = unit === "°C" || unit === "MHz" ? 0 : 1;
  return `
    <div class="gauge-wrap">
      <svg viewBox="0 0 170 100" width="170" height="100">
        <path d="M 17 85 A 68 68 0 0 1 153 85" fill="none" stroke="var(--border)" stroke-width="12" stroke-linecap="round" />
        <path d="M 17 85 A 68 68 0 0 1 153 85" fill="none" stroke="${color}" stroke-width="12" stroke-linecap="round"
          stroke-dasharray="${dash} ${circ}" style="transition: stroke-dasharray 0.4s ease;" />
      </svg>
      <div class="gauge-value">${Number.isFinite(value) ? value.toFixed(decimals) : "--"}<span style="font-size:14px;color:var(--text-muted)"> ${unit}</span></div>
    </div>
  `;
}

function renderSparkline() {
  if (state.history.length < 2) return `<div style="height:64px;display:flex;align-items:center;color:var(--text-muted);font-size:12px;">Collecting live WMI samples...</div>`;
  const w = 520, h = 64;
  const temps = state.history.map((x) => x.t);
  const maxT = Math.max(95, ...temps);
  const minT = Math.min(35, ...temps);
  const pts = temps.map((v, i) => {
    const x = (i / (temps.length - 1)) * w;
    const y = h - ((v - minT) / Math.max(1, maxT - minT)) * (h - 10) - 5;
    return `${x.toFixed(1)},${y.toFixed(1)}`;
  }).join(" ");
  return `<svg viewBox="0 0 ${w} ${h}" width="100%" height="${h}" preserveAspectRatio="none">
    <polyline points="${pts}" fill="none" stroke="var(--accent)" stroke-width="2.5" stroke-linecap="round" stroke-linejoin="round"/>
  </svg>`;
}

function renderScreen() {
  const el = document.getElementById("screen-container");
  if (state.route === "overview") el.innerHTML = renderOverview();
  else if (["cpu", "gpu", "power"].includes(state.route)) el.innerHTML = renderTuning(state.route);
  else if (state.route === "presets") el.innerHTML = renderPresets();
  else if (state.route === "settings") el.innerHTML = renderSettings();
  bindScreenEvents();
}

function renderOverview() {
  const d = state.diagnostics;
  const t = state.telemetry || {};
  const dryRun = Boolean(state.config?.settings?.dryRun ?? d.dryRun);
  const acBlocked = Boolean(d.antiCheatRunning || t.antiCheatBlocked);
  const acNames = d.antiCheatProcesses && d.antiCheatProcesses !== "None"
    ? d.antiCheatProcesses
    : (t.antiCheatProcesses || "vgc / faceit");
  let banners = "";

  if (acBlocked) {
    banners += `
      <div class="banner warn">
        <div>
          <h4>Anti-Cheat Guard Active (${escapeHtml(acNames)})</h4>
          <p><code>PawnIO</code> SMU writes are blocked while anti-cheat is running. WMI polling and <code>powercfg.exe</code> remain active.</p>
        </div>
      </div>`;
  }

  if (dryRun) {
    banners += `
      <div class="banner warn">
        <div>
          <h4>Dry-Run Safety Mode Active (DRY_RUN)</h4>
          <p>Enabled by default on first launch. Bounded <code>powercfg.exe</code> and <code>PawnIO</code> Cezanne limits are previewed without modifying hardware.</p>
        </div>
        <button class="btn primary" id="btn-disable-dryrun">Switch to Live Mode</button>
      </div>`;
  }

  if (!d.pawnIoAvailable) {
    banners += `
      <div class="banner">
        <div>
          <h4>${escapeHtml(d.pawnIoStatus || "PawnIO Unavailable")} (Driver-Free powercfg Mode)</h4>
          <p>${escapeHtml(d.pawnIoInstallHint || "Install official signed PawnIO and RyzenSMU.bin into C:\\Program Files\\PawnIO to enable Cezanne SMU limits. Bounded powercfg.exe remains active.")}</p>
        </div>
      </div>`;
  }

  if (d.legacyRyzenControllerRunning || d.legacyAutostartPresent) {
    banners += `
      <div class="banner warn">
        <div>
          <h4>Legacy Ryzen Controller Detected</h4>
          <p>The old app is still ${d.legacyRyzenControllerRunning ? "running" : "in Startup"}, causing the Windows compatibility popup every 50s.</p>
        </div>
        <button class="btn ghost" id="btn-cleanup-legacy">Stop &amp; Remove Startup</button>
      </div>`;
  }

  const tempVal = t.tctlTemp || 0;
  const tempColor = tempVal > 85 ? "#ef4444" : tempVal > 75 ? "#f59e0b" : "#22c55e";
  const maxClkScale = Math.max(t.cpuBaseClockMhz || 3200, t.cpuClockMhz || 3200, 4400);

  return `
    ${banners}
    <div class="grid-2" style="margin-bottom:16px;">
      <div class="card gauge-card">
        ${svgGauge(tempVal, t.tctlTempLimit || 95, "°C", tempColor)}
        <div class="gauge-label">Thermal Zone via WMI (Target: ${(t.tctlTempLimit || 85).toFixed(0)} °C)</div>
      </div>
      <div class="card gauge-card">
        ${svgGauge(t.cpuClockMhz || 0, maxClkScale, "MHz", "#ff6c47")}
        <div class="gauge-label">CPU Effective Clock via WMI (Base: ${(t.cpuBaseClockMhz || 0).toFixed(0)} MHz)</div>
      </div>
    </div>

    <div class="grid-4" style="margin-bottom:16px;">
      <div class="card stat-card"><div class="stat-label">CPU Load (WMI)</div><div class="stat-val">${(t.cpuLoadPercent || 0).toFixed(0)} %</div><div class="stat-sub">Perf ${(t.cpuPerfPercent || 0).toFixed(0)}%</div></div>
      <div class="card stat-card"><div class="stat-label">Bounded STAPM</div><div class="stat-val">${(t.stapmLimit || 25).toFixed(0)} W</div><div class="stat-sub">${((t.stapmLimit || 25) * 1000).toFixed(0)} mW (15–45 W)</div></div>
      <div class="card stat-card"><div class="stat-label">Fast / Slow Limit</div><div class="stat-val">${(t.fastLimit || 35).toFixed(0)} / ${(t.slowLimit || 25).toFixed(0)} W</div><div class="stat-sub">Temp 70–95 °C</div></div>
      <div class="card stat-card"><div class="stat-label">Power Plan</div><div class="stat-val" style="font-size:15px;">${escapeHtml(d.activePowerScheme || "Active")}</div><div class="stat-sub">${dryRun ? "Dry-Run Preview" : "Live Safe CLI"}</div></div>
    </div>

    <div class="card" style="margin-bottom:16px;">
      <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:8px;">
        <span style="font-size:13.5px;font-weight:600;">Thermal Pulse History (WMI-Only Polling)</span>
        <span style="font-size:12px;color:var(--text-muted);">${escapeHtml(t.statusMessage || "")}</span>
      </div>
      ${renderSparkline()}
    </div>

    <div id="driveguard-card-host" class="card dg-card ${(state.driveGuard?.status || "").toUpperCase() === "CRITICAL" ? "crit" : (state.driveGuard?.status || "").toUpperCase() === "WARNING" ? "warn" : ""}" style="margin-bottom:16px;">
      ${renderDriveGuardCardInner()}
    </div>

    <div class="card">
      <div style="display:flex;justify-content:space-between;align-items:center;">
        <span style="font-size:14px;font-weight:600;">WMI Sensors &amp; Safe CLI Telemetry (${t.rawTable?.length || 0} entries)</span>
        <button class="btn ghost sm" id="btn-toggle-raw">${state.showRawPm ? "Hide Telemetry Table" : "Inspect Telemetry Table"}</button>
      </div>
      ${state.showRawPm ? `
        <input class="text-input" id="raw-filter" placeholder="Filter by code or sensor..." value="${escapeHtml(state.rawFilter)}" style="margin-top:12px;" />
        <table class="pm-table">
          <thead><tr><th>Source</th><th>Metric</th><th>Value</th></tr></thead>
          <tbody>
            ${(t.rawTable || [])
              .filter((r) => !state.rawFilter || r.name.toLowerCase().includes(state.rawFilter.toLowerCase()) || r.offset.toLowerCase().includes(state.rawFilter.toLowerCase()))
              .slice(0, 80)
              .map((r) => `<tr><td><code>${escapeHtml(r.offset)}</code></td><td>${escapeHtml(r.name)}</td><td><strong>${r.value}</strong></td></tr>`)
              .join("")}
          </tbody>
        </table>` : ""}
    </div>
  `;
}

function formatDriveGuardHeartbeat(dg) {
  if (!dg || !dg.isOnline) return "Watchdog Inactive";
  const age = Number(dg.ageSeconds);
  if (!Number.isFinite(age) || age < 0) return "Live";
  if (age < 5) return "Just now";
  if (age < 60) return `${age}s ago`;
  return `${Math.floor(age / 60)}m ${age % 60}s ago`;
}

function renderDriveGuardCardInner() {
  const dg = state.driveGuard;
  const status = (dg?.status || "OFFLINE").toUpperCase();
  const pillClass = status === "HEALTHY"
    ? "ok"
    : status === "WARNING"
      ? "warn"
      : status === "CRITICAL"
        ? "err"
        : "offline";

  const heartbeatText = formatDriveGuardHeartbeat(dg);
  const headerHtml = `
    <div class="dg-header">
      <div class="dg-title-group">
        <span class="dg-title">Storage &amp; Boot Health (DriveGuard)</span>
        <span class="dg-pill ${pillClass}">${escapeHtml(status)}</span>
        <span class="dg-heartbeat">${escapeHtml(heartbeatText)}</span>
      </div>
      <a href="#" class="dg-open-link" id="btn-open-driveguard">Open DriveGuard &#8594;</a>
    </div>`;

  if (!dg || !dg.isOnline) {
    return `
      ${headerHtml}
      <div class="dg-offline-note">${escapeHtml(dg?.statusSummary || "OFFLINE (Watchdog Inactive)")}</div>`;
  }

  const drivesHtml = (dg.drives || []).map((drv) => {
    const letters = (drv.driveLetters || []).join(", ") || `Disk ${drv.physicalIndex}`;
    const drvState = (drv.healthState || "HEALTHY").toUpperCase();
    const drvDot = drvState === "CRITICAL" ? "err" : drvState === "WARNING" ? "warn" : "ok";
    const tempText = drv.temperatureC !== null && drv.temperatureC !== undefined ? `${drv.temperatureC} °C` : "-- °C";
    const lifeText = drv.remainingLifePercent !== null && drv.remainingLifePercent !== undefined ? `${drv.remainingLifePercent}% health` : "Health N/A";
    const spaceText = `${Number(drv.freeSpaceGb || 0).toFixed(1)} GB free / ${Number(drv.totalSpaceGb || 0).toFixed(0)} GB (${Number(drv.freeSpacePercent || 0).toFixed(1)}%)`;
    const pfBadge = drv.hasPagefile ? `<span class="dg-badge pf" title="Pagefile present">PF</span>` : "";
    return `
      <div class="dg-drive-row">
        <div class="dg-drive-main">
          <span class="status-dot ${drvDot}"></span>
          <strong class="dg-drive-letters">[${escapeHtml(letters)}]</strong>
          <span class="dg-drive-model">${escapeHtml(drv.model)}</span>
          ${pfBadge}
        </div>
        <div class="dg-drive-metrics">
          <span>${escapeHtml(tempText)}</span>
          <span>${escapeHtml(lifeText)}</span>
          <span>${escapeHtml(spaceText)}</span>
        </div>
      </div>`;
  }).join("");

  const c = dg.counters24h || {};
  const counterBadge = (label, val, isCrit = false) => {
    const n = Number(val || 0);
    const cls = n > 0 ? (isCrit ? "dg-counter crit" : "dg-counter warn") : "dg-counter";
    return `<span class="${cls}">${escapeHtml(label)}: <strong>${n}</strong></span>`;
  };

  const rec = dg.recoveryReadiness || {};
  const vaultAge = rec.bootVaultAgeHours !== null && rec.bootVaultAgeHours !== undefined
    ? `${Number(rec.bootVaultAgeHours).toFixed(1)}h ago`
    : "None";
  const srText = rec.systemRestoreEnabled === true ? "On" : rec.systemRestoreEnabled === false ? "Off" : "Unknown";
  const winReText = rec.winReInSync === true ? "In Sync" : rec.winReInSync === false ? "Mismatch" : "Unknown";
  const winReDetail = rec.winReNote ? ` (${rec.winReNote})` : "";

  const alertsHtml = (dg.activeAlerts || []).length > 0
    ? `<div class="dg-alerts-line">${dg.activeAlerts.slice(0, 2).map((a) =>
        `<span class="dg-alert-tag ${a.severity === "CRITICAL" ? "crit" : "warn"}">[${escapeHtml(a.severity)}] ${escapeHtml(a.signal)}</span>`
      ).join("")}</div>`
    : "";

  const statusBannerHtml = status === "CRITICAL"
    ? `<div class="dg-status-banner crit">${escapeHtml(dg.statusSummary || "CRITICAL CRASH / SOD RISK ACTIVE")}</div>`
    : status === "WARNING" && dg.statusSummary
      ? `<div class="dg-status-banner warn">${escapeHtml(dg.statusSummary)}</div>`
      : "";

  const sh = dg.systemHealth;
  const commitBadge = sh
    ? `<span class="${sh.commitUsedPercent >= 92 ? "dg-counter crit" : sh.commitUsedPercent >= 85 ? "dg-counter warn" : "dg-counter"}">Commit: <strong>${Number(sh.commitUsedPercent || 0).toFixed(0)}%</strong></span>`
    : "";
  const dumpBadge = sh && sh.recentDumpCount > 0
    ? `<span class="dg-counter crit">Recent Crash Dumps: <strong>${sh.recentDumpCount}</strong></span>`
    : "";

  return `
    ${headerHtml}
    ${statusBannerHtml}
    <div class="dg-drives-list">${drivesHtml || `<div class="dg-offline-note">No physical NVMe drives reported yet.</div>`}</div>
    <div class="dg-counters-row">
      ${counterBadge("Paging (51)", c.disk51PagingErrors, true)}
      ${counterBadge("Drops (157)", c.disk157SurpriseRemovals, true)}
      ${counterBadge("NVMe Resets (129/153)", c.stornvme129153Resets, false)}
      ${counterBadge("PCIe WHEA (17)", c.whea17PcieErrors, false)}
      ${commitBadge}
      ${dumpBadge}
    </div>
    <div class="dg-recovery-line">
      <span><strong>Boot Vault:</strong> ${escapeHtml(vaultAge)}</span>
      <span>·</span>
      <span><strong>System Restore:</strong> ${escapeHtml(srText)}</span>
      <span>·</span>
      <span><strong>WinRE:</strong> ${escapeHtml(winReText + winReDetail)}</span>
    </div>
    ${alertsHtml}`;
}

function bindDriveGuardLink() {
  const link = document.getElementById("btn-open-driveguard");
  if (!link) return;
  link.addEventListener("click", async (e) => {
    e.preventDefault();
    try {
      const res = await rpc("openDriveGuard");
      if (!res?.success && res?.message) toast(res.message, "warn");
    } catch (err) {
      toast(`Open DriveGuard error: ${err.message}`, "err");
    }
  });
}

const ALLOWED_SMU_KEYS = new Set(["tctlTemp", "stapmLimit", "fastLimit", "slowLimit"]);

function renderTuning(tab) {
  const t = state.config.currentTuning;
  const defs = TUNING_DEFS[tab] || [];
  let profileCard = "";
  if (tab === "cpu") {
    profileCard = `
      <div class="card" style="margin-bottom:16px;display:flex;align-items:center;justify-content:space-between;gap:12px;">
        <div>
          <div class="tuning-title">Power &amp; Boost Profile</div>
          <div class="tuning-desc">Maps safely to bounded Windows <code>powercfg.exe</code> processor limits (Cezanne SMU writes via signed PawnIO are restricted to Tctl/STAPM/Slow/Fast).</div>
        </div>
        <select id="power-profile-select" class="select-input" style="width:220px;">
          <option value="none" ${t.powerProfile === "none" ? "selected" : ""}>Unchanged</option>
          <option value="power_saving" ${t.powerProfile === "power_saving" ? "selected" : ""}>Power Saving</option>
          <option value="max_performance" ${t.powerProfile === "max_performance" ? "selected" : ""}>Max Performance</option>
        </select>
      </div>`;
  } else {
    profileCard = `
      <div class="banner warn" style="margin-bottom:16px;">
        <div>
          <h4>SMU Guard Active (Disabled)</h4>
          <p>Curve Optimizer, VRM/PSI0 current, iGPU/FCLK clocks, and Skin Temp SMU writes are permanently forbidden under signed PawnIO safety policy.</p>
        </div>
      </div>`;
  }

  const cards = defs.map((def) => {
    const val = clampTuningValue(def.key, t[def.key]);
    t[def.key] = val;
    const isAllowed = ALLOWED_SMU_KEYS.has(def.key);
    const disabledAttr = isAllowed ? "" : "disabled";
    const checkedAttr = isAllowed && t[def.en] ? "checked" : "";
    if (!isAllowed) t[def.en] = false;
    return `
      <div class="card tuning-card" ${isAllowed ? "" : 'style="opacity:0.55;"'}>
        <div class="tuning-header">
          <div>
            <div class="tuning-title">${def.label}${isAllowed ? "" : " (Locked)"}</div>
            <div class="tuning-desc">${isAllowed ? def.desc : "Permanently forbidden by PawnIO Cezanne SMU safety policy."}</div>
          </div>
          <label class="switch">
            <input type="checkbox" class="tune-toggle" data-en="${def.en}" ${checkedAttr} ${disabledAttr} />
            <span class="slider-toggle"></span>
          </label>
        </div>
        <div class="tuning-controls">
          <input type="range" class="tune-range" data-key="${def.key}" min="${def.min}" max="${def.max}" step="${def.step}" value="${val}" ${disabledAttr} />
          <input type="number" class="tuning-num" data-key="${def.key}" min="${def.min}" max="${def.max}" step="${def.step}" value="${val}" ${disabledAttr} />
        </div>
      </div>`;
  }).join("");

  return `${profileCard}<div class="grid-2">${cards}</div>`;
}

function renderPresets() {
  const presets = state.config.presets || {};
  const names = Object.keys(presets);
  const s = state.config.settings;

  const scenarioOptions = (selected) =>
    `<option value="">None</option>` +
    names.map((n) => `<option value="${escapeHtml(n)}" ${selected === n ? "selected" : ""}>${escapeHtml(n)}</option>`).join("");

  return `
    <div class="card" style="margin-bottom:16px;">
      <div style="display:flex;justify-content:space-between;align-items:center;margin-bottom:14px;">
        <div>
          <h3 style="font-size:15px;">Saved Presets</h3>
          <p style="font-size:12px;color:var(--text-muted);">One-click clamped thermal &amp; TDP profiles (70–95 °C, 15–45 W)</p>
        </div>
        <button class="btn primary sm" id="btn-new-preset">+ Save Current as Preset</button>
      </div>
      <div class="grid-3">
        ${names.map((name) => `
          <div class="card" style="padding:14px;">
            <strong style="font-size:14px;display:block;margin-bottom:6px;">${escapeHtml(name)}</strong>
            <small style="color:var(--text-muted);display:block;margin-bottom:12px;">
              ${presets[name].tctlTempEnabled ? `Temp ${clampTuningValue("tctlTemp", presets[name].tctlTemp)}°C` : "Temp Auto"} ·
              ${presets[name].stapmLimitEnabled ? `TDP ${clampTuningValue("stapmLimit", presets[name].stapmLimit)}W` : "TDP Auto"}
            </small>
            <div style="display:flex;gap:8px;">
              <button class="btn primary sm apply-preset-btn" data-name="${escapeHtml(name)}">Apply</button>
              <button class="btn ghost sm delete-preset-btn" data-name="${escapeHtml(name)}">Delete</button>
            </div>
          </div>`).join("")}
      </div>
    </div>

    <div class="card">
      <h3 style="font-size:15px;margin-bottom:4px;">Scenario-Based Automation</h3>
      <p style="font-size:12px;color:var(--text-muted);margin-bottom:14px;">Automatically apply a bounded preset when power state or session changes.</p>
      <div class="grid-2">
        <div><label class="stat-label">On RyzenPulse Start</label><select class="select-input scenario-sel" data-field="onStartPreset">${scenarioOptions(s.onStartPreset)}</select></div>
        <div><label class="stat-label">When AC Power Plugged In</label><select class="select-input scenario-sel" data-field="onAcPluggedInPreset">${scenarioOptions(s.onAcPluggedInPreset)}</select></div>
        <div><label class="stat-label">When Running on Battery</label><select class="select-input scenario-sel" data-field="onBatteryPreset">${scenarioOptions(s.onBatteryPreset)}</select></div>
        <div><label class="stat-label">On System Resume / Unlock</label><select class="select-input scenario-sel" data-field="onSessionResumePreset">${scenarioOptions(s.onSessionResumePreset)}</select></div>
      </div>
    </div>
  `;
}

function renderSettings() {
  const s = state.config.settings;
  const d = state.diagnostics;
  return `
    <div class="grid-2" style="margin-bottom:16px;">
      <div class="card">
        <h3 style="font-size:15px;margin-bottom:12px;">Safety, Behavior &amp; Startup</h3>
        <div style="display:flex;flex-direction:column;gap:14px;">
          <div class="tuning-header"><div><div class="tuning-title">Dry-Run Safety Mode (DRY_RUN)</div><div class="tuning-desc">Preview bounded CLI calls without altering hardware (enabled by default).</div></div>
            <label class="switch"><input type="checkbox" class="set-toggle" data-field="dryRun" ${s.dryRun ? "checked" : ""} /><span class="slider-toggle"></span></label></div>
          <div class="tuning-header"><div><div class="tuning-title">Auto-start on Boot</div><div class="tuning-desc">Uses elevated Windows Task Scheduler (no VBS scripts).</div></div>
            <label class="switch"><input type="checkbox" class="set-toggle" data-field="autoStartOnBoot" ${s.autoStartOnBoot ? "checked" : ""} /><span class="slider-toggle"></span></label></div>
          <div class="tuning-header"><div><div class="tuning-title">Minimize on Launch</div><div class="tuning-desc">Start quietly in background on boot.</div></div>
            <label class="switch"><input type="checkbox" class="set-toggle" data-field="minimizeOnLaunch" ${s.minimizeOnLaunch ? "checked" : ""} /><span class="slider-toggle"></span></label></div>
          <div class="tuning-header"><div><div class="tuning-title">Minimize to System Tray</div><div class="tuning-desc">Keep thermal guard active when closing window.</div></div>
            <label class="switch"><input type="checkbox" class="set-toggle" data-field="minimizeToTray" ${s.minimizeToTray ? "checked" : ""} /><span class="slider-toggle"></span></label></div>
          <div>
            <label class="stat-label">WMI Thermal Watch Interval (seconds, 0 = off)</label>
            <input type="number" class="text-input set-num" data-field="reApplyIntervalSeconds" min="0" max="600" value="${s.reApplyIntervalSeconds}" style="margin-top:4px;" />
          </div>
          <div>
            <label class="stat-label">WMI Telemetry Polling Interval (ms)</label>
            <input type="number" class="text-input set-num" data-field="statusUpdateIntervalMs" min="500" max="10000" step="250" value="${s.statusUpdateIntervalMs}" style="margin-top:4px;" />
          </div>
        </div>
      </div>

      <div class="card">
        <h3 style="font-size:15px;margin-bottom:12px;">Hardware, Anti-Cheat &amp; CLI Diagnostics</h3>
        <table class="pm-table">
          <tbody>
            <tr><td>Processor</td><td><strong>${escapeHtml(d.cpuName)}</strong></td></tr>
            <tr><td>Cores / Threads</td><td>${d.physicalCores}C / ${d.logicalProcessors}T</td></tr>
            <tr><td>Graphics</td><td>${escapeHtml(d.gpuNames)}</td></tr>
            <tr><td>Memory</td><td>${escapeHtml(d.totalMemoryGb)}</td></tr>
            <tr><td>System / BIOS</td><td>${escapeHtml(d.systemModel)} (${escapeHtml(d.biosVersion)})</td></tr>
            <tr><td>Execution Mode</td><td><strong>${d.dryRun ? "Dry-Run (Simulated)" : "Live Safe CLI"}</strong></td></tr>
            <tr><td>Anti-Cheat Guard</td><td><strong>${d.antiCheatRunning ? `Blocked (${escapeHtml(d.antiCheatProcesses)})` : "Clear (no vgc/faceit)"}</strong></td></tr>
            <tr><td>Windows powercfg</td><td>${d.powerCfgAvailable ? `Available (${escapeHtml(d.activePowerScheme)})` : "Unavailable"}</td></tr>
            <tr><td>Signed PawnIO SMU</td><td>${d.pawnIoAvailable ? `Ready (${escapeHtml(d.pawnIoModulePath)})` : escapeHtml(d.pawnIoStatus || "Not installed")}</td></tr>
            <tr><td>Memory Integrity (HVCI)</td><td>${d.hvciEnabled ? "Enabled (Protected)" : "Disabled"}</td></tr>
            <tr><td>Hardware Hash</td><td><code>${escapeHtml(d.hardwareHash)}</code></td></tr>
          </tbody>
        </table>
      </div>
    </div>
  `;
}

function bindScreenEvents() {
  bindDriveGuardLink();
  document.getElementById("btn-disable-dryrun")?.addEventListener("click", async () => {
    state.config.settings.dryRun = false;
    const res = await rpc("updateSettings", state.config.settings);
    if (res.diagnostics) state.diagnostics = res.diagnostics;
    state.telemetry = await rpc("getTelemetry");
    toast("Live Safe CLI enabled. Bounds remain clamped (70–95 °C, 15000–45000 mW).", "ok");
    renderScreen();
    updateChrome();
  });

  document.getElementById("btn-cleanup-legacy")?.addEventListener("click", async () => {
    const res = await rpc("cleanupLegacy");
    state.diagnostics = res.diagnostics;
    toast(res.message, "ok");
    renderScreen();
    updateChrome();
  });

  document.getElementById("btn-toggle-raw")?.addEventListener("click", () => {
    state.showRawPm = !state.showRawPm;
    renderScreen();
  });

  document.getElementById("raw-filter")?.addEventListener("input", (e) => {
    state.rawFilter = e.target.value;
    renderScreen();
  });

  document.getElementById("power-profile-select")?.addEventListener("change", (e) => {
    state.config.currentTuning.powerProfile = e.target.value;
  });

  document.querySelectorAll(".tune-toggle").forEach((el) => {
    el.addEventListener("change", (e) => {
      state.config.currentTuning[e.target.dataset.en] = e.target.checked;
      updateChrome();
    });
  });

  document.querySelectorAll(".tune-range, .tune-num").forEach((el) => {
    el.addEventListener("input", (e) => {
      const key = e.target.dataset.key;
      const val = parseInt(e.target.value, 10);
      if (!Number.isNaN(val)) {
        const clamped = clampTuningValue(key, val);
        state.config.currentTuning[key] = clamped;
        document.querySelectorAll(`[data-key="${key}"]`).forEach((peer) => {
          if (peer !== e.target) peer.value = clamped;
        });
      }
    });

    el.addEventListener("change", (e) => {
      const key = e.target.dataset.key;
      const val = parseInt(e.target.value, 10);
      const clamped = clampTuningValue(key, Number.isNaN(val) ? state.config.currentTuning[key] : val);
      state.config.currentTuning[key] = clamped;
      document.querySelectorAll(`[data-key="${key}"]`).forEach((peer) => {
        peer.value = clamped;
      });
    });
  });

  document.querySelectorAll(".apply-preset-btn").forEach((btn) => {
    btn.addEventListener("click", async () => {
      const res = await rpc("applyPreset", { name: btn.dataset.name });
      if (res.currentTuning) state.config.currentTuning = res.currentTuning;
      if (res.diagnostics) state.diagnostics = res.diagnostics;
      const hasWarnings = (res.result?.warnings?.length || 0) > 0;
      const kind = !res.result?.success ? "err" : (hasWarnings ? "warn" : "ok");
      toast(res.result?.message || "Preset applied", kind);
      updateChrome();
    });
  });

  document.querySelectorAll(".delete-preset-btn").forEach((btn) => {
    btn.addEventListener("click", async () => {
      const res = await rpc("deletePreset", { name: btn.dataset.name });
      state.config.presets = res.presets;
      toast(`Deleted preset '${btn.dataset.name}'`, "ok");
      renderScreen();
    });
  });

  document.getElementById("btn-new-preset")?.addEventListener("click", openPresetModal);

  document.querySelectorAll(".scenario-sel").forEach((sel) => {
    sel.addEventListener("change", async (e) => {
      state.config.settings[e.target.dataset.field] = e.target.value;
      const res = await rpc("updateSettings", state.config.settings);
      if (res.diagnostics) state.diagnostics = res.diagnostics;
      toast(res.message || "Scenario updated", "ok");
    });
  });

  document.querySelectorAll(".set-toggle").forEach((el) => {
    el.addEventListener("change", async (e) => {
      state.config.settings[e.target.dataset.field] = e.target.checked;
      const res = await rpc("updateSettings", state.config.settings);
      if (res.diagnostics) state.diagnostics = res.diagnostics;
      state.telemetry = await rpc("getTelemetry");
      toast(res.message || "Settings saved", "ok");
      renderScreen();
      updateChrome();
    });
  });

  document.querySelectorAll(".set-num").forEach((el) => {
    el.addEventListener("change", async (e) => {
      const val = parseInt(e.target.value, 10);
      if (!Number.isNaN(val)) {
        state.config.settings[e.target.dataset.field] = val;
        const res = await rpc("updateSettings", state.config.settings);
        if (res.settings) state.config.settings = res.settings;
        if (res.diagnostics) state.diagnostics = res.diagnostics;
        toast(res.message || "Settings saved", "ok");
        startPolling();
        renderScreen();
      }
    });
  });
}

function openPresetModal() {
  const modal = document.getElementById("preset-modal");
  const input = document.getElementById("preset-name-input");
  input.value = "";
  modal.classList.remove("hidden");
  input.focus();
}

function applyTelemetrySnapshot(t, fromPush = false) {
  if (!t) return;
  if (fromPush) state.lastPushAt = Date.now();
  state.telemetry = t;
  updatePowerBadge(t);
  if (state.diagnostics) {
    state.diagnostics.antiCheatRunning = Boolean(t.antiCheatBlocked);
    state.diagnostics.antiCheatProcesses = t.antiCheatProcesses || "None";
    state.diagnostics.dryRun = Boolean(t.dryRun);
    if (typeof t.isAcPower === "boolean") {
      state.diagnostics.powerSource = t.isAcPower ? "AC" : "Battery";
    }
  }
  if (t.connected) {
    state.history.push({ t: t.tctlTemp || 0, p: t.stapmLimit || 0 });
    if (state.history.length > 40) state.history.shift();
  }
  if (state.route === "overview" && !state.showRawPm) {
    renderScreen();
  }
  updateChrome();
}

function startPolling() {
  if (state.pollTimer) clearInterval(state.pollTimer);
  const ms = Math.max(500, state.config?.settings?.statusUpdateIntervalMs || 1000);
  state.pollTimer = setInterval(async () => {
    try {
      // Skip duplicate RPC if MainForm's 1000ms WMI timer already pushed fresh telemetry
      if (state.lastPushAt && (Date.now() - state.lastPushAt) < ms) return;
      // Strictly WMI-only periodic polling; never invokes PawnIO
      const t = await rpc("getTelemetry");
      applyTelemetrySnapshot(t, false);
    } catch { }
  }, ms);
}

function applySupporterUi() {
  const unlocked = Boolean(state.config?.settings?.supporterUnlocked);
  document.documentElement.setAttribute("data-supporter", unlocked ? "true" : "false");
  const chip = document.getElementById("supporter-chip");
  if (chip) chip.classList.toggle("hidden", !unlocked);
  const statusEl = document.getElementById("support-modal-status");
  if (statusEl) statusEl.textContent = unlocked ? "Supporter Edition Active" : "HVCI-Safe Freeware";
  const unlockBtn = document.getElementById("support-unlock-btn");
  if (unlockBtn) {
    unlockBtn.disabled = unlocked;
    unlockBtn.textContent = unlocked ? "Supporter Active ❤" : "I Donated — Unlock Supporter ❤";
  }
}

function closeSupportModal() {
  if (state.supportCooldownTimer) {
    clearInterval(state.supportCooldownTimer);
    state.supportCooldownTimer = null;
  }
  document.getElementById("support-modal")?.classList.add("hidden");
}

function openSupportModal(requireCooldown = false) {
  const modal = document.getElementById("support-modal");
  const continueBtn = document.getElementById("support-continue-btn");
  if (!modal || !continueBtn) return;

  if (state.supportCooldownTimer) {
    clearInterval(state.supportCooldownTimer);
    state.supportCooldownTimer = null;
  }

  applySupporterUi();
  modal.classList.remove("hidden");

  const unlocked = Boolean(state.config?.settings?.supporterUnlocked);
  if (requireCooldown && !unlocked) {
    let secs = 5;
    continueBtn.disabled = true;
    continueBtn.textContent = `Continue Free (${secs}s)`;
    state.supportCooldownTimer = setInterval(() => {
      secs -= 1;
      if (secs <= 0) {
        clearInterval(state.supportCooldownTimer);
        state.supportCooldownTimer = null;
        continueBtn.disabled = false;
        continueBtn.textContent = "Continue Free (Maybe Later)";
      } else {
        continueBtn.textContent = `Continue Free (${secs}s)`;
      }
    }, 1000);
  } else {
    continueBtn.disabled = false;
    continueBtn.textContent = "Close";
  }
}

async function evaluateSupportPromptOnce() {
  if (state.supportEvaluated || document.hidden || !state.config?.settings) return;
  state.supportEvaluated = true;

  const s = state.config.settings;
  if (s.supporterUnlocked) return;

  const now = Date.now();
  const lastMs = s.lastSupportPromptUtc ? Date.parse(s.lastSupportPromptUtc) : 0;
  const launches = (Number(s.supportLaunchCount) || 0) + 1;
  s.supportLaunchCount = launches;

  const due = launches === 1 || !lastMs || (now - lastMs) >= 72 * 3600 * 1000 || launches % 5 === 0;
  if (due) {
    s.lastSupportPromptUtc = new Date(now).toISOString();
    openSupportModal(true);
  }
  try {
    await rpc("updateSettings", s);
  } catch { }
}

async function init() {
  const splashEl = document.getElementById("splash-status");
  if (splashEl) splashEl.textContent = "Initializing WMI telemetry & Safe Power CLI...";

  document.querySelectorAll(".nav-item").forEach((btn) => {
    btn.addEventListener("click", () => navigate(btn.dataset.route));
  });

  document.getElementById("theme-toggle").addEventListener("click", async () => {
    const next = state.config.settings.theme === "dark" ? "light" : "dark";
    state.config.settings.theme = next;
    applyTheme(next);
    await rpc("updateSettings", state.config.settings);
  });

  document.getElementById("support-open-btn")?.addEventListener("click", () => openSupportModal(false));
  document.getElementById("support-continue-btn")?.addEventListener("click", closeSupportModal);
  document.getElementById("support-unlock-btn")?.addEventListener("click", async () => {
    if (!state.config?.settings) return;
    state.config.settings.supporterUnlocked = true;
    state.config.settings.lastSupportPromptUtc = new Date().toISOString();
    applySupporterUi();
    closeSupportModal();
    try {
      await rpc("updateSettings", state.config.settings);
    } catch { }
    toast("Thank you for supporting RyzenPulse! Supporter Edition unlocked ❤", "ok");
  });
  document.addEventListener("visibilitychange", () => {
    if (!document.hidden && state.config?.settings) {
      setTimeout(() => evaluateSupportPromptOnce(), 1500);
    }
  });

  document.getElementById("btn-apply-tuning").addEventListener("click", async () => {
    const res = await rpc("applyTuning", state.config.currentTuning);
    if (res.currentTuning) state.config.currentTuning = res.currentTuning;
    if (res.diagnostics) state.diagnostics = res.diagnostics;
    const hasWarnings = (res.warnings?.length || 0) > 0;
    const kind = !res.success ? "err" : (hasWarnings ? "warn" : "ok");
    toast(res.message, kind);
    if (hasWarnings) {
      res.warnings.forEach((w) => toast(w, "warn"));
    }
    if (["cpu", "gpu", "power"].includes(state.route)) renderScreen();
    updateChrome();
  });

  document.getElementById("btn-save-preset").addEventListener("click", openPresetModal);
  document.getElementById("modal-cancel").addEventListener("click", () => document.getElementById("preset-modal").classList.add("hidden"));
  document.getElementById("modal-confirm").addEventListener("click", async () => {
    const name = document.getElementById("preset-name-input").value.trim();
    if (!name) return;
    const res = await rpc("savePreset", { name, tuning: state.config.currentTuning });
    state.config.presets = res.presets;
    document.getElementById("preset-modal").classList.add("hidden");
    toast(`Saved preset '${name}'`, "ok");
    if (state.route === "presets") renderScreen();
  });

  try {
    const initial = await rpc("getInitialState");
    state.config = initial.config;
    state.diagnostics = initial.diagnostics;
    state.telemetry = initial.telemetry;
    state.driveGuard = initial.driveGuard || null;
    applyTheme(state.config.settings.theme || "dark");
    applySupporterUi();
    if (state.config.migratedFromRyzenController) {
      toast("Migrated Ryzen Controller settings (clamped to 70–95 °C, 15–45 W)!", "ok");
    }
    renderScreen();
    updateChrome();
    startPolling();
    setTimeout(() => evaluateSupportPromptOnce(), 2500);
  } catch (err) {
    toast(`Init error: ${err.message}`, "err");
  } finally {
    setTimeout(() => {
      document.getElementById("app-splash").classList.add("fade-out");
    }, 550);
  }
}

init();
