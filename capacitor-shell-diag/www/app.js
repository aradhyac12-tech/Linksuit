// LinkSuite Companion - real pairing + clipboard sync, backed by the
// LinkSuite native plugin (com.linksuite.app.plugin.LinkSuitePlugin).
document.addEventListener("DOMContentLoaded", function () {
  var LinkSuite = window.Capacitor && window.Capacitor.Plugins && window.Capacitor.Plugins.LinkSuite;

  var statusBadge = document.getElementById("statusBadge");
  var pairForm = document.getElementById("pairForm");
  var pairedPanel = document.getElementById("pairedPanel");
  var connectedPanel = document.getElementById("connectedPanel");
  var pairedDeviceId = document.getElementById("pairedDeviceId");
  var pairedHost = document.getElementById("pairedHost");
  var lastReceived = document.getElementById("lastReceived");
  var lastReceivedText = document.getElementById("lastReceivedText");
  var log = document.getElementById("log");

  // ---- Home tile navigation ----
  // Home (the sliders + power card, Clipboard sync, and PC unlock setup) always stays visible; the
  // tiles below it each open one feature's cards full-screen-ish, with Trackpad and Keyboard as their
  // own separate tiles rather than sharing one. There's no real history/routing here on purpose -
  // every page is one tap from Home via its own back button, so there's nothing to get lost in.
  var tabTiles = document.getElementById("tabTiles");
  var tabPages = document.querySelectorAll(".tab-page");
  function showTab(slug) {
    tabTiles.style.display = slug ? "none" : "";
    Array.prototype.forEach.call(tabPages, function (page) {
      page.classList.toggle("hidden", page.getAttribute("data-tab-page") !== slug);
    });
  }
  if (tabTiles) {
    Array.prototype.forEach.call(tabTiles.querySelectorAll(".tab-tile"), function (btn) {
      btn.addEventListener("click", function () { showTab(btn.getAttribute("data-tab-target")); });
    });
    Array.prototype.forEach.call(document.querySelectorAll("[data-tab-back]"), function (btn) {
      btn.addEventListener("click", function () { showTab(null); });
    });
  }

  function logLine(text) {
    var p = document.createElement("div");
    p.className = "log-line";
    p.textContent = text;
    log.prepend(p);
  }

  function setBadge(text, cls) {
    statusBadge.textContent = text;
    statusBadge.className = "badge " + cls;
  }

  if (!LinkSuite) {
    setBadge("Plugin unavailable", "badge-unpaired");
    logLine("LinkSuite native plugin was not found - this build was not packaged correctly.");
    return;
  }

  var connectionHint = document.getElementById("connectionHint");
  var brightnessSlider = document.getElementById("brightnessSlider");
  var brightnessValue = document.getElementById("brightnessValue");
  var brightnessStatus = document.getElementById("brightnessStatus");
  var powerStatus = document.getElementById("powerStatus");

  // Reflects the live link. The pairing itself is permanent; "reconnecting" just means the PC
  // is asleep/off/unreachable right now and the app keeps retrying on its own.
  var currentState = "stopped";

  // A brief drop-and-reconnect (a Wi-Fi roam, the OS briefly freezing the socket while the screen
  // is off, a router NAT timeout) is normal and the native side's own backoff usually recovers it
  // in about a second - see PeerClient.kt's runForever(). Hiding the whole connected screen and
  // flashing "Reconnecting..." for every one of these blips is what actually read as "the
  // reconnecting issue": the badge/screen flapped even though the link was never down for more
  // than a moment. So the *visual* disconnected treatment (hiding connectedPanel, swapping the
  // badge/hint) is debounced: it only applies if the drop is still ongoing after a short grace
  // window, and a reconnect inside that window cancels the pending change and nothing is seen to
  // flap at all. "connected" and "revoked" are real, settled states and still apply immediately -
  // only the transient "connecting"/"reconnecting" states are delayed.
  var DISCONNECT_UI_GRACE_MS = 2500;
  var pendingDisconnectTimer = null;

  function clearPendingDisconnectUi() {
    if (pendingDisconnectTimer) {
      clearTimeout(pendingDisconnectTimer);
      pendingDisconnectTimer = null;
    }
  }

  function showDisconnectedUi(state) {
    if (state === "revoked") {
      setBadge("Pair again", "badge-unpaired");
      connectionHint.textContent = "The PC no longer recognizes this phone (it was removed there, or LinkSuite's data was reset). Forget the pairing and scan the QR code again.";
    } else {
      setBadge("Reconnecting...", "badge-unpaired");
      connectionHint.textContent = "Can't reach the PC right now (asleep, off or on another network). Retrying automatically.";
    }
    connectedPanel.classList.add("hidden");
  }

  function applyConnectionState(state, linkType) {
    currentState = state;
    if (state === "connected") {
      clearPendingDisconnectUi();
      setBadge(linkType ? "Connected \u00b7 " + linkType : "Connected", "badge-paired");
      connectionHint.textContent = "";
      connectedPanel.classList.remove("hidden");
      loadBrightness();
      refreshLockState();
      loadVolume();
      loadNowPlaying();
      if (!fsPath && fsList.children.length === 0) fsNavigate("");
      // Delayed well past connect, not fired right here: this permission's system dialog steals
      // window focus exactly like the notifications one does (see enableNotificationsBtn's comment
      // below), and firing it right as "connected" happens raced with and broke the clipboard sync
      // that also happens around connect (confirmed by CI - the dialog stealing focus made the
      // clipboard read come back empty). 12s safely clears both the manual-push and auto-sync
      // clipboard checks that happen in the seconds right after connecting, while still needing no
      // button and no manual step from the user.
      setTimeout(startCallStateReportingOnce, 12000);
    } else if (state === "revoked") {
      // Permanent - no grace period, no point waiting this one out.
      clearPendingDisconnectUi();
      showDisconnectedUi(state);
    } else if (state === "connecting" || state === "reconnecting") {
      if (pendingDisconnectTimer) return; // a drop is already pending UI treatment; don't restart the clock
      pendingDisconnectTimer = setTimeout(function () {
        pendingDisconnectTimer = null;
        // Only actually show it if still not connected - a late-arriving timer firing after a
        // fast reconnect already flipped things back to "connected" should be a no-op.
        if (currentState === "connecting" || currentState === "reconnecting") showDisconnectedUi(currentState);
      }, DISCONNECT_UI_GRACE_MS);
    }
  }

  LinkSuite.addListener("connectionState", function (data) {
    logLine("Connection: " + data.state);
    applyConnectionState(data.state, data.linkType);
  });

  function startConnection() {
    LinkSuite.connect().catch(function (err) {
      logLine("Connect failed: " + (err.message || err));
    });
  }

  function refreshPairedState() {
    LinkSuite.getPairedPeer().then(function (res) {
      if (res.paired) {
        if (currentState === "stopped") setBadge("Paired", "badge-paired");
        pairForm.classList.add("hidden");
        pairedPanel.classList.remove("hidden");
        pairedDeviceId.textContent = res.deviceId;
        pairedHost.textContent = res.host + ":" + res.port;
      } else {
        setBadge("Not paired", "badge-unpaired");
        pairForm.classList.remove("hidden");
        pairedPanel.classList.add("hidden");
      }
    });
  }

  document.getElementById("pairBtn").addEventListener("click", function () {
    var host = document.getElementById("host").value.trim();
    var port = parseInt(document.getElementById("port").value, 10) || 52122;
    var code = document.getElementById("code").value.trim();
    if (!host || !code) {
      logLine("Enter both the PC address and the pairing code.");
      return;
    }
    logLine("Pairing with " + host + ":" + port + " ...");
    LinkSuite.pair({ host: host, port: port, code: code }).then(function (res) {
      if (res.status === "paired") {
        logLine("Paired. Device id: " + res.deviceId);
        refreshPairedState();
        startConnection();
      } else if (res.status === "rejected") {
        logLine("Pairing rejected: " + res.reason);
      } else {
        logLine("No answer from the PC. Scan the PC's current QR code again and click Allow in the LinkSuite window on the PC right away.");
      }
    }).catch(function (err) {
      logLine("Pairing failed: " + (err.message || err));
    });
  });

  document.getElementById("connectBtn").addEventListener("click", function () {
    logLine("Reconnecting...");
    startConnection();
  });

  // Scan the PC tray's QR code (host/port/code) instead of typing the PC's
  // IP by hand. A successful scan pairs AND connects in one step - see
  // LinkSuitePlugin.scanQrAndPair/completeScanAndPair - so there is nothing
  // left to click afterward.
  document.getElementById("scanQrBtn").addEventListener("click", function () {
    logLine("Scanning for PC's QR code...");
    LinkSuite.scanQrAndPair().then(function (res) {
      if (res.status === "paired-and-connected") {
        logLine("Paired with " + res.deviceId + " at " + res.host + ":" + res.port + " - connected.");
        refreshPairedState();
      } else if (res.status === "rejected") {
        logLine("Pairing rejected: " + res.reason);
      } else if (res.status === "timeout") {
        logLine("No answer from the PC. Scan the PC's current QR code again and click Allow in the LinkSuite window on the PC right away.");
      }
    }).catch(function (err) {
      logLine("Scan failed: " + (err.message || err));
    });
  });

  document.getElementById("remoteTestBtn").addEventListener("click", function () {
    var hint = document.getElementById("remoteTestHint");
    hint.textContent = "Testing the remote (internet) path to the PC...";
    LinkSuite.signalingTest().then(function (res) {
      if (res.status === "ok") hint.textContent = "Remote path works (" + res.rttMs + " ms). The PC answered through the signaling service.";
      else if (res.status === "no-reply") hint.textContent = "Signaling service reachable, but the PC didn't answer. Is LinkSuite running on the PC with internet access?";
      else if (res.status === "no-signaling") hint.textContent = "Couldn't reach the signaling service. Check this phone's internet connection.";
      else hint.textContent = "Remote test failed: " + (res.reason || res.status);
    }).catch(function (err) { hint.textContent = "Remote test failed: " + (err.message || err); });
  });

  document.getElementById("diagBtn").addEventListener("click", function () {
    var box = document.getElementById("diagOutput");
    box.classList.remove("hidden");
    box.textContent = "Testing...";
    LinkSuite.runDiagnostic({ host: document.getElementById("host").value.trim() })
      .then(function (res) { box.textContent = res.report; })
      .catch(function (err) { box.textContent = "Diagnostic failed: " + (err.message || err); });
  });

  document.getElementById("forgetBtn").addEventListener("click", function () {
    LinkSuite.forget().then(function () {
      currentState = "stopped";
      connectionHint.textContent = "";
      connectedPanel.classList.add("hidden");
      logLine("Pairing forgotten.");
      refreshPairedState();
    });
  });

  // Sending is automatic now (native side: a live clipboard listener while the app is in the
  // foreground, plus a one-time catch-up check on resume for the far more common "copied in another
  // app, then switched here" flow a live listener can't see - see pushClipboardIfChanged() in
  // LinkSuitePlugin.kt). No button, no pushClipboard() call needed here any more.

  LinkSuite.addListener("clipboardReceived", function (data) {
    lastReceived.classList.remove("hidden");
    lastReceivedText.textContent = data.text;
    logLine("Received clipboard from PC.");
  });

  // ---- Files ----
  var filesReceived = document.getElementById("filesReceived");
  document.getElementById("sendFileBtn").addEventListener("click", function () {
    logLine("Opening file picker...");
    LinkSuite.pickAndSendFile().then(function (res) {
      logLine("Sent " + res.name + " (" + res.bytes + " bytes).");
      // The "sending" progress bar (filled by the fileProgress listener below as chunks go out)
      // was never hidden on success - it previously only got hidden by the fileReceived listener,
      // which only fires for the opposite (PC -> phone) direction. A finished send just sat there
      // frozen at 100%, which looks exactly like a stuck/failed transfer even though it worked.
      fileProgressText.textContent = "Sent " + res.name + " (" + (res.bytes / 1024).toFixed(0) + " KB).";
      setTimeout(function () { fileProgressWrap.classList.add("hidden"); }, 1500);
    }).catch(function (err) {
      logLine("Send failed: " + (err.message || err));
      fileProgressText.textContent = "Send failed: " + (err.message || err);
      setTimeout(function () { fileProgressWrap.classList.add("hidden"); }, 2500);
    });
  });
  LinkSuite.addListener("fileReceived", function (data) {
    var p = document.createElement("div");
    p.textContent = "Received: " + data.name;
    filesReceived.prepend(p);
    logLine("Received file from PC: " + data.name);
    fileProgressText.textContent = "Received " + data.name + ".";
    setTimeout(function () { fileProgressWrap.classList.add("hidden"); }, 1500);
  });

  var fileProgressWrap = document.getElementById("fileProgressWrap");
  var fileProgressBar = document.getElementById("fileProgressBar");
  var fileProgressText = document.getElementById("fileProgressText");
  LinkSuite.addListener("fileProgress", function (data) {
    fileProgressWrap.classList.remove("hidden");
    var pct = data.total > 0 ? Math.min(100, Math.round((data.bytes / data.total) * 100)) : 0;
    fileProgressBar.style.width = pct + "%";
    var verb = data.direction === "send" ? "Sending" : "Receiving";
    fileProgressText.textContent = verb + " " + data.name + ": " + pct + "% (" +
      (data.bytes / 1024).toFixed(0) + " KB" + (data.total > 0 ? " / " + (data.total / 1024).toFixed(0) + " KB" : "") + ")";
  });

  // ---- PC file browser: File-Explorer-style navigation, long-press menu, multi-select ----
  var fsCurrentPath = document.getElementById("fsCurrentPath");
  var fsList = document.getElementById("fsList");
  var fsStatus = document.getElementById("fsStatus");
  var fsSelectBtn = document.getElementById("fsSelectBtn");
  var fsSelectionBar = document.getElementById("fsSelectionBar");
  var fsSelectionCount = document.getElementById("fsSelectionCount");
  var fsPath = ""; // "" means "drives" (top level)
  var fsSelectMode = false;
  var fsSelected = {}; // fullPath -> entry, while fsSelectMode is on

  function fsFullPath(e) {
    return e.path || (fsPath ? (fsPath.replace(/[\\/]+$/, "") + "\\" + e.name) : e.name);
  }

  // ---- Small flat-style SVG icons (currentColor, so they pick up the theme) instead of the old
  // plain-text "[dir] "/"\u2605 " prefixes - a quick scan for folder vs. file vs. quick-access shortcut
  // reads much faster as a shape than as text glued onto the name. ----
  var FS_ICONS = {
    folder: '<svg viewBox="0 0 20 20" width="18" height="18" fill="none"><path d="M2.5 5.5c0-.83.67-1.5 1.5-1.5h3.4c.37 0 .72.14 1 .38l1.2 1.12H16c.83 0 1.5.67 1.5 1.5v7c0 .83-.67 1.5-1.5 1.5H4c-.83 0-1.5-.67-1.5-1.5v-8.5z" fill="currentColor"/></svg>',
    file: '<svg viewBox="0 0 20 20" width="18" height="18" fill="none"><path d="M5 2.5h6.5L15.5 6.5V17a.5.5 0 0 1-.5.5H5a.5.5 0 0 1-.5-.5v-14a.5.5 0 0 1 .5-.5z" stroke="currentColor" stroke-width="1.3" fill="none"/><path d="M11.5 2.5V6c0 .28.22.5.5.5h3.5" stroke="currentColor" stroke-width="1.3" fill="none"/></svg>',
    star: '<svg viewBox="0 0 20 20" width="18" height="18" fill="currentColor"><path d="M10 2.6l2.27 4.6 5.08.74-3.68 3.58.87 5.06L10 14.1l-4.54 2.48.87-5.06-3.68-3.58 5.08-.74L10 2.6z"/></svg>'
  };
  function fsIcon(e) {
    var span = document.createElement("span");
    span.className = "fs-icon" + (e.isQuickAccess ? " fs-icon-accent" : "");
    span.innerHTML = e.isQuickAccess ? FS_ICONS.star : (e.isDir ? FS_ICONS.folder : FS_ICONS.file);
    return span;
  }

  function fsFormatSize(bytes) {
    if (bytes < 1024) return bytes + " B";
    if (bytes < 1024 * 1024) return (bytes / 1024).toFixed(0) + " KB";
    if (bytes < 1024 * 1024 * 1024) return (bytes / (1024 * 1024)).toFixed(1) + " MB";
    return (bytes / (1024 * 1024 * 1024)).toFixed(2) + " GB";
  }

  function fsFormatDate(ms) {
    if (!ms) return "";
    var d = new Date(ms);
    var sameYear = d.getFullYear() === new Date().getFullYear();
    return d.toLocaleDateString(undefined, sameYear ? { month: "short", day: "numeric" } : { month: "short", day: "numeric", year: "numeric" });
  }

  // Tappable breadcrumb ("This PC \u203A Users \u203A you \u203A Downloads") in place of one long,
  // wrapping path string - each earlier segment jumps straight back there instead of tapping Up
  // repeatedly.
  function fsRenderBreadcrumb(path) {
    fsCurrentPath.innerHTML = "";
    var home = document.createElement("span");
    home.className = "fs-crumb";
    home.textContent = "This PC";
    home.addEventListener("click", function () { fsNavigate(""); });
    fsCurrentPath.appendChild(home);
    if (!path) return;
    var parts = path.split(/[\\/]+/).filter(Boolean);
    var acc = "";
    parts.forEach(function (part, i) {
      var sep = document.createElement("span");
      sep.className = "fs-crumb-sep";
      sep.textContent = "\u203A";
      fsCurrentPath.appendChild(sep);
      acc = i === 0 ? part + "\\" : acc + part + "\\";
      var target = acc;
      var seg = document.createElement("span");
      seg.className = "fs-crumb" + (i === parts.length - 1 ? " fs-crumb-current" : "");
      seg.textContent = part;
      if (i !== parts.length - 1) seg.addEventListener("click", function () { fsNavigate(target); });
      fsCurrentPath.appendChild(seg);
    });
  }

  function fsCloseMenus() {
    Array.prototype.forEach.call(document.querySelectorAll(".fs-menu"), function (m) { m.remove(); });
  }
  document.addEventListener("click", function () { fsCloseMenus(); });

  function fsUpdateSelectionBar() {
    var count = Object.keys(fsSelected).length;
    fsSelectionBar.classList.toggle("hidden", !fsSelectMode || count === 0);
    fsSelectionCount.textContent = count + " selected";
  }

  function fsSetSelectMode(on) {
    fsSelectMode = on;
    fsSelected = {};
    fsSelectBtn.textContent = on ? "Cancel" : "Select";
    fsUpdateSelectionBar();
    fsRenderEntries(fsLastEntries);
  }
  fsSelectBtn.addEventListener("click", function () { fsSetSelectMode(!fsSelectMode); });

  // Long-press (file or folder): the "hold a file for options" the Explorer-style browsing asked for.
  // Works for touch and mouse so it's testable from a desktop/CI driver too.
  function fsBindLongPress(el, onLongPress, onTap) {
    var timer = null, fired = false;
    var start = function () {
      fired = false;
      timer = setTimeout(function () { fired = true; onLongPress(); }, 550);
    };
    var cancel = function () { if (timer) clearTimeout(timer); };
    el.addEventListener("touchstart", start, { passive: true });
    el.addEventListener("touchend", function () { cancel(); if (!fired) onTap(); });
    el.addEventListener("touchmove", cancel);
    el.addEventListener("mousedown", start);
    el.addEventListener("mouseup", function () { cancel(); if (!fired) onTap(); });
    el.addEventListener("mouseleave", cancel);
    el.addEventListener("contextmenu", function (ev) { ev.preventDefault(); cancel(); onLongPress(); });
  }

  function fsShowMenu(row, e, fullPath) {
    fsCloseMenus();
    var menu = document.createElement("div");
    menu.className = "fs-menu";
    var actions = [];
    if (!e.isDir) {
      actions.push({ label: "Share...", run: function () { fsDownload(fullPath, { thenShare: true }); } });
      actions.push({ label: "Download", run: function () { fsDownload(fullPath); } });
    }
    actions.push({ label: "Open on PC", run: function () {
      fsStatus.textContent = "Opening on PC...";
      LinkSuite.fsOpen({ path: fullPath }).then(function (res) {
        fsStatus.textContent = res.ok ? "Opened on PC." : (res.error || "Couldn't open that.");
      }).catch(function (err) { fsStatus.textContent = "Failed: " + (err.message || err); });
    } });
    actions.push({ label: "Select", run: function () { fsSetSelectMode(true); fsSelected[fullPath] = e; fsUpdateSelectionBar(); fsRenderEntries(fsLastEntries); } });
    actions.push({ label: "Delete", danger: true, run: function () {
      if (!window.confirm("Delete \"" + e.name + "\" on the PC? (Goes to its Recycle Bin.)")) return;
      LinkSuite.fsDelete({ path: fullPath }).then(function (res) {
        if (res.ok) { fsStatus.textContent = "Deleted."; fsNavigate(fsPath); }
        else fsStatus.textContent = res.error || "Couldn't delete that.";
      }).catch(function (err) { fsStatus.textContent = "Failed: " + (err.message || err); });
    } });
    actions.forEach(function (a) {
      var b = document.createElement("button");
      if (a.danger) b.className = "danger";
      b.textContent = a.label;
      b.addEventListener("click", function (ev) { ev.stopPropagation(); menu.remove(); a.run(); });
      menu.appendChild(b);
    });
    row.appendChild(menu);
  }

  var fsLastEntries = [];

  function fsRenderEntries(entries) {
    fsLastEntries = entries || [];
    fsList.innerHTML = "";
    if (!fsLastEntries.length) {
      fsList.innerHTML = '<p class="hint">Empty.</p>';
      return;
    }
    fsLastEntries.forEach(function (e) {
      var fullPath = fsFullPath(e);
      var row = document.createElement("div");
      row.className = "fs-entry";
      row.style.position = "relative";

      if (fsSelectMode) {
        var check = document.createElement("input");
        check.type = "checkbox";
        check.checked = !!fsSelected[fullPath];
        check.addEventListener("click", function (ev) { ev.stopPropagation(); });
        check.addEventListener("change", function () {
          if (check.checked) fsSelected[fullPath] = e; else delete fsSelected[fullPath];
          fsUpdateSelectionBar();
        });
        row.appendChild(check);
      }

      row.appendChild(fsIcon(e));

      var textCol = document.createElement("span");
      textCol.className = "fs-entry-text";
      var nameSpan = document.createElement("span");
      nameSpan.className = "fs-name";
      nameSpan.textContent = e.name;
      textCol.appendChild(nameSpan);
      // Second, muted line: size + modified date for a file, just the modified date for a real
      // folder, nothing for a drive/quick-access shortcut (mtime is 0 for those - see FileBrowser.cs).
      var metaBits = [];
      if (!e.isDir) metaBits.push(fsFormatSize(e.size));
      var dateStr = fsFormatDate(e.mtime);
      if (dateStr) metaBits.push(dateStr);
      if (metaBits.length) {
        var metaSpan = document.createElement("span");
        metaSpan.className = "fs-meta";
        metaSpan.textContent = metaBits.join(" \u00b7 ");
        textCol.appendChild(metaSpan);
      }
      row.appendChild(textCol);

      fsBindLongPress(row, function () {
        if (!fsSelectMode) fsShowMenu(row, e, fullPath);
      }, function () {
        if (fsSelectMode) {
          if (fsSelected[fullPath]) delete fsSelected[fullPath]; else fsSelected[fullPath] = e;
          fsUpdateSelectionBar();
          fsRenderEntries(fsLastEntries);
        } else if (e.isDir) {
          fsNavigate(fullPath);
        } else {
          fsDownload(fullPath);
        }
      });

      fsList.appendChild(row);
    });
  }

  function fsNavigate(path) {
    fsStatus.textContent = "Loading...";
    fsCloseMenus();
    LinkSuite.fsList({ path: path }).then(function (res) {
      if (!res.ok) { fsStatus.textContent = res.error || "Couldn't list that folder."; return; }
      fsPath = res.path;
      fsRenderBreadcrumb(fsPath);
      fsStatus.textContent = "";
      fsSetSelectMode(false);
      fsRenderEntries(res.entries);
    }).catch(function (err) { fsStatus.textContent = "Failed: " + (err.message || err); });
  }

  var fsPendingShare = {}; // name -> true, consumed by the fileReceived listener below
  function fsDownload(path, opts) {
    var name = path.replace(/^.*[\\/]/, "");
    if (opts && opts.thenShare) fsPendingShare[name] = true;
    fsStatus.textContent = "Requesting " + path + "...";
    LinkSuite.fsDownload({ path: path }).then(function (res) {
      fsStatus.textContent = res.ok ? "Downloading " + res.name + "..." : (res.error || "Couldn't download that.");
    }).catch(function (err) { fsStatus.textContent = "Failed: " + (err.message || err); });
  }

  LinkSuite.addListener("fileReceived", function (data) {
    if (fsPendingShare[data.name]) {
      delete fsPendingShare[data.name];
      LinkSuite.shareDownloadedFile({ name: data.name }).catch(function (err) {
        fsStatus.textContent = "Couldn't open the share sheet: " + (err.message || err);
      });
    }
  });

  document.getElementById("fsSelectionDownloadBtn").addEventListener("click", function () {
    var items = Object.keys(fsSelected).map(function (p) { return { path: p, entry: fsSelected[p] }; });
    var files = items.filter(function (it) { return !it.entry.isDir; });
    if (!files.length) { fsStatus.textContent = "Select at least one file (folders can't be pulled as one piece yet)."; return; }
    fsStatus.textContent = "Downloading " + files.length + " file(s)...";
    files.forEach(function (it) { fsDownload(it.path); });
    fsSetSelectMode(false);
  });

  document.getElementById("fsSelectionDeleteBtn").addEventListener("click", function () {
    var items = Object.keys(fsSelected).map(function (p) { return { path: p, entry: fsSelected[p] }; });
    if (!items.length) return;
    if (!window.confirm("Delete " + items.length + " item(s) on the PC? (Goes to its Recycle Bin.)")) return;
    fsStatus.textContent = "Deleting...";
    var remaining = items.length;
    items.forEach(function (it) {
      LinkSuite.fsDelete({ path: it.path }).catch(function () {}).then(function () {
        remaining -= 1;
        if (remaining === 0) { fsSetSelectMode(false); fsNavigate(fsPath); }
      });
    });
  });

  document.getElementById("fsUpBtn").addEventListener("click", function () {
    if (!fsPath) return;
    var trimmed = fsPath.replace(/[\\/]+$/, "");
    var idx = Math.max(trimmed.lastIndexOf("\\"), trimmed.lastIndexOf("/"));
    fsNavigate(idx > 0 ? trimmed.substring(0, idx) : "");
  });
  document.getElementById("fsHomeBtn").addEventListener("click", function () { fsNavigate(""); });
  document.getElementById("fsSearchBtn").addEventListener("click", function () {
    var query = document.getElementById("fsSearchInput").value.trim();
    if (!query) return;
    fsStatus.textContent = "Searching...";
    LinkSuite.fsSearch({ root: fsPath, query: query }).then(function (res) {
      if (!res.ok) { fsStatus.textContent = res.error || "Search failed."; return; }
      fsStatus.textContent = res.truncated ? "Showing first " + res.matches.length + " matches (more exist)." : res.matches.length + " match(es).";
      fsRenderEntries(res.matches);
    }).catch(function (err) { fsStatus.textContent = "Failed: " + (err.message || err); });
  });

  // ---- PC apps + services manager ----
  // Shared helper: renders a row with a name, optional status text, and a "..." menu of actions.
  // Each action is {label, danger, confirm, run}. Closes any other open menu first (one at a time).
  function mgrCloseMenus(exceptMenu) {
    Array.prototype.forEach.call(document.querySelectorAll(".mgr-menu"), function (m) {
      if (m !== exceptMenu) m.remove();
    });
  }
  // primaryAction (optional) renders as its own visible button on the row, for the action people reach
  // for constantly (closing a running app/service) - everything else stays in the "..." menu so the row
  // doesn't turn into a wall of buttons.
  function mgrRenderRow(container, name, statusText, actions, primaryAction) {
    var row = document.createElement("div");
    row.className = "mgr-entry";
    row.dataset.searchName = name.toLowerCase();
    var nameSpan = document.createElement("span");
    nameSpan.className = "mgr-name";
    nameSpan.textContent = name;
    row.appendChild(nameSpan);
    if (statusText) {
      var statusSpan = document.createElement("span");
      statusSpan.className = "mgr-status";
      statusSpan.textContent = statusText;
      row.appendChild(statusSpan);
    }
    if (primaryAction) {
      var primaryBtn = document.createElement("button");
      primaryBtn.className = primaryAction.danger ? "danger" : "secondary";
      primaryBtn.textContent = primaryAction.label;
      primaryBtn.addEventListener("click", function (ev) {
        ev.stopPropagation();
        if (primaryAction.confirm && !window.confirm(primaryAction.confirm)) return;
        primaryAction.run();
      });
      row.appendChild(primaryBtn);
    }
    if (actions && actions.length) {
      var dotsBtn = document.createElement("button");
      dotsBtn.className = "mgr-dots";
      dotsBtn.textContent = "⋮";
      dotsBtn.addEventListener("click", function (ev) {
        ev.stopPropagation();
        var existing = row.querySelector(".mgr-menu");
        mgrCloseMenus(null);
        if (existing) return; // was open: just closed it above, don't reopen
        var menu = document.createElement("div");
        menu.className = "mgr-menu";
        actions.forEach(function (a) {
          var b = document.createElement("button");
          if (a.danger) b.className = "danger";
          b.textContent = a.label;
          b.addEventListener("click", function (ev2) {
            ev2.stopPropagation();
            menu.remove();
            if (a.confirm && !window.confirm(a.confirm)) return;
            a.run();
          });
          menu.appendChild(b);
        });
        row.appendChild(menu);
      });
      row.appendChild(dotsBtn);
    }
    container.appendChild(row);
  }
  document.addEventListener("click", function () { mgrCloseMenus(null); });

  var appsList = document.getElementById("appsList");
  var appsStatus = document.getElementById("appsStatus");

  function loadRunningApps() {
    appsStatus.textContent = "Loading...";
    LinkSuite.listRunningApps().then(function (res) {
      if (!res.ok) { appsStatus.textContent = res.error || "Couldn't list apps."; return; }
      appsStatus.textContent = res.apps.length + " running.";
      appsList.innerHTML = "";
      res.apps.forEach(function (a) {
        var endTask = function () {
          LinkSuite.endTask({ pid: a.pid }).then(function (r) {
            appsStatus.textContent = r.ok ? "Closed " + a.name + "." : (r.error || "Couldn't close that.");
            if (r.ok) loadRunningApps();
          }).catch(function (err) { appsStatus.textContent = "Failed: " + (err.message || err); });
        };
        mgrRenderRow(appsList, a.title || a.name, null, [
          { label: "Restart", run: function () {
              LinkSuite.restartApp({ pid: a.pid }).then(function (r) {
                appsStatus.textContent = r.ok ? "Restarted " + a.name + "." : (r.error || "Couldn't restart that.");
                if (r.ok) loadRunningApps();
              }).catch(function (err) { appsStatus.textContent = "Failed: " + (err.message || err); });
            } }
        ], { label: "Close", danger: true, confirm: "Close \"" + a.name + "\"? Unsaved work in it may be lost.", run: endTask });
      });
    }).catch(function (err) { appsStatus.textContent = "Failed: " + (err.message || err); });
  }

  function loadInstalledApps() {
    appsStatus.textContent = "Loading...";
    LinkSuite.listInstalledApps().then(function (res) {
      if (!res.ok) { appsStatus.textContent = res.error || "Couldn't list installed apps."; return; }
      appsStatus.textContent = res.apps.length + " installed.";
      appsList.innerHTML = "";
      res.apps.forEach(function (a) {
        mgrRenderRow(appsList, a.name, null, [], { label: "Open", run: function () {
          LinkSuite.openApp({ path: a.path }).then(function (r) {
            appsStatus.textContent = r.ok ? "Opened " + a.name + "." : (r.error || "Couldn't open that.");
          }).catch(function (err) { appsStatus.textContent = "Failed: " + (err.message || err); });
        } });
      });
    }).catch(function (err) { appsStatus.textContent = "Failed: " + (err.message || err); });
  }

  document.getElementById("appsRunningBtn").addEventListener("click", loadRunningApps);
  document.getElementById("appsInstalledBtn").addEventListener("click", loadInstalledApps);

  // One search box filters both the apps list and the services list below it by substring match
  // on whatever name mgrRenderRow tagged each row with - no server round-trip, just hides rows
  // already on screen, so it stays instant even on a slower PC/connection.
  var taskManagerSearch = document.getElementById("taskManagerSearch");
  taskManagerSearch.addEventListener("input", function () {
    var q = taskManagerSearch.value.trim().toLowerCase();
    [appsList, servicesList].forEach(function (list) {
      Array.prototype.forEach.call(list.children, function (row) {
        row.classList.toggle("hidden", !!q && row.dataset.searchName && row.dataset.searchName.indexOf(q) === -1);
      });
    });
  });

  // First time the merged Task Manager tab is opened, populate it immediately rather than leaving
  // it blank until the user taps Running/Installed/Refresh themselves.
  var taskManagerLoaded = false;
  window.taskManagerAutoLoad = function () {
    if (taskManagerLoaded) return;
    taskManagerLoaded = true;
    loadRunningApps();
    loadServices();
  };

  var servicesList = document.getElementById("servicesList");
  var servicesStatus = document.getElementById("servicesStatus");
  function loadServices() {
    servicesStatus.textContent = "Loading...";
    LinkSuite.listServices().then(function (res) {
      if (!res.ok) { servicesStatus.textContent = res.error || "Couldn't list services."; return; }
      servicesStatus.textContent = res.services.length + " services.";
      servicesList.innerHTML = "";
      res.services.forEach(function (s) {
        mgrRenderRow(servicesList, s.displayName || s.name, s.status, [
          { label: "Restart", run: function () {
              LinkSuite.restartService({ name: s.name }).then(function (r) {
                servicesStatus.textContent = r.ok ? "Restarted." : (r.error || "Couldn't restart that service.");
                if (r.ok) loadServices();
              }).catch(function (err) { servicesStatus.textContent = "Failed: " + (err.message || err); });
            } }
        ], { label: "Stop", danger: true, confirm: "Stop the \"" + (s.displayName || s.name) + "\" service?", run: function () {
          LinkSuite.endService({ name: s.name }).then(function (r) {
            servicesStatus.textContent = r.ok ? "Stopped." : (r.error || "Couldn't stop that service.");
            if (r.ok) loadServices();
          }).catch(function (err) { servicesStatus.textContent = "Failed: " + (err.message || err); });
        } });
      });
    }).catch(function (err) { servicesStatus.textContent = "Failed: " + (err.message || err); });
  }
  document.getElementById("servicesRefreshBtn").addEventListener("click", loadServices);

  // ---- Screenshot ----
  var screenshotResult = document.getElementById("screenshotResult");
  var screenshotImage = document.getElementById("screenshotImage");
  var lastScreenshotData = null;
  document.getElementById("screenshotBtn").addEventListener("click", function () {
    logLine("Requesting PC screenshot...");
    LinkSuite.requestScreenshot().then(function (res) {
      if (res.ok) {
        lastScreenshotData = res.data;
        screenshotImage.src = "data:image/png;base64," + res.data;
        screenshotResult.classList.remove("hidden");
        logLine("Captured " + res.width + "x" + res.height + ".");
      } else {
        logLine("Screenshot failed: " + res.error);
      }
    }).catch(function (err) {
      logLine("Screenshot request failed: " + (err.message || err));
    });
  });
  document.getElementById("saveScreenshotBtn").addEventListener("click", function () {
    if (!lastScreenshotData) return;
    LinkSuite.saveScreenshot({ data: lastScreenshotData }).then(function (res) {
      logLine("Saved as " + res.name);
    });
  });

  // ---- Screen share (phone -> PC) ----
  var screenShareBtn = document.getElementById("screenShareBtn");
  var screenShareStopBtn = document.getElementById("screenShareStopBtn");
  var screenShareStatus = document.getElementById("screenShareStatus");
  screenShareBtn.addEventListener("click", function () {
    screenShareStatus.textContent = "Requesting permission...";
    LinkSuite.startScreenShare().then(function () {
      screenShareStatus.textContent = "Sharing. A notification stays visible while this is on.";
      screenShareBtn.classList.add("hidden");
      screenShareStopBtn.classList.remove("hidden");
    }).catch(function (err) {
      screenShareStatus.textContent = "Couldn't start: " + (err.message || err);
    });
  });
  screenShareStopBtn.addEventListener("click", function () {
    LinkSuite.stopScreenShare().then(function () {
      screenShareStatus.textContent = "Stopped sharing.";
      screenShareBtn.classList.remove("hidden");
      screenShareStopBtn.classList.add("hidden");
    }).catch(function (err) {
      screenShareStatus.textContent = "Failed: " + (err.message || err);
    });
  });
  LinkSuite.addListener("screenShareStopped", function () {
    screenShareStatus.textContent = "Stopped (PC disconnected or sharing ended).";
    screenShareBtn.classList.remove("hidden");
    screenShareStopBtn.classList.add("hidden");
  });

  // ---- Webcam ----
  var webcamResult = document.getElementById("webcamResult");
  var webcamImage = document.getElementById("webcamImage");
  var webcamBtn = document.getElementById("webcamBtn");
  var webcamStopBtn = document.getElementById("webcamStopBtn");
  webcamBtn.addEventListener("click", function () {
    LinkSuite.requestWebcamStream().then(function () {
      logLine("Requested PC webcam stream...");
      webcamResult.classList.remove("hidden");
      webcamBtn.classList.add("hidden");
      webcamStopBtn.classList.remove("hidden");
    }).catch(function (err) {
      logLine("Webcam request failed: " + (err.message || err));
    });
  });
  webcamStopBtn.addEventListener("click", function () {
    LinkSuite.stopWebcamStream().then(function () {
      webcamResult.classList.add("hidden");
      webcamBtn.classList.remove("hidden");
      webcamStopBtn.classList.add("hidden");
      logLine("Stopped PC webcam stream.");
    });
  });
  LinkSuite.addListener("webcamFrame", function (data) {
    webcamImage.src = "data:image/jpeg;base64," + data.data;
  });
  LinkSuite.addListener("webcamError", function (data) {
    logLine("Webcam error: " + data.message);
    webcamResult.classList.add("hidden");
    webcamBtn.classList.remove("hidden");
    webcamStopBtn.classList.add("hidden");
  });

  // ---- Shared fullscreen + floating pop-out helper, used by the webcam and PC-screen views ----
  // Fullscreen is forced landscape (the point is to see more of a PC screen/webcam, which are both
  // landscape-shaped) - lock is best-effort since some browsers/WebViews don't support it; it's not
  // fatal if it silently does nothing.
  function makeFullscreenable(sourceImg, fullscreenBtn, popupBtn, label) {
    var overlay = null;
    fullscreenBtn.addEventListener("click", function () {
      overlay = document.createElement("div");
      overlay.className = "media-fullscreen";
      var img = document.createElement("img");
      img.src = sourceImg.src;
      var exitBtn = document.createElement("button");
      exitBtn.className = "secondary exitFullscreenBtn";
      exitBtn.textContent = "Exit";
      overlay.appendChild(img);
      overlay.appendChild(exitBtn);
      document.body.appendChild(overlay);
      sourceImg.addEventListener("load", function mirrorToFullscreen() { img.src = sourceImg.src; });
      if (overlay.requestFullscreen) overlay.requestFullscreen().catch(function () {});
      // Native Activity-level lock is the one that actually works reliably in an embedded
      // WebView; the web Screen Orientation API below is kept only as a harmless extra for
      // builds/surfaces where the native call isn't available (e.g. a plain browser preview).
      if (LinkSuite.lockLandscape) LinkSuite.lockLandscape().catch(function () {});
      if (window.screen && window.screen.orientation && window.screen.orientation.lock) {
        window.screen.orientation.lock("landscape").catch(function () {});
      }
      function close() {
        if (LinkSuite.unlockOrientation) LinkSuite.unlockOrientation().catch(function () {});
        if (window.screen && window.screen.orientation && window.screen.orientation.unlock) {
          try { window.screen.orientation.unlock(); } catch (e) {}
        }
        if (document.fullscreenElement) document.exitFullscreen().catch(function () {});
        overlay.remove();
        overlay = null;
      }
      exitBtn.addEventListener("click", close);
      overlay.addEventListener("click", function (e) { if (e.target === overlay) close(); });
      // Forward taps on the fullscreen image to the same click-through handler as the normal view.
      img.addEventListener("click", function (e) { sourceImg.dispatchEvent(forwardClick(e, img, sourceImg)); });
    });

    popupBtn.addEventListener("click", function () {
      var pop = document.createElement("div");
      pop.className = "floating-popup";
      pop.style.top = "60px";
      pop.style.right = "12px";
      var bar = document.createElement("div");
      bar.className = "popup-bar";
      var title = document.createElement("span");
      title.textContent = label;
      var closeBtn = document.createElement("button");
      closeBtn.className = "secondary";
      closeBtn.textContent = "✕";
      bar.appendChild(title);
      bar.appendChild(closeBtn);
      var img = document.createElement("img");
      img.src = sourceImg.src;
      pop.appendChild(bar);
      pop.appendChild(img);
      document.body.appendChild(pop);
      sourceImg.addEventListener("load", function mirrorToPopup() { img.src = sourceImg.src; });
      closeBtn.addEventListener("click", function () { pop.remove(); });
      img.addEventListener("click", function (e) { sourceImg.dispatchEvent(forwardClick(e, img, sourceImg)); });

      // Drag the whole popup by its title bar.
      var dragging = false, startX = 0, startY = 0, startTop = 0, startLeft = 0;
      bar.addEventListener("pointerdown", function (e) {
        dragging = true;
        startX = e.clientX; startY = e.clientY;
        var rect = pop.getBoundingClientRect();
        startTop = rect.top; startLeft = rect.left;
        pop.style.right = "auto";
        bar.setPointerCapture(e.pointerId);
      });
      bar.addEventListener("pointermove", function (e) {
        if (!dragging) return;
        pop.style.left = (startLeft + e.clientX - startX) + "px";
        pop.style.top = (startTop + e.clientY - startY) + "px";
      });
      bar.addEventListener("pointerup", function () { dragging = false; });
    });

    // Re-dispatches a click at the same *relative* position on a differently-sized copy of the image,
    // so click-through keeps working in fullscreen/pop-out, not just the inline card view.
    function forwardClick(e, fromImg, toImg) {
      var r = fromImg.getBoundingClientRect();
      var fx = (e.clientX - r.left) / r.width;
      var fy = (e.clientY - r.top) / r.height;
      var toR = toImg.getBoundingClientRect();
      return new MouseEvent("click", {
        clientX: toR.left + fx * toR.width,
        clientY: toR.top + fy * toR.height,
        bubbles: true
      });
    }
  }

  makeFullscreenable(webcamImage, document.getElementById("webcamFullscreenBtn"), document.getElementById("webcamPopupBtn"), "PC webcam");

  // ---- PC screen (watch the PC's own display, with click-through remote control) ----
  var pcScreenResult = document.getElementById("pcScreenResult");
  var pcScreenImage = document.getElementById("pcScreenImage");
  var pcScreenBtn = document.getElementById("pcScreenBtn");
  var pcScreenStopBtn = document.getElementById("pcScreenStopBtn");
  var pcScreenStatus = document.getElementById("pcScreenStatus");
  var pcScreenSize = null; // {width, height} the PC last reported, for mapping taps back to real pixels

  pcScreenBtn.addEventListener("click", function () {
    LinkSuite.requestPcScreenStream().then(function () {
      logLine("Requested PC screen stream...");
      pcScreenResult.classList.remove("hidden");
      pcScreenBtn.classList.add("hidden");
      pcScreenStopBtn.classList.remove("hidden");
    }).catch(function (err) {
      logLine("PC screen request failed: " + (err.message || err));
    });
  });
  pcScreenStopBtn.addEventListener("click", function () {
    LinkSuite.stopPcScreenStream().then(function () {
      pcScreenResult.classList.add("hidden");
      pcScreenBtn.classList.remove("hidden");
      pcScreenStopBtn.classList.add("hidden");
      logLine("Stopped PC screen stream.");
    });
  });
  LinkSuite.addListener("pcScreenFrame", function (data) {
    pcScreenImage.src = "data:image/jpeg;base64," + data.data;
  });
  LinkSuite.addListener("pcScreenSize", function (data) {
    pcScreenSize = data; // {width, height} - only needed if a future feature wants real pixel coords
  });
  LinkSuite.addListener("pcScreenError", function (data) {
    logLine("PC screen error: " + data.message);
    pcScreenResult.classList.add("hidden");
    pcScreenBtn.classList.remove("hidden");
    pcScreenStopBtn.classList.add("hidden");
  });

  // Click-through: tap position relative to the *displayed* image maps directly to a normalized
  // (0..1) fraction, which the PC applies against its own primary screen bounds - the actual pixel
  // size (pcScreenSize) isn't needed for this since both ends work in the same 0..1 fraction space.
  function sendClickThrough(imgEl, clientX, clientY, action) {
    var r = imgEl.getBoundingClientRect();
    if (r.width === 0 || r.height === 0) return;
    var x = Math.min(1, Math.max(0, (clientX - r.left) / r.width));
    var y = Math.min(1, Math.max(0, (clientY - r.top) / r.height));
    LinkSuite.sendPcMouseInput({ x: x, y: y, action: action || "click" }).catch(function (err) {
      pcScreenStatus.textContent = "Couldn't send input: " + (err.message || err);
    });
  }
  pcScreenImage.addEventListener("click", function (e) { sendClickThrough(pcScreenImage, e.clientX, e.clientY, "click"); });
  makeFullscreenable(pcScreenImage, document.getElementById("pcScreenFullscreenBtn"), document.getElementById("pcScreenPopupBtn"), "PC screen");
  // Fullscreen/pop-out click-through: makeFullscreenable's forwardClick re-dispatches a "click" event
  // on the original pcScreenImage at the equivalent relative position, which the listener above
  // catches and turns into the same sendClickThrough() call - so this one listener covers all three
  // views (inline, fullscreen, pop-out) without duplicating the mapping logic per view.

  // ---- Remote mouse (touchpad) & keyboard ----
  var touchpad = document.getElementById("touchpad");
  // Trackpad and Keyboard are now separate cards, each with its own status line (.remote-input-status)
  // since either one can produce an error - write to both so whichever card the user has eyes on
  // shows it.
  var remoteInputStatusEls = document.querySelectorAll(".remote-input-status");
  function setRemoteInputStatus(text) {
    Array.prototype.forEach.call(remoteInputStatusEls, function (el) { el.textContent = text; });
  }
  function reportInputError(err) { setRemoteInputStatus("Couldn't send input: " + (err.message || err)); }

  // Mild, short haptic buzz on an input action - best-effort, never blocks the actual input if the
  // device/browser doesn't support vibration or the permission isn't granted.
  function buzz(ms) { try { if (navigator.vibrate) navigator.vibrate(ms); } catch (e) {} }

  var padDragging = false, padLastX = 0, padLastY = 0, padDownX = 0, padDownY = 0, padMoved = false;
  var pendingTapTimer = null;
  var DOUBLE_TAP_MS = 260, TAP_MOVE_TOLERANCE = 8;

  touchpad.addEventListener("pointerdown", function (e) {
    padDragging = true;
    padMoved = false;
    padLastX = e.clientX; padLastY = e.clientY;
    padDownX = e.clientX; padDownY = e.clientY;
    touchpad.setPointerCapture(e.pointerId);
  });
  touchpad.addEventListener("pointermove", function (e) {
    if (!padDragging) return;
    var dx = e.clientX - padLastX, dy = e.clientY - padLastY;
    padLastX = e.clientX; padLastY = e.clientY;
    if (Math.abs(e.clientX - padDownX) > TAP_MOVE_TOLERANCE || Math.abs(e.clientY - padDownY) > TAP_MOVE_TOLERANCE) padMoved = true;
    if (dx !== 0 || dy !== 0) LinkSuite.sendPcRelativeMouseInput({ dx: Math.round(dx), dy: Math.round(dy) }).catch(reportInputError);
  });
  touchpad.addEventListener("pointerup", function () {
    padDragging = false;
    if (padMoved) return; // a drag, not a tap - the move above already handled the cursor
    // Standard trackpad tap-to-click: a lone tap sends a single left click after a short grace
    // window; if a second tap lands inside that window, it's a double-click instead (and the
    // pending single click is cancelled rather than also firing) - same logic as a real trackpad
    // or KDE Connect's touchpad, so it doesn't fire two separate clicks for one fast double-tap.
    if (pendingTapTimer) {
      clearTimeout(pendingTapTimer);
      pendingTapTimer = null;
      buzz(15);
      LinkSuite.sendPcRelativeMouseInput({ dx: 0, dy: 0, action: "click", button: "left" }).then(function () {
        return LinkSuite.sendPcRelativeMouseInput({ dx: 0, dy: 0, action: "click", button: "left" });
      }).catch(reportInputError);
    } else {
      pendingTapTimer = setTimeout(function () {
        pendingTapTimer = null;
        buzz(10);
        LinkSuite.sendPcRelativeMouseInput({ dx: 0, dy: 0, action: "click", button: "left" }).catch(reportInputError);
      }, DOUBLE_TAP_MS);
    }
  });
  document.getElementById("padLeftClickBtn").addEventListener("click", function () {
    buzz(10);
    LinkSuite.sendPcRelativeMouseInput({ dx: 0, dy: 0, action: "click", button: "left" }).catch(reportInputError);
  });
  document.getElementById("padRightClickBtn").addEventListener("click", function () {
    buzz(10);
    LinkSuite.sendPcRelativeMouseInput({ dx: 0, dy: 0, action: "click", button: "right" }).catch(reportInputError);
  });

  var keyboardText = document.getElementById("keyboardText");
  var keyboardSendBtn = document.getElementById("keyboardSendBtn");
  var directTypeToggle = document.getElementById("directTypeToggle");

  keyboardSendBtn.addEventListener("click", function () {
    if (!keyboardText.value) return;
    LinkSuite.sendPcKeyInput({ text: keyboardText.value }).then(function () {
      keyboardText.value = "";
    }).catch(reportInputError);
  });

  directTypeToggle.addEventListener("change", function () {
    var direct = directTypeToggle.checked;
    keyboardText.value = "";
    keyboardText.placeholder = direct ? "Type here - sent instantly, like KDE Connect" : "Type here and press Send";
    keyboardSendBtn.classList.toggle("hidden", direct);
  });

  // Direct-typing mode (KDE Connect style): every keystroke goes straight to the PC instead of
  // waiting for the Send button. Named keys (Enter/Backspace/Tab/Escape/arrows) are caught on
  // keydown and sent as a named key press, not as text - the field is kept empty throughout so
  // there's never anything left to manually clear or to accidentally double-send. Printable
  // characters (including IME/composed input, which keydown alone can't see correctly) are sent
  // from the subsequent "input" event instead, using whatever text just landed in the field.
  var directNamedKeys = { "Enter": "Enter", "Backspace": "Backspace", "Tab": "Tab", "Escape": "Escape" };
  keyboardText.addEventListener("keydown", function (e) {
    if (!directTypeToggle.checked) return;
    var named = directNamedKeys[e.key];
    if (!named) return;
    e.preventDefault();
    LinkSuite.sendPcKeyInput({ key: named, action: "tap" }).catch(reportInputError);
  });
  keyboardText.addEventListener("input", function () {
    if (!directTypeToggle.checked) return;
    var text = keyboardText.value;
    keyboardText.value = "";
    if (!text) return;
    LinkSuite.sendPcKeyInput({ text: text }).catch(reportInputError);
  });

  document.querySelectorAll(".keypad-row button[data-key]").forEach(function (btn) {
    btn.addEventListener("click", function () {
      buzz(10);
      LinkSuite.sendPcKeyInput({ key: btn.dataset.key, action: "tap" }).catch(reportInputError);
    });
  });
  LinkSuite.addListener("pcInputError", function (data) { setRemoteInputStatus("PC input error: " + data.message); });

  // ---- Microphone ----
  var micStatus = document.getElementById("micStatus");
  var micBtn = document.getElementById("micBtn");
  var micStopBtn = document.getElementById("micStopBtn");
  document.getElementById("micOutput").addEventListener("change", function (e) {
    LinkSuite.setMicOutput({ output: e.target.value }).catch(function (err) {
      logLine("Could not switch audio output: " + (err.message || err));
    });
  });
  micBtn.addEventListener("click", function () {
    LinkSuite.requestMicStream().then(function () {
      micStatus.textContent = "Connecting...";
      micBtn.classList.add("hidden");
      micStopBtn.classList.remove("hidden");
      logLine("Requested PC microphone stream...");
    }).catch(function (err) {
      logLine("Mic request failed: " + (err.message || err));
    });
  });
  micStopBtn.addEventListener("click", function () {
    LinkSuite.stopMicStream().then(function () {
      micStatus.textContent = "";
      micBtn.classList.remove("hidden");
      micStopBtn.classList.add("hidden");
      logLine("Stopped PC microphone stream.");
    });
  });
  LinkSuite.addListener("micError", function (data) {
    micStatus.textContent = "";
    micBtn.classList.remove("hidden");
    micStopBtn.classList.add("hidden");
    logLine("Mic error: " + data.message);
  });
  LinkSuite.addListener("micFrameReceived", function (data) {
    micStatus.textContent = "Listening (received " + data.bytes + "-byte frame)";
  });
  document.getElementById("micDiagnoseBtn").addEventListener("click", function () {
    var out = document.getElementById("micDiagnoseResult");
    out.textContent = "Checking...";
    LinkSuite.micDiagnose().then(function (d) {
      if (d.note) { out.textContent = d.note; return; }
      var details = "frames=" + d.framesFed + ", bytes=" + d.bytesFed +
        ", playing=" + d.trackPlaying + ", volume=" + d.systemStreamVolume + "/" + d.systemStreamMaxVolume;
      // pcMicRunning is only present once the PC has actually replied to the diagnose request - adds
      // the PC-side half (mute/volume/"ever heard real sound") that the phone alone can't see.
      if (d.pcMicRunning) {
        details += ", pcDevice=\"" + d.pcDeviceName + "\", pcMuted=" + d.pcMuted +
          ", pcVolume=" + d.pcVolumePercent + "%, pcHeardSound=" + d.pcEverSawNonSilentAudio;
      }
      out.textContent = d.diagnosis + " (" + details + ")";
    }).catch(function (err) {
      out.textContent = "Couldn't check: " + (err.message || err);
    });
  });

  // ---- Call-aware auto-mute ----
  // On by default, no button: starts itself the first time this phone is actually connected to the
  // PC (not on app launch itself - startCallStateReporting() needs a live client - and only once per
  // app run, so reconnecting later doesn't re-trigger the permission dialog). Still a one-time system
  // permission prompt (READ_PHONE_STATE) the first time this ever runs on a given phone - Android
  // doesn't allow granting a dangerous permission without asking at least once - but no card, no
  // button, nothing to turn on by hand.
  var callStateStatus = document.getElementById("callStateStatus");
  var callStateStarted = false;
  function startCallStateReportingOnce() {
    if (callStateStarted) return;
    callStateStarted = true;
    LinkSuite.startCallStateReporting().then(function (res) {
      callStateStatus.textContent = res.granted
        ? "Reporting this phone's call state to the PC."
        : "Phone-call permission not granted, so this is off (nothing else is affected).";
    }).catch(function (err) {
      callStateStatus.textContent = "Couldn't start: " + (err.message || err);
    });
  }

  // ---- Open meeting on PC ----
  var meetingStatus = document.getElementById("meetingStatus");
  document.getElementById("meetingOpenBtn").addEventListener("click", function () {
    var url = document.getElementById("meetingUrl").value;
    if (!url) return;
    meetingStatus.textContent = "Opening...";
    LinkSuite.openMeetingLink({ url: url }).then(function (res) {
      meetingStatus.textContent = res.ok ? "Opened on PC." : "Failed: " + res.error;
      logLine(res.ok ? "Meeting opened on PC." : "Meeting open failed: " + res.error);
    }).catch(function (err) {
      meetingStatus.textContent = "Failed: " + (err.message || err);
    });
  });

  // ---- Zoom scheduled auto-join ----
  var zoomScheduleStatus = document.getElementById("zoomScheduleStatus");
  var zoomSchedulesEl = document.getElementById("zoomSchedules");
  var zoomOnceRow = document.getElementById("zoomOnceRow");
  var zoomWeeklyRow = document.getElementById("zoomWeeklyRow");
  var zoomRecurrence = "once";
  var zoomSelectedWeekdays = []; // 0-6, Sunday=0 (matches Date#getDay())
  var zoomSchedules = []; // refreshed from the PC (the real source of truth) - see refreshZoomSchedules
  var WEEKDAY_NAMES = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

  Array.prototype.forEach.call(document.querySelectorAll(".zoom-recurrence-btn"), function (btn) {
    btn.addEventListener("click", function () {
      zoomRecurrence = btn.dataset.recurrence;
      Array.prototype.forEach.call(document.querySelectorAll(".zoom-recurrence-btn"), function (b) {
        b.classList.toggle("active", b === btn);
      });
      zoomOnceRow.classList.toggle("off-tab", zoomRecurrence !== "once");
      zoomWeeklyRow.classList.toggle("off-tab", zoomRecurrence !== "weekly");
    });
  });

  Array.prototype.forEach.call(document.querySelectorAll(".zoom-weekday-btn"), function (btn) {
    btn.addEventListener("click", function () {
      var day = Number(btn.dataset.day);
      var idx = zoomSelectedWeekdays.indexOf(day);
      if (idx === -1) zoomSelectedWeekdays.push(day); else zoomSelectedWeekdays.splice(idx, 1);
      btn.classList.toggle("active", idx === -1);
    });
  });

  function renderZoomSchedules() {
    var pending = zoomSchedules.filter(function (s) { return s.status !== "cancelled"; });
    zoomSchedulesEl.innerHTML = pending.map(function (s) {
      var when = new Date(s.joinAtUtc);
      var isWeekly = s.recurrence === "weekly" && s.weekdays && s.weekdays.length;
      var dayLabel = isWeekly
        ? s.weekdays.map(function (d) { return WEEKDAY_NAMES[d].slice(0, 3); }).join("/") + " (weekly)"
        : WEEKDAY_NAMES[when.getDay()];
      var meta = dayLabel + " - " + when.toLocaleDateString() + " " + when.toLocaleTimeString([], { hour: "2-digit", minute: "2-digit" });
      return '<div class="zoom-schedule-row" data-id="' + s.id + '">' +
        '<span>' +
          '<span class="zoom-schedule-time">' + meta + '</span>' +
          '<span class="zoom-schedule-meta">' + s.status + '</span>' +
          '<span class="zoom-schedule-link">' + s.meetingUrl + '</span>' +
        '</span>' +
        (s.status === "pending" || s.status === "joining" ? '<button class="secondary zoom-cancel-btn">Cancel</button>' : '') +
        '</div>';
    }).join("") || '<p class="hint">No scheduled joins.</p>';

    Array.prototype.forEach.call(zoomSchedulesEl.querySelectorAll(".zoom-cancel-btn"), function (btn) {
      btn.addEventListener("click", function () {
        var id = btn.closest(".zoom-schedule-row").dataset.id;
        LinkSuite.cancelZoomJoin({ scheduleId: id }).then(function (res) {
          if (res.ok) {
            zoomSchedules = zoomSchedules.filter(function (s) { return s.id !== id; });
            renderZoomSchedules();
            logLine("Zoom auto-join cancelled.");
          }
        });
      });
    });
  }

  function refreshZoomSchedules() {
    LinkSuite.listZoomSchedules().then(function (res) {
      if (res.ok) {
        zoomSchedules = res.schedules || [];
        renderZoomSchedules();
      }
    }).catch(function () { /* not connected yet - nothing to show */ });
  }
  window.zoomSchedulesAutoLoad = refreshZoomSchedules;

  document.getElementById("zoomScheduleBtn").addEventListener("click", function () {
    var url = document.getElementById("meetingUrl").value;
    zoomScheduleStatus.textContent = "Scheduling...";
    if (!url) { zoomScheduleStatus.textContent = "Enter a meeting link above first."; return; }

    var payload = { url: url, recurrence: zoomRecurrence };
    if (zoomRecurrence === "weekly") {
      var time = document.getElementById("zoomWeeklyTime").value; // "HH:mm" in local time
      if (!time) { zoomScheduleStatus.textContent = "Pick a time."; return; }
      if (zoomSelectedWeekdays.length === 0) { zoomScheduleStatus.textContent = "Pick at least one weekday."; return; }
      // Anchor date/time is just today at the chosen local time, converted to UTC - the PC only uses
      // its time-of-day component plus the weekday list; it works out the real next occurrence(s).
      var anchor = new Date();
      var parts = time.split(":");
      anchor.setHours(Number(parts[0]), Number(parts[1]), 0, 0);
      payload.joinAtUtc = anchor.toISOString();
      payload.weekdays = zoomSelectedWeekdays.slice();
    } else {
      var when = document.getElementById("zoomJoinAt").value; // "YYYY-MM-DDTHH:mm" in local time
      if (!when) { zoomScheduleStatus.textContent = "Pick a date and time."; return; }
      payload.joinAtUtc = new Date(when).toISOString();
    }

    LinkSuite.scheduleZoomJoin(payload).then(function (res) {
      if (res.ok) {
        zoomScheduleStatus.textContent = "Scheduled.";
        refreshZoomSchedules();
        logLine("Zoom auto-join scheduled" + (zoomRecurrence === "weekly" ? " (weekly)" : "") + " for " + new Date(res.joinAtUtc).toLocaleString() + ".");
      } else {
        zoomScheduleStatus.textContent = "Failed: " + res.error;
      }
    }).catch(function (err) {
      zoomScheduleStatus.textContent = "Failed: " + (err.message || err);
    });
  });

  LinkSuite.addListener("zoomAutoJoinResult", function (data) {
    refreshZoomSchedules(); // PC has already advanced/cleared its own status - pick that up fresh
    if (data.ok) {
      var msg = "Zoom auto-join: joined" + (data.savedAs ? " - screenshot saved to Downloads (" + data.savedAs + ")" : "") +
        (data.note ? ". " + data.note : ".");
      logLine(msg);
    } else {
      logLine("Zoom auto-join failed: " + data.error);
    }
  });

  renderZoomSchedules();
  refreshZoomSchedules();

  // ---- PC system stats ----
  var statsResult = document.getElementById("statsResult");
  var statsSummary = document.getElementById("statsSummary");
  var statsProcesses = document.getElementById("statsProcesses");
  var statsBtn = document.getElementById("statsBtn");
  var statsStopBtn = document.getElementById("statsStopBtn");
  var statsTimer = null;

  function pollStatsOnce() {
    LinkSuite.requestStats().then(function (res) {
      statsResult.classList.remove("hidden");
      window.addStats(res);
      statsProcesses.innerHTML = "";
      (res.topProcesses || []).forEach(function (p) {
        var li = document.createElement("li");
        li.textContent = p.name + " (pid " + p.pid + ") - " + p.memMb + " MB";
        statsProcesses.appendChild(li);
      });
    }).catch(function (err) {
      logLine("Stats request failed: " + (err.message || err));
    });
  }

  statsBtn.addEventListener("click", function () {
    statsBtn.classList.add("hidden");
    statsStopBtn.classList.remove("hidden");
    pollStatsOnce();
    statsTimer = setInterval(pollStatsOnce, 2000);
    logLine("Watching PC stats...");
  });
  statsStopBtn.addEventListener("click", function () {
    clearInterval(statsTimer);
    statsTimer = null;
    statsBtn.classList.remove("hidden");
    statsStopBtn.classList.add("hidden");
    statsResult.classList.add("hidden");
    logLine("Stopped watching PC stats.");
  });

  document.getElementById("pcUnlockSetupBtn").addEventListener("click", function () {
    var btn = document.getElementById("pcUnlockSetupBtn");
    var status = document.getElementById("pcUnlockStatus");
    btn.disabled = true;
    status.textContent = "Setting up...";
    LinkSuite.pcUnlockSetup().then(function () {
      status.textContent = "Done - this phone can now be asked to approve a PC unlock. " +
        "Make sure you've also done \"Set up phone unlock\" in the PC's tray menu.";
    }).catch(function (err) {
      status.textContent = "Failed: " + (err.message || err);
    }).finally(function () { btn.disabled = false; });
  });

  var terminalCommand = document.getElementById("terminalCommand");
  var terminalOutput = document.getElementById("terminalOutput");
  var terminalRunBtn = document.getElementById("terminalRunBtn");
  terminalRunBtn.addEventListener("click", function () {
    var command = terminalCommand.value.trim();
    if (!command) return;
    terminalRunBtn.disabled = true;
    logLine("Running on PC: " + command);
    LinkSuite.runTerminalCommand({ command: command }).then(function (res) {
      terminalRunBtn.disabled = false;
      terminalOutput.textContent = res.output || "(no output)";
      terminalOutput.classList.remove("hidden");
      logLine("Command finished (exit code " + res.exitCode + ").");
    }).catch(function (err) {
      terminalRunBtn.disabled = false;
      logLine("Command failed: " + (err.message || err));
    });
  });

  // ---- Brightness ----
  function loadBrightness() {
    LinkSuite.getBrightness().then(function (res) {
      if (res.ok) {
        brightnessSlider.value = res.level;
        brightnessValue.textContent = res.level;
        brightnessSlider.disabled = false;
        brightnessStatus.textContent = "";
      } else {
        brightnessSlider.disabled = true;
        brightnessValue.textContent = "--";
        brightnessStatus.textContent = res.error || "Brightness can't be controlled on this PC.";
      }
    }).catch(function (err) {
      brightnessSlider.disabled = true;
      brightnessStatus.textContent = "Couldn't read brightness: " + (err.message || err);
    });
  }

  brightnessSlider.addEventListener("input", function () {
    brightnessValue.textContent = brightnessSlider.value;
  });
  // "change" fires when the finger lifts, so the PC gets one command per adjustment, not a flood.
  brightnessSlider.addEventListener("change", function () {
    var level = parseInt(brightnessSlider.value, 10);
    LinkSuite.setBrightness({ level: level }).then(function (res) {
      if (res.ok) {
        brightnessStatus.textContent = "";
      } else {
        brightnessStatus.textContent = res.error || "Couldn't change brightness.";
        loadBrightness();
      }
    }).catch(function (err) {
      brightnessStatus.textContent = "Couldn't change brightness: " + (err.message || err);
    });
  });

  // ---- Power ----
  var POWER_TEXT = {
    lock:      { ask: null,                                      done: "PC locked." },
    sleep:     { ask: "Put the PC to sleep?",                    done: "PC is going to sleep. This phone reconnects when it wakes." },
    hibernate: { ask: "Hibernate the PC?",                       done: "PC is hibernating. This phone reconnects when it is turned back on." },
    restart:   { ask: "Restart the PC? Unsaved work may be lost.", done: "PC is restarting. This phone reconnects when it is back up." },
    shutdown:  { ask: "Shut down the PC? Unsaved work may be lost.", done: "PC is shutting down." }
  };
  Array.prototype.forEach.call(document.querySelectorAll("[data-power]"), function (btn) {
    btn.addEventListener("click", function () {
      var action = btn.getAttribute("data-power");
      if (action === "lock" && pcIsLocked) { showPcUnlockGuidance(); return; }
      if (POWER_TEXT[action].ask && !window.confirm(POWER_TEXT[action].ask)) return;
      powerStatus.textContent = "Sending...";
      LinkSuite.powerAction({ action: action }).then(function (res) {
        if (res.ok) {
          powerStatus.textContent = POWER_TEXT[action].done;
          logLine(POWER_TEXT[action].done);
          if (action === "lock") setLockUi(true);
        } else {
          powerStatus.textContent = res.error || "The PC refused that action.";
          logLine("Power action failed: " + powerStatus.textContent);
        }
      }).catch(function (err) {
        powerStatus.textContent = "Failed: " + (err.message || err);
      });
    });
  });

  // ---- PC lock status ----
  // There is still no remote "tap to unlock from here": the Windows lock screen runs on a secure
  // desktop that blocks input from any ordinary app, by design, and the actual unlock has to start
  // from the "Unlock with LinkSuite" tile on the PC's own lock screen - that's what tells Windows a
  // sign-in is actually being attempted. What this button *can* do once the PC is locked is the part
  // that's genuinely useful from the phone: confirm phone-unlock is actually set up (so nobody
  // discovers it isn't only once they're standing at a locked PC with no prompt coming) and say
  // exactly what to do next, instead of just sitting there disabled.
  var lockBtn = document.getElementById("lockBtn");
  var pcUnlockGuidance = document.getElementById("pcUnlockGuidance");
  var pcIsLocked = false;
  // Same lock-state signal the Lock card already gets (lockStateChanged / requestLockState) - this
  // just also reflects it next to the Zoom scheduler, since a locked PC can't have its join/mute
  // buttons clicked automatically (Windows blocks UI automation on the lock screen) and someone
  // scheduling a meeting should be able to see that at a glance instead of only finding out from a
  // "couldn't find the expected controls" note after the fact.
  var zoomPcLockStatus = document.getElementById("zoomPcLockStatus");
  function setLockUi(locked) {
    pcIsLocked = locked;
    lockBtn.disabled = false;
    lockBtn.textContent = locked ? "Unlock with LinkSuite" : "Lock PC";
    if (!locked) pcUnlockGuidance.textContent = "";
    if (zoomPcLockStatus) {
      zoomPcLockStatus.textContent = locked
        ? "PC status: locked - a scheduled meeting can still open, but mic/camera can't be auto-muted until it's unlocked."
        : "PC status: unlocked.";
    }
  }
  function refreshLockState() {
    LinkSuite.requestLockState().then(function (res) { setLockUi(!!res.locked); }).catch(function () { /* leave as-is */ });
  }
  LinkSuite.addListener("lockStateChanged", function (data) { setLockUi(!!data.locked); });

  function showPcUnlockGuidance() {
    pcUnlockGuidance.textContent = "Checking...";
    LinkSuite.pcUnlockIsSetUp().then(function (res) {
      pcUnlockGuidance.textContent = res.setUp
        ? "Go to the PC and tap \"Unlock with LinkSuite\" on its lock screen - this phone will then ask you to confirm with your fingerprint/face."
        : "Phone unlock isn't set up on this phone yet - see the \"PC unlock with this phone\" card below to set it up first.";
    }).catch(function (err) {
      pcUnlockGuidance.textContent = "Couldn't check: " + (err.message || err);
    });
  }

  // ---- Now playing (mirrored from the PC; the phone also gets a real Android media
  // notification for this via NowPlayingNotifier, this is just the in-app view) ----
  var nowPlaying = document.getElementById("nowPlaying");
  var nowPlayingTitle = document.getElementById("nowPlayingTitle");
  var nowPlayingArtist = document.getElementById("nowPlayingArtist");
  function applyNowPlaying(data) {
    if (!data || !data.available || (!data.title && !data.artist)) {
      nowPlaying.classList.add("hidden");
      return;
    }
    nowPlayingTitle.textContent = data.title || "(untitled)";
    nowPlayingArtist.textContent = data.artist + (data.playing ? "" : " - paused");
    nowPlaying.classList.remove("hidden");
  }
  LinkSuite.addListener("nowPlayingChanged", applyNowPlaying);
  function loadNowPlaying() {
    LinkSuite.requestNowPlaying().then(applyNowPlaying).catch(function () { /* fine - PC may not support it */ });
  }

  // Shown once per app run so the file-transfer/now-playing notifications actually appear on
  // Android 13+ - deliberately tap-triggered, not automatic (see requestNotificationPermission's
  // own comment for why: the system dialog stealing focus broke clipboard sync when it was tried
  // automatically during connect).
  var enableNotificationsBtn = document.getElementById("enableNotificationsBtn");
  if (LinkSuite.requestNotificationPermission) enableNotificationsBtn.classList.remove("hidden");
  enableNotificationsBtn.addEventListener("click", function () {
    LinkSuite.requestNotificationPermission().then(function (res) {
      if (res.granted) enableNotificationsBtn.classList.add("hidden");
    }).catch(function () {});
  });

  // ---- Media controls ----
  var mediaStatus = document.getElementById("mediaStatus");
  Array.prototype.forEach.call(document.querySelectorAll("[data-media]"), function (btn) {
    btn.addEventListener("click", function () {
      var action = btn.getAttribute("data-media");
      LinkSuite.mediaControl({ action: action }).then(function (res) {
        mediaStatus.textContent = res.ok ? "" : (res.error || "The PC refused that action.");
        if (res.ok && action === "mute") loadVolume(); // mute can change the level's "muted" flag
      }).catch(function (err) {
        mediaStatus.textContent = "Failed: " + (err.message || err);
      });
    });
  });

  // ---- Volume (absolute level, not the +/- step the media keys use) ----
  var volumeSlider = document.getElementById("volumeSlider");
  var volumeValue = document.getElementById("volumeValue");
  function loadVolume() {
    LinkSuite.getVolume().then(function (res) {
      volumeSlider.value = res.level;
      volumeValue.textContent = res.muted ? res.level + " (muted)" : res.level;
      volumeSlider.disabled = false;
    }).catch(function (err) {
      volumeSlider.disabled = true;
      mediaStatus.textContent = "Couldn't read volume: " + (err.message || err);
    });
  }
  volumeSlider.addEventListener("input", function () { volumeValue.textContent = volumeSlider.value; });
  // "change" fires when the finger lifts, so the PC gets one command per adjustment, not a flood.
  volumeSlider.addEventListener("change", function () {
    LinkSuite.setVolume({ level: parseInt(volumeSlider.value, 10) }).then(function (res) {
      volumeValue.textContent = res.muted ? res.level + " (muted)" : res.level;
    }).catch(function (err) {
      mediaStatus.textContent = "Couldn't change volume: " + (err.message || err);
      loadVolume();
    });
  });

  refreshPairedState();

  // Pairing is permanent: if this phone is already paired, connect straight away - no button press,
  // and the connection re-establishes itself whenever it drops.
  LinkSuite.getPairedPeer().then(function (res) {
    if (res.paired) startConnection();
  });
});
