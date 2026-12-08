using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>
/// Interactive monitor outline (not baked into render). Drag the centre to
/// reposition the selected mask or the lower-right handle to resize it.
/// Preview image is 16:9 and uses Uniform stretching inside this control.
/// </summary>
public sealed class MaskOverlay : Control
{
    private bool _dragging;
    private bool _resizing;
    private int _vertexIndex = -1;
    private int _tangent = 0; // -1 incoming, +1 outgoing
    private Point _origin;
    private double _initialX, _initialY, _initialWidth, _initialHeight;

    public ClipMask? Mask { get; private set; }
    /// <summary>Width/height of the active sequence canvas.</summary>
    public double CanvasAspect { get; set; } = ViewerCanvas.FrameAspect;
    public int TessellationPixels { get; set; } = 3840;
    public double RasterWidth { get; set; } = 1;
    public double RasterHeight { get; set; } = 1;
    public double Zoom { get; set; } = 1;
    public double Rotation { get; set; }
    public double OffsetX { get; set; }
    public double OffsetY { get; set; }
    internal CrypticVideo.Services.MaskMotionTracker.TrackingSample? TrackingSample { get; set; }
    public double ClipTime { get; private set; }
    public bool Editable { get; private set; }
    public event Action? EditStarted;
    public event Action<double, double, double, double>? Edited;
    public event Action<int, double, double>? VertexEdited;
    public event Action<int, bool, double, double>? TangentEdited;
    public event Action<int>? VertexSelected;
    public event Action? EditFinished;

    public void Show(ClipMask? mask, double clipTime, bool editable)
    {
        Mask = mask;
        ClipTime = clipTime;
        Editable = editable;
        IsHitTestVisible = editable && mask is not null;
        InvalidateVisual();
    }

    private Rect ImageArea()
    {
        var canvas = ViewerCanvas.Area(Bounds.Size, CanvasAspect);
        var width = canvas.Width * RasterWidth * Zoom;
        var height = canvas.Height * RasterHeight * Zoom;
        var x = canvas.Center.X + canvas.Width * OffsetX;
        var y = canvas.Center.Y + canvas.Height * OffsetY;
        return new Rect(x-width/2,y-height/2,width,height);
    }

    private Matrix RotationMatrix(Rect frame)
    {
        var radians = Rotation * Math.PI / 180;
        var c=Math.Cos(radians);var s=Math.Sin(radians);
        var x=frame.Center.X;var y=frame.Center.Y;
        return new Matrix(c,s,-s,c,x-c*x+s*y,y-s*x-c*y);
    }

    private Point Unrotate(Point point, Rect frame)
    {
        var radians = -Rotation * Math.PI / 180;
        var c=Math.Cos(radians);var s=Math.Sin(radians);
        var x=point.X-frame.Center.X;var y=point.Y-frame.Center.Y;
        return new Point(frame.Center.X+c*x-s*y,frame.Center.Y+s*x+c*y);
    }

