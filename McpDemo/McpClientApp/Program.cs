using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using OllamaSharp;

// ---- 1. Locate the server projects (solution folder) ----
var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));

var servers = new Dictionary<string, string>
{
    ["Weather"] = Path.Combine(root, "WeatherServer"),
    ["Math"] = Path.Combine(root, "MathServer")
};

// ---- 2. Connect to every MCP server and gather all their tools ----
var clients = new List<McpClient>();
var tools = new List<AITool>();

foreach (var (name, path) in servers)
{
    var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
    {
        Name = name,
        Command = "dotnet",
        Arguments = ["run", "--no-build", "--project", path]
    }));

    clients.Add(client);

    foreach (var tool in await client.ListToolsAsync())
    {
        tools.Add(tool);   // McpClientTool is an AIFunction, so the LLM can call it directly
        Console.WriteLine($"[{name}] tool: {tool.Name}");
    }
}

// ---- 3. Create the LLM client with automatic tool calling ----
IChatClient chat = new ChatClientBuilder(
        new OllamaApiClient(new Uri("http://localhost:11434"), "llama3.2"))
    .UseFunctionInvocation()
    .Build();

var options = new ChatOptions { Tools = tools };
var history = new List<ChatMessage>
{
    new(ChatRole.System, "You are a helpful assistant. Use the available tools when they help.")
};

// ---- 4. Chat loop ----
Console.WriteLine("\nAsk something (type 'exit' to quit). Try: What's the weather in Delhi, and what is 12 x 8?\n");

while (true)
{
    Console.Write("You: ");
    var input = Console.ReadLine();
    if (string.IsNullOrWhiteSpace(input) || input.Trim().ToLower() == "exit") break;

    history.Add(new ChatMessage(ChatRole.User, input));

    var response = await chat.GetResponseAsync(history, options);
    history.AddMessages(response);   // keep tool calls and results in context

    Console.WriteLine($"AI: {response.Text}\n");
}

foreach (var c in clients) await c.DisposeAsync();