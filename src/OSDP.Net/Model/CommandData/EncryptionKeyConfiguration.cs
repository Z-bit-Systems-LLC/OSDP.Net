using System;
using System.Collections.Generic;
using System.Text;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;

namespace OSDP.Net.Model.CommandData
{
    /// <summary>
    /// Command data to set the encryption key configuration on a PD.
    /// </summary>
    public class EncryptionKeyConfiguration : CommandData
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="EncryptionKeyConfiguration"/> class.
        /// </summary>
        /// <param name="keyType">Type of the key.</param>
        /// <param name="keyData">The key data: 16 bytes for an OSDP 2 base key, 32 bytes for an OSDP 3 base key.</param>
        public EncryptionKeyConfiguration(KeyType keyType, byte[] keyData)
        {
            KeyType = keyType;
            KeyData = keyData;
        }

        /// <summary>
        /// Gets the type of the key.
        /// </summary>
        public KeyType KeyType { get; }

        /// <summary>
        /// Gets the key data: 16 bytes for an OSDP 2 base key, 32 bytes for an OSDP 3 base key.
        /// </summary>
        public byte[] KeyData { get; }

        /// <summary>
        /// Whether this is a secure channel base key that the given secure channel version can use: a 16-byte
        /// <see cref="Model.CommandData.KeyType.SecureChannelBaseKey"/> for OSDP 2, or a 32-byte
        /// <see cref="Model.CommandData.KeyType.SecureChannelBaseKeyAes256"/> for OSDP 3.
        /// </summary>
        /// <param name="secureChannelVersion">The secure channel version that is to use the key.</param>
        internal bool IsBaseKeyFor(SecureChannelVersion secureChannelVersion) =>
            secureChannelVersion == SecureChannelVersion.OSDP3
                ? KeyType == KeyType.SecureChannelBaseKeyAes256 && KeyData?.Length == 32
                : KeyType == KeyType.SecureChannelBaseKey && KeyData?.Length == 16;

        /// <inheritdoc />
        public override CommandType CommandType => CommandType.KeySet;

        /// <inheritdoc />
        public override byte Code => (byte)CommandType;
        
        /// <inheritdoc />
        public override ReadOnlySpan<byte> SecurityControlBlock() => SecurityBlock.CommandMessageWithDataSecurity;
 
        /// <inheritdoc />
        public override byte[] BuildData()
        {
            var data = new List<byte>
            {
                (byte)KeyType,
                (byte)KeyData.Length
            };
            data.AddRange(KeyData);

            return data.ToArray();
        }
        
        /// <summary>Parses the message payload bytes</summary>
        /// <param name="data">Message payload as bytes</param>
        /// <returns>An instance of EncryptionKeyConfiguration representing the message payload</returns>
        public static EncryptionKeyConfiguration ParseData(ReadOnlySpan<byte> data)
        {
            byte keyLength = data[1];
            
            return new EncryptionKeyConfiguration((KeyType)data[0], data.Slice(2, keyLength).ToArray());
        }

        /// <inheritdoc/>
        public override string ToString()
        {
            var sb = new StringBuilder();
            sb.AppendLine($"  Key Type: {KeyType}");
            sb.AppendLine($"Key Length: {KeyData.Length} bytes");
            sb.AppendLine($"  Key Data: {BitConverter.ToString(KeyData)}");
            return sb.ToString();
        }
    }
}