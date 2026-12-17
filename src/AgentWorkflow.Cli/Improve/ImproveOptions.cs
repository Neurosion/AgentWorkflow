using System.Reflection;
using AgentWorkflow.Core.Contracts;
using Microsoft.Extensions.Configuration;

namespace AgentWorkflow.Cli.Improve;

// Bound from the `Improve` config section. Names no state, trigger, type or role: every one is data the process owner sets.
// Mutable so the configuration binder can fill it; treat as read-only once Validate has passed.
public sealed class ImproveOptions
{
    public const string Section = "Improve";

    // The identity every read and write runs as: a role of the workflow and a lease-free actor name.
    public string Role { get; set; } = "";

    public string Actor { get; set; } = "";

    public DetectOptions Detect { get; set; } = new();

    public IntakeOptions Intake { get; set; } = new();

    public VerifyOptions Verify { get; set; } = new();

    public ThresholdOptions Thresholds { get; set; } = new();

    // Every problem at once, each targeted at its config path.
    public Outcome<ImproveOptions> Validate(ImproveCommandKind command)
    {
        var violations = new List<Violation>();
        Require(violations, Role, nameof(Role));
        Require(violations, Actor, nameof(Actor));
        switch (command)
        {
            case ImproveCommandKind.Detect:
                if (Detect.Types.Count == 0) violations.Add(Invalid("Detect:Types", "Name at least one item type."));
                if (Detect.WindowDays <= 0) violations.Add(Invalid("Detect:WindowDays", $"WindowDays must be greater than 0, was {Detect.WindowDays}."));
                break;
            case ImproveCommandKind.Intake:
                ValidateFlags(violations);
                Require(violations, Intake.ResolveTrigger, "Intake:ResolveTrigger");
                Require(violations, Intake.Anchor.Item, "Intake:Anchor:Item");
                Require(violations, Intake.Anchor.Trigger, "Intake:Anchor:Trigger");
                Require(violations, Intake.Anchor.ChildrenProperty, "Intake:Anchor:ChildrenProperty");
                Require(violations, Intake.ImprovementType, "Intake:ImprovementType");
                Require(violations, Intake.BaselineMetric, "Intake:BaselineMetric");
                Require(violations, Intake.Parts.Title, "Intake:Parts:Title");
                Require(violations, Intake.Parts.Baseline, "Intake:Parts:Baseline");
                Require(violations, Intake.Parts.Evidence, "Intake:Parts:Evidence");
                if (Thresholds.FlagsPerSignature <= 0) violations.Add(Invalid("Thresholds:FlagsPerSignature", "FlagsPerSignature must be greater than 0."));
                break;
            case ImproveCommandKind.Verify:
                ValidateFlags(violations);
                Require(violations, Intake.Parts.Baseline, "Intake:Parts:Baseline");
                Require(violations, Intake.BaselineMetric, "Intake:BaselineMetric");
                Require(violations, Verify.AppliedState, "Verify:AppliedState");
                if (Verify.Window.Days is null && Verify.Window.CompletedItems is null) violations.Add(Invalid("Verify:Window", "Set Days, CompletedItems or both."));
                if (Verify.Window.CompletedItems is not null && (Verify.CompletedTypes.Count == 0 || Verify.CompletedStates.Count == 0))
                {
                    violations.Add(Invalid("Verify:CompletedTypes", "CompletedItems needs CompletedTypes and CompletedStates."));
                }

                break;
        }

        return violations.Count == 0 ? Outcome.Ok(this) : Outcome.Fail<ImproveOptions>(violations);
    }

    // A key under the section that no option reads: the binder would drop it silently, so a misspelt setting would look like a default.
    public static IReadOnlyList<Violation> UnknownKeys(IConfigurationSection section)
    {
        var found = new List<Violation>();
        Walk(section, typeof(ImproveOptions), found);
        return found;
    }

    private static void Walk(IConfigurationSection node, Type type, List<Violation> found)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        var children = node.GetChildren().ToList();
        if (type == typeof(List<string>))
        {
            foreach (var child in children.Where(c => !int.TryParse(c.Key, out _) || c.GetChildren().Any())) found.Add(UnknownKey(child));
            return;
        }

        if (!type.IsClass || type == typeof(string))
        {
            foreach (var child in children) found.Add(UnknownKey(child));
            return;
        }

