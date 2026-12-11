using System.Text.Json;
using LinkSuite.Service.Core;
using NAudio.CoreAudioApi;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Volume/output-device control via NAudio's CoreAudioApi, and call-aware
/// ducking: when the phone reports an incoming/active call, PC media
/// volume drops (and restores when the call ends).
/// </summary>
public class MediaPlugin(ILogger<MediaPlugin> logger) : IPlugin, IDisposable
{
    public string Type => "media";
    private readonly MMDeviceEnumerator _enumerator = new();
    private float? _volumeBeforeDuck;

    public async Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        switch (envelope.Type)
        {
            case "media.volume.set":
                SetSystemVolume(GetInt(envelope, "level"));
                break;

            case "media.volume.get":
                await connection.SendAsync(new Envelope("media.volume.result", envelope.Id,
                    Now(), new { level = GetCurrentVolumePercent() }), ct);
                break;

            case "media.device.list":
                await connection.SendAsync(new Envelope("media.device.list.result", envelope.Id,
                    Now(), new { devices = ListOutputDevices() }), ct);
                break;

            case "media.device.select":
                var ok = SelectOutputDevice(GetString(envelope, "deviceId"));
                await connection.SendAsync(new Envelope("media.device.select.result", envelope.Id,
                    Now(), new { ok }), ct);
                break;

            case "call.state":
                HandleCallState(GetString(envelope, "state"));
                break;
        }
    }

    private void HandleCallState(string state)
    {
        using var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        if (state is "ringing" or "active")
        {
            _volumeBeforeDuck ??= device.AudioEndpointVolume.MasterVolumeLevelScalar;
            device.AudioEndpointVolume.MasterVolumeLevelScalar = 0f; // mute; use e.g. 0.15f to duck instead
        }
        else if (state == "idle" && _volumeBeforeDuck is { } restore)
        {
            device.AudioEndpointVolume.MasterVolumeLevelScalar = restore;
            _volumeBeforeDuck = null;
        }
    }

    private int GetCurrentVolumePercent()
    {
        using var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return (int)Math.Round(device.AudioEndpointVolume.MasterVolumeLevelScalar * 100);
    }

    private void SetSystemVolume(int percent)
    {
        using var device = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(percent, 0, 100) / 100f;
    }

    private List<object> ListOutputDevices()
    {
        var defaultDevice = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        return _enumerator
            .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .Select(d => (object)new
            {
                id = d.ID,
                name = d.FriendlyName,
                isDefault = d.ID == defaultDevice.ID
            })
            .ToList();
    }

    private bool SelectOutputDevice(string deviceId) =>
        DefaultAudioEndpointSwitcher.TrySetDefault(deviceId, logger);

    public void Dispose() => _enumerator.Dispose();

    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    private static int GetInt(Envelope e, string prop) =>
        ((JsonElement)e.Payload!).GetProperty(prop).GetInt32();
    private static string GetString(Envelope e, string prop) =>
        ((JsonElement)e.Payload!).GetProperty(prop).GetString() ?? "";
}
