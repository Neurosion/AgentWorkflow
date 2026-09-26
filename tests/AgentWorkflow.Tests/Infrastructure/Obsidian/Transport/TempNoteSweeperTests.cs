using AgentWorkflow.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;

public class TempNoteSweeperTests
{
    private readonly ObsidianOptions _options = new()
    {
        TempNoteMaxAge = TimeSpan.FromMinutes(30),
        TempSweepInterval = TimeSpan.FromMinutes(10),
    };

    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));
    private readonly ITempNoteStore _store = Substitute.For<ITempNoteStore>();
    private readonly FakeLogger<TempNoteSweeper> _log = new();

    public TempNoteSweeperTests() => _store.ListTempNotesAsync(Arg.Any<CancellationToken>()).Returns([]);

    private TempNoteSweeper Sweeper()
    {
        var monitor = Substitute.For<IOptionsMonitor<ObsidianOptions>>();
        monitor.CurrentValue.Returns(_ => _options);
        return new TempNoteSweeper(monitor, _time, _log);
    }

    private Task Sweep(TempNoteSweeper sweeper) => sweeper.SweepIfDueAsync(_store, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Deletes_only_temp_notes_older_than_max_age()
    {
        var now = _time.GetUtcNow();
        var expired = TempNoteName.New(now - _options.TempNoteMaxAge - TimeSpan.FromTicks(1));
        var exactlyMaxAge = TempNoteName.New(now - _options.TempNoteMaxAge);
        var fresh = TempNoteName.New(now);
        _store.ListTempNotesAsync(Arg.Any<CancellationToken>()).Returns(
            [expired.Value, exactlyMaxAge.Value, fresh.Value, "0-notaguid.md", "readme.md", "sub/", "99999999999999999999-0123456789abcdef0123456789abcdef.md"]);

        await Sweep(Sweeper());

        await _store.Received(1).DeleteTempNoteAsync(Arg.Any<TempNoteName>(), Arg.Any<CancellationToken>());
        await _store.Received(1).DeleteTempNoteAsync(expired, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Sweeps_first_then_at_most_once_per_interval()
    {
        var sweeper = Sweeper();

        await Sweep(sweeper);
        _time.Advance(_options.TempSweepInterval - TimeSpan.FromTicks(1));
        await Sweep(sweeper);
        await _store.Received(1).ListTempNotesAsync(Arg.Any<CancellationToken>());

        _time.Advance(TimeSpan.FromTicks(1));
        await Sweep(sweeper);
        await _store.Received(2).ListTempNotesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Concurrent_callers_sweep_once()
    {
        var gate = new TaskCompletionSource<IReadOnlyList<string>>();
        _store.ListTempNotesAsync(Arg.Any<CancellationToken>()).Returns(gate.Task);
        var sweeper = Sweeper();

        var first = Sweep(sweeper);
        var second = Sweep(sweeper);
        gate.SetResult([]);
        await Task.WhenAll(first, second);

        await _store.Received(1).ListTempNotesAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Listing_failure_is_logged_not_thrown()
    {
        _store.ListTempNotesAsync(Arg.Any<CancellationToken>()).Returns<IReadOnlyList<string>>(_ => throw new HttpRequestException("down"));

        await Sweep(Sweeper());

        _log.LatestRecord.Level.ShouldBe(LogLevel.Warning);
        _log.LatestRecord.Exception.ShouldBeOfType<HttpRequestException>();
    }

    [Fact]
    public async Task Delete_failure_is_logged_and_the_sweep_continues()
    {
        var first = TempNoteName.New(_time.GetUtcNow() - TimeSpan.FromDays(2));
        var second = TempNoteName.New(_time.GetUtcNow() - TimeSpan.FromDays(1));
        _store.ListTempNotesAsync(Arg.Any<CancellationToken>()).Returns([first.Value, second.Value]);
        _store.DeleteTempNoteAsync(first, Arg.Any<CancellationToken>()).Returns(Task.FromException(new TimeoutException("slow")));

        await Sweep(Sweeper());

        await _store.Received(1).DeleteTempNoteAsync(second, Arg.Any<CancellationToken>());
        _log.Collector.GetSnapshot().ShouldHaveSingleItem().Exception.ShouldBeOfType<TimeoutException>();
    }

    [Fact]
    public async Task Caller_cancellation_propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        _store.ListTempNotesAsync(cts.Token).Returns<IReadOnlyList<string>>(_ => throw new OperationCanceledException(cts.Token));

        await Should.ThrowAsync<OperationCanceledException>(() => Sweeper().SweepIfDueAsync(_store, cts.Token));
    }

    [Fact]
    public async Task Deletes_at_most_the_configured_number_per_sweep()
    {
        _options.TempSweepMaxDeletes = 2;
        var now = _time.GetUtcNow();
        _store.ListTempNotesAsync(Arg.Any<CancellationToken>()).Returns(
            [.. Enumerable.Range(1, 5).Select(d => TempNoteName.New(now - TimeSpan.FromDays(d)).Value)]);
        _store.DeleteTempNoteAsync(Arg.Any<TempNoteName>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask, Task.FromException(new HttpRequestException("down")), Task.CompletedTask);

        await Sweep(Sweeper());

        await _store.Received(2).DeleteTempNoteAsync(Arg.Any<TempNoteName>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public void Temp_name_carries_utc_ticks_and_a_guid()
    {
        var now = new DateTimeOffset(2026, 9, 26, 14, 0, 0, TimeSpan.FromHours(2));

        var name = TempNoteName.New(now);

        name.Value.ShouldMatch($"^{now.UtcTicks}-[0-9a-f]{{32}}\\.md$");
        name.CreatedAt.ShouldBe(now);
        TempNoteName.TryParse(name.Value).ShouldBe(name);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("readme.md")]
    [InlineData("sub/")]
    [InlineData("-0123456789abcdef0123456789abcdef.md")]
    [InlineData("12-0123456789ABCDEF0123456789ABCDEF.md")]
    [InlineData("12-0123456789abcdef0123456789abcdef.md/x")]
    [InlineData("../12-0123456789abcdef0123456789abcdef.md")]
    [InlineData("+12-0123456789abcdef0123456789abcdef.md")]
    [InlineData("99999999999999999999-0123456789abcdef0123456789abcdef.md")]
    [InlineData("9999999999999999999-0123456789abcdef0123456789abcdef.md")]
    public void Unparseable_temp_name_is_null(string? entry) => TempNoteName.TryParse(entry).ShouldBeNull();
}
