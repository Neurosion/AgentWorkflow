namespace AgentWorkflow.Application.Tools;

// Which tool surface a process serves, fixed at launch: agents work items, operators run the workflow.
public enum ToolProfile
{
    Agent,
    Operator,
}

// Marks a class whose [Tool] methods are the working surface of one launch profile; every interface lists them from here.
[AttributeUsage(AttributeTargets.Class)]
public sealed class ToolSetAttribute(ToolProfile profile) : Attribute
{
    public ToolProfile Profile { get; } = profile;
}

// One tool: its wire name and the behaviour hints a client may show. An unset hint is not sent, so it stays "unspecified" rather than false.
[AttributeUsage(AttributeTargets.Method)]
public sealed class ToolAttribute : Attribute
{
    private bool? _readOnly;
    private bool? _destructive;
    private bool? _idempotent;
    private bool? _openWorld;

    public string Name { get; set; } = "";

    public bool ReadOnly
    {
        get => _readOnly ?? false;
        set => _readOnly = value;
    }

    public bool Destructive
    {
        get => _destructive ?? false;
        set => _destructive = value;
    }

    public bool Idempotent
    {
        get => _idempotent ?? false;
        set => _idempotent = value;
    }

    public bool OpenWorld
    {
        get => _openWorld ?? false;
        set => _openWorld = value;
    }

    public bool? ReadOnlyHint => _readOnly;

    public bool? DestructiveHint => _destructive;

    public bool? IdempotentHint => _idempotent;

    public bool? OpenWorldHint => _openWorld;
}
