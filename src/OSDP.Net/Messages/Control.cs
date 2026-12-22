namespace OSDP.Net.Messages
{
    internal class Control
    {
        private readonly bool _hasSecurityControlBlock;

        public Control(byte sequence, bool useCrc, bool hasSecurityControlBlock)
        {
            Sequence = sequence;
            UseCrc = useCrc;
            _hasSecurityControlBlock = hasSecurityControlBlock;
        }

        public byte Sequence { get; private set; }

        public bool UseCrc { get; }

        public bool HasSecurityControlBlock => !IsSendingMultiMessageNoSecureChannel && _hasSecurityControlBlock;

        public byte ControlByte =>
            (byte)(Sequence & 0x03 | (UseCrc ? 0x04 : 0) | (HasSecurityControlBlock ? 0x08 : 0));

        public bool IsSendingMultiMessageNoSecureChannel { get; set; }

        public void IncrementSequence(byte sequence)
        {
            Sequence = NextSequence(sequence);
        }

        /// <summary>
        /// The sequence number that follows another. They run 0, 1, 2, 3 and then skip zero, back to 1.
        /// </summary>
        public static byte NextSequence(byte sequence) => (byte)(sequence >= 3 ? 1 : sequence + 1);

        public void ResetSequence()
        {
            Sequence = 0;
        }
    }
}
