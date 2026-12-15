using LinkSuite.Service.Handlers;
using LinkSuite.Service.Platform;
using LinkSuite.Service.Ui;

namespace LinkSuite.Service.Core;

/// <summary>Tiny service locator; everything is created once in Program.Main.</summary>
internal static class Services
{
    public static AppSettings Settings = null!;
    public static DeviceStore Devices = null!;
    public static PairingCoordinator Pairing = null!;
    public static PeerServer Server = null!;
    public static StreamServer? Streams;
    public static LinkSuite.Service.Signaling.SignalingHub? Signaling;
    public static LinkSuite.Service.Signaling.PairingRelay? PairingRelay;
    /// <summary>SHA-256 of the control server's certificate (uppercase hex), as the phone pins it.</summary>
    public static string CertFingerprint = "";
    public static CommandRouter Router = null!;
    public static UiHost Ui = null!;
    public static TrayHost Tray = null!;
    public static PcUnlockService PcUnlock = null!;
    public static ZoomAutomationService Zoom = null!;
    public static readonly CallMute CallMute = new();
}
