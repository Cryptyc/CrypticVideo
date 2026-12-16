using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Inspector;

// Isolated draft: moving or scrubbing never mutates the live timeline.
// Apply returns one immutable title to the existing inspector transaction.
internal sealed class MotionCompositionEditorWindow : Window
{
    private TitleGraphic _draft;
    private readonly SequenceSettings _settings;
    private readonly ListBox _layers;
    private readonly Image _image;
    private readonly Slider _time;
    private readonly TextBlock _status;
    private readonly GraphicOverlayService.CompositionPreviewCache _cache = new();
    private MotionCompositionLayer[] _plan;
    private Point? _dragStart;
    private MotionLayerOverride? _dragPlacement;
    private int _dragLayer;
    private double _dragWidth;
    private bool _closed;
    private CancellationTokenSource? _exactRequest;

    public MotionCompositionEditorWindow(TitleGraphic title, SequenceSettings settings, double time)
    {
        _draft = MotionCompositionService.Detach(title);
        _settings = settings;
        _plan = Plan(_draft);
        Title = "Motion graphics composition";
        Width = 960; Height = 660; MinWidth = 620; MinHeight = 430;
        var root = new Grid { Margin = new Thickness(12), ColumnDefinitions = new ColumnDefinitions("200,*"),
            RowDefinitions = new RowDefinitions("*,Auto,Auto"), ColumnSpacing = 10, RowSpacing = 8 };
        _layers = new ListBox { ItemsSource = _plan.Select(l => l.Name).ToArray(), SelectedIndex = _plan.Length - 1 };
        root.Children.Add(_layers);
        _image = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch };
        var monitor = new Border { Child = _image, Background = Brush.Parse("#202734"), ClipToBounds = true };
        Grid.SetColumn(monitor, 1); root.Children.Add(monitor);
        _time = new Slider { Minimum = 0, Maximum = title.Composition!.SourceDuration,
            Value = Math.Clamp(time, 0, title.Composition.SourceDuration) };
        Grid.SetRow(_time, 1); Grid.SetColumn(_time, 1); root.Children.Add(_time);
        var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var apply = new Button { Content = "Apply composition" };
        var cancel = new Button { Content = "Cancel" };
        var reset = new Button { Content = "Reset selected position" };
        var inspect = new Button { Content = "Full-resolution frame" };
        controls.Children.Add(apply); controls.Children.Add(cancel); controls.Children.Add(reset);
        controls.Children.Add(inspect);
        _status = new TextBlock { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        controls.Children.Add(_status);
        Grid.SetRow(controls, 2); Grid.SetColumnSpan(controls, 2); root.Children.Add(controls);
        Content = root;
        _time.ValueChanged += (_, _) => Draw();
        _layers.SelectionChanged += (_, _) => UpdateStatus();
        reset.Click += (_, _) =>
        {
            if (_layers.SelectedIndex < 0) return;
            var p = _plan[_layers.SelectedIndex].Placement;
            Move(_layers.SelectedIndex, p, -p.X, -p.Y);
        };
        inspect.Click += async (_, _) => await InspectAsync(inspect);
        apply.Click += (_, _) => Close(MotionCompositionService.Detach(_draft));
        cancel.Click += (_, _) => Close(null);
        _image.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(_image).Properties.IsLeftButtonPressed || _layers.SelectedIndex < 0) return;
            _dragLayer = _layers.SelectedIndex;
            _dragPlacement = _plan[_dragLayer].Placement;
            _dragStart = e.GetPosition(_image);
            _dragWidth = Math.Min(_image.Bounds.Width, _image.Bounds.Height * _settings.AspectRatio);
            if (_dragWidth <= 1) { _dragStart = null; return; }
            e.Pointer.Capture(_image); e.Handled = true;
        };
        _image.PointerMoved += (_, e) =>
        {
            if (_dragStart is not Point start || _dragPlacement is not { } placement) return;
            var now = e.GetPosition(_image);
            var reference = _settings.FitWithin(FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
            Move(_dragLayer, placement, (now.X - start.X) * reference.Width / _dragWidth,
                (now.Y - start.Y) * reference.Width / _dragWidth);
            e.Handled = true;
        };
        _image.PointerReleased += (_, e) => { _dragStart = null; e.Pointer.Capture(null); };
        _image.PointerCaptureLost += (_, _) => _dragStart = null;
        Closed += (_, _) =>
        {
            _closed = true; _exactRequest?.Cancel(); _cache.Dispose(); (_image.Source as Bitmap)?.Dispose(); _image.Source = null;
        };
        Draw();
    }

    private MotionCompositionLayer[] Plan(TitleGraphic graphic)
    {
        var c = graphic.Composition!;
        return MotionCompositionService.Plan(graphic with { Composition = null }, c.Settings,
            c.SourceDuration, _settings.FrameRate.Value, c.ExitDuration);
    }

    private void Move(int index, MotionLayerOverride original, double dx, double dy)
    {
        // Shift the entire authored lane as well as its baseline, rather than
        // silently leaving animated layers at their previous key positions.
        double Bound(ClipKeyframeProperty property, double value) => ClipKeyframeMath.ClampValue(property, value);
        var next = original with
        {
            Index = index,
            X = Bound(ClipKeyframeProperty.PositionX, original.X + dx),
            Y = Bound(ClipKeyframeProperty.PositionY, original.Y + dy),
            Keys = original.Keys?.Select(k => k.Property switch
            {
                ClipKeyframeProperty.PositionX => k with { Value = Bound(k.Property, k.Value + dx) },
                ClipKeyframeProperty.PositionY => k with { Value = Bound(k.Property, k.Value + dy) },
                _ => k
            }).ToArray()
        };
        var c = _draft.Composition!;
        var values = (c.Settings.Overrides ?? Array.Empty<MotionLayerOverride>())
            .Where(o => o.Index != index).Append(next).OrderBy(o => o.Index).ToArray();
        var draft = _draft with { Composition = c with { Settings = c.Settings with { Overrides = values } } };
        try { var plan = Plan(draft); _draft = draft; _plan = plan; Draw(); }
        catch (InvalidDataException ex) { _status.Text = ex.Message; }
    }

    private void Draw()
    {
        if (_closed) return;
        _exactRequest?.Cancel();
        try
        {
            using var bytes = new MemoryStream(GraphicOverlayService.RenderCompositionThumbnail(_plan,
                Math.Min(_time.Value, _draft.Composition!.SourceDuration - 1e-6), _settings, _cache));
            var previous = _image.Source as Bitmap;
            _image.Source = new Bitmap(bytes);
            previous?.Dispose();
            UpdateStatus();
        }
        catch (Exception ex) { _status.Text = ex.Message; }
    }

    private async Task InspectAsync(Button button)
    {
        if (_closed) return;
        _exactRequest?.Cancel();
        using var request = new CancellationTokenSource();
        _exactRequest = request;
        button.IsEnabled = false;
        _status.Text = "Rendering exact composition frame…";
        try
        {
            var png = await MotionFullResolutionPreview.RenderAsync(_draft, _settings, _time.Value, request.Token);
            if (_closed || request.IsCancellationRequested || !ReferenceEquals(_exactRequest, request)) return;
            using var bytes = new MemoryStream(png);
            var bitmap = new Bitmap(bytes);
            var old = _image.Source as Bitmap;
            _image.Source = bitmap;
            old?.Dispose();
            _status.Text = $"Exact {_settings.Width}×{_settings.Height} composition frame · scrub to resume";
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (!_closed && ReferenceEquals(_exactRequest, request) && !request.IsCancellationRequested)
                _status.Text = ex.Message;
        }
        finally
        {
            if (ReferenceEquals(_exactRequest, request)) _exactRequest = null;
            if (!_closed) button.IsEnabled = true;
        }
    }

    private void UpdateStatus()
    {
        if (_layers.SelectedIndex < 0 || _layers.SelectedIndex >= _plan.Length) return;
        var layer = _plan[_layers.SelectedIndex];
        _status.Text = $"{layer.Name} · X {layer.Placement.X:0.0}, Y {layer.Placement.Y:0.0} · {_time.Value:0.00}s · drag to move";
    }
}
