using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private bool _syncingHdr;
    private ComboBox? _hdrWorkingPicker, _hdrSourcePicker, _hdrTonePicker;
    private ComboBox? _hdrPeakPicker, _hdrPaperWhitePicker, _hdrLightPicker;
    private TextBlock? _hdrDescription, _hdrSourceDescription;
    private static readonly int[] HdrPeakOptions = { 400, 600, 1000, 2000, 4000, 10000 };
    private static readonly int[] HdrWhiteOptions = { 100, 150, 203, 250 };
    private static readonly (int Cll, int Fall)[] HdrLightOptions =
    {
        (400, 200), (600, 250), (1000, 400), (2000, 600),
        (4000, 1000), (10000, 4000)
    };

    private ComboBox AddHdrChoice(StackPanel panel, string label,
        string[] options, int initial, Action<int> change)
    {
        panel.Children.Add(new TextBlock
        {
            Text = label, FontSize = 11,
            Foreground = Brush.Parse("#DDE9F8")
        });
        var picker = new ComboBox
        {
            ItemsSource = options, SelectedIndex = initial,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        picker.SelectionChanged += (_, _) =>
        {
            if (!_syncingHdr && !_updatingEffects &&
                picker.SelectedIndex >= 0)
                change(picker.SelectedIndex);
        };
        panel.Children.Add(picker);
        return picker;
    }

    private Control BuildHdrColourPanel()
    {
        var panel = new StackPanel { Spacing = 9 };
        panel.Children.Add(SectionTitle("HDR & COLOUR MANAGEMENT"));
        _hdrWorkingPicker = AddHdrChoice(panel, "Project working space", new[]
        {
            "Rec.709 SDR / 8-bit",
            "Rec.2020 HDR10 PQ / 10-bit",
            "Rec.2020 HLG / 10-bit"
        }, 0, value => ChangeHdrSettings(s =>
            s with { WorkingSpace = (VideoColourSpace)value }));
        _hdrTonePicker = AddHdrChoice(panel, "HDR → SDR monitor tone mapping",
            new[] { "Hable (filmic)", "Reinhard", "Mobius" }, 0,
            value => ChangeHdrSettings(s =>
                s with { PreviewToneMap = (SdrToneMap)value }));
        _hdrPeakPicker = AddHdrChoice(panel, "HDR source peak / tone-map nits",
            HdrPeakOptions.Select(n => n.ToString()).ToArray(), 2,
            value => ChangeHdrSettings(s =>
                s with { HdrPeakNits = HdrPeakOptions[value] }));
        _hdrPaperWhitePicker = AddHdrChoice(panel, "SDR paper white in HDR (nits)",
            HdrWhiteOptions.Select(n => n.ToString()).ToArray(), 2,
            value => ChangeHdrSettings(s =>
                s with { SdrWhiteNits = HdrWhiteOptions[value] }));
        _hdrLightPicker = AddHdrChoice(panel,
            "Declared HDR10 MaxCLL / MaxFALL (nits)",
            HdrLightOptions.Select(v => v.Cll + " / " + v.Fall).ToArray(), 2,
            value => ChangeHdrSettings(s => s with
            {
                ExportMaxCll = HdrLightOptions[value].Cll,
                ExportMaxFall = HdrLightOptions[value].Fall
            }));
        _hdrDescription = new TextBlock
        {
            FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B6CBE7")
        };
        panel.Children.Add(_hdrDescription);
        panel.Children.Add(SectionTitle("SOURCE COLOUR TAGS"));
        _hdrSourceDescription = new TextBlock
        {
            FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#D5E6F9")
        };
        panel.Children.Add(_hdrSourceDescription);
        var refreshTags = new Button
        {
            Content = "Re-read selected source colour metadata",
            FontSize = 11
        };
        refreshTags.Click += async (_, _) => await RefreshSourceColourAsync();
        panel.Children.Add(refreshTags);
        _hdrSourcePicker = AddHdrChoice(panel, "Selected video source override",
            new[]
            {
                "Auto / use ffprobe tags",
                "Rec.709 SDR", "Rec.2020 PQ / HDR10", "Rec.2020 HLG"
            }, 0, ChangeSourceColour);
        panel.Children.Add(new TextBlock
        {
            Text = "Overrides are project metadata, not changes to the " +
                "source file. The main viewer remains tone-mapped SDR. " +
                "For compatible HDR footage, Native HDR monitor opens a separate HDR10 confidence viewer and nits scopes. " +
                "For a 1080p SDR GPU reference use HDR → GPU SDR in the Viewer.",
            FontSize = 10, TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#AFC4DD")
        });
        return panel;
    }

    private void ChangeHdrSettings(
        Func<ColourManagementSettings, ColourManagementSettings> edit)
    {
        if (_syncingHdr || _loadingProject || _closing) return;
        var updated = edit(_project.ColourSettings);
        if (!ColourManagementSettings.IsValid(updated) ||
            updated == _project.ColourSettings) return;
        PausePlayback();
        _project.ColourSettings = updated;
        InvalidateColourPipeline();
        SetStatus("Updated colour management. HDR timelines are tone-mapped " +
            "for the SDR viewer; choose HDR HEVC in Export to preserve HDR.");
    }

    private void ChangeSourceColour(int index)
    {
        if (_syncingHdr || _loadingProject || _closing) return;
        var clip = SelectedClip();
        if (clip is null || clip.IsAudio || clip.Title is not null ||
            !string.IsNullOrEmpty(clip.SourceSequenceId)) return;
        var source = _project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        if (source is null || !source.HasVideo || source.IsStillImage) return;
        var updated = source.ColourInfo with
            { Override = (SourceColourOverride)index };
        if (!MediaColourInfo.IsValid(updated) || updated == source.ColourInfo)
            return;
        PausePlayback();
        source.ColourInfo = updated;
        InvalidateColourPipeline();
        SetStatus("Colour interpretation changed; original footage is untouched.");
    }

    private async Task RefreshSourceColourAsync()
    {
        var clip = SelectedClip();
        if (clip is null || clip.IsAudio || clip.Title is not null ||
            !string.IsNullOrEmpty(clip.SourceSequenceId)) return;
        var project = _project;
        var asset = project.Media.FirstOrDefault(m => m.Id == clip.MediaId);
        if (asset is null || asset.IsStillImage || !asset.HasVideo ||
            asset.IsMissing) return;
        try
        {
            SetStatus("Probing source colour and HDR metadata…");
            var probe = await FfmpegMediaService.ProbeAsync(asset.FilePath);
            if (_closing || !ReferenceEquals(project, _project) ||
                !project.Media.Contains(asset) ||
                !string.Equals(asset.FilePath, probe.FilePath,
                    StringComparison.OrdinalIgnoreCase)) return;
            PausePlayback();
            // Keep the user's intentional interpretation when refreshing
            // file tags, including old projects that predate HDR support.
            asset.ColourInfo = probe.ColourInfo with
                { Override = asset.ColourInfo.Override };
            InvalidateColourPipeline();
            SetStatus($"Probed {asset.Name}: {asset.ColourInfo.Detected}, " +
                $"{asset.ColourInfo.BitDepth}-bit, " +
                (asset.ColourInfo.FullRange ? "full range." : "limited range."));
        }
        catch (Exception ex)
        {
            if (!_closing) SetStatus("Unable to read HDR metadata: " + ex.Message);
        }
    }

    private void InvalidateColourPipeline()
    {
        _seekCancellation?.Cancel();
        _effectRefreshCancellation?.Cancel();
        _stillCache.Clear();
        CancelRenderCachePlanning();
        _renderCache.ResetProject();
        _videoScopes?.Reset();
        _lastScopeFrame = -1;
        MarkDirty();
        QueueStillPreview();
        SyncHdrControls();
    }

    private void SyncHdrControls()
    {
        if (_hdrWorkingPicker is null) return;
        _syncingHdr = true;
        try
        {
            var settings = _project.ColourSettings;
            _hdrWorkingPicker.SelectedIndex = (int)settings.WorkingSpace;
            if (_hdrTonePicker is not null)
                _hdrTonePicker.SelectedIndex = (int)settings.PreviewToneMap;
            if (_hdrPeakPicker is not null)
                _hdrPeakPicker.SelectedIndex = Math.Max(0,
                    Array.IndexOf(HdrPeakOptions, settings.HdrPeakNits));
            if (_hdrPaperWhitePicker is not null)
                _hdrPaperWhitePicker.SelectedIndex = Math.Max(0,
                    Array.IndexOf(HdrWhiteOptions, settings.SdrWhiteNits));
            if (_hdrLightPicker is not null)
                _hdrLightPicker.SelectedIndex = Math.Max(0,
                    Array.FindIndex(HdrLightOptions, v =>
                        v.Cll == settings.ExportMaxCll &&
                        v.Fall == settings.ExportMaxFall));
            if (_hdrDescription is not null)
                _hdrDescription.Text = settings.WorkingSpace == VideoColourSpace.Rec709
                    ? "SDR Rec.709 is the default. Tagged HDR sources are " +
                      "tone-mapped into the SDR working space."
                    : "10-bit Rec.2020 compositing enabled. Legacy grading " +
                      "effects may reduce precision internally. Preview uses " +
                      "a Rec.709 SDR monitor transform.";
            var clip = SelectedClip();
            var asset = clip is { IsAudio: false, Title: null } &&
                clip.SourceSequenceId is null ?
                _project.Media.FirstOrDefault(a => a.Id == clip.MediaId) : null;
            if (_hdrSourcePicker is not null)
            {
                _hdrSourcePicker.IsEnabled =
                    asset is { HasVideo: true, IsStillImage: false };
                _hdrSourcePicker.SelectedIndex =
                    (int)(asset?.ColourInfo.Override ?? SourceColourOverride.Auto);
            }
            if (_hdrSourceDescription is not null)
            {
                var info = asset?.ColourInfo;
                _hdrSourceDescription.Text = info is null
                    ? "Select video footage to inspect its source tags."
                    : $"{asset!.Name}\nDetected: {info.Detected} · " +
                      $"Effective: {info.Effective} · {info.BitDepth}-bit" +
                      (info.FullRange ? " · full range" : " · limited") +
                      (info.MaxCll > 0
                          ? $" · MaxCLL {info.MaxCll} / MaxFALL {info.MaxFall} nits"
                          : "") +
                      (info.Detected == SourceColourOverride.Auto
                          ? "\nUntagged/unrecognised: Auto assumes Rec.709. " +
                            "Choose an override if footage is actually HDR." : "");
            }
        }
        finally { _syncingHdr = false; }
        RefreshProfessionalViewerTools();
    }
}
