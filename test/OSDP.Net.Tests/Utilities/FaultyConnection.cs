using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OSDP.Net.Connections;
using OSDP.Net.Messages;

namespace OSDP.Net.Tests.Utilities;

/// <summary>
/// One end of the line, which loses or changes the frames written to it that a test picks, and records
/// every frame written.
/// </summary>
/// <param name="inner">The connection that delivers the frames.</param>
/// <param name="pickFate">Picks what happens to a frame, which starts at its start of message byte.</param>
/// <param name="frames">Records the frames as they were written, before anything happens to them. Both ends
/// of a line can share it to record the frames in the order they were sent.</param>
/// <param name="forge">Makes the frame, without its CRC filled in, that takes the place of one whose fate is
/// <see cref="FrameFate.Forged"/>.</param>
internal sealed class FaultyConnection(
    IOsdpConnection inner,
    Func<byte[], FrameFate> pickFate,
    ConcurrentQueue<byte[]> frames,
    Func<byte[], byte[]> forge = null) : IOsdpConnection
{
    private const int MarkByteLength = 1;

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
        var frame = buffer.Skip(MarkByteLength).ToArray();
        frames.Enqueue(frame.ToArray());

        switch (pickFate(frame))
        {
            case FrameFate.Lost:
                return Task.CompletedTask;
            case FrameFate.Damaged:
                frame[^1] ^= 0x01;
                break;
            case FrameFate.Tampered:
                // Ahead of the CRC, so in the authentication tag of a frame that has one
                frame[^3] ^= 0x01;
                Message.AddCrc(frame);
                break;
            case FrameFate.Forged:
                frame = forge(frame);
                Message.AddCrc(frame);
                break;
        }

        return inner.WriteAsync([.. buffer.Take(MarkByteLength), .. frame]);
    }
}

/// <summary>
/// What a <see cref="FaultyConnection"/> does with a frame.
/// </summary>
public enum FrameFate
{
    Delivered,

    /// <summary>
    /// The frame does not arrive.
    /// </summary>
    Lost,

    /// <summary>
    /// The frame arrives with a bad CRC, as line noise leaves it.
    /// </summary>
    Damaged,

    /// <summary>
    /// The frame arrives changed but with a CRC to match, so only its authentication tag shows the change.
    /// </summary>
    Tampered,

    /// <summary>
    /// Another frame, from someone who does not have the key, arrives in its place.
    /// </summary>
    Forged
}
