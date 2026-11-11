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
        new Command("Save", "Save project", "Ctrl+S"),
        new Command("SaveAs", "Save project as", "Ctrl+Shift+S"),
        new Command("Open", "Open project", "Ctrl+O"),
        new Command("New", "New project", "Ctrl+N"),
        new Command("Export", "Delivery workspace", "Ctrl+E"),
        new Command("Undo", "Undo", "Ctrl+Z"),
        new Command("Redo", "Redo", "Ctrl+Y"),
        new Command("Copy", "Copy clips", "Ctrl+C"),
        new Command("Paste", "Paste clips", "Ctrl+V"),
        new Command("SourceRecord", "Open Source / Record monitor", "Ctrl+Alt+I"),
        new Command("PasteInsert", "Paste insert", "Ctrl+Shift+I"),
        new Command("PasteOverwrite", "Paste overwrite", "Ctrl+Alt+P"),
        new Command("PreciseTrim", "Precise trim", "Ctrl+Alt+T"),
        new Command("NextGap", "Next empty gap", "Ctrl+Shift+G"),
        new Command("PreviousGap", "Previous empty gap", "Ctrl+Alt+G"),
        new Command("RemoveGap", "Close gap at playhead", "Ctrl+Alt+R"),
        new Command("ZoomFit", "Zoom timeline to fit", "Ctrl+Shift+F"),
        new Command("ZoomSelection", "Zoom to selected clips", "Ctrl+Alt+F"),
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
        new Command("Play", "Play / pause", "Space")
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
            // Partial or outdated files retain defaults for newly added commands.
            foreach (var cmd in Commands)
                if (saved.TryGetValue(cmd.Id, out var value)) defaults[cmd.Id] = value;
            return Validate(defaults, out _) ? defaults : Defaults();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                    or JsonException) { return defaults; }
    }

    internal static void Save(IReadOnlyDictionary<string, string> bindings)
    {
        if (!Validate(bindings, out var problem))
            throw new ArgumentException(problem);
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(bindings,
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
