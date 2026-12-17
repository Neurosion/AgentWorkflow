namespace AgentWorkflow.Core.Contracts;

// FROZEN CONTRACT. Item creation and structured output.
//
// IItemCreator: no-overwrite create. Existing id -> Violation `item-exists`. New item starts at token of the store's choosing.
// Both InMemoryStateStore and FileStateStore implement it (they already have a Seed; adapt, do not duplicate).
public interface IItemCreator
{
    Task<Outcome<ItemSnapshot>> Create(ItemSnapshot seed, CancellationToken ct = default);
}

// Engine behaviour for CreateItem ops produced in Do (S15):
//  1. Each CreateItem written by the plan path (RollForwardExecutor) gets field `origin-op` = "<planId>:<childId>".
//  2. Created BEFORE the creator's Apply, in op order. An existing id is Violation `item-exists`, nothing applied to the creator.
//  3. Store without IItemCreator -> Violation `store-cannot-create`.
//  4. After the creator's Apply commits, each created item gets an event `created` (data: parent = creator id) enqueued against it,
//     actor "system".
//  5. A crash between creates and the creator's Apply leaves orphan children carrying `origin-op`. A retry cannot reuse them: plan ids
//     are fresh per Fire. The Open plan log is the record: PlanningEngine.Pending lists it, a new event on an item it covers fails
//     `plan-pending`, and Resolve(planId, Adopt|Discard) or Resume clears it.
//
// OutputCommands (Commands/OutputCommands.cs, plain ICommandSource, S16). The submitted output is the dictionary at bag key `output`
// (event data `output`); commands receive it as an explicit input `output: $output`.
//   output-requires(output, keys)             Reads  bool: every key present, non-null, not blank string/empty list; `keys` list or comma string
//   output-valid(output, schema)              Reads  bool: schema subset below; false never throws; Violation `invalid-schema` for a bad schema
//   output-violations(output, schema)         Reads  list of strings (JSON-path + problem); empty list = valid
//   create-children(items, state, parent?)    Writes CreateItem per entry of `items` (list of dicts). Entry `key` required (letters/digits/-),
//                                             id = "<parent>.<key>" (parent defaults to the running item's id), fields = entry minus key
//                                             plus `parent`. Duplicate key -> Violation `duplicate-key`; missing key -> `missing-key`.
//   review-coverage(criteria, met, unmet, reasons)  Reads  bool: every criterion id in exactly one of met/unmet; unknown id, duplicate,
//                                             in both, unmet without a non-blank reason in `reasons` (dict id->text), or a reason for a
//                                             met criterion -> false. `review-problems(...)` same inputs returns the list of problems.
// Schema: JSON Schema draft 2020-12 in dictionary form (as YAML/JSON would give), evaluated by a standard validator (Commands/OutputSchema.cs); no keyword list here.
// Deviations: $ref/$dynamicRef only inside the document (nothing fetched), pattern unanchored per spec (~200 ms limit), format asserted, unknown keywords refused at load.
