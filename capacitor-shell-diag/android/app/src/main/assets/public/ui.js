// Tabs, log panel and performance graph. Only changes layout; app.js keeps the behaviour.
(function () {
  // "Task Manager" merges what used to be the separate Stats tab (the live CPU/RAM/GPU/Disk graph)
  // with the Tools tab's app/service lists - same idea as Windows' own Task Manager window, which
  // is exactly what was asked for: one place for "what's using my PC right now", with one search
  // box across all of it. Terminal and the connection diagnostic aren't task-manager-shaped things,
  // so they stay behind in a (now smaller) Tools tab.
  var tabs = ["Home", "Share", "Media", "Task Manager", "Tools", "Logs"];
  var byTitle = { "Clipboard sync": "Share", "Files": "Share", "Browse PC files": "Share", "PC screenshot": "Share",
    "PC webcam": "Media", "PC microphone": "Media", "Media controls": "Media",
    "Share this phone's screen": "Media", "Watch PC's screen": "Media", "Remote mouse & keyboard": "Media",
    "PC system stats": "Task Manager", "PC apps": "Task Manager", "PC services": "Task Manager",
    "Terminal": "Tools", "Connection diagnostic": "Tools" };

  var log = document.getElementById("log");
  var logCard = document.createElement("section");
  logCard.className = "card";
  logCard.innerHTML = '<h2>Activity log</h2><button class="secondary">Clear log</button>';
  log.parentNode.insertBefore(logCard, log);
  logCard.appendChild(log);
  logCard.querySelector("button").onclick = function () { log.innerHTML = ""; };
  new MutationObserver(function (changes) {
    changes.forEach(function (c) {
      c.addedNodes.forEach(function (n) {
        if (n.dataset) n.dataset.time = new Date().toLocaleTimeString();
      });
    });
    while (log.children.length > 200) log.removeChild(log.lastChild);
  }).observe(log, { childList: true });

  var cards = Array.prototype.slice.call(document.querySelectorAll("section.card"));
  cards.forEach(function (c) {
    var title = c.querySelector("h2").textContent.trim();
    c.dataset.tab = c === logCard ? "Logs" : byTitle[title] || "Home";
  });

  var offline = document.createElement("p");
  offline.className = "hint";
  offline.textContent = "Connect to your PC on the Home tab to use this.";
  document.body.insertBefore(offline, logCard);
  var connected = document.getElementById("connectedPanel");

  var nav = document.createElement("nav");
  var current = "Home";
  function show(name) {
    current = name;
    cards.forEach(function (c) { c.classList.toggle("off-tab", c.dataset.tab !== name); });
    Array.prototype.forEach.call(nav.children, function (b) { b.classList.toggle("active", b.textContent === name); });
    var needsPc = name === "Share" || name === "Media" || name === "Task Manager";
    offline.classList.toggle("off-tab", !(needsPc && connected.classList.contains("hidden")));
    window.scrollTo(0, 0);
    // Load the apps/services lists the first time the tab is actually opened, rather than leaving
    // them empty until the user taps "Running"/"Installed"/"Refresh" themselves - the merged tab is
    // supposed to read like Windows' own Task Manager, which shows you something the moment you open
    // it. window.taskManagerAutoLoad is set up by app.js, once, the first time this fires.
    if (name === "Task Manager" && window.taskManagerAutoLoad) window.taskManagerAutoLoad();
  }
  tabs.forEach(function (name) {
    var b = document.createElement("button");
    b.textContent = name;
    b.onclick = function () { show(name); draw(); };
    nav.appendChild(b);
  });
  document.body.appendChild(nav);
  new MutationObserver(function () { show(current); }).observe(connected, { attributes: true });

  var history = [];
  var summary = document.getElementById("statsSummary");
  var canvas = document.createElement("canvas");
  var legend = document.createElement("p");
  legend.className = "hint";
  legend.innerHTML = '<span class="cpu">● CPU %</span> &nbsp; <span class="ram">● RAM %</span> &nbsp; ' +
    '<span class="gpu">● GPU %</span> &nbsp; <span class="disk">● Disk %</span> &nbsp; 0–100%, last 60 readings';
  summary.parentNode.insertBefore(canvas, summary.nextSibling);
  summary.parentNode.insertBefore(legend, canvas.nextSibling);

  var seriesColor = getComputedStyle(document.documentElement);
  function cssVar(name, fallback) { var v = seriesColor.getPropertyValue(name); return v ? v.trim() : fallback; }

  function draw() {
    var width = canvas.clientWidth, height = 160, scale = window.devicePixelRatio || 1;
    if (!width) return;
    canvas.width = width * scale;
    canvas.height = height * scale;
    var g = canvas.getContext("2d");
    g.scale(scale, scale);
    g.strokeStyle = cssVar("--border", "#e5e5e5");
    g.fillStyle = cssVar("--text-muted", "#767676");
    g.font = "10px sans-serif";
    [0, 25, 50, 75, 100].forEach(function (v) {
      var y = height - 6 - v * (height - 12) / 100;
      g.beginPath(); g.moveTo(26, y); g.lineTo(width, y); g.stroke();
      g.fillText(v, 0, y + 3);
    });
    [["cpu", cssVar("--accent", "#2563eb")], ["ram", cssVar("--success", "#1aa362")],
     ["gpu", "#b35cff"], ["disk", "#e08a00"]].forEach(function (series) {
      g.strokeStyle = g.fillStyle = series[1];
      g.lineWidth = 2;
      g.beginPath();
      var started = false;
      history.forEach(function (point, i) {
        var v = point[series[0]];
        var x = 26 + i * (width - 30) / 59;
        if (v === null || v === undefined) { started = false; return; }
        var y = height - 6 - v * (height - 12) / 100;
        if (!started) { g.moveTo(x, y); started = true; } else g.lineTo(x, y);
        g.fillRect(x - 1.5, y - 1.5, 3, 3);
      });
      g.stroke();
    });
  }

  function fmtRate(bytesPerSec) {
    if (bytesPerSec === null || bytesPerSec === undefined) return null;
    if (bytesPerSec >= 1024 * 1024) return (bytesPerSec / 1024 / 1024).toFixed(1) + " MB/s";
    if (bytesPerSec >= 1024) return (bytesPerSec / 1024).toFixed(0) + " KB/s";
    return bytesPerSec.toFixed(0) + " B/s";
  }

  var detailsEl = document.getElementById("statsDetails");
  var drivesEl = document.getElementById("statsDrives");

  window.addStats = function (res) {
    var ram = res.usedRamMb > 0 && res.totalRamMb > 0 ? res.usedRamMb * 100 / res.totalRamMb : null;
    var gpuPercent = res.gpu && res.gpu.available ? res.gpu.percent : null;
    var diskPercent = res.disk && res.disk.available ? res.disk.percent : null;
    history.push({ cpu: res.cpuPercent, ram: ram, gpu: gpuPercent, disk: diskPercent });
    if (history.length > 60) history.shift();

    var cpuLabel = res.cpu && res.cpu.name ? res.cpu.name : "CPU";
    summary.textContent = cpuLabel + " — " + res.cpuPercent.toFixed(1) + "% · RAM " +
      (ram === null ? res.totalRamMb + " MB total (update the PC app for usage)" : ram.toFixed(0) + "%");

    if (detailsEl) {
      var rows = [];
      if (res.cpu) {
        var mhzText = res.cpu.mhz ? (res.cpu.mhz / 1000).toFixed(2) + " GHz" : "";
        rows.push(["CPU", [res.cpu.cores + " cores", mhzText].filter(Boolean).join(" · ")]);
      }
      if (res.gpu) {
        if (res.gpu.available) {
          rows.push(["GPU", (res.gpu.name || "GPU") + " — " + res.gpu.percent.toFixed(0) + "%" +
            (res.gpu.vramTotalMb ? " · " + (res.gpu.vramTotalMb / 1024).toFixed(1) + " GB VRAM" : "")]);
        } else if (res.gpu.name) {
          rows.push(["GPU", res.gpu.name + " (usage unavailable)"]);
        }
      }
      if (res.disk && res.disk.available) {
        rows.push(["Disk", res.disk.percent.toFixed(0) + "% busy · read " + fmtRate(res.disk.readBytesPerSec) +
          " · write " + fmtRate(res.disk.writeBytesPerSec)]);
      }
      detailsEl.innerHTML = rows.map(function (r) {
        return '<p class="hint"><strong>' + r[0] + ':</strong> ' + r[1] + '</p>';
      }).join("");
    }

    if (drivesEl) {
      var drives = (res.disk && res.disk.drives) || [];
      drivesEl.innerHTML = drives.map(function (d) {
        var pct = d.totalGb > 0 ? Math.round((d.totalGb - d.freeGb) * 100 / d.totalGb) : 0;
        return '<div class="drive-row"><span class="drive-name">' + d.name + '</span>' +
          '<div class="progress-track"><div class="progress-fill" style="width:' + pct + '%"></div></div>' +
          '<span class="drive-size">' + (d.totalGb - d.freeGb).toFixed(0) + ' / ' + d.totalGb.toFixed(0) + ' GB</span></div>';
      }).join("");
    }

    draw();
  };
  show("Home");
})();
