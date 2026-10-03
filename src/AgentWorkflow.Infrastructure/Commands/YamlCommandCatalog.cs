using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Commands;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Workflows;
using Json.Schema;

namespace AgentWorkflow.Infrastructure.Commands;

// The command allowlist, read from a YAML file: YAML, schema, specs, per-command checks; all-or-nothing.
public sealed partial class YamlCommandCatalog : ICommandCatalog
{
    private const string Resource = "AgentWorkflow.Infrastructure.Commands.commands.schema.json";
    private const int MaxLength = 256_000;
    private const int MaxDepth = 32;
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);
    private static readonly Lazy<JsonSchema> Schema = new(Load);

    private readonly IReadOnlyDictionary<string, CommandSpec> _commands;

    private readonly IReadOnlyDictionary<string, IReadOnlyList<string>> _missing;

    private YamlCommandCatalog(IReadOnlyDictionary<string, CommandSpec> commands, IReadOnlyDictionary<string, IReadOnlyList<string>> missing)
    {
        _commands = commands;
        _missing = missing;
    }

    public static YamlCommandCatalog Empty { get; } = new(new Dictionary<string, CommandSpec>(), new Dictionary<string, IReadOnlyList<string>>());

    public CommandSpec? Find(string name) => _commands.GetValueOrDefault(name);

    public IReadOnlyList<string> Missing(string name) => _missing.GetValueOrDefault(name) ?? [];

    public static Outcome<YamlCommandCatalog> Load(string path, CommandHost? host = null) =>
        Parse(File.ReadAllText(Path.GetFullPath(path)), host);

    // Structural problems fail the load. A command whose requirements are missing on this host stays declared but
    // unavailable: only a workflow that uses it is refused (see DefinitionMapper).
    public static Outcome<YamlCommandCatalog> Parse(string yaml, CommandHost? host = null)
    {
        host ??= CommandHost.Process(hasRepo: false);
        var parsed = YamlTree.Parse(yaml, MaxLength, MaxDepth, "Command catalog");
        if (parsed is Outcome<YamlTree>.Failed malformed)
        {
            return Outcome.Fail<YamlCommandCatalog>(malformed.Violations);
        }

        var tree = ((Outcome<YamlTree>.Ok)parsed).Value;
        var shape = SchemaErrors.Of(Schema.Value, tree.Root).Select(e => tree.Locate(e.Pointer, e.Message)).ToList();
        if (shape.Count > 0)
        {
            return Outcome.Fail<YamlCommandCatalog>(shape);
        }

        var specs = new Dictionary<string, CommandSpec>(StringComparer.Ordinal);
        var missing = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var violations = new List<Violation>();
        var root = YamlPath.Key(YamlPath.Root, "commands");
        foreach (var entry in tree.Root.GetProperty("commands").EnumerateObject())
        {
            var at = YamlPath.Key(root, entry.Name);
            var spec = Map(entry.Name, entry.Value);
            var problems = CommandSpecValidator.Problems(spec)
                .Concat(Name().IsMatch(entry.Name) ? [] : ["name must be letters, digits, '_' or '-'."]);
            violations.AddRange(problems.Select(p => tree.At(at, ViolationCode.SchemaInvalid, p)));
            var absent = host.Missing(spec);
            if (absent.Count == 0)
            {
                specs[entry.Name] = spec;
            }
            else
            {
                missing[entry.Name] = absent;
            }
        }

        return violations.Count == 0 ? Outcome.Ok(new YamlCommandCatalog(specs, missing)) : Outcome.Fail<YamlCommandCatalog>(violations);
    }

    private static CommandSpec Map(string name, JsonElement c)
    {
        var exe = c.GetProperty("executable");
        var (executable, args) = exe.ValueKind == JsonValueKind.String
            ? (exe.GetString()!, new List<ArgSpec>())
            : (exe.GetProperty("name").GetString()!, exe.TryGetProperty("args", out var list) ? list.EnumerateArray().Select(Arg).ToList() : []);
        return new(
            name,
            executable,
            args,
            c.TryGetProperty("inputs", out var inputs) ? inputs.EnumerateObject().ToDictionary(i => i.Name, i => Input(i.Value)) : [],
            c.TryGetProperty("working-directory", out var cwd) ? cwd.GetString() : null,
            c.TryGetProperty("timeout", out var t) ? Duration(t.GetString()!) : DefaultTimeout,
            c.TryGetProperty("max-output", out var max) ? max.GetInt32() : 4000,
            c.TryGetProperty("records", out var r) ? r.GetString() : null,
            c.TryGetProperty("env", out var vars) ? vars.EnumerateArray().Select(Env).ToList() : [],
            c.TryGetProperty("unless", out var unless) ? unless.GetProperty("exists").GetString() : null);
    }

    private static ArgSpec Arg(JsonElement a)
    {
        if (a.ValueKind == JsonValueKind.String)
        {
            return new([a.GetString()!], null);
        }

        var negate = a.TryGetProperty("unless", out var unless);
        var cond = negate ? unless : a.GetProperty("if");
        var when = cond.ValueKind == JsonValueKind.String
            ? new ArgCondition(cond.GetString()!, null, negate)
            : new(cond.GetProperty("input").GetString()!, cond.GetProperty("equals").GetString(), negate);
        return new([.. a.GetProperty("args").EnumerateArray().Select(x => x.GetString()!)], when);
    }

    private static InputSpec Input(JsonElement i) =>
        i.ValueKind == JsonValueKind.String
            ? new(i.GetString()!, true, null)
            : new(
                i.GetProperty("pattern").GetString()!,
                !i.TryGetProperty("required", out var req) || req.GetBoolean(),
                i.TryGetProperty("default", out var d) ? d.GetString() : null);

    private static EnvVar Env(JsonElement e)
    {
        if (e.ValueKind == JsonValueKind.String)
        {
            return new(e.GetString()!, null, null);
        }

        var entry = e.EnumerateObject().Single();
        return entry.Value.ValueKind == JsonValueKind.String
            ? new(entry.Name, entry.Value.GetString(), null)
            : new(entry.Name, null, entry.Value.GetProperty("from").GetString());
    }

    private static TimeSpan Duration(string text)
    {
        var m = DurationText().Match(text);
        var n = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
        return m.Groups[2].Value switch
        {
            "ms" => TimeSpan.FromMilliseconds(n),
            "s" => TimeSpan.FromSeconds(n),
            "m" => TimeSpan.FromMinutes(n),
            _ => TimeSpan.FromHours(n),
        };
    }

    private static JsonSchema Load()
    {
        using var stream = typeof(YamlCommandCatalog).Assembly.GetManifestResourceStream(Resource)
            ?? throw new InvalidOperationException($"Embedded resource '{Resource}' is missing.");
        using var reader = new StreamReader(stream);
        return JsonSchema.FromText(reader.ReadToEnd(), new BuildOptions { SchemaRegistry = new SchemaRegistry() });
    }

    [GeneratedRegex(@"^([0-9]+)(ms|s|m|h)$")]
    private static partial Regex DurationText();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_-]*$")]
    private static partial Regex Name();
}
