using System;
using NUnit.Framework;
using OSDP.Net.Pairing;

namespace OSDP.Net.Tests.Pairing;

[TestFixture]
[Category("Unit")]
public class PairingCborTest
{
    [TestCase(0UL, "00")]
    [TestCase(23UL, "17")]
    [TestCase(24UL, "1818")]
    [TestCase(255UL, "18FF")]
    [TestCase(256UL, "190100")]
    [TestCase(65535UL, "19FFFF")]
    [TestCase(65536UL, "1A00010000")]
    [TestCase(4294967296UL, "1B0000000100000000")]
    public void Writer_UsesShortestIntegerEncoding(ulong value, string expectedHex)
    {
        var writer = PairingCbor.CreateWriter();
        writer.WriteUInt64(value);

        Assert.That(writer.Encode(), Is.EqualTo(Convert.FromHexString(expectedHex)));
    }

    [Test]
    public void Writer_EncodesStringsWithLengthPrefix()
    {
        var writer = PairingCbor.CreateWriter();
        writer.WriteStartArray(2);
        writer.WriteTextString("ACME");
        writer.WriteByteString(Convert.FromHexString("DEADBEEF"));
        writer.WriteEndArray();

        Assert.That(writer.Encode(), Is.EqualTo(Convert.FromHexString("826441434D4544DEADBEEF")));
    }

    [Test]
    public void Decode_RoundTripsArrayOfMixedTypes()
    {
        var serial = Convert.FromHexString("0102030405060708");
        var writer = PairingCbor.CreateWriter();
        writer.WriteStartArray(4);
        writer.WriteUInt32(1);
        writer.WriteByteString(serial);
        writer.WriteTextString("issuer");
        writer.WriteUInt64(1_700_000_000);
        writer.WriteEndArray();

        var (version, decodedSerial, issuer, timestamp) = PairingCbor.Decode(writer.Encode(), reader =>
        {
            reader.ReadArrayStart(4, "Test structure");
            var result = (reader.ReadNonNegativeInt32(), reader.ReadByteString(), reader.ReadTextString(),
                reader.ReadNonNegativeInt64());
            reader.ReadEndArray();
            return result;
        });

        Assert.Multiple(() =>
        {
            Assert.That(version, Is.EqualTo(1));
            Assert.That(decodedSerial, Is.EqualTo(serial));
            Assert.That(issuer, Is.EqualTo("issuer"));
            Assert.That(timestamp, Is.EqualTo(1_700_000_000));
        });
    }

    [TestCase("1805", TestName = "Decode_NonShortestInteger_Throws")]
    [TestCase("1A00000005", TestName = "Decode_NonShortestWideInteger_Throws")]
    [TestCase("0500", TestName = "Decode_TrailingByte_Throws")]
    [TestCase("", TestName = "Decode_Empty_Throws")]
    [TestCase("20", TestName = "Decode_NegativeInteger_Throws")]
    [TestCase("6141", TestName = "Decode_TextWhereUIntExpected_Throws")]
    public void Decode_InvalidUnsignedInteger_Throws(string hex)
    {
        Assert.Throws<FormatException>(() => PairingCbor.Decode(Convert.FromHexString(hex), r => r.ReadUInt64()));
    }

    [TestCase("5801AA", TestName = "Decode_NonShortestByteStringLength_Throws")]
    [TestCase("5F41AAFF", TestName = "Decode_IndefiniteLengthByteString_Throws")]
    [TestCase("440102", TestName = "Decode_TruncatedByteString_Throws")]
    [TestCase("5AFFFFFFFF", TestName = "Decode_ByteStringLengthBeyondInt32_Throws")]
    public void Decode_InvalidByteString_Throws(string hex)
    {
        Assert.Throws<FormatException>(() =>
            PairingCbor.Decode(Convert.FromHexString(hex), r => r.ReadByteString()));
    }

    [TestCase("62C328", TestName = "Decode_InvalidUtf8_Throws")]
    [TestCase("05", TestName = "Decode_UIntWhereTextExpected_Throws")]
    public void Decode_InvalidTextString_Throws(string hex)
    {
        Assert.Throws<FormatException>(() =>
            PairingCbor.Decode(Convert.FromHexString(hex), r => r.ReadTextString()));
    }

    [Test]
    public void Decode_IndefiniteLengthArray_Throws()
    {
        Assert.Throws<FormatException>(() => PairingCbor.Decode(Convert.FromHexString("9F01FF"), reader =>
        {
            reader.ReadArrayStart(1, "Test structure");
            return reader.ReadUInt64();
        }));
    }

    [Test]
    public void Decode_ArrayLengthMismatch_ThrowsWithDescription()
    {
        var exception = Assert.Throws<FormatException>(() =>
            PairingCbor.Decode(Convert.FromHexString("820102"), reader =>
            {
                reader.ReadArrayStart(3, "Test structure");
                return 0;
            }));

        Assert.That(exception!.Message, Is.EqualTo("Test structure must be a 3-element array."));
    }

    [Test]
    public void Decode_HugeByteStringLengthAfterOtherData_ThrowsWithoutLargeAllocation()
    {
        // A 4 KB byte string moves the read position well past zero, then a second byte string
        // declares a length that would overflow an int when added to that position.
        var data = new byte[1 + 3 + 4096 + 5];
        data[0] = 0x82; // array(2)
        data[1] = 0x59; // byte string, 2-byte length
        data[2] = 0x10;
        data[3] = 0x00; // 4096
        var header = 4 + 4096;
        data[header] = 0x5A; // byte string, 4-byte length
        data[header + 1] = 0x7F;
        data[header + 2] = 0xFF;
        data[header + 3] = 0xFC;
        data[header + 4] = 0x00; // 0x7FFFFC00

        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<FormatException>(() => PairingCbor.Decode(data, reader =>
        {
            reader.ReadArrayStart(2, "Test structure");
            reader.ReadByteString();
            return reader.ReadByteString();
        }));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.That(allocated, Is.LessThan(1024 * 1024));
    }

    [TestCase("1A80000000", TestName = "ReadNonNegativeInt32_AboveInt32Max_Throws")]
    [TestCase("1B0000000100000001", TestName = "ReadNonNegativeInt32_AboveUInt32Max_Throws")]
    public void ReadNonNegativeInt32_OutOfRange_Throws(string hex)
    {
        Assert.Throws<FormatException>(() =>
            PairingCbor.Decode(Convert.FromHexString(hex), r => r.ReadNonNegativeInt32()));
    }

    [Test]
    public void ReadNonNegativeInt64_AboveInt64Max_Throws()
    {
        Assert.Throws<FormatException>(() =>
            PairingCbor.Decode(Convert.FromHexString("1B8000000000000000"), r => r.ReadNonNegativeInt64()));
    }
}
