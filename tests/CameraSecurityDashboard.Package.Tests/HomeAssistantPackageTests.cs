using System.Diagnostics;
using System.Text.RegularExpressions;
using Xunit;

namespace CameraSecurityDashboard.Package.Tests;

public sealed class HomeAssistantPackageTests
{
    private const string ValidDisplayNames = "Overwatch|Porch Patrol|Night Owl|Security";
    private const string HealthcheckPath = "rootfs/usr/local/bin/dashboard-healthcheck";
    private const string EntrypointPath = "rootfs/usr/local/bin/dashboard-entrypoint";
    private const string HarnessPath = "scripts/container-acceptance.sh";

    private static readonly string Root = FindRepositoryRoot();
    private static readonly string Package = Path.Combine(Root, "deploy", "home-assistant-app");
    private static readonly string Addon = Path.Combine(Root, "overwatch");
    private static readonly string PackageTests = Path.Combine(Root, "tests", "CameraSecurityDashboard.Package.Tests");

    private static readonly TimeSpan OutputDrainGrace = TimeSpan.FromSeconds(60);

    private static readonly string[] RingOptions =
    [
        "ring_sample_camera_02_stream_entity", "ring_sample_camera_04_stream_entity",
        "ring_sample_camera_06_stream_entity", "ring_sample_camera_08_stream_entity",
    ];

    private static readonly string[] SurvivingOptions =
    [
        "display_name", "audit_retention_days", "storage_floor_bytes", "allow_ring_commands",
        .. RingOptions,
    ];

    [Fact]
    public async Task StartupSucceedsWithAdminWrittenSupervisorOptionsFile()
    {
        var result = await RunBashAsync(
            "Startup regression", TimeSpan.FromMinutes(10), Path.Combine(PackageTests, "VerifyStartupPermissions.sh"), Root);

        Assert.True(result.ExitCode == 0, $"Startup regression failed:\n{result.Output}\n{result.Error}");
    }

    [Theory]
    [InlineData("077")]
    [InlineData("022")]
    public async Task RootfsExportsPreserveNonRootLibraryAndExecutableAccess(string exportUmask)
    {
        var result = await RunBashAsync(
            "Rootfs regression", TimeSpan.FromMinutes(3), Path.Combine(PackageTests, "VerifyRootfsPermissions.sh"), Root, exportUmask);

        Assert.True(result.ExitCode == 0, $"Rootfs export umask {exportUmask} failed:\n{result.Output}\n{result.Error}");
    }

    [Theory]
    [InlineData("Overwatch")]
    [InlineData("Porch Patrol")]
    [InlineData("Night Owl")]
    [InlineData("Security")]
    public async Task EntrypointAcceptsEachOfTheFourDisplayNamesAndExportsItWithoutIconOrDoorSwitch(string displayName)
    {
        var result = await RunBashAsync(
            "Entrypoint acceptance", TimeSpan.FromMinutes(3), Path.Combine(PackageTests, "VerifyEntrypointOptions.sh"),
            Root, "accept", displayName, OptionsJson($"\"{displayName}\""));

        Assert.True(result.ExitCode == 0, $"Entrypoint refused or mis-exported '{displayName}':\n{result.Output}\n{result.Error}");
    }

    [Theory]
    [InlineData("\"Midnight\"")]
    [InlineData("\"overwatch\"")]
    [InlineData("\"Overwatch \"")]
    [InlineData("\"Overwatch\\n\"")]
    [InlineData("\"Overwatch; touch /data/refused\"")]
    [InlineData("\"\"")]
    [InlineData("null")]
    [InlineData("7")]
    [InlineData("[\"Overwatch\"]")]
    public async Task EntrypointRefusesADisplayNameOutsideTheList(string displayNameJson)
    {
        var result = await RunBashAsync(
            "Entrypoint refusal", TimeSpan.FromMinutes(3), Path.Combine(PackageTests, "VerifyEntrypointOptions.sh"),
            Root, "reject", OptionsJson(displayNameJson));

        Assert.True(result.ExitCode == 0, $"Entrypoint accepted display_name {displayNameJson}:\n{result.Output}\n{result.Error}");
    }

    [Fact]
    public async Task EntrypointRefusesAMissingDisplayName()
    {
        var result = await RunBashAsync(
            "Entrypoint missing display_name", TimeSpan.FromMinutes(3), Path.Combine(PackageTests, "VerifyEntrypointOptions.sh"),
            Root, "reject", OptionsJson(displayNameJson: null));

        Assert.True(result.ExitCode == 0, $"Entrypoint accepted options without display_name:\n{result.Output}\n{result.Error}");
    }

    /// <summary>C1: the options Home Assistant ships in config.yaml must boot a fresh install.</summary>
    [Fact]
    public async Task EntrypointStartsTheServerWithTheShippedDefaultOptions()
    {
        var result = await RunBashAsync(
            "Entrypoint shipped defaults", TimeSpan.FromMinutes(3), Path.Combine(PackageTests, "VerifyEntrypointOptions.sh"),
            Root, "defaults");

        Assert.True(result.ExitCode == 0, $"The shipped default options do not start the server:\n{result.Output}\n{result.Error}");
    }

