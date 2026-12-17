using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// Non-destructive clip dialogue cleanup. Edits operate on the selected clip;
/// matching measures and adjusts all eligible selected audio-bearing clips
/// in one undo transaction. Analysis never changes source media files.
/// </summary>
public partial class MainWindow
{
    private Window? _dialogueCleanupWindow;
    private CancellationTokenSource? _dialogueAnalysisCancellation;

    private List<TimelineClip> SelectedDialogueTargets()
    {
        var ids = Timeline.SelectedClipIds.ToHashSet(StringComparer.Ordinal);
        return _project.Clips
            .Where(c => ids.Contains(c.Id) &&
                !_project.LockedTracks[c.TrackIndex] &&
                !c.TimeRemap.Enabled && c.Title is null &&
                string.IsNullOrEmpty(c.SourceSequenceId) &&
                _project.Media.Any(m => m.Id == c.MediaId && m.HasAudio))
            .Where(c => c.IsAudio ||
                (!c.SuppressEmbeddedAudio &&
                 (string.IsNullOrEmpty(c.LinkGroupId) ||
                  !_project.Clips.Any(other => other.IsAudio &&
                      other.LinkGroupId == c.LinkGroupId))))
            .OrderByDescending(c => c.IsAudio)
            .ToList();
    }

    private void DialogueCleanup_Click(object? sender, RoutedEventArgs e)
    {
        if (_dialogueCleanupWindow is not null)
        {
            _dialogueCleanupWindow.Activate();
            return;
        }
        var selected = SelectedDialogueTargets();
        if (selected.Count == 0)
        {
            SetStatus("Select an unlocked audio clip (or video with audible embedded audio) " +
                "to clean up. Nested clips and speed-remapped clips need ordinary audio first.");
            return;
        }
        var focus = selected.FirstOrDefault(c => c.Id == Timeline.SelectedClipId)
            ?? selected[0];
        var source = _project.Media.First(m => m.Id == focus.MediaId);
        var ownerProject = _project;
        var ownerSequence = _project.ActiveSequenceId;

        var window = new Window
        {
            Title = "Dialogue & Audio Cleanup — CrypticVideo",
            Width = 835, Height = 780, MinWidth = 625, MinHeight = 550,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#182231")
        };
        _dialogueCleanupWindow = window;
        var body = new StackPanel
        {
            Spacing = 12, Margin = new Thickness(18, 16, 20, 18)
        };
        body.Children.Add(new TextBlock
        {
            Text = "DIALOGUE & AUDIO CLEANUP",
            FontSize = 19, FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#F0F6FF")
        });
        body.Children.Add(new TextBlock
        {
            Text = "Editing: " + focus.Name + "   •   " + selected.Count +
                " selected audible clip(s). All processing is non-destructive; " +
                "preview and export share the same processing chain.",
            Foreground = Brush.Parse("#B8D0EA"), TextWrapping = TextWrapping.Wrap
        });
        var status = new TextBlock
        {
            Text = "Use a noise-only excerpt to capture a profile, then enable noise reduction. " +
                "Loudness matching works across all eligible clips in your selection.",
            Foreground = Brush.Parse("#D0E9F7"),
            TextWrapping = TextWrapping.Wrap
        };
        bool syncing = false;
        bool busyFlag = false;
        bool Stale() => !ReferenceEquals(_project, ownerProject) ||
            _project.ActiveSequenceId != ownerSequence ||
            !_project.Clips.Contains(focus) ||
            _project.LockedTracks[focus.TrackIndex] ||
            !window.IsVisible;

        var sync = new List<Action>();
        void Sync()
        {
            syncing = true;
            try { foreach (var action in sync) action(); }
            finally { syncing = false; }
        }

        void Change(Func<DialogueCleanupSettings, DialogueCleanupSettings> edit)
        {
            if (syncing || busyFlag || Stale()) return;
            var next = edit(focus.DialogueCleanup);
            if (next == focus.DialogueCleanup ||
                !DialogueCleanupSettings.IsValid(next)) return;
            BeginEffectEdit(); // Coalesce rapid slider changes into one undo edit.
            focus.DialogueCleanup = next;
            MarkDirty();
            QueueEffectRefresh(focus);
            Sync();
        }

        CheckBox Toggle(string caption,
            Func<DialogueCleanupSettings, bool> get,
            Func<DialogueCleanupSettings, bool, DialogueCleanupSettings> set)
        {
            var toggle = new CheckBox
            {
                Content = caption, FontSize = 12, IsChecked = get(focus.DialogueCleanup),
                Foreground = Brush.Parse("#E1EBFA")
            };
            toggle.IsCheckedChanged += (_, _) =>
                Change(s => set(s, toggle.IsChecked == true));
            sync.Add(() => toggle.IsChecked = get(focus.DialogueCleanup));
            return toggle;
        }

        Control ControlSlider(string title, double min, double max,
            double step, string unit,
            Func<DialogueCleanupSettings, double> get,
            Func<DialogueCleanupSettings, double, DialogueCleanupSettings> set)
        {
            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("175,*,86"),
                ColumnSpacing = 10
            };
            var label = new TextBlock
            {
                Text = title, VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush.Parse("#D6E6F7")
            };
            var slider = new Slider
            {
                Minimum = min, Maximum = max,
                Value = get(focus.DialogueCleanup), SmallChange = step,
                LargeChange = step * 5
            };
            var value = new TextBlock
            {
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush.Parse("#D0E7FF")
            };
            slider.ValueChanged += (_, _) =>
            {
                value.Text = slider.Value.ToString("0.##", CultureInfo.InvariantCulture) +
                    " " + unit;
                Change(s => set(s, slider.Value));
            };
            sync.Add(() =>
            {
                slider.Value = get(focus.DialogueCleanup);
                value.Text = slider.Value.ToString("0.##", CultureInfo.InvariantCulture) +
                    " " + unit;
            });
            Grid.SetColumn(slider, 1); Grid.SetColumn(value, 2);
            grid.Children.Add(label); grid.Children.Add(slider); grid.Children.Add(value);
            return grid;
        }

