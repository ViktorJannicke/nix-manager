using NixManager.Domain;

namespace NixManager.Cli;

public enum CliMode
{
    Run,
    Ui,
    Tray,
    Status,
    History,
}

/// <summary>A resolved command line.</summary>
public sealed record CliInvocation
{
    public required Request Request { get; init; }
    public string? Flake { get; init; }
    public string? Host { get; init; }
    public CliMode Mode { get; init; }
    public bool Json { get; init; }
    public bool Plain { get; init; }
    public bool Verbose { get; init; }
    public bool Browser { get; init; }
    public bool NoOpen { get; init; }
    public int Interval { get; init; } = 360;
}

/// <summary>The options the parser bound, before the tokens are resolved.</summary>
/// <param name="Channel">The release channel a package update moves the pin to.</param>
public sealed record CliOptions(
    string? Flake, string? Host, bool DryRun, bool Force, bool Json, bool Plain, bool Verbose, bool Browser, bool NoOpen, int Interval, string? Channel = null);

/// <summary>The root command's grammar: scope, modifier and action words in any order.</summary>
public static class CliArguments
{
    /// <summary>The accepted words: scopes, modifiers, actions and modes.</summary>
    public static readonly string[] Tokens =
    [
        "home", "system", "all", "update", "cleanup", "gc", "build", "switch", "boot", "rollback", "check",
        "t3code-update", "opencode-update", "pince-update",
        "antigravity-cli-update", "antigravity-hub-update", "boat-update", "ui", "tray", "status", "history",
    ];

    /// <summary>
    /// Resolves the words and options into one request or mode. A combination that does not make one request
    /// throws a <see cref="ManagerException"/>, a usage error.
    /// </summary>
    public static CliInvocation Resolve(IReadOnlyList<string> tokens, CliOptions options, IReadOnlyList<string> extra)
    {
        static void Fail(string key) => throw new ManagerException(DisplayText.Of(key));
        var request = Request.Create() with { DryRun = options.DryRun, Force = options.Force, Channel = options.Channel, Extra = [.. extra] };
        if (options.Host is { Length: > 0 } host) request = request with { Host = host };
        var mode = CliMode.Run;
        bool action = false, scope = false, explicitMode = false;
        foreach (var raw in tokens)
        {
            var token = Tokens.FirstOrDefault(t => string.Equals(t, raw, StringComparison.OrdinalIgnoreCase)) ?? raw;
            switch (token)
            {
                case "home" or "system" or "all":
                    if (scope) Fail("stored_cli_specify_one_scope");
                    scope = true;
                    request = request with { Scope = token };
                    break;
                case "update":
                    request = request with { Update = true };
                    break;
                case "cleanup" or "gc":
                    request = request with { Cleanup = true };
                    break;
                case "ui" or "tray" or "status" or "history":
                    if (action || explicitMode) Fail("stored_cli_specify_one_action");
                    explicitMode = true;
                    mode = Enum.Parse<CliMode>(token, ignoreCase: true);
                    break;
                default:
                    if (!Tokens.Contains(token)) throw new ManagerException(DisplayText.Of("stored_cli_unknown_word", ("word", token)));
                    if (action || explicitMode) Fail("stored_cli_specify_one_action");
                    action = true;
                    request = request with { Action = token };
                    break;
            }
        }
        if (options.Interval is < 5 or > 10_080) Fail("stored_cli_interval_out_of_range");
        if (mode == CliMode.Run)
        {
            if (!action && request.Cleanup) request = request with { Action = Actions.Gc };
            else if (!action) Fail("stored_cli_specify_an_action");
            if (!scope && request.Action == Actions.Boot) request = request with { Scope = Scopes.System };
            RequestValidation.Validate(request);
            if (options.Browser || options.NoOpen || options.Interval != 360)
                Fail("stored_cli_window_options_require_ui_or_tray");
        }
        else if (scope || request.Update || request.Cleanup || request.Force || request.DryRun || request.Channel is not null || request.Extra.Count > 0)
            Fail("stored_cli_modifiers_require_an_action");
        return new CliInvocation
        {
            Request = request,
            Flake = options.Flake,
            Host = options.Host,
            Mode = mode,
            Json = options.Json,
            Plain = options.Plain,
            Verbose = options.Verbose,
            Browser = options.Browser,
            NoOpen = options.NoOpen,
            Interval = options.Interval,
        };
    }
}
