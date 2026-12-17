using AgentWorkflow.Application.Telemetry;
using Shouldly;

namespace AgentWorkflow.Tests.Telemetry;

public class LaunchAttributesTests
{
    [Fact]
    public void A_launch_adds_role_item_type_state_and_actor_and_keeps_inherited_attributes()
    {
        var value = LaunchAttributes.Compose($"{TelemetryNames.WorkspaceAttribute}=w1", "dev", "X-1", "story", "working", "a1");

        value.Split(',').ShouldBe([
            $"{TelemetryNames.WorkspaceAttribute}=w1",
            $"{TelemetryNames.Attributes.Role}=dev",
            $"{TelemetryNames.Attributes.Item}=X-1",
            $"{TelemetryNames.Attributes.Type}=story",
            $"{TelemetryNames.Attributes.State}=working",
            $"{TelemetryNames.Attributes.Actor}=a1",
        ]);
    }

    [Fact]
    public void Earlier_values_are_replaced_empty_values_are_left_out_and_values_are_escaped()
    {
        var value = LaunchAttributes.Compose($"{TelemetryNames.Attributes.Item}=OLD,{TelemetryNames.Attributes.State}=old", "dev", "X-1", "", "a,b=c", "a1");

        value.ShouldNotContain("OLD");
        value.ShouldNotContain($"{TelemetryNames.Attributes.Type}=");
        value.ShouldContain($"{TelemetryNames.Attributes.State}=a%2Cb%3Dc");
    }
}
