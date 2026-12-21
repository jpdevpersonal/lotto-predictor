namespace LottoPredictor.Core.Dtos;

/// <summary>Manual analysis state for the selected lottery; reading it never runs a backtest.</summary>
public sealed record AnalysisStatusDto(
    bool HasAnalysis,
    bool NeedsRecalculation,
    bool IsCalculating,
    bool UseAllHistory,
    int DrawCount,
    int AnalyzedDrawCount,
    bool CanRecalculate,
    int ProgressPercent = 0,
    string ProgressStage = "Not started");

/// <summary>Recalculates using the usual evaluation window or every eligible historical draw.</summary>
public sealed record RecalculateAnalysisRequest(bool UseAllHistory = false);

public record DrawDto(
    int Id,
    int Sequence,
    int DrawNumber,
    string Date,
    int[] Numbers,
    int? Bonus,
    int[] LuckyStars,
    string Machine,
    string BallSet,
    string Source,
    int? Round = null,
    int? ExpectedRounds = null);

public record AddDrawRequest(
    int[] Numbers, int? Bonus = null, int[]? LuckyStars = null, int? DrawNumber = null, string? Date = null);

public record GeneratePredictionRequest(bool ExcludeLastDrawNumbers = false);

public record GeneratePortfolioRequest(int Count = 10, bool ExcludeLastDrawNumbers = false);

public record AddDrawRoundsRequest(
    int[][] Rounds,
    int?[]? Bonuses = null,
    int[][]? LuckyStars = null,
    int? DrawNumber = null,
    string? Date = null);

public record UpdateDrawRequest(
    int[] Numbers,
    int? Bonus = null,
    int[]? LuckyStars = null,
    int? DrawNumber = null,
    string? Date = null);

public record DrawHistoryDto(
    IReadOnlyList<DrawDto> Items,
    int Total,
    int Offset,
    int Limit);

public record NumberExplanationDto(
    int Number,
    int OverallFrequency,
    double OverallRate,
    int Count10,
    int Count25,
    int Count50,
    int Count100,
    int DrawsSinceSeen,
    double AverageGap,
    double GapRatio,
    double ModelScore);

public record PredictionEvaluationDto(
    int EvaluatedDrawId,
    int DrawNumber,
    int? Round,
    int[] ActualNumbers,
    int Matches,
    int? Bonus,
    int? BonusMatches,
    int[] ActualLuckyStars,
    int? LuckyStarMatches,
    DateTime EvaluatedUtc);

public record PredictionDto(
    int Id,
    DateTime CreatedUtc,
    int[] Numbers,
    int[] LuckyStars,
    int CutoffSequence,
    int CutoffDrawNumber,
    string ModelVersion,
    string StrategyName,
    int[]? ActualNumbers,
    int? Matches,
    int[]? ActualLuckyStars,
    int? LuckyStarMatches,
    IReadOnlyList<PredictionEvaluationDto> Evaluations,
    IReadOnlyList<NumberExplanationDto>? Explanation,
    string? PortfolioId = null,
    int? PortfolioRank = null,
    bool Invalid = false,
    bool? GroupThreePlus = null);

public record PortfolioLineDto(
    int Rank,
    int[] Numbers,
    int[] LuckyStars,
    double? Score,
    int MaxOverlapWithEarlier,
    /// <summary>Persisted prediction row, null for screen-only portfolios.</summary>
    PredictionDto? Prediction);

/// <summary>Portfolio hit count; when <see cref="Exhaustive"/> every possible draw was counted,
/// so <see cref="Probability"/> is exact and the interval collapses to it.</summary>
public record PortfolioSimulationDto(
    int Trials,
    double Probability,
    double CiLow,
    double CiHigh,
    double? RandomDistinctProbability,
    bool Exhaustive = false);

public record PortfolioDto(
    string? PortfolioId,
    DateTime CreatedUtc,
    string StrategyName,
    string ModelVersion,
    int CutoffDrawNumber,
    int LineCount,
    int RoundCount,
    string Objective,
    /// <summary>P(one line matches 3+) in one round.</summary>
    double SingleLineThreePlusProbability,
    /// <summary>P(at least one line matches 3+) in one round; exact when ProbabilityIsExact.</summary>
    double PortfolioThreePlusProbability,
    bool ProbabilityIsExact,
    /// <summary>P(at least one line matches 3+ in at least one round of the next draw night).</summary>
    double AnyRoundThreePlusProbability,
    int MaxPairwiseOverlap,
    /// <summary>Necessary minimum from the union bound, not a guaranteed 50% chance.</summary>
    int MinimumLinesForEvenOdds,
    PortfolioSimulationDto? Simulation,
    /// <summary>Best match count over all lines and evaluated rounds, once evaluated.</summary>
    int? BestMatches,
    int? BestMatchesRound,
    int? BestMatchesRank,
    IReadOnlyList<PortfolioLineDto> Lines);

