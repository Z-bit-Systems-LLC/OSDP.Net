using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using OSDP.Net.Connections;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.IntegrationTests;
using OSDP.Net.Tests.Utilities;
using CommunicationConfiguration = OSDP.Net.Model.CommandData.CommunicationConfiguration;

namespace OSDP.Net.Tests;

/// <summary>
/// How a PD uses the sequence number of a command (OSDP v2.2.2 Table 2, SQN): it answers a repeated command
/// with the reply it already made, without processing the command again, and turns down a command that is
/// out of sequence with an osdp_NAK 0x04.
/// </summary>
[TestFixture]
[Category("Unit")]
public class PdSequenceNumberTests
{
    private const byte DeviceAddress = 0;
    private const byte BroadcastAddress = 0x7F;

    private static readonly CommandData Poll = new NoPayloadCommandData(CommandType.Poll);

    private static readonly CommandData TurnOffOutput =
        new OutputControls([new OutputControl(0, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    private static readonly CommandData TurnOnOutput =
        new OutputControls([new OutputControl(0, OutputControlCode.PermanentStateOnAbortTimedOperation, 0)]);

    [Test]
    public async Task RepeatedCommand_GetsSameReplyWithoutBeingProcessedAgain()
    {
        await using var pd = await PdUnderTest.Start();

        var first = await pd.Send(1, TurnOffOutput);
        var second = await pd.Send(1, TurnOffOutput);

        Assert.That((ReplyType)first.Type, Is.EqualTo(ReplyType.OutputStatusReport));
        Assert.That(second.OriginalMessageData.ToArray(), Is.EqualTo(first.OriginalMessageData.ToArray()));
        Assert.That(pd.Device.OutputControlCount, Is.EqualTo(1));
    }

    [Test]
    public async Task RepeatedPoll_GetsSameCardReadAgain()
    {
        await using var pd = await PdUnderTest.Start();
        pd.Device.EnqueuePollReply(new RawCardData(0, FormatCode.NotSpecified, new BitArray(26)));

        var replies = new List<ReplyType>
        {
            await pd.SendForReplyType(1, Poll),
            await pd.SendForReplyType(1, Poll),
            await pd.SendForReplyType(2, Poll)
        };

        Assert.That(replies, Is.EqualTo([ReplyType.RawReaderData, ReplyType.RawReaderData, ReplyType.Ack]));
    }

    [Test]
    public async Task RepeatedCommandAfterDamagedRepeat_StillGetsFirstReply()
    {
        await using var pd = await PdUnderTest.Start();
        var first = await pd.Send(1, TurnOffOutput);

        var damaged = await pd.Send(1, TurnOffOutput, damageCheckCharacters: true);
        var repeated = await pd.Send(1, TurnOffOutput);

        AssertNak(damaged, ErrorCode.BadChecksumOrCrc, 1);
        Assert.That(repeated.OriginalMessageData.ToArray(), Is.EqualTo(first.OriginalMessageData.ToArray()));
        Assert.That(pd.Device.OutputControlCount, Is.EqualTo(1));
    }

    [Test]
    public async Task CommandRepeatedAfterBusy_IsProcessed()
    {
        await using var pd = await PdUnderTest.Start();
        pd.Device.BusyReplies = 1;

        var first = await pd.SendForReplyType(1, TurnOffOutput);
        var second = await pd.SendForReplyType(1, TurnOffOutput);

        Assert.That(first, Is.EqualTo(ReplyType.Busy));
        Assert.That(second, Is.EqualTo(ReplyType.OutputStatusReport));
        Assert.That(pd.Device.OutputControlCount, Is.EqualTo(2));
    }

    [Test]
    public async Task DifferentCommandOnSameSequenceNumber_IsProcessed()
    {
        // The ACU gave up on the first command, so the reply to it does not answer the second
        await using var pd = await PdUnderTest.Start();

        await pd.Send(1, TurnOffOutput);
        await pd.Send(1, TurnOnOutput);

        Assert.That(pd.Device.OutputControlCount, Is.EqualTo(2));
    }

    [Test]
    public async Task RepeatedCommandOnSequenceZero_IsProcessedEachTime()
    {
        await using var pd = await PdUnderTest.Start();

        await pd.Send(0, TurnOffOutput);
        await pd.Send(0, TurnOffOutput);

        Assert.That(pd.Device.OutputControlCount, Is.EqualTo(2));
    }

    [TestCase(0, 2)]
    [TestCase(0, 3)]
    [TestCase(1, 3)]
    [TestCase(2, 1)]
    [TestCase(3, 2)]
    public async Task CommandOutOfSequence_IsNotProcessed(byte lastSequence, byte sequence)
    {
        await using var pd = await PdUnderTest.Start();
        await pd.Send(lastSequence, Poll);

        var reply = await pd.Send(sequence, TurnOffOutput);

        AssertNak(reply, ErrorCode.UnexpectedSequenceNumber, sequence);
        Assert.That(pd.Device.OutputControlCount, Is.Zero);
    }

    [TestCase(2)]
    [TestCase(0)]
    public async Task AfterCommandOutOfSequence_NextNumberOrZeroIsAccepted(byte sequence)
    {
        await using var pd = await PdUnderTest.Start();
        await pd.Send(1, Poll);
        AssertNak(await pd.Send(3, Poll), ErrorCode.UnexpectedSequenceNumber, 3);

        Assert.That(await pd.SendForReplyType(sequence, Poll), Is.EqualTo(ReplyType.Ack));
    }

    [Test]
    public async Task SequenceSkipsZeroWhenItStartsOver()
    {
        await using var pd = await PdUnderTest.Start();

        foreach (byte sequence in new byte[] { 0, 1, 2, 3, 1, 2, 3, 1 })
        {
            var reply = await pd.Send(sequence, Poll);

            Assert.That((ReplyType)reply.Type, Is.EqualTo(ReplyType.Ack));
            Assert.That(reply.Sequence, Is.EqualTo(sequence));
        }
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    public async Task FirstCommandOnConnection_CanHaveAnySequenceNumber(byte sequence)
    {
        // A PD that starts listening again after osdp_COMSET joins the ACU's sequence partway through
        await using var pd = await PdUnderTest.Start();

        Assert.That(await pd.SendForReplyType(sequence, Poll), Is.EqualTo(ReplyType.Ack));
    }

    [Test]
    public async Task CommandToBroadcastAddress_TakesNextNumberInSameSequence()
    {
        await using var pd = await PdUnderTest.Start();
        await pd.Send(1, Poll);

        var comSet = await pd.Send(2, new CommunicationConfiguration(DeviceAddress, 9600), BroadcastAddress);
        var next = await pd.Send(3, Poll);

        Assert.That((ReplyType)comSet.Type, Is.EqualTo(ReplyType.PdCommunicationsConfigurationReport));
        Assert.That(comSet.Address, Is.EqualTo(BroadcastAddress));
        Assert.That((ReplyType)next.Type, Is.EqualTo(ReplyType.Ack));
    }

    [TestCase(ReplyType.OutputStatusReport)]
    [TestCase(ReplyType.InitialRMac)]
    [CancelAfter(20000)]
    public async Task ReplyLostInSecureChannel_IsResentWithoutNewSession(ReplyType replyToLose)
    {
        var (acuConnection, deviceConnection) = LoopbackOsdpConnection.CreatePair();
        using var wire = new ReplyLosingConnection(deviceConnection, replyToLose);
        using var listener = new SingleConnectionListener(wire);
        using var device = new RecordingDevice(CreateConfiguration(requireSecurity: true));
        await device.StartListening(listener);

        var panel = new ControlPanel();
        try
        {
            var connectionId = panel.StartConnection(acuConnection);
            panel.AddDevice(connectionId, DeviceAddress, true, true, IntegrationConsts.NonDefaultSCBK);

            var reply = await panel.OutputControl(connectionId, DeviceAddress, (OutputControls)TurnOffOutput);

            Assert.That(reply.ReplyData, Is.Not.Null);
            Assert.That(wire.LostReplies, Is.EqualTo(1));
            Assert.That(device.OutputControlCount, Is.EqualTo(1), "The PD acts on the command once");
            Assert.That(wire.RepliesSent.Count(type => type == ReplyType.CrypticData), Is.EqualTo(1),
                "The ACU does not have to set up a second secure channel session");
        }
        finally
        {
            await panel.Shutdown();
            await device.StopListening();
            acuConnection.Dispose();
        }
    }

    private static void AssertNak(IncomingMessage reply, ErrorCode errorCode, byte sequence)
    {
        Assert.That((ReplyType)reply.Type, Is.EqualTo(ReplyType.Nak));
        Assert.That(reply.Payload, Is.EqualTo([(byte)errorCode]));
        Assert.That(reply.Sequence, Is.EqualTo(sequence));
    }

    private static DeviceConfiguration CreateConfiguration(bool requireSecurity) =>
        new(new ClientIdentification([0x01, 0x02, 0x03], 12345))
        {
            Address = DeviceAddress,
            RequireSecurity = requireSecurity,
            SecurityKey = IntegrationConsts.NonDefaultSCBK
        };

    /// <summary>
    /// A PD on one end of a loopback connection, with the ACU's end to send it single frames through.
    /// </summary>
    private sealed class PdUnderTest : IAsyncDisposable
    {
        private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

        private readonly LoopbackOsdpConnection _acuConnection;
        private readonly SingleConnectionListener _listener;

        private PdUnderTest()
        {
            (_acuConnection, var deviceConnection) = LoopbackOsdpConnection.CreatePair();
            _listener = new SingleConnectionListener(deviceConnection);
        }

        public RecordingDevice Device { get; } = new(CreateConfiguration(requireSecurity: false));

        public static async Task<PdUnderTest> Start()
        {
            var pd = new PdUnderTest();
            await pd._acuConnection.Open();
            await pd.Device.StartListening(pd._listener);
            return pd;
        }

        public async Task<ReplyType> SendForReplyType(byte sequence, CommandData command) =>
            (ReplyType)(await Send(sequence, command)).Type;

        public async Task<IncomingMessage> Send(byte sequence, CommandData command, byte address = DeviceAddress,
            bool damageCheckCharacters = false)
        {
            var frame = new OutgoingMessage(address, new Control(sequence, true, false), command).BuildMessage(null);
            if (damageCheckCharacters) frame[^1] ^= 0x01;

            await _acuConnection.WriteAsync(frame);

            // The reply starts with a mark byte, then SOM, the address and a two-byte length
            var header = await Read(5);
            var rest = await Read((header[3] | (header[4] << 8)) + 1 - header.Length);
            return new IncomingMessage(header.Skip(1).Concat(rest).ToArray(), new ACUMessageSecureChannel());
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

        /// <summary>
        /// How many osdp_OUT commands to answer with osdp_BUSY before accepting one.
        /// </summary>
        public int BusyReplies { get; set; }

        protected override PayloadData HandleOutputControl(OutputControls commandPayload)
        {
            Interlocked.Increment(ref _outputControlCount);
            return BusyReplies-- > 0 ? new Busy() : new OutputStatus([false]);
        }
    }

    private sealed class Busy : Ack
    {
        public override byte Code => (byte)ReplyType.Busy;
    }

    /// <summary>
    /// The PD's end of the line, which loses the first reply of one type.
    /// </summary>
    private sealed class ReplyLosingConnection(IOsdpConnection inner, ReplyType replyToLose) : IOsdpConnection
    {
        private int _lostReplies;

        public int LostReplies => _lostReplies;

        public ConcurrentQueue<ReplyType> RepliesSent { get; } = new();

        public int BaudRate => inner.BaudRate;
        public bool IsOpen => inner.IsOpen;

        public TimeSpan ReplyTimeout
        {
            get => inner.ReplyTimeout;
            set => inner.ReplyTimeout = value;
        }

        public Task Open() => inner.Open();
        public Task Close() => inner.Close();
        public Task<int> ReadAsync(byte[] buffer, CancellationToken token) => inner.ReadAsync(buffer, token);
        public void Dispose() => inner.Dispose();

        public Task WriteAsync(byte[] buffer)
        {
            // The control byte follows the mark byte, SOM, address and length, and is followed by the
            // security block if there is one, and then the reply code
            const int controlByteIndex = 5;
            int securityBlockLength = (buffer[controlByteIndex] & 0x08) != 0 ? buffer[controlByteIndex + 1] : 0;
            var replyType = (ReplyType)buffer[controlByteIndex + 1 + securityBlockLength];
            RepliesSent.Enqueue(replyType);

            return replyType == replyToLose && Interlocked.CompareExchange(ref _lostReplies, 1, 0) == 0
                ? Task.CompletedTask
                : inner.WriteAsync(buffer);
        }
    }
}
