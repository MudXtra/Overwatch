using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Components.WebAssembly.Hosting;
using CameraSecurityDashboard.Client;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;
using MudBlazor.Services;
using Microsoft.JSInterop;

var builder = WebAssemblyHostBuilder.CreateDefault(args);
builder.RootComponents.Add<App>("#app");
builder.RootComponents.Add<HeadOutlet>("head::after");

builder.Services.AddScoped(sp => new HttpClient(new DashboardSecurityHandler(
    sp.GetRequiredService<IJSRuntime>(), new HttpClientHandler(), new Uri(builder.HostEnvironment.BaseAddress)))
{
    BaseAddress = new Uri(builder.HostEnvironment.BaseAddress),
});
builder.Services.AddMudServices();
builder.Services.AddScoped<IInstallationPreferenceStore, BrowserInstallationPreferenceStore>();
builder.Services.AddScoped<IDashboardApi, HttpDashboardApi>();
builder.Services.AddScoped<DemoSetupApi>();
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<DashboardClientState>();

await builder.Build().RunAsync();
