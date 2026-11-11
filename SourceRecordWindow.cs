using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>A source player independent of the record monitor. FFmpeg seeks are
/// cancellable; media trims are interpreted as source-time, not timeline-time.</summary>
internal sealed class SourceRecordWindow : Window
{
    private readonly Func<EditorProject> _project;
    private readonly Action<MediaAsset, int, TimelineWorkflowEditing.Placement,
        TimelineWorkflowEditing.PlacementMode> _place;
    private readonly ComboBox _source = new();
    private readonly ComboBox _track = new();
    private readonly Slider _seek = new() { Minimum = 0, Maximum = 1 };
    private readonly Image _image = new() { Stretch = Stretch.Uniform };
    private readonly TextBlock _time = new();
    private readonly TextBlock _feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBox _sourceIn = new() { Watermark = "source in" };
    private readonly TextBox _sourceOut = new() { Watermark = "source out" };
    private readonly TextBox _recordIn = new() { Watermark = "record in" };
    private readonly TextBox _recordOut = new() { Watermark = "record out" };
    private readonly WriteableBitmap _frame;
    private CancellationTokenSource? _decode;
    private readonly System.Threading.SemaphoreSlim _decodeGate = new(1, 1);
    private bool _updating;
    private bool _closing;
    private string? _sequenceId;

    private static string Format(double t) => TimeSpan.FromSeconds(Math.Max(0,t))
        .ToString(@"hh\:mm\:ss\.fff", CultureInfo.InvariantCulture);

    private static double? Read(TextBox box)
    {
        if (string.IsNullOrWhiteSpace(box.Text)) return null;
        if (box.Text.Contains(':') &&
            TimeSpan.TryParse(box.Text.Replace(',', '.'),
                CultureInfo.InvariantCulture, out var span))
            return span.TotalSeconds;
        if (double.TryParse(box.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var n)) return n;
        return double.NaN; // Resolver displays a validation message.
    }

    internal SourceRecordWindow(Func<EditorProject> project,
        Action<MediaAsset, int, TimelineWorkflowEditing.Placement,
            TimelineWorkflowEditing.PlacementMode> place,
        MediaAsset? initial)
    {
        _project = project; _place = place;
        Title = "Source / Record — CrypticVideo";
        Width = 800; Height = 760; MinWidth = 600; MinHeight = 520;
        Background = Brush.Parse("#171B24");
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        _frame = new WriteableBitmap(
            new PixelSize(FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight),
            new Vector(96,96), PixelFormats.Bgra8888, AlphaFormat.Opaque);
        _image.Source = _frame;
        var root = new StackPanel { Spacing = 12, Margin = new Thickness(18) };
        root.Children.Add(new TextBlock
        {
            Text = "SOURCE / RECORD EDITING", FontSize = 19,
            FontWeight = FontWeight.Bold, Foreground = Brush.Parse("#E5EFFB")
        });
        root.Children.Add(new TextBlock
        {
            Text = "Mark three endpoints: Source In/Out and Record In/Out. " +
                "Clear the fourth field so its value can be derived exactly. " +
                "Source and record use their own time coordinates.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B5C6DC")
        });
        _source.SelectionChanged += (_, _) =>
        {
            if (_updating || _source.SelectedItem is not MediaAsset media) return;
            _seek.Minimum = 0;
            _seek.Maximum = Math.Max(.001, media.DurationSeconds - .001);
            _seek.Value = 0;
            _sourceIn.Text = Format(0);
            _sourceOut.Text = Format(Math.Min(5, media.DurationSeconds));
            _recordIn.Text = Format(_project().PlayheadSeconds);
            _recordOut.Text = "";
            RequestFrame();
        };
        _track.ItemTemplate = new FuncDataTemplate<TimelineTrack>((track, _) =>
            new TextBlock { Text = track is null ? "" :
                $"{track.Name}  ({track.Kind})" });
        _source.HorizontalAlignment = HorizontalAlignment.Stretch;
        root.Children.Add(_source);
        var imageHolder = new Border
        {
            Background = Brush.Parse("#080A0E"),
            CornerRadius = new CornerRadius(6),
            Height = 310, Child = _image
        };
        root.Children.Add(imageHolder);
        _seek.PropertyChanged += (_, e) =>
        {
            if (e.Property == Slider.ValueProperty && !_updating)
                RequestFrame();
        };
        root.Children.Add(_seek);
        _time.Foreground = Brush.Parse("#C7DDF5");
        root.Children.Add(_time);

