using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Messages;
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

    [TestCase(ReplyType.CrypticData, TestName = "CardReadInReplyToHandshake_IsDropped(osdp_CHLNG)")]
    [TestCase(ReplyType.InitialRMac, TestName = "CardReadInReplyToHandshake_IsDropped(osdp_SCRYPT)")]
    public async Task CardReadInReplyToHandshake_IsDropped(ReplyType replaced)
    {
        int replacedReplies = 0;
        await using var line = new Line((code, reply) =>
        {
            if (code == (byte)replaced && replacedReplies++ == 0) ReplaceWithClearCardRead(reply);
        });

        await line.WaitForSecureChannel();

        Assert.That(replacedReplies, Is.GreaterThan(1), "The ACU asks for the dropped reply again");
        Assert.That(line.CardReads, Is.Zero);
    }

    [Test]
    public async Task CardReadInReplyToKeySet_IsDropped()
    {
        bool isKeySetReply = false;
        await using var line = new Line((_, reply) =>
        {
            if (!isKeySetReply) return;

            isKeySetReply = false;
            ReplaceWithClearCardRead(reply);
        });
        line.Device.KeySetHandled = () => isKeySetReply = true;
        await line.WaitForSecureChannel();

        // Left to time out, as the ACU does not take the replaced reply for the one to this command
        _ = line.Panel.EncryptionKeySet(line.ConnectionId, DeviceAddress,
            new EncryptionKeyConfiguration(KeyType.SecureChannelBaseKey, NewKey));

        await AssertCompletes(line.SessionEnded, "The ACU should end the session over a reply in the clear");
        Assert.That(line.CardReads, Is.Zero);
    }

    /// <summary>
    /// There are no session keys yet when the ACU is waiting for an osdp_CCRYPT. If it took an osdp_RMAC_I for
    /// the end of the handshake, it would report a secure channel, and could not build its next command.
    /// </summary>
    [Test]
    public async Task InitialRMacInReplyToChallenge_DoesNotEstablishSession()
    {
        int challenges = 0;
        var challengedAgain = NewSignal();
        using var pd = new ScriptedPdConnection(command =>
        {
            if (command.Type == (byte)CommandType.SessionChallenge && ++challenges == 3) challengedAgain.TrySetResult();
            return new ScriptedReply(command.Sequence, new InitialRMac(new byte[16], true));
        });
        bool reportedSecure = false;
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        panel.ConnectionStatusChanged += (_, e) => reportedSecure |= e.IsSecureChannelEstablished;

        var connectionId = panel.StartConnection(pd);
        panel.AddDevice(connectionId, DeviceAddress, true, true, IntegrationConsts.NonDefaultSCBK);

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
    /// Overwrites a reply with a clear-text osdp_RAW of the same length and with the same sequence number.
    /// </summary>
    private static void ReplaceWithClearCardRead(byte[] reply)
    {
        const int typeIndex = AlteringConnection.ControlByteIndex + 1;
        const int cardDataIndex = typeIndex + 5;
        const int crcLength = 2;
        int bitCount = (reply.Length - cardDataIndex - crcLength) * 8;

        reply[AlteringConnection.ControlByteIndex] &= unchecked((byte)~SecurityBlockFlag);
        reply.AsSpan(typeIndex).Clear();
        reply[typeIndex] = (byte)ReplyType.RawReaderData;
        reply[typeIndex + 3] = (byte)bitCount;
        reply[typeIndex + 4] = (byte)(bitCount >> 8);
        Message.AddCrc(reply);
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
        private readonly LoopbackOsdpConnection _acuEnd;
        private readonly SingleConnectionListener _listener;
        private int _cardReads;

        public Line(Action<byte, byte[]> alterReply)
        {
            (_acuEnd, var pdEnd) = LoopbackOsdpConnection.CreatePair();
            _listener = new SingleConnectionListener(new AlteringConnection(pdEnd, alterReply));
            Device = new KeySetDevice(new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], 12345))
            {
                Address = DeviceAddress,
                RequireSecurity = true,
                SecurityKey = IntegrationConsts.NonDefaultSCBK
            });

            Panel = new ControlPanel(NullLoggerFactory.Instance);
            Panel.RawCardDataReplyReceived += (_, _) => Interlocked.Increment(ref _cardReads);
            Panel.ConnectionStatusChanged += (_, e) =>
            {
                if (e.IsConnected && e.IsSecureChannelEstablished) _secureChannelEstablished.TrySetResult();
                if (_secureChannelEstablished.Task.IsCompleted && !e.IsSecureChannelEstablished)
                {
                    _sessionEnded.TrySetResult();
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

        public async Task WaitForSecureChannel()
        {
            await Device.StartListening(_listener);
            ConnectionId = Panel.StartConnection(_acuEnd);
            Panel.AddDevice(ConnectionId, DeviceAddress, true, true, IntegrationConsts.NonDefaultSCBK);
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
        /// Called when the PD has accepted a key, right before it replies.
        /// </summary>
        public Action KeySetHandled { get; set; }

        protected override PayloadData HandleKeySettings(EncryptionKeyConfiguration commandPayload)
        {
            KeySetHandled?.Invoke();
            return base.HandleKeySettings(commandPayload);
        }
    }
}
