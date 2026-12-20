using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests;

/// <summary>
/// Tests that the commands waiting for a PD survive the ACU resetting the connection while the PD is still
/// answering, and that only a command the PD turned down without acting on it is sent again.
/// </summary>
[TestFixture]
[Category("Unit")]
public class ResetCommandQueueTests
{
    private const byte Address = 0;

    private static readonly OutputControls TurnOffOutput =
        new([new OutputControl(0, OutputControlCode.PermanentStateOffAbortTimedOperation, 0)]);

    private static readonly ReaderBuzzerControl Beep = new(0, ToneCode.Default, 1, 1, 1);

    /// <summary>
    /// A PD that ACKs every command at its SQN, except that it gives the first osdp_OUT the reply chosen.
    /// </summary>
    private static ScriptedPdConnection PdThatAnswersFirstOutputControlWith(
        Func<IncomingMessage, ScriptedReply> firstReply)
    {
        bool hasAnswered = false;
        return new ScriptedPdConnection(command =>
        {
            if (command.Type != (byte)CommandType.OutputControl || hasAnswered)
                return ScriptedReply.AckTo(command);

            hasAnswered = true;
            return firstReply(command);
        });
    }

    /// <summary>
    /// The osdp_OUT and osdp_BUZ commands the PD received, in order.
    /// </summary>
    /// <remarks>
    /// The two commands under test are of different types because the control panel matches a reply to the
    /// command it answers by command type, so two commands of the same type in flight would share a reply.
    /// </remarks>
    private static CommandType[] CommandsUnderTest(ScriptedPdConnection pd) => pd.Commands
        .Select(command => (CommandType)command.Type)
        .Where(type => type is CommandType.OutputControl or CommandType.BuzzerControl)
        .ToArray();

    [Test]
    [CancelAfter(15000)]
    public async Task NakForBadCheckCharactersOnSequenceZero_ResendsCommandThenSendsQueuedCommands()
    {
        var pd = PdThatAnswersFirstOutputControlWith(
            _ => new ScriptedReply(0, new Nak(ErrorCode.BadChecksumOrCrc)));
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await pd.ConnectOnline(panel, Address);

        var first = panel.OutputControl(connectionId, Address, TurnOffOutput);
        var second = panel.ReaderBuzzerControl(connectionId, Address, Beep);

        Assert.That((await first).Ack, Is.True);
        Assert.That(await second, Is.True);
        Assert.That(CommandsUnderTest(pd),
            Is.EqualTo([CommandType.OutputControl, CommandType.OutputControl, CommandType.BuzzerControl]),
            "The turned down command is resent ahead of the command that was queued behind it");

        var commandsAfterReset = pd.Commands.SkipWhile(command => command.Type != (byte)CommandType.OutputControl)
            .Skip(1).ToArray();
        Assert.That(commandsAfterReset.First().Sequence, Is.Zero, "The ACU restarts the connection on SQN zero");

        await panel.Shutdown();
    }

    [Test]
    [CancelAfter(15000)]
    public async Task NakThatResetsConnection_KeepsQueuedCommandsWithoutResending()
    {
        var pd = PdThatAnswersFirstOutputControlWith(
            command => new ScriptedReply(command.Sequence, new Nak(ErrorCode.UnexpectedSequenceNumber)));
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await pd.ConnectOnline(panel, Address);

        var first = panel.OutputControl(connectionId, Address, TurnOffOutput);
        var second = panel.ReaderBuzzerControl(connectionId, Address, Beep);

        var exception = await Assert.ThrowsAsync<NackReplyException>(async () => await first);
        Assert.That(exception.Reply.ErrorCode, Is.EqualTo(ErrorCode.UnexpectedSequenceNumber));
        Assert.That(await second, Is.True, "The queued command is sent after the reset");
        Assert.That(CommandsUnderTest(pd), Is.EqualTo([CommandType.OutputControl, CommandType.BuzzerControl]),
            "A NAKed command reaches its caller, not the PD again");

        await panel.Shutdown();
    }

    private static ReplyTracker ReplyOnSequenceZero(CommandData command, PayloadData reply)
    {
        var issuingCommand = new OutgoingMessage(Address, new Control(2, true, false), command);
        var replyBytes = new OutgoingMessage(Address | 0x80, new Control(0, true, false), reply)
            .BuildMessage(null);

        // Skip the leading mark byte
        return new ReplyTracker(Guid.NewGuid(),
            new IncomingMessage(replyBytes.AsSpan(1), new ACUMessageSecureChannel()), issuingCommand,
            new DeviceProxy(Address, true, false));
    }

    [Test]
    public void CommandTurnedDownByReset_NakForBadCheckCharacters_IsTheCommand()
    {
        var turnedDown = Bus.CommandTurnedDownByReset(
            ReplyOnSequenceZero(TurnOffOutput, new Nak(ErrorCode.BadChecksumOrCrc)));

        Assert.That(turnedDown, Is.SameAs(TurnOffOutput));
    }

    private static readonly object[] RepliesThatMayHaveBeenActedOn =
    [
        new object[] { "ACK", new Ack() },
        new object[] { "NAK 0x06", new Nak(ErrorCode.CommunicationSecurityNotMet) },
        new object[] { "NAK 0x04", new Nak(ErrorCode.UnexpectedSequenceNumber) }
    ];

    [TestCaseSource(nameof(RepliesThatMayHaveBeenActedOn))]
    public void CommandTurnedDownByReset_OtherReply_IsNone(string description, PayloadData reply)
    {
        Assert.That(Bus.CommandTurnedDownByReset(ReplyOnSequenceZero(TurnOffOutput, reply)), Is.Null,
            description);
    }

    private static readonly object[] CommandsTheRestartedConnectionSends =
    [
        new object[] { "osdp_POLL", new NoPayloadCommandData(CommandType.Poll) },
        new object[] { "osdp_CHLNG", new SecurityInitialization(new byte[8], false) },
        new object[] { "osdp_SCRYPT", new ServerCryptogramData(new byte[16], false) }
    ];

    [TestCaseSource(nameof(CommandsTheRestartedConnectionSends))]
    public void CommandTurnedDownByReset_CommandTheRestartedConnectionSends_IsNone(
        string description, CommandData command)
    {
        Assert.That(Bus.CommandTurnedDownByReset(
            ReplyOnSequenceZero(command, new Nak(ErrorCode.BadChecksumOrCrc))), Is.Null, description);
    }
}
