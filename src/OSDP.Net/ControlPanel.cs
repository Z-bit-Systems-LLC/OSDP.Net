using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using OSDP.Net.Connections;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.PanelCommands.DeviceDiscover;
using OSDP.Net.Pairing;
using OSDP.Net.Tracing;
using CommunicationConfiguration = OSDP.Net.Model.CommandData.CommunicationConfiguration;
using DeviceCapabilities = OSDP.Net.Model.ReplyData.DeviceCapabilities;
using ExtendedRead = OSDP.Net.Model.ReplyData.ExtendedRead;
using ManufacturerSpecific = OSDP.Net.Model.ReplyData.ManufacturerSpecific;

namespace OSDP.Net
{
    /// <summary>
    /// The OSDP control panel used to communicate to Peripheral Devices (PDs) as an Access Control Unit (ACU).
    /// If multiple connections are needed, add them to the control panel. Avoid creating multiple control panel objects.
    /// </summary>
    public class ControlPanel
    {
        internal const byte ConfigurationAddress = 0x7f;

        private readonly object _lockBusCreation = new ();
        private readonly ConcurrentDictionary<Guid, Bus> _buses = new();
        private readonly ILogger<ControlPanel> _logger;
        private readonly Channel<ReplyTracker> _replies =
            Channel.CreateUnbounded<ReplyTracker>(new UnboundedChannelOptions { SingleReader = true });
        private TimeSpan _replyResponseTimeout = TimeSpan.FromSeconds(8);
        private readonly ConcurrentDictionary<int, SemaphoreSlim> _requestLocks = new();
        private readonly TimeSpan _timeToWaitToCheckOnData = TimeSpan.FromMilliseconds(10);
        private readonly IDeviceProxyFactory _deviceProxyFactory;
        private CancellationTokenSource _shutdownCts = new();
        private int _inFlightCommands;

        /// <summary>Initializes a new instance of the <see cref="T:OSDP.Net.ControlPanel" /> class.</summary>
        /// <param name="logger">The logger definition used for logging.</param>
        [Obsolete("Sending a ILogger is deprecated, please send ILoggerFactory instead.")]
        public ControlPanel(ILogger<ControlPanel> logger) : this(null, null, logger) { }

        /// <summary>Initializes a new instance of the <see cref="T:OSDP.Net.ControlPanel" /> class.</summary>
        /// <param name="loggerFactory">The logger factory used to create logging facilities.</param>
        public ControlPanel(ILoggerFactory loggerFactory = null) : this(null, loggerFactory, null) { }

        internal ControlPanel(IDeviceProxyFactory deviceProxyFactory, ILoggerFactory loggerFactory = null)
            : this(deviceProxyFactory, loggerFactory, null) { }

        private ControlPanel(IDeviceProxyFactory deviceProxyFactory, ILoggerFactory loggerFactory,
            ILogger<ControlPanel> logger)
        {
            _logger = logger
                      ?? loggerFactory?.CreateLogger<ControlPanel>()
                      ?? NullLoggerFactory.Instance.CreateLogger<ControlPanel>();
            _deviceProxyFactory = deviceProxyFactory ?? new DeviceProxyFactory();

            Task.Run(ProcessReplies);
        }

        private async Task ProcessReplies()
        {
            var reader = _replies.Reader;
            while (await reader.WaitToReadAsync().ConfigureAwait(false))
            {
                while (reader.TryRead(out var reply))
                {
                    try
                    {
                        OnReplyReceived(reply);
                    }
                    catch (Exception exception)
                    {
                        _logger.LogError(exception, "Error while dispatching reply {Reply}", reply);
                    }
                }
            }
        }

        /// <summary>
        /// Start polling on the defined connection.
        /// </summary>
        /// <param name="connection">This represents the type of connection used for communicating to PDs.</param>
        /// <returns>An identifier that represents the connection</returns>
        public Guid StartConnection(IOsdpConnection connection) => StartConnection(connection, Bus.DefaultPollInterval);

        /// <summary>
        /// Start polling on the defined connection.
        /// </summary>
        /// <param name="connection">This represents the type of connection used for communicating to PDs.</param>
        /// <param name="pollInterval">
        /// The interval at which the devices will be polled, zero indicates no polling. Secure channel needs polling, so
        /// it is not used with an interval of zero.
        /// </param>
        /// <param name="isTracing">Write packet data to the {Bus ID}.osdpcap file</param>
        /// <returns>An identifier that represents the connection</returns>
        public Guid StartConnection(IOsdpConnection connection, TimeSpan pollInterval, bool isTracing) =>
            StartConnection(connection, pollInterval, isTracing ? OSDPFileCaptureTracer.Trace : _ => { });

        /// <summary>
        /// Start polling on the defined connection.
        /// </summary>
        /// <param name="connection">This represents the type of connection used for communicating to PDs.</param>
        /// <param name="pollInterval">
        /// The interval at which the devices will be polled, zero indicates no polling. Secure channel needs polling, so
        /// it is not used with an interval of zero.
        /// </param>
        /// <returns>An identifier that represents the connection</returns>
        public Guid StartConnection(IOsdpConnection connection, TimeSpan pollInterval) =>
            StartConnection(connection, pollInterval, _ => { });

        /// <summary>
        /// Start polling on the defined connection.
        /// </summary>
        /// <param name="connection">
        /// This represents the type of connection used for communicating to PDs.
        /// The connection instance may only be started once, otherwise an InvalidOperationException is thrown.
        /// </param>
        /// <param name="pollInterval">
        /// The interval at which the devices will be polled, zero indicates no polling. Secure channel needs polling, so
        /// it is not used with an interval of zero.
        /// </param>
        /// <param name="tracer">Delegate that will receive detailed trace information</param>
        /// <returns>An identifier that represents the connection</returns>
        /// <exception cref="InvalidOperationException">If the connection is already started.</exception>
        public Guid StartConnection(IOsdpConnection connection, TimeSpan pollInterval, Action<TraceEntry> tracer)
        {
            var newBus = CreateBus(connection, pollInterval, tracer);
            newBus.ConnectionStatusChanged += BusOnConnectionStatusChanged;
            newBus.StartPolling();
            return newBus.Id;
        }

        /// <summary>
        /// Create a bus for a connection.
        /// </summary>
        /// <remarks>
        /// This will serialize concurrent attempts to start simultaneous connections. Only the first will succeed.
        /// </remarks>
        private Bus CreateBus(IOsdpConnection connection, TimeSpan pollInterval, Action<TraceEntry> tracer)
        {
            // Lock while we check/create the bus. This is a very quick operation, so the lock is not a performance problem.
            lock (_lockBusCreation)
            {
                var existingBusWithThisConnection = _buses.Values
                    .FirstOrDefault(bus => bus.Connection == connection);
                if (existingBusWithThisConnection != null)
                    throw new InvalidOperationException(
                        $"The IOsdpConnection is already active in connection {existingBusWithThisConnection.Id}. " +
                        "That connection must be stopped before starting a new one.");

                var newBus = new Bus(
                    connection,
                    _replies.Writer,
                    pollInterval,
                    tracer,
                    _deviceProxyFactory,
                    _logger);

                _buses[newBus.Id] = newBus;
                return newBus;
            }
        }

        /// <summary>
        /// Stop the bus for a specific connection.
        /// </summary>
        /// <param name="connectionId">The identifier that represents the connection.</param>
        public async Task StopConnection(Guid connectionId)
        {
            if (!_buses.TryGetValue(connectionId, out Bus bus))
            {
                return;
            }

            // At this point, there might be multiple threads running concurrently trying to stop the connection.
            // No worries, the method is reentrant. All threads will complete safely.

            bus.ConnectionStatusChanged -= BusOnConnectionStatusChanged;
            await bus.Close().ConfigureAwait(false);

            foreach (byte address in bus.ConfigureDeviceAddresses)
            {
                // This will fire twice if two threads call StopConnection for the same connection simultaneously.
                OnConnectionStatusChanged(bus.Id, address, false, false);
                _requestLocks.TryRemove(new { connectionId, address }.GetHashCode(), out _);
            }
            bus.Dispose();
            _buses.TryRemove(connectionId, out bus);
        }

        private void BusOnConnectionStatusChanged(object sender, Bus.ConnectionStatusEventArgs eventArgs)
        {
            if (sender is Bus bus)
                OnConnectionStatusChanged(bus.Id, eventArgs.Address, eventArgs.IsConnected,
                    eventArgs.IsSecureSessionEstablished);
        }

        /// <summary>
        /// Send a custom command for testing.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="command">The custom command to send.</param>
        public async Task SendCustomCommand(Guid connectionId, byte address, CommandData command)
        {
            await SendCommand(connectionId, address, command).ConfigureAwait(false);
        }

        /// <summary>
        /// Enqueue a custom command to be sent without waiting for a response.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="command">The custom command to send.</param>
        public void EnqueueCustomCommand(Guid connectionId, byte address, CommandData command)
        {
            if (!_buses.TryGetValue(connectionId, out var bus))
            {
                throw new ArgumentException("Connection could not be found", nameof(connectionId));
            }

            bus.SendCommand(address, command);
        }

        /// <summary>Request to get an ID Report from the PD.</summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <returns>ID report reply data that was requested.</returns>
        public async Task<DeviceIdentification> IdReport(Guid connectionId, byte address) =>
            await IdReport(connectionId, address, CancellationToken.None).ConfigureAwait(false);

        /// <summary>Request to get an ID Report from the PD.</summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="cancellationToken">The CancellationToken token to observe.</param>
        /// <returns>ID report reply data that was requested.</returns>
        public async Task<DeviceIdentification> IdReport(Guid connectionId, byte address, CancellationToken cancellationToken)
        {
            var message = await SendCommand(
                connectionId,
                address,
                new IdReport(),
                cancellationToken).ConfigureAwait(false);

            return DeviceIdentification.ParseData(message.Payload);
        }

