using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using OSDP.Net.Connections;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.ReplyData;

namespace OSDP.Net.Tests.Utilities;

/// <summary>
/// A connection to a fake PD that answers each clear-text command the ACU sends with the reply that a
/// script picks, and records the commands it receives. When the script returns null, the PD does not answer.
/// </summary>
internal sealed class ScriptedPdConnection(Func<IncomingMessage, ScriptedReply> script, int baudRate = 9600)
    : IOsdpConnection
{
    private readonly Pipe _replyPipe = new();

    /// <summary>
    /// The commands received, in the order they arrived.
    /// </summary>
    public ConcurrentQueue<IncomingMessage> Commands { get; } = new();

    public bool IsOpen => true;
    public int BaudRate => baudRate;
    public TimeSpan ReplyTimeout { get; set; } = TimeSpan.FromSeconds(2);

    public Task Open() => Task.CompletedTask;
    public Task Close() => Task.CompletedTask;

    /// <summary>
    /// Starts a connection from the panel to this PD, without secure channel, and waits for it to come online.
    /// </summary>
    public async Task<Guid> ConnectOnline(ControlPanel panel, byte address)
    {
        var online = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.ConnectionStatusChanged += (_, e) =>
        {
            if (e.IsConnected) online.TrySetResult(true);
        };

        var connectionId = panel.StartConnection(this);
        panel.AddDevice(connectionId, address, true, false);

        var completed = await Task.WhenAny(online.Task, Task.Delay(5000));
        Assert.That(completed, Is.SameAs(online.Task), "Device should come online");
        return connectionId;
    }

    public async Task WriteAsync(byte[] buffer)
    {
        // Skip the leading mark byte
        var command = new IncomingMessage(buffer.Skip(1).ToArray(), new ACUMessageSecureChannel());
        Commands.Enqueue(command);

        var reply = script(command);
        if (reply == null) return;

        var message = new OutgoingMessage((byte)(command.Address | 0x80),
            new Control(reply.Sequence, command.IsUsingCrc, false), reply.Data);

        var frame = message.BuildMessage(null);
        if (reply.HasBadCrc) frame[^1] ^= 0x01;

        await _replyPipe.Writer.WriteAsync(frame);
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

/// <summary>
/// The reply that a <see cref="ScriptedPdConnection"/> sends, and the SQN it is sent on.
/// </summary>
internal sealed record ScriptedReply(byte Sequence, PayloadData Data)
{
    /// <summary>
    /// Whether the reply arrives with a bad CRC, as line noise leaves it.
    /// </summary>
    public bool HasBadCrc { get; init; }

    public static ScriptedReply AckTo(IncomingMessage command) => new(command.Sequence, new Ack());
}
