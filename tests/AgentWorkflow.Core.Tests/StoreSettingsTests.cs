using Shouldly;

namespace AgentWorkflow.Core.Tests;

public sealed class StoreSettingsTests
{
    private sealed class FakeModule(params StoreSetting[] settings) : IStoreModule
    {
        public string Kind => "fake";

        public string Section => "Store:Fake";

        public IReadOnlyList<StoreSetting> Settings { get; } = settings;

        public Outcome<OpenedStore> Open(IReadOnlyDictionary<string, string> values) => throw new NotSupportedException();

        public Outcome<IReadOnlyList<Violation>> LayoutWarnings(IReadOnlyDictionary<string, string> values, PartLayout layout) => throw new NotSupportedException();
    }

    private static readonly IReadOnlyDictionary<string, string> Empty = new Dictionary<string, string>();

    [Theory]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("abc")]
    [InlineData("")]
    public void Positive_integer_rejects_and_names_the_key(string value) =>
        SettingChecks.PositiveInteger("Store:Fake:N")(value)!.ShouldContain("Store:Fake:N");

    [Fact]
    public void Positive_integer_accepts_a_positive_number() => SettingChecks.PositiveInteger("k")("5").ShouldBeNull();

    [Theory]
    [InlineData("C:\\x")]
    [InlineData("/x")]
    [InlineData("\\x")]
    [InlineData("a|b")]
    [InlineData("a<b")]
    [InlineData("a\0b")]
    [InlineData("../x")]
    [InlineData("a/../../x")]
    public void Relative_folder_rejects_and_names_the_key(string value) =>
        SettingChecks.RelativeFolder("Store:Fake:Folder", allowEmpty: false)(value)!.ShouldContain("Store:Fake:Folder");

    [Theory]
    [InlineData("work-items")]
    [InlineData("a/b")]
    public void Relative_folder_accepts_relative_paths(string value) =>
        SettingChecks.RelativeFolder("k", allowEmpty: false)(value).ShouldBeNull();

    [Fact]
    public void Empty_folder_follows_allowEmpty()
    {
        SettingChecks.RelativeFolder("k", allowEmpty: true)("").ShouldBeNull();
        SettingChecks.RelativeFolder("k", allowEmpty: false)("").ShouldNotBeNull();
    }

    [Fact]
    public void Validate_reports_a_missing_required_setting_by_full_key()
    {
        var module = new FakeModule(new StoreSetting("Root", null, "d", Required: true));
        var found = SettingChecks.Validate(module, Empty);
        found.Single().Message.ShouldContain("Store:Fake:Root");
        found.Single().Code.ShouldBe(SettingChecks.InvalidCode);
    }

    [Fact]
    public void Validate_uses_the_default_when_a_value_is_absent_and_reports_every_problem()
    {
        var module = new FakeModule(
            new StoreSetting("A", "1", "d", SettingChecks.PositiveInteger("Store:Fake:A")),
            new StoreSetting("B", "x", "d", SettingChecks.PositiveInteger("Store:Fake:B")),
            new StoreSetting("C", "0", "d", SettingChecks.PositiveInteger("Store:Fake:C")));
        var found = SettingChecks.Validate(module, Empty);
        found.Select(v => v.Target).ShouldBe(["Store:Fake:B", "Store:Fake:C"]);
    }

    [Fact]
    public void Validate_is_empty_when_all_settings_are_usable() =>
        SettingChecks.Validate(new FakeModule(new StoreSetting("A", "1", "d", SettingChecks.PositiveInteger("k"))), Empty).ShouldBeEmpty();
}
