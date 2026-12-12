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
    public static TcpListener StartTcp(int port, string label)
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
        try
        {
            listener.Start();
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
        {
            throw new InvalidOperationException(
                $"Can't start the {label} (TCP port {port}) - that port is already in use.\n\n" +
                "This almost always means another copy of LinkSuite Companion Service is " +
                "already running. Check Task Manager for LinkSuite.Service.exe, end any " +
                "existing copies (or check the system tray for an existing icon), then try " +
                "again.", ex);
        }
        return listener;
    }
}
