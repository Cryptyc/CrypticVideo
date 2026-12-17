using System.Globalization;
using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;

namespace CrypticVideo.Inspector;

/// <summary>Identity of the model and editable target, not its numeric value.</summary>
internal sealed record NumericEditTarget(object Project, string Sequence, object? Item, object? Detail = null)
{
    internal bool Matches(NumericEditTarget? other) => other is not null &&
        ReferenceEquals(Project, other.Project) && Sequence == other.Sequence &&
        ReferenceEquals(Item, other.Item) && Equals(Detail, other.Detail);
}

/// <summary>Explicit numeric commands with target validation and authoritative readback.</summary>
internal static class InspectorNumericEntry
{
    private static readonly ConditionalWeakTable<Slider, Binding> Bindings = new();

    internal static NumericEditTarget ClipTarget(IClipEditHost host, object? detail = null) =>
        new(host.Project, host.Project.ActiveSequenceId, host.SelectedClip, detail);
    internal static NumericEditTarget ProjectTarget(IClipEditHost host, object? detail = null) =>
        new(host.Project, host.Project.ActiveSequenceId, null, detail);

    internal static bool TryRead(string? text, double min, double max, CultureInfo culture, out double value) =>
        double.TryParse(text, NumberStyles.Float, culture, out value) &&
        double.IsFinite(value) && value >= min && value <= max;

    internal static void Refresh(Slider slider)
    {
        if (Bindings.TryGetValue(slider, out var binding)) binding.Refresh();
    }

    internal static void Apply(Slider slider)
    {
        if (Bindings.TryGetValue(slider, out var binding)) binding.Apply(slider.Value);
    }

    internal static TextBox ForSlider(Slider slider, string label, string unit, double width = 78,
        Func<NumericEditTarget>? target = null, Func<double?>? read = null, Action<double>? write = null,
        Func<bool>? canWrite = null, bool fixedTarget = false, bool applyOnChange = true)
    {
        var binding = new Binding(slider, label, unit, width, target, read, write, canWrite, fixedTarget, applyOnChange);
        Bindings.Add(slider, binding);
        return binding.Entry;
    }

    private sealed class Binding
    {
        private readonly Slider _slider;
        private readonly Func<NumericEditTarget>? _target;
        private readonly Func<double?>? _read;
        private readonly Action<double>? _write;
        private readonly Func<bool>? _canWrite;
        private readonly NumericEditTarget? _fixed;
        private NumericEditTarget? _bound, _pending;
        private bool _edited, _updating;
        private double _accepted;
        internal TextBox Entry { get; }

