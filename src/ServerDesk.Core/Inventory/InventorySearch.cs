using System.Globalization;
using System.Text;

namespace ServerDesk.Core.Inventory;

public sealed record InventoryFilter(
    string? Query = null,
    ServerEnvironment? Environment = null,
    bool FavoritesOnly = false,
    Guid? GroupId = null,
    bool IncludeSubgroups = true);

/// <summary>
/// In-memory inventory search. Matches every whitespace-separated term against name, host, tags,
/// group path and notes, ignoring case, diacritics and the Turkish I/İ/ı/i distinction.
/// </summary>
public sealed class InventorySearch
{
    private readonly InventorySnapshot _snapshot;
    private readonly Dictionary<Guid, ServerGroup> _groups;
    private readonly Dictionary<Guid, string> _searchText;

    public InventorySearch(InventorySnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        _snapshot = snapshot;
        _groups = snapshot.Groups.ToDictionary(g => g.Id);
        var tags = snapshot.Tags.ToDictionary(t => t.Id, t => t.Name);

        _searchText = snapshot.Servers.ToDictionary(s => s.Id, s => Fold(string.Join('\n',
            s.Name,
            s.Host,
            string.Join(' ', s.TagIds.Select(id => tags.GetValueOrDefault(id, ""))),
            GroupPath(s.GroupId),
            s.Notes ?? "")));
    }

    /// <summary>"Parent › Child" for display, or empty when ungrouped.</summary>
    public string GroupPath(Guid? groupId)
    {
        var names = new List<string>();
        for (var id = groupId; id is { } current && _groups.TryGetValue(current, out var group); id = group.ParentId)
        {
            names.Add(group.Name);
            if (names.Count > _groups.Count) break; // guards against a cycle in damaged data
        }
        names.Reverse();
        return string.Join(" › ", names);
    }

    public IReadOnlyList<Server> Filter(InventoryFilter filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var terms = Fold(filter.Query ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var groups = filter.GroupId is { } root
            ? (filter.IncludeSubgroups ? Descendants(root) : [root])
            : null;

        return _snapshot.Servers
            .Where(s => filter.Environment is not { } env || s.Environment == env)
            .Where(s => !filter.FavoritesOnly || s.IsFavorite)
            .Where(s => groups is null || (s.GroupId is { } g && groups.Contains(g)))
            .Where(s => terms.All(term => _searchText[s.Id].Contains(term, StringComparison.Ordinal)))
            .OrderByDescending(s => s.IsFavorite)
            .ThenBy(s => s.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private HashSet<Guid> Descendants(Guid root)
    {
        var result = new HashSet<Guid> { root };
        var added = true;
        while (added)
        {
            added = false;
            foreach (var group in _snapshot.Groups)
            {
                if (group.ParentId is { } parent && result.Contains(parent) && result.Add(group.Id))
                    added = true;
            }
        }
        return result;
    }

    /// <summary>Lowercases, strips diacritics and maps İ/I/ı to i, so "sistem" finds "SİSTEM".</summary>
    public static string Fold(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var builder = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            builder.Append(c switch
            {
                'I' or 'ı' => 'i',
                _ => char.ToLowerInvariant(c),
            });
        }
        return builder.ToString();
    }
}
