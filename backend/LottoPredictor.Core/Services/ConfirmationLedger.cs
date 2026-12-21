using System.Text.Json;
using LottoPredictor.Core.Analysis;
using LottoPredictor.Core.Data;
using Microsoft.EntityFrameworkCore;

namespace LottoPredictor.Core.Services;

public sealed class ConfirmationLedger(LottoDbContext db, ShadowLedger ledger)
{
    public async Task<ConfirmationTrial?> LoadAsync(CancellationToken ct = default)
    {
        var json = await ledger.GetStateAsync(ProspectiveConfirmation.StateKey, ct);
        return json is null ? null : JsonSerializer.Deserialize<ConfirmationTrial>(json)
            ?? throw new InvalidOperationException("Stored confirmation rules could not be read.");
    }

    public Task StoreAsync(ConfirmationTrial trial, CancellationToken ct = default) =>
        ledger.SetStateAsync(ProspectiveConfirmation.StateKey, JsonSerializer.Serialize(trial), ct);

    public async Task DeclareAsync(ScoringStrategy challenger, int cutoff, AnalysisOptions options, CancellationToken ct)
    {
        if (await LoadAsync(ct) is not null) return;
        var trial = new ConfirmationTrial
        {
            Challenger = challenger, ReviewSize = options.ConfirmationReviewSize,
            Alpha = options.ConfirmationAlpha, StartAfterSequence = cutoff, DeclaredUtc = DateTime.UtcNow,
        };
        trial.Result = ProspectiveConfirmation.Evaluate(trial, []);
        await StoreAsync(trial, ct);
    }

    public async Task<ConfirmationResult?> ReviewAsync(CancellationToken ct = default)
    {
        var trial = await LoadAsync(ct);
        if (trial is null) return null;
        if (trial.ReviewedUtc is not null || trial.InvalidReason is not null) return trial.Result;
        var all = await db.Draws.AsNoTracking().OrderBy(d => d.Sequence).ToListAsync(ct);
        var groups = DrawGroups.Build(ShadowLedger.MainEvents(all, LotteryProfile.UkLotto));
        var shadows = await db.ShadowPredictions.AsNoTracking()
            .Where(s => s.StrategyName == ProspectiveConfirmation.StrategyName)
            .ToDictionaryAsync(s => s.CutoffSequence, ct);
        var observations = new List<ConfirmationObservation>();
        foreach (var group in groups.Where(g => g.Rounds[0].Sequence > trial.StartAfterSequence))
        {
            if (!group.Complete || observations.Count == trial.ReviewSize) break;
            int cutoff = group.Start == 0 ? 0 : all[group.Start - 1].Sequence;
            var received = all[group.Start].RecordedUtc;
            if (!shadows.TryGetValue(cutoff, out var shadow) || shadow.Invalid || !shadow.GroupComplete ||
                shadow.CreatedUtc < trial.DeclaredUtc || received is null || shadow.CreatedUtc >= received ||
                shadow.GroupChance is null || shadow.ThreePlus is null)
            {
                trial.InvalidReason = "Confirmation invalidated: a group has no valid pre-result frozen line. No replacement cohort or automatic restart.";
                break;
            }
            observations.Add(new ConfirmationObservation(shadow.ThreePlus.Value, shadow.GroupChance.Value));
        }
        trial.Result = ProspectiveConfirmation.Evaluate(trial, observations);
        if (observations.Count == trial.ReviewSize && trial.InvalidReason is null)
            trial.ReviewedUtc = DateTime.UtcNow;
        await StoreAsync(trial, ct);
        return trial.Result;
    }

    public async Task InvalidateAsync(CancellationToken ct)
    {
        var trial = await LoadAsync(ct);
        if (trial is null) return;
        trial.InvalidReason = "Confirmation invalidated by a correction; replay is exploratory, not new prospective evidence. No automatic restart.";
        trial.Result = trial.Result is { } result
            ? result with { Passed = false, PValue = null, Test = null, Verdict = "No demonstrated edge. " + trial.InvalidReason }
            : ProspectiveConfirmation.Evaluate(trial, []);
        await StoreAsync(trial, ct);
    }
}
