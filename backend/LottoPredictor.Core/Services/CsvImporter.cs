using System.Globalization;
using LottoPredictor.Core.Models;

namespace LottoPredictor.Core.Services;

public interface ICsvImporter
{
    /// <summary>Parses the historical CSV and returns draws in chronological order with
    /// Sequence assigned (oldest = 1).</summary>
    List<Draw> Parse(TextReader reader);
}

public interface IEuroMillionsCsvImporter
{
    List<Draw> Parse(TextReader reader);
}

/// <summary>Parses the supplied numbers.csv.
///
/// Notes discovered by inspecting the file:
/// - Headers and values carry leading/trailing padding spaces; everything is trimmed.
/// - Rows are ordered newest-first.
/// - Draw numbers 3179+ appear TWICE with different number sets, machines and ball sets.
///   Both rows are retained as rounds of a group. Independence is an odds assumption, not
///   something established by the file format.
///   Nothing is discarded. File position is not evidence of round order.
/// </summary>
public class CsvImporter : ICsvImporter
{
    public List<Draw> Parse(TextReader reader)
    {
        string? headerLine = reader.ReadLine()
            ?? throw new InvalidDataException("CSV file is empty.");
        var headers = headerLine.Split(',').Select(h => h.Trim().TrimEnd('.')).ToArray();
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < headers.Length; i++) index[headers[i]] = i;

        foreach (var required in new[] { "No", "DD", "MMM", "YYYY", "N1", "N2", "N3", "N4", "N5", "N6" })
            if (!index.ContainsKey(required))
                throw new InvalidDataException($"CSV is missing required column '{required}'.");

        var rows = new List<(Draw Draw, int FileIndex)>();
        string? line;
        int fileIndex = 0;
        while ((line = reader.ReadLine()) != null)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var fields = line.Split(',');
            if (fields.Length < headers.Length)
                throw new InvalidDataException($"CSV row {fileIndex + 2} has {fields.Length} fields, expected {headers.Length}.");

            string Get(string col) => fields[index[col]].Trim();
            int GetInt(string col) => int.Parse(Get(col), CultureInfo.InvariantCulture);

            var date = DateOnly.ParseExact(
                $"{GetInt("DD")} {Get("MMM")} {GetInt("YYYY")}", "d MMM yyyy", CultureInfo.InvariantCulture);

            var numbers = new[] { GetInt("N1"), GetInt("N2"), GetInt("N3"), GetInt("N4"), GetInt("N5"), GetInt("N6") };
            if (numbers.Distinct().Count() != 6)
                throw new InvalidDataException($"CSV row {fileIndex + 2} contains duplicate numbers.");

            var draw = new Draw
            {
                DrawNumber = GetInt("No"),
                Date = date,
                Bonus = index.ContainsKey("BN") ? GetInt("BN") : null,
                Jackpot = index.ContainsKey("Jackpot") ? long.Parse(Get("Jackpot"), CultureInfo.InvariantCulture) : 0,
                Wins = index.ContainsKey("Wins") ? GetInt("Wins") : 0,
                Machine = index.TryGetValue("Machine", out var mi) ? fields[mi].Trim() : "",
                BallSet = index.TryGetValue("Set", out var si) ? fields[si].Trim() : "",
                Source = "csv",
                Round = index.ContainsKey("Round") ? GetInt("Round") : null,
                ExpectedRounds = index.ContainsKey("ExpectedRounds") ? GetInt("ExpectedRounds") : null,
            };
            draw.SetNumbers(numbers);
            rows.Add((draw, fileIndex));
            fileIndex++;
        }

        foreach (var group in rows.GroupBy(r => (r.Draw.DrawNumber, r.Draw.Date)))
        {
            var rounds = group.Select(r => r.Draw).ToList();
            int expected = rounds.Max(r => r.ExpectedRounds ?? rounds.Count);
            if (expected is < 1 or > 2 || rounds.Count > expected ||
                rounds.Select(r => r.Date).Distinct().Count() != 1 ||
                rounds.Any(r => r.Round is < 1 || r.Round > expected) ||
                rounds.Where(r => r.Round.HasValue).Select(r => r.Round).Distinct().Count() !=
                    rounds.Count(r => r.Round.HasValue))
                throw new InvalidDataException($"Invalid round identities for draw {group.Key}.");
            foreach (var draw in rounds) draw.ExpectedRounds = expected;
        }

        // Stable storage order only; unknown identities remain null.
        var ordered = rows
            .OrderBy(r => r.Draw.Date)
            .ThenBy(r => r.Draw.DrawNumber)
            .ThenBy(r => r.Draw.Round)
            .ThenBy(r => string.Join(",", r.Draw.Numbers()))
            .Select(r => r.Draw)
            .ToList();
        for (int i = 0; i < ordered.Count; i++) ordered[i].Sequence = i + 1;
        return ordered;
    }
}

