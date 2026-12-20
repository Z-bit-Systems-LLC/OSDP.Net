using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model.CommandData;

[assembly: InternalsVisibleTo("OSDP.Net.Tests")]
namespace OSDP.Net;

internal class DeviceProxy : IComparable<DeviceProxy>
{
    private const int RetryAmount = 2;
    private const int BusyRetryAmount = 20;

    private readonly ConcurrentQueue<CommandData> _commands = new();
    private readonly bool _useSecureChannel;

    private int _counter = RetryAmount;
    private bool _counterIsBusyRetry;
    private DateTime _lastValidReply = DateTime.MinValue;
    private CommandData _retryCommand;

    /// <summary>
    /// Represents a device with a specific address.
    /// </summary>
    /// <param name="address">The address of the device.</param>
    /// <param name="useCrc">Specifies whether to use CRC (Cyclic Redundancy Check) for message validation.</param>
    /// <param name="useSecureChannel">Specifies whether to use a secure channel for communication.</param>
    /// <param name="secureChannelKey">The key used for securing the communication channel.</param>
    /// <param name="secureChannelVersion">The secure channel version (OSDP2 or OSDP3).</param>
    public DeviceProxy(byte address, bool useCrc, bool useSecureChannel, byte[] secureChannelKey = null,
        SecureChannelVersion secureChannelVersion = SecureChannelVersion.OSDP2)
    {
        _useSecureChannel = useSecureChannel;
        SecureChannelVersion = secureChannelVersion;

        Address = address;
        MessageControl = new Control(0, useCrc, useSecureChannel);

        if (UseSecureChannel)
        {
            if (secureChannelVersion == SecureChannelVersion.OSDP3)
            {
                SecureChannelKey = secureChannelKey ?? throw new ArgumentNullException(nameof(secureChannelKey),
                    "OSDP 3 requires an explicit 32-byte secure channel key.");
                if (SecureChannelKey.Length != 32)
                {
                    throw new ArgumentException("OSDP 3 requires a 32-byte secure channel key.", nameof(secureChannelKey));
                }

                IsDefaultKey = false; // OSDP 3 has no default key concept
                MessageSecureChannel = new OSDP3ACUMessageSecureChannel(new OSDP3SecurityContext(SecureChannelKey));
            }
            else
            {
                SecureChannelKey = secureChannelKey ?? SecurityContext.DefaultKey;
                IsDefaultKey = SecurityContext.DefaultKey.SequenceEqual(SecureChannelKey);
                MessageSecureChannel = new ACUMessageSecureChannel(new SecurityContext(SecureChannelKey));
            }
        }
        else
        {
            MessageSecureChannel = new ACUMessageSecureChannel(new SecurityContext());
        }
    }

    internal byte[] SecureChannelKey { get; }

    internal SecureChannelVersion SecureChannelVersion { get; }

    private bool IsDefaultKey { get; }

    public byte Address { get; }

    internal Control MessageControl { get; }

    public bool UseSecureChannel => !IsSendingMultiMessageNoSecureChannel && _useSecureChannel;

    public bool IsSecurityEstablished => !IsSendingMultiMessageNoSecureChannel && MessageControl.HasSecurityControlBlock && MessageSecureChannel.IsSecurityEstablished;

    public bool IsConnected => _lastValidReply + ConnectionTiming.OfflineThreshold >= DateTime.UtcNow &&
                               (IsSendingMultiMessageNoSecureChannel || !MessageControl.HasSecurityControlBlock || IsSecurityEstablished);
    
    public IMessageSecureChannel MessageSecureChannel { get; }

    internal bool IsSendingMultipartMessage { get; set; }

    internal DateTime RequestDelay { get; set; }

    /// <summary>
    /// While this deadline is in the future, the bus skips the one-second offline back-off that
    /// normally throttles polling to a device that is not yet connected. It lets a device we already
    /// know is present (for example, immediately after asymmetric pairing) run its secure channel
    /// handshake at full poll speed instead of one round-trip per second. It is time-bounded so the
    /// normal back-off resumes automatically, and defaults to <see cref="DateTime.MinValue"/> so a
    /// device added the usual way behaves exactly as before.
    /// </summary>
    internal DateTime SkipConnectBackoffUntil { get; set; } = DateTime.MinValue;

    internal bool IsSendingMultiMessageNoSecureChannel { get; set; }
        
    internal bool IsReceivingMultipartMessage { get; set; }
        
    /// <summary>
    /// Has one or more commands waiting in the queue
    /// </summary>
    internal bool HasQueuedCommand => _commands.Any();
    
    /// <inheritdoc />
    public int CompareTo(DeviceProxy other)
    {
        if (ReferenceEquals(this, other)) return 0;
        if (ReferenceEquals(null, other)) return 1;
        return Address.CompareTo(other.Address);
    }

