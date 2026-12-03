using Jellyfin.Plugin.JumpscareWarnings.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;

namespace Jellyfin.Plugin.JumpscareWarnings;

public class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    public const string PluginGuidString = "e3f8c2a1-7b4d-4e92-a813-5c9d2f1e6b40";

    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer)
        : base(applicationPaths, xmlSerializer)
    {
        Instance = this;
        Directory.CreateDirectory(DataFolderPath);
    }

    public static Plugin? Instance { get; private set; }

    public override string Name => "Jumpscare Warnings";

    public override Guid Id => Guid.Parse(PluginGuidString);

    public override string Description =>
        "Automatically detects jumpscares (hybrid community databases + local FFmpeg audio analysis) " +
        "and generates Moonfin-friendly .srt warning and merged subtitle tracks.";

    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                EmbeddedResourcePath = $"{GetType().Namespace}.Configuration.configPage.html"
            }
        ];
    }
}
