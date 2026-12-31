using System.Globalization;
using System.Text.Json;

namespace WebScrapingHub.Services;

public sealed class PriceArchive
{
    private readonly Dictionary<(DateOnly Date, string Market, string Area, string? Product, string Delivery), EexPriceRow> data = new();
    public int Count => data.Count;
    public int Conflicts { get; private set; }
    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true
    };

    private static (DateOnly, string, string, string?, string) Key(EexPriceRow r) =>
        (r.Date, r.Market, r.Area, r.Market == "gas" ? null : r.Product, r.Delivery);

    // Priorité : archive existante, puis nouvelles cotations, puis anciennes
    // versions GitHub (récentes d'abord). Ne remplace jamais un prix existant.
    public int Merge(IEnumerable<EexPriceRow> rows)
    {
        int added = 0;
        foreach (var row in rows)
        {
            var normalized = row.Market == "gas" ? row with { Product = null } : row;
            if (data.TryAdd(Key(normalized), normalized)) added++;
            else if (data[Key(normalized)].Price != normalized.Price)
            {
                Conflicts++;
                if (Conflicts <= 20)
                    Console.WriteLine($"⚠️ Prix différent conservé : {normalized.Date:yyyy-MM-dd} " +
                        $"{normalized.Market}/{normalized.Area}/{normalized.Product}/{normalized.Delivery} " +
                        $"(ancien={data[Key(normalized)].Price}, reçu={normalized.Price}).");
            }
        }
        return added;
    }

    public List<EexPriceRow> Rows() => data.Values
        .OrderBy(x => x.Market, StringComparer.Ordinal)
        .ThenBy(x => x.Area, StringComparer.Ordinal)
        .ThenBy(x => x.Delivery, StringComparer.Ordinal)
        .ThenBy(x => x.Product, StringComparer.Ordinal)
        .ThenBy(x => x.Date).ToList();

    public string ToJson() => JsonSerializer.Serialize(Rows(), JsonOptions);

    public static List<EexPriceRow> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json.TrimStart('\uFEFF'));
        if (doc.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Le fichier de cotations doit être un tableau JSON.");
        var rows = new List<EexPriceRow>();
        foreach (var x in doc.RootElement.EnumerateArray())
        {
            string area = x.GetProperty("area").GetString() ?? "";
            string? product = x.TryGetProperty("product", out var p) ? p.GetString() : null;
            string market = x.TryGetProperty("market", out var m) && m.ValueKind == JsonValueKind.String
                ? m.GetString()! : area == "PEG" ? "gas" : area == "FR" ? "power" : "";
            string delivery = x.GetProperty("delivery").GetString() ?? "";
            if (!DateOnly.TryParseExact(x.GetProperty("date").GetString(), "yyyy-MM-dd",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ||
                delivery.Length != 6 || !delivery.All(char.IsAsciiDigit) || !delivery.EndsWith("01") ||
                !int.TryParse(delivery[..4], out int contractYear) || contractYear < 2000 ||
                !((market == "power" && area == "FR" && product is "Base" or "Peak") ||
                  (market == "gas" && area == "PEG" && (product is null or "" or "Physical"))) ||
                !x.GetProperty("price").TryGetDecimal(out var price))
                throw new InvalidDataException($"Ligne JSON non reconnue (index {rows.Count}). Publication annulée.");
            rows.Add(new(date, market, area, market == "gas" ? null : product, delivery, price));
        }
        return rows;
    }

    public static bool IsRecoverable(EexPriceRow row, EexOptions config, DateOnly today)
    {
        if (row.Date > today || row.Date.Year < 2000) return false;
        // Corrélation exacte avec l'année de la cotation, pas l'année d'exécution.
        var calendar = new EexCalendar(config, today, row.Date.Year);
        return calendar.IsInScope(row.Date, row.Delivery) &&
            EexScraper.BuildQueries(config, calendar).Any(q => EexScraper.Matches(row, q));
    }

    public bool HasRecentGaps(EexOptions config, EexCalendar calendar)
    {
        var queries = EexScraper.BuildQueries(config, calendar);
        return calendar.ExpectedDays().Where(date => date >= calendar.Today.AddDays(-44))
            .Any(date => queries.Any(q => !data.ContainsKey((date, q.Market, q.Area,
                q.Market == "gas" ? null : q.Product, q.Delivery))));
    }

    public object Coverage(EexOptions config, EexCalendar calendar)
    {
        var queries = EexScraper.BuildQueries(config, calendar);
        var missing = (from date in calendar.ExpectedDays()
                       from q in queries
                       where !data.ContainsKey((date, q.Market, q.Area,
                           q.Market == "gas" ? null : q.Product, q.Delivery))
                       select new { date, q.Market, q.Area, q.Product, q.Delivery }).ToList();
        return new
        {
            referenceYear = calendar.Year,
            from = calendar.Start,
            to = calendar.End,
            lastExpectedDate = calendar.LastExpectedDay() >= calendar.Start
                ? calendar.LastExpectedDay().ToString("yyyy-MM-dd") : null,
            deliveries = calendar.Deliveries,
            archiveRows = Count,
            conflicts = Conflicts,
            missingCount = missing.Count,
            missing,
            note = "Absences à vérifier auprès d'EEX. Aucune valeur n'est inventée."
        };
    }
}
