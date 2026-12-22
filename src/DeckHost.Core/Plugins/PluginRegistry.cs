using Microsoft.Extensions.Logging;

namespace DeckHost.Core.Plugins;

public sealed record RegisteredAction(IDeckPlugin Plugin, DeckActionInfo Info);

/// <summary>Owns the built-in plugins, routes their state to the hub, and publishes the action catalog.</summary>
public sealed class PluginRegistry : IDisposable
{
    private readonly List<IDeckPlugin> _plugins = [];
    private readonly StateHub _hub;
    private readonly IDeckContext _context;
    private readonly ILogger _log;

    public PluginRegistry(StateHub hub, IDeckContext context)
    {
        _hub = hub;
        _context = context;
        _log = context.CreateLogger("DeckHost.Plugins");
    }

    public event Action? CatalogChanged;

    public IReadOnlyList<IDeckPlugin> Plugins => _plugins;

    public void Add(IDeckPlugin plugin)
    {
        if (_plugins.Any(p => p.Manifest.Id == plugin.Manifest.Id))
            throw new InvalidOperationException($"Duplicate plugin '{plugin.Manifest.Id}'");
        plugin.StateChanged += (topic, state) =>
        {
            if (plugin.StateTopics.Contains(topic)) _hub.Publish(topic, state);
            else _log.LogWarning("Plugin {Plugin} published undeclared topic {Topic}", plugin.Manifest.Id, topic);
        };
        plugin.ActionsChanged += PublishCatalog;
        _plugins.Add(plugin);
        plugin.Initialize(_context);
        PublishCatalog();
    }

    public RegisteredAction? Find(string actionId)
    {
        foreach (var p in _plugins)
            foreach (var a in p.Actions)
                if (a.Id == actionId) return new RegisteredAction(p, a);
        return null;
    }

    public IReadOnlySet<string> KnownActionIds() =>
        _plugins.SelectMany(p => p.Actions).Select(a => a.Id).ToHashSet(StringComparer.Ordinal);

    private void PublishCatalog()
    {
        var catalog = _plugins.SelectMany(p => p.Actions.Select(a => new
        {
            a.Id,
            a.Label,
            plugin = p.Manifest.Id,
            a.Idempotent,
            a.AllowedWhenLocked,
            a.RequiresConfirm,
            a.RequiresInjection,
        })).ToArray();
        _hub.Publish("catalog", catalog);
        CatalogChanged?.Invoke();
    }

    public void Dispose()
    {
        foreach (var p in _plugins)
        {
            try { p.Dispose(); }
            catch (Exception ex) { _log.LogWarning("Plugin {Plugin} dispose failed: {Message}", p.Manifest.Id, ex.Message); }
        }
    }
}
