using Avalonia.Platform.Storage;
using CrypticVideo.Controls;
using CrypticVideo.Inspector;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>
/// The editor's side of masks: the viewer overlay that draws and drags the
/// active mask, the motion-tracking job, and the shared
/// <see cref="MaskSelection"/>. The inspector's <see cref="MaskPanel"/>
/// edits the masks themselves.
/// </summary>
public partial class MainWindow
{
    private MaskOverlay? _maskOverlay;
    private readonly MaskSelection _maskSelection = new();
    private CancellationTokenSource? _maskTrackingCancellation;

    MaskSelection IClipEditHost.MaskSelection => _maskSelection;
    bool IClipEditHost.IsTrackingMask => (_maskTrackingCancellation is not null || _reframeCancellation is not null);
    Task IClipEditHost.TrackMaskAsync(bool backwards) => TrackMaskAsync(backwards);
    Task IClipEditHost.IsolateSubjectAsync() => IsolateSubjectAsync();
    Task IClipEditHost.RotoscopeSubjectAsync() => IsolateSubjectAsync(temporal:true);
    Task IClipEditHost.DenseSubjectAsync() => IsolateSubjectAsync(temporal:true,dense:true);
    Task IClipEditHost.ConfigureSubjectModelAsync() => ConfigureSubjectModelAsync();
    void IClipEditHost.CancelMaskTracking()
    {
        _maskTrackingCancellation?.Cancel();
        _reframeCancellation?.Cancel();
    }
    void IClipEditHost.RefreshMaskOverlay() => UpdateMaskOverlay();

    private ClipMask? SelectedMask(TimelineClip? clip = null) =>
        _maskSelection.MaskOf(clip ?? SelectedClip());

    private void UpdateMaskOverlay(TimelineClip? clip = null)
    {
        if (_maskOverlay is null) return;
        clip ??= SelectedClip();
        if (clip is not { IsAudio: false })
        {
            _maskOverlay.Show(null, 0, false);
            return;
        }
        var mask = SelectedMask(clip);
        if(mask?.DenseMatte is not null){_maskOverlay.Show(null,0,false);_maskOverlay.IsHitTestVisible=false;return;}
        var local = ClipRelativeTime(clip);
        var (w,h) = _project.SequenceSettings.FitWithin(FfmpegMediaService.PreviewWidth,FfmpegMediaService.PreviewHeight);
        var raster = MaskGeometry.RasterSize(clip.Fit,MaskGeometry.SourceAspect(_project,clip,(double)w/h),w,h);
        var affine = MaskGeometry.AffineAt(clip,local);
        var canvasMask = clip.IsAdjustmentLayer || mask?.Application == MaskApplication.CornerPin;
        _maskOverlay.TessellationPixels = Math.Max(_project.SequenceSettings.Width,_project.SequenceSettings.Height);
        _maskOverlay.RasterWidth = canvasMask ? 1 : raster.Width/w;
        _maskOverlay.RasterHeight = canvasMask ? 1 : raster.Height/h;
        _maskOverlay.Zoom = canvasMask ? 1 : affine.Zoom;
        _maskOverlay.Rotation = canvasMask ? 0 : affine.Rotation;
        _maskOverlay.OffsetX = canvasMask ? 0 : affine.X/w;
        _maskOverlay.OffsetY = canvasMask ? 0 : affine.Y/h;
        _maskOverlay.TrackingSample = MaskTrackingReports.Get(mask,_project)?.At(local);
        _maskOverlay.Show(mask, local,
            !_project.LockedTracks[clip.TrackIndex] &&
            _maskTrackingCancellation is null && _reframeCancellation is null && mask is not null &&
            (mask.Application != MaskApplication.CornerPin || CornerPinFilter.NeutralTarget(clip)));
        // Transform mode and key-colour sampling own the viewer pointer.
        _maskOverlay.IsHitTestVisible =
            _maskOverlay.Editable && !_viewerTransformEnabled && !_viewerMotionPathEnabled &&
            _keyColorPicker?.Active != true;
    }

