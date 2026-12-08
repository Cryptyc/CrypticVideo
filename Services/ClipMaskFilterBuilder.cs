using System.Globalization;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>
/// FFmpeg alpha-plane masks. Apply after grade/stack, before rotate/zoom.
/// X/Y are normalized to the decoded image; T is clip-local, including preview
/// slice offset. Multiple enabled masks combine by union, preserving the
/// incoming alpha channel (including transparent titles).
/// </summary>
internal static class ClipMaskFilterBuilder
{
    private static string N(double value) => value.ToString("0.########", CultureInfo.InvariantCulture);

    public static string Video(IEnumerable<ClipMask>? masks, double localStart = 0, int bitDepth = 8, bool separateApplications = false, int referencePixels = 3840)
    {
        var active = (masks ?? Array.Empty<ClipMask>()).Where(m => m.Enabled && m.Application != MaskApplication.CornerPin).ToArray();
        if (active.Length == 0) return "";
        if (active.Length > ClipMask.MaxPerClip || active.Any(m => !ClipMask.IsValid(m, double.MaxValue)))
            throw new ArgumentException("Invalid clip mask.");
        var opacity = Coverage(active, localStart, separateApplications,referencePixels);
        var hdr = bitDepth == 10;
        var result = (hdr
            ? ",format=yuva444p10le,geq=lum='lum(X,Y)':cb='cb(X,Y)':cr='cr(X,Y)'"
            : ",format=gbrap,geq=r='r(X,Y)':g='g(X,Y)':b='b(X,Y)'") +
            ":a='alpha(X,Y)*(" + opacity + ")'" +
            (hdr ? ":interpolation=nearest" : ",format=rgba");
        var legacy=LegacyRadius(active);
        if(legacy is not null)
            result+=(hdr?",format=yuva444p10le":",format=yuva444p")+
                ",boxblur=lr=0:lp=0:cr=0:cp=0:ar="+legacy+":ap=1"+(hdr?"":",format=rgba");
        return result;
    }

    private static string? LegacyRadius(IEnumerable<ClipMask> masks)
    {
        var feather=masks.Where(m=>m.LegacyFeather).Select(m=>m.Feather).DefaultIfEmpty(0).Max();
        // Radius cannot exceed half the shortest plane dimension.
        return feather<=0?null:"min(min(20\\,floor(min(w\\,h)/2))\\,ceil(w*"+N(feather)+"))";
    }

    // The mask stream is independent of incoming alpha. All three colour
    // planes carry full-range coverage, including in 10-bit working space.
    internal static string CoverageVideo(IEnumerable<ClipMask> masks, double localStart, int bitDepth = 8,int referencePixels=3840)
    {
        var active = masks.Where(m => m.Enabled && m.Application == MaskApplication.Effects).ToArray();
        if (active.Length > ClipMask.MaxPerClip || active.Any(m => !ClipMask.IsValid(m, double.MaxValue)))
            throw new ArgumentException("Invalid effects mask.");
        var value = (bitDepth == 10 ? "1023" : "255") + "*(" + Coverage(active, localStart, false,referencePixels) + ")";
        var result = bitDepth == 10
            ? ",format=yuva444p10le,geq=lum='" + value + "':cb='" + value + "':cr='" + value + "':a='1023':interpolation=nearest"
            : ",format=gbrap,geq=r='" + value + "':g='" + value + "':b='" + value + "':a='255':interpolation=nearest";
        // Legacy effects masks retain spatial blur without restoring the
        // alpha-over-alpha compositing defect.
        var legacy=LegacyRadius(active);
        if(legacy is not null)result+=",boxblur=lr="+legacy+":lp=1:cr="+legacy+":cp=1:ar=0:ap=0";
        return result;
    }

