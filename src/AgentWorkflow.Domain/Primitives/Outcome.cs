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

            Violations = list.AsReadOnly();
        }

        public IReadOnlyList<Violation> Violations { get; }

        public bool Equals(Failed? other) => other is not null && Violations.SequenceEqual(other.Violations);

        public override int GetHashCode() =>
            Violations.Aggregate(new HashCode(), (h, v) => { h.Add(v); return h; }).ToHashCode();
    }
}

public static class Outcome
{
    public static Outcome<T> Ok<T>(T value) => new Outcome<T>.Ok(value);

    public static Outcome<T> Fail<T>(params Violation[] violations) => new Outcome<T>.Failed(violations);

    public static Outcome<T> Fail<T>(IEnumerable<Violation> violations) => new Outcome<T>.Failed(violations);

    // Accumulates rather than short-circuits so callers report every reason at once.
    public static Outcome<IReadOnlyList<T>> Combine<T>(IEnumerable<Outcome<T>> outcomes)
    {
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
            }
        }

        return violations.Count == 0
            ? Ok<IReadOnlyList<T>>(new ReadOnlyCollection<T>(values))
            : Fail<IReadOnlyList<T>>(violations);
    }
}
