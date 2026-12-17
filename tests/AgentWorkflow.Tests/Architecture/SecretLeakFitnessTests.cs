using System.Diagnostics;
using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Tracked files never carry a user profile path, a token file path or a signed token, and the ignore rules keep agent docs and tokens
// out of git. Placeholders that look like a leak (docs show `/home/runner/`) are listed in leak-placeholders.txt.
public sealed partial class SecretLeakFitnessTests
{
    private const string Self = "tests/AgentWorkflow.Tests/Architecture/SecretLeakFitnessTests.cs";
    private const string PlaceholderFile = "tests/AgentWorkflow.Tests/Architecture/leak-placeholders.txt";
    private const int MaxBytes = 2_000_000;

    // Paths that must stay ignored: the folders setup, run and the agent hosts write session files, tokens and local settings into.
    private static readonly string[] IgnoredPaths =
    [
        ".agentworkflow/local.env",
        ".agentworkflow/tokens/run.token",
        ".claude/agentworkflow/session.json",
        ".agents/agentworkflow/session.json",
        ".claude/settings.local.json",
    ];

    [GeneratedRegex(@"(?i)[a-z]:[\\/]+Users[\\/]+(?<name>[^\\/\s""'`<>|*?:]+)[\\/]")]
    private static partial Regex WindowsProfile();

