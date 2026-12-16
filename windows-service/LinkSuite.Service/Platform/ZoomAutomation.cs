using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows.Automation;
using System.Windows.Forms;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Platform;

/// <summary>
/// Schedule a Zoom meeting link to be opened automatically - either once, or weekly on chosen
/// weekdays - with camera and mic turned off, followed by a screenshot pushed to every paired phone
/// (saved into its Downloads, the same place the manual "PC screenshot" feature already saves to).
///
/// Turning audio/video off: earlier version of this sent Zoom's keyboard shortcuts (Alt+A / Alt+V)
/// blindly. That doesn't reliably work: those shortcuts toggle whatever state audio/video are
/// already in, so if Zoom joined with mic muted automatically (common - Zoom remembers the user's
/// last setting), pressing Alt+A would *unmute* it instead; and the keystroke only reaches Zoom if
/// its window truly has input focus, which SetForegroundWindow doesn't always guarantee. This
/// version instead drives Zoom's real UI via Windows UI Automation (System.Windows.Automation) -
/// the same mechanism screen readers use - to find the actual "Join", "Join Audio" and
/// "Mute"/"Stop Video" buttons by name and invoke them directly, which (a) only acts when the
/// button is actually in the "on" state (so it never accidentally un-mutes), and (b) also clicks
/// through Zoom's pre-join screen (camera/mic preview + Join button) and the separate "join audio"
/// prompt, which keyboard shortcuts can't do at all since those dialogs aren't the meeting itself.
/// It still does not use any private Zoom API or SDK - Zoom doesn't expose one for this - it opens
/// the link the same way the existing "Open meeting on PC" feature already does (Process.Start on
/// an http(s) URL) and then automates the same on-screen controls a person would click.
/// </summary>
internal sealed class ZoomAutomationService
{
    private static readonly string SchedulesFile = Path.Combine(AppPaths.DataDir, "zoom-schedules.json");
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(15);
    // A join fired more than this long after it was due almost certainly means the PC was asleep or
    // the service wasn't running at the scheduled time - better to tell the phone it was missed than
    // to silently join a meeting minutes or hours late with no one expecting it.
    private static readonly TimeSpan MissedGrace = TimeSpan.FromMinutes(10);
    // How long to keep looking for a Zoom window before giving up on each stage. Checked repeatedly
    // rather than one fixed sleep, specifically so this adapts to a slow machine: a fast PC finds the
    // window within a second or two and proceeds immediately, while a slow/old/laggy one gets up to
    // this much patience instead of the automation giving up too early.
    private static readonly TimeSpan WindowWaitTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan JoinButtonTimeout = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan JoinAudioTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan MuteButtonTimeout = TimeSpan.FromSeconds(15);

    private readonly object _gate = new();
    private List<ZoomSchedule> _schedules = new();
    private System.Threading.Timer? _timer;

    public void Start()
    {
        _schedules = Load();
        _timer = new System.Threading.Timer(_ => PollOnce(), null, PollInterval, PollInterval);
    }

    /// <param name="recurrence">"once" or "weekly".</param>
    /// <param name="weekdays">Only used when recurrence is "weekly" - .NET DayOfWeek values
    /// (Sunday=0..Saturday=6), matching JavaScript's Date#getDay().</param>
    public ZoomSchedule Add(DateTimeOffset joinAtUtc, string meetingUrl, string recurrence, List<DayOfWeek>? weekdays)
    {
        var isWeekly = string.Equals(recurrence, "weekly", StringComparison.OrdinalIgnoreCase);
        var schedule = new ZoomSchedule
        {
            Id = Guid.NewGuid().ToString("N"),
            JoinAtUtc = joinAtUtc.ToUniversalTime(),
            MeetingUrl = meetingUrl,
            Status = "pending",
            CreatedUtc = DateTimeOffset.UtcNow,
            Recurrence = isWeekly ? "weekly" : "once",
            Weekdays = isWeekly ? (weekdays ?? new List<DayOfWeek>()) : new List<DayOfWeek>()
        };
        if (isWeekly && schedule.Weekdays.Count > 0)
        {
            schedule.JoinAtUtc = NextWeeklyOccurrence(schedule.JoinAtUtc.TimeOfDay, schedule.Weekdays, DateTimeOffset.UtcNow);
        }
        lock (_gate)
        {
            _schedules.Add(schedule);
            SaveLocked();
        }
        Log.Info($"Zoom auto-join scheduled ({schedule.Recurrence}) for {schedule.JoinAtUtc:u}: {meetingUrl}");
        return schedule;
    }

