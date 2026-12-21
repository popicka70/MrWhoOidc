using System.Net;
using System.Net.Mail;
using System.Net.Mime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MrWhoOidc.Auth.Services;
using MrWhoOidc.Auth.Utils;

namespace MrWhoOidc.WebAuth.Services;

internal sealed class SmtpEmailSender(IOptions<MailOptions> options, ILogger<SmtpEmailSender> logger) : IEmailSender
{
    private static string TokenizeEmail(string? email)
        => string.IsNullOrWhiteSpace(email) ? "[empty]" : $"[sha256:{CryptoHelper.ComputeSha256Hex(email.Trim().ToLowerInvariant())[..12]}]";

    public async Task SendAsync(EmailMessage message, CancellationToken cancellationToken = default)
    {
        var recipientHash = TokenizeEmail(message.To.Email);
        var settings = options.Value;
        if (!settings.Enabled)
        {
            logger.LogWarning("SMTP email disabled. Cannot send {Subject} to {RecipientHash}", message.Subject, recipientHash);
            throw new InvalidOperationException("Outgoing email is disabled. Set Mail:Enabled to true before sending email.");
        }

        if (string.IsNullOrWhiteSpace(settings.SmtpHost))
        {
            logger.LogWarning("SMTP host not configured. Unable to send email {Subject} to {RecipientHash}", message.Subject, recipientHash);
            throw new InvalidOperationException("Outgoing email is not configured. Set Mail:SmtpHost before sending email.");
        }

        logger.LogInformation(
            "Attempting SMTP send {Subject} to {RecipientHash} via {Host}:{Port} ssl={UseSsl} from {FromHash} auth={HasUsername}",
            message.Subject,
            recipientHash,
            settings.SmtpHost,
            settings.SmtpPort,
            settings.UseSsl,
            TokenizeEmail(settings.FromAddress),
            !string.IsNullOrWhiteSpace(settings.Username));

        try
        {
            using var client = new SmtpClient(settings.SmtpHost, settings.SmtpPort)
            {
                EnableSsl = settings.UseSsl
            };

            if (!string.IsNullOrWhiteSpace(settings.Username))
            {
                client.Credentials = new NetworkCredential(settings.Username, settings.Password);
            }

            using var mail = new MailMessage
            {
                Subject = message.Subject,
                From = new MailAddress(settings.FromAddress, settings.FromName ?? settings.FromAddress)
            };

            mail.To.Add(new MailAddress(message.To.Email, message.To.Name));

            if (!string.IsNullOrWhiteSpace(message.HtmlBody) && !string.IsNullOrWhiteSpace(message.TextBody))
            {
                mail.Body = message.HtmlBody;
                mail.IsBodyHtml = true;
                mail.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(message.TextBody, null, MediaTypeNames.Text.Plain));
            }
            else if (!string.IsNullOrWhiteSpace(message.HtmlBody))
            {
                mail.Body = message.HtmlBody;
                mail.IsBodyHtml = true;
            }
            else
            {
                mail.Body = message.TextBody ?? string.Empty;
                mail.IsBodyHtml = false;
            }

            await client.SendMailAsync(mail, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Sent email {Subject} to {RecipientHash}", message.Subject, recipientHash);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to send email {Subject} to {RecipientHash}", message.Subject, recipientHash);
            throw;
        }
    }
}
