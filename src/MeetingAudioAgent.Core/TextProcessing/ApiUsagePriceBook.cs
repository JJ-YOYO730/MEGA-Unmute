using System.Text.Json;
using System.Text.Json.Serialization;

namespace MeetingAudioAgent.Core.TextProcessing;

/// <summary>A separate, opt-in, local price list. Contains no recording, token, request or account data.</summary>
internal sealed class ApiUsagePriceBook
{
    private const string Name = "api-usage-prices.json";
    private static readonly object SaveGate = new();
    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };
    private readonly string path;
    private string? original;
    private sealed record FileData(int Version, Entry[]? Rates);
    private sealed record Entry(bool? Speech, string? Model, decimal? Input, decimal? Output, decimal? Cached);
    public IReadOnlyDictionary<UsageModel, UsageRate> Rates { get; private set; }

    public ApiUsagePriceBook(string directory)
    {
        if (!Path.IsPathFullyQualified(directory)) throw new ArgumentException("需要本机单价目录。", nameof(directory));
        path = Path.Combine(directory, Name);
        original = Read();
        var rates = new Dictionary<UsageModel, UsageRate>();
        if (original != null)
        {
            if (JsonSerializer.Deserialize<FileData>(original, ReadOptions) is not { Version: 1, Rates: { } entries })
                throw new InvalidDataException("本机单价格式无法识别。");
            foreach (var row in entries)
            {
                if (row is not { Speech: bool speech, Input: decimal input, Output: decimal output } ||
                    !UsageModel.Known(row.Model) || !new UsageRate(input, output, row.Cached).Valid ||
                    !rates.TryAdd(new(speech, row.Model), new(input, output, row.Cached)))
                    throw new InvalidDataException("本机单价有缺失、重复或无效的项目。");
            }
        }
        Rates = rates;
    }

    private string? Read()
    {
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    public void Save(IReadOnlyDictionary<UsageModel, UsageRate> rates)
    {
        if (rates.Any(x => !UsageModel.Known(x.Key.Name) || !x.Value.Valid))
            throw new InvalidDataException("请核对模型名称和单价。");
        var entries = rates.OrderByDescending(p => p.Key.Speech).ThenBy(p => p.Key.Name, StringComparer.Ordinal)
            .Select(p => new Entry(p.Key.Speech, p.Key.Name, p.Value.Input, p.Value.Output, p.Value.Cached)).ToArray();
        var data = JsonSerializer.Serialize(new FileData(1, entries));
        lock (SaveGate)
        {
            if (Read() != original)
                throw new IOException("本机单价已在别处变更，请重新打开用量窗口。");
            AtomicFile.WriteAllText(path, data);
            original = data;
            Rates = rates.ToDictionary();
        }
    }
}
