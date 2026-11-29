using System.Text.Json;
using Foragent.Capabilities;
using Foragent.Capabilities.Forms;
using Foragent.Credentials;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RockBot.Host;
using Xunit;

namespace Foragent.Browser.Tests;

/// <summary>
/// Step 8 end-to-end: drive <c>learn_form_schema</c> + <c>execute_form_batch</c>
/// against a real Kestrel-hosted form with real Chromium. No LLM required —
/// the form has no select/radio fields, so the <see cref="FormSchemaEnricher"/>
/// short-circuits without calling a chat client.
/// </summary>
[Collection("Playwright")]
public class FormCapabilitiesIntegrationTests(TestPageServerFixture fixture)
{
    [Fact]
    public async Task LearnThenExecute_SubmitsRowsAgainstRealForm()
    {
        var submissions = new List<string>();
        await using var server = await StartSiteAsync(app =>
        {
            app.MapGet("/contact", () => Results.Content("""
                <!doctype html><html><head><title>Contact</title></head>
                <body>
                  <h1>Contact us</h1>
                  <form id="contact" method="post" action="/submit">
                    <label for="email-input">Email</label>
                    <input id="email-input" name="email" type="email" required maxlength="120">
                    <label for="msg">Message</label>
                    <textarea id="msg" name="message" maxlength="1000"></textarea>
                    <button id="submit" type="submit">Send</button>
                  </form>
                </body></html>
                """, "text/html"));
            app.MapPost("/submit", async (HttpContext ctx) =>
            {
                var form = await ctx.Request.ReadFormAsync();
                submissions.Add($"{form["email"]}|{form["message"]}");
                return Results.Content("""
                    <!doctype html><html><head><title>Thanks</title></head>
                    <body><p class="thanks">Message received.</p></body></html>
                    """, "text/html");
            });
        });

        var skills = new InMemorySkillStore();
        var learn = BuildLearn(skills);

        var (learnInput, learnError) = LearnFormSchemaInput.Create($"{server.BaseUrl}/contact", ["127.0.0.1"]);
        Assert.Null(learnError);
        var learnOutcome = await learn.ExecuteAsync(
            learnInput!, AnonymousCallerContext.Instance, NullTaskInteraction.Instance, CancellationToken.None);

        Assert.False(learnOutcome.IsError, learnOutcome.Error);
        Assert.Equal("done", learnOutcome.Value!.Status);
        var skillName = learnOutcome.Value.SkillName;
        Assert.True(skills.HasResource(skillName, "schema.json"));

        // Schema round-trips to the shape execute_form_batch expects.
        var resourceJson = skills.GetResource(skillName, "schema.json")!;
        var schema = FormSchema.Deserialize(resourceJson);
        Assert.Contains(schema.Fields, f => f.Name == "email" && f.Type == FormFieldType.Email && f.Required);
        Assert.Contains(schema.Fields, f => f.Name == "message" && f.Type == FormFieldType.TextArea);
        Assert.Equal("#submit", schema.SubmitSelector);

        var execute = BuildExecute(skills);
        var (executeInput, executeError) = ExecuteFormBatchInput.Create(
            schemaRef: skillName,
            schema: null,
            rows:
            [
                Row("""{"email":"a@example.com","message":"hello"}"""),
                Row("""{"email":"b@example.com","message":"world"}""")
            ],
            allowedHosts: ["127.0.0.1"],
            successIndicator: ".thanks");
        Assert.Null(executeError);
        var interaction = new ApprovingInteraction();
        var executeOutcome = await execute.ExecuteAsync(
            executeInput!, AnonymousCallerContext.Instance, interaction, CancellationToken.None);

        Assert.False(executeOutcome.IsError, executeOutcome.Error);
        // One confirmation for the batch, before any submission, showing the
        // first row under the form's own labels.
        var asked = Assert.Single(interaction.Requests);
        Assert.Equal(2, asked.RowCount);
        Assert.Contains(asked.Fields, f => f.Label == "Email" && f.Value == "a@example.com");
        Assert.Equal("done", executeOutcome.Value!.Status);
        Assert.Equal(2, executeOutcome.Value.SuccessCount);
        Assert.Equal(2, submissions.Count);
        Assert.Equal("a@example.com|hello", submissions[0]);
        Assert.Equal("b@example.com|world", submissions[1]);
    }

