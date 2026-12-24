using System.Text;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// The README opens with a walkthrough GIF of the readme workflow and a link to the published viewer on that workflow.
// File-only checks: no browser, encoder or network, so the suite stays offline.
public sealed class ReadmeViewerLinkTests
{
    private const string ViewerLink = "viewer/index.html?url=../workflows/readme.json";
    private const string ViewerPage = "viewer/index.html";
    private const string GifReference = "docs/images/readme-walkthrough.gif";
    private const string GifName = "readme-walkthrough.gif";
    private const long GifLimitBytes = 5_000_000;

    private static string Readme => File.ReadAllText(Path.Combine(SourceTree.Root, "README.md")).Replace("\r\n", "\n");

    private static int FirstHeading(string readme) => readme.IndexOf("\n## ", StringComparison.Ordinal);

    private static IReadOnlyList<int> Occurrences(string text, string needle)
    {
        var found = new List<int>();
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + needle.Length, StringComparison.Ordinal))
            found.Add(at);
        return found;
    }

    private static bool FitsSizeRule(long bytes) => bytes > 0 && bytes < GifLimitBytes;

    private static string? GifProblem(byte[] bytes)
    {
        if (bytes.Length < 6) return $"GIF is {bytes.Length} bytes, too short for a header";
        var header = Encoding.ASCII.GetString(bytes, 0, 6);
        if (header != "GIF89a") return $"GIF header is '{header}', expected GIF89a";
        var loop = Encoding.ASCII.GetBytes("NETSCAPE2.0");
        return bytes.AsSpan().IndexOf(loop) < 0 ? "GIF has no NETSCAPE2.0 loop block, so it does not loop" : null;
    }

    private const int RestCentiseconds = 200;
    private const int MinDelayCentiseconds = 4;

    // Frame delays (centiseconds) from the graphic control extensions, read block by block so image data cannot be mistaken for one.
    private static IReadOnlyList<int> GifDelays(byte[] gif)
    {
        var delays = new List<int>();
        var at = 6 + 7;
        if (gif.Length < at) return delays;
        if ((gif[10] & 0x80) != 0) at += 3 * (1 << ((gif[10] & 7) + 1));
        while (at < gif.Length)
        {
            var kind = gif[at++];
            if (kind == 0x3B) break;
            if (kind == 0x21)
            {
                var label = gif[at++];
                if (label == 0xF9 && at + 4 < gif.Length) delays.Add(gif[at + 2] | (gif[at + 3] << 8));
                at = SkipSubBlocks(gif, at);
            }
            else if (kind == 0x2C)
            {
                at += 8;
                var flags = gif[at++];
                if ((flags & 0x80) != 0) at += 3 * (1 << ((flags & 7) + 1));
                at++;
                at = SkipSubBlocks(gif, at);
            }
            else break;
        }
        return delays;
    }

    private static int SkipSubBlocks(byte[] gif, int at)
    {
        while (at < gif.Length && gif[at] != 0) at += gif[at] + 1;
        return at + 1;
    }

    // Rests (>= 200 cs) number `states`; each gap between two rests holds at least 2 in-between frames; none flashes by in under 4 cs.
    private static string? MotionProblem(IReadOnlyList<int> delays, int states)
    {
        var rests = delays.Count(d => d >= RestCentiseconds);
        if (rests != states) return $"GIF has {rests} rest frames (delay >= {RestCentiseconds} cs), the workflow has {states} states";
        var fast = delays.Where(d => d < MinDelayCentiseconds).ToList();
        if (fast.Count > 0) return $"GIF has a frame delay of {fast[0]} cs, under {MinDelayCentiseconds} cs, which browsers play as 100 ms";
        var between = 0;
        var seenRest = false;
        foreach (var delay in delays)
        {
            if (delay < RestCentiseconds) { between++; continue; }
            if (seenRest && between < 2) return $"two rest frames have only {between} in-between frame(s) between them";
            seenRest = true;
            between = 0;
        }
        return null;
    }

    private static int StateCount()
    {
        var yaml = File.ReadAllText(Path.Combine(SourceTree.Root, "samples", "readme.workflow.yaml")).Replace("\r\n", "\n").Split('\n');
        var count = 0;
        var inStates = false;
        foreach (var line in yaml)
        {
            if (line == "    states:") { inStates = true; continue; }
            if (!inStates) continue;
            if (line.Length > 0 && !line.StartsWith("     ", StringComparison.Ordinal) && !line.StartsWith("#", StringComparison.Ordinal)) inStates = false;
            else if (System.Text.RegularExpressions.Regex.IsMatch(line, "^      [A-Za-z0-9-]+:\\s*$")) count++;
        }
        return count;
    }

    private static IReadOnlyList<string> StateNames()
    {
        var yaml = File.ReadAllText(Path.Combine(SourceTree.Root, "samples", "readme.workflow.yaml")).Replace("\r\n", "\n").Split('\n');
        var names = new List<string>();
        var inStates = false;
        foreach (var line in yaml)
        {
            if (line == "    states:") { inStates = true; continue; }
            if (!inStates) continue;
            if (line.Length > 0 && !line.StartsWith("     ", StringComparison.Ordinal) && !line.StartsWith("#", StringComparison.Ordinal)) inStates = false;
            else
            {
                var match = System.Text.RegularExpressions.Regex.Match(line, "^      ([A-Za-z0-9-]+):\\s*$");
                if (match.Success) names.Add(match.Groups[1].Value);
            }
        }
        return names;
    }

    // The text between the GIF image line and the first heading: numbered steps must match the workflow's states in order; each panel is named.
    private static string? ExplanationProblem(string readme, IReadOnlyList<string> states)
    {
        var gif = readme.IndexOf(GifReference, StringComparison.Ordinal);
        if (gif < 0) return $"README does not reference {GifReference}";
        var start = readme.IndexOf('\n', gif) + 1;
        var heading = readme.IndexOf("\n## ", start, StringComparison.Ordinal);
        var block = readme[start..(heading < 0 ? readme.Length : heading)];
        var steps = System.Text.RegularExpressions.Regex.Matches(block, "^\\d+\\. `([^`]+)`", System.Text.RegularExpressions.RegexOptions.Multiline)
            .Select(m => m.Groups[1].Value).ToList();
        if (!steps.SequenceEqual(states)) return $"README lists steps [{string.Join(", ", steps)}], the workflow has [{string.Join(", ", states)}]";
        var unnamed = new[] { "readme workflow", "diagram", "detail panel", "configuration panel" }.Where(word => !block.Contains(word, StringComparison.OrdinalIgnoreCase)).ToList();
        return unnamed.Count > 0 ? $"README text does not mention: {string.Join(", ", unnamed)}" : null;
    }

    private static string Explained(params string[] steps) =>
        $"![gif]({GifReference})\n\nThe readme workflow. Diagram, detail panel, configuration panel.\n\n{string.Join("\n", steps.Select((s, i) => $"{i + 1}. `{s}`: x"))}\n\n## Next\n";

    private static byte[] SyntheticGif(params int[] delays)
    {
        var bytes = new List<byte>(Encoding.ASCII.GetBytes("GIF89a")) { 1, 0, 1, 0, 0, 0, 0 };
        foreach (var delay in delays)
        {
            bytes.AddRange([0x21, 0xF9, 0x04, 0, (byte)(delay & 0xFF), (byte)(delay >> 8), 0, 0]);
            bytes.AddRange([0x2C, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 1, 0x44, 0]);
        }
        bytes.Add(0x3B);
        return [.. bytes];
    }

    private static string GifPath => Path.Combine(SourceTree.Root, "docs", "images", GifName);

    [Fact]
    public void Readme_LinksReadmeViewerTwiceBeforeFirstHeading()
    {
        var readme = Readme;
        var heading = FirstHeading(readme);
        var links = Occurrences(readme, ViewerLink);

        links.Count.ShouldBe(2, $"README has {links.Count} links to {ViewerLink}; expected the image link and the text link");
        links.ShouldAllBe(at => at < heading, $"a viewer link sits after the first heading at {heading}: {string.Join(", ", links)}");
    }

    [Fact]
    public void Readme_HasNoBareViewerLink()
    {
        var readme = Readme;
        var bare = Occurrences(readme, ViewerPage)
            .Where(at => string.CompareOrdinal(readme, at + ViewerPage.Length, "?url=", 0, 5) != 0)
            .Select(at => readme[..at].Count(c => c == '\n') + 1)
            .ToList();

        bare.ShouldBeEmpty($"viewer link without ?url= on README lines {string.Join(", ", bare)}");
    }

    [Fact]
    public void Gif_ReferencedBeforeFirstHeadingWithExactCase()
    {
        var readme = Readme;
        var at = readme.IndexOf(GifReference, StringComparison.Ordinal);
        var folder = Path.Combine(SourceTree.Root, "docs", "images");
        var names = Directory.Exists(folder) ? Directory.GetFiles(folder).Select(Path.GetFileName).ToList() : [];

        at.ShouldBeGreaterThanOrEqualTo(0, $"README does not reference {GifReference} with this exact case");
        at.ShouldBeLessThan(FirstHeading(readme), $"{GifReference} is referenced after the first heading");
        names.ShouldContain(GifName, $"docs/images holds no file named exactly {GifName}: {string.Join(", ", names)}");
    }

    [Fact]
    public void Gif_IsUnder5MB()
    {
        File.Exists(GifPath).ShouldBeTrue($"{GifReference} is missing");
        var length = new FileInfo(GifPath).Length;

        FitsSizeRule(length).ShouldBeTrue($"{GifReference} is {length} bytes; it must be above 0 and under {GifLimitBytes}");
    }

    [Fact]
    public void Gif_IsAnimatedAndLoops()
    {
        File.Exists(GifPath).ShouldBeTrue($"{GifReference} is missing");

        GifProblem(File.ReadAllBytes(GifPath)).ShouldBeNull();
    }

    [Theory]
    [InlineData(new byte[] { 0x47, 0x49, 0x46 }, false)]
    [InlineData(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }, false)]
    public void GifShape_RejectsBadInput(byte[] bytes, bool ok)
    {
        (GifProblem(bytes) is null).ShouldBe(ok);
    }

    [Fact]
    public void GifShape_RejectsOldHeaderAndMissingLoop()
    {
        GifProblem(Encoding.ASCII.GetBytes("GIF87a NETSCAPE2.0")).ShouldNotBeNull();
        GifProblem(Encoding.ASCII.GetBytes("GIF89a only one frame")).ShouldNotBeNull();
        GifProblem(Encoding.ASCII.GetBytes("GIF89a NETSCAPE2.0")).ShouldBeNull();
    }

    [Fact]
    public void Gif_HasOneRestPerStateAndInBetweenFramesBetween()
    {
        File.Exists(GifPath).ShouldBeTrue($"{GifReference} is missing");
        var delays = GifDelays(File.ReadAllBytes(GifPath));

        delays.Count.ShouldBeGreaterThan(0, "no frames found in the GIF");
        MotionProblem(delays, StateCount()).ShouldBeNull();
    }

    [Fact]
    public void MotionRule_AcceptsRestsWithInBetweenFrames()
    {
        var delays = GifDelays(SyntheticGif(250, 4, 8, 250, 8, 8, 250));

        delays.ShouldBe([250, 4, 8, 250, 8, 8, 250]);
        MotionProblem(delays, 3).ShouldBeNull();
    }

    [Fact]
    public void MotionRule_RejectsOneInBetweenFrame() => MotionProblem([250, 8, 250], 2).ShouldNotBeNull();

    [Fact]
    public void MotionRule_RejectsOneCentisecondDelay() => MotionProblem([250, 1, 8, 8, 250], 2).ShouldNotBeNull();

    [Fact]
    public void MotionRule_RejectsRestOf150Centiseconds() => MotionProblem([250, 8, 8, 150, 8, 8, 250], 3).ShouldNotBeNull();

    [Fact]
    public void Readme_ExplainsWalkthrough()
    {
        var states = StateNames();

        states.ShouldBe(["backlog", "ready", "in-review", "done"]);
        ExplanationProblem(Readme, states).ShouldBeNull();
    }

    [Fact]
    public void ExplanationRule_AcceptsMatchingText() =>
        ExplanationProblem(Explained("a", "b"), ["a", "b"]).ShouldBeNull();

    [Fact]
    public void ExplanationRule_RejectsSwappedMissingAndUnknownSteps()
    {
        ExplanationProblem(Explained("b", "a"), ["a", "b"]).ShouldNotBeNull();
        ExplanationProblem(Explained("a"), ["a", "b"]).ShouldNotBeNull();
        ExplanationProblem(Explained("a", "c"), ["a", "b"]).ShouldNotBeNull();
    }

    [Fact]
    public void ExplanationRule_RejectsUnnamedPanel() =>
        ExplanationProblem(Explained("a").Replace("detail panel", "side bar"), ["a"]).ShouldNotBeNull();

    [Fact]
    public void StateCount_MatchesTheReadmeWorkflow() => StateCount().ShouldBe(4);

    [Fact]
    public void Script_SizeLimitMatchesTheTestLimit()
    {
        var script = File.ReadAllText(Path.Combine(SourceTree.Root, "scripts", "record-readme-gif.ps1"));

        script.ShouldContain($"$maxGifBytes = {GifLimitBytes}");
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(4_999_999, true)]
    [InlineData(5_000_000, false)]
    public void SizeRule_Boundaries(long bytes, bool ok) => FitsSizeRule(bytes).ShouldBe(ok);

    [Fact]
    public void DevSetup_NamesGifCommandAndTools()
    {
        var doc = File.ReadAllText(Path.Combine(SourceTree.Root, "docs", "dev-setup.md"));
        var script = Path.Combine(SourceTree.Root, "scripts", "record-readme-gif.ps1");
        var missing = new[] { "pwsh scripts/record-readme-gif.ps1", "ffmpeg", "Python", "Edge", "in-between", "5000000", "keeps the committed GIF" }
            .Where(word => !doc.Contains(word, StringComparison.Ordinal)).ToList();

        missing.ShouldBeEmpty($"docs/dev-setup.md lacks: {string.Join(", ", missing)}");
        File.Exists(script).ShouldBeTrue("scripts/record-readme-gif.ps1 is missing");
    }
}
