using System.Diagnostics;
using System.Net;
using N_m3u8DL_RE.CommandLine;
using N_m3u8DL_RE.Tests.TestSupport;
using static N_m3u8DL_RE.Tests.TestSupport.DownloadTestHelper;

namespace N_m3u8DL_RE.Tests.CommandLine;

public class RecordingExitCodeTests
{
    [Fact]
    public async Task LivePipeMuxCanWriteTransportStreamToCliStdout()
    {
        if (!HasTool("ffmpeg") || (!OperatingSystem.IsWindows() && !OnPath("mkfifo")))
            return;
        var root = Directory.CreateTempSubdirectory("live-pipe-stdout-").FullName;
        try
        {
            await GenerateTsHls(root);
            var manifest = await File.ReadAllTextAsync(Path.Combine(root, "source.m3u8"));
            await using var server = new MediaFixtureServer(root, (path, revision) => path == "live.m3u8"
                ? revision == 0 ? manifest.Replace("#EXT-X-ENDLIST", "") : manifest : null);
            var info = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
            };
            info.Environment["RE_LIVE_PIPE_OPTIONS"] = "pipe:1";
            info.Environment["RE_LIVE_PIPE_TMP_DIR"] = root;
            string[] args = [typeof(CommandInvoker).Assembly.Location, server.Url + "live.m3u8", "--live-pipe-mux",
                "--auto-select", "--no-config", "--no-log", "--log-level", "OFF", "--disable-update-check",
                "--write-meta-json=false", "--live-wait-time", "1", "--save-dir", Path.Combine(root, "out"),
                "--tmp-dir", Path.Combine(root, "tmp")];
            foreach (var arg in args)
                info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            using var output = new MemoryStream();
            try
            {
                var stdout = process.StandardOutput.BaseStream.CopyToAsync(output);
                var stderr = process.StandardError.ReadToEndAsync();
                await Task.WhenAll(process.WaitForExitAsync(), stdout, stderr).WaitAsync(TimeSpan.FromSeconds(30));
                Assert.True(process.ExitCode == 0, await stderr);
                var bytes = output.ToArray();
                // CLI may also print text; check repeated 188-byte MPEG-TS packet boundaries in the raw stdout.
                Assert.Contains(Enumerable.Range(0, Math.Max(0, bytes.Length - 3 * 188)), i =>
                    bytes[i] == 0x47 && bytes[i + 188] == 0x47 && bytes[i + 376] == 0x47 && bytes[i + 564] == 0x47);
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync();
                }
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task FatalLiveRefreshSetsNonzeroProcessExitCode()
    {
        if (!HasTool("ffmpeg"))
            return;
        var root = Directory.CreateTempSubdirectory("live-exit-code-").FullName;
        try
        {
            await using var server = new MediaFixtureServer(root,
                (_, _) => "#EXTM3U\n#EXT-X-TARGETDURATION:2\n",
                responseStatus: (_, count) => count > 1 ? HttpStatusCode.Forbidden : null);
            var info = new ProcessStartInfo("dotnet")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            string[] args = [typeof(CommandInvoker).Assembly.Location, server.Url + "live.m3u8",
                "--auto-select", "--no-log", "--no-ansi-color", "--live-wait-time", "1",
                "--save-name", "check", "--save-dir", Path.Combine(root, "out"), "--tmp-dir", Path.Combine(root, "tmp")];
            foreach (var arg in args)
                info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!;
            try
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
                var output = await stdout + await stderr;
                Assert.Equal(1, process.ExitCode);
                Assert.Contains("Failed", output);
                Assert.DoesNotContain("Done", output);
                Assert.Equal(2, server.RequestCount("live.m3u8"));
            }
            finally
            {
                if (!process.HasExited)
                    process.Kill(entireProcessTree: true);
            }
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }
}
