// Tabs, log panel and performance graph. Only changes layout; app.js keeps the behaviour.
(function () {
  // "Task Manager" merges what used to be the separate Stats tab (the live CPU/RAM/GPU/Disk graph)
  // with the Tools tab's app/service lists - same idea as Windows' own Task Manager window, which
  // is exactly what was asked for: one place for "what's using my PC right now", with one search
  // box across all of it. Terminal and the connection diagnostic aren't task-manager-shaped things,
  // so they stay behind in a (now smaller) Tools tab.
  // "Remote Control" is its own tab now (it used to be one more card buried inside Media, below the
  // webcam/screen-share controls) - mouse + keyboard is a different kind of thing from "watch/share a
  // video feed" and deserved its own place rather than requiring a scroll past Media's other cards.
  // That's one more tab than before, so the bottom bar below is now horizontally scrollable instead
  // of trying to squeeze every label into the screen width - see the nav-building code further down.
  var tabs = ["Home", "Share", "Media", "Remote Control", "Task Manager", "Tools", "Logs"];
  var byTitle = { "Clipboard sync": "Share", "Files": "Share", "Browse PC files": "Share", "PC screenshot": "Share",
    "PC webcam": "Media", "PC microphone": "Media", "Media controls": "Media",
    "Share this phone's screen": "Media", "Watch PC's screen": "Media", "Open meeting on PC": "Media",
    "Remote mouse & keyboard": "Remote Control",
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
    Array.prototype.forEach.call(nav.children, function (b) {
      var isActive = b.textContent === name;
      b.classList.toggle("active", isActive);
      // The nav scrolls horizontally now (7 tabs don't fit at a readable size otherwise) - keep the
      // active tab in view whenever it's switched programmatically, not just by the user scrolling
      // to it and tapping.
      if (isActive && b.scrollIntoView) b.scrollIntoView({ behavior: "smooth", inline: "center", block: "nearest" });
    });
    var needsPc = name === "Share" || name === "Media" || name === "Remote Control" || name === "Task Manager";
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

  // Separate CPU/RAM/GPU/Disk/Battery graphs, one per metric - replaces the old single chart that
  // overlaid all four lines on one 0-100 axis (hard to read once two lines crossed). Each graph gets
  // its own canvas, its own current-value readout, and a filled gradient under the line so the eye
  // can read "busy vs idle" at a glance without needing the legend at all.
  var history = [];
  var summary = document.getElementById("statsSummary");
  var seriesColor = getComputedStyle(document.documentElement);
  function cssVar(name, fallback) { var v = seriesColor.getPropertyValue(name); return v ? v.trim() : fallback; }

  var graphDefs = [
    { key: "cpu", label: "CPU", color: cssVar("--accent", "#2563eb"), suffix: "%" },
    { key: "ram", label: "Memory", color: cssVar("--success", "#1aa362"), suffix: "%" },
    { key: "gpu", label: "GPU", color: "#b35cff", suffix: "%" },
    { key: "disk", label: "Disk", color: "#e08a00", suffix: "%" },
    { key: "battery", label: "Battery", color: "#e0457a", suffix: "%" }
  ];

  var graphsWrap = document.createElement("div");
  graphsWrap.className = "stat-graphs";
  summary.parentNode.insertBefore(graphsWrap, summary.nextSibling);

  graphDefs.forEach(function (def) {
    var block = document.createElement("div");
    block.className = "stat-graph-block";
    block.innerHTML = '<div class="stat-graph-head"><span class="stat-graph-label" style="color:' + def.color +
      '">' + def.label + '</span><span class="stat-graph-value">—</span></div>';
    var canvas = document.createElement("canvas");
    canvas.className = "stat-graph-canvas";
    block.appendChild(canvas);
    graphsWrap.appendChild(block);
    def.canvas = canvas;
    def.valueEl = block.querySelector(".stat-graph-value");
    def.note = document.createElement("p");
    def.note.className = "hint stat-graph-note";
    block.appendChild(def.note);
  });

  function hexToRgba(hex, alpha) {
    var m = /^#([0-9a-f]{6})$/i.exec(hex);
    if (!m) return "rgba(128,128,128," + alpha + ")";
    var n = parseInt(m[1], 16);
    return "rgba(" + ((n >> 16) & 255) + "," + ((n >> 8) & 255) + "," + (n & 255) + "," + alpha + ")";
  }

  function drawOne(def) {
    var canvas = def.canvas;
    var width = canvas.clientWidth, height = 92, scale = window.devicePixelRatio || 1;
    if (!width) return;
    canvas.width = width * scale;
    canvas.height = height * scale;
    var g = canvas.getContext("2d");
    g.scale(scale, scale);
    g.clearRect(0, 0, width, height);

    g.strokeStyle = cssVar("--border", "#e5e5e5");
    g.fillStyle = cssVar("--text-muted", "#767676");
    g.font = "9px sans-serif";
    [0, 50, 100].forEach(function (v) {
      var y = height - 4 - v * (height - 10) / 100;
      g.beginPath(); g.moveTo(22, y); g.lineTo(width, y); g.stroke();
      g.fillText(v, 0, y + 3);
    });

    var points = [];
    history.forEach(function (point, i) {
      var v = point[def.key];
      if (v === null || v === undefined) return;
      var x = 22 + i * (width - 26) / 59;
      var y = height - 4 - v * (height - 10) / 100;
      points.push({ x: x, y: y });
    });

    if (points.length > 1) {
      // Filled area under the line, using the metric's own color at low alpha, for an at-a-glance
      // "how busy" read - a thin line alone is easy to miss on a small phone screen.
      var gradient = g.createLinearGradient(0, 0, 0, height);
      gradient.addColorStop(0, hexToRgba(def.color, 0.35));
      gradient.addColorStop(1, hexToRgba(def.color, 0.02));
      g.beginPath();
      g.moveTo(points[0].x, height - 4);
      points.forEach(function (p) { g.lineTo(p.x, p.y); });
      g.lineTo(points[points.length - 1].x, height - 4);
      g.closePath();
      g.fillStyle = gradient;
      g.fill();

      g.strokeStyle = def.color;
      g.lineWidth = 2;
      g.lineJoin = "round";
      g.beginPath();
      points.forEach(function (p, i) { if (i === 0) g.moveTo(p.x, p.y); else g.lineTo(p.x, p.y); });
      g.stroke();
    }
  }

  function draw() {
    graphDefs.forEach(drawOne);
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
    var batteryPercent = res.battery && res.battery.available ? res.battery.percent : null;
    history.push({ cpu: res.cpuPercent, ram: ram, gpu: gpuPercent, disk: diskPercent, battery: batteryPercent });
    if (history.length > 60) history.shift();

    var cpuLabel = res.cpu && res.cpu.name ? res.cpu.name : "CPU";
    summary.textContent = cpuLabel + " — " + res.cpuPercent.toFixed(1) + "% · RAM " +
      (ram === null ? res.totalRamMb + " MB total (update the PC app for usage)" : ram.toFixed(0) + "%");

    // Per-graph current-value readout + a one-line note for whichever metrics aren't just a plain
    // percentage (GPU/disk/battery can each be legitimately "not available" on a given PC).
    graphDefs.forEach(function (def) {
      var v = history[history.length - 1][def.key];
      def.valueEl.textContent = (v === null || v === undefined) ? "—" : v.toFixed(0) + def.suffix;
    });
    var gpuDef = graphDefs[2], diskDef = graphDefs[3], batteryDef = graphDefs[4];
    gpuDef.note.textContent = res.gpu && !res.gpu.available
      ? (res.gpu.note || (res.gpu.name ? res.gpu.name + " (usage unavailable)" : "Not available on this PC"))
      : (res.gpu && res.gpu.name ? res.gpu.name : "");
    diskDef.note.textContent = res.disk && res.disk.available
      ? ("read " + (fmtRate(res.disk.readBytesPerSec) || "0 B/s") + " · write " + (fmtRate(res.disk.writeBytesPerSec) || "0 B/s"))
      : "Not available on this PC";
    batteryDef.note.textContent = res.battery && res.battery.available
      ? (res.battery.charging ? "Charging" : "On battery")
      : "No battery on this PC";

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
