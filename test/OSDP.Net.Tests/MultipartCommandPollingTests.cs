using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using OSDP.Net.Messages;
using OSDP.Net.Messages.SecureChannel;
using OSDP.Net.Model;
using OSDP.Net.Model.CommandData;
using OSDP.Net.Tests.Utilities;

namespace OSDP.Net.Tests;

[TestFixture]
[Category("Unit")]
public class MultipartCommandPollingTests
{
    private const byte Address = 0;
    private const ushort FragmentSize = 16;
    private const int FragmentCount = 40;

    // At low speeds the bus pauses long enough after a reply for the next fragment to be queued in time
    private const int BaudRate = 115200;

    // Regular polls may still come due when the machine is busy. The regression these tests guard
    // against is one poll after every fragment.
    private const int AllowedPolls = FragmentCount / 4;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Test]
    public async Task AuthenticationChallenge_SendsFragmentsWithoutPollsInBetween()
    {
        var response = Enumerable.Range(0, 48).Select(value => (byte)value).ToArray();
        var fragmentsReceived = 0;
        var responseOffset = 0;
        using var connection = new ScriptedPdConnection(command =>
        {
            if (command.Type == (byte)CommandType.AuthenticateChallenge) fragmentsReceived++;

            var isResponseDue = command.Type == (byte)CommandType.Poll && fragmentsReceived == FragmentCount &&
                                responseOffset < response.Length;
            if (!isResponseDue) return ScriptedReply.AckTo(command);

            var fragment = new ChallengeResponse(response, responseOffset, FragmentSize);
            responseOffset += FragmentSize;
            return new ScriptedReply(command.Sequence, fragment);
        }, BaudRate);
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        try
        {
            var connectionId = await connection.ConnectOnline(panel, Address);

            // The algorithm and key bytes travel in front of the challenge
            var challenge = new byte[FragmentSize * FragmentCount - 2];
            var result = await panel.AuthenticationChallenge(connectionId, Address, 0, 0, challenge, FragmentSize,
                Timeout);
            var polls = PollsBetween(connection, CommandType.AuthenticateChallenge);

            Assert.Multiple(() =>
            {
                Assert.That(result, Is.EqualTo(response));
                Assert.That(polls, Is.LessThan(AllowedPolls));
            });
        }
        finally
        {
            await panel.Shutdown();
        }
    }

    [Test]
    public async Task ManufacturerSpecificCommand_SendsFragmentsWithoutPollsInBetween()
    {
        using var connection = new ScriptedPdConnection(ScriptedReply.AckTo, BaudRate);
        var panel = new ControlPanel(NullLoggerFactory.Instance);
        try
        {
            var connectionId = await connection.ConnectOnline(panel, Address);

            // The first data byte is the manufacturer command code, which every fragment repeats
            var result = await panel.ManufacturerSpecificCommand(connectionId, Address,
                new ManufacturerSpecific([0x01, 0x02, 0x03], new byte[1 + FragmentSize * FragmentCount]),
                FragmentSize, Timeout);
            var polls = PollsBetween(connection, CommandType.ManufacturerSpecific);

            Assert.Multiple(() =>
            {
                Assert.That(result.Ack, Is.True);
                Assert.That(polls, Is.LessThan(AllowedPolls));
            });
        }
        finally
        {
            await panel.Shutdown();
        }
    }

    /// <summary>
    /// Counts the polls from the first to the last fragment, after checking that every fragment arrived.
    /// </summary>
    private static int PollsBetween(ScriptedPdConnection connection, CommandType fragmentType)
    {
        var types = connection.Commands.Select(command => command.Type).ToArray();
        Assert.That(types.Count(type => type == (byte)fragmentType), Is.EqualTo(FragmentCount));

        var first = Array.IndexOf(types, (byte)fragmentType);
        var last = Array.LastIndexOf(types, (byte)fragmentType);
        return types[first..last].Count(type => type == (byte)CommandType.Poll);
    }

    private sealed class ChallengeResponse(byte[] response, int offset, int size) : PayloadData
    {
        public override byte Code => (byte)ReplyType.ResponseToChallenge;

        public override ReadOnlySpan<byte> SecurityControlBlock() => SecurityBlock.ReplyMessageWithDataSecurity;

        public override byte[] BuildData() =>
        [
            .. BitConverter.GetBytes((ushort)response.Length), .. BitConverter.GetBytes((ushort)offset),
            .. BitConverter.GetBytes((ushort)size), .. response.AsSpan(offset, size)
        ];
    }
}
