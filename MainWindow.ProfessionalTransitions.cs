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
/// Modeless transition library. The same native clip fields are edited by
/// timeline handles, the inspector and the preset chooser, ensuring one
/// undo history and a single FFmpeg graph for preview and delivery.
/// </summary>
public partial class MainWindow
{
    private Window? _transitionLibraryWindow;
    private ListBox? _transitionLibraryList;
    private TextBox? _transitionSearch, _transitionDuration,
        _transitionLibrarySoftness;
    private ComboBox? _transitionCategory, _transitionLibraryEasing,
        _transitionInspectorEasing;
    private StackPanel? _transitionInspectorFeatherPanel;
    private Slider? _transitionFeatherSlider;
    private TextBox? _transitionFeatherValue;
    private TextBlock? _transitionDescription, _transitionFeedback;
    private VideoTransitionKind[] _visibleTransitionKinds = Array.Empty<VideoTransitionKind>();
    private bool _transitionBrowserSyncing;

    private void OpenTransitionLibrary_Click(object? sender, RoutedEventArgs e)
    {
        if (_transitionLibraryWindow is not null)
        {
            _transitionLibraryWindow.Activate();
            RefreshTransitionBrowser();
            return;
        }

        var window = new Window
        {
            Title = "Professional Transitions — CrypticVideo",
            Width = 860, Height = 745,
            MinWidth = 650, MinHeight = 515,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#172131")
        };
        _transitionLibraryWindow = window;

        var root = new StackPanel { Margin = new Thickness(18), Spacing = 11 };
        root.Children.Add(new TextBlock
        {
            Text = "PROFESSIONAL TRANSITION LIBRARY",
            FontWeight = FontWeight.Bold,
            FontSize = 20, Foreground = Brush.Parse("#EAF2FF")
        });
        root.Children.Add(new TextBlock
        {
            Text = "20 built-in transitions: dissolves, shape and directional wipes, " +
                "slides, zooms and whip pans. Apply one to the incoming edge, " +
                "outgoing edge or both. The normal timeline fade handles still " +
                "control the transition duration.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#C1D3E9")
        });

