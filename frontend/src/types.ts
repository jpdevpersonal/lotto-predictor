export type LotteryKey = "uk-lotto" | "euromillions" | "set-for-life";

export interface LotteryProfile {
  key: LotteryKey;
  name: string;
  mainNumberCount: number;
  mainPoolSize: number;
  luckyStarCount: number;
  luckyStarPoolSize: number;
  roundCount: number;
  /** Label for the bonus/lucky star/life ball input(s), e.g. "Bonus", "Lucky Star", "Life Ball". */
  bonusLabel: string;
}

export const LOTTERIES: Record<LotteryKey, LotteryProfile> = {
  "uk-lotto": {
    key: "uk-lotto",
    name: "UK National Lottery",
    mainNumberCount: 6,
    mainPoolSize: 59,
    luckyStarCount: 0,
    luckyStarPoolSize: 0,
    roundCount: 2,
    bonusLabel: "Bonus",
  },
  euromillions: {
    key: "euromillions",
    name: "EuroMillions",
    mainNumberCount: 5,
    mainPoolSize: 50,
    luckyStarCount: 2,
    luckyStarPoolSize: 12,
    roundCount: 1,
    bonusLabel: "Lucky Star",
  },
  "set-for-life": {
    key: "set-for-life",
    name: "Set For Life",
    mainNumberCount: 5,
    mainPoolSize: 47,
    luckyStarCount: 1,
    luckyStarPoolSize: 10,
    roundCount: 1,
    bonusLabel: "Life Ball",
  },
};

export interface DrawDto {
  id: number;
  sequence: number;
  drawNumber: number;
  date: string;
  numbers: number[];
  bonus: number | null;
  luckyStars: number[];
  machine: string;
  ballSet: string;
  source: string;
  round: number | null;
  expectedRounds: number | null;
}

export interface DrawHistoryDto {
  items: DrawDto[];
  total: number;
  offset: number;
  limit: number;
}

export interface NumberExplanationDto {
  number: number;
  overallFrequency: number;
  overallRate: number;
  count10: number;
  count25: number;
  count50: number;
  count100: number;
  drawsSinceSeen: number;
  averageGap: number;
  gapRatio: number;
  modelScore: number;
}

export interface PredictionEvaluationDto {
  evaluatedDrawId: number;
  drawNumber: number;
  round: number | null;
  actualNumbers: number[];
  matches: number;
  bonus: number | null;
  bonusMatches: number | null;
  actualLuckyStars: number[];
  luckyStarMatches: number | null;
  evaluatedUtc: string;
}

export interface PredictionDto {
  id: number;
  createdUtc: string;
  numbers: number[];
  luckyStars: number[];
  cutoffSequence: number;
  cutoffDrawNumber: number;
  modelVersion: string;
  strategyName: string;
  actualNumbers: number[] | null;
  matches: number | null;
  actualLuckyStars: number[] | null;
  luckyStarMatches: number | null;
  evaluations: PredictionEvaluationDto[];
  explanation: NumberExplanationDto[] | null;
  portfolioId: string | null;
  portfolioRank: number | null;
  invalid: boolean;
  groupThreePlus: boolean | null;
}

export interface PortfolioLineDto {
  rank: number;
  numbers: number[];
  luckyStars: number[];
  score: number | null;
  maxOverlapWithEarlier: number;
  prediction: PredictionDto | null;
}

export interface PortfolioSimulationDto {
  trials: number;
  probability: number;
  ciLow: number;
  ciHigh: number;
  randomDistinctProbability: number | null;
  /** True when every possible draw was counted, so the probability is exact. */
  exhaustive: boolean;
}

export interface PortfolioDto {
  portfolioId: string | null;
  createdUtc: string;
  strategyName: string;
  modelVersion: string;
  cutoffDrawNumber: number;
  lineCount: number;
  roundCount: number;
  objective: string;
  singleLineThreePlusProbability: number;
  portfolioThreePlusProbability: number;
  probabilityIsExact: boolean;
  anyRoundThreePlusProbability: number;
  maxPairwiseOverlap: number;
  minimumLinesForEvenOdds: number;
  simulation: PortfolioSimulationDto | null;
  bestMatches: number | null;
  bestMatchesRound: number | null;
  bestMatchesRank: number | null;
  lines: PortfolioLineDto[];
}

export interface BestOfLinesDto {
  numbers: number[];
  frequencies: number[];
  luckyStars: number[];
  luckyStarFrequencies: number[];
  linesConsidered: number;
  strategyName: string;
  cutoffDrawNumber: number;
}

