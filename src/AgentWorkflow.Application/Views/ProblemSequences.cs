using AgentWorkflow.Application.Primitives;


namespace AgentWorkflow.Application.Views;

// Entry: how many times the item has been in To including this move (1 = first visit). SendBack: findings were recorded at this move.
public sealed record SequenceStepView(DateTimeOffset At, string From, string To, string Role, string Actor, int Entry, bool SendBack);

// A failed call on the item. The call log keeps no error text, so what, who and when is all there is, plus the class (misuse, rule or system),
// the violation codes and the rule names the call recorded; the last two are empty for a record written before they were logged.
public sealed record SequenceFailureView(
    DateTimeOffset At, string Tool, string Role, string Actor, string Kind, IReadOnlyList<string> Codes, IReadOnlyList<string> Rules);

// Moves: transitions this item made; TypeAvgMoves: the mean over items of its type, so Moves / TypeAvgMoves is how much busier it is than usual.
// Loops: moves back into a state already visited. Tokens: estimate from the call log for this item. Errors: failed calls on it.
// Reasons: why it is listed, as text; Kinds: the same as stable keys (loop, sendback, errors, tokens). Parent: the story it belongs to. LastFinding: the latest send-back note, clipped.
public sealed record SequenceView(
    string Id, string Type, string? Parent, string Title, string State, int Moves, double TypeAvgMoves, int Loops, int SendBacks, int Errors, long Tokens,
    IReadOnlyList<string> Reasons, IReadOnlyList<string> Kinds, IReadOnlyList<SequenceFailureView> Failures, string? LastFinding, IReadOnlyList<SequenceStepView> Steps)
{
    // Failed calls per class (misuse, rule, system); a class with none is absent. The counts sum to Errors.
    public IReadOnlyDictionary<string, int> ErrorKinds { get; init; } = new Dictionary<string, int>();
}

// What counts as a problem; defaults suit a typical lean workflow.
public sealed record SequenceThresholds(int Loops = 1, int SendBacks = 1, int Errors = 3, long Tokens = 100_000, int MaxListed = 20, int MaxFailures = 10, int NoteLength = 240);
