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
            selected.TimeRemap.Enabled || media.IsMissing || media.IsStillImage ||
            selected.MulticamGroupId.Length > 0 || (!media.HasAudio && !media.HasVideo))
        {
            SetStatus("Select an ordinary audio/video clip first. " +
                "Nested, still and speed-remapped sources are not supported.");
            return;
        }
        var originProject=_project;
        var originSequence=_project.ActiveSequenceId;
        var sourceId=selected.Id;
        AssistedSourceGuard.Snapshot sourceGuard;
        try { sourceGuard = new AssistedSourceGuard.Snapshot(_project, _project.ActiveSequence, selected); }
        catch (Exception ex) { SetStatus("Cannot analyze source group: " + ex.Message); return; }
        // Freeze source timing before any asynchronous analysis starts.
        var analysisClip=selected.Copy(selected.Start,selected.Duration,selected.SourceIn);
        var originalMediaPath=media.FilePath;
        var originalSettings=media.SourceSettings;
        var originalStamp=IntelligentMediaSearch.TryStamp(media);
        if(originalStamp is null) { SetStatus("Cannot verify source recording."); return; }
        var originalFps=_project.FrameRate;
        var closed=false;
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
        var autoCut=new Button{Content="Suggest speech rough cut"};
        sourceRow.Children.Add(import); sourceRow.Children.Add(transcribe);
        sourceRow.Children.Add(silence); sourceRow.Children.Add(scenes);
        sourceRow.Children.Add(autoCut);
        root.Children.Add(sourceRow);
        var assistedRow=new WrapPanel{Orientation=Orientation.Horizontal};
        var useTranscript=new Button{Content="Use saved / indexed transcript"};
        var speech=new Button{Content="Suggest neural speech cut"};
        var footage=new Button{Content="Find matching footage"};
        var reframe=new Button{Content="Track and reframe source clip"};
        var autoReframe=new Button{Content="Detect subject and reframe"};
        foreach(var button in new[]{useTranscript,speech,footage,reframe,autoReframe}) assistedRow.Children.Add(button);
        root.Children.Add(assistedRow);
        var speaker=new TextBox{Watermark="Speaker label (exact, optional)"};
        var semantic=new CheckBox{Content="Use configured local CLIP model for footage",IsChecked=true};
        var footageLength=new TextBox{Text="3",Width=70};
        var footageOptions=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        footageOptions.Children.Add(semantic);
        footageOptions.Children.Add(new TextBlock{Text="Footage seconds",VerticalAlignment=VerticalAlignment.Center});
        footageOptions.Children.Add(footageLength);
        root.Children.Add(footageOptions);
        root.Children.Add(speaker);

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
        var search=new TextBox{Watermark="Transcript / visual analysis query"};
        root.Children.Add(search);
        var resultFilter=new TextBox{Watermark="Filter reviewed results (does not change analysis query)"};
        root.Children.Add(resultFilter);
        var list=new StackPanel{Spacing=4};
        var scroller=new ScrollViewer{Content=list,Height=340};
        root.Children.Add(scroller);
        var selectionRow=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        var all=new Button{Content="Select all visible"};
        var none=new Button{Content="Select none"};
        var matches=new Button{Content="Keep visible only"};
        var create=new Button{Content="Create rough-cut sequence from selected ranges",IsEnabled=false};
        var abort=new Button{Content="Cancel analysis",IsEnabled=false};
        selectionRow.Children.Add(all);selectionRow.Children.Add(none);
        selectionRow.Children.Add(matches);selectionRow.Children.Add(abort);
        root.Children.Add(selectionRow);
        var selectionSummary=new TextBlock{Text="0 visible selected • 0 hidden selected",TextWrapping=TextWrapping.Wrap};
        var acknowledgeHidden=new CheckBox{Content="Include the hidden selected ranges in this rough cut",IsVisible=false};
        root.Children.Add(selectionSummary);
        root.Children.Add(acknowledgeHidden);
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
        var speakerIsolation=false;
        var busyFlag=false;
        var picking=false;
        var resultsWithinLimit=false;
        var updatingSelection=false;
        bool Stale() => closed || _closing || _loadingProject || !sourceGuard.Current(_project) || !ReferenceEquals(originProject,_project) ||
            _project.FrameRate!=originalFps || !ReferenceEquals(media.SourceSettings,originalSettings) ||
            !originalStamp.Value.Matches(media.FilePath) ||
            _project.ActiveSequenceId!=originSequence ||
            !originProject.Clips.Any(c=>c.Id==sourceId && c.MediaId==media.Id && c.MulticamGroupId.Length==0 &&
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
        (SmartEditRange Range, bool Selected, bool Visible)[] Choices() =>
            current.Select(x => (x.Range, x.Choice.IsChecked==true, x.Choice.IsVisible)).ToArray();
        void RefreshSelection(bool resetAcknowledgement)
        {
            if(updatingSelection)return;
            var counts=AssistedEditPlanning.SelectionCounts(Choices());
            updatingSelection=true;
            try
            {
                if(resetAcknowledgement || counts.Hidden==0)acknowledgeHidden.IsChecked=false;
                acknowledgeHidden.IsVisible=counts.Hidden>0;
                selectionSummary.Text=$"{counts.Visible} visible selected • {counts.Hidden} hidden selected";
                create.IsEnabled=!busyFlag && !picking && resultsWithinLimit &&
                    counts.Visible+counts.Hidden>0 &&
                    (counts.Hidden==0 || acknowledgeHidden.IsChecked==true);
            }
            finally { updatingSelection=false; }
        }
        void Show(IReadOnlyList<SmartEditRange> ranges, bool isolateSpeaker = false)
        {
            speakerIsolation=isolateSpeaker;
            updatingSelection=true;
            try
            {
                current.Clear();
                list.Children.Clear();
                resultsWithinLimit=ranges.Count is >0 and <=500;
                resultFilter.Text="";
                foreach(var range in ranges.Take(500))
                {
                    var choice=new CheckBox
                    {
                        IsChecked=true,
                        Content=$"{range.Start:0.000}–{range.End:0.000}  " +
                            (range.Label.Length>120 ? range.Label[..120]+"…" : range.Label),
                        Foreground=Brush.Parse("#DBE9F9")
                    };
                    choice.IsCheckedChanged+=(_,_)=>RefreshSelection(true);
                    current.Add((range,choice));
                    list.Children.Add(choice);
                }
                status.Text=$"{current.Count} ranges detected. Review and uncheck unwanted sections; then create your rough cut.";
                if(speakerIsolation) status.Text+=" Speaker isolation uses only complete frames inside selected evidence; handles are disabled and short words may be omitted.";
                if(ranges.Count>500)
                    status.Text+=" Display limited to 500; creation blocked. Narrow the source clip or query.";
            }
            finally { updatingSelection=false; }
            RefreshSelection(true);
        }
        void Filter()
        {
            if(updatingSelection)return;
            var query=resultFilter.Text?.Trim()??"";
            foreach(var (range,check) in current)
                check.IsVisible=query.Length==0 ||
                    range.Label.Contains(query,StringComparison.OrdinalIgnoreCase);
            RefreshSelection(true);
        }
        void SetSelection(Func<CheckBox,bool> select)
        {
            updatingSelection=true;
            try { foreach(var item in current)item.Choice.IsChecked=select(item.Choice); }
            finally { updatingSelection=false; }
            RefreshSelection(true);
        }
        resultFilter.TextChanged+=(_,_)=>Filter();
        acknowledgeHidden.IsCheckedChanged+=(_,_)=>RefreshSelection(false);
        all.Click+=(_,_)=>SetSelection(c=>c.IsVisible || c.IsChecked==true);
        none.Click+=(_,_)=>SetSelection(_=>false);
        matches.Click+=(_,_)=>SetSelection(c=>c.IsVisible);

        async Task<bool> AnalyzeAsync(Func<CancellationToken,Task<IReadOnlyList<SmartEditRange>>> job, bool isolateSpeaker = false)
        {
            if(busyFlag || picking || Stale()) { status.Text="Source changed. Reopen the workspace."; return false; }
            busyFlag=true;
            import.IsEnabled=false;transcribe.IsEnabled=false;
            scenes.IsEnabled=false;silence.IsEnabled=false;
            autoCut.IsEnabled=false;
            useTranscript.IsEnabled=speech.IsEnabled=footage.IsEnabled=reframe.IsEnabled=autoReframe.IsEnabled=create.IsEnabled=false;
            current.Clear(); list.Children.Clear(); resultsWithinLimit=false;
            RefreshSelection(true);
            abort.IsEnabled=true;busy.IsVisible=true;
            using var cancel=new CancellationTokenSource();
            _smartEditCancellation=cancel;
            try
            {
                var ranges=await job(cancel.Token);
                cancel.Token.ThrowIfCancellationRequested();
                if(Stale())throw new InvalidOperationException(
                    "Project or source sequence changed during analysis. Reopen the workspace.");
                Show(ranges, isolateSpeaker);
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
                useTranscript.IsEnabled=speech.IsEnabled=footage.IsEnabled=reframe.IsEnabled=autoReframe.IsEnabled=true;
                abort.IsEnabled=false;busy.IsVisible=false;
                RefreshSelection(false);
            }
        }

        abort.Click+=(_,_)=>_smartEditCancellation?.Cancel();

        async Task<SourceTranscript> ReadTranscript(CancellationToken token)
        {
            sourceGuard.RequireOriginalAudio();
            var snapshot=MediaLibraryService.Snapshot(media);
            var transcript=originalSettings.Transcript ??
                await Task.Run(()=>IntelligentMediaSearch.GeneratedTranscriptAsync(snapshot,token),token);
            if(transcript is null || !await Task.Run(()=>TranscriptEditingService.RecordingCurrent(snapshot,transcript),token))
                throw new InvalidOperationException("No current transcript. Analyze or import in Professional Transcript Editing first.");
            return transcript;
        }
        useTranscript.Click+=async(_,_) =>
        {
            var q=search.Text??""; var who=speaker.Text??"";
            await AnalyzeAsync(async token=>
            {
                var transcript=await ReadTranscript(token);
                return await Task.Run(()=>AssistedEditPlanning.Passages(transcript,analysisClip.SourceIn,analysisClip.Duration,q,who),token);
            }, !string.IsNullOrWhiteSpace(who));
        };
        speech.Click+=async(_,_)=>await AnalyzeAsync(async token=>
        {
            var transcript=await ReadTranscript(token);
            var padding=Read(handles,0,1,"Speech handles");
            return await Task.Run(()=>SmartEditingService.Merge(
                AssistedEditPlanning.Speech(transcript,analysisClip.SourceIn,analysisClip.Duration),
                analysisClip.Duration,originalFps,padding,.05)
                .Select(x=>x with { Label="Speech / sound" }).ToArray(),token);
        });
        footage.Click+=async(_,_)=>await AnalyzeAsync(async token=>
        {
            var q=search.Text?.Trim()??"";
            if(q.Length is <1 or >512) throw new ArgumentException("Enter a visual query of 1–512 characters.");
            var settings=MediaSearchPreferences.Load();
            var useSemantic=semantic.IsChecked==true;
            var seconds=Read(footageLength,.25,30,"Footage length");
            var snapshot=MediaLibraryService.Snapshot(media);
            return await Task.Run(async ()=>
            {
                (string Key,float[] Vector)? embedding=null;
                if(useSemantic)
                    embedding=await IntelligentMediaSearch.EmbedAsync(settings.Python,settings.Visual,q,token);
                var hits=await IntelligentMediaSearch.SearchAsync(new[]{snapshot},q,"visual",embedding,token,
                    perAssetLimit: 100, shotSeconds: seconds, sourceWindow: (analysisClip.SourceIn, analysisClip.SourceIn + analysisClip.Duration));
                return AssistedEditPlanning.Footage(hits.Where(IntelligentMediaSearch.HitCurrent),
                    analysisClip.SourceIn,analysisClip.Duration,seconds,30);
            },token);
        });
        reframe.Click+=async(_,_) =>
        {
            if(busyFlag || picking || Stale() || SelectedClip()?.Id!=sourceId)
            { status.Text="Select the original video clip before reframing."; return; }
            window.Close();
            await AutoReframeSelectedClipAsync();
        };
        autoReframe.Click+=async(_,_) =>
        {
            if(busyFlag || picking || Stale() || SelectedClip()?.Id!=sourceId)
            { status.Text="Select the original video clip before reframing."; return; }
            window.Close();
            await AutoReframeSelectedClipAsync(automaticSubject:true);
        };
        silence.Click+=async(_,_)=>await AnalyzeAsync(token=>
        {
            sourceGuard.RequireOriginalAudio();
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
            if(busyFlag || picking || Stale())return;
            picking=true;
            RefreshSelection(true);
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
            finally { picking=false; RefreshSelection(false); }
        };
        transcribe.Click+=async(_,_)=>
        {
            if(busyFlag || picking || Stale())return;
            if(!media.HasAudio)
            {
                status.Text="The source has no audio track.";return;
            }
            picking=true;
            RefreshSelection(true);
            try
            {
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
            picking=false;
            await AnalyzeAsync(async token=>
            {
                sourceGuard.RequireOriginalAudio();
                var p=new Progress<string>(message=>status.Text=message);
                var cues=await LocalTranscriptionService.TranscribeAsync(
                    analysisClip,media,tool,model,p,token);
                return SmartEditingService.Transcript(cues,selected.Duration);
            });
            }
            catch(Exception ex) { status.Text="Transcription setup failed: "+ex.Message; }
            finally { picking=false; RefreshSelection(false); }
        };
        void CreateRoughCut()
        {
            try
            {
                if(busyFlag || picking || !create.IsEnabled || Stale())
                    throw new InvalidOperationException(
                        "Analysis is running or source sequence changed.");
                var selectedRanges=AssistedEditPlanning.ReviewedSelection(Choices(),
                    acknowledgeHidden.IsChecked==true);
                if(selectedRanges.Length==0)
                    throw new InvalidOperationException("Select at least one range.");
                // Silence detection already pads voiced windows; avoid
                // accidentally adding the requested handles twice.
                var alreadyPadded=current.Count>0 &&
                    current.All(x=>x.Range.Label=="Speech / sound");
                var editHandles=alreadyPadded || speakerIsolation ? 0 :
                    Read(handles,0,1,"Edit handles");
                var merged=speakerIsolation
                    ? AssistedEditPlanning.SpeakerFrames(selectedRanges,selected.Duration,_project.FrameRate)
                    : SmartEditingService.PlanFrames(selectedRanges,selected.Duration,_project.FrameRate,editHandles);
                if(merged.Length==0)
                    throw new InvalidOperationException("No complete frames fit the selected ranges. Speaker isolation cannot retain subframe words without including adjacent speech.");
                if(merged.Length>500)
                    throw new InvalidOperationException("Reduce selection to at most 500 cuts.");
                var created=SmartEditingService.AssembleFrames(_project,
                    originSequence,sourceId,merged,
                    "AI Rough Cut "+(_project.Sequences.Count+1).ToString("00"));
                MarkDirty();
                SwitchToSequence(created.Id);
                status.Text=$"Created {created.Name}: {merged.Length} ranges. " +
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
        create.Click+=(_,_)=>CreateRoughCut();
        autoCut.Click+=async(_,_)=>
        {
            if(!media.HasAudio)
            {
                status.Text="An automatic speech rough cut requires source audio.";
                return;
            }
            var success=await AnalyzeAsync(token=>
            {
                sourceGuard.RequireOriginalAudio();
                status.Text="Detecting speech regions for an automatic rough cut…";
                return SmartEditingService.DetectSilenceAsync(analysisClip,media,
                    Read(threshold,-75,-15,"Noise threshold"),
                    Read(duration,.1,5,"Minimum silence"),
                    Read(handles,0,1,"Silence padding"),
                    _project.FrameRate,token);
            });
            if(success && current.Count>0 && !Stale())
                status.Text+=" Review the proposed speech cut and choose Create to apply.";
        };
        window.Closing+=(_,_)=> { closed=true; _smartEditCancellation?.Cancel(); };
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
