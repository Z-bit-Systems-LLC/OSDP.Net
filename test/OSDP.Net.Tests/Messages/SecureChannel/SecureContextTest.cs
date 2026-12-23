using System;
using NUnit.Framework;
using OSDP.Net.Messages.SecureChannel;

namespace OSDP.Net.Tests.Messages.SecureChannel
{
    [TestFixture]
    [Category("Unit")]
    public class SecureContextTest
    {
        [Test]
        public void IsDefaultKeyProperlySet()
        {
            var defaultKey = "0123456789:;<=>?"u8.ToArray();
            var nonDefaultKey = "0123-Bob-9:;<=>?"u8.ToArray();

            Assert.Multiple(() =>
            {
                Assert.That(new SecurityContext().IsUsingDefaultKey, Is.True, "default constructor");
                Assert.That(new SecurityContext(SecurityContext.DefaultKey).IsUsingDefaultKey, Is.True, "with static def key");
                Assert.That(new SecurityContext(defaultKey).IsUsingDefaultKey, Is.True, "with local def key");
                Assert.That(new SecurityContext(nonDefaultKey).IsUsingDefaultKey, Is.False, "non-def key");
            });
        }

        [Test]
        public void InitialRMac_IsTheOneInTheSpecificationExample()
        {
            // Values from the example session with SCBK-D in OSDP v2.2.2 Annex E
            var context = new SecurityContext(SecurityContext.DefaultKey);
            Convert.FromHexString("B0B1B2B3B4B5B6B7").CopyTo(context.ServerRandomNumber, 0);
            context.InitializeACU(Convert.FromHexString("A0A1A2A3A4A5A6A7"),
                Convert.FromHexString("FDE5D2F428EC16312471EA3C02BD7796"));

            var initialRMac = context.GenerateInitialRMac(context.ServerCryptogram);

            Assert.That(Convert.ToHexString(initialRMac), Is.EqualTo("B2A30057EB98BA2229EC1F875662B524"));
        }

        [Test]
        public void UpdateSecurityKey_SwapsKeyWithoutTearingDownSession()
        {
            var nonDefaultKey = "0123-Bob-9:;<=>?"u8.ToArray();
            var context = new SecurityContext(SecurityContext.DefaultKey)
            {
                IsSecurityEstablished = true,
                Enc = new byte[16],
                RMac = new byte[16]
            };

            // Re-key (as happens when a KEYSET is observed on an established channel)
            context.UpdateSecurityKey(nonDefaultKey);

            Assert.Multiple(() =>
            {
                Assert.That(context.IsUsingDefaultKey, Is.False, "IsUsingDefaultKey reflects the new key");
                using var cypher = context.CreateCypher(true);
                Assert.That(cypher.Key, Is.EqualTo(nonDefaultKey), "session key derivation uses the new key");
                Assert.That(context.IsSecurityEstablished, Is.True, "existing session is not torn down");
            });
        }

        [Test]
        public void UpdateSecurityKey_NullKeyIsNoOp()
        {
            var context = new SecurityContext(SecurityContext.DefaultKey);

            context.UpdateSecurityKey(null);

            using var cypher = context.CreateCypher(true);
            Assert.Multiple(() =>
            {
                Assert.That(context.IsUsingDefaultKey, Is.True);
                // ReSharper disable once AccessToDisposedClosure -- Assert.Multiple invokes synchronously before disposal
                Assert.That(cypher.Key, Is.EqualTo(SecurityContext.DefaultKey));
            });
        }
    }
}