        /// <summary>Request to get an Extended ID Report from the PD.</summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="timeout">A TimeSpan that represents time to wait for the response.</param>
        /// <param name="cancellationToken">The CancellationToken token to observe.</param>
        /// <returns>Extended ID report reply data that was requested.</returns>
        /// <remarks>The PD must support capability function code 17 (ExtendedIdResponse) to use this method.</remarks>
        public async Task<ExtendedDeviceIdentification> ExtendedIdReport(Guid connectionId, byte address,
            TimeSpan timeout, CancellationToken cancellationToken = default)
        {
            using var scope = await BeginCommandAsync(connectionId, address, timeout, cancellationToken);
            return await WaitForExtendedIdData(connectionId, address, timeout, scope.Token);
        }

        private async Task<T> WaitForMultiPartData<T>(
            Guid connectionId,
            byte address,
            TimeSpan timeout,
            CommandData command,
            Func<byte[], T> parser,
            Action<EventHandler<MultiPartMessageDataReplyEventArgs>> subscribe,
            Action<EventHandler<MultiPartMessageDataReplyEventArgs>> unsubscribe,
            CancellationToken cancellationToken)
        {
            bool complete = false;
            byte[] data = null;

            void Handler(object sender, MultiPartMessageDataReplyEventArgs args)
            {
                // Only process matching replies
                if (args.ConnectionId != connectionId || args.Address != address) return;

                var fragment = args.DataFragmentResponse;
                data ??= new byte[fragment.WholeMessageLength];

                complete = Message.BuildMultiPartMessageData(fragment.WholeMessageLength, fragment.Offset,
                    fragment.LengthOfFragment, fragment.Data, data);
            }

            subscribe(Handler);
            SetReceivingMultipartMessaging(connectionId, address, true);

            try
            {
                await SendCommand(connectionId, address, command, cancellationToken, throwOnNak: false)
                    .ConfigureAwait(false);

                DateTime endTime = DateTime.UtcNow + timeout;

                while (DateTime.UtcNow <= endTime)
                {
                    if (complete)
                    {
                        return parser(data);
                    }

                    await Task.Delay(_timeToWaitToCheckOnData, cancellationToken);
                }

                throw new TimeoutException("Timeout waiting to receive multi-part data.");
            }
            finally
            {
                unsubscribe(Handler);
                SetReceivingMultipartMessaging(connectionId, address, false);
            }
        }

