using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MeetingAudioAgent.Core.Calendar;

namespace MeetingAudioAgent.App;

internal sealed record CalendarSyncResult(bool AlreadyRunning, CalendarSnapshot? Snapshot = null);

internal sealed class CalendarIntegration : IDisposable
{
    private readonly string dataRoot;
    private readonly CalendarStore store;
    private readonly bool offline;
    private readonly bool useScheduler;
    private readonly CancellationTokenSource lifetime = new();
    private readonly object scheduleGate = new();
    private readonly object syncGate = new();
    private Task<CalendarSyncResult>? interactiveSync;
    private volatile CalendarConfiguration configuration = new();
    private volatile string? backgroundError;
    private FileSystemWatcher? watcher;

    internal CalendarIntegration(string dataRoot, bool offline, bool useScheduler, bool reviewOnly = false)
    {
        this.dataRoot = dataRoot;
        this.offline = offline || reviewOnly;
        this.useScheduler = useScheduler && !this.offline;
        store = new(dataRoot);
        if (offline && !reviewOnly) return;
        try { configuration = store.ReadConfiguration(); }
        catch (Exception error) when (IsStoreError(error)) { backgroundError = "无法读取日历配置，请重新填写账户。"; }
    }

    internal event EventHandler? Changed;
    internal bool IsOverviewEnabled => configuration.IsActive;
    internal string? BackgroundError => backgroundError;
    internal bool IsBusyWriteEnabled(CalendarProvider provider) => IsOverviewEnabled
        && (configuration.Accounts ?? []).Any(account => account.Provider == provider && account.WriteBusy);
    internal CalendarConfiguration LoadConfiguration() => configuration;

    internal CalendarSnapshot LoadSnapshot()
    {
        if (!IsOverviewEnabled) return CalendarSnapshot.Empty;
        try { return store.ReadSnapshot(configuration); }
        catch (Exception error) when (IsStoreError(error)) { return CalendarSnapshot.Empty; }
    }

    internal void StartInteractive()
    {
        if (offline || !IsOverviewEnabled) return;
        WatchSnapshot();
        if (useScheduler) _ = Task.Run(RefreshSchedule);
    }

    internal async Task SaveConfigurationAsync(CalendarConfiguration draft)
    {
        if (offline) throw new InvalidOperationException("离线预览中无法修改日历配置。");
        if (!draft.Enabled && draft.Accounts is not { Length: > 0 } && configuration.Accounts is null && BackgroundError is null) return;
        var wasActive = IsOverviewEnabled;
        var token = lifetime.Token;
        try
        {
            configuration = await Task.Run(async () =>
            {
                for (var attempt = 0; attempt < 21; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    using var lease = store.TryAcquire();
                    if (lease is not null) return store.SaveConfiguration(draft);
                    await Task.Delay(250, token).ConfigureAwait(false);
                }
                throw new InvalidOperationException("日历同步正在运行，请稍后保存。");
            }, token);
        }
        catch (Exception error) when (IsStoreError(error))
        {
            throw new InvalidOperationException("保存日历配置失败，请检查本机数据目录。", error);
        }

        backgroundError = null;
        if (IsOverviewEnabled) WatchSnapshot();
        else StopWatching();
        Changed?.Invoke(this, EventArgs.Empty);
        if (useScheduler && (wasActive || IsOverviewEnabled)) await Task.Run(RefreshSchedule);
    }

    internal Task<CalendarSyncResult> SyncNowAsync()
    {
        lock (syncGate)
        {
            if (interactiveSync is { IsCompleted: false }) return interactiveSync;
            return interactiveSync = SyncNowCoreAsync();
        }
    }

    private async Task<CalendarSyncResult> SyncNowCoreAsync()
    {
        if (offline) throw new InvalidOperationException("离线预览中无法同步日历。");
        if (!IsOverviewEnabled) throw new InvalidOperationException("请先开启日历同步并配置账户。");
        var token = lifetime.Token;
        try
        {
            var result = await Task.Run(() => SyncStoreAsync(store, waitForLease: true, token), token);
            if (!result.AlreadyRunning) Changed?.Invoke(this, EventArgs.Empty);
            return result;
        }
        catch (Exception error) when (IsStoreError(error))
        {
            throw new InvalidOperationException("无法读取或保存本机日历数据。", error);
        }
    }

