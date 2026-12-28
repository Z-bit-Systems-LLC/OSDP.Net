using System.Security.Cryptography;
using Org.BouncyCastle.Security;

namespace OSDP.Net.Messages.SecureChannel;

/// <summary>
/// The cryptography that secure channel takes from outside this library. Each supported crypto
/// library has its own CryptoProvider.{name}.cs with the same members, and the CryptoLibrary build
/// property selects which one is compiled. This one is the default, BouncyCastle.
/// </summary>
internal static class CryptoProvider
{
    // SecureRandom is thread-safe, so a single instance is shared
    private static readonly SecureRandom Generator = new();

    /// <summary>
    /// Creates the platform's AES implementation, or a BouncyCastle one where the platform has none.
    /// </summary>
    internal static Aes CreateAes() => BouncyCastleAes.CreateAes();

    /// <summary>
    /// Fills the buffer with cryptographically strong random bytes. The handshake random numbers
    /// (RND.A on the ACU, RND.B on the PD) come from here. Their freshness is what stops a recorded
    /// handshake from being replayed, so they must not come from <see cref="System.Random"/>.
    /// </summary>
    /// <param name="buffer">The buffer to fill.</param>
    internal static void FillRandom(byte[] buffer) => Generator.NextBytes(buffer);
}
