using Avalonia.Threading;
using CrypticVideo.Services;
using CrypticVideo.Models;

namespace CrypticVideo;

public partial class MainWindow
{
    private CancellationTokenSource? _vstAudioPrepareCancel;
    private Vst3PreparedAudio? _vstPreparedAudio;
    private long _vstPreparedRevision = -1;
    private long _vstPreparingRevision = -1;
    private string _vstPreparedSequenceId = "";

    /// <summary>
    /// VST3 effects require a deterministic audio preparation pass outside
    /// the editor process. The prepared sequence is cached for transport
    /// pause/resume and used unchanged for video/audio preview; edits cancel
    /// preparation through a revision identity check.
    /// </summary>
    private bool ResolveVst3PreviewAudio(ref RenderSequence sequence)
    {
        if (!Vst3AudioPreparation.HasEffects(sequence))
            return true;
        if (_vstPreparedAudio is { } prepared &&
            _vstPreparedRevision == _revision &&
            _vstPreparedSequenceId == _project.ActiveSequenceId)
        {
            sequence = prepared.Sequence;
            return true;
        }

        if (_vstPreparingRevision == _revision &&
            _vstAudioPrepareCancel is { IsCancellationRequested: false })
            return false;

        _vstAudioPrepareCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        _vstAudioPrepareCancel = cancel;
        var revision = _revision;
        var sequenceId = _project.ActiveSequenceId;
        _vstPreparingRevision = revision;
        _activePlaybackGeneration = -1;
        _compositePlayer.Stop();
        SetStatus("Preparing isolated VST3 audio stems for playback. " +
            "The original project and video frames remain unchanged…");
        _ = PrepareVstAudioPreviewAsync(sequence, revision, sequenceId,
            cancel, cancel.Token);
        return false;
    }

    private async Task PrepareVstAudioPreviewAsync(RenderSequence source,
        long revision, string sequenceId, CancellationTokenSource owner,
        CancellationToken token)
    {
        Vst3PreparedAudio? prepared = null;
        try
        {
            prepared = await Vst3AudioPreparation.PrepareAsync(source, token);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_closing || token.IsCancellationRequested ||
                    !_playingRequested || revision != _revision ||
                    sequenceId != _project.ActiveSequenceId)
                    return;
                // Use a single immutable bounce for all transport windows.
                var old = _vstPreparedAudio;
                _vstPreparedAudio = prepared;
                prepared = null;
                _vstPreparedRevision = revision;
                _vstPreparedSequenceId = sequenceId;
                _vstPreparingRevision = -1;
                if (old is not null) _ = old.DisposeAsync();
                PlayCurrentSegment();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (revision != _revision || _closing) return;
                    PausePlayback();
                    SetStatus("VST3 preview could not start: " + ex.Message +
                        " Bypass the failing plug-in or inspect its preset.");
                });
        }
        finally
        {
            if (prepared is not null) await prepared.DisposeAsync();
            if (ReferenceEquals(_vstAudioPrepareCancel, owner))
            {
                _vstPreparingRevision = -1;
                _vstAudioPrepareCancel = null;
            }
            owner.Dispose();
        }
    }

    private void CancelVstAudioPreparation()
    {
        _vstAudioPrepareCancel?.Cancel();
        _vstPreparingRevision = -1;
    }

    private async Task CleanupVstAudioPreviewAsync()
    {
        CancelVstAudioPreparation();
        var used = _vstPreparedAudio;
        _vstPreparedAudio = null;
        _vstPreparedRevision = -1;
        _vstPreparedSequenceId = "";
        if (used is not null) await used.DisposeAsync();
    }
}
