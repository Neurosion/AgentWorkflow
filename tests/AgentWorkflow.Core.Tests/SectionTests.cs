using Shouldly;
namespace AgentWorkflow.Core.Tests;

public sealed class SectionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Dictionary<string, object?> D(params (string, object?)[] kv) => kv.ToDictionary(p => p.Item1, p => p.Item2);

    [Fact]
    public async Task Part_set_on_a_section_part_then_gate_on_part_has_through_the_file_store()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var store = new FileStateStore(dir.FullName);
            (await store.Create(new ItemSnapshot("a", "todo", D(), 0), Ct)).IsOk.ShouldBeTrue();
            ActionDefinition[] actions =
            [
                new("write", "todo", new EventMatch("write"), ["dev"], null, null,
                    [new CommandCall("part-set", D(("part", "plan"), ("value", "do it")))], null),
                new("go", "todo", new EventMatch("go"), ["dev"], [new CommandCall("part-has", D(("part", "plan")))], null,
                    [new CommandCall("transition", D(("to", "done")))], null),
            ];
            var registry = CommandRegistry.Build([new BuiltIns(), new PartCommands()]).Value!;
            var engine = EngineRig.Create(store, registry, actions);

            (await engine.Fire(new Event("go", "a", "dev", D()), Ct)).Violation!.Code.ShouldBe("section-missing");
            (await engine.Fire(new Event("write", "a", "dev", D()), Ct)).IsOk.ShouldBeTrue();
            (await engine.Fire(new Event("go", "a", "dev", D()), Ct)).IsOk.ShouldBeTrue();
            (await store.Get("a", Ct))!.Fields["plan"].ShouldBe("do it");
        }
        finally { dir.Delete(true); }
    }
}
