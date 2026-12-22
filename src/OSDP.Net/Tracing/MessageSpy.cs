#nullable enable

using System;
using System.Collections.Generic;
using System.Dynamic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Utilities;

namespace OSDP.Net.Tracing;

/// <summary>
/// Provides functionality to parse and decode OSDP messages from raw byte data,
/// tracking secure channel state for encrypted communications.
/// Supports both OSDP 2 (AES-128 CBC) and OSDP 3 (AES-256 GCM) secure channels.
/// </summary>
public class MessageSpy
{
    private const byte MarkByte = 0xFF;

    // The key for the next OSDP 3 session, which osdp_KEYSET can change
    private byte[]? _securityKey;

    // OSDP 2 state
    private readonly SecurityContext _context;
    private readonly MessageSecureChannel _commandSpyChannel;
    private readonly MessageSecureChannel _replySpyChannel;

    // OSDP 3 state
    private OSDP3SecurityContext? _osdp3Context;
    private OSDP3MessageSecureChannel? _osdp3Channel;
    private bool _isOSDP3;
    private byte[]? _rndA;
    private IncomingMessage? _lastCommand;
    private IncomingMessage? _lastReply;

    /// <summary>
    /// Initializes a new instance of the MessageSpy class with an optional security key.
    /// </summary>
    /// <param name="securityKey">Optional encryption key for decrypting secure channel packets.
    /// For OSDP 2, this should be 16 bytes. For OSDP 3, this should be 32 bytes.
    /// If null, only non-encrypted packets can be fully parsed.</param>
    public MessageSpy(byte[]? securityKey = null)
    {
        _securityKey = securityKey != null ? (byte[])securityKey.Clone() : null;
        _context = new SecurityContext(securityKey);
        _commandSpyChannel = new PdMessageSecureChannelBase(_context);
        _replySpyChannel = new ACUMessageSecureChannel(_context);
    }

    private IMessageSecureChannel CommandChannel =>
        _isOSDP3 && _osdp3Channel != null ? _osdp3Channel : _commandSpyChannel;

    private IMessageSecureChannel ReplyChannel =>
        _isOSDP3 && _osdp3Channel != null ? _osdp3Channel : _replySpyChannel;

    /// <summary>
    /// Retrieves the address byte from raw OSDP data without parsing the entire message.
    /// </summary>
    /// <param name="data">Raw OSDP message data, optionally prefixed with one or more 0xFF mark bytes, followed by the SOM byte.</param>
    /// <returns>The address byte from the message.</returns>
    public byte PeekAddressByte(ReadOnlySpan<byte> data)
    {
        return SkipMarkBytes(data)[1];
    }

    /// <summary>
    /// Skips any leading 0xFF mark/line-driver bytes that a device may transmit before the SOM byte,
    /// returning a span that begins at the start of the OSDP message.
    /// </summary>
    /// <param name="data">Raw OSDP message data, optionally prefixed with 0xFF mark bytes.</param>
    /// <returns>The data with any leading 0xFF mark bytes removed.</returns>
    private static ReadOnlySpan<byte> SkipMarkBytes(ReadOnlySpan<byte> data)
    {
        int index = 0;
        while (index < data.Length && data[index] == MarkByte)
        {
            index++;
        }

        return data.Slice(index);
    }

    /// <summary>
    /// Parses raw OSDP command data into an IncomingMessage, handling the secure channel establishment.
    /// </summary>
    /// <param name="data">Raw OSDP command data, optionally prefixed with one or more 0xFF mark bytes, followed by the SOM byte.</param>
    /// <returns>Parsed IncomingMessage containing the command details.</returns>
    public IncomingMessage ParseCommand(byte[] data)
    {
        var frame = SkipMarkBytes(data);
        if (IsOSDP3Repeat(frame, _lastCommand)) return _lastCommand!;

        var command = new IncomingMessage(frame, CommandChannel);
        _lastCommand = command;

        return (CommandType)command.Type switch
        {
            CommandType.SessionChallenge => HandleSessionChallenge(command),
            CommandType.ServerCryptogram => HandleSCrypt(command),
            CommandType.KeySet => HandleKeySet(command),
            _ => command
        };
    }

    /// <summary>
    /// Whether a frame repeats the last one in an OSDP 3 session. The ACU and the PD both send the same frame
    /// again after one is lost, and the message counter has moved past it by then, so the message that was
    /// decrypted the first time is used again.
    /// </summary>
    private bool IsOSDP3Repeat(ReadOnlySpan<byte> frame, IncomingMessage? last) =>
        _isOSDP3 && last is { IsSecureMessage: true, IsPayloadDecrypted: true } &&
        frame.SequenceEqual(last.OriginalMessageData);

