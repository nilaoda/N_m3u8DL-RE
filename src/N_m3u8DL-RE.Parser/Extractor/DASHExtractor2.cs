using N_m3u8DL_RE.Common.Entity;
using N_m3u8DL_RE.Common.Enum;
using N_m3u8DL_RE.Common.Log;
using N_m3u8DL_RE.Common.Util;
using N_m3u8DL_RE.Parser.Config;
using N_m3u8DL_RE.Parser.Constants;
using N_m3u8DL_RE.Parser.Util;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace N_m3u8DL_RE.Parser.Extractor;

// https://blog.csdn.net/leek5533/article/details/117750191
internal partial class DASHExtractor2 : IExtractor
{
    private static EncryptMethod DEFAULT_METHOD = EncryptMethod.CENC;

    public ExtractorType ExtractorType => ExtractorType.MPEG_DASH;

    private string MpdUrl = string.Empty;
    private string BaseUrl = string.Empty;
    private string MpdContent = string.Empty;
    private readonly TimeProvider timeProvider;
    public ParserConfig ParserConfig { get; set; }

    public DASHExtractor2(ParserConfig parserConfig, TimeProvider? timeProvider = null)
    {
        this.ParserConfig = parserConfig;
        this.timeProvider = timeProvider ?? TimeProvider.System;
        SetInitUrl();
    }


    private void SetInitUrl()
    {
        this.MpdUrl = ParserConfig.Url ?? string.Empty;
        this.BaseUrl = !string.IsNullOrEmpty(ParserConfig.BaseUrl) ? ParserConfig.BaseUrl : this.MpdUrl;
    }

    private string ExtendBaseUrl(XElement element, string oriBaseUrl)
    {
        var target = element.Elements().FirstOrDefault(e => e.Name.LocalName == "BaseURL");
        if (target != null)
        {
            oriBaseUrl = ParserUtil.CombineURL(oriBaseUrl, target.Value);
        }

        return oriBaseUrl;
    }

