using System.Text.RegularExpressions;
using N_m3u8DL_RE.Common.Entity;
using N_m3u8DL_RE.Util;
using Shouldly;
using N_m3u8DL_RE.Entity;

namespace N_m3u8DL_RE.Tests.Util;

public class FilterUtilTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CountAndDurationBoundsIncludeEquality(bool byDuration, bool minimum)
    {
        var streams = Enumerable.Range(1, 3).Select(count => new StreamSpec
        {
            Playlist = new() { MediaParts = [new()
            {
                MediaSegments = Enumerable.Range(0, count).Select(_ => new MediaSegment { Duration = 1 }).ToList()
            }] }
        }).ToArray();
        var filter = new StreamFilter { For = "all" };
        if (byDuration)
        {
            if (minimum) filter.PlaylistMinDur = 2;
            else filter.PlaylistMaxDur = 2;
        }
        else
        {
            if (minimum) filter.SegmentsMinCount = 2;
            else filter.SegmentsMaxCount = 2;
        }

        var expected = minimum ? streams[1..] : streams[..2];
        Assert.Equal(expected, FilterUtil.DoFilterKeep(streams, filter));
        Assert.Equal(minimum ? streams[..1] : streams[2..], FilterUtil.DoFilterDrop(streams, filter));

        var exact = new StreamFilter { For = "all", SegmentsMinCount = 2, SegmentsMaxCount = 2,
            PlaylistMinDur = 2, PlaylistMaxDur = 2 };
        Assert.Same(streams[1], Assert.Single(FilterUtil.DoFilterKeep(streams, exact)));
    }

    [Fact]
    public void DropByUrlPreservesAnotherStreamWithTheSameName()
    {
        var first = new StreamSpec { Name = "Channel A", Url = "https://example.test/first" };
        var second = new StreamSpec { Name = "Channel A", Url = "https://example.test/second" };
        var remaining = FilterUtil.DoFilterDrop([first, second], new StreamFilter
        {
            UrlReg = new Regex("/first$"), For = "all"
        });
        Assert.Same(second, Assert.Single(remaining));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RangeAcrossPartsUsesOriginalTimelineAndRemovesUnusedInit(bool byIndex)
    {
        var init = new MediaSegment { Url = "content-init" };
        var stream = new StreamSpec { Playlist = new() { MediaParts =
        [
            new() { MediaInit = new() { Url = "discarded-init" },
                MediaSegments = [new() { Index = 0, Duration = 2 }, new() { Index = 1, Duration = 2 }] },
            new() { MediaInit = init,
                MediaSegments = [new() { Index = 2, Duration = 2 }, new() { Index = 3, Duration = 2 }] },
        ] } };
        var range = byIndex ? new CustomRange { InputStr = "2-2", StartSegIndex = 2, EndSegIndex = 2 }
            : new CustomRange { InputStr = "00:00:04-00:00:05", StartSec = 4, EndSec = 5 };
        FilterUtil.ApplyCustomRange([stream], range);
        var part = Assert.Single(stream.Playlist.MediaParts);
        Assert.Same(init, part.MediaInit);
        Assert.Equal(2, Assert.Single(part.MediaSegments).Index);
        Assert.Equal(4, stream.SkippedDuration);
    }

    [Fact]
    public void CleanAd_RemovesOrphanInitAndPreservesRemainingPartInit()
    {
        var contentInit = new MediaSegment { Url = "https://example.com/content-init.mp4" };
        var stream = new StreamSpec { Playlist = new Playlist { MediaParts =
        [
            new() { MediaInit = new() { Url = "https://example.com/init-1.mp4" },
                MediaSegments = [new() { Url = "https://example.com/ad/1.m4s" }] },
            new() { MediaInit = contentInit,
                MediaSegments = [new() { Url = "https://example.com/content/1.m4s" }] },
        ] } };
        FilterUtil.CleanAd([stream], ["/ad/"]);
        var part = Assert.Single(stream.Playlist.MediaParts);
        Assert.Same(contentInit, part.MediaInit);
        Assert.Single(part.MediaSegments);
    }

    [Fact]
    public void CleanAd_AllMediaRemovedLeavesNoInitEvenWhenInitUrlDoesNotMatch()
    {
        var stream = new StreamSpec { Playlist = new Playlist { MediaParts =
        [new() { MediaInit = new() { Url = "https://example.com/init.mp4" },
            MediaSegments = [new() { Url = "https://example.com/ad/1.m4s" }] }] } };
        FilterUtil.CleanAd([stream], ["/ad/"]);
        Assert.Empty(stream.Playlist.MediaParts);
        Assert.Equal(0, stream.SegmentsCount);
    }

    [Fact]
    public void CleanAd_InitMatchRemovesItsDependentMedia()
    {
        var stream = new StreamSpec { Playlist = new Playlist { MediaParts =
        [new() { MediaInit = new() { Url = "https://example.com/ad/init.mp4" },
            MediaSegments = [new() { Url = "https://example.com/video/1.m4s" }] }] } };
        FilterUtil.CleanAd([stream], ["/ad/"]);
        Assert.Empty(stream.Playlist.MediaParts);
    }

    [Fact]
    public void ParseAdKeywords_NullKeywords_ReturnsEmptyList()
    {
        FilterUtil.ParseAdKeywords(null).ShouldBeEmpty();
    }

    [Fact]
    public void ParseAdKeywords_CompilesEachKeyword()
    {
        var regList = FilterUtil.ParseAdKeywords(["/ad/", @"ccode=\d+"]);
        regList.Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("https://cdn.example.com/ad/seg1.ts", true)]
    [InlineData("https://cdn.example.com/video/seg1.ts", false)]
    public void IsAd_MatchesAgainstKeywordRegexes(string url, bool expected)
    {
        var regList = FilterUtil.ParseAdKeywords(["/ad/", "advert"]);
        FilterUtil.IsAd(url, regList).ShouldBe(expected);
    }

    [Fact]
    public void CleanAdSegments_RemovesMatchingSegments()
    {
        var segments = new List<MediaSegment>
        {
            new() { Index = 0, Url = "https://cdn.example.com/video/0.ts" },
            new() { Index = 1, Url = "https://cdn.example.com/ad/1.ts" },
            new() { Index = 2, Url = "https://cdn.example.com/video/2.ts" },
        };
        var regList = FilterUtil.ParseAdKeywords(["/ad/"]);

        var result = FilterUtil.CleanAdSegments(segments, regList);

        result.Count.ShouldBe(2);
        result.ShouldAllBe(s => !s.Url.Contains("/ad/"));
    }

    [Fact]
    public void CleanAdSegments_EmptyRegexList_ReturnsInputUnchanged()
    {
        var segments = new List<MediaSegment>
        {
            new() { Index = 0, Url = "https://cdn.example.com/ad/0.ts" },
        };

        var result = FilterUtil.CleanAdSegments(segments, []);

        result.ShouldBeSameAs(segments);
    }

    [Theory]
    [InlineData(true, new[] { 6, 2, 4 })]
    [InlineData(false, new[] { 6, 2, 4 })]
    [InlineData(true, new[] { 2, 2, 8 })]
    [InlineData(true, new[] { 6, 3, 1 })]
    public void SyncStreams_KeepsTheSameHlsSegmentsWithAndWithoutDiscontinuities(bool withDateTime, int[] partSizes)
    {
        var continuous = LiveHls(withDateTime, 0, partSizes.Sum());
        var discontinuous = LiveHls(withDateTime, 0, partSizes);

        FilterUtil.SyncStreams([continuous], takeLastCount: 4);
        FilterUtil.SyncStreams([discontinuous], takeLastCount: 4);

        Assert.Equal(Indexes(continuous), Indexes(discontinuous));
    }

    [Fact]
    public void SyncStreams_KeepsPartBoundariesAndRemovesEmptiedHlsParts()
    {
        var stream = LiveHls(true, 0, 6, 3, 2);

        FilterUtil.SyncStreams([stream], takeLastCount: 5);

        var parts = stream.Playlist!.MediaParts;
        Assert.Equal([1L, 2L], parts.Select(part => part.DiscontinuitySequence));
        Assert.Equal([9L, 10L], parts[1].MediaSegments.Select(segment => segment.Index));
    }

    [Fact]
    public void SyncStreams_AlignsHlsStreamsWithDifferentDiscontinuities()
    {
        var expected = LiveHls(true, 0, 12);
        var expectedAudio = LiveHls(true, 6, 6);
        var video = LiveHls(true, 0, 6, 2, 4);
        var audio = LiveHls(true, 6, 2, 4);

        FilterUtil.SyncStreams([expected, expectedAudio], takeLastCount: 4);
        FilterUtil.SyncStreams([video, audio], takeLastCount: 4);

        Assert.Equal(Indexes(expected), Indexes(video));
        Assert.Equal(Indexes(expectedAudio), Indexes(audio));
    }

    [Fact]
    public void SyncStreams_FallsBackToTheIndexWhenALaterHlsPartHasNoDateTime()
    {
        var stream = LiveHls(true, 0, 6, 6);
        stream.Playlist!.MediaParts[1].MediaSegments.ForEach(segment => segment.DateTime = null);

        FilterUtil.SyncStreams([stream], takeLastCount: 4);

        Assert.Equal(1, Assert.Single(stream.Playlist.MediaParts).DiscontinuitySequence);
        Assert.Equal(11, Indexes(stream)[^1]);
    }

    private static StreamSpec LiveHls(bool withDateTime, long firstIndex, params int[] partSizes)
    {
        var epoch = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var index = firstIndex;
        return new StreamSpec
        {
            Playlist = new Playlist
            {
                IsLive = true,
                MediaParts = partSizes.Select((size, part) => new MediaPart
                {
                    DiscontinuitySequence = part,
                    MediaSegments = Enumerable.Range(0, size).Select(_ => new MediaSegment
                    {
                        Index = index,
                        Duration = 1,
                        DateTime = withDateTime ? epoch.AddSeconds(index) : null,
                        Url = $"https://example.test/{index++}.ts",
                    }).ToList(),
                }).ToList(),
            },
        };
    }

    private static List<long> Indexes(StreamSpec stream) =>
        stream.Playlist!.MediaParts.SelectMany(part => part.MediaSegments).Select(segment => segment.Index).ToList();
}
