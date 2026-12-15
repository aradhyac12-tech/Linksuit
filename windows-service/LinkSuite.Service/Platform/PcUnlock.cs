using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Platform;

/// <summary>
/// The Windows half of "unlock the PC with the phone's biometrics" (task #27/#40 - the design this
/// implements is written up in docs/PC_UNLOCK_RESEARCH.md). Two pieces live here:
///
///   PcUnlockStore    - holds the one Windows logon credential (DPAPI-encrypted at rest) that gets
///                      handed to Winlogon once the phone has proved itself.
///   PcUnlockService  - a named-pipe server that LinkSuite.CredentialProvider (running inside
///                      LogonUI.exe on the lock screen, as SYSTEM) talks to. It challenges a
///                      connected, unlock-enabled phone over the *existing* paired/pinned-TLS
///                      connection, waits for a signed response, verifies it against that phone's
///                      registered public key, and only then releases the stored credential.
///
/// IMPORTANT SCOPE NOTE: LinkSuite.Service today runs as a normal per-user tray app (started via the
/// "Start with Windows" autostart Run-key, not as a SCM-managed Windows Service in Session 0). That
/// means it is only alive once the user has logged in at least once and the screen is merely
/// *locked* - which is the case this unlocks. It is NOT running yet at a fresh boot before any
/// login, so "unlock after restarting" (before first login) needs a further change - converting this
/// into an actual LocalSystem Windows Service that starts at boot - which is not done here. Trying to
/// use this before that change would just mean the Credential Provider's pipe connection fails (no
/// server listening), which it already reports as a clear "LinkSuite isn't running" error rather than
/// hanging, so it fails safely rather than silently.
///
/// NEVER TESTED END TO END: there is no real Windows lock screen, LogonUI, or code-signing
/// certificate available in this project's sandbox/CI, so unlike everything else in this codebase,
/// none of this has been run against an actual lock screen. Build and hand-test on a disposable VM
/// (snapshot you can roll back) before ever relying on it on a primary machine, and keep a normal
/// password/PIN login available as a fallback the whole time.
/// </summary>
internal static class PcUnlockStore
{
    private static string CredentialFile => Path.Combine(AppPaths.DataDir, "unlock-credential.bin");

    private sealed class StoredCredential
    {
        public string Domain { get; set; } = "";
        public string Username { get; set; } = "";
        public string Password { get; set; } = "";
    }

    public static bool HasCredential => File.Exists(CredentialFile);

    /// <summary>
    /// Encrypts with DPAPI at LocalMachine scope (not CurrentUser): the Credential Provider that
    /// later needs to read this runs as SYSTEM inside LogonUI.exe, a completely different user
    /// context than whoever is saving the credential here, so CurrentUser-scoped DPAPI (tied to the
    /// saving user's profile) would not be decryptable from there. LocalMachine scope means any
    /// process on this machine with sufficient privilege can decrypt it - the real protection here is
    /// that the file is only readable by admins/SYSTEM (NTFS ACLs on %LOCALAPPDATA% are per-user by
    /// default, which is weaker than ideal for a LocalMachine-scoped secret; a follow-up should move
    /// this file to a SYSTEM-only-readable location such as %ProgramData%\LinkSuite once the service
    /// itself runs as a real Windows Service, rather than loosen DPAPI scope further).
    /// </summary>
    public static void SaveCredential(string domain, string username, string password)
    {
        var json = JsonSerializer.Serialize(new StoredCredential { Domain = domain, Username = username, Password = password });
        var plain = Encoding.UTF8.GetBytes(json);
        var protectedBytes = ProtectedData.Protect(plain, null, DataProtectionScope.LocalMachine);
        File.WriteAllBytes(CredentialFile, protectedBytes);
    }

    public static bool TryLoadCredential(out string domain, out string username, out string password)
    {
        domain = ""; username = ""; password = "";
        if (!File.Exists(CredentialFile)) return false;
        try
        {
            var protectedBytes = File.ReadAllBytes(CredentialFile);
            var plain = ProtectedData.Unprotect(protectedBytes, null, DataProtectionScope.LocalMachine);
            var cred = JsonSerializer.Deserialize<StoredCredential>(Encoding.UTF8.GetString(plain));
            if (cred == null) return false;
            domain = cred.Domain; username = cred.Username; password = cred.Password;
            return true;
        }
        catch (Exception ex)
        {
            Log.Error($"Could not read the saved unlock credential: {ex.Message}");
            return false;
        }
    }

    public static void Clear()
    {
        try { if (File.Exists(CredentialFile)) File.Delete(CredentialFile); } catch { }
    }
}

internal sealed class PcUnlockService
{
    private const string PipeName = "LinkSuitePcUnlock";
    private static readonly TimeSpan ChallengeTimeout = TimeSpan.FromSeconds(25);

    // requestId -> the pending phone challenge waiting on a signature.
    private readonly Dictionary<string, TaskCompletionSource<string>> _pending = new();
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cts = new();

    public void Start()
    {
        _ = Task.Run(ServerLoopAsync);
    }

    public void Stop() => _cts.Cancel();

