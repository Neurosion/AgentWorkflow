using AgentWorkflow.Application.Flows;
using AgentWorkflow.Core.Commands;
using AgentWorkflow.Core.Contracts;
using AgentWorkflow.LegacyNotes;
using AgentWorkflow.Stores.Obsidian;

// One-time migration of legacy Obsidian work-item notes. Delete with the legacy support (AGENTWF-US-146).
//   dry-run --report <base> [options]   read every note, write <base>.json and <base>.md; changes nothing in the vault
//   apply   --report <base> [options]   write the notes the report lists, each with the token the report holds
//   verify  [--report <base>] [options] count notes the store cannot decode, parents that do not resolve, leftover `transitions`
// options: --workflow <file> --commands <file> [--folder <vault folder>] [--vault <name>] [--command <obsidian cli>]
// Defaults come from the server's env names: Workflows__default__Path, Commands__Path, Obsidian__Folder, Obsidian__Vault.
return await Cli.Run(args);

internal static class Cli
{
    private const string Usage = "usage: LegacyNotes <dry-run|apply|verify> [--report <base>] --workflow <file> --commands <file> [--folder F] [--vault V] [--command C]";

    public static async Task<int> Run(string[] args)
    {
        if (args.Length == 0 || args[0] is not ("dry-run" or "apply" or "verify")) return Fail(Usage);
        var opts = Options(args.Skip(1).ToArray());
        string Get(string key, string env, string? fallback = null) =>
            opts.GetValueOrDefault(key) ?? Environment.GetEnvironmentVariable(env) ?? fallback ?? "";
        var workflow = Get("workflow", "Workflows__default__Path");
        var commands = Get("commands", "Commands__Path");
        var folder = Get("folder", "Obsidian__Folder", "work-items");
        var vault = opts.GetValueOrDefault("vault") ?? Environment.GetEnvironmentVariable("Obsidian__Vault");
        var command = opts.GetValueOrDefault("command") ?? "obsidian";
        var report = opts.GetValueOrDefault("report");
        if (workflow.Length == 0) return Fail("--workflow is required");
        if (args[0] != "verify" && report is null) return Fail("--report <base> is required");

        var layout = LoadLayout(workflow, commands);
        if (!layout.IsOk) return Fail($"workflow: [{layout.Violation!.Code}] {layout.Violation.Message}");
        var storeOptions = new ObsidianStoreOptions(folder, command, Vault: vault);
        var transport = new ObsidianCli(new ObsidianCliRunner(storeOptions), storeOptions.ListBatchSize);
        var runner = new MigrationRunner(transport, new NoteCodec(layout.Value!.Layout), folder, layout.Value.Moves);

        return args[0] switch
        {
            "dry-run" => await DryRun(runner, report!, transport, folder),
            "apply" => await Apply(runner, report!),
            _ => await Verify(runner, report),
        };
    }

    private static async Task<int> DryRun(MigrationRunner runner, string basePath, IObsidianTransport transport, string folder)
    {
        var made = await runner.DryRun(DateTimeOffset.UtcNow, CancellationToken.None);
        if (!made.IsOk) return Fail($"dry-run: [{made.Violation!.Code}] {made.Violation.Message}");
        var r = made.Value!;
        await File.WriteAllTextAsync(basePath + ".json", r.ToJson());
        await File.WriteAllTextAsync(basePath + ".md", r.ToMarkdown());
        Console.WriteLine($"listed {r.Listed}: changed {r.Changed}, unchanged {r.Unchanged}, not-migratable {r.NotMigratable}, not-an-item {r.NotAnItem}");
        Console.WriteLine($"legacy notes (transitions) {r.LegacyNotes}; undecodable before {r.DecodeFailures}; orphans {r.Orphans.Count}");
        var tooLong = r.OverNoteLimit();
        Console.WriteLine($"writes {r.Changed}; notes over {ObsidianStoreModule.MaxNoteBytes} bytes: {tooLong.Count}{(tooLong.Count > 0 ? " (" + string.Join(", ", tooLong) + ")" : "")}");
        var reasons = r.Notes.Where(n => n.Status == NoteStatus.NotMigratable).GroupBy(n => n.Reason ?? "").OrderByDescending(g => g.Count());
        foreach (var g in reasons) Console.WriteLine($"not-migratable x{g.Count()}: {g.Key} ({string.Join(", ", g.Take(3).Select(n => n.Id))}{(g.Count() > 3 ? ", ..." : "")})");
        Console.WriteLine($"report: {basePath}.json, {basePath}.md");
        return 0;
    }

    private static async Task<int> Apply(MigrationRunner runner, string basePath)
    {
        var report = MigrationReport.FromJson(await File.ReadAllTextAsync(basePath + ".json"));
        if (report is null) return Fail("the report JSON is empty");
        var result = await runner.Apply(report, CancellationToken.None);
        Console.WriteLine($"written {result.Written} (token-checked single-note writes; wholesale writes {result.WholesaleWrites}); stale {result.Stale.Count}; failed {result.Failed.Count}");
        foreach (var id in result.Stale) Console.WriteLine($"stale-token, skipped: {id}");
        foreach (var f in result.Failed) Console.WriteLine($"failed: {f}");
        return result.Stale.Count + result.Failed.Count == 0 ? 0 : 1;
    }

    private static async Task<int> Verify(MigrationRunner runner, string? basePath)
    {
        var report = basePath is not null && File.Exists(basePath + ".json") ? MigrationReport.FromJson(await File.ReadAllTextAsync(basePath + ".json")) : null;
        var made = await runner.Verify(report, CancellationToken.None);
        if (!made.IsOk) return Fail($"verify: [{made.Violation!.Code}] {made.Violation.Message}");
        var v = made.Value!;
        Console.WriteLine($"listed {v.Listed} (not items {v.NotAnItem})");
        Console.WriteLine($"decode failures {v.DecodeFailures.Count}; unresolved parents {v.UnresolvedParents.Count}; notes with transitions {v.TransitionsRemaining.Count}; log count mismatches {v.LogCountMismatches.Count}");
        foreach (var line in v.DecodeFailures.Concat(v.UnresolvedParents).Concat(v.TransitionsRemaining).Concat(v.LogCountMismatches)) Console.WriteLine("  " + line);
        var clean = v.DecodeFailures.Count + v.UnresolvedParents.Count + v.TransitionsRemaining.Count + v.LogCountMismatches.Count == 0;
        return clean ? 0 : 1;
    }

    private sealed record Loaded(PartLayout Layout, DeclaredMoves Moves);

    private static Outcome<Loaded> LoadLayout(string workflow, string commands)
    {
        CatalogCommandSource? catalog = null;
        if (commands.Length > 0)
        {
            var parsed = CatalogCommandSource.Parse(File.ReadAllText(commands), new HostLayout(Directory.GetCurrentDirectory()));
            if (!parsed.IsOk) return Outcome<Loaded>.Fail(parsed.Violation!);
            catalog = parsed.Value;
        }
        var loaded = EngineWorld.Load(workflow, null, catalog);
        return loaded.IsOk
            ? new Outcome<Loaded>.Ok(new Loaded(PartLayout.Of(loaded.Value!.Parts ?? PartSet.Empty), DeclaredMoves.Of(loaded.Value.Actions)))
            : Outcome<Loaded>.Fail(loaded.Violation!);
    }

    private static Dictionary<string, string> Options(string[] args)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < args.Length; i += 2) map[args[i].TrimStart('-')] = args[i + 1];
        return map;
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        return 2;
    }
}
