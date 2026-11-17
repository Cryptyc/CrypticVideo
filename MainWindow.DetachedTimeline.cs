using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;

namespace CrypticVideo;

/// <summary>
/// The timeline has one live ScrollViewer and one TimelineView. Floating
/// reparents that exact visual tree into an owned, resizable native window:
/// playback, timeline state, gestures, media drops, keyboard mappings and
/// undo/redo continue through the existing MainWindow event handlers.
/// </summary>
public partial class MainWindow
{
    private Window? _timelineWindow;
    private GridLength _timelineDockHeight = new(390);
    private GridLength _timelineSplitterHeight = new(5);
    private double _timelineFloatWidth = 1400;
    private double _timelineFloatHeight = 535;

    private void ToggleTimelineWindow_Click(object? sender, RoutedEventArgs e)
    {
        if (_timelineWindow is null) DetachTimeline();
        else DockTimeline();
    }

    private void UpdateTimelineWindowTitle()
    {
        if (_timelineWindow is not null)
            _timelineWindow.Title =
                "CrypticVideo — Timeline · " + _project.ActiveSequence.Name;
    }

    private void UpdateTimelineDockButtons()
    {
        var detached = _timelineWindow is not null;
        TimelineWindowToggle.Content = detached
            ? "Dock Timeline" : "Detach Timeline ↗";
        TimelineWindowMenuItem.Header = detached
            ? "Dock Timeline" : "Detach Timeline…";
        TimelineHeaderDockButton.Content = detached
            ? "↙ Dock" : "↗ Detach";
    }

    private void DetachTimeline()
    {
        if (_closing || _timelineWindow is not null) return;
        if (!ReferenceEquals(TimelineDockHost.Content, TimelinePanel))
            return;

        // Retain the user's current splitter position. Collapsing the
        // original dock gives all of its space to the preview workspace.
        _timelineDockHeight = EditorRootGrid.RowDefinitions[4].Height;
        _timelineSplitterHeight = EditorRootGrid.RowDefinitions[3].Height;

        var floating = new Window
        {
            Title = "CrypticVideo — Timeline · " +
                    _project.ActiveSequence.Name,
            Width = _timelineFloatWidth,
            Height = _timelineFloatHeight,
            MinWidth = 720,
            MinHeight = 300,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#0E1015")
        };

        // Frame stepping uses tunnelling; all other customisable shortcuts
        // use normal key bubbling. Attach both on the new native top-level
        // so shortcuts continue working when the main editor has no focus.
        floating.AddHandler(InputElement.KeyDownEvent,
            MainWindow_FrameStepKeyDown, RoutingStrategies.Tunnel);
        floating.KeyDown += MainWindow_KeyDown;

        TimelineDockHost.Content = null;
        floating.Content = TimelinePanel;
        EditorRootGrid.RowDefinitions[4].Height = new GridLength(0);
        EditorRootGrid.RowDefinitions[3].Height = new GridLength(0);
        TimelineSplitter.IsVisible = false;
        _timelineWindow = floating;
        UpdateTimelineDockButtons();

        floating.Closed += (_, _) =>
        {
            if (floating.WindowState == WindowState.Normal)
            {
                // Remember size for subsequent floating sessions. Location
                // is intentionally not persisted: a disconnected monitor
                // must never strand the timeline off-screen.
                if (floating.Bounds.Width >= 720)
                    _timelineFloatWidth = Math.Clamp(floating.Bounds.Width, 720, 8192);
                if (floating.Bounds.Height >= 300)
                    _timelineFloatHeight = Math.Clamp(floating.Bounds.Height, 300, 8192);
            }

            // Release the current top-level parent before reattaching.
            // Closing the main editor must NOT recreate the visual in a
            // disappearing dock.
            floating.Content = null;
            if (ReferenceEquals(_timelineWindow, floating))
                _timelineWindow = null;
            if (!_closing)
            {
                RestoreTimelineDock();
                SetStatus("Timeline docked back in the editor.");
            }
        };
        floating.Show(this);
        Timeline.Focus();
        Dispatcher.UIThread.Post(UpdateTimelineViewport,
            DispatcherPriority.Background);
        SetStatus("Timeline detached. Move or resize its window on another " +
            "monitor; close the window or click Dock Timeline to reattach.");
    }

    private void DockTimeline()
    {
        if (_timelineWindow is { } floating)
        {
            // Closed handler always reattaches the SAME TimelinePanel.
            floating.Close();
        }
        else if (!ReferenceEquals(TimelineDockHost.Content, TimelinePanel))
        {
            RestoreTimelineDock();
        }
    }

    private void RestoreTimelineDock()
    {
        if (!ReferenceEquals(TimelineDockHost.Content, TimelinePanel))
            TimelineDockHost.Content = TimelinePanel;
        EditorRootGrid.RowDefinitions[4].Height = _timelineDockHeight;
        EditorRootGrid.RowDefinitions[3].Height = _timelineSplitterHeight;
        TimelineSplitter.IsVisible = true;
        UpdateTimelineDockButtons();
        Timeline.Refresh();
        Dispatcher.UIThread.Post(UpdateTimelineViewport,
            DispatcherPriority.Background);
    }
}
