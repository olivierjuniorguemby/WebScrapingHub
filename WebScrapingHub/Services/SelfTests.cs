using System.Text.Json;

namespace WebScrapingHub.Services;

public static class SelfTests
{
    private static void Check(bool success, string label)
    {
        if (!success) throw new InvalidOperationException("Test échoué : " + label);
        Console.WriteLine("OK - " + label);
    }

    public static void Run()
    {
        var config = new EexOptions
        {
            NumberOfYears = 4,
            Power = new() { Areas = new[] { "FR" }, Products = new[] { "Base", "Peak" } },
            Gas = new() { Areas = new[] { "PEG" } }
        };
        var dec = new EexCalendar(config, new DateOnly(2026, 12, 31));
        var jan = new EexCalendar(config, new DateOnly(2027, 1, 1));
        Check(dec.Deliveries.SequenceEqual(new[] { "202701", "202801", "202901", "203001" }), "31/12/2026 => CAL27-30");
        Check(jan.Deliveries.SequenceEqual(new[] { "202801", "202901", "203001", "203101" }), "01/01/2027 => CAL28-31");
        Check(!jan.IsBusinessDay(new(2027, 1, 1)) && !jan.IsBusinessDay(new(2027, 1, 2)), "Jour de l'an et samedi exclus");
        Check(!jan.IsBusinessDay(new(2027, 3, 29)) && !jan.IsBusinessDay(new(2027, 5, 6))
            && !jan.IsBusinessDay(new(2027, 5, 17)), "Fériés mobiles 2027");
        Check(jan.LastExpectedDay() < jan.Start, "Aucune séance 2027 terminée le 1er janvier");
        Check(dec.IsInScope(new(2026, 11, 6), "202701") && !dec.IsInScope(new(2026, 11, 7), "202701")
            && !dec.IsInScope(new(2026, 11, 11), "202701")
            && !dec.IsInScope(new(2026, 11, 6), "203101"), "Filtre date et échéance exacts");
        Check(EexScraper.BuildQueries(config, dec).Count == 12, "8 séries électriques et 4 séries gaz");
        var archive = new PriceArchive();
        var old = new EexPriceRow(new(2026, 11, 6), "power", "FR", "Base", "202701", 0m);
        var gas = new EexPriceRow(new(2026, 11, 6), "gas", "PEG", null, "202701", -1.5m);
        Check(archive.Merge(new[] { old, gas }) == 2, "Zéro et prix négatifs acceptés");
        Check(archive.Merge(new[] { old with { Price = 55m }, gas with { Product = "Physical" } }) == 0
            && archive.Count == 2 && archive.Rows().Single(x => x.Market == "power").Price == 0m,
            "Doublons neutralisés et historique inchangé");
        var roundTrip = PriceArchive.Parse(archive.ToJson());
        Check(roundTrip.Count == 2 && roundTrip.Contains(old) && roundTrip.Contains(gas), "JSON rétrocompatible");
        Check(PriceArchive.IsRecoverable(old, config, jan.Today), "Anciennes cotations récupérables après changement d'année");
        Check(!PriceArchive.IsRecoverable(old with { Delivery = "203101" }, config, jan.Today), "Contrat hors périmètre refusé au rattrapage");
        var json = JsonSerializer.Serialize(archive.Coverage(config, dec), PriceArchive.JsonOptions);
        using var doc = JsonDocument.Parse(json);
        Check(doc.RootElement.GetProperty("missingCount").GetInt32() > 0, "Les lacunes sont signalées sans prix inventé");
        Console.WriteLine("Tous les tests C# sont passés.");
    }
}
