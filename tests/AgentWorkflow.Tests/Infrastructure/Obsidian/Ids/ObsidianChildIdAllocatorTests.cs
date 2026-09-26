using System.Text.Json.Nodes;
using AgentWorkflow.Application.Ids;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Obsidian.Legacy.Parsing;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Ids;

public class ObsidianChildIdAllocatorTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private const string Parent = "AW-US-1";

    private const string Story = """
        ---
        type: story
        status: in-progress
        title: Story
        lease:
          owner: dev-1
          expires: 2026-09-26T12:00:00Z
        {0}
        ---
        # AW-US-1

        ## Description

        Keep me.
        """;

    private const string LegacyStory = """
        ---
        title: Legacy story
        status: architected
        ---
        # AW-US-1

        ## Tasks

        - **AW-US-1-T1**: First. status: done

        ## Flags

        - **F-1** (open, dev, design-gap): A flag.
        """;

    private readonly CounterVault _vault = new();

    public ObsidianChildIdAllocatorTests() =>
        _vault.Vault.Legacy.TypeByIdPattern.Add(new TypeByIdPattern { Pattern = "-US-", Type = "story" });

    private static string StoryWith(string frontmatter = "") => Story.Replace("{0}\n", frontmatter.Length == 0 ? "" : frontmatter + "\n", StringComparison.Ordinal);

    private static string Child(string type = "task") => Notes.Typed(type, "backlog", $"parent: \"[[{Parent}]]\"");

    private CounterVault WithChildren(params string[] suffixed)
    {
        foreach (var s in suffixed)
        {
            _vault.Add($"{Parent}-{s}", Child(s.StartsWith('F') ? "flag" : "task"));
        }

        return _vault;
    }

    private static Dictionary<string, int> Counts(params (string Suffix, int Count)[] counts) => counts.ToDictionary(c => c.Suffix, c => c.Count);

    private Task<Outcome<ChildIdBlock>> ReserveAsync(Dictionary<string, int> counts, string? expected = null, string parent = Parent) =>
        _vault.Allocator().ReserveAsync(new WorkItemId(parent), counts, expected is null ? null : new ConcurrencyToken(expected), Ct);

    private static ChildIdBlock Ok(Outcome<ChildIdBlock> outcome) => outcome.ShouldBeOfType<Outcome<ChildIdBlock>.Ok>().Value;

    private static Violation Failed(Outcome<ChildIdBlock> outcome) =>
        outcome.ShouldBeOfType<Outcome<ChildIdBlock>.Failed>().Violations.ShouldHaveSingleItem();

    // TP-310
    [Fact]
    public async Task With_token_one_patch_replaces_next_child_whole_with_if_match_token_and_returns_the_new_token()
    {
        _vault.Add(Parent, StoryWith(), "v1");
        WithChildren("T1", "T2");

        var block = Ok(await ReserveAsync(Counts(("T", 2)), expected: "v1"));

        block.FirstBySuffix.ShouldBe(new Dictionary<string, int> { ["T"] = 3 });
        block.ParentToken.ShouldBe(new ConcurrencyToken("p1"));
        var patch = _vault.Patches.ShouldHaveSingleItem();
        patch.Body["targetType"]!.GetValue<string>().ShouldBe("frontmatter");
        patch.Body["target"]!.GetValue<string>().ShouldBe("next-child");
        patch.Body["operation"]!.GetValue<string>().ShouldBe("replace");
        patch.Body["ifMatch"]!.GetValue<string>().ShouldBe("v1");
        JsonNode.DeepEquals(patch.Body["value"], JsonNode.Parse("""{"T":5}""")).ShouldBeTrue();
    }

    // TP-310
    [Fact]
    public async Task With_stale_token_is_precondition_failed_after_exactly_one_patch()
    {
        _vault.Add(Parent, StoryWith(), "v2");

        Failed(await ReserveAsync(Counts(("T", 1)), expected: "v1")).Code.ShouldBe(ViolationCode.PreconditionFailed);

        _vault.Patches.Count.ShouldBe(1);
        (await _vault.MarkdownAsync(Parent)).ShouldBe(StoryWith());
    }

    // TP-310: without a caller token the adapter uses the token it read.
    [Fact]
    public async Task Without_token_if_match_is_the_token_just_read()
    {
        _vault.Add(Parent, StoryWith(), "v9");

        Ok(await ReserveAsync(Counts(("F", 1))));

        _vault.Patches.ShouldHaveSingleItem().Body["ifMatch"]!.GetValue<string>().ShouldBe("v9");
    }

    // TP-313
    [Fact]
    public async Task Migrated_family_without_counter_continues_after_its_highest_child()
    {
        _vault.Add(Parent, StoryWith());
        WithChildren([.. Enumerable.Range(1, 35).Select(n => $"F{n}")]);

        Ok(await ReserveAsync(Counts(("F", 1)))).FirstBySuffix["F"].ShouldBe(36);
    }

    // TP-313
    [Theory]
    [InlineData("", new string[0], 1)]
    [InlineData("next-child: {T: 2}", new[] { "T5" }, 6)]
    [InlineData("next-child: {T: 9}", new[] { "T3" }, 9)]
    [InlineData("next-child:\n  T: 4\n  F: 2", new[] { "T3", "F7" }, 4)]
    public async Task Start_is_past_both_counter_and_existing_children(string counter, string[] children, int start)
    {
        _vault.Add(Parent, StoryWith(counter));
        WithChildren(children);

        Ok(await ReserveAsync(Counts(("T", 1)))).FirstBySuffix["T"].ShouldBe(start);
        JsonNode.DeepEquals(_vault.Patches.Single().Body["value"]!["T"], JsonValue.Create(start + 1)).ShouldBeTrue();
    }

    // TP-313
    [Fact]
    public async Task Several_suffixes_get_their_own_blocks_and_unreserved_suffixes_keep_their_values()
    {
        _vault.Add(Parent, StoryWith("next-child: {T: 3, R: 7, X: oops}"));
        WithChildren("F2");

        var block = Ok(await ReserveAsync(Counts(("T", 2), ("F", 3))));

        block.FirstBySuffix.ShouldBe(new Dictionary<string, int> { ["T"] = 3, ["F"] = 3 });
        JsonNode.DeepEquals(_vault.Patches.Single().Body["value"], JsonNode.Parse("""{"T":5,"R":7,"X":"oops","F":6}""")).ShouldBeTrue();

        // The written counter is what the next reserve starts from.
        Ok(await ReserveAsync(Counts(("T", 1), ("R", 1)))).FirstBySuffix.ShouldBe(new Dictionary<string, int> { ["T"] = 5, ["R"] = 7 });
    }

    // TP-314
    [Fact]
    public async Task Reserve_writes_only_next_child()
    {
        _vault.Add(Parent, StoryWith());

        Ok(await ReserveAsync(Counts(("T", 1))));

        _vault.Writes.ShouldHaveSingleItem().Method.ShouldBe(HttpMethod.Patch);
        (await _vault.MarkdownAsync(Parent)).ShouldBe(StoryWith("next-child: {\"T\":2}"));
    }

    // TP-314, F-47: migration is the T16 decorator's job.
    [Theory]
    [InlineData(Parent)]
    [InlineData("AW-US-1-T1")]
    [InlineData("AW-US-1-F1")]
    public async Task Legacy_parent_or_embedded_child_is_legacy_format_with_zero_writes(string target)
    {
        _vault.Add(Parent, LegacyStory);

        var violation = Failed(await ReserveAsync(Counts(("F", 1)), parent: target));

        violation.Code.ShouldBe(ViolationCode.LegacyFormat);
        violation.Target.ShouldBe(target);
        _vault.Writes.ShouldBeEmpty();
    }

    [Fact]
    public async Task Missing_parent_is_not_found_with_zero_writes()
    {
        Failed(await ReserveAsync(Counts(("T", 1)))).Code.ShouldBe(ViolationCode.NotFound);

        _vault.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(new string[0], new int[0])]
    [InlineData(new[] { "T" }, new[] { 0 })]
    [InlineData(new[] { "T1" }, new[] { 1 })]
    [InlineData(new[] { "" }, new[] { 1 })]
    public async Task Invalid_requests_are_refused_before_any_request(string[] suffixes, int[] counts)
    {
        var request = suffixes.Zip(counts).ToDictionary(p => p.First, p => p.Second);

        await Should.ThrowAsync<ArgumentException>(() => ReserveAsync(request));

        _vault.Patches.ShouldBeEmpty();
    }

    // TP-315
    [Fact]
    public async Task Concurrent_token_less_reserves_get_disjoint_blocks_and_none_is_lost()
    {
        var options = new IdAllocationOptions { MaxAttempts = 1000, BaseDelay = TimeSpan.FromMilliseconds(1), MaxDelay = TimeSpan.FromMilliseconds(2) };
        var patches = 0;
        for (var iteration = 0; iteration < 100; iteration++)
        {
            var vault = new CounterVault().Add(Parent, StoryWith());
            var reservation = new ChildIdReservation(vault.Allocator(), options, TimeProvider.System, new Random(iteration));
            var counts = Counts(("F", 2));

            var blocks = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
                Task.Run(() => reservation.ReserveAsync(new WorkItemId(Parent), counts, null, Ct), Ct)));

            var numbers = blocks.Select(Ok).SelectMany(b => Enumerable.Range(b.FirstBySuffix["F"], 2)).ToList();
            numbers.ShouldBe(Enumerable.Range(1, 6), ignoreOrder: true);
            (await vault.MarkdownAsync(Parent)).ShouldContain("next-child: {\"F\":7}");
            patches += vault.Patches.Count;
        }

        // Some reserves lost a race and retried, so the 412 path was exercised.
        patches.ShouldBeGreaterThan(300);
    }

    // TP-316
    [Theory]
    [InlineData("next-child: 7")]
    [InlineData("next-child: [1, 2]")]
    [InlineData("next-child: {T: abc}")]
    [InlineData("next-child: {T: -5}")]
    [InlineData("next-child: {T: 1.5}")]
    [InlineData("next-child: {T: 99999999999}")]
    [InlineData("next-child: {T: [9]}")]
    [InlineData("next-child: {T: {n: 9}}")]
    [InlineData("next-child:")]
    public async Task Malformed_counter_still_starts_past_every_existing_child(string counter)
    {
        _vault.Add(Parent, StoryWith(counter));
        WithChildren("T3");

        Ok(await ReserveAsync(Counts(("T", 1)))).FirstBySuffix["T"].ShouldBe(4);
    }

    // TP-316
    [Theory]
    [InlineData("next-child: {T: 2147483647}", new string[0], 2)]
    [InlineData("", new[] { "T2147483647" }, 1)]
    public async Task Numbers_past_int_range_are_a_bounded_failure_with_zero_writes(string counter, string[] children, int count)
    {
        _vault.Add(Parent, StoryWith(counter));
        WithChildren(children);

        Failed(await ReserveAsync(Counts(("T", count)))).Code.ShouldBe(ViolationCode.Rejected);

        _vault.Writes.ShouldBeEmpty();
    }
}
