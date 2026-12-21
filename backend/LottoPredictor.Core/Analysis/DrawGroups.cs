namespace LottoPredictor.Core.Analysis;

public sealed record DrawGroup(int Start, IReadOnlyList<DrawEvent> Rounds)
{
    public int End => Start + Rounds.Count;
    public bool Complete => Rounds.Count == Rounds.Max(r => r.ExpectedRounds);
}

public static class DrawGroups
{
    public static IReadOnlyList<DrawGroup> Build(IReadOnlyList<DrawEvent> draws)
    {
        var groups = new List<DrawGroup>();
        for (int start = 0; start < draws.Count;)
        {
            int end = start + 1;
            while (end < draws.Count && draws[start].Grouped &&
                   draws[end].DrawNumber == draws[start].DrawNumber && draws[end].Date == draws[start].Date)
                end++;
            groups.Add(new DrawGroup(start, draws.Skip(start).Take(end - start).ToArray()));
            start = end;
        }
        return groups;
    }

    public static int BoundaryAtOrAfter(IReadOnlyList<DrawEvent> draws, int index) =>
        Build(draws).FirstOrDefault(g => g.Start >= index)?.Start ?? draws.Count;

    public static double AnyRoundProbability(IEnumerable<double> probabilities) =>
        1 - probabilities.Aggregate(1.0, (miss, p) => miss * (1 - p));
}
