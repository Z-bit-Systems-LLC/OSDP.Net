using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Tests.IntegrationTests;
using OSDP.Net.Tracing;

namespace OSDP.Net.Tests.Tracing;

/// <summary>
/// Tests that the spy, given only the key the trace starts with, follows a key set by osdp_KEYSET into the
/// secure channel session that the ACU starts with it.
/// </summary>
[TestFixture]
[Category("Integration")]
public class MessageSpyKeySetTest : IntegrationTestFixtureBase
{
    private static readonly byte[] NewOSDP2Key =
        [0xF0, 0xE1, 0xD2, 0xC3, 0xB4, 0xA5, 0x96, 0x87, 0x78, 0x69, 0x5A, 0x4B, 0x3C, 0x2D, 0x1E, 0x0F];

    private static readonly byte[] NewOSDP3Key =
    [
        0xF0, 0xE1, 0xD2, 0xC3, 0xB4, 0xA5, 0x96, 0x87, 0x78, 0x69, 0x5A, 0x4B, 0x3C, 0x2D, 0x1E, 0x0F,
        0x0F, 0x1E, 0x2D, 0x3C, 0x4B, 0x5A, 0x69, 0x78, 0x87, 0x96, 0xA5, 0xB4, 0xC3, 0xD2, 0xE1, 0xF0
    ];

    [TestCase(SecureChannelVersion.OSDP2)]
    [TestCase(SecureChannelVersion.OSDP3)]
    public async Task Spy_DecodesTheSessionStartedWithTheKeySetKey(SecureChannelVersion version)
    {
        bool isOSDP3 = version == SecureChannelVersion.OSDP3;
        var currentKey = isOSDP3 ? IntegrationConsts.OSDP3SCBK : IntegrationConsts.NonDefaultSCBK;
        var keySet = isOSDP3
            ? new EncryptionKeyConfiguration(KeyType.SecureChannelBaseKeyAes256, NewOSDP3Key)
            : new EncryptionKeyConfiguration(KeyType.SecureChannelBaseKey, NewOSDP2Key);
        var trace = new ConcurrentQueue<byte[]>();

        await StartSecureSession(version, currentKey, panel => panel.Tracer = entry => trace.Enqueue(entry.Data));
        var newSession = NewSecureSessionStarted();
        Assert.That(await TargetPanel.EncryptionKeySet(ConnectionId, DeviceAddress, keySet), Is.True);
        await AssertCompletes(newSession, "The ACU must start a new secure channel session with the new key");

        // Sends osdp_CAP in the new session
        await AssertPanelToDeviceCommsAreHealthy();

        var spy = new MessageSpy(currentKey);
        var packets = trace.Select(spy.ParsePacket).ToList();

        int keySetIndex = packets.FindIndex(packet => packet.CommandType == CommandType.KeySet);
        Assert.That(keySetIndex, Is.GreaterThanOrEqualTo(0), "The spy must decode the osdp_KEYSET");
        Assert.That(
            packets.Skip(keySetIndex).Any(packet => packet.ReplyType == ReplyType.PdCapabilitiesReport &&
                                                     packet.ParsePayloadData() is Net.Model.ReplyData.DeviceCapabilities),
            Is.True, "The spy must decode the osdp_PDCAP sent in the session started with the new key");
    }
}
