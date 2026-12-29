using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Dashboard;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli.Serving;
using AgentWorkflow.Tests.Architecture;
using AgentWorkflow.Tests.Cli.Viewing;
using Shouldly;

namespace AgentWorkflow.Tests.Cli;

// view: loads a definition like validate-workflow and serves the embedded viewer and that one export on loopback.
public sealed class ViewCommandTests : IDisposable
{
    private static readonly CancellationToken Ct = TestContext.Current.CancellationToken;
    private static readonly string Samples = Path.Combine(SourceTree.Root, "samples");
    private static readonly string Kanban = Path.Combine(Samples, "kanban.workflow.yaml");
    private static readonly string Viewer = Path.Combine(SourceTree.Root, "viewer");

    private const string Minimal = """
        roles: [dev]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  go: {roles: dev, to: done}
              done: {}
        """;

    private const string Commanded = """
        roles: [dev]
        types:
          story:
            initial: open
            states:
              open:
                actions:
                  go: {roles: dev, to: done, before: [look]}
              done: {}
        """;

    private const string Catalog = """
        commands:
          look:
            read-only: true
            executable: {name: git, args: [-C, "{repo}", status]}
            timeout: 1m
        """;

    private readonly string _dir = Directory.CreateTempSubdirectory("agentworkflow-view-").FullName;
    private readonly HttpClient _http = new();

    public void Dispose()
    {
        _http.Dispose();
        ViewHarness.DeleteDirectory(_dir);
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Export(string file, params string[] options)
    {
        using var host = ViewHarness.Build(["--file", file, .. options]);
        return ValidateHost.Export(host, file).Json!;
    }

    private static async Task<(int Exit, string[] Out, string[] Err)> ValidateAsync(params string[] args)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var exit = await ValidateWorkflowCommand.RunAsync(() => ViewHarness.Build(args), stdout, stderr);
        return (exit, Lines(stdout), Lines(stderr));
    }

