using Mp4SubtitleParser;
using N_m3u8DL_RE.Common.Log;
using N_m3u8DL_RE.Common.Resource;
using N_m3u8DL_RE.Common.Util;
using N_m3u8DL_RE.CommandLine;
using System.Diagnostics;
using System.Text.RegularExpressions;
using N_m3u8DL_RE.Enum;

namespace N_m3u8DL_RE.Util;

internal static partial class MP4DecryptUtil
{
    private static readonly string ZeroKid = "00000000000000000000000000000000";

    /// <summary>
    /// 用于 HLS KEY：启动时并未要求安装解密工具。已安装所选引擎时使用该引擎，否则回退到 FFmpeg。
    /// FFmpeg 始终可用，但无法读取部分音视频混合的 cbcs 文件。
    /// </summary>
    internal static (DecryptEngine Engine, string BinaryPath) ResolveEngineOrFFmpeg(MyOption option)
    {
        if (!string.IsNullOrEmpty(option.DecryptionBinaryPath))
        {
            if (!File.Exists(option.DecryptionBinaryPath))
                throw new FileNotFoundException(option.DecryptionBinaryPath);
            return (option.DecryptionEngine, Path.GetFullPath(option.DecryptionBinaryPath));
        }
        var file = option.DecryptionEngine switch
        {
            DecryptEngine.MP4DECRYPT => GlobalUtil.FindExecutable("mp4decrypt"),
            DecryptEngine.SHAKA_PACKAGER => BinaryToolUtil.FindShakaPackager(),
            _ => null
        };
        return file != null ? (option.DecryptionEngine, file) : (DecryptEngine.FFMPEG, option.FFmpegBinaryPath!);
    }

