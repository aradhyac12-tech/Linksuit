using Microsoft.Win32;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Platform;

/// <summary>
/// Tracks whether the PC's session is currently locked, purely for display on the phone (so the "Lock"
/// button can show the PC's actual state, or grey itself out while already locked). This reports status
/// only - it has no "unlock" counterpart and never will: see the comment on <see cref="PowerControl"/> for
/// why simulating input into the Windows lock screen from an ordinary app isn't something this project
/// implements.
/// </summary>
internal static class LockState
{
    /// <summary>Raised on the UI thread whenever the lock state changes.</summary>
    public static event Action<bool>? Changed;

    public static bool IsLocked { get; private set; }

    public static void Start()
    {
        SystemEvents.SessionSwitch += (_, e) =>
        {
            switch (e.Reason)
            {
                case SessionSwitchReason.SessionLock:
                    IsLocked = true;
                    Changed?.Invoke(true);
                    break;
                case SessionSwitchReason.SessionUnlock:
                    IsLocked = false;
                    Changed?.Invoke(false);
                    break;
            }
        };
    }
}
