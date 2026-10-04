using System.Collections.ObjectModel;

namespace AgentWorkflow.Domain.Primitives;

public abstract record Outcome<T>
{
    private Outcome() { }

    public sealed record Ok(T Value) : Outcome<T>;

    public sealed record Failed : Outcome<T>
    {
        public Failed(IEnumerable<Violation> violations)
        {
            var list = violations.ToList();
            if (list.Count == 0)
            {
                throw new ArgumentException("Failed needs at least one violation.", nameof(violations));
            }

            Violations = ValueList<Violation>.From(list);
        }

        public IReadOnlyList<Violation> Violations { get; }
    }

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
