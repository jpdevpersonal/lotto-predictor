using LottoPredictor.Core.Analysis;
using LottoPredictor.Core.Data;
using LottoPredictor.Core.Dtos;
using LottoPredictor.Core.Models;
using LottoPredictor.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace LottoPredictor.Tests;

public sealed class DisposableDatabase : IDbContextFactory<LottoDbContext>, IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), $"lotto-groups-{Guid.NewGuid():N}.db");
    public LottoDbContext CreateDbContext()
    {
        var db = new LottoDbContext(new DbContextOptionsBuilder<LottoDbContext>()
            .UseSqlite($"Data Source={Path}").Options);
        db.Database.EnsureCreated();
        return db;
    }
    public void Seed(int count = 30)
    {
        using var db = CreateDbContext();
        foreach (var e in TestData.RandomHistory(count, 59))
        {
            var d = new Draw { Sequence = e.Sequence, DrawNumber = e.DrawNumber, Date = e.Date };
            d.SetNumbers(e.Numbers);
            db.Draws.Add(d);
        }
        db.SaveChanges();
    }
    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        File.Delete(Path);
    }
}

public class DrawGroupTests
{
    private sealed class Selection(LotteryProfile profile) : ILotterySelection
    {
        public LotteryProfile Current => profile;
    }

    [Theory]
    [InlineData("euromillions")]
    [InlineData("set-for-life")]
    public async Task Other_lotteries_keep_single_decisions_and_separate_bonus_pools(string key)
    {
        using var factory = new DisposableDatabase();
        var profile = LotteryProfile.FromKey(key);
        var selection = new Selection(profile);
        using (var db = factory.CreateDbContext())
        {
            foreach (var e in TestData.RandomHistory(30, profile.MainPoolSize, pickCount: 5))
            {
                var draw = new Draw
                {
                    Sequence = e.Sequence, DrawNumber = e.DrawNumber, Date = e.Date,
                    Bonus = 1 + e.Sequence % profile.BonusPoolSize,
                    Bonus2 = profile.BonusNumberCount == 2 ? 1 + (e.Sequence + 1) % profile.BonusPoolSize : null,
                };
                if (draw.Bonus2 < draw.Bonus)
                    (draw.Bonus, draw.Bonus2) = (draw.Bonus2, draw.Bonus);
                draw.SetNumbers(e.Numbers);
                db.Draws.Add(draw);
            }
            db.SaveChanges();
        }
        var options = new AnalysisOptions { BacktestWarmup = 10, BacktestEvalWindow = 12 };
        var analysis = new AnalysisService(factory, options, selection);
        var snapshot = await analysis.RecalculateAsync();
        Assert.All(snapshot.Draws, d => Assert.False(d.Grouped));
        Assert.NotNull(snapshot.ActiveBonusStrategy);
        Assert.Equal(profile.BonusPoolSize, snapshot.LuckyStarFeatures!.Pool.NextPoolSize);
        var predictions = new PredictionService(factory, analysis, selection);
        var prediction = await predictions.GenerateAsync();
        Assert.Equal(5, prediction.Numbers.Length);
        Assert.Equal(5, prediction.Numbers.Distinct().Count());
        Assert.Equal(profile.BonusNumberCount, prediction.LuckyStars.Length);
        Assert.All(prediction.LuckyStars, n => Assert.InRange(n, 1, profile.BonusPoolSize));
        var service = new DrawService(factory, analysis, selection, options);
        await service.AddDrawAsync(new AddDrawRequest(prediction.Numbers, LuckyStars: prediction.LuckyStars));
        var evaluated = (await predictions.GetHistoryAsync()).Single(p => p.Id == prediction.Id);
        Assert.Equal(5, evaluated.Matches);
        Assert.Equal(profile.BonusNumberCount, evaluated.LuckyStarMatches);
        Assert.Single(evaluated.Evaluations);
        using (var db = factory.CreateDbContext())
        {
            Assert.DoesNotContain(db.LearningStateEntries, s => s.Key == ProspectiveConfirmation.StateKey);
            Assert.Contains(db.ShadowPredictions, s => s.CutoffSequence == 30 && s.Reward != null);
            Assert.Equal(31, db.OnlineModelStates.Single().UpdatedThroughSequence);
        }
    }

