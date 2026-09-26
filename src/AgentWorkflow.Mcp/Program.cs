using AgentWorkflow.Mcp.Cli;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

if (HookCommand.Matches(args))
{
    return await HookCommand.RunAsync(() => HookHost.CreateBuilder(HookCommand.Options(args)).Build(), Console.In, Console.Error, CancellationToken.None);
}

try
{
    await ServerHost.CreateBuilder(args).Build().RunAsync();
    return 0;
}
catch (Exception e) when (e is StartupFailedException or OptionsValidationException)
{
    await Console.Error.WriteLineAsync(e.Message);
    return 1;
}
