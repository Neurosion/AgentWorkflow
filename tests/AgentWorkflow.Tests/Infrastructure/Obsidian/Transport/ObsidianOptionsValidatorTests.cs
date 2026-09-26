using AgentWorkflow.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;

public class ObsidianOptionsValidatorTests
{
    private const string Sha256 = "AB12CD34EF56AB12CD34EF56AB12CD34EF56AB12CD34EF56AB12CD34EF56AB12";

    private static ValidateOptionsResult Validate(Action<ObsidianOptions> configure)
    {
        var options = new ObsidianOptions();
        configure(options);
        return new ObsidianOptionsValidator().Validate(Options.DefaultName, options);
    }

    [Fact]
    public void Defaults_are_valid() => Validate(_ => { }).Succeeded.ShouldBeTrue();

    [Theory]
    [InlineData("https://obsidian.lan:27124/")]
    [InlineData("https://127.0.0.1:27124/api/")]
    [InlineData("http://127.0.0.1:27123/")]
    [InlineData("http://localhost:27123/")]
    [InlineData("http://[::1]:27123/")]
    public void Accepted_base_address(string uri) =>
        Validate(o => o.BaseAddress = new Uri(uri)).Succeeded.ShouldBeTrue();

    [Theory]
    [InlineData("http://obsidian.lan:27123/")]
    [InlineData("http://10.0.0.5:27123/")]
    [InlineData("ftp://127.0.0.1/")]
    [InlineData("https://127.0.0.1:27124/api")]
    [InlineData("https://127.0.0.1:27124/?x=1")]
    [InlineData("https://127.0.0.1:27124/#frag")]
    public void Rejected_base_address(string uri) =>
        Validate(o => o.BaseAddress = new Uri(uri)).Failed.ShouldBeTrue();

    [Fact]
    public void Relative_base_address_is_rejected() =>
        Validate(o => o.BaseAddress = new Uri("vault/", UriKind.Relative)).Failed.ShouldBeTrue();

    [Theory]
    [InlineData("")]
    [InlineData("work items")]
    [InlineData("a/b.c/..d")]
    public void Accepted_notes_folder(string folder) =>
        Validate(o => o.NotesFolder = folder).Succeeded.ShouldBeTrue();

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    [InlineData("a/../b")]
    [InlineData("a/./b")]
    [InlineData("a/..")]
    [InlineData("a\\..\\b")]
    [InlineData(".. ")]
    [InlineData("a/.. /b")]
    [InlineData("a./b")]
    [InlineData("a /b")]
    [InlineData("a/...")]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    [InlineData("a\u0000b")]
    [InlineData("a\u007fb")]
    public void Rejected_notes_folder(string folder) =>
        Validate(o => o.NotesFolder = folder).Failed.ShouldBeTrue();

    [Fact]
    public void Temp_folder_defaults_under_the_vault()
    {
        var options = new ObsidianOptions();

        options.TempFolder.ShouldBe("_agentworkflow/tmp");
        options.NotesFolder.ShouldBe("");
    }

    [Theory]
    [InlineData("", "_agentworkflow/tmp")]
    [InlineData("work items", "work items/tmp")]
    [InlineData("work items", "tmp")]
    [InlineData("a/b", "a/c")]
    [InlineData("a/b", "a/bc")]
    [InlineData("a/bc", "a/b")]
    public void Accepted_temp_folder(string notes, string temp) =>
        Validate(o => (o.NotesFolder, o.TempFolder) = (notes, temp)).Succeeded.ShouldBeTrue();

    [Theory]
    [InlineData("work items", "work items")]
    [InlineData("work items", "Work Items/")]
    [InlineData("a/b", "a")]
    [InlineData("a/b", "A\\")]
    [InlineData("a//b", "a/b")]
    [InlineData("", "")]
    [InlineData("", "/")]
    [InlineData("", "..")]
    [InlineData("", "a/./b")]
    [InlineData("", "a /b")]
    [InlineData("", "a\tb")]
    public void Rejected_temp_folder(string notes, string temp) =>
        Validate(o => (o.NotesFolder, o.TempFolder) = (notes, temp)).Failed.ShouldBeTrue();

