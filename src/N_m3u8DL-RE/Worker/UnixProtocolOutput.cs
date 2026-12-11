using System.ComponentModel;
using System.Runtime.InteropServices;

namespace N_m3u8DL_RE.Worker;

// stdout 的描述符由进程持有；此流只负责写入并区分背压和断管。
internal sealed class UnixProtocolOutput(int descriptor) : Stream
{
    private const int Interrupted = 4;
    private static readonly int WouldBlock = OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 35 : 11;
    private const short PollOut = 0x0004;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Flush() { }
    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));
    public override void Write(ReadOnlySpan<byte> buffer) => WriteCore(buffer, CancellationToken.None);
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        // StdioTransport 已在后台执行管道写入；使用同一个超时 token 等待可写。
        WriteCore(buffer.Span, cancellationToken);
        return ValueTask.CompletedTask;
    }

    private void WriteCore(ReadOnlySpan<byte> buffer, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (!buffer.IsEmpty)
        {
            var written = WriteNative(descriptor, ref MemoryMarshal.GetReference(buffer), (nuint)buffer.Length);
            if (written > 0)
            {
                // 非阻塞管道可能只接收了部分字节，下一次必须从剩余部分继续。
                buffer = buffer[(int)written..];
            }
            else if (written < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == WouldBlock)
                {
                    var entry = new PollDescriptor { Descriptor = descriptor, Events = PollOut };
                    // poll 分段等待，使取消和写入超时无需等读端腾出空间。
                    if (Poll(ref entry, 1, 50) < 0)
                    {
                        error = Marshal.GetLastPInvokeError();
                        if (error != Interrupted)
                            throw new IOException(new Win32Exception(error).Message);
                    }
                }
                else if (error != Interrupted)
                {
                    throw new IOException(new Win32Exception(error).Message);
                }
            }
            else
            {
                throw new IOException("No bytes written to Worker stdout.");
            }
            cancellationToken.ThrowIfCancellationRequested();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollDescriptor
    {
        public int Descriptor;
        public short Events;
        public short ReturnedEvents;
    }

    [DllImport("libc", EntryPoint = "write", SetLastError = true)]
    private static extern nint WriteNative(int descriptor, ref byte buffer, nuint count);

    [DllImport("libc", EntryPoint = "poll", SetLastError = true)]
    private static extern int Poll(ref PollDescriptor entry, nuint count, int timeout);
}
