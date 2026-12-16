namespace CrypticVideo.Models;

/// <summary>Immutable embedded alpha bank, with clip-local crop offset.</summary>
public sealed record DenseSubjectMatte(string Data,double Offset=0,string? MediaId=null,double? SourceStart=null,double? AnalyzedDuration=null,SequenceFrameRate? AnalysisRate=null);