    private IncomingMessage HandleKeySet(IncomingMessage command)
    {
        // osdp_KEYSET installs a new Secure Channel Base Key. The command is delivered over the
        // current secure channel, so once its payload has been decrypted we capture the new key and
        // apply it to the shared security context. The ACU then tears down and re-establishes the
        // secure channel, and that handshake must derive its session keys (S-ENC/S-MAC) from this
        // new key rather than the one originally supplied to the parser. Without this, every
        // encrypted payload after the re-key decodes to garbage (e.g. "missing a padding byte").
        // A key that the session's secure channel version cannot use is ignored, as the PD turns it down.
        if (!command.IsPayloadDecrypted)
        {
            return command;
        }

        var keyConfiguration = EncryptionKeyConfiguration.ParseData(command.Payload);
        if (_isOSDP3 && keyConfiguration.IsBaseKeyFor(SecureChannelVersion.OSDP3))
        {
            _securityKey = (byte[])keyConfiguration.KeyData.Clone();
        }
        else if (!_isOSDP3 && keyConfiguration.IsBaseKeyFor(SecureChannelVersion.OSDP2))
        {
            _context.UpdateSecurityKey(keyConfiguration.KeyData);
        }

        return command;
    }

    /// <summary>
    /// Parses raw OSDP reply data into an IncomingMessage, handling the secure channel establishment.
    /// </summary>
    /// <param name="data">Raw OSDP reply data, optionally prefixed with one or more 0xFF mark bytes, followed by the SOM byte.</param>
    /// <returns>Parsed IncomingMessage containing the reply details.</returns>
    public IncomingMessage ParseReply(byte[] data)
    {
        var frame = SkipMarkBytes(data);
        if (IsOSDP3Repeat(frame, _lastReply)) return _lastReply!;

        var reply = new IncomingMessage(frame, ReplyChannel);
        _lastReply = reply;

        return (ReplyType)reply.Type switch
        {
            ReplyType.CrypticData => HandleCCrypt(reply),
            ReplyType.InitialRMac => HandleInitialRMac(reply),
            _ => reply
        };
    }

    private IncomingMessage HandleSessionChallenge(IncomingMessage command)
    {
        // Reset OSDP 3 state on new session
        _osdp3Context = null;
        _osdp3Channel = null;
        _rndA = null;

        // Detect OSDP 3 from security key length (32 bytes for OSDP 3, 16 bytes for OSDP 2)
        if (_securityKey is { Length: 32 })
        {
            _isOSDP3 = true;
            _rndA = (byte[])command.Payload.Clone();
            return command;
        }

        // OSDP 2 key derivation
        _isOSDP3 = false;

        // The osdp_CHLNG security block data byte is the authoritative indicator of which key the
        // session uses: 0x00 = well-known default key (SCBK-D), anything else = per-installation key
        // (SCBK). Record it so every subsequent secure message in this session reports the actual
        // wire key type rather than the key that happened to be supplied to the parser. This byte
        // only carries key-type meaning for OSDP 2; the OSDP 3 osdp_CHLNG uses it as a version marker
        // (0x02), which is why this runs after the OSDP 3 early return above.
        if (command.SecureBlockData is { Length: > 0 })
        {
            bool isUsingDefaultKey = command.SecureBlockData[0] == 0x00;
            _context.IsUsingDefaultKey = isUsingDefaultKey;
            // The command message was constructed before the context was updated above, so re-stamp
            // it too, keeping the osdp_CHLNG packet consistent with the rest of the session.
            command.IsUsingDefaultKey = isUsingDefaultKey;
        }

        byte[] rndA = command.Payload;
        var crypto = _context.CreateCypher(true);
        _context.Enc = SecurityContext.GenerateKey(crypto,
            [0x01, 0x82, rndA[0], rndA[1], rndA[2], rndA[3], rndA[4], rndA[5]]);
        _context.SMac1 = SecurityContext.GenerateKey(crypto,
            [0x01, 0x01, rndA[0], rndA[1], rndA[2], rndA[3], rndA[4], rndA[5]]);
        _context.SMac2 = SecurityContext.GenerateKey(crypto,
            [0x01, 0x02, rndA[0], rndA[1], rndA[2], rndA[3], rndA[4], rndA[5]]);
        return command;
    }

