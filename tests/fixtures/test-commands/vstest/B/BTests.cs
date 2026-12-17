using System;
using System.IO;
using System.Runtime.CompilerServices;
using Xunit;

namespace Fixture415.B;

public class BTests
{
    private const string Marker = "fail-b.marker";

    [Fact]
    public void Pass()
    {
    }

    // Fails while the marker file sits beside the solution.
    [Fact]
    public void FailOnMarker()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Fixture.slnx")))
        {
            root = root.Parent ?? throw new DirectoryNotFoundException("Fixture.slnx");
        }

        Assert.False(File.Exists(Path.Combine(root.FullName, Marker)), Marker);
    }
}

// While lose-b.marker sits beside the solution, the process xunit's VSTest adapter starts to discover tests dies without output.
internal static class LoseDiscovery
{
    [ModuleInitializer]
    internal static void Run()
    {
        var args = Environment.GetCommandLineArgs();
        var responseFile = Array.IndexOf(args, "@@") + 1;
        if (responseFile == 0 || File.ReadAllText(args[responseFile]).Contains("-assemblyInfo"))
        {
            return;
        }

        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "Fixture.slnx")))
        {
            root = root.Parent ?? throw new DirectoryNotFoundException("Fixture.slnx");
        }

        if (File.Exists(Path.Combine(root.FullName, "lose-b.marker")))
        {
            Environment.Exit(3);
        }
    }
}
