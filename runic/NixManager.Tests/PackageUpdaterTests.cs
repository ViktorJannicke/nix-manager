using System.Text.Json;
using System.Text.Json.Nodes;
using NixManager.Domain;
using NixManager.Execution;
using NixManager.Operations;
using NixManager.Updates;

namespace NixManager.Tests;

internal sealed class ReleaseNetwork(Func<string, string> answer, Func<string, bool, NetworkResponse>? get = null) : INetwork
{
    public List<string> Urls { get; } = [];

    public Task<string> TextAsync(string url, CancellationToken cancellationToken)
    {
        lock (Urls) Urls.Add(url);
        return Task.FromResult(answer(url));
    }

    public Task<NetworkResponse> GetAsync(string url, bool followRedirects, CancellationToken cancellationToken)
    {
        lock (Urls) Urls.Add(url);
        return get is not null
            ? Task.FromResult(get(url, followRedirects))
            : throw new NotSupportedException(url);
    }
}

/// <summary>The package pin updaters with a fake network and runner.</summary>
public sealed class PackageUpdaterTests : IDisposable
{
    private static readonly string Hash = "sha256-" + new string('B', 43) + "=";
    private static readonly string Rev = new('a', 40);
    private readonly List<string> _directories = [];

    public void Dispose()
    {
        foreach (var directory in _directories) Directory.Delete(directory, recursive: true);
    }

    private sealed record Options
    {
        public string? Fail { get; init; }
        public string? Current { get; init; }
        public string? Locked { get; init; }
        public string? PinRev { get; init; }
        public bool Force { get; init; }
        public bool DryRun { get; init; }
        public bool ConcurrentEdit { get; init; }
        public bool ConcurrentDesktopHashesEdit { get; init; }
        public string? Channel { get; init; }
        /// <summary>The channel the request moves the pin to.</summary>
        public string? Switch { get; init; }
        public IReadOnlyList<string>? Blocked { get; init; }
        public IReadOnlyList<(string Key, string Id)> MissingCargoGit { get; init; } = [];
        public bool SupportsExtraCargoGit { get; init; } = true;
        public bool SupportsDesktopCargoHash { get; init; } = true;
        public bool HasCargoVendor { get; init; }
        public string? DesktopHashes { get; init; }
    }

    private sealed record Harness(Config Config, string Before, string PinFile, List<Command> Calls, List<string> Log, Func<Task> Run);

    private static string Release(string url) =>
        url.EndsWith("/antigravity-cli/latest", StringComparison.Ordinal) ? "0.0.38\n"
        : url.EndsWith("/antigravity-cli/0.0.38/manifest.json", StringComparison.Ordinal)
            ? """{"version":"0.0.38","platforms":{"linux-x64":{"url":"https://storage.googleapis.com/antigravity-public/antigravity-cli/0.0.38-1234/linux-x64/cli_linux_x64.tar.gz","sha512":"00"}}}"""
        : url.EndsWith("/latest-x64-linux.yml", StringComparison.Ordinal)
            ? "version: 0.0.38\nfiles:\n  - url: https://storage.googleapis.com/antigravity-public/antigravity-hub/0.0.38-1234/linux-x64/Antigravity.AppImage\n    sha512: AA==\n    size: 1\npath: x\n"
        : url.Contains("releases/latest", StringComparison.Ordinal) ? """{"tag_name":"v0.0.38"}"""
        : url.Contains("registry.npmjs.org", StringComparison.Ordinal) ? """{"latest":"0.0.38","dev":"0.0.0-dev-21430"}"""
        : url.Contains("releases?per_page", StringComparison.Ordinal)
            ? JsonSerializer.Serialize(new object[]
            {
                new { tag_name = "v0.0.39-nightly.20261013.12" },
                new { tag_name = "v0.0.39-nightly.20261013.9" },
                new { tag_name = "v0.0.40-nightly.20261014.1", draft = true },
                new { tag_name = "v0.0.39-preview.1" },
                new { tag_name = "v0.0.38" },
            })
        : url.Contains("commits/nixos-unstable", StringComparison.Ordinal) ? $$"""{"sha":"{{Rev}}"}"""
        : "version = \"0.0.38\";\n";