    private IncomingMessage HandleCCrypt(IncomingMessage reply)
    {
        if (_isOSDP3 && _rndA != null && _securityKey is { Length: 32 })
        {
            var payload = reply.Payload;
            // OSDP 3 CCRYPT payload: cUID(8) + RndB(16) + clientCryptogram(32) = 56 bytes
            if (payload.Length == 56)
            {
                var cUID = payload.AsSpan(0, 8).ToArray();
                var rndB = payload.AsSpan(8, 16).ToArray();

                _osdp3Context = new OSDP3SecurityContext(_securityKey);
                Array.Copy(_rndA, _osdp3Context.ServerRandomNumber, _rndA.Length);
                _osdp3Context.ClientUID = cUID;
                _osdp3Context.DeriveSessionKeys(_rndA, rndB);
                _osdp3Channel = new OSDP3ACUMessageSecureChannel(_osdp3Context);
            }
        }

        return reply;
    }

    private IncomingMessage HandleSCrypt(IncomingMessage command)
    {
        if (_isOSDP3)
        {
            // OSDP 3: no RMAC computation needed; session is established via counter/nonce
            return command;
        }

        // OSDP 2 RMAC derivation
        var serverCryptogram = command.Payload;
        using var crypto = _context.CreateCypher(true, _context.SMac1);
        var intermediate = SecurityContext.GenerateKey(crypto, serverCryptogram);
        crypto.Key = _context.SMac2;
        _context.RMac = SecurityContext.GenerateKey(crypto, intermediate);
        return command;
    }

    private IncomingMessage HandleInitialRMac(IncomingMessage reply)
    {
        if (_isOSDP3 && _osdp3Context != null)
        {
            _osdp3Context.Establish();
        }
        else
        {
            _context.IsSecurityEstablished = true;
        }

        return reply;
    }

    /// <summary>
    /// Parses raw OSDP data into a Packet, automatically detecting command vs. reply.
    /// </summary>
    /// <param name="data">Raw OSDP message data starting with SOM byte.</param>
    /// <returns>Parsed Packet containing the message details.</returns>
    public Packet ParsePacket(byte[] data)
    {
        const byte replyAddress = 0x80;
        var message = PeekAddressByte(data) < replyAddress
            ? ParseCommand(data)
            : ParseReply(data);
        return new Packet(message);
    }

    /// <summary>
    /// Attempts to parse raw OSDP data into a Packet without throwing exceptions.
    /// </summary>
    /// <param name="data">Raw OSDP message data starting with SOM byte.</param>
    /// <param name="packet">When successful, contains the parsed Packet.</param>
    /// <returns>True if parsing succeeded, false otherwise.</returns>
    public bool TryParsePacket(byte[] data, out Packet? packet)
    {
        try
        {
            packet = ParsePacket(data);
            return true;
        }
        catch
        {
            packet = null;
            return false;
        }
    }

    /// <summary>
    /// Parses an OSDP capture file in JSON format.
    /// </summary>
    /// <param name="json">The JSON content of the capture file.</param>
    /// <returns>An enumerable of parsed capture entries.</returns>
    public IEnumerable<OSDPCaptureEntry> ParseCaptureFile(string json)
    {
        var lines = json.Split('\n');
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;

            dynamic? entry = JsonSerializer.Deserialize<ExpandoObject>(line);
            if (entry == null) continue;

            DateTime dateTime = new DateTime(1970, 1, 1)
                .AddSeconds(double.Parse(entry.timeSec.ToString(), CultureInfo.InvariantCulture))
                .AddTicks(long.Parse(entry.timeNano.ToString(), CultureInfo.InvariantCulture) / 100L);
            Enum.TryParse(entry.io.ToString(), true, out TraceDirection io);
            string data = entry.data.ToString();

            var rawData = BinaryUtils.HexToBytes(data).ToArray();

            // A capture can begin or end mid-frame (e.g. libosdp-conformance records the tail of a
            // frame already in flight when tracing starts). Such fragments can't be decoded, so skip
            // them rather than aborting the whole file.
            if (!IsCompleteFrame(SkipMarkBytes(rawData))) continue;

            var packet = ParsePacket(rawData);

            yield return new OSDPCaptureEntry(
                dateTime,
                io,
                packet,
                entry.osdpTraceVersion.ToString(),
                entry.osdpSource.ToString());
        }
    }

    /// <summary>
    /// Determines whether the data holds exactly one whole OSDP frame: it starts with the SOM byte,
    /// is at least the minimum frame size, and its byte count matches the frame's LEN field.
    /// </summary>
    /// <param name="data">Raw OSDP message data with any leading 0xFF mark bytes removed.</param>
    /// <returns>True if the data is a complete frame, false if it is a fragment.</returns>
    private static bool IsCompleteFrame(ReadOnlySpan<byte> data)
    {
        // SOM, ADDR, LEN_LSB, LEN_MSB, CTRL, CMND/REPLY and a one-byte checksum
        const int minimumFrameSize = 7;

        return data.Length >= minimumFrameSize &&
               data[0] == Message.StartOfMessage &&
               (data[2] | (data[3] << 8)) == data.Length;
    }
}
