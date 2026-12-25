using System.Text;
using N_m3u8DL_RE.Config;
using N_m3u8DL_RE.DownloadManager;
using N_m3u8DL_RE.Parser;
using N_m3u8DL_RE.Parser.Config;
using N_m3u8DL_RE.Tests.TestSupport;
using N_m3u8DL_RE.Util;
using static N_m3u8DL_RE.Tests.TestSupport.DownloadTestHelper;

namespace N_m3u8DL_RE.Tests.DownloadManager;

[Collection("Download console")]
public class HLSLiveDiscontinuityRecordingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordsLiveTailAfterHistoricalDiscontinuitiesAndFollowsRefresh(bool introduceNewDiscontinuity)
    {
        if (!HasTool("ffmpeg") || !HasTool("ffprobe"))
            return;

        var root = Directory.CreateTempSubdirectory("hls-live-discontinuity-").FullName;
        try
        {
            await Run("ffmpeg", "-v", "error", "-y",
                "-f", "lavfi", "-i", "testsrc2=size=160x90:rate=10",
                "-f", "lavfi", "-i", "sine=frequency=1000:sample_rate=48000",
                "-t", "16", "-c:v", "libx264", "-preset", "ultrafast", "-g", "10", "-sc_threshold", "0",
                "-c:a", "aac", "-f", "hls", "-hls_time", "1", "-hls_playlist_type", "vod",
                "-hls_segment_filename", Path.Combine(root, "segment%03d.ts"),
                Path.Combine(root, "fixture.m3u8"));
            Assert.Equal(16, Directory.GetFiles(root, "segment*.ts").Length);

            var epoch = new DateTimeOffset(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
            await using var server = new MediaFixtureServer(root, (path, version) =>
            {
                if (path != "live.m3u8")
                    return null;

                // Initial manifest has 6 / 2 / 4 segments across two historical discontinuities.
                // Each refresh advances the live edge; the second case also introduces a new discontinuity at segment 13.
                var endCount = Math.Min(16, 12 + version * 2);
                var startIndex = version >= 2 ? 6 : 0;
                var discSeq = startIndex >= 6 ? 1 : 0;
                var sb = new StringBuilder();
                sb.AppendLine("#EXTM3U");
                sb.AppendLine("#EXT-X-VERSION:3");
                sb.AppendLine("#EXT-X-TARGETDURATION:1");
                sb.AppendLine($"#EXT-X-MEDIA-SEQUENCE:{1000 + startIndex}");
                if (discSeq > 0)
                    sb.AppendLine($"#EXT-X-DISCONTINUITY-SEQUENCE:{discSeq}");

                for (var i = startIndex; i < endCount; i++)
                {
                    if ((i == 6 && startIndex < 6) || i == 8 || (introduceNewDiscontinuity && i == 13))
                        sb.AppendLine("#EXT-X-DISCONTINUITY");
                    sb.AppendLine($"#EXT-X-PROGRAM-DATE-TIME:{epoch.AddSeconds(i):O}");
                    sb.AppendLine("#EXTINF:1.0,");
                    sb.AppendLine($"segment{i:D3}.ts");
                }
                return sb.ToString();
            });

            using var extractor = new StreamExtractor(new ParserConfig());
            await extractor.LoadSourceFromUrlAsync(server.Url + "live.m3u8");
            var streams = await extractor.ExtractStreamsAsync();
            Assert.True(Assert.Single(streams).Playlist!.IsLive);
            Assert.Equal(3, streams[0].Playlist!.MediaParts.Count);
            FilterUtil.CleanAd(streams, null);

            var options = CreateOptions(root);
            options.LiveTakeCount = 4;
            options.LiveWaitTime = 1;
            options.LiveRecordLimit = TimeSpan.FromSeconds(7);
            options.LiveIdleTimeout = 6;
            options.LiveRealTimeMerge = true;
            options.LiveKeepSegments = false;
            options.LivePipeMux = false;
            options.BinaryMerge = true;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var manager = new SimpleLiveRecordManager2(
                new DownloaderConfig { DirPrefix = Path.Combine(root, "tmp"), MyOptions = options },
                streams, extractor);
            Assert.True(await manager.StartRecordAsync(cts.Token));

            // Nothing from the first two parts, everything from the live edge on, each segment once.
            for (var i = 0; i < 8; i++)
                Assert.Equal(0, server.RequestCount($"segment{i:D3}.ts"));
            for (var i = 9; i < 16; i++)
                Assert.Equal(1, server.RequestCount($"segment{i:D3}.ts"));
            Assert.Single(Directory.GetFiles(options.SaveDir!));
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