    internal static async Task<int> RunScheduledAsync(string dataRoot)
    {
        try
        {
            await SyncStoreAsync(new CalendarStore(dataRoot), waitForLease: false, CancellationToken.None).ConfigureAwait(false);
            return 0;
        }
        catch (Exception error) when (error is not OutOfMemoryException) { return 1; }
    }

    internal static int RemoveInstalledTasks()
    {
        try { return CalendarSchedule.RemoveForCurrentExecutable() ? 0 : 1; }
        catch (Exception error) when (error is not OutOfMemoryException) { return 1; }
    }

    private static async Task<FileStream?> AcquireSyncLeaseAsync(CalendarStore calendarStore, bool waitForLease, CancellationToken token)
    {
        var lease = calendarStore.TryAcquire();
        for (var attempt = 0; lease is null && waitForLease && attempt < 10; attempt++)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(250), token).ConfigureAwait(false);
            lease = calendarStore.TryAcquire();
        }
        return lease;
    }

    private static async Task<CalendarSyncResult> SyncStoreAsync(CalendarStore calendarStore, bool waitForLease, CancellationToken lifetimeToken)
    {
        if (!calendarStore.ReadConfiguration().IsActive) return new(false, CalendarSnapshot.Empty);
        using var lease = await AcquireSyncLeaseAsync(calendarStore, waitForLease, lifetimeToken).ConfigureAwait(false);
        if (lease is null) return new(AlreadyRunning: true);
        var configured = calendarStore.ReadConfiguration();
        if (!configured.IsActive) return new(false, CalendarSnapshot.Empty);
        var previous = calendarStore.ReadSnapshot(configured);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        timeout.CancelAfter(TimeSpan.FromMinutes(8));
        using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };

        var writes = configured.Accounts!.Where(account => account.WriteBusy).Select(account => account.Provider).ToHashSet();
        var pause = writes.Count == 0 ? null : GetWriterPause();
        var effective = pause is null ? configured : configured with
        {
            Accounts = configured.Accounts!.Select(account => account with { WriteBusy = false }).ToArray()
        };
        var snapshot = await new CalendarSyncEngine(http).SyncAsync(effective, previous, timeout.Token).ConfigureAwait(false);
        if (pause is not null) snapshot = snapshot with
        {
            Providers = snapshot.Providers.Select(state => writes.Contains(state.Provider) ? state with { WriteError = pause } : state).ToArray()
        };
        calendarStore.SaveSnapshot(snapshot, configured);
        return new(false, snapshot);
    }

    private static string? GetWriterPause()
    {
        try { return CalendarSchedule.LegacyWriterActive() ? "旧版 CalendarHubSync 仍在运行，已暂停 Unmute 占位写入。" : null; }
        catch (Exception error) when (error is COMException or UnauthorizedAccessException or InvalidOperationException
            or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
        { return "无法确认旧版同步任务状态，当前只读取日程。"; }
    }

    private void RefreshSchedule()
    {
        lock (scheduleGate)
        {
            if (lifetime.IsCancellationRequested) return;
            try { CalendarSchedule.Configure(dataRoot, IsOverviewEnabled); backgroundError = null; }
            catch (Exception error) when (error is COMException or UnauthorizedAccessException or InvalidOperationException
                or System.ComponentModel.Win32Exception or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                backgroundError = IsOverviewEnabled ? "后台同步任务未能启用，可以在设置中手动同步。" : "后台任务未能移除，日历同步已关闭。";
            }
        }
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void WatchSnapshot()
    {
        if (watcher is not null || !Directory.Exists(store.DirectoryPath)) return;
        try
        {
            var next = new FileSystemWatcher(store.DirectoryPath, Path.GetFileName(store.SnapshotPath));
            next.Changed += SnapshotChanged;
            next.Created += SnapshotChanged;
            next.Renamed += SnapshotChanged;
            watcher = next;
            next.EnableRaisingEvents = true;
        }
        catch (Exception error) when (IsStoreError(error)) { StopWatching(); }
    }

    private void SnapshotChanged(object sender, FileSystemEventArgs args)
    {
        if (IsOverviewEnabled && !lifetime.IsCancellationRequested) Changed?.Invoke(this, EventArgs.Empty);
    }

    private void StopWatching() { watcher?.Dispose(); watcher = null; }

    private static bool IsStoreError(Exception error) => error is IOException or UnauthorizedAccessException or CryptographicException or JsonException;

    public void Dispose()
    {
        lifetime.Cancel();
        StopWatching();
    }
}
