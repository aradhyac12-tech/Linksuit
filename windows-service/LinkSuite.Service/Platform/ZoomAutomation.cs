using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Platform;

/// <summary>
/// Schedule a Zoom meeting link to be opened automatically at a given time, with camera and mic
/// turned off, followed by a screenshot pushed to every paired phone (saved into its Downloads, the
/// same place the manual "PC screenshot" feature already saves to).
///
/// What this does NOT do, and why: it does not use any private Zoom API or SDK - Zoom doesn't expose
/// one for "join and mute" to an ordinary desktop client. Instead it (1) opens the meeting link the
/// same way the existing "Open meeting on PC" feature already does (Process.Start on an http(s) URL,
/// which hands off to the installed Zoom client the same way clicking the link in an email would),
/// then (2) sends Zoom's own documented keyboard shortcuts - Alt+V (start/stop video) and Alt+A
/// (mute/unmute audio) - to the Zoom meeting window once it has focus. These are Zoom's real default
/// shortcuts (confirmed against Zoom's own support documentation, not guessed), and Zoom's own docs
/// note they require the Zoom window to have focus unless the user has separately turned on "global"
/// shortcuts in Zoom's settings - this always gives the window focus first via SetForegroundWindow,
/// so it does not depend on that optional setting.
/// </summary>
internal sealed class ZoomAutomationService
{
    private static readonly string SchedulesFile = Path.Combine(AppPaths.DataDir, "zoom-schedules.json");
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    // A join fired more than this long after it was due almost certainly means the PC was asleep or
    // the service wasn't running at the scheduled time - better to tell the phone it was missed than
    // to silently join a meeting minutes or hours late with no one expecting it.
    private static readonly TimeSpan MissedGrace = TimeSpan.FromMinutes(10);
    // How long to keep looking for the Zoom meeting window before giving up. Checked repeatedly
    // rather than one fixed sleep, specifically so this adapts to a slow machine: a fast PC finds the
    // window within a second or two and proceeds immediately, while a slow/old/laggy one (the
    // scenario this was explicitly asked to handle) gets up to this much patience instead of the
    // automation firing the mute keystrokes too early, before the meeting window even exists, and
    // silently muting nothing.
    private static readonly TimeSpan WindowWaitTimeout = TimeSpan.FromSeconds(45);

    private readonly object _gate = new();
    private List<ZoomSchedule> _schedules = new();
    private System.Threading.Timer? _timer;

    public void Start()
    {
        _schedules = Load();
        _timer = new System.Threading.Timer(_ => PollOnce(), null, PollInterval, PollInterval);
    }

    public ZoomSchedule Add(DateTimeOffset joinAtUtc, string meetingUrl)
    {
        var schedule = new ZoomSchedule
        {
            Id = Guid.NewGuid().ToString("N"),
            JoinAtUtc = joinAtUtc.ToUniversalTime(),
            MeetingUrl = meetingUrl,
            Status = "pending",
            CreatedUtc = DateTimeOffset.UtcNow
        };
        lock (_gate)
        {
            _schedules.Add(schedule);
            SaveLocked();
        }
        Log.Info($"Zoom auto-join scheduled for {schedule.JoinAtUtc:u}: {meetingUrl}");
        return schedule;
    }

    public bool Cancel(string id)
    {
        lock (_gate)
        {
            var schedule = _schedules.FirstOrDefault(s => s.Id == id && s.Status == "pending");
            if (schedule == null) return false;
            schedule.Status = "cancelled";
            SaveLocked();
            return true;
        }
    }

    public List<ZoomSchedule> List()
    {
        lock (_gate) return _schedules.Select(Clone).ToList();
    }

    private void PollOnce()
    {
        List<ZoomSchedule> due;
        var now = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            due = _schedules.Where(s => s.Status == "pending" && s.JoinAtUtc <= now).ToList();
        }

