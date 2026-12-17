using System.Text;
using System.Text.RegularExpressions;
using AgentWorkflow.Application.Files;
using Shouldly;

namespace AgentWorkflow.Tests.Files;

// One whole line per append whatever else writes the file; bounded wait on the non-Windows lock.
public sealed class SharedAppendTests : IDisposable
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(100);
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "awf-append-" + Guid.NewGuid().ToString("N"));

    public SharedAppendTests() => Directory.CreateDirectory(_folder);

    private string File1 => Path.Combine(_folder, "x.jsonl");

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    private static byte[] Line(string id, int length) =>
        Encoding.UTF8.GetBytes(id + ":" + new string((char)('a' + (id.Length + length) % 26), Math.Max(0, length - id.Length - 2)) + "\n");

    private static List<string> LinesOf(string path) =>
        File.ReadAllText(path).Split('\n').SkipLast(1).Select(l => l + "\n").ToList();

    private static void SkipOnWindows() => Assert.SkipWhen(OperatingSystem.IsWindows(), "Windows appends through the OS, not the named lock.");

    [Fact]
    public async Task SharedAppend_contended_in_process_writes_every_line_whole()
    {
        var sent = Enumerable.Range(0, 8).SelectMany(t => Enumerable.Range(0, 250).Select(i => Line($"{t}-{i}", 10 + (t * 250 + i) * 7 % 2039))).ToList();

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(
            () => sent.Skip(t * 250).Take(250).Select(l => SharedAppend.TryAppend(File1, l, Wait)).ToList(),
            TestContext.Current.CancellationToken)));

        results.SelectMany(r => r).ShouldAllBe(ok => ok);
        LinesOf(File1).Order(StringComparer.Ordinal).ShouldBe(sent.Select(Encoding.UTF8.GetString).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Two_spellings_of_one_path_share_one_mutex()
    {
        SkipOnWindows();
        Directory.CreateDirectory(Path.Combine(_folder, "sub"));
        var dotted = Path.Combine(_folder, ".", "sub", "..", "x.jsonl");
        var relative = Path.GetRelativePath(Environment.CurrentDirectory, File1);
        File.WriteAllText(File1, "kept\n");
        using var held = new HeldAppendLock(Path.GetFullPath(File1));

        SharedAppend.MutexNameFor(dotted).ShouldBe(SharedAppend.MutexNameFor(File1));
        SharedAppend.MutexNameFor(relative).ShouldBe(SharedAppend.MutexNameFor(File1));
        SharedAppend.TryAppend(dotted, Line("d", 10), Short).ShouldBeFalse();
        SharedAppend.TryAppend(relative, Line("r", 10), Short).ShouldBeFalse();
        File.ReadAllText(File1).ShouldBe("kept\n");
    }

    [Fact]
    public async Task Abandoned_mutex_counts_as_acquired()
    {
        SkipOnWindows();
        using var held = new HeldAppendLock(File1, abandon: true);

        SharedAppend.TryAppend(File1, Line("a", 20), Short).ShouldBeTrue();
        (await Task.Run(() => SharedAppend.TryAppend(File1, Line("b", 20), Short), TestContext.Current.CancellationToken)).ShouldBeTrue();

        LinesOf(File1).ShouldBe([Encoding.UTF8.GetString(Line("a", 20)), Encoding.UTF8.GetString(Line("b", 20))]);
    }

    [Fact]
    public async Task Lock_released_after_write_failure()
    {
        SkipOnWindows();
        var path = Path.Combine(_folder, "missing", "x.jsonl");
        // An idle handle keeps the named mutex alive; otherwise closing TryAppend's handle would hide a leaked hold.
        using var keepAlive = new Mutex(false, SharedAppend.MutexNameFor(path), new NamedWaitHandleOptions { CurrentUserOnly = true, CurrentSessionOnly = false });

        Should.Throw<IOException>(() => SharedAppend.TryAppend(path, Line("a", 10), Short));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        (await Task.Run(() => SharedAppend.TryAppend(path, Line("b", 10), Short), TestContext.Current.CancellationToken)).ShouldBeTrue();
        LinesOf(path).ShouldBe([Encoding.UTF8.GetString(Line("b", 10))]);
    }

    [Fact]
    public async Task Large_line_stays_whole_under_contention()
    {
        var large = Enumerable.Range(0, 4).SelectMany(t => Enumerable.Range(0, 25).Select(i => Line($"L{t}-{i}", 64 * 1024))).ToList();
        var small = Enumerable.Range(0, 4).SelectMany(t => Enumerable.Range(0, 100).Select(i => Line($"S{t}-{i}", 40))).ToList();

        await Task.WhenAll(
            Enumerable.Range(0, 4).Select(t => Task.Run(() => large.Skip(t * 25).Take(25).ToList().ForEach(l => SharedAppend.TryAppend(File1, l, Wait).ShouldBeTrue()), TestContext.Current.CancellationToken))
                .Concat(Enumerable.Range(0, 4).Select(t => Task.Run(() => small.Skip(t * 100).Take(100).ToList().ForEach(l => SharedAppend.TryAppend(File1, l, Wait).ShouldBeTrue()), TestContext.Current.CancellationToken))));

        LinesOf(File1).Order(StringComparer.Ordinal).ShouldBe(large.Concat(small).Select(Encoding.UTF8.GetString).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void First_append_creates_file_and_existing_content_is_kept()
    {
        var fresh = Path.Combine(_folder, "fresh.jsonl");
        SharedAppend.TryAppend(fresh, Line("a", 12), Wait).ShouldBeTrue();
        File.ReadAllBytes(fresh).ShouldBe(Line("a", 12));

        var existing = Path.Combine(_folder, "existing.jsonl");
        File.WriteAllText(existing, "first line\nsecond line\n");
        SharedAppend.TryAppend(existing, Line("b", 12), Wait).ShouldBeTrue();
        File.ReadAllBytes(existing).ShouldBe([.. Encoding.UTF8.GetBytes("first line\nsecond line\n"), .. Line("b", 12)]);
    }

    [Fact]
    public void Mutex_name_is_stable_and_safe()
    {
        var paths = new[]
        {
            Path.Combine(_folder, "naïve ünïcode 日本.jsonl"),
            Path.Combine(_folder, "with spaces", "a b.jsonl"),
            Path.Combine(_folder, new string('l', 300), "long.jsonl"),
            Path.Combine(_folder, "plain.jsonl"),
        };

        var names = paths.Select(SharedAppend.MutexNameFor).ToList();

        names.ShouldAllBe(n => Regex.IsMatch(n, "^AgentWorkflow\\.Append\\.[0-9a-f]{64}$"));
        paths.Select(SharedAppend.MutexNameFor).ShouldBe(names);
        names.Distinct().Count().ShouldBe(paths.Length);
    }
}
