using System.Net;
using System.Text.Json;
using N_m3u8DL_RE.Tests.TestSupport;
using static N_m3u8DL_RE.Tests.TestSupport.DownloadTestHelper;

namespace N_m3u8DL_RE.Tests.Worker;

[Collection("Download console")]
public sealed class StdioLiveRecordingTests : IDisposable
{
    private static readonly TimeSpan FixtureTimeout = TimeSpan.FromSeconds(15);
    private readonly string root = Directory.CreateTempSubdirectory("worker-live-recording-").FullName;
    private string SaveDir => Path.Combine(root, "out");
    private string TmpDir => Path.Combine(root, "tmp");

    [Fact]
    public async Task UnmergedDashLiveReportsEveryPeriodsInitAndMedia()
    {
        if (!HasTool("ffmpeg"))
            return;
        await GenerateCutMedia(root);
        var init = await File.ReadAllBytesAsync(Path.Combine(root, "init.mp4"));
        // A valid free box makes the two init files distinguishable without changing the media encoding.
        var nextInit = init.Concat(new byte[] { 0, 0, 0, 8, (byte)'f', (byte)'r', (byte)'e', (byte)'e' }).ToArray();
        await File.WriteAllBytesAsync(Path.Combine(root, "next-init.mp4"), nextInit);
        await using var server = new MediaFixtureServer(root, (path, revision) =>
            path == "live.mpd" ? DashManifest(revision, previousMedia: true, includeTail: true) : null);
        await using var worker = new StdioWorkerClient();
        await StartAsync(worker, new { input = server.Url + "live.mpd", autoSelect = true, liveWaitTime = 1,
            liveRecordLimit = "00:00:06", liveRealTimeMerge = false, saveDir = SaveDir, tmpDir = TmpDir, noLog = true });

        var outputs = OutputPaths(await ReadResultAsync(worker, "succeeded", 0));
        Assert.Equal(5, outputs.Length);
        Assert.Equal(init, await File.ReadAllBytesAsync(Assert.Single(outputs, path => Path.GetFileName(path) == "_init.mp4")));
        Assert.Equal(nextInit, await File.ReadAllBytesAsync(Assert.Single(outputs, path => Path.GetFileName(path) == "_init_1.mp4")));
        var outputBytes = await Task.WhenAll(outputs.Select(path => File.ReadAllBytesAsync(path)));
        for (var i = 0; i < 3; i++)
        {
            var expected = await File.ReadAllBytesAsync(Path.Combine(root, $"media-{i}.m4s"));
            Assert.Single(outputBytes, bytes => bytes.SequenceEqual(expected));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DashStopAfterUnavailableMediaDoesNotReportAnInitOnlyOutput(bool merge)
    {
        if (!HasTool("ffmpeg"))
            return;
        await GenerateCutMedia(root);
        Directory.CreateDirectory(SaveDir);
        var existing = Path.Combine(SaveDir, "recording.mp4");
        await File.WriteAllTextAsync(existing, "existing recording");
        var nextInitRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new MediaFixtureServer(root, (path, revision) =>
            path == "live.mpd" ? DashManifest(revision, previousMedia: true) : null,
            responseStatus: (path, _) =>
            {
                if (path == "media-0.m4s") return HttpStatusCode.Gone;
                if (path != "next-init.mp4") return null;
                nextInitRequested.TrySetResult();
                return HttpStatusCode.ServiceUnavailable;
            });
        await using var worker = new StdioWorkerClient("en-US");
        await StartAsync(worker, new { input = server.Url + "live.mpd", autoSelect = true, liveWaitTime = 1,
            liveRealTimeMerge = merge, downloadRetryCount = 0, httpRequestTimeout = 60, logLevel = "WARN",
            saveName = "recording", saveDir = SaveDir, tmpDir = TmpDir, noLog = true });
        await nextInitRequested.Task.WaitAsync(FixtureTimeout);
        await SendControlAsync(worker, "stop");

        Assert.Empty(OutputPaths(await ReadResultAsync(worker, "failed", 1)));
        Assert.Contains(worker.Messages, message => IsLog(message, "warn", "no media was recorded."));
        Assert.Equal(1, server.RequestCount("init.mp4"));
        Assert.Equal(existing, Assert.Single(Directory.GetFiles(SaveDir)));
        Assert.Equal("existing recording", await File.ReadAllTextAsync(existing));
    }

    [Fact]
    public async Task UnmergedDashInitFailureReportsOnlyThePriorPeriodsInitAndMedia()
    {
        if (!HasTool("ffmpeg"))
            return;
        await GenerateCutMedia(root);
        const string saveName = "retained";
        var nextInitRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failNextInit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new MediaFixtureServer(root, (path, revision) =>
            path == "live.mpd" ? DashManifest(revision, previousMedia: true) : null,
            responseStatus: (path, _) => path == "next-init.mp4" ? HttpStatusCode.Forbidden : null,
            responseWriter: async (path, _, _, token) =>
            {
                if (path == "next-init.mp4")
                {
                    nextInitRequested.TrySetResult();
                    await failNextInit.Task.WaitAsync(token);
                }
                return false;
            });
        await using var worker = new StdioWorkerClient();
        await StartAsync(worker, new { input = server.Url + "live.mpd", autoSelect = true, liveWaitTime = 1,
            liveRealTimeMerge = false, downloadRetryCount = 0, saveName, saveDir = SaveDir, tmpDir = TmpDir, noLog = true });
        await nextInitRequested.Task.WaitAsync(FixtureTimeout);
        // The new Period's media really was prefetched, but its init has not succeeded.
        var prefetched = await WaitForPrefetchedSecondSegmentAsync(TrackDirectory(saveName));
        failNextInit.SetResult();

        var outputs = OutputPaths(await ReadResultAsync(worker, "failed", 1));
        Assert.Equal(2, outputs.Length);
        Assert.DoesNotContain(prefetched, outputs);
        var init = Assert.Single(outputs, path => Path.GetFileName(path) == "_init.mp4");
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(root, "init.mp4")), await File.ReadAllBytesAsync(init));
        Assert.Equal(await File.ReadAllBytesAsync(Path.Combine(root, "media-0.m4s")),
            await File.ReadAllBytesAsync(Assert.Single(outputs, path => path != init)));
    }

