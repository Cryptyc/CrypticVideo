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
            clip.IsAdjustmentLayer || !clip.Grade.Enabled)
        {
            SetStatus("Qualifier source sampling requires enabled grading on online Rec.709 footage without source effects.");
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
            var filter = "format=rgba" + ClipEffectFilterBuilder.ColourGrade(asset.SourceSettings.Correction?.ToGrade()) +
                ClipEffectFilterBuilder.Preset(clip.EffectPreset) + ClipEffectFilterBuilder.ColourGrade(upstream);
            var local = Math.Clamp(project.PlayheadSeconds - clip.Start, 0,
                Math.Max(0, clip.Duration - 1 / project.SequenceSettings.FrameRate.Value));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var raw = await TimelineMediaDecoder.ReadVideoFrameAsync(asset.FilePath, clip.SourceAt(local), timeout.Token, filter);
            bool Current() => !_closing && ReferenceEquals(_project, project) &&
                project.ActiveSequenceId == sequence && _revision == revision &&
                _secondarySlot == slot && ColorTarget() == clip && clip.Grade == grade;
            if (!Current()) return;
            var qualifier = SecondaryColourSlots.Get(grade, slot) ?? new SecondaryColourCorrection();
            var window = AttributeDialog("HSL qualifier source sample", 720, 460);
            var body = new StackPanel { Margin = new Thickness(12), Spacing = 8 };
            body.Children.Add(new TextBlock
            {
                Text = "Click a source pixel to centre the hue qualifier. The matte shows the current selection; " +
                    "isolation shows selected source colours on black. This is a downsampled source diagnostic, " +
                    "not the composited timeline or an HDR calibration view.",
                TextWrapping = TextWrapping.Wrap
            });
            const int w = TimelineMediaDecoder.ThumbnailWidth, h = TimelineMediaDecoder.ThumbnailHeight;
            using var sourceBitmap = new WriteableBitmap(new PixelSize(w,h), new Vector(96,96),
                PixelFormat.Bgra8888, AlphaFormat.Opaque);
            using var matteBitmap = new WriteableBitmap(new PixelSize(w,h), new Vector(96,96),
                PixelFormat.Bgra8888, AlphaFormat.Opaque);
            static void Write(WriteableBitmap bitmap, byte[] pixels)
            {
                using var fb = bitmap.Lock();
                for (int y = 0; y < TimelineMediaDecoder.ThumbnailHeight; y++)
                    Marshal.Copy(pixels, y * TimelineMediaDecoder.ThumbnailWidth * 4,
                        IntPtr.Add(fb.Address, y * fb.RowBytes), TimelineMediaDecoder.ThumbnailWidth * 4);
            }
            var sourceImage = new Image { Width = 320, Height = 180, Source = sourceBitmap, Stretch = Stretch.Fill };
            var matteImage = new Image { Width = 320, Height = 180, Source = matteBitmap, Stretch = Stretch.Fill };
            var isolation = new CheckBox { Content = "Show selected colours instead of monochrome matte" };
            var hint = new TextBlock { Text = "Click a chromatic source pixel.", TextWrapping = TextWrapping.Wrap };
            var apply = new Button { Content = "Apply sampled hue", IsEnabled = false };
            void Refresh()
            {
                Write(matteBitmap, SecondaryQualifierMath.Matte(raw, qualifier, isolation.IsChecked == true));
                matteImage.InvalidateVisual();
            }
            Write(sourceBitmap, raw);
            isolation.IsCheckedChanged += (_, _) => Refresh();
            sourceImage.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(sourceImage).Properties.IsLeftButtonPressed) return;
                var p = e.GetPosition(sourceImage);
                var x = Math.Clamp((int)(p.X * w / sourceImage.Bounds.Width), 0, w - 1);
                var y = Math.Clamp((int)(p.Y * h / sourceImage.Bounds.Height), 0, h - 1);
                var offset = (y * w + x) * 4;
                var c = SecondaryQualifierMath.Hsl(raw[offset+2]/255.0, raw[offset+1]/255.0, raw[offset]/255.0);
                if (c.Saturation < .02 || raw[offset+3] < 16)
                {
                    hint.Text = "Pick an opaque chromatic pixel; neutral grey has no meaningful hue.";
                    return;
                }
                qualifier = qualifier with { Hue = c.Hue };
                hint.Text = $"Hue {c.Hue:0.0}° · Saturation {c.Saturation:P0} · Lightness {c.Lightness:P0}";
                apply.IsEnabled = true;
                Refresh();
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
            Refresh();
            await window.ShowDialog(this);
            sourceImage.Source = null;
            matteImage.Source = null;
            if (accepted && Current())
                ApplyWorkspaceGrade(clip, SecondaryColourSlots.With(grade, slot, qualifier) with { Look = ColorLook.Custom });
        }
        catch (Exception ex) { if (!_closing) SetStatus("Cannot sample qualifier source: " + ex.Message); }
        finally { _secondarySampling = false; }
    }
}
