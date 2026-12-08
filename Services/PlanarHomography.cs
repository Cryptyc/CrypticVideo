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

    private const double InlierError=.018; // normalized image-height units

    internal static bool TryFit(IReadOnlyList<(double X,double Y,double U,double V)> matches,
        CancellationToken token,out PlanarHomography fit)
    {
        fit=default;
        if(matches.Count is <4 or >16 || matches.Any(p=>
            !double.IsFinite(p.X+p.Y+p.U+p.V))) return false;
        var n=matches.Count;
        int[] best=Array.Empty<int>();
        var bestError=double.PositiveInfinity;
        var sample=new (double X,double Y,double U,double V)[4];
        for(var i=0;i<n-3;i++)
        for(var j=i+1;j<n-2;j++)
        for(var k=j+1;k<n-1;k++)
        for(var l=k+1;l<n;l++)
        {
            token.ThrowIfCancellationRequested();
            sample[0]=matches[i];sample[1]=matches[j];
            sample[2]=matches[k];sample[3]=matches[l];
            if(!NonCollinear(sample) || !Solve(sample,out var candidate)) continue;
            var inliers=new List<int>(n);
            double error=0;
            for(var q=0;q<n;q++)
            {
                var distance=Error(candidate,matches[q]);
                if(distance>InlierError*InlierError) continue;
                inliers.Add(q);error+=distance;
            }
            if(inliers.Count>best.Length ||
                (inliers.Count==best.Length && error<bestError))
            {
                best=inliers.ToArray();bestError=error;
            }
        }
        if(best.Length<Math.Max(4,(int)Math.Ceiling(n*.6))) return false;
        var consensus=best.Select(i=>matches[i]).ToArray();
        if(!Solve(consensus,out var refined)) return false;
        if(consensus.Any(p=>Error(refined,p)>InlierError*InlierError*2)) return false;
        fit=refined;
        return true;
    }

    private static double Error(PlanarHomography t,(double X,double Y,double U,double V) p)
    {
        if(t.Denominator(p.X,p.Y)<.08) return double.PositiveInfinity;
        var q=t.Map(p.X,p.Y);
        var error=(q.X-p.U)*(q.X-p.U)+(q.Y-p.V)*(q.Y-p.V);
        return double.IsFinite(error)?error:double.PositiveInfinity;
    }

    private static bool NonCollinear((double X,double Y,double U,double V)[] p)
    {
        // A four-point homography needs a nondegenerate quadrilateral in
        // both views; no three points may be nearly collinear.
        for(var i=0;i<2;i++)
        for(var j=i+1;j<3;j++)
        for(var k=j+1;k<4;k++)
        {
            var a=p[i];var b=p[j];var c=p[k];
            var source=(b.X-a.X)*(c.Y-a.Y)-(b.Y-a.Y)*(c.X-a.X);
            var target=(b.U-a.U)*(c.V-a.V)-(b.V-a.V)*(c.U-a.U);
            if(Math.Abs(source)<.001 || Math.Abs(target)<.001) return false;
        }
        return true;
    }

    private static bool Solve(IReadOnlyList<(double X,double Y,double U,double V)> p,
        out PlanarHomography result)
    {
        result=default;
        // Accumulate A^T A and A^T b, then pivoted elimination. Inputs are
        // bounded normalized coordinates, avoiding pixel-scale conditioning.
        var matrix=new double[8,9];
        Span<double> row=stackalloc double[8];
        foreach(var point in p)
        {
            var (x,y,u,v)=point;
            row.Clear();row[0]=x;row[1]=y;row[2]=1;row[6]=-u*x;row[7]=-u*y;
            Accumulate(matrix,row,u);
            row.Clear();row[3]=x;row[4]=y;row[5]=1;row[6]=-v*x;row[7]=-v*y;
            Accumulate(matrix,row,v);
        }
        for(var col=0;col<8;col++)
        {
            var pivot=col;
            for(var r=col+1;r<8;r++)
                if(Math.Abs(matrix[r,col])>Math.Abs(matrix[pivot,col])) pivot=r;
            if(Math.Abs(matrix[pivot,col])<1e-9) return false;
            for(var c=col;c<=8;c++)
                (matrix[col,c],matrix[pivot,c])=(matrix[pivot,c],matrix[col,c]);
            var divisor=matrix[col,col];
            for(var c=col;c<=8;c++) matrix[col,c]/=divisor;
            for(var r=0;r<8;r++)
            {
                if(r==col) continue;
                var factor=matrix[r,col];
                for(var c=col;c<=8;c++) matrix[r,c]-=factor*matrix[col,c];
            }
        }
        var h=Enumerable.Range(0,8).Select(i=>matrix[i,8]).ToArray();
        if(h.Any(x=>!double.IsFinite(x))) return false;
        var determinant=h[0]*(h[4]-h[5]*h[7])-h[1]*(h[3]-h[5]*h[6])+
            h[2]*(h[3]*h[7]-h[4]*h[6]);
        if(Math.Abs(determinant)<1e-5) return false;
        result=new(h[0],h[1],h[2],h[3],h[4],h[5],h[6],h[7]);
        return true;
    }

    private static void Accumulate(double[,] matrix,ReadOnlySpan<double> row,double value)
    {
        for(var i=0;i<8;i++)
        {
            for(var j=0;j<8;j++) matrix[i,j]+=row[i]*row[j];
            matrix[i,8]+=row[i]*value;
        }
    }
}
