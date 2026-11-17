using Avalonia;
using Avalonia.Input;
using Avalonia.Media;
using CrypticVideo.Models;

namespace CrypticVideo.Controls;

/// <summary>Separate review pins from the existing draggable edit markers:
/// note pins live in the lower half of the ruler. Clicking a pin opens its
/// thread without altering or moving timeline markers.</summary>
public partial class TimelineView
{
    private readonly IBrush _reviewNormal = Brush.Parse("#6ECBD7");
    private readonly IBrush _reviewHigh = Brush.Parse("#F7C66D");
    private readonly IBrush _reviewBlocking = Brush.Parse("#F07D85");
    private readonly IBrush _reviewResolved = Brush.Parse("#68819D");

    public event Action<string>? ReviewCommentRequested;

    private void DrawReviewPins(DrawingContext context,
        double viewportLeft, double viewportRight)
    {
        if (Project is null) return;
        // Clustering is intentionally lightweight; pin count is bounded by
        // ReviewRules.MaxComments, and only visible pins are drawn.
        foreach (var note in Project.ActiveSequence.ReviewComments
            .OrderBy(n => n.Start))
        {
            var x = XAt(note.Start);
            if (x < viewportLeft || x > viewportRight) continue;
            var brush = note.Status == ReviewStatus.Resolved
                ? _reviewResolved
                : note.Priority switch
                {
                    ReviewPriority.Blocking => _reviewBlocking,
                    ReviewPriority.High => _reviewHigh,
                    _ => _reviewNormal
                };
            context.DrawEllipse(brush, new Pen(_header, 1),
                new Point(x, 23), 5.5, 5.5);
        }
    }

    private bool TryHandleReviewPress(PointerPressedEventArgs e, Point point)
    {
        if (Project is null || point.X < HeaderWidth ||
            point.Y < 16 || point.Y >= RulerHeight)
            return false;
        var note = Project.ActiveSequence.ReviewComments
            .OrderBy(n => Math.Abs(XAt(n.Start) - point.X))
            .FirstOrDefault(n => Math.Abs(XAt(n.Start) - point.X) <= 7);
        if (note is null) return false;
        ReviewCommentRequested?.Invoke(note.Id);
        e.Handled = true;
        return true;
    }
}
