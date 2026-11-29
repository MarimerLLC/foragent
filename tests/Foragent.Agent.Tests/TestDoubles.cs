using Foragent.Browser;
using Foragent.Capabilities;
using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Takeover;
using Foragent.Credentials;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Host;

namespace Foragent.Agent.Tests;

/// <summary>
/// Records everything a capability reports through <see cref="ITaskInteraction"/>.
/// Approves every confirmation, so tests about progress aren't stopped by one;
/// use <see cref="ScriptedTaskInteraction"/> to test confirmation itself.
/// </summary>
internal sealed class ProgressCapture : ITaskInteraction
{
    public List<(string Message, double? Progress, double? Total)> Reports { get; } = [];

    public IEnumerable<string> Messages => Reports.Select(r => r.Message);

    public Task ReportProgressAsync(
        string message,
        double? progress = null,
        double? total = null,
        CancellationToken cancellationToken = default)
    {
        lock (Reports)
            Reports.Add((message, progress, total));
        return Task.CompletedTask;
    }

    public Task<ConfirmationOutcome> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default) =>
        Task.FromResult(ConfirmationOutcome.Approved);

    public bool CanConfirm => true;
}

/// <summary>
/// Answers confirmations from a script and records every request. By default
/// it answers <see cref="Outcome"/>; <see cref="Answer"/> overrides that (e.g.
/// to block until the hold timeout cancels it).
/// </summary>
internal sealed class ScriptedTaskInteraction(ConfirmationOutcome outcome = ConfirmationOutcome.Approved) : ITaskInteraction
{
    public ConfirmationOutcome Outcome { get; set; } = outcome;

    public Func<ConfirmationRequest, CancellationToken, Task<ConfirmationOutcome>>? Answer { get; set; }

    public bool CanConfirm { get; set; } = true;

    public List<ConfirmationRequest> Requests { get; } = [];

    /// <summary>Snapshot of the page's click log when each confirmation was asked.</summary>
    public Func<IReadOnlyList<string>>? ActionsProbe { get; set; }

    public List<IReadOnlyList<string>> ActionsWhenAsked { get; } = [];

    public Task ReportProgressAsync(string message, double? progress = null, double? total = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<ConfirmationOutcome> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
    {
        lock (Requests)
            Requests.Add(request);
        if (ActionsProbe is not null)
            ActionsWhenAsked.Add([.. ActionsProbe()]);
        return Answer is not null ? Answer(request, cancellationToken) : Task.FromResult(Outcome);
    }

    /// <summary>An answer that never comes: waits until cancelled (the hold timeout).</summary>
    public static async Task<ConfirmationOutcome> NeverAnswer(ConfirmationRequest request, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        return ConfirmationOutcome.Approved;
    }

    // ── Takeover ─────────────────────────────────────────────────────────

    public bool CanTakeover { get; set; } = true;

    /// <summary>The answer to a takeover offer, unless <see cref="OfferAnswer"/> overrides it.</summary>
    public TakeoverOffer Offer { get; set; } = TakeoverOffer.Accepted;

    public Func<TakeoverRequest, CancellationToken, Task<TakeoverOffer>>? OfferAnswer { get; set; }

    public List<TakeoverRequest> TakeoverRequests { get; } = [];

    public List<string> CompletedTakeovers { get; } = [];

    public Task<TakeoverOffer> OfferTakeoverAsync(TakeoverRequest request, CancellationToken cancellationToken = default)
    {
        lock (TakeoverRequests)
            TakeoverRequests.Add(request);
        return OfferAnswer is not null ? OfferAnswer(request, cancellationToken) : Task.FromResult(Offer);
    }

    public Task TakeoverCompletedAsync(string elicitationId, CancellationToken cancellationToken = default)
    {
        lock (CompletedTakeovers)
            CompletedTakeovers.Add(elicitationId);
        return Task.CompletedTask;
    }
}

/// <summary>
/// A scriptable <see cref="ITakeoverHost"/>. Each opened session completes
/// with <see cref="AutoComplete"/> when set (as though the human pressed a
/// button at once); otherwise the test completes it by hand.
/// </summary>
internal sealed class FakeTakeoverHost : ITakeoverHost
{
    private int _count;

    public bool Configured { get; set; } = true;

    public TakeoverEnd? AutoComplete { get; set; } = TakeoverEnd.Done;

