using System.Text.RegularExpressions;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Cli.Improve;

public sealed record FiledImprovement(string Signature, IReadOnlyList<string> Evidence, IReadOnlyList<string> Created);

public sealed record AbsorbedFlags(string Signature, IReadOnlyList<string> Resolved);

public sealed record IntakeReport(
    IReadOnlyList<FiledImprovement> Filed, IReadOnlyList<string> Existing, IReadOnlyList<AbsorbedFlags> Absorbed, IReadOnlyList<string> Unsigned);

// The measured value an improvement is judged against once it is applied: how many open flags carried its signature when it was filed.
public sealed record Baseline(string Metric, string Signature, int Count, string At);

// Groups open flags by signature. At the threshold it files one improvement per signature under the anchor and resolves the
// evidence flags; an improvement that already exists is never filed twice. Names no state, trigger, type or part: options do.
// A run that failed after filing (before every evidence flag was resolved) is finished by the next one: flags an existing improvement
// already lists as evidence are resolved without counting toward the threshold, and nothing is filed again.
public static class Intake
{
    private const string EvidenceSeparator = "\n";

    public static async Task<Outcome<IntakeReport>> RunAsync(
        IImproveStore store, ImproveOptions options, DateTimeOffset now, ImproveRetry retry, CancellationToken ct)
    {
        var intake = options.Intake;
        var anchor = await CheckAnchor(store, intake, ct);
        if (!anchor.IsOk) return Outcome.Fail<IntakeReport>(anchor.Violations);

        var grouped = await GroupOpenFlags(store, intake, ct);
        if (!grouped.IsOk) return Outcome.Fail<IntakeReport>(grouped.Violations);
        var (groups, unsigned) = grouped.Value;

        var filed = new List<FiledImprovement>();
        var existing = new List<string>();
        var absorbed = new List<AbsorbedFlags>();
        foreach (var (signature, openFlags) in groups)
        {
            var evidence = openFlags;
            var left = await ResolveLeftovers(store, intake, options.Verify.AppliedState, signature, evidence, ct);
            if (!left.IsOk) return Outcome.Fail<IntakeReport>(left.Violations);
            if (left.Value!.Count > 0)
            {
                absorbed.Add(new AbsorbedFlags(signature, left.Value));
                evidence = [.. evidence.Except(left.Value)];
            }

            if (evidence.Count < options.Thresholds.FlagsPerSignature) continue;
            var resolvable = await CheckResolvable(store, intake, evidence[0], ct);
            if (!resolvable.IsOk) return Outcome.Fail<IntakeReport>(resolvable.Violations);

            var result = await retry.RunAsync(() => FileOrFind(store, intake, signature, evidence, now, ct), ct);
            if (!result.IsOk) return Outcome.Fail<IntakeReport>(result.Violations);
            switch (result.Value)
            {
                case Filed f:
                    var closed = await Resolve(store, intake, evidence, ct);
                    if (!closed.IsOk) return Outcome.Fail<IntakeReport>(closed.Violations);
                    filed.Add(new FiledImprovement(signature, evidence, f.Created));
                    break;
                case Found hit when intake.AbsorbStates.Contains(hit.State):
                    var absorbedClose = await Resolve(store, intake, evidence, ct);
                    if (!absorbedClose.IsOk) return Outcome.Fail<IntakeReport>(absorbedClose.Violations);
                    absorbed.Add(new AbsorbedFlags(signature, evidence));
                    break;
                default:
                    existing.Add(signature);
                    break;
            }
        }

        return Outcome.Ok(new IntakeReport(filed, existing, absorbed, unsigned));
    }

    private abstract record Step;

    private sealed record Filed(IReadOnlyList<string> Created) : Step;

    private sealed record Found(string State) : Step;

    private static async Task<Outcome<IReadOnlyList<ItemRef>>> FindImprovement(IImproveStore store, IntakeOptions intake, string signature, CancellationToken ct) =>
        await store.QueryAsync(
            new ItemQuery(intake.ImprovementType, Parent: intake.Anchor.Item, PartMatch: (intake.SignaturePart, Signatures.ExactMatchPattern(signature))), ct);

