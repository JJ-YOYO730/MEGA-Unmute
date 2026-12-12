using System.Text.Json;
using MeetingAudioAgent.Core.Asr;
using MeetingAudioAgent.Core.Net;

namespace MeetingAudioAgent.Tests;

public sealed class ServiceQuotaTests
{
    [Theory]
    [InlineData("reset at 2026-12-14 00:00:00 +0800 CST")]
    [InlineData("Resets at 2026-12-13T16:00:00Z")]
    [InlineData("重置时间：2026-12-13 11:00:00 -05:00")]
    [InlineData("预计 2026-12-14 00:00 +08:00 恢复")]
    public void Detects_explicit_timestamp_in_saved_gateway_error(string suffix)
    {
        var message = "文字服务失败（HTTP 429）：You have exceeded the weekly usage quota. " + suffix;
        Assert.True(ServiceQuota.IsQuotaNotice(message));
        Assert.Equal(new DateTimeOffset(2026, 12, 13, 16, 0, 0, TimeSpan.Zero), ServiceQuota.MessageResetAt(message));
        Assert.Equal(AsrRejectionKind.None, AsrRequestPacer.Classify(new(429, JsonSerializer.Serialize(new { message }))));
    }

    [Theory]
    [InlineData("Reset at 2026-12-14 00:00:00")]
    [InlineData("Reset at 2026-12-14 00:00:00 +9900")]
    [InlineData("Invalid time 2026-12-14 00:00:00 +0800")]
    public void Invalid_or_ambiguous_timestamps_are_not_guessed(string message)
    {
        Assert.Null(ServiceQuota.MessageResetAt(message));
        Assert.Equal(AsrRejectionKind.Rate, AsrRequestPacer.Classify(new(429, JsonSerializer.Serialize(new { message }))));
    }
}
