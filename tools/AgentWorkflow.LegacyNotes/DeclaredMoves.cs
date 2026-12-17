using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.LegacyNotes;

// The moves the workflow declares, read from its loaded actions: (type, from, to, role) -> trigger. The migrator names a legacy
// log entry's trigger from this table instead of the placeholder LegacyNames.Trigger.
public sealed class DeclaredMoves
{
    // A self-loop that is not counted is a claim: the engine logs a claim as `<state>` to `<state>` and never counts it.
    public const string ClaimTrigger = "claim";

    // To: the target state; null when the target is not fixed in the definition (a return, or a computed state).
    private sealed record Move(string Type, string From, string? To, string Trigger, string Role);

    private readonly List<Move> _moves;

    private DeclaredMoves(List<Move> moves) => _moves = moves;

    public static DeclaredMoves Of(IEnumerable<ActionDefinition> actions)
    {
        var moves = new List<Move>();
        foreach (var a in actions.Where(a => a.Type is not null))
        {
            var transition = a.Do?.FirstOrDefault(c => c.Name == "transition");
            var returns = a.Do?.Any(c => c.Name == LogCommands.Return) ?? false;
            var to = transition?.Inputs?.GetValueOrDefault("to") as string;
            var target = returns || to is { } t && t.StartsWith('$') ? null : to ?? a.From;
            var trigger = a.On.Data?.GetValueOrDefault("trigger") as string ?? TriggerOfName(a.Type!, a.Name);
            foreach (var role in a.Roles) moves.Add(new Move(a.Type!, a.From, target, trigger, role));
        }
        return new DeclaredMoves(moves);
    }

    // The stored name is `<type>:<state>/<trigger>`, with `@<role-or-event>` after the trigger on a per-role or event variant.
    private static string TriggerOfName(string type, string name)
    {
        var rest = name.StartsWith(type + ":", StringComparison.Ordinal) ? name[(type.Length + 1)..] : name;
        var slash = rest.IndexOf('/');
        var trigger = slash >= 0 ? rest[(slash + 1)..] : rest;
        var at = trigger.IndexOf('@');
        return at >= 0 ? trigger[..at] : trigger;
    }

    // A trigger that stands in for another when both are declared for one move: an escalation is an ask, a wont-fix is a cancel.
    private static readonly (string Preferred, string Other)[] Preferences = [("ask", "escalated"), ("cancelled", "wont-fix")];

    private List<string> Triggers(IEnumerable<Move> moves, string to)
    {
        var list = moves.ToList();
        var exact = list.Where(m => m.To == to).Select(m => m.Trigger).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        var found = exact.Count > 0 ? exact : [.. list.Where(m => m.To is null).Select(m => m.Trigger).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        return [.. found.Where(t => !Preferences.Any(p => p.Other == t && found.Contains(p.Preferred)))];
    }

    // The one trigger declared for the move. A fixed target beats a computed one, and the Preferences break a tie. A move no declared role makes
    // as this role takes the trigger another role has for the same type, from and to (a manual edit made as `human`); none or several fails and names the move.
    public Outcome<string> TriggerOf(string type, string from, string to, string role, bool counted)
    {
        if (from == to && !counted) return new Outcome<string>.Ok(ClaimTrigger);
        var sameMove = _moves.Where(m => m.Type == type && m.From == from).ToList();
        var found = Triggers(sameMove.Where(m => m.Role == role), to);
        if (found.Count == 0) found = Triggers(sameMove, to);
        var move = $"{type} {from} to {to} as {role}";
        var result = found.Count switch
        {
            1 => (Outcome<string>)new Outcome<string>.Ok(found[0]),
            0 => Outcome<string>.Fail("move-not-declared", $"no declared move: {move}"),
            _ => Outcome<string>.Fail("move-ambiguous", $"several declared moves ({string.Join(", ", found)}): {move}"),
        };
        return result;
    }
}
