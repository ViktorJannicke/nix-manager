using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using NixManager.Domain;
using NixManager.Execution;
using NixManager.Nix;

namespace NixManager.Updates;

/// <summary>Where a pinned package's releases and nixpkgs recipes come from (an entry of <c>Packages</c>).</summary>
/// <param name="Prefix">The <c>pkgs/by-name</c> shard in nixpkgs.</param>
/// <param name="Recipes">The nixpkgs recipe files the candidate inherits, compared against nixos-unstable.</param>
/// <param name="BlockedVersions">Releases with a known upstream regression, never pinned.</param>
/// <param name="Npm">
/// The npm package whose <c>latest</c> dist-tag names the stable release, for projects that tag releases without
/// publishing them on GitHub. The source still comes from the matching <c>vX.Y.Z</c> tag.
/// </param>
/// <param name="FixedOutputs">
/// The names of the fixed-output derivations whose hashes the pin holds, with <c>{version}</c> for the pinned version,
/// by which a hash mismatch in a configuration build is traced to the pin.
/// </param>
/// <param name="Nightlies">The project tags nightly releases, so its pin can follow the <c>nightly</c> channel.</param>
/// <param name="Feed">
/// Where a prebuilt release published outside GitHub is named. Its pin holds the version, the build ID its download
/// URLs embed, and the download's hash per system; the recipe in the checkout names the URLs.
/// </param>
/// <param name="DependsOn">
/// Other pinned packages that this package's build depends on, so their pins are revalidated before this one.
/// </param>
public sealed record PackageSource(string Owner, string Repo, string Prefix, IReadOnlyList<string> Recipes, IReadOnlyList<string> BlockedVersions, string? Npm = null,
    IReadOnlyList<string>? FixedOutputs = null, bool Nightlies = false, ReleaseFeed? Feed = null, IReadOnlyList<string>? DependsOn = null)
{
    /// <summary>The channels the pin can follow, stable first.</summary>
    public IReadOnlyList<string> Channels => Nightlies ? PackageChannels.All : [PackageChannels.Stable];

    /// <summary>The publisher, as the update check names it.</summary>
    public string Source => Feed?.Source ?? $"{Owner}/{Repo}";
}

/// <summary>How a <see cref="ReleaseFeed"/> names the newest release.</summary>
public enum ReleaseFeedFormat
{
    /// <summary>
    /// A text file naming the version, beside <c>VERSION/manifest.json</c>, whose <c>platforms.linux-x64.url</c> is a
    /// download of that release.
    /// </summary>
    VersionPointer,

    /// <summary>An electron-builder update manifest (<c>latest-linux.yml</c>): its <c>version</c> and the <c>url</c> of its files.</summary>
    ElectronBuilder,

    /// <summary>A download endpoint whose redirect <c>Location</c> header names the release version via <see cref="ReleaseFeed.VersionPattern"/>.</summary>
    Redirect,
}

/// <summary>A release feed outside GitHub, such as Google's for Antigravity or Boat's download redirect.</summary>
/// <param name="Url">Where the newest release is named.</param>
/// <param name="Source">The publisher, as the update check names it.</param>
/// <param name="Changelog">The page the update check links a newer release to.</param>
/// <param name="InNixpkgs">Whether locked nixpkgs also ships this package (so newer nixpkgs versions supersede the pin).</param>
/// <param name="VersionPattern">For <see cref="ReleaseFeedFormat.Redirect"/>, the regex whose first group captures the version from <c>Location</c>.</param>
public sealed record ReleaseFeed(string Url, ReleaseFeedFormat Format, string Source, string Changelog, bool InNixpkgs = true, string? VersionPattern = null);

/// <summary>The newest release of a feed, with the build ID its download URLs embed after the version when present.</summary>
public sealed record FeedRelease(string Version, string? BuildId = null);

