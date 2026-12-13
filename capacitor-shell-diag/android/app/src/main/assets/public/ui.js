// Tabs, log panel and performance graph. Only changes layout; app.js keeps the behaviour.
(function () {
  var tabs = ["Home", "Share", "Media", "Stats", "Tools", "Logs"];
  var byTitle = { "Clipboard sync": "Share", "Files": "Share", "Browse PC files": "Share", "PC screenshot": "Share",
    "PC webcam": "Media", "PC microphone": "Media", "Media controls": "Media",
    "Share this phone's screen": "Media", "PC system stats": "Stats",
    "PC apps": "Tools", "PC services": "Tools",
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
    var needsPc = name === "Share" || name === "Media" || name === "Stats";
    offline.classList.toggle("off-tab", !(needsPc && connected.classList.contains("hidden")));
    window.scrollTo(0, 0);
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
  legend.innerHTML = '<span class="cpu">● CPU %</span> &nbsp; <span class="ram">● RAM %</span> &nbsp; 0–100%, last 60 readings';
  summary.parentNode.insertBefore(canvas, summary.nextSibling);
  summary.parentNode.insertBefore(legend, canvas.nextSibling);

  function draw() {
    var width = canvas.clientWidth, height = 160, scale = window.devicePixelRatio || 1;
    if (!width) return;
    canvas.width = width * scale;
    canvas.height = height * scale;
    var g = canvas.getContext("2d");
    g.scale(scale, scale);
    g.strokeStyle = "#e5e5e5";
    g.fillStyle = "#767676";
    g.font = "10px sans-serif";
    [0, 25, 50, 75, 100].forEach(function (v) {
      var y = height - 6 - v * (height - 12) / 100;
      g.beginPath(); g.moveTo(26, y); g.lineTo(width, y); g.stroke();
      g.fillText(v, 0, y + 3);
    });
    [["cpu", "#2563eb"], ["ram", "#1e8e5a"]].forEach(function (series) {
      g.strokeStyle = g.fillStyle = series[1];
      g.lineWidth = 2;
      g.beginPath();
      history.forEach(function (point, i) {
        var v = point[series[0]];
        if (v === null) return;
        var x = 26 + i * (width - 30) / 59, y = height - 6 - v * (height - 12) / 100;
        if (i === 0) g.moveTo(x, y); else g.lineTo(x, y);
        g.fillRect(x - 1.5, y - 1.5, 3, 3);
      });
      g.stroke();
    });
  }

  window.addStats = function (res) {
    var ram = res.usedRamMb > 0 && res.totalRamMb > 0 ? res.usedRamMb * 100 / res.totalRamMb : null;
    history.push({ cpu: res.cpuPercent, ram: ram });
    if (history.length > 60) history.shift();
    summary.textContent = "CPU " + res.cpuPercent.toFixed(1) + "% · RAM " +
      (ram === null ? res.totalRamMb + " MB total (update the PC app for usage)" : ram.toFixed(0) + "%");
    draw();
  };
  show("Home");
})();
