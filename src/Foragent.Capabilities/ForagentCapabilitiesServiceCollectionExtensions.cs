using Foragent.Capabilities.BrowserTask;
using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Forms;
using Foragent.Capabilities.Takeover;
using Foragent.Credentials;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Foragent.Capabilities;

public static class ForagentCapabilitiesServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Foragent capability set. Capabilities are transport-neutral
    /// (typed input in, <see cref="CapabilityOutcome{T}"/> out); the host maps
    /// each one to an MCP tool. The confirmation and takeover gates, the
    /// context-hold gate and the session-state store are singletons: their
    /// bounds are per pod. <see cref="ContextHoldOptions"/> take their defaults
    /// unless the host binds the <c>ForagentHold</c> section.
    /// </summary>
    /// <remarks>
    /// Two defaults the host may replace (registered with TryAdd, so a host
    /// registration made earlier wins, and one made later can replace them):
    /// <see cref="NullTakeoverHost"/>, under which every takeover is
    /// unavailable, and <see cref="InMemoryStorageStateStore"/>, under which
    /// saved sessions don't survive a restart.
    /// </remarks>
    public static IServiceCollection AddForagentCapabilities(this IServiceCollection services)
    {
        services.AddOptions<ContextHoldOptions>();
        services.AddOptions<StorageStateOptions>();
        services.TryAddSingleton<ContextHoldGate>();
        services.TryAddSingleton<ISessionStateStore, InMemorySessionStateStore>();
        services.TryAddSingleton<IStorageStateStore, InMemoryStorageStateStore>();
        services.TryAddSingleton<ITakeoverHost, NullTakeoverHost>();
        services.TryAddSingleton<ConfirmationGate>();
        services.TryAddSingleton<TakeoverGate>();

        services.AddScoped<BrowserTaskCapability>();
        services.AddScoped<LearnFormSchemaCapability>();
        services.AddScoped<ExecuteFormBatchCapability>();
        services.AddScoped<BrowserTaskPriming>();
        services.AddScoped<FormSchemaEnricher>();
        return services;
    }
}
