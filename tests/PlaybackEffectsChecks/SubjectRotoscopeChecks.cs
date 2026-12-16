using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo.Tests;
internal static class SubjectRotoscopeChecks
{
    internal static void Contracts()
    {
        SubjectIsolationService.SubjectContour Square(double x)=>new(
            new[]{new MaskVertex(x,.2),new MaskVertex(x+.3,.2),
                new MaskVertex(x+.3,.6),new MaskVertex(x,.6)},new[]{4});
        var mask=SubjectRotoscopeService.Build(new[]{Square(.1),Square(.15),Square(.2)},
            new[]{0.0,.125,.25},.3,CancellationToken.None);
        if(mask.PolygonKeys?.Count!=3 || !ClipMask.IsValid(mask,.3) ||
            Math.Abs(mask.VerticesAt(.25).Average(v=>v.X)-mask.VerticesAt(0).Average(v=>v.X)-.1)>.005)
            throw new InvalidOperationException("AI roto temporal translation regression.");
        var edit=mask.PlaceVertexAt(.125,0,.17,.21);
        if(!ClipMask.IsValid(edit,.3) || !edit.PolygonKeys!.Any(k=>!k.Generated))
            throw new InvalidOperationException("AI roto manual correction regression.");
        var failed=false;
        var a=Square(.1);var b=Square(.55);
        try {SubjectRotoscopeService.Build(new[]{a,new SubjectIsolationService.SubjectContour(
            a.Vertices.Concat(b.Vertices).ToArray(),new[]{4,4})},new[]{0.0,.125},.2,CancellationToken.None);}
        catch(InvalidOperationException){failed=true;}
        if(!failed)throw new InvalidOperationException("AI roto must reject topology changes.");
        using var cancel=new CancellationTokenSource();cancel.Cancel();
        try {SubjectRotoscopeService.Build(new[]{a,b},new[]{0.0,.125},.2,cancel.Token);}
        catch(OperationCanceledException){return;}
        throw new InvalidOperationException("AI roto cancellation regression.");
    }
}