public record BestOfLinesDto(
    int[] Numbers,
    int[] Frequencies,
    int[] LuckyStars,
    int[] LuckyStarFrequencies,
    int LinesConsidered,
    string StrategyName,
    int CutoffDrawNumber);

public record NumberStatsDto(
    int Number,
    int TotalCount,
    int EligibleDraws,
    double FreqRate,
    int Count10,
    int Count25,
    int Count50,
    int Count100,
    int DrawsSinceLast,
    double AvgGap,
    double GapRatio,
    double RecentVsLongTerm,
    int[] PositionCounts);

public record SetStatsDto(
    double SumMean, double SumStd,
    double RangeMean, double RangeStd,
    double OddMean, double OddStd,
    double ConsecMean, double ConsecStd,
    double LowHalfMean, double LowHalfStd);

public record StatisticsDto(
    int DrawCount,
    int PoolSize,
    int? PoolChangeDrawNumber,
    DrawDto? LatestDraw,
    IReadOnlyList<DrawDto> LatestRounds,
    IReadOnlyList<NumberStatsDto> Numbers,
    SetStatsDto SetStats);

public record StrategyBacktestDto(
    string Name,
    string Weights,
    int Evaluated,
    double AvgMatches,
    double RecencyWeightedAvg,
    double Pct0,
    double Pct1,
    double Pct2,
    double Pct3Plus,
    int ThreePlusHits,
    double ThreePlusRate,
    double ThreePlusCiLow,
    double ThreePlusCiHigh,
    bool IsBest,
    bool IsLearned);

public record BacktestingDto(
    int EvaluatedDraws,
    int WarmupDraws,
    IReadOnlyList<StrategyBacktestDto> Strategies,
    string ActiveStrategyName,
    double RandomExpectedMatches,
    double RandomSimulatedAvgMatches,
    double RandomPct0,
    double RandomPct1,
    double RandomPct2,
    double RandomPct3Plus,
    double RandomThreePlusProbability,
    double RandomExpectedThreePlusHits,
    string Verdict);

public record LearnedStrategyDto(
    string Name,
    string Weights,
    int Generation,
    double AvgMatches,
    double RecencyWeightedAvg,
    int EvaluatedDraws,
    DateTime CreatedUtc,
    string Status = "Challenger",
    int BornAfterSequence = 0,
    DateTime? RetiredUtc = null);

public record PerformancePointDto(
    int DrawCount,
    DateTime LoggedUtc,
    string StrategyName,
    double AvgMatches,
    double RecencyWeightedAvg,
    double RandomExpected,
    bool WasActive);

public record LearningDto(
    int Generation,
    int AnalyzedDrawCount,
    DateTime? RefreshedUtc,
    string ActiveStrategyName,
    string ActiveWeights,
    bool ActiveIsLearned,
    UniformityDto Uniformity,
    IReadOnlyList<HedgeWeightDto> HedgeWeights,
    IReadOnlyList<LearnedStrategyDto> LearnedStrategies,
    IReadOnlyList<PerformancePointDto> History,
    ProspectiveLearningDto? Prospective = null);

/// <summary>Forward-only learning state: lines frozen before each draw and scored afterwards.</summary>
public record ProspectiveLearningDto(
    SelectionDto Selection,
    int ScoredDraws,
    int PendingLines,
    int? LastScoredSequence,
    IReadOnlyList<ProspectiveRecordDto> Leaderboard,
    IReadOnlyList<ProspectiveSeriesDto> Series,
    OnlineModelDto? OnlineModel,
    string? LastError,
    Analysis.ConfirmationResult? Confirmation = null);

public record SelectionDto(
    string ActiveName,
    string Source,
    string Reason,
    double? Confidence,
    int ProspectiveDraws,
    int MinProspectiveDraws,
    int PromotedAtSequence);

public record ProspectiveRecordDto(
    string StrategyName,
    string Kind,
    string? Status,
    int Draws,
    int ThreePlusHits,
    double ExpectedThreePlusHits,
    double MeanMatches,
    double MeanExpectedMatches,
    double MeanScoreZ,
    double ScoreZTotal,
    double MeanReward,
    double ShrunkReward,
    double? HedgeWeight);

public record ProspectiveSeriesDto(string StrategyName, IReadOnlyList<ProspectivePointDto> Points);

/// <summary>Cumulative excess over random after each scored draw. Both values are 0 in expectation
/// under a fair machine.</summary>
public record ProspectivePointDto(int CutoffSequence, double CumulativeExcessMatches, double CumulativeScoreZ);

public record OnlineModelDto(
    int Updates,
    int UpdatedThroughSequence,
    IReadOnlyList<CoefficientDto> Coefficients);

public record CoefficientDto(string Feature, double Weight);

public record UniformityDto(
    double ChiSquare,
    int DegreesOfFreedom,
    double PValue,
    int WindowDraws,
    string Assessment);

public record HedgeWeightDto(string StrategyName, double Weight);
