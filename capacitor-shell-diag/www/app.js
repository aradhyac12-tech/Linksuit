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

  function refreshPairedState() {
    LinkSuite.getPairedPeer().then(function (res) {
      if (res.paired) {
        setBadge("Paired", "badge-paired");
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
      } else if (res.status === "rejected") {
        logLine("Pairing rejected: " + res.reason);
      } else {
        logLine("Pairing timed out - approve it on the PC within the time window.");
      }
    }).catch(function (err) {
      logLine("Pairing failed: " + (err.message || err));
    });
  });

  document.getElementById("connectBtn").addEventListener("click", function () {
    logLine("Connecting...");
    LinkSuite.connect().then(function () {
      logLine("Connected.");
      connectedPanel.classList.remove("hidden");
    }).catch(function (err) {
      logLine("Connect failed: " + (err.message || err));
    });
  });

  document.getElementById("forgetBtn").addEventListener("click", function () {
    LinkSuite.forget().then(function () {
      connectedPanel.classList.add("hidden");
      logLine("Pairing forgotten.");
      refreshPairedState();
    });
  });

  document.getElementById("pushClipboardBtn").addEventListener("click", function () {
    LinkSuite.pushClipboard().then(function (res) {
      if (res.status === "sent") {
        logLine("Sent clipboard: " + res.text);
      } else if (res.status === "empty") {
        logLine("Clipboard is empty.");
      }
    }).catch(function (err) {
      logLine("Push failed: " + (err.message || err));
    });
  });

  LinkSuite.addListener("clipboardReceived", function (data) {
    lastReceived.classList.remove("hidden");
    lastReceivedText.textContent = data.text;
    logLine("Received clipboard from PC.");
  });

  refreshPairedState();
});
