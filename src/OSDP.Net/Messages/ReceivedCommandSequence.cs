using System;

namespace OSDP.Net.Messages
{
    /// <summary>
    /// Follows the sequence numbers of the commands a PD receives, so that it can tell a repeated command
    /// and one that is out of sequence from the next command (OSDP v2.2.2 Table 2, SQN).
    /// </summary>
    /// <remarks>
    /// There is one sequence for the PD, not one for each address: a command sent to the broadcast address
    /// 0x7F is treated just as if it was sent to the PD's own address (Table 1, ADDR).
    /// </remarks>
    internal class ReceivedCommandSequence
    {
        private const int ControlByteIndex = 4;

        private byte[] _lastCommand;
        private byte[] _lastReply;

        /// <summary>
        /// Gets the reply to send again when the ACU repeats the last command because it did not get the
        /// reply to it.
        /// </summary>
        /// <remarks>
        /// The whole frame is compared. An ACU that gives up on a command can send a different one with the
        /// same sequence number, and the last reply does not answer that one. Sequence number zero is never
        /// a repeat: it forces the PD to discard its last reply and process the command.
        /// </remarks>
        /// <param name="command">The command frame, starting at the start of message byte.</param>
        /// <param name="reply">The frame sent in reply to the last command.</param>
        /// <returns>True if the command is a repeat that has already been replied to.</returns>
        public bool TryGetReplyToRepeat(byte[] command, out byte[] reply)
        {
            reply = _lastReply;
            return reply != null && ExtractSequence(command) != 0 &&
                   command.AsSpan().SequenceEqual(_lastCommand);
        }

        /// <summary>
        /// Whether a command with this sequence number can follow the last one: it is the next number, the
        /// same one again, or zero to start over. Any number can come first, because the PD can start
        /// listening partway through a sequence, such as after osdp_COMSET changes its baud rate.
        /// </summary>
        public bool IsExpected(byte sequence)
        {
            if (sequence == 0 || _lastCommand == null) return true;

            byte lastSequence = ExtractSequence(_lastCommand);
            return sequence == lastSequence || sequence == Control.NextSequence(lastSequence);
        }

        /// <summary>
        /// Records a command that the PD is going to process.
        /// </summary>
        /// <param name="command">The command frame, starting at the start of message byte.</param>
        public void CommandAccepted(byte[] command)
        {
            _lastCommand = command;
            _lastReply = null;
        }

        /// <summary>
        /// Records the reply to the last command accepted, to send again if the ACU repeats the command.
        /// </summary>
        /// <param name="reply">The reply frame as it was written to the connection.</param>
        public void ReplySent(byte[] reply) => _lastReply = reply;

        /// <summary>
        /// Forgets the last command and its reply, so that the next command can have any sequence number.
        /// </summary>
        public void Restart()
        {
            _lastCommand = null;
            _lastReply = null;
        }

        private static byte ExtractSequence(byte[] command) => (byte)(command[ControlByteIndex] & 0x03);
    }
}