    public List<FakeTakeoverSession> Sessions { get; } = [];

    public Task<ITakeoverSession?> OpenAsync(
        Foragent.Browser.IBrowserAgentPage page, ICallerContext caller, string reason, TimeSpan lifetime,
        CancellationToken cancellationToken = default)
    {
        if (!Configured)
            return Task.FromResult<ITakeoverSession?>(null);
        var n = Interlocked.Increment(ref _count);
        var session = new FakeTakeoverSession(new Uri($"https://foragent.test/takeover/token-{n}"), $"takeover-{n}", reason);
        lock (Sessions)
            Sessions.Add(session);
        if (AutoComplete is { } end)
            session.Complete(end);
        return Task.FromResult<ITakeoverSession?>(session);
    }
}

internal sealed class FakeTakeoverSession(Uri url, string elicitationId, string reason) : ITakeoverSession
{
    private readonly TaskCompletionSource<TakeoverEnd> _end = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Uri Url { get; } = url;
    public string ElicitationId { get; } = elicitationId;
    public string Reason { get; } = reason;
    public Task<TakeoverEnd> Completion => _end.Task;
    public bool Disposed { get; private set; }

    public void Complete(TakeoverEnd end) => _end.TrySetResult(end);

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}

/// <summary>Saved-session stores for tests.</summary>
internal static class TestStores
{
    public static InMemoryStorageStateStore SavedSessions(TimeSpan? maxAge = null, TimeProvider? time = null) =>
        new(Options.Create(new StorageStateOptions { MaxAge = maxAge ?? TimeSpan.FromDays(7) }), time);
}

/// <summary>A credential broker over a fixed set of credentials.</summary>
internal sealed class TestCredentialBroker(params CredentialReference[] credentials) : ICredentialBroker
{
    public Task<CredentialReference> ResolveAsync(string tenantId, string credentialId, CancellationToken cancellationToken = default) =>
        credentials.FirstOrDefault(c => c.Id == credentialId) is { } found
            ? Task.FromResult(found)
            : throw new CredentialNotFoundException(credentialId);
}

/// <summary>Builds the confirmation gate and its singletons for capability tests.</summary>
internal static class TestConfirmation
{
    public static (ConfirmationGate Gate, ContextHoldGate Holds, InMemorySessionStateStore Store) Create(
        TimeSpan? holdTimeout = null, int maxHeldContexts = 4, TimeSpan? sessionLifetime = null, TimeProvider? time = null)
    {
        var options = Options.Create(new ContextHoldOptions
        {
            HoldTimeout = holdTimeout ?? TimeSpan.FromMinutes(10),
            MaxHeldContexts = maxHeldContexts,
            SessionStateLifetime = sessionLifetime ?? TimeSpan.FromHours(1),
        });
        var holds = new ContextHoldGate(options);
        var store = new InMemorySessionStateStore(options, time);
        return (new ConfirmationGate(holds, store, options, NullLogger<ConfirmationGate>.Instance), holds, store);
    }

    /// <summary>A takeover gate sharing <paramref name="confirmation"/>'s hold gate and state store.</summary>
    public static TakeoverGate Takeover(
        (ConfirmationGate Gate, ContextHoldGate Holds, InMemorySessionStateStore Store) confirmation,
        ITakeoverHost host,
        TimeSpan? holdTimeout = null) =>
        new(confirmation.Holds, confirmation.Store, host,
            Options.Create(new ContextHoldOptions { HoldTimeout = holdTimeout ?? TimeSpan.FromMinutes(10) }),
            NullLogger<TakeoverGate>.Instance);
}

/// <summary>A caller context with explicit ids, for tenant-scoping tests.</summary>
internal sealed record TestCaller(string CallerId, string TenantId, bool AllowConfirmNever = false) : ICallerContext
{
    public static TestCaller Default { get; } = new("test-caller", "test-tenant");
}

/// <summary>A clock tests move by hand.</summary>
internal sealed class ManualTimeProvider : TimeProvider
{
    public DateTimeOffset Now { get; set; } = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => Now;
}

internal sealed class StubBrowserSessionFactory : IBrowserSessionFactory
{
    public Func<Uri, CancellationToken, Task<IBrowserPage>> PageResponder { get; set; } =
        (_, _) => Task.FromResult<IBrowserPage>(new StubBrowserPage());

