using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Core.Contracts;
using Shouldly;

namespace AgentWorkflow.Tests.Security;

// The headless passphrase opt-in: env and file sources exist only behind an explicit setting, the file must be owner-only, the key stays encrypted.
public sealed class PassphraseSourceTests : IDisposable
{
    private const string Section = "Token";

    private readonly string _dir = Directory.CreateTempSubdirectory("aw-pass-").FullName;

    public void Dispose()
    {
        foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
        Directory.Delete(_dir, recursive: true);
    }

    private sealed class Console(Outcome<char[]> result) : IPassphraseSource
    {
        public int Calls { get; private set; }

        public Outcome<char[]> Read(string prompt)
        {
            Calls++;
            return result;
        }
    }

    private static Console Typed(string text) => new(Outcome.Ok(text.ToCharArray()));

    private static Console NoTerminal() => new(Outcome<char[]>.Fail(PassphraseSources.NoConsole, "no tty"));

    private static string Text(Outcome<char[]> o) => new(o.Value!);

    private string OwnerOnlyFile(string content, string name = "pass.txt")
    {
        var path = Path.Combine(_dir, name);
        using (var stream = SigningKeyFiles.OpenOwnerOnly(path)) stream.Write(System.Text.Encoding.UTF8.GetBytes(content));
        return path;
    }

    [Theory]
    [InlineData("bogus", "AW_SIGNING_PASSPHRASE", null, "Token:Passphrase:From")]
    [InlineData("file", "AW_SIGNING_PASSPHRASE", null, "Token:Passphrase:File")]
    [InlineData("file", "AW_SIGNING_PASSPHRASE", " ", "Token:Passphrase:File")]
    public void TC_H1_an_invalid_option_fails_naming_the_setting(string from, string env, string? file, string setting)
    {
        var problem = new PassphraseOptions(from, env, file).Problem(Section);

        problem.ShouldNotBeNull().ShouldContain(setting);
    }

    [Fact]
    public void TC_H1_defaults_are_prompt_and_the_conventional_variable()
    {
        var options = new PassphraseOptions();

        options.From.ShouldBe("prompt");
        options.Env.ShouldBe("AW_SIGNING_PASSPHRASE");
        options.Problem(Section).ShouldBeNull();
    }

    [Fact]
    public void TC_H2_prompt_uses_the_console_and_never_reads_the_variable_or_file()
    {
        var reads = new List<string>();
        var console = Typed("typed");
        var source = PassphraseSources.From(new PassphraseOptions(File: Path.Combine(_dir, "pass.txt")), console, _ => { }, Section, n => { reads.Add(n); return "from-env"; }).Value!;

        var read = source.Read("Passphrase: ");

        Text(read).ShouldBe("typed");
        console.Calls.ShouldBe(1);
        reads.ShouldBeEmpty();
    }

    [Fact]
    public void TC_H2_prompt_without_a_console_refuses_naming_the_opt_in_and_still_reads_nothing()
    {
        var reads = new List<string>();
        OwnerOnlyFile("hunter2");
        var source = PassphraseSources.From(new PassphraseOptions(), NoTerminal(), _ => { }, Section, n => { reads.Add(n); return "from-env"; }).Value!;

        var read = source.Read("Passphrase: ");

        read.IsOk.ShouldBeFalse();
        read.Violation!.Message.ShouldBe("no console for the signing key passphrase; set Token:Passphrase:From to env or file for headless use");
        reads.ShouldBeEmpty();
    }