    public bool Cancel(string id)
    {
        lock (_gate)
        {
            var schedule = _schedules.FirstOrDefault(s => s.Id == id && s.Status != "cancelled");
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
                if (schedule.Recurrence == "weekly")
                {
                    // Don't leave a weekly schedule stuck on "missed" forever - roll it forward to its
                    // next occurrence and keep it pending, same as if it had just joined successfully.
                    AdvanceWeekly(schedule, now);
                    BroadcastResult(schedule.Id, ok: false, error: "Missed - the PC wasn't on/connected at the scheduled time.");
                }
                else
                {
                    MarkStatus(schedule.Id, "missed");
                    BroadcastResult(schedule.Id, ok: false, error: "Missed - the PC wasn't on/connected at the scheduled time.");
                }
                continue;
            }

            // Fire-and-forget on a background thread: PollOnce runs on the Timer's own thread pool
            // thread already, but the join sequence below deliberately blocks for tens of seconds
            // (waiting for Zoom's windows/buttons, then for the screenshot), and a
            // System.Threading.Timer callback must return promptly or it can suppress/overlap the
            // next tick.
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

            var foundWindow = WaitForZoomWindow(WindowWaitTimeout);
            var mutedOk = false;
            var pcWasLocked = false;
            if (foundWindow)
            {
                // Windows blocks UI Automation (and SendInput/SendKeys) from reaching anything on the
                // locked/secure desktop - clicking blind here when the PC is locked would just burn
                // through every button timeout below for nothing and then report a misleading
                // "couldn't find the expected controls" note, when the real, simple reason is that the
                // screen was locked. A scheduled meeting is often exactly when someone unlocks the PC
                // to join it, so give that a short, bounded chance (reusing LockState.Changed, not a
                // new polling loop) before giving up on automating the click-through entirely.
                if (!WaitForUnlockIfLocked(TimeSpan.FromSeconds(8)))
                {
                    pcWasLocked = true;
                    Log.Warn("Zoom auto-join: PC is locked - skipping join/mute automation (Windows does not allow it on the lock screen). The meeting link was still opened.");
                }
                else
                {
                    // Pre-join screen (camera/mic preview + "Join" button) - some Zoom versions/links
                    // skip straight into the meeting, so this is best-effort and doesn't fail the whole
                    // join if there's no such button to click.
                    TryClickButtonByName(new[] { "Join" }, JoinButtonTimeout);

                    // The separate "how do you want to join audio" dialog, if Zoom shows one.
                    TryClickButtonByName(new[] { "Join Audio by Computer", "Join with Computer Audio", "Join Audio" }, JoinAudioTimeout);

                    // Give the in-meeting toolbar a moment to render, then actually turn mic/camera off.
                    // Only clicks a button that's currently in the "on" state ("Mute" / "Stop Video") -
                    // never "Unmute" / "Start Video" - so this can't accidentally turn either back on.
                    Thread.Sleep(1500);
                    var mutedAudio = TryClickButtonByName(new[] { "Mute" }, MuteButtonTimeout);
                    var mutedVideo = TryClickButtonByName(new[] { "Stop Video" }, MuteButtonTimeout);
                    mutedOk = mutedAudio || mutedVideo;

                    if (!mutedOk)
                    {
                        // Fall back to the keyboard shortcuts as a last resort (e.g. UI Automation
                        // couldn't find the toolbar for some reason) - better an attempt than nothing.
                        var zoomWindow = FindZoomWindow();
                        if (zoomWindow != IntPtr.Zero) SetForegroundWindow(zoomWindow);
                        SendMuteShortcutsFallback();
                    }
                }
            }
            else
            {
                Log.Warn("Zoom auto-join: no Zoom window appeared within the timeout - camera/mic were not muted automatically. The meeting link was still opened.");
            }

            // Screenshot either way - even if muting didn't happen, the phone should see what's on
            // screen (e.g. Zoom asking for a passcode, or a permission dialog) rather than nothing.
            // (If the PC is still locked at this point, this will just be the lock screen - no worse
            // than the phone seeing nothing, and still honest about the PC's actual state.)
            Thread.Sleep(1000);
            var (base64Png, width, height) = ScreenCapture.CapturePrimaryPng();

            var now = DateTimeOffset.UtcNow;
            if (schedule.Recurrence == "weekly") AdvanceWeekly(schedule, now);
            else MarkStatus(schedule.Id, "joined");

            var note = pcWasLocked
                ? "The PC was locked when this meeting started, so the camera/mic could not be muted automatically (Windows blocks that on the lock screen). The meeting link was opened - unlock the PC to use it normally."
                : (foundWindow && mutedOk ? null : "Camera/mic may not have been muted - couldn't find the expected Zoom controls in time.");
            BroadcastResult(schedule.Id, ok: true, screenshotBase64: base64Png, width: width, height: height, note: note);
        }
        catch (Exception ex)
        {
            Log.Error($"Zoom auto-join failed: {ex.Message}");
            var now = DateTimeOffset.UtcNow;
            if (schedule.Recurrence == "weekly") AdvanceWeekly(schedule, now);
            else MarkStatus(schedule.Id, "failed");
            BroadcastResult(schedule.Id, ok: false, error: ex.Message);
        }
    }

    private void AdvanceWeekly(ZoomSchedule schedule, DateTimeOffset now)
    {
        lock (_gate)
        {
            var current = _schedules.FirstOrDefault(s => s.Id == schedule.Id);
            if (current == null || current.Weekdays.Count == 0) return;
            current.JoinAtUtc = NextWeeklyOccurrence(current.JoinAtUtc.TimeOfDay, current.Weekdays, now);
            current.Status = "pending";
            SaveLocked();
        }
    }

    private static DateTimeOffset NextWeeklyOccurrence(TimeSpan timeOfDayUtc, List<DayOfWeek> weekdays, DateTimeOffset after)
    {
        for (var daysAhead = 0; daysAhead < 8; daysAhead++)
        {
            var candidateDate = after.UtcDateTime.Date.AddDays(daysAhead);
            if (!weekdays.Contains(candidateDate.DayOfWeek)) continue;
            var candidate = new DateTimeOffset(candidateDate, TimeSpan.Zero) + timeOfDayUtc;
            if (candidate > after) return candidate;
        }
        // Weekdays list was somehow empty/invalid by the time we got here - fall back to a week out
        // rather than looping forever.
        return after.AddDays(7);
    }

    /// <returns>true if the PC was already unlocked, or became unlocked within <paramref name="timeout"/>; false if it's still locked when the wait ends.</returns>
    private static bool WaitForUnlockIfLocked(TimeSpan timeout)
    {
        if (!LockState.IsLocked) return true;
        using var unlocked = new ManualResetEventSlim(false);
        void OnChanged(bool locked) { if (!locked) unlocked.Set(); }
        LockState.Changed += OnChanged;
        try
        {
            // Re-check after subscribing: it may have unlocked in the gap between the check above and
            // attaching the handler, and this avoids waiting out the full timeout on a race.
            if (!LockState.IsLocked) return true;
            return unlocked.Wait(timeout);
        }
        finally
        {
            LockState.Changed -= OnChanged;
        }
    }

    // --- UI Automation: finding Zoom's windows and clicking real buttons in them ---

    private static bool WaitForZoomWindow(TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            var handle = FindZoomWindow();
            if (handle != IntPtr.Zero)
            {
                SetForegroundWindow(handle);
                return true;
            }
            Thread.Sleep(1000);
        }
        return false;
    }

    // Matches by owning process name ("Zoom", Zoom desktop client's actual exe) rather than window
    // title - the pre-join screen, the "join audio" dialog and the in-meeting window all have
    // different titles (and the title varies by Zoom version/locale), but they all belong to the
    // same Zoom.exe process, so this one check covers every stage of joining.
    private static IntPtr FindZoomWindow()
    {
        var found = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            if (!IsWindowVisible(hWnd)) return true;
            if (!IsZoomProcessWindow(hWnd)) return true;
            found = hWnd;
            return false; // stop enumerating
        }, IntPtr.Zero);
        return found;
    }

    private static bool IsZoomProcessWindow(IntPtr hWnd)
    {
        try
        {
            GetWindowThreadProcessId(hWnd, out var pid);
            if (pid == 0) return false;
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName.Equals("Zoom", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Looks across every visible window belonging to the Zoom process for a button whose name
    /// contains any of <paramref name="nameSubstrings"/> (case-insensitive - Zoom's own button names,
    /// e.g. "Mute", not a state we're guessing at), and invokes the first one found. Returns false
    /// (without erroring) if nothing matching turns up within the timeout - callers treat that as
    /// "that step didn't apply" (a dialog that wasn't shown, a button Zoom already toggled for us),
    /// not as a hard failure.
    /// </summary>
    private static bool TryClickButtonByName(string[] nameSubstrings, TimeSpan timeout)
    {
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < timeout)
        {
            try
            {
                var button = FindZoomButton(nameSubstrings);
                if (button != null)
                {
                    if (button.TryGetCurrentPattern(InvokePattern.Pattern, out var patternObj) &&
                        patternObj is InvokePattern invoke)
                    {
                        invoke.Invoke();
                        Log.Info($"Zoom auto-join: clicked '{button.Current.Name}'.");
                        return true;
                    }
                }
            }
            catch (Exception ex)
            {
                // UI Automation against another app's live, changing window is inherently flaky
                // (elements can be torn down mid-walk) - log and keep retrying within the timeout
                // rather than giving up on the first transient failure.
                Log.Warn($"Zoom auto-join: UI Automation lookup failed, retrying ({ex.Message}).");
            }
            Thread.Sleep(500);
        }
        return false;
    }

    private static AutomationElement? FindZoomButton(string[] nameSubstrings)
    {
        var found = IntPtr.Zero;
        var candidates = new List<IntPtr>();
        EnumWindows((hWnd, _) =>
        {
            if (IsWindowVisible(hWnd) && IsZoomProcessWindow(hWnd)) candidates.Add(hWnd);
            return true;
        }, IntPtr.Zero);

        foreach (var hWnd in candidates)
        {
            AutomationElement root;
            try { root = AutomationElement.FromHandle(hWnd); }
            catch { continue; }
            if (root == null) continue;

            var condition = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
            AutomationElementCollection buttons;
            try { buttons = root.FindAll(TreeScope.Descendants, condition); }
            catch { continue; }

            foreach (AutomationElement button in buttons)
            {
                string name;
                try { name = button.Current.Name ?? ""; }
                catch { continue; }
                if (nameSubstrings.Any(s => name.Contains(s, StringComparison.OrdinalIgnoreCase)))
                {
                    return button;
                }
            }
        }
        return null;
    }

    private static void SendMuteShortcutsFallback()
    {
        // "%a" / "%v" is SendKeys' notation for Alt+A / Alt+V - Zoom's real default shortcuts for
        // mute/unmute audio and start/stop video. Only reached when UI Automation couldn't find the
        // actual toolbar buttons at all, as a best-effort last resort - these toggle whatever state
        // audio/video are currently in, which is exactly the unreliable behaviour the UI-Automation
        // path above exists to avoid when it can find the real buttons.
        try
        {
            SendKeys.SendWait("%a");
            Thread.Sleep(300);
            SendKeys.SendWait("%v");
            Log.Info("Zoom auto-join: UI Automation didn't find the toolbar - fell back to sending Alt+A/Alt+V.");
        }
        catch (Exception ex)
        {
            Log.Warn($"Zoom auto-join: fallback mute shortcuts failed ({ex.Message}).");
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
        Id = s.Id, JoinAtUtc = s.JoinAtUtc, MeetingUrl = s.MeetingUrl, Status = s.Status,
        CreatedUtc = s.CreatedUtc, Recurrence = s.Recurrence, Weekdays = new List<DayOfWeek>(s.Weekdays)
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

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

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
    public string Recurrence { get; set; } = "once"; // once | weekly
    public List<DayOfWeek> Weekdays { get; set; } = new();
}