        foreach (var schedule in due)
        {
            if (now - schedule.JoinAtUtc > MissedGrace)
            {
                MarkStatus(schedule.Id, "missed");
                BroadcastResult(schedule.Id, ok: false, error: "Missed - the PC wasn't on/connected at the scheduled time.");
                continue;
            }

            // Fire-and-forget on a background thread: PollOnce runs on the Timer's own thread pool
            // thread already, but the join sequence below deliberately blocks for tens of seconds
            // (waiting for the Zoom window, then for the screenshot), and a System.Threading.Timer
            // callback must return promptly or it can suppress/overlap the next tick.
            var captured = schedule;
            Task.Run(() => RunJoin(captured));
        }
    }

    private void RunJoin(ZoomSchedule schedule)
    {
        MarkStatus(schedule.Id, "joining");
        try
        {
            if (!Uri.TryCreate(schedule.MeetingUrl, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            {
                throw new InvalidOperationException("Only http(s) meeting links are supported (same restriction as 'Open meeting on PC').");
            }

            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            Log.Info($"Zoom auto-join: launched {uri.AbsoluteUri}");

            var found = WaitForZoomMeetingWindow(WindowWaitTimeout);
            if (found)
            {
                // Give the meeting UI itself a moment to finish rendering after the window appears -
                // the window can exist slightly before Zoom's own audio/video toolbar is interactive.
                Thread.Sleep(2000);
                SendMuteShortcuts();
            }
            else
            {
                Log.Warn("Zoom auto-join: meeting window not found within the timeout - camera/mic were not muted automatically. The meeting link was still opened.");
            }

            // Screenshot either way - even if muting didn't happen, the phone should see what's on
            // screen (e.g. Zoom asking for a passcode, or a permission dialog) rather than nothing.
            Thread.Sleep(1500);
            var (base64Png, width, height) = ScreenCapture.CapturePrimaryPng();

            MarkStatus(schedule.Id, "joined");
            BroadcastResult(schedule.Id, ok: true, screenshotBase64: base64Png, width: width, height: height,
                note: found ? null : "Camera/mic may not have been muted - the Zoom window wasn't found in time.");
        }
        catch (Exception ex)
        {
            Log.Error($"Zoom auto-join failed: {ex.Message}");
            MarkStatus(schedule.Id, "failed");
            BroadcastResult(schedule.Id, ok: false, error: ex.Message);
        }
    }

    private static bool WaitForZoomMeetingWindow(TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            var handle = FindZoomMeetingWindow();
            if (handle != IntPtr.Zero)
            {
                SetForegroundWindow(handle);
                return true;
            }
            Thread.Sleep(1000);
        }
        return false;
    }

    // Zoom's in-meeting window is titled "Zoom Meeting" (the main video/toolbar window) across current
    // Zoom desktop client versions - this looks for any top-level window whose title contains that,
    // rather than matching the whole title exactly, since Zoom appends the meeting topic in some
    // versions/layouts.
    private static IntPtr FindZoomMeetingWindow()
    {
        var found = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            var length = GetWindowTextLength(hWnd);
            if (length == 0) return true;
            var buffer = new System.Text.StringBuilder(length + 1);
            GetWindowText(hWnd, buffer, buffer.Capacity);
            var title = buffer.ToString();
            if (title.Contains("Zoom Meeting", StringComparison.OrdinalIgnoreCase))
            {
                found = hWnd;
                return false; // stop enumerating
            }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    private static void SendMuteShortcuts()
    {
        // SendKeys targets whatever window currently has focus - WaitForZoomMeetingWindow already
        // called SetForegroundWindow on the Zoom meeting window immediately before this, satisfying
        // the "must have focus" requirement Zoom's own documentation states for these shortcuts.
        // "%a" / "%v" is SendKeys' notation for Alt+A / Alt+V.
        try
        {
            SendKeys.SendWait("%a");
            Thread.Sleep(300);
            SendKeys.SendWait("%v");
            Log.Info("Zoom auto-join: sent mute-audio (Alt+A) and stop-video (Alt+V) shortcuts.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Zoom auto-join: sending mute shortcuts failed ({ex.Message}).");
        }
    }

    private static void BroadcastResult(string scheduleId, bool ok, string? error = null,
        string? screenshotBase64 = null, int? width = null, int? height = null, string? note = null)
    {
        var payload = new JsonObject
        {
            ["scheduleId"] = scheduleId,
            ["ok"] = ok
        };
        if (error != null) payload["error"] = error;
        if (note != null) payload["note"] = note;
        if (screenshotBase64 != null)
        {
            payload["screenshot"] = screenshotBase64;
            payload["width"] = width;
            payload["height"] = height;
        }

        foreach (var conn in Services.Server.ActiveConnections)
        {
            _ = conn.TrySendAsync("zoom.join.result", payload);
        }
    }

    private void MarkStatus(string id, string status)
    {
        lock (_gate)
        {
            var schedule = _schedules.FirstOrDefault(s => s.Id == id);
            if (schedule == null) return;
            schedule.Status = status;
            SaveLocked();
        }
    }

    private static ZoomSchedule Clone(ZoomSchedule s) => new()
    {
        Id = s.Id, JoinAtUtc = s.JoinAtUtc, MeetingUrl = s.MeetingUrl, Status = s.Status, CreatedUtc = s.CreatedUtc
    };

    private void SaveLocked()
    {
        try
        {
            File.WriteAllText(SchedulesFile, JsonSerializer.Serialize(_schedules));
        }
        catch (Exception ex) { Log.Warn($"Zoom: failed to save schedules ({ex.Message})"); }
    }

    private static List<ZoomSchedule> Load()
    {
        try
        {
            if (!File.Exists(SchedulesFile)) return new List<ZoomSchedule>();
            var json = File.ReadAllText(SchedulesFile);
            return JsonSerializer.Deserialize<List<ZoomSchedule>>(json) ?? new List<ZoomSchedule>();
        }
        catch (Exception ex)
        {
            Log.Warn($"Zoom: failed to load schedules ({ex.Message})");
            return new List<ZoomSchedule>();
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder lpString, int nMaxCount);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc enumProc, IntPtr lParam);
}

internal sealed class ZoomSchedule
{
    public string Id { get; set; } = "";
    public DateTimeOffset JoinAtUtc { get; set; }
    public string MeetingUrl { get; set; } = "";
    public string Status { get; set; } = "pending"; // pending | joining | joined | failed | missed | cancelled
    public DateTimeOffset CreatedUtc { get; set; }
}