    [Theory]
    [InlineData("_init_1.mp4")]
    [InlineData("_init_1_dec.mp4")]
    public async Task DashStopUsesCachedInitForQueuedMediaAfterTheGracePeriod(string cacheName)
    {
        if (!HasTool("ffmpeg"))
            return;
        await GenerateCutMedia(root);
        const string saveName = "cached";
        var init = await File.ReadAllBytesAsync(Path.Combine(root, "init.mp4"));
        var media = await File.ReadAllBytesAsync(Path.Combine(root, "media-0.m4s"));
        var nextMedia = await File.ReadAllBytesAsync(Path.Combine(root, "media-2.m4s"));
        var nextInit = init.Concat(new byte[] { 0, 0, 0, 8, (byte)'f', (byte)'r', (byte)'e', (byte)'e' }).ToArray();
        var mediaRequested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finishMedia = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Use a longer advertised duration so the slow fragment's own request timeout doesn't fire first.
        await using var server = new MediaFixtureServer(root, (path, revision) =>
            path == "live.mpd" ? DashManifest(revision, previousMedia: true, duration: 30) : null,
            responseStatus: (path, _) => path == "next-init.mp4" ? HttpStatusCode.Forbidden : null,
            responseWriter: async (path, _, stream, token) =>
            {
                if (path != "media-0.m4s") return false;
                mediaRequested.TrySetResult();
                await finishMedia.Task.WaitAsync(token);
                await stream.WriteAsync(System.Text.Encoding.ASCII.GetBytes(
                    $"HTTP/1.1 200 OK\r\nContent-Length: {media.Length}\r\nConnection: close\r\n\r\n"), token);
                await stream.WriteAsync(media, token);
                return true;
            });
        await using var worker = new StdioWorkerClient("en-US");
        await StartAsync(worker, new { input = server.Url + "live.mpd", autoSelect = true, liveWaitTime = 1,
            liveRealTimeMerge = true, threadCount = 2, downloadRetryCount = 0, httpRequestTimeout = 60,
            saveName, saveDir = SaveDir, tmpDir = TmpDir, noLog = true });
        await mediaRequested.Task.WaitAsync(FixtureTimeout);
        var trackDir = TrackDirectory(saveName);
        await WaitForPrefetchedSecondSegmentAsync(trackDir);
        var cachePath = Path.Combine(trackDir, cacheName);
        await File.WriteAllBytesAsync(cachePath, nextInit);
        await SendControlAsync(worker, "stop");
        await Task.Delay(TimeSpan.FromSeconds(6));
        finishMedia.SetResult();

        var output = Assert.Single(OutputPaths(await ReadResultAsync(worker, "succeeded", 0)));
        Assert.Equal(init.Concat(media).Concat(nextInit).Concat(nextMedia).ToArray(), await File.ReadAllBytesAsync(output));
        Assert.Equal(0, server.RequestCount("next-init.mp4"));
        Assert.Equal(nextInit, await File.ReadAllBytesAsync(cachePath));
    }

