// Minimal MCP client for Foragent: connects, lists the tools with their
// annotations, reads the credential-id catalog, and runs one browser_task as
// an MCP task (falling back to a plain call when the server doesn't run it as
// a task). Confirmation questions are answered on the console (y/n), so an
// intent that posts or submits something can be approved. When Foragent
// needs a human for a captcha, 2FA or login step, it sends a URL-mode
// elicitation: the sample prints the link to its live view, and you finish
// the step in your own browser.
//
//   dotnet run --project samples/Foragent.Sample.Console -- [endpoint] [intent] [allowedHost] [url]
//
// Defaults: endpoint http://localhost:5203/mcp (the Foragent.Agent launch
// profile), and a page-title lookup on example.com. The API key comes from
// FORAGENT_API_KEY; it must match an ApiKeys:{key}:CallerId entry in
// Foragent's configuration.

using System.Text.Json;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

var endpoint = new Uri(args.ElementAtOrDefault(0) ?? "http://localhost:5203/mcp");
var intent = args.ElementAtOrDefault(1) ?? "Report the page title as the result.";
var allowedHost = args.ElementAtOrDefault(2) ?? "example.com";
var url = args.ElementAtOrDefault(3) ?? "https://example.com/";

var apiKey = Environment.GetEnvironmentVariable("FORAGENT_API_KEY");
if (string.IsNullOrWhiteSpace(apiKey))
{
    Console.Error.WriteLine("Set FORAGENT_API_KEY to a key configured in Foragent's ApiKeys section.");
    return 1;
}

// Foragent asks a human to confirm before anything consequential (posting,
// sending, submitting). This handler answers its confirmation form on the
// console: it prints what Foragent is about to do and reads y/n. Without an
// elicitation handler, a consequential step comes back 'rejected'.
//
// A takeover is a URL-mode elicitation. An SDK client advertises form mode
// only unless it asks for URL mode too, hence Capabilities below. The link
// is a one-time capability: whoever opens it first controls Foragent's
// browser, so it goes to the human, never into a log or a model.
var options = new McpClientOptions
{
    Capabilities = new ClientCapabilities
    {
        Elicitation = new ElicitationCapability { Form = new(), Url = new() },
    },
    Handlers = new McpClientHandlers
    {
        ElicitationHandler = (request, ct) =>
        {
            Console.WriteLine();
            if (request?.Mode == "url")
            {
                Console.WriteLine(request.Message);
                Console.WriteLine($"Open this link in your browser: {request.Url}");
                Console.Write("Press Enter once you've opened it (or type n to decline): ");
                var declined = Console.ReadLine()?.Trim().StartsWith("n", StringComparison.OrdinalIgnoreCase) == true;
                return ValueTask.FromResult(new ElicitResult { Action = declined ? "decline" : "accept" });
            }

            Console.WriteLine(request?.Message);
            Console.Write("Approve? [y/N] ");
            var approve = Console.ReadLine()?.Trim().StartsWith("y", StringComparison.OrdinalIgnoreCase) == true;
            return ValueTask.FromResult(new ElicitResult
            {
                Action = "accept",
                Content = new Dictionary<string, JsonElement>
                {
                    ["decision"] = JsonSerializer.SerializeToElement(approve ? "approve" : "reject"),
                },
            });
        },
    },
};

await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = endpoint,
    TransportMode = HttpTransportMode.StreamableHttp,
    AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = apiKey },
}), options);

Console.WriteLine($"Connected to {client.ServerInfo?.Name} {client.ServerInfo?.Version}");
Console.WriteLine();

foreach (var tool in await client.ListToolsAsync())
{
    var a = tool.ProtocolTool.Annotations;
    Console.WriteLine($"  {tool.Name,-20} readOnly={a?.ReadOnlyHint} destructive={a?.DestructiveHint}");
}
Console.WriteLine();

var credentials = await client.ReadResourceAsync("foragent://credentials");
Console.WriteLine("Credential ids: " + (credentials.Contents.FirstOrDefault() as TextResourceContents)?.Text);
Console.WriteLine();

var call = new CallToolRequestParams
{
    Name = "browser_task",
    Arguments = new Dictionary<string, JsonElement>
    {
        ["intent"] = JsonSerializer.SerializeToElement(intent),
        ["allowedHosts"] = JsonSerializer.SerializeToElement(new[] { allowedHost }),
        ["url"] = JsonSerializer.SerializeToElement(url),
    },
};

Console.WriteLine($"browser_task: {intent}");
var result = await client.CallToolWithPollingAsync(call, 500);

var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(b => b.Text));
Console.WriteLine(result.IsError == true ? $"Error: {text}" : text);
return result.IsError == true ? 2 : 0;
