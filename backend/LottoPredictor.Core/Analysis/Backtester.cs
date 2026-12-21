namespace LottoPredictor.Core.Analysis;

public sealed record GroupBacktest(string StrategyName, int DrawNumber, DateOnly Date, bool Holdout,
    int[] Numbers, int[] RoundMatches, double Chance)
{
    public bool ThreePlus => RoundMatches.Any(m => m >= 3);
}

public sealed record StrategyBacktest(
    ScoringStrategy Strategy,
    int Evaluated,
    double AvgMatches,
    double StdMatches,
    double RecencyWeightedAvg, // exponential-decay average (half-life 50 draws): recent form
    int[] MatchCounts,
    int ThreePlusHits,
    double ThreePlusRate,
    double ThreePlusCiLow,
    double ThreePlusCiHigh); // index = number of matches 0..6

public sealed class BacktestReport
{
    public IReadOnlyList<GroupBacktest> Groups { get; init; } = [];
    public required IReadOnlyList<StrategyBacktest> Strategies { get; init; }
    public required IReadOnlyList<StrategyBacktest> SelectionStrategies { get; init; }
    public required StrategyBacktest Best { get; init; }
    public required double RandomExpectedMatches { get; init; }
    public required double RandomThreePlusProbability { get; init; }
    public required double RandomExpectedThreePlusHits { get; init; }
    public required double[] RandomMatchDistribution { get; init; } // P(k matches), k=0..6
    public required StrategyBacktest RandomSimulated { get; init; }
    public required string Verdict { get; init; }
    public required int WarmupDraws { get; init; }
    /// <summary>Number of chronological evaluation draws used to choose the strategy.</summary>
    public required int SelectionEvaluated { get; init; }
    /// <summary>Number of later, untouched evaluation draws used for the reported result.</summary>
    public required int HoldoutEvaluated { get; init; }

    /// <summary>Final multiplicative-weights distribution over strategies after the walk-forward
    /// run. This is what the hedge ensemble would use for the next real prediction.</summary>
    public required IReadOnlyDictionary<string, double> HedgeWeights { get; init; }

    /// <summary>Fixed-size set probabilities proportional to exp(temperature * sum of scores).
    /// Temperature is fitted on selection draws only; the holdout log score is relative to
    /// uniform sampling without replacement. This provides denser feedback than sparse hits.</summary>
    public required double InformationTemperature { get; init; }
    public required double InformationLogScore { get; init; }
    public required double InformationZ { get; init; }
    /// <summary>z-score of the chosen strategy's held-out average matches against the
    /// uniform expectation pick²/pool.</summary>
    public required double AvgMatchesZ { get; init; }
}

/// <summary>Walk-forward feature histories contain only strict prefixes. Callers must also
/// train candidate weights before the holdout, as AnalysisService does.</summary>
public static class Backtester
{
    public const string EnsembleName = "hedge-ensemble";

    /// <summary>Multiplicative-weights learning rate on the composite reward
    /// (<see cref="LearningSignals.Reward"/>). Shared by the backtest and the live hedge.</summary>
    public const double HedgeEta = 0.05;

