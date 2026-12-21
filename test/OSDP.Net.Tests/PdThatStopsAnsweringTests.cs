using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests;

/// <summary>
/// Tests that the ACU sends fewer commands to a PD that has stopped answering: each command is tried 3 times
/// at the poll rate, then the PD is sent one command a second until it is offline, and then one every 5
/// seconds. These run in real time, since the polling loop reads the clock.
/// </summary>
/// <remarks>
/// They check the production offline threshold, which <see cref="TestTimingSetup"/> shortens for the other
/// tests. The threshold is shared by the whole process, so these run on their own.
/// </remarks>
[TestFixture]
[Category("Unit")]
[NonParallelizable]
public class PdThatStopsAnsweringTests
{
    private const byte Address = 0;

    [OneTimeSetUp]
    public void UseProductionOfflineThreshold() =>
        ConnectionTiming.OfflineThreshold = ConnectionTiming.DefaultOfflineThreshold;

    [OneTimeTearDown]
    public void UseTestOfflineThreshold() =>
        ConnectionTiming.OfflineThreshold = TestTimingSetup.OfflineThreshold;

    /// <summary>
    /// A PD that ACKs each command until it is told to stop answering, and records when each command arrives.
    /// </summary>
    private sealed class PdThatCanStopAnswering
    {
        private volatile bool _isAnswering = true;

        public PdThatCanStopAnswering()
        {
            Connection = new ScriptedPdConnection(Answer) { ReplyTimeout = TimeSpan.FromMilliseconds(100) };
        }

        public ScriptedPdConnection Connection { get; }

        public ConcurrentQueue<DateTime> AnsweredAt { get; } = new();

        public ConcurrentQueue<DateTime> UnansweredAt { get; } = new();

        public void StopAnswering() => _isAnswering = false;

        public void StartAnswering() => _isAnswering = true;

        private ScriptedReply Answer(IncomingMessage command)
        {
            if (!_isAnswering)
            {
                UnansweredAt.Enqueue(DateTime.UtcNow);
                return null;
            }

            AnsweredAt.Enqueue(DateTime.UtcNow);
            return ScriptedReply.AckTo(command);
        }
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan timeout, string waitingFor)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!condition())
        {
            if (stopwatch.Elapsed > timeout) Assert.Fail($"Timed out waiting for {waitingFor}");
            await Task.Delay(20);
        }
    }

    private static TimeSpan[] Gaps(DateTime[] times) =>
        times.Zip(times.Skip(1), (earlier, later) => later - earlier).ToArray();

    [Test]
    [CancelAfter(15000)]
    public async Task PdThatStopsAnswering_IsTriedThreeTimesAtThePollRate_ThenSentOneCommandASecond()
    {
        var pd = new PdThatCanStopAnswering();
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        await pd.Connection.ConnectOnline(panel, Address);

        pd.StopAnswering();
        await WaitUntil(() => pd.UnansweredAt.Count >= 5, TimeSpan.FromSeconds(6), "five unanswered commands");

        var unansweredAt = pd.UnansweredAt.Take(5).ToArray();
        Assert.That(unansweredAt[2] - unansweredAt[0], Is.LessThan(TimeSpan.FromSeconds(1)),
            "The command and its two resends are sent at the poll rate");
        Assert.That(Gaps(unansweredAt).Skip(2),
            Is.All.InRange(TimeSpan.FromMilliseconds(950), TimeSpan.FromSeconds(2)),
            "After that, one command a second");

        await panel.Shutdown();
    }

    [Test]
    [CancelAfter(15000)]
    public async Task PdThatAnswersAgain_IsPolledAtThePollRate()
    {
        var pd = new PdThatCanStopAnswering();
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        await pd.Connection.ConnectOnline(panel, Address);

        pd.StopAnswering();
        await WaitUntil(() => pd.UnansweredAt.Count >= 4, TimeSpan.FromSeconds(6), "four unanswered commands");
        var answeredBefore = pd.AnsweredAt.Count;
        pd.StartAnswering();
        await WaitUntil(() => pd.AnsweredAt.Count >= answeredBefore + 5, TimeSpan.FromSeconds(6),
            "five answered commands");

        var answeredAt = pd.AnsweredAt.Skip(answeredBefore).Take(5).ToArray();
        Assert.That(answeredAt[4] - answeredAt[0], Is.LessThan(TimeSpan.FromSeconds(1.5)),
            "Five polls at the 200 ms poll rate, not one a second");

        await panel.Shutdown();
    }

    [Test]
    [CancelAfter(25000)]
    public async Task PdThatIsOffline_IsSentOneCommandEveryFiveSeconds()
    {
        var pd = new PdThatCanStopAnswering();
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        await pd.Connection.ConnectOnline(panel, Address);

        var offline = new TaskCompletionSource<DateTime>(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.ConnectionStatusChanged += (_, e) =>
        {
            if (!e.IsConnected) offline.TrySetResult(DateTime.UtcNow);
        };

        pd.StopAnswering();
        var completed = await Task.WhenAny(offline.Task, Task.Delay(TimeSpan.FromSeconds(11)));
        Assert.That(completed, Is.SameAs(offline.Task), "The PD should go offline 8 seconds after its last reply");
        var offlineAt = await offline.Task;
        Assert.That(offlineAt - pd.AnsweredAt.Last(),
            Is.InRange(TimeSpan.FromSeconds(7.9), TimeSpan.FromSeconds(9)),
            "The PD goes offline on time, even though its next command is held back");

        // The bus resets the connection as the PD goes offline, so this also checks that the reset does not
        // start the slowdown over
        await WaitUntil(() => pd.UnansweredAt.Count(at => at >= offlineAt) >= 2, TimeSpan.FromSeconds(12),
            "two unanswered commands after the PD went offline");

        var afterOffline = pd.UnansweredAt.Where(at => at >= offlineAt).Take(2).ToArray();
        Assert.That(afterOffline[1] - afterOffline[0],
            Is.InRange(TimeSpan.FromMilliseconds(4950), TimeSpan.FromSeconds(6)));

        await panel.Shutdown();
    }
}
