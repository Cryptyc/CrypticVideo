// Synthetic identity fixture: no decoder is used by transcript projection tests.
internal sealed class TranscriptTestRecording : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "transcript-" + Guid.NewGuid().ToString("N") + ".wav");
    public TranscriptTestRecording() => File.WriteAllText(Path, "recording");
    public void Dispose() { try { File.Delete(Path); } catch (IOException) { } }
}
