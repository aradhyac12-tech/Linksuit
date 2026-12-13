using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Ui;

/// <summary>
/// Invisible window that lives on the UI thread. It marshals work onto that thread (clipboard,
/// approval dialog) and listens for clipboard changes so PC copies can be sent to the phone.
/// </summary>
internal sealed class UiHost : Form
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;
    private const int MaxClipboardChars = 1_000_000;

    private readonly System.Windows.Forms.Timer _debounce = new() { Interval = 200 };
    private string? _suppressText;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    public UiHost()
    {
        ShowInTaskbar = false;
        FormBorderStyle = FormBorderStyle.None;
        Opacity = 0;
        _debounce.Tick += (_, _) =>
        {
            _debounce.Stop();
            OnClipboardSettled();
        };
        _ = Handle; // force the native window to exist so Invoke/BeginInvoke and WndProc work
        AddClipboardFormatListener(Handle);
    }

    protected override void SetVisibleCore(bool value) => base.SetVisibleCore(false); // never shown

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_CLIPBOARDUPDATE)
        {
            _debounce.Stop();
            _debounce.Start(); // the clipboard owner may still hold it open; read shortly after
        }
        base.WndProc(ref m);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && IsHandleCreated) RemoveClipboardFormatListener(Handle);
        base.Dispose(disposing);
    }

    // ---------------------------------------------------------------- marshalling helpers

    public Task<T> RunOnUiAsync<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(() =>
        {
            try { tcs.SetResult(func()); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    public void Notify(string title, string text) => BeginInvoke(() => Services.Tray?.ShowBalloon(title, text));

    // ---------------------------------------------------------------- screen share viewer (phone -> PC)

    private ScreenShareViewerForm? _screenShareForm;

    public void ShowScreenShareFrame(string deviceName, byte[] jpegBytes) => BeginInvoke(() =>
    {
        try
        {
            if (_screenShareForm == null || _screenShareForm.IsDisposed)
            {
                _screenShareForm = new ScreenShareViewerForm(deviceName);
                _screenShareForm.FormClosed += (_, _) => _screenShareForm = null;
                _screenShareForm.Show();
            }
            _screenShareForm.ShowFrame(jpegBytes);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not show screen-share frame: {ex.Message}");
        }
    });

    public void CloseScreenShare() => BeginInvoke(() =>
    {
        if (_screenShareForm != null && !_screenShareForm.IsDisposed) _screenShareForm.Close();
        _screenShareForm = null;
    });

    // ---------------------------------------------------------------- approval

    /// <summary>Asks on the PC screen whether a phone may pair. Declines automatically after 2 minutes.</summary>
    public Task<ApprovalOutcome> AskApprovalAsync(string deviceName, string remote)
    {
        var tcs = new TaskCompletionSource<ApprovalOutcome>(TaskCreationOptions.RunContinuationsAsynchronously);
        BeginInvoke(() =>
        {
            try
            {
                // Tell the user something is waiting, in case the dialog opens behind other windows.
                Services.Tray?.ShowBalloon("LinkSuite - pairing request", $"\"{deviceName}\" wants to pair. Click Allow in the LinkSuite window.");
                using var form = new ApprovalForm(deviceName, remote);
                var result = form.ShowDialog();
                tcs.SetResult(result == DialogResult.OK ? ApprovalOutcome.Allowed
                            : form.TimedOut ? ApprovalOutcome.TimedOut
                            : ApprovalOutcome.Denied);
            }
            catch (Exception ex)
            {
                Log.Error($"Approval dialog failed: {ex.Message}");
                tcs.SetResult(ApprovalOutcome.Denied);
            }
        });
        return tcs.Task;
    }

    // ---------------------------------------------------------------- clipboard

    public Task SetClipboardTextAsync(string text) => RunOnUiAsync(() =>
    {
        try
        {
            _suppressText = text; // don't echo this straight back to the phone
            Clipboard.SetDataObject(text, true, 5, 50);
        }
        catch (Exception ex)
        {
            Log.Warn($"Could not set clipboard: {ex.Message}");
        }
        return 0;
    });

    private void OnClipboardSettled()
    {
        try
        {
            if (!Services.Settings.ShareClipboard || Services.Server == null || Services.Server.ConnectedCount == 0) return;
            if (!Clipboard.ContainsText()) return;

            // Password managers mark their copies with this format; never forward those.
            if (Clipboard.ContainsData("ExcludeClipboardContentFromMonitorProcessing")) return;

            var text = Clipboard.GetText();
            if (string.IsNullOrEmpty(text) || text.Length > MaxClipboardChars) return;
            if (text == _suppressText) { _suppressText = null; return; }

            _ = Services.Server.BroadcastAsync("clipboard.push", new JsonObject { ["text"] = text });
        }
        catch (Exception ex)
        {
            Log.Info($"Clipboard read skipped: {ex.Message}");
        }
    }
}