/// <summary>
/// Updates a package's pin in the checkout: the newest release on the
/// pin's channel, the inherited nixpkgs recipes compared with nixos-unstable, the source hash fetched, the
/// dependency hashes discovered with a fake hash, a build of the candidate, and then an atomic replacement of the
/// pin, refused when the pin changed meanwhile.
/// </summary>
/// <param name="packages">The packages; tests replace the table, such as to block a version.</param>
public sealed partial class PackageUpdater(INetwork network, IReadOnlyDictionary<string, PackageSource>? packages = null)
{
    /// <summary>The packages with an updater, in the order the update check lists them (<c>packages</c>).</summary>
    public static readonly IReadOnlyDictionary<string, PackageSource> Packages = new Dictionary<string, PackageSource>
    {
        ["t3code"] = new("pingdotgg", "t3code", "t3", ["package.nix", "unwrapped.nix", "resource-monitor.nix"], [],
            FixedOutputs: ["t3code-unwrapped-pnpm-deps.drv", "t3code-resource-monitor-{version}-vendor-staging.drv", "t3code-resource-monitor-{version}-vendor.drv"],
            Nightlies: true, DependsOn: ["opencode"]),
        // OpenCode 2.x is tagged and published to npm only; GitHub's latest release stays on 1.x.
        ["opencode"] = new("anomalyco", "opencode", "op", ["package.nix"], [], Npm: "@opencode/cli",
            FixedOutputs: ["opencode-bun-deps-{version}.drv", "opencode-node_modules-{version}.drv",
                "opencode-desktop-{version}-vendor-staging.drv", "opencode-desktop-{version}-vendor.drv"]),
        ["pince"] = new("korcankaraokcu", "PINCE", "", [], []),
        // Google publishes Antigravity's prebuilt releases on its own feeds; the nixpkgs recipe is inherited as it is.
        ["antigravity-cli"] = new("", "", "", [], [], Feed: new(
            "https://storage.googleapis.com/antigravity-public/antigravity-cli/latest", ReleaseFeedFormat.VersionPointer,
            "antigravity.google", "https://antigravity.google/changelog")),
        ["antigravity-hub"] = new("", "", "", [], [], Feed: new(
            "https://antigravity-hub-auto-updater-974169037036.us-central1.run.app/manifest/latest-x64-linux.yml", ReleaseFeedFormat.ElectronBuilder,
            "antigravity.google", "https://antigravity.google/changelog")),
        // Boat publishes prebuilt static binaries; its download endpoint redirects to the versioned GitHub release.
        ["boat"] = new("", "", "", [], [], Feed: new(
            "https://boat.dev/api/boat/cli/download?platform=linux-x64&channel=prod", ReleaseFeedFormat.Redirect,
            "boat.dev", "https://docs.boat.dev/cli-reference", InNixpkgs: false, VersionPattern: @"/boat-cli-v([^/]+)/")),
    };

    private readonly IReadOnlyDictionary<string, PackageSource> _packages = packages ?? Packages;

    /// <summary>Where release lookups go.</summary>
    public INetwork Network => network;

    /// <summary>The hash a candidate starts with, so the build fails and names the real one (<c>fakeHash</c>).</summary>
    public const string FakeHash = "sha256-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=";

    /// <summary>
    /// The candidate T3 Code, OpenCode desktop, or the recipe itself, built from the pin under test
    /// (<c>candidateExpression</c>). T3 Code and OpenCode desktop are the configuration's own packages with the
    /// candidate in place of the pinned package, so the check builds what the configuration installs.
    /// </summary>
    public const string CandidateExpression = """
        let
          flake = builtins.getFlake (builtins.getEnv "NIX_MANAGER_HOME_FLAKE");
          system = builtins.getEnv "NIX_MANAGER_SYSTEM";
          pkgs = import flake.inputs.nixpkgs { inherit system; config.allowUnfree = true; };
          candidate = import (builtins.toPath (builtins.getEnv "NIX_MANAGER_RECIPE")) {
            prev = pkgs;
            pin = builtins.fromJSON (builtins.readFile (builtins.getEnv "NIX_MANAGER_PACKAGE_PIN"));
            forceOverride = true;
          };
          extraCargoGitPath = builtins.getEnv "NIX_MANAGER_OPENCODE_CARGO_GIT";
          extraCargoGit = if extraCargoGitPath == "" then { } else builtins.fromJSON (builtins.readFile (builtins.toPath extraCargoGitPath));
          opencodeBase = flake.packages.${system}.opencode-desktop;
          opencodeDesktop = opencodeBase.override (
            { opencode = candidate; }
            // (if opencodeBase ? override && (opencodeBase.override.__functionArgs or { }) ? extraCargoGit && extraCargoGit != { } then { inherit extraCargoGit; } else { })
          );
          t3code = flake.packages.${system}.t3code.override {
            t3code-unwrapped = candidate.unwrapped;
            t3code-resource-monitor = candidate.resourceMonitor;
          };
        in if builtins.getEnv "NIX_MANAGER_PACKAGE_NAME" == "t3code" then t3code
        else if builtins.getEnv "NIX_MANAGER_PACKAGE_NAME" == "opencode" then opencodeDesktop
        else candidate
        """;

