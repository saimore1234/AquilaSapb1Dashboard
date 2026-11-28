using System.Net.Sockets;
using System.Text;
using MailKit;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;
using SAPB1.Api.Interfaces;

namespace SAPB1.Api.Services.Email;

/// <summary>
/// Real SMTP over MailKit. Certificates are always validated, and the protocol logger is never enabled (it would record
/// credentials). Every failure comes back as a short message with the password removed.
/// </summary>
public class SmtpEmailSender : ISmtpSender
{
    private const int TimeoutMs = 20_000;

    public Task<SmtpResult> TestConnectionAsync(SmtpSettings s, CancellationToken ct = default) =>
        RunAsync(s, null, s.UseAuthentication ? "Connected and signed in to the SMTP server." : "Connected to the SMTP server.", ct);

    public Task<SmtpResult> SendAsync(SmtpSettings s, string recipient, string subject, string body, CancellationToken ct = default) =>
        SendMessageAsync(s, recipient, subject, new TextPart("plain") { Text = body }, ct);

    public Task<SmtpResult> SendHtmlAsync(SmtpSettings s, string recipient, string subject, string text, string html, CancellationToken ct = default) =>
        SendMessageAsync(s, recipient, subject, new MultipartAlternative { new TextPart("plain") { Text = text }, new TextPart("html") { Text = html } }, ct);

    public async Task<DeliveryResult> DeliverAsync(SmtpSettings s, OutboundMessage m, CancellationToken ct = default)
    {
        using var client = new SmtpClient { Timeout = TimeoutMs };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeoutMs * 2);
        var handingOver = false;
        try
        {
            var sender = new MailboxAddress(s.SenderName ?? "", s.SenderEmail);
            var message = new MimeMessage { Subject = m.Subject, MessageId = m.MessageId };
            message.From.Add(sender);
            message.To.AddRange(m.To.Select(a => new MailboxAddress("", a)));
            message.Cc.AddRange(m.Cc.Select(a => new MailboxAddress("", a)));
            // Bcc is deliberately NOT added to the message: those addresses go only into the SMTP envelope below
            message.Body = new MultipartAlternative { new TextPart("plain") { Text = m.Text }, new TextPart("html") { Text = m.Html } };
            var envelope = m.To.Concat(m.Cc).Concat(m.Bcc).Select(a => new MailboxAddress("", a)).ToList();

            await ConnectAsync(client, s, limit.Token);
            handingOver = true;
            await client.SendAsync(new SendRequest(message) { Sender = sender, Recipients = envelope }, limit.Token);
            try { await client.DisconnectAsync(true, limit.Token); } catch (Exception) { /* the server already has it */ }
            return new DeliveryResult(DeliveryOutcome.Accepted, "Accepted by the mail server.");
        }
        catch (Exception ex)
        {
            return new DeliveryResult(Classify(ex, handingOver), Describe(ex, s));
        }
    }

    /// <summary>
    /// Only an answer from the server, or a failure before sending began, proves the message was not sent. Anything else after that
    /// point is Unknown: a missed email that a person reviews is preferred over a duplicate.
    /// </summary>
    public static DeliveryOutcome Classify(Exception ex, bool handingOver) => ex switch
    {
        AuthenticationException or SslHandshakeException or NotSupportedException => DeliveryOutcome.ServiceFailure,
        SmtpCommandException { StatusCode: SmtpStatusCode.AuthenticationRequired or SmtpStatusCode.AuthenticationInvalidCredentials or SmtpStatusCode.AuthenticationMechanismTooWeak } => DeliveryOutcome.ServiceFailure,
        SmtpCommandException c when (int)c.StatusCode >= 500 => DeliveryOutcome.PermanentFailure,
        SmtpCommandException c when (int)c.StatusCode >= 400 => DeliveryOutcome.TemporaryFailure,
        _ => handingOver ? DeliveryOutcome.Unknown : DeliveryOutcome.TemporaryFailure
    };

    private static async Task ConnectAsync(SmtpClient client, SmtpSettings s, CancellationToken ct)
    {
        var security = s.Encryption switch
        {
            "Ssl" => SecureSocketOptions.SslOnConnect,
            "StartTls" => SecureSocketOptions.StartTls,   // required: fails rather than falling back to plain text
            _ => SecureSocketOptions.None
        };
        await client.ConnectAsync(s.Host, s.Port, security, ct);
        if (s.UseAuthentication) await client.AuthenticateAsync(s.Username ?? "", s.Password ?? "", ct);
    }

    private static Task<SmtpResult> SendMessageAsync(SmtpSettings s, string recipient, string subject, MimeEntity body, CancellationToken ct)
    {
        var message = new MimeMessage();
        message.From.Add(new MailboxAddress(s.SenderName ?? "", s.SenderEmail));
        message.To.Add(new MailboxAddress("", recipient));
        message.Subject = subject;
        message.Body = body;
        return RunAsync(s, message, "The SMTP server accepted the message. Check the inbox (and spam folder) to confirm delivery.", ct);
    }

    private static async Task<SmtpResult> RunAsync(SmtpSettings s, MimeMessage? message, string okMessage, CancellationToken ct)
    {
        using var client = new SmtpClient { Timeout = TimeoutMs };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeoutMs * 2);
        try
        {
            await ConnectAsync(client, s, limit.Token);
            if (message is not null) await client.SendAsync(new SendRequest(message), limit.Token);
            try { await client.DisconnectAsync(true, limit.Token); } catch (Exception) { /* the work is already done */ }
            return new SmtpResult(true, okMessage);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new SmtpResult(false, Describe(ex, s));
        }
    }

    public static string Describe(Exception ex, SmtpSettings s)
    {
        var text = ex switch
        {
            AuthenticationException => $"Sign-in was refused. Check the username and password; Microsoft 365 and Gmail may need an app password or SMTP AUTH enabled. Server said: {ex.Message}",
            SslHandshakeException => "A secure connection could not be established. Check the port and encryption mode, and that the server certificate is valid for this host name.",
            SocketException => $"Could not reach {s.Host}:{s.Port}. Check the host, port and the server firewall.",
            OperationCanceledException or TimeoutException => $"Timed out talking to {s.Host}:{s.Port}.",
            NotSupportedException => $"The server does not support this option: {ex.Message}",
            SmtpCommandException c => $"The server rejected the request ({(int)c.StatusCode}): {c.Message}",
            SmtpProtocolException or IOException => "The server closed the connection or did not answer as an SMTP server. Check the port and encryption mode.",
            _ => $"Email failed ({ex.GetType().Name})."
        };
        return Scrub(text, s);
    }

    /// <summary>Removes the password, in plain and in the base64 forms SMTP uses, from anything a server echoed back.</summary>
    public static string Scrub(string text, SmtpSettings s)
    {
        if (!string.IsNullOrEmpty(s.Password))
        {
            foreach (var secret in new[]
            {
                s.Password,
                Convert.ToBase64String(Encoding.UTF8.GetBytes(s.Password)),
                Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0{s.Username}\0{s.Password}"))
            })
                text = text.Replace(secret, "***");
        }
        text = text.ReplaceLineEndings(" ");
        return text.Length > 500 ? text[..500] : text;
    }
}
