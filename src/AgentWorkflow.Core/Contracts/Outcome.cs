using System.Collections.ObjectModel;

namespace AgentWorkflow.Core.Contracts;

// Expected failures are values, never exceptions. A failure carries one or more violations so validation can report every reason at once.
// Read it by pattern (Ok / Failed) or through IsOk, Value, Violation (the first) and Violations.
public abstract record Outcome<T>
{
    private Outcome() { }

    public abstract bool IsOk { get; }

    // The success value; default on a failure.
    public abstract T? Value { get; }

    // The first violation; null on success.
    public abstract Violation? Violation { get; }

    // Empty on success.
    public abstract IReadOnlyList<Violation> Violations { get; }

    public sealed record Ok : Outcome<T>
    {
        public Ok(T value) => Value = value;

        public override bool IsOk => true;

        public override T Value { get; }

        public override Violation? Violation => null;

        public override IReadOnlyList<Violation> Violations => [];
    }

    public sealed record Failed : Outcome<T>
    {
        public Failed(IEnumerable<Violation> violations)
        {
            ArgumentNullException.ThrowIfNull(violations);
            var list = violations.ToList();
            if (list.Count == 0)
            {
                throw new ArgumentException("Failed needs at least one violation.", nameof(violations));
            }

            Violations = new ReadOnlyCollection<Violation>(list);
        }

        public override bool IsOk => false;

        public override T? Value => default;

        public override Violation Violation => Violations[0];

        public override IReadOnlyList<Violation> Violations { get; }

        public bool Equals(Failed? other) => other is not null && Violations.SequenceEqual(other.Violations);

        public override int GetHashCode() => Violations.Aggregate(0, (hash, v) => HashCode.Combine(hash, v));
    }

    public static Outcome<T> Fail(string code, string message) => new Failed([new Violation(code, message)]);

    public static Outcome<T> Fail(Violation violation) => new Failed([violation]);

    // mapFailed defaults to passing the violations through unchanged.
    public Outcome<TResult> To<TResult>(Func<T, TResult> mapOk, Func<IEnumerable<Violation>, IEnumerable<Violation>>? mapFailed = null) => this switch
    {
        Ok ok => Outcome.Ok(mapOk(ok.Value)),
        Failed failed => Outcome.Fail<TResult>(mapFailed is null ? failed.Violations : mapFailed(failed.Violations)),
        _ => throw new InvalidOperationException("Unknown outcome."),
    };
}

public static class Outcome
{
    public static Outcome<T> Ok<T>(T value) => new Outcome<T>.Ok(value);

    public static Outcome<T> Fail<T>(params Violation[] violations) => new Outcome<T>.Failed(violations);

    public static Outcome<T> Fail<T>(IEnumerable<Violation> violations) => new Outcome<T>.Failed(violations);

    // Accumulates rather than short-circuits so callers report every reason at once.
    public static Outcome<IReadOnlyList<T>> Combine<T>(IEnumerable<Outcome<T>> outcomes)
    {
        ArgumentNullException.ThrowIfNull(outcomes);
        var values = new List<T>();
        var violations = new List<Violation>();
        foreach (var outcome in outcomes)
        {
            switch (outcome)
            {
                case Outcome<T>.Ok ok:
                    values.Add(ok.Value);
                    break;
                case Outcome<T>.Failed failed:
                    violations.AddRange(failed.Violations);
                    break;
                case null:
                    throw new ArgumentNullException(nameof(outcomes), "Outcome sequence contains null.");
            }
        }

        return violations.Count == 0
            ? Ok<IReadOnlyList<T>>(new ReadOnlyCollection<T>(values))
            : Fail<IReadOnlyList<T>>(violations);
    }
}