    private static string Coverage(ClipMask[] active, double localStart, bool separateApplications,int referencePixels)
    {
        if (active.Length == 0) return "1";
        if (separateApplications)
            return "(" + Coverage(active.Where(m => m.Application == MaskApplication.Clip).ToArray(), localStart, false,referencePixels)
                + ")*(" + Coverage(active.Where(m => m.Application == MaskApplication.Effects).ToArray(), localStart, false,referencePixels) + ")";
        var clock = Math.Abs(localStart) < 1e-8 ? "T" : "(T+" + N(localStart) + ")";
        var opacity = ShapeAlpha(active[0], clock,referencePixels);
        if (active[0].CombineMode == MaskCombineMode.Subtract) opacity = "(1-(" + opacity + "))";
        foreach (var mask in active.Skip(1))
        {
            var coverage = ShapeAlpha(mask, clock,referencePixels);
            opacity = mask.CombineMode switch
            {
                MaskCombineMode.Subtract => "min(" + opacity + ",1-(" + coverage + "))",
                MaskCombineMode.Intersect => "min(" + opacity + "," + coverage + ")",
                _ => "max(" + opacity + "," + coverage + ")"
            };
        }
        return opacity;
    }

    private static string ShapeAlpha(ClipMask mask,string clock,int referencePixels)
    {
        var count=mask.ShutterSampleCount;
        var plan=mask.Shape==ClipMaskShape.Polygon?mask.TessellationPlan(referencePixels):Array.Empty<int>();
        if(count==1)return InstantAlpha(mask,clock,plan);
        return "(("+string.Join("+",Enumerable.Range(0,count).Select(i=>
            "("+InstantAlpha(mask,"("+clock+"+("+N(mask.SampleTime(0,i))+"))",plan)+")"))+")/"+count+")";
    }

    private static string InstantAlpha(ClipMask mask, string clock,int[] plan)
    {
        var cx = Coordinate(mask, clock, x: true);
        var cy = Coordinate(mask, clock, x: false);
        var dx = "abs(X/W-(" + cx + "))";
        var dy = "abs(Y/H-(" + cy + "))";
        string signed;
        if (mask.Shape == ClipMaskShape.Polygon)
        {
            var coverage = PolygonAlpha(mask, clock,plan);
            return mask.Inverted ? "(1-(" + coverage + "))" : coverage;
        }
        if (mask.Shape == ClipMaskShape.Rectangle)
            signed = "min(" + N(mask.Width / 2) + "-" + dx + "," +
                N(mask.Height / 2) + "-" + dy + ")";
        else
            signed = "1-sqrt(pow(" + dx + "/" + N(mask.Width / 2) +
                ",2)+pow(" + dy + "/" + N(mask.Height / 2) + ",2))";
        string alpha = mask.Feather < 1e-7
            ? "if(gt(" + signed + ",0),1,0)"
            : "min(1,max(0,(" + signed + ")/" + N(mask.Feather) + "))";
        return mask.Inverted ? "(1-(" + alpha + "))" : alpha;
    }

    private static string Coordinate(ClipMask mask, string clock, bool x)
    {
        var points = mask.Track;
        if (points is null || points.Count == 0)
            return N(x ? mask.CenterX : mask.CenterY);
        return KeyCurve(points.Select(k=>(k.Time,x?k.X:k.Y)).ToArray(),clock);
    }

    // Balanced time selection bounds parser/evaluation recursion even with
    // hundreds of generated tracking keys. Constant tracks stay constant.
    internal static string KeyCurve(IReadOnlyList<(double Time,double Value)> keys,string clock)
    {
        if(keys.Count==0)throw new ArgumentException("Missing mask keys.");
        if(keys.Count==1 || keys.All(k=>k.Value==keys[0].Value))return N(keys[0].Value);
        string Build(int left,int right)
        {
            if(left==right)
            {
                var a=keys[left];var b=keys[left+1];
                if(a.Value==b.Value)return N(a.Value);
                return N(a.Value)+"+("+N(b.Value-a.Value)+")*("+clock+"-"+N(a.Time)+")/"+
                    N(Math.Max(1e-8,b.Time-a.Time));
            }
            var mid=left+(right-left)/2;
            return "if(lt("+clock+","+N(keys[mid+1].Time)+"),"+Build(left,mid)+","+Build(mid+1,right)+")";
        }
        return "if(lt("+clock+","+N(keys[0].Time)+"),"+N(keys[0].Value)+
            ",if(gte("+clock+","+N(keys[^1].Time)+"),"+N(keys[^1].Value)+","+Build(0,keys.Count-2)+"))";
    }

