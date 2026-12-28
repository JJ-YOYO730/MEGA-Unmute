namespace MeetingAudioAgent.App.Views;

public partial class RecordingDetailView
{
    internal Guid? LibraryRecordingId => _document?.Recording.Id;

    internal void ForgetDeletedRecording()
    {
        if (_document is not { } document) return;
        StopPlayback();
        _navigationRevision++;
        _document = null;
        ForgetWebRecording(document);
        _lastSelections.Remove(document.Recording.Id);
        _readingOffsets.Remove(document.Recording.Id);
        foreach (var line in document.AllUtterances.Concat(document.Utterances))
        {
            _drafts.Remove(line.Id);
            _savedTexts.Remove(line.Id);
            _textEditVersions.Remove(line.Id);
        }
        _populating = true;
        _editingUtterance = null;
        Sentences.ItemsSource = null;
        Chunks.ItemsSource = null;
        Editor.Clear();
        _populating = false;
        UpdateEditorStatus();
    }
}