    private LearnFormSchemaCapability BuildLearn(InMemorySkillStore skills)
    {
        var enricher = new FormSchemaEnricher(
            new UnreachableChatClient(), NullLogger<FormSchemaEnricher>.Instance);
        return new LearnFormSchemaCapability(
            fixture.Factory,
            new NoCredentialBroker(),
            enricher,
            skills,
            new InMemoryStorageStateStore(Options.Create(new StorageStateOptions())),
            NullLogger<LearnFormSchemaCapability>.Instance);
    }

    private ExecuteFormBatchCapability BuildExecute(InMemorySkillStore skills)
    {
        var (gate, store, _, saved) = BrowserTestConfirmation.CreateAll();
        return new(
            fixture.Factory,
            new NoCredentialBroker(),
            skills,
            gate,
            store,
            saved,
            NullLogger<ExecuteFormBatchCapability>.Instance);
    }

    private static JsonElement Row(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.Clone();
    }

    private static async Task<SiteHost> StartSiteAsync(Action<WebApplication> configure)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddRoutingCore();
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.UseRouting();
        configure(app);
        await app.StartAsync();
        var addresses = app.Services
            .GetRequiredService<Microsoft.AspNetCore.Hosting.Server.IServer>()
            .Features.Get<Microsoft.AspNetCore.Hosting.Server.Features.IServerAddressesFeature>()!
            .Addresses;
        return new SiteHost(app, addresses.First().TrimEnd('/'));
    }

    private sealed record SiteHost(WebApplication App, string BaseUrl) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync() => await App.DisposeAsync();
    }

    private sealed class NoCredentialBroker : ICredentialBroker
    {
        public Task<CredentialReference> ResolveAsync(string tenantId, string id, CancellationToken ct = default) =>
            throw new CredentialNotFoundException(id);
    }

    private sealed class InMemorySkillStore : ISkillStore
    {
        private readonly Dictionary<string, Skill> _skills = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Dictionary<string, string>> _resources = new(StringComparer.Ordinal);

        public Task SaveAsync(Skill skill)
        {
            _skills[skill.Name] = skill;
            return Task.CompletedTask;
        }

        public Task SaveAsync(Skill skill, IReadOnlyList<SkillResourceInput>? resources)
        {
            if (resources is null || resources.Count == 0)
            {
                _skills[skill.Name] = skill;
                return Task.CompletedTask;
            }
            var manifest = resources.Select(r => new SkillResource(r.Filename, r.Type, r.Description)).ToList();
            _skills[skill.Name] = skill with { Manifest = manifest };
            _resources[skill.Name] = resources.ToDictionary(r => r.Filename, r => r.Content, StringComparer.Ordinal);
            return Task.CompletedTask;
        }

        public Task<string?> GetResourceAsync(string skillName, string filename) =>
            Task.FromResult(_resources.TryGetValue(skillName, out var bundle) && bundle.TryGetValue(filename, out var c) ? c : null);

        public Task<Skill?> GetAsync(string name) =>
            Task.FromResult(_skills.TryGetValue(name, out var s) ? s : null);

        public Task<IReadOnlyList<Skill>> ListAsync() =>
            Task.FromResult<IReadOnlyList<Skill>>([.. _skills.Values]);

        public Task DeleteAsync(string name)
        {
            _skills.Remove(name);
            _resources.Remove(name);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<Skill>> SearchAsync(
            string query, int maxResults, CancellationToken cancellationToken = default, float[]? queryEmbedding = null) =>
            Task.FromResult<IReadOnlyList<Skill>>([]);

        public bool HasResource(string skillName, string filename) =>
            _resources.TryGetValue(skillName, out var bundle) && bundle.ContainsKey(filename);

        public string? GetResource(string skillName, string filename) =>
            _resources.TryGetValue(skillName, out var bundle) && bundle.TryGetValue(filename, out var c) ? c : null;
    }

    private sealed class UnreachableChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> chatMessages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException(
                "The enricher should not call an LLM for forms without select/radio fields.");

#pragma warning disable CS1998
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
}