        var filters = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9
        };
        _transitionSearch = new TextBox
        {
            Width = 300, Watermark = "Search transitions or descriptions"
        };
        _transitionCategory = new ComboBox
        {
            ItemsSource = new[]
            {
                "All transitions", "Essentials", "Directional wipes",
                "Shape reveals", "Motion"
            },
            SelectedIndex = 0, Width = 190
        };
        _transitionSearch.TextChanged += (_, _) => RefreshTransitionBrowser();
        _transitionCategory.SelectionChanged += (_, _) => RefreshTransitionBrowser();
        filters.Children.Add(_transitionSearch);
        filters.Children.Add(_transitionCategory);
        root.Children.Add(filters);

        _transitionLibraryList = new ListBox { Height = 255 };
        _transitionLibraryList.SelectionChanged += (_, _) =>
            UpdateTransitionBrowserDescription();
        root.Children.Add(_transitionLibraryList);
        _transitionDescription = new TextBlock
        {
            Foreground = Brush.Parse("#E4ECFB"),
            TextWrapping = TextWrapping.Wrap, MinHeight = 53
        };
        root.Children.Add(_transitionDescription);

        var settings = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        settings.Children.Add(new TextBlock
        {
            Text = "Duration (s)",
            Foreground = Brush.Parse("#D8E5FA"),
            VerticalAlignment = VerticalAlignment.Center
        });
        _transitionDuration = new TextBox
        {
            Width = 90, Text = "0.70"
        };
        settings.Children.Add(_transitionDuration);
        settings.Children.Add(new TextBlock
        {
            Text = "Feather (0–25%)",
            Foreground = Brush.Parse("#D8E5FA"),
            VerticalAlignment = VerticalAlignment.Center
        });
        _transitionLibrarySoftness = new TextBox
        {
            Width = 86, Text = "0.04"
        };
        settings.Children.Add(_transitionLibrarySoftness);
        _transitionLibraryEasing = new ComboBox
        {
            ItemsSource = new[]
            {
                "Linear", "Ease in", "Ease out", "Ease in / out", "Hold"
            },
            SelectedIndex = 3, Width = 147
        };
        settings.Children.Add(_transitionLibraryEasing);
        root.Children.Add(settings);

        var apply = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9
        };
        void AddButton(string text, bool incoming, bool outgoing)
        {
            var button = new Button { Content = text };
            button.Click += (_, _) => ApplyTransitionLibrary(incoming, outgoing);
            apply.Children.Add(button);
        }
        AddButton("Apply entrance", incoming: true, outgoing: false);
        AddButton("Apply exit", incoming: false, outgoing: true);
        AddButton("Apply both edges", incoming: true, outgoing: true);
        var preview = new Button { Content = "Seek to entrance" };
        preview.Click += (_, _) =>
        {
            var clip = SelectedClip();
            if (clip is null) { TransitionStatus("Select a timeline clip."); return; }
            SeekTo(Math.Max(0, clip.Start - 0.25));
            TransitionStatus("Play the sequence in the main preview to inspect the transition.");
        };
        apply.Children.Add(preview);
        root.Children.Add(apply);

        root.Children.Add(new TextBlock
        {
            Text = "Transitions act on the selected clip and reveal the picture " +
                "already composited below it. For a true shot-to-shot reveal, " +
                "overlap two video clips at the cut (or use separate stacked tracks). " +
                "Without underlying footage, a reveal shows the background. " +
                "A transition does not automatically extend source media.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B5C8DF"), FontSize = 11
        });
        _transitionFeedback = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MinHeight = 30,
            Foreground = Brush.Parse("#AEE1DB")
        };
        root.Children.Add(_transitionFeedback);

        window.Content = new ScrollViewer { Content = root };
        window.Closed += (_, _) =>
        {
            _transitionLibraryWindow = null;
            _transitionLibraryList = null;
            _transitionSearch = _transitionDuration = _transitionLibrarySoftness = null;
            _transitionCategory = _transitionLibraryEasing = null;
            _transitionDescription = _transitionFeedback = null;
            _visibleTransitionKinds = Array.Empty<VideoTransitionKind>();
        };

        RefreshTransitionBrowser();
        window.Show(this);
    }

    private void TransitionStatus(string message)
    {
        if (_transitionFeedback is not null) _transitionFeedback.Text = message;
        SetStatus(message);
    }

    private VideoTransitionKind? SelectedTransitionFromBrowser()
    {
        var index = _transitionLibraryList?.SelectedIndex ?? -1;
        return index < 0 || index >= _visibleTransitionKinds.Length
            ? null : _visibleTransitionKinds[index];
    }

    private void RefreshTransitionBrowser()
    {
        if (_transitionLibraryWindow is null ||
            _transitionLibraryList is null || _transitionBrowserSyncing)
            return;
        _transitionBrowserSyncing = true;
        try
        {
            var previous = SelectedTransitionFromBrowser();
            var query = (_transitionSearch?.Text ?? "").Trim();
            var category = _transitionCategory?.SelectedItem as string;
            var matches = ProfessionalTransitionLibrary.All
                .Where(d =>
                    (category is null or "All transitions" || d.Category == category) &&
                    (query.Length == 0 ||
                     d.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     d.Description.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                     d.Category.Contains(query, StringComparison.OrdinalIgnoreCase)))
                .ToArray();
            _visibleTransitionKinds = matches.Select(d => d.Kind).ToArray();
            _transitionLibraryList.ItemsSource = matches
                .Select(d => $"{d.Category}  ·  {d.Name}")
                .ToArray();
            var preferred = previous ?? SelectedClip()?.VideoTransition;
            var focus = preferred is null ? -1 :
                Array.IndexOf(_visibleTransitionKinds, preferred.Value);
            _transitionLibraryList.SelectedIndex = focus >= 0
                ? focus : matches.Length > 0 ? 0 : -1;
        }
        finally { _transitionBrowserSyncing = false; }
        UpdateTransitionBrowserDescription();
    }

    private void UpdateTransitionBrowserDescription()
    {
        if (_transitionDescription is null || _transitionBrowserSyncing) return;
        var kind = SelectedTransitionFromBrowser();
        var definition = kind is null ? null :
            ProfessionalTransitionLibrary.All.FirstOrDefault(d => d.Kind == kind);
        _transitionDescription.Text = definition is null
            ? "No matching transitions."
            : definition.Name + "\n" + definition.Description +
              (definition.SupportsSoftness
                  ? "\nFeather softens the moving wipe boundary."
                  : definition.UsesMotion
                      ? "\nMotion runs in the clip's own timeline time."
                      : "");
    }

    private void ApplyTransitionLibrary(bool incoming, bool outgoing)
    {
        try
        {
            var kind = SelectedTransitionFromBrowser() ??
                throw new InvalidOperationException("Choose a transition.");
            var clip = SelectedClip() ??
                throw new InvalidOperationException("Select a video clip first.");
            if (_project.LockedTracks[clip.TrackIndex])
                throw new InvalidOperationException("Unlock the selected track.");
            if (!double.TryParse(_transitionDuration?.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var seconds) ||
                !double.IsFinite(seconds) || seconds < 0 || seconds > 20)
                throw new InvalidOperationException(
                    "Enter a duration between 0 and 20 seconds.");
            if (!double.TryParse(_transitionLibrarySoftness?.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var softness) ||
                !double.IsFinite(softness) || softness < 0 || softness > .25)
                throw new InvalidOperationException(
                    "Feather must be 0–0.25 (fraction of picture width).");

            var easing = (KeyframeEasing)
                Math.Clamp(_transitionLibraryEasing?.SelectedIndex ?? 3, 0, 4);
            // Both handles must fit, and every new duration is frame aligned.
            var available = incoming && outgoing ? clip.Duration / 2 : clip.Duration;
            var duration = Math.Round(Math.Min(seconds, available) * _project.FrameRate) /
                _project.FrameRate;
            duration = Math.Clamp(duration, 0, available);
            CommitEdit();
            BeginEdit();
            ProfessionalTransitionLibrary.Apply(
                clip, kind, duration, incoming, outgoing, easing, softness);
            CommitEdit();
            QueueEffectRefresh(clip);
            UpdateInspector();
            TransitionStatus($"Applied {ProfessionalTransitionLibrary.Label(kind)} " +
                $"to {clip.Name}: {(incoming && outgoing ? "both edges" :
                    incoming ? "entrance" : "exit")} · {duration:0.00}s.");
        }
        catch (Exception ex)
        {
            TransitionStatus("Cannot apply transition: " + ex.Message);
        }
    }

    private void SelectTransitionInInspector(TimelineClip clip, int index)
    {
        if (index < 0 || index >= ProfessionalTransitionLibrary.All.Count ||
            _project.LockedTracks[clip.TrackIndex])
            return;
        var kind = ProfessionalTransitionLibrary.All[index].Kind;
        if (clip.IsAudio ||
            clip.IsAdjustmentLayer &&
            !ProfessionalTransitionLibrary.AllowedOnAdjustmentLayer(kind))
        {
            SetStatus("Select ordinary video for wipes, slides and motion transitions.");
            return;
        }
        clip.VideoTransition = kind;
        if (kind == VideoTransitionKind.None)
            clip.VideoFadeIn = clip.VideoFadeOut = 0;
        else if (clip.VideoFadeIn <= 0 && clip.VideoFadeOut <= 0)
            clip.VideoFadeIn = Math.Min(0.7, clip.Duration);
        if (ProfessionalTransitionLibrary.IsProfessional(kind) &&
            clip.VideoTransitionEasing == KeyframeEasing.Linear)
            clip.VideoTransitionEasing = KeyframeEasing.EaseInOut;
        clip.ClampTransitionsToDuration(clip.Duration);
    }

    private Control BuildProfessionalTransitionSettings()
    {
        var panel = new StackPanel { Spacing = 7 };
        var browse = new Button
        {
            Content = "Browse 20 transitions and apply…",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        browse.Click += OpenTransitionLibrary_Click;
        panel.Children.Add(browse);

        _transitionInspectorFeatherPanel = new StackPanel { Spacing = 4 };
        _transitionInspectorFeatherPanel.Children.Add(
            BuildEffectControl("Wipe feather", 0, .25, 0.04, "×",
                (clip, value) => clip.VideoTransitionSoftness = value,
                out _transitionFeatherSlider, out _transitionFeatherValue));
        panel.Children.Add(_transitionInspectorFeatherPanel);

        var easingRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*")
        };
        easingRow.Children.Add(new TextBlock
        {
            Text = "Transition easing",
            FontSize = 11, VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brush.Parse("#C7D7ED"),
            Margin = new Thickness(0, 0, 9, 0)
        });
        _transitionInspectorEasing = new ComboBox
        {
            ItemsSource = new[] { "Linear", "Ease in", "Ease out",
                "Ease in / out", "Hold" },
            SelectedIndex = 0
        };
        _transitionInspectorEasing.SelectionChanged += (_, _) =>
        {
            if (_updatingEffects || _transitionInspectorEasing.SelectedIndex < 0)
                return;
            var clip = SelectedClip();
            if (clip is null || clip.IsAudio ||
                _project.LockedTracks[clip.TrackIndex]) return;
            var easing = (KeyframeEasing)_transitionInspectorEasing.SelectedIndex;
            if (clip.VideoTransitionEasing == easing) return;
            BeginEdit();
            clip.VideoTransitionEasing = easing;
            CommitEdit();
            QueueEffectRefresh(clip);
        };
        Grid.SetColumn(_transitionInspectorEasing, 1);
        easingRow.Children.Add(_transitionInspectorEasing);
        panel.Children.Add(easingRow);
        panel.Children.Add(new TextBlock
        {
            Text = "Wipes use spatial alpha; slide and zoom effects move the " +
                "clip over the underlying picture. Drag the timeline's " +
                "transition handles to resize each edge.",
            Foreground = Brush.Parse("#AFC3DB"),
            TextWrapping = TextWrapping.Wrap, FontSize = 10
        });
        return panel;
    }

    private void SyncProfessionalTransitionSettings(TimelineClip? clip)
    {
        if (_transitionInspectorFeatherPanel is not null)
            _transitionInspectorFeatherPanel.IsVisible = clip is not null &&
                ProfessionalTransitionLibrary.IsWipe(clip.VideoTransition);
        if (_transitionInspectorEasing is not null)
            _transitionInspectorEasing.SelectedIndex =
                (int)(clip?.VideoTransitionEasing ?? KeyframeEasing.Linear);
        if (_transitionFeatherSlider is not null && _transitionFeatherValue is not null)
            SetEffectValue(_transitionFeatherSlider,
                _transitionFeatherValue, clip?.VideoTransitionSoftness ?? 0);
    }
}
