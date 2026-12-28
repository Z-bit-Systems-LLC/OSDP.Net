using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Pairing;
using OSDP.Net.Tests.Utilities;
using OSDP.Net.Tracing;

namespace OSDP.Net.Tests.IntegrationTests;

[TestFixture]
[Category("Integration")]
public class PairingIntegrationTests
{
    private static readonly DeviceIdentity AcuIdentity = new("ACME Controllers", "ACU-9", "ACU-0001");
    private static readonly DeviceIdentity PdIdentity = new("ACME Access", "AR-200", "PD-0001");

    private ILoggerFactory _loggerFactory;

    [SetUp]
    public void Setup()
    {
        _loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Warning).AddConsole());
    }

    [TearDown]
    public void Teardown() => _loggerFactory?.Dispose();

    [Test]
    public async Task Pairing_FullExchange_DerivesMatchingScbkAndAuthenticatesIdentity()
    {
        var demoCa = CertificateAuthority.Demo();
        byte[] pdScbk = null;
        var pdConfig = BuildPdConfig(demoCa, scbk =>
        {
            pdScbk = scbk;
            return true;
        });

        await using var harness = await Harness.StartCleartextPairingDevice(_loggerFactory, pdConfig);

        // Synchronous collector preserves report order (unlike Progress<T>, which marshals).
        var progress = new PairingProgressCollector();

        var result = await harness.Panel.PairDevice(harness.ConnectionId, harness.Address,
            BuildAcuConfig(demoCa), maximumFragmentSize: 128, timeout: TimeSpan.FromSeconds(20),
            progress: progress);

        Assert.Multiple(() =>
        {
            Assert.That(result.Scbk.Length, Is.EqualTo(32));
            Assert.That(result.Scbk, Is.EqualTo(pdScbk), "ACU and PD must derive the same SCBK");
            Assert.That(result.PeerIdentity.SerialNumber, Is.EqualTo(PdIdentity.SerialNumber));
            Assert.That(result.PeerIdentity.Manufacturer, Is.EqualTo(PdIdentity.Manufacturer));
            Assert.That(progress.Reports, Is.Not.Empty, "Pairing should report progress");
            Assert.That(progress.Reports[^1].Stage, Is.EqualTo(PairingStage.Completed));
            Assert.That(progress.Reports[^1].Fraction, Is.EqualTo(1.0));
            Assert.That(progress.Reports.Select(p => p.Fraction), Is.Ordered, "Fraction should be monotonic");
        });
    }

    private sealed class PairingProgressCollector : IProgress<PairingProgress>
    {
        public System.Collections.Generic.List<PairingProgress> Reports { get; } = new();

        public void Report(PairingProgress value) => Reports.Add(value);
    }

    [Test]
    public async Task Pairing_ThenOSDP3WithDerivedKey_EstablishesEncryptedChannel()
    {
        var demoCa = CertificateAuthority.Demo();
        byte[] pdScbk = null;
        var pdConfig = BuildPdConfig(demoCa, scbk =>
        {
            pdScbk = scbk;
            return true;
        });

        PairingResult result;
        await using (var pairingHarness = await Harness.StartCleartextPairingDevice(_loggerFactory, pdConfig))
        {
            result = await pairingHarness.Panel.PairDevice(pairingHarness.ConnectionId, pairingHarness.Address,
                BuildAcuConfig(demoCa), timeout: TimeSpan.FromSeconds(20));
        }

        Assert.That(result.Scbk, Is.EqualTo(pdScbk));

        // The derived SCBK drives the standard symmetric OSDP 3 handshake on a fresh connection.
        await using var secureHarness = await Harness.StartOSDP3Device(_loggerFactory, result.Scbk);
        var capabilities = await secureHarness.Panel.DeviceCapabilities(secureHarness.ConnectionId,
            secureHarness.Address);

        Assert.That(capabilities, Is.Not.Null, "Encrypted OSDP 3 command should succeed with the paired key");
    }

    [Test]
    public async Task Pairing_ThenOSDP3OnSameConnection_EstablishesInPlaceWithoutReconnect()
    {
        // The live scenario: pair, then switch to OSDP 3 on the SAME connection. The PD activates the
        // derived key on its running channel in place (no reconnect), so the ACU's OSDP 3 handshake
        // establishes deterministically.
        var demoCa = CertificateAuthority.Demo();
        byte[] pdScbk = null;
        var pdConfig = BuildPdConfig(demoCa, scbk =>
        {
            pdScbk = scbk;
            return true;
        });

        await using var harness = await Harness.StartCleartextPairingDevice(_loggerFactory, pdConfig);

        var result = await harness.Panel.PairDevice(harness.ConnectionId, harness.Address,
            BuildAcuConfig(demoCa), timeout: TimeSpan.FromSeconds(20));
        Assert.That(result.Scbk, Is.EqualTo(pdScbk));

        // Same connection: switch the ACU to OSDP 3 with the derived key (as the console does).
        harness.Panel.AddDevice(harness.ConnectionId, harness.Address, true, true, result.Scbk,
            SecureChannelVersion.OSDP3);

        // The encrypted OSDP 3 command succeeds once the handshake establishes over the same link.
        OSDP.Net.Model.ReplyData.DeviceCapabilities capabilities = null;
        for (var attempt = 0; attempt < 40 && capabilities == null; attempt++)
        {
            try
            {
                capabilities = await harness.Panel.DeviceCapabilities(harness.ConnectionId, harness.Address);
            }
            catch (Exception)
            {
                await Task.Delay(250);
            }
        }

        Assert.That(capabilities, Is.Not.Null,
            "OSDP 3 should establish in place on the same connection after pairing");
    }

    [Test]
    public async Task Pairing_ThenOSDP3WithFastConnectWindow_EstablishesPromptly()
    {
        // Smoothing the pairing-to-OSDP-3 handoff: a freshly added secure device is not yet "connected",
        // so the bus normally throttles it with a one-second offline back-off between each handshake
        // step, stretching establishment across a couple of seconds. Because pairing just proved the
        // PD is present, the console adds the OSDP 3 device with a fast-connect window so the handshake
        // runs at poll speed instead. This test asserts the encrypted channel comes up quickly.
        var demoCa = CertificateAuthority.Demo();
        byte[] pdScbk = null;
        var pdConfig = BuildPdConfig(demoCa, scbk =>
        {
            pdScbk = scbk;
            return true;
        });

        await using var harness = await Harness.StartCleartextPairingDevice(_loggerFactory, pdConfig);

        var result = await harness.Panel.PairDevice(harness.ConnectionId, harness.Address,
            BuildAcuConfig(demoCa), timeout: TimeSpan.FromSeconds(20));
        Assert.That(result.Scbk, Is.EqualTo(pdScbk));

        // Watch for the secure channel to come up on the paired device.
        var panel = harness.Panel;
        var address = harness.Address;
        var secure = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnStatus(object _, ControlPanel.ConnectionStatusEventArgs e)
        {
            if (e.Address == address && e.IsSecureChannelEstablished) secure.TrySetResult(true);
        }
        panel.ConnectionStatusChanged += OnStatus;

        // Switch to OSDP 3 with the fast-connect window (as the console does after pairing).
        panel.AddDevice(harness.ConnectionId, address, true, true, result.Scbk,
            SecureChannelVersion.OSDP3, skipConnectBackoff: TimeSpan.FromSeconds(3));

        var establishedInTime = await Task.WhenAny(secure.Task, Task.Delay(TimeSpan.FromSeconds(2)))
            == secure.Task;
        panel.ConnectionStatusChanged -= OnStatus;

        // Without the fast-connect window the freshly added device eats a one-second offline back-off
        // between each handshake step; with it the handshake runs at the 200 ms poll cadence, so the
        // secure channel comes up well inside two seconds.
        Assert.That(establishedInTime, Is.True,
            "The fast-connect window should let OSDP 3 establish without the per-step back-off");
    }

    [Test]
    public async Task Pairing_SendsFragmentsWithoutPollsInBetween()
    {
        var demoCa = CertificateAuthority.Demo();
        var commands = new ConcurrentQueue<byte>();
        await using var harness = await Harness.StartCleartextPairingDevice(_loggerFactory,
            BuildPdConfig(demoCa, _ => true), entry =>
            {
                // SOM, address, two length bytes and control come before the command code.
                if (entry.Direction == TraceDirection.Output) commands.Enqueue(entry.Data[5]);
            });

        await harness.Panel.PairDevice(harness.ConnectionId, harness.Address, BuildAcuConfig(demoCa),
            timeout: TimeSpan.FromSeconds(20));

        var sent = commands.ToArray();
        var fragments = sent.Count(code => code == (byte)CommandType.Pair);
        var pollsAfterFragment = sent.Zip(sent.Skip(1)).Count(pair =>
            pair.First == (byte)CommandType.Pair && pair.Second == (byte)CommandType.Poll);

        // One poll follows the last fragment of each message. The margin allows for regular polls that
        // come due when the machine is busy; the regression this guards against is one per fragment.
        Assert.Multiple(() =>
        {
            Assert.That(fragments, Is.GreaterThan(50));
            Assert.That(pollsAfterFragment, Is.LessThan(fragments / 4));
        });
    }

    [Test]
    public async Task Pairing_WhenDeviceNotConfiguredForPairing_IsRejected()
    {
        // Opt-in regression: a symmetric-only device (Pairing == null) must NAK the pairing command.
        await using var harness = await Harness.StartCleartextPairingDevice(_loggerFactory, pairingConfig: null);

        var demoCa = CertificateAuthority.Demo();
        // ReSharper disable AccessToDisposedClosure -- Assert.ThrowsAsync awaits the delegate before disposal
        await Assert.ThrowsAsync<PairingException>(async () => await harness.Panel.PairDevice(harness.ConnectionId,
            harness.Address, BuildAcuConfig(demoCa), timeout: TimeSpan.FromSeconds(5)));
        // ReSharper restore AccessToDisposedClosure
    }

    [Test]
    public async Task Pairing_WhenPersistenceFails_ReportsPersistenceFailedAndDoesNotCommit()
    {
        var demoCa = CertificateAuthority.Demo();
        var pdConfig = BuildPdConfig(demoCa, _ => false); // persistence callback fails

        await using var harness = await Harness.StartCleartextPairingDevice(_loggerFactory, pdConfig);

        // ReSharper disable AccessToDisposedClosure -- Assert.ThrowsAsync awaits the delegate before disposal
        var ex = await Assert.ThrowsAsync<PairingException>(async () => await harness.Panel.PairDevice(
            harness.ConnectionId, harness.Address, BuildAcuConfig(demoCa), timeout: TimeSpan.FromSeconds(20)));
        // ReSharper restore AccessToDisposedClosure
        Assert.That(ex!.Status, Is.EqualTo(PairingStatus.PersistenceFailed));
    }

    [Test]
    public async Task Pairing_WithUnverifiedACU_PairsOnceThenRefusesAnyACU()
    {
        // The PD has no CA certificate for the ACU, so the first ACU pairs and the stored key blocks the rest.
        var readerCa = CertificateAuthority.Create("READER-CA");
        byte[] pdScbk = null;
        var pdConfig = new PairingConfiguration(PairingCredentials.Generate(PdIdentity, readerCa),
            PairingTrustAnchor.ForUnverifiedACU())
        {
            RePairingPolicy = RePairingPolicy.Deny,
            ScbkIsProvisioned = () => pdScbk != null,
            OnScbkEstablished = (result, _) =>
            {
                pdScbk = result.Scbk;
                return Task.FromResult(true);
            }
        };

        await using var harness = await Harness.StartCleartextPairingDevice(_loggerFactory, pdConfig);

        var first = await harness.Panel.PairDevice(harness.ConnectionId, harness.Address, BuildSelfSignedAcuConfig(),
            timeout: TimeSpan.FromSeconds(20));
        Assert.That(first.Scbk, Is.EqualTo(pdScbk));

        // ReSharper disable AccessToDisposedClosure -- Assert.ThrowsAsync awaits the delegate before disposal
        var ex = await Assert.ThrowsAsync<PairingException>(async () => await harness.Panel.PairDevice(
            harness.ConnectionId, harness.Address, BuildSelfSignedAcuConfig(), timeout: TimeSpan.FromSeconds(20)));
        // ReSharper restore AccessToDisposedClosure
        Assert.Multiple(() =>
        {
            Assert.That(ex!.Status, Is.EqualTo(PairingStatus.PolicyRejected));
            Assert.That(pdScbk, Is.EqualTo(first.Scbk), "The stored key must not change");
        });
        return;

        PairingConfiguration BuildSelfSignedAcuConfig() =>
            new(PairingCredentials.GenerateSelfSigned(AcuIdentity), PairingTrustAnchor.FromCa(readerCa));
    }

    [Test]
    public async Task StartListening_WithUnverifiedACUAndRePairingAllowed_Throws()
    {
        var config = new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], 12345))
        {
            Pairing = new PairingConfiguration(PairingCredentials.GenerateSelfSigned(PdIdentity),
                PairingTrustAnchor.ForUnverifiedACU())
        };
        using var device = new TestDevice(config, _loggerFactory);
        var (acuConnection, deviceConnection) = LoopbackOsdpConnection.CreatePair();
        using var listener = new SingleConnectionListener(deviceConnection);

        // ReSharper disable AccessToDisposedClosure -- Assert.ThrowsAsync awaits the delegate before disposal
        await Assert.ThrowsAsync<InvalidOperationException>(async () => await device.StartListening(listener));
        // ReSharper restore AccessToDisposedClosure
        Assert.That(listener.IsRunning, Is.False);
        acuConnection.Dispose();
        deviceConnection.Dispose();
    }

    [Test]
    public async Task SymmetricOnlyOSDP3_WithPreSharedKey_StillEstablishes()
    {
        // Regression: pure AES-256 pre-shared-key OSDP 3 works unchanged.
        var scbk = new byte[32];
        for (var i = 0; i < scbk.Length; i++)
        {
            scbk[i] = (byte)(0x20 + i);
        }

        await using var harness = await Harness.StartOSDP3Device(_loggerFactory, scbk);
        var capabilities = await harness.Panel.DeviceCapabilities(harness.ConnectionId, harness.Address);
        Assert.That(capabilities, Is.Not.Null);
    }

    private static PairingConfiguration BuildAcuConfig(CertificateAuthority ca)
    {
        var credentials = PairingCredentials.Generate(AcuIdentity, ca);
        return new PairingConfiguration(credentials, PairingTrustAnchor.FromCa(ca));
    }

    private static PairingConfiguration BuildPdConfig(CertificateAuthority ca, Func<byte[], bool> persist)
    {
        var credentials = PairingCredentials.Generate(PdIdentity, ca);
        return new PairingConfiguration(credentials, PairingTrustAnchor.FromCa(ca))
        {
            OnScbkEstablished = (result, _) => Task.FromResult(persist(result.Scbk))
        };
    }

    private sealed class Harness : IAsyncDisposable
    {
        private LoopbackOsdpConnection _acuConnection;
        private LoopbackOsdpConnection _deviceConnection;
        private SingleConnectionListener _listener;
        private Device _device;

        internal ControlPanel Panel { get; private set; }
        internal Guid ConnectionId { get; private set; }
        internal byte Address { get; private set; }

        internal static Task<Harness> StartCleartextPairingDevice(ILoggerFactory loggerFactory,
            PairingConfiguration pairingConfig, Action<TraceEntry> tracer = null)
        {
            var config = new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], 12345))
            {
                Address = 0,
                RequireSecurity = false,
                // Pairing targets OSDP 3, so the device runs an (unsecured) OSDP 3 channel using a 32-byte
                // placeholder key until pairing derives and activates the real SCBK in place.
                SecurityKey = new byte[32],
                SecureChannelVersion = SecureChannelVersion.OSDP3,
                Pairing = pairingConfig
            };
            return Start(loggerFactory, config, useSecureChannel: false, securityKey: null,
                SecureChannelVersion.OSDP2, tracer);
        }

        internal static Task<Harness> StartOSDP3Device(ILoggerFactory loggerFactory, byte[] scbk)
        {
            var config = new DeviceConfiguration(new ClientIdentification([0x01, 0x02, 0x03], 12345))
            {
                Address = 0,
                RequireSecurity = true,
                SecurityKey = scbk,
                SecureChannelVersion = SecureChannelVersion.OSDP3
            };
            return Start(loggerFactory, config, useSecureChannel: true, securityKey: scbk, SecureChannelVersion.OSDP3);
        }

        private static async Task<Harness> Start(ILoggerFactory loggerFactory, DeviceConfiguration config,
            bool useSecureChannel, byte[] securityKey, SecureChannelVersion version,
            Action<TraceEntry> tracer = null)
        {
            var harness = new Harness { Address = config.Address };
            (harness._acuConnection, harness._deviceConnection) = LoopbackOsdpConnection.CreatePair();

            harness._device = new TestDevice(config, loggerFactory);
            harness._listener = new SingleConnectionListener(harness._deviceConnection);
            await harness._device.StartListening(harness._listener);

            harness.Panel = new ControlPanel(loggerFactory);
            var online = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            harness.ConnectionId = harness.Panel.StartConnection(harness._acuConnection,
                Bus.DefaultPollInterval, tracer ?? (_ => { }));
            harness.Panel.ConnectionStatusChanged += (_, e) =>
            {
                if (e.ConnectionId == harness.ConnectionId && e.IsConnected)
                {
                    online.TrySetResult(true);
                }
            };

            harness.Panel.AddDevice(harness.ConnectionId, config.Address, true, useSecureChannel, securityKey, version);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await using (cts.Token.Register(() => online.TrySetCanceled()))
            {
                await online.Task;
            }

            return harness;
        }

        public async ValueTask DisposeAsync()
        {
            await (Panel?.Shutdown() ?? Task.CompletedTask);
            await (_device?.StopListening() ?? Task.CompletedTask);
            _device?.Dispose();
            _listener?.Dispose();
            _acuConnection?.Dispose();
            _deviceConnection?.Dispose();
        }
    }
}
