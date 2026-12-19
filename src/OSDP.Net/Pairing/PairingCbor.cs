using System;
using System.Formats.Cbor;

namespace OSDP.Net.Pairing;

/// <summary>
/// Deterministic CBOR (RFC 8949) helpers for the OSDP asymmetric pairing profile, built on
/// <c>System.Formats.Cbor</c>.
/// </summary>
/// <remarks>
/// Encoding and decoding both use <see cref="CborConformanceMode.Canonical"/>: the writer emits
/// shortest-form, definite-length encodings and the reader rejects anything else, so a logical
/// value has exactly one accepted byte representation. Determinism is required because
/// certificate signatures, thumbprints and transcript hashes are computed over the encoded bytes.
/// Every decoding failure surfaces as a <see cref="FormatException"/>.
/// </remarks>
internal static class PairingCbor
{
    /// <summary>Creates a writer that emits canonical CBOR.</summary>
    internal static CborWriter CreateWriter() => new(CborConformanceMode.Canonical);

    /// <summary>
    /// Decodes exactly one top-level canonical CBOR data item.
    /// </summary>
    /// <param name="data">The encoded bytes.</param>
    /// <param name="read">Reads the data item from the supplied reader.</param>
    /// <returns>The value returned by <paramref name="read"/>.</returns>
    /// <exception cref="FormatException">
    /// Thrown when the data is malformed or not canonical, a value has the wrong type or is out of
    /// range, or bytes follow the data item.
    /// </exception>
    internal static T Decode<T>(ReadOnlyMemory<byte> data, Func<CborReader, T> read)
    {
        var reader = new CborReader(data, CborConformanceMode.Canonical);
        T result;
        try
        {
            result = read(reader);
        }
        catch (Exception exception) when (exception is CborContentException or InvalidOperationException
                                              or OverflowException)
        {
            throw new FormatException(
                $"Invalid CBOR at offset {data.Length - reader.BytesRemaining}: {exception.Message}", exception);
        }

        if (reader.BytesRemaining != 0)
        {
            throw new FormatException(
                $"Unexpected {reader.BytesRemaining} byte(s) after the end of the CBOR data item.");
        }

        return result;
    }

    /// <summary>
    /// Reads the start of a definite-length array and checks its element count.
    /// </summary>
    /// <param name="reader">The reader.</param>
    /// <param name="expectedLength">The required number of elements.</param>
    /// <param name="description">Names the structure in the error message.</param>
    /// <exception cref="FormatException">Thrown when the element count differs.</exception>
    internal static void ReadArrayStart(this CborReader reader, int expectedLength, string description)
    {
        if (reader.ReadStartArray() != expectedLength)
        {
            throw new FormatException($"{description} must be a {expectedLength}-element array.");
        }
    }

    /// <summary>
    /// Reads an unsigned integer that must fit in an <see cref="int"/>.
    /// </summary>
    /// <exception cref="OverflowException">Thrown when the value exceeds <see cref="int.MaxValue"/>.</exception>
    internal static int ReadNonNegativeInt32(this CborReader reader) => checked((int)reader.ReadUInt32());

    /// <summary>
    /// Reads an unsigned integer that must fit in a <see cref="long"/>.
    /// </summary>
    /// <exception cref="OverflowException">Thrown when the value exceeds <see cref="long.MaxValue"/>.</exception>
    internal static long ReadNonNegativeInt64(this CborReader reader) => checked((long)reader.ReadUInt64());
}