    private Harness Create(string name, Options? options = null, Config? hosts = null)
    {
        options ??= new Options();
        var flake = TestConfig.TemporaryFlake();
        _directories.Add(flake);
        var config = (hosts ?? TestConfig.Create(flake)) with { Flake = flake };
        var directory = Path.Combine(flake, "pkgs", name);
        Directory.CreateDirectory(directory);
        var pinFile = Path.Combine(directory, "source.json");
        var desktopHashesFile = Path.Combine(directory, "desktop-hashes.json");
        var pin = new JsonObject { ["version"] = options.Current ?? "0.0.34" };
        if (options.Channel is not null) pin["channel"] = options.Channel;
        pin["nixpkgsRev"] = options.PinRev ?? Rev;
        File.WriteAllText(pinFile, pin.ToJsonString());
        if (options.DesktopHashes is not null) File.WriteAllText(desktopHashesFile, options.DesktopHashes);
        File.WriteAllText(Path.Combine(directory, "package.nix"), "{}");
        var before = File.ReadAllText(pinFile);
        var calls = new List<Command>();
        var log = new List<string>();
        Task<CommandResult> Run(Command c)
        {
            calls.Add(c);
            var args = string.Join(' ', c.Argv);
            string stdout = "", stderr = "";
            var code = 0;
            if (args.Contains("nixpkgs.outPath", StringComparison.Ordinal)) stdout = flake;
            else if (args.Contains("nixpkgs.rev", StringComparison.Ordinal)) stdout = Rev;
            else if (args.Contains("pkgs.${builtins.getEnv", StringComparison.Ordinal)) stdout = options.Locked ?? "0.0.34";
            else if (c.Argv[^1] == PackageUpdater.OpenCodeCargoGitExpression)
                stdout = JsonSerializer.Serialize(new
                {
                    supportsExtraCargoGit = options.SupportsExtraCargoGit,
                    supportsDesktopCargoHash = options.SupportsDesktopCargoHash,
                    hasCargoVendor = options.HasCargoVendor,
                    missing = options.MissingCargoGit.Select(entry => new { key = entry.Key, id = entry.Id }),
                });
            else if (c.Argv[0] == "diff") stdout = "recipe comparison";
            else if (c.Argv[0] == "nix-prefetch-url") stdout = "rawhash";
            else if (c.Argv[1] == "hash") stdout = Hash;
            else if (args.EndsWith(".drvPath", StringComparison.Ordinal)) stdout = "/nix/store/expected.drv";
            else if (args.EndsWith(".src.url", StringComparison.Ordinal)) stdout = $"https://example.invalid/{c.Env!["NIX_MANAGER_SYSTEM"]}.tar.gz\n";
            else if (c.Argv[1] == "build" && c.AllowFailure == true)
            {
                if (options.Fail == "hash") throw new ManagerException(DisplayText.Plain("Hash discovery failed"));
                stderr = $"hash mismatch in fixed-output derivation '/nix/store/expected.drv':\n  got: {Hash}";
                code = 1;
            }
            else if (c.Argv[1] == "build")
            {
                if (options.Fail == "build") throw new ManagerException(DisplayText.Plain("Build failed"));
                if (options.ConcurrentEdit) File.WriteAllText(pinFile, "a concurrent edit");
                if (options.ConcurrentDesktopHashesEdit) File.WriteAllText(desktopHashesFile, "{\"concurrent\":\"edit\"}\n");
            }
            else throw new InvalidOperationException($"Unhandled fixture command: {args}");
            return Task.FromResult(new CommandResult(code, stdout, stderr));
        }
        var network = new ReleaseNetwork(
            url => options.Fail == "network" ? throw new ManagerException(DisplayText.Plain("Network failed")) : Release(url),
            (url, followRedirects) =>
            {
                if (options.Fail == "network") throw new ManagerException(DisplayText.Plain("Network failed"));
                if (followRedirects) throw new InvalidOperationException($"Expected followRedirects=false for {url}");
                return new NetworkResponse(302, "Found", null, [], "https://github.com/ariana-dot-dev/agent-server/releases/download/boat-cli-v0.0.38/boat-linux-x64");
            });
        var packages = options.Blocked is null
            ? null
            : PackageUpdater.Packages.ToDictionary(pair => pair.Key, pair => pair.Value with { BlockedVersions = options.Blocked });
        var updater = new PackageUpdater(network, packages);
        var request = Request.Create() with { Action = $"{name}-update", Host = "test", DryRun = options.DryRun, Force = options.Force, Channel = options.Switch };
        return new Harness(config, before, pinFile, calls, log,
            () => updater.UpdateAsync(config, request, Run, log.Add, CancellationToken.None));
    }

    private static bool Built(Harness h) => h.Calls.Any(c => c.Argv.Count > 1 && c.Argv[1] == "build");

    private static JsonNode Pin(Harness h) => JsonNode.Parse(File.ReadAllText(h.PinFile))!;

    public static IEnumerable<string> Names() => ["t3code", "opencode", "pince", "antigravity-cli", "antigravity-hub", "boat"];

    /// <summary>The packages whose pins hold no dependency hashes to discover.</summary>
    private static bool Prebuilt(string name) => PackageUpdater.Packages[name].Recipes.Count == 0;

    [Test]
    public async Task The_nightly_channel_follows_the_newest_published_nightly()
    {
        var h = Create("t3code", new Options { Current = "0.0.38-nightly.20261001.1", Channel = "nightly" });
        await h.Run();
        await Assert.That(Pin(h)["version"]!.GetValue<string>()).IsEqualTo("0.0.39-nightly.20261013.12");
        await Assert.That(Pin(h)["channel"]!.GetValue<string>()).IsEqualTo("nightly");
        var stable = Create("t3code", new Options { Current = "0.0.38-nightly.20261001.1" });
        await stable.Run();
        await Assert.That(Pin(stable)["version"]!.GetValue<string>()).IsEqualTo("0.0.38");
        var caughtUp = Create("t3code", new Options { Current = "0.0.39-nightly.20261013.12", Channel = "nightly", Locked = "0.0.39" });
        await caughtUp.Run();
        await Assert.That(Built(caughtUp)).IsFalse();
    }

    [Test]
    public async Task Moving_to_another_channel_pins_its_newest_release_when_it_is_newer()
    {
        var stable = Create("t3code", new Options { Current = "0.0.37-nightly.20261001.1", Channel = "nightly", Switch = "stable" });
        await stable.Run();
        await Assert.That(Pin(stable)["version"]!.GetValue<string>()).IsEqualTo("0.0.38");
        await Assert.That(Pin(stable)["channel"]!.GetValue<string>()).IsEqualTo("stable");
        await Assert.That(Built(stable)).IsTrue();
        var nightly = Create("t3code", new Options { Current = "0.0.38", Switch = "nightly" });
        await nightly.Run();
        await Assert.That(Pin(nightly)["version"]!.GetValue<string>()).IsEqualTo("0.0.39-nightly.20261013.12");
        await Assert.That(Pin(nightly)["channel"]!.GetValue<string>()).IsEqualTo("nightly");
        // Asking for the channel the pin follows is an ordinary update.
        var same = Create("t3code", new Options { Current = "0.0.38", Switch = "stable" });
        await same.Run();
        await Assert.That(File.ReadAllText(same.PinFile)).IsEqualTo(same.Before);
        await Assert.That(same.Log[^1]).IsEqualTo("t3code is current. Use --force to recalculate hashes.");
    }