    public static BacktestReport Run(
        IReadOnlyList<DrawEvent> draws,
        IReadOnlyList<ScoringStrategy> strategies,
        int evalWindow = 1000,
        int warmup = 150,
        int randomSeed = 20260831,
        int? configuredPoolSize = null,
        DateOnly? poolExpansionDate = null,
        Action<int, int>? onProgress = null,
        CancellationToken ct = default,
        Action<int, FeatureSet, DrawEvent>? onStep = null,
        IReadOnlyList<PoolRule>? ruleEras = null,
        bool includeOnlineInHedge = false,
        Action<FeatureSet, IReadOnlyList<DrawEvent>>? onGroup = null)
    {
        var groups = DrawGroups.Build(draws);
        int completeEnd = groups.TakeWhile(g => g.Complete).LastOrDefault()?.End ?? 0;
        draws = Prefix(draws, completeEnd);
        if (draws.Count <= warmup + 2)
            throw new InvalidOperationException($"Need more than {warmup + 2} draws to backtest.");

        int start = DrawGroups.BoundaryAtOrAfter(draws, Math.Max(warmup, draws.Count - evalWindow));
        int evaluated = draws.Count - start;
        int selectionCutoff = SelectionCutoff(draws, evalWindow, warmup);
        int selectionEvaluated = selectionCutoff - start;
        int holdoutEvaluated = evaluated - selectionEvaluated;
        if (holdoutEvaluated < 1)
            throw new InvalidOperationException("Need at least two evaluation draws to reserve a chronological holdout.");

        var matchLists = strategies.ToDictionary(s => s.Name, _ => new List<int>(evaluated));
        var scoreZLists = strategies.ToDictionary(s => s.Name, _ => new List<double>(evaluated));
        scoreZLists[EnsembleName] = new List<double>(evaluated);
        var ensembleMatches = new List<int>(evaluated);
        // Per step, per strategy: the score of every eligible ball and which balls were drawn,
        // kept so the information test can be run on whichever strategy is selected afterwards.
        var scoreSteps = strategies.ToDictionary(s => s.Name, _ => new List<InformationStep>(evaluated));
        scoreSteps[EnsembleName] = new List<InformationStep>(evaluated);
        var hedge = strategies.ToDictionary(s => s.Name, _ => 1.0 / (strategies.Count + (includeOnlineInHedge ? 1 : 0)));
        if (includeOnlineInHedge)
            hedge[OnlineBallModel.StrategyName] = 1.0 / (strategies.Count + 1);
        var walkForwardOnline = includeOnlineInHedge ? new OnlineBallModel() : null;
        var randomMatches = new List<int>(evaluated);
        var rng = new Random(randomSeed);
        var expectedMatches = new List<double>(evaluated);
        var expectedThreePlus = new List<double>(evaluated);
        var groupResults = new List<GroupBacktest>();

        foreach (var group in DrawGroups.Build(draws).Where(g => g.Start >= start))
        {
            int i = group.Start;
            ct.ThrowIfCancellationRequested();
            var prefix = new PrefixView(draws, i); // draws[0..i) only — the target draw is invisible
            var fs = FeatureCalculator.Compute(
                prefix, configuredPoolSize, poolExpansionDate, draws[i].Date, ruleEras, includeTriples: false);
            var matrix = PredictionEngine.FeatureMatrix(fs);
            double stepThreePlus = ThreePlusProbability(fs.Pool.NextPoolSize, fs.PickCount);
            double groupChance = DrawGroups.AnyRoundProbability(group.Rounds.Select(_ => stepThreePlus));

            var stepScores = new List<(ScoringStrategy Strategy, Dictionary<int, double> Scores, double Reward)>(strategies.Count + 1);
            double Record(ScoringStrategy strategy, Dictionary<int, double> scores, int[] line,
                List<int>? matches, List<double>? zs, List<InformationStep>? steps)
            {
                var roundMatches = group.Rounds.Select(r => CountMatches(line, r.Numbers)).ToArray();
                var roundZ = group.Rounds.Select(r =>
                    LearningSignals.ScoreZ(LearningSignals.Standardise(scores), r.Numbers)).ToArray();
                matches?.AddRange(roundMatches);
                zs?.AddRange(roundZ);
                steps?.AddRange(group.Rounds.Select(r => InformationStep.From(scores, r.Numbers)));
                groupResults.Add(new GroupBacktest(strategy.Name, draws[i].DrawNumber, draws[i].Date, i >= selectionCutoff,
                    line, roundMatches, groupChance));
                return roundMatches.Select((m, j) =>
                    LearningSignals.Reward(roundZ[j], m >= 3, stepThreePlus)).Average();
            }
            foreach (var strategy in strategies)
            {
                var scores = PredictionEngine.ScoreNumbers(matrix, strategy);
                var result = PredictionEngine.GenerateFromScores(fs, scores, strategy);
                double reward = Record(strategy, scores, result.Numbers, matchLists[strategy.Name],
                    scoreZLists[strategy.Name], scoreSteps[strategy.Name]);
                stepScores.Add((strategy, scores, reward));
            }

            (ScoringStrategy Strategy, Dictionary<int, double> Scores, double Reward)? onlineStep = null;
            if (walkForwardOnline is not null && !hedge.ContainsKey(OnlineBallModel.StrategyName) == false)
            {
                var onlineStrat = walkForwardOnline.ToStrategy();
                var onlineScores = PredictionEngine.ScoreNumbers(matrix, onlineStrat);
                var onlineResult = PredictionEngine.GenerateFromScores(fs, onlineScores, onlineStrat);
                onlineStep = (onlineStrat, onlineScores,
                    Record(onlineStrat, onlineScores, onlineResult.Numbers, null, null, null));
            }

            // Hedge ensemble: predict with the weights learned from PAST draws only, then update.
            var blendParts = stepScores.Select(t => (t.Scores, hedge[t.Strategy.Name])).ToList();
            if (onlineStep is { } os)
                blendParts.Add((os.Scores, hedge[OnlineBallModel.StrategyName]));
            var blended = PredictionEngine.BlendScores(blendParts);
            double pairW = stepScores.Sum(t => hedge[t.Strategy.Name] * t.Strategy.PairWeight) +
                (onlineStep is { } os1 ? hedge[OnlineBallModel.StrategyName] * os1.Strategy.PairWeight : 0);
            double penW = stepScores.Sum(t => hedge[t.Strategy.Name] * t.Strategy.PenaltyWeight) +
                (onlineStep is { } os2 ? hedge[OnlineBallModel.StrategyName] * os2.Strategy.PenaltyWeight : 0);
            var ensembleStrategy = new ScoringStrategy(EnsembleName, 0, 0, 0, 0, pairW, penW);
            var ensemblePrediction = PredictionEngine.GenerateFromScores(fs, blended, ensembleStrategy);
            Record(ensembleStrategy, blended, ensemblePrediction.Numbers, ensembleMatches,
                scoreZLists[EnsembleName], scoreSteps[EnsembleName]);

            foreach (var round in group.Rounds)
                onStep?.Invoke(i++, fs, round);
            onGroup?.Invoke(fs, group.Rounds);
            walkForwardOnline?.UpdateGroup(matrix, group.Rounds.Select(r => r.Numbers).ToList());

            double norm = 0;
            foreach (var t in stepScores)
            {
                hedge[t.Strategy.Name] *= Math.Exp(HedgeEta * t.Reward);
                norm += hedge[t.Strategy.Name];
            }
            if (onlineStep is { } osUpdate)
            {
                hedge[OnlineBallModel.StrategyName] *= Math.Exp(HedgeEta * osUpdate.Reward);
                norm += hedge[OnlineBallModel.StrategyName];
            }
            int totalHedgeCount = hedge.Count;
            if (norm <= 0 || double.IsNaN(norm) || double.IsInfinity(norm))
            {
                foreach (var key in hedge.Keys.ToList()) hedge[key] = 1.0 / totalHedgeCount;
            }
            else
            {
                foreach (var key in hedge.Keys.ToList()) hedge[key] /= norm;
            }

            int pool = fs.Pool.NextPoolSize;
            int pickCount = fs.PickCount;
            var randomLine = RandomSet(rng, pool, pickCount);
            foreach (var round in group.Rounds)
            {
                expectedMatches.Add((double)(pickCount * pickCount) / pool);
                expectedThreePlus.Add(stepThreePlus);
                randomMatches.Add(CountMatches(randomLine, round.Numbers));
            }
            onProgress?.Invoke(group.End - start, evaluated);
        }

        // Select a strategy using only the earlier part of the walk-forward window. The later
        // chronological holdout is never used to choose a winner, so it remains an honest
        // estimate of the chosen strategy's performance.
        var selectionResults = strategies
            .Select(s => Summarise(s, matchLists[s.Name].Take(selectionEvaluated).ToList()))
            .ToList();
        selectionResults.Add(Summarise(
            new ScoringStrategy(EnsembleName, 0, 0, 0, 0, 0, 0),
            ensembleMatches.Take(selectionEvaluated).ToList()));

        var selectionMeanScoreZ = scoreZLists.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.Count >= selectionEvaluated && selectionEvaluated > 0
                ? kv.Value.Take(selectionEvaluated).Average()
                : 0.0);

