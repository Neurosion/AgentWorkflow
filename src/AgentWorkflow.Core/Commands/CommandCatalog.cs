using System.Globalization;
using System.Text.RegularExpressions;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// A command source whose `with:` values may carry {placeholders}. The loader refuses placeholders for any other command.
public interface IExpandsPlaceholders : ICommandSource
{
    bool Expands(string command);
}

// Where {repo}, {worktree} and {branch} come from: the server's worktree settings. Without a RepoRoot those placeholders have no value.
public sealed record HostLayout(string RepoRoot, string BranchPattern = "task/{id}", string PathPattern = "agents/worktrees/{id}")
{
    public bool Configured => Path.IsPathRooted(RepoRoot);

    public string Branch(string id) => BranchPattern.Replace("{id}", id, StringComparison.Ordinal);

    public string Worktree(string id) => Path.GetFullPath(Path.Combine(RepoRoot, PathPattern.Replace("{id}", id, StringComparison.Ordinal)));
}

// The command catalog: a YAML allowlist of the processes a workflow `before:`, `after:` or `do:` step may run (see samples/commands.yaml).
//   commands: {<name>: {executable, inputs?, env?, working-directory?, timeout?, max-output?, unless?, records?, read-only?, hint?, expect-output?, reject-output?, report-lines?, refusal-code?, description?}}
// executable: a bare name, or {name, args}. An arg is a string or a group {if: <input>, args} / {unless: <input>, args} / {if: {input, equals}, args}.
// inputs: a bare pattern (required) or {pattern, required?: false, default?}. A value must match the pattern in full and may not start with '-'.
// env: NAME passes the server's value through; NAME: value is fixed; NAME: {from: VAR} copies VAR under another name. Nothing else is visible.
// Placeholders in `with` values, `working-directory`, `unless.exists` and args: {item.id|type|state|parent}, {actor}, {branch}, {repo}, {worktree},
// {item.parent.worktree} and {item.parent.branch} (the tree and branch of the item's parent, which a child task shares; no value when it has no parent),
// {links.<kind>.branch} (the branches of the item's stored relation targets of that kind, comma-joined in stored order; empty when it has none),
// {output.<key>} (the submitted output), {field.<name>} (a scalar field of the item, for example one set-field wrote), and the command's own inputs (args only). A value is expanded once and never re-scanned.
// unless: {exists: <path>} skips the command when the path exists; {succeeds: <command>} skips it when that read-only command exits 0 (non-zero runs it; any other failure fails it).
// read-only: true declares the command changes nothing outside its own process (a guard such as a build or a rev-parse). Default false: a command is
// assumed to have side effects, so a dry run (submit dryRun, claim candidate previews) skips it and says so; only read-only commands still veto there.
// refusal-code: the kebab-case code a refusal carries when the command is a guard that comes out false. An `if` naming a catalog command without one fails the load
// (`missing-refusal-code`); a link's own `if` keeps `link-unsatisfied`.
// expect-output: <regex> fails a command that exits 0 unless the pattern is found in its stdout.
// reject-output: {pattern: <regex>, message: <text>} fails a command whose stdout matches the pattern, whatever its exit code; checked before the exit code.
// A catalog command is a Reads command, so it can sit in before/after. `records` is checked and then ignored: a Reads command cannot write the activity (known gap).
public sealed class CatalogCommandSource : IExpandsPlaceholders
{
    private static readonly TimeSpan RegexTimeout = TimeSpan.FromSeconds(2);
    private static readonly Regex Placeholder = new(@"\{([A-Za-z][\w.\-]*)\}", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly Regex Duration = new(@"\A(\d{1,4})(s|m|h)\z", RegexOptions.CultureInvariant, RegexTimeout);
    private static readonly string[] CommandKeys = ["executable", "inputs", "env", "working-directory", "timeout", "max-output", "unless", "records", "read-only", "hint", "expect-output", "reject-output", "report-lines", "refusal-code", "description"];
    private static readonly string[] Standard = ["item.id", "item.type", "item.state", "item.parent", "item.parent.branch", "item.parent.worktree", "actor", "branch", "repo", "worktree"];

    private readonly Dictionary<string, Entry> _commands;
    private readonly HostLayout _host;

    private sealed record Input(Regex Pattern, bool Required, string? Default);

    // Exactly one field is set: a path whose existence skips the command, or a read-only catalog command whose success skips it.
    private sealed record UnlessProbe(string? Exists, string? Succeeds);

    private sealed record ArgGroup(string? Literal, string? If, string? Unless, string? EqualsValue, List<string>? Args);

    private sealed record Entry(string Executable, List<ArgGroup> Args, Dictionary<string, Input> Inputs, List<string> EnvPass,
        Dictionary<string, string> EnvSet, Dictionary<string, string> EnvFrom, string? WorkingDirectory, TimeSpan Timeout, int MaxOutput, UnlessProbe? Unless, bool ReadOnly, string? RefusalCode, string? Hint = null, string? ExpectOutput = null, OutputRejection? RejectOutput = null, string? ReportLines = null, string? Description = null);

    private CatalogCommandSource(Dictionary<string, Entry> commands, HostLayout host)
    {
        _commands = commands;
        _host = host;
    }

    public bool Expands(string command) => _commands.ContainsKey(command);

    public IEnumerable<string> Names => _commands.Keys;

    // Command name -> the author's `description`, for the commands that have one.
    public IReadOnlyDictionary<string, string> Descriptions =>
        _commands.Where(c => c.Value.Description is not null).ToDictionary(c => c.Key, c => c.Value.Description!, StringComparer.Ordinal);

    public IEnumerable<CommandSpec> Specs() =>
        _commands.Select(kv => new CommandSpec(kv.Key, Effect.Reads, kv.Value.Timeout, (c, ct) => Run(kv.Key, kv.Value, c, ct), SideEffects: !kv.Value.ReadOnly, RefusalCode: kv.Value.RefusalCode, External: true));

    private static readonly Regex LinksBranch = new(@"\Alinks\.([A-Za-z][\w\-]*)\.branch\z", RegexOptions.CultureInvariant, RegexTimeout);

    private static bool IsDynamic(string name) =>
        (name.StartsWith("output.", StringComparison.Ordinal) && name.Length > 7) || (name.StartsWith("field.", StringComparison.Ordinal) && name.Length > 6) || LinksBranch.IsMatch(name);

    // Placeholder variables allowed in a workflow's `with:` value; null when every one is known.
    public static string? UnknownVariable(string value)
    {
        foreach (Match m in Placeholder.Matches(value))
        {
            var name = m.Groups[1].Value;
            if (!Standard.Contains(name) && !IsDynamic(name)) return name;
        }
        return null;
    }

    public static bool UsesOutput(string value) =>
        Placeholder.Matches(value).Any(m => m.Groups[1].Value.StartsWith("output.", StringComparison.Ordinal));

    public static Outcome<CatalogCommandSource> Parse(string yaml, HostLayout host, Func<string, string>? locate = null)
    {
        try
        {
            var root = YamlTree.Read(yaml ?? "") as YMap ?? throw Bad("", "the catalog needs a 'commands:' map");
            if (root.Items.Keys.Any(k => k != "commands")) throw Bad(root.Items.Keys.First(k => k != "commands"), "unknown key");
            if (!root.Items.TryGetValue("commands", out var node) || node is not YMap commands) throw Bad("commands", "expected a map of commands");
            var parsed = new Dictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var (name, body) in commands.Items)
            {
                var entry = ParseEntry(name, body is YMap m ? m : throw Bad($"commands.{name}", "expected a map"));
                parsed[name] = locate is null ? entry : entry with { Executable = locate(entry.Executable) };
            }
            CheckProbes(parsed);
            return new Outcome<CatalogCommandSource>.Ok(new CatalogCommandSource(parsed, host));
        }
        catch (YamlLoadException e)
        {
            return Outcome<CatalogCommandSource>.Fail(e.Code, e.Message);
        }
    }

