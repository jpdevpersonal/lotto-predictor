using Microsoft.EntityFrameworkCore;

namespace LottoPredictor.Core.Data;

/// <summary>EnsureCreated does nothing on an existing database, so the prospective-learning
/// tables and columns are added here. Every statement is idempotent.</summary>
public static class LearningSchema
{
    public static async Task EnsureAsync(LottoDbContext db, CancellationToken ct = default, bool ukLotto = false)
    {
        bool upgradingGroups = ukLotto && (await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS \"Value\" FROM pragma_table_info('ShadowPredictions') WHERE name='GroupComplete'")
            .ToListAsync(ct)).Single() == 0;
        await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "ShadowPredictions" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_ShadowPredictions" PRIMARY KEY AUTOINCREMENT,
            "StrategyName" TEXT NOT NULL,
            "StrategyKind" TEXT NOT NULL,
            "Weights" TEXT NOT NULL,
            "CutoffSequence" INTEGER NOT NULL,
            "NumbersCsv" TEXT NOT NULL,
            "ScoresCsv" TEXT NOT NULL,
            "RandomThreePlusProbability" REAL NOT NULL,
            "RandomExpectedMatches" REAL NOT NULL,
            "CreatedUtc" TEXT NOT NULL,
            "TargetDrawId" INTEGER NULL,
            "Matches" INTEGER NULL,
            "ThreePlus" INTEGER NULL,
            "ScoreZ" REAL NULL,
            "Reward" REAL NULL,
            "ScoredUtc" TEXT NULL,
            "Invalid" INTEGER NOT NULL DEFAULT 0
        );
        """, ct);
        await db.Database.ExecuteSqlRawAsync("""
        DROP INDEX IF EXISTS "IX_ShadowPredictions_StrategyName_CutoffSequence";
        CREATE UNIQUE INDEX "IX_ShadowPredictions_StrategyName_CutoffSequence"
        ON "ShadowPredictions" ("StrategyName", "CutoffSequence") WHERE "Invalid" = 0;
        """, ct);
        await db.Database.ExecuteSqlRawAsync("""
        CREATE INDEX IF NOT EXISTS "IX_ShadowPredictions_CutoffSequence"
        ON "ShadowPredictions" ("CutoffSequence");
        """, ct);
        await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "HedgeWeightStates" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_HedgeWeightStates" PRIMARY KEY AUTOINCREMENT,
            "StrategyName" TEXT NOT NULL,
            "LogWeight" REAL NOT NULL,
            "UpdatedThroughSequence" INTEGER NOT NULL
        );
        """, ct);
        await db.Database.ExecuteSqlRawAsync("""
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_HedgeWeightStates_StrategyName"
        ON "HedgeWeightStates" ("StrategyName");
        """, ct);
        await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "OnlineModelStates" (
            "Id" INTEGER NOT NULL CONSTRAINT "PK_OnlineModelStates" PRIMARY KEY AUTOINCREMENT,
            "Name" TEXT NOT NULL,
            "WeightsCsv" TEXT NOT NULL,
            "AccumulatorsCsv" TEXT NOT NULL,
            "Updates" INTEGER NOT NULL,
            "UpdatedThroughSequence" INTEGER NOT NULL,
            "UpdatedUtc" TEXT NOT NULL
        );
        """, ct);
        await db.Database.ExecuteSqlRawAsync("""
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_OnlineModelStates_Name"
        ON "OnlineModelStates" ("Name");
        """, ct);
        await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "LearningStateEntries" (
            "Key" TEXT NOT NULL CONSTRAINT "PK_LearningStateEntries" PRIMARY KEY,
            "Value" TEXT NOT NULL
        );
        """, ct);

#pragma warning disable EF1002 // Values below are compile-time schema identifiers, never request data.
        foreach (var (column, definition) in new[]
                 {
                     ("BornAfterSequence", "INTEGER NOT NULL DEFAULT 0"),
                     ("Status", "TEXT NOT NULL DEFAULT 'Challenger'"),
                     ("RetiredUtc", "TEXT NULL"),
                 })
        {
            bool exists = (await db.Database.SqlQueryRaw<int>(
                    $"SELECT COUNT(*) AS \"Value\" FROM pragma_table_info('LearnedStrategies') WHERE name='{column}'")
                .ToListAsync(ct)).First() > 0;
            if (!exists)
                await db.Database.ExecuteSqlRawAsync(
                    $"ALTER TABLE \"LearnedStrategies\" ADD COLUMN \"{column}\" {definition};", ct);
        }
#pragma warning restore EF1002
        if (upgradingGroups && await db.Draws.AnyAsync(ct))
            await db.Database.ExecuteSqlRawAsync("""
                INSERT OR IGNORE INTO "LearningStateEntries" ("Key", "Value") VALUES ('derived.staleFrom', '1');
                INSERT OR REPLACE INTO "LearningStateEntries" ("Key", "Value")
                    VALUES ('ledger.lastError', 'Group evaluation upgraded; recalculate to rebuild derived state. Legacy audit records are retained, not prospective evidence.');
                """, ct);
        await db.Database.ExecuteSqlRawAsync("""
        CREATE TABLE IF NOT EXISTS "ShadowRoundEvaluations" (
            "Id" INTEGER NOT NULL PRIMARY KEY AUTOINCREMENT,
            "ShadowPredictionId" INTEGER NOT NULL REFERENCES "ShadowPredictions" ("Id"),
            "DrawId" INTEGER NOT NULL,
            "Round" INTEGER NULL,
            "Matches" INTEGER NOT NULL,
            "ScoreZ" REAL NOT NULL,
            "Reward" REAL NOT NULL
        );
        CREATE UNIQUE INDEX IF NOT EXISTS "IX_ShadowRoundEvaluations_ShadowPredictionId_DrawId"
            ON "ShadowRoundEvaluations" ("ShadowPredictionId", "DrawId");
        """, ct);
#pragma warning disable EF1002
        foreach (var (table, column, definition) in new[]
        {
            ("Draws", "Round", "INTEGER NULL"),
            ("Draws", "ExpectedRounds", "INTEGER NULL"),
            ("Draws", "RecordedUtc", "TEXT NULL"),
            ("ShadowPredictions", "GroupComplete", "INTEGER NOT NULL DEFAULT 0"),
            ("ShadowPredictions", "GroupChance", "REAL NULL"),
            ("Predictions", "Invalid", "INTEGER NOT NULL DEFAULT 0"),
            ("LearnedStrategies", "Invalid", "INTEGER NOT NULL DEFAULT 0"),
        })
        {
            bool exists = (await db.Database.SqlQueryRaw<int>(
                $"SELECT COUNT(*) AS \"Value\" FROM pragma_table_info('{table}') WHERE name='{column}'")
                .ToListAsync(ct)).Single() > 0;
            if (!exists)
                await db.Database.ExecuteSqlRawAsync(
                    $"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {definition};", ct);
        }
#pragma warning restore EF1002
    }
}