        var selected = selectionResults
            .OrderByDescending(r => r.ThreePlusRate)
            .ThenByDescending(r => r.AvgMatches)
            .ThenByDescending(r => r.RecencyWeightedAvg)
            .ThenByDescending(r => selectionMeanScoreZ.GetValueOrDefault(r.Strategy.Name))
            .ThenBy(r => r.Strategy.Name)
            .First();

        var results = strategies
            .Select(s => Summarise(s, matchLists[s.Name].Skip(selectionEvaluated).ToList()))
            .ToList();
        results.Add(Summarise(
            new ScoringStrategy(EnsembleName, 0, 0, 0, 0, 0, 0),
            ensembleMatches.Skip(selectionEvaluated).ToList()));
        var best = results.Single(r => r.Strategy.Name == selected.Strategy.Name);

        double randomExpected = expectedMatches.Skip(selectionEvaluated).Average();
        double randomThreePlusProbability = expectedThreePlus.Skip(selectionEvaluated).Average();
        double randomExpectedThreePlusHits = expectedThreePlus.Skip(selectionEvaluated).Sum();
        var randomSummary = Summarise(
            new ScoringStrategy("random-baseline", 0, 0, 0, 0, 0, 0),
            randomMatches.Skip(selectionEvaluated).ToList());

