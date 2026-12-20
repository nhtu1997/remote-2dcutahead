(function () {
  "use strict";

  const APP_VERSION = "1.10.1";
  const MIN_SERVER_VERSION = "1.10.1";
  const DEFAULT_PIN = "130397";
  const isAndroid = typeof window.AndroidBridge !== "undefined";

  const state = {
    serverUrl: localStorage.getItem("cnc_server_url") || detectDefaultServerUrl(),
    lanUrl: localStorage.getItem("cnc_lan_url") || "http://192.168.1.10:8899",
    tailscaleUrl: localStorage.getItem("cnc_tailscale_url") || "http://100.121.86.11:8899",
    token: localStorage.getItem("cnc_token") || "",
    savedPin: localStorage.getItem("cnc_saved_pin") || DEFAULT_PIN,
    rememberPin: localStorage.getItem("cnc_remember_pin") !== "false",
    manualLogout: localStorage.getItem("cnc_manual_logout") === "true",
    confirmStart: localStorage.getItem("cnc_confirm_start") !== "false",
    lastAlertId: Number(localStorage.getItem("cnc_last_alert_id") || "0"),
    unreadAlerts: 0,
    activeTab: "control",
    currentSubdir: "",
    fileExtFilter: localStorage.getItem("cnc_file_ext") || ".txt",
    filesCache: [],
    steelCache: [],
    screenStreaming: false,
    mouseMode: "view",
    isDragging: false,
    holdingKey: null,
    holdingEdgeJog: null,
    holdPingTimer: null,
    fnHeld: false,
    modHeld: { 27: false, 31: false },
    safeMoveRunning: false,
    activeShapeTab: "circle",
    shapeZeroRef: "Center",
    activeEdgeTab: "auto",
    safePoints: {
      top_left: { label: "Góc Trên Bên Trái", x: 0, y: 0 },
      top_right: { label: "Góc Trên Bên Phải", x: 2050, y: 0 },
      bottom_left: { label: "Góc Dưới Bên Trái", x: 0, y: 6200 },
      bottom_right: { label: "Góc Dưới Bên Phải", x: 2050, y: 6200 },
      ro: { label: "Điểm An Toàn RO", x: 269.54, y: 286.21 }
    },
    ws: null,
    wsOpen: false,
    wsReconnectTimer: null,
    statusTimer: null,
    alertsTimer: null
  };

  function detectDefaultServerUrl() {
    if (window.location.protocol.startsWith("http") && window.location.host && window.location.hostname !== "appassets.androidplatform.net") {
      return window.location.origin;
    }
    return "http://100.121.86.11:8899";
  }

  function $(id) { return document.getElementById(id); }

  function haptic(ms) {
    try {
      if (isAndroid && window.AndroidBridge.vibrate) window.AndroidBridge.vibrate(ms || 25);
      else if (navigator.vibrate) navigator.vibrate(ms || 25);
    } catch (_) {}
  }

  let toastTimer = null;
  function showToast(msg) {
    const el = $("toast");
    el.textContent = msg;
    el.classList.remove("hidden");
    clearTimeout(toastTimer);
    toastTimer = setTimeout(() => el.classList.add("hidden"), 2600);
  }

  function showConfirm(title, body) {
    return new Promise((resolve) => {
      $("confirmTitle").textContent = title;
      $("confirmBody").textContent = body;
      $("confirmModal").classList.remove("hidden");
      const cleanup = (ok) => {
        $("confirmModal").classList.add("hidden");
        $("btnConfirmOk").onclick = null;
        $("btnConfirmCancel").onclick = null;
        resolve(ok);
      };
      $("btnConfirmOk").onclick = () => cleanup(true);
      $("btnConfirmCancel").onclick = () => cleanup(false);
    });
  }

  let _reloginPromise = null;
  async function tryAutoRelogin() {
    if (!state.rememberPin || !state.savedPin || !state.serverUrl) return false;
    if (_reloginPromise) return _reloginPromise;
    _reloginPromise = (async () => {
      try {
        const res = await fetch(state.serverUrl.replace(/\/+$/, "") + "/api/auth/login", {
          method: "POST",
          headers: { "Content-Type": "application/json" },
          body: JSON.stringify({ pin: state.savedPin })
        });
        const data = await res.json();
        if (res.ok && data.ok && data.token) {
          state.token = data.token;
          localStorage.setItem("cnc_token", state.token);
          if (data.serverInfo) renderServerIpInfo(data.serverInfo);
          syncNativeMonitor();
          return true;
        }
      } catch (_) {}
      return false;
    })();
    const ok = await _reloginPromise;
    _reloginPromise = null;
    return ok;
  }

  async function apiFetch(path, opts, isRetry) {
    const o = Object.assign({ method: "GET", headers: {} }, opts || {});
    if (state.token) o.headers["X-Auth-Token"] = state.token;
    const url = state.serverUrl.replace(/\/+$/, "") + path;
    const res = await fetch(url, o);
    if (res.status === 401) {
      if (!isRetry && await tryAutoRelogin()) {
        return apiFetch(path, opts, true);
      }
      logout(true);
      throw new Error("Phiên đăng nhập hết hạn");
    }
    return res;
  }

  async function apiJson(path, body, method) {
    const opts = { method: method || (body !== undefined ? "POST" : "GET"), headers: {} };
    if (body !== undefined) {
      opts.headers["Content-Type"] = "application/json";
      opts.body = JSON.stringify(body);
    }
    const res = await apiFetch(path, opts);
    return await res.json();
  }

  // ==================== AUTH ====================
  function renderQuickServerButtons() {
    const row = $("quickServerBtns");
    row.innerHTML = "";
    const presets = [];
    if (state.lanUrl) presets.push({ label: "Wi-Fi LAN", url: state.lanUrl });
    if (state.tailscaleUrl) presets.push({ label: "4G Tailscale", url: state.tailscaleUrl });
    presets.forEach((p) => {
      const b = document.createElement("button");
      b.type = "button";
      b.className = "btn btn-secondary btn-sm";
      b.textContent = p.label;
      b.onclick = () => { $("loginServerUrl").value = p.url; };
      row.appendChild(b);
    });
  }

  async function doLogin() {
    const rawUrl = $("loginServerUrl").value.trim().replace(/\/+$/, "");
    const pin = $("loginPin").value.trim();
    const errEl = $("loginError");
    errEl.classList.add("hidden");

    if (!rawUrl || !pin) {
      errEl.textContent = "Vui lòng nhập đầy đủ địa chỉ Server và mã PIN.";
      errEl.classList.remove("hidden");
      return;
    }

    $("btnLogin").disabled = true;
    $("btnLogin").textContent = "Đang kết nối...";
    try {
      const res = await fetch(rawUrl + "/api/auth/login", {
        method: "POST",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ pin })
      });
      const data = await res.json();
      if (!res.ok || !data.ok) throw new Error(data.error || "Đăng nhập thất bại");

      state.serverUrl = rawUrl;
      state.token = data.token;
      state.rememberPin = $("chkRememberPin") ? $("chkRememberPin").checked : true;
      state.manualLogout = false;
      localStorage.setItem("cnc_server_url", state.serverUrl);
      localStorage.setItem("cnc_token", state.token);
      localStorage.setItem("cnc_remember_pin", String(state.rememberPin));
      localStorage.setItem("cnc_manual_logout", "false");
      if (state.rememberPin) {
        state.savedPin = pin;
        localStorage.setItem("cnc_saved_pin", pin);
      } else {
        localStorage.removeItem("cnc_saved_pin");
      }

      if (data.serverInfo) renderServerIpInfo(data.serverInfo);

      syncNativeMonitor();
      enterMainApp();
    } catch (e) {
      errEl.textContent = "Lỗi kết nối: " + (e.message || e);
      errEl.classList.remove("hidden");
    } finally {
      $("btnLogin").disabled = false;
      $("btnLogin").textContent = "Đăng nhập & Kết nối";
    }
  }

  function logout(silent) {
    stopPolling();
    stopScreenStream();
    state.token = "";
    localStorage.removeItem("cnc_token");
    if (!silent) {
      state.manualLogout = true;
      localStorage.setItem("cnc_manual_logout", "true");
    }
    $("mainApp").classList.add("hidden");
    $("loginScreen").classList.remove("hidden");
    $("loginServerUrl").value = state.serverUrl;
    $("loginPin").value = state.rememberPin ? (state.savedPin || DEFAULT_PIN) : "";
    if ($("chkRememberPin")) $("chkRememberPin").checked = state.rememberPin;
    renderQuickServerButtons();
    if (isAndroid && window.AndroidBridge.stopMonitor) {
      try { window.AndroidBridge.stopMonitor(); } catch (_) {}
    }
    if (!silent) showToast("Đã đăng xuất");
  }

  function syncNativeMonitor() {
    if (isAndroid && window.AndroidBridge.configureMonitor) {
      try { window.AndroidBridge.configureMonitor(state.serverUrl, state.token); } catch (_) {}
    }
  }

  function enterMainApp() {
    $("loginScreen").classList.add("hidden");
    $("mainApp").classList.remove("hidden");
    $("lblAppVersion").textContent = "v" + getInstalledVersion();
    $("lblPlatformTag").textContent = isAndroid ? "Android APK" : "Trình duyệt Web";
    $("cfgConfirmStart").checked = state.confirmStart;
    $("cfgLanUrl").value = state.lanUrl;
    $("cfgTailscaleUrl").value = state.tailscaleUrl;
    startPolling();
    loadSettings();
    loadAlerts(true);
  }

  function getInstalledVersion() {
    try {
      if (isAndroid && window.AndroidBridge.getAppVersion) {
        return window.AndroidBridge.getAppVersion() || APP_VERSION;
      }
    } catch (_) {}
    return APP_VERSION;
  }

  // ==================== REALTIME WEBSOCKET + TELEMETRY & ALERTS ====================
  function buildWsUrl() {
    const base = state.serverUrl.replace(/\/+$/, "").replace(/^http:/i, "ws:").replace(/^https:/i, "wss:");
    return base + "/ws?token=" + encodeURIComponent(state.token);
  }

  function connectWs() {
    disconnectWs();
    if (!state.token || !state.serverUrl || typeof WebSocket === "undefined") return;
    try {
      const sock = new WebSocket(buildWsUrl());
      state.ws = sock;
      sock.onopen = () => {
        if (state.ws !== sock) return;
        state.wsOpen = true;
        if ($("wsBadge")) $("wsBadge").classList.remove("hidden");
        // Pause HTTP status polling while WS pushes every 150ms
        if (state.statusTimer) { clearInterval(state.statusTimer); state.statusTimer = null; }
      };
      sock.onmessage = (ev) => {
        try {
          const msg = JSON.parse(ev.data);
          if (msg.type === "status" && msg.data) {
            applyStatusData(msg.data);
          } else if (msg.type === "err" && msg.error) {
            showToast("❌ " + msg.error);
          }
        } catch (_) {}
      };
      sock.onclose = () => {
        if (state.ws !== sock) return;
        state.wsOpen = false;
        state.ws = null;
        if ($("wsBadge")) $("wsBadge").classList.add("hidden");
        // Fall back to HTTP status polling immediately and retry WS
        if (state.token && !state.statusTimer) {
          state.statusTimer = setInterval(pollStatus, 450);
        }
        if (state.token) {
          clearTimeout(state.wsReconnectTimer);
          state.wsReconnectTimer = setTimeout(connectWs, 2500);
        }
      };
      sock.onerror = () => {
        try { sock.close(); } catch (_) {}
      };
    } catch (_) {
      state.wsOpen = false;
    }
  }

  function disconnectWs() {
    clearTimeout(state.wsReconnectTimer);
    state.wsReconnectTimer = null;
    state.wsOpen = false;
    if ($("wsBadge")) $("wsBadge").classList.add("hidden");
    if (state.ws) {
      const old = state.ws;
      state.ws = null;
      try { old.close(); } catch (_) {}
    }
  }

  function wsSend(obj) {
    if (state.ws && state.wsOpen && state.ws.readyState === 1) {
      try {
        state.ws.send(JSON.stringify(obj));
        return true;
      } catch (_) {}
    }
    return false;
  }

  function startPolling() {
    stopPolling();
    pollStatus();
    state.statusTimer = setInterval(pollStatus, 450);
    state.alertsTimer = setInterval(() => loadAlerts(false), 2500);
    connectWs();
  }

  function stopPolling() {
    disconnectWs();
    if (state.statusTimer) clearInterval(state.statusTimer);
    if (state.alertsTimer) clearInterval(state.alertsTimer);
    state.statusTimer = null;
    state.alertsTimer = null;
  }

  async function pollStatus() {
    if (!state.token) return;
    try {
      const data = await apiJson("/api/status");
      applyStatusData(data);
    } catch (_) {
      $("stateDot").className = "dot dot-gray";
      $("stateText").textContent = "Mất kết nối Server";
    }
  }

  function applyStatusData(data) {
    if (!data) return;
    const t = data.telemetry;
    if (!t) return;

    $("valX").textContent = Number(t.x || 0).toFixed(3);
    $("valY").textContent = Number(t.y || 0).toFixed(3);
    $("valZ").textContent = Number(t.z || 0).toFixed(3);
    $("valF").textContent = Number(t.f || 0).toFixed(3);
    $("valFile").textContent = t.currentFile || "--";
    $("valPower").textContent = t.power || 0;
    $("valHeight").textContent = Number(t.setCutHeight || 0).toFixed(1) + "/" + Number(t.actualCutHeight || 0).toFixed(1);
    $("valProgress").textContent = Number(t.progress || 0).toFixed(0);
    $("valFinish").textContent = t.finishCount || 0;

    $("stateText").textContent = t.stateName || "--";
    $("modeBadge").textContent = t.modeName || "--";

    const dot = $("stateDot");
    dot.className = "dot " + (
      !t.modbusOnline ? "dot-gray" :
      (t.hasAlarm || t.state === 3 || t.state === 6) ? "dot-red" :
      t.state === 2 ? "dot-blue" :
      (t.state === 5 && !t.isStoppedBreakPoint) ? "dot-amber" : "dot-green"
    );

    if (t.alarms && t.alarms.length > 0) {
      $("alarmBannerMsg").textContent = t.alarms.map((a) => `[#${a.id}] ${a.vi || a.en}`).join(" • ");
      $("alarmBanner").classList.remove("hidden");
    } else {
      $("alarmBanner").classList.add("hidden");
    }

    if (data.isAdmin === false) $("adminWarning").classList.remove("hidden");
    else $("adminWarning").classList.add("hidden");

    if ($("launch2dBanner")) {
      $("launch2dBanner").classList.toggle("hidden", data.is2DCutRunning !== false);
    }

    if (data.safePoints) {
      state.safePoints = data.safePoints;
      renderSafePointLabels();
    }
    if (data.version && $("lblServerVersion")) {
      $("lblServerVersion").textContent = "v" + data.version;
      if ($("serverVersionWarn")) {
        $("serverVersionWarn").classList.toggle("hidden", compareVersions(String(data.version), MIN_SERVER_VERSION) >= 0);
      }
    }
    if (data.safeMove) {
      renderSafeMoveBanner(data.safeMove);
    }
    if (data.verifiedSteps) {
      renderVerifiedSteps(data.verifiedSteps);
    }
    if (data.lastVerified) {
      renderVerifiedBanner(data.lastVerified);
    }
  }

  let _lastVerifiedStepsSig = "";
  let _lastSeenVerifiedKey = "";
  let _dismissedVerifiedSig = localStorage.getItem("cnc_dismissed_verified") || "";
  let _verifiedHideTimer = null;

  function dismissVerifiedBanner(sigToDismiss) {
    const sig = sigToDismiss || _lastSeenVerifiedKey;
    if (sig) {
      _dismissedVerifiedSig = sig;
      try { localStorage.setItem("cnc_dismissed_verified", sig); } catch (_) {}
    }
    clearTimeout(_verifiedHideTimer);
    if ($("verifiedBanner")) $("verifiedBanner").classList.add("hidden");
  }

  function renderVerifiedBanner(lv) {
    const banner = $("verifiedBanner");
    if (!banner) return;
    const msg = (lv && lv.message) ? String(lv.message).trim() : "";
    const level = (lv && lv.level) ? String(lv.level) : "ok";
    if (!msg) {
      clearTimeout(_verifiedHideTimer);
      banner.classList.add("hidden");
      return;
    }
    const sig = level + "|" + msg;
    if (sig === _dismissedVerifiedSig) {
      banner.classList.add("hidden");
      return;
    }
    const isFail = level === "fail";
    banner.classList.remove("hidden");
    banner.classList.toggle("fail", isFail);
    $("verifiedBannerIcon").textContent = isFail ? "❌" : "✅";
    $("verifiedBannerMsg").textContent = msg;

    if (sig !== _lastSeenVerifiedKey) {
      _lastSeenVerifiedKey = sig;
      if (isFail) haptic(90);
      else haptic(25);
      // Auto-hide after 6s (or 9s for fail) so banner never stays stuck over Quick Actions!
      clearTimeout(_verifiedHideTimer);
      _verifiedHideTimer = setTimeout(() => dismissVerifiedBanner(sig), isFail ? 9000 : 6000);
    }
  }

  function renderVerifiedSteps(steps) {
    const list = $("verifiedStepsList");
    if (!list || !Array.isArray(steps)) return;
    const sig = JSON.stringify(steps);
    if (sig === _lastVerifiedStepsSig) return;
    _lastVerifiedStepsSig = sig;

    let okCount = 0;
    list.innerHTML = "";
    steps.forEach((s) => {
      const st = s.status || "idle";
      if (st === "ok") okCount++;
      const icon = st === "ok" ? "✅" : st === "running" ? "⏳" : st === "fail" ? "❌" : "⚪";
      const item = document.createElement("div");
      item.className = "vstep-item " + st;
      item.innerHTML =
        '<span class="vstep-icon">' + icon + '</span>' +
        '<div class="vstep-body">' +
          '<div class="vstep-top">' +
            '<span class="vstep-title">' + escapeHtml(s.label || s.key || "") + '</span>' +
            '<span class="vstep-time">' + escapeHtml(s.time || "") + '</span>' +
          '</div>' +
          '<div class="vstep-detail">' + escapeHtml(s.detail || "Chưa thực hiện") + '</div>' +
        '</div>';
      list.appendChild(item);
    });
    if ($("verifiedCountBadge")) {
      $("verifiedCountBadge").textContent = okCount + "/" + steps.length;
    }
  }

  async function resetVerifiedSteps() {
    haptic(25);
    try {
      const r = await apiJson("/api/steps/reset", {});
      if (r && r.ok) {
        _lastVerifiedStepsSig = "";
        _lastSeenVerifiedKey = "";
        showToast("🔄 Đã đặt lại bảng xác nhận cho tấm cắt mới!");
        pollStatus();
      }
    } catch (e) {
      showToast("❌ Lỗi đặt lại: " + e.message);
    }
  }

  function renderSafePointLabels() {
    const sp = state.safePoints || {};
    if (sp.top_left && $("lblSafeTL")) $("lblSafeTL").textContent = `X: ${Number(sp.top_left.x).toFixed(0)} • Y: ${Number(sp.top_left.y).toFixed(0)}`;
    if (sp.top_right && $("lblSafeTR")) $("lblSafeTR").textContent = `X: ${Number(sp.top_right.x).toFixed(0)} • Y: ${Number(sp.top_right.y).toFixed(0)}`;
    if (sp.bottom_left && $("lblSafeBL")) $("lblSafeBL").textContent = `X: ${Number(sp.bottom_left.x).toFixed(0)} • Y: ${Number(sp.bottom_left.y).toFixed(0)}`;
    if (sp.bottom_right && $("lblSafeBR")) $("lblSafeBR").textContent = `X: ${Number(sp.bottom_right.x).toFixed(0)} • Y: ${Number(sp.bottom_right.y).toFixed(0)}`;
    if (sp.ro) {
      const rx = Number(sp.ro.x).toFixed(2);
      const ry = Number(sp.ro.y).toFixed(2);
      if ($("lblQuickRoCoords")) $("lblQuickRoCoords").textContent = `Về RO (${rx}, ${ry}) → Tự động Return Origin`;
      if ($("lblModalRoCoords")) $("lblModalRoCoords").textContent = `X: ${rx} • Y: ${ry}`;
    }
  }

  function renderSafeMoveBanner(sm) {
    state.safeMoveRunning = !!sm.running;
    const banner = $("safeMoveBanner");
    const msgEl = $("safeMoveMsg");
    const cancelBtn = $("btnCancelSafeMove");
    if (!banner || !msgEl) return;
    if (sm.running || (sm.status && sm.status.length > 0)) {
      msgEl.textContent = sm.status || "Đang chạy về Điểm An Toàn...";
      banner.classList.remove("hidden");
      if (cancelBtn) cancelBtn.classList.toggle("hidden", !sm.running);
    } else {
      banner.classList.add("hidden");
    }
  }

  async function triggerSafeMove(targetKey) {
    const sp = (state.safePoints && state.safePoints[targetKey]) || { label: targetKey, x: 0, y: 0 };
    const ok = await showConfirm(
      "🛡 Xác nhận Về Điểm An Toàn",
      `Đưa đầu cắt về ${sp.label}\n(Tọa độ X: ${Number(sp.x).toFixed(1)} mm, Y: ${Number(sp.y).toFixed(1)} mm).\n\nMáy sẽ tự nâng trục Z lên 0.00 trước rồi mới chạy X → Y. Bạn chắc chắn không có vật cản trên bàn cắt?`
    );
    if (!ok) return;
    closeModal("modalSafePos");
    haptic(35);
    try {
      const r = await apiJson("/api/safe-move", { target: targetKey });
      if (r.ok) showToast("🛡 " + (r.message || "Đang chạy về Điểm An Toàn..."));
      else showToast("❌ " + (r.error || "Không thể chạy về Điểm An Toàn"));
    } catch (e) {
      showToast("❌ Lỗi: " + e.message);
    }
  }

  async function cancelSafeMove() {
    haptic(50);
    try {
      await apiJson("/api/safe-move/cancel", {});
      showToast("⏹ Đã gửi lệnh hủy / dừng");
    } catch (_) {}
  }

  async function triggerReturnOriginRo(moveRoFirst) {
    const ro = (state.safePoints && state.safePoints.ro) || { x: 269.54, y: 286.21 };
    const title = moveRoFirst
      ? "🏠 Xác nhận Về RO → Return Origin"
      : "🎯 Xác nhận Chạy Return Origin ngay";
    const body = moveRoFirst
      ? `Máy sẽ thực hiện tự động:\n1. Nâng trục Z an toàn → chạy về Điểm An Toàn RO (X: ${Number(ro.x).toFixed(2)}, Y: ${Number(ro.y).toFixed(2)})\n2. Mở tab CNC → bấm Return Origin → bấm Start origin (về gốc máy X/Y/Z/F)\n\nBạn chắc chắn bàn cắt trống an toàn? (Có thể bấm ⏹ DỪNG / HỦY bất cứ lúc nào)`
      : `Máy sẽ mở tab CNC → bấm Return Origin → bấm Start origin để tự động đưa các trục X/Y/Z/F về gốc máy ngay.\n\nBạn chắc chắn bàn cắt không có vật cản?`;
    const ok = await showConfirm(title, body);
    if (!ok) return;
    closeModal("modalReturnOriginRo");
    haptic(35);
    try {
      const r = await apiJson("/api/return-origin-ro", { moveRoFirst: !!moveRoFirst });
      if (r.ok) showToast("🏠 " + (r.message || "Đang thực hiện Về Gốc RO..."));
      else showToast("❌ " + (r.error || "Không thể thực hiện Return Origin"));
    } catch (e) {
      showToast("❌ Lỗi: " + e.message);
    }
  }

  async function launch2DCutAhead() {
    haptic(25);
    showToast("⏳ Đang gửi lệnh mở 2DCutAhead2.0 trên PC...");
    try {
      const r = await apiJson("/api/system/launch-2dcut", {});
      if (r.ok) showToast("🚀 " + (r.message || "Đã mở 2DCutAhead2.0!"));
      else showToast("❌ " + (r.error || "Không mở được 2DCutAhead2.0"));
    } catch (e) {
      showToast("❌ Lỗi: " + e.message);
    }
  }

  async function loadAlerts(initial) {
    if (!state.token) return;
    try {
      const data = await apiJson("/api/alerts?since=0");
      if (!data.ok) return;
      const alerts = data.alerts || [];
      renderAlerts(alerts);

      if (alerts.length > 0) {
        const newestId = alerts[alerts.length - 1].id;
        if (!initial && newestId > state.lastAlertId) {
          const newOnes = alerts.filter((a) => a.id > state.lastAlertId);
          if (state.activeTab !== "alerts") {
            state.unreadAlerts += newOnes.length;
            updateAlertBadge();
          }
          const latest = newOnes[newOnes.length - 1];
          showToast(latest.title);
          haptic(120);
        }
        state.lastAlertId = newestId;
        localStorage.setItem("cnc_last_alert_id", String(newestId));
      }
    } catch (_) {}
  }

  function renderAlerts(alerts) {
    const list = $("alertList");
    if (!alerts.length) {
      list.innerHTML = '<div class="info-note">Chưa có cảnh báo hay sự kiện nào.</div>';
      return;
    }
    list.innerHTML = "";
    alerts.slice().reverse().forEach((a) => {
      const div = document.createElement("div");
      div.className = "alert-card " + (a.level || "info");
      div.innerHTML =
        '<div class="alert-head"><span>' + escapeHtml(a.title) + '</span><span class="alert-time">' + escapeHtml(a.time) + '</span></div>' +
        '<div class="alert-msg">' + escapeHtml(a.message) + '</div>';
      list.appendChild(div);
    });
  }

  function updateAlertBadge() {
    const b = $("alertBadge");
    if (state.unreadAlerts > 0) {
      b.textContent = state.unreadAlerts > 99 ? "99+" : String(state.unreadAlerts);
      b.classList.remove("hidden");
    } else {
      b.classList.add("hidden");
    }
  }

  async function loadLogs() {
    $("logViewer").textContent = "Đang tải nhật ký...";
    try {
      const data = await apiJson("/api/logs?lines=100");
      $("logViewer").textContent = (data.lines || []).join("\n") || "(Trống)";
    } catch (e) {
      $("logViewer").textContent = "Lỗi tải log: " + e.message;
    }
  }

  // ==================== INSTANT KEY CONTROL (WS <5ms + FN / FAST / STEP HOLD) ====================
  function ensureHoldPingLoop() {
    const needPing = state.holdingKey !== null || state.holdingEdgeJog !== null || state.modHeld[27] || state.modHeld[31];
    if (needPing && !state.holdPingTimer) {
      state.holdPingTimer = setInterval(() => {
        if (state.holdingKey !== null || state.holdingEdgeJog !== null || state.modHeld[27] || state.modHeld[31]) {
          if (!wsSend({ t: "p" })) apiJson("/api/key/ping", {}).catch(() => {});
        } else {
          clearInterval(state.holdPingTimer);
          state.holdPingTimer = null;
        }
      }, 180);
    } else if (!needPing && state.holdPingTimer) {
      clearInterval(state.holdPingTimer);
      state.holdPingTimer = null;
    }
  }

  function setFnUi(pressed) {
    state.fnHeld = pressed;
    const shell = document.querySelector(".pendant-shell");
    const btnFn = $("btnFnHold");
    const hint = $("fnHintBar");
    if (shell) shell.classList.toggle("fn-active", pressed);
    if (btnFn) btnFn.classList.toggle("holding", pressed);
    if (hint) {
      hint.classList.toggle("unlocked", pressed);
      hint.innerHTML = pressed
        ? "🔓 Đang giữ <strong>Fn</strong> — Bấm ngay nút xanh dương!"
        : "🔒 Giữ phím <strong>Fn</strong> bằng 1 ngón rồi bấm các nút màu xanh dương";
    }
  }

  function setFnHold(pressed) {
    if (state.fnHeld === pressed) return;
    setFnUi(pressed);
    if (pressed) haptic(18);
    if (!wsSend({ t: "fn", v: pressed ? 1 : 0 })) {
      apiJson("/api/key/fn", { pressed }).catch(() => {});
    }
  }

  function setModHold(idx, pressed, el) {
    if (!!state.modHeld[idx] === !!pressed) return;
    state.modHeld[idx] = !!pressed;
    document.querySelectorAll('[data-mod-hold="' + idx + '"]').forEach((btn) => {
      btn.classList.toggle("holding", !!pressed);
    });
    if (el) el.classList.toggle("holding", !!pressed);
    if (pressed) haptic(18);
    ensureHoldPingLoop();
    if (!wsSend({ t: "mod", k: idx, v: pressed ? 1 : 0 })) {
      apiJson("/api/key/mod", { keyIndex: idx, pressed: !!pressed }).then((res) => {
        if (res && !res.ok) showToast("❌ " + (res.error || "Không giữ được chế độ"));
      }).catch(() => {});
    }
  }

  async function tapKey(idx, confirmKind, needFn) {
    if (needFn && !state.fnHeld) {
      haptic(40);
      showToast("🔒 Hãy nhấn giữ phím Fn rồi bấm nút xanh dương này!");
      return;
    }
    if (confirmKind === "start" && state.confirmStart) {
      const ok = await showConfirm("Xác nhận Bắt đầu cắt (Start)", "Bạn chắc chắn bàn cắt đã an toàn để máy chạy?");
      if (!ok) return;
    }
    if (confirmKind === "calib") {
      const ok = await showConfirm(
        "🎯 Xác nhận Cân chỉnh đầu cắt (CAP Calib)",
        "Máy sẽ mở Manual Calibrate và hạ trục Z xuống sát tấm tôn để cân chỉnh điện dung. Đảm bảo đầu cắt đang nằm phía trên tấm tôn phẳng?"
      );
      if (!ok) return;
    }
    haptic(22);
    if (wsSend({ t: "tap", k: idx })) return;
    try {
      const res = await apiJson("/api/key/tap", { keyIndex: idx, durationMs: 120 });
      if (!res.ok) showToast("❌ " + (res.error || "Không bấm được nút trên 2DCutAhead"));
    } catch (e) {
      showToast("Lỗi gửi lệnh: " + e.message);
    }
  }

  function startHold(idx, el) {
    if (state.holdingKey === idx) return;
    if (state.holdingKey !== null) stopHold();
    state.holdingKey = idx;
    if (el) el.classList.add("holding");
    haptic(18);
    ensureHoldPingLoop();
    if (wsSend({ t: "d", k: idx })) return;
    apiJson("/api/key/hold", { keyIndex: idx, pressed: true }).then((res) => {
      if (res && !res.ok) {
        showToast("❌ " + (res.error || "Không giữ được nút Jog"));
        stopHold(idx);
      }
    }).catch(() => stopHold(idx));
  }

  function stopHold(onlyIdx) {
    if (onlyIdx !== undefined && state.holdingKey !== onlyIdx) return;
    document.querySelectorAll("[data-hold].holding").forEach((el) => el.classList.remove("holding"));
    if (state.holdingKey === null) {
      ensureHoldPingLoop();
      return;
    }
    const prev = state.holdingKey;
    state.holdingKey = null;
    ensureHoldPingLoop();
    if (wsSend({ t: "u", k: prev })) return;
    apiJson("/api/key/hold", { keyIndex: prev, pressed: false }).catch(() => {});
  }

  function startEdgeJog(dir, el) {
    if (state.holdingEdgeJog === dir) return;
    if (state.holdingEdgeJog !== null) stopEdgeJog();
    state.holdingEdgeJog = dir;
    if (el) el.classList.add("holding");
    haptic(18);
    ensureHoldPingLoop();
    if (wsSend({ t: "ejd", dir })) return;
    apiJson("/api/edge-jog", { dir, pressed: true }).then((r) => {
      if (r && !r.ok) { showToast("❌ " + (r.error || "Hộp thoại Manual FindEdge chưa mở")); stopEdgeJog(dir); }
    }).catch(() => stopEdgeJog(dir));
  }

  function stopEdgeJog(onlyDir) {
    if (onlyDir !== undefined && state.holdingEdgeJog !== onlyDir) return;
    document.querySelectorAll("[data-edge-jog].holding").forEach((el) => el.classList.remove("holding"));
    if (state.holdingEdgeJog === null) { ensureHoldPingLoop(); return; }
    state.holdingEdgeJog = null;
    ensureHoldPingLoop();
    if (wsSend({ t: "eju" })) return;
    apiJson("/api/edge-jog", { dir: "", pressed: false }).catch(() => {});
  }

  function releaseAllKeys() {
    stopHold();
    stopEdgeJog();
    setModHold(27, false);
    setModHold(31, false);
    setFnHold(false);
    haptic(45);
    if (!wsSend({ t: "rel" })) {
      apiJson("/api/key/release-all", {}).catch(() => {});
    }
    showToast("Đã nhả toàn bộ phím an toàn");
  }

  // ==================== LIVE SCREEN 60FPS MJPEG STREAM -> GPU CANVAS ====================
  let screenAbortCtrl = null;
  let screenFallbackTimer = null;
  let screenDecoding = false;
  let screenPendingJpeg = null;
  let screenFrameCount = 0;
  let screenFpsTimer = null;

  function buildMjpegUrl() {
    const parts = ($("selScreenQuality").value || "55|0.85").split("|");
    const q = parts[0];
    const scale = parts[1];
    const fps = $("selScreenFps").value || "30";
    const base = state.serverUrl.replace(/\/+$/, "");
    return `${base}/api/screen/mjpeg?q=${q}&scale=${scale}&fps=${fps}&window=1&token=${encodeURIComponent(state.token)}&t=${Date.now()}`;
  }

  function renderJpegBytesToCanvas(jpegBytes) {
    if (screenDecoding) {
      screenPendingJpeg = jpegBytes;
      return;
    }
    screenDecoding = true;
    const blob = new Blob([jpegBytes], { type: "image/jpeg" });

    const drawSource = (src, w, h, closeFn) => {
      const canvas = $("screenCanvas");
      if (canvas && state.screenStreaming) {
        if (canvas.width !== w || canvas.height !== h) {
          canvas.width = w;
          canvas.height = h;
        }
        const ctx = canvas.getContext("2d");
        ctx.drawImage(src, 0, 0, w, h);
        screenFrameCount++;
      }
      if (closeFn) closeFn();
      screenDecoding = false;
      if (screenPendingJpeg && state.screenStreaming) {
        const next = screenPendingJpeg;
        screenPendingJpeg = null;
        renderJpegBytesToCanvas(next);
      }
    };

    if (typeof createImageBitmap === "function") {
      createImageBitmap(blob).then((bmp) => {
        drawSource(bmp, bmp.width, bmp.height, () => { try { bmp.close(); } catch (_) {} });
      }).catch(() => {
        screenDecoding = false;
      });
    } else {
      const url = URL.createObjectURL(blob);
      const tmp = new Image();
      tmp.onload = () => drawSource(tmp, tmp.naturalWidth, tmp.naturalHeight, () => URL.revokeObjectURL(url));
      tmp.onerror = () => { URL.revokeObjectURL(url); screenDecoding = false; };
      tmp.src = url;
    }
  }

  function appendBytes(a, b) {
    if (!a || a.length === 0) return b;
    const out = new Uint8Array(a.length + b.length);
    out.set(a, 0);
    out.set(b, a.length);
    return out;
  }

  function findHeaderEnd(buf) {
    for (let i = 0; i <= buf.length - 4; i++) {
      if (buf[i] === 13 && buf[i + 1] === 10 && buf[i + 2] === 13 && buf[i + 3] === 10) return i;
    }
    return -1;
  }

  async function runMjpegFetchStream() {
    screenAbortCtrl = new AbortController();
    const signal = screenAbortCtrl.signal;
    try {
      const res = await fetch(buildMjpegUrl(), {
        method: "GET",
        headers: state.token ? { "X-Auth-Token": state.token } : {},
        signal
      });
      if (!res.ok) throw new Error("HTTP " + res.status);
      if (!res.body || !res.body.getReader) throw new Error("NO_STREAM");

      const reader = res.body.getReader();
      let buf = new Uint8Array(0);
      let expectedLen = -1;
      const decoder = new TextDecoder("ascii");

      while (state.screenStreaming) {
        const { value, done } = await reader.read();
        if (done) break;
        if (!value || value.length === 0) continue;

        buf = appendBytes(buf, value);

        while (true) {
          if (expectedLen < 0) {
            const hdrEnd = findHeaderEnd(buf);
            if (hdrEnd < 0) {
              if (buf.length > 4096) buf = buf.slice(buf.length - 1024);
              break;
            }
            const hdrStr = decoder.decode(buf.subarray(0, hdrEnd));
            const m = /Content-Length:\s*(\d+)/i.exec(hdrStr);
            buf = buf.slice(hdrEnd + 4);
            if (m) {
              expectedLen = parseInt(m[1], 10);
            } else {
              expectedLen = -1;
              continue;
            }
          }

          if (expectedLen > 0) {
            if (buf.length < expectedLen) break;
            const frame = buf.slice(0, expectedLen);
            buf = buf.slice(expectedLen);
            expectedLen = -1;
            renderJpegBytesToCanvas(frame);
          } else {
            expectedLen = -1;
          }
        }
      }
    } catch (e) {
      if (!state.screenStreaming || (e && e.name === "AbortError")) return;
      runFastJpegFallback();
    }
  }

  async function runFastJpegFallback() {
    if (!state.screenStreaming) return;
    const parts = ($("selScreenQuality").value || "55|0.85").split("|");
    const q = parts[0];
    const scale = parts[1];
    const fps = Math.max(1, Math.min(60, Number($("selScreenFps").value || "30")));
    const t0 = Date.now();
    try {
      const res = await apiFetch(`/api/screen.jpg?q=${q}&scale=${scale}&window=1&t=${t0}`);
      if (res.ok) {
        const ab = await res.arrayBuffer();
        renderJpegBytesToCanvas(new Uint8Array(ab));
      }
    } catch (_) {}
    if (state.screenStreaming) {
      const delay = Math.max(10, Math.round(1000 / fps) - (Date.now() - t0));
      screenFallbackTimer = setTimeout(runFastJpegFallback, delay);
    }
  }

  function startScreenStream() {
    stopScreenStream();
    state.screenStreaming = true;
    screenFrameCount = 0;
    screenPendingJpeg = null;
    screenDecoding = false;

    $("btnScreenToggle").textContent = "⏹ Dừng xem";
    $("btnScreenToggle").className = "btn btn-danger btn-sm";
    $("screenPlaceholder").classList.add("hidden");
    $("screenCanvas").style.display = "block";
    $("screenFpsBadge").textContent = "Đang tải...";
    $("screenFpsBadge").classList.remove("hidden");

    screenFpsTimer = setInterval(() => {
      if ($("screenFpsBadge")) $("screenFpsBadge").textContent = screenFrameCount + " FPS";
      screenFrameCount = 0;
    }, 1000);

    runMjpegFetchStream();
  }

  function stopScreenStream() {
    state.screenStreaming = false;
    if (screenAbortCtrl) { try { screenAbortCtrl.abort(); } catch (_) {} screenAbortCtrl = null; }
    if (screenFallbackTimer) { clearTimeout(screenFallbackTimer); screenFallbackTimer = null; }
    if (screenFpsTimer) { clearInterval(screenFpsTimer); screenFpsTimer = null; }
    screenPendingJpeg = null;
    screenDecoding = false;

    const c = $("screenCanvas");
    if (c) c.style.display = "none";
    if ($("screenFpsBadge")) $("screenFpsBadge").classList.add("hidden");
    if ($("screenPlaceholder")) $("screenPlaceholder").classList.remove("hidden");
    if ($("btnScreenToggle")) {
      $("btnScreenToggle").textContent = "▶ Bật màn hình";
      $("btnScreenToggle").className = "btn btn-primary btn-sm";
    }
    exitScreenFullscreen();
  }

  function restartScreenIfRunning() {
    if (state.screenStreaming) {
      startScreenStream();
    }
  }

  function enterScreenFullscreen() {
    $("screenStage").classList.add("fullscreen");
    $("btnExitFullscreen").classList.remove("hidden");
    if (!state.screenStreaming) startScreenStream();
  }

  function exitScreenFullscreen() {
    if ($("screenStage")) $("screenStage").classList.remove("fullscreen");
    if ($("btnExitFullscreen")) $("btnExitFullscreen").classList.add("hidden");
  }

  function getNormCoords(evt) {
    const canvas = $("screenCanvas");
    const rect = canvas.getBoundingClientRect();
    const nx = Math.max(0, Math.min(1, (evt.clientX - rect.left) / rect.width));
    const ny = Math.max(0, Math.min(1, (evt.clientY - rect.top) / rect.height));
    return { nx, ny, px: evt.clientX - rect.left, py: evt.clientY - rect.top };
  }

  function showRipple(px, py) {
    const r = $("touchRipple");
    r.style.left = px + "px";
    r.style.top = py + "px";
    r.classList.remove("hidden");
    setTimeout(() => r.classList.add("hidden"), 250);
  }

  async function sendMouse(action, nx, ny, delta) {
    try {
      await apiJson("/api/mouse", { action, nx, ny, delta: delta || 0, window: true });
    } catch (_) {}
  }

  // ==================== FILE MANAGER (F:\File Cat) & STEEL THICKNESS ====================
  async function loadFiles(subdir) {
    if (subdir !== undefined) state.currentSubdir = subdir;
    const ext = ($("selFileExt") ? $("selFileExt").value : state.fileExtFilter) || ".txt";
    state.fileExtFilter = ext;
    localStorage.setItem("cnc_file_ext", ext);
    try {
      const q = encodeURIComponent(state.currentSubdir || "");
      const data = await apiJson("/api/files?subdir=" + q + "&ext=" + encodeURIComponent(ext));
      if (!data.ok) { showToast(data.error || "Không đọc được thư mục"); return; }
      $("lblFileRoot").textContent = data.rootDir || "F:\\File Cat";
      state.filesCache = data.items || [];
      renderBreadcrumb();
      renderFileList();
    } catch (e) {
      showToast("Lỗi tải danh sách file: " + e.message);
    }
  }

  function renderBreadcrumb() {
    const el = $("fileBreadcrumb");
    el.innerHTML = "";
    const rootBtn = document.createElement("button");
    rootBtn.className = "crumb-btn";
    rootBtn.textContent = "🏠 Gốc";
    rootBtn.onclick = () => loadFiles("");
    el.appendChild(rootBtn);

    if (!state.currentSubdir) return;
    const parts = state.currentSubdir.split("/").filter(Boolean);
    let acc = "";
    parts.forEach((p) => {
      acc = acc ? acc + "/" + p : p;
      const target = acc;
      const b = document.createElement("button");
      b.className = "crumb-btn";
      b.textContent = "/ " + p;
      b.onclick = () => loadFiles(target);
      el.appendChild(b);
    });
  }

  function renderFileList() {
    const el = $("fileList");
    const term = ($("inpFileSearch").value || "").trim().toLowerCase();
    const items = state.filesCache.filter((it) => !term || it.name.toLowerCase().includes(term));

    if (!items.length) {
      el.innerHTML = '<div class="info-note">Không có file nào trong thư mục này.</div>';
      return;
    }

    el.innerHTML = "";
    items.forEach((it) => {
      const row = document.createElement("div");
      row.className = "file-row";

      const info = document.createElement("div");
      info.className = "file-info";
      info.innerHTML =
        '<div class="file-name">' + (it.isDir ? "📁 " : "📐 ") + escapeHtml(it.name) + '</div>' +
        '<div class="file-meta">' + (it.isDir ? "Thư mục" : formatBytes(it.size)) + " • Tạo: " + escapeHtml(it.created || it.modified) + '</div>';

      if (it.isDir) info.onclick = () => loadFiles(it.relPath);

      const actions = document.createElement("div");
      actions.className = "file-actions";

      if (!it.isDir) {
        const btnLoad = document.createElement("button");
        btnLoad.className = "btn btn-primary btn-sm";
        btnLoad.textContent = "📥 Nạp";
        btnLoad.onclick = () => runWorkflow("import-file", { path: it.relPath });
        actions.appendChild(btnLoad);

        const btnCopy = document.createElement("button");
        btnCopy.className = "btn btn-secondary btn-sm";
        btnCopy.textContent = "📋";
        btnCopy.title = "Copy đường dẫn";
        btnCopy.onclick = async () => {
          const r = await apiJson("/api/files/copy-path", { path: it.relPath });
          if (r.ok) showToast("Đã copy đường dẫn vào PC!");
        };
        actions.appendChild(btnCopy);
      }

      const btnDel = document.createElement("button");
      btnDel.className = "btn btn-danger btn-sm";
      btnDel.textContent = "🗑";
      btnDel.onclick = async () => {
        const ok = await showConfirm("Xóa tệp", "Bạn có chắc muốn xóa \"" + it.name + "\"?");
        if (!ok) return;
        const res = await apiFetch("/api/files?path=" + encodeURIComponent(it.relPath), { method: "DELETE" });
        const d = await res.json();
        if (d.ok) { showToast("Đã xóa " + it.name); loadFiles(); }
      };
      actions.appendChild(btnDel);

      row.appendChild(info);
      row.appendChild(actions);
      el.appendChild(row);
    });
  }

  async function loadSteelFiles() {
    try {
      const data = await apiJson("/api/process-files");
      if (!data.ok) return;
      $("lblSteelRoot").textContent = data.rootDir || "";
      state.steelCache = data.items || [];
      renderSteelList();
    } catch (e) {
      showToast("Lỗi tải danh sách độ dày thép: " + e.message);
    }
  }

  function renderSteelList() {
    const el = $("steelList");
    const term = ($("inpSteelSearch").value || "").trim().toLowerCase();
    const items = state.steelCache.filter((it) => !term || it.name.toLowerCase().includes(term));

    if (!items.length) {
      el.innerHTML = '<div class="info-note">Không tìm thấy file thông số (.H6PTools) nào.</div>';
      return;
    }

    el.innerHTML = "";
    items.forEach((it) => {
      const card = document.createElement("div");
      card.className = "steel-card";
      card.innerHTML =
        '<div class="steel-title">🔥 ' + escapeHtml(it.displayName) + '</div>' +
        '<div class="steel-meta">' + escapeHtml(it.modified) + '</div>';
      const actRow = document.createElement("div");
      actRow.className = "steel-actions";

      const btnImport = document.createElement("button");
      btnImport.className = "btn btn-primary btn-sm";
      btnImport.style.flex = "1";
      btnImport.textContent = "🔥 Nạp ngay";
      btnImport.onclick = () => runWorkflow("import-steel", { name: it.name });

      const btnCopy = document.createElement("button");
      btnCopy.className = "btn btn-secondary btn-sm";
      btnCopy.textContent = "📋";
      btnCopy.title = "Copy đường dẫn";
      btnCopy.onclick = async () => {
        haptic(20);
        const r = await apiJson("/api/process-files/copy-path", { name: it.name });
        if (r.ok) showToast("Đã copy đường dẫn: " + it.displayName);
      };

      actRow.appendChild(btnImport);
      actRow.appendChild(btnCopy);
      card.appendChild(actRow);
      el.appendChild(card);
    });
  }

  async function uploadSelectedFiles(fileList) {
    if (!fileList || !fileList.length) return;
    const st = $("uploadStatus");
    st.classList.remove("hidden");
    let okCount = 0;

    for (let i = 0; i < fileList.length; i++) {
      const f = fileList[i];
      st.textContent = `Đang tải (${i + 1}/${fileList.length}): ${f.name}...`;
      try {
        const url = `/api/files/upload?name=${encodeURIComponent(f.name)}&subdir=${encodeURIComponent(state.currentSubdir || "")}`;
        const res = await apiFetch(url, {
          method: "POST",
          headers: { "Content-Type": "application/octet-stream", "X-File-Name": encodeURIComponent(f.name) },
          body: f
        });
        const data = await res.json();
        if (data.ok) okCount++;
        else showToast("Lỗi tải " + f.name + ": " + (data.error || ""));
      } catch (e) {
        showToast("Lỗi tải " + f.name + ": " + e.message);
      }
    }

    st.textContent = `✅ Đã tải lên thành công ${okCount}/${fileList.length} bản vẽ!`;
    $("fileInput").value = "";
    loadFiles();
    setTimeout(() => st.classList.add("hidden"), 4000);
  }

  // ==================== 1-TAP WORKFLOW AUTOMATION ====================
  async function runWorkflow(action, params) {
    haptic(25);
    showToast("⏳ Đang thực hiện trên 2DCutAhead2.0...");
    try {
      const payload = Object.assign({ action }, params || {});
      const r = await apiJson("/api/workflow", payload);
      if (r.ok) showToast("✅ " + (r.message || "Hoàn tất!"));
      else showToast("❌ " + (r.error || "Thao tác thất bại"));
      return r;
    } catch (e) {
      showToast("❌ Lỗi: " + e.message);
      return { ok: false };
    }
  }

  // ==================== PARAMETRIC 2D SHAPE BUILDER (LIVE SVG PREVIEW) ====================
  function pNum(id) {
    const el = $(id);
    if (!el) return 0;
    const v = parseFloat(String(el.value || "0").replace(",", "."));
    return isNaN(v) ? 0 : v;
  }

  function setShapeZeroRef(pos) {
    state.shapeZeroRef = pos || "none";
    document.querySelectorAll("[data-shape-zref]").forEach((b) => {
      b.classList.toggle("active", b.dataset.shapeZref === state.shapeZeroRef);
    });
  }

  function switchEdgeTab(tab) {
    state.activeEdgeTab = tab;
    document.querySelectorAll("[data-edgetab]").forEach((b) => {
      b.classList.toggle("active", b.dataset.edgetab === tab);
    });
    ["auto", "manual", "disc"].forEach((k) => {
      const p = $("edgePane-" + k);
      if (p) p.classList.toggle("hidden", k !== tab);
    });
  }

  function switchShapeTab(kind) {
    state.activeShapeTab = kind;
    document.querySelectorAll("[data-shapetab]").forEach((b) => {
      b.classList.toggle("active", b.dataset.shapetab === kind);
    });
    ["circle", "rect", "triangle", "line"].forEach((k) => {
      const f = $("shapeForm-" + k);
      if (f) f.classList.toggle("hidden", k !== kind);
    });
    // Smart default Zero Ref: Center for Circle, Bottom Left for Line, Top Right for Rect/Triangle
    setShapeZeroRef(kind === "circle" ? "Center" : (kind === "line" ? "Bottom Left" : "Top Right"));
    renderShapePreview();
  }

  function renderShapePreview() {
    const svg = $("shapePreviewSvg");
    const note = $("shapePreviewNote");
    if (!svg) return;
    const W = 260, H = 165, cx = W / 2, cy = H / 2;
    let out = '<defs><pattern id="cadg" width="16" height="16" patternUnits="userSpaceOnUse"><path d="M 16 0 L 0 0 0 16" fill="none" stroke="#182230" stroke-width="0.7"/></pattern></defs>';
    out += `<rect x="0" y="0" width="${W}" height="${H}" fill="url(#cadg)"/>`;
    let msg = "";
    let warn = false;

    if (state.activeShapeTab === "circle") {
      const od = pNum("shCirOuter");
      const id = pNum("shCirInner");
      const cnt = Math.floor(pNum("shCirBolts"));
      const bd = pNum("shCirBoltD");
      const pcd = pNum("shCirPcd");
      if (od <= 0) {
        note.textContent = "Nhập Đường kính ngoài > 0 mm";
        svg.innerHTML = out;
        return;
      }
      const rMax = 64;
      const sc = (rMax * 2) / od;
      const rOut = (od / 2) * sc;
      out += `<circle cx="${cx}" cy="${cy}" r="${rOut.toFixed(1)}" fill="none" stroke="#c084fc" stroke-width="2"/>`;
      out += `<line x1="${cx - rOut - 8}" y1="${cy}" x2="${cx + rOut + 8}" y2="${cy}" stroke="#334155" stroke-dasharray="4 3" stroke-width="0.9"/>`;
      out += `<line x1="${cx}" y1="${cy - rOut - 8}" x2="${cx}" y2="${cy + rOut + 8}" stroke="#334155" stroke-dasharray="4 3" stroke-width="0.9"/>`;
      msg = `Ø ngoài ${od}mm`;

      if (id > 0) {
        if (id >= od) { warn = true; msg = "⚠ ĐK trong phải nhỏ hơn ĐK ngoài!"; }
        else {
          out += `<circle cx="${cx}" cy="${cy}" r="${((id / 2) * sc).toFixed(1)}" fill="none" stroke="#f97316" stroke-width="1.8"/>`;
          msg += ` • Ø trong ${id}`;
        }
      }
      if (cnt > 0 && bd > 0 && pcd > 0) {
        if ((pcd + bd) >= od || (id > 0 && (pcd - bd) <= id)) {
          warn = true;
          msg = "⚠ Lỗ ốc chạm biên / lỗ trong! Kiểm tra PCD & ĐK lỗ ốc";
        } else {
          const rPcd = (pcd / 2) * sc;
          const rB = Math.max(2, (bd / 2) * sc);
          out += `<circle cx="${cx}" cy="${cy}" r="${rPcd.toFixed(1)}" fill="none" stroke="#4ade80" stroke-dasharray="4 3" stroke-width="1.1"/>`;
          for (let i = 0; i < Math.min(cnt, 100); i++) {
            const rad = (90 - i * (360 / cnt)) * Math.PI / 180;
            const bx = cx + rPcd * Math.cos(rad);
            const by = cy - rPcd * Math.sin(rad);
            out += `<circle cx="${bx.toFixed(1)}" cy="${by.toFixed(1)}" r="${rB.toFixed(1)}" fill="none" stroke="#22d3ee" stroke-width="1.6"/>`;
          }
          msg += ` • ${cnt} lỗ Ø${bd} (PCD ${pcd})`;
        }
      }
      out += `<text x="8" y="16" fill="#e2e8f0" font-size="11" font-family="Consolas">Ø${od}</text>`;
    } else if (state.activeShapeTab === "rect") {
      const rw = pNum("shRectW");
      const rh = pNum("shRectH");
      const cd = pNum("shRectCenterD");
      const cOffX = pNum("shRectCenterX");
      const cOffY = pNum("shRectCenterY");
      const bd = pNum("shRectBoltD");
      const mx = pNum("shRectMarginX");
      const my = pNum("shRectMarginY") > 0 ? pNum("shRectMarginY") : mx;
      if (rw <= 0 || rh <= 0) {
        note.textContent = "Nhập Chiều Rộng & Chiều Dài > 0 mm";
        svg.innerHTML = out;
        return;
      }
      const sc = Math.min(185 / rw, 122 / rh);
      const pw = rw * sc, ph = rh * sc;
      const x0 = cx - pw / 2, y0 = cy - ph / 2;
      out += `<rect x="${x0.toFixed(1)}" y="${y0.toFixed(1)}" width="${pw.toFixed(1)}" height="${ph.toFixed(1)}" fill="none" stroke="#c084fc" stroke-width="2"/>`;
      msg = `Tấm ${rw} × ${rh} mm`;

      if (cd > 0) {
        const hx = cOffX > 0 ? cOffX : rw / 2;
        const hy = cOffY > 0 ? cOffY : rh / 2;
        const rc = cd / 2;
        if (hx - rc <= 0 || hx + rc >= rw || hy - rc <= 0 || hy + rc >= rh) {
          warn = true; msg = "⚠ Lỗ giữa vượt ngoài tấm!";
        } else {
          const sx = x0 + hx * sc;
          const sy = (y0 + ph) - hy * sc; // Y measured from bottom edge
          const sr = Math.max(2.5, rc * sc);
          out += `<circle cx="${sx.toFixed(1)}" cy="${sy.toFixed(1)}" r="${sr.toFixed(1)}" fill="none" stroke="#f97316" stroke-width="1.8"/>`;
          out += `<line x1="${sx - sr - 5}" y1="${sy}" x2="${sx + sr + 5}" y2="${sy}" stroke="#38bdf8" stroke-dasharray="3 2" stroke-width="0.9"/>`;
          out += `<line x1="${sx}" y1="${sy - sr - 5}" x2="${sx}" y2="${sy + sr + 5}" stroke="#38bdf8" stroke-dasharray="3 2" stroke-width="0.9"/>`;
          msg += ` • Lỗ Ø${cd}`;
        }
      }
      if (bd > 0 && mx > 0) {
        const rb = bd / 2;
        if (mx - rb <= 0 || my - rb <= 0 || mx * 2 >= rw || my * 2 >= rh) {
          warn = true; msg = "⚠ 4 lỗ ốc góc vượt ngoài tấm!";
        } else {
          const sr = Math.max(2, rb * sc);
          const pts = [[mx, my], [rw - mx, my], [rw - mx, rh - my], [mx, rh - my]];
          out += `<rect x="${(x0 + mx * sc).toFixed(1)}" y="${(y0 + my * sc).toFixed(1)}" width="${((rw - 2 * mx) * sc).toFixed(1)}" height="${((rh - 2 * my) * sc).toFixed(1)}" fill="none" stroke="#f97316" stroke-dasharray="4 3" stroke-width="1"/>`;
          pts.forEach((p) => {
            out += `<circle cx="${(x0 + p[0] * sc).toFixed(1)}" cy="${(y0 + ph - p[1] * sc).toFixed(1)}" r="${sr.toFixed(1)}" fill="none" stroke="#22d3ee" stroke-width="1.6"/>`;
          });
          msg += ` • 4 lỗ Ø${bd} (mép ${mx}×${my})`;
        }
      }
      out += `<text x="${cx}" y="${(y0 + ph + 14).toFixed(1)}" text-anchor="middle" fill="#facc15" font-size="11" font-family="Consolas">Rộng ${rw}</text>`;
      out += `<text x="${(x0 + pw + 6).toFixed(1)}" y="${cy}" fill="#facc15" font-size="11" font-family="Consolas">Dài ${rh}</text>`;
    } else if (state.activeShapeTab === "triangle") {
      const s1 = pNum("shTriS1");
      const s2 = pNum("shTriS2");
      const single = $("shTriSingle") && $("shTriSingle").checked;
      if (s1 <= 0 || s2 <= 0) {
        note.textContent = "Nhập Cạnh 1 & Cạnh 2 > 0 mm";
        svg.innerHTML = out;
        return;
      }
      const sc = Math.min(180 / s2, 120 / s1);
      const pw = s2 * sc, ph = s1 * sc;
      const x0 = cx - pw / 2, y0 = cy - ph / 2;
      if (!single) {
        out += `<rect x="${x0.toFixed(1)}" y="${y0.toFixed(1)}" width="${pw.toFixed(1)}" height="${ph.toFixed(1)}" fill="none" stroke="#c084fc" stroke-width="2"/>`;
        out += `<line x1="${x0.toFixed(1)}" y1="${y0.toFixed(1)}" x2="${(x0 + pw).toFixed(1)}" y2="${(y0 + ph).toFixed(1)}" stroke="#22d3ee" stroke-width="2"/>`;
        msg = `Ke đôi ${s1} × ${s2} mm (2 ke + 1 đường chéo)`;
      } else {
        out += `<polygon points="${x0.toFixed(1)},${(y0 + ph).toFixed(1)} ${(x0 + pw).toFixed(1)},${(y0 + ph).toFixed(1)} ${x0.toFixed(1)},${y0.toFixed(1)}" fill="none" stroke="#c084fc" stroke-width="2"/>`;
        msg = `Ke đơn ${s1} × ${s2} mm`;
      }
      out += `<text x="${(x0 - 6).toFixed(1)}" y="${cy}" text-anchor="end" fill="#facc15" font-size="11" font-family="Consolas">C1: ${s1}</text>`;
      out += `<text x="${cx}" y="${(y0 + ph + 14).toFixed(1)}" text-anchor="middle" fill="#facc15" font-size="11" font-family="Consolas">Cạnh 2: ${s2}</text>`;
    } else if (state.activeShapeTab === "line") {
      const lx = pNum("shLineX");
      const ly = pNum("shLineY");
      if ($("btnLineOnlyH")) $("btnLineOnlyH").classList.toggle("active", lx > 0 && ly <= 0);
      if ($("btnLineOnlyV")) $("btnLineOnlyV").classList.toggle("active", ly > 0 && lx <= 0);

      if (lx < 0 || ly < 0) {
        warn = true;
        msg = "⚠ Kích thước Ngang / Dọc không được âm!";
      } else if (lx <= 0 && ly <= 0) {
        note.textContent = "Nhập kích thước Ngang hoặc Dọc > 0 mm";
        svg.innerHTML = out;
        return;
      } else if (ly <= 0) {
        // Horizontal line (Đường Ngang) matching user's AutoCAD diagram: red cut line + green top dimension bracket + yellow size!
        const x1 = 34, x2 = 226, yLine = 98, yDim = 66;
        out += `<line x1="${x1}" y1="${yLine}" x2="${x1}" y2="${yDim}" stroke="#22c55e" stroke-width="1.2"/>`;
        out += `<line x1="${x2}" y1="${yLine}" x2="${x2}" y2="${yDim}" stroke="#22c55e" stroke-width="1.2"/>`;
        out += `<line x1="${x1}" y1="${yDim}" x2="${x2}" y2="${yDim}" stroke="#22c55e" stroke-width="1.3"/>`;
        out += `<line x1="${x1}" y1="${yLine}" x2="${x2}" y2="${yLine}" stroke="#f97316" stroke-width="3.2" stroke-linecap="round"/>`;
        out += `<circle cx="${x1}" cy="${yLine}" r="3.5" fill="#fb923c"/>`;
        out += `<circle cx="${x2}" cy="${yLine}" r="3.5" fill="#fb923c"/>`;
        out += `<text x="${cx}" y="${yDim - 7}" text-anchor="middle" fill="#facc15" font-size="13.5" font-weight="bold" font-family="Consolas">${lx} mm</text>`;
        out += `<text x="${cx}" y="${yLine + 24}" text-anchor="middle" fill="#fb923c" font-size="13" font-weight="bold">↔ Đường Ngang (Trục X)</text>`;
        msg = `Đường Ngang dài ${lx} mm (Dọc = 0)`;
      } else if (lx <= 0) {
        // Vertical line (Đường Dọc) matching user's AutoCAD diagram: red cut line + green left dimension bracket + yellow size!
        const xLine = 148, xDim = 114, y1 = 18, y2 = 134;
        out += `<line x1="${xLine}" y1="${y1}" x2="${xDim}" y2="${y1}" stroke="#22c55e" stroke-width="1.2"/>`;
        out += `<line x1="${xLine}" y1="${y2}" x2="${xDim}" y2="${y2}" stroke="#22c55e" stroke-width="1.2"/>`;
        out += `<line x1="${xDim}" y1="${y1}" x2="${xDim}" y2="${y2}" stroke="#22c55e" stroke-width="1.3"/>`;
        out += `<line x1="${xLine}" y1="${y1}" x2="${xLine}" y2="${y2}" stroke="#f97316" stroke-width="3.2" stroke-linecap="round"/>`;
        out += `<circle cx="${xLine}" cy="${y1}" r="3.5" fill="#fb923c"/>`;
        out += `<circle cx="${xLine}" cy="${y2}" r="3.5" fill="#fb923c"/>`;
        out += `<text x="${xDim - 8}" y="${(y1 + y2) / 2 + 4}" text-anchor="end" fill="#facc15" font-size="13.5" font-weight="bold" font-family="Consolas">${ly} mm</text>`;
        out += `<text x="${cx}" y="155" text-anchor="middle" fill="#fb923c" font-size="13" font-weight="bold">↕ Đường Dọc (Trục Y)</text>`;
        msg = `Đường Dọc dài ${ly} mm (Ngang = 0)`;
      } else {
        // Both > 0: diagonal straight line with live X, Y and hypotenuse length
        const sc = Math.min(165 / lx, 105 / ly);
        const pw = Math.max(14, lx * sc);
        const ph = Math.max(14, ly * sc);
        const x0 = cx - pw / 2, y0 = cy + ph / 2 - 4;
        const x1 = x0 + pw, y1 = y0 - ph;
        const diag = Math.sqrt(lx * lx + ly * ly).toFixed(1);
        out += `<line x1="${x0.toFixed(1)}" y1="${y0.toFixed(1)}" x2="${x1.toFixed(1)}" y2="${y0.toFixed(1)}" stroke="#22c55e" stroke-dasharray="4 3" stroke-width="1.2"/>`;
        out += `<line x1="${x1.toFixed(1)}" y1="${y0.toFixed(1)}" x2="${x1.toFixed(1)}" y2="${y1.toFixed(1)}" stroke="#22c55e" stroke-dasharray="4 3" stroke-width="1.2"/>`;
        out += `<line x1="${x0.toFixed(1)}" y1="${y0.toFixed(1)}" x2="${x1.toFixed(1)}" y2="${y1.toFixed(1)}" stroke="#f97316" stroke-width="3" stroke-linecap="round"/>`;
        out += `<circle cx="${x0.toFixed(1)}" cy="${y0.toFixed(1)}" r="3.2" fill="#fb923c"/>`;
        out += `<circle cx="${x1.toFixed(1)}" cy="${y1.toFixed(1)}" r="3.2" fill="#fb923c"/>`;
        out += `<text x="${cx}" y="${(y0 + 15).toFixed(1)}" text-anchor="middle" fill="#facc15" font-size="11.5" font-family="Consolas">Ngang: ${lx} mm</text>`;
        out += `<text x="${(x1 + 6).toFixed(1)}" y="${((y0 + y1) / 2 + 4).toFixed(1)}" fill="#facc15" font-size="11.5" font-family="Consolas">Dọc: ${ly}</text>`;
        out += `<text x="${(x0 + pw * 0.42).toFixed(1)}" y="${(y0 - ph * 0.56 - 6).toFixed(1)}" text-anchor="end" fill="#fb923c" font-size="12" font-weight="bold" font-family="Consolas">L=${diag}mm</text>`;
        msg = `Đường chéo ${lx}×${ly} mm (dài ${diag} mm) • Để 1 ô = 0 cho đường thẳng đứng/ngang`;
      }
    }

    svg.innerHTML = out;
    if (note) {
      note.textContent = msg;
      note.style.color = warn ? "#fbbf24" : "#94a3b8";
    }
  }

  async function submitCreateShape() {
    const kind = state.activeShapeTab;
    const zeroRef = state.shapeZeroRef || "none";
    let payload = { kind, zeroRef };
    if (kind === "circle") {
      payload.outerD = pNum("shCirOuter");
      payload.innerD = pNum("shCirInner");
      payload.boltCount = Math.floor(pNum("shCirBolts"));
      payload.boltHoleD = pNum("shCirBoltD");
      payload.pcd = pNum("shCirPcd");
    } else if (kind === "rect") {
      payload.width = pNum("shRectW");
      payload.height = pNum("shRectH");
      payload.centerHoleD = pNum("shRectCenterD");
      payload.centerX = pNum("shRectCenterX");
      payload.centerY = pNum("shRectCenterY");
      payload.boltHoleD = pNum("shRectBoltD");
      payload.boltMarginX = pNum("shRectMarginX");
      payload.boltMarginY = pNum("shRectMarginY");
    } else if (kind === "triangle") {
      payload.side1 = pNum("shTriS1");
      payload.side2 = pNum("shTriS2");
      payload.singleOnly = !!($("shTriSingle") && $("shTriSingle").checked);
    } else if (kind === "line") {
      payload.horizontal = pNum("shLineX");
      payload.vertical = pNum("shLineY");
    }

    haptic(25);
    $("btnShapeCreate").disabled = true;
    $("btnShapeCreate").textContent = "⏳ Đang tạo & nạp...";
    try {
      const r = await apiJson("/api/shape/create", payload);
      if (r.ok) {
        closeModal("modalCreateShape");
        showToast("✅ " + (r.message || "Đã tạo hình & nạp lên 2DCutAhead!"));
      } else {
        showToast("❌ " + (r.error || "Không tạo được hình"));
      }
    } catch (e) {
      showToast("❌ Lỗi: " + e.message);
    } finally {
      $("btnShapeCreate").disabled = false;
      $("btnShapeCreate").textContent = "✨ Tạo & Nạp 2DCutAhead";
    }
  }

  function openModal(id) {
    const el = $(id);
    if (el) el.classList.remove("hidden");
    if (id === "modalCreateShape") renderShapePreview();
  }

  function closeModal(id) {
    const el = $(id);
    if (el) el.classList.add("hidden");
    if (id === "modalEdge") {
      stopEdgeJog();
      if (state.modHeld[31]) setModHold(31, false);
    }
  }

  // ==================== SETTINGS & GITHUB UPDATE ====================
  async function loadSettings() {
    try {
      const [sRes, iRes] = await Promise.all([apiJson("/api/settings"), apiJson("/api/server-info")]);
      if (sRes.ok && sRes.settings) {
        const s = sRes.settings;
        $("cfgUploadDir").value = s.uploadDir || "F:\\File Cat";
        $("cfgProcessDir").value = s.processDir || "D:\\SAT OXY\\SAT OXY\\SAT OXY\\THONG SO CAT 12 KW RAYTOOL\\OXY";
        $("cfgTgEnabled").checked = !!s.telegramEnabled;
        $("cfgTgToken").value = s.telegramBotToken || "";
        $("cfgTgChatId").value = s.telegramChatId || "";
        $("cfgGithubRepo").value = s.githubRepo || localStorage.getItem("cnc_github_repo") || "nhtu1997/remote-2dcutahead";
        if ($("cfgSafeTlX")) $("cfgSafeTlX").value = s.safeTopLeftX !== undefined ? s.safeTopLeftX : 0;
        if ($("cfgSafeTlY")) $("cfgSafeTlY").value = s.safeTopLeftY !== undefined ? s.safeTopLeftY : 0;
        if ($("cfgSafeTrX")) $("cfgSafeTrX").value = s.safeTopRightX !== undefined ? s.safeTopRightX : 2050;
        if ($("cfgSafeTrY")) $("cfgSafeTrY").value = s.safeTopRightY !== undefined ? s.safeTopRightY : 0;
        if ($("cfgSafeBlX")) $("cfgSafeBlX").value = s.safeBottomLeftX !== undefined ? s.safeBottomLeftX : 0;
        if ($("cfgSafeBlY")) $("cfgSafeBlY").value = s.safeBottomLeftY !== undefined ? s.safeBottomLeftY : 6200;
        if ($("cfgSafeBrX")) $("cfgSafeBrX").value = s.safeBottomRightX !== undefined ? s.safeBottomRightX : 2050;
        if ($("cfgSafeBrY")) $("cfgSafeBrY").value = s.safeBottomRightY !== undefined ? s.safeBottomRightY : 6200;
        if ($("cfgSafeRoX")) $("cfgSafeRoX").value = s.safeRoX !== undefined ? s.safeRoX : 269.54;
        if ($("cfgSafeRoY")) $("cfgSafeRoY").value = s.safeRoY !== undefined ? s.safeRoY : 286.21;
        if ($("cfgAutoLaunch2DCut")) $("cfgAutoLaunch2DCut").checked = s.autoLaunch2DCut !== false;
        if ($("cfgAutoLaunchDelay")) $("cfgAutoLaunchDelay").value = s.autoLaunchDelaySec !== undefined ? s.autoLaunchDelaySec : 6;
        if ($("cfgAutoConfirmBpTips")) $("cfgAutoConfirmBpTips").checked = s.autoConfirmBreakpointTips !== false;
        if ($("cfgUseOpcUa")) $("cfgUseOpcUa").checked = !!s.useOpcUa;
        if ($("cfgOpcUaUrl")) $("cfgOpcUaUrl").value = s.opcUaUrl || "opc.tcp://127.0.0.1:4840/EMServer";
      }
      if (iRes) renderServerIpInfo(iRes);
    } catch (_) {}
  }

  function renderServerIpInfo(info) {
    const ips = (info.ips || []).map((ip) => `http://${ip}:${info.port}`).join(" | ");
    $("serverIpInfo").innerHTML =
      `Server v${escapeHtml(info.version || "1.1.0")} • Quyền Admin: <strong>${info.isAdmin ? "Có" : "Không"}</strong><br>` +
      `IP máy CNC: <code>${escapeHtml(ips || "--")}</code>` +
      (info.tailscaleIp ? `<br>Tailscale 4G: <code>http://${escapeHtml(info.tailscaleIp)}:${info.port}</code>` : "<br>Tailscale: chưa kết nối");
  }

  async function saveSettings() {
    const repo = $("cfgGithubRepo").value.trim();
    localStorage.setItem("cnc_github_repo", repo);
    state.lanUrl = $("cfgLanUrl").value.trim().replace(/\/+$/, "");
    state.tailscaleUrl = $("cfgTailscaleUrl").value.trim().replace(/\/+$/, "");
    localStorage.setItem("cnc_lan_url", state.lanUrl);
    localStorage.setItem("cnc_tailscale_url", state.tailscaleUrl);

    const payload = {
      uploadDir: $("cfgUploadDir").value.trim(),
      processDir: $("cfgProcessDir").value.trim(),
      telegramEnabled: $("cfgTgEnabled").checked,
      telegramBotToken: $("cfgTgToken").value.trim(),
      telegramChatId: $("cfgTgChatId").value.trim(),
      githubRepo: repo,
      safeTopLeftX: parseFloat($("cfgSafeTlX").value) || 0,
      safeTopLeftY: parseFloat($("cfgSafeTlY").value) || 0,
      safeTopRightX: parseFloat($("cfgSafeTrX").value) || 0,
      safeTopRightY: parseFloat($("cfgSafeTrY").value) || 0,
      safeBottomLeftX: parseFloat($("cfgSafeBlX").value) || 0,
      safeBottomLeftY: parseFloat($("cfgSafeBlY").value) || 0,
      safeBottomRightX: parseFloat($("cfgSafeBrX").value) || 0,
      safeBottomRightY: parseFloat($("cfgSafeBrY").value) || 0,
      safeRoX: $("cfgSafeRoX") ? (parseFloat($("cfgSafeRoX").value) || 269.54) : 269.54,
      safeRoY: $("cfgSafeRoY") ? (parseFloat($("cfgSafeRoY").value) || 286.21) : 286.21,
      autoLaunch2DCut: $("cfgAutoLaunch2DCut") ? !!$("cfgAutoLaunch2DCut").checked : true,
      autoLaunchDelaySec: $("cfgAutoLaunchDelay") ? (parseInt($("cfgAutoLaunchDelay").value, 10) || 6) : 6,
      autoConfirmBreakpointTips: $("cfgAutoConfirmBpTips") ? !!$("cfgAutoConfirmBpTips").checked : true,
      useOpcUa: !!($("cfgUseOpcUa") && $("cfgUseOpcUa").checked),
      opcUaUrl: $("cfgOpcUaUrl") ? $("cfgOpcUaUrl").value.trim() : "opc.tcp://127.0.0.1:4840/EMServer"
    };
    const np = $("cfgNewPin").value.trim();
    if (np.length >= 4) payload.newPin = np;

    try {
      const r = await apiJson("/api/settings", payload);
      if (r.ok) {
        $("cfgNewPin").value = "";
        $("settingsStatus").textContent = "✅ Đã lưu cài đặt thành công!";
        showToast("Đã lưu cài đặt");
      }
    } catch (e) {
      $("settingsStatus").textContent = "❌ Lỗi lưu cài đặt: " + e.message;
    }
  }

  async function testTelegram() {
    $("settingsStatus").textContent = "Đang gửi tin nhắn thử tới Telegram...";
    try {
      const r = await apiJson("/api/telegram/test", {
        telegramBotToken: $("cfgTgToken").value.trim(),
        telegramChatId: $("cfgTgChatId").value.trim()
      });
      $("settingsStatus").textContent = r.ok ? "✅ Gửi Telegram thành công! Hãy kiểm tra điện thoại." : ("❌ Thất bại: " + (r.detail || r.error));
    } catch (e) {
      $("settingsStatus").textContent = "❌ Lỗi: " + e.message;
    }
  }

  async function checkGithubUpdate() {
    const repo = $("cfgGithubRepo").value.trim() || localStorage.getItem("cnc_github_repo") || "nhtu1997/remote-2dcutahead";
    const box = $("updateBox");
    box.classList.remove("hidden");
    localStorage.setItem("cnc_github_repo", repo);
    box.innerHTML = "⏳ Đang kiểm tra bản mới trên GitHub...";

    try {
      const res = await fetch(`https://api.github.com/repos/${repo}/releases/latest`, {
        headers: { "Accept": "application/vnd.github+json" }
      });
      if (!res.ok) throw new Error("Không tìm thấy bản phát hành (Release) trên kho " + repo);
      const rel = await res.json();
      const latestTag = (rel.tag_name || "").replace(/^v/i, "");
      const currentVer = getInstalledVersion().replace(/^v/i, "");
      const apkAsset = (rel.assets || []).find((a) => a.name && a.name.toLowerCase().endsWith(".apk"));

      if (!apkAsset) {
        box.innerHTML = `Tìm thấy bản <strong>v${escapeHtml(latestTag)}</strong> nhưng chưa có file .apk đính kèm.`;
        return;
      }

      const isNewer = compareVersions(latestTag, currentVer) > 0;
      box.innerHTML =
        `<div>Phiên bản mới nhất: <strong>v${escapeHtml(latestTag)}</strong> (Hiện tại: v${escapeHtml(currentVer)})</div>` +
        `<div class="info-note">${escapeHtml(rel.name || "")} ${escapeHtml((rel.body || "").slice(0, 220))}</div>` +
        `<div class="btn-row"><button id="btnDoApkUpdate" class="btn btn-primary btn-sm">${isNewer ? "⬇ Tải & Cập nhật ngay" : "⬇ Tải lại bản này"}</button></div>` +
        `<div id="apkDownloadProg" class="info-note"></div>`;

      $("btnDoApkUpdate").onclick = () => {
        if (isAndroid && window.AndroidBridge.downloadAndInstallApk) {
          $("apkDownloadProg").textContent = "⏳ Đang tải file cập nhật APK...";
          window.AndroidBridge.downloadAndInstallApk(apkAsset.browser_download_url, apkAsset.name);
        } else {
          window.open(apkAsset.browser_download_url, "_blank");
        }
      };
    } catch (e) {
      box.innerHTML = "❌ " + escapeHtml(e.message);
    }
  }

  window.onApkDownloadProgress = function (pct, msg) {
    const el = $("apkDownloadProg");
    if (el) el.textContent = msg ? msg : `⏳ Đang tải cập nhật: ${pct}%`;
  };

  function compareVersions(a, b) {
    const pa = a.split(".").map((x) => parseInt(x, 10) || 0);
    const pb = b.split(".").map((x) => parseInt(x, 10) || 0);
    for (let i = 0; i < Math.max(pa.length, pb.length); i++) {
      const diff = (pa[i] || 0) - (pb[i] || 0);
      if (diff !== 0) return diff;
    }
    return 0;
  }

  function escapeHtml(s) {
    return String(s || "").replace(/[&<>"']/g, (c) => ({ "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;", "'": "&#39;" }[c]));
  }

  function formatBytes(b) {
    if (b < 1024) return b + " B";
    if (b < 1024 * 1024) return (b / 1024).toFixed(1) + " KB";
    return (b / (1024 * 1024)).toFixed(2) + " MB";
  }

  // ==================== WIRE EVENTS ====================
  function initEvents() {
    $("btnLogin").onclick = doLogin;
    $("loginPin").addEventListener("keydown", (e) => { if (e.key === "Enter") doLogin(); });

    $("btnQuickStop").onclick = () => {
      if (state.safeMoveRunning) cancelSafeMove();
      tapKey(3, null, false);
    };
    $("btnBannerClearAlarm").onclick = () => tapKey(6, null, false);
    if ($("btnCancelSafeMove")) $("btnCancelSafeMove").onclick = cancelSafeMove;
    if ($("btnModalCancelSafe")) $("btnModalCancelSafe").onclick = () => { closeModal("modalSafePos"); cancelSafeMove(); };
    $("btnReleaseAll").onclick = releaseAllKeys;

    // Dedicated Fn HOLD button (multitouch safe!)
    const btnFn = $("btnFnHold");
    btnFn.addEventListener("pointerdown", (e) => {
      e.preventDefault();
      btnFn._pid = e.pointerId;
      try { btnFn.setPointerCapture(e.pointerId); } catch (_) {}
      setFnHold(true);
    });
    const endFnHold = (e) => {
      if (btnFn._pid !== undefined && e.pointerId !== btnFn._pid) return;
      btnFn._pid = undefined;
      e.preventDefault();
      setFnHold(false);
    };
    btnFn.addEventListener("pointerup", endFnHold);
    btnFn.addEventListener("pointercancel", endFnHold);
    btnFn.addEventListener("lostpointercapture", endFnHold);

    // One-shot tap buttons: fire on pointerdown for instant hardware-remote feel (keep Start & CAP Calib on click for scroll/tap safety)
    document.querySelectorAll("[data-tap]").forEach((btn) => {
      const idx = Number(btn.dataset.tap);
      const needFn = btn.dataset.needFn === "1";
      const confirmKind = btn.dataset.confirm || null;
      if (confirmKind === "start" || confirmKind === "calib") {
        btn.addEventListener("click", () => tapKey(idx, confirmKind, needFn));
      } else {
        btn.addEventListener("pointerdown", (e) => {
          e.preventDefault();
          tapKey(idx, confirmKind, needFn);
        });
      }
    });

    // Press-and-hold Modifier buttons (Fast=27, Step=31) — works multitouch alongside Jog arrows!
    document.querySelectorAll("[data-mod-hold]").forEach((btn) => {
      const idx = Number(btn.dataset.modHold);
      btn.addEventListener("pointerdown", (e) => {
        e.preventDefault();
        btn._pid = e.pointerId;
        try { btn.setPointerCapture(e.pointerId); } catch (_) {}
        setModHold(idx, true, btn);
      });
      const endMod = (e) => {
        if (btn._pid !== undefined && e.pointerId !== btn._pid) return;
        btn._pid = undefined;
        e.preventDefault();
        setModHold(idx, false, btn);
      };
      btn.addEventListener("pointerup", endMod);
      btn.addEventListener("pointercancel", endMod);
      btn.addEventListener("lostpointercapture", endMod);
    });

    // Hold buttons (Jog X/Y/Z, Back, Forward) — multitouch isolated per pointerId!
    document.querySelectorAll("[data-hold]").forEach((btn) => {
      const idx = Number(btn.dataset.hold);
      btn.addEventListener("pointerdown", (e) => {
        e.preventDefault();
        btn._pid = e.pointerId;
        try { btn.setPointerCapture(e.pointerId); } catch (_) {}
        startHold(idx, btn);
      });
      const endFn = (e) => {
        if (btn._pid !== undefined && e.pointerId !== btn._pid) return;
        btn._pid = undefined;
        e.preventDefault();
        stopHold(idx);
      };
      btn.addEventListener("pointerup", endFn);
      btn.addEventListener("pointercancel", endFn);
      btn.addEventListener("lostpointercapture", endFn);
    });

    window.addEventListener("blur", () => { stopHold(); stopEdgeJog(); setModHold(27, false); setModHold(31, false); setFnHold(false); });
    document.addEventListener("visibilitychange", () => { if (document.hidden) { stopHold(); stopEdgeJog(); setModHold(27, false); setModHold(31, false); setFnHold(false); } });

    // Bottom Navigation
    document.querySelectorAll(".nav-btn").forEach((btn) => {
      btn.addEventListener("click", () => {
        const tab = btn.dataset.tab;
        state.activeTab = tab;
        document.querySelectorAll(".nav-btn").forEach((b) => b.classList.toggle("active", b === btn));
        document.querySelectorAll(".tab-page").forEach((p) => p.classList.toggle("active", p.id === "tab-" + tab));

        if (tab === "files") { loadFiles(); loadSteelFiles(); }
        if (tab === "alerts") {
          state.unreadAlerts = 0;
          updateAlertBadge();
          loadAlerts(true);
        }
        if (tab === "settings") loadSettings();
        if (tab !== "screen") stopScreenStream();
      });
    });

    // Subtabs inside Files/Steel
    document.querySelectorAll("[data-subtab]").forEach((btn) => {
      btn.addEventListener("click", () => {
        const sub = btn.dataset.subtab;
        document.querySelectorAll("[data-subtab]").forEach((b) => b.classList.toggle("active", b === btn));
        $("subtab-drawings").classList.toggle("hidden", sub !== "drawings");
        $("subtab-steel").classList.toggle("hidden", sub !== "steel");
        if (sub === "steel") loadSteelFiles();
      });
    });

    // Live Screen
    $("btnScreenToggle").onclick = () => {
      if (state.screenStreaming) stopScreenStream();
      else startScreenStream();
    };
    $("selScreenQuality").addEventListener("change", restartScreenIfRunning);
    $("selScreenFps").addEventListener("change", restartScreenIfRunning);
    $("btnScreenFullscreen").onclick = enterScreenFullscreen;
    $("btnExitFullscreen").onclick = exitScreenFullscreen;
    $("btnFocus2D").onclick = async () => {
      await apiJson("/api/window/focus", {});
      showToast("Đã đưa 2DCutAhead2.0 lên trước");
    };
    document.querySelectorAll("[data-mousemode]").forEach((chip) => {
      chip.addEventListener("click", () => {
        state.mouseMode = chip.dataset.mousemode;
        document.querySelectorAll("[data-mousemode]").forEach((c) => c.classList.toggle("active", c === chip));
      });
    });

    const img = $("screenCanvas");
    img.addEventListener("pointerdown", (e) => {
      if (state.mouseMode === "view") return;
      e.preventDefault();
      const c = getNormCoords(e);
      showRipple(c.px, c.py);
      haptic(15);
      if (state.mouseMode === "drag") {
        state.isDragging = true;
        try { img.setPointerCapture(e.pointerId); } catch (_) {}
        sendMouse("down", c.nx, c.ny);
      } else {
        sendMouse(state.mouseMode, c.nx, c.ny);
      }
    });
    img.addEventListener("pointermove", (e) => {
      if (!state.isDragging) return;
      const c = getNormCoords(e);
      sendMouse("move", c.nx, c.ny);
    });
    const endDrag = (e) => {
      if (!state.isDragging) return;
      state.isDragging = false;
      const c = getNormCoords(e);
      sendMouse("up", c.nx, c.ny);
    };
    img.addEventListener("pointerup", endDrag);
    img.addEventListener("pointercancel", endDrag);

    document.querySelectorAll("[data-hotkey]").forEach((btn) => {
      btn.addEventListener("click", async () => {
        haptic(15);
        await apiJson("/api/keyboard", { action: "shortcut", value: btn.dataset.hotkey });
        showToast("Đã gửi " + btn.dataset.hotkey);
      });
    });
    $("btnWheelUp").onclick = () => sendMouse("wheel", 0.5, 0.5, 120);
    $("btnWheelDown").onclick = () => sendMouse("wheel", 0.5, 0.5, -120);
    $("btnSendText").onclick = async () => {
      const txt = $("inpRemoteText").value;
      if (!txt) return;
      await apiJson("/api/keyboard", { action: "text", value: txt });
      $("inpRemoteText").value = "";
      showToast("Đã gửi nội dung");
    };

    // Screen compact options drawer toggle
    $("btnToggleScreenOpts").onclick = () => {
      const d = $("screenOptsDrawer");
      const open = d.classList.toggle("hidden");
      $("btnToggleScreenOpts").textContent = open ? "⚙ Tùy chọn ▾" : "⚙ Tùy chọn ▴";
    };

    // Files & Steel
    $("btnRefreshFiles").onclick = () => loadFiles();
    $("selFileExt").value = state.fileExtFilter;
    $("selFileExt").addEventListener("change", () => loadFiles());
    $("btnRefreshSteel").onclick = () => loadSteelFiles();
    $("btnPickUpload").onclick = () => $("fileInput").click();
    $("fileInput").addEventListener("change", (e) => uploadSelectedFiles(e.target.files));
    $("inpFileSearch").addEventListener("input", renderFileList);
    $("inpSteelSearch").addEventListener("input", renderSteelList);
    $("btnNewFolder").onclick = async () => {
      const name = prompt("Nhập tên thư mục mới:");
      if (!name || !name.trim()) return;
      const rel = state.currentSubdir ? (state.currentSubdir + "/" + name.trim()) : name.trim();
      const r = await apiJson("/api/files/mkdir", { path: rel });
      if (r.ok) { showToast("Đã tạo thư mục"); loadFiles(); }
    };

    // Alerts & Logs
    $("btnClearAlerts").onclick = async () => {
      await apiJson("/api/alerts/clear", {});
      renderAlerts([]);
      showToast("Đã xóa lịch sử thông báo");
    };
    $("btnRefreshLogs").onclick = loadLogs;

    // Workflow modals & buttons
    document.querySelectorAll("[data-open-modal]").forEach((btn) => {
      btn.addEventListener("click", () => openModal(btn.dataset.openModal));
    });
    document.querySelectorAll("[data-close-modal]").forEach((btn) => {
      btn.addEventListener("click", () => closeModal(btn.dataset.closeModal));
    });
    ["modalSafePos", "modalReturnOriginRo", "modalCreateShape", "modalZeroRef", "modalScale", "modalTransform", "modalEdge"].forEach((mid) => {
      const m = $(mid);
      if (m) m.addEventListener("click", (e) => { if (e.target === m) closeModal(mid); });
    });

    if ($("btnBannerLaunch2D")) $("btnBannerLaunch2D").onclick = launch2DCutAhead;
    if ($("btnModalLaunch2D")) $("btnModalLaunch2D").onclick = () => { closeModal("modalReturnOriginRo"); launch2DCutAhead(); };
    if ($("btnRunRoAndOrigin")) $("btnRunRoAndOrigin").onclick = () => triggerReturnOriginRo(true);
    if ($("btnRunOriginOnly")) $("btnRunOriginOnly").onclick = () => triggerReturnOriginRo(false);
    if ($("btnRunMoveRoOnly")) $("btnRunMoveRoOnly").onclick = () => { closeModal("modalReturnOriginRo"); triggerSafeMove("ro"); };
    if ($("btnModalCancelRo")) $("btnModalCancelRo").onclick = () => { closeModal("modalReturnOriginRo"); cancelSafeMove(); };

    $("btnWfNew").onclick = () => runWorkflow("new");
    $("btnWfLayer").onclick = () => runWorkflow("open-layer");
    $("btnWfGoFiles").onclick = () => {
      const fTab = document.querySelector('.nav-btn[data-tab="files"]');
      if (fTab) fTab.click();
    };

    // Active Safe Point Auto-Move buttons (4 corners)
    document.querySelectorAll("[data-safepos]").forEach((btn) => {
      btn.addEventListener("click", () => triggerSafeMove(btn.dataset.safepos));
    });

    // Parametric Shape Builder tabs, 9-button Zero Ref grid, live preview & submit
    document.querySelectorAll("[data-shapetab]").forEach((btn) => {
      btn.addEventListener("click", () => switchShapeTab(btn.dataset.shapetab));
    });
    document.querySelectorAll("[data-shape-zref]").forEach((btn) => {
      btn.addEventListener("click", () => {
        haptic(15);
        setShapeZeroRef(btn.dataset.shapeZref);
      });
    });
    setShapeZeroRef("Center");
    [
      "shCirOuter", "shCirInner", "shCirBolts", "shCirBoltD", "shCirPcd",
      "shRectW", "shRectH", "shRectCenterD", "shRectCenterX", "shRectCenterY", "shRectBoltD", "shRectMarginX", "shRectMarginY",
      "shTriS1", "shTriS2", "shLineX", "shLineY"
    ].forEach((id) => {
      const el = $(id);
      if (el) el.addEventListener("input", renderShapePreview);
    });
    if ($("btnLineOnlyH")) $("btnLineOnlyH").onclick = () => {
      haptic(15);
      const curX = pNum("shLineX");
      const curY = pNum("shLineY");
      if (curX <= 0) $("shLineX").value = curY > 0 ? String(curY) : "1000";
      $("shLineY").value = "0";
      renderShapePreview();
    };
    if ($("btnLineOnlyV")) $("btnLineOnlyV").onclick = () => {
      haptic(15);
      const curX = pNum("shLineX");
      const curY = pNum("shLineY");
      if (curY <= 0) $("shLineY").value = curX > 0 ? String(curX) : "1000";
      $("shLineX").value = "0";
      renderShapePreview();
    };
    if ($("shTriSingle")) $("shTriSingle").addEventListener("change", renderShapePreview);
    if ($("btnShapeCreate")) $("btnShapeCreate").onclick = submitCreateShape;

    // OPC UA connection test
    if ($("btnTestOpcUa")) {
      $("btnTestOpcUa").onclick = async () => {
        $("opcUaStatus").textContent = "⏳ Đang kiểm tra kết nối OPC UA...";
        try {
          const r = await apiJson("/api/opcua/test", { opcUaUrl: $("cfgOpcUaUrl").value.trim() });
          $("opcUaStatus").textContent = (r.ok ? "✅ " : "❌ ") + (r.message || "");
        } catch (e) {
          $("opcUaStatus").textContent = "❌ Lỗi: " + e.message;
        }
      };
    }

    // Zero Ref 9 points
    document.querySelectorAll("[data-zeroref]").forEach((btn) => {
      btn.addEventListener("click", async () => {
        closeModal("modalZeroRef");
        await runWorkflow("zero-ref", { position: btn.dataset.zeroref, openOnly: false });
      });
    });
    $("btnZeroRefOpenOnly").onclick = async () => {
      closeModal("modalZeroRef");
      await runWorkflow("zero-ref", { openOnly: true });
    };

    // Scale
    $("btnScaleOpenOnly").onclick = async () => {
      closeModal("modalScale");
      await runWorkflow("scale", { openOnly: true });
    };
    $("btnScaleApply").onclick = async () => {
      const w = $("inpScaleW").value.trim();
      const h = $("inpScaleH").value.trim();
      const toggleLock = $("chkScaleToggleLock").checked;
      const center = $("selScaleCenter").value;
      if (!w && !h) { showToast("Hãy nhập ít nhất chiều rộng X hoặc chiều cao Y"); return; }
      closeModal("modalScale");
      await runWorkflow("scale", { width: w, height: h, toggleLock, center, openOnly: false });
    };

    // Transform
    document.querySelectorAll("[data-transform]").forEach((btn) => {
      btn.addEventListener("click", async () => {
        await runWorkflow("transform", { op: btn.dataset.transform });
      });
    });

    // Edge Detect tabs, buttons & modal Jog pad
    document.querySelectorAll("[data-edgetab]").forEach((btn) => {
      btn.addEventListener("click", () => switchEdgeTab(btn.dataset.edgetab));
    });
    document.querySelectorAll("[data-edge]").forEach((btn) => {
      btn.addEventListener("click", async () => {
        const m = btn.dataset.edge;
        if (m === "auto_run" || m === "disc_run") closeModal("modalEdge");
        await runWorkflow("edge-detect", { mode: m });
      });
    });
    document.querySelectorAll("[data-edge-jog]").forEach((btn) => {
      const dir = btn.dataset.edgeJog;
      btn.addEventListener("pointerdown", (e) => {
        e.preventDefault();
        btn._pid = e.pointerId;
        try { btn.setPointerCapture(e.pointerId); } catch (_) {}
        startEdgeJog(dir, btn);
      });
      const endEj = (e) => {
        if (btn._pid !== undefined && e.pointerId !== btn._pid) return;
        btn._pid = undefined;
        e.preventDefault();
        stopEdgeJog(dir);
      };
      btn.addEventListener("pointerup", endEj);
      btn.addEventListener("pointercancel", endEj);
      btn.addEventListener("lostpointercapture", endEj);
    });

    // Settings
    $("cfgConfirmStart").addEventListener("change", () => {
      state.confirmStart = $("cfgConfirmStart").checked;
      localStorage.setItem("cnc_confirm_start", String(state.confirmStart));
    });
    $("btnSaveSettings").onclick = saveSettings;
    $("btnTestTelegram").onclick = testTelegram;
    $("btnCheckUpdate").onclick = checkGithubUpdate;
    $("btnLogout").onclick = () => logout(false);
    $("btnUseLan").onclick = () => switchServer($("cfgLanUrl").value.trim());
    $("btnUseTailscale").onclick = () => switchServer($("cfgTailscaleUrl").value.trim());
    if ($("btnResetSteps")) $("btnResetSteps").onclick = resetVerifiedSteps;
    if ($("btnDismissVerified")) {
      const handleDismiss = (e) => {
        e.preventDefault();
        e.stopPropagation();
        haptic(15);
        dismissVerifiedBanner(_lastSeenVerifiedKey);
      };
      $("btnDismissVerified").addEventListener("pointerdown", handleDismiss);
      $("btnDismissVerified").addEventListener("click", handleDismiss);
    }
    if ($("verifiedBanner")) $("verifiedBanner").onclick = (e) => {
      if (e.target && e.target.closest && e.target.closest("#btnDismissVerified")) return;
      dismissVerifiedBanner(_lastSeenVerifiedKey);
      const navAlerts = document.querySelector('.nav-btn[data-tab="alerts"]');
      if (navAlerts) navAlerts.click();
    };
  }

  function switchServer(newUrl) {
    if (!newUrl) { showToast("Vui lòng nhập địa chỉ Server trước"); return; }
    state.serverUrl = newUrl.replace(/\/+$/, "");
    localStorage.setItem("cnc_server_url", state.serverUrl);
    logout(true);
    $("loginServerUrl").value = state.serverUrl;
    showToast("Đã chuyển sang " + state.serverUrl + " — hãy bấm Đăng nhập");
  }

  initEvents();
  $("loginServerUrl").value = state.serverUrl;
  $("loginPin").value = state.rememberPin ? (state.savedPin || DEFAULT_PIN) : "";
  if ($("chkRememberPin")) $("chkRememberPin").checked = state.rememberPin;
  renderQuickServerButtons();

  // Auto-login seamlessly if token saved OR remembered PIN (unless user explicitly logged out)
  (async function autoBoot() {
    if (state.manualLogout || !state.serverUrl) return;
    if (state.token) {
      try {
        await apiJson("/api/status");
        syncNativeMonitor();
        enterMainApp();
        return;
      } catch (_) {}
    }
    if (state.rememberPin && state.savedPin) {
      const ok = await tryAutoRelogin();
      if (ok) enterMainApp();
    }
  })();
})();
