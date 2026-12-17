using System.Diagnostics;
using System.Text.Json.Nodes;
using LinkSuite.Service.Core;
using LinkSuite.Service.Platform;

namespace LinkSuite.Service.Handlers;

/// <summary>Dispatches messages from an authenticated phone. Message types match the Companion app.</summary>
internal sealed class CommandRouter
{
    private const long MaxFileBytes = 2L * 1024 * 1024 * 1024;

    public async Task HandleAsync(PeerConnection conn, Envelope env)
    {
        try
        {
            switch (env.Type)
            {
                case "clipboard.push":
                    await OnClipboardPush(env);
                    break;

                case "pcunlock.setup":
                {
                    var publicKey = env.Payload.GetString("publicKey");
                    if (!string.IsNullOrEmpty(publicKey)) Services.Devices.SetUnlockPublicKey(conn.Device.Id, publicKey);
                    break;
                }
                case "pcunlock.response":
                {
                    var requestId = env.Payload.GetString("requestId");
                    var signature = env.Payload.GetString("signature");
                    if (!string.IsNullOrEmpty(requestId) && !string.IsNullOrEmpty(signature))
                        Services.PcUnlock.OnResponse(requestId, signature);
                    break;
                }

                case "file.offer":
                    await OnFileOffer(conn, env);
                    break;
                case "file.chunk":
                    await OnFileChunk(conn, env);
                    break;

                case "stats.request":
                    await conn.TrySendAsync("stats.snapshot", await SystemStats.SnapshotAsync());
                    break;

                case "media.nowplaying.request":
                    await conn.TrySendAsync("media.nowplaying", await MediaSessionInfo.SnapshotAsync(), env.Id);
                    break;

                case "lock.state.request":
                    await conn.TrySendAsync("lock.state", new JsonObject { ["locked"] = LockState.IsLocked });
                    break;

                case "screenshot.request":
                    await OnScreenshot(conn);
                    break;

                case "terminal.exec":
                    await OnTerminal(conn, env);
                    break;

                case "meeting.open":
                    await OnMeetingOpen(conn, env);
                    break;

                case "zoom.schedule":
                    await OnZoomSchedule(conn, env);
                    break;
                case "zoom.cancel":
                {
                    var id = env.Payload.GetString("scheduleId") ?? "";
                    var cancelled = Services.Zoom.Cancel(id);
                    await conn.TrySendAsync("zoom.cancel.result", new JsonObject { ["ok"] = cancelled }, env.Id);
                    break;
                }
                case "zoom.list":
                {
                    var items = new JsonArray();
                    foreach (var s in Services.Zoom.List())
                    {
                        if (s.Status == "cancelled") continue;
                        items.Add(ZoomScheduleToJson(s));
                    }
                    await conn.TrySendAsync("zoom.list.result", new JsonObject { ["ok"] = true, ["schedules"] = items }, env.Id);
                    break;
                }

                case "call.state":
                    Services.CallMute.OnCallState(env.Payload.GetString("state") ?? "idle");
                    break;

                case "power.action":
                    await OnPower(conn, env);
                    break;

                case "display.brightness.get":
                    await conn.TrySendAsync("display.brightness.state", (await Task.Run(BrightnessControl.Get)).ToJson(), env.Id);
                    break;
                case "display.brightness.set":
                {
                    var level = env.Payload.GetInt("level") ?? -1;
                    var result = level < 0
                        ? new BrightnessResult(false, 0, "No brightness level given.")
                        : await Task.Run(() => BrightnessControl.Set(level));
                    await conn.TrySendAsync("display.brightness.state", result.ToJson(), env.Id);
                    break;
                }

                case "webcam.start":
                    await OnWebcamStart(conn, env.Payload["inline"]?.GetValue<bool>() == true);
                    break;
                case "webcam.stop":
                    StopWebcam();
                    break;

                case "audio.mic.start":
                    await OnMicStart(conn, env.Payload["inline"]?.GetValue<bool>() == true);
                    break;
                case "audio.mic.stop":
                    StopMic();
                    break;
                case "audio.mic.diagnose":
                    await OnMicDiagnose(conn, env.Id);
                    break;

                case "pcscreen.start":
                    await OnPcScreenStart(conn, env.Payload["inline"]?.GetValue<bool>() == true);
                    break;
                case "pcscreen.stop":
                    StopPcScreen();
                    break;

                case "input.mouse":
                {
                    var action = env.Payload.GetString("action") ?? "move";
                    var button = env.Payload.GetString("button");
                    var x = env.Payload["x"]?.GetValue<double>();
                    var y = env.Payload["y"]?.GetValue<double>();
                    var dx = env.Payload["dx"]?.GetValue<int>();
                    var dy = env.Payload["dy"]?.GetValue<int>();
                    string? error;
                    if (x != null && y != null)
                    {
                        // Absolute, normalized (0..1) against the PC's primary screen - used for
                        // click-through on the mirrored screen-share image.
                        error = await Task.Run(() => InputInjector.MoveOrClick(x.Value, y.Value, action, button));
                    }
                    else if (dx != null || dy != null)
                    {
                        // Relative (touchpad-style drag) - used for the standalone mouse control,
                        // where the phone has no screen-share view to tap against.
                        var clickAction = action == "move" ? null : action;
                        error = await Task.Run(() => InputInjector.MoveRelativeOrClick(dx ?? 0, dy ?? 0, clickAction, button));
                    }
                    else
                    {
                        error = "Missing coordinates.";
                    }
                    if (error != null) await conn.TrySendAsync("input.error", new JsonObject { ["message"] = error }, env.Id);
                    break;
                }

                case "input.scroll":
                {
                    var delta = env.Payload.GetInt("deltaLines") ?? 0;
                    var error = await Task.Run(() => InputInjector.Scroll(delta));
                    if (error != null) await conn.TrySendAsync("input.error", new JsonObject { ["message"] = error }, env.Id);
                    break;
                }

                case "input.key":
                {
                    var text = env.Payload.GetString("text");
                    var keyName = env.Payload.GetString("key");
                    var action = env.Payload.GetString("action") ?? "tap";
                    var error = !string.IsNullOrEmpty(text)
                        ? await Task.Run(() => InputInjector.TypeText(text))
                        : !string.IsNullOrEmpty(keyName)
                            ? await Task.Run(() => InputInjector.PressKey(keyName, action))
                            : "No text or key given.";
                    if (error != null) await conn.TrySendAsync("input.error", new JsonObject { ["message"] = error }, env.Id);
                    break;
                }

                case "fs.list":
                    await conn.TrySendAsync("fs.list.result", await Task.Run(() => FileBrowser.List(env.Payload.GetString("path"))), env.Id);
                    break;

                case "fs.search":
                    await conn.TrySendAsync("fs.search.result", await Task.Run(() =>
                        FileBrowser.Search(env.Payload.GetString("root"), env.Payload.GetString("query") ?? "")), env.Id);
                    break;

                case "fs.open":
                    await conn.TrySendAsync("fs.open.result", await Task.Run(() => FileBrowser.Open(env.Payload.GetString("path") ?? "")), env.Id);
                    break;

                case "fs.delete":
                    await conn.TrySendAsync("fs.delete.result", await Task.Run(() => FileBrowser.Delete(env.Payload.GetString("path") ?? "")), env.Id);
                    break;

                case "fs.download":
                    await OnFsDownload(conn, env);
                    break;

                case "screenshare.start":
                    Services.Ui.Notify("LinkSuite", $"{conn.Device.Name} is sharing their screen.");
                    break;
                case "screenshare.frame":
                {
                    var data = env.Payload.GetString("data");
                    if (!string.IsNullOrEmpty(data))
                    {
                        try { Services.Ui.ShowScreenShareFrame(conn.Device.Name, Convert.FromBase64String(data)); }
                        catch (Exception ex) { Log.Warn($"Bad screenshare frame from {conn.Device.Name}: {ex.Message}"); }
                    }
                    break;
                }
                case "screenshare.stop":
                    Services.Ui.CloseScreenShare();
                    break;

                case "apps.list":
                    await conn.TrySendAsync("apps.list.result", await Task.Run(AppManager.ListRunningApps), env.Id);
                    break;
                case "apps.installed":
                    await conn.TrySendAsync("apps.installed.result", await Task.Run(AppManager.ListInstalledApps), env.Id);
                    break;
                case "apps.open":
                    await conn.TrySendAsync("apps.open.result", await Task.Run(() => AppManager.OpenApp(env.Payload.GetString("path") ?? "")), env.Id);
                    break;
                case "apps.endTask":
                    await conn.TrySendAsync("apps.endTask.result", await Task.Run(() => AppManager.EndTask(env.Payload.GetInt("pid") ?? -1)), env.Id);
                    break;
                case "apps.restart":
                    await conn.TrySendAsync("apps.restart.result", await Task.Run(() => AppManager.RestartApp(env.Payload.GetInt("pid") ?? -1)), env.Id);
                    break;

                case "services.list":
                    await conn.TrySendAsync("services.list.result", await Task.Run(AppManager.ListServices), env.Id);
                    break;
                case "services.end":
                    await conn.TrySendAsync("services.end.result", await Task.Run(() => AppManager.StopService(env.Payload.GetString("name") ?? "")), env.Id);
                    break;
                case "services.restart":
                    await conn.TrySendAsync("services.restart.result", await Task.Run(() => AppManager.RestartService(env.Payload.GetString("name") ?? "")), env.Id);
                    break;

                case "media.control":
                {
                    var action = env.Payload.GetString("action") ?? "";
                    var error = MediaControl.Validate(action);
                    if (error == null) await Task.Run(() => MediaControl.Execute(action));
                    await conn.TrySendAsync("media.result", new JsonObject
                    {
                        ["ok"] = error == null,
                        ["action"] = action,
                        ["error"] = error
                    }, env.Id);
                    break;
                }

                case "media.volume.get":
                    await conn.TrySendAsync("media.volume", await Task.Run(() => new JsonObject
                    {
                        ["level"] = MediaControl.GetVolumePercent(),
                        ["muted"] = MediaControl.IsMuted()
                    }), env.Id);
                    break;

                case "media.volume.set":
                {
                    var level = env.Payload["level"]?.GetValue<int>() ?? -1;
                    if (level >= 0) await Task.Run(() => MediaControl.SetVolumePercent(level));
                    await conn.TrySendAsync("media.volume", await Task.Run(() => new JsonObject
                    {
                        ["level"] = MediaControl.GetVolumePercent(),
                        ["muted"] = MediaControl.IsMuted()
                    }), env.Id);
                    break;
                }

                default:
                    Log.Info($"Ignoring unknown message type '{env.Type}'");
                    break;
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Handler for '{env.Type}' failed: {ex}");
        }
    }

    public void OnDisconnected(PeerConnection conn)
    {
        StopWebcam(conn);
        StopMic(conn);
        StopPcScreen(conn);
        Services.CallMute.Restore();
        Services.Ui.CloseScreenShare();
    }

    // ---------------------------------------------------------------- webcam

    private readonly object _webcamLock = new();
    private WebcamSession? _webcam;
    private PeerConnection? _webcamOwner;

    private async Task OnWebcamStart(PeerConnection conn, bool inline)
    {
        var streams = Services.Streams;
        if (!inline && (streams == null || !streams.Running))
        {
            await conn.TrySendAsync("webcam.error", new JsonObject { ["message"] = $"The PC's stream port ({StreamServer.Port}) could not be opened, so the webcam can't be streamed." });
            return;
        }

        StopWebcam(); // the camera is exclusive: a new request replaces any running stream
        var (session, error) = await Task.Run(WebcamSession.TryOpen);
        if (session == null)
        {
            await conn.TrySendAsync("webcam.error", new JsonObject { ["message"] = error });
            return;
        }

        lock (_webcamLock)
        {
            _webcam = session;
            _webcamOwner = conn;
        }
        Log.Info($"'{conn.Device.Name}' started the PC webcam");

        if (inline)
        {
            // at most 8 frames a second, so slower links are not flooded
            _ = session.RunAsync(new InlineStream(conn, "webcam.frame", 125, 1), conn.Cts.Token);
            return;
        }

        var token = streams!.CreateOffer(
            (stream, ct) => session.RunAsync(stream, ct),
            () => session.Dispose()); // phone never connected to the stream port
        await conn.TrySendAsync("webcam.stream.info", new JsonObject
        {
            ["port"] = StreamServer.Port,
            ["token"] = token
        });
    }

    private void StopWebcam(PeerConnection? onlyIfOwner = null)
    {
        WebcamSession? session;
        lock (_webcamLock)
        {
            if (onlyIfOwner != null && !ReferenceEquals(_webcamOwner, onlyIfOwner)) return;
            session = _webcam;
            _webcam = null;
            _webcamOwner = null;
        }
        session?.Dispose();
    }

    // ---------------------------------------------------------------- PC screen share (PC -> phone;
    // the reverse of "screenshare.*" above, which is phone -> PC)

    private readonly object _pcScreenLock = new();
    private ScreenShareSession? _pcScreen;
    private PeerConnection? _pcScreenOwner;

    private async Task OnPcScreenStart(PeerConnection conn, bool inline)
    {
        var streams = Services.Streams;
        if (!inline && (streams == null || !streams.Running))
        {
            await conn.TrySendAsync("pcscreen.error", new JsonObject { ["message"] = $"The PC's stream port ({StreamServer.Port}) could not be opened, so the screen can't be shared." });
            return;
        }

        StopPcScreen(); // one capture at a time, same as the webcam
        var (session, error) = await Task.Run(ScreenShareSession.TryOpen);
        if (session == null)
        {
            await conn.TrySendAsync("pcscreen.error", new JsonObject { ["message"] = error });
            return;
        }

        lock (_pcScreenLock)
        {
            _pcScreen = session;
            _pcScreenOwner = conn;
        }
        Log.Info($"'{conn.Device.Name}' started watching the PC's screen");

        if (inline)
        {
            // at most 6 fps inline (base64 over the control channel is heavier than the raw stream
            // port), same reasoning as the webcam's inline path.
            _ = session.RunAsync(new InlineStream(conn, "pcscreen.frame", 166, 1), conn.Cts.Token);
        }
        else
        {
            var token = streams!.CreateOffer(
                (stream, ct) => session.RunAsync(stream, ct),
                () => session.Dispose());
            await conn.TrySendAsync("pcscreen.stream.info", new JsonObject
            {
                ["port"] = StreamServer.Port,
                ["token"] = token
            });
        }

        // Sent either way, right after starting, so the phone can map normalized tap coordinates
        // (0..1) back to real PC screen pixels for click-through / remote mouse control.
        await conn.TrySendAsync("pcscreen.size", new JsonObject { ["width"] = session.Width, ["height"] = session.Height });
    }

    private void StopPcScreen(PeerConnection? onlyIfOwner = null)
    {
        ScreenShareSession? session;
        lock (_pcScreenLock)
        {
            if (onlyIfOwner != null && !ReferenceEquals(_pcScreenOwner, onlyIfOwner)) return;
            session = _pcScreen;
            _pcScreen = null;
            _pcScreenOwner = null;
        }
        session?.Dispose();
    }

    // ---------------------------------------------------------------- microphone

    private readonly object _micLock = new();
    private MicSession? _mic;
    private PeerConnection? _micOwner;

    private async Task OnMicStart(PeerConnection conn, bool inline)
    {
        var streams = Services.Streams;
        if (!inline && (streams == null || !streams.Running))
        {
            await conn.TrySendAsync("audio.mic.error", new JsonObject { ["message"] = $"The PC's stream port ({StreamServer.Port}) could not be opened, so the microphone can't be streamed." });
            return;
        }

        StopMic();
        var (session, error) = await Task.Run(MicSession.TryOpen);
        if (session == null)
        {
            await conn.TrySendAsync("audio.mic.error", new JsonObject { ["message"] = error });
            return;
        }

        lock (_micLock)
        {
            _mic = session;
            _micOwner = conn;
        }
        Log.Info($"'{conn.Device.Name}' started the PC microphone");

        if (inline)
        {
            await conn.TrySendAsync("audio.mic.stream.info", new JsonObject
            {
                ["inline"] = true, ["sampleRate"] = session.SampleRate, ["channels"] = 1, ["codec"] = "pcm16"
            });
            // send about 200 ms of audio per message
            _ = session.RunAsync(new InlineStream(conn, "audio.mic.frame", 0, session.SampleRate * 2 / 5), conn.Cts.Token);
            return;
        }

        var token = streams!.CreateOffer(
            (stream, ct) => session.RunAsync(stream, ct),
            () => session.Dispose());
        await conn.TrySendAsync("audio.mic.stream.info", new JsonObject
        {
            ["port"] = StreamServer.Port,
            ["token"] = token,
            ["sampleRate"] = session.SampleRate,
            ["channels"] = 1,
            ["codec"] = "pcm16"
        });
    }

    // The phone-side "why is there no sound" diagnostic (PcmAudioPlayer.diagnose()) only sees its own
    // playback pipeline - frames arriving, the AudioTrack actually playing, system volume - and that's
    // structurally blind to the PC's half of the problem: a WASAPI capture that's muted, has its input
    // level at 0%, or is listening to a disconnected/wrong device all produce a perfectly healthy
    // stream of silent PCM with no error anywhere. This is the PC-side half of that same diagnostic.
    private async Task OnMicDiagnose(PeerConnection conn, string? id)
    {
        MicSession? session;
        lock (_micLock) { session = _mic; }
        if (session == null)
        {
            await conn.TrySendAsync("audio.mic.diagnose.result", new JsonObject { ["running"] = false }, id);
            return;
        }
        await conn.TrySendAsync("audio.mic.diagnose.result", session.Diagnose(), id);
    }

    private void StopMic(PeerConnection? onlyIfOwner = null)
    {
        MicSession? session;
        lock (_micLock)
        {
            if (onlyIfOwner != null && !ReferenceEquals(_micOwner, onlyIfOwner)) return;
            session = _mic;
            _mic = null;
            _micOwner = null;
        }
        session?.Dispose();
    }

    // ---------------------------------------------------------------- clipboard

    private static async Task OnClipboardPush(Envelope env)
    {
        var text = env.Payload.GetString("text") ?? "";
        if (text.Length == 0 || text.Length > 1_000_000) return;
        await Services.Ui.SetClipboardTextAsync(text);
    }

    // ---------------------------------------------------------------- files (phone -> PC)

    private static async Task OnFileOffer(PeerConnection conn, Envelope env)
    {
        var name = env.Payload.GetString("name") ?? "file";
        var size = env.Payload.GetLong("size") ?? 0;
        if (size < 0 || size > MaxFileBytes)
        {
            await conn.TrySendAsync("file.ack", new JsonObject { ["accepted"] = false, ["forSend"] = true }, env.Id);
            return;
        }

        try
        {
            var transfer = IncomingTransfer.Create(name);
            conn.Transfers[env.Id] = transfer;
            await conn.TrySendAsync("file.ack", new JsonObject { ["accepted"] = true, ["forSend"] = true }, env.Id);
            if (size == 0)
            {
                // Empty file: the phone sends no chunks, so finish it here.
                await transfer.CompleteAsync();
                conn.Transfers.Remove(env.Id);
                Services.Ui.Notify("File received", transfer.Name);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"Could not accept file '{name}': {ex.Message}");
            await conn.TrySendAsync("file.ack", new JsonObject { ["accepted"] = false, ["forSend"] = true }, env.Id);
        }
    }

    private static async Task OnFileChunk(PeerConnection conn, Envelope env)
    {
        var id = env.Payload.GetString("transferId");
        if (id == null) return;
        if (!conn.Transfers.TryGetValue(id, out var transfer))
        {
            // The offer for this id was accepted on a connection object that no longer matches
            // conn.Transfers (most likely: the socket reconnected mid-transfer and the phone kept
            // sending chunks against the old transferId). Previously this just returned silently -
            // every chunk was dropped with no log line and no notification, so a transfer could
            // "complete" on the phone (100% locally) while the PC received nothing at all and gave
            // no sign anything had gone wrong. Make that failure visible instead of silent.
            Log.Error($"File chunk for unknown/expired transfer {id} - dropped (likely a reconnect mid-transfer).");
            Services.Ui.Notify("File transfer failed", "Connection dropped partway through - please resend.");
            return;
        }

        try
        {
            var data = Convert.FromBase64String(env.Payload.GetString("data") ?? "");
            if (transfer.Written + data.Length > MaxFileBytes) throw new IOException("File too large");
            await transfer.WriteAsync(data);

            if (env.Payload.GetBool("final") == true)
            {
                await transfer.CompleteAsync();
                conn.Transfers.Remove(id);
                Log.Info($"Received file '{transfer.Name}' ({transfer.Written} bytes)");
                Services.Ui.Notify("File received", transfer.Name);
            }
        }
        catch (Exception ex)
        {
            Log.Error($"File transfer {id} failed: {ex.Message}");
            transfer.Abort();
            conn.Transfers.Remove(id);
            Services.Ui.Notify("File transfer failed", $"{transfer.Name}: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- files (PC -> phone, browser-initiated)

    // 1 MB: matches the phone's own outbound chunk size (sendFileChunks in LinkSuitePlugin.kt). Raised
    // again from 256 KB for the fastest reasonable setting on the common case (phone+PC on the same LAN,
    // direct TLS socket), where the bottleneck is per-chunk JSON/base64 framing overhead, not raw TCP
    // throughput - 1 MB chunks mean 1/16th as many chunks as the original 64 KB. Still comfortably under
    // the 4 MB line-length cap in PeerServer's envelope loop once base64-encoded (~1.37 MB per chunk).
    private const int DownloadChunkBytes = 1024 * 1024;

    /// <summary>
    /// Phone picked a file in the browser and asked for it. Reuses the same file.offer/file.chunk
    /// wire format the phone's own uploads use - LinkSuitePlugin.handleFileEnvelope already accepts
    /// an unsolicited file.offer from the PC unconditionally, so nothing on the phone side changes.
    /// </summary>
    private static async Task OnFsDownload(PeerConnection conn, Envelope env)
    {
        var path = env.Payload.GetString("path") ?? "";
        var transferId = env.Id;
        try
        {
            if (!File.Exists(path))
            {
                await conn.TrySendAsync("fs.download.result", new JsonObject { ["ok"] = false, ["error"] = "That file no longer exists." }, env.Id);
                return;
            }
            var info = new FileInfo(path);
            if (info.Length > MaxFileBytes)
            {
                await conn.TrySendAsync("fs.download.result", new JsonObject { ["ok"] = false, ["error"] = "File is too large to send." }, env.Id);
                return;
            }

            await conn.TrySendAsync("fs.download.result", new JsonObject { ["ok"] = true, ["name"] = info.Name, ["size"] = info.Length }, env.Id);
            await conn.TrySendAsync("file.offer", new JsonObject { ["name"] = info.Name, ["size"] = info.Length }, transferId);

            await using var stream = File.OpenRead(path);
            var buffer = new byte[DownloadChunkBytes];
            long sent = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer)) > 0)
            {
                sent += read;
                var chunkBytes = read == buffer.Length ? buffer : buffer[..read];
                await conn.TrySendAsync("file.chunk", new JsonObject
                {
                    ["transferId"] = transferId,
                    ["data"] = Convert.ToBase64String(chunkBytes),
                    ["final"] = sent >= info.Length
                });
            }
            if (info.Length == 0)
            {
                // No bytes to read, so the loop above sent no chunks at all - still need one final marker.
                await conn.TrySendAsync("file.chunk", new JsonObject { ["transferId"] = transferId, ["data"] = "", ["final"] = true });
            }
            Log.Info($"Sent '{info.Name}' ({info.Length} bytes) to {conn.Device.Name} via file browser");
        }
        catch (Exception ex)
        {
            Log.Error($"fs.download of '{path}' failed: {ex.Message}");
            await conn.TrySendAsync("fs.download.result", new JsonObject { ["ok"] = false, ["error"] = ex.Message }, env.Id);
        }
    }

    // ---------------------------------------------------------------- screenshot / terminal / meeting

    private static async Task OnScreenshot(PeerConnection conn)
    {
        JsonObject result;
        try
        {
            var (data, w, h) = await Task.Run(ScreenCapture.CapturePrimaryPng);
            result = new JsonObject { ["ok"] = true, ["data"] = data, ["width"] = w, ["height"] = h };
        }
        catch (Exception ex)
        {
            result = new JsonObject { ["ok"] = false, ["error"] = ex.Message };
        }
        await conn.TrySendAsync("screenshot.result", result);
    }

    private static async Task OnTerminal(PeerConnection conn, Envelope env)
    {
        if (!Services.Settings.AllowTerminal)
        {
            await conn.TrySendAsync("terminal.result", new JsonObject
            {
                ["output"] = "The remote terminal is turned off on this PC (LinkSuite tray menu).",
                ["exitCode"] = -1
            });
            return;
        }

        var command = env.Payload.GetString("command") ?? "";
        Log.Warn($"Terminal command from '{conn.Device.Name}': {command}");
        string output;
        int exit;
        try
        {
            (output, exit) = await TerminalRunner.RunAsync(command);
        }
        catch (Exception ex)
        {
            output = "Could not run the command: " + ex.Message;
            exit = -1;
        }
        await conn.TrySendAsync("terminal.result", new JsonObject { ["output"] = output, ["exitCode"] = exit });
    }

    private static async Task OnMeetingOpen(PeerConnection conn, Envelope env)
    {
        var url = (env.Payload.GetString("url") ?? "").Trim();
        JsonObject result;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            result = new JsonObject { ["ok"] = false, ["error"] = "Only http(s) links can be opened." };
        }
        else
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                result = new JsonObject { ["ok"] = true, ["url"] = uri.AbsoluteUri };
            }
            catch (Exception ex)
            {
                result = new JsonObject { ["ok"] = false, ["error"] = ex.Message };
            }
        }
        await conn.TrySendAsync("meeting.open.result", result);
    }

    private static async Task OnZoomSchedule(PeerConnection conn, Envelope env)
    {
        var url = (env.Payload.GetString("url") ?? "").Trim();
        var joinAtIso = env.Payload.GetString("joinAtUtc") ?? "";
        var recurrence = env.Payload.GetString("recurrence") ?? "once";
        var isWeekly = string.Equals(recurrence, "weekly", StringComparison.OrdinalIgnoreCase);
        var weekdays = new List<DayOfWeek>();
        if (env.Payload["weekdays"] is JsonArray weekdaysJson)
        {
            foreach (var n in weekdaysJson)
            {
                if (n is JsonValue v && v.TryGetValue<int>(out var day) && day is >= 0 and <= 6)
                {
                    weekdays.Add((DayOfWeek)day);
                }
            }
        }
        JsonObject result;

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            result = new JsonObject { ["ok"] = false, ["error"] = "Only http(s) meeting links are supported." };
        }
        else if (!DateTimeOffset.TryParse(joinAtIso, null,
                     System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal,
                     out var joinAt))
        {
            result = new JsonObject { ["ok"] = false, ["error"] = "Invalid date/time." };
        }
        else if (isWeekly && weekdays.Count == 0)
        {
            result = new JsonObject { ["ok"] = false, ["error"] = "Pick at least one weekday for a weekly meeting." };
        }
        else if (!isWeekly && joinAt <= DateTimeOffset.UtcNow)
        {
            result = new JsonObject { ["ok"] = false, ["error"] = "That time has already passed." };
        }
        else
        {
            var schedule = Services.Zoom.Add(joinAt, uri.AbsoluteUri, recurrence, weekdays);
            result = new JsonObject { ["ok"] = true, ["scheduleId"] = schedule.Id, ["joinAtUtc"] = schedule.JoinAtUtc.ToString("o") };
        }

        await conn.TrySendAsync("zoom.schedule.result", result, env.Id);
    }

    private static JsonObject ZoomScheduleToJson(ZoomSchedule s) => new()
    {
        ["id"] = s.Id,
        ["joinAtUtc"] = s.JoinAtUtc.ToString("o"),
        ["meetingUrl"] = s.MeetingUrl,
        ["status"] = s.Status,
        ["recurrence"] = s.Recurrence,
        ["weekdays"] = new JsonArray(s.Weekdays.Select(d => (JsonNode)JsonValue.Create((int)d)).ToArray())
    };

    // ---------------------------------------------------------------- power

    private static async Task OnPower(PeerConnection conn, Envelope env)
    {
        var action = (env.Payload.GetString("action") ?? "").ToLowerInvariant();
        var error = PowerControl.Validate(action);
        if (error != null)
        {
            await conn.TrySendAsync("power.result", new JsonObject { ["ok"] = false, ["action"] = action, ["error"] = error }, env.Id);
            return;
        }

        Log.Warn($"Power action '{action}' requested by '{conn.Device.Name}'");
        // Acknowledge first: after sleep / hibernate / restart / shutdown this connection is gone.
        await conn.TrySendAsync("power.result", new JsonObject { ["ok"] = true, ["action"] = action }, env.Id);
        await Task.Delay(1500);
        await PowerControl.ExecuteAsync(action);
    }
}
