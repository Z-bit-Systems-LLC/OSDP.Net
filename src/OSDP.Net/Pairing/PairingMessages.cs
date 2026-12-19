using System;

namespace OSDP.Net.Pairing;

/// <summary>
/// Deterministic CBOR encode/parse for the four pairing messages. Each message is a one-byte
/// type tag followed by a canonical CBOR body. Credential presentation is either a full
/// certificate (<see cref="CredentialTypeCertificate"/>) or a thumbprint reference
/// (<see cref="CredentialTypeThumbprint"/>).
/// </summary>
/// <remarks>
/// Parsing accepts only canonical CBOR with nothing after the body; any deviation throws
/// <see cref="FormatException"/>.
/// </remarks>
internal static class PairingMessages
{
    internal const byte TypeMessage1 = 0x01;
    internal const byte TypeMessage2 = 0x02;
    internal const byte TypeMessage3 = 0x03;
    internal const byte TypeResult = 0x04;

    internal const int CredentialTypeCertificate = 0;
    internal const int CredentialTypeThumbprint = 1;

    internal const int ProtocolVersion = 1;
    internal const int CipherSuite = 1;

    internal sealed class Message1
    {
        internal int Version { get; init; }
        internal int Suite { get; init; }
        internal byte[] NonceA { get; init; }
        internal byte[] EphemeralPublicKey { get; init; }
        internal int CredentialType { get; init; }
        internal byte[] Credential { get; init; }
        internal byte[] WireBytes { get; init; }
    }

    internal sealed class Message2
    {
        internal byte[] CoreBytes { get; init; }
        internal byte[] NonceP { get; init; }
        internal byte[] Ciphertext { get; init; }
        internal int CredentialType { get; init; }
        internal byte[] Credential { get; init; }
        internal byte[] SignatureP { get; init; }
        internal byte[] MacP { get; init; }
    }

    internal sealed class Message3
    {
        internal byte[] SignatureA { get; init; }
        internal byte[] MacA { get; init; }
    }

    internal sealed class ResultMessage
    {
        internal PairingStatus Status { get; init; }
        internal byte[] Mac { get; init; }
    }

    internal static byte[] EncodeMessage1(byte[] nonceA, byte[] ephemeralPublicKey, int credentialType,
        byte[] credential)
    {
        var writer = PairingCbor.CreateWriter();
        writer.WriteStartArray(6);
        writer.WriteUInt32(ProtocolVersion);
        writer.WriteUInt32(CipherSuite);
        writer.WriteByteString(nonceA);
        writer.WriteByteString(ephemeralPublicKey);
        writer.WriteUInt32(checked((uint)credentialType));
        writer.WriteByteString(credential);
        writer.WriteEndArray();
        return Prefix(TypeMessage1, writer.Encode());
    }

    internal static Message1 ParseMessage1(byte[] wire) =>
        PairingCbor.Decode(Body(wire, TypeMessage1), reader =>
        {
            reader.ReadArrayStart(6, "Pairing message 1");
            var message = new Message1
            {
                Version = reader.ReadNonNegativeInt32(),
                Suite = reader.ReadNonNegativeInt32(),
                NonceA = reader.ReadByteString(),
                EphemeralPublicKey = reader.ReadByteString(),
                CredentialType = reader.ReadNonNegativeInt32(),
                Credential = reader.ReadByteString(),
                WireBytes = wire
            };
            reader.ReadEndArray();
            return message;
        });

    internal static byte[] EncodeMessage2Core(byte[] nonceP, byte[] ciphertext, int credentialType, byte[] credential)
    {
        var writer = PairingCbor.CreateWriter();
        writer.WriteStartArray(4);
        writer.WriteByteString(nonceP);
        writer.WriteByteString(ciphertext);
        writer.WriteUInt32(checked((uint)credentialType));
        writer.WriteByteString(credential);
        writer.WriteEndArray();
        return writer.Encode();
    }

    internal static byte[] EncodeMessage2(byte[] coreBytes, byte[] signatureP, byte[] macP)
    {
        var writer = PairingCbor.CreateWriter();
        writer.WriteStartArray(3);
        writer.WriteByteString(coreBytes);
        writer.WriteByteString(signatureP);
        writer.WriteByteString(macP);
        writer.WriteEndArray();
        return Prefix(TypeMessage2, writer.Encode());
    }

    internal static Message2 ParseMessage2(byte[] wire)
    {
        var (coreBytes, signatureP, macP) = PairingCbor.Decode(Body(wire, TypeMessage2), reader =>
        {
            reader.ReadArrayStart(3, "Pairing message 2");
            var core = reader.ReadByteString();
            var signature = reader.ReadByteString();
            var mac = reader.ReadByteString();
            reader.ReadEndArray();
            return (core, signature, mac);
        });

        return PairingCbor.Decode(coreBytes, reader =>
        {
            reader.ReadArrayStart(4, "Pairing message 2 core");
            var message = new Message2
            {
                CoreBytes = coreBytes,
                NonceP = reader.ReadByteString(),
                Ciphertext = reader.ReadByteString(),
                CredentialType = reader.ReadNonNegativeInt32(),
                Credential = reader.ReadByteString(),
                SignatureP = signatureP,
                MacP = macP
            };
            reader.ReadEndArray();
            return message;
        });
    }

    internal static byte[] EncodeMessage3(byte[] signatureA, byte[] macA)
    {
        var writer = PairingCbor.CreateWriter();
        writer.WriteStartArray(2);
        writer.WriteByteString(signatureA);
        writer.WriteByteString(macA);
        writer.WriteEndArray();
        return Prefix(TypeMessage3, writer.Encode());
    }

    internal static Message3 ParseMessage3(byte[] wire) =>
        PairingCbor.Decode(Body(wire, TypeMessage3), reader =>
        {
            reader.ReadArrayStart(2, "Pairing message 3");
            var message = new Message3
            {
                SignatureA = reader.ReadByteString(),
                MacA = reader.ReadByteString()
            };
            reader.ReadEndArray();
            return message;
        });

    internal static byte[] EncodeResult(PairingStatus status, byte[] mac)
    {
        var writer = PairingCbor.CreateWriter();
        writer.WriteStartArray(2);
        writer.WriteUInt32((byte)status);
        writer.WriteByteString(mac ?? Array.Empty<byte>());
        writer.WriteEndArray();
        return Prefix(TypeResult, writer.Encode());
    }

    internal static ResultMessage ParseResult(byte[] wire) =>
        PairingCbor.Decode(Body(wire, TypeResult), reader =>
        {
            reader.ReadArrayStart(2, "Pairing result");
            var message = new ResultMessage
            {
                Status = (PairingStatus)checked((byte)reader.ReadUInt32()),
                Mac = reader.ReadByteString()
            };
            reader.ReadEndArray();
            return message;
        });

    private static byte[] Prefix(byte type, byte[] body)
    {
        var wire = new byte[body.Length + 1];
        wire[0] = type;
        Buffer.BlockCopy(body, 0, wire, 1, body.Length);
        return wire;
    }

    private static ReadOnlyMemory<byte> Body(byte[] wire, byte expectedType)
    {
        if (wire == null || wire.Length < 1 || wire[0] != expectedType)
        {
            throw new FormatException($"Expected pairing message type 0x{expectedType:X2}.");
        }

        return new ReadOnlyMemory<byte>(wire, 1, wire.Length - 1);
    }
}
