using System.Net;
using System.Net.Sockets;
using N_m3u8DL_RE.Worker;

namespace N_m3u8DL_RE.Tests.Worker;

public sealed class UnixProtocolOutputTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NonBlockingOutputHandlesBackpressure(bool cancel)
    {
        if (OperatingSystem.IsWindows())
            return;

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var sender = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp)
        {
            SendBufferSize = 4096, NoDelay = true
        };
        await sender.ConnectAsync(listener.LocalEndpoint, deadline.Token);
        using var receiver = await listener.AcceptSocketAsync(deadline.Token);
        receiver.ReceiveBufferSize = 65536;
        sender.Blocking = false;
        using var input = new NetworkStream(receiver);
        using var output = new UnixProtocolOutput(sender.Handle.ToInt32());
        var expected = new byte[2 * 1024 * 1024];
        new Random(0).NextBytes(expected);
        var received = new byte[expected.Length];
        var write = Task.Run(async () => await output.WriteAsync(expected, stop.Token));
        try
        {
            await input.ReadExactlyAsync(received.AsMemory(0, 1), deadline.Token);
            // 写端已开始传输，但这时读端还没有腾出空间接收剩余的数据。
            await Task.Delay(100, deadline.Token);
            Assert.False(write.IsCompleted);
            if (cancel)
            {
                stop.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write.WaitAsync(deadline.Token));
            }
            else
            {
                await input.ReadExactlyAsync(received.AsMemory(1), deadline.Token);
                await write.WaitAsync(deadline.Token);
                Assert.Equal(expected, received);
            }
        }
        finally
        {
            stop.Cancel();
            try { await write.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (OperationCanceledException) { }
        }
    }
}