    [Fact]
    public void Null_temp_folder_is_rejected() =>
        Validate(o => o.TempFolder = null!).Failed.ShouldBeTrue();

    [Theory]
    [MemberData(nameof(NonPositive))]
    public void Rejected_temp_note_max_age(TimeSpan age) =>
        Validate(o => o.TempNoteMaxAge = age).Failed.ShouldBeTrue();

    [Theory]
    [InlineData(10, 10)]
    [InlineData(10, 20)]
    [InlineData(10, 5)]
    public void Temp_note_max_age_within_a_create_window_is_rejected(int timeoutSeconds, int maxAgeSeconds) =>
        Validate(o => (o.Timeout, o.TempNoteMaxAge) = (TimeSpan.FromSeconds(timeoutSeconds), TimeSpan.FromSeconds(maxAgeSeconds))).Failed.ShouldBeTrue();

    [Fact]
    public void Temp_note_max_age_beyond_a_create_window_is_accepted() =>
        Validate(o => (o.Timeout, o.TempNoteMaxAge) = (TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20) + TimeSpan.FromTicks(1))).Succeeded.ShouldBeTrue();

    [Theory]
    [MemberData(nameof(NonPositive))]
    public void Rejected_temp_sweep_interval(TimeSpan interval) =>
        Validate(o => o.TempSweepInterval = interval).Failed.ShouldBeTrue();

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Rejected_temp_sweep_max_deletes(int max) =>
        Validate(o => o.TempSweepMaxDeletes = max).Failed.ShouldBeTrue();

    public static TheoryData<TimeSpan> NonPositive => [TimeSpan.Zero, TimeSpan.FromTicks(-1), Timeout.InfiniteTimeSpan];

    public static TheoryData<TimeSpan> BadTimeouts =>
        [TimeSpan.Zero, TimeSpan.FromSeconds(-1), Timeout.InfiniteTimeSpan, TimeSpan.MaxValue];

    [Theory]
    [MemberData(nameof(BadTimeouts))]
    public void Rejected_timeout(TimeSpan timeout) =>
        Validate(o => o.Timeout = timeout).Failed.ShouldBeTrue();

    [Theory]
    [InlineData(Sha256)]
    [InlineData("ab12cd34ef56ab12cd34ef56ab12cd34ef56ab12cd34ef56ab12cd34ef56ab12")]
    public void Accepted_thumbprint(string thumbprint) =>
        Validate(o => o.CertificateThumbprint = thumbprint).Succeeded.ShouldBeTrue();

    [Theory]
    [InlineData("AB12CD34EF56AB12CD34EF56AB12CD34EF56AB12")]
    [InlineData("ZZ12CD34EF56AB12CD34EF56AB12CD34EF56AB12CD34EF56AB12CD34EF56AB12")]
    [InlineData(" ")]
    public void Rejected_thumbprint(string thumbprint) =>
        Validate(o => o.CertificateThumbprint = thumbprint).Failed.ShouldBeTrue();

    [Fact]
    public void Every_failure_is_reported()
    {
        var result = Validate(o =>
        {
            o.BaseAddress = new Uri("http://obsidian.lan/");
            o.NotesFolder = "..";
            o.Timeout = TimeSpan.Zero;
        });

        result.Failures.ShouldNotBeNull().Count().ShouldBe(3);
    }

    [Fact]
    public void Invalid_options_fail_at_startup()
    {
        var services = new ServiceCollection();
        services.AddOptions<ObsidianOptions>()
            .Configure(o => o.NotesFolder = "..")
            .ValidateObsidianOnStart();
        using var provider = services.BuildServiceProvider();

        Should.Throw<OptionsValidationException>(() => provider.GetRequiredService<IStartupValidator>().Validate());
    }
}
