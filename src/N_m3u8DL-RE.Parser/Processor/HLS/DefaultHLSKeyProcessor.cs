using System.Collections.Concurrent;
using System.Text;
using N_m3u8DL_RE.Common.Entity;
using N_m3u8DL_RE.Common.Enum;
using N_m3u8DL_RE.Common.Log;
using N_m3u8DL_RE.Common.Resource;
using N_m3u8DL_RE.Common.Util;
using N_m3u8DL_RE.Parser.Config;
using N_m3u8DL_RE.Parser.Util;
using Spectre.Console;

namespace N_m3u8DL_RE.Parser.Processor.HLS;

public class DefaultHLSKeyProcessor : KeyProcessor
{
    private readonly ConcurrentDictionary<(string Url, EncryptMethod Method), byte[]> KeyCache = new();
    private int missingIvWarned;

    public override bool CanProcess(ExtractorType extractorType, string m3u8Url, string keyLine, string m3u8Content, ParserConfig paserConfig) => extractorType == ExtractorType.HLS;


    public override EncryptInfo Process(string keyLine, string m3u8Url, string m3u8Content, ParserConfig parserConfig)
        => Process(keyLine, m3u8Url, m3u8Content, parserConfig, default, liveRefresh: false);

    public override EncryptInfo Process(string keyLine, string m3u8Url, string m3u8Content, ParserConfig parserConfig,
        CancellationToken cancellationToken, TimeSpan? requestTimeout = null)
        => Process(keyLine, m3u8Url, m3u8Content, parserConfig, cancellationToken, liveRefresh: true, requestTimeout: requestTimeout);

    private EncryptInfo Process(string keyLine, string m3u8Url, string m3u8Content, ParserConfig parserConfig,
        CancellationToken cancellationToken, bool liveRefresh, TimeSpan? requestTimeout = null)
    {
        var iv = ParserUtil.GetAttribute(keyLine, "IV");
        var method = ParserUtil.GetAttribute(keyLine, "METHOD");
        var uri = ParserUtil.GetAttribute(keyLine, "URI") ?? string.Empty;

        Logger.Debug("METHOD:{},URI:{},IV:{}", method, uri, iv);

        var encryptInfo = new EncryptInfo(method);

        if (encryptInfo.Method == EncryptMethod.NONE && parserConfig.CustomMethod == null)
            return encryptInfo;

        // IV
        if (!string.IsNullOrEmpty(iv))
        {
            encryptInfo.IV = HexUtil.HexToBytes(iv);
        }
        // 自定义IV
        if (parserConfig.CustomeIV is { Length: > 0 }) 
        {
            encryptInfo.IV = parserConfig.CustomeIV;
        }

        // FairPlay 的 IV 随 KEY 下发，清单可能不写；此时按分片序号推算的 IV 是错误的。fMP4 自带 IV，不受影响。
        if (encryptInfo.IV == null && parserConfig.CustomeKey is { Length: > 0 } &&
            (parserConfig.CustomMethod ?? encryptInfo.Method) == EncryptMethod.SAMPLE_AES &&
            uri.StartsWith("skd://", StringComparison.OrdinalIgnoreCase) && !m3u8Content.Contains("#EXT-X-MAP") &&
            Interlocked.Exchange(ref missingIvWarned, 1) == 0)
        {
            Logger.WarnMarkUp($"[darkorange3_1]{ResString.sampleAesMissingIv}[/]");
        }

        var isAes128 = (parserConfig.CustomMethod ?? encryptInfo.Method) is EncryptMethod.AES_128 or EncryptMethod.AES_128_ECB;

        // KEY
        try
        {
            if (parserConfig.CustomeKey is { Length: > 0 })
            {
                encryptInfo.Key = (parserConfig.CustomMethod ?? encryptInfo.Method) == EncryptMethod.SAMPLE_AES
                    ? NormalizeAes128Key(parserConfig.CustomeKey) : parserConfig.CustomeKey;
            }
            else if (uri.ToLower().StartsWith("base64:"))
            {
                encryptInfo.Key = DecodeInlineKey(uri[7..], isAes128);
            }
            else if (uri.ToLower().StartsWith("data:;base64,"))
            {
                encryptInfo.Key = DecodeInlineKey(uri[13..], isAes128);
            }
            else if (uri.ToLower().StartsWith("data:text/plain;base64,"))
            {
                encryptInfo.Key = DecodeInlineKey(uri[23..], isAes128);
            }
            else if (File.Exists(uri))
            {
                encryptInfo.Key = File.ReadAllBytes(uri);
            }
            else if (!string.IsNullOrEmpty(uri))
            {
                var segUrl = PreProcessUrl(ParserUtil.CombineURL(m3u8Url, uri), parserConfig);
                var cacheKey = (Url: segUrl, Method: parserConfig.CustomMethod ?? encryptInfo.Method);
                if (KeyCache.TryGetValue(cacheKey, out var cachedKey))
                {
                    encryptInfo.Key = cachedKey;
                    goto keyDone;
                }

                // 直播 key 失败后重刷最新清单，避免在一个旧 key 上重试而阻塞其他轨道刷新。
                var retryCount = liveRefresh ? 0 : parserConfig.KeyRetryCount;
                byte[] bytes;
                getHttpKey:
                try
                {
                    bytes = HTTPUtil.GetBytesAsync(segUrl, parserConfig.Headers, cancellationToken, requestTimeout).GetAwaiter().GetResult();
                }
                catch (Exception _ex) when (!_ex.Message.Contains("scheme is not supported."))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    // 直播由录制器统一提示断网和恢复，避免持续重试时每次都刷屏。
                    if (!liveRefresh)
                        Logger.WarnMarkUp($"[grey]{_ex.Message.EscapeMarkup()} retryCount: {retryCount}[/]");
                    if (retryCount-- > 0)
                    {
                        Task.Delay(1000, cancellationToken).GetAwaiter().GetResult();
                        goto getHttpKey;
                    }
                    throw;
                }
                // 校验通过后再缓存，避免无效 key 被后续清单复用。
                encryptInfo.Key = isAes128 ? NormalizeAes128Key(bytes) : bytes;
                KeyCache[cacheKey] = encryptInfo.Key!;
            }
            keyDone:;
            // 缺少 key 时同样无法解密，需在下载分片前终止。
            if (isAes128)
                encryptInfo.Key = NormalizeAes128Key(encryptInfo.Key) ?? throw new InvalidHLSKeyException(ResString.hlsKeyMissing);
        }
        // 直播刷新保留网络异常交给录制器重试，避免把新 key 下载失败误判为未知加密。
        // 无效的 AES-128 key 无法解密任何分片，必须在下载分片前终止，不能当作未知加密继续下载。
        catch (Exception ex) when (ex is not InvalidHLSKeyException && (!liveRefresh ||
            (!RetryUtil.IsTransientNetworkError(ex) && ex is not HttpRequestException)))
        {
            Logger.Error(ResString.cmd_loadKeyFailed + ": " + ex.Message);
            encryptInfo.Method = EncryptMethod.UNKNOWN;
        }