    private static string[] Lines(StringWriter writer) => writer.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);

    // Stderr without the definition's own lint warnings.
    private static string[] Failures(ViewHarness.Running running) => [.. running.Err.Lines().Where(l => !l.StartsWith("warning ", StringComparison.Ordinal))];

    // A command that must end by itself: no token is cancelled, nothing opens and no address is printed.
    private static async Task<string[]> FailsAsync(string[] options, int? port = null, Func<string[], Microsoft.Extensions.Hosting.IHost>? build = null)
    {
        var running = ViewHarness.Start(options, port, build: build);

        var exit = await running.Exit.WaitAsync(TimeSpan.FromSeconds(30), Ct);

        exit.ShouldBe(1);
        running.Opened.ShouldBeEmpty();
        running.Out.ToString().ShouldBeEmpty();
        return running.Err.Lines();
    }

    private async Task<string> GetAsync(ViewHarness.Running view, string path) => await _http.GetStringAsync(view.At(path), Ct);

    // V1, V4
    [Fact]
    public async Task A_valid_file_opens_the_viewer_on_its_workflow()
    {
        var running = await ViewHarness.ServeAsync(["--file", Kanban]);
        var address = new Uri(running.Root, "?url=workflow.json");

        (await running.OpenedAsync()).ShouldBe([address]);
        address.AbsolutePath.ShouldBe("/");
        address.Query.ShouldBe("?url=workflow.json");
        running.Out.Lines().ShouldBe([$"Viewing {Kanban} on {address} (Ctrl+C to stop)"]);
        (await _http.GetByteArrayAsync(running.At("workflow.json"), Ct)).ShouldBe(Encoding.UTF8.GetBytes(Export(Kanban)));
        foreach (var page in (string[])["", "index.html"])
        {
            using var response = await _http.GetAsync(running.At(page), Ct);
            response.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
            (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(File.ReadAllBytes(Path.Combine(Viewer, "index.html")));
        }

        (await running.StopAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task The_opened_viewer_is_waited_for_after_the_address_is_printed()
    {
        using var opening = new ManualResetEventSlim();
        var running = await ViewHarness.ServeAsync(["--file", Kanban], open: _ => opening.Wait(Ct));

        var opened = running.OpenedAsync();
        var early = opened.IsCompleted;
        opening.Set();

        early.ShouldBeFalse();
        (await opened).ShouldBe([new Uri(running.Root, "?url=workflow.json")]);
        (await running.StopAsync()).ShouldBe(0);
    }

    [Fact]
    public void Cleanup_waits_for_a_directory_that_is_in_use_for_a_short_time()
    {
        var held = Directory.CreateDirectory(Path.Combine(_dir, "held")).FullName;
        Write("held/file.txt", "x");
        var refusals = new Queue<Exception>([new IOException("in use"), new UnauthorizedAccessException("denied")]);

        ViewHarness.DeleteDirectory(held, delete: path =>
        {
            if (refusals.TryDequeue(out var refusal))
            {
                throw refusal;
            }

            Directory.Delete(path, recursive: true);
        });

        refusals.ShouldBeEmpty();
        Directory.Exists(held).ShouldBeFalse();
    }

    // The refusal is injected: an open handle stops a directory delete on Windows only.
    [Fact]
    public void Cleanup_names_the_directory_that_stays_in_use()
    {
        var error = Should.Throw<IOException>(() => ViewHarness.DeleteDirectory(_dir, TimeSpan.FromMilliseconds(250), _ => throw new IOException("in use")));

        error.Message.ShouldBe($"The test directory '{_dir}' was still in use after 0.25 s: in use");
    }

    // V2
    [Theory]
    [InlineData("id: x\nroles: [dev\n")]
    [InlineData("roles: [dev]\ntypes:\n  story:\n    initial: open\n    states:\n      open:\n        actions:\n          go: {roles: dev, to: nowhere}\n      done: {}\n")]
    [InlineData("roles: [dev]\n")]
    [InlineData(Commanded)]
    public async Task An_invalid_file_prints_what_validate_workflow_prints(string definition)
    {
        var file = Write("bad.workflow.yaml", definition);
        var expected = await ValidateAsync("--file", file);
        expected.Exit.ShouldBe(1);

        var errors = await FailsAsync(["--file", file]);

        errors.ShouldBe(expected.Err);
    }

    // V3
    public static TheoryData<string> ShippedDefinitions() =>
    [
        .. Directory.EnumerateFiles(Samples, "*.workflow.yaml")
            .Concat(Directory.EnumerateFiles(Path.Combine(Samples, "features"), "*.workflow.yaml"))
            .Select(f => Path.GetRelativePath(Samples, f).Replace('\\', '/')),
    ];

    [Theory]
    [MemberData(nameof(ShippedDefinitions))]
    public async Task A_shipped_definition_opens(string relative)
    {
        var file = Path.Combine(Samples, relative);
        var declared = Regex.Match(File.ReadAllText(file), @"^id:[ \t]*([^\r\n#]+?)[ \t]*\r?$", RegexOptions.Multiline);
        var expectedId = declared.Success ? declared.Groups[1].Value.Trim('"', '\'') : Path.GetFileName(file).Split('.')[0];

        var running = await ViewHarness.ServeAsync(["--no-open", "--file", file, "--commands", Path.Combine(Samples, "commands.yaml"), "--repo-root", SourceTree.Root]);
        using var document = JsonDocument.Parse(await GetAsync(running, "workflow.json"));

        document.RootElement.GetProperty("workflow").GetProperty("id").GetString().ShouldBe(expectedId);
        (await running.StopAsync()).ShouldBe(0);
    }

    // V5
    [Fact]
    public async Task Every_viewer_file_is_served_byte_for_byte_and_nothing_else_is_embedded()
    {
        var files = ViewerFiles();
        var running = await ViewHarness.ServeAsync(["--no-open", "--file", Kanban]);

        foreach (var (relative, type) in files)
        {
            using var response = await _http.GetAsync(running.At(relative), Ct);

            response.StatusCode.ShouldBe(HttpStatusCode.OK, relative);
            (await response.Content.ReadAsByteArrayAsync(Ct)).ShouldBe(File.ReadAllBytes(Path.Combine(Viewer, relative)), relative);
            response.Content.Headers.ContentType!.MediaType.ShouldBe(type, relative);
            response.Headers.CacheControl!.NoStore.ShouldBeTrue(relative);
        }

        EmbeddedViewerNames().ShouldBe(files.Select(f => "assets/viewer/" + f.Relative), ignoreOrder: true);
        await running.StopAsync();
    }

    private static (string Relative, string Type)[] ViewerFiles() =>
    [
        .. new[] { ("*.html", "text/html"), ("*.js", "text/javascript"), ("*.css", "text/css") }
            .SelectMany(kind => Directory.EnumerateFiles(Viewer, kind.Item1).Select(f => (Path.GetFileName(f), kind.Item2))),
        .. Directory.EnumerateFiles(Path.Combine(Viewer, "vendor"), "*.js").Select(f => ("vendor/" + Path.GetFileName(f), "text/javascript")),
    ];

    private static IEnumerable<string> EmbeddedViewerNames() =>
        typeof(ViewCommand).Assembly.GetManifestResourceNames().Where(n => n.StartsWith("assets/viewer/", StringComparison.Ordinal));

    // V6
    [Fact]
    public async Task A_missing_file_is_named_and_nothing_is_served()
    {
        var file = Path.Combine(_dir, "absent.yaml");

        var errors = await FailsAsync(["--file", file]);

        errors.ShouldBe([$"view: '{file}' not found."]);
    }

    // V7
    [Theory]
    [InlineData("")]
    [InlineData("--file")]
    [InlineData("--file|")]
    [InlineData("--file|  ")]
    public async Task No_file_argument_fails_with_usage(string arguments)
    {
        var options = arguments.Length == 0 ? [] : arguments.Split('|');

        var errors = await FailsAsync(options);

        errors.ShouldBe([$"view requires --file <workflow.yaml>. Usage: {ViewCommand.Usage}"]);
    }

    // V8
    [Fact]
    public async Task A_syntax_error_carries_its_line_as_validate_workflow_prints_it()
    {
        var file = Write("line.workflow.yaml", "roles: [dev]\ntypes: a: b\n");
        var expected = (await ValidateAsync("--file", file)).Err;

        var errors = await FailsAsync(["--file", file]);

        errors.ShouldBe(expected);
        errors[0].ShouldStartWith("yaml-syntax: $: line 2, col 9: ");
        errors[1].ShouldContain(file);
    }

    // V10
    [Fact]
    public async Task Lint_warnings_go_to_stderr_and_the_workflow_is_served()
    {
        Write("out.json", """{"type": "object", "additionalProperties": false, "properties": {"a": {"description": "d", "type": "string", "maxLength": 9}}}""");
        var file = Write("lint.workflow.yaml", """
            roles: [dev, human]
            parts:
              title: {type: string, pattern: "[a-z]"}
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      claim: {roles: dev, lease: PT1H}
                      finish: {roles: dev, to: done, output: {schema: out.json}, if: {lease-claimed-by: true}, do: [lease-release]}
                  done: {}
            """);

        var running = await ViewHarness.ServeAsync(["--no-open", "--file", file]);

        running.Err.Lines().ShouldNotBeEmpty();
        running.Err.Lines().ShouldAllBe(l => l.StartsWith("warning pattern-unanchored: "));
        (await GetAsync(running, "workflow.json")).ShouldBe(Export(file));
        (await running.StopAsync()).ShouldBe(0);
    }

    // V11
    [Theory]
    [InlineData("--no-open --file {0} --commands {1}")]
    [InlineData("--file {0} --no-open --commands {1}")]
    [InlineData("--file {0} --commands {1} --no-open")]
    public async Task No_open_prints_the_address_and_serves_without_a_browser(string shape)
    {
        var file = Write("c.workflow.yaml", Commanded);
        var catalog = Write("commands.yaml", "commands:\n  look:\n    read-only: true\n    executable: {name: git, args: [status]}\n    timeout: 1m\n");
        var options = shape.Split(' ').Select(a => a == "{0}" ? file : a == "{1}" ? catalog : a).ToArray();

        var running = await ViewHarness.ServeAsync(options);

        running.Opened.ShouldBeEmpty();
        running.Out.Lines().ShouldBe([$"Viewing {file} on {running.Root}?url=workflow.json (Ctrl+C to stop)"]);
        (await _http.GetByteArrayAsync(running.At("?url=workflow.json"), Ct)).ShouldBe(File.ReadAllBytes(Path.Combine(Viewer, "index.html")));
        (await GetAsync(running, "workflow.json")).ShouldBe(Export(file, "--commands", catalog));
        (await running.StopAsync()).ShouldBe(0);
    }

    // V12a
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Cancelling_ends_the_command_and_the_address(bool inFlight)
    {
        var running = await ViewHarness.ServeAsync(["--no-open", "--file", Kanban]);
        using var client = new TcpClient();
        if (inFlight)
        {
            client.ReceiveBufferSize = 1024;
            await client.ConnectAsync(IPAddress.Loopback, running.Root.Port, Ct);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET /vendor/elk.bundled.js HTTP/1.1\r\nHost: {running.Root.Authority}\r\n\r\n"), Ct);
            await stream.ReadExactlyAsync(new byte[16], Ct);
        }

        await running.Stop.CancelAsync();

        (await running.Exit.WaitAsync(TimeSpan.FromSeconds(5), Ct)).ShouldBe(0, running.Err.ToString());
        client.Close();
        using var after = new TcpClient();
        await Should.ThrowAsync<SocketException>(async () => await after.ConnectAsync(IPAddress.Loopback, running.Root.Port, Ct));
    }

    // V12b
    [Fact]
    public async Task A_killed_view_leaves_no_files()
    {
        var work = Directory.CreateDirectory(Path.Combine(_dir, "work")).FullName;
        var temp = Directory.CreateDirectory(Path.Combine(_dir, "temp")).FullName;
        var definition = Path.Combine(Directory.CreateDirectory(Path.Combine(_dir, "definition")).FullName, "w.workflow.yaml");
        File.WriteAllText(definition, Minimal);
        var before = Listing(work, temp, Path.GetDirectoryName(definition)!);

        using var child = Child(work, ["view", "--no-open", "--file", definition], new()
        {
            ["TMP"] = temp,
            ["TEMP"] = temp,
            ["TMPDIR"] = temp,
            // The runtime's diagnostics socket and debugger pipes are its own files, left behind by a killed process.
            ["DOTNET_EnableDiagnostics"] = "0",
        });
        var root = await child.AddressAsync();
        foreach (var path in ViewerFiles().Select(f => f.Relative).Prepend("").Append("workflow.json"))
        {
            (await _http.GetByteArrayAsync(new Uri(root, path), Ct)).ShouldNotBeEmpty();
        }

        await child.KillAsync();

        ShouldBeUnchanged(before, work, temp, Path.GetDirectoryName(definition)!);
    }

    [Fact]
    public void A_left_file_is_named()
    {
        var before = Listing(_dir);
        Write("left.tmp", "x");

        var error = Should.Throw<ShouldAssertException>(() => ShouldBeUnchanged(before, _dir));

        error.Message.ShouldContain($"files left or changed: {Listing(_dir).Single()}");
    }

    private static void ShouldBeUnchanged(string[] before, params string[] folders)
    {
        var after = Listing(folders);
        after.ShouldBe(before, $"files left or changed: {string.Join(", ", after.Except(before))}");
    }

    private static string[] Listing(params string[] folders) =>
    [
        .. folders.SelectMany(folder => Directory.EnumerateFileSystemEntries(folder, "*", SearchOption.AllDirectories))
            .Select(path => $"{path} {(File.Exists(path) ? new FileInfo(path).Length : -1)} {File.GetLastWriteTimeUtc(path):O}")
            .Order(StringComparer.Ordinal),
    ];

    // V14
    [Fact]
    public async Task Only_the_viewer_and_the_one_workflow_are_returned()
    {
        var running = await ViewHarness.ServeAsync(["--no-open", "--file", Kanban]);
        var root = running.Root;

        var foreign = await ViewHarness.RawAsync(root, "GET", "/workflow.json", "evil.example");
        // Managed HttpListener on Linux and macOS matches the Host header against the prefix first and answers 404 itself.
        foreign.Status.ShouldBe(OperatingSystem.IsWindows() ? 403 : 404);
        if (OperatingSystem.IsWindows())
        {
            foreign.Body.ShouldBeEmpty();
        }

        foreach (var path in (string[])["/workflow.yaml", "/dashboard.html", "/viewer/index.html", "/../viewer/app.js", "/%2e%2e/viewer/app.js", "/..\\viewer\\viewer.js", "/x/../viewer.js", "/vendor/..%2fviewer.js", "/workflow.json/", "/WORKFLOW.JSON", "/vendor/", "/assets/viewer/index.html", "/api/items"])
        {
            var refused = await ViewHarness.RawAsync(root, "GET", path);

            // Windows HTTP.sys answers a path that climbs above the root itself, with its own error page, before the command sees it.
            if (OperatingSystem.IsWindows() && path is "/../viewer/app.js" or "/%2e%2e/viewer/app.js" or "/..\\viewer\\viewer.js")
            {
                refused.Status.ShouldBe(403, path);
                refused.Body.ShouldContain("The request URL is forbidden.");
                continue;
            }

            refused.ShouldBe((404, ""), path);
        }

        foreach (var method in (string[])["POST", "PUT", "DELETE", "HEAD"])
        {
            (await ViewHarness.RawAsync(root, method, "/workflow.json")).ShouldBe((405, ""), method);
        }

        (await ViewHarness.RawAsync(root, "GET", "/workflow.json?x=1")).ShouldBe((200, Export(Kanban)));
        await running.StopAsync();
    }

    // V15
    [Fact]
    public async Task Another_computer_gets_no_answer()
    {
        var address = NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses)
            .Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        Assert.SkipWhen(address is null, "This host has no non-loopback IPv4 address.");
        var running = await ViewHarness.ServeAsync(["--no-open", "--file", Kanban]);

        HttpStatusCode? status = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            using var response = await _http.GetAsync(new Uri($"http://{address}:{running.Root.Port}/workflow.json"), limit.Token);
            status = response.StatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !Ct.IsCancellationRequested)
        {
            // Refused or unanswered: nothing was returned.
        }

        status.ShouldNotBe(HttpStatusCode.OK);
        await running.StopAsync();
    }

    // V17a
    [Fact]
    public async Task A_client_dropping_mid_response_does_not_end_the_view()
    {
        var running = await ViewHarness.ServeAsync(["--no-open", "--file", Kanban]);

        for (var i = 0; i < 10; i++)
        {
            await ViewHarness.DropMidResponseAsync(running.Root.Port, "/vendor/elk.bundled.js");
        }

        (await GetAsync(running, "workflow.json")).ShouldBe(Export(Kanban));
        running.Exit.IsCompleted.ShouldBeFalse();
        (await running.StopAsync()).ShouldBe(0);
    }

    // V17b
    [Fact]
    public async Task A_client_dropping_mid_response_does_not_end_the_dashboard()
    {
        var page = new string('x', 8 * 1024 * 1024);
        using var server = DashboardServer.Start(ViewHarness.FreePort(), _ => Task.FromResult<IReadOnlyList<ProjectView>>([]), page);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var running = server.RunAsync(stop.Token);

        for (var i = 0; i < 10; i++)
        {
            await ViewHarness.DropMidResponseAsync(server.Port, "/");
        }

        (await _http.GetStringAsync(server.Url, Ct).WaitAsync(TimeSpan.FromSeconds(30), Ct)).ShouldBe(page);
        running.IsCompleted.ShouldBeFalse();
        await stop.CancelAsync();
        await running.WaitAsync(Ct);
    }

    // V18a
    [Fact]
    public async Task No_free_port_is_one_line_and_exit_1()
    {
        var (first, second) = HoldTwoAdjacentPorts();
        using (first)
        using (second)
        {
            var range = $"{first.Port}-{first.Port + 1}";
            Should.Throw<IOException>(() => LoopbackListener.Start(first.Port, 2, (_, _) => Task.FromResult(new LoopbackReply(200, "text/plain", []))))
                .Message.ShouldContain(range);

            var running = ViewHarness.Start(["--file", Kanban], first.Port, attempts: 2);
            var exit = await running.Exit.WaitAsync(TimeSpan.FromSeconds(30), Ct);

            exit.ShouldBe(1);
            running.Opened.ShouldBeEmpty();
            running.Out.ToString().ShouldBeEmpty();
            Failures(running).ShouldBe([$"view failed: No free port in {range}."]);
        }
    }

    [Fact]
    public void The_shipped_port_range_is_5150_plus_nineteen()
    {
        ViewCommand.DefaultPort.ShouldBe(5150);
        ViewCommand.PortAttempts.ShouldBe(20);
    }

    private static (LoopbackListener First, LoopbackListener Second) HoldTwoAdjacentPorts()
    {
        static Task<LoopbackReply> Route(HttpListenerRequest request, CancellationToken ct) => Task.FromResult(new LoopbackReply(200, "text/plain", []));

        while (true)
        {
            var port = ViewHarness.FreePort();
            var first = LoopbackListener.Start(port, 1, Route);
            try
            {
                return (first, LoopbackListener.Start(port + 1, 1, Route));
            }
            catch (IOException)
            {
                first.Dispose();
            }
        }
    }

    // V18b
    [Fact]
    public async Task A_command_list_that_cannot_be_read_fails_as_export_workflow_does()
    {
        var exportErrors = new StringWriter();
        (await ExportWorkflowCommand.RunAsync(() => ViewHarness.Build(["--file", Kanban, "--commands", _dir, "--out", Path.Combine(_dir, "o.json")]), new StringWriter(), exportErrors)).ShouldBe(1);

        var errors = await FailsAsync(["--file", Kanban, "--commands", _dir]);

        errors.Length.ShouldBe(1);
        errors.ShouldBe(Lines(exportErrors).Select(l => l.Replace("export-workflow", "view")));
    }

    [Fact]
    public async Task An_unexpected_exception_is_one_line_and_exit_1()
    {
        var errors = await FailsAsync(["--file", Kanban], build: _ => throw new IOException("disk gone"));

        errors.ShouldBe(["view failed: disk gone"]);
    }

    // V19
    [Fact]
    public async Task A_browser_that_cannot_open_leaves_the_server_running()
    {
        var running = await ViewHarness.ServeAsync(["--file", Kanban], open: _ => throw new InvalidOperationException("no browser"));

        (await GetAsync(running, "workflow.json")).ShouldBe(Export(Kanban));

        running.Out.Lines().ShouldBe([$"Viewing {Kanban} on {running.Root}?url=workflow.json (Ctrl+C to stop)"]);
        (await running.StopAsync()).ShouldBe(0);
        Failures(running).ShouldBe(["view: could not open the browser: no browser"]);
    }

    // V20. Only the command list is needed to load; the repository location is taken the same way and changes nothing until a command runs.
    [Theory]
    [InlineData("--commands", "--repo-root")]
    [InlineData("--Commands:Path", "--Worktree:RepoRoot")]
    public async Task The_settings_validating_needs_open_the_workflow(string commands, string repoRoot)
    {
        var file = Write("c.workflow.yaml", Commanded);
        var catalog = Write("commands.yaml", Catalog);
        var unset = await ValidateAsync("--file", file);
        unset.Exit.ShouldBe(1);
        (await FailsAsync(["--file", file])).ShouldBe(unset.Err);

        string[] options = ["--file", file, commands, catalog, repoRoot, _dir];
        (await ValidateAsync(options)).Exit.ShouldBe(0);
        var running = await ViewHarness.ServeAsync(["--no-open", .. options]);

        (await GetAsync(running, "workflow.json")).ShouldBe(Export(file, commands, catalog, repoRoot, _dir));
        (await running.StopAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task The_settings_can_come_from_the_environment()
    {
        var file = Write("c.workflow.yaml", Commanded);
        var catalog = Write("commands.yaml", Catalog);

        using var child = Child(_dir, ["view", "--no-open", "--file", file], new() { ["Commands__Path"] = catalog, ["Worktree__RepoRoot"] = _dir });
        var root = await child.AddressAsync();

        (await _http.GetStringAsync(new Uri(root, "workflow.json"), Ct)).ShouldBe(Export(file, "--commands", catalog));
        await child.KillAsync();
    }

    // V21. The loader already refuses a layout no store can place, so what a store adds beyond loading is warnings.
    [Fact]
    public async Task Store_layout_warnings_are_not_part_of_the_view()
    {
        Write("out.json", """{"type": "object", "additionalProperties": false, "properties": {"a": {"description": "d", "type": "string", "maxLength": 9}}}""");
        var file = Write("layout.workflow.yaml", """
            roles: [dev, human]
            parts:
              review: {type: object}
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      claim: {roles: dev, lease: PT1H}
                      finish: {roles: dev, to: done, output: {schema: out.json}, if: {lease-claimed-by: true}, do: [lease-release]}
                  done: {}
            """);
        (await ValidateAsync("--file", file, "--Store:Kind", "obsidian")).Out.ShouldContain(l => l.StartsWith("warning part-unhinted", StringComparison.Ordinal));

        var running = await ViewHarness.ServeAsync(["--file", file, "--no-open", "--Store:Kind", "obsidian"]);

        running.Err.ToString().ShouldNotContain("part-unhinted");
        (await GetAsync(running, "workflow.json")).ShouldBe(Export(file));
        File.ReadAllText(Path.Combine(SourceTree.Root, "docs", "cli-reference.md")).ShouldContain("`view` checks that the definition loads, not the store layout");
        (await running.StopAsync()).ShouldBe(0);
    }

    // V22
    [Fact]
    public void The_package_carries_the_viewer_and_the_licence_of_its_vendored_code()
    {
        var folder = SourceTree.ProjectDir("AgentWorkflow.Cli");
        var project = XDocument.Load(Path.Combine(folder, "AgentWorkflow.Cli.csproj"));
        var packed = project.Descendants()
            .Where(e => (string?)e.Attribute("Pack") == "true")
            .Select(e => (Source: Path.GetFullPath(Path.Combine(folder, ((string)e.Attribute("Include")!).Replace('\\', Path.DirectorySeparatorChar))), Target: ((string)e.Attribute("PackagePath")!).Replace('\\', '/')))
            .ToList();
        var notices = Path.Combine(SourceTree.Root, "THIRD-PARTY-NOTICES.md");
        var licence = Path.Combine(Viewer, "vendor", "LICENSE-elkjs");

        project.Descendants().Attributes("Include").ShouldAllBe(a => !a.Value.Contains('{'));
        EmbeddedViewerNames().ShouldBe(ViewerFiles().Select(f => "assets/viewer/" + f.Relative), ignoreOrder: true);
        packed.ShouldBe([(notices, "/"), (licence, "viewer/vendor/")], ignoreOrder: true);
        File.ReadAllText(notices).ShouldContain("`viewer/vendor/LICENSE-elkjs`");
        File.Exists(licence).ShouldBeTrue();
    }

    // V23
    [Fact]
    public void The_verb_is_matched_and_listed()
    {
        ViewCommand.Matches(["view"]).ShouldBeTrue();
        ViewCommand.Matches(["view", "--file", "x"]).ShouldBeTrue();
        ViewCommand.Matches(["viewer"]).ShouldBeFalse();
        ViewCommand.Matches(["views"]).ShouldBeFalse();
        ViewCommand.Matches([]).ShouldBeFalse();
        ViewCommand.Options(["view", "--file", "x"]).ShouldBe(["--file", "x"]);
        CliReference.Commands.Where(c => c.Name == "view").Select(c => c.Usage).ShouldBe(["usage: " + ViewCommand.Usage]);
    }

    [Fact]
    public async Task The_aw_process_dispatches_the_verb()
    {
        using var child = Child(_dir, ["view"], []);

        var (exit, error) = await child.ResultAsync();

        exit.ShouldBe(1);
        error.ShouldContain(ViewCommand.Usage);
    }

    // V24
    [Fact]
    public async Task Two_views_serve_their_own_workflow_side_by_side()
    {
        var other = Write("other.workflow.yaml", Minimal);
        var port = ViewHarness.FreePort();
        var first = await ViewHarness.ServeAsync(["--no-open", "--file", Kanban], port);

        var second = await ViewHarness.ServeAsync(["--no-open", "--file", other], first.Root.Port);

        second.Root.Port.ShouldBeGreaterThan(first.Root.Port);
        foreach (var (view, file) in new[] { (first, Kanban), (second, other) })
        {
            var expected = Export(file);
            var bodies = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => GetAsync(view, "workflow.json")));
            bodies.ShouldAllBe(body => body == expected);
        }

        await first.StopAsync();
        await second.StopAsync();
    }

    // V25
    [Fact]
    public async Task Workflow_text_is_only_ever_json()
    {
        const string hostile = "</script><script>alert(1)</script>";
        var folder = Directory.CreateDirectory(Path.Combine(_dir, "a space é 日")).FullName;
        var file = Path.Combine(folder, "w.workflow.yaml");
        File.WriteAllText(file, $"""
            roles: [dev]
            parts:
              title: {"{"}type: string, title: "{hostile}"{"}"}
            types:
              story:
                initial: open
                states:
                  open:
                    actions:
                      go: {"{"}roles: dev, to: done, description: "{hostile}"{"}"}
                  done: {"{}"}
            """);

        var running = await ViewHarness.ServeAsync(["--no-open", "--file", file]);
        using var response = await _http.GetAsync(running.At("workflow.json"), Ct);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));

        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
        document.RootElement.GetProperty("parts").EnumerateArray().Select(p => p.GetProperty("title").GetString()).ShouldContain(hostile);
        (await _http.GetByteArrayAsync(running.Root, Ct)).ShouldBe(File.ReadAllBytes(Path.Combine(Viewer, "index.html")));
        running.Out.Lines().ShouldBe([$"Viewing {file} on {running.Root}?url=workflow.json (Ctrl+C to stop)"]);
        await running.StopAsync();
    }

    private static AwProcess Child(string directory, string[] args, Dictionary<string, string> environment)
    {
        var info = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = directory };
        foreach (var argument in (string[])[Path.Combine(AppContext.BaseDirectory, "AgentWorkflow.Cli.dll"), .. args])
        {
            info.ArgumentList.Add(argument);
        }

        foreach (var (key, value) in environment)
        {
            info.Environment[key] = value;
        }

        return new AwProcess(Process.Start(info)!);
    }

    private sealed class AwProcess : IDisposable
    {
        private readonly Process _process;
        private readonly CancellationTokenSource _deadline = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        private readonly Task<string> _error;

        public AwProcess(Process process)
        {
            _process = process;
            _deadline.CancelAfter(TimeSpan.FromSeconds(60));
            _error = process.StandardError.ReadToEndAsync(_deadline.Token);
        }

        public async Task<Uri> AddressAsync()
        {
            var line = await _process.StandardOutput.ReadLineAsync(_deadline.Token);
            var match = Regex.Match(line ?? "", @"on (http://127\.0\.0\.1:\d+/)\?url=workflow\.json");
            match.Success.ShouldBeTrue(line ?? await _error);
            return new Uri(match.Groups[1].Value);
        }

        public async Task<(int Exit, string Error)> ResultAsync()
        {
            await _process.WaitForExitAsync(_deadline.Token);
            return (_process.ExitCode, await _error);
        }

        public async Task KillAsync()
        {
            _process.Kill(entireProcessTree: true);
            await _process.WaitForExitAsync(_deadline.Token);
        }

        public void Dispose()
        {
            if (!_process.HasExited)
            {
                _process.Kill(entireProcessTree: true);
            }

            _process.Dispose();
            _deadline.Dispose();
        }
    }
}