    [Theory]
    [InlineData("retry", true, "en-US", "finalizing recorded media.")]
    [InlineData("headers", true, "zh-CN", "正在收尾并保存已录制的内容。")]
    [InlineData("body", true, "zh-TW", "正在收尾並儲存已錄製的內容。")]
    [InlineData("retry", false, "en-US", "no media was recorded.")]
    [InlineData("retry", false, "zh-CN", "未录制到媒体内容。")]
    [InlineData("retry", false, "zh-TW", "未錄製到媒體內容。")]
    [InlineData("headers", false, "en-US", "Live init download timed out after stop", true)]
    public async Task DashStopBoundsInitRecoveryAndFinalizesOnlyRecordedMedia(string stall, bool previousMedia,
        string uiLanguage, string expectedWarning, bool cancel = false)
    {
        if (!HasTool("ffmpeg"))
            return;
        await GenerateCutMedia(root);
        var stalledInit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new MediaFixtureServer(root, (path, revision) =>
            path == "live.mpd" ? DashManifest(revision, previousMedia) : null,
            responseStatus: (path, _) => path == "next-init.mp4" && stall == "retry" ? HttpStatusCode.ServiceUnavailable : null,
            responseWriter: async (path, count, stream, token) =>
            {
                if (path != "next-init.mp4") return false;
                if (stall == "retry")
                {
                    if (count >= 2) stalledInit.TrySetResult();
                    return false;
                }
                if (stall == "body")
                {
                    await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 4096\r\nConnection: close\r\n\r\npartial"u8.ToArray(), token);
                }
                stalledInit.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return true;
            });
        await using var worker = new StdioWorkerClient(uiLanguage);
        await StartAsync(worker, new { input = server.Url + "live.mpd", autoSelect = true, liveWaitTime = 1,
            liveRealTimeMerge = true, downloadRetryCount = 0, httpRequestTimeout = 60, logLevel = "WARN",
            saveDir = SaveDir, tmpDir = TmpDir, noLog = true });
        await stalledInit.Task.WaitAsync(FixtureTimeout);
        await SendControlAsync(worker, "stop");
        if (cancel)
            await SendControlAsync(worker, "cancel");

        var status = cancel ? "cancelled" : previousMedia ? "succeeded" : "failed";
        var result = await ReadResultAsync(worker, status, cancel ? 2 : previousMedia ? 0 : 1);
        Assert.Equal(!cancel, worker.Messages.Any(message => IsLog(message, "warn", expectedWarning)));
        var outputs = OutputPaths(result);
        if (previousMedia)
        {
            var init = await File.ReadAllBytesAsync(Path.Combine(root, "init.mp4"));
            var media = await File.ReadAllBytesAsync(Path.Combine(root, "media-0.m4s"));
            Assert.Equal(init.Concat(media).ToArray(), await File.ReadAllBytesAsync(Assert.Single(outputs)));
        }
        else
        {
            Assert.Empty(outputs);
        }
    }

