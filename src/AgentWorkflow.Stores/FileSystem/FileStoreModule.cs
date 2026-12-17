using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Stores.FileSystem;

/// <summary>The file store's settings, validation and construction.</summary>
public sealed class FileStoreModule : IStoreModule
{
    public const string RootName = "Root";
    public const string NotesFolderName = "NotesFolder";
    public const string TempFolderName = "TempFolder";
    public const string DefaultTempFolder = ".agentworkflow";

    private const string SectionName = "Store:File";

    public string Kind => "file";

    public string Section => SectionName;

    public IReadOnlyList<StoreSetting> Settings { get; } =
    [
        new(RootName, null, "Absolute folder holding the items. It may be a notes vault: the layout is the same.", AbsoluteExisting($"{SectionName}:{RootName}"), Required: true),
        new(NotesFolderName, "", "Folder under Root for the items; empty keeps them directly in Root.", SettingChecks.RelativeFolder($"{SectionName}:{NotesFolderName}", allowEmpty: true)),
        new(TempFolderName, DefaultTempFolder, "Folder under Root for the plan log.", SettingChecks.RelativeFolder($"{SectionName}:{TempFolderName}", allowEmpty: false)),
    ];

    public Outcome<OpenedStore> Open(IReadOnlyDictionary<string, string> values)
    {
        var problems = SettingChecks.Validate(this, values);
        if (problems.Count > 0) return Outcome.Fail<OpenedStore>(problems);
        var root = Value(values, RootName);
        var notes = Value(values, NotesFolderName);
        var temp = Value(values, TempFolderName);
        var items = Path.GetFullPath(Path.Combine(root, notes));
        var store = new FileStateStore(items);
        var result = Outcome.Ok(new OpenedStore(store, store, Path.Combine(root, temp, "plans")));
        return result;
    }

    public Outcome<IReadOnlyList<Violation>> LayoutWarnings(IReadOnlyDictionary<string, string> values, PartLayout layout) =>
        Outcome.Ok<IReadOnlyList<Violation>>([]);

    private string Value(IReadOnlyDictionary<string, string> values, string name) =>
        SettingChecks.ValueOf(values, Settings.Single(setting => setting.Name == name))!;

    private static Func<string, string?> AbsoluteExisting(string key) => value =>
    {
        if (!Path.IsPathRooted(value)) return $"{key} must be an absolute folder path.";
        return Directory.Exists(value) ? null : $"{key} '{value}' does not exist. Create it, or point Root at an existing folder.";
    };
}
