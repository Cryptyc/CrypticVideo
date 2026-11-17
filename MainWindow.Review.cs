using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

/// <summary>Offline review workflow across an active timeline. The review
/// window is modeless; edits use the main sequence's existing undo history.</summary>
public partial class MainWindow
{
    private Window? _reviewWindow;
    private TabControl? _reviewTabs;
    private ListBox? _reviewNoteList, _reviewVersionList;
    private ComboBox? _reviewFilter, _reviewPriority, _reviewTargetVersion,
        _reviewDecision;
    private TextBox? _reviewSearch, _reviewAuthor, _reviewMessage, _reviewEditText, _reviewStart,
        _reviewEnd, _reviewReply, _reviewVersionName, _reviewDecisionNote,
        _reviewPackageVideo;
    private TextBlock? _reviewStatus, _reviewDetail, _reviewComparison,
        _reviewApprovalStatus;
    private string[] _reviewVisibleIds = Array.Empty<string>();
    private string[] _reviewVersionIds = Array.Empty<string>();
    private string[] _reviewCompareIds = Array.Empty<string>();
    private CancellationTokenSource? _reviewPackageCancellation;
    private bool _reviewSyncing;
    private CheckBox? _reviewPictureChecked, _reviewAudioChecked,
        _reviewCaptionsChecked, _reviewFeedbackChecked;

