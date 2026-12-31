using System.Globalization;

namespace WebScrapingHub.Services;

// Calendrier métier WattValue : jours fériés nationaux de France métropolitaine,
// samedi/dimanche et fermetures complémentaires configurées.
// Le calendrier d'ouverture EEX peut différer.
public sealed class EexCalendar
{
    private readonly EexOptions options;
    private readonly HashSet<DateOnly> extraClosures;
    public DateOnly Today { get; }
    public int Year { get; }
    public DateOnly Start => new(Year, 1, 1);
    public DateOnly End => new(Year, 12, 31);
    public DateOnly AvailableThrough => Today < End ? Today : End;
    public string[] Deliveries => Enumerable.Range(Year + 1, options.NumberOfYears)
        .Select(y => y.ToString("0000", CultureInfo.InvariantCulture) + "01").ToArray();

    public EexCalendar(EexOptions options, DateOnly today, int? referenceYear = null)
    {
        this.options = options;
        Today = today;
        Year = referenceYear ?? today.Year;
        if (Year < 2000 || Year > today.Year || options.NumberOfYears != 4)
            throw new InvalidOperationException("Année de référence invalide ou NumberOfYears différent de 4.");
        if (options.MaxMissingBusinessDays < 0 || options.MaxMissingBusinessDays > 10)
            throw new InvalidOperationException("MaxMissingBusinessDays doit être compris entre 0 et 10.");
        extraClosures = (options.AdditionalClosedDates ?? Array.Empty<string>())
            .Select(s => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture)).ToHashSet();
    }

    public static DateOnly ParisToday() => DateOnly.FromDateTime(
        TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow,
            TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris")).DateTime);

    public bool IsBusinessDay(DateOnly date)
    {
        if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday || extraClosures.Contains(date))
            return false;
        return !options.ExcludeFrenchPublicHolidays || !FrenchHolidays(date.Year).Contains(date);
    }

    public bool IsInScope(DateOnly date, string delivery) =>
        date >= Start && date <= AvailableThrough && IsBusinessDay(date) && Deliveries.Contains(delivery);

    // Les cotations du jour sont acceptées si publiées, mais ne sont pas
    // déclarées en retard avant le jour suivant.
    public DateOnly LastExpectedDay()
    {
        var date = Today <= End ? Today.AddDays(-1) : End;
        while (date >= Start && !IsBusinessDay(date)) date = date.AddDays(-1);
        return date;
    }

    public DateOnly MinimumFreshDate()
    {
        var date = LastExpectedDay();
        for (int i = 0; i < options.MaxMissingBusinessDays && date >= Start; i++)
        {
            do { date = date.AddDays(-1); } while (date >= Start && !IsBusinessDay(date));
        }
        return date;
    }

    public IEnumerable<DateOnly> ExpectedDays()
    {
        for (var date = Start; date <= LastExpectedDay(); date = date.AddDays(1))
            if (IsBusinessDay(date)) yield return date;
    }

    public static HashSet<DateOnly> FrenchHolidays(int y)
    {
        // Algorithme grégorien de Meeus/Jones/Butcher (Pâques).
        int a = y % 19, b = y / 100, c = y % 100;
        int d = b / 4, e = b % 4, f = (b + 8) / 25, g = (b - f + 1) / 3;
        int h = (19 * a + b - d - g + 15) % 30, i = c / 4, k = c % 4;
        int l = (32 + 2 * e + 2 * i - h - k) % 7;
        int m = (a + 11 * h + 22 * l) / 451;
        int n = h + l - 7 * m + 114;
        var easter = new DateOnly(y, n / 31, n % 31 + 1);
        return new()
        {
            new(y, 1, 1), easter.AddDays(1), new(y, 5, 1), new(y, 5, 8),
            easter.AddDays(39), easter.AddDays(50), new(y, 7, 14),
            new(y, 8, 15), new(y, 11, 1), new(y, 11, 11), new(y, 12, 25)
        };
    }
}
