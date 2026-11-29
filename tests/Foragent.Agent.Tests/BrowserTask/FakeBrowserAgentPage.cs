using Foragent.Browser;

namespace Foragent.Agent.Tests.BrowserTask;

internal sealed class FakeBrowserAgentPage : IBrowserAgentPage
{
    private readonly Lock _gate = new();
    private readonly List<string> _actions = [];

    /// <summary>Everything the page was asked to do, in order. Typed text is recorded by length only.</summary>
    public List<string> Actions
    {
        get { lock (_gate) return [.. _actions]; }
    }

    public Uri CurrentUrl { get; set; } = new("about:blank");
    public string Snapshot { get; set; } = "- heading: stub page\n- button \"ok\" [ref=e1]";
    public string? Title { get; set; } = "stub";

    /// <summary>
    /// What <see cref="DescribeRefAsync"/> returns per ref. A ref with no entry
    /// describes as a plain, non-consequential button named after the ref.
    /// </summary>
    public Dictionary<string, ElementDescription> Descriptions { get; } = new(StringComparer.Ordinal);

    /// <summary>Refs whose description fails, as for a detached element.</summary>
    public HashSet<string> UndescribableRefs { get; } = new(StringComparer.Ordinal);

    /// <summary>The refs actually clicked, in order.</summary>
    public IReadOnlyList<string> Clicks
    {
        get { lock (_gate) return [.. _actions.Where(a => a.StartsWith("click:")).Select(a => a["click:".Length..])]; }
    }

    private void Record(string action)
    {
        lock (_gate) _actions.Add(action);
    }

    public Task<string?> GetTitleAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Title);

    public Task NavigateAsync(Uri url, CancellationToken cancellationToken = default)
    {
        Record($"navigate:{url}");
        CurrentUrl = url;
        return Task.CompletedTask;
    }

    public Task<string> AriaSnapshotAsync(CancellationToken cancellationToken = default)
    {
        Record("snapshot");
        return Task.FromResult(Snapshot);
    }

    public Task ClickByRefAsync(string elementRef, CancellationToken cancellationToken = default)
    {
        Record($"click:{elementRef}");
        return Task.CompletedTask;
    }

    public Task TypeByRefAsync(string elementRef, string text, CancellationToken cancellationToken = default)
    {
        Record($"type:{elementRef}:{text.Length}");
        return Task.CompletedTask;
    }

    public Task WaitForRefAsync(string elementRef, TimeSpan? timeout = null, CancellationToken cancellationToken = default)
    {
        Record($"wait:{elementRef}");
        return Task.CompletedTask;
    }

    public Task<ElementDescription> DescribeRefAsync(string elementRef, CancellationToken cancellationToken = default)
    {
        if (UndescribableRefs.Contains(elementRef))
            throw new TimeoutException($"Fake: {elementRef} is detached.");
        // Elements are in the main frame unless a test says otherwise.
        var description = Descriptions.TryGetValue(elementRef, out var d)
            ? d
            : new ElementDescription("button", "button", $"button {elementRef}", "button", null);
        return Task.FromResult(description.DocumentUrl is null
            ? description with { DocumentUrl = CurrentUrl.ToString() }
            : description);
    }

    /// <summary>Every live view opened on this page, in order.</summary>
    public List<FakeLiveView> LiveViews
    {
        get { lock (_gate) return [.. _liveViews]; }
    }

    private readonly List<FakeLiveView> _liveViews = [];

    public async Task<ILiveView> OpenLiveViewAsync(Func<LiveViewFrame, Task> onFrame, CancellationToken cancellationToken = default)
    {
        var view = new FakeLiveView(onFrame);
        lock (_gate)
            _liveViews.Add(view);
        // A real screencast sends a first frame straight away.
        await view.SendFrameAsync();
        return view;
    }

    public ValueTask DisposeAsync()
    {
        Record("dispose");
        return ValueTask.CompletedTask;
    }

    // Common element shapes for tests.
    public static ElementDescription PostButton(string name = "Post", string? path = null) =>
        new("button", "button", name, "submit", "post", Path: path);

    public static ElementDescription TextBox(string name, string type = "text", string? autocomplete = null, string? path = null) =>
        new("input", "textbox", name, type, "post", autocomplete, path);
}

