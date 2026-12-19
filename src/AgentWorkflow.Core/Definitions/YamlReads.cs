using System.Globalization;
using System.Text.RegularExpressions;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Definitions;

// Typed accessors over the neutral tree. Every failure carries the YAML path.
internal static class YamlReads
{
    public static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);

    public static string Join(string path, string key) => path.Length == 0 ? key : $"{path}.{key}";

    public static YMap Map(YNode node, string path, params string[] allowed)
    {
        if (node is not YMap map) throw YamlLoadException.At("invalid-value", path, "expected a mapping");
        foreach (var key in map.Items.Keys.Where(k => !allowed.Contains(k)))
            throw YamlLoadException.At("unknown-key", Join(path, key), "unknown key");
        return map;
    }

    public static YNode Req(YMap map, string key, string path) =>
        map.Items.TryGetValue(key, out var node)
            ? node
            : throw YamlLoadException.At("missing-key", path, $"missing key '{key}'");

    public static YNode? Opt(YMap map, string key) => map.Items.GetValueOrDefault(key);

    public static string Str(YNode node, string path) =>
        node is YScalar { Text.Length: > 0 } s ? s.Text : throw YamlLoadException.At("invalid-value", path, "expected a non-empty string");

    public static string? OptStr(YMap map, string key, string path) =>
        Opt(map, key) is { } n ? Str(n, Join(path, key)) : null;

    // Text for people (`description:`): kept verbatim, never trimmed. Blank, null, a list, a map, or a plain number or bool is refused.
    public static string? OptText(YMap map, string key, string path)
    {
        if (Opt(map, key) is not { } node) return null;
        var at = Join(path, key);
        if (node is not YScalar s) throw YamlLoadException.At("invalid-value", at, "expected text");
        if (string.IsNullOrWhiteSpace(s.Text) || (s.Plain && s.Text is "~" or "null" or "Null" or "NULL"))
            throw YamlLoadException.At("invalid-value", at, "description is blank");
        if (s.Plain && IsNumberOrBool(s.Text))
            throw YamlLoadException.At("invalid-value", at, "expected text; quote it to keep it as text");
        return s.Text;
    }

    private static bool IsNumberOrBool(string text) =>
        text.ToLowerInvariant() is "true" or "false"
        || (char.IsAsciiDigit(text[0]) || text[0] is '+' or '-' or '.')
        && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out _);

    public static IReadOnlyList<YNode> Seq(YNode node, string path) =>
        node is YSeq seq ? seq.Items : throw YamlLoadException.At("invalid-value", path, "expected a list");

    public static List<string> StrList(YNode node, string path) =>
        [.. Seq(node, path).Select((n, i) => Str(n, $"{path}[{i}]"))];

    public static int Int(YNode node, string path) =>
        node is YScalar { Plain: true } s && int.TryParse(s.Text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v)
            ? v
            : throw YamlLoadException.At("invalid-value", path, "expected an integer");

    public static bool Bool(YNode node, string path) =>
        node is YScalar { Plain: true } s && bool.TryParse(s.Text, out var v)
            ? v
            : throw YamlLoadException.At("invalid-value", path, "expected true or false");

    // s | m | ms suffix.
    public static TimeSpan Duration(YNode node, string path)
    {
        var text = Str(node, path);
        var (digits, unit) = text switch
        {
            _ when text.EndsWith("ms", StringComparison.Ordinal) => (text[..^2], TimeSpan.FromMilliseconds(1)),
            _ when text.EndsWith('s') => (text[..^1], TimeSpan.FromSeconds(1)),
            _ when text.EndsWith('m') => (text[..^1], TimeSpan.FromMinutes(1)),
            _ => (text, TimeSpan.Zero),
        };
        if (unit == TimeSpan.Zero || !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0)
            throw YamlLoadException.At("invalid-value", path, "expected a positive duration like 500ms, 30s or 2m");
        return unit * n;
    }

    public static void ValidPattern(string pattern, string path)
    {
        try
        {
            _ = new Regex($@"\A(?:{pattern})\z", RegexOptions.CultureInvariant, RegexTimeout);
        }
        catch (ArgumentException e)
        {
            throw YamlLoadException.At("invalid-value", path, $"invalid regex: {e.Message}");
        }
    }
}
