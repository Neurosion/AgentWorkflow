using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Tests that build the sample command catalog directly bind {repo} to the checkout and can mutate it.
// SampleRepo is the one place that builds it, over a throwaway repository behind a guard.
public class SampleCatalogFitnessTests
{
    private const string CatalogFile = "\"commands.yaml\"";
    private static readonly string[] CatalogBuilds = ["CatalogCommandSource.Parse(", "EngineComposition.Catalog("];
    private static readonly string[] Allowed = ["SampleRepo.cs", "SampleCatalogFitnessTests.cs"];

    private static bool BuildsSampleCatalog(string path, string text) =>
        !Allowed.Contains(Path.GetFileName(path)) && text.Contains(CatalogFile) && CatalogBuilds.Any(text.Contains);

    private static List<string> Offenders(IEnumerable<(string Path, string Text)> files) =>
        files.Where(f => BuildsSampleCatalog(f.Path, f.Text)).Select(f => f.Path).Order().ToList();

    [Fact]
    public void No_test_builds_the_sample_catalog_outside_SampleRepo()
    {
        var tests = Path.Combine(SourceTree.Root, "tests");
        var files = Directory.EnumerateFiles(tests, "*.cs", SearchOption.AllDirectories)
            .Where(f => !IsBuildOutput(Path.GetRelativePath(tests, f)))
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), File.ReadAllText(f)));

        Offenders(files).ShouldBeEmpty("Use SampleRepo.Catalog() instead of building the sample catalog directly.");
    }

    [Fact]
    public void A_file_with_commands_yaml_and_a_catalog_parse_is_reported_by_path() =>
        Offenders([("tests/X/Offender.cs", $"File.ReadAllText({CatalogFile}); CatalogCommandSource.Parse(t, h);")])
            .ShouldBe(["tests/X/Offender.cs"]);

    [Theory]
    [InlineData("var f = \"commands.yaml\";")]
    [InlineData("CatalogCommandSource.Parse(t, h);")]
    public void One_literal_alone_is_not_reported(string text) =>
        Offenders([("tests/X/Ok.cs", text)]).ShouldBeEmpty();

    [Theory]
    [InlineData("tests/AgentWorkflow.Core.Tests/Support/SampleRepo.cs")]
    [InlineData("tests/AgentWorkflow.Tests/Architecture/SampleCatalogFitnessTests.cs")]
    public void The_helper_and_this_test_are_exempt(string path) =>
        Offenders([(path, $"{CatalogFile} CatalogCommandSource.Parse(")]).ShouldBeEmpty();

    [Fact]
    public void A_composition_catalog_build_of_commands_yaml_is_reported() =>
        Offenders([("tests/X/Comp.cs", $"{CatalogFile} EngineComposition.Catalog(cfg)")]).ShouldBe(["tests/X/Comp.cs"]);

    private static bool IsBuildOutput(string relative) =>
        relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Any(p => p is "bin" or "obj");
}
