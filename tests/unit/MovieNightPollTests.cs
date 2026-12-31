namespace SideRow.Desktop.Tests;

public class MovieNightPollTests
{
    [Fact]
    public void Common_movies_matcher_ranks_full_group_matches_first()
    {
        var libs = new Dictionary<string, IEnumerable<(string Title, int? Year)>>
        {
            ["p1"] = [("Arrival", 2016), ("Heat", 1995), ("Blade Runner 2049", 2017)],
            ["p2"] = [("arrival", 2016), ("Blade Runner 2049", 2017)],
            ["p3"] = [("Arrival!", 2016)]
        };

        var matches = CommonMoviesMatcher.Intersect(libs, minPeers: 2);
        Assert.Equal(2, matches.Length);
        Assert.Equal("Arrival", matches[0].DisplayTitle);
        Assert.True(matches[0].EveryoneHasIt);
        Assert.Equal(3, matches[0].AvailableCount);
        Assert.Equal("Blade Runner 2049", matches[1].DisplayTitle);
        Assert.False(matches[1].EveryoneHasIt);
    }

    [Fact]
    public void Poll_deduplicates_votes_and_breaks_ties_deterministically()
    {
        var poll = new MoviePollTracker();
        Assert.True(poll.Start(
        [
            new PollCandidate("a", "Arrival", 3, 3),
            new PollCandidate("b", "Heat", 3, 3),
            new PollCandidate("c", "Dune", 2, 3)
        ], "poll-1"));

        Assert.True(poll.CastVote("poll-1", "p1", "a"));
        Assert.True(poll.CastVote("poll-1", "p1", "b")); // replaces previous vote
        Assert.True(poll.CastVote("poll-1", "p2", "a"));
        Assert.False(poll.CastVote("poll-1", "p3", "missing"));
        Assert.False(poll.CastVote("wrong-id", "p3", "a"));

        var leaders = poll.GetLeaders();
        Assert.Equal(2, leaders.Length);

        var winner = poll.Close(deterministicSeed: 1);
        Assert.NotNull(winner);
        Assert.Equal(leaders[1].Id, winner!.Id);
        Assert.False(poll.Active);
    }
}
