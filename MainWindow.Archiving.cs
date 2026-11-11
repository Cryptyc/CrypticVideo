using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using CrypticVideo.Models;
using CrypticVideo.Services;

namespace CrypticVideo;

public partial class MainWindow
{
    private CancellationTokenSource? _archiveCancellation;
    private Window? _archiveWindow;

    private void ProjectArchive_Click(object? sender, RoutedEventArgs e)
    {
        if (_archiveWindow is not null)
        {
            _archiveWindow.Activate();
            return;
        }
        var dialog = new Window
        {
            Title = "Collect Project Files & Archive — CrypticVideo",
            Width = 770, Height = 700, MinWidth = 600, MinHeight = 515,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = Brush.Parse("#171B24")
        };
        _archiveWindow = dialog;
        var root = new StackPanel { Margin = new Thickness(20), Spacing = 12 };
        root.Children.Add(new TextBlock
        {
            Text = "PROJECT CONSOLIDATION & ARCHIVING",
            FontSize = 18, FontWeight = FontWeight.Bold,
            Foreground = Brush.Parse("#E8F0FC")
        });
        root.Children.Add(new TextBlock
        {
            Text = "Collect all media referenced by any sequence, including multicam " +
                "angles and external LUTs, into a portable copy. The current project " +
                "and original footage are never changed.",
            Foreground = Brush.Parse("#B7CAE0"), TextWrapping = TextWrapping.Wrap
        });

        var zip = new CheckBox { Content = "Create a single ZIP archive", IsChecked = true };
        root.Children.Add(zip);
        var trim = new CheckBox
        {
            Content = "Trim unused footage (lossless FFV1/FLAC where safe)"
        };
        root.Children.Add(trim);
        var handles = new NumericUpDown
        {
            Minimum = 0, Maximum = 30, Value = 2, Increment = 1,
            FormatString = "0.0", Width = 120
        };
        var handlesRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10, VerticalAlignment = VerticalAlignment.Center
        };
        handlesRow.Children.Add(new TextBlock
        {
            Text = "Trim handles (seconds)", Foreground = Brush.Parse("#CFDDF0"),
            VerticalAlignment = VerticalAlignment.Center
        });
        handlesRow.Children.Add(handles);
        root.Children.Add(handlesRow);
        trim.IsCheckedChanged += (_, _) => handles.IsEnabled = trim.IsChecked == true;
        handles.IsEnabled = false;

        root.Children.Add(new TextBlock
        {
            Text = "PROXY FILES", FontSize = 12, FontWeight = FontWeight.SemiBold,
            Foreground = Brush.Parse("#CFDFF6")
        });
        var proxies = new ComboBox
        {
            ItemsSource = new[]
            {
                "Exclude proxies (smallest bundle; re-create when opened)",
                "Include ready proxies (copy only existing compatible files)",
                "Regenerate proxies from packaged sources (slowest)"
            },
            SelectedIndex = 1
        };
        root.Children.Add(proxies);
        root.Children.Add(new TextBlock
        {
            Text = "Trimming is conservative: multicam, time-remapped and " +
                "stabilized sources retain their complete originals. Safe sources " +
                "are re-encoded into one contiguous FFV1/FLAC span with the " +
                "selected handles, and timeline source offsets are rebased.",
            TextWrapping = TextWrapping.Wrap, FontSize = 11,
            Foreground = Brush.Parse("#A9BFDA")
        });

