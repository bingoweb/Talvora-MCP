namespace Talvora.Shared;

internal sealed class TailingFileStream(string path, Func<bool> runnerExited) : Stream
{
    private readonly PeriodicTimer _timer = new(TimeSpan.FromMilliseconds(50));
    private FileStream? _file;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override async ValueTask<int> ReadAsync(
        Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (buffer.IsEmpty) { return 0; }
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var exited = runnerExited();
            if (_file is null)
            {
                try
                {
                    _file = new FileStream(path, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete, bufferSize: 64 * 1024,
                        useAsync: true);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    if (exited) { return 0; }
                }
            }

            if (_file is not null)
            {
                var read = await _file.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read > 0 || exited) { return read; }
            }

            await _timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _file?.Dispose();
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}
