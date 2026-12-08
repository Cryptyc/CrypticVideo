using System.Text.Json;
using CrypticVideo.Models;
using CrypticVideo.Services;

internal static class MaskRegressionStress
{
    private static void Require(bool ok,string message)
    {
        if(!ok)throw new InvalidOperationException(message);
    }

    internal static void Run(int seed,int rounds)
    {
        var rng=new Random(seed);
        const double duration=20;
        var vertices=Enumerable.Range(0,64).Select(i=>{
            var t=i*Math.PI*2/64;
            return new MaskVertex(.5+.3*Math.Cos(t),.5+.3*Math.Sin(t));
        }).ToArray();
        var mask=ClipMask.CreatePolygon("stress contour") with {PolygonVertices=vertices};
        var tracked=mask.WithContourTracking(Enumerable.Range(0,ClipMask.MaxGeneratedPolygonKeys)
            .Select(i=>new MaskPolygonKey(duration*i/(ClipMask.MaxGeneratedPolygonKeys-1),
                vertices.Select(v=>v with {X=v.X+.04*Math.Sin(i*.03)}).ToArray(),Generated:true)));
        Require(ClipMask.IsValid(tracked,duration),"Full generated contour bank invalid.");
        var manual=tracked.EditVertexAt(7.123,1,v=>v with {Y=v.Y+.01});
        Require(ClipMask.IsValid(manual,duration),"Manual correction on full bank failed.");
        Require(ClipMask.IsValid(manual.Crop(2.12,17.8),15.68),"Trim of full bank invalid.");
        var plan=manual.TessellationPlan(3840);
        Require(plan.Sum()<=ClipMask.MaxOutlineVertices,"4K tessellation exceeded budget.");
        // Exercise a long animated pin bank, including exact trim coefficients.
        var source=ClipMask.CreatePolygon("plane") with {
            PolygonVertices=new[]{new MaskVertex(.2,.2),new MaskVertex(.8,.2),new MaskVertex(.8,.8),new MaskVertex(.2,.8)}};
        var bank=source.WithContourTracking(Enumerable.Range(0,ClipMask.MaxGeneratedPolygonKeys).Select(i=>
            new MaskPolygonKey(duration*i/(ClipMask.MaxGeneratedPolygonKeys-1),
                source.PolygonVertices!.Select(v=>v with {X=v.X+.04*Math.Sin(i*.025)}).ToArray(),Generated:true)));
        var baked=CornerPinFilter.Bake(bank,0,duration,0,duration);
        Require(ClipMask.IsValid(baked,duration),"Long baked pin invalid.");
        var edited=CornerPinFilter.SetKey(baked,7.123,duration);
        var trimmed=edited.Crop(2.12,17.8);
        Require(ClipMask.IsValid(trimmed,15.68),"Long pin trim invalid.");
        var a=CornerPinFilter.MapAt(edited,10);var b=CornerPinFilter.MapAt(trimmed,7.88);
        Require(Math.Abs(a.C-b.C)<1e-7 && Math.Abs(a.G-b.G)<1e-7,"Long pin trim changed inverse.");
        // Verify cancellation before expensive contour processing.
        using(var canceled=new CancellationTokenSource())
        {
            canceled.Cancel();var side=SubjectIsolationService.Side;var values=new float[side*side];
            for(var i=0;i<values.Length/2;i++)values[i]=1;
            var observed=false;
            try{SubjectIsolationService.ExtractContours(values,canceled.Token);}
            catch(OperationCanceledException){observed=true;}
            Require(observed,"Subject contour ignored cancellation.");
        }
        var project=new EditorProject();
        project.Clips.Add(new TimelineClip {TrackIndex=2,Duration=4,Fit=CanvasFit.Stretch});
        project.Clips[0].Masks.Add(CornerPinFilter.Create());
        var history=new TimelineEditHistory();
        TimelineState Capture()=>TimelineState.Capture(project,Array.Empty<string>());
        ReliabilityCoverage.Measure(0);
        for(var round=0;round<rounds;round++)
        {
            var clip=project.Clips[0];var original=clip.Masks[0];
            var before=Capture();
            var pin=CornerPinFilter.EditCorner(CornerPinFilter.Create(),1,0,
                .05+rng.NextDouble()*.2,.05+rng.NextDouble()*.2,4);
            pin=CornerPinFilter.ResetPose(pin,3,4);
            clip.Masks[0]=pin;
            Require(history.Record(before,Capture()),"Pin edit did not enter history.");
            var expected=CornerPinFilter.MapAt(pin,1.5);
            var saved=JsonSerializer.Deserialize<ClipMask>(JsonSerializer.Serialize(pin));
            Require(saved is not null && ClipMask.IsValid(saved,4),"Pin JSON roundtrip failed.");
            var mapped=CornerPinFilter.MapAt(saved!,1.5);
            Require(mapped==expected,"Serialized pin changed inverse coefficients.");
            var crop=pin.Crop(.25,3.75);
            var cropped=CornerPinFilter.MapAt(crop,1.25);
            Require(ClipMask.IsValid(crop,3.5) && Math.Abs(cropped.C-expected.C)<1e-7,
                "Repeated pin trim changed geometry.");
            Require(CornerPinFilter.Video(new[]{pin},.25).Contains("alpha(clip(ld(1)*W-0.5"),"Pin graph lost alpha sampling.");
            history.Undo(Capture())!.Restore(project);
            Require(project.Clips[0].Masks[0].Id==original.Id,"Undo lost pin identity.");
            history.Redo(Capture())!.Restore(project);
            Require(CornerPinFilter.MapAt(project.Clips[0].Masks[0],1.5)==expected,"Redo changed pin pose.");
            Require(history.EstimatedBytes<=BoundedEditStack<TimelineState>.DefaultBudget,"Pin history exceeded budget.");
            ReliabilityCoverage.Measure(round+1,historyBytes:history.EstimatedBytes);
        }
        history.Clear();
    }
}
