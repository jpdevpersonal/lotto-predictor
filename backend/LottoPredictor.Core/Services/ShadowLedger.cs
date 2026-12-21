using System.Globalization;
using LottoPredictor.Core.Analysis;
using LottoPredictor.Core.Data;
using LottoPredictor.Core.Models;
using Microsoft.EntityFrameworkCore;

namespace LottoPredictor.Core.Services;

/// <summary>A strategy taking part in live prospective learning.</summary>
public sealed record LiveMember(ScoringStrategy Strategy, string Kind);

/// <summary>Prospective (forward-only) learning ledger. For each new draw, in sequence order, it:
/// <list type="number">
/// <item>scores the lines frozen at the previous draw,</item>
/// <item>updates the persistent hedge weights with the composite reward,</item>
/// <item>takes one online-model gradient step using features from earlier draws only, and</item>
/// <item>freezes every live strategy's line for the next draw.</item>
/// </list>
/// Nothing is ever frozen after the draw it predicts is known, so the ledger is leak-free by
/// construction. It is therefore safe to use as fitness for evolution and promotion.</summary>
public sealed class ShadowLedger(LottoDbContext db, LotteryProfile lottery, AnalysisOptions options)
{
    public const string KindBuiltin = "builtin";
    public const string KindLearned = "learned";
    public const string KindOnline = "online";
    public const string KindEnsemble = "ensemble";

    public const string StateGeneration = "learning.generation";
    public const string StateGenerationKey = "learning.generationKey";
    public const string StateAdmissionSequence = "learning.admissionSequence";
    public const string StateActiveName = "active.name";
    public const string StateActiveSource = "active.source";
    public const string StateActivePromotedAt = "active.promotedAt";
    public const string StateActiveReason = "active.reason";
    public const string StateActiveConfidence = "active.confidence";
    public const string StateLastError = "ledger.lastError";
    public const string StateStale = "derived.staleFrom";

    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static List<DrawEvent> MainEvents(IEnumerable<Draw> draws, LotteryProfile lottery)
    {
        var ordered = draws.OrderBy(d => d.Sequence).ToList();
        bool grouped = lottery == LotteryProfile.UkLotto;
        var counts = ordered.GroupBy(d => (d.DrawNumber, d.Date)).ToDictionary(g => g.Key, g => g.Count());
        return ordered.Select(d => new DrawEvent(d.Sequence, d.DrawNumber, d.Date, d.Numbers(),
            lottery.BonusSharesMainPool ? d.Bonus : null, d.Machine, d.BallSet, d.Round,
            grouped ? d.ExpectedRounds ?? counts[(d.DrawNumber, d.Date)] : 1, grouped)).ToList();
    }

    public FeatureSet Features(IReadOnlyList<DrawEvent> prefix) =>
        FeatureCalculator.Compute(prefix, lottery.MainPoolSize, lottery.MainPoolExpansionDate,
            ruleEras: lottery.MainPoolRules);

    // ---------------------------------------------------------------- draw hooks

    /// <summary>Call after new draws are saved (in the same transaction).</summary>
    public async Task OnDrawsAddedAsync(IReadOnlyList<Draw> added, CancellationToken ct = default)
    {
        if (added.Count == 0) return;
        if (await GetStateAsync(StateStale, ct) is not null)
            throw new AnalysisRequiredException("Derived learning state is stale. Recalculate to repair before learning or predicting.");
        if (lottery == LotteryProfile.UkLotto)
        {
            await ProcessGroupsAsync(ct);
            return;
        }
        var all = await db.Draws.AsNoTracking().OrderBy(d => d.Sequence).ToListAsync(ct);
        var events = MainEvents(all, lottery);
        var indexBySequence = events.Select((e, i) => (e.Sequence, i)).ToDictionary(t => t.Sequence, t => t.i);

        FeatureSet? previousFeatures = null;
        int previousIndex = -1;
        foreach (var draw in added.OrderBy(d => d.Sequence))
        {
            int index = indexBySequence[draw.Sequence];
            var scored = await ScoreTargetAsync(draw, ct);
            await UpdateHedgeAsync(scored, draw.Sequence, ct);

            if (index >= 2)
            {
                var prefixFeatures = previousIndex == index - 1 && previousFeatures is not null
                    ? previousFeatures
                    : Features(Backtester.Prefix(events, index));
                await UpdateOnlineModelAsync(prefixFeatures, events[index], ct);
            }
            await db.SaveChangesAsync(ct);

            if (index + 1 <= options.BacktestWarmup) continue;
            var features = Features(Backtester.Prefix(events, index + 1));
            await FreezeAsync(draw.Sequence, features, ct);
            await db.SaveChangesAsync(ct);
            previousFeatures = features;
            previousIndex = index;
        }
    }