        body.Children.Add(SectionTitle("VOICE ENHANCEMENT"));
        body.Children.Add(Toggle("Enhance speech clarity (presence EQ + gentle compression)",
            s => s.EnhanceVoice, (s, enabled) => s with { EnhanceVoice = enabled }));
        body.Children.Add(ControlSlider("Voice intensity", 0, 1, .05, "×",
            s => s.VoiceStrength, (s, v) => s with { VoiceStrength = v }));

        body.Children.Add(SectionTitle("MAINS HUM & SIBILANCE"));
        body.Children.Add(Toggle("Remove electrical hum and its harmonics",
            s => s.RemoveHum, (s, enabled) => s with { RemoveHum = enabled }));
        var frequency = new ComboBox
        {
            ItemsSource = new[] { "50 Hz (UK/EU)", "60 Hz (US)" },
            SelectedIndex = focus.DialogueCleanup.HumFrequencyHz == 60 ? 1 : 0
        };
        frequency.SelectionChanged += (_, _) =>
        {
            if (frequency.SelectedIndex >= 0)
                Change(s => s with
                {
                    HumFrequencyHz = frequency.SelectedIndex == 0 ? 50 : 60
                });
        };
        sync.Add(() => frequency.SelectedIndex =
            focus.DialogueCleanup.HumFrequencyHz == 60 ? 1 : 0);
        body.Children.Add(frequency);
        body.Children.Add(Toggle("Reduce harsh S, SH and T sounds (de-esser)",
            s => s.DeEss, (s, enabled) => s with { DeEss = enabled }));
        body.Children.Add(ControlSlider("De-esser intensity", 0, 1, .05, "×",
            s => s.DeEssStrength, (s, v) => s with { DeEssStrength = v }));

