using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Bunit;
using CameraSecurityDashboard.Client.Layout;
using CameraSecurityDashboard.Client.Features.Monitor;
using CameraSecurityDashboard.Client.Services;
using CameraSecurityDashboard.Client.State;
using CameraSecurityDashboard.Client.Theme;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// The Home Assistant app option <c>display_name</c> reaches the client as <c>display: { name, icon }</c> in the
/// bootstrap. The header shows the name and the matching in-app glyph; an icon id the client does not know renders a
/// neutral fallback glyph and never throws.
/// </summary>
public sealed partial class DisplayBrandTests
{
    private const string VendorDirectory = "mdi-7.4.47";

    private static readonly string[] VendoredIconFiles = ["eye-circle.svg", "doorbell-video.svg", "owl.svg", "shield-home.svg"];

    public static TheoryData<string, string, string> Options => new()
    {
        { "Overwatch", "mdi:eye-circle", "eye-circle.svg" },
        { "Porch Patrol", "mdi:doorbell-video", "doorbell-video.svg" },
        { "Night Owl", "mdi:owl", "owl.svg" },
        { "Security", "mdi:shield-home", "shield-home.svg" },
    };

    public static TheoryData<string, string> NamesAndIcons => new()
    {
        { "Overwatch", "mdi:eye-circle" },
        { "Porch Patrol", "mdi:doorbell-video" },
        { "Night Owl", "mdi:owl" },
        { "Security", "mdi:shield-home" },
    };

    [Theory]
    [MemberData(nameof(Options))]
    public void BrandShowsTheDisplayNameAndTheMatchingVendoredGlyph(string name, string icon, string file)
    {
        using var context = new BunitContext();

        var cut = context.Render<DisplayBrand>(parameters => parameters
            .Add(component => component.Display, new DashboardDisplay(name, icon)));

        Assert.Equal(name, cut.Find("[data-display-name]").TextContent);
        Assert.Equal($"{name} home", cut.Find("a.brand").GetAttribute("aria-label"));
        var svg = cut.Find("svg[data-display-icon]");
        Assert.Equal(icon, svg.GetAttribute("data-display-icon"));
        Assert.Equal(VendoredPathData(file), Assert.Single(svg.QuerySelectorAll("path")).GetAttribute("d"));
        Assert.Equal("true", cut.Find(".brand-mark").GetAttribute("aria-hidden"));
    }

    [Fact]
    public void TheFourOptionsHaveFourDistinctGlyphsNoneOfThemTheFallback()
    {
        var glyphs = Options.Select(option => DisplayIcons.Resolve((string)option[1]!)).ToArray();

        Assert.Equal(4, glyphs.Select(glyph => glyph.PathData).Distinct(StringComparer.Ordinal).Count());
        Assert.All(glyphs, glyph => Assert.NotEqual(DisplayIcons.FallbackId, glyph.Id));
        Assert.DoesNotContain(glyphs, glyph => glyph.PathData == DisplayIcons.Resolve("mdi:unknown").PathData);
    }

