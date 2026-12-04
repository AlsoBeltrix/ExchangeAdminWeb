using System.Net;
using System.Net.Sockets;
using System.Text;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The owner's password mail is reported sent once the mail server has accepted it, whatever fails after the
/// acceptance: a logging provider that throws on the lines written after it cannot turn a delivered password into one
/// the reset reports undelivered and discards. A mail the server refuses is still reported not sent.
/// </summary>
/// <remarks>
/// The real <see cref="EmailService"/> sends through MailKit to <see cref="LoopbackSmtp"/>, a stand-in SMTP listener on
/// the loopback address that this test starts and stops; nothing reaches a mail server.
/// </remarks>
public class CloudPasswordResetMailAcceptanceTests
{
    private const string OwnerAddress = "owner@example.test";
    private const string TargetUpn = "jdoe-adm@tenant.example.test";

    private static EmailService Service(int port, CloudPasswordResetUnexpectedFailureTests.ThrowingLogger<EmailService> logger)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Email:SmtpHost"] = IPAddress.Loopback.ToString(),
                ["Email:SmtpPort"] = port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["Email:SmtpUseSsl"] = "false",
                ["Email:FromAddress"] = "noreply@example.test",
                ["Email:NotifyUsersOnPermissionGrant"] = "true",
            })
            .Build();
        return new EmailService(config, logger);
    }

    [Fact]
    public async Task A_mail_the_server_accepted_is_reported_sent_when_every_log_line_after_the_acceptance_fails()
    {
        using var smtp = new LoopbackSmtp(refuseRecipient: false);
        var logger = new CloudPasswordResetUnexpectedFailureTests.ThrowingLogger<EmailService>
        {
            ThrowsOn = line => line.Contains("Email sent to", StringComparison.Ordinal)
                || line.Contains("accepted by the mail server", StringComparison.Ordinal),
        };

        var sent = await Service(smtp.Port, logger).SendCloudPasswordResetAsync(OwnerAddress, TargetUpn, "a-generated-password", "INC0001", true);

        Assert.True(sent);
        Assert.Equal(1, smtp.Accepted);
    }

    [Fact]
    public async Task A_mail_the_server_refused_is_reported_not_sent()
    {
        using var smtp = new LoopbackSmtp(refuseRecipient: true);

        var sent = await Service(smtp.Port, new CloudPasswordResetUnexpectedFailureTests.ThrowingLogger<EmailService>())
            .SendCloudPasswordResetAsync(OwnerAddress, TargetUpn, "a-generated-password", "INC0001", true);

        Assert.False(sent);
        Assert.Equal(0, smtp.Accepted);
    }

    /// <summary>
    /// A stand-in SMTP server for one connection on the loopback address: it answers each command as a server that takes
    /// the mail does, and counts the messages it accepted. With <c>refuseRecipient</c> it refuses the recipient.
    /// </summary>
    private sealed class LoopbackSmtp : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly bool _refuseRecipient;
        private int _accepted;

        public LoopbackSmtp(bool refuseRecipient)
        {
            _refuseRecipient = refuseRecipient;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(ServeAsync);
        }

        public int Port { get; }

        public int Accepted => Volatile.Read(ref _accepted);

        public void Dispose() => _listener.Stop();

        private async Task ServeAsync()
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync();
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.ASCII);
                using var writer = new StreamWriter(stream, Encoding.ASCII) { NewLine = "\r\n", AutoFlush = true };

                await writer.WriteLineAsync("220 stand-in ESMTP");
                while (await reader.ReadLineAsync() is { } line)
                {
                    var verb = line.Split(' ', ':')[0].ToUpperInvariant();
                    switch (verb)
                    {
                        case "EHLO":
                        case "HELO":
                            await writer.WriteLineAsync("250 stand-in");
                            break;
                        case "MAIL":
                        case "RSET":
                        case "NOOP":
                            await writer.WriteLineAsync("250 2.0.0 OK");
                            break;
                        case "RCPT":
                            await writer.WriteLineAsync(_refuseRecipient ? "550 5.1.1 The stand-in refuses this recipient" : "250 2.1.5 OK");
                            break;
                        case "DATA":
                            await writer.WriteLineAsync("354 Send the message");
                            while (await reader.ReadLineAsync() is { } data && data != ".")
                            {
                            }

                            Interlocked.Increment(ref _accepted);
                            await writer.WriteLineAsync("250 2.0.0 Queued");
                            break;
                        case "QUIT":
                            await writer.WriteLineAsync("221 2.0.0 Bye");
                            return;
                        default:
                            await writer.WriteLineAsync("502 5.5.1 Not implemented");
                            break;
                    }
                }
            }
            catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
            {
                // The client went away or the listener was stopped: the conversation is over.
            }
        }
    }
}
