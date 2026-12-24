using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using OSDP.Net.LineQuality;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Utilities;

namespace OSDP.Net.Tests.LineQuality
{
    /// <summary>
    /// Sends frames to the responder one at a time, to check which of them it answers.
    /// </summary>
    [TestFixture]
    public class LineQualityResponderTest
    {
        /// <summary>
        /// Long enough for the responder to drop a partial command, and far shorter than the
        /// <see cref="ResponderUnderTest"/> reply timeout, so a loaded build agent can't change the outcome.
        /// </summary>
        private static readonly TimeSpan NextCommandDelay = TimeSpan.FromMilliseconds(500);

        [TestCase(ReplyType.ManufactureSpecific)]
        [TestCase(ReplyType.Nak)]
        public async Task FrameWithTheReplyFlag_IsNotAnswered(ReplyType replyType)
        {
            await using var responder = new ResponderUnderTest();
            PayloadData reply = replyType == ReplyType.Nak
                ? new Nak(ErrorCode.UnknownCommandCode)
                : new EchoResponse(0x01, Array.Empty<byte>());

            await responder.Send(BuildReply(reply));
            await responder.Send(BuildEchoRequest(testSequence: 0x42));

            // Frames are handled in order, so an answer to the reply would arrive before this one
            await responder.AssertNextReplyAnswers(testSequence: 0x42);
            Assert.That(responder.RepliesSent, Is.EqualTo(1));
        }

        [Test]
        public async Task TransceiverThatEchoesWhatItSends_DoesNotMakeTheResponderAnswerItself()
        {
            await using var responder = new ResponderUnderTest(localEcho: true);

            for (byte testSequence = 0; testSequence < 3; testSequence++)
            {
                await responder.Send(BuildEchoRequest(testSequence));
                await responder.AssertNextReplyAnswers(testSequence);
            }

            Assert.That(responder.RepliesSent, Is.EqualTo(3));
        }

        [TestCase(1, TestName = "CommandThatStopsPartway_DoesNotCostTheNextOne(after SOM)")]
        [TestCase(3, TestName = "CommandThatStopsPartway_DoesNotCostTheNextOne(in the length)")]
        [TestCase(10, TestName = "CommandThatStopsPartway_DoesNotCostTheNextOne(in the data)")]
        [TestCase(14, TestName = "CommandThatStopsPartway_DoesNotCostTheNextOne(before the last CRC byte)")]
        public async Task CommandThatStopsPartway_DoesNotCostTheNextOne(int bytesReceived)
        {
            await using var responder = new ResponderUnderTest();

            await responder.Send(BuildEchoRequest(testSequence: 0x01).Take(bytesReceived).ToArray());
            await Task.Delay(NextCommandDelay);
            await responder.Send(BuildEchoRequest(testSequence: 0x02));

            await responder.AssertNextReplyAnswers(testSequence: 0x02);
            Assert.That(responder.RepliesSent, Is.EqualTo(1));
        }

        [Test]
        public async Task CommandReceivedInPieces_IsAnswered()
        {
            // A USB serial adapter with the default settings leaves pauses longer than the nominal 20 ms
            await using var responder = new ResponderUnderTest();
            var command = BuildEchoRequest(testSequence: 0x01);

            await responder.Send(command[..5]);
            await Task.Delay(TimeSpan.FromMilliseconds(40));
            await responder.Send(command[5..]);

            await responder.AssertNextReplyAnswers(testSequence: 0x01);
        }

        [Test]
        public void PartialCommand_IsDroppedBeforeTheControllerSendsTheNextOne()
        {
            Assert.That(LineTiming.InterCharacterTimeout,
                Is.LessThan(new LineQualityOptions().ResponseTimeout));
        }

        private static byte[] BuildEchoRequest(byte testSequence) =>
            WithoutDriverByte(new OutgoingMessage(LineQualityProtocol.TestAddress, new Control(1, true, false),
                    new EchoRequest(testSequence, TestPattern.AlternatingA, 0))
                .BuildMessage(ClearTextChannel.Instance));

        private static byte[] BuildReply(PayloadData payload)
        {
            var command = new IncomingMessage(BuildEchoRequest(testSequence: 0x01), ClearTextChannel.Instance);
            return WithoutDriverByte(new OutgoingReply(command, payload).BuildMessage(ClearTextChannel.Instance));
        }

        private static byte[] WithoutDriverByte(byte[] message) => message.Skip(1).ToArray();

        private sealed class ResponderUnderTest : IAsyncDisposable
        {
            private readonly CancellationTokenSource _cancellation = new(TimeSpan.FromSeconds(20));
            private readonly LoopbackConnection _controllerSide;
            private readonly LoopbackConnection _responderSide;
            private readonly Task _responderTask;

            public ResponderUnderTest(bool localEcho = false)
            {
                (_controllerSide, _responderSide) = LoopbackConnection.CreatePair(9600);
                _controllerSide.DiscardBuffersBeforeWrite = false;
                _responderSide.LocalEcho = localEcho;

                // This is how long an ACU waits for a reply. A responder that waits this long for the rest of
                // a command never drops it within the test.
                _responderSide.ReplyTimeout = TimeSpan.FromSeconds(30);

                _responderTask = new LineQualityResponder(_responderSide).RunAsync(_cancellation.Token);
            }

            public int RepliesSent => _responderSide.FramesWritten;

            public Task Send(byte[] data) => _controllerSide.WriteAsync(data);

            public async Task AssertNextReplyAnswers(byte testSequence)
            {
                var frame = await PdMessageSecureChannel.ReadFrame(_controllerSide, null, _cancellation.Token);
                Assert.That(frame, Is.Not.Null, "The responder did not reply");

                var reply = new IncomingMessage(frame, ClearTextChannel.Instance);
                Assert.That(reply.IsDataCorrect, Is.True);
                Assert.That(EchoResponse.TryParse(reply.Payload, out var response), Is.True,
                    $"The responder sent {(ReplyType)reply.Type} rather than an echo response");
                Assert.That(response.SequenceNumber, Is.EqualTo(testSequence));
                Assert.That(response.Status, Is.EqualTo(EchoStatus.Success));
            }

            public async ValueTask DisposeAsync()
            {
                await _cancellation.CancelAsync();

                try
                {
                    await _responderTask;
                }
                catch (OperationCanceledException)
                {
                    // Canceling is how the responder is stopped
                }

                _cancellation.Dispose();
            }
        }
    }
}
