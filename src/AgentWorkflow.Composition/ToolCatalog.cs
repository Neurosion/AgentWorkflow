using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentWorkflow.Application.Tools;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AgentWorkflow.Composition;

// One tool as every interface sees it: wire name, description, behaviour hints, and the input schema built from the method's own signature.
public sealed record ToolDefinition(string Name, string Description, JsonElement InputSchema, ToolAttribute Hints, Type Owner, AIFunction Function)
{
    // The schema as listed to callers: with the token argument only when the identity source declares it.
    public JsonElement Listed(bool declaresToken) => declaresToken ? WithToken(InputSchema) : InputSchema;

    private static JsonElement WithToken(JsonElement schema)
    {
        var node = JsonNode.Parse(schema.GetRawText())!.AsObject();
        var properties = node["properties"] as JsonObject ?? [];
        properties[ToolArguments.TokenKey] = new JsonObject
        {
            ["type"] = "string",
            ["description"] = "Your identity token; pass it on every call.",
        };
        node["properties"] = properties;
        var required = node["required"] as JsonArray ?? [];
        if (!required.Any(r => r?.GetValue<string>() == ToolArguments.TokenKey))
        {
            required.Add(ToolArguments.TokenKey);
        }

        node["required"] = required;
        return JsonSerializer.SerializeToElement(node);
    }
}

// The tools one launch profile serves, found on the [ToolSet] classes of Application. The single list every interface (MCP server, aw verbs) reads.
public sealed class ToolCatalog
{
    private readonly Dictionary<string, ToolDefinition> _byName;

    public ToolCatalog(ToolProfile profile)
    {
        Profile = profile;
        Definitions = Discover(profile);
        _byName = Definitions.ToDictionary(d => d.Name, StringComparer.Ordinal);
    }

    // The catalog of the profile configured at Server:Profile; an unrecognised value stops startup.
    public static ToolCatalog For(IConfiguration config) => new(ToolProfiles.Parse(config[ToolProfiles.ProfileKey]));

    public ToolProfile Profile { get; }

    public IReadOnlyList<ToolDefinition> Definitions { get; }

    public IReadOnlyCollection<string> Names => _byName.Keys;

    public ToolDefinition? Find(string name) => _byName.GetValueOrDefault(name);

    public static IReadOnlyList<Type> ToolSets(ToolProfile profile) =>
        typeof(ToolSetAttribute).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<ToolSetAttribute>()?.Profile == profile)
            .OrderBy(t => t.FullName, StringComparer.Ordinal)
            .ToList();

    private static List<ToolDefinition> Discover(ToolProfile profile)
    {
        var definitions = new List<ToolDefinition>();
        foreach (var owner in ToolSets(profile))
        {
            foreach (var method in owner.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                if (method.GetCustomAttribute<ToolAttribute>() is not { } hints)
                {
                    continue;
                }

                var function = AIFunctionFactory.Create(
                    method,
                    args => (args.Services ?? throw new InvalidOperationException("The call carries no service provider.")).GetRequiredService(owner),
                    new AIFunctionFactoryOptions
                    {
                        Name = hints.Name,
                        // The reply is already a ToolReply; the default would re-serialise it to JSON.
                        MarshalResult = (result, _, _) => new ValueTask<object?>(result),
                    });
                definitions.Add(new ToolDefinition(hints.Name, Described(method), function.JsonSchema, hints, owner, function));
            }
        }

        return definitions;
    }

    // The tool's own text plus the one sentence that says what an absent reply key means.
    private static string Described(MethodInfo method)
    {
        var own = method.GetCustomAttribute<DescriptionAttribute>()?.Description;
        var result = string.IsNullOrEmpty(own) ? ToolReply.OmissionNote : $"{own} {ToolReply.OmissionNote}";
        return result;
    }
}
