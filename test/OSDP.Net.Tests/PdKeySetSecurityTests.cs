using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Connections;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Pairing;
using OSDP.Net.Tests.IntegrationTests;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests;

/// <summary>
/// A PD that requires security, once an osdp_KEYSET has given it a new key: it leaves installation mode
/// (OSDP v2.2.2 Annex D.7), and the replaced key is of no more use on any connection to it.
/// </summary>
[TestFixture]
[Category("Unit")]
[CancelAfter(20000)]
public class PdKeySetSecurityTests
{
    private const byte DeviceAddress = 0;

    private static readonly byte[] NewKey =
        [0xF0, 0xE1, 0xD2, 0xC3, 0xB4, 0xA5, 0x96, 0x87, 0x78, 0x69, 0x5A, 0x4B, 0x3C, 0x2D, 0x1E, 0x0F];

    private static readonly byte[] OtherKey =
        [0x10, 0x20, 0x30, 0x40, 0x50, 0x60, 0x70, 0x80, 0x90, 0xA0, 0xB0, 0xC0, 0xD0, 0xE0, 0xF0, 0x01];

    private static readonly OutputControls TurnOffOutput =
        new([new OutputControl(0, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    private static readonly object[] StartingKeys =
    [
        new object[] { "default key", IntegrationConsts.DefaultSCBK },
        new object[] { "custom key", IntegrationConsts.NonDefaultSCBK },
        new object[] { "OSDP 3 key", IntegrationConsts.OSDP3SCBK }
    ];

    /// <summary>
    /// The secure channel version that a key is for, which its length shows.
    /// </summary>
    private static SecureChannelVersion VersionOf(byte[] key) =>
        key.Length == 32 ? SecureChannelVersion.OSDP3 : SecureChannelVersion.OSDP2;

    /// <summary>
    /// A new key for a PD that has the given one.
    /// </summary>
    private static byte[] Replacing(byte[] key) =>
        VersionOf(key) == SecureChannelVersion.OSDP3 ? [.. NewKey, .. NewKey] : NewKey;

    private static EncryptionKeyConfiguration KeySet(byte[] key) =>
        new(VersionOf(key) == SecureChannelVersion.OSDP3
            ? KeyType.SecureChannelBaseKeyAes256
            : KeyType.SecureChannelBaseKey, key);

    [TestCaseSource(nameof(StartingKeys))]
    public async Task ClearTextCommandsAfterKeySet_AreTurnedDown(string description, byte[] startingKey)
    {
        await using var pd = await PdUnderTest.Start(startingKey);
        await pd.First.StartSession(startingKey);
        Assert.That((await pd.First.SendSecure(KeySet(Replacing(startingKey)))).Type, Is.EqualTo((byte)ReplyType.Ack));
        await pd.First.StartSession(Replacing(startingKey));

        // A clear-text command on SQN zero ends the session, which anyone on the line can send
        pd.First.RestartSequence();
        var outputReply = await pd.First.SendClear(TurnOffOutput);
        var keySetReply = await pd.First.SendClear(KeySet(OtherKey));

        AssertIsSecurityNak(outputReply);
        AssertIsSecurityNak(keySetReply);
        Assert.That(pd.Device.OutputControlCount, Is.Zero);
        await pd.First.StartSession(Replacing(startingKey));
    }

    [TestCaseSource(nameof(StartingKeys))]
    public async Task SessionThatKeySetWasSentIn_GoesOn(string description, byte[] startingKey)
    {
        await using var pd = await PdUnderTest.Start(startingKey);
        await pd.First.StartSession(startingKey);
        await pd.First.SendSecure(KeySet(Replacing(startingKey)));

        var reply = await pd.First.SendSecure(TurnOffOutput);

        Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.OutputStatusReport));
        Assert.That(reply.IsValidMac, Is.True);
    }

    [Test]
    public async Task ClearTextCommandOnAnotherConnectionAfterKeySet_IsTurnedDown()
    {
        await using var pd = await PdUnderTest.Start(IntegrationConsts.DefaultSCBK);
        await pd.First.StartSession(IntegrationConsts.DefaultSCBK);
        await pd.First.SendSecure(KeySet(NewKey));

        var reply = await pd.Second.SendClear(TurnOffOutput);

        AssertIsSecurityNak(reply);
        Assert.That(pd.Device.OutputControlCount, Is.Zero);
        await pd.Second.StartSession(NewKey);
    }

    [TestCaseSource(nameof(StartingKeys))]
    public async Task SessionWithReplacedKeyOnAnotherConnection_Ends(string description, byte[] startingKey)
    {
        await using var pd = await PdUnderTest.Start(startingKey);
        await pd.First.StartSession(startingKey);
        await pd.Second.StartSession(startingKey);
        await pd.First.SendSecure(KeySet(Replacing(startingKey)));

        var reply = await pd.Second.SendSecure(TurnOffOutput);

        AssertIsSecurityNak(reply);
        Assert.That(pd.Device.OutputControlCount, Is.Zero);
        await pd.Second.StartSession(Replacing(startingKey));
    }

    [TestCaseSource(nameof(StartingKeys))]
    public async Task HandshakeWithReplacedKeyOnAnotherConnection_CannotBeFinished(string description,
        byte[] startingKey)
    {
        await using var pd = await PdUnderTest.Start(startingKey);
        await pd.First.StartSession(startingKey);
        await pd.Second.SendChallenge(startingKey);
        await pd.First.SendSecure(KeySet(Replacing(startingKey)));

        var reply = await pd.Second.SendServerCryptogram();

        Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.Nak));
        Assert.That(reply.Payload, Is.EqualTo([(byte)ErrorCode.DoesNotSupportSecurityBlock]));
    }

    /// <summary>
    /// Pairing turns security on, so a connection that was open before must not go on without it.
    /// </summary>
    [Test]
    public async Task ClearTextCommandOnAnotherConnectionAfterPairing_IsTurnedDown()
    {
        var ca = CertificateAuthority.Demo();
        await using var pd = await PdUnderTest.Start(
            new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], 12345))
            {
                Address = DeviceAddress,
                RequireSecurity = false,
                SecurityKey = new byte[32],
                SecureChannelVersion = SecureChannelVersion.OSDP3,
                Pairing = PairingConfigurationFor("PD-0001", ca)
            });
        var replyBeforePairing = await pd.Second.SendClear(TurnOffOutput);
        Assert.That(replyBeforePairing.Type, Is.EqualTo((byte)ReplyType.OutputStatusReport));

        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = panel.StartConnection(pd.First.Connection);
        panel.AddDevice(connectionId, DeviceAddress, true, false);
        var pairing = await panel.PairDevice(connectionId, DeviceAddress, PairingConfigurationFor("ACU-0001", ca));
        // The PD takes the new key into use right after its last pairing reply, so before it answers this
        await panel.IdReport(connectionId, DeviceAddress);
        await panel.Shutdown();

        var reply = await pd.Second.SendClear(TurnOffOutput);

        AssertIsSecurityNak(reply);
        Assert.That(pd.Device.OutputControlCount, Is.EqualTo(1));
        await pd.Second.StartSession(pairing.Scbk);
    }

    private static PairingConfiguration PairingConfigurationFor(string serialNumber, CertificateAuthority ca) =>
        new(PairingCredentials.Generate(new DeviceIdentity("ACME", "Test", serialNumber), ca),
            PairingTrustAnchor.FromCa(ca))
        {
            OnScbkEstablished = (_, _) => Task.FromResult(true)
        };

    private static void AssertIsSecurityNak(IncomingMessage reply)
    {
        Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.Nak));
        Assert.That(reply.Payload, Is.EqualTo([(byte)ErrorCode.CommunicationSecurityNotMet]));
    }

    /// <summary>
    /// A PD with two connections open, as one listening on TCP can have.
    /// </summary>
    private sealed class PdUnderTest : IAsyncDisposable
    {
        private readonly TwoConnectionListener _listener;

        private PdUnderTest(DeviceConfiguration configuration)
        {
            var (firstAcuEnd, firstPdEnd) = LoopbackOsdpConnection.CreatePair();
            var (secondAcuEnd, secondPdEnd) = LoopbackOsdpConnection.CreatePair();
            First = new AcuEnd(firstAcuEnd);
            Second = new AcuEnd(secondAcuEnd);
            _listener = new TwoConnectionListener(firstPdEnd, secondPdEnd);
            Device = new CountingDevice(configuration);
        }

        public CountingDevice Device { get; }

        public AcuEnd First { get; }

        public AcuEnd Second { get; }

        public static Task<PdUnderTest> Start(byte[] securityKey) =>
            Start(new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], 12345))
            {
                Address = DeviceAddress,
                RequireSecurity = true,
                SecurityKey = securityKey,
                SecureChannelVersion = VersionOf(securityKey)
            });

        public static async Task<PdUnderTest> Start(DeviceConfiguration configuration)
        {
            var pd = new PdUnderTest(configuration);
            await pd.First.Open();
            await pd.Second.Open();
            await pd.Device.StartListening(pd._listener);
            return pd;
        }

        public async ValueTask DisposeAsync()
        {
            await Device.StopListening();
            Device.Dispose();
            _listener.Dispose();
            First.Dispose();
            Second.Dispose();
        }
    }

    /// <summary>
    /// The ACU's end of a connection, to send single commands through, in the clear or in a session.
    /// </summary>
    private sealed class AcuEnd(LoopbackOsdpConnection connection) : IDisposable
    {
        private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(5);

        private IMessageSecureChannel _channel;
        private byte[] _key;
        private byte _sequence;

        public IOsdpConnection Connection => connection;

        public Task Open() => connection.Open();

        public void Dispose() => connection.Dispose();

        public void RestartSequence() => _sequence = 0;

        public async Task StartSession(byte[] key)
        {
            await SendChallenge(key);
            var reply = await SendServerCryptogram();
            Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.InitialRMac), "The PD should accept the key");
            _channel.Establish(reply.Payload);
        }

        public async Task SendChallenge(byte[] key)
        {
            RestartSequence();
            _key = key;
            _channel = NewChannel(key);
            var reply = await Send(IsOSDP3
                ? new SecurityInitialization(_channel.ServerRandomNumber, SecureChannelVersion.OSDP3)
                : new SecurityInitialization(_channel.ServerRandomNumber, IsDefaultKey), null);
            Assert.That(reply.Type, Is.EqualTo((byte)ReplyType.CrypticData), "The PD should accept the key");
            if (_channel is OSDP3ACUMessageSecureChannel osdp3Channel)
            {
                osdp3Channel.InitializeACU(reply.Payload[8..24], reply.Payload[24..56], reply.Payload[..8]);
            }
            else
            {
                _channel.InitializeACU(reply.Payload[8..16], reply.Payload[16..32]);
            }
        }

        public Task<IncomingMessage> SendServerCryptogram() => Send(IsOSDP3
            ? new ServerCryptogramData(_channel.ServerCryptogram, SecureChannelVersion.OSDP3)
            : new ServerCryptogramData(_channel.ServerCryptogram, IsDefaultKey), null);

        public Task<IncomingMessage> SendClear(CommandData command) => Send(command, null);

        public Task<IncomingMessage> SendSecure(CommandData command) => Send(command, _channel);

        private bool IsOSDP3 => VersionOf(_key) == SecureChannelVersion.OSDP3;

        private bool IsDefaultKey => _key.SequenceEqual(SecurityContext.DefaultKey);

        private static IMessageSecureChannel NewChannel(byte[] key) =>
            VersionOf(key) == SecureChannelVersion.OSDP3
                ? new OSDP3ACUMessageSecureChannel(new OSDP3SecurityContext(key))
                : new ACUMessageSecureChannel(new SecurityContext(key));

        private async Task<IncomingMessage> Send(CommandData command, IMessageSecureChannel channel)
        {
            var control = new Control(_sequence, useCrc: true, hasSecurityControlBlock: channel != null);
            _sequence = (byte)(_sequence % 3 + 1);
            await connection.WriteAsync(new OutgoingMessage(DeviceAddress, control, command).BuildMessage(channel));

            // The reply starts with a mark byte, then SOM, the address and a two-byte length
            var header = await Read(5);
            var rest = await Read((header[3] | (header[4] << 8)) + 1 - header.Length);
            return new IncomingMessage(header.Skip(1).Concat(rest).ToArray(),
                channel ?? new ACUMessageSecureChannel());
        }

        private async Task<byte[]> Read(int length)
        {
            using var timeout = new CancellationTokenSource(ReplyTimeout);
            var received = new List<byte>();
            while (received.Count < length)
            {
                var buffer = new byte[length - received.Count];
                int bytesRead = await connection.ReadAsync(buffer, timeout.Token);
                Assert.That(bytesRead, Is.Not.Zero, "The PD did not reply");
                received.AddRange(buffer.Take(bytesRead));
            }

            return received.ToArray();
        }
    }

    private sealed class TwoConnectionListener(LoopbackOsdpConnection first, LoopbackOsdpConnection second)
        : OsdpConnectionListener(first.BaudRate)
    {
        public override Task Start(Func<IOsdpConnection, Task> newConnectionHandler)
        {
            IsRunning = true;
            RegisterConnection(first, newConnectionHandler(first));
            RegisterConnection(second, newConnectionHandler(second));
            return Task.CompletedTask;
        }
    }

    private sealed class CountingDevice(DeviceConfiguration config) : TestDevice(config, null)
    {
        private int _outputControlCount;

        public int OutputControlCount => _outputControlCount;

        protected override PayloadData HandleOutputControl(OutputControls commandPayload)
        {
            Interlocked.Increment(ref _outputControlCount);
            return new OutputStatus([false]);
        }
    }
}