    [Theory]
    [InlineData("mdi:no-such-icon")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("eye-circle")]
    [InlineData("MDI:EYE-CIRCLE")]
    [InlineData("mdi:eye-circle ")]
    [InlineData("javascript:alert(1)")]
    [InlineData("\"><script>alert(1)</script>")]
    public void UnknownIconIdRendersTheNeutralFallbackGlyphAndNeverThrows(string icon)
    {
        using var context = new BunitContext();

        var cut = context.Render<DisplayBrand>(parameters => parameters
            .Add(component => component.Display, new DashboardDisplay("Night Owl", icon)));

        Assert.Equal("Night Owl", cut.Find("[data-display-name]").TextContent);
        var svg = cut.Find("svg[data-display-icon]");
        Assert.Equal(DisplayIcons.FallbackId, svg.GetAttribute("data-display-icon"));
        var path = Assert.Single(svg.QuerySelectorAll("path")).GetAttribute("d");
        Assert.Equal(DisplayIcons.Resolve(null).PathData, path);
        Assert.All(VendoredIconFiles, file => Assert.NotEqual(VendoredPathData(file), path));
        // The id selects a glyph; it is never echoed into the markup.
        Assert.Empty(cut.FindAll("script"));
        Assert.DoesNotContain("alert(1)", cut.Markup, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolvingANullOrBlankIconIsTheFallbackNotAnException()
    {
        Assert.Equal(DisplayIcons.FallbackId, DisplayIcons.Resolve(null).Id);
        Assert.Equal(DisplayIcons.FallbackId, DisplayIcons.Resolve(string.Empty).Id);
    }

    [Fact]
    public void DisplayNameIsRenderedAsTextNeverAsMarkup()
    {
        using var context = new BunitContext();

        var cut = context.Render<DisplayBrand>(parameters => parameters
            .Add(component => component.Display, new DashboardDisplay("<b onclick=\"x()\">Owl</b>", "mdi:owl")));

        Assert.Equal("<b onclick=\"x()\">Owl</b>", cut.Find("[data-display-name]").TextContent);
        Assert.Empty(cut.FindAll("[data-display-name] b"));
    }

    [Fact]
    public void VendoredIconDataMatchesTheEmbeddedPathsAndTheRecordedHashes()
    {
        var provenance = File.ReadAllText(Path.Combine(VendorPath(), "PROVENANCE.md"));
        Assert.Contains("`v7.4.47`", provenance, StringComparison.Ordinal);
        Assert.Contains("9e04201d4557e729822fb57f62a316c3dea1d4a8", provenance, StringComparison.Ordinal);
        Assert.Contains("Apache-2.0", provenance, StringComparison.Ordinal);

        foreach (var (file, id) in new[]
                 {
                     ("eye-circle.svg", "mdi:eye-circle"),
                     ("doorbell-video.svg", "mdi:doorbell-video"),
                     ("owl.svg", "mdi:owl"),
                     ("shield-home.svg", "mdi:shield-home"),
                     ("LICENSE", string.Empty),
                 })
        {
            var bytes = File.ReadAllBytes(Path.Combine(VendorPath(), file));
            var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
            Assert.Contains($"- `{file}`: {hash}", provenance, StringComparison.Ordinal);
            if (id.Length > 0)
            {
                Assert.Equal(VendoredPathData(file), DisplayIcons.Resolve(id).PathData);
            }
        }
    }

    [Fact]
    public async Task LayoutHeaderStartsOnTheDefaultAndFollowsTheBootstrapDisplay()
    {
        var bootstrap = DashboardBootstrap.CreateFixture() with { Display = new("Night Owl", "mdi:owl") };
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        await using var state = new DashboardClientState(
            new ScriptedDashboardApi(() => bootstrap), new InMemoryPreferenceStore(), TimeProvider.System, context.JSInterop.JSRuntime);
        context.Services.AddSingleton(state);

        var cut = context.Render<MainLayout>(parameters => parameters
            .Add(layout => layout.Body, (RenderFragment)(builder => builder.AddMarkupContent(0, "<p data-body>page</p>"))));

        Assert.Equal("Overwatch", cut.Find("[data-display-name]").TextContent);
        Assert.Equal("mdi:eye-circle", cut.Find("svg[data-display-icon]").GetAttribute("data-display-icon"));
        await state.InitializeAsync();
        cut.WaitForAssertion(() => Assert.Equal("Night Owl", cut.Find("[data-display-name]").TextContent));
        Assert.Equal("mdi:owl", cut.Find("svg[data-display-icon]").GetAttribute("data-display-icon"));
        Assert.Equal("page", cut.Find("[data-body]").TextContent);
        Assert.DoesNotContain("Watchfloor", cut.Find(".system-bar").TextContent, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task StateExposesTheDefaultDisplayUntilTheServerChoiceArrives()
    {
        var bootstrap = DashboardBootstrap.CreateFixture() with { Display = new("Security", "mdi:shield-home") };
        await using var state = new DashboardClientState(new ScriptedDashboardApi(() => bootstrap), new InMemoryPreferenceStore());

        Assert.Equal(new DashboardDisplay("Overwatch", "mdi:eye-circle"), state.Display);
        await state.InitializeAsync();

        Assert.Equal(new DashboardDisplay("Security", "mdi:shield-home"), state.Display);
    }

    [Theory]
    [MemberData(nameof(NamesAndIcons))]
    public async Task BootstrapDisplayIsParsedAsGiven(string name, string icon)
    {
        var api = ApiReturning($$"""{{{BootstrapBody}}, "display": { "name": "{{name}}", "icon": "{{icon}}" } }""");

        var bootstrap = await api.GetBootstrapAsync();

        Assert.Equal(new DashboardDisplay(name, icon), bootstrap.Display);
    }

    [Theory]
    [InlineData("")]
    [InlineData(""", "display": null""")]
    [InlineData(""", "display": "Night Owl" """)]
    [InlineData(""", "display": [] """)]
    public async Task MissingOrMalformedDisplayObjectFallsBackToTheDefault(string displayMember)
    {
        var api = ApiReturning("{" + BootstrapBody + displayMember + "}");

        var bootstrap = await api.GetBootstrapAsync();

        Assert.Equal(DashboardDisplay.Default, bootstrap.Display);
        Assert.Equal(new DashboardDisplay("Overwatch", "mdi:eye-circle"), DashboardDisplay.Default);
    }

    [Theory]
    [InlineData("""{ "name": "Night Owl" }""", "Night Owl", "")]
    [InlineData("""{ "name": "Night Owl", "icon": 7 }""", "Night Owl", "")]
    [InlineData("""{ "name": "Night Owl", "icon": null }""", "Night Owl", "")]
    [InlineData("""{ "name": "  ", "icon": "mdi:owl" }""", "Overwatch", "mdi:owl")]
    [InlineData("""{ "name": 5, "icon": "mdi:owl" }""", "Overwatch", "mdi:owl")]
    [InlineData("""{ "icon": "mdi:owl" }""", "Overwatch", "mdi:owl")]
    [InlineData("""{ "name": " Night Owl ", "icon": "mdi:owl" }""", "Night Owl", "mdi:owl")]
    public async Task PartialOrMistypedDisplayMembersNeverThrow(string display, string expectedName, string expectedIcon)
    {
        var api = ApiReturning("{" + BootstrapBody + ", \"display\": " + display + "}");

        var bootstrap = await api.GetBootstrapAsync();

        Assert.Equal(new DashboardDisplay(expectedName, expectedIcon), bootstrap.Display);
    }

    [Fact]
    public void MonitorEyebrowNamesTheConfiguredDisplay()
    {
        using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        var bootstrap = DashboardBootstrap.CreateFixture() with { Display = new("Porch Patrol", "mdi:doorbell-video") };

        var cut = context.Render<MonitorView>(parameters => parameters
            .Add(component => component.Bootstrap, bootstrap)
            .Add(component => component.Preferences, InstallationPreferences.CreateDefault("app-a"))
            .Add(component => component.FocusedCameraId, "sample-camera-01"));

        Assert.Equal("Porch Patrol / Monitor", cut.Find(".monitor-main .eyebrow").TextContent);
    }

    [Fact]
    public async Task PageTitlesNameTheConfiguredDisplay()
    {
        // A non-administrator, so Settings does not ask for the (unscripted) global configuration.
        var bootstrap = DashboardBootstrap.CreateFixture() with
        {
            Display = new("Night Owl", "mdi:owl"),
            Identity = new("user-1", "user"),
            Capabilities = new(true, true, true, true, false, false, false, false),
        };
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.Setup<bool>("watchfloorConnectivity.start", _ => true).SetResult(true);
        var api = new ScriptedDashboardApi(() => bootstrap);
        await using var state = new DashboardClientState(api, new InMemoryPreferenceStore(), TimeProvider.System, context.JSInterop.JSRuntime);
        context.Services.AddSingleton<IDashboardApi>(api);
        context.Services.AddSingleton<DemoSetupApi>();
        context.Services.AddSingleton(state);

        var home = context.Render<Pages.Home>();
        home.WaitForElement("[data-main-camera]");
        var settings = context.Render<Pages.Settings>();
        settings.WaitForElement(".settings-view");
        var history = context.Render<Pages.History>();

        Assert.Equal("Monitor · Night Owl", TitleOf(context, home));
        Assert.Equal("Settings · Night Owl", TitleOf(context, settings));
        Assert.Equal("History · Night Owl", TitleOf(context, history));
    }

    [Fact]
    public void NoUserVisibleWatchfloorBrandTextRemainsInRazorMarkup()
    {
        var clientRoot = Path.Combine(RepositoryRoot.Find(), "src", "CameraSecurityDashboard.Client");
        // CSS class names, the theme type and the JS globals are identifiers, not brand text.
        string[] identifiers =
        [
            "watchfloor-shell", "WatchfloorTheme", "watchfloorLive", "watchfloorDialog", "watchfloorConnectivity",
            "watchfloorSecurity", "watchfloorMedia", "watchfloor.preferences",
        ];

        var offenders = Directory.EnumerateFiles(clientRoot, "*.razor", SearchOption.AllDirectories)
            .Where(file => !file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
            .SelectMany(file => File.ReadAllLines(file).Select((line, index) => (File: Path.GetRelativePath(clientRoot, file), Line: index + 1, Text: line)))
            .Where(entry => identifiers.Aggregate(entry.Text, (text, identifier) => text.Replace(identifier, string.Empty, StringComparison.Ordinal))
                .Contains("watchfloor", StringComparison.OrdinalIgnoreCase))
            .Select(entry => $"{entry.File}:{entry.Line}: {entry.Text.Trim()}")
            .ToArray();

        Assert.True(offenders.Length == 0, "Brand text must come from the display name:" + Environment.NewLine + string.Join(Environment.NewLine, offenders));
    }

    private const string BootstrapBody = """
        "stateSequence":12,"configurationRevision":7,
        "cameras":[{"id":"sample-camera-01","provider":"Reolink","primaryEligible":true,"persistentLive":true,"enabled":true}],
        "identity":{"userId":"user-1","role":"user","capabilities":{"monitor":true,"manageThisInstallation":true,"manageOwnPushSubscription":true,"operateAlarm":true,"manageGlobalConfiguration":false,"manageOtherInstallations":false,"viewSensitiveDiagnostics":false,"viewFullAudit":false}},
        "health":{"process":"healthy","homeAssistant":"connected","cameraSources":"healthy","mediaDelivery":"healthy","storage":"healthy"},
        "alarm":{"state":"stopped"}
        """;

    private static HttpDashboardApi ApiReturning(string bootstrapJson) => new(
        new HttpClient(new StubHttpHandler(request => request.RequestUri!.AbsolutePath switch
        {
            "/api/v1/bootstrap" => StubHttpHandler.Json(bootstrapJson),
            "/api/v1/incidents" => StubHttpHandler.Json("""{"items":[]}"""),
            _ => new(HttpStatusCode.NotFound),
        }))
        { BaseAddress = new Uri(DocumentBases.Root) },
        new JsCallRecorder());

    private static string TitleOf<TPage>(BunitContext context, IRenderedComponent<TPage> page)
        where TPage : class, IComponent
    {
        var title = page.FindComponent<PageTitle>();
        return context.Render(title.Instance.ChildContent!).Markup.Trim();
    }

    private static string VendorPath() => Path.Combine(
        RepositoryRoot.Find(), "src", "CameraSecurityDashboard.Client", "wwwroot", "vendor", VendorDirectory);

    private static string VendoredPathData(string file)
    {
        var svg = File.ReadAllText(Path.Combine(VendorPath(), file), Encoding.UTF8);
        return Assert.Single(PathElement().Matches(svg)).Groups["d"].Value;
    }

    [GeneratedRegex("""<path d="(?<d>[^"]+)"\s*/>""", RegexOptions.CultureInvariant)]
    private static partial Regex PathElement();
}
