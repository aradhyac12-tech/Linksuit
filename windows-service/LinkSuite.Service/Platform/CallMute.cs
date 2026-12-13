using LinkSuite.Service.Core;
using NAudio.CoreAudioApi;

namespace LinkSuite.Service.Platform;

/// <summary>Mutes PC audio while the phone is ringing or on a call, then restores the previous state.</summary>
internal sealed class CallMute
{
    private readonly object _gate = new();
    private bool? _previousMute;

    public void OnCallState(string state)
    {
        try
        {
            lock (_gate)
            {
                using var enumerator = new MMDeviceEnumerator();
                using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var volume = device.AudioEndpointVolume;

                if (state is "ringing" or "active")
                {
                    if (_previousMute == null)
                    {
                        _previousMute = volume.Mute;
                        volume.Mute = true;
                    }
                }
                else if (_previousMute != null)
                {
                    volume.Mute = _previousMute.Value;
                    _previousMute = null;
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"Call-aware mute failed: {ex.Message}");
        }
    }

    /// <summary>Called when a phone disconnects so the PC is never left muted.</summary>
    public void Restore() => OnCallState("idle");
}
