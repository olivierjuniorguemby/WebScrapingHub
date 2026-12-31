/*
 * WattValue EEX — synchronisation cumulative.
 * Conserver le déclencheur existant sur updateEexData.
 * Ne jamais effacer les anciens prix, les formules ou les onglets.
 */
const EEX_CONFIG = {
  URL: "https://raw.githubusercontent.com/olivierjuniorguemby/webscraping/refs/heads/main/eex_prices.json",
  EXCLUDE_FRENCH_HOLIDAYS: true, // même règle que appsettings.json
  ADDITIONAL_CLOSED_DATES: [],  // dates ISO, mêmes dates que dans le C#
  ALLOW_PRICE_CORRECTIONS: false
};

function updateEexData() {
  const lock = LockService.getScriptLock();
  lock.waitLock(30000);
  try {
    const ss = SpreadsheetApp.getActiveSpreadsheet();
    if (!ss) throw new Error("Ce script doit être lié au classeur Google Sheets.");
    const response = UrlFetchApp.fetch(EEX_CONFIG.URL, {
      muteHttpExceptions: true, headers: { "Cache-Control": "no-cache" }
    });
    if (response.getResponseCode() !== 200)
      throw new Error("Erreur lecture JSON : HTTP " + response.getResponseCode());
    const data = JSON.parse(response.getContentText().replace(/^\uFEFF/, ""));
    const today = Utilities.formatDate(new Date(), "Europe/Paris", "yyyy-MM-dd");
    const groups = groupEexData_(data, today);
    // Précontrôle de tous les onglets avant la moindre écriture.
    const plans = groups.map(group => planEexSheet_(ss, group));
    plans.forEach(plan => applyEexPlan_(ss, plan));
    SpreadsheetApp.flush();
    Logger.log("✅ Synchronisation terminée. Onglets traités : " + plans.length);
  } finally {
    lock.releaseLock();
  }
}

/*
 * Une série électrique = un onglet annuel ; toutes les séries gaz = un onglet.
 * L'archive peut contenir plusieurs années de cotation : aucun filtre sur
 * l'année d'exécution ne doit bloquer un rattrapage historique.
 */
function groupEexData_(data, today) {
  if (!Array.isArray(data) || !data.length) throw new Error("JSON vide ou invalide : aucune écriture.");
  const bySheet = new Map();
  let skipped = 0;
  data.forEach((item, index) => {
    if (!item || typeof item !== "object") throw new Error("Entrée JSON invalide : " + index);
    const market = item.market || (item.area === "PEG" ? "gas" : item.area === "FR" ? "power" : "");
    const power = market === "power" && item.area === "FR" && ["Base","Peak"].includes(item.product);
    const gas = market === "gas" && item.area === "PEG" &&
      (item.product == null || item.product === "" || item.product === "Physical");
    if ((!power && !gas) || !validISO_(item.date) ||
      typeof item.delivery !== "string" || !/^\d{4}01$/.test(item.delivery) ||
      typeof item.price !== "number" || !Number.isFinite(item.price)) {
      throw new Error("Format de cotation inconnu à l'index " + index + " : aucune écriture.");
    }
    const contract = item.delivery.slice(0,4);
    const year = Number(item.date.slice(0,4));
    if (item.date > today || Number(contract) < year+1 || Number(contract) > year+4 ||
        !isEexBusinessDay_(item.date)) { skipped++; return; }

    const name = power ? "Future " + contract : "Gaz Future PEG";
    const columnKey = power ? contract + " " + item.product : contract;
    if (!bySheet.has(name)) bySheet.set(name, { name, power, rows: new Map(), columns: new Set() });
    const target = bySheet.get(name);
    if (power) { target.columns.add(contract + " Base"); target.columns.add(contract + " Peak"); }
    else target.columns.add(columnKey);
    if (!target.rows.has(item.date)) target.rows.set(item.date, new Map());
    const row = target.rows.get(item.date);
    if (row.has(columnKey) && row.get(columnKey) !== item.price)
      throw new Error("Deux prix différents pour " + name + " / " + item.date + " / " + columnKey);
    row.set(columnKey, item.price);
  });
  Logger.log("JSON : " + data.length + " cotations, " + skipped + " hors périmètre métier.");
  return [...bySheet.values()].sort((a,b) => a.name.localeCompare(b.name));
}

