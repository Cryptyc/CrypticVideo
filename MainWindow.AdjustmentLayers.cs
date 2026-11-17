using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private StackPanel? _adjustmentStrengthPanel, _videoTransformSection;
    private Slider? _adjustmentStrengthSlider;
    private TextBox? _adjustmentStrengthValue;

    private void AddAdjustmentLayer_Click(object? sender, RoutedEventArgs e)
    {
        try
        {
            var selected = SelectedClip();
            var preferred = selected is { IsAudio: false }
                ? Math.Max(0, selected.TrackIndex - 1) : 0;
            var track = Enumerable.Range(0, _project.VideoTrackCount)
                .Where(i => !_project.LockedTracks[i])
                .OrderBy(i => Math.Abs(i - preferred))
                .FirstOrDefault(-1);
            if (track < 0)
                throw new InvalidOperationException(
                    "Unlock a video track before inserting an adjustment layer.");
            var duration = selected is { IsAudio: false } &&
                _project.PlayheadSeconds >= selected.Start &&
                _project.PlayheadSeconds < selected.Start + selected.Duration
                    ? Math.Max(1d / _project.FrameRate,
                        selected.Start + selected.Duration - _project.PlayheadSeconds)
                    : 10d;
            CommitEdit();
            BeginEdit();
            var clip = _project.AddAdjustmentLayer(track,
                _project.PlayheadSeconds, duration);
            Timeline.SelectClips(new[] { clip.Id }, clip.Id);
            CommitEdit();
            QueueEffectRefresh(clip);
            SetStatus("Added a purple adjustment layer to " +
                _project.Tracks[track].Name + ". Apply effects or a preset " +
                "to alter the composite on lower video tracks.");
        }
        catch (Exception ex)
        {
            SetStatus("Cannot add adjustment layer: " + ex.Message);
        }
    }

    private Control BuildAdjustmentStrengthPanel()
    {
        var panel = new StackPanel { Spacing = 7 };
        _adjustmentStrengthPanel = panel;
        panel.Children.Add(SectionTitle("ADJUSTMENT LAYER"));
        panel.Children.Add(new TextBlock
        {
            Text = "Adjusts the already composited picture beneath this track. " +
                   "Animate strength using the Adjustment strength keyframe " +
                   "property; opacity and existing masks also apply.",
            Foreground = Brush.Parse("#C3B2E9"), FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(BuildEffectControl(
            "Adjustment strength", 0, 1, 1, "×",
            (clip, value) => clip.AdjustmentStrength = value,
            out _adjustmentStrengthSlider, out _adjustmentStrengthValue));
        return panel;
    }
}
