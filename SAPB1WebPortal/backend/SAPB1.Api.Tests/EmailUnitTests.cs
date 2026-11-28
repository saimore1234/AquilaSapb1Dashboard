using Microsoft.AspNetCore.DataProtection;
using SAPB1.Api.Auth;
using SAPB1.Api.DTOs.Admin;
using SAPB1.Api.Interfaces;
using SAPB1.Api.Services.Email;
using Xunit;

namespace SAPB1.Api.Tests;

public class EmailValidationTests
{
    private static SaveEmailSettingsDto Valid() => new()
    {
        SmtpHost = "smtp.example.com", SmtpPort = 587, Encryption = "StartTls", UseAuthentication = true,
        Username = "mailer@example.com", SenderEmail = "mailer@example.com"
    };

    [Fact]
    public void Valid_settings_pass() => Assert.Null(EmailValidation.Settings(Valid()));

    [Theory]
    [InlineData("host", "http://smtp.example.com")]
    [InlineData("host", "smtp.example.com:587")]
    [InlineData("host", "")]
    [InlineData("port", "0")]
    [InlineData("port", "70000")]
    [InlineData("enc", "TLS1")]
    [InlineData("enc", "None")]
    [InlineData("user", "")]
    [InlineData("sender", "not-an-address")]
    [InlineData("name", "Evil\r\nBcc: x@y.com")]
    [InlineData("cc", "ok@example.com; broken@")]
    public void Invalid_settings_are_rejected(string field, string value)
    {
        var d = Valid();
        switch (field)
        {
            case "host": d.SmtpHost = value; break;
            case "port": d.SmtpPort = int.Parse(value); break;
            case "enc": d.Encryption = value; break;
            case "user": d.Username = value; break;
            case "sender": d.SenderEmail = value; break;
            case "name": d.SenderName = value; break;
            case "cc": d.DefaultCc = value; break;
        }
        Assert.NotNull(EmailValidation.Settings(d));
    }

    [Theory]
    [InlineData("a@b.com", true)]
    [InlineData("first.last+tag@sub.example.co.in", true)]
    [InlineData("a@b", false)]
    [InlineData("a@b.com, c@d.com", false)]
    [InlineData("Name <a@b.com>", false)]
    [InlineData("a@b.com\n", false)]
    public void Single_address_rule(string value, bool ok) => Assert.Equal(ok, EmailValidation.IsAddress(value));

    [Fact]
    public void Password_is_encrypted_with_the_portal_protector_and_round_trips()
    {
        var protector = new DataProtectionSecretProtector(new EphemeralDataProtectionProvider());
        var cipher = protector.Protect("S3cret!pass");
        Assert.DoesNotContain("S3cret", cipher);
        Assert.Equal("S3cret!pass", protector.Unprotect(cipher));
    }

    [Fact]
    public void Browser_dto_has_no_password_property()
    {
        var names = typeof(EmailSettingsDto).GetProperties().Select(p => p.Name).ToList();
        Assert.DoesNotContain("Password", names);
        Assert.DoesNotContain("PasswordProtected", names);
        Assert.False(new EmailSettingsDto().CustomerEmailsEnabled);
    }
}

public class SmtpSenderTests
{
    private static SmtpSettings Settings(int port, bool auth = false, string encryption = "None", string? password = null) =>
        new("127.0.0.1", port, encryption, auth, auth ? "user@example.com" : null, password, "sender@example.com", "Hub");

    [Fact]
    public async Task Connects_signs_in_and_sends_over_real_smtp_protocol()
    {
        using var server = new FakeSmtpServer();
        var sender = new SmtpEmailSender();
        Assert.True((await sender.TestConnectionAsync(Settings(server.Port, true, password: "pw-123456"))).Success);
        var result = await sender.SendAsync(Settings(server.Port), "to@example.com", "Subject line", "Body text");
        Assert.True(result.Success, result.Message);
        Assert.Single(server.Messages);
        Assert.Contains("Subject: Subject line", server.Messages[0]);
        Assert.Single(server.Recipients);
        Assert.Contains("to@example.com", server.Recipients[0]);
    }

    [Fact]
    public async Task Refused_sign_in_fails_and_never_shows_the_password()
    {
        using var server = new FakeSmtpServer { RejectAuth = true };
        var result = await new SmtpEmailSender().TestConnectionAsync(Settings(server.Port, true, password: "Hunter2-Secret"));
        Assert.False(result.Success);
        Assert.DoesNotContain("Hunter2-Secret", result.Message);
        Assert.DoesNotContain(Convert.ToBase64String("\0user@example.com\0Hunter2-Secret"u8.ToArray()), result.Message);
        Assert.Contains("Sign-in was refused", result.Message);
    }

    [Fact]
    public async Task Unreachable_server_is_reported()
    {
        var result = await new SmtpEmailSender().TestConnectionAsync(Settings(1));
        Assert.False(result.Success);
        Assert.Contains("127.0.0.1:1", result.Message);
    }

    [Fact]
    public async Task StartTls_never_falls_back_to_plain_text()
    {
        using var server = new FakeSmtpServer();
        var result = await new SmtpEmailSender().SendAsync(Settings(server.Port, encryption: "StartTls"), "to@example.com", "s", "b");
        Assert.False(result.Success);
        Assert.Empty(server.Messages);
    }
}
