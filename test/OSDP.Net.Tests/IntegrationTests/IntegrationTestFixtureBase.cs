using System;
using Microsoft.Extensions.Logging;
using System.Threading.Tasks;
using NUnit.Framework;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using DeviceCapabilities = OSDP.Net.Model.ReplyData.DeviceCapabilities;
using System.Collections.Concurrent;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Tests.Utilities;
using OSDP.Net.Tracing;

namespace OSDP.Net.Tests.IntegrationTests;

public sealed class IntegrationConsts
{
    public static readonly byte[] NonDefaultSCBK = [0xa, 0xb, 0xc, 0xd, 0xe, 0xf, 0x1, 0x2, 0x3, 0x4, 0xa, 0xb, 0xc, 0xd, 0xe, 0xf];
    public static readonly byte[] DefaultSCBK = "0123456789:;<=>?"u8.ToArray();

    public static readonly byte[] OSDP3SCBK =
    [
        0x40, 0x41, 0x42, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x4B, 0x4C, 0x4D, 0x4E, 0x4F,
        0x50, 0x51, 0x52, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59, 0x5A, 0x5B, 0x5C, 0x5D, 0x5E, 0x5F
    ];
    public const int DefaultTestBaud = 9600;
    public const byte DefaultTestDeviceAddr = 0;
}

public class IntegrationTestFixtureBase
{
    /// <summary>
    /// The shortened offline threshold set for the whole test run by <see cref="TestTimingSetup"/>.
    /// Offline-timing tests express their waits relative to this value.
    /// </summary>
    protected static readonly TimeSpan TestOfflineThreshold = TestTimingSetup.OfflineThreshold;

    protected ILoggerFactory LoggerFactory;

    protected byte DeviceAddress;
    protected Guid ConnectionId;

    private TaskCompletionSource<bool> _deviceOnlineCompletionSource;
    private readonly ConcurrentQueue<EventCheckpoint> _eventCheckpoints = new();
    private readonly object _syncLock = new();

    private LoopbackOsdpConnection _acuConnection;
    private LoopbackOsdpConnection _deviceConnection;
    private SingleConnectionListener _connectionListener;
    private Action<TraceEntry> _tracer;

    protected ControlPanel TargetPanel { get; private set; }
    protected TestDevice TargetDevice { get; private set; }

