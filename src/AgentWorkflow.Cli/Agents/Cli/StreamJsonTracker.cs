using System.Text.Json;
using AgentWorkflow.Cli.Orchestration.Policy;

namespace AgentWorkflow.Cli.Agents.Cli;

// Folds `claude -p --output-format stream-json` events into usage. Tokens count input, output and cache-creation
// tokens per distinct assistant message id (a message streamed in several events repeats its usage); cache reads
// are left out because they re-count the whole context every turn. Null means no usage event was seen.
// Usage splits the same tokens by kind (plus cache reads): it comes from the source Tokens picks, so input + output +
// cache-creation equals Tokens. StopReason is the result event's own field, verbatim; assistant messages are ignored.
internal sealed class StreamJsonTracker
{
    private readonly Dictionary<string, long> _tokensByMessage = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TokenUsage> _usageByMessage = new(StringComparer.Ordinal);
    private long? _resultTokens;
    private TokenUsage? _resultUsage;
    private int? _resultTurns;

    // The result event's stop-reason key; the real claude name is unconfirmed, so tests key off this constant.
    internal const string StopReasonField = "stop_reason";

    public int Malformed { get; private set; }

    public bool ServerInitialised { get; private set; }

    public bool HitMaxTurns { get; private set; }

    public bool ReportedError { get; private set; }

    public long? Tokens => _resultTokens is { } r ? Math.Max(r, Tracked) : _tokensByMessage.Count > 0 ? Tracked : null;

    public int? Turns => _resultTurns ?? (_tokensByMessage.Count > 0 || _turnsSeen > 0 ? _turnsSeen : null);

    public TokenUsage? Usage
    {
        get
        {
            var tracked = _usageByMessage.Count > 0;
            if (_resultTokens is { } r && (!tracked || r >= Tracked))
            {
                return _resultUsage;
            }

            return tracked ? SumUsage(_usageByMessage.Values) : _resultUsage;
        }
    }

    public string? StopReason { get; private set; }

    private long Tracked => _tokensByMessage.Values.Sum();

    private int _turnsSeen;
    private readonly HashSet<string> _messages = new(StringComparer.Ordinal);

    // Returns true when the line changed usage.
    public bool Feed(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("type", out var typeElement))
            {
                Malformed++;
                return false;
            }

            return typeElement.GetString() switch
            {
                "system" => Init(root),
                "assistant" => Assistant(root),
                "result" => Result(root),
                _ => false,
            };
        }
        catch (JsonException)
        {
            Malformed++;
            return false;
        }
    }

    private bool Init(JsonElement root)
    {
        if (root.TryGetProperty("subtype", out var sub) && sub.GetString() == "init")
        {
            ServerInitialised = true;
        }

        return false;
    }

    private bool Assistant(JsonElement root)
    {
        if (!root.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var id = message.TryGetProperty("id", out var idElement) ? idElement.GetString() : null;
        var changed = false;
        if (id is not null && _messages.Add(id))
        {
            _turnsSeen++;
            changed = true;
        }

        if (id is not null && message.TryGetProperty("usage", out var usage) && Sum(usage) is { } tokens
            && (!_tokensByMessage.TryGetValue(id, out var before) || tokens > before))
        {
            _tokensByMessage[id] = tokens;
            _usageByMessage[id] = Split(usage)!;
            changed = true;
        }

        return changed;
    }

    private bool Result(JsonElement root)
    {
        if (root.TryGetProperty("is_error", out var err) && err.ValueKind == JsonValueKind.True)
        {
            ReportedError = true;
        }

        if (root.TryGetProperty("subtype", out var sub) && sub.GetString() == "error_max_turns")
        {
            HitMaxTurns = true;
        }

        var changed = false;
        if (root.TryGetProperty("usage", out var usage) && Sum(usage) is { } tokens)
        {
            _resultTokens = tokens;
            changed = true;
        }

        if (root.TryGetProperty("usage", out var resultUsage) && Split(resultUsage) is { } split)
        {
            _resultUsage = split;
        }

        StopReason = root.TryGetProperty(StopReasonField, out var stop) && stop.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(stop.GetString()) ? stop.GetString() : StopReason;

        if (root.TryGetProperty("num_turns", out var turns) && turns.ValueKind == JsonValueKind.Number && turns.TryGetInt32(out var n))
        {
            _resultTurns = n;
            changed = true;
        }

        return changed;
    }

    private static TokenUsage? Split(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var split = new TokenUsage(Field(usage, "input_tokens"), Field(usage, "output_tokens"), Field(usage, "cache_creation_input_tokens"), Field(usage, "cache_read_input_tokens", allowNegative: false));
        return split.Input is null && split.Output is null && split.CacheCreation is null && split.CacheRead is null ? null : split;
    }

    // Same acceptance rule as Sum, so the split adds up to Tokens; cache reads never count toward Tokens, so a negative is unreported.
    private static long? Field(JsonElement usage, string name, bool allowNegative = true) =>
        usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && (allowNegative || n >= 0) ? n : null;

    private static TokenUsage SumUsage(IEnumerable<TokenUsage> usages)
    {
        var all = usages.ToList();
        return new TokenUsage(
            SumField(all, u => u.Input), SumField(all, u => u.Output), SumField(all, u => u.CacheCreation), SumField(all, u => u.CacheRead));
    }

    private static long? SumField(List<TokenUsage> usages, Func<TokenUsage, long?> field) =>
        usages.Select(field).Where(v => v is not null).Aggregate((long?)null, (total, v) => (total ?? 0) + v);

    private static long? Sum(JsonElement usage)
    {
        if (usage.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        long? total = null;
        foreach (var name in new[] { "input_tokens", "output_tokens", "cache_creation_input_tokens" })
        {
            if (usage.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n))
            {
                total = (total ?? 0) + n;
            }
        }

        return total;
    }
}
