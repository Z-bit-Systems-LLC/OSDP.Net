using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.IntegrationTests;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests;

/// <summary>
/// An ACU that gets replies in the clear which anyone on the line can send, without the secure channel key.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(20000)]
public class UnauthenticatedReplyTests
{
    private const byte DeviceAddress = 0;
    private const byte SecurityBlockFlag = 0x08;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private static readonly byte[] NewKey =
        [0xF0, 0xE1, 0xD2, 0xC3, 0xB4, 0xA5, 0x96, 0x87, 0x78, 0x69, 0x5A, 0x4B, 0x3C, 0x2D, 0x1E, 0x0F];

    private static EncryptionKeyConfiguration KeySetFor(SecureChannelVersion version) =>
        version == SecureChannelVersion.OSDP3
            ? new EncryptionKeyConfiguration(KeyType.SecureChannelBaseKeyAes256, [.. NewKey, .. NewKey])
            : new EncryptionKeyConfiguration(KeyType.SecureChannelBaseKey, NewKey);

    [TestCase(ReplyType.CrypticData, SecureChannelVersion.OSDP2,
        TestName = "CardReadInReplyToHandshake_IsDropped(osdp_CHLNG)")]
    [TestCase(ReplyType.InitialRMac, SecureChannelVersion.OSDP2,
        TestName = "CardReadInReplyToHandshake_IsDropped(osdp_SCRYPT)")]
    [TestCase(ReplyType.CrypticData, SecureChannelVersion.OSDP3,
        TestName = "CardReadInReplyToHandshake_IsDropped(osdp_CHLNG in OSDP 3)")]
    public async Task CardReadInReplyToHandshake_IsDropped(ReplyType replaced, SecureChannelVersion version)
    {
        int replacedReplies = 0;
        await using var line = new Line((code, reply) =>
        {
            if (code == (byte)replaced && replacedReplies++ == 0) ReplaceWithClearReply(reply, ReplyType.RawReaderData);
        }, version);

        await line.WaitForSecureChannel();

        Assert.That(replacedReplies, Is.GreaterThan(1), "The ACU asks for the dropped reply again");
        Assert.That(line.CardReads, Is.Zero);
    }

    /// <summary>
    /// An osdp_ACK that the PD did not send would make the ACU change to a key that the PD does not have.
    /// </summary>
    [Test]
    public async Task ClearTextReplyToKeySet_IsNotTaken([Values(ReplyType.RawReaderData, ReplyType.Ack)] ReplyType forged,
        [Values] SecureChannelVersion version)
    {
        bool isKeySetReply = false;
        await using var line = new Line((_, reply) =>
        {
            if (!isKeySetReply) return;

            isKeySetReply = false;
            ReplaceWithClearReply(reply, forged);
        }, version);
        // The PD turns the key down, so like one that never got the command it stays with its current key
        line.Device.KeySetHandler = () =>
        {
            isKeySetReply = true;
            return new Nak(ErrorCode.UnableToProcessCommand);
        };
        await line.WaitForSecureChannel();

        var keySet = line.Panel.EncryptionKeySet(line.ConnectionId, DeviceAddress, KeySetFor(version));

        await AssertCompletes(line.SessionEnded, "The ACU should end the session over a reply in the clear");
        await AssertCompletes(line.NewSessionStarted, "The ACU should start a new session with its current key");
        Assert.That(keySet.IsCompleted, Is.False, "The forged reply was taken for the one to the command");
        Assert.That(line.CardReads, Is.Zero);
    }

    /// <summary>
    /// Only a PD with the key can calculate the initial R-MAC, so any other value must not bring the secure
    /// channel up, nor leave the ACU unable to go on.
    /// </summary>
    [TestCase(0, false, TestName = "ForgedInitialRMac_DoesNotEstablishSession(empty, on SQN zero)")]
    [TestCase(16, false, TestName = "ForgedInitialRMac_DoesNotEstablishSession(wrong value, on SQN zero)")]
    [TestCase(16, true, TestName = "ForgedInitialRMac_DoesNotEstablishSession(wrong value)")]
    public async Task ForgedInitialRMac_DoesNotEstablishSession(int length, bool keepSequence)
    {
        int initialRMacs = 0;
        await using var line = new Line((code, reply) =>
        {
            if (code != (byte)ReplyType.InitialRMac || initialRMacs++ > 0) return;

            ReplaceInitialRMac(reply, length, keepSequence);
        });

        await line.WaitForSecureChannel();
        await line.Panel.IdReport(line.ConnectionId, DeviceAddress);

        Assert.That(initialRMacs, Is.EqualTo(2), "The ACU starts a new handshake");
        Assert.That(line.SecureReports, Is.EqualTo(1), "The forged osdp_RMAC_I does not bring the channel up");
    }

