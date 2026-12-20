using System.Net;
using CameraSecurityDashboard.Server.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CameraSecurityDashboard.BrowserTests.Fixtures;

/// <summary>
/// The real dashboard server (Program) on a real Kestrel port, serving the published client as its web root, in the Testing
/// environment. Test-only seams, both outside the production code: the TCP peer comes from <c>X-Test-Peer</c> (a loopback
/// socket cannot be 172.30.32.2) and the administrator table replaces the Home Assistant lookup (<c>admin-1</c> is an
/// administrator, <c>user-1</c> is not, anyone else cannot be resolved and is never elevated).
/// </summary>
internal sealed class IngressServer(string clientRoot, string? displayName = null) : WebApplicationFactory<Program>
{
    public Uri Address { get; private set; } = new("http://127.0.0.1:0");

    public async Task StartAsync()
    {
        UseKestrel(0);
        StartServer();
        Address = new Uri(Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        await Task.CompletedTask;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseWebRoot(clientRoot);
        // A configured install: the inert legacy camera option keeps the real server in live mode for these tests.
        builder.UseSetting("Dashboard:HomeAssistant:RingStreamEntities:sample_camera_02", "camera.sample_camera_02_stream");
        if (displayName is not null)
        {
            builder.UseSetting("Dashboard:DisplayName", displayName);
        }

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IStartupFilter, SimulatedPeerStartupFilter>();
            services.RemoveAll<IIngressRoleResolver>();
            services.AddSingleton<IIngressRoleResolver, TableRoleResolver>();
        });
    }

    private sealed class SimulatedPeerStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuation) =>
            {
                if (context.Request.Headers.TryGetValue("X-Test-Peer", out var peer) &&
                    IPAddress.TryParse(peer.ToString(), out var address))
                {
                    context.Connection.RemoteIpAddress = address;
                }

                context.Request.Headers.Remove("X-Test-Peer");
                await continuation();
            });
            next(app);
        };
    }

    private sealed class TableRoleResolver : IIngressRoleResolver
    {
        public ValueTask<bool?> IsAdministratorAsync(string homeAssistantUserId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<bool?>(homeAssistantUserId switch { "admin-1" => true, "user-1" => false, _ => null });
    }
}
