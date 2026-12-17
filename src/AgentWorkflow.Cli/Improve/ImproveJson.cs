using System.Globalization;
using System.Text.Json;

namespace AgentWorkflow.Cli.Improve;

public static class ImproveJson
{
    private static readonly JsonSerializerOptions Compacted = new(JsonSerializerDefaults.Web);

    private static readonly JsonSerializerOptions Indented = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private const string Timestamp = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static string Stamp(DateTimeOffset at) => at.UtcDateTime.ToString(Timestamp, CultureInfo.InvariantCulture);

    public static string Compact<T>(T value) => JsonSerializer.Serialize(value, Compacted);

    public static string Pretty<T>(T value) => JsonSerializer.Serialize(value, Indented);

    public static T? Parse<T>(string text) => JsonSerializer.Deserialize<T>(text, Compacted);
}