    /// <summary>
    /// An OSDP 3 osdp_RMAC_I has no value to check, but its sequence number is not protected either. One sent on
    /// SQN zero must not leave the ACU unable to go on.
    /// </summary>
    [Test]
    public async Task InitialRMacOnSequenceZeroInOSDP3_DoesNotStopTheAcu()
    {
        int initialRMacs = 0;
        await using var line = new Line((code, reply) =>
        {
            if (code == (byte)ReplyType.InitialRMac && initialRMacs++ == 0) ReplaceInitialRMac(reply, 0, false);
        }, SecureChannelVersion.OSDP3);

        await line.WaitForSecureChannel();
        await line.Panel.IdReport(line.ConnectionId, DeviceAddress);

        Assert.That(initialRMacs, Is.Not.Zero);
    }

    /// <summary>
    /// There are no session keys yet when the ACU is waiting for an osdp_CCRYPT. If it took an osdp_RMAC_I for
    /// the end of the handshake, it would report a secure channel, and could not build its next command.
    /// </summary>
    [Test]
    public async Task InitialRMacInReplyToChallenge_DoesNotEstablishSession([Values] SecureChannelVersion version)
    {
        int challenges = 0;
        var challengedAgain = NewSignal();
        using var pd = new ScriptedPdConnection(command =>
        {
            if (command.Type == (byte)CommandType.SessionChallenge && ++challenges == 3) challengedAgain.TrySetResult();
            var value = version == SecureChannelVersion.OSDP3 ? Array.Empty<byte>() : new byte[16];
            return new ScriptedReply(command.Sequence, new InitialRMac(value, true));
        });
        bool reportedSecure = false;
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        panel.ConnectionStatusChanged += (_, e) => reportedSecure |= e.IsSecureChannelEstablished;

        var connectionId = panel.StartConnection(pd);
        panel.AddDevice(connectionId, DeviceAddress, true, true, Line.KeyFor(version), version);

        await AssertCompletes(challengedAgain.Task, "The ACU should go on trying the handshake");
        await panel.Shutdown();
        Assert.That(reportedSecure, Is.False);
    }

    [Test]
    public async Task InitialRMacInReplyToPoll_DoesNotStopPolling()
    {
        const int answeredWithInitialRMac = 5;
        int polls = 0;
        var polledAgain = NewSignal();
        using var pd = new ScriptedPdConnection(command =>
        {
            polls++;
            if (polls == answeredWithInitialRMac)
            {
                return new ScriptedReply(command.Sequence, new InitialRMac(new byte[16], true));
            }

            if (polls == answeredWithInitialRMac + 3) polledAgain.TrySetResult();
            return ScriptedReply.AckTo(command);
        });
        var panel = new ControlPanel(NullLoggerFactory.Instance);

        await pd.ConnectOnline(panel, DeviceAddress);

        // Sooner than the 8 seconds after which the ACU would find the PD offline and start over
        await AssertCompletes(polledAgain.Task, "The ACU should go on polling", TimeSpan.FromSeconds(5));
        await panel.Shutdown();
    }

    /// <summary>
    /// Overwrites a reply with a clear-text one of the same length and with the same sequence number. An
    /// osdp_RAW is filled up with card data, and an osdp_ACK with bytes that the ACU ignores.
    /// </summary>
    private static void ReplaceWithClearReply(byte[] reply, ReplyType type)
    {
        const int typeIndex = AlteringConnection.ControlByteIndex + 1;
        const int cardDataIndex = typeIndex + 5;
        const int crcLength = 2;

        reply[AlteringConnection.ControlByteIndex] &= unchecked((byte)~SecurityBlockFlag);
        reply.AsSpan(typeIndex).Clear();
        reply[typeIndex] = (byte)type;
        if (type == ReplyType.RawReaderData)
        {
            int bitCount = (reply.Length - cardDataIndex - crcLength) * 8;
            reply[typeIndex + 3] = (byte)bitCount;
            reply[typeIndex + 4] = (byte)(bitCount >> 8);
        }

        Message.AddCrc(reply);
    }

