using AgentWorkflow.Application;
using AgentWorkflow.Application.Reading;
using AgentWorkflow.Domain.Primitives;
using Shouldly;
using static AgentWorkflow.Tests.Application.Context.Items;

namespace AgentWorkflow.Tests.Application.Reading;

public class GetRoleToolsTests
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    private async Task<Outcome<RoleToolsView>> Run(string? role) =>
        await new GetRoleTools(Sample()).RunAsync(role, Ct);

    [Fact]
    public async Task Known_role_gets_exactly_its_tools_per_RoleTools()
    {
        var view = (await Run("dev")).ShouldBeOfType<Outcome<RoleToolsView>.Ok>().Value;

        var entry = view.Roles.ShouldHaveSingleItem();
        entry.Role.ShouldBe("dev");
        entry.Tools.ShouldBe(RoleTools.For(Definition, new RoleName("dev")), ignoreOrder: true);
    }

    [Fact]
    public async Task No_role_lists_every_role_matching_RoleTools_Roles()
    {
        var view = (await Run(null)).ShouldBeOfType<Outcome<RoleToolsView>.Ok>().Value;

        view.Roles.Select(r => r.Role).ShouldBe(RoleTools.Roles(Definition).Select(r => r.Value), ignoreOrder: true);
        foreach (var entry in view.Roles)
        {
            entry.Tools.ShouldBe(RoleTools.For(Definition, new RoleName(entry.Role)), ignoreOrder: true);
        }
    }

    [Theory]
    [InlineData("system")]
    [InlineData("nobody")]
    public async Task Rollup_and_undeclared_roles_are_rejected(string role) =>
        (await Run(role)).ShouldBeOfType<Outcome<RoleToolsView>.Failed>()
            .Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);

    [Fact]
    public async Task Blank_role_is_treated_as_every_role() =>
        (await Run(" ")).ShouldBeOfType<Outcome<RoleToolsView>.Ok>().Value.Roles.Count
            .ShouldBe(RoleTools.Roles(Definition).Count);
}
