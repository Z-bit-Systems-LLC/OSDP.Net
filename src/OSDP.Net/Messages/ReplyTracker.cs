using System;
using System.Threading;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model.CommandData;

namespace OSDP.Net.Messages;

internal class ReplyTracker
{
    private readonly OutgoingMessage _issuingCommand;
    private readonly DeviceProxy _device;
    private int _claimed;

    public ReplyTracker(Guid connectionId, IncomingMessage replyMessage, OutgoingMessage issuingCommand,
        DeviceProxy device)
    {
        ConnectionId = connectionId;
        ReplyMessage = replyMessage;
        _issuingCommand = issuingCommand;
        _device = device;
    }

    public IncomingMessage ReplyMessage { get; }

    public Guid ConnectionId { get; }

    /// <summary>
    /// The command that this is the reply to.
    /// </summary>
    internal OutgoingMessage IssuingCommand => _issuingCommand;

    /// <summary>
    /// Indicates whether the reply received is valid based on the originating command's address
    /// and the correctness of the reply's data.
    /// </summary>
    /// <returns>
    /// True if the reply is valid; otherwise, false.
    /// </returns>
    public bool IsValidReply => ReplyMessage.Address == _issuingCommand.Address && ReplyMessage.IsDataCorrect;

    /// <summary>
    /// Determines if this is the reply to the given command sent to the given address. The command must be
    /// the same object, not just one of the same type, so that a reply goes to the call that sent its command
    /// even while other commands of that type are waiting for replies. A retry, or a resend after the
    /// connection is reset, sends the same object again.
    /// </summary>
    /// <param name="address">The device address the command was sent to.</param>
    /// <param name="command">The command that was sent.</param>
    /// <returns>True if this reply answers that command; otherwise false.</returns>
    public bool IsReplyTo(byte address, CommandData command) =>
        address == _issuingCommand.Address && ReferenceEquals(command, _issuingCommand.PayloadData);

    /// <summary>
    /// Claims this reply for one caller. A command object sent twice before its first reply arrives gets two
    /// replies, and each must go to a different call.
    /// </summary>
    /// <returns>True for the first caller to claim the reply; otherwise false.</returns>
    internal bool TryClaim() => Interlocked.Exchange(ref _claimed, 1) == 0;

    /// <summary>
    /// Indicates whether the issuing command was a step of the secure channel handshake (osdp_CHLNG or osdp_SCRYPT).
    /// </summary>
    public bool IsReplyToSecureChannelHandshake =>
        _issuingCommand.Code is (byte)CommandType.SessionChallenge or (byte)CommandType.ServerCryptogram;

    /// <summary>
    /// Whether the type of this reply fits the step of the secure channel handshake that the ACU is at. Only
    /// osdp_CCRYPT answers osdp_CHLNG, and only osdp_RMAC_I answers osdp_SCRYPT, apart from osdp_NAK and
    /// osdp_BUSY. Neither answers any other command (OSDP v2.2.2 Annex D.1.3).
    /// </summary>
    internal bool FitsSecureChannelHandshake
    {
        get
        {
            var replyType = (ReplyType)ReplyMessage.Type;
            return (CommandType)_issuingCommand.Code switch
            {
                CommandType.SessionChallenge =>
                    replyType is ReplyType.CrypticData or ReplyType.Nak or ReplyType.Busy,
                CommandType.ServerCryptogram =>
                    replyType is ReplyType.InitialRMac or ReplyType.Nak or ReplyType.Busy,
                _ => replyType is not (ReplyType.CrypticData or ReplyType.InitialRMac)
            };
        }
    }

    internal bool ValidateSecureChannelEstablishment()
    {
        if (!ReplyMessage.SecureCryptogramHasBeenAccepted())
        {
            return false;
        }

        // Anyone on the line can send an osdp_RMAC_I. Without the right value, the PD has not shown that it has
        // the key, and the session would not work.
        if (_device.MessageSecureChannel is ACUMessageSecureChannel channel &&
            !channel.IsExpectedInitialRMac(ReplyMessage.Payload))
        {
            return false;
        }

        _device.MessageSecureChannel.Establish(ReplyMessage.Payload);

        return true;
    }
}