using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace LinkSuite.Service.Handlers;

internal static class TerminalRunner
{
    private const int TimeoutMs = 30_000;
    private const int MaxChars = 60_000;

    [DllImport("kernel32.dll")]
    private static extern uint GetOEMCP();

    public static async Task<(string Output, int ExitCode)> RunAsync(string command)
    {
        Encoding enc;
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            enc = Encoding.GetEncoding((int)GetOEMCP());
        }
        catch
        {
            enc = Encoding.UTF8;
        }

        var psi = new ProcessStartInfo("cmd.exe", "/d /c " + command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = enc,
            StandardErrorEncoding = enc,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
        };

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Could not start cmd.exe");
        p.StandardInput.Close(); // commands that wait for input get end-of-input instead of hanging

        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();

        var timedOut = false;
        using (var cts = new CancellationTokenSource(TimeoutMs))
        {
            try { await p.WaitForExitAsync(cts.Token); }
            catch (OperationCanceledException)
            {
                timedOut = true;
                try { p.Kill(entireProcessTree: true); } catch { }
            }
        }

        // Pipes close once the process tree is gone; don't wait forever if a grandchild kept them open.
        await Task.WhenAny(Task.WhenAll(stdout, stderr), Task.Delay(2000));

        var sb = new StringBuilder();
        if (stdout.IsCompletedSuccessfully) sb.Append(stdout.Result);
        if (stderr.IsCompletedSuccessfully) sb.Append(stderr.Result);
        if (timedOut) sb.AppendLine().Append($"[stopped after {TimeoutMs / 1000}s]");

        var text = sb.ToString();
        if (text.Length > MaxChars) text = text[..MaxChars] + "\n[output truncated]";
        return (text, timedOut ? -1 : p.ExitCode);
    }
}
