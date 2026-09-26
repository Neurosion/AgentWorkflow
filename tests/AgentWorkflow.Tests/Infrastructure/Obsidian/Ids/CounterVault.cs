using System.Net;
using System.Text.Json.Nodes;
using AgentWorkflow.Infrastructure.Obsidian.Ids;
using AgentWorkflow.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Reading;
using AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Ids;

// FakeVault plus the plugin's frontmatter `replace` of `next-child` with ifMatch; one request at a time, like the plugin.
internal sealed class CounterVault : DelegatingHandler
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly List<(HttpMethod Method, Uri Uri)> _requests = [];
    private int _version;

    public CounterVault()
    {
        Vault = new FakeVault();
        InnerHandler = Vault.Handler;
    }

    public FakeVault Vault { get; }

    public List<RecordedPatch> Patches { get; } = [];

    // Everything but reads and read-only search.
    public IEnumerable<(HttpMethod Method, Uri Uri)> Writes =>
        _requests.Where(r => r.Method != HttpMethod.Get && !r.Uri.AbsolutePath.EndsWith("/search/", StringComparison.Ordinal));

    public CounterVault Add(string id, string markdown, string version = "v1")
    {
        Vault.Add(id, markdown, version);
        return this;
    }

    public ObsidianChildIdAllocator Allocator()
    {
        var time = new FakeTimeProvider();
        var client = new ObsidianClient(
            new HttpClient(this, disposeHandler: false), Monitor(Vault.Options), time,
            new TempNoteSweeper(Monitor(Vault.Options), time, NullLogger<TempNoteSweeper>.Instance), NullLogger<ObsidianClient>.Instance);
        return new ObsidianChildIdAllocator(client, Vault.Reader(this), Monitor(Vault.Reading));
    }

    public async Task<string> MarkdownAsync(string id)
    {
        using var client = new HttpClient(this, disposeHandler: false);
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(Vault.Options.BaseAddress, $"vault/{Vault.Path(id)}"));
        request.Headers.Accept.ParseAdd("text/markdown");
        using var response = await client.SendAsync(request);
        return await response.Content.ReadAsStringAsync();
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        await Task.Yield();
        await _gate.WaitAsync(cancellationToken);
        try
        {
            _requests.Add((request.Method, request.RequestUri!));
            return request.Method == HttpMethod.Patch ? await PatchAsync(request, cancellationToken) : await base.SendAsync(request, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<HttpResponseMessage> PatchAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = Uri.UnescapeDataString(request.RequestUri!.AbsolutePath["/vault/".Length..]);
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!.AsObject();
        Patches.Add(new(path, body));
        var version = await GetAsync(path, "application/vnd.olrapi.document-map+json", ct);
        if (version is null)
        {
            return FakeObsidianHandler.Response(HttpStatusCode.NotFound);
        }

        if ((string?)JsonNode.Parse(version)!["version"] != (string?)body["ifMatch"])
        {
            return FakeObsidianHandler.Response(HttpStatusCode.PreconditionFailed);
        }

        var markdown = (await GetAsync(path, "text/markdown", ct))!;
        var updated = ReplaceFrontmatterKey(markdown, (string)body["target"]!, body["value"]!.ToJsonString());
        Vault.AddPath(path, updated, $"p{Interlocked.Increment(ref _version)}");
        return FakeObsidianHandler.Response(HttpStatusCode.OK, updated, "text/markdown");
    }

    private async Task<string?> GetAsync(string path, string accept, CancellationToken ct)
    {
        using var get = new HttpRequestMessage(HttpMethod.Get, new Uri(Vault.Options.BaseAddress, "vault/" + path));
        get.Headers.Accept.ParseAdd(accept);
        using var response = await base.SendAsync(get, ct);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(ct) : null;
    }

    // JSON is YAML flow syntax, so the value is written as-is on one line.
    private static string ReplaceFrontmatterKey(string markdown, string key, string json)
    {
        var lines = markdown.Split('\n').ToList();
        var close = lines.IndexOf("---", 1);
        var start = lines.FindIndex(1, close - 1, l => l.StartsWith(key + ":", StringComparison.Ordinal));
        if (start >= 0)
        {
            var end = start + 1;
            while (end < close && lines[end].StartsWith(' '))
            {
                end++;
            }

            lines.RemoveRange(start, end - start);
            close -= end - start;
        }

        lines.Insert(close, $"{key}: {json}");
        return string.Join('\n', lines);
    }

    private static IOptionsMonitor<T> Monitor<T>(T value)
    {
        var monitor = Substitute.For<IOptionsMonitor<T>>();
        monitor.CurrentValue.Returns(value);
        return monitor;
    }
}

internal sealed record RecordedPatch(string Path, JsonObject Body);