    // A probe runs with no inputs, so it must be read-only (it may run in a dry run), need no input, and not chain into another probe.
    private static void CheckProbes(Dictionary<string, Entry> commands)
    {
        foreach (var (name, entry) in commands)
        {
            if (entry.Unless?.Succeeds is not { } probe) continue;
            var path = $"commands.{name}.unless.succeeds";
            if (probe == name) throw Bad(path, "a command cannot probe itself");
            if (!commands.TryGetValue(probe, out var target)) throw Bad(path, $"unknown command '{probe}'");
            if (!target.ReadOnly) throw Bad(path, $"'{probe}' must be read-only: true");
            if (target.Inputs.Values.Any(i => i.Required && i.Default is null)) throw Bad(path, $"'{probe}' takes a required input; a probe gets none");
            if (target.Unless?.Succeeds is not null) throw Bad(path, $"'{probe}' has its own unless.succeeds; probes do not chain");
            var texts = target.Args.SelectMany(g => g.Literal is not null ? [g.Literal] : g.Args ?? []).Append(target.WorkingDirectory ?? "");
            if (texts.Any(UsesOutput)) throw Bad(path, $"'{probe}' uses {{output.<key>}}; a probe gets no output");
        }
    }

    private static YamlLoadException Bad(string path, string why) => YamlLoadException.At("invalid-value", path, why);

