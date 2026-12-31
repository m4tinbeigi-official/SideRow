using System.Text.Json;

namespace SideRow.Desktop;

internal sealed record CommonMovieEntry(
    string MatchKey,
    string DisplayTitle,
    int? Year,
    int AvailableCount,
    int TotalPeers)
{
    public bool EveryoneHasIt => TotalPeers > 0 && AvailableCount == TotalPeers;
}

internal sealed record PollCandidate(string Id, string Title, int AvailableCount, int TotalPeers);

internal sealed record PollTally(string Id, string Title, int Votes, int AvailableCount, int TotalPeers);

/// <summary>
/// Matches titles present across multiple participants' libraries without uploading filenames or paths.
/// </summary>
internal static class CommonMoviesMatcher
{
    public static string BuildKey(string title, int? year)
    {
        var chars = title
            .Trim()
            .ToLowerInvariant()
            .Where(char.IsLetterOrDigit)
            .Take(80)
            .ToArray();
        var stem = new string(chars);
        if (stem.Length == 0)
            return "";
        return year is > 1880 and < 2200 ? $"{stem}:{year}" : stem;
    }

    public static CommonMovieEntry[] Intersect(
        IReadOnlyDictionary<string, IEnumerable<(string Title, int? Year)>> librariesByPeer,
        int minPeers = 2)
    {
        var totalPeers = librariesByPeer.Count;
        if (totalPeers < 1)
            return [];

        var seen = new Dictionary<string, (string Title, int? Year, HashSet<string> Peers)>(StringComparer.Ordinal);
        foreach (var (peerId, entries) in librariesByPeer)
        {
            foreach (var (title, year) in entries)
            {
                var key = BuildKey(title, year);
                if (key.Length == 0)
                    continue;

                if (!seen.TryGetValue(key, out var bucket))
                {
                    bucket = (title.Trim(), year, new HashSet<string>(StringComparer.Ordinal));
                    seen[key] = bucket;
                }
                bucket.Peers.Add(peerId);
            }
        }

        return seen
            .Where(kv => kv.Value.Peers.Count >= minPeers)
            .Select(kv => new CommonMovieEntry(
                kv.Key,
                kv.Value.Title,
                kv.Value.Year,
                kv.Value.Peers.Count,
                totalPeers))
            .OrderByDescending(e => e.EveryoneHasIt)
            .ThenByDescending(e => e.AvailableCount)
            .ThenBy(e => e.DisplayTitle, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}

/// <summary>
/// Tracks a blind movie-night vote among room participants with deterministic tie-breaking.
/// </summary>
internal sealed class MoviePollTracker
{
    public const int MaxCandidates = 12;
    public const int MaxTitleLength = 100;

    private readonly List<PollCandidate> candidates = [];
    private readonly Dictionary<string, string> votesByPeer = new(StringComparer.Ordinal);

    public bool Active { get; private set; }
    public string PollId { get; private set; } = "";
    public string? WinnerId { get; private set; }

    public bool Start(IEnumerable<PollCandidate> items, string? pollIdOverride = null)
    {
        Reset();
        foreach (var item in items.Take(MaxCandidates))
        {
            if (string.IsNullOrWhiteSpace(item.Id) || string.IsNullOrWhiteSpace(item.Title))
                continue;
            if (candidates.Any(c => c.Id == item.Id))
                continue;
            var cleanTitle = new string(item.Title.Trim().Where(c => !char.IsControl(c)).Take(MaxTitleLength).ToArray());
            if (cleanTitle.Length == 0)
                continue;
            candidates.Add(item with { Title = cleanTitle });
        }
        if (candidates.Count < 2)
        {
            candidates.Clear();
            return false;
        }
        Active = true;
        PollId = string.IsNullOrWhiteSpace(pollIdOverride) ? Guid.NewGuid().ToString("N") : pollIdOverride;
        return true;
    }

    public bool CastVote(string pollId, string peerId, string candidateId)
    {
        if (!Active || pollId != PollId || string.IsNullOrWhiteSpace(peerId))
            return false;
        if (!candidates.Any(c => c.Id == candidateId))
            return false;
        votesByPeer[peerId] = candidateId;
        return true;
    }

    public void RemovePeer(string peerId) => votesByPeer.Remove(peerId);

    public PollTally[] GetTallies() =>
        candidates
            .Select(c => new PollTally(
                c.Id,
                c.Title,
                votesByPeer.Values.Count(v => v == c.Id),
                c.AvailableCount,
                c.TotalPeers))
            .OrderByDescending(t => t.Votes)
            .ThenByDescending(t => t.AvailableCount)
            .ThenBy(t => t.Title, StringComparer.OrdinalIgnoreCase)
            .ToArray();

    public PollTally[] GetLeaders()
    {
        var tallies = GetTallies();
        if (tallies.Length == 0)
            return [];
        var top = tallies[0].Votes;
        return tallies.Where(t => t.Votes == top).ToArray();
    }

    /// <summary>Closes the poll and picks a deterministic winner across tied leaders.</summary>
    public PollTally? Close(ulong deterministicSeed)
    {
        if (!Active)
            return null;
        var leaders = GetLeaders();
        if (leaders.Length == 0)
        {
            Reset();
            return null;
        }
        var chosen = leaders[(int)(deterministicSeed % (ulong)leaders.Length)];
        WinnerId = chosen.Id;
        Active = false;
        return chosen;
    }

    public void Reset()
    {
        Active = false;
        PollId = "";
        WinnerId = null;
        candidates.Clear();
        votesByPeer.Clear();
    }

    public string SerializeCandidates() =>
        JsonSerializer.Serialize(candidates, JsonSerializerOptions.Web);

    public static PollCandidate[] ParseCandidates(string? json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 8_192)
            return [];
        try
        {
            return JsonSerializer.Deserialize<PollCandidate[]>(json, JsonSerializerOptions.Web) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
