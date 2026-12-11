using System.Text.Json;

namespace LinkSuite.Service.Core;

public record PeerDevice(string DeviceId, string Name, string CertFingerprint, DateTime PairedAtUtc);

/// <summary>
/// Persists pinned peer devices (trust-on-first-pairing). No Windows
/// credentials are ever stored here — only device identity + cert fingerprint.
/// </summary>
public class PairingStore
{
    private readonly string _path;
    private readonly Dictionary<string, PeerDevice> _peers = new();
    private readonly object _lock = new();

    public PairingStore()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "LinkSuite");
        Directory.CreateDirectory(dir);
        _path = Path.Combine(dir, "peers.json");
        Load();
    }

    private void Load()
    {
        if (!File.Exists(_path)) return;
        var json = File.ReadAllText(_path);
        var list = JsonSerializer.Deserialize<List<PeerDevice>>(json) ?? new();
        lock (_lock)
        {
            foreach (var p in list) _peers[p.DeviceId] = p;
        }
    }

    private void Save()
    {
        lock (_lock)
        {
            var json = JsonSerializer.Serialize(_peers.Values.ToList());
            File.WriteAllText(_path, json);
        }
    }

    public bool IsPaired(string deviceId, string certFingerprint) =>
        _peers.TryGetValue(deviceId, out var p) && p.CertFingerprint == certFingerprint;

    public void AddPeer(PeerDevice device)
    {
        lock (_lock) { _peers[device.DeviceId] = device; }
        Save();
    }

    public void RemovePeer(string deviceId)
    {
        lock (_lock) { _peers.Remove(deviceId); }
        Save();
    }

    public IReadOnlyCollection<PeerDevice> ListPeers() => _peers.Values.ToList();
}
