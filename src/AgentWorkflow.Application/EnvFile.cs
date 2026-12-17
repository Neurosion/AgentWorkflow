namespace AgentWorkflow.Application;

// Dotenv subset: KEY=VALUE per line, '#' comments, optional matching quotes. Keys stay in env-var form (Store__Kind).
public static class EnvFile
{
    public static Dictionary<string, string?> Read(string path)
    {
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"env file not found: {path}", path);
        }

        return Parse(File.ReadAllLines(path));
    }

    public static Dictionary<string, string?> Parse(IEnumerable<string> lines)
    {
        var values = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            var eq = line.IndexOf('=');
            if (line.Length == 0 || line[0] == '#' || eq <= 0)
            {
                continue;
            }

            values[line[..eq].Trim()] = Unquote(line[(eq + 1)..].Trim());
        }

        return values;
    }

    // Env-var form to configuration keys: Store__Kind -> Store:Kind.
    public static Dictionary<string, string?> AsConfiguration(IReadOnlyDictionary<string, string?> values) =>
        values.ToDictionary(p => p.Key.Replace("__", ":", StringComparison.Ordinal), p => p.Value, StringComparer.OrdinalIgnoreCase);

    public static string Format(IEnumerable<KeyValuePair<string, string?>> values, IEnumerable<string> header) =>
        string.Concat(header.Select(l => $"# {l}\n")) + string.Concat(values.Select(p => $"{p.Key}={p.Value}\n"));

    private static string Unquote(string value) =>
        value.Length >= 2 && (value[0] is '"' or '\'') && value[^1] == value[0] ? value[1..^1] : value;
}
