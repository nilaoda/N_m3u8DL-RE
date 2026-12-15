using System.Security.Cryptography;
using N_m3u8DL_RE.Common.Entity;
using N_m3u8DL_RE.Common.Enum;
using N_m3u8DL_RE.Config;
using N_m3u8DL_RE.Downloader;
using N_m3u8DL_RE.Entity;
using N_m3u8DL_RE.Tests.TestSupport;
using static N_m3u8DL_RE.Tests.TestSupport.DownloadTestHelper;

namespace N_m3u8DL_RE.Tests.DownloadManager;

[Collection("Download console")]
public sealed class SegmentByteAccountingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnpublishedSegmentDoesNotRetainHttpProgress(bool singleFile)
    {
        var root = Directory.CreateTempSubdirectory("segment-byte-accounting-").FullName;
        try
        {
            var ciphertext = new byte[17]; // Invalid AES block length, despite a complete HTTP response.
            await File.WriteAllBytesAsync(Path.Combine(root, "encrypted.bin"), ciphertext);
            await using var server = new MediaFixtureServer(root, (_, _) => null);
            var downloader = new SimpleDownloader(new DownloaderConfig { DirPrefix = root, MyOptions = CreateOptions(root) });
            var speed = new SpeedContainer();
            speed.AddDownloaded(7);
            var segment = new MediaSegment
            {
                Url = server.Url + "encrypted.bin",
                EncryptInfo = new EncryptInfo { Method = EncryptMethod.AES_128, Key = new byte[16], IV = new byte[16] }
            };
            var output = Path.Combine(root, "segment.bin");
            await Assert.ThrowsAsync<CryptographicException>(() => downloader.DownloadSegmentAsync(segment, output + ".tmp", speed, singleFile: singleFile));
            Assert.False(File.Exists(output));
            Assert.Equal(7, speed.RDownloaded);
            Assert.Equal(ciphertext.Length, speed.Received);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
