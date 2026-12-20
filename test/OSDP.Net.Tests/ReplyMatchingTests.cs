using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests;

/// <summary>
/// Tests that each call on the control panel gets the reply to its own command, when other commands of the
/// same type are waiting for replies too.
/// </summary>
[TestFixture]
[Category("Unit")]
public class ReplyMatchingTests
{
    private const byte Address = 0;

    private static OutputControls TurnOffOutput(byte outputNumber) =>
        new([new OutputControl(outputNumber, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    /// <summary>
    /// A PD that ACKs the first osdp_OUT and NAKs every one after it.
    /// </summary>
    private static ScriptedPdConnection PdThatAcksOnlyFirstOutputControl()
    {
        bool hasAcked = false;
        return new ScriptedPdConnection(command =>
        {
            if (command.Type != (byte)CommandType.OutputControl) return ScriptedReply.AckTo(command);
            if (hasAcked) return new ScriptedReply(command.Sequence, new Nak(ErrorCode.UnableToProcessCommand));

            hasAcked = true;
            return ScriptedReply.AckTo(command);
        });
    }

    [Test]
    [CancelAfter(15000)]
    public async Task CommandsOfSameType_EachGetTheirOwnReply()
    {
        var pd = PdThatAcksOnlyFirstOutputControl();
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await pd.ConnectOnline(panel, Address);

        var first = panel.OutputControl(connectionId, Address, TurnOffOutput(0));
        var second = panel.OutputControl(connectionId, Address, TurnOffOutput(1));

        Assert.That((await first).Ack, Is.True);
        var exception = await Assert.ThrowsAsync<NackReplyException>(async () => await second,
            "The second command must get the NAK sent in reply to it, not the ACK to the first");
        Assert.That(exception?.Reply.ErrorCode, Is.EqualTo(ErrorCode.UnableToProcessCommand));

        await panel.Shutdown();
    }

    [Test]
    [CancelAfter(15000)]
    public async Task SameCommandObjectSentTwice_EachCallGetsOneReply()
    {
        var pd = PdThatAcksOnlyFirstOutputControl();
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await pd.ConnectOnline(panel, Address);
        var command = TurnOffOutput(0);

        var first = panel.OutputControl(connectionId, Address, command);
        var second = panel.OutputControl(connectionId, Address, command);

        Assert.That((await first).Ack, Is.True);
        var exception = await Assert.ThrowsAsync<NackReplyException>(async () => await second,
            "The second call must wait for the reply to its own send of the command");
        Assert.That(exception?.Reply.ErrorCode, Is.EqualTo(ErrorCode.UnableToProcessCommand));

        await panel.Shutdown();
    }
}
