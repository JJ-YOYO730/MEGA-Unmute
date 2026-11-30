using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace MeetingAudioAgent.Core;

internal static class WindowsPinyin
{
    private static readonly Lazy<Transliterator?> HanToLatin = new(OpenTransliterator);
    private static readonly ConcurrentDictionary<char, string> Syllables = [];
    private static readonly object Gate = new();

    internal static (string Toned, string Loose) Pronounce(string name)
    {
        if (name.Length is < 2 or > 6 || !name.All(IsHan)) return ("", "");
        var syllables = name.Select(character => Syllables.GetOrAdd(character, ReadSyllable)).ToArray();
        if (syllables.Any(string.IsNullOrEmpty)) return ("", "");
        var toned = string.Join(' ', syllables);
        // Preserve the umlaut distinction in syllables such as lu/lü while folding only tone marks.
        var loose = string.Concat(toned.Normalize(NormalizationForm.FormD)
            .Where(character => character is not ('\u0300' or '\u0301' or '\u0304' or '\u030C'))).Normalize();
        return (toned, loose);
    }

    private static bool IsHan(char value) => value is >= '\u3400' and <= '\u9FFF';

    private static string ReadSyllable(char character)
    {
        if (HanToLatin.Value is not { } transliterator) return "";
        var buffer = new StringBuilder(24).Append(character);
        int length = 1, limit = 1, error = 0;
        lock (Gate)
        {
            if (transliterator.Legacy)
            {
                using var com = new LegacyCom();
                if (!com.Available) return "";
                TransliterateLegacy(transliterator, buffer, ref length, buffer.Capacity, 0, ref limit, ref error);
            }
            else Transliterate(transliterator, buffer, ref length, buffer.Capacity, 0, ref limit, ref error);
        }
        return error > 0 || length is < 1 or > 12 || IsHan(buffer[0]) ? "" : buffer.ToString().Normalize();
    }

    private static Transliterator? OpenTransliterator()
    {
        const string id = "Han-Latin";
        try
        {
            var error = 0;
            var handle = Open(id, id.Length, 0, IntPtr.Zero, 0, IntPtr.Zero, ref error);
            if (error <= 0 && !handle.IsInvalid) return handle;
            handle.Dispose();
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }

        // Windows 10 1703–1809 provides transliteration in icuin.dll and requires COM initialization on the calling thread.
        try
        {
            using var com = new LegacyCom();
            if (!com.Available) return null;
            var error = 0;
            var handle = OpenLegacy(id, id.Length, 0, IntPtr.Zero, 0, IntPtr.Zero, ref error);
            handle.Legacy = true;
            if (error <= 0 && !handle.IsInvalid) return handle;
            handle.Dispose();
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
        return null;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", EntryPoint = "utrans_openU", ExactSpelling = true, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    private static extern Transliterator Open(string id, int idLength, int direction, IntPtr rules, int rulesLength, IntPtr parseError, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", EntryPoint = "utrans_transUChars", ExactSpelling = true, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    private static extern void Transliterate(Transliterator transliterator, StringBuilder text, ref int length,
        int capacity, int start, ref int limit, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icu.dll", EntryPoint = "utrans_close", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern void Close(IntPtr transliterator);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icuin.dll", EntryPoint = "utrans_openU", ExactSpelling = true, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    private static extern Transliterator OpenLegacy(string id, int idLength, int direction, IntPtr rules, int rulesLength,
        IntPtr parseError, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icuin.dll", EntryPoint = "utrans_transUChars", ExactSpelling = true, CharSet = CharSet.Unicode, CallingConvention = CallingConvention.Cdecl)]
    private static extern void TransliterateLegacy(Transliterator transliterator, StringBuilder text, ref int length,
        int capacity, int start, ref int limit, ref int status);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("icuin.dll", EntryPoint = "utrans_close", ExactSpelling = true, CallingConvention = CallingConvention.Cdecl)]
    private static extern void CloseLegacy(IntPtr transliterator);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint apartmentType);

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    private readonly struct LegacyCom() : IDisposable
    {
        private const int ChangedMode = unchecked((int)0x80010106);
        private readonly int status = CoInitializeEx(IntPtr.Zero, 0);
        public bool Available => status >= 0 || status == ChangedMode;
        public void Dispose() { if (status >= 0) CoUninitialize(); }
    }

    private sealed class Transliterator() : SafeHandleZeroOrMinusOneIsInvalid(true)
    {
        internal bool Legacy { get; set; }

        protected override bool ReleaseHandle()
        {
            if (Legacy)
            {
                using var com = new LegacyCom();
                if (!com.Available) return false;
                CloseLegacy(handle);
            }
            else WindowsPinyin.Close(handle);
            return true;
        }
    }
}
