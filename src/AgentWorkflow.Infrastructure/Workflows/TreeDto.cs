using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentWorkflow.Infrastructure.Workflows;

// The tree format: state → action → target. Deserialized after the schema passed, then expanded by TreeCompiler.
internal sealed class TreeDto
{
    public string? Id { get; init; }

    public string? FlagType { get; init; }

    public string? FindingType { get; init; }

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Roles { get; init; } = [];

    [JsonConverter(typeof(RoleSetsConverter))]
    public Dictionary<string, IReadOnlyList<string>> RoleSets { get; init; } = [];

    public Dictionary<string, TreeActionDto?> Actions { get; init; } = [];

    public Dictionary<string, TreeTypeDto> Types { get; init; } = [];

    public CascadeDto? Cascade { get; init; }

    // name → text | number | flag
    public Dictionary<string, string> Fields { get; init; } = [];

    public List<ChildRuleDto> Children { get; init; } = [];

    public RollupsDto Rollups { get; init; } = new();

    // name → globs, for the scope-within / scope-outside guards.
    [JsonConverter(typeof(RoleSetsConverter))]
    public Dictionary<string, IReadOnlyList<string>> PathSets { get; init; } = [];

    public List<LinkDto> Links { get; init; } = [];
}

internal sealed class TreeTypeDto
{
    public string? IdSuffix { get; init; }

    public bool FileScope { get; init; }

    public string? Initial { get; init; }

    public Dictionary<string, TreeStateDto?> States { get; init; } = [];

    public List<DerivedDto> Derived { get; init; } = [];
}

internal sealed class TreeStateDto
{
    public string? Kind { get; init; }

    public bool SatisfiesDependencies { get; init; }

    public bool SatisfiesSiblings { get; init; }

    public ContextDto? Context { get; init; }

    public TreeOutputDto? Output { get; init; }

    // Per-role defaults for the state: only context and output.
    public Dictionary<string, TreeStateRoleDto> As { get; init; } = [];

    public Dictionary<string, TreeActionDto?> Actions { get; init; } = [];
}

internal sealed class TreeStateRoleDto
{
    public ContextDto? Context { get; init; }

    public TreeOutputDto? Output { get; init; }
}

internal sealed class ContextDto
{
    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Sections { get; init; } = [];

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Parent { get; init; } = [];
}

// The keys an action body may set; null means "not set here", so a per-role override replaces only what it names.
internal class TreeActionBodyDto
{
    public string? To { get; init; }

    public Dictionary<string, JsonElement>? When { get; init; }

    public Dictionary<string, JsonElement>? Guards { get; init; }

    public TreeOutputDto? Output { get; init; }

    public List<EffectDto>? Effects { get; init; }

    public List<TreeRunDto>? Before { get; init; }

    public List<TreeRunDto>? After { get; init; }

    public JsonElement? Lease { get; init; }

    public bool? KeepLease { get; init; }

    public bool? KeepAssignee { get; init; }
}

internal sealed class TreeActionDto : TreeActionBodyDto
{
    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string>? Roles { get; init; }

    public Dictionary<string, TreeActionBodyDto?> As { get; init; } = [];

    public string? Uses { get; init; }
}

[JsonConverter(typeof(TreeRunConverter))]
internal sealed record TreeRunDto(string Command, Dictionary<string, string> With);

internal sealed class TreeOutputDto
{
    public string? Schema { get; init; }

    public Dictionary<string, string>? Sections { get; init; }

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string>? Activities { get; init; }

    [JsonConverter(typeof(ResolvesConverter))]
    public IReadOnlyList<ResolveDto>? Resolves { get; init; }

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string>? Relations { get; init; }

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string>? Children { get; init; }

    [JsonConverter(typeof(FeedbackConverter))]
    public FeedbackDto? Feedback { get; init; }
}

// A command name, or {command, with}.
internal sealed class TreeRunConverter : JsonConverter<TreeRunDto>
{
    public override TreeRunDto Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.String)
        {
            return new(reader.GetString()!, []);
        }

        var run = JsonSerializer.Deserialize<RunDto>(ref reader, options)!;
        return new(run.Command, run.With);
    }

    public override void Write(Utf8JsonWriter writer, TreeRunDto value, JsonSerializerOptions options) =>
        throw new NotSupportedException();
}

internal sealed class RoleSetsConverter : JsonConverter<Dictionary<string, IReadOnlyList<string>>>
{
    public override Dictionary<string, IReadOnlyList<string>> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var sets = new Dictionary<string, IReadOnlyList<string>>();
        var names = new NamesConverter();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var key = reader.GetString()!;
            reader.Read();
            sets[key] = names.Read(ref reader, typeof(IReadOnlyList<string>), options);
        }

        return sets;
    }

    public override void Write(Utf8JsonWriter writer, Dictionary<string, IReadOnlyList<string>> value, JsonSerializerOptions options) =>
        throw new NotSupportedException();
}
