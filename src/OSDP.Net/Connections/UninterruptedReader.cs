using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace OSDP.Net.Connections;

/// <summary>
/// Reads from a stream whose reads can't be canceled, without losing the bytes that arrive after a read is
/// given up.
/// </summary>
/// <remarks>
/// On Windows, a read from a serial port goes on after its token is canceled, and takes the next bytes to arrive.
/// Those are the start of the next message, so the read is kept for the next call to finish. One caller at a
/// time can read.
/// </remarks>
/// <param name="stream">The stream to read from.</param>
internal sealed class UninterruptedReader(Stream stream)
{
    private Task<int> _read;
    private byte[] _block = [];
    private int _offset;
    private int _count;

    /// <summary>
    /// Reads the bytes that are there, or waits for some to arrive.
    /// </summary>
    /// <param name="buffer">Receives the bytes.</param>
    /// <param name="token">Gives up the wait.</param>
    /// <returns>The number of bytes read.</returns>
    /// <exception cref="TimeoutException">Nothing arrived before the token was canceled.</exception>
    public async Task<int> ReadAsync(byte[] buffer, CancellationToken token)
    {
        if (_count == 0)
        {
            _count = await FillBlock(buffer.Length, token).ConfigureAwait(false);
            _offset = 0;
        }

        int count = Math.Min(buffer.Length, _count);
        Buffer.BlockCopy(_block, _offset, buffer, 0, count);
        _offset += count;
        _count -= count;

        return count;
    }

    private async Task<int> FillBlock(int size, CancellationToken token)
    {
        bool isFromEarlierCall = _read != null;

        while (true)
        {
            _read ??= StartRead(size, token);

            if (await Task.WhenAny(_read, Task.Delay(Timeout.Infinite, token)).ConfigureAwait(false) != _read)
            {
                throw new TimeoutException();
            }

            var read = _read;
            _read = null;

            try
            {
                return await read.ConfigureAwait(false);
            }
            catch (Exception) when (isFromEarlierCall)
            {
                // Where reads can be canceled, the earlier call ended it. A stream that has failed fails the
                // next read as well.
                isFromEarlierCall = false;
            }
        }
    }

    private Task<int> StartRead(int size, CancellationToken token)
    {
        _block = new byte[size];
        return stream.ReadAsync(_block, 0, size, token);
    }
}
