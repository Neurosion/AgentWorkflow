using System.Diagnostics;
using System.Text;
using System.Text.Json;

// Test-support child process. First arg is the mode; see Modes.
var mode = args.Length > 0 ? args[0] : "";
var rest = args.Skip(1).ToArray();
return await Modes.Run(mode, rest);

internal static class Modes
{
    public static async Task<int> Run(string mode, string[] a)
    {
        switch (mode)
        {
            case "echo": Console.Out.Write(JsonSerializer.Serialize(a)); return 0;                    // args as a JSON array
            case "print": Console.Out.Write(a[0]); return 0;                                           // verbatim stdout
            case "exit": return int.Parse(a[0]);
            case "sleep": WritePid(a, 1); await Task.Delay(int.Parse(a[0])); return 0;                  // sleep <ms> [pidfile]
            case "grandchild": return await Grandchild(a);                                              // grandchild <pidfile>
            case "flood": WritePid(a, 0); return Flood();                                               // flood [pidfile]
            case "env": Console.Out.Write(JsonSerializer.Serialize(EnvDump())); return 0;
            case "marker": File.WriteAllText(a[0], "x"); return 0;                                      // marker <path>
            case "stderr": Console.Error.Write(a[0]); Console.Out.Write(a.Length > 1 ? a[1] : "{}"); return a.Length > 2 ? int.Parse(a[2]) : 0; // stderr <text> [stdout] [exit]
            default: Console.Error.Write($"unknown mode '{mode}'"); return 64;
        }
    }

    private static void WritePid(string[] a, int index)
    {
        if (a.Length > index) File.WriteAllText(a[index], Environment.ProcessId.ToString());
    }

    // Starts a long-sleeping child of itself, records both pids as "<self> <child>", then sleeps.
    private static async Task<int> Grandchild(string[] a)
    {
        var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { ArgumentList = { "sleep", "600000" }, UseShellExecute = false })!;
        File.WriteAllText(a[0], $"{Environment.ProcessId} {child.Id}");
        await Task.Delay(600000);
        return 0;
    }

    private static int Flood()
    {
        var chunk = new byte[4096];
        Array.Fill(chunk, (byte)'x');
        using var stdout = Console.OpenStandardOutput();
        try
        {
            while (true) stdout.Write(chunk);
        }
        catch (IOException)
        {
            return 0;
        }
    }

    private static Dictionary<string, string?> EnvDump() =>
        Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(e => (string)e.Key, e => (string?)e.Value, StringComparer.Ordinal);
}
