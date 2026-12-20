using System.Text.RegularExpressions;

namespace CameraSecurityDashboard.Client.Tests;

/// <summary>
/// Regression guard for the Home Assistant Ingress conversion: the page is served below
/// <c>/api/hassio_ingress/&lt;token&gt;/</c>, so any URL literal that begins with a single "/" resolves against the
/// origin root and escapes the panel. Every URL the client forms must be relative to the document base.
/// </summary>
public sealed class RootAbsoluteUrlGuardTests
{
    /// <summary>
    /// Literals that are provably not URLs the client forms. Each entry names the file, a fragment of the exact line and
    /// the reason. Keep this list as short as it is: add an entry only when a literal genuinely cannot escape the base.
    /// </summary>
    private static readonly AllowedLiteral[] Allowed =
    [
        new(
            "wwwroot/index.html",
            "<base href=\"/\" />",
            "Not a URL the client forms: the server rewrites this single literal to <base href=\"{PathBase}/\" /> on every "
            + "shell response (CONTRACT.md), which is what makes every other URL document-relative. "
            + "ShellContractTests pins that it stays the one and only literal."),
    ];

    [Theory]
    [InlineData("var response = await http.GetAsync(\"/api/v1/bootstrap\");")]
    [InlineData("var path = $\"/api/v1/incidents/{id:D}/snapshots/{snapshot}\";")]
    [InlineData("if (url.pathname.startsWith('/api/') || url.pathname.startsWith('/hubs/')) return;")]
    [InlineData("const hub = `/hubs/state`;")]
    [InlineData("beginLogin: () => window.location.assign(\"/auth/login\"),")]
    [InlineData("return typeof path === 'string' && /^\\/api\\/v1\\/media\\/sessions\\/[a-zA-Z0-9]+$/.test(path);")]
    [InlineData("<a href=\"/history\">History</a>")]
    [InlineData("<link rel=\"icon\" href='/favicon.png' />")]
    [InlineData("<img src=\"/img/x.png\" alt=\"\" />")]
    [InlineData("<script src=\"//cdn.example.test/x.js\"></script>")]
    [InlineData("src: url(/fonts/x.ttf) format('truetype');")]
    [InlineData("src: url('/fonts/x.ttf') format('truetype');")]
    [InlineData("src: url( \"/fonts/x.ttf\" ) format('truetype');")]
    [InlineData("Navigation.NavigateTo(\"/\", replace: true);")]
    [InlineData("Navigation.NavigateTo(\"/history\");")]
    public void ScannerFlagsEveryRootAbsoluteUrlForm(string line)
    {
        var findings = RootAbsoluteUrlScanner.ScanLines("sample.txt", [line], []);

        Assert.Single(findings);
    }

    [Theory]
    [InlineData("var response = await http.GetAsync(\"api/v1/bootstrap\");")]
    [InlineData("await js.InvokeVoidAsync(\"watchfloorMedia.track\", path);")]
    [InlineData("<a href=\"history\" class=\"text-link\">All history</a>")]
    [InlineData("<a href=\"\" class=\"brand\">Home</a>")]
    [InlineData("<a href=\".\" class=\"reload\">Reload</a>")]
    [InlineData("<a class=\"skip-link\" href=\"#main-content\">Skip</a>")]
    [InlineData("<script src=\"_framework/blazor.webassembly#[.{fingerprint}].js\"></script>")]
    [InlineData("<svg xmlns=\"http://www.w3.org/2000/svg\" viewBox=\"0 0 24 24\"></svg>")]
    [InlineData("src: url('../fonts/LiberationSans-Regular.ttf') format('truetype');")]
    [InlineData("@page \"/history\"")]
    [InlineData("const response = await fetch(path, { credentials: 'same-origin' });")]
    [InlineData("Navigation.NavigateTo(Navigation.BaseUri, replace: true);")]
    [InlineData("// Resolve api/v1/media/sessions against the document base, never the origin root.")]
    public void ScannerAcceptsBaseRelativeUrlsAndNonUrlLiterals(string line)
    {
        var findings = RootAbsoluteUrlScanner.ScanLines("sample.txt", [line], []);

        Assert.Empty(findings);
    }

    [Fact]
    public void AllowListEntryMustNameTheFileTheLineAndAReason()
    {
        const string line = "var token = \"/api/looks-like-a-url-but-is-an-opaque-id\";";
        var allowed = new AllowedLiteral("sample.txt", "opaque-id", "Opaque identifier, never requested.");

        Assert.Empty(RootAbsoluteUrlScanner.ScanLines("sample.txt", [line], [allowed]));
        Assert.Single(RootAbsoluteUrlScanner.ScanLines("other.txt", [line], [allowed]));
        Assert.Throws<ArgumentException>(() => new AllowedLiteral("sample.txt", "opaque-id", " "));
        Assert.Throws<ArgumentException>(() => new AllowedLiteral("sample.txt", "", "Reason."));
    }

    [Fact]
    public void ClientSourceAndWwwrootContainNoRootAbsoluteUrlLiterals()
    {
        var clientRoot = Path.Combine(RepositoryRoot.Find(), "src", "CameraSecurityDashboard.Client");

        var findings = RootAbsoluteUrlScanner.ScanDirectory(clientRoot, Allowed);

        Assert.True(
            findings.Count == 0,
            "Root-absolute URL literals escape the Ingress base path. Make each relative to the document base:"
            + Environment.NewLine
            + string.Join(Environment.NewLine, findings.Select(finding => finding.ToString())));
    }

