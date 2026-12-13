using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.Wgslirp;

public sealed class Plugin(IApplicationPaths paths, IXmlSerializer serializer)
    : BasePlugin<PluginConfiguration>(paths, serializer), IHasWebPages
{
    public IEnumerable<PluginPageInfo> GetPages() =>
    [
        new() { Name = "wgslirp", DisplayName = "JellyGuard", EmbeddedResourcePath = "Jellyfin.Plugin.Wgslirp.Configuration.dashboard.html" },
        new() { Name = "wgslirp-client-qr.js", EmbeddedResourcePath = "Jellyfin.Plugin.Wgslirp.Configuration.client-qr.js" }
    ];

    public override string Name => "JellyGuard";
    internal static Guid PluginId { get; } = new("fec1d8f0-1ce8-4226-9759-1af239a3c586");
    public override Guid Id => PluginId;
}

public sealed class PluginConfiguration : BasePluginConfiguration;
