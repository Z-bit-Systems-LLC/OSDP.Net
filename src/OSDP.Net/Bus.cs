using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

using Microsoft.Extensions.Logging;

using OSDP.Net.Connections;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tracing;
using OSDP.Net.Utilities;

// ReSharper disable TemplateIsNotCompileTimeConstantProblem

namespace OSDP.Net
{
    /// <summary>
    /// A group of OSDP devices sharing communications
    /// </summary>
    internal class Bus : IDisposable
    {
        internal const byte DriverByte = 0xFF;

        public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromMilliseconds(200);
        
        private readonly Dictionary<byte, bool> _lastOnlineConnectionStatus = new ();
        private readonly Dictionary<byte, bool> _lastSecureConnectionStatus = new ();
        
        private readonly ILogger<ControlPanel> _logger;
        private readonly TimeSpan _pollInterval;
        private readonly ChannelWriter<ReplyTracker> _replies;
        private readonly Action<TraceEntry> _tracer;
        private readonly SemaphoreSlim _commandAvailable = new (0, 1);
        private readonly IDeviceProxyFactory _deviceProxyFactory;

        private CancellationTokenSource _cancellationTokenSource;
        private Task _pollingTask;
        private  ImmutableSortedSet<DeviceProxy> _configuredDevices = ImmutableSortedSet<DeviceProxy>.Empty;

        public Bus(IOsdpConnection connection, ChannelWriter<ReplyTracker> replies, TimeSpan pollInterval,
            Action<TraceEntry> tracer, IDeviceProxyFactory deviceProxyFactory,
            // ReSharper disable once ContextualLoggerProblem
            ILogger<ControlPanel> logger = null)
        {
            Connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _replies = replies ?? throw new ArgumentNullException(nameof(replies));
            _pollInterval = pollInterval;
            _tracer = tracer;
            Id = Guid.NewGuid();
            _logger = logger;
            _deviceProxyFactory = deviceProxyFactory;
        }

        private bool IsPolling => _pollInterval > TimeSpan.Zero;

        /// <summary>
        /// Unique identifier of the bus
        /// </summary>
        public Guid Id { get; }

        /// <summary>
        /// The connection used by the bus. Each connection may only belong to one bus.
        /// </summary>
        public IOsdpConnection Connection { get; private set; }

        public IEnumerable<byte> ConfigureDeviceAddresses => _configuredDevices.Select(device => device.Address);

        public void Dispose()
        {
            _commandAvailable?.Dispose();
            _cancellationTokenSource?.Dispose();
        }

        private static TimeSpan IdleLineDelay(IOsdpConnection connection, int numberOfBytes)
        {
            // Let the connection define its own transmission timing (serial models baud rate;
            // in-memory connections are instantaneous). Fall back to the baud-based model for any
            // connection that does not derive from OsdpConnection.
            return connection is OsdpConnection osdpConnection
                ? osdpConnection.IdleLineDelay(numberOfBytes)
                : LineTiming.ForCharacters(connection.BaudRate, numberOfBytes);
        }

        /// <summary>
        /// Closes down the connection
        /// </summary>
        public async Task Close()
        {
            var cancellationTokenSource = _cancellationTokenSource;
            var pollingTask = _pollingTask;

            if (cancellationTokenSource != null)
            {
                cancellationTokenSource.Cancel();

                if (pollingTask != null)    
                {
                    await pollingTask.ConfigureAwait(false);
                }

                _cancellationTokenSource = null;
                _pollingTask = null;
            }
        }

        /// <summary>
        /// Send a command to a device
        /// </summary>
        /// <param name="address">Address of the device to send the command</param>
        /// <param name="command">The data for the command</param>
        /// <param name="withdrawn">Cancelled when the caller waiting for the reply gives up on it. The command
        /// is then not sent if it has not been yet, nor resent.</param>
        public void SendCommand(byte address, CommandData command, CancellationToken withdrawn = default)
        {
            var foundDevice = _configuredDevices.First(device => device.Address == address);
            foundDevice.SendCommand(command, withdrawn);
            SignalCommandAvailable();
        }

        private void SignalCommandAvailable()
        {
            // Collapse repeated signals into one, like the AutoResetEvent this replaces
            if (_commandAvailable.CurrentCount != 0) return;
            try
            {
                _commandAvailable.Release();
            }
            catch (SemaphoreFullException)
            {
                // Another caller signaled first
            }
            catch (ObjectDisposedException)
            {
                // Bus is shutting down
            }
        }

