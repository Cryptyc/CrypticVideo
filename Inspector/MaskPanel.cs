using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Inspector;

/// <summary>
/// The inspector's MASKS &amp; MOTION TRACKING section: rectangle, ellipse and
/// roto polygon masks with their settings, polygon vertices and shape keys,
/// motion tracking, and attaching tracked motion to a higher clip. The
/// viewer overlay, the tracking job and the shared <see cref="MaskSelection"/>
/// belong to the editor. Shown for every clip that is not audio.
/// </summary>
internal sealed class MaskPanel : UserControl
{
    private readonly IClipEditHost _host;
    private readonly StackPanel _settings;
    private readonly ComboBox _picker, _targetPicker;
    private readonly Button _trackForward, _trackBackward, _cancelTrack;
    private string[] _targetIds = Array.Empty<string>();
    // Set while the controls are being filled: picker changes then are not user choices.
    private bool _syncing;
    private readonly TextBlock _modelStatus;
    private readonly Button _configureModel,_forgetModel,_isolateSubject,_rotoscopeSubject,_denseSubject;

    private MaskSelection Selection => _host.MaskSelection;

    public MaskPanel(IClipEditHost host)
    {
        _host = host;
        var root = new StackPanel { Spacing = 8 };
        root.Children.Add(InspectorUi.SectionTitle("MASKS & MOTION TRACKING"));
        root.Children.Add(new TextBlock
        {
            Text = "Reveal selected regions, or limit colour/stacked effects to a subject. " +
                   "Drag the outline in the monitor, or its square handle to resize.",
            Foreground = Brush.Parse("#B9CDE4"), FontSize = 10,
            TextWrapping = TextWrapping.Wrap
        });
        var addRow = new WrapPanel
        {
            Orientation = Orientation.Horizontal
        };
        var rectangle = new Button { Content = "+ Rectangle" };
        rectangle.Click += (_, _) => AddMask(ClipMaskShape.Rectangle);
        var ellipse = new Button { Content = "+ Ellipse" };
        ellipse.Click += (_, _) => AddMask(ClipMaskShape.Ellipse);
        var polygon = new Button { Content = "+ Roto Polygon" };
        polygon.Click += (_, _) => AddMask(ClipMaskShape.Polygon);
        var quad = new Button { Content = "+ Planar quad" };
        quad.Click += (_,_) => AddMask(ClipMaskShape.Polygon,quad:true);
        var addCornerPinButton=new Button {Content="+ Corner pin"};
        addCornerPinButton.Click+=(_,_)=>AddCornerPin();
        var remove = new Button { Content = "Remove" };
        remove.Click += (_, _) => Mutate(_ => null);
        foreach (var control in new[] { rectangle, ellipse, polygon, quad, addCornerPinButton, remove })
        {
            control.Margin = new Thickness(0, 0, 5, 5);
            addRow.Children.Add(control);
        }
        root.Children.Add(addRow);
        _modelStatus=new TextBlock {FontSize=10,TextWrapping=TextWrapping.Wrap,
            Foreground=Brush.Parse("#B9CDE4")};
        root.Children.Add(_modelStatus);
        var modelRow=new WrapPanel {Orientation=Orientation.Horizontal};
        _configureModel=new Button {Content="Choose / validate model…"};
        _configureModel.Click+=async (_,_)=>await _host.ConfigureSubjectModelAsync();
        _forgetModel=new Button {Content="Forget model"};
        _forgetModel.Click+=(_,_)=>{
            if(_host.IsTrackingMask)return;
            try
            {
                SubjectModelPreferences.Save(null);
                SubjectModelCache.Clear();
                _host.SetStatus("Local AI model selection cleared.");
                Sync(_host.SelectedClip);
            }
            catch(Exception ex){_host.SetStatus("Cannot clear model: "+ex.Message);}
        };
        modelRow.Children.Add(_configureModel);modelRow.Children.Add(_forgetModel);
        root.Children.Add(modelRow);
        _isolateSubject=new Button {Content="AI isolate subject (local ONNX)"};
        _isolateSubject.Click+=async (_,_)=>await _host.IsolateSubjectAsync();
        root.Children.Add(_isolateSubject);
        _rotoscopeSubject=new Button {Content="AI polygon roto (up to 120 s)"};
        _rotoscopeSubject.Click+=async (_,_)=>await _host.RotoscopeSubjectAsync();
        root.Children.Add(_rotoscopeSubject);
        _denseSubject=new Button {Content="AI soft alpha matte"};
        _denseSubject.Click+=async (_,_)=>await _host.DenseSubjectAsync();
        root.Children.Add(_denseSubject);
        _picker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        _picker.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            var clip = _host.SelectedClip;
            if (clip is null) return;
            var index = _picker.SelectedIndex;
            Selection.MaskId = index >= 0 && index < clip.Masks.Count
                ? clip.Masks[index].Id : null;
            Sync(clip);
        };
        root.Children.Add(_picker);
        _settings = new StackPanel { Spacing = 5 };
        root.Children.Add(_settings);
        var trackRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6
        };
        _trackBackward = new Button { Content = "◀ Track" };
        _trackForward = new Button { Content = "Track ▶" };
        _cancelTrack = new Button { Content = "Cancel", IsVisible = false };
        _trackBackward.Click += async (_, _) => await _host.TrackMaskAsync(backwards: true);
        _trackForward.Click += async (_, _) => await _host.TrackMaskAsync(backwards: false);
        _cancelTrack.Click += (_, _) => _host.CancelMaskTracking();
        trackRow.Children.Add(_trackBackward);
        trackRow.Children.Add(_trackForward);
        trackRow.Children.Add(_cancelTrack);
        root.Children.Add(trackRow);
        root.Children.Add(new TextBlock
        {
            Text = "ATTACH TRACKING TO A TITLE OR OVERLAY",
            Foreground = Brush.Parse("#E0EAFE"), FontSize = 10,
            FontWeight = FontWeight.SemiBold
        });
        _targetPicker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        _targetPicker.SelectionChanged += (_, _) =>
        {
            if (_syncing) return;
            var index = _targetPicker.SelectedIndex;
            Selection.MotionTargetId = index >= 0 && index < _targetIds.Length
                ? _targetIds[index] : null;
        };
        root.Children.Add(_targetPicker);
        var attach = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6
        };
        var follow = new Button { Content = "Follow movement" };
        var pin = new Button { Content = "Pin to subject" };
        follow.Click += (_, _) => AttachMotion(pinToSubject: false);
        pin.Click += (_, _) => AttachMotion(pinToSubject: true);
        attach.Children.Add(follow);
        attach.Children.Add(pin);
        root.Children.Add(attach);
        var corner = new Button { Content="Corner pin to tracked quad" };
        corner.Click += (_,_) => AttachCornerPin();
        root.Children.Add(corner);
        root.Children.Add(new TextBlock
        {
            Text = "Choose an overlapping clip on a higher video track. Follow movement " +
                   "keeps its initial placement; Pin to subject centres it on the tracked object. " +
                   "Both replace that clip's Position X/Y animation and support undo.",
            FontSize = 10, Foreground = Brush.Parse("#ADC5E2"),
            TextWrapping = TextWrapping.Wrap
        });
        root.Children.Add(new TextBlock
        {
            Text = "Tracking follows image texture for up to 20 seconds per pass, " +
                   "in either direction from the playhead. Inspect the result and " +
                   "repeat from a new position if needed. Edits are undoable.",
            FontSize = 10, Foreground = Brush.Parse("#A9BDD6"),
            TextWrapping = TextWrapping.Wrap
        });
        Content = root;
    }

    private double ClipTime(TimelineClip clip) => EffectSlider.ClipTime(_host.Project, clip);

    /// <summary>
    /// Show the clip's masks and the active mask's settings. The settings
    /// are rebuilt each time because they depend on the mask's shape.
    /// </summary>
    public void Sync(TimelineClip? clip)
    {
        var project = _host.Project;
        var applicable = clip is { IsAudio: false };
        IsVisible = applicable;
        if (!applicable)
        {
            _host.RefreshMaskOverlay();
            return;
        }
        _syncing = true;
        try
        {
            if (!clip!.Masks.Any(mask => mask.Id == Selection.MaskId))
                Selection.MaskId = clip.Masks.FirstOrDefault()?.Id;
            var chosen = Selection.MaskOf(clip);
            var model=SubjectModelPreferences.Load();
            _modelStatus.Text=model is null?"No trusted local AI model configured.":
                "Local model: "+System.IO.Path.GetFileName(model.Path)+
                (System.IO.File.Exists(model.Path)?" (validated selection; checked before use)":" (missing — choose again)");
            _configureModel.IsEnabled=!_host.IsTrackingMask;
            _forgetModel.IsEnabled=!_host.IsTrackingMask && model is not null;
            _isolateSubject.IsEnabled=!_host.IsTrackingMask && !project.LockedTracks[clip.TrackIndex] &&
                !clip.IsAdjustmentLayer && clip.Title is null && string.IsNullOrEmpty(clip.SourceSequenceId) &&
                !clip.TimeRemap.Enabled && !clip.Stabilization.Enabled && clip.Masks.Count<ClipMask.MaxPerClip &&
                project.Media.Any(a=>a.Id==clip.MediaId && a.HasVideo);
            _rotoscopeSubject.IsEnabled=_isolateSubject.IsEnabled && clip.Duration<=SubjectRotoscopeService.MaxSeconds &&
                project.Media.Any(a=>a.Id==clip.MediaId && a.HasVideo && !a.IsStillImage);
            _denseSubject.IsEnabled=_isolateSubject.IsEnabled && clip.Duration<=SubjectRotoscopeService.MaxSeconds;
            var editable = !project.LockedTracks[clip.TrackIndex] && !_host.IsTrackingMask;
            _picker.ItemsSource = clip.Masks.Select(mask =>
                $"{mask.Name} · {mask.Shape}" + (mask.Enabled ? "" : " · Off")).ToArray();
            _picker.SelectedIndex = clip.Masks.FindIndex(mask => mask.Id == Selection.MaskId);
            _picker.IsEnabled = clip.Masks.Count > 0;
            _settings.Children.Clear();
            if (chosen is null)
            {
                _settings.Children.Add(new TextBlock
                {
                    Text = "Add a shape to start masking this clip.",
                    Foreground = Brush.Parse("#BBD0EB"), FontSize = 11
                });
            }
            else
            {
                AddSettings(clip, chosen, editable);
            }
            var canTrack = chosen is not null && chosen.DenseMatte is null && chosen.Application != MaskApplication.CornerPin && editable &&
                !clip.TimeRemap.Enabled && !clip.Stabilization.Enabled &&
                clip.Title is null && string.IsNullOrEmpty(clip.SourceSequenceId) &&
                project.Media.Any(a => a.Id == clip.MediaId && !a.IsStillImage && a.HasVideo);
            SyncTargets(clip, chosen, editable);
            _trackForward.IsEnabled = canTrack;
            _trackBackward.IsEnabled = canTrack;
            _cancelTrack.IsVisible = _host.IsTrackingMask;
            _host.RefreshMaskOverlay();
        }
        finally { _syncing = false; }
    }

    private void AddSettings(TimelineClip clip, ClipMask chosen, bool editable)
    {
        if(chosen.Application==MaskApplication.CornerPin)
        {
            var enable=new CheckBox { Content="Enable corner pin",IsChecked=chosen.Enabled,IsEnabled=editable };
            enable.IsCheckedChanged += (_,_) => Mutate(m=>m with { Enabled=enable.IsChecked==true });
            _settings.Children.Add(enable);
            var pinTime=ClipTime(clip);
            var canEdit=editable && CornerPinFilter.NeutralTarget(clip);
            _settings.Children.Add(new TextBlock {
                Text=canEdit?"Drag the four square monitor handles (TL, TR, BR, BL), or adjust the selected corner. Edits key the current playhead.":"Set Stretch fit and neutral position, zoom and rotation before editing the pin.",
                TextWrapping=TextWrapping.Wrap,FontSize=11 });
            Selection.Vertex=Math.Clamp(Selection.Vertex,0,3);
            var corners=new ComboBox {ItemsSource=new[]{"Top left","Top right","Bottom right","Bottom left"},
                SelectedIndex=Selection.Vertex,IsEnabled=canEdit,HorizontalAlignment=HorizontalAlignment.Stretch};
            corners.SelectionChanged+=(_,_)=>{
                if(_syncing || corners.SelectedIndex<0)return;
                Selection.Vertex=corners.SelectedIndex;
                Sync(_host.SelectedClip);
            };
            _settings.Children.Add(corners);
            var index=Selection.Vertex;
            var point=chosen.UntrackedVerticesAt(pinTime)[index];
            AddSlider(chosen.Id,"Corner X",0,1,point.X,(m,v)=>
                CornerPinFilter.EditCorner(m,pinTime,index,v,m.UntrackedVerticesAt(pinTime)[index].Y,clip.Duration),canEdit,
                m => m.UntrackedVerticesAt(pinTime)[index].X);
            AddSlider(chosen.Id,"Corner Y",0,1,point.Y,(m,v)=>
                CornerPinFilter.EditCorner(m,pinTime,index,m.UntrackedVerticesAt(pinTime)[index].X,v,clip.Duration),canEdit,
                m => m.UntrackedVerticesAt(pinTime)[index].Y);
            var buttons=new WrapPanel {Orientation=Orientation.Horizontal};
            var set=new Button {Content="+ Key",IsEnabled=canEdit};
            set.Click+=(_,_)=>Mutate(m=>CornerPinFilter.SetKey(m,pinTime,clip.Duration));
            var reset=new Button {Content="Reset pose",IsEnabled=canEdit};
            reset.Click+=(_,_)=>Mutate(m=>CornerPinFilter.ResetPose(m,pinTime,clip.Duration));
            var removeKey=new Button {Content="Remove key",IsEnabled=canEdit &&
                (chosen.PolygonKeys?.Any(k=>Math.Abs(k.Time-pinTime)<.0005)??false)};
            removeKey.Click+=(_,_)=>Mutate(m=>CornerPinFilter.RemoveKey(m,pinTime,clip.Duration));
            buttons.Children.Add(set);buttons.Children.Add(reset);buttons.Children.Add(removeKey);
            _settings.Children.Add(buttons);
            var keys=chosen.PolygonKeys??Array.Empty<MaskPolygonKey>();
            _settings.Children.Add(new TextBlock {Text=$"{keys.Count(k=>!k.Generated)} manual · {keys.Count(k=>k.Generated)} baked keys",FontSize=11});
            var navigation=new WrapPanel {Orientation=Orientation.Horizontal};
            var previous=keys.LastOrDefault(k=>k.Time<pinTime-.0005);
            var next=keys.FirstOrDefault(k=>k.Time>pinTime+.0005);
            var prevButton=new Button {Content="◀ Key",IsEnabled=previous is not null};
            prevButton.Click+=(_,_)=>{if(previous is not null)_host.SeekTo(clip.Start+previous.Time);};
            var nextButton=new Button {Content="Key ▶",IsEnabled=next is not null};
            nextButton.Click+=(_,_)=>{if(next is not null)_host.SeekTo(clip.Start+next.Time);};
            navigation.Children.Add(prevButton);navigation.Children.Add(nextButton);
            _settings.Children.Add(navigation);
            return;
        }
        AddTrackingReport(clip,chosen);
        var id = chosen.Id;
        var time = ClipTime(clip);
        var centre = chosen.CenterAt(time);
        var flags = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9
        };
        var enabled = new CheckBox
        {
            Content = "Enabled", IsChecked = chosen.Enabled, IsEnabled = editable
        };
        enabled.IsCheckedChanged += (_, _) =>
            Mutate(m => m with { Enabled = enabled.IsChecked == true });
        var inverted = new CheckBox
        {
            Content = "Invert", IsChecked = chosen.Inverted, IsEnabled = editable
        };
        inverted.IsCheckedChanged += (_, _) =>
            Mutate(m => m with { Inverted = inverted.IsChecked == true });
        flags.Children.Add(enabled);
        flags.Children.Add(inverted);
        _settings.Children.Add(flags);
        var application = new ComboBox
        {
            ItemsSource = new[] { "Mask clip visibility", "Mask colour / stacked effects" },
            SelectedIndex = (int)chosen.Application,
            IsEnabled = editable,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        application.SelectionChanged += (_, _) =>
        {
            if (_syncing || application.SelectedIndex < 0) return;
            Mutate(mask => mask with
            {
                Application = (MaskApplication)application.SelectedIndex
            });
        };
        _settings.Children.Add(application);
        var combine = new ComboBox
        {
            ItemsSource = new[] { "Add (union)", "Subtract", "Intersect" },
            SelectedIndex = (int)chosen.CombineMode,
            IsEnabled = editable, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        combine.SelectionChanged += (_, _) =>
        {
            if (!_syncing && combine.SelectedIndex >= 0)
                Mutate(mask => mask with { CombineMode = (MaskCombineMode)combine.SelectedIndex });
        };
        _settings.Children.Add(combine);
        var order = new StackPanel { Orientation=Orientation.Horizontal, Spacing=5 };
        var up = new Button { Content="Move earlier", IsEnabled=editable && clip.Masks.IndexOf(chosen)>0 };
        var down = new Button { Content="Move later", IsEnabled=editable && clip.Masks.IndexOf(chosen)<clip.Masks.Count-1 };
        up.Click += (_,_) => MoveMask(-1);
        down.Click += (_,_) => MoveMask(1);
        order.Children.Add(up); order.Children.Add(down); _settings.Children.Add(order);
        if(chosen.DenseMatte is { } matte)
        {
            _settings.Children.Add(new TextBlock {
                Text=$"{DenseSubjectCodec.Count(matte)} soft-alpha samples · 320 × 320 · native GPU with software fallback. "+
                    "Use another polygon mask to refine coverage. Reanalyse to replace the AI matte.",
                TextWrapping=TextWrapping.Wrap,FontSize=11 });
            return;
        }
        if (chosen.Shape == ClipMaskShape.Polygon)
            AddPolygonSettings(clip, chosen, time, editable);
        else
        {
            AddSlider(id, "Centre X", 0, 1, centre.X,
                (m, v) => m.PlaceAt(time, v, m.CenterAt(time).Y), editable, m => m.CenterAt(time).X);
            AddSlider(id, "Centre Y", 0, 1, centre.Y,
                (m, v) => m.PlaceAt(time, m.CenterAt(time).X, v), editable, m => m.CenterAt(time).Y);
            AddSlider(id, "Width", .02, 1.5, chosen.Width,
                (m, v) => m with { Width = v }, editable, m => m.Width);
            AddSlider(id, "Height", .02, 1.5, chosen.Height,
                (m, v) => m with { Height = v }, editable, m => m.Height);
        }
        AddSlider(id, "Feather", 0, .25, chosen.Feather,
            (m, v) => m with { Feather = v }, editable, m => m.Feather);
        AddSlider(id, "Motion blur shutter (seconds)",0,.1,chosen.MotionBlurSeconds,
            (m,v)=>m with { MotionBlurSeconds=v },editable, m => m.MotionBlurSeconds);
        var shutterSamples=new ComboBox { ItemsSource=new[]{"3 shutter samples","5 shutter samples","7 shutter samples"},
            SelectedIndex=(chosen.MotionBlurSamples-3)/2,IsEnabled=editable,
            HorizontalAlignment=HorizontalAlignment.Stretch };
        shutterSamples.SelectionChanged+=(_,_)=>{
            if(!_syncing && shutterSamples.SelectedIndex>=0)
                Mutate(m=>m with { MotionBlurSamples=3+2*shutterSamples.SelectedIndex });
        };
        _settings.Children.Add(shutterSamples);
        var trackingSampling=new ComboBox {
            ItemsSource=new[]{"Track every sequence frame","Fast tracking (~8 samples/s)"},
            SelectedIndex=(int)chosen.TrackingSampling,IsEnabled=editable,
            HorizontalAlignment=HorizontalAlignment.Stretch };
        trackingSampling.SelectionChanged+=(_,_)=>{
            if(!_syncing && trackingSampling.SelectedIndex>=0)
                Mutate(m=>m with { TrackingSampling=(MaskTrackingSampling)trackingSampling.SelectedIndex });
        };
        _settings.Children.Add(trackingSampling);
        if(chosen.Shape==ClipMaskShape.Polygon)
        {
            var featherMode=new ComboBox { ItemsSource=new[]{"Smooth per-edge feather","Legacy combined alpha blur (software)"},
                SelectedIndex=(int)chosen.FeatherMode,IsEnabled=editable,
                HorizontalAlignment=HorizontalAlignment.Stretch };
            featherMode.SelectionChanged+=(_,_)=>{
                if(!_syncing && featherMode.SelectedIndex>=0)
                    Mutate(m=>m with { FeatherMode=(MaskFeatherMode)featherMode.SelectedIndex });
            };
            _settings.Children.Add(featherMode);
        }
        if (chosen.Track is { Count: > 0 } track)
        {
            var clear = new Button
            {
                Content = $"Clear tracking ({track.Count} keys)",
                IsEnabled = editable
            };
            clear.Click += (_, _) => Mutate(mask =>
            {
                var location = mask.CenterAt(ClipTime(clip));
                return mask with { CenterX = location.X, CenterY = location.Y, Track = null };
            });
            _settings.Children.Add(clear);
        }
    }

    private void AddTrackingReport(TimelineClip clip,ClipMask mask)
    {
        var report=MaskTrackingReports.Get(mask,_host.Project);
        if(report is null)return;
        var summary=new TextBlock {
            Text=$"Last tracking pass · {report.MeanConfidence:P0} mean fit quality\n"+
                $"{report.MeasuredCount}/{report.RequestedSamples} measured samples · {report.LostCount} lost/unanalysed\n"+
                $"{report.RequestedStart:0.00}–{report.RequestedEnd:0.00}s · {report.StopReason}",
            TextWrapping=TextWrapping.Wrap,FontSize=11,Foreground=Brush.Parse("#BBD0EB") };
        _settings.Children.Add(summary);
        var quality=report.At(ClipTime(clip));
        if(quality is not null)
            _settings.Children.Add(new TextBlock {
                Text=$"At playhead: {quality.State} · {quality.Confidence:P0} · "+
                    $"{quality.Inliers}/{quality.Visible} visible features",
                FontSize=11,TextWrapping=TextWrapping.Wrap,
                Foreground=Brush.Parse(quality.State==MaskMotionTracker.TrackingState.Lost?"#FF9D91":
                    quality.State==MaskMotionTracker.TrackingState.LowConfidence?"#FFD18A":"#BBD0EB") });
        // Coalesce adjacent uncertain samples. Keep the inspector bounded
        // even on a noisy 512-sample pass. Include unexamined tails.
        var intervals=new List<(double Start,double End,MaskMotionTracker.TrackingState State)>();
        void Add(double time,MaskMotionTracker.TrackingState state,bool consecutive)
        {
            if(consecutive && intervals.Count>0 && intervals[^1].State==state)
            {
                var last=intervals[^1];intervals[^1]=(last.Start,time,state);
            }
            else intervals.Add((time,time,state));
        }
        var ordered=report.Samples.OrderBy(s=>s.Time).ToArray();
        if(ordered.Length>0 && report.RequestedStart<ordered[0].Time-1e-6)
            intervals.Add((report.RequestedStart,Math.Max(report.RequestedStart,ordered[0].Time-report.SampleSpacing),
                MaskMotionTracker.TrackingState.Lost));
        var adjacent=false;
        foreach(var sample in ordered)
        {
            if(sample.State==MaskMotionTracker.TrackingState.Reliable){adjacent=false;continue;}
            Add(sample.Time,sample.State,adjacent);adjacent=true;
        }
        if(ordered.Length>0 && report.RequestedEnd>ordered[^1].Time+1e-6)
            intervals.Add((Math.Min(report.RequestedEnd,ordered[^1].Time+report.SampleSpacing),report.RequestedEnd,
                MaskMotionTracker.TrackingState.Lost));
        foreach(var interval in intervals.Take(8))
        {
            var seek=new Button { Content=$"{interval.State}: {interval.Start:0.00}–{interval.End:0.00}s  ↗",
                HorizontalAlignment=HorizontalAlignment.Stretch };
            seek.Click+=(_,_)=>_host.SeekTo(clip.Start+interval.Start);
            _settings.Children.Add(seek);
        }
        if(intervals.Count>8)_settings.Children.Add(new TextBlock {
            Text=$"{intervals.Count-8} more intervals · use Next tracking warning",FontSize=10 });
        if(intervals.Count>0)
        {
            var next=new Button {Content="Next tracking warning"};
            next.Click+=(_,_)=>{
                var time=ClipTime(clip);
                var warning=intervals.FindIndex(i=>i.Start>time+.001);
                _host.SeekTo(clip.Start+intervals[warning<0?0:warning].Start);
            };
            _settings.Children.Add(next);
        }
        _settings.Children.Add(new TextBlock {
            Text="Fit quality is diagnostic, not a probability. Lost ranges may hold or interpolate existing geometry. Review them manually.",
            FontSize=10,TextWrapping=TextWrapping.Wrap,Foreground=Brush.Parse("#BBD0EB") });
    }

    private void AddPolygonSettings(TimelineClip clip, ClipMask chosen, double time, bool editable)
    {
        var mode = new ComboBox
        {
            ItemsSource = new[] { "Translation tracking", "Rotation + scale tracking (roto keys)",
                "Planar perspective tracking (roto keys)" },
            SelectedIndex = (int)chosen.TrackingMode, IsEnabled=editable,
            HorizontalAlignment=HorizontalAlignment.Stretch
        };
        mode.SelectionChanged += (_,_) =>
        {
            if (!_syncing && mode.SelectedIndex>=0)
                Mutate(m => m with { TrackingMode=(MaskTrackingMode)mode.SelectedIndex });
        };
        _settings.Children.Add(mode);
        var vertices = chosen.VerticesAt(time);
        Selection.Vertex = Math.Clamp(Selection.Vertex, 0, Math.Max(0, vertices.Count - 1));
        _settings.Children.Add(new TextBlock
        {
            Text = "Drag the polygon's circular handles in the monitor " +
                "to edit the contour at the playhead. Vertex positions " +
                "interpolate between shape keys; motion tracking can " +
                "translate the entire contour. Alt-drag an anchor for its incoming tangent, " +
                "Shift-drag for its outgoing tangent, or drag existing tangent handles.",
            FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B7C9E3")
        });
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5
        };
        var vertex = new TextBlock
        {
            Text = $"Vertex {Selection.Vertex + 1} / {vertices.Count} · {chosen.RingCount} contour(s)",
            VerticalAlignment = VerticalAlignment.Center,
            FontSize = 11
        };
        var prev = new Button { Content = "◀", IsEnabled = vertices.Count > 0 };
        var next = new Button { Content = "▶", IsEnabled = vertices.Count > 0 };
        prev.Click += (_, _) =>
        {
            Selection.Vertex = (Selection.Vertex + vertices.Count - 1) % vertices.Count;
            Sync(_host.SelectedClip);
        };
        next.Click += (_, _) =>
        {
            Selection.Vertex = (Selection.Vertex + 1) % vertices.Count;
            Sync(_host.SelectedClip);
        };
        row.Children.Add(vertex);
        row.Children.Add(prev);
        row.Children.Add(next);
        _settings.Children.Add(row);
        if (vertices.Count > 0)
        {
            var index = Selection.Vertex;
            var v = chosen.UntrackedVerticesAt(time)[index];
            void Handle(string label, double value, Func<MaskVertex,double,MaskVertex> change, Func<MaskVertex,double> read) =>
                AddSlider(chosen.Id,label,-.5,.5,Math.Clamp(value,-.5,.5),
                    (m,n) => m.EditVertexAt(time,index,p => change(p,n)),editable,
                    m => read(m.UntrackedVerticesAt(time)[index]));
            Handle("Incoming tangent X",v.InX,(p,n)=>p with { InX=n }, p => p.InX);
            Handle("Incoming tangent Y",v.InY,(p,n)=>p with { InY=n }, p => p.InY);
            Handle("Outgoing tangent X",v.OutX,(p,n)=>p with { OutX=n }, p => p.OutX);
            Handle("Outgoing tangent Y",v.OutY,(p,n)=>p with { OutY=n }, p => p.OutY);
            var reset = new Button { Content = "Reset tangents", IsEnabled = editable };
            reset.Click += (_,_) => Mutate(m => m.EditVertexAt(time,index,p =>
                p with { InX=0, InY=0, OutX=0, OutY=0 }));
            _settings.Children.Add(reset);
            AddSlider(chosen.Id,"Outgoing edge feather",0,.25,v.EdgeFeather ?? chosen.Feather,
                (m,n) => m.EditVertexAt(time,index,p => p with { EdgeFeather=n }),editable,
                m => m.UntrackedVerticesAt(time)[index].EdgeFeather ?? m.Feather);
            var inherit = new Button { Content = "Use mask feather", IsEnabled=editable };
            inherit.Click += (_,_) => Mutate(m => m.EditVertexAt(time,index,p => p with { EdgeFeather=null }));
            _settings.Children.Add(inherit);
        }
        var edit = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6
        };
        var insert = new Button
        {
            Content = "+ Vertex",
            IsEnabled = editable && vertices.Count < ClipMask.MaxPolygonVertices
        };
        insert.Click += (_, _) => Mutate(m => m.InsertPolygonVertex(Selection.Vertex));
        var delete = new Button
        {
            Content = "− Vertex",
            IsEnabled = editable && chosen.RingSizeAt(Selection.Vertex)>3
        };
        delete.Click += (_, _) => Mutate(m => m.RemovePolygonVertex(Selection.Vertex));
        edit.Children.Add(insert);
        edit.Children.Add(delete);
        _settings.Children.Add(edit);

        var shapeKeys = chosen.PolygonKeys ?? Array.Empty<MaskPolygonKey>();
        _settings.Children.Add(new TextBlock
        {
            Text = $"Manual keys: {shapeKeys.Count(k=>!k.Generated)} / {ClipMask.MaxPolygonKeys} · " +
                $"Tracking keys: {shapeKeys.Count(k=>k.Generated)} / {ClipMask.MaxGeneratedPolygonKeys}",
            FontSize = 11, Foreground = Brush.Parse("#D9E6F7")
        });
        var keyButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6
        };
        var setKey = new Button
        {
            Content = "+ Key at playhead",
            IsEnabled = editable &&
                (shapeKeys.Count(k=>!k.Generated) < ClipMask.MaxPolygonKeys ||
                 shapeKeys.Any(k => !k.Generated && Math.Abs(k.Time - time) < .0005))
        };
        setKey.Click += (_, _) => Mutate(m => m.EditVertexAt(time,0,v=>v));
        var removeKey = new Button
        {
            Content = "Remove key",
            IsEnabled = editable && shapeKeys.Any(k => Math.Abs(k.Time - time) < .0005)
        };
        removeKey.Click += (_, _) => Mutate(m => m.RemovePolygonKey(time));
        keyButtons.Children.Add(setKey);
        keyButtons.Children.Add(removeKey);
        _settings.Children.Add(keyButtons);
        var navigation = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6
        };
        var beforeKey = shapeKeys.Where(k => k.Time < time - .0005).LastOrDefault();
        var afterKey = shapeKeys.FirstOrDefault(k => k.Time > time + .0005);
        var back = new Button
        {
            Content = "◀ Previous shape key",
            IsEnabled = beforeKey is not null
        };
        back.Click += (_, _) =>
        {
            if (beforeKey is not null) _host.SeekTo(clip.Start + beforeKey.Time);
        };
        var forward = new Button
        {
            Content = "Next shape key ▶",
            IsEnabled = afterKey is not null
        };
        forward.Click += (_, _) =>
        {
            if (afterKey is not null) _host.SeekTo(clip.Start + afterKey.Time);
        };
        navigation.Children.Add(back);
        navigation.Children.Add(forward);
        _settings.Children.Add(navigation);
    }

    /// <summary>List the clips the tracked motion can drive: unlocked video on higher tracks that overlap this clip.</summary>
    private void SyncTargets(TimelineClip clip, ClipMask? chosen, bool editable)
    {
        var project = _host.Project;
        var targets = chosen is not null && chosen.Application!=MaskApplication.CornerPin &&
            (chosen.Track is { Count: > 0 } || chosen.PolygonKeys is { Count: > 1 })
            ? project.Clips.Where(target => !target.IsAudio && target.Id != clip.Id &&
                target.TrackIndex < clip.TrackIndex &&
                target.Start < clip.Start + clip.Duration &&
                target.Start + target.Duration > clip.Start &&
                !project.LockedTracks[target.TrackIndex]).ToArray()
            : Array.Empty<TimelineClip>();
        _targetIds = targets.Select(target => target.Id).ToArray();
        if (!_targetIds.Contains(Selection.MotionTargetId))
            Selection.MotionTargetId = _targetIds.FirstOrDefault();
        _targetPicker.ItemsSource = targets.Select(target =>
            $"{target.Name} · {project.Tracks[target.TrackIndex].Name}").ToArray();
        _targetPicker.SelectedIndex = Array.IndexOf(_targetIds, Selection.MotionTargetId);
        _targetPicker.IsEnabled = editable && targets.Length > 0;
    }

    private void AddSlider(string id, string name, double minimum, double maximum,
        double value, Func<ClipMask, double, ClipMask> update, bool editable, Func<ClipMask, double> read)
    {
        var header = new TextBlock
        {
            Text = name,
            FontSize = 11, Foreground = Brush.Parse("#E3EEFF")
        };
        var slider = new Slider
        {
            Minimum = minimum, Maximum = maximum, Value = value,
            IsEnabled = editable, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        row.Children.Add(header);
        var entry = InspectorNumericEntry.ForSlider(slider, name, "",
            target: () => InspectorNumericEntry.ClipTarget(_host, (Selection.MaskId, Selection.Vertex,
                _host.SelectedClip is { } selected ? ClipTime(selected) : 0)),
            read: () => _host.SelectedClip?.Masks.FirstOrDefault(m => m.Id == id) is { } current ? read(current) : null,
            write: requested => ChangeLive(id, m => update(m, requested)),
            canWrite: () => !_syncing && !_host.IsSyncing && !_host.IsTrackingMask &&
                _host.SelectedClip?.Masks.Any(m => m.Id == id) == true, fixedTarget: true);
        Grid.SetColumn(entry, 1);
        row.Children.Add(entry);
        _settings.Children.Add(row);
        _settings.Children.Add(slider);
    }

    private void AddCornerPin()
    {
        var clip=_host.SelectedClip;
        if(clip is null || _host.IsTrackingMask || _host.Project.LockedTracks[clip.TrackIndex])return;
        if(!CornerPinFilter.NeutralTarget(clip))
        {
            _host.SetStatus("Set the target to Stretch fit and neutral position, zoom and rotation before adding a corner pin.");
            return;
        }
        if(clip.Masks.Any(m=>m.Application==MaskApplication.CornerPin) || clip.Masks.Count>=ClipMask.MaxPerClip)
        {
            _host.SetStatus("The clip already has a corner pin or no free mask slot.");
            return;
        }
        var pin=CornerPinFilter.Create();
        _host.BeginEdit();
        clip.Masks.Add(pin);
        Selection.MaskId=pin.Id;Selection.Vertex=0;
        _host.CommitEdit();
        _host.RefreshInspector();
        _host.ClipChanged(clip);
    }

    private void AddMask(ClipMaskShape shape, bool quad=false)
    {
        var clip = _host.SelectedClip;
        if (clip is null || clip.IsAudio || _host.IsTrackingMask || _host.Project.LockedTracks[clip.TrackIndex] ||
            clip.Masks.Count >= ClipMask.MaxPerClip) return;
        var mask = shape == ClipMaskShape.Polygon ?
            ClipMask.CreatePolygon($"Roto {clip.Masks.Count + 1}") :
            new ClipMask(Guid.NewGuid().ToString("N"), shape,
                $"{shape} {clip.Masks.Count + 1}");
        if(quad) mask=mask with { Name="Planar quad", TrackingMode=MaskTrackingMode.PlanarPerspective,
            PolygonVertices=new[] { new MaskVertex(.25,.25),new MaskVertex(.75,.25),
                new MaskVertex(.75,.75),new MaskVertex(.25,.75) } };
        Selection.Vertex = 0;
        _host.BeginEdit();
        clip.Masks.Add(mask);
        Selection.MaskId = mask.Id;
        _host.CommitEdit();
        _host.RefreshInspector();
        _host.ClipChanged(clip);
    }

    private void MoveMask(int delta)
    {
        var clip = _host.SelectedClip;
        if (clip is null || _host.IsTrackingMask || _host.Project.LockedTracks[clip.TrackIndex]) return;
        var index = clip.Masks.FindIndex(m => m.Id==Selection.MaskId);
        var target = index+delta;
        if (index<0 || target<0 || target>=clip.Masks.Count) return;
        _host.BeginEdit();
        var mask = clip.Masks[index];
        clip.Masks.RemoveAt(index);
        clip.Masks.Insert(target,mask);
        _host.CommitEdit();
        _host.RefreshInspector();
        _host.ClipChanged(clip);
    }

    /// <summary>Change or (with null) remove the active mask as one undo step.</summary>
    private void Mutate(Func<ClipMask, ClipMask?> update)
    {
        var clip = _host.SelectedClip;
        if (clip is null || _host.IsTrackingMask || _host.Project.LockedTracks[clip.TrackIndex]) return;
        var index = clip.Masks.FindIndex(m => m.Id == Selection.MaskId);
        if (index < 0) return;
        ClipMask? next;
        try { next = update(clip.Masks[index]); }
        catch (InvalidOperationException ex) { _host.SetStatus(ex.Message); return; }
        if (next == clip.Masks[index]) return;
        _host.BeginEdit();
        if (next is null)
        {
            clip.Masks.RemoveAt(index);
            Selection.MaskId = clip.Masks.FirstOrDefault()?.Id;
        }
        else clip.Masks[index] = next;
        _host.CommitEdit();
        _host.RefreshInspector();
        _host.ClipChanged(clip);
    }

    /// <summary>A slider moved: change the mask, coalescing the drag into one undo step.</summary>
    private void ChangeLive(string id, Func<ClipMask, ClipMask> update)
    {
        if (_syncing) return;
        var clip = _host.SelectedClip;
        if (clip is null || _host.IsTrackingMask || _host.Project.LockedTracks[clip.TrackIndex]) return;
        var index = clip.Masks.FindIndex(m => m.Id == id);
        if (index < 0) return;
        ClipMask next;
        try { next = update(clip.Masks[index]); }
        catch (InvalidOperationException ex) { _host.SetStatus(ex.Message); return; }
        if (next == clip.Masks[index]) return;
        if (next.Track is { Count: > ClipMask.MaxTrackingPoints })
            next = next with { Track = MaskMotionTracker.Simplify(next.Track, ClipMask.MaxTrackingPoints) };
        _host.BeginEffectEdit();
        clip.Masks[index] = next;
        _host.MarkDirty();
        _host.RefreshMaskOverlay();
        _host.ClipChanged(clip);
    }

    /// <summary>
    /// Copy mask translation to a higher-layer title/graphic/effects clip using
    /// standard position keyframes. This reuses the existing preview/export
    /// animation and survives project save, trim, copy and undo.
    /// </summary>
    private void AttachCornerPin()
    {
        var project=_host.Project;
        var source=_host.SelectedClip;
        var mask=Selection.MaskOf(source);
        var target=project.Clips.FirstOrDefault(c=>c.Id==Selection.MotionTargetId);
        if (_host.IsTrackingMask || source is null || mask is null || target is null ||
            target.IsAudio || target.IsAdjustmentLayer || target.TrackIndex>=source.TrackIndex ||
            project.LockedTracks[target.TrackIndex] || project.LockedTracks[source.TrackIndex]) return;
        try
        {
            if(target.Masks.Count(m=>m.Application!=MaskApplication.CornerPin)>=ClipMask.MaxPerClip)
                throw new InvalidOperationException("The overlay has no free mask slot.");
            // The pin is defined on the full canvas. Do not silently overwrite
            // existing affine animation or fit settings on the target.
            if(target.Fit!=CanvasFit.Stretch || Math.Abs(target.Zoom-1)>1e-6 ||
                Math.Abs(target.RotationDegrees)>1e-6 || Math.Abs(target.PositionX)>1e-6 ||
                Math.Abs(target.PositionY)>1e-6 || target.Keyframes.Any(k=>k.Property is
                    ClipKeyframeProperty.Zoom or ClipKeyframeProperty.Rotation or
                    ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY))
                throw new InvalidOperationException("Set the overlay to Stretch fit and neutral position/zoom/rotation before corner pinning.");
            if(source.Stabilization.Enabled || source.TimeRemap.Enabled ||
                source.Masks.Any(m=>m.Enabled && m.Application==MaskApplication.CornerPin) ||
                ProfessionalTransitionLibrary.IsProfessional(source.VideoTransition))
                throw new InvalidOperationException("Corner pinning requires a source without stabilization, time remapping, projective warp or a professional transition.");
            var (w,h)=project.SequenceSettings.FitWithin(FfmpegMediaService.PreviewWidth,FfmpegMediaService.PreviewHeight);
            var raster=MaskGeometry.RasterSize(source.Fit,MaskGeometry.SourceAspect(project,source,(double)w/h),w,h);
            IReadOnlyList<MaskVertex> ToCanvas(double time,IReadOnlyList<MaskVertex> points)
            {
                var (zoom,rotation,x,y)=MaskGeometry.AffineAt(source,time);
                return points.Select(v=>{
                    var point=MaskGeometry.CanvasPoint(v.X,v.Y,raster.Width,raster.Height,w,h,zoom,rotation,x,y);
                    return new MaskVertex(point.X,point.Y);
                }).ToArray();
            }
            var affineKeys=source.Keyframes.Where(k=>k.Property is ClipKeyframeProperty.Zoom or
                ClipKeyframeProperty.Rotation or ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY)
                .Select(k=>k.Time).ToArray();
            var overlapStart=Math.Max(source.Start,target.Start)-source.Start;
            var overlapEnd=Math.Min(source.Start+source.Duration,target.Start+target.Duration)-source.Start;
            var count=affineKeys.Length==0?0:(int)Math.Min(1024,Math.Ceiling(Math.Max(0,overlapEnd-overlapStart)*project.FrameRate));
            var times=affineKeys.Concat(Enumerable.Range(0,count).Select(i=>
                overlapStart+(overlapEnd-overlapStart)*i/Math.Max(1,count)));
            var pin=CornerPinFilter.Bake(mask,source.Start,source.Duration,target.Start,target.Duration,ToCanvas,times);
            _host.BeginEdit();
            target.Masks.RemoveAll(m=>m.Application==MaskApplication.CornerPin);
            target.Masks.Add(pin);
            _host.CommitEdit();
            _host.ClipChanged(target);
            _host.SetStatus($"Corner-pinned {target.Name} using {pin.PolygonKeys!.Count} keys. Ctrl+Z to undo.");
        }
        catch(InvalidOperationException ex) { _host.SetStatus(ex.Message); }
    }

    private void AttachMotion(bool pinToSubject)
    {
        var project = _host.Project;
        var source = _host.SelectedClip;
        var mask = Selection.MaskOf(source);
        var target = project.Clips.FirstOrDefault(c => c.Id == Selection.MotionTargetId);
        if (_host.IsTrackingMask || source is null || mask is null ||
            mask.Application==MaskApplication.CornerPin ||
            (mask.Track is not { Count: > 0 } && mask.PolygonKeys is not { Count: > 1 }) ||
            target is null || source.IsAudio || target.IsAudio || target.IsAdjustmentLayer ||
            target.TrackIndex >= source.TrackIndex ||
            project.LockedTracks[target.TrackIndex] || project.LockedTracks[source.TrackIndex]) return;
        if (source.Stabilization.Enabled || source.TimeRemap.Enabled ||
            source.Masks.Any(m=>m.Enabled && m.Application==MaskApplication.CornerPin) ||
            ProfessionalTransitionLibrary.IsProfessional(source.VideoTransition))
        {
            _host.SetStatus("Motion attachment requires unremapped, unstabilized source footage without a projective warp or professional transition.");
            return;
        }

        var first = Math.Max(source.Start, target.Start);
        var last = Math.Min(source.Start + source.Duration,
            target.Start + target.Duration);
        var frame = 1.0 / project.FrameRate;
        if (last - first < frame)
        {
            _host.SetStatus("The source and overlay do not overlap for a full video frame.");
            return;
        }

        // Timeline positions are quantized in sequence space, then converted
        // to target-relative time. This guarantees one key per frame.
        double Time(double time) => Math.Clamp(
            Math.Round(time * project.FrameRate) / project.FrameRate,
            first, last - frame * .1);
        var times = new[] { Time(first), Time(last - frame) }
            .Concat((mask.Track??Array.Empty<MaskTrackPoint>()).Select(point => Time(source.Start + point.Time))
                .Where(t => t >= first && t < last))
            .Concat((mask.PolygonKeys??Array.Empty<MaskPolygonKey>()).Select(key=>Time(source.Start+key.Time))
                .Where(t=>t>=first&&t<last))
            .Concat(source.Keyframes.Where(k=>k.Property is ClipKeyframeProperty.Zoom or
                ClipKeyframeProperty.Rotation or ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY)
                .Select(k=>Time(source.Start+k.Time)).Where(t=>t>=first&&t<last))
            .DistinctBy(t => (long)Math.Round(t * project.FrameRate))
            .OrderBy(t => t).ToArray();

        var (spaceWidth, spaceHeight) = project.SequenceSettings.FitWithin(
            FfmpegMediaService.PreviewWidth, FfmpegMediaService.PreviewHeight);
        var raster=MaskGeometry.RasterSize(source.Fit,
            MaskGeometry.SourceAspect(project,source,(double)spaceWidth/spaceHeight),spaceWidth,spaceHeight);
        (double X,double Y) SubjectAt(double time)
        {
            var centre=mask.CenterAt(time);
            if(mask.Shape==ClipMaskShape.Polygon)
            {
                var points=mask.VerticesAt(time);
                centre=(points.Average(v=>v.X),points.Average(v=>v.Y));
            }
            var affine=MaskGeometry.AffineAt(source,time);
            return MaskGeometry.CanvasPoint(centre.X,centre.Y,raster.Width,raster.Height,
                spaceWidth,spaceHeight,affine.Zoom,affine.Rotation,affine.X,affine.Y);
        }
        var initial = SubjectAt(first - source.Start);
        var baseX = pinToSubject ? 0 :
            target.EffectValue(ClipKeyframeProperty.PositionX, first - target.Start);
        var baseY = pinToSubject ? 0 :
            target.EffectValue(ClipKeyframeProperty.PositionY, first - target.Start);

        if(2L*times.Length+target.Keyframes.Count(k=>k.Property is not
            (ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY))>2048)
        {
            _host.SetStatus("Motion attachment exceeds the clip keyframe budget; shorten the overlap.");
            return;
        }
        _host.BeginEdit();
        target.Keyframes.RemoveAll(k => k.Property is
            ClipKeyframeProperty.PositionX or ClipKeyframeProperty.PositionY);
        target.PositionX = baseX;
        target.PositionY = baseY;
        // Position keys are in preview-canvas pixels of the sequence aspect.
        foreach (var time in times)
        {
            var motion = SubjectAt(time - source.Start);
            var x = pinToSubject ? (motion.X - .5) * spaceWidth :
                baseX + (motion.X - initial.X) * spaceWidth;
            var y = pinToSubject ? (motion.Y - .5) * spaceHeight :
                baseY + (motion.Y - initial.Y) * spaceHeight;
            target.SetKeyframe(ClipKeyframeProperty.PositionX, time - target.Start, x);
            target.SetKeyframe(ClipKeyframeProperty.PositionY, time - target.Start, y);
        }
        _host.CommitEdit();
        _host.ClipChanged(target);
        _host.SetStatus($"{(pinToSubject ? "Pinned" : "Attached")} {target.Name} to " +
            $"{mask.Name} with {times.Length} position keys. Ctrl+Z to undo.");
    }
}
