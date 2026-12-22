using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using OSDP.Net.Connections;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests.Connections;

/// <summary>
/// Several PDs listening on one in-memory connection through a <see cref="SharedConnectionListener"/>.
/// </summary>
[TestFixture]
[Category("Integration")]
public class SharedConnectionListenerTest
{
    private const byte BroadcastAddress = 0x7F;
    private const byte ReplyFlag = 0x80;

    // A frame read by ReadFrame starts at the start of message byte, so its reply code is at index 5
    private const int ReplyCodeIndex = 5;

    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan NoReplyTimeout = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan OnlineTimeout = TimeSpan.FromSeconds(10);

    private readonly List<Device> _devices = [];

    private ILoggerFactory _loggerFactory;
    private LoopbackOsdpConnection _acuConnection;
    private SharedConnectionListener _line;
    private ControlPanel _panel;
    private Guid _connectionId;

    [SetUp]
    public void Setup()
    {
        _loggerFactory = LoggerFactory.Create(builder =>
        {
            builder
                .AddFilter("OSDP.Net", LogLevel.Debug)
                .SetMinimumLevel(LogLevel.Debug)
                .AddConsole();
        });

        // NUnit reuses the fixture instance, so clear whatever the last test started
        _devices.Clear();
        _panel = null;

        (_acuConnection, var deviceConnection) = LoopbackOsdpConnection.CreatePair();
        _line = new SharedConnectionListener(new SingleConnectionListener(deviceConnection), _loggerFactory);
    }

    [TearDown]
    public async Task Teardown()
    {
        await (_panel?.Shutdown() ?? Task.CompletedTask);

        foreach (var device in _devices)
        {
            await device.StopListening();
            device.Dispose();
        }

        _line.Dispose();
        _acuConnection.Dispose();
        _loggerFactory.Dispose();
    }

    [Test]
    public async Task DevicesOnOneConnection_EachAnswerAtTheirOwnAddress()
    {
        await StartDevice(address: 0);
        await StartDevice(address: 1);
        StartPanel();
        var online = Task.WhenAll(WhenOnline(0, secure: false), WhenOnline(1, secure: false));

        _panel.AddDevice(_connectionId, 0, useCrc: true, useSecureChannel: false);
        _panel.AddDevice(_connectionId, 1, useCrc: true, useSecureChannel: false);
        await AssertCompletes(online, "Both devices did not come online", OnlineTimeout);

        var first = await _panel.IdReport(_connectionId, 0);
        var second = await _panel.IdReport(_connectionId, 1);

        Assert.That(first.SerialNumber, Is.EqualTo(0));
        Assert.That(second.SerialNumber, Is.EqualTo(1));
    }

    [Test]
    public async Task DevicesOnOneConnection_EstablishSecureChannelsWithTheirOwnKeys()
    {
        byte[] firstKey = [.. Enumerable.Range(0x10, 16).Select(value => (byte)value)];
        byte[] secondKey = [.. Enumerable.Range(0x40, 16).Select(value => (byte)value)];
        await StartDevice(address: 0, firstKey);
        await StartDevice(address: 1, secondKey);
        StartPanel();
        var online = Task.WhenAll(WhenOnline(0, secure: true), WhenOnline(1, secure: true));

        _panel.AddDevice(_connectionId, 0, useCrc: true, useSecureChannel: true, firstKey);
        _panel.AddDevice(_connectionId, 1, useCrc: true, useSecureChannel: true, secondKey);
        await AssertCompletes(online, "Both devices did not come online on a secure channel", OnlineTimeout);

        var first = await _panel.IdReport(_connectionId, 0);
        var second = await _panel.IdReport(_connectionId, 1);

        Assert.That(first.SerialNumber, Is.EqualTo(0));
        Assert.That(second.SerialNumber, Is.EqualTo(1));
    }

