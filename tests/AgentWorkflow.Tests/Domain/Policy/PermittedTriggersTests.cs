using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Domain.Workflows;
using Shouldly;
using static AgentWorkflow.Tests.Domain.Policy.Kanban;

namespace AgentWorkflow.Tests.Domain.Policy;

// TP-41
public class PermittedTriggersTests
{
    private readonly WorkflowPolicy _policy = new(new TestGuards());

    [Fact]
    public void Lease_holder_gets_stage_triggers_and_ask_regardless_of_guards()
    {
        var item = Item(Architected, lease: LiveLease(ArchitectActor));

        _policy.PermittedTriggers(Definition(), new ItemContext(item), ArchitectActor, Now).ShouldBe([Submit, WorkflowTriggers.Ask]);
    }

    [Fact]
    public void Non_holder_or_wrong_role_gets_nothing()
    {
        var item = Item(Architected, lease: LiveLease(ArchitectActor));

        _policy.PermittedTriggers(Definition(), new ItemContext(item), ArchitectActor with { Id = new ActorId("architect-2") }, Now).ShouldBeEmpty();
        _policy.PermittedTriggers(Definition(), new ItemContext(item), DevActor, Now).ShouldBeEmpty();
    }

    [Fact]
    public void Dev_stage_lease_holder_gets_its_triggers()
    {
        var item = Item(InProgress, lease: LiveLease(DevActor));

        _policy.PermittedTriggers(Definition(), new ItemContext(item), DevActor, Now).ShouldBe([TasksComplete, WorkflowTriggers.Ask]);
        _policy.PermittedTriggers(Definition(), new ItemContext(item), OtherDev, Now).ShouldBeEmpty();
    }

    [Fact]
    public void Parked_item_permits_answer_to_human_only()
    {
        var item = Item(Parked, lease: LiveLease(ArchitectActor), transitions: [Moved(Architected, Parked)]);

        _policy.PermittedTriggers(Definition(), new ItemContext(item), HumanActor, Now).ShouldBe([WorkflowTriggers.Answer]);
        _policy.PermittedTriggers(Definition(), new ItemContext(item), ArchitectActor, Now).ShouldBeEmpty();
    }

    [Fact]
    public void Non_stage_state_needs_no_lease()
    {
        _policy.PermittedTriggers(Definition(), new ItemContext(Item(Backlog)), ArchitectActor, Now).ShouldBe([Plan]);
    }

    [Fact]
    public void Undeclared_type_permits_nothing()
    {
        _policy.PermittedTriggers(Definition(), new ItemContext(Item(Backlog, type: new ItemTypeName("epic"))), ArchitectActor, Now).ShouldBeEmpty();
    }

    [Fact]
    public void Matches_evaluate_for_every_trigger_when_output_is_ignored()
    {
        var def = Definition();
        var item = Item(InReview, lease: LiveLease(ReviewerActor));

        var permitted = _policy.PermittedTriggers(def, new ItemContext(item), ReviewerActor, Now);

        permitted.ShouldBe([Submit, WorkflowTriggers.Ask]);
        _policy.Evaluate(def, new ItemContext(item), ReviewerActor, Submit, Output("""{"result":"clean"}"""), Now)
            .ShouldBeOfType<Outcome<TransitionDefinition>.Ok>();
    }
}
