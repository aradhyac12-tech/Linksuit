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
        connectedPanel.classList.remove("hidden");
      } else if (res.status === "rejected") {
        logLine("Pairing rejected: " + res.reason);
      } else if (res.status === "timeout") {
        logLine("Pairing timed out - approve it on the PC within the time window.");
      }
    }).catch(function (err) {
      logLine("Scan failed: " + (err.message || err));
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

  // ---- Files ----
  var filesReceived = document.getElementById("filesReceived");
  document.getElementById("sendFileBtn").addEventListener("click", function () {
    logLine("Opening file picker...");
    LinkSuite.pickAndSendFile().then(function (res) {
      logLine("Sent " + res.name + " (" + res.bytes + " bytes).");
    }).catch(function (err) {
      logLine("Send failed: " + (err.message || err));
    });
  });
  LinkSuite.addListener("fileReceived", function (data) {
    var p = document.createElement("div");
    p.textContent = "Received: " + data.name;
    filesReceived.prepend(p);
    logLine("Received file from PC: " + data.name);
  });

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
  });

  // ---- Microphone ----
  var micStatus = document.getElementById("micStatus");
  var micBtn = document.getElementById("micBtn");
  var micStopBtn = document.getElementById("micStopBtn");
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
  LinkSuite.addListener("micFrameReceived", function (data) {
    micStatus.textContent = "Listening (received " + data.bytes + "-byte frame)";
  });

  // ---- Call-aware auto-mute ----
  var callStateBtn = document.getElementById("callStateBtn");
  var callStateStopBtn = document.getElementById("callStateStopBtn");
  callStateBtn.addEventListener("click", function () {
    LinkSuite.startCallStateReporting().then(function (res) {
      if (res.granted) {
        logLine("Reporting call state to PC.");
      } else {
        logLine("Phone-state permission not granted; call-state reporting is off.");
      }
      callStateBtn.classList.add("hidden");
      callStateStopBtn.classList.remove("hidden");
    }).catch(function (err) {
      logLine("Could not start call-state reporting: " + (err.message || err));
    });
  });
  callStateStopBtn.addEventListener("click", function () {
    LinkSuite.stopCallStateReporting().then(function () {
      callStateBtn.classList.remove("hidden");
      callStateStopBtn.classList.add("hidden");
      logLine("Stopped call-state reporting.");
    });
  });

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
      statsSummary.textContent = "CPU: " + res.cpuPercent.toFixed(1) + "% · RAM: " + res.totalRamMb + " MB";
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

  var brightnessSlider = document.getElementById("brightnessSlider");
  var brightnessValue = document.getElementById("brightnessValue");
  var brightnessStatus = document.getElementById("brightnessStatus");
  LinkSuite.getBrightness().then(function (res) {
    if (res.ok) {
      brightnessSlider.value = res.level;
      brightnessValue.textContent = res.level + "%";
    } else {
      brightnessStatus.textContent = res.error || "Brightness isn't controllable on this PC.";
    }
  }).catch(function () { /* not connected yet - leave the slider at its default */ });
  brightnessSlider.addEventListener("input", function () {
    brightnessValue.textContent = brightnessSlider.value + "%";
  });
  brightnessSlider.addEventListener("change", function () {
    var level = parseInt(brightnessSlider.value, 10);
    LinkSuite.setBrightness({ level: level }).then(function (res) {
      brightnessStatus.textContent = res.ok ? "" : (res.error || "Couldn't set brightness.");
    }).catch(function (err) {
      brightnessStatus.textContent = err.message || "Couldn't set brightness.";
    });
  });

  var powerStatus = document.getElementById("powerStatus");
  function sendPower(methodName, confirmMessage, actionLabel) {
    if (confirmMessage && !window.confirm(confirmMessage)) return;
    powerStatus.textContent = "";
    logLine(actionLabel + " the PC...");
    LinkSuite[methodName]().then(function (res) {
      powerStatus.textContent = res.ok ? actionLabel + " command sent." : "PC did not accept the command.";
    }).catch(function (err) {
      powerStatus.textContent = err.message || ("Couldn't " + actionLabel.toLowerCase() + " the PC.");
    });
  }
  document.getElementById("sleepBtn").addEventListener("click", function () {
    sendPower("sleepPc", null, "Sleep");
  });
  document.getElementById("hibernateBtn").addEventListener("click", function () {
    sendPower("hibernatePc", null, "Hibernate");
  });
  document.getElementById("restartBtn").addEventListener("click", function () {
    sendPower("restartPc", "Restart the PC? It will reboot in about 5 seconds.", "Restart");
  });
  document.getElementById("shutdownBtn").addEventListener("click", function () {
    sendPower("shutdownPc", "Shut down the PC? It will power off in about 5 seconds.", "Shut down");
  });
  document.getElementById("cancelShutdownBtn").addEventListener("click", function () {
    sendPower("cancelPcShutdown", null, "Cancel pending restart/shutdown on");
  });

  refreshPairedState();
});
