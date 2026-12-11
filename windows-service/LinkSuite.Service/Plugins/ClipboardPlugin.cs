using System.Text.Json;
using System.Windows.Forms;
using LinkSuite.Service.Core;

namespace LinkSuite.Service.Plugins;

/// <summary>Automatic, bidirectional clipboard sync — no manual send step.</summary>
public class ClipboardPlugin : IPlugin
{
    public string Type => "clipboard";
    private string _lastSeen = "";

    public ClipboardPlugin()
    {
        // Poll on a timer (simplest cross-process approach on Windows;
        // a production version would use AddClipboardFormatListener via a
        // message-only window instead of polling).
        var timer = new System.Threading.Timer(_ => CheckLocalClipboard(), null, 0, 800);
    }

    private IPeerConnection? _activeConnection;

    private void CheckLocalClipboard()
    {
        if (!Clipboard.ContainsText()) return;
        var text = Clipboard.GetText();
        if (text == _lastSeen) return;
        _lastSeen = text;
        _activeConnection?.SendAsync(new Envelope("clipboard.push", Guid.NewGuid().ToString(),
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), new { text }), CancellationToken.None);
    }

    public Task HandleAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        _activeConnection = connection; // remember where to push future local changes
        if (envelope.Type != "clipboard.push") return Task.CompletedTask;

        var payload = JsonSerializer.Deserialize<JsonElement>((JsonElement)envelope.Payload!);
        var text = payload.GetProperty("text").GetString() ?? "";
        _lastSeen = text;
        Clipboard.SetText(text);
        return Task.CompletedTask;
    }
}