        if (parserConfig.CustomMethod == null) return encryptInfo;
        
        // 处理自定义加密方式
        encryptInfo.Method = parserConfig.CustomMethod.Value;
        Logger.Warn("METHOD changed from {} to {}", method, encryptInfo.Method);

        return encryptInfo;
    }

    /// <summary>
    /// AES-128 密钥必须为 16 字节。部分服务器以 HEX 或 Base64 文本返回密钥，这里转换为原始字节；
    /// 其它长度（如二次加密的密钥）提前报错，避免下载开始后在解密分片时崩溃。
    /// </summary>
    internal static byte[]? NormalizeAes128Key(byte[]? key)
    {
        if (key == null || key.Length == 16)
            return key;
        if (key.Length <= 64 && key.All(b => b is >= 0x20 and < 0x7F or (byte)'\r' or (byte)'\n' or (byte)'\t'))
        {
            var text = Encoding.ASCII.GetString(key).Trim();
            if (HexUtil.TryParseHexString(text, out var hexKey) && hexKey!.Length == 16)
                return hexKey;
            if (HexUtil.TryParseBase64(text, out var base64Hex) && base64Hex!.Length == 32)
                return HexUtil.HexToBytes(base64Hex);
        }
        throw new InvalidHLSKeyException(string.Format(ResString.hlsKeyInvalidLength, key.Length));
    }

    private static byte[] DecodeInlineKey(string base64, bool isAes128)
    {
        try
        {
            return Convert.FromBase64String(base64);
        }
        catch (FormatException) when (isAes128)
        {
            throw new InvalidHLSKeyException(ResString.hlsKeyInvalidInline);
        }
    }

    /// <summary>
    /// 预处理URL
    /// </summary>
    private string PreProcessUrl(string url, ParserConfig parserConfig)
    {
        foreach (var p in parserConfig.UrlProcessors)
        {
            if (p.CanProcess(ExtractorType.HLS, url, parserConfig))
            {
                url = p.Process(url, parserConfig);
            }
        }

        return url;
    }
}

public sealed class InvalidHLSKeyException(string message) : Exception(message);