    /// <summary>Called by CommandRouter when a "pcunlock.response" envelope arrives from a phone.</summary>
    public void OnResponse(string requestId, string signatureBase64)
    {
        TaskCompletionSource<string>? tcs;
        lock (_gate) _pending.Remove(requestId, out tcs);
        tcs?.TrySetResult(signatureBase64);
    }

    private async Task ServerLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            try
            {
                using var pipe = CreateServerStream();
                await pipe.WaitForConnectionAsync(_cts.Token);
                await HandleClientAsync(pipe);
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                Log.Error($"PC-unlock pipe server error: {ex.Message}");
                await Task.Delay(1000);
            }
        }
    }

    /// <summary>
    /// The Credential Provider runs inside LogonUI.exe as SYSTEM, in a different session than this
    /// per-user tray app - named pipes are a single machine-wide namespace (not session-isolated like
    /// window stations are), but the default ACL only allows the creating user, so SYSTEM and
    /// Administrators are granted access explicitly here or the Credential Provider's connection
    /// would be denied before it ever reaches application logic.
    /// </summary>
    private static NamedPipeServerStream CreateServerStream()
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!,
            PipeAccessRights.FullControl, AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            PipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
            inBufferSize: 0, outBufferSize: 0, pipeSecurity: security);
    }

    private async Task HandleClientAsync(NamedPipeServerStream pipe)
    {
        using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
        using var writer = new StreamWriter(pipe, Encoding.UTF8, leaveOpen: true) { AutoFlush = true };

        var line = await reader.ReadLineAsync();
        if (line == null) return;

        JsonObject request;
        try { request = JsonNode.Parse(line) as JsonObject ?? new(); }
        catch { await writer.WriteLineAsync(Reply(false, "Bad request").ToJsonString()); return; }

        if (request.GetString("cmd") != "unlock")
        {
            await writer.WriteLineAsync(Reply(false, "Unknown command").ToJsonString());
            return;
        }

        var result = await TryUnlockAsync();
        await writer.WriteLineAsync(result.ToJsonString());
    }

    private async Task<JsonObject> TryUnlockAsync()
    {
        if (!PcUnlockStore.HasCredential)
            return Reply(false, "Phone unlock hasn't been set up on this PC yet (tray menu > Set up phone unlock).");

        // Challenge every currently-connected phone that has registered an unlock key, and accept
        // whichever one answers first with a valid signature. In the common case there's exactly one.
        var candidates = Services.Server.ActiveConnections.Where(c => c.Device.UnlockPublicKeyDer != null).ToList();
        if (candidates.Count == 0)
            return Reply(false, "No paired phone with unlock set up is currently reachable.");

        var requestId = Guid.NewGuid().ToString("N");
        var challengeBytes = RandomNumberGenerator.GetBytes(32);
        var challengeB64 = Convert.ToBase64String(challengeBytes);

        var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate) _pending[requestId] = tcs;

        foreach (var conn in candidates)
            await conn.TrySendAsync("pcunlock.challenge", new JsonObject { ["requestId"] = requestId, ["challenge"] = challengeB64 });

        using var timeoutCts = new CancellationTokenSource(ChallengeTimeout);
        string signatureB64;
        try
        {
            await using (timeoutCts.Token.Register(() => tcs.TrySetCanceled()))
                signatureB64 = await tcs.Task;
        }
        catch (TaskCanceledException)
        {
            lock (_gate) _pending.Remove(requestId);
            return Reply(false, "No response from the phone in time - check it's unlocked and the LinkSuite app is reachable.");
        }

        // We don't actually know *which* phone answered (any candidate's response completes the same
        // pending entry) - verify against every candidate's key and accept if any one of them matches.
        // In the near-universal single-phone case this is exactly one check.
        var signature = Convert.FromBase64String(signatureB64);
        var verified = candidates.Any(c => VerifySignature(c.Device.UnlockPublicKeyDer!, challengeBytes, signature));
        if (!verified)
            return Reply(false, "The phone's response didn't verify - unlock refused.");

        if (!PcUnlockStore.TryLoadCredential(out var domain, out var username, out var password))
            return Reply(false, "Could not read the saved credential.");

        return new JsonObject { ["ok"] = true, ["domain"] = domain, ["username"] = username, ["password"] = password };
    }

    private static bool VerifySignature(string publicKeyDerBase64, byte[] data, byte[] signature)
    {
        try
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyDerBase64), out _);
            // Must match the phone's Signature.getInstance("SHA256withECDSA") output exactly: Android's
            // ECDSA signer produces DER/ASN.1-encoded (r,s), which is .NET's default signature format
            // for ECDsa.VerifyData (DSASignatureFormat.IeeeP1363 would be the other common choice and
            // would NOT match here - this must stay DER on both ends).
            return ecdsa.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (Exception ex)
        {
            Log.Error($"PC-unlock signature verification failed: {ex.Message}");
            return false;
        }
    }

    private static JsonObject Reply(bool ok, string? error = null)
    {
        var o = new JsonObject { ["ok"] = ok };
        if (error != null) o["error"] = error;
        return o;
    }
}
