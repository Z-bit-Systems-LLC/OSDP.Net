using Microsoft.Extensions.Logging;

namespace OSDP.Net.Messages.SecureChannel;

/// <summary>
/// OSDP 3 secure channel implementation for the Access Control Unit (ACU) side.
/// Commands are encrypted and sent; replies are received and decrypted.
/// </summary>
internal class OSDP3ACUMessageSecureChannel : OSDP3MessageSecureChannel
{
    /// <summary>
    /// Initializes a new OSDP 3 ACU message secure channel.
    /// </summary>
    /// <param name="context">The OSDP 3 security context.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    public OSDP3ACUMessageSecureChannel(OSDP3SecurityContext context, ILoggerFactory loggerFactory = null)
        : base(context, loggerFactory)
    {
    }
}
