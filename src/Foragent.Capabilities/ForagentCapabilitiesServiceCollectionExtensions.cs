using Foragent.Capabilities.BrowserTask;
using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Forms;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Foragent.Capabilities;

public static class ForagentCapabilitiesServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Foragent capability set. Capabilities are transport-neutral
    /// (typed input in, <see cref="CapabilityOutcome{T}"/> out); the host maps
    /// each one to an MCP tool. The confirmation gate, the context-hold gate and
    /// the session-state store are singletons: their bounds are per pod.
    /// <see cref="ContextHoldOptions"/> take their defaults unless the host
    /// binds the <c>ForagentHold</c> section.
    /// </summary>
    public static IServiceCollection AddForagentCapabilities(this IServiceCollection services)
    {
        services.AddOptions<ContextHoldOptions>();
        services.TryAddSingleton<ContextHoldGate>();
        services.TryAddSingleton<ISessionStateStore, InMemorySessionStateStore>();
        services.TryAddSingleton<ConfirmationGate>();

        services.AddScoped<BrowserTaskCapability>();
        services.AddScoped<LearnFormSchemaCapability>();
        services.AddScoped<ExecuteFormBatchCapability>();
        services.AddScoped<BrowserTaskPriming>();
        services.AddScoped<FormSchemaEnricher>();
        return services;
    }
}
