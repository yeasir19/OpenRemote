(() => {
  const qs = new URLSearchParams(location.search);
  let token = qs.get("token") || localStorage.getItem("openremote_token") || "";
  if (qs.get("token")) {
    localStorage.setItem("openremote_token", token);
    history.replaceState({}, "", location.pathname);
  }

  let ws = null;
  let wsReconnectDelay = 1000;
  let wsReconnectTimer = null;
  let remotes = [];
  let pinnedApps = [];
  let activeRemoteId = localStorage.getItem("openremote_active_remote") || "openremote.input";
  let currentSecurityMode = "none";
  let currentDeviceLabel = "";
  let dragLocked = false;
  let liveTypeEnabled = false;
  let lastLiveValue = "";
  let localSpeed = Number(localStorage.getItem("openremote_speed") || "1.0");
  let currentFsPath = "";
  let fsParentPath = "";
  let volDebounce = null;
  let deferredInstallPrompt = null;
  let lastScreenUrl = null;
  let screenZoom = 1.0;
  let screenPanX = 0;
  let screenPanY = 0;
  let screenLiveActive = false;
  let screenBusy = false;
  let screenFrameCount = 0;
  let screenFpsWindowStart = 0;
  let screenCurrentFps = 0;
  let installedApps = [];
  let installedAppsLoaded = false;
  let fsReqSeq = 0;
  let fsShortcutsRendered = false;
  let activeDragEnd = null;
  let touchClickEnabled = false;
  let savedMac = localStorage.getItem("openremote_pc_mac") || "";
  let mjpegActive = false;
  const DEFAULT_NAV_IDS = ["openremote.input", "openremote.keyboard", "openremote.media", "openremote.browser", "openremote.power"];
  let favoriteNavIds = loadFavoriteNavIds();

  function loadFavoriteNavIds() {
    try {
      const parsed = JSON.parse(localStorage.getItem("openremote_nav_tabs") || "null");
      if (Array.isArray(parsed) && parsed.length > 0) return parsed.slice(0, 5);
    } catch {}
    return [...DEFAULT_NAV_IDS];
  }

  // Sticky modifier state: 0 = off, 1 = latch (auto-release after next key), 2 = lock
  const mods = { ctrl: 0, shift: 0, alt: 0, win: 0 };

  const $ = (id) => document.getElementById(id);
  const haptic = (ms = 8) => { try { navigator.vibrate && navigator.vibrate(ms); } catch {} };

  function detectDefaultDeviceLabel() {
    const ua = navigator.userAgent || "";
    if (/iPhone/i.test(ua)) return "iPhone";
    if (/iPad/i.test(ua)) return "iPad";
    if (/Android/i.test(ua)) return "Android Phone";
    if (/Windows/i.test(ua)) return "Windows Browser";
    if (/Mac/i.test(ua)) return "Mac Browser";
    return "Web Device";
  }

  function showToast(msg) {
    if (!msg) return;
    const t = $("toast");
    t.textContent = msg;
    t.classList.remove("hidden");
    clearTimeout(t._tid);
    t._tid = setTimeout(() => t.classList.add("hidden"), 2100);
  }

  async function handleUnauthorized() {
    closeWsCleanly();
    try {
      const info = await fetch("/api/auth/info", { credentials: "same-origin" }).then((r) => r.json());
      currentSecurityMode = info.securityMode || currentSecurityMode;
    } catch {}
    showAuthGate(currentSecurityMode);
  }

  async function copyTextSafe(text) {
    if (!text) return false;
    try {
      if (navigator.clipboard && window.isSecureContext) {
        await navigator.clipboard.writeText(text);
        return true;
      }
    } catch {}
    try {
      const ta = document.createElement("textarea");
      ta.value = text;
      ta.setAttribute("readonly", "");
      ta.style.position = "fixed";
      ta.style.left = "-9999px";
      ta.style.opacity = "0";
      document.body.appendChild(ta);
      ta.focus();
      ta.select();
      const ok = document.execCommand("copy");
      ta.remove();
      return ok;
    } catch {
      return false;
    }
  }

  function showInputPrompt({ title, description = "", value = "", placeholder = "" }) {
    return new Promise((resolve) => {
      const modal = $("inputModal");
      const titleEl = $("inputModalTitle");
      const descEl = $("inputModalDesc");
      const field = $("inputModalField");
      const form = $("inputModalForm");
      const closeBtn = $("closeInputModal");
      const cancelBtn = $("btnInputModalCancel");

      titleEl.textContent = title || "Input";
      descEl.textContent = description;
      descEl.classList.toggle("hidden", !description);
      field.value = value;
      field.placeholder = placeholder;
      modal.classList.remove("hidden");
      setTimeout(() => { field.focus(); field.select(); }, 30);

      const cleanup = (result) => {
        modal.classList.add("hidden");
        form.onsubmit = null;
        closeBtn.onclick = null;
        cancelBtn.onclick = null;
        modal.onclick = null;
        resolve(result);
      };

      form.onsubmit = (e) => { e.preventDefault(); cleanup(field.value.trim()); };
      closeBtn.onclick = () => cleanup(null);
      cancelBtn.onclick = () => cleanup(null);
      modal.onclick = (e) => { if (e.target === modal) cleanup(null); };
    });
  }

  async function api(url, opts = {}) {
    const headers = Object.assign({ "Content-Type": "application/json" }, opts.headers || {});
    if (token) headers["Authorization"] = "Bearer " + token;
    const res = await fetch(url, Object.assign({ credentials: "same-origin" }, opts, { headers }));
    if (res.status === 401) {
      await handleUnauthorized();
      return { ok: false, unauthorized: true, message: "Authentication required" };
    }
    try {
      return await res.json();
    } catch {
      return { ok: res.ok, message: res.ok ? "" : `Request failed (${res.status})` };
    }
  }

  function sendWs(obj) {
    if (ws && ws.readyState === WebSocket.OPEN) {
      ws.send(JSON.stringify(obj));
      return true;
    }
    return false;
  }

  async function sendAction(remoteId, action, params = {}) {
    haptic();
    if (sendWs({ type: "action", id: Date.now().toString(36), remoteId, action, params })) {
      return null;
    }
    const res = await api("/api/action", {
      method: "POST",
      body: JSON.stringify({ remoteId, action, params })
    });
    if (res && res.ok === false) showToast("Error: " + (res.message || "Action failed"));
    else if (res && res.message) showToast(res.message);
    if (res && res.ok) {
      if (action === "windows.list" && Array.isArray(res.data)) renderWindows(res.data);
      if (action === "windows.close") setTimeout(refreshWindows, 150);
      if (action === "clipboard.get" && res.data && res.data.text !== undefined) $("clipText").value = res.data.text;
      if (action.startsWith("media.") && res.data && res.data.volumePercent !== undefined) updateAudioUi(res.data);
    }
    return res;
  }

  let capsLockOn = false;
  function syncCapsLockUi(on) {
    capsLockOn = !!on;
    document.querySelectorAll('[data-key="capslock"]').forEach((btn) => {
      btn.classList.toggle("caps-on", capsLockOn);
      btn.setAttribute("aria-pressed", String(capsLockOn));
      btn.title = capsLockOn ? "Caps Lock is ON" : "Caps Lock is OFF";
    });
  }

  function sendKeyWithMods(key) {
    haptic();
    if (key === "capslock") syncCapsLockUi(!capsLockOn);
    const modOrder = ["win", "ctrl", "alt", "shift"];
    const activeMods = modOrder.filter((m) => mods[m] > 0);
    if (activeMods.length > 0 && !modOrder.includes(key)) {
      const keys = [...activeMods, key];
      sendWs({ type: "combo", keys }) || sendAction("openremote.input", "input.combo", { keys });
      for (const m of activeMods) {
        if (mods[m] === 1) mods[m] = 0;
      }
      renderModifiers();
    } else {
      sendWs({ type: "key", key }) || sendAction("openremote.input", "input.key", { key });
    }
  }

  function renderModifiers() {
    const active = Object.keys(mods).filter((m) => mods[m] > 0);
    document.querySelectorAll(".mod-btn").forEach((btn) => {
      const m = btn.dataset.mod;
      btn.classList.toggle("latch", mods[m] === 1);
      btn.classList.toggle("lock", mods[m] === 2);
    });
    document.querySelectorAll("[data-win-key]").forEach((btn) => {
      btn.classList.toggle("latch", mods.win === 1);
      btn.classList.toggle("lock", mods.win === 2);
    });
    const label = active.length ? active.map((m) => m.toUpperCase() + (mods[m] === 2 ? "*" : "")).join(" + ") : "";
    if ($("kbModStatus")) $("kbModStatus").textContent = label ? "Held: " + label : "Keys normal";
    if ($("modIndicator")) {
      $("modIndicator").textContent = label;
      $("modIndicator").classList.toggle("hidden", !label);
    }
  }

  async function boot() {
    try {
      const headers = token ? { Authorization: "Bearer " + token } : {};
      const info = await fetch("/api/auth/info", { headers, credentials: "same-origin" }).then((r) => r.json());
      currentSecurityMode = info.securityMode || "none";
      currentDeviceLabel = info.deviceLabel || "";
      $("serverName").textContent = info.serverName || "Windows PC";
      $("authServerName").textContent = info.serverName || "Windows PC";
      $("btnLogout").classList.toggle("hidden", !info.authRequired);
      $("drawerDeviceInfo").textContent = currentDeviceLabel ? `Paired as: ${currentDeviceLabel}` : "";
      if ($("clientVersionFoot")) {
        const ver = info.version ? `v${info.version}` : "v0.0.1";
        $("clientVersionFoot").textContent = `OpenRemote ${ver} • ${info.serverName || "Local PC"} • Free & Open`;
      }
      if (info.primaryMac) {
        savedMac = info.primaryMac;
        localStorage.setItem("openremote_pc_mac", savedMac);
      }
      if ($("wolMacText")) $("wolMacText").textContent = savedMac || "Not detected";

      if (info.authRequired && !info.authenticated) {
        showAuthGate(currentSecurityMode);
        return;
      }
      await loadRemotesAndConnect();
    } catch {
      $("wsStatus").textContent = "Retrying...";
      setTimeout(boot, 2500);
    }
  }

  function showAuthGate(mode = "pin") {
    $("authView").classList.remove("hidden");
    $("remoteStage").classList.add("hidden");
    $("quickNav").classList.add("hidden");
    $("userRow").classList.toggle("hidden", mode !== "users");
    $("secretLabel").textContent = mode === "users" ? "Password" : "PIN / Password";
    if (!$("authDeviceLabel").value) {
      $("authDeviceLabel").value = localStorage.getItem("openremote_device_label") || detectDefaultDeviceLabel();
    }
  }

  async function loadRemotesAndConnect() {
    $("authView").classList.add("hidden");
    $("remoteStage").classList.remove("hidden");
    $("quickNav").classList.remove("hidden");

    const data = await api("/api/remotes");
    remotes = (data.remotes || []).filter((r) => r.enabled);
    pinnedApps = data.pinnedApps || [];
    if (data.audio) updateAudioUi(data.audio);
    if (data.nowPlaying) updateNowPlayingUi(data.nowPlaying);
    loadMonitors();
    renderNav();
    renderPinnedApps();

    const validIds = new Set([...remotes.map((r) => r.id), "openremote.keyboard"]);
    if (!validIds.has(activeRemoteId)) activeRemoteId = "openremote.input";
    selectRemote(activeRemoteId);
    connectWs();
  }

  async function loadMonitors() {
    try {
      const res = await api("/api/monitors");
      const sel = $("monitorSelect");
      if (!sel || !Array.isArray(res.monitors) || res.monitors.length === 0) return;
      sel.innerHTML = "";
      let primaryIndex = res.monitors[0].index;
      res.monitors.forEach((m) => {
        if (m.isPrimary) primaryIndex = m.index;
        const opt = document.createElement("option");
        opt.value = String(m.index);
        opt.textContent = m.isPrimary
          ? `Main Screen (${m.width}×${m.height})`
          : `Screen ${m.index + 1} (${m.width}×${m.height})`;
        sel.appendChild(opt);
      });
      if (res.monitors.length > 1) {
        const allOpt = document.createElement("option");
        allOpt.value = "-1";
        allOpt.textContent = "All Screens";
        sel.appendChild(allOpt);
      }
      // Always default to the primary monitor even on dual/multi-monitor setups
      sel.value = String(primaryIndex);
    } catch {}
  }

  function closeWsCleanly() {
    clearTimeout(wsReconnectTimer);
    wsReconnectTimer = null;
    if (ws) {
      try { ws.onclose = null; ws.close(); } catch {}
      ws = null;
    }
  }

  function connectWs() {
    if (ws && (ws.readyState === WebSocket.OPEN || ws.readyState === WebSocket.CONNECTING)) return;
    clearTimeout(wsReconnectTimer);
    const proto = location.protocol === "https:" ? "wss:" : "ws:";
    // Session cookie authenticates WS automatically without leaking token in URL;
    // falls back seamlessly when auth mode is 'none'.
    ws = new WebSocket(`${proto}//${location.host}/ws`);

    ws.onopen = () => {
      wsReconnectDelay = 1000;
      $("wsStatus").textContent = "Online";
      $("wsStatus").className = "pill online";
    };
    ws.onclose = (ev) => {
      if (typeof activeDragEnd === "function") activeDragEnd();
      $("wsStatus").textContent = "Retrying";
      $("wsStatus").className = "pill offline";
      ws = null;
      if (ev && ev.code === 4001) {
        token = "";
        localStorage.removeItem("openremote_token");
        showToast("Device unpaired. Please reconnect.");
        setTimeout(boot, 400);
        return;
      }
      wsReconnectTimer = setTimeout(connectWs, wsReconnectDelay);
      wsReconnectDelay = Math.min(15000, Math.round(wsReconnectDelay * 1.6));
    };
    ws.onmessage = (ev) => {
      try {
        const msg = JSON.parse(ev.data);
        if (msg.type === "hello") {
          if (msg.deviceLabel) {
            currentDeviceLabel = msg.deviceLabel;
            $("drawerDeviceInfo").textContent = `Paired as: ${currentDeviceLabel}`;
          }
          if (msg.audio) updateAudioUi(msg.audio);
          if (msg.nowPlaying) updateNowPlayingUi(msg.nowPlaying);
          if (msg.telemetry) updateTelemetryUi(msg.telemetry);
        } else if (msg.type === "telemetry") {
          if (msg.audio) updateAudioUi(msg.audio);
          if (msg.nowPlaying) updateNowPlayingUi(msg.nowPlaying);
          if (msg.telemetry) updateTelemetryUi(msg.telemetry);
        } else if (msg.type === "clipboard_changed") {
          const badge = $("clipBadge");
          if (badge) {
            badge.textContent = `PC Copied: ${msg.preview || "New text"} (Tap)`;
            badge.classList.remove("hidden");
            clearTimeout(badge._tid);
            badge._tid = setTimeout(() => badge.classList.add("hidden"), 6000);
          }
        } else if (msg.type === "ack") {
          if (msg.ok === false && msg.message) showToast("Error: " + msg.message);
          else if (msg.message) showToast(msg.message);
          if (msg.action && msg.action.startsWith("media.") && msg.data && msg.data.volumePercent !== undefined) updateAudioUi(msg.data);
          if (msg.action === "windows.list" && Array.isArray(msg.data)) renderWindows(msg.data);
          if (msg.action === "windows.close" && msg.ok) setTimeout(refreshWindows, 150);
          if (msg.action === "clipboard.get" && msg.data && msg.data.text !== undefined) $("clipText").value = msg.data.text;
        }
      } catch {}
    };
  }

  function updateNowPlayingUi(np) {
    if (!np || !$("nowPlayingTitle")) return;
    $("nowPlayingTitle").textContent = np.title || "Nothing playing";
    $("nowPlayingApp").textContent = np.active && np.appName ? np.appName : "";
  }

  function paintSliderTrack(slider, pct) {
    if (!slider) return;
    const p = Math.max(0, Math.min(100, Number(pct) || 0));
    slider.style.background = `linear-gradient(90deg, #38bdf8 0%, #6366f1 ${p}%, #252a40 ${p}%)`;
  }

  function updateAudioUi(audio) {
    if (!audio || !audio.available) return;
    const slider = $("volSlider");
    slider.value = audio.volumePercent;
    paintSliderTrack(slider, audio.volumePercent);
    $("volLabel").textContent = `${audio.volumePercent}%${audio.muted ? " (Muted)" : ""}`;
    $("btnMute").classList.toggle("active", !!audio.muted);
  }

  function formatSpeed(kbps) {
    const v = Number(kbps || 0);
    if (v >= 1024) return `${(v / 1024).toFixed(1)} MB/s`;
    return `${v.toFixed(0)} KB/s`;
  }

  function barClass(pct) {
    if (pct >= 85) return "bar-fill high";
    if (pct >= 65) return "bar-fill warn";
    return "bar-fill";
  }

  function updateTelemetryUi(t) {
    if (typeof t.capsLock === "boolean") syncCapsLockUi(t.capsLock);
    if ($("cpuPill")) $("cpuPill").textContent = `CPU ${Math.round(t.cpuPercent ?? 0)}%`;
    if ($("ramPill")) $("ramPill").textContent = `RAM ${Math.round(t.memoryUsedPercent ?? 0)}%`;
    const grid = $("monitorGrid");
    if (!grid) return;

    const cpuPct = Math.round(t.cpuPercent ?? 0);
    const ramPct = Math.round(t.memoryUsedPercent ?? 0);
    const upMin = Math.floor((t.uptimeSeconds || 0) / 60);
    const upDays = Math.floor(upMin / (60 * 24));
    const upHours = Math.floor((upMin % (60 * 24)) / 60);
    const upStr = upDays > 0 ? `${upDays}d ${upHours}h ${upMin % 60}m` : `${upHours}h ${upMin % 60}m`;
    const bat = t.batteryPercent != null ? `${t.batteryPercent}%${t.isCharging ? " ⚡" : ""}` : "Plugged In";
    const ramAvail = t.memoryAvailableMb != null ? `${(t.memoryAvailableMb / 1024).toFixed(1)} GB free` : "";

    const drivesHtml = Array.isArray(t.drives) && t.drives.length
      ? t.drives.map((d) => `
          <div class="drive-row">
            <div class="stat-head">
              <span class="small"><b>${escapeHtml(d.name)}</b></span>
              <span class="small muted-text">${d.freeGb} GB free / ${d.totalGb} GB (${Math.round(d.usedPercent)}%)</span>
            </div>
            <div class="bar-track"><div class="${barClass(d.usedPercent)}" style="width:${Math.min(100, d.usedPercent)}%"></div></div>
          </div>`).join("")
      : `<div class="small muted-text">No drive info</div>`;

    grid.innerHTML = `
      <div class="stat-box">
        <div class="stat-head"><span class="stat-label">CPU</span><span class="small muted-text">${t.cpuCores ? t.cpuCores + " threads" : ""}</span></div>
        <div class="stat-val">${t.cpuPercent ?? 0}%</div>
        <div class="bar-track"><div class="${barClass(cpuPct)}" style="width:${Math.min(100, cpuPct)}%"></div></div>
      </div>
      <div class="stat-box">
        <div class="stat-head"><span class="stat-label">Memory</span><span class="small muted-text">${ramAvail}</span></div>
        <div class="stat-val">${ramPct}%</div>
        <div class="small muted-text">${(t.memoryUsedMb / 1024).toFixed(1)} / ${(t.memoryTotalMb / 1024).toFixed(1)} GB</div>
        <div class="bar-track"><div class="${barClass(ramPct)}" style="width:${Math.min(100, ramPct)}%"></div></div>
      </div>
      <div class="stat-box">
        <div class="stat-label">Download</div>
        <div class="stat-val">&darr; ${formatSpeed(t.netDownKbps)}</div>
      </div>
      <div class="stat-box">
        <div class="stat-label">Upload</div>
        <div class="stat-val">&uarr; ${formatSpeed(t.netUpKbps)}</div>
      </div>
      <div class="stat-box">
        <div class="stat-label">Battery / Power</div>
        <div class="stat-val">${bat}</div>
      </div>
      <div class="stat-box">
        <div class="stat-label">Uptime</div>
        <div class="stat-val">${upStr}</div>
        <div class="small muted-text">${t.processCount ? t.processCount + " processes" : ""}</div>
      </div>
      <div class="stat-box wide">
        <div class="stat-label">Storage</div>
        ${drivesHtml}
      </div>
      <div class="stat-box wide">
        <div class="stat-head"><span class="stat-label">Active Window</span><span class="small muted-text">${escapeHtml(t.machineName || "")}</span></div>
        <div class="small mt-sm">${escapeHtml(t.activeWindowTitle || "Desktop")}</div>
      </div>
    `;

    const specsEl = $("deviceSpecsList");
    if (specsEl && t.specs) {
      const s = t.specs;
      const rows = [
        ["PC Name", s.machineName],
        ["Motherboard", s.motherboard],
        ["BIOS Version", s.biosVersion],
        ["Processor", s.cpuName],
        ["Threads", s.cpuCores],
        ["Graphics", s.gpuName],
        ["Memory", `${s.totalRamGb} GB`],
        ["Display", `${s.primaryResolution}${s.monitorCount > 1 ? ` (${s.monitorCount} monitors)` : ""}`],
        ["System", `${s.osName} (${s.architecture})`],
        ["Build", s.osBuild]
      ];
      specsEl.innerHTML = rows.map(([k, v]) =>
        `<div class="spec-row"><span class="spec-k">${escapeHtml(k)}</span><span class="spec-v">${escapeHtml(String(v ?? "-"))}</span></div>`
      ).join("");
    }
  }

  async function refreshRunningApps() {
    const list = $("runningAppsList");
    if (!list) return;
    try {
      const res = await api("/api/apps/running");
      const apps = (res && Array.isArray(res.apps)) ? res.apps : [];
      if (!apps.length) {
        list.innerHTML = `<div class="small muted-text">No user apps running.</div>`;
        return;
      }
      list.innerHTML = "";
      for (const a of apps) {
        const row = document.createElement("div");
        row.className = "list-item";
        row.innerHTML = `
          <div class="list-item-main">
            <div class="list-item-title">${escapeHtml(a.windowTitle || a.name)}</div>
            <div class="list-item-sub">${escapeHtml(a.name)} &bull; ${a.memoryMb} MB</div>
          </div>
          <button class="btn sm danger">End</button>`;
        const killBtn = row.querySelector("button");
        killBtn.onclick = async () => {
          if (!killBtn.dataset.armed) {
            killBtn.dataset.armed = "1";
            killBtn.textContent = "Confirm";
            setTimeout(() => {
              delete killBtn.dataset.armed;
              killBtn.textContent = "End";
            }, 3000);
            return;
          }
          await sendAction("openremote.monitor", "apps.kill", { pid: a.processId });
          setTimeout(refreshRunningApps, 400);
        };
        list.appendChild(row);
      }
    } catch {}
  }

  const NAV_CATALOG = [
    { id: "openremote.input", label: "TrackPad", svg: `<svg viewBox="0 0 24 24"><rect x="3" y="4" width="18" height="16" rx="2"/><line x1="3" y1="15" x2="21" y2="15"/><line x1="12" y1="15" x2="12" y2="20"/></svg>` },
    { id: "openremote.keyboard", label: "Keyboard", svg: `<svg viewBox="0 0 24 24"><rect x="2" y="5" width="20" height="14" rx="2"/><path d="M6 9h.01M10 9h.01M14 9h.01M18 9h.01M6 12h.01M10 12h.01M14 12h.01M18 12h.01M7 15h10"/></svg>` },
    { id: "openremote.media", label: "Media", svg: `<svg viewBox="0 0 24 24"><path d="M9 18V5l12-2v13"/><circle cx="6" cy="18" r="3"/><circle cx="18" cy="16" r="3"/></svg>` },
    { id: "openremote.browser", label: "Browser", svg: `<svg viewBox="0 0 24 24"><circle cx="12" cy="12" r="9"/><path d="M3 12h18M12 3a14 14 0 0 1 0 18M12 3a14 14 0 0 0 0 18"/></svg>` },
    { id: "openremote.presentation", label: "Slides", svg: `<svg viewBox="0 0 24 24"><rect x="2" y="3" width="20" height="14" rx="2"/><path d="M8 21h8M12 17v4"/></svg>` },
    { id: "openremote.windows", label: "Windows", svg: `<svg viewBox="0 0 24 24"><rect x="3" y="3" width="8" height="8" rx="1"/><rect x="13" y="3" width="8" height="8" rx="1"/><rect x="3" y="13" width="8" height="8" rx="1"/><rect x="13" y="13" width="8" height="8" rx="1"/></svg>` },
    { id: "openremote.power", label: "Power", svg: `<svg viewBox="0 0 24 24"><path d="M12 3v9"/><path d="M6.3 6.6a8 8 0 1 0 11.4 0"/></svg>` },
    { id: "openremote.launcher", label: "Apps", svg: `<svg viewBox="0 0 24 24"><rect x="3" y="3" width="6" height="6" rx="1"/><rect x="15" y="3" width="6" height="6" rx="1"/><rect x="3" y="15" width="6" height="6" rx="1"/><rect x="15" y="15" width="6" height="6" rx="1"/></svg>` },
    { id: "openremote.clipboard", label: "Clipboard", svg: `<svg viewBox="0 0 24 24"><rect x="5" y="4" width="14" height="17" rx="2"/><path d="M9 2h6v4H9z"/></svg>` },
    { id: "openremote.monitor", label: "Status", svg: `<svg viewBox="0 0 24 24"><polyline points="22 12 18 12 15 21 9 3 6 12 2 12"/></svg>` }
  ];

  function renderNav() {
    const nav = $("quickNav");
    const drawerList = $("drawerList");
    nav.innerHTML = "";
    drawerList.innerHTML = "";

    const chosen = favoriteNavIds
      .map((id) => NAV_CATALOG.find((t) => t.id === id))
      .filter(Boolean)
      .slice(0, 5);
    const primaryTabs = chosen.length ? chosen : NAV_CATALOG.slice(0, 5);

    for (const tab of primaryTabs) {
      const b = document.createElement("button");
      b.className = "nav-tab";
      b.dataset.rid = tab.id;
      b.innerHTML = `<span class="ico">${tab.svg}</span><span>${tab.label}</span>`;
      b.onclick = () => selectRemote(tab.id);
      nav.appendChild(b);
    }

    const kbDrawerItem = document.createElement("button");
    kbDrawerItem.className = "drawer-item";
    kbDrawerItem.dataset.rid = "openremote.keyboard";
    kbDrawerItem.innerHTML = `<div class="d-name">Full PC Keyboard &amp; Numpad</div><div class="d-desc">ANSI layout, sticky Ctrl/Shift/Alt/Win, numpad, and shortcuts.</div>`;
    kbDrawerItem.onclick = () => { selectRemote("openremote.keyboard"); $("drawer").classList.add("hidden"); };
    drawerList.appendChild(kbDrawerItem);

    for (const r of remotes) {
      const item = document.createElement("button");
      item.className = "drawer-item";
      item.dataset.rid = r.id;
      item.innerHTML = `<div class="d-name">${escapeHtml(r.name)}</div><div class="d-desc">${escapeHtml(r.description)}</div>`;
      item.onclick = () => {
        selectRemote(r.id);
        $("drawer").classList.add("hidden");
      };
      drawerList.appendChild(item);
    }
  }

  function selectRemote(id) {
    const prevId = activeRemoteId;
    activeRemoteId = id;
    localStorage.setItem("openremote_active_remote", id);
    const remote = remotes.find((r) => r.id === id);

    const navOrder = Array.from(document.querySelectorAll(".nav-tab")).map((el) => el.dataset.rid);
    const prevIdx = navOrder.indexOf(prevId);
    const nextIdx = navOrder.indexOf(id);
    const dirClass = prevId && prevId !== id && prevIdx !== -1 && nextIdx !== -1
      ? (nextIdx > prevIdx ? "slide-from-right" : "slide-from-left")
      : "";

    document.querySelectorAll(".view").forEach((v) => {
      v.classList.remove("active", "slide-from-right", "slide-from-left");
    });
    const builtInView = document.querySelector(`.view[data-remote="${CSS.escape(id)}"]`);
    const targetView = builtInView || (remote ? $("customRemoteView") : null);
    if (targetView) {
      if (!builtInView && remote) renderCustomRemote(remote);
      // Force reflow so re-selecting a view cleanly replays its entrance animation
      void targetView.offsetWidth;
      if (dirClass) targetView.classList.add(dirClass);
      targetView.classList.add("active");
    }

    document.querySelectorAll(".nav-tab, .drawer-item").forEach((el) => {
      el.classList.toggle("active", el.dataset.rid === id);
    });

    const stage = document.querySelector(".stage");
    if (stage) stage.scrollTop = 0;

    if (id !== "openremote.power") stopLiveScreen();
    if (typeof activeDragEnd === "function") activeDragEnd();
    if (id === "openremote.windows") refreshWindows();
    if (id === "openremote.monitor") refreshRunningApps();
    if (id === "openremote.launcher") {
      if (!installedAppsLoaded) loadInstalledApps(false);
      if (!$("fsList").children.length) browseFs("");
    }
  }

  function renderCustomRemote(remote) {
    $("customRemoteTitle").textContent = remote.name;
    $("customRemoteDesc").textContent = remote.description || "";
    const grid = $("customButtonsGrid");
    grid.innerHTML = "";
    for (const ctrl of remote.controls || []) {
      const btn = document.createElement("button");
      btn.className = "btn lg";
      if (ctrl.color) btn.style.borderColor = ctrl.color;
      btn.textContent = ctrl.label;
      btn.onclick = () => sendAction(remote.id, ctrl.action);
      grid.appendChild(btn);
    }
  }

  function renderPinnedApps() {
    const grid = $("pinnedAppsGrid");
    grid.innerHTML = "";
    for (const app of pinnedApps) {
      const btn = document.createElement("button");
      btn.className = "btn";
      btn.textContent = app.name;
      btn.onclick = () => sendAction("openremote.launcher", "launcher.run", { appId: app.id });
      grid.appendChild(btn);
    }
  }

  async function loadInstalledApps(forceRefresh = false) {
    try {
      const res = await api(`/api/apps/installed${forceRefresh ? "?refresh=true" : ""}`);
      if (res && Array.isArray(res.apps)) {
        installedAppsLoaded = true;
        installedApps = res.apps;
        renderInstalledApps($("appSearchInput")?.value || "");
      }
    } catch {}
  }

  function renderInstalledApps(filter = "") {
    const list = $("installedAppsList");
    if (!list) return;
    const q = filter.trim().toLowerCase();
    const filtered = q
      ? installedApps.filter((a) => a.name.toLowerCase().includes(q) || (a.category || "").toLowerCase().includes(q))
      : installedApps;

    if (!filtered.length) {
      list.innerHTML = `<div class="small muted-text">No matching apps found.</div>`;
      return;
    }

    list.innerHTML = "";
    for (const app of filtered) {
      const tile = document.createElement("button");
      tile.className = "app-tile";
      tile.innerHTML = `<span class="a-name">${escapeHtml(app.name)}</span><span class="a-cat">${escapeHtml(app.category || "App")}</span>`;
      tile.onclick = () => sendAction("openremote.launcher", "launcher.run_installed", { id: app.id });
      list.appendChild(tile);
    }
  }

  async function refreshWindows() {
    const res = await api("/api/action", {
      method: "POST",
      body: JSON.stringify({ remoteId: "openremote.windows", action: "windows.list" })
    });
    if (res && Array.isArray(res.data)) renderWindows(res.data);
  }

  function renderWindows(list) {
    const container = $("windowsList");
    container.innerHTML = "";
    if (!list || !list.length) {
      container.innerHTML = `<div class="small muted-text">No open windows found.</div>`;
      return;
    }
    for (const w of list) {
      const row = document.createElement("div");
      row.className = "list-item";
      row.innerHTML = `
        <div class="list-item-main">
          <div class="list-item-title">${w.isForeground ? "● " : ""}${escapeHtml(w.title)}</div>
          <div class="list-item-sub">${escapeHtml(w.processName)} (PID ${w.processId})</div>
        </div>
        <div class="list-item-actions">
          <button class="btn sm primary">Focus</button>
          <button class="btn sm">Min</button>
          <button class="btn sm danger">&times;</button>
        </div>`;
      const [focusBtn, minBtn, closeBtn] = row.querySelectorAll("button");
      focusBtn.onclick = () => sendAction("openremote.windows", "windows.focus", { handle: w.handle });
      minBtn.onclick = () => sendAction("openremote.windows", "windows.minimize", { handle: w.handle });
      closeBtn.onclick = () => {
        if (!closeBtn.dataset.armed) {
          closeBtn.dataset.armed = "1";
          closeBtn.textContent = "?";
          closeBtn.title = "Tap again to close window";
          setTimeout(() => { delete closeBtn.dataset.armed; closeBtn.innerHTML = "&times;"; closeBtn.title = "Close window"; }, 3000);
          return;
        }
        delete closeBtn.dataset.armed;
        sendAction("openremote.windows", "windows.close", { handle: w.handle });
      };
      container.appendChild(row);
    }
  }

  function formatBytes(bytes) {
    const b = Number(bytes || 0);
    if (b <= 0) return "";
    if (b < 1024) return `${b} B`;
    if (b < 1024 * 1024) return `${(b / 1024).toFixed(1)} KB`;
    if (b < 1024 * 1024 * 1024) return `${(b / (1024 * 1024)).toFixed(1)} MB`;
    return `${(b / (1024 * 1024 * 1024)).toFixed(2)} GB`;
  }

  async function browseFs(path) {
    const seq = ++fsReqSeq;
    const sort = $("fsSortSelect")?.value || "name";
    const q = $("fsSearchInput")?.value.trim() || "";
    const qs = `path=${encodeURIComponent(path || "")}&sort=${encodeURIComponent(sort)}${q ? `&q=${encodeURIComponent(q)}` : ""}`;
    const res = await api(`/api/fs/list?${qs}`);
    if (seq !== fsReqSeq) return; // Ignore stale out-of-order response
    if (!res || !res.ok) { if (!res?.unauthorized) showToast(res?.message || "Error"); return; }
    currentFsPath = res.current || "";
    fsParentPath = res.parent || "";
    $("fsPath").textContent = currentFsPath || "Drives";
    if ($("btnFsCopyPath")) $("btnFsCopyPath").classList.toggle("hidden", !currentFsPath);
    if ($("btnFsUp")) $("btnFsUp").disabled = !currentFsPath;

    // Build quick folder shortcuts only once to prevent flicker on every search/folder change
    const scEl = $("fsShortcuts");
    if (scEl && !fsShortcutsRendered && Array.isArray(res.shortcuts)) {
      fsShortcutsRendered = true;
      scEl.innerHTML = "";
      for (const s of res.shortcuts) {
        const b = document.createElement("button");
        b.className = "btn xs";
        b.textContent = s.name;
        b.onclick = () => browseFs(s.fullPath);
        scEl.appendChild(b);
      }
    }

    const list = $("fsList");
    list.innerHTML = "";
    const entries = res.entries || [];
    if (!entries.length) {
      list.innerHTML = `<div class="small muted-text">Empty folder or no match.</div>`;
      return;
    }

    for (const e of entries) {
      const row = document.createElement("div");
      row.className = "list-item";
      const metaParts = [];
      if (!currentFsPath && e.freeSpace != null) {
        metaParts.push(`${formatBytes(e.freeSpace)} free of ${formatBytes(e.size)}`);
      } else {
        if (!e.isDir && e.size > 0) metaParts.push(formatBytes(e.size));
        if (e.lastModified) metaParts.push(e.lastModified);
      }
      const isDriveRoot = !currentFsPath;
      const openSvg = e.isDir
        ? `<svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M22 19a2 2 0 0 1-2 2H4a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2h5l2 3h9a2 2 0 0 1 2 2z"/></svg>`
        : `<svg viewBox="0 0 24 24" width="14" height="14" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M18 13v6a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h6"/><polyline points="15 3 21 3 21 9"/><line x1="10" y1="14" x2="21" y2="3"/></svg>`;
      const renSvg = `<svg viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><path d="M12 20h9"/><path d="M16.5 3.5a2.12 2.12 0 0 1 3 3L7 19l-4 1 1-4 12.5-12.5z"/></svg>`;
      const delSvg = `<svg viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round"><polyline points="3 6 5 6 21 6"/><path d="M19 6l-1 14a2 2 0 0 1-2 2H8a2 2 0 0 1-2-2L5 6"/><path d="M10 11v6M14 11v6"/><path d="M9 6V4a1 1 0 0 1 1-1h4a1 1 0 0 1 1 1v2"/></svg>`;
      row.innerHTML = `
        <div class="list-item-main" style="cursor:pointer">
          <div class="list-item-title">${e.isDir ? "📁 " : "📄 "}${escapeHtml(e.name)}</div>
          ${metaParts.length ? `<div class="list-item-sub">${escapeHtml(metaParts.join(" • "))}</div>` : ""}
        </div>
        <div class="fs-row-actions">
          <button class="btn icon-sm ${e.isDir ? "" : "primary"} fs-open" title="${e.isDir ? "Open folder" : "Launch on PC"}" aria-label="${e.isDir ? "Open folder" : "Launch on PC"}">${openSvg}</button>
          ${isDriveRoot ? "" : `<button class="btn icon-sm fs-ren" title="Rename" aria-label="Rename">${renSvg}</button><button class="btn icon-sm danger fs-del" title="Delete (click twice to confirm)" aria-label="Delete">${delSvg}</button>`}
        </div>`;

      const openFn = () => {
        if (e.isDir) browseFs(e.fullPath);
        else sendAction("openremote.launcher", "launcher.open", { target: e.fullPath });
      };
      row.querySelector(".list-item-main").onclick = openFn;
      row.querySelector(".fs-open").onclick = openFn;

      const renBtn = row.querySelector(".fs-ren");
      if (renBtn) {
        renBtn.onclick = async () => {
          const next = await showInputPrompt({ title: "Rename Item", value: e.name, placeholder: "New name" });
          if (!next || next === e.name) return;
          const r = await api("/api/fs/rename", {
            method: "POST",
            body: JSON.stringify({ path: e.fullPath, newName: next })
          });
          if (r && r.ok) { showToast("Renamed"); browseFs(currentFsPath); }
          else if (!r?.unauthorized) showToast(r?.message || "Rename failed");
        };
      }

      const delBtn = row.querySelector(".fs-del");
      if (delBtn) {
        const delIconHtml = delBtn.innerHTML;
        delBtn.onclick = async () => {
          if (!delBtn.dataset.armed) {
            delBtn.dataset.armed = "1";
            delBtn.textContent = "?";
            delBtn.title = "Click again to confirm delete";
            setTimeout(() => {
              delete delBtn.dataset.armed;
              delBtn.innerHTML = delIconHtml;
              delBtn.title = "Delete (click twice to confirm)";
            }, 3000);
            return;
          }
          const r = await api(`/api/fs/item?path=${encodeURIComponent(e.fullPath)}`, { method: "DELETE" });
          if (r && r.ok) { showToast("Deleted"); browseFs(currentFsPath); }
          else showToast(r?.message || "Delete failed");
        };
      }
      list.appendChild(row);
    }
  }

  // Full Laptop-Style Precision Touchpad (1 & 2 finger gestures — NO 3-finger swipe so phone screenshot never triggers):
  // 1-finger move/tap/double-tap, tap-and-hold drag, 2-finger scroll/right-tap/pinch-zoom
  function setupTouchpad() {
    const pad = $("touchpad");
    const padShell = $("laptopPad");
    const dragBadge = $("dragIndicator");
    const btnPcMode = $("btnPcMode");
    const touchpadHint = $("touchpadHint");
    const pcModeHint = $("pcModeHint");
    const pts = new Map();
    const heldMouseButtons = new Set();
    let isPcLocked = false;
    let startTime = 0;
    let movedDist = 0;
    let maxTouches = 0;
    let lastSingle = null;
    let lastTwo = null;
    let lastPinchDist = null;
    let pinchAccum = 0;
    let twoFingerMode = null; // null | "scroll" | "pinch"
    let twoStartDist = 0;
    let twoMovedScroll = 0;
    let lastTapTime = 0;
    let holdTimer = null;
    let isDragging = false;
    let pendingDx = 0;
    let pendingDy = 0;
    let pendingScrollX = 0;
    let pendingScrollY = 0;
    let rafId = 0;

    function flushPointer() {
      rafId = 0;
      if (Math.abs(pendingDx) > 0.08 || Math.abs(pendingDy) > 0.08) {
        sendWs({ type: "move", dx: pendingDx, dy: pendingDy });
        pendingDx = 0;
        pendingDy = 0;
      }
      if (Math.abs(pendingScrollY) >= 1 || Math.abs(pendingScrollX) >= 1) {
        sendWs({ type: "scroll", dx: Math.round(pendingScrollX), dy: Math.round(pendingScrollY) });
        pendingScrollX = 0;
        pendingScrollY = 0;
      }
    }

    function scheduleFlush() {
      if (!rafId) rafId = requestAnimationFrame(flushPointer);
    }

    function avgPoint() {
      const arr = [...pts.values()];
      return {
        x: arr.reduce((s, p) => s + p.x, 0) / arr.length,
        y: arr.reduce((s, p) => s + p.y, 0) / arr.length
      };
    }

    function pinchDistance() {
      const arr = [...pts.values()];
      if (arr.length < 2) return 0;
      return Math.hypot(arr[0].x - arr[1].x, arr[0].y - arr[1].y);
    }

    function clearHoldTimer() {
      if (holdTimer) { clearTimeout(holdTimer); holdTimer = null; }
    }

    function buttonNameFromEvent(e) {
      if (e.button === 1) return "middle";
      if (e.button === 2) return "right";
      return "left";
    }

    function releaseHeldMouseButtons() {
      for (const btn of heldMouseButtons) {
        sendWs({ type: "mouseup", button: btn });
      }
      heldMouseButtons.clear();
    }

    function setPcLockUi(locked) {
      isPcLocked = locked;
      padShell.classList.toggle("pc-locked", locked);
      if (btnPcMode) {
        btnPcMode.classList.toggle("active", locked);
        btnPcMode.textContent = locked ? "Exit (Esc)" : "PC Mode";
      }
      if (touchpadHint) touchpadHint.classList.toggle("hidden", locked);
      if (pcModeHint) pcModeHint.classList.toggle("hidden", !locked);
      if (!locked) {
        releaseHeldMouseButtons();
        endDrag();
      }
    }

    if (btnPcMode && pad.requestPointerLock) {
      btnPcMode.addEventListener("click", (e) => {
        e.stopPropagation();
        if (document.pointerLockElement === pad) {
          document.exitPointerLock?.();
        } else {
          try {
            const p = pad.requestPointerLock();
            if (p && typeof p.catch === "function") {
              p.catch(() => showToast("Could not lock pointer — try clicking PC Mode again."));
            }
          } catch {
            showToast("Pointer Lock is not supported in this browser.");
          }
        }
      });
    }

    document.addEventListener("pointerlockchange", () => {
      setPcLockUi(document.pointerLockElement === pad);
    });
    document.addEventListener("pointerlockerror", () => {
      setPcLockUi(false);
      showToast("Pointer Lock unavailable in this browser context.");
    });

    function endDrag() {
      if (!isDragging) return;
      isDragging = false;
      padShell.classList.remove("dragging");
      dragBadge.classList.add("hidden");
      sendWs({ type: "mouseup", button: "left" });
    }
    activeDragEnd = () => {
      endDrag();
      releaseHeldMouseButtons();
      if (document.pointerLockElement === pad) document.exitPointerLock?.();
    };
    window.addEventListener("blur", activeDragEnd);

    pad.addEventListener("contextmenu", (e) => {
      e.preventDefault();
    });

    // Smooth mouse-wheel / laptop 2-finger scroll support (PC browsers only; touch uses 2-finger gesture)
    pad.addEventListener("wheel", (e) => {
      e.preventDefault();
      if (Math.abs(e.deltaY) > 0.2 || Math.abs(e.deltaX) > 0.2) {
        pendingScrollY -= e.deltaY * 1.1;
        pendingScrollX += e.deltaX * 1.1;
        scheduleFlush();
      }
    }, { passive: false });

    pad.addEventListener("pointerdown", (e) => {
      if (e.target.closest("#btnPadHelp, #btnPcMode")) return;

      if (isPcLocked) {
        e.preventDefault();
        const btn = buttonNameFromEvent(e);
        heldMouseButtons.add(btn);
        sendWs({ type: "mousedown", button: btn }) || sendAction("openremote.input", "input.click", { button: btn });
        return;
      }

      pad.setPointerCapture(e.pointerId);
      pts.set(e.pointerId, { x: e.clientX, y: e.clientY });
      maxTouches = Math.max(maxTouches, pts.size);

      if (pts.size === 1) {
        startTime = performance.now();
        movedDist = 0;
        lastSingle = { x: e.clientX, y: e.clientY };
        clearHoldTimer();
        // Keep 280ms touch-hold drag ONLY for touch/pen so PC mouse clicks never get stuck dragging
        if (e.pointerType !== "mouse") {
          holdTimer = setTimeout(() => {
            if (pts.size === 1 && movedDist < 10 && maxTouches === 1) {
              isDragging = true;
              haptic(14);
              padShell.classList.add("dragging");
              dragBadge.classList.remove("hidden");
              sendWs({ type: "mousedown", button: "left" });
            }
          }, 280);
        }
      } else {
        clearHoldTimer();
        if (pts.size === 2) {
          lastTwo = avgPoint();
          lastPinchDist = pinchDistance();
          twoStartDist = lastPinchDist;
          twoMovedScroll = 0;
          twoFingerMode = null;
          pinchAccum = 0;
        }
      }
    });

    pad.addEventListener("pointermove", (e) => {
      if (isPcLocked) {
        const dx = e.movementX || 0;
        const dy = e.movementY || 0;
        const step = Math.hypot(dx, dy);
        if (step > 0.08) {
          const accel = Math.min(2.15, 0.92 + step * 0.032) * localSpeed;
          pendingDx += dx * accel;
          pendingDy += dy * accel;
          scheduleFlush();
        }
        return;
      }

      if (!pts.has(e.pointerId)) return;
      pts.set(e.pointerId, { x: e.clientX, y: e.clientY });

      if (pts.size === 1 && lastSingle) {
        const dx = e.clientX - lastSingle.x;
        const dy = e.clientY - lastSingle.y;
        lastSingle = { x: e.clientX, y: e.clientY };
        const step = Math.hypot(dx, dy);
        movedDist += step;
        if (movedDist > 9 && !isDragging) clearHoldTimer();
        if (step > 0.08) {
          const accel = Math.min(2.15, 0.92 + step * 0.032) * localSpeed;
          pendingDx += dx * accel;
          pendingDy += dy * accel;
          scheduleFlush();
        }
      } else if (pts.size >= 2) {
        const avg = avgPoint();
        const dist = pinchDistance();
        const distDelta = Math.abs(dist - twoStartDist);
        if (lastTwo !== null) {
          const dx = avg.x - lastTwo.x;
          const dy = avg.y - lastTwo.y;
          const stepMove = Math.hypot(dx, dy);
          twoMovedScroll += stepMove;

          // Lock gesture mode once initial motion clearly indicates scroll vs pinch
          if (!twoFingerMode) {
            if (distDelta > 18 && distDelta > twoMovedScroll * 1.15) twoFingerMode = "pinch";
            else if (twoMovedScroll > 14) twoFingerMode = "scroll";
          }

          if (twoFingerMode === "pinch" && lastPinchDist !== null && Math.abs(dist - lastPinchDist) > 1.5) {
            pinchAccum += (dist - lastPinchDist);
            if (Math.abs(pinchAccum) > 26) {
              sendWs({ type: "combo", keys: ["ctrl", pinchAccum > 0 ? "=" : "-"] });
              pinchAccum = 0;
              movedDist += 20;
            }
          } else if (twoFingerMode !== "pinch" && (Math.abs(dy) > 0.5 || Math.abs(dx) > 0.5)) {
            pendingScrollY += dy * 5.2;
            pendingScrollX -= dx * 4.2;
            movedDist += stepMove;
            scheduleFlush();
          }
        }
        lastPinchDist = dist;
        lastTwo = avg;
      }
    });

    const onUp = (e) => {
      if (isPcLocked) {
        e.preventDefault();
        const btn = buttonNameFromEvent(e);
        if (heldMouseButtons.has(btn)) {
          heldMouseButtons.delete(btn);
          sendWs({ type: "mouseup", button: btn });
        }
        return;
      }

      if (!pts.has(e.pointerId)) return;
      pts.delete(e.pointerId);
      if (pts.size === 0) {
        clearHoldTimer();
        if (rafId) { cancelAnimationFrame(rafId); flushPointer(); }
        if (isDragging) {
          endDrag();
        } else {
          const dt = performance.now() - startTime;
          if (dt < 260 && movedDist < 10) {
            haptic();
            if (maxTouches >= 2) {
              sendWs({ type: "click", button: "right" }) || sendAction("openremote.input", "input.click", { button: "right" });
            } else {
              const now = performance.now();
              if (now - lastTapTime < 280) {
                sendWs({ type: "dblclick", button: "left" }) || sendAction("openremote.input", "input.dblclick", { button: "left" });
                lastTapTime = 0;
              } else {
                sendWs({ type: "click", button: "left" }) || sendAction("openremote.input", "input.click", { button: "left" });
                lastTapTime = now;
              }
            }
          }
        }
        maxTouches = 0;
        lastSingle = null;
        lastTwo = null;
        lastPinchDist = null;
        twoFingerMode = null;
        twoStartDist = 0;
        twoMovedScroll = 0;
        pinchAccum = 0;
      }
    };
    pad.addEventListener("pointerup", onUp);
    pad.addEventListener("pointercancel", onUp);
  }

  // Event Bindings
  $("authForm").onsubmit = async (e) => {
    e.preventDefault();
    $("authError").classList.add("hidden");
    const username = $("authUser").value.trim();
    const secret = $("authSecret").value;
    const deviceLabel = $("authDeviceLabel").value.trim() || detectDefaultDeviceLabel();
    const rememberDevice = $("authRemember").checked;
    localStorage.setItem("openremote_device_label", deviceLabel);

    const resp = await fetch("/api/auth/login", {
      method: "POST",
      credentials: "same-origin",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ username, secret, deviceLabel, rememberDevice })
    });
    const res = await resp.json().catch(() => ({}));
    if (!resp.ok || !res.ok) {
      $("authError").textContent = res.message || "Pairing failed";
      $("authError").classList.remove("hidden");
      return;
    }
    $("authSecret").value = "";
    token = res.token;
    if (rememberDevice) localStorage.setItem("openremote_token", token);
    else localStorage.removeItem("openremote_token");
    currentDeviceLabel = res.deviceLabel || deviceLabel;
    $("drawerDeviceInfo").textContent = `Paired as: ${currentDeviceLabel}`;
    showToast("Device paired!");
    await loadRemotesAndConnect();
  };

  $("btnLogout").onclick = async () => {
    try {
      await fetch("/api/auth/logout", {
        method: "POST",
        credentials: "same-origin",
        headers: token ? { Authorization: "Bearer " + token } : {}
      });
    } catch {}
    token = "";
    localStorage.removeItem("openremote_token");
    closeWsCleanly();
    $("drawer").classList.add("hidden");
    boot();
  };

  $("menuBtn").onclick = () => $("drawer").classList.remove("hidden");
  $("closeDrawer").onclick = () => $("drawer").classList.add("hidden");
  $("drawer").onclick = (e) => { if (e.target === $("drawer")) $("drawer").classList.add("hidden"); };
  $("btnOpenFullKeys").onclick = () => selectRemote("openremote.keyboard");

  // Pointer speed slider (per-device, saved locally)
  $("speedSlider").value = String(localSpeed);
  $("speedLabel").textContent = `${localSpeed.toFixed(1)}×`;
  $("speedSlider").oninput = (e) => {
    localSpeed = Number(e.target.value);
    $("speedLabel").textContent = `${localSpeed.toFixed(1)}×`;
    localStorage.setItem("openremote_speed", String(localSpeed));
  };

  // Touchpad help guide modal
  $("btnPadHelp").onclick = (e) => {
    e.stopPropagation();
    $("padHelpModal").classList.remove("hidden");
  };
  $("closePadHelp").onclick = () => $("padHelpModal").classList.add("hidden");
  $("padHelpModal").onclick = (e) => { if (e.target === $("padHelpModal")) $("padHelpModal").classList.add("hidden"); };

  // Lower buttons & live typing guide modal
  if ($("btnKeysHelp")) {
    $("btnKeysHelp").onclick = () => $("keysHelpModal").classList.remove("hidden");
  }
  if ($("closeKeysHelp")) $("closeKeysHelp").onclick = () => $("keysHelpModal").classList.add("hidden");
  if ($("keysHelpModal")) $("keysHelpModal").onclick = (e) => { if (e.target === $("keysHelpModal")) $("keysHelpModal").classList.add("hidden"); };

  // Prevent clicked buttons from staying visually highlighted/focused after pointer release
  document.addEventListener("pointerup", (e) => {
    const btn = e.target && e.target.closest ? e.target.closest("button") : null;
    if (btn && !btn.matches(":focus-within input")) {
      setTimeout(() => { try { btn.blur(); } catch {} }, 0);
    }
  }, true);

  // Mouse buttons
  $("btnLeftClick").onclick = () => { haptic(); sendWs({ type: "click", button: "left" }) || sendAction("openremote.input", "input.click", { button: "left" }); };
  $("btnMiddleClick").onclick = () => { haptic(); sendWs({ type: "click", button: "middle" }) || sendAction("openremote.input", "input.click", { button: "middle" }); };
  $("btnRightClick").onclick = () => { haptic(); sendWs({ type: "click", button: "right" }) || sendAction("openremote.input", "input.click", { button: "right" }); };

  // Keyboard tabs
  document.querySelectorAll(".seg-btn").forEach((btn) => {
    btn.onclick = () => {
      document.querySelectorAll(".seg-btn").forEach((b) => b.classList.remove("active"));
      document.querySelectorAll(".kb-panel").forEach((p) => p.classList.remove("active"));
      btn.classList.add("active");
      $("kbtab-" + btn.dataset.kbtab).classList.add("active");
    };
  });

  // Modifier keys:
  //   - Tap once = Select/Latch (1) for next key; Tap again = Deselect (0). NEVER locks on double-tap!
  //   - Long-press (450ms) = Hold/Lock (2, marked with *) until tapped again.
  document.querySelectorAll(".mod-btn").forEach((btn) => {
    const m = btn.dataset.mod;
    let holdTid = null;
    let longFired = false;

    const startHold = () => {
      longFired = false;
      clearTimeout(holdTid);
      holdTid = setTimeout(() => {
        longFired = true;
        mods[m] = mods[m] === 2 ? 0 : 2;
        haptic(18);
        renderModifiers();
        showToast(mods[m] === 2 ? `${m.toUpperCase()} held (tap to release)` : `${m.toUpperCase()} released`);
      }, 450);
    };

    const endHold = (e) => {
      if (holdTid) { clearTimeout(holdTid); holdTid = null; }
      if (!longFired) {
        // Simple tap: Off -> Selected (1), Selected or Held -> Off (0)
        mods[m] = mods[m] > 0 ? 0 : 1;
        haptic();
        renderModifiers();
      }
      e.preventDefault();
    };

    const cancelHold = () => {
      if (holdTid) { clearTimeout(holdTid); holdTid = null; }
    };

    btn.addEventListener("pointerdown", startHold);
    btn.addEventListener("pointerup", endHold);
    btn.addEventListener("pointercancel", cancelHold);
    btn.addEventListener("pointerleave", cancelHold);
    btn.addEventListener("contextmenu", (e) => e.preventDefault());
  });
  // Smart Win key:
  //   - Single tap when off = opens Start Menu immediately
  //   - Single tap when selected/held = deselects Win
  //   - Long-press (450ms) = holds Win+ (2) for combos like Win+Shift+S until released/used
  document.querySelectorAll("[data-win-key]").forEach((btn) => {
    let holdTid = null;
    let longFired = false;

    const startHold = () => {
      longFired = false;
      clearTimeout(holdTid);
      holdTid = setTimeout(() => {
        longFired = true;
        mods.win = mods.win === 2 ? 0 : 2;
        haptic(18);
        renderModifiers();
        showToast(mods.win === 2 ? "Win+ held (tap Win to release)" : "Win+ released");
      }, 450);
    };

    const endHold = (e) => {
      if (holdTid) { clearTimeout(holdTid); holdTid = null; }
      if (!longFired) {
        if (mods.win > 0) {
          mods.win = 0;
          renderModifiers();
        } else {
          sendKeyWithMods("win");
        }
      }
      e.preventDefault();
    };

    const cancelHold = () => {
      if (holdTid) { clearTimeout(holdTid); holdTid = null; }
    };

    btn.addEventListener("pointerdown", startHold);
    btn.addEventListener("pointerup", endHold);
    btn.addEventListener("pointercancel", cancelHold);
    btn.addEventListener("pointerleave", cancelHold);
    btn.addEventListener("contextmenu", (e) => e.preventDefault());
  });

  if ($("btnRefreshApps")) {
    $("btnRefreshApps").onclick = () => { refreshRunningApps(); showToast("Updated"); };
  }
  if ($("btnClearMods")) {
    $("btnClearMods").onclick = () => {
      mods.ctrl = mods.shift = mods.alt = mods.win = 0;
      renderModifiers();
    };
  }
  if ($("modIndicator")) {
    $("modIndicator").onclick = () => {
      mods.ctrl = mods.shift = mods.alt = mods.win = 0;
      renderModifiers();
      showToast("Held keys cleared");
    };
  }
  if ($("appSearchInput")) {
    $("appSearchInput").addEventListener("input", (e) => {
      if ($("btnClearAppSearch")) $("btnClearAppSearch").classList.toggle("hidden", !e.target.value);
      renderInstalledApps(e.target.value);
    });
  }
  if ($("btnClearAppSearch")) {
    $("btnClearAppSearch").onclick = () => {
      $("appSearchInput").value = "";
      $("btnClearAppSearch").classList.add("hidden");
      renderInstalledApps("");
      $("appSearchInput").focus();
    };
  }
  if ($("btnRefreshInstalled")) {
    $("btnRefreshInstalled").onclick = () => { loadInstalledApps(true); showToast("Refreshing apps..."); };
  }

  // Typing bar + Live Typing Mode (supports autocorrect, paste, and IME via common-prefix diff)
  $("btnLiveType").onclick = () => {
    liveTypeEnabled = !liveTypeEnabled;
    $("btnLiveType").classList.toggle("active", liveTypeEnabled);
    lastLiveValue = $("kbInput").value;
    showToast(liveTypeEnabled ? "Live typing ON" : "Live typing OFF");
  };
  let isComposing = false;
  const flushLiveDiff = () => {
    if (!liveTypeEnabled || isComposing) return;
    const cur = $("kbInput").value;
    if (cur === lastLiveValue) return;
    let prefix = 0;
    const minLen = Math.min(cur.length, lastLiveValue.length);
    while (prefix < minLen && cur[prefix] === lastLiveValue[prefix]) prefix++;
    const toDelete = lastLiveValue.length - prefix;
    const toAdd = cur.slice(prefix);
    for (let i = 0; i < toDelete; i++) sendWs({ type: "key", key: "backspace" });
    if (toAdd) sendWs({ type: "text", text: toAdd });
    lastLiveValue = cur;
  };
  $("kbInput").addEventListener("compositionstart", () => { isComposing = true; });
  $("kbInput").addEventListener("compositionend", () => { isComposing = false; flushLiveDiff(); });
  $("kbInput").addEventListener("input", flushLiveDiff);
  $("btnSendText").onclick = () => {
    const val = $("kbInput").value;
    haptic();
    if (liveTypeEnabled) {
      flushLiveDiff();
      sendWs({ type: "key", key: "enter" }) || sendAction("openremote.input", "input.key", { key: "enter" });
    } else {
      if (!val) return;
      sendWs({ type: "text", text: val }) || sendAction("openremote.input", "input.text", { text: val });
    }
    $("kbInput").value = "";
    lastLiveValue = "";
  };
  $("kbInput").addEventListener("keydown", (e) => {
    if (e.key === "Enter") { e.preventDefault(); $("btnSendText").click(); }
    if (liveTypeEnabled && e.key === "Backspace" && $("kbInput").value === "") {
      sendWs({ type: "key", key: "backspace" });
    }
  });

  document.querySelectorAll("[data-key]").forEach((btn) => {
    btn.onclick = () => sendKeyWithMods(btn.dataset.key);
  });
  document.querySelectorAll("[data-combo]").forEach((btn) => {
    btn.onclick = () => {
      const keys = btn.dataset.combo.split(",");
      haptic();
      sendWs({ type: "combo", keys }) || sendAction("openremote.input", "input.combo", { keys });
    };
  });
  document.querySelectorAll("[data-action]").forEach((btn) => {
    btn.onclick = () => {
      if (btn.dataset.confirm) {
        if (!btn.dataset.armed) {
          btn.dataset.armed = "1";
          btn._origText = btn.textContent;
          btn.textContent = "Tap again to confirm";
          clearTimeout(btn._armTid);
          btn._armTid = setTimeout(() => {
            delete btn.dataset.armed;
            btn.textContent = btn._origText || btn.textContent;
          }, 3500);
          return;
        }
        clearTimeout(btn._armTid);
        delete btn.dataset.armed;
        btn.textContent = btn._origText || btn.textContent;
      }
      sendAction(btn.dataset.rid, btn.dataset.action);
    };
  });

  $("volSlider").addEventListener("input", (e) => {
    const v = Number(e.target.value);
    paintSliderTrack(e.target, v);
    $("volLabel").textContent = `${v}%`;
    clearTimeout(volDebounce);
    volDebounce = setTimeout(() => sendAction("openremote.media", "media.volume", { value: v }), 45);
  });
  $("btnVolDown").onclick = () => sendAction("openremote.media", "media.voldown");
  $("btnVolUp").onclick = () => sendAction("openremote.media", "media.volup");
  $("btnMute").onclick = () => sendAction("openremote.media", "media.mute");

  function clampScreenPan(container) {
    if (!container || screenZoom <= 1.01) {
      screenPanX = 0;
      screenPanY = 0;
      return;
    }
    const maxX = (container.clientWidth * (screenZoom - 1)) / 2;
    const maxY = (container.clientHeight * (screenZoom - 1)) / 2;
    screenPanX = Math.max(-maxX, Math.min(maxX, screenPanX));
    screenPanY = Math.max(-maxY, Math.min(maxY, screenPanY));
  }

  function applyScreenTransform() {
    const pctText = `${Math.round(screenZoom * 100)}%`;
    if ($("screenZoomLabel")) $("screenZoomLabel").textContent = pctText;
    if ($("fullZoomLabel")) $("fullZoomLabel").textContent = pctText;

    const fullOpen = !$("screenFullModal").classList.contains("hidden");
    const activeContainer = fullOpen ? $("screenFullWrap") : $("screenWrap");
    clampScreenPan(activeContainer);

    const tf = `translate(${screenPanX.toFixed(1)}px, ${screenPanY.toFixed(1)}px) scale(${screenZoom})`;
    const inlineImg = $("screenWrap").querySelector("img");
    if (inlineImg) inlineImg.style.transform = tf;
    const fullImg = $("screenFullWrap").querySelector("img");
    if (fullImg) fullImg.style.transform = tf;
  }

  function applyScreenZoom(next) {
    // No artificial upper zoom limit — only keep minimum Fit (1.0x)
    screenZoom = Math.max(1.0, Math.round(next * 100) / 100);
    if (screenZoom <= 1.01) {
      screenPanX = 0;
      screenPanY = 0;
    }
    applyScreenTransform();
  }

  function renderScreenFrame() {
    if (!lastScreenUrl) return;
    const inlineWrap = $("screenWrap");
    let inlineImg = inlineWrap.querySelector("img");
    if (!inlineImg) {
      inlineWrap.innerHTML = `<img src="${lastScreenUrl}" alt="PC Screen" draggable="false" />`;
      inlineImg = inlineWrap.querySelector("img");
    } else {
      inlineImg.src = lastScreenUrl;
    }

    if (!$("screenFullModal").classList.contains("hidden")) {
      const fullWrap = $("screenFullWrap");
      let fullImg = fullWrap.querySelector("img");
      if (!fullImg) {
        fullWrap.innerHTML = `<img src="${lastScreenUrl}" alt="PC Screen" draggable="false" />`;
      } else {
        fullImg.src = lastScreenUrl;
      }
    }
    $("screenZoomBar").classList.remove("hidden");
    applyScreenTransform();
  }

  function getScreenQualityParams() {
    const mode = $("qualitySelect")?.value || "hd";
    // HD = Full crisp 1920px @ q=85; Fast = snappy 1280px @ q=68 for low-latency live view
    return mode === "fast" ? { w: 1280, q: 68 } : { w: 1920, q: 85 };
  }

  async function captureScreenFrame(silent = false) {
    if (screenBusy) return false;
    screenBusy = true;
    try {
      const mon = $("monitorSelect")?.value ?? "0";
      const { w, q } = getScreenQualityParams();
      const headers = token ? { Authorization: "Bearer " + token } : {};
      const resp = await fetch(`/api/screen.jpg?monitor=${encodeURIComponent(mon)}&w=${w}&q=${q}&t=${Date.now()}`, {
        headers,
        credentials: "same-origin",
        cache: "no-store"
      });
      if (resp.status === 401) {
        stopLiveScreen();
        await handleUnauthorized();
        return false;
      }
      if (!resp.ok) {
        if (!silent) showToast("Capture failed.");
        return false;
      }
      const blob = await resp.blob();
      const prevUrl = lastScreenUrl;
      lastScreenUrl = URL.createObjectURL(blob);
      renderScreenFrame();
      if (prevUrl) setTimeout(() => URL.revokeObjectURL(prevUrl), 250);

      screenFrameCount++;
      const nowMs = performance.now();
      if (!screenFpsWindowStart) screenFpsWindowStart = nowMs;
      const elapsed = (nowMs - screenFpsWindowStart) / 1000;
      if (elapsed >= 1.0) {
        screenCurrentFps = screenFrameCount / elapsed;
        screenFrameCount = 0;
        screenFpsWindowStart = nowMs;
      }

      const meta = $("screenMeta");
      if (meta) {
        const kb = Math.round(blob.size / 1024);
        meta.textContent = screenLiveActive
          ? `Live • ${screenCurrentFps > 0 ? screenCurrentFps.toFixed(1) + " fps • " : ""}${kb} KB`
          : `Updated ${new Date().toLocaleTimeString()} • ${kb} KB`;
        meta.classList.remove("hidden");
      }
      return true;
    } catch {
      if (!silent) showToast("Capture failed.");
      return false;
    } finally {
      screenBusy = false;
    }
  }

  async function runLiveLoop() {
    while (screenLiveActive) {
      if (document.hidden || activeRemoteId !== "openremote.power") {
        stopLiveScreen();
        break;
      }
      await captureScreenFrame(true);
      if (!screenLiveActive) break;
      const delay = ($("qualitySelect")?.value === "fast") ? 35 : 80;
      await new Promise((r) => setTimeout(r, delay));
    }
  }

  function stopLiveScreen() {
    screenLiveActive = false;
    mjpegActive = false;
    screenFrameCount = 0;
    screenFpsWindowStart = 0;
    screenCurrentFps = 0;
    if ($("btnLiveScreen")) $("btnLiveScreen").classList.remove("active");
    // Actively disconnect open MJPEG HTTP streams so switching tabs/stopping releases bandwidth immediately
    const inlineImg = $("screenWrap")?.querySelector("img");
    if (inlineImg && inlineImg.src && inlineImg.src.includes("/api/screen.mjpg")) {
      inlineImg.src = lastScreenUrl || "";
    }
    const fullImg = $("screenFullWrap")?.querySelector("img");
    if (fullImg && fullImg.src && fullImg.src.includes("/api/screen.mjpg")) {
      fullImg.src = lastScreenUrl || "";
    }
  }

  function startMjpegStream() {
    const mon = $("monitorSelect")?.value ?? "0";
    const { w, q } = getScreenQualityParams();
    const url = `/api/screen.mjpg?monitor=${encodeURIComponent(mon)}&w=${w}&q=${q}&t=${Date.now()}`;
    mjpegActive = true;
    screenLiveActive = true;
    $("btnLiveScreen").classList.add("active");
    $("screenZoomBar").classList.remove("hidden");

    const inlineWrap = $("screenWrap");
    inlineWrap.innerHTML = `<img src="${url}" alt="PC Screen" draggable="false" />`;
    const inlineImg = inlineWrap.querySelector("img");
    inlineImg.onerror = () => {
      if (!screenLiveActive) return;
      // Seamless fallback to async JPEG fetch loop if browser interrupts MJPEG
      mjpegActive = false;
      runLiveLoop();
    };
    if (!$("screenFullModal").classList.contains("hidden")) {
      $("screenFullWrap").innerHTML = `<img src="${url}" alt="PC Screen" draggable="false" />`;
    }
    applyScreenTransform();
    const meta = $("screenMeta");
    if (meta) {
      meta.textContent = `Live MJPEG (${w === 1920 ? "HD" : "Fast"})`;
      meta.classList.remove("hidden");
    }
  }

  function saveCurrentScreen() {
    const activeImg = !$("screenFullModal").classList.contains("hidden")
      ? $("screenFullWrap")?.querySelector("img")
      : $("screenWrap")?.querySelector("img");
    if (activeImg && activeImg.naturalWidth > 0 && mjpegActive) {
      try {
        const c = document.createElement("canvas");
        c.width = activeImg.naturalWidth;
        c.height = activeImg.naturalHeight;
        c.getContext("2d").drawImage(activeImg, 0, 0);
        c.toBlob((blob) => {
          if (!blob) { showToast("Could not save frame."); return; }
          const url = URL.createObjectURL(blob);
          const a = document.createElement("a");
          a.href = url;
          a.download = `openremote-screen-${Date.now()}.jpg`;
          document.body.appendChild(a);
          a.click();
          a.remove();
          setTimeout(() => URL.revokeObjectURL(url), 500);
          showToast("Saved!");
        }, "image/jpeg", 0.9);
        return;
      } catch {}
    }
    if (!lastScreenUrl) { showToast("Tap Capture or Live first."); return; }
    const a = document.createElement("a");
    a.href = lastScreenUrl;
    a.download = `openremote-screen-${Date.now()}.jpg`;
    document.body.appendChild(a);
    a.click();
    a.remove();
    showToast("Saved!");
  }

  // Smooth GPU pan (1-finger drag when zoomed) + pinch zoom (2-finger) + double-tap (100% <-> 220%)
  function bindPanZoom(container) {
    const pts = new Map();
    let lastPan = null;
    let lastPinchDist = null;
    let lastTap = 0;
    let moved = 0;

    function getPinchDist() {
      const a = [...pts.values()];
      return a.length >= 2 ? Math.hypot(a[0].x - a[1].x, a[0].y - a[1].y) : 0;
    }

    container.addEventListener("pointerdown", (e) => {
      if (!container.querySelector("img")) return;
      container.setPointerCapture(e.pointerId);
      pts.set(e.pointerId, { x: e.clientX, y: e.clientY });
      if (pts.size === 1) {
        lastPan = { x: e.clientX, y: e.clientY };
        moved = 0;
      } else if (pts.size === 2) {
        lastPinchDist = getPinchDist();
        lastPan = null;
      }
    });

    container.addEventListener("pointermove", (e) => {
      if (!pts.has(e.pointerId)) return;
      pts.set(e.pointerId, { x: e.clientX, y: e.clientY });

      if (pts.size === 1 && lastPan) {
        const dx = e.clientX - lastPan.x;
        const dy = e.clientY - lastPan.y;
        lastPan = { x: e.clientX, y: e.clientY };
        moved += Math.hypot(dx, dy);
        if (screenZoom > 1.01) {
          screenPanX += dx;
          screenPanY += dy;
          applyScreenTransform();
        }
      } else if (pts.size === 2 && lastPinchDist) {
        const cur = getPinchDist();
        if (cur > 10 && lastPinchDist > 10) {
          applyScreenZoom(screenZoom * (cur / lastPinchDist));
          moved += 10;
        }
        lastPinchDist = cur;
      }
    });

    const onUp = (e) => {
      if (isPcLocked) {
        e.preventDefault();
        const btn = buttonNameFromEvent(e);
        if (heldMouseButtons.has(btn)) {
          heldMouseButtons.delete(btn);
          sendWs({ type: "mouseup", button: btn });
        }
        return;
      }

      if (!pts.has(e.pointerId)) return;
      pts.delete(e.pointerId);
      if (pts.size === 0) {
        if (moved < 8) {
          const now = performance.now();
          if (touchClickEnabled) {
            sendTouchClick(container, e.clientX, e.clientY);
          } else if (now - lastTap < 280) {
            if (screenZoom > 1.2) { screenZoom = 1.0; screenPanX = 0; screenPanY = 0; }
            else { screenZoom = 2.2; }
            applyScreenTransform();
            lastTap = 0;
          } else {
            lastTap = now;
          }
        }
        lastPan = null;
        lastPinchDist = null;
      } else if (pts.size === 1) {
        const remaining = [...pts.values()][0];
        lastPan = { x: remaining.x, y: remaining.y };
        lastPinchDist = null;
      }
    };
    container.addEventListener("pointerup", onUp);
    container.addEventListener("pointercancel", onUp);

    // Desktop mouse wheel zoom (smooth, unlimited upper zoom)
    container.addEventListener("wheel", (e) => {
      if (!container.querySelector("img")) return;
      e.preventDefault();
      const factor = e.deltaY < 0 ? 1.18 : 1 / 1.18;
      applyScreenZoom(screenZoom * factor);
    }, { passive: false });
  }

  bindPanZoom($("screenWrap"));
  bindPanZoom($("screenFullWrap"));

  $("btnZoomIn").onclick = () => applyScreenZoom(screenZoom + 0.5);
  $("btnZoomOut").onclick = () => applyScreenZoom(screenZoom - 0.5);
  $("btnZoomReset").onclick = () => applyScreenZoom(1.0);
  $("btnFullZoomIn").onclick = () => applyScreenZoom(screenZoom + 0.5);
  $("btnFullZoomOut").onclick = () => applyScreenZoom(screenZoom - 0.5);
  $("btnFullZoomFit").onclick = () => applyScreenZoom(1.0);
  $("btnSaveScreen").onclick = saveCurrentScreen;
  $("btnFullSave").onclick = saveCurrentScreen;
  $("btnFullRefresh").onclick = () => {
    if (mjpegActive) startMjpegStream();
    else captureScreenFrame(false);
  };
  $("btnFullScreen").onclick = () => {
    const inlineImg = $("screenWrap")?.querySelector("img");
    if (mjpegActive && inlineImg?.src) {
      $("screenFullWrap").innerHTML = `<img src="${inlineImg.src}" alt="PC Screen" draggable="false" />`;
      $("screenFullModal").classList.remove("hidden");
      applyScreenTransform();
      return;
    }
    if (!lastScreenUrl) { showToast("Tap Capture or Live first."); return; }
    $("screenFullWrap").innerHTML = `<img src="${lastScreenUrl}" alt="PC Screen" draggable="false" />`;
    $("screenFullModal").classList.remove("hidden");
    applyScreenTransform();
  };
  $("closeFullScreen").onclick = () => {
    $("screenFullModal").classList.add("hidden");
    applyScreenTransform();
  };
  function sendTouchClick(container, clientX, clientY) {
    const img = container.querySelector("img");
    if (!img) return;
    const rect = img.getBoundingClientRect();
    if (rect.width < 10 || rect.height < 10) return;
    const nx = (clientX - rect.left) / rect.width;
    const ny = (clientY - rect.top) / rect.height;
    if (nx < 0 || nx > 1 || ny < 0 || ny > 1) return;

    const cRect = container.getBoundingClientRect();
    const dot = document.createElement("div");
    dot.className = "tap-ripple";
    dot.style.left = `${clientX - cRect.left}px`;
    dot.style.top = `${clientY - cRect.top}px`;
    container.appendChild(dot);
    setTimeout(() => dot.remove(), 450);

    const mon = Number($("monitorSelect")?.value ?? "0");
    sendAction("openremote.input", "input.click_at", { x: nx, y: ny, monitor: mon, button: "left" });
  }

  function syncTouchClickBtns() {
    if ($("btnTouchClick")) $("btnTouchClick").classList.toggle("active", touchClickEnabled);
    if ($("btnFullTouchClick")) $("btnFullTouchClick").classList.toggle("active", touchClickEnabled);
  }
  if ($("btnTouchClick")) {
    $("btnTouchClick").onclick = () => {
      touchClickEnabled = !touchClickEnabled;
      syncTouchClickBtns();
      showToast(touchClickEnabled ? "Tap Click ON" : "Tap Click OFF");
    };
  }
  if ($("btnFullTouchClick")) {
    $("btnFullTouchClick").onclick = () => {
      touchClickEnabled = !touchClickEnabled;
      syncTouchClickBtns();
      showToast(touchClickEnabled ? "Tap Click ON" : "Tap Click OFF");
    };
  }

  if ($("btnWolWake")) {
    $("btnWolWake").onclick = async () => {
      const mac = savedMac || await showInputPrompt({
        title: "Wake-on-LAN MAC",
        description: "Enter the target PC's MAC address (e.g. AA:BB:CC:DD:EE:FF):",
        placeholder: "AA:BB:CC:DD:EE:FF"
      });
      if (!mac) return;
      savedMac = mac;
      localStorage.setItem("openremote_pc_mac", savedMac);
      if ($("wolMacText")) $("wolMacText").textContent = savedMac;
      const res = await api("/api/wol", { method: "POST", body: JSON.stringify({ mac: savedMac }) });
      if (!res?.unauthorized) showToast(res && res.ok ? "Wake packet sent!" : (res?.message || "WoL failed"));
    };
  }

  if ($("btnClipCopyPhone")) {
    $("btnClipCopyPhone").onclick = async () => {
      const val = $("clipText").value;
      if (!val) { showToast("Nothing to copy"); return; }
      const ok = await copyTextSafe(val);
      showToast(ok ? "Copied to phone!" : "Select and copy text");
      if (!ok) $("clipText").select();
    };
  }

  if ($("clipBadge")) {
    $("clipBadge").onclick = async () => {
      $("clipBadge").classList.add("hidden");
      selectRemote("openremote.clipboard");
      const res = await api("/api/action", {
        method: "POST",
        body: JSON.stringify({ remoteId: "openremote.clipboard", action: "clipboard.get" })
      });
      if (res && res.data) $("clipText").value = res.data.text || "";
    };
  }

  if ($("btnCustomizeNav")) {
    $("btnCustomizeNav").onclick = () => {
      $("drawer").classList.add("hidden");
      const list = $("navPrefsList");
      list.innerHTML = "";
      for (const tab of NAV_CATALOG) {
        const row = document.createElement("label");
        row.className = "nav-pref-row";
        row.innerHTML = `<span>${escapeHtml(tab.label)}</span><input type="checkbox" value="${tab.id}" ${favoriteNavIds.includes(tab.id) ? "checked" : ""} />`;
        list.appendChild(row);
      }
      $("navPrefsModal").classList.remove("hidden");
    };
  }
  if ($("closeNavPrefs")) $("closeNavPrefs").onclick = () => $("navPrefsModal").classList.add("hidden");
  if ($("navPrefsModal")) $("navPrefsModal").onclick = (e) => { if (e.target === $("navPrefsModal")) $("navPrefsModal").classList.add("hidden"); };
  if ($("btnSaveNavPrefs")) {
    $("btnSaveNavPrefs").onclick = () => {
      const checked = [...$("navPrefsList").querySelectorAll("input:checked")].map((c) => c.value);
      if (checked.length === 0 || checked.length > 5) {
        showToast("Pick 1 to 5 tabs");
        return;
      }
      favoriteNavIds = checked;
      localStorage.setItem("openremote_nav_tabs", JSON.stringify(checked));
      renderNav();
      selectRemote(activeRemoteId);
      $("navPrefsModal").classList.add("hidden");
      showToast("Bottom bar saved!");
    };
  }

  $("btnLiveScreen").onclick = () => {
    if (screenLiveActive) {
      stopLiveScreen();
      if (lastScreenUrl) renderScreenFrame();
      showToast("Live stopped");
    } else {
      startMjpegStream();
      showToast("Live MJPEG ON");
    }
  };
  $("qualitySelect").onchange = () => {
    if (mjpegActive) startMjpegStream();
    else if (lastScreenUrl && !screenLiveActive) captureScreenFrame(false);
  };
  $("monitorSelect").onchange = () => {
    if (mjpegActive) startMjpegStream();
    else if (lastScreenUrl) captureScreenFrame(false);
  };

  $("btnRefreshWindows").onclick = refreshWindows;
  $("btnSnapScreen").onclick = () => captureScreenFrame(false);
  $("btnLaunchTarget").onclick = () => {
    const target = $("launchTarget").value.trim();
    if (target) sendAction("openremote.launcher", "launcher.open", { target });
  };
  $("btnFsUp").onclick = () => browseFs(fsParentPath);
  if ($("btnFsHome")) $("btnFsHome").onclick = () => browseFs("");
  if ($("btnFsRefresh")) $("btnFsRefresh").onclick = () => browseFs(currentFsPath);
  if ($("fsSortSelect")) $("fsSortSelect").onchange = () => browseFs(currentFsPath);
  if ($("fsSearchInput")) {
    let fsSearchTid = null;
    $("fsSearchInput").addEventListener("input", (e) => {
      if ($("btnClearFsSearch")) $("btnClearFsSearch").classList.toggle("hidden", !e.target.value);
      clearTimeout(fsSearchTid);
      fsSearchTid = setTimeout(() => browseFs(currentFsPath), 180);
    });
  }
  if ($("btnClearFsSearch")) {
    $("btnClearFsSearch").onclick = () => {
      $("fsSearchInput").value = "";
      $("btnClearFsSearch").classList.add("hidden");
      browseFs(currentFsPath);
      $("fsSearchInput").focus();
    };
  }
  if ($("btnFsCopyPath")) {
    $("btnFsCopyPath").onclick = async () => {
      const ok = await copyTextSafe(currentFsPath);
      showToast(ok ? "Path copied" : "Copy unavailable");
    };
  }
  if ($("btnFsMkdir")) {
    $("btnFsMkdir").onclick = async () => {
      if (!currentFsPath) { showToast("Open a drive first"); return; }
      const name = await showInputPrompt({ title: "New Folder", description: currentFsPath, placeholder: "Folder name" });
      if (!name) return;
      const r = await api("/api/fs/mkdir", {
        method: "POST",
        body: JSON.stringify({ parentPath: currentFsPath, name })
      });
      if (r && r.ok) { showToast("Folder created"); browseFs(currentFsPath); }
      else if (!r?.unauthorized) showToast(r?.message || "Could not create folder");
    };
  }
  $("btnClipGet").onclick = async () => {
    const res = await api("/api/action", {
      method: "POST",
      body: JSON.stringify({ remoteId: "openremote.clipboard", action: "clipboard.get" })
    });
    if (res && res.data) $("clipText").value = res.data.text || "";
  };
  $("btnClipSet").onclick = () => sendAction("openremote.clipboard", "clipboard.set", { text: $("clipText").value });

  // Reconnect immediately when returning to the app or regaining network
  document.addEventListener("visibilitychange", () => {
    if (document.hidden) {
      if (typeof activeDragEnd === "function") activeDragEnd();
      return;
    }
    if (!$("remoteStage").classList.contains("hidden")) {
      wsReconnectDelay = 1000;
      connectWs();
    }
  });
  window.addEventListener("online", () => {
    if (!$("remoteStage").classList.contains("hidden")) {
      wsReconnectDelay = 1000;
      connectWs();
    }
  });

  // PWA install & companion pairing
  if ("serviceWorker" in navigator) {
    navigator.serviceWorker.register("/client/sw.js", { scope: "/client/" }).catch(() => {});
  }
  window.addEventListener("beforeinstallprompt", (e) => {
    e.preventDefault();
    deferredInstallPrompt = e;
    if ($("btnInstallPwa")) $("btnInstallPwa").classList.remove("hidden");
  });

  function updateInstallUi() {
    const isStandalone = window.matchMedia("(display-mode: standalone)").matches || window.navigator.standalone === true;
    const isIos = /iPad|iPhone|iPod/.test(navigator.userAgent || "") && !window.MSStream;
    $("btnInstallPwa").classList.toggle("hidden", !deferredInstallPrompt);
    if (isStandalone) {
      $("installSteps").innerHTML = "<b>Installed:</b> You are already running OpenRemote as a standalone mobile app.";
    } else if (isIos) {
      $("installSteps").innerHTML = "<b>iPhone / iPad (Safari):</b><br/>1. Tap <b>Share</b>.<br/>2. Tap <b>Add to Home Screen</b>.<br/>3. Open <b>OpenRemote</b> from your home screen.";
    } else {
      $("installSteps").innerHTML = "<b>Android / Mobile Browser:</b><br/>Tap <b>Install Mobile App</b> above, or open the browser menu (&vellip;) and select <b>Install app</b>.";
    }
  }

  $("btnOpenAppModal").onclick = async () => {
    $("drawer").classList.add("hidden");
    updateInstallUi();
    $("appModal").classList.remove("hidden");
    try {
      const p = await fetch("/api/pairing").then((r) => r.json());
      $("pairingLinkBox").value = p.deepLink || p.clientUrl || location.href;
      $("pairingMeta").textContent = `PC: ${p.primaryIp}:${p.httpPort} • UDP Discovery: ${p.discoveryPort}`;
    } catch {
      $("pairingLinkBox").value = location.origin + "/client/";
    }
  };
  $("closeAppModal").onclick = () => $("appModal").classList.add("hidden");
  $("appModal").onclick = (e) => { if (e.target === $("appModal")) $("appModal").classList.add("hidden"); };
  $("btnInstallPwa").onclick = async () => {
    if (!deferredInstallPrompt) return;
    deferredInstallPrompt.prompt();
    await deferredInstallPrompt.userChoice;
    deferredInstallPrompt = null;
    updateInstallUi();
  };
  $("btnCopyPairing").onclick = async () => {
    const ok = await copyTextSafe($("pairingLinkBox").value);
    showToast(ok ? "Pairing link copied!" : "Select and copy the pairing link.");
    if (!ok) $("pairingLinkBox").select();
  };

  function escapeHtml(s) {
    return String(s).replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  }

  function startTypewriterPlaceholder(el, terms) {
    if (!el || !terms.length) return;
    let tIdx = 0, cIdx = 0, deleting = false, pause = 0;
    const base = el.getAttribute("placeholder") || "Search...";
    setInterval(() => {
      if (document.hidden || document.activeElement === el || el.value) {
        if (!el.value && document.activeElement === el) el.setAttribute("placeholder", base);
        return;
      }
      if (pause > 0) { pause--; return; }
      const target = terms[tIdx];
      if (!deleting) {
        cIdx++;
        if (cIdx >= target.length) { cIdx = target.length; deleting = true; pause = 14; }
      } else {
        cIdx--;
        if (cIdx <= 0) { cIdx = 0; deleting = false; tIdx = (tIdx + 1) % terms.length; pause = 4; }
      }
      el.setAttribute("placeholder", target.slice(0, cIdx) + (cIdx > 0 && !deleting ? "|" : ""));
    }, 95);
  }

  startTypewriterPlaceholder($("appSearchInput"), [
    "Search 'Chrome'...",
    "Search 'VLC'...",
    "Search 'VS Code'...",
    "Search 'Calculator'..."
  ]);
  startTypewriterPlaceholder($("fsSearchInput"), [
    "Filter 'Downloads'...",
    "Filter '.pdf'...",
    "Filter 'Photos'...",
    "Filter 'Setup.exe'..."
  ]);
  startTypewriterPlaceholder($("kbInput"), [
    "Type text to send...",
    "Hello from phone...",
    "Paste a quick note...",
    "Type & press Enter..."
  ]);

  setupTouchpad();
  boot();
})();
