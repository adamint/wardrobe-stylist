using Azure;
using Azure.Communication.Email;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cloakroom;

public sealed record OutgoingEmail(string To, string Subject, string Text, string Html, IReadOnlyDictionary<string, string>? Headers = null);

public interface IEmailSender
{
    Task SendAsync(OutgoingEmail email, CancellationToken ct);
}

// Azure Communication Services Email, signed in with the app's managed identity.
public sealed class AcsEmailSender(EmailClient client, string sender) : IEmailSender
{
    public async Task SendAsync(OutgoingEmail email, CancellationToken ct)
    {
        var message = new EmailMessage(sender, email.To, new EmailContent(email.Subject) { PlainText = email.Text, Html = email.Html })
        {
            UserEngagementTrackingDisabled = true,
        };
        foreach (var (name, value) in email.Headers ?? new Dictionary<string, string>()) message.Headers[name] = value;
        await client.SendAsync(WaitUntil.Started, message, ct);
    }
}

// Local runs only, when no sender is set up: the email goes to the logs so it can be read and its links tried.
public sealed class DevLogEmailSender(ILogger<DevLogEmailSender> logger) : IEmailSender
{
    public Task SendAsync(OutgoingEmail email, CancellationToken ct)
    {
        logger.LogInformation("Email to {Email} (local run, not sent): {Subject}\n{Text}", email.To, email.Subject, email.Text);
        return Task.CompletedTask;
    }
}

public enum EmailMode { None, Acs, Log }

public static class EmailSetup
{
    // Azure when the AppHost passed the Communication Services endpoint and sender. Local runs only: the AppHost sets
    // LogLinks when it isn't publishing, so email can be tried without Azure. Deployed apps never get it.
    public static EmailMode Mode(IConfiguration configuration, IHostEnvironment environment)
    {
        if (!string.IsNullOrWhiteSpace(configuration["Cloakroom:Email:Endpoint"]) && !string.IsNullOrWhiteSpace(configuration["Cloakroom:Email:Sender"]))
            return EmailMode.Acs;
        return environment.IsDevelopment() || configuration.GetValue<bool>("Cloakroom:Email:LogLinks") ? EmailMode.Log : EmailMode.None;
    }

    // Registers IEmailSender when email is set up. Without it nothing is registered, and features that email check for it.
    public static IServiceCollection AddCloakroomEmail(this IServiceCollection services, IConfiguration configuration, IHostEnvironment environment)
    {
        switch (Mode(configuration, environment))
        {
            case EmailMode.Acs:
                var client = new EmailClient(new Uri(configuration["Cloakroom:Email:Endpoint"]!), new DefaultAzureCredential());
                services.TryAddSingleton<IEmailSender>(new AcsEmailSender(client, configuration["Cloakroom:Email:Sender"]!));
                break;
            case EmailMode.Log:
                services.TryAddSingleton<IEmailSender, DevLogEmailSender>();
                break;
        }
        return services;
    }
}
