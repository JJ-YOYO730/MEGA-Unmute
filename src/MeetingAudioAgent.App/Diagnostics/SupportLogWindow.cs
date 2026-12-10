using System.IO;
using System.Text;

namespace MeetingAudioAgent.App.Diagnostics;

internal static class SupportLogWindow
{
    internal const int BytesPerFile = 256 * 1024;

    internal static (SupportFileEvidence File, bool TailOnly, string Text) Read(string root, string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var path = Path.Combine(root, name);
        var metadata = SupportFileProbe.Read(path, root);
        if (metadata.State != "Present") return (metadata, false, "");

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var length = stream.Length;
            var count = (int)Math.Min(length, BytesPerFile);
            var offset = length - count;
            stream.Seek(offset, SeekOrigin.Begin);
            var buffer = new byte[count];
            var bytesRead = stream.ReadAtLeast(buffer, count, false);
            ct.ThrowIfCancellationRequested();
            var text = Encoding.UTF8.GetString(buffer, 0, bytesRead).TrimStart('\uFEFF');
            if (offset > 0)
            {
                var firstBreak = text.IndexOf('\n');
                text = firstBreak >= 0 ? text[(firstBreak + 1)..] : "";
            }
            return (metadata, offset > 0 || bytesRead < count, text);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return (new("Unavailable", metadata.Bytes, metadata.LastModifiedUtc), false, "");
        }
    }
}