    private void Review_Click(object? sender, RoutedEventArgs e)
    {
        if (_reviewWindow is not null)
        {
            _reviewWindow.Activate();
            RefreshReviewWorkspace();
            return;
        }
        var window = new Window
        {
            Title = "Review & Collaboration — CrypticVideo",
            Width = 970, Height = 805, MinWidth = 710, MinHeight = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#17202E")
        };
        _reviewWindow = window;
        var body = new StackPanel { Margin = new Thickness(18), Spacing = 10 };
        body.Children.Add(new TextBlock
        {
            Text = "REVIEW & COLLABORATION",
            FontWeight = FontWeight.Bold, FontSize = 20,
            Foreground = Brush.Parse("#E9F4FF")
        });
        body.Children.Add(new TextBlock
        {
            Text = "Comments and approvals stay with each sequence. " +
                "Create an edit-version snapshot, invite offline feedback " +
                "using a portable review package, then merge responses.",
            Foreground = Brush.Parse("#BFCFE5"),
            TextWrapping = TextWrapping.Wrap
        });

        var identity = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        identity.Children.Add(new TextBlock
        {
            Text = "Your name", VerticalAlignment = VerticalAlignment.Center,
            Foreground = Brush.Parse("#CDE1F6")
        });
        _reviewAuthor = new TextBox { Width = 230, Text = "Editor" };
        identity.Children.Add(_reviewAuthor);
        body.Children.Add(identity);

        var tabs = new TabControl { Height = 620 };
        _reviewTabs = tabs;
        tabs.ItemsSource = new[]
        {
            new TabItem { Header = "Timecoded feedback",
                Content = new ScrollViewer { Content = BuildReviewCommentsPanel() } },
            new TabItem { Header = "Versions & sign-off",
                Content = new ScrollViewer { Content = BuildReviewVersionPanel() } },
            new TabItem { Header = "Offline exchange",
                Content = new ScrollViewer { Content = BuildReviewExchangePanel() } }
        };
        tabs.SelectedIndex = 0;
        body.Children.Add(tabs);

        _reviewStatus = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#AEE1EF"),
            Text = "Ready. Review comments are linked to timeline seconds."
        };
        body.Children.Add(_reviewStatus);
        window.Content = new ScrollViewer { Content = body };
        window.Closed += (_, _) =>
        {
            _reviewPackageCancellation?.Cancel();
            _reviewWindow = null;
            _reviewTabs = null;
            _reviewNoteList = _reviewVersionList = null;
            _reviewStatus = _reviewDetail = _reviewComparison =
                _reviewApprovalStatus = null;
            _reviewVisibleIds = _reviewVersionIds =
                _reviewCompareIds = Array.Empty<string>();
        };
        RefreshReviewWorkspace();
        window.Show(this);
    }

    private StackPanel BuildReviewCommentsPanel()
    {
        var panel = new StackPanel { Spacing = 9, Margin = new Thickness(10) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        _reviewFilter = new ComboBox
        {
            ItemsSource = new[] { "All", "Open", "Resolved", "Blocking", "High" },
            SelectedIndex = 1, Width = 125
        };
        _reviewSearch = new TextBox { Width = 245,
            Watermark = "Search author or comment" };
        _reviewFilter.SelectionChanged += (_, _) => RefreshReviewComments();
        _reviewSearch.TextChanged += (_, _) => RefreshReviewComments();
        row.Children.Add(_reviewFilter); row.Children.Add(_reviewSearch);
        var previous = new Button { Content = "Previous open" };
        previous.Click += (_, _) => JumpReview(-1);
        var next = new Button { Content = "Next open" };
        next.Click += (_, _) => JumpReview(1);
        row.Children.Add(previous); row.Children.Add(next);
        panel.Children.Add(row);

        _reviewNoteList = new ListBox { Height = 172 };
        _reviewNoteList.SelectionChanged += (_, _) => ShowReviewDetail();
        panel.Children.Add(_reviewNoteList);
        _reviewDetail = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, MinHeight = 47,
            Foreground = Brush.Parse("#D1DFF2")
        };
        panel.Children.Add(new ScrollViewer
        {
            Content = _reviewDetail, Height = 112,
            VerticalScrollBarVisibility =
                Avalonia.Controls.Primitives.ScrollBarVisibility.Auto
        });
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 7
        };
        var go = new Button { Content = "Seek to comment" };
        go.Click += (_, _) => SeekToReviewNote();
        var resolve = new Button { Content = "Resolve / reopen" };
        resolve.Click += (_, _) => ToggleReviewResolved();
        actions.Children.Add(go); actions.Children.Add(resolve);
        panel.Children.Add(actions);
        var editRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        _reviewEditText = new TextBox
        {
            Width = 485, MaxLength = 4000,
            Watermark = "Edit selected comment text"
        };
        editRow.Children.Add(_reviewEditText);
        var edit = new Button { Content = "Update comment" };
        edit.Click += (_, _) => EditReviewComment();
        editRow.Children.Add(edit);
        panel.Children.Add(editRow);

        var replyRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        _reviewReply = new TextBox
        {
            Width = 480, MaxLength = 4000, Watermark = "Reply to selected thread"
        };
        replyRow.Children.Add(_reviewReply);
        var reply = new Button { Content = "Add reply" };
        reply.Click += (_, _) => AddReviewReply();
        replyRow.Children.Add(reply);
        panel.Children.Add(replyRow);

        panel.Children.Add(new TextBlock
        {
            Text = "NEW TIMECODED NOTE",
            Foreground = Brush.Parse("#E0E9F8"), FontWeight = FontWeight.SemiBold
        });
        var timing = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7 };
        _reviewStart = new TextBox { Width = 85, Text = "0.000" };
        _reviewEnd = new TextBox { Width = 85, Text = "0.000" };
        _reviewPriority = new ComboBox
        {
            ItemsSource = new[] { "Normal", "High", "Blocking" },
            SelectedIndex = 0, Width = 115
        };
        void TimeField(string label, Control field)
        {
            timing.Children.Add(new TextBlock
            {
                Text = label, VerticalAlignment = VerticalAlignment.Center,
                Foreground = Brush.Parse("#CEDBEC")
            });
            timing.Children.Add(field);
        }
        TimeField("Start (s)", _reviewStart);
        TimeField("End (s)", _reviewEnd);
        TimeField("Priority", _reviewPriority);
        var usePlayhead = new Button { Content = "Use playhead" };
        usePlayhead.Click += (_, _) =>
        {
            var t = _project.PlayheadSeconds.ToString("0.###", CultureInfo.InvariantCulture);
            _reviewStart.Text = t; _reviewEnd.Text = t;
        };
        timing.Children.Add(usePlayhead);
        panel.Children.Add(timing);
        _reviewMessage = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
            MinHeight = 65, MaxHeight = 110, MaxLength = 4000,
            Watermark = "What should be fixed, approved or checked?"
        };
        panel.Children.Add(_reviewMessage);
        var add = new Button
        {
            Content = "Add comment at timeline time",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        add.Click += (_, _) => AddReviewComment();
        panel.Children.Add(add);
        panel.Children.Add(new TextBlock
        {
            Text = "Open notes appear as coloured pins along the timeline " +
                "ruler. Click a pin to open its thread. Clip anchors are kept " +
                "when available; comments remain navigable if the clip is deleted.",
            Foreground = Brush.Parse("#ACC3DE"), TextWrapping = TextWrapping.Wrap
        });
        return panel;
    }

    private StackPanel BuildReviewVersionPanel()
    {
        var panel = new StackPanel { Margin = new Thickness(10), Spacing = 9 };
        var snapshot = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        _reviewVersionName = new TextBox
        {
            Width = 300, Watermark = "e.g. Director cut v3"
        };
        snapshot.Children.Add(_reviewVersionName);
        var capture = new Button { Content = "Capture current edit version" };
        capture.Click += (_, _) => CaptureReviewVersion();
        snapshot.Children.Add(capture);
        panel.Children.Add(snapshot);
        _reviewVersionList = new ListBox { Height = 165 };
        _reviewVersionList.SelectionChanged += (_, _) => UpdateReviewComparison();
        panel.Children.Add(_reviewVersionList);
        var compareRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        _reviewTargetVersion = new ComboBox { Width = 230 };
        _reviewTargetVersion.SelectionChanged += (_, _) => UpdateReviewComparison();
        compareRow.Children.Add(new TextBlock
        {
            Text = "Compare selected against",
            VerticalAlignment = VerticalAlignment.Center
        });
        compareRow.Children.Add(_reviewTargetVersion);
        var compare = new Button { Content = "Refresh differences" };
        compare.Click += (_, _) => UpdateReviewComparison();
        compareRow.Children.Add(compare);
        panel.Children.Add(compareRow);
        _reviewComparison = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap, Foreground = Brush.Parse("#C5DDF7"),
            MinHeight = 108
        };
        panel.Children.Add(_reviewComparison);
        panel.Children.Add(new TextBlock
        {
            Text = "Version snapshots compare clip source/placement/effects and " +
                "track, mixer, marker and colour changes. They do not duplicate " +
                "the footage or simulate historical video playback.",
            Foreground = Brush.Parse("#B5C9E2"), FontSize = 11,
            TextWrapping = TextWrapping.Wrap
        });
        panel.Children.Add(new TextBlock
        {
            Text = "APPROVALS & VERSION SIGN-OFF",
            FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#DCEBFF")
        });
        var signRow = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        _reviewDecision = new ComboBox
        {
            ItemsSource = new[] { "Approved", "Changes requested" },
            SelectedIndex = 0, Width = 160
        };
        _reviewDecisionNote = new TextBox
        {
            Width = 340, MaxLength = 2000,
            Watermark = "Reason or approval note"
        };
        signRow.Children.Add(_reviewDecision);
        signRow.Children.Add(_reviewDecisionNote);
        var sign = new Button { Content = "Record decision" };
        sign.Click += (_, _) => SignReviewVersion();
        signRow.Children.Add(sign);
        panel.Children.Add(signRow);
        var checklist = new StackPanel { Spacing = 5 };
        checklist.Children.Add(new TextBlock
        {
            Text = "Required for an approval decision:",
            Foreground = Brush.Parse("#C4D9EE")
        });
        _reviewPictureChecked = new CheckBox
        { Content = "Picture / transitions / graphics reviewed" };
        _reviewAudioChecked = new CheckBox
        { Content = "Audio / dialogue / loudness reviewed" };
        _reviewCaptionsChecked = new CheckBox
        { Content = "Captions / titles reviewed" };
        _reviewFeedbackChecked = new CheckBox
        { Content = "Blocking review feedback resolved" };
        checklist.Children.Add(_reviewPictureChecked);
        checklist.Children.Add(_reviewAudioChecked);
        checklist.Children.Add(_reviewCaptionsChecked);
        checklist.Children.Add(_reviewFeedbackChecked);
        panel.Children.Add(checklist);
        _reviewApprovalStatus = new TextBlock
        {
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#E1C586")
        };
        panel.Children.Add(_reviewApprovalStatus);
        return panel;
    }

    private StackPanel BuildReviewExchangePanel()
    {
        var panel = new StackPanel { Margin = new Thickness(10), Spacing = 12 };
        panel.Children.Add(new TextBlock
        {
            Text = "Share a portable ZIP containing offline interactive review.html, " +
                "editable review-feedback.json, and comments.csv. Optionally " +
                "include a previously rendered MP4. No account, upload or server.",
            Foreground = Brush.Parse("#C4D9F0"), TextWrapping = TextWrapping.Wrap
        });
        _reviewPackageVideo = new TextBox
        {
            Width = 560, IsReadOnly = true,
            Watermark = "Optional rendered MP4 to include"
        };
        var video = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8
        };
        video.Children.Add(_reviewPackageVideo);
        var choose = new Button { Content = "Choose MP4…" };
        choose.Click += async (_, _) =>
        {
            var files = await StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Choose a previously rendered MP4 to include",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("MP4 video")
                        {
                            Patterns = new[] { "*.mp4" }
                        }
                    }
                });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (path is not null) _reviewPackageVideo.Text = path;
        };
        video.Children.Add(choose);
        var clear = new Button { Content = "No video" };
        clear.Click += (_, _) => _reviewPackageVideo.Text = "";
        video.Children.Add(clear);
        panel.Children.Add(video);

        var export = new Button
        {
            Content = "Export interactive offline review package…",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        export.Click += async (_, _) => await ExportReviewPackageAsync();
        panel.Children.Add(export);
        var cancel = new Button { Content = "Cancel package creation" };
        cancel.Click += (_, _) => _reviewPackageCancellation?.Cancel();
        panel.Children.Add(cancel);
        panel.Children.Add(new TextBlock
        {
            Text = "Send the ZIP to collaborators. They can play the included " +
                "MP4, add timestamped notes and replies, change thread states, " +
                "record an approval/changes-requested decision, then download " +
                "review-feedback.json. Existing project files are not exposed.",
            Foreground = Brush.Parse("#B4CBE4"), TextWrapping = TextWrapping.Wrap
        });
        var import = new Button
        {
            Content = "Import returned review-feedback.json…",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        import.Click += async (_, _) => await ImportReviewFeedbackAsync();
        panel.Children.Add(import);
        panel.Children.Add(new TextBlock
        {
            Text = "Import checks the sequence and review version. New comments " +
                "and replies are merged by ID; newer resolved/open statuses " +
                "are accepted. Conflicting authored text or reused decision IDs " +
                "are retained locally and reported, never overwritten.",
            Foreground = Brush.Parse("#B4CBE4"), TextWrapping = TextWrapping.Wrap
        });
        return panel;
    }

    private void ReviewMessage(string message)
    {
        if (_reviewStatus is not null) _reviewStatus.Text = message;
        SetStatus(message);
    }

    private string Reviewer()
    {
        var author = (_reviewAuthor?.Text ?? "").Trim();
        if (author.Length is < 1 or > 100)
            throw new InvalidOperationException("Enter a reviewer name (up to 100 characters).");
        return author;
    }

    private double ReadReviewTime(TextBox? box)
    {
        if (!double.TryParse(box?.Text, NumberStyles.Float,
                CultureInfo.InvariantCulture, out var time) ||
            !double.IsFinite(time) || time < 0 || time > 24 * 3600)
            throw new InvalidOperationException(
                "Enter a sequence time between 0 and 86400 seconds.");
        return Math.Round(time * _project.FrameRate) / _project.FrameRate;
    }

    private void ChangeReviews(Action change)
    {
        CommitEdit();
        BeginEdit();
        change();
        CommitEdit();
        MarkDirty();
        Timeline.InvalidateVisual();
        RefreshReviewWorkspace();
    }

    private ReviewComment? SelectedReviewComment()
    {
        var index = _reviewNoteList?.SelectedIndex ?? -1;
        return index < 0 || index >= _reviewVisibleIds.Length ? null :
            _project.ActiveSequence.ReviewComments.FirstOrDefault(c =>
                c.Id == _reviewVisibleIds[index]);
    }

    private ReviewVersion? SelectedReviewVersion()
    {
        var index = _reviewVersionList?.SelectedIndex ?? -1;
        return index < 0 || index >= _reviewVersionIds.Length ? null :
            _project.ActiveSequence.ReviewVersions.FirstOrDefault(v =>
                v.Id == _reviewVersionIds[index]);
    }

    private void RefreshReviewWorkspace(string? selectedNoteId = null,
        string? selectedVersionId = null)
    {
        if (_reviewWindow is null || _reviewSyncing) return;
        _reviewSyncing = true;
        try
        {
            RefreshReviewComments(selectedNoteId);
            var versions = _project.ActiveSequence.ReviewVersions
                .OrderByDescending(v => v.CreatedUtc).ToArray();
            var wanted = selectedVersionId ?? SelectedReviewVersion()?.Id;
            _reviewVersionIds = versions.Select(v => v.Id).ToArray();
            if (_reviewVersionList is not null)
            {
                _reviewVersionList.ItemsSource = versions.Select(v =>
                    $"{v.CreatedUtc:yyyy-MM-dd HH:mm} UTC  ·  {v.Name}  ·  {v.Author}")
                    .ToArray();
                var found = Array.IndexOf(_reviewVersionIds, wanted);
                _reviewVersionList.SelectedIndex =
                    found >= 0 ? found : versions.Length == 0 ? -1 : 0;
            }
            _reviewCompareIds = new[] { "current" }.Concat(
                versions.Select(v => v.Id)).ToArray();
            if (_reviewTargetVersion is not null)
            {
                var previous = _reviewTargetVersion.SelectedIndex;
                _reviewTargetVersion.ItemsSource = new[] { "Current timeline" }
                    .Concat(versions.Select(v => v.Name +
                        " (" + v.CreatedUtc.ToString("yyyy-MM-dd HH:mm") + ")"))
                    .ToArray();
                _reviewTargetVersion.SelectedIndex =
                    Math.Clamp(previous, 0, _reviewCompareIds.Length - 1);
            }
        }
        finally { _reviewSyncing = false; }
        ShowReviewDetail();
        UpdateReviewComparison();
    }

    private void RefreshReviewComments(string? selectId = null)
    {
        if (_reviewWindow is null || _reviewNoteList is null) return;
        var previous = selectId ?? SelectedReviewComment()?.Id;
        var filter = _reviewFilter?.SelectedIndex ?? 0;
        var search = (_reviewSearch?.Text ?? "").Trim();
        var visible = _project.ActiveSequence.ReviewComments.Where(c =>
            (filter switch
            {
                1 => c.Status == ReviewStatus.Open,
                2 => c.Status == ReviewStatus.Resolved,
                3 => c.Priority == ReviewPriority.Blocking &&
                    c.Status == ReviewStatus.Open,
                4 => c.Priority == ReviewPriority.High &&
                    c.Status == ReviewStatus.Open,
                _ => true
            }) &&
            (search.Length == 0 ||
             c.Text.Contains(search, StringComparison.OrdinalIgnoreCase) ||
             c.Author.Contains(search, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(c => c.Start).ThenBy(c => c.CreatedUtc)
            .ToArray();
        var alreadySyncing = _reviewSyncing;
        _reviewSyncing = true;
        try
        {
            _reviewVisibleIds = visible.Select(c => c.Id).ToArray();
            _reviewNoteList.ItemsSource = visible.Select(c =>
                $"[{c.Status}] {c.Start:0.000}s  {c.Priority} · {c.Author}: " +
                (c.Text.Length > 75 ? c.Text[..75] + "…" : c.Text))
                .ToArray();
            _reviewNoteList.SelectedIndex =
                Array.IndexOf(_reviewVisibleIds, previous);
        }
        finally { _reviewSyncing = alreadySyncing; }
        ShowReviewDetail();
    }

    private void ShowReviewDetail()
    {
        if (_reviewDetail is null || _reviewSyncing) return;
        var c = SelectedReviewComment();
        _reviewDetail.Text = c is null
            ? "Select a comment to inspect its thread."
            : $"{c.Start:0.000}–{c.End:0.000}s · {c.Priority} · " +
              $"{c.Status} · {c.Author}\n{c.Text}\n" +
              $"Replies: {c.Replies?.Count ?? 0} · " +
              $"Updated: {c.UpdatedUtc:yyyy-MM-dd HH:mm} UTC" +
              (c.ClipId.Length > 0 && !_project.Clips.Any(clip =>
                  clip.Id == c.ClipId) ? "\nSource clip removed; timeline time retained." : "") +
              "\n" + string.Join("\n",
                  (c.Replies ?? Array.Empty<ReviewReply>())
                  .OrderBy(r => r.CreatedUtc)
                  .Select(r => $"{r.Author}: {r.Text}"));
        if (_reviewEditText is not null && !_reviewEditText.IsFocused)
            _reviewEditText.Text = c?.Text ?? "";
    }

    private void OpenReviewNote(string id)
    {
        Review_Click(null, null!);
        if (_reviewTabs is not null) _reviewTabs.SelectedIndex = 0;
        if (_reviewFilter is not null) _reviewFilter.SelectedIndex = 0;
        RefreshReviewWorkspace(id);
        SeekToReviewNote();
    }

    private void SeekToReviewNote()
    {
        var c = SelectedReviewComment();
        if (c is null) return;
        if (c.ClipId.Length > 0 && _project.Clips.Any(clip =>
            clip.Id == c.ClipId))
            Timeline.SelectClips(new[] { c.ClipId }, c.ClipId);
        SeekTo(c.Start);
    }

    private void JumpReview(int direction)
    {
        var ordered = _project.ActiveSequence.ReviewComments
            .Where(c => c.Status == ReviewStatus.Open)
            .OrderBy(c => c.Start).ToArray();
        var nearest = direction > 0
            ? ordered.FirstOrDefault(c => c.Start > _project.PlayheadSeconds + 0.0001)
                ?? ordered.FirstOrDefault()
            : ordered.LastOrDefault(c => c.Start < _project.PlayheadSeconds - 0.0001)
                ?? ordered.LastOrDefault();
        if (nearest is null)
        {
            ReviewMessage("No open review comments."); return;
        }
        OpenReviewNote(nearest.Id);
    }

    private void AddReviewComment()
    {
        try
        {
            var author = Reviewer();
            var start = ReadReviewTime(_reviewStart);
            var end = ReadReviewTime(_reviewEnd);
            if (end < start) throw new ArgumentException("End must follow start.");
            var text = (_reviewMessage?.Text ?? "").Trim();
            if (text.Length is < 1 or > 4000)
                throw new ArgumentException("Enter a comment between 1 and 4000 characters.");
            var sequence = _project.ActiveSequence;
            if (sequence.ReviewComments.Count >= ReviewRules.MaxComments)
                throw new InvalidOperationException("Review comment limit reached.");
            var clip = _project.Clips.FirstOrDefault(c =>
                c.Id == Timeline.SelectedClipId &&
                start >= c.Start && start <= c.Start + c.Duration);
            var now = DateTimeOffset.UtcNow;
            var item = new ReviewComment(Guid.NewGuid().ToString("N"),
                start, end, clip?.Id ?? "", author, text,
                (ReviewPriority)Math.Clamp(_reviewPriority?.SelectedIndex ?? 0, 0, 2),
                ReviewStatus.Open, now, now, Array.Empty<ReviewReply>());
            ChangeReviews(() => sequence.ReviewComments.Add(item));
            if (_reviewMessage is not null) _reviewMessage.Text = "";
            if (_reviewFilter is not null) _reviewFilter.SelectedIndex = 0;
            RefreshReviewWorkspace(item.Id);
            ReviewMessage("Added timecoded review comment.");
        }
        catch (Exception ex) { ReviewMessage("Cannot add comment: " + ex.Message); }
    }

    private void EditReviewComment()
    {
        try
        {
            var note = SelectedReviewComment() ??
                throw new InvalidOperationException("Select a review comment.");
            var text = (_reviewEditText?.Text ?? "").Trim();
            if (text.Length is < 1 or > 4000)
                throw new ArgumentException("Enter 1–4000 characters.");
            if (text == note.Text) return;
            var index = _project.ActiveSequence.ReviewComments.IndexOf(note);
            var updated = note with { Text = text,
                UpdatedUtc = DateTimeOffset.UtcNow };
            ChangeReviews(() => _project.ActiveSequence.ReviewComments[index] = updated);
            RefreshReviewWorkspace(note.Id);
            ReviewMessage("Review note updated. You can undo this change.");
        }
        catch (Exception ex) { ReviewMessage("Cannot edit comment: " + ex.Message); }
    }

    private void AddReviewReply()
    {
        try
        {
            var note = SelectedReviewComment();
            if (note is null) throw new InvalidOperationException("Select a review thread.");
            var text = (_reviewReply?.Text ?? "").Trim();
            if (text.Length is < 1 or > 4000)
                throw new InvalidOperationException("Enter a 1–4000 character reply.");
            var replies = (note.Replies ?? Array.Empty<ReviewReply>()).ToList();
            if (replies.Count >= ReviewRules.MaxReplies)
                throw new InvalidOperationException("This thread has 50 replies.");
            replies.Add(new ReviewReply(Guid.NewGuid().ToString("N"),
                Reviewer(), text, DateTimeOffset.UtcNow));
            var index = _project.ActiveSequence.ReviewComments.IndexOf(note);
            var updated = note with
            {
                Replies = replies.ToArray(), UpdatedUtc = DateTimeOffset.UtcNow
            };
            ChangeReviews(() => _project.ActiveSequence.ReviewComments[index] = updated);
            if (_reviewReply is not null) _reviewReply.Text = "";
            RefreshReviewWorkspace(note.Id);
            ReviewMessage("Reply added to the review thread.");
        }
        catch (Exception ex) { ReviewMessage("Cannot reply: " + ex.Message); }
    }

    private void ToggleReviewResolved()
    {
        var note = SelectedReviewComment();
        if (note is null) return;
        var index = _project.ActiveSequence.ReviewComments.IndexOf(note);
        var updated = note with
        {
            Status = note.Status == ReviewStatus.Open
                ? ReviewStatus.Resolved : ReviewStatus.Open,
            UpdatedUtc = DateTimeOffset.UtcNow
        };
        ChangeReviews(() => _project.ActiveSequence.ReviewComments[index] = updated);
        RefreshReviewWorkspace(note.Id);
        ReviewMessage($"Thread marked {updated.Status}.");
    }

    private void CaptureReviewVersion()
    {
        try
        {
            var version = ReviewService.Snapshot(_project,
                (_reviewVersionName?.Text ?? "").Trim(), Reviewer());
            ChangeReviews(() => _project.ActiveSequence.ReviewVersions.Add(version));
            RefreshReviewWorkspace(selectedVersionId: version.Id);
            ReviewMessage($"Captured {version.Name} with a deterministic edit fingerprint.");
        }
        catch (Exception ex) { ReviewMessage("Version snapshot failed: " + ex.Message); }
    }

    private void UpdateReviewComparison()
    {
        if (_reviewComparison is null || _reviewSyncing) return;
        var source = SelectedReviewVersion();
        if (source is null)
        {
            _reviewComparison.Text = "Capture or select a review version to compare.";
            if (_reviewApprovalStatus is not null)
                _reviewApprovalStatus.Text = "No review versions.";
            return;
        }
        var targetIndex = Math.Clamp(_reviewTargetVersion?.SelectedIndex ?? 0,
            0, Math.Max(0, _reviewCompareIds.Length - 1));
        var targetId = _reviewCompareIds.Length > targetIndex
            ? _reviewCompareIds[targetIndex] : "current";
        var target = targetId == "current"
            ? ReviewService.CurrentForComparison(_project)
            : _project.ActiveSequence.ReviewVersions.FirstOrDefault(v => v.Id == targetId)
                ?? ReviewService.CurrentForComparison(_project);
        var diff = ReviewService.Compare(source, target);
        _reviewComparison.Text = $"{source.Name} → {target.Name}: {diff.Summary}\n" +
            (source.Fingerprint == target.Fingerprint
                ? "Identical edit state.\n"
                : "Edit fingerprints differ.\n") +
            string.Join("\n", diff.Details.Take(12));
        var signoffs = _project.ActiveSequence.ReviewSignoffs.Where(s =>
            s.VersionId == source.Id).OrderByDescending(s => s.CreatedUtc).ToArray();
        var current = source.Fingerprint == ReviewService.CurrentFingerprint(_project);
        var approved = ReviewService.ApprovedForCurrent(_project, source);
        var blockers = _project.ActiveSequence.ReviewComments.Count(c =>
            c.Priority == ReviewPriority.Blocking &&
            c.Status == ReviewStatus.Open);
        if (_reviewApprovalStatus is not null)
            _reviewApprovalStatus.Text = (current
                ? approved ? "APPROVED for current edit" :
                    "NOT APPROVED for current edit"
                : "HISTORICAL SIGN-OFF: timeline has changed") +
                $" · {blockers} open blocker(s)\n" +
                string.Join("\n", signoffs.Take(8).Select(s =>
                    $"{s.Reviewer}: {s.Decision} @ {s.CreatedUtc:yyyy-MM-dd HH:mm} UTC — {s.Note}"));
    }

    private void SignReviewVersion()
    {
        try
        {
            var version = SelectedReviewVersion() ??
                throw new InvalidOperationException("Select a review version.");
            if (ReviewService.CurrentFingerprint(_project) != version.Fingerprint)
                throw new InvalidOperationException(
                    "This edit differs from the version. Capture a new review version before signing.");
            var decision = _reviewDecision?.SelectedIndex == 1
                ? ReviewDecision.ChangesRequested : ReviewDecision.Approved;
            if (decision == ReviewDecision.Approved &&
                _project.ActiveSequence.ReviewComments.Any(c =>
                    c.Status == ReviewStatus.Open &&
                    c.Priority == ReviewPriority.Blocking))
                throw new InvalidOperationException(
                    "Resolve all open blocking comments before approving.");
            var note = (_reviewDecisionNote?.Text ?? "").Trim();
            if (note.Length > 2000)
                throw new InvalidOperationException("Approval note exceeds 2000 characters.");
            if (_project.ActiveSequence.ReviewSignoffs.Count >= ReviewRules.MaxSignoffs)
                throw new InvalidOperationException("Sign-off history limit reached.");
            var checks = new[]
            {
                _reviewPictureChecked?.IsChecked == true,
                _reviewAudioChecked?.IsChecked == true,
                _reviewCaptionsChecked?.IsChecked == true,
                _reviewFeedbackChecked?.IsChecked == true
            };
            if (decision == ReviewDecision.Approved && checks.Any(c => !c))
                throw new InvalidOperationException(
                    "Complete all four quality checklist items before approving.");
            var signoff = new ReviewSignoff(Guid.NewGuid().ToString("N"),
                version.Id, Reviewer(), decision, note, DateTimeOffset.UtcNow,
                checks[0], checks[1], checks[2], checks[3]);
            ChangeReviews(() => _project.ActiveSequence.ReviewSignoffs.Add(signoff));
            RefreshReviewWorkspace(selectedVersionId: version.Id);
            ReviewMessage($"Recorded {decision} from {signoff.Reviewer} for {version.Name}.");
        }
        catch (Exception ex) { ReviewMessage("Cannot sign off: " + ex.Message); }
    }

    private async Task ExportReviewPackageAsync()
    {
        if (_reviewPackageCancellation is not null) return;
        try
        {
            var version = SelectedReviewVersion() ??
                throw new InvalidOperationException("Capture and select a version first.");
            var sequenceId = _project.ActiveSequenceId;
            var video = (_reviewPackageVideo?.Text ?? "").Trim();
            var selected = await StorageProvider.SaveFilePickerAsync(
                new FilePickerSaveOptions
                {
                    Title = "Export offline review package",
                    DefaultExtension = "zip",
                    SuggestedFileName = _project.ActiveSequence.Name + "-review.zip",
                    ShowOverwritePrompt = true,
                    FileTypeChoices = new[]
                    {
                        new FilePickerFileType("Review package")
                        {
                            Patterns = new[] { "*.zip" }
                        }
                    }
                });
            var path = selected?.TryGetLocalPath();
            if (path is null) return;
            if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                path += ".zip";
            if (sequenceId != _project.ActiveSequenceId)
                throw new InvalidOperationException(
                    "Active sequence changed. Start the export again.");
            if (version.Fingerprint != ReviewService.CurrentFingerprint(_project))
                throw new InvalidOperationException(
                    "The timeline has changed since this review version. Capture a new version.");
            using var cancellation = new CancellationTokenSource();
            _reviewPackageCancellation = cancellation;
            ReviewMessage("Creating offline review package…");
            await ReviewPackageService.ExportAsync(_project, version, path,
                video.Length == 0 ? null : video, cancellation.Token);
            ReviewMessage("Review package created: " + path);
        }
        catch (OperationCanceledException)
        {
            ReviewMessage("Review package creation cancelled.");
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Review package export failed", ex);
            ReviewMessage("Cannot export review package: " + ex.Message);
        }
        finally { _reviewPackageCancellation = null; }
    }

    private async Task ImportReviewFeedbackAsync()
    {
        try
        {
            var files = await StorageProvider.OpenFilePickerAsync(
                new FilePickerOpenOptions
                {
                    Title = "Import returned review-feedback.json",
                    AllowMultiple = false,
                    FileTypeFilter = new[]
                    {
                        new FilePickerFileType("Review feedback JSON")
                        {
                            Patterns = new[] { "*.json" }
                        }
                    }
                });
            var path = files.FirstOrDefault()?.TryGetLocalPath();
            if (path is null) return;
            if (new FileInfo(path).Length > 2 * 1024 * 1024)
                throw new InvalidDataException("Review feedback exceeds 2 MiB.");
            var sequenceId = _project.ActiveSequenceId;
            var incoming = ReviewService.Parse(await File.ReadAllTextAsync(path));
            if (sequenceId != _project.ActiveSequenceId)
                throw new InvalidOperationException("Active sequence changed during import.");
            ReviewService.MergeReport? report = null;
            ChangeReviews(() => report = ReviewService.Merge(
                _project.ActiveSequence, incoming));
            ReviewMessage(report?.ToString() ?? "No review changes.");
        }
        catch (Exception ex)
        {
            DiagnosticsLog.Write("Review feedback import failed", ex);
            ReviewMessage("Cannot import feedback: " + ex.Message);
        }
    }
}
