using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Whole-file PUT would clobber concurrent edits; writes must be token-checked PATCH.
public partial class StoreWriteFitnessTests
{
    [GeneratedRegex("""HttpMethod\s*\.\s*Put\b|"put"|\bPut\w*Async\s*\(""", RegexOptions.IgnoreCase)]
    private static partial Regex PutUsage();

    [Fact]
    public void Infrastructure_never_issues_a_put()
    {
        var offenders = SourceTree.CSharpFiles("AgentWorkflow.Infrastructure")
            .Where(f => PutUsage().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(SourceTree.Root, f));

        offenders.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("new HttpRequestMessage(HttpMethod.Put, uri)")]
    [InlineData("await http.PutAsync(uri, body, ct)")]
    [InlineData("await http.PutAsJsonAsync(uri, body, ct)")]
    [InlineData("new HttpMethod(\"PUT\")")]
    public void Detector_catches_put(string source) => PutUsage().IsMatch(source).ShouldBeTrue();

    [Theory]
    [InlineData("new HttpRequestMessage(HttpMethod.Patch, uri)")]
    [InlineData("await OutputAsync(ct)")]
    [InlineData("var input = ComputeAsync();")]
    public void Detector_ignores_non_put(string source) => PutUsage().IsMatch(source).ShouldBeFalse();
}