    /// <summary>
    /// Inspects the OpenCode desktop candidate's Cargo dependencies: either upstream <c>nix/desktop.nix</c> git cargo
    /// entries (<c>passthru.updaters.cargoGitMeta</c>) missing from upstream <c>nix/hashes.json</c> and local
    /// <c>pkgs/opencode/desktop-hashes.json</c>, or a nixpkgs <c>fetchCargoVendor</c> hash (<c>cargoDeps.vendorStaging</c>).
    /// </summary>
    public static readonly string OpenCodeCargoGitExpression = $$"""
        let
          flake = builtins.getFlake (builtins.getEnv "NIX_MANAGER_HOME_FLAKE");
          system = builtins.getEnv "NIX_MANAGER_SYSTEM";
          d = {{CandidateExpression}};
          hasCargoGitMeta = d ? passthru && d.passthru ? updaters && d.passthru.updaters ? cargoGitMeta;
          meta = if hasCargoGitMeta then d.passthru.updaters.cargoGitMeta else [ ];
          known =
            if d ? passthru && d.passthru ? desktopCargoGit
            then d.passthru.desktopCargoGit
            else
              let
                pkgs = import flake.inputs.nixpkgs { inherit system; config.allowUnfree = true; };
                candidate = import (builtins.toPath (builtins.getEnv "NIX_MANAGER_RECIPE")) {
                  prev = pkgs;
                  pin = builtins.fromJSON (builtins.readFile (builtins.getEnv "NIX_MANAGER_PACKAGE_PIN"));
                  forceOverride = true;
                };
                hashesPath = "${candidate.src}/nix/hashes.json";
                upstream =
                  if builtins.pathExists hashesPath
                  then ((builtins.fromJSON (builtins.readFile hashesPath)).desktop.cargoGit or { })
                  else { };
                localPath = flake.outPath + "/pkgs/opencode/desktop-hashes.json";
                local =
                  if builtins.pathExists localPath
                  then builtins.fromJSON (builtins.readFile localPath)
                  else { };
              in upstream // local;
          fakeHash = "{{FakeHash}}";
          missing = builtins.filter (entry: !(known ? ${entry.id}) || known.${entry.id} == fakeHash) meta;
          opencodeBase = flake.packages.${system}.opencode-desktop;
          fnArgs = if opencodeBase ? override then (opencodeBase.override.__functionArgs or { }) else { };
        in {
          supportsExtraCargoGit = fnArgs ? extraCargoGit;
          supportsDesktopCargoHash = fnArgs ? desktopCargoHash;
          hasCargoVendor = !hasCargoGitMeta && d ? cargoDeps && d.cargoDeps ? vendorStaging;
          inherit missing;
        }
        """;

    /// <summary>PINCE built from the checkout's recipe and the pin under test (<c>pinceExpression</c>).</summary>
    public const string PinceExpression = """
        let
          flake = builtins.getFlake (builtins.getEnv "NIX_MANAGER_HOME_FLAKE");
          pkgs = import flake.inputs.nixpkgs { system = builtins.getEnv "NIX_MANAGER_SYSTEM"; config.allowUnfree = true; };
        in pkgs.callPackage (flake.outPath + "/pkgs/pince/package.nix") {
          pin = builtins.fromJSON (builtins.readFile (builtins.getEnv "NIX_MANAGER_PACKAGE_PIN"));
        }
        """;

    /// <summary>The version of the package in the checkout's locked nixpkgs (<c>NIX_MANAGER_PACKAGE_NAME</c>).</summary>
    private const string LockedVersionExpression =
        """let flake = builtins.getFlake (builtins.getEnv "NIX_MANAGER_HOME_FLAKE"); pkgs = import flake.inputs.nixpkgs { system = builtins.getEnv "NIX_MANAGER_SYSTEM"; }; in pkgs.${builtins.getEnv "NIX_MANAGER_PACKAGE_NAME"}.version""";

    [GeneratedRegex(@"\x1b\[[0-9;]*m")]
    internal static partial Regex Color();

    [GeneratedRegex(@"hash mismatch in fixed-output derivation '([^']+)'")]
    internal static partial Regex Mismatch();

    [GeneratedRegex(@"^\s*got:\s*(sha256-[A-Za-z0-9+/]{43}=)\s*$")]
    private static partial Regex Got();

    [GeneratedRegex(@"^\s*version = ""(\d+\.\d+\.\d+)"";", RegexOptions.Multiline)]
    private static partial Regex RecipeVersion();

    [GeneratedRegex("^[a-f0-9]{40}$")]
    private static partial Regex Revision();

    /// <summary>
    /// The hash Nix printed for <paramref name="expected"/> in a failed fake-hash build; other derivations'
    /// mismatches are ignored (<c>extractHash</c>). With content-addressed inputs Nix builds and reports the resolved
    /// derivation, whose store path differs from the evaluated one but keeps its name.
    /// </summary>
    public static string ExtractHash(string log, string expected, int code)
    {
        var matching = false;
        if (code != 0)
            foreach (var line in Color().Replace(log, "").Split('\n'))
            {
                var mismatch = Mismatch().Match(line);
                if (mismatch.Success)
                    matching = mismatch.Groups[1].Value == expected || DerivationName(mismatch.Groups[1].Value) == DerivationName(expected);
                else if (matching && Got().Match(line) is { Success: true } got) return got.Groups[1].Value;
            }
        throw new ManagerException(code == 0
            ? DisplayText.Of("stored_fake_hash_build_succeeded")
            : DisplayText.Of("stored_could_not_extract_the_hash", ("derivation", expected)));
    }

    /// <summary>The name of a store path without its hash, such as <c>t3code-unwrapped-pnpm-deps.drv</c>.</summary>
    public static string DerivationName(string path)
    {
        var file = Path.GetFileName(path);
        var separator = file.IndexOf('-', StringComparison.Ordinal);
        return separator == 32 ? file[(separator + 1)..] : file;
    }