    /// <summary>
    /// Overwrites the value in an osdp_RMAC_I with a wrong one, which can be shorter. The bytes left over
    /// follow the frame as line noise.
    /// </summary>
    private static void ReplaceInitialRMac(byte[] reply, int length, bool keepSequence)
    {
        const byte sequenceBits = 0x03;
        const int valueIndex = AlteringConnection.ControlByteIndex + 5;
        const int crcLength = 2;
        int frameLength = valueIndex + length + crcLength;

        if (!keepSequence) reply[AlteringConnection.ControlByteIndex] &= unchecked((byte)~sequenceBits);
        reply[2] = (byte)frameLength;
        reply.AsSpan(valueIndex).Clear();
        Message.AddCrc(reply.AsSpan(0, frameLength));
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static async Task AssertCompletes(Task task, string message, TimeSpan? timeout = null) =>
        Assert.That(await Task.WhenAny(task, Task.Delay(timeout ?? Timeout)), Is.SameAs(task), message);

    /// <summary>
    /// An ACU connected to a PD that requires a secure channel, on a line where the replies can be changed.
    /// </summary>
    private sealed class Line : IAsyncDisposable
    {
        private readonly TaskCompletionSource _secureChannelEstablished = NewSignal();
        private readonly TaskCompletionSource _sessionEnded = NewSignal();
        private readonly TaskCompletionSource _newSessionStarted = NewSignal();
        private readonly SecureChannelVersion _version;
        private readonly LoopbackOsdpConnection _acuEnd;
        private readonly SingleConnectionListener _listener;
        private int _cardReads;
        private int _secureReports;

        public Line(Action<byte, byte[]> alterReply, SecureChannelVersion version = SecureChannelVersion.OSDP2)
        {
            _version = version;
            (_acuEnd, var pdEnd) = LoopbackOsdpConnection.CreatePair();
            _listener = new SingleConnectionListener(new AlteringConnection(pdEnd, alterReply));
            Device = new KeySetDevice(new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], 12345))
            {
                Address = DeviceAddress,
                RequireSecurity = true,
                SecurityKey = KeyFor(version),
                SecureChannelVersion = version
            });

            Panel = new ControlPanel(NullLoggerFactory.Instance);
            Panel.RawCardDataReplyReceived += (_, _) => Interlocked.Increment(ref _cardReads);
            Panel.ConnectionStatusChanged += (_, e) =>
            {
                if (e.IsSecureChannelEstablished) Interlocked.Increment(ref _secureReports);

                if (_secureChannelEstablished.Task.IsCompleted && !e.IsSecureChannelEstablished)
                {
                    _sessionEnded.TrySetResult();
                }
                else if (e.IsConnected && e.IsSecureChannelEstablished)
                {
                    _secureChannelEstablished.TrySetResult();
                    if (_sessionEnded.Task.IsCompleted) _newSessionStarted.TrySetResult();
                }
            };
        }

        public ControlPanel Panel { get; }

        public KeySetDevice Device { get; }

        public Guid ConnectionId { get; private set; }

        public int CardReads => _cardReads;

        /// <summary>
        /// Completes when the ACU reports that the secure channel it had set up is gone.
        /// </summary>
        public Task SessionEnded => _sessionEnded.Task;

        /// <summary>
        /// Completes when the ACU reports a secure channel again after that.
        /// </summary>
        public Task NewSessionStarted => _newSessionStarted.Task;

        /// <summary>
        /// How many times the ACU has reported a secure channel.
        /// </summary>
        public int SecureReports => _secureReports;

        public static byte[] KeyFor(SecureChannelVersion version) =>
            version == SecureChannelVersion.OSDP3 ? IntegrationConsts.OSDP3SCBK : IntegrationConsts.NonDefaultSCBK;

        public async Task WaitForSecureChannel()
        {
            await Device.StartListening(_listener);
            ConnectionId = Panel.StartConnection(_acuEnd);
            Panel.AddDevice(ConnectionId, DeviceAddress, true, true, KeyFor(_version), _version);
            await AssertCompletes(_secureChannelEstablished.Task, "Secure channel should be set up");
        }

        public async ValueTask DisposeAsync()
        {
            await Panel.Shutdown();
            await Device.StopListening();
            Device.Dispose();
            _listener.Dispose();
            _acuEnd.Dispose();
        }
    }

    private sealed class KeySetDevice(DeviceConfiguration config) : TestDevice(config, null)
    {
        /// <summary>
        /// Handles an osdp_KEYSET, right before the PD replies.
        /// </summary>
        public Func<PayloadData> KeySetHandler { get; set; }

        protected override PayloadData HandleKeySettings(EncryptionKeyConfiguration commandPayload) =>
            KeySetHandler?.Invoke() ?? base.HandleKeySettings(commandPayload);
    }
}