        var estimate = new TextBlock { TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#C2D8EF") };
        root.Children.Add(estimate);
        var total = _project.Media.Count;
        var referenced = _project.Sequences.SelectMany(s => s.Clips)
            .Select(c => c.MediaId)
            .Concat(_project.Sequences.SelectMany(s => s.MulticamGroups)
                .SelectMany(g => g.Angles.Select(a => a.MediaId)
                    .Append(g.AudioMediaId)))
            .Where(s => !string.IsNullOrEmpty(s)).Distinct().ToHashSet();
        var required = _project.Media.Where(m => referenced.Contains(m.Id)).ToArray();
        static long ExistingSize(MediaAsset asset)
        {
            try { return asset.IsMissing ? 0 : new FileInfo(asset.FilePath).Length; }
            catch (IOException) { return 0; }
            catch (UnauthorizedAccessException) { return 0; }
        }
        var bytes = required.Sum(ExistingSize);
        estimate.Text = $"{required.Length}/{total} media assets referenced • " +
            $"{bytes / (1024d * 1024 * 1024):0.00} GiB input data before " +
            "optional transcoding, proxies and ZIP compression.";

        var status = new TextBlock
        {
            Text = "Ready to validate, collect and package the project.",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brush.Parse("#B3DDF5")
        };
        root.Children.Add(status);
        var meter = new ProgressBar { Minimum = 0, Maximum = 100, Height = 9 };
        root.Children.Add(meter);
        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 9,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        var start = new Button { Content = "Collect & archive…" };
        var cancel = new Button { Content = "Close" };
        buttons.Children.Add(cancel);
        buttons.Children.Add(start);
        root.Children.Add(buttons);

        void CloseOrCancel()
        {
            if (_archiveCancellation is not null)
            {
                _archiveCancellation.Cancel();
                status.Text = "Canceling archive and cleaning staged files…";
            }
            else dialog.Close();
        }
        cancel.Click += (_, _) => CloseOrCancel();
        dialog.Closing += (_, e) =>
        {
            if (_archiveCancellation is not null)
            {
                e.Cancel = true;
                CloseOrCancel();
            }
        };
        dialog.Closed += (_, _) => _archiveWindow = null;

        start.Click += async (_, _) =>
        {
            if (_archiveCancellation is not null) return;
            try
            {
                var preflight = ProjectIntegrityService.Check(_project);
                var hardErrors = preflight.Where(i =>
                    i.Severity == IntegritySeverity.Error).ToArray();
                if (hardErrors.Length > 0)
                    throw new InvalidDataException("Project integrity has " +
                        hardErrors.Length + " structural error(s). Run File > " +
                        "Validate Project and fix them before archiving.");
                var path = "";
                if (zip.IsChecked == true)
                {
                    var picked = await StorageProvider.SaveFilePickerAsync(
                        new FilePickerSaveOptions
                        {
                            Title = "Save portable project ZIP",
                            DefaultExtension = "zip",
                            SuggestedFileName = _project.ProjectName + "-archive.zip",
                            ShowOverwritePrompt = true,
                            FileTypeChoices = new[]
                            {
                                new FilePickerFileType("ZIP archive")
                                    { Patterns = new[] { "*.zip" } }
                            }
                        });
                    path = picked?.TryGetLocalPath() ?? "";
                    if (path.Length > 0 &&
                        !path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        path += ".zip";
                }
                else
                {
                    var folders = await StorageProvider.OpenFolderPickerAsync(
                        new FolderPickerOpenOptions
                        {
                            Title = "Choose parent folder for consolidated project",
                            AllowMultiple = false
                        });
                    var folder = folders.FirstOrDefault()?.TryGetLocalPath();
                    if (folder is not null)
                    {
                        var safe = string.Concat(_project.ProjectName.Select(ch =>
                            Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
                        if (string.IsNullOrWhiteSpace(safe)) safe = "CrypticVideo";
                        path = Path.Combine(folder, safe + "-consolidated");
                    }
                }
                if (string.IsNullOrWhiteSpace(path)) return;

                var current = _projectPath;
                var baseDirectory = current is null ?
                    Environment.CurrentDirectory :
                    Path.GetDirectoryName(Path.GetFullPath(current))!;
                var captured = ProjectFileService.Capture(_project,
                    Path.Combine(baseDirectory, "archive-snapshot.crypticvideo"),
                    _swapped,
                    WorkspaceGrid.ColumnDefinitions[0].Width.Value,
                    WorkspaceGrid.ColumnDefinitions[4].Width.Value);
                // Capture immutable data on the UI thread before any I/O
                // yields. The service serializes its own isolated copy.
                captured.ProjectName = _project.ProjectName;
                var options = new ProjectArchiveOptions(path,
                    zip.IsChecked == true, trim.IsChecked == true,
                    (double)(handles.Value ?? 2),
                    (ArchiveProxyMode)Math.Clamp(proxies.SelectedIndex, 0, 2));
                start.IsEnabled = false;
                zip.IsEnabled = false;
                trim.IsEnabled = false;
                proxies.IsEnabled = false;
                handles.IsEnabled = false;
                cancel.Content = "Cancel archive";
                using var cts = new CancellationTokenSource();
                _archiveCancellation = cts;
                var progress = new Progress<ProjectArchiveProgress>(p =>
                {
                    meter.Maximum = Math.Max(1, p.Total);
                    meter.Value = Math.Clamp(p.Completed, 0, meter.Maximum);
                    status.Text = p.Description;
                });
                try
                {
                    var result = await ProjectArchiveService.CreateAsync(
                        captured, baseDirectory, options, progress, cts.Token);
                    status.Text = $"Created {result.Path} • {result.MediaCount} media " +
                        $"• {result.TrimmedCount} trimmed • {result.ProxyCount} proxies" +
                        (result.Warnings.Count > 0 ?
                            $" • {result.Warnings.Count} note(s) in manifest." : ".");
                    meter.Value = meter.Maximum;
                    SetStatus("Project archive complete: " + result.Path);
                }
                catch (OperationCanceledException)
                {
                    status.Text = "Archive canceled; original project untouched.";
                }
                catch (Exception ex)
                {
                    DiagnosticsLog.Write("Project consolidation failed", ex);
                    status.Text = "Archive failed: " + ex.Message +
                        " (source project untouched).";
                }
                finally
                {
                    _archiveCancellation = null;
                    start.IsEnabled = true;
                    zip.IsEnabled = true;
                    trim.IsEnabled = true;
                    proxies.IsEnabled = true;
                    handles.IsEnabled = trim.IsChecked == true;
                    cancel.Content = "Close";
                }
            }
            catch (Exception ex)
            {
                DiagnosticsLog.Write("Archive preflight failed", ex);
                status.Text = "Cannot archive: " + ex.Message;
            }
        };

        dialog.Content = new ScrollViewer { Content = root };
        dialog.Show(this);
    }
}