    [Fact]
    public void TC_H3_env_reads_the_named_variable_once_across_two_calls()
    {
        var reads = new List<string>();
        var source = PassphraseSources.From(new PassphraseOptions("env", "MY_PASS"), Typed("x"), _ => { }, Section, n => { reads.Add(n); return "s3cret"; }).Value!;

        var first = source.Read("p");
        var second = source.Read("p");

        Text(first).ShouldBe("s3cret");
        Text(second).ShouldBe("s3cret");
        reads.ShouldBe(["MY_PASS"]);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void TC_H4_a_missing_or_empty_variable_is_refused_naming_it(string? value)
    {
        var source = PassphraseSources.From(new PassphraseOptions("env", "MY_PASS"), Typed("x"), _ => { }, Section, _ => value).Value!;

        var read = source.Read("p");

        read.IsOk.ShouldBeFalse();
        read.Violation!.Message.ShouldContain("MY_PASS");
    }

    [Theory]
    [InlineData("pass\n")]
    [InlineData("pass\r\n")]
    [InlineData("pass\nsecond line\nthird")]
    public void TC_H5_the_first_line_is_the_passphrase_with_the_newline_trimmed(string content)
    {
        var path = OwnerOnlyFile(content);

        var read = new FilePassphrase(path).Read("p");

        Text(read).ShouldBe("pass");
    }

    [Fact]
    public void TC_H5_a_missing_file_is_refused_naming_it()
    {
        var path = Path.Combine(_dir, "nope.txt");

        var read = new FilePassphrase(path).Read("p");

        read.IsOk.ShouldBeFalse();
        read.Violation!.Message.ShouldContain(path);
    }

    [Theory]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead)]
    [InlineData(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead | UnixFileMode.OtherRead)]
    [UnsupportedOSPlatform("windows")]
    public void TC_H6_a_group_or_world_readable_file_is_refused_on_linux(UnixFileMode mode)
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "mode bits are Linux-only");
        var path = OwnerOnlyFile("pass\n");
        File.SetUnixFileMode(path, mode);

        var read = new FilePassphrase(path).Read("p");

        read.IsOk.ShouldBeFalse();
        read.Violation!.Message.ShouldContain(path);
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public void TC_H6_an_owner_only_file_is_accepted_on_linux()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "mode bits are Linux-only");
        var path = OwnerOnlyFile("pass\n");

        Text(new FilePassphrase(path).Read("p")).ShouldBe("pass");
    }

    [Fact]
    public void TC_H7_a_symlink_to_a_file_is_refused()
    {
        Assert.SkipUnless(OperatingSystem.IsLinux(), "symlinks need no privilege only on Linux");
        var target = OwnerOnlyFile("pass\n");
        var link = Path.Combine(_dir, "link.txt");
        File.CreateSymbolicLink(link, target);

        var read = new FilePassphrase(link).Read("p");

        read.IsOk.ShouldBeFalse();
        read.Violation!.Message.ShouldContain(link);
    }

    [Fact]
    [SupportedOSPlatform("windows")]
    public void TC_H8_a_file_granting_read_to_users_or_everyone_is_refused_and_owner_only_is_accepted_on_windows()
    {
        Assert.SkipUnless(OperatingSystem.IsWindows(), "ACLs are Windows-only");
        var path = OwnerOnlyFile("pass\n");
        Text(new FilePassphrase(path).Read("p")).ShouldBe("pass");

        foreach (var sid in new[] { WellKnownSidType.BuiltinUsersSid, WellKnownSidType.WorldSid, WellKnownSidType.AuthenticatedUserSid })
        {
            var copy = Path.Combine(_dir, $"acl-{sid}.txt");
            File.Copy(path, copy);
            var info = new FileInfo(copy);
            var security = info.GetAccessControl();
            security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null), FileSystemRights.Read, AccessControlType.Allow));
            info.SetAccessControl(security);

            var read = new FilePassphrase(copy).Read("p");

            read.IsOk.ShouldBeFalse(sid.ToString());
            read.Violation!.Message.ShouldContain(copy);
        }
    }

    [Fact]
    public void TC_H9_the_key_stays_encrypted_when_the_passphrase_comes_from_env_or_file()
    {
        foreach (var options in new[] { new PassphraseOptions("env", "MY_PASS"), new PassphraseOptions("file", File: OwnerOnlyFile("pass\n", "src.txt")) })
        {
            var source = PassphraseSources.From(options, Typed("x"), _ => { }, Section, _ => "pass").Value!;
            var priv = Path.Combine(_dir, $"{options.From}.private.pem");
            var pub = Path.Combine(_dir, $"{options.From}.public.pem");

            SigningKeyFiles.Ensure(priv, pub, source);
            var first = File.ReadAllBytes(priv);
            SigningKeyFiles.Ensure(priv, pub, source);

            File.ReadAllText(priv).ShouldStartWith("-----BEGIN ENCRYPTED PRIVATE KEY-----");
            File.ReadAllBytes(priv).ShouldBe(first);
            Directory.EnumerateFiles(_dir, "*.tmp").ShouldBeEmpty();
        }
    }

    [Fact]
    public void TC_H10_env_and_file_warn_once_per_resolve_and_prompt_never()
    {
        var file = OwnerOnlyFile("pass\n");
        foreach (var (options, expected) in new[] { (new PassphraseOptions("env", "MY_PASS"), "env"), (new PassphraseOptions("file", File: file), "file") })
        {
            var warnings = new List<string>();
            var source = PassphraseSources.From(options, Typed("x"), warnings.Add, Section, _ => "pass").Value!;

            source.Read("p");

            warnings.ShouldBe([$"unattended signing key passphrase source '{expected}' is enabled; same-account agents may read it"]);
        }

        var none = new List<string>();
        PassphraseSources.From(new PassphraseOptions(), Typed("x"), none.Add, Section).Value!.Read("p");
        none.ShouldBeEmpty();
    }

    [Fact]
    public void TC_H11_the_warning_literal_appears_once_in_the_source_tree()
    {
        var src = Path.Combine(AgentWorkflow.Tests.Architecture.SourceTree.Root, "src");

        var hits = Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Count(f => File.ReadAllText(f).Contains("unattended signing key passphrase source"));

        hits.ShouldBe(1);
    }
}
