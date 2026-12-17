namespace AgentWorkflow.LegacyNotes;

// Names the migrator writes into the log it rebuilds from a legacy `transitions` list.
public static class LegacyNames
{
    // The trigger every rebuilt entry carries. ActionNames.TriggerOf reads it back from the stored name.
    public const string Trigger = "legacy";

    // The stored action name of a rebuilt entry: `<type>:<from>/legacy`, the `<type>:<state>/<trigger>` form the engine writes.
    public static string Action(string type, string from) => $"{type}:{from}/{Trigger}";
}
