using System.Text;
using System.Text.Json;
using Foragent.Capabilities.Confirmation;
using ModelContextProtocol.Protocol;

namespace Foragent.Agent.Mcp;

/// <summary>
/// Maps a <see cref="ConfirmationRequest"/> to a form-mode elicitation and
/// its answer back to a <see cref="ConfirmationOutcome"/>. The message shows
/// the concrete payload (action, summary, page, values, row count); masked
/// values arrive already masked. The form has one required choice, so a
/// client can't approve by accident with an empty form.
/// </summary>
internal static class ConfirmationElicitation
{
    /// <summary>The form's single field, and the MRTR input key.</summary>
    public const string DecisionKey = "decision";

    public const string Approve = "approve";
    public const string Reject = "reject";

    public static ElicitRequestParams Build(ConfirmationRequest request) => new()
    {
        Message = BuildMessage(request),
        RequestedSchema = new ElicitRequestParams.RequestSchema
        {
            Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
            {
                [DecisionKey] = new ElicitRequestParams.TitledSingleSelectEnumSchema
                {
                    Title = "Decision",
                    Description = "Approve to let Foragent do this now; reject to stop without doing it.",
                    OneOf =
                    [
                        new ElicitRequestParams.EnumSchemaOption { Const = Approve, Title = "Approve" },
                        new ElicitRequestParams.EnumSchemaOption { Const = Reject, Title = "Reject" },
                    ],
                },
            },
            Required = [DecisionKey],
        },
    };

    /// <summary>
    /// Only an accepted form whose decision is <see cref="Approve"/> approves;
    /// decline, cancel, a missing answer or anything else rejects.
    /// </summary>
    public static ConfirmationOutcome Parse(ElicitResult? result) =>
        result is { Action: "accept" }
        && result.Content?.TryGetValue(DecisionKey, out var value) == true
        && value.ValueKind == JsonValueKind.String
        && string.Equals(value.GetString(), Approve, StringComparison.Ordinal)
            ? ConfirmationOutcome.Approved
            : ConfirmationOutcome.Rejected;

    private static string BuildMessage(ConfirmationRequest request)
    {
        var sb = new StringBuilder();
        sb.Append("Foragent is about to: ").AppendLine(request.Action);
        if (!string.IsNullOrWhiteSpace(request.Summary))
            sb.AppendLine(request.Summary);
        if (request.TargetUrl is { } url)
            sb.Append("Page: ").AppendLine(DisplayUrl(url));
        if (request.RowCount is { } rows)
            sb.Append("Rows: ").Append(rows).AppendLine();
        if (request.Fields.Count > 0)
        {
            sb.AppendLine(request.RowCount is > 1 ? "Values (first row):" : "Values:");
            foreach (var field in request.Fields)
                sb.Append("  ").Append(field.Label).Append(": ").AppendLine(Shorten(field.Value, 500));
        }
        sb.Append("This can't be undone. Approve?");
        return sb.ToString();
    }

    /// <summary>The URL without user info, which can carry credentials.</summary>
    internal static string DisplayUrl(Uri url)
    {
        if (!url.IsAbsoluteUri || string.IsNullOrEmpty(url.UserInfo))
            return url.ToString();
        return new UriBuilder(url) { UserName = "", Password = "" }.Uri.ToString();
    }

    private static string Shorten(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