    private static Entry ParseEntry(string name, YMap body)
    {
        var p = $"commands.{name}";
        foreach (var key in body.Items.Keys.Where(k => !CommandKeys.Contains(k))) throw Bad($"{p}.{key}", "unknown key");
        if (body.Items.TryGetValue("records", out var records) && records is not YScalar { Text.Length: > 0 }) throw Bad($"{p}.records", "expected an activity kind");
        if (!body.Items.TryGetValue("executable", out var exe)) throw Bad(p, "needs an executable");

        string executable;
        var args = new List<ArgGroup>();
        if (exe is YScalar es) executable = es.Text;
        else if (exe is YMap em)
        {
            foreach (var key in em.Items.Keys.Where(k => k is not ("name" or "args"))) throw Bad($"{p}.executable.{key}", "unknown key");
            executable = em.Items.GetValueOrDefault("name") is YScalar n ? n.Text : throw Bad($"{p}.executable.name", "needs a name");
            if (em.Items.GetValueOrDefault("args") is YSeq seq)
                for (var i = 0; i < seq.Items.Count; i++) args.Add(ParseArg(seq.Items[i], $"{p}.executable.args[{i}]"));
            else if (em.Items.ContainsKey("args")) throw Bad($"{p}.executable.args", "expected a list");
        }
        else throw Bad($"{p}.executable", "expected a name or {name, args}");
        if (string.IsNullOrWhiteSpace(executable) || executable.IndexOfAny(['/', '\\', ' ']) >= 0) throw Bad($"{p}.executable", "a bare program name is expected");

        var inputs = new Dictionary<string, Input>(StringComparer.Ordinal);
        if (body.Items.GetValueOrDefault("inputs") is { } inode)
        {
            if (inode is not YMap imap) throw Bad($"{p}.inputs", "expected a map");
            foreach (var (iname, ivalue) in imap.Items) inputs[iname] = ParseInput(ivalue, $"{p}.inputs.{iname}");
        }
        foreach (var group in args)
        {
            foreach (var reference in new[] { group.If, group.Unless }.OfType<string>())
                if (!inputs.ContainsKey(reference)) throw Bad($"{p}.executable.args", $"'{reference}' is not a declared input");
            foreach (var text in group.Args ?? [group.Literal!]) CheckTemplate(text, inputs, $"{p}.executable.args");
        }

        var pass = new List<string>();
        var fixedEnv = new Dictionary<string, string>(StringComparer.Ordinal);
        var from = new Dictionary<string, string>(StringComparer.Ordinal);
        if (body.Items.GetValueOrDefault("env") is { } env)
        {
            if (env is not YSeq eseq) throw Bad($"{p}.env", "expected a list");
            foreach (var item in eseq.Items)
            {
                if (item is YScalar s) pass.Add(s.Text);
                else if (item is YMap { Items.Count: 1 } m)
                {
                    var (k, v) = m.Items.Single();
                    if (v is YScalar vs) fixedEnv[k] = vs.Text;
                    else if (v is YMap { Items.Count: 1 } fm && fm.Items.GetValueOrDefault("from") is YScalar src) from[k] = src.Text;
                    else throw Bad($"{p}.env.{k}", "expected a value or {from: VAR}");
                }
                else throw Bad($"{p}.env", "expected NAME, NAME: value or NAME: {from: VAR}");
            }
        }

        string? wd = null;
        if (body.Items.GetValueOrDefault("working-directory") is { } wnode)
            CheckTemplate(wd = (wnode as YScalar)?.Text ?? throw Bad($"{p}.working-directory", "expected text"), inputs, $"{p}.working-directory");
        UnlessProbe? unless = null;
        if (body.Items.GetValueOrDefault("unless") is { } unode)
        {
            if (unode is not YMap { Items.Count: 1 } um) throw Bad($"{p}.unless", "expected exactly one of {exists: <path>} or {succeeds: <command>}");
            if (um.Items.GetValueOrDefault("exists") is YScalar ex)
            {
                CheckTemplate(ex.Text, inputs, $"{p}.unless.exists");
                unless = new UnlessProbe(ex.Text, null);
            }
            else if (um.Items.GetValueOrDefault("succeeds") is YScalar { Text.Length: > 0 } sc) unless = new UnlessProbe(null, sc.Text);
            else throw Bad($"{p}.unless", "expected exactly one of {exists: <path>} or {succeeds: <command>}");
        }
        var timeout = TimeSpan.FromMinutes(2);
        if (body.Items.GetValueOrDefault("timeout") is { } tnode)
        {
            var m = Duration.Match((tnode as YScalar)?.Text ?? "");
            if (!m.Success) throw Bad($"{p}.timeout", "expected a time like 30s, 2m or 1h");
            var n = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            timeout = m.Groups[2].Value switch { "s" => TimeSpan.FromSeconds(n), "m" => TimeSpan.FromMinutes(n), _ => TimeSpan.FromHours(n) };
            if (n == 0) throw Bad($"{p}.timeout", "must be positive");
        }
        var max = 65536;
        if (body.Items.GetValueOrDefault("max-output") is { } mnode && (!int.TryParse((mnode as YScalar)?.Text, CultureInfo.InvariantCulture, out max) || max <= 0))
            throw Bad($"{p}.max-output", "expected a positive number of bytes");
        var readOnly = false;
        if (body.Items.GetValueOrDefault("read-only") is { } rnode
            && !bool.TryParse((rnode as YScalar)?.Text, out readOnly)) throw Bad($"{p}.read-only", "expected true or false");
        string? refusalCode = null;
        if (body.Items.GetValueOrDefault("refusal-code") is { } cnode
            && !Regex.IsMatch(refusalCode = (cnode as YScalar)?.Text ?? "", "^[a-z]+(-[a-z]+)+$", RegexOptions.CultureInvariant, RegexTimeout)) throw Bad($"{p}.refusal-code", "expected a kebab-case code such as lint-failed");
        var hint = ParseText(body, $"{p}.hint", "hint");
        var description = ParseText(body, $"{p}.description", "description");
        var expectOutput = ParseExpectOutput(body, $"{p}.expect-output", "expect-output");
        var rejectOutput = ParseRejectOutput(body, $"{p}.reject-output");
        var reportLines = ParseExpectOutput(body, $"{p}.report-lines", "report-lines");
        return new Entry(executable, args, inputs, pass, fixedEnv, from, wd, timeout, max, unless, readOnly, refusalCode, hint, expectOutput, rejectOutput, reportLines, description);
    }

