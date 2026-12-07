using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private Window? _mediaIngestWindow;
    private CancellationTokenSource? _mediaIngestCancellation;

    private void RefreshAfterMediaSourceSwitch()
    {
        // The original and the conformed source must never share decoded
        // stills or smart-render cache tiles after a path change.
        _timelineMediaCache.Clear();
        _stillCache.Clear();
        CancelRenderCachePlanning();
        _renderCache.ResetProject();
        _lastCachePlaybackTile = -1;
        // ProjectMediaChanged has already refreshed the source list by
        // identity. Do not rebind it again after a batch or reset marks.
        RestoreSavedPrerenderRegions();
        RequestRenderCacheSchedule();
        Timeline.Refresh();
        QueueStillPreview();
    }

    private void MediaIngest_Click(object? sender,RoutedEventArgs e)
    {
        if(_mediaIngestWindow is not null)
        {
            _mediaIngestWindow.Activate();return;
        }
        var selected=SelectedMediaAssets().ToArray();
        if(selected.Length==0)
        {
            SetStatus("Select media in the Media Bin before opening Ingest & Conform.");
            return;
        }
        var originProject=_project;
        var window=new Window
        {
            Title="Professional Media Ingest & Conform — CrypticVideo",
            Width=870,Height=730,MinWidth=640,MinHeight=480,
            Background=Brush.Parse("#171B24"),
            WindowStartupLocation=WindowStartupLocation.CenterOwner
        };
        _mediaIngestWindow=window;
        var root=new StackPanel{Spacing=11,Margin=new Thickness(18)};
        root.Children.Add(new TextBlock
        {
            Text="MEDIA INGEST & CONFORM",FontSize=18,
            FontWeight=FontWeight.Bold,Foreground=Brush.Parse("#E8F2FF")
        });
        root.Children.Add(new TextBlock
        {
            Text=$"{selected.Length} selected item(s). Analyse original footage " +
                "and optionally create lossless constant-frame-rate / 48 kHz " +
                "editing copies. Original camera files are never modified or deleted.",
            TextWrapping=TextWrapping.Wrap,Foreground=Brush.Parse("#C8D9EF")
        });
        var report=new TextBox
        {
            IsReadOnly=true,AcceptsReturn=true,TextWrapping=TextWrapping.Wrap,
            MinHeight=280,MaxHeight=350,
            Text="Select Analyse source(s) for codecs, timestamps, rotation, " +
                "audio channels, timecode, colour and VFR warnings."
        };
        root.Children.Add(report);
        var analysis=new Button{Content="Analyse selected source(s)"};
        var fps=new ComboBox
        {
            ItemsSource=new[]{"24 fps","25 fps","30 fps","60 fps"},
            SelectedIndex=2,MinWidth=110
        };
        var includeVideo=new CheckBox
        {
            Content="Conform video to constant frame rate (FFV1)",
            IsChecked=true
        };
        var includeAudio=new CheckBox
        {
            Content="Conform audio to 48 kHz stereo (FLAC)",
            IsChecked=true
        };
        var risky=new CheckBox
        {
            Content="Only conform files with detected compatibility warnings",
            IsChecked=false
        };
        var settings=new StackPanel{Spacing=7};
        settings.Children.Add(new TextBlock
        {
            Text="EDITING-COPY SETTINGS",Foreground=Brush.Parse("#C5D8F4"),
            FontWeight=FontWeight.SemiBold
        });
        var fpsRow=new StackPanel{Orientation=Orientation.Horizontal,Spacing=8};
        fpsRow.Children.Add(new TextBlock
        {
            Text="Target video rate:",VerticalAlignment=VerticalAlignment.Center,
            Foreground=Brush.Parse("#CBDAED")
        });
        fpsRow.Children.Add(fps);settings.Children.Add(fpsRow);
        settings.Children.Add(includeVideo);
        settings.Children.Add(includeAudio);
        settings.Children.Add(risky);
        root.Children.Add(settings);

        var progress=new ProgressBar{IsIndeterminate=false,Minimum=0,Maximum=100,Height=9};
        root.Children.Add(progress);
        var status=new TextBlock{Text="Ready.",TextWrapping=TextWrapping.Wrap,
            Foreground=Brush.Parse("#BDDFF7")};
        root.Children.Add(status);
        var actions=new WrapPanel{Orientation=Orientation.Horizontal};
        var conform=new Button{Content="Conform selected to folder…",Margin=new Thickness(0,0,8,5)};
        var original=new Button{Content="Use original source",Margin=new Thickness(0,0,8,5)};
        var useCopy=new Button{Content="Use existing conformed copy",Margin=new Thickness(0,0,8,5)};
        var cancel=new Button{Content="Close",Margin=new Thickness(0,0,8,5)};
        actions.Children.Add(analysis);actions.Children.Add(conform);
        actions.Children.Add(original);actions.Children.Add(useCopy);
        actions.Children.Add(cancel);root.Children.Add(actions);
        root.Children.Add(new TextBlock
        {
            Text="Conforming requires disk space and may create large FFV1 files. " +
                "Conformed media is validated before activation. Colour-critical " +
                "HDR/high-bit-depth footage and still images are kept as originals. " +
                "VFR timestamps are resampled to CFR; inspect cuts and long-form sync.",
            TextWrapping=TextWrapping.Wrap,FontSize=11,
            Foreground=Brush.Parse("#AABFD9")
        });

        bool busy=false;
        void SetBusy(bool value)
        {
            busy=value;analysis.IsEnabled=!value;conform.IsEnabled=!value;
            original.IsEnabled=!value;useCopy.IsEnabled=!value;
            fps.IsEnabled=!value;includeVideo.IsEnabled=!value;
            includeAudio.IsEnabled=!value;risky.IsEnabled=!value;
            cancel.Content=value?"Cancel operation":"Close";
        }
        async Task RunAsync(Func<CancellationToken,Task> work)
        {
            if(busy)return;
            SetBusy(true);
            using var cts=new CancellationTokenSource();
            _mediaIngestCancellation=cts;
            try
            {
                await work(cts.Token);
            }
            catch(OperationCanceledException)
            {
                status.Text="Operation canceled. Original media unchanged.";
            }
            catch(Exception ex)
            {
                DiagnosticsLog.Write("Media ingest/conform failed",ex);
                status.Text="Ingest/conform error: "+ex.Message;
            }
            finally
            {
                _mediaIngestCancellation=null;SetBusy(false);
            }
        }
        cancel.Click+=(_,_)=>{if(busy)_mediaIngestCancellation?.Cancel();else window.Close();};
        window.Closing+=(_,e)=>
        {
            if(busy)
            {
                e.Cancel=true;
                _mediaIngestCancellation?.Cancel();
            }
        };
        window.Closed+=(_,_)=>_mediaIngestWindow=null;
        analysis.Click+=async(_,_)=>await RunAsync(async token=>
        {
            var lines=new List<string>();
            var n=0;
            foreach(var asset in selected)
            {
                token.ThrowIfCancellationRequested();
                if(!ReferenceEquals(originProject,_project))
                    throw new InvalidOperationException("Project changed during analysis.");
                var path=string.IsNullOrEmpty(asset.OriginalFilePath)
                    ?asset.FilePath:asset.OriginalFilePath;
                status.Text="Inspecting "+asset.Name;
                try
                {
                    var info=await MediaIngestService.InspectAsync(path,token);
                    lines.Add(info.Describe());
                }
                catch(OperationCanceledException){throw;}
                catch(Exception ex){lines.Add(asset.Name+": "+ex.Message);}
                n++;
                progress.Value=n*100d/selected.Length;
                report.Text=string.Join("\n\n────────────────────\n\n",lines);
            }
            status.Text=$"Inspected {n} source(s). Review VFR and compatibility warnings.";
        });

        conform.Click+=async(_,_)=>
        {
            if(busy)return;
            var folders=await StorageProvider.OpenFolderPickerAsync(
                new FolderPickerOpenOptions
                {
                    Title="Choose folder for editing-friendly conformed copies",
                    AllowMultiple=false
                });
            var folder=folders.FirstOrDefault()?.TryGetLocalPath();
            if(string.IsNullOrEmpty(folder))return;
            await RunAsync(async token=>
            {
                var targetFps=new[]{24d,25d,30d,60d}[
                    Math.Clamp(fps.SelectedIndex,0,3)];
                var options=new MediaConformOptions(targetFps,
                    includeVideo.IsChecked==true,includeAudio.IsChecked==true);
                var changed=0;var skipped=0;var errors=new List<string>();
                var ready=new List<(MediaAsset Existing, MediaAsset Probe,
                    string Source, string Output, MediaSourceFileStamp Stamp)>();
                try
                {
                for(var i=0;i<selected.Length;i++)
                {
                    token.ThrowIfCancellationRequested();
                    if(!ReferenceEquals(originProject,_project))
                        throw new InvalidOperationException("Project changed during conform.");
                    var snapshot=selected[i];
                    var current=originProject.Media.FirstOrDefault(m=>m.Id==snapshot.Id);
                    if(current is null){skipped++;continue;}
                    try
                    {
                        var source=string.IsNullOrEmpty(current.OriginalFilePath)
                            ?current.FilePath:current.OriginalFilePath;
                        if(risky.IsChecked==true)
                        {
                            var check=await MediaIngestService.InspectAsync(source,token);
                            if(check.Issues.Count==0){skipped++;continue;}
                        }
                        var index=i;
                        var progressForFile=new Progress<MediaConformProgress>(p=>
                        {
                            progress.Value=(index+p.Fraction)*100d/selected.Length;
                            status.Text=p.Description+
                                $" ({index+1}/{selected.Length})";
                        });
                        var output=await MediaIngestService.ConformAsync(current,
                            folder,options,progressForFile,token);
                        var stamp=MediaSourceFileStamp.Capture(output);
                        var probed=await FfmpegMediaService.ProbeAsync(output,token);
                        if(!stamp.Matches(probed.FilePath)) throw new IOException("Conformed output changed while probing.");
                        if(!MediaIngestService.Compatible(originProject,current,
                            probed,out var reason))
                        {
                            errors.Add(current.Name+": "+reason);
                            try { File.Delete(output); File.Delete(output+".json"); }
                            catch(IOException) { } catch(UnauthorizedAccessException) { }
                            continue;
                        }
                        ready.Add((current,probed,source,output,stamp));
                    }
                    catch(OperationCanceledException){throw;}
                    catch(Exception ex)
                    {
                        errors.Add(snapshot.Name+": "+ex.Message);
                        DiagnosticsLog.Write("Media conform failed",ex);
                    }
                    progress.Value=(i+1)*100d/selected.Length;
                }
                // Apply only after every source has finished. Canceling
                // a batch never partially changes the current project.
                token.ThrowIfCancellationRequested();
                if(!ReferenceEquals(originProject,_project))
                    throw new InvalidOperationException("Project changed before batch commit.");
                }
                catch
                {
                    // Nothing has been activated yet. Remove only files
                    // created by this canceled/failed batch, never originals.
                    foreach(var item in ready)
                    {
                        try { File.Delete(item.Output); File.Delete(item.Output+".json"); }
                        catch(IOException) { } catch(UnauthorizedAccessException) { }
                    }
                    throw;
                }
                var removedHistory=0;
                var invalidatedAudio=0;
                foreach(var item in ready)
                {
                    var latest=originProject.Media.FirstOrDefault(a=>a.Id==item.Existing.Id);
                    if(!ReferenceEquals(latest,item.Existing))
                    {
                        errors.Add(item.Existing.Name+": project asset changed; " +
                            "conformed file remains on disk but wasn't activated.");
                        continue;
                    }
                    if(!item.Stamp.Matches(item.Probe.FilePath) ||
                        MediaLibraryService.HasConflictingPath(originProject,item.Existing,item.Probe.FilePath))
                    { errors.Add(item.Existing.Name+": destination changed or is already imported."); continue; }
                    if(!MediaIngestService.Compatible(originProject,item.Existing,item.Probe,out var latestProblem))
                    { errors.Add(item.Existing.Name+": "+latestProblem); continue; }
                    try
                    {
                        var active=MediaIngestService.WithActivePath(item.Existing,
                            item.Probe,item.Source,item.Output);
                        var result=PublishMediaSourceSwitch(item.Existing,active);
                        removedHistory+=result.RemovedHistory;
                        invalidatedAudio+=result.InvalidatedAudio;
                        changed++;
                    }
                    catch(InvalidOperationException ex) { errors.Add(item.Existing.Name+": "+ex.Message); }
                }
                if(changed>0) RefreshAfterMediaSourceSwitch();
                status.Text=$"Activated {changed} conformed editing copy/copies; " +
                    $"{skipped} skipped, {errors.Count} error(s)." +
                    (errors.Count>0?" "+errors[0]:"") + SourceSwitchNotice(removedHistory,invalidatedAudio);
                report.Text+= "\n\n"+status.Text;
                SetStatus(status.Text);
            });
        };

        async Task SwitchAsync(bool conformed)
        {
            await RunAsync(async token=>
            {
                if(!ReferenceEquals(originProject,_project))
                    throw new InvalidOperationException("Project changed; reopen Ingest & Conform.");
                var changed=0;
                var removedHistory=0;
                var invalidatedAudio=0;
                var errors=new List<string>();
                foreach(var snapshot in selected)
                {
                    token.ThrowIfCancellationRequested();
                    var current=originProject.Media.FirstOrDefault(m=>m.Id==snapshot.Id);
                    if(current is null)continue;
                    var target=conformed?current.ConformedFilePath:current.OriginalFilePath;
                    if(string.IsNullOrEmpty(target))
                    {
                        errors.Add(current.Name+": no saved "+
                            (conformed?"conformed":"original")+" path.");continue;
                    }
                    if(string.Equals(current.FilePath,target,StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        var stamp=MediaSourceFileStamp.Capture(target);
                        var probe=await FfmpegMediaService.ProbeAsync(target,token);
                        token.ThrowIfCancellationRequested();
                        if(!ReferenceEquals(originProject,_project) || !originProject.Media.Contains(current) ||
                            !stamp.Matches(probe.FilePath) ||
                            MediaLibraryService.HasConflictingPath(originProject,current,probe.FilePath))
                        { errors.Add(current.Name+": source or destination changed while probing."); continue; }
                        if(!MediaIngestService.Compatible(originProject,current,
                            probe,out var problem))
                        {
                            errors.Add(current.Name+": "+problem);continue;
                        }
                        var updated=MediaIngestService.WithActivePath(current,probe,
                            current.OriginalFilePath,current.ConformedFilePath);
                        var result=PublishMediaSourceSwitch(current,updated);
                        removedHistory+=result.RemovedHistory;
                        invalidatedAudio+=result.InvalidatedAudio;
                        changed++;
                    }
                    catch(OperationCanceledException){throw;}
                    catch(Exception ex){errors.Add(current.Name+": "+ex.Message);}
                }
                if(changed>0) RefreshAfterMediaSourceSwitch();
                status.Text=$"Switched {changed} source(s) to "+
                    (conformed?"conformed copies":"original footage")+
                    (errors.Count>0?$"; {errors.Count} issue(s): {errors[0]}":".") + SourceSwitchNotice(removedHistory,invalidatedAudio);
                SetStatus(status.Text);
            });
        }
        original.Click+=async(_,_)=>await SwitchAsync(false);
        useCopy.Click+=async(_,_)=>await SwitchAsync(true);
        window.Content=new ScrollViewer{Content=root};
        window.Show(this);
    }
}
