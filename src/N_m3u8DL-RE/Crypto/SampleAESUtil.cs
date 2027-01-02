using System.Security.Cryptography;
using N_m3u8DL_RE.Common.Entity;
using N_m3u8DL_RE.Common.Enum;

namespace N_m3u8DL_RE.Crypto;

/// <summary>
/// 原地解密 HLS SAMPLE-AES 的 MPEG-TS 及纯音频 (AAC/AC-3/E-AC-3) 分片，包括已知 KEY 的 FairPlay 流。
/// 规范：Apple《MPEG-2 Stream Encryption Format for HTTP Live Streaming》
/// </summary>
internal static class SampleAESUtil
{
    private const int PacketSize = 188;

    private enum Codec { H264, Aac, Ac3 }

    private static readonly Dictionary<byte, (Codec Codec, byte ClearType)> EncryptedTypes = new()
    {
        [0xDB] = (Codec.H264, 0x1B),
        [0xCF] = (Codec.Aac, 0x0F),
        [0xC1] = (Codec.Ac3, 0x81),
        [0xC2] = (Codec.Ac3, 0x87),
    };

    // AC-3 码率 (kbit/s)，以 frmsizecod / 2 为索引。
    private static readonly int[] Ac3BitRates = [32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, 448, 512, 576, 640];

    private readonly record struct Payload(int Start, int End, bool UnitStart);

    public static bool CanDecrypt(EncryptInfo info) => info is { Method: EncryptMethod.SAMPLE_AES, Key.Length: 16 };

    public static bool IsSupportedFile(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var head = new byte[PacketSize + 1];
        var read = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
        return IsTransportStream(head.AsSpan(0, read)) || IsPackedAudio(head.AsSpan(0, read));
    }

    public static bool DecryptFile(string filePath, byte[] key, byte[] iv)
    {
        var data = File.ReadAllBytes(filePath);
        if (!(IsTransportStream(data) ? DecryptTS(data, key, iv) : DecryptPackedAudio(data, key, iv)))
            return false;
        File.WriteAllBytes(filePath, data);
        return true;
    }

    private static bool IsTransportStream(ReadOnlySpan<byte> data) =>
        data.Length >= PacketSize && data[0] == 0x47 && (data.Length == PacketSize || data[PacketSize] == 0x47);

    private static bool IsPackedAudio(ReadOnlySpan<byte> data) =>
        data.StartsWith("ID3"u8) || IsAdts(data) || IsAc3(data);

    private static bool IsAdts(ReadOnlySpan<byte> data) => data.Length >= 2 && data[0] == 0xFF && (data[1] & 0xF6) == 0xF0;

    private static bool IsAc3(ReadOnlySpan<byte> data) => data.Length >= 2 && data[0] == 0x0B && data[1] == 0x77;

    internal static bool DecryptPackedAudio(byte[] data, byte[] key, byte[] iv)
    {
        // 音频帧之前可能有 ID3 标签，其长度字段每字节仅使用低 7 位。
        var start = 0;
        while (start + 10 <= data.Length && data.AsSpan(start).StartsWith("ID3"u8))
            start += 10 + ReadId3Size(data, start + 6);
        if (start >= data.Length)
            return false;

        using var aes = Aes.Create();
        aes.Key = key;
        var es = data[start..];
        if (IsAdts(es)) DecryptAdts(es, aes, iv);
        else if (IsAc3(es)) DecryptAc3(es, aes, iv);
        else return false;
        es.CopyTo(data, start);

        // 标签中的加密配置含有 AC-3 同步字，合并后会被误认为音频帧，因此清零。
        var owner = "com.apple.streaming.audioDescription\0"u8;
        var info = data.AsSpan(0, start).IndexOf(owner);
        if (info >= 10)
        {
            var end = Math.Min(info + ReadId3Size(data, info - 6), start);
            data.AsSpan(info + owner.Length, Math.Max(0, end - info - owner.Length)).Clear();
        }
        return true;
    }

    private static int ReadId3Size(byte[] data, int offset) =>
        data[offset] << 21 | data[offset + 1] << 14 | data[offset + 2] << 7 | data[offset + 3];

