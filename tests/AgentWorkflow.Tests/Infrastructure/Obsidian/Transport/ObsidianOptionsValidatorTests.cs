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
