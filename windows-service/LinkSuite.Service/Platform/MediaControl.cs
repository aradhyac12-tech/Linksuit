using System.Runtime.InteropServices;
using LinkSuite.Service.Core;
using NAudio.CoreAudioApi;

namespace LinkSuite.Service.Platform;

/// <summary>
/// System-wide media control (volume, play/pause, next/previous track) via synthesized virtual-key
/// presses - the same mechanism a physical keyboard's media keys use. This works against whatever
/// app currently owns the system media session (Spotify, YouTube in a browser, VLC, etc.) without
/// needing to know which app that is, unlike COM session-manager APIs that target one app by name.
/// </summary>
internal static class MediaControl
{
    public static readonly string[] Actions =
    {
        "volumeUp", "volumeDown", "mute", "playPause", "next", "previous"
    };

    // Virtual-key codes for the standard multimedia keyboard keys (winuser.h).
    private const byte VK_VOLUME_MUTE = 0xAD;
    private const byte VK_VOLUME_DOWN = 0xAE;
    private const byte VK_VOLUME_UP = 0xAF;
    private const byte VK_MEDIA_NEXT_TRACK = 0xB0;
    private const byte VK_MEDIA_PREV_TRACK = 0xB1;
    private const byte VK_MEDIA_PLAY_PAUSE = 0xB3;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

    public static string? Validate(string action) =>
        Actions.Contains(action) ? null : $"Unknown media action '{action}'.";

    public static void Execute(string action)
    {
        var vk = action switch
        {
            "volumeUp" => VK_VOLUME_UP,
            "volumeDown" => VK_VOLUME_DOWN,
            "mute" => VK_VOLUME_MUTE,
            "playPause" => VK_MEDIA_PLAY_PAUSE,
            "next" => VK_MEDIA_NEXT_TRACK,
            "previous" => VK_MEDIA_PREV_TRACK,
            _ => (byte?)null
        };
        if (vk is not byte key)
        {
            Log.Warn($"MediaControl: unknown action '{action}'");
            return;
        }
        try
        {
            keybd_event(key, 0, KEYEVENTF_EXTENDEDKEY, 0);
            keybd_event(key, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, 0);
        }
        catch (Exception ex)
        {
            Log.Error($"MediaControl action '{action}' failed: {ex.Message}");
        }
    }

    // ---------------------------------------------------------------- absolute volume (for the slider)
    //
    // volumeUp/volumeDown above move the OS volume by whatever step Windows uses for a media key press
    // (often 2%), which is fine for a +/- button but can't back a slider that needs to show and set an
    // exact position. This uses the master endpoint volume directly instead of synthesizing key presses.

    public static int GetVolumePercent()
    {
        using var device = DefaultRenderDevice();
        if (device == null) return 0;
        return (int)Math.Round(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100);
    }

    public static bool IsMuted()
    {
        using var device = DefaultRenderDevice();
        return device?.AudioEndpointVolume.Mute ?? false;
    }

    public static void SetVolumePercent(int percent)
    {
        using var device = DefaultRenderDevice();
        if (device == null) return;
        var scalar = Math.Clamp(percent, 0, 100) / 100f;
        device.AudioEndpointVolume.MasterVolumeLevelScalar = scalar;
        if (scalar > 0 && device.AudioEndpointVolume.Mute) device.AudioEndpointVolume.Mute = false;
    }

    private static MMDevice? DefaultRenderDevice()
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : null;
        }
        catch (Exception ex)
        {
            Log.Info($"MediaControl: could not open the default playback device ({ex.Message})");
            return null;
        }
    }
}
