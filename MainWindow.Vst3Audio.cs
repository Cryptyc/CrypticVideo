using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Threading;
using CrypticVideo.Services;
using CrypticVideo.Models;

namespace CrypticVideo;

public partial class MainWindow
{
    private CancellationTokenSource? _vstAudioPrepareCancel;
    private Vst3PreparedAudio? _vstPreparedAudio;
    private string? _vstPreparedKey;
    private string? _vstPreparingKey;
    private long _vstLatencyRecoveryRevision = -1;
    private long _vstPreparedRecoveryRevision = -1;

    private bool TryRecoverVstLatency(string error)
    {
        if (!_playingRequested || _professionalTrimPlaybackEnd.HasValue) return false;
        var latency = error.Contains("VST3 latency changed", StringComparison.Ordinal);
        if (!latency && !error.StartsWith("Audio graph handoff:", StringComparison.Ordinal)) return false;
        if (_vstPreparedRecoveryRevision == _revision) return false;
        if (_vstLatencyRecoveryRevision == _revision)
        {
            // A second native latency discontinuity can indicate a
            // vendor requiring a full preceding programme. Try the same
            // deterministic offline chain once, never hide missing wet data.
            if (!latency || _activePlaybackSequence is not { } sequence ||
                !Vst3AudioPreparation.HasEffects(sequence)) return false;
            _vstPreparedRecoveryRevision = _revision;
        }
        else _vstLatencyRecoveryRevision = _revision;
        _activePlaybackGeneration = -1;
        StopCompositeTransport();
        SetStatus(_vstPreparedRecoveryRevision == _revision
            ? "Repeated VST3 latency change: preparing full-history audio stems."
            : "Audio graph needs re-priming at the current playhead: " + error);
        PlayCurrentSegment();
        return true;
    }

    private static readonly JsonSerializerOptions VstPreviewKeyJson = new()
    {
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        ReferenceHandler = ReferenceHandler.IgnoreCycles
    };

