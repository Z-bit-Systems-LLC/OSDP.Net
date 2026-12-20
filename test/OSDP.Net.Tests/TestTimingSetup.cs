using System;
using NUnit.Framework;

namespace OSDP.Net.Tests;

/// <summary>
/// Shortens the library's offline threshold once for the whole test run. The threshold is a
/// process-wide static and fixtures run in parallel, so it must not be set and reset per test:
/// one fixture's teardown would restore the 8-second default while another fixture is waiting
/// for a device to go offline.
/// </summary>
[SetUpFixture]
public class TestTimingSetup
{
    /// <summary>
    /// Shortened offline threshold used during tests so offline-detection tests don't wait the
    /// production 8 seconds. Kept comfortably above the library's 1-second offline reconnect backoff
    /// (Bus) so a device does not flicker offline mid-handshake. Offline-timing tests express their
    /// waits relative to this value.
    /// </summary>
    internal static readonly TimeSpan OfflineThreshold = TimeSpan.FromSeconds(2);

    [OneTimeSetUp]
    public void ShortenOfflineThreshold()
    {
        ConnectionTiming.OfflineThreshold = OfflineThreshold;
    }

    [OneTimeTearDown]
    public void RestoreOfflineThreshold()
    {
        ConnectionTiming.OfflineThreshold = ConnectionTiming.DefaultOfflineThreshold;
    }
}
