using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

internal sealed class EffectCurvePreview : Control
{
    private KeyframeEasing _mode;
    private double _first,_second=1;
    private int _drag;
    private Rect Plot=>new(12,8,Math.Max(1,Bounds.Width-24),Math.Max(1,Bounds.Height-16));
    public event Action<double,double>? Edited;
    public EffectCurvePreview(){Height=100;ClipToBounds=true;}
    public void Show(KeyframeEasing mode,double first,double second)
    {_mode=mode;_first=first;_second=second;InvalidateVisual();}
    private Point At(double x,double y)=>new(Plot.X+x*Plot.Width,Plot.Bottom-y*Plot.Height);
    public override void Render(DrawingContext c)
    {
        base.Render(c);
        c.DrawRectangle(Brush.Parse("#121925"),new Pen(Brush.Parse("#415675")),Plot);
        var pen=new Pen(Brush.Parse("#70B9FA"),2);
        var last=At(0,0);
        for(var i=1;i<=96;i++)
        {
            var t=i/96d;
            var y=i==96?1:_mode==KeyframeEasing.Bezier?ClipKeyframeMath.Cubic(0,_first,_second,1,t):ClipKeyframeMath.Ease(t,_mode);
            var next=At(t,y);c.DrawLine(pen,last,next);last=next;
        }
        if(_mode!=KeyframeEasing.Bezier)return;
        var b=Brush.Parse("#FFD173");
        c.DrawLine(new Pen(b),At(0,0),At(1d/3,_first));
        c.DrawLine(new Pen(b),At(1,1),At(2d/3,_second));
        c.DrawEllipse(b,null,At(1d/3,_first),4,4);c.DrawEllipse(b,null,At(2d/3,_second),4,4);
    }
    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if(_mode!=KeyframeEasing.Bezier||!IsEnabled||!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)return;
        var p=e.GetPosition(this);
        double D(Point q)=>(q.X-p.X)*(q.X-p.X)+(q.Y-p.Y)*(q.Y-p.Y);
        var a=D(At(1d/3,_first));var b=D(At(2d/3,_second));
        if(Math.Min(a,b)>100)return;
        _drag=a<=b?1:2;e.Pointer.Capture(this);e.Handled=true;
    }
    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);if(_drag==0||!IsEnabled)return;
        var y=Math.Clamp((Plot.Bottom-e.GetPosition(this).Y)/Plot.Height,0,1);
        if(_drag==1)_first=Math.Min(y,_second);else _second=Math.Max(y,_first);
        Edited?.Invoke(_first,_second);InvalidateVisual();e.Handled=true;
    }
    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {base.OnPointerReleased(e);if(_drag==0)return;_drag=0;e.Pointer.Capture(null);e.Handled=true;}
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {base.OnPointerCaptureLost(e);_drag=0;}
}
