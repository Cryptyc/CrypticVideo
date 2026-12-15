using System.Runtime.InteropServices;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Platform;
using Avalonia.Threading;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Controls;

// Shared native HWND surface. The embedded viewer receives audio-master
// deadlines; the detached confidence monitor follows the editor playhead.
internal sealed class NativeHdrMonitorView : Grid
{
    internal const int RenderWidth = 1920;
    internal const int RenderHeight = 1080;
    private sealed class HdrHost : NativeControlHost
    {
        public IntPtr Handle { get; private set; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling=true, SetLastError = true)]
        private static extern IntPtr CreateWindowExW(uint exStyle, string className,
            string name, uint style, int x, int y, int w, int h, IntPtr parent,
            IntPtr menu, IntPtr instance, IntPtr parameter);
        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyWindow(IntPtr window);
        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
        {
            Handle = CreateWindowExW(0, "STATIC", "", 0x50000000, 0, 0, 1, 1,
                parent.Handle, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (Handle == IntPtr.Zero)
                throw new InvalidOperationException("Could not create HDR monitor HWND.");
            return new PlatformHandle(Handle, "HWND");
        }
        protected override void DestroyNativeControlCore(IPlatformHandle control)
        {
            Handle = IntPtr.Zero;
            DestroyWindow(control.Handle);
        }
    }

