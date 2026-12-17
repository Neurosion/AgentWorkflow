using System.Collections;
using System.Globalization;

using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Commands;

// JsonLogic subset: var, if, ==, !=, ===, !==, <, <=, >, >=, and, or. A one-key map whose key is an operator is an expression;
// any other map or list is data (its values are evaluated), a scalar is a literal. Malformed operands => Violation `invalid-expression`.
// Deviations from JsonLogic/JS: `==` is null-strict (null equals only null) and compares numeric text by value, else by text;
// ordering is ordinal when both are strings (so "10" < "9"), numeric when both are numbers, else false; `and`/`or`/`if` short-circuit;
// a missing `var` path is null unless a default is given as `{"var": [path, default]}`.
public static class JsonLogic
{
    private static readonly HashSet<string> Operators = ["var", "if", "==", "!=", "===", "!==", "<", "<=", ">", ">=", "and", "or"];

    public static Outcome<object?> Eval(object? expr, IReadOnlyDictionary<string, object?> data)
    {
        switch (expr)
        {
            case IReadOnlyDictionary<string, object?> { Count: 1 } map when map.Keys.First() is var op && IsOperatorLike(op):
                return Apply(op, map.Values.First(), data);
            case IReadOnlyDictionary<string, object?> plain:
                var obj = new Dictionary<string, object?>();
                foreach (var (k, v) in plain)
                {
                    var r = Eval(v, data);
                    if (!r.IsOk) return r;
                    obj[k] = r.Value;
                }
                return new Outcome<object?>.Ok(obj);
            case string or null:
                return new Outcome<object?>.Ok(expr);
            case IEnumerable list:
                var items = new List<object?>();
                foreach (var v in list)
                {
                    var r = Eval(v, data);
                    if (!r.IsOk) return r;
                    items.Add(r.Value);
                }
                return new Outcome<object?>.Ok(items);
            default:
                return new Outcome<object?>.Ok(expr);
        }
    }

    private static bool IsOperatorLike(string key) => Operators.Contains(key);

    // Load-time check of operand shape; null = fine. Mirrors the runtime `invalid-expression` cases that need no data.
    public static string? Validate(object? expr)
    {
        switch (expr)
        {
            case IReadOnlyDictionary<string, object?> { Count: 1 } map when IsOperatorLike(map.Keys.First()):
                var op = map.Keys.First();
                var raw = map.Values.First();
                var args = raw is IEnumerable e and not string ? e.Cast<object?>().ToList() : [raw];
                if (op == "var" && (args.Count is 0 or > 2)) return "'var' takes a path and an optional default.";
                if (op == "var" && args[0] is not (string or IReadOnlyDictionary<string, object?>)) return "'var' needs a path string.";
                if (op is "==" or "!=" or "===" or "!==" or "<" or "<=" or ">" or ">=" && args.Count != 2) return $"'{op}' takes two operands.";
                if (op is "if" or "and" or "or" && args.Count == 0) return $"'{op}' needs operands.";
                return args.Select(Validate).FirstOrDefault(x => x is not null);
            case IReadOnlyDictionary<string, object?> plain:
                return plain.Values.Select(Validate).FirstOrDefault(x => x is not null);
            case string or null:
                return null;
            case IEnumerable list:
                return list.Cast<object?>().Select(Validate).FirstOrDefault(x => x is not null);
            default:
                return null;
        }
    }

    private static Outcome<object?> Apply(string op, object? raw, IReadOnlyDictionary<string, object?> data)
    {
        if (op == "var") return Var(raw, data);
        var args = raw is IEnumerable e and not string ? e.Cast<object?>().ToList() : [raw];

        if (op == "if") return If(args, data);
        if (op is "and" or "or") return Logic(op == "and", args, data);

        var values = new List<object?>();
        foreach (var a in args)
        {
            var r = Eval(a, data);
            if (!r.IsOk) return r;
            values.Add(r.Value);
        }
        if (values.Count != 2) return Outcome<object?>.Fail("invalid-expression", $"Operator '{op}' takes two operands.");
        return Compare(op, values[0], values[1]);
    }

