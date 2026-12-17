using System.Text.Json;
using Avalonia.Input;

namespace CrypticVideo.Services;

/// <summary>Application-wide editing accelerators. Project documents never
/// contain user keyboard preferences. Invalid/duplicate overrides are ignored.</summary>
internal static class EditingShortcuts
{
    internal sealed record Command(string Id, string Label, string Default);
    internal static readonly IReadOnlyList<Command> Commands = new[]
    {
        new Command("CommandPalette", "Open command palette", "Ctrl+Shift+P"),
        new Command("Save", "Save project", "Ctrl+S"),
        new Command("SaveAs", "Save project as", "Ctrl+Shift+S"),
        new Command("Open", "Open project", "Ctrl+O"),
        new Command("New", "New project", "Ctrl+N"),
        new Command("Export", "Delivery workspace", "Ctrl+E"),
        new Command("Undo", "Undo", "Ctrl+Z"),
        new Command("Redo", "Redo", "Ctrl+Y"),
        new Command("Copy", "Copy clips", "Ctrl+C"),
        new Command("Paste", "Paste clips", "Ctrl+V"),
        new Command("CopyAttributes", "Copy clip attributes", "Ctrl+Shift+C"),
        new Command("MatchColours", "Automatically match clip colours", "Ctrl+Alt+Shift+C"),
        new Command("MotionTemplates", "Browse motion graphics templates", "Ctrl+Alt+Shift+G"),
        new Command("BeatEditor", "Music beat detection and montage editing", "Ctrl+Alt+Shift+B"),
        new Command("BeatSnap", "Toggle snap-to-beat", "Alt+B"),
        new Command("PasteAttributes", "Paste selected clip attributes", "Ctrl+Shift+V"),
        new Command("BatchEffects", "Batch edit effects on selected clips", "Ctrl+Alt+B"),
        new Command("SourceRecord", "Open Source / Record monitor", "Ctrl+Alt+I"),
        new Command("PasteInsert", "Paste insert", "Ctrl+Shift+I"),
        new Command("PasteOverwrite", "Paste overwrite", "Ctrl+Alt+P"),
        new Command("PreciseTrim", "Precise trim", "Ctrl+Alt+T"),
        new Command("ProfessionalTrim", "Open professional trim monitor", "Ctrl+Alt+Shift+M"),
        new Command("TrimMonitorBack", "Trim monitor: minus one frame", "Ctrl+Left"),
        new Command("TrimMonitorForward", "Trim monitor: plus one frame", "Ctrl+Right"),
        new Command("TrimMonitorFiveBack", "Trim monitor: minus five frames", "Ctrl+Shift+Left"),
        new Command("TrimMonitorFiveForward", "Trim monitor: plus five frames", "Ctrl+Shift+Right"),
        new Command("TrimMonitorRippleIn", "Trim monitor: ripple in", "Ctrl+Alt+D1"),
        new Command("TrimMonitorRippleOut", "Trim monitor: ripple out", "Ctrl+Alt+D2"),
        new Command("TrimMonitorRollIn", "Trim monitor: roll in", "Ctrl+Alt+D3"),
        new Command("TrimMonitorRollOut", "Trim monitor: roll out", "Ctrl+Alt+D4"),
        new Command("TrimMonitorSlip", "Trim monitor: slip", "Ctrl+Alt+D5"),
        new Command("TrimMonitorSlide", "Trim monitor: slide", "Ctrl+Alt+D6"),
        new Command("TrimMonitorLoop", "Trim monitor: toggle cut loop", "Ctrl+Space"),
        new Command("TransitionLibrary", "Professional transition library", "Ctrl+Alt+Shift+W"),
        new Command("PrecisionEdit", "Precision timeline editing", "Ctrl+Alt+Shift+T"),
        new Command("NextGap", "Next empty gap", "Ctrl+Shift+G"),
        new Command("PreviousGap", "Previous empty gap", "Ctrl+Alt+G"),
        new Command("RemoveGap", "Close gap at playhead", "Ctrl+Alt+R"),
        new Command("ZoomFit", "Zoom timeline to fit", "Ctrl+Shift+F"),
        new Command("ZoomSelection", "Zoom to selected clips", "Ctrl+Alt+F"),
        new Command("ZoomIn", "Zoom timeline in", "OemPlus"),
        new Command("ZoomOut", "Zoom timeline out", "OemMinus"),
        new Command("ZoomFrames", "Zoom to individual frames", "Ctrl+Alt+Z"),
        new Command("SelectAll", "Select all clips", "Ctrl+A"),
        new Command("Split", "Split at playhead", "Ctrl+K"),
        new Command("Delete", "Delete selected", "Delete"),
        new Command("RippleDelete", "Ripple delete", "Shift+Delete"),
        new Command("Link", "Link clips", "Ctrl+L"),
        new Command("Unlink", "Unlink clips", "Ctrl+Shift+L"),
        new Command("Snap", "Toggle snapping", "S"),
        new Command("Marker", "Add/remove marker", "M"),
        new Command("SelectTool", "Selection tool", "V"),
        new Command("RippleTool", "Ripple tool", "R"),
        new Command("RollTool", "Roll tool", "T"),
        new Command("SlipTool", "Slip tool", "Y"),
        new Command("SlideTool", "Slide tool", "U"),
        new Command("ShuttleBack", "Reverse shuttle", "J"),
        new Command("ShuttleStop", "Stop shuttle", "K"),
        new Command("ShuttleForward", "Forward shuttle", "L"),
        new Command("StepBack", "Previous frame", "Left"),
        new Command("StepForward", "Next frame", "Right"),
        new Command("PrevEdit", "Previous edit point", "Up"),
        new Command("NextEdit", "Next edit point", "Down"),
        new Command("PrevMarker", "Previous marker", "PageUp"),
        new Command("NextMarker", "Next marker", "PageDown"),
        new Command("Play", "Play / pause", "Space"),
        // Navigation
        new Command("StepFiveBack", "Back five frames", "Shift+Left"),
        new Command("StepFiveForward", "Forward five frames", "Shift+Right"),
        new Command("StepSecondBack", "Back one second", "Alt+Left"),
        new Command("StepSecondForward", "Forward one second", "Alt+Right"),
        new Command("TimelineStart", "Go to timeline start", "Home"),
        new Command("TimelineEnd", "Go to timeline end", "End"),
        new Command("GoTimecode", "Go to timecode", "Ctrl+G"),
        // Trimming
        new Command("MarkIn", "Mark In point", "I"),
        new Command("MarkOut", "Mark Out point", "O"),
        new Command("RippleTrimStart", "Ripple trim start to playhead", "Q"),
        new Command("RippleTrimEnd", "Ripple trim end to playhead", "W"),
        new Command("SelectMarkedRange", "Select clips within In/Out points", "Ctrl+Alt+J"),
        new Command("RippleDeleteMarked", "Ripple delete In/Out range", "Ctrl+Shift+J"),
        // Clip manipulation
        new Command("NudgeLeft", "Nudge clip one frame left", "Alt+Shift+Left"),
        new Command("NudgeRight", "Nudge clip one frame right", "Alt+Shift+Right"),
        new Command("MoveTrackUp", "Move clip one track up", "Shift+Up"),
        new Command("MoveTrackDown", "Move clip one track down", "Shift+Down"),
        new Command("DuplicateClip", "Duplicate selected clips", "Ctrl+D"),
        new Command("SelectAtPlayhead", "Select clip at playhead", "Ctrl+Alt+U"),
        // Keyframes
        new Command("AddKeyframe", "Add keyframe at playhead", "Ctrl+Alt+K"),
        new Command("RemoveKeyframe", "Remove keyframe at playhead", "Ctrl+Shift+K"),
        new Command("PreviousKeyframe", "Previous keyframe", "Alt+PageUp"),
        new Command("NextKeyframe", "Next keyframe", "Alt+PageDown"),
        // Audio
        new Command("MuteAudioTrack", "Mute selected audio track", "Ctrl+Shift+M"),
        new Command("NormalizeMaster", "Toggle master loudness normalization", "Ctrl+Alt+N"),
        new Command("AudioKeyframe", "Add volume keyframe", "Ctrl+Alt+M"),
        new Command("AudioFadeIn", "Add audio fade-in", "Ctrl+Alt+H"),
        new Command("AudioFadeOut", "Add audio fade-out", "Ctrl+Shift+H"),
        // Workspace
        new Command("WorkspaceEditing", "Editing workspace", "Ctrl+D1"),
        new Command("WorkspaceColour", "Colour workspace", "Ctrl+D2"),
        new Command("WorkspaceAudio", "Audio workspace", "Ctrl+D3"),
        new Command("WorkspaceEffects", "Effects workspace", "Ctrl+D4"),
        new Command("FocusTimeline", "Focus timeline", "Ctrl+Alt+L"),
        new Command("ToggleTimelineWindow", "Detach / dock timeline window", "Ctrl+Alt+Shift+L"),
        new Command("FullscreenPreview", "Toggle fullscreen preview", "F"),
        new Command("MaximizeViewer", "Maximize panel under pointer", "Ctrl+Alt+V")
    };

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "keyboard-shortcuts.json");

    internal static Dictionary<string, string> Defaults() =>
        Commands.ToDictionary(c => c.Id, c => c.Default, StringComparer.Ordinal);

    /// <summary>Reject modifier-only bindings and conflicting gestures.
    /// Non-modified letters are only handled outside text input controls.</summary>
    internal static bool TryParse(string? text, out Key key,
        out KeyModifiers modifiers, out string canonical)
    {
        key = Key.None; modifiers = KeyModifiers.None; canonical = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Trim().Split('+', StringSplitOptions.TrimEntries);
        if (parts.Length is < 1 or > 4) return false;
        var hasKey = false;
        foreach (var part in parts)
        {
            var modifier = part.ToLowerInvariant() switch
            {
                "ctrl" or "control" => KeyModifiers.Control,
                "shift" => KeyModifiers.Shift,
                "alt" => KeyModifiers.Alt,
                _ => KeyModifiers.None
            };
            if (modifier != KeyModifiers.None)
            {
                if (hasKey || (modifiers & modifier) != 0) return false;
                modifiers |= modifier;
                continue;
            }
            if (hasKey || !Enum.TryParse<Key>(part, true, out key) ||
                !Enum.IsDefined(key) || key == Key.None ||
                key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
                    or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
                return false;
            hasKey = true;
        }
        if (!hasKey) return false;
        canonical = (modifiers.HasFlag(KeyModifiers.Control) ? "Ctrl+" : "") +
            (modifiers.HasFlag(KeyModifiers.Alt) ? "Alt+" : "") +
            (modifiers.HasFlag(KeyModifiers.Shift) ? "Shift+" : "") +
            key;
        return true;
    }

    internal static bool Validate(IReadOnlyDictionary<string, string> bindings,
        out string problem)
    {
        var gestures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cmd in Commands)
        {
            if (!bindings.TryGetValue(cmd.Id, out var entry) ||
                !TryParse(entry, out _, out _, out var canonical))
            {
                problem = $"Invalid shortcut for {cmd.Label}. Example: Ctrl+K.";
                return false;
            }
            if (!gestures.Add(canonical))
            {
                problem = $"Shortcut {canonical} is already assigned to another action.";
                return false;
            }
        }
        problem = "";
        return true;
    }

    internal static Dictionary<string, string> Load()
    {
        var defaults = Defaults();
        try
        {
            if (!File.Exists(FilePath)) return defaults;
            var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(
                File.ReadAllText(FilePath));
            if (saved is null) return defaults;

            // Preserve existing user choices first. New defaults may overlap
            // a previously customized shortcut; never reset the entire
            // preference file just because a new command was introduced.
            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            var occupied = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var cmd in Commands)
            {
                if (!saved.TryGetValue(cmd.Id, out var custom) ||
                    !TryParse(custom, out _, out _, out var key) ||
                    !occupied.Add(key)) continue;
                merged[cmd.Id] = custom;
            }
            foreach (var cmd in Commands)
            {
                if (merged.ContainsKey(cmd.Id)) continue;
                TryParse(cmd.Default, out var key, out _, out var canonical);
                var choice = cmd.Default;
                if (occupied.Contains(canonical))
                {
                    // The old user binding wins; give the new command a
                    // distinct modifier-rich default that can be edited in
                    // Keyboard Shortcuts afterwards.
                    foreach (var prefix in new[]
                    {
                        "Ctrl+Alt+Shift+", "Ctrl+Shift+", "Ctrl+Alt+",
                        "Alt+Shift+"
                    })
                    {
                        var candidate = prefix + key;
                        if (!TryParse(candidate, out _, out _, out var alternate) ||
                            occupied.Contains(alternate)) continue;
                        choice = candidate;
                        canonical = alternate;
                        break;
                    }
                }
                merged[cmd.Id] = choice;
                occupied.Add(canonical);
            }
            return Validate(merged, out _) ? merged : defaults;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                    or JsonException) { return defaults; }
    }

    internal static void Save(IReadOnlyDictionary<string, string> bindings)
    {
        if (!Validate(bindings, out var problem))
            throw new ArgumentException(problem);
        AtomicFile.WriteAllText(FilePath, JsonSerializer.Serialize(bindings,
            new JsonSerializerOptions { WriteIndented = true }));
    }

    internal static string? Match(IReadOnlyDictionary<string, string> bindings,
        Key key, KeyModifiers modifiers)
    {
        // Only these modifiers participate in editor keyboard commands.
        modifiers &= KeyModifiers.Control | KeyModifiers.Shift | KeyModifiers.Alt;
        foreach (var command in Commands)
        {
            if (!bindings.TryGetValue(command.Id, out var shortcut) ||
                !TryParse(shortcut, out var assigned, out var required, out _))
                continue;
            if (key == assigned && modifiers == required) return command.Id;
        }
        return null;
    }
}
