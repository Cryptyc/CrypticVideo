using System.Runtime.InteropServices;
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
    private sealed class HdrHost : NativeControlHost
    {
        public IntPtr Handle { get; private set; }
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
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

    private readonly HdrHost _host = new();
    private readonly VideoScopesView _scopes = new() { Mode = ScopeDisplayMode.Waveform, HdrNits = true, MinHeight = 170 };
    private readonly TextBlock _status = new() { Text = "Waiting for HDR display…", TextWrapping = Avalonia.Media.TextWrapping.Wrap };
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly GpuCompositePlan _plan;
    private readonly ColourManagementSettings _colour;
    private readonly Func<double?> _time;
    private NativeGpuCompositor? _renderer;
    private Task _work = Task.CompletedTask;
    private bool _stopping, _closeAllowed;
    private double _last = double.NaN;
    private double _lastScopeTime=double.NaN;
    private bool _waitingScope;

    internal NativeHdrMonitorWindow(GpuCompositePlan plan, ColourManagementSettings colour,
        Func<double?> time)
    {
        _plan = plan; _colour = colour; _time = time;
        Title = "Native HDR10 confidence monitor (experimental)";
        Width = 1000; Height = 850; MinWidth = 520; MinHeight = 420;
        var grid = new Grid { RowDefinitions = new RowDefinitions("*,Auto,200,Auto"), Margin = new Thickness(10) };
        grid.Children.Add(_host);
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
            if (_stopping || !_work.IsCompleted || _host.Handle == IntPtr.Zero) return;
            var next = _time();
            if (next is null) { Close(); return; }
            // Same playhead is still revalidated periodically: moving the
            // window to an SDR monitor must not keep a stale HDR display.
            if (_last == next.Value && _renderer is not null)
            {
                _work = CheckDisplayAsync();
                return;
            }
            _work = RenderAsync(next.Value, _host.Handle);
        };
        Closing += async (_, args) =>
        {
            if (_closeAllowed) return;
            args.Cancel = true;
            if (_stopping) return;
            _stopping = true;
            _timer.Stop();
            await _work;
            var renderer = _renderer;
            _renderer = null;
            if (renderer is not null) await Task.Run(renderer.DisposeUnpooled);
            _closeAllowed = true;
            Close();
        };
    }

    private async Task CheckDisplayAsync()
    {
        try
        {
            var renderer = _renderer;
            if (renderer is not null)
            {
                var sample=await Task.Run(() => { renderer.ValidateHdrDisplay(); return _waitingScope?renderer.ReadScopes():null; });
                if (!_stopping && sample is not null) { _scopes.Update(sample); _waitingScope=false; _lastScopeTime=_last; UpdateStatus(); }
            }
        }
        catch (Exception ex) { Fail(ex); }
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
                    var opened = NativeGpuCompositor.Open(_plan, 1920, 1080);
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
            var pendingTime=_last;
            var pollPrevious=_waitingScope;
            var result = await Task.Run(() =>
            {
                var prior=pollPrevious?renderer.ReadScopes():null;
                renderer.RequestScopes(true);
                if (renderer.Render(times, layers, 0, out _) == NativeGpuCompositor.FrameStatus.Busy)
                    return (Presented: false, Sample: (ColorScopeSample?)null, Prior:prior);
                if(!renderer.PresentHdr(0)) return (Presented:false,Sample:(ColorScopeSample?)null,Prior:prior);
                return (Presented: true, Sample: renderer.ReadScopes(),Prior:prior);
            });
            if (_stopping) return;
            _waitingScope=false;
            if (result.Presented)
            {
                _last = time;
                if (result.Sample is { } sample) { _scopes.Update(sample); _lastScopeTime=time; }
                else
                {
                    _waitingScope=true;
                    if (result.Prior is { } prior && Math.Abs(time-pendingTime)<=.25)
                    { _scopes.Update(prior); _lastScopeTime=pendingTime; }
                    else { _scopes.Reset(); _lastScopeTime=double.NaN; }
                }
                UpdateStatus();
            }
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void UpdateStatus() => _status.Text = $"HDR10 PQ · 1920×1080 · {_last:0.000}s · display-adaptive highlights · " +
        (double.IsFinite(_lastScopeTime)?$"Pre-display scopes {_lastScopeTime:0.000}s · ":"Waiting for pre-display scopes · ") +
        "Rec.2020 luminance, PQ-spaced nits · confidence monitor (up to 10 Hz)";

    private void Fail(Exception ex)
    {
        if (_stopping) return;
        _timer.Stop();
        _host.IsVisible = false;
        _scopes.Reset();
        _status.Text = "Native HDR unavailable: " + ex.Message + " Main SDR viewer is unchanged. Close and reopen to retry.";
    }
}
