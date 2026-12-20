using System;
using System.Linq;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;

namespace OSDP.Net.Tests.Messages;

/// <summary>
/// Tests that an incoming frame's check characters are verified before its MAC, and both before its
/// payload is decrypted, and that a damaged frame is still parsed instead of throwing.
/// </summary>
[TestFixture]
[Category("Unit")]
internal class IncomingMessageIntegrityTest
{
    private const byte Address = 0x01;
    private const byte Sequence = 2;
    private const int SecurityBlockLengthIndex = 5;

    private static readonly byte[] Mac = [0xAA, 0xBB, 0xCC, 0xDD];

    /// <summary>
    /// An osdp_LED sent in a secure channel session (SCS_17), with a security block, a 16-byte encrypted
    /// payload, a MAC and a CRC.
    /// </summary>
    private static byte[] BuildSecureCommand()
    {
        byte[] frame =
        [
            Message.StartOfMessage, Address, 0x00, 0x00, 0x0C | Sequence,
            0x02, (byte)SecurityBlockType.CommandMessageWithDataSecurity,
            (byte)CommandType.LEDControl,
            .. Enumerable.Repeat((byte)0x11, 16),
            .. Mac,
            0x00, 0x00
        ];
        frame[2] = (byte)frame.Length;
        Message.AddCrc(frame);
        return frame;
    }

    [Test]
    public void SecureCommand_IsMacCheckedAndDecrypted()
    {
        var channel = new RecordingChannel(Mac);

        var message = new IncomingMessage(BuildSecureCommand(), channel);

        Assert.That(message.IsDataCorrect, Is.True);
        Assert.That(message.IsValidMac, Is.True);
        Assert.That(message.IsPayloadDecrypted, Is.True);
        Assert.That(message.Payload, Is.EqualTo(RecordingChannel.Plaintext));
    }

    [Test]
    public void SecureCommandWithBadCrc_IsNeitherMacCheckedNorDecrypted()
    {
        var channel = new RecordingChannel(Mac);
        var frame = BuildSecureCommand();
        frame[^1] ^= 0x01;

        var message = new IncomingMessage(frame, channel);

        Assert.That(message.IsDataCorrect, Is.False);
        Assert.That(message.IsValidMac, Is.False);
        Assert.That(message.IsPayloadDecrypted, Is.False);
        Assert.That(channel.MacsGenerated, Is.Zero, "A MAC over a corrupt frame advances the MAC chain");
        Assert.That(channel.PayloadsDecoded, Is.Zero);
    }

    [Test]
    public void SecureCommandWithWrongMac_IsNotDecrypted()
    {
        var channel = new RecordingChannel([0x01, 0x02, 0x03, 0x04]);

        var message = new IncomingMessage(BuildSecureCommand(), channel);

        Assert.That(message.IsDataCorrect, Is.True);
        Assert.That(message.IsValidMac, Is.False);
        Assert.That(message.IsPayloadDecrypted, Is.False);
        Assert.That(channel.PayloadsDecoded, Is.Zero);
    }

    [Test]
    public void CommandWithCorruptSecurityBlockLength_IsParsedWithoutThrowing()
    {
        var channel = new RecordingChannel(Mac);
        var frame = BuildSecureCommand();
        frame[SecurityBlockLengthIndex] = 0xF0;
        Assume.That(IncomingMessage.IsCheckCharacterCorrect(frame), Is.False);

        IncomingMessage message = null;
        Assert.That(() => message = new IncomingMessage(frame, channel), Throws.Nothing);

        Assert.That(message.IsDataCorrect, Is.False);
        Assert.That(message.Address, Is.EqualTo(Address));
        Assert.That(message.Sequence, Is.EqualTo(Sequence));
        Assert.That(message.IsUsingCrc, Is.True);
        Assert.That(message.Payload, Is.Empty);
        Assert.That(message.IsPayloadDecrypted, Is.False);
        Assert.That(message.IsValidMac, Is.False);
    }

    [Test]
    public void FrameTooShortForItsFields_IsParsedWithoutThrowing()
    {
        // SOM, ADDR, LEN, CTRL with every flag set, and nothing after it
        byte[] frame = [Message.StartOfMessage, Address, 0x05, 0x00, 0x0F];

        IncomingMessage message = null;
        Assert.That(() => message = new IncomingMessage(frame, new RecordingChannel(Mac)), Throws.Nothing);

        Assert.That(message.IsDataCorrect, Is.False);
        Assert.That(message.Payload, Is.Empty);
    }

    /// <summary>
    /// An established secure channel that records the MACs it generates and the payloads it decrypts.
    /// </summary>
    private sealed class RecordingChannel(byte[] mac) : IMessageSecureChannel
    {
        public static readonly byte[] Plaintext = [0x01, 0x02];

        public int MacsGenerated { get; private set; }

        public int PayloadsDecoded { get; private set; }

        public bool IsSecurityEstablished => true;

        public bool IsInitialized => true;

        public byte[] ServerRandomNumber => [];

        public byte[] ServerCryptogram => [];

        public bool IsUsingDefaultKey => false;

        public bool IsOSDP3 => false;

        public int AuthenticationTagSize => 4;

        public ReadOnlySpan<byte> GenerateMac(ReadOnlySpan<byte> message, bool isIncoming)
        {
            MacsGenerated++;
            return mac.Concat(new byte[12]).ToArray();
        }

        public byte[] DecodePayload(byte[] payload)
        {
            PayloadsDecoded++;
            var padded = new byte[payload.Length];
            Plaintext.CopyTo(padded, 0);
            padded[Plaintext.Length] = Message.FirstPaddingByte;
            return padded;
        }

        public void EncodePayload(byte[] payload, Span<byte> destination) => throw new NotSupportedException();

        public void InitializeACU(byte[] clientRandomNumber, byte[] clientCryptogram) =>
            throw new NotSupportedException();

        public void ResetSecureChannelSession() => throw new NotSupportedException();

        public void Establish(byte[] rmac) => throw new NotSupportedException();

        public void Establish() => throw new NotSupportedException();

        public ReadOnlySpan<byte> PadTheData(ReadOnlySpan<byte> payload) => throw new NotSupportedException();
    }
}
