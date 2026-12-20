using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using OSDP.Net.Connections;
using OSDP.Net.Messages;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests.IntegrationTests;

/// <summary>
/// A command damaged on its way to the PD during a secure channel session: the PD answers with an
/// unencrypted osdp_NAK 0x01 on SQN zero and ends the session (OSDP v2.2.2 Annex D.6), and the ACU sets up
/// a new session and then sends the damaged command again, followed by the commands queued behind it.
/// </summary>
[Category("Integration")]
public class SecureSessionCheckCharacterErrorTests
{
    private const byte DeviceAddress = 0;

    private static readonly OutputControls TurnOffOutput =
        new([new OutputControl(0, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    private static readonly ReaderBuzzerControl Beep = new(0, ToneCode.Default, 1, 1, 1);

    [Test]
    [CancelAfter(20000)]
    public async Task DamagedCommand_IsResentInNewSessionAheadOfQueuedCommands()
    {
        using var loggerFactory = LoggerFactory.Create(builder => builder
            .AddFilter("OSDP.Net", LogLevel.Debug)
            .SetMinimumLevel(LogLevel.Debug)
            .AddConsole());

        var (acuConnection, deviceConnection) = LoopbackOsdpConnection.CreatePair();
        using var wire = new DamagingConnection(acuConnection, CommandType.OutputControl);
        using var listener = new SingleConnectionListener(deviceConnection);
        using var device = new RecordingDevice(new DeviceConfiguration(
            new ClientIdentification([0x01, 0x02, 0x03], 12345))
        {
            Address = DeviceAddress,
            RequireSecurity = true,
            SecurityKey = IntegrationConsts.NonDefaultSCBK
        }, loggerFactory);
        await device.StartListening(listener);

        var panel = new ControlPanel(loggerFactory);
        var secureChannelEstablished =
            new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.ConnectionStatusChanged += (_, e) =>
        {
            if (e.IsConnected && e.IsSecureChannelEstablished) secureChannelEstablished.TrySetResult(true);
        };

        try
        {
            var connectionId = panel.StartConnection(wire);
            panel.AddDevice(connectionId, DeviceAddress, true, true, IntegrationConsts.NonDefaultSCBK);
            var completed = await Task.WhenAny(secureChannelEstablished.Task, Task.Delay(8000));
            Assert.That(completed, Is.SameAs(secureChannelEstablished.Task), "Secure channel should be set up");

            // Of different types, because the control panel matches a reply to its command by type
            var first = panel.OutputControl(connectionId, DeviceAddress, TurnOffOutput);
            var second = panel.ReaderBuzzerControl(connectionId, DeviceAddress, Beep);

            Assert.That((await first).Ack, Is.True);
            Assert.That(await second, Is.True);
            Assert.That(wire.DamagedFrames, Is.EqualTo(1));
            Assert.That(device.CommandsActedOn, Is.EqualTo([CommandType.OutputControl, CommandType.BuzzerControl]),
                "The PD acts on each command once, in the order they were sent");
            Assert.That(wire.CommandsSent.Count(code => code == (byte)CommandType.SessionChallenge), Is.EqualTo(2),
                "The ACU sets up a second secure channel session after the PD ends the first");
        }
        finally
        {
            await panel.Shutdown();
            await device.StopListening();
        }
    }

    /// <summary>
    /// The ACU's end of the line, which damages the check characters of the first command of one type.
    /// </summary>
    private sealed class DamagingConnection(IOsdpConnection inner, CommandType commandToDamage) : IOsdpConnection
    {
        private int _damagedFrames;

        public int DamagedFrames => _damagedFrames;

        /// <summary>
        /// The command codes sent, in order.
        /// </summary>
        public ConcurrentQueue<byte> CommandsSent { get; } = new();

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
            // A frame from the ACU starts with a mark byte, so its control byte is at index 5, followed by
            // the security block if there is one, and then the command code
            const int controlByteIndex = 5;
            int securityBlockLength = (buffer[controlByteIndex] & 0x08) != 0 ? buffer[controlByteIndex + 1] : 0;
            byte commandCode = buffer[controlByteIndex + 1 + securityBlockLength];
            CommandsSent.Enqueue(commandCode);

            if (commandCode == (byte)commandToDamage && Interlocked.CompareExchange(ref _damagedFrames, 1, 0) == 0)
            {
                buffer = buffer.ToArray();
                buffer[^1] ^= 0x01;
            }

            return inner.WriteAsync(buffer);
        }
    }

    /// <summary>
    /// A PD that records the osdp_OUT and osdp_BUZ commands it acts on.
    /// </summary>
    private sealed class RecordingDevice(DeviceConfiguration config, ILoggerFactory loggerFactory)
        : TestDevice(config, loggerFactory)
    {
        public ConcurrentQueue<CommandType> CommandsActedOn { get; } = new();

        protected override PayloadData HandleOutputControl(OutputControls commandPayload)
        {
            CommandsActedOn.Enqueue(CommandType.OutputControl);
            return new Ack();
        }

        protected override PayloadData HandleBuzzerControl(ReaderBuzzerControl commandPayload)
        {
            CommandsActedOn.Enqueue(CommandType.BuzzerControl);
            return new Ack();
        }
    }
}
