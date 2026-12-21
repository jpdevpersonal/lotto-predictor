namespace LottoPredictor.Core.Analysis;

public sealed class ConfirmationTrial
{
    public string RulesVersion { get; set; } = "uk-single-line-groups-v1";
    public required ScoringStrategy Challenger { get; set; }
    public int ReviewSize { get; set; }
    public double Alpha { get; set; }
    public int StartAfterSequence { get; set; }
    public DateTime DeclaredUtc { get; set; }
    public string? InvalidReason { get; set; }
    public DateTime? ReviewedUtc { get; set; }
    public ConfirmationResult? Result { get; set; }
}

public sealed record ConfirmationObservation(bool Hit, double Chance);

public sealed record ConfirmationResult(
    string RulesVersion, string Challenger, int ReviewSize, double Alpha, int SampleSize,
    int Hits, double ExpectedChanceHits, double? PValue, string? Test, bool Passed, string Verdict);

public static class ProspectiveConfirmation
{
    public const string StateKey = "confirmation.uk.v1";
    public const string StrategyName = "confirmation-v1";
    public const string Source = "confirmation";

    public static ConfirmationResult Evaluate(ConfirmationTrial trial,
        IReadOnlyList<ConfirmationObservation> observations)
    {
        if (trial.ReviewSize < 1 || !double.IsFinite(trial.Alpha) || trial.Alpha <= 0 || trial.Alpha >= 1)
            throw new InvalidOperationException("Invalid predeclared confirmation rules.");
        if (observations.Any(o => !double.IsFinite(o.Chance) || o.Chance < 0 || o.Chance > 1))
            throw new InvalidOperationException("Invalid fair-draw group probability.");
        var cohort = observations.Take(trial.ReviewSize).ToList();
        int hits = cohort.Count(o => o.Hit);
        double expected = cohort.Sum(o => o.Chance);
        double? p = null;
        string? test = null;
        if (cohort.Count == trial.ReviewSize && trial.InvalidReason is null)
        {
            bool equal = cohort.Select(o => o.Chance).Distinct().Count() == 1;
            test = equal ? "exact upper-tail binomial" : "exact upper-tail Poisson-binomial";
            p = equal
                ? StatFunctions.BinomialUpperTail(cohort.Count, hits, cohort[0].Chance)
                : StatFunctions.PoissonBinomialUpperTail(cohort.Select(o => o.Chance).ToArray(), hits);
        }
        bool passed = p <= trial.Alpha && hits > expected;
        return new ConfirmationResult(trial.RulesVersion, trial.Challenger.Name, trial.ReviewSize,
            trial.Alpha, cohort.Count, hits, expected, p, test, passed,
            passed ? "Prospective confirmation passed at the predeclared review point."
                : "No demonstrated edge." + (trial.InvalidReason is null ? "" : $" {trial.InvalidReason}"));
    }
}
