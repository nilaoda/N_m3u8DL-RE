using System.Security.Cryptography;
using N_m3u8DL_RE.Crypto;

namespace N_m3u8DL_RE.Tests.Crypto;

public class SampleAESUtilTests
{
    private static readonly byte[] Key = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
    private static readonly byte[] Iv = Enumerable.Range(101, 16).Select(i => (byte)i).ToArray();
    private const int PmtPid = 0x100, VideoPid = 0x101, AudioPid = 0x102;

    [Fact]
    public void DecryptsVideoAndAudioTogetherAndRestoresStreamTypes()
    {
        // 00 00 03 01 序列用于确认原有的防竞争字节不会丢失。
        var slice = Nal(0x65, 700);
        new byte[] { 0, 0, 3, 1 }.CopyTo(slice, 300);
        var shortSlice = Nal(0x41, 48);
        var sps = Nal(0x67, 60);
        byte[][] frames = [Adts(200), Adts(39), Adts(150)];
        var ts = Segment(0xDB, 0xCF,
            AnnexB(sps, EncryptNal(slice), shortSlice),
            [.. frames.SelectMany(EncryptAdts)]);

        Assert.True(SampleAESUtil.DecryptTS(ts, Key, Iv));

        Assert.Equal([sps, slice, shortSlice], ReadNals(Pes(ts, VideoPid)));
        Assert.Equal(frames.SelectMany(f => f), Pes(ts, AudioPid));
        var pmt = ts.AsSpan(2 * 188 - 26, 26); // 填充字节使该 section 位于包尾。
        Assert.Equal(0x1B, pmt[12]);
        Assert.Equal(0x0F, pmt[17]);
        Assert.Equal(0u, SampleAESUtil.Crc32Mpeg(pmt));
    }

    [Fact]
    public void DecryptsPackedAudioAfterId3Tag()
    {
        byte[] Id3(byte[] setup) => [.. "ID3"u8, 4, 0, 0, 0, 0, 1, 2, .. "PRIV"u8, 0, 0, 0, 41, 0, 0,
            .. "com.apple.streaming.audioDescription\0"u8, .. setup, .. Enumerable.Repeat((byte)0xFF, 79)];
        var id3 = Id3([0x0B, 0x77, 1, 2]);
        byte[][] frames = [Adts(200), Adts(39), Adts(150)];
        byte[] data = [.. id3, .. frames.SelectMany(EncryptAdts)];

        Assert.True(SampleAESUtil.DecryptPackedAudio(data, Key, Iv));

        Assert.Equal([.. Id3([0, 0, 0, 0]), .. frames.SelectMany(f => f)], data);
        Assert.False(SampleAESUtil.DecryptPackedAudio(id3, Key, Iv));
    }

    [Fact]
    public void DecryptsStreamsThatKeepOrdinaryStreamTypes()
    {
        var slice = Nal(0x65, 700);
        var frame = Adts(200);
        var ts = Segment(0x1B, 0x0F, AnnexB(EncryptNal(slice)), EncryptAdts(frame));

        Assert.True(SampleAESUtil.DecryptTS(ts, Key, Iv));

        Assert.Equal([slice], ReadNals(Pes(ts, VideoPid)));
        Assert.Equal(frame, Pes(ts, AudioPid));
    }

    [Fact]
    public void LeavesUnmarkedStreamClearWhenAnotherStreamIsMarked()
    {
        var slice = Nal(0x65, 700);
        var frame = Adts(200);
        var ts = Segment(0xDB, 0x0F, AnnexB(EncryptNal(slice)), frame);

        Assert.True(SampleAESUtil.DecryptTS(ts, Key, Iv));

        Assert.Equal([slice], ReadNals(Pes(ts, VideoPid)));
        Assert.Equal(frame, Pes(ts, AudioPid));
    }

    [Fact]
    public void LeavesUnsupportedStreamsUntouched()
    {
        var ts = Segment(0x24, 0x03, AnnexB(Nal(0x65, 700)), Adts(200));
        var original = ts.ToArray();

        Assert.False(SampleAESUtil.DecryptTS(ts, Key, Iv));

        Assert.Equal(original, ts);
    }

    [Fact]
    public void IgnoresTruncatedInput()
    {
        var ts = Segment(0xDB, 0xCF, AnnexB(EncryptNal(Nal(0x65, 700))), EncryptAdts(Adts(200)));
        for (var length = 0; length < ts.Length; length += 47)
            SampleAESUtil.DecryptTS(ts[..length], Key, Iv);
    }

    private static byte[] Nal(byte type, int length)
    {
        // 数值均大于 3，避免 NAL 中意外出现起始码。
        var nal = Enumerable.Range(0, length).Select(i => (byte)(4 + i * 7 % 250)).ToArray();
        nal[0] = type;
        return nal;
    }

