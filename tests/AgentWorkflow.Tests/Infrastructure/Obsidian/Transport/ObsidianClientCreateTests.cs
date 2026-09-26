using System.Net;
using System.Text.RegularExpressions;
using AgentWorkflow.Domain.Primitives;
using AgentWorkflow.Infrastructure.Obsidian.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;

namespace AgentWorkflow.Tests.Infrastructure.Obsidian.Transport;

public partial class ObsidianClientCreateTests
{
    private const string Markdown = "---\ntype: task\nstatus: backlog\n---\n# Title\n";
    private const string TempBase = "https://obsidian.test:27124/vault/_agentworkflow/tmp/";
    private static readonly WorkItemId Item = new("AGENTWF-US-001-T1");
    private static readonly HttpMethod Move = new("MOVE");
    private static readonly ViolationCode AlreadyExists = new("already-exists");

    private readonly ObsidianOptions _options = new()
    {
        BaseAddress = new Uri("https://obsidian.test:27124/"),
        ApiKey = "secret",
        NotesFolder = "work items",
    };

    private readonly FakeLogger<ObsidianClient> _clientLog = new();
    private readonly FakeLogger<TempNoteSweeper> _sweepLog = new();
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 9, 26, 12, 0, 0, TimeSpan.Zero));

    private const string NoteUri = "https://obsidian.test:27124/vault/work%20items/AGENTWF-US-001-T1.md";

    [GeneratedRegex(@"^---\naw-create-nonce: ([0-9a-f]{32})\n")]
    private static partial Regex StampedFrontmatter();

    [GeneratedRegex(@"^https://obsidian\.test:27124/vault/_agentworkflow/tmp/(\d+)-[0-9a-f]{32}\.md$")]
    private static partial Regex TempUri();

    private ObsidianClient Client(FakeObsidianHandler handler)
    {
        var monitor = Substitute.For<IOptionsMonitor<ObsidianOptions>>();
        monitor.CurrentValue.Returns(_ => _options);
        return new ObsidianClient(new HttpClient(handler), monitor, _time, new TempNoteSweeper(monitor, _time, _sweepLog), _clientLog);
    }

    // finalNote null: the note GET after MOVE serves the body this create POSTed, i.e. this create won.
    private static FakeObsidianHandler Vault(
        HttpStatusCode post = HttpStatusCode.NoContent,
        HttpStatusCode move = HttpStatusCode.NoContent,
        HttpStatusCode delete = HttpStatusCode.NoContent,
        string listing = "",
        Func<string, HttpResponseMessage>? finalNote = null,
        HttpStatusCode? listingStatus = null)
    {
        var posted = "";
        return new((request, _) =>
        {
            if (request.Method == HttpMethod.Post)
            {
                posted = request.Body;
            }

            return Task.FromResult(request.Method.Method switch
            {
                "GET" when request.Uri.AbsoluteUri == NoteUri =>
                    finalNote?.Invoke(posted) ?? FakeObsidianHandler.Response(HttpStatusCode.OK, posted, "text/markdown"),
                "GET" => FakeObsidianHandler.Response(listingStatus ?? (listing.Length == 0 ? HttpStatusCode.NotFound : HttpStatusCode.OK), listing),
                "POST" => FakeObsidianHandler.Response(post),
                "MOVE" => FakeObsidianHandler.Response(move),
                "DELETE" => FakeObsidianHandler.Response(delete),
                _ => FakeObsidianHandler.Response(HttpStatusCode.MethodNotAllowed),
            });
        });
    }

    private static IReadOnlyList<RecordedRequest> Writes(FakeObsidianHandler handler) =>
        [.. handler.Requests.Where(r => r.Method != HttpMethod.Get)];

    private Task<Outcome<WorkItemId>> Create(FakeObsidianHandler handler, WorkItemId? id = null) =>
        Client(handler).CreateNoteAsync(id ?? Item, Markdown, TestContext.Current.CancellationToken);

    [Fact]
    public async Task Create_posts_a_temp_note_then_moves_it_without_overwrite()
    {
        var handler = Vault();

        var outcome = await Create(handler);

        outcome.ShouldBe(Outcome.Ok(Item));
        var writes = Writes(handler);
        writes.Select(r => r.Method).ShouldBe([HttpMethod.Post, Move]);
        var post = writes[0];
        var match = TempUri().Match(post.Uri.AbsoluteUri);
        match.Success.ShouldBeTrue(post.Uri.AbsoluteUri);
        long.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture).ShouldBe(_time.GetUtcNow().UtcTicks);
        post.ContentType.ShouldBe("text/markdown");
        var nonce = StampedFrontmatter().Match(post.Body).Groups[1].Value;
        post.Body.ShouldBe($"---\naw-create-nonce: {nonce}\n" + Markdown[4..]);
        post.Headers["Authorization"].ShouldBe("Bearer secret");
        var move = writes[1];
        move.Uri.ShouldBe(post.Uri);
        move.Headers["Destination"].ShouldBe("work%20items/AGENTWF-US-001-T1.md");
        move.Headers["Allow-Overwrite"].ShouldBe("false");
        move.Headers["Authorization"].ShouldBe("Bearer secret");
    }

    [Fact]
    public async Task Destination_under_root_notes_folder_is_vault_relative()
    {
        _options.NotesFolder = "";
        var handler = Vault();

        await Create(handler, new WorkItemId("Ünï #1"));

        Writes(handler)[1].Headers["Destination"].ShouldBe("%C3%9Cn%C3%AF%20%231.md");
    }

    [Fact]
    public async Task Existing_note_deletes_the_temp_note_and_is_already_exists()
    {
        var handler = Vault(move: HttpStatusCode.Conflict);

        var outcome = await Create(handler);

        var violation = outcome.ShouldBeOfType<Outcome<WorkItemId>.Failed>().Violations.ShouldHaveSingleItem();
        violation.Code.ShouldBe(AlreadyExists);
        violation.Target.ShouldBe(Item.Value);
        var writes = Writes(handler);
        writes.Select(r => r.Method).ShouldBe([HttpMethod.Post, Move, HttpMethod.Delete]);
        writes[2].Uri.GetLeftPart(UriPartial.Path).ShouldBe(writes[0].Uri.AbsoluteUri);
        handler.Requests.ShouldAllBe(r => !r.Uri.AbsoluteUri.Contains("work%20items", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task Failing_cleanup_does_not_mask_already_exists(HttpStatusCode delete)
    {
        var handler = Vault(move: HttpStatusCode.Conflict, delete: delete);

        var outcome = await Create(handler);

        outcome.ShouldBeOfType<Outcome<WorkItemId>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(AlreadyExists);
    }

    [Fact]
    public async Task Throwing_cleanup_does_not_mask_already_exists()
    {
        var handler = new FakeObsidianHandler((request, _) => request.Method.Method switch
        {
            "DELETE" => throw new HttpRequestException("connection reset"),
            "MOVE" => Task.FromResult(FakeObsidianHandler.Response(HttpStatusCode.Conflict)),
            "GET" => Task.FromResult(FakeObsidianHandler.Response(HttpStatusCode.NotFound)),
            _ => Task.FromResult(FakeObsidianHandler.Response(HttpStatusCode.NoContent)),
        });

        var outcome = await Create(handler);

        outcome.ShouldBeOfType<Outcome<WorkItemId>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(AlreadyExists);
        _clientLog.LatestRecord.Level.ShouldBe(LogLevel.Warning);
        _clientLog.LatestRecord.Exception.ShouldBeOfType<HttpRequestException>();
    }

    [Fact]
    public async Task Temp_note_delete_is_permanent()
    {
        var handler = Vault(move: HttpStatusCode.Conflict);

        await Create(handler);

        var delete = Writes(handler)[2];
        delete.Uri.AbsoluteUri.ShouldBe(Writes(handler)[0].Uri.AbsoluteUri + "?permanent=true");
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public async Task Sweep_failure_does_not_fail_the_create(HttpStatusCode status, string listing)
    {
        var handler = Vault(listing: listing, listingStatus: status);

        var outcome = await Create(handler);

        outcome.ShouldBe(Outcome.Ok(Item));
        _sweepLog.LatestRecord.Level.ShouldBe(LogLevel.Warning);
    }

    [Fact]
    public async Task Other_move_failure_deletes_the_temp_note_then_faults_with_the_move_error()
    {
        var handler = Vault(move: HttpStatusCode.InternalServerError, delete: HttpStatusCode.ServiceUnavailable);

        var thrown = await Should.ThrowAsync<HttpRequestException>(() => Create(handler));

        thrown.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        var writes = Writes(handler);
        writes.Select(r => r.Method).ShouldBe([HttpMethod.Post, Move, HttpMethod.Delete]);
        writes[2].Uri.GetLeftPart(UriPartial.Path).ShouldBe(writes[0].Uri.AbsoluteUri);
    }

    [Fact]
    public async Task Move_timeout_deletes_the_temp_note_then_faults()
    {
        _options.Timeout = TimeSpan.FromSeconds(5);
        var moved = new TaskCompletionSource();
        var handler = new FakeObsidianHandler(async (request, ct) =>
        {
            switch (request.Method.Method)
            {
                case "MOVE":
                    moved.SetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    break;
                case "GET":
                    return FakeObsidianHandler.Response(HttpStatusCode.NotFound);
            }

            return FakeObsidianHandler.Response(HttpStatusCode.NoContent);
        });

        var call = Create(handler);
        await moved.Task;
        _time.Advance(_options.Timeout);

        await Should.ThrowAsync<TimeoutException>(() => call);
        Writes(handler).Select(r => r.Method).ShouldBe([HttpMethod.Post, Move, HttpMethod.Delete]);
    }

    [Fact]
    public async Task Post_failure_faults_without_move()
    {
        var handler = Vault(post: HttpStatusCode.InternalServerError);

        await Should.ThrowAsync<HttpRequestException>(() => Create(handler));

        Writes(handler).Select(r => r.Method).ShouldBe([HttpMethod.Post]);
    }

    [Fact]
    public async Task Creates_in_the_same_tick_use_distinct_temp_names()
    {
        var handler = Vault();
        var client = Client(handler);

        await client.CreateNoteAsync(Item, Markdown, TestContext.Current.CancellationToken);
        await client.CreateNoteAsync(new WorkItemId("AGENTWF-US-001-T2"), Markdown, TestContext.Current.CancellationToken);

        var posts = handler.Requests.Where(r => r.Method == HttpMethod.Post).Select(r => r.Uri).ToList();
        posts.Count.ShouldBe(2);
        posts.Distinct().Count().ShouldBe(2);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("a/b")]
    [InlineData("a\\b")]
    [InlineData("C:x")]
    public async Task Unsafe_id_is_rejected_before_any_request(string id)
    {
        var handler = Vault();

        var outcome = await Create(handler, new WorkItemId(id));

        outcome.ShouldBeOfType<Outcome<WorkItemId>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(ViolationCode.Rejected);
        handler.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task First_create_sweeps_expired_temp_notes_before_posting()
    {
        var expired = TempNoteName.New(_time.GetUtcNow() - _options.TempNoteMaxAge - TimeSpan.FromTicks(1));
        var fresh = TempNoteName.New(_time.GetUtcNow() - _options.TempNoteMaxAge);
        var handler = Vault(delete: HttpStatusCode.NotFound, listing: $$"""{"files":["{{expired.Value}}","{{fresh.Value}}","notes.md","sub/"]}""");

        var outcome = await Create(handler);

        outcome.ShouldBe(Outcome.Ok(Item));
        handler.Requests.Select(r => r.Method).ShouldBe([HttpMethod.Get, HttpMethod.Delete, HttpMethod.Post, Move, HttpMethod.Get]);
        handler.Requests[0].Uri.AbsoluteUri.ShouldBe(TempBase);
        handler.Requests[0].Headers["Accept"].ShouldBe("application/json");
        handler.Requests[1].Uri.AbsoluteUri.ShouldBe(TempBase + expired.Value + "?permanent=true");
    }

    [Fact]
    public async Task Sweep_runs_at_most_once_per_interval()
    {
        var handler = Vault();
        var client = Client(handler);

        await client.CreateNoteAsync(Item, Markdown, TestContext.Current.CancellationToken);
        _time.Advance(_options.TempSweepInterval - TimeSpan.FromTicks(1));
        await client.CreateNoteAsync(Item, Markdown, TestContext.Current.CancellationToken);
        _time.Advance(TimeSpan.FromTicks(1));
        await client.CreateNoteAsync(Item, Markdown, TestContext.Current.CancellationToken);

        handler.Requests.Count(r => r.Method == HttpMethod.Get && r.Uri.AbsoluteUri == TempBase).ShouldBe(2);
    }

    [Fact]
    public async Task Each_create_stamps_a_fresh_nonce()
    {
        var handler = Vault();
        var client = Client(handler);

        await client.CreateNoteAsync(Item, Markdown, TestContext.Current.CancellationToken);
        await client.CreateNoteAsync(Item, Markdown, TestContext.Current.CancellationToken);

        var nonces = handler.Requests.Where(r => r.Method == HttpMethod.Post).Select(r => StampedFrontmatter().Match(r.Body).Groups[1].Value).ToList();
        nonces.ShouldAllBe(n => n.Length == 32);
        nonces.Distinct().Count().ShouldBe(2);
    }

    [Theory]
    [InlineData("# Title\n")]
    [InlineData("")]
    [InlineData("---not frontmatter\n")]
    public async Task Markdown_without_frontmatter_gets_one_holding_the_nonce(string markdown)
    {
        var handler = Vault();

        var outcome = await Client(handler).CreateNoteAsync(Item, markdown, TestContext.Current.CancellationToken);

        outcome.ShouldBe(Outcome.Ok(Item));
        var body = Writes(handler)[0].Body;
        var nonce = StampedFrontmatter().Match(body).Groups[1].Value;
        body.ShouldBe($"---\naw-create-nonce: {nonce}\n---\n" + markdown);
    }

    [Fact]
    public async Task Crlf_frontmatter_keeps_its_line_endings()
    {
        var handler = Vault();

        await Client(handler).CreateNoteAsync(Item, "---\r\ntype: task\r\n---\r\n", TestContext.Current.CancellationToken);

        Writes(handler)[0].Body.ShouldMatch(@"\A---\r\naw-create-nonce: [0-9a-f]{32}\r\ntype: task\r\n---\r\n\z");
    }

    [Fact]
    public async Task Create_verifies_the_moved_note_carries_its_nonce()
    {
        var handler = Vault();

        await Create(handler);

        var verify = handler.Requests[^1];
        verify.Method.ShouldBe(HttpMethod.Get);
        verify.Uri.AbsoluteUri.ShouldBe(NoteUri);
        verify.Headers["Accept"].ShouldBe("text/markdown");
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, "---\naw-create-nonce: 0123456789abcdef0123456789abcdef\ntype: task\n---\n")]
    [InlineData(HttpStatusCode.OK, "---\ntype: task\n---\n")]
    [InlineData(HttpStatusCode.NotFound, "")]
    public async Task Moved_note_without_this_creates_nonce_is_already_exists(HttpStatusCode status, string body)
    {
        var handler = Vault(finalNote: _ => FakeObsidianHandler.Response(status, body, "text/markdown"));

        var outcome = await Create(handler);

        var violation = outcome.ShouldBeOfType<Outcome<WorkItemId>.Failed>().Violations.ShouldHaveSingleItem();
        violation.Code.ShouldBe(AlreadyExists);
        violation.Target.ShouldBe(Item.Value);
        Writes(handler).Select(r => r.Method).ShouldBe([HttpMethod.Post, Move]);
    }

    [Fact]
    public async Task Nonce_only_in_the_body_is_not_a_match()
    {
        var handler = Vault(finalNote: posted =>
        {
            var nonce = StampedFrontmatter().Match(posted).Groups[1].Value;
            return FakeObsidianHandler.Response(HttpStatusCode.OK, $"---\ntype: task\n---\naw-create-nonce: {nonce}\n", "text/markdown");
        });

        var outcome = await Create(handler);

        outcome.ShouldBeOfType<Outcome<WorkItemId>.Failed>().Violations.ShouldHaveSingleItem().Code.ShouldBe(AlreadyExists);
    }

    [Fact]
    public async Task Verify_failure_faults()
    {
        var handler = Vault(finalNote: _ => FakeObsidianHandler.Response(HttpStatusCode.InternalServerError));

        var thrown = await Should.ThrowAsync<HttpRequestException>(() => Create(handler));

        thrown.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
    }
}
