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
        public IReadOnlyList<EexPriceRow> FetchPrices(EexOptions config, EexCalendar calendar, bool recoverRecent = false, IReadOnlyList<EexPriceRow>? known = null)
        {
            int maxAttempts = recoverRecent ? 1 : 2;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                try
                {
                    Console.WriteLine($"🔄 Extraction EEX : tentative {attempt}/{maxAttempts}");
                    var rows = FetchPricesOnce(config, calendar, recoverRecent, known ?? Array.Empty<EexPriceRow>());
                    if (!recoverRecent) ValidateFreshness(rows, config, calendar);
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

        private IReadOnlyList<EexPriceRow> FetchPricesOnce(EexOptions config, EexCalendar calendar, bool recoverRecent, IReadOnlyList<EexPriceRow> known)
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
                // Sélection stricte N+1 ... N+4, sans contrat de remplacement.
                foreach (var delivery in calendar.Deliveries)
                {
                    var query = group with { Delivery = delivery };
                    ConfigureGroup(driver, wait, group);
                    Console.WriteLine($"🔽 {query.Market}/{query.Area}/{query.Product}/{delivery}");

                    // DELIVERY
                    SelectIfProvided(wait, "tableGraph_deliverySelect", query.Delivery);
                    ObserveTable(driver);
                    ClickElement(driver, wait, By.Id("tableGraph_submitBtn"), "GO / lancer la recherche");
                    ActivateTableMode(driver, wait);
                    WaitForTable(driver, wait);
                    ReadTable(driver, query, calendar, results);

                    if (recoverRecent)
                        RecoverRecentWeeks(driver, wait, query, calendar, results, known);

                    driver.Navigate().Refresh();
                    Thread.Sleep(5000);
                    AcceptCookies(driver);
                }
            }

            driver.Quit();

            return results
                .GroupBy(x => new { x.Date, x.Market, x.Area, x.Product, x.Delivery })
                .Select(g => {
                    if (g.Select(r => r.Price).Distinct().Count() > 1)
                        throw new InvalidOperationException("Deux prix différents pour une même cotation pendant l'extraction.");
                    return g.First();
                })
                .OrderBy(x => x.Market)
                .ThenBy(x => x.Area)
                .ThenBy(x => x.Delivery)
                .ThenBy(x => x.Date)
                .ToList();
        }

        private static void WaitForTable(IWebDriver driver, WebDriverWait wait)
        {
            wait.Until(d => Equals(((IJavaScriptExecutor)d).ExecuteScript(@"
                const t = document.getElementById('tableGraph_dataTable');
                if (!t) return false;
                const loader = t.parentElement.querySelector('.fixed-table-loading');
                const busy = loader && getComputedStyle(loader).display !== 'none' &&
                    getComputedStyle(loader).visibility !== 'hidden' && loader.getClientRects().length;
                return !!(window.eexTableUpdated && t.querySelector('tbody tr td') && !busy &&
                    t.getClientRects().length && Date.now() - window.eexTableChangedAt >= 1200);
            "), true));
            ((IJavaScriptExecutor)driver).ExecuteScript("window.eexTableObserver?.disconnect();");
        }

        private static void ReadTable(IWebDriver driver, EexScrapeQuery query, EexCalendar calendar,
            List<EexPriceRow> results, (DateOnly Start, DateOnly End)? expectedRange = null)
        {
            var tableRows = driver.FindElements(By.XPath("//table[@id='tableGraph_dataTable']/tbody/tr"));
            int added = 0;
            DateOnly? firstDate = null, lastDate = null;
            foreach (var row in tableRows)
            {
                var cols = row.FindElements(By.TagName("td"));
                if (cols.Count != 4 || !TryParseDate(cols[0].Text.Trim(), out var dt)) continue;
                var quoteDate = DateOnly.FromDateTime(dt);
                if (expectedRange is { } range && (quoteDate < range.Start || quoteDate > range.End))
                    throw new InvalidOperationException("Tableau EEX hors de la période sélectionnée : récupération annulée.");
                if (!calendar.IsInScope(quoteDate, query.Delivery)) continue;
                var priceText = cols[3].Text.Trim().Replace(" ", "").Replace("\u00A0", "")
                    .Replace("\u202F", "").Replace(",", ".");
                if (!decimal.TryParse(priceText, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                    CultureInfo.InvariantCulture, out var price)) continue;
                results.Add(new(quoteDate, query.Market, query.Area,
                    query.Market == "gas" ? null : query.Product, query.Delivery, price));
                added++;
                if (firstDate is null || quoteDate < firstDate.Value) firstDate = quoteDate;
                if (lastDate is null || quoteDate > lastDate.Value) lastDate = quoteDate;
            }
            Console.WriteLine($"📊 {query.Market}/{query.Area}/{query.Product}/{query.Delivery}: {added} cotation(s)" +
                (added > 0 ? $" | du {firstDate:yyyy-MM-dd} au {lastDate:yyyy-MM-dd}" : ""));
        }

        // Mode de rattrapage manuel : le contrôle de période EEX affiche une
        // semaine. On utilise uniquement les dates que le calendrier public
        // permet de sélectionner, dans la fenêtre annoncée de 45 jours.
        private static void RecoverRecentWeeks(IWebDriver driver, WebDriverWait wait, EexScrapeQuery query,
            EexCalendar calendar, List<EexPriceRow> results, IReadOnlyList<EexPriceRow> known)
        {
            var min = calendar.Today.AddDays(-44);
            var expected = calendar.ExpectedDays().Where(d => d >= min).ToList();
            var already = results.Concat(known).Where(r => Matches(r, query)).Select(r => r.Date).ToHashSet();
            // Dernières semaines d'abord, une recherche par semaine.
            foreach (var week in expected.GroupBy(d => d.AddDays(-(((int)d.DayOfWeek + 6) % 7)))
                .OrderByDescending(g => g.Key))
            {
                if (week.All(already.Contains)) continue;
                var date = week.First();
                var current = ReadRange(driver);
                if (current is { } shown && date >= shown.Start && week.Last() <= shown.End) continue;

                bool selected = false;
                foreach (var candidate in week.Reverse())
                {
                    if (SelectCalendarDate(driver, wait, candidate))
                    {
                        selected = true;
                        break;
                    }
                }
                if (!selected)
                {
                    Console.WriteLine($"⚠️ Calendrier EEX : semaine {week.Key:yyyy-MM-dd} non accessible.");
                    continue;
                }

                WaitForTable(driver, wait);
                var actual = ReadRange(driver);
                if (actual is null || date < actual.Value.Start || week.Last() > actual.Value.End)
                    throw new InvalidOperationException("La période EEX affichée ne correspond pas à la semaine demandée.");
                ReadTable(driver, query, calendar, results, actual);
                Console.WriteLine($"📅 Semaine récupérée : {actual.Value.Start:yyyy-MM-dd} - {actual.Value.End:yyyy-MM-dd}");
            }
        }

        private static (DateOnly Start, DateOnly End)? ReadRange(IWebDriver driver)
        {
            var val = ((IJavaScriptExecutor)driver).ExecuteScript(
                "return document.getElementById('tableGraph_selectDateEle')?.value || '';")?.ToString() ?? "";
            var parts = val.Split(" to ", StringSplitOptions.TrimEntries);
            if (parts.Length == 2 &&
                DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start) &&
                DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end))
                return (start, end);
            return null;
        }

        private static bool SelectCalendarDate(IWebDriver driver, WebDriverWait wait, DateOnly target)
        {
            var field = wait.Until(ExpectedConditions.ElementToBeClickable(By.Id("tableGraph_selectDateEle")));
            field.Click();
            const string root = "#tableGraph_selectDate_container .datepicker";
            var monthBy = By.CssSelector(root + " .view-switch");
            for (int step = 0; step < 4; step++)
            {
                var month = wait.Until(ExpectedConditions.ElementIsVisible(monthBy));
                var displayed = DateTime.ParseExact(month.Text.Trim(), "MMMM yyyy",
                    CultureInfo.InvariantCulture);
                int delta = (target.Year - displayed.Year) * 12 + target.Month - displayed.Month;
                if (delta == 0)
                {
                    // Les attributs data-date sont des dates locales du navigateur.
                    var timestamp = ((IJavaScriptExecutor)driver).ExecuteScript(
                        "return new Date(arguments[0],arguments[1]-1,arguments[2]).getTime().toString();",
                        target.Year, target.Month, target.Day)?.ToString();
                    var cell = driver.FindElements(By.CssSelector(root +
                        $" .datepicker-cell.day[data-date='{timestamp}']:not(.disabled)"))
                        .FirstOrDefault(e => e.Displayed && e.Enabled);
                    if (cell is null) { field.SendKeys(Keys.Escape); return false; }
                    ObserveTable(driver);
                    cell.Click();
                    wait.Until(d => {
                        var range = ReadRange(d);
                        return range is not null && range.Value.Start <= target && target <= range.Value.End;
                    });
                    return true;
                }
                var by = By.CssSelector(root + (delta < 0 ? " .prev-btn" : " .next-btn"));
                var button = driver.FindElement(by);
                if (!button.Enabled) { field.SendKeys(Keys.Escape); return false; }
                var oldMonth = month.Text;
                button.Click();
                wait.Until(d => d.FindElement(monthBy).Text != oldMonth);
            }
            field.SendKeys(Keys.Escape);
            return false;
        }

        // Contrôle de toutes les séries demandées, pas seulement celles retournées.
        private static void ValidateFreshness(IReadOnlyList<EexPriceRow> rows, EexOptions config, EexCalendar calendar)
        {
            var expected = calendar.MinimumFreshDate();
            if (expected < calendar.Start) return;
            var missing = new List<string>();
            foreach (var query in BuildQueries(config, calendar))
            {
                var dates = rows.Where(r => Matches(r, query)).Select(r => r.Date).ToList();
                if (dates.Count == 0 || dates.Max() < expected)
                    missing.Add($"{query.Market}/{query.Area}/{query.Product}/{query.Delivery}: " +
                        (dates.Count == 0 ? "aucune" : dates.Max().ToString("yyyy-MM-dd")));
            }
            Console.WriteLine($"📅 Cotation minimale attendue : {expected:yyyy-MM-dd}");
            if (missing.Count > 0)
                throw new InvalidOperationException("Séries absentes ou périmées : " + string.Join(" ; ", missing)
                    + ". Archive GitHub conservée ; nouvelle tentative au prochain déclenchement.");
        }

        public static bool Matches(EexPriceRow row, EexScrapeQuery query) =>
            row.Market == query.Market && row.Area == query.Area &&
            (row.Market == "gas" || row.Product == query.Product) && row.Delivery == query.Delivery;

        public static List<EexScrapeQuery> BuildQueries(EexOptions config, EexCalendar calendar) =>
            BuildGroups(config).SelectMany(g => calendar.Deliveries.Select(d => g with { Delivery = d })).ToList();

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

        private static void ObserveTable(IWebDriver driver)
        {
            ((IJavaScriptExecutor)driver).ExecuteScript(@"
                window.eexTableObserver?.disconnect();
                window.eexTableUpdated = false;
                window.eexTableChangedAt = Date.now();
                const id = 'tableGraph_dataTable';
                const inside = n => n && (n.nodeType === 1 ? n : n.parentElement)?.closest('#' + id);
                const contains = n => n.nodeType === 1 && (n.id === id || n.querySelector('#' + id));
                window.eexTableObserver = new MutationObserver(records => {
                    if (records.some(r => inside(r.target) || Array.from(r.addedNodes).some(contains))) {
                        window.eexTableUpdated = true;
                        window.eexTableChangedAt = Date.now();
                    }
                });
                window.eexTableObserver.observe(document.body, {childList:true, characterData:true, subtree:true});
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

            try
            {
                var select = new SelectElement(wait.Until(d => {
                    var el = d.FindElement(By.Id(id));
                    return el.Displayed && el.Enabled && new SelectElement(el).Options.Any(o =>
                        o.Enabled && o.GetAttribute("value") == value) ? el : null;
                }));
                select.SelectByValue(value);
                Thread.Sleep(1000);
            }
            catch (WebDriverTimeoutException ex)
            {
                throw new InvalidOperationException($"Filtre EEX {id} : valeur '{value}' indisponible. Aucun contrat de remplacement.", ex);
            }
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
            string[] formats = { "yyyy-MM-dd", "yyyy/MM/dd", "d/M/yyyy", "d.M.yyyy",
                "d-M-yyyy", "d MMM yyyy", "d MMMM yyyy", "MMM d, yyyy", "MMMM d, yyyy",
                "MMM d yyyy", "MMMM d yyyy" };
            return DateTime.TryParseExact(input, formats, CultureInfo.GetCultureInfo("en-GB"),
                       DateTimeStyles.AllowWhiteSpaces, out dt)
                || DateTime.TryParseExact(input, formats, CultureInfo.GetCultureInfo("fr-FR"),
                       DateTimeStyles.AllowWhiteSpaces, out dt);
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
        public bool AutoRecoverRecentGaps { get; set; } = false;
        public bool ExcludeFrenchPublicHolidays { get; set; } = true;
        public string[] AdditionalClosedDates { get; set; } = Array.Empty<string>();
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
