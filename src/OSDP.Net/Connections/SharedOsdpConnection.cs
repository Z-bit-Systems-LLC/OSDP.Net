using System;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace OSDP.Net.Connections;

/// <summary>
/// One device's connection to a <see cref="SharedLine"/>. It reads a copy of every byte that arrives on the
/// line, and writes through the line.
/// </summary>
internal sealed class SharedOsdpConnection : OsdpConnection
{
    // How many reads from the line a device can fall behind before its oldest bytes are dropped, as bytes
    // are lost on a real bus by a PD that stops reading
    private const int ReceivedBlockLimit = 1024;

    private readonly SharedLine _line;
    private readonly Channel<byte[]> _received = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(ReceivedBlockLimit)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true
        });

    private byte[] _block;
    private int _blockOffset;
    private int _isClosed;

    internal SharedOsdpConnection(SharedLine line) : base(line.BaudRate)
    {
        _line = line;
        IsOpen = true;
    }

    /// <inheritdoc />
    public override bool IsOpen => base.IsOpen && _line.IsActive;

    /// <summary>
    /// Gets whether other devices read the same line, so that the broadcast address must go unanswered.
    /// </summary>
    internal bool SharesLineWithOtherDevices => _line.Owner.DeviceCount > 1;

    /// <inheritdoc />
    /// <remarks>The connection is open from the start, and a closed one can't be opened again.</remarks>
    public override Task Open()
    {
        if (Volatile.Read(ref _isClosed) == 1)
        {
            throw new InvalidOperationException("A closed connection to a shared line can't be opened again");
        }

        return Task.CompletedTask;
    }

    /// <inheritdoc />
    /// <remarks>Closes only this device's connection, not the shared line.</remarks>
    public override Task Close()
    {
        Shut();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public override Task WriteAsync(byte[] buffer) => IsOpen ? _line.Write(buffer) : Task.CompletedTask;

    /// <inheritdoc />
    public override async Task<int> ReadAsync(byte[] buffer, CancellationToken token)
    {
        if (_block == null)
        {
            try
            {
                if (!await _received.Reader.WaitToReadAsync(token).ConfigureAwait(false))
                {
                    return 0;
                }
            }
            catch (OperationCanceledException)
            {
                return 0;
            }

            if (!_received.Reader.TryRead(out _block))
            {
                return 0;
            }

            _blockOffset = 0;
        }

        int count = Math.Min(buffer.Length, _block.Length - _blockOffset);
        Buffer.BlockCopy(_block, _blockOffset, buffer, 0, count);
        _blockOffset += count;

        if (_blockOffset == _block.Length)
        {
            _block = null;
        }

        return count;
    }

    /// <summary>
    /// Queues bytes read from the line for this device to read.
    /// </summary>
    internal void Deliver(byte[] received) => _received.Writer.TryWrite(received);

    /// <summary>
    /// Closes the connection. A read waiting for bytes returns none.
    /// </summary>
    internal void Shut()
    {
        if (Interlocked.Exchange(ref _isClosed, 1) == 1) return;

        IsOpen = false;
        _received.Writer.TryComplete();
        _line.Release(this);
    }
}
