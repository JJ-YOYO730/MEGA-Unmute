using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace MeetingAudioAgent.App.Diagnostics;

internal sealed class SupportExportIds
{
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

    public string? For(string kind, object? value)
    {
        var id = value switch
        {
            Guid guid when guid != Guid.Empty => guid.ToString("N"),
            string text when Guid.TryParse(text, out var guid) && guid != Guid.Empty => guid.ToString("N"),
            long number when number > 0 => number.ToString(CultureInfo.InvariantCulture),
            _ => null
        };
        if (id is null) return null;

        var digest = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(kind + ":" + id));
        return kind + "-" + Convert.ToHexStringLower(digest.AsSpan(0, 8));
    }
}
