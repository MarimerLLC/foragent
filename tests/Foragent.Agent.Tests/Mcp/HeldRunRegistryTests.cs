using Foragent.Agent.Mcp;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Foragent.Agent.Tests.Mcp;

/// <summary>Ownership and eviction of parked runs.</summary>
public class HeldRunRegistryTests
{
    private static readonly IProgress<ProgressNotificationValue> NoProgress = new Progress<ProgressNotificationValue>();

    [Fact]
    public async Task OneRequestAtATime_AndOnlyTheOwnerDetaches()
    {
        using var registry = new HeldRunRegistry(NullLogger<HeldRunRegistry>.Instance);
        var gate = new TaskCompletionSource<CallToolResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var (run, owner) = registry.Start("tenant", "args", NoProgress, (_, ct) => gate.Task.WaitAsync(ct));

        Assert.Null(run.TryAttach(NoProgress));        // a duplicate can't attach
        Assert.False(run.IsOwnedBy(new object()));

        run.Detach(new object(), DateTimeOffset.MinValue); // a non-owner can't detach
        Assert.True(run.IsAttached);

        run.Detach(owner, DateTimeOffset.MaxValue);
        Assert.False(run.IsAttached);
        var next = run.TryAttach(NoProgress);
        Assert.NotNull(next);
        Assert.True(run.IsOwnedBy(next));
        Assert.False(run.IsOwnedBy(owner));

        gate.SetResult(new CallToolResult());
        Assert.IsType<Completed>(await run.NextEventAsync(default));
    }

    [Fact]
    public async Task AnAbandonedRun_IsEvicted_AfterItsTokenExpires()
    {
        var clock = new ManualTimeProvider();
        using var registry = new HeldRunRegistry(NullLogger<HeldRunRegistry>.Instance, clock);
        var (run, owner) = registry.Start("tenant", "args", NoProgress,
            (_, _) => Task.FromResult(new CallToolResult()));
        Assert.IsType<Completed>(await run.NextEventAsync(default));
        run.Detach(owner, clock.Now + TimeSpan.FromMinutes(1));

        registry.Prune();
        Assert.Equal(1, registry.Count);

        clock.Now += TimeSpan.FromMinutes(2);
        registry.Prune(); // what the timer does on an idle pod
        Assert.Equal(0, registry.Count);
        Assert.True(run.Token.IsCancellationRequested);
    }
}
