using System.Text;

namespace AgentWorkflow.LegacyNotes;

// A line diff of two texts in unified form (3 lines of context), by longest common subsequence.
public static class UnifiedDiff
{
    private const int Context = 3;

    public static string Of(string before, string after)
    {
        var a = before.Split('\n');
        var b = after.Split('\n');
        var ops = Script(a, b);
        var sb = new StringBuilder();
        var i = 0;
        while (i < ops.Count)
        {
            if (ops[i].Kind == ' ') { i++; continue; }
            var start = Math.Max(0, i - Context);
            var end = i;
            while (end < ops.Count && (ops[end].Kind != ' ' || NextChange(ops, end) - end <= 2 * Context)) end++;
            end = Math.Min(ops.Count, end + Context);
            var from = ops.Take(start).Count(o => o.Kind != '+') + 1;
            var to = ops.Take(start).Count(o => o.Kind != '-') + 1;
            var slice = ops.Skip(start).Take(end - start).ToList();
            sb.Append($"@@ -{from},{slice.Count(o => o.Kind != '+')} +{to},{slice.Count(o => o.Kind != '-')} @@\n");
            foreach (var o in slice) sb.Append(o.Kind).Append(o.Line.TrimEnd('\r')).Append('\n');
            i = end;
        }
        return sb.ToString().TrimEnd('\n');
    }

    private static int NextChange(List<(char Kind, string Line)> ops, int from)
    {
        for (var j = from; j < ops.Count; j++) if (ops[j].Kind != ' ') return j;
        return int.MaxValue;
    }

    private static List<(char Kind, string Line)> Script(string[] a, string[] b)
    {
        var lcs = new int[a.Length + 1, b.Length + 1];
        for (var i = a.Length - 1; i >= 0; i--)
            for (var j = b.Length - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var ops = new List<(char, string)>();
        int x = 0, y = 0;
        while (x < a.Length && y < b.Length)
        {
            if (a[x] == b[y]) { ops.Add((' ', a[x])); x++; y++; }
            else if (lcs[x + 1, y] >= lcs[x, y + 1]) ops.Add(('-', a[x++]));
            else ops.Add(('+', b[y++]));
        }
        while (x < a.Length) ops.Add(('-', a[x++]));
        while (y < b.Length) ops.Add(('+', b[y++]));
        return ops;
    }
}