    internal static bool DecryptTS(byte[] data, byte[] key, byte[] iv)
    {
        var payloads = ReadPayloads(data);
        var streams = new Dictionary<int, Codec>();
        var unmarked = new Dictionary<int, Codec>();
        foreach (var pmtPid in FindPmtPids(data, payloads))
        {
            if (payloads.TryGetValue(pmtPid, out var pmt))
                PatchPmt(data, pmt, streams, unmarked);
        }
        // 部分打包工具加密后未修改 stream_type。没有任何流带加密标记时，以清单为准，视为全部加密。
        if (streams.Count == 0)
            streams = unmarked;
        if (streams.Count == 0)
            return false;

        using var aes = Aes.Create();
        aes.Key = key;
        foreach (var (pid, codec) in streams)
        {
            if (!payloads.TryGetValue(pid, out var list))
                continue;
            var pesPayloads = SplitUnits(list).Select(unit => SkipPesHeader(data, unit)).Where(r => r.Count > 0);
            if (codec == Codec.H264)
            {
                foreach (var ranges in pesPayloads)
                {
                    var es = Gather(data, ranges);
                    var clear = DecryptH264(es, aes, iv);
                    // 去除防竞争字节后数据变短。Annex B 允许起始码前出现零字节，因此在此处填充，无需重新打包。
                    var padded = new byte[es.Length];
                    clear.CopyTo(padded, es.Length - clear.Length);
                    Scatter(data, ranges, padded);
                }
            }
            else
            {
                // 音频帧可能跨越多个 PES 包，因此将整个分片视为一条连续的基本流。
                var ranges = pesPayloads.SelectMany(r => r).ToList();
                var es = Gather(data, ranges);
                if (codec == Codec.Aac) DecryptAdts(es, aes, iv);
                else DecryptAc3(es, aes, iv);
                Scatter(data, ranges, es);
            }
        }
        return true;
    }

    #region MPEG-TS

    private static Dictionary<int, List<Payload>> ReadPayloads(byte[] data)
    {
        var result = new Dictionary<int, List<Payload>>();
        for (var i = 0; i + PacketSize <= data.Length;)
        {
            if (data[i] != 0x47)
            {
                i++;
                continue;
            }
            var end = i + PacketSize;
            var pid = (data[i + 1] & 0x1F) << 8 | data[i + 2];
            var start = i + 4;
            if ((data[i + 3] & 0x20) != 0)
                start += 1 + data[start];
            if ((data[i + 3] & 0x10) != 0 && start < end)
            {
                if (!result.TryGetValue(pid, out var list))
                    result[pid] = list = [];
                list.Add(new Payload(start, end, (data[i + 1] & 0x40) != 0));
            }
            i = end;
        }
        return result;
    }

    private static IEnumerable<List<Payload>> SplitUnits(List<Payload> payloads)
    {
        List<Payload>? unit = null;
        foreach (var payload in payloads)
        {
            if (payload.UnitStart)
            {
                if (unit != null)
                    yield return unit;
                unit = [];
            }
            unit?.Add(payload);
        }
        if (unit != null)
            yield return unit;
    }

    private static byte[] Gather(byte[] data, List<Payload> ranges)
    {
        var result = new byte[ranges.Sum(r => r.End - r.Start)];
        var offset = 0;
        foreach (var (start, end, _) in ranges)
        {
            data.AsSpan(start, end - start).CopyTo(result.AsSpan(offset));
            offset += end - start;
        }
        return result;
    }

    private static void Scatter(byte[] data, List<Payload> ranges, byte[] source)
    {
        var offset = 0;
        foreach (var (start, end, _) in ranges)
        {
            source.AsSpan(offset, end - start).CopyTo(data.AsSpan(start));
            offset += end - start;
        }
    }

    private static List<Payload> SkipPesHeader(byte[] data, List<Payload> unit)
    {
        // 首个包的自适应字段较大时，PES 头可能延续到下一个包。
        var head = Gather(data, unit.Take(9).ToList());
        if (head.Length < 9 || head[0] != 0 || head[1] != 0 || head[2] != 1)
            return [];
        var skip = 9 + head[8];
        var result = new List<Payload>();
        foreach (var payload in unit)
        {
            var size = payload.End - payload.Start;
            if (skip < size)
                result.Add(payload with { Start = payload.Start + skip });
            skip = Math.Max(0, skip - size);
        }
        return result;
    }