    public static async Task<bool> DecryptAsync(DecryptEngine decryptEngine, string bin, string[]? keys, string source, string dest, string? kid, string init = "", bool isMultiDRM=false, bool preserveTimestamp = false, bool exitOnError = false)
    {
        if (keys == null || keys.Length == 0) return false;

        var keyPairs = keys.ToList();
        string? keyPair = null;
        string? trackId = null;
        string? tmpEncFile = null;
        string? tmpDecFile = null;
        string? workDir = null;

        if (isMultiDRM)
        {
            trackId = "1";
        }

        if (!string.IsNullOrEmpty(kid))
        {
            var test = keyPairs.Where(k => k.StartsWith(kid)).ToList();
            if (test.Count != 0) keyPair = test.First();
        }

        // Apple
        if (kid == ZeroKid)
        {
            keyPair = keyPairs.First();
            trackId = "1";
        }

        // user only input key, append kid
        if (keyPair == null && keyPairs.Count == 1 && !keyPairs.First().Contains(':'))
        {
            keyPairs = keyPairs.Select(x => $"{kid}:{x}").ToList();
            keyPair = keyPairs.First();
        }
            
        if (keyPair == null) return false;

        // shakaPackager/ffmpeg 无法单独解密init文件
        if (source.EndsWith("_init.mp4") && decryptEngine != DecryptEngine.MP4DECRYPT) return false;

        // 失败或中断产生的文件不能被重试当成已解密结果，成功后才发布到 _dec 路径。
        var requestedDest = dest;
        dest = Path.Combine(Path.GetDirectoryName(dest)!, $"{Guid.NewGuid():N}{Path.GetExtension(dest)}");

        string cmd;

        var tmpFile = "";
        if (decryptEngine == DecryptEngine.SHAKA_PACKAGER)
        {
            // 与 mp4decrypt 一样使用工作目录及临时文件名，避免 Shaka 将路径中的逗号解析为字段分隔符。
            bin = File.Exists(bin) ? Path.GetFullPath(bin) : bin;
            workDir = Path.GetDirectoryName(Path.GetFullPath(source))!;
            var enc = Path.Combine(workDir, $"{Guid.NewGuid():N}{Path.GetExtension(source)}");
            tmpDecFile = Path.Combine(workDir, $"{Guid.NewGuid():N}{Path.GetExtension(dest)}");
            // shakaPackager 手动构造文件
            if (init != "")
                tmpFile = enc;
            else
                tmpEncFile = enc;

            cmd = $"--quiet --enable_raw_key_decryption input=\"{Path.GetFileName(enc)}\",stream=0,output=\"{Path.GetFileName(tmpDecFile)}\" " +
                  $"--keys {(trackId != null ? $"label={trackId}:" : "")}key_id={(trackId != null ? ZeroKid : kid)}:key={keyPair.Split(':')[1]}";
        }
        else if (decryptEngine == DecryptEngine.MP4DECRYPT)
        {
            if (trackId == null)
            {
                cmd = string.Join(" ", keyPairs.Select(k => $"--key {k}"));
            }
            else
            {
                cmd = string.Join(" ", keyPairs.Select(k => $"--key {trackId}:{k.Split(':')[1]}"));
            }
            // 解决mp4decrypt中文问题 切换到源文件所在目录并改名再解密
            workDir = Path.GetDirectoryName(source)!;
            tmpEncFile = Path.Combine(workDir, $"{Guid.NewGuid()}{Path.GetExtension(source)}");
            tmpDecFile = Path.Combine(workDir, $"{Path.GetFileNameWithoutExtension(tmpEncFile)}_dec{Path.GetExtension(tmpEncFile)}");
            if (init != "")
            {
                var infoFile = Path.GetDirectoryName(init) == workDir ? Path.GetFileName(init) : init;
                cmd += $" --fragments-info \"{infoFile}\" ";
            }
            cmd += $" \"{Path.GetFileName(tmpEncFile)}\" \"{Path.GetFileName(tmpDecFile)}\"";
        }
        else
        {
            var enc = source;
            // ffmpeg实时解密 手动构造文件
            if (init != "")
            {
                tmpFile = Path.Combine(Path.GetDirectoryName(source)!, $"{Guid.NewGuid():N}.itmp");
                enc = tmpFile;
            }
            
            // 多 Period 后续仍需用 PTO 裁剪，不能在解密时把源时间戳归零。
            var timestampOptions = preserveTimestamp || init != "" ? " -copyts" : "";
            // 实时解密的目标通常是 .m4s，须显式指定 MP4；分片输出保留源时钟并使用可直接拼接的 fMP4。
            var outputOptions = preserveTimestamp || init != "" ? " -avoid_negative_ts disabled" : "";
            if (init != "")
            {
                // frag_discont 使 tfdt 保留源 DTS；禁用每片的 edit list 偏移和局部索引，避免拼接后时钟归零或索引失效。
                outputOptions += " -f mp4 -movflags +frag_keyframe+empty_moov+default_base_moof+frag_discont+skip_trailer -use_editlist 0";
            }
            // Profile 7 可能将基础层和增强层分为两条视频流，不能让 FFmpeg 默认只选择其中一条。
            // FFmpeg 解复用提前中断时退出码仍为 0，会把不完整的文件误当作解密成功。
            var errorOptions = exitOnError ? " -xerror" : "";
            cmd = $"-loglevel error -nostdin -y{errorOptions}{timestampOptions} -decryption_key {keyPair.Split(':')[1]} -i \"{enc}\" -map 0:v? -map 0:a? -map 0:s? -c copy {BinaryToolUtil.FFmpegStrictOptions}{outputOptions} \"{dest}\"";
        }

        var isSuccess = false;
        try
        {
            if (tmpFile != "")
                MergeUtil.CombineMultipleFilesIntoSingleFile([init, source], tmpFile);
            else if (tmpEncFile != null)
                File.Move(source, tmpEncFile);
            isSuccess = await RunCommandAsync(bin, cmd, workDir);
        }
        finally
        {
            // mp4decrypt/Shaka 还原文件改名操作；启动外部程序失败时也必须恢复源文件。
            try
            {
                if (File.Exists(tmpEncFile))
                    File.Move(tmpEncFile, source);
                if (File.Exists(tmpDecFile))
                {
                    if (isSuccess)
                        File.Move(tmpDecFile, dest);
                    else
                        File.Delete(tmpDecFile!);
                }
            }
            finally
            {
                if (!isSuccess)
                    File.Delete(dest);
                if (tmpFile != "")
                    File.Delete(tmpFile);
            }
        }

        if (isSuccess && File.Exists(dest) && new FileInfo(dest).Length > 0)
        {
            File.Move(dest, requestedDest, true);
            return true;
        }
        File.Delete(dest);
        
        Logger.Error(ResString.decryptionFailed);
        return false;
    }

    private static async Task<bool> RunCommandAsync(string name, string arg, string? workDir = null)
    {
        Logger.DebugMarkUp($"FileName: {name}");
        Logger.DebugMarkUp($"Arguments: {arg}");
        var process = Process.Start(new ProcessStartInfo()
        {
            FileName = name,
            Arguments = arg,
            // RedirectStandardOutput = true,
            // RedirectStandardError = true,
            CreateNoWindow = true,
            UseShellExecute = false,
            WorkingDirectory = workDir
        });
        await process!.WaitForExitAsync();
        return process.ExitCode == 0;
    }

    /// <summary>
    /// 从文本文件中查询KID的KEY
    /// </summary>
    /// <param name="file">文本文件</param>
    /// <param name="kid">目标KID</param>
    /// <returns></returns>
    public static async Task<string?> SearchKeyFromFileAsync(string? file, string? kid)
    {
        try
        {
            if (string.IsNullOrEmpty(file) || !File.Exists(file) || string.IsNullOrEmpty(kid)) 
                return null;

            Logger.InfoMarkUp(ResString.searchKey);
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var reader = new StreamReader(stream);
            while (await reader.ReadLineAsync() is { } line)
            {
                if (!line.Trim().StartsWith(kid)) continue;
                
                Logger.InfoMarkUp($"[green]OK[/] [grey]{line.Trim()}[/]");
                return line.Trim();
            }
        }
        catch (Exception ex)
        {
            Logger.ErrorMarkUp(ex.Message);
        }
        return null;
    }

