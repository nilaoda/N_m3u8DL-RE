using System.Text;
using N_m3u8DL_RE.Tests.TestSupport;
using static N_m3u8DL_RE.Tests.TestSupport.DownloadTestHelper;

namespace N_m3u8DL_RE.Tests.Worker;

[Collection("Download console")]
public sealed class StdioDownloadProgressTests
{
    [Fact]
    public async Task SegmentedRetryReportsDiscardedBytesOnlyAsReceived()
    {
        if (!HasTool("ffmpeg"))
            return;
        var root = Directory.CreateTempSubdirectory("worker-retry-progress-").FullName;
        try
        {
            await GenerateTsHls(root);
            var segment = await File.ReadAllBytesAsync(Path.Combine(root, "media-1.ts"));
            var prefixLength = segment.Length / 2;
            await using var server = new MediaFixtureServer(root, (_, _) => null,
                responseWriter: async (path, attempt, stream, token) =>
                {
                    if (path != "media-1.ts" || attempt != 1)
                        return false;
                    var headers = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {segment.Length}\r\nConnection: close\r\n\r\n");
                    await stream.WriteAsync(headers, token);
                    await stream.WriteAsync(segment.AsMemory(0, prefixLength), token);
                    return true;
                });
            await using var worker = new StdioWorkerClient();
            await worker.Read("ready");
            await worker.Send(new
            {
                type = "start", id = "start", protocolVersion = 1,
                request = new
                {
                    input = server.Url + "source.m3u8", autoSelect = true, skipMerge = true,
                    downloadRetryCount = 1, noLog = true, writeMetaJson = false,
                    saveDir = Path.Combine(root, "out"), tmpDir = Path.Combine(root, "tmp")
                }
            });
            var result = (await worker.Read("result")).GetProperty("result");
            Assert.Equal("succeeded", result.GetProperty("status").GetString());
            var outputs = result.GetProperty("outputs").EnumerateArray().ToArray();
            Assert.Equal(3, outputs.Length);
            var validBytes = outputs.Sum(output => output.GetProperty("size").GetInt64());
            var progress = worker.Messages.Last(message => message.GetProperty("type").GetString() == "progress")
                .GetProperty("progress");
            Assert.Equal(validBytes, progress.GetProperty("downloadedBytes").GetInt64());
            Assert.Equal(validBytes + prefixLength, progress.GetProperty("receivedBytes").GetInt64());
            Assert.Equal(2, server.RequestCount("media-1.ts"));
            await worker.Exit(0);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
