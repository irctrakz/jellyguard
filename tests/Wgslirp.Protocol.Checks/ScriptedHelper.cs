using System.Text;
using System.Text.Json;
using System.Threading.Channels;

internal sealed class ScriptedHelper : IDisposable
{
    private readonly Channel<byte[]> _replies = Channel.CreateUnbounded<byte[]>();

    public ScriptedHelper(Action<JsonElement, ScriptedHelper> onRequest)
    {
        Input = new RequestSink(bytes =>
        {
            using var json = JsonDocument.Parse(bytes);
            Requests++;
            onRequest(json.RootElement, this);
        });
        Output = new ReplySource(_replies.Reader);
    }

    public Stream Input { get; }
    public Stream Output { get; }
    public int Requests { get; private set; }

    public void Reply(JsonElement frame) => _replies.Writer.TryWrite(Encoding.UTF8.GetBytes(frame.GetRawText() + "\n"));
    public void ReplyBytes(string text) => _replies.Writer.TryWrite(Encoding.UTF8.GetBytes(text));
    public void End() => _replies.Writer.TryComplete();

    public void Dispose()
    {
        End();
        Input.Dispose();
        Output.Dispose();
    }

    private sealed class RequestSink(Action<ReadOnlyMemory<byte>> onRequest) : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onRequest(buffer);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ReplySource(ChannelReader<byte[]> replies) : Stream
    {
        private ReadOnlyMemory<byte> _pending;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_pending.IsEmpty)
            {
                if (!await replies.WaitToReadAsync(cancellationToken) || !replies.TryRead(out var reply))
                {
                    return 0;
                }

                _pending = reply;
            }

            int count = Math.Min(buffer.Length, _pending.Length);
            _pending[..count].CopyTo(buffer);
            _pending = _pending[count..];
            return count;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() => throw new NotSupportedException();
    }
}
