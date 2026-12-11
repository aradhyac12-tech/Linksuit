using System.Collections.Concurrent;

namespace LinkSuite.Service.Core;

public class PluginRegistry
{
    private readonly ConcurrentDictionary<string, IPlugin> _plugins = new();

    public void Register(IPlugin plugin) => _plugins[plugin.Type] = plugin;

    public async Task DispatchAsync(Envelope envelope, IPeerConnection connection, CancellationToken ct)
    {
        // envelope.Type is like "clipboard.push" — route by prefix before the dot.
        var prefix = envelope.Type.Split('.')[0];
        if (_plugins.TryGetValue(prefix, out var plugin))
        {
            await plugin.HandleAsync(envelope, connection, ct);
        }
    }
}