    private void ConfigureMaskOverlay()
    {
        if (_maskOverlay is null) return;
        _maskOverlay.EditStarted += () =>
        {
            PausePlayback();
            BeginEdit();
        };
        _maskOverlay.Edited += (x, y, width, height) =>
        {
            var clip = SelectedClip();
            if (clip is null || _project.LockedTracks[clip.TrackIndex]) return;
            var index = clip.Masks.FindIndex(m => m.Id == _maskSelection.MaskId);
            if (index < 0) return;
            var mask = clip.Masks[index].PlaceAt(ClipRelativeTime(clip), x, y) with
            {
                Width = width, Height = height
            };
            if (mask.Track is { Count: > ClipMask.MaxTrackingPoints })
                mask = mask with { Track = MaskMotionTracker.Simplify(mask.Track, ClipMask.MaxTrackingPoints) };
            clip.Masks[index] = mask;
            MarkDirty();
            _stillCache.Clear();
            UpdateMaskOverlay(clip);
            QueueEffectRefresh(clip);
        };
        _maskOverlay.VertexSelected += vertex =>
        {
            _maskSelection.Vertex = vertex;
            // Do not rebuild the overlay during a captured pointer drag.
        };
        _maskOverlay.VertexEdited += (vertex, x, y) =>
        {
            var clip = SelectedClip();
            if (clip is null || _project.LockedTracks[clip.TrackIndex]) return;
            var index = clip.Masks.FindIndex(m => m.Id == _maskSelection.MaskId);
            if (index < 0 || clip.Masks[index].Shape != ClipMaskShape.Polygon) return;
            try
            {
                var current=clip.Masks[index];
                if(current.Application==MaskApplication.CornerPin && !CornerPinFilter.NeutralTarget(clip))return;
                var next=current.Application==MaskApplication.CornerPin
                    ? CornerPinFilter.EditCorner(current,ClipRelativeTime(clip),vertex,x,y,clip.Duration)
                    : current.PlaceVertexAt(ClipRelativeTime(clip),vertex,x,y);
                if(!ClipMask.IsValid(next,clip.Duration))throw new InvalidOperationException("Invalid mask edit.");
                clip.Masks[index]=next;
                _maskSelection.Vertex = vertex;
                MarkDirty();
                _stillCache.Clear();
                UpdateMaskOverlay(clip);
                QueueEffectRefresh(clip);
            }
            catch (InvalidOperationException ex)
            {
                SetStatus(ex.Message);
            }
        };
        _maskOverlay.TangentEdited += (vertex, incoming, x, y) =>
        {
            var clip = SelectedClip();
            if (clip is null || _project.LockedTracks[clip.TrackIndex]) return;
            var index = clip.Masks.FindIndex(m => m.Id == _maskSelection.MaskId);
            if (index < 0 || clip.Masks[index].Shape != ClipMaskShape.Polygon ||
                clip.Masks[index].Application==MaskApplication.CornerPin) return;
            try
            {
                clip.Masks[index] = clip.Masks[index].EditVertexAt(ClipRelativeTime(clip),vertex,v =>
                    incoming ? v with { InX=x, InY=y } : v with { OutX=x, OutY=y });
                MarkDirty();
                _stillCache.Clear();
                UpdateMaskOverlay(clip);
                QueueEffectRefresh(clip);
            }
            catch (InvalidOperationException ex) { SetStatus(ex.Message); }
        };
        _maskOverlay.EditFinished += () =>
        {
            CommitEdit();
            UpdateInspector();
        };
    }

