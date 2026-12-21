using LottoPredictor.Core.Data;
using LottoPredictor.Core.Analysis;
using LottoPredictor.Core.Dtos;
using LottoPredictor.Core.Models;
using LottoPredictor.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace LottoPredictor.Tests;

/// <summary>End-to-end service tests over a real (temp file) SQLite database.</summary>
public sealed class ServiceTests : IDisposable
{
    private sealed class TempDbFactory : IDbContextFactory<LottoDbContext>, IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"lotto-test-{Guid.NewGuid():N}.db");

        public LottoDbContext CreateDbContext()
        {
            var options = new DbContextOptionsBuilder<LottoDbContext>()
                .UseSqlite($"Data Source={Path}")
                .Options;
            var ctx = new LottoDbContext(options);
            ctx.Database.EnsureCreated();
            return ctx;
        }

        public void Dispose()
        {
            SqliteConnectionPoolCleaner.Clear();
            if (File.Exists(Path)) File.Delete(Path);
        }
    }

    private static class SqliteConnectionPoolCleaner
    {
        public static void Clear() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
    }

    private readonly TempDbFactory _factory = new();
    private readonly AnalysisService _analysis;
    private readonly DrawService _drawService;
    private readonly PredictionService _predictionService;

    public ServiceTests()
    {
        _analysis = new AnalysisService(_factory, new AnalysisOptions
        {
            BacktestEvalWindow = 30,
            BacktestWarmup = 150,
        });
        _drawService = new DrawService(_factory, _analysis);
        _predictionService = new PredictionService(_factory, _analysis);
    }

    public void Dispose() => _factory.Dispose();

    private async Task<PredictionDto> GenerateFromCurrentAnalysisAsync()
    {
        await _analysis.RecalculateAsync();
        return await _predictionService.GenerateAsync();
    }

    private void SeedDraws(int count, int poolSize = 59, int pickCount = 6)
    {
        using var db = _factory.CreateDbContext();
        var events = TestData.RandomHistory(count, poolSize, pickCount: pickCount);
        foreach (var e in events)
        {
            var draw = new Draw
            {
                Sequence = e.Sequence,
                DrawNumber = e.DrawNumber,
                Date = e.Date,
                Source = "csv",
            };
            draw.SetNumbers(e.Numbers);
            db.Draws.Add(draw);
        }
        db.SaveChanges();
    }

    [Fact]
    public async Task AddDraw_persists_assigns_next_sequence_and_draw_number()
    {
        SeedDraws(200);
        var added = await _drawService.AddDrawAsync(new AddDrawRequest([5, 10, 15, 20, 25, 59]));

        Assert.Equal(201, added.Sequence);
        Assert.Equal(201, added.DrawNumber);
        Assert.Equal(new[] { 5, 10, 15, 20, 25, 59 }, added.Numbers);
        Assert.Equal("manual", added.Source);
        Assert.Equal(201, await _drawService.CountAsync());

        var latest = await _drawService.GetLatestAsync();
        Assert.Equal(added.Numbers, latest!.Numbers);
    }

    [Fact]
    public async Task AddDraw_rejects_invalid_input()
    {
        SeedDraws(200);
        await Assert.ThrowsAsync<ValidationFailedException>(
            () => _drawService.AddDrawAsync(new AddDrawRequest([1, 2, 3, 4, 5])));
        await Assert.ThrowsAsync<ValidationFailedException>(
            () => _drawService.AddDrawAsync(new AddDrawRequest([1, 1, 3, 4, 5, 6])));
        await Assert.ThrowsAsync<ValidationFailedException>(
            () => _drawService.AddDrawAsync(new AddDrawRequest([1, 2, 3, 4, 5, 60])));
        Assert.Equal(200, await _drawService.CountAsync());
    }

    [Fact]
    public async Task AddDraw_rejects_a_date_before_the_latest_sequence()
    {
        SeedDraws(200);

        var exception = await Assert.ThrowsAsync<ValidationFailedException>(() =>
            _drawService.AddDrawAsync(new AddDrawRequest(
                [5, 10, 15, 20, 25, 59], Date: "2020-01-01")));

        Assert.Contains("before the latest", exception.Message);
        Assert.Equal(200, await _drawService.CountAsync());
    }

    [Fact]
    public async Task UpdateDraw_rejects_a_date_that_breaks_sequence_order()
    {
        SeedDraws(200);
        var latest = (await _drawService.GetLatestAsync())!;

        var exception = await Assert.ThrowsAsync<ValidationFailedException>(() =>
            _drawService.UpdateDrawAsync(latest.Id, new UpdateDrawRequest(
                latest.Numbers, Date: "2020-01-01")));

        Assert.Contains("group identity is immutable", exception.Message);
    }

    [Fact]
    public async Task Rebuilding_analysis_for_same_dataset_does_not_advance_generation()
    {
        SeedDraws(200);

        var first = await _analysis.RecalculateAsync();
        _analysis.Invalidate();
        var second = await _analysis.RecalculateAsync();

        Assert.Equal(first.Draws.Count, second.Draws.Count);
        Assert.Equal(first.LearningGeneration, second.LearningGeneration);
        Assert.Equal(first.ActiveStrategy, second.ActiveStrategy);
        Assert.Equal(first.AllStrategies, second.AllStrategies);
    }

    [Fact]
    public async Task Saved_winners_and_changed_holdout_cannot_influence_training_or_selection()
    {
        SeedDraws(200);
        var first = await _analysis.RecalculateAsync();
        using (var db = _factory.CreateDbContext())
        {
            db.LearnedStrategies.Add(new LearnedStrategy
            {
                Name = "learned-contaminated", WLongTerm = 100, Generation = 99,
            });
            int cutoff = Backtester.SelectionCutoff(200, 30, 150);
            foreach (var draw in db.Draws.Where(d => d.Sequence > cutoff))
            {
                draw.N1 = 1; draw.N2 = 2; draw.N3 = 3;
                draw.N4 = 4; draw.N5 = 5; draw.N6 = 6;
            }
            await db.SaveChangesAsync();
        }
        _analysis.Invalidate();
        var second = await _analysis.RecalculateAsync();
        Assert.Equal(first.AllStrategies, second.AllStrategies);
        Assert.Equal(first.ActiveStrategy, second.ActiveStrategy);
        Assert.Equal(first.Backtest.SelectionStrategies.SelectMany(s => s.MatchCounts),
            second.Backtest.SelectionStrategies.SelectMany(s => s.MatchCounts));
        Assert.DoesNotContain(second.AllStrategies, s => s.Name == "learned-contaminated");
    }

    [Fact]
    public async Task AddDrawRounds_stores_two_sequences_under_one_draw_number()
    {
        SeedDraws(200);
        var rounds = await _drawService.AddDrawRoundsAsync(new AddDrawRoundsRequest([
            [5, 10, 15, 20, 25, 59],
            [3, 12, 21, 30, 39, 48],
        ], [7, 8]));

        Assert.Equal(2, rounds.Count);
        Assert.Equal([201, 202], rounds.Select(draw => draw.Sequence));
        Assert.All(rounds, draw => Assert.Equal(201, draw.DrawNumber));
        Assert.Equal(rounds[0].Date, rounds[1].Date);
        Assert.Equal("Manual Round 1", rounds[0].Machine);
        Assert.Equal("Manual Round 2", rounds[1].Machine);
        Assert.Equal([7, 8], rounds.Select(draw => draw.Bonus));
        Assert.Equal(202, await _drawService.CountAsync());
    }

    [Fact]
    public async Task Bonus_ball_can_be_updated_but_cannot_duplicate_a_main_number()
    {
        SeedDraws(200);
        var added = await _drawService.AddDrawAsync(
            new AddDrawRequest([5, 10, 15, 20, 25, 59], 7));

        var updated = await _drawService.UpdateDrawAsync(
            added.Id, new UpdateDrawRequest(added.Numbers, 8));

        Assert.Equal(8, updated.Bonus);
        await Assert.ThrowsAsync<ValidationFailedException>(() =>
            _drawService.UpdateDrawAsync(added.Id, new UpdateDrawRequest(added.Numbers, 10)));
    }

    [Fact]
    public async Task Statistics_returns_both_rounds_for_the_latest_draw()
    {
        SeedDraws(200);
        var added = await _drawService.AddDrawRoundsAsync(new AddDrawRoundsRequest([
            [5, 10, 15, 20, 25, 59],
            [3, 12, 21, 30, 39, 48],
        ]));
        var statistics = new StatisticsService(_analysis, _drawService);

        await _analysis.RecalculateAsync();
        var result = await statistics.GetStatisticsAsync();

        Assert.Equal(2, result.LatestRounds.Count);
        Assert.Equal(added.Select(round => round.Id), result.LatestRounds.Select(round => round.Id));
        Assert.All(result.LatestRounds, round => Assert.Equal(201, round.DrawNumber));
    }

    [Fact]
    public async Task Statistics_returns_same_day_legacy_rounds_with_different_draw_numbers()
    {
        SeedDraws(200);
        var first = new Draw { Sequence = 201, DrawNumber = 201, Date = new DateOnly(2026, 12, 21) };
        var second = new Draw { Sequence = 202, DrawNumber = 202, Date = first.Date };
        first.SetNumbers([5, 10, 15, 20, 25, 59]);
        second.SetNumbers([3, 12, 21, 30, 39, 48]);
        using (var db = _factory.CreateDbContext())
        {
            db.Draws.AddRange(first, second);
            db.SaveChanges();
        }
        var statistics = new StatisticsService(_analysis, _drawService);

        await _analysis.RecalculateAsync();
        var result = await statistics.GetStatisticsAsync();

        Assert.NotEqual(first.DrawNumber, second.DrawNumber);
        Assert.Equal([first.Id, second.Id], result.LatestRounds.Select(round => round.Id));
        Assert.All(result.LatestRounds, round => Assert.Equal(second.Date.ToString("yyyy-MM-dd"), round.Date));
    }

    [Fact]
    public async Task AddDrawRounds_rejects_both_atomically_when_either_round_is_invalid()
    {
        SeedDraws(200);

        var exception = await Assert.ThrowsAsync<ValidationFailedException>(() =>
            _drawService.AddDrawRoundsAsync(new AddDrawRoundsRequest([
                [5, 10, 15, 20, 25, 59],
                [1, 1, 3, 4, 5, 6],
            ])));

        Assert.Contains(exception.Errors, error => error.StartsWith("Round 2:"));
        Assert.Equal(200, await _drawService.CountAsync());
    }

    [Fact]
    public async Task DrawHistory_is_paged_newest_first()
    {
        SeedDraws(200);

        var page = await _drawService.GetDrawHistoryAsync(offset: 10, limit: 5);

        Assert.Equal(200, page.Total);
        Assert.Equal(10, page.Offset);
        Assert.Equal(5, page.Limit);
        Assert.Equal([190, 189, 188, 187, 186], page.Items.Select(draw => draw.Sequence));
    }

    [Fact]
    public async Task DrawHistory_caps_each_response_at_200_items()
    {
        SeedDraws(250);

        var initial = await _drawService.GetDrawHistoryAsync(limit: 9999);
        var next = await _drawService.GetDrawHistoryAsync(offset: 200, limit: 200);

        Assert.Equal(200, initial.Items.Count);
        Assert.Equal(250, initial.Total);
        Assert.Equal(200, initial.Limit);
        Assert.Equal(50, next.Items.Count);
        Assert.Equal(200, next.Offset);
    }

    [Fact]
    public async Task AddLatestRound_completes_latest_draw_group_only_once()
    {
        SeedDraws(200);
        var first = await _drawService.AddDrawAsync(new AddDrawRequest([1, 2, 3, 4, 5, 6]));

        var second = await _drawService.AddLatestRoundAsync(
            new AddDrawRequest([7, 8, 9, 10, 11, 12]));

        Assert.Equal(first.DrawNumber, second.DrawNumber);
        Assert.Equal(first.Date, second.Date);
        Assert.Equal(first.Sequence + 1, second.Sequence);
        Assert.Equal("Manual Round 2", second.Machine);
        await Assert.ThrowsAsync<ValidationFailedException>(() =>
            _drawService.AddLatestRoundAsync(new AddDrawRequest([13, 14, 15, 16, 17, 18])));
        Assert.Equal(202, await _drawService.CountAsync());
    }

    [Fact]
    public async Task AddDraw_marks_analysis_stale_without_recalculating_and_blocks_generation()
    {
        SeedDraws(200);
        var before = await _analysis.RecalculateAsync();
        await _drawService.AddDrawAsync(new AddDrawRequest([1, 2, 3, 4, 5, 6]));
        var cached = await _analysis.GetSnapshotAsync();
        var status = await _analysis.GetStatusAsync();
        Assert.Same(before, cached);
        Assert.True(status.NeedsRecalculation);
        Assert.Equal(201, status.DrawCount);
        Assert.Equal(200, status.AnalyzedDrawCount);
        await Assert.ThrowsAsync<AnalysisRequiredException>(() => _predictionService.GenerateAsync());
        await Assert.ThrowsAsync<AnalysisRequiredException>(() => _analysis.RecalculateAsync());
        await _drawService.AddLatestRoundAsync(new AddDrawRequest([7, 8, 9, 10, 11, 12]));
        var after = await _analysis.RecalculateAsync();

        Assert.Equal(200, before.Draws.Count);
        Assert.Equal(202, after.Draws.Count);
        Assert.Equal(before.Features.For(1).TotalCount + 1, after.Features.For(1).TotalCount);
        Assert.False((await _analysis.GetStatusAsync()).NeedsRecalculation);
    }

    [Fact]
    public async Task Initial_reads_never_recalculate_or_create_learning_logs()
    {
        SeedDraws(200);
        var status = await _analysis.GetStatusAsync();
        Assert.False(status.HasAnalysis);
        Assert.True(status.NeedsRecalculation);
        Assert.False(status.UseAllHistory);
        Assert.True(status.CanRecalculate);
        await Assert.ThrowsAsync<AnalysisRequiredException>(() => _analysis.GetSnapshotAsync());
        await Assert.ThrowsAsync<AnalysisRequiredException>(() => _predictionService.GenerateAsync());
        using var db = _factory.CreateDbContext();
        Assert.Empty(db.StrategyPerformanceLogs);
        Assert.Empty(db.LearnedStrategies);
    }

    [Fact]
    public async Task All_history_extends_validation_without_changing_full_history_features()
    {
        SeedDraws(165);
        var analysis = new AnalysisService(_factory, new AnalysisOptions
        {
            BacktestEvalWindow = 6, BacktestWarmup = 150,
        });
        var recent = await analysis.RecalculateAsync();
        var all = await analysis.RecalculateAsync(useAllHistory: true);
        Assert.Equal(6, recent.Backtest.SelectionEvaluated + recent.Backtest.HoldoutEvaluated);
        Assert.Equal(15, all.Backtest.SelectionEvaluated + all.Backtest.HoldoutEvaluated);
        Assert.Equal(165, recent.Draws.Count);
        Assert.Equal(recent.Features.For(1).TotalCount, all.Features.For(1).TotalCount);
        Assert.True((await analysis.GetStatusAsync()).UseAllHistory);
        Assert.False((await analysis.GetStatusAsync()).NeedsRecalculation);
        var reset = await analysis.RecalculateAsync(useAllHistory: false);
        Assert.False(reset.UseAllHistory);
        var status = await analysis.GetStatusAsync();
        Assert.Equal(100, status.ProgressPercent);
        Assert.Equal("Complete", status.ProgressStage);
        Assert.False(status.IsCalculating);
        Assert.Equal(6, reset.Backtest.SelectionEvaluated + reset.Backtest.HoldoutEvaluated);
    }

    [Fact]
    public async Task Correcting_draws_without_changing_count_marks_analysis_stale()
    {
        SeedDraws(165);
        var before = await _analysis.RecalculateAsync();
        var latest = (await _drawService.GetLatestAsync())!;
        await _drawService.UpdateDrawAsync(latest.Id, new UpdateDrawRequest([1, 2, 3, 4, 5, 6]));
        var status = await _analysis.GetStatusAsync();
        Assert.Equal(status.DrawCount, status.AnalyzedDrawCount);
        Assert.True(status.NeedsRecalculation);
        Assert.Same(before, await _analysis.GetSnapshotAsync());
    }

    private sealed class FixedLotterySelection(LotteryProfile profile) : ILotterySelection
    {
        public LotteryProfile Current => profile;
    }

    [Theory]
    [InlineData("uk-lotto")]
    [InlineData("euromillions")]
    [InlineData("set-for-life")]
    public async Task Manual_recalculation_and_stale_generation_guard_work_for_every_lottery(string key)
    {
        var lottery = LotteryProfile.FromKey(key);
        var selection = new FixedLotterySelection(lottery);
        SeedDraws(165, lottery.MainPoolSize, lottery.MainNumberCount);
        using (var db = _factory.CreateDbContext())
        {
            if (!lottery.BonusSharesMainPool)
                foreach (var draw in db.Draws)
                {
                    draw.Bonus = 1;
                    draw.Bonus2 = lottery.BonusNumberCount == 2 ? 2 : null;
                }
            await db.SaveChangesAsync();
        }
        var analysis = new AnalysisService(_factory, new AnalysisOptions
        {
            BacktestEvalWindow = 6, BacktestWarmup = 150,
        }, selection);
        var predictions = new PredictionService(_factory, analysis, selection);
        var draws = new DrawService(_factory, analysis, selection);
        Assert.True((await analysis.GetStatusAsync()).NeedsRecalculation);
        Assert.False((await analysis.GetStatusAsync()).UseAllHistory);
        await Assert.ThrowsAsync<AnalysisRequiredException>(() => predictions.GenerateAsync());
        await analysis.RecalculateAsync();
        Assert.False((await analysis.GetStatusAsync()).NeedsRecalculation);
        var prediction = await predictions.GenerateAsync();
        Assert.Equal(lottery.MainNumberCount, prediction.Numbers.Length);
        await draws.AddDrawAsync(new AddDrawRequest(
            Enumerable.Range(1, lottery.MainNumberCount).ToArray(),
            Bonus: lottery.BonusSharesMainPool ? 10 : null,
            LuckyStars: lottery.BonusSharesMainPool ? null :
                Enumerable.Range(1, lottery.BonusNumberCount).ToArray()));
        Assert.True((await analysis.GetStatusAsync()).NeedsRecalculation);
        await Assert.ThrowsAsync<AnalysisRequiredException>(() => predictions.GenerateAsync());
    }

    [Fact]
    public async Task Generate_stores_prediction_with_cutoff_and_explanation()
    {
        SeedDraws(200);
        var prediction = await GenerateFromCurrentAnalysisAsync();

        Assert.Equal(6, prediction.Numbers.Distinct().Count());
        Assert.Equal(200, prediction.CutoffSequence);
        Assert.NotNull(prediction.Explanation);
        Assert.Equal(6, prediction.Explanation!.Count);
        Assert.StartsWith("v4-three-plus/", prediction.ModelVersion);
        Assert.Null(prediction.Matches);

        var latest = await _predictionService.GetLatestAsync();
        Assert.Equal(prediction.Numbers, latest!.Numbers);
        Assert.NotNull(latest.Explanation);
    }

    [Fact]
    public async Task Adding_result_evaluates_outstanding_prediction()
    {
        SeedDraws(200);
        var prediction = await GenerateFromCurrentAnalysisAsync();

        // Enter an actual result that shares exactly three numbers with the prediction.
        var predicted = prediction.Numbers;
        var others = Enumerable.Range(1, 59).Except(predicted).Take(3).ToArray();
        var actual = predicted.Take(3).Concat(others).ToArray();
        await _drawService.AddDrawAsync(new AddDrawRequest(actual));

        var evaluated = (await _predictionService.GetHistoryAsync()).Single(p => p.Id == prediction.Id);
        Assert.Equal(3, evaluated.Matches);
        Assert.Equal(actual.OrderBy(x => x).ToArray(), evaluated.ActualNumbers);
    }

    [Fact]
    public async Task Portfolio_is_persisted_and_every_line_is_evaluated_against_both_rounds()
    {
        SeedDraws(200);
        var single = await GenerateFromCurrentAnalysisAsync();
        var portfolio = await _predictionService.GeneratePortfolioAsync(count: 8);

        Assert.NotNull(portfolio.PortfolioId);
        Assert.Equal(8, portfolio.LineCount);
        Assert.Equal(2, portfolio.RoundCount);
        Assert.True(portfolio.ProbabilityIsExact);
        Assert.NotNull(portfolio.Simulation);
        Assert.True(portfolio.Simulation.Exhaustive);
        Assert.Equal(portfolio.Simulation.Probability, portfolio.PortfolioThreePlusProbability, 9);
        Assert.Equal(1 - Math.Pow(1 - portfolio.PortfolioThreePlusProbability, 2), portfolio.AnyRoundThreePlusProbability, 9);
        Assert.All(portfolio.Lines, line => Assert.NotNull(line.Prediction));
        Assert.Null(portfolio.BestMatches);

        // The single-line endpoint must not be hijacked by portfolio rows.
        Assert.Equal(single.Id, (await _predictionService.GetLatestAsync())!.Id);

        // Round 1 shares four numbers with line 3; round 2 shares none with any line.
        var line3 = portfolio.Lines[2].Numbers;
        var unused = Enumerable.Range(1, 59).Except(portfolio.Lines.SelectMany(l => l.Numbers)).ToArray();
        var round1 = line3.Take(4).Concat(unused.Take(2)).ToArray();
        var round2 = unused.Skip(2).Take(6).ToArray();
        await _drawService.AddDrawRoundsAsync(new AddDrawRoundsRequest([round1, round2]));

        var latest = (await _predictionService.GetLatestPortfolioAsync())!;
        Assert.Equal(portfolio.PortfolioId, latest.PortfolioId);
        Assert.All(latest.Lines, line => Assert.Equal(2, line.Prediction!.Evaluations.Count));
        Assert.Equal(4, latest.BestMatches);
        Assert.Equal(1, latest.BestMatchesRound);
        Assert.Equal(3, latest.BestMatchesRank);
        Assert.Equal(portfolio.PortfolioThreePlusProbability, latest.PortfolioThreePlusProbability, 9);
    }

    [Fact]
    public async Task Adding_two_rounds_records_each_round_and_uk_bonus_match()
    {
        SeedDraws(200);
        using (var db = _factory.CreateDbContext())
        {
            var prediction = new Prediction
            {
                CreatedUtc = DateTime.UtcNow,
                CutoffSequence = 200,
                CutoffDrawNumber = 200,
                ModelVersion = "test",
                StrategyName = "test",
            };
            prediction.SetNumbers([14, 22, 31, 38, 45, 54]);
            db.Predictions.Add(prediction);
            db.SaveChanges();
        }

        await _drawService.AddDrawRoundsAsync(new AddDrawRoundsRequest(
            [[2, 32, 35, 44, 48, 56], [10, 12, 29, 31, 36, 54]], [26, 22]));

        await using var verificationDb = _factory.CreateDbContext();
        var evaluations = await verificationDb.PredictionEvaluations
            .Include(evaluation => evaluation.EvaluatedDraw)
            .OrderBy(evaluation => evaluation.EvaluatedDraw.Sequence)
            .ToListAsync();
        Assert.Collection(evaluations,
            first =>
            {
                Assert.Equal(0, first.Matches);
                Assert.Equal(0, first.BonusMatches);
            },
            second =>
            {
                Assert.Equal(2, second.Matches);
                Assert.Equal(1, second.BonusMatches);
            });
        Assert.Equal(202, (await _analysis.RecalculateAsync()).Draws.Count);
    }

    [Fact]
    public async Task Adding_latest_round_preserves_first_round_evaluation()
    {
        SeedDraws(200);
        var prediction = await GenerateFromCurrentAnalysisAsync();
        var predicted = prediction.Numbers;
        var other = Enumerable.Range(1, 59).Except(predicted).ToArray();
        var firstRound = predicted.Take(1).Concat(other.Take(5)).ToArray();
        var secondRound = predicted.Take(3).Concat(other.Skip(5).Take(3)).ToArray();

        await _drawService.AddDrawAsync(new AddDrawRequest(firstRound, other[10]));
        await _drawService.AddLatestRoundAsync(new AddDrawRequest(secondRound, predicted[5]));

        var evaluated = (await _predictionService.GetHistoryAsync()).Single(item => item.Id == prediction.Id);
        Assert.Collection(evaluated.Evaluations,
            first =>
            {
                Assert.Equal(1, first.Matches);
                Assert.Equal(0, first.BonusMatches);
            },
            second =>
            {
                Assert.Equal(3, second.Matches);
                Assert.Equal(1, second.BonusMatches);
            });
    }

    [Fact]
    public async Task Correcting_draw_recalculates_prediction_evaluated_against_it()
    {
        SeedDraws(200);
        var prediction = await GenerateFromCurrentAnalysisAsync();
        var nonPredicted = Enumerable.Range(1, 59).Except(prediction.Numbers).ToArray();
        var original = prediction.Numbers.Take(1).Concat(nonPredicted.Take(5)).ToArray();
        var added = await _drawService.AddDrawAsync(new AddDrawRequest(original));

        var corrected = prediction.Numbers.Take(4).Concat(nonPredicted.Skip(5).Take(2)).ToArray();
        await _drawService.UpdateDrawAsync(added.Id, new UpdateDrawRequest(corrected));

        var evaluated = (await _predictionService.GetHistoryAsync()).Single(item => item.Id == prediction.Id);
        Assert.Equal(4, evaluated.Matches);
        Assert.Equal(corrected.OrderBy(number => number), evaluated.ActualNumbers);
        await Assert.ThrowsAsync<AnalysisRequiredException>(() => _analysis.RecalculateAsync());
        await _drawService.AddLatestRoundAsync(new AddDrawRequest([7, 8, 9, 10, 11, 12]));
        Assert.Equal(202, (await _analysis.RecalculateAsync()).Draws.Count);
    }

    [Fact]
    public async Task Correcting_one_round_does_not_change_the_other_evaluation()
    {
        SeedDraws(200);
        var prediction = await GenerateFromCurrentAnalysisAsync();
        var predicted = prediction.Numbers;
        var other = Enumerable.Range(1, 59).Except(predicted).ToArray();
        var added = await _drawService.AddDrawRoundsAsync(new AddDrawRoundsRequest(
            [predicted.Take(1).Concat(other.Take(5)).ToArray(),
             predicted.Take(2).Concat(other.Skip(5).Take(4)).ToArray()]));

        var corrected = predicted.Take(4).Concat(other.Skip(9).Take(2)).ToArray();
        await _drawService.UpdateDrawAsync(added[0].Id, new UpdateDrawRequest(corrected));

        var evaluated = (await _predictionService.GetHistoryAsync()).Single(item => item.Id == prediction.Id);
        Assert.Collection(evaluated.Evaluations,
            first => Assert.Equal(4, first.Matches),
            second => Assert.Equal(2, second.Matches));
    }

    [Fact]
    public async Task Prediction_made_after_result_is_not_evaluated_against_it()
    {
        SeedDraws(200);
        await _drawService.AddDrawRoundsAsync(new AddDrawRoundsRequest(
            [[1, 2, 3, 4, 5, 6], [7, 8, 9, 10, 11, 12]]));
        var prediction = await GenerateFromCurrentAnalysisAsync();

        Assert.Null(prediction.Matches);
        Assert.Equal(202, prediction.CutoffSequence);
    }

    [Fact]
    public async Task Explanation_reflects_data_at_cutoff_not_later_draws()
    {
        SeedDraws(200);
        var prediction = await GenerateFromCurrentAnalysisAsync();
        var explanationBefore = (await _predictionService.GetLatestAsync())!.Explanation!;

        // Add a draw containing the first predicted number; the stored prediction's
        // explanation must still reflect the original cutoff.
        int first = prediction.Numbers[0];
        var filler = Enumerable.Range(1, 59).Where(n => n != first).Take(5);
        await _drawService.AddDrawAsync(new AddDrawRequest(filler.Append(first).ToArray()));

        var explanationAfter = (await _predictionService.GetLatestAsync())!.Explanation!;
        Assert.Equal(
            explanationBefore.Select(e => e.OverallFrequency),
            explanationAfter.Select(e => e.OverallFrequency));
    }
}