    public int SessionsCreated { get; private set; }
    public int SessionsDisposed { get; private set; }

    /// <summary>The storage state each session was created with (null for a fresh one).</summary>
    public List<string?> StorageStates { get; } = [];

    /// <summary>What every session's export returns.</summary>
    public string ExportedState { get; set; } = """{"cookies":[{"name":"sid","value":"stub"}],"origins":[]}""";

    public Task<IBrowserSession> CreateSessionAsync(CancellationToken ct = default) =>
        CreateSessionAsync(_ => true, null, ct);

    public Task<IBrowserSession> CreateSessionAsync(Func<Uri, bool> allowedHost, CancellationToken ct = default) =>
        CreateSessionAsync(allowedHost, null, ct);

    public Task<IBrowserSession> CreateSessionAsync(Func<Uri, bool> allowedHost, string? storageState, CancellationToken ct = default)
    {
        SessionsCreated++;
        StorageStates.Add(storageState);
        return Task.FromResult<IBrowserSession>(new StubSession(this));
    }

    private sealed class StubSession(StubBrowserSessionFactory owner) : IBrowserSession
    {
        public Task<IBrowserPage> OpenPageAsync(Uri url, CancellationToken ct = default) =>
            owner.PageResponder(url, ct);

        public Task<IBrowserAgentPage> OpenAgentPageAsync(CancellationToken ct = default) =>
            throw new NotSupportedException("StubBrowserSessionFactory does not expose an agent page; test BrowserTaskCapability with a dedicated fake.");

        public Task<string> ExportStorageStateAsync(CancellationToken ct = default) =>
            Task.FromResult(owner.ExportedState);

        public ValueTask DisposeAsync()
        {
            owner.SessionsDisposed++;
            return ValueTask.CompletedTask;
        }
    }
}

internal sealed class StubBrowserPage : IBrowserPage
{
    public List<string> Actions { get; } = [];
    public Uri CurrentUrl { get; set; } = new("https://stub.example/");
    public HashSet<string> TimeoutSelectors { get; } = new(StringComparer.Ordinal);
    public Action<string>? OnClick { get; set; }

    public Task NavigateAsync(Uri url, CancellationToken ct = default)
    {
        CurrentUrl = url;
        Actions.Add($"navigate:{url}");
        return Task.CompletedTask;
    }

    public Task FillAsync(string selector, string value, CancellationToken ct = default)
    {
        // Record the selector but not the value — tests must never
        // accidentally assert on values that could include sensitive input.
        Actions.Add($"fill:{selector}");
        return Task.CompletedTask;
    }

    public Task ClickAsync(string selector, CancellationToken ct = default)
    {
        Actions.Add($"click:{selector}");
        OnClick?.Invoke(selector);
        return Task.CompletedTask;
    }

    public Task WaitForSelectorAsync(string selector, TimeSpan? timeout = null, CancellationToken ct = default)
    {
        Actions.Add($"wait:{selector}");
        if (TimeoutSelectors.Contains(selector))
            throw new TimeoutException($"Stub: '{selector}' marked as a timeout.");
        return Task.CompletedTask;
    }

    public Task<Uri> GetUrlAsync(CancellationToken ct = default) => Task.FromResult(CurrentUrl);