    /// <summary>Evaluates the fixed-output derivation, builds it with the fake hash and reads the real hash (<c>discoverHash</c>).</summary>
    public static async Task<string> DiscoverHashAsync(DisplayText label, string expr, IReadOnlyDictionary<string, string> env, Func<Command, Task<CommandResult>> run)
    {
        var expected = (await run(new Command
        {
            Label = DisplayText.Of("stored_evaluate_the_derivation", ("label", label)),
            Argv = ["nix", "eval", "--impure", "--raw", "--expr", $"({expr}).drvPath"],
            Env = env,
            Quiet = true,
        }).ConfigureAwait(false)).Stdout.Trim();
        var result = await run(new Command
        {
            Label = DisplayText.Of("stored_compute_the_hash", ("label", label)),
            Argv = ["nix", "build", "--no-link", "--impure", "--print-build-logs", "--expr", expr],
            Env = env,
            AllowFailure = true,
        }).ConfigureAwait(false);
        return ExtractHash(result.Stderr + "\n" + result.Stdout, expected, result.Code);
    }

    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="value"/> through a new file with the same mode, unless
    /// the pin no longer reads <paramref name="before"/> (<c>atomicPin</c>).
    /// </summary>
    public static void AtomicPin(string path, string before, JsonNode value)
    {
        var candidate = $"{path}.{Guid.NewGuid()}.tmp";
        FileErrors.Attempt(DisplayText.Of("stored_save_validated_pin"), () =>
        {
            try
            {
                using (var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
                    writer.Write(JsJson.Indented(value) + "\n");
                if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(candidate, File.GetUnixFileMode(path) & (UnixFileMode)0b111_111_111);
                if (File.ReadAllText(path) != before)
                    throw new ManagerException(DisplayText.Of("stored_pin_changed_during_the_build"));
                File.Move(candidate, path, overwrite: true);
            }
            finally
            {
                File.Delete(candidate);
            }
        }, path);
    }

    /// <summary>The pin <paramref name="text"/> following <paramref name="channel"/>, its other fields as they were.</summary>
    internal static JsonObject WithChannel(string text, string channel)
    {
        var pin = JsonNode.Parse(text)!.AsObject();
        var result = new JsonObject();
        foreach (var (key, value) in pin.ToList())
        {
            if (key == "channel") continue;
            pin.Remove(key);
            result[key] = value;
            if (key == "version") result["channel"] = channel;
        }
        return result;
    }

    /// <summary>
    /// Replaces <paramref name="path"/> (or creates it with mode 0644 when <paramref name="before"/> is null) with
    /// <paramref name="value"/> unless the file changed since <paramref name="before"/>.
    /// </summary>
    private static void AtomicDesktopHashes(string path, string? before, JsonNode value)
    {
        var candidate = $"{path}.{Guid.NewGuid()}.tmp";
        FileErrors.Attempt(DisplayText.Of("stored_save_opencode_desktop_hashes"), () =>
        {
            try
            {
                using (var stream = new FileStream(candidate, FileMode.CreateNew, FileAccess.Write))
                using (var writer = new StreamWriter(stream, new System.Text.UTF8Encoding(false)))
                    writer.Write(JsJson.Indented(value) + "\n");
                if (!OperatingSystem.IsWindows())
                {
                    var mode = before is null
                        ? UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead
                        : File.GetUnixFileMode(path) & (UnixFileMode)0b111_111_111;
                    File.SetUnixFileMode(candidate, mode);
                }
                if (before is null ? File.Exists(path) : !File.Exists(path) || File.ReadAllText(path) != before)
                    throw new ManagerException(DisplayText.Of("stored_desktop_hashes_changed_during_the_build"));
                File.Move(candidate, path, overwrite: before is not null);
            }
            finally
            {
                File.Delete(candidate);
            }
        }, path);
    }

    private static JsonObject ParseDesktopHashes(string? text)
    {
        if (text is null) return new JsonObject();
        try
        {
            return JsonNode.Parse(text) as JsonObject
                ?? throw new ManagerException(DisplayText.Of("stored_could_not_parse_opencode_desktop_git_dependencies", ("reason", "expected a JSON object")));
        }
        catch (JsonException e)
        {
            throw new ManagerException(DisplayText.Of("stored_could_not_parse_opencode_desktop_git_dependencies", ("reason", e.Message)));
        }
    }

    private static JsonObject MergeSortedHashes(JsonObject existing, JsonObject discovered)
    {
        var merged = new SortedDictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var (key, value) in existing) merged[key] = value?.DeepClone();
        foreach (var (key, value) in discovered) merged[key] = value?.DeepClone();
        var result = new JsonObject();
        foreach (var (key, value) in merged) result[key] = value;
        return result;
    }

    private static void SaveJson(string path, JsonNode data) =>
        FileErrors.Attempt(DisplayText.Of("stored_write", ("file", path)), () => File.WriteAllText(path, JsJson.Indented(data) + "\n"), path);

