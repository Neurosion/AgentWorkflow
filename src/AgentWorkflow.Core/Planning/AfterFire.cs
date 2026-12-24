using System.Globalization;
using System.Text;
using AgentWorkflow.Core.Contracts;

namespace AgentWorkflow.Core.Planning;

// A `fire: <trigger>` after-step turns the command's stdout into a submit on the same item. EffectsExecutor builds the event here
// and PlanningEngine submits it once the move has committed.
internal static class AfterFire
{
    internal const string SubmitEvent = "submit";
    internal const string System = "system";
    internal const string BadOutput = "after-fire-output";

    // Null: the call has no Fire, or the stdout is blank. Fail(after-fire-output): the stdout is not exactly one JSON object.
    // The event runs as role `system`; `causedBy` (the actor whose move ran the step) rides as the history actor name.
    public static Outcome<Event?> Follow(CommandCall call, string itemId, string causedBy, object? commandValue)
    {
        if (call.Fire is not { } trigger) return Ok(null);
        var text = commandValue as string ?? "";
        if (string.IsNullOrWhiteSpace(text)) return Ok(null);

        var parsed = StrictJson.Object(text);
        if (parsed is null)
            return Outcome<Event?>.Fail(BadOutput, $"'{call.Name}' fire '{trigger}': stdout is not one JSON object.");

        var data = new Dictionary<string, object?> { ["trigger"] = trigger, ["output"] = parsed };
        if (causedBy.Length > 0) data[Engine.CausedBy] = causedBy;
        return Ok(new Event(SubmitEvent, itemId, System, data));
    }

    private static Outcome<Event?> Ok(Event? e) => new Outcome<Event?>.Ok(e);

    // One JSON object and nothing else, read without exceptions (the planner never catches). Mapping as in ProcessCommandDefinition.ProducesJson:
    // object -> Dictionary, array -> List, integral number -> long, other number -> double.
    private sealed class StrictJson(string text)
    {
        private const int MaxDepth = 64;
        private int _at;

        public static Dictionary<string, object?>? Object(string text)
        {
            var reader = new StrictJson(text);
            reader.Space();
            if (!reader.TryValue(0, out var value) || value is not Dictionary<string, object?> map) return null;
            reader.Space();
            return reader._at == text.Length ? map : null;
        }

        private void Space()
        {
            while (_at < text.Length && text[_at] is ' ' or '\t' or '\r' or '\n') _at++;
        }

        private bool Take(char c)
        {
            if (_at >= text.Length || text[_at] != c) return false;
            _at++;
            return true;
        }

        private bool TryValue(int depth, out object? value)
        {
            value = null;
            if (_at >= text.Length || depth > MaxDepth) return false;
            switch (text[_at])
            {
                case '{': return TryObject(depth, out value);
                case '[': return TryArray(depth, out value);
                case '"':
                    var parsed = TryString(out var s);
                    value = s;
                    return parsed;
                case 't': return Literal("true", true, out value);
                case 'f': return Literal("false", false, out value);
                case 'n': return Literal("null", null, out value);
                default: return TryNumber(out value);
            }
        }

        private bool Literal(string word, object? result, out object? value)
        {
            value = null;
            if (string.CompareOrdinal(text, _at, word, 0, word.Length) != 0) return false;
            _at += word.Length;
            value = result;
            return true;
        }

        private bool TryObject(int depth, out object? value)
        {
            value = null;
            _at++;
            var map = new Dictionary<string, object?>(StringComparer.Ordinal);
            Space();
            if (Take('}')) { value = map; return true; }
            while (true)
            {
                Space();
                if (!TryString(out var key)) return false;
                Space();
                if (!Take(':')) return false;
                Space();
                if (!TryValue(depth + 1, out var member)) return false;
                map[key!] = member;
                Space();
                if (Take('}')) { value = map; return true; }
                if (!Take(',')) return false;
            }
        }

        private bool TryArray(int depth, out object? value)
        {
            value = null;
            _at++;
            var list = new List<object?>();
            Space();
            if (Take(']')) { value = list; return true; }
            while (true)
            {
                Space();
                if (!TryValue(depth + 1, out var item)) return false;
                list.Add(item);
                Space();
                if (Take(']')) { value = list; return true; }
                if (!Take(',')) return false;
            }
        }

        private bool TryString(out string? value)
        {
            value = null;
            if (!Take('"')) return false;
            var sb = new StringBuilder();
            while (_at < text.Length)
            {
                var c = text[_at++];
                if (c == '"') { value = sb.ToString(); return true; }
                if (c < ' ') return false;
                if (c != '\\') { sb.Append(c); continue; }
                if (_at >= text.Length) return false;
                var escaped = text[_at++];
                switch (escaped)
                {
                    case '"' or '\\' or '/': sb.Append(escaped); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'u':
                        if (_at + 4 > text.Length || !ushort.TryParse(text.AsSpan(_at, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var unit)) return false;
                        sb.Append((char)unit);
                        _at += 4;
                        break;
                    default: return false;
                }
            }
            return false;
        }

        // JSON number grammar: optional minus, a zero or a non-zero digit followed by digits, optional fraction, optional exponent.
        private bool TryNumber(out object? value)
        {
            value = null;
            var start = _at;
            Take('-');
            if (Take('0')) { }
            else if (!Digits(oneToNine: true)) return false;
            var integral = true;
            if (Take('.')) { if (!Digits(oneToNine: false)) return false; integral = false; }
            if (_at < text.Length && text[_at] is 'e' or 'E')
            {
                _at++;
                if (_at < text.Length && text[_at] is '+' or '-') _at++;
                if (!Digits(oneToNine: false)) return false;
                integral = false;
            }
            var token = text.AsSpan(start, _at - start);
            if (integral && long.TryParse(token, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var whole)) { value = whole; return true; }
            if (!double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out var real)) return false;
            value = real;
            return true;
        }

        private bool Digits(bool oneToNine)
        {
            var first = _at;
            if (oneToNine && (_at >= text.Length || text[_at] is < '1' or > '9')) return false;
            while (_at < text.Length && text[_at] is >= '0' and <= '9') _at++;
            return _at > first;
        }
    }
}
