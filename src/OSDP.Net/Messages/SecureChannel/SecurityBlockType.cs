namespace OSDP.Net.Messages.SecureChannel
{
    /// <summary>
    /// Security Block Type values as defined by OSDP protocol
    /// </summary>
    public enum SecurityBlockType : byte
    {
        /// <summary>
        /// SCS_11 - Sent along with osdp_CHLNG command when ACU initiates
        /// a secure channel connection
        /// </summary>
        BeginNewSecureConnectionSequence = 0x11,

        /// <summary>
        /// SCS_12 - Sent along with osdp_CCRYPT message in response to
        /// osdp_CHLNG command
        /// </summary>
        SecureConnectionSequenceStep2 = 0x12,

        /// <summary>
        /// SCS_13 - Sent along with osdp_SCRYPT command as the third step
        /// of secure channel handshake
        /// </summary>
        SecureConnectionSequenceStep3 = 0x13,

        /// <summary>
        /// SCS_14 - Sent along with osdp_RMAC_I message in response to
        /// ACU's osdp_SCRYPT message. This is the final step in secure
        /// channel handshake. Once this is received by ACU, the secure
        /// channel is established on both sides
        /// </summary>
        SecureConnectionSequenceStep4 = 0x14,

        /// <summary>
        /// SCS_15 - ACU -> PD; secure channel is established and the 
        /// command message contains a MAC signature but the data field
        /// is unencrypted
        /// </summary>
        CommandMessageWithNoDataSecurity = 0x15,

        /// <summary>
        /// SCS_16 - PD -> ACU; secure channel is established and the
        /// reply message contains a MAC signature but the data field
        /// is unencrypted
        /// </summary>
        ReplyMessageWithNoDataSecurity = 0x16,

        /// <summary>
        /// SCS_17 - ACU -> PD; secure channel is established. The command
        /// message contains a MAC signature and the data field is 
        /// encrypted using the S-ENC key
        /// </summary>
        CommandMessageWithDataSecurity = 0x17,

        /// <summary>
        /// SCS_18 - PD -> ACU; secure channel is established. The reply
        /// message contains a MAC signature and the data field is
        /// encrypted using the S-ENC key
        /// </summary>
        ReplyMessageWithDataSecurity = 0x18,

        // OSDP 3 (AES-256 GCM) block types. The OSDP 3 Annex assigns OSDP 3 its own
        // distinct 0x2X range so OSDP 3 traffic is identifiable by block type alone rather
        // than relying on the SCB data byte. The SCB data byte remains 0x02 for all OSDP 3 steps.

        /// <summary>
        /// SCS_21 - OSDP 3; sent with osdp_CHLNG when the ACU begins a new OSDP 3
        /// secure channel connection sequence
        /// </summary>
        BeginNewSecureConnectionSequenceOSDP3 = 0x21,

        /// <summary>
        /// SCS_22 - OSDP 3; sent with osdp_CCRYPT in response to osdp_CHLNG
        /// </summary>
        SecureConnectionSequenceStep2OSDP3 = 0x22,

        /// <summary>
        /// SCS_23 - OSDP 3; sent with osdp_SCRYPT as the third step of the OSDP 3 handshake
        /// </summary>
        SecureConnectionSequenceStep3OSDP3 = 0x23,

        /// <summary>
        /// SCS_24 - OSDP 3; sent with osdp_RMAC_I as the final step of the OSDP 3 handshake
        /// </summary>
        SecureConnectionSequenceStep4OSDP3 = 0x24,

        /// <summary>
        /// SCS_25 - OSDP 3; ACU -> PD; secure channel established, command carries a MAC
        /// (GCM tag) but the data field is unencrypted (development/test use only)
        /// </summary>
        CommandMessageWithNoDataSecurityOSDP3 = 0x25,

        /// <summary>
        /// SCS_26 - OSDP 3; PD -> ACU; secure channel established, reply carries a MAC
        /// (GCM tag) but the data field is unencrypted (development/test use only)
        /// </summary>
        ReplyMessageWithNoDataSecurityOSDP3 = 0x26,

        /// <summary>
        /// SCS_27 - OSDP 3; ACU -> PD; secure channel established, command data is
        /// encrypted with S-ENC using AES-256 GCM
        /// </summary>
        CommandMessageWithDataSecurityOSDP3 = 0x27,

        /// <summary>
        /// SCS_28 - OSDP 3; PD -> ACU; secure channel established, reply data is
        /// encrypted with S-ENC using AES-256 GCM
        /// </summary>
        ReplyMessageWithDataSecurityOSDP3 = 0x28
    }
}