    /// <summary>
    /// Updates the pin of <c>r.action</c>'s package. Commands go through <paramref name="run"/>, which runs each as a
    /// step of the operation; <paramref name="log"/> receives the decisions.
    /// </summary>
    /// <remarks>
    /// With <see cref="Request.Channel"/> the pin moves to that channel. A newer release on it is pinned as any update
    /// is; otherwise only the channel is recorded and the pinned release stays until one on the new channel is newer,
    /// so leaving the nightlies never installs an older release over the data a nightly may have migrated.
    /// </remarks>
    public async Task UpdateAsync(Config config, Request r, Func<Command, Task<CommandResult>> run, Action<string> log, CancellationToken cancellationToken)
    {
        var name = r.Action.Replace("-update", "", StringComparison.Ordinal);
        if (!_packages.TryGetValue(name, out var p)) throw new ManagerException(DisplayText.Of("stored_unknown_action", ("action", r.Action)));
        var pinFile = Path.Combine(config.Flake, "pkgs", name, "source.json");
        var before = FileErrors.Attempt(DisplayText.Of("stored_read_current_pin"), () => File.ReadAllText(pinFile), pinFile);
        var pin = PackagePins.Parse(before, name);
        var channel = r.Channel ?? pin.Follows;
        if (!p.Channels.Contains(channel))
            throw new ManagerException(DisplayText.Of("stored_channel_not_offered", ("name", name), ("channel", channel)));
        var switching = channel != pin.Follows;
        var release = p.Feed is { } feed ? await UpdateChecker.FeedLatestAsync(network, name, feed, cancellationToken).ConfigureAwait(false) : null;
        var version = release?.Version ?? await UpdateChecker.LatestAsync(network, name, p.Owner, p.Repo, channel, cancellationToken, p.Npm).ConfigureAwait(false);
        var order = UpdateChecker.CompareVersions(pin.Version, version);
        log(switching
            ? $"{name}: local pin {pin.Version} on {pin.Follows} | {channel} release {version}"
            : $"{name}: local pin {pin.Version} | {channel} release {version}");

        // Moving to a channel whose newest release is not newer: record the channel and keep the release.
        bool KeepsRelease(string reason)
        {
            if (!switching) return false;
            if (r.DryRun) log($"Would record the {channel} channel in {pinFile}; {reason}");
            else
            {
                AtomicPin(pinFile, before, WithChannel(before, channel));
                log($"{name} now follows {channel} releases; {reason}");
            }
            return true;
        }
        if ((order > 0 || (order == 0 && !r.Force)) &&
            KeepsRelease(order > 0 ? $"{pin.Version} stays until a {channel} release is newer." : $"{pin.Version} is the newest {channel} release."))
            return;
        if (p.BlockedVersions.Contains(version))
            throw new ManagerException(DisplayText.Of("stored_version_blocked_by_upstream_regression", ("name", name), ("version", version)));
        if (order > 0) throw new ManagerException(DisplayText.Of("stored_refusing_a_downgrade", ("name", name)));

        var work = FileErrors.Attempt(DisplayText.Of("stored_create_temporary_workspace"), () => Directory.CreateTempSubdirectory("nix-manager-").FullName);
        try
        {
            var env = CandidateEnvironment(config.Flake, name, HostSystem(config, r), work);
            async Task<string> Evaluate(string expr) => (await run(new Command
            {
                Label = DisplayText.Of("stored_inspect_locked_nixpkgs"),
                Argv = ["nix", "eval", "--impure", "--raw", "--expr", expr],
                Env = env,
                Quiet = true,
            }).ConfigureAwait(false)).Stdout.Trim();

            var rev = "";
            // The version of nixpkgs' own package, for the packages whose recipe overrides it.
            string? locked = null;
            if (p.Recipes.Count > 0)
            {
                var path = await Evaluate("""(builtins.getFlake (builtins.getEnv "NIX_MANAGER_HOME_FLAKE")).inputs.nixpkgs.outPath""").ConfigureAwait(false);
                locked = await Evaluate(LockedVersionExpression).ConfigureAwait(false);
                rev = await Evaluate("""(builtins.getFlake (builtins.getEnv "NIX_MANAGER_HOME_FLAKE")).inputs.nixpkgs.rev""").ConfigureAwait(false);
                var upstream = await network.TextAsync("https://api.github.com/repos/NixOS/nixpkgs/commits/nixos-unstable", cancellationToken).ConfigureAwait(false);
                var upstreamRev = UpstreamRevision(upstream);
                foreach (var recipe in p.Recipes)
                {
                    var text = await network.TextAsync(
                        $"https://raw.githubusercontent.com/NixOS/nixpkgs/{upstreamRev}/pkgs/by-name/{p.Prefix}/{name}/{recipe}", cancellationToken).ConfigureAwait(false);
                    var inherited = Path.Combine(path, "pkgs/by-name", p.Prefix, name, recipe);
                    var saved = Path.Combine(work, recipe);
                    FileErrors.Attempt(DisplayText.Of("stored_save_upstream_recipe"), () => File.WriteAllText(saved, text), saved);
                    var compared = await run(new Command
                    {
                        Label = DisplayText.Of("stored_compare_recipe_against_nixos_unstable", ("recipe", recipe), ("revision", upstreamRev)),
                        Argv = ["diff", "-u", inherited, saved],
                        AllowFailure = true,
                    }).ConfigureAwait(false);
                    if (compared.Code > 1) throw new ManagerException(DisplayText.Of("stored_could_not_compare_inherited_recipe"));
                    if (recipe == (name == "t3code" ? "unwrapped.nix" : "package.nix"))
                    {
                        var upstreamVersion = RecipeVersion().Match(text);
                        if (!upstreamVersion.Success) throw new ManagerException(DisplayText.Of("stored_upstream_recipe_layout_changed"));
                        log($"Locked nixpkgs {locked} | nixos-unstable {upstreamVersion.Groups[1].Value}. Candidate uses the locked recipe.");
                    }
                }
            }
            // A feed's download does not depend on nixpkgs, so its pin holds no nixpkgs revision to revalidate.
            else if (p.Feed is { InNixpkgs: true }) locked = await Evaluate(LockedVersionExpression).ConfigureAwait(false);
            if (locked is not null)
            {
                var lockedOrder = UpdateChecker.CompareVersions(locked, version);
                if (lockedOrder > 0 || (!r.Force && (locked == version || (order == 0 && (p.Feed is not null || pin.NixpkgsRev == rev)))))
                {
                    // The configuration uses nixpkgs' own package, which is at least as new.
                    if (!KeepsRelease($"nixpkgs' {locked} is in use.")) log($"{name} is current. Use --force to recalculate hashes.");
                    return;
                }
            }
            else if (order == 0 && !r.Force)
            {
                log(name == "pince" ? "PINCE is current." : $"{name} is current. Use --force to recalculate hashes.");
                return;
            }
            if (r.DryRun)
            {
                log($"Would fetch, hash and build {name} {version} from {channel} releases, then atomically save {pinFile}.");
                return;
            }

            async Task<string> Fetch(string url, bool unpack)
            {
                var rawHash = (await run(new Command
                {
                    Label = DisplayText.Of("stored_fetch_release"),
                    Argv = ["nix-prefetch-url", .. unpack ? ["--unpack"] : Array.Empty<string>(), "--type", "sha256", url],
                }).ConfigureAwait(false)).Stdout.Trim();
                return (await run(new Command
                {
                    Label = DisplayText.Of("stored_convert_source_hash"),
                    Argv = ["nix", "hash", "convert", "--hash-algo", "sha256", "--to", "sri", rawHash],
                    Quiet = true,
                }).ConfigureAwait(false)).Stdout.Trim();
            }

            var candidate = new JsonObject { ["version"] = version };
            if (release is not null)
            {
                // The recipe names each system's download; its URL is read from the candidate before the hash is known.
                var hashes = new JsonObject();
                if (release.BuildId is not null) candidate["buildId"] = release.BuildId;
                candidate["hashes"] = hashes;
                foreach (var system in PinnedSystems(config, r))
                {
                    SaveJson(env["NIX_MANAGER_PACKAGE_PIN"], candidate);
                    var url = (await run(new Command
                    {
                        Label = DisplayText.Of("stored_find_the_release_download", ("system", system)),
                        Argv = ["nix", "eval", "--impure", "--raw", "--expr", $"({CandidateExpression}).src.url"],
                        Env = new Dictionary<string, string>(env) { ["NIX_MANAGER_SYSTEM"] = system },
                        Quiet = true,
                    }).ConfigureAwait(false)).Stdout.Trim();
                    hashes[system] = await Fetch(url, unpack: false).ConfigureAwait(false);
                }
            }
            else if (name == "pince")
                candidate["hash"] = await Fetch($"https://github.com/{p.Owner}/{p.Repo}/releases/download/v{version}/PINCE-x86_64.AppImage", unpack: false)
                    .ConfigureAwait(false);
            else
            {
                if (pin.Channel is not null || switching) candidate["channel"] = channel;
                candidate["srcHash"] = await Fetch($"https://github.com/{p.Owner}/{p.Repo}/archive/refs/tags/v{version}.tar.gz", unpack: true).ConfigureAwait(false);
                candidate["nixpkgsRev"] = rev;
                if (name == "t3code")
                {
                    candidate["pnpmHash"] = FakeHash;
                    candidate["cargoHash"] = FakeHash;
                }
                else candidate["nodeHash"] = FakeHash;
            }
            var desktopHashesFile = Path.Combine(config.Flake, "pkgs", name, "desktop-hashes.json");
            var beforeDesktopHashes = name == "opencode" && File.Exists(desktopHashesFile)
                ? FileErrors.Attempt(DisplayText.Of("stored_read_file", ("path", desktopHashesFile)), () => File.ReadAllText(desktopHashesFile), desktopHashesFile)
                : null;
            var existingDesktopHashes = name == "opencode" ? ParseDesktopHashes(beforeDesktopHashes) : null;
            var discoveredDesktopHashes = await ValidateAsync(name, candidate, env, run, isRevalidation: false).ConfigureAwait(false);
            if (name == "opencode" && discoveredDesktopHashes.Count > 0)
            {
                AtomicDesktopHashes(desktopHashesFile, beforeDesktopHashes, MergeSortedHashes(existingDesktopHashes!, discoveredDesktopHashes));
                log($"Updated {desktopHashesFile}.");
            }
            AtomicPin(pinFile, before, candidate);
            log($"Updated {pinFile}. Apply with nix-manager home switch.");
        }
        finally
        {
            RemoveWorkspace(work);
        }
    }

