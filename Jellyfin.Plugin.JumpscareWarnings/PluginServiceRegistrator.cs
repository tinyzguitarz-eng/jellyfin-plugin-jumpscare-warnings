using Jellyfin.Plugin.JumpscareWarnings.Providers;
using Jellyfin.Plugin.JumpscareWarnings.Services;
using Jellyfin.Plugin.JumpscareWarnings.Subtitles;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.JumpscareWarnings;

public sealed class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<JumpscareCacheService>();
        serviceCollection.AddSingleton<JumpscareOverrideService>();
        serviceCollection.AddSingleton<CustomJsonProvider>();
        serviceCollection.AddSingleton<WhenJumpScareProvider>();
        serviceCollection.AddSingleton<WheresTheJumpProvider>();
        serviceCollection.AddSingleton<FfmpegAudioDetector>();
        serviceCollection.AddSingleton<SrtSubtitleService>();
        serviceCollection.AddSingleton<JumpscareScannerService>();
        serviceCollection.AddHostedService<LibraryScanHostedService>();
    }
}
