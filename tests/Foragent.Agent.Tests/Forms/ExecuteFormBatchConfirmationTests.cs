using System.Text.Json;
using Foragent.Capabilities;
using Foragent.Capabilities.Confirmation;
using Foragent.Capabilities.Forms;
using Xunit;

namespace Foragent.Agent.Tests.Forms;

/// <summary>
/// execute_form_batch asks once per batch, before anything is submitted
/// (spec §5.7 item 3), and submits nothing unless approved.
/// </summary>
public class ExecuteFormBatchConfirmationTests
{
    private static FormSchema SchemaWithPassword() => ExecuteFormBatchCapabilityTests.SampleSchema() with
    {
        Fields =
        [
            .. ExecuteFormBatchCapabilityTests.SampleSchema().Fields,
            new FormField("pin", FormFieldType.Password, "input[name=\"pin\"]", Label: "PIN"),
        ],
    };

    private static ExecuteFormBatchInput Input(int rows, string? confirm = null, string? sessionRef = null)
    {
        var rowElements = Enumerable.Range(0, rows)
            .Select(i => JsonSerializer.SerializeToElement(new Dictionary<string, string>
            {
                ["email"] = $"user{i}@example.com",
                ["message"] = $"hello {i}",
                ["pin"] = $"secret-pin-{i}",
            }))
            .ToList();
        var (input, error) = ExecuteFormBatchInput.Create(
            schemaRef: null,
            schema: JsonSerializer.SerializeToElement(SchemaWithPassword(), FormSchema.SerializerOptions),
            rows: rowElements,
            allowedHosts: ["example.com"],
            confirm: confirm,
            sessionRef: sessionRef);
        Assert.Null(error);
        return input!;
    }

    [Fact]
    public async Task OneConfirmationPerBatch_FirstRowAndCount_PasswordMasked()
    {
        var (cap, factory, _, _) = ExecuteFormBatchCapabilityTests.BuildWithConfirmation(TestConfirmation.Create());
        var pages = new List<StubBrowserPage>();
        factory.PageResponder = (_, _) =>
        {
            var page = ExecuteFormBatchCapabilityTests.SubmittingPage();
            pages.Add(page);
            return Task.FromResult<Browser.IBrowserPage>(page);
        };
        var interaction = new ScriptedTaskInteraction { ActionsProbe = () => [.. pages.SelectMany(p => p.Actions)] };

        var outcome = await cap.ExecuteAsync(Input(3), TestCaller.Default, interaction, default);

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Equal(3, outcome.Value.SuccessCount);
        var request = Assert.Single(interaction.Requests);
        Assert.Equal("execute_form_batch", request.Tool);
        Assert.Equal(3, request.RowCount);
        Assert.Equal("example.com", request.TargetUrl!.Host);
        var fields = request.Fields.ToDictionary(f => f.Label);
        Assert.Equal("user0@example.com", fields["Email"].Value);
        Assert.Equal(ConfirmationField.MaskedValue, fields["PIN"].Value);
        Assert.DoesNotContain(request.Fields, f => f.Value.Contains("secret-pin"));
        // Nothing was opened or submitted before the answer.
        Assert.Empty(Assert.Single(interaction.ActionsWhenAsked));
    }

    [Theory]
    [InlineData(ConfirmationOutcome.Rejected, "rejected")]
    [InlineData(ConfirmationOutcome.Unavailable, "rejected")]
    public async Task NotApproved_SubmitsNothing(ConfirmationOutcome answer, string status)
    {
        var (cap, factory, _, _) = ExecuteFormBatchCapabilityTests.BuildWithConfirmation(TestConfirmation.Create());
        var opened = 0;
        factory.PageResponder = (_, _) =>
        {
            opened++;
            return Task.FromResult<Browser.IBrowserPage>(ExecuteFormBatchCapabilityTests.SubmittingPage());
        };

        var outcome = await cap.ExecuteAsync(Input(4), TestCaller.Default, new ScriptedTaskInteraction(answer), default);

        Assert.False(outcome.IsError);
        Assert.Equal(status, outcome.Value!.Status);
        Assert.Equal(0, outcome.Value.SuccessCount);
        Assert.Equal(4, outcome.Value.Pending);
        Assert.Empty(outcome.Value.Rows);
        Assert.NotNull(outcome.Value.Error);
        Assert.Equal(0, opened);
    }

    [Fact]
    public async Task TimedOut_IsSuspended_AndResumable()
    {
        var confirmation = TestConfirmation.Create(holdTimeout: TimeSpan.FromMilliseconds(50));
        var (cap, factory, _, store) = ExecuteFormBatchCapabilityTests.BuildWithConfirmation(confirmation);
        factory.PageResponder = (_, _) => Task.FromResult<Browser.IBrowserPage>(ExecuteFormBatchCapabilityTests.SubmittingPage());

        var suspended = await cap.ExecuteAsync(
            Input(2), TestCaller.Default, new ScriptedTaskInteraction { Answer = ScriptedTaskInteraction.NeverAnswer }, default);

        Assert.Equal("suspended", suspended.Value!.Status);
        Assert.Equal(2, suspended.Value.Pending);
        var sessionRef = Assert.IsType<string>(suspended.Value.SessionRef);
        Assert.Equal(factory.ExportedState, store.TryGet(TestCaller.Default.TenantId, sessionRef));

        var resumed = await cap.ExecuteAsync(Input(2, sessionRef: sessionRef), TestCaller.Default, new ScriptedTaskInteraction(), default);

        Assert.Equal("done", resumed.Value!.Status);
        Assert.Equal(factory.ExportedState, factory.StorageStates[^1]);
    }

    [Fact]
    public async Task UnknownOrOtherTenantSessionRef_IsAnError()
    {
        var confirmation = TestConfirmation.Create();
        var (cap, factory, _, store) = ExecuteFormBatchCapabilityTests.BuildWithConfirmation(confirmation);
        var othersRef = store.Save("other-tenant", "{}");

        foreach (var sessionRef in new[] { "nope", othersRef })
        {
            var outcome = await cap.ExecuteAsync(Input(1, sessionRef: sessionRef), TestCaller.Default, new ScriptedTaskInteraction(), default);
            Assert.True(outcome.IsError);
            Assert.Equal(Capabilities.BrowserTask.BrowserTaskCapability.UnknownSessionRefError, outcome.Error);
        }
        Assert.Equal(0, factory.SessionsCreated);
    }

    [Fact]
    public async Task PolicyNever_DoesNotAsk()
    {
        var (cap, factory, _, _) = ExecuteFormBatchCapabilityTests.BuildWithConfirmation(TestConfirmation.Create());
        factory.PageResponder = (_, _) => Task.FromResult<Browser.IBrowserPage>(ExecuteFormBatchCapabilityTests.SubmittingPage());
        var interaction = new ScriptedTaskInteraction(ConfirmationOutcome.Rejected);

        var outcome = await cap.ExecuteAsync(Input(1, confirm: "never"), TestCaller.Default, interaction, default);

        Assert.Equal("done", outcome.Value!.Status);
        Assert.Empty(interaction.Requests);
    }

    [Fact]
    public void InvalidConfirm_IsAnInputError()
    {
        var (input, error) = ExecuteFormBatchInput.Create(
            "sites/x/forms/y", null, [JsonSerializer.SerializeToElement(new { a = 1 })], ["example.com"], confirm: "maybe");
        Assert.Null(input);
        Assert.Contains("confirm", error);
    }
}
