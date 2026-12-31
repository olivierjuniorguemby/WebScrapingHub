using Microsoft.Extensions.Configuration;
using System.Globalization;
using System.Text;
using System.Text.Json;
using WebScrapingHub.Services;

namespace WebScrapingHub;

internal class Program
{
    static async Task<int> Main(string[] args)
    {
        try
        {
            if (args.Contains("--self-test"))
            {
                SelfTests.Run();
                return 0;
            }

            var config = new ConfigurationBuilder()
                .SetBasePath(AppContext.BaseDirectory)
                .AddJsonFile("appsettings.json", optional: false)
                .AddEnvironmentVariables().Build();
            var options = config.GetSection("Eex").Get<EexOptions>()
                ?? throw new InvalidOperationException("Section Eex manquante.");
            var today = EexCalendar.ParisToday();
            int? year = null;
            var yearIndex = Array.IndexOf(args, "--reference-year");
            if (yearIndex >= 0)
                year = int.Parse(args[yearIndex + 1], CultureInfo.InvariantCulture);
            var calendar = new EexCalendar(options, today, year);
            bool recover = args.Contains("--recover-history");
            bool recoverRecent = args.Contains("--recover-recent");
            bool import = args.Contains("--import-json");
            var importIndex = Array.IndexOf(args, "--import-json");
            bool localOnly = args.Contains("--local-only");
            bool publish = !localOnly && config.GetValue("GitHub:Enabled", true);
            var jsonPath = config["Output:JsonPath"] ?? throw new InvalidOperationException("Output:JsonPath manquant.");
            var csvPath = config["Output:CsvPath"];
            var reportPath = config["Output:CoveragePath"] ?? "output/eex_coverage.json";
            Console.WriteLine("=================================");
            Console.WriteLine("WattValue EEX Scraper - historique cumulatif");
            Console.WriteLine($"Paris : {today:yyyy-MM-dd} | référence {calendar.Year}");
            Console.WriteLine($"Période : {calendar.Start:yyyy-MM-dd} - {calendar.End:yyyy-MM-dd}");
            Console.WriteLine("Contrats : " + string.Join(", ", calendar.Deliveries));
            Console.WriteLine("=================================");

            if (recover && !publish) throw new InvalidOperationException("Le rattrapage GitHub nécessite GitHub actif et le jeton.");
            if (!recover && !recoverRecent && !import && year is null && !calendar.IsBusinessDay(today))
            {
                Console.WriteLine("Jour non ouvré selon le calendrier métier : archive inchangée.");
                return 0;
            }
            if (!recover && !recoverRecent && !import && calendar.LastExpectedDay() < calendar.Start)
            {
                Console.WriteLine("Aucune séance de l'année terminée : archive inchangée.");
                return 0;
            }

            using var github = publish ? new GitHubArchive(config) : null;
            var archive = new PriceArchive();
            GitHubArchive.Snapshot? original = null;
            if (github is not null)
            {
                // Refuser de créer/remplacer à l'aveugle si la lecture échoue.
                original = await github.ReadAsync();
                archive.Merge(PriceArchive.Parse(original.Json));
                Console.WriteLine($"Archive GitHub existante : {archive.Count} cotations.");
            }
            if (File.Exists(jsonPath))
                archive.Merge(PriceArchive.Parse(await File.ReadAllTextAsync(jsonPath)));

            // Rapport de l'état initial, conservé même si l'extraction échoue.
            WriteAtomic(reportPath, JsonSerializer.Serialize(archive.Coverage(options, calendar), PriceArchive.JsonOptions));
            if (recover)
            {
                await github!.RecoverAsync(archive, options, today, original!.Sha,
                    config.GetValue("GitHub:MaxHistoryCommits", 500));
            }
            if (import)
            {
                var imported = PriceArchive.Parse(await File.ReadAllTextAsync(args[importIndex + 1]));
                int count = archive.Merge(imported.Where(r => PriceArchive.IsRecoverable(r, options, today)));
                Console.WriteLine($"Import de fichier autorisé : {count} cotations ajoutées.");
            }
            if ((!recover && !import) || recoverRecent)
            {
                var scraped = new EexScraper().FetchPrices(options, calendar, recoverRecent, archive.Rows());
                int added = archive.Merge(scraped);
                Console.WriteLine($"EEX : {scraped.Count} cotations extraites, {added} nouvelles dans l'archive.");
                // Option à activer après validation du mode calendrier en production.
                // Une erreur de rattrapage ne bloque pas la publication quotidienne validée.
                if (!recoverRecent && options.AutoRecoverRecentGaps && added > 0 && archive.HasRecentGaps(options, calendar))
                {
                    try
                    {
                        var extra = new EexScraper().FetchPrices(options, calendar, true, archive.Rows());
                        Console.WriteLine($"Rattrapage automatique : {archive.Merge(extra)} cotations ajoutées.");
                    }
                    catch (Exception ex)
                    {
                        Console.Error.WriteLine("⚠️ Rattrapage calendrier non validé, extraction quotidienne conservée : " + ex.Message);
                    }
                }
            }

            if (archive.Count == 0)
                throw new InvalidOperationException("Archive vide : aucune publication.");
            var json = archive.ToJson();
            WriteAtomic(reportPath, JsonSerializer.Serialize(archive.Coverage(options, calendar), PriceArchive.JsonOptions));
            // Si le dépôt a changé depuis la lecture, le SHA protège contre
            // un écrasement concurrent ; le workflow échoue et peut réessayer.
            if (github is not null) await github.PublishAsync(json, original!);
            else Console.WriteLine("Mode local : aucun envoi GitHub.");
            WriteAtomic(jsonPath, json);
            if (!string.IsNullOrWhiteSpace(csvPath))
            {
                var csv = new StringBuilder("market;date;area;product;delivery;price\n");
                foreach (var row in archive.Rows())
                    csv.AppendLine(FormattableString.Invariant(
                        $"{row.Market};{row.Date:yyyy-MM-dd};{row.Area};{row.Product};{row.Delivery};{row.Price}"));
                WriteAtomic(csvPath, csv.ToString());
            }
            Console.WriteLine($"✅ {archive.Count} cotations conservées. Rapport des absences : {reportPath}.");
            Console.WriteLine("FIN OK");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("❌ ÉCHEC : " + ex);
            return 1;
        }
    }

    private static void WriteAtomic(string path, string content)
    {
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, content, new UTF8Encoding(false));
            File.Move(temporary, path, overwrite: true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