    [Test]
    public async Task DevicesOnOneConnection_KeepTheirOwnOSDP3Sessions()
    {
        byte[] firstKey = [.. Enumerable.Range(0x10, 32).Select(value => (byte)value)];
        byte[] secondKey = [.. Enumerable.Range(0x40, 32).Select(value => (byte)value)];
        await StartDevice(address: 0, firstKey, SecureChannelVersion.OSDP3);
        await StartDevice(address: 1, secondKey, SecureChannelVersion.OSDP3);
        StartPanel();
        var connectionsLost = new ConcurrentQueue<byte>();
        _panel.ConnectionStatusChanged += (_, e) =>
        {
            if (!e.IsConnected) connectionsLost.Enqueue(e.Address);
        };
        var online = Task.WhenAll(WhenOnline(0, secure: true), WhenOnline(1, secure: true));

        _panel.AddDevice(_connectionId, 0, useCrc: true, useSecureChannel: true, firstKey, SecureChannelVersion.OSDP3);
        _panel.AddDevice(_connectionId, 1, useCrc: true, useSecureChannel: true, secondKey, SecureChannelVersion.OSDP3);
        await AssertCompletes(online, "Both devices did not come online on a secure channel", OnlineTimeout);
        int connectionsLostBefore = connectionsLost.Count;

        // Each device reads the frames encrypted for the other one
        for (int round = 0; round < 5; round++)
        {
            Assert.That((await _panel.IdReport(_connectionId, 0)).SerialNumber, Is.EqualTo(0));
            Assert.That((await _panel.IdReport(_connectionId, 1)).SerialNumber, Is.EqualTo(1));
        }

        Assert.That(connectionsLost, Has.Count.EqualTo(connectionsLostBefore));
    }

    [Test]
    public async Task BroadcastAddress_IsNotAnsweredWhileDevicesShareTheConnection()
    {
        await StartDevice(address: 0);
        await StartDevice(address: 1);

        var reply = await SendAndReadReply(BuildPoll(BroadcastAddress), NoReplyTimeout);

        Assert.That(reply, Is.Null, "A device answered the broadcast address on a shared connection");
    }

    [Test]
    public async Task BroadcastAddress_IsAnsweredByADeviceAloneOnTheConnection()
    {
        await StartDevice(address: 3);

        var reply = await SendAndReadReply(BuildPoll(BroadcastAddress), ReplyTimeout);

        Assert.That(reply, Is.Not.Null, "The device did not answer the broadcast address");
        Assert.That(reply[1], Is.EqualTo(BroadcastAddress | ReplyFlag));
        Assert.That(reply[ReplyCodeIndex], Is.EqualTo((byte)ReplyType.Ack));
    }

    [Test]
    public async Task DeviceStopping_LeavesTheOtherListening()
    {
        var first = await StartDevice(address: 0);
        await StartDevice(address: 1);

        await first.StopListening();

        Assert.That(await SendAndReadReply(BuildPoll(0), NoReplyTimeout), Is.Null,
            "The stopped device answered");
        var reply = await SendAndReadReply(BuildPoll(1), ReplyTimeout);
        Assert.That(reply, Is.Not.Null, "The device still listening did not answer");
        Assert.That(reply[1], Is.EqualTo(1 | ReplyFlag));

        // Alone on the connection now, it answers the broadcast address
        var broadcastReply = await SendAndReadReply(BuildPoll(BroadcastAddress), ReplyTimeout);
        Assert.That(broadcastReply, Is.Not.Null, "The device left alone did not answer the broadcast address");
    }

    [Test]
    public async Task DeviceStartingLater_JoinsTheConnection()
    {
        await StartDevice(address: 0);
        Assert.That(await SendAndReadReply(BuildPoll(0), ReplyTimeout), Is.Not.Null,
            "The first device did not answer");

        var second = await StartDevice(address: 1);
        var reply = await SendAndReadReply(BuildPoll(1), ReplyTimeout);

        Assert.That(reply, Is.Not.Null, "The device that started later did not answer");
        Assert.That(reply[1], Is.EqualTo(1 | ReplyFlag));
        Assert.That(second.IsConnected, Is.True);
    }

