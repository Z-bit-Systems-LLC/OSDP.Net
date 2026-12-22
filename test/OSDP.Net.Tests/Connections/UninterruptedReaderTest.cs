using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using OSDP.Net.Connections;

namespace OSDP.Net.Tests.Connections;

[TestFixture]
[Category("Unit")]
public class UninterruptedReaderTest
{
    [Test]
    public async Task BytesThatArriveAfterReadIsGivenUp_GoToNextRead()
    {
        var stream = new SerialStream();
        var reader = new UninterruptedReader(stream);

        await GiveUpRead(reader, 4);
        stream.Arrive(1, 2, 3);

        Assert.That(await Read(reader, 8), Is.EqualTo([1, 2, 3]));
        Assert.That(stream.ReadsStarted, Is.EqualTo(1));
    }

    [Test]
    public async Task ReadGivenUpMoreThanOnce_KeepsItsBytes()
    {
        var stream = new SerialStream();
        var reader = new UninterruptedReader(stream);

        await GiveUpRead(reader, 4);
        await GiveUpRead(reader, 1);
        stream.Arrive(1, 2);

        Assert.That(await Read(reader, 8), Is.EqualTo([1, 2]));
    }

    [Test]
    public async Task NextReadIsSmaller_RestGoesToTheOneAfter()
    {
        var stream = new SerialStream();
        var reader = new UninterruptedReader(stream);

        await GiveUpRead(reader, 4);
        stream.Arrive(1, 2, 3);

        Assert.That(await Read(reader, 1), Is.EqualTo([1]));
        Assert.That(await Read(reader, 4), Is.EqualTo([2, 3]));
    }

    [Test]
    public async Task ReadThatStreamCanceled_IsStartedAgain()
    {
        var stream = new SerialStream { CanCancelReads = true };
        var reader = new UninterruptedReader(stream);
        using var timeout = new CancellationTokenSource();

        var read = reader.ReadAsync(new byte[4], timeout.Token);
        await timeout.CancelAsync();
        Assert.That(async () => await read, Throws.InstanceOf<Exception>());

        var next = Read(reader, 4);
        stream.Arrive(1, 2);

        Assert.That(await next, Is.EqualTo([1, 2]));
    }

    [Test]
    public async Task StreamThatFails_FailsTheRead()
    {
        var stream = new SerialStream();
        var reader = new UninterruptedReader(stream);

        await GiveUpRead(reader, 4);
        stream.Fail();

        Assert.That(async () => await Read(reader, 4), Throws.InstanceOf<IOException>());
    }

    private static async Task GiveUpRead(UninterruptedReader reader, int size)
    {
        try
        {
            await reader.ReadAsync(new byte[size], new CancellationToken(canceled: true));
        }
        catch (TimeoutException)
        {
            return;
        }

        Assert.Fail("The read did not time out");
    }

    private static async Task<byte[]> Read(UninterruptedReader reader, int size)
    {
        var buffer = new byte[size];
        int count = await reader.ReadAsync(buffer, CancellationToken.None);
        return buffer[..count];
    }

    /// <summary>
    /// A stream that, like the one of a serial port on Windows, ignores the token of a read.
    /// </summary>
    private sealed class SerialStream : Stream
    {
        private TaskCompletionSource<int> _read;
        private byte[] _buffer;
        private bool _hasFailed;

        public bool CanCancelReads { get; init; }
        public int ReadsStarted { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public void Arrive(params byte[] received)
        {
            received.CopyTo(_buffer, 0);
            _read.SetResult(received.Length);
        }

        public void Fail()
        {
            _hasFailed = true;
            _read.SetException(new IOException());
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            if (_hasFailed) throw new IOException();

            var read = new TaskCompletionSource<int>();
            if (CanCancelReads) cancellationToken.Register(() => read.TrySetCanceled(cancellationToken));

            ReadsStarted++;
            _buffer = buffer;
            _read = read;
            return read.Task;
        }

        public override void Flush() => throw new NotSupportedException();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