    [Theory]
    [InlineData("headers")]
    [InlineData("probe")]
    [InlineData("failure")]
    public async Task IptvStopPreservesWorkingChannelWhileSiblingIsOpening(string opening)
    {
        const string playlist = """
            #EXTM3U
            #EXTINF:-1,Working
            working.ts
            #EXTINF:-1,Pending
            pending.ts
            """;
        var media = Enumerable.Repeat((byte)1, 188 * 60).ToArray();
        for (var offset = 0; offset < media.Length; offset += 188)
            media[offset] = 0x47;
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = new MediaFixtureServer(root, (path, _) => path == "channels.m3u" ? playlist : null,
            responseWriter: async (path, _, stream, token) =>
            {
                var headers = "HTTP/1.1 200 OK\r\nContent-Type: video/mp2t\r\nConnection: close\r\n\r\n"u8.ToArray();
                switch (path)
                {
                    case "working.ts":
                        await stream.WriteAsync(headers, token);
                        await stream.WriteAsync(media, token);
                        break;
                    case "pending.ts":
                        if (opening == "failure")
                            await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), token);
                        else if (opening == "probe")
                        {
                            await stream.WriteAsync(headers, token);
                            await stream.WriteAsync(media.AsMemory(0, 188), token);
                        }
                        pending.TrySetResult();
                        if (opening == "failure") return true;
                        break;
                    default:
                        return false;
                }
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return true;
            });
        await using var worker = new StdioWorkerClient();
        await StartAsync(worker, new { input = server.Url + "channels.m3u", selectVideo = "for=all", httpRequestTimeout = 60,
            saveName = "recording", saveDir = SaveDir, noLog = true });
        await pending.Task.WaitAsync(FixtureTimeout);
        using (var timeout = new CancellationTokenSource(FixtureTimeout))
        {
            while ((await worker.Read("progress").WaitAsync(timeout.Token)).GetProperty("progress").GetProperty("downloadedBytes").GetInt64() < media.Length) { }
            if (opening == "failure")
            {
                while (!worker.Messages.Any(message => IsLog(message, "error", "403")))
                    await worker.Read("log").WaitAsync(timeout.Token);
            }
        }
        await SendControlAsync(worker, "stop");

        var failed = opening == "failure";
        var result = await ReadResultAsync(worker, failed ? "failed" : "succeeded", failed ? 1 : 0);
        var output = Assert.Single(OutputPaths(result));
        Assert.Equal("recording.Working.ts", Path.GetFileName(output));
        Assert.Equal(output, Assert.Single(Directory.GetFiles(SaveDir)));
        Assert.Equal(media, await File.ReadAllBytesAsync(output));
        Assert.Equal(1, server.RequestCount("pending.ts"));
        Assert.Equal(1, server.RequestCount("working.ts"));
    }

    private string TrackDirectory(string saveName) => Assert.Single(Directory.GetDirectories(Path.Combine(TmpDir, saveName)));

    private static async Task<string> WaitForPrefetchedSecondSegmentAsync(string trackDir)
    {
        using var timeout = new CancellationTokenSource(FixtureTimeout);
        while (true)
        {
            var path = Directory.EnumerateFiles(trackDir, "0000000002_*")
                .SingleOrDefault(file => !file.EndsWith(".tmp", StringComparison.Ordinal));
            if (path != null)
                return path;
            await Task.Delay(25, timeout.Token);
        }
    }

    private static string DashManifest(int revision, bool previousMedia, bool includeTail = false, int duration = 2)
    {
        string Period(string id, int start, string init, params string[] media) => $"""
            <Period id="{id}" start="PT{start}S"><AdaptationSet mimeType="video/mp4">
              <Representation id="{id}-v" bandwidth="1000000" codecs="avc1.64001e">
                <SegmentList duration="{duration}"><Initialization sourceURL="{init}"/>
                  {string.Join('\n', media.Select(file => $"<SegmentURL media=\"{file}\"/>"))}
                </SegmentList>
              </Representation>
            </AdaptationSet></Period>
            """;
        var current = previousMedia
            ? Period("current", 43200, "init.mp4", revision > 0 && includeTail ? ["media-0.m4s", "media-1.m4s"] : ["media-0.m4s"])
            : "";
        var next = !previousMedia || revision > 0 ? Period("next", 43200 + 2 * duration, "next-init.mp4", "media-2.m4s") : "";
        return $"<MPD xmlns=\"urn:mpeg:dash:schema:mpd:2011\" type=\"dynamic\" minimumUpdatePeriod=\"PT1S\">{current}{next}</MPD>";
    }

    private static async Task StartAsync(StdioWorkerClient worker, object request)
    {
        await worker.Read("ready").WaitAsync(FixtureTimeout);
        await worker.Send(new { type = "start", id = "start", protocolVersion = 1, request });
        Assert.Equal("start", (await worker.Read("accepted").WaitAsync(FixtureTimeout)).GetProperty("commandId").GetString());
    }

    private static async Task SendControlAsync(StdioWorkerClient worker, string type)
    {
        await worker.Send(new { type, id = type });
        Assert.Equal(type, (await worker.Read("accepted").WaitAsync(FixtureTimeout)).GetProperty("commandId").GetString());
    }

    private static async Task<JsonElement> ReadResultAsync(StdioWorkerClient worker, string status, int exitCode)
    {
        var result = (await worker.Read("result").WaitAsync(FixtureTimeout)).GetProperty("result");
        Assert.Equal(status, result.GetProperty("status").GetString());
        await worker.Exit(exitCode);
        return result;
    }

    private static string[] OutputPaths(JsonElement result) => result.GetProperty("outputs").EnumerateArray()
        .Select(output => output.GetProperty("path").GetString()!).ToArray();

    private static bool IsLog(JsonElement message, string level, string text) => message.GetProperty("type").GetString() == "log" &&
        message.GetProperty("level").GetString() == level && message.GetProperty("message").GetString()!.Contains(text, StringComparison.Ordinal);

    public void Dispose() => Directory.Delete(root, recursive: true);
}
