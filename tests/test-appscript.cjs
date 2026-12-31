const fs = require("node:fs");
const vm = require("node:vm");
const assert = require("node:assert/strict");
const path = require("node:path");

class MockSheet {
  constructor(name, cells=[], formulas=[]) {
    this.name = name;
    this.cells = cells.map(r=>r.slice());
    this.formulas = formulas.map(r=>r.slice());
    this.maxRows = 100;
    this.maxColumns = 20;
  }
  getLastRow(){return this.cells.reduce((n,r,i)=>r.some(v=>v!==""&&v!=null)?i+1:n,0);}
  getLastColumn(){return this.cells.reduce((n,r)=>Math.max(n,r.reduce((m,v,i)=>v!==""&&v!=null?i+1:m,0)),0);}
  getMaxRows(){return this.maxRows;}
  getMaxColumns(){return this.maxColumns;}
  insertColumnsAfter(_,n){this.maxColumns+=n;}
  insertRowsBefore(row,n){this.cells.splice(row-1,0,...Array.from({length:n},()=>[]));this.formulas.splice(row-1,0,...Array.from({length:n},()=>[]));this.maxRows+=n;}
  insertRowsAfter(row,n){this.insertRowsBefore(row+1,n);}
  getRange(r,c,n=1,m=1){
    const read=(arr)=>Array.from({length:n},(_,i)=>Array.from({length:m},(_,j)=>arr[r+i-1]?.[c+j-1]??""));
    const write=(values)=>values.forEach((v,i)=>v.forEach((x,j)=>{this.cells[r+i-1]??=[];this.cells[r+i-1][c+j-1]=x;}));
    return {
      getValues:()=>read(this.cells),getFormulas:()=>read(this.formulas),
      getValue:()=>read(this.cells)[0][0],getFormula:()=>read(this.formulas)[0][0],
      setValues:v=>write(v),setValue:v=>write([[v]]),setNumberFormat:()=>{}
    };
  }
}
class MockBook {
  constructor(sheets){this.sheets=new Map(sheets.map(s=>[s.name,s]));}
  getSpreadsheetTimeZone(){return "Europe/Paris";}
  getSheetByName(n){return this.sheets.get(n)||null;}
  insertSheet(n){const s=new MockSheet(n);this.sheets.set(n,s);return s;}
}
const logs=[];
const context = vm.createContext({
  console, Date, Map, Set,
  Logger:{log:x=>logs.push(x)},
  Utilities:{parseDate:(s,tz,format)=>new Date(s+"T00:00:00Z"),
    formatDate:d=>d.toISOString().slice(0,10)}
});
vm.runInContext(fs.readFileSync(path.join(__dirname,"../GoogleAppsScript/Code.gs"),"utf8"),context);
const run=(code)=>vm.runInContext(code,context);
const iso=d=>d instanceof Date?d.toISOString().slice(0,10):d;
assert.equal(run('isEexBusinessDay_("2027-01-01")'),false);
assert.equal(run('isEexBusinessDay_("2027-01-02")'),false);
assert.equal(run('isEexBusinessDay_("2027-03-29")'),false);
assert.equal(run('isEexBusinessDay_("2027-05-06")'),false);
assert.equal(run('isEexBusinessDay_("2027-05-17")'),false);
assert.equal(run('isEexBusinessDay_("2027-01-04")'),true);
assert.equal(run('validISO_("2027-02-30")'),false);
assert.equal(run('normalizeSheetDateToISO_("6/11/2026","Europe/Paris")'),"2026-11-06");
const p=new MockSheet("Future 2027",[
  ["Date de Cotation","2027 Base","2027 Peak"],
  ["05/11/2026",70,""],
  ["09/11/2026",71,80,"Note historique"],
  ["annotation","À conserver"]
], [[],[],["","","=A3"]]);
const g=new MockSheet("Gaz Future PEG",[
  ["Date de Cotation","2025","2026","2027","2028","2029","2030"],
  ["05/11/2026",1,2,30,40,50,60],
  ["09/11/2026",3,4,31,41,51,61]
]);
context.book=new MockBook([p,g]);
const make=(date,market,delivery,product,price)=>({date,market,delivery,product,price,area:market==="gas"?"PEG":"FR"});
context.data=[
  make("2026-11-05","power","202701","Base",999), // prix existant protégé
  make("2026-11-05","power","202701","Peak",0), // zéro est un prix
  make("2026-11-06","power","202701","Base",123), // trou historique
  make("2026-11-06","power","202701","Peak",124),
  make("2026-11-09","power","202701","Peak",999), // formule protégée
  make("2026-11-07","power","202701","Base",10), // samedi
  make("2026-11-11","power","202701","Base",10), // férié
  make("2026-11-06","gas","202701",null,21),
  make("2026-11-06","gas","202801","Physical",22),
  make("2026-11-06","gas","202901",null,23),
  make("2026-11-06","gas","203001",null,24),
  make("2027-01-04","power","203101","Base",90),
  make("2027-01-04","power","203101","Peak",91),
  make("2027-01-04","gas","203101",null,42),
  make("2027-01-04","power","202701","Base",999), // N, exclu
  make("2027-01-04","power","203201","Base",999), // N+5, exclu
  make("2027-01-06","power","203101","Base",77) // futur
];
const sync=()=>run('groupEexData_(data,"2027-01-05").map(g=>planEexSheet_(book,g)).forEach(p=>applyEexPlan_(book,p))');
sync();
assert.equal(p.cells[1][1],70);
assert.equal(p.cells[1][2],0);
assert.equal(iso(p.cells[2][0]),"2026-11-06");
assert.deepEqual(p.cells[2].slice(1,3),[123,124]);
assert.equal(p.cells[3][2],80);
assert.equal(p.formulas[3][2],"=A3");
assert.equal(p.cells[3][3],"Note historique");
assert.equal(p.cells[4][0],"annotation");
assert.equal(g.cells[0][7],"2031");
assert.deepEqual(g.cells[2].slice(1,7),["","",21,22,23,24]);
assert.equal(g.cells[1][1],1);
assert.equal(g.cells[1][2],2);
assert.equal(iso(g.cells[4][0]),"2027-01-04");
assert.equal(g.cells[4][7],42);
assert.deepEqual(context.book.getSheetByName("Future 2031").cells[1].slice(1,3),[90,91]);
const snapshot=JSON.stringify([...context.book.sheets]);
sync();
assert.equal(JSON.stringify([...context.book.sheets]),snapshot);
assert.equal(context.book.getSheetByName("Future 2032"),null);
context.data=[...context.data,make("2026-11-06","power","202701","Base",999)];
assert.throws(sync,/Deux prix différents/);
assert.equal(JSON.stringify([...context.book.sheets]), snapshot);
assert.throws(()=>run('groupEexData_([],"2027-01-05")'),/JSON vide/);
console.log("OK : calendrier, rollover, prix existants et formules, rattrapage du 06/11, quatre colonnes gaz, notes, absence de doublons, rejet JSON incohérent.");
