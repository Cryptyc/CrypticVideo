using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using CrypticVideo.Models;

namespace CrypticVideo.Services;

/// <summary>Cache source identities until the observable bin changes.
/// Mutable media properties are read directly from the current asset.</summary>
internal sealed class TimelineMediaLookup
{
    private static readonly ConditionalWeakTable<ObservableCollection<MediaAsset>, TimelineMediaLookup> Lookups = new();
    private readonly ObservableCollection<MediaAsset> _media;
    private Dictionary<string, MediaAsset>? _byId;

    private TimelineMediaLookup(ObservableCollection<MediaAsset> media)
    {
        _media = media;
        media.CollectionChanged += (_, _) => _byId = null;
    }

    internal static Dictionary<string, MediaAsset> For(ObservableCollection<MediaAsset> media)
    {
        var lookup = Lookups.GetValue(media, value => new TimelineMediaLookup(value));
        if (lookup._byId is not null) return lookup._byId;
        var result = new Dictionary<string, MediaAsset>(StringComparer.Ordinal);
        foreach (var asset in lookup._media) result.TryAdd(asset.Id, asset);
        return lookup._byId = result;
    }
}
