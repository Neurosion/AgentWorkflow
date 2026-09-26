using AgentWorkflow.Application.Enforcement.Flags;
using AgentWorkflow.Application.Ids;
using AgentWorkflow.Domain.Persistence;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.WorkItems;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Enforcement;

public class RaiseFlagTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private readonly IChildIdAllocator _allocator = Substitute.For<IChildIdAllocator>();
    private readonly IWriter<WorkItemId, WorkItem> _writer = Substitute.For<IWriter<WorkItemId, WorkItem>>();

    public RaiseFlagTests()
    {
        _allocator.ReserveAsync(default!, default!, default, Ct).ReturnsForAnyArgs(
            Outcome.Ok(new ChildIdBlock(new Dictionary<string, int> { ["F"] = 3 }, new ConcurrencyToken("v2"))));
        _writer.SaveAsync(default!, default, Ct).ReturnsForAnyArgs(Outcome.Ok(new ConcurrencyToken("v1")));
    }

    private Task<Outcome<FlagView>> Raise(string item = "S1", string? category = "design-gap", string? text = "Spec is silent.\nDetail.") =>
        new RaiseFlag(_writer, new ChildIdReservation(_allocator, new IdAllocationOptions { MaxAttempts = 1 }, new FakeTimeProvider(), new Random(1)), Sample())
            .RunAsync(item, category, text, Ct);

    // TP-112
    [Fact]
    public async Task Flag_is_created_as_a_child_from_a_tokenless_reservation()
    {
        var view = (await Raise()).ShouldBeOfType<Outcome<FlagView>.Ok>().Value;

        view.ShouldBe(new FlagView("S1-F3", "S1"));
        await _allocator.Received(1).ReserveAsync(new WorkItemId("S1"), Arg.Is<IReadOnlyDictionary<string, int>>(d => d.Count == 1 && d["F"] == 1), null, Arg.Any<CancellationToken>());
        await _writer.Received(1).SaveAsync(
            Arg.Is<WorkItem>(w => w.Id.Value == "S1-F3" && w.Type.Value == "flag" && w.State.Value == "open" && w.Parent!.Value == "S1"
                && w.Title == "Spec is silent." && w.Origin == null && w.Sections[RaiseFlag.CategorySection] == "design-gap"
                && w.Sections[RaiseFlag.DescriptionSection] == "Spec is silent.\nDetail."),
            null, Arg.Any<CancellationToken>());
    }

    // TP-112
    [Fact]
    public async Task Exhausted_reservation_is_precondition_failed_and_creates_nothing()
    {
        _allocator.ReserveAsync(default!, default!, default, Ct).ReturnsForAnyArgs(
            Outcome.Fail<ChildIdBlock>(new Violation(ViolationCode.PreconditionFailed, "changed", "S1")));

        (await Raise()).ShouldBeOfType<Outcome<FlagView>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.PreconditionFailed);
        await _writer.DidNotReceiveWithAnyArgs().SaveAsync(default!, default, Ct);
    }

    // TP-290
    [Fact]
    public async Task Create_collision_is_precondition_failed()
    {
        _writer.SaveAsync(default!, default, Ct).ReturnsForAnyArgs(
            Outcome.Fail<ConcurrencyToken>(new Violation(ViolationCode.AlreadyExists, "exists", "S1-F3")));

        (await Raise()).ShouldBeOfType<Outcome<FlagView>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.PreconditionFailed);
    }

    // TP-290
    [Theory]
    [InlineData(null, "text")]
    [InlineData("cat", " ")]
    public async Task Blank_category_or_text_is_schema_invalid_before_reserving(string? category, string? text)
    {
        (await Raise(category: category, text: text)).ShouldBeOfType<Outcome<FlagView>.Failed>().Violations
            .ShouldAllBe(v => v.Code == ViolationCode.SchemaInvalid);
        _allocator.ReceivedCalls().ShouldBeEmpty();
    }
}
