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

// Independent, opt-in HDR confidence monitor. The ordinary SDR viewer and
// audio clock remain authoritative. Never imports RGB10 into Avalonia.
internal sealed class NativeHdrMonitorWindow : Window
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
    private readonly GpuCompositePlan _plan;
    private readonly ColourManagementSettings _colour;
    private readonly Func<double?> _time;
    private NativeGpuCompositor? _renderer;
    private Task _work = Task.CompletedTask;
    private bool _stopping, _closeAllowed;
    private Task? _shutdown;
    private double _last = double.NaN;
    private double _lastScopeTime=double.NaN;
    private bool _waitingScope, _forceRefresh;
    private double _pendingScopeTime=double.NaN;
    private long _lastScopeRequestAt, _lastDisplayCheckAt;

    internal NativeHdrMonitorWindow(GpuCompositePlan plan, ColourManagementSettings colour,
        Func<double?> time)
    {
        _plan = plan; _colour = colour; _time = time;
        Title = "Unified native HDR10 confidence monitor (experimental)";
        Width = 1000; Height = 850; MinWidth = 520; MinHeight = 420;
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto,200,Auto"), Margin = new Thickness(10) };
        var aspect=new AspectPanel(); aspect.Children.Add(_host); grid.Children.Add(aspect);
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
        Grid.SetRow(picker, 1); grid.Children.Add(picker);
        Grid.SetRow(_scopes, 2); grid.Children.Add(_scopes);
        Grid.SetRow(_status, 3); grid.Children.Add(_status);
        Content = grid;
        Opened += (_, _) => _timer.Start();
        _timer.Tick += (_, _) =>
        {
            if (_stopping) return;
            var next = _time();
            if (next is null) { _ = ShutdownAsync(); return; }
            if (!_work.IsCompleted || _host.Handle == IntPtr.Zero) return;
            // Same playhead is still revalidated periodically: moving the
            // window to an SDR monitor must not keep a stale HDR display.
            var fps=_plan.Graph.Snapshot.FrameRate.Value;
            var time=Math.Floor(Math.Max(0,next.Value)*fps+1e-6)/fps;
            if (_last == time && _renderer is not null && !_forceRefresh)
            {
                if (_waitingScope || _lastDisplayCheckAt==0 ||
                    Stopwatch.GetElapsedTime(_lastDisplayCheckAt)>=TimeSpan.FromMilliseconds(250))
                    _work = CheckDisplayAsync();
                return;
            }
            _work = RenderAsync(time, _host.Handle);
        };
        Closing += (_, args) =>
        {
            if (_closeAllowed) return;
            args.Cancel = true;
            _ = ShutdownAsync();
        };
    }

    internal Task ShutdownAsync() => _shutdown ??= ShutdownCoreAsync();

    private async Task ShutdownCoreAsync()
    {
        _stopping=true;
        _timer.Stop();
        // Yield before Close so an in-progress Window.Closing event can return.
        await Task.Yield();
        try { await _work; await ReleaseRendererAsync(); }
        catch (Exception ex) { DiagnosticsLog.LogIgnored("HDR monitor teardown",ex); }
        finally { _closeAllowed=true; Close(); }
    }

    private async Task CheckDisplayAsync()
    {
        try
        {
            var renderer = _renderer;
            if (renderer is not null)
            {
                var poll=_waitingScope;
                var validate=_lastDisplayCheckAt==0 ||
                    Stopwatch.GetElapsedTime(_lastDisplayCheckAt)>=TimeSpan.FromMilliseconds(250);
                if(validate) _lastDisplayCheckAt=Stopwatch.GetTimestamp();
                var result=await Task.Run(() => (Changed:validate && renderer.ValidateHdrDisplay(), Sample:poll?renderer.ReadScopes():null));
                var sample=result.Sample;
                if (!_stopping && sample is not null)
                {
                    _waitingScope=false;
                    if(Math.Abs(_last-_pendingScopeTime)<=.25)
                    { _scopes.Update(sample); _lastScopeTime=_pendingScopeTime; UpdateStatus(); }
                }
                if (_waitingScope && Stopwatch.GetElapsedTime(_lastScopeRequestAt)>TimeSpan.FromMilliseconds(500))
                { _waitingScope=false; _scopes.Reset(); _lastScopeTime=double.NaN; UpdateStatus(); }
                // Re-render a paused frame only on an actual output change.
                if(result.Changed && !_stopping) _forceRefresh=true;
            }
        }
        catch (Exception ex) { await FailAsync(ex); }
    }

    private async Task RenderAsync(double time, IntPtr hwnd)
    {
        try
        {
            var renderer = _renderer;
            if (renderer is null)
            {
                renderer = await Task.Run(() =>
                {
                    // Fixed 1080p output, bounded independent decoder pool.
                    var opened = NativeGpuCompositor.OpenHdrMonitor(_plan, RenderWidth, RenderHeight);
                    try
                    {
                        opened.OpenHdrWindow(hwnd, _colour.HdrPeakNits,
                            _colour.ExportMaxCll, _colour.ExportMaxFall);
                        return opened;
                    }
                    catch { opened.DisposeUnpooled(); throw; }
                });
                _renderer = renderer;
                if (_stopping) return;
            }
            var (times, layers) = _plan.Evaluate(time);
            var pendingTime=_pendingScopeTime;
            var pollPrevious=_waitingScope;
            var requestScopes=_lastScopeRequestAt==0 || _forceRefresh || !double.IsFinite(_last) || Math.Abs(time-_last)>.25 ||
                Stopwatch.GetElapsedTime(_lastScopeRequestAt)>=TimeSpan.FromMilliseconds(100);
            if(requestScopes) _lastScopeRequestAt=Stopwatch.GetTimestamp();
            var result = await Task.Run(() =>
            {
                var prior=pollPrevious?renderer.ReadScopes():null;
                renderer.RequestScopes(requestScopes);
                if (renderer.Render(times, layers, 0, out _) == NativeGpuCompositor.FrameStatus.Busy)
                    return (Presented: false, Sample: (ColorScopeSample?)null, Prior:prior);
                if(!renderer.PresentHdr(0)) return (Presented:false,Sample:(ColorScopeSample?)null,Prior:prior);
                return (Presented: true, Sample: requestScopes?renderer.ReadScopes():null,Prior:prior);
            });
            if (_stopping || _time() is null) return;
            if(requestScopes || result.Prior is not null) _waitingScope=false;
            if (result.Presented)
            {
                _last = time;
                _forceRefresh=false;
                if (result.Sample is { } sample) { _scopes.Update(sample); _lastScopeTime=time; }
                else
                {
                    if(requestScopes) { _waitingScope=true; _pendingScopeTime=time; }
                    if (result.Prior is { } prior && Math.Abs(time-pendingTime)<=.25)
                    { _scopes.Update(prior); _lastScopeTime=pendingTime; }
                    else if(!double.IsFinite(_lastScopeTime) || Math.Abs(time-_lastScopeTime)>.25)
                    { _scopes.Reset(); _lastScopeTime=double.NaN; }
                }
                UpdateStatus();
            }
        }
        catch (Exception ex) { await FailAsync(ex); }
    }

    private void UpdateStatus() => _status.Text = $"HDR10 PQ output · {_plan.NativeHdrProfile} composition · {RenderWidth}×{RenderHeight} · {_last:0.000}s · display-adaptive highlights · " +
        (double.IsFinite(_lastScopeTime)?$"Pre-display scopes {_lastScopeTime:0.000}s · ":"Waiting for pre-display scopes · ") +
        "Rec.2020 luminance, PQ-spaced nits · confidence monitor · scopes up to 10 Hz";

    private async Task ReleaseRendererAsync()
    {
        var renderer=_renderer;
        _renderer=null;
        if(renderer is not null) await Task.Run(renderer.DisposeUnpooled);
    }

    private async Task FailAsync(Exception ex)
    {
        if (_stopping) return;
        _timer.Stop();
        try { await ReleaseRendererAsync(); }
        catch (Exception cleanup) { DiagnosticsLog.LogIgnored("HDR monitor failure cleanup",cleanup); }
        _host.IsVisible = false;
        _scopes.Reset();
        _status.Text = "Native HDR unavailable: " + ex.Message + " Main SDR viewer is unchanged. Close and reopen to retry.";
    }
}
