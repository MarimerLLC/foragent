using Foragent.Agent.Auth;
using Foragent.Agent.Mcp;
using Foragent.Capabilities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Xunit;

namespace Foragent.Agent.Tests.Mcp;

public class ApiKeyOptionsTests
{
    [Fact]
    public void ApiKeyChanges_ApplyWithoutARestart()
    {
        var source = new MutableConfigurationSource();
        source.Data["ApiKeys:old-key:CallerId"] = "old";
        var config = new ConfigurationBuilder().Add(source).Build();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddForagentMcpServer(config)
            .BuildServiceProvider();
        var monitor = services.GetRequiredService<IOptionsMonitor<ApiKeyAuthenticationOptions>>();

        Assert.True(monitor.Get(ApiKeyAuthenticationHandler.SchemeName).Keys.ContainsKey("old-key"));

        // Rotate: revoke the old key, add a new one, then let the provider
        // signal the change the way a reloading file or secret provider does.
        source.Data.Remove("ApiKeys:old-key:CallerId");
        source.Data["ApiKeys:new-key:CallerId"] = "new";
        source.Provider!.Signal();

        var keys = monitor.Get(ApiKeyAuthenticationHandler.SchemeName).Keys;
        Assert.False(keys.ContainsKey("old-key"));
        Assert.Equal("new", keys["new-key"].CallerId);
    }

    [Theory]
    [InlineData("https://forms.example.com/invite?token=SECRET&email=bob@x", "https://forms.example.com/invite?…")]
    [InlineData("https://user:pw@example.com:8443/a/b#frag", "https://example.com:8443/a/b?…")]
    [InlineData("https://example.com/plain", "https://example.com/plain")]
    public void LogSafeUrl_DropsQueryFragmentAndUserInfo(string url, string expected)
    {
        Assert.Equal(expected, LogSafe.Url(new Uri(url)));
    }

    /// <summary>An in-memory provider whose change token can be fired on demand.</summary>
    private sealed class MutableConfigurationSource : IConfigurationSource
    {
        public Dictionary<string, string?> Data { get; } = new(StringComparer.OrdinalIgnoreCase);

        public MutableProvider? Provider { get; private set; }

        public IConfigurationProvider Build(IConfigurationBuilder builder) => Provider = new MutableProvider(this);

        internal sealed class MutableProvider(MutableConfigurationSource source) : ConfigurationProvider
        {
            public override void Load() => Data = new Dictionary<string, string?>(source.Data, StringComparer.OrdinalIgnoreCase);

            public void Signal()
            {
                Load();
                OnReload();
            }
        }
    }
}
