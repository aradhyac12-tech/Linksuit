using System.Net;
using System.Net.Sockets;

namespace LinkSuite.Service.Core;

/// <summary>
/// Starts a TcpListener with a clear, actionable error on failure instead of
/// a bare SocketException. "Only one usage of each socket address..." gives
/// no indication of which port or what to do about it - someone seeing it
/// has to go digging through a stack trace just to learn that another copy
/// of this same app, still running from an earlier attempt, is the likely
/// cause (exactly what happened here: the single-file build's silent exit
/// left old instances running, and the next launch collided with them).
/// </summary>
public static class PortBinder
{
    private static TcpListener TryBind(int port)
    {
        var listener = new TcpListener(IPAddress.Any, port);
        // A socket from a previous run that was killed (Task Manager "End
        // Task", a crash, etc.) rather than shut down gracefully can sit in
        // TIME_WAIT for a couple of minutes, during which a fresh bind to
        // the same port fails even though no process owns it anymore -
        // exactly the "port already in use, but nothing in Task Manager"
        // case reported while testing this repeatedly. ReuseAddress lets a
        // new bind proceed past a lingering TIME_WAIT socket.
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        return listener;
    }

    /// <summary>
    /// Binds to the preferred port when possible. If that fails with
    /// AddressAlreadyInUse (something really is listening there) or
    /// AccessDenied (WSAEACCES - this is what Windows returns, with no
    /// owning process visible anywhere, when the port falls inside a
    /// Hyper-V/WSL dynamic port exclusion range; `netsh interface ipv4
    /// show excludedportrange protocol=tcp` shows these), falls back to
    /// port 0 so the OS picks a free ephemeral port outside any such
    /// range. Callers that need the actual bound port (to put in the QR
    /// code or a discovery broadcast) read it back from the returned
    /// listener's LocalEndpoint rather than assuming the preferred one.
    /// </summary>
    public static TcpListener StartTcp(int preferredPort, string label)
    {
        try
        {
            return TryBind(preferredPort);
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
        {
            try
            {
                var fallback = TryBind(0);
                var actualPort = ((IPEndPoint)fallback.LocalEndpoint).Port;
                System.Diagnostics.Debug.WriteLine(
                    $"{label}: preferred port {preferredPort} unavailable ({ex.SocketErrorCode}), using {actualPort} instead.");
                return fallback;
            }
            catch (SocketException fallbackEx)
            {
                throw new InvalidOperationException(
                    $"Can't start the {label} - port {preferredPort} is unavailable " +
                    $"({ex.SocketErrorCode}), and even letting Windows pick a free port failed " +
                    $"({fallbackEx.SocketErrorCode}).\n\n" +
                    "If the first error was \"address already in use\", another copy of LinkSuite " +
                    "Companion Service may already be running - check Task Manager for " +
                    "LinkSuite.Service.exe and the system tray for an existing icon.\n\n" +
                    "If nothing else is running, this may be a firewall or antivirus blocking the " +
                    "app from opening any network port at all.", fallbackEx);
            }
        }
    }
}