    private static string? ParseText(YMap body, string path, string key)
    {
        if (body.Items.GetValueOrDefault(key) is not { } node) return null;
        return node is YScalar { Text: var text } && !string.IsNullOrWhiteSpace(text) ? text : throw Bad(path, "expected text");
    }

    private static string? ParseExpectOutput(YMap body, string path, string key)
    {
        if (body.Items.GetValueOrDefault(key) is not { } node) return null;
        var pattern = node is YScalar { Text: var text } && !string.IsNullOrWhiteSpace(text) ? text : throw Bad(path, "expected a regular expression");
        try { _ = ProcessCommandSource.Expectation(pattern); }
        catch (ArgumentException e) { throw Bad(path, $"pattern is not a valid regular expression: {e.Message}"); }
        return pattern;
    }

    private static OutputRejection? ParseRejectOutput(YMap body, string path)
    {
        if (body.Items.GetValueOrDefault("reject-output") is not { } node) return null;
        if (node is not YMap map) throw Bad(path, "expected {pattern, message}");
        foreach (var key in map.Items.Keys.Where(k => k is not ("pattern" or "message"))) throw Bad($"{path}.{key}", "unknown key");
        var pattern = TextOf(map, "pattern", path, "expected a regular expression");
        var message = TextOf(map, "message", path, "expected text");
        try { _ = ProcessCommandSource.Expectation(pattern); }
        catch (ArgumentException e) { throw Bad($"{path}.pattern", $"pattern is not a valid regular expression: {e.Message}"); }
        return new OutputRejection(pattern, message);
    }

