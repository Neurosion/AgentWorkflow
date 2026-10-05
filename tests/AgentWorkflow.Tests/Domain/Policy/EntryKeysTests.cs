using AgentWorkflow.Domain.Policy;
using AgentWorkflow.Domain.Primitives;
using Shouldly;

namespace AgentWorkflow.Tests.Domain.Policy;

// TC17, TC47
public class EntryKeysTests
{
    [Theory]
    [InlineData("a", true)]
    [InlineData("T1", true)]
    [InlineData("a-b_c9", true)]
    [InlineData("", false)]
    [InlineData("1a", false)]
    [InlineData("-a", false)]
    [InlineData("_a", false)]
    [InlineData("a b", false)]
    [InlineData("a@b", false)]
    [InlineData("@a", false)]
    [InlineData("é", false)]
    [InlineData("aé", false)]
    [InlineData("a\n", false)]
    public void Grammar_accepts_ascii_letter_then_letters_digits_dash_underscore(string key, bool valid) =>
        EntryKeys.IsValid(key).ShouldBe(valid);

    [Fact]
    public void Grammar_allows_up_to_64_chars()
    {
        EntryKeys.IsValid(new string('a', 64)).ShouldBeTrue();
        EntryKeys.IsValid(new string('a', 65)).ShouldBeFalse();
    }

    [Fact]
    public void Null_is_not_a_key() => EntryKeys.IsValid(null).ShouldBeFalse();

    [Fact]
    public void ParseRef_returns_the_key_of_an_at_reference() =>
        ((Outcome<string>.Ok)EntryKeys.ParseRef("@k", "items[0].parent")).Value.ShouldBe("k");

    [Theory]
    [InlineData("AW-US-1-T2")]
    [InlineData("@")]
    [InlineData("@@k")]
    [InlineData("@k ")]
    [InlineData("@1k")]
    [InlineData("")]
    public void ParseRef_refuses_anything_else_naming_the_path(string value)
    {
        var failed = EntryKeys.ParseRef(value, "items[0].parent").ShouldBeOfType<Outcome<string>.Failed>();

        failed.Violations.Single().ShouldSatisfyAllConditions(
            v => v.Code.ShouldBe(ViolationCode.Rejected),
            v => v.Target.ShouldBe("items[0].parent"),
            v => v.Message.ShouldContain("items[0].parent"));
    }

    [Theory]
    [InlineData("@k", true)]
    [InlineData("@", true)]
    [InlineData("AW-1", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsRef_tells_a_key_reference_from_an_id(string? value, bool isRef) =>
        EntryKeys.IsRef(value).ShouldBe(isRef);

    [Fact]
    public void Placeholder_round_trips_and_a_real_id_is_not_one()
    {
        var placeholder = EntryKeys.Placeholder("k");

        placeholder.ShouldBe(new WorkItemId("@k"));
        EntryKeys.IsPlaceholder(placeholder).ShouldBeTrue();
        EntryKeys.IsPlaceholder(new WorkItemId("AW-1-T1")).ShouldBeFalse();
    }
}