    /// <summary>
    /// Revalidates the pin <paramref name="pinText"/> of <paramref name="name"/> against the nixpkgs that
    /// <paramref name="flake"/> locks, such as a copy of the checkout with a proposed flake.lock: the same release and
    /// source, the dependency hashes discovered again under that nixpkgs' recipe, the full candidate built, and
    /// <paramref name="revision"/> recorded as the pin's nixpkgs. No release is looked up and no source prefetched; the
    /// checkout's pin is not written, the caller stages the returned one.
    /// </summary>
    /// <param name="system">The system the candidate is built for, such as <c>x86_64-linux</c>.</param>
    public static async Task<JsonObject> RevalidateAsync(string flake, string name, string pinText, string system, string revision, Func<Command, Task<CommandResult>> run)
    {
        PackagePins.Parse(pinText, name);
        var candidate = JsonNode.Parse(pinText)!.AsObject();
        candidate["nixpkgsRev"] = revision;
        foreach (var field in name == "t3code" ? new[] { "pnpmHash", "cargoHash" } : ["nodeHash"]) candidate[field] = FakeHash;
        var work = FileErrors.Attempt(DisplayText.Of("stored_create_temporary_workspace"), () => Directory.CreateTempSubdirectory("nix-manager-").FullName);
        try
        {
            await ValidateAsync(name, candidate, CandidateEnvironment(flake, name, system, work), run, isRevalidation: true).ConfigureAwait(false);
            return candidate;
        }
        finally
        {
            RemoveWorkspace(work);
        }
    }

