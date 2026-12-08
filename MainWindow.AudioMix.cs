using Avalonia.Threading;
using CrypticVideo.Inspector;
using CrypticVideo.Models;

namespace CrypticVideo;

/// <summary>
/// The sequence's mix: every change to a track strip or the master bus,
/// whether from the inspector's <see cref="AudioMixerPanel"/>, the audio
/// workspace or the timeline's mute/solo buttons, goes through here so all
/// of them stay in step and playback picks it up.
/// </summary>
public partial class MainWindow
{
    private CancellationTokenSource? _mixerRefreshCancellation;
    private MixerControls? _audioWorkspaceMix;

    /// <summary>Mixer controls of the audio workspace's console and analysis panels, rebuilt with them.</summary>
    private MixerControls WorkspaceMix => _audioWorkspaceMix ??= new MixerControls(this);

    void IClipEditHost.ChangeTrackMix(int track, Func<AudioTrackSettings, AudioTrackSettings> edit) =>
        UpdateTrackMix(track, edit);

    void IClipEditHost.ChangeMasterMix(Func<MasterAudioSettings, MasterAudioSettings> edit) =>
        UpdateMasterMix(edit);

    private void SyncAudioMixerControls()
    {
        _inspector?.AudioMixer.Sync();
        _inspector?.Vst3Plugins.SyncBusScopes();
        _audioWorkspaceMix?.Sync();
    }

    private void UpdateTrackMix(int track, Func<AudioTrackSettings, AudioTrackSettings> edit)
    {
        if (_updatingEffects || !_project.TrackExists(track)) return;
        var before = _project.AudioTracks[track];
        var after = edit(before);
        if (!(_project.MasterAudio.Buses ?? new MixerBusBank()).Accepts(after.Routing))
        {
            SetStatus("Invalid mixer destination.");
            SynchronizeMixerPanels();
            return;
        }

        // Once a lane is automated, its knots replace the static gain/pan
        // at render time. A normal console fader movement should still be
        // audible: shift the existing envelope by the fader delta, while
        // preserving its shape, instead of changing an inaudible value.
        // Editing the automation itself supplies a NEW points collection,
        // so the shift only applies to genuine static-fader changes.
        if (after.GainDb != before.GainDb &&
            ReferenceEquals(after.GainAutomation, before.GainAutomation) &&
            before.GainAutomation is { Count: > 0 } gains)
        {
            var delta = after.GainDb - before.GainDb;
            after = after with
            {
                GainAutomation = gains.Select(p => p with
                {
                    Value = Math.Clamp(p.Value + delta, -60, 12)
                }).ToArray()
            };
        }
        if (after.Pan != before.Pan &&
            ReferenceEquals(after.PanAutomation, before.PanAutomation) &&
            before.PanAutomation is { Count: > 0 } pans)
        {
            var delta = after.Pan - before.Pan;
            after = after with
            {
                PanAutomation = pans.Select(p => p with
                {
                    Value = Math.Clamp(p.Value + delta, -1, 1)
                }).ToArray()
            };
        }
        if (after == before) return;
        BeginEffectEdit();
        if (after.DuckingEnabled && !before.DuckingEnabled)
        {
            // One sidechain target at a time. Keep the old dialogue/music
            // semantics, but allow any audio lane to become the target.
            for (var i = _project.FirstAudioTrack; i < _project.Tracks.Count; i++)
                if (i != track && _project.AudioTracks[i].DuckingEnabled)
                    _project.AudioTracks[i] =
                        _project.AudioTracks[i] with { DuckingEnabled = false };
        }
        _project.AudioTracks[track] = after;
        MarkLiveTimelineDirty();
        Timeline.InvalidateVisual();
        SynchronizeMixerPanels();
        QueueMixerRefresh();
    }

    private void UpdateMasterMix(Func<MasterAudioSettings, MasterAudioSettings> edit)
    {
        if (_updatingEffects) return;
        var before = _project.MasterAudio;
        var after = edit(before);
        if (after == before) return;
        if (!MixerBusBank.Valid(after.Buses) || _project.AudioTracks.Any(s =>
            !(after.Buses ?? new MixerBusBank()).Accepts(s.Routing)))
        {
            SetStatus("Routing rejected: missing bus or feedback loop.");
            SynchronizeMixerPanels();
            return;
        }
        BeginEffectEdit();
        _project.MasterAudio = after;
        MarkLiveTimelineDirty();
        SynchronizeMixerPanels();
        QueueMixerRefresh();
    }

    private void SynchronizeMixerPanels()
    {
        // The inspector mixer and the audio workspace edit identical
        // immutable records. Avoid value-changed feedback when syncing both.
        var previous = _updatingEffects;
        _updatingEffects = true;
        try
        {
            SyncAudioMixerControls();
            SyncAudioWorkspaceControls();
        }
        finally { _updatingEffects = previous; }
    }

    private void QueueMixerRefresh()
    {
        _mixerRefreshCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _mixerRefreshCancellation = cancellation;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(200, cancellation.Token);
                Dispatcher.UIThread.Post(() =>
                {
                    if (_closing || cancellation.IsCancellationRequested) return;
                    if (!_playingRequested || (_activePlaybackGeneration >= 0 &&
                        _activePlaybackRevision == _revision && !_playbackVideoStale)) return;
                    if (_activePlaybackGeneration >= 0 &&
                        (TryApplyGpuLiveEdit() || TryReplacePlaybackVideo())) return;
                    if (_activePlaybackGeneration >= 0) StopOutdatedPlayback();
                    PlayCurrentSegment();
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    private void UpdateAudioMeters(int generation, double left, double right)
    {
        if (_closing || !_playingRequested || generation != _activePlaybackGeneration) return;
        _inspector?.AudioMixer.ShowPeaks(left, right);
    }

    private void UpdateBusMeters(int generation, CrypticVideo.Services.BusPeak[]? peaks)
    {
        if (_closing || !_playingRequested || generation != _activePlaybackGeneration) return;
        _inspector?.AudioMixer.ShowBusPeaks(peaks);
        _audioWorkspaceMix?.ShowBusPeaks(peaks);
    }

    private void ResetAudioMeters()
    {
        _inspector?.AudioMixer.ResetMeters();
        _inspector?.AudioMixer.ShowBusPeaks(null);
        _audioWorkspaceMix?.ShowBusPeaks(null);
    }
}
