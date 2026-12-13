using System.Security.Cryptography;
using System.Text;

namespace LinkSuite.Service.Core;

internal enum PairCheck { Ok, NotOpen, Expired, Wrong, Busy }

/// <summary>
/// The short-lived one-time code shown in the "Pair new device" window. The code (not the pairing
/// itself) expires: it is single-use, closes after 5 wrong guesses, and lapses after
/// <see cref="CodeLifetime"/>. The pairing window rotates it automatically (and on demand) so the
/// QR code on screen is always a live one.
/// </summary>
internal sealed class PairingCoordinator
{
    /// <summary>How long one code / QR stays valid before the window must show a fresh one.</summary>
    public static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(2);

    private readonly object _gate = new();
    private string? _relayKey;

    /// <summary>Raised (outside the lock) with a fresh random relay secret whenever a code is opened/rotated.</summary>
    public event Action<string>? Opened;
    /// <summary>Raised when pairing closes (window closed or a phone was paired).</summary>
    public event Action? Closed;
    private string? _code;
    private DateTime _expiresUtc;
    private int _failures;
    private bool _busy;

    /// <summary>Opens pairing (or rotates the code) and returns a fresh code.</summary>
    public string Open()
    {
        string code, rk;
        lock (_gate)
        {
            _code = code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
            _relayKey = rk = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).Replace('+', '-').Replace('/', '_').TrimEnd('=');
            _expiresUtc = DateTime.UtcNow.Add(CodeLifetime);
            _failures = 0;
        }
        try { Opened?.Invoke(rk); } catch { /* the relay is optional */ }
        return code;
    }

    /// <summary>Random secret for the current code; goes into the QR so the phone can pair through the relay.</summary>
    public string RelayKey
    {
        get { lock (_gate) return _relayKey ?? ""; }
    }

    public void Close()
    {
        lock (_gate) _code = null;
        try { Closed?.Invoke(); } catch { }
    }

    /// <summary>When the current code lapses (UTC). Meaningless if <see cref="IsLive"/> is false.</summary>
    public DateTime ExpiresUtc
    {
        get { lock (_gate) return _expiresUtc; }
    }

    /// <summary>True while a phone's request is waiting for the user to click Allow/Deny on the PC.</summary>
    public bool IsBusy
    {
        get { lock (_gate) return _busy; }
    }

    /// <summary>True if the current code can still be used (set, not expired, not locked out).</summary>
    public bool IsLive
    {
        get { lock (_gate) return _code != null && DateTime.UtcNow <= _expiresUtc; }
    }

    /// <summary>On <see cref="PairCheck.Ok"/> the caller must call <see cref="EndApproval"/> when done.</summary>
    public PairCheck Check(string supplied)
    {
        lock (_gate)
        {
            if (_code == null) return PairCheck.NotOpen;
            if (DateTime.UtcNow > _expiresUtc) return PairCheck.Expired;
            if (_busy) return PairCheck.Busy;

            if (!CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(supplied), Encoding.UTF8.GetBytes(_code)))
            {
                if (++_failures >= 5) _code = null;
                return PairCheck.Wrong;
            }

            _busy = true;
            return PairCheck.Ok;
        }
    }

    public void EndApproval()
    {
        lock (_gate) _busy = false;
    }
}