    [Test]
    public async Task DeviceStarting_IsOnTheLineByTheTimeStartReturns()
    {
        // A device that joins the line any later misses a command sent as soon as it has started. Several
        // start, as one that joins late can still win the race against the check.
        const int deviceCount = 20;

        for (int device = 0; device < deviceCount; device++)
        {
            var listener = _line.CreateDeviceListener();
            await listener.Start(ReadUntilClosed);

            Assert.That(listener.ConnectionCount, Is.EqualTo(1), $"Device {device} started without a connection");
        }

        return;

        static async Task ReadUntilClosed(IOsdpConnection connection)
        {
            while (connection.IsOpen)
            {
                await connection.ReadAsync(new byte[1], CancellationToken.None);
            }
        }
    }

    [Test]
    public async Task DeviceRestarting_AnswersAgain()
    {
        // As a device does after osdp_COMSET changes its address, while another keeps the line open
        var first = await StartDevice(address: 0);
        await StartDevice(address: 1);

        await first.StopListening();
        await first.StartListening(_line.CreateDeviceListener());
        var reply = await SendAndReadReply(BuildPoll(0), ReplyTimeout);

        Assert.That(reply, Is.Not.Null, "The restarted device did not answer");
        Assert.That(reply[1], Is.EqualTo(0 | ReplyFlag));
    }