    [SetUp]
    public void Setup()
    {
        // Each test gets spun up with its own console capture so we have to create
        // a new logger factory instance for every single test. Otherwise, the test runner
        // isn't able to associate stdout output with the particular test
        LoggerFactory = Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
        {
            builder
                .AddFilter("OSDP.Net", LogLevel.Debug)
                .SetMinimumLevel(LogLevel.Debug)
                .AddConsole();
        });
    }

    [TearDown]
    public async Task Teardown()
    {
        await (TargetPanel?.Shutdown() ?? Task.CompletedTask);
        await (TargetDevice?.StopListening() ?? Task.CompletedTask);

        TargetDevice?.Dispose();
        _connectionListener?.Dispose();
        _acuConnection?.Dispose();
        _deviceConnection?.Dispose();
        LoggerFactory?.Dispose();
    }

    protected async Task InitTestTargets(
        Action<DeviceConfiguration> configureDevice = null,
        Action<PanelConfiguration> configurePanel = null)
    {
        // Create loopback connection pair for in-memory communication
        (_acuConnection, _deviceConnection) = LoopbackOsdpConnection.CreatePair();

        await InitTestTargetDevice(configureDevice);
        await InitTestTargetPanel(configurePanel);
    }

    protected async Task InitTestTargetPanel(Action<PanelConfiguration> configurePanel = null, int baudRate = IntegrationConsts.DefaultTestBaud)
    {
        var panelConfiguration = new PanelConfiguration();
        configurePanel?.Invoke(panelConfiguration);
        _tracer = panelConfiguration.Tracer;

        _deviceOnlineCompletionSource = new TaskCompletionSource<bool>();

        TargetPanel = new ControlPanel(
            panelConfiguration.TestDeviceProxyNeeded ? new TestDeviceProxyFactory(panelConfiguration) : null,
            LoggerFactory);

        TargetPanel.ConnectionStatusChanged += (_, e) =>
        {
            TestContext.WriteLine($"Received event: {e}");

            if (e.ConnectionId != ConnectionId) return;

            lock (_syncLock)
            {
                TestEventType currentEventType;

                if (e.IsConnected)
                {
                    _deviceOnlineCompletionSource.TrySetResult(true);
                    currentEventType = TestEventType.ConnectionEstablished;
                }
                else
                {
                    currentEventType = TestEventType.ConnectionLost;
                    if (_deviceOnlineCompletionSource.Task.IsCompleted)
                    {
                        _deviceOnlineCompletionSource = new TaskCompletionSource<bool>();
                    }
                }

                if (_eventCheckpoints.TryPeek(out var checkpoint) && checkpoint.EventType == currentEventType)
                {
                    _eventCheckpoints.TryDequeue(out var _);
                    checkpoint.Tcs.TrySetResult(true);
                }
            }
        };

        await RestartTargetPanelConnection(baudRate);
    }

    protected async Task RestartTargetPanelConnection(int baudRate = IntegrationConsts.DefaultTestBaud)
    {
        if (ConnectionId != Guid.Empty)
        {
            await TargetPanel.StopConnection(ConnectionId);
        }

        // For baud rate changes, create new loopback connections
        if (_acuConnection == null || _acuConnection.BaudRate != baudRate)
        {
            _acuConnection?.Dispose();
            _deviceConnection?.Dispose();
            _connectionListener?.Dispose();

            (_acuConnection, _deviceConnection) = LoopbackOsdpConnection.CreatePair(baudRate);

            // Restart device with new connection if it exists
            if (TargetDevice != null)
            {
                await TargetDevice.StopListening();
                _connectionListener = new SingleConnectionListener(_deviceConnection);
                await TargetDevice.StartListening(_connectionListener);
            }
        }

        ConnectionId = _tracer == null
            ? TargetPanel.StartConnection(_acuConnection)
            : TargetPanel.StartConnection(_acuConnection, Bus.DefaultPollInterval, _tracer);
    }

    protected async Task InitTestTargetDevice(
        Action<DeviceConfiguration> configureDevice = null, int baudRate = IntegrationConsts.DefaultTestBaud)
    {
        var deviceConfig = new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], 12345))
        {
            Address = IntegrationConsts.DefaultTestDeviceAddr
        };
        configureDevice?.Invoke(deviceConfig);

        DeviceAddress = deviceConfig.Address;

        // Create loopback connections if not already created
        if (_deviceConnection == null)
        {
            (_acuConnection, _deviceConnection) = LoopbackOsdpConnection.CreatePair(baudRate);
        }
        else if (!_deviceConnection.IsOpen)
        {
            // Reopen the connection if it was closed (e.g., after StopListening)
            await _deviceConnection.Open();
        }

        _connectionListener = new SingleConnectionListener(_deviceConnection);

        TargetDevice = new TestDevice(deviceConfig, LoggerFactory);
        await TargetDevice.StartListening(_connectionListener);
    }

    protected void AddDeviceToPanel(
        byte[] securityKey = null, byte? address = null, bool useSecureChannel = true, bool useCrc = true,
        SecureChannelVersion secureChannelVersion = SecureChannelVersion.OSDP2)
    {
        if (address != null)
        {
            DeviceAddress = address.Value;
        }

        _deviceOnlineCompletionSource = new TaskCompletionSource<bool>();
        TargetPanel.AddDevice(ConnectionId, DeviceAddress, useCrc, useSecureChannel, securityKey,
            secureChannelVersion);
    }

    protected void RemoveDeviceFromPanel()
    {
        TargetPanel.RemoveDevice(ConnectionId, DeviceAddress);
    }

    protected async Task WaitForDeviceOnlineStatus(int timeout = 3000)
    {
        var onlineTask = _deviceOnlineCompletionSource.Task;
        if (await Task.WhenAny(onlineTask, Task.Delay(timeout)) != onlineTask)
        {
            Assert.Fail("Timeout waiting for device connection to come online");
        }
    }

    protected async Task AssertPanelRemainsDisconnected(int timeout = 2000)
    {
        var onlineTask = _deviceOnlineCompletionSource.Task;
        if (await Task.WhenAny(onlineTask, Task.Delay(timeout)) == onlineTask)
        {
            Assert.Fail("This connections was expected to fail but IT DID NOT!!");
        }
    }

    protected async Task AssertPanelToDeviceCommsAreHealthy()
    {
        var capabilities = await TargetPanel.DeviceCapabilities(ConnectionId, DeviceAddress);
        Assert.That(capabilities, Is.Not.Null);
    }

    /// <summary>
    /// Brings the device online on a secure channel of the given version, with the PD requiring security.
    /// </summary>
    protected async Task StartSecureSession(SecureChannelVersion secureChannelVersion, byte[] securityKey,
        Action<PanelConfiguration> configurePanel = null)
    {
        await InitTestTargets(cfg =>
        {
            cfg.SecurityKey = securityKey;
            cfg.SecureChannelVersion = secureChannelVersion;
            cfg.RequireSecurity = true;
        }, configurePanel);

        AddDeviceToPanel(securityKey, secureChannelVersion: secureChannelVersion);
        await WaitForDeviceOnlineStatus();
    }

    /// <summary>
    /// Completes when the panel reports the device online on a secure channel again after its session
    /// ended. Call it before the action expected to end the session, so that no status change is missed.
    /// </summary>
    protected Task NewSecureSessionStarted()
    {
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var sessionEnded = false;

        TargetPanel.ConnectionStatusChanged += (_, e) =>
        {
            if (e.ConnectionId != ConnectionId) return;

            if (!e.IsSecureChannelEstablished)
            {
                sessionEnded = true;
            }
            else if (sessionEnded && e.IsConnected)
            {
                started.TrySetResult(true);
            }
        };

        return started.Task;
    }

    protected static async Task AssertCompletes(Task task, string message, int timeout = 5000)
    {
        Assert.That(await Task.WhenAny(task, Task.Delay(timeout)), Is.SameAs(task), message);
    }

    protected async Task SetupCheckpointForExpectedTestEvent(TestEventType eventType, int timeout = 3000)
    {
        TaskCompletionSource<bool> tcs = new();

        _eventCheckpoints.Enqueue(new EventCheckpoint() { EventType = eventType, Tcs = tcs });

        var result = await Task.WhenAny(tcs.Task, Task.Delay(timeout));
        if (result != tcs.Task)
        {
            Assert.Fail($"Timeout waiting for event checkpoint '{eventType}'");
        }
    }

    protected TestCommand BuildTestCommand(CommandType type)
    {
        TestCommand command = type switch
        {
            CommandType.IdReport => new IdReportCommand(),
            CommandType.DeviceCapabilities => new DeviceCapabilitiesCommand(),
            CommandType.LocalStatus => new LocalStatusCommand(),
            CommandType.InputStatus => new InputStatusCommand(),
            CommandType.OutputStatus => new OutputStatusCommand(),
            CommandType.ReaderStatus => new ReaderStatusCommand(),
            CommandType.OutputControl => new OutputControlCommand(),

            CommandType.CommunicationSet => new CommunicationSetCommand(),
            _ => throw new Exception("Unsupported command type")
        };
        
        command.Panel = TargetPanel;
        command.ConnectionId = ConnectionId;
        command.DeviceAddress = DeviceAddress;

        return command;
    }

    protected enum TestEventType
    {
        ConnectionLost,
        ConnectionEstablished
    }

    private class EventCheckpoint
    {
        public TestEventType EventType { get; init; }

        public TaskCompletionSource<bool> Tcs { get; init; }
    }
}

