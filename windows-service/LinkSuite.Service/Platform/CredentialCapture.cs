using System.Runtime.InteropServices;
using System.Text;

namespace LinkSuite.Service.Platform;

/// <summary>
/// One-time setup step for PC unlock (see PcUnlock.cs): shows the real Windows "enter your
/// credentials" dialog (the same CredUI dialog Windows itself uses in several places - this is not a
/// custom-drawn lookalike) so the user types their own Windows password once, and hands back the
/// domain/username/password so PcUnlockStore can save it DPAPI-encrypted. The password briefly exists
/// in a native CRED_PACK buffer and in a couple of C# strings during unpacking; both go out of scope
/// immediately after this returns and are not logged anywhere.
/// </summary>
internal static class CredentialCapture
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct CREDUI_INFO
    {
        public int cbSize;
        public IntPtr hwndParent;
        public string pszMessageText;
        public string pszCaptionText;
        public IntPtr hbmBanner;
    }

    private const int CREDUIWIN_GENERIC = 0x1;
    private const int CREDUIWIN_CHECKBOX = 0x2;

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern int CredUIPromptForWindowsCredentials(
        ref CREDUI_INFO notificationInfo, int authError, ref uint authPackage,
        IntPtr inAuthBuffer, uint inAuthBufferSize,
        out IntPtr outAuthBuffer, out uint outAuthBufferSize,
        ref bool save, int flags);

    [DllImport("credui.dll", CharSet = CharSet.Unicode)]
    private static extern bool CredUnPackAuthenticationBuffer(
        int dwFlags, IntPtr pAuthBuffer, uint cbAuthBuffer,
        StringBuilder pszUserName, ref int pcchMaxUserName,
        StringBuilder pszDomainName, ref int pcchMaxDomainName,
        StringBuilder pszPassword, ref int pcchMaxPassword);

    [DllImport("ole32.dll")]
    private static extern void CoTaskMemFree(IntPtr ptr);

    /// <summary>Returns null if the user cancelled the dialog.</summary>
    public static (string Domain, string Username, string Password)? Prompt(IntPtr ownerHandle)
    {
        var info = new CREDUI_INFO
        {
            cbSize = Marshal.SizeOf<CREDUI_INFO>(),
            hwndParent = ownerHandle,
            pszCaptionText = "LinkSuite - set up phone unlock",
            pszMessageText = "Enter the Windows password LinkSuite should use to unlock this PC once your " +
                              "phone has verified you with its own fingerprint/face check. It's stored " +
                              "encrypted on this PC and never sent to the phone."
        };

        uint authPackage = 0;
        var save = false;
        var result = CredUIPromptForWindowsCredentials(
            ref info, 0, ref authPackage, IntPtr.Zero, 0,
            out var outBuffer, out var outBufferSize, ref save, CREDUIWIN_GENERIC);

        if (result != 0 || outBuffer == IntPtr.Zero) return null; // 1223 == ERROR_CANCELLED

        try
        {
            var username = new StringBuilder(256);
            var domain = new StringBuilder(256);
            var password = new StringBuilder(256);
            var userLen = username.Capacity;
            var domainLen = domain.Capacity;
            var passLen = password.Capacity;

            if (!CredUnPackAuthenticationBuffer(0, outBuffer, outBufferSize,
                    username, ref userLen, domain, ref domainLen, password, ref passLen))
                return null;

            return (domain.ToString(), username.ToString(), password.ToString());
        }
        finally
        {
            CoTaskMemFree(outBuffer);
        }
    }
}
