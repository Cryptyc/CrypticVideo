using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace CrypticVideo.Services;

/// <summary>
/// Validate user-selected .cube LUTs and provide FFmpeg a stable staging
/// path without user-controlled punctuation in its filename. The project
/// retains the ORIGINAL LUT path (relativized in project JSON).
/// </summary>
internal static class CubeLutService
{
    private const long MaxBytes = 32L * 1024 * 1024;
    private static readonly object Gate = new();

    public static void Validate(string path)
    {
        if (!Path.GetExtension(path).Equals(".cube", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Choose an Iridas .cube 3D LUT.");
        var file = new FileInfo(path);
        if (!file.Exists || file.Length <= 0 || file.Length > MaxBytes)
            throw new InvalidDataException("The LUT must be available and smaller than 32 MB.");

        var size = 0;
        var rows = 0;
        using var reader = new StreamReader(path);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            var content = line.Trim();
            if (content.Length == 0 || content[0] == '#') continue;
            var parts = content.Split((char[]?)null,
                StringSplitOptions.RemoveEmptyEntries);
            if (parts[0].Equals("LUT_1D_SIZE", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Only 3D .cube LUTs are supported.");
            if (parts[0].Equals("LUT_3D_SIZE", StringComparison.OrdinalIgnoreCase))
            {
                if (size != 0 || parts.Length != 2 ||
                    !int.TryParse(parts[1], out size) || size is < 2 or > 64)
                    throw new InvalidDataException("Invalid 3D LUT cube size (2–64).");
                continue;
            }
            if (parts[0] is "TITLE" or "DOMAIN_MIN" or "DOMAIN_MAX") continue;
            if (size == 0 || parts.Length != 3 ||
                !parts.All(part => double.TryParse(part, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var v) &&
                    double.IsFinite(v) && v is >= -2 and <= 2))
                throw new InvalidDataException("Invalid .cube LUT row.");
            rows++;
            if (rows > size * size * size)
                throw new InvalidDataException("Too many rows in 3D LUT.");
        }
        if (size == 0 || rows != size * size * size)
            throw new InvalidDataException("3D LUT is missing colour rows.");
    }

    public static string Filter(string originalPath)
    {
        var file = new FileInfo(originalPath);
        if (!file.Exists || file.Length > MaxBytes)
            throw new FileNotFoundException("The colour LUT is unavailable or too large.",
                originalPath);
        // Fast fingerprint of source identity & version, not the file
        // bytes. A path with quote/comma/semicolon may be selected, but
        // FFmpeg receives only a hex filename within the staging folder.
        var signature = file.FullName + ":" + file.LastWriteTimeUtc.Ticks + ":" +
            file.Length;
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(signature));
        var name = Convert.ToHexString(digest)[..32] + ".cube";
        var directory = Path.Combine(Path.GetTempPath(), "CrypticVideo", "ColourLuts");
        var destination = Path.Combine(directory, name);
        lock (Gate)
        {
            Directory.CreateDirectory(directory);
            if (!File.Exists(destination))
                File.Copy(file.FullName, destination);
        }
        var input = Path.GetFullPath(destination).Replace('\\', '/')
            .Replace(":", "\\:");
        // FFmpeg accepts RGBA for lut3d and preserves its alpha plane.
        // An explicit format=rgb24 here would make transparent overlays
        // opaque, so leave pixel-format negotiation to the filter itself.
        return ",lut3d=file='" + input +
            "':interp=tetrahedral";
    }
}
