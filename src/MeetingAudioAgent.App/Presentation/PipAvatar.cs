using System.Globalization;
using System.Windows;
using System.Windows.Media.Imaging;
using MeetingAudioAgent.Core.Assistant;
using Image = System.Windows.Controls.Image;

namespace MeetingAudioAgent.App.Presentation;

internal enum PipPose { Talk, Listen, Note, Rest, Question, Remind }

internal static class PipAvatar
{
    internal const int CardSize = 40;
    internal const int CompactSize = 28;

    internal static PipPose ForCompanion(CompanionKind kind) => kind switch
    {
        CompanionKind.AfterMeeting or CompanionKind.WeeklyReview or CompanionKind.CommitmentMention => PipPose.Note,
        CompanionKind.WrapUp => PipPose.Rest,
        CompanionKind.Question => PipPose.Question,
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    internal static Image Create(PipPose pose, int size)
    {
        var source = new BitmapImage(new Uri("pack://application:,,,/Resources/Pip/" + FileName(pose, size)));
        return new Image
        {
            Width = size, Height = size, Source = source, IsHitTestVisible = false,
            Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center
        };
    }

    internal static string WebPath(PipPose pose, int size) => "pip/" + FileName(pose, size);

    internal static string At(DateTimeOffset time, TimeZoneInfo zone) => "Pip · "
        + TimeZoneInfo.ConvertTime(time, zone).ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string FileName(PipPose pose, int size) => $"{pose.ToString().ToLowerInvariant()}-{size}.png";
}
