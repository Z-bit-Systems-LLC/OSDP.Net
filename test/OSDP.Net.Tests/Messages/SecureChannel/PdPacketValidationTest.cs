using System;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests.Messages.SecureChannel;

[TestFixture]
[Category("Unit")]
internal class PdPacketValidationTest
{
    private const byte TestAddress = 0;

    private static readonly byte[] ClientUid = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];

    private static byte[] BuildPollCommand(byte sequence, bool useCrc) =>
        new OutgoingMessage(TestAddress, new Control(sequence, useCrc, hasSecurityControlBlock: false),
            new NoPayloadCommandData(CommandType.Poll)).BuildMessage(null);

    [TestCase(true)]
    [TestCase(false)]
    public async Task BadCheckCharacterCommand_ReturnsNakBadChecksumOrCrc(bool useCrc)
    {
        var (acuConnection, deviceConnection) = LoopbackOsdpConnection.CreatePair();
        using (acuConnection)
        using (deviceConnection)
        using (var cancellation = new CancellationTokenSource())
        {
            await acuConnection.Open();

            var channel = new PdMessageSecureChannel(deviceConnection, securityKey: null, ClientUid)
            {
                Address = TestAddress,
                SecurityMode = SecurityMode.Unsecured
            };

            var command = BuildPollCommand(sequence: 1, useCrc: useCrc);
            command[^1] ^= 0x01;

            // After replying to the invalid frame, the channel waits for the next command.
            var readTask = channel.ReadNextCommand(cancellation.Token);

            try
            {
                await acuConnection.WriteAsync(command);
                using var replyTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                byte[] replyBytes;
                try
                {
                    replyBytes = await ReadFrame(acuConnection, replyTimeout.Token);
                }
                catch (OperationCanceledException)
                {
                    Assert.Fail("The PD did not return a NAK for the bad CRC command within 2 seconds.");
                    return;
                }

                var reply = new IncomingMessage(replyBytes, channel);

                Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.Nak));
                Assert.That(reply.Payload, Is.EqualTo([(byte)ErrorCode.BadChecksumOrCrc]));
                Assert.That(reply.IsDataCorrect, Is.True);
                Assert.That(reply.IsUsingCrc, Is.EqualTo(useCrc));
            }
            finally
            {
                await cancellation.CancelAsync();
            }

            await readTask;
        }
    }

    private static async Task<byte[]> ReadFrame(LoopbackOsdpConnection connection, CancellationToken cancellationToken)
    {
        // Skip other bytes until the actual start-of-message byte arrives.
        var start = new byte[1];
        do
        {
            await ReadExactly(connection, start, cancellationToken);
        } while (start[0] != Message.StartOfMessage);

        var header = new byte[4];
        header[0] = start[0];
        await ReadExactly(connection, header.AsMemory(1), cancellationToken);

        int messageLength = header[2] | (header[3] << 8);
        if (messageLength < header.Length)
        {
            throw new InvalidOperationException($"Invalid OSDP message length: {messageLength}");
        }

        var message = new byte[messageLength];
        Buffer.BlockCopy(header, 0, message, 0, header.Length);
        await ReadExactly(connection, message.AsMemory(header.Length), cancellationToken);
        return message;
    }

    private static async Task ReadExactly(LoopbackOsdpConnection connection, Memory<byte> buffer,
        CancellationToken cancellationToken)
    {
        while (!buffer.IsEmpty)
        {
            var temporary = new byte[buffer.Length];
            int bytesRead = await connection.ReadAsync(temporary, cancellationToken);
            if (bytesRead == 0)
            {
                throw new InvalidOperationException("Connection closed before the full OSDP frame was read.");
            }

            temporary.AsMemory(0, bytesRead).CopyTo(buffer);
            buffer = buffer[bytesRead..];
        }
    }
}