    // NativeControlHost must receive a real 16:9 HWND layout, not an
    // Avalonia render transform, because the swapchain scales to the HWND.
    private sealed class AspectPanel : Panel
    {
        protected override Size ArrangeOverride(Size finalSize)
        {
            var width=Math.Min(finalSize.Width,finalSize.Height*16/9);
            var height=width*9/16;
            foreach(var child in Children)
                child.Arrange(new Rect((finalSize.Width-width)/2,(finalSize.Height-height)/2,width,height));
            return finalSize;
        }
    }
    private readonly HdrHost _host = new();
    private readonly VideoScopesView _scopes = new() { Mode = ScopeDisplayMode.Waveform, HdrNits = true, MinHeight = 170 };
    private readonly TextBlock _status = new() { Text = "Waiting for HDR display…", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private GpuCompositePlan _plan;
    private long _scopeEpoch=-1;
    private bool _referencePq;
    private int _displayPeakOverride;
    internal int OutputWidth { get; private set; }
    internal int OutputHeight { get; private set; }
    private readonly ColourManagementSettings _colour;
    private readonly Func<double?> _time;
    private readonly Func<bool> _externalClock;
    private readonly IDisposable? _cacheLease;
    private int _generation = int.MinValue;
    private long _epoch;
    internal bool IsReady { get; private set; }
    internal bool IsCurrent => !_stopping && _time() is not null;
    internal event Action? Ready;
    internal event Action<string?>? Withdrawn;
    internal event Action<ColorScopeSample>? ScopesReady;
    internal event Action? ScopesInvalidated;
    private NativeGpuCompositor? _renderer;
    private Task _work = Task.CompletedTask;
    private bool _stopping;
    private Task? _shutdown;
    private double _last = double.NaN;
    private double _lastScopeTime=double.NaN;
    private bool _waitingScope, _forceRefresh;
    private double _pendingScopeTime=double.NaN;
    private long _lastScopeRequestAt, _lastDisplayCheckAt;

    internal NativeHdrMonitorView(GpuCompositePlan plan, ColourManagementSettings colour,
        Func<double?> time, bool embedded = false, Func<bool>? externalClock = null,
        IDisposable? cacheLease = null,
        int width = RenderWidth, int height = RenderHeight)
    {
        _plan = plan; _colour = colour; _time = time; _cacheLease = cacheLease;
        OutputWidth=width; OutputHeight=height;
        _externalClock = externalClock ?? (() => false);
        RowDefinitions = new RowDefinitions(embedded ? "*" : "*,Auto,200,Auto");
        if (!embedded) Margin = new Thickness(10);
        var aspect=new AspectPanel(); aspect.Children.Add(_host); Children.Add(aspect);
        var picker = new ComboBox
        {
            ItemsSource = new[] { "Luminance waveform (nits)", "PQ RGB histogram", "Rec.2020 vectorscope", "PQ RGB parade" },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Left
        };
        picker.SelectionChanged += (_, _) => _scopes.Mode = picker.SelectedIndex switch
        {
            1 => ScopeDisplayMode.Histogram, 2 => ScopeDisplayMode.Vectorscope,
            3 => ScopeDisplayMode.Parade, _ => ScopeDisplayMode.Waveform
        };
        if (!embedded)
        {
            var displayPicker=new ComboBox
            {
                ItemsSource=new[]{"Display-adaptive (DXGI)","Reference PQ (no application shoulder)",
                    "Display target 400 nits","Display target 600 nits","Display target 1000 nits",
                    "Display target 1600 nits","Display target 2000 nits"},
                SelectedIndex=0
            };
            displayPicker.SelectionChanged+=(_,_) =>
            {
                _referencePq=displayPicker.SelectedIndex==1;
                _displayPeakOverride=displayPicker.SelectedIndex switch
                { 2=>400,3=>600,4=>1000,5=>1600,6=>2000,_=>0 };
                Interlocked.Increment(ref _epoch);
                _forceRefresh=true;
            };
            var options=new StackPanel {Orientation=Orientation.Horizontal,Spacing=8};
            options.Children.Add(picker); options.Children.Add(displayPicker);
            SetRow(options, 1); Children.Add(options);
            SetRow(_scopes, 2); Children.Add(_scopes);
            SetRow(_status, 3); Children.Add(_status);
        }
        AttachedToVisualTree += (_, _) => { if (!_stopping) _timer.Start(); };
        DetachedFromVisualTree += (_, _) => { if (!_stopping) _ = ShutdownAsync(); };
        _timer.Tick += (_, _) =>
        {
            if (_stopping) return;
            var next = _time();
            if (next is null) { _ = WithdrawAsync(null); return; }
            if (_host.Handle == IntPtr.Zero) return;
            if (_externalClock())
            {
                if (!_work.IsCompleted) return;
                // The audio-master callback owns video selection. This
                // timer never renders a duplicate transport frame.
                if (_waitingScope || _lastDisplayCheckAt==0 ||
                    Stopwatch.GetElapsedTime(_lastDisplayCheckAt)>=TimeSpan.FromMilliseconds(250))
                    _work=CheckDisplayAsync();
                return;
            }
            if (_generation != int.MinValue)
            {
                _generation=int.MinValue;
                Interlocked.Increment(ref _epoch);
                _forceRefresh=true;
                ResetScopeTracking();
            }
            // Same playhead is still revalidated periodically: moving the
            // window to an SDR monitor must not keep a stale HDR display.
            var fps=_plan.Graph.Snapshot.FrameRate.Value;
            var time=Math.Floor(Math.Max(0,next.Value)*fps+1e-6)/fps;
            if (!_work.IsCompleted) return;
            if (_last == time && _renderer is not null && !_forceRefresh)
            {
                if (_waitingScope || _lastDisplayCheckAt==0 ||
                    Stopwatch.GetElapsedTime(_lastDisplayCheckAt)>=TimeSpan.FromMilliseconds(250))
                    _work = CheckDisplayAsync();
                return;
            }
            _work = RenderAsync(time, _host.Handle, Interlocked.Read(ref _epoch));
        };
    }

    internal async Task<bool> RequestTimeAsync(double time, int generation)
    {
        if (_stopping || !IsReady || _time() is null || _host.Handle == IntPtr.Zero)
            return false;
        if (_generation != generation)
        {
            _generation=generation;
            Interlocked.Increment(ref _epoch);
            _forceRefresh=true;
            ResetScopeTracking();
        }
        if (!_work.IsCompleted) return false;
        if (_last == time && !_forceRefresh) return true;
        var epoch=Interlocked.Read(ref _epoch);
        _work=RenderAsync(time,_host.Handle,epoch,Stopwatch.GetTimestamp());
        await _work;
        return !_stopping && IsReady && _generation==generation &&
            epoch==Interlocked.Read(ref _epoch) && _last==time && !_forceRefresh;
    }

    internal void Invalidate()
    {
        if (!_stopping) _ = WithdrawAsync(null);
    }

    private async Task WithdrawAsync(string? reason)
    {
        // Notify the editor before waiting on native retirement. The HWND
        // is hidden, but remains attached until the worker has returned.
        if (_stopping) return;
        _stopping=true;
        IsReady=false;
        Interlocked.Increment(ref _epoch);
        _timer.Stop();
        // Keep the HWND alive until the native task has relinquished it.
        Withdrawn?.Invoke(reason);
        await ShutdownAsync();
    }

    internal Task ShutdownAsync() => _shutdown ??= ShutdownCoreAsync();

    private async Task ShutdownCoreAsync()
    {
        _stopping=true;
        IsReady=false;
        Interlocked.Increment(ref _epoch);
        _timer.Stop();
        // Yield before observing _work: failure may have originated inside
        // that same task. The failure callback must not await its own task.
        await Task.Yield();
        var drain=DrainAsync();
        GpuWorkloadAdmission.Shared.TrackActiveRetirement(drain);
        await drain;
    }

    private async Task DrainAsync()
    {
        try { await _work; }
        finally
        {
            try { await ReleaseRendererAsync(); }
            finally { _host.IsVisible=false; _cacheLease?.Dispose(); }
        }
    }

    private void ResetScopeTracking()
    {
        _waitingScope=false;
        _lastScopeTime=double.NaN;
        _lastScopeRequestAt=0;
        _pendingScopeTime=double.NaN;
        _scopeEpoch=-1;
        ClearPublishedScopes();
    }

    private void ClearPublishedScopes()
    {
        _lastScopeTime=double.NaN;
        _scopes.Reset();
        ScopesInvalidated?.Invoke();
    }

    private async Task CheckDisplayAsync()
    {
        try
        {
            var renderer = _renderer;
            if (renderer is not null)
            {
                var epoch=Interlocked.Read(ref _epoch);
                var poll=_waitingScope && _scopeEpoch==epoch;
                var validate=_lastDisplayCheckAt==0 ||
                    Stopwatch.GetElapsedTime(_lastDisplayCheckAt)>=TimeSpan.FromMilliseconds(250);
                if(validate) _lastDisplayCheckAt=Stopwatch.GetTimestamp();
                var result=await Task.Run(() => (Changed:validate && renderer.ValidateHdrDisplay(), Sample:poll?renderer.ReadScopes():null));
                if (_stopping || epoch!=Interlocked.Read(ref _epoch)) return;
                var sample=result.Sample;
                if (!_stopping && sample is not null)
                {
                    _waitingScope=false;
                    if(_scopeEpoch==epoch && Math.Abs(_last-_pendingScopeTime)<=.25)
                    { PublishScopes(sample); _lastScopeTime=_pendingScopeTime; UpdateStatus(); }
                    else ClearPublishedScopes();
                }
                if (_waitingScope && Stopwatch.GetElapsedTime(_lastScopeRequestAt)>TimeSpan.FromMilliseconds(500))
                { ResetScopeTracking(); UpdateStatus(); }
                // Re-render a paused frame only on an actual output change.
                if(result.Changed && !_stopping) _forceRefresh=true;
            }
        }
        catch (Exception ex) { await FailAsync(ex); }
    }

    private async Task RenderAsync(double time, IntPtr hwnd, long epoch,long deadlineStarted=0)
    {
        try
        {
            var plan=_plan;
            var renderer = _renderer;
            if (renderer is null)
            {
                var requestedWidth=OutputWidth;
                var requestedHeight=OutputHeight;
                var opened=await Task.Run(() =>
                {
                    // Only startup may downshift. Never recreate the
                    // swapchain at a cached/live playback boundary.
                    var candidate=plan;
                    var width=requestedWidth;
                    var height=requestedHeight;
                    NativeGpuCompositor native;
                    while(true)
                    {
                        try {native=NativeGpuCompositor.OpenHdrMonitor(candidate,width,height);break;}
                        catch(NotSupportedException) when(width>960)
                        {
                            width=width>1920?1920:960;
                            height=width*9/16;
                            candidate=plan.ResizeHdrMonitor(width,height);
                        }
                    }
                    try
                    {
                        // Prime each cached source offscreen before first
                        // presentation. No future tile is opened on the
                        // deadline path unless device pressure evicts it.
                        foreach(var warmTime in candidate.HdrCacheWarmTimes())
                        {
                            if(epoch!=Interlocked.Read(ref _epoch))break;
                            var (warmTimes,warmLayers)=candidate.Evaluate(warmTime);
                            var started=Stopwatch.GetTimestamp();
                            while(true)
                            {
                                if(epoch!=Interlocked.Read(ref _epoch))break;
                                if(native.Render(warmTimes,warmLayers,0,out _)==NativeGpuCompositor.FrameStatus.Presented)
                                {native.DiscardFrame(0);break;}
                                if(Stopwatch.GetElapsedTime(started)>TimeSpan.FromSeconds(1))break;
                                Thread.Sleep(5);
                            }
                        }
                        native.SetScrubCache(true);
                        native.OpenHdrWindow(hwnd,_colour.HdrPeakNits,_colour.ExportMaxCll,_colour.ExportMaxFall);
                        return (Renderer:native,Plan:candidate,Width:width,Height:height);
                    }
                    catch {native.DisposeUnpooled();throw;}
                });
                renderer=opened.Renderer;
                _renderer=renderer;
                _plan=plan=opened.Plan;
                OutputWidth=opened.Width;
                OutputHeight=opened.Height;
                if (_stopping || epoch!=Interlocked.Read(ref _epoch)) return;
            }
            var referencePq=_referencePq;
            var displayPeakOverride=_displayPeakOverride;
            var (times, layers) = plan.Evaluate(time);
            var pendingTime=_pendingScopeTime;
            var pollPrevious=_waitingScope && _scopeEpoch==epoch;
            var requestScopes=_lastScopeRequestAt==0 || _forceRefresh || !double.IsFinite(_last) || Math.Abs(time-_last)>.25 ||
                Stopwatch.GetElapsedTime(_lastScopeRequestAt)>=TimeSpan.FromMilliseconds(100);
            if(requestScopes) _lastScopeRequestAt=Stopwatch.GetTimestamp();
            var result = await Task.Run(() =>
            {
                var prior=pollPrevious?renderer.ReadScopes():null;
                renderer.SetHdrDisplayPolicy(referencePq,displayPeakOverride);
                renderer.RequestScopes(requestScopes);
                if (renderer.Render(times, layers, 0, out _) == NativeGpuCompositor.FrameStatus.Busy)
                    return (Presented: false, Sample: (ColorScopeSample?)null, Prior:prior);
                if (epoch != Interlocked.Read(ref _epoch) ||
                    (deadlineStarted!=0 && Stopwatch.GetElapsedTime(deadlineStarted).TotalSeconds>2/plan.Graph.Snapshot.FramesPerSecond))
                {
                    renderer.DiscardFrame(0);
                    return (Presented:false,Sample:(ColorScopeSample?)null,Prior:prior);
                }
                var metrics=renderer.ReadMetrics();
                if(metrics.HasGpuTiming)RendererProfiler.Observe("HDR native GPU frame ms",metrics.GpuMs);
                if(metrics.DecodeMs>=0)RendererProfiler.Observe("HDR native decode ms",metrics.DecodeMs);
                if(metrics.MemoryRatio is { } ratio)RendererProfiler.Observe("HDR native VRAM budget ratio",ratio);
                if(!renderer.PresentHdr(0)) return (Presented:false,Sample:(ColorScopeSample?)null,Prior:prior);
                return (Presented: true, Sample: requestScopes?renderer.ReadScopes():null,Prior:prior);
            });
            if (_stopping || _time() is null || epoch != Interlocked.Read(ref _epoch)) return;
            if(requestScopes || result.Prior is not null) _waitingScope=false;
            if (result.Presented)
            {
                _last = time;
                _forceRefresh=false;
                if (!IsReady)
                {
                    IsReady=true;
                    Ready?.Invoke();
                }
                if (result.Sample is { } sample) { PublishScopes(sample); _lastScopeTime=time; }
                else
                {
                    if(requestScopes) { _waitingScope=true; _pendingScopeTime=time; _scopeEpoch=epoch; }
                    if (result.Prior is { } prior && Math.Abs(time-pendingTime)<=.25)
                    { PublishScopes(prior); _lastScopeTime=pendingTime; }
                    else if(!double.IsFinite(_lastScopeTime) || Math.Abs(time-_lastScopeTime)>.25)
                    { ClearPublishedScopes(); }
                }
                UpdateStatus();
            }
        }
        catch (Exception ex) { await FailAsync(ex); }
    }

    private void UpdateStatus() => _status.Text = $"HDR10 PQ output · {_plan.NativeHdrProfile} composition · {OutputWidth}×{OutputHeight} · {_last:0.000}s · {(_referencePq?"reference PQ":_displayPeakOverride>0?$"target {_displayPeakOverride} nits":"display-adaptive highlights")} · " +
        (double.IsFinite(_lastScopeTime)?$"Pre-display scopes {_lastScopeTime:0.000}s · ":"Waiting for pre-display scopes · ") +
        "Rec.2020 luminance, PQ-spaced nits · confidence monitor · scopes up to 10 Hz";

    private async Task ReleaseRendererAsync()
    {
        var renderer=_renderer;
        _renderer=null;
        if(renderer is not null) await Task.Run(renderer.DisposeUnpooled);
    }

    private void PublishScopes(ColorScopeSample sample)
    {
        _scopes.Update(sample);
        ScopesReady?.Invoke(sample);
    }

    private Task FailAsync(Exception ex)
    {
        if (_stopping) return Task.CompletedTask;
        ResetScopeTracking();
        _status.Text = "Native HDR unavailable: " + ex.Message;
        // The current render/check task must finish before retirement.
        _ = WithdrawAsync(ex.Message);
        return Task.CompletedTask;
    }
}

internal sealed class NativeHdrMonitorWindow : Window
{
    internal const int RenderWidth = NativeHdrMonitorView.RenderWidth;
    internal const int RenderHeight = NativeHdrMonitorView.RenderHeight;
    private readonly NativeHdrMonitorView _view;
    private Task? _shutdown;
    private bool _closeAllowed;
    internal NativeHdrMonitorWindow(GpuCompositePlan plan, ColourManagementSettings colour,
        Func<double?> time,int width=RenderWidth,int height=RenderHeight)
    {
        Title="Unified native HDR10 confidence monitor (experimental)";
        Width=1000; Height=850; MinWidth=520; MinHeight=420;
        _view=new NativeHdrMonitorView(plan,colour,time,width:width,height:height);
        Content=_view;
        _view.Withdrawn += reason => { _ = ShutdownAsync(); };
        Closing += (_,args) =>
        {
            if (_closeAllowed) return;
            args.Cancel=true;
            _ = ShutdownAsync();
        };
    }
    internal Task ShutdownAsync() => _shutdown ??= CloseCoreAsync();
    private async Task CloseCoreAsync()
    {
        await Task.Yield();
        try { await _view.ShutdownAsync(); }
        catch(Exception ex) { DiagnosticsLog.LogIgnored("HDR monitor teardown",ex); }
        finally { _closeAllowed=true; Close(); }
    }
}
