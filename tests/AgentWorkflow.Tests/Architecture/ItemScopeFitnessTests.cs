using System.Reflection;
using AgentWorkflow.Application.Tools;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// A tool added without an item-scope decision would be reachable by a credential bound to another item.
public class ItemScopeFitnessTests
{
    private static IEnumerable<MethodInfo> ToolMethods() =>
        typeof(ToolAccess).Assembly.GetTypes()
            .Where(t => t.GetCustomAttribute<ToolSetAttribute>() is not null)
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
            .Where(m => m.GetCustomAttribute<ToolAttribute>() is not null);

    [Fact]
    public void Every_registered_tool_has_an_item_scope_rule_and_no_rule_is_stale() =>
        ItemScope.Rules.Keys.Order().ShouldBe(ToolMethods().Select(m => m.GetCustomAttribute<ToolAttribute>()!.Name!).Order());

    [Fact]
    public void An_item_naming_rule_names_a_parameter_the_tool_declares() =>
        ToolMethods()
            .Select(m => (Rule: ItemScope.Rules[m.GetCustomAttribute<ToolAttribute>()!.Name!], Parameters: m.GetParameters().Select(p => p.Name)))
            .Where(t => t.Rule is ItemScopeRule.Names)
            .ShouldAllBe(t => t.Parameters.Contains(((ItemScopeRule.Names)t.Rule).Argument));
}