        body.Children.Add(SectionTitle("IMPULSE & CLIPPING RESTORATION"));
        body.Children.Add(Toggle("Repair clipped waveform (de-clip)",
            s => s.RepairClipping, (s, v) => s with { RepairClipping = v }));
        body.Children.Add(ControlSlider("Clipping threshold", 1, 100, 1, "",
            s => s.ClipThreshold, (s, v) => s with { ClipThreshold = v }));
        body.Children.Add(Toggle("Remove clicks and short impulses",
            s => s.RemoveClicks, (s, v) => s with { RemoveClicks = v }));
        body.Children.Add(ControlSlider("Click threshold", 1, 100, 1, "",
            s => s.ClickThreshold, (s, v) => s with { ClickThreshold = v }));
        body.Children.Add(new TextBlock
        {
            Text = "Lower thresholds are more aggressive. Compare with the original: repair cannot recover every damaged sample.",
            Foreground = Brush.Parse("#AEBFD5"), TextWrapping = TextWrapping.Wrap, FontSize = 11
        });
        body.Children.Add(SectionTitle("NOISE REDUCTION & SPECTRAL PROFILING"));
        body.Children.Add(Toggle("Apply FFT noise reduction to this clip",
            s => s.ReduceNoise, (s, enabled) => s with { ReduceNoise = enabled }));
        body.Children.Add(ControlSlider("Noise reduction", 1, 30, 1, "dB",
            s => s.NoiseReductionDb, (s, v) => s with { NoiseReductionDb = v }));
        body.Children.Add(Toggle("Track changing noise floor",
            s => s.AdaptiveNoise, (s, v) => s with { AdaptiveNoise = v }));
        body.Children.Add(ControlSlider("Spectral smoothing", 0, 50, 1, "bins",
            s => s.NoiseSmoothing, (s, v) => s with { NoiseSmoothing = (int)Math.Round(v) }));
        var profileStatus = new TextBlock
        {
            Foreground = Brush.Parse("#B4DAEF"), TextWrapping = TextWrapping.Wrap
        };
        sync.Add(() => profileStatus.Text =
            focus.DialogueCleanup.NoiseBands is { Length: 15 }
                ? "Custom 15-band noise signature saved with this clip."
                : "No noise signature sampled: generic FFT denoising will be used.");
        body.Children.Add(profileStatus);