    [Fact]
    public void ScanCoversTheShellScriptsStylesAndRazorSources()
    {
        var clientRoot = Path.Combine(RepositoryRoot.Find(), "src", "CameraSecurityDashboard.Client");

        var scanned = RootAbsoluteUrlScanner.EnumerateScannedFiles(clientRoot)
            .Select(file => Path.GetRelativePath(clientRoot, file).Replace('\\', '/'))
            .ToArray();

        Assert.Contains("wwwroot/index.html", scanned);
        Assert.Contains("wwwroot/js/watchfloor-live.js", scanned);
        Assert.Contains("wwwroot/service-worker.published.js", scanned);
        Assert.Contains("wwwroot/css/app.css", scanned);
        Assert.Contains("wwwroot/manifest.webmanifest", scanned);
        Assert.Contains("Services/HttpDashboardApi.cs", scanned);
        Assert.Contains("Pages/Home.razor", scanned);
        Assert.DoesNotContain(scanned, file => file.StartsWith("wwwroot/lib/", StringComparison.Ordinal));
        Assert.DoesNotContain(scanned, file => file.StartsWith("wwwroot/vendor/", StringComparison.Ordinal));
        Assert.DoesNotContain(scanned, file => file.StartsWith("bin/", StringComparison.Ordinal));
        Assert.DoesNotContain(scanned, file => file.StartsWith("obj/", StringComparison.Ordinal));
    }
}

internal sealed record AllowedLiteral
{
    public AllowedLiteral(string file, string lineContains, string reason)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(file);
        ArgumentException.ThrowIfNullOrWhiteSpace(lineContains);
        ArgumentException.ThrowIfNullOrWhiteSpace(reason);
        File = file;
        LineContains = lineContains;
        Reason = reason;
    }

    public string File { get; }

    public string LineContains { get; }

    public string Reason { get; }
}

internal sealed record RootAbsoluteUrlFinding(string File, int Line, string Rule, string Text)
{
    public override string ToString() => $"{File}:{Line}: {Rule}: {Text.Trim()}";
}

internal static class RootAbsoluteUrlScanner
{
    private static readonly string[] ScannedExtensions =
        [".cs", ".razor", ".js", ".html", ".css", ".webmanifest", ".json"];

    // Build output, vendored third-party bundles and generated package locks are not first-party URL sources.
    private static readonly string[] ExcludedDirectories = ["bin", "obj", "wwwroot/lib", "wwwroot/vendor"];

    private static readonly string[] ExcludedFileNames = ["packages.lock.json"];

    private static readonly (string Name, Regex Pattern)[] Rules =
    [
        (
            "quoted /api, /hubs or /auth literal",
            new Regex("""["'`]/(?:api|hubs|auth)\b""", RegexOptions.CultureInvariant)),
        (
            "regular expression escaping /api/, /hubs/ or /auth/",
            new Regex("""\\/(?:api|hubs|auth)\\/""", RegexOptions.CultureInvariant)),
        (
            "root-absolute href/src/action/poster",
            new Regex("""\b(?:href|src|action|poster)\s*=\s*["']/""", RegexOptions.CultureInvariant)),
        (
            "root-absolute CSS url()",
            new Regex("""url\(\s*["']?/""", RegexOptions.CultureInvariant)),
        (
            "root-absolute NavigateTo target",
            new Regex("""\bNavigateTo\(\s*\$?@?"/""", RegexOptions.CultureInvariant)),
    ];

    public static IEnumerable<string> EnumerateScannedFiles(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(file => IsScanned(root, file))
            .Order(StringComparer.Ordinal);

    public static IReadOnlyList<RootAbsoluteUrlFinding> ScanDirectory(string root, IReadOnlyList<AllowedLiteral> allowed)
    {
        var findings = new List<RootAbsoluteUrlFinding>();
        foreach (var file in EnumerateScannedFiles(root))
        {
            var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
            findings.AddRange(ScanLines(relative, File.ReadAllLines(file), allowed));
        }

        return findings;
    }

    public static IReadOnlyList<RootAbsoluteUrlFinding> ScanLines(
        string file,
        IReadOnlyList<string> lines,
        IReadOnlyList<AllowedLiteral> allowed)
    {
        var findings = new List<RootAbsoluteUrlFinding>();
        for (var index = 0; index < lines.Count; index++)
        {
            var line = lines[index];
            if (allowed.Any(entry => entry.File == file && line.Contains(entry.LineContains, StringComparison.Ordinal)))
            {
                continue;
            }

            var rule = Rules.FirstOrDefault(candidate => candidate.Pattern.IsMatch(line));
            if (rule.Name is not null)
            {
                findings.Add(new RootAbsoluteUrlFinding(file, index + 1, rule.Name, line));
            }
        }

        return findings;
    }

    private static bool IsScanned(string root, string file)
    {
        if (!ScannedExtensions.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) ||
            ExcludedFileNames.Contains(Path.GetFileName(file), StringComparer.OrdinalIgnoreCase))
        {
            return false;
        }

        var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
        return !ExcludedDirectories.Any(directory =>
            relative.StartsWith(directory + "/", StringComparison.Ordinal));
    }
}

internal static class RepositoryRoot
{
    public static string Find()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "CameraSecurityDashboard.slnx")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