    [Fact]
    public async Task Correction_replays_clean_state_preserves_audit_and_failed_repair_blocks_until_retry()
    {
        using var factory = new DisposableDatabase();
        using var cleanFactory = new DisposableDatabase();
        factory.Seed();
        var options = new AnalysisOptions { BacktestWarmup = 10, BacktestEvalWindow = 12 };
        var analysis = new AnalysisService(factory, options);
        var service = new DrawService(factory, analysis, options: options);
        var predictions = new PredictionService(factory, analysis);
        await analysis.RecalculateAsync();
        var prediction = await predictions.GenerateAsync();
        var first = await service.AddDrawRoundsAsync(new AddDrawRoundsRequest(
            [[1, 2, 3, 4, 5, 6], [7, 8, 9, 10, 11, 12]]));
        await analysis.RecalculateAsync();
        var downstream = await predictions.GenerateAsync();
        await service.AddDrawRoundsAsync(new AddDrawRoundsRequest(
            [[13, 14, 15, 16, 17, 18], [19, 20, 21, 22, 23, 24]]));
        List<(int Id, string Line, DateTime Created)> audit;
        using (var db = factory.CreateDbContext())
            audit = db.ShadowPredictions.AsEnumerable().Select(s => (s.Id, s.NumbersCsv, s.CreatedUtc)).ToList();

        int[] corrected = [31, 32, 33, 34, 35, 36];
        await service.UpdateDrawAsync(first[0].Id, new UpdateDrawRequest(corrected));
        Assert.True((await analysis.GetStatusAsync()).NeedsRecalculation);
        await Assert.ThrowsAsync<AnalysisRequiredException>(() => predictions.GenerateAsync());
        options.BacktestEvalWindow = 1;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => analysis.RecalculateAsync());
        var restarted = new AnalysisService(factory, options);
        await Assert.ThrowsAsync<AnalysisRequiredException>(() => new PredictionService(factory, restarted).GenerateAsync());
        using (var db = factory.CreateDbContext())
        {
            Assert.Equal(corrected, db.Draws.Single(d => d.Id == first[0].Id).Numbers());
            Assert.Contains("failed", db.LearningStateEntries.Single(e => e.Key == ShadowLedger.StateLastError).Value);
            Assert.True(db.Predictions.Single(p => p.Id == downstream.Id).Invalid);
            Assert.False(db.Predictions.Single(p => p.Id == prediction.Id).Invalid);
            Assert.All(db.ShadowPredictions.Where(s => s.CutoffSequence >= first[0].Sequence), s => Assert.True(s.Invalid));
            foreach (var old in audit)
            {
                var s = db.ShadowPredictions.Single(s => s.Id == old.Id);
                Assert.Equal(old.Line, s.NumbersCsv);
                Assert.Equal(old.Created, s.CreatedUtc);
            }
            using var clean = cleanFactory.CreateDbContext();
            clean.Draws.AddRange(db.Draws.AsNoTracking().ToList());
            clean.SaveChanges();
        }
        options.BacktestEvalWindow = 12;
        var repaired = await restarted.RecalculateAsync();
        var cleanAnalysis = new AnalysisService(cleanFactory, options);
        var expected = await cleanAnalysis.RecalculateAsync();
        Assert.Equal(expected.ActiveStrategy, repaired.ActiveStrategy);
        Assert.Equal(expected.HedgeWeights.OrderBy(x => x.Key), repaired.HedgeWeights.OrderBy(x => x.Key));
        using (var db = factory.CreateDbContext())
        using (var clean = cleanFactory.CreateDbContext())
        {
            Assert.Equal(clean.OnlineModelStates.Single().WeightsCsv, db.OnlineModelStates.Single().WeightsCsv);
            Assert.Equal(clean.OnlineModelStates.Single().AccumulatorsCsv, db.OnlineModelStates.Single().AccumulatorsCsv);
            Assert.Equal(clean.OnlineModelStates.Single().Updates, db.OnlineModelStates.Single().Updates);
            Assert.DoesNotContain(db.LearningStateEntries, e => e.Key == ShadowLedger.StateStale);
            var scored = db.ShadowPredictions.Include(s => s.Rounds).First(s => s.CutoffSequence == 30);
            Assert.Equal(Backtester.CountMatches(scored.Numbers(), corrected),
                scored.Rounds.Single(r => r.DrawId == first[0].Id).Matches);
            Assert.All(db.ShadowPredictions.Where(s => s.CutoffSequence == 32), s => Assert.True(s.Invalid));
        }
        Assert.Equal((await new PredictionService(cleanFactory, cleanAnalysis).GenerateAsync()).Numbers,
            (await new PredictionService(factory, restarted).GenerateAsync()).Numbers);
        var retried = await restarted.RecalculateAsync();
        Assert.Equal(repaired.HedgeWeights.OrderBy(x => x.Key), retried.HedgeWeights.OrderBy(x => x.Key));
    }

    [Fact]
    public void Backtest_freezes_all_lines_before_group_and_never_splits_holdout()
    {
        var history = TestData.RandomHistory(42, 59).Select((d, i) =>
            d with { Grouped = true, DrawNumber = i / 2 + 1, Date = new DateOnly(2026, 1, 1).AddDays(i / 2),
                ExpectedRounds = 2, Round = i % 2 + 1 }).ToList();
        BacktestReport Run() => Backtester.Run(history, [ScoringStrategy.Candidates[0]],
            evalWindow: 15, warmup: 10, configuredPoolSize: 59, includeOnlineInHedge: true);
        var before = Run();
        Assert.Equal(37, Backtester.SelectionCutoff(history.Count, 15, 10));
        int cutoff = Backtester.SelectionCutoff(history, 15, 10);
        Assert.Equal(38, cutoff);
        Assert.Equal(0, before.WarmupDraws % 2);
        int target = cutoff / 2 + 1;
        history[cutoff] = history[cutoff] with { Numbers = [1, 2, 3, 4, 5, 6] };
        var after = Run();
        foreach (var a in before.Groups.Where(g => g.DrawNumber == target))
        {
            var b = after.Groups.Single(g => g.DrawNumber == target && g.StrategyName == a.StrategyName);
            Assert.Equal(a.Numbers, b.Numbers);
            Assert.Equal(a.RoundMatches[1], b.RoundMatches[1]);
            Assert.Equal(Backtester.CountMatches(b.Numbers, history[cutoff].Numbers), b.RoundMatches[0]);
        }
        Assert.All(after.Groups.GroupBy(g => g.DrawNumber), g => Assert.Single(g.Select(x => x.Holdout).Distinct()));
        Assert.All(after.Groups, g => Assert.Equal(2, g.RoundMatches.Length));
    }

    [Fact]
    public void Exact_single_and_two_round_odds_and_legacy_order()
    {
        double p = Backtester.ThreePlusProbability(59, 6);
        Assert.Equal(0.010864102146516248, p, 14);
        Assert.Equal(0.02161017557758249, DrawGroups.AnyRoundProbability([p, p]), 14);
        const string header = "No,DD,MMM,YYYY,N1,N2,N3,N4,N5,N6";
        var parsed = new CsvImporter().Parse(new StringReader(
            header + "\n2,1,Jan,2026,1,2,3,4,5,6\n2,1,Jan,2026,7,8,9,10,11,12\n1,1,Jan,2025,1,2,3,4,5,6"));
        Assert.All(parsed, d => Assert.Null(d.Round));
        var groups = DrawGroups.Build(ShadowLedger.MainEvents(parsed, LotteryProfile.UkLotto));
        Assert.Equal([1, 2], groups.Select(g => g.Rounds.Count));
        Assert.All(groups, g => Assert.True(g.Complete));
    }

    [Fact]
    public void Reused_legacy_draw_number_on_another_date_is_not_the_same_group()
    {
        var draws = new[]
        {
            new Draw { Sequence = 1, DrawNumber = 329, Date = new DateOnly(1999, 2, 17) },
            new Draw { Sequence = 2, DrawNumber = 329, Date = new DateOnly(2026, 9, 30) },
            new Draw { Sequence = 3, DrawNumber = 329, Date = new DateOnly(2026, 9, 30) },
        };
        foreach (var draw in draws) draw.SetNumbers([1, 2, 3, 4, 5, 6]);
        var groups = DrawGroups.Build(ShadowLedger.MainEvents(draws, LotteryProfile.UkLotto));
        Assert.Equal([1, 2], groups.Select(g => g.Rounds.Count));
        Assert.All(groups, g => Assert.True(g.Complete));
        Assert.All(groups.SelectMany(g => g.Rounds), r => Assert.Null(r.Round));
    }

    [Fact]
    public void Incomplete_backtest_group_is_not_evaluated_or_learned_and_explicit_csv_rounds_are_kept()
    {
        var history = TestData.RandomHistory(41, 59).Select((d, i) =>
            d with { Grouped = true, DrawNumber = i / 2 + 1, Date = new DateOnly(2026, 1, 1).AddDays(i / 2),
                ExpectedRounds = 2 }).ToList();
        var learned = new List<int>();
        var report = Backtester.Run(history, [ScoringStrategy.Candidates[0]],
            evalWindow: 12, warmup: 10, configuredPoolSize: 59,
            onGroup: (_, rounds) => learned.Add(rounds[^1].Sequence));
        Assert.DoesNotContain(report.Groups, g => g.DrawNumber == 21);
        Assert.Equal(40, learned.Max());
        const string csv = """
            No,DD,MMM,YYYY,N1,N2,N3,N4,N5,N6,Round,ExpectedRounds
            2,1,Jan,2026,7,8,9,10,11,12,2,2
            2,1,Jan,2026,1,2,3,4,5,6,1,2
            """;
        var imported = new CsvImporter().Parse(new StringReader(csv));
        Assert.Equal(new int?[] { 1, 2 }, imported.Select(d => d.Round));
        Assert.All(imported, d => Assert.Equal(2, d.ExpectedRounds));
    }

    [Fact]
    public async Task Additive_group_migration_is_repeatable_and_preserves_existing_audit()
    {
        using var factory = new DisposableDatabase();
        factory.Seed();
        using var db = factory.CreateDbContext();
        var created = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        db.ShadowPredictions.Add(new ShadowPrediction
        {
            StrategyName = "old", CutoffSequence = 30, NumbersCsv = "1,2,3,4,5,6",
            ScoresCsv = "0", CreatedUtc = created,
        });
        await db.SaveChangesAsync();
        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE "ShadowRoundEvaluations";
            ALTER TABLE "Draws" DROP COLUMN "Round";
            ALTER TABLE "Draws" DROP COLUMN "ExpectedRounds";
            ALTER TABLE "Draws" DROP COLUMN "RecordedUtc";
            ALTER TABLE "ShadowPredictions" DROP COLUMN "GroupComplete";
            ALTER TABLE "ShadowPredictions" DROP COLUMN "GroupChance";
            ALTER TABLE "Predictions" DROP COLUMN "Invalid";
            ALTER TABLE "LearnedStrategies" DROP COLUMN "Invalid";
            """);
        await LearningSchema.EnsureAsync(db, ukLotto: true);
        await LearningSchema.EnsureAsync(db, ukLotto: true);
        db.ChangeTracker.Clear();
        var saved = await db.ShadowPredictions.SingleAsync();
        Assert.Equal(created, saved.CreatedUtc);
        Assert.Equal("1,2,3,4,5,6", saved.NumbersCsv);
        Assert.Equal(30, await db.Draws.CountAsync());
        Assert.All(await db.Draws.ToListAsync(), d => Assert.Null(d.Round));
        Assert.Contains(await db.LearningStateEntries.ToListAsync(), e => e.Key == ShadowLedger.StateStale);
    }

    [Fact]
    public async Task Late_round_restart_and_retry_score_one_group_and_learn_once()
    {
        using var factory = new DisposableDatabase();
        factory.Seed();
        var options = new AnalysisOptions { BacktestWarmup = 10, BacktestEvalWindow = 12 };
        var analysis = new AnalysisService(factory, options);
        var service = new DrawService(factory, analysis, options: options);
        await analysis.RecalculateAsync();
        int[] line;
        int updates;
        DateTime created;
        using (var db = factory.CreateDbContext())
        {
            var s = db.ShadowPredictions.First(s => s.CutoffSequence == 30);
            line = s.Numbers();
            created = s.CreatedUtc;
            updates = db.OnlineModelStates.Single().Updates;
        }
        await service.AddDrawAsync(new AddDrawRequest(line, DrawNumber: 31));
        using (var db = factory.CreateDbContext())
        {
            Assert.All(db.ShadowPredictions.Where(s => s.CutoffSequence == 30), s =>
            {
                Assert.Null(s.Reward);
                Assert.False(s.GroupComplete);
            });
            Assert.Equal(updates, db.OnlineModelStates.Single().Updates);
            Assert.DoesNotContain(db.ShadowPredictions, s => s.CutoffSequence == 31);
        }
        await Assert.ThrowsAsync<AnalysisRequiredException>(() => analysis.RecalculateAsync());
        var restarted = new DrawService(factory, new AnalysisService(factory, options), options: options);
        await restarted.AddLatestRoundAsync(new AddDrawRequest(line));
        using (var db = factory.CreateDbContext())
        {
            var ledger = new ShadowLedger(db, LotteryProfile.UkLotto, options);
            var added = db.Draws.Where(d => d.DrawNumber == 31).ToList();
            var weights = db.HedgeWeightStates.OrderBy(h => h.StrategyName).Select(h => h.LogWeight).ToList();
            await ledger.OnDrawsAddedAsync(added);
            Assert.Equal(weights, db.HedgeWeightStates.OrderBy(h => h.StrategyName).Select(h => h.LogWeight));
            Assert.Equal(updates + 1, db.OnlineModelStates.Single().Updates);
            var s = db.ShadowPredictions.Include(s => s.Rounds).First(s => s.CutoffSequence == 30);
            Assert.Equal(created, s.CreatedUtc);
            Assert.Equal(line, s.Numbers());
            Assert.Equal(2, s.Rounds.Count);
            Assert.All(s.Rounds, r => Assert.Equal(6, r.Matches));
            Assert.True(s.ThreePlus);
            Assert.Single(await ledger.LoadOutcomesAsync(), o => o.StrategyName == s.StrategyName);
        }
        await Assert.ThrowsAsync<ValidationFailedException>(() =>
            restarted.AddLatestRoundAsync(new AddDrawRequest(line)));
        await Assert.ThrowsAsync<ValidationFailedException>(() =>
            restarted.AddDrawRoundsAsync(new AddDrawRoundsRequest([line, line], DrawNumber: 31)));
    }
}
