namespace CrypticVideo.Services;

/// <summary>
/// Normalized-coordinate projective transform with h33=1. A deterministic
/// bounded consensus search over four-point hypotheses rejects bad feature
/// tracks, followed by least-squares refinement using the surviving points.
/// </summary>
internal readonly record struct PlanarHomography(
    double A,double B,double C,double D,double E,double F,double G,double H)
{
    public double Denominator(double x,double y) => G*x+H*y+1;

    public (double X,double Y) Map(double x,double y)
    {
        var w=Denominator(x,y);
        return ((A*x+B*y+C)/w,(D*x+E*y+F)/w);
    }

    // Jacobian transforms tangent vectors at their own contour anchors.
    // A projected cubic is rational; these endpoint derivatives preserve
    // the local tangent, approximating the interior with an ordinary cubic.
    public (double X,double Y) MapVector(double x,double y,double dx,double dy)
    {
        var p=Map(x,y); var w=Denominator(x,y);
        return (((A-p.X*G)*dx+(B-p.X*H)*dy)/w,
            ((D-p.Y*G)*dx+(E-p.Y*H)*dy)/w);
    }

    internal bool TryInversePoint(double u,double v,out (double X,double Y) point)
    {
        point=default;
        var a=A-u*G;var b=B-u*H;var c=D-v*G;var d=E-v*H;
        var e=u-C;var f=v-F;var det=a*d-b*c;
        var scale=Math.Max(a*a+b*b,c*c+d*d);
        if(!double.IsFinite(det) || Math.Abs(det)<Math.Max(1e-12,scale*1e-8))return false;
        var x=(e*d-b*f)/det;var y=(a*f-e*c)/det;
        if(!double.IsFinite(x+y) || Denominator(x,y)<.08)return false;
        point=(x,y);return true;
    }

    internal const double InlierError=.018; // normalized image-height units

    internal static bool TryFit(IReadOnlyList<(double X,double Y,double U,double V)> matches,
        CancellationToken token,out PlanarHomography fit) =>
        TryFit(matches,token,out fit,out _);

    internal static bool TryFit(IReadOnlyList<(double X,double Y,double U,double V)> matches,
        CancellationToken token,out PlanarHomography fit,out int[] inliers)
    {
        fit=default;inliers=Array.Empty<int>();
        if(matches.Count is <4 or >16 || matches.Any(p=>
            !double.IsFinite(p.X+p.Y+p.U+p.V))) return false;
        var n=matches.Count;
        int[] best=Array.Empty<int>();
        var bestError=double.PositiveInfinity;
        void Score(PlanarHomography candidate)
        {
            var accepted=new List<int>(n);
            double error=0;
            for(var q=0;q<n;q++)
            {
                var d=Error(candidate,matches[q]);
                if(d>InlierError*InlierError)continue;
                accepted.Add(q);error+=d;
            }
            if(accepted.Count>best.Length || (accepted.Count==best.Length && error<bestError))
            {best=accepted.ToArray();bestError=error;}
        }
        // Common coherent frames need one normalized solve, not 1820.
        if(Solve(matches,out var initial))Score(initial);
        if(best.Length<n)
        {
            var sample=new (double X,double Y,double U,double V)[4];
            // Exhaust small sets, spread a bounded deterministic hypothesis
            // budget over the full combination space for larger sets.
            var total=n*(n-1)*(n-2)*(n-3)/24;
            var budget=Math.Min(total,384);var index=0;var chosen=0;
            for(var i=0;i<n-3;i++)
            for(var j=i+1;j<n-2;j++)
            for(var k=j+1;k<n-1;k++)
            for(var l=k+1;l<n;l++)
            {
                token.ThrowIfCancellationRequested();
                if(index++!=(int)((long)chosen*total/budget))continue;
                chosen++;
                sample[0]=matches[i];sample[1]=matches[j];
                sample[2]=matches[k];sample[3]=matches[l];
                if(!NonCollinear(sample) || !Solve(sample,out var candidate))continue;
                Score(candidate);
            }
        }
        var minimum=Math.Max(4,(int)Math.Ceiling(n*.6));
        if(best.Length<minimum)return false;
        // Reclassify after refinement; never update feature templates from
        // rejected correspondences. Two passes bound runtime deterministically.
        for(var pass=0;pass<3;pass++)
        {
            if(!Solve(best.Select(i=>matches[i]).ToArray(),out var refined))return false;
            var accepted=Enumerable.Range(0,n).Where(i=>
                Error(refined,matches[i])<=InlierError*InlierError).ToArray();
            if(accepted.Length<minimum)return false;
            if(accepted.SequenceEqual(best))
            {fit=refined;inliers=accepted;return true;}
            best=accepted;
        }
        return false;
    }

    internal static double Error(PlanarHomography t,(double X,double Y,double U,double V) p)
    {
        if(t.Denominator(p.X,p.Y)<.08)return double.PositiveInfinity;
        var q=t.Map(p.X,p.Y);
        var error=(q.X-p.U)*(q.X-p.U)+(q.Y-p.V)*(q.Y-p.V);
        return double.IsFinite(error)?error:double.PositiveInfinity;
    }

    private static bool NonCollinear(IReadOnlyList<(double X,double Y,double U,double V)> p)
    {
        // Scale-relative area test, not an absolute threshold that rejects
        // small but well-shaped regions near the corner of a 4K image.
        for(var i=0;i<p.Count-2;i++)
        for(var j=i+1;j<p.Count-1;j++)
        for(var k=j+1;k<p.Count;k++)
        {
            var a=p[i];var b=p[j];var c=p[k];
            static bool Valid(double x,double y,double u,double v)
            {
                var scale=Math.Max(x*x+y*y,u*u+v*v);
                return scale>1e-16 && Math.Abs(x*v-y*u)>scale*1e-4;
            }
            if(!Valid(b.X-a.X,b.Y-a.Y,c.X-a.X,c.Y-a.Y) ||
                !Valid(b.U-a.U,b.V-a.V,c.U-a.U,c.V-a.V))return false;
        }
        return true;
    }

    private static bool Solve(IReadOnlyList<(double X,double Y,double U,double V)> p,
        out PlanarHomography result)
    {
        result=default;
        if(p.Count<4)return false;
        // Hartley normalization: independent centering and RMS scaling
        // of both views. Solve the normalized inhomogeneous DLT with
        // column-pivoted, twice-orthogonalized QR (no normal equations).
        var sx=p.Average(q=>q.X);var sy=p.Average(q=>q.Y);
        var tx=p.Average(q=>q.U);var ty=p.Average(q=>q.V);
        var sr=Math.Sqrt(p.Average(q=>(q.X-sx)*(q.X-sx)+(q.Y-sy)*(q.Y-sy)));
        var tr=Math.Sqrt(p.Average(q=>(q.U-tx)*(q.U-tx)+(q.V-ty)*(q.V-ty)));
        if(sr<1e-8 || tr<1e-8 || !double.IsFinite(sr+tr))return false;
        var s=Math.Sqrt(2)/sr;var t=Math.Sqrt(2)/tr;
        var rows=p.Count*2;
        var a=new double[8,rows];var b=new double[rows];
        for(var i=0;i<p.Count;i++)
        {
            var q=p[i];var x=(q.X-sx)*s;var y=(q.Y-sy)*s;
            var u=(q.U-tx)*t;var v=(q.V-ty)*t;var k=i*2;
            a[0,k]=x;a[1,k]=y;a[2,k]=1;a[6,k]=-u*x;a[7,k]=-u*y;b[k]=u;
            a[3,k+1]=x;a[4,k+1]=y;a[5,k+1]=1;a[6,k+1]=-v*x;a[7,k+1]=-v*y;b[k+1]=v;
        }
        var r=new double[8,8];var yb=new double[8];var permutation=Enumerable.Range(0,8).ToArray();
        double Dot(int i,int j)
        {
            double value=0;for(var k=0;k<rows;k++)value+=a[i,k]*a[j,k];
            return value;
        }
        double first=0;
        for(var i=0;i<8;i++)
        {
            var pivot=i;var norm=Dot(i,i);
            for(var j=i+1;j<8;j++){var d=Dot(j,j);if(d>norm){norm=d;pivot=j;}}
            if(pivot!=i)
            {
                for(var k=0;k<rows;k++)(a[i,k],a[pivot,k])=(a[pivot,k],a[i,k]);
                for(var k=0;k<i;k++)(r[k,i],r[k,pivot])=(r[k,pivot],r[k,i]);
                (permutation[i],permutation[pivot])=(permutation[pivot],permutation[i]);
            }
            var length=Math.Sqrt(norm);
            if(i==0)first=length;
            if(!double.IsFinite(length) || length<=Math.Max(1e-12,first*1e-6))return false;
            r[i,i]=length;
            for(var k=0;k<rows;k++){a[i,k]/=length;yb[i]+=a[i,k]*b[k];}
            for(var j=i+1;j<8;j++)
            {
                // Reorthogonalization limits cancellation for narrow regions.
                for(var pass=0;pass<2;pass++)
                {
                    var projection=Dot(i,j);r[i,j]+=projection;
                    for(var k=0;k<rows;k++)a[j,k]-=projection*a[i,k];
                }
            }
        }
        var z=new double[8];var h=new double[8];
        for(var i=7;i>=0;i--)
        {
            var value=yb[i];for(var j=i+1;j<8;j++)value-=r[i,j]*z[j];
            z[i]=value/r[i,i];h[permutation[i]]=z[i];
        }
        // H = inverse(T_destination) * H_normalized * T_source.
        var g=h[6]*s;var hh=h[7]*s;var w=1-g*sx-hh*sy;
        var ax=h[0]*s;var bx=h[1]*s;var cx=h[2]-ax*sx-bx*sy;
        var dx=h[3]*s;var ex=h[4]*s;var fx=h[5]-dx*sx-ex*sy;
        if(!double.IsFinite(w) || Math.Abs(w)<1e-10)return false;
        var candidate=new PlanarHomography((ax/t+tx*g)/w,(bx/t+tx*hh)/w,(cx/t+tx*w)/w,
            (dx/t+ty*g)/w,(ex/t+ty*hh)/w,(fx/t+ty*w)/w,g/w,hh/w);
        var determinant=candidate.A*(candidate.E-candidate.F*candidate.H)-
            candidate.B*(candidate.D-candidate.F*candidate.G)+
            candidate.C*(candidate.D*candidate.H-candidate.E*candidate.G);
        if(!double.IsFinite(determinant) || Math.Abs(determinant)<1e-10 ||
            p.Any(q=>!double.IsFinite(Error(candidate,q))))return false;
        result=candidate;return true;
    }
}
