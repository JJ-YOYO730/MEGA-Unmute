using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using MeetingAudioAgent.App.ViewModels;
using Button = System.Windows.Controls.Button;

namespace MeetingAudioAgent.App;

internal static class VoiceIdentityUiCheck
{
    internal static async Task RunAsync(MainWindow window, string folder, Guid recordingId, Guid acceptLine, Guid denyLine,
        Guid unknownLine, Guid repeatedUnknownLine, Guid selfLine)
    {
        Directory.CreateDirectory(folder);
        var engine = window.ViewModel.Engine;
        var initial = await engine.GetTranscriptAsync(recordingId);
        var unknown = initial.Utterances.Single(line => line.Id == unknownLine);
        var repeated = initial.Utterances.Single(line => line.Id == repeatedUnknownLine);
        var candidate = initial.Utterances.Single(line => line.Id == acceptLine).AdvisoryPersonId
            ?? throw new InvalidOperationException("验收夹具缺少要确认的候选人。");
        if (unknown.ChunkId == repeated.ChunkId || unknown.RawSpeakerId == repeated.RawSpeakerId ||
            unknown.PersonId is not null || repeated.PersonId is not null || unknown.MeetingSpeakerNumber is not { } number ||
            repeated.MeetingSpeakerNumber != number)
            throw new InvalidOperationException("验收夹具未形成跨分片的同一未知说话人。");

        var name = initial.PersonNames[candidate];
        var label = $"说话人 {number}";
        var self = initial.Utterances.Single(line => line.Id == selfLine);
        if (self.PersonId is not { } selfId || initial.PersonNames.GetValueOrDefault(selfId) != MinutesFeedbackFixture.SelfName)
            throw new InvalidOperationException("验收夹具中的本人身份未准备好。");

        window.WindowState = WindowState.Normal;
        window.Width = 1320;
        window.Height = 880;
        await window.OpenMeetingAsync(recordingId);
        var page = window.MinutesWeb ?? throw new InvalidOperationException("纪要阅读页未打开。");
        var choices = $".minutes-voice-choice[data-line-id='{acceptLine:D}']";
        await WaitAsync(async () => page.IsShown && await IsTrueAsync($$"""
            (() => {
                const choice = document.querySelector({{JsonSerializer.Serialize(choices)}});
                const tag = choice?.querySelector('.minutes-voice-tag');
                return tag?.textContent === {{JsonSerializer.Serialize("可能是 " + name)}} &&
                    getComputedStyle(tag).borderTopStyle === 'dashed' &&
                    choice.querySelector('[data-voice-action="accept"]').textContent === '是他' &&
                    choice.querySelector('[data-voice-action="reject"]').textContent === '不是';
            })()
            """), "纪要的虚线声纹候选及两个操作");
        await page.EvalAsync("document.querySelector('#minutes-voice-candidates').scrollIntoView({ block: 'center' })");
        await WaitAsync(() => Task.FromResult(!window.StatusPanel.IsVisible), "前一步操作提示消失");
        await CaptureAsync("maybe-tag");

        const string decision = "#minutes-decisions [data-evidence='decision'][data-index='0']";
        var decisionQuery = $"document.querySelector({JsonSerializer.Serialize(decision)})";
        await WaitAsync(() => IsTrueAsync("!!" + decisionQuery), "跨分片原话入口");
        await page.EvalAsync(decisionQuery + ".click()");
        await WaitAsync(() => IsTrueAsync($$"""
            (() => {
                const drawer = document.querySelector('#minutes-evidence');
                return drawer.dataset.evidenceState === 'found' && drawer.dataset.lineId === '{{unknownLine:N}}' &&
                    Math.abs(drawer.getBoundingClientRect().right - (innerWidth - 12)) < 1 &&
                    document.querySelector('#minutes-evidence-original .minutes-speaker').textContent === {{JsonSerializer.Serialize(label)}} &&
                    document.querySelector('#minutes-evidence-after .minutes-speaker').textContent === {{JsonSerializer.Serialize(label)}} &&
                    document.querySelector('#minutes-evidence-after .txt').textContent === {{JsonSerializer.Serialize(repeated.DisplayText)}};
            })()
            """), "原话面板的跨分片统一编号");
        await CaptureAsync("speaker-unified");
        await page.EvalAsync("document.querySelector('#minutes-evidence-close').click()");

        await page.EvalAsync($"document.querySelector(\"{choices} [data-voice-action='accept']\").click()");
        await WaitAsync(async () =>
        {
            var line = (await engine.GetTranscriptAsync(recordingId)).Utterances.Single(item => item.Id == acceptLine);
            return line.ManualPersonId == candidate && !line.AdvisoryPersonId.HasValue
                && await IsTrueAsync($"!document.querySelector(\"{choices}\")");
        }, "从纪要一键确认候选人");

        await window.OpenTranscriptAtAsync(recordingId, selfLine.ToString("N"));
        var sentences = window.Detail.Sentences;
        if (sentences.SelectedItem is not UtteranceRow { Model.Id: var selected, PersonName: var selfLabel }
            || selected != selfLine || selfLabel != $"我（{MinutesFeedbackFixture.SelfName}）")
            throw new InvalidOperationException("转写没有用统一的本人档案显示选中句。");
        await CaptureAsync("me-channel");

        window.Detail.SelectUtterance(denyLine);
        if (window.Detail.ReviewForChecks is { } transcript && window.Detail.TranscriptWeb.IsVisible)
        {
            var target = $"row(lines.findIndex(l => l.uid === '{denyLine:D}'))";
            var choice = target + "?.querySelector('[data-voice-choice=reject]')";
            await WaitAsync(async () => await transcript.EvalAsync($"!!{choice}") == "true", "回听页本句候选按钮");
            await transcript.EvalAsync($"{target}.scrollIntoView({{block:'center'}})");
            await CaptureAsync("voice-candidate");
            await transcript.EvalAsync($"{choice}.click()");
            await WaitAsync(async () => await transcript.EvalAsync($"!!{target} && !{choice}") == "true", "排除后刷新本句候选");
        }
        else
        {
            Button? reject = null;
            await WaitAsync(() =>
            {
                if (sentences.SelectedItem is not UtteranceRow { HasVoiceCandidate: true } row
                    || sentences.ItemContainerGenerator.ContainerFromItem(row) is not DataGridRow container)
                    return Task.FromResult(false);
                reject = Descendants(container).OfType<Button>().FirstOrDefault(button => button.IsVisible && button.IsEnabled
                    && AutomationProperties.GetAutomationId(button) == "RejectVoiceCandidate");
                return Task.FromResult(reject is not null);
            }, "转写行的一键候选否认按钮");
            reject!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        await WaitAsync(async () =>
        {
            var line = (await engine.GetTranscriptAsync(recordingId)).Utterances.Single(item => item.Id == denyLine);
            return line.PersonId is null && line.AdvisoryPersonId is null &&
                sentences.SelectedItem is UtteranceRow { Model.Id: var id, HasVoiceCandidate: false } && id == denyLine;
        }, "从转写一键否认候选人");

        await File.WriteAllTextAsync(Path.Combine(folder, "ui-voice-identity-presentation.json"), JsonSerializer.Serialize(new
        {
            success = true, fixture = "synthetic", confirmedInMinutes = true, rejectedInTranscript = true,
            unifiedSpeaker = label, transcriptSelf = selfLabel, selfEvidence = self.IdentitySource.ToString()
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));

        async Task<bool> IsTrueAsync(string script) => await page.EvalAsync(script) == "true";
        async Task CaptureAsync(string screenshot)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            await UiTourRunner.CapturePageAsync(window, Path.Combine(folder, screenshot + ".png"));
        }
    }

    private static async Task WaitAsync(Func<Task<bool>> ready, string check)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while (!timeout.IsCancellationRequested)
        {
            if (await ready()) return;
            await Task.Delay(40);
        }
        throw new InvalidOperationException($"界面检查超时：{check}");
    }

    private static IEnumerable<DependencyObject> Descendants(DependencyObject node)
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(node); index++)
        {
            var child = VisualTreeHelper.GetChild(node, index);
            yield return child;
            foreach (var descendant in Descendants(child)) yield return descendant;
        }
    }
}
