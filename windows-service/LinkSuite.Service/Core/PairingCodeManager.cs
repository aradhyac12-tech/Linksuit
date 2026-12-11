using System.Collections.Concurrent;

namespace LinkSuite.Service.Core;

/// <summary>
/// Shared between the tray icon (which generates a code when the user clicks
/// "Pair new device") and the TLS server (which validates it). Single-use,
/// 2-minute expiry, and the actual pairing still requires the user to click
/// "Approve" on the tray balloon — the code alone isn't enough.
/// </summary>
public class PairingCodeManager
{
    private record PendingCode(string Code, DateTime Expires);
    private PendingCode? _current;
    private readonly object _lock = new();

    public event Action<string /*deviceName*/, Action /*approve*/, Action /*deny*/>? ApprovalRequested;

    public string GenerateCode()
    {
        var code = Random.Shared.Next(100000, 999999).ToString();
        lock (_lock) { _current = new PendingCode(code, DateTime.UtcNow.AddMinutes(2)); }
        return code;
    }

    public bool TryBeginVerification(string suppliedCode, string deviceName, out TaskCompletionSource<bool> approvalTcs)
    {
        approvalTcs = new TaskCompletionSource<bool>();
        lock (_lock)
        {
            if (_current is null || _current.Code != suppliedCode || DateTime.UtcNow > _current.Expires)
                return false;

            _current = null; // single-use: burn the code as soon as it matches
        }

        var tcs = approvalTcs; // capture for closures below
        ApprovalRequested?.Invoke(deviceName,
            () => tcs.TrySetResult(true),  // approve
            () => tcs.TrySetResult(false)); // deny
        return true;
    }
}
