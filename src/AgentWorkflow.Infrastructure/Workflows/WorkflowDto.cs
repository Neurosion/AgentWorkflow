using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentWorkflow.Infrastructure.Workflows;

// YAML shape, deserialized only after the schema passed. Nullable where the file may omit a key the Domain requires.
internal sealed class WorkflowDto
{
    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.KebabCaseLower,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    public string? Id { get; init; }

    public string? FlagType { get; init; }

    public string? FindingType { get; init; }

    public Dictionary<string, ItemTypeDto> Types { get; init; } = [];

    public CascadeDto? Cascade { get; init; }

    public List<ChildRuleDto> Children { get; init; } = [];

    public RollupsDto Rollups { get; init; } = new();
}

internal sealed class ItemTypeDto
{
    public string? IdSuffix { get; init; }

    public bool FileScope { get; init; }

    public string? Initial { get; init; }

    [JsonConverter(typeof(StateListConverter))]
    public IReadOnlyList<StateDto> States { get; init; } = [];

    public List<TransitionDto> Transitions { get; init; } = [];

    public List<StageDto> Stages { get; init; } = [];

    public List<DerivedDto> Derived { get; init; } = [];
}

internal sealed class StateDto
{
    public string Name { get; init; } = "";

    public string? Kind { get; init; }

    public bool SatisfiesDependencies { get; init; }

    public bool SatisfiesSiblings { get; init; }
}

internal sealed class TransitionDto
{
    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> From { get; init; } = [];

    public string? To { get; init; }

    public bool ReturnToOrigin { get; init; }

    public string Trigger { get; init; } = "";

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Roles { get; init; } = [];

    public Dictionary<string, JsonElement>? When { get; init; }

    public List<GuardDto> Guards { get; init; } = [];

    public List<EffectDto> Effects { get; init; } = [];

    public List<RunDto> Run { get; init; } = [];

    public List<RunDto> After { get; init; } = [];

    public bool KeepLease { get; init; }

    // Set by TreeCompiler: the transition already carries its own output, lease and context, so the mapper skips the stage lookup.
    public bool Compiled { get; init; }

    public bool OnExpiry { get; init; }

    // YAML path of the tree action this came from, for load errors.
    public string? Path { get; init; }

    public bool Claim { get; init; }

    public string? Lease { get; init; }

    public ContextDto? Context { get; init; }

    public OutputDto? Output { get; init; }

    public string? OutputSchema { get; init; }

    public ReviewDto? Review { get; init; }
}

internal sealed class RunDto
{
    public string Command { get; init; } = "";

    public Dictionary<string, string> With { get; init; } = [];
}

internal sealed class EffectDto
{
    public string Target { get; init; } = "";

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Types { get; init; } = [];

    public SelectorDto? States { get; init; }

    public string? Relation { get; init; }

    public RecordDto? Record { get; init; }

    // Field → expression; field names are checked by the Domain so errors name the effect.
    public Dictionary<string, JsonElement> Set { get; init; } = [];
}

internal sealed record RecordDto(string Kind, string Outcome, string? Note = null);

internal sealed class GuardDto
{
    public string Name { get; init; } = "";

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Args { get; init; } = [];
}

internal sealed class StageDto
{
    public string State { get; init; } = "";

    public string Role { get; init; } = "";

    public string? Lease { get; init; }

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Projection { get; init; } = [];

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> ParentProjection { get; init; } = [];

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> ParentStates { get; init; } = [];

    public string? OutputSchema { get; init; }

    public OutputDto Output { get; init; } = new();

    public ReviewDto? Review { get; init; }
}

internal sealed class OutputDto
{
    public Dictionary<string, string> Sections { get; init; } = [];

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Activities { get; init; } = [];

    [JsonConverter(typeof(ResolvesConverter))]
    public IReadOnlyList<ResolveDto> Resolves { get; init; } = [];

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Relations { get; init; } = [];

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Children { get; init; } = [];
}

internal sealed class ReviewDto
{
    [JsonConverter(typeof(FeedbackConverter))]
    public FeedbackDto? Feedback { get; init; }

    public string? ActivityKind { get; init; }
}

// Mode alone, or child items naming their finding type.
internal sealed record FeedbackDto(string Mode, string? FindingType);

internal sealed class DerivedDto
{
    public string Name { get; init; } = "";

    public string? State { get; init; }

    public List<ConditionDto> When { get; init; } = [];
}

