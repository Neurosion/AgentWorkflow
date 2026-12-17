namespace AgentWorkflow.Core.Contracts;

public enum PartForm
{
    // A plain value: a scalar, a list of them, or any other shape a store keeps as data.
    Inline,
    // A string document: free text a store lays out as it sees fit.
    Section,
    // Entries of an array of objects, one line each by the line template.
    List,
}

// How a part reads as text, independent of any store, from its JSON Schema alone, first match wins. Section: `type: string` with a
// `contentMediaType` key (its value is never read). List: an array of objects with `aw-key`, whose entries are the key plus exactly
// one other string property (line template "{key}: {other}"). Inline otherwise. A title that is not one trimmed line is `part-unplaceable`.
public sealed record PartDisplay(PartDefinition Part, PartForm Form, PartLine? Line)
{
    public const string Unplaceable = "part-unplaceable";

    public static Outcome<PartDisplay> Of(PartDefinition part)
    {
        var type = part.Schema.GetValueOrDefault("type") as string;
        var form = type == "string" && part.Schema.ContainsKey("contentMediaType") ? PartForm.Section
            : PartLine.TemplateOf(part) is not null ? PartForm.List
            : PartForm.Inline;
        PartLine? line = null;
        if (form == PartForm.List)
        {
            var made = PartLine.For(part, PartLine.TemplateOf(part)!);
            if (!made.IsOk) return Outcome<PartDisplay>.Fail(made.Violation!);
            line = made.Value;
        }
        var title = PartLayout.TitleOf(part);
        if (form != PartForm.Inline && (title.Length == 0 || title != title.Trim() || title.Contains('\n') || title.Contains('\r')))
            return Fail(part, $"title '{title}' must be one line without surrounding spaces");
        return new Outcome<PartDisplay>.Ok(new(part, form, line));
    }

    // The part's value as text: a section as written, a list one line per entry, anything else as compact JSON. Null when absent.
    public string? Text(object? value) => value switch
    {
        null => null,
        string s => s,
        _ when Line is not null && PartLine.ListOf(value) is { } entries =>
            string.Join("\n", entries.Select(e => Line.Render(e) is { IsOk: true } r ? r.Value! : System.Text.Json.JsonSerializer.Serialize(e))),
        _ => System.Text.Json.JsonSerializer.Serialize(value),
    };

    private static Outcome<PartDisplay> Fail(PartDefinition part, string why) =>
        Outcome<PartDisplay>.Fail(new Violation(Unplaceable, $"Part '{part.Name}' cannot be laid out: {why}.", part.Name));
}

// The parts a store lays out: every declared part with its schema. Built once at composition from the definition.
public sealed record PartLayout(IReadOnlyList<PartDefinition> Parts)
{
    public static PartLayout Empty { get; } = new([]);

    public static PartLayout Of(PartSet parts) => new([.. parts.Parts.Values]);

    // The part's title, else its name: what a section or list part is called to a reader.
    public static string TitleOf(PartDefinition part) => part.Title ?? part.Name;

    // Every part's display; the first part that cannot be laid out, or two section or list parts sharing a title, fail.
    public Outcome<IReadOnlyList<PartDisplay>> Displays()
    {
        var shown = new List<PartDisplay>();
        foreach (var part in Parts)
        {
            var display = PartDisplay.Of(part);
            if (!display.IsOk) return Outcome<IReadOnlyList<PartDisplay>>.Fail(display.Violation!);
            if (display.Value!.Form != PartForm.Inline && shown.FirstOrDefault(d => d.Form != PartForm.Inline && TitleOf(d.Part) == TitleOf(part)) is { } clash)
                return Outcome<IReadOnlyList<PartDisplay>>.Fail(new Violation(PartDisplay.Unplaceable,
                    $"Parts '{clash.Part.Name}' and '{part.Name}' share the title '{TitleOf(part)}'; titles must be unique.", part.Name));
            shown.Add(display.Value);
        }
        return new Outcome<IReadOnlyList<PartDisplay>>.Ok(shown);
    }

    // The section or list part a title or a part name names, title first. Null when none does.
    public static PartDisplay? Find(IReadOnlyList<PartDisplay> displays, string name) =>
        displays.FirstOrDefault(d => d.Form != PartForm.Inline && TitleOf(d.Part) == name) ?? displays.FirstOrDefault(d => d.Part.Name == name);
}

// A store that lays parts out itself (where each part lives, how it is formatted). Called once at composition, before any read or
// write. Fail: a part it cannot place (`part-unplaceable`), so the server does not start. Ok: warnings for the author, never refusals.
public interface IPartPlacer
{
    Outcome<IReadOnlyList<Violation>> Place(PartLayout layout);
}
