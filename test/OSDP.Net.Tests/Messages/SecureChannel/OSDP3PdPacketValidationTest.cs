using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.IntegrationTests;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests.Messages.SecureChannel;

/// <summary>
/// What a PD in an OSDP 3 session answers to a command that is repeated, damaged, out of sequence or does not
/// authenticate. A command it turns down ends the session (OSDP v2.2.2 Annex D.6), and the connection stays
/// open for the ACU to set up another.
/// </summary>
[TestFixture]
[Category("Unit")]
public class OSDP3PdPacketValidationTest
{
    private const byte DeviceAddress = 0;

    private static readonly CommandData Poll = new NoPayloadCommandData(CommandType.Poll);

    private static readonly CommandData TurnOffOutput =
        new OutputControls([new OutputControl(0, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    [Test]
    public async Task RepeatedCommand_GetsSameFrameWithoutBeingProcessedAgain()
    {
        await using var pd = await PdUnderTest.StartInSession();
        var command = pd.Encrypt(2, TurnOffOutput);

        var first = await pd.Send(command);
        var second = await pd.Send(command);
        var next = pd.Decrypt(first);

        Assert.That((ReplyType)next.Type, Is.EqualTo(ReplyType.OutputStatusReport));
        Assert.That(second, Is.EqualTo(first));
        Assert.That(pd.Device.OutputControlCount, Is.EqualTo(1));
        Assert.That((ReplyType)pd.Decrypt(await pd.Send(pd.Encrypt(3, Poll))).Type, Is.EqualTo(ReplyType.Ack),
            "The message counters are still in step");
    }

    [Test]
    public async Task DamagedCommand_EndsSession()
    {
        await using var pd = await PdUnderTest.StartInSession();
        var command = pd.Encrypt(2, TurnOffOutput);
        command[^1] ^= 0x01;

        await AssertEndsSession(pd, command, ErrorCode.BadChecksumOrCrc);
    }

    [TestCase(3)]
    [TestCase(20)]
    public async Task CommandThatStopsPartway_IsReadWhenRepeatedInSameSession(int bytesReceived)
    {
        await using var pd = await PdUnderTest.StartInSession();
        var command = pd.Encrypt(2, TurnOffOutput);

        await pd.SendPart(command[..bytesReceived]);
        await Task.Delay(220); // An ACU waits 200 ms for the reply before it sends the command again
        var reply = pd.Decrypt(await pd.Send(command));

        Assert.That((ReplyType)reply.Type, Is.EqualTo(ReplyType.OutputStatusReport));
        Assert.That(pd.Device.OutputControlCount, Is.EqualTo(1));
    }

    [Test]
    public async Task CommandOutOfSequence_EndsSession()
    {
        await using var pd = await PdUnderTest.StartInSession();

        await AssertEndsSession(pd, pd.Encrypt(3, TurnOffOutput), ErrorCode.UnexpectedSequenceNumber);
    }

    [Test]
    public async Task CommandEncryptedWithAnotherCounterValue_EndsSession()
    {
        await using var pd = await PdUnderTest.StartInSession();
        pd.Encrypt(2, Poll);

        await AssertEndsSession(pd, pd.Encrypt(2, TurnOffOutput), ErrorCode.CommunicationSecurityNotMet);
    }

    [Test]
    public async Task CommandTooShortForAnAuthenticationTag_EndsSession()
    {
        await using var pd = await PdUnderTest.StartInSession();
        byte[] command =
        [
            Message.StartOfMessage, DeviceAddress, 25, 0, new Control(2, true, true).ControlByte,
            .. SecurityBlock.CommandMessageWithDataSecurityOSDP3, .. new byte[16], 0, 0
        ];
        Message.AddCrc(command);

        await AssertEndsSession(pd, command, ErrorCode.CommunicationSecurityNotMet);
    }

    [TestCase((byte)SecurityBlockType.CommandMessageWithNoDataSecurityOSDP3)]
    [TestCase((byte)SecurityBlockType.CommandMessageWithNoDataSecurity)]
    public async Task ForgedCommandWithTagOfLastFrame_EndsSession(byte securityBlockType)
    {
        // Such a command is not encrypted and has a 4-byte MAC. The last tag can be read off the line.
        await using var pd = await PdUnderTest.StartInSession();
        var lastReply = await pd.Send(pd.Encrypt(2, Poll));
        byte[] command =
        [
            Message.StartOfMessage, DeviceAddress, 14, 0, new Control(3, true, true).ControlByte,
            0x02, securityBlockType, (byte)CommandType.LocalStatus, .. lastReply[^18..^14], 0, 0
        ];
        Message.AddCrc(command);

        await AssertEndsSession(pd, command, ErrorCode.CommunicationSecurityNotMet);
    }

    [Test]
    public async Task ServerCryptogramThatIsRejected_DoesNotEstablishSession()
    {
        await using var pd = await PdUnderTest.Start();
        var cryptogram = await pd.Challenge();
        cryptogram[^3] ^= 0x01;
        Message.AddCrc(cryptogram);

        await AssertIsRejected(pd, cryptogram);
    }

    [Test]
    public async Task ServerCryptogramWithoutChallenge_IsRejected()
    {
        await using var pd = await PdUnderTest.Start();

        await AssertIsRejected(pd,
            pd.Encrypt(1, new ServerCryptogramData(new byte[32], SecureChannelVersion.OSDP3)));
    }

    [Test]
    public async Task ServerCryptogramFromAnEarlierHandshake_IsRejected()
    {
        await using var pd = await PdUnderTest.Start();
        var cryptogram = await pd.Challenge();
        await pd.AnswerChallenge(cryptogram);
        var damagedCommand = pd.Encrypt(2, TurnOffOutput);
        damagedCommand[^1] ^= 0x01;
        await pd.Send(damagedCommand); // Ends the session

        await AssertIsRejected(pd, cryptogram);
    }

    /// <summary>
    /// Sends osdp_SCRYPT on SQN 1 and checks that the PD turns it down and has no session, by sending an
    /// unencrypted osdp_ID, which it answers only without one.
    /// </summary>
    private static async Task AssertIsRejected(PdUnderTest pd, byte[] cryptogram)
    {
        var nak = pd.Decrypt(await pd.Send(cryptogram));
        Assert.That((ReplyType)nak.Type, Is.EqualTo(ReplyType.Nak));
        Assert.That(nak.Payload, Is.EqualTo([(byte)ErrorCode.DoesNotSupportSecurityBlock]));

        var idReport = new OutgoingMessage(DeviceAddress, new Control(2, true, false), new IdReport());
        var reply = pd.Decrypt(await pd.Send(idReport.BuildMessage(null).Skip(1).ToArray()));
        Assert.That((ReplyType)reply.Type, Is.EqualTo(ReplyType.PdIdReport), "The PD has a session");

        await pd.StartSession();
        Assert.That((ReplyType)pd.Decrypt(await pd.Send(pd.Encrypt(2, TurnOffOutput))).Type,
            Is.EqualTo(ReplyType.OutputStatusReport), "The PD goes on in a new session");
    }

    private static async Task AssertEndsSession(PdUnderTest pd, byte[] command, ErrorCode errorCode)
    {
        var reply = new IncomingMessage(await pd.Send(command), new ACUMessageSecureChannel());

        Assert.That((ReplyType)reply.Type, Is.EqualTo(ReplyType.Nak));
        Assert.That(reply.Payload, Is.EqualTo([(byte)errorCode]));
        Assert.That(reply.Sequence, Is.Zero);
        Assert.That(reply.SecurityBlockType, Is.Zero, "The NAK is not encrypted");
        Assert.That(pd.Device.OutputControlCount, Is.Zero);

        await pd.StartSession();
        Assert.That((ReplyType)pd.Decrypt(await pd.Send(pd.Encrypt(2, TurnOffOutput))).Type,
            Is.EqualTo(ReplyType.OutputStatusReport), "The PD goes on in a new session");
    }

    /// <summary>
    /// A PD on one end of a loopback connection, with the ACU's end to send it single frames through.
    /// </summary>
    private sealed class PdUnderTest : IAsyncDisposable
    {
        private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

        private readonly LoopbackOsdpConnection _acuConnection;
        private readonly SingleConnectionListener _listener;
        private OSDP3ACUMessageSecureChannel _channel = NewChannel();

        private PdUnderTest()
        {
            (_acuConnection, var deviceConnection) = LoopbackOsdpConnection.CreatePair();
            _listener = new SingleConnectionListener(deviceConnection);
        }

        public RecordingDevice Device { get; } = new(new DeviceConfiguration(
            new ClientIdentification([0x01, 0x02, 0x03], 12345))
        {
            Address = DeviceAddress,
            RequireSecurity = true,
            SecurityKey = IntegrationConsts.OSDP3SCBK,
            SecureChannelVersion = SecureChannelVersion.OSDP3
        });

        public static async Task<PdUnderTest> Start()
        {
            var pd = new PdUnderTest();
            await pd._acuConnection.Open();
            await pd.Device.StartListening(pd._listener);
            return pd;
        }

        public static async Task<PdUnderTest> StartInSession()
        {
            var pd = await Start();
            await pd.StartSession();
            return pd;
        }

        /// <summary>
        /// Sets up a session with commands on SQN 0 and 1.
        /// </summary>
        public async Task StartSession() => await AnswerChallenge(await Challenge());

        /// <summary>
        /// Sends osdp_CHLNG on SQN 0 and returns the frame of the osdp_SCRYPT that comes next, on SQN 1.
        /// </summary>
        public async Task<byte[]> Challenge()
        {
            _channel = NewChannel();

            var challengeReply = Decrypt(await Send(Encrypt(0,
                new SecurityInitialization(_channel.ServerRandomNumber, SecureChannelVersion.OSDP3))));
            var data = challengeReply.Payload;
            _channel.InitializeACU(data[8..24], data[24..56], data[..8]);

            return Encrypt(1, new ServerCryptogramData(_channel.ServerCryptogram, SecureChannelVersion.OSDP3));
        }

        public async Task AnswerChallenge(byte[] serverCryptogram)
        {
            var cryptogramReply = Decrypt(await Send(serverCryptogram));
            Assert.That((ReplyType)cryptogramReply.Type, Is.EqualTo(ReplyType.InitialRMac));
            _channel.Establish();
        }

        private static OSDP3ACUMessageSecureChannel NewChannel() =>
            new(new OSDP3SecurityContext(IntegrationConsts.OSDP3SCBK));

        /// <summary>
        /// Builds the frame for a command, encrypted once the session is set up. The frame starts at its
        /// start of message byte.
        /// </summary>
        public byte[] Encrypt(byte sequence, CommandData command) =>
            new OutgoingMessage(DeviceAddress, new Control(sequence, true, true), command)
                .BuildMessage(_channel).Skip(1).ToArray();

        public IncomingMessage Decrypt(byte[] reply) => new(reply, _channel);

        public Task SendPart(byte[] bytes) => _acuConnection.WriteAsync([0xFF, .. bytes]);

        public async Task<byte[]> Send(byte[] frame)
        {
            await _acuConnection.WriteAsync([0xFF, .. frame]);

            // The reply starts with a mark byte, then SOM, the address and a two-byte length
            var header = await Read(5);
            var rest = await Read((header[3] | (header[4] << 8)) + 1 - header.Length);
            return [.. header.Skip(1), .. rest];
        }

        public async ValueTask DisposeAsync()
        {
            await Device.StopListening();
            Device.Dispose();
            _listener.Dispose();
            _acuConnection.Dispose();
        }

        private async Task<byte[]> Read(int length)
        {
            using var timeout = new CancellationTokenSource(ReplyTimeout);
            var received = new List<byte>();
            while (received.Count < length)
            {
                var buffer = new byte[length - received.Count];
                int bytesRead = await _acuConnection.ReadAsync(buffer, timeout.Token);
                Assert.That(bytesRead, Is.Not.Zero, "The PD did not reply");
                received.AddRange(buffer.Take(bytesRead));
            }

            return received.ToArray();
        }
    }

    /// <summary>
    /// A PD that counts the osdp_OUT commands it processes.
    /// </summary>
    private sealed class RecordingDevice(DeviceConfiguration config) : TestDevice(config, null)
    {
        private int _outputControlCount;

        public int OutputControlCount => _outputControlCount;

        protected override PayloadData HandleOutputControl(OutputControls commandPayload)
        {
            Interlocked.Increment(ref _outputControlCount);
            return new OutputStatus([false]);
        }
    }
}