    /// <summary>Zero is the documented server-default sentinel: validated, then left unexported; positive values export exactly.</summary>
    [Theory]
    [InlineData("0", "1073741824")]
    [InlineData("90", "0")]
    [InlineData("0", "0")]
    public async Task EntrypointTreatsZeroAsServerDefaultAndExportsOnlyPositiveValues(string auditRetentionJson, string storageFloorJson)
    {
        var result = await RunBashAsync(
            "Entrypoint zero sentinel", TimeSpan.FromMinutes(3), Path.Combine(PackageTests, "VerifyEntrypointOptions.sh"),
            Root, "accept", "Overwatch", OptionsJsonWith(auditRetentionJson, storageFloorJson));

        Assert.True(result.ExitCode == 0,
            $"Zero-sentinel handling failed for retention={auditRetentionJson} floor={storageFloorJson}:\n{result.Output}\n{result.Error}");
    }

    /// <summary>Accepting zero must not weaken the rejection of negative, fractional, string, null or missing values.</summary>
    [Theory]
    [InlineData("audit_retention_days", "-1")]
    [InlineData("audit_retention_days", "1.5")]
    [InlineData("audit_retention_days", "\"90\"")]
    [InlineData("audit_retention_days", "null")]
    [InlineData("audit_retention_days", null)]
    [InlineData("storage_floor_bytes", "-1")]
    [InlineData("storage_floor_bytes", "2.5")]
    [InlineData("storage_floor_bytes", "\"1073741824\"")]
    [InlineData("storage_floor_bytes", "null")]
    [InlineData("storage_floor_bytes", null)]
    public async Task EntrypointRefusesNonIntegerOrNegativeRetentionAndStorageValues(string option, string? valueJson)
    {
        var options = option == "audit_retention_days"
            ? OptionsJsonWith(valueJson, "1073741824")
            : OptionsJsonWith("90", valueJson);
        var result = await RunBashAsync(
            "Entrypoint integer refusal", TimeSpan.FromMinutes(3), Path.Combine(PackageTests, "VerifyEntrypointOptions.sh"),
            Root, "reject", options, $"{option} must be zero (server default) or a positive integer");

        Assert.True(result.ExitCode == 0, $"Entrypoint accepted {option}={valueJson ?? "<missing>"}:\n{result.Output}\n{result.Error}");
    }

    /// <summary>C1: the real image with a fresh /data and the shipped defaults reaches demo, leaving the durable configuration empty.</summary>
    [Fact]
    public async Task FreshShippedDefaultStartupReachesDemoWithAnEmptyDurableConfiguration()
    {
        var result = await RunBashAsync(
            "Fresh default startup", TimeSpan.FromMinutes(10), Path.Combine(PackageTests, "VerifyFreshDefaultStartup.sh"), Root);

        Assert.True(result.ExitCode == 0, $"Fresh shipped-default startup failed:\n{result.Output}\n{result.Error}");
    }

    [Fact]
    public async Task EntrypointNeitherReadsNorForwardsTheRemovedLanCloudflareAndSwitchOptions()
    {
        var result = await RunBashAsync(
            "Entrypoint legacy options", TimeSpan.FromMinutes(3), Path.Combine(PackageTests, "VerifyEntrypointOptions.sh"),
            Root, "legacy");

        Assert.True(result.ExitCode == 0, $"Entrypoint read or forwarded a removed option:\n{result.Output}\n{result.Error}");
    }

    [Theory]
    [InlineData("healthy", "pass")]
    [InlineData("wrong-status", "fail")]
    [InlineData("server-error", "fail")]
    [InlineData("no-listener", "fail")]
    [InlineData("stalled", "fail")]
    [InlineData("no-database", "fail")]
    public async Task HealthcheckReachesTheIngressHealthEndpointAndFailsClosed(string scenario, string expectation)
    {
        var result = await RunBashAsync(
            "Healthcheck scenario", TimeSpan.FromMinutes(3), Path.Combine(PackageTests, "VerifyHealthcheck.sh"),
            Root, scenario, expectation);

        Assert.True(result.ExitCode == 0, $"Healthcheck scenario '{scenario}' did not behave as '{expectation}':\n{result.Output}\n{result.Error}");
    }

    [Fact]
    public void RingLifecycleRequiresExplicitPackageOptInAndValidatedCameraMappings()
    {
        var config = ReadAddon("config.yaml");
        var entrypoint = Read(EntrypointPath);
        Assert.Contains("allow_ring_commands: false", config, StringComparison.Ordinal);
        Assert.Contains("Dashboard__HomeAssistant__AllowRingCommands", entrypoint, StringComparison.Ordinal);
        Assert.Contains("Dashboard__HomeAssistant__RingStreamEntities__${camera}", entrypoint, StringComparison.Ordinal);
        Assert.Contains("ring_mapping sample_camera_02", entrypoint, StringComparison.Ordinal);
        Assert.Contains("^camera\\.[a-z0-9_]+$", entrypoint, StringComparison.Ordinal);
    }

