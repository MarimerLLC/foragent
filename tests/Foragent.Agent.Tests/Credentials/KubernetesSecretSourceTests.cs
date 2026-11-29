using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using Foragent.Credentials;
using Foragent.Credentials.Kubernetes;
using k8s;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Foragent.Agent.Tests.Credentials;

/// <summary>
/// The real <see cref="KubernetesSecretSource"/> over the real client against
/// a fake API server: pins the paths, the label selector, the wire shape of a
/// written Secret, and that failures carry no Secret data.
/// </summary>
public sealed class KubernetesSecretSourceTests : IAsyncLifetime
{
    private const string Password = "K8S-WIRE-SECRET-91";

    private readonly ConcurrentQueue<(string Method, string PathAndQuery, string Body)> _requests = new();
    private WebApplication? _app;
    private IKubernetes? _client;

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        _app = builder.Build();
        _app.Run(HandleAsync);
        await _app.StartAsync();
        var address = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _client = new k8s.Kubernetes(new KubernetesClientConfiguration { Host = address });
    }

    public async Task DisposeAsync()
    {
        _client?.Dispose();
        if (_app is not null)
            await _app.DisposeAsync();
    }

    [Fact]
    public async Task List_UsesTheNamespaceAndLabelSelector_AndDecodesData()
    {
        var source = new KubernetesSecretSource(_client!);

        var secrets = await source.ListAsync("foragent-credentials", "foragent.dev/credential=true", default);

        var (method, path, _) = Assert.Single(_requests);
        Assert.Equal("GET", method);
        Assert.StartsWith("/api/v1/namespaces/foragent-credentials/secrets?", path);
        Assert.Contains("labelSelector=foragent.dev%2Fcredential%3Dtrue", path);
        var secret = Assert.Single(secrets);
        Assert.Equal("bluesky-rocky", secret.Name);
        Assert.Equal("RockBot", secret.Annotation(KubernetesSecretsCredentialBroker.TenantsAnnotation));
        Assert.Equal(Password, Encoding.UTF8.GetString(secret.Data["password"]));
    }

    [Fact]
    public async Task Get_ReturnsNullOn404()
    {
        var source = new KubernetesSecretSource(_client!);

        Assert.Null(await source.GetAsync("foragent-sessions", "session-missing", default));
    }

    [Fact]
    public async Task Create_WritesAnOpaqueSecretWithBase64Data()
    {
        var source = new KubernetesSecretSource(_client!);

        await source.CreateAsync("foragent-sessions", new SecretRecord(
            "session-abc",
            new Dictionary<string, string> { ["foragent.dev/session"] = "true" },
            new Dictionary<string, string> { ["foragent.dev/tenant"] = "t1" },
            new Dictionary<string, byte[]> { ["state"] = Encoding.UTF8.GetBytes("{}") }), default);

        var (method, path, body) = Assert.Single(_requests);
        Assert.Equal("POST", method);
        Assert.StartsWith("/api/v1/namespaces/foragent-sessions/secrets", path);
        using var json = JsonDocument.Parse(body);
        Assert.Equal("Opaque", json.RootElement.GetProperty("type").GetString());
        Assert.Equal("session-abc", json.RootElement.GetProperty("metadata").GetProperty("name").GetString());
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("{}")), json.RootElement.GetProperty("data").GetProperty("state").GetString());
    }

    [Fact]
    public async Task AFailedWrite_NamesOnlyTheSecretAndStatus()
    {
        var source = new KubernetesSecretSource(_client!);
        var secret = new SecretRecord("session-conflict", null, null,
            new Dictionary<string, byte[]> { ["state"] = Encoding.UTF8.GetBytes(Password) }, "1");

        var ex = await Assert.ThrowsAsync<SecretConflictException>(() => source.ReplaceAsync("foragent-sessions", secret, default));

        Assert.Contains("foragent-sessions/session-conflict", ex.Message);
        Assert.Contains("409", ex.Message);
        Assert.Null(ex.InnerException);
        Assert.DoesNotContain(Password, ex.ToString());
        Assert.DoesNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(Password)), ex.ToString());
    }

    [Fact]
    public async Task TheBrokerWiredThroughDI_ResolvesFromTheApi()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ForagentCredentials:Kubernetes:Namespace"] = "foragent-credentials",
        }).Build();
        using var services = new ServiceCollection()
            .AddLogging()
            .AddSingleton(_client!)
            .AddForagentCredentials(configuration)
            .AddForagentKubernetesCredentials(configuration)
            .BuildServiceProvider();

        var cred = await services.GetRequiredService<ICredentialBroker>().ResolveAsync("RockBot", "bluesky-rocky");

        Assert.IsType<KubernetesSecretsCredentialBroker>(services.GetRequiredService<ICredentialCatalog>());
        Assert.Equal(Password, cred.RequireText("password"));
        Assert.Equal(["bsky.app"], cred.AllowedHosts);
    }

    [Fact]
    public void Registration_FailsFastWithoutANamespace()
    {
        var configuration = new ConfigurationBuilder().Build();

        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddForagentKubernetesCredentials(configuration));
        Assert.Throws<InvalidOperationException>(() => new ServiceCollection().AddForagentKubernetesSessions(configuration));
    }

    private async Task HandleAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body);
        var body = await reader.ReadToEndAsync();
        var path = context.Request.Path + context.Request.QueryString;
        _requests.Enqueue((context.Request.Method, path.ToString(), body));
        context.Response.ContentType = "application/json";

        if (context.Request.Method == "GET" && context.Request.Path == "/api/v1/namespaces/foragent-credentials/secrets")
        {
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                apiVersion = "v1",
                kind = "SecretList",
                metadata = new { resourceVersion = "1" },
                items = new[]
                {
                    new
                    {
                        metadata = new
                        {
                            name = "bluesky-rocky",
                            labels = new Dictionary<string, string> { ["foragent.dev/credential"] = "true" },
                            annotations = new Dictionary<string, string>
                            {
                                ["foragent.dev/tenants"] = "RockBot",
                                ["foragent.dev/hosts"] = "bsky.app",
                            },
                        },
                        type = "Opaque",
                        data = new Dictionary<string, string>
                        {
                            ["identifier"] = Convert.ToBase64String(Encoding.UTF8.GetBytes("rocky")),
                            ["password"] = Convert.ToBase64String(Encoding.UTF8.GetBytes(Password)),
                        },
                    },
                },
            }));
            return;
        }
        if (context.Request.Method == "POST")
        {
            context.Response.StatusCode = 201;
            await context.Response.WriteAsync(body);
            return;
        }
        if (context.Request.Method == "PUT")
        {
            context.Response.StatusCode = 409;
            await context.Response.WriteAsync("""{"kind":"Status","apiVersion":"v1","status":"Failure","reason":"Conflict","code":409}""");
            return;
        }
        context.Response.StatusCode = 404;
        await context.Response.WriteAsync("""{"kind":"Status","apiVersion":"v1","status":"Failure","reason":"NotFound","code":404}""");
    }
}
