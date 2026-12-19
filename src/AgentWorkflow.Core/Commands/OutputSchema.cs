using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using LateApexEarlySpeed.Json.Schema;
using LateApexEarlySpeed.Json.Schema.Common;
using LateApexEarlySpeed.Json.Schema.Keywords;
using static AgentWorkflow.Core.Commands.OutputValues;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// JSON Schema draft 2020-12, evaluated by LateApexEarlySpeed.Json.Schema: no keyword is handled here.
// Well-formedness is the draft's own metaschema (embedded in MetaSchemas/, applied by the same library).
// Documents never leave the schema: every $ref/$dynamicRef must be '#', '#<anchor>' or '#/<json pointer>' that resolves inside it;
// the library fetches nothing unless asked to, and nothing here asks.
// Library defaults apply: pattern is unanchored, format is asserted, regexes time out.
// Unlike the draft (which ignores them), an unknown keyword is refused so a misspelling cannot silently disable a constraint.
// The known keywords and which of them hold subschemas are read from the embedded vocabulary metaschemas, not listed here.
// Check never throws: bad schema -> Violation `invalid-schema`; bad value -> problem strings "<path>: <problem>".
internal static class OutputSchema
{
    private static readonly string[] MetaSchemaFiles = ["schema", "core", "applicator", "unevaluated", "validation", "meta-data", "format-annotation", "content"];
    private static readonly JsonValidatorOptions Options = new() { DefaultDialect = DialectKind.Draft202012 };
    private static readonly JsonSchemaOptions ListAll = new() { OutputFormat = OutputFormat.List };
    private static readonly Lazy<JsonValidator> Meta = new(BuildMeta, LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<Dictionary<string, Holder>> Keywords = new(BuildKeywords, LazyThreadSafetyMode.ExecutionAndPublication);

    // The aw- vocabulary of workflow parts: its own metaschema, never mixed into the draft keywords, so a move schema cannot use it.
    private const string VocabularyFile = "agentworkflow";
    private static readonly Lazy<JsonValidator> Vocabulary = new(() => new JsonValidator(ReadMeta(VocabularyFile), Options), LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<IReadOnlyList<string>> VocabularyNames = new(BuildVocabularyNames, LazyThreadSafetyMode.ExecutionAndPublication);

    // How a keyword's value holds subschemas: none (data), one schema, an array of schemas, or an object whose values are schemas.
    private enum Holder { Data, One, Array, Map }

    public static Outcome<IReadOnlyList<string>> Check(object? value, object? schema)
    {
        var text = ToJson(schema);
        var bad = Lint(text, null);
        if (bad is not null) return Outcome<IReadOnlyList<string>>.Fail("invalid-schema", bad);
        try
        {
            var result = new JsonValidator(text, Options).Validate(ToJson(value), ListAll);
            return new Outcome<IReadOnlyList<string>>.Ok(Problems(result));
        }
        catch (RegexMatchTimeoutException)
        {
            return new Outcome<IReadOnlyList<string>>.Ok(["$: a pattern did not finish matching in time."]);
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or ArgumentException)
        {
            return Outcome<IReadOnlyList<string>>.Fail("invalid-schema", $"$: {FirstLine(e)}");
        }
    }

    // First well-formedness problem or null. Check runs it first; the loader runs it at load time so validate-workflow sees it.
    public static string? Lint(object? schema) => Lint(ToJson(schema), null);

    // The aw- keywords a part schema may carry at its root (MetaSchemas/agentworkflow.json), in file order.
    public static IReadOnlyList<string> PartKeywords => VocabularyNames.Value;

    // First problem of a workflow part schema or null: a mapping, well formed under draft 2020-12, its aw- keywords at the root
    // only and shaped as the vocabulary says. Any other aw- keyword is an unknown keyword, as a misspelt draft keyword is.
    public static string? LintPart(object? schema)
    {
        var text = ToJson(schema);
        using (var doc = JsonDocument.Parse(text))
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return "$: a part schema must be a mapping.";
        var vocab = Vocabulary.Value.Validate(text, ListAll);
        if (!vocab.IsValid) return Problems(vocab).FirstOrDefault() ?? "$: not a valid part schema.";
        // The validator reads an unknown keyword's object as a subschema, so `aw-message: {enum: "..."}` would fail to compile;
        // the vocabulary check above has already shaped the root aw- keywords.
        if (schema is IReadOnlyDictionary<string, object?> map && map.Keys.Any(k => PartKeywords.Contains(k)))
            return Lint(ToJson(map.Where(kv => !PartKeywords.Contains(kv.Key)).ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal)), PartKeywords);
        return Lint(text, PartKeywords);
    }

    // Problems of a value against a schema Lint or LintPart accepted ("$.path: reason"); empty when it fits. Unknown keywords
    // (the aw- ones) are ignored by the validator, as the draft says.
    public static IReadOnlyList<string> Problems(object? value, object? schema)
    {
        try
        {
            return Problems(new JsonValidator(ToJson(schema), Options).Validate(ToJson(value), ListAll));
        }
        catch (RegexMatchTimeoutException)
        {
            return ["$: a pattern did not finish matching in time."];
        }
    }

    // The failures of a value against a schema Lint or LintPart accepted, keyword by keyword: the `holds` evaluator. A regex that
    // does not finish in time throws RegexMatchTimeoutException; the constraint checker reports it.
    public static IReadOnlyList<SchemaFailure> Failures(object? value, object schema)
    {
        var result = new JsonValidator(ToJson(schema), Options).Validate(ToJson(value), ListAll);
        if (result.IsValid) return [];
        var failures = Live(result.ValidationErrors ?? [])
            .Select(e => new SchemaFailure(e.InstanceLocation.ToString() ?? "", e.Keyword ?? "", e.RelativeKeywordLocation?.ToString() ?? "", e.ErrorMessage ?? ""))
            .ToList();
        return failures.Count > 0 ? failures : [new SchemaFailure("", "", "", "value does not match the schema.")];
    }

    // Patterns in a schema that are not anchored at both ends (JSON Schema `pattern` matches anywhere): "<path>" of each.
    public static IReadOnlyList<string> UnanchoredPatterns(object? schema)
    {
        var found = new List<string>();
        void Walk(object? node, string path)
        {
            switch (node)
            {
                case IReadOnlyDictionary<string, object?> m:
                    foreach (var (k, v) in m)
                    {
                        if (k == "pattern" && v is string p && !(p.StartsWith('^') && p.EndsWith('$'))) found.Add($"{path}.pattern");
                        else if (k is not ("enum" or "const" or "examples" or "default")) Walk(v, $"{path}.{k}");
                    }
                    break;
                case IEnumerable<object?> list:
                    var i = 0;
                    foreach (var v in list) Walk(v, $"{path}[{i++}]");
                    break;
            }
        }
        Walk(schema, "$");
        return found;
    }

    private static string? Lint(string text, IReadOnlyList<string>? rootExtra)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(text);
        }
        catch (JsonException e)
        {
            return $"$: {FirstLine(e)}";
        }
        using (doc)
        {
            if (doc.RootElement.ValueKind is not (JsonValueKind.Object or JsonValueKind.True or JsonValueKind.False))
                return "$: schema must be an object or a boolean.";
            var meta = Meta.Value.Validate(text, ListAll);
            if (!meta.IsValid) return Problems(meta).FirstOrDefault() ?? "$: not a valid JSON Schema.";
            if (KeywordProblem(doc.RootElement, "$", rootExtra) is { } unknown) return unknown;
            if (RefProblem(doc.RootElement, doc.RootElement, "$") is { } refs) return refs;
        }
        try
        {
            _ = new JsonValidator(text, Options);
            return null;
        }
        catch (Exception e) when (e is InvalidOperationException or JsonException or ArgumentException)
        {
            return $"$: {FirstLine(e)}";
        }
    }

    private static string ReadMeta(string name)
    {
        using var s = typeof(OutputSchema).Assembly.GetManifestResourceStream($"AgentWorkflow.Core.Commands.MetaSchemas.{name}.json")
            ?? throw new InvalidOperationException($"embedded metaschema '{name}' is missing");
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    private static JsonValidator BuildMeta()
    {
        var meta = new JsonValidator(ReadMeta(MetaSchemaFiles[0]), Options);
        foreach (var name in MetaSchemaFiles.Skip(1)) meta.AddExternalDocument(ReadMeta(name));
        return meta;
    }

    // Every property of every metaschema is a keyword. A property whose definition points at the metaschema ($dynamicRef "#meta"),
    // at a schemaArray, or is an object whose additionalProperties do, holds subschemas.
    private static Dictionary<string, Holder> BuildKeywords()
    {
        var map = new Dictionary<string, Holder>(StringComparer.Ordinal);
        foreach (var file in MetaSchemaFiles)
        {
            using var doc = JsonDocument.Parse(ReadMeta(file));
            if (!doc.RootElement.TryGetProperty("properties", out var props)) continue;
            foreach (var p in props.EnumerateObject()) map[p.Name] = Classify(p.Value);
        }
        return map;
    }

    private static IReadOnlyList<string> BuildVocabularyNames()
    {
        using var doc = JsonDocument.Parse(ReadMeta(VocabularyFile));
        return [.. doc.RootElement.GetProperty("properties").EnumerateObject().Select(p => p.Name)];
    }

    private static Holder Classify(JsonElement def)
    {
        if (def.ValueKind != JsonValueKind.Object) return Holder.Data;
        if (def.TryGetProperty("$dynamicRef", out var dyn) && dyn.GetString() == "#meta") return Holder.One;
        if (def.TryGetProperty("$ref", out var r) && r.GetString() is { } rs && rs.EndsWith("/schemaArray", StringComparison.Ordinal)) return Holder.Array;
        if (def.TryGetProperty("additionalProperties", out var ap) && ReferencesMeta(ap)) return Holder.Map;
        return Holder.Data;
    }

    private static bool ReferencesMeta(JsonElement node) => node.ValueKind switch
    {
        JsonValueKind.Object => node.EnumerateObject().Any(p => p.Name == "$dynamicRef" ? p.Value.GetString() == "#meta" : ReferencesMeta(p.Value)),
        JsonValueKind.Array => node.EnumerateArray().Any(ReferencesMeta),
        _ => false,
    };

    // First keyword in a schema position that no draft 2020-12 vocabulary defines, or null. Data positions (enum, const, property names...) are not entered.
    // rootExtra: data keywords also allowed at this level only (the aw- vocabulary at a part's root).
    private static string? KeywordProblem(JsonElement schema, string path, IReadOnlyList<string>? rootExtra = null)
    {
        if (schema.ValueKind != JsonValueKind.Object) return null;
        var known = Keywords.Value;
        foreach (var p in schema.EnumerateObject())
        {
            if (rootExtra?.Contains(p.Name) == true) continue;
            if (!known.TryGetValue(p.Name, out var holder)) return $"{path}: unknown keyword '{p.Name}'";
            var at = $"{path}.{p.Name}";
            switch (holder)
            {
                case Holder.One:
                    if (KeywordProblem(p.Value, at) is { } one) return one;
                    break;
                case Holder.Array when p.Value.ValueKind == JsonValueKind.Array:
                    var i = 0;
                    foreach (var item in p.Value.EnumerateArray())
                        if (KeywordProblem(item, $"{at}[{i++}]") is { } inner) return inner;
                    break;
                case Holder.Map when p.Value.ValueKind == JsonValueKind.Object:
                    foreach (var m in p.Value.EnumerateObject())
                        if (KeywordProblem(m.Value, $"{at}.{m.Name}") is { } member) return member;
                    break;
            }
        }
        return null;
    }

    private static List<string> Problems(ValidationResult result)
    {
        var problems = new List<string>();
        if (result.IsValid) return problems;
        var errors = new ErrorIndex(Live(result.ValidationErrors ?? []));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var e in errors.All)
        {
            if (Branch.Of(e) is { } branch && errors.Failed(branch) is not null) continue;
            var line = Collapsed(errors, e) ?? $"{PathOf(e.InstanceLocation.ToString())}: {e.ErrorMessage}";
            if (seen.Add(line)) problems.Add(line);
        }
        if (problems.Count == 0) problems.Add("$: value does not match the schema.");
        return problems;
    }

    // Where an error sits inside an anyOf/oneOf branch: the keyword path of the combinator, its branch number and the instance the error is about.
    private readonly record struct Branch(string Combinator, string Instance)
    {
        public static Branch? Of(ValidationError e) => All(e).Cast<Branch?>().FirstOrDefault();

        // Every anyOf/oneOf branch the error sits in, outermost first.
        public static IEnumerable<Branch> All(ValidationError e)
        {
            var segments = (e.RelativeKeywordLocation?.ToString() ?? "").Split('/');
            for (var i = 1; i < segments.Length - 1; i++)
                if (segments[i] is "anyOf" or "oneOf" && segments[i + 1].Length > 0 && segments[i + 1].All(char.IsAsciiDigit))
                    yield return new Branch(string.Join('/', segments[..(i + 1)]), e.InstanceLocation.ToString() ?? "");
        }
    }

    private static bool IsCombinator(ValidationError e) => e.Keyword is "anyOf" or "oneOf";

    // The errors of one call, indexed once so each lookup is a dictionary hit instead of a rescan of every error.
    private sealed class ErrorIndex
    {
        private readonly Dictionary<(string Keyword, string Instance), ValidationError> failed = new();
        private readonly Dictionary<string, List<ValidationError>> combinatorsAt = new(StringComparer.Ordinal);
        private readonly Dictionary<ValidationError, List<ValidationError>> inside = new();

        public ErrorIndex(IReadOnlyList<ValidationError> errors)
        {
            All = errors;
            foreach (var c in errors.Where(IsCombinator))
            {
                var instance = c.InstanceLocation.ToString() ?? "";
                failed.TryAdd((c.RelativeKeywordLocation?.ToString() ?? "", instance), c);
                if (!combinatorsAt.TryGetValue(instance, out var at)) combinatorsAt[instance] = at = [];
                at.Add(c);
            }
            foreach (var e in errors)
            {
                if (Branch.Of(e) is not { } branch || Failed(branch) is not { } owner) continue;
                if (!inside.TryGetValue(owner, out var list)) inside[owner] = list = [];
                list.Add(e);
            }
        }

        public IReadOnlyList<ValidationError> All { get; }

        // The library's own error for the combinator a branch error belongs to, or null when that combinator passed (the branch was just not the one taken).
        // Several failed instances share one keyword path (array items): the deepest instance containing the error is its combinator.
        public ValidationError? Failed(Branch branch)
        {
            var instance = branch.Instance;
            while (true)
            {
                if (failed.TryGetValue((branch.Combinator, instance), out var found)) return found;
                if (instance.Length == 0) return null;
                var cut = instance.LastIndexOf('/');
                instance = cut < 0 ? "" : instance[..cut];
            }
        }

        public IReadOnlyList<ValidationError> CombinatorsAt(string instance) =>
            combinatorsAt.TryGetValue(instance, out var list) ? list : [];

        public IReadOnlyList<ValidationError> Inside(ValidationError combinator) =>
            inside.TryGetValue(combinator, out var list) ? list : [];
    }

    // Errors that describe the value: those raised inside a branch of any enclosing combinator that passed are dropped.
    private static List<ValidationError> Live(IEnumerable<ValidationError> all)
    {
        var index = new ErrorIndex(all.ToList());
        var live = index.All.Where(e => Branch.All(e).All(branch => index.Failed(branch) is not null)).ToList();
        return live;
    }

    // One line for a value that fits none of its accepted shapes: the value once, each shape once. Every failed combinator on the same
    // value (a field schema and its part's schema both offer shapes) adds its shapes to that line, so the value is never named twice.
    // Null when e is not a failed combinator with branch errors (a oneOf that matched twice has none: the library's own line stands).
    private static string? Collapsed(ErrorIndex errors, ValidationError e)
    {
        if (!IsCombinator(e)) return null;
        var scope = e.InstanceLocation.ToString() ?? "";
        var shapes = new List<string>();
        foreach (var combinator in errors.CombinatorsAt(scope).Where(c => !(Branch.Of(c) is { } outer && errors.Failed(outer) is not null)))
            shapes.AddRange(ShapesOf(errors, combinator));
        return shapes.Count == 0 ? null : $"{PathOf(scope)}: fits none of its accepted shapes: {string.Join(" | ", shapes.Distinct())}";
    }

    // The first error of each branch of a failed combinator, in branch order, with its path relative to the combinator's value.
    private static List<string> ShapesOf(ErrorIndex errors, ValidationError combinator)
    {
        var keyword = combinator.RelativeKeywordLocation?.ToString() ?? "";
        var scope = combinator.InstanceLocation.ToString() ?? "";
        var shapes = new SortedDictionary<int, string>();
        foreach (var inner in errors.Inside(combinator))
        {
            if (ReferenceEquals(inner, combinator)) continue;
            var number = int.Parse(inner.RelativeKeywordLocation!.ToString()![(keyword.Length + 1)..].Split('/')[0], CultureInfo.InvariantCulture);
            if (shapes.ContainsKey(number)) continue;
            var relative = PathOf((inner.InstanceLocation.ToString() ?? "")[scope.Length..]);
            var where = relative == "$" ? "" : relative.TrimStart('$').TrimStart('.') + ": ";
            shapes[number] = where + inner.ErrorMessage;
        }
        return [.. shapes.Values];
    }

    // JSON pointer -> "$.a.b[0]"
    private static string PathOf(string? pointer)
    {
        var path = new StringBuilder("$");
        foreach (var raw in (pointer ?? "").Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var part = Unescape(raw);
            if (part.Length > 0 && part.All(char.IsAsciiDigit)) path.Append('[').Append(part).Append(']');
            else path.Append('.').Append(part);
        }
        return path.ToString();
    }

    private static string Unescape(string segment) =>
        Uri.UnescapeDataString(segment).Replace("~1", "/", StringComparison.Ordinal).Replace("~0", "~", StringComparison.Ordinal);

    // Any "$ref"/"$dynamicRef" string outside the document, or inside it but unresolvable. Library errors for these only surface lazily, when validation reaches them.
    private static string? RefProblem(JsonElement node, JsonElement root, string path)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in node.EnumerateObject())
                {
                    var at = $"{path}.{p.Name}";
                    if (p.Name is "$ref" or "$dynamicRef" && p.Value.ValueKind == JsonValueKind.String)
                    {
                        var problem = ResolveProblem(p.Value.GetString()!, root, at);
                        if (problem is not null) return problem;
                    }
                    else if (RefProblem(p.Value, root, at) is { } nested) return nested;
                }
                return null;
            case JsonValueKind.Array:
                var i = 0;
                foreach (var item in node.EnumerateArray())
                    if (RefProblem(item, root, $"{path}[{i++}]") is { } inner) return inner;
                return null;
            default:
                return null;
        }
    }

    private static string? ResolveProblem(string reference, JsonElement root, string at)
    {
        if (!reference.StartsWith('#'))
            return $"{at}: reference '{reference}' leaves the schema; only references inside the schema document ('#...') are allowed.";
        if (reference.Length == 1) return null;
        if (reference[1] != '/') return HasAnchor(root, reference[1..]) ? null : $"{at}: reference '{reference}' does not resolve: no such anchor.";
        var current = root;
        foreach (var raw in reference[2..].Split('/'))
        {
            var part = Unescape(raw);
            if (current.ValueKind == JsonValueKind.Object && current.TryGetProperty(part, out var next)) current = next;
            else if (current.ValueKind == JsonValueKind.Array && int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < current.GetArrayLength()) current = current[index];
            else return $"{at}: reference '{reference}' does not resolve.";
        }
        return null;
    }

    private static bool HasAnchor(JsonElement node, string name)
    {
        switch (node.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var p in node.EnumerateObject())
                    if (p.Name is "$anchor" or "$dynamicAnchor" && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() == name || HasAnchor(p.Value, name)) return true;
                return false;
            case JsonValueKind.Array:
                return node.EnumerateArray().Any(i => HasAnchor(i, name));
            default:
                return false;
        }
    }

    private static string FirstLine(Exception e) => e.Message.Split('\n')[0].Trim();

    // ---- loosely typed value -> JSON text ----

    private static string ToJson(object? value)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
            Write(w, value, 0);
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void Write(Utf8JsonWriter w, object? value, int depth)
    {
        if (depth > 60)
        {
            w.WriteNullValue();
            return;
        }
        switch (value)
        {
            case null: w.WriteNullValue(); break;
            case string s: w.WriteStringValue(s); break;
            case bool b: w.WriteBooleanValue(b); break;
            case decimal m: w.WriteNumberValue(m); break;
            case double d when !double.IsFinite(d): w.WriteNullValue(); break;
            case float f when !float.IsFinite(f): w.WriteNullValue(); break;
            case ulong u: w.WriteNumberValue(u); break;
            case uint or ushort or byte or int or short or sbyte or long: w.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture)); break;
            case float or double: w.WriteNumberValue(Convert.ToDouble(value, CultureInfo.InvariantCulture)); break;
            default:
                if (Map(value) is { } map)
                {
                    w.WriteStartObject();
                    foreach (var (k, v) in map)
                    {
                        w.WritePropertyName(k);
                        Write(w, v, depth + 1);
                    }
                    w.WriteEndObject();
                }
                else if (List(value) is { } list)
                {
                    w.WriteStartArray();
                    foreach (var item in list) Write(w, item, depth + 1);
                    w.WriteEndArray();
                }
                else w.WriteStringValue(Text(value));
                break;
        }
    }
}
