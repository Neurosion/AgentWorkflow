using System.Text;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;

// Nested JSON a note's frontmatter can produce: arrays and objects mixed at random around a wikilink.
internal static class DeepJson
{
    public static string Nested(int depth, int seed = 0, string link = "[[AW-US-1]]")
    {
        var random = new Random(seed);
        var closers = new Stack<char>();
        var json = new StringBuilder();
        for (var i = 0; i < depth; i++)
        {
            var array = random.Next(2) == 0;
            json.Append(array ? "[" : "{\"k\":");
            closers.Push(array ? ']' : '}');
        }

        json.Append(System.Text.Json.JsonSerializer.Serialize(link));
        while (closers.Count > 0)
        {
            json.Append(closers.Pop());
        }

        return json.ToString();
    }
}
