using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Model.ReplyData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests;

/// <summary>
/// Tests that a command is not sent once the caller waiting for its reply has given up on it, so that it
/// cannot reach the PD long after, such as when the PD comes back after an outage.
/// </summary>
[TestFixture]
[Category("Unit")]
public class WithdrawnCommandTests
{
    private const byte Address = 0;

    private static ReaderBuzzerControl Beep() => new(0, ToneCode.Default, 1, 1, 1);

    private static DeviceProxy PlainTextProxy() => new(Address, useCrc: true, useSecureChannel: false);

    [Test]
    public void WithdrawnQueuedCommand_IsSkipped()
    {
        var proxy = PlainTextProxy();
        var giveUp = new CancellationTokenSource();
        var withdrawn = Beep();
        var next = Beep();
        proxy.SendCommand(withdrawn, giveUp.Token);
        proxy.SendCommand(next);

        giveUp.Cancel();

        Assert.That(proxy.GetNextCommandData(isPolling: false).PayloadData, Is.SameAs(next));
        Assert.That(proxy.HasQueuedCommand, Is.False);
    }

    [Test]
    public void QueueHoldingOnlyWithdrawnCommands_HasNoQueuedCommand()
    {
        var proxy = PlainTextProxy();
        var giveUp = new CancellationTokenSource();
        proxy.SendCommand(Beep(), giveUp.Token);

        giveUp.Cancel();

        Assert.That(proxy.HasQueuedCommand, Is.False);
        Assert.That(proxy.GetNextCommandData(isPolling: false).Code, Is.EqualTo((byte)CommandType.Poll));
    }

    [Test]
    public void WithdrawnCommand_IsNotRetried()
    {
        var proxy = PlainTextProxy();
        var giveUp = new CancellationTokenSource();
        var command = Beep();
        proxy.SendCommand(command, giveUp.Token);
        Assert.That(proxy.GetNextCommandData(isPolling: false).PayloadData, Is.SameAs(command));
        Assert.That(proxy.RetryCommand(command), Is.True);

        giveUp.Cancel();

        Assert.That(proxy.GetNextCommandData(isPolling: false).Code, Is.EqualTo((byte)CommandType.Poll));
    }

    [Test]
    public void InterruptedCommand_IsResentAfterReset_UntilWithdrawn()
    {
        var giveUp = new CancellationTokenSource();
        var command = Beep();
        var replaced = PlainTextProxy();
        replaced.SendCommand(command, giveUp.Token);
        Assert.That(replaced.GetNextCommandData(isPolling: false).PayloadData, Is.SameAs(command));

        var kept = PlainTextProxy();
        kept.TakeOverCommands(replaced, command);
        var withdrawn = PlainTextProxy();
        withdrawn.TakeOverCommands(replaced, command);

        Assert.That(kept.GetNextCommandData(isPolling: false).PayloadData, Is.SameAs(command));
        giveUp.Cancel();
        Assert.That(withdrawn.HasQueuedCommand, Is.False);
        Assert.That(withdrawn.GetNextCommandData(isPolling: false).Code, Is.EqualTo((byte)CommandType.Poll));
    }

    /// <summary>
    /// The PD turns down an osdp_ID with an osdp_NAK 0x01 on SQN zero, which resets the connection and keeps
    /// the osdp_ID to send again, then stops answering. Its callers give up while it is silent, so when it
    /// answers again neither that osdp_ID nor one queued after the reset may reach it.
    /// </summary>
    [Test]
    [CancelAfter(20000)]
    public async Task CommandsGivenUpWhilePdIsSilent_AreNotSentWhenItAnswersAgain()
    {
        using var pdIsSilent = new ManualResetEventSlim(false);
        bool hasTurnedDownIdReport = false;
        var pd = new ScriptedPdConnection(command =>
        {
            if (pdIsSilent.IsSet) return null;
            if (command.Type != (byte)CommandType.IdReport || hasTurnedDownIdReport)
                return ScriptedReply.AckTo(command);

            hasTurnedDownIdReport = true;
            pdIsSilent.Set();
            return new ScriptedReply(0, new Nak(ErrorCode.BadChecksumOrCrc));
        }) { ReplyTimeout = TimeSpan.FromMilliseconds(200) };
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        var connectionId = await pd.ConnectOnline(panel, Address);

        using (var giveUp = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
        {
            var interrupted = panel.IdReport(connectionId, Address, giveUp.Token);
            pdIsSilent.Wait(TimeSpan.FromSeconds(5));
            var queued = panel.IdReport(connectionId, Address, giveUp.Token);

            await Assert.CatchAsync<OperationCanceledException>(async () => await interrupted);
            await Assert.CatchAsync<OperationCanceledException>(async () => await queued);
        }

        var backOnline = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.ConnectionStatusChanged += (_, e) =>
        {
            if (e.IsConnected) backOnline.TrySetResult(true);
        };
        int commandsWhileSilent = pd.Commands.Count;
        pdIsSilent.Reset();

        Assert.That(await Task.WhenAny(backOnline.Task, Task.Delay(10000)), Is.SameAs(backOnline.Task),
            "Device should come back online");
        Assert.That(await panel.ReaderBuzzerControl(connectionId, Address, Beep()), Is.True);
        var commandsSinceSilence = pd.Commands.Skip(commandsWhileSilent).Select(command => command.Type).ToArray();

        Assert.That(commandsSinceSilence, Does.Not.Contain((byte)CommandType.IdReport));
        Assert.That(commandsSinceSilence, Does.Contain((byte)CommandType.BuzzerControl));

        await panel.Shutdown();
    }
}
