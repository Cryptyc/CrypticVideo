using CrypticVideo.Models;

namespace CrypticVideo.Models;

/// <summary>
/// Shared, deterministic keyframe evaluation for the property inspector,
/// draggable graph editor and FFmpeg expression generation.
/// </summary>
internal static class ClipKeyframeMath
{
    public static (double Min, double Max) Range(ClipKeyframeProperty property) =>
        property switch
        {
            ClipKeyframeProperty.Rotation => (-180, 180),
            ClipKeyframeProperty.Zoom => (.25, 4),
            ClipKeyframeProperty.PositionX => (-960, 960),
            ClipKeyframeProperty.PositionY => (-540, 540),
            ClipKeyframeProperty.VolumeDb => (-60, 12),
            ClipKeyframeProperty.AdjustmentStrength => (0, 1),
            _ => (0, 1)
        };

    // Persist subframe trim boundaries rather than collapsing nearby
    // authored keys into a 1/240-second bucket. Keep a microsecond identity
    // consistently in model, clipboard and project validation.
    public static long TimeSlot(double seconds) => (long)Math.Round(seconds*1_000_000);
    internal static bool SameKey(ClipKeyframe key,ClipKeyframeProperty property,double time) =>
        key.Property==property && TimeSlot(key.Time)==TimeSlot(time);

    public static bool ValidKeys(TimelineClip clip, IReadOnlyList<ClipKeyframe> keys)
    {
        if(keys.Count>2048)return false;
        var slots=new HashSet<(ClipKeyframeProperty,long)>();
        foreach(var k in keys)
        {
            if(k is null || !Enum.IsDefined(k.Property) || !Enum.IsDefined(k.Easing) ||
                !double.IsFinite(k.Time) || k.Time<0 || k.Time>clip.Duration+1e-6 ||
                !double.IsFinite(k.Value) || k.Value!=ClampValue(k.Property,k.Value) ||
                clip.IsAdjustmentLayer!=(k.Property==ClipKeyframeProperty.AdjustmentStrength) ||
                !double.IsFinite(k.BezierOut)||Math.Abs(k.BezierOut)>1 ||
                !double.IsFinite(k.BezierIn)||Math.Abs(k.BezierIn)>1 ||
                !ValidTimeControls(k.BezierTimeOut,k.BezierTimeIn) ||
                !slots.Add((k.Property,TimeSlot(k.Time))))return false;
        }
        return true;
    }

    public static double ClampValue(ClipKeyframeProperty property, double value)
    {
        var (min, max) = Range(property);
        return double.IsFinite(value) ? Math.Clamp(value, min, max) : min;
    }

    /// <summary>Outgoing interpolation mode belongs to the earlier keyframe.</summary>
    public static double Ease(double fraction, KeyframeEasing easing)
    {
        var t = Math.Clamp(fraction, 0, 1);
        return easing switch
        {
            KeyframeEasing.EaseIn => t * t,
            KeyframeEasing.EaseOut => 1 - (1 - t) * (1 - t),
            KeyframeEasing.EaseInOut => t * t * (3 - 2 * t),
            KeyframeEasing.Hold => 0,
            _ => t
        };
    }

    // Control values are bounded before evaluating: convex combinations keep
    // every frame within the property range, including deliberate overshoot.
    public static (double Out, double In) BezierControls(ClipKeyframe left, ClipKeyframe right)
    {
        var (min, max) = Range(left.Property);
        var span = max - min;
        double Offset(double v) => double.IsFinite(v) ? Math.Clamp(v, -1, 1) * span : 0;
        return (ClampValue(left.Property, left.Value + Offset(left.BezierOut)),
            ClampValue(left.Property, right.Value + Offset(left.BezierIn)));
    }

    public static double Cubic(double a, double b, double c, double d, double t)
    {
        var u = 1 - t;
        return u * u * u * a + 3 * u * u * t * b +
            3 * u * t * t * c + t * t * t * d;
    }

    public static bool ValidTimeControls(double x1, double x2) =>
        double.IsFinite(x1) && double.IsFinite(x2) && x1 >= 0 && x2 <= 1 && x1 <= x2;

    public static double TimeParameter(double fraction, double x1, double x2)
    {
        var t = Math.Clamp(fraction, 0, 1);
        if (t == 0 || t == 1 || (x1 == 1.0 / 3 && x2 == 2.0 / 3)) return t;
        if (!ValidTimeControls(x1, x2)) return t;
        double lo = 0, hi = 1;
        for (var i = 0; i < 48; i++)
        {
            var mid = (lo + hi) * .5;
            if (Cubic(0, x1, x2, 1, mid) < t) lo = mid;
            else hi = mid;
        }
        return (lo + hi) * .5;
    }

