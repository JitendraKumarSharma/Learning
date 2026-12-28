using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Configuration;

namespace Shop.Notifications;

/// <summary>The only source of email settings, for every entry point.</summary>
public sealed class EmailOptions
{
    /// <summary>Names the user-secrets store that holds Email:Password, outside the project folder.</summary>
    public const string SecretsId = "order-orchestration";

    /// <summary>The sender of every mail, and the SMTP login.</summary>
    public string Address { get; set; } = "orders@shop.example";

    /// <summary>Leave empty to write .eml files to PickupDirectory instead of sending.</summary>
    public string? SmtpHost { get; set; }
    public int SmtpPort { get; set; } = 587;
    public string? Password { get; set; }
    public string PickupDirectory { get; set; } = "outbox";

    public bool SendsRealMail => !string.IsNullOrWhiteSpace(SmtpHost);

    /// <summary>False if mail should be sent for real but the password is missing.</summary>
    public bool IsComplete => !SendsRealMail || !string.IsNullOrWhiteSpace(Password);

    /// <summary>Reads emailsettings.json, then the password from user secrets. Email__* environment variables win.</summary>
    public static EmailOptions Load() => new ConfigurationBuilder()
        .SetBasePath(AppContext.BaseDirectory)
        .AddJsonFile("emailsettings.json")
        .AddUserSecrets(SecretsId)
        .AddEnvironmentVariables()
        .Build()
        .GetRequiredSection("Email").Get<EmailOptions>()!;
}

public interface IEmailSender
{
    Task SendAsync(string to, string subject, string body, CancellationToken ct = default);
}

// System.Net.Mail keeps this sample free of NuGet packages. Microsoft recommends
// MailKit for new production code; only this class would need to change.
public sealed class SmtpEmailSender(EmailOptions options) : IEmailSender
{
    public async Task SendAsync(string to, string subject, string body, CancellationToken ct = default)
    {
        if (!options.IsComplete)
            throw new InvalidOperationException("Email:Password is not set. Run: dotnet user-secrets set " +
                $"\"Email:Password\" \"<app password>\" --id {EmailOptions.SecretsId}");

        using var message = new MailMessage(options.Address, to, subject, body);
        using var client = new SmtpClient();

        if (options.SendsRealMail)
        {
            client.Host = options.SmtpHost!;
            client.Port = options.SmtpPort;
            client.EnableSsl = true;
            client.Credentials = new NetworkCredential(options.Address, options.Password);
        }
        else
        {
            var folder = Path.GetFullPath(options.PickupDirectory);
            Directory.CreateDirectory(folder);
            client.DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory;
            client.PickupDirectoryLocation = folder;
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        await client.SendMailAsync(message, timeout.Token);
    }
}
