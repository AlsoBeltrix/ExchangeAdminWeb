using System.Net;
using System.Net.Sockets;
using System.Text;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// What the owner's password mail answers, against the real <see cref="EmailService"/>: accepted once the mail server
/// has accepted it, whatever fails after the acceptance; not sent only when that is certain - nothing listening, the
/// recipient refused, the message refused with the server's own failure status; and not known when the message was
/// transmitted and no answer came.
/// </summary>
/// <remarks>
/// The service sends through MailKit to <see cref="LoopbackSmtp"/>, a stand-in SMTP listener on the loopback address
/// that each test starts and stops; nothing reaches a mail server.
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

    private static Task<PasswordMailOutcome> SendAsync(int port, CloudPasswordResetUnexpectedFailureTests.ThrowingLogger<EmailService>? logger = null) =>
        Service(port, logger ?? new CloudPasswordResetUnexpectedFailureTests.ThrowingLogger<EmailService>())
            .SendCloudPasswordResetAsync(OwnerAddress, TargetUpn, "a-generated-password", "INC0001", true);

    [Fact]
    public async Task A_mail_the_server_accepted_is_accepted()
    {
        using var smtp = new LoopbackSmtp(LoopbackSmtp.Behaviour.Accept);

        Assert.Equal(PasswordMailOutcome.Accepted, await SendAsync(smtp.Port));
        Assert.Equal(1, smtp.Accepted);
    }

    [Fact]
    public async Task A_mail_the_server_accepted_is_accepted_when_every_log_line_after_the_acceptance_fails()
    {
        using var smtp = new LoopbackSmtp(LoopbackSmtp.Behaviour.Accept);
        var logger = new CloudPasswordResetUnexpectedFailureTests.ThrowingLogger<EmailService>
        {
            ThrowsOn = line => line.Contains("Email sent to", StringComparison.Ordinal)
                || line.Contains("accepted by the mail server", StringComparison.Ordinal),
        };

        Assert.Equal(PasswordMailOutcome.Accepted, await SendAsync(smtp.Port, logger));
        Assert.Equal(1, smtp.Accepted);
    }

    [Fact]
    public async Task A_mail_whose_recipient_the_server_refused_is_not_sent()
    {
        using var smtp = new LoopbackSmtp(LoopbackSmtp.Behaviour.RefuseRecipient);

        Assert.Equal(PasswordMailOutcome.NotSent, await SendAsync(smtp.Port));
        Assert.Equal(0, smtp.Accepted);
    }

    [Fact]
    public async Task A_mail_whose_recipient_the_server_refused_is_not_sent_when_its_failure_log_line_fails()
    {
        using var smtp = new LoopbackSmtp(LoopbackSmtp.Behaviour.RefuseRecipient);
        var logger = new CloudPasswordResetUnexpectedFailureTests.ThrowingLogger<EmailService>
        {
            ThrowsOn = line => line.Contains("cloud password reset mail", StringComparison.Ordinal),
        };

        Assert.Equal(PasswordMailOutcome.NotSent, await SendAsync(smtp.Port, logger));
        Assert.Equal(0, smtp.Accepted);
    }

    [Fact]
    public async Task A_mail_the_server_refused_with_a_permanent_error_after_the_data_is_not_sent()
    {
        using var smtp = new LoopbackSmtp(LoopbackSmtp.Behaviour.RefuseAfterData);

        Assert.Equal(PasswordMailOutcome.NotSent, await SendAsync(smtp.Port));
        Assert.Equal(1, smtp.Transmitted);
    }

    [Fact]
    public async Task A_mail_the_server_took_whole_and_closed_on_without_answering_is_not_known()
    {
        using var smtp = new LoopbackSmtp(LoopbackSmtp.Behaviour.CloseAfterData);

        Assert.Equal(PasswordMailOutcome.NotKnown, await SendAsync(smtp.Port));
        Assert.Equal(1, smtp.Transmitted);
    }

    [Fact]
    public async Task A_mail_with_nothing_listening_is_not_sent()
    {
        // A port the loopback stand-in held and released: nothing listens on it now.
        int port;
        using (var smtp = new LoopbackSmtp(LoopbackSmtp.Behaviour.Accept))
            port = smtp.Port;

        Assert.Equal(PasswordMailOutcome.NotSent, await SendAsync(port));
    }

    /// <summary>
    /// A stand-in SMTP server for one connection on the loopback address: it answers each command as its
    /// <see cref="Behaviour"/> says, and counts the messages transmitted to it and those it accepted.
    /// </summary>
    internal sealed class LoopbackSmtp : IDisposable
    {
        public enum Behaviour
        {
            /// <summary>Every command accepted, the message queued.</summary>
            Accept,

            /// <summary>The recipient refused with a permanent error, before any message data.</summary>
            RefuseRecipient,

            /// <summary>The whole message read, then refused with a permanent error.</summary>
            RefuseAfterData,

            /// <summary>The whole message read, then the connection closed with no answer.</summary>
            CloseAfterData,
        }

        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly Behaviour _behaviour;
        private int _accepted;
        private int _transmitted;

        public LoopbackSmtp(Behaviour behaviour)
        {
            _behaviour = behaviour;
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _ = Task.Run(ServeAsync);
        }

        public int Port { get; }

        /// <summary>How many messages were queued and answered as taken.</summary>
        public int Accepted => Volatile.Read(ref _accepted);

        /// <summary>How many messages were read through their terminating line, whatever was answered.</summary>
        public int Transmitted => Volatile.Read(ref _transmitted);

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
                            await writer.WriteLineAsync(_behaviour == Behaviour.RefuseRecipient
                                ? "550 5.1.1 The stand-in refuses this recipient"
                                : "250 2.1.5 OK");
                            break;
                        case "DATA":
                            await writer.WriteLineAsync("354 Send the message");
                            while (await reader.ReadLineAsync() is { } data && data != ".")
                            {
                            }

                            Interlocked.Increment(ref _transmitted);
                            switch (_behaviour)
                            {
                                case Behaviour.CloseAfterData:
                                    client.Client.Shutdown(SocketShutdown.Both);
                                    return;
                                case Behaviour.RefuseAfterData:
                                    await writer.WriteLineAsync("554 5.6.0 The stand-in refuses this message");
                                    break;
                                default:
                                    Interlocked.Increment(ref _accepted);
                                    await writer.WriteLineAsync("250 2.0.0 Queued");
                                    break;
                            }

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
            catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException or InvalidOperationException)
            {
                // The client went away or the listener was stopped: the conversation is over.
            }
        }
    }
}
