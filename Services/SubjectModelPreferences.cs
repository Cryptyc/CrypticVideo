using System.Text.Json;

namespace CrypticVideo.Services;

internal sealed record SubjectModelSettings(string Path,string Sha256);

/// <summary>Machine-local trusted model selection; never imported from a project.</summary>
internal static class SubjectModelPreferences
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo","subject-model.json");
    internal static SubjectModelSettings? Load()
    {
        try
        {
            if(!File.Exists(FilePath) || new FileInfo(FilePath).Length>16384)return null;
            var value=JsonSerializer.Deserialize<SubjectModelSettings>(File.ReadAllText(FilePath));
            return value is not null && Path.IsPathFullyQualified(value.Path) &&
                value.Sha256 is {Length:64} && value.Sha256.All(Uri.IsHexDigit)?value:null;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {return null;}
    }
    internal static void Save(SubjectModelSettings? value) =>
        AtomicFile.WriteAllText(FilePath,JsonSerializer.Serialize(value));
}
