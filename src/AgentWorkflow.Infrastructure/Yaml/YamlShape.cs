using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace AgentWorkflow.Infrastructure.Yaml;

internal sealed record YamlShapeProblem(string Message, Mark Start);

// YamlDotNet's representation model recurses per nesting level (load, hashing of complex keys) and a stack
// overflow can't be caught. The event parser is iterative, so it checks shape before anything recurses.
internal static class YamlShape
{
    public static YamlShapeProblem? Check(string yaml, string subject, int maxLength, int maxDepth)
    {
        if (yaml.Length > maxLength)
        {
            return new($"{subject} is longer than {maxLength} characters.", Mark.Empty);
        }

        var open = new Stack<Container>();
        try
        {
            var parser = new Parser(new StringReader(yaml));
            while (parser.MoveNext())
            {
                var e = parser.Current!;
                if (e is NodeEvent or AnchorAlias && open.TryPeek(out var parent) && parent.NextIsKey() && e is not Scalar)
                {
                    return new($"{subject} has a key that is not plain text.", e.Start);
                }

                switch (e)
                {
                    case MappingStart or SequenceStart when open.Count >= maxDepth:
                        return new($"{subject} is nested deeper than {maxDepth} levels.", e.Start);
                    case MappingStart:
                        open.Push(new Container(true));
                        break;
                    case SequenceStart:
                        open.Push(new Container(false));
                        break;
                    case MappingEnd or SequenceEnd:
                        open.Pop();
                        break;
                }
            }
        }
        // YamlDotNet's scanner throws InvalidOperationException on some malformed input.
        catch (Exception e) when (e is YamlException or InvalidOperationException or ArgumentException)
        {
            return new(Invalid(subject, e), e is YamlException y ? y.Start : Mark.Empty);
        }

        return null;
    }

    public static string Invalid(string subject, Exception e) => $"{subject} is not valid YAML: {e.Message}";

    // Mapping children alternate key, value; counts nodes seen so the next one's role is known.
    private sealed class Container(bool mapping)
    {
        private int _children;

        public bool NextIsKey() => mapping && _children++ % 2 == 0;
    }
}
