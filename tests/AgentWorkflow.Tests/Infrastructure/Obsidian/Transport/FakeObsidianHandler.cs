using System.Net;
using System.Text;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;

internal sealed record RecordedRequest(HttpMethod Method, Uri Uri, IReadOnlyDictionary<string, string> Headers, string? ContentType, string Body);

internal sealed class FakeObsidianHandler(Func<RecordedRequest, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    private readonly List<RecordedRequest> _requests = [];

    public FakeObsidianHandler(HttpStatusCode status, string body = "", string mediaType = "application/json")
        : this((_, _) => Task.FromResult(Response(status, body, mediaType)))
    {
    }

    public IReadOnlyList<RecordedRequest> Requests => _requests;

    public static HttpResponseMessage Response(HttpStatusCode status, string body = "", string mediaType = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var headers = request.Headers.Concat(request.Content?.Headers ?? Enumerable.Empty<KeyValuePair<string, IEnumerable<string>>>())
            .ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase);
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
        var recorded = new RecordedRequest(request.Method, request.RequestUri!, headers, request.Content?.Headers.ContentType?.MediaType, body);
        _requests.Add(recorded);
        return await respond(recorded, cancellationToken);
    }
}