    public static double CubicDerivative(double a, double b, double c, double d, double t)
    {
        var u = 1 - t;
        return 3 * (u * u * (b - a) + 2 * u * t * (c - b) + t * t * (d - c));
    }

    // Restrict either coordinate of a cubic to [u0,u1] without resampling.
    public static (double A, double B, double C, double D) Subcurve(
        double a, double b, double c, double d, double u0, double u1)
    {
        var start = Cubic(a, b, c, d, u0);
        var end = Cubic(a, b, c, d, u1);
        var scale = (u1 - u0) / 3;
        return (start, start + CubicDerivative(a,b,c,d,u0) * scale,
            end - CubicDerivative(a,b,c,d,u1) * scale, end);
    }

    internal static IEnumerable<double> BezierExtrema(ClipKeyframe left,ClipKeyframe right)
    {
        if(left.Easing!=KeyframeEasing.Bezier)yield break;
        var (b,c)=BezierControls(left,right);
        var p=3*(b-left.Value);
        var q=6*(left.Value-2*b+c);
        var r=3*(right.Value-left.Value+3*(b-c));
        double[] roots;
        if(Math.Abs(r)<1e-12)roots=Math.Abs(q)<1e-12?Array.Empty<double>():new[]{-p/q};
        else
        {
            var disc=q*q-4*r*p;
            roots=disc<0?Array.Empty<double>():new[]{(-q-Math.Sqrt(disc))/(2*r),(-q+Math.Sqrt(disc))/(2*r)};
        }
        foreach(var u in roots)
            if(u>0&&u<1)yield return Cubic(0,left.BezierTimeOut,left.BezierTimeIn,1,u);
    }

    public static double Segment(ClipKeyframe left, ClipKeyframe right, double fraction)
    {
        var t = Math.Clamp(fraction, 0, 1);
        if (left.Easing != KeyframeEasing.Bezier)
            return left.Value + (right.Value - left.Value) * Ease(t, left.Easing);
        var (b, c) = BezierControls(left, right);
        return Cubic(left.Value, b, c, right.Value, TimeParameter(t, left.BezierTimeOut, left.BezierTimeIn));
    }

    // Derivative with respect to clip seconds. Hold jumps are discontinuities,
    // not finite velocities, and are represented by zero between keys.
    public static double SegmentVelocity(ClipKeyframe left, ClipKeyframe right, double fraction)
    {
        var duration = right.Time - left.Time;
        if (duration <= 1e-9) return 0;
        var t = Math.Clamp(fraction, 0, 1);
        var u = 1 - t;
        if (left.Easing == KeyframeEasing.Bezier)
        {
            if(t==0||t==1)
            {
                // Explicit finite limit for coincident endpoint tangents.
                // Singular endpoints are represented at the graph boundary.
                var limit=EndpointVelocity(left,right,t==1);
                if(limit.HasValue)return limit.Value;
            }
            var (b, c) = BezierControls(left, right);
            t = TimeParameter(t, left.BezierTimeOut, left.BezierTimeIn);
            var dx = CubicDerivative(0, left.BezierTimeOut, left.BezierTimeIn, 1, t);
            var dy = CubicDerivative(left.Value,b,c,right.Value,t);
            if(dx<1e-10 && Math.Abs(dy)<1e-10)
            {
                // Both derivatives vanish at a degenerate endpoint.
                // Use the one-sided limit instead of incorrectly reporting 0.
                var near=t<.5?Math.Min(1,t+1e-5):Math.Max(0,t-1e-5);
                dx=CubicDerivative(0,left.BezierTimeOut,left.BezierTimeIn,1,near);
                dy=CubicDerivative(left.Value,b,c,right.Value,near);
            }
            return dy / (duration * Math.Max(dx, 1e-9));
        }
        var derivative = left.Easing switch
        {
            KeyframeEasing.Hold => 0,
            KeyframeEasing.EaseIn => 2 * t,
            KeyframeEasing.EaseOut => 2 * u,
            KeyframeEasing.EaseInOut => 6 * t * u,
            _ => 1
        };
        return derivative * (right.Value - left.Value) / duration;
    }

