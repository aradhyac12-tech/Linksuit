using System.Text.Json.Nodes;
using Windows.Media.Control;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Platform;

/// <summary>
/// "What's playing on the PC" - title/artist/app and play state, via the same WinRT API Windows'
/// own media flyout and lock-screen controls use (GlobalSystemMediaTransportControlsSessionManager).
/// This is read-only info; MediaControl.cs still does the actual play/pause/next/previous/volume
/// control via synthesized key presses and the endpoint volume API, separately.
/// </summary>
public static class MediaSessionInfo
{
    private static GlobalSystemMediaTransportControlsSessionManager? _manager;
    private static GlobalSystemMediaTransportControlsSession? _trackedSession;
    public static event Action? Changed;

    /// <summary>Wires up change notifications so callers can push updates instead of only polling.</summary>
    public static async Task StartAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => { RebindSession(); Changed?.Invoke(); };
            RebindSession();
        }
        catch (Exception ex)
        {
            // Not fatal: Snapshot() below degrades to "unavailable" if _manager stays null. Some
            // minimal/server Windows editions don't ship this API at all.
            Log.Info($"MediaSessionInfo: system media session manager unavailable ({ex.Message})");
        }
    }

    private static void RebindSession()
    {
        try
        {
            if (_trackedSession != null) _trackedSession.MediaPropertiesChanged -= OnSessionPropertiesChanged;
            _trackedSession = _manager?.GetCurrentSession();
            if (_trackedSession != null) _trackedSession.MediaPropertiesChanged += OnSessionPropertiesChanged;
        }
        catch (Exception ex)
        {
            Log.Info($"MediaSessionInfo: could not rebind to the current session ({ex.Message})");
        }
    }

    private static void OnSessionPropertiesChanged(GlobalSystemMediaTransportControlsSession _, MediaPropertiesChangedEventArgs __)
        => Changed?.Invoke();

    /// <summary>Current title/artist/app/playing snapshot. Never throws; degrades to available:false.</summary>
    public static async Task<JsonObject> SnapshotAsync()
    {
        try
        {
            var session = _manager?.GetCurrentSession();
            if (session == null) return new JsonObject { ["available"] = false };

            var props = await session.TryGetMediaPropertiesAsync();
            var playback = session.GetPlaybackInfo();
            return new JsonObject
            {
                ["available"] = true,
                ["title"] = props?.Title ?? "",
                ["artist"] = props?.Artist ?? "",
                ["appName"] = session.SourceAppUserModelId ?? "",
                ["playing"] = playback?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
            };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["available"] = false, ["note"] = ex.Message };
        }
    }
}