        // The strategy was frozen before the holdout, so a single exact binomial test is valid.
        // A normal approximation is unsafe here because three-plus hits are very rare.
        var heldGroups = groupResults.Where(g => g.Holdout && g.StrategyName == best.Strategy.Name).ToList();
        var holdoutProbabilities = heldGroups.Select(g => g.Chance).ToArray();
        int groupHits = heldGroups.Count(g => g.ThreePlus);
        bool singleEra = holdoutProbabilities.Distinct().Count() == 1;
        double pValue = singleEra
            ? StatFunctions.BinomialUpperTail(heldGroups.Count, groupHits, holdoutProbabilities[0])
            : StatFunctions.PoissonBinomialUpperTail(holdoutProbabilities, groupHits);
        string hitTest = singleEra ? "binomial" : "Poisson-binomial";

        var bestSteps = scoreSteps[best.Strategy.Name];
        var (temperature, logScore, informationZ) = InformationTest(
            bestSteps.Take(selectionEvaluated).ToList(), bestSteps.Skip(selectionEvaluated).ToList());
        double avgMatchesZ = best.Evaluated > 1 && best.StdMatches > 1e-9
            ? (best.AvgMatches - randomExpected) / (best.StdMatches / Math.Sqrt(best.Evaluated))
            : 0;
        string information = informationZ > 2.326
            ? $"Information test: the ranking's calibrated probabilities beat uniform by {logScore:0.0000} nats/draw " +
              $"on the holdout (z={informationZ:+0.00}, temperature {temperature:0.00}); confirm this prospectively before claiming an edge."
            : $"Information test: the ranking's calibrated probabilities score {logScore:+0.0000} nats/draw against uniform " +
              $"on the holdout (z={informationZ:+0.00}; average matches z={avgMatchesZ:+0.00}), i.e. the numbers chosen carry no " +
              "detectable information. Under fair independent draws, every single line has the same 3+ chance.";
        string verdict = pValue >= 0.05
            ? $"No measurable advantage over random selection for the three-plus objective. Best strategy '{best.Strategy.Name}' hit " +
              $"3+ main numbers {best.ThreePlusHits} time(s) in {best.Evaluated} held-out draws " +
              $"({100.0 * best.ThreePlusRate:0.###}% vs {100.0 * randomThreePlusProbability:0.###}% exact random probability per line; " +
              $"exact one-sided {hitTest} p={pValue:0.####}). Average matches remain secondary: " +
              $"{best.AvgMatches:0.000} vs {randomExpected:0.000} expected."
            : $"Strategy '{best.Strategy.Name}' hit 3+ main numbers {best.ThreePlusHits} time(s) in {best.Evaluated} " +
              $"held-out draws ({100.0 * best.ThreePlusRate:0.###}% vs {100.0 * randomThreePlusProbability:0.###}% exact random probability per line; " +
              $"exact one-sided {hitTest} p={pValue:0.####}). This is only a sparse historical signal; " +
              "future prospective tracking is still required before treating it as an edge.";
        verdict += " " + information;
        verdict += $" Selection used {selectionEvaluated} earlier draws; the holdout used {holdoutEvaluated}. " +
            "Repeated historical checks are exploratory, not independent evidence of an edge.";
        if (randomExpectedThreePlusHits < 10)
            verdict += " Fewer than 10 random three-plus hits are expected on this holdout; precision is limited.";
        if (draws.Any(d => d.Grouped))
            verdict = $"Exploratory historical recalculation. No demonstrated edge. " +
                $"One frozen line per group: {groupHits} 3+ group successes in {heldGroups.Count} holdout groups; " +
                $"expected chance hits {holdoutProbabilities.Sum():0.####}; exact upper-tail {hitTest} p={pValue:0.######}. " +
                "Per-round results are reported separately. Unknown legacy round order is not inferred. " +
                "Only a predeclared prospective trial can demonstrate an edge.";