    [Fact]
    public void PublishNormalizationProducesMatchingWorkerEncodingsAndStableFileModes()
    {
        var directory = Path.Combine(Path.GetTempPath(), "csd-publish-normalization-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(directory, "wwwroot"));
        try
        {
            var worker = Path.Combine(directory, "wwwroot", "service-worker.js");
            File.WriteAllText(worker, "self.finalWorker = true;");
            File.WriteAllText(worker + ".br", "obsolete compressed bytes");
            File.WriteAllText(Path.Combine(directory, "CameraSecurityDashboard.Contracts.pdb"), "symbols");
            var process = Process.Start(new ProcessStartInfo("bash")
            {
                ArgumentList = { Path.Combine(Package, "scripts", "normalize-publish.sh"), directory },
                RedirectStandardError = true,
            })!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
            using var gzip = new System.IO.Compression.GZipStream(File.OpenRead(worker + ".gz"), System.IO.Compression.CompressionMode.Decompress);
            using var reader = new StreamReader(gzip);
            Assert.Equal("self.finalWorker = true;", reader.ReadToEnd());
            using var brotli = new System.IO.Compression.BrotliStream(File.OpenRead(worker + ".br"), System.IO.Compression.CompressionMode.Decompress);
            using var brotliReader = new StreamReader(brotli);
            Assert.Equal("self.finalWorker = true;", brotliReader.ReadToEnd());
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead,
                    File.GetUnixFileMode(Path.Combine(directory, "CameraSecurityDashboard.Contracts.pdb")));
        }
        finally { Directory.Delete(directory, true); }
    }

