using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests;

/// <summary>
/// Tests for the ACU resending a command that the PD answered with osdp_NAK 0x01, meaning the PD
/// received it with bad check characters (OSDP v2.2.2 subclause 5.8).
/// </summary>
[TestFixture]
[Category("Unit")]
public class CheckCharacterErrorRetryTests
{
    private const byte Address = 0;

    private static readonly OutputControls TurnOffOutput =
        new([new OutputControl(0, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    /// <summary>
    /// A PD that ACKs every command at its SQN, except that it answers the first osdp_OUT commands with
    /// osdp_NAK 0x01, as if line noise had damaged them.
    /// </summary>
    private static ScriptedPdConnection PdThatNaksOutputControl(int naksBeforeAck)
    {
        int naksSent = 0;
        return new ScriptedPdConnection(command =>
        {
            if (command.Type != (byte)CommandType.OutputControl || naksSent >= naksBeforeAck)
                return ScriptedReply.AckTo(command);

            naksSent++;
            return new ScriptedReply(command.Sequence, new Nak(ErrorCode.BadChecksumOrCrc));
        });
    }

    private static byte[] OutputControlSequences(ScriptedPdConnection pd) => pd.Commands
        .Where(command => command.Type == (byte)CommandType.OutputControl)
        .Select(command => command.Sequence)
        .ToArray();

    [Test]
    [CancelAfter(15000)]
    public async Task AcuResendsCommandWithSameSequence_WhenPdNaksBadCheckCharacters()
    {
        var pd = PdThatNaksOutputControl(naksBeforeAck: 1);
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await pd.ConnectOnline(panel, Address);

        var result = await panel.OutputControl(connectionId, Address, TurnOffOutput);

        Assert.That(result.Ack, Is.True);
        var sequences = OutputControlSequences(pd);
        Assert.That(sequences, Has.Length.EqualTo(2));
        Assert.That(sequences.Distinct(), Has.Exactly(1).Items, "The command must be resent with the same SQN");

        await panel.Shutdown();
    }

    [Test]
    [CancelAfter(15000)]
    public async Task AcuStopsResending_WhenPdKeepsNakingBadCheckCharacters()
    {
        var pd = PdThatNaksOutputControl(naksBeforeAck: int.MaxValue);
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await pd.ConnectOnline(panel, Address);

        var exception = await Assert.ThrowsAsync<NackReplyException>(
            async () => await panel.OutputControl(connectionId, Address, TurnOffOutput));

        Assert.That(exception.Reply.ErrorCode, Is.EqualTo(ErrorCode.BadChecksumOrCrc));
        Assert.That(OutputControlSequences(pd), Has.Length.EqualTo(3), "The command is sent once and resent twice");

        await panel.Shutdown();
    }
}
