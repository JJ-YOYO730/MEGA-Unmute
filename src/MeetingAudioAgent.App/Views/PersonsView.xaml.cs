using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MeetingAudioAgent.App.ViewModels;
using MeetingAudioAgent.Core.Contracts;
using MeetingAudioAgent.App.Presentation;

namespace MeetingAudioAgent.App.Views;

public partial class PersonsView : System.Windows.Controls.UserControl
{
    private MainViewModel _vm = null!;
    private Func<Func<Task>, Task> _run = null!;
    private readonly MediaPlayer _player = new();
    private Guid? _selectedPerson;
    private Guid? _selectedMergeTarget;
    private Guid? _editingPerson;
    private bool _refreshing;
    private readonly Dictionary<Guid, string> _nameDrafts = new();
    private bool _settingName;
    private bool _creatingPerson;
    internal event EventHandler? SamplePlaybackChanged;
    internal Guid? PlayingSampleId { get; private set; }
    internal string? SamplePlaybackError { get; private set; }
    internal Guid? SelectedPersonId => (PersonList.SelectedItem as PersonProfile)?.Id;
    public bool HasUnsavedNameChanges => _vm is not null && _nameDrafts.Any(x => _vm.Persons.FirstOrDefault(person => person.Id == x.Key) is { } person && person.Name != x.Value.Trim());
    public PersonsView()
    {
        InitializeComponent();
        _player.MediaFailed += (_, e) =>
        {
            var message = "无法试听样本：" + e.ErrorException.Message;
            SetSamplePlayback(null, message);
            UiFeedback.Show(Notice, message, StatusTone.Error);
        };
        _player.MediaEnded += (_, _) => SetSamplePlayback(null);
        Unloaded += (_, _) => StopSample();
        PersonName.TextChanged += (_, _) => { if (!_settingName && _editingPerson.HasValue) _nameDrafts[_editingPerson.Value] = PersonName.Text; UpdateActions(); };
        SampleOwnerTarget.SelectionChanged += (_, _) => UpdateActions();
        MergeTarget.SelectionChanged += (_, _) => UpdateActions();
        SampleList.SelectionChanged += (_, _) => UpdateActions();
    }
    private void UpdateActions()
    {
        if (CreatePersonButton is null) return;
        var person = PersonList.SelectedItem as PersonProfile;
        CreatePersonButton.IsEnabled = !_creatingPerson && !string.IsNullOrWhiteSpace(PersonName.Text);
        SaveNameButton.IsEnabled = person is not null && !string.IsNullOrWhiteSpace(PersonName.Text) && person.Name != PersonName.Text.Trim();
        DeletePersonButton.IsEnabled = person is not null;
        MergePersonButton.IsEnabled = person is not null && MergeTarget.SelectedItem is PersonProfile;
        var hasSample = SampleList.SelectedItem is not null;
        PlaySampleButton.IsEnabled = hasSample;
        RemoveSampleButton.IsEnabled = hasSample && _vm?.IsReviewOnly == false;
        PauseSampleButton.IsEnabled = RemoveSampleButton.IsEnabled;
        PauseSampleButton.Content = (SampleList.SelectedItem as SampleRow)?.Model.IsPaused == true ? "确认归属并启用" : "暂停使用";
        TransferSampleButton.IsEnabled = RemoveSampleButton.IsEnabled && SampleOwnerTarget.SelectedItem is PersonProfile;
        SampleDetails.Visibility = hasSample ? Visibility.Visible : Visibility.Collapsed;
    }
    public void Connect(MainViewModel vm, Func<Func<Task>, Task> run)
    {
        _vm = vm; _run = run; PersonList.ItemsSource = vm.Persons;
        vm.RefreshStarting += (_, _) =>
        {
            _selectedPerson = (PersonList.SelectedItem as PersonProfile)?.Id;
            _selectedMergeTarget = MergeTargetId;
            _refreshing = true;
        };
        vm.Refreshed += async (_, _) =>
        {
            var person = vm.Persons.FirstOrDefault(x => x.Id == _selectedPerson);
            try
            {
                // Replacing refreshed rows is not a user change of the edited person.
                PersonList.SelectedItem = person;
                RefreshMergeTargets(person?.Id, _selectedMergeTarget);
                if (person is null && _selectedPerson.HasValue) ClearEditor();
            }
            finally { _refreshing = false; UpdateActions(); }
            if (person is not null) await _run(() => LoadSamplesAsync(person));
        };
    }
    public Task ReloadAsync() => _vm.RefreshAsync();
    private void RefreshMergeTargets(Guid? personId, Guid? selectedTarget)
    {
        MergeTarget.ItemsSource = _vm.Persons.Where(x => x.Id != personId).ToList();
        MergeTargetId = selectedTarget;
    }
    private void ClearEditor()
    {
        _editingPerson = null;
        PersonName.Clear();
        SampleDetails.IsExpanded = false;
        SampleList.ItemsSource = null;
        SamplesTitle.Text = "声音样本";
        UpdateActions();
    }
    private PersonProfile Selected() => PersonList.SelectedItem as PersonProfile ?? throw new InvalidOperationException("请先选中一位人物。");
    private async void PersonList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_vm is null || _refreshing) return;
        if (PersonList.SelectedItem is not PersonProfile person) { ClearEditor(); RefreshMergeTargets(null, null); return; }
        if (_editingPerson != person.Id)
        {
            _editingPerson = person.Id; _settingName = true;
            PersonName.Text = _nameDrafts.GetValueOrDefault(person.Id, person.Name); _settingName = false;
            SampleDetails.IsExpanded = false;
            SampleList.ItemsSource = null;
            RefreshMergeTargets(person.Id, null);
        }
        await _run(() => LoadSamplesAsync(person));
        UpdateActions();
    }
    private async Task LoadSamplesAsync(PersonProfile person)
    {
        var rows = await GetSampleRowsAsync(person.Id);
        if ((PersonList.SelectedItem as PersonProfile)?.Id != person.Id) return;
        var selectedId = (SampleList.SelectedItem as SampleRow)?.Model.Id;
        SampleList.ItemsSource = rows;
        SampleList.SelectedItem = rows.FirstOrDefault(row => row.Model.Id == selectedId);
        if (SampleList.SelectedItem is null) SampleDetails.IsExpanded = false;
        SamplesTitle.Text = $"声音样本（{rows.Count}）";
    }

    internal async Task<IReadOnlyList<SampleRow>> GetSampleRowsAsync(Guid personId, CancellationToken ct = default)
    {
        var samples = await Task.Run(() => _vm.Voice.GetSamplesAsync(personId, ct), ct);
        var recordingNames = _vm.Recordings.ToDictionary(row => row.Id, row => row.Name);
        string Evidence(VoiceSampleInfo sample)
        {
            if (sample.LearningProof is not { } proof) return "";
            var verified = proof.VerifiedBy is { } other && proof.Verification is { } check
                ? $" · 已由{check.Platform}的「{recordingNames.GetValueOrDefault(other) ?? other.ToString()}」验证，参考相似度 {check.ReferenceScore:F2}" : "";
            var score = proof.ReferenceScore is { } value ? $" · 参考相似度 {value:F2}" : "";
            var gap = proof.Margin is { } delta ? $" · 分差 {delta:F2}" : "";
            return $"{proof.Platform} · 两段相似度 {proof.PairScore:F2}{score}{gap}{verified} · ";
        }
        return samples.Select(sample => new SampleRow(sample,
            (sample.IsPaused ? "已暂停 · " + sample.ReviewReason + " · " : "")
            + (sample.FromAutomaticMeetingPage ? "会议页面自动学习 · " : "") + Evidence(sample)
            + (recordingNames.GetValueOrDefault(sample.RecordingId) ?? sample.RecordingId.ToString())
            + " · " + string.Join("、", sample.Ranges.Select(range => $"{range.StartMs / 1000d:0.###}–{range.EndMs / 1000d:0.###} 秒（片内）")))).ToArray();
    }
    private async void Refresh_Click(object sender, RoutedEventArgs e) => await _run(ReloadAsync);
    private async void Rename_Click(object sender, RoutedEventArgs e) => await _run(SaveNameAsync);
    public async Task SaveNameAsync()
    {
        var person = Selected(); var draft = PersonName.Text; var name = draft.Trim();
        if (name.Length == 0) throw new InvalidOperationException("姓名不能为空。");
        await RenamePersonRecordAsync(person.Id, name);
        if ((PersonList.SelectedItem as PersonProfile)?.Id == person.Id && PersonName.Text == draft) PersonName.Text = Selected().Name;
        if (_nameDrafts.TryGetValue(person.Id, out var savedDraft) && savedDraft == draft) _nameDrafts.Remove(person.Id);
        UpdateActions();
        UiFeedback.Show(Notice, "姓名已更新，引用此人物的转写与自动导出已使用新姓名。", StatusTone.Success);
    }
    public void SelectPerson(Guid id) => PersonList.SelectedItem = _vm.Persons.FirstOrDefault(x => x.Id == id);
    internal async Task RenamePersonRecordAsync(Guid id, string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("姓名不能为空。");
        await _vm.Voice.RenamePersonAsync(id, name.Trim());
        await _vm.Engine.RefreshExportsAsync();
        await ReloadAsync();
    }
    public string NameDraft { get => PersonName.Text; set => PersonName.Text = value; }
    public Guid? MergeTargetId { get => (MergeTarget.SelectedItem as PersonProfile)?.Id; set => MergeTarget.SelectedItem = MergeTarget.Items.Cast<PersonProfile>().FirstOrDefault(x => x.Id == value); }
    private async void Create_Click(object sender, RoutedEventArgs e) => await _run(CreatePersonAsync);
    public async Task CreatePersonAsync()
    {
        if (_creatingPerson) return;
        var originId = _editingPerson;
        var submitted = PersonName.Text;
        var name = submitted.Trim();
        if (name.Length == 0) throw new InvalidOperationException("请填写人物姓名。");
        _creatingPerson = true; UpdateActions();
        try
        {
            var person = await CreatePersonRecordAsync(name);
            // This text created a new person; it must not remain a pending rename of the source.
            // Keep any newer edits, including edits made while the refresh was awaiting data.
            if (originId is { } sourceId && _nameDrafts.TryGetValue(sourceId, out var draft) && draft == submitted)
                _nameDrafts.Remove(sourceId);
            if (_editingPerson == originId && PersonName.Text == submitted)
                PersonList.SelectedItem = _vm.Persons.First(x => x.Id == person.Id);
            UiFeedback.Show(Notice, $"已新建人物“{name}”。", StatusTone.Success);
        }
        finally { _creatingPerson = false; UpdateActions(); }
    }
    internal async Task<PersonProfile> CreatePersonRecordAsync(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("请填写人物姓名。");
        var person = await _vm.Voice.CreatePersonAsync(name.Trim());
        await ReloadAsync();
        return person;
    }

    private async void Merge_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        var source = Selected();
        var target = MergeTarget.SelectedItem as PersonProfile ?? throw new InvalidOperationException("请选择合并目标。");
        if (await MergePersonRecordsAsync(source, target)) SelectPerson(target.Id);
    });

    internal async Task<bool> MergePersonRecordsAsync(PersonProfile source, PersonProfile target)
    {
        if (source.Id == target.Id) throw new InvalidOperationException("合并目标须为另一位人物。");
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "合并后只保留目标人物档案",
                $"「{source.Name}」的声音样本和稿件引用将归到「{target.Name}」。", "合并人物")) return false;
        await _vm.Engine.MergePersonsAsync(source.Id, target.Id);
        await ReloadAsync();
        return true;
    }

    private async void DeletePerson_Click(object sender, RoutedEventArgs e) => await _run(async () => { await DeletePersonRecordAsync(Selected()); });
    internal async Task<bool> DeletePersonRecordAsync(PersonProfile person)
    {
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "删除人物会同时清除声音样本",
                $"「{person.Name}」的档案将被删除，稿件中的人物归属会清除。", "删除人物")) return false;
        StopSample();
        await _vm.Engine.DeletePersonAsync(person.Id);
        await ReloadAsync();
        return true;
    }

    private VoiceSampleInfo SelectedSample() => (SampleList.SelectedItem as SampleRow)?.Model
        ?? throw new InvalidOperationException("请先选中一条声音样本。");

    private async void Play_Click(object sender, RoutedEventArgs e) => await _run(() => { PlaySample(SelectedSample()); return Task.CompletedTask; });
    internal void PlaySample(VoiceSampleInfo sample)
    {
        if (!File.Exists(sample.AudioPath)) throw new FileNotFoundException("本机声音样本文件不可用。");
        _player.Open(new Uri(Path.GetFullPath(sample.AudioPath)));
        _player.Play();
        SetSamplePlayback(sample.Id);
        UiFeedback.Show(Notice, "正在试听已保存的声音样本。来源录音编号：" + sample.RecordingId);
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => StopSample();
    internal void StopSample()
    {
        _player.Stop();
        _player.Close();
        if (PlayingSampleId.HasValue || SamplePlaybackError is not null) SetSamplePlayback(null);
    }

    private void SetSamplePlayback(Guid? id, string? error = null)
    {
        PlayingSampleId = id;
        SamplePlaybackError = error;
        StopSampleButton.IsEnabled = id.HasValue;
        SamplePlaybackChanged?.Invoke(this, EventArgs.Empty);
    }

    private async void PauseSample_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        var sample = SelectedSample();
        string reason = sample.IsPaused ? "人工复核确认整份样本归属，恢复使用。" : "人工暂停样本，等待复核。";
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "复核声音样本", reason, "确认", danger: false)) return;
        await _vm.Engine.ReviewVoiceSampleAsync(sample, sample.PersonId, !sample.IsPaused, reason);
        await ReloadAsync();
    });

    private async void TransferSample_Click(object sender, RoutedEventArgs e) => await _run(async () =>
    {
        var sample = SelectedSample();
        if (SampleOwnerTarget.SelectedItem is not PersonProfile target) return;
        var reason = $"人工试听确认整份样本属于「{target.Name}」，更正后暂停使用。";
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "更正样本人物", reason, "确认", danger: false)) return;
        await _vm.Engine.ReviewVoiceSampleAsync(sample, target.Id, true, reason);
        await ReloadAsync();
    });

    private async void RemoveSample_Click(object sender, RoutedEventArgs e) => await _run(async () => { await RemoveSampleAsync(SelectedSample()); });
    internal async Task<bool> RemoveSampleAsync(VoiceSampleInfo sample, bool wrongPerson = false)
    {
        var message = wrongPerson ? "如需更正原话归属，请在原始转写中确认人物。" : "样本将从此人物档案中移除。";
        if (!await DangerConfirmationDialog.ConfirmAsync(this, "移除样本会删除本机声音副本", message, "移除样本")) return false;
        StopSample();
        await _vm.Engine.RemoveVoiceSampleAsync(sample.Id);
        await ReloadAsync();
        return true;
    }

    private async void Backup_Click(object sender, RoutedEventArgs e) => await _run(async () => { await BackupAsync(); });
    internal async Task<bool> BackupAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog { Title = "备份本机人物声音资料", Filter = "声音资料备份 (*.zip)|*.zip", FileName = App.ProductName + "_声音资料_" + DateTime.Now.ToString("yyyyMMdd_HHmm") + ".zip" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return false;
        await _vm.Voice.BackupAsync(dialog.FileName);
        UiFeedback.Show(Notice, "声音资料已备份：" + dialog.FileName, StatusTone.Success);
        return true;
    }

    internal sealed record SampleRow(VoiceSampleInfo Model, string Source)
    {
        public DateTimeOffset CreatedAt => Model.CreatedAt;
        public string ModelVersion => Model.ModelVersion;
        public string Provenance => Model.Components.Count == 0
            ? "历史样本仅保存片内时间范围。"
            : string.Join(Environment.NewLine, Model.Components.Select(part =>
                $"发言 {part.UtteranceId} · {part.Channel} · 裁剪 {part.StartMs}–{part.EndMs} ms（片内） · {part.ConfirmationBasis}"));
    }
}
