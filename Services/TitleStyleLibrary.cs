using System.Text.Json;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>User-wide title styles; styles are separate from project data
/// and never overwrite the selected clip's wording when applied.</summary>
internal sealed record SavedTitleStyle(string Name, TitleGraphic Graphic);

internal static class TitleStyleLibrary
{
    private static string PathName => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo", "title-styles.json");

    internal static IReadOnlyList<SavedTitleStyle> Load()
    {
        try
        {
            if (!File.Exists(PathName)) return Array.Empty<SavedTitleStyle>();
            var styles = JsonSerializer.Deserialize<List<SavedTitleStyle>>(
                File.ReadAllText(PathName)) ?? new();
            return styles.Where(s => s is not null &&
                !string.IsNullOrWhiteSpace(s.Name) && s.Name.Length <= 48 &&
                Valid(s.Graphic)).Take(30).ToArray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                    or JsonException) { return Array.Empty<SavedTitleStyle>(); }
    }

    private static bool Valid(TitleGraphic? graphic)
    {
        if (graphic is null) return false;
        try { GraphicOverlayService.Validate(graphic); return true; }
        catch (InvalidDataException) { return false; }
    }

    internal static TitleGraphic Apply(TitleGraphic style, TitleGraphic target) =>
        style with { Text = target.Text, Composition = target.Composition,
            TextUnit = target.TextUnit, TextUnitIndex = target.TextUnitIndex,
            SuppressText = target.SuppressText, SuppressPanel = target.SuppressPanel,
            RasterMask = target.RasterMask, ShapedTypography = target.ShapedTypography,
            Shapes = target.Composition is not null || target.SuppressText || target.SuppressPanel
                ? target.Shapes : style.Shapes,
            Layout = target.Composition is not null || target.SuppressText || target.SuppressPanel
                ? target.Layout : style.Layout };

    internal static void Save(string name, TitleGraphic graphic)
    {
        // Styles are appearance only; motion recipes live in the motion library.
        graphic = graphic with { Composition = null, TextUnit = MotionTextUnit.Whole,
            TextUnitIndex = -1, SuppressPanel = false, SuppressText = false,
            RasterMask = null, ShapedTypography = false };
        name = name.Trim();
        if (name.Length is < 1 or > 48 || !Valid(graphic))
            throw new ArgumentException("Enter a valid style name (1-48 characters).");
        var styles = Load().ToList();
        var index = styles.FindIndex(s =>
            string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase));
        var entry = new SavedTitleStyle(name, graphic);
        if (index >= 0) styles[index] = entry;
        else
        {
            if (styles.Count == 30) throw new InvalidOperationException(
                "Maximum 30 saved title styles.");
            styles.Add(entry);
        }
        AtomicFile.WriteAllText(PathName, JsonSerializer.Serialize(styles,
            new JsonSerializerOptions { WriteIndented = true }));
    }

    internal static void Delete(string name)
    {
        var styles = Load().Where(s => !string.Equals(s.Name, name,
            StringComparison.OrdinalIgnoreCase)).ToList();
        AtomicFile.WriteAllText(PathName, JsonSerializer.Serialize(styles,
            new JsonSerializerOptions { WriteIndented = true }));
    }
}