public class EuroMillionsCsvImporter : IEuroMillionsCsvImporter
{
    public List<Draw> Parse(TextReader reader)
    {
        string? headerLine = reader.ReadLine()
            ?? throw new InvalidDataException("CSV file is empty.");
        var headers = headerLine.Split(',').Select(header => header.Trim()).ToArray();
        var index = headers
            .Select((header, position) => (header, position))
            .ToDictionary(item => item.header, item => item.position, StringComparer.OrdinalIgnoreCase);

        string Column(params string[] names) => names.FirstOrDefault(index.ContainsKey)
            ?? throw new InvalidDataException($"CSV is missing required column '{names[0]}'.");

        var dateColumn = Column("draw_date", "Draw Date");
        var mainNumberColumns = new[]
        {
            Column("N1", "Main Number 1"),
            Column("N2", "Main Number 2"),
            Column("N3", "Main Number 3"),
            Column("N4", "Main Number 4"),
            Column("N5", "Main Number 5"),
        };
        var luckyStarColumns = new[]
        {
            Column("lucky_star_1", "Lucky Star 1"),
            Column("lucky_star_2", "Lucky Star 2"),
        };
        index.TryGetValue("draw_id", out var drawIdIndex);
        bool hasDrawId = index.ContainsKey("draw_id");

        var draws = new List<Draw>();
        string? line;
        int rowNumber = 1;
        while ((line = reader.ReadLine()) != null)
        {
            rowNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var fields = line.Split(',');
            if (fields.Length < headers.Length)
                throw new InvalidDataException($"CSV row {rowNumber} has {fields.Length} fields, expected {headers.Length}.");

            string Get(string column) => fields[index[column]].Trim();
            int GetInt(string column) => int.Parse(Get(column), CultureInfo.InvariantCulture);

            var numbers = mainNumberColumns.Select(GetInt).ToArray();
            var stars = luckyStarColumns.Select(GetInt).ToArray();
            if (numbers.Distinct().Count() != numbers.Length)
                throw new InvalidDataException($"CSV row {rowNumber} contains duplicate main numbers.");
            if (stars.Distinct().Count() != stars.Length)
                throw new InvalidDataException($"CSV row {rowNumber} contains duplicate Lucky Stars.");

            var draw = new Draw
            {
                DrawNumber = hasDrawId ? int.Parse(fields[drawIdIndex].Trim(), CultureInfo.InvariantCulture) : 0,
                Date = DateOnly.ParseExact(Get(dateColumn), "dd/MM/yyyy", CultureInfo.InvariantCulture),
                Bonus = stars.Min(),
                Bonus2 = stars.Max(),
                Machine = "EuroMillions",
                Source = "csv",
            };
            draw.SetNumbers(numbers);
            draws.Add(draw);
        }

        var ordered = draws.OrderBy(draw => draw.Date).ThenBy(draw => draw.DrawNumber).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].Sequence = i + 1;
            if (!hasDrawId) ordered[i].DrawNumber = i + 1;
        }
        return ordered;
    }
}

public interface ISetForLifeCsvImporter
{
    List<Draw> Parse(TextReader reader);
}

/// <summary>Parses the set_for_life.csv export: one round per draw event, five main numbers
/// (1-47) plus a single Life Ball (1-10) stored in Draw.Bonus.</summary>
public class SetForLifeCsvImporter : ISetForLifeCsvImporter
{
    public List<Draw> Parse(TextReader reader)
    {
        string? headerLine = reader.ReadLine()
            ?? throw new InvalidDataException("CSV file is empty.");
        var headers = headerLine.TrimStart('\uFEFF').Split(',').Select(header => header.Trim()).ToArray();
        var index = headers
            .Select((header, position) => (header, position))
            .ToDictionary(item => item.header, item => item.position, StringComparer.OrdinalIgnoreCase);

        string Column(params string[] names) => names.FirstOrDefault(index.ContainsKey)
            ?? throw new InvalidDataException($"CSV is missing required column '{names[0]}'.");

        var dateColumn = Column("Draw Date", "draw_date");
        var mainNumberColumns = Enumerable.Range(1, 5)
            .Select(n => Column($"Main Number {n}"))
            .ToArray();
        var lifeBallColumn = Column("Life Ball", "life_ball");

        var draws = new List<Draw>();
        string? line;
        int rowNumber = 1;
        while ((line = reader.ReadLine()) != null)
        {
            rowNumber++;
            if (string.IsNullOrWhiteSpace(line)) continue;

            var fields = line.Split(',');
            if (fields.Length < headers.Length)
                throw new InvalidDataException($"CSV row {rowNumber} has {fields.Length} fields, expected {headers.Length}.");

            string Get(string column) => fields[index[column]].Trim();
            int GetInt(string column) => int.Parse(Get(column), CultureInfo.InvariantCulture);

            var numbers = mainNumberColumns.Select(GetInt).ToArray();
            if (numbers.Distinct().Count() != numbers.Length)
                throw new InvalidDataException($"CSV row {rowNumber} contains duplicate main numbers.");

            var draw = new Draw
            {
                DrawNumber = rowNumber - 1,
                Date = DateOnly.ParseExact(Get(dateColumn), "yyyy-MM-dd", CultureInfo.InvariantCulture),
                Bonus = GetInt(lifeBallColumn),
                Machine = "Set For Life",
                Source = "csv",
            };
            draw.SetNumbers(numbers);
            draws.Add(draw);
        }

        var ordered = draws.OrderBy(draw => draw.Date).ThenBy(draw => draw.DrawNumber).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            ordered[i].Sequence = i + 1;
            ordered[i].DrawNumber = i + 1;
        }
        return ordered;
    }
}