public class TestConfiguration
{
    public DeviceConfiguration Device { get; } = new (new ClientIdentification([0x01, 0x02, 0x03], 12345))
    {
        Address = IntegrationConsts.DefaultTestDeviceAddr
    };

    internal PanelConfiguration Panel { get; } = new ();
}

public class PanelConfiguration
{
    internal Action<OutgoingMessage, IMessageSecureChannel> OnGetNextCommand { get; set; }

    /// <summary>
    /// Receives the data the panel sends and receives, when set.
    /// </summary>
    internal Action<TraceEntry> Tracer { get; set; }

    public bool TestDeviceProxyNeeded { get => OnGetNextCommand != null; }
}


internal class TestDeviceProxy : DeviceProxy
{
    private readonly PanelConfiguration _panelConfiguration;

    public TestDeviceProxy(byte address, bool useCrc, bool useSecureChannel, 
        byte[] secureChannelKey, PanelConfiguration panelConfiguration)
        : base(address, useCrc, useSecureChannel, secureChannelKey) 
    {
        _panelConfiguration = panelConfiguration;
    }

    internal override OutgoingMessage GetNextCommandData(bool isPolling)
    {
        var command = base.GetNextCommandData(isPolling);
        _panelConfiguration.OnGetNextCommand?.Invoke(command, MessageSecureChannel);
        return command;
    }
}

