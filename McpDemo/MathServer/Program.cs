using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Server;
using System.ComponentModel;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.AddConsole(o => o.LogToStandardErrorThreshold = LogLevel.Trace);

builder.Services
    .AddMcpServer()
    .WithStdioServerTransport()
    .WithToolsFromAssembly();

await builder.Build().RunAsync();

[McpServerToolType]
public static class MathTools
{
    [McpServerTool(Name = "add"), Description("Adds two numbers.")]
    public static double Add(double a, double b) => a + b;

    [McpServerTool(Name = "multiply"), Description("Multiplies two numbers.")]
    public static double Multiply(double a, double b) => a * b;
}