    private static bool TryGetSection(byte[] unit, byte tableId, out int start, out int length)
    {
        start = unit.Length > 0 ? 1 + unit[0] : 0;
        length = 0;
        if (start + 3 > unit.Length || unit[start] != tableId)
            return false;
        length = 3 + ((unit[start + 1] & 0x0F) << 8 | unit[start + 2]);
        return length >= 12 && start + length <= unit.Length;
    }

    private static HashSet<int> FindPmtPids(byte[] data, Dictionary<int, List<Payload>> payloads)
    {
        var result = new HashSet<int>();
        if (!payloads.TryGetValue(0, out var pat))
            return result;
        foreach (var unit in SplitUnits(pat).Select(u => Gather(data, u)))
        {
            if (!TryGetSection(unit, 0x00, out var start, out var length))
                continue;
            for (var i = start + 8; i + 4 <= start + length - 4; i += 4)
            {
                if ((unit[i] << 8 | unit[i + 1]) != 0)
                    result.Add((unit[i + 2] & 0x1F) << 8 | unit[i + 3]);
            }
        }
        return result;
    }

    private static void PatchPmt(byte[] data, List<Payload> pmt, Dictionary<int, Codec> streams, Dictionary<int, Codec> unmarked)
    {
        foreach (var ranges in SplitUnits(pmt))
        {
            var unit = Gather(data, ranges);
            if (!TryGetSection(unit, 0x02, out var start, out var length))
                continue;
            var crc = start + length - 4;
            var patched = false;
            for (var i = start + 12 + ((unit[start + 10] & 0x0F) << 8 | unit[start + 11]); i + 5 <= crc;
                 i += 5 + ((unit[i + 3] & 0x0F) << 8 | unit[i + 4]))
            {
                var pid = (unit[i + 1] & 0x1F) << 8 | unit[i + 2];
                if (!EncryptedTypes.TryGetValue(unit[i], out var type))
                {
                    foreach (var (codec, clearType) in EncryptedTypes.Values)
                    {
                        if (clearType == unit[i])
                            unmarked[pid] = codec;
                    }
                    continue;
                }
                streams[pid] = type.Codec;
                unit[i] = type.ClearType;
                patched = true;
            }
            if (!patched)
                continue;
            var value = Crc32Mpeg(unit.AsSpan(start, length - 4));
            for (var i = 0; i < 4; i++)
                unit[crc + i] = (byte)(value >> (24 - 8 * i));
            Scatter(data, ranges, unit);
        }
    }

