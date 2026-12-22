using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;

[assembly: InternalsVisibleTo("OSDP.Net.Tests")]
namespace OSDP.Net;

internal class DeviceProxy : IComparable<DeviceProxy>
{
    internal const int RetryAmount = 2;
    private const int BusyRetryAmount = 20;

    private readonly bool _useSecureChannel;

    private ConcurrentQueue<QueuedCommand> _commands = new();
    private int _counter = RetryAmount;
    private bool _counterIsBusyRetry;
    private DateTime _lastValidReply = DateTime.MinValue;
    private CommandData _retryCommand;
    private QueuedCommand _interruptedCommand;
    private QueuedCommand _sentCommand;
    private PayloadData _unansweredCommand;
    private byte[] _unansweredFrame;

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
    
    /// <summary>
    /// Whether the PD has given a valid reply past the start of the connection since this proxy was created.
    /// </summary>
    internal bool HasConnected => _lastValidReply != DateTime.MinValue;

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

    /// <summary>
    /// Sends the PD fewer commands while it is not answering them.
    /// </summary>
    internal NoReplyBackoff NoReplyBackoff { get; private set; } = new();

    internal bool IsSendingMultiMessageNoSecureChannel { get; set; }
        
    internal bool IsReceivingMultipartMessage { get; set; }
        
    /// <summary>
    /// Has one or more commands waiting in the queue
    /// </summary>
    internal bool HasQueuedCommand =>
        _interruptedCommand is { IsWithdrawn: false } || _commands.Any(queued => !queued.IsWithdrawn);

    /// <summary>
    /// Takes over the commands waiting to be sent from the proxy that this one replaces when the connection
    /// is reset, so they are sent once the connection is re-established instead of being lost. The queue is
    /// shared rather than copied, so a command queued on the replaced proxy while it is being replaced is
    /// kept too. Call this before the proxy is put on the bus.
    /// </summary>
    /// <param name="replaced">The proxy that this one replaces.</param>
    /// <param name="interruptedCommand">A command that the PD turned down without acting on it as it reset
    /// the connection. It is sent once the connection is re-established, ahead of the queued commands.</param>
    internal void TakeOverCommands(DeviceProxy replaced, CommandData interruptedCommand = null)
    {
        _commands = replaced._commands;
        if (interruptedCommand == null) return;

        // It was taken from the queue, so keep the means of withdrawing it that came with it
        _interruptedCommand = ReferenceEquals(interruptedCommand, replaced._sentCommand?.Command)
            ? replaced._sentCommand
            : new QueuedCommand(interruptedCommand, CancellationToken.None);
    }

    /// <summary>
    /// Keeps on sending fewer commands to a PD that is not answering when the connection is reset, since a
    /// reset does not make it answer again. The backoff is shared rather than copied, so that the outcome of
    /// a command sent through the replaced proxy is kept too. Call this before the proxy is put on the bus.
    /// </summary>
    /// <param name="replaced">The proxy that this one replaces.</param>
    internal void TakeOverNoReplyBackoff(DeviceProxy replaced) => NoReplyBackoff = replaced.NoReplyBackoff;
    
    /// <inheritdoc />
    public int CompareTo(DeviceProxy other)
    {
        if (ReferenceEquals(this, other)) return 0;
        if (ReferenceEquals(null, other)) return 1;
        return Address.CompareTo(other.Address);
    }

    /// <summary>
    /// Whether the last command was sent in an OSDP 3 session and the PD has not answered it. The PD may have
    /// received it and used the next message counter value for a reply that was lost, so until the PD answers
    /// this command, no other can be encrypted without risking that both use the same nonce.
    /// </summary>
    internal bool HasUnansweredCommand => _unansweredCommand != null && MessageSecureChannel.IsSecurityEstablished;

    /// <summary>
    /// Whether the OSDP 3 session has to be started over, because the PD has not answered the last command
    /// and it is not going to be sent again. A poll always can be: the PD is owed one anyway.
    /// </summary>
    internal bool NeedsNewSession => HasUnansweredCommand && _unansweredCommand.Code != (byte)CommandType.Poll &&
                                     (_retryCommand == null || IsWithdrawn(_retryCommand));

