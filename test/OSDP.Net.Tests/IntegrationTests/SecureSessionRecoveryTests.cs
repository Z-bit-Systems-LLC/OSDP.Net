using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests.IntegrationTests;

/// <summary>
/// An ACU and a PD that get past a damaged reply, a rejected secure channel handshake and a refused command.
/// </summary>
[Category("Integration")]
public class SecureSessionRecoveryTests
{
    private const byte DeviceAddress = 0;

    private static readonly OutputControls TurnOffOutput =
        new([new OutputControl(0, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    private static readonly ReaderBuzzerControl Beep = new(0, ToneCode.Default, 1, 1, 1);

    /// <summary>
    /// The ACU asks for a damaged reply again on the same SQN (OSDP v2.2.2 subclause 7.1). It can't go by any
    /// field of the reply, so it must not take one that reads as a reset or as unencrypted for either.
    /// </summary>
    [TestCase(0x00, TestName = "DamagedReply_IsSentAgainInSameSession(CRC)")]
    [TestCase(0x03, TestName = "DamagedReply_IsSentAgainInSameSession(reads as SQN zero)")]
    [TestCase(0x08, TestName = "DamagedReply_IsSentAgainInSameSession(reads as unencrypted)")]
    [CancelAfter(20000)]
    public async Task DamagedReply_IsSentAgainInSameSession(byte controlBitsToClear)
    {
        int challenges = 0;
        int outputReplies = 0;
        await using var line = new Line(
            (code, _) =>
            {
                if (code == (byte)CommandType.SessionChallenge) challenges++;
            },
            (code, reply) =>
            {
                if (code != (byte)ReplyType.OutputStatusReport || outputReplies++ > 0) return;

                reply[AlteringConnection.ControlByteIndex] &= (byte)~controlBitsToClear;
                reply[^1] ^= 0x01;
            });
        await line.WaitForSecureChannel();

        var result = await line.Panel.OutputControl(line.ConnectionId, DeviceAddress, TurnOffOutput);

        Assert.That(result.ReplyData.OutputStatuses, Is.EqualTo(new[] { false }));
        Assert.That(outputReplies, Is.EqualTo(2), "The PD sends its reply again");
        Assert.That(line.Device.OutputControlCount, Is.EqualTo(1), "The PD acts on the command once");
        Assert.That(challenges, Is.EqualTo(1), "The session goes on");
    }

    /// <summary>
    /// The handshake has failed once the PD rejects the server cryptogram, so the ACU has to start a new one
    /// (OSDP v2.2.2 Annex D.1.3.4).
    /// </summary>
    [TestCase(SecureChannelVersion.OSDP2)]
    [TestCase(SecureChannelVersion.OSDP3)]
    [CancelAfter(20000)]
    public async Task RejectedServerCryptogram_IsFollowedByNewHandshake(SecureChannelVersion version)
    {
        int challenges = 0;
        int cryptograms = 0;
        await using var line = new Line(
            (code, command) =>
            {
                if (code == (byte)CommandType.SessionChallenge) challenges++;
                if (code != (byte)CommandType.ServerCryptogram || cryptograms++ > 0) return;

                command[^3] ^= 0x01;
                Message.AddCrc(command);
            },
            (_, _) => { },
            version);

        await line.WaitForSecureChannel();

        Assert.That(challenges, Is.EqualTo(2));
        Assert.That(cryptograms, Is.EqualTo(2));
    }

    /// <summary>
    /// An osdp_NAK 0x09 turns down the parameters of one command (OSDP v2.2.2 Table 47). It says nothing about
    /// the session, so the ACU has no reason to start a new one.
    /// </summary>
    [TestCase(SecureChannelVersion.OSDP2)]
    [TestCase(SecureChannelVersion.OSDP3)]
    [CancelAfter(20000)]
    public async Task CommandThePdCannotProcess_IsTurnedDownInSameSession(SecureChannelVersion version)
    {
        int challenges = 0;
        await using var line = new Line(
            (code, _) =>
            {
                if (code == (byte)CommandType.SessionChallenge) challenges++;
            },
            (_, _) => { },
            version);
        await line.WaitForSecureChannel();

        var exception = await Assert.ThrowsAsync<NackReplyException>(() =>
            line.Panel.ReaderBuzzerControl(line.ConnectionId, DeviceAddress, Beep));
        var result = await line.Panel.OutputControl(line.ConnectionId, DeviceAddress, TurnOffOutput);

        Assert.That(exception!.Reply.ErrorCode, Is.EqualTo(ErrorCode.UnableToProcessCommand));
        Assert.That(result.ReplyData.OutputStatuses, Is.EqualTo(new[] { false }));
        Assert.That(challenges, Is.EqualTo(1), "The session goes on");
    }

    /// <summary>
    /// The PD may not send this osdp_NAK unencrypted during a session (OSDP v2.2.2 Annex D), so one that does
    /// has lost the session and the ACU has to start a new one.
    /// </summary>
    [Test]
    [CancelAfter(20000)]
    public async Task UnencryptedNakThatPdCannotProcessCommand_IsFollowedByNewSession()
    {
        int challenges = 0;
        int outputReplies = 0;
        await using var line = new Line(
            (code, _) =>
            {
                if (code == (byte)CommandType.SessionChallenge) challenges++;
            },
            (code, reply) =>
            {
                if (code != (byte)ReplyType.OutputStatusReport || outputReplies++ > 0) return;

                // The error code can be followed by completion codes, so the frame keeps its length
                reply[AlteringConnection.ControlByteIndex] &= 0xF7;
                reply.AsSpan(AlteringConnection.ControlByteIndex + 1).Clear();
                reply[AlteringConnection.ControlByteIndex + 1] = (byte)ReplyType.Nak;
                reply[AlteringConnection.ControlByteIndex + 2] = (byte)ErrorCode.UnableToProcessCommand;
                Message.AddCrc(reply);
            });
        await line.WaitForSecureChannel();

        var exception = await Assert.ThrowsAsync<NackReplyException>(() =>
            line.Panel.OutputControl(line.ConnectionId, DeviceAddress, TurnOffOutput));
        var result = await line.Panel.OutputControl(line.ConnectionId, DeviceAddress, TurnOffOutput);

        Assert.That(exception!.Reply.ErrorCode, Is.EqualTo(ErrorCode.UnableToProcessCommand));
        Assert.That(result.ReplyData.OutputStatuses, Is.EqualTo(new[] { false }));
        Assert.That(challenges, Is.EqualTo(2), "The ACU starts a new session");
    }

    /// <summary>
    /// An ACU connected to a PD that requires a secure channel.
    /// </summary>
    private sealed class Line : IAsyncDisposable
    {
        private readonly ILoggerFactory _loggerFactory = LoggerFactory.Create(builder => builder
            .AddFilter("OSDP.Net", LogLevel.Debug)
            .SetMinimumLevel(LogLevel.Debug)
            .AddConsole());

        private readonly TaskCompletionSource<bool> _secureChannelEstablished =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly AlteringConnection _acuEnd;
        private readonly SingleConnectionListener _listener;

        private readonly SecureChannelVersion _version;

        public Line(Action<byte, byte[]> alterCommand, Action<byte, byte[]> alterReply,
            SecureChannelVersion version = SecureChannelVersion.OSDP2)
        {
            _version = version;
            var (acuConnection, deviceConnection) = LoopbackOsdpConnection.CreatePair();
            _acuEnd = new AlteringConnection(acuConnection, alterCommand);
            _listener = new SingleConnectionListener(new AlteringConnection(deviceConnection, alterReply));

            Device = new OutputDevice(new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], 12345))
            {
                Address = DeviceAddress,
                RequireSecurity = true,
                SecurityKey = SecurityKey,
                SecureChannelVersion = version
            }, _loggerFactory);

            Panel = new ControlPanel(_loggerFactory);
            Panel.ConnectionStatusChanged += (_, e) =>
            {
                if (e.IsConnected && e.IsSecureChannelEstablished) _secureChannelEstablished.TrySetResult(true);
            };
        }

        private byte[] SecurityKey => _version == SecureChannelVersion.OSDP3
            ? IntegrationConsts.OSDP3SCBK
            : IntegrationConsts.NonDefaultSCBK;

        public ControlPanel Panel { get; }

        public OutputDevice Device { get; }

        public Guid ConnectionId { get; private set; }

        public async Task WaitForSecureChannel()
        {
            await Device.StartListening(_listener);
            ConnectionId = Panel.StartConnection(_acuEnd);
            Panel.AddDevice(ConnectionId, DeviceAddress, true, true, SecurityKey, _version);

            var completed = await Task.WhenAny(_secureChannelEstablished.Task, Task.Delay(8000));
            Assert.That(completed, Is.SameAs(_secureChannelEstablished.Task), "Secure channel should be set up");
        }

        public async ValueTask DisposeAsync()
        {
            await Panel.Shutdown();
            await Device.StopListening();
            Device.Dispose();
            _listener.Dispose();
            _acuEnd.Dispose();
            _loggerFactory.Dispose();
        }
    }

    /// <summary>
    /// A PD that answers osdp_OUT with osdp_OSTATR, which tells its reply apart from the osdp_ACK to a poll, and
    /// that can't process any osdp_BUZ.
    /// </summary>
    private sealed class OutputDevice(DeviceConfiguration config, ILoggerFactory loggerFactory)
        : TestDevice(config, loggerFactory)
    {
        private int _outputControlCount;

        public int OutputControlCount => _outputControlCount;

        protected override PayloadData HandleOutputControl(OutputControls commandPayload)
        {
            Interlocked.Increment(ref _outputControlCount);
            return new OutputStatus([false]);
        }

        protected override PayloadData HandleBuzzerControl(ReaderBuzzerControl commandPayload) =>
            new Nak(ErrorCode.UnableToProcessCommand);
    }
}
