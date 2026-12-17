using AgentWorkflow.Application;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.Hosting;

if (ServerArguments.MisplacedCommand(args) is { } command)
{
    await Console.Error.WriteLineAsync(ServerArguments.Message(command, args));
    return 2;
}

try
{
    await ServerHost.CreateBuilder(args).Build().RunAsync();
    return 0;
}
catch (Exception e) when (StartupFailure.Messages(e) is { Count: > 0 } messages)
{
    foreach (var message in messages)
    {
        await Console.Error.WriteLineAsync(message);
    }

    return 1;
}