        /// <summary>
        /// Add a device to the bus
        /// </summary>
        /// <param name="address">Address of the device</param>
        /// <param name="useCrc">Use CRC for error checking</param>
        /// <param name="useSecureChannel">Use a secure channel to communicate</param>
        /// <param name="secureChannelKey">Set the secure channel key, default is used if not specified</param>
        /// <param name="secureChannelVersion">The secure channel version (OSDP2 or OSDP3)</param>
        /// <param name="skipConnectBackoff">When set, skip the offline back-off for this bounded window so a device already known to be present handshakes at poll speed</param>
        public void AddDevice(byte address, bool useCrc, bool useSecureChannel, byte[] secureChannelKey = null,
            SecureChannelVersion secureChannelVersion = SecureChannelVersion.OSDP2, TimeSpan? skipConnectBackoff = null)
        {
            var addedDevice = _deviceProxyFactory.Create(address, useCrc, useSecureChannel, secureChannelKey,
                secureChannelVersion);

            if (skipConnectBackoff is { } window && window > TimeSpan.Zero)
            {
                // The caller already knows this device is present (for example, right after pairing), so
                // let its secure channel handshake run at full poll speed instead of the one-second
                // offline back-off. The window is bounded, after which normal back-off resumes.
                addedDevice.SkipConnectBackoffUntil = DateTime.UtcNow + window;
            }

            PutOnBus(addedDevice);
        }

        /// <summary>
        /// Puts a device on the bus, in place of any device already there with the same address.
        /// </summary>
        private void PutOnBus(DeviceProxy addedDevice)
        {
            var configuredDevices = _configuredDevices.ToImmutableSortedSet();

            var foundDevice = configuredDevices.FirstOrDefault(device => device.Address == addedDevice.Address);

            if (foundDevice != null)
            {
                configuredDevices = configuredDevices.Remove(foundDevice);
            }

            configuredDevices = configuredDevices.Add(addedDevice);

            _configuredDevices = configuredDevices;
        }

        /// <summary>
        /// Remove a device from the bus
        /// </summary>
        /// <param name="address">Address of the device</param>
        public void RemoveDevice(byte address)
        {
            var configuredDevices = _configuredDevices.ToImmutableSortedSet();
            
            var foundDevice = configuredDevices.FirstOrDefault(device => device.Address == address);
            if (foundDevice == null) return;

            configuredDevices = configuredDevices.Remove(foundDevice);
            
            _configuredDevices = configuredDevices;
        }

        /// <summary>
        /// Is the device currently online?
        /// </summary>
        /// <param name="address">Address of the device</param>
        /// <returns>True if the device is online</returns>
        public bool IsOnline(byte address)
        {
            var foundDevice = _configuredDevices.First(device => device.Address == address);
            
            return  foundDevice.IsConnected;
        }

        /// <summary>
        /// The secure channel version that the device uses.
        /// </summary>
        /// <param name="address">Address of the device</param>
        internal SecureChannelVersion SecureChannelVersionOf(byte address) =>
            _configuredDevices.First(device => device.Address == address).SecureChannelVersion;

        /// <summary>
        /// Start polling the devices on the bus
        /// </summary>
        /// <returns></returns>
        public void StartPolling()
        {
            var cancellationTokenSource = _cancellationTokenSource;
            if (cancellationTokenSource != null) return;
            _cancellationTokenSource = cancellationTokenSource = new CancellationTokenSource();

            _pollingTask = Task.Run(async () =>
            {
                try
                {
                    await PollingLoop(cancellationTokenSource.Token).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger?.LogError(exception,
                        "[{OsdpConnection}] Unexpected exception in polling loop for connection {Guid}", Connection,
                        Id);
                }
            });
        }

