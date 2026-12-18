/* =====================================================================
   REPORT AND EXPORTS — printable A4 client report, Excel workbook of all
   workings, outcome file for the asset-allocation tool, client copy.
   ===================================================================== */
(function () {
  "use strict";
  var R = window.RTO;
  function U() { return window.RTO_UI; }

  /* ---------- printable report ---------- */
  function section(title, body, cls) { return '<section class="rp-sec ' + (cls || "") + '"><h2>' + title + "</h2>" + body + "</section>"; }
  /* Print layout: each sub-heading is kept together with the text that follows it (up to the next sub-heading),
     so a heading never sits alone at the bottom of a page and a short block is never split; a block taller than a page still breaks. */
  function keepTogether(root) {
    root.querySelectorAll(".rp-sec").forEach(function (sec) {
      var kids = Array.prototype.slice.call(sec.children), blk = null;
      kids.forEach(function (k) {
        if (k.tagName === "H2") { blk = null; return; }
        if (k.tagName === "H3") { blk = document.createElement("div"); blk.className = "rp-blk"; sec.insertBefore(blk, k); }
        if (blk) blk.appendChild(k);
      });
      sec.querySelectorAll(".rp-blk").forEach(function (b) { if (b.querySelectorAll("tr").length > 28 || b.querySelectorAll(".rp-chart").length > 1 || (!b.querySelector(".rp-chart, table") && b.querySelectorAll("p").length > 2)) b.classList.add("rp-blk-long"); });
    });
  }
  function report() {
    var u = U(), S = u.S, c = S.c, res = S.res, all = res.all, P = all.prep, N = P.N, ageEnd = P.ageRet + N, t = u.t, fR = u.fR, fM = u.fM, fP = u.fP, esc = u.esc;
    if (!res.sens) { res.sens = R.sensitivity(c, all.C.strategy); res.verdict = R.sensitivityVerdict(res.sens); }
    if (!res.noLimitDone) { res.noLimit = R.withoutTwoPot(c); res.noLimitDone = true; }
    var L = u.L, infl = c.assumptions.inflation, base = window.TAX_YEARS[c.taxYear];
    var logo = document.querySelector(".topbar img.logo").src;
    var h = "";
    // ----- cover
    h += '<div class="rp-cover"><img src="' + logo + '" class="rp-logo"><div class="rp-title">' + t("appTitle") + '</div><div class="rp-sub">' + L("Compulsory or voluntary funds at retirement: the calculation behind our advice", "Verpligte of vrywillige fondse by aftrede: die berekening agter ons advies") + "</div>" +
      u.T('<table class="rp-meta"><tr><td>Prepared for</td><td><b>') + esc(c.client.name || "—") + u.T("</b></td></tr><tr><td>Date</td><td>") + u.today() + u.T("</td></tr><tr><td>Tax year</td><td>") + esc(base.label) + "</td></tr><tr><td>" + L("Period", "Tydperk") + "</td><td>" + u.yrsTxt(N) + "</td></tr><tr><td>" + L("Income checked for", "Inkomste getoets vir") + "</td><td>" + u.yrsTxt(P.NS) + u.T("</td></tr><tr><td>Results valued as</td><td>") + u.viewLabel() + "</td></tr></table>" +
      u.T('<p class="rp-cover-note">Prepared by Kanaan Asset Managers.</p>') + '<p class="rp-cover-note rp-small">' + t("copyright") + '</p><p class="rp-cover-note">' + L("This report shows how much of your retirement funds it is best to withdraw and invest as voluntary funds, and why. The optimiser worked it out for you, with your investment details and the optimiser assumptions in section 5.", "Hierdie verslag toon hoeveel van u aftreefondse dit die beste is om te onttrek en as vrywillige fondse te belê, en waarom. Die optimeerder het dit vir u uitgewerk, met u beleggingsbesonderhede en die aannames van die optimeerder in afdeling 5.") + "</p>" +
      u.T('<p class="rp-cover-note rp-small">The Retirement Tax Optimiser is one of the planning tools we use. It deals with this one question only; your overall advice (including asset allocation) and the record of advice are provided separately.</p><div class="rp-cover-foot">Kanaan Asset Managers · Kanaan Trust IT 676/97 · Authorised Financial Services Provider FSP 528<br>1 Peter Hulett Rd, Salt Rock, 4420 · Tel 031 561 2208 · www.kanaantrust.com<br><i>"Commit to the Lord whatever you do, and your plans will succeed." (Proverbs 16:3)</i></div></div>');
    // ----- 1 recommendation
    h += section(u.T("1. The optimised result"), u.shortfallHtml(true) + u.recHtml(true), "rp-page");
    // ----- 2 why: the benefits first, then the tax, then the detail
    u.premiumCurve();
    h += section(u.T("2. Reasons for this result"), "<h3>" + L("The benefits of voluntary funds", "Die voordele van vrywillige fondse") + "</h3>" + u.whyBenefits() + '<div class="rp-chart">' + u.curveHtml() + "</div><h3>" + L("The tax", "Die belasting") + "</h3>" + u.whyTax() + '<h3>' + L("Your income and the tax brackets", "U inkomste en die belastingskale") + "</h3>" + u.whyBrackets(true), "rp-page");
    // ----- 4 comparison
    var VW = R.VIEWS.filter(function (v) { return c.spouse.has || (v !== "wifeKeeps" && v !== "wifeCash"); });
    var b4 = "<h3>" + L("Results side by side", "Resultate langs mekaar") + "</h3>" + u.compareTable(true) + "<h3>" + L("The ways of valuing the capital at the end", "Die maniere om die kapitaal aan die einde te waardeer") + "</h3><ul>" + VW.map(function (v) { return "<li><b>" + t("view_" + v) + "</b>: " + t("viewTip_" + v) + (v === res.view ? " <i>" + L("(used for this result)", "(gebruik vir hierdie resultaat)") + "</i>" : "") + "</li>"; }).join("") + "</ul>";
    if (res.view === "wifeKeeps") b4 += '<p class="rp-small">' + L("View (a): if your spouse draws an income from the living annuity over the years, its value to the family is the living annuity less the income tax your spouse would pay on it, at your spouse's own rates and age, drawing " + fP(c.valuation.wifeDrawdown, 1) + " a year. Voluntary funds your spouse inherits are valued after the capital gains tax your spouse would pay when drawing them at the same rate.", "Waardering (a): as u gade oor die jare 'n inkomste uit die lewende annuïteit trek, is die waarde daarvan vir die gesin die lewende annuïteit min die inkomstebelasting wat u gade daarop sou betaal, teen u gade se eie koerse en ouderdom, met 'n onttrekking van " + fP(c.valuation.wifeDrawdown, 1) + " per jaar. Vrywillige fondse wat u gade erf, word gewaardeer ná die kapitaalwinsbelasting wat u gade sou betaal as dit teen dieselfde koers getrek word.") + "</p>";
    b4 += u.compareCharts(true).map(function (x) { return '<div class="rp-chart">' + x + "</div>"; }).join("");
    h += section(L("3. The columns compared", "3. Die kolomme vergelyk"), b4, "rp-page");
    // ----- 5 passing on
    var hn = u.heirsNote();
    h += section(L("4. Inheritance", "4. Erfenis"), "<h3>" + L("What happens to the living annuity", "Wat met die lewende annuïteit gebeur") + "</h3><p>" + t("passText") + "</p>" + u.passTable(true) + (hn ? "<p><b>" + hn + "</b></p>" : "") + '<p class="rp-small">' + L("The living annuity of the optimised result (Column C), every fifth year, future rands. Estate duty, executor's fees, trusts and wills are not part of this analysis; a living annuity is generally not part of the estate for estate duty (some commentators disagree).", "Die lewende annuïteit van die geoptimeerde resultaat (Kolom C), elke vyfde jaar, toekomstige rand. Boedelbelasting, eksekuteursgelde, trusts en testamente is nie deel van hierdie ontleding nie; 'n lewende annuïteit is oor die algemeen nie deel van die boedel vir boedelbelasting nie (sommige kommentators verskil).") + "</p>", "rp-page");
    // ----- 6 figures and assumptions
    var rr = c.reserveRule, b6 = u.T('<div class="rp-two"><div><h3>Investment details</h3><table class="rp-t rp-kv">') +
      u.T("<tr><td>Age now / retiring in</td><td>") + c.client.age + " / " + (c.client.yearsToRetirement || 0) + L(" years", " jaar") + "</td></tr>" + (c.spouse.has ? u.T("<tr><td>Spouse's age / own income</td><td>") + c.spouse.age + " / " + fR(c.spouse.income) + "</td></tr>" : "") +
      c.funds.map(function (f) { return "<tr><td>" + esc(u.fundName(f)) + "</td><td>" + fR((f.vested || 0) + (f.savings || 0) + (f.retirement || 0)) + "</td></tr>"; }).join("") +
      (c.existingLA.value ? u.T("<tr><td>Existing living annuities</td><td>") + fR(c.existingLA.value) + "</td></tr>" : "") +
      ((c.earlier.retirement || 0) + (c.earlier.withdrawal || 0) > 0 ? u.T("<tr><td>Earlier lump sums</td><td>") + fR((c.earlier.retirement || 0) + (c.earlier.withdrawal || 0)) + "</td></tr>" : "") + (c.severanceNow ? u.T("<tr><td>Severance package</td><td>") + fR(c.severanceNow) + "</td></tr>" : "") +
      u.T("<tr><td>Voluntary investments / money market</td><td>") + fR((c.voluntary.wrapper.value || 0) + (c.voluntary.direct.value || 0)) + " / " + fR(c.voluntary.reserve.value) + "</td></tr>" +
      u.T("<tr><td>Income needed after tax (today)</td><td>") + fR(c.income.need) + u.T("</td></tr><tr><td>Other taxable income (today)</td><td>") + fR(c.income.other) + "</td></tr></table></div>";
    var A_ = c.assumptions;
    b6 += '<div><h3>' + L("Optimiser assumptions", "Aannames van die optimeerder") + '</h3><table class="rp-t rp-kv">' + (A_.setOn ? "<tr><td>" + L("Set on", "Vasgestel op") + "</td><td>" + esc(A_.setOn) + "</td></tr>" : "") + u.T('<tr><td>Growth of voluntary investments, after fees</td><td>') + fP(R.potRates(c, c.premium.part2).wrapper, 1) + u.T("</td></tr><tr><td>Premium of voluntary money</td><td>") + fP(c.premium.part2, 1) + u.T("</td></tr><tr><td>Growth of compulsory funds, after fees (growth less premium)</td><td>") + fP(R.potRates(c, c.premium.part2).la, 1) + u.T("</td></tr><tr><td>Money-market return (cash reserve)</td><td>") + fP(A_.conservative, 1) + u.T("</td></tr><tr><td>Cash reserve</td><td>") + (rr.type === "pct" ? fP(rr.pct, 0) + u.T(" of voluntary money") : rr.type === "keep" ? u.T("existing amount") : rr.years + u.T(" years of income")) + u.T("</td></tr><tr><td>Inflation (your cost of living)</td><td>") + fP(infl, 1) + "</td></tr><tr><td>" + L("Inflation used for amounts in real terms", "Inflasie vir bedrae in reële terme") + "</td><td>" + fP(R.realInflation(c), 1) + u.T("</td></tr><tr><td>Tax brackets rise each year by</td><td>") + fP(A_.bracketIndexation, 1) + u.T("</td></tr><tr><td>Tax tables</td><td>") + esc(c.taxYear) + "</td></tr></table><p class=\"rp-small\"><b>" + u.growthLine() + "</b></p><p class=\"rp-small\">" + t("growthNote") + "</p>" + "<p class=\"rp-small\">" + L("<b>In real terms</b> means with inflation taken out, so that tax paid now can be compared with tax paid later. ", "<b>In reële terme</b> beteken met inflasie uitgehaal, sodat belasting wat nou betaal word met latere belasting vergelyk kan word. ") + u.cpiText() + "</p>" + u.T("<p class=\"rp-small\">Official CPI for reference: ") + esc(A_.cpiNote || "") + "</p></div></div>";
    b6 += u.rulesHtml(true);
    b6 += u.T("<h3>How the calculation works</h3><ul class=\"rp-small\"><li>Every column pays exactly the same income after tax every year; any living-annuity income that is not needed is invested as voluntary funds.</li><li>Income tax uses SARS's tables with age rebates (65 and 75) and the interest exemption, for you and your spouse separately") + (c.spouse.split ? u.T(" (voluntary money and its interest and gains are shared between you)") : "") + u.T(".</li><li>Lump sums are taxed on SARS's lump-sum tables, adding all lump sums since October 2007 together, so an earlier lump sum uses up part of the tax-free R 550 000.</li><li>Capital gains tax applies only to the gain part of each withdrawal from voluntary money, after the annual exclusion.</li><li>The cash reserve is held in the living annuity first; voluntary money tops it up only if the living annuity is too small.</li><li>Growth is assumed to be steady every year. The year-by-year figures are in section 6.</li></ul>");
    h += section(L("5. Investment details and optimiser assumptions", "5. Beleggingsbesonderhede en aannames"), b6, "rp-page");
    // ----- appendix: show the maths
    var bA = "";
    ["C", "A", "B"].filter(function (k) { return u.colBtns().indexOf(k) >= 0; }).forEach(function (k) { var r = all[k]; if (!r.lumps.length) return; bA += "<h3>" + t(k) + "</h3><table class=\"rp-t rp-tiny\"><tr>" + t("lumpCols").map(function (x) { return "<th>" + x + "</th>"; }).join("") + "</tr>" + r.lumps.map(function (l) { var bands = l.table === "withdrawal" ? base.lumpWithdrawal : base.lumpRetirement; return "<tr><td>" + esc(u.lumpName(l.what)) + "</td><td>" + esc(u.lumpName(l.table)) + "</td><td>" + fR(l.amount) + "</td><td>" + fR(l.earlier) + "</td><td>" + fR(R.bandTax(l.earlier + l.amount, bands)) + "</td><td>" + fR(R.bandTax(l.earlier, bands)) + "</td><td>" + fR(l.tax) + "</td></tr>"; }).join("") + "</table>"; });
    // ----- 7. year by year (the "spreadsheet" view)
    var bY = "";
    ["C", "A", "B"].filter(function (k) { return u.colBtns().indexOf(k) >= 0; }).forEach(function (k, n) { bY += (n ? '<h3 class="rp-break">' : "<h3>") + t(k) + "</h3>" + u.yearTableHtml(k, true); });
    bY += u.T('<p class="rp-small">Future rands. Flows are placed at mid-year. The adviser can provide an Excel workbook with every figure.</p>');
    h += section(u.T("6. Year by year"), bY, "rp-page");
    // ----- 7 test of the assumptions + risk
    var nY = rr.type === "pct" || rr.type === "keep" ? L("some", "sommige") : String(rr.years).replace(".", S.lang === "af" ? "," : "."), b3 = res.sens ? "<h3>" + L("Other assumptions", "Ander aannames") + "</h3>" + u.sensTable(true) : "";
    b3 += "<h3>" + t("riskTitle") + "</h3><p>" + t("riskNote", { n: nY }) + "</p>";
    b3 += "<p>" + t("reserveCostText", { v: fM(res.reserveCost), n: N }) + "</p>";
    h += section(L("7. Testing our assumptions", "7. Toets van ons aannames"), b3, "rp-page");
    h += section(L("8. Appendix: the lump-sum tax calculations", "8. Bylae: die berekening van enkelbedragbelasting"), bA, "rp-page");
    // ----- notes
    h += section("9. " + u.T("Important notes"), "<p>" + t("disclaimer") + u.T("</p><p>This report comes from the Retirement Tax Optimiser, one of the planning tools Kanaan Asset Managers uses. It covers one question only and is not a complete financial plan; your overall advice and the record of advice are provided separately. It is based on the information we hold at the date of this report. Please let us know if anything has changed. Your plan is reviewed every year with actual figures.</p>"), "");
    var el = document.getElementById("report");
    el.innerHTML = u.T('<div class="rp-foot">"Commit to the Lord whatever you do, and your plans will succeed." (Proverbs 16:3)<br>Kanaan Asset Managers · Kanaan Trust IT 676/97 · Authorised Financial Services Provider FSP 528 · 1 Peter Hulett Rd, Salt Rock, 4420 · Tel 031 561 2208 · www.kanaantrust.com</div>') + h;
    keepTogether(el);
    el.querySelectorAll(".rp-sec").forEach(function (x, i) { u.numberDoc(x, i + 1); });   // v1.0.2: paragraph numbers
    var ps = document.getElementById("pageLang"); if (ps) ps.textContent = u.pageFooterCss();
    document.title = "Retirement plan - " + u.safeName(c.client.name);
    setTimeout(function () { window.print(); document.title = u.T("Retirement Tax Optimiser — Kanaan Asset Managers"); }, 150);
  }

  /* ---------- T6 two-column comparison: its own print (v0.8.1) ---------- */
  function printT6() {
    var u = U(), S = u.S, c = S.c, L = u.L, tick = document.getElementById("t6rec"); S.t6rec = !!(tick && tick.checked);
    var logo = document.querySelector(".topbar img.logo").src, esc = u.esc;
    document.getElementById("report").innerHTML = '<div class="t6-doc"><div class="t6-hd"><img src="' + logo + '"><div>' + L("Prepared for ", "Opgestel vir ") + "<b>" + esc(c.client.name || "—") + "</b><br>" + u.today() + " · " + u.t("taxYear") + " " + esc(c.taxYear) + "<br>" + L("Prepared by Kanaan Asset Managers", "Opgestel deur Kanaan Asset Managers") + "</div></div><h1>" + L("T6 Two-column comparison", "T6 Tweekolom-vergelyking") + "</h1>" + u.shortfallHtml(true) + u.t6Html() + (S.t6rec ? '<div class="t6-rec">' + u.t6Rec() + "</div>" : "") + "</div>";
    var ps = document.getElementById("pageLang"); if (ps) ps.textContent = u.pageFooterCss(true);
    document.title = "T6 comparison - " + u.safeName(c.client.name);
    setTimeout(function () { window.print(); document.title = u.T("Retirement Tax Optimiser — Kanaan Asset Managers"); }, 150);
  }

  /* ---------- tiny XLSX writer (stored zip, no library) ---------- */
  var CRC = (function () { var tb = []; for (var n = 0; n < 256; n++) { var c = n; for (var k = 0; k < 8; k++) c = c & 1 ? 0xEDB88320 ^ (c >>> 1) : c >>> 1; tb[n] = c >>> 0; } return tb; })();
  function crc32(b) { var c = 0xFFFFFFFF; for (var i = 0; i < b.length; i++) c = CRC[(c ^ b[i]) & 255] ^ (c >>> 8); return (c ^ 0xFFFFFFFF) >>> 0; }
  function zip(files) {
    var enc = new TextEncoder(), parts = [], central = [], off = 0;
    function u16(v) { return [v & 255, (v >>> 8) & 255]; } function u32(v) { return [v & 255, (v >>> 8) & 255, (v >>> 16) & 255, (v >>> 24) & 255]; }
    files.forEach(function (f) {
      var name = enc.encode(f.name), data = enc.encode(f.data), crc = crc32(data);
      var head = [].concat([0x50, 0x4b, 3, 4], u16(20), u16(0), u16(0), u16(0), u16(0), u32(crc), u32(data.length), u32(data.length), u16(name.length), u16(0));
      parts.push(new Uint8Array(head), name, data);
      central.push(new Uint8Array([].concat([0x50, 0x4b, 1, 2], u16(20), u16(20), u16(0), u16(0), u16(0), u16(0), u32(crc), u32(data.length), u32(data.length), u16(name.length), u16(0), u16(0), u16(0), u16(0), u32(0), u32(off))), name);
      off += head.length + name.length + data.length;
    });
    var cdSize = central.reduce(function (s, a) { return s + a.length; }, 0);
    var end = new Uint8Array([].concat([0x50, 0x4b, 5, 6], u16(0), u16(0), u16(files.length), u16(files.length), u32(cdSize), u32(off), u16(0)));
    return new Blob(parts.concat(central, [end]), { type: "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet" });
  }
  function xesc(s) { return String(s).replace(/[&<>"]/g, function (c) { return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[c]; }); }
  function colName(i) { var s = ""; i++; while (i > 0) { var m = (i - 1) % 26; s = String.fromCharCode(65 + m) + s; i = Math.floor((i - 1) / 26); } return s; }
  function sheetXml(rows) {   // rows: arrays of cells; cell = string | number | {v, s} (s: 1 rand, 2 pct, 3 bold)
    var x = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><sheetData>';
    rows.forEach(function (r, ri) {
      x += '<row r="' + (ri + 1) + '">';
      r.forEach(function (cell, ci) {
        if (cell == null || cell === "") return;
        var v = cell, s = 0; if (typeof cell === "object") { v = cell.v; s = cell.s || 0; }
        var ref = colName(ci) + (ri + 1);
        if (typeof v === "number" && isFinite(v)) x += '<c r="' + ref + '"' + (s ? ' s="' + s + '"' : "") + "><v>" + v + "</v></c>";
        else x += '<c r="' + ref + '" t="inlineStr"' + (s ? ' s="' + s + '"' : "") + "><is><t>" + xesc(v) + "</t></is></c>";
      });
      x += "</row>";
    });
    return x + "</sheetData></worksheet>";
  }
  function xlsx(sheets) {
    var wb = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships"><sheets>' + sheets.map(function (s, i) { return '<sheet name="' + xesc(s.name) + '" sheetId="' + (i + 1) + '" r:id="rId' + (i + 1) + '"/>'; }).join("") + "</sheets></workbook>";
    var rels = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">' + sheets.map(function (s, i) { return '<Relationship Id="rId' + (i + 1) + '" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet' + (i + 1) + '.xml"/>'; }).join("") + '<Relationship Id="rIdS" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/></Relationships>';
    var styles = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main"><numFmts count="1"><numFmt numFmtId="164" formatCode="0.00%"/></numFmts><fonts count="2"><font><sz val="10"/><name val="Calibri"/></font><font><b/><sz val="10"/><name val="Calibri"/></font></fonts><fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills><borders count="1"><border/></borders><cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs><cellXfs count="4"><xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/><xf numFmtId="3" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/><xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/></cellXfs><cellStyles count="1"><cellStyle name="Normal" xfId="0" builtinId="0"/></cellStyles></styleSheet>';
    var ct = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types"><Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/><Default Extension="xml" ContentType="application/xml"/><Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/><Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>' + sheets.map(function (s, i) { return '<Override PartName="/xl/worksheets/sheet' + (i + 1) + '.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>'; }).join("") + "</Types>";
    var root = '<?xml version="1.0" encoding="UTF-8" standalone="yes"?><Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships"><Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/></Relationships>';
    var files = [{ name: "[Content_Types].xml", data: ct }, { name: "_rels/.rels", data: root }, { name: "xl/workbook.xml", data: wb }, { name: "xl/_rels/workbook.xml.rels", data: rels }, { name: "xl/styles.xml", data: styles }];
    sheets.forEach(function (s, i) { files.push({ name: "xl/worksheets/sheet" + (i + 1) + ".xml", data: sheetXml(s.rows) }); });
    return zip(files);
  }
  function excel() {
    var u = U(), S = u.S, c = S.c, res = S.res, all = res.all, t = u.t, B = function (v) { return { v: v, s: 3 }; }, Rr = function (v) { return { v: Math.round(v * 100) / 100, s: 1 }; }, Pc = function (v) { return { v: v, s: 2 }; };
    var EN = { A: "Column A: No withdrawal", C: "Column B: Optimised withdrawal (C + D)", B: "Tax-free part only" }, SH = { A: "Column A", C: "Column B", B: "Tax-free part only" }, bo = u.betterOff();
    var sum = [[B("Retirement Tax Optimiser — workings")], ["Client", c.client.name], ["Prepared", u.today()], ["Tax year", c.taxYear], ["Years to optimise", all.prep.N], ["Results valued as", u.viewLabel()], ["Premium of voluntary funds", Pc(c.premium.part2)], ["Inflation used for real terms", Pc(R.realInflation(c))], ["Better off from a premium of", bo == null ? "—" : Pc(bo)], [],
      [B("Column"), B("Plan"), B("Initial tax paid"), B(res.view === "balances" ? "Total tax over the period (in real terms; the selected view counts no tax at the end)" : "Total tax over the period, including tax on what is left at the end (in real terms)"), B("Capital at the end of the period"), B("Capital at the end in real terms"), B("Pays the income every year")]];
    var defl = Math.pow(1 + R.realInflation(c), all.prep.N + all.prep.ytr);
    ["A", "C", "B"].forEach(function (k) { var r = all[k]; sum.push([EN[k], u.planShort(r), Rr(r.lumpTax), Rr(u.taxOverPlan()[k].total), Rr(r.end.value), Rr(r.end.value / defl), r.sustainable ? "yes" : "no"]); });
    if (res.sens) { sum.push([], [B("Sensitivity"), B("Tax bracket adjustment"), B("Premium"), B("Optimal plan"), B("Column B less A (in real terms)"), B("The optimised result less A (in real terms)")]); res.sens.forEach(function (r) { sum.push([r.id, Pc(r.idx), Pc(r.prem), u.planShort(r.reopt), Rr(r.cMinusAToday), Rr(r.baseMinusAToday)]); }); }
    var inp = [[B("Inputs (case file)")]];
    (function flat(o, p) { Object.keys(o).forEach(function (k) { var v = o[k], path = p ? p + "." + k : k; if (v && typeof v === "object") flat(v, path); else inp.push([path, typeof v === "number" ? v : String(v)]); }); })(c, "");
    var cols = ["year", "taxYearIndex", "ageClient", "ageSpouse", "need", "other", "la0", "laRate", "laIncome", "laTax", "withdrawal", "fromDirect", "fromWrapper", "fromReserve", "topUp", "reserveTarget", "gain", "taxableGainC", "taxableGainS", "interest", "taxClient", "taxSpouseExtra", "taxTotal", "marginalRate", "afterTax", "surplusInvested", "shortfall", "laReserve", "laEnd", "reserveEnd", "directEnd", "directBase", "wrapperEnd", "wrapperBase"];
    var pct = { laRate: 1, marginalRate: 1 };
    function pathSheet(k) {
      var r = all[k], rows = [[B(EN[k] + " — " + u.planShort(r))], [], [B("Lump sums"), B("Table"), B("Amount"), B("Earlier"), B("Tax")]];
      r.lumps.forEach(function (l) { rows.push([l.what, l.table, Rr(l.amount), Rr(l.earlier), Rr(l.tax)]); });
      rows.push([], cols.concat(R.VIEWS.map(function (v) { return "value_" + v; }), ["passOn_wifeThenChildrenCash", "passOn_childrenDirect"]).map(B));
      r.rows.forEach(function (y) { rows.push(cols.map(function (cc) { var v = y[cc]; return v == null ? "" : pct[cc] ? Pc(v) : typeof v === "number" && cc !== "year" && cc !== "ageClient" && cc !== "ageSpouse" && cc !== "taxYearIndex" ? Rr(v) : v; }).concat(R.VIEWS.map(function (v) { return Rr(y.views[v]); }), [y.passOn.wifeThenChildrenCash != null ? Rr(y.passOn.wifeThenChildrenCash) : "", Rr(y.passOn.childrenDirect)])); });
      return { name: SH[k], rows: rows };
    }
    var ty = window.TAX_YEARS[c.taxYear], tax = [[B("Tax year " + c.taxYear)], [B("Income tax: from"), B("Rate")]];
    ty.brackets.forEach(function (b) { tax.push([Rr(b[0]), Pc(b[1])]); });
    tax.push([], [B("Retirement / severance lump sums: from"), B("Rate")]); ty.lumpRetirement.forEach(function (b) { tax.push([Rr(b[0]), Pc(b[1])]); });
    tax.push([], [B("Withdrawal lump sums: from"), B("Rate")]); ty.lumpWithdrawal.forEach(function (b) { tax.push([Rr(b[0]), Pc(b[1])]); });
    tax.push([], ["Rebates primary / secondary / tertiary", ty.rebates.primary, ty.rebates.secondary, ty.rebates.tertiary], ["Interest exemption <65 / 65+", ty.interestExemption.under65, ty.interestExemption.from65], ["CGT inclusion / annual exclusion / death", Pc(ty.cgt.inclusion), ty.cgt.annualExclusion, ty.cgt.deathExclusion]);
    var blob = xlsx([{ name: "Summary", rows: sum }, pathSheet("A"), pathSheet("C"), pathSheet("B"), { name: "Inputs", rows: inp }, { name: "Tax tables", rows: tax }]);
    var a = document.createElement("a"); a.href = URL.createObjectURL(blob); a.download = "Retirement workings - " + u.safeName(c.client.name) + ".xlsx"; document.body.appendChild(a); a.click(); setTimeout(function () { a.remove(); }, 500);
  }

  /* ---------- outcome file for the asset-allocation tool ---------- */
  function outcome() {
    var u = U(), S = u.S, c = S.c, res = S.res, C = res.all.C, y1 = C.rows[0];
    var o = { tool: "Retirement Tax Optimiser", version: window.RTO_VERSION, created: new Date().toISOString(), client: c.client.name,
      amounts: { livingAnnuity: Math.round(C.start.la), offshoreWrapper: Math.round(C.start.wrapper), directFunds: Math.round(C.start.direct), cashReserve: Math.round(C.start.reserve), reserveHeldInLA: Math.round(y1.laReserve || 0) },
      lumpSums: C.lumps.map(function (l) { return { what: l.what, table: l.table, amount: Math.round(l.amount), tax: Math.round(l.tax) }; }),
      income: { needAfterTaxToday: c.income.need, firstYearNeed: Math.round(y1.need), otherTaxableIncome: c.income.other, realIncrease: c.income.realIncrease },
      drawdownRule: C.strategy.rule, drawdownLabel: R.ruleLabel(C.strategy.rule, window.TAX_YEARS[c.taxYear]).en, firstYearDrawdown: y1.laRate,
      surplusInvestedIn: c.settings.newMoneyTo, withdrawalsFrom: c.settings.sellOrder,
      taxPosition: { taxYear: c.taxYear, marginalRateYear1: y1.marginalRate, lumpSumTax: Math.round(C.lumpTax), spouseSplit: !!(c.spouse.has && c.spouse.split) },
      reserveRule: c.reserveRule, premium: c.premium.part2, endView: res.view, assumptions: c.assumptions };
    u.download("Outcome - " + u.safeName(c.client.name) + ".json", JSON.stringify(o, null, 1));
  }

  /* ---------- client copy ---------- */
  /* Save the tool as a new HTML file with this case inside: opening the file opens the case. */
  function saveHtml(mode, name) {
    var u = U(), S = u.S, src = window.RTO_SOURCE, cs = JSON.stringify(S.c).replace(/</g, "\\u003c");
    src = src.replace(/var RTO_MODE = "[a-z]+";(\s*\/\* "client" in a client copy \*\/)/, function (m, tail) { return 'var RTO_MODE = "' + mode + '";' + tail; })
      .replace(/var RTO_PRELOADED_CASE = [^\n]*?;(\s*\/\* the client's case in a client copy \*\/)/, function (m, tail) { return "var RTO_PRELOADED_CASE = " + cs + ";" + tail; });
    u.download(name, src, "text/html");
  }
  function clientCopy() { var u = U(); saveHtml("client", "Retirement plan - " + u.safeName(u.S.c.client.name) + " (client copy).html"); }
  window.RTO_EXPORT = { print: report, printT6: printT6, excel: excel, outcome: outcome, clientCopy: clientCopy, saveHtml: saveHtml, xlsx: xlsx };
})();