    private static string TextOf(YMap map, string key, string path, string expected) =>
        map.Items.GetValueOrDefault(key) is YScalar { Text: var text } && !string.IsNullOrWhiteSpace(text) ? text : throw Bad($"{path}.{key}", expected);

    private static ArgGroup ParseArg(YNode node, string path)
    {
        if (node is YScalar s) return new ArgGroup(s.Text, null, null, null, null);
        if (node is not YMap m) throw Bad(path, "expected a string or a conditional group");
        foreach (var key in m.Items.Keys.Where(k => k is not ("if" or "unless" or "args"))) throw Bad($"{path}.{key}", "unknown key");
        if (m.Items.GetValueOrDefault("args") is not YSeq list || list.Items.Any(i => i is not YScalar)) throw Bad($"{path}.args", "expected a list of strings");
        var args = list.Items.Cast<YScalar>().Select(i => i.Text).ToList();
        var hasIf = m.Items.TryGetValue("if", out var cond);
        var hasUnless = m.Items.TryGetValue("unless", out var neg);
        if (hasIf == hasUnless) throw Bad(path, "a group has exactly one of if or unless");
        if (hasUnless) return new ArgGroup(null, null, (neg as YScalar)?.Text ?? throw Bad($"{path}.unless", "expected an input name"), null, args);
        if (cond is YScalar cs) return new ArgGroup(null, cs.Text, null, null, args);
        if (cond is YMap cm && cm.Items.Keys.All(k => k is "input" or "equals") && cm.Items.GetValueOrDefault("input") is YScalar ci && cm.Items.GetValueOrDefault("equals") is YScalar ce)
            return new ArgGroup(null, ci.Text, null, ce.Text, args);
        throw Bad($"{path}.if", "expected an input name or {input, equals}");
    }

    private static Input ParseInput(YNode node, string path)
    {
        string pattern;
        var required = true;
        string? def = null;
        if (node is YScalar s) pattern = s.Text;
        else if (node is YMap m)
        {
            foreach (var key in m.Items.Keys.Where(k => k is not ("pattern" or "required" or "default"))) throw Bad($"{path}.{key}", "unknown key");
            pattern = (m.Items.GetValueOrDefault("pattern") as YScalar)?.Text ?? throw Bad($"{path}.pattern", "needs a pattern");
            if (m.Items.GetValueOrDefault("required") is YScalar r) required = !r.Text.Equals("false", StringComparison.OrdinalIgnoreCase);
            def = (m.Items.GetValueOrDefault("default") as YScalar)?.Text;
        }
        else throw Bad(path, "expected a pattern or {pattern, required, default}");
        Regex regex;
        try { regex = new Regex($@"\A(?:{pattern})\z", RegexOptions.CultureInvariant, RegexTimeout); }
        catch (ArgumentException e) { throw Bad(path, $"pattern is not a valid regular expression: {e.Message}"); }
        var input = new Input(regex, required && def is null, def);
        if (def is not null && !Accepts(input, def)) throw Bad($"{path}.default", "the default does not match the pattern");
        return input;
    }

