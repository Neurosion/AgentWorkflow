namespace AgentWorkflow.Core.Contracts;

/// <summary>One setting a store reads, declared once. <c>Problem</c> returns why a value is unusable, or null.</summary>
public sealed record StoreSetting(string Name, string? Default, string Description, Func<string, string?>? Problem = null, bool Required = false);

/// <summary>A store opened from settings: the item store, its index, and where its plan log goes when <c>Engine:PlanLogPath</c> names none (null = it must).</summary>
public sealed record OpenedStore(IStateStore Store, IItemIndex Index, string? PlanLogDefault);

/// <summary>A store's settings, validation and construction. Names no store; implementations live with their store.</summary>
public interface IStoreModule
{
    /// <summary>The <c>Store:Kind</c> value that selects this module.</summary>
    string Kind { get; }

    /// <summary>Configuration section holding the settings.</summary>
    string Section { get; }

    IReadOnlyList<StoreSetting> Settings { get; }

    /// <summary>Opens the store from setting values keyed by <see cref="StoreSetting.Name"/>; an absent name takes its default. Fails with every invalid setting.</summary>
    Outcome<OpenedStore> Open(IReadOnlyDictionary<string, string> values);

    /// <summary>Layout warnings for these parts without opening the store; fails for a part it cannot place.</summary>
    Outcome<IReadOnlyList<Violation>> LayoutWarnings(IReadOnlyDictionary<string, string> values, PartLayout layout);
}

/// <summary>Shared setting checks and the validation every module runs before opening.</summary>
public static class SettingChecks
{
    public const string InvalidCode = "invalid-setting";

    private static readonly char[] IllegalFolderChars = ['|', '<', '>', '"', '?', '*', '\0'];

    public static string FullKey(IStoreModule module, StoreSetting setting) => $"{module.Section}:{setting.Name}";

    /// <summary>Value for the setting: given and non-null, else the default.</summary>
    public static string? ValueOf(IReadOnlyDictionary<string, string> values, StoreSetting setting) =>
        values.TryGetValue(setting.Name, out var given) && given is not null ? given : setting.Default;

    /// <summary>Every problem across the module's settings, one violation each; empty when all are usable.</summary>
    public static IReadOnlyList<Violation> Validate(IStoreModule module, IReadOnlyDictionary<string, string> values)
    {
        ArgumentNullException.ThrowIfNull(module);
        ArgumentNullException.ThrowIfNull(values);
        var found = new List<Violation>();
        foreach (var setting in module.Settings)
        {
            var key = FullKey(module, setting);
            var value = ValueOf(values, setting);
            if (setting.Required && string.IsNullOrWhiteSpace(value))
            {
                found.Add(new Violation(InvalidCode, $"{key} is required.", key));
            }
            else if (value is not null && setting.Problem?.Invoke(value) is { } problem)
            {
                found.Add(new Violation(InvalidCode, problem, key));
            }
        }

        return found;
    }

    /// <summary>A positive whole number.</summary>
    public static Func<string, string?> PositiveInteger(string key) =>
        value => int.TryParse(value, out var n) && n >= 1 ? null : $"{key} must be a positive whole number, not '{value}'.";

    /// <summary>A folder relative to its base: not rooted, no <c>..</c>, no characters a folder name cannot hold.</summary>
    public static Func<string, string?> RelativeFolder(string key, bool allowEmpty) => value =>
    {
        if (value.Length == 0) return allowEmpty ? null : $"{key} must not be blank.";
        if (Path.IsPathRooted(value) || value[0] is '/' or '\\' || (value.Length > 1 && value[1] == ':'))
            return $"{key} must be relative, not '{value}'.";
        if (value.Split('/', '\\').Contains("..")) return $"{key} must stay inside its base folder, not '{value}'.";
        if (value.IndexOfAny(IllegalFolderChars) >= 0) return $"{key} holds a character a folder name cannot, in '{value}'.";
        return null;
    };

    /// <summary>A non-blank value.</summary>
    public static Func<string, string?> NotBlank(string key) => value => string.IsNullOrWhiteSpace(value) ? $"{key} must not be blank." : null;
}