    [Test]
    public async Task Moving_to_stable_keeps_a_newer_nightly_and_records_only_the_channel()
    {
        var h = Create("t3code", new Options { Current = "0.0.39-nightly.20261013.12", Channel = "nightly", Switch = "stable" });
        await h.Run();
        await Assert.That(h.Calls).IsEmpty();
        await Assert.That(File.ReadAllText(h.PinFile)).IsEqualTo(
            $"{{\n  \"version\": \"0.0.39-nightly.20261013.12\",\n  \"channel\": \"stable\",\n  \"nixpkgsRev\": \"{Rev}\"\n}}\n");
        await Assert.That(h.Log[^1]).IsEqualTo("t3code now follows stable releases; 0.0.39-nightly.20261013.12 stays until a stable release is newer.");
        var dryRun = Create("t3code", new Options { Current = "0.0.39-nightly.20261013.12", Channel = "nightly", Switch = "stable", DryRun = true });
        await dryRun.Run();
        await Assert.That(File.ReadAllText(dryRun.PinFile)).IsEqualTo(dryRun.Before);
        await Assert.That(dryRun.Log[^1]).StartsWith("Would record the stable channel in ");
        // nixpkgs' own package already has the newest stable release: nothing to build, only the channel changes.
        var caughtUp = Create("t3code", new Options { Current = "0.0.37-nightly.20261001.1", Channel = "nightly", Switch = "stable", Locked = "0.0.38" });
        await caughtUp.Run();
        await Assert.That(Built(caughtUp)).IsFalse();
        await Assert.That(Pin(caughtUp)["version"]!.GetValue<string>()).IsEqualTo("0.0.37-nightly.20261001.1");
        await Assert.That(Pin(caughtUp)["channel"]!.GetValue<string>()).IsEqualTo("stable");
    }

    [Test]
    [Arguments("opencode")]
    [Arguments("pince")]
    public async Task Packages_without_nightlies_refuse_the_nightly_channel(string name)
    {
        var h = Create(name, new Options { Switch = "nightly" });
        await Assert.That(h.Run).Throws<ManagerException>().WithMessage($"{name} publishes no nightly releases.");
        await Assert.That(File.ReadAllText(h.PinFile)).IsEqualTo(h.Before);
    }

    [Test]
    public async Task Hash_discovery_matches_the_exact_derivation()
    {
        var log = $"hash mismatch in fixed-output derivation '/nix/store/other.drv':\n got: sha256-{new string('A', 43)}=\nhash mismatch in fixed-output derivation '/nix/store/expected.drv':\n got: {Hash}";
        await Assert.That(PackageUpdater.ExtractHash(log, "/nix/store/expected.drv", 1)).IsEqualTo(Hash);
        await Assert.That(PackageUpdater.ExtractHash("\u001b[31m" + log + "\u001b[0m", "/nix/store/expected.drv", 1)).IsEqualTo(Hash);
        // Content-addressed inputs make Nix report the resolved derivation, with another hash but the same name.
        const string evaluated = "/nix/store/xabj5w6pklyh9w32mn8b83aick4ljq6k-t3code-unwrapped-pnpm-deps.drv";
        var resolved = $"hash mismatch in fixed-output derivation '/nix/store/izdl1p5v4pdwjyn1mys7fjdjizb1hskr-t3code-unwrapped-pnpm-deps.drv':\n  specified: sha256-{new string('A', 43)}=\n     got:    {Hash}\nerror: build of resolved derivation '/nix/store/izdl1p5v4pdwjyn1mys7fjdjizb1hskr-t3code-unwrapped-pnpm-deps.drv' failed";
        await Assert.That(PackageUpdater.ExtractHash(resolved, evaluated, 1)).IsEqualTo(Hash);
        await Assert.That(() => PackageUpdater.ExtractHash(resolved.Replace("t3code-unwrapped-pnpm-deps", "other-deps", StringComparison.Ordinal), evaluated, 1))
            .Throws<ManagerException>();
        foreach (var output in new[]
                 {
                     "network failed",
                     $"got: {Hash}",
                     $"hash mismatch in fixed-output derivation '/nix/store/other.drv':\n got: {Hash}",
                     "hash mismatch in fixed-output derivation '/nix/store/expected.drv':\n got: invalid",
                 })
            await Assert.That(() => PackageUpdater.ExtractHash(output, "/nix/store/expected.drv", 1)).Throws<ManagerException>()
                .WithMessage("Could not extract the hash for /nix/store/expected.drv. See the operation log.");
        await Assert.That(() => PackageUpdater.ExtractHash(log, "/nix/store/expected.drv", 0)).Throws<ManagerException>()
            .WithMessage("Expected a fake-hash build failure, but the build succeeded.");
    }

    [Test]
    [MethodDataSource(nameof(Names))]
    public async Task A_dry_run_keeps_the_pin_and_never_fetches_archives_or_builds(string name)
    {
        var h = Create(name, new Options { DryRun = true });
        await h.Run();
        await Assert.That(File.ReadAllText(h.PinFile)).IsEqualTo(h.Before);
        await Assert.That(h.Calls.Any(c => c.Argv[0] == "nix-prefetch-url") || Built(h)).IsFalse();
        await Assert.That(h.Log[^1]).IsEqualTo($"Would fetch, hash and build {name} 0.0.38 from stable releases, then atomically save {h.PinFile}.");
        await Assert.That(h.Log[0]).IsEqualTo($"{name}: local pin 0.0.34 | stable release 0.0.38");
    }