// Either an activity condition or a children condition; the schema admits exactly one shape.
internal sealed class ConditionDto : IQuantified
{
    public string? Activity { get; init; }

    public string? Outcome { get; init; }

    public bool Unresolved { get; init; }

    public string? Lease { get; init; }

    public string? Child { get; init; }

    public SelectorDto? AllIn { get; init; }

    public SelectorDto? AnyIn { get; init; }

    public SelectorDto? NoneIn { get; init; }
}

internal sealed class ChildRuleDto
{
    public string Parent { get; init; } = "";

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Child { get; init; } = [];
}

internal sealed class CascadeDto
{
    public int? MaxSteps { get; init; }
}

internal sealed class RollupsDto
{
    public List<GateDto> Gates { get; init; } = [];

    public List<AdvanceDto> Advances { get; init; } = [];
}

internal sealed class GateDto : IQuantified
{
    public string Parent { get; init; } = "";

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> To { get; init; } = [];

    [JsonConverter(typeof(NamesConverter))]
    public IReadOnlyList<string> Child { get; init; } = [];

    public SelectorDto? AllIn { get; init; }

    public SelectorDto? AnyIn { get; init; }

    public SelectorDto? NoneIn { get; init; }

    public int Min { get; init; }
}

internal sealed class AdvanceDto
{
    public string Child { get; init; } = "";

    public SelectorDto? States { get; init; }

    public string Parent { get; init; } = "";

    public string Trigger { get; init; } = "";
}

// The quantifier is the key (all-in / any-in / none-in) that holds the selector.
internal interface IQuantified
{
    SelectorDto? AllIn { get; }

    SelectorDto? AnyIn { get; }

    SelectorDto? NoneIn { get; }
}

// States of one type, or a state class.
[JsonConverter(typeof(SelectorConverter))]
internal sealed record SelectorDto(IReadOnlyList<string>? States, string? Class);

internal sealed record ResolveDto(string Kind, string? Cite = null);

// A bare kind, one {kind, cite} entry, or a list of either.
internal sealed class ResolvesConverter : JsonConverter<IReadOnlyList<ResolveDto>>
{
    public override IReadOnlyList<ResolveDto> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            return [One(ref reader, options)];
        }

        var entries = new List<ResolveDto>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            entries.Add(One(ref reader, options));
        }

        return entries;
    }

    private static ResolveDto One(ref Utf8JsonReader reader, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String ? new(reader.GetString()!) : JsonSerializer.Deserialize<ResolveDto>(ref reader, options)!;

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<ResolveDto> value, JsonSerializerOptions options) =>
        throw new NotSupportedException();
}

internal sealed class NamesConverter : JsonConverter<IReadOnlyList<string>>
{
    public override IReadOnlyList<string> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
            ? [reader.GetString()!]
            : JsonSerializer.Deserialize<List<string>>(ref reader, options)!;

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<string> value, JsonSerializerOptions options) =>
        throw new NotSupportedException();
}

// A bare name is a normal state.
internal sealed class StateListConverter : JsonConverter<IReadOnlyList<StateDto>>
{
    public override IReadOnlyList<StateDto> Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var states = new List<StateDto>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            states.Add(reader.TokenType == JsonTokenType.String
                ? new StateDto { Name = reader.GetString()! }
                : JsonSerializer.Deserialize<StateDto>(ref reader, options)!);
        }

        return states;
    }

    public override void Write(Utf8JsonWriter writer, IReadOnlyList<StateDto> value, JsonSerializerOptions options) =>
        throw new NotSupportedException();
}

internal sealed class SelectorConverter : JsonConverter<SelectorDto>
{
    public override SelectorDto Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.StartObject
            ? new(null, JsonSerializer.Deserialize<ClassDto>(ref reader, options)!.Class)
            : new(new NamesConverter().Read(ref reader, typeof(IReadOnlyList<string>), options), null);

    public override void Write(Utf8JsonWriter writer, SelectorDto value, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    private sealed class ClassDto
    {
        public string Class { get; init; } = "";
    }
}

internal sealed class FeedbackConverter : JsonConverter<FeedbackDto>
{
    public override FeedbackDto Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.String
            ? new(reader.GetString()!, null)
            : new(FeedbackModes.ChildItems, JsonSerializer.Deserialize<ChildItemsDto>(ref reader, options)!.ChildItems);

    public override void Write(Utf8JsonWriter writer, FeedbackDto value, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    private sealed class ChildItemsDto
    {
        public string ChildItems { get; init; } = "";
    }
}