    private static byte[] Adts(int length)
    {
        var frame = Enumerable.Range(0, length).Select(i => (byte)(i * 5)).ToArray();
        byte[] header = [0xFF, 0xF1, 0x50, (byte)(0x40 | length >> 11), (byte)(length >> 3), (byte)((length & 7) << 5 | 0x1F), 0xFC];
        header.CopyTo(frame, 0);
        return frame;
    }

    private static byte[] EncryptAdts(byte[] clear)
    {
        using var aes = Aes.Create();
        aes.Key = Key;
        var frame = clear.ToArray();
        var size = (frame.Length - 7 - 16) / 16 * 16;
        aes.EncryptCbc(frame.AsSpan(23, size), Iv, PaddingMode.None).CopyTo(frame, 23);
        return frame;
    }

    private static byte[] EncryptNal(byte[] clear)
    {
        using var aes = Aes.Create();
        aes.Key = Key;
        var nal = clear.ToArray();
        var iv = Iv;
        for (var i = 32; nal.Length - i > 16; i += 160)
        {
            iv = aes.EncryptCbc(nal.AsSpan(i, 16), iv, PaddingMode.None);
            iv.CopyTo(nal, i);
        }
        var escaped = new List<byte>();
        foreach (var b in nal)
        {
            if (b <= 3 && escaped.Count >= 2 && escaped[^1] == 0 && escaped[^2] == 0)
                escaped.Add(3);
            escaped.Add(b);
        }
        return escaped.ToArray();
    }

    private static byte[] AnnexB(params byte[][] nals) => nals.SelectMany(n => new byte[] { 0, 0, 0, 1 }.Concat(n)).ToArray();

    private static byte[][] ReadNals(byte[] es)
    {
        var starts = Enumerable.Range(0, es.Length - 2).Where(i => es[i] == 0 && es[i + 1] == 0 && es[i + 2] == 1).ToList();
        return starts.Select((s, n) => es[(s + 3)..(n + 1 < starts.Count ? starts[n + 1] : es.Length)])
            .Select(n => n[..(Array.FindLastIndex(n, b => b != 0) + 1)]).ToArray();
    }

    private static byte[] Segment(byte videoType, byte audioType, byte[] video, byte[] audio) =>
    [
        .. Packets(0, [0, .. Section(0x00, [0, 1, 0xE0 | PmtPid >> 8, PmtPid & 0xFF])]),
        .. Packets(PmtPid, [0, .. Section(0x02, [0xE0 | VideoPid >> 8, VideoPid & 0xFF, 0xF0, 0,
            videoType, 0xE0 | VideoPid >> 8, VideoPid & 0xFF, 0xF0, 0, audioType, 0xE0 | AudioPid >> 8, AudioPid & 0xFF, 0xF0, 0])]),
        .. Packets(VideoPid, [0, 0, 1, 0xE0, 0, 0, 0x80, 0, 0, .. video]),
        // 在帧中间切开：音频帧可能跨越多个 PES 包。
        .. Packets(AudioPid, [0, 0, 1, 0xC0, 0, 0, 0x80, 0, 0, .. audio[..(audio.Length / 2)]]),
        .. Packets(AudioPid, [0, 0, 1, 0xC0, 0, 0, 0x80, 0, 0, .. audio[(audio.Length / 2)..]]),
    ];

    private static byte[] Section(byte table, byte[] body)
    {
        byte[] section = [table, 0xB0, (byte)(body.Length + 9), 0, 1, 0xC1, 0, 0, .. body];
        var crc = SampleAESUtil.Crc32Mpeg(section);
        return [.. section, (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
    }

    private static byte[] Packets(int pid, byte[] unit)
    {
        var result = new List<byte>();
        for (var offset = 0; offset < unit.Length;)
        {
            var size = Math.Min(184, unit.Length - offset);
            var stuffing = 184 - size;
            result.AddRange([0x47, (byte)((offset == 0 ? 0x40 : 0) | pid >> 8), (byte)pid, (byte)(stuffing > 0 ? 0x30 : 0x10)]);
            if (stuffing > 0)
                result.Add((byte)(stuffing - 1));
            if (stuffing > 1)
                result.AddRange([0, .. Enumerable.Repeat((byte)0xFF, stuffing - 2)]);
            result.AddRange(unit.AsSpan(offset, size));
            offset += size;
        }
        return result.ToArray();
    }

    private static byte[] Pes(byte[] ts, int pid)
    {
        var result = new List<byte>();
        foreach (var packet in ts.Chunk(188).Where(p => ((p[1] & 0x1F) << 8 | p[2]) == pid))
        {
            var start = 4 + ((packet[3] & 0x20) != 0 ? 1 + packet[4] : 0) + ((packet[1] & 0x40) != 0 ? 9 : 0);
            result.AddRange(packet[start..]);
        }
        return result.ToArray();
    }
}
