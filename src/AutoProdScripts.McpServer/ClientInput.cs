namespace AutoProdScripts.McpServer;

/// <summary>
/// STDIN сервера. Сам протокол при закрытии ввода ждёт незаконченные вызовы, а клиента уже нет:
/// поэтому конец ввода сразу сообщается тому, кто их останавливает.
/// </summary>
internal sealed class ClientInput(Stream input, Action closed) : Stream
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // Чтение консоли не отменяется: ждать его отдельно, а поток пула освободится с закрытием ввода.
        var bytes = new byte[buffer.Length];
        var count = 0;
        try
        {
            count = await Task.Run(() => input.Read(bytes, 0, bytes.Length), CancellationToken.None).WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (IOException)
        {
            // Канал оборван — то же, что закрыт.
        }

        bytes.AsSpan(0, count).CopyTo(buffer.Span);
        if (count == 0 && bytes.Length > 0)
            closed();
        return count;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
