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
        var missing = new[] { "pwsh scripts/record-readme-gif.ps1", "ffmpeg", "Python", "Edge" }
            .Where(word => !doc.Contains(word, StringComparison.Ordinal)).ToList();

        missing.ShouldBeEmpty($"docs/dev-setup.md lacks: {string.Join(", ", missing)}");
        File.Exists(script).ShouldBeTrue("scripts/record-readme-gif.ps1 is missing");
    }
}