    /// <summary>The system of the request's host, which candidates are built for.</summary>
    public static string HostSystem(Config config, Request r) =>
        HostResolution.Resolve(config.Hosts, r.Host is { Length: > 0 } ? r.Host : config.HostKey).Value.System;

    /// <summary>The systems a feed's pin holds downloads for: the request's host first, then every other host's.</summary>
    public static IReadOnlyList<string> PinnedSystems(Config config, Request r) =>
        [.. new[] { HostSystem(config, r) }.Concat(config.Hosts.Values.Select(host => host.System)).Distinct(StringComparer.Ordinal)];

    /// <summary>What the candidate expressions read: the flake they evaluate, its recipe and the pin under test in <paramref name="work"/>.</summary>
    private static Dictionary<string, string> CandidateEnvironment(string flake, string name, string system, string work) => new()
    {
        ["NIX_MANAGER_SYSTEM"] = system,
        ["NIX_MANAGER_PACKAGE_NAME"] = name,
        ["NIX_MANAGER_HOME_FLAKE"] = $"path:{flake}",
        ["NIX_MANAGER_RECIPE"] = Path.Combine(flake, "pkgs", name, "package.nix"),
        ["NIX_MANAGER_PACKAGE_PIN"] = Path.Combine(work, "pin.json"),
    };

    /// <summary>
    /// Replaces the fake dependency hashes of <paramref name="candidate"/> with the ones Nix reports, discovers any
    /// missing OpenCode desktop git cargo dependency hashes, then builds the whole candidate; a pin is only saved after
    /// this succeeds. Returns any newly discovered OpenCode desktop <c>cargoGit</c> entries.
    /// </summary>
    private static async Task<JsonObject> ValidateAsync(string name, JsonObject candidate, IReadOnlyDictionary<string, string> env,
        Func<Command, Task<CommandResult>> run, bool isRevalidation)
    {
        var pinPath = env["NIX_MANAGER_PACKAGE_PIN"];
        SaveJson(pinPath, candidate);
        var expr = name == "pince" ? PinceExpression : CandidateExpression;
        var buildEnv = env;
        var discoveredCargoGit = new JsonObject();
        if (name == "t3code")
        {
            candidate["pnpmHash"] = await DiscoverHashAsync(DisplayText.Of("stored_hash_t3_code_pnpm_dependencies"), $"({expr}).unwrapped.pnpmDeps", env, run).ConfigureAwait(false);
            SaveJson(pinPath, candidate);
            candidate["cargoHash"] = await DiscoverHashAsync(DisplayText.Of("stored_hash_t3_code_cargo_dependencies"), $"({expr}).resourceMonitor.cargoDeps.vendorStaging", env, run)
                .ConfigureAwait(false);
        }
        else if (name == "opencode")
        {
            candidate["nodeHash"] = await DiscoverHashAsync(DisplayText.Of("stored_hash_opencode_node_modules"),
                $"let d = {expr}; in if d ? bunDeps then d.bunDeps else d.node_modules", env, run).ConfigureAwait(false);
            SaveJson(pinPath, candidate);
            var (cargoGit, hasCargoVendor, supportsDesktopCargoHash) = await InspectAndDiscoverOpenCodeDesktopAsync(env, run, isRevalidation).ConfigureAwait(false);
            discoveredCargoGit = cargoGit;
            if (hasCargoVendor)
            {
                if (!supportsDesktopCargoHash)
                    throw new ManagerException(DisplayText.Of("stored_opencode_desktop_missing_cargo_hash"));
                candidate["desktopCargoHash"] = FakeHash;
                SaveJson(pinPath, candidate);
                candidate["desktopCargoHash"] = await DiscoverHashAsync(DisplayText.Of("stored_hash_opencode_desktop_cargo_dependencies"),
                    $"({expr}).cargoDeps.vendorStaging", env, run).ConfigureAwait(false);
            }
            else
            {
                candidate.Remove("desktopCargoHash");
                if (discoveredCargoGit.Count > 0)
                {
                    var cargoGitPath = Path.Combine(Path.GetDirectoryName(pinPath)!, "desktop-hashes.json");
                    SaveJson(cargoGitPath, discoveredCargoGit);
                    buildEnv = new Dictionary<string, string>(env) { ["NIX_MANAGER_OPENCODE_CARGO_GIT"] = cargoGitPath };
                }
            }
        }
        SaveJson(pinPath, candidate);
        await run(new Command
        {
            Label = DisplayText.Of("stored_build_before_saving_pin", ("name", name), ("version", candidate["version"]!.GetValue<string>())),
            Argv = ["nix", "build", "--no-link", "--impure", "--print-build-logs", "--expr", expr],
            Env = buildEnv,
        }).ConfigureAwait(false);
        return discoveredCargoGit;
    }