    public static ParsedMP4Info GetMP4Info(byte[] data, bool log = true)
    {
        var info = MP4InitUtil.ReadInit(data);
        if (log && info.Scheme != null)
            Logger.WarnMarkUp($"[grey]Type: {info.Scheme}[/]");
        if (log && info.PSSH != null)
            Logger.WarnMarkUp($"[grey]PSSH(WV): {info.PSSH}[/]");
        // 零值KID不打印，避免误导
        if (log && info.KID != null && info.KID != ZeroKid)
            Logger.WarnMarkUp($"[grey]KID: {info.KID}[/]");
        return info;
    }

    public static ParsedMP4Info GetMP4Info(string output, bool log = true)
    {
        using var fs = File.OpenRead(output);
        var header = new byte[1 * 1024 * 1024]; // 1MB
        _ = fs.Read(header);
        return GetMP4Info(header, log);
    }

    internal static bool HasEncryptedTracks(string file)
    {
        using var stream = File.OpenRead(file);
        Span<byte> signature = stackalloc byte[4];
        if (stream.Read(signature) != 4)
            return false;
        // WebM 使用 EBML 的 ContentEncryption，不能用 MP4 的 schm 判断解密结果。
        if (!signature.SequenceEqual<byte>([0x1a, 0x45, 0xdf, 0xa3]))
            return GetMP4Info(file, log: false).Scheme != null;
        stream.Position = 0;
        return ReadWebmElements(stream, stream.Length);
    }

    private static bool ReadWebmElements(Stream stream, long end)
    {
        while (stream.Position < end)
        {
            var id = ReadEbmlInteger(stream, keepMarker: true);
            var size = ReadEbmlInteger(stream, keepMarker: false);
            var available = (ulong)(end - stream.Position);
            var elementEnd = size == ulong.MaxValue ? end : stream.Position + (long)Math.Min(size, available);
            if (id == 0x5035)
                return true; // ContentEncryption
            if (id is 0x18538067 or 0x1654ae6b or 0xae or 0x6d80 or 0x6240)
            {
                var encrypted = ReadWebmElements(stream, elementEnd);
                // 只解析 Segment/Tracks 的结构；媒体样本中的相同字节不能被当成加密标记。
                if (encrypted || id == 0x1654ae6b)
                    return encrypted;
            }
            stream.Position = elementEnd;
        }
        return false;
    }

    private static ulong ReadEbmlInteger(Stream stream, bool keepMarker)
    {
        var first = stream.ReadByte();
        if (first <= 0)
            throw new InvalidDataException(ResString.webmInvalid);
        var mask = 0x80;
        var length = 1;
        while ((first & mask) == 0)
        {
            mask >>= 1;
            length++;
        }
        if (keepMarker && length > 4)
            throw new InvalidDataException(ResString.webmInvalid);
        ulong value = (uint)(keepMarker ? first : first & (mask - 1));
        for (var i = 1; i < length; i++)
        {
            var next = stream.ReadByte();
            if (next < 0)
                throw new EndOfStreamException();
            value = (value << 8) | (uint)next;
        }
        return !keepMarker && value == (1UL << (7 * length)) - 1 ? ulong.MaxValue : value;
    }

    public static string? ReadInitShaka(string output, string bin)
    {
        Regex shakaKeyIdRegex = KidOutputRegex();

        // TODO: handle the case that shaka packager actually decrypted (key ID == ZeroKid)
        //       - stop process
        // KID 探测同样使用相对临时文件名，父目录中的逗号也不能传入 Shaka 描述符。
        var workDir = Path.GetDirectoryName(Path.GetFullPath(output))!;
        var source = Path.Combine(workDir, $"{Guid.NewGuid():N}{Path.GetExtension(output)}");
        var dest = Path.Combine(workDir, $"{Guid.NewGuid():N}.webm");
        var cmd = $"--quiet --enable_raw_key_decryption input=\"{Path.GetFileName(source)}\",stream=0,output=\"{Path.GetFileName(dest)}\" " +
                  $"--keys key_id={ZeroKid}:key={ZeroKid}";

        try
        {
            File.Move(output, source);
            using var p = new Process();
            p.StartInfo = new ProcessStartInfo()
            {
                FileName = File.Exists(bin) ? Path.GetFullPath(bin) : bin,
                Arguments = cmd,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                WorkingDirectory = workDir
            };
            p.Start();
            var standardOutput = p.StandardOutput.ReadToEndAsync();
            var errorOutput = p.StandardError.ReadToEnd();
            p.WaitForExit();
            standardOutput.GetAwaiter().GetResult();
            return shakaKeyIdRegex.Match(errorOutput).Groups[1].Value;
        }
        finally
        {
            if (File.Exists(source))
                File.Move(source, output);
            File.Delete(dest);
        }
    }

    [GeneratedRegex("Key for key_id=([0-9a-f]+) was not found")]
    private static partial Regex KidOutputRegex();
}