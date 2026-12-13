using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wgslirp.Runtime;

namespace Jellyfin.Plugin.Wgslirp;

public sealed class ServiceRegistration : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
    {
        services.AddSingleton<IDesiredStateStore>(provider =>
        {
            string dataPath = provider.GetRequiredService<IApplicationPaths>().DataPath;
            return DesiredStateStore.OpenJellyGuard(dataPath);
        });
        services.AddSingleton(provider => new HelperSupervisor(cancellationToken => HelperDiscovery.ResolveAsync(
            Path.Combine(Path.GetDirectoryName(typeof(Plugin).Assembly.Location)!, "helpers"),
            cancellationToken: cancellationToken),
            configurationSource: token => DesiredStateController.BuildConfigurationAsync(
                provider.GetRequiredService<IDesiredStateStore>(), token)));
        services.AddSingleton<DesiredStateController>();
        services.AddSingleton<AdminService>();
        services.AddHttpClient<PublicIpv4Lookup>(client =>
        {
            client.Timeout = TimeSpan.FromSeconds(5);
            client.MaxResponseContentBufferSize = 32;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
        });
        services.AddHostedService<HelperLifetime>();
    }
}

public sealed class HelperLifetime(DesiredStateController controller, HelperSupervisor supervisor) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            await controller.ReconcileAsync(stoppingToken).ConfigureAwait(false);
            await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        try { await base.StopAsync(cancellationToken).ConfigureAwait(false); }
        finally { await supervisor.StopAsync().ConfigureAwait(false); }
    }
}

