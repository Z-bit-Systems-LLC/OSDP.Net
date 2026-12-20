using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace OSDP.Net.Connections;

/// <summary>
/// One connection shared by the devices of a <see cref="SharedConnectionListener"/>. It reads the connection
/// and gives each device's <see cref="SharedOsdpConnection"/> a copy of every byte, and writes their replies
/// to it one at a time.
/// </summary>
internal sealed class SharedLine
{
    private const int ReadBufferSize = 1024;

    // Some connections return no bytes rather than wait for some
    private static readonly TimeSpan EmptyReadPause = TimeSpan.FromMilliseconds(1);

    private readonly IOsdpConnection _connection;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<SharedOsdpConnection, byte> _deviceConnections = new();

    internal SharedLine(SharedConnectionListener owner, IOsdpConnection connection, ILogger logger)
    {
        Owner = owner;
        _connection = connection;
        _logger = logger;
    }

    internal SharedConnectionListener Owner { get; }

    internal int BaudRate => _connection.BaudRate;

    internal bool IsActive => !_stop.IsCancellationRequested && _connection.IsOpen;

    /// <summary>
    /// Opens a connection for one device, which receives every byte read from the line from now on.
    /// </summary>
    internal SharedOsdpConnection OpenDeviceConnection()
    {
        var deviceConnection = new SharedOsdpConnection(this);
        _deviceConnections.TryAdd(deviceConnection, 0);

        // Close already went through the connections, so one opened as the line closes is closed here
        if (!IsActive)
        {
            deviceConnection.Shut();
        }

        return deviceConnection;
    }

    internal void Release(SharedOsdpConnection deviceConnection) =>
        _deviceConnections.TryRemove(deviceConnection, out _);

    /// <summary>
    /// Reads the line until it closes or is stopped.
    /// </summary>
    internal async Task Run()
    {
        var buffer = new byte[ReadBufferSize];

        try
        {
            while (IsActive)
            {
                int count;
                try
                {
                    count = await _connection.ReadAsync(buffer, _stop.Token).ConfigureAwait(false);

                    if (count == 0)
                    {
                        await Task.Delay(EmptyReadPause, _stop.Token).ConfigureAwait(false);
                        continue;
                    }
                }
                catch (Exception) when (_stop.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception exception)
                {
                    _logger?.LogWarning(exception, "Error reading the shared connection");
                    break;
                }

                var received = new byte[count];
                Buffer.BlockCopy(buffer, 0, received, 0, count);

                foreach (var deviceConnection in _deviceConnections.Keys)
                {
                    deviceConnection.Deliver(received);
                }
            }
        }
        finally
        {
            Stop();
        }
    }

    internal void Stop() => _stop.Cancel();

    /// <summary>
    /// Writes a device's reply, after any reply another device is writing.
    /// </summary>
    internal async Task Write(byte[] buffer)
    {
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (IsActive)
            {
                await _connection.WriteAsync(buffer).ConfigureAwait(false);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>
    /// Stops the line, closes the devices' connections, and closes the connection once no reply is being
    /// written to it.
    /// </summary>
    internal async Task Close()
    {
        Stop();

        foreach (var deviceConnection in _deviceConnections.Keys)
        {
            deviceConnection.Shut();
        }

        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _connection.Close().ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
