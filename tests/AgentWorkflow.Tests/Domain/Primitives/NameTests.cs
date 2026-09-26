using System.Reflection;
using AgentWorkflow.Domain.Primitives;
using AutoFixture;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Primitives;

public class NameTests
{
    // Every non-blank string value object, with its constructor and factory.
    public static TheoryData<string> Types => new(Factories.Keys);

    private static readonly Dictionary<string, Factory> Factories = new()
    {
        [nameof(WorkItemId)] = Factory.Of(v => new WorkItemId(v), WorkItemId.Create),
        [nameof(TaskId)] = Factory.Of(v => new TaskId(v), TaskId.Create),
        [nameof(WorkflowId)] = Factory.Of(v => new WorkflowId(v), WorkflowId.Create),
        [nameof(StateName)] = Factory.Of(v => new StateName(v), StateName.Create),
        [nameof(RoleName)] = Factory.Of(v => new RoleName(v), RoleName.Create),
        [nameof(ActorId)] = Factory.Of(v => new ActorId(v), ActorId.Create),
        [nameof(SectionName)] = Factory.Of(v => new SectionName(v), SectionName.Create),
        [nameof(TriggerName)] = Factory.Of(v => new TriggerName(v), TriggerName.Create),
        [nameof(ConcurrencyToken)] = Factory.Of(v => new ConcurrencyToken(v), ConcurrencyToken.Create),
        [nameof(ActivityKind)] = Factory.Of(v => new ActivityKind(v), ActivityKind.Create),
        [nameof(ActivityOutcome)] = Factory.Of(v => new ActivityOutcome(v), ActivityOutcome.Create),
        [nameof(RelationKind)] = Factory.Of(v => new RelationKind(v), RelationKind.Create),
        [nameof(ViolationCode)] = Factory.Of(v => new ViolationCode(v), ViolationCode.Create),
        [nameof(ItemTypeName)] = Factory.Of(v => new ItemTypeName(v), ItemTypeName.Create),
        [nameof(OperationId)] = Factory.Of(v => new OperationId(v), OperationId.Create),
    };

    public static TheoryData<string, string?> TypesAndBlanks()
    {
        var data = new TheoryData<string, string?>();
        foreach (var type in Factories.Keys)
        {
            foreach (var blank in new[] { null, "", " ", "\t\n" })
            {
                data.Add(type, blank);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(TypesAndBlanks))]
    public void Constructor_rejects_null_empty_whitespace(string type, string? blank)
    {
        Should.Throw<ArgumentException>(() => Factories[type].New(blank!));
    }

    [Theory]
    [MemberData(nameof(TypesAndBlanks))]
    public void Create_returns_rejected_for_null_empty_whitespace(string type, string? blank)
    {
        var outcome = Factories[type].Create(blank);

        var violation = outcome.Violations.ShouldHaveSingleItem();
        violation.Code.ShouldBe(ViolationCode.Rejected);
        violation.Target.ShouldBe(type);
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void Create_accepts_non_blank_and_keeps_value(string type)
    {
        var value = new Fixture().Create<string>();

        var outcome = Factories[type].Create(value);

        outcome.Violations.ShouldBeEmpty();
        outcome.Value.ShouldBe(Factories[type].New(value));
        Factories[type].New(value).ToString().ShouldBe(value);
    }

    [Theory]
    [MemberData(nameof(Types))]
    public void Equality_is_ordinal_and_case_sensitive(string type)
    {
        var make = Factories[type].New;

        make("abc").ShouldBe(make("abc"));
        make("abc").GetHashCode().ShouldBe(make("abc").GetHashCode());
        make("abc").ShouldNotBe(make("ABC"));
        make("e\u0301").ShouldNotBe(make("\u00e9"));
    }

    [Fact]
    public void Different_types_with_same_value_are_not_equal()
    {
        ((object)new WorkItemId("x")).ShouldNotBe(new TaskId("x"));
    }

    [Fact]
    public void Base_constructor_is_private_protected()
    {
        var ctor = typeof(NonBlankString).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, [typeof(string)]);

        ctor.ShouldNotBeNull().IsFamilyAndAssembly.ShouldBeTrue();
    }

    private sealed record Factory(Func<string, object> New, Func<string?, (object? Value, IReadOnlyList<Violation> Violations)> Create)
    {
        public static Factory Of<T>(Func<string, T> ctor, Func<string?, Outcome<T>> create)
            where T : notnull =>
            new(v => ctor(v), v => create(v) switch
            {
                Outcome<T>.Ok ok => (ok.Value, []),
                Outcome<T>.Failed failed => (null, failed.Violations),
                _ => throw new InvalidOperationException(),
            });
    }
}
