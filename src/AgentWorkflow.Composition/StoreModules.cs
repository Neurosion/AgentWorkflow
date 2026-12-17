using System.Text.RegularExpressions;
using AgentWorkflow.Application.Telemetry;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.FileSystem;
using AgentWorkflow.Stores.Obsidian;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace AgentWorkflow.Composition;

// The only place that names the stores. A new store = one entry in All; its settings, checks and construction live in its module.
public static partial class StoreModules
{
    public const string KindKey = "Store:Kind";
    public const string UnknownSettingCode = "unknown-setting";

    // The pre-module top-level section: no longer read, reported and migrated.
    private const string LegacySection = "Obsidian";

    public static IReadOnlyList<IStoreModule> All { get; } =
    [
        new FileStoreModule(),
        new ObsidianStoreModule(runner => new TracedObsidianRunner(runner), CallTelemetry.GateWaited),
    ];

    public static IReadOnlyList<string> Kinds { get; } = [.. All.Select(m => m.Kind)];

    // Unset = the file store.
    public static string KindOf(IConfiguration config) => config[KindKey] is { Length: > 0 } named ? named : "file";

    /// <summary>The environment variable that sets one declared setting: the section with <c>__</c> for <c>:</c>, then the name.</summary>
    public static string EnvName(IStoreModule module, string setting)
    {
        ArgumentNullException.ThrowIfNull(module);
        return $"{module.Section.Replace(":", "__", StringComparison.Ordinal)}__{setting}";
    }

    // The configuration roots the modules' sections sit under (one entry per root), for the run host to forward.
    public static IReadOnlyList<string> ForwardedPrefixes { get; } = [.. All.Select(m => m.Section.Split(':')[0] + ":").Distinct(StringComparer.Ordinal)];

    // The store as both the item store and its index, and where its plan log goes when `Engine:PlanLogPath` names none (null = it must).
    // Throws OptionsValidationException naming every invalid setting.
    internal static (IStateStore Store, IItemIndex Index, string? PlanLog) Open(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var module = ModuleOf(config);
        var opened = module.Open(Values(config, module));
        if (!opened.IsOk) throw Invalid(opened.Violations.Select(v => v.Message));
        var store = opened.Value!;
        return (store.Store, store.Index, store.PlanLogDefault);
    }

    // The configured store's layout warnings for these parts, without opening it (validate-workflow). Fail: a part it cannot place.
    public static Outcome<IReadOnlyList<Violation>> LayoutWarnings(IConfiguration config, PartLayout layout)
    {
        ArgumentNullException.ThrowIfNull(config);
        // An unknown kind has no layout to warn about; Open reports it.
        var kind = KindOf(config);
        var module = All.FirstOrDefault(m => string.Equals(m.Kind, kind, StringComparison.OrdinalIgnoreCase));
        return module is null ? new Outcome<IReadOnlyList<Violation>>.Ok([]) : module.LayoutWarnings(Values(config, module), layout);
    }

    /// <summary>One warning per configured store key that no module declares, and per leftover top-level key of the pre-module layout (not honoured).</summary>
    public static IReadOnlyList<Violation> UnknownKeys(IConfiguration config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var found = new List<Violation>();
        var root = KindKey[..KindKey.LastIndexOf(':')];
        foreach (var child in config.GetSection(root).GetChildren())
        {
            var known = All.FirstOrDefault(m => string.Equals($"{root}:{child.Key}", m.Section, StringComparison.OrdinalIgnoreCase));
            if (known is null)
            {
                if (!string.Equals($"{root}:{child.Key}", KindKey, StringComparison.OrdinalIgnoreCase))
                    found.Add(Unknown(child.Path, $"{child.Path} is not a store setting; ignored."));
                continue;
            }

            foreach (var setting in child.GetChildren().Where(s => !known.Settings.Any(d => string.Equals(d.Name, s.Key, StringComparison.OrdinalIgnoreCase))))
                found.Add(Unknown(setting.Path, $"{setting.Path} is not a setting of the {known.Kind} store; ignored."));
        }

        foreach (var legacy in config.GetSection(LegacySection).GetChildren())
        {
            var module = LegacyModule();
            found.Add(Unknown(legacy.Path, $"{legacy.Path} is no longer read; set {module.Section}:{legacy.Key}."));
        }

        return found;
    }

    /// <summary>Renames the leftover <c>Obsidian__X</c> / <c>Obsidian:X</c> keys of an env file to the module's env name. A key whose new name is already present is dropped (the new key wins). Returns each (old, new) pair acted on.</summary>
    public static IReadOnlyList<(string Old, string New)> MigrateLegacy(IDictionary<string, string?> envValues)
    {
        ArgumentNullException.ThrowIfNull(envValues);
        var module = LegacyModule();
        var changes = new List<(string Old, string New)>();
        foreach (var old in envValues.Keys.ToList())
        {
            var match = LegacyKey().Match(old);
            if (!match.Success) continue;
            var renamed = EnvName(module, match.Groups[1].Value);
            var value = envValues[old];
            envValues.Remove(old);
            if (!envValues.ContainsKey(renamed)) envValues[renamed] = value;
            changes.Add((old, renamed));
        }

        return changes;
    }

    [GeneratedRegex("^Obsidian(?:__|:)(.+)$")]
    private static partial Regex LegacyKey();

    private static IStoreModule LegacyModule() => All.First(m => m.Section.EndsWith($":{LegacySection}", StringComparison.Ordinal));

    private static IStoreModule ModuleOf(IConfiguration config)
    {
        var kind = KindOf(config);
        return All.FirstOrDefault(m => string.Equals(m.Kind, kind, StringComparison.OrdinalIgnoreCase))
            ?? throw Invalid([$"{KindKey} '{kind}' is unknown. Known: {string.Join(", ", Kinds)}."]);
    }

    // The values the module declares, as configured; unset names are left out so the module's default applies.
    internal static Dictionary<string, string> Values(IConfiguration config, IStoreModule module)
    {
        var section = config.GetSection(module.Section);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var setting in module.Settings)
        {
            if (section[setting.Name] is { } given) values[setting.Name] = given;
        }

        return values;
    }

    private static Violation Unknown(string key, string message) => new(UnknownSettingCode, message, key);

    private static OptionsValidationException Invalid(IEnumerable<string> messages) => new("store", typeof(StoreModules), messages);
}