        private async Task<ExtendedDeviceIdentification> WaitForExtendedIdData(Guid connectionId, byte address,
            TimeSpan timeout, CancellationToken cancellationToken)
        {
            return await WaitForMultiPartData(
                connectionId,
                address,
                timeout,
                new IdReport(requestExtended: true),
                data => ExtendedDeviceIdentification.ParseData(data),
                handler => ExtendedIdReplyReceived += handler,
                handler => ExtendedIdReplyReceived -= handler,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>Request to get the capabilities of the PD.</summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <returns>Device capabilities reply to the data that was requested.</returns>
        public async Task<DeviceCapabilities> DeviceCapabilities(Guid connectionId, byte address)
        {
            return Model.ReplyData.DeviceCapabilities.ParseData((await SendCommand(
                connectionId,
                address,
                new Model.CommandData.DeviceCapabilities()).ConfigureAwait(false)).Payload);
        }

        /// <summary>
        /// Request to get the local status of a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <returns>Device local status reply data that was requested.</returns>
        public async Task<LocalStatus> LocalStatus(Guid connectionId, byte address)
        {
            return Model.ReplyData.LocalStatus.ParseData((await SendCommand(
                connectionId,
                address,
                new NoPayloadCommandData(CommandType.LocalStatus)).ConfigureAwait(false)).Payload);
        }

        /// <summary>
        /// Request to get the status of all the inputs of a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <returns>Device input status reply data that was requested.</returns>
        public async Task<InputStatus> InputStatus(Guid connectionId, byte address)
        {
            return Model.ReplyData.InputStatus.ParseData((await SendCommand(
                connectionId,
                address,
                new NoPayloadCommandData(CommandType.InputStatus)).ConfigureAwait(false)).Payload);
        }

        /// <summary>
        /// Request to get the status of all the outputs of a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <returns>Device output status reply data that was requested.</returns>
        public async Task<OutputStatus> OutputStatus(Guid connectionId, byte address)
        {
            return Model.ReplyData.OutputStatus.ParseData((await SendCommand(
                connectionId,
                address,
                new NoPayloadCommandData(CommandType.OutputStatus)).ConfigureAwait(false)).Payload);
        }

        /// <summary>
        /// Request to get PIV data from PD. Only one PIV request is processed at a time for each connection. 
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="getPIVData">Describe the PIV data to retrieve.</param>
        /// <param name="timeout">A TimeSpan that represents time to wait until waiting for the other requests to complete and, its own request, a TimeSpan that represents -1 millisecond to wait indefinitely, or a TimeSpan that represents 0 milliseconds to return immediately when there is a request being processed.</param>
        /// <param name="cancellationToken">The CancellationToken token to observe.</param>
        /// <returns>A response with the PIV data requested.</returns>
        public async Task<byte[]> GetPIVData(Guid connectionId, byte address, GetPIVData getPIVData, TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            using var scope = await BeginCommandAsync(connectionId, address, timeout, cancellationToken);
            return await WaitForPIVData(connectionId, address, getPIVData, timeout, scope.Token);
        }

        private SemaphoreSlim GetRequestLock(Guid connectionId, byte address)
        {
            int hash = new { connectionId, address }.GetHashCode();

            if (_requestLocks.TryGetValue(hash, out var requestLock))
            {
                return requestLock;
            }

            var newRequestLock = new SemaphoreSlim(1, 1);
            _requestLocks[hash] = newRequestLock;
            return newRequestLock;
        }

        private async Task<CommandScope> BeginCommandAsync(Guid connectionId, byte address, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            var linkedCts =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdownCts.Token);
            Interlocked.Increment(ref _inFlightCommands);
            try
            {
                var requestLock = GetRequestLock(connectionId, address);
                if (!await requestLock.WaitAsync(timeout, linkedCts.Token).ConfigureAwait(false))
                {
                    throw new TimeoutException("Timeout waiting for another request to complete.");
                }
                return new CommandScope(this, requestLock, linkedCts);
            }
            catch
            {
                linkedCts.Dispose();
                Interlocked.Decrement(ref _inFlightCommands);
                throw;
            }
        }

        private sealed class CommandScope : IDisposable
        {
            private readonly ControlPanel _owner;
            private readonly SemaphoreSlim _requestLock;
            private readonly CancellationTokenSource _linkedCts;

            public CommandScope(ControlPanel owner, SemaphoreSlim requestLock, CancellationTokenSource linkedCts)
            {
                _owner = owner;
                _requestLock = requestLock;
                _linkedCts = linkedCts;
            }

            public CancellationToken Token => _linkedCts.Token;

            public void Dispose()
            {
                _requestLock.Release();
                _linkedCts.Dispose();
                Interlocked.Decrement(ref _owner._inFlightCommands);
            }
        }

        private async Task<byte[]> WaitForPIVData(Guid connectionId, byte address, GetPIVData getPIVData, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            return await WaitForMultiPartData(
                connectionId,
                address,
                timeout,
                getPIVData,
                data => data,
                handler => PIVDataReplyReceived += handler,
                handler => PIVDataReplyReceived -= handler,
                cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Request to get the status of all the readers of a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <returns>Device reader status reply data that was requested.</returns>
        public async Task<ReaderStatus> ReaderStatus(Guid connectionId, byte address)
        {
            return Model.ReplyData.ReaderStatus.ParseData((await SendCommand(connectionId, address,
                new NoPayloadCommandData(CommandType.ReaderStatus)).ConfigureAwait(false)).Payload);
        }

        /// <summary>
        /// Sends a manufacture specific command to a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="manufacturerSpecific">The manufacturer specific data.</param>
        /// <returns>Reply data that is returned after sending the command. There is the possibility of different replies can be returned from PD.</returns>
        public async Task<ReturnReplyData<ManufacturerSpecific>> ManufacturerSpecificCommand(Guid connectionId,
            byte address,
            Model.CommandData.ManufacturerSpecific manufacturerSpecific)
        {
            var reply = await SendCommand(connectionId, address, manufacturerSpecific).ConfigureAwait(false);

            return new ReturnReplyData<ManufacturerSpecific>
            {
                Ack = reply.Type == (byte)ReplyType.Ack,
                ReplyData = reply.Type == (byte)ReplyType.ManufactureSpecific
                    ? ManufacturerSpecific.ParseData(reply.Payload)
                    : null
            };
        }

        /// <summary>
        /// Sends an extended write (transparent mode) command to a PD to facilitate
        /// communications with an ISO 7816-4 based credential through the PD's reader.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="extendedWrite">The extended write command data.</param>
        /// <returns>Reply data that is returned after sending the command. There is the possibility of different replies can be returned from PD.</returns>
        public async Task<ReturnReplyData<ExtendedRead>> ExtendedWriteData(Guid connectionId, byte address,
            ExtendedWrite extendedWrite)
        {
            var reply = await SendCommand(connectionId, address, extendedWrite).ConfigureAwait(false);

            return new ReturnReplyData<ExtendedRead>
            {
                Ack = reply.Type == (byte)ReplyType.Ack,
                ReplyData = reply.Type == (byte)ReplyType.ExtendedRead
                    ? ExtendedRead.ParseData(reply.Payload)
                    : null
            };
        }

        /// <summary>
        /// Sends a manufacturer specific multi-part command to a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="manufacturerSpecific">Manufacturer specific command data with a command code as the first byte.</param>
        /// <param name="maximumFragmentSize">The maximum size of the packet fragment.</param>
        /// <param name="timeout">A TimeSpan that represents time to wait until waiting for the other requests to complete and, its own request, a TimeSpan that represents -1 milliseconds to wait indefinitely, or a TimeSpan that represents 0 milliseconds to return immediately when there is a request being processed.</param>
        /// <param name="cancellationToken">The CancellationToken token to observe.</param>
        /// <returns>The last reply data that is returned after sending all the command fragments. There is the possibility of different replies can be returned from PD.</returns>
        public async Task<ReturnReplyData<ManufacturerSpecific>> ManufacturerSpecificCommand(Guid connectionId, byte address,
            Model.CommandData.ManufacturerSpecific manufacturerSpecific, ushort maximumFragmentSize, TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            using var scope = await BeginCommandAsync(connectionId, address, timeout, cancellationToken);
            return await WaitForManufactureResponse(connectionId, address, manufacturerSpecific, maximumFragmentSize,
                scope.Token);
        }

        private async Task<ReturnReplyData<ManufacturerSpecific>> WaitForManufactureResponse(Guid connectionId, byte address,
            Model.CommandData.ManufacturerSpecific manufacturerSpecific, ushort maximumFragmentSize, CancellationToken cancellationToken)
        {
            var manufactureCommandCode = manufacturerSpecific.Data.Skip(0).Take(1).ToArray();
            var manufactureCommandData = manufacturerSpecific.Data.Skip(1).ToArray();
            ushort totalSize = (ushort)manufactureCommandData.Length;
            ushort offset = 0;
            bool continueTransfer = true;
            IncomingMessage reply = null;

            while (!cancellationToken.IsCancellationRequested && continueTransfer)
            {
                ushort fragmentSize = (ushort)Math.Min(maximumFragmentSize, totalSize - offset);
                reply = await SendCommand(connectionId, address, new Model.CommandData.ManufacturerSpecific(
                        manufacturerSpecific.VendorCode, manufactureCommandCode.Concat(
                            new MessageDataFragment(totalSize, offset, fragmentSize,
                                    manufactureCommandData.Skip(offset).Take(fragmentSize).ToArray(), 
                                    MessageDataFragmentFieldSize.FourBytes).BuildData()
                                .ToArray()).ToArray()), cancellationToken)
                    .ConfigureAwait(false);

                if (reply.Type != (byte)ReplyType.Ack) break;

                offset += maximumFragmentSize;

                // Determine if we should continue on successful status
                continueTransfer = offset < totalSize;
            }

            if (reply == null)
            {
                throw new Exception("Command didn't return a valid reply");
            }
            
            return new ReturnReplyData<ManufacturerSpecific>
            {
                Ack = reply.Type == (byte)ReplyType.Ack,
                ReplyData = reply.Type == (byte)ReplyType.ManufactureSpecific ? ManufacturerSpecific.ParseData(reply.Payload) : null
            };
        }

        /// <summary>
        /// Send a command to alter the state of one or more outputs on a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="outputControls">Data for one or more outputs to control.</param>
        /// <returns>Reply data that is returned after sending the command. There is the possibility of different replies can be returned from PD.</returns>
        public async Task<ReturnReplyData<OutputStatus>> OutputControl(Guid connectionId, byte address,
            OutputControls outputControls)
        {
            var reply = await SendCommand(connectionId, address, outputControls).ConfigureAwait(false);

            return new ReturnReplyData<OutputStatus>
            {
                Ack = reply.Type == (byte)ReplyType.Ack,
                ReplyData = reply.Type == (byte)ReplyType.OutputStatusReport
                    ? Model.ReplyData.OutputStatus.ParseData(reply.Payload)
                    : null
            };
        }

        /// <summary>
        /// Send a command to alter the LED color on a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="readerLedControls">Data to change color on one or more reader LEDs.</param>
        /// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
        public async Task<bool> ReaderLedControl(Guid connectionId, byte address, ReaderLedControls readerLedControls)
        {
            var reply = await SendCommand(connectionId, address, readerLedControls).ConfigureAwait(false);

            return reply.Type == (byte)ReplyType.Ack;
        }

        /// <summary>
        /// Send a command to control the buzzer on a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="readerBuzzerControl">Data for the reader buzzer control on the PD.</param>
        /// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
        public async Task<bool> ReaderBuzzerControl(Guid connectionId, byte address,
            ReaderBuzzerControl readerBuzzerControl)
        {
            var reply = await SendCommand(connectionId, address, readerBuzzerControl).ConfigureAwait(false);

            return reply.Type == (byte)ReplyType.Ack;
        }

        /// <summary>
        /// Send a command that sends text to be shown on a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="readerTextOutput">Data for the reader text output on the PD.</param>
        /// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
        public async Task<bool> ReaderTextOutput(Guid connectionId, byte address, ReaderTextOutput readerTextOutput)
        {
            var reply = await SendCommand(connectionId, address, readerTextOutput).ConfigureAwait(false);
            
            return reply.Type == (byte)ReplyType.Ack;
        }

        /// <summary>
        /// Send a command that sets the communication configuration on a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="communicationConfiguration">Data for the communication configuration on the PD.</param>
        /// <returns>Reply data of the actual communication configuration being set on the PD.</returns>
        public async Task<Model.ReplyData.CommunicationConfiguration> CommunicationConfiguration(Guid connectionId,
            byte address, CommunicationConfiguration communicationConfiguration)
        {
            if (_buses.Any(bus =>
                    bus.Key == connectionId &&
                    address != communicationConfiguration.Address &&
                    bus.Value.ConfigureDeviceAddresses.Any(configuredAddress =>
                        configuredAddress == communicationConfiguration.Address)))
            {
                throw new Exception("Address is already configured on the bus.");
            }

            return Model.ReplyData.CommunicationConfiguration.ParseData(
                (await SendCommand(connectionId, address, communicationConfiguration).ConfigureAwait(false))
                .Payload);
        }

        /// <summary>
        ///  Send a command that sets the encryption key configuration on a PD.
        /// </summary>
        /// <remarks>
        /// The key must be a base key for the secure channel version the device was added with: a 16-byte
        /// <see cref="KeyType.SecureChannelBaseKey"/> for OSDP 2, or a 32-byte
        /// <see cref="KeyType.SecureChannelBaseKeyAes256"/> for OSDP 3. Once the PD accepts the key on a
        /// secure channel, the control panel ends the current session and starts a new one with the new key.
        /// The PD keeps using its old key until then. Commands sent in the meantime wait for the new session.
        /// An acknowledgement sent in the clear during a session is not accepted, since anyone on the line can send
        /// one, so this times out. If the PD itself sent it, the PD has the new key and the device has to be added
        /// again with that key.
        /// OSDP 2 PDs differ when the new key is the default key (SCBK-D). Some go back to install mode and connect
        /// with it. Others store it as an ordinary key and refuse the default key from then on, so the control panel
        /// cannot connect until the PD is reset.
        /// </remarks>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="encryptionKeyConfiguration">Data for the encryption key configuration on the PD.</param>
        /// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
        /// <exception cref="ArgumentException">The key is not a base key for the device's secure channel
        /// version.</exception>
        public async Task<bool> EncryptionKeySet(Guid connectionId, byte address,
            EncryptionKeyConfiguration encryptionKeyConfiguration)
        {
            if (encryptionKeyConfiguration == null)
            {
                throw new ArgumentNullException(nameof(encryptionKeyConfiguration));
            }

            if (!_buses.TryGetValue(connectionId, out var bus))
            {
                throw new ArgumentException("Connection could not be found", nameof(connectionId));
            }

            var secureChannelVersion = bus.SecureChannelVersionOf(address);
            if (!encryptionKeyConfiguration.IsBaseKeyFor(secureChannelVersion))
            {
                throw new ArgumentException(secureChannelVersion == SecureChannelVersion.OSDP3
                    ? $"An OSDP 3 device takes a 32-byte key of type {KeyType.SecureChannelBaseKeyAes256}."
                    : $"An OSDP 2 device takes a 16-byte key of type {KeyType.SecureChannelBaseKey}.",
                    nameof(encryptionKeyConfiguration));
            }

            var reply = await SendCommand(connectionId, address, encryptionKeyConfiguration).ConfigureAwait(false);

            return reply.Type == (byte)ReplyType.Ack;
        }

        /// <summary>
        /// Send a file to a PD.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="fileType">File transfer type</param>
        /// <param name="fileData">The complete file data being sent to the PD</param>
        /// <param name="fragmentSize">Initial size of the fragment sent with each packet</param>
        /// <param name="callback">Track the status of the file transfer</param>
        /// <param name="cancellationToken">The CancellationToken token to observe.</param>
        /// <exception cref="FileTransferException">File transfer has failed because the PD has returned an error.</exception>
        /// <returns>The final successful (=positive) status code from the PD.</returns>
        public Task<Model.ReplyData.FileTransferStatus.StatusDetail> FileTransfer(Guid connectionId, byte address, byte fileType, byte[] fileData, ushort fragmentSize,
            Action<FileTransferStatus> callback, CancellationToken cancellationToken = default)
        {
            var bus = _buses[connectionId];
            return Task.Run(async () =>
            {
                bus.SetSendingMultipartMessage(address, true);
                try
                {
                    return await SendFileTransferCommands(connectionId, address, fileType, fileData, fragmentSize, callback,
                        cancellationToken);
                }
                finally
                {
                    bus.SetSendingMultipartMessage(address, false);
                    bus.SetSendingMultiMessageNoSecureChannel(address, false);
                }
            }, cancellationToken);
        }

        /// <summary>
        /// Determines which secure channel version a reply arrived on, since the two versions frame
        /// messages differently and therefore leave a different amount of room for the payload.
        /// </summary>
        private static SecureChannelVersion SecureChannelVersionOf(IncomingMessage reply) =>
            reply.IsOSDP3 ? SecureChannelVersion.OSDP3 : SecureChannelVersion.OSDP2;

        private async Task<Model.ReplyData.FileTransferStatus.StatusDetail> SendFileTransferCommands(Guid connectionId,
            byte address, byte fileType, byte[] fileData,
            ushort fragmentSize, Action<FileTransferStatus> callback, CancellationToken cancellationToken)
        {
            int totalSize = fileData.Length;
            int offset = 0;
            bool isFirstMessage = true;

            // Keep going until
            // * operation's cancelled
            // * an error occurs
            // * transfer's completed
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();

                // Get the fragment size if it doesn't exceed the total size
                var nextFragmentSize = (ushort)Math.Min(fragmentSize, totalSize - offset);

                var reply = await SendCommand(connectionId, address,
            new FileTransferFragment(fileType,
                new MessageDataFragment(totalSize, offset, nextFragmentSize,
                    fileData.Skip(offset).Take(nextFragmentSize).ToArray(), 
                    MessageDataFragmentFieldSize.FourBytes)),
                        cancellationToken, throwOnNak: false)
                    .ConfigureAwait(false);

                // On the first message, calculate the proper fragment size based on whether encryption is being used
                if (isFirstMessage)
                {
                    isFirstMessage = false;
                    fragmentSize = Message.CalculateMaximumMessageSize(fragmentSize, reply.IsSecureMessage,
                        secureChannelVersion: SecureChannelVersionOf(reply));
                }

                // Update offset
                offset += nextFragmentSize;

                // Parse the fileTransfer status
                var fileTransferStatusReply = reply.Type == (byte)ReplyType.FileTransferStatus
                    ? Model.ReplyData.FileTransferStatus.ParseData(reply.Payload)
                    : null;

                // Check reply to see if PD has requested some change in com procedures.
                if (fileTransferStatusReply != null)
                {
                    // Leave the secure channel if needed
                    if ((fileTransferStatusReply.Action &
                         Model.ReplyData.FileTransferStatus.ControlFlags.LeaveSecureChannel) ==
                        Model.ReplyData.FileTransferStatus.ControlFlags.LeaveSecureChannel)
                    {
                        _buses[connectionId].SetSendingMultiMessageNoSecureChannel(address, true);
                    }

                    // Set request delay if specified
                    if (fileTransferStatusReply is { RequestedDelay: > 0 })
                    {
                        _buses[connectionId].SetRequestDelay(address,
                            DateTime.UtcNow.AddMilliseconds(fileTransferStatusReply.RequestedDelay));
                    }

                    // Set fragment size if requested
                    if (fileTransferStatusReply is { UpdateMessageMaximum: > 0 })
                    {
                        fragmentSize = Message.CalculateMaximumMessageSize(fileTransferStatusReply.UpdateMessageMaximum,
                            reply.IsSecureMessage, secureChannelVersion: SecureChannelVersionOf(reply));
                    }
                }

                var status = new FileTransferStatus(
                    fileTransferStatusReply?.Detail ?? Model.ReplyData.FileTransferStatus.StatusDetail.UnknownError,
                    offset,
                    reply.Type == (byte)ReplyType.Nak ? Nak.ParseData(reply.Payload) : null);

                // Report status to progress listeners
                callback(status);

                switch (status.Status)
                {
                    // Abort transfer on error.
                    case < 0:
                        throw new FileTransferException("File transfer failed", status);
                    // File transfer is completed, but PD wants us to keep sending "idling" file transfer message (FtFragmentSize = 0) until we receive another status.
                    case Model.ReplyData.FileTransferStatus.StatusDetail.FinishingFileTransfer:
                        fragmentSize = 0;
                        break;
                    default:
                    {
                        if (offset >= totalSize)
                        {
                            // We're done. Return the last successful (=positive) status code.
                            return status.Status;
                        }

                        break;
                    }
                }
            }
        }

        /// <summary>
        /// Send a request to the PD to read from a biometric scan and send back the data template.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="biometricReadData">Command data to send a request to the PD to send template data from a biometric scan.</param>
        /// <param name="timeout">A TimeSpan that represents time to wait until waiting for the other requests to complete and it's own request, a TimeSpan that represents -1 milliseconds to wait indefinitely, or a TimeSpan that represents 0 milliseconds to return immediately when there is a request being processed.</param>
        /// <param name="cancellationToken">The CancellationToken token to observe.</param>
        /// <returns>Results from matching the biometric scan.</returns>
        public async Task<BiometricReadResult> ScanAndSendBiometricData(Guid connectionId, byte address,
            BiometricReadData biometricReadData, TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            using var scope = await BeginCommandAsync(connectionId, address, timeout, cancellationToken);
            return await WaitForBiometricRead(connectionId, address, biometricReadData, timeout, scope.Token);
        }

        private async Task<BiometricReadResult> WaitForBiometricRead(Guid connectionId, byte address,
            BiometricReadData biometricReadData, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            bool complete = false;
            BiometricReadResult result = null;

            void Handler(object sender, BiometricReadResultsReplyEventArgs args)
            {
                // Only process matching replies
                if (args.ConnectionId != connectionId || args.Address != address) return;

                complete = true;

                result = args.BiometricReadResult;
            }

            BiometricReadResultsReplyReceived += Handler;
            SetReceivingMultipartMessaging(connectionId, address, true);

            try
            {
                await SendCommand(connectionId, address, biometricReadData, cancellationToken, throwOnNak: false)
                    .ConfigureAwait(false);

                DateTime endTime = DateTime.UtcNow + timeout;

                while (DateTime.UtcNow <= endTime)
                {
                    if (complete)
                    {
                        return result;
                    }

                    await Task.Delay(_timeToWaitToCheckOnData, cancellationToken);
                }

                throw new TimeoutException("Timeout waiting to for biometric read data.");
            }
            finally
            {
                BiometricReadResultsReplyReceived -= Handler;
                SetReceivingMultipartMessaging(connectionId, address, false);
            }
        }


        /// <summary>
        /// Send a request to the PD to perform a biometric scan and match it to the provided template.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="biometricTemplateData">Command data to send a request to the PD to perform a biometric scan and match.</param>
        /// <param name="timeout">A TimeSpan that represents time to wait until waiting for the other requests to complete and it's own request, a TimeSpan that represents -1 milliseconds to wait indefinitely, or a TimeSpan that represents 0 milliseconds to return immediately when there is a request being processed.</param>
        /// <param name="cancellationToken">The CancellationToken token to observe.</param>
        /// <returns>Results from matching the biometric scan.</returns>
        public async Task<BiometricMatchResult> ScanAndMatchBiometricTemplate(Guid connectionId, byte address,
            BiometricTemplateData biometricTemplateData, TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            using var scope = await BeginCommandAsync(connectionId, address, timeout, cancellationToken);
            return await WaitForBiometricMatch(connectionId, address, biometricTemplateData, timeout, scope.Token);
        }

        private async Task<BiometricMatchResult> WaitForBiometricMatch(Guid connectionId, byte address,
            BiometricTemplateData biometricTemplateData, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            bool complete = false;
            BiometricMatchResult result = null;

            void Handler(object sender, BiometricMatchReplyEventArgs args)
            {
                // Only process matching replies
                if (args.ConnectionId != connectionId || args.Address != address) return;

                complete = true;

                result = args.BiometricMatchResult;
            }

            BiometricMatchReplyReceived += Handler;
            SetReceivingMultipartMessaging(connectionId, address, true);

            try
            {
                await SendCommand(connectionId, address, biometricTemplateData, cancellationToken, throwOnNak: false)
                    .ConfigureAwait(false);

                DateTime endTime = DateTime.UtcNow + timeout;

                while (DateTime.UtcNow <= endTime)
                {
                    if (complete)
                    {
                        return result;
                    }

                    await Task.Delay(_timeToWaitToCheckOnData, cancellationToken);
                }

                throw new TimeoutException("Timeout waiting to for biometric match.");
            }
            finally
            {
                BiometricMatchReplyReceived -= Handler;
                SetReceivingMultipartMessaging(connectionId, address, false);
            }
        }

        /// <summary>
        /// Instruct the PD to perform a challenge/response sequence.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="algorithm"></param>
        /// <param name="key"></param>
        /// <param name="challenge"></param>
        /// <param name="maximumFragmentSize">The maximum size of the packet fragment.</param>
        /// <param name="timeout">A TimeSpan that represents time to wait until waiting for the other requests to complete and it's own request, a TimeSpan that represents -1 milliseconds to wait indefinitely, or a TimeSpan that represents 0 milliseconds to return immediately when there is a request being processed.</param>
        /// <param name="cancellationToken">The CancellationToken token to observe.</param>
        /// <returns></returns>
        public async Task<byte[]> AuthenticationChallenge(Guid connectionId, byte address,
            byte algorithm, byte key, byte[] challenge, ushort maximumFragmentSize, TimeSpan timeout,
            CancellationToken cancellationToken = default)
        {
            using var scope = await BeginCommandAsync(connectionId, address, timeout, cancellationToken);
            return await WaitForChallengeResponse(connectionId, address, algorithm, key, challenge, maximumFragmentSize,
                timeout, scope.Token);
        }

        private async Task<byte[]> WaitForChallengeResponse(Guid connectionId, byte address, byte algorithm, byte key,
            byte[] challenge, ushort maximumFragmentSize, TimeSpan timeout,
            CancellationToken cancellationToken)
        {
            bool complete = false;
            var requestData = new List<byte> { algorithm, key };
            requestData.AddRange(challenge);
            byte[] responseData = null;

            void Handler(object sender, MultiPartMessageDataReplyEventArgs args)
            {
                // Only process matching replies
                if (args.ConnectionId != connectionId || args.Address != address) return;

                var dataFragmentResponse = args.DataFragmentResponse;
                responseData ??= new byte[dataFragmentResponse.WholeMessageLength];

                complete = Message.BuildMultiPartMessageData(dataFragmentResponse.WholeMessageLength, dataFragmentResponse.Offset,
                    dataFragmentResponse.LengthOfFragment, dataFragmentResponse.Data, responseData);
            }

            AuthenticationChallengeResponseReceived += Handler;

            ushort totalSize = (ushort)requestData.Count;
            ushort offset = 0;
            bool continueTransfer = true;

            try
            {
                while (!cancellationToken.IsCancellationRequested && continueTransfer)
                {
                    ushort fragmentSize = (ushort)Math.Min(maximumFragmentSize, totalSize - offset);
                    await SendCommand(connectionId, address, new AuthenticationChallengeFragment(
                            new MessageDataFragment(totalSize, offset, fragmentSize,
                                requestData.Skip(offset).Take((ushort)Math.Min(fragmentSize, totalSize - offset))
                                    .ToArray(), 
                                MessageDataFragmentFieldSize.TwoBytes)), cancellationToken)
                        .ConfigureAwait(false);

                    offset += fragmentSize;

                    // Determine if we should continue on successful status
                    continueTransfer = offset < totalSize;
                }

                // The PD has nothing to return until it has the whole challenge, so polling quickly any
                // earlier would only put a needless poll between the fragments.
                SetReceivingMultipartMessaging(connectionId, address, true);

                DateTime endTime = DateTime.UtcNow + timeout;
                
                while (DateTime.UtcNow <= endTime)
                {
                    if (complete)
                    {
                        return responseData;
                    }
                    
                    await Task.Delay(_timeToWaitToCheckOnData, cancellationToken);
                }

                throw new TimeoutException("Timeout waiting to receive challenge response.");
            }
            finally
            {
                AuthenticationChallengeResponseReceived -= Handler;
                SetReceivingMultipartMessaging(connectionId, address, false);
            }
        }

        /// <summary>
        /// Performs an asymmetric pairing exchange (EDHOC-style, ML-KEM-768 / ML-DSA-44) with a
        /// PD to establish a 32-byte OSDP 3 secure channel base key out-of-band, replacing the need
        /// for Installation Mode / SCBK-D.
        /// </summary>
        /// <remarks>
        /// The device should be added unsecured for the duration of pairing (the exchange runs in
        /// cleartext). On success, re-add the device with <see cref="SecureChannelVersion.OSDP3"/> and
        /// the returned <see cref="PairingResult.Scbk"/> to run the symmetric OSDP 3 handshake.
        /// </remarks>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="configuration">The ACU pairing credentials, trust anchor, and policy.</param>
        /// <param name="maximumFragmentSize">The maximum size of each pairing command fragment.</param>
        /// <param name="timeout">Time to wait for each pairing response message.</param>
        /// <param name="progress">Optional receiver for pairing progress reports across the exchange.</param>
        /// <param name="cancellationToken">The token to observe.</param>
        /// <returns>The derived SCBK and the authenticated peer identity.</returns>
        public async Task<PairingResult> PairDevice(Guid connectionId, byte address,
            PairingConfiguration configuration, ushort maximumFragmentSize = 128, TimeSpan? timeout = null,
            IProgress<PairingProgress> progress = null, CancellationToken cancellationToken = default)
        {
            if (configuration == null) throw new ArgumentNullException(nameof(configuration));

            var exchangeTimeout = timeout ?? TimeSpan.FromSeconds(30);
            using var scope = await BeginCommandAsync(connectionId, address, exchangeTimeout, cancellationToken);

            var session = new AcuPairingSession(configuration);

            // Weight the four messages so the reported fraction advances smoothly from 0 to 1 across
            // the whole exchange. Message 1 and 2 carry the bulk of the bytes (certificates, keys).
            progress?.Report(new PairingProgress(PairingStage.SendingRequest, 0.0));
            var message1 = session.CreateMessage1();
            var message2 = await ExchangePairingMessage(connectionId, address, message1, maximumFragmentSize,
                exchangeTimeout, scope.Token,
                f => progress?.Report(new PairingProgress(PairingStage.SendingRequest, 0.45 * f)),
                f => progress?.Report(new PairingProgress(PairingStage.AwaitingResponse, 0.45 + 0.30 * f)));
            ThrowIfRejectionResult(message2);

            var message3 = session.ProcessMessage2(message2);
            var resultMessage = await ExchangePairingMessage(connectionId, address, message3, maximumFragmentSize,
                exchangeTimeout, scope.Token,
                f => progress?.Report(new PairingProgress(PairingStage.SendingConfirmation, 0.75 + 0.15 * f)),
                f => progress?.Report(new PairingProgress(PairingStage.AwaitingResult, 0.90 + 0.10 * f)));

            var result = session.ProcessResult(resultMessage);
            progress?.Report(new PairingProgress(PairingStage.Completed, 1.0));
            return result;
        }

        private static void ThrowIfRejectionResult(byte[] message)
        {
            // If the PD returned a Result message in place of message 2, surface its status.
            if (message.Length >= 1 && message[0] == PairingMessages.TypeResult)
            {
                var result = PairingMessages.ParseResult(message);
                throw new PairingException(result.Status,
                    $"PD rejected pairing during the first exchange with status {result.Status}.");
            }
        }

        private async Task<byte[]> ExchangePairingMessage(Guid connectionId, byte address, byte[] outboundMessage,
            ushort maximumFragmentSize, TimeSpan timeout, CancellationToken cancellationToken,
            Action<double> onSendProgress = null, Action<double> onReceiveProgress = null)
        {
            bool complete = false;
            byte[] responseData = null;

            void Handler(object sender, MultiPartMessageDataReplyEventArgs args)
            {
                if (args.ConnectionId != connectionId || args.Address != address) return;

                var fragment = args.DataFragmentResponse;
                if (fragment.WholeMessageLength == 0) return;
                responseData ??= new byte[fragment.WholeMessageLength];

                complete = Message.BuildMultiPartMessageData(fragment.WholeMessageLength, fragment.Offset,
                    fragment.LengthOfFragment, fragment.Data, responseData);
                onReceiveProgress?.Invoke((double)(fragment.Offset + fragment.LengthOfFragment) /
                                          fragment.WholeMessageLength);
            }

            PairDataReplyReceived += Handler;

            var totalSize = (ushort)outboundMessage.Length;
            ushort offset = 0;

            try
            {
                while (!cancellationToken.IsCancellationRequested && offset < totalSize)
                {
                    var fragmentSize = (ushort)Math.Min(maximumFragmentSize, totalSize - offset);
                    var fragmentData = new byte[fragmentSize];
                    Array.Copy(outboundMessage, offset, fragmentData, 0, fragmentSize);

                    var reply = await SendCommand(connectionId, address, new PairFragment(
                            new MessageDataFragment(totalSize, offset, fragmentSize, fragmentData,
                                MessageDataFragmentFieldSize.TwoBytes)), cancellationToken, throwOnNak: false)
                        .ConfigureAwait(false);

                    if (reply.Type == (byte)ReplyType.Nak)
                    {
                        var nak = Nak.ParseData(reply.Payload);
                        throw new PairingException(PairingStatus.NotSupported,
                            $"PD rejected the pairing command (NAK: {nak.ErrorCode}). " +
                            "The device may not be configured for asymmetric pairing.");
                    }

                    offset += fragmentSize;
                    onSendProgress?.Invoke((double)offset / totalSize);
                }

                // The PD has nothing to return until it has the whole message, so polling quickly any
                // earlier would only put a needless poll between the fragments.
                SetReceivingMultipartMessaging(connectionId, address, true);

                var endTime = DateTime.UtcNow + timeout;
                while (DateTime.UtcNow <= endTime)
                {
                    if (complete)
                    {
                        return responseData;
                    }

                    await Task.Delay(_timeToWaitToCheckOnData, cancellationToken);
                }

                throw new TimeoutException("Timeout waiting to receive pairing response.");
            }
            finally
            {
                PairDataReplyReceived -= Handler;
                SetReceivingMultipartMessaging(connectionId, address, false);
            }
        }

        /// <summary>
        /// Inform the PD the maximum size that the ACU can receive.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="maximumReceiveSize">The maximum size that the ACU can receive.</param>
        /// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
        public async Task<bool> ACUReceiveSize(Guid connectionId, byte address, ushort maximumReceiveSize)
        {
            var reply = await SendCommand(connectionId, address, new ACUReceiveSize(maximumReceiveSize))
                .ConfigureAwait(false);

            return reply.Type == (byte)ReplyType.Ack;
        }

        /// <summary>
        /// Instructs the PD to maintain communication with the credential for a specified time.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="keepAliveTimeInMilliseconds">The length of time to maintain communication with credential.</param>
        /// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
        public async Task<bool> KeepReaderActive(Guid connectionId, byte address, ushort keepAliveTimeInMilliseconds)
        {
            var reply = await SendCommand(connectionId, address, new KeepReaderActive(keepAliveTimeInMilliseconds))
                .ConfigureAwait(false);

            return reply.Type == (byte)ReplyType.Ack;
        }

        /// <summary>
        /// Instructs the PD to abort the current operation.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <returns><c>true</c> if successful, <c>false</c> otherwise.</returns>
        public async Task<bool> AbortCurrentOperation(Guid connectionId, byte address)
        {
            var reply = await SendCommand(connectionId, address, new NoPayloadCommandData(CommandType.Abort))
                .ConfigureAwait(false);

            return reply.Type == (byte)ReplyType.Ack;
        }

        /// <summary>
        /// Is the PD online
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device</param>
        /// <param name="address">Address assigned to the device</param>
        /// <returns>Returns true if the PD is online</returns>
        public bool IsOnline(Guid connectionId, byte address)
        {
            return _buses[connectionId].IsOnline(address);
        }

        private void SetReceivingMultipartMessaging(Guid connectionId, byte address, bool isReceivingMultipartMessaging)
        {
            if (!_buses.TryGetValue(connectionId, out var bus))
            {
                throw new ArgumentException("Connection could not be found", nameof(connectionId));
            }
            
            bus.SetReceivingMultipartMessage(address, isReceivingMultipartMessaging);
        }
        
        private async Task<IncomingMessage> SendCommand(Guid connectionId, byte address, CommandData command,
            CancellationToken cancellationToken = default, bool throwOnNak = true)
        {
            var source = new TaskCompletionSource<IncomingMessage>();

            void EventHandler(object sender, ReplyEventArgs replyEventArgs)
            {
                var reply = replyEventArgs.Reply;

                // Only the reply to this call's own command, on this connection. A call that already has its
                // reply leaves the next one to another call that sent the same command object.
                if (source.Task.IsCompleted || reply.ConnectionId != connectionId ||
                    !reply.IsReplyTo(address, command) || !reply.TryClaim()) return;

                if (throwOnNak && replyEventArgs.Reply.ReplyMessage.Type == (byte)ReplyType.Nak)
                {
                    source.SetException(new NackReplyException(Nak.ParseData(reply.ReplyMessage.Payload)));
                }
                else
                {
                    source.SetResult(reply.ReplyMessage);
                }
            }

            if (!_buses.TryGetValue(connectionId, out var bus))
            {
                throw new ArgumentException("Connection could not be found", nameof(connectionId));
            }

            // Withdraws the command if this call gives up on it, so that it is not sent later, such as when
            // the PD comes back after an outage
            using var giveUp = new CancellationTokenSource();

            ReplyReceived += EventHandler;

            try
            {
                bus.SendCommand(address, command, giveUp.Token);

                var task = await Task.WhenAny(
                    source.Task, Task.Delay(_replyResponseTimeout, cancellationToken)).ConfigureAwait(false);

                if (source.Task != task)
                {
                    giveUp.Cancel();
                    throw task.IsCanceled 
                        ? new OperationCanceledException(cancellationToken)
                        : new TimeoutException();
                }

                return await source.Task;
            }
            finally
            {
                ReplyReceived -= EventHandler;
            }
        }

        /// <summary>
        /// Shutdown the control panel and stop all communication to PDs.
        /// </summary>
        public async Task Shutdown()
        {
            var shutdownCts = _shutdownCts;
            shutdownCts.Cancel();

            foreach (var bus in _buses.Values)
            {
                bus.ConnectionStatusChanged -= BusOnConnectionStatusChanged;
                await bus.Close().ConfigureAwait(false);

                foreach (byte address in bus.ConfigureDeviceAddresses)
                {
                    OnConnectionStatusChanged(bus.Id, address, false, false);
                }
                bus.Dispose();
            }
            _buses.Clear();

            while (Volatile.Read(ref _inFlightCommands) > 0)
            {
                await Task.Delay(_timeToWaitToCheckOnData).ConfigureAwait(false);
            }

            foreach (var requestLock in _requestLocks.Values)
            {
                requestLock.Dispose();
            }
            _requestLocks.Clear();

            _shutdownCts = new CancellationTokenSource();
            shutdownCts.Dispose();

            OSDPFileCaptureTracer.CloseAllWriters();
        }

        /// <summary>
        /// Reset communication sequence with the PD specified.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        public void ResetDevice(Guid connectionId, int address)
        {
            if (_buses.TryGetValue(connectionId, out Bus bus))
            {
                bus.ResetDevice(address);
            }
        }

        /// <summary>
        /// Add a PD to the control panel. This will replace an existing PD that is configured at the same address.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="useCrc">Use CRC for error checking.</param>
        /// <param name="useSecureChannel">
        /// Require the device to communicate with a secure channel. This needs polling: on a connection started with a
        /// poll interval of zero, commands are sent in the clear.
        /// </param>
        /// <param name="secureChannelKey">Set the secure channel key, default installation key is used if not specified.</param>
        public void AddDevice(Guid connectionId, byte address, bool useCrc, bool useSecureChannel, byte[] secureChannelKey = null)
        {
            if (!_buses.TryGetValue(connectionId, out Bus foundBus))
            {
                throw new ArgumentException("Connection could not be found", nameof(connectionId));
            }

            if (address > 127)
            {
                throw new ArgumentOutOfRangeException(nameof(address), "Address is out of range, it must between 0 and 127.");
            }

            foundBus.AddDevice(address, useCrc, useSecureChannel, useSecureChannel ? secureChannelKey : null);
        }

        /// <summary>
        /// Add a PD to the control panel with a specific secure channel version.
        /// This will replace an existing PD that is configured at the same address.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        /// <param name="useCrc">Use CRC for error checking.</param>
        /// <param name="useSecureChannel">
        /// Require the device to communicate with a secure channel. This needs polling: on a connection started with a
        /// poll interval of zero, commands are sent in the clear.
        /// </param>
        /// <param name="secureChannelKey">The secure channel key.</param>
        /// <param name="secureChannelVersion">The secure channel version (OSDP2 or OSDP3).</param>
        /// <param name="skipConnectBackoff">
        /// When set, the device's secure channel handshake runs at full poll speed for this bounded
        /// window instead of the usual one-second offline back-off between handshake steps. Use it only
        /// when the device is already known to be present — for example, immediately after asymmetric
        /// pairing establishes the key — so the switch to secure messaging is not delayed by seconds.
        /// Leave <c>null</c> (the default) for the standard behavior.
        /// </param>
        public void AddDevice(Guid connectionId, byte address, bool useCrc, bool useSecureChannel,
            byte[] secureChannelKey, SecureChannelVersion secureChannelVersion, TimeSpan? skipConnectBackoff = null)
        {
            if (!_buses.TryGetValue(connectionId, out Bus foundBus))
            {
                throw new ArgumentException("Connection could not be found", nameof(connectionId));
            }

            if (address > 127)
            {
                throw new ArgumentOutOfRangeException(nameof(address), "Address is out of range, it must between 0 and 127.");
            }

            foundBus.AddDevice(address, useCrc, useSecureChannel, useSecureChannel ? secureChannelKey : null,
                secureChannelVersion, skipConnectBackoff);
        }

        /// <summary>
        /// Remove a PD from the control panel.
        /// </summary>
        /// <param name="connectionId">Identify the connection for communicating to the device.</param>
        /// <param name="address">Address assigned to the device.</param>
        public void RemoveDevice(Guid connectionId, byte address)
        {
            if (_buses.TryGetValue(connectionId, out Bus bus))
            {
                bus.RemoveDevice(address);
            }
        }

        /// <summary>
        /// Attempts a device discovery on a given connection.
        /// </summary>
        /// <param name="connections">
        /// Enumerable instance which returns a set of connections (e.g. each having a different baud rate)
        /// on which the method will attempt to find the device. This enumerable can be considered a 
        /// factory that returns a different instance (and possibly instantiates it only when) when the
        /// discovery process invokes <see cref="IEnumerator.MoveNext"/>
        /// </param>
        /// <param name="options">Can be passed in for additional options for the discovery</param>
        /// <returns>
        /// If successful, an instance of DiscoveryResult which identifies the device along with
        /// providing its capabilities. Otherwise, will return null.
        /// </returns>
        public async Task<DiscoveryResult> DiscoverDevice(IEnumerable<IOsdpConnection> connections, DiscoveryOptions options = null)
        {
            options ??= new DiscoveryOptions();
            DiscoveryResult result = new();
            Guid connectionId = Guid.Empty;

            // ReSharper disable AccessToModifiedClosure
            // Disable the warning which doesn't apply to us as we are accumulating/modifying results of the discovery
            // in the above variables which are closed over. We are good with with

            void UpdateStatus(DiscoveryStatus status)
            {
                result.Status = status;
                options.ProgressCallback?.Invoke(result);
            }

            async Task<DeviceIdentification> TryIdReport(byte address)
            {
                try
                {
                    return await IdReport(connectionId, address, options.CancellationToken).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return null;
                }
            }

            async Task<bool> FindConnectionWithActiveDevice()
            {
                bool isFirst = true;

                foreach (IOsdpConnection connection in connections)
                {
                    if (!isFirst)
                    {
                        await Task.Delay(options.ReconnectDelay, options.CancellationToken);
                    }
                    isFirst = false;

                    // WARNING: We are specifying zero timespan here so that Polling is
                    // DISABLED on this entire connection. If we don't do this, it seems
                    // non-existent devices will attempt to start polling and those commands
                    // ends up getting "stuck" so that even when we get to the valid device
                    // we'll end up timing out and not finding it :(
                    // Polling on "other" devices should be doing this, but there's something
                    // funky in there. If the device we are looking for happens to be at addr
                    // 0, everything will work, but anything else doesn't unless we disable
                    // polling
                    connectionId = StartConnection(connection, TimeSpan.Zero, options.Tracer ?? (_ => {}));

                    AddDevice(connectionId, ConfigurationAddress, true, false);

                    result.Connection = connection;
                    UpdateStatus(DiscoveryStatus.LookingForDeviceOnConnection);

                    var deviceIdentification = await TryIdReport(ConfigurationAddress).ConfigureAwait(false);
                    if (deviceIdentification != null)
                    {
                        result.Id = deviceIdentification;
                        RemoveDevice(connectionId, ConfigurationAddress);
                        await StopConnection(connectionId).ConfigureAwait(false);
                        UpdateStatus(DiscoveryStatus.ConnectionWithDeviceFound);
                        return true;
                    }

                    await StopConnection(connectionId).ConfigureAwait(false);
                }

                result.Connection = null;
                return false;
            }

            async Task<bool> FindDeviceAddress()
            {
                connectionId = StartConnection(result.Connection, TimeSpan.Zero, options.Tracer ?? (_ => {}));
                for (byte address = 0; address < ConfigurationAddress; address++)
                {
                    AddDevice(connectionId, address, true, false);
                    
                    result.Address = address;
                    UpdateStatus(DiscoveryStatus.LookingForDeviceAtAddress);
                    var deviceIdentification = await TryIdReport(address).ConfigureAwait(false);

                    if (deviceIdentification != null)
                    {
                        result.Id = deviceIdentification;
                        UpdateStatus(DiscoveryStatus.DeviceIdentified);
                        return true;
                    }

                    RemoveDevice(connectionId, address);
                }
                await StopConnection(connectionId).ConfigureAwait(false);

                // Since we didn't find a valid device, for an unexpected reason
                // let's just leave the at the configuration address
                result.Address = ConfigurationAddress;
                return false;
            }

            async Task CheckForDefaultSecurityKey()
            {
                // A PD that reports no AES128 support can't accept the default key, so don't bother asking.
                // A PD that leaves the capability out is still asked.
                var communicationSecurity = result.Capabilities?.Get(CapabilityFunction.CommunicationSecurity);
                if (communicationSecurity != null && (communicationSecurity.Compliance & 0x01) == 0)
                {
                    result.UsesDefaultSecurityKey = false;
                    return;
                }

                // Both handlers run on the bus polling thread, and the PD keeps getting asked until the
                // connection is stopped, so the first answer wins and the rest are ignored
                var defaultKeyCheck =
                    new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

                void HandleStatusChange(object sender, ConnectionStatusEventArgs args)
                {
                    if (args.ConnectionId == connectionId && args.Address == result.Address &&
                        args.IsConnected && args.IsSecureChannelEstablished)
                    {
                        defaultKeyCheck.TrySetResult(true);
                    }
                }

                void HandleHandshakeFailed(object sender, Bus.SecureChannelHandshakeFailedEventArgs args)
                {
                    if (args.Address == result.Address)
                    {
                        defaultKeyCheck.TrySetResult(false);
                    }
                }

                Bus bus = null;
                ConnectionStatusChanged += HandleStatusChange;

                try
                {
                    connectionId = StartConnection(result.Connection, Bus.DefaultPollInterval,
                        options.Tracer ?? (_ => { }));

                    // Subscribe before the device is added so the first handshake reply can't be missed
                    bus = _buses[connectionId];
                    bus.SecureChannelHandshakeFailed += HandleHandshakeFailed;
                    AddDevice(connectionId, result.Address, true, true);

                    // A PD that never answers the handshake still needs the timeout
                    using var timeoutCancellation =
                        CancellationTokenSource.CreateLinkedTokenSource(options.CancellationToken);
                    var completedTask = await Task.WhenAny(defaultKeyCheck.Task,
                        Task.Delay(TimeSpan.FromSeconds(8), timeoutCancellation.Token)).ConfigureAwait(false);
                    timeoutCancellation.Cancel();

                    if (completedTask != defaultKeyCheck.Task)
                    {
                        options.CancellationToken.ThrowIfCancellationRequested();
                    }

                    result.UsesDefaultSecurityKey = completedTask == defaultKeyCheck.Task &&
                                                    await defaultKeyCheck.Task.ConfigureAwait(false);
                }
                finally
                {
                    ConnectionStatusChanged -= HandleStatusChange;
                    if (bus != null) bus.SecureChannelHandshakeFailed -= HandleHandshakeFailed;
                }
            }

            UpdateStatus(DiscoveryStatus.Started);

            // While we are doing discovery, we want to override default behavior which allows
            // underlying wire protocols to retry things if something goes wrong. In the
            // interests for time while cycling through every possible address, we are going to
            // not be as gracious
            var origResponseTimeout = _replyResponseTimeout;
            _replyResponseTimeout = options.ResponseTimeout;

            try
            {
                if (!_buses.IsEmpty)
                {
                    throw new ControlPanelInUseException();
                }

                if (!await FindConnectionWithActiveDevice().ConfigureAwait(false))
                {
                    UpdateStatus(DiscoveryStatus.DeviceNotFound);
                    return null;
                }

                if (!await FindDeviceAddress().ConfigureAwait(false))
                {
                    throw new DeviceDiscoveryException(
                        $"Unable to determine address of device that responded to a configuration address on baud rate {result.Connection.BaudRate}");
                }

                result.Capabilities = await DeviceCapabilities(connectionId, result.Address).ConfigureAwait(false);
                UpdateStatus(DiscoveryStatus.CapabilitiesDiscovered);

                // Connection above was opened intentionally with no polling (see above comments). Now we
                // need to open a new connection with polling before doing the next step
                await StopConnection(connectionId).ConfigureAwait(false);
                connectionId = Guid.Empty;

                await CheckForDefaultSecurityKey().ConfigureAwait(false);

                UpdateStatus(DiscoveryStatus.Succeeded);
                return result;
            }
            catch (Exception exception)
            {
                result.Error = exception;
                UpdateStatus(exception is OperationCanceledException 
                    ? DiscoveryStatus.Cancelled : DiscoveryStatus.Error);
                throw;
            }
            finally
            {
                if (connectionId != Guid.Empty) await StopConnection(connectionId).ConfigureAwait(false);
                _replyResponseTimeout = origResponseTimeout;
            }

            // ReSharper enable AccessToModifiedClosure
        }

        private void OnConnectionStatusChanged(Guid connectionId, byte address, bool isConnected,
            bool isSecureChannelEstablished)
        {
            ConnectionStatusChanged?.Invoke(this,
                new ConnectionStatusEventArgs(connectionId, address, isConnected, isSecureChannelEstablished));
        }

        private void OnReplyReceived(ReplyTracker reply)
        {
            // Not wrapped in try/catch: ReplyReceived is a private event whose subscribers are
            // internal SendCommand handlers. Exceptions must propagate back to callers via the
            // TaskCompletionSource so they receive the actual error instead of a timeout.
            ReplyReceived?.Invoke(this, new ReplyEventArgs { Reply = reply });

            try
            {
                switch ((ReplyType)reply.ReplyMessage.Type)
                {
                    case ReplyType.Nak:
                        NakReplyReceived?.Invoke(this,
                            new NakReplyEventArgs(reply.ConnectionId, reply.ReplyMessage.Address,
                                Nak.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.LocalStatusReport:
                        LocalStatusReportReplyReceived?.Invoke(this,
                            new LocalStatusReportReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                Model.ReplyData.LocalStatus.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.InputStatusReport:
                        InputStatusReportReplyReceived?.Invoke(this,
                            new InputStatusReportReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                Model.ReplyData.InputStatus.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.OutputStatusReport:
                        OutputStatusReportReplyReceived?.Invoke(this,
                            new OutputStatusReportReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                Model.ReplyData.OutputStatus.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.ReaderStatusReport:
                        ReaderStatusReportReplyReceived?.Invoke(this,
                            new ReaderStatusReportReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                Model.ReplyData.ReaderStatus.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.RawReaderData:
                        RawCardDataReplyReceived?.Invoke(this,
                            new RawCardDataReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                RawCardData.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.FormattedReaderData:
                        FormattedCardDataReplyReceived?.Invoke(this,
                            new FormattedCardDataReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                FormattedCardData.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.ManufactureSpecific:
                        ManufacturerSpecificReplyReceived?.Invoke(this,
                            new ManufacturerSpecificReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                ManufacturerSpecific.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.ExtendedRead:
                        ExtendedReadReplyReceived?.Invoke(this,
                            new ExtendedReadReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                ExtendedRead.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.PIVData:
                        PIVDataReplyReceived?.Invoke(this,
                            new MultiPartMessageDataReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                DataFragmentResponse.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.ExtendedPdIdReport:
                        ExtendedIdReplyReceived?.Invoke(this,
                            new MultiPartMessageDataReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                DataFragmentResponse.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.ResponseToChallenge:
                        AuthenticationChallengeResponseReceived?.Invoke(this,
                            new MultiPartMessageDataReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                DataFragmentResponse.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.PairData:
                        PairDataReplyReceived?.Invoke(this,
                            new MultiPartMessageDataReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                DataFragmentResponse.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.KeypadData:
                        KeypadReplyReceived?.Invoke(this,
                            new KeypadReplyEventArgs(reply.ConnectionId, reply.ReplyMessage.Address,
                                KeypadData.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.BiometricData:
                        BiometricReadResultsReplyReceived?.Invoke(this,
                            new BiometricReadResultsReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                BiometricReadResult.ParseData(reply.ReplyMessage.Payload)));
                        break;
                    case ReplyType.BiometricMatchResult:
                        BiometricMatchReplyReceived?.Invoke(this,
                            new BiometricMatchReplyEventArgs(reply.ConnectionId,
                                reply.ReplyMessage.Address,
                                BiometricMatchResult.ParseData(reply.ReplyMessage.Payload)));
                        break;
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Error in typed reply event handler for reply {ReplyType} from address {Address}",
                    (ReplyType)reply.ReplyMessage.Type, reply.ReplyMessage.Address);
            }

            try
            {
                RawReplyReceived?.Invoke(this,
                    new RawReplyEventArgs(reply.ConnectionId, reply.ReplyMessage.Address,
                        reply.ReplyMessage.Type, reply.ReplyMessage.Payload));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Error in raw reply event handler for reply {ReplyType} from address {Address}",
                    (ReplyType)reply.ReplyMessage.Type, reply.ReplyMessage.Address);
            }
        }

        private event EventHandler<ReplyEventArgs> ReplyReceived;

        /// <summary>
        /// Occurs when any reply is received.
        /// </summary>
        public event EventHandler<RawReplyEventArgs> RawReplyReceived;

        /// <summary>
        /// Occurs when connection status changed.
        /// </summary>
        public event EventHandler<ConnectionStatusEventArgs> ConnectionStatusChanged;

        /// <summary>
        /// Occurs when a negative reply is received.
        /// </summary>
        public event EventHandler<NakReplyEventArgs> NakReplyReceived;

        /// <summary>
        /// Occurs when local status report reply is received.
        /// </summary>
        public event EventHandler<LocalStatusReportReplyEventArgs> LocalStatusReportReplyReceived;

        /// <summary>
        /// Occurs when input status report reply is received.
        /// </summary>
        public event EventHandler<InputStatusReportReplyEventArgs> InputStatusReportReplyReceived;

        /// <summary>
        /// Occurs when output status report reply is received.
        /// </summary>
        public event EventHandler<OutputStatusReportReplyEventArgs> OutputStatusReportReplyReceived;

        /// <summary>
        /// Occurs when reader status report reply is received.
        /// </summary>
        public event EventHandler<ReaderStatusReportReplyEventArgs> ReaderStatusReportReplyReceived;

        /// <summary>
        /// Occurs when raw card data reply is received.
        /// </summary>
        public event EventHandler<RawCardDataReplyEventArgs> RawCardDataReplyReceived;

        /// <summary>
        /// Occurs when formatted card data reply is received.
        /// </summary>
        [Obsolete("Use Raw Card Data for incoming card reads.")]
        public event EventHandler<FormattedCardDataReplyEventArgs> FormattedCardDataReplyReceived;

        /// <summary>
        /// Occurs when manufacturer specific reply is received.
        /// </summary>
        public event EventHandler<ManufacturerSpecificReplyEventArgs> ManufacturerSpecificReplyReceived;

        /// <summary>
        /// Occurs when an extended read reply (transparent mode) is received.
        /// </summary>
        public event EventHandler<ExtendedReadReplyEventArgs> ExtendedReadReplyReceived;

        /// <summary>
        /// Occurs when key pad data reply is received.
        /// </summary>
        public event EventHandler<KeypadReplyEventArgs> KeypadReplyReceived;

        /// <summary>
        /// Occurs when biometric read results reply is received.
        /// </summary>
        private event EventHandler<BiometricReadResultsReplyEventArgs> BiometricReadResultsReplyReceived;

        /// <summary>
        /// Occurs when biometric match reply is received.
        /// </summary>
        private event EventHandler<BiometricMatchReplyEventArgs> BiometricMatchReplyReceived;

        /// <summary>
        /// Occurs when piv data reply is received.
        /// </summary>
        private event EventHandler<MultiPartMessageDataReplyEventArgs> PIVDataReplyReceived;

        /// <summary>
        /// Occurs when extended ID reply is received.
        /// </summary>
        private event EventHandler<MultiPartMessageDataReplyEventArgs> ExtendedIdReplyReceived;

        /// <summary>
        /// Occurs when authentication challenge response is received.
        /// </summary>
        private event EventHandler<MultiPartMessageDataReplyEventArgs> AuthenticationChallengeResponseReceived;

        /// <summary>
        /// Occurs when an asymmetric pairing response fragment is received.
        /// </summary>
        private event EventHandler<MultiPartMessageDataReplyEventArgs> PairDataReplyReceived;

        /// <summary>
        /// A negative reply that has been received.
        /// </summary>
        public class NakReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="NakReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="nak">A negative reply that has been received.</param>
            public NakReplyEventArgs(Guid connectionId, byte address, Nak nak)
            {
                ConnectionId = connectionId;
                Address = address;
                Nak = nak;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// A negative reply that has been received.
            /// </summary>
            public Nak Nak { get; }
        }

        /// <summary>
        /// A connection status has been changed.
        /// </summary>
        public class ConnectionStatusEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="ConnectionStatusEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="isConnected">Is the device currently connected?</param>
            /// <param name="isSecureChannelEstablished">Is the secure channel currently established.</param>
            public ConnectionStatusEventArgs(Guid connectionId, byte address, bool isConnected,
                bool isSecureChannelEstablished)
            {
                ConnectionId = connectionId;
                Address = address;
                IsConnected = isConnected;
                IsSecureChannelEstablished = isSecureChannelEstablished;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// Is the device currently connected?
            /// </summary>
            public bool IsConnected { get; }

            /// <summary>
            /// Is the secure channel currently established
            /// </summary>
            public bool IsSecureChannelEstablished { get; }

            /// <inheritdoc/>
            public override string ToString() =>
                $"{ConnectionId}:{Address} - Conn: {IsConnected}; Sec: {IsSecureChannelEstablished}";
        }

        /// <summary>
        /// The local status report reply has been received.
        /// </summary>
        public class LocalStatusReportReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="LocalStatusReportReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="localStatus">A local status report reply.</param>
            public LocalStatusReportReplyEventArgs(Guid connectionId, byte address, LocalStatus localStatus)
            {
                ConnectionId = connectionId;
                Address = address;
                LocalStatus = localStatus;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// A local status report reply.
            /// </summary>
            public LocalStatus LocalStatus { get; }
        }

        /// <summary>
        /// The input status report reply has been received.
        /// </summary>
        public class InputStatusReportReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="LocalStatusReportReplyEventArgs" /> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="inputStatus">An input status report reply.</param>
            public InputStatusReportReplyEventArgs(Guid connectionId, byte address, InputStatus inputStatus)
            {
                ConnectionId = connectionId;
                Address = address;
                InputStatus = inputStatus;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// An input status report reply.
            /// </summary>
            public InputStatus InputStatus { get; }
        }

        /// <summary>
        /// The output status report reply has been received.
        /// </summary>
        public class OutputStatusReportReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="OutputStatusReportReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="outputStatus">An output status report reply.</param>
            public OutputStatusReportReplyEventArgs(Guid connectionId, byte address, OutputStatus outputStatus)
            {
                ConnectionId = connectionId;
                Address = address;
                OutputStatus = outputStatus;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// An output status report reply.
            /// </summary>
            public OutputStatus OutputStatus { get; }
        }

        /// <summary>
        /// The reader status report reply has been received.
        /// </summary>
        public class ReaderStatusReportReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="ReaderStatusReportReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="readerStatus">A reader status report reply.</param>
            public ReaderStatusReportReplyEventArgs(Guid connectionId, byte address, ReaderStatus readerStatus)
            {
                ConnectionId = connectionId;
                Address = address;
                ReaderStatus = readerStatus;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// A reader status report reply.
            /// </summary>
            public ReaderStatus ReaderStatus { get; }
        }

        /// <summary>
        /// The raw card data reply has been received.
        /// </summary>
        public class RawCardDataReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="RawCardDataReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="rawCardData">A raw card data reply.</param>
            public RawCardDataReplyEventArgs(Guid connectionId, byte address, RawCardData rawCardData)
            {
                ConnectionId = connectionId;
                Address = address;
                RawCardData = rawCardData;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// A raw card data reply.
            /// </summary>
            public RawCardData RawCardData { get; }
        }

        /// <summary>
        /// The formatted card data reply has been received.
        /// </summary>
        public class FormattedCardDataReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="FormattedCardDataReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="formattedCardData">A formatted card data reply.</param>
            public FormattedCardDataReplyEventArgs(Guid connectionId, byte address, FormattedCardData formattedCardData)
            {
                ConnectionId = connectionId;
                Address = address;
                FormattedCardData = formattedCardData;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// A formatted card data reply.
            /// </summary>
            public FormattedCardData FormattedCardData { get; }
        }

        /// <summary>
        /// The manufacture specific reply has been received.
        /// </summary>
        public class ManufacturerSpecificReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="ManufacturerSpecificReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="manufacturerSpecific">A manufacturer specific reply.</param>
            public ManufacturerSpecificReplyEventArgs(Guid connectionId, byte address, ManufacturerSpecific manufacturerSpecific)
            {
                ConnectionId = connectionId;
                Address = address;
                ManufacturerSpecific = manufacturerSpecific;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// A manufacturer specific reply.
            /// </summary>
            public ManufacturerSpecific ManufacturerSpecific { get; }
        }

        /// <summary>
        /// The extended read (transparent mode) reply has been received.
        /// </summary>
        public class ExtendedReadReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="ExtendedReadReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="extendedRead">An extended read reply.</param>
            public ExtendedReadReplyEventArgs(Guid connectionId, byte address, ExtendedRead extendedRead)
            {
                ConnectionId = connectionId;
                Address = address;
                ExtendedRead = extendedRead;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// An extended read reply.
            /// </summary>
            public ExtendedRead ExtendedRead { get; }
        }

        /// <summary>
        /// The multi-part message reply has been received.
        /// </summary>
        private class MultiPartMessageDataReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="MultiPartMessageDataReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="dataFragmentResponse">A PIV data reply.</param>
            public MultiPartMessageDataReplyEventArgs(Guid connectionId, byte address, DataFragmentResponse dataFragmentResponse)
            {
                ConnectionId = connectionId;
                Address = address;
                DataFragmentResponse = dataFragmentResponse;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// A PIV data reply.
            /// </summary>
            public DataFragmentResponse DataFragmentResponse { get; }
        }

        /// <summary>
        /// The keypad reply has been received.
        /// </summary>
        public class KeypadReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="KeypadReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="keypadData">A keypad reply.</param>
            public KeypadReplyEventArgs(Guid connectionId, byte address, KeypadData keypadData)
            {
                ConnectionId = connectionId;
                Address = address;
                KeypadData = keypadData;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// A keypad reply..
            /// </summary>
            public KeypadData KeypadData { get; }
        }

        /// <summary>
        /// A biometric match reply has been received.
        /// </summary>
        private class BiometricReadResultsReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="BiometricReadResultsReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="biometricReadResult">A biometric read results reply.</param>
            public BiometricReadResultsReplyEventArgs(Guid connectionId, byte address,
                BiometricReadResult biometricReadResult)
            {
                ConnectionId = connectionId;
                Address = address;
                BiometricReadResult = biometricReadResult;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// A biometric read result reply.
            /// </summary>
            public BiometricReadResult BiometricReadResult { get; }
        }

        /// <summary>
        /// A biometric match reply has been received.
        /// </summary>
        private class BiometricMatchReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="BiometricMatchReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="biometricMatchResult">A biometric match reply.</param>
            public BiometricMatchReplyEventArgs(Guid connectionId, byte address,
                BiometricMatchResult biometricMatchResult)
            {
                ConnectionId = connectionId;
                Address = address;
                BiometricMatchResult = biometricMatchResult;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// A biometric match result reply..
            /// </summary>
            public BiometricMatchResult BiometricMatchResult { get; }
        }

        /// <summary>
        /// Track the status of a file transfer to a PD
        /// </summary>
        public class FileTransferStatus
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="FileTransferStatus"/> class.
            /// </summary>
            /// <param name="status">The last status returned from the PD</param>
            /// <param name="currentOffset">The current offset in the data of the file transfer</param>
            /// <param name="nak">Contains Nak reply data if returned</param>
            public FileTransferStatus(Model.ReplyData.FileTransferStatus.StatusDetail status, int currentOffset,
                Nak nak)
            {
                Status = status;
                CurrentOffset = currentOffset;
                Nak = nak;
            }

            /// <summary>
            /// The last status returned from the PD
            /// </summary>
            public Model.ReplyData.FileTransferStatus.StatusDetail  Status { get; }

            /// <summary>
            /// The current offset in the data of the file transfer
            /// </summary>
            public int CurrentOffset { get; }

            /// <summary>
            /// Contains Nak reply if returned
            /// </summary>
            public Nak Nak { get; }
        }

        /// <summary>
        /// An error has occurred during a file transfer operation.
        /// </summary>
        public class FileTransferException : Exception
        {
            internal FileTransferException(string msg, FileTransferStatus status) : base(msg)
            {
                Status = status;
            }

            /// <summary>
            /// The last received status from the PD that indicates what error has occurred.
            /// </summary>
            public FileTransferStatus Status { get; }
        }

        /// <summary>
        /// A reply has been received.
        /// </summary>
        public class RawReplyEventArgs : EventArgs
        {
            /// <summary>
            /// Initializes a new instance of the <see cref="RawReplyEventArgs"/> class.
            /// </summary>
            /// <param name="connectionId">Identify the connection for communicating to the device.</param>
            /// <param name="address">Address assigned to the device.</param>
            /// <param name="replyType">The reply type code of the message.</param>
            /// <param name="payload">The raw reply payload.</param>
            public RawReplyEventArgs(Guid connectionId, byte address, byte replyType, ReadOnlyMemory<byte> payload)
            {
                ConnectionId = connectionId;
                Address = address;
                ReplyType = replyType;
                Payload = payload;
            }

            /// <summary>
            /// Identify the connection for communicating to the device.
            /// </summary>
            public Guid ConnectionId { get; }

            /// <summary>
            /// Address assigned to the device.
            /// </summary>
            public byte Address { get; }

            /// <summary>
            /// The reply type code of the message.
            /// </summary>
            public byte ReplyType { get; }

            /// <summary>
            /// The raw reply payload.
            /// </summary>
            public ReadOnlyMemory<byte> Payload { get; }
        }

        private class ReplyEventArgs : EventArgs
        {
            public ReplyTracker Reply { get; set; }
        }
    }
}