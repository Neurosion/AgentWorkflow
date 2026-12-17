using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Architecture;

// Whole-file PUT would clobber concurrent edits; writes must be token-checked PATCH.
// Create (POST temp + MOVE) and temp cleanup (DELETE) are confined to members whose inputs keep them off item notes.
public partial class StoreWriteFitnessTests
{
    // ---- Core and Stores ----
    // The stores have no HTTP: the file store writes
    // temp + rename, and Obsidian writes go through `obsidian eval` scripts that compare a content token before they change a note.

    private const string StoresFileSystem = "src/AgentWorkflow.Stores/FileSystem/";
    // Scratch script files for the Obsidian CLI runner (long script handed over by path, opt-in trace): never a vault or item write.
    private const string ScratchFile = "src/AgentWorkflow.Stores/Obsidian/ScriptFiles.cs";
    private const string ScriptsFile = "src/AgentWorkflow.Stores/Obsidian/ObsidianScripts.cs";

    [GeneratedRegex(@"\bHttpClient\b|\bHttpMethod\b|\bHttpRequestMessage\b|/vault/", RegexOptions.IgnoreCase)]
    private static partial Regex Http();

    // Direct filesystem mutation. The file store may do it (FileSystem folder, rules below); no other Core/Stores code may.
    [GeneratedRegex(@"\b(File|Directory)\s*\.\s*(Write\w*|Append\w*|Create\w*|Move|Copy|Delete|Replace|Open\w*|SetAttributes)\s*\(|\bnew\s+(FileStream|StreamWriter|FileInfo)\b|\bFileMode\.")]
    private static partial Regex FileMutation();

    // Whole-file overwrite in place: leaves a half-written file after a crash and clobbers a concurrent writer.
    [GeneratedRegex(@"File\s*\.\s*(WriteAll\w*|AppendAll\w*|Copy)\s*\((?!\s*temp\b)|FileMode\.(Create|Truncate)\b")]
    private static partial Regex InPlaceOverwrite();

    private static IEnumerable<(string Path, string Text)> EngineSources() =>
        new[] { "AgentWorkflow.Core", "AgentWorkflow.Stores" }.SelectMany(SourceTree.CSharpFiles)
            .Select(f => (Path.GetRelativePath(SourceTree.Root, f).Replace('\\', '/'), File.ReadAllText(f)));

    [Fact]
    public void Core_and_Stores_issue_no_http_and_never_address_vault_files_by_url() =>
        EngineSources().Where(s => Http().IsMatch(s.Text)).Select(s => s.Path).ShouldBeEmpty();

    [Fact]
    public void Only_the_file_store_touches_the_filesystem_and_Core_never_does() =>
        EngineSources()
            .Where(s => !s.Path.StartsWith(StoresFileSystem, StringComparison.Ordinal) && s.Path != ScratchFile && FileMutation().IsMatch(s.Text))
            .Select(s => s.Path)
            .ShouldBeEmpty();

    [Fact]
    public void The_file_store_scan_sees_the_store_it_polices() =>
        EngineSources().Where(s => s.Path.StartsWith(StoresFileSystem, StringComparison.Ordinal) && FileMutation().IsMatch(s.Text))
            .Select(s => Path.GetFileName(s.Path)).Order().ShouldBe(["FilePlanLog.cs", "FileStateStore.cs"]);

    [Fact]
    public void The_file_store_never_overwrites_a_file_in_place() =>
        EngineSources().Where(s => s.Path.StartsWith(StoresFileSystem, StringComparison.Ordinal) && InPlaceOverwrite().IsMatch(s.Text))
            .Select(s => s.Path).ShouldBeEmpty();

    [Theory]
    [InlineData("File.WriteAllText(path, text)")]
    [InlineData("await File.WriteAllBytesAsync(final, bytes, ct)")]
    [InlineData("new FileStream(p, FileMode.Create)")]
    [InlineData("File.Copy(a, b, true)")]
    public void In_place_detector_catches(string source) => InPlaceOverwrite().IsMatch(source).ShouldBeTrue();

    [Theory]
    [InlineData("await File.WriteAllBytesAsync(temp, bytes, ct)")]
    [InlineData("new FileStream(p, FileMode.CreateNew, FileAccess.Write)")]
    [InlineData("File.Move(temp, ItemPath(id), overwrite: true)")]
    public void In_place_detector_allows_temp_writes_exclusive_create_and_rename(string source) => InPlaceOverwrite().IsMatch(source).ShouldBeFalse();

    // Obsidian: the scripts are the only writers. A vault call that overwrites without a token check (modify, adapter.write, rename...)
    // is not on the list; `process` is the compare-and-swap, `create` is exclusive, `delete` follows the tombstone swap.
    private static readonly string[] AllowedVaultCalls =
        ["read", "getAbstractFileByPath", "getMarkdownFiles", "createFolder", "create", "process", "delete"];

    [GeneratedRegex(@"\bvault\.(\w+)")]
    private static partial Regex VaultCall();

    private static string Script(string name)
    {
        var text = File.ReadAllText(Path.Combine(SourceTree.Root, ScriptsFile));
        var start = text.IndexOf($"public static string {name}(", StringComparison.Ordinal);
        start.ShouldBeGreaterThanOrEqualTo(0, name);
        var next = text.IndexOf("public static string ", start + 1, StringComparison.Ordinal);
        return text[start..(next < 0 ? text.Length : next)];
    }

    [Fact]
    public void Obsidian_scripts_call_only_the_allowed_vault_operations() =>
        VaultCall().Matches(File.ReadAllText(Path.Combine(SourceTree.Root, ScriptsFile))).Select(m => m.Groups[1].Value).Distinct()
            .Except(AllowedVaultCalls).ShouldBeEmpty();

    [Fact]
    public void Obsidian_write_and_delete_swap_only_when_the_content_token_matches()
    {
        Script("Write").ShouldContain("vault.process(");
        Script("Write").ShouldContain("H(d)===D.expected");
        Script("Delete").ShouldContain("H(d)===D.expected");
        // The file goes only after the token-checked tombstone swap hit.
        var delete = Script("Delete");
        delete.IndexOf("vault.process(", StringComparison.Ordinal).ShouldBeLessThan(delete.IndexOf("if(!hit)", StringComparison.Ordinal));
        delete.IndexOf("if(!hit)", StringComparison.Ordinal).ShouldBeLessThan(delete.IndexOf("vault.delete(", StringComparison.Ordinal));
    }

    [Fact]
    public void Obsidian_create_is_exclusive_and_takes_over_only_an_empty_tombstone()
    {
        var create = Script("Create");

        create.ShouldContain("vault.create(");
        create.ShouldContain("d===''");
        create.ShouldNotContain("H(d)");
    }

    // Only the transport's CLI runner starts a process for Obsidian; the store and codecs talk to IObsidianTransport.
    [Fact]
    public void Only_the_CLI_runner_and_the_command_catalog_start_processes() =>
        EngineSources().Where(s => Regex.IsMatch(s.Text, @"\bProcessStartInfo\b|\bProcess\.Start\b")).Select(s => s.Path).Order()
            .ShouldBe(["src/AgentWorkflow.Core/Commands/ProcessCommandSource.cs", "src/AgentWorkflow.Stores/Obsidian/ObsidianCliRunner.cs"]);
}