        /// <summary>
        /// Poll the devices on the bus
        /// </summary>
        /// <returns></returns>
        private async Task PollingLoop(CancellationToken cancellationToken)
        {
            DateTime lastMessageSentTime = DateTime.MinValue;
            while (!cancellationToken.IsCancellationRequested)
            {
                if (!Connection.IsOpen)
                {
                    try
                    {
                        await Connection.Open();
                    }
                    catch (Exception exception)
                    {
                        _logger?.LogError(exception, $"[{Connection}] Error while opening connection");
                        foreach (var device in _configuredDevices)
                        {
                            ResetDevice(device);
                            UpdateConnectionStatus(device);
                        }
                        
                        await Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);

                        continue;
                    }
                }

                if (IsPolling)
                {
                    // Allow for immediate processing of commands in queue or incoming multipart messages. A
                    // command for a device that is held back waits, rather than starting rounds that skip it.
                    while (_pollInterval - (DateTime.UtcNow - lastMessageSentTime) > TimeSpan.Zero &&
                           !_configuredDevices.Any(device1 =>
                               device1.HasQueuedCommand && !IsHeldBack(device1, DateTime.UtcNow)) &&
                           !_configuredDevices.Any(device2 => device2.IsReceivingMultipartMessage) &&
                           !cancellationToken.IsCancellationRequested)
                    {
                        // Wakes as soon as a command is queued instead of sleeping through it
                        await WaitForCommand(TimeSpan.FromMilliseconds(10), cancellationToken).ConfigureAwait(false);
                    }

                    lastMessageSentTime = DateTime.UtcNow;

                    if (!_configuredDevices.Any())
                    {
                        continue;
                    }
                }
                else
                {
                    // Keep CPU usage down while waiting for next command
                    await WaitForCommand(TimeSpan.FromMilliseconds(10), cancellationToken).ConfigureAwait(false);
                }

                // Don't put another round on the wire once the connection is being stopped
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                foreach (var device in _configuredDevices)
                {
                    // Right now it always sends sequence 0
                    if (!IsPolling)
                    {
                        device.MessageControl.ResetSequence();
                    }

                    // Delay requested by the PD during a file transfer, or set below to send a device that is
                    // not connected at most one command a second
                    var now = DateTime.UtcNow;
                    if (device.RequestDelay > now)
                    {
                        continue;
                    }

                    if (IsPolling && device.NoReplyBackoff.IsHoldingBack(now))
                    {
                        // It still goes offline on time, rather than when its next command is due
                        ResetIfGoneOffline(device);
                        continue;
                    }
                    
                    if (device.NeedsNewSession)
                    {
                        _logger?.LogDebug("[{Connection}] Starting a new secure channel session with address {Address} because it did not answer the last command",
                            Connection, device.Address);
                        ResetDevice(device, keepQueuedCommands: true);
                        continue;
                    }

                    var commandMessage = device.GetNextCommandData(IsPolling);
                    if (commandMessage == null ||
                        (WaitingForNextMultiMessage(commandMessage.Code, device.IsSendingMultipartMessage) &&
                         !device.IsRepeatOfUnansweredCommand(commandMessage)))
                    {
                        continue;
                    }
                    
                    ReplyTracker reply;
                    
                    // A device that is not connected is sent at most one command a second, unless the caller
                    // that added it knew it to be present
                    if (IsPolling && !ResetIfGoneOffline(device) && !device.IsConnected &&
                        device.SkipConnectBackoffUntil < DateTime.UtcNow)
                    {
                        device.RequestDelay = DateTime.UtcNow + TimeSpan.FromSeconds(1);
                    }

                    var sentAt = DateTime.UtcNow;
                    try
                    {
                        reply = await SendCommandAndReceiveReply(commandMessage, device, cancellationToken).ConfigureAwait(false);
                        device.NoReplyBackoff.ReplyReceived(DateTime.UtcNow);

                        // Prevent plain text message replies when secure channel has been established
                        // The busy and Nak reply types are a special case which is allowed to be sent as insecure message on a secure channel
                        // That includes the Ack to a KeySet command. Anyone on the line can send one in the clear, and the
                        // ACU would change to a key that the PD does not have.
                        if (reply.IsValidReply &&
                            reply.ReplyMessage.Type != (byte)ReplyType.Busy && reply.ReplyMessage.Type != (byte)ReplyType.Nak && device.UseSecureChannel &&
                            device.IsSecurityEstablished && !reply.ReplyMessage.IsSecureMessage)
                        {
                            _logger?.LogWarning(
                                "A plain text message was received when the secure channel had been established");
                            device.ResetSecureChannelSession();
                            ResetDevice(device, keepQueuedCommands: true);
                            continue;
                        }
                    }
                    catch (TimeoutException exception)
                    {
                        device.NoReplyBackoff.NoReplyReceived(sentAt);

                        switch (IsPolling)
                        {
                            // Make sure the security is reset properly if reader goes offline. The device is
                            // checked directly rather than looked up by address, as it may have been taken off
                            // the bus while this waited for its reply.
                            case true when device.IsSecurityEstablished && !device.IsConnected:
                                ResetDevice(device);
                                break;
                            default:
                                _logger?.LogDebug($"[{Connection}] Retrying command {commandMessage} on connection {Id} because \"{exception.Message}\".");
                                device.RetryCommand(commandMessage.PayloadData as CommandData, isBusyRetry: false);
                                break;
                        }

                        continue;
                    }
                    catch (Exception exception)
                    {
                        if (!cancellationToken.IsCancellationRequested)
                        {
                            _logger?.LogError(exception,
                                $"[{Connection}] Error while sending command {commandMessage} to address {commandMessage.Address}. Connection {Id}");
                        }

                        continue;
                    }

                    try
                    {
                        // A damaged reply is as good as lost, whatever its fields say. The PD repeats its reply when
                        // it gets the command again on the same SQN (OSDP v2.2.2 subclause 7.1).
                        if (!reply.IsValidReply)
                        {
                            _logger?.LogDebug($"[{Connection}] Retrying command {commandMessage} on connection {Id} because the reply to it was damaged or came from another device.");
                            device.RetryCommand(commandMessage.PayloadData as CommandData, isBusyRetry: false);
                        }
                        else if (reply.ReplyMessage.Type == (byte)ReplyType.Busy)
                        {
                            _logger?.LogDebug($"[{Connection}] Retrying command {commandMessage} on connection {Id} because the device is busy.");
                            device.RetryCommand(commandMessage.PayloadData as CommandData, isBusyRetry: true);
                        }
                        else if (IsCheckCharacterErrorNak(reply) &&
                                 device.RetryCommand(commandMessage.PayloadData as CommandData, isBusyRetry: false))
                        {
                            _logger?.LogDebug($"[{Connection}] Retrying command {commandMessage} on connection {Id} because the device received it with a bad checksum or CRC.");
                        }
                        else
                        {
                            ProcessReply(reply, device);
                        }
                    }
                    catch (Exception exception)
                    {
                        _logger?.LogError(exception, $"[{Connection}] Error while processing reply {reply} from address {reply.ReplyMessage.Address}");
                        continue;
                    }

                    await Task.Delay(IdleLineDelay(Connection, 2)).ConfigureAwait(false);
                }
            }