function planEexSheet_(ss, group) {
  const sheet = ss.getSheetByName(group.name);
  const tz = ss.getSpreadsheetTimeZone();
  const lastRow = sheet ? sheet.getLastRow() : 0;
  const lastColumn = sheet ? sheet.getLastColumn() : 0;
  const readWidth = Math.max(group.power ? 3 : 1, lastColumn);
  const headers = lastRow ? sheet.getRange(1,1,1,readWidth).getValues()[0] : [];
  const columns = new Map();
  const newHeaders = [];
  let width = readWidth;

  // Pour l'électricité, la structure existante A/B/C reste inchangée.
  if (group.power) {
    const year = group.name.slice(-4);
    const expected = [year + " Base", year + " Peak"];
    expected.forEach((name, i) => {
      const col = i+2;
      if (lastRow && String(headers[col-1] ?? "").trim().toLowerCase() !== name.toLowerCase())
        throw new Error(group.name + " : en-tête " + name + " attendu en colonne " + col + ". Vérifier la structure.");
      columns.set(name, col);
      if (!lastRow) newHeaders.push([col,name]);
    });
  } else {
    headers.forEach((value,i) => {
      const year = String(value).trim();
      if (i && /^\d{4}$/.test(year)) {
        if (columns.has(year)) throw new Error(group.name + " : année en double " + year);
        columns.set(year,i+1);
      }
    });
    [...group.columns].sort().forEach(year => {
      if (!columns.has(year)) {
        columns.set(year, ++width);
        newHeaders.push([width,year]);
      }
    });
  }

  const entries = [];
  const existing = new Map();
  const duplicates = new Set();
  const values = lastRow > 1 ? sheet.getRange(2,1,lastRow-1,readWidth).getValues() : [];
  for (let i=0; i<values.length; i++) {
    const date = normalizeSheetDateToISO_(values[i][0], tz);
    if (!date) continue; // notes, lignes vides, etc. préservées
    if (entries.length && entries[entries.length-1].date > date)
      throw new Error(group.name + " : dates existantes non triées. Vérifier la colonne A avant synchronisation.");
    const info = { date, row: i+2 };
    entries.push(info);
    if (existing.has(date)) duplicates.add(date);
    else existing.set(date, info.row);
  }

  // Préparer des ajouts par bloc, sans trier ou déplacer indépendamment les colonnes.
  const updates = [];
  const insertions = new Map();
  let pointer = 0;
  [...group.rows.keys()].sort().forEach(date => {
    const prices = group.rows.get(date);
    if (existing.has(date)) {
      if (duplicates.has(date)) {
        Logger.log("⚠️ " + group.name + " : date déjà en double, non modifiée : " + date);
        return;
      }
      prices.forEach((price,key) => updates.push({ row: existing.get(date), col: columns.get(key), price }));
      return;
    }
    while (pointer < entries.length && entries[pointer].date < date) pointer++;
    const before = pointer < entries.length ? entries[pointer].row :
      (entries.length ? entries[entries.length-1].row+1 : 2);
    const row = Array(width).fill("");
    row[0] = Utilities.parseDate(date, tz, "yyyy-MM-dd");
    prices.forEach((price,key) => { row[columns.get(key)-1] = price; });
    if (!insertions.has(before)) insertions.set(before,[]);
    insertions.get(before).push(row);
  });

  return { name: group.name, sheet, lastRow, width, newHeaders, updates, insertions };
}

