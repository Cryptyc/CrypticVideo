using System.Text.Json;

namespace CrypticVideo.Services;

internal sealed record SubjectModelSettings(string Path,string Sha256);

/// <summary>Machine-local trusted model selection; never imported from a project.</summary>
internal static class SubjectModelPreferences
{
    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CrypticVideo","subject-model.json");
    private static readonly object Gate=new();
    private static bool _loaded;
    private static SubjectModelSettings? _current;
    internal static SubjectModelSettings? Load()
    {
        lock(Gate)
        {
            if(!_loaded){_current=Read(FilePath);_loaded=true;}
            return _current;
        }
    }
    internal static SubjectModelSettings? Read(string path)
    {
        try
        {
            if(!File.Exists(path) || new FileInfo(path).Length>16384)return null;
            var value=JsonSerializer.Deserialize<SubjectModelSettings>(File.ReadAllText(path));
            return value is not null && Path.IsPathFullyQualified(value.Path) &&
                value.Sha256 is {Length:64} && value.Sha256.All(Uri.IsHexDigit)?value:null;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {return null;}
    }
    internal static void Write(string path,SubjectModelSettings? value) =>
        AtomicFile.WriteAllText(path,JsonSerializer.Serialize(value));
    internal static void Save(SubjectModelSettings? value)
    {
        lock(Gate)
        {
            Write(FilePath,value);
            _current=value;_loaded=true;
        }
    }
}
