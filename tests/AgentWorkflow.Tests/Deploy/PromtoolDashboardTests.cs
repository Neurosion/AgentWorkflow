using System.Text.Json;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Shouldly;

namespace AgentWorkflow.Tests.Deploy;

// Runs the dashboard's real panel expressions through promtool against the fixtures in
// deploy/grafana/tests/dashboard. promtool comes from PATH, else the prom/prometheus image via docker.
public sealed partial class PromtoolDashboardTests : IDisposable
{
    private const string Image = "prom/prometheus:latest";
    private readonly string _work = CreateWorkDir();

    // The container runs promtool as a non-root user; CreateTempSubdirectory is owner-only (0700) on Unix, so that user could not read the mount.
    private static string CreateWorkDir()
    {
        var dir = Directory.CreateTempSubdirectory("aw-promtool-");
        if (!OperatingSystem.IsWindows())
        {
            dir.UnixFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute
                | UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;
        }

        return dir.FullName;
    }

    public void Dispose() => Directory.Delete(_work, recursive: true);

    [Fact]
    public async Task Fixtures_hold_for_delta_form_newest_snapshot_per_item_variables_and_drift()
    {
        using var doc = DashboardFile.Load();
        var source = await File.ReadAllTextAsync(Path.Combine(DashboardFile.FixtureDir, "fixtures.test.yml"), TestContext.Current.CancellationToken);
        var rendered = MarkerPattern().Replace(source, m => Render(doc, m));

        var (code, output) = await RunAsync("fixtures.test.yml", rendered);

        code.ShouldBe(0, output);
    }

    [Fact]
    public async Task Every_panel_expression_is_valid_and_returns_nothing_over_an_empty_store()
    {
        using var doc = DashboardFile.Load();
        var yaml = new StringBuilder("evaluation_interval: 1m\ntests:\n  - interval: 1m\n    promql_expr_test:\n");
        foreach (var panel in DashboardFile.NonRowPanels(doc))
        {
            foreach (var expr in DashboardFile.Exprs(panel))
            {
                var interpolated = DashboardFile.Interpolate(expr, "10m", "5m", new Dictionary<string, string>());
                yaml.Append("      - expr: |\n          ").Append(interpolated).Append("\n        eval_time: 20m\n        exp_samples: []\n");
            }
        }

        var (code, output) = await RunAsync("empty.test.yml", yaml.ToString());

        code.ShouldBe(0, output);
    }

    [Fact]
    public async Task Harness_fails_when_an_expected_value_is_wrong()
    {
        const string yaml = """
            evaluation_interval: 1m
            tests:
              - interval: 1m
                input_series:
                  - series: 'aw_transitions_total{aw_workspace="ws1", service_instance_id="A", workflow="w", role="dev"}'
                    values: '_x15 4x10'
                promql_expr_test:
                  - expr: |
                      @@
                    eval_time: 20m
                    exp_samples:
                      - labels: '{}'
                        value: 5
            """;
        using var doc = DashboardFile.Load();
        var expr = DashboardFile.PanelExpr(doc, "Transitions by target state, selected range", 0, "10m", "5m", new Dictionary<string, string>());

        var (code, _) = await RunAsync("wrong.test.yml", yaml.Replace("@@", expr));

        code.ShouldNotBe(0);
    }

    private static string Render(JsonDocument doc, Match marker)
    {
        var overrides = new Dictionary<string, string>();
        var range = "10m";
        var interval = "5m";
        foreach (var option in marker.Groups[3].Value.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var (key, value) = (option[..option.IndexOf('=')], option[(option.IndexOf('=') + 1)..]);
            switch (key)
            {
                case "range": range = value; break;
                case "interval": interval = value; break;
                default: overrides[key] = value; break;
            }
        }

        var target = marker.Groups[2].Success ? int.Parse(marker.Groups[2].Value) : 0;
        return DashboardFile.PanelExpr(doc, marker.Groups[1].Value, target, range, interval, overrides);
    }

    private async Task<(int Code, string Output)> RunAsync(string name, string yaml)
    {
        var path = Path.Combine(_work, name);
        await File.WriteAllTextAsync(path, yaml, TestContext.Current.CancellationToken);

        var native = await TryAsync("promtool", ["--version"]);
        if (native is not null)
        {
            return await Required("promtool", ["test", "rules", path]);
        }

        var docker = await TryAsync("docker", ["version", "--format", "{{.Server.Version}}"]);
        if (docker is null || docker.Value.Code != 0)
        {
            Assert.Skip("Neither promtool nor a running docker is available; fixtures cannot run here.");
        }

        var daemon = await TryAsync("docker", ["info", "--format", "{{.OSType}}"]);
        if (daemon is null || daemon.Value.Code != 0 || daemon.Value.Output.Split('\n')[0].Trim() != "linux")
        {
            Assert.Skip("The docker daemon cannot run Linux containers (Windows container mode); fixtures cannot run here.");
        }

        return await Required("docker", ["run", "--rm", "--entrypoint", "promtool", "-v", $"{_work}:/t:ro", Image, "test", "rules", $"/t/{name}"]);
    }

    private static async Task<(int Code, string Output)?> TryAsync(string file, string[] args)
    {
        try
        {
            return await Required(file, args);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static async Task<(int Code, string Output)> Required(string file, string[] args)
    {
        var info = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }

        using var process = Process.Start(info)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        var stdout = process.StandardOutput.ReadToEndAsync(cts.Token);
        var stderr = process.StandardError.ReadToEndAsync(cts.Token);
        await process.WaitForExitAsync(cts.Token);
        return (process.ExitCode, await stdout + await stderr);
    }

    [GeneratedRegex(@"@panel:([^#;@]+)(?:#(\d+))?((?:;[A-Za-z_]+=[^;@]*)*)@")]
    private static partial Regex MarkerPattern();
}