    private static bool Accepts(Input input, string value)
    {
        if (value.StartsWith('-')) return false;
        try { return input.Pattern.IsMatch(value); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static void CheckTemplate(string text, Dictionary<string, Input> inputs, string path)
    {
        foreach (Match m in Placeholder.Matches(text))
        {
            var name = m.Groups[1].Value;
            if (!Standard.Contains(name) && !inputs.ContainsKey(name) && !IsDynamic(name)) throw Bad(path, $"unknown placeholder '{{{name}}}'");
        }
    }

    // ---- Run ----

    // A failure leads with the command's `hint` when it has one that expands from the standard variables alone.
    private async Task<Outcome<CommandResult>> Run(string name, Entry e, CommandContext c, CancellationToken ct)
    {
        var result = await RunCore(name, e, c, ct);
        if (result.IsOk || e.Hint is null || ExpandHint(e.Hint, c) is not { } hint) return result;
        var v = result.Violation!;
        return Outcome<CommandResult>.Fail(new Violation(v.Code, $"{hint} {v.Message}", v.Target));
    }

    // Item, repo, branch and worktree variables only: never an input, an output or an item field. A name with no value here voids the hint.
    private string? ExpandHint(string hint, CommandContext c)
    {
        var vars = Variables(c);
        var outside = false;
        var text = Placeholder.Replace(hint, m =>
        {
            var name = m.Groups[1].Value;
            if (Standard.Contains(name)) return vars.Get(name) ?? m.Value;
            outside = true;
            return m.Value;
        });
        return outside || vars.Missing.Count > 0 ? null : text;
    }

    private async Task<Outcome<CommandResult>> RunCore(string name, Entry e, CommandContext c, CancellationToken ct)
    {
        var vars = Variables(c);
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var key in c.Inputs.Keys.Where(k => k != "output" && !e.Inputs.ContainsKey(k)))
            return Fail($"'{name}' takes no input '{key}'.");
        foreach (var (iname, input) in e.Inputs)
        {
            string? text = null;
            if (c.Inputs.TryGetValue(iname, out var raw) && raw is not null) text = Expand(Convert.ToString(raw, CultureInfo.InvariantCulture) ?? "", vars, null);
            else if (input.Default is not null) text = input.Default;
            else if (input.Required) return Fail($"Missing input '{iname}' for '{name}'.");
            if (text is null) continue;
            if (text is null || !Accepts(input, text)) return Fail($"Input '{iname}' does not match its pattern.");
            values[iname] = text;
        }

        var args = new List<string>();
        foreach (var group in e.Args)
        {
            if (group.Literal is not null) { args.Add(Expand(group.Literal, vars, values)); continue; }
            var include = group.If is { } cond
                ? values.TryGetValue(cond, out var v) && (group.EqualsValue is null || v == group.EqualsValue)
                : !values.ContainsKey(group.Unless!);
            if (include) args.AddRange(group.Args!.Select(a => Expand(a, vars, values)));
        }
        if (vars.Missing.Count > 0) return Fail($"'{name}' needs {string.Join(", ", vars.Missing.Distinct().Select(m => "{" + m + "}"))}, which has no value here.");

        if (e.Unless?.Exists is { } probe)
        {
            var path = Expand(probe, vars, values);
            if (File.Exists(path) || Directory.Exists(path)) return new Outcome<CommandResult>.Ok(new CommandResult("skipped"));
        }
        else if (e.Unless?.Succeeds is { } probeName)
        {
            var probeContext = c with { Inputs = new Dictionary<string, object?>() };
            var probeEntry = _commands[probeName];
            using var probeTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            probeTimeout.CancelAfter(probeEntry.Timeout);
            Outcome<CommandResult> probed;
            try { probed = await RunCore(probeName, probeEntry, probeContext, probeTimeout.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return Outcome<CommandResult>.Fail("command-timeout", $"Command '{probeName}' timed out after {probeEntry.Timeout}.");
            }
            if (probed.IsOk) return new Outcome<CommandResult>.Ok(new CommandResult("skipped"));
            if (probed.Violation!.Code != "command-failed") return probed;
        }
        var env = new Dictionary<string, string>(e.EnvSet, StringComparer.Ordinal);
        foreach (var (target, source) in e.EnvFrom)
            if (Environment.GetEnvironmentVariable(source) is { } sv) env[target] = sv;
        var def = new ProcessCommandDefinition(name, Effect.Reads, e.Executable, [], new Dictionary<string, string>(), [0], false, e.Timeout, e.EnvPass, e.MaxOutput,
            e.WorkingDirectory is null ? null : Expand(e.WorkingDirectory, vars, values), env, e.ExpectOutput, e.RejectOutput, e.ReportLines);
        if (vars.Missing.Count > 0) return Fail($"'{name}' needs {string.Join(", ", vars.Missing.Distinct().Select(m => "{" + m + "}"))}, which has no value here.");
        return await ProcessCommandSource.RunResolved(def, args, ct);
    }

    private static Outcome<CommandResult> Fail(string message) => Outcome<CommandResult>.Fail("invalid-input", message);

    private sealed class Vars(Dictionary<string, string> known, Func<string, string?> lazy)
    {
        public List<string> Missing { get; } = [];

        public string? Get(string name)
        {
            if (known.TryGetValue(name, out var v)) return v;
            if (lazy(name) is { } resolved) return resolved;
            Missing.Add(name);
            return null;
        }
    }

    private Vars Variables(CommandContext c)
    {
        var known = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["item.id"] = c.Item.Id,
            ["item.state"] = c.Item.State,
            ["actor"] = c.Actor,
        };
        foreach (var (key, field) in new[] { ("item.type", HierarchyFields.Type), ("item.parent", HierarchyFields.Parent) })
            if (c.Item.Fields.GetValueOrDefault(field) is { } fv) known[key] = Convert.ToString(fv, CultureInfo.InvariantCulture) ?? "";
        if (_host.Configured)
        {
            known["repo"] = _host.RepoRoot;
            known["branch"] = _host.Branch(c.Item.Id);
            known["worktree"] = _host.Worktree(c.Item.Id);
            if (known.TryGetValue("item.parent", out var parent))
            {
                known["item.parent.branch"] = _host.Branch(parent);
                known["item.parent.worktree"] = _host.Worktree(parent);
            }
        }
        foreach (var (k, v) in c.Item.Fields)
            if (v is not null && !OutputValues.IsMap(v) && !OutputValues.IsList(v)) known["field." + k] = Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
        if (c.Inputs.GetValueOrDefault("output") is { } output && OutputValues.IsMap(output))
            foreach (var (k, v) in OutputValues.Map(output)!)
                if (v is not null && !OutputValues.IsMap(v) && !OutputValues.IsList(v)) known["output." + k] = Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
        return new Vars(known, name => LinkBranches(c.Item, name));
    }

    // `links.<kind>.branch` for any kind: the branches of the item's relation targets, comma-joined; "" when there are none. Null (no value) without a configured repo or on a malformed link field.
    private string? LinkBranches(ItemSnapshot item, string name)
    {
        var match = LinksBranch.Match(name);
        if (!match.Success || !_host.Configured) return null;
        var relations = Relations.Decode(item.Fields.GetValueOrDefault(Relations.Key));
        if (!relations.IsOk) return null;
        var result = string.Join(",", relations.Value!.Targets(match.Groups[1].Value).Select(_host.Branch));
        return result;
    }

    // One pass: a substituted value is never scanned again. Input names win over nothing: they cannot collide with the dotted standard names.
    private static string Expand(string template, Vars vars, Dictionary<string, string>? inputs) =>
        Placeholder.Replace(template, m =>
        {
            var name = m.Groups[1].Value;
            if (inputs is not null && inputs.TryGetValue(name, out var v)) return v;
            return vars.Get(name) ?? m.Value;
        });
}
