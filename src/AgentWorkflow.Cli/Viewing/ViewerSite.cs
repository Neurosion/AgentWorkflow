using System.Reflection;
using System.Text;
using AgentWorkflow.Cli.Serving;

namespace AgentWorkflow.Cli.Viewing;

/// <summary>
/// The embedded viewer and one exported workflow, held in memory and answered by exact path.
/// </summary>
internal sealed class ViewerSite
{
    private const string AssetPrefix = "assets/viewer/";

    private static readonly Dictionary<string, string> ContentTypes = new(StringComparer.Ordinal)
    {
        [".html"] = "text/html; charset=utf-8",
        [".js"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8",
        [".json"] = "application/json",
    };

    private static readonly LoopbackReply NotFound = new(404, "text/plain", []);
    private static readonly LoopbackReply ReadOnly = new(405, "text/plain", []);

    private readonly Dictionary<string, LoopbackReply> _routes;

    private ViewerSite(Dictionary<string, LoopbackReply> routes) => _routes = routes;

    /// <summary>Loads the embedded viewer files beside <paramref name="exportJson"/>.</summary>
    public static ViewerSite Create(string exportJson)
    {
        var assembly = Assembly.GetExecutingAssembly();
        var routes = assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(AssetPrefix, StringComparison.Ordinal))
            .ToDictionary(name => "/" + name[AssetPrefix.Length..], name => Reply(name, Bytes(assembly, name)), StringComparer.Ordinal);
        routes["/"] = routes["/index.html"];
        routes["/workflow.json"] = Reply("workflow.json", Encoding.UTF8.GetBytes(exportJson));
        return new ViewerSite(routes);
    }

    /// <summary>The reply for a request; <paramref name="path"/> is matched as written, without its query.</summary>
    public LoopbackReply Route(string method, string path) =>
        method != "GET" ? ReadOnly : _routes.GetValueOrDefault(path, NotFound);

    private static LoopbackReply Reply(string name, byte[] body) => new(200, ContentTypes[Path.GetExtension(name)], body);

    private static byte[] Bytes(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)!;
        using var bytes = new MemoryStream();
        stream.CopyTo(bytes);
        return bytes.ToArray();
    }
}