    public Task<string?> GetTextAsync(string selector, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    public FormScan? FormScan { get; set; }

    public Task<FormScan?> ScanFormAsync(string? formSelector = null, CancellationToken ct = default)
    {
        Actions.Add($"scan:{formSelector ?? "<null>"}");
        return Task.FromResult(FormScan);
    }

    public Task SelectOptionAsync(string selector, string value, CancellationToken ct = default)
    {
        Actions.Add($"select:{selector}:{value}");
        return Task.CompletedTask;
    }

    public Task SetCheckedAsync(string selector, bool checked_, CancellationToken ct = default)
    {
        Actions.Add($"checked:{selector}:{checked_}");
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// In-memory <see cref="ISkillStore"/> that ignores the query embedding and
/// returns saved skills in insertion order. Sufficient for testing the
/// priming / learned-skill paths without spinning up FileSkillStore.
/// </summary>
internal sealed class FakeSkillStore : ISkillStore
{
    public Dictionary<string, Skill> Saved { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, Dictionary<string, string>> Resources { get; } = new(StringComparer.Ordinal);
    public List<(string Query, int MaxResults)> Searches { get; } = [];

    public Task SaveAsync(Skill skill)
    {
        // Match FileSkillStore's behavior: SaveAsync(skill) alone preserves
        // the existing manifest (see rockbot commit 2db3775 fix #1).
        if (skill.Manifest is null && Saved.TryGetValue(skill.Name, out var prior) && prior.Manifest is not null)
            skill = skill with { Manifest = prior.Manifest };
        Saved[skill.Name] = skill;
        return Task.CompletedTask;
    }

    public Task SaveAsync(Skill skill, IReadOnlyList<SkillResourceInput>? resources)
    {
        if (resources is null || resources.Count == 0)
            return SaveAsync(skill);

        var manifest = resources.Select(r => new SkillResource(r.Filename, r.Type, r.Description)).ToList();
        var bundled = skill with { Manifest = manifest };
        Saved[skill.Name] = bundled;
        Resources[skill.Name] = resources.ToDictionary(r => r.Filename, r => r.Content, StringComparer.Ordinal);
        return Task.CompletedTask;
    }

    public Task<Skill?> GetAsync(string name) =>
        Task.FromResult(Saved.TryGetValue(name, out var skill) ? skill : null);

    public Task<string?> GetResourceAsync(string skillName, string filename)
    {
        if (Resources.TryGetValue(skillName, out var bundle) && bundle.TryGetValue(filename, out var content))
            return Task.FromResult<string?>(content);
        return Task.FromResult<string?>(null);
    }

    public Task<IReadOnlyList<Skill>> ListAsync() =>
        Task.FromResult<IReadOnlyList<Skill>>([.. Saved.Values]);

    public Task DeleteAsync(string name)
    {
        Saved.Remove(name);
        Resources.Remove(name);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<Skill>> SearchAsync(
        string query, int maxResults, CancellationToken cancellationToken = default, float[]? queryEmbedding = null)
    {
        Searches.Add((query, maxResults));
        return Task.FromResult<IReadOnlyList<Skill>>([.. Saved.Values.Take(maxResults)]);
    }
}

/// <summary>
/// In-memory <see cref="ILongTermMemory"/>; search returns entries whose
/// content mentions the query (case-insensitive). Not intended to match the
/// FileMemoryStore ranking — just enough to drive priming tests.
/// </summary>
internal sealed class FakeLongTermMemory : ILongTermMemory
{
    public Dictionary<string, MemoryEntry> Saved { get; } = new(StringComparer.Ordinal);

    public Task SaveAsync(MemoryEntry entry, CancellationToken cancellationToken)
    {
        Saved[entry.Id] = entry;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<MemoryEntry>> SearchAsync(MemorySearchCriteria criteria, CancellationToken cancellationToken)
    {
        IEnumerable<MemoryEntry> matches = Saved.Values;
        if (!string.IsNullOrEmpty(criteria.Query))
            matches = matches.Where(m => m.Content.Contains(criteria.Query, StringComparison.OrdinalIgnoreCase));
        return Task.FromResult<IReadOnlyList<MemoryEntry>>([.. matches.Take(criteria.MaxResults)]);
    }

    public Task<MemoryEntry?> GetAsync(string id, CancellationToken cancellationToken) =>
        Task.FromResult(Saved.TryGetValue(id, out var entry) ? entry : null);

    public Task DeleteAsync(string id, CancellationToken cancellationToken)
    {
        Saved.Remove(id);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<string>> ListTagsAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([.. Saved.Values.SelectMany(m => m.Tags).Distinct()]);

    public Task<IReadOnlyList<string>> ListCategoriesAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<string>>([.. Saved.Values.Select(m => m.Category).OfType<string>().Distinct()]);
}

internal sealed class StubChatClient(Func<IEnumerable<ChatMessage>, ChatOptions?, Task<ChatResponse>> responder)
    : IChatClient
{
    public int CallCount { get; private set; }
    public List<ChatMessage> LastMessages { get; } = [];

    public Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        CallCount++;
        LastMessages.Clear();
        LastMessages.AddRange(chatMessages);
        return responder(chatMessages, options);
    }

#pragma warning disable CS1998 // async iterator with no awaits
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        yield break;
    }
#pragma warning restore CS1998

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}