function applyEexPlan_(ss, plan) {
  const sheet = plan.sheet || ss.insertSheet(plan.name);
  if (plan.width > sheet.getMaxColumns())
    sheet.insertColumnsAfter(sheet.getMaxColumns(), plan.width-sheet.getMaxColumns());
  if (!plan.lastRow) sheet.getRange(1,1).setValue("Date de Cotation");
  plan.newHeaders.forEach(([col,value]) => sheet.getRange(1,col).setValue(value));

  let filled = 0, conflicts = 0, added = 0;
  // Lecture en bloc (au lieu de lire une cellule par prix dans l'archive).
  // Les écritures ne concernent que les cellules effectivement vides.
  const values = plan.lastRow > 1 ? sheet.getRange(2,1,plan.lastRow-1,plan.width).getValues() : [];
  const formulas = plan.lastRow > 1 ? sheet.getRange(2,1,plan.lastRow-1,plan.width).getFormulas() : [];
  plan.updates.forEach(u => {
    const previous = values[u.row-2][u.col-1];
    if (formulas[u.row-2][u.col-1]) { conflicts++; return; }
    if (previous === "" || previous === null ||
        (EEX_CONFIG.ALLOW_PRICE_CORRECTIONS && Number(previous) !== u.price)) {
      const cell = sheet.getRange(u.row,u.col);
      // Nouveau contrôle avant écriture pour ne pas effacer une formule ou
      // une valeur ajoutée depuis la lecture.
      const current = cell.getValue();
      if (!cell.getFormula() && (current === "" || current === null ||
          (EEX_CONFIG.ALLOW_PRICE_CORRECTIONS && Number(current) !== u.price))) {
        cell.setValue(u.price); filled++;
      }
    } else if (Number(previous) !== u.price) conflicts++;
  });

  // Traiter les indices du bas vers le haut : les positions originales restent valides.
  [...plan.insertions.keys()].sort((a,b) => b-a).forEach(before => {
    const rows = plan.insertions.get(before);
    const maxRows = sheet.getMaxRows();
    if (before <= maxRows) sheet.insertRowsBefore(before,rows.length);
    else sheet.insertRowsAfter(maxRows,rows.length);
    sheet.getRange(before,1,rows.length,plan.width).setValues(rows);
    sheet.getRange(before,1,rows.length,1).setNumberFormat("dd/MM/yyyy");
    added += rows.length;
  });
  Logger.log(plan.name + " : " + added + " nouvelles dates, " + filled +
    " cellules complétées, " + conflicts + " cellules existantes/formules préservées.");
}

function normalizeSheetDateToISO_(value,tz) {
  if (value instanceof Date && !isNaN(value.getTime()))
    return Utilities.formatDate(value,tz,"yyyy-MM-dd");
  if (typeof value !== "string") return null;
  let str = value.trim();
  if (validISO_(str)) return str;
  const m = str.match(/^(\d{1,2})\/(\d{1,2})\/(\d{4})$/);
  if (!m) return null;
  str = m[3] + "-" + m[2].padStart(2,"0") + "-" + m[1].padStart(2,"0");
  return validISO_(str) ? str : null;
}

function validISO_(date) {
  if (typeof date !== "string" || !/^\d{4}-\d{2}-\d{2}$/.test(date)) return false;
  const d = new Date(date+"T00:00:00Z");
  return !isNaN(d.getTime()) && d.toISOString().slice(0,10) === date;
}

const EEX_HOLIDAY_CACHE_ = new Map();
function isEexBusinessDay_(date) {
  if (!validISO_(date)) return false;
  const d = new Date(date+"T00:00:00Z"), weekday = d.getUTCDay();
  if (weekday === 0 || weekday === 6 || EEX_CONFIG.ADDITIONAL_CLOSED_DATES.includes(date)) return false;
  if (!EEX_CONFIG.EXCLUDE_FRENCH_HOLIDAYS) return true;
  const y = d.getUTCFullYear();
  if (!EEX_HOLIDAY_CACHE_.has(y)) EEX_HOLIDAY_CACHE_.set(y,frenchHolidays_(y));
  return !EEX_HOLIDAY_CACHE_.get(y).has(date);
}

function frenchHolidays_(y) {
  // Même algorithme grégorien que EexCalendar.cs.
  const a=y%19,b=Math.floor(y/100),c=y%100,d=Math.floor(b/4),e=b%4;
  const f=Math.floor((b+8)/25),g=Math.floor((b-f+1)/3);
  const h=(19*a+b-d-g+15)%30,i=Math.floor(c/4),k=c%4;
  const l=(32+2*e+2*i-h-k)%7,m=Math.floor((a+11*h+22*l)/451);
  const n=h+l-7*m+114;
  const easter=new Date(Date.UTC(y,Math.floor(n/31)-1,n%31+1));
  const move=days=>new Date(easter.getTime()+days*86400000).toISOString().slice(0,10);
  return new Set(["01-01","05-01","05-08","07-14","08-15","11-01","11-11","12-25"]
    .map(x=>y+"-"+x).concat([move(1),move(39),move(50)]));
}
