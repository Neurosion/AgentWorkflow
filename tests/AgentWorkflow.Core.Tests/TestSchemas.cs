using System.Text.Json;

namespace AgentWorkflow.Core.Tests;

// Move schemas for inline test workflows. A move schema is a file under the loader's schemaRoot and must set
// additionalProperties: false, so tests write small ones into a temp folder.
internal static class TestSchemas
{
    // A folder holding the given schema files, left in the temp directory like the other test scratch folders.
    public static string Folder(params (string File, string Json)[] files)
    {
        var dir = Directory.CreateTempSubdirectory("aw-test-schemas").FullName;
        foreach (var (file, json) in files) File.WriteAllText(Path.Combine(dir, file), json);
        return dir;
    }

    // {type: object, additionalProperties: false} naming each property with an empty schema; `required` lists the required ones.
    public static string Object(string[] required, params string[] properties) =>
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["type"] = "object",
            ["additionalProperties"] = false,
            ["required"] = required,
            ["properties"] = properties.ToDictionary(p => p, _ => new Dictionary<string, object>()),
        });
}