            // The polling task is complete. Time to close the connection.
            try
            { 
                await Connection.Close();
            }
            catch(Exception exception)
            {
                _logger?.LogError(exception, $"[{Connection}] Error while closing connection {Id}.");
            }
        }

        private static async Task Delay(TimeSpan delay, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The polling loop checks the token and exits normally, so the connection is still closed
            }
        }

        private async Task WaitForCommand(TimeSpan timeout, CancellationToken cancellationToken)
        {
            try
            {
                await _commandAvailable.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The polling loop checks the token and exits normally, so the connection is still closed
            }
        }

        /// <summary>
        /// Whether to send a device nothing for now: the PD asked for a delay during a file transfer, the
        /// device is not connected and is sent at most one command a second, or it has stopped answering and
        /// its next command is not due (<see cref="NoReplyBackoff"/>).
        /// </summary>
        private bool IsHeldBack(DeviceProxy device, DateTime now) =>
            device.RequestDelay > now || (IsPolling && device.NoReplyBackoff.IsHoldingBack(now));

        /// <summary>
        /// Raises any change in the connection status of a device, and resets the device once it loses the
        /// connection. One that has not connected since it was last reset is already starting over, and
        /// resetting it again would lose the commands it kept.
        /// </summary>
        /// <returns>True if the device lost the connection and was reset.</returns>
        private bool ResetIfGoneOffline(DeviceProxy device)
        {
            try
            {
                if (!UpdateConnectionStatus(device) || device.IsConnected || !device.HasConnected) return false;

                ResetDevice(device);
                return true;
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, $"[{Connection}] Error while notifying connection status for address {device.Address}");
                return false;
            }
        }

        private static bool WaitingForNextMultiMessage(byte messageCode, bool sendingMultiMessage)
        {
            // File transfer override, it doesn't need to wait
            return sendingMultiMessage && messageCode != (byte)CommandType.FileTransfer;
        }

        public event EventHandler<ConnectionStatusEventArgs> ConnectionStatusChanged;

        /// <summary>
        /// Raised on the polling thread when a PD turns down a secure channel handshake. The bus keeps
        /// retrying the handshake afterward, so this can fire repeatedly for the same device.
        /// </summary>
        public event EventHandler<SecureChannelHandshakeFailedEventArgs> SecureChannelHandshakeFailed;

        /// <summary>
        /// Determine if the connection status needs to be updated
        /// </summary>
        /// <param name="device"></param>
        /// <returns>Return true if the connection status changed</returns>
        private bool UpdateConnectionStatus(DeviceProxy device)
        {
            bool isConnected = device.IsConnected;
            bool isSecureChannelEstablished = device.IsSecurityEstablished;

            // Default to false when initializing status checks
            _lastOnlineConnectionStatus.TryAdd(device.Address, false);
            _lastSecureConnectionStatus.TryAdd(device.Address, false);
            
            bool onlineConnectionChanged = _lastOnlineConnectionStatus[device.Address] != isConnected;
            bool secureChannelStatusChanged = _lastSecureConnectionStatus[device.Address] != isSecureChannelEstablished;

            if (!onlineConnectionChanged && !secureChannelStatusChanged) return false;

            _lastOnlineConnectionStatus[device.Address] = isConnected;
            _lastSecureConnectionStatus[device.Address] = isSecureChannelEstablished;
            
            var handler = ConnectionStatusChanged;
            handler?.Invoke(this,
                new ConnectionStatusEventArgs(device.Address, isConnected, device.IsSecurityEstablished));

            return true;
        }

        /// <summary>
        /// An osdp_NAK 0x01 means the PD received the command with bad check characters and did not act on
        /// it, so the command is resent with the same SQN instead of the NAK ending it (OSDP v2.2.2 subclause
        /// 5.8). A NAK on SQN zero ends the connection (Annex D.6), so it is left to <see cref="ProcessReply"/>.
        /// </summary>
        private static bool IsCheckCharacterErrorNak(ReplyTracker reply)
        {
            var message = reply.ReplyMessage;
            return reply.IsValidReply &&
                   message.Type == (byte)ReplyType.Nak &&
                   message.Sequence != 0 &&
                   (!message.IsSecureMessage || message.IsValidMac) &&
                   message.Payload.Length > 0 &&
                   message.Payload[0] == (byte)ErrorCode.BadChecksumOrCrc;
        }

        private void ProcessReply(ReplyTracker reply, DeviceProxy device)
        {
            // Request from PD to reset connection
            if (device.IsConnected && reply.ReplyMessage.ControlBlock.Sequence == 0)
            {
                ResetDevice(device, keepQueuedCommands: true, CommandTurnedDownByReset(reply));
                return;
            }
            
            if (reply.ReplyMessage.IsSecureMessage)
            {
                if (!reply.ReplyMessage.IsValidMac)
                {
                    ResetDevice(device, keepQueuedCommands: true);
                    return;
                }
            }

            // Anything else in reply to the handshake, such as a card read sent in the clear, comes from a PD
            // that has not opened the secure channel and must not reach the application as one of its replies.
            // An osdp_RMAC_I out of step would mark the session as established without any session keys.
            if (!reply.FitsSecureChannelHandshake)
            {
                _logger?.LogWarning(
                    $"[{Connection}] Dropping reply 0x{reply.ReplyMessage.Type:X2} from address {reply.ReplyMessage.Address} to command 0x{reply.IssuingCommand.Code:X2}, which does not fit the secure channel handshake");
                return;
            }

            if (reply.ReplyMessage.Type != (byte)ReplyType.Busy)
            {
                device.ValidReplyHasBeenReceived(reply.ReplyMessage.Sequence);
            }
            else
            {
                return;
            }

            if (reply.ReplyMessage.Type == (byte)ReplyType.Nak)
            {
                var errorCode = (ErrorCode)reply.ReplyMessage.Payload.First();
                if ((device.IsSecurityEstablished &&
                     (errorCode is ErrorCode.DoesNotSupportSecurityBlock or ErrorCode.CommunicationSecurityNotMet ||
                      // This only turns down the command, unless it is unencrypted: the PD has lost the session
                      (errorCode == ErrorCode.UnableToProcessCommand && !reply.ReplyMessage.IsSecureMessage))) ||
                    errorCode == ErrorCode.UnexpectedSequenceNumber ||
                    // The PD never got to decrypt the command, so its message counter is behind the ACU's
                    (device.IsSecurityEstablished && device.MessageSecureChannel.IsOSDP3 &&
                     errorCode == ErrorCode.BadChecksumOrCrc))
                {
                    ResetDevice(device, keepQueuedCommands: true);
                }

                if (reply.IsReplyToSecureChannelHandshake &&
                    errorCode is ErrorCode.UnknownCommandCode or ErrorCode.DoesNotSupportSecurityBlock
                        or ErrorCode.CommunicationSecurityNotMet)
                {
                    OnSecureChannelHandshakeFailed(device.Address, SecureChannelHandshakeFailure.Nak);
                }

                // The PD turned down the server cryptogram, so restart the handshake with a new RND.A rather
                // than resending the same osdp_SCRYPT (OSDP v2.2.2 Annex D.1.3.4)
                if (reply.IssuingCommand.Code == (byte)CommandType.ServerCryptogram)
                {
                    device.ResetSecureChannelSession();
                }
            }

            switch ((ReplyType)reply.ReplyMessage.Type)
            {
                case ReplyType.CrypticData:
                    try
                    {
                        device.InitializeSecureChannel(reply.ReplyMessage.Payload, reply.ReplyMessage.SecureBlockData);
                    }
                    catch (SecureChannelKeyTypeMismatchException)
                    {
                        OnSecureChannelHandshakeFailed(device.Address, SecureChannelHandshakeFailure.KeyTypeMismatch);
                        throw;
                    }
                    catch (Exception)
                    {
                        OnSecureChannelHandshakeFailed(device.Address,
                            SecureChannelHandshakeFailure.ClientCryptogramRejected);
                        throw;
                    }
                    break;
                case ReplyType.InitialRMac:
                    if (!reply.ValidateSecureChannelEstablishment())
                    {
                        _logger?.LogError($"[{Connection}] Cryptogram not accepted by address {reply.ReplyMessage.Address}, or its initial R-MAC is not valid");

                        // Restart the handshake with a new RND.A rather than resending the same osdp_SCRYPT
                        device.ResetSecureChannelSession();
                        OnSecureChannelHandshakeFailed(device.Address,
                            SecureChannelHandshakeFailure.ServerCryptogramRejected);
                    }
                    break;
            }

            // The PD keeps using its old key until the session ends, so end it now and start a new one with
            // the new key
            if (reply.ReplyMessage.Type == (byte)ReplyType.Ack && device.UseSecureChannel &&
                reply.IssuingCommand.PayloadData is EncryptionKeyConfiguration newKey &&
                newKey.IsBaseKeyFor(device.SecureChannelVersion))
            {
                ResetDevice(device, keepQueuedCommands: true, secureChannelKey: newKey.KeyData);
            }

            _replies.TryWrite(reply);
        }

        private void OnSecureChannelHandshakeFailed(byte address, SecureChannelHandshakeFailure failure)
        {
            try
            {
                SecureChannelHandshakeFailed?.Invoke(this, new SecureChannelHandshakeFailedEventArgs(address, failure));
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, $"[{Connection}] Error while notifying secure channel handshake failure for address {address}");
            }
        }

        public void ResetDevice(int address)
        {
            var foundDevice = _configuredDevices.First(device => device.Address == address);
            
            ResetDevice(foundDevice);
        }

        public void SetSendingMultipartMessage(byte address, bool isSendingMultipartMessage)
        {
            var foundDevice = _configuredDevices.First(device => device.Address == address);

            foundDevice.IsSendingMultipartMessage = isSendingMultipartMessage;
        }
        
        public void SetReceivingMultipartMessage(byte address, bool isReceivingMultipartMessage)
        {
            var foundDevice = _configuredDevices.First(device => device.Address == address);

            foundDevice.IsReceivingMultipartMessage = isReceivingMultipartMessage;
        }

        public void SetSendingMultiMessageNoSecureChannel(byte address, bool isSendingMultiMessageNoSecureChannel)
        {
            var foundDevice = _configuredDevices.First(device => device.Address == address);

            foundDevice.IsSendingMultiMessageNoSecureChannel = isSendingMultiMessageNoSecureChannel;
            foundDevice.MessageControl.IsSendingMultiMessageNoSecureChannel = isSendingMultiMessageNoSecureChannel;
            if (isSendingMultiMessageNoSecureChannel)
            {
                foundDevice.ResetSecureChannelSession();
            }
        }

        public void SetRequestDelay(byte address, DateTime requestDelay)
        {
            var foundDevice = _configuredDevices.First(device => device.Address == address);

            foundDevice.RequestDelay = requestDelay;
        }

        /// <summary>
        /// Starts the connection to a device over, with a new sequence and secure channel session.
        /// </summary>
        /// <param name="device">The device to reset.</param>
        /// <param name="keepQueuedCommands">True when the PD is still answering, so the commands waiting for it
        /// are sent once the connection is re-established. Leave false when it is unreachable: the commands
        /// would only be sent once it came back, long after their callers had given up on them.</param>
        /// <param name="interruptedCommand">A command that the PD turned down without acting on it as it
        /// reset the connection, to send once the connection is re-established.</param>
        /// <param name="secureChannelKey">The key for the new secure channel session, when it is not the one
        /// that the device has been using.</param>
        private void ResetDevice(DeviceProxy device, bool keepQueuedCommands = false,
            CommandData interruptedCommand = null, byte[] secureChannelKey = null)
        {
            var restartedDevice = _deviceProxyFactory.Create(device.Address, device.MessageControl.UseCrc,
                device.UseSecureChannel, secureChannelKey ?? device.SecureChannelKey, device.SecureChannelVersion);

            // Carry over any remaining fast-connect window so resetting the proxy (which recreates it)
            // does not drop the request to skip the offline back-off. Without this, re-adding a device
            // at an address that was just connected triggers an immediate reset that would otherwise
            // discard the window and reinstate the per-step back-off during the handshake.
            restartedDevice.SkipConnectBackoffUntil = device.SkipConnectBackoffUntil;

            if (keepQueuedCommands)
            {
                restartedDevice.TakeOverCommands(device, interruptedCommand);
            }

            restartedDevice.TakeOverNoReplyBackoff(device);

            PutOnBus(restartedDevice);
        }

        /// <summary>
        /// The command that the PD turned down without acting on it when it answered with a reset: an
        /// osdp_NAK 0x01 on SQN zero means the command arrived with bad check characters (OSDP v2.2.2 Annex
        /// D.6). A poll or secure channel handshake command is not returned, because the restarted connection
        /// sends its own.
        /// </summary>
        internal static CommandData CommandTurnedDownByReset(ReplyTracker reply)
        {
            var message = reply.ReplyMessage;
            var command = reply.IssuingCommand;

            bool isBadCheckCharacterNak = message.Type == (byte)ReplyType.Nak &&
                                          message.Payload.Length > 0 &&
                                          message.Payload[0] == (byte)ErrorCode.BadChecksumOrCrc;
            bool isSentByRestartedConnection = command.Code is (byte)CommandType.Poll
                or (byte)CommandType.SessionChallenge or (byte)CommandType.ServerCryptogram;

            return isBadCheckCharacterNak && !isSentByRestartedConnection ? command.PayloadData as CommandData : null;
        }

        private async Task<ReplyTracker> SendCommandAndReceiveReply(OutgoingMessage command, DeviceProxy device, CancellationToken cancellationToken)
        {
            byte[] commandData;
            try
            {
                commandData = device.BuildFrame(command);
            }
            catch (Exception exception)
            {
                _logger?.LogError(exception, $"[{Connection}] Error while building command {command}");
                throw;
            }
 
            await Connection.WriteAsync(commandData).ConfigureAwait(false);

            _tracer(new TraceEntry(TraceDirection.Output, Id, commandData.Skip(1).ToArray()));

            await Task.Delay(IdleLineDelay(Connection, commandData.Length)).ConfigureAwait(false);

            return await ReceiveReply(command, device, cancellationToken);
        }

        private async Task<ReplyTracker> ReceiveReply(OutgoingMessage command, DeviceProxy device, CancellationToken cancellationToken)
        {
            while (true)
            {
                var replyBuffer = new Collection<byte>();

                if (!await WaitForStartOfMessage(Connection, replyBuffer, device.IsSendingMultipartMessage ? TimeSpan.FromSeconds(1) : TimeSpan.Zero, cancellationToken).ConfigureAwait(false))
                {
                    throw new TimeoutException("Timeout waiting for reply message");
                }

                if (!await WaitForMessageLength(Connection, replyBuffer, cancellationToken).ConfigureAwait(false))
                {
                    throw new TimeoutException("Timeout waiting for reply message length");
                }

                if (!await WaitForRestOfMessage(Connection, replyBuffer, ExtractMessageLength(replyBuffer), cancellationToken).ConfigureAwait(false))
                {
                    throw new TimeoutException("Timeout waiting for rest of reply message");
                }

                _tracer(new TraceEntry(TraceDirection.Input, Id, replyBuffer.ToArray()));

                // Checked on the raw bytes: parsing a secure reply runs it through the MAC chain, which a
                // reply from an earlier session would corrupt
                if (!IsReplyToCommand(replyBuffer, command.ControlBlock.Sequence))
                {
                    _logger?.LogDebug(
                        "[{Connection}] Discarding a reply with sequence number {ReplySequence} while waiting for the reply to sequence number {CommandSequence}",
                        Connection, ExtractSequence(replyBuffer), command.ControlBlock.Sequence);
                    continue;
                }

                return new ReplyTracker(Id, new IncomingMessage(replyBuffer.ToArray(), device.MessageSecureChannel), command, device);
            }
        }

        /// <summary>
        /// A PD replies with the sequence number of the command it is answering, or with zero to ask the
        /// ACU to reset the connection (OSDP v2.2.2 Table 2, SQN). A reply with any other sequence number
        /// answers an earlier command, such as one still on the wire when the connection was restarted.
        /// Taking it as the reply to this command would leave every later reply answering the command
        /// before it, which breaks the secure channel handshake.
        /// </summary>
        /// <param name="replyBuffer">The reply, starting at the start of message byte.</param>
        /// <param name="commandSequence">The sequence number of the command sent.</param>
        /// <returns>True if the reply can be the reply to the command.</returns>
        internal static bool IsReplyToCommand(IReadOnlyList<byte> replyBuffer, byte commandSequence)
        {
            var replySequence = ExtractSequence(replyBuffer);
            return replySequence == commandSequence || replySequence == 0;
        }

        private static byte ExtractSequence(IReadOnlyList<byte> replyBuffer) => (byte)(replyBuffer[4] & 0x03);

        internal static ushort ExtractMessageLength(IReadOnlyList<byte> replyBuffer)
        {
            return Message.ConvertBytesToUnsignedShort(new[] {replyBuffer[2], replyBuffer[3]});
        }

        internal static async Task<bool> WaitForRestOfMessage(IOsdpConnection connection, ICollection<byte> replyBuffer, ushort replyLength, CancellationToken cancellationToken,
            TimeSpan? interCharacterTimeout = null)
        {
            while (replyBuffer.Count < replyLength)
            {
                int maxReadBufferLength = connection.BaudRate / 40;
                int remainingLength = replyLength - replyBuffer.Count;
                byte[] readBuffer = new byte[Math.Min(maxReadBufferLength, remainingLength)];
                int bytesRead =
                    await TimeOutReadAsync(connection, readBuffer,
                            interCharacterTimeout ?? connection.ReplyTimeout + IdleLineDelay(connection, readBuffer.Length),
                            cancellationToken)
                        .ConfigureAwait(false);
                if (bytesRead > 0)
                {
                    for (int index = 0; index < bytesRead; index++)
                    {
                        replyBuffer.Add(readBuffer[index]);
                    }
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        internal static async Task<bool> WaitForMessageLength(IOsdpConnection connection, ICollection<byte> replyBuffer, CancellationToken cancellationToken,
            TimeSpan? interCharacterTimeout = null)
        {
            while (replyBuffer.Count < 4)
            {
                byte[] readBuffer = new byte[4];
                int bytesRead =
                    await TimeOutReadAsync(connection, readBuffer, interCharacterTimeout ?? connection.ReplyTimeout,
                            cancellationToken)
                        .ConfigureAwait(false);
                if (bytesRead > 0)
                {
                    for (int index = 0; index < bytesRead; index++)
                    {
                        replyBuffer.Add(readBuffer[index]);
                    }
                }
                else
                {
                    return false;
                }
            }

            return true;
        }

        internal static async Task<bool> WaitForStartOfMessage(IOsdpConnection connection, ICollection<byte> replyBuffer, TimeSpan extraWait, CancellationToken cancellationToken)
        {
            while (true)
            {
                byte[] readBuffer = new byte[1];
                int bytesRead = await TimeOutReadAsync(connection, readBuffer,
                        connection.ReplyTimeout + extraWait,
                        cancellationToken)
                    .ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    return false;
                }

                if (readBuffer[0] != Message.StartOfMessage)
                {
                    continue;
                }

                replyBuffer.Add(readBuffer[0]);
                break;
            }

            return true;
        }

        private static async Task<int> TimeOutReadAsync(IOsdpConnection connection, byte[] buffer, TimeSpan timeout, CancellationToken cancellationToken)
        {
            using var timedCancellationTokenSource = new CancellationTokenSource(timeout);
            using var linkedCancellationTokenSource =
                CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timedCancellationTokenSource.Token);
            try
            {
                return await connection.ReadAsync(buffer, linkedCancellationTokenSource.Token).ConfigureAwait(false);
            }
            catch
            {
                // TODO: be more selective with exception types?
                return 0;
            }
        }

        public class ConnectionStatusEventArgs
        {
            public ConnectionStatusEventArgs(byte address, bool isConnected, bool isSecureSessionEstablished)
            {
                Address = address;
                IsConnected = isConnected;
                IsSecureSessionEstablished = isSecureSessionEstablished;
            }

            public byte Address { get; }

            public bool IsConnected { get; }

            public bool IsSecureSessionEstablished { get; }
        }

        /// <summary>
        /// How a PD turned down a secure channel handshake.
        /// </summary>
        public enum SecureChannelHandshakeFailure
        {
            /// <summary>
            /// The PD replied osdp_NAK to osdp_CHLNG or osdp_SCRYPT.
            /// </summary>
            Nak,

            /// <summary>
            /// The client cryptogram in osdp_CCRYPT doesn't match the key the ACU used.
            /// </summary>
            ClientCryptogramRejected,

            /// <summary>
            /// The SCB key type in osdp_CCRYPT doesn't match the one sent in osdp_CHLNG.
            /// </summary>
            KeyTypeMismatch,

            /// <summary>
            /// The PD reported in osdp_RMAC_I that it didn't accept the server cryptogram, or the initial R-MAC in
            /// it doesn't match the key the ACU used.
            /// </summary>
            ServerCryptogramRejected
        }

        public class SecureChannelHandshakeFailedEventArgs
        {
            public SecureChannelHandshakeFailedEventArgs(byte address, SecureChannelHandshakeFailure failure)
            {
                Address = address;
                Failure = failure;
            }

            public byte Address { get; }

            public SecureChannelHandshakeFailure Failure { get; }
        }
    }
}
