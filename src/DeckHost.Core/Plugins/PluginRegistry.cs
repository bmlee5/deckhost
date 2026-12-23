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

    /// <summary>What the Tray layout editor offers for a tile: user entries first (by kind), then built-ins by plugin.</summary>
    public IReadOnlyList<Config.ActionChoice> TileChoices()
    {
        static (int Order, string Group) GroupOf(string id, string plugin) => id.Split('.')[0] switch
        {
            "app" => (0, "Apps"),
            "url" => (1, "Websites"),
            "folder" => (2, "Folders"),
            "hotkey" => (3, "Hotkeys"),
            "snippet" => (4, "Text snippets"),
            "macro" => (5, "Scenes & Macros"),
            _ => (6, plugin),
        };
        return _plugins
            .SelectMany(p => p.Actions.Where(a => Config.DeckEdits.UsableOnTile(a.Id)).Select(a => (a, g: GroupOf(a.Id, p.Manifest.Name))))
            .OrderBy(x => x.g.Order).ThenBy(x => x.g.Group, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(x => x.a.Label, StringComparer.CurrentCultureIgnoreCase)
            .Select(x => new Config.ActionChoice(x.a.Id, x.a.Label, x.g.Group))
            .ToList();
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
