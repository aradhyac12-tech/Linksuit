using System.Diagnostics;
using System.Text.Json;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Plugins;

/// <summary>
/// Runs a command on this PC on behalf of the paired phone and returns its
/// output. Unlike AppLaunchPlugin (which restricts phone-triggered actions
/// to an explicit allow-list of application paths), this intentionally runs
/// whatever command string the phone sends: a remote terminal is only
/// useful if it can run arbitrary commands, the same way SSH or RDP would.
/// The safety boundary here is the pairing handshake itself (TLS +
/// certificate pinning + a one-time code the user approves on this PC) —
/// once a device is paired, it is trusted the way any other paired
/// LinkSuite feature already trusts it. Treat the paired-devices list the
/// same way you'd treat a list of machines with your SSH key.
/// </summary>
public class TerminalPlugin : IPlugin
{
    public string Type => "terminal";

    // Generous but bounded, so a hung command (e.g. one that waits on
    // stdin) can't block this connection's message loop forever.
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    public async Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        if (envelope.Type != "terminal.exec") return;
        var command = ((JsonElement)envelope.Payload!).GetProperty("command").GetString() ?? "";

        var (output, exitCode, timedOut) = await RunAsync(command, ct);
        await connection.SendAsync(new Envelope("terminal.result", envelope.Id,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            new { output = timedOut ? output + "\n[timed out after 30s]" : output, exitCode }), ct);
    }

    private static async Task<(string output, int exitCode, bool timedOut)> RunAsync(string command, CancellationToken ct)
    {
        var psi = new ProcessStartInfo("cmd.exe", $"/c {command}")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };

        using var process = new Process { StartInfo = psi };
        var stdout = new System.Text.StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data != null) stdout.AppendLine(e.Data); };

        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(CommandTimeout);
        try
        {
            await process.WaitForExitAsync(cts.Token);
            return (stdout.ToString().TrimEnd('\n'), process.ExitCode, false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch { /* best effort */ }
            return (stdout.ToString().TrimEnd('\n'), -1, true);
        }
    }
}
