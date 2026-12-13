using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace LinkSuite.Service.Signaling;

/// <summary>
/// Both sides derive everything from the shared pairing secret: the phone holds the auth token, the PC
/// holds its SHA-256 (uppercase hex) which is the "signing key" here, and the phone computes the same
/// hash locally. The room name and every message MAC come from that key, so nobody who merely knows the
/// Supabase project can find the room or forge an offer.
/// </summary>
internal static class SignalCrypto
{
    public static string RoomFor(string signingKey)
    {
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), Encoding.UTF8.GetBytes("linksuite-room-v1"));
        return "lnk-" + B64Url(mac)[..22];
    }

    public static string Mac(string signingKey, string from, string kind, string sid, long seq, long ts, string data)
    {
        var text = $"v1|{from}|{kind}|{sid}|{seq}|{ts}|{data}";
        return B64Url(HMACSHA256.HashData(Encoding.UTF8.GetBytes(signingKey), Encoding.UTF8.GetBytes(text)));
    }

    // ---- end-to-end encryption for the Supabase relay (Supabase only ever sees ciphertext) ----
    // Per-session key = HKDF-SHA256(signingKey, info "linksuite-relay-v1|rid"); AES-256-GCM; nonce = direction byte
    // (1 phone->PC, 2 PC->phone) + 8-byte counter; the rid is authenticated as AAD. Counters must arrive in order.
    public static byte[] RelayKey(string signingKey, string rid) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(signingKey), 32, null,
            Encoding.UTF8.GetBytes("linksuite-relay-v1|" + rid));

    private static byte[] Nonce(byte dir, long n)
    {
        var b = new byte[12];
        b[0] = dir;
        BinaryPrimitives.WriteInt64BigEndian(b.AsSpan(1), n);
        return b;
    }

    public static string RelayEncrypt(byte[] key, string rid, byte dir, long n, byte[] plain)
    {
        var ct = new byte[plain.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(Nonce(dir, n), plain, ct, tag, Encoding.UTF8.GetBytes(rid));
        var all = new byte[ct.Length + 16];
        Buffer.BlockCopy(ct, 0, all, 0, ct.Length);
        Buffer.BlockCopy(tag, 0, all, ct.Length, 16);
        return Convert.ToBase64String(all);
    }

    public static byte[]? RelayDecrypt(byte[] key, string rid, byte dir, long n, string b64)
    {
        try
        {
            var all = Convert.FromBase64String(b64);
            if (all.Length < 16) return null;
            var ct = all.AsSpan(0, all.Length - 16).ToArray();
            var tag = all.AsSpan(all.Length - 16).ToArray();
            var plain = new byte[ct.Length];
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(Nonce(dir, n), ct, tag, plain, Encoding.UTF8.GetBytes(rid));
            return plain;
        }
        catch { return null; }
    }

    public static bool MacEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(a), Encoding.ASCII.GetBytes(b));

    public static string B64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).Replace('+', '-').Replace('/', '_').TrimEnd('=');
}
