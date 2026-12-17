using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private async void AssistedMontage_Click(object? sender, RoutedEventArgs e)
    {
        if (_closing || _loadingProject) return;
        var project = _project;
        var sequenceId = project.ActiveSequenceId;
        var settings = project.SequenceSettings;
        var window = new Window { Title = "AI-assisted project montage", Width = 820, Height = 720,
            MinWidth = 580, MinHeight = 440, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        var root = new StackPanel { Margin = new Thickness(16), Spacing = 8 };
        var query = new TextBox { Watermark = "Describe footage to find across imported videos" };
        var length = new TextBox { Text = "3" };
        var target = new TextBox { Text = "30" };
        var semantic = new CheckBox { Content = "Use configured local CLIP model", IsChecked = true };
        var audio = new CheckBox { Content = "Keep linked source audio", IsChecked = false };
        var search = new Button { Content = "Suggest montage" };
        var cancel = new Button { Content = "Cancel analysis", IsEnabled = false };
        var apply = new Button { Content = "Create independent sequence", IsEnabled = false };
        var up = new Button { Content = "Move selected up", IsEnabled = false };
        var down = new Button { Content = "Move selected down", IsEnabled = false };
        var remove = new Button { Content = "Remove selected", IsEnabled = false };
        var status = new TextBlock { Text = "Index videos in Intelligent Media Search first. Suggestions are approximate; review their order and remove unwanted shots.", TextWrapping = TextWrapping.Wrap };
        var list = new ListBox { Height = 280 };
        foreach (var control in new Control[] { query, new TextBlock { Text = "Shot length (seconds, 0.25–30)" }, length,
            new TextBlock { Text = "Maximum montage duration (seconds, up to 1800)" }, target, semantic, audio, search, cancel,
            list, up, down, remove, apply, status }) root.Children.Add(control);
        window.Content = new ScrollViewer { Content = root };
        var shots = new List<AssistedMontageService.Shot>();
        CancellationTokenSource? active = null;
        bool closed = false;
        bool Current() => !closed && !_closing && !_loadingProject && ReferenceEquals(project, _project) &&
            project.ActiveSequenceId == sequenceId && Equals(settings, project.SequenceSettings);
        double Read(TextBox field, double min, double max)
        {
            if (!double.TryParse(field.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                !double.IsFinite(value) || value < min || value > max)
                throw new ArgumentException("Enter a value between " + min + " and " + max + ".");
            return value;
        }
        void Refresh(int select = -1)
        {
            list.ItemsSource = shots.Select((s, i) =>
                $"{i + 1:00}  {s.Asset.Name}  {s.FirstFrame / settings.FrameRate.Value:0.00}s  " +
                $"({s.FrameCount / settings.FrameRate.Value:0.00}s)  {s.Label}").ToArray();
            list.SelectedIndex = select;
            apply.IsEnabled = shots.Count > 0 && active is null;
            up.IsEnabled = down.IsEnabled = remove.IsEnabled = shots.Count > 0 && active is null;
            status.Text = $"{shots.Count} shots, {shots.Sum(s => s.FrameCount) / settings.FrameRate.Value:0.00}s. Review and reorder before creating.";
        }
        void Move(int delta)
        {
            var i = list.SelectedIndex;
            if (active is not null || i < 0 || i + delta < 0 || i + delta >= shots.Count) return;
            (shots[i], shots[i + delta]) = (shots[i + delta], shots[i]);
            Refresh(i + delta);
        }
        up.Click += (_, _) => Move(-1);
        down.Click += (_, _) => Move(1);
        remove.Click += (_, _) =>
        {
            var i = list.SelectedIndex;
            if (active is not null || i < 0 || i >= shots.Count) return;
            shots.RemoveAt(i); Refresh(Math.Min(i, shots.Count - 1));
        };
        cancel.Click += (_, _) => active?.Cancel();
        window.Closed += (_, _) => { closed = true; active?.Cancel(); };
        search.Click += async (_, _) =>
        {
            if (active is not null || !Current()) return;
            using var cancellation = new CancellationTokenSource();
            active = cancellation;
            shots.Clear(); Refresh();
            search.IsEnabled = false; cancel.IsEnabled = true;
            try
            {
                var q = query.Text?.Trim() ?? "";
                if (q.Length is < 1 or > 512) throw new ArgumentException("Enter a visual query (1–512 characters).");
                var seconds = Read(length, .25, 30);
                var maximum = Read(target, .25, 1800);
                var assets = project.Media.Where(a => a.HasVideo && !a.IsStillImage && !a.IsMissing)
                    .Select(MediaLibraryService.Snapshot).ToArray();
                if (assets.Length == 0) throw new InvalidOperationException("No online video assets.");
                var config = MediaSearchPreferences.Load();
                bool useModel = semantic.IsChecked == true;
                status.Text = "Searching indexed footage…";
                var planned = await Task.Run(async () =>
                {
                    var token = cancellation.Token;
                    (string Key, float[] Vector)? embedding = null;
                    if (useModel) embedding = await IntelligentMediaSearch.EmbedAsync(config.Python, config.Visual, q, token);
                    var hits = await IntelligentMediaSearch.SearchAsync(assets, q, "visual", embedding, token, perAssetLimit: 12, shotSeconds: seconds);
                    return AssistedMontageService.Plan(hits, settings.FrameRate.Value, seconds, 100, maximum);
                }, cancellation.Token);
                cancellation.Token.ThrowIfCancellationRequested();
                if (!Current()) throw new InvalidOperationException("Project changed. Reopen montage.");
                shots.AddRange(planned);
                active = null; Refresh();
                if (shots.Count == 0) status.Text = "No indexed footage matched. Analyze media or change the query.";
            }
            catch (OperationCanceledException) { status.Text = "Cancelled; no sequence created."; }
            catch (Exception ex) { status.Text = "Montage analysis failed: " + ex.Message; }
            finally { active = null; search.IsEnabled = true; cancel.IsEnabled = false; }
        };
        apply.Click += (_, _) =>
        {
            if (active is not null || !Current() || shots.Count == 0) return;
            try
            {
                var created = AssistedMontageService.Assemble(project, settings, shots,
                    audio.IsChecked == true, "AI Montage " + (project.Sequences.Count + 1).ToString("00"));
                window.Close();
                MarkDirty();
                SwitchToSequence(created.Id);
                SetStatus("Created " + created.Name + ". Review suggested footage before delivery.");
            }
            catch (Exception ex) { status.Text = "Cannot create montage: " + ex.Message; }
        };
        await window.ShowDialog(this);
    }
}
