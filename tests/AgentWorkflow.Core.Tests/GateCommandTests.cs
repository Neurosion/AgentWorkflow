using Shouldly;
namespace AgentWorkflow.Core.Tests;

public class GateCommandTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly ICommandRegistry Registry = CommandRegistry.Build([new GateCommands()]).Value!;

    private sealed class Buf : IWriteBuffer
    {
        public void Add(WriteOp op) { }
    }

    private static Task<Outcome<CommandResult>> Run(string command, params (string, object?)[] inputs) =>
        Registry.Invoke(command, new CommandContext(new ItemSnapshot("i", "s", new Dictionary<string, object?>(), 0), "x",
            inputs.ToDictionary(p => p.Item1, p => p.Item2), new Buf()), Ct);

    [Fact]
    public async Task Require_true_passes()
    {
        var r = await Run("require", ("value", true), ("code", "nope"));
        r.IsOk.ShouldBeTrue();
        r.Value!.Value.ShouldBe(true);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(null)]
    [InlineData("true")]
    public async Task Require_not_true_fails_with_code_as_default_message(object? value)
    {
        var r = await Run("require", ("value", value), ("code", "nope"));
        r.Violation.ShouldBe(new Violation("nope", "nope"));
    }

    [Fact]
    public async Task Require_false_uses_message()
    {
        var r = await Run("require", ("value", false), ("code", "nope"), ("message", "because"));
        r.Violation.ShouldBe(new Violation("nope", "because"));
    }

    [Theory]
    [InlineData("value")]
    [InlineData("code")]
    public async Task Require_missing_input(string omit)
    {
        var inputs = new[] { ("value", (object?)true), ("code", "c") }.Where(p => p.Item1 != omit).ToArray();
        (await Run("require", inputs)).Violation!.Code.ShouldBe("missing-input");
    }

    [Fact]
    public async Task Require_empty_passes_for_empty_or_null()
    {
        (await Run("require-empty", ("list", new List<string>()), ("code", "bad"))).Value!.Value.ShouldBe(true);
        (await Run("require-empty", ("list", null), ("code", "bad"))).IsOk.ShouldBeTrue();
        (await Run("require-empty", ("list", Array.Empty<object>()), ("code", "bad"))).IsOk.ShouldBeTrue();
    }

    [Fact]
    public async Task Require_empty_joins_items_into_message()
    {
        var r = await Run("require-empty", ("list", new List<object?> { "a is wrong", "b is missing", 3 }), ("code", "bad"));
        r.Violation.ShouldBe(new Violation("bad", "a is wrong; b is missing; 3"));
    }

    [Fact]
    public async Task Require_empty_missing_input()
    {
        (await Run("require-empty", ("code", "bad"))).Violation!.Code.ShouldBe("missing-input");
        (await Run("require-empty", ("list", new List<string>()))).Violation!.Code.ShouldBe("missing-input");
    }
}