    public static double VelocitySorted(IReadOnlyList<ClipKeyframe> points, double time)
    {
        if (points.Count < 2 || time < points[0].Time || time >= points[^1].Time) return 0;
        var lo = 1;
        var hi = points.Count - 1;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (points[mid].Time <= time) lo = mid + 1;
            else hi = mid;
        }
        var left = points[lo - 1];
        var right = points[lo];
        var duration = right.Time - left.Time;
        return duration <= 1e-9 ? 0 : SegmentVelocity(left, right, (time - left.Time) / duration);
    }

    // Convert an eased segment to its equivalent cubic and restrict both
    // time and value coordinates. No frame sampling or restart of easing.
    internal static ClipKeyframe Subsegment(ClipKeyframe left, ClipKeyframe right,
        double begin,double end,double newTime)
    {
        var duration=right.Time-left.Time;
        var t0=Math.Clamp((begin-left.Time)/duration,0,1);
        var t1=Math.Clamp((end-left.Time)/duration,0,1);
        if(left.Easing is KeyframeEasing.Linear or KeyframeEasing.Hold)
            return left with {Time=newTime,Value=Segment(left,right,t0)};
        double x1=1d/3,x2=2d/3;
        double b,c;
        if(left.Easing==KeyframeEasing.Bezier)
        {
            (b,c)=BezierControls(left,right);
            x1=left.BezierTimeOut;x2=left.BezierTimeIn;
        }
        else
        {
            var delta=right.Value-left.Value;
            (b,c)=left.Easing switch
            {
                KeyframeEasing.EaseIn => (left.Value,left.Value+delta/3),
                KeyframeEasing.EaseOut => (left.Value+2*delta/3,right.Value),
                _ => (left.Value,right.Value)
            };
        }
        var u0=TimeParameter(t0,x1,x2);var u1=TimeParameter(t1,x1,x2);
        var (a,v1,v2,d)=Subcurve(left.Value,b,c,right.Value,u0,u1);
        var (x0,tx1,tx2,x3)=Subcurve(0,x1,x2,1,u0,u1);
        var span=x3-x0;
        var outTime=span>1e-14?Math.Clamp((tx1-x0)/span,0,1):1d/3;
        var inTime=span>1e-14?Math.Clamp((tx2-x0)/span,outTime,1):2d/3;
        var (min,max)=Range(left.Property);
        return new ClipKeyframe(left.Property,newTime,ClampValue(left.Property,a),KeyframeEasing.Bezier)
        {
            BezierOut=Math.Clamp((v1-a)/(max-min),-1,1),
            BezierIn=Math.Clamp((v2-d)/(max-min),-1,1),
            BezierTimeOut=outTime,BezierTimeIn=inTime
        };
    }

    /// <summary>Exact restriction of each intersecting segment. Constant
    /// extrapolation needs no synthetic keys outside the authored range.
    /// Never round a trim boundary to a sequence frame.</summary>
    public static IReadOnlyList<ClipKeyframe> CropAndRebase(
        ClipEffects initial,IEnumerable<ClipKeyframe> original,
        ClipKeyframeProperty property,double from,double to,double frameRate=30)
    {
        var points=original.Where(k=>k.Property==property).OrderBy(k=>k.Time).ToArray();
        if(points.Length==0)return Array.Empty<ClipKeyframe>();
        if(to<=from || to<=points[0].Time || from>=points[^1].Time)
            return new[]{new ClipKeyframe(property,0,EvaluateSorted(BaseValue(initial,property),points,from))};
        var selected=new SortedDictionary<long,ClipKeyframe>();
        void Put(ClipKeyframe k)=>selected[TimeSlot(k.Time)]=k;
        foreach(var k in points.Where(k=>k.Time>=from&&k.Time<=to))
            Put(k with {Time=k.Time-from});
        for(var i=0;i+1<points.Length;i++)
        {
            var left=points[i];var right=points[i+1];
            var begin=Math.Max(from,left.Time);var end=Math.Min(to,right.Time);
            if(end<=begin || (begin==left.Time&&end==right.Time))continue;
            // At sub-microsecond separation the identity itself cannot
            // represent two distinct points; retain the surviving boundary.
            if(TimeSlot(begin-from)==TimeSlot(end-from))continue;
            Put(Subsegment(left,right,begin,end,begin-from));
            if(end<right.Time)Put(new ClipKeyframe(property,end-from,
                ClampValue(property,Segment(left,right,(end-left.Time)/(right.Time-left.Time)))));
        }
        return selected.Values.ToArray();
    }

    // Plan before mutation so linked clips can each subdivide their own
    // curve at a common sequence timestamp, even after independent trims.
    internal static ClipKeyframe[]? PlanKeyEdit(TimelineClip clip,ClipKeyframeProperty property,
        double time,double? requested=null,KeyframeEasing? easing=null,IReadOnlyList<ClipKeyframe>? original=null)
    {
        if(!double.IsFinite(time)||time<0||time>clip.Duration ||
            (requested.HasValue&&!double.IsFinite(requested.Value)))return null;
        original??=clip.Keyframes;
        var keys=original.Where(k=>k.Property==property).OrderBy(k=>k.Time).ToArray();
        var next=original.ToList();
        var existing=keys.FirstOrDefault(k=>SameKey(k,property,time));
        if(existing is not null)
        {
            next[next.IndexOf(existing)]=existing with
            {
                Value=requested.HasValue?ClampValue(property,requested.Value):existing.Value,
                Easing=easing??existing.Easing
            };
        }
        else
        {
            if(next.Count>=2048)return null;
            var left=keys.LastOrDefault(k=>k.Time<time);
            var right=keys.FirstOrDefault(k=>k.Time>time);
            var evaluated=EvaluateSorted(BaseValue(clip.GetEffects(),property),keys,time);
            var value=ClampValue(property,requested??evaluated);
            ClipKeyframe inserted;
            if(left is not null && right is not null)
            {
                next[next.IndexOf(left)]=Subsegment(left,right,left.Time,time,left.Time);
                inserted=Subsegment(left,right,time,right.Time,time);
            }
            else
            {
                // A constant extension must not activate a dormant outgoing
                // cubic. Explicitly authoring a different endpoint retains
                // the preceding authored interpolation.
                if(left is not null && value==evaluated && !easing.HasValue)
                    next[next.IndexOf(left)]=left with {Easing=KeyframeEasing.Linear};
                inserted=new ClipKeyframe(property,time,value);
            }
            next.Add(inserted with {Value=value,Easing=easing??inserted.Easing});
        }
        return ValidKeys(clip,next)?next.OrderBy(k=>k.Time).ToArray():null;
    }

    internal static void ApplyKeyPlan(TimelineClip clip,IReadOnlyList<ClipKeyframe> keys)
    {
        clip.Keyframes.Clear();clip.Keyframes.AddRange(keys);
    }

    internal static bool InsertEvaluated(TimelineClip clip,ClipKeyframeProperty property,double time)
    {
        var plan=PlanKeyEdit(clip,property,time);
        if(plan is null)return false;
        ApplyKeyPlan(clip,plan);
        return true;
    }

    // Return null for an unbounded endpoint derivative. For coincident
    // first derivatives compare the first nonzero Taylor coefficients.
    internal static double? EndpointVelocity(ClipKeyframe left,ClipKeyframe right,bool incoming)
    {
        if(left.Easing!=KeyframeEasing.Bezier)
            return SegmentVelocity(left,right,incoming?1:0);
        var duration=right.Time-left.Time;
        if(duration<=0)return null;
        var (b,c)=BezierControls(left,right);
        double[] x=incoming?new[]{0d,1-left.BezierTimeIn,1-left.BezierTimeOut,1d}:
            new[]{0d,left.BezierTimeOut,left.BezierTimeIn,1d};
        double[] y=incoming?new[]{right.Value,c,b,left.Value}:new[]{left.Value,b,c,right.Value};
        double[] Coeff(double[] a)=>new[]{3*(a[1]-a[0]),3*(a[0]-2*a[1]+a[2]),a[3]-a[0]+3*(a[1]-a[2])};
        var dx=Coeff(x);var dy=Coeff(y);
        for(var k=0;k<3;k++)
        {
            if(dx[k]!=0)return (incoming?-1:1)*dy[k]/(duration*dx[k]);
            if(dy[k]!=0)return null;
        }
        return 0;
    }

    public static double BaseValue(ClipEffects original, ClipKeyframeProperty property) =>
        property switch
        {
            ClipKeyframeProperty.Rotation => original.RotationDegrees,
            ClipKeyframeProperty.Zoom => original.Zoom,
            ClipKeyframeProperty.PositionX => original.PositionX,
            ClipKeyframeProperty.PositionY => original.PositionY,
            ClipKeyframeProperty.AdjustmentStrength => original.AdjustmentStrength,
            _ => original.VolumeDb
        };

    /// <summary>Draw-path helper: evaluate pre-sorted points without per-pixel allocations.</summary>
    public static double EvaluateSorted(double initial, IReadOnlyList<ClipKeyframe> points,
        double time)
    {
        if (points.Count == 0) return initial;
        if (time <= points[0].Time) return points[0].Value;
        if (time >= points[^1].Time) return points[^1].Value;
        // Binary-search the first key at/after this time. Dense automation
        // remains cheap for render sampling and graph scrubbing.
        var lo = 1;
        var hi = points.Count - 1;
        while (lo < hi)
        {
            var mid = lo + (hi - lo) / 2;
            if (points[mid].Time < time) lo = mid + 1;
            else hi = mid;
        }
        var before = points[lo - 1];
        var after = points[lo];
        if (time >= after.Time) return after.Value;
        var duration = after.Time - before.Time;
        return duration <= 0 ? after.Value :
            Segment(before, after, (time - before.Time) / duration);
    }

    public static double Evaluate(ClipEffects original,
        IEnumerable<ClipKeyframe> keyframes, ClipKeyframeProperty property,
        double time)
    {
        var points = keyframes.Where(k => k.Property == property)
            .OrderBy(k => k.Time).ToArray();
        return EvaluateSorted(BaseValue(original, property), points, time);
    }
}