        internal Binding(Slider slider, string label, string unit, double width,
            Func<NumericEditTarget>? target, Func<double?>? read, Action<double>? write,
            Func<bool>? canWrite, bool fixedTarget, bool applyOnChange)
        {
            _slider = slider; _target = target; _read = read; _write = write; _canWrite = canWrite;
            _bound = target?.Invoke(); _fixed = fixedTarget ? _bound : null;
            _accepted = slider.Value;
            Entry = new TextBox { Width = width, FontSize = 11, IsEnabled = slider.IsEnabled,
                VerticalAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Right };
            AutomationProperties.SetName(slider, label);
            AutomationProperties.SetName(Entry, label + " value");
            var tip = $"{label} ({slider.Minimum:0.###}–{slider.Maximum:0.###} {unit}). Enter commits; Escape or leaving the field cancels.";
            ToolTip.SetTip(Entry, tip); ToolTip.SetTip(slider, tip);
            Reset();
            Entry.PropertyChanged += (_, e) =>
            {
                if (e.Property != TextBox.TextProperty || _updating) return;
                if (!_edited) _pending = _bound;
                _edited = true;
            };
            slider.ValueChanged += (_, _) =>
            {
                if (_updating) return;
                if (_write is not null && applyOnChange && (_canWrite?.Invoke() ?? true)) Apply(slider.Value);
                else
                {
                    if (_write is null) { _accepted = slider.Value; Refresh(); }
                    else if (!applyOnChange && (_canWrite?.Invoke() ?? true) && Current(_bound)) Reset();
                    else Refresh();
                }
            };
            slider.PropertyChanged += (_, e) =>
            {
                if (e.Property == Control.IsEnabledProperty)
                {
                    Entry.IsEnabled = slider.IsEnabled;
                    if (!slider.IsEnabled) Reset();
                }
                if (e.Property == Control.IsVisibleProperty)
                {
                    Entry.IsVisible = slider.IsVisible;
                    if (!slider.IsVisible) Reset();
                }
            };
            Entry.LostFocus += (_, _) => Reset(Current(_bound) ? ReadModel() : null);
            Entry.DetachedFromVisualTree += (_, _) => Reset();
            Entry.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Escape) { Reset(Current(_bound) ? ReadModel() : null); e.Handled = true; return; }
                if (e.Key != Key.Enter) return;
                if (_edited && Current(_pending) && TryRead(Entry.Text, slider.Minimum, slider.Maximum,
                    CultureInfo.CurrentCulture, out var value)) Apply(value);
                else { Refresh(); Reset(Current(_bound) ? ReadModel() : null); }
                e.Handled = true;
            };
        }

        private bool Current(NumericEditTarget? stamp)
        {
            if (_target is null) return true;
            var current = _target();
            return stamp?.Matches(current) == true && (_fixed is null || _fixed.Matches(current));
        }

        private double? ReadModel()
        {
            if (_read is null) return null;
            try { return _read(); }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
            {
                // A dynamic row may be detached while its parameter/vertex
                // disappears during model refresh. Never dereference a stale index.
                return null;
            }
        }

        private void Reset(double? displayed = null)
        {
            _edited = false; _pending = null;
            var wasUpdating = _updating; _updating = true;
            try { Entry.Text = (displayed ?? _slider.Value).ToString("0.###", CultureInfo.CurrentCulture); }
            finally { _updating = wasUpdating; }
        }

        internal void Refresh()
        {
            if (_updating) return;
            var current = _target?.Invoke();
            var changed = _target is not null && _bound?.Matches(current) != true;
            _bound = current;
            if (_fixed is not null && !_fixed.Matches(current)) { Reset(); return; }
            var actual = ReadModel();
            if (actual is { } value && double.IsFinite(value))
            {
                _accepted = value;
                SetSlider(value);
            }
            else if (_write is null) _accepted = _slider.Value;
            if (changed || !_edited || !Entry.IsKeyboardFocusWithin) Reset(actual);
        }

        private void SetSlider(double value)
        {
            var wasUpdating = _updating; _updating = true;
            try { _slider.Value = Math.Clamp(value, _slider.Minimum, _slider.Maximum); }
            finally { _updating = wasUpdating; }
        }

        internal void Apply(double requested)
        {
            if (_updating) return;
            if (TopLevel.GetTopLevel(Entry) is null || !_slider.IsEffectivelyEnabled || !_slider.IsEffectivelyVisible ||
                !Current(_bound) || !(_canWrite?.Invoke() ?? true) ||
                !double.IsFinite(requested))
            { Refresh(); Reset(); return; }
            var stamp = _bound;
            requested = Math.Clamp(requested, _slider.Minimum, _slider.Maximum);
            if (_write is null)
            {
                // Staged UI parameters (speed, curve handles, preview time)
                // intentionally update their existing value-change callbacks.
                _slider.Value = requested;
                _accepted = _slider.Value;
                Reset();
                return;
            }
            try
            {
                // Dispatch even if the slider already displays this value.
                _write(requested);
            }
            finally
            {
                if (Current(stamp))
                {
                    var actual = ReadModel();
                    if (actual is { } value && double.IsFinite(value)) _accepted = value;
                    SetSlider(_accepted);
                    Reset(_accepted);
                }
                else { Refresh(); Reset(); }
            }
        }
    }
}
