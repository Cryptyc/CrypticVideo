using System.Runtime.InteropServices;
using System.Globalization;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Controls;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow : Window
{
    private EditorProject _project = new();
    private string? _projectPath;
    private bool _dirty;
    private bool _loadingProject;
    private bool _allowClose;
    private bool _closeDialogActive;
    private long _revision;
    private long _lastAutosavedRevision = -1;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private readonly DispatcherTimer _autosaveTimer = new() { Interval = TimeSpan.FromSeconds(45) };
    private readonly Dictionary<string, Control> _panels = new();
    private readonly Dictionary<string, Window> _floating = new();
    private ListBox? _mediaList;
    private Border? _mediaDropFrame;
    private string _mediaSearch = "";
    private readonly SemaphoreSlim _importGate = new(1, 1);
    private PointerPressedEventArgs? _mediaDragPress;
    private MediaAsset? _mediaDragAsset;
    private Point _mediaDragOrigin;
    private TextBlock? _mediaCount;
    private TextBlock? _inspectorBody;
    private StackPanel? _videoEffectsSection;
    private StackPanel? _audioEffectsSection;
    private Slider? _rotationSlider, _zoomSlider, _positionXSlider, _positionYSlider, _volumeSlider;
    private TextBox? _rotationValue, _zoomValue, _positionXValue, _positionYValue, _volumeValue;
    private CancellationTokenSource? _effectRefreshCancellation;
    private bool _updatingEffects;
    private TextBlock? _viewerTimecode;
    private TextBlock? _viewerDetail;
    private bool _swapped;
    private readonly FfmpegPreviewPlayer _player = new();
    private WriteableBitmap? _previewBitmap;
    private Image? _viewerImage;
    private TextBlock? _previewPlaceholder;
    private Button? _viewerPlayButton;
    private CancellationTokenSource? _seekCancellation;
    private int _activePlaybackGeneration = -1;
    private bool _playingRequested;
    private bool _closing;

    public MainWindow()
    {
        InitializeComponent();
        Timeline.Project = _project;
        Timeline.SelectionChanged += UpdateInspector;
        Timeline.PlayheadChanged += OnTimelineSeek;
        Timeline.MediaDropped += OnMediaDropped;
        Timeline.ClipMoved += MarkDirty;
        Timeline.ZoomChanged += MarkDirty;
        DragDrop.SetAllowDrop(this, true);
        DragDrop.AddDragOverHandler(this, ExplorerDragOver);
        DragDrop.AddDragLeaveHandler(this, (_, _) => SetExplorerDropHighlight(false));
        DragDrop.AddDropHandler(this, ExplorerDrop);
        _player.FrameReady += frame => Dispatcher.UIThread.InvokeAsync(() => DisplayFrame(frame)).GetTask();
        _player.SegmentFinished += (generation, end) =>
            Dispatcher.UIThread.Post(() => OnSegmentFinished(generation, end));
        _player.PlaybackFailed += (generation, message) =>
            Dispatcher.UIThread.Post(() => OnPlaybackFailure(generation, message));
        AttachProjectEvents(_project);
        _panels["media"] = BuildMediaPanel();
        _panels["viewer"] = BuildViewerPanel();
        _panels["inspector"] = BuildInspectorPanel();
        DockAll();
        UpdateTimecode();
        UpdateInspector();
        UpdateProjectTitle();
        KeyDown += MainWindow_KeyDown;
        Closing += MainWindow_Closing;
        Opened += async (_, _) => await TryRecoverUntitledAsync();
        _autosaveTimer.Tick += async (_, _) => await AutosaveAsync();
        _autosaveTimer.Start();
        Closed += (_, _) =>
        {
            _closing = true;
            _autosaveTimer.Stop();
            SetExplorerDropHighlight(false);
            _seekCancellation?.Cancel();
            _effectRefreshCancellation?.Cancel();
            _player.Dispose();
            _previewBitmap?.Dispose();
        };
    }

    private void DockAll()
    {
        LeftDock.Content = null;
        CenterDock.Content = null;
        RightDock.Content = null;
        SetDock(LeftDock, _swapped ? "inspector" : "media");
        SetDock(CenterDock, "viewer");
        SetDock(RightDock, _swapped ? "media" : "inspector");
    }

    private void SetDock(ContentControl host, string key)
    {
        if (_floating.ContainsKey(key))
        {
            host.Content = MakePlaceholder(key);
            return;
        }
        host.Content = _panels[key];
    }

    private Control MakePlaceholder(string key)
    {
        var restore = new Button { Content = $"Dock {DisplayName(key)}" };
        restore.Click += (_, _) => DockPanel(key);
        return new Border
        {
            Background = Brush.Parse("#171B24"), BorderBrush = Brush.Parse("#303848"), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(7), Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Spacing = 14, Children = { new TextBlock { Text = $"{DisplayName(key)} is floating", Foreground = Brush.Parse("#7B899D") }, restore }
            }
        };
    }

    private static string DisplayName(string key) => key switch { "media" => "Media Bin", "viewer" => "Preview Monitor", _ => "Clip Effects" };

    private void FloatPanel(string key)
    {
        if (_floating.TryGetValue(key, out var existing)) { existing.Activate(); return; }
        // Detach the control from its previous content presenter before reparenting.
        var host = new[] { LeftDock, CenterDock, RightDock }.FirstOrDefault(d => ReferenceEquals(d.Content, _panels[key]));
        if (host is null) return;
        host.Content = MakePlaceholder(key);
        var floating = new Window
        {
            Title = $"CrypticVideo — {DisplayName(key)}", Width = key == "viewer" ? 760 : 440, Height = 550,
            MinWidth = 280, MinHeight = 240, Background = Brush.Parse("#0E1015"),
            Content = _panels[key]
        };
        _floating[key] = floating;
        floating.Closed += (_, _) =>
        {
            floating.Content = null;
            _floating.Remove(key);
            DockAll();
        };
        floating.Show(this);
        SetStatus($"{DisplayName(key)} floated. Close the floating window to dock it again.");
    }

    private void DockPanel(string key)
    {
        if (_floating.TryGetValue(key, out var window)) window.Close();
        else DockAll();
    }

    private Border PanelFrame(string key, Control body)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Height = 43, Background = Brush.Parse("#202632") };
        var name = new TextBlock
        {
            Text = DisplayName(key).ToUpperInvariant(), FontWeight = FontWeight.SemiBold,
            FontSize = 11, Foreground = Brush.Parse("#DCE4F2"), Margin = new Thickness(14, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var floatButton = new Button { Content = "↗", Classes = { "ghost" } };
        floatButton.Click += (_, _) => FloatPanel(key);
        Grid.SetColumn(floatButton, 2);
        header.Children.Add(name);
        header.Children.Add(floatButton);
        var stack = new Grid { RowDefinitions = new RowDefinitions("43,*") };
        Grid.SetRow(body, 1);
        stack.Children.Add(header);
        stack.Children.Add(body);
        return new Border
        {
            Background = Brush.Parse("#171B24"), BorderBrush = Brush.Parse("#303848"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(7), Child = stack
        };
    }

    private Control BuildMediaPanel()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("52,38,*,45") };
        var search = new TextBox { Watermark = "Search imported media…", Margin = new Thickness(11, 10, 11, 5), FontSize = 12 };
        search.TextChanged += (_, _) => RefreshMediaBin(search.Text);
        var info = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(13, 8) };
        info.Children.Add(new TextBlock { Text = "DROP EXPLORER FILES HERE", FontWeight = FontWeight.SemiBold, FontSize = 9, Foreground = Brush.Parse("#77859B") });
        _mediaCount = new TextBlock { FontSize = 10, Foreground = Brush.Parse("#77859B") };
        Grid.SetColumn(_mediaCount, 1); info.Children.Add(_mediaCount);

        _mediaList = new ListBox { Margin = new Thickness(8, 1) };
        _mediaList.ItemTemplate = new FuncDataTemplate<MediaAsset>((asset, _) =>
        {
            if (asset is null) return new TextBlock { Text = "(unknown media)" };
            var label = new TextBlock
            {
                Text = asset.Name + (asset.IsMissing ? "  [MISSING]" : ""), FontSize = 12,
                FontWeight = FontWeight.SemiBold,
                Foreground = Brush.Parse(asset.IsMissing ? "#F6AC86" : "#DCE4F2"), TextTrimming = TextTrimming.CharacterEllipsis
            };
            var meta = new TextBlock
            {
                Text = asset.IsMissing ? "SOURCE OFFLINE — SELECT AND CLICK RELINK" :
                       $"{(asset.HasVideo ? "VIDEO" : "AUDIO")}  •  {asset.DurationSeconds:0.00}s  •  DRAG TO TIMELINE",
                FontSize = 9, Foreground = Brush.Parse("#8290A7")
            };
            var content = new Border
            {
                Background = Brush.Parse("#1D2431"), CornerRadius = new CornerRadius(5),
                Padding = new Thickness(8, 7), Margin = new Thickness(0, 2),
                Child = new StackPanel { Spacing = 3, Children = { label, meta } }
            };
            content.PointerPressed += (_, e) => MediaPointerPressed(asset, content, e);
            content.PointerMoved += (_, e) => MediaPointerMoved(asset, content, e);
            content.PointerReleased += (_, _) => ResetMediaDrag();
            return content;
        });
        _mediaList.DoubleTapped += (_, _) => AddSelectedMediaToTimeline();
        var foot = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(10, 6) };
        var import = new Button { Content = "+ Import" }; import.Click += Import_Click;
        var relink = new Button { Content = "Relink" }; relink.Click += RelinkMedia_Click;
        var add = new Button { Content = "Add to timeline" }; add.Click += (_, _) => AddSelectedMediaToTimeline();
        Grid.SetColumn(relink, 1);
        Grid.SetColumn(add, 2);
        foot.Children.Add(import); foot.Children.Add(relink); foot.Children.Add(add);
        Grid.SetRow(info, 1); Grid.SetRow(_mediaList, 2); Grid.SetRow(foot, 3);
        root.Children.Add(search); root.Children.Add(info); root.Children.Add(_mediaList); root.Children.Add(foot);
        DragDrop.SetAllowDrop(root, true);
        DragDrop.AddDragOverHandler(root, ExplorerDragOver);
        DragDrop.AddDragLeaveHandler(root, (_, _) => SetExplorerDropHighlight(false));
        DragDrop.AddDropHandler(root, ExplorerDrop);
        _mediaDropFrame = PanelFrame("media", root);
        RefreshMediaBin();
        return _mediaDropFrame;
    }

    private void RefreshMediaBin(string? filter = null)
    {
        if (_mediaList is null) return;
        _mediaSearch = filter ?? _mediaSearch;
        var selected = _mediaList.SelectedItem;
        _mediaList.ItemsSource = _project.Media
            .Where(m => m.Name.Contains(_mediaSearch, StringComparison.OrdinalIgnoreCase)).ToList();
        if (selected is MediaAsset item && _project.Media.Contains(item))
            _mediaList.SelectedItem = item;
        if (_mediaCount is not null) _mediaCount.Text = $"{_project.Media.Count} ASSETS";
    }

    private void AddSelectedMediaToTimeline()
    {
        var asset = _mediaList?.SelectedItem as MediaAsset;
        if (asset is null) { SetStatus("Choose a media file in the bin first."); return; }
        var clip = _project.AddToTimeline(asset, asset.HasVideo ? 2 : 3);
        OnMediaDropped(clip);
    }

    private Control BuildViewerPanel()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("*,56,44") };
        _previewBitmap = new WriteableBitmap(
            new PixelSize(FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight),
            new Vector(96, 96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
        _viewerImage = new Image { Source = _previewBitmap, Stretch = Stretch.Uniform, IsVisible = false };
        _previewPlaceholder = new TextBlock
        {
            Text = "IMPORT MEDIA AND ADD A CLIP TO THE TIMELINE",
            FontSize = 12, Foreground = Brush.Parse("#8C99AE"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(18)
        };
        var previewSurface = new Grid { Background = Brush.Parse("#080A0E") };
        previewSurface.Children.Add(_viewerImage);
        previewSurface.Children.Add(_previewPlaceholder);
        var preview = new Border
        {
            Background = Brush.Parse("#080A0E"), Margin = new Thickness(12, 12, 12, 0),
            CornerRadius = new CornerRadius(5), ClipToBounds = true, Child = previewSurface
        };
        var transport = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto,Auto,*"), Margin = new Thickness(12, 9) };
        var back = new Button { Content = "◀", Classes = { "ghost" } }; back.Click += StepBack_Click;
        var play = new Button { Content = "▶", Classes = { "ghost" } }; play.Click += Play_Click;
        _viewerPlayButton = play;
        var next = new Button { Content = "▶|", Classes = { "ghost" } }; next.Click += StepForward_Click;
        Grid.SetColumn(back, 1); Grid.SetColumn(play, 2); Grid.SetColumn(next, 3);
        transport.Children.Add(back); transport.Children.Add(play); transport.Children.Add(next);
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        _viewerTimecode = new TextBlock { FontFamily = new FontFamily("Consolas"), FontSize = 13, Foreground = Brush.Parse("#DCE4F2"), Margin = new Thickness(20, 11) };
        _viewerDetail = new TextBlock { Text = "FFmpeg preview   •   30 FPS", FontSize = 11, Foreground = Brush.Parse("#7C899D"), Margin = new Thickness(20, 11) };
        Grid.SetColumn(_viewerDetail, 1); footer.Children.Add(_viewerTimecode); footer.Children.Add(_viewerDetail);
        Grid.SetRow(transport, 1); Grid.SetRow(footer, 2);
        root.Children.Add(preview); root.Children.Add(transport); root.Children.Add(footer);
        return PanelFrame("viewer", root);
    }

    private Control BuildInspectorPanel()
    {
        var root = new Grid { RowDefinitions = new RowDefinitions("44,*") };

        var toolbar = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Background = Brush.Parse("#202632"),
            Margin = new Thickness(0)
        };
        toolbar.Children.Add(new TextBlock
        {
            Text = "CLIP PROPERTIES", Margin = new Thickness(14, 12),
            FontSize = 11, FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#DCE4F2")
        });
        var resetAll = new Button { Content = "Reset all", Margin = new Thickness(6, 4, 10, 4) };
        resetAll.Click += (_, _) =>
        {
            var clip = SelectedClip();
            if (clip is null) return;
            clip.ResetEffects();
            MarkDirty();
            UpdateInspector();
            QueueEffectRefresh(clip);
            SetStatus($"Reset video and audio effects on {clip.Name}.");
        };
        Grid.SetColumn(resetAll, 1);
        toolbar.Children.Add(resetAll);
        root.Children.Add(toolbar);

        var body = new StackPanel { Spacing = 14, Margin = new Thickness(14, 16, 14, 20) };
        _inspectorBody = new TextBlock
        {
            Text = "Select a timeline clip to edit its properties.",
            FontSize = 11, Foreground = Brush.Parse("#A1AEC1"),
            TextWrapping = TextWrapping.Wrap, LineHeight = 17
        };
        body.Children.Add(_inspectorBody);

        _videoEffectsSection = new StackPanel { Spacing = 10 };
        _videoEffectsSection.Children.Add(SectionTitle("VIDEO TRANSFORM"));
        _videoEffectsSection.Children.Add(BuildEffectControl("Rotation", -180, 180, 0, "°",
            (c, v) => c.RotationDegrees = v, out _rotationSlider, out _rotationValue));
        _videoEffectsSection.Children.Add(BuildEffectControl("Zoom", 0.25, 4, 1, "×",
            (c, v) => c.Zoom = v, out _zoomSlider, out _zoomValue));
        _videoEffectsSection.Children.Add(BuildEffectControl("Position X", -960, 960, 0, "px",
            (c, v) => c.PositionX = v, out _positionXSlider, out _positionXValue));
        _videoEffectsSection.Children.Add(BuildEffectControl("Position Y", -540, 540, 0, "px",
            (c, v) => c.PositionY = v, out _positionYSlider, out _positionYValue));
        body.Children.Add(_videoEffectsSection);

        _audioEffectsSection = new StackPanel { Spacing = 10 };
        _audioEffectsSection.Children.Add(SectionTitle("AUDIO LEVELS"));
        _audioEffectsSection.Children.Add(BuildEffectControl("Volume", -60, 12, 0, "dB",
            (c, v) => c.VolumeDb = v, out _volumeSlider, out _volumeValue));
        body.Children.Add(_audioEffectsSection);

        body.Children.Add(new TextBlock
        {
            Text = "Edits apply to the selected clip only. Video transforms are previewed in FFmpeg; " +
                   "volume affects its embedded audio. Keyframes and the independent audio-track mix are not implemented yet.",
            TextWrapping = TextWrapping.Wrap, FontSize = 10, LineHeight = 16,
            Foreground = Brush.Parse("#728096")
        });

        var scroll = new ScrollViewer
        {
            Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        return PanelFrame("inspector", root);
    }

    private static TextBlock SectionTitle(string title) => new()
    {
        Text = title, FontSize = 10, FontWeight = FontWeight.Bold,
        Foreground = Brush.Parse("#8CA7D7"), Margin = new Thickness(0, 5, 0, 0)
    };

    private Control BuildEffectControl(string title, double minimum, double maximum,
        double defaultValue, string unit, Action<TimelineClip, double> write,
        out Slider slider, out TextBox number)
    {
        var layout = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,82,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto"),
            RowSpacing = 5,
            ColumnSpacing = 7
        };
        layout.Children.Add(new TextBlock
        {
            Text = title, FontSize = 12, Foreground = Brush.Parse("#DCE4F2"),
            VerticalAlignment = VerticalAlignment.Center
        });

        var control = new Slider
        {
            Minimum = minimum, Maximum = maximum, Value = defaultValue,
            SmallChange = title == "Zoom" ? 0.05 : title == "Volume" ? 0.5 : 1,
            LargeChange = title == "Zoom" ? 0.25 : title == "Volume" ? 3 : 10,
            HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 1)
        };
        var entry = new TextBox
        {
            Text = NumberText(defaultValue), Width = 66, FontSize = 11,
            HorizontalContentAlignment = HorizontalAlignment.Right,
            Padding = new Thickness(5, 3)
        };
        var unitLabel = new TextBlock
        {
            Text = unit, FontSize = 10, Foreground = Brush.Parse("#77859B"),
            VerticalAlignment = VerticalAlignment.Center
        };
        var reset = new Button
        {
            Content = "↺", Classes = { "ghost" }, Padding = new Thickness(4, 2)
        };
        ToolTip.SetTip(reset, $"Reset {title}");
        reset.Click += (_, _) => control.Value = defaultValue;

        var right = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        right.Children.Add(entry);
        right.Children.Add(unitLabel);
        Grid.SetColumn(right, 1);
        Grid.SetColumn(reset, 2);
        Grid.SetRow(control, 1);
        Grid.SetColumnSpan(control, 3);
        layout.Children.Add(right);
        layout.Children.Add(reset);
        layout.Children.Add(control);

        control.ValueChanged += (_, _) =>
        {
            entry.Text = NumberText(control.Value);
            if (_updatingEffects) return;
            var clip = SelectedClip();
            if (clip is null) return;
            write(clip, control.Value);
            MarkDirty();
            QueueEffectRefresh(clip);
        };

        void CommitEntry()
        {
            if (double.TryParse(entry.Text, NumberStyles.Float, CultureInfo.CurrentCulture,
                out var value) && double.IsFinite(value))
                control.Value = Math.Clamp(value, minimum, maximum);
            entry.Text = NumberText(control.Value);
        }
        entry.LostFocus += (_, _) => CommitEntry();
        entry.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            CommitEntry();
            e.Handled = true;
        };

        slider = control;
        number = entry;
        return layout;
    }

    private static string NumberText(double number) =>
        number.ToString("0.##", CultureInfo.CurrentCulture);

    private TimelineClip? SelectedClip() =>
        _project.Clips.FirstOrDefault(clip => clip.Id == Timeline.SelectedClipId);

    private void UpdateInspector()
    {
        if (_inspectorBody is null) return;
        var clip = SelectedClip();
        var asset = clip is null ? null : _project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        _inspectorBody.Text = clip is null
            ? "No selection\n\nChoose a clip in the timeline to adjust its video and audio properties."
            : $"SOURCE  {clip.Name}\nTRACK  {(clip.TrackIndex switch { 0 => "V3", 1 => "V2", 2 => "V1", 3 => "A2", _ => "A1" })}\n" +
              $"START  {clip.Start:0.000}s   LENGTH  {clip.Duration:0.000}s";

        if (_videoEffectsSection is not null)
            _videoEffectsSection.IsVisible = clip is { IsAudio: false };
        if (_audioEffectsSection is not null)
            _audioEffectsSection.IsVisible = clip is not null && (asset?.HasAudio ?? false);

        _updatingEffects = true;
        try
        {
            SetEffectValue(_rotationSlider, _rotationValue, clip?.RotationDegrees ?? 0);
            SetEffectValue(_zoomSlider, _zoomValue, clip?.Zoom ?? 1);
            SetEffectValue(_positionXSlider, _positionXValue, clip?.PositionX ?? 0);
            SetEffectValue(_positionYSlider, _positionYValue, clip?.PositionY ?? 0);
            SetEffectValue(_volumeSlider, _volumeValue, clip?.VolumeDb ?? 0);
        }
        finally { _updatingEffects = false; }
    }

    private static void SetEffectValue(Slider? slider, TextBox? field, double value)
    {
        if (slider is not null) slider.Value = value;
        if (field is not null) field.Text = NumberText(value);
    }

    private void QueueEffectRefresh(TimelineClip changedClip)
    {
        Timeline.Refresh();
        _effectRefreshCancellation?.Cancel();
        var cancellation = new CancellationTokenSource();
        _effectRefreshCancellation = cancellation;
        var changedId = changedClip.Id;
        _ = RefreshEffectPreviewAsync(changedId, cancellation.Token);
    }

    private async Task RefreshEffectPreviewAsync(string changedId, CancellationToken token)
    {
        try
        {
            // Restart at the current sequence position only after a short
            // delay: moving a slider should not start dozens of FFmpeg processes.
            await Task.Delay(160, token);
            Dispatcher.UIThread.Post(() =>
            {
                if (_closing || token.IsCancellationRequested) return;
                if (VideoAt(_project.PlayheadSeconds)?.Clip.Id != changedId) return;
                if (_playingRequested) PlayCurrentSegment();
                else QueueStillPreview();
            });
        }
        catch (OperationCanceledException) { }
    }

    private void UpdateTimecode()
    {
        var frame = (int)Math.Round(_project.PlayheadSeconds * _project.FrameRate);
        var tc = $"{frame / (3600 * 30):00}:{frame / (60 * 30) % 60:00}:{frame / 30 % 60:00}:{frame % 30:00}";
        TimelineTimecode.Text = tc;
        if (_viewerTimecode is not null) _viewerTimecode.Text = tc;
    }

    private void SetStatus(string message) => StatusText.Text = message;


    private static readonly HashSet<string> AcceptedMediaExtensions = new(
        new[] { ".mp4", ".m4v", ".mov", ".mkv", ".avi", ".webm", ".mxf",
                ".mpg", ".mpeg", ".wmv", ".mts", ".m2ts", ".flv",
                ".mp3", ".wav", ".flac", ".aac", ".ogg", ".opus",
                ".m4a", ".aif", ".aiff" }, StringComparer.OrdinalIgnoreCase);

    private async void Import_Click(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import video and audio",
            AllowMultiple = true,
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Video and audio")
                {
                    Patterns = AcceptedMediaExtensions.Select(extension => "*" + extension).ToArray()
                }
            }
        });
        await ImportMediaPathsAsync(files.Select(file => file.TryGetLocalPath()));
    }

    private void ExplorerDragOver(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        e.DragEffects = DragDropEffects.Copy;
        SetExplorerDropHighlight(true);
        e.Handled = true;
    }

    private void ExplorerDrop(object? sender, DragEventArgs e)
    {
        if (!e.DataTransfer.Contains(DataFormat.File)) return;
        // Capture paths synchronously; Avalonia owns/disposes drag data after this event.
        var paths = e.DataTransfer.TryGetFiles()?
            .OfType<IStorageFile>()
            .Select(file => file.TryGetLocalPath())
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .ToArray() ?? Array.Empty<string>();
        SetExplorerDropHighlight(false);
        e.DragEffects = paths.Length > 0 ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        _ = ImportMediaPathsAsync(paths);
    }

    private void SetExplorerDropHighlight(bool active)
    {
        if (_mediaDropFrame is null) return;
        _mediaDropFrame.BorderBrush = Brush.Parse(active ? "#6AA8FA" : "#303848");
        _mediaDropFrame.BorderThickness = active ? new Thickness(2) : new Thickness(1);
    }

    private async Task ImportMediaPathsAsync(IEnumerable<string?> paths)
    {
        var incoming = paths.Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => path!).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (incoming.Length == 0) return;
        await _importGate.WaitAsync();
        try
        {
            var imported = 0;
            var duplicates = 0;
            var failures = new List<string>();
            foreach (var path in incoming)
            {
                if (_closing) break;
                if (!File.Exists(path) || !AcceptedMediaExtensions.Contains(Path.GetExtension(path)))
                {
                    failures.Add($"{Path.GetFileName(path)}: not a supported local video/audio file");
                    continue;
                }
                if (_project.Media.Any(asset =>
                    string.Equals(asset.FilePath, path, StringComparison.OrdinalIgnoreCase)))
                {
                    duplicates++;
                    continue;
                }
                try
                {
                    SetStatus($"Importing {Path.GetFileName(path)}…");
                    var asset = await FfmpegMediaService.ProbeAsync(path);
                    if (_closing) break;
                    _project.AddImportedMedia(asset);
                    imported++;
                }
                catch (Exception ex)
                {
                    failures.Add($"{Path.GetFileName(path)}: {ex.Message}");
                }
            }
            if (_closing) return;
            var summary = $"Imported {imported} media file(s)";
            if (duplicates > 0) summary += $"; {duplicates} already imported";
            if (failures.Count > 0) summary += $"; {failures.Count} failed — {failures[0]}";
            else summary += ". Drag an asset onto V1–V3 or A1–A2.";
            SetStatus(summary);
        }
        finally
        {
            _importGate.Release();
        }
    }

    private void MediaPointerPressed(MediaAsset asset, Control row, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed) return;
        _mediaDragAsset = asset;
        _mediaDragOrigin = e.GetPosition(row);
        _mediaDragPress = e;
    }

    private async void MediaPointerMoved(MediaAsset asset, Control row, PointerEventArgs e)
    {
        if (_mediaDragAsset != asset || _mediaDragPress is null) return;
        if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
        {
            ResetMediaDrag();
            return;
        }
        var position = e.GetPosition(row);
        if (Math.Abs(position.X - _mediaDragOrigin.X) < 6 &&
            Math.Abs(position.Y - _mediaDragOrigin.Y) < 6)
            return;

        var trigger = _mediaDragPress;
        ResetMediaDrag();
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(MediaDragData.AssetId, asset.Id));
        try
        {
            await DragDrop.DoDragDropAsync(trigger, data, DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            SetStatus($"Unable to start media drag: {ex.Message}");
        }
    }

    private void ResetMediaDrag()
    {
        _mediaDragAsset = null;
        _mediaDragPress = null;
    }

    private void OnMediaDropped(TimelineClip clip)
    {
        SeekTo(clip.Start);
        var track = clip.TrackIndex switch
        {
            0 => "V3", 1 => "V2", 2 => "V1", 3 => "A2", _ => "A1"
        };
        SetStatus($"Added {clip.Name} to {track} at {clip.Start:0.000}s.");
    }

    private void Swap_Click(object? sender, RoutedEventArgs e) { _swapped = !_swapped; DockAll(); MarkDirty(); SetStatus("Media bin and inspector dock positions swapped."); }
    private void ResetLayout_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var window in _floating.Values.ToArray()) window.Close();
        _swapped = false;
        WorkspaceGrid.ColumnDefinitions[0].Width = new GridLength(310);
        WorkspaceGrid.ColumnDefinitions[4].Width = new GridLength(290);
        DockAll(); MarkDirty(); SetStatus("Workspace layout reset.");
    }
    private void Demo_Click(object? sender, RoutedEventArgs e)
    {
        if (_project.Clips.Count > 0) { SetStatus("Demo clips can only be loaded into an empty timeline."); return; }
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Opening Shot", TrackIndex = 2, Start = 0, Duration = 8 });
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Street Scene", TrackIndex = 2, Start = 8, Duration = 12 });
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Cutaway", TrackIndex = 1, Start = 5, Duration = 7 });
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Title Overlay", TrackIndex = 0, Start = 2, Duration = 5 });
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Background Music", TrackIndex = 3, Start = 0, Duration = 25, IsAudio = true });
        _project.Clips.Add(new TimelineClip { Name = "DEMO • Voiceover", TrackIndex = 4, Start = 3, Duration = 14, IsAudio = true });
        SetStatus("Loaded illustration-only demo clips. They are not linked to actual media.");
    }
    private void ZoomIn_Click(object? sender, RoutedEventArgs e) { _project.ZoomPixelsPerSecond = Math.Min(100, _project.ZoomPixelsPerSecond + 5); Timeline.Refresh(); MarkDirty(); }
    private void ZoomOut_Click(object? sender, RoutedEventArgs e) { _project.ZoomPixelsPerSecond = Math.Max(8, _project.ZoomPixelsPerSecond - 5); Timeline.Refresh(); MarkDirty(); }
    private void Split_Click(object? sender, RoutedEventArgs e)
    {
        SetStatus(_project.SplitAt(Timeline.SelectedClipId, _project.PlayheadSeconds) ? "Clip split at playhead." : "Select a clip and position the playhead inside it before splitting.");
        Timeline.Refresh(); UpdateInspector();
    }
    private void Delete_Click(object? sender, RoutedEventArgs e)
    {
        var clip = _project.Clips.FirstOrDefault(c => c.Id == Timeline.SelectedClipId);
        if (clip is not null) { _project.Clips.Remove(clip); SetStatus("Timeline clip removed."); }
    }
    private void StepBack_Click(object? sender, RoutedEventArgs e) => SeekTo(_project.PlayheadSeconds - 1.0 / _project.FrameRate);
    private void StepForward_Click(object? sender, RoutedEventArgs e) => SeekTo(_project.PlayheadSeconds + 1.0 / _project.FrameRate);
    private void Play_Click(object? sender, RoutedEventArgs e)
    {
        if (_playingRequested) PausePlayback();
        else
        {
            _playingRequested = true;
            SetPlayButtons();
            PlayCurrentSegment();
        }
    }
    private void Export_Click(object? sender, RoutedEventArgs e) => SetStatus("Export is not implemented yet. No file was created.");
    private void EditMenu_Click(object? sender, RoutedEventArgs e) => SetStatus("Edit commands: select, drag, split with Ctrl+K, delete selected clips.");
    private void ViewMenu_Click(object? sender, RoutedEventArgs e) => SetStatus("Use ↗ on each dock to float its panel; close the floating window to dock it again.");
    private void Help_Click(object? sender, RoutedEventArgs e) => SetStatus("CrypticVideo 0.2 — FFmpeg playback preview. See README for FFmpeg setup and remaining limitations.");

    private void SetPlayButtons()
    {
        var symbol = _playingRequested ? "Ⅱ" : "▶";
        TimelinePlayButton.Content = symbol;
        if (_viewerPlayButton is not null) _viewerPlayButton.Content = symbol;
    }

    private void PausePlayback()
    {
        _playingRequested = false;
        _activePlaybackGeneration = -1;
        _player.Stop();
        SetPlayButtons();
    }

    private void SeekTo(double time)
    {
        PausePlayback();
        _project.PlayheadSeconds = Math.Max(0, time);
        UpdateTimecode();
        Timeline.Refresh();
        QueueStillPreview();
    }

    private void OnTimelineSeek()
    {
        PausePlayback();
        UpdateTimecode();
        QueueStillPreview();
    }

    private (TimelineClip Clip, MediaAsset Asset)? VideoAt(double time)
    {
        // Smaller track indices are above larger ones (V3 takes precedence over V1).
        foreach (var clip in _project.Clips
            .Where(c => !c.IsAudio && time >= c.Start && time < c.Start + c.Duration)
            .OrderBy(c => c.TrackIndex).ThenByDescending(c => c.Start))
        {
            var asset = _project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
            if (asset is { HasVideo: true } && File.Exists(asset.FilePath))
                return (clip, asset);
        }
        return null;
    }

    private double SegmentEnd(TimelineClip active, double time)
    {
        var end = active.Start + active.Duration;
        foreach (var clip in _project.Clips)
        {
            if (clip.IsAudio || clip.Id == active.Id || clip.Start <= time || clip.Start >= end) continue;
            if (clip.TrackIndex < active.TrackIndex ||
                (clip.TrackIndex == active.TrackIndex && clip.Start > active.Start))
                end = Math.Min(end, clip.Start);
        }
        return end;
    }

    private void PlayCurrentSegment()
    {
        if (!_playingRequested || _closing) return;
        _seekCancellation?.Cancel();
        var active = VideoAt(_project.PlayheadSeconds);
        if (active is null)
        {
            PausePlayback();
            SetStatus("No linked video clip is under the playhead. Add imported video to V1 and seek inside it.");
            return;
        }

        var (clip, asset) = active.Value;
        var source = clip.SourceIn + (_project.PlayheadSeconds - clip.Start);
        var available = Math.Min(SegmentEnd(clip, _project.PlayheadSeconds) - _project.PlayheadSeconds,
            asset.DurationSeconds - source);
        if (available <= 0.005)
        {
            PausePlayback();
            SetStatus("Reached the end of this source clip.");
            return;
        }
        try
        {
            _activePlaybackGeneration = _player.Play(asset, source, available, _project.PlayheadSeconds, clip.GetEffects());
            SetStatus($"Playing {asset.Name} via FFmpeg (software preview).");
            if (_viewerDetail is not null)
                _viewerDetail.Text = $"{asset.Width} × {asset.Height}  •  {asset.FramesPerSecond:0.##} FPS source";
        }
        catch (Exception ex)
        {
            PausePlayback();
            SetStatus($"Unable to start preview: {ex.Message}");
        }
    }

    private void OnSegmentFinished(int generation, double end)
    {
        if (_closing || !_playingRequested || generation != _activePlaybackGeneration) return;
        _project.PlayheadSeconds = end;
        UpdateTimecode();
        Timeline.Refresh();
        if (VideoAt(end) is null)
        {
            PausePlayback();
            SetStatus("Playback reached the end of the video sequence (gaps are not yet rendered).");
            return;
        }
        PlayCurrentSegment();
    }

    private void OnPlaybackFailure(int generation, string error)
    {
        if (_closing || generation != _activePlaybackGeneration) return;
        if (error.StartsWith("Audio preview:", StringComparison.Ordinal))
        {
            SetStatus(error);
            return;
        }
        PausePlayback();
        SetStatus($"Preview error: {error}");
    }

    private void DisplayFrame(PreviewFrame frame)
    {
        if (_closing || (!_playingRequested && frame.Generation >= 0) ||
            (frame.Generation >= 0 && frame.Generation != _activePlaybackGeneration))
            return;
        if (_previewBitmap is null || _viewerImage is null) return;
        using (var framebuffer = _previewBitmap.Lock())
        {
            var rowBytes = FfmpegMediaService.PreviewWidth * 4;
            for (var y = 0; y < FfmpegMediaService.PreviewHeight; y++)
                Marshal.Copy(frame.Pixels, y * rowBytes,
                    IntPtr.Add(framebuffer.Address, y * framebuffer.RowBytes), rowBytes);
        }
        _viewerImage.IsVisible = true;
        if (_previewPlaceholder is not null) _previewPlaceholder.IsVisible = false;

        // WriteableBitmap pixels change without Image.Source changing.
        // Avalonia caches the rendered image and won't necessarily redraw it
        // until the Image visual is explicitly invalidated. Without this,
        // video can remain visibly stuck on the first decoded frame.
        _viewerImage.InvalidateVisual();

        if (frame.Generation >= 0)
        {
            _project.PlayheadSeconds = frame.TimelineTime;
            UpdateTimecode();
            Timeline.Refresh();
        }
    }

    private void QueueStillPreview()
    {
        _seekCancellation?.Cancel();
        if (_playingRequested || _closing) return;
        var active = VideoAt(_project.PlayheadSeconds);
        if (active is null)
        {
            if (_viewerImage is not null) _viewerImage.IsVisible = false;
            if (_previewPlaceholder is not null)
            {
                _previewPlaceholder.Text = "NO VIDEO AT PLAYHEAD";
                _previewPlaceholder.IsVisible = true;
            }
            return;
        }
        var tokenSource = new CancellationTokenSource();
        _seekCancellation = tokenSource;
        var (clip, asset) = active.Value;
        var position = clip.SourceIn + _project.PlayheadSeconds - clip.Start;
        _ = ShowStillAsync(asset, position, clip.GetEffects(), tokenSource.Token);
    }

    private async Task ShowStillAsync(MediaAsset asset, double position, ClipEffects effects, CancellationToken token)
    {
        try
        {
            // Debounce drag scrubbing to avoid launching FFmpeg for every pointer event.
            await Task.Delay(90, token);
            var pixels = await FfmpegMediaService.DecodeStillAsync(asset.FilePath, position, token, effects);
            if (pixels is null || token.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!token.IsCancellationRequested && !_playingRequested)
                    DisplayFrame(new PreviewFrame(-1, pixels, _project.PlayheadSeconds));
            });
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_closing && !token.IsCancellationRequested)
                    SetStatus($"Still-frame preview failed: {ex.Message}");
            });
        }
    }

    private void MainWindow_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.S && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            if ((e.KeyModifiers & KeyModifiers.Shift) != 0) SaveAsProject_Click(sender, new RoutedEventArgs());
            else SaveProject_Click(sender, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.O && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            OpenProject_Click(sender, new RoutedEventArgs()); e.Handled = true;
        }
        else if (e.Key == Key.N && (e.KeyModifiers & KeyModifiers.Control) != 0)
        {
            NewProject_Click(sender, new RoutedEventArgs()); e.Handled = true;
        }
        else if (e.Key == Key.K && (e.KeyModifiers & KeyModifiers.Control) != 0) { Split_Click(sender, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Key.Delete) { Delete_Click(sender, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Key.Space && e.Source is not TextBox)
        {
            Play_Click(sender, new RoutedEventArgs());
            e.Handled = true;
        }
    }
}
