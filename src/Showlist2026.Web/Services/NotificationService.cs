using System;
using System.Net;
using System.Net.Mail;
using System.Threading.Tasks;
using Altairis.Pushover.Client;
using Flurl.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Showlist2026.Configuration;
using Showlist2026.Services;

namespace Showlist2026.Web.Services
{
    public class NotificationService : INotificationService
    {
        private readonly NotificationOptions _options;
        private readonly ILogger<NotificationService> _logger;

        public NotificationService(IOptions<NotificationOptions> options, ILogger<NotificationService> logger)
        {
            _options = options.Value;
            _logger = logger;
        }

        public async Task SendAsync(string title, string message)
        {
            // Each channel is independent: one failing must not stop the others, and a failed
            // notification must never break the calling job - so log and carry on here.
            if (_options.Pushover.Enabled)
                await TrySend("Pushover", title, () => SendPushoverAsync(title, message));

            if (_options.Discord.Enabled)
                await TrySend("Discord", title, () => SendDiscordAsync(title, message));

            if (_options.Email.Enabled)
                await TrySend("email", title, () => SendEmailAsync(title, message));
        }

        private async Task TrySend(string channel, string title, Func<Task> send)
        {
            try
            {
                await send();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to send {Channel} notification: {Title}", channel, title);
            }
        }

        // The Test* methods call the senders directly so a real failure (bad key, unreachable
        // webhook/SMTP host) is reported back to the admin page instead of being swallowed.

        public async Task<(bool success, string error)> TestPushoverAsync()
        {
            if (!_options.Pushover.Enabled)
                return (false, "Pushover is not enabled in configuration.");
            try
            {
                await SendPushoverAsync("Showlist2026 Test", "Pushover integration is working.");
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public async Task<(bool success, string error)> TestDiscordAsync()
        {
            if (!_options.Discord.Enabled)
                return (false, "Discord is not enabled in configuration.");
            try
            {
                await SendDiscordAsync("Showlist2026 Test", "Discord integration is working.");
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        public async Task<(bool success, string error)> TestEmailAsync()
        {
            if (!_options.Email.Enabled)
                return (false, "Email is not enabled in configuration.");
            try
            {
                await SendEmailAsync("Showlist2026 Test", "Email integration is working.");
                return (true, null);
            }
            catch (Exception ex)
            {
                return (false, ex.Message);
            }
        }

        // Senders throw on failure; callers decide whether to swallow (SendAsync) or report (Test*).

        private async Task SendPushoverAsync(string title, string message)
        {
            var client = new PushoverClient(_options.Pushover.ApiKey);
            var msg = new PushoverMessage(_options.Pushover.UserKey, message)
            {
                Title = title,
                Sound = MessageSound.Magic
            };
            var result = await client.SendMessage(msg);
            if (!result.Status)
                throw new InvalidOperationException("Pushover rejected the message (check the API and user keys).");
        }

        private async Task SendDiscordAsync(string title, string message)
        {
            await _options.Discord.WebhookUrl
                .PostJsonAsync(new { content = $"**{title}**\n{message}" });
        }

        private async Task SendEmailAsync(string title, string message)
        {
            using var client = new SmtpClient(_options.Email.SmtpHost, _options.Email.SmtpPort)
            {
                Credentials = new NetworkCredential(_options.Email.Username, _options.Email.Password),
                EnableSsl = true
            };
            using var mail = new MailMessage(_options.Email.From, _options.Email.To, title, message);
            await client.SendMailAsync(mail);
        }
    }
}
