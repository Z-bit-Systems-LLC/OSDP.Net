using System;

namespace OSDP.Net;

/// <summary>
/// Sends fewer commands to a PD that has stopped answering them, so that a missing PD takes less of the
/// bus. A command is tried 3 times at the poll rate, the most that OSDP v2.2.2 subclause 5.8 recommends.
/// After that the PD is sent one command a second until it has not answered for 8 seconds, when it is
/// offline (subclause 5.7), and then one command every 5 seconds. Any reply from the PD ends the slowdown.
/// </summary>
/// <remarks>
/// The proxies that replace one another when the connection to the PD is reset share it, because a reset
/// does not make the PD answer again.
/// </remarks>
internal sealed class NoReplyBackoff
{
    /// <summary>
    /// The tries of a command at the poll rate: the first send and its resends.
    /// </summary>
    internal const int TriesAtPollRate = DeviceProxy.RetryAmount + 1;

    /// <summary>
    /// The time between commands once a PD has stopped answering, until it is offline.
    /// </summary>
    internal static readonly TimeSpan NotAnsweringInterval = TimeSpan.FromSeconds(1);

    /// <summary>
    /// How long a PD goes without answering before it is offline.
    /// </summary>
    internal static readonly TimeSpan OfflineAfter = TimeSpan.FromSeconds(8);

    /// <summary>
    /// The time between commands to a PD that is offline.
    /// </summary>
    internal static readonly TimeSpan OfflineInterval = TimeSpan.FromSeconds(5);

    private int _unansweredCount;
    private DateTime? _lastReplyAt;
    private DateTime _silentSince;
    private DateTime _lastUnansweredSentAt;

    /// <summary>
    /// Records a reply from the PD, which ends the slowdown.
    /// </summary>
    /// <param name="receivedAt">When the reply was received.</param>
    internal void ReplyReceived(DateTime receivedAt)
    {
        _unansweredCount = 0;
        _lastReplyAt = receivedAt;
    }

    /// <summary>
    /// Records a command that the PD did not answer in time.
    /// </summary>
    /// <param name="sentAt">When the command was sent.</param>
    internal void NoReplyReceived(DateTime sentAt)
    {
        if (_unansweredCount++ == 0)
        {
            // Silent since its last reply, or since this command if it has not replied
            _silentSince = _lastReplyAt ?? sentAt;
        }

        _lastUnansweredSentAt = sentAt;
    }

    /// <summary>
    /// Whether the PD is to be sent nothing yet, because it has stopped answering and its next command is
    /// not due.
    /// </summary>
    /// <param name="now">The current time.</param>
    internal bool IsHoldingBack(DateTime now)
    {
        if (_unansweredCount < TriesAtPollRate) return false;

        var interval = now - _silentSince >= OfflineAfter ? OfflineInterval : NotAnsweringInterval;
        return now < _lastUnansweredSentAt + interval;
    }
}