    [GeneratedRegex(@"(?<![\w.-])/(?:home|Users)/(?<name>[A-Za-z0-9_.-]+)/")]
    private static partial Regex UnixProfile();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]{8,}\.eyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}")]
    private static partial Regex SignedToken();

    [GeneratedRegex(@"[\\/]\.?agentworkflow[\\/][^\s""'`]*\.(?:token|jwt)\b")]
    private static partial Regex TokenFilePath();

    // One line per finding: "<file>:<line>: <what>". `allowed` holds placeholder names and token text fragments.
    internal static IReadOnlyList<string> Scan(IEnumerable<(string Path, string Text)> files, Allowlist allowed)
    {
        var findings = new List<string>();
        foreach (var (path, text) in files)
        {
            var lines = text.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                foreach (var what in Findings(line, allowed)) findings.Add($"{path}:{i + 1}: {what}");
            }
        }

        return findings;
    }

    private static IEnumerable<string> Findings(string line, Allowlist allowed)
    {
        foreach (var regex in new[] { WindowsProfile(), UnixProfile() })
        {
            foreach (Match m in regex.Matches(line))
            {
                var name = m.Groups["name"].Value;
                if (!allowed.Names.Contains(name)) yield return $"user profile path of '{name}'";
            }
        }

        foreach (Match m in TokenFilePath().Matches(line))
        {
            if (!allowed.Fragments.Any(a => m.Value.Contains(a, StringComparison.Ordinal))) yield return $"token file path {m.Value.Trim()}";
        }

        foreach (Match m in SignedToken().Matches(line))
        {
            if (!allowed.Fragments.Any(a => m.Value.Contains(a, StringComparison.Ordinal))) yield return "signed token (eyJ...)";
        }
    }

    // The ignore rules that no longer cover a required path, each named by its path.
    internal static IReadOnlyList<string> IgnoreProblems(Func<string, bool> isIgnored) =>
        [.. IgnoredPaths.Where(p => !isIgnored(p)).Select(p => $"{p} is not ignored by .gitignore")];

    // Profile names match the path segment exactly; token fragments match as substrings, so the two kinds never share a list.
    internal sealed record Allowlist(IReadOnlySet<string> Names, IReadOnlySet<string> Fragments);

    internal static Allowlist Allowed(string text)
    {
        var lines = text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0 && !l.StartsWith('#')).ToList();
        HashSet<string> Of(string kind) => lines.Where(l => l.StartsWith(kind + ":", StringComparison.Ordinal)).Select(l => l[(kind.Length + 1)..].Trim()).ToHashSet(StringComparer.Ordinal);
        return new Allowlist(Of("profile"), Of("token"));
    }

    private static string Git(string arguments, out int exit)
    {
        var info = new ProcessStartInfo("git", arguments)
        {
            WorkingDirectory = SourceTree.Root,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        exit = process.ExitCode;
        return output;
    }

    private static IEnumerable<(string Path, string Text)> TrackedTextFiles()
    {
        var listed = Git("ls-files -z", out var exit);
        exit.ShouldBe(0, "git ls-files failed");
        foreach (var relative in listed.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var normalised = relative.Replace('\\', '/');
            if (normalised == Self) continue;
            var path = Path.Combine(SourceTree.Root, relative);
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaxBytes) continue;
            var bytes = File.ReadAllBytes(path);
            if (Array.IndexOf(bytes, (byte)0, 0, Math.Min(bytes.Length, 8000)) >= 0) continue;
            yield return (normalised, System.Text.Encoding.UTF8.GetString(bytes));
        }
    }

    [Fact]
    public void Tracked_files_hold_no_user_path_token_file_path_or_signed_token()
    {
        var allowed = Allowed(File.ReadAllText(Path.Combine(SourceTree.Root, PlaceholderFile)));

        var findings = Scan(TrackedTextFiles(), allowed);

        findings.ShouldBeEmpty(string.Join('\n', findings.Take(20)));
    }

    [Fact]
    public void Ignore_rules_cover_agent_docs_and_tokens()
    {
        var problems = IgnoreProblems(path =>
        {
            Git($"check-ignore -q --no-index -- \"{path}\"", out var exit);
            return exit == 0;
        });

        problems.ShouldBeEmpty(string.Join('\n', problems));
    }

    [Fact]
    public void The_fitness_check_runs_on_every_platform_and_scans_a_non_empty_file_list()
    {
        TrackedTextFiles().Any().ShouldBeTrue();
    }

    private static readonly Allowlist Placeholders = Allowed("profile: user\nprofile: runner\nprofile: me\n# comment\ntoken: eyJPLACEHOLDER");

    private static string Win(string name) => "C:" + "\\Users\\" + name + "\\proj";

    [Fact]
    public void A_user_profile_path_is_flagged_by_file_and_a_placeholder_passes()
    {
        var findings = Scan([("a.md", "see " + Win("alice") + " here"), ("b.md", "see " + Win("user") + " and /home/runner/work"), ("c.md", "/home/bob/x")], Placeholders);

        findings.ShouldBe(["a.md:1: user profile path of 'alice'", "c.md:1: user profile path of 'bob'"]);
    }

    [Fact]
    public void A_token_file_path_and_a_signed_token_are_flagged_and_other_base64_passes()
    {
        const string Jwt = "eyJhbGciOiJFUzI1NiJ9.eyJ3b3JrZmxvd0lkIjoiZCJ9.c2lnbmF0dXJlYnl0ZXM";
        var findings = Scan(
        [
            ("a.md", "token at /repo/.agentworkflow/tokens/dev.token now"),
            ("b.md", "Identity__Credential=" + Jwt),
            ("c.md", "token " + Jwt.Replace("eyJhbGciOiJFUzI1NiJ9", "eyJPLACEHOLDER12345")),
            ("d.md", "aGVsbG8gd29ybGQgdGhpcyBpcyBub3QgYSBqd3Q= and a.b.c"),
        ], Placeholders);

        findings.Count.ShouldBe(2);
        findings[0].ShouldStartWith("a.md:1: token file path");
        findings[1].ShouldBe("b.md:1: signed token (eyJ...)");
    }

    [Fact]
    public void A_real_token_or_token_path_containing_a_profile_placeholder_is_still_flagged()
    {
        var jwt = "eyJhbGciOiJFUzI1NiJ9.eyJ3b3JrZmxvd0lkIjoiZCJ9.c2lnbmF0dXJl" + "me" + "Ynl0ZXM";
        var findings = Scan([("a.md", "Identity__Credential=" + jwt), ("b.md", "at /repo/.agentworkflow/tokens/username.token")], Placeholders);

        findings.Count.ShouldBe(2);
        findings[0].ShouldBe("a.md:1: signed token (eyJ...)");
        findings[1].ShouldStartWith("b.md:1: token file path");
    }

    [Fact]
    public void A_token_fragment_does_not_exempt_a_profile_path_and_a_profile_name_matches_exactly()
    {
        var findings = Scan([("a.md", "/home/eyJPLACEHOLDER/x"), ("b.md", "/home/username/x")], Placeholders);

        findings.ShouldBe(["a.md:1: user profile path of 'eyJPLACEHOLDER'", "b.md:1: user profile path of 'username'"]);
    }

    [Fact]
    public void An_empty_file_list_passes()
    {
        Scan([], Placeholders).ShouldBeEmpty();
    }

    [Fact]
    public void A_missing_ignore_rule_names_the_path()
    {
        var problems = IgnoreProblems(path => path != ".claude/agentworkflow/session.json");

        problems.ShouldBe([".claude/agentworkflow/session.json is not ignored by .gitignore"]);
    }

    [Fact]
    public void Line_numbers_and_separators_are_reported_for_the_file_that_holds_the_leak()
    {
        var findings = Scan([("dir/x.md", "ok\nok\n" + Win("carol"))], Placeholders);

        findings.ShouldBe(["dir/x.md:3: user profile path of 'carol'"]);
    }
}
