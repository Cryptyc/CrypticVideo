using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using CrypticVideo.Controls;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Colour workspace action for matching a source clip's *visible SDR look*
/// across selected footage, without changing project media, timing or effects.
/// Samples are decoded asynchronously and all grades commit as one undo edit.
/// </summary>
public partial class MainWindow
{
    private CancellationTokenSource? _colourMatchCancellation;
    private Window? _colourMatchWindow;

    private void MatchColours_Click(object? sender, RoutedEventArgs e)
    {
        if (_colourMatchWindow is not null)
        {
            _colourMatchWindow.Activate();
            return;
        }
        if (_project.ColourSettings.WorkingSpace != VideoColourSpace.Rec709)
        {
            SetStatus("Automatic colour matching currently supports Rec.709 SDR projects only. " +
                "Switch the project's working colour space to Rec.709 to match footage.");
            return;
        }

        var project = _project;
        var sequenceId = project.ActiveSequenceId;
        var candidates = project.Clips
            .Where(clip => AutomaticColourMatcher.CanAnalyze(clip,
                project.Media.FirstOrDefault(media => media.Id == clip.MediaId)))
            .OrderBy(clip => clip.Start).ThenBy(clip => clip.TrackIndex).ToArray();
        var selectedIds = AttributeTargets().Select(clip => clip.Id).ToArray();
        if (selectedIds.Length == 0)
        {
            SetStatus("Select one or more target video clips before matching colours.");
            return;
        }
        if (candidates.Length < 2)
        {
            SetStatus("Colour matching requires at least two online Rec.709 footage clips " +
                "in the active sequence (not titles or nested sequences).");
            return;
        }

        var primary = SelectedClip();
        // With a multi-selection the primary clip is a useful default
        // reference. With one target select the nearest earlier footage.
        var defaultReference = selectedIds.Length > 1 &&
            primary is not null && candidates.Contains(primary)
            ? primary
            : candidates.Where(c => !selectedIds.Contains(c.Id) &&
                (primary is null || c.Start <= primary.Start))
                .OrderByDescending(c => c.Start).FirstOrDefault()
                ?? candidates.FirstOrDefault(c => !selectedIds.Contains(c.Id))
                ?? candidates.First();
        var sourceIndex = Array.FindIndex(candidates, c => c.Id == defaultReference.Id);

        var window = AttributeDialog("Automatic Colour Match", 625, 570);
        _colourMatchWindow = window;
        var body = DialogBody("MATCH COLOURS BETWEEN CLIPS",
            $"{selectedIds.Length} selected clip(s)",
            "Choose a reference clip. CrypticVideo compares three frames from each " +
            "clip and estimates a restrained correction for the selected targets. " +
            "The reference clip is never changed.");
        body.Children.Add(DialogHint("REFERENCE FOOTAGE"));
        var source = new ComboBox
        {
            ItemsSource = candidates.Select(clip =>
                clip.Name + "  ·  " + clip.Start.ToString("0.##") +
                "s  ·  " + project.Tracks[clip.TrackIndex].Name).ToArray(),
            SelectedIndex = sourceIndex,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        body.Children.Add(source);
        var selectionHint = DialogHint("");
        body.Children.Add(selectionHint);
        void RefreshSelectionHint()
        {
            var id = source.SelectedIndex >= 0
                ? candidates[source.SelectedIndex].Id : "";
            var count = selectedIds.Count(x => x != id);
            selectionHint.Text =
                $"Will match up to {count} selected target clip(s). " +
                "Locked, offline, HDR and unsupported clips are skipped.";
        }
        source.SelectionChanged += (_, _) => RefreshSelectionHint();
        RefreshSelectionHint();

        body.Children.Add(DialogHint("MATCH COMPONENTS"));
        var exposure = new CheckBox { Content = "Exposure / brightness", IsChecked = true };
        var contrast = new CheckBox { Content = "Contrast / tonal range", IsChecked = true };
        var saturation = new CheckBox { Content = "Saturation", IsChecked = true };
        var balance = new CheckBox { Content = "White balance (temperature and tint)", IsChecked = true };
        foreach (var option in new[] { exposure, contrast, saturation, balance })
            body.Children.Add(option);

        var strengthLabel = DialogHint("MATCH STRENGTH  ·  75%");
        body.Children.Add(strengthLabel);
        var strength = new Slider
        {
            Minimum = 0, Maximum = 100, Value = 75,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        strength.ValueChanged += (_, _) =>
            strengthLabel.Text = $"MATCH STRENGTH  ·  {strength.Value:0}%";
        body.Children.Add(strength);
        body.Children.Add(DialogHint("Approximate visual matching, not a calibrated colour transform. " +
            "Existing LUTs, curves, wheels, filters and keyframes are preserved. " +
            "Capture A in the viewer first to compare the before/after result."));

        var feedback = DialogFeedback();
        body.Children.Add(feedback);
        var footer = DialogActions();
        var cancel = DialogButton("Close", () =>
        {
            _colourMatchCancellation?.Cancel();
            window.Close();
        });
        footer.Children.Add(cancel);
        var apply = DialogButton("Analyse and match", () => { });
        footer.Children.Add(apply);
        body.Children.Add(footer);

        async Task RunAsync()
        {
            if (_colourMatchCancellation is not null) return;
            if (!ReferenceEquals(_project, project) ||
                _project.ActiveSequenceId != sequenceId ||
                _project.ColourSettings.WorkingSpace != VideoColourSpace.Rec709)
            {
                feedback.Text = "Project or colour space changed. Reopen Colour Match.";
                return;
            }
            if (source.SelectedIndex < 0) return;
            var referenceId = candidates[source.SelectedIndex].Id;
            var targetIds = selectedIds.Where(id => id != referenceId).ToArray();
            if (targetIds.Length == 0)
            {
                feedback.Text = "Select at least one target other than the reference.";
                return;
            }
            var settings = new ColourMatchSettings(
                strength.Value / 100,
                exposure.IsChecked == true, contrast.IsChecked == true,
                saturation.IsChecked == true, balance.IsChecked == true);
            if (settings.Strength < .001 ||
                !(settings.MatchExposure || settings.MatchContrast ||
                  settings.MatchSaturation || settings.MatchWhiteBalance))
            {
                feedback.Text = "Select a correction component and a non-zero strength.";
                return;
            }

            var reference = project.Clips.FirstOrDefault(c => c.Id == referenceId);
            var referenceAsset = reference is null ? null :
                project.Media.FirstOrDefault(m => m.Id == reference.MediaId);
            if (reference is null || referenceAsset is null ||
                !AutomaticColourMatcher.CanAnalyze(reference, referenceAsset))
            {
                feedback.Text = "Reference footage is no longer available.";
                return;
            }

            var revision = _revision;
            var tokenSource = new CancellationTokenSource();
            _colourMatchCancellation = tokenSource;
            source.IsEnabled = false;
            apply.IsEnabled = false;
            strength.IsEnabled = false;
            foreach (var option in new[] { exposure, contrast, saturation, balance })
                option.IsEnabled = false;
            cancel.Content = "Cancel analysis";
            PausePlayback();
            try
            {
                feedback.Text = "Analysing reference footage…";
                var referenceStats = await AutomaticColourMatcher.SampleAsync(
                    reference.Copy(reference.Start, reference.Duration, reference.SourceIn),
                    referenceAsset, tokenSource.Token);
                var proposed = new List<(string Id, ColorGrade Grade)>();
                var incompatible = 0;
                var failed = 0;
                var unchanged = 0;
                var locked = 0;
                foreach (var id in targetIds)
                {
                    tokenSource.Token.ThrowIfCancellationRequested();
                    var clip = project.Clips.FirstOrDefault(c => c.Id == id);
                    if (clip is null) { incompatible++; continue; }
                    if (project.LockedTracks[clip.TrackIndex]) { locked++; continue; }
                    var asset = project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
                    if (!AutomaticColourMatcher.CanAnalyze(clip, asset))
                    {
                        incompatible++; continue;
                    }

                    feedback.Text = $"Analysing {proposed.Count + failed + unchanged + 1} " +
                        $"of {targetIds.Length}: {clip.Name}…";
                    try
                    {
                        var targetStats = await AutomaticColourMatcher.SampleAsync(
                            clip.Copy(clip.Start, clip.Duration, clip.SourceIn),
                            asset!, tokenSource.Token);
                        var suggestion = AutomaticColourMatcher.Propose(
                            referenceStats, targetStats, clip.Grade, settings);
                        if (suggestion.Grade == clip.Grade)
                            unchanged++;
                        else
                            proposed.Add((id, suggestion.Grade));
                    }
                    catch (OperationCanceledException) when (tokenSource.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex) when (!tokenSource.IsCancellationRequested)
                    {
                        failed++;
                        DiagnosticsLog.Write("Colour matching could not analyse " + clip.Name, ex);
                    }
                }

                tokenSource.Token.ThrowIfCancellationRequested();
                // Don't apply results based on stale source/target grading,
                // a different sequence, or modified media/track properties.
                if (!ReferenceEquals(_project, project) ||
                    project.ActiveSequenceId != sequenceId ||
                    _revision != revision)
                {
                    feedback.Text = "Clips or the project changed during analysis. " +
                        "No grades were applied; run the match again.";
                    return;
                }
                if (proposed.Count > 0)
                {
                    BeginEdit();
                    try
                    {
                        foreach (var (id, grade) in proposed)
                        {
                            var clip = project.Clips.First(c => c.Id == id);
                            clip.Grade = grade;
                        }
                        CommitEdit();
                    }
                    catch
                    {
                        RollBackAttributeEdit();
                        throw;
                    }
                    RefreshAfterBatchAttributes();
                }
                var result = $"Matched {proposed.Count} clip(s) to {reference.Name}. " +
                    $"Skipped {locked} locked, {incompatible} unsupported, " +
                    $"{failed} analysis failures, {unchanged} unchanged. " +
                    "Ctrl+Z undoes the entire match.";
                feedback.Text = result;
                SetStatus(result);
            }
            catch (OperationCanceledException)
            {
                feedback.Text = "Colour matching cancelled. No grades were applied.";
                SetStatus("Colour matching cancelled.");
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Write("Automatic colour matching failed", ex);
                feedback.Text = "Colour matching failed: " + ex.Message;
                SetStatus("Colour matching failed. No changes were applied.");
            }
            finally
            {
                if (ReferenceEquals(_colourMatchCancellation, tokenSource))
                    _colourMatchCancellation = null;
                tokenSource.Dispose();
                if (_colourMatchWindow == window)
                {
                    source.IsEnabled = true;
                    apply.IsEnabled = true;
                    strength.IsEnabled = true;
                    foreach (var option in new[] { exposure, contrast, saturation, balance })
                        option.IsEnabled = true;
                    cancel.Content = "Close";
                }
            }
        }

        apply.Click += async (_, _) => await RunAsync();
        window.Content = new ScrollViewer { Content = body };
        window.Closed += (_, _) =>
        {
            _colourMatchCancellation?.Cancel();
            if (ReferenceEquals(_colourMatchWindow, window))
                _colourMatchWindow = null;
        };
        _ = window.ShowDialog(this);
    }
}
