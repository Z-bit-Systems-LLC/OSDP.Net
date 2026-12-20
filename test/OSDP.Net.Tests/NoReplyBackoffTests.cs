using System;
using NUnit.Framework;

namespace OSDP.Net.Tests;

/// <summary>
/// Tests for when a PD that has stopped answering is sent its next command: a command is tried 3 times at
/// the poll rate, then the PD is sent one command a second, and one every 5 seconds once it has not
/// answered for 8 seconds.
/// </summary>
[TestFixture]
[Category("Unit")]
public class NoReplyBackoffTests
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    // Rounded to a whole tick, so that the times compared at the boundaries are exact
    private static DateTime At(double seconds) =>
        Start.AddTicks((long)Math.Round(seconds * TimeSpan.TicksPerSecond));

    /// <summary>
    /// A PD that answered at the start, then did not answer the commands sent at the times given.
    /// </summary>
    private static NoReplyBackoff PdThatStoppedAnswering(params double[] unansweredAt)
    {
        var backoff = new NoReplyBackoff();
        backoff.ReplyReceived(Start);
        foreach (var seconds in unansweredAt)
        {
            backoff.NoReplyReceived(At(seconds));
        }

        return backoff;
    }

    [Test]
    public void PdThatAnswers_IsNotHeldBack()
    {
        var backoff = PdThatStoppedAnswering();

        Assert.That(backoff.IsHoldingBack(Start), Is.False);
    }

    [Test]
    public void CommandAndItsResends_AreSentAtThePollRate()
    {
        var backoff = PdThatStoppedAnswering(0.2, 0.4);

        Assert.That(backoff.IsHoldingBack(At(0.4)), Is.False, "The third try is not held back");
    }

    [Test]
    public void AfterThreeUnansweredTries_PdIsSentOneCommandASecond()
    {
        var backoff = PdThatStoppedAnswering(0.2, 0.4, 0.6);

        Assert.That(backoff.IsHoldingBack(At(1.5)), Is.True);
        Assert.That(backoff.IsHoldingBack(At(1.6)), Is.False);
    }

    [Test]
    public void PdThatHasNotAnsweredForEightSeconds_IsSentOneCommandEveryFiveSeconds()
    {
        var backoff = PdThatStoppedAnswering(0.2, 0.4, 0.6, 1.6, 2.6, 3.6, 4.6, 5.6, 6.6, 7.6);

        Assert.That(backoff.IsHoldingBack(At(7.9)), Is.True, "Not offline yet, so the next command is due at 8.6");
        Assert.That(backoff.IsHoldingBack(At(8.6)), Is.True, "Offline since 8, so the next command is due at 12.6");
        Assert.That(backoff.IsHoldingBack(At(12.5)), Is.True);
        Assert.That(backoff.IsHoldingBack(At(12.6)), Is.False);
    }

    [Test]
    public void PdThatHasNeverAnswered_IsOfflineEightSecondsAfterItsFirstUnansweredCommand()
    {
        var backoff = new NoReplyBackoff();
        for (int second = 0; second <= 7; second++)
        {
            backoff.NoReplyReceived(At(second));
        }

        Assert.That(backoff.IsHoldingBack(At(7.9)), Is.True);
        Assert.That(backoff.IsHoldingBack(At(8)), Is.True, "Offline since 8, so the next command is due at 12");
        Assert.That(backoff.IsHoldingBack(At(12)), Is.False);
    }

    [Test]
    public void Reply_EndsTheSlowdown()
    {
        var backoff = PdThatStoppedAnswering(0.2, 0.4, 0.6, 1.6, 2.6, 3.6, 4.6, 5.6, 6.6, 7.6, 12.6);

        backoff.ReplyReceived(At(17.6));
        backoff.NoReplyReceived(At(17.8));
        backoff.NoReplyReceived(At(18));

        Assert.That(backoff.IsHoldingBack(At(18)), Is.False,
            "The commands after the reply are tried at the poll rate again");
    }
}
