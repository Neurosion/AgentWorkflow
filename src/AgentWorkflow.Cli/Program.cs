using System.Diagnostics;
using AgentWorkflow.Application.Security;
using AgentWorkflow.Cli;
using AgentWorkflow.Cli.Hosting;
using AgentWorkflow.Cli.Tool;

if (VersionCommand.Matches(args))
{
    return VersionCommand.Run(Console.Out);
}

if (HookCommand.IsHelp(args))
{
    Console.Out.WriteLine(HookCommand.Usage);
    return 0;
}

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
    if (MintTokenCommand.IsHelp(args))
    {
        Console.Out.WriteLine(MintTokenCommand.Usage);
        return 0;
    }

    return await MintTokenCommand.RunAsync(() => MintTokenHost.CreateBuilder(MintTokenCommand.Options(args)).Build(), Console.Out, Console.Error);
}

if (ImproveCommand.Matches(args))
{
    if (ImproveCommand.IsHelp(args))
    {
        Console.Out.WriteLine(ImproveCommand.Usage);
        return 0;
    }

    // Only improve turns Ctrl-C into a clean exit 130; every other command keeps the default, which ends the process.
    using var interrupt = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        interrupt.Cancel();
    };

    return await ImproveCommand.RunAsync(args, a => ImproveHost.Open(() => ImproveHost.CreateBuilder(a).Build(), Task.Delay), TimeProvider.System, Console.Out, Console.Error, interrupt.Token);
}

if (RunCommand.Matches(args))
{
    if (RunCommand.IsHelp(args))
    {
        Console.Out.WriteLine(RunCommand.Usage);
        return 0;
    }

    return await RunCommand.RunAsync(() => RunHost.CreateBuilder(RunCommand.Options(args), Console.Out).Build(), Console.Out, Console.Error, CancellationToken.None);
}

if (DashboardCommand.Matches(args))
{
    return await DashboardCommand.RunAsync(() => DashboardHost.CreateBuilder(DashboardCommand.Options(args)).Build(), Console.Out, Console.Error, CancellationToken.None);
}

if (SetupCommand.Matches(args))
{
    if (SetupCommand.IsHelp(args))
    {
        Console.Out.WriteLine(SetupCommand.Usage);
        return 0;
    }

    return SetupCommand.Run(SetupCommand.Options(args), new EmbeddedSetupAssets(), ClientProfile.Embedded(), Console.Out, Console.Error, Console.IsInputRedirected ? null : Console.In);
}

if (ValidateWorkflowCommand.Matches(args))
{
    return await ValidateWorkflowCommand.RunAsync(() => ValidateHost.CreateBuilder(ValidateWorkflowCommand.Options(args)).Build(), Console.Out, Console.Error);
}

if (DiagramCommand.Matches(args))
{
    return await DiagramCommand.RunAsync(() => ValidateHost.CreateBuilder(DiagramCommand.Options(args)).Build(), Console.Out, Console.Error);
}

if (ExportWorkflowCommand.Matches(args))
{
    return await ExportWorkflowCommand.RunAsync(() => ValidateHost.CreateBuilder(ExportWorkflowCommand.Options(args)).Build(), Console.Out, Console.Error);
}

if (ViewCommand.Matches(args))
{
    // Ctrl+C ends the view with exit 0.
    using var interrupt = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        interrupt.Cancel();
    };

    return await ViewCommand.RunAsync(ViewCommand.Options(args), a => ValidateHost.CreateBuilder(a).Build(), Console.Out, Console.Error, url => Process.Start(new ProcessStartInfo(url.ToString()) { UseShellExecute = true })?.Dispose(), interrupt.Token);
}

if (ToolCommand.Matches(args))
{
    return await ToolCommand.RunAsync(args, InProcessToolRunner.StartAsync, Environment.GetEnvironmentVariable, MintForCli, Utf8Stdin.Open(Console.OpenStandardInput()), Console.Out, Console.Error, CancellationToken.None);
}

var unknown = !CliReference.IsHelp(args);
(unknown ? Console.Error : Console.Out).Write(CliReference.Help());
return unknown ? ExitCodes.Usage : 0;

static string MintForCli(IReadOnlyList<string> serverArgs, TokenClaims claims)
{
    using var host = MintTokenHost.CreateBuilder([.. serverArgs, "--workflow", claims.WorkflowId]).Build();
    return MintTokenHost.Mint(host, claims.WorkflowId, claims.Role, claims.Actor, claims.Item);
}
