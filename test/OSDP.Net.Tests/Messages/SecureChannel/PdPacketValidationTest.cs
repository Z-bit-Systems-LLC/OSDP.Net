using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using OSDP.Net.Connections;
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
    private const byte OtherAddress = 5;

    // A frame from BuildMessage starts with a 0xFF mark byte, so its control byte is at index 5
    private const int ControlByteIndex = 5;

    private static readonly byte[] ClientUid = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08];
    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan NoReplyTimeout = TimeSpan.FromMilliseconds(200);

    // An ACU sends a command again once it has waited 200 ms for the reply
    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(220);

    private static byte[] BuildPollCommand(byte sequence, bool useCrc, byte address = TestAddress) =>
        new OutgoingMessage(address, new Control(sequence, useCrc, hasSecurityControlBlock: false),
            new NoPayloadCommandData(CommandType.Poll)).BuildMessage(null);

    /// <summary>
    /// An osdp_LED sent in a secure channel session (SCS_17), with a security block, encrypted payload
    /// and MAC, whose CRC is wrong.
    /// </summary>
    private static byte[] BuildSecureCommandWithBadCrc(byte sequence)
    {
        byte[] frame =
        [
            Message.StartOfMessage, TestAddress, 0x00, 0x00, (byte)(0x0C | sequence),
            0x02, (byte)SecurityBlockType.CommandMessageWithDataSecurity,
            (byte)CommandType.LEDControl,
            .. Enumerable.Repeat((byte)0x11, 16),
            0xAA, 0xBB, 0xCC, 0xDD,
            0x00, 0x00
        ];
        frame[2] = (byte)frame.Length;
        Message.AddCrc(frame);
        frame[^1] ^= 0x01;
        return frame;
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task BadCheckCharacterCommand_ReturnsNakBadChecksumOrCrc(bool useCrc)
    {
        await using var pd = new PdUnderTest();
        var command = BuildPollCommand(sequence: 1, useCrc: useCrc);
        command[^1] ^= 0x01;

        var reply = await pd.SendAndReadReply(command);

        Assert.That(reply, Is.Not.Null, "The PD did not NAK the command with a bad check character");
        Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.Nak));
        Assert.That(reply.Payload, Is.EqualTo([(byte)ErrorCode.BadChecksumOrCrc]));
        Assert.That(reply.Sequence, Is.EqualTo(1));
        Assert.That(reply.IsDataCorrect, Is.True);
        Assert.That(reply.IsUsingCrc, Is.EqualTo(useCrc));
    }

    [Test]
    public async Task CommandWithCorruptSecurityBlockFlag_ReturnsNakInsteadOfThrowing()
    {
        await using var pd = new PdUnderTest();
        var command = BuildPollCommand(sequence: 1, useCrc: true);

        // The flag makes the command code read as a security block length far past the end of the frame
        command[ControlByteIndex] ^= 0x08;

        var reply = await pd.SendAndReadReply(command);

        Assert.That(reply, Is.Not.Null, "The PD did not NAK the command with a corrupt control byte");
        Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.Nak));
        Assert.That(reply.Payload, Is.EqualTo([(byte)ErrorCode.BadChecksumOrCrc]));
    }

    [Test]
    public async Task BadCheckCharacterCommandForAnotherPd_IsIgnored()
    {
        await using var pd = new PdUnderTest();
        var forAnotherPd = BuildPollCommand(sequence: 1, useCrc: true, address: OtherAddress);
        forAnotherPd[^1] ^= 0x01;
        var forThisPd = BuildPollCommand(sequence: 2, useCrc: true);

        var received = await pd.SendAndReadCommand([.. forAnotherPd, .. forThisPd]);

        Assert.That(received.Address, Is.EqualTo(TestAddress));
        Assert.That(received.Sequence, Is.EqualTo(2));
        Assert.That(await pd.ReadReply(NoReplyTimeout), Is.Null, "The PD answered a frame for another PD");
    }

    [Test]
    public async Task ReplyFromAPdAtThisAddress_IsIgnored()
    {
        await using var pd = new PdUnderTest();
        var reply = new OutgoingMessage(TestAddress | 0x80, new Control(1, true, hasSecurityControlBlock: false),
            new Ack()).BuildMessage(null);
        var forThisPd = BuildPollCommand(sequence: 2, useCrc: true);

        var received = await pd.SendAndReadCommand([.. reply, .. forThisPd]);

        Assert.That(received.Type, Is.EqualTo((byte)CommandType.Poll));
        Assert.That(received.Sequence, Is.EqualTo(2));
        Assert.That(await pd.ReadReply(NoReplyTimeout), Is.Null, "The PD answered another PD's reply");
    }

    [Test]
    public async Task ManyFramesForOtherPds_AreSkipped()
    {
        // A PD sharing a line reads every frame for the other PDs on it, and frames already received are
        // read without waiting, so skipping them must not nest a call for each one
        const int otherPdFrameCount = 20000;
        await using var pd = new PdUnderTest();
        var forAnotherPd = BuildPollCommand(sequence: 1, useCrc: true, address: OtherAddress);
        var frames = Enumerable.Repeat(forAnotherPd, otherPdFrameCount).SelectMany(frame => frame);
        var forThisPd = BuildPollCommand(sequence: 2, useCrc: true);

        var received = await pd.SendAndReadCommand([.. frames, .. forThisPd]);

        Assert.That(received.Address, Is.EqualTo(TestAddress));
        Assert.That(received.Sequence, Is.EqualTo(2));
    }

    [Test]
    public async Task FrameWithLengthTooShortForAnyFrame_IsDiscarded()
    {
        await using var pd = new PdUnderTest();
        byte[] noise = [Message.StartOfMessage, TestAddress, 0x03, 0x00];
        var command = BuildPollCommand(sequence: 1, useCrc: true);

        var received = await pd.SendAndReadCommand([.. noise, .. command]);

        Assert.That(received.Type, Is.EqualTo((byte)CommandType.Poll));
        Assert.That(received.IsDataCorrect, Is.True);
        Assert.That(await pd.ReadReply(NoReplyTimeout), Is.Null, "The PD answered line noise");
    }

    [TestCase(1, TestName = "CommandThatStopsPartway_IsDropped(after SOM)")]
    [TestCase(3, TestName = "CommandThatStopsPartway_IsDropped(in the length)")]
    [TestCase(7, TestName = "CommandThatStopsPartway_IsDropped(before the last CRC byte)")]
    public async Task CommandThatStopsPartway_IsDropped(int bytesReceived)
    {
        await using var pd = new PdUnderTest();
        var command = BuildPollCommand(sequence: 1, useCrc: true).Skip(1).ToArray();

        var received = await pd.SendAndReadCommand(command[..bytesReceived], RetryDelay, command);

        Assert.That(received.Type, Is.EqualTo((byte)CommandType.Poll));
        Assert.That(received.IsDataCorrect, Is.True);
        Assert.That(await pd.ReadReply(NoReplyTimeout), Is.Null, "The PD answered the partial command");
    }

    [Test]
    public async Task CommandReceivedInPieces_IsAccepted()
    {
        // A USB serial adapter with the default settings leaves pauses longer than the nominal 20 ms
        await using var pd = new PdUnderTest();
        var command = BuildPollCommand(sequence: 1, useCrc: true);

        var received = await pd.SendAndReadCommand(command[..5], TimeSpan.FromMilliseconds(40), command[5..]);

        Assert.That(received.Type, Is.EqualTo((byte)CommandType.Poll));
        Assert.That(received.IsDataCorrect, Is.True);
    }

    [Test]
    public async Task BadCheckCharacterCommandInSecureSession_NaksOnSequenceZeroAndEndsSession()
    {
        await using var pd = new PdUnderTest();
        pd.Channel.ForceSecurityEstablished();

        var reply = await pd.SendAndReadReply(BuildSecureCommandWithBadCrc(sequence: 2));

        Assert.That(reply, Is.Not.Null, "The PD did not NAK the command with a bad CRC");
        Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.Nak));
        Assert.That(reply.Payload, Is.EqualTo([(byte)ErrorCode.BadChecksumOrCrc]));
        Assert.That(reply.Sequence, Is.EqualTo(0));
        Assert.That(reply.SecurityBlockType, Is.EqualTo(0), "The NAK must be sent unencrypted");
        Assert.That(pd.Channel.IsSecurityEstablished, Is.False);
    }

    [Test]
    public async Task CommandOutOfSequenceInSecureSession_NaksOnSequenceZeroAndEndsSession()
    {
        await using var pd = new PdUnderTest();
        await pd.SendAndReadCommand(BuildPollCommand(sequence: 1, useCrc: true));
        pd.Channel.ForceSecurityEstablished();

        var reply = await pd.SendAndReadReply(BuildPollCommand(sequence: 3, useCrc: true));

        Assert.That(reply, Is.Not.Null, "The PD did not NAK the command that is out of sequence");
        Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.Nak));
        Assert.That(reply.Payload, Is.EqualTo([(byte)ErrorCode.UnexpectedSequenceNumber]));
        Assert.That(reply.Sequence, Is.EqualTo(0));
        Assert.That(pd.Channel.IsSecurityEstablished, Is.False);
    }

    [Test]
    public async Task ServerCryptogramThatIsRejected_DoesNotEstablishSession()
    {
        await using var pd = new PdUnderTest();
        var acu = new SecurityContext();
        var command = BuildServerCryptogram(acu, await pd.SendAndReadReply(BuildChallenge(acu)));
        command[^3] ^= 0x01;
        Message.AddCrc(command.AsSpan(1));

        var reply = await pd.SendAndReadReply(command);

        AssertIsHandshakeNak(reply);
        Assert.That(pd.Channel.IsSecurityEstablished, Is.False);
    }

    [Test]
    public async Task ServerCryptogramWithoutChallenge_IsRejected()
    {
        await using var pd = new PdUnderTest();

        var reply = await pd.SendAndReadReply(BuildServerCryptogramCommand(new byte[16]));

        AssertIsHandshakeNak(reply);
        Assert.That(pd.Channel.IsSecurityEstablished, Is.False);
    }

    [Test]
    public async Task ServerCryptogramFromAnEarlierHandshake_IsRejected()
    {
        // Anyone on the line can record a session and send it again. The keys and the initial R-MAC would be
        // the same, so the PD would carry out the recorded commands too.
        await using var pd = new PdUnderTest();
        var acu = new SecurityContext();
        var command = BuildServerCryptogram(acu, await pd.SendAndReadReply(BuildChallenge(acu)));
        var accepted = await pd.SendAndReadReply(command);
        Assert.That(accepted.Type, Is.EqualTo((byte)ReplyType.InitialRMac));
        Assert.That(pd.Channel.IsSecurityEstablished, Is.True);
        await pd.SendAndReadCommand(BuildPollCommand(sequence: 0, useCrc: true));
        Assert.That(pd.Channel.IsSecurityEstablished, Is.False);

        var reply = await pd.SendAndReadReply(command);

        AssertIsHandshakeNak(reply);
        Assert.That(pd.Channel.IsSecurityEstablished, Is.False);
    }

    private static byte[] BuildChallenge(SecurityContext acu) =>
        new OutgoingMessage(TestAddress, new Control(0, useCrc: true, hasSecurityControlBlock: true),
            new SecurityInitialization(acu.ServerRandomNumber, isDefaultKey: true)).BuildMessage(null);

    private static byte[] BuildServerCryptogram(SecurityContext acu, IncomingMessage challengeResponse)
    {
        Assert.That(challengeResponse.Type, Is.EqualTo((byte)ReplyType.CrypticData));
        acu.InitializeACU(challengeResponse.Payload[8..16], challengeResponse.Payload[16..32]);
        return BuildServerCryptogramCommand(acu.ServerCryptogram);
    }

    private static byte[] BuildServerCryptogramCommand(byte[] serverCryptogram) =>
        new OutgoingMessage(TestAddress, new Control(1, useCrc: true, hasSecurityControlBlock: true),
            new ServerCryptogramData(serverCryptogram, isDefaultKey: true)).BuildMessage(null);

    private static void AssertIsHandshakeNak(IncomingMessage reply)
    {
        Assert.That(reply, Is.Not.Null, "The PD did not answer the server cryptogram");
        Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.Nak));
        Assert.That(reply.Payload, Is.EqualTo([(byte)ErrorCode.DoesNotSupportSecurityBlock]));
    }

    /// <summary>
    /// A PD secure channel on one end of a loopback connection, with the ACU's end to talk to it through.
    /// </summary>
    private sealed class PdUnderTest : IAsyncDisposable
    {
        private readonly LoopbackOsdpConnection _acuConnection;
        private readonly LoopbackOsdpConnection _deviceConnection;
        private readonly CancellationTokenSource _cancellation = new();
        private Task<IncomingMessage> _readTask;

        public PdUnderTest()
        {
            (_acuConnection, _deviceConnection) = LoopbackOsdpConnection.CreatePair();
            Channel = new TestChannel(_deviceConnection) { Address = TestAddress };
        }

        public TestChannel Channel { get; }

        /// <summary>
        /// Sends frames that the PD answers itself, and returns its reply, or null if there is none.
        /// </summary>
        public async Task<IncomingMessage> SendAndReadReply(byte[] frames)
        {
            await Send(frames);
            var reply = await ReadReply(ReplyTimeout);

            Assert.That(_readTask.IsFaulted, Is.False, () => $"The PD threw {_readTask.Exception}");
            return reply;
        }

        /// <summary>
        /// Sends frames and returns the first command that the PD passes on to be handled.
        /// </summary>
        public async Task<IncomingMessage> SendAndReadCommand(byte[] frames)
        {
            await Send(frames);
            return await ReadCommand();
        }

        /// <summary>
        /// Sends bytes with a pause between them, and returns the first command that the PD passes on.
        /// </summary>
        public async Task<IncomingMessage> SendAndReadCommand(byte[] first, TimeSpan pause, byte[] second)
        {
            await Send(first);
            await Task.Delay(pause);
            await _acuConnection.WriteAsync(second);
            return await ReadCommand();
        }

        private async Task<IncomingMessage> ReadCommand()
        {
            var completed = await Task.WhenAny(_readTask, Task.Delay(ReplyTimeout));
            Assert.That(completed, Is.SameAs(_readTask), "The PD did not pass on a command");
            return await _readTask;
        }

        /// <summary>
        /// Reads the PD's next reply, or returns null if none arrives within the timeout.
        /// </summary>
        public async Task<IncomingMessage> ReadReply(TimeSpan timeout)
        {
            using var timeoutSource = new CancellationTokenSource(timeout);

            var start = new byte[1];
            do
            {
                if (!await ReadExactly(start, timeoutSource.Token)) return null;
            } while (start[0] != Message.StartOfMessage);

            var header = new byte[4];
            header[0] = start[0];
            if (!await ReadExactly(header.AsMemory(1), timeoutSource.Token)) return null;

            var frame = new byte[header[2] | (header[3] << 8)];
            header.CopyTo(frame, 0);
            if (!await ReadExactly(frame.AsMemory(header.Length), timeoutSource.Token)) return null;

            return new IncomingMessage(frame, Channel);
        }

        public async ValueTask DisposeAsync()
        {
            await _cancellation.CancelAsync();
            if (_readTask != null)
            {
                await _readTask;
            }

            _cancellation.Dispose();
            _acuConnection.Dispose();
            _deviceConnection.Dispose();
        }

        private async Task Send(byte[] frames)
        {
            await _acuConnection.Open();
            if (_readTask is not { IsCompleted: false })
            {
                _readTask = Channel.ReadNextCommand(_cancellation.Token);
            }

            await _acuConnection.WriteAsync(frames);
        }

        private async Task<bool> ReadExactly(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            while (!buffer.IsEmpty)
            {
                var chunk = new byte[buffer.Length];
                int bytesRead = await _acuConnection.ReadAsync(chunk, cancellationToken);
                if (bytesRead == 0) return false;

                chunk.AsMemory(0, bytesRead).CopyTo(buffer);
                buffer = buffer[bytesRead..];
            }

            return true;
        }
    }

    private sealed class TestChannel(IOsdpConnection connection)
        : PdMessageSecureChannel(connection, SecurityContext.DefaultKey, ClientUid)
    {
        public void ForceSecurityEstablished() => Context.IsSecurityEstablished = true;
    }
}
