using System.Linq;
using System.Threading;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Tests.IntegrationTests;

namespace OSDP.Net.Tests;

/// <summary>
/// What an ACU sends to a PD that has not answered the last command in an OSDP 3 session: that command in the
/// same frame, or the handshake of a new session, but never another command.
/// </summary>
[TestFixture]
[Category("Unit")]
public class OSDP3UnansweredCommandTests
{
    private const byte Address = 0;

    private static ReaderBuzzerControl Beep() => new(0, ToneCode.Default, 1, 1, 1);

    [Test]
    public void RetriedCommand_IsSentInSameFrame()
    {
        var proxy = ProxyInSession();
        proxy.SendCommand(Beep());
        var first = SendNext(proxy);

        Assert.That(proxy.RetryCommand(first.Command), Is.True);

        Assert.That(proxy.NeedsNewSession, Is.False);
        Assert.That(SendNext(proxy).Frame, Is.EqualTo(first.Frame));
    }

    [Test]
    public void CommandOutOfRetries_NeedsNewSession()
    {
        var proxy = ProxyInSession();
        proxy.SendCommand(Beep());
        var command = SendNext(proxy).Command;

        UseUpRetries(proxy, command);

        Assert.That(proxy.NeedsNewSession, Is.True);
    }

    [Test]
    public void WithdrawnCommand_NeedsNewSessionInsteadOfRetry()
    {
        var proxy = ProxyInSession();
        var giveUp = new CancellationTokenSource();
        proxy.SendCommand(Beep(), giveUp.Token);
        Assert.That(proxy.RetryCommand(SendNext(proxy).Command), Is.True);

        giveUp.Cancel();

        Assert.That(proxy.NeedsNewSession, Is.True);
    }

    [Test]
    public void PollOutOfRetries_IsStillSentInSameFrameAheadOfQueuedCommand()
    {
        var proxy = ProxyInSession();
        var poll = SendNext(proxy);
        var queued = Beep();
        proxy.SendCommand(queued);

        UseUpRetries(proxy, poll.Command);

        Assert.That(proxy.NeedsNewSession, Is.False);
        Assert.That(SendNext(proxy).Frame, Is.EqualTo(poll.Frame));

        proxy.ValidReplyHasBeenReceived(proxy.MessageControl.Sequence);

        Assert.That(SendNext(proxy).Command, Is.SameAs(queued));
    }

    [Test]
    public void CommandRetriedAfterBusy_IsEncryptedAgain()
    {
        var proxy = ProxyInSession();
        proxy.SendCommand(Beep());
        var first = SendNext(proxy);

        proxy.RetryCommand(first.Command, isBusyRetry: true);
        var second = SendNext(proxy);

        Assert.That(second.Command, Is.SameAs(first.Command));
        Assert.That(second.Frame, Is.Not.EqualTo(first.Frame));
    }

    [Test]
    public void AnsweredCommand_IsFollowedByNextOne()
    {
        var proxy = ProxyInSession();
        proxy.SendCommand(Beep());
        SendNext(proxy);

        proxy.ValidReplyHasBeenReceived(proxy.MessageControl.Sequence);

        Assert.That(proxy.HasUnansweredCommand, Is.False);
        Assert.That(proxy.NeedsNewSession, Is.False);
        Assert.That(SendNext(proxy).Command.Code, Is.EqualTo((byte)CommandType.Poll));
    }

    [Test]
    public void CommandOutOfRetriesOutsideOSDP3Session_IsFollowedByNextOne()
    {
        var proxy = new DeviceProxy(Address, useCrc: true, useSecureChannel: false);
        proxy.SendCommand(Beep());
        var command = proxy.GetNextCommandData(isPolling: false);
        proxy.BuildFrame(command);

        UseUpRetries(proxy, (CommandData)command.PayloadData);

        Assert.That(proxy.NeedsNewSession, Is.False);
        Assert.That(proxy.GetNextCommandData(isPolling: false).Code, Is.EqualTo((byte)CommandType.Poll));
    }

    private static void UseUpRetries(DeviceProxy proxy, CommandData command)
    {
        while (proxy.RetryCommand(command)) proxy.BuildFrame(proxy.GetNextCommandData(isPolling: true));
    }

    private static (CommandData Command, byte[] Frame) SendNext(DeviceProxy proxy)
    {
        var message = proxy.GetNextCommandData(isPolling: true);
        return ((CommandData)message.PayloadData, proxy.BuildFrame(message));
    }

    private static DeviceProxy ProxyInSession()
    {
        var proxy = new DeviceProxy(Address, useCrc: true, useSecureChannel: true, IntegrationConsts.OSDP3SCBK,
            SecureChannelVersion.OSDP3);
        var acuChannel = (OSDP3ACUMessageSecureChannel)proxy.MessageSecureChannel;
        var clientRandomNumber = Enumerable.Repeat((byte)0xB0, 16).ToArray();

        var pd = new OSDP3SecurityContext(IntegrationConsts.OSDP3SCBK);
        pd.DeriveSessionKeys(acuChannel.ServerRandomNumber, clientRandomNumber);
        acuChannel.InitializeACU(clientRandomNumber,
            pd.ComputeCryptogram(acuChannel.ServerRandomNumber, clientRandomNumber), new byte[8]);
        acuChannel.Establish();
        proxy.MessageControl.IncrementSequence(proxy.MessageControl.Sequence);

        return proxy;
    }
}
