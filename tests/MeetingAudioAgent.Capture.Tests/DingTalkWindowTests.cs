using System.Drawing;
using System.Drawing.Imaging;
using MeetingAudioAgent.App.Capture;
using MeetingAudioAgent.Core.Domain;
using Xunit;

namespace MeetingAudioAgent.Capture.Tests;

public sealed class DingTalkWindowTests
{
    private static DingTalkWindowView Main => new(1, 0, 10, new(0, 0, 960, 646), "Qt51511QWindowIcon", "钉钉会议");
    private static DingTalkWindowView Tool(int id, int owner, Rectangle bounds) =>
        new(id, owner, 10, bounds, "Qt51511QWindowToolSaveBits", "tblive");
    private static DingTalkWindowSnapshot Snapshot(params DingTalkWindowView[] views) =>
        new(views, [10, 11], MeetingPageProvider.DingTalk);

    [Theory]
    [InlineData(1, "钉钉会议")]
    [InlineData(2, "周会 - 钉钉会议")]
    [InlineData(3, "部门会议｜钉钉会议 ")]
    public void IgnoresParticipantCardsOwnedByTheMainWindow(int scale, string title)
    {
        Rectangle Scaled(int x, int y, int width, int height) =>
            new((x - 960) * scale, y * scale, width * scale, height * scale);
        var main = Main with { Bounds = Scaled(0, 0, 960, 646), Title = title };
        var panel = Tool(2, 1, Scaled(6, 140, 948, 427));
        var left = Tool(3, 1, Scaled(308, 40, 164, 97));
        var right = Tool(4, 1, Scaled(488, 40, 164, 97));
        var snapshot = Snapshot(panel, left, right, main);

        Assert.Equal(main, snapshot.Main);
        Assert.Null(snapshot.Floating);
        Assert.False(snapshot.HasAmbiguousView);
        Assert.Equal(1, snapshot.MeetingProcessCount);
    }

    [Fact]
    public void RecognizesNestedRenderingLayersButKeepsIndependentTools()
    {
        var inner = Tool(2, 1, new(6, 40, 948, 544));
        var nested = Tool(3, 2, new(10, 42, 240, 135));
        var independent = Tool(4, 0, new(300, 120, 240, 135));
        Assert.Null(Snapshot(inner, nested, Main).Floating);
        Assert.Equal(independent, Snapshot(inner, nested, independent, Main).Floating);
        var outside = Tool(5, 1, new(920, 400, 240, 135));
        Assert.Equal(outside, Snapshot(inner, outside, Main).Floating);
        Assert.True(Snapshot(inner, independent, outside, Main).HasAmbiguousView);
        Assert.True(Snapshot(Main, Main with { Handle = 7 }).HasAmbiguousView);
        Assert.Null(Snapshot(Main with { Title = "退出钉钉会议" }).Main);
    }

    [Fact]
    public void CollapsesOnlyCoincidentLayersOfOneProcess()
    {
        var mini = Tool(2, 0, new(0, 0, 240, 135));
        var stacked = Snapshot(mini, mini with { Handle = 3 }, mini with { Handle = 4 });
        Assert.Equal(mini, stacked.Floating);
        Assert.False(stacked.HasAmbiguousView);
        var twoMeetings = Snapshot(mini, mini with { Handle = 5, ProcessId = 11 });
        Assert.True(twoMeetings.HasAmbiguousView);
        Assert.Equal(2, twoMeetings.MeetingProcessCount);
    }

    [Theory]
    [InlineData(240, 135)]
    [InlineData(300, 169)]
    [InlineData(480, 270)]
    public void FloatingRegionIncludesTheStatusAndExcludesCenteredAvatar(int width, int height)
    {
        var rect = new Rectangle(-width, 10, width, height);
        var area = DingTalkSpeakerObserver.FloatingLabelArea(rect);
        var expanded = DingTalkSpeakerObserver.FloatingLabelArea(rect, expanded: true);
        Assert.True(rect.Contains(expanded));
        Assert.True(expanded.Contains(area));
        Assert.True(expanded.Right > area.Right);
        Assert.True(area.Contains(rect.Left + width / 16, rect.Top + height * 9 / 10));
        Assert.False(expanded.Contains(rect.Left + width / 2, rect.Top + height / 2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FindsOnlyAUniqueGreenBorderOnTheObservedMultiplayerLayout(bool both)
    {
        using var image = CreateImage((graphics, pen) =>
        {
            graphics.DrawRectangle(pen, 308, 40, 163, 96);
            if (both) graphics.DrawRectangle(pen, 488, 40, 163, 96);
        });
        var finding = DingTalkWindowGreenBorder.Find(image, roundedCorners: true);
        Assert.Equal(both, finding.Ambiguous);
        Assert.Equal<Rectangle?>(both ? null : new(308, 40, 164, 97), finding.Bounds);
    }

    [Theory]
    [InlineData(304, 40, 172, 97)]
    [InlineData(484, 40, 172, 97)]
    [InlineData(29, 269, 210, 148)]
    public void ReadsThePositionOfOneSpeakerTile(int x, int y, int width, int height)
    {
        using var image = CreateImage((graphics, pen) => graphics.DrawRectangle(pen, x, y, width - 1, height - 1));

        var finding = DingTalkWindowGreenBorder.Find(image);

        Assert.Equal<Rectangle?>(new(x, y, width, height), finding.Bounds);
        Assert.False(finding.Ambiguous);
    }

    [Fact]
    public void DoesNotChooseBetweenTwoHighlightedTiles()
    {
        using var image = CreateImage((graphics, pen) =>
        {
            graphics.DrawRectangle(pen, 304, 40, 171, 96);
            graphics.DrawRectangle(pen, 484, 40, 171, 96);
        });

        var finding = DingTalkWindowGreenBorder.Find(image);

        Assert.Null(finding.Bounds);
        Assert.True(finding.Ambiguous);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BackgroundAndAnIsolatedLineAreNotSpeakerTiles(bool drawLine)
    {
        using var image = CreateImage((graphics, pen) =>
        {
            if (drawLine) graphics.DrawLine(pen, 304, 40, 475, 40);
        });

        var finding = DingTalkWindowGreenBorder.Find(image);

        Assert.Null(finding.Bounds);
        Assert.Equal(drawLine, finding.Ambiguous);
    }

    private static Bitmap CreateImage(Action<Graphics, Pen> draw)
    {
        var bitmap = new Bitmap(960, 646, PixelFormat.Format32bppRgb);
        using var graphics = Graphics.FromImage(bitmap);
        using var pen = new Pen(Color.FromArgb(0, 160, 30));
        graphics.Clear(Color.FromArgb(38, 40, 42));
        draw(graphics, pen);
        return bitmap;
    }
}
