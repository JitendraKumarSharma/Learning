using Microsoft.Azure.Functions.Worker;
using Microsoft.Azure.Functions.Worker.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using OrderFunctions.Services;

var builder = FunctionsApplication.CreateBuilder(args);

builder.ConfigureFunctionsWebApplication();

builder.Services.AddSingleton<OrderRepository>();

builder.Services.AddSingleton<IEmailSender>(sp =>
    sp.GetRequiredService<IConfiguration>()["EmailMode"] == "Acs"
        ? ActivatorUtilities.CreateInstance<AcsEmailSender>(sp)
        : ActivatorUtilities.CreateInstance<LogEmailSender>(sp));

builder.Build().Run();