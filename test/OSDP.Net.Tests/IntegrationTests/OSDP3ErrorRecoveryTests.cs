using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests.IntegrationTests;

/// <summary>
/// How an ACU and a PD recover from frames that are lost or changed on the line during an OSDP 3 session.
/// The ACU repeats a command in the very same frame and the PD answers it with the very same reply, so the
/// message counters of both stay in step and no nonce is used twice.
/// </summary>
[TestFixture]
[Category("Integration")]
public class OSDP3ErrorRecoveryTests
{
    private const byte DeviceAddress = 0;

    private static readonly OutputControls TurnOffOutput =
        new([new OutputControl(0, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    private static readonly ReaderBuzzerControl Beep = new(0, ToneCode.Default, 1, 1, 1);

    // The PD answers osdp_OUT with an osdp_OSTATR that has one byte of data, which no other reply here has
    private static readonly Func<byte[], bool> IsReplyToOutputControl = frame =>
        IsEncrypted(frame) && IsReply(frame) && EncryptedDataLength(frame) == 1;

    private static readonly Func<byte[], bool> IsOutputControl = frame =>
        IsEncrypted(frame) && !IsReply(frame) && EncryptedDataLength(frame) == 4;

    [TestCase(1)]
    [TestCase(2)]
    [CancelAfter(20000)]
    public async Task LostReply_IsSentAgainInSameSession(int timesLost)
    {
        await using var line = await Line.Start(replyFate: First(timesLost, IsReplyToOutputControl, FrameFate.Lost));

        var reply = await line.OutputControl(TurnOffOutput);

        Assert.That(reply.ReplyData, Is.Not.Null);
        Assert.That(line.Device.OutputControlCount, Is.EqualTo(1), "The PD acts on the command once");
        Assert.That(line.CountSent(IsOutputControl), Is.EqualTo(timesLost + 1));
        AssertSentInOneFrame(line, IsOutputControl);
        AssertSentInOneFrame(line, IsReplyToOutputControl);
        Assert.That(line.SessionsStarted, Is.EqualTo(1));
        line.AssertNoNonceIsUsedTwice();
    }

    [TestCase(1)]
    [TestCase(2)]
    [CancelAfter(20000)]
    public async Task LostCommand_IsSentAgainInSameSession(int timesLost)
    {
        await using var line = await Line.Start(commandFate: First(timesLost, IsOutputControl, FrameFate.Lost));

        var reply = await line.OutputControl(TurnOffOutput);

        Assert.That(reply.ReplyData, Is.Not.Null);
        Assert.That(line.Device.OutputControlCount, Is.EqualTo(1));
        AssertSentInOneFrame(line, IsOutputControl);
        Assert.That(line.SessionsStarted, Is.EqualTo(1));
        line.AssertNoNonceIsUsedTwice();
    }

    [Test]
    [CancelAfter(20000)]
    public async Task DamagedReply_IsSentAgainInSameSession()
    {
        await using var line = await Line.Start(replyFate: First(1, IsReplyToOutputControl, FrameFate.Damaged));

        var reply = await line.OutputControl(TurnOffOutput);

        Assert.That(reply.ReplyData, Is.Not.Null);
        Assert.That(line.Device.OutputControlCount, Is.EqualTo(1));
        AssertSentInOneFrame(line, IsReplyToOutputControl);
        Assert.That(line.SessionsStarted, Is.EqualTo(1));
        line.AssertNoNonceIsUsedTwice();
    }

    [Test]
    [CancelAfter(20000)]
    public async Task DamagedCommand_IsSentAgainInNewSession()
    {
        await using var line = await Line.Start(commandFate: First(1, IsOutputControl, FrameFate.Damaged));

        var reply = await line.OutputControl(TurnOffOutput);

        Assert.That(reply.ReplyData, Is.Not.Null);
        Assert.That(line.Device.OutputControlCount, Is.EqualTo(1));
        Assert.That(line.SessionsStarted, Is.EqualTo(2), "The PD ends the session (Annex D.6)");
        line.AssertNoNonceIsUsedTwice();
    }

    [TestCase(FrameFate.Lost)]
    [TestCase(FrameFate.Damaged)]
    [CancelAfter(20000)]
    public async Task ReplyThatNeverArrives_LeadsToNewSessionForNextCommand(FrameFate fate)
    {
        // The PD acted on the command and used the next counter value for its reply, but for all the ACU
        // knows it never received the command, so the ACU cannot tell which value comes next
        await using var line = await Line.Start(
            replyFate: First(DeviceProxy.RetryAmount + 1, IsReplyToOutputControl, fate));

        var givenUp = line.OutputControl(TurnOffOutput);
        await line.WaitUntil(() => line.SessionsStarted == 2);

        Assert.That(await line.Panel.ReaderBuzzerControl(line.ConnectionId, DeviceAddress, Beep), Is.True);
        Assert.That(givenUp.IsCompletedSuccessfully, Is.False);
        Assert.That(line.CountSent(IsReplyToOutputControl), Is.EqualTo(DeviceProxy.RetryAmount + 1));
        Assert.That(line.Device.OutputControlCount, Is.EqualTo(1));
        line.AssertNoNonceIsUsedTwice();
    }

    [Test]
    [CancelAfter(20000)]
    public async Task TamperedReply_LeadsToNewSession()
    {
        await using var line = await Line.Start(replyFate: First(1, IsReplyToOutputControl, FrameFate.Tampered));

        _ = line.OutputControl(TurnOffOutput);
        await line.WaitUntil(() => line.SessionsStarted == 2);

        Assert.That(await line.Panel.ReaderBuzzerControl(line.ConnectionId, DeviceAddress, Beep), Is.True);
        line.AssertNoNonceIsUsedTwice();
    }

    [Test]
    [CancelAfter(20000)]
    public async Task TamperedCommand_IsTurnedDownAndLeadsToNewSession()
    {
        await using var line = await Line.Start(commandFate: First(1, IsOutputControl, FrameFate.Tampered));

        _ = line.OutputControl(TurnOffOutput);
        await line.WaitUntil(() => line.SessionsStarted == 2);

        Assert.That(await line.Panel.ReaderBuzzerControl(line.ConnectionId, DeviceAddress, Beep), Is.True);
        Assert.That(line.Device.OutputControlCount, Is.Zero);
        Assert.That(line.CountSent(frame => IsNakOnSequenceZero(frame, ErrorCode.CommunicationSecurityNotMet)),
            Is.EqualTo(1));
        line.AssertNoNonceIsUsedTwice();
    }

    [Test]
    [CancelAfter(20000)]
    public async Task CommandRepeatedAfterBusy_IsEncryptedAgainInSameSession()
    {
        // The PD decrypted the command before it turned it down, so its counter has moved on
        await using var line = await Line.Start();
        line.Device.BusyReplies = 2;

        var reply = await line.OutputControl(TurnOffOutput);

        Assert.That(reply.ReplyData, Is.Not.Null);
        Assert.That(line.Device.OutputControlCount, Is.EqualTo(3));
        Assert.That(line.SessionsStarted, Is.EqualTo(1));
        line.AssertNoNonceIsUsedTwice();
    }

    [Test]
    [CancelAfter(20000)]
    public async Task LostBusy_IsSentAgainInSameSession()
    {
        // The PD in this library encrypts osdp_BUSY, so it looks like any other reply without data
        await using var line = await Line.Start();
        var device = line.Device;
        device.BusyReplies = 1;
        line.ReplyFate = First(1, frame => IsEncrypted(frame) && device.OutputControlCount == 1, FrameFate.Lost);

        var reply = await line.OutputControl(TurnOffOutput);

        Assert.That(reply.ReplyData, Is.Not.Null);
        Assert.That(line.Device.OutputControlCount, Is.EqualTo(2), "Once turned down as busy and once done");
        Assert.That(line.CountSent(IsOutputControl), Is.EqualTo(3));
        Assert.That(line.SessionsStarted, Is.EqualTo(1));
        line.AssertNoNonceIsUsedTwice();
    }

    [TestCase((byte)SecurityBlockType.ReplyMessageWithNoDataSecurityOSDP3)]
    [TestCase((byte)SecurityBlockType.ReplyMessageWithNoDataSecurity)]
    [CancelAfter(20000)]
    public async Task ForgedAckWithTagOfLastFrame_IsNotTakenForTheReply(byte securityBlockType)
    {
        // Such an osdp_ACK is not encrypted and has a 4-byte MAC. The last tag can be read off the line.
        await using var line = await Line.Start(replyFate: First(1, IsReplyToOutputControl, FrameFate.Forged));
        line.Forge = (reply, command) =>
        [
            Message.StartOfMessage, reply[1], 14, 0, reply[4],
            0x02, securityBlockType, (byte)ReplyType.Ack, .. command[^18..^14], 0, 0
        ];

        var forged = line.OutputControl(TurnOffOutput);
        await line.WaitUntil(() => line.SessionsStarted == 2);

        Assert.That(await line.Panel.ReaderBuzzerControl(line.ConnectionId, DeviceAddress, Beep), Is.True);
        Assert.That(forged.IsCompletedSuccessfully, Is.False);
        line.AssertNoNonceIsUsedTwice();
    }

    [Test]
    [CancelAfter(20000)]
    public async Task ForgedPlainTextAckToKeySet_IsNotTakenForTheReply()
    {
        // The PD turns the key down, so it goes on with the one it has
        await using var line = await Line.Start();
        var device = line.Device;
        line.ReplyFate = First(1, _ => device.KeySetCount == 1, FrameFate.Forged);
        line.Forge = (reply, _) =>
            [Message.StartOfMessage, reply[1], 8, 0, (byte)(reply[4] & 0x07), (byte)ReplyType.Ack, 0, 0];

        var forged = line.Panel.EncryptionKeySet(line.ConnectionId, DeviceAddress,
            new EncryptionKeyConfiguration(KeyType.SecureChannelBaseKeyAes256, new byte[32]));
        await line.WaitUntil(() => line.SessionsStarted == 2 || forged.IsCompleted);

        Assert.That(device.KeySetCount, Is.EqualTo(1));
        Assert.That(forged.IsCompletedSuccessfully, Is.False);
        Assert.That(await line.Panel.ReaderBuzzerControl(line.ConnectionId, DeviceAddress, Beep), Is.True);
        line.AssertNoNonceIsUsedTwice();
    }

    [TestCase((byte)SecurityBlockType.SecureConnectionSequenceStep2OSDP3)]
    [TestCase((byte)SecurityBlockType.SecureConnectionSequenceStep4OSDP3)]
    [CancelAfter(20000)]
    public async Task HandshakeReplyLost_SessionIsStillSetUp(byte securityBlockType)
    {
        await using var line = await Line.Start(replyFate:
            First(1, frame => SecurityBlockTypeOf(frame) == securityBlockType, FrameFate.Lost));

        var reply = await line.OutputControl(TurnOffOutput);

        Assert.That(reply.ReplyData, Is.Not.Null);
        line.AssertNoNonceIsUsedTwice();
    }

    /// <summary>
    /// Loses every 4th command and every 5th reply, polls included, so that no command needs more tries than
    /// the ACU makes.
    /// </summary>
    [Test]
    [CancelAfter(30000)]
    public async Task FramesLostThroughout_EverythingIsDoneOnceInOneSession()
    {
        const int outputControls = 15;
        int commands = 0, replies = 0;
        await using var line = await Line.Start(
            commandFate: frame => IsEncrypted(frame) && ++commands % 4 == 0 ? FrameFate.Lost : FrameFate.Delivered,
            replyFate: frame => IsEncrypted(frame) && ++replies % 5 == 0 ? FrameFate.Lost : FrameFate.Delivered);

        for (int count = 0; count < outputControls; count++)
        {
            Assert.That((await line.OutputControl(TurnOffOutput)).ReplyData, Is.Not.Null);
        }

        Assert.That(line.Device.OutputControlCount, Is.EqualTo(outputControls));
        Assert.That(line.SessionsStarted, Is.EqualTo(1));
        line.AssertNoNonceIsUsedTwice();
    }

    [Test]
    [CancelAfter(30000)]
    public async Task FileTransferStartedWhilePollIsUnanswered_CompletesInSameSession()
    {
        // The ACU stops polling during a file transfer, but still has to repeat the poll it has no reply to
        const int pollReplyToLose = 3, fragmentReplyToLose = 2;
        int pollReplies = 0, fragmentReplies = 0;
        var pollReplyLost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var line = await Line.Start(replyFate: frame =>
        {
            if (!IsEncrypted(frame)) return FrameFate.Delivered;
            if (EncryptedDataLength(frame) > 0)
            {
                return ++fragmentReplies == fragmentReplyToLose ? FrameFate.Lost : FrameFate.Delivered;
            }

            if (++pollReplies != pollReplyToLose) return FrameFate.Delivered;

            pollReplyLost.SetResult();
            return FrameFate.Lost;
        });
        var file = Enumerable.Range(0, 400).Select(index => (byte)(index % 251)).ToArray();
        line.Device.FileTransferReceiver = new FileTransferReceiver();
        await pollReplyLost.Task;

        var result = await line.Panel.FileTransfer(line.ConnectionId, DeviceAddress, 1, file, 128, _ => { });

        Assert.That(result, Is.EqualTo(FileTransferStatus.StatusDetail.FileContentsProcessed));
        Assert.That(line.Device.FileTransferReceiver.GetFile(), Is.EqualTo(file));
        Assert.That(line.SessionsStarted, Is.EqualTo(1));
        line.AssertNoNonceIsUsedTwice();
    }

    private static Func<byte[], FrameFate> First(int count, Func<byte[], bool> isPicked, FrameFate fate) =>
        frame => isPicked(frame) && count-- > 0 ? fate : FrameFate.Delivered;

    private static void AssertSentInOneFrame(Line line, Func<byte[], bool> isPicked) =>
        Assert.That(line.Frames.Where(isPicked).Select(Convert.ToHexString).Distinct().Count(), Is.EqualTo(1),
            "It is repeated in the same frame");

    private static bool IsReply(byte[] frame) => (frame[1] & 0x80) != 0;

    private static byte SecurityBlockTypeOf(byte[] frame) => (frame[4] & 0x08) != 0 ? frame[6] : (byte)0;

    private static bool IsEncrypted(byte[] frame) => SecurityBlockTypeOf(frame)
        is (byte)SecurityBlockType.CommandMessageWithDataSecurityOSDP3
        or (byte)SecurityBlockType.ReplyMessageWithDataSecurityOSDP3;

    /// <summary>
    /// The length of the data in an encrypted frame, which also holds a 7-byte header, the encrypted code, a
    /// 16-byte tag and a CRC.
    /// </summary>
    private static int EncryptedDataLength(byte[] frame) => frame.Length - 7 - 1 - 16 - 2;

    private static bool IsNakOnSequenceZero(byte[] frame, ErrorCode errorCode) =>
        IsReply(frame) && (frame[4] & 0x0B) == 0 && frame[5] == (byte)ReplyType.Nak && frame[6] == (byte)errorCode;

    /// <summary>
    /// An ACU and a PD on a line that loses and changes frames.
    /// </summary>
    private sealed class Line : IAsyncDisposable
    {
        private readonly SingleConnectionListener _listener;
        private readonly FaultyConnection _acuConnection;

        private Line(Func<byte[], FrameFate> commandFate, Func<byte[], FrameFate> replyFate)
        {
            var (acuConnection, deviceConnection) = LoopbackOsdpConnection.CreatePair();
            ReplyFate = replyFate;
            _acuConnection = new FaultyConnection(acuConnection, commandFate, Frames);
            _listener = new SingleConnectionListener(
                new FaultyConnection(deviceConnection, frame => ReplyFate(frame), Frames,
                    reply => Forge(reply, Frames.Last(frame => !IsReply(frame)))));
        }

        public RecordingDevice Device { get; } = new(new DeviceConfiguration(
            new ClientIdentification([0x01, 0x02, 0x03], 12345))
        {
            Address = DeviceAddress,
            RequireSecurity = true,
            SecurityKey = IntegrationConsts.OSDP3SCBK,
            SecureChannelVersion = SecureChannelVersion.OSDP3
        });

        /// <summary>
        /// Picks what happens to each frame that the PD sends.
        /// </summary>
        public Func<byte[], FrameFate> ReplyFate { get; set; }

        /// <summary>
        /// Makes a reply to put in the place of the one from the PD, given that one and the command.
        /// </summary>
        public Func<byte[], byte[], byte[]> Forge { get; set; } = (reply, _) => reply;

        public ControlPanel Panel { get; } = new();

        public Guid ConnectionId { get; private set; }

        /// <summary>
        /// The frames sent by both the ACU and the PD, in order.
        /// </summary>
        public ConcurrentQueue<byte[]> Frames { get; } = new();

        public int SessionsStarted => CountSent(frame =>
            SecurityBlockTypeOf(frame) == (byte)SecurityBlockType.SecureConnectionSequenceStep4OSDP3);

        public static async Task<Line> Start(Func<byte[], FrameFate> commandFate = null,
            Func<byte[], FrameFate> replyFate = null)
        {
            var line = new Line(commandFate ?? (_ => FrameFate.Delivered), replyFate ?? (_ => FrameFate.Delivered));
            await line.Device.StartListening(line._listener);
            line.ConnectionId = line.Panel.StartConnection(line._acuConnection);
            line.Panel.AddDevice(line.ConnectionId, DeviceAddress, true, true, IntegrationConsts.OSDP3SCBK,
                SecureChannelVersion.OSDP3);
            return line;
        }

        public Task<ReturnReplyData<OutputStatus>> OutputControl(OutputControls outputControls) =>
            Panel.OutputControl(ConnectionId, DeviceAddress, outputControls);

        public int CountSent(Func<byte[], bool> isPicked) => Frames.Count(isPicked);

        public async Task WaitUntil(Func<bool> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(8);
            while (!condition())
            {
                Assert.That(DateTime.UtcNow, Is.LessThan(deadline), "Timed out");
                await Task.Delay(5);
            }
        }

        /// <summary>
        /// Finds the session and the counter value that each encrypted frame was made with, and checks that
        /// no two different frames share both. GCM gives away the plaintext and the authentication key of
        /// frames that do.
        /// </summary>
        public void AssertNoNonceIsUsedTwice()
        {
            var frames = Frames.ToArray();
            var encryptedFrames = frames.Where(IsEncrypted).GroupBy(Convert.ToHexString)
                .Select(copies => copies.First()).ToArray();
            var sessions = SessionKeys(frames).ToArray();
            var used = new Dictionary<(int Session, uint Counter), string>();

            foreach (var frame in encryptedFrames)
            {
                var madeWith = FindNonce(frame, sessions, (uint)encryptedFrames.Length * 2);
                var hex = Convert.ToHexString(frame);
                Assert.That(used.TryAdd(madeWith, hex), Is.True, () =>
                    $"Session {madeWith.Session} counter {madeWith.Counter} is used for {used[madeWith]} and {hex}");
            }

            Assert.That(used, Is.Not.Empty);
        }

        private static IEnumerable<OSDP3SecurityContext> SessionKeys(byte[][] frames)
        {
            byte[] rndA = null;
            foreach (var frame in frames)
            {
                // The data follows a 5-byte header, a 3-byte security block and the command or reply code
                const int dataIndex = 9;
                switch (SecurityBlockTypeOf(frame))
                {
                    case (byte)SecurityBlockType.BeginNewSecureConnectionSequenceOSDP3:
                        rndA = frame.Skip(dataIndex).Take(16).ToArray();
                        break;
                    case (byte)SecurityBlockType.SecureConnectionSequenceStep2OSDP3:
                        var context = new OSDP3SecurityContext(IntegrationConsts.OSDP3SCBK)
                        {
                            ClientUID = frame.Skip(dataIndex).Take(8).ToArray()
                        };
                        context.DeriveSessionKeys(rndA, frame.Skip(dataIndex + 8).Take(16).ToArray());
                        yield return context;
                        break;
                }
            }
        }

        private static (int Session, uint Counter) FindNonce(byte[] frame, OSDP3SecurityContext[] sessions,
            uint counterLimit)
        {
            const int headerLength = 7, tagLength = 16, crcLength = 2;
            var ciphertext = frame.AsSpan()[headerLength..^(tagLength + crcLength)];
            var tag = frame.AsSpan()[^(tagLength + crcLength)..^crcLength];
            var plaintext = new byte[ciphertext.Length];

            for (int session = 0; session < sessions.Length; session++)
            {
                using var gcm = new AesGcm(sessions[session].SENC, tagLength);
                sessions[session].Establish();
                while (sessions[session].Counter < counterLimit)
                {
                    try
                    {
                        gcm.Decrypt(sessions[session].ComputeNonce(), ciphertext, tag, plaintext,
                            frame.AsSpan(0, headerLength));
                        return (session, sessions[session].Counter);
                    }
                    catch (AuthenticationTagMismatchException)
                    {
                        sessions[session].IncrementCounter();
                    }
                }
            }

            throw new AssertionException($"No session made {Convert.ToHexString(frame)}");
        }

        public async ValueTask DisposeAsync()
        {
            await Panel.Shutdown();
            await Device.StopListening();
            Device.Dispose();
            _listener.Dispose();
            _acuConnection.Dispose();
        }
    }

    /// <summary>
    /// A PD that counts the osdp_OUT commands it processes.
    /// </summary>
    private sealed class RecordingDevice(DeviceConfiguration config) : TestDevice(config, null)
    {
        private int _outputControlCount;

        public int OutputControlCount => _outputControlCount;

        public int KeySetCount { get; private set; }

        /// <summary>
        /// How many osdp_OUT commands to answer with osdp_BUSY before accepting one.
        /// </summary>
        public int BusyReplies { get; set; }

        protected override PayloadData HandleOutputControl(OutputControls commandPayload)
        {
            Interlocked.Increment(ref _outputControlCount);
            return BusyReplies-- > 0 ? new Busy() : new OutputStatus([false]);
        }

        protected override PayloadData HandleKeySettings(EncryptionKeyConfiguration commandPayload)
        {
            KeySetCount++;
            return new Nak(ErrorCode.UnableToProcessCommand);
        }

        protected override PayloadData HandleBuzzerControl(ReaderBuzzerControl commandPayload) => new Ack();
    }

    private sealed class Busy : Ack
    {
        public override byte Code => (byte)ReplyType.Busy;
    }
}