    [Fact]
    public void ManifestRequestsMinimumSupervisorAccess()
    {
        var manifest = ReadAddon("config.yaml");

        Assert.Contains("host_network: false", manifest, StringComparison.Ordinal);
        Assert.Contains("homeassistant_api: true", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("hassio_api", manifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("hassio_role", manifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("docker_api", manifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("full_access", manifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("privileged", manifest, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ManifestDeclaresTheIngressSidebarPanelAndNoOtherDoor()
    {
        var manifest = ReadAddon("config.yaml");
        var top = YamlEntries(manifest);

        Assert.Equal("true", TopLevelValue(top, "ingress"));
        Assert.Equal("8099", TopLevelValue(top, "ingress_port"));
        Assert.Equal("Overwatch", TopLevelValue(top, "panel_title"));
        Assert.Equal("mdi:eye-circle", TopLevelValue(top, "panel_icon"));
        Assert.Equal("false", TopLevelValue(top, "panel_admin"));

        // No published port, port description, mapped directory (the removed /ssl map) or webui link, at any depth.
        Assert.DoesNotMatch(new Regex(@"(?m)^\s*(ports|ports_description|map|webui)\s*:"), WithoutComments(manifest));
        Assert.DoesNotContain("8443", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("ssl", manifest, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ManifestOptionsSchemaAndTranslationsAreExactlyTheSurvivingOptionSet()
    {
        var manifest = ReadAddon("config.yaml");
        var translations = ReadAddon("translations/en.yaml");
        var options = YamlEntries(manifest, "options").Select(entry => entry.Key).ToArray();
        var schema = YamlEntries(manifest, "schema").Select(entry => entry.Key).ToArray();
        var translated = YamlEntries(translations, "configuration").Select(entry => entry.Key).ToArray();

        Assert.Equal(SurvivingOptions.Length, options.Length);
        Assert.Equal(SurvivingOptions.Order(StringComparer.Ordinal), options.Order(StringComparer.Ordinal));
        Assert.Equal(options.Order(StringComparer.Ordinal), schema.Order(StringComparer.Ordinal));
        Assert.Equal(options.Length, translated.Length);
        Assert.Equal(options.Order(StringComparer.Ordinal), translated.Order(StringComparer.Ordinal));
        Assert.All(options, option => Assert.Matches($@"(?m)^  {option}:\r?\n    name: \S", translations));

        // Nothing is left behind as a placeholder for an option that no longer exists.
        Assert.DoesNotContain("<required", manifest, StringComparison.Ordinal);
        Assert.DoesNotContain("<required", translations, StringComparison.Ordinal);
    }

    [Fact]
    public void DisplayNameOptionIsTheFourNameListWithOverwatchListedFirstAndDefault()
    {
        var manifest = ReadAddon("config.yaml");
        var options = YamlEntries(manifest, "options").ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        var schema = YamlEntries(manifest, "schema").ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

        Assert.Equal($"list({ValidDisplayNames})", schema["display_name"]);
        Assert.Equal("Overwatch", options["display_name"]);
        Assert.StartsWith($"list({options["display_name"]}|", schema["display_name"], StringComparison.Ordinal);
    }

    [Fact]
    public void ManifestKeepsSafeDefaultsExactSchemaTypesAndCarriesNoSecrets()
    {
        var manifest = ReadAddon("config.yaml");
        var options = YamlEntries(manifest, "options").ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        var schema = YamlEntries(manifest, "schema").ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);

        Assert.Equal("0", options["audit_retention_days"]);
        Assert.Equal("0", options["storage_floor_bytes"]);
        Assert.Equal("false", options["allow_ring_commands"]);
        Assert.All(RingOptions, option => Assert.Equal(string.Empty, options[option]));
        Assert.Equal("int(0,3650)", schema["audit_retention_days"]);
        Assert.Equal("int(0,)", schema["storage_floor_bytes"]);
        Assert.Equal("bool", schema["allow_ring_commands"]);
        Assert.All(RingOptions, option => Assert.Equal("str?", schema[option]));
        Assert.DoesNotContain("password", manifest, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("token", manifest, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void EntrypointExportsTheDisplayNameAndOneIngressListenerAndNothingRemoved()
    {
        var entrypoint = Read(EntrypointPath);

        Assert.Contains("export Dashboard__DisplayName=", entrypoint, StringComparison.Ordinal);
        Assert.Contains($"display_name must be one of {ValidDisplayNames}", entrypoint, StringComparison.Ordinal);
        Assert.Contains("Kestrel__Endpoints__Ingress__Url=http://0.0.0.0:8099", entrypoint, StringComparison.Ordinal);
        Assert.Contains("Dashboard__AuditRetentionDays", entrypoint, StringComparison.Ordinal);
        Assert.Contains("Dashboard__StorageFloorBytes", entrypoint, StringComparison.Ordinal);

        // The icon is derived by the server from the name; the door gate has no switch; nothing of the LAN/Cloudflare
        // option set or of the unused secrets directory remains.
        string[] removed =
        [
            "DisplayIcon", "IngressOnly", "mdi:", "secrets", "cloudflare", "LanHttps", "TunnelOrigin", "RemotePort",
            "8443", "/ssl", "AllowedHost", "AllowedOrigin", "AuthorityEndpoint", "allowed_", "lan_certificate",
        ];
        Assert.All(removed, token => Assert.DoesNotContain(token, entrypoint, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void DockerfilePinsEveryBaseRunsAsRootLikeStandardAddonsAndExposesOnlyTheIngressPort()
    {
        var dockerfile = Read("Dockerfile");
        var fromLines = dockerfile.Split('\n').Where(line => line.StartsWith("FROM ", StringComparison.Ordinal)).ToArray();

        Assert.NotEmpty(fromLines);
        Assert.All(fromLines, line => Assert.Contains("@sha256:", line, StringComparison.Ordinal));
        Assert.Contains("USER 0:0", dockerfile, StringComparison.Ordinal);
        Assert.Contains("HEALTHCHECK", dockerfile, StringComparison.Ordinal);
        Assert.Matches(@"(?m)^EXPOSE 8099\r?$", dockerfile);
        Assert.DoesNotContain("8443", dockerfile, StringComparison.Ordinal);
        Assert.DoesNotContain("ssl", dockerfile, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("chmod 777", dockerfile, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("--privileged", dockerfile, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void HealthcheckProbesTheIngressHealthEndpointOverLoopbackAndNothingElseListens()
    {
        var dockerfile = Read("Dockerfile");
        var healthcheck = Read(HealthcheckPath);

        Assert.Matches(@"(?m)^HEALTHCHECK .* CMD \[""/usr/local/bin/dashboard-healthcheck""\]\r?$", dockerfile);
        Assert.Contains("[[ -s /data/dashboard.db ]]", healthcheck, StringComparison.Ordinal);
        Assert.Contains("CameraSecurityDashboard.Server.dll", healthcheck, StringComparison.Ordinal);
        Assert.Contains("/dev/tcp/127.0.0.1/8099", healthcheck, StringComparison.Ordinal);
        Assert.Contains("GET /healthz", healthcheck, StringComparison.Ordinal);
        Assert.Contains("200", healthcheck, StringComparison.Ordinal);
        Assert.Contains(".status == \"healthy\"", healthcheck, StringComparison.Ordinal);
        Assert.DoesNotContain("20FB", healthcheck, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("8443", healthcheck, StringComparison.Ordinal);
    }

    [Fact]
    public void ImageAndBuildLabelsMatchTheManifestAndCarryNoStageFourResidue()
    {
        var dockerfile = Read("Dockerfile");
        var buildScript = Read("scripts/build-image.sh");

        Assert.Contains("ARG ADDON_VERSION", dockerfile, StringComparison.Ordinal);
        Assert.Contains("org.opencontainers.image.version=\"${ADDON_VERSION}\"", dockerfile, StringComparison.Ordinal);
        Assert.Contains("--build-arg \"ADDON_VERSION=$manifest_version\"", buildScript, StringComparison.Ordinal);
        Assert.Contains("== \"$manifest_version\"", buildScript, StringComparison.Ordinal);
        Assert.DoesNotContain("stage-4", Read("build.yaml"), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("8443", Read("build.yaml"), StringComparison.Ordinal);
        Assert.DoesNotContain("ssl", Read("build.yaml"), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void JqBuildInputUsesTheReviewedPatchedDigestEverywhere()
    {
        const string jqImage = "ghcr.io/jqlang/jq:1.8.2@sha256:b9c68867e5766576263a222e91db3de422d802069c7af70440e667a95344e486";

        Assert.Contains($"FROM {jqImage} AS jq", Read("Dockerfile"), StringComparison.Ordinal);
        Assert.Contains($"JQ_IMAGE: {jqImage}", Read("build.yaml"), StringComparison.Ordinal);
    }

    [Fact]
    public void RuntimeOwnsOnlyDataAndUsesExplicitListenerConfiguration()
    {
        var entrypoint = Read(EntrypointPath);

        Assert.Contains("/data/options.json", entrypoint, StringComparison.Ordinal);
        Assert.Contains("Dashboard__DataDirectory=/data", entrypoint, StringComparison.Ordinal);
        Assert.Contains("Kestrel__Endpoints__Ingress__Url=http://0.0.0.0:8099", entrypoint, StringComparison.Ordinal);
        Assert.Equal(1, Regex.Count(entrypoint, "Kestrel__Endpoints__"));
        Assert.DoesNotContain("X-Forwarded", entrypoint, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("192.168.", entrypoint, StringComparison.Ordinal);
        Assert.DoesNotContain("rtsp://", entrypoint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RuntimeDockerInputsAreTrackedAndPresentInACleanIndexExport()
    {
        string[] runtimeInputs =
        [
            "deploy/home-assistant-app/rootfs/usr/local/bin/dashboard-entrypoint",
            "deploy/home-assistant-app/rootfs/usr/local/bin/dashboard-healthcheck",
        ];
        var exportRoot = Path.Combine(Path.GetTempPath(), $"camera-package-export-{Guid.NewGuid():N}");

        try
        {
            Directory.CreateDirectory(exportRoot);
            foreach (var input in runtimeInputs)
            {
                Assert.True(File.Exists(Path.Combine(Root, input)), $"Runtime input is missing: {input}");
                Assert.Equal(0, RunGit("ls-files", "--error-unmatch", input));
            }

            Assert.Equal(0, RunGit("checkout-index", "--all", $"--prefix={exportRoot}{Path.DirectorySeparatorChar}"));
            Assert.All(runtimeInputs, input => Assert.True(File.Exists(Path.Combine(exportRoot, input))));
        }
        finally
        {
            if (Directory.Exists(exportRoot))
            {
                Directory.Delete(exportRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void BuildScriptAcceptsAnExplicitEpochForGitFreeSourceExports()
    {
        var script = Read("scripts/build-image.sh");

        Assert.Contains("${SOURCE_DATE_EPOCH:-}", script, StringComparison.Ordinal);
        Assert.Contains("SOURCE_DATE_EPOCH is required outside a Git checkout", script, StringComparison.Ordinal);
        Assert.Equal(2, Regex.Count(script, "-p:PathMap=\\\"\\$root=/_/src\\\""));
        Assert.Contains("-p:DebugType=None -p:DebugSymbols=false", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ContainerHarnessProvesExactImageAndBoundedOwnerPreservingRestore()
    {
        var harness = Read(HarnessPath);

        Assert.Contains("readonly image_id=", harness, StringComparison.Ordinal);
        Assert.Contains("{{.Image}}", harness, StringComparison.Ordinal);
        Assert.Contains("! -uid 0", harness, StringComparison.Ordinal);
        Assert.Contains("-type l -o -type b -o -type c -o -type p -o -type s", harness, StringComparison.Ordinal);
        Assert.Contains("--numeric-owner", harness, StringComparison.Ordinal);
        Assert.Contains("--same-owner", harness, StringComparison.Ordinal);
        Assert.Contains("PRAGMA integrity_check;", harness, StringComparison.Ordinal);
    }

    [Fact]
    public void ContainerHarnessKeepsEveryPriorHealthShutdownRecoveryAndParityGate()
    {
        var harness = Read(HarnessPath);

        string[] gates =
        [
            ".State.Health.Status",                                   // Supervisor-visible container health
            ".State.ExitCode",                                        // clean shutdown
            "__EFMigrationsHistory",                                  // /data migration
            "INSERT INTO AlarmSessions",                              // interrupted alarm ...
            "SELECT Phase FROM AlarmSessions",                        // ... recovered to Unknown
            "AlarmCommands WHERE SessionId",                          // ... with a disabled Stop command
            "service-worker.js", "service-worker-assets.js",          // the parity gate must find the workers ...
            "gzip -dc", "brotli --decompress --stdout", "cmp ",       // ... and compare raw, gzip and Brotli bytes
            ".Config.User", "'0:0'",                                  // startup as root
            ".HostConfig.ReadonlyRootfs", ".HostConfig.CapDrop",
        ];
        Assert.All(gates, gate => Assert.Contains(gate, harness, StringComparison.Ordinal));
        Assert.DoesNotContain("secrets", harness, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("8443", harness, StringComparison.Ordinal);
        Assert.DoesNotContain("--insecure", harness, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContainerHarnessParityGateCoversEveryCompressedAssetExceptTheDynamicShellFiles()
    {
        var wwwroot = CreateParityFixture();
        try
        {
            var result = await RunBashAsync(
                "Parity listing", TimeSpan.FromSeconds(30), Path.Combine(Package, HarnessPath), "--list-parity-assets", wwwroot);

            Assert.True(result.ExitCode == 0, $"Parity listing failed:\n{result.Output}\n{result.Error}");

            // index.html and manifest.webmanifest are rewritten per request by the server, so their stale precompressed
            // siblings are not comparable; every other asset with a sibling stays in the gate. An orphan sibling has no
            // raw file to compare with, and an asset with a single sibling is checked against that sibling.
            string[] expected =
            [
                "_content/MudBlazor/MudBlazor.min.css\tgz\tbr",
                "_framework/dotnet.native.abc123.wasm\tgz\tbr",
                "_framework/icudt_EFIGS.def456.dat\tgz",
                "service-worker-assets.js\tgz\tbr",
                "service-worker.js\tgz\tbr",
            ];
            Assert.Equal(expected, result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }
        finally
        {
            Directory.Delete(wwwroot, recursive: true);
        }
    }

    [Fact]
    public void ContainerHarnessNeverPublishesAPortOrUsesHostNetworking()
    {
        var harness = Read(HarnessPath);
        var statements = LogicalLines(harness)
            .Where(line => !line.TrimStart().StartsWith('#'))
            .Where(line => Regex.IsMatch(line, @"docker\s+(container\s+)?(run|create)\b"))
            .ToArray();

        Assert.NotEmpty(statements);
        foreach (var statement in statements)
        {
            // Only docker's own options count: everything after the image reference is the container's command line.
            var tokens = statement.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
            var image = Array.FindIndex(tokens, token => token.Trim('"') is "$image" or "${image}");
            var options = image < 0 ? tokens : tokens[..image];
            Assert.DoesNotContain(options, PublishesAPort);
            Assert.False(UsesHostNetwork(options), $"Host networking in: {statement}");
        }

        Assert.Contains("{{json .HostConfig.PortBindings}}", harness, StringComparison.Ordinal);
        Assert.Contains("{{.HostConfig.PublishAllPorts}}", harness, StringComparison.Ordinal);
        Assert.Contains("docker port", harness, StringComparison.Ordinal);
    }

    [Fact]
    public void ContainerHarnessBuildsTheProductionFaithfulHassioDoorWithBothPeers()
    {
        var harness = Read(HarnessPath);

        string[] fragments =
        [
            "172.30.32.0/23", "172.30.32.1", "172.30.32.2", "172.30.32.9", "dashboard-harness-",
            "X-Ingress-Path: /api/hassio_ingress/tokentoken", "X-Remote-User-Id:", "X-Remote-User-Name:",
            "X-Remote-User-Display-Name:", "X-Forwarded-Proto: https", "X-Forwarded-Host: ha.example.test",
            "<base href=\"/api/hassio_ingress/tokentoken/\" />", "<base href=\"/\" />", "<title>", "no-store", "text/html",
            "/index.html", "/api/v1/bootstrap", "/healthz", ".display.name", ".display.icon", ".identity.role",
            "Overwatch", "Porch Patrol", "Night Owl", "Security",
            "mdi:eye-circle", "mdi:doorbell-video", "mdi:owl", "mdi:shield-home",
        ];
        Assert.All(fragments, fragment => Assert.Contains(fragment, harness, StringComparison.Ordinal));
        Assert.Contains("docker network create", harness, StringComparison.Ordinal);
        Assert.Contains("--internal", harness, StringComparison.Ordinal);
        Assert.Contains("already in use", harness, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("unchanged", 0)]
    [InlineData("ports", 1)]
    [InlineData("ports-description", 1)]
    [InlineData("webui", 1)]
    [InlineData("map", 1)]
    [InlineData("ingress-off", 1)]
    [InlineData("wrong-ingress-port", 1)]
    [InlineData("host-network", 1)]
    public async Task ContainerHarnessManifestGateRejectsEveryOtherDoor(string mutation, int expectedExitCode)
    {
        var manifest = WriteMutatedManifest(mutation);
        try
        {
            var result = await RunBashAsync(
                "Manifest gate", TimeSpan.FromSeconds(30), Path.Combine(Package, HarnessPath), "--check-manifest", manifest);

            Assert.True(
                result.ExitCode == expectedExitCode,
                $"Manifest gate '{mutation}' exited {result.ExitCode}, expected {expectedExitCode}:\n{result.Output}\n{result.Error}");
        }
        finally
        {
            File.Delete(manifest);
        }
    }

    [Theory]
    [InlineData("deploy/home-assistant-app/rootfs/usr/local/bin/dashboard-entrypoint")]
    [InlineData("deploy/home-assistant-app/rootfs/usr/local/bin/dashboard-healthcheck")]
    [InlineData("deploy/home-assistant-app/scripts/build-image.sh")]
    [InlineData("deploy/home-assistant-app/scripts/container-acceptance.sh")]
    [InlineData("deploy/home-assistant-app/scripts/normalize-publish.sh")]
    [InlineData("tests/CameraSecurityDashboard.Package.Tests/VerifyEntrypointOptions.sh")]
    [InlineData("tests/CameraSecurityDashboard.Package.Tests/VerifyHealthcheck.sh")]
    [InlineData("tests/CameraSecurityDashboard.Package.Tests/VerifyRootfsPermissions.sh")]
    [InlineData("tests/CameraSecurityDashboard.Package.Tests/VerifyStartupPermissions.sh")]
    public async Task ShellScriptsParse(string relativePath)
    {
        var result = await RunBashAsync("bash -n", TimeSpan.FromSeconds(30), "-n", Path.Combine(Root, relativePath));

        Assert.True(result.ExitCode == 0, $"{relativePath} does not parse:\n{result.Error}");
    }

    [Fact]
    public void PublicSnapshotOmitsInternalOperationsVerificationAndArchitectureNotes()
    {
        foreach (var relative in new[]
        {
            "docs/operations",
            "docs/architecture",
            "docs/verification",
            "docs/compatibility",
        })
        {
            Assert.False(Directory.Exists(Path.Combine(Root, relative)), relative);
        }

        var readme = File.ReadAllText(Path.Combine(Root, "README.md"));
        Assert.Contains("Status: experimental", readme, StringComparison.Ordinal);
        Assert.Contains("not ready for general use", readme, StringComparison.Ordinal);
        Assert.Contains("https://github.com/MudXtra/Overwatch", readme, StringComparison.Ordinal);
        Assert.DoesNotContain("No supported Home Assistant add-on installation", readme, StringComparison.Ordinal);
    }

    private static string Read(string relativePath) => File.ReadAllText(Path.Combine(Package, relativePath));

    /// <summary>Reads a file from the root add-on directory (the canonical discoverable manifest set).</summary>
    private static string ReadAddon(string relativePath) => File.ReadAllText(Path.Combine(Addon, relativePath));

    private static string OptionsJsonWith(string? auditRetentionJson, string? storageFloorJson)
    {
        var members = new List<string> { "\"display_name\":\"Overwatch\"" };
        if (auditRetentionJson is not null)
        {
            members.Add($"\"audit_retention_days\":{auditRetentionJson}");
        }

        if (storageFloorJson is not null)
        {
            members.Add($"\"storage_floor_bytes\":{storageFloorJson}");
        }

        members.Add("\"allow_ring_commands\":false");
        members.AddRange(RingOptions.Select(option => $"\"{option}\":\"\""));
        return "{" + string.Join(',', members) + "}";
    }

    private static string OptionsJson(string? displayNameJson)
    {
        var members = new List<string>();
        if (displayNameJson is not null)
        {
            members.Add($"\"display_name\":{displayNameJson}");
        }

        members.Add("\"audit_retention_days\":90");
        members.Add("\"storage_floor_bytes\":1073741824");
        members.Add("\"allow_ring_commands\":false");
        members.AddRange(RingOptions.Select(option => $"\"{option}\":\"\""));
        return "{" + string.Join(',', members) + "}";
    }

    private static string WriteMutatedManifest(string mutation)
    {
        var manifest = ReadAddon("config.yaml");
        var mutated = mutation switch
        {
            "unchanged" => manifest,
            "ports" => manifest + "ports:\n  8099/tcp: 18099\n",
            "ports-description" => manifest + "ports_description:\n  8099/tcp: Dashboard\n",
            "webui" => manifest + "webui: \"http://[HOST]:[PORT:8099]/\"\n",
            "map" => manifest + "map:\n  - data:rw\n",
            "ingress-off" => manifest.Replace("ingress: true", "ingress: false", StringComparison.Ordinal),
            "wrong-ingress-port" => manifest.Replace("ingress_port: 8099", "ingress_port: 8098", StringComparison.Ordinal),
            "host-network" => manifest.Replace("host_network: false", "host_network: true", StringComparison.Ordinal),
            _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, "Unknown manifest mutation."),
        };
        Assert.True(mutation == "unchanged" || mutated != manifest, $"Mutation '{mutation}' did not change the manifest.");
        var path = Path.Combine(Path.GetTempPath(), $"csd-manifest-gate-{Guid.NewGuid():N}.yaml");
        File.WriteAllText(path, mutated);
        return path;
    }

    /// <summary>A published web root in miniature: the dynamic shell files, assets with both or one sibling, and an orphan.</summary>
    private static string CreateParityFixture()
    {
        var wwwroot = Path.Combine(Path.GetTempPath(), $"csd-parity-fixture-{Guid.NewGuid():N}");
        string[] files =
        [
            "index.html", "index.html.br", "index.html.gz",
            "manifest.webmanifest", "manifest.webmanifest.br", "manifest.webmanifest.gz",
            "service-worker.js", "service-worker.js.br", "service-worker.js.gz",
            "service-worker-assets.js", "service-worker-assets.js.br", "service-worker-assets.js.gz",
            "_framework/dotnet.native.abc123.wasm", "_framework/dotnet.native.abc123.wasm.br", "_framework/dotnet.native.abc123.wasm.gz",
            "_framework/icudt_EFIGS.def456.dat", "_framework/icudt_EFIGS.def456.dat.gz",
            "_content/MudBlazor/MudBlazor.min.css", "_content/MudBlazor/MudBlazor.min.css.br", "_content/MudBlazor/MudBlazor.min.css.gz",
            "css/app.css",
            "orphan.js.br",
        ];
        foreach (var file in files)
        {
            var path = Path.Combine(wwwroot, file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, file);
        }

        return wwwroot;
    }

    private static async Task<ScriptResult> RunBashAsync(string description, TimeSpan timeout, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo("bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException($"{description} could not be started.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var cancellation = new CancellationTokenSource(timeout);
        try
        {
            await process.WaitForExitAsync(cancellation.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException($"{description} timed out after {timeout}.");
        }

        // A descendant that outlives the script (for example an MSBuild node) and inherited its output keeps the pipe open;
        // fail with a diagnosis instead of waiting for it to idle out.
        try
        {
            await Task.WhenAll(output, error).WaitAsync(OutputDrainGrace);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"{description} exited, but a descendant process still holds its output open.");
        }

        return new ScriptResult(process.ExitCode, await output, await error);
    }

    /// <summary>Joins shell line continuations so that one multi-line command is one statement.</summary>
    private static List<string> LogicalLines(string script) =>
        Regex.Replace(script, @"\\\r?\n\s*", " ").Split('\n').ToList();

    /// <summary>True for every way a <c>docker run</c>/<c>create</c> token publishes a container port to the host.</summary>
    private static bool PublishesAPort(string token) =>
        token is "-P" or "-p" or "--publish" or "--publish-all"
        || token.StartsWith("--publish", StringComparison.Ordinal)
        || (token.StartsWith("-p", StringComparison.Ordinal) && !token.StartsWith("--", StringComparison.Ordinal))
        || (Regex.IsMatch(token, "^-[A-Za-z]{2,}$") && token.Contains('p', StringComparison.OrdinalIgnoreCase));

    private static bool UsesHostNetwork(string[] tokens)
    {
        for (var index = 0; index < tokens.Length; index++)
        {
            var token = tokens[index].Trim('"', '\'');
            if (token is "--network=host" or "--net=host")
            {
                return true;
            }

            if (token is "--network" or "--net" && index + 1 < tokens.Length
                && string.Equals(tokens[index + 1].Trim('"', '\''), "host", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string WithoutComments(string yaml) =>
        string.Join('\n', yaml.Split('\n').Where(line => !line.TrimStart().StartsWith('#')));

    private static string TopLevelValue(List<KeyValuePair<string, string>> entries, string key) =>
        entries.Single(entry => string.Equals(entry.Key, key, StringComparison.Ordinal)).Value;

    /// <summary>
    /// Reads the flat Home Assistant YAML used by the package: top-level keys, or the two-space-indented keys under
    /// <paramref name="section"/>. Comments are skipped and a double-quoted scalar is returned without its quotes.
    /// </summary>
    private static List<KeyValuePair<string, string>> YamlEntries(string yaml, string? section = null)
    {
        var entries = new List<KeyValuePair<string, string>>();
        var inSection = false;
        foreach (var line in yaml.Split('\n').Select(candidate => candidate.TrimEnd('\r')))
        {
            var content = line.TrimStart();
            var separator = content.IndexOf(':', StringComparison.Ordinal);
            if (content.Length == 0 || content[0] == '#' || content[0] == '-' || separator <= 0)
            {
                continue;
            }

            var indent = line.Length - content.Length;
            var key = content[..separator].Trim();
            var value = content[(separator + 1)..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value[1..^1];
            }

            if (section is null)
            {
                if (indent == 0)
                {
                    entries.Add(new(key, value));
                }
            }
            else if (indent == 0)
            {
                inSection = string.Equals(key, section, StringComparison.Ordinal);
            }
            else if (inSection && indent == 2)
            {
                entries.Add(new(key, value));
            }
        }

        return entries;
    }

    private static int RunGit(params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = Root,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        }) ?? throw new InvalidOperationException("git could not be started.");
        process.WaitForExit();
        return process.ExitCode;
    }

    private static string FindRepositoryRoot()
    {
        var current = new DirectoryInfo(AppContext.BaseDirectory);
        while (current is not null && !File.Exists(Path.Combine(current.FullName, "CameraSecurityDashboard.slnx")))
        {
            current = current.Parent;
        }

        return current?.FullName ?? throw new DirectoryNotFoundException("Repository root not found.");
    }

    private sealed record ScriptResult(int ExitCode, string Output, string Error);
}
