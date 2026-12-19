namespace OSDP.Net.Model.CommandData
{
    /// <summary>
    /// Key Type
    /// </summary>
    public enum KeyType
    {
        /// <summary>
        /// The AES-128 secure channel base key (OSDP 2, 16 bytes).
        /// </summary>
        SecureChannelBaseKey = 0x01,

        /// <summary>
        /// The AES-256 secure channel base key (OSDP 3, 32 bytes). See the OSDP 3 Annex, Table 2.
        /// </summary>
        SecureChannelBaseKeyAes256 = 0x02
    }
}