    [Test]
    public async Task ListenerFailingToStart_IsStartedAgainByTheNextDevice()
    {
        var (acuConnection, deviceConnection) = LoopbackOsdpConnection.CreatePair();
        // The shared listener owns the listener it wraps, and disposes it
        using var line = new SharedConnectionListener(
            new FailsToStartOnceListener(new SingleConnectionListener(deviceConnection)), _loggerFactory);
        var device = new NumberedDevice(
            new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], 0)) { RequireSecurity = false },
            0, _loggerFactory);
        _devices.Add(device);
        var firstListener = line.CreateDeviceListener();
        var secondListener = line.CreateDeviceListener();

        await Assert.ThrowsAsync<InvalidOperationException>(() => device.StartListening(firstListener));
        await device.StartListening(secondListener);

        await acuConnection.Open();
        await acuConnection.WriteAsync(BuildPoll(0));
        using var timeoutSource = new CancellationTokenSource(ReplyTimeout);
        var buffer = new byte[64];
        Assert.That(await acuConnection.ReadAsync(buffer, timeoutSource.Token), Is.GreaterThan(0),
            "The device did not answer once its listener started");
        acuConnection.Dispose();
    }

    [Test]
    public async Task DeviceWhoseHandlerEnds_IsGivenANewConnection()
    {
        await StartDevice(address: 0);
        await StartDevice(address: 1);

        // A start of message and address with nothing after them time the device's read out, which ends its
        // handler as it would end a single device's handler. Nothing more is sent until the read has timed
        // out, or the device would read on into the next frame.
        await _acuConnection.Open();
        await _acuConnection.WriteAsync([Message.StartOfMessage, 0x00]);
        await Task.Delay(TimeSpan.FromMilliseconds(500));

        var reply = await PollUntilAnswered(address: 0, TimeSpan.FromSeconds(5));

        Assert.That(reply, Is.Not.Null, "The device did not listen again after its handler ended");
        Assert.That(reply[1], Is.EqualTo(0 | ReplyFlag));
    }

    [Test]
    public void CreateDeviceListener_AfterDispose_Throws()
    {
        _line.Dispose();

        Assert.Throws<ObjectDisposedException>(() => _line.CreateDeviceListener());
    }

    private async Task<Device> StartDevice(byte address, byte[] securityKey = null,
        SecureChannelVersion secureChannelVersion = SecureChannelVersion.OSDP2)
    {
        var configuration = new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], address))
        {
            Address = address,
            RequireSecurity = securityKey != null,
            SecureChannelVersion = secureChannelVersion
        };
        if (securityKey != null)
        {
            configuration.SecurityKey = securityKey;
        }

        var device = new NumberedDevice(configuration, address, _loggerFactory);
        _devices.Add(device);
        await device.StartListening(_line.CreateDeviceListener());
        return device;
    }

    private void StartPanel()
    {
        _panel = new ControlPanel(_loggerFactory);
        _connectionId = _panel.StartConnection(_acuConnection);
    }

    private Task WhenOnline(byte address, bool secure)
    {
        var online = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        _panel.ConnectionStatusChanged += (_, e) =>
        {
            if (e.Address == address && e.IsConnected && (!secure || e.IsSecureChannelEstablished))
            {
                online.TrySetResult(true);
            }
        };

        return online.Task;
    }

    private static byte[] BuildPoll(byte address) =>
        new OutgoingMessage(address, new Control(1, true, hasSecurityControlBlock: false),
            new NoPayloadCommandData(CommandType.Poll)).BuildMessage(null);

    private async Task<byte[]> PollUntilAnswered(byte address, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var reply = await SendAndReadReply(BuildPoll(address), TimeSpan.FromMilliseconds(300));
            if (reply != null) return reply;
        }

        return null;
    }

    /// <summary>
    /// Sends a frame as the ACU, and returns the first frame that comes back, or null if none arrives in time.
    /// </summary>
    private async Task<byte[]> SendAndReadReply(byte[] frame, TimeSpan timeout)
    {
        await _acuConnection.Open();
        await _acuConnection.WriteAsync(frame);

        using var timeoutSource = new CancellationTokenSource(timeout);
        return await ReadFrame(timeoutSource.Token);
    }

    private async Task<byte[]> ReadFrame(CancellationToken cancellationToken)
    {
        var start = new byte[1];
        do
        {
            if (!await ReadExactly(start, cancellationToken)) return null;
        } while (start[0] != Message.StartOfMessage);

        var header = new byte[4];
        header[0] = start[0];
        if (!await ReadExactly(header.AsMemory(1), cancellationToken)) return null;

        var frame = new byte[header[2] | (header[3] << 8)];
        header.CopyTo(frame, 0);
        return await ReadExactly(frame.AsMemory(header.Length), cancellationToken) ? frame : null;
    }

    private async Task<bool> ReadExactly(Memory<byte> buffer, CancellationToken cancellationToken)
    {
        while (!buffer.IsEmpty)
        {
            var chunk = new byte[buffer.Length];
            int bytesRead = await _acuConnection.ReadAsync(chunk, cancellationToken);
            if (bytesRead == 0) return false;

            chunk.AsMemory(0, bytesRead).CopyTo(buffer);
            buffer = buffer[bytesRead..];
        }

        return true;
    }

    private static async Task AssertCompletes(Task task, string message, TimeSpan timeout)
    {
        Assert.That(await Task.WhenAny(task, Task.Delay(timeout)), Is.SameAs(task), message);
    }

    /// <summary>
    /// A listener whose first start fails, as a TCP listener does when its port is in use.
    /// </summary>
    private sealed class FailsToStartOnceListener(IOsdpConnectionListener listener) : IOsdpConnectionListener
    {
        private bool _hasFailed;

        public int BaudRate => listener.BaudRate;

        public bool IsRunning => listener.IsRunning;

        public int ConnectionCount => listener.ConnectionCount;

        public Task Start(Func<IOsdpConnection, Task> newConnectionHandler)
        {
            if (_hasFailed) return listener.Start(newConnectionHandler);

            _hasFailed = true;
            throw new InvalidOperationException("The listener failed to start");
        }

        public Task Stop() => listener.Stop();

        public void Dispose() => listener.Dispose();
    }

    /// <summary>
    /// A device that reports its address as its serial number, so that tests can tell which one answered.
    /// </summary>
    private sealed class NumberedDevice(DeviceConfiguration configuration, int number, ILoggerFactory loggerFactory)
        : Device(configuration, loggerFactory)
    {
        protected override PayloadData HandleIdReport() =>
            new DeviceIdentification([0x01, 0x02, 0x03], 1, 1, number, 1, 0, 0);
    }
}
