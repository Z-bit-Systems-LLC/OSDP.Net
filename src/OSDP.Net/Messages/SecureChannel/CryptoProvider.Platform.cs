using System.Security.Cryptography;

namespace OSDP.Net.Messages.SecureChannel;

/// <summary>
/// The cryptography that secure channel takes from outside this library, using only what .NET and
/// the operating system provide. Compiled instead of the BouncyCastle provider when the library is
/// built with CryptoLibrary=Platform. There is no fallback, so secure channel does not work where
/// the platform has no AES, such as browser WebAssembly.
/// </summary>
internal static class CryptoProvider
{
    /// <summary>
    /// Creates the platform's AES implementation.
    /// </summary>
    internal static Aes CreateAes() => Aes.Create();

    /// <summary>
    /// Fills the buffer with cryptographically strong random bytes. The handshake random numbers
    /// (RND.A on the ACU, RND.B on the PD) come from here. Their freshness is what stops a recorded
    /// handshake from being replayed, so they must not come from <see cref="System.Random"/>.
    /// </summary>
    /// <param name="buffer">The buffer to fill.</param>
    internal static void FillRandom(byte[] buffer)
    {
        using var generator = RandomNumberGenerator.Create();
        generator.GetBytes(buffer);
    }
}