    /// <summary>
    /// Identifies the captured render snapshot by content, so edits that do
    /// not change what is rendered (markers, review notes, selection, an
    /// edit followed by its undo) reuse the prepared stems instead of
    /// re-running every plug-in. Falls back to the project revision.
    /// </summary>
    private string VstPreviewKey(RenderSequence sequence)
    {
        try
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(sequence, VstPreviewKeyJson);
            return _project.ActiveSequenceId + ":" +
                Convert.ToHexString(SHA256.HashData(bytes));
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or
            InvalidOperationException or ArgumentException)
        {
            return _project.ActiveSequenceId + ":rev" + _revision;
        }
    }

    /// <summary>
    /// VST3 effects require a deterministic audio preparation pass outside
    /// the editor process. The prepared sequence is cached for transport
    /// pause/resume and used unchanged for video/audio preview; it is keyed
    /// by the content of the captured sequence.
    /// </summary>
    private bool CanStreamVst3Preview(RenderSequence sequence) =>
        _vstPreparedRecoveryRevision != _revision && !Vst3AudioPreparation.HasStatefulRestoration(sequence) &&
        Vst3RealtimePreview.CanStreamWithinBudget(sequence, _surroundMonitoring);

    private bool ResolveVst3PreviewAudio(ref RenderSequence sequence, bool streaming)
    {
        if (!Vst3AudioPreparation.HasEffects(sequence) && !Vst3AudioPreparation.HasStatefulRestoration(sequence)) return true;
        if (streaming)
        {
            CancelVstAudioPreparation();
            if (!Vst3HostClient.Available)
                throw new InvalidOperationException("Install the updated VST3 worker before starting playback.");
            return true;
        }
        var recover = !_exportReferenceMonitoring && _vstPreparedRecoveryRevision == _revision;
        var key = VstPreviewKey(sequence) + (_surroundMonitoring ? ":51" : ":stereo") + (recover ? ":recovery" : "");
        if (_vstPreparedAudio is { } prepared && _vstPreparedKey == key)
        {
            // Undo may restore the cached graph while a different bounce
            // is still preparing. Do not let that stale bounce replace and
            // delete the cached media now being played.
            CancelVstAudioPreparation();
            sequence = prepared.Sequence;
            return true;
        }

        if (_vstPreparingKey == key &&
            _vstAudioPrepareCancel is { IsCancellationRequested: false })
            return false;

        _vstAudioPrepareCancel?.Cancel();
        var cancel = new CancellationTokenSource();
        _vstAudioPrepareCancel = cancel;
        var revision = _revision;
        var sequenceId = _project.ActiveSequenceId;
        _vstPreparingKey = key;
        _activePlaybackGeneration = -1;
        StopCompositeTransport();
        SetStatus("Preparing continuous restoration / VST3 audio stems for playback. " +
            "The original project and video frames remain unchanged…");
        _ = PrepareVstAudioPreviewAsync(sequence, key, revision, sequenceId,
            cancel, cancel.Token, _surroundMonitoring, recover);
        return false;
    }

    private async Task PrepareVstAudioPreviewAsync(RenderSequence source,
        string key, long revision, string sequenceId, CancellationTokenSource owner,
        CancellationToken token, bool surround, bool recover)
    {
        Vst3PreparedAudio? prepared = null;
        try
        {
            prepared = await Vst3AudioPreparation.PrepareAsync(source, token, prepareRestoration: true, surround: surround, recoverPreview: recover);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_closing || token.IsCancellationRequested ||
                    !ReferenceEquals(_vstAudioPrepareCancel, owner))
                    return;
                // Use a single immutable bounce for all transport windows.
                // It is valid for its content key even if the project
                // revision moved on; PlayCurrentSegment re-checks the key.
                var old = _vstPreparedAudio;
                _vstPreparedAudio = prepared;
                if (prepared.RecoveredFrames > 0)
                    DiagnosticsLog.Write($"Degraded VST3 preview: {prepared.RecoveredFrames} missing wet frames replaced by bounded dry bridges. Export remains strict.");
                prepared = null;
                _vstPreparedKey = key;
                _vstPreparingKey = null;
                if (old is not null)
                {
                    // The old graph may still be draining after Stop.
                    // Snapshot its owners before a new generation starts.
                    _ = RetirePreparedAudioAsync(old, _compositePlayer.DrainPlaybackAsync());
                }
                if (_playingRequested && sequenceId == _project.ActiveSequenceId)
                    PlayCurrentSegment();
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!token.IsCancellationRequested)
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    if (revision != _revision || _closing ||
                        !ReferenceEquals(_vstAudioPrepareCancel, owner)) return;
                    if (!recover && !_exportReferenceMonitoring && _playingRequested &&
                        sequenceId == _project.ActiveSequenceId && !_professionalTrimPlaybackEnd.HasValue &&
                        ex.Message.Contains("VST3 latency changed", StringComparison.Ordinal))
                    {
                        _vstPreparedRecoveryRevision = _revision;
                        // A different recovery key makes the old owner stale.
                        // Strict export and reference monitoring never use this path.
                        SetStatus("Retrying preview with bounded, explicitly degraded VST3 recovery.");
                        PlayCurrentSegment();
                        return;
                    }
                    PausePlayback();
                    SetStatus("Audio preparation could not start: " + ex.Message +
                        " Bypass the failing plug-in or inspect its preset.");
                });
        }
        finally
        {
            if (prepared is not null) await prepared.DisposeAsync();
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (ReferenceEquals(_vstAudioPrepareCancel, owner))
                {
                    _vstPreparingKey = null;
                    _vstAudioPrepareCancel = null;
                }
                owner.Dispose();
            });
        }
    }

    private void CancelVstAudioPreparation()
    {
        _vstAudioPrepareCancel?.Cancel();
        _vstPreparingKey = null;
    }

    private static async Task RetirePreparedAudioAsync(Vst3PreparedAudio prepared, Task drained)
    {
        try { await drained.ConfigureAwait(false); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("Retired VST3 playback generation", ex); }
        await prepared.DisposeAsync();
    }

    private async Task CleanupVstAudioPreviewAsync()
    {
        CancelVstAudioPreparation();
        var used = _vstPreparedAudio;
        _vstPreparedAudio = null;
        _vstPreparedKey = null;
        if (used is not null)
            await RetirePreparedAudioAsync(used, _compositePlayer.DrainPlaybackAsync());
    }
}
