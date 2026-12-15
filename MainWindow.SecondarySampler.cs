using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using CrypticVideo.Models;
using CrypticVideo.Services;
using System.Runtime.InteropServices;

namespace CrypticVideo;

public partial class MainWindow
{
    private bool _secondarySampling;

    // Separate diagnostic view. It cannot contaminate preview caches or export.
    private async Task ShowSecondarySamplerAsync()
    {
        if (_secondarySampling) return;
        var clip = ColorTarget();
        var project = _project;
        var asset = clip is null ? null : project.Media.FirstOrDefault(a => a.Id == clip.MediaId);
        if (clip is null || asset is null || !asset.HasVideo || asset.IsMissing ||
            asset.ColourInfo.Profile != VideoColourSpace.Rec709 ||
            project.ColourSettings.WorkingSpace != VideoColourSpace.Rec709 ||
            asset.SourceSettings.EffectList.Any(e => e.Enabled && !StackEffectRules.IsAudio(e.Kind)) ||
            clip.IsAdjustmentLayer || clip.TimeRemap.Enabled || clip.Stabilization.Enabled || !clip.Grade.Enabled)
        {
            SetStatus("Qualifier sampling requires online Rec.709 footage without video source effects, remapping or stabilization.");
            return;
        }
        _secondarySampling = true;
        var grade = clip.Grade;
        var slot = _secondarySlot;
        var sequence = project.ActiveSequenceId;
        PausePlayback();
        var revision = _revision;
        try
        {
            var upstream = SecondaryColourSlots.Without(grade) with { CubeLutPath = null };
            for (int i = 0; i < slot; i++)
                upstream = SecondaryColourSlots.With(upstream, i, SecondaryColourSlots.Get(grade, i));
            // This is a source-space diagnostic, not a transformed composite.
            // Decode upstream corrections on the source before downsampling.
            var canvas = project.SequenceSettings;
            if (!SecondaryQualifierRaster.FitsBudget(asset, canvas, clip.Fit))
                throw new NotSupportedException("Qualifier raster exceeds the 16-megapixel diagnostic budget.");
            var filter = TimelineRenderService.CanvasScale(clip.Fit, canvas.Width, canvas.Height) +
                ",setsar=1,format=rgba" + ClipEffectFilterBuilder.ColourGrade(asset.SourceSettings.Correction?.ToGrade()) +
                ClipEffectFilterBuilder.Preset(clip.EffectPreset) + ClipEffectFilterBuilder.ColourGrade(upstream);
            var playhead = project.PlayheadSeconds;
            var local = Math.Clamp(playhead - clip.Start, 0,
                Math.Max(0, clip.Duration - 1 / canvas.FrameRate.Value));
            var source = new FileInfo(asset.FilePath);
            var size = source.Length; var stamp = source.LastWriteTimeUtc;
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var raw = await TimelineMediaDecoder.ReadQualifierRasterAsync(asset.FilePath, clip.SourceAt(local), filter, timeout.Token);
            bool Current()
            {
                source.Refresh();
                return !_closing && ReferenceEquals(_project, project) &&
                    project.ActiveSequenceId == sequence && _revision == revision &&
                    project.PlayheadSeconds == playhead && _secondarySlot == slot &&
                    ColorTarget() == clip && clip.Grade == grade &&
                    project.Media.Any(a => ReferenceEquals(a, asset)) &&
                    source.Exists && source.Length == size && source.LastWriteTimeUtc == stamp;
            }
            if (!Current()) return;
            var qualifier = SecondaryColourSlots.Get(grade, slot) ?? new SecondaryColourCorrection();
            var window = AttributeDialog("HSL qualifier source sample", 720, 460);
            var body = new StackPanel { Margin = new Thickness(12), Spacing = 8 };
            body.Children.Add(new TextBlock
            {
                Text = "Click a source pixel to centre the hue qualifier. The matte shows the current selection; " +
                    "isolation shows selected source colours on black. Qualification is calculated at the " +
                    "working raster resolution before display downsampling; not a composited or HDR view.",
                TextWrapping = TextWrapping.Wrap
            });
            var scale = Math.Min(320.0 / raw.Width, 180.0 / raw.Height);
            int w = Math.Max(1, (int)Math.Round(raw.Width * scale)), h = Math.Max(1, (int)Math.Round(raw.Height * scale));
            using var sourceBitmap = new WriteableBitmap(new PixelSize(w,h), new Vector(96,96),
                PixelFormats.Bgra8888, AlphaFormat.Opaque);
            using var matteBitmap = new WriteableBitmap(new PixelSize(w,h), new Vector(96,96),
                PixelFormats.Bgra8888, AlphaFormat.Opaque);
            void Write(WriteableBitmap bitmap, byte[] pixels)
            {
                using var fb = bitmap.Lock();
                for (int y = 0; y < h; y++)
                    Marshal.Copy(pixels, y * w * 4, IntPtr.Add(fb.Address, y * fb.RowBytes), w * 4);
            }
            var sourceImage = new Image { Width = w, Height = h, Source = sourceBitmap, Stretch = Stretch.Fill };
            var matteImage = new Image { Width = w, Height = h, Source = matteBitmap, Stretch = Stretch.Fill };
            var isolation = new CheckBox { Content = "Show selected colours instead of monochrome matte" };
            var hint = new TextBlock { Text = "Click a chromatic source pixel.", TextWrapping = TextWrapping.Wrap };
            var apply = new Button { Content = "Apply sampled hue", IsEnabled = false };
            using var lifetime = new CancellationTokenSource();
            var lifetimeToken = lifetime.Token;
            int requested = 0;
            bool refreshing = false;
            async Task Refresh()
            {
                requested++;
                if (refreshing) return;
                refreshing = true;
                try
                {
                    while (!lifetimeToken.IsCancellationRequested)
                    {
                        int version = requested;
                        var q = qualifier;
                        bool isolate = isolation.IsChecked == true;
                        var pixels = await Task.Run(() => raw.Preview(w, h, q, isolate, lifetimeToken), lifetimeToken);
                        if (lifetimeToken.IsCancellationRequested) return;
                        if (requested != version) continue;
                        Write(matteBitmap, pixels);
                        matteImage.InvalidateVisual();
                        return;
                    }
                }
                catch (OperationCanceledException) when (lifetimeToken.IsCancellationRequested) { }
                catch (Exception ex) { if (!lifetimeToken.IsCancellationRequested) hint.Text = ex.Message; }
                finally { refreshing = false; }
            }
            Write(sourceBitmap, await Task.Run(() => raw.Preview(w, h, null, false, lifetimeToken)));
            isolation.IsCheckedChanged += async (_, _) => await Refresh();
            sourceImage.PointerPressed += async (_, e) =>
            {
                if (!e.GetCurrentPoint(sourceImage).Properties.IsLeftButtonPressed) return;
                var p = e.GetPosition(sourceImage);
                var c = raw.Sample(p.X / sourceImage.Bounds.Width, p.Y / sourceImage.Bounds.Height);
                if (c.Saturation < .02 || c.Alpha < .0625)
                {
                    hint.Text = "Pick an opaque chromatic pixel; neutral grey has no meaningful hue.";
                    return;
                }
                qualifier = qualifier with { Hue = c.Hue };
                hint.Text = $"Hue {c.Hue:0.0}° · Saturation {c.Saturation:P0} · Lightness {c.Lightness:P0}";
                apply.IsEnabled = true;
                await Refresh();
            };
            body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { sourceImage, matteImage } });
            body.Children.Add(isolation);
            body.Children.Add(hint);
            bool accepted = false;
            apply.Click += (_, _) => { accepted = true; window.Close(); };
            var close = new Button { Content = "Close without changes" };
            close.Click += (_, _) => window.Close();
            body.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
                Children = { apply, close } });
            window.Content = body;
            await Refresh();
            if (!Current()) return;
            try { await window.ShowDialog(this); }
            finally { lifetime.Cancel(); }
            sourceImage.Source = null;
            matteImage.Source = null;
            if (accepted && Current())
                ApplyWorkspaceGrade(clip, SecondaryColourSlots.With(grade, slot, qualifier) with { Look = ColorLook.Custom });
        }
        catch (Exception ex) { if (!_closing) SetStatus("Cannot sample qualifier source: " + ex.Message); }
        finally { _secondarySampling = false; }
    }
}
