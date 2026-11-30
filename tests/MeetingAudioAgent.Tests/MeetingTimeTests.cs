using System.Globalization;
using MeetingAudioAgent.Core.Meetings;

namespace MeetingAudioAgent.Tests;

public sealed class MeetingTimeTests
{
    [Theory]
    [InlineData("20261117_141426_Meeting_飞书会议.mp3", "2026-11-17T06:14:26Z")]
    [InlineData("20261117141426_录音.mp3", "2026-11-17T06:14:26Z")]
    [InlineData("20261117_141426Zoom.mp3", "2026-11-17T06:14:26Z")]
    [InlineData("主题 2026-11-17T14:14:26+05:30", "2026-11-17T08:44:26Z")]
    [InlineData("主题 2026-11-17T14:14:26Z", "2026-11-17T14:14:26Z")]
    [InlineData("主题 2026-11-17T14:14:26.123Z", "2026-11-17T14:14:26.123Z")]
    [InlineData("主题 2026-11-17T14:14:26.1234567-04:00", "2026-11-17T18:14:26.1234567Z")]
    [InlineData("2026-11-17_14-14-26.ogg", "2026-11-17T06:14:26Z")]
    [InlineData("2026.11.17 14.14.webm", "2026-11-17T06:14:00Z")]
    [InlineData("主题 2026/1/7 9:05", "2026-01-07T01:05:00Z")]
    [InlineData("2026年11月17日14时14分26秒", "2026-11-17T06:14:26Z")]
    public void Full_name_timestamps_are_parsed_with_the_configured_zone_or_explicit_offset(string name, string expectedUtc) =>
        Assert.Equal(DateTimeOffset.Parse(expectedUtc, CultureInfo.InvariantCulture), MeetingTime.FilenameStartUtc(name, "Asia/Shanghai"));

    [Theory]
    [InlineData("20261117_评审.mp3")]
    [InlineData("14-14-26_评审.mp3")]
    [InlineData("20260230_123000.mp3")]
    [InlineData("20261117_246000.mp3")]
    [InlineData("2026-11-17T14:14:7")]
    [InlineData("2026-11-17T14:14:26+14:30")]
    [InlineData("2026-11-17T14:14:26-990")]
    [InlineData("2026-11-17T14:14:26.12345678Z")]
    [InlineData("20261117_141426 和 20261118_141426")]
    public void Incomplete_invalid_or_conflicting_timestamps_are_left_unknown(string name) =>
        Assert.Null(MeetingTime.FilenameStartUtc(name, "Asia/Shanghai"));

    [Fact]
    public void Daylight_saving_gap_and_overlap_require_an_explicit_offset()
    {
        const string zone = "America/New_York";
        Assert.Null(MeetingTime.FilenameStartUtc("20260308_023000.mp3", zone));
        Assert.Null(MeetingTime.FilenameStartUtc("20261101_013000.mp3", zone));
        Assert.Equal(new DateTimeOffset(2026, 11, 1, 5, 30, 0, TimeSpan.Zero),
            MeetingTime.FilenameStartUtc("2026-11-01T01:30:00-04:00", zone));
    }

    [Fact]
    public void Transcript_offset_crosses_midnight_and_skips_missing_or_invalid_offsets()
    {
        var start = MeetingTime.FilenameStartUtc("20261117_235959.mp3", "Asia/Shanghai");
        Assert.Equal(new DateTimeOffset(2026, 11, 18, 0, 0, 1, 250, TimeSpan.FromHours(8)),
            MeetingTime.AtOffset(start, 2250, "Asia/Shanghai"));
        Assert.Null(MeetingTime.AtOffset(null, 1000, "Asia/Shanghai"));
        Assert.Null(MeetingTime.AtOffset(start, null, "Asia/Shanghai"));
        Assert.Null(MeetingTime.AtOffset(start, -1, "Asia/Shanghai"));
        Assert.Null(MeetingTime.AtOffset(start, long.MaxValue, "Asia/Shanghai"));
    }
}