    // Even-odd fill and nearest segment distance, evaluated independently
    // before combining masks or multiplying incoming alpha.
    private static string PolygonAlpha(ClipMask mask, string clock,int[] plan)
    {
        var count = mask.PolygonVertices?.Count ?? 0;
        if (count < 3) return "0";
        var samples = Enumerable.Range(0,count).SelectMany(edge =>
        {
            var steps = plan[edge];
            return Enumerable.Range(0,steps).Select(i => (Edge:edge, T:(double)i/steps));
        }).ToArray();
        var expression = new System.Text.StringBuilder("st(4,0);st(5,1000);st(6,0)");
        for (var i = 0; i < samples.Length; i++)
        {
            var a = samples[i]; var b = samples[(i+1)%samples.Length];
            expression.Append(";st(0,").Append(VertexCoordinate(mask,clock,a.Edge,a.T,true))
                .Append(");st(1,").Append(VertexCoordinate(mask,clock,a.Edge,a.T,false))
                .Append(");st(2,").Append(VertexCoordinate(mask,clock,b.Edge,b.T,true))
                .Append(");st(3,").Append(VertexCoordinate(mask,clock,b.Edge,b.T,false)).Append(')');
            expression.Append(";st(4,ld(4)+if(abs(gt(ld(1),Y/H)-gt(ld(3),Y/H)),")
                .Append("lt(X/W,ld(0)+(Y/H-ld(1))*(ld(2)-ld(0))/(ld(3)-ld(1))),0))");
            expression.Append(";st(7,clip(((X/W-ld(0))*(ld(2)-ld(0))+(Y/H-ld(1))*(ld(3)-ld(1)))/")
                .Append("max(0.000000000001,pow(ld(2)-ld(0),2)+pow(ld(3)-ld(1),2)),0,1))")
                .Append(";st(8,hypot(X/W-ld(0)-ld(7)*(ld(2)-ld(0)),Y/H-ld(1)-ld(7)*(ld(3)-ld(1))))")
                .Append(";if(lt(ld(8),ld(5)),st(5,ld(8))+st(6,")
                .Append(mask.LegacyFeather?"0":"("+VertexExpression(mask,clock,vs=>mask.FeatherAtEdge(vs,a.Edge,a.T))+
                    ")*(1-ld(7))+("+VertexExpression(mask,clock,vs=>mask.FeatherAtEdge(vs,b.Edge,b.T))+")*ld(7)")
                .Append("),0)");
        }
        expression.Append(";if(lte(ld(6),0.0000001),mod(ld(4),2),")
            .Append("st(9,clip(0.5+(2*mod(ld(4),2)-1)*ld(5)/(2*ld(6)),0,1));ld(9)*ld(9)*(3-2*ld(9)))");
        return "(" + expression + ")";
    }

    private static string VertexCoordinate(ClipMask mask, string clock, int edge, double t, bool x)
    {
        var expression = VertexExpression(mask, clock, vs =>
        {
            var v = ClipMask.SampleEdge(vs,edge,t);
            return x ? v.X : v.Y;
        });
        if (mask.Track is { Count: > 0 })
            expression = "(" + expression + "+" + Coordinate(mask,clock,x) + "-" +
                N(x ? mask.CenterX : mask.CenterY) + ")";
        return expression;
    }

    private static string VertexExpression(ClipMask mask, string clock,
        Func<IReadOnlyList<MaskVertex>,double> value)
    {
        var keys = mask.PolygonKeys;
        if (keys is not { Count: > 0 }) return N(value(mask.PolygonVertices!));
        return KeyCurve(keys.Select(k=>(k.Time,value(k.Vertices))).ToArray(),clock);
    }
}
