// Minimal MCP client for Foragent: connects, lists the tools with their
// annotations, reads the credential-id catalog, and runs one browser_task as
// an MCP task (falling back to a plain call when the server doesn't run it as
// a task).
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

await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
{
    Endpoint = endpoint,
    TransportMode = HttpTransportMode.StreamableHttp,
    AdditionalHeaders = new Dictionary<string, string> { ["X-Api-Key"] = apiKey },
}));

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