    internal static uint Crc32Mpeg(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFF;
        foreach (var b in data)
        {
            crc ^= (uint)b << 24;
            for (var i = 0; i < 8; i++)
                crc = (crc & 0x80000000) != 0 ? crc << 1 ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }

    #endregion

    #region Sample decryption

    private static byte[] DecryptH264(byte[] es, Aes aes, byte[] iv)
    {
        var output = new MemoryStream(es.Length);
        var nal = FindStartCode(es, 0);
        output.Write(es, 0, nal);
        while (nal < es.Length)
        {
            var next = FindStartCode(es, nal);
            var end = next == es.Length ? next : next - 3;
            while (end > nal && es[end - 1] == 0)
                end--;
            var body = es.AsSpan(nal, end - nal);
            if (body.Length > 48 && (body[0] & 0x1F) is 1 or 5)
                output.Write(DecryptNal(body, aes, iv));
            else
                output.Write(body);
            output.Write(es, end, next - end);
            nal = next;
        }
        return output.ToArray();
    }

    private static int FindStartCode(byte[] data, int from)
    {
        var index = data.AsSpan(from).IndexOf((ReadOnlySpan<byte>)[0, 0, 1]);
        return index < 0 ? data.Length : from + index + 3;
    }

    private static byte[] DecryptNal(ReadOnlySpan<byte> escaped, Aes aes, byte[] iv)
    {
        // 加密端会对已转义的 NAL 再次转义。只需去除一次外层转义，即可还原包含自身防竞争字节的原始 NAL，之后不能再重新插入。
        var nal = new byte[escaped.Length];
        var length = 0;
        var zeros = 0;
        for (var i = 0; i < escaped.Length; i++)
        {
            if (zeros == 2 && escaped[i] == 3 && i + 1 < escaped.Length)
            {
                zeros = 0;
                continue;
            }
            zeros = escaped[i] == 0 ? Math.Min(zeros + 1, 2) : 0;
            nal[length++] = escaped[i];
        }

        // 先是 32 字节明文，之后每 1 个加密块后最多跟 9 个明文块。末尾不超过 16 字节时为明文。
        var blocks = new List<int>();
        for (var i = 32; length - i > 16; i += 160)
            blocks.Add(i);
        DecryptBlocks(nal, blocks, aes, iv);
        return nal[..length];
    }

    private static void DecryptAdts(byte[] es, Aes aes, byte[] iv)
    {
        for (var i = 0; i + 7 <= es.Length;)
        {
            if (!IsAdts(es.AsSpan(i)))
            {
                i++;
                continue;
            }
            var header = (es[i + 1] & 1) == 0 ? 9 : 7;
            var size = (es[i + 3] & 3) << 11 | es[i + 4] << 3 | es[i + 5] >> 5;
            if (size < header)
            {
                i++;
                continue;
            }
            if (i + size > es.Length)
                break;
            DecryptBlocks(es, AudioBlocks(i + header, i + size), aes, iv);
            i += size;
        }
    }

    private static void DecryptAc3(byte[] es, Aes aes, byte[] iv)
    {
        // 每个音频帧都重新使用初始 IV。E-AC-3 的一个音频帧由一组 syncframe 组成（首个子流的六个音频块及其他子流），CBC 链在组内连续。
        var pending = new List<int>();
        var audioBlocks = 0;
        for (var i = 0; i + 6 <= es.Length;)
        {
            if (!IsAc3(es.AsSpan(i)))
            {
                i++;
                continue;
            }
            int size;
            var enhanced = es[i + 5] >> 3 > 10;
            if (enhanced)
            {
                size = (((es[i + 2] & 7) << 8 | es[i + 3]) + 1) * 2;
                var firstSubstream = es[i + 2] >> 6 != 1 && (es[i + 2] >> 3 & 7) == 0;
                if (firstSubstream)
                {
                    if (audioBlocks >= 6)
                        Flush();
                    audioBlocks += es[i + 4] >> 6 == 3 ? 6 : (es[i + 4] >> 4 & 3) switch { 0 => 1, 1 => 2, 2 => 3, _ => 6 };
                }
            }
            else
            {
                size = Ac3FrameSize(es[i + 4]);
                Flush();
            }
            if (size == 0)
            {
                i++;
                continue;
            }
            if (i + size > es.Length)
                break;
            pending.AddRange(AudioBlocks(i, i + size));
            i += size;
        }
        Flush();

        void Flush()
        {
            DecryptBlocks(es, pending, aes, iv);
            pending.Clear();
            audioBlocks = 0;
        }
    }

    private static int Ac3FrameSize(byte code)
    {
        var rate = (code & 0x3F) >> 1;
        if (rate >= Ac3BitRates.Length)
            return 0;
        var kbps = Ac3BitRates[rate];
        return (code >> 6) switch
        {
            0 => kbps * 4, // 48 kHz
            1 => (kbps * 96000 / 44100 + (code & 1)) * 2,
            2 => kbps * 6, // 32 kHz
            _ => 0,
        };
    }

    // 先是 16 字节明文，之后所有完整块均加密，末尾剩余 0-15 字节为明文。
    private static List<int> AudioBlocks(int start, int end)
    {
        var blocks = new List<int>();
        for (var i = start + 16; i + 16 <= end; i += 16)
            blocks.Add(i);
        return blocks;
    }

    private static void DecryptBlocks(byte[] data, List<int> offsets, Aes aes, byte[] iv)
    {
        if (offsets.Count == 0)
            return;
        var cipher = new byte[offsets.Count * 16];
        for (var i = 0; i < offsets.Count; i++)
            data.AsSpan(offsets[i], 16).CopyTo(cipher.AsSpan(i * 16));
        var clear = aes.DecryptCbc(cipher, iv, PaddingMode.None);
        for (var i = 0; i < offsets.Count; i++)
            clear.AsSpan(i * 16, 16).CopyTo(data.AsSpan(offsets[i]));
    }

    #endregion
}