internal class TestDeviceProxyFactory : IDeviceProxyFactory
{
    private readonly PanelConfiguration _panelConfiguration;

    internal TestDeviceProxyFactory(PanelConfiguration panelConfiguration)
    {
        _panelConfiguration = panelConfiguration;
    }

    public DeviceProxy Create(
        byte address, bool useCrc, bool useSecureChannel, byte[] secureChannelKey = null,
        SecureChannelVersion secureChannelVersion = SecureChannelVersion.OSDP2)
        => new TestDeviceProxy(address, useCrc, useSecureChannel, secureChannelKey, _panelConfiguration);
}

public abstract class TestCommand
{
    public ControlPanel Panel { get; set; }
    public Guid ConnectionId { get; set; }
    public byte DeviceAddress { get; set; }

    public abstract Task<TestReply> Run();
}

public class TestReply
{

}

public class IdReportCommand : TestCommand
{
    public override async Task<TestReply> Run() =>
        new IdReportReply { DeviceIdentification = await Panel.IdReport(ConnectionId, DeviceAddress) };
}

public class IdReportReply : TestReply
{
    public DeviceIdentification DeviceIdentification { get; set; }
}

public class DeviceCapabilitiesCommand : TestCommand
{
    public override async Task<TestReply> Run() =>
        new DeviceCapabilitiesReply { Response = await Panel.DeviceCapabilities(ConnectionId, DeviceAddress) };
}

public class DeviceCapabilitiesReply : TestReply
{
    public DeviceCapabilities Response { get; set; }
}

public class LocalStatusCommand : TestCommand
{
    public override async Task<TestReply> Run() =>
        new LocalStatusReply { Response = await Panel.LocalStatus(ConnectionId, DeviceAddress) };
}

public class LocalStatusReply : TestReply
{
    public LocalStatus Response { get; set; }
}

public class InputStatusCommand : TestCommand
{
    public override async Task<TestReply> Run() =>
        new InputStatusReply { Response = await Panel.InputStatus(ConnectionId, DeviceAddress) };
}

public class InputStatusReply : TestReply
{
    public InputStatus Response { get; set; }
}

public class OutputStatusCommand : TestCommand
{
    public override async Task<TestReply> Run() =>
        new OutputStatusReply { Response = await Panel.OutputStatus(ConnectionId, DeviceAddress) };
}

public class OutputStatusReply : TestReply
{
    public OutputStatus Response { get; set; }
}

public class ReaderStatusCommand : TestCommand
{
    public override async Task<TestReply> Run() =>
        new ReaderStatusReply { Response = await Panel.ReaderStatus(ConnectionId, DeviceAddress) };
}

public class ReaderStatusReply : TestReply
{
    public ReaderStatus Response { get; set; }
}

public class OutputControlCommand : TestCommand
{
    public OutputControls OutputControls { get; set; } = new OutputControls([
        new OutputControl(0, OutputControlCode.Nop, 0)
    ]);

    public override async Task<TestReply> Run() =>
        new OutputControlReply { Response = await Panel.OutputControl(ConnectionId, DeviceAddress, OutputControls) };
}

public class OutputControlReply : TestReply
{
    public ReturnReplyData<OutputStatus> Response { get; set; }
}

public class CommunicationSetCommand : TestCommand
{
    public Net.Model.CommandData.CommunicationConfiguration CommConfig { get; set; } = new(0, 9600);

    public override async Task<TestReply> Run() =>
        new CommunicationSetReply { Response = await Panel.CommunicationConfiguration(ConnectionId, DeviceAddress, CommConfig) };
}

public class CommunicationSetReply : TestReply
{
    public Net.Model.ReplyData.CommunicationConfiguration Response { get; set; }
}
