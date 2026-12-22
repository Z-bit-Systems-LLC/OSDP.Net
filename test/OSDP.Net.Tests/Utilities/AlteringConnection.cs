using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OSDP.Net.Connections;

namespace OSDP.Net.Tests.Utilities;

/// <summary>
/// One end of the line, where a test can change the frames written to it before they are delivered.
/// </summary>
/// <param name="inner">The connection that delivers the frames.</param>
/// <param name="alter">Gets the message code of each frame and a copy of the frame, which starts at its start
/// of message byte. The frame is delivered as this leaves it.</param>
internal sealed class AlteringConnection(IOsdpConnection inner, Action<byte, byte[]> alter) : IOsdpConnection
{
    public const int ControlByteIndex = 4;

    private const int MarkByteLength = 1;
    private const byte SecurityBlockFlag = 0x08;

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
        int securityBlockLength =
            (frame[ControlByteIndex] & SecurityBlockFlag) != 0 ? frame[ControlByteIndex + 1] : 0;

        alter(frame[ControlByteIndex + 1 + securityBlockLength], frame);

        return inner.WriteAsync([.. buffer.Take(MarkByteLength), .. frame]);
    }
}