export interface StrategyBacktestDto {
  name: string;
  weights: string;
  evaluated: number;
  avgMatches: number;
  recencyWeightedAvg: number;
  pct0: number;
  pct1: number;
  pct2: number;
  pct3Plus: number;
  threePlusHits: number;
  threePlusRate: number;
  threePlusCiLow: number;
  threePlusCiHigh: number;
  isBest: boolean;
  isLearned: boolean;
}

export interface BacktestingDto {
  evaluatedDraws: number;
  warmupDraws: number;
  strategies: StrategyBacktestDto[];
  activeStrategyName: string;
  randomExpectedMatches: number;
  randomSimulatedAvgMatches: number;
  randomPct0: number;
  randomPct1: number;
  randomPct2: number;
  randomPct3Plus: number;
  randomThreePlusProbability: number;
  randomExpectedThreePlusHits: number;
  verdict: string;
}

export interface AnalysisStatusDto {
  progressPercent: number;
  progressStage: string;
  hasAnalysis: boolean;
  needsRecalculation: boolean;
  isCalculating: boolean;
  useAllHistory: boolean;
  drawCount: number;
  analyzedDrawCount: number;
  canRecalculate: boolean;
}

export interface StatisticsDto {
  drawCount: number;
  poolSize: number;
  poolChangeDrawNumber: number | null;
  latestDraw: DrawDto | null;
  latestRounds: DrawDto[];
}

export interface LearnedStrategyDto {
  name: string;
  weights: string;
  generation: number;
  avgMatches: number;
  recencyWeightedAvg: number;
  evaluatedDraws: number;
  createdUtc: string;
  status: string;
  bornAfterSequence: number;
  retiredUtc: string | null;
}

export interface PerformancePointDto {
  drawCount: number;
  loggedUtc: string;
  strategyName: string;
  avgMatches: number;
  recencyWeightedAvg: number;
  randomExpected: number;
  wasActive: boolean;
}

export interface UniformityDto {
  chiSquare: number;
  degreesOfFreedom: number;
  pValue: number;
  windowDraws: number;
  assessment: string;
}

export interface HedgeWeightDto {
  strategyName: string;
  weight: number;
}

export interface LearningDto {
  generation: number;
  analyzedDrawCount: number;
  refreshedUtc: string | null;
  activeStrategyName: string;
  activeWeights: string;
  activeIsLearned: boolean;
  uniformity: UniformityDto;
  hedgeWeights: HedgeWeightDto[];
  learnedStrategies: LearnedStrategyDto[];
  history: PerformancePointDto[];
  prospective: ProspectiveLearningDto | null;
}

export interface SelectionDto {
  activeName: string;
  source: "backtest" | "prospective" | string;
  reason: string;
  confidence: number | null;
  prospectiveDraws: number;
  minProspectiveDraws: number;
  promotedAtSequence: number;
}

export interface ProspectiveRecordDto {
  strategyName: string;
  kind: string;
  status: string | null;
  draws: number;
  threePlusHits: number;
  expectedThreePlusHits: number;
  meanMatches: number;
  meanExpectedMatches: number;
  meanScoreZ: number;
  scoreZTotal: number;
  meanReward: number;
  shrunkReward: number;
  hedgeWeight: number | null;
}

export interface ProspectivePointDto {
  cutoffSequence: number;
  cumulativeExcessMatches: number;
  cumulativeScoreZ: number;
}

export interface ProspectiveSeriesDto {
  strategyName: string;
  points: ProspectivePointDto[];
}

export interface CoefficientDto {
  feature: string;
  weight: number;
}

export interface OnlineModelDto {
  updates: number;
  updatedThroughSequence: number;
  coefficients: CoefficientDto[];
}

export interface ProspectiveLearningDto {
  selection: SelectionDto;
  scoredDraws: number;
  pendingLines: number;
  lastScoredSequence: number | null;
  leaderboard: ProspectiveRecordDto[];
  series: ProspectiveSeriesDto[];
  onlineModel: OnlineModelDto | null;
  lastError: string | null;
  confirmation: ConfirmationResult | null;
}

export interface ConfirmationResult {
  rulesVersion: string;
  challenger: string;
  reviewSize: number;
  alpha: number;
  sampleSize: number;
  hits: number;
  expectedChanceHits: number;
  pValue: number | null;
  test: string | null;
  passed: boolean;
  verdict: string;
}
