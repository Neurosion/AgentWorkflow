namespace AgentWorkflow.Application.Telemetry;

// Metadata of one tool call; never arguments, results or tokens. Sizes are UTF-8 bytes on the wire:
// the result carries its payload twice (text block + structured content), so both are kept to expose the duplication.
// ViolationCodes: codes of the violations in a refused call's result; null when the call succeeded or carried none.
// Rules: distinct rule names of those violations, in violation order. Targets: each violation's target in order (an item id, part name or
// JSON path, never a value); null entries kept. Neither holds messages, values or tokens.
// StrayIdentity: an identity (token) argument sent to a connection-identity server, which ignores it; flags an agent still told to pass one.
// ItemType and State: of the item the call named, read only while a telemetry listener is attached (empty otherwise). Host: which
// host took the call. Outcome: null for a tool call (ok or refused, from IsError); an agent launch names its exit.
public sealed record CallRecord(
    DateTimeOffset At,
    string Tool,
    string Workflow,
    string Role,
    string Actor,
    string? Item,
    bool IsError,
    long Millis,
    int RequestBytes,
    int TextBytes,
    int StructuredBytes,
    bool StrayIdentity = false,
    IReadOnlyList<string>? ViolationCodes = null,
    string ItemType = "",
    string State = "",
    string Host = "",
    string? Outcome = null,
    IReadOnlyList<string>? Rules = null,
    IReadOnlyList<string?>? Targets = null)
{
    public int ResponseBytes => TextBytes + StructuredBytes;

    public string OutcomeName => Outcome ?? (IsError ? TelemetryNames.Outcomes.Refused : TelemetryNames.Outcomes.Ok);
}
