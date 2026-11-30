using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.Core.Settings;

namespace MeetingAudioAgent.App;

public static class ComponentInstaller
{
    public static async Task<string> InstallFfmpegAsync(AppPaths paths, IProgress<string>? progress, CancellationToken ct)
    {
        var manifestPath = FindManifest();
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath, ct));
        var component = manifest.RootElement.TryGetProperty("legacyFfmpegDownload", out var legacyDownload)
            ? legacyDownload : manifest.RootElement.GetProperty("ffmpeg");
        var url = new Uri(component.GetProperty("archiveUrl").GetString()!);
        if (url.Scheme != Uri.UriSchemeHttps || url.Host != "files.pythonhosted.org") throw new InvalidDataException("内置音频组件来源不受支持。");
        var archiveHash = component.GetProperty("archiveSha256").GetString()!;
        var fileHash = component.GetProperty("fileSha256").GetString()!;
        var entryName = component.GetProperty("archiveEntry").GetString()!;
        Directory.CreateDirectory(paths.ToolsDirectory);
        var archivePath = Path.Combine(paths.ToolsDirectory, Guid.NewGuid() + ".download");
        var extractingPath = Path.Combine(paths.ToolsDirectory, Guid.NewGuid() + ".extracting");
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromMinutes(10) };
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            const long maxBytes = 200L * 1024 * 1024;
            if (response.Content.Headers.ContentLength > maxBytes) throw new InvalidDataException("音频组件超过预期大小。");
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920]; long downloaded = 0; int count;
                while ((count = await input.ReadAsync(buffer, ct)) > 0)
                {
                    downloaded += count; if (downloaded > maxBytes) throw new InvalidDataException("音频组件超过预期大小。");
                    await output.WriteAsync(buffer.AsMemory(0, count), ct);
                    progress?.Report($"正在获取音频组件：{downloaded / 1024d / 1024d:0.0} MB");
                }
            }
            progress?.Report("正在校验音频组件…"); await VerifyHashAsync(archivePath, archiveHash, ct);
            using (var archive = ZipFile.OpenRead(archivePath))
            {
                var entry = archive.GetEntry(entryName) ?? throw new InvalidDataException("组件包缺少固定版本的音频文件。");
                if (entry.Length > maxBytes) throw new InvalidDataException("解压文件超过预期大小。");
                await using var input = entry.Open();
                await using var output = new FileStream(extractingPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, true);
                await input.CopyToAsync(output, ct);
            }
            await VerifyHashAsync(extractingPath, fileHash, ct); ct.ThrowIfCancellationRequested();
            var destination = Path.Combine(paths.ToolsDirectory, "ffmpeg.exe"); File.Move(extractingPath, destination, true);
            progress?.Report("音频组件已安装并通过校验。"); return destination;
        }
        finally { if (File.Exists(archivePath)) File.Delete(archivePath); if (File.Exists(extractingPath)) File.Delete(extractingPath); }
    }
    private static async Task VerifyHashAsync(string path, string expected, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path); var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        if (!actual.Equals(expected, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("音频组件校验未通过，未安装该文件。请稍后重试。");
    }
    private static string FindManifest()
    {
        var local = Path.Combine(AppContext.BaseDirectory, "components.json"); if (File.Exists(local)) return local;
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, "assets", "components.json"); if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("安装包缺少音频组件版本清单，请重新获取完整程序。");
    }
}
