//using System;
//using System.Collections.Generic;
//using System.Text;

//namespace OrderFunctions.Services
//{
//    internal class IEmailSender
//    {
//    }
//}
using Azure;
using Azure.Communication.Email;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace OrderFunctions.Services;

public interface IEmailSender
{
    Task SendAsync(string to, string subject, string htmlBody);
}

public class LogEmailSender : IEmailSender
{
    private readonly ILogger<LogEmailSender> _logger;
    public LogEmailSender(ILogger<LogEmailSender> logger) => _logger = logger;

    public Task SendAsync(string to, string subject, string htmlBody)
    {
        _logger.LogInformation("EMAIL (log mode) To: {To} | Subject: {Subject} | Body: {Body}", to, subject, htmlBody);
        return Task.CompletedTask;
    }
}

public class AcsEmailSender : IEmailSender
{
    private readonly EmailClient _client;
    private readonly string _from;

    public AcsEmailSender(IConfiguration config)
    {
        _client = new EmailClient(config["AcsConnection"]!);
        _from = config["EmailSender"]!;
    }

    public async Task SendAsync(string to, string subject, string htmlBody)
    {
        // WaitUntil.Completed waits for the send result, so a failure throws and the message is retried.
        await _client.SendAsync(WaitUntil.Completed, _from, to, subject, htmlBody);
    }
}