    private double? GetFrameRate(XElement element)
    {
        var frameRate = element.Attribute("frameRate")?.Value;
        if (frameRate == null) return null;

        // 帧率可以是整数(25)，也可以是分数(30000/1001)
        var parts = frameRate.Split('/', 2);
        var denominator = 1d;
        if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var numerator) ||
            (parts.Length == 2 && !double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out denominator)))
            return null;

        var d = Math.Round(numerator / denominator, 3);
        return double.IsFinite(d) && d > 0 ? d : null;
    }

    public Task<List<StreamSpec>> ExtractStreamsAsync(string rawText)
    {
        var streamList = new List<StreamSpec>();

        this.MpdContent = rawText;
        this.PreProcessContent();


        var xmlDocument = XDocument.Parse(MpdContent);

        // 选中第一个MPD节点
        var mpdElement = xmlDocument.Elements().First(e => e.Name.LocalName == "MPD");

        // 类型 static点播, dynamic直播
        var type = mpdElement.Attribute("type")?.Value;
        bool isLive = type == "dynamic";
        TimeSpan? minimumUpdatePeriod = null;
        var minimumUpdatePeriodValue = mpdElement.Attribute("minimumUpdatePeriod")?.Value;
        if (isLive && !string.IsNullOrWhiteSpace(minimumUpdatePeriodValue))
        {
            try
            {
                var value = XmlConvert.ToTimeSpan(minimumUpdatePeriodValue);
                if (value > TimeSpan.Zero) minimumUpdatePeriod = value;
            }
            catch (Exception ex) when (ex is FormatException or OverflowException)
            {
                // 无效的更新周期按未提供处理，仍可根据分片时长刷新。
            }
        }

        // 分片最大时长
        var maxSegmentDuration = mpdElement.Attribute("maxSegmentDuration")?.Value;
        // 分片从该时间起可用
        var availabilityStartTime = mpdElement.Attribute("availabilityStartTime")?.Value;
        // 直播允许回看的时间窗口长度
        var timeShiftBufferDepth = mpdElement.Attribute("timeShiftBufferDepth")?.Value;
        if (string.IsNullOrEmpty(timeShiftBufferDepth))
        {
            // 如果没有 默认一分钟有效
            timeShiftBufferDepth = "PT1M";
        }
        // 回看边界只使用服务端明确声明的窗口；展开分片用的默认一分钟不能限制显式历史时间线。
        TimeSpan? declaredBufferDepth = null;
        if (isLive && mpdElement.Attribute("timeShiftBufferDepth") is { } bufferAttribute)
        {
            try
            {
                var depth = XmlConvert.ToTimeSpan(bufferAttribute.Value);
                if (depth > TimeSpan.Zero) declaredBufferDepth = depth;
            }
            catch (Exception ex) when (ex is FormatException or OverflowException) { }
        }
        // MPD发布时间
        var publishTime = mpdElement.Attribute("publishTime")?.Value;
        // MPD总时长
        var mediaPresentationDuration = mpdElement.Attribute("mediaPresentationDuration")?.Value;

        // 读取在MPD开头定义的<BaseURL>，并替换本身的URL
        var baseUrlElement = mpdElement.Elements().FirstOrDefault(e => e.Name.LocalName == "BaseURL");
        if (baseUrlElement != null)
        {
            var baseUrl = baseUrlElement.Value;
            if (baseUrl.Contains("kkbox.com.tw/")) baseUrl = baseUrl.Replace("//https:%2F%2F", "//");
            this.BaseUrl = ParserUtil.CombineURL(this.MpdUrl, baseUrl);
        }

        // 全部Period
        var periods = mpdElement.Elements().Where(e => e.Name.LocalName == "Period").ToList();
        var periodTimings = ResolvePeriodTimings(periods, mediaPresentationDuration);
        var availableStart = DateTimeOffset.TryParse(availabilityStartTime, CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var parsedStart) ? (DateTimeOffset?)parsedStart : null;
        var livePosition = isLive && availableStart is { } origin
            ? (double?)(timeProvider.GetUtcNow() - origin).TotalSeconds : null;
        for (var periodIndex = 0; periodIndex < periods.Count; periodIndex++)
        {
            var period = periods[periodIndex];
            // 本Period时长
            var (periodStartSeconds, periodDurationSeconds) = periodTimings[periodIndex];
            // 直播清单可能提前公布下一个 Period，尚未开始时继续使用当前可用内容。
            if (livePosition is { } position && periodStartSeconds > position)
                continue;
            var periodDuration = periodDurationSeconds is { } seconds
                ? XmlConvert.ToString(TimeSpan.FromSeconds(seconds)) : period.Attribute("duration")?.Value;

            // 本Period ID
            var periodId = period.Attribute("id")?.Value;

            // 最终分片会使用的baseurl
            var segBaseUrl = this.BaseUrl;

            // 处理baseurl嵌套
            segBaseUrl = ExtendBaseUrl(period, segBaseUrl);

            var adaptationSetsBaseUrl = segBaseUrl;

            // 本Period中的全部AdaptationSet
            var adaptationSets = period.Elements().Where(e => e.Name.LocalName == "AdaptationSet");
            foreach (var adaptationSet in adaptationSets)
            {
                // 处理baseurl嵌套
                segBaseUrl = ExtendBaseUrl(adaptationSet, segBaseUrl);

                var representationsBaseUrl = segBaseUrl;

                var mimeType = adaptationSet.Attribute("contentType")?.Value ?? adaptationSet.Attribute("mimeType")?.Value;
                var frameRate = GetFrameRate(adaptationSet);
                // 本AdaptationSet中的全部Representation
                var representations = adaptationSet.Elements().Where(e => e.Name.LocalName == "Representation");
                foreach (var representation in representations)
                {
                    // 处理baseurl嵌套
                    segBaseUrl = ExtendBaseUrl(representation, segBaseUrl);

                    if (mimeType == null)
                    {
                        mimeType = representation.Attribute("contentType")?.Value ?? representation.Attribute("mimeType")?.Value ?? "";
                    }
                    var bandwidth = representation.Attribute("bandwidth");
                    StreamSpec streamSpec = new();
                    streamSpec.OriginalUrl = ParserConfig.OriginalUrl;
                    streamSpec.PeriodId = periodId;
                    streamSpec.Playlist = new Playlist
                    {
                        AvailabilityStartTime = isLive ? availableStart : null,
                        TimeShiftBufferDepth = declaredBufferDepth,
                    };
                    streamSpec.Playlist.MediaParts.Add(new MediaPart
                    {
                        PeriodIndex = periodIndex,
                        PeriodId = periodId,
                        PeriodStart = periodStartSeconds,
                        PeriodDuration = periodDurationSeconds,
                        RepresentationId = representation.Attribute("id")?.Value,
                    });
                    var mediaPart = streamSpec.Playlist.MediaParts[0];
                    streamSpec.GroupId = representation.Attribute("id")?.Value;
                    streamSpec.Bandwidth = Convert.ToInt32(bandwidth?.Value ?? "0");
                    streamSpec.Codecs = representation.Attribute("codecs")?.Value ?? adaptationSet.Attribute("codecs")?.Value;
                    streamSpec.Language = FilterLanguage(representation.Attribute("lang")?.Value ?? adaptationSet.Attribute("lang")?.Value);
                    // 公共属性可以写在 AdaptationSet 上，Representation 上的值优先
                    streamSpec.FrameRate = GetFrameRate(representation) ?? frameRate;
                    var width = (representation.Attribute("width") ?? adaptationSet.Attribute("width"))?.Value;
                    var height = (representation.Attribute("height") ?? adaptationSet.Attribute("height"))?.Value;
                    streamSpec.Resolution = width != null ? $"{width}x{height}" : null;
                    streamSpec.Url = MpdUrl;
                    streamSpec.MediaType = mimeType.Split('/')[0] switch
                    {
                        "text" => MediaType.SUBTITLES,
                        "audio" => MediaType.AUDIO,
                        _ => null
                    };
                    // 推测后缀名
                    var mType = representation.Attribute("mimeType")?.Value ?? adaptationSet.Attribute("mimeType")?.Value;
                    if (mType != null)
                    {
                        var mTypeSplit = mType.Split('/');
                        streamSpec.Extension = mTypeSplit.Length == 2 ? mTypeSplit[1] : null;
                    }
                    // 优化字幕场景识别
                    if (streamSpec.Codecs is "stpp" or "wvtt")
                    {
                        streamSpec.MediaType = MediaType.SUBTITLES;
                    }
                    ReadTrackMetadata(streamSpec, adaptationSet, representation);
                    if (streamSpec.HasRole(RoleType.Subtitle) || streamSpec.HasRole(RoleType.ForcedSubtitle))
                    {
                        streamSpec.MediaType = MediaType.SUBTITLES;
                        if (mType != null && mType.Contains("ttml"))
                            streamSpec.Extension = "ttml";
                    }
                    streamSpec.Playlist.IsLive = isLive;
                    streamSpec.Playlist.MinimumUpdatePeriod = minimumUpdatePeriod;
                    // 设置刷新间隔 timeShiftBufferDepth / 2
                    if (timeShiftBufferDepth != null)
                    {
                        streamSpec.Playlist.RefreshIntervalMs = XmlConvert.ToTimeSpan(timeShiftBufferDepth).TotalMilliseconds / 2;
                    }

                    // 读取声道数量
                    var audioChannelConfiguration = adaptationSet.Elements().Concat(representation.Elements()).FirstOrDefault(e => e.Name.LocalName == "AudioChannelConfiguration");
                    if (audioChannelConfiguration != null)
                    {
                        streamSpec.Channels = audioChannelConfiguration.Attribute("value")?.Value;
                    }

                    // 发布时间
                    if (!string.IsNullOrEmpty(publishTime))
                    {
                        streamSpec.PublishTime = DateTime.Parse(publishTime);
                    }


                    // 第一种形式 SegmentBase
                    var segmentBaseElement = representation.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentBase");
                    if (segmentBaseElement != null)
                    {
                        mediaPart.PresentationTimeOffset =
                            Convert.ToDouble(segmentBaseElement.Attribute("presentationTimeOffset")?.Value ?? "0", CultureInfo.InvariantCulture) /
                            Convert.ToDouble(segmentBaseElement.Attribute("timescale")?.Value ?? "1", CultureInfo.InvariantCulture);
                        // 处理init url
                        var initialization = segmentBaseElement.Elements().FirstOrDefault(e => e.Name.LocalName == "Initialization");
                        if (initialization != null)
                        {
                            var sourceURL = initialization.Attribute("sourceURL")?.Value;
                            if (sourceURL == null)
                            {
                                mediaPart.MediaSegments.Add
                                (
                                    new MediaSegment()
                                    {
                                        Index = 0,
                                        Url = segBaseUrl,
                                        Duration = XmlConvert.ToTimeSpan(periodDuration ?? mediaPresentationDuration ?? "PT0S").TotalSeconds
                                    }
                                );
                            }
                            else
                            {
                                var initUrl = ParserUtil.CombineURL(segBaseUrl, initialization.Attribute("sourceURL")?.Value!);
                                var initRange = initialization.Attribute("range")?.Value;
                                mediaPart.MediaInit = new MediaSegment();
                                mediaPart.MediaInit.Index = -1; // 便于排序
                                mediaPart.MediaInit.Url = initUrl;
                                if (initRange != null)
                                {
                                    var (start, expect) = ParserUtil.ParseRange(initRange);
                                    mediaPart.MediaInit.StartRange = start;
                                    mediaPart.MediaInit.ExpectLength = expect;
                                }
                            }
                        }
                    }

                    // 第二种形式 SegmentList.SegmentList
                    var segmentList = representation.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentList");
                    if (segmentList != null)
                    {
                        mediaPart.PresentationTimeOffset =
                            Convert.ToDouble(segmentList.Attribute("presentationTimeOffset")?.Value ?? "0", CultureInfo.InvariantCulture) /
                            Convert.ToDouble(segmentList.Attribute("timescale")?.Value ?? "1", CultureInfo.InvariantCulture);
                        var durationStr = segmentList.Attribute("duration")?.Value;
                        // 处理init url
                        var initialization = segmentList.Elements().FirstOrDefault(e => e.Name.LocalName == "Initialization");
                        if (initialization != null)
                        {
                            var initUrl = ParserUtil.CombineURL(segBaseUrl, initialization.Attribute("sourceURL")?.Value!);
                            var initRange = initialization.Attribute("range")?.Value;
                            mediaPart.MediaInit = new MediaSegment();
                            mediaPart.MediaInit.Index = -1; // 便于排序
                            mediaPart.MediaInit.Url = initUrl;
                            if (initRange != null)
                            {
                                var (start, expect) = ParserUtil.ParseRange(initRange);
                                mediaPart.MediaInit.StartRange = start;
                                mediaPart.MediaInit.ExpectLength = expect;
                            }
                        }
                        // 处理分片
                        var segmentURLs = segmentList.Elements().Where(e => e.Name.LocalName == "SegmentURL").ToList();
                        var timescaleStr = segmentList.Attribute("timescale")?.Value ?? "1";
                        for (int segmentIndex = 0; segmentIndex < segmentURLs.Count; segmentIndex++)
                        {
                            var segmentURL = segmentURLs.ElementAt(segmentIndex);
                            var mediaUrl = ParserUtil.CombineURL(segBaseUrl, segmentURL.Attribute("media")?.Value!);
                            var mediaRange = segmentURL.Attribute("mediaRange")?.Value;
                            var timesacle = Convert.ToInt32(timescaleStr);
                            var duration = Convert.ToInt64(durationStr);
                            MediaSegment mediaSegment = new();
                            mediaSegment.Duration = duration / (double)timesacle;
                            mediaSegment.PresentationTime = (mediaPart.PresentationTimeOffset ?? 0) + segmentIndex * duration / (double)timesacle;
                            mediaSegment.Url = mediaUrl;
                            mediaSegment.Index = segmentIndex;
                            if (mediaRange != null)
                            {
                                var (start, expect) = ParserUtil.ParseRange(mediaRange);
                                mediaSegment.StartRange = start;
                                mediaSegment.ExpectLength = expect;
                            }
                            mediaPart.MediaSegments.Add(mediaSegment);
                        }
                    }

                    // 第三种形式 SegmentTemplate+SegmentTimeline
                    // 通配符有$RepresentationID$ $Bandwidth$ $Number$ $Time$

                    // adaptationSets中的segmentTemplate
                    var segmentTemplateElementsOuter = adaptationSet.Elements().Where(e => e.Name.LocalName == "SegmentTemplate");
                    // representation中的segmentTemplate
                    var segmentTemplateElements = representation.Elements().Where(e => e.Name.LocalName == "SegmentTemplate");
                    if (segmentTemplateElements.Any() || segmentTemplateElementsOuter.Any())
                    {
                        // 优先使用最近的元素
                        var segmentTemplate = (segmentTemplateElements.FirstOrDefault() ?? segmentTemplateElementsOuter.FirstOrDefault())!;
                        var segmentTemplateOuter = (segmentTemplateElementsOuter.FirstOrDefault() ?? segmentTemplateElements.FirstOrDefault())!;
                        var varDic = new Dictionary<string, object?>();
                        // URL 模板必须使用清单中的原始 ID，显示用的 volumeAdjust 后缀不能带入 URL。
                        varDic[DASHTags.TemplateRepresentationID] = mediaPart.RepresentationId;
                        varDic[DASHTags.TemplateBandwidth] = bandwidth?.Value;
                        // presentationTimeOffset
                        var presentationTimeOffsetStr = segmentTemplate.Attribute("presentationTimeOffset")?.Value ?? segmentTemplateOuter.Attribute("presentationTimeOffset")?.Value ?? "0";
                        // timesacle
                        var timescaleStr = segmentTemplate.Attribute("timescale")?.Value ?? segmentTemplateOuter.Attribute("timescale")?.Value ?? "1";
                        mediaPart.PresentationTimeOffset =
                            Convert.ToDouble(presentationTimeOffsetStr, CultureInfo.InvariantCulture) /
                            Convert.ToDouble(timescaleStr, CultureInfo.InvariantCulture);
                        var durationStr = segmentTemplate.Attribute("duration")?.Value ?? segmentTemplateOuter.Attribute("duration")?.Value;
                        var startNumberStr = segmentTemplate.Attribute("startNumber")?.Value ?? segmentTemplateOuter.Attribute("startNumber")?.Value ?? "1";
                        // 处理init url
                        var initialization = segmentTemplate.Attribute("initialization")?.Value ?? segmentTemplateOuter.Attribute("initialization")?.Value;
                        if (initialization != null)
                        {
                            var _init = ParserUtil.ReplaceVars(initialization, varDic);
                            var initUrl = ParserUtil.CombineURL(segBaseUrl, _init);
                            mediaPart.MediaInit = new MediaSegment();
                            mediaPart.MediaInit.Index = -1; // 便于排序
                            mediaPart.MediaInit.Url = initUrl;
                        }
                        // 处理分片
                        var mediaTemplate = segmentTemplate.Attribute("media")?.Value ?? segmentTemplateOuter.Attribute("media")?.Value;
                        var segmentTimeline = segmentTemplate.Elements().FirstOrDefault(e => e.Name.LocalName == "SegmentTimeline");
                        if (segmentTimeline != null)
                        {
                            // 使用了SegmentTimeline 结果精确
                            var segNumber = Convert.ToInt64(startNumberStr);
                            var Ss = segmentTimeline.Elements().Where(e => e.Name.LocalName == "S");
                            var currentTime = 0L;
                            var segIndex = 0;
                            foreach (var S in Ss)
                            {
                                // 每个S元素包含三个属性:@t(start time)\@r(repeat count)\@d(duration)
                                var _startTimeStr = S.Attribute("t")?.Value;
                                var _durationStr = S.Attribute("d")?.Value;
                                var _repeatCountStr = S.Attribute("r")?.Value;

                                if (_startTimeStr != null) currentTime = Convert.ToInt64(_startTimeStr);
                                var _duration = Convert.ToInt64(_durationStr);
                                var timescale = Convert.ToInt32(timescaleStr);
                                var _repeatCount = Convert.ToInt64(_repeatCountStr);
                                if (_repeatCount < 0)
                                {
                                    // r=-1 重复到下一个显式 t 或本 Period 结束；结束时间在源时间轴上，
                                    // 需要加 PTO 并扣掉当前 t，不能重复整个 Period 的时长。
                                    var nextTime = S.ElementsAfterSelf().FirstOrDefault(e => e.Name.LocalName == "S")?.Attribute("t")?.Value;
                                    if (nextTime == null && periodDuration == null && mediaPresentationDuration == null && livePosition is { } liveTime)
                                    {
                                        // 未结束的直播 Period 按当前时间展开，只请求已经完整发布的分片，并限制在回看窗口内。
                                        var endTime = (liveTime - (periodStartSeconds ?? 0)) * timescale +
                                            Convert.ToDouble(presentationTimeOffsetStr, CultureInfo.InvariantCulture);
                                        var earliestTime = endTime - XmlConvert.ToTimeSpan(timeShiftBufferDepth!).TotalSeconds * timescale;
                                        var skipped = Math.Max(0, (long)Math.Floor((earliestTime - currentTime) / _duration));
                                        currentTime += skipped * _duration;
                                        segNumber += skipped;
                                        var count = (long)Math.Floor((endTime - currentTime) / _duration);
                                        if (count <= 0)
                                            continue;
                                        _repeatCount = count - 1;
                                    }
                                    else
                                    {
                                        var endTime = nextTime != null ? Convert.ToDouble(nextTime, CultureInfo.InvariantCulture)
                                            : XmlConvert.ToTimeSpan(periodDuration ?? mediaPresentationDuration ?? "PT0S").TotalSeconds * timescale
                                                + Convert.ToDouble(presentationTimeOffsetStr, CultureInfo.InvariantCulture);
                                        _repeatCount = Math.Max(0, (long)Math.Ceiling((endTime - currentTime) / _duration) - 1);
                                    }
                                }
                                varDic[DASHTags.TemplateTime] = currentTime;
                                varDic[DASHTags.TemplateNumber] = segNumber++;
                                var hasTime = mediaTemplate!.Contains(DASHTags.TemplateTime);
                                var media = ParserUtil.ReplaceVars(mediaTemplate!, varDic);
                                var mediaUrl = ParserUtil.CombineURL(segBaseUrl, media!);
                                MediaSegment mediaSegment = new();
                                mediaSegment.Url = mediaUrl;
                                if (hasTime)
                                    mediaSegment.NameFromVar = currentTime.ToString();
                                mediaSegment.Duration = _duration / (double)timescale;
                                mediaSegment.PresentationTime = currentTime / (double)timescale;
                                mediaSegment.Index = segIndex++;
                                mediaPart.MediaSegments.Add(mediaSegment);
                                for (long i = 0; i < _repeatCount; i++)
                                {
                                    currentTime += _duration;
                                    MediaSegment _mediaSegment = new();
                                    varDic[DASHTags.TemplateTime] = currentTime;
                                    varDic[DASHTags.TemplateNumber] = segNumber++;
                                    var _hashTime = mediaTemplate!.Contains(DASHTags.TemplateTime);
                                    var _media = ParserUtil.ReplaceVars(mediaTemplate!, varDic);
                                    var _mediaUrl = ParserUtil.CombineURL(segBaseUrl, _media);
                                    _mediaSegment.Url = _mediaUrl;
                                    _mediaSegment.Index = segIndex++;
                                    _mediaSegment.Duration = _duration / (double)timescale;
                                    _mediaSegment.PresentationTime = currentTime / (double)timescale;
                                    if (_hashTime)
                                        _mediaSegment.NameFromVar = currentTime.ToString();
                                    mediaPart.MediaSegments.Add(_mediaSegment);
                                }
                                currentTime += _duration;
                            }
                        }
                        else
                        {
                            // 没用SegmentTimeline 需要计算总分片数量 不精确
                            var timescale = Convert.ToInt32(timescaleStr);
                            var startNumber = Convert.ToInt64(startNumberStr);
                            var templateStartNumber = startNumber;
                            var duration = Convert.ToInt64(durationStr);
                            var totalNumber = (long)Math.Ceiling(XmlConvert.ToTimeSpan(periodDuration ?? mediaPresentationDuration ?? "PT0S").TotalSeconds * timescale / duration);
                            // 直播的情况，需要自己计算totalNumber
                            if (totalNumber == 0 && isLive)
                            {
                                var now = timeProvider.GetUtcNow();
                                var availableTime = DateTimeOffset.Parse(availabilityStartTime!, CultureInfo.InvariantCulture);
                                // 按可用时间和 Period 起点计算已发布的时长；PTO 只用于源时间映射，不改变分片编号。
                                var endTime = (now - availableTime).TotalSeconds - (periodStartSeconds ?? 0);
                                var updateTs = XmlConvert.ToTimeSpan(timeShiftBufferDepth!);
                                // 只展开回看窗口内已完整发布的分片，编号仍相对模板的原始 startNumber。
                                var skipped = Math.Max(0, (long)Math.Floor((endTime - updateTs.TotalSeconds) * timescale / duration));
                                startNumber += skipped;
                                totalNumber = Math.Max(0, (long)Math.Floor(endTime * timescale / duration) - skipped);
                            }
                            for (long index = startNumber, segIndex = 0; index < startNumber + totalNumber; index++, segIndex++)
                            {
                                varDic[DASHTags.TemplateNumber] = index;
                                var hasNumber = mediaTemplate!.Contains(DASHTags.TemplateNumber);
                                var media = ParserUtil.ReplaceVars(mediaTemplate!, varDic);
                                var mediaUrl = ParserUtil.CombineURL(segBaseUrl, media!);
                                MediaSegment mediaSegment = new();
                                mediaSegment.Url = mediaUrl;
                                if (hasNumber)
                                    mediaSegment.NameFromVar = index.ToString();
                                mediaSegment.Index = isLive ? index : segIndex; // 直播直接用startNumber
                                mediaSegment.Duration = duration / (double)timescale;
                                // 直播窗口会移动起始编号，源时间仍从模板原始 startNumber 对应的 PTO 起算。
                                mediaSegment.PresentationTime = (mediaPart.PresentationTimeOffset ?? 0) +
                                    (index - templateStartNumber) * duration / (double)timescale;
                                mediaPart.MediaSegments.Add(mediaSegment);
                            }
                        }
                    }

                    // 去除重复分片(重叠Period/SegmentTimeline/connectivity duplicates等会导致同一分片被引用多次)
                    // 以 URL + 字节范围 作为唯一标识, 保持原始顺序, 避免同一分片被下载两次 (#684)
                    var _segs = mediaPart.MediaSegments;
                    if (_segs.Count > 1)
                    {
                        var _seen = new HashSet<string>();
                        var _deduped = _segs.Where(s => _seen.Add($"{s.Url}|{s.StartRange}|{s.ExpectLength}")).ToList();
                        if (_deduped.Count != _segs.Count)
                        {
                            Logger.Debug($"[DASH] removed {_segs.Count - _deduped.Count} duplicate segment(s) in {streamSpec.GroupId}");
                            mediaPart.MediaSegments = _deduped;
                        }
                    }

                    // 没有分片描述时可直接使用 BaseURL；直播的空 SegmentList/Timeline 应等待媒体发布。
                    if (mediaPart.MediaSegments.Count == 0 && !(isLive &&
                        (segmentList != null || segmentTemplateElements.Any() || segmentTemplateElementsOuter.Any())))
                    {
                        mediaPart.MediaSegments.Add
                        (
                            new MediaSegment()
                            {
                                Index = 0,
                                Url = segBaseUrl,
                                Duration = XmlConvert.ToTimeSpan(periodDuration ?? mediaPresentationDuration ?? "PT0S").TotalSeconds
                            }
                        );
                    }

                    // 判断加密情况
                    if (adaptationSet.Elements().Concat(representation.Elements()).Any(e => e.Name.LocalName == "ContentProtection"))
                    {
                        if (mediaPart.MediaInit != null)
                        {
                            mediaPart.MediaInit.EncryptInfo.Method = DEFAULT_METHOD;
                        }
                        foreach (var item in mediaPart.MediaSegments)
                        {
                            item.EncryptInfo.Method = DEFAULT_METHOD;
                        }

                        // 尝试从 cenc:default_KID 提取 KID
                        XNamespace cencNs = "urn:mpeg:cenc:2013";
                        var cpKid = adaptationSet.Elements().Concat(representation.Elements())
                            .FirstOrDefault(e => e.Name.LocalName == "ContentProtection" && e.Attribute(cencNs + "default_KID") != null);
                        if (cpKid != null && mediaPart.MediaInit != null)
                        {
                            var kidRaw = cpKid.Attribute(cencNs + "default_KID")!.Value;
                            // UUID格式 -> 十六进制小写无分隔符
                            mediaPart.MediaInit.EncryptInfo.KID = kidRaw.Replace("-", "").ToLower();
                        }
                    }

                    mediaPart.Codecs = streamSpec.Codecs;
                    // 处理同一轨道分散在不同 Period 的情况；点播先保留 Period，选流后再编排。
                    // 直播以最新可用 Period 的信息展示轨道，并保留录制窗口；匹配使用清单顺序而非 Period ID。
                    var _index = isLive ? streamList.FindIndex(_f =>
                        _f.Playlist!.MediaParts[^1].PeriodIndex != periodIndex && _f.GroupId == streamSpec.GroupId &&
                        _f.Resolution == streamSpec.Resolution && _f.MediaType == streamSpec.MediaType &&
                        _f.Language == streamSpec.Language && _f.VolumeAdjust == streamSpec.VolumeAdjust &&
                        _f.GetRoleKey() == streamSpec.GetRoleKey() &&
                        (_f.Name == streamSpec.Name || string.IsNullOrEmpty(_f.Name) || string.IsNullOrEmpty(streamSpec.Name))) : -1;
                    if (isLive && _index < 0)
                    {
                        // Representation ID 可以随 Period 改变；只有唯一的同配置、同用途轨道才允许接续。
                        var compatible = streamList.Where(s => s.Playlist!.MediaParts[^1].PeriodIndex != periodIndex &&
                            SameLiveTrack(s, streamSpec) && s.Bandwidth == streamSpec.Bandwidth).ToList();
                        if (compatible.Count == 1)
                            _index = streamList.IndexOf(compatible[0]);
                    }
                    // 修复mp4类型字幕；只有 init 的直播轨道也需规范化，后续刷新才能正确处理字幕。
                    if (streamSpec is { MediaType: MediaType.SUBTITLES, Extension: "mp4" })
                    {
                        streamSpec.Extension = "m4s";
                    }
                    if (_index < 0 || mediaPart.MediaSegments.Count > 0)
                    {
                        // 分片默认后缀m4s
                        if (streamSpec.MediaType != MediaType.SUBTITLES && (streamSpec.Extension == null || streamSpec.Playlist.MediaParts.Sum(x => x.MediaSegments.Count) > 1))
                        {
                            streamSpec.Extension = "m4s";
                        }
                        if (_index < 0)
                            streamList.Add(streamSpec);
                        else
                        {
                            var previous = streamList[_index];
                            // 兼容轨道保留窗口中的 Period 及各自的 init，跨边界刷新时不会丢失上一段的尾片。
                            if (previous.Codecs == streamSpec.Codecs && previous.Channels == streamSpec.Channels)
                                streamSpec.Playlist.MediaParts.InsertRange(0, previous.Playlist!.MediaParts);
                            streamList[_index] = streamSpec;
                        }
                    }
                    else
                    {
                        // 新 Period 的部分轨道可能只有 init；保留其初始化信息和兼容轨道的尾片等待刷新。
                        var previous = streamList[_index];
                        if (previous.Codecs == streamSpec.Codecs && previous.Channels == streamSpec.Channels)
                            streamSpec.Playlist.MediaParts.InsertRange(0, previous.Playlist!.MediaParts);
                        streamList.Add(streamSpec);
                    }
                    // 恢复BaseURL相对位置
                    segBaseUrl = representationsBaseUrl;
                }
                // 恢复BaseURL相对位置
                segBaseUrl = adaptationSetsBaseUrl;
            }
        }

        if (isLive && streamList.Count > 0)
        {
            // 过往 Period 独有的清晰度/音轨已不属于当前直播，不能因码率更高而选中旧内容。
            var availableParts = streamList.SelectMany(s => s.Playlist!.MediaParts)
                .Where(part => part.MediaSegments.Count > 0).ToList();
            var latestPeriod = availableParts.Count > 0 ? availableParts.Max(part => part.PeriodIndex)
                : streamList.Max(s => s.Playlist!.MediaParts[^1].PeriodIndex);
            streamList.RemoveAll(s => s.Playlist!.MediaParts[^1].PeriodIndex != latestPeriod);
            foreach (var stream in streamList)
            {
                // 相邻 Period 也可能引用同一分片；仅在初始化信息相同时去重，保留各段的解码边界。
                var seen = new HashSet<string>();
                foreach (var part in stream.Playlist!.MediaParts)
                    part.MediaSegments = part.MediaSegments.Where(s => seen.Add(
                        $"{part.MediaInit?.Url}|{part.MediaInit?.StartRange}|{part.MediaInit?.ExpectLength}|{part.MediaInit?.EncryptInfo.KID}|{s.Url}|{s.StartRange}|{s.ExpectLength}")).ToList();
            }
        }

        // 为视频设置默认轨道
        var aL = streamList.Where(s => s.MediaType == MediaType.AUDIO).ToList();
        var sL = streamList.Where(s => s.MediaType == MediaType.SUBTITLES).ToList();
        foreach (var item in streamList.Where(item => !string.IsNullOrEmpty(item.Resolution)))
        {
            if (aL.Count != 0)
            {
                item.AudioId = aL.OrderByDescending(x => x.Bandwidth).First().GroupId;
            }
            if (sL.Count != 0)
            {
                item.SubtitleId = sL.OrderByDescending(x => x.Bandwidth).First().GroupId;
            }
        }

        return Task.FromResult(streamList);
    }

    private static void ReadTrackMetadata(StreamSpec stream, XElement adaptationSet, XElement representation)
    {
        const string roleScheme = "urn:mpeg:dash:role:2011";
        const string audioPurposeScheme = "urn:tva:metadata:cs:AudioPurposeCS:2007";
        var elements = representation.Elements().Concat(adaptationSet.Elements()).ToList();
        // 最近一级的有效 Label 优先；名称也用于区分同语言的普通、增强等音轨。
        stream.Name = elements.FirstOrDefault(e => e.Name.LocalName == "Label" && !string.IsNullOrWhiteSpace(e.Value))?.Value.Trim();
        stream.VolumeAdjust = (representation.Attribute("volumeAdjust") ?? adaptationSet.Attribute("volumeAdjust"))?.Value.Trim();
        if (string.IsNullOrEmpty(stream.VolumeAdjust))
            stream.VolumeAdjust = null;
        else
            stream.GroupId += "-" + stream.VolumeAdjust;

        foreach (var element in elements.Where(e => e.Name.LocalName == "Role"))
        {
            var scheme = element.Attribute("schemeIdUri")?.Value;
            var value = element.Attribute("value")?.Value.Trim().Replace("-", "");
            // 不同描述方案可能使用同名值，不能把未知方案误当成 DASH Role。
            if ((scheme == null || scheme == roleScheme) && Enum.TryParse(value, true, out RoleType role) &&
                string.Equals(role.ToString(), value, StringComparison.OrdinalIgnoreCase) &&
                !stream.Roles.Contains(role))
                stream.Roles.Add(role);
        }
        // 口述影像也可能由 Accessibility 标记：BBC 使用 TVA 的 1，Dolby 使用 DASH Role 的 description。
        // 仅对音频和已知方案映射用途，保留原有 alternate/dub 等 Role 供筛选。
        if (stream.MediaType == MediaType.AUDIO && elements.Any(e => e.Name.LocalName == "Accessibility" &&
                (e.Attribute("schemeIdUri")?.Value == audioPurposeScheme && e.Attribute("value")?.Value.Trim() == "1" ||
                 e.Attribute("schemeIdUri")?.Value == roleScheme && e.Attribute("value")?.Value.Trim() == "description")) &&
            !stream.Roles.Contains(RoleType.Description))
            stream.Roles.Add(RoleType.Description);

        // main 可以与具体用途并存；保留全部 Role，同时优先用具体用途匹配跨 Period 的轨道。
        if (stream.HasRole(RoleType.ForcedSubtitle))
            stream.Role = RoleType.ForcedSubtitle;
        else if (stream.HasRole(RoleType.Subtitle))
            stream.Role = RoleType.Subtitle;
        else if (stream.HasRole(RoleType.Description))
            stream.Role = RoleType.Description;
        else if (stream.Roles.Count > 0)
            stream.Role = stream.Roles.Order().FirstOrDefault(role => role != RoleType.Main, stream.Roles[0]);
    }

    private static bool SameLiveTrack(StreamSpec first, StreamSpec second) =>
        first.MediaType == second.MediaType && first.Codecs == second.Codecs &&
        first.Resolution == second.Resolution && first.Channels == second.Channels &&
        string.Equals(first.Language, second.Language, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(first.Name, second.Name, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(first.VolumeAdjust, second.VolumeAdjust, StringComparison.OrdinalIgnoreCase) &&
        first.GetRoleKey() == second.GetRoleKey();

    /// <summary>
    /// 如果有非法字符 返回und
    /// </summary>
    /// <param name="v"></param>
    /// <returns></returns>
    private string? FilterLanguage(string? v)
    {
        if (v == null) return null;
        return LangCodeRegex().IsMatch(v) ? v : "und";
    }

    private static (double? Start, double? Duration)[] ResolvePeriodTimings(List<XElement> periods, string? presentationDuration)
    {
        static double? Read(string? value) => value == null ? null : XmlConvert.ToTimeSpan(value).TotalSeconds;
        var starts = periods.Select(p => Read(p.Attribute("start")?.Value)).ToArray();
        var durations = periods.Select(p => Read(p.Attribute("duration")?.Value)).ToArray();
        if (starts.Length == 0)
            return [];
        starts[0] ??= 0;
        var end = Read(presentationDuration);
        // start/duration 可以相互推导，不能把整个 MPD 时长当作每个 Period 时长。
        for (var pass = 0; pass < periods.Count; pass++)
        {
            for (var i = 0; i < periods.Count; i++)
            {
                if (i > 0 && starts[i - 1] is { } previousStart && durations[i - 1] is { } previousDuration)
                    starts[i] ??= previousStart + previousDuration;
                var nextStart = i + 1 < periods.Count ? starts[i + 1] : end;
                if (starts[i] is { } start && nextStart is { } stop && stop >= start)
                    durations[i] ??= stop - start;
            }
        }
        return starts.Select((start, i) => (start, durations[i])).ToArray();
    }

    public async Task RefreshPlayListAsync(List<StreamSpec> streamSpecs, CancellationToken cancellationToken = default, TimeSpan? requestTimeout = null)
    {
        if (streamSpecs.Count == 0) return;

        var (rawText, url) = ("", ParserConfig.Url);
        try
        {
            (rawText, url) = await HTTPUtil.GetWebSourceAndNewUrlAsync(ParserConfig.Url, ParserConfig.Headers, cancellationToken, requestTimeout);
        }
        catch (HttpRequestException) when (ParserConfig.Url!= ParserConfig.OriginalUrl)
        {
            // 当URL无法访问时，再请求原始URL
            (rawText, url) = await HTTPUtil.GetWebSourceAndNewUrlAsync(ParserConfig.OriginalUrl, ParserConfig.Headers, cancellationToken, requestTimeout);
        }

        ParserConfig.Url = url;
        SetInitUrl();

        var newStreams = await ExtractStreamsAsync(rawText);
        foreach (var streamSpec in streamSpecs)
        {
            // 多种增强音轨可能共用 init；显示文本和 init 匹配都必须先约束用途和增强级别。
            var tracks = newStreams.Where(n => n.MediaType == streamSpec.MediaType &&
                string.Equals(n.Language, streamSpec.Language, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(n.VolumeAdjust, streamSpec.VolumeAdjust, StringComparison.OrdinalIgnoreCase) &&
                n.GetRoleKey() == streamSpec.GetRoleKey()).ToList();
            var candidates = tracks.Where(n => string.Equals(n.Name, streamSpec.Name, StringComparison.OrdinalIgnoreCase)).ToList();
            // 优先使用稳定 ID，并校验媒体配置；码率或 Label 暂时变化时也能刷新无 init 的流。
            // 必须在全部同用途音轨中查找，否则另一条无名称音轨会挡住新出现的 Label。
            var match = tracks.Where(n => streamSpec.GroupId != null && n.GroupId == streamSpec.GroupId &&
                (string.Equals(n.Name, streamSpec.Name, StringComparison.OrdinalIgnoreCase) ||
                 string.IsNullOrEmpty(n.Name) || string.IsNullOrEmpty(streamSpec.Name)) &&
                n.Codecs == streamSpec.Codecs && n.Resolution == streamSpec.Resolution && n.Channels == streamSpec.Channels);
            if (!match.Any())
                match = candidates.Where(n => n.ToShortString() == streamSpec.ToShortString());
            if (!match.Any())
            {
                var previousPart = streamSpec.Playlist?.MediaParts.LastOrDefault();
                var compatible = candidates.Where(n => SameLiveTrack(n, streamSpec)).ToList();
                var sameBandwidth = compatible.Where(n => n.Bandwidth == streamSpec.Bandwidth).ToList();
                if (sameBandwidth.Count == 1)
                    compatible = sameBandwidth;
                // 只在 Period 确实切换且配置唯一时回退，不能把同一 Period 中身份不明的音轨猜成另一条。
                if (compatible.Count == 1 && previousPart != null &&
                    (compatible[0].PeriodId != previousPart.PeriodId ||
                     compatible[0].Playlist!.MediaParts[^1].PeriodStart != previousPart.PeriodStart))
                    match = compatible;
            }
            // ID/码率变化时可按 init 回退，但不能把两个缺少 init 的流当成相同流。
            if (!match.Any())
            {
                var initUrl = streamSpec.Playlist?.MediaParts.FirstOrDefault()?.MediaInit?.Url;
                var initTracks = tracks.Where(n => initUrl != null &&
                    n.Playlist?.MediaParts.FirstOrDefault()?.MediaInit?.Url == initUrl).ToList();
                var sameName = initTracks.Where(n => string.Equals(n.Name, streamSpec.Name, StringComparison.OrdinalIgnoreCase)).ToList();
                // 共享 init 时，已知名称必须匹配；全无名称的旧清单仍沿用原有回退。
                // 若名称发生补齐/缺失，只有唯一 init 候选能证明身份，不能把空名称当成匹配依据。
                if (sameName.Count > 0 && (!string.IsNullOrEmpty(streamSpec.Name) || initTracks.All(n => string.IsNullOrEmpty(n.Name))))
                    match = sameName;
                else if (initTracks.Count == 1 && (string.IsNullOrEmpty(streamSpec.Name) || string.IsNullOrEmpty(initTracks[0].Name)))
                    match = initTracks;
                else
                    match = [];
            }

            var matched = match.FirstOrDefault();
            if (matched != null)
            {
                streamSpec.Playlist!.MediaParts = matched.Playlist!.MediaParts;
                streamSpec.Playlist.IsLive = matched.Playlist.IsLive;
                streamSpec.Playlist.MinimumUpdatePeriod = matched.Playlist.MinimumUpdatePeriod;
                // 最终清单可能省略直播原点，已确认的原点仍用于历史分片时间映射。
                streamSpec.Playlist.AvailabilityStartTime = matched.Playlist.AvailabilityStartTime ?? streamSpec.Playlist.AvailabilityStartTime;
                streamSpec.Playlist.TimeShiftBufferDepth = matched.Playlist.TimeShiftBufferDepth;
                streamSpec.GroupId = matched.GroupId;
                streamSpec.PeriodId = matched.PeriodId;
                streamSpec.PublishTime = matched.PublishTime;
                // 首次补齐的 Label 也要保留为身份依据，后续不能再把不同名称都当成缺失。
                streamSpec.Name ??= matched.Name;
            }
        }
        // 这里才调用URL预处理器，节省开销
        await ProcessUrlAsync(streamSpecs);
    }

    private Task ProcessUrlAsync(List<StreamSpec> streamSpecs)
    {
        foreach (var streamSpec in streamSpecs)
        {
            var playlist = streamSpec.Playlist;
            if (playlist == null) continue;
            
            var inits = playlist.MediaParts.Select(part => part.MediaInit)
                .OfType<MediaSegment>().Distinct<MediaSegment>(ReferenceEqualityComparer.Instance);
            foreach (MediaSegment init in inits)
            {
                init.Url = PreProcessUrl(init.Url);
            }
            for (var ii = 0; ii < playlist!.MediaParts.Count; ii++)
            {
                var part = playlist.MediaParts[ii];
                foreach (var mediaSegment in part.MediaSegments)
                {
                    mediaSegment.Url = PreProcessUrl(mediaSegment.Url);
                }
            }
        }

        return Task.CompletedTask;
    }

    public async Task FetchPlayListAsync(List<StreamSpec> streamSpecs)
    {
        // 这里才调用URL预处理器，节省开销
        await ProcessUrlAsync(streamSpecs);
    }

    public string PreProcessUrl(string url)
    {
        foreach (var p in ParserConfig.UrlProcessors)
        {
            if (p.CanProcess(ExtractorType, url, ParserConfig))
            {
                url = p.Process(url, ParserConfig);
            }
        }

        return url;
    }

    public void PreProcessContent()
    {
        foreach (var p in ParserConfig.ContentProcessors)
        {
            if (p.CanProcess(ExtractorType, MpdContent, ParserConfig))
            {
                MpdContent = p.Process(MpdContent, ParserConfig);
            }
        }
    }

    [GeneratedRegex(@"^[\w_\-\d]+$")]
    private static partial Regex LangCodeRegex();
}