    // Open flags that the signature's improvement already lists as evidence: an earlier run filed it and stopped before resolving them.
    // An improvement in the applied state is skipped: verify counts open flags with its signature as recurrences, so a flag still open
    // after the fix was applied has to stay open for it, not be closed here as a leftover.
    private static async Task<Outcome<IReadOnlyList<string>>> ResolveLeftovers(
        IImproveStore store, IntakeOptions intake, string appliedState, string signature, IReadOnlyList<string> openFlags, CancellationToken ct)
    {
        var hits = await FindImprovement(store, intake, signature, ct);
        if (!hits.IsOk) return Outcome.Fail<IReadOnlyList<string>>(hits.Violations);

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var hit in hits.Value!.Where(h => h.State != appliedState))
        {
            var recorded = await store.PartAsync(hit.Id, intake.Parts.Evidence, ct);
            if (!recorded.IsOk) return Outcome.Fail<IReadOnlyList<string>>(recorded.Violations);
            ids.UnionWith(recorded.Value!.Split(EvidenceSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }

        var leftovers = openFlags.Where(ids.Contains).ToList();
        if (leftovers.Count == 0) return Outcome.Ok<IReadOnlyList<string>>([]);

        var resolvable = await CheckResolvable(store, intake, leftovers[0], ct);
        if (!resolvable.IsOk) return Outcome.Fail<IReadOnlyList<string>>(resolvable.Violations);
        var closed = await Resolve(store, intake, leftovers, ct);
        return closed.IsOk ? Outcome.Ok<IReadOnlyList<string>>(leftovers) : Outcome.Fail<IReadOnlyList<string>>(closed.Violations);
    }

    private static async Task<Outcome<Step>> FileOrFind(
        IImproveStore store, IntakeOptions intake, string signature, IReadOnlyList<string> evidence, DateTimeOffset now, CancellationToken ct)
    {
        var hits = await FindImprovement(store, intake, signature, ct);
        if (!hits.IsOk) return Outcome.Fail<Step>(hits.Violations);
        if (hits.Value!.Count > 0) return Outcome.Ok<Step>(new Found(hits.Value[0].State));

        var baseline = new Baseline(intake.BaselineMetric, signature, evidence.Count, ImproveJson.Stamp(now));
        var entry = new NewItem(
            intake.ImprovementType,
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                [intake.Parts.Title] = $"{intake.TitlePrefix}{signature}",
                [intake.SignaturePart] = signature,
                [intake.Parts.Baseline] = ImproveJson.Compact(baseline),
                [intake.Parts.Evidence] = string.Join(EvidenceSeparator, evidence),
            });
        var created = await store.FileAsync(intake.Anchor.Item, intake.Anchor.Trigger, intake.Anchor.ChildrenProperty, entry, ct);
        return created.IsOk ? Outcome.Ok<Step>(new Filed(created.Value!)) : Outcome.Fail<Step>(created.Violations);
    }

    private static async Task<Outcome<bool>> CheckAnchor(IImproveStore store, IntakeOptions intake, CancellationToken ct)
    {
        var read = await store.GetAsync(intake.Anchor.Item, ct);
        if (!read.IsOk)
        {
            return read.Violation!.Code == ViolationCode.NotFound
                ? Outcome.Fail<bool>(ImproveOptions.Invalid("Intake:Anchor:Item", $"anchor item not found: {intake.Anchor.Item}"))
                : Outcome.Fail<bool>(read.Violations);
        }

        return read.Value!.PermittedTriggers.Contains(intake.Anchor.Trigger)
            ? Outcome.Ok(true)
            : Outcome.Fail<bool>(ImproveOptions.Invalid("Intake:Anchor:Trigger", $"trigger '{intake.Anchor.Trigger}' not permitted on anchor {intake.Anchor.Item}"));
    }

    private static async Task<Outcome<bool>> CheckResolvable(IImproveStore store, IntakeOptions intake, string flagId, CancellationToken ct)
    {
        var read = await store.GetAsync(flagId, ct);
        if (!read.IsOk) return Outcome.Fail<bool>(read.Violations);
        return read.Value!.PermittedTriggers.Contains(intake.ResolveTrigger)
            ? Outcome.Ok(true)
            : Outcome.Fail<bool>(ImproveOptions.Invalid("Intake:ResolveTrigger", $"trigger '{intake.ResolveTrigger}' not permitted on flag {flagId}"));
    }

    private static async Task<Outcome<(Dictionary<string, List<string>> Groups, List<string> Unsigned)>> GroupOpenFlags(IImproveStore store, IntakeOptions intake, CancellationToken ct)
    {
        var signed = new Regex(intake.SignaturePattern);
        var flags = await store.QueryAsync(new ItemQuery(intake.FlagType, intake.FlagOpenState), ct);
        if (!flags.IsOk) return Outcome.Fail<(Dictionary<string, List<string>>, List<string>)>(flags.Violations);

        var groups = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var unsigned = new List<string>();
        foreach (var flag in flags.Value!)
        {
            var text = await store.PartAsync(flag.Id, intake.SignaturePart, ct);
            if (!text.IsOk) return Outcome.Fail<(Dictionary<string, List<string>>, List<string>)>(text.Violations);
            var canonical = Signatures.Normalise(text.Value!);
            if (!signed.IsMatch(canonical))
            {
                unsigned.Add(flag.Id);
                continue;
            }

            if (!groups.TryGetValue(canonical, out var ids)) groups[canonical] = ids = [];
            ids.Add(flag.Id);
        }

        return Outcome.Ok((groups, unsigned));
    }

    private static async Task<Outcome<bool>> Resolve(IImproveStore store, IntakeOptions intake, IReadOnlyList<string> flagIds, CancellationToken ct)
    {
        foreach (var id in flagIds)
        {
            var fired = await store.FireAsync(id, intake.ResolveTrigger, ct);
            if (!fired.IsOk) return Outcome.Fail<bool>(fired.Violations);
        }

        return Outcome.Ok(true);
    }
}
