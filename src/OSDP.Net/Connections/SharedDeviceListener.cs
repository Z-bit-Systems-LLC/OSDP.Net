using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace OSDP.Net.Connections;

/// <summary>
/// The listener one device uses to listen on the connection of a <see cref="SharedConnectionListener"/>. It
/// gives the device a <see cref="SharedOsdpConnection"/> on each line the shared listener opens.
/// </summary>
internal sealed class SharedDeviceListener : IOsdpConnectionListener
{
    // The pause before a device whose handler returned while the line stayed open is given a new connection,
    // as a serial port listener pauses before it opens the port again
    private static readonly TimeSpan ReconnectDelay = TimeSpan.FromSeconds(1);

    private readonly SharedConnectionListener _owner;
    private readonly ILogger _logger;
    private readonly object _syncLock = new();
    private readonly List<Task> _lineTasks = [];
    private readonly ConcurrentDictionary<SharedOsdpConnection, byte> _connections = new();

    private Func<IOsdpConnection, Task> _connectionHandler;
    private CancellationTokenSource _stop;
    private volatile bool _isRunning;

    internal SharedDeviceListener(SharedConnectionListener owner, ILogger logger)
    {
        _owner = owner;
        _logger = logger;
    }

    /// <inheritdoc />
    public int BaudRate => _owner.BaudRate;

    /// <inheritdoc />
    public bool IsRunning => _isRunning;

    /// <inheritdoc />
    public int ConnectionCount => _connections.Count;

    /// <inheritdoc />
    public async Task Start(Func<IOsdpConnection, Task> newConnectionHandler)
    {
        if (newConnectionHandler == null) throw new ArgumentNullException(nameof(newConnectionHandler));

        lock (_syncLock)
        {
            if (_isRunning) return;

            _connectionHandler = newConnectionHandler;
            _stop = new CancellationTokenSource();
            _isRunning = true;
        }

        try
        {
            await _owner.Add(this).ConfigureAwait(false);
        }
        catch
        {
            // The shared listener has already taken the device off
            if (TryMarkStopped(out var stop, out var lineTasks))
            {
                await Detach(stop, lineTasks).ConfigureAwait(false);
            }

            throw;
        }
    }

    /// <inheritdoc />
    /// <remarks>Stops only this device. The shared connection stops after the last device stops.</remarks>
    public Task Stop() =>
        TryMarkStopped(out var stop, out var lineTasks)
            ? _owner.Remove(this, Detach(stop, lineTasks))
            : Task.CompletedTask;

    /// <inheritdoc />
    public void Dispose()
    {
        _ = Stop();
    }

    /// <summary>
    /// Starts giving the device connections on a line. The first is open by the time this returns, so the
    /// device misses nothing that arrives on the line from then on.
    /// </summary>
    internal void Attach(SharedLine line)
    {
        lock (_syncLock)
        {
            if (!_isRunning) return;

            var connectionHandler = _connectionHandler;
            var stopToken = _stop.Token;

            // Not left to the task, which can start after the next frame has arrived. The connection holds
            // what it receives until the handler reads it.
            var connection = OpenConnection(line);
            _lineTasks.Add(Task.Run(() => ListenOnLine(line, connection, connectionHandler, stopToken)));
        }
    }

    /// <summary>
    /// Marks the listener stopped, so that no line gives the device another connection, and hands back what
    /// is needed to detach it.
    /// </summary>
    private bool TryMarkStopped(out CancellationTokenSource stop, out Task[] lineTasks)
    {
        lock (_syncLock)
        {
            stop = _stop;
            lineTasks = _lineTasks.ToArray();

            if (!_isRunning) return false;

            _isRunning = false;
            _lineTasks.Clear();
            return true;
        }
    }

    /// <summary>
    /// Closes the device's connections, and completes when its handlers have returned.
    /// </summary>
    private static async Task Detach(CancellationTokenSource stop, Task[] lineTasks)
    {
        stop.Cancel();
        await Task.WhenAll(lineTasks).ConfigureAwait(false);
        stop.Dispose();
    }

    private SharedOsdpConnection OpenConnection(SharedLine line)
    {
        var connection = line.OpenDeviceConnection();
        _connections.TryAdd(connection, 0);
        return connection;
    }

    private async Task ListenOnLine(SharedLine line, SharedOsdpConnection connection,
        Func<IOsdpConnection, Task> connectionHandler, CancellationToken stopToken)
    {
        while (true)
        {
            try
            {
                using (stopToken.Register(connection.Shut))
                {
                    // Already closed if the device or the line stopped before this got to run
                    if (connection.IsOpen)
                    {
                        await connectionHandler(connection).ConfigureAwait(false);
                    }
                }
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, "Error in a device's handler for a shared connection");
            }
            finally
            {
                connection.Shut();
                _connections.TryRemove(connection, out _);
            }

            if (stopToken.IsCancellationRequested || !line.IsActive) break;

            try
            {
                await Task.Delay(ReconnectDelay, stopToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (stopToken.IsCancellationRequested || !line.IsActive) break;

            connection = OpenConnection(line);
        }
    }
}