    /// <summary>
    /// Get the next command in the queue, setup security, or send a poll command
    /// </summary>
    /// <param name="isPolling">If false, only send commands in the queue</param>
    /// <returns>The next command always if polling, could be null if not polling</returns>
    internal virtual OutgoingMessage GetNextCommandData(bool isPolling)
    {
        if (_retryCommand != null)
        {
            var saveCommand = _retryCommand;
            _retryCommand = null;
            return new OutgoingMessage(Address, MessageControl, saveCommand);
        }

        if (isPolling)
        {
            // Don't send clear text polling if using secure channel
            if (MessageControl.Sequence == 0 && !UseSecureChannel)
            {
                return new OutgoingMessage(Address, MessageControl, new NoPayloadCommandData(CommandType.Poll));
            }

            if (UseSecureChannel && !MessageSecureChannel.IsInitialized)
            {
                var secInit = SecureChannelVersion == SecureChannelVersion.OSDP3
                    ? new SecurityInitialization(MessageSecureChannel.ServerRandomNumber, SecureChannelVersion.OSDP3)
                    : new SecurityInitialization(MessageSecureChannel.ServerRandomNumber, IsDefaultKey);
                return new OutgoingMessage(Address, MessageControl, secInit);
            }

            if (UseSecureChannel && !MessageSecureChannel.IsSecurityEstablished)
            {
                var scrypt = SecureChannelVersion == SecureChannelVersion.OSDP3
                    ? new ServerCryptogramData(MessageSecureChannel.ServerCryptogram, SecureChannelVersion.OSDP3)
                    : new ServerCryptogramData(MessageSecureChannel.ServerCryptogram, IsDefaultKey);
                return new OutgoingMessage(Address, MessageControl, scrypt);
            }
        }

        if (!_commands.TryDequeue(out var command) && isPolling)
        {
            return new OutgoingMessage(Address, MessageControl, new NoPayloadCommandData(CommandType.Poll));
        }

        return command != null
            ? new OutgoingMessage(Address, MessageControl, command)
            : new OutgoingMessage(Address, MessageControl, new NoPayloadCommandData(CommandType.Poll));
    }

    internal void SendCommand(CommandData command)
    {
        _commands.Enqueue(command);
    }

    /// <summary>
    /// Store command for retry
    /// </summary>
    /// <param name="command"></param>
    /// <param name="isBusyRetry"></param>
    internal void RetryCommand(CommandData command, bool isBusyRetry = false)
    {
        if (_counterIsBusyRetry != isBusyRetry)
        {
            _counter = isBusyRetry ? BusyRetryAmount : RetryAmount;
            _counterIsBusyRetry = isBusyRetry;
        }

        if (_counter-- > 0)
        {
            _retryCommand = command;
        }
        else
        {
            _retryCommand = null;
            _counter = isBusyRetry ? BusyRetryAmount : RetryAmount;
        }
    }

    internal void ValidReplyHasBeenReceived(byte sequence)
    {
        MessageControl.IncrementSequence(sequence);
            
        // It's valid once sequences are above zero
        if (sequence > 0) _lastValidReply = DateTime.UtcNow;
            
        // Reset retry counter
        _counter = RetryAmount;
        _counterIsBusyRetry = false;
    }

    internal void InitializeSecureChannel(byte[] payload, byte[] secureBlockData)
    {
        try
        {
            ProcessChallengeResponse(payload, secureBlockData);
        }
        catch
        {
            // Start the next handshake with a new RND.A. For OSDP 2 the session keys are derived only
            // from the SCBK and RND.A (OSDP v2.2.2 Annex D.3), so retrying with the same RND.A repeats them.
            ResetSecureChannelSession();
            throw;
        }
    }

    private void ProcessChallengeResponse(byte[] payload, byte[] secureBlockData)
    {
        if (SecureChannelVersion == SecureChannelVersion.OSDP3)
        {
            // OSDP 3 payload: cUID[8] + RndB[16] + cryptogram[32] = 56 bytes
            if (payload == null || payload.Length < 56)
            {
                throw new InvalidPayloadException(
                    $"OSDP 3 osdp_CCRYPT payload must be 56 bytes, received {payload?.Length ?? 0}");
            }

            var cUID = payload.Take(8).ToArray();
            var clientRnd = payload.Skip(8).Take(16).ToArray();
            var clientCryptogram = payload.Skip(24).Take(32).ToArray();
            ((OSDP3MessageSecureChannel)MessageSecureChannel).InitializeACU(clientRnd, clientCryptogram, cUID);
            return;
        }

        // OSDP 2 payload: cUID[8] + clientRnd[8] + clientCryptogram[16] = 32 bytes
        if (payload == null || payload.Length < 32)
        {
            throw new InvalidPayloadException(
                $"osdp_CCRYPT payload must be 32 bytes, received {payload?.Length ?? 0}");
        }

        // Validate SCB key type: secureBlockData[0] indicates SCBK-D (0x00) or SCBK (0x01)
        // This must match the key type the ACU sent in osdp_CHLNG
        if (secureBlockData == null || secureBlockData.Length == 0)
        {
            throw new InvalidPayloadException(
                "osdp_CCRYPT response missing security control block data for key type validation");
        }

        bool pdClaimsDefaultKey = secureBlockData[0] == 0x00;
        if (IsDefaultKey != pdClaimsDefaultKey)
        {
            throw new SecureChannelKeyTypeMismatchException(IsDefaultKey, pdClaimsDefaultKey);
        }

        MessageSecureChannel.InitializeACU(payload.Skip(8).Take(8).ToArray(),
            payload.Skip(16).Take(16).ToArray());
    }
    
    internal void ResetSecureChannelSession()
    {
        MessageSecureChannel.ResetSecureChannelSession();
    }

    internal ReadOnlySpan<byte> GenerateMac(ReadOnlySpan<byte> message, bool isIncoming)
    {
        return MessageSecureChannel.GenerateMac(message, isIncoming);
    }
}

internal interface IDeviceProxyFactory
{
    DeviceProxy Create(byte address, bool useCrc, bool useSecureChannel, byte[] secureChannelKey = null,
        SecureChannelVersion secureChannelVersion = SecureChannelVersion.OSDP2);
}

internal class DeviceProxyFactory : IDeviceProxyFactory
{
    public DeviceProxy Create(
        byte address, bool useCrc, bool useSecureChannel, byte[] secureChannelKey = null,
        SecureChannelVersion secureChannelVersion = SecureChannelVersion.OSDP2)
        => new DeviceProxy(address, useCrc, useSecureChannel, secureChannelKey, secureChannelVersion);
}
