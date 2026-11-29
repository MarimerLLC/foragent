using System.Text.Json;
using Foragent.Browser;
using Foragent.Capabilities;
using Foragent.Capabilities.Forms;
using Foragent.Credentials;
using Xunit;

namespace Foragent.Agent.Tests.Forms;

/// <summary>
/// The form tools reuse the session an earlier browser_task signed in with
/// under the same <c>credentialId</c> (spec §6.5), read-only: they never log
/// in and never save.
/// </summary>
public class FormSessionReuseTests
{
    private const string CredentialId = "forms-login";
    private const string Saved = """{"cookies":[{"name":"signed-in"}]}""";

    private static TestCredentialBroker Credentials() => new(CredentialReference.FromText(
        CredentialId, "username-password", new Dictionary<string, string> { ["password"] = "x" }));

    [Fact]
    public async Task LearnFormSchema_LoadsTheSavedSession()
    {
        var saved = TestStores.SavedSessions();
        await saved.SaveAsync(TestCaller.Default.TenantId, CredentialId, Saved);
        var (cap, factory, _) = LearnFormSchemaCapabilityTests.Build(saved, Credentials());
        factory.PageResponder = (_, _) => Task.FromResult<IBrowserPage>(new StubBrowserPage
        {
            FormScan = LearnFormSchemaCapabilityTests.SampleScan(),
        });
        var (input, error) = LearnFormSchemaInput.Create("https://example.com/contact", ["example.com"], credentialId: CredentialId);
        Assert.Null(error);

        var outcome = await cap.ExecuteAsync(input!, TestCaller.Default, NullTaskInteraction.Instance, default);

        Assert.False(outcome.IsError, outcome.Error);
        Assert.Equal(Saved, Assert.Single(factory.StorageStates));
    }

    [Fact]
    public async Task LearnFormSchema_DoesNotLoadAnotherTenantsSession()
    {
        var saved = TestStores.SavedSessions();
        await saved.SaveAsync("other-tenant", CredentialId, Saved);
        var (cap, factory, _) = LearnFormSchemaCapabilityTests.Build(saved, Credentials());
        factory.PageResponder = (_, _) => Task.FromResult<IBrowserPage>(new StubBrowserPage
        {
            FormScan = LearnFormSchemaCapabilityTests.SampleScan(),
        });
        var (input, _) = LearnFormSchemaInput.Create("https://example.com/contact", ["example.com"], credentialId: CredentialId);

        await cap.ExecuteAsync(input!, TestCaller.Default, NullTaskInteraction.Instance, default);

        Assert.Null(Assert.Single(factory.StorageStates));
    }

    [Fact]
    public async Task ExecuteFormBatch_LoadsTheSavedSession_AndNeverSavesOne()
    {
        var saved = TestStores.SavedSessions();
        await saved.SaveAsync(TestCaller.Default.TenantId, CredentialId, Saved);
        var (cap, factory, _, _) = ExecuteFormBatchCapabilityTests.BuildWithConfirmation(
            TestConfirmation.Create(), saved, Credentials());
        factory.PageResponder = (_, _) => Task.FromResult<IBrowserPage>(ExecuteFormBatchCapabilityTests.SubmittingPage());
        factory.ExportedState = """{"cookies":[{"name":"changed"}]}""";
        var (input, error) = ExecuteFormBatchInput.Create(
            schemaRef: null,
            schema: JsonSerializer.SerializeToElement(ExecuteFormBatchCapabilityTests.SampleSchema(), FormSchema.SerializerOptions),
            rows: [JsonSerializer.SerializeToElement(new Dictionary<string, string> { ["email"] = "a@example.com" })],
            allowedHosts: ["example.com"],
            credentialId: CredentialId);
        Assert.Null(error);

        var outcome = await cap.ExecuteAsync(input!, TestCaller.Default, new ProgressCapture(), default);

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Equal(Saved, Assert.Single(factory.StorageStates));
        Assert.Equal(Saved, (await saved.LoadAsync(TestCaller.Default.TenantId, CredentialId))?.Json);
    }
}
