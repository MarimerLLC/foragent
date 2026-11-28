using Foragent.Capabilities;
using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Takeover;
using Foragent.Credentials;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Foragent.Browser.Tests;

/// <summary>The confirmation gate and its singletons, for capabilities built by hand in these tests.</summary>
internal static class BrowserTestConfirmation
{
    public static (ConfirmationGate Gate, ISessionStateStore Store) Create()
    {
        var (gate, store, _, _) = CreateAll();
        return (gate, store);
    }

    /// <summary>Both gates, sharing one hold gate and state store, plus an in-memory saved-session store.</summary>
    public static (ConfirmationGate Gate, ISessionStateStore Store, TakeoverGate Takeover, IStorageStateStore Saved) CreateAll()
    {
        var options = Options.Create(new ContextHoldOptions());
        var store = new InMemorySessionStateStore(options);
        var holds = new ContextHoldGate(options);
        return (
            new ConfirmationGate(holds, store, options, NullLogger<ConfirmationGate>.Instance),
            store,
            new TakeoverGate(holds, store, new NullTakeoverHost(), options, NullLogger<TakeoverGate>.Instance),
            new InMemoryStorageStateStore(Options.Create(new StorageStateOptions())));
    }
}

/// <summary>Approves every confirmation and records what it was asked.</summary>
internal sealed class ApprovingInteraction : ITaskInteraction
{
    public List<ConfirmationRequest> Requests { get; } = [];

    public Task ReportProgressAsync(string message, double? progress = null, double? total = null, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public Task<ConfirmationOutcome> ConfirmAsync(ConfirmationRequest request, CancellationToken cancellationToken = default)
    {
        Requests.Add(request);
        return Task.FromResult(ConfirmationOutcome.Approved);
    }

    public bool CanConfirm => true;
}
