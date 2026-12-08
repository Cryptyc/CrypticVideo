using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>Offline assisted-editing workspace. Detection is advisory:
/// the user reviews and selects ranges before committing a NEW sequence.
/// Original clips, timeline and source files are never destructively edited.</summary>
public partial class MainWindow
{
    private Window? _smartEditWindow;
    private CancellationTokenSource? _smartEditCancellation;

    private void SmartEditing_Click(object? sender, RoutedEventArgs e)
    {
        if (_smartEditWindow is not null)
        {
            _smartEditWindow.Activate(); return;
        }
        var selected = _project.Clips.FirstOrDefault(c=>c.Id==Timeline.SelectedClipId);
        var media = selected is null ? null :
            _project.Media.FirstOrDefault(m=>m.Id==selected.MediaId);
        if (selected is null || media is null ||
            selected.Title is not null || selected.SourceSequenceId is not null ||
            selected.TimeRemap.Enabled || (!media.HasAudio && !media.HasVideo))
        {
            SetStatus("Select an ordinary audio/video clip first. " +
                "Nested, still and speed-remapped sources are not supported.");
            return;
        }
        var originProject=_project;
        var originSequence=_project.ActiveSequenceId;
        var sourceId=selected.Id;
        // Freeze source timing before any asynchronous analysis starts.
        var analysisClip=selected.Copy(selected.Start,selected.Duration,selected.SourceIn);
        var originalMediaPath=media.FilePath;
        var window=new Window
        {
            Title="AI-Assisted Editing — CrypticVideo",
            Width=920, Height=790, MinWidth=680, MinHeight=540,
            WindowStartupLocation=WindowStartupLocation.CenterOwner,
            Background=Brush.Parse("#171B24")
        };
        _smartEditWindow=window;
        var root=new StackPanel{Margin=new Thickness(18),Spacing=11};
        root.Children.Add(new TextBlock
        {
            Text="AI-ASSISTED EDITING • OFFLINE",
            FontSize=19,FontWeight=FontWeight.Bold,
            Foreground=Brush.Parse("#E4F0FF")
        });
        root.Children.Add(new TextBlock
        {
            Text="Source: "+media.Name+" • "+selected.Duration.ToString("0.##",CultureInfo.InvariantCulture)+
                " seconds. Import or transcribe speech, find silence, or identify scene changes. " +
                "Review the detected ranges, then create a separate rough-cut sequence.",
            Foreground=Brush.Parse("#C0D0E5"), TextWrapping=TextWrapping.Wrap
        });

        var sourceRow=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        var import=new Button{Content="Import timed transcript (SRT)…"};
        var transcribe=new Button{Content="Transcribe locally (whisper.cpp)…"};
        var silence=new Button{Content="Detect silence"};
        var scenes=new Button{Content="Detect scenes"};
        var autoCut=new Button{Content="Auto speech rough cut"};
        sourceRow.Children.Add(import); sourceRow.Children.Add(transcribe);
        sourceRow.Children.Add(silence); sourceRow.Children.Add(scenes);
        sourceRow.Children.Add(autoCut);
        root.Children.Add(sourceRow);

        var opts=new StackPanel{Orientation=Orientation.Horizontal,Spacing=9};
        var threshold=new TextBox{Text="-35",Width=65};
        var duration=new TextBox{Text="0.40",Width=65};
        var sceneThreshold=new TextBox{Text="0.35",Width=65};
        var handles=new TextBox{Text="0.10",Width=65};
        void Opt(string label, TextBox box)
        {
            opts.Children.Add(new TextBlock{Text=label,
                VerticalAlignment=VerticalAlignment.Center,
                Foreground=Brush.Parse("#C5D6ED")});
            opts.Children.Add(box);
        }
        Opt("Silence dB",threshold);Opt("Minimum silence (s)",duration);
        Opt("Scene sensitivity",sceneThreshold);Opt("Handles (s)",handles);
        root.Children.Add(opts);
        var help=new TextBlock
        {
            Text="Transcript times are relative to the selected clip, not absolute project time. " +
                "Scene detection uses FFmpeg content-change scores; silence detection " +
                "uses audio levels, not speech understanding. Both need review.",
            Foreground=Brush.Parse("#A8BED7"),TextWrapping=TextWrapping.Wrap,
            FontSize=11
        };
        root.Children.Add(help);
        var status=new TextBlock{Text="Ready.",TextWrapping=TextWrapping.Wrap,
            Foreground=Brush.Parse("#B1E1F4")};
        root.Children.Add(status);
        var busy=new ProgressBar{IsIndeterminate=true,Height=7,IsVisible=false};
        root.Children.Add(busy);
        var search=new TextBox{Watermark="Filter transcript text (does not alter selections)"};
        root.Children.Add(search);
        var list=new StackPanel{Spacing=4};
        var scroller=new ScrollViewer{Content=list,Height=340};
        root.Children.Add(scroller);
        var selectionRow=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        var all=new Button{Content="Select all"};
        var none=new Button{Content="Select none"};
        var matches=new Button{Content="Keep transcript matches"};
        var create=new Button{Content="Create rough-cut sequence from selected ranges"};
        var abort=new Button{Content="Cancel analysis",IsEnabled=false};
        selectionRow.Children.Add(all);selectionRow.Children.Add(none);
        selectionRow.Children.Add(matches);selectionRow.Children.Add(abort);
        root.Children.Add(selectionRow);
        root.Children.Add(create);
        var note=new TextBlock
        {
            Text="Creates a new sequence with the selected ranges stitched together. " +
                "Source clip effects, audio links and keyframes are copied. " +
                "No footage is deleted, and you can return to the original sequence.",
            Foreground=Brush.Parse("#AFC4DC"),TextWrapping=TextWrapping.Wrap,FontSize=11
        };
        root.Children.Add(note);

        var current=new List<(SmartEditRange Range,CheckBox Choice)>();
        var busyFlag=false;
        bool Stale() => !ReferenceEquals(originProject,_project) ||
            _project.ActiveSequenceId!=originSequence ||
            !originProject.Clips.Any(c=>c.Id==sourceId &&
                Math.Abs(c.Start-analysisClip.Start)<.00001 &&
                Math.Abs(c.Duration-analysisClip.Duration)<.00001 &&
                Math.Abs(c.SourceIn-analysisClip.SourceIn)<.00001 &&
                c.TimeRemap.Enabled==analysisClip.TimeRemap.Enabled) ||
            media.FilePath!=originalMediaPath ||
            !originProject.Media.Any(m=>ReferenceEquals(m,media));
        double Read(TextBox box,double min,double max,string label)
        {
            if(!double.TryParse(box.Text,NumberStyles.Float,
                   CultureInfo.InvariantCulture,out var v) ||
               !double.IsFinite(v) || v<min || v>max)
                throw new ArgumentException(label+" must be "+min+"–"+max+".");
            return v;
        }
        void Show(IReadOnlyList<SmartEditRange> ranges)
        {
            current.Clear();
            list.Children.Clear();
            foreach(var range in ranges.Take(500))
            {
                var choice=new CheckBox
                {
                    IsChecked=true,
                    Content=$"{range.Start:0.000}–{range.End:0.000}  " +
                        (range.Label.Length>120 ? range.Label[..120]+"…" : range.Label),
                    Foreground=Brush.Parse("#DBE9F9")
                };
                current.Add((range,choice));
                list.Children.Add(choice);
            }
            status.Text=$"{current.Count} ranges detected. Review and uncheck unwanted " +
                "sections; then create your rough cut.";
            if(ranges.Count>500)
                status.Text+=" Display limited to 500. Narrow the source clip.";
        }
        void Filter()
        {
            var query=search.Text?.Trim()??"";
            foreach(var (range,check) in current)
                check.IsVisible=query.Length==0 ||
                    range.Label.Contains(query,StringComparison.OrdinalIgnoreCase);
        }
        search.TextChanged+=(_,_)=>Filter();
        all.Click+=(_,_)=> { foreach(var item in current)item.Choice.IsChecked=true; };
        none.Click+=(_,_)=> { foreach(var item in current)item.Choice.IsChecked=false; };
        matches.Click+=(_,_)=>
        {
            if(string.IsNullOrWhiteSpace(search.Text))
            {
                status.Text="Type a transcript keyword first.";return;
            }
            foreach(var item in current)
                item.Choice.IsChecked=item.Range.Label.Contains(
                    search.Text.Trim(),StringComparison.OrdinalIgnoreCase);
            status.Text="Selected matching ranges. Clear the filter to review all.";
        };

        async Task<bool> AnalyzeAsync(Func<CancellationToken,Task<IReadOnlyList<SmartEditRange>>> job)
        {
            if(busyFlag)return false;
            busyFlag=true;
            import.IsEnabled=false;transcribe.IsEnabled=false;
            scenes.IsEnabled=false;silence.IsEnabled=false;
            autoCut.IsEnabled=false;
            abort.IsEnabled=true;busy.IsVisible=true;
            using var cancel=new CancellationTokenSource();
            _smartEditCancellation=cancel;
            try
            {
                var ranges=await job(cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                if(Stale())throw new InvalidOperationException(
                    "Project or source sequence changed during analysis. Reopen the workspace.");
                Show(ranges);
                Filter();
                return true;
            }
            catch(OperationCanceledException)
            {
                status.Text="Analysis canceled; no changes made.";
                return false;
            }
            catch(Exception ex)
            {
                DiagnosticsLog.Write("AI-assisted analysis failed",ex);
                status.Text="Analysis failed: "+ex.Message;
                return false;
            }
            finally
            {
                busyFlag=false;
                if(ReferenceEquals(_smartEditCancellation,cancel))_smartEditCancellation=null;
                import.IsEnabled=true;transcribe.IsEnabled=true;
                scenes.IsEnabled=true;silence.IsEnabled=true;
                autoCut.IsEnabled=true;
                abort.IsEnabled=false;busy.IsVisible=false;
            }
        }

        abort.Click+=(_,_)=>_smartEditCancellation?.Cancel();
        silence.Click+=async(_,_)=>await AnalyzeAsync(token=>
        {
            status.Text="FFmpeg is scanning selected clip audio for silence…";
            return SmartEditingService.DetectSilenceAsync(analysisClip,media,
                Read(threshold,-75,-15,"Noise threshold"),
                Read(duration,.1,5,"Minimum silence"),
                Read(handles,0,1,"Silence padding"),
                _project.FrameRate,token);
        });
        scenes.Click+=async(_,_)=>await AnalyzeAsync(token=>
        {
            status.Text="FFmpeg is scanning for visual scene changes…";
            return SmartEditingService.DetectScenesAsync(analysisClip,media,
                Read(sceneThreshold,.1,.9,"Scene threshold"),
                _project.FrameRate,token);
        });
        import.Click+=async(_,_)=>
        {
            if(busyFlag)return;
            try
            {
                var files=await StorageProvider.OpenFilePickerAsync(
                    new FilePickerOpenOptions
                    {
                        Title="Choose source-local SRT transcript",
                        AllowMultiple=false,
                        FileTypeFilter=new[]
                        {
                            new FilePickerFileType("SubRip transcript")
                                {Patterns=new[]{"*.srt"}}
                        }
                    });
                var path=files.FirstOrDefault()?.TryGetLocalPath();
                if(path is null)return;
                if(new FileInfo(path).Length>8*1024*1024)
                    throw new InvalidDataException("Transcript must be under 8 MiB.");
                var cues=CaptionService.ParseSrt(await File.ReadAllTextAsync(path));
                if(Stale())throw new InvalidOperationException(
                    "Source selection changed.");
                Show(SmartEditingService.Transcript(cues,selected.Duration));
                Filter();
                status.Text="Imported timed transcript. Select passages to keep.";
            }
            catch(Exception ex)
            {
                DiagnosticsLog.Write("Transcript import failed",ex);
                status.Text="Transcript import failed: "+ex.Message;
            }
        };
        transcribe.Click+=async(_,_)=>
        {
            if(!media.HasAudio)
            {
                status.Text="The source has no audio track.";return;
            }
            var exe=await StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title="Choose installed whisper.cpp whisper-cli.exe",
                    AllowMultiple=false,
                    FileTypeFilter=new[]
                    {
                        new FilePickerFileType("Executable"){Patterns=new[]{"*.exe"}}
                    }
                });
            var tool=exe.FirstOrDefault()?.TryGetLocalPath();
            if(tool is null)return;
            var models=await StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title="Choose a GGML whisper model",
                    AllowMultiple=false,
                    FileTypeFilter=new[]
                    {
                        new FilePickerFileType("GGML model"){Patterns=new[]{"*.bin"}}
                    }
                });
            var model=models.FirstOrDefault()?.TryGetLocalPath();
            if(model is null)return;
            await AnalyzeAsync(async token=>
            {
                var p=new Progress<string>(message=>status.Text=message);
                var cues=await LocalTranscriptionService.TranscribeAsync(
                    analysisClip,media,tool,model,p,token);
                return SmartEditingService.Transcript(cues,selected.Duration);
            });
        };
        void CreateRoughCut(bool allRanges)
        {
            try
            {
                if(busyFlag || Stale())
                    throw new InvalidOperationException(
                        "Analysis is running or source sequence changed.");
                var selectedRanges=current.Where(x=>allRanges ||
                        x.Choice.IsChecked==true)
                    .Select(x=>x.Range).ToArray();
                if(selectedRanges.Length==0)
                    throw new InvalidOperationException("Select at least one range.");
                // Silence detection already pads voiced windows; avoid
                // accidentally adding the requested handles twice.
                var alreadyPadded=current.Count>0 &&
                    current.All(x=>x.Range.Label=="Speech / sound");
                var editHandles=alreadyPadded ? 0 :
                    Read(handles,0,1,"Edit handles");
                var merged=SmartEditingService.Merge(selectedRanges,
                    selected.Duration,_project.FrameRate,editHandles);
                if(merged.Count>500)
                    throw new InvalidOperationException("Reduce selection to at most 500 cuts.");
                var created=SmartEditingService.Assemble(_project,
                    originSequence,sourceId,merged,
                    "AI Rough Cut "+(_project.Sequences.Count+1).ToString("00"));
                SwitchToSequence(created.Id);
                status.Text=$"Created {created.Name}: {merged.Count} ranges. " +
                    "Review cuts before export.";
                SetStatus(status.Text);
                window.Close();
            }
            catch(Exception ex)
            {
                DiagnosticsLog.Write("Assisted rough cut failed",ex);
                status.Text="Cannot build rough cut: "+ex.Message;
            }
        }
        create.Click+=(_,_)=>CreateRoughCut(false);
        autoCut.Click+=async(_,_)=>
        {
            if(!media.HasAudio)
            {
                status.Text="An automatic speech rough cut requires source audio.";
                return;
            }
            var success=await AnalyzeAsync(token=>
            {
                status.Text="Detecting speech regions for an automatic rough cut…";
                return SmartEditingService.DetectSilenceAsync(analysisClip,media,
                    Read(threshold,-75,-15,"Noise threshold"),
                    Read(duration,.1,5,"Minimum silence"),
                    Read(handles,0,1,"Silence padding"),
                    _project.FrameRate,token);
            });
            if(success && current.Count>0 && !Stale())
                CreateRoughCut(true);
        };
        window.Closing+=(_,_)=>_smartEditCancellation?.Cancel();
        window.Closed+=(_,_)=>
        {
            _smartEditWindow=null;
            _smartEditCancellation?.Cancel();
            _smartEditCancellation=null;
        };
        window.Content=new ScrollViewer{Content=root};
        window.Show(this);
    }
}
