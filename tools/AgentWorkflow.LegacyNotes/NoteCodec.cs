using AgentWorkflow.Core.Contracts;
using AgentWorkflow.Stores.Obsidian;

namespace AgentWorkflow.LegacyNotes;

// The real ObsidianStore (so the real codec and part layout) over a transport that holds the one note under test. Read says whether
// the store would decode a note; Render is what the store would write for an item image over that note (its Restore).
public sealed class NoteCodec
{
    private const string Folder = "codec";

    private readonly HeldNote _held = new();
    private readonly ObsidianStore _store;

    public NoteCodec(PartLayout layout)
    {
        _store = new ObsidianStore(_held, new ObsidianStoreOptions(Folder));
        var placed = _store.Place(layout);
        if (!placed.IsOk) throw new ArgumentException(placed.Violation!.Message, nameof(layout));
        var displays = layout.Displays();
        if (!displays.IsOk) throw new ArgumentException(displays.Violation!.Message, nameof(layout));
        ListParts = [.. displays.Value!.Where(d => d.Form == PartForm.List)];
    }

    // The list parts of the layout, whose body sections the migrator may rewrite.
    public IReadOnlyList<PartDisplay> ListParts { get; }

    public Outcome<ItemSnapshot> Read(string id, string text)
    {
        _held.Hold(id, text);
        var result = _store.Read(id, CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    // The note text the store writes when it restores `image` over `text`: fields not in the image are dropped, the body is kept.
    public Outcome<string> Render(string id, string text, ItemSnapshot image)
    {
        _held.Hold(id, text);
        var restored = _store.Restore(image, 0, CancellationToken.None).GetAwaiter().GetResult();
        var result = restored.IsOk && _held.Written is { } written
            ? new Outcome<string>.Ok(written)
            : Outcome<string>.Fail(restored.Violation ?? new Violation("no-write", "The store wrote nothing."));
        return result;
    }

    private sealed class HeldNote : IObsidianTransport
    {
        private string _id = "";
        private string _text = "";

        public string? Written { get; private set; }

        public void Hold(string id, string text)
        {
            _id = id;
            _text = text;
            Written = null;
        }

        public Task<Outcome<ObsidianNote>> Read(string path, string id, CancellationToken ct) =>
            Task.FromResult(id == _id
                ? new Outcome<ObsidianNote>.Ok(new ObsidianNote(_text, 0))
                : Outcome<ObsidianNote>.Fail("unknown-item", $"Item '{id}' does not exist."));

        public Task<Outcome<long>> Write(string path, string id, long expectedToken, string text, CancellationToken ct)
        {
            Written = text;
            return Task.FromResult<Outcome<long>>(new Outcome<long>.Ok(0));
        }

        public Task<Outcome<IReadOnlyDictionary<string, long>>> Tokens(string folder, IReadOnlyList<string> ids, CancellationToken ct) => Refuse<IReadOnlyDictionary<string, long>>();

        public Task<Outcome<IReadOnlyList<ObsidianNoteEntry>>> List(string folder, ObsidianListFilter? filter, CancellationToken ct) => Refuse<IReadOnlyList<ObsidianNoteEntry>>();

        public Task<Outcome<long>> Create(string folder, string path, string id, string text, CancellationToken ct) => Refuse<long>();

        public Task<Outcome<bool>> Delete(string path, string id, long expectedToken, CancellationToken ct) => Refuse<bool>();

        public Task<Outcome<long>> Bump(string path, long floor, CancellationToken ct) => Refuse<long>();

        public Task<Outcome<bool>> Unbump(string path, long number, CancellationToken ct) => Refuse<bool>();

        public Task<Outcome<long>> Acquire(string key, string owner, long nowMs, long ttlMs, CancellationToken ct) => Refuse<long>();

        public Task<Outcome<bool>> Release(string key, string owner, long untilMs, CancellationToken ct) => Refuse<bool>();

        private static Task<Outcome<T>> Refuse<T>() => Task.FromResult(Outcome<T>.Fail("codec-holds-one-note", "The codec transport holds the one note under test."));
    }
}