    /// <summary>
    /// Builds the frame to send a command in. A command that is <see cref="HasUnansweredCommand">unanswered</see>
    /// is sent again in the same frame, which is also how the PD tells that it is a repeat.
    /// </summary>
    internal byte[] BuildFrame(OutgoingMessage command)
    {
        if (IsRepeatOfUnansweredCommand(command)) return _unansweredFrame;

        _unansweredCommand = null;
        bool isOSDP3Session = MessageSecureChannel.IsOSDP3 && MessageSecureChannel.IsSecurityEstablished;
        var frame = command.BuildMessage(MessageSecureChannel);

        if (isOSDP3Session)
        {
            _unansweredFrame = frame;
            _unansweredCommand = command.PayloadData;
        }

        return frame;
    }

    /// <summary>
    /// Whether this is the <see cref="HasUnansweredCommand">unanswered</see> command being sent again.
    /// </summary>
    internal bool IsRepeatOfUnansweredCommand(OutgoingMessage command) =>
        HasUnansweredCommand && ReferenceEquals(command.PayloadData, _unansweredCommand);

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

            if (!IsWithdrawn(saveCommand))
            {
                return new OutgoingMessage(Address, MessageControl, saveCommand);
            }
        }

        // The bus starts a new session rather than ask for another command after any other than a poll
        if (HasUnansweredCommand)
        {
            return new OutgoingMessage(Address, MessageControl, _unansweredCommand);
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

        // Checked after the secure channel handshake, unlike a retry, so that it is sent in the new session
        var interruptedCommand = _interruptedCommand;
        _interruptedCommand = null;
        if (interruptedCommand is { IsWithdrawn: false })
        {
            _sentCommand = interruptedCommand;
            return new OutgoingMessage(Address, MessageControl, interruptedCommand.Command);
        }

        if (!TryTakeNextQueuedCommand(out var command) && isPolling)
        {
            return new OutgoingMessage(Address, MessageControl, new NoPayloadCommandData(CommandType.Poll));
        }

        return command != null
            ? new OutgoingMessage(Address, MessageControl, command)
            : new OutgoingMessage(Address, MessageControl, new NoPayloadCommandData(CommandType.Poll));
    }

    /// <summary>
    /// Queues a command to send to the PD.
    /// </summary>
    /// <param name="command">The command to send.</param>
    /// <param name="withdrawn">Cancelled when the caller waiting for the reply gives up on it. The command is
    /// then not sent if it has not been yet, nor resent.</param>
    internal void SendCommand(CommandData command, CancellationToken withdrawn = default)
    {
        _commands.Enqueue(new QueuedCommand(command, withdrawn));
    }

    private bool TryTakeNextQueuedCommand(out CommandData command)
    {
        while (_commands.TryDequeue(out var queued))
        {
            if (queued.IsWithdrawn) continue;

            _sentCommand = queued;
            command = queued.Command;
            return true;
        }

        command = null;
        return false;
    }

    /// <summary>
    /// Whether the caller waiting for the reply to a command taken from the queue has given up on it.
    /// </summary>
    private bool IsWithdrawn(CommandData command) =>
        _sentCommand is { IsWithdrawn: true } && ReferenceEquals(command, _sentCommand.Command);

    /// <summary>
    /// Store command for retry
    /// </summary>
    /// <param name="command"></param>
    /// <param name="isBusyRetry">True if the PD answered osdp_BUSY. It has decrypted the command by then, so in
    /// an OSDP 3 session its message counter has moved on and the command has to be encrypted again.</param>
    /// <returns>True if the command will be resent, false once its retries are used up</returns>
    internal bool RetryCommand(CommandData command, bool isBusyRetry = false)
    {
        if (isBusyRetry) _unansweredCommand = null;

        if (_counterIsBusyRetry != isBusyRetry)
        {
            _counter = isBusyRetry ? BusyRetryAmount : RetryAmount;
            _counterIsBusyRetry = isBusyRetry;
        }

        if (_counter-- > 0)
        {
            _retryCommand = command;
            return true;
        }

        _retryCommand = null;
        _counter = isBusyRetry ? BusyRetryAmount : RetryAmount;
        return false;
    }

    internal void ValidReplyHasBeenReceived(byte sequence)
    {
        _unansweredCommand = null;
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

    /// <summary>
    /// A command waiting to be sent, and the token that withdraws it when the caller waiting for its reply
    /// gives up on it.
    /// </summary>
    private sealed class QueuedCommand(CommandData command, CancellationToken withdrawn)
    {
        public CommandData Command { get; } = command;

        public bool IsWithdrawn => withdrawn.IsCancellationRequested;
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
