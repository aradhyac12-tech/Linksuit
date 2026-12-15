using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace LinkSuite.Service.Core;

internal sealed class PairedDevice
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string TokenHash { get; set; } = "";
    public DateTimeOffset PairedAt { get; set; }
    public DateTimeOffset? LastSeen { get; set; }

    /// <summary>Base64 DER (X.509 SubjectPublicKeyInfo) of this phone's PC-unlock EC public key,
    /// set once via "pcunlock.setup". Null until the phone has run its "Set up phone unlock" step.
    /// The matching private key never leaves the phone's Android Keystore and is gated behind that
    /// phone's own biometric prompt - the PC only ever sees signatures, never the key itself.</summary>
    public string? UnlockPublicKeyDer { get; set; }
}

/// <summary>
/// Paired phones. A pairing never expires: it lasts until the user removes it from the tray menu.
/// Only a SHA-256 hash of each phone's auth token is stored on the PC.
/// </summary>
internal sealed class DeviceStore
{
    private readonly object _gate = new();
    private readonly List<PairedDevice> _devices;
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public event Action<PairedDevice>? DeviceAdded;
    public event Action? DevicesChanged;

    public DeviceStore()
    {
        _devices = new List<PairedDevice>();
        try
        {
            if (File.Exists(AppPaths.DevicesFile))
                _devices = JsonSerializer.Deserialize<List<PairedDevice>>(File.ReadAllText(AppPaths.DevicesFile)) ?? new();
        }
        catch (Exception ex)
        {
            Log.Error($"paired-devices.json unreadable: {ex.Message}");
        }
    }

    public IReadOnlyList<PairedDevice> List()
    {
        lock (_gate) return _devices.Select(d => new PairedDevice
        {
            Id = d.Id, Name = d.Name, TokenHash = d.TokenHash, PairedAt = d.PairedAt, LastSeen = d.LastSeen,
            UnlockPublicKeyDer = d.UnlockPublicKeyDer
        }).ToList();
    }

    public int Count { get { lock (_gate) return _devices.Count; } }

    public (PairedDevice Device, string Token) AddDevice(string name)
    {
        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        var device = new PairedDevice
        {
            Id = Guid.NewGuid().ToString("N"),
            Name = name,
            TokenHash = Hash(token),
            PairedAt = DateTimeOffset.UtcNow,
            LastSeen = null
        };
        lock (_gate)
        {
            _devices.Add(device);
            SaveLocked();
        }
        DeviceAdded?.Invoke(device);
        DevicesChanged?.Invoke();
        return (device, token);
    }

    public PairedDevice? FindByToken(string token)
    {
        var supplied = Encoding.ASCII.GetBytes(Hash(token));
        lock (_gate)
        {
            PairedDevice? match = null;
            foreach (var d in _devices)
            {
                // Compare every entry in constant time; don't stop at the first hit.
                if (CryptographicOperations.FixedTimeEquals(supplied, Encoding.ASCII.GetBytes(d.TokenHash)))
                    match = d;
            }
            return match;
        }
    }

    /// <summary>Records the EC public key a phone generated for PC unlock. Overwrites any previous
    /// key for that device (e.g. if the phone's keystore key was invalidated by a biometric change
    /// and it re-ran setup) - there is deliberately only ever one current key per device.</summary>
    public void SetUnlockPublicKey(string id, string publicKeyDer)
    {
        lock (_gate)
        {
            var d = _devices.FirstOrDefault(x => x.Id == id);
            if (d == null) return;
            d.UnlockPublicKeyDer = publicKeyDer;
            SaveLocked();
        }
    }

    public void Touch(string id)
    {
        lock (_gate)
        {
            var d = _devices.FirstOrDefault(x => x.Id == id);
            if (d == null) return;
            d.LastSeen = DateTimeOffset.UtcNow;
            SaveLocked();
        }
    }

    public bool Remove(string id)
    {
        bool removed;
        lock (_gate)
        {
            removed = _devices.RemoveAll(d => d.Id == id) > 0;
            if (removed) SaveLocked();
        }
        if (removed) DevicesChanged?.Invoke();
        return removed;
    }

    public void RemoveAll()
    {
        lock (_gate)
        {
            _devices.Clear();
            SaveLocked();
        }
        DevicesChanged?.Invoke();
    }

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private void SaveLocked()
    {
        try
        {
            var tmp = AppPaths.DevicesFile + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_devices, Options));
            File.Move(tmp, AppPaths.DevicesFile, overwrite: true);
        }
        catch (Exception ex)
        {
            Log.Error($"Could not save paired devices: {ex.Message}");
        }
    }
}
