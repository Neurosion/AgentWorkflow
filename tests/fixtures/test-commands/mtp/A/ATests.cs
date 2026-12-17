using System;
using System.IO;
using Xunit;

namespace Fixture415.A;

public class ATests
{
    private const string Marker = "fail-a.marker";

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
