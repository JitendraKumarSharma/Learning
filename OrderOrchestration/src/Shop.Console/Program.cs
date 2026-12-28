using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shop.Agents;
using Shop.Inventory;
using Shop.Notifications;
using Shop.Products;

var builder = Host.CreateApplicationBuilder(args);
builder.Logging.ClearProviders(); // keeps the chat clean; the API logs errors
if (Environment.GetEnvironmentVariable("OLLAMA_CHAT_MODEL") is { Length: > 0 } model)
    builder.Configuration["Ollama:ChatModel"] = model;
builder.Services.AddShop(builder.Configuration);

using var host = builder.Build();
await host.StartAsync();
var runs = host.Services.GetRequiredService<RunService>();
var store = host.Services.GetRequiredService<IRunStore>();
var emailOptions = host.Services.GetRequiredService<EmailOptions>();

Console.Write("Your email: ");
var email = Console.ReadLine();

Console.WriteLine(emailOptions.SendsRealMail
    ? "Emails will be sent over SMTP."
    : $"No SMTP server set: emails are saved in '{Path.GetFullPath(emailOptions.PickupDirectory)}'.");
Console.WriteLine("Ask a question or order something, for example \"order 2 abc and 3 xyz\". " +
    "Also: \"list\", \"new\" (new conversation), \"exit\".");

string? conversation = null;
while (true)
{
    Console.Write("\n> ");
    var prompt = Console.ReadLine()?.Trim();
    if (prompt is null || prompt.Equals("exit", StringComparison.OrdinalIgnoreCase)) break;
    if (prompt.Equals("new", StringComparison.OrdinalIgnoreCase)) { conversation = null; continue; }
    if (prompt.Equals("list", StringComparison.OrdinalIgnoreCase))
    {
        var inventory = host.Services.GetRequiredService<IInventoryService>();
        foreach (var p in host.Services.GetRequiredService<IProductService>().GetAvailableProducts())
            Console.WriteLine($"  {p.Name,-16} INR {p.Price,10:N2}   stock: {inventory.GetAvailable(p.Code)}");
        continue;
    }

    var (run, error) = runs.Submit(prompt, email, conversation);
    if (run is null) { Console.WriteLine("  " + error); continue; }
    conversation = run.ConversationId;

    // Show the steps while the agents work.
    var finished = runs.WaitAsync(run);
    var shown = 0;
    bool done;
    do
    {
        done = await Task.WhenAny(finished, Task.Delay(300)) == finished;
        foreach (var step in store.Get(run.Id)!.Steps.Skip(shown))
        {
            Console.WriteLine($"  [{step.Agent}] {step.Tool} {step.Input}");
            shown++;
        }
    } while (!done);

    var reply = (await finished).Reply!;
    foreach (var message in reply.Messages) Console.WriteLine("  " + message);
    if (reply.ConfirmPrompt is not null) Console.WriteLine("  Type \"yes\" to place this order, or \"no\" to cancel it.");
}
await host.StopAsync();
