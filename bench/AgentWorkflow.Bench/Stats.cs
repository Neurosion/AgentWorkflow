namespace AgentWorkflow.Bench;

// One timed call. Cold marks a child's first call of an operation: JIT, directory cache and host warm-up, reported separately from the percentiles.
public sealed record Sample(double Micros, bool Cold);

// The summary row of one operation in one run.
public sealed record Summary(int Samples, double P50Ms, double P95Ms, double OpsPerSecond);

public static class Stats
{
    // The single place a cold sample is dropped, for every mode and every run, before and after a change alike.
    public static Summary Summarize(IReadOnlyCollection<Sample> samples, double spanSeconds)
    {
        var warm = samples.Where(s => !s.Cold).Select(s => s.Micros).Order().ToArray();
        if (warm.Length == 0) return new Summary(0, double.NaN, double.NaN, 0);
        var seconds = spanSeconds > 0 ? spanSeconds : double.Epsilon;
        return new Summary(warm.Length, Percentile(warm, 0.5) / 1000, Percentile(warm, 0.95) / 1000, warm.Length / seconds);
    }

    // Nearest rank on a sorted array.
    public static double Percentile(double[] sorted, double fraction)
    {
        var rank = (int)Math.Ceiling(fraction * sorted.Length) - 1;
        return sorted[Math.Clamp(rank, 0, sorted.Length - 1)];
    }
}
