using Foragent.Capabilities;
using Foragent.Capabilities.Confirmation;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Foragent.Browser.Tests;

/// <summary>The confirmation gate and its singletons, for capabilities built by hand in these tests.</summary>
internal static class BrowserTestConfirmation
{
    public static (ConfirmationGate Gate, ISessionStateStore Store) Create()
    {
        var options = Options.Create(new ContextHoldOptions());
        var store = new InMemorySessionStateStore(options);
        return (new ConfirmationGate(new ContextHoldGate(options), store, options, NullLogger<ConfirmationGate>.Instance), store);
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
