using System.Linq;
using NUnit.Framework;

namespace OSDP.Net.Tests.Messages.SecureChannel;

/// <summary>
/// Compiled only when CryptoLibrary is not BouncyCastle. The rest of the test suite covers secure
/// channel itself with whichever crypto library was selected.
/// </summary>
[TestFixture]
[Category("Unit")]
public class PlatformCryptoTest
{
    [Test]
    public void Library_DoesNotReferenceBouncyCastle()
    {
        var references = typeof(ControlPanel).Assembly.GetReferencedAssemblies().Select(name => name.Name);

        Assert.That(references, Has.None.StartsWith("BouncyCastle"));
    }
}