        foreach (var child in children)
        {
            var property = type.GetProperty(child.Key, BindingFlags.Public | BindingFlags.Instance | BindingFlags.IgnoreCase);
            if (property is null || !property.CanWrite) found.Add(UnknownKey(child));
            else Walk(child, property.PropertyType, found);
        }
    }

    private static Violation UnknownKey(IConfigurationSection key) =>
        Invalid(key.Path[(Section.Length + 1)..], $"{key.Path} is not a setting of the improve command.");

    // A violation about this section, as opposed to one the store or the workflow raised.
    public static bool IsConfig(Violation v) => v.Target?.StartsWith(Section + ":", StringComparison.Ordinal) == true;

    public static Violation Invalid(string path, string message) => new(ViolationCode.Rejected, message, $"{Section}:{path}");

    private void ValidateFlags(List<Violation> violations)
    {
        Require(violations, Intake.FlagType, "Intake:FlagType");
        Require(violations, Intake.FlagOpenState, "Intake:FlagOpenState");
        Require(violations, Intake.SignaturePart, "Intake:SignaturePart");
        if (!TryPattern(Intake.SignaturePattern))
        {
            violations.Add(Invalid("Intake:SignaturePattern", "SignaturePattern must be a valid regular expression."));
        }
    }

    private static bool TryPattern(string pattern)
    {
        try
        {
            _ = new System.Text.RegularExpressions.Regex(pattern);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static void Require(List<Violation> violations, string value, string path)
    {
        if (string.IsNullOrWhiteSpace(value)) violations.Add(Invalid(path, $"{path.Split(':')[^1]} is required."));
    }
}

public enum ImproveCommandKind
{
    Detect,
    Intake,
    Verify,
}

public sealed class DetectOptions
{
    // Item types to report on.
    public List<string> Types { get; set; } = [];

    // Entering any of these states counts as an escalation.
    public List<string> EscalationStates { get; set; } = [];

    // Items with a blocking reconcile finding of one of these codes are listed as skipped, not measured.
    public List<string> SkipReconcileCodes { get; set; } = [];

    public int WindowDays { get; set; } = 14;
}

public sealed class IntakeOptions
{
    public string FlagType { get; set; } = "";

    public string FlagOpenState { get; set; } = "";

    // The part of a flag that holds its signature.
    public string SignaturePart { get; set; } = "";

    // A canonical signature must match this to count; any other flag is listed as unsigned.
    public string SignaturePattern { get; set; } = @"^[^|]+\|[^|]+\|[^|]+$";

    // The move that closes an evidence flag once its improvement is filed or already exists.
    public string ResolveTrigger { get; set; } = "";

    // Improvements are filed as children of Item by firing Trigger on it.
    public AnchorOptions Anchor { get; set; } = new();

    public string ImprovementType { get; set; } = "";

    // The metric name an improvement's baseline records, and that verify expects to read back.
    public string BaselineMetric { get; set; } = "";

    // An existing improvement in one of these states still takes new flags as evidence.
    public List<string> AbsorbStates { get; set; } = [];

    public IntakePartOptions Parts { get; set; } = new();

    public string TitlePrefix { get; set; } = "";
}

public sealed class AnchorOptions
{
    public string Item { get; set; } = "";

    public string Trigger { get; set; } = "";

    // The output property of the trigger's schema that lists the items it files.
    public string ChildrenProperty { get; set; } = "";
}

// The improvement parts intake writes. The signature part is IntakeOptions.SignaturePart, shared with the flag type.
public sealed class IntakePartOptions
{
    // The part that holds an item's title.
    public string Title { get; set; } = "";

    public string Baseline { get; set; } = "";

    public string Evidence { get; set; } = "";
}

public sealed class VerifyOptions
{
    // An improvement is applied when it entered this state; the window counts from its latest entry.
    public string AppliedState { get; set; } = "";

    public WindowOptions Window { get; set; } = new();

    // Items of these types that entered one of these states after the improvement was applied count toward Window.CompletedItems.
    public List<string> CompletedTypes { get; set; } = [];

    public List<string> CompletedStates { get; set; } = [];
}

public sealed class WindowOptions
{
    public int? Days { get; set; }

    public int? CompletedItems { get; set; }
}

public sealed class ThresholdOptions
{
    public int SendBacksPerItem { get; set; } = 3;

    public int StateEntriesPerItem { get; set; } = 3;

    public int EscalationsPerItem { get; set; } = 3;

    public int FlagsPerSignature { get; set; } = 3;

    public int Recurrence { get; set; } = 2;
}
