using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AgentWorkflow.Infrastructure.Obsidian.Reading;

internal static class YamlValues
{
    public static bool IsNull([NotNullWhen(false)] this YamlNode? node) =>
        node is null
        || node is YamlScalarNode { Style: ScalarStyle.Plain or ScalarStyle.Any, Value: null or "" or "~" or "null" or "Null" or "NULL" };

    // Scalar text; null for absent/null values and for sequences or mappings.
    public static string? Text(this YamlNode? node) =>
        node is YamlScalarNode s && !node.IsNull() ? s.Value : null;

    public static string? NonBlank(this YamlNode? node) => node.Text() is { } t && !string.IsNullOrWhiteSpace(t) ? t : null;

    public static YamlNode? Get(this YamlMappingNode map, string key) =>
        map.Children.FirstOrDefault(c => c.Key is YamlScalarNode { Value: var k } && k == key).Value;

    public static DateTimeOffset? Timestamp(this YamlNode? node) =>
        node.NonBlank() is { } t && DateTimeOffset.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at
            : null;

    // Flow-style text of a value the mapper couldn't read. Budgeted: aliases share nodes, so a full walk can be exponential.
    public static string Raw(this YamlNode node)
    {
        const int MaxLength = 500;
        var builder = new StringBuilder();
        Write(node, builder, MaxLength);
        return builder.Length > MaxLength ? builder.ToString(0, MaxLength) + "…" : builder.ToString();
    }

    private static void Write(YamlNode node, StringBuilder builder, int budget)
    {
        if (builder.Length > budget)
        {
            return;
        }

        switch (node)
        {
            case YamlScalarNode scalar:
                builder.Append(scalar.Value);
                break;
            case YamlSequenceNode sequence:
                builder.Append('[');
                WriteAll(sequence.Children, builder, budget, (n, b) => Write(n, b, budget));
                builder.Append(']');
                break;
            case YamlMappingNode mapping:
                builder.Append('{');
                WriteAll(mapping.Children, builder, budget, (e, b) =>
                {
                    Write(e.Key, b, budget);
                    b.Append(": ");
                    Write(e.Value, b, budget);
                });
                builder.Append('}');
                break;
        }
    }

    private static void WriteAll<T>(IEnumerable<T> items, StringBuilder builder, int budget, Action<T, StringBuilder> write)
    {
        var first = true;
        foreach (var item in items.TakeWhile(_ => builder.Length <= budget))
        {
            builder.Append(first ? "" : ", ");
            write(item, builder);
            first = false;
        }
    }

    public static int? Integer(this YamlNode? node) =>
        node.Text() is { } t && int.TryParse(t, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;
}