        var markRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        void Mark(string label, Action action)
        {
            var b = new Button { Content = label };
            b.Click += (_, _) => action();
            markRow.Children.Add(b);
        }
        Mark("Set source In", () => _sourceIn.Text = Format(_seek.Value));
        Mark("Set source Out", () => _sourceOut.Text = Format(_seek.Value));
        Mark("Set record In", () =>
            _recordIn.Text = Format(_project().PlayheadSeconds));
        Mark("Set record Out", () =>
            _recordOut.Text = Format(_project().PlayheadSeconds));
        root.Children.Add(markRow);
        var markGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*,*"),
            ColumnSpacing = 8
        };
        void Field(string label, TextBox editor, int column)
        {
            var group = new StackPanel { Spacing = 3 };
            group.Children.Add(new TextBlock
            {
                Text = label, Foreground = Brush.Parse("#D1DFF0"), FontSize = 11
            });
            group.Children.Add(editor);
            Grid.SetColumn(group, column);
            markGrid.Children.Add(group);
        }
        Field("Source In", _sourceIn, 0);
        Field("Source Out", _sourceOut, 1);
        Field("Record In", _recordIn, 2);
        Field("Record Out", _recordOut, 3);
        root.Children.Add(markGrid);
        root.Children.Add(new TextBlock
        {
            Text = "Target video/audio track", FontSize = 11,
            Foreground = Brush.Parse("#D1DFF0")
        });
        root.Children.Add(_track);
        var tools = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9
        };
        void PlaceButton(string label, TimelineWorkflowEditing.PlacementMode mode)
        {
            var b = new Button { Content = label };
            b.Click += (_, _) => Commit(mode);
            tools.Children.Add(b);
        }
        PlaceButton("Insert (ripple)", TimelineWorkflowEditing.PlacementMode.Insert);
        PlaceButton("Overwrite", TimelineWorkflowEditing.PlacementMode.Overwrite);
        root.Children.Add(tools);
        _feedback.Foreground = Brush.Parse("#B0DDF4");
        root.Children.Add(_feedback);
        Content = new ScrollViewer { Content = root };
        Closing += (_, _) =>
        {
            _closing = true; _decode?.Cancel();
            _frame.Dispose();
        };
        Refresh(initial);
    }

    internal void Refresh(MediaAsset? preferred = null)
    {
        if (_closing) return;
        var project = _project();
        _updating = true;
        try
        {
            var id = preferred?.Id ?? (_source.SelectedItem as MediaAsset)?.Id;
            var sources = project.Media.Where(m =>
                (m.HasVideo || m.HasAudio) && !m.IsMissing).ToArray();
            _source.ItemsSource = sources;
            _source.SelectedItem = sources.FirstOrDefault(m => m.Id == id) ??
                sources.FirstOrDefault();
            var current = _track.SelectedItem as TimelineTrack;
            var tracks = project.Tracks.ToArray();
            _track.ItemsSource = tracks;
            _track.SelectedItem = tracks.FirstOrDefault(t => t.Id == current?.Id) ??
                tracks.FirstOrDefault(t => t.Kind == TimelineTrackKind.Video) ??
                tracks.FirstOrDefault();
            if (_sequenceId != project.ActiveSequenceId || preferred is not null)
            {
                _recordIn.Text = Format(project.PlayheadSeconds);
                _recordOut.Text = "";
                _sequenceId = project.ActiveSequenceId;
            }
            if (_source.SelectedItem is MediaAsset source)
            {
                _seek.Maximum = Math.Max(.001, source.DurationSeconds - .001);
                _sourceIn.Text = Format(0);
                _sourceOut.Text = Format(Math.Min(5, source.DurationSeconds));
            }
        }
        finally { _updating = false; }
        RequestFrame();
    }

    private void RequestFrame()
    {
        if (_closing) return;
        var media = _source.SelectedItem as MediaAsset;
        _time.Text = media is null ? "Select a source" :
            $"{media.Name}   {Format(_seek.Value)} / {Format(media.DurationSeconds)}";
        _decode?.Cancel();
        if (media is null || !media.HasVideo) return;
        var cancel = new CancellationTokenSource();
        _decode = cancel;
        _ = ShowFrameAsync(media.FilePath, _seek.Value, cancel.Token);
    }

    private async Task ShowFrameAsync(string path, double seconds, CancellationToken token)
    {
        try
        {
            await Task.Delay(65, token);
            await _decodeGate.WaitAsync(token);
            try
            {
                var pixels = await FfmpegMediaService.DecodeStillAsync(path,
                    seconds, token);
                token.ThrowIfCancellationRequested();
                if (_closing || pixels is null) return;
                using var locked = _frame.Lock();
                var rowWidth = FfmpegMediaService.PreviewWidth * 4;
                for (var y = 0; y < FfmpegMediaService.PreviewHeight; y++)
                    Marshal.Copy(pixels, y * rowWidth,
                        IntPtr.Add(locked.Address, y * locked.RowBytes), rowWidth);
                _image.InvalidateVisual();
            }
            finally { _decodeGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (!_closing) _feedback.Text = "Source preview: " + ex.Message;
        }
    }

    private void Commit(TimelineWorkflowEditing.PlacementMode mode)
    {
        if (_source.SelectedItem is not MediaAsset media ||
            _track.SelectedItem is not TimelineTrack track)
        {
            _feedback.Text = "Choose source media and target track."; return;
        }
        try
        {
            var current = _project();
            var index = current.Tracks.FindIndex(t => t.Id == track.Id);
            var placement = TimelineWorkflowEditing.ResolveThreePoint(
                Read(_sourceIn), Read(_sourceOut), Read(_recordIn), Read(_recordOut),
                media.DurationSeconds, current.FrameRate);
            _place(media, index, placement, mode);
            _recordIn.Text = Format(placement.RecordOut);
            _recordOut.Text = "";
            _feedback.Text = $"{mode} edit placed at {Format(placement.RecordIn)} " +
                $"for {placement.Duration:0.###} seconds.";
        }
        catch (Exception ex) { _feedback.Text = ex.Message; }
    }
}
