using Shouldly;

namespace AgentWorkflow.Tests.Viewer;

public sealed class OnceCacheTests
{
    [Fact]
    public void OnceCache_computes_a_key_once()
    {
        var calls = 0;
        var cache = new OnceCache<string, object>(_ => { calls++; return new object(); });

        var first = cache.Get("a");
        var second = cache.Get("a");
        var third = cache.Get("a");

        calls.ShouldBe(1);
        cache.Computed("a").ShouldBe(1);
        second.ShouldBeSameAs(first);
        third.ShouldBeSameAs(first);
    }

    [Fact]
    public void OnceCache_computes_distinct_keys_separately()
    {
        var calls = 0;
        var cache = new OnceCache<string, object>(_ => { calls++; return new object(); });

        cache.Get("a");
        cache.Get("b");
        cache.Get("a");

        calls.ShouldBe(2);
        cache.Computed("a").ShouldBe(1);
        cache.Computed("b").ShouldBe(1);
        cache.Computed("c").ShouldBe(0);
    }

    [Fact]
    public void OnceCache_failure_fails_every_get_naming_the_key_and_runs_once()
    {
        var calls = 0;
        var cache = new OnceCache<string, string>(k =>
        {
            calls++;
            return k == "broken.workflow.yaml" ? throw new FormatException("boom") : k;
        });

        var first = Should.Throw<InvalidOperationException>(() => cache.Get("broken.workflow.yaml"));
        var second = Should.Throw<InvalidOperationException>(() => cache.Get("broken.workflow.yaml"));

        first.Message.ShouldContain("broken.workflow.yaml");
        second.Message.ShouldContain("broken.workflow.yaml");
        first.InnerException.ShouldBeOfType<FormatException>().Message.ShouldBe("boom");
        second.InnerException.ShouldBeOfType<FormatException>().Message.ShouldBe("boom");
        calls.ShouldBe(1);
        cache.Computed("broken.workflow.yaml").ShouldBe(1);
        cache.Get("ok.workflow.yaml").ShouldBe("ok.workflow.yaml");
    }

    [Fact]
    public async Task OnceCache_concurrent_gets_compute_once()
    {
        var calls = 0;
        var cache = new OnceCache<string, object>(_ =>
        {
            Interlocked.Increment(ref calls);
            Thread.Sleep(50);
            return new object();
        });

        var results = await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => cache.Get("a"), TestContext.Current.CancellationToken)));

        calls.ShouldBe(1);
        results.Distinct().Count().ShouldBe(1);
    }

    [Fact]
    public void OnceCache_tuple_keys_compare_by_value()
    {
        var calls = 0;
        var cache = new OnceCache<(string File, string Opened), object>(_ => { calls++; return new object(); });

        cache.Get(("x", "everyType()"));
        cache.Get((new string("x".AsSpan()), new string("everyType()".AsSpan())));
        cache.Get(("x", "new Set()"));

        calls.ShouldBe(2);
    }

    [Fact]
    public void OnceCache_caches_a_null_value()
    {
        var calls = 0;
        var cache = new OnceCache<string, object?>(_ => { calls++; return null; });

        cache.Get("a").ShouldBeNull();
        cache.Get("a").ShouldBeNull();

        calls.ShouldBe(1);
    }
}
