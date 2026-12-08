using Sextant.Core;

namespace Sextant.Indexer;

/// <summary>Exact name frequencies with a capped set of distinct locations per name.</summary>
internal sealed class UnboundNameCounts
{
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public void Add(string name, string path, int line)
    {
        var entry = GetEntry(name);
        entry.Count++;
        if (entry.Locations.Count < BindingHealthBuilder.MaxUnboundLocations)
            entry.AddLocation((path, line));
    }

    public void MergeFrom(UnboundNameCounts other)
    {
        foreach (var (name, source) in other._entries)
        {
            var entry = GetEntry(name);
            entry.Count += source.Count;
            foreach (var location in source.Locations)
                entry.AddLocation(location);
        }
    }

    public IEnumerable<UnboundNameSample> Samples(string? checkoutRoot) =>
        _entries.Select(pair => new UnboundNameSample(pair.Key, pair.Value.Count,
            pair.Value.Locations.Select(location =>
            {
                var (path, line) = location;
                if (checkoutRoot != null && Path.IsPathRooted(path))
                    path = Path.GetRelativePath(checkoutRoot, path);
                return $"{path.Replace('\\', '/')}:{line}";
            }).ToArray()));

    private Entry GetEntry(string name)
    {
        if (!_entries.TryGetValue(name, out var entry))
            _entries.Add(name, entry = new Entry());
        return entry;
    }

    private sealed class Entry
    {
        public long Count { get; set; }
        public List<(string Path, int Line)> Locations { get; } = [];

        public void AddLocation((string Path, int Line) location)
        {
            if (Locations.Count < BindingHealthBuilder.MaxUnboundLocations && !Locations.Contains(location))
                Locations.Add(location);
        }
    }
}
