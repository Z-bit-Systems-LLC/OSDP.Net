using System;
using System.Linq;
using NUnit.Framework;
using OSDP.Net.Pairing;

namespace OSDP.Net.Tests.Pairing;

[TestFixture]
[Category("Unit")]
public class PairingMessagesTest
{
    private static readonly byte[] NonceA = Enumerable.Repeat((byte)0xA1, 32).ToArray();
    private static readonly byte[] NonceP = Enumerable.Repeat((byte)0xB2, 32).ToArray();
    private static readonly byte[] PublicKey = Enumerable.Repeat((byte)0xC3, 1184).ToArray();
    private static readonly byte[] Ciphertext = Enumerable.Repeat((byte)0xD4, 1088).ToArray();
    private static readonly byte[] Credential = Enumerable.Repeat((byte)0xE5, 300).ToArray();
    private static readonly byte[] Signature = Enumerable.Repeat((byte)0xF6, 2420).ToArray();
    private static readonly byte[] Mac = Enumerable.Repeat((byte)0x07, 32).ToArray();

    [Test]
    public void Message1_RoundTrips()
    {
        var wire = PairingMessages.EncodeMessage1(NonceA, PublicKey, PairingMessages.CredentialTypeThumbprint,
            Credential);

        var message = PairingMessages.ParseMessage1(wire);

        Assert.Multiple(() =>
        {
            Assert.That(wire[0], Is.EqualTo(PairingMessages.TypeMessage1));
            Assert.That(message.Version, Is.EqualTo(PairingMessages.ProtocolVersion));
            Assert.That(message.Suite, Is.EqualTo(PairingMessages.CipherSuite));
            Assert.That(message.NonceA, Is.EqualTo(NonceA));
            Assert.That(message.EphemeralPublicKey, Is.EqualTo(PublicKey));
            Assert.That(message.CredentialType, Is.EqualTo(PairingMessages.CredentialTypeThumbprint));
            Assert.That(message.Credential, Is.EqualTo(Credential));
            Assert.That(message.WireBytes, Is.SameAs(wire));
        });
    }

    [Test]
    public void Message2_RoundTrips()
    {
        var core = PairingMessages.EncodeMessage2Core(NonceP, Ciphertext, PairingMessages.CredentialTypeCertificate,
            Credential);
        var wire = PairingMessages.EncodeMessage2(core, Signature, Mac);

        var message = PairingMessages.ParseMessage2(wire);

        Assert.Multiple(() =>
        {
            Assert.That(wire[0], Is.EqualTo(PairingMessages.TypeMessage2));
            Assert.That(message.CoreBytes, Is.EqualTo(core));
            Assert.That(message.NonceP, Is.EqualTo(NonceP));
            Assert.That(message.Ciphertext, Is.EqualTo(Ciphertext));
            Assert.That(message.CredentialType, Is.EqualTo(PairingMessages.CredentialTypeCertificate));
            Assert.That(message.Credential, Is.EqualTo(Credential));
            Assert.That(message.SignatureP, Is.EqualTo(Signature));
            Assert.That(message.MacP, Is.EqualTo(Mac));
        });
    }

    [Test]
    public void Message3_RoundTrips()
    {
        var message = PairingMessages.ParseMessage3(PairingMessages.EncodeMessage3(Signature, Mac));

        Assert.Multiple(() =>
        {
            Assert.That(message.SignatureA, Is.EqualTo(Signature));
            Assert.That(message.MacA, Is.EqualTo(Mac));
        });
    }

    [Test]
    public void Result_RoundTrips()
    {
        var message = PairingMessages.ParseResult(PairingMessages.EncodeResult(PairingStatus.PolicyRejected, null));

        Assert.Multiple(() =>
        {
            Assert.That(message.Status, Is.EqualTo(PairingStatus.PolicyRejected));
            Assert.That(message.Mac, Is.Empty);
        });
    }

    [Test]
    public void ParseMessage1_VersionBeyondInt32_Throws()
    {
        // Version 2^32 + 1 used to truncate to 1 and pass the version check.
        var wire = Convert.FromHexString("01" + "86" + "1B0000000100000001" + "01" + "41AA" + "41BB" + "00" + "41CC");

        Assert.Throws<FormatException>(() => PairingMessages.ParseMessage1(wire));
    }

    [Test]
    public void ParseMessage1_TrailingByte_Throws()
    {
        var wire = PairingMessages.EncodeMessage1(NonceA, PublicKey, PairingMessages.CredentialTypeCertificate,
            Credential);

        Assert.Throws<FormatException>(() => PairingMessages.ParseMessage1(Append(wire, 0x00)));
    }

    [Test]
    public void ParseMessage2_CoreWithTrailingByte_Throws()
    {
        var core = PairingMessages.EncodeMessage2Core(NonceP, Ciphertext, PairingMessages.CredentialTypeCertificate,
            Credential);
        var wire = PairingMessages.EncodeMessage2(Append(core, 0x00), Signature, Mac);

        Assert.Throws<FormatException>(() => PairingMessages.ParseMessage2(wire));
    }

    [Test]
    public void ParseMessage3_WrongMessageType_Throws()
    {
        var wire = PairingMessages.EncodeMessage3(Signature, Mac);
        wire[0] = PairingMessages.TypeMessage2;

        Assert.Throws<FormatException>(() => PairingMessages.ParseMessage3(wire));
    }

    [Test]
    public void ParseResult_StatusBeyondByte_Throws()
    {
        // Status 0x100 used to truncate to 0x00 (Success).
        var wire = Convert.FromHexString("04" + "82" + "190100" + "40");

        Assert.Throws<FormatException>(() => PairingMessages.ParseResult(wire));
    }

    private static byte[] Append(byte[] data, byte value) => [.. data, value];
}
