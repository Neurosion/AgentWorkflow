using AgentWorkflow.Mcp.Cli;
using AgentWorkflow.Mcp.Composition;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

if (PostToolUseCommand.Matches(args))
{
    return await PostToolUseCommand.RunAsync(args, Console.In, Console.Error, CancellationToken.None);
}

if (HookCommand.Matches(args))
{
    return await HookCommand.RunAsync(() => HookHost.CreateBuilder(HookCommand.Options(args)).Build(), Console.In, Console.Error, CancellationToken.None);
}

if (MintTokenCommand.Matches(args))
{
    return await MintTokenCommand.RunAsync(() => MintTokenHost.CreateBuilder(MintTokenCommand.Options(args)).Build(), Console.Out, Console.Error);
}

try
{
    await ServerHost.CreateBuilder(args).Build().RunAsync();
    return 0;
}
catch (OptionsValidationException e)
{
    await Console.Error.WriteLineAsync(e.Message);
    return 1;
}