    private static async Task<(JsonObject DiscoveredCargoGit, bool HasCargoVendor, bool SupportsDesktopCargoHash)> InspectAndDiscoverOpenCodeDesktopAsync(
        IReadOnlyDictionary<string, string> env, Func<Command, Task<CommandResult>> run, bool isRevalidation)
    {
        var raw = (await run(new Command
        {
            Label = DisplayText.Of("stored_inspect_opencode_desktop_git_dependencies"),
            Argv = ["nix", "eval", "--json", "--impure", "--expr", OpenCodeCargoGitExpression],
            Env = env,
            Quiet = true,
        }).ConfigureAwait(false)).Stdout.Trim();
        var (supportsExtraCargoGit, supportsDesktopCargoHash, hasCargoVendor, missing) = ParseOpenCodeCargoGit(raw);
        if (hasCargoVendor) return (new JsonObject(), true, supportsDesktopCargoHash);
        if (missing.Count == 0) return (new JsonObject(), false, supportsDesktopCargoHash);
        var dependencies = string.Join(", ", missing.Select(entry => entry.Id));
        if (isRevalidation)
            throw new ManagerException(DisplayText.Of("stored_opencode_desktop_hashes_missing_during_revalidation", ("dependencies", dependencies)));
        if (!supportsExtraCargoGit)
            throw new ManagerException(DisplayText.Of("stored_opencode_desktop_missing_extra_cargo_git", ("dependencies", dependencies)));
        var discovered = new JsonObject();
        foreach (var (key, id) in missing)
            discovered[id] = await DiscoverHashAsync(DisplayText.Of("stored_hash_opencode_desktop_git_dependency", ("dependency", id)),
                $"({CandidateExpression}).passthru.updaters.cargoGit.{NixText.Attr(key)}", env, run).ConfigureAwait(false);
        return (discovered, false, supportsDesktopCargoHash);
    }

    private static (bool SupportsExtraCargoGit, bool SupportsDesktopCargoHash, bool HasCargoVendor, List<(string Key, string Id)> Missing) ParseOpenCodeCargoGit(string raw)
    {
        try
        {
            using var document = JsonDocument.Parse(raw);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new ManagerException(DisplayText.Of("stored_could_not_parse_opencode_desktop_git_dependencies", ("reason", "expected a JSON object")));
            var supports = root.TryGetProperty("supportsExtraCargoGit", out var supportsNode) && supportsNode.ValueKind == JsonValueKind.True;
            var supportsCargoHash = root.TryGetProperty("supportsDesktopCargoHash", out var cargoHashNode) && cargoHashNode.ValueKind == JsonValueKind.True;
            var hasCargoVendor = root.TryGetProperty("hasCargoVendor", out var vendorNode) && vendorNode.ValueKind == JsonValueKind.True;
            var missing = new List<(string Key, string Id)>();
            if (root.TryGetProperty("missing", out var missingNode) && missingNode.ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in missingNode.EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Object
                        || !entry.TryGetProperty("key", out var keyNode) || keyNode.ValueKind != JsonValueKind.String
                        || !entry.TryGetProperty("id", out var idNode) || idNode.ValueKind != JsonValueKind.String)
                        throw new ManagerException(DisplayText.Of("stored_could_not_parse_opencode_desktop_git_dependencies", ("reason", "invalid missing entry")));
                    missing.Add((keyNode.GetString()!, idNode.GetString()!));
                }
            }
            return (supports, supportsCargoHash, hasCargoVendor, missing);
        }
        catch (JsonException e)
        {
            throw new ManagerException(DisplayText.Of("stored_could_not_parse_opencode_desktop_git_dependencies", ("reason", e.Message)));
        }
    }

    private static void RemoveWorkspace(string work)
    {
        try { Directory.Delete(work, recursive: true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>The commit of nixos-unstable from GitHub's answer.</summary>
    private static string UpstreamRevision(string text)
    {
        string? sha;
        try
        {
            using var document = JsonDocument.Parse(text);
            sha = document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("sha", out var value) &&
                  value.ValueKind == JsonValueKind.String ? value.GetString() : null;
        }
        catch (JsonException e)
        {
            throw new ManagerException(DisplayText.Of("stored_upstream_revision_not_valid_json", ("reason", e.Message)));
        }
        return sha is not null && Revision().IsMatch(sha) ? sha : throw new ManagerException(DisplayText.Of("stored_upstream_revision_invalid"));
    }
}
