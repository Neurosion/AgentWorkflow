using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

var builder = ServerHost.CreateBuilder(args);
builder.AddAgentWorkflowServer().WithStdioServerTransport();

try
{
    await builder.Build().RunAsync();
    return 0;
}
catch (Exception e) when (e is StartupFailedException or OptionsValidationException)
{
    await Console.Error.WriteLineAsync(e.Message);
    return 1;
}