    [Test]
    [MethodDataSource(nameof(Names))]
    public async Task A_failure_leaves_the_pin_intact(string name)
    {
        foreach (var fail in Prebuilt(name) ? new[] { "network", "build" } : ["network", "build", "hash"])
        {
            var h = Create(name, new Options { Fail = fail });
            await Assert.That(h.Run).Throws<ManagerException>();
            await Assert.That(File.ReadAllText(h.PinFile)).IsEqualTo(h.Before);
        }
    }

    [Test]
    [MethodDataSource(nameof(Names))]
    public async Task The_validated_build_precedes_the_atomic_pin_replacement(string name)
    {
        var h = Create(name);
        await h.Run();
        var pin = Pin(h);
        await Assert.That(pin["version"]!.GetValue<string>()).IsEqualTo("0.0.38");
        await Assert.That(h.Calls[^1].Argv[1]).IsEqualTo("build");
        await Assert.That(h.Calls[^1].Label.English).IsEqualTo($"Build {name} 0.0.38 before saving pin");
        var hash = name == "t3code" ? pin["cargoHash"] : name == "opencode" ? pin["nodeHash"] : name == "pince" ? pin["hash"] : pin["hashes"]!["x86_64-linux"];
        await Assert.That(hash!.GetValue<string>()).IsEqualTo(Hash);
        if (!Prebuilt(name)) await Assert.That(pin["nixpkgsRev"]!.GetValue<string>()).IsEqualTo(Rev);
        // Written as JSON.stringify(value, null, 2), members in the recorded order.
        string[] members = name switch
        {
            "t3code" => ["version", "srcHash", "nixpkgsRev", "pnpmHash", "cargoHash"],
            "opencode" => ["version", "srcHash", "nixpkgsRev", "nodeHash"],
            "pince" => ["version", "hash"],
            "boat" => ["version", "hashes"],
            _ => ["version", "buildId", "hashes"],
        };
        await Assert.That(pin.AsObject().Select(p => p.Key).ToArray()).IsEquivalentTo(members, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(File.ReadAllText(h.PinFile)).IsEqualTo(Nix.JsJson.Indented(pin) + "\n");
        await Assert.That(h.Log[^1]).IsEqualTo($"Updated {h.PinFile}. Apply with nix-manager home switch.");
        // The candidate expression reads the pin under test from the temporary workspace, removed afterwards.
        var env = h.Calls[^1].Env!;
        await Assert.That(env["NIX_MANAGER_HOME_FLAKE"]).IsEqualTo($"path:{h.Config.Flake}");
        await Assert.That(env["NIX_MANAGER_SYSTEM"]).IsEqualTo("x86_64-linux");
        await Assert.That(File.Exists(env["NIX_MANAGER_PACKAGE_PIN"])).IsFalse();
        await Assert.That(h.Calls[^1].Argv[^1]).IsEqualTo(name == "pince" ? PackageUpdater.PinceExpression : PackageUpdater.CandidateExpression);
    }

    [Test]
    [MethodDataSource(nameof(Names))]
    public async Task Current_pins_are_skipped_unless_forced(string name)
    {
        foreach (var force in new[] { false, true })
        {
            var h = Create(name, new Options { Current = "0.0.38", Force = force });
            await h.Run();
            await Assert.That(Built(h)).IsEqualTo(force);
            if (!force)
                await Assert.That(h.Log[^1]).IsEqualTo(name == "pince" ? "PINCE is current." : $"{name} is current. Use --force to recalculate hashes.");
        }
    }

    [Test]
    [MethodDataSource(nameof(Names))]
    public async Task Forced_downgrades_and_concurrent_pin_edits_are_refused(string name)
    {
        var h = Create(name, new Options { Current = "0.0.39", Force = true });
        await Assert.That(h.Run).Throws<ManagerException>().WithMessage($"Refusing a {name} downgrade.");
        await Assert.That(File.ReadAllText(h.PinFile)).IsEqualTo(h.Before);
        var edited = Create(name, new Options { ConcurrentEdit = true });
        await Assert.That(edited.Run).Throws<ManagerException>()
            .WithMessage("Save validated pin: Pin changed during the build; refusing to overwrite it. Retry with the new pin.");
        await Assert.That(File.ReadAllText(edited.PinFile)).IsEqualTo("a concurrent edit");
        await Assert.That(Directory.GetFiles(Path.GetDirectoryName(edited.PinFile)!, "*.tmp")).IsEmpty();
    }

    [Test]
    [MethodDataSource(nameof(Names))]
    public async Task A_blocked_release_is_refused(string name)
    {
        var h = Create(name, new Options { Blocked = ["0.0.38"] });
        await Assert.That(h.Run).Throws<ManagerException>().WithMessage($"{name} 0.0.38 is blocked because of a known upstream regression.");
        await Assert.That(h.Calls).IsEmpty();
    }

    [Test]
    [Arguments("t3code")]
    [Arguments("opencode")]
    public async Task A_changed_nixpkgs_revision_rebuilds_and_caught_up_nixpkgs_skips(string name)
    {
        var changed = Create(name, new Options { Current = "0.0.38", PinRev = new string('b', 40) });
        await changed.Run();
        await Assert.That(Built(changed)).IsTrue();
        foreach (var locked in new[] { "0.0.38", "0.0.39" })
        {
            var h = Create(name, new Options { Locked = locked });
            await h.Run();
            await Assert.That(Built(h)).IsFalse();
        }
    }

    [Test]
    public async Task The_t3code_candidate_compares_its_three_recipes_and_discovers_both_dependency_hashes()
    {
        var h = Create("t3code");
        await h.Run();
        await Assert.That(h.Calls.Where(c => c.Argv[0] == "diff").Select(c => c.Label.English).ToArray()).IsEquivalentTo(
            new[] { "package.nix", "unwrapped.nix", "resource-monitor.nix" }.Select(recipe => $"Compare {recipe} against nixos-unstable {Rev}").ToArray(),
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(h.Calls.Where(c => c.AllowFailure == true && c.Argv[1] == "build").Select(c => c.Argv[^1]).ToArray()).IsEquivalentTo(
            new[] { $"({PackageUpdater.CandidateExpression}).unwrapped.pnpmDeps", $"({PackageUpdater.CandidateExpression}).resourceMonitor.cargoDeps.vendorStaging" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(h.Log).Contains($"Locked nixpkgs 0.0.34 | nixos-unstable 0.0.38. Candidate uses the locked recipe.");
        await Assert.That(h.Calls.Single(c => c.Argv[0] == "nix-prefetch-url").Argv).Contains("--unpack");
    }

    [Test]
    public async Task OpenCode_discovers_its_node_modules_hash_and_PINCE_fetches_the_AppImage_without_recipes()
    {
        var opencode = Create("opencode");
        await opencode.Run();
        var opencodeHash = opencode.Calls.Single(c => c.AllowFailure == true && c.Argv[1] == "build");
        await Assert.That(opencodeHash.Label.English)
            .IsEqualTo("Compute OpenCode node_modules hash (may take several minutes)");
        await Assert.That(opencodeHash.Argv[^1])
            .IsEqualTo($"let d = {PackageUpdater.CandidateExpression}; in if d ? bunDeps then d.bunDeps else d.node_modules");
        var pince = Create("pince");
        await pince.Run();
        await Assert.That(pince.Calls.Any(c => c.Argv[0] == "diff" || c.Label.English == "Inspect locked nixpkgs")).IsFalse();
        var fetch = pince.Calls.Single(c => c.Argv[0] == "nix-prefetch-url").Argv;
        await Assert.That(fetch).DoesNotContain("--unpack");
        await Assert.That(fetch[^1]).IsEqualTo("https://github.com/korcankaraokcu/PINCE/releases/download/v0.0.38/PINCE-x86_64.AppImage");
    }

    [Test]
    public async Task OpenCode_discovers_missing_desktop_cargo_git_hashes_and_saves_them_sorted()
    {
        const string oldId = "https://github.com/anomalyco/psychoscript#8e22e3f360341c831c7483b6fa3589da310fd180";
        const string newId = "https://github.com/anomalyco/rune#591bc516d500b169855c176a50eab40f38c11dec";
        const string oldHash = "sha256-uTNGxrulqKNyjryYfWK0Aqg3l8W+ufcFyt++iOaTYrM=";
        var existing = $$"""
            {
              "{{oldId}}": "{{oldHash}}"
            }
            """;
        var h = Create("opencode", new Options
        {
            DesktopHashes = existing,
            MissingCargoGit = [("1", newId)],
        });
        await h.Run();

        var desktopHashesFile = Path.Combine(Path.GetDirectoryName(h.PinFile)!, "desktop-hashes.json");
        var saved = JsonNode.Parse(File.ReadAllText(desktopHashesFile))!.AsObject();
        await Assert.That(saved.Select(pair => pair.Key).ToArray())
            .IsEquivalentTo(new[] { oldId, newId }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(saved[oldId]!.GetValue<string>()).IsEqualTo(oldHash);
        await Assert.That(saved[newId]!.GetValue<string>()).IsEqualTo(Hash);
        await Assert.That(File.ReadAllText(desktopHashesFile)).IsEqualTo(Nix.JsJson.Indented(saved) + "\n");

        var discoveryBuilds = h.Calls.Where(c => c.AllowFailure == true && c.Argv[1] == "build").ToList();
        await Assert.That(discoveryBuilds.Select(c => c.Argv[^1]).ToArray()).IsEquivalentTo(
            new[]
            {
                $"let d = {PackageUpdater.CandidateExpression}; in if d ? bunDeps then d.bunDeps else d.node_modules",
                $"({PackageUpdater.CandidateExpression}).passthru.updaters.cargoGit.\"1\"",
            }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var finalBuild = h.Calls[^1];
        await Assert.That(finalBuild.Env!.ContainsKey("NIX_MANAGER_OPENCODE_CARGO_GIT")).IsTrue();
        await Assert.That(File.Exists(finalBuild.Env["NIX_MANAGER_OPENCODE_CARGO_GIT"])).IsFalse();
        await Assert.That(h.Log).Contains($"Updated {desktopHashesFile}.");
    }

    [Test]
    public async Task OpenCode_creates_desktop_hashes_when_absent_and_guards_missing_override_and_concurrent_edits()
    {
        const string newId = "https://github.com/anomalyco/rune#591bc516d500b169855c176a50eab40f38c11dec";
        var created = Create("opencode", new Options { MissingCargoGit = [("1", newId)] });
        await created.Run();
        var createdFile = Path.Combine(Path.GetDirectoryName(created.PinFile)!, "desktop-hashes.json");
        await Assert.That(JsonNode.Parse(File.ReadAllText(createdFile))![newId]!.GetValue<string>()).IsEqualTo(Hash);

        var unsupported = Create("opencode", new Options { MissingCargoGit = [("1", newId)], SupportsExtraCargoGit = false });
        await Assert.That(unsupported.Run).Throws<ManagerException>()
            .WithMessage($"OpenCode desktop needs discovered git dependency hashes ({newId}), but opencode-desktop in this flake does not accept extraCargoGit.");
        await Assert.That(File.ReadAllText(unsupported.PinFile)).IsEqualTo(unsupported.Before);

        var concurrent = Create("opencode", new Options
        {
            DesktopHashes = "{}\n",
            MissingCargoGit = [("1", newId)],
            ConcurrentDesktopHashesEdit = true,
        });
        await Assert.That(concurrent.Run).Throws<ManagerException>()
            .WithMessage("Save OpenCode desktop git dependency hashes: OpenCode desktop git dependency hashes changed during the build; refusing to overwrite them. Retry the update.");
        var concurrentFile = Path.Combine(Path.GetDirectoryName(concurrent.PinFile)!, "desktop-hashes.json");
        await Assert.That(File.ReadAllText(concurrentFile)).IsEqualTo("{\"concurrent\":\"edit\"}\n");
        await Assert.That(File.ReadAllText(concurrent.PinFile)).IsEqualTo(concurrent.Before);

        var failedBuild = Create("opencode", new Options
        {
            DesktopHashes = "{}\n",
            MissingCargoGit = [("1", newId)],
            Fail = "build",
        });
        await Assert.That(failedBuild.Run).Throws<ManagerException>();
        await Assert.That(File.ReadAllText(Path.Combine(Path.GetDirectoryName(failedBuild.PinFile)!, "desktop-hashes.json"))).IsEqualTo("{}\n");
        await Assert.That(File.ReadAllText(failedBuild.PinFile)).IsEqualTo(failedBuild.Before);
    }

    [Test]
    public async Task OpenCode_discovers_desktop_cargo_vendor_hash_when_nixpkgs_uses_fetchCargoVendor()
    {
        var h = Create("opencode", new Options { HasCargoVendor = true });
        await h.Run();

        var pin = Pin(h);
        await Assert.That(pin.AsObject().Select(p => p.Key).ToArray()).IsEquivalentTo(
            new[] { "version", "srcHash", "nixpkgsRev", "nodeHash", "desktopCargoHash" },
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(pin["desktopCargoHash"]!.GetValue<string>()).IsEqualTo(Hash);
        await Assert.That(File.Exists(Path.Combine(Path.GetDirectoryName(h.PinFile)!, "desktop-hashes.json"))).IsFalse();

        var discoveryBuilds = h.Calls.Where(c => c.AllowFailure == true && c.Argv[1] == "build").ToList();
        await Assert.That(discoveryBuilds.Select(c => c.Argv[^1]).ToArray()).IsEquivalentTo(
            new[]
            {
                $"let d = {PackageUpdater.CandidateExpression}; in if d ? bunDeps then d.bunDeps else d.node_modules",
                $"({PackageUpdater.CandidateExpression}).cargoDeps.vendorStaging",
            }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(discoveryBuilds[1].Label.English)
            .IsEqualTo("Compute OpenCode desktop Cargo dependencies hash (may take several minutes)");

        var unsupported = Create("opencode", new Options { HasCargoVendor = true, SupportsDesktopCargoHash = false });
        await Assert.That(unsupported.Run).Throws<ManagerException>()
            .WithMessage("OpenCode desktop uses a nixpkgs Cargo vendor hash, but opencode-desktop in this flake does not accept desktopCargoHash.");
        await Assert.That(File.ReadAllText(unsupported.PinFile)).IsEqualTo(unsupported.Before);

        var failed = Create("opencode", new Options { HasCargoVendor = true, Fail = "build" });
        await Assert.That(failed.Run).Throws<ManagerException>();
        await Assert.That(File.ReadAllText(failed.PinFile)).IsEqualTo(failed.Before);
    }

    [Test]
    [Arguments("antigravity-cli")]
    [Arguments("antigravity-hub")]
    public async Task A_feed_release_records_its_build_and_every_host_systems_download(string name)
    {
        var hosts = TestConfig.Create();
        hosts = hosts with
        {
            Hosts = new Dictionary<string, Host>(hosts.Hosts)
            {
                ["arm"] = hosts.Host with { System = "aarch64-linux" },
                ["other"] = hosts.Host,
            },
        };
        var h = Create(name, hosts: hosts);
        await h.Run();
        await Assert.That(Pin(h)["buildId"]!.GetValue<string>()).IsEqualTo("1234");
        await Assert.That(Pin(h)["hashes"]!.AsObject().Select(pair => pair.Key).ToArray())
            .IsEquivalentTo(new[] { "x86_64-linux", "aarch64-linux" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // No recipe comparison and no nixpkgs revision: the download does not depend on nixpkgs.
        await Assert.That(h.Calls.Any(c => c.Argv[0] == "diff" || string.Join(' ', c.Argv).Contains("nixpkgs.rev", StringComparison.Ordinal))).IsFalse();
        await Assert.That(Pin(h)["nixpkgsRev"]).IsNull();
        var urls = h.Calls.Where(c => c.Argv[^1].EndsWith(".src.url", StringComparison.Ordinal)).ToList();
        await Assert.That(urls.Select(c => c.Label.English).ToArray()).IsEquivalentTo(
            new[] { "Find the x86_64-linux release download", "Find the aarch64-linux release download" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        var fetches = h.Calls.Where(c => c.Argv[0] == "nix-prefetch-url").Select(c => c.Argv).ToList();
        await Assert.That(fetches.Select(argv => argv[^1]).ToArray()).IsEquivalentTo(
            new[] { "https://example.invalid/x86_64-linux.tar.gz", "https://example.invalid/aarch64-linux.tar.gz" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(fetches.Any(argv => argv.Contains("--unpack"))).IsFalse();
        // The candidate is built for the request's host only.
        await Assert.That(h.Calls.Where(c => c.Argv[1] == "build").Select(c => c.Env!["NIX_MANAGER_SYSTEM"]).ToArray()).IsEquivalentTo(new[] { "x86_64-linux" });
        foreach (var locked in new[] { "0.0.38", "0.0.39" })
        {
            var caughtUp = Create(name, new Options { Locked = locked });
            await caughtUp.Run();
            await Assert.That(Built(caughtUp)).IsFalse();
            await Assert.That(caughtUp.Log[^1]).IsEqualTo($"{name} is current. Use --force to recalculate hashes.");
        }
    }

    [Test]
    public async Task A_redirect_feed_records_every_host_systems_download_without_nixpkgs_or_build_id()
    {
        var hosts = TestConfig.Create();
        hosts = hosts with
        {
            Hosts = new Dictionary<string, Host>(hosts.Hosts)
            {
                ["arm"] = hosts.Host with { System = "aarch64-linux" },
            },
        };
        var h = Create("boat", hosts: hosts);
        await h.Run();
        await Assert.That(Pin(h)["buildId"]).IsNull();
        await Assert.That(Pin(h)["nixpkgsRev"]).IsNull();
        await Assert.That(Pin(h)["hashes"]!.AsObject().Select(pair => pair.Key).ToArray())
            .IsEquivalentTo(new[] { "x86_64-linux", "aarch64-linux" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(h.Calls.Any(c => c.Argv[0] == "diff"
            || string.Join(' ', c.Argv).Contains("nixpkgs.rev", StringComparison.Ordinal)
            || string.Join(' ', c.Argv).Contains("pkgs.${builtins.getEnv", StringComparison.Ordinal))).IsFalse();
        var fetches = h.Calls.Where(c => c.Argv[0] == "nix-prefetch-url").Select(c => c.Argv).ToList();
        await Assert.That(fetches.Select(argv => argv[^1]).ToArray()).IsEquivalentTo(
            new[] { "https://example.invalid/x86_64-linux.tar.gz", "https://example.invalid/aarch64-linux.tar.gz" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Feeds_name_the_newest_release_and_its_build()
    {
        var cli = PackageUpdater.Packages["antigravity-cli"].Feed!;
        var hub = PackageUpdater.Packages["antigravity-hub"].Feed!;
        var boat = PackageUpdater.Packages["boat"].Feed!;
        var boatRedirect = new ReleaseNetwork(Release, (_, follow) =>
        {
            if (follow) throw new InvalidOperationException("Must not follow redirect");
            return new NetworkResponse(302, "Found", null, [], "https://github.com/ariana-dot-dev/agent-server/releases/download/boat-cli-v1.0.180/boat-linux-x64");
        });
        await Assert.That(await UpdateChecker.FeedLatestAsync(boatRedirect, "boat", boat, CancellationToken.None))
            .IsEqualTo(new FeedRelease("1.0.180"));
        await Assert.That(boatRedirect.Urls).IsEquivalentTo(["https://boat.dev/api/boat/cli/download?platform=linux-x64&channel=prod"],
            TUnit.Assertions.Enums.CollectionOrdering.Matching);
        await Assert.That(() => UpdateChecker.FeedLatestAsync(new ReleaseNetwork(Release, (_, _) => new NetworkResponse(200, "OK", null, [])), "boat", boat, CancellationToken.None))
            .Throws<ManagerException>().WithMessage("The download redirect of boat returned HTTP 200 without a Location header.");
        await Assert.That(() => UpdateChecker.FeedLatestAsync(new ReleaseNetwork(Release, (_, _) => new NetworkResponse(302, "Found", null, [], "https://example.invalid/boat")), "boat", boat, CancellationToken.None))
            .Throws<ManagerException>().WithMessage("The download redirect of boat does not name a version: https://example.invalid/boat");
        await Assert.That(() => UpdateChecker.FeedLatestAsync(new ReleaseNetwork(Release, (_, _) => new NetworkResponse(302, "Found", null, [], "https://example.invalid/boat-cli-v1.0-beta/boat")), "boat", boat, CancellationToken.None))
            .Throws<ManagerException>().WithMessage("The newest release of boat is not an X.Y.Z version: 1.0-beta");
        await Assert.That(await UpdateChecker.FeedLatestAsync(new ReleaseNetwork(Release), "antigravity-cli", cli, CancellationToken.None))
            .IsEqualTo(new FeedRelease("0.0.38", "1234"));
        await Assert.That(await UpdateChecker.FeedLatestAsync(new ReleaseNetwork(Release), "antigravity-hub", hub, CancellationToken.None))
            .IsEqualTo(new FeedRelease("0.0.38", "1234"));
        // Quoted YAML values and Windows line ends read the same.
        var quoted = new ReleaseNetwork(_ => "version: '2.36.0'\r\nfiles:\r\n  - url: \"https://x/antigravity-hub/2.36.0-5596661662220288/linux-x64/Antigravity.AppImage\"\r\n");
        await Assert.That(await UpdateChecker.FeedLatestAsync(quoted, "antigravity-hub", hub, CancellationToken.None))
            .IsEqualTo(new FeedRelease("2.36.0", "5596661662220288"));
        foreach (var (answer, message) in new[]
                 {
                     ("version: 2.36\n", "The newest release of antigravity-hub is not an X.Y.Z version: 2.36"),
                     ("version: 2.36.0\n", "The release manifest of antigravity-hub 2.36.0 names no download."),
                     ("version: 2.36.0\nfiles:\n  - url: https://x/2.36.0/Antigravity.AppImage\n",
                         "The download of antigravity-hub 2.36.0 does not name its build: https://x/2.36.0/Antigravity.AppImage"),
                 })
            await Assert.That(() => UpdateChecker.FeedLatestAsync(new ReleaseNetwork(_ => answer), "antigravity-hub", hub, CancellationToken.None))
                .Throws<ManagerException>().WithMessage(message);
        var broken = new ReleaseNetwork(url => url.EndsWith("latest", StringComparison.Ordinal) ? "1.5.19" : """{"platforms":{}}""");
        await Assert.That(() => UpdateChecker.FeedLatestAsync(broken, "antigravity-cli", cli, CancellationToken.None))
            .Throws<ManagerException>().WithMessage("The release manifest of antigravity-cli 1.5.19 names no download.");
        var urls = new ReleaseNetwork(url => url.EndsWith("latest", StringComparison.Ordinal) ? "1.5.19" : "{");
        await Assert.That(() => UpdateChecker.FeedLatestAsync(urls, "antigravity-cli", cli, CancellationToken.None))
            .Throws<ManagerException>().WithMessageContaining("The release manifest of antigravity-cli is not valid JSON: ");
        await Assert.That(urls.Urls).IsEquivalentTo(new[]
        {
            "https://storage.googleapis.com/antigravity-public/antigravity-cli/latest",
            "https://storage.googleapis.com/antigravity-public/antigravity-cli/1.5.19/manifest.json",
        }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }

    [Test]
    public async Task Pins_are_validated_with_messages_that_name_the_problem()
    {
        await Assert.That(PackagePins.Parse("""{"version":"1.2.3","channel":"nightly","nixpkgsRev":"x"}""", "t3code")).IsEqualTo(new PackagePin("1.2.3", "nightly", "x"));
        await Assert.That(() => PackagePins.Parse("{}", "t3code")).Throws<ManagerException>().WithMessage("The t3code pin is not valid: version is missing.");
        await Assert.That(() => PackagePins.Parse("", "t3code")).Throws<ManagerException>().WithMessage("The t3code pin is empty.");
        await Assert.That(() => PackagePins.Parse("{", "t3code")).Throws<ManagerException>().WithMessageContaining("The t3code pin is not valid JSON: ");
        await Assert.That(() => PackagePins.Parse("null", "t3code")).Throws<ManagerException>().WithMessage("The t3code pin is not valid: it must be an object, not null.");
        await Assert.That(() => PackagePins.Parse("""{"version":1}""", "t3code")).Throws<ManagerException>().WithMessage("The t3code pin is not valid: version must be text, not 1.");
        await Assert.That(() => PackagePins.Parse("""{"version":"1.2"}""", "t3code")).Throws<ManagerException>()
            .WithMessage("The t3code pin is not valid: version must look like X.Y.Z or X.Y.Z-nightly.YYYYMMDD.N, not 1.2.");
        await Assert.That(() => PackagePins.Parse("""{"version":"1.2.3","channel":"beta"}""", "t3code")).Throws<ManagerException>()
            .WithMessage("The t3code pin is not valid: channel must be stable or nightly, not \"beta\".");
    }

    [Test]
    public async Task The_operation_runs_each_command_as_a_step_and_logs_the_decisions()
    {
        var flake = TestConfig.TemporaryFlake();
        _directories.Add(flake);
        Directory.CreateDirectory(Path.Combine(flake, "pkgs", "pince"));
        File.WriteAllText(Path.Combine(flake, "pkgs", "pince", "source.json"), """{"version":"0.0.34"}""");
        var runner = new FakeRunner();
        await using var service = new OperationService(TestConfig.Create(flake), runner, new FakeUpdates(new UpdateReport { CheckedAt = "" }),
            network: new ReleaseNetwork(Release));

        var dryRun = await service.Start(Request.Create() with { Action = Actions.PinceUpdate, Host = "test", DryRun = true }).Completion;
        await Assert.That(dryRun.Status).IsEqualTo(OperationStatuses.Succeeded);
        await Assert.That(dryRun.Step.English).IsEqualTo("Preview complete");
        await Assert.That(runner.Calls).IsEmpty();
        var log = service.Log(dryRun.Id).Text;
        await Assert.That(log).Contains("→ pince: local pin 0.0.34 | stable release 0.0.38\n");
        await Assert.That(log).Contains("→ Would fetch, hash and build pince 0.0.38");

        var run = await service.Start(Request.Create() with { Action = Actions.PinceUpdate, Host = "test" }).Completion;
        await Assert.That(run.Status).IsEqualTo(OperationStatuses.Succeeded).Because(run.Error?.English ?? "");
        await Assert.That(run.Steps!.Single().Status).IsEqualTo(StepStatuses.Succeeded);
        await Assert.That(runner.Calls.Select(c => c.Label.English).ToArray()).IsEquivalentTo(
            new[] { "Fetch release", "Convert source hash", "Build pince 0.0.38 before saving pin" }, TUnit.Assertions.Enums.CollectionOrdering.Matching);
        // Each command is logged as a step with its command line.
        var text = service.Log(run.Id).Text;
        await Assert.That(text).Contains("→ Fetch release\n  nix-prefetch-url --type sha256 https://github.com/korcankaraokcu/PINCE/releases/download/v0.0.38/PINCE-x86_64.AppImage");
        await Assert.That(text).Contains("→ Convert source hash\n");
    }
}