internal sealed class FakeAgentBrowserSession(FakeBrowserAgentPage page, Func<string> exportState) : IBrowserSession
{
    public Task<IBrowserPage> OpenPageAsync(Uri url, CancellationToken ct = default) =>
        throw new NotSupportedException();

    public Task<IBrowserAgentPage> OpenAgentPageAsync(CancellationToken ct = default) =>
        Task.FromResult<IBrowserAgentPage>(page);

    public int Exports { get; private set; }

    public Task<string> ExportStorageStateAsync(CancellationToken ct = default)
    {
        Exports++;
        return Task.FromResult(exportState());
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

internal sealed class FakeAgentBrowserSessionFactory(FakeBrowserAgentPage page) : IBrowserSessionFactory
{
    public Func<Uri, bool>? CapturedAllowlist { get; private set; }
    public int SessionsCreated { get; private set; }

    /// <summary>The storage state each session was created with (null for a fresh one).</summary>
    public List<string?> StorageStates { get; } = [];

    /// <summary>What a session's export returns.</summary>
    public string ExportedState { get; set; } = """{"cookies":[{"name":"sid","value":"fake"}],"origins":[]}""";

    /// <summary>The sessions handed out, in order.</summary>
    public List<FakeAgentBrowserSession> Sessions { get; } = [];

    public Task<IBrowserSession> CreateSessionAsync(CancellationToken ct = default) =>
        CreateSessionAsync(_ => true, null, ct);

    public Task<IBrowserSession> CreateSessionAsync(Func<Uri, bool> allowedHost, CancellationToken ct = default) =>
        CreateSessionAsync(allowedHost, null, ct);

    public Task<IBrowserSession> CreateSessionAsync(Func<Uri, bool> allowedHost, string? storageState, CancellationToken ct = default)
    {
        CapturedAllowlist = allowedHost;
        SessionsCreated++;
        StorageStates.Add(storageState);
        var session = new FakeAgentBrowserSession(page, () => ExportedState);
        Sessions.Add(session);
        return Task.FromResult<IBrowserSession>(session);
    }
}

/// <summary>A live view that sends a canned frame and records the input it gets.</summary>
internal sealed class FakeLiveView(Func<LiveViewFrame, Task> onFrame) : ILiveView
{
    /// <summary>The JPEG start-of-image marker plus padding: enough to tell a frame arrived.</summary>
    public static readonly byte[] FrameBytes = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 4];

    private readonly Lock _gate = new();
    private readonly List<string> _inputs = [];

    /// <summary>Input received, e.g. <c>mouse:Click:10,20</c>, <c>key:Press:Enter</c>, <c>text:5</c> (length only).</summary>
    public List<string> Inputs
    {
        get { lock (_gate) return [.. _inputs]; }
    }

    public bool Disposed { get; private set; }

    public Task SendFrameAsync() => onFrame(new LiveViewFrame(FrameBytes, 1280, 800));

    private Task Record(string input)
    {
        ObjectDisposedException.ThrowIf(Disposed, this);
        lock (_gate)
            _inputs.Add(input);
        return Task.CompletedTask;
    }

    public Task MouseAsync(LiveMouseEvent mouse, CancellationToken cancellationToken = default) =>
        Record($"mouse:{mouse.Action}:{mouse.X:0},{mouse.Y:0}");

    public Task WheelAsync(double deltaX, double deltaY, CancellationToken cancellationToken = default) =>
        Record($"wheel:{deltaX:0},{deltaY:0}");

    public Task KeyAsync(LiveKeyEvent key, CancellationToken cancellationToken = default) =>
        Record($"key:{key.Action}:{key.Key}");

    public Task InsertTextAsync(string text, CancellationToken cancellationToken = default) =>
        Record($"text:{text.Length}");

    public ValueTask DisposeAsync()
    {
        Disposed = true;
        return ValueTask.CompletedTask;
    }
}