    private async Task ProcessGroupsAsync(CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var all = await db.Draws.AsNoTracking().OrderBy(d => d.Sequence).ToListAsync(ct);
        var events = MainEvents(all, lottery);
        foreach (var group in DrawGroups.Build(events))
        {
            int cutoff = group.Start == 0 ? 0 : events[group.Start - 1].Sequence;
            var shadows = await db.ShadowPredictions.Include(s => s.Rounds)
                .Where(s => s.CutoffSequence == cutoff).ToListAsync(ct);
            var valid = shadows.Where(s => !s.Invalid).ToList();
            bool alreadyScored = valid.Count > 0 && valid.All(s => s.GroupComplete);
            foreach (var shadow in shadows)
                ScoreGroup(shadow, all.Skip(group.Start).Take(group.Rounds.Count).ToList(), group.Complete);
            if (!group.Complete) break;
            int through = group.Rounds[^1].Sequence;
            if (!alreadyScored) await UpdateHedgeAsync(valid, through, ct);
            if (group.Start >= options.BacktestWarmup)
            {
                var (model, state) = await LoadOnlineModelAsync(ct);
                if (state.UpdatedThroughSequence < through)
                {
                    model.UpdateGroup(Features(Backtester.Prefix(events, group.Start)),
                        group.Rounds.Select(r => r.Numbers).ToList());
                    StoreOnlineModel(model, state, through);
                }
            }
            await db.SaveChangesAsync(ct);
            // Never manufacture prospective lines for results that are already in the database.
            if (group.End == events.Count && group.End > options.BacktestWarmup)
                await FreezeAsync(through, Features(events), ct);
        }
        await db.SaveChangesAsync(ct);
        await new ConfirmationLedger(db, this).ReviewAsync(ct);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    private void ScoreGroup(ShadowPrediction shadow, IReadOnlyList<Draw> rounds, bool complete)
    {
        foreach (var draw in rounds)
        {
            var row = shadow.Rounds.SingleOrDefault(r => r.DrawId == draw.Id);
            if (row is null)
            {
                row = new ShadowRoundEvaluation { DrawId = draw.Id, Round = draw.Round };
                shadow.Rounds.Add(row);
            }
            row.Matches = Backtester.CountMatches(shadow.Numbers(), draw.Numbers());
            row.ScoreZ = LearningSignals.ScoreZ(shadow.Scores(), draw.Numbers());
            row.Reward = LearningSignals.Reward(row.ScoreZ, row.Matches >= 3,
                shadow.RandomThreePlusProbability, options.ThreePlusRewardWeight);
        }
        shadow.TargetDrawId = rounds[0].Id;
        shadow.GroupComplete = complete;
        shadow.GroupChance = DrawGroups.AnyRoundProbability(rounds.Select(r =>
            Backtester.ThreePlusProbability(
                lottery.MainPoolRules?.Last(rule => rule.EffectiveFrom <= r.Date).PoolSize
                    ?? lottery.MainPoolSize, r.Numbers().Length)));
        shadow.Matches = complete ? shadow.Rounds.Max(r => r.Matches) : null;
        shadow.ThreePlus = complete ? shadow.Rounds.Any(r => r.Matches >= 3) : null;
        shadow.ScoreZ = complete ? shadow.Rounds.Average(r => r.ScoreZ) : null;
        shadow.Reward = complete ? shadow.Rounds.Average(r => r.Reward) : null;
        if (complete) shadow.ScoredUtc ??= DateTime.UtcNow;
    }
    /// <summary>Rescore the original lines, keeping their timestamps and invalidating downstream
    /// audit records. Recalculation repairs derived state; it never recreates historical evidence.</summary>
    public async Task OnDrawEditedAsync(Draw draw, CancellationToken ct = default)
    {
        var all = await db.Draws.AsNoTracking().OrderBy(d => d.Sequence).ToListAsync(ct);
        var group = DrawGroups.Build(MainEvents(all, lottery))
            .Single(g => g.Rounds.Any(r => r.Sequence == draw.Sequence));
        int firstSequence = group.Rounds[0].Sequence;
        int cutoff = group.Start == 0 ? 0 : all[group.Start - 1].Sequence;
        var targeting = await db.ShadowPredictions.Include(s => s.Rounds)
            .Where(s => s.CutoffSequence == cutoff).ToListAsync(ct);
        foreach (var shadow in targeting)
        {
            if (lottery == LotteryProfile.UkLotto)
                ScoreGroup(shadow, all.Skip(group.Start).Take(group.Rounds.Count).ToList(), group.Complete);
            else
                Score(shadow, draw);
        }

        var downstream = await db.ShadowPredictions
            .Where(s => s.CutoffSequence >= firstSequence)
            .ToListAsync(ct);
        foreach (var shadow in downstream) shadow.Invalid = true;
        foreach (var prediction in await db.Predictions
            .Where(p => p.CutoffSequence >= firstSequence).ToListAsync(ct))
            prediction.Invalid = true;
        await db.SaveChangesAsync(ct);
    }

    public async Task MarkStaleAsync(int sequence, CancellationToken ct)
    {
        int earliest = int.TryParse(await GetStateAsync(StateStale, ct), out int existing)
            ? Math.Min(existing, sequence) : sequence;
        await SetStateAsync(StateStale, earliest.ToString(Inv), ct);
        await SetStateAsync(StateLastError, "Correction saved; derived learning state is stale. Recalculate to repair.", ct);
        if (lottery == LotteryProfile.UkLotto)
            await new ConfirmationLedger(db, this).InvalidateAsync(ct);
    }

    public async Task ResetDerivedStateAsync(CancellationToken ct)
    {
        // These are derived parameters, not predictions. Retire rather than erase learned records.
        db.HedgeWeightStates.RemoveRange(await db.HedgeWeightStates.ToListAsync(ct));
        db.OnlineModelStates.RemoveRange(await db.OnlineModelStates.ToListAsync(ct));
        foreach (var learned in await db.LearnedStrategies.Where(s => !s.Invalid).ToListAsync(ct))
        {
            learned.Invalid = true;
            learned.Status = LearnedStatus.Retired;
            learned.RetiredUtc = DateTime.UtcNow;
        }
        db.LearningStateEntries.RemoveRange(await db.LearningStateEntries
            .Where(s => s.Key.StartsWith("active.") || s.Key.StartsWith("learning.")).ToListAsync(ct));
        await db.SaveChangesAsync(ct);
    }

    // ---------------------------------------------------------------- freeze / score

    /// <summary>Freezes one line per live strategy plus the hedge ensemble for the draw after
    /// <paramref name="cutoffSequence"/>. Idempotent per (strategy, cutoff).</summary>
    public async Task FreezeAsync(int cutoffSequence, FeatureSet features, CancellationToken ct = default)
    {
        var existing = (await db.ShadowPredictions
                .Where(s => s.CutoffSequence == cutoffSequence && !s.Invalid)
                .Select(s => s.StrategyName)
                .ToListAsync(ct))
            .ToHashSet();
        var members = await LoadMembersAsync(ct);
        double p3 = Backtester.ThreePlusProbability(features.Pool.NextPoolSize, features.PickCount);
        double expected = (double)features.PickCount * features.PickCount / features.Pool.NextPoolSize;
        var now = DateTime.UtcNow;

        void Add(ScoringStrategy strategy, string kind, Dictionary<int, double> scores, string weights)
        {
            var line = PredictionEngine.GenerateFromScores(features, scores, strategy);
            db.ShadowPredictions.Add(new ShadowPrediction
            {
                StrategyName = strategy.Name,
                StrategyKind = kind,
                Weights = weights,
                CutoffSequence = cutoffSequence,
                NumbersCsv = string.Join(",", line.Numbers),
                ScoresCsv = string.Join(",", LearningSignals.Standardise(scores)
                    .Select(v => Math.Round(v, 5).ToString("R", Inv))),
                RandomThreePlusProbability = p3,
                RandomExpectedMatches = expected,
                CreatedUtc = now,
            });
            existing.Add(strategy.Name);
        }

        foreach (var member in members.Where(m => !existing.Contains(m.Strategy.Name)))
            Add(member.Strategy, member.Kind, PredictionEngine.ScoreNumbers(features, member.Strategy),
                member.Strategy.Describe());

        if (!existing.Contains(Backtester.EnsembleName))
        {
            var weights = await LoadHedgeWeightsAsync(members, ct);
            var (scores, pseudo) = PredictionEngine.EnsembleScores(
                features, members.Select(m => m.Strategy).ToList(), weights, Backtester.EnsembleName);
            Add(pseudo, KindEnsemble, scores, "hedge: " + string.Join(", ", weights
                .OrderByDescending(kv => kv.Value).Take(5)
                .Select(kv => $"{kv.Key}={kv.Value:0.###}")));
        }
        if (lottery == LotteryProfile.UkLotto && !existing.Contains(ProspectiveConfirmation.StrategyName))
        {
            var trial = await new ConfirmationLedger(db, this).LoadAsync(ct);
            if (trial is { InvalidReason: null, ReviewedUtc: null })
            {
                var strategy = trial.Challenger with { Name = ProspectiveConfirmation.StrategyName };
                Add(strategy, ProspectiveConfirmation.Source, PredictionEngine.ScoreNumbers(features, strategy),
                    System.Text.Json.JsonSerializer.Serialize(trial.Challenger));
            }
        }
    }

    private async Task<List<ShadowPrediction>> ScoreTargetAsync(Draw draw, CancellationToken ct)
    {
        var pending = await db.ShadowPredictions
            .Where(s => s.CutoffSequence == draw.Sequence - 1 && s.TargetDrawId == null && !s.Invalid)
            .ToListAsync(ct);
        foreach (var shadow in pending) Score(shadow, draw);
        return pending;
    }

    private void Score(ShadowPrediction shadow, Draw draw)
    {
        var actual = draw.Numbers();
        int matches = Backtester.CountMatches(shadow.Numbers(), actual);
        double scoreZ = LearningSignals.ScoreZ(shadow.Scores(), actual);
        shadow.TargetDrawId = draw.Id;
        shadow.Matches = matches;
        shadow.ThreePlus = matches >= 3;
        shadow.ScoreZ = scoreZ;
        shadow.Reward = LearningSignals.Reward(
            scoreZ, matches >= 3, shadow.RandomThreePlusProbability, options.ThreePlusRewardWeight);
        shadow.ScoredUtc ??= DateTime.UtcNow;
    }

    // ---------------------------------------------------------------- hedge

    private async Task UpdateHedgeAsync(IReadOnlyList<ShadowPrediction> scored, int sequence, CancellationToken ct)
    {
        var rewards = scored
            .Where(s => s.StrategyKind != KindEnsemble && s.StrategyKind != ProspectiveConfirmation.Source && s.Reward is not null)
            .ToList();
        if (rewards.Count == 0) return;

        var rows = await db.HedgeWeightStates.ToListAsync(ct);
        var added = ApplyHedgeUpdate(rows,
            rewards.Select(s => (s.StrategyName, s.Reward!.Value)).ToList(),
            options.HedgeEta, options.HedgeFixedShare, sequence);
        db.HedgeWeightStates.AddRange(added);
    }

    /// <summary>One live hedge step: logW += η·reward for each rewarded strategy not yet updated
    /// through <paramref name="sequence"/>, then fixed-share renormalisation. Strategies without a
    /// row start at the mean log-weight. Returns the rows that were created.</summary>
    public static List<HedgeWeightState> ApplyHedgeUpdate(
        List<HedgeWeightState> rows, IReadOnlyList<(string Name, double Reward)> rewards,
        double eta, double fixedShare, int sequence)
    {
        var byName = rows.ToDictionary(r => r.StrategyName);
        double initial = rows.Count > 0 ? rows.Average(r => r.LogWeight) : 0;
        var created = new List<HedgeWeightState>();
        bool changed = false;
        foreach (var (name, reward) in rewards)
        {
            if (!byName.TryGetValue(name, out var row))
            {
                row = new HedgeWeightState { StrategyName = name, LogWeight = initial };
                created.Add(row);
                rows.Add(row);
                byName[name] = row;
            }
            if (row.UpdatedThroughSequence >= sequence) continue;
            row.LogWeight += eta * reward;
            row.UpdatedThroughSequence = sequence;
            changed = true;
        }
        if (changed) NormaliseWithFixedShare(rows, fixedShare);
        return created;
    }

    /// <summary>Renormalises log-weights to a distribution, then mixes in α of the uniform one.</summary>
    public static void NormaliseWithFixedShare(IReadOnlyList<HedgeWeightState> rows, double alpha)
    {
        if (rows.Count == 0) return;
        double max = rows.Max(r => r.LogWeight);
        double sum = rows.Sum(r => Math.Exp(r.LogWeight - max));
        foreach (var row in rows)
        {
            double p = Math.Exp(row.LogWeight - max) / sum;
            row.LogWeight = Math.Log((1 - alpha) * p + alpha / rows.Count);
        }
    }

    /// <summary>Live hedge weights normalised over the given members. Members without a row get
    /// the average weight; with no rows at all, the weights are uniform.</summary>
    public async Task<Dictionary<string, double>> LoadHedgeWeightsAsync(
        IReadOnlyList<LiveMember> members, CancellationToken ct = default)
    {
        var rows = await db.HedgeWeightStates.AsNoTracking().ToListAsync(ct);
        return NormalisedHedge(rows, members.Select(m => m.Strategy.Name));
    }

    public static Dictionary<string, double> NormalisedHedge(
        IReadOnlyList<HedgeWeightState> rows, IEnumerable<string> memberNames)
    {
        var names = memberNames.Distinct().ToList();
        if (names.Count == 0) return [];
        var byName = rows.ToDictionary(r => r.StrategyName, r => r.LogWeight);
        var known = names.Where(byName.ContainsKey).Select(n => byName[n]).ToList();
        double fallback = known.Count > 0 ? known.Average() : 0;
        var logs = names.ToDictionary(n => n, n => byName.GetValueOrDefault(n, fallback));
        double max = logs.Values.Max();
        double sum = logs.Values.Sum(v => Math.Exp(v - max));
        return logs.ToDictionary(kv => kv.Key, kv => Math.Exp(kv.Value - max) / sum);
    }

    /// <summary>First-time initialisation from the backtest's final walk-forward hedge weights.</summary>
    public async Task InitialiseHedgeAsync(
        IReadOnlyDictionary<string, double> backtestWeights, IReadOnlyList<LiveMember> members,
        int throughSequence, CancellationToken ct = default)
    {
        if (await db.HedgeWeightStates.AnyAsync(ct)) return;
        var known = members.Where(m => backtestWeights.GetValueOrDefault(m.Strategy.Name) > 0).ToList();
        double fallback = known.Count > 0
            ? known.Average(m => Math.Log(backtestWeights[m.Strategy.Name]))
            : 0;
        var rows = members.Select(m => new HedgeWeightState
        {
            StrategyName = m.Strategy.Name,
            LogWeight = backtestWeights.GetValueOrDefault(m.Strategy.Name) > 0
                ? Math.Log(backtestWeights[m.Strategy.Name])
                : fallback,
            UpdatedThroughSequence = throughSequence,
        }).ToList();
        NormaliseWithFixedShare(rows, 0);
        db.HedgeWeightStates.AddRange(rows);
    }

    // ---------------------------------------------------------------- online model

    public async Task<(OnlineBallModel Model, OnlineModelState State)> LoadOnlineModelAsync(CancellationToken ct = default)
    {
        var state = db.OnlineModelStates.Local.FirstOrDefault(m => m.Name == OnlineBallModel.StrategyName)
            ?? await db.OnlineModelStates.FirstOrDefaultAsync(m => m.Name == OnlineBallModel.StrategyName, ct);
        if (state is null)
        {
            state = new OnlineModelState { Name = OnlineBallModel.StrategyName, UpdatedUtc = DateTime.UtcNow };
            db.OnlineModelStates.Add(state);
        }
        var model = new OnlineBallModel(
            options.OnlineLearningRate, options.OnlineL2,
            ParseCsv(state.WeightsCsv), ParseCsv(state.AccumulatorsCsv), state.Updates);
        return (model, state);
    }

    public static void StoreOnlineModel(OnlineBallModel model, OnlineModelState state, int throughSequence)
    {
        state.WeightsCsv = string.Join(",", model.Weights.Select(v => v.ToString("R", Inv)));
        state.AccumulatorsCsv = string.Join(",", model.Accumulators.Select(v => v.ToString("R", Inv)));
        state.Updates = model.Updates;
        state.UpdatedThroughSequence = throughSequence;
        state.UpdatedUtc = DateTime.UtcNow;
    }

    private async Task UpdateOnlineModelAsync(FeatureSet prefixFeatures, DrawEvent draw, CancellationToken ct)
    {
        var (model, state) = await LoadOnlineModelAsync(ct);
        if (state.UpdatedThroughSequence >= draw.Sequence) return;
        model.Update(prefixFeatures, draw.Numbers);
        StoreOnlineModel(model, state, draw.Sequence);
    }

    private static double[]? ParseCsv(string csv) =>
        string.IsNullOrWhiteSpace(csv)
            ? null
            : csv.Split(',').Select(v => double.Parse(v, Inv)).ToArray();

    // ---------------------------------------------------------------- population / outcomes

    /// <summary>Built-in strategies (control group), live learned challengers and the online model.</summary>
    public async Task<IReadOnlyList<LiveMember>> LoadMembersAsync(CancellationToken ct = default)
    {
        var learned = await db.LearnedStrategies.AsNoTracking()
            .Where(s => !s.Invalid && s.Status != LearnedStatus.Retired)
            .OrderBy(s => s.Id)
            .ToListAsync(ct);
        var (model, _) = await LoadOnlineModelAsync(ct);
        var members = ScoringStrategy.Candidates.Select(s => new LiveMember(s, KindBuiltin))
            .Concat(learned.Select(s => new LiveMember(StrategyOptimizer.ToStrategy(s), KindLearned)))
            .Append(new LiveMember(model.ToStrategy(), KindOnline))
            .DistinctBy(m => m.Strategy.Name)
            .ToList();
        return members;
    }

    public async Task<IReadOnlyList<ProspectiveOutcome>> LoadOutcomesAsync(CancellationToken ct = default) =>
        (await db.ShadowPredictions.AsNoTracking().Include(s => s.Rounds)
            .Where(s => s.Reward != null && !s.Invalid &&
                (lottery != LotteryProfile.UkLotto || s.GroupComplete))
            .ToListAsync(ct))
        .Select(s => new ProspectiveOutcome(
            s.StrategyName, s.StrategyKind, s.CutoffSequence,
            s.Rounds.Count > 0 ? s.Rounds.Average(r => r.Matches) : s.Matches ?? 0, s.ThreePlus ?? false,
            s.ScoreZ ?? 0, s.Reward ?? 0, s.GroupChance ?? s.RandomThreePlusProbability, s.RandomExpectedMatches))
        .ToList();

    // ---------------------------------------------------------------- key/value state

    public async Task<string?> GetStateAsync(string key, CancellationToken ct = default) =>
        (db.LearningStateEntries.Local.FirstOrDefault(e => e.Key == key)
            ?? await db.LearningStateEntries.FirstOrDefaultAsync(e => e.Key == key, ct))?.Value;

    public async Task SetStateAsync(string key, string value, CancellationToken ct = default)
    {
        var entry = db.LearningStateEntries.Local.FirstOrDefault(e => e.Key == key)
            ?? await db.LearningStateEntries.FirstOrDefaultAsync(e => e.Key == key, ct);
        if (entry is null) db.LearningStateEntries.Add(new LearningStateEntry { Key = key, Value = value });
        else entry.Value = value;
    }
}