        var excerpt = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10
        };
        var localTime = Math.Clamp(_project.PlayheadSeconds - focus.Start,
            0, Math.Max(0, focus.Duration - .5));
        var offsetBox = new TextBox
        {
            Width = 78, Text = localTime.ToString("0.##", CultureInfo.InvariantCulture)
        };
        var durationBox = new TextBox { Width = 70, Text = "1.0" };
        void Field(string name, TextBox edit)
        {
            excerpt.Children.Add(new TextBlock
            {
                Text = name, Foreground = Brush.Parse("#CBDFF4"),
                VerticalAlignment = VerticalAlignment.Center
            });
            excerpt.Children.Add(edit);
        }
        Field("Clip-relative start (s)", offsetBox);
        Field("Noise-only length (s)", durationBox);
        body.Children.Add(excerpt);
        var profileButton = new Button
        {
            Content = "Learn noise profile from source excerpt",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        var clearProfile = new Button { Content = "Clear profile" };
        var profileActions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10
        };
        profileActions.Children.Add(profileButton);
        profileActions.Children.Add(clearProfile);
        body.Children.Add(profileActions);
        body.Children.Add(new TextBlock
        {
            Text = "Place the playhead inside a quiet, noise-only area, or enter its " +
                "start within the clip. Sampling uses the original media and FFmpeg's " +
                "15-band noise estimator. Avoid speech in the sampled excerpt.",
            Foreground = Brush.Parse("#AEBFD5"),
            FontSize = 11, TextWrapping = TextWrapping.Wrap
        });

        body.Children.Add(SectionTitle("ROOM TAIL REDUCTION"));
        body.Children.Add(Toggle("Reduce low-level room reverberation between words",
            s => s.ReduceRoomTail, (s, v) => s with { ReduceRoomTail = v }));
        body.Children.Add(ControlSlider("Tail threshold", -60, -12, 1, "dBFS",
            s => s.RoomTailThresholdDb, (s, v) => s with { RoomTailThresholdDb = v }));
        body.Children.Add(ControlSlider("Tail reduction", 0, 24, 1, "dB",
            s => s.RoomTailReductionDb, (s, v) => s with { RoomTailReductionDb = v }));
        body.Children.Add(ControlSlider("Release", 40, 400, 10, "ms",
            s => s.RoomTailReleaseMs, (s, v) => s with { RoomTailReleaseMs = v }));
        body.Children.Add(new TextBlock
        {
            Text = "Downward expansion reduces quiet late reflections; it cannot remove reflections that overlap speech. Compare against bypass.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#AEC3DC")
        });
        body.Children.Add(SectionTitle("MATCH LOUDNESS ACROSS SELECTED CLIPS"));
        var matchInputs = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 10
        };
        var targetBox = new TextBox { Width = 72, Text = "-18" };
        var peakBox = new TextBox { Width = 72, Text = "-2" };
        void MatchField(string label, TextBox field)
        {
            matchInputs.Children.Add(new TextBlock
            {
                Text = label, VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush.Parse("#C8DCF2")
            });
            matchInputs.Children.Add(field);
        }
        MatchField("Target LUFS", targetBox);
        MatchField("Peak ceiling dBTP", peakBox);
        body.Children.Add(matchInputs);
        var matchButton = new Button
        {
            Content = "Analyse & match " + selected.Count + " selected clip(s)",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        body.Children.Add(matchButton);
        var matchGain = new TextBlock
        {
            Text = "Current clip matching adjustment: " +
                focus.DialogueCleanup.LoudnessMatchGainDb.ToString("+#0.##;-#0.##;0",
                    CultureInfo.InvariantCulture) + " dB",
            Foreground = Brush.Parse("#BCDFF2")
        };
        sync.Add(() => matchGain.Text = "Current clip matching adjustment: " +
            focus.DialogueCleanup.LoudnessMatchGainDb.ToString("+#0.##;-#0.##;0",
                CultureInfo.InvariantCulture) + " dB");
        body.Children.Add(matchGain);
        body.Children.Add(new TextBlock
        {
            Text = "Matching measures the trimmed source after clip volume and cleanup, " +
                "but before track/master processing. It observes a true-peak ceiling " +
                "and limits gain to ±24 dB. Time-remapped, locked, nested and silent " +
                "clips are skipped. Edit timeline fades or mixer settings afterwards " +
                "as needed; this is not a hard peak limiter.",
            FontSize = 11, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#AEC3DC")
        });

        var reset = new Button
        {
            Content = "Reset dialogue cleanup on focused clip"
        };
        reset.Click += (_, _) => Change(_ => new DialogueCleanupSettings());
        body.Children.Add(reset);
        var busy = new ProgressBar
        {
            IsIndeterminate = true, Height = 6, IsVisible = false
        };
        body.Children.Add(busy);
        var cancel = new Button
        {
            Content = "Cancel analysis", IsEnabled = false,
            HorizontalAlignment = HorizontalAlignment.Left
        };
        cancel.Click += (_, _) => _dialogueAnalysisCancellation?.Cancel();
        body.Children.Add(cancel);
        body.Children.Add(status);

        double Read(TextBox box, double lower, double upper, string name)
        {
            if (!double.TryParse(box.Text, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var value) ||
                !double.IsFinite(value) || value < lower || value > upper)
                throw new InvalidOperationException(
                    name + " must be between " + lower + " and " + upper + ".");
            return value;
        }

        async Task Work(Func<CancellationToken, Task> run)
        {
            if (busyFlag || Stale()) return;
            busyFlag = true;
            busy.IsVisible = true;
            cancel.IsEnabled = true;
            profileButton.IsEnabled = matchButton.IsEnabled = false;
            using var tokenSource = new CancellationTokenSource();
            _dialogueAnalysisCancellation = tokenSource;
            try
            {
                CommitEdit(); // Flush any slider edits before async operations.
                await run(tokenSource.Token);
            }
            catch (OperationCanceledException)
            {
                if (window.IsVisible) status.Text = "Analysis canceled; settings unchanged.";
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Write("Dialogue cleanup analysis failed", ex);
                if (window.IsVisible) status.Text = "Dialogue analysis failed: " + ex.Message;
            }
            finally
            {
                if (ReferenceEquals(_dialogueAnalysisCancellation, tokenSource))
                    _dialogueAnalysisCancellation = null;
                busyFlag = false;
                if (window.IsVisible)
                {
                    busy.IsVisible = false;
                    cancel.IsEnabled = false;
                    profileButton.IsEnabled = matchButton.IsEnabled = true;
                    Sync();
                }
            }
        }

        profileButton.Click += async (_, _) => await Work(async token =>
        {
            var begin = Read(offsetBox, 0, focus.Duration, "Noise start");
            var length = Read(durationBox, .25, 8, "Noise length");
            if (begin + length > focus.Duration + 0.0001)
                throw new InvalidOperationException("The noise excerpt must fit inside the clip.");
            status.Text = "Capturing the spectral noise signature…";
            var currentSource = ownerProject.Media.FirstOrDefault(m => m.Id == focus.MediaId);
            if (currentSource is null || currentSource.IsMissing) throw new InvalidOperationException("Source is offline.");
            var identity = SourceProcessingService.AudioIdentity(currentSource);
            var stamp = MediaSourceFileStamp.Capture(currentSource.FilePath);
            var revision = _revision;
            var bands = await DialogueAnalysisService.CaptureNoiseAsync(
                currentSource.FilePath, focus.SourceIn + begin, length, token, currentSource.SourceSettings);
            token.ThrowIfCancellationRequested();
            if (Stale() || _revision != revision || !ownerProject.Media.Contains(currentSource) ||
                focus.MediaId != currentSource.Id || !stamp.Matches(currentSource.FilePath) ||
                SourceProcessingService.AudioIdentity(currentSource) != identity)
            { status.Text = "Source or clip changed during analysis. No profile applied."; return; }
            BeginEdit();
            focus.DialogueCleanup = focus.DialogueCleanup with
            {
                NoiseBands = bands, ReduceNoise = true, NoiseSourceIdentity = identity
            };
            CommitEdit();
            QueueEffectRefresh(focus);
            Sync();
            status.Text = "Learned all 15 noise bands. Denoising enabled.";
        });

        clearProfile.Click += (_, _) =>
            Change(s => s with { NoiseBands = null, ReduceNoise = false, NoiseSourceIdentity = null });

        matchButton.Click += async (_, _) => await Work(async token =>
        {
            var target = Read(targetBox, -36, -9, "Target LUFS");
            var ceiling = Read(peakBox, -9, -.1, "True peak");
            var revision = _revision;
            var matches = new List<(TimelineClip Clip, double Gain,
                double Start, double Duration, DialogueCleanupSettings Before, MediaAsset Asset, string Identity, MediaSourceFileStamp Stamp)>();
            var skipped = new List<string>();
            foreach (var clip in selected)
            {
                token.ThrowIfCancellationRequested();
                if (Stale()) return;
                var original = clip.DialogueCleanup;
                var start = clip.SourceIn;
                var length = clip.Duration;
                try
                {
                    var asset = _project.Media.First(m => m.Id == clip.MediaId);
                    status.Text = "Measuring " + clip.Name + " (" +
                        (matches.Count + skipped.Count + 1) + "/" +
                        selected.Count + ")…";
                    var identity = SourceProcessingService.AudioIdentity(asset);
                    var stamp = MediaSourceFileStamp.Capture(asset.FilePath);
                    var (lufs, tp) = await DialogueAnalysisService.MeasureAsync(
                        clip.Copy(clip.Start, clip.Duration, clip.SourceIn), asset, token);
                    matches.Add((clip, DialogueAnalysisService.MatchingGain(
                        lufs, tp, target, ceiling), start, length, original, asset, identity, stamp));
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    skipped.Add(clip.Name + ": " + ex.Message);
                }
            }

            token.ThrowIfCancellationRequested();
            if (Stale() || _revision != revision)
            { status.Text = "Source or clip changed during analysis. No matching gain applied."; return; }
            var applicable = matches.Where(m =>
                _project.Clips.Contains(m.Clip) &&
                !_project.LockedTracks[m.Clip.TrackIndex] &&
                m.Clip.SourceIn == m.Start && m.Clip.Duration == m.Duration &&
                ReferenceEquals(m.Clip.DialogueCleanup, m.Before) &&
                ownerProject.Media.Contains(m.Asset) && m.Clip.MediaId == m.Asset.Id &&
                m.Stamp.Matches(m.Asset.FilePath) &&
                SourceProcessingService.AudioIdentity(m.Asset) == m.Identity).ToArray();
            if (applicable.Length > 0)
            {
                BeginEdit();
                foreach (var item in applicable)
                    item.Clip.DialogueCleanup = item.Clip.DialogueCleanup with
                    {
                        LoudnessMatchGainDb = item.Gain, LoudnessSourceIdentity = item.Identity
                    };
                CommitEdit();
                if (_playingRequested) PlayCurrentSegment();
                else QueueStillPreview();
                Sync();
            }
            status.Text = "Matched " + applicable.Length + " clip(s) to " +
                target.ToString("0.#", CultureInfo.InvariantCulture) +
                " LUFS (ceiling " + ceiling.ToString("0.#", CultureInfo.InvariantCulture) +
                " dBTP). " + (skipped.Count > 0
                    ? skipped.Count + " skipped: " + string.Join(" | ", skipped.Take(3))
                    : "All selected clips measured.");
            SetStatus(status.Text);
        });

        Sync();
        window.Closing += (_, _) => _dialogueAnalysisCancellation?.Cancel();
        window.Closed += (_, _) =>
        {
            _dialogueCleanupWindow = null;
            _dialogueAnalysisCancellation?.Cancel();
            _dialogueAnalysisCancellation = null;
            if (_effectHistoryTimer.IsEnabled) CommitEdit();
        };
        window.Activated += (_, _) => Sync();
        window.Content = new ScrollViewer
        {
            Content = body,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        };
        window.Show(this);
    }
}