    private Rect MaskArea(Rect frame, double x, double y, double width, double height) =>
        new(frame.X + (x - width / 2) * frame.Width,
            frame.Y + (y - height / 2) * frame.Height,
            width * frame.Width, height * frame.Height);

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Mask is not { } mask) return;
        var frame = ImageArea();
        if (frame.Width <= 0 || frame.Height <= 0) return;
        var colour=TrackingSample?.State switch {
            CrypticVideo.Services.MaskMotionTracker.TrackingState.Lost=>"#FFFF7777",
            CrypticVideo.Services.MaskMotionTracker.TrackingState.LowConfidence=>"#FFFFBD66",
            CrypticVideo.Services.MaskMotionTracker.TrackingState.Reacquired=>"#FF78D9C0",
            CrypticVideo.Services.MaskMotionTracker.TrackingState.Offscreen=>"#FF91BEFF",
            _=>"#FFE6B35B" };
        using var rotation = context.PushTransform(RotationMatrix(frame));
        if (mask.Shape == ClipMaskShape.Polygon)
        {
            var points = mask.VerticesAt(ClipTime)
                .Select(v => new Point(frame.X + v.X * frame.Width,
                    frame.Y + v.Y * frame.Height)).ToArray();
            if (points.Length < 3) return;
            var pin=mask.Application==MaskApplication.CornerPin;
            var pen = new Pen(Brush.Parse(pin?"#FF80D7F2":colour), 2);
            var plan=mask.TessellationPlan(TessellationPixels);
            var nextIndices=mask.OutlineNextIndices(plan);
            var outlinePoints = mask.OutlineAt(ClipTime,plan).Select(v =>
                new Point(frame.X+v.X*frame.Width, frame.Y+v.Y*frame.Height)).ToArray();
            for (var i = 0; i < outlinePoints.Length; i++)
                context.DrawLine(pen,outlinePoints[i],outlinePoints[nextIndices[i]]);
            if (Editable)
            {
                var tangents = new Pen(Brush.Parse("#B9CDE4"),1);
                var vertices = mask.VerticesAt(ClipTime);
                for (var i = 0; i < points.Length; i++)
                {
                    var v = vertices[i];
                    foreach (var handle in new[] {
                        new Point(points[i].X+v.InX*frame.Width,points[i].Y+v.InY*frame.Height),
                        new Point(points[i].X+v.OutX*frame.Width,points[i].Y+v.OutY*frame.Height) })
                    {
                        if (handle == points[i]) continue;
                        context.DrawLine(tangents,points[i],handle);
                        context.DrawEllipse(Brush.Parse("#B9CDE4"),tangents,handle,3,3);
                    }
                    if(pin)
                        context.DrawRectangle(Brush.Parse("#FF80D7F2"),pen,
                            new Rect(points[i].X-5,points[i].Y-5,10,10));
                    else context.DrawEllipse(Brush.Parse("#FFE9D59D"),pen,points[i],4.5,4.5);
                }
            }
            return;
        }
        var centre = mask.CenterAt(ClipTime);
        var rect = MaskArea(frame, centre.X, centre.Y, mask.Width, mask.Height);
        var outline = new Pen(Brush.Parse(colour), 2);
        var feather = new Pen(Brush.Parse("#B7E8C47E"), 1);
        var bounds = new Rect(rect.X - mask.Feather * frame.Width,
            rect.Y - mask.Feather * frame.Height,
            rect.Width + 2 * mask.Feather * frame.Width,
            rect.Height + 2 * mask.Feather * frame.Height);
        if (mask.Shape == ClipMaskShape.Rectangle)
        {
            context.DrawRectangle(null, outline, rect);
            if (mask.Feather > 0) context.DrawRectangle(null, feather, bounds);
        }
        else
        {
            context.DrawEllipse(null, outline, rect.Center, rect.Width / 2, rect.Height / 2);
            if (mask.Feather > 0)
                context.DrawEllipse(null, feather, bounds.Center, bounds.Width / 2, bounds.Height / 2);
        }
        context.DrawLine(outline, new Point(rect.Center.X - 7, rect.Center.Y),
            new Point(rect.Center.X + 7, rect.Center.Y));
        context.DrawLine(outline, new Point(rect.Center.X, rect.Center.Y - 7),
            new Point(rect.Center.X, rect.Center.Y + 7));
        if (!Editable) return;
        context.DrawRectangle(Brush.Parse("#FFF4D591"), outline,
            new Rect(rect.Right - 5, rect.Bottom - 5, 10, 10));
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (!Editable || Mask is not { } mask ||
            !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        var frame = ImageArea();
        if (frame.Width <= 0 || frame.Height <= 0) return;
        var pos = Unrotate(e.GetPosition(this),frame);
        if (mask.Shape == ClipMaskShape.Polygon)
        {
            var vertices = mask.VerticesAt(ClipTime);
            var nearest = -1;
            _tangent = 0;
            var best = 15.0 * 15.0;
            var pin=mask.Application==MaskApplication.CornerPin;
            // Existing handles are independently draggable. Alt/Shift on
            // an anchor creates an incoming/outgoing handle from zero.
            for (var i = 0; !pin && i < vertices.Count; i++)
            {
                var v = vertices[i];
                foreach (var direction in new[] { -1, 1 })
                {
                    var hx = direction < 0 ? v.InX : v.OutX;
                    var hy = direction < 0 ? v.InY : v.OutY;
                    if (Math.Abs(hx)+Math.Abs(hy) < 1e-8) continue;
                    var px = frame.X + (v.X+hx)*frame.Width;
                    var py = frame.Y + (v.Y+hy)*frame.Height;
                    var d = Math.Pow(pos.X-px,2)+Math.Pow(pos.Y-py,2);
                    if (d >= best) continue;
                    best=d; nearest=i; _tangent=direction;
                }
            }
            for (var i = 0; i < vertices.Count; i++)
            {
                var vx = frame.X + vertices[i].X * frame.Width;
                var vy = frame.Y + vertices[i].Y * frame.Height;
                var sq = Math.Pow(pos.X - vx, 2) + Math.Pow(pos.Y - vy, 2);
                if (sq >= best) continue;
                best = sq;
                nearest = i;
                _tangent = pin?0:e.KeyModifiers.HasFlag(KeyModifiers.Alt) ? -1 :
                    e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? 1 : 0;
            }
            if (nearest < 0) return;
            _vertexIndex = nearest;
            _dragging = true;
            VertexSelected?.Invoke(nearest);
            e.Pointer.Capture(this);
            EditStarted?.Invoke();
            e.Handled = true;
            return;
        }
        _vertexIndex = -1;
        var centre = mask.CenterAt(ClipTime);
        var rect = MaskArea(frame, centre.X, centre.Y, mask.Width, mask.Height);
        var handle = new Point(rect.Right, rect.Bottom);
        _resizing = Math.Abs(pos.X - handle.X) < 13 &&
                    Math.Abs(pos.Y - handle.Y) < 13;
        if (!_resizing && !rect.Inflate(9).Contains(pos)) return;
        _dragging = true;
        _origin = pos;
        _initialX = centre.X;
        _initialY = centre.Y;
        _initialWidth = mask.Width;
        _initialHeight = mask.Height;
        e.Pointer.Capture(this);
        EditStarted?.Invoke();
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (!_dragging || Mask is null) return;
        var frame = ImageArea();
        if (frame.Width <= 0 || frame.Height <= 0) return;
        var pos = Unrotate(e.GetPosition(this),frame);
        if (_vertexIndex >= 0)
        {
            if (_tangent != 0)
            {
                var v = Mask.VerticesAt(ClipTime)[_vertexIndex];
                TangentEdited?.Invoke(_vertexIndex,_tangent < 0,
                    Math.Clamp((pos.X-frame.X)/frame.Width-v.X,-.5,.5),
                    Math.Clamp((pos.Y-frame.Y)/frame.Height-v.Y,-.5,.5));
                e.Handled = true;
                return;
            }
            VertexEdited?.Invoke(_vertexIndex,
                Math.Clamp((pos.X - frame.X) / frame.Width, 0, 1),
                Math.Clamp((pos.Y - frame.Y) / frame.Height, 0, 1));
            e.Handled = true;
            return;
        }
        var dx = (pos.X - _origin.X) / frame.Width;
        var dy = (pos.Y - _origin.Y) / frame.Height;
        var x = _initialX;
        var y = _initialY;
        var w = _initialWidth;
        var h = _initialHeight;
        if (_resizing)
        {
            w = Math.Clamp(w + 2 * dx, .02, 1.5);
            h = Math.Clamp(h + 2 * dy, .02, 1.5);
        }
        else
        {
            x = Math.Clamp(x + dx, 0, 1);
            y = Math.Clamp(y + dy, 0, 1);
        }
        Edited?.Invoke(x, y, w, h);
        e.Handled = true;
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        FinishDrag(e.Pointer);
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (_dragging)
        {
            _dragging = false;
            _vertexIndex = -1;
            EditFinished?.Invoke();
        }
    }

    private void FinishDrag(IPointer pointer)
    {
        if (!_dragging) return;
        _dragging = false;
        _vertexIndex = -1;
        pointer.Capture(null);
        EditFinished?.Invoke();
    }
}
