namespace N_m3u8DL_RE.Entity;

internal class DownloadResult
{
    public bool Success => (ActualContentLength != null && RespContentLength != null) ? (RespContentLength == ActualContentLength) : (ActualContentLength != null);
    public long? RespContentLength { get; set; }
    public long? ActualContentLength { get; set; }
    public long CreditedHttpBytes { get; set; } // 后处理未能提交分片时可回退的字节
    public bool ImageHeader { get; set; } = false; // 图片伪装
    public bool GzipHeader { get; set; } = false; // GZip压缩
    public required string ActualFilePath { get; set; }
}