    private static Outcome<object?> Var(object? raw, IReadOnlyDictionary<string, object?> data)
    {
        var args = raw is IEnumerable and not string ? ((IEnumerable)raw).Cast<object?>().ToList() : [raw];
        var evaluated = Eval(args.FirstOrDefault(), data);
        if (!evaluated.IsOk) return evaluated;
        if (evaluated.Value is not string path) return Outcome<object?>.Fail("invalid-expression", "Operator 'var' needs a path string.");
        var fallback = args.Count > 1 ? Eval(args[1], data) : new Outcome<object?>.Ok(null);
        if (!fallback.IsOk) return fallback;
        object? current = data;
        foreach (var part in path.Split('.'))
        {
            current = current switch
            {
                IReadOnlyDictionary<string, object?> m => m.GetValueOrDefault(part),
                IList l when int.TryParse(part, CultureInfo.InvariantCulture, out var i) && i >= 0 && i < l.Count => l[i],
                _ => null,
            };
            if (current is null) break;
        }
        return new Outcome<object?>.Ok(current ?? fallback.Value);
    }

    private static Outcome<object?> If(List<object?> args, IReadOnlyDictionary<string, object?> data)
    {
        for (var i = 0; i < args.Count; i += 2)
        {
            if (i == args.Count - 1) return Eval(args[i], data); // trailing else
            var cond = Eval(args[i], data);
            if (!cond.IsOk) return cond;
            if (Truthy(cond.Value)) return Eval(args[i + 1], data);
        }
        return new Outcome<object?>.Ok(null);
    }

    // Short-circuits; returns the deciding operand like JsonLogic.
    private static Outcome<object?> Logic(bool and, List<object?> args, IReadOnlyDictionary<string, object?> data)
    {
        object? last = null;
        foreach (var a in args)
        {
            var r = Eval(a, data);
            if (!r.IsOk) return r;
            last = r.Value;
            if (Truthy(last) != and) return r;
        }
        return new Outcome<object?>.Ok(last);
    }

    private static Outcome<object?> Compare(string op, object? a, object? b)
    {
        switch (op)
        {
            case "===": return Bool(Strict(a, b));
            case "!==": return Bool(!Strict(a, b));
            case "==": return Bool(Loose(a, b));
            case "!=": return Bool(!Loose(a, b));
        }
        if (a is null || b is null) return Bool(false);
        var order = a is string sa && b is string sb ? string.CompareOrdinal(sa, sb)
            : Number(a) is { } x && Number(b) is { } y ? x.CompareTo(y)
            : (int?)null;
        if (order is null) return Bool(false);
        return Bool(op switch { "<" => order < 0, "<=" => order <= 0, ">" => order > 0, _ => order >= 0 });
    }

    private static bool Strict(object? a, object? b) =>
        a is null || b is null ? a is null && b is null
        : IsNumber(a) && IsNumber(b) ? Number(a) == Number(b)
        : a.GetType() == b.GetType() && a.Equals(b);

    // null only equals null; numbers and numeric text compare by value; everything else by text.
    private static bool Loose(object? a, object? b)
    {
        if (a is null || b is null) return a is null && b is null;
        if (Number(a) is { } x && Number(b) is { } y) return x == y;
        return Text(a) == Text(b);
    }

    private static bool IsNumber(object v) => v is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private static double? Number(object v) => v switch
    {
        _ when IsNumber(v) => Convert.ToDouble(v, CultureInfo.InvariantCulture),
        bool => null,
        string s when double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) => d,
        _ => null,
    };

    private static string Text(object v) => v is bool b ? (b ? "true" : "false") : Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";

    public static bool Truthy(object? v) => v switch
    {
        null => false,
        bool b => b,
        string s => s.Length > 0,
        IList l => l.Count > 0,
        _ when IsNumber(v) => Convert.ToDouble(v, CultureInfo.InvariantCulture) != 0,
        _ => true,
    };

    private static Outcome<object?> Bool(bool b) => new Outcome<object?>.Ok(b);
}
