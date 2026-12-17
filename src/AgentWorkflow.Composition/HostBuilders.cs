using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.CommandLine;
using Microsoft.Extensions.Configuration.EnvironmentVariables;
using Microsoft.Extensions.Configuration.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Application;

namespace AgentWorkflow.Composition;

// Shared start for every host. Content root = the binary's folder: clients launch the server in arbitrary (untrusted)
// working directories, and an appsettings.json there could redirect Workflows:*:Path or Obsidian:BaseAddress and leak the API key.
public static class HostBuilders
{
    public const string EnvFileKey = "env-file";

    // contentRoot: tests only, so they can stage a settings file without touching the shared binary folder.
    public static HostApplicationBuilder Create(string[] args, string? contentRoot = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = args, ContentRootPath = contentRoot ?? AppContext.BaseDirectory });
        AddEnvFile(builder.Configuration);
        return builder;
    }

    // --env-file <path>: MCP has no secret mechanism and GUI-launched clients often drop the shell env, so every client
    // can point the server at one gitignored KEY=VALUE file. An explicit file is deliberate, so it sits just above real env vars
    // (a stale user/machine-level var must not shadow it); only the command line still wins. Without it, env vars apply as ever.
    // --env-file may repeat (--env-file:0 a --env-file:1 b, or the bare key first): later files override earlier ones, the layers sit above env vars.
    public static void AddEnvFile(IConfigurationBuilder configuration)
    {
        var sources = configuration.Sources;
        var at = LastIndexOf(sources, s => s is EnvironmentVariablesConfigurationSource { Prefix: null or "" });
        var insert = at < 0 ? sources.Count : at + 1;
        foreach (var path in EnvFilePaths((IConfiguration)configuration))
        {
            var source = new MemoryConfigurationSource { InitialData = EnvFile.AsConfiguration(EnvFile.Read(Path.GetFullPath(path))) };
            sources.Insert(insert++, source);
        }
    }

    // The env files named on the command line, lowest layer first.
    public static IReadOnlyList<string> EnvFilePaths(IConfiguration configuration) =>
    [
        .. new[] { configuration[EnvFileKey] }.Concat(configuration.GetSection(EnvFileKey).GetChildren().OrderBy(c => int.TryParse(c.Key, out var i) ? i : int.MaxValue).Select(c => c.Value))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Select(p => p!),
    ];

    // Where a setting's value comes from, for error messages: names the origin, never the value. Key in env-var form (Session__PublicKeyPath).
    public static string SourceOf(IConfiguration config, string key)
    {
        // Top layer: a command-line value beats the env file and env vars. Not a root (e.g. a section): fall through.
        if (config is IConfigurationRoot root
            && root.Providers.OfType<CommandLineConfigurationProvider>().Any(p => p.TryGet(key.Replace("__", ":"), out _)))
        {
            return "command line";
        }

        foreach (var file in EnvFilePaths(config).Reverse())
        {
            if (EnvFile.Read(Path.GetFullPath(file)).ContainsKey(key))
            {
                return $"env file {Path.GetFullPath(file)}";
            }
        }

        return Environment.GetEnvironmentVariable(key) is not null ? $"env var {key}" : "configuration";
    }

    // Mint and server both call this, so a bad-signature error names the same origin the public key was read from.
    public static void NamePublicKeySource(IServiceCollection services, IConfiguration config) =>
        services.PostConfigure<TokenOptions>(o => o.NameKeySource(SourceOf(config, PublicKeyKey)));

    private const string PublicKeyKey = "Session__PublicKeyPath";

    private static int LastIndexOf(IList<IConfigurationSource> sources, Func<IConfigurationSource, bool> match)
    {
        for (var i = sources.Count - 1; i >= 0; i--)
        {
            if (match(sources[i]))
            {
                return i;
            }
        }

        return -1;
    }
}
