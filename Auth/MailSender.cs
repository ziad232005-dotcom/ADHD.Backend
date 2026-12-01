using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace ADHD.Backend.Auth;

/// <summary>Sends one plain-text email through the configured SMTP account.</summary>
public static class MailSender
{
    /// <summary>
    /// Returns false when the mail settings are missing or the sending fails.
    /// The secrets live in User Secrets, never in the repository.
    /// </summary>
    public static async Task<bool> SendAsync(
        IConfiguration configuration,
        string to,
        string subject,
        string body,
        CancellationToken cancellationToken)
    {
        var senderEmail = configuration["EmailSettings:SenderEmail"];
        var appPassword = configuration["EmailSettings:AppPassword"];
        var smtpServer = configuration["EmailSettings:SmtpServer"];

        if (string.IsNullOrWhiteSpace(senderEmail) ||
            string.IsNullOrWhiteSpace(appPassword) ||
            string.IsNullOrWhiteSpace(smtpServer))
        {
            return false;
        }

        try
        {
            var message = new MimeMessage();
            message.From.Add(new MailboxAddress("MAZID", senderEmail));
            message.To.Add(MailboxAddress.Parse(to));
            message.Subject = subject;
            message.Body = new TextPart("plain") { Text = body };

            using var smtp = new SmtpClient();
            await smtp.ConnectAsync(
                smtpServer, 587, SecureSocketOptions.StartTls,
                cancellationToken);
            await smtp.AuthenticateAsync(
                senderEmail, appPassword, cancellationToken);
            await smtp.SendAsync(message, cancellationToken);
            await smtp.DisconnectAsync(true, cancellationToken);
            return true;
        }
        catch (Exception)
        {
            // Details could reveal the mail settings, so they are not
            // passed on to the caller.
            return false;
        }
    }
}
