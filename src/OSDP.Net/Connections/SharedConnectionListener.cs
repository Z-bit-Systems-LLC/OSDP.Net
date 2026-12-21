using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace OSDP.Net.Connections;

/// <summary>
/// Lets several Peripheral Devices (PDs) share one connection, the way PDs share an RS-485 bus.
/// </summary>
/// <remarks>
/// <para>
/// Start each <see cref="Device"/> with its own listener from <see cref="CreateDeviceListener"/>. Each device
/// reads its own copy of every byte that arrives on the shared connection and ignores frames sent to other
/// addresses, as a PD on a real bus does. Replies are written to the shared connection one at a time. Give
/// each device its own address.
/// </para>
/// <para>
/// While more than one device shares the connection, none of them answers the broadcast address 0x7F,
/// which assumes a single PD (OSDP v2.2.2 subclause 5.4). An ACU therefore can't find such a connection with
/// <see cref="ControlPanel.DiscoverDevice(System.Collections.Generic.IEnumerable{IOsdpConnection}, PanelCommands.DeviceDiscover.DiscoveryOptions)"/>.
/// </para>
/// <para>
/// One connection runs at one baud rate. A device on a shared connection that accepts osdp_COMSET should
/// answer with the rate the connection already runs at, and keep its address if another device has the new
/// one: a PD that can't comply replies with the values it will use (OSDP v2.2.2 subclause 6.13).
/// </para>
/// <para>
/// The listener given to the constructor starts when the first device starts listening and stops after the
/// last one stops. A device can stop and start again without disturbing the others. This instance owns that
/// listener and disposes it.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// using var line = new SharedConnectionListener(new SerialPortConnectionListener("COM3", 9600));
///
/// await readerOne.StartListening(line.CreateDeviceListener());
/// await readerTwo.StartListening(line.CreateDeviceListener());
/// </code>
/// </example>
public sealed class SharedConnectionListener : IDisposable
{
    private readonly IOsdpConnectionListener _listener;
    private readonly ILogger _logger;
    private readonly object _syncLock = new();
    private readonly List<SharedDeviceListener> _devices = [];
    private readonly List<SharedLine> _lines = [];

    private bool _isListening;
    private bool _isDisposed;

    // The last stop of the shared listener, which a start that follows it waits for
    private Task _stopping = Task.CompletedTask;

    /// <summary>
    /// Initializes a new instance of the <see cref="SharedConnectionListener"/> class.
    /// </summary>
    /// <param name="listener">The listener for the connection that the devices share. This instance
    /// starts, stops and disposes it.</param>
    /// <param name="loggerFactory">Optional logger factory for diagnostic logging.</param>
    public SharedConnectionListener(IOsdpConnectionListener listener, ILoggerFactory loggerFactory = null)
    {
        _listener = listener ?? throw new ArgumentNullException(nameof(listener));
        _logger = loggerFactory?.CreateLogger<SharedConnectionListener>();
    }

    /// <summary>
    /// Gets the baud rate of the shared connection.
    /// </summary>
    public int BaudRate => _listener.BaudRate;

    /// <summary>
    /// Gets the number of devices listening on the shared connection.
    /// </summary>
    public int DeviceCount
    {
        get
        {
            lock (_syncLock)
            {
                return _devices.Count;
            }
        }
    }

    /// <summary>
    /// Creates a listener for one device to listen on the shared connection with.
    /// </summary>
    /// <returns>A listener to pass to <see cref="Device.StartListening"/>.</returns>
    public IOsdpConnectionListener CreateDeviceListener()
    {
        lock (_syncLock)
        {
            if (_isDisposed) throw new ObjectDisposedException(nameof(SharedConnectionListener));
        }

        return new SharedDeviceListener(this, _logger);
    }

    /// <summary>
    /// Stops every device listening on the shared connection, and disposes the listener for it.
    /// </summary>
    public void Dispose()
    {
        SharedDeviceListener[] devices;
        lock (_syncLock)
        {
            if (_isDisposed) return;
            _isDisposed = true;
            devices = _devices.ToArray();
        }

        // The listener is disposed once the devices have stopped, so that it isn't stopped twice at once
        _ = Task.WhenAll(devices.Select(device => device.Stop()))
            .ContinueWith(_ => _listener.Dispose(), TaskScheduler.Default);
    }

    internal async Task Add(SharedDeviceListener device)
    {
        Task stopping;
        bool start;
        lock (_syncLock)
        {
            if (_isDisposed) throw new ObjectDisposedException(nameof(SharedConnectionListener));

            _devices.Add(device);
            foreach (var line in _lines)
            {
                device.Attach(line);
            }

            start = !_isListening;
            _isListening = true;
            stopping = _stopping;
        }

        if (!start) return;

        try
        {
            await stopping.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _logger?.LogWarning(exception, "The shared connection did not stop cleanly");
        }

        try
        {
            await _listener.Start(ListenOnLine).ConfigureAwait(false);
        }
        catch
        {
            // The next device to start tries again
            lock (_syncLock)
            {
                _devices.Remove(device);
                _isListening = false;
            }

            throw;
        }
    }

    /// <summary>
    /// Takes a device off the shared connection, and stops listening once the last device is detached.
    /// </summary>
    /// <param name="device">The device to take off.</param>
    /// <param name="detached">Completes when the device's connections are closed and its handlers have
    /// returned.</param>
    internal Task Remove(SharedDeviceListener device, Task detached)
    {
        lock (_syncLock)
        {
            _devices.Remove(device);

            if (_devices.Count == 0 && _isListening)
            {
                _isListening = false;
                _stopping = Task.Run(() => StopListening(detached));
                return _stopping;
            }
        }

        return detached;
    }

    private async Task StopListening(Task lastDeviceDetached)
    {
        await lastDeviceDetached.ConfigureAwait(false);

        SharedLine[] lines;
        lock (_syncLock)
        {
            lines = _lines.ToArray();
        }

        // Stops reading first, as some connections don't end a read when they are closed
        foreach (var line in lines)
        {
            line.Stop();
        }

        await _listener.Stop().ConfigureAwait(false);
    }

    private async Task ListenOnLine(IOsdpConnection connection)
    {
        var line = new SharedLine(this, connection, _logger);

        lock (_syncLock)
        {
            _lines.Add(line);
            foreach (var device in _devices)
            {
                device.Attach(line);
            }
        }

        _logger?.LogDebug("Shared connection opened with {DeviceCount} device(s) listening", DeviceCount);

        try
        {
            await line.Run().ConfigureAwait(false);
        }
        finally
        {
            lock (_syncLock)
            {
                _lines.Remove(line);
            }

            await line.Close().ConfigureAwait(false);
            _logger?.LogDebug("Shared connection closed");
        }
    }
}