        var pool2 = PoolInfo.Detect(draws, configuredPoolSize, poolExpansionDate, ruleEras: ruleEras);
        return new BacktestReport
        {
            Groups = groupResults,
            Strategies = results,
            SelectionStrategies = selectionResults,
            Best = best,
            RandomExpectedMatches = randomExpected,
            RandomThreePlusProbability = randomThreePlusProbability,
            RandomExpectedThreePlusHits = randomExpectedThreePlusHits,
            RandomMatchDistribution = HypergeometricMatchDistribution(pool2.PoolSize, draws[0].Numbers.Length),
            RandomSimulated = randomSummary,
            Verdict = verdict,
            WarmupDraws = start,
            SelectionEvaluated = selectionEvaluated,
            HoldoutEvaluated = holdoutEvaluated,
            HedgeWeights = hedge,
            InformationTemperature = temperature,
            InformationLogScore = logScore,
            InformationZ = informationZ,
            AvgMatchesZ = avgMatchesZ,
        };
    }

    public static int SelectionCutoff(IReadOnlyList<DrawEvent> draws, int evalWindow, int warmup) =>
        DrawGroups.BoundaryAtOrAfter(draws, SelectionCutoff(draws.Count, evalWindow, warmup));

    public static int SelectionCutoff(int drawCount, int evalWindow, int warmup)
    {
        if (evalWindow < 2) throw new ArgumentOutOfRangeException(nameof(evalWindow));
        if (warmup < 1) throw new ArgumentOutOfRangeException(nameof(warmup));
        if (drawCount <= warmup + 2)
            throw new InvalidOperationException($"Need more than {warmup + 2} draws to backtest.");
        int start = Math.Max(warmup, drawCount - evalWindow);
        return start + Math.Max(1, (drawCount - start) * 2 / 3);
    }

    /// <summary>One walk-forward step's inputs to the information test.</summary>
    public sealed record InformationStep(double[] Scores, bool[] Drawn)
    {
        public static InformationStep From(Dictionary<int, double> scores, int[] actual)
        {
            var ordered = scores.OrderBy(kv => kv.Key).ToArray();
            var drawnSet = new HashSet<int>(actual);
            return new InformationStep(
                ordered.Select(kv => kv.Value).ToArray(),
                ordered.Select(kv => drawnSet.Contains(kv.Key)).ToArray());
        }
    }

    /// <summary>Log-likelihood ratio of fixed-size set probabilities versus uniform.</summary>
    private static double[] LogLikelihoodRatios(IReadOnlyList<InformationStep> steps, double beta)
    {
        var result = new double[steps.Count];
        for (int t = 0; t < steps.Count; t++)
        {
            var s = steps[t].Scores;
            int pool = s.Length;
            int pick = steps[t].Drawn.Count(d => d);
            double max = s.Max();
            // Fixed-size sets are sampled without replacement. The elementary symmetric
            // polynomial normalises their product weights; a per-ball softmax does not.
            var normalizer = new double[pick + 1];
            normalizer[0] = 1;
            for (int i = 0; i < pool; i++)
            {
                double weight = Math.Exp(beta * (s[i] - max));
                for (int k = Math.Min(pick, i + 1); k >= 1; k--)
                    normalizer[k] += weight * normalizer[k - 1];
            }
            double llr = Math.Log(Choose(pool, pick)) - Math.Log(normalizer[pick]);
            for (int i = 0; i < pool; i++)
            {
                if (!steps[t].Drawn[i]) continue;
                llr += beta * (s[i] - max);
            }
            result[t] = llr;
        }
        return result;
    }

    /// <summary>Fits the softmax temperature on the selection steps (concave 1-D maximisation
    /// by golden section), then scores the holdout steps at that temperature.</summary>
    public static (double Temperature, double LogScore, double Z) InformationTest(
        IReadOnlyList<InformationStep> selection, IReadOnlyList<InformationStep> holdout)
    {
        if (selection.Count == 0 || holdout.Count < 2) return (0, 0, 0);

        double lo = 0, hi = 4;
        const double phi = 0.6180339887498949;
        double a = hi - phi * (hi - lo), b = lo + phi * (hi - lo);
        double fa = LogLikelihoodRatios(selection, a).Average();
        double fb = LogLikelihoodRatios(selection, b).Average();
        for (int iter = 0; iter < 60; iter++)
        {
            if (fa > fb) { hi = b; b = a; fb = fa; a = hi - phi * (hi - lo); fa = LogLikelihoodRatios(selection, a).Average(); }
            else { lo = a; a = b; fa = fb; b = lo + phi * (hi - lo); fb = LogLikelihoodRatios(selection, b).Average(); }
        }
        double beta = (lo + hi) / 2;
        if (Math.Abs(beta) < 1e-6) beta = 0;

        var llr = LogLikelihoodRatios(holdout, beta);
        double mean = llr.Average();
        double var = llr.Sum(v => (v - mean) * (v - mean)) / (llr.Length - 1);
        double se = Math.Sqrt(var / llr.Length);
        return (beta, mean, se > 1e-12 ? mean / se : 0);
    }

    public static int CountMatches(IReadOnlyList<int> predicted, IReadOnlyList<int> actual)
    {
        var set = new HashSet<int>(actual);
        return predicted.Count(set.Contains);
    }

    /// <summary>The exact read-only prefix view the backtest loop hands to the engine.
    /// Exposed so tests can prove future draws are invisible through it.</summary>
    public static IReadOnlyList<DrawEvent> Prefix(IReadOnlyList<DrawEvent> draws, int count) =>
        new PrefixView(draws, count);

    /// <summary>P(k of 6 picked match) for a uniform 6-of-poolSize draw.</summary>
    public static double[] HypergeometricMatchDistribution(int poolSize, int pickCount = 6)
    {
        var dist = new double[pickCount + 1];
        double denom = Choose(poolSize, pickCount);
        for (int k = 0; k <= pickCount; k++)
            dist[k] = Choose(pickCount, k) * Choose(poolSize - pickCount, pickCount - k) / denom;
        return dist;
    }

    public static double ThreePlusProbability(int poolSize, int pickCount) =>
        HypergeometricMatchDistribution(poolSize, pickCount).Skip(3).Sum();

    private static double Choose(int n, int k)
    {
        if (k < 0 || k > n) return 0;
        double r = 1;
        for (int i = 1; i <= k; i++) r = r * (n - k + i) / i;
        return r;
    }

    private static int[] RandomSet(Random rng, int poolSize, int pickCount)
    {
        var set = new HashSet<int>();
        while (set.Count < pickCount) set.Add(rng.Next(1, poolSize + 1));
        return [.. set.OrderBy(x => x)];
    }

    private const double RecencyHalfLife = 50.0;

    public static (double Low, double High) WilsonInterval(int hits, int total, double z = 1.959963984540054)
    {
        if (total <= 0) return (0, 0);
        if (hits == 0)
        {
            double high = z * z / (total + z * z);
            return (0, high);
        }
        double phat = (double)hits / total;
        double denom = 1 + z * z / total;
        double centre = phat + z * z / (2 * total);
        double margin = z * Math.Sqrt((phat * (1 - phat) + z * z / (4 * total)) / total);
        return (Math.Max(0, (centre - margin) / denom), Math.Min(1, (centre + margin) / denom));
    }

    private static StrategyBacktest Summarise(ScoringStrategy strategy, List<int> matches)
    {
        var counts = new int[7];
        foreach (var m in matches) counts[m]++;
        int threePlusHits = counts.Skip(3).Sum();
        var (ciLow, ciHigh) = WilsonInterval(threePlusHits, matches.Count);
        double avg = matches.Count > 0 ? matches.Average() : 0;
        double var = matches.Count > 1
            ? matches.Sum(m => (m - avg) * (m - avg)) / (matches.Count - 1)
            : 0;

        // Matches are in chronological order; newer results get exponentially more weight.
        double weightedSum = 0, weightTotal = 0;
        for (int i = 0; i < matches.Count; i++)
        {
            double w = Math.Pow(0.5, (matches.Count - 1 - i) / RecencyHalfLife);
            weightedSum += w * matches[i];
            weightTotal += w;
        }
        double recency = weightTotal > 0 ? weightedSum / weightTotal : 0;

        return new StrategyBacktest(
            strategy, matches.Count, avg, Math.Sqrt(var), recency, counts,
            threePlusHits, matches.Count > 0 ? (double)threePlusHits / matches.Count : 0, ciLow, ciHigh);
    }

    /// <summary>Zero-copy read-only view of the first N items of a list.</summary>
    private sealed class PrefixView(IReadOnlyList<DrawEvent> source, int count) : IReadOnlyList<DrawEvent>
    {
        public DrawEvent this[int index] => index < count
            ? source[index]
            : throw new ArgumentOutOfRangeException(nameof(index));
        public int Count => count;
        public IEnumerator<DrawEvent> GetEnumerator()
        {
            for (int i = 0; i < count; i++) yield return source[i];
        }
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
