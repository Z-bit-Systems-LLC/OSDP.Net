using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Connections;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;

namespace OSDP.Net.Tests;

/// <summary>
/// Tests for the ACU resending a command that the PD answered with osdp_NAK 0x01, meaning the PD
/// received it with bad check characters (OSDP v2.2.2 subclause 5.8).
/// </summary>
[TestFixture]
[Category("Unit")]
public class CheckCharacterErrorRetryTests
{
    private const byte Address = 0;

    private static readonly OutputControls TurnOffOutput =
        new([new OutputControl(0, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    [Test]
    [CancelAfter(15000)]
    public async Task AcuResendsCommandWithSameSequence_WhenPdNaksBadCheckCharacters()
    {
        var pd = new CorruptingPdConnection(naksBeforeAck: 1);
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await StartOnlineConnection(panel, pd);

        var result = await panel.OutputControl(connectionId, Address, TurnOffOutput);

        Assert.That(result.Ack, Is.True);
        Assert.That(pd.OutputControlSequences, Has.Count.EqualTo(2));
        Assert.That(pd.OutputControlSequences.Distinct(), Has.Exactly(1).Items,
            "The command must be resent with the same SQN");

        await panel.Shutdown();
    }

    [Test]
    [CancelAfter(15000)]
    public async Task AcuStopsResending_WhenPdKeepsNakingBadCheckCharacters()
    {
        var pd = new CorruptingPdConnection(naksBeforeAck: int.MaxValue);
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await StartOnlineConnection(panel, pd);

        var exception = await Assert.ThrowsAsync<NackReplyException>(
            async () => await panel.OutputControl(connectionId, Address, TurnOffOutput));

        Assert.That(exception.Reply.ErrorCode, Is.EqualTo(ErrorCode.BadChecksumOrCrc));
        Assert.That(pd.OutputControlSequences, Has.Count.EqualTo(3), "The command is sent once and resent twice");

        await panel.Shutdown();
    }

    private static async Task<Guid> StartOnlineConnection(ControlPanel panel, IOsdpConnection pd)
    {
        var online = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.ConnectionStatusChanged += (_, e) =>
        {
            if (e.IsConnected) online.TrySetResult(true);
        };

        var connectionId = panel.StartConnection(pd);
        panel.AddDevice(connectionId, Address, true, false);

        var completed = await Task.WhenAny(online.Task, Task.Delay(5000));
        Assert.That(completed, Is.SameAs(online.Task), "Device should come online");
        return connectionId;
    }

    /// <summary>
    /// A PD that ACKs every command at its SQN, except that it answers the first osdp_OUT commands with
    /// osdp_NAK 0x01, as if line noise had damaged them.
    /// </summary>
    private sealed class CorruptingPdConnection(int naksBeforeAck) : IOsdpConnection
    {
        private readonly Pipe _replyPipe = new();
        private int _naksSent;

        public ConcurrentQueue<byte> OutputControlSequences { get; } = new();

        public bool IsOpen => true;
        public int BaudRate => 9600;
        public TimeSpan ReplyTimeout { get; set; } = TimeSpan.FromSeconds(2);

        public Task Open() => Task.CompletedTask;
        public Task Close() => Task.CompletedTask;

        public async Task WriteAsync(byte[] buffer)
        {
            // Skip the leading mark byte
            var command = new IncomingMessage(buffer.Skip(1).ToArray(), new ACUMessageSecureChannel());

            PayloadData replyData = new Ack();
            if (command.Type == (byte)CommandType.OutputControl)
            {
                OutputControlSequences.Enqueue(command.Sequence);
                if (_naksSent < naksBeforeAck)
                {
                    _naksSent++;
                    replyData = new Nak(ErrorCode.BadChecksumOrCrc);
                }
            }

            var reply = new OutgoingMessage(
                (byte)(Address | 0x80), new Control(command.Sequence, true, false), replyData);

            await _replyPipe.Writer.WriteAsync(reply.BuildMessage(null));
            await _replyPipe.Writer.FlushAsync();
        }

        public async Task<int> ReadAsync(byte[] buffer, CancellationToken token)
        {
            try
            {
                var result = await _replyPipe.Reader.ReadAsync(token);
                var readBuffer = result.Buffer;

                if (result.IsCanceled || (result.IsCompleted && readBuffer.IsEmpty))
                    return 0;

                var bytesToCopy = (int)Math.Min(buffer.Length, readBuffer.Length);
                var sliced = readBuffer.Slice(0, bytesToCopy);
                sliced.CopyTo(buffer.AsSpan());
                _replyPipe.Reader.AdvanceTo(sliced.End);
                return bytesToCopy;
            }
            catch (OperationCanceledException)
            {
                return 0;
            }
        }

        public void Dispose()
        {
            _replyPipe.Writer.Complete();
            _replyPipe.Reader.Complete();
        }
    }
}