    private async Task<SubjectModelSettings?> PickSubjectModelAsync(CancellationToken token)
    {
        var picked=await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
            Title="Choose a trusted self-contained local U²-Net ONNX model (320×320 RGB)",
            AllowMultiple=false,
            FileTypeFilter=new[]{new FilePickerFileType("ONNX model"){Patterns=new[]{"*.onnx"}}}
        });
        var path=picked.FirstOrDefault()?.TryGetLocalPath();
        if(string.IsNullOrWhiteSpace(path))return null;
        token.ThrowIfCancellationRequested();
        SetStatus("Validating local ONNX model and memory requirements…");
        var model=await SubjectModelCache.ValidateAsync(path,token);
        token.ThrowIfCancellationRequested();
        SubjectModelPreferences.Save(model);
        SetStatus("Validated subject model: "+System.IO.Path.GetFileName(model.Path));
        return model;
    }

    private async Task ConfigureSubjectModelAsync()
    {
        if((_maskTrackingCancellation is not null || _reframeCancellation is not null))return;
        using var cancellation=new CancellationTokenSource();
        _maskTrackingCancellation=cancellation;
        UpdateInspector();
        try {await PickSubjectModelAsync(cancellation.Token);}
        catch(OperationCanceledException){SetStatus("Model validation cancelled.");}
        catch(Exception ex){SetStatus("Model validation failed: "+ex.Message);}
        finally
        {
            if(ReferenceEquals(_maskTrackingCancellation,cancellation))_maskTrackingCancellation=null;
            UpdateInspector();
        }
    }

    private async Task IsolateSubjectAsync(bool temporal=false,bool dense=false)
    {
        var project=_project;
        var clip=SelectedClip();
        if(clip is null || clip.IsAudio || clip.IsAdjustmentLayer ||
            clip.Title is not null || !string.IsNullOrEmpty(clip.SourceSequenceId) ||
            clip.TimeRemap.Enabled || clip.Stabilization.Enabled || project.LockedTracks[clip.TrackIndex] ||
            clip.Masks.Count>=ClipMask.MaxPerClip || (_maskTrackingCancellation is not null || _reframeCancellation is not null))
        {
            SetStatus("Select an unlocked source clip with a free mask slot and no time remapping or stabilization.");
            return;
        }
        var asset=project.Media.FirstOrDefault(a=>a.Id==clip.MediaId && a.HasVideo);
        if(asset is null) { SetStatus("No video source to isolate.");return; }
        var sourceIn=clip.SourceIn;var duration=clip.Duration;
        var rate=project.SequenceSettings.FrameRate;
        if(temporal && ((!dense && asset.IsStillImage) || duration>SubjectRotoscopeService.MaxSeconds))
        {SetStatus("AI roto requires video of up to 120 seconds; split longer shots first.");return;}
        var request = new MaskGeometry.AnalysisRequest(project,clip,asset);
        var time=asset.IsStillImage?0:sourceIn+Math.Min(ClipRelativeTime(clip),
            Math.Max(0,duration-1.0/project.FrameRate));
        try
        {
            bool Current()=>request.Current(_project) && clip.Masks.Count<ClipMask.MaxPerClip;
            if(!Current() || (_maskTrackingCancellation is not null || _reframeCancellation is not null)) return;
            PausePlayback();
            using var cancellation=new CancellationTokenSource();
            _maskTrackingCancellation=cancellation;
            UpdateInspector();
            try
            {
                var model=SubjectModelPreferences.Load()??await PickSubjectModelAsync(cancellation.Token);
                if(model is null)return;
                cancellation.Token.ThrowIfCancellationRequested();
                if(!Current()){SetStatus("Isolation discarded: clip or source changed.");return;}
                SetStatus(temporal?"Analysing AI roto across the clip…":"Isolating subject on the current source frame…");
                ClipMask mask;
                if(temporal)
                    mask=await SubjectRotoscopeService.AnalyzeAsync(asset.FilePath,asset.IsStillImage?0:sourceIn,
                        asset.IsStillImage?1/rate.Value:duration,rate,model,cancellation.Token,dense,
                        new Progress<string>(message=>{
                            if(ReferenceEquals(_maskTrackingCancellation,cancellation))SetStatus(message);
                        }));
                else
                {
                    var contour=await SubjectIsolationService.IsolateAsync(asset.FilePath,time,model,cancellation.Token);
                    mask=ClipMask.CreatePolygon("AI subject") with {
                        PolygonVertices=contour.Vertices,PolygonRingCounts=contour.RingCounts,
                        TrackingMode=MaskTrackingMode.Similarity };
                }
                cancellation.Token.ThrowIfCancellationRequested();
                if(!Current()) {SetStatus("Isolation discarded: clip or source changed.");return;}
                if(mask.DenseMatte is { } bank)mask=mask with { DenseMatte=bank with {
                    MediaId=clip.MediaId,SourceStart=sourceIn,AnalyzedDuration=duration,AnalysisRate=rate } };
                if(!ClipMask.IsValid(mask,duration)) throw new InvalidOperationException("Invalid AI contour.");
                BeginEdit();
                clip.Masks.Add(mask);
                if(ReferenceEquals(SelectedClip(),clip)) _maskSelection.MaskId=mask.Id;
                CommitEdit();
                QueueEffectRefresh(clip);
                SetStatus(mask.DenseMatte is { } matte
                    ? $"Dense subject matte: {DenseSubjectCodec.Count(matte)} soft-alpha samples. Native GPU when supported."
                    : $"Subject isolated: {mask.RingCount} contour(s), {mask.PolygonVertices!.Count} editable vertices, "+
                    $"{mask.PolygonKeys?.Count??0} animation keys. Refine or track the mask.");
            }
            finally
            {
                if(ReferenceEquals(_maskTrackingCancellation,cancellation)) _maskTrackingCancellation=null;
                UpdateInspector();
            }
        }
        catch(OperationCanceledException) {SetStatus("Subject isolation cancelled.");}
        catch(Exception ex) {SetStatus("Subject isolation failed: "+ex.Message);}
    }

    private async Task TrackMaskAsync(bool backwards)
    {
        var clip = SelectedClip();
        var mask = SelectedMask(clip);
        if (clip is null || mask is null || (mask.Application==MaskApplication.CornerPin || mask.DenseMatte is not null) || clip.IsAudio ||
            _project.LockedTracks[clip.TrackIndex] ||
            (_maskTrackingCancellation is not null || _reframeCancellation is not null)) return;
        var asset = _project.Media.FirstOrDefault(a => a.Id == clip.MediaId);
        if (asset is null || asset.IsStillImage || !asset.HasVideo) return;
        if (clip.TimeRemap.Enabled || clip.Stabilization.Enabled)
        {
            SetStatus("Mask tracking currently requires unremapped, unstabilized source footage.");
            return;
        }
        var request = new MaskGeometry.AnalysisRequest(_project,clip,asset);
        var rasterAspect = MaskGeometry.RasterAspect(clip,asset,_project.SequenceSettings);
        PausePlayback();
        var sourceIn = clip.SourceIn;
        var duration = clip.Duration;
        var rate = _project.SequenceSettings.FrameRate;
        var window = MaskMotionTracker.Window(duration,ClipRelativeTime(clip),backwards,rate,mask.TrackingSampling);
        if(window.Count<2)
        {
            SetStatus("Move the playhead further inside the clip.");
            return;
        }
        var start = window.TimeAt(backwards?window.Count-1:0);
        using var cancellation = new CancellationTokenSource();
        _maskTrackingCancellation = cancellation;
        UpdateInspector();
        SetStatus($"Tracking {mask.Name} {(backwards ? "backward" : "forward")} from " +
            $"{start:0.00}s ({window.Count} samples, {window.TimeAt(window.Count-1)-window.Start:0.0}s maximum)…");
        try
        {
            if (mask.Shape == ClipMaskShape.Polygon && mask.TrackingMode != MaskTrackingMode.Translation)
            {
                var tracked = await MaskMotionTracker.TrackContourAsync(asset.FilePath,
                    sourceIn,duration,start,mask,backwards,cancellation.Token,rasterAspect,rate);
                var contourIndex = clip.Masks.FindIndex(m => m.Id == mask.Id);
                if (cancellation.IsCancellationRequested || !request.Current(_project) ||
                    contourIndex < 0 ||
                    clip.Masks[contourIndex] != mask)
                {
                    SetStatus("Contour tracking discarded: clip or mask changed.");
                    return;
                }
                var keys=tracked.Keys;
                if(keys.Length<2)
                {
                    MaskTrackingReports.Set(mask,request,tracked.Report);
                    SetStatus("Contour tracking failed: "+tracked.Report.StopReason);
                    return;
                }
                var contour = mask.WithContourTracking(keys);
                if (!ClipMask.IsValid(contour,duration))
                    throw new InvalidOperationException("The tracked contour is outside the supported range.");
                BeginEdit();
                clip.Masks[contourIndex] = contour;
                MaskTrackingReports.Set(contour,request,tracked.Report);
                CommitEdit();
                QueueEffectRefresh(clip);
                SetStatus($"Tracked {mask.TrackingMode}: {keys.Length} samples, " +
                    $"{tracked.Report.MeanConfidence:P0} mean fit quality. {tracked.Report.StopReason}");
                return;
            }
            // Track a textured feature near the currently drawn polygon,
            // not its original rectangular-mask centre (which may be far
            // outside a hand-edited contour). Translate the tracked result
            // back to the existing centre-motion coordinate system so
            // older passes and shape keys never jump.
            var trackingMask = mask;
            var deltaX = 0.0;
            var deltaY = 0.0;
            if (mask.Shape == ClipMaskShape.Polygon)
            {
                var verts = mask.VerticesAt(start);
                var centre = mask.CenterAt(start);
                var cx = verts.Average(v => v.X);
                var cy = verts.Average(v => v.Y);
                deltaX = centre.X - cx;
                deltaY = centre.Y - cy;
                trackingMask = mask with
                {
                    CenterX = cx, CenterY = cy, Track = null
                };
            }
            var trackedMotion = await MaskMotionTracker.TrackAsync(asset.FilePath,
                sourceIn, duration, start, trackingMask, backwards, cancellation.Token,rate);
            var points = trackedMotion.Keys.Select(p => new MaskTrackPoint(p.Time,
                Math.Clamp(p.X + deltaX, 0, 1),
                Math.Clamp(p.Y + deltaY, 0, 1))).ToArray();
            if (!request.Current(_project))
            {
                SetStatus("Tracking result discarded: the clip changed during analysis.");
                return;
            }
            var index = clip.Masks.FindIndex(m => m.Id == mask.Id);
            if (index < 0 || clip.Masks[index] != mask || cancellation.IsCancellationRequested)
            {
                SetStatus("Tracking result discarded: mask changed or analysis cancelled.");
                return;
            }
            if(points.Length<2)
            {
                MaskTrackingReports.Set(mask,request,trackedMotion.Report);
                SetStatus("Mask tracking failed: "+trackedMotion.Report.StopReason);
                return;
            }
            var updated = clip.Masks[index].WithTracking(points);
            if(updated.Track!.Count>ClipMask.MaxTrackingPoints)
                updated = updated with { Track = MaskMotionTracker.Simplify(updated.Track,ClipMask.MaxTrackingPoints) };
            BeginEdit();
            clip.Masks[index] = updated;
            MaskTrackingReports.Set(updated,request,trackedMotion.Report);
            CommitEdit();
            QueueEffectRefresh(clip);
            SetStatus($"Tracked {mask.Name}: {points.Length} motion samples, " +
                $"{trackedMotion.Report.MeanConfidence:P0} mean fit quality. {trackedMotion.Report.StopReason}");
        }
        catch (OperationCanceledException)
        {
            SetStatus("Mask tracking cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus($"Mask tracking failed: {ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_maskTrackingCancellation, cancellation))
                _maskTrackingCancellation = null;
            UpdateInspector();
        }
    }
}
