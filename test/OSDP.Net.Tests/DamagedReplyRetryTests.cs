using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests;

/// <summary>
/// Tests for the ACU resending a command to get a reply that arrived with a bad CRC again (OSDP v2.2.2
/// subclause 7.1).
/// </summary>
[TestFixture]
[Category("Unit")]
public class DamagedReplyRetryTests
{
    private const byte Address = 0;

    private static readonly OutputControls TurnOffOutput =
        new([new OutputControl(0, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    /// <summary>
    /// A PD that ACKs every command at its SQN, but whose first replies to osdp_OUT arrive with a bad CRC.
    /// </summary>
    /// <param name="damagedReplies">How many replies arrive damaged.</param>
    /// <param name="readsAsReset">Whether the damaged replies read as being on SQN zero.</param>
    private static ScriptedPdConnection PdWithDamagedRepliesToOutputControl(int damagedReplies,
        bool readsAsReset = false)
    {
        int repliesSent = 0;
        return new ScriptedPdConnection(command =>
        {
            var ack = ScriptedReply.AckTo(command);
            if (command.Type != (byte)CommandType.OutputControl || repliesSent++ >= damagedReplies) return ack;

            return ack with { Sequence = readsAsReset ? (byte)0 : command.Sequence, HasBadCrc = true };
        });
    }

    private static byte[] OutputControlSequences(ScriptedPdConnection pd) => pd.Commands
        .Where(command => command.Type == (byte)CommandType.OutputControl)
        .Select(command => command.Sequence)
        .ToArray();

    [TestCase(false)]
    [TestCase(true)]
    [CancelAfter(15000)]
    public async Task AcuResendsCommandWithSameSequence_WhenReplyIsDamaged(bool readsAsReset)
    {
        var pd = PdWithDamagedRepliesToOutputControl(damagedReplies: 1, readsAsReset);
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await pd.ConnectOnline(panel, Address);

        var result = await panel.OutputControl(connectionId, Address, TurnOffOutput);

        Assert.That(result.Ack, Is.True);
        var sequences = OutputControlSequences(pd);
        Assert.That(sequences, Has.Length.EqualTo(2));
        Assert.That(sequences.Distinct(), Has.Exactly(1).Items, "The command must be resent with the same SQN");
        Assert.That(sequences[0], Is.Not.Zero);

        await panel.Shutdown();
    }

    [Test]
    [CancelAfter(20000)]
    public async Task AcuStopsResending_WhenEveryReplyIsDamaged()
    {
        var pd = PdWithDamagedRepliesToOutputControl(damagedReplies: int.MaxValue);
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await pd.ConnectOnline(panel, Address);

        await Assert.ThrowsAsync<TimeoutException>(
            async () => await panel.OutputControl(connectionId, Address, TurnOffOutput));

        Assert.That(OutputControlSequences(pd), Has.Length.EqualTo(3), "The command is sent once and resent twice");

        await panel.Shutdown();
    }
}
