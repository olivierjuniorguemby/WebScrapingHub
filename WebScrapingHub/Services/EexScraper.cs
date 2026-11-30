using OpenQA.Selenium;
using OpenQA.Selenium.Chrome;
using OpenQA.Selenium.Support.UI;
using SeleniumExtras.WaitHelpers;
using System.Globalization;

namespace WebScrapingHub.Services
{
    public sealed class EexScraper
    {
        // Réessaie une extraction complète lorsque les cotations attendues manquent.
        // Aucune donnée incomplète n'est renvoyée à Program.cs pour publication.
        public IReadOnlyList<EexPriceRow> FetchPrices(EexOptions config)
        {
            const int maxAttempts = 2;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    Console.WriteLine($"🔄 Extraction EEX : tentative {attempt}/{maxAttempts}");
                    var rows = FetchPricesOnce(config);
                    ValidateFreshness(rows, config);
                    return rows;
                }
                catch (Exception ex) when (attempt < maxAttempts)
                {
                    Console.WriteLine($"⚠️ Tentative {attempt} non validée : {ex.Message}");
                    Thread.Sleep(TimeSpan.FromSeconds(15));
                }
            }
            throw new InvalidOperationException("Extraction EEX impossible après les tentatives autorisées.");
        }

        private IReadOnlyList<EexPriceRow> FetchPricesOnce(EexOptions config)
        {
            if (string.IsNullOrWhiteSpace(config.Url))
                throw new InvalidOperationException("Eex:Url est obligatoire.");

            var groups = BuildGroups(config);

            if (groups.Count == 0)
                throw new InvalidOperationException("Aucune requête EEX à exécuter.");

            var chromeOptions = new ChromeOptions();

            if (config.Headless)
                chromeOptions.AddArgument("--headless=new");

            chromeOptions.AddArgument("--no-sandbox");
            chromeOptions.AddArgument("--disable-dev-shm-usage");
            chromeOptions.AddArgument("--window-size=1920,1080");
            chromeOptions.AddArgument("--lang=en-US");
            chromeOptions.AddArgument("--disable-blink-features=AutomationControlled");

            using var driver = CreateDriver(config, chromeOptions);
            var wait = new WebDriverWait(driver, TimeSpan.FromSeconds(60));
            wait.IgnoreExceptionTypes(typeof(StaleElementReferenceException));

            Console.WriteLine("🌐 Ouverture du site EEX...");
            driver.Navigate().GoToUrl(config.Url);

            Thread.Sleep(8000);
            AcceptCookies(driver);

            var results = new List<EexPriceRow>();

            foreach (var group in groups)
            {
                ConfigureGroup(driver, wait, group);
                var deliveries = wait.Until(d =>
                {
                    var values = new SelectElement(d.FindElement(By.Id("tableGraph_deliverySelect")))
                        .Options.Where(o => o.Enabled)
                        .Select(o => o.GetAttribute("value") ?? "")
                        .Where(v => v.Length == 6 && v.All(char.IsDigit) && v.EndsWith("01"))
                        .Distinct().OrderBy(v => v).ToList();
                    return values.Count > 0 ? values : null;
                });
                Console.WriteLine("📋 Deliveries : " + string.Join(", ", deliveries));
                int valid = 0;
                foreach (var delivery in deliveries)
                {
                if (valid >= config.NumberOfYears) break;
                var query = group with { Delivery = delivery };
                ConfigureGroup(driver, wait, group);
                Console.WriteLine($"🔽 {query.Market}/{query.Area}/{query.Product}/{delivery}");

                // DELIVERY
                SelectIfProvided(wait, "tableGraph_deliverySelect", query.Delivery);

                ObserveTicker(driver);
                ClickElement(driver, wait, By.Id("tableGraph_submitBtn"), "GO / lancer la recherche");
                var ticker = wait.Until(d =>
                {
                    if (!Equals(((IJavaScriptExecutor)d).ExecuteScript("return window.eexPriceUpdated === true;"), true)) return null;
                    var el = d.FindElement(By.Id("tableGraph_tickerValue"));
                    return el.Displayed && !string.IsNullOrWhiteSpace(el.Text) ? el.Text.Trim() : null;
                });
                ((IJavaScriptExecutor)driver).ExecuteScript("window.eexPriceObserver?.disconnect();");
                if (new[] { "-", "--", "—", "n/a", "nan", "- eur/mwh" }.Contains(ticker.ToLowerInvariant()))
                {
                    Console.WriteLine($"⚠️ Aucun prix pour {delivery}, passage au suivant.");
                    driver.Navigate().Refresh();
                    continue;
                }
                if (!System.Text.RegularExpressions.Regex.IsMatch(ticker, @"^-?\d+(?:[.,]\d+)?\s*EUR/MWh$", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
                    throw new InvalidOperationException("Format ticker inattendu : " + ticker);
                Thread.Sleep(1500);

                ActivateTableMode(driver, wait);
                Thread.Sleep(3000);

                wait.Until(ExpectedConditions.PresenceOfAllElementsLocatedBy(
                    By.XPath("//table[@id='tableGraph_dataTable']/tbody/tr")));

                Thread.Sleep(1500);

                var tableRows = driver.FindElements(
                    By.XPath("//table[@id='tableGraph_dataTable']/tbody/tr"));

                int beforeCount = results.Count;
                foreach (var row in tableRows)
                {
                    var cols = row.FindElements(By.TagName("td"));
                    if (cols.Count != 4)
                        continue;

                    if (!TryParseDate(cols[0].Text.Trim(), out var dt))
                        continue;

                    var priceText = cols[3].Text.Trim()
                        .Replace(" ", "")
                        .Replace(",", ".");

                    if (!decimal.TryParse(priceText,
                        NumberStyles.Any,
                        CultureInfo.InvariantCulture,
                        out var price))
                        continue;

                    results.Add(new EexPriceRow(
                        DateOnly.FromDateTime(dt),
                        query.Market,
                        query.Area,
                        query.Product,
                        query.Delivery,
                        price));
                }

                int added = results.Count - beforeCount;
                var extractedDates = results.Skip(beforeCount).Select(r => r.Date).ToList();
                Console.WriteLine($"📊 {query.Market}/{query.Area}/{query.Product}/{query.Delivery}: {added} cotation(s)" +
                    (extractedDates.Count > 0 ? $" | du {extractedDates.Min():yyyy-MM-dd} au {extractedDates.Max():yyyy-MM-dd}" : ""));
                if (added == 0)
                    throw new InvalidOperationException($"Aucune cotation exploitable pour {query.Market}/{query.Area}/{query.Product}/{query.Delivery}. Publication annulée.");

                valid++;
                driver.Navigate().Refresh();
                Thread.Sleep(5000);
                AcceptCookies(driver);
                }
                if (valid != config.NumberOfYears)
                    throw new InvalidOperationException($"Seulement {valid}/{config.NumberOfYears} années pour {group.Market}/{group.Area}/{group.Product}.");
            }

            driver.Quit();

            return results
                .GroupBy(x => new { x.Date, x.Market, x.Area, x.Product, x.Delivery })
                .Select(g => g.First())
                .OrderBy(x => x.Market)
                .ThenBy(x => x.Area)
                .ThenBy(x => x.Delivery)
                .ThenBy(x => x.Date)
                .ToList();
        }

        // Politique de fraîcheur : dernier jour ouvré précédent en France,
        // sans présumer des jours fériés ou de l'heure réelle de publication EEX.
        // Un délai supplémentaire est paramétrable via Eex:MaxMissingBusinessDays.
        private static void ValidateFreshness(IReadOnlyList<EexPriceRow> rows, EexOptions config)
        {
            var paris = TimeZoneInfo.FindSystemTimeZoneById("Europe/Paris");
            var nowParis = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, paris);
            var today = DateOnly.FromDateTime(nowParis.DateTime);

            // Avant midi à Paris, la dernière séance attendue reste celle d'avant-hier ouvré
            // pour éviter de déclarer en retard des cotations publiées plus tard.
            var expected = PreviousBusinessDay(today);
            if (nowParis.Hour < 12)
                expected = PreviousBusinessDay(expected);

            int tolerance = Math.Max(0, config.MaxMissingBusinessDays);
            for (int i = 0; i < tolerance; i++)
                expected = PreviousBusinessDay(expected);

            var missing = new List<string>();
            foreach (var query in rows.Select(r => new EexScrapeQuery(r.Market, r.Area, r.Product, r.Delivery)).Distinct())
            {
                var dates = rows.Where(r =>
                        r.Market == query.Market &&
                        r.Area == query.Area &&
                        r.Product == query.Product &&
                        r.Delivery == query.Delivery)
                    .Select(r => r.Date)
                    .ToList();

                if (dates.Count == 0 || dates.Max() < expected)
                {
                    var latest = dates.Count == 0 ? "aucune" : dates.Max().ToString("yyyy-MM-dd");
                    missing.Add($"{query.Market}/{query.Area}/{query.Product}/{query.Delivery}: dernière={latest}");
                }
            }

            Console.WriteLine($"📅 Contrôle fraîcheur EEX : référence minimale {expected:yyyy-MM-dd} (Paris : {nowParis:yyyy-MM-dd HH:mm})");
            if (missing.Count > 0)
            {
                throw new InvalidOperationException(
                    "Cotations potentiellement périmées : " + string.Join(" ; ", missing) +
                    ". Le JSON ne sera pas remplacé. Vérifier la publication EEX ou ajuster Eex:MaxMissingBusinessDays.");
            }

            Console.WriteLine("✅ Fraîcheur des cotations validée pour toutes les recherches.");
        }

        private static DateOnly PreviousBusinessDay(DateOnly date)
        {
            do { date = date.AddDays(-1); }
            while (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday);
            return date;
        }

        // ================= HELPERS =================

        private static ChromeDriver CreateDriver(EexOptions config, ChromeOptions chromeOptions)
        {
            if (!string.IsNullOrWhiteSpace(config.ChromeDriverPath)
                && Directory.Exists(config.ChromeDriverPath))
            {
                var service = ChromeDriverService.CreateDefaultService(config.ChromeDriverPath);
                service.HideCommandPromptWindow = true;
                return new ChromeDriver(service, chromeOptions);
            }

            return new ChromeDriver(chromeOptions);
        }

        private static List<EexScrapeQuery> BuildGroups(EexOptions config)
        {
            if (config.NumberOfYears < 1) throw new InvalidOperationException("NumberOfYears doit être positif.");
            var groups = new List<EexScrapeQuery>();
            if (config.Power.Enabled)
                foreach (var area in config.Power.Areas)
                    foreach (var product in config.Power.Products)
                        groups.Add(new("power", area, product, ""));
            if (config.Gas.Enabled)
                foreach (var area in config.Gas.Areas)
                    foreach (var product in config.Gas.Products.Length == 0 ? new string?[] { null } : config.Gas.Products)
                        groups.Add(new("gas", area, product, ""));
            return groups.Distinct().ToList();
        }

        private static void ConfigureGroup(IWebDriver driver, WebDriverWait wait, EexScrapeQuery group)
        {
            EnsurePageReady(driver, wait);
            SelectIfProvided(wait, "tableGraph_commoditySelect", group.Market == "gas" ? "NATGAS" : "POWER");
            SelectIfProvided(wait, "tableGraph_pricingSelect", "F");
            SelectIfProvided(wait, "tableGraph_areaSelect", group.Area);
            SelectIfProvided(wait, "tableGraph_productSelect", group.Market == "gas" ? group.Product ?? "Physical" : group.Product);
            SelectIfProvided(wait, "tableGraph_maturitySelect", "Year");
        }

        private static void ObserveTicker(IWebDriver driver)
        {
            ((IJavaScriptExecutor)driver).ExecuteScript(@"
                window.eexPriceObserver?.disconnect();
                window.eexPriceUpdated = false;
                const ticker = document.getElementById('tableGraph_tickerValue');
                if (!ticker) throw new Error('Ticker EEX introuvable');
                window.eexPriceObserver = new MutationObserver(() => { window.eexPriceUpdated = true; });
                window.eexPriceObserver.observe(ticker, {childList:true, characterData:true, subtree:true});
            ");
        }

        private static void EnsurePageReady(IWebDriver driver, WebDriverWait wait)
        {
            wait.Until(d =>
                ((IJavaScriptExecutor)d)
                    .ExecuteScript("return document.readyState")
                    ?.ToString() == "complete");

            AcceptCookies(driver);

            wait.Until(ExpectedConditions.ElementExists(By.Id("tableGraph_areaSelect")));
            wait.Until(ExpectedConditions.ElementExists(By.Id("tableGraph_deliverySelect")));
        }

        private static void SelectIfProvided(WebDriverWait wait, string id, string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return;

            var select = new SelectElement(
                wait.Until(d => {
                    var el = d.FindElement(By.Id(id));
                    return el.Displayed && el.Enabled && new SelectElement(el).Options.Any(o => o.Enabled && o.GetAttribute("value") == value) ? el : null;
                }));

            select.SelectByValue(value);
            Thread.Sleep(800);
        }

        private static void ClickElement(IWebDriver driver, WebDriverWait wait, By by, string label)
        {
            Console.WriteLine($"🖱️ Attente du bouton : {label} ({by})");
            try
            {
                // Certains contrôles EEX sont présents mais non cliquables pendant le chargement AJAX.
                var element = wait.Until(d =>
                {
                    var found = d.FindElements(by).FirstOrDefault();
                    return found != null && found.Displayed && found.Enabled ? found : null;
                });
                ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", element);
                Console.WriteLine($"✅ Clic effectué : {label}");
            }
            catch (WebDriverTimeoutException ex)
            {
                string diagnostic = "";
                try
                {
                    diagnostic = (string?)((IJavaScriptExecutor)driver).ExecuteScript(@"
                        var el = document.querySelector(arguments[0]);
                        return el ? ('present=true, disabled=' + el.disabled + ', visible=' + !!(el.offsetWidth || el.offsetHeight || el.getClientRects().length) + ', html=' + el.outerHTML.slice(0,350)) : 'element absent';
                    ", "#" + (by.ToString().StartsWith("By.Id: ") ? by.ToString().Substring(7) : "")) ?? "";
                }
                catch { diagnostic = "diagnostic DOM indisponible"; }
                Console.WriteLine($"❌ Timeout bouton {label} : {diagnostic}");
                throw new InvalidOperationException($"EEX : bouton '{label}' non cliquable après 60 secondes. {diagnostic}", ex);
            }
        }

        private static void ActivateTableMode(IWebDriver driver, WebDriverWait wait)
        {
            Console.WriteLine("📊 Activation du mode tableau...");
            // Le label EEX est volontairement masque (display:none).
            // Ne pas utiliser ElementToBeClickable sur ce label.
            var radio = wait.Until(d =>
                d.FindElements(By.CssSelector("#tableGraph_showTableRadioBtn input[type='radio']"))
                 .FirstOrDefault());

            ((IJavaScriptExecutor)driver).ExecuteScript(@"
                var radio = arguments[0];
                radio.click();
                if (!radio.checked) {
                    radio.checked = true;
                    radio.dispatchEvent(new Event('change', { bubbles: true }));
                }
            ", radio);

            Console.WriteLine("✅ Commande d'activation du tableau envoyee");
        }

        private static bool TryParseDate(string input, out DateTime dt)
        {
            return DateTime.TryParse(input, CultureInfo.InvariantCulture, DateTimeStyles.None, out dt)
                || DateTime.TryParse(input, CultureInfo.GetCultureInfo("fr-FR"), DateTimeStyles.None, out dt)
                || DateTime.TryParse(input, CultureInfo.GetCultureInfo("en-GB"), DateTimeStyles.None, out dt);
        }

        private static void AcceptCookies(IWebDriver driver)
        {
            try
            {
                var btn = driver.FindElements(By.XPath("//input[@value='I accept all cookies.']"));
                if (btn.Count > 0)
                {
                    ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", btn[0]);
                    Thread.Sleep(1500);
                }

                var modal = driver.FindElements(By.CssSelector("#popup button.close"));
                if (modal.Count > 0)
                {
                    ((IJavaScriptExecutor)driver).ExecuteScript("arguments[0].click();", modal[0]);
                    Thread.Sleep(1500);
                }
            }
            catch { }
        }
    }

    public sealed class EexOptions
    {
        public string Url { get; set; } = "";
        public bool Headless { get; set; } = true;
        // Nombre de séances ouvrées de tolérance en cas de publication retardée.
        public int MaxMissingBusinessDays { get; set; } = 0;
        public int NumberOfYears { get; set; } = 4;
        public string? ChromeDriverPath { get; set; }

        public EexMarketOptions Power { get; set; } = new();
        public EexMarketOptions Gas { get; set; } = new();
    }

    public sealed class EexMarketOptions
    {
        public bool Enabled { get; set; } = true;
        public string[] Areas { get; set; } = Array.Empty<string>();
        public string[] Products { get; set; } = Array.Empty<string>();
        public string[] Deliveries { get; set; } = Array.Empty<string>();
    }

    public sealed record EexScrapeQuery(
        string Market,
        string Area,
        string? Product,
        string Delivery
    );
    
}
