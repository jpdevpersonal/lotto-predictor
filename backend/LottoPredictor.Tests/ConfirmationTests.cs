using LottoPredictor.Core.Analysis;
using LottoPredictor.Core.Dtos;
using LottoPredictor.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace LottoPredictor.Tests;

public class ConfirmationTests
{
    private static ConfirmationTrial Trial(int size = 200) => new()
    {
        Challenger = ScoringStrategy.Candidates[0], ReviewSize = size, Alpha = 0.01,
        DeclaredUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
    };

    [Fact]
    public void Exact_tails_have_hand_checkable_values_and_correct_direction()
    {
        Assert.Equal(0.3125, StatFunctions.BinomialUpperTail(4, 3, 0.5), 12);
        Assert.Equal(0.15625, StatFunctions.BinomialUpperTail(3, 2, 0.25), 12);
        Assert.Equal(0.28, StatFunctions.PoissonBinomialUpperTail([0.1, 0.2], 1), 12);
        Assert.Equal(0.02, StatFunctions.PoissonBinomialUpperTail([0.1, 0.2], 2), 12);
        Assert.Equal(1, StatFunctions.BinomialUpperTail(10000, 1, 0.5), 8);
        Assert.Equal(1, StatFunctions.BinomialUpperTail(100, 0, 0.9));
        Assert.Equal(0, StatFunctions.BinomialUpperTail(100, 1, 0));
        Assert.Equal(1, StatFunctions.PoissonBinomialUpperTail([0, 1], 1));
    }

    [Fact]
    public void Fair_and_planted_fixtures_only_reject_upper_tail_at_fixed_review()
    {
        double p = Backtester.ThreePlusProbability(59, 6);
        int[] line = [1, 2, 3, 4, 5, 6];
        var fair = TestData.RandomHistory(400, 59, seed: 71).Chunk(2)
            .Select(g => new ConfirmationObservation(g.Any(r => Backtester.CountMatches(line, r.Numbers) >= 3),
                DrawGroups.AnyRoundProbability([p, p]))).ToList();
        Assert.False(ProspectiveConfirmation.Evaluate(Trial(), fair).Passed);
        var biased = fair.Select((o, i) => o with { Hit = i % 4 == 0 || o.Hit }).ToList();
        var early = ProspectiveConfirmation.Evaluate(Trial(), biased.Take(199).ToList());
        Assert.False(early.Passed);
        Assert.Null(early.PValue);
        var reviewed = ProspectiveConfirmation.Evaluate(Trial(), biased);
        Assert.True(reviewed.Passed);
        Assert.Equal(200, reviewed.SampleSize);
        Assert.Equal("exact upper-tail binomial", reviewed.Test);
        var mixed = biased.Select((o, i) => o with { Chance = i % 2 == 0 ? p : o.Chance }).ToList();
        var mixedResult = ProspectiveConfirmation.Evaluate(Trial(), mixed);
        Assert.True(mixedResult.Passed);
        Assert.Equal("exact upper-tail Poisson-binomial", mixedResult.Test);
        Assert.False(ProspectiveConfirmation.Evaluate(Trial(), fair.Select(o => o with { Hit = false }).ToList()).Passed);
        Assert.Equal(reviewed, ProspectiveConfirmation.Evaluate(Trial(), biased.Concat(biased).ToList()));
    }

    [Fact]
    public async Task One_persisted_challenger_no_early_or_composite_promotion_then_single_review()
    {
        using var factory = new DisposableDatabase();
        factory.Seed();
        var options = new AnalysisOptions
        {
            BacktestWarmup = 10, BacktestEvalWindow = 12, ConfirmationReviewSize = 3,
            MinProspectiveDraws = 1,
        };
        var analysis = new AnalysisService(factory, options);
        await analysis.RecalculateAsync();
        ConfirmationTrial initial;
        using (var db = factory.CreateDbContext())
            initial = (await new ConfirmationLedger(db, new ShadowLedger(db, LotteryProfile.UkLotto, options)).LoadAsync())!;
        options.ConfirmationReviewSize = 999; // Existing rules cannot be changed by recalculation or restart.
        for (int i = 0; i < 3; i++)
        {
            using var db = factory.CreateDbContext();
            var frozen = db.ShadowPredictions.OrderByDescending(s => s.CutoffSequence)
                .First(s => s.StrategyName == ProspectiveConfirmation.StrategyName);
            int[] line = frozen.Numbers();
            var service = new DrawService(factory, analysis, options: options);
            await service.AddDrawRoundsAsync(new AddDrawRoundsRequest([line, line]));
            // Composite wins are deliberately irrelevant to the UK confirmation gate.
            foreach (var s in db.ShadowPredictions.Where(s => s.StrategyName != ProspectiveConfirmation.StrategyName))
                s.Reward = 1000;
            await db.SaveChangesAsync();
            analysis = new AnalysisService(factory, options);
            var snapshot = await analysis.RecalculateAsync();
            var trial = (await new ConfirmationLedger(db,
                new ShadowLedger(db, LotteryProfile.UkLotto, options)).LoadAsync())!;
            Assert.Equal(initial.Challenger, trial.Challenger);
            Assert.Equal(initial.DeclaredUtc, trial.DeclaredUtc);
            Assert.Equal(3, trial.ReviewSize);
            Assert.Equal(i + 1, trial.Result!.SampleSize);
            Assert.Equal(i + 1, trial.Result.Hits); // Two hits in a group count once.
            Assert.Equal(i == 2, trial.Result.Passed);
            if (i < 2)
            {
                Assert.Null(trial.Result.PValue);
                Assert.Equal(ProspectiveEvaluator.SourceBacktest, snapshot.Selection!.Source);
                Assert.Equal("No demonstrated edge.", snapshot.Selection.Reason);
            }
            else
            {
                Assert.NotNull(trial.ReviewedUtc);
                Assert.Equal(ProspectiveConfirmation.Source, snapshot.Selection!.Source);
            }
        }
        using (var db = factory.CreateDbContext())
        {
            var confirmation = new ConfirmationLedger(db, new ShadowLedger(db, LotteryProfile.UkLotto, options));
            var before = await confirmation.LoadAsync();
            Assert.Equal(before!.Result, await confirmation.ReviewAsync());
            Assert.Equal(before.ReviewedUtc, (await confirmation.LoadAsync())!.ReviewedUtc);
        }
    }
}
