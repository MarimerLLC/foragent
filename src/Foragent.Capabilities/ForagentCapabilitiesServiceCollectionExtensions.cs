using Foragent.Capabilities.BrowserTask;
using Foragent.Capabilities.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace Foragent.Capabilities;

public static class ForagentCapabilitiesServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Foragent capability set. Capabilities are transport-neutral
    /// (typed input in, <see cref="CapabilityOutcome{T}"/> out); the host maps
    /// each one to an MCP tool.
    /// </summary>
    public static IServiceCollection AddForagentCapabilities(this IServiceCollection services)
    {
        services.AddScoped<BrowserTaskCapability>();
        services.AddScoped<LearnFormSchemaCapability>();
        services.AddScoped<ExecuteFormBatchCapability>();
        services.AddScoped<BrowserTaskPriming>();
        services.AddScoped<FormSchemaEnricher>();
        return services;
    }
}
