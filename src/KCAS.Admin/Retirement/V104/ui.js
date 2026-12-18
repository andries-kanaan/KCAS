/* =====================================================================
   USER INTERFACE — screens, charts and tables. All maths is in the
   engine section (RTO.*); this section only collects inputs and shows results.
   ===================================================================== */
(function () {
  "use strict";
  var R = window.RTO;
  var S = { c: null, res: null, curve: null, lang: "en", page: "client", mode: window.RTO_MODE || "adviser", timer: null };
  window.RTO_STATE = S;

  /* ---------- helpers ---------- */
  function T(s) { if (S.lang !== "af") return s; var m = window.I18N_AF_LIT; return m && m[s] != null ? m[s] : s; }
  function t(k, vars) {
    var s = (I18N[S.lang] && I18N[S.lang][k]) || I18N.en[k] || k;
    if (vars) for (var v in vars) s = s.split("{" + v + "}").join(vars[v]);
    return s;
  }
  function clone(o) { return JSON.parse(JSON.stringify(o)); }
  function esc(s) { return String(s == null ? "" : s).replace(/[&<>"]/g, function (ch) { return { "&": "&amp;", "<": "&lt;", ">": "&gt;", '"': "&quot;" }[ch]; }); }
  function grp(n) { var s = Math.round(Math.abs(n)).toString(); return s.replace(/\B(?=(\d{3})+(?!\d))/g, " "); }
  function fR(v) { if (v == null || isNaN(v)) return "—"; return (v < 0 ? "−R " : "R ") + grp(v); }
  /* Projected amounts are written out in full, rounded (R1 000; R10 000 from R10m); amounts to act on use fR (to the rand). */
  function fM(v) { if (v == null || isNaN(v)) return "—"; var a = Math.abs(v), s = a >= 1e7 ? 1e4 : a >= 1e5 ? 1e3 : 100; return fR(Math.round(v / s) * s); }
  function fAx(v) { var a = Math.abs(v); return (v < 0 ? "−R" : "R") + (a >= 1e7 ? Math.round(a / 1e6) + "m" : a >= 1e6 ? (a / 1e6).toFixed(1).replace(".", S.lang === "af" ? "," : ".") + "m" : a >= 1e3 ? Math.round(a / 1e3) + "k" : Math.round(a)); }
  function fP(v, d) { if (v == null || isNaN(v)) return "—"; var s = (v * 100).toFixed(d == null ? 1 : d); if (S.lang === "af") s = s.replace(".", ","); return s.replace("-", "−") + "%"; }
  function fN(v) { return grp(v); }
  function num(s) { if (typeof s === "number") return s; s = String(s).replace(/[\s R%]/g, "").replace(",", "."); var v = parseFloat(s); return isNaN(v) ? 0 : v; }
  function get(o, p) { return p.split(".").reduce(function (a, k) { return a == null ? a : a[k]; }, o); }
  function set(o, p, v) { var ks = p.split("."), last = ks.pop(); var tgt = ks.reduce(function (a, k) { if (a[k] == null) a[k] = {}; return a[k]; }, o); tgt[last] = v; }
  function today() { var d = new Date(); return d.getDate() + " " + [T("Jan"), T("Feb"), T("Mar"), T("Apr"), T("May"), T("Jun"), T("Jul"), T("Aug"), T("Sep"), T("Oct"), T("Nov"), T("Dec")][d.getMonth()] + " " + d.getFullYear(); }
  function $(id) { return document.getElementById(id); }

  /* ---------- case defaults ---------- */
  function newCase() {
    return {
      taxYear: R.CURRENT_TAX_YEAR,
      client: { name: "", birthDate: "", age: 65, sex: "M", retireDate: "", yearsToRetirement: 0, planToAge: 95, judgeAge: 85, judgeYears: firmDefaults().years, incomeYears: null, incomeManual: false },
      spouse: { has: true, name: "", birthDate: "", age: 63, sex: "F", income: 0, earlierLumpSums: 0, split: true },
      endView: "wifeKeeps",
      funds: [{ kind: "ra", label: "Retirement annuity", vested: 0, savings: 0, retirement: 0, onceOffUsed: false }],
      existingLA: { value: 0, drawdown: 0.05 },
      earlier: { retirement: 0, withdrawal: 0 },
      severanceNow: 0,
      voluntary: { wrapper: { value: 0, base: 0 }, direct: { value: 0, base: 0, drag: 0 }, reserve: { value: 0 } },
      income: { need: 0, other: 0, growth: null },
      reserveRule: { type: "totalYears", years: 2, pct: 0.1 },
      premium: firmDefaults().premium,
      valuation: { wifeDrawdown: 0.05 },
      assumptions: firmDefaults().assumptions,
      settings: { newMoneyTo: "wrapper", sellOrder: "directFirst" },
      meta: { created: today() }
    };
  }
  /* Firm defaults (v0.7): carried inside the master file (window.RTO_FIRM, changed with "Save as firm defaults");
     a client file carries the firm defaults as they stood when it was saved, for "Reset to firm defaults". */
  function firmDefaults() {
    var f = window.RTO_FIRM || {};
    var a = clone(f.assumptions || window.FIRM_DEFAULTS); a.overrides = {}; a.laConservativeShare = 0;
    if (typeof a.realInflation !== "number") a.realInflation = window.FIRM_DEFAULTS.realInflation;   // firm defaults saved before v0.8.2
    return { assumptions: a, premium: f.premium ? clone(f.premium) : defaultPremium(), years: f.years || 20 };
  }
  /* Bring a case saved by an older version up to date: one voluntary basket, no pot overrides. */
  function normalizeCase(c) {
    var v = c.voluntary;
    if (v && v.direct && (v.direct.value || v.direct.base)) { v.wrapper.value = (v.wrapper.value || 0) + (v.direct.value || 0); v.wrapper.base = (v.wrapper.base || 0) + (v.direct.base != null ? v.direct.base : v.direct.value || 0); }
    if (v) v.direct = { value: 0, base: 0, drag: 0 };
    c.settings = { newMoneyTo: "wrapper", sellOrder: "directFirst", hideTaxFree: !!(c.settings && c.settings.hideTaxFree) };
    if (c.assumptions) { if (typeof c.assumptions.realInflation !== "number") c.assumptions.realInflation = firmDefaults().assumptions.realInflation; c.assumptions.overrides = {}; c.assumptions.laConservativeShare = 0; }
    if (c.client.birthDate == null) c.client.birthDate = "";
    if (c.client.retireDate == null) c.client.retireDate = "";
    if (c.spouse && c.spouse.birthDate == null) c.spouse.birthDate = "";
    /* v0.8: the period is entered in years. A case saved with ages keeps its own period. */
    if (c.client.judgeYears == null) {
      var pA = c.client.planToAge, jA = c.client.judgeAge; derive(c);
      var aR = c.client.age + (c.client.yearsToRetirement || 0), dflt = c.spouse && c.spouse.has ? 95 : 90;
      c.client.judgeYears = jA || pA ? Math.max(Math.min(jA || pA, pA || jA) - aR, 5) : 20;
      c.client.incomeManual = !!(pA && pA !== dflt); c.client.incomeYears = pA ? Math.max(pA - aR, c.client.judgeYears) : null;
    }
    derive(c);
    return c;
  }
  function defaultPremium() {
    var Q = window.PREMIUM_QUESTIONNAIRE, p = { answers: {}, weights: {}, part2: 0 };
    Q.items.forEach(function (it) { p.answers[it.id] = !!it.on; p.weights[it.id] = it.value; });
    return p;
  }
  function sampleCase() {
    var c = newCase();
    c.client.name = T("Sample client (R5m preservation + R10m RA)"); c.client.age = 63; c.spouse.age = 63;
    c.funds = [{ kind: "preservation", label: "Preservation fund", vested: 5000000, savings: 0, retirement: 0, onceOffUsed: false },
      { kind: "ra", label: "Retirement annuity", vested: 10000000, savings: 0, retirement: 0 }];
    c.severanceNow = 100000; c.income.need = 650000; c.income.other = 200000;
    return c;
  }
  function premiumRaw(c) {
    var Q = window.PREMIUM_QUESTIONNAIRE, p = c.premium, s = 0;
    if (!p.weights) { var d = defaultPremium(); p.weights = d.weights; if (!p.answers) p.answers = d.answers; }
    Q.items.forEach(function (it) { if (p.answers[it.id]) s += (it.group === "minus" ? -1 : 1) * (p.weights[it.id] != null ? p.weights[it.id] : it.value); });
    return s;
  }
  function part2Of(c) { var Q = window.PREMIUM_QUESTIONNAIRE; return Math.min(Math.max(premiumRaw(c), Q.min), Q.max); }
  function questionnaireScore(c) { return part2Of(c); }
  /* ---------- validation ---------- */
  function validate(c) {
    var msgs = [], total = c.funds.reduce(function (s, f) { return s + (f.vested || 0) + (f.savings || 0) + (f.retirement || 0); }, 0) + (c.existingLA.value || 0);
    var vol = (c.voluntary.wrapper.value || 0) + (c.voluntary.direct.value || 0) + (c.voluntary.reserve.value || 0);
    if (!c.client.birthDate) msgs.push({ block: true, en: T("Enter the client's birth date (screen “Client and spouse”).") });
    if (c.spouse.has && !c.spouse.birthDate) msgs.push({ block: true, en: T("Enter the spouse's birth date (screen “Client and spouse”).") });
    if (total <= 0) msgs.push({ block: true, en: T("Enter at least one retirement fund or living annuity value (screen “Retirement funds”).") });
    if (!(c.income.need > 0)) msgs.push({ block: true, en: T("Enter the annual total after-tax income requirement (screen “Income”).") });
    if (c.client.age < 40 || c.client.age > 90) msgs.push({ block: false, en: T("Check the client's age (") + c.client.age + ")." });
    if (c.spouse.has && (c.spouse.age < 30 || c.spouse.age > 100)) msgs.push({ block: false, en: T("Check the spouse's age (") + c.spouse.age + ")." });
    var endAge = c.client.age + (c.client.yearsToRetirement || 0) + (c.client.judgeYears || 20);
    if (endAge > 95) msgs.push({ block: false, adv: true, en: L("Adviser only: the client would be " + endAge + " at the end of the period. Consider a shorter period (screen “Client and spouse”).", "Net vir die adviseur: die kliënt sou aan die einde van die tydperk " + endAge + " wees. Oorweeg 'n korter tydperk (skerm “Kliënt en gade”).") });
    if (total + vol > 0 && c.income.need > 0.2 * (total + vol)) msgs.push({ block: false, en: T("The income requirement is more than 20% of all the client's assets: check that it is per year, not per month.") });
    if (c.income.need > 0 && c.income.need < 12000) msgs.push({ block: false, en: T("The income requirement looks like a monthly figure: enter it per year.") });
    c.funds.forEach(function (f) {
      var tot = (f.vested || 0) + (f.savings || 0) + (f.retirement || 0);
      if (tot > 0 && !String(f.statementDate || "").trim()) msgs.push({ block: false, en: fundName(f) + T(": fill in the statement date (screen “Retirement funds”).") });
      if (f.kind === "preservation" && f.onceOffUsed && (f.vested > 0)) msgs.push({ block: false, en: (f.label || T("Preservation fund")) + T(": once-off withdrawal already used — no pre-retirement withdrawal will be tested.") });
    });
    ["wrapper"].forEach(function (k) { var b = c.voluntary[k]; if (b.value > 0 && !(b.base > 0)) msgs.push({ block: false, en: T("Voluntary investments") + T(": the base cost is 0, so all of it would be treated as gain (screen “Voluntary investments”).") }); });
    var a = c.assumptions;
    if (a.growth > 0.2 || a.growth < 0) msgs.push({ block: false, en: T("Check the growth-asset return (") + fP(a.growth, 1) + ")." });
    if (a.realInflation > 0.12 || a.realInflation < 0) msgs.push({ block: false, en: T("Check the inflation figure (") + fP(a.realInflation, 1) + ")." });
    if (a.inflation > 0.15 || a.inflation < 0) msgs.push({ block: false, en: T("Check the inflation figure (") + fP(a.inflation, 1) + ")." });
    if (a.conservative > a.growth) msgs.push({ block: false, en: T("The money-market return is higher than the growth return: check the assumptions.") });
    return msgs;
  }

  /* ---------- calculation ---------- */
  function recompute() {
    var c = S.c; derive(c); c.premium.part2 = part2Of(c);
    S.msgs = validate(c);
    S.res = null; S.curve = null;
    if (S.msgs.some(function (m) { return m.block; })) { render(); return; }
    var t0 = Date.now();
    try {
      var all = R.runAll(c);
      S.res = {
        all: all, view: R.viewOf(c),
        ms: Date.now() - t0
      };
      S.res.reserveCost = reserveCost(c, all);
      var stamp = S.res; setTimeout(function () { if (S.res !== stamp) return; try { stamp.sens = R.sensitivity(c, all.C.strategy); stamp.verdict = R.sensitivityVerdict(stamp.sens); stamp.noLimit = R.withoutTwoPot(c); stamp.noLimitDone = true; } catch (e2) { console.error(e2); } if (S.page === "rec" || S.page === "why") renderPage(); }, 20);
    } catch (e) { S.msgs.push({ block: true, en: T("Calculation error: ") + e.message }); console.error(e); }
    render();
  }
  function schedule() { $("busy").style.display = "block"; clearTimeout(S.timer); S.timer = setTimeout(function () { recompute(); $("busy").style.display = "none"; }, 350); }
  function reserveCost(c, all) {
    var c2 = clone(c); c2.reserveRule = { type: "keep" };
    c2.voluntary.wrapper.value += c2.voluntary.reserve.value; c2.voluntary.wrapper.base += c2.voluntary.reserve.value; c2.voluntary.reserve.value = 0;
    var r2 = R.project(c2, all.C.strategy);
    return r2.end.value - all.C.end.value;
  }
  function premiumCurve() {
    if (S.curve || !S.res) return S.curve;
    var grid = []; for (var p = -0.01; p <= 0.0401; p += 0.005) grid.push(Math.round(p * 1000) / 1000);
    S.curve = R.premiumCurve(S.c, grid);
    var P = R.prepare(S.c);
    S.curve.forEach(function (pt) { pt.fixed = R.sameWithdrawal(S.c, S.res.all.C.strategy, P, pt.premium).end.value; ["A", "B", "C", "fixed"].forEach(function (k) { pt[k + "t"] = pt[k]; }); });
    return S.curve;
  }

  /* ---------- form builders ---------- */
  /* Locked client details (v0.7): in a client file opened with the client's birth date these cannot be changed. */
  var LOCKED_PATHS = ["client.name", "client.birthDate", "client.sex", "spouse.has", "spouse.name", "spouse.birthDate"];
  function isLocked(path) { return S.access === "client" && LOCKED_PATHS.indexOf(path) >= 0; }
  function lockMark(path) { return isLocked(path) ? ' <span class="lock" title="' + esc(T("Locked for this client")) + '">🔒</span>' : ""; }
  function fld(path, label, type, opts) {
    opts = opts || {};
    var v = get(S.c, path), shown, ro = isLocked(path) ? " readonly" : "";
    if (type === "date") return '<div class="field ' + (opts.cls || "") + '"><label>' + esc(label) + lockMark(path) + '</label><div class="inline"><input type="date" data-bind="' + path + '" data-type="date" value="' + esc(v || "") + '"' + ro + "></div>" + (opts.tip ? '<div class="tip">' + esc(opts.tip) + "</div>" : "") + "</div>";
    if (type === "rand") shown = v ? grp(v) : "0";
    else if (type === "pct") shown = v == null ? "" : String(+(v * 100).toFixed(4));
    else shown = v == null ? "" : v;
    var unit = type === "rand" ? "R" : type === "pct" ? "%" : opts.unit || "";
    var inp = '<input type="text" inputmode="decimal" data-bind="' + path + '" data-type="' + type + '" value="' + esc(shown) + '"' + (opts.ph ? ' placeholder="' + esc(opts.ph) + '"' : "") + ro + ">";
    return '<div class="field ' + (opts.cls || "") + '"><label>' + esc(label) + lockMark(path) + '</label><div class="inline">' + (unit === "R" ? '<span class="unit">R</span>' : "") + inp + (unit && unit !== "R" ? '<span class="unit">' + unit + "</span>" : "") + "</div>" + (opts.tip ? '<div class="tip">' + esc(opts.tip) + "</div>" : "") + "</div>";
  }
  function sel(path, label, options, opts) {
    opts = opts || {};
    var v = get(S.c, path);
    return '<div class="field ' + (opts.cls || "") + '"><label>' + esc(label) + lockMark(path) + '</label><select data-bind="' + path + '" data-type="' + (opts.type || "text") + '"' + (isLocked(path) ? " disabled" : "") + ">" +
      options.map(function (o) { return '<option value="' + esc(o[0]) + '"' + (String(o[0]) === String(v) ? " selected" : "") + ">" + esc(o[1]) + "</option>"; }).join("") + "</select>" + (opts.tip ? '<div class="tip">' + esc(opts.tip) + "</div>" : "") + "</div>";
  }
  function chk(path, label, opts) {
    opts = opts || {};
    return '<div class="field row ' + (opts.cls || "") + '"><input type="checkbox" data-bind="' + path + '" data-type="bool"' + (get(S.c, path) ? " checked" : "") + (isLocked(path) ? " disabled" : "") + '><label>' + esc(label) + lockMark(path) + "</label></div>" + (opts.tip ? '<div class="tip" style="margin:-2px 0 6px 24px">' + esc(opts.tip) + "</div>" : "");
  }
  function onInput(e) {
    var el = e.target, path = el.getAttribute("data-bind"); if (!path) return;
    if (isLocked(path)) return;
    var ty = el.getAttribute("data-type"), v;
    if (ty === "bool") v = el.checked;
    else if (ty === "rand" || ty === "num" || ty === "int") v = num(el.value);
    else if (ty === "pct") v = el.value.trim() === "" && /overrides|income\.growth/.test(path) ? null : num(el.value) / 100;
    else v = el.value;
    set(S.c, path, v);
    if (/birthDate|retireDate/.test(path)) { derive(S.c); if (e.type === "change") renderPage(); }
    if (path === "client.incomeYears") S.c.client.incomeManual = v > 0;
    if (/^premium\.answers\./.test(path) && e.type === "change") { renderPage(); }
    if (path === "spouse.has") { derive(S.c); if (!v && /^wife/.test(S.c.endView)) S.c.endView = "hisCash"; if (v && S.c.endView === "hisCash") S.c.endView = "wifeKeeps"; renderPage(); }
    if (/judgeYears/.test(path) && e.type === "change") { derive(S.c); renderPage(); }
    if (/^funds\.|reserveRule\.type|premium\.override\.on/.test(path) && e.type === "change") renderPage();
    updateLive(); schedule();
  }
  function onBlur(e) {
    var el = e.target, ty = el.getAttribute("data-type");
    if (ty === "rand") el.value = grp(num(el.value));
  }

  /* ---------- charts (plain SVG) ---------- */
  function niceMax(v) { if (v <= 0) return 1; var p = Math.pow(10, Math.floor(Math.log10(v))), m = v / p, st = [1, 1.2, 1.5, 2, 2.5, 3, 4, 5, 6, 8, 10]; for (var i = 0; i < st.length; i++) if (m <= st[i] + 1e-9) return st[i] * p; return 10 * p; }
  function lineChart(o) {
    var W = 760, H = o.h || 280, ml = 66, mr = o.series.some(function (z) { return z.label; }) ? 128 : 18, mt = 16, mb = o.xTitle ? 46 : 30, iw = W - ml - mr, ih = H - mt - mb;
    var xs = o.x, n = xs.length, ymin = o.ymin != null ? o.ymin : 0, ymax = o.ymax;
    if (ymax == null) { ymax = 0; o.series.forEach(function (s) { s.data.forEach(function (v) { if (v != null && v > ymax) ymax = v; }); }); ymax = niceMax(ymax * 1.04); }
    if (o.ymin == null) { var mn = 0; o.series.forEach(function (s) { s.data.forEach(function (v) { if (v != null && v < mn) mn = v; }); }); if (mn < 0) ymin = -niceMax(-mn); }
    var X = function (i) { return ml + (n <= 1 ? 0 : i * iw / (n - 1)); }, Y = function (v) { return mt + ih - (v - ymin) / (ymax - ymin) * ih; };
    var g = '<svg class="chart" viewBox="0 0 ' + W + " " + H + '" xmlns="http://www.w3.org/2000/svg" font-family="Calibri,Carlito,Segoe UI,Arial" font-size="12.5">';
    for (var k = 0; k <= 5; k++) { var v = ymin + (ymax - ymin) * k / 5, y = Y(v); g += '<line x1="' + ml + '" x2="' + (W - mr) + '" y1="' + y + '" y2="' + y + '" stroke="#ece5d8"/><text x="' + (ml - 6) + '" y="' + (y + 4) + '" text-anchor="end" fill="#6f6577">' + o.yFmt(v) + "</text>"; }
    var step = Math.max(1, Math.ceil(n / 12));
    for (var i = 0; i < n; i += step) g += '<text x="' + X(i) + '" y="' + (mt + ih + 17) + '" text-anchor="middle" fill="#6f6577">' + xs[i] + "</text>";
    if (o.xTitle) g += '<text x="' + (ml + iw / 2) + '" y="' + (H - 6) + '" text-anchor="middle" fill="#6f6577">' + esc(o.xTitle) + "</text>";
    (o.vlines || []).forEach(function (vl, vi) { var x = ml + (vl.x - o.xNum[0]) / (o.xNum[o.xNum.length - 1] - o.xNum[0]) * iw; g += '<line x1="' + x + '" x2="' + x + '" y1="' + mt + '" y2="' + (mt + ih) + '" stroke="' + vl.color + '" stroke-dasharray="4 3"/><text x="' + (x > ml + iw - 130 ? x - 5 : x + 5) + '" text-anchor="' + (x > ml + iw - 130 ? "end" : "start") + '" y="' + (mt + ih - 8 - vi * 17) + '" fill="' + vl.color + '" stroke="#fff" stroke-width="3" paint-order="stroke">' + esc(vl.label) + "</text>"; });
    o.series.forEach(function (s) {
      var d = "", started = false;
      s.data.forEach(function (v, i2) {
        if (v == null) { started = false; return; }
        if (o.step && started) d += "H" + X(i2).toFixed(1) + "V" + Y(v).toFixed(1);
        else d += (started ? "L" : "M") + X(i2).toFixed(1) + "," + Y(v).toFixed(1);
        started = true;
      });
      g += '<path d="' + d + '" fill="none" stroke="' + s.color + '" stroke-width="' + (s.w || 2.2) + '"' + (s.dash ? ' stroke-dasharray="' + s.dash + '"' : "") + "/>";
    });
    // labels of lines stand to the right of the chart, spread out so that they never overlap, each joined to its line
    var labs = [];
    o.series.forEach(function (s) { if (!s.label) return; var li = s.data.length - 1; while (li > 0 && s.data[li] == null) li--; var yy = Y(s.data[li]); if (s.data[li] != null && yy >= mt - 1 && yy <= mt + ih + 1) labs.push({ y: yy, ly: yy, x: X(li), s: s }); });
    labs.sort(function (a, b) { return a.y - b.y; });
    labs.forEach(function (l, q) { if (q) l.ly = Math.max(l.ly, labs[q - 1].ly + 15); });
    for (var q = labs.length - 1, lim = mt + ih; q >= 0; q--) { labs[q].ly = Math.min(labs[q].ly, lim); lim = labs[q].ly - 15; }
    labs.forEach(function (l) { var x1 = ml + iw; g += '<polyline points="' + [l.x, l.y, x1 + 4, l.y, x1 + 14, l.ly].join(" ") + '" fill="none" stroke="' + l.s.color + '" stroke-width="1"/><text x="' + (x1 + 18) + '" y="' + (l.ly + 4) + '" fill="' + (l.s.color === "#b9ad97" ? "#6f6577" : l.s.color) + '">' + esc(l.s.label) + "</text>"; });
    g += '<line x1="' + ml + '" x2="' + ml + '" y1="' + mt + '" y2="' + (mt + ih) + '" stroke="#b9ad97"/><line x1="' + ml + '" x2="' + (W - mr) + '" y1="' + Y(Math.max(ymin, 0)) + '" y2="' + Y(Math.max(ymin, 0)) + '" stroke="#b9ad97"/>';
    g += "</svg>";
    var lg = '<div class="legend">' + o.series.filter(function (s) { return !s.noLegend; }).map(function (s) { return '<span><i style="background:' + s.color + (s.dash ? ";opacity:.6" : "") + '"></i>' + esc(s.name) + "</span>"; }).join("") + "</div>";
    return (o.title ? "<h4>" + esc(o.title) + "</h4>" : "") + g + lg;
  }
  function stackChart(o) {
    var W = 760, H = o.h || 240, ml = 52, mr = 14, mt = 12, mb = 30, iw = W - ml - mr, ih = H - mt - mb, n = o.x.length, bw = iw / n;
    var g = '<svg class="chart" viewBox="0 0 ' + W + " " + H + '" xmlns="http://www.w3.org/2000/svg" font-family="Calibri,Carlito,Segoe UI,Arial" font-size="12.5">';
    for (var k = 0; k <= 4; k++) { var y = mt + ih - ih * k / 4; g += '<line x1="' + ml + '" x2="' + (W - mr) + '" y1="' + y + '" y2="' + y + '" stroke="#ece5d8"/><text x="' + (ml - 6) + '" y="' + (y + 4) + '" text-anchor="end" fill="#6f6577">' + (k * 25) + "%</text>"; }
    for (var i = 0; i < n; i++) {
      var tot = o.series.reduce(function (s, se) { return s + Math.max(se.data[i], 0); }, 0) || 1, y0 = mt + ih;
      o.series.forEach(function (se) { var h = Math.max(se.data[i], 0) / tot * ih; g += '<rect x="' + (ml + i * bw + 1).toFixed(1) + '" y="' + (y0 - h).toFixed(1) + '" width="' + Math.max(bw - 2, 1).toFixed(1) + '" height="' + h.toFixed(1) + '" fill="' + se.color + '"/>'; y0 -= h; });
      if (i % Math.max(1, Math.ceil(n / 12)) === 0) g += '<text x="' + (ml + i * bw + bw / 2) + '" y="' + (H - 10) + '" text-anchor="middle" fill="#6f6577">' + o.x[i] + "</text>";
    }
    g += "</svg>";
    return (o.title ? "<h4>" + esc(o.title) + "</h4>" : "") + g + '<div class="legend">' + o.series.map(function (s) { return '<span><i style="background:' + s.color + ';height:9px"></i>' + esc(s.name) + "</span>"; }).join("") + "</div>";
  }

  /* ---------- dates (v0.7): ages come from birth dates, years to retirement from the retirement date ---------- */
  function parseISO(d) { var m = /^(\d{4})-(\d{2})-(\d{2})$/.exec(d || ""); return m ? new Date(+m[1], +m[2] - 1, +m[3]) : null; }
  function ageOn(bd, on) { var b = parseISO(bd); if (!b) return null; var a = on.getFullYear() - b.getFullYear(); if (on.getMonth() < b.getMonth() || (on.getMonth() === b.getMonth() && on.getDate() < b.getDate())) a--; return a; }
  function derive(c) {
    var now = S.today || new Date();
    var a = ageOn(c.client.birthDate, now); if (a != null) c.client.age = a;
    if (c.spouse) { var b = ageOn(c.spouse.birthDate, now); if (b != null) c.spouse.age = b; }
    var r = parseISO(c.client.retireDate);
    if (c.client.birthDate !== undefined) c.client.yearsToRetirement = r ? Math.max(0, Math.round((r - now) / (365.25 * 864e5))) : 0;
    /* Periods in years (v0.8) become the ages the engine works with. */
    if (c.client.judgeYears != null) {
      var aR = c.client.age + (c.client.yearsToRetirement || 0), jY = Math.max(c.client.judgeYears, 5);
      if (!c.client.incomeManual || !(c.client.incomeYears > 0)) c.client.incomeYears = (c.spouse && c.spouse.has ? 95 : 90) - aR;
      c.client.incomeYears = Math.max(c.client.incomeYears, jY);
      c.client.judgeAge = aR + jY; c.client.planToAge = aR + c.client.incomeYears;
    }
    return c;
  }
  function fmtDate(iso) { var d = parseISO(iso); if (!d) return ""; var m = (S.lang === "af" ? ["Jan","Feb","Mrt","Apr","Mei","Jun","Jul","Aug","Sep","Okt","Nov","Des"] : ["Jan","Feb","Mar","Apr","May","Jun","Jul","Aug","Sep","Oct","Nov","Dec"]); return d.getDate() + " " + m[d.getMonth()] + " " + d.getFullYear(); }

  /* ---------- input pages ---------- */
  var PAGES = {};
  PAGES.client = function () {
    var c = S.c, h = "<h2>" + t("pClient") + "</h2>";
    h += '<div class="card"><div class="grid">' + fld("client.name", t("name"), "text") + fld("client.birthDate", t("birthDate"), "date") +
      sel("client.sex", t("sex"), [["M", t("male")], ["F", t("female")]]) + fld("client.retireDate", t("retireDate"), "date", { tip: t("retireDateTip") }) +
      sel("client.judgeYears", t("judgeYears"), [10, 15, 20, 25].concat([10, 15, 20, 25].indexOf(c.client.judgeYears) < 0 ? [c.client.judgeYears] : []).sort(function (a, b) { return a - b; }).map(function (y) { return [y, yrsTxt(y)]; }), { type: "int", tip: t("judgeYearsTip") }) + fld("client.incomeYears", t("incomeYears"), "int", { unit: t("yrs"), tip: t("incomeYearsTip") }) + '</div><p class="note" id="live-ages"></p><p class="note adv-only" id="live-life"></p></div>';
    h += '<div class="card">' + chk("spouse.has", t("spouseHas"));
    if (c.spouse.has) {
      h += '<div class="grid">' + fld("spouse.name", t("spouseName"), "text") + fld("spouse.birthDate", t("spouseBirth"), "date") + fld("spouse.income", t("spouseIncome"), "rand", { tip: t("spouseIncomeTip") }) +
        fld("spouse.earlierLumpSums", t("spouseEarlier"), "rand", { tip: t("spouseEarlierTip") }) + "</div>";
      h += chk("spouse.split", t("split"), { tip: t("splitTip") }) + '<div class="warn">' + t("splitWarn") + "</div>";
    }
    h += "</div>";
    var views = R.VIEWS.filter(function (v) { return c.spouse.has || (v !== "wifeKeeps" && v !== "wifeCash"); });
    h += '<div class="card hl"><div class="grid">' + sel("endView", t("endView"), views.map(function (v) { return [v, t("view_" + v)]; }), { tip: t("endViewTip") }) +
      (c.spouse.has && c.endView === "wifeKeeps" ? fld("valuation.wifeDrawdown", t("wifeDraw"), "pct", { tip: t("wifeDrawTip") }) : "") + "</div>" +
      '<ul class="note">' + views.map(function (v) { return "<li><b>" + t("view_" + v) + "</b> — " + t("viewTip_" + v) + "</li>"; }).join("") + "</ul></div>";
    return h;
  };
  PAGES.pension = function () {
    var c = S.c, h = "<h2>" + t("pPension") + "</h2>";
    h += '<div class="card"><h3 style="margin-top:0">' + t("fundsTitle") + '</h3><p class="note">' + t("fundsTip") + "</p>";
    var ytrPos = c.client.yearsToRetirement > 0;
    h += T('<table class="t funds"><tr><th class="l">Type of fund</th><th class="l">Description</th><th>Vested</th><th>Savings component</th><th>Retirement component</th><th>Total</th><th>Cash allowed at retirement</th><th></th></tr>');
    c.funds.forEach(function (f, i) {
      var p = "funds." + i + ".", tot = (f.vested || 0) + (f.savings || 0) + (f.retirement || 0);
      h += '<tr class="fund-main"><td><select data-bind="' + p + 'kind" data-type="text">' + ["pension", "provident", "providentVested", "preservation", "ra"].map(function (k) { return '<option value="' + k + '"' + (f.kind === k ? " selected" : "") + ">" + t("k_" + k) + "</option>"; }).join("") + "</select></td>" +
        '<td><input type="text" data-bind="' + p + 'label" data-type="text" value="' + esc(f.label) + '"></td>' +
        ["vested", "savings", "retirement"].map(function (k) { return '<td><input class="num" type="text" inputmode="decimal" data-bind="' + p + k + '" data-type="rand" value="' + grp(f[k] || 0) + '"></td>'; }).join("") +
        '<td class="tot">' + fR(tot) + '</td><td id="live-cash-' + i + '"></td><td><button class="btn small" data-act="delFund" data-i="' + i + '" title="Remove this fund">✕</button></td></tr>';
      var opts = [];
      if (f.kind === "preservation") opts.push('<label><input type="checkbox" data-bind="' + p + 'onceOffUsed" data-type="bool"' + (f.onceOffUsed ? " checked" : "") + "> " + T("Once-off withdrawal already used") + "</label>");
      if (f.kind === "pension" || f.kind === "provident") opts.push('<label title="' + esc(t("mayResignTip")) + '"><input type="checkbox" data-bind="' + p + 'mayResign" data-type="bool"' + (f.mayResign ? " checked" : "") + "> " + esc(t("mayResignLabel")) + "</label>");
      if (ytrPos) opts.push(T('<label>Contribution per year until retirement R <input class="num" type="text" inputmode="decimal" data-bind="') + p + 'contribution" data-type="rand" value="' + grp(f.contribution || 0) + '"></label>');
      opts.push(T('<label>Statement date <input type="text" style="width:130px" data-bind="') + p + 'statementDate" data-type="text" value="' + esc(f.statementDate || "") + '" placeholder="e.g. 30 Nov 2026"></label>');
      h += '<tr class="fund-opts"><td></td><td colspan="7">' + opts.join("") + "</td></tr>";
    });
    h += '</table><p><button class="btn small" data-act="addFund">' + t("addFund") + "</button></p>";
    h += '<details class="explain"' + (c.funds.length && c.funds.every(function (f) { return !(f.vested || f.savings || f.retirement); }) ? " open" : "") + T('><summary>What goes in each column (two-pot system, from 1 September 2024)</summary><table class="t"><tr><th class="l">Column</th><th class="l">What it is</th><th class="l">Cash at retirement</th></tr>') +
      T('<tr><td class="l"><b>Vested</b></td><td class="l">Everything saved up to 31 August 2024, plus its growth. Most people retiring now have nearly all their money here. On fund statements it is usually called the "vested component" or "vested pot".</td><td class="l">Up to ⅓ at retirement. Before retirement it can be taken in cash only where the fund allows: the preservation fund\'s once-off withdrawal, or an employer fund\'s withdrawal benefit when leaving before its retirement age. Provident vested rights (the provident balance at 1 March 2021 plus growth, for every member; members then 55 or older also for later contributions to that fund): all of it, so choose "Provident vested rights" for that amount.</td></tr>') +
      T('<tr><td class="l"><b>Savings component</b></td><td class="l">⅓ of contributions from 1 September 2024 (plus a once-off seeding amount). It can be withdrawn before retirement, but such withdrawals are taxed at the marginal rate.</td><td class="l">All of it, taxed on the retirement lump-sum table.</td></tr>') +
      T('<tr><td class="l"><b>Retirement component</b></td><td class="l">⅔ of contributions from 1 September 2024. It cannot be touched before retirement.</td><td class="l">None: it must buy an annuity, unless the fund is small (the part that must buy an annuity is below R240 000).</td></tr></table>') +
      T('<p class="note">Take the three amounts from the latest fund statement and fill in its date. If the statement shows only one total, enter it under Vested. ') + (c.funds.some(function (f) { return f.kind === "pension" || f.kind === "provident"; }) ? T("<b>Pension or provident fund still at the employer:</b> ") + t("mayResignTip") : "") + "</p></details>";
    h += '<p class="note" id="live-maxcash"></p></div>';
    h += '<div class="card"><h3 style="margin-top:0">' + t("existingLA") + '</h3><div class="grid">' + fld("existingLA.value", t("existingLAval"), "rand") + fld("existingLA.drawdown", t("existingLAdraw"), "pct") + T("</div><p class=\"note\">An existing LA cannot be commuted (unless below R150 000); only its drawdown can change on the anniversary.</p></div>");
    h += '<div class="card"><h3 style="margin-top:0">' + t("earlierTitle") + '</h3><div class="grid">' + fld("earlier.retirement", t("earlierRet"), "rand") + fld("earlier.withdrawal", t("earlierWd"), "rand") + fld("severanceNow", t("severance"), "rand", { tip: t("severanceTip") }) + '</div><p class="note">' + t("earlierTip") + "</p></div>";
    return h;
  };
  PAGES.voluntary = function () {
    var h = "<h2>" + t("pVoluntary") + "</h2>";
    h += '<div class="card"><h3 style="margin-top:0">' + t("discTitle") + '</h3><p class="note">' + t("discTip") + '</p><div class="grid">' + fld("voluntary.wrapper.value", t("value"), "rand") + fld("voluntary.wrapper.base", t("baseCost"), "rand", { tip: t("baseCostTip") }) + "</div></div>";
    h += '<div class="card"><h3 style="margin-top:0">' + t("mmTitle") + '</h3><p class="note">' + t("mmTip") + '</p><div class="grid">' + fld("voluntary.reserve.value", t("value"), "rand") + "</div></div>";
    return h;
  };
  PAGES.income = function () {
    var c = S.c, h = "<h2>" + t("pIncome") + "</h2>";
    var gShown = c.income.growth != null ? c.income.growth : c.assumptions.inflation;
    h += '<div class="card"><div class="grid3">' + fld("income.need", t("need"), "rand", { tip: t("needTip") }) + fld("income.other", t("other"), "rand", { tip: t("otherTip") }) +
      T('<div class="field calc"><label>Drawn from investments (year 1, after tax)</label><div class="calc-val" id="live-draw"></div><div class="tip">The income requirement less what the other income leaves after its own tax. Calculated, not editable.</div></div></div>') +
      T('<div class="grid3" style="margin-top:12px"><div class="field"><label>Income grows by (per year)</label><div class="inline"><input type="text" inputmode="decimal" data-bind="income.growth" data-type="pct" value="') + +(gShown * 100).toFixed(4) + '"><span class="unit">%</span></div>' + T('<div class="tip">Applies to the income requirement and the other income. Default: the same as inflation (') + fP(c.assumptions.inflation, 1) + T(', assumptions screen)') + (c.income.growth != null && Math.abs(c.income.growth - c.assumptions.inflation) > 1e-9 ? T(' — <a href="#" data-act="growthInfl">set back to inflation</a>') : "") + ".</div></div></div></div>";
    var rt = c.reserveRule.type;
    h += '<div class="card"><div class="reserve-row">' + sel("reserveRule.type", t("resRule"), [["totalYears", t("resTotal")], ["years", t("resYears")], ["volYears", t("resVol")], ["pct", t("resPct")], ["keep", t("resKeep")]], { cls: "wide" }) +
      (rt === "pct" ? fld("reserveRule.pct", t("resPctV"), "pct") : rt === "keep" ? "" : fld("reserveRule.years", t("resYearsN"), "num", { unit: t("yrs") })) + '</div><p class="note">' + t("resRuleTip") + "</p></div>";
    return h;
  };
  function premReasonsHtml() { return "<ul>" + t("premReasons").map(function (r) { return "<li>" + esc(r) + "</li>"; }).join("") + "</ul><p><i>" + t("premIntro") + "</i></p>"; }
  PAGES.premium = function () {
    var c = S.c, Q = window.PREMIUM_QUESTIONNAIRE, h = "<h2>" + t("pPremium") + "</h2>";
    premiumRaw(c);
    h += '<div class="card hl"><h3 style="margin-top:0">' + t("premTitle") + "</h3>" + premReasonsHtml() + "</div>";
    h += '<div class="card"><p class="note">' + t("premAdjust") + "</p>";
    function group(g, title) {
      return "<h4>" + title + '</h4><table class="prem-q">' + Q.items.filter(function (it) { return it.group === g; }).map(function (it) {
        var on = !!c.premium.answers[it.id], v = c.premium.weights[it.id];
        return '<tr class="' + (on ? "" : "off") + '"><td class="pq-tick"><input type="checkbox" data-bind="premium.answers.' + it.id + '" data-type="bool"' + (on ? " checked" : "") + '></td><td class="pq-text">' + esc(it[S.lang] || it.en) + '</td><td class="pq-slider"><input type="range" min="0" max="' + Q.sliderMax * 100 + '" step="' + Q.step * 100 + '" value="' + (v * 100).toFixed(1) + '" data-bind="premium.weights.' + it.id + '" data-type="pct"' + (on ? "" : " disabled") + '></td><td class="pq-val" id="pqv-' + it.id + '">' + (g === "minus" ? "−" : "+") + fP(v, 1) + "</td></tr>";
      }).join("") + "</table>";
    }
    h += group("plus", T("Why voluntary funds are worth more to a client")) + group("minus", T("Why a living annuity suits a client better"));
    h += '<p class="prem-total"><b>' + t("score") + T(':</b> <span id="live-score"></span></p><p class="note">Ticked items count; untick an item if it does not matter to this client. Each slider runs from 0% to 2% in steps of 0.1%. The total is kept between 0% and 4% a year.</p>');
    h += defaultsButtons("premium") + "</div>";
    return h;
  };
  function cpiText() {
    var q = window.CPI_AVERAGE || CPI_AVERAGE;
    return L("Official inflation (CPI, Stats SA) averaged about " + fP(q.y20, 1) + " a year over the 20 years to " + q.to + ", and about " + fP(q.y10, 1) + " over the last 10.", "Amptelike inflasie (VPI, Stats SA) was gemiddeld ongeveer " + fP(q.y20, 1) + " per jaar oor die 20 jaar tot " + q.to + ", en ongeveer " + fP(q.y10, 1) + " oor die laaste 10.");
  }
  PAGES.assump = function () {
    var a = S.c.assumptions, h = "<h2>" + t("pAssump") + "</h2>";
    h += '<div class="card"><div class="grid">' + fld("assumptions.growth", t("growth"), "pct", { tip: t("growthTip") }) +
      '<div class="field"><label>' + esc(t("compGrowth")) + '</label><div class="inline"><input type="text" id="live-comp" readonly class="ro"><span class="unit">%</span></div><div class="tip">' + esc(t("compGrowthTip")) + "</div></div>" +
      fld("assumptions.conservative", t("conservative"), "pct", { tip: t("conservativeTip") }) +
      fld("assumptions.inflation", t("inflation"), "pct", { tip: t("inflationTip") }) +
      fld("assumptions.bracketIndexation", t("bracketIdx"), "pct", { tip: t("bracketIdxTip") }) + fld("assumptions.setOn", t("setOn"), "text") + "</div>";
    h += '<details class="explain adv-only"><summary>' + L("Advanced settings", "Gevorderde instellings") + '</summary><div class="grid">' + fld("assumptions.realInflation", L("Inflation for \"in real terms\"", "Inflasie vir \"in reële terme\""), "pct") + "</div>" +
      "<p>" + L("<b>What it is for:</b> only to show future amounts in real terms, that is, with inflation taken out. It is used for the total tax over the period and for the capital at the end.", "<b>Waarvoor dit is:</b> net om toekomstige bedrae in reële terme te wys, dit wil sê met inflasie uitgehaal. Dit word gebruik vir die totale belasting oor die tydperk en vir die kapitaal aan die einde.") + "</p><p>" +
      L("<b>What it doesn't change:</b> the optimised result, the withdrawal, the client's income and the capital in future rands.", "<b>Wat dit nie verander nie:</b> die geoptimeerde resultaat, die onttrekking, die kliënt se inkomste en die kapitaal in toekomstige rand.") + "</p><p>" +
      L("<b>Why it differs from the inflation above:</b> the figure above (" + fP(a.inflation, 1) + ") is how fast the client's own cost of living rises, which is usually faster than official inflation. To compare tax paid now with tax paid later, official inflation is the better measure. ", "<b>Waarom dit van die inflasie hierbo verskil:</b> die syfer hierbo (" + fP(a.inflation, 1) + ") is hoe vinnig die kliënt se eie lewenskoste styg, gewoonlik vinniger as amptelike inflasie. Om belasting wat nou betaal word met latere belasting te vergelyk, is amptelike inflasie die beter maatstaf. ") + cpiText() + "</p><p>" +
      L("<b>Careful:</b> a lower figure makes the future tax, and so the tax saving, look bigger. Don't change it for one client; if the firm agrees on another figure, use <i>Save as firm defaults</i>. Check it every February.", "<b>Versigtig:</b> 'n laer syfer laat die toekomstige belasting, en dus die belastingbesparing, groter lyk. Moet dit nie vir een kliënt verander nie; as die firma op 'n ander syfer besluit, gebruik <i>Stoor as maatskappy-verstekwaardes</i>. Gaan dit elke Februarie na.") + "</p></details>";
    h += '<p class="note">' + t("growthNote") + '</p><p class="note"><b>' + t("cpiRef") + ":</b> " + esc(a.cpiNote || "") + '</p><p id="live-rates" class="note"></p>' + chk("assumptions.indexExemptions", t("indexEx")) + defaultsButtons("assump") + "</div>";
    h += '<div class="card adv-only"><div class="grid">' + sel("taxYear", t("taxYear"), Object.keys(window.TAX_YEARS).map(function (k) { return [k, window.TAX_YEARS[k].label]; })) + "</div></div>";
    return h;
  };
  /* Reset / save firm defaults buttons (Assumptions and Premium screens). "Save as firm defaults" only in the master. */
  function defaultsButtons(where) {
    return '<div class="btnrow"><button class="btn" data-act="resetDefaults" data-where="' + where + '">' + esc(t("resetDefaults")) + "</button>" +
      (S.fileKind === "master" ? ' <button class="btn" data-act="saveDefaults">' + esc(t("saveDefaults")) + "</button>" : "") + "</div>";
  }
  function updateLive() {
    var c = S.c, el;
    if ((el = $("live-ages"))) el.textContent = c.client.birthDate ? (S.lang === "af" ? "Ouderdom vandag: " + c.client.age + (c.client.yearsToRetirement ? "; tree af op ouderdom " + (c.client.age + c.client.yearsToRetirement) + " (oor " + c.client.yearsToRetirement + " jaar)" : "; tree nou af") + (c.spouse.has && c.spouse.birthDate ? " · Gade: " + c.spouse.age : "")
      : "Age today: " + c.client.age + (c.client.yearsToRetirement ? "; retires at age " + (c.client.age + c.client.yearsToRetirement) + " (in " + c.client.yearsToRetirement + " years)" : "; retiring now") + (c.spouse.has && c.spouse.birthDate ? " · Spouse: " + c.spouse.age : "")) : "";
    if ((el = $("live-life"))) {
      var row = lifeRow(c.client.age);
      el.textContent = row ? t("lifeNote", { age: c.client.age, m: Math.round(c.client.age + row[1]), f: Math.round(c.client.age + row[2]) }) : "";
    }
    c.funds.forEach(function (f, i) { var e2 = $("live-cash-" + i); if (e2) e2.textContent = fR(R.cashableAtRetirement(f, window.TAX_YEARS[c.taxYear]).max); });
    document.querySelectorAll("tr.fund-main").forEach(function (tr, i) { var f = c.funds[i], td = tr.querySelector("td.tot"); if (f && td) td.textContent = fR((f.vested || 0) + (f.savings || 0) + (f.retirement || 0)); });
    if ((el = $("live-maxcash"))) {
      var mc = c.funds.reduce(function (s, f) { return s + R.cashableAtRetirement(f, window.TAX_YEARS[c.taxYear]).max; }, 0), pe = c.funds.reduce(function (s, f) { return s + R.preRetirementEligible(f); }, 0);
      el.textContent = t("maxCashNote", { v: fR(mc), w: fR(pe) });
    }
    if ((el = $("live-score"))) { var raw = premiumRaw(c), pv = part2Of(c); el.textContent = fP(pv, 1) + T(" a year") + (raw > pv + 1e-9 ? T(" (capped at ") + fP(window.PREMIUM_QUESTIONNAIRE.max, 0) + ")" : raw < pv - 1e-9 ? T(" (cannot go below 0%)") : ""); }
    window.PREMIUM_QUESTIONNAIRE.items.forEach(function (it) { var e3 = $("pqv-" + it.id); if (e3 && c.premium.weights) e3.textContent = (it.group === "minus" ? "−" : "+") + fP(c.premium.weights[it.id], 1); });
    var rt = R.potRates(c, 0);
    if ((el = $("live-draw"))) {
      var tbL = R.indexedTable(window.TAX_YEARS[c.taxYear], c.assumptions.bracketIndexation, c.client.yearsToRetirement || 0, false), gI = c.income.growth != null ? c.income.growth : c.assumptions.inflation, yr = c.client.yearsToRetirement || 0;
      var needY = (c.income.need || 0) * Math.pow(1 + gI, yr), othY = (c.income.other || 0) * Math.pow(1 + gI, yr), ageR = c.client.age + yr;
      var oAfter = othY - R.incomeTax(othY, ageR, tbL);
      el.innerHTML = fR(Math.max(needY - oAfter, 0)) + (othY > 0 ? '<div class="tip">' + fR(needY) + " − " + fR(othY) + T(" other income after ") + fR(othY - oAfter) + T(" tax") + "</div>" : "");
    }
    var p2n = part2Of(c);
    if ((el = $("live-comp"))) el.value = String(+((c.assumptions.growth - p2n) * 100).toFixed(2)).replace(".", S.lang === "af" ? "," : ".");
    if ((el = $("live-rates"))) el.textContent = growthLine();
  }

  /* ---------- result pages ---------- */
  function noRes() {
    var h = '<div class="card">' + t("noResults") + "</div>";
    (S.msgs || []).forEach(function (m) { h += '<div class="' + (m.block ? "err" : "warn") + (m.adv ? " adv-only" : "") + '">' + esc(m.en) + "</div>"; });
    return h;
  }
  function sameStrategy(a, b) { return Math.abs((a.presFrac || 0) - (b.presFrac || 0)) < 1e-9 && Math.abs((a.cash || 0) - (b.cash || 0)) < 0.5 && JSON.stringify(a.rule) === JSON.stringify(b.rule); }
  function viewLabel() { return t("view_" + S.res.view); }
  function beSentence() {
    var bo = betterOff(), p = S.c.premium.part2;
    if (sameStrategy(S.res.all.A.strategy, S.res.all.C.strategy) || bo == null || p < 0.0005) return "";
    return bo === 0 ? L("You are better off with the optimised result even without this premium.", "U is selfs sonder hierdie premie beter af met die geoptimeerde resultaat.")
      : bo >= p - 1e-9 ? L("The optimised result needs this full premium: at a lower one you would be better off with " + (showB() ? "one of the other columns" : diffB() ? "a smaller withdrawal" : "no withdrawal") + ".", "Die geoptimeerde resultaat het hierdie volle premie nodig: teen 'n laer een sou u " + (showB() ? "met een van die ander kolomme" : diffB() ? "met 'n kleiner onttrekking" : "sonder 'n onttrekking") + " beter af wees.")
      : L("You are better off at any premium from about " + fP(bo, 1) + " a year.", "U is beter af teen enige premie vanaf ongeveer " + fP(bo, 1) + " per jaar.");
  }
  /* Recommendation steps (v0.7.1): fund by fund, in the order the client acts, naming the tax table. */
  function fundTitle(f) { return esc(fundName(f)); }
  function ruleTxt(rule, base) { return R.ruleLabel(rule, base)[S.lang === "af" ? "af" : "en"].replace(/^./, function (x) { return x.toLowerCase(); }).replace(" from the living annuity", "").replace(" uit die lewende annuïteit", ""); }
  var LUMP_AF = { "Pre-retirement withdrawal": "Onttrekking voor aftrede", "Severance package": "Skeidingspakket", "Cash at retirement (⅓ / savings component)": "Onttrekking by aftrede (⅓ / spaarkomponent)", "withdrawal": "onttrekking", "retirement": "aftrede", "retirement/severance": "aftrede / skeiding" };
  function lumpName(x) { if (S.lang !== "af") return x === "Cash at retirement (⅓ / savings component)" ? "Withdrawal at retirement (⅓ / savings component)" : x; var m = /^Living annuity commuted in year (\d+)/.exec(x); return m ? "Lewende annuïteit in kontant uitbetaal in jaar " + m[1] : LUMP_AF[x] || x; }
  function planWords(c, r) {
    var s = r.strategy, items = [], base = window.TAX_YEARS[c.taxYear], lumps = r.lumps, af = S.lang === "af";
    var pres = lumps.filter(function (l) { return l.what === "Pre-retirement withdrawal"; })[0];
    var cashL = lumps.filter(function (l) { return /Cash at retirement/.test(l.what); })[0];
    if (pres) {
      var P0 = R.prepare(c), elig = P0.eligiblePre;
      c.funds.forEach(function (f) {
        var pe = R.preRetirementEligible(f); if (!(pe > 0) || !(elig > 0)) return;
        var share = pres.amount * pe / elig, rest = (f.vested || 0) + (f.savings || 0) + (f.retirement || 0) - share;
        if (share < 1) return;
        if (f.kind === "preservation") items.push(af
          ? "Neem, voordat u uit die fonds aftree, die eenmalige onttrekking voor aftrede van <b>" + fR(share) + "</b> uit die bewaringsfonds" + (fundName(f) === t("k_preservation") ? "" : " (" + fundTitle(f) + ")") + "."
          : "Before you retire from the fund, take the once-off pre-retirement withdrawal of <b>" + fR(share) + "</b> from the preservation fund" + (fundName(f) === t("k_preservation") ? "" : " (" + fundTitle(f) + ")") + ".");
        else items.push(af
          ? "Wanneer u die werkgewer verlaat, neem <b>" + fR(share) + "</b> in kontant uit die " + fundTitle(f) + " — direk uit die fonds, of, as die fondsreëls dit vereis, deur eers na 'n bewaringsfonds oor te dra en die eenmalige onttrekking daaruit te neem — en dra die res (" + fR(Math.max(rest, 0)) + ") na 'n bewaringsfonds oor. Doen hierdie beplanning voordat u bedank: ná aftrede is die onttrekking nie meer moontlik nie."
          : "When you leave your employer, take <b>" + fR(share) + "</b> in cash from the " + fundTitle(f) + " — directly from the fund or, if its rules require it, by first transferring to a preservation fund and taking the once-off withdrawal from there — and transfer the rest (" + fR(Math.max(rest, 0)) + ") to a preservation fund. Plan this before you resign: once you retire from the fund, the withdrawal is no longer possible.");
      });
      var used = Math.min(pres.amount, Math.max(550000 - pres.earlier, 0)), left0 = Math.max(550000 - pres.earlier, 0);
      items.push((pres.tax > 0 ? T("The withdrawal is taxed ") + fR(pres.tax) + T(" on the withdrawal table.") : T("The withdrawal is tax-free on the withdrawal table.")) + T(" Because SARS adds all lump sums together, ") + (left0 > 0 && used >= left0 - 0.5 ? T("this uses up all of the R 550 000 that would otherwise be tax-free at retirement") + (left0 < 550000 ? " (R" + grp(left0) + T(" was still left)") : "") + "." : T("this uses ") + fR(used) + T(" of the R 550 000 that would otherwise be tax-free at retirement.")));
    }
    var prior = (c.earlier.retirement || 0) + (c.earlier.withdrawal || 0) + (c.severanceNow || 0) + (pres ? pres.amount : 0);
    var taxFreeLeft = Math.max(550000 - prior, 0);
    var fa = (r.fundsAtRet || []).filter(function (f) { return f.total > 0.5; });
    var names = fa.map(function (f) { return fundTitle(f); });
    var from = names.length ? (af ? "Tree by aftrede uit " + names.join(af ? " en " : " and ") + " af en neem " : "At retirement, retire from " + names.join(" and ") + " and take ") : (af ? "Neem " : "Take ");
    var split = "";
    if (cashL && fa.length > 1 && r.maxCash > 0) split = " (" + fa.filter(function (f) { return f.cashable > 0.5; }).map(function (f) { return fR(cashL.amount * f.cashable / r.maxCash) + (af ? " uit " : " from ") + fundTitle(f); }).join(", ") + ")";
    if (!cashL && !names.length && !pres) { items.push(L("<b>", "<b>") + cap(ruleTxt(s.rule, base)) + L("</b> from your living annuity.", "</b> uit u lewende annuïteit.")); if ((r.rows || []).some(function (y) { return y.surplusInvested > 1; })) items.push(L("Invest the income you do not need as voluntary funds.", "Belê die inkomste wat u nie nodig het nie as vrywillige fondse.")); return items; }
    if (!cashL) items.push(af ? (names.length ? "Tree by aftrede uit " + names.join(" en ") + " af, neem <b>geen kontant</b> nie en dra al u aftreefondse na 'n lewende annuïteit oor." : "Neem <b>geen kontant</b> by aftrede nie; dra al u aftreefondse na 'n lewende annuïteit oor.")
      : (names.length ? "At retirement, retire from " + names.join(" and ") + ", take <b>no cash</b>, and transfer all your retirement funds to a living annuity." : "Take <b>no cash</b> at retirement; transfer all your retirement funds to a living annuity."));
    else if (cashL.tax < 0.5 && Math.abs(cashL.amount - taxFreeLeft) < 1) items.push(from + "<b>" + fR(cashL.amount) + "</b>" + split + (af ? " as u onttrekking by aftrede (belastingvry)." : " as your retirement withdrawal (tax-free)."));
    else items.push(from + "<b>" + fR(cashL.amount) + "</b>" + split + (af ? " as u onttrekking by aftrede (belasting " : " as your retirement withdrawal (tax ") + fR(cashL.tax) + (af ? ", aftreetabel)." : ", retirement table)."));
    items.push(L("Transfer the rest (", "Dra die res (") + fR(r.start.la) + L(") to the living annuity, and <b>", ") na die lewende annuïteit oor, en <b>") + R.ruleLabel(s.rule, base)[af ? "af" : "en"].replace(/^./, function (x) { return x.toLowerCase(); }).replace(T(" from the living annuity"), "").replace(T(" uit die lewende annuïteit"), "") + "</b>.");
    var surplus = (r.rows || []).some(function (y) { return y.surplusInvested > 1; });
    if (surplus) items[items.length - 1] += " " + (L("Invest the income you do not need as voluntary funds.", "Belê die inkomste wat u nie nodig het nie as vrywillige fondse."));
    return items;
  }
  function planShort(r) {
    var base = window.TAX_YEARS[S.c.taxYear], parts = [];
    if (r.presAmount > 0) parts.push(L("pre-retirement withdrawal " + fR(r.presAmount), "onttrekking voor aftrede " + fR(r.presAmount)));
    parts.push(r.cashTaken > 0 ? L("retirement withdrawal " + fR(r.cashTaken), "onttrekking by aftrede " + fR(r.cashTaken)) : L("no retirement withdrawal", "geen onttrekking by aftrede nie"));
    parts.push(R.ruleLabel(r.strategy.rule, base)[S.lang === "af" ? "af" : "en"].replace(/^Draw /, "draw ").replace(/^Trek /, "trek ").replace(T(" from the living annuity"), "").replace(/ each year$/, ""));
    return parts.join(", ");
  }
  function sensHtml() {
    var res = S.res, c = S.c, h = '<div class="card"><h3 style="margin-top:0">' + t("sensTitle") + "</h3>";
    if (!res.sens) return h + '<p class="note">' + t("sensCalc") + "</p></div>";
    return h + sensTable(false) + "</div>";
  }
  /* v1.0.4: short test of the assumptions (screen and report section 7). The premium at 0.5% and brackets at 4% are left out, unless the result does not hold there. */
  function sensTable(forReport) {
    var rows = S.res.sens, has1 = rows.some(function (r) { return r.id === "prem1"; });
    rows = rows.filter(function (r) { return !r.baseHolds || !(r.id === "idx4" || (r.id === "prem05" && has1)); });
    return "<p>" + L("We consider our assumptions the most reasonable for your plan. Actual figures will differ over the years, so we also tested the result with other assumptions.", "Ons beskou ons aannames as die redelikste vir u plan. Werklike syfers sal oor die jare verskil, daarom het ons die resultaat ook met ander aannames getoets.") + "</p>" +
      '<table class="' + (forReport ? "rp-t" : "t") + '"><tr>' + t("sensCols").map(function (x, i) { return "<th" + (i < 1 ? ' class="l"' : "") + ">" + x + "</th>"; }).join("") + "</tr>" + rows.map(function (r) {
        return "<tr" + (r.id === "base" ? ' class="' + (forReport ? "rp-best" : "best") + '"' : "") + '><td class="l">' + t("sens_" + r.id, { i: fP(r.idx, 1), p: fP(r.prem, 1) }) + '</td><td class="' + (forReport ? "" : r.baseHolds ? "ok" : "no") + '">' + (r.baseHolds ? t("yes") : t("no")) + "</td><td>" + fM(r.baseMinusA) + "</td></tr>";
      }).join("") + "</table><p>" + verdictText(S.res) + "</p>";
  }
  function rulesHtml(forReport) {
    var c = S.c, res = S.res, A = res.all.A, C = res.all.C, P = res.all.prep, fs = A.fundsAtRet, tot = { v: 0, s: 0, r: 0, m: 0 };
    if (!fs.length) return "";
    var dates = c.funds.map(function (f) { return f.statementDate; }).filter(function (d) { return d; });
    var dTxt = dates.length ? T(" (statements dated ") + esc(dates.filter(function (d, i) { return dates.indexOf(d) === i; }).join(", ")) + ")" : "";
    var h = (forReport ? "<h3>" : '<div class="card"><h3 style="margin-top:0">') + t("rulesTitle") + "</h3>" + '<table class="' + (forReport ? "rp-t" : "t") + '"><tr>' + t("rulesCols").map(function (x, i) { return "<th" + (i === 0 ? ' class="l"' : "") + ">" + x + "</th>"; }).join("") + "</tr>";
    fs.forEach(function (f) { tot.v += f.vested; tot.s += f.savings; tot.r += f.retirement; tot.m += f.cashable; h += '<tr><td class="l">' + esc(fundName(f)) + (f.deMinimis ? " *" : "") + "</td><td>" + fR(f.vested) + "</td><td>" + fR(f.savings) + "</td><td>" + fR(f.retirement) + "</td><td>" + fR(f.cashable) + "</td></tr>"; });
    h += T('<tr class="sub"><td class="l">Total</td><td>') + fR(tot.v) + "</td><td>" + fR(tot.s) + "</td><td>" + fR(tot.r) + "</td><td>" + fR(tot.m) + "</td></tr></table>";
    var notes = [t("rulesAtRet", { d: P.ytr > 0 ? " (in " + P.ytr + T(" years, grown at the assumed return)") : "" })];
    fs.filter(function (f) { return f.deMinimis; }).forEach(function (f) { notes.push("* " + t("rulesDeMin", { f: esc(fundName(f)) })); });
    var contrib = c.funds.reduce(function (s, f) { return s + (P.ytr > 0 ? f.contribution || 0 : 0); }, 0);
    if (contrib > 0) notes.push(t("rulesContrib", { v: fR(contrib) }));
    if (tot.r > 0) notes.push(t("rulesRetire", { v: fM(tot.r) }));
    if (res.noLimitDone && res.noLimit) { var more = res.noLimit.cash - (C.cashTaken + C.presAmount); notes.push(more > 1000 ? "<b>" + t("rulesNoLimit", { v: fR(more) }) + "</b>" : t("rulesNoEffect")); }
    if (forReport) notes.push(t("stmtNote", { d: dTxt }));
    h += notes.map(function (n) { return '<p class="' + (forReport ? "rp-small" : "note") + '">' + n + "</p>"; }).join("");
    return h + (forReport ? "" : "</div>");
  }
  function verdictText(res) {
    var rows = res.sens, idxOK = rows.filter(function (r) { return /^idx/.test(r.id); }).every(function (r) { return r.baseHolds; });
    if (sameStrategy(res.all.A.strategy, res.all.C.strategy)) return L("The optimised result is to make no withdrawal.", "Die geoptimeerde resultaat is om geen onttrekking te maak nie.");
    return L("The optimised result takes both the tax and the benefits of voluntary funds into account.", "Die geoptimeerde resultaat neem sowel die belasting as die voordele van vrywillige fondse in ag.") + " " + (idxOK ? L("It holds whether tax brackets rise by 2% a year or with inflation.", "Dit geld of belastingskale met 2% per jaar of met inflasie styg.") : L("It also depends on how fast tax brackets rise: in at least one of these cases Column B would not be better than Column A.", "Dit hang ook daarvan af hoe vinnig belastingskale styg: in ten minste een van hierdie gevalle sou Kolom B nie beter as Kolom A wees nie."));
  }
  function fundName(f) { var l = String(f.label || "").trim(); return !l || l === I18N.en["k_" + f.kind] ? t("k_" + f.kind) : l; }
  function growthLine() {
    var c = S.c, p = c.premium.part2 != null ? c.premium.part2 : part2Of(c), rt = R.potRates(c, p);
    return L("Voluntary funds grow at " + fP(rt.wrapper, 1) + " per annum after fees. Compulsory funds (retirement funds and living annuities) grow at " + fP(rt.la, 1) + " per annum: the same " + fP(rt.wrapper, 1) + " less the premium of " + fP(p, 1) + ". Cash in the money market earns " + fP(rt.reserve, 1) + ".",
      "Vrywillige fondse groei teen " + fP(rt.wrapper, 1) + " per jaar ná fooie. Verpligte fondse (aftreefondse en lewende annuïteite) groei teen " + fP(rt.la, 1) + " per jaar: dieselfde " + fP(rt.wrapper, 1) + " min die premie van " + fP(p, 1) + ". Kontant in die geldmark verdien " + fP(rt.reserve, 1) + ".");
  }
  function riskHtml() {
    var rr = S.c.reserveRule, n = rr.type === "pct" ? fP(rr.pct, 0) + T(" of voluntary money, i.e. some") : rr.type === "keep" ? T("the existing") : String(rr.years).replace(".", S.lang === "af" ? "," : ".");
    return '<div class="card"><h3 style="margin-top:0">' + t("riskTitle") + "</h3><p>" + t("riskNote", { n: n }) + "</p></div>";
  }
  PAGES.rec = function () {
    if (!S.res) return noRes();
    var c = S.c, h = "<h2>" + T("1. The optimised result") + "</h2><p class=\"note\">" + t("recFor") + " <b>" + esc(c.client.name || "—") + "</b> · " + L("period of " + yrsTxt(periodN()), "tydperk van " + yrsTxt(periodN())) + " · " + viewLabel() + " · " + t("taxYear") + " " + c.taxYear + "</p>";
    (S.msgs || []).forEach(function (m) { h += '<div class="warn' + (m.adv ? " adv-only" : "") + '">' + esc(m.en) + "</div>"; });
    h += shortfallHtml(false) + recHtml(false) + rulesHtml(false) + sensHtml() + riskHtml();
    var d = document.createElement("div"); d.className = "doc"; d.innerHTML = h + adviserNote() + '<p class="note">' + t("disclaimer") + "</p>"; numberDoc(d, 1);
    return d.outerHTML;
  };
  /* Why: first the benefits of voluntary funds and the premium, then the tax, with the bracket detail last. */
  function whyBenefits() {
    var c = S.c, Q = window.PREMIUM_QUESTIONNAIRE, ans = Q.items.filter(function (it) { return c.premium.answers[it.id]; }), pw = c.premium.weights || {};
    return "<p>" + L("Voluntary funds offer benefits that money in a living annuity does not:", "Vrywillige fondse bied voordele wat geld in 'n lewende annuïteit nie bied nie:") + "</p><ul>" + t("premReasons").map(function (r) { return "<li>" + esc(r) + "</li>"; }).join("") + "</ul><p>" + t("premIntro") + "</p><p>" +
      (ans.length ? L("For you we used a premium of <b>" + fP(c.premium.part2, 1) + " a year</b>, made up as follows:", "Vir u het ons 'n premie van <b>" + fP(c.premium.part2, 1) + " per jaar</b> gebruik, wat soos volg saamgestel is:") + "</p><ul>" + ans.map(function (it) { return "<li>" + esc((it[S.lang] || it.en).split(" — ")[0]) + ": " + (it.group === "minus" ? "−" : "+") + fP(pw[it.id] != null ? pw[it.id] : it.value, 1) + "</li>"; }).join("") + "</ul>" : L("For you we used no premium.", "Vir u het ons geen premie gebruik nie.") + "</p>") +
      "<p><b>" + growthLine() + "</b></p>";
  }
  function whyTax() {
    return "<p>" + L("Money in a living annuity grows tax-free, but every rand you draw from it is taxed as income, as in the case of your salary. The tax is therefore postponed, not avoided. With a withdrawal you pay lump sum tax once; after that only capital gains tax applies, and only on the gain part of what you draw, while the interest on your money-market cash is taxed every year.", "Geld in 'n lewende annuïteit groei belastingvry, maar elke rand wat u daaruit trek, word as inkomste belas, soos in die geval van u salaris. Die belasting word dus uitgestel, nie vermy nie. Met 'n onttrekking betaal u een keer enkelbedragbelasting; daarna geld net kapitaalwinsbelasting, en net op die winsdeel van wat u trek, terwyl die rente op u geldmarkkontant elke jaar belas word.") + "</p><p>" + twoWithdrawals() + "</p><p>" + taxNowLater().text + "</p>";
  }
  /* The two kinds of withdrawal, each on its own tax table (v1.0.1): explained once, in section 2. */
  function twoWithdrawals() {
    var fr = fR(window.TAX_YEARS[S.c.taxYear].lumpRetirement[1][0]);
    return L("There are two kinds of withdrawal, and they are taxed differently. A <b>pre-retirement withdrawal</b> is once-off: it is taken from a preservation fund before you retire from it, or from an employer's fund when you leave, and is taxed on the withdrawal table. A <b>retirement withdrawal</b>, normally up to ⅓, is taken when you retire from the fund and is taxed on the retirement table, where the first " + fr + " is tax-free. SARS adds all your lump sums together, so the one affects the tax on the other. The optimiser tests both together, each on its own table.",
      "Daar is twee soorte onttrekkings, en hulle word verskillend belas. 'n <b>Onttrekking voor aftrede</b> is eenmalig: dit word uit 'n bewaringsfonds geneem voordat u daaruit aftree, of uit 'n werkgewersfonds wanneer u die werkgewer verlaat, en word volgens die onttrekkingstabel belas. 'n <b>Onttrekking by aftrede</b>, gewoonlik tot ⅓, word geneem wanneer u uit die fonds aftree en word volgens die aftreetabel belas, waar die eerste " + fr + " belastingvry is. SARS tel al u enkelbedrae bymekaar, dus beïnvloed die een die belasting op die ander. Die optimeerder toets albei saam, elk volgens sy eie tabel.");
  }
  function whyBrackets(rep) {
    var c = S.c, rt = R.potRates(c, c.premium.part2), realG = (1 + rt.la) / (1 + c.assumptions.inflation) - 1, d1 = R.project(c, R.pathA(c), { prep: S.res.all.prep, detail: true }).rows[0].laRate;
    return "<p>" + L("Tax brackets are assumed to rise by " + fP(c.assumptions.bracketIndexation, 1) + " a year (the tax bracket adjustment), while your cost of living rises by " + fP(c.assumptions.inflation, 1) + ". If your income keeps up with it, it therefore moves into higher tax brackets over the years.", "Daar word aanvaar dat belastingskale met " + fP(c.assumptions.bracketIndexation, 1) + " per jaar styg (die belastingskaal-aanpassing), terwyl u lewenskoste met " + fP(c.assumptions.inflation, 1) + " styg. As u inkomste daarmee tred hou, skuif dit dus oor die jare in hoër belastingskale in.") + " " + (d1 > 0 ? t(d1 < realG ? "drawTestYes" : "drawTestNo", { d: fP(d1, 1), g: fP(realG, 1) }) : "") + "</p>" + (rep ? "<p>" + (drawText() ? drawText() + "</p><p>" : "") + incomeMixText() + "</p>" + '<div class="rp-chart">' + bracketChart(290) + '</div><div class="rp-chart">' + avgRateChart(165) + "</div>" : bracketChart() + avgRateChart());
  }
  PAGES.why = function () {
    if (!S.res) return noRes();
    var P = S.res.all.prep, d = document.createElement("div"), rc = S.res.reserveCost;
    function card(ti, body) { return '<div class="card"><h3>' + ti + "</h3>" + body + "</div>"; }
    if (!S.curve) { premiumCurve(); }
    d.className = "doc";
    d.innerHTML = "<h2>" + T("2. Reasons for this result") + "</h2>" + card(L("The benefits of voluntary funds", "Die voordele van vrywillige fondse"), whyBenefits() + '<div id="curve" class="doc-chart">' + curveHtml() + "</div>") + card(L("The tax", "Die belasting"), whyTax()) +
      card(L("Your income and the tax brackets", "U inkomste en die belastingskale"), whyBrackets(false)) + card(t("reserveCost"), "<p>" + t("reserveCostText", { v: fM(rc), n: P.N }) + "</p>");
    numberDoc(d, 2);
    return d.outerHTML;
  };
  /* Income against the tax brackets, in real terms: the brackets shrink in real terms when they
     rise more slowly than inflation, so the same real income climbs into higher brackets. */
  function bracketChart(h) {
    var ri = R.realInflation(S.c), rd = function (r) { return Math.pow(1 + ri, r.taxYearIndex + 0.5); };
    var all = S.res.all, N = all.prep.N, A = all.A.rows.slice(0, N), C = all.C.rows.slice(0, N), xs = A.map(function (r) { return r.year; });
    var top = Math.max.apply(null, A.map(function (r) { return r.taxableC / rd(r); }).concat(C.map(function (r) { return r.taxableC / rd(r); })));
    var ymax = niceMax(top * 1.08), base = window.TAX_YEARS[S.c.taxYear], series = [];
    base.brackets.forEach(function (b, k) {
      if (k === 0) return;
      var data = A.map(function (r) { return r.bracketFloors[k] / rd(r); });
      if (data[data.length - 1] > ymax && data[0] > ymax) return;
      series.push({ name: "", label: fP(b[1], 0) + T(" from here"), color: "#b9ad97", w: 1, dash: "4 3", data: data.map(function (v) { return v <= ymax ? v : null; }), noLegend: true });
    });
    series.push({ name: L("Tax-free threshold", "Belastingvrye drempel"), label: T("no tax below this"), color: "#2f6b3a", w: 1.5, dash: "2 3", data: A.map(function (r) { return r.threshold / rd(r); }) });
    series.push({ name: t("A") + T(": taxable income"), color: "#36274E", data: A.map(function (r) { return r.taxableC / rd(r); }) });
    series.push({ name: t("C") + T(": taxable income"), color: "#C9A53A", w: 3, data: C.map(function (r) { return r.taxableC / rd(r); }) });
    return lineChart({ title: T("Your taxable income and the tax brackets (in real terms)"), x: xs, xTitle: L("Year", "Jaar"), h: h || 360, ymin: 0, ymax: ymax, yFmt: fAx, series: series }) +
      '<p class="note">' + L("Dashed lines show where each tax rate starts. When your income line crosses a dashed line, your tax rate goes up.", "Stippellyne toon waar elke belastingkoers begin. Wanneer u inkomstelyn 'n stippellyn kruis, styg u belastingkoers.") + "</p>";
  }
  function avgRateChart(h) {
    var all = S.res.all, N = all.prep.N, f = function (r) { return r.taxableC > 0 ? r.taxClient / r.taxableC : 0; }, g = function (k) { return all[k].rows.slice(0, N).map(f); };
    return lineChart({ title: T("Average tax rate on the client's income"), x: all.A.rows.slice(0, N).map(function (r) { return r.year; }), xTitle: L("Year", "Jaar"), h: h || 220, ymin: 0, yFmt: function (v) { return fP(v, 0); },
      series: [{ name: t("A"), color: "#36274E", data: g("A") }, { name: t("C"), color: "#C9A53A", w: 3, data: g("C") }].concat(showB() ? [{ name: t("B"), color: "#8B6B4A", dash: "6 4", data: g("B") }] : []) });
  }
  function taxNowLater() {
    var c = S.c, all = S.res.all, A = all.A, C = all.C, n = all.prep.N, view = S.res.view, a1 = A.rows[0], c1 = C.rows[0], aRows = A.rows.slice(0, n);
    // Real cost of drawing more from the living annuity: extra tax ÷ extra LA income (rebates and thresholds included)
    var extra = c1.laIncome - a1.laIncome, nowRate = extra > 1000 ? Math.max(c1.taxClient - a1.taxClient, 0) / extra : a1.effMarginal;
    var moved = wTotal(C), lumpRate = moved > 0 ? upfront(C) / moved : null, from = Math.min(9, n - 1);
    var later = aRows.slice(from), laterRate = later.reduce(function (s, r) { return s + r.effMarginal; }, 0) / later.length;
    var e = A.end, endRate = view === "wifeKeeps" ? e.wifeAvgRate : view === "wifeCash" ? e.herLumpTax / e.la : view === "hisCash" ? e.hisLumpTax / e.la : null;
    var parts = [];
    if (lumpRate != null) parts.push(lumpRate > 0.005 ? L("the withdrawal is taxed at about " + fP(lumpRate, 0) + " on average", "die onttrekking word gemiddeld teen ongeveer " + fP(lumpRate, 0) + " belas") : L("the withdrawal is tax-free", "die onttrekking is belastingvry"));
    if (extra > 1000) parts.push(L("the extra income drawn from the living annuity is taxed at about " + fP(nowRate, 0), "die ekstra inkomste uit die lewende annuïteit word teen ongeveer " + fP(nowRate, 0) + " belas"));
    if (!parts.length) parts.push(L("extra income is taxed at about " + fP(nowRate, 0), "ekstra inkomste word teen ongeveer " + fP(nowRate, 0) + " belas"));
    var nowTxt = L("Now: ", "Nou: ") + parts.join("; ") + ".";
    var laterTxt = L("Later, with no withdrawal: extra income from the living annuity is taxed at about " + fP(laterRate, 0) + " from year " + (from + 1), "Later, sonder 'n onttrekking: ekstra inkomste uit die lewende annuïteit word vanaf jaar " + (from + 1) + " teen ongeveer " + fP(laterRate, 0) + " belas") +
      (endRate != null && e.la > 1 ? (view === "wifeKeeps" ? L("; when your spouse inherits it and draws an income, at about " + fP(endRate, 0) + " on average", "; wanneer u gade dit erf en 'n inkomste trek, gemiddeld teen ongeveer " + fP(endRate, 0)) : view === "wifeCash" ? L("; when it is paid out as cash after your spouse, at about " + fP(endRate, 0), "; wanneer dit ná u gade in kontant uitbetaal word, teen ongeveer " + fP(endRate, 0)) : L("; when it is paid out as cash on your death, at about " + fP(endRate, 0), "; wanneer dit by u dood in kontant uitbetaal word, teen ongeveer " + fP(endRate, 0))) : "") + ".";
    // Split the advantage over Column A (future rands, end of the period) into a tax part (the same plan with no premium) and a premium part.
    var P = all.prep;
    var total = C.end.value - A.end.value;
    var taxPart = R.sameWithdrawal(c, C.strategy, P, 0).end.value - R.columnA(c, P, 0).end.value;
    var premPart = total - taxPart, share = total > 0 ? taxPart / total : 0, driver, drv = "";
    if (total <= 0) driver = "none";
    else {
      driver = share >= 0.6 ? "tax" : share >= 0.3 ? "both" : "premium";
      drv = L("After " + yrsTxt(P.N) + " the optimised result is projected to be worth " + fM(total) + " more than no withdrawal. This is the result of the net tax effect and the growth premium of voluntary funds together.", "Ná " + yrsTxt(P.N) + " is die geoptimeerde resultaat na verwagting " + fM(total) + " meer werd as geen onttrekking nie. Dit is die resultaat van die netto belastingeffek en die groeipremie van vrywillige fondse saam.");
    }
    return { premOnly: total > 0 && taxPart < 0.05 * total, text: "<b>" + nowTxt + "</b><br><b>" + laterTxt + "</b>" + (drv ? "<br>" + drv : ""), now: nowRate, later: laterRate, driver: driver, taxPart: taxPart, premPart: premPart, total: total };
  }
  /* Tax over the whole plan (v0.7.2, display only), per plan, in real terms: lump-sum tax (now), income tax + CGT up to
     the judging age (including tax on a small living annuity commuted on the way), and tax on what is left in the selected view. */
  function taxOverPlan() {
    var all = S.res.all, o = {};
    ["A", "B", "C"].forEach(function (k) { o[k] = planTax(all[k]); });
    return o;
  }
  function planTax(r) {
    var c = S.c, P = S.res.all.prep, infl = R.realInflation(c), v = S.res.view;
    function real(x, n) { return (x || 0) / Math.pow(1 + infl, n); }
      var e = r.end, q = { now: 0, during: 0 };
      r.lumps.forEach(function (l) {
        if (l.year) { if (l.year <= P.N) q.during += real(l.tax, P.ytr + l.year - 1); }
        else q.now += real(l.tax, l.what === "Pre-retirement withdrawal" ? 0 : P.ytr);
      });
      r.rows.slice(0, P.N).forEach(function (y) { q.during += real(y.taxTotal, y.taxYearIndex + 0.5); });
      q.end = real(v === "wifeKeeps" ? e.wifeLATax + e.wifeCGT : v === "wifeCash" ? e.herLumpTax + e.herDeathCGT : v === "hisCash" ? e.hisLumpTax + e.hisCGT : 0, P.N + P.ytr);
      q.total = q.now + q.during + q.end; q.later = q.during + q.end;
    return q;
  }
  /* ===== v0.8: wording and figures of the recommendation (screen and report section 1) =====
     Internal plan keys are unchanged: A = no withdrawal (Column A), C = optimised withdrawal (Column B of the old T6:
     Column C = compulsory funds / living annuity, Column D = voluntary funds), B = tax-free part only (called "standard advice" before v0.8.5). */
  function L(en, af) { return S.lang === "af" ? af : en; }
  function periodN() { return S.res.all.prep.N; }
  function yrsTxt(n) { return n + (n === 1 ? L(" year", " jaar") : L(" years", " jaar")); }
  function roundAbout(v) { var a = Math.abs(v), s = a >= 1e6 ? 1e5 : a >= 1e5 ? 1e4 : a >= 1e4 ? 1e3 : 100; return Math.round(v / s) * s; }
  function fA(v) { return fR(roundAbout(v)); }   // "about" figures in sentences
  function wTotal(r) { return (r.presAmount || 0) + (r.cashTaken || 0); }
  function wPct(r) {   // withdrawal as % of the retirement funds (only when retiring now; later amounts are in other years' rands)
    var P = S.res.all.prep, f = (r.fundsAtRet || []).reduce(function (s, x) { return s + x.total; }, 0) + (r.presAmount || 0);
    return P.ytr === 0 && f > 0 ? wTotal(r) / f : null;
  }
  function upfront(r) { return Math.max(r.lumpTax - S.res.all.A.lumpTax, 0); }   // tax caused by the withdrawal (a severance package is taxed in every column)
  /* What kind of recommendation is it? draw = nothing can be withdrawn; none; free = only tax-free; withdraw. */
  function recKind() {
    var all = S.res.all, C = all.C, can = all.prep.eligiblePre > 1 || (C.maxCash || 0) > 1 || (all.A.maxCash || 0) > 1;
    return !can ? "draw" : wTotal(C) < 1 ? "none" : upfront(C) < 1 ? "free" : "withdraw";
  }
  /* The lowest premium from which the recommended plan stays ahead of Column A and "Tax-free part only", up to the premium used. */
  function betterOff() {
    var res = S.res; if (res.bo !== undefined) return res.bo;
    var c = S.c, all = res.all, P = all.prep, p0 = Math.round(c.premium.part2 * 1000) / 1000, refs = [all.A, all.B].filter(function (r) { return !sameStrategy(r.strategy, all.C.strategy); });
    res.bo = null;
    if (!refs.length || !all.C.sustainable) return null;
    for (var p = p0; p > -0.0005; p = Math.round((p - 0.001) * 1000) / 1000) {
      var v = R.sameWithdrawal(c, all.C.strategy, P, p).end.value;   // every column draws at its own best rate at every premium
      if (refs.some(function (r) { return (r === all.A ? R.columnA(c, P, p) : R.columnB(c, P, p)).end.value > v + 1; })) break;
      res.bo = Math.max(p, 0);
    }
    return res.bo;
  }
  /* The withdrawal that would be optimal on tax alone (a premium of 0%). */
  function taxOnlyWithdrawal() {
    var res = S.res; if (res.w0 !== undefined) return res.w0;
    return (res.w0 = wTotal(R.optimise(S.c, { part2: 0 })));
  }
  /* The best plan that takes the full ⅓ at retirement: used to explain why more is not recommended. */
  function fullThird() {
    var res = S.res; if (res.ft !== undefined) return res.ft;
    var c = S.c, all = res.all, P = all.prep, best = null; res.ft = null;
    if ((all.A.maxCash || 0) - (all.C.cashTaken || 0) < 1 || all.C.presAmount > 1) return null;
    R.drawdownRules(P.base).forEach(function (rl) { var r = R.project(c, { presFrac: 0, cash: 1e15, rule: rl }, { prep: P }); if (R.better(r, best)) best = r; });
    return (res.ft = best);
  }
  function noW() { return L("with no withdrawal", "sonder 'n onttrekking"); }
  /* The drawdown of a column in words: "17.5% a year", "to the top of the 31% tax bracket", "only what is needed". */
  function drawWords(r, short) {
    var u = r.strategy.rule, b = window.TAX_YEARS[S.c.taxYear].brackets;
    if (r.start.la < 1) return "–";
    if (u.type === "fixed") return short ? fP(u.rate, 1) : L(fP(u.rate, 1) + " a year", fP(u.rate, 1) + " per jaar");
    if (u.type === "bracket") { var k = fP(b[u.k][1], 0); return short ? L("top of " + k + " bracket", "bo-aan " + k + "-skaal") : L("the income up to the top of the " + k + " tax bracket each year", "elke jaar die inkomste tot bo-aan die " + k + "-belastingskaal"); }
    return short ? L("as needed", "soos nodig") : L("only the income you need", "net die inkomste wat u nodig het");
  }
  /* What the optimal drawdown of the optimised result is, why it differs from client to client, and what it is worth. */
  function drawText() {
    var all = S.res.all, C = all.C, nd = all.need, N = all.prep.N, b = window.TAX_YEARS[S.c.taxYear]; if (C.start.la < 1) return "";
    var d = C.end.value - nd.end.value, lo = fP(b.laMin, 1), hi = fP(b.laMax, 1);
    var s = L("The optimiser also tested how much income to draw from the living annuity, from " + lo + " to " + hi + " a year. The optimal income for you, given your tax brackets, other income and voluntary funds, is <b>" + drawWords(C) + "</b>.", "Die optimeerder het ook getoets hoeveel inkomste uit die lewende annuïteit getrek moet word, van " + lo + " tot " + hi + " per jaar. Die optimale inkomste vir u, gegewe u belastingskale, ander inkomste en vrywillige fondse, is <b>" + drawWords(C) + "</b>.");
    if (C.strategy.rule.type !== "need" && C.sustainable === nd.sustainable && d > 1000) s += " " + L("If you drew only the income you need, you would end with " + fM(d) + " less after " + yrsTxt(N) + ".", "As u net die inkomste trek wat u nodig het, sou u ná " + yrsTxt(N) + " met " + fM(d) + " minder eindig.");
    return s;
  }
  function cap(x) { return x.replace(/^./, function (z) { return z.toUpperCase(); }); }
  function benefitWords() {
    var an = S.c.premium.answers, w = [];
    if (an.liquidity) w.push(L("are available in full when you need them", "is ten volle beskikbaar wanneer u dit nodig het"));
    if (an.flexibility) w.push(L("can be invested in anything", "kan in enigiets belê word"));
    if (an.sovereign) w.push(L("can be held outside South Africa", "kan buite Suid-Afrika gehou word"));
    if (an.income) w.push(L("have no limits on the income you draw", "het geen perke op die inkomste wat u trek nie"));
    if (!w.length) return "";
    return L("Voluntary funds ", "Vrywillige fondse ") + (w.length > 1 ? w.slice(0, -1).join(", ") + L(" and ", " en ") + w[w.length - 1] : w[0]) + ".";
  }
  /* v1.0.1: the withdrawals are named separately: pre-retirement (once-off, withdrawal table), retirement (up to ⅓, retirement table), total = both. */
  function preSource() {
    var k = S.c.funds.filter(function (f) { return R.preRetirementEligible(f) > 0; }), ps = k.filter(function (f) { return f.kind === "preservation"; }).length, em = k.length - ps, a = [];
    if (ps) a.push(ps > 1 ? L("your preservation funds", "u bewaringsfondse") : L("your preservation fund", "u bewaringsfonds"));
    if (em) a.push(L("your employer's fund when you leave", "u werkgewer se fonds wanneer u die werkgewer verlaat"));
    return a.join(L(" and ", " en "));
  }
  function thirdWords(r) {   // "the full ⅓", "the full ⅓ of your remaining funds", "the most the law allows", or "" when less
    var max = r.maxCash || 0, tot = (r.fundsAtRet || []).reduce(function (z, f) { return z + f.total; }, 0);
    if (r.cashTaken < max - 1) return "";
    return Math.abs(max - tot / 3) < 1 ? L("the full ⅓", "die volle ⅓") + (r.presAmount > 1 ? L(" of your remaining funds", " van u oorblywende fondse") : "") : L("the most the law allows", "die meeste wat die wet toelaat");
  }
  function lessThird(r) {
    var full = Math.abs((r.maxCash || 0) - (r.fundsAtRet || []).reduce(function (z, f) { return z + f.total; }, 0) / 3) < 1;
    return r.cashTaken > 1 && r.cashTaken < (r.maxCash || 0) - 1 ? (full ? L("the full ⅓", "die volle ⅓") : L("the most the law allows", "die meeste wat die wet toelaat")) + " (" + fR(r.maxCash) + ")" : "";
  }
  function headline() {
    var all = S.res.all, C = all.C, k = recKind(), pc = wPct(C), pre = C.presAmount > 1, third = C.cashTaken > 1, tw = thirdWords(C), amt = "<b>" + fR(wTotal(C)) + "</b>";
    if (k === "withdraw" || k === "free") {
      var tot = (C.fundsAtRet || []).reduce(function (z, f) { return z + f.total; }, 0) + (C.presAmount || 0), opt = C.sustainable && !all.simpler && !all.minFree;
      var x = pc != null ? L("<b>" + fP(pc, 1) + "</b> of your retirement funds (" + amt + " of " + fR(tot) + ")", "<b>" + fP(pc, 1) + "</b> van u aftreefondse (" + amt + " van " + fR(tot) + ")") : amt;
      var nm = pre && third ? L("total withdrawal", "totale onttrekking") : pre ? L("once-off pre-retirement withdrawal", "eenmalige onttrekking voor aftrede") : L("retirement withdrawal", "onttrekking by aftrede");
      var what = pre ? (third ? "" : L(" from " + preSource(), " uit " + preSource())) : k === "free" ? L(", the tax-free part only", ", net die belastingvrye deel") : tw ? ", " + tw : lessThird(C) ? L(", not " + lessThird(C), ", nie " + lessThird(C) + " nie") : "";
      return (opt ? L("According to the optimiser, the optimal " + nm + " in your case is " + x + what + ", to be invested as voluntary funds.", "Volgens die optimeerder is die optimale " + nm + " in u geval " + x + what + ", wat as vrywillige fondse belê word.")
        : L("According to the optimiser, a " + nm + " of " + x + what + (what && !pre ? "," : "") + " is the most suitable in your case, to be invested as voluntary funds.", "Volgens die optimeerder is 'n " + nm + " van " + x + what + (what && !pre ? "," : "") + " in u geval die geskikste, om as vrywillige fondse te belê.")) + L(" The rest stays in compulsory funds.", " Die res bly in verpligte fondse.");
    }
    if (k === "none") return C.rows.slice(0, all.prep.N).some(function (y) { return y.surplusInvested > 1; })
      ? L("According to the optimiser, it is better in your case <b>not to make a withdrawal</b>, but to draw more income from your living annuity than you need and invest the rest as voluntary funds.", "Volgens die optimeerder is dit in u geval beter om <b>geen onttrekking te maak nie</b>, maar meer inkomste uit u lewende annuïteit te trek as wat u nodig het en die res as vrywillige fondse te belê.")
      : L("According to the optimiser, it is better in your case <b>not to make a withdrawal</b>, and to leave all your retirement funds as compulsory funds.", "Volgens die optimeerder is dit in u geval beter om <b>geen onttrekking te maak nie</b>, en al u aftreefondse as verpligte fondse te los.");
    return C.strategy.rule.type === "need" ? L("According to the optimiser, it is best in your case to keep your living annuity as it is and draw only the income you need.", "Volgens die optimeerder is dit in u geval die beste om u lewende annuïteit te hou soos dit is en net die inkomste te trek wat u nodig het.")
      : L("According to the optimiser, it is best in your case to draw more income from your living annuity than you need, and to invest the rest as voluntary funds.", "Volgens die optimeerder is dit in u geval die beste om meer inkomste uit u lewende annuïteit te trek as wat u nodig het, en die res as vrywillige fondse te belê.");
  }
  function adviserSentence() { return L("Your adviser will discuss this result with you and confirm our recommendation, taking your full circumstances into account.", "U adviseur sal hierdie resultaat met u bespreek en ons aanbeveling bevestig, met inagneming van u volle omstandighede."); }
  /* Each withdrawal with its percentage and amount (v1.0.3). Left out when there is only one kind to show. */
  function withdrawTable() {
    var all = S.res.all, C = all.C, pre = C.presAmount > 1, third = C.cashTaken > 1, tw = thirdWords(C), k = recKind();
    if (!(all.prep.eligiblePre > 1 || pre) || !(pre || third)) return "";
    function pct(x) { return fP(x, 1).replace(/[.,]0(?=\s?%)/, ""); }
    var el = S.c.funds.filter(function (f) { return R.preRetirementEligible(f) > 0; }), et = el.reduce(function (z, f) { return z + (f.vested || 0) + (f.savings || 0) + (f.retirement || 0); }, 0), ft = (C.fundsAtRet || []).reduce(function (z, f) { return z + f.total; }, 0), none = L("none", "geen");
    function row(n, sub, p, a, cls) { return "<tr" + (cls ? ' class="tot"' : "") + "><td>" + n + (sub ? "<small>" + sub + "</small>" : "") + "</td><td>" + p + "</td><td>" + fR(a) + "</td></tr>"; }
    var lt = lessThird(C);
    return '<table class="doc-w"><tr><th></th><th>' + L("Percentage", "Persentasie") + "</th><th>" + L("Amount", "Bedrag") + "</th></tr>" +
      row(L("Pre-retirement withdrawal", "Onttrekking voor aftrede"), L("once-off, from " + preSource(), "eenmalig, uit " + preSource()), pre && et > 0 ? pct(C.presAmount / et) + (el.length > 1 ? L(" of these funds", " van hierdie fondse") : L(" of this fund", " van hierdie fonds")) : none, C.presAmount || 0) +
      row(L("Retirement withdrawal", "Onttrekking by aftrede"), !third ? "" : k === "free" ? L("the tax-free part only", "net die belastingvrye deel") : tw || (lt ? L("not " + lt, "nie " + lt + " nie") : ""), third && ft > 0 ? pct(C.cashTaken / ft) + (pre ? L(" of the remaining funds", " van die oorblywende fondse") : L(" of your funds", " van u fondse")) : none, C.cashTaken || 0) +
      (pre && third ? row(L("Total withdrawal", "Totale onttrekking"), "", wPct(C) != null ? pct(wPct(C)) + L(" of all your retirement funds", " van al u aftreefondse") : "", wTotal(C), 1) : "") + "</table>";
  }
  /* Under the headline: what each withdrawal is, or that the pre-retirement withdrawal was tested and is not worth it. */
  function headDetail() {
    var all = S.res.all, C = all.C, P = all.prep, k = recKind(), pre = C.presAmount > 1, third = C.cashTaken > 1, tw = thirdWords(C), h = "";
    var many = S.c.funds.filter(function (f) { return R.preRetirementEligible(f) > 0; }).length > 1;
    var must = L("This must be done before you retire from " + (many ? "those funds" : "that fund") + "; afterwards it is no longer possible.", "Dit moet gedoen word voordat u uit daardie fonds" + (many ? "e" : "") + " aftree; daarna is dit nie meer moontlik nie.");
    if (k === "draw") return "";
    if (pre && third) return withdrawTable() + "<p>" + L("The pre-retirement withdrawal must be done before you retire from " + (many ? "those funds" : "that fund") + "; afterwards it is no longer possible. The two are taxed on different tables and SARS adds them together. The optimiser takes this into account.", "Die onttrekking voor aftrede moet gedoen word voordat u uit daardie fonds" + (many ? "e" : "") + " aftree; daarna is dit nie meer moontlik nie. Die twee word volgens verskillende tabelle belas en SARS tel hulle bymekaar. Die optimeerder neem dit in ag.") + "</p>";
    if (pre) h = must + (C.maxCash > 1 ? " " + L("The optimiser also tested a retirement withdrawal; it is not worth it in your case.", "Die optimeerder het ook 'n onttrekking by aftrede getoets; dit is nie in u geval die moeite werd nie.") : "");
    else {
      if (P.eligiblePre > 1 && C.sustainable) {
        var bp = all.best, gain = bp && bp.presAmount > 1 ? bp.end.value / C.end.value - 1 : 0;
        h += (h ? " " : "") + L("The optimiser also tested a once-off pre-retirement withdrawal from " + preSource() + ". ", "Die optimeerder het ook 'n eenmalige onttrekking voor aftrede uit " + preSource() + " getoets. ") + (gain > 0.001
          ? L("It would add little in your case (" + fP(gain, 1) + "), so we prefer the simpler plan.", "Dit sou in u geval min byvoeg (" + fP(gain, 1) + "), daarom verkies ons die eenvoudiger plan.")
          : L("It is not worth it in your case, because the extra lump sum tax outweighs the benefit.", "Dit is nie in u geval die moeite werd nie, want die ekstra enkelbedragbelasting weeg swaarder as die voordeel."));
      }
    }
    return withdrawTable() + (h ? "<p>" + h + "</p>" : "");
  }
  function testedText() {
    var all = S.res.all, n = all.searchEvaluations || 0, r = n >= 200 ? Math.floor(n / 100) * 100 : Math.floor(n / 10) * 10, k = recKind();
    var s = L("The optimiser tested more than " + grp(r) + " combinations of withdrawals and of income from the living annuity. Every one of them pays you exactly the same income after tax, so that we compare apples with apples.", "Die optimeerder het meer as " + grp(r) + " kombinasies van onttrekkings en van inkomste uit die lewende annuïteit getoets. Elkeen betaal u presies dieselfde inkomste ná belasting, sodat ons appels met appels vergelyk.");
    if (!all.C.sustainable) return L("The optimiser tested more than " + grp(r) + " combinations of withdrawals and income. None of them can pay the income you need for the full " + yrsTxt(all.prep.NS) + (all.minFree ? ". We always include at least the tax-free part: you pay no tax on it, and the money is then available whenever you need it." : "; this one keeps the shortfall smallest."), "Die optimeerder het meer as " + grp(r) + " kombinasies van onttrekkings en inkomste getoets. Geeneen kan die inkomste wat u nodig het vir die volle " + yrsTxt(all.prep.NS) + (all.minFree ? " betaal nie. Ons sluit altyd ten minste die belastingvrye deel in: u betaal geen belasting daarop nie, en die geld is dan beskikbaar wanneer u dit nodig het." : " betaal nie; hierdie een hou die tekort die kleinste."));
    if (all.minFree && all.best.end.value > all.C.end.value + 1) s += " " + L("No withdrawal would end slightly higher (" + fP(all.best.end.value / all.C.end.value - 1, 1) + "), but we always include at least the tax-free part: you pay no tax on it, and the money is then available whenever you need it.", "Geen onttrekking sou effens hoër eindig (" + fP(all.best.end.value / all.C.end.value - 1, 1) + "), maar ons sluit altyd ten minste die belastingvrye deel in: u betaal geen belasting daarop nie, en die geld is dan beskikbaar wanneer u dit nodig het.");
    else if (all.simpler) { var b = all.best, d = (b.end.value - all.C.end.value) / b.end.value; s += " " + L("This plan is within " + fP(Math.ceil(d * 100 - 1e-9) / 100, 0) + " of the optimal one and is simpler, so we prefer it.", "Hierdie plan is binne " + fP(Math.ceil(d * 100 - 1e-9) / 100, 0) + " van die optimale een en is eenvoudiger, daarom verkies ons dit."); }
    else s += " " + L("This is the optimal one for you.", "Hierdie een is vir u die optimale een.");
    if ((k === "free" || k === "none") && fullThird() && !whyNotMore()) s += " " + L("The optimiser also tested larger withdrawals; they are not worth it in your case.", "Die optimeerder het ook groter onttrekkings getoets; dit is nie in u geval die moeite werd nie.");
    return s;
  }
  function getText() {
    var all = S.res.all, P = all.prep, c = S.c, A = all.A, C = all.C, p = c.premium.part2, n = P.N, s = [], same = sameStrategy(A.strategy, C.strategy);
    if (!same) {
      var bw = benefitWords(); if (bw) s.push(bw);
      if (p > 0.0005) s.push(L("To reflect these benefits, we project that voluntary funds grow at a premium of " + fP(p, 1) + " a year above compulsory funds. We consider this a reasonable assumption in your case, and we can adjust it with you.", "Om hierdie voordele te weerspieël, projekteer ons dat vrywillige fondse teen 'n premie van " + fP(p, 1) + " per jaar bo verpligte fondse groei. Ons beskou dit as 'n redelike aanname in u geval, en ons kan dit saam met u aanpas."));
      var bs = beSentence(); if (bs) s.push(bs);
      s.push(L("After " + yrsTxt(n) + " you are projected to end with <b>" + fM(C.end.value) + "</b>, compared to " + fM(A.end.value) + " " + noW() + ".", "Ná " + yrsTxt(n) + " sal u na verwagting met <b>" + fM(C.end.value) + "</b> eindig, in vergelyking met " + fM(A.end.value) + " " + noW() + "."));
      if (C.sustainable && !A.sustainable) s.push(L(cap(noW()) + ", that income would also run short from year " + (A.firstShortYear + 1) + ".", cap(noW()) + " sou die inkomste wat u nodig het, ook vanaf jaar " + (A.firstShortYear + 1) + " kortkom."));
    } else s.push(recKind() === "draw" ? L("According to the optimiser you will end with <b>" + fM(C.end.value) + "</b> after " + yrsTxt(n) + ", with the same income after tax.", "Volgens die optimeerder sal u ná " + yrsTxt(n) + " met <b>" + fM(C.end.value) + "</b> eindig, met dieselfde inkomste ná belasting.") : L("Leaving your retirement funds as compulsory funds pays you the same income after tax, and according to the optimiser you will end with <b>" + fM(C.end.value) + "</b> after " + yrsTxt(n) + ".", "Om u aftreefondse as verpligte fondse te los, betaal u dieselfde inkomste ná belasting, en volgens die optimeerder sal u ná " + yrsTxt(n) + " met <b>" + fM(C.end.value) + "</b> eindig."));
    return s.join(" ");
  }
  /* v1.0.1: the net tax effect = lump sum tax on the withdrawal less the lower tax later (income tax, capital gains tax and the tax on what
     is left at the end), from the same totals as the table. One story: the offset, the net effect, then the benefits of voluntary funds. */
  function fT(v) { var a = Math.abs(v), s = a >= 1e6 ? 1e4 : a >= 1e4 ? 1e3 : 100; return fR(Math.round(a / s) * s); }
  function netTax() {
    var x = taxOverPlan(), up = Math.max(x.C.now - x.A.now, 0), lower = x.A.later - x.C.later, net = lower - up, tot = x.A.total;
    var small = up > 1 ? Math.abs(net) < 0.02 * tot && Math.abs(net) < 0.1 * up : Math.abs(net) < 1000;
    return { up: up, lower: lower, net: net, kind: small ? "neutral" : net > 0 ? "saving" : "cost", endMore: x.C.end > x.A.end + 1 && x.C.during <= x.A.during };
  }
  function costText() {
    var all = S.res.all, P = all.prep, C = all.C, k = recKind(), q = netTax(), p = S.c.premium.part2, up = upfront(C), more = C.end.value - all.A.end.value, s = "", two = C.presAmount > 1 && C.cashTaken > 1;
    if (sameStrategy(all.A.strategy, C.strategy)) return "";
    var lat = fT(Math.abs(q.lower));
    var endMore = more > 1000 ? [" and are projected to end with about " + fA(more) + " more", " en sal na verwagting met ongeveer " + fA(more) + " meer eindig"] : ["", ""];
    if (k !== "withdraw") {
      s = k === "free" ? L("There is no lump sum tax, because the withdrawal falls within your tax-free amount.", "Daar is geen enkelbedragbelasting nie, want die onttrekking val binne u belastingvrye bedrag.") : L("There is no lump sum tax.", "Daar is geen enkelbedragbelasting nie.");
      if (q.kind === "neutral") s += " " + L("Your later tax stays about the same.", "U latere belasting bly ongeveer dieselfde.");
      else s += " " + (q.lower > 0 ? L("Your income tax is projected to be about <b>" + lat + " lower</b>, after capital gains tax.", "U inkomstebelasting sal na verwagting ongeveer <b>" + lat + " laer</b> wees, ná kapitaalwinsbelasting.")
        : L("Your later tax is projected to be about <b>" + lat + " higher</b>" + (q.endMore ? ", because of the tax on what is left at the end" : "") + ".", "U latere belasting sal na verwagting ongeveer <b>" + lat + " hoër</b> wees" + (q.endMore ? ", weens die belasting op wat aan die einde oorbly" : "") + "."));
      return s + " " + (q.lower < 0 && q.kind !== "neutral" ? L("However, you gain the benefits of voluntary funds" + endMore[0] + (S.res.view === "balances" ? "." : more > 1000 ? ", after all tax." : "."), "U kry egter die voordele van vrywillige fondse" + endMore[1] + (S.res.view === "balances" ? "." : more > 1000 ? ", ná alle belasting." : "."))
        : L("You also gain the benefits of voluntary funds.", "U kry ook die voordele van vrywillige fondse."));
    }
    s = L("A withdrawal affects two kinds of tax. Lump sum tax is paid once, on the withdrawal. Your income tax then comes down, because you draw less taxable income from your living annuity and more from voluntary funds, where only the growth is taxed, as capital gains, at a lower rate. This offsets the lump sum tax to a greater or lesser degree, depending on your tax brackets, other income and voluntary funds. The optimiser projects the net effect for you.",
      "'n Onttrekking beïnvloed twee soorte belasting. Enkelbedragbelasting word een keer betaal, op die onttrekking. Daarna daal u inkomstebelasting, want u trek minder belasbare inkomste uit u lewende annuïteit en meer uit vrywillige fondse, waar net die groei belas word, as kapitaalwins, teen 'n laer koers. Dit vergoed in 'n mindere of meerdere mate vir die enkelbedragbelasting, na gelang van u belastingskale, ander inkomste en vrywillige fondse. Die optimeerder projekteer die netto effek vir u.") + " </p><p>";
    var sevE = S.c.severanceNow > 0 && all.A.lumpTax > 1 ? " (over and above the tax on your severance package)" : "", sevA = sevE ? " (bo en behalwe die belasting op u skeidingspakket)" : "";
    if (P.ytr > 0 && Math.abs(up - q.up) > 500) { sevE += ", or about " + fT(q.up) + " in real terms"; sevA += ", of ongeveer " + fT(q.up) + " in reële terme"; }
    s = s.replace(/ <\/p><p>$/, "</p>") + '<table class="doc-w doc-sum"><tr><td>' + L("Lump sum tax on your " + (two ? "total " : "") + "withdrawal" + sevE, "Enkelbedragbelasting op u " + (two ? "totale " : "") + "onttrekking" + sevA) + "</td><td>" + fR(up) + "</td></tr><tr><td>" +
      (q.lower >= 0 ? L("Less: lower income tax over " + yrsTxt(P.N) + ", after capital gains tax", "Min: laer inkomstebelasting oor " + yrsTxt(P.N) + ", ná kapitaalwinsbelasting") : L("Plus: higher later tax over " + yrsTxt(P.N), "Plus: hoër latere belasting oor " + yrsTxt(P.N))) + "</td><td>" + L("about ", "ongeveer ") + fT(Math.abs(q.lower)) + '</td></tr><tr class="tot"><td>' + L("Your net tax effect, in real terms", "U netto belastingeffek, in reële terme") + "</td><td>" +
      (q.kind === "saving" ? L("a saving of about ", "'n besparing van ongeveer ") + fT(q.net) : q.kind === "neutral" ? L("close to neutral", "byna neutraal") : L("a cost of about ", "'n koste van ongeveer ") + fT(Math.abs(q.net))) + "</td></tr></table><p>";
    if (q.kind === "saving") s += L("You also gain the benefits of voluntary funds.", "U kry ook die voordele van vrywillige fondse.");
    else if (q.kind === "neutral") s += L("However, you gain the benefits of voluntary funds" + endMore[0] + ".", "U kry egter die voordele van vrywillige fondse" + endMore[1] + ".");
    else {
      if (more > 1000) s += p > 0.0005 ? L("However, this cost is well worth it: with voluntary funds growing at a premium of " + fP(p, 1) + " a year, you are projected to end with about " + fA(more) + " more", "Hierdie koste is egter die moeite werd: met vrywillige fondse wat teen 'n premie van " + fP(p, 1) + " per jaar groei, sal u na verwagting met ongeveer " + fA(more) + " meer eindig") + (S.res.view === "balances" ? "." : L(", after all tax.", ", ná alle belasting."))
        : L("However, you are projected to end with about " + fA(more) + " more.", "U sal egter na verwagting met ongeveer " + fA(more) + " meer eindig.");
    }
    var be = beYear();
    if (be && be > 0.75 * P.N) s += " " + L("Please note that your break-even point is fairly late, in year " + be + ".", "Let asseblief daarop dat u gelykbreekpunt redelik laat is, in jaar " + be + ".");
    return s;
  }
  function costNote() {
    var all = S.res.all, P = all.prep, q = netTax(); if (sameStrategy(all.A.strategy, all.C.strategy) || (q.kind === "neutral" && q.up < 1)) return "";
    var end = S.c && S.res.view === "balances";
    return L("Compared to no withdrawal, over " + yrsTxt(P.N) + ", after inflation of " + fP(R.realInflation(S.c), 1) + " a year, " + (end ? "without the tax that would still be due on what is left at the end." : "including the tax on what is left at the end."), "In vergelyking met geen onttrekking, oor " + yrsTxt(P.N) + ", ná inflasie van " + fP(R.realInflation(S.c), 1) + " per jaar, " + (end ? "sonder die belasting wat nog betaalbaar sou wees op wat aan die einde oorbly." : "insluitend die belasting op wat aan die einde oorbly."));
  }
  function whyNotMore() {
    var k = recKind(), all = S.res.all, C = all.C, f = k !== "draw" ? fullThird() : null; if (!f || !C.sustainable) return "";
    if (!f.rows || !f.rows.length) f = S.res.ft = R.project(S.c, f.strategy, { prep: all.prep, detail: true });
    var n = all.prep.N, extra = f.cashTaken - C.cashTaken, tax = f.lumpTax - C.lumpTax, p = S.c.premium.part2; if (tax < 1) return "";
    var a = planTax(C), b = planTax(f), back = a.later - b.later, up = b.now - a.now, rate = tax / extra, lr = taxNowLater().later, full = Math.abs(f.cashTaken - (f.fundsAtRet || []).reduce(function (z, x) { return z + x.total; }, 0) / 3) < 1, g = f.end.value / C.end.value - 1, worse = f.end.value <= C.end.value;
    var none = k === "none", some = k === "withdraw", offs = back >= 0.9 * up;
    var s = none ? (worse ? L("In your case, a withdrawal is not to your benefit. ", "In u geval is 'n onttrekking nie tot u voordeel nie. ") : L("In your case, a withdrawal adds little. ", "In u geval voeg 'n onttrekking min by. "))
      : worse ? L("In your case, a larger withdrawal is not to your benefit. ", "In u geval is 'n groter onttrekking nie tot u voordeel nie. ") : offs ? L("In your case, a larger withdrawal makes little difference. ", "In u geval maak 'n groter onttrekking min verskil. ") : L("In your case, a larger withdrawal adds little. ", "In u geval voeg 'n groter onttrekking min by. ");
    s += L("On " + (full ? "the full ⅓" : "the most the law allows") + " (" + fR(f.cashTaken) + ") you would pay " + (some ? "extra " : "") + "lump sum tax of <b>" + fR(tax) + "</b>, ", "Op " + (full ? "die volle ⅓" : "die meeste wat die wet toelaat") + " (" + fR(f.cashTaken) + ") sou u " + (some ? "ekstra " : "") + "enkelbedragbelasting van <b>" + fR(tax) + "</b> betaal, ");
    if (back < 1000) s += L("but your later tax would not be lower", "maar u latere belasting sou nie laer wees nie");
    else if (offs) s += L("and your later tax would be about " + fT(back) + " lower", "en u latere belasting sou ongeveer " + fT(back) + " laer wees");
    else s += L("but your later tax would be only about " + fT(back) + " lower", "maar u latere belasting sou net ongeveer " + fT(back) + " laer wees");
    if (!offs && lr < rate - 0.02) s += lr < 0.18 ? L(", because your income is already taxed at a low rate", ", want u inkomste word reeds teen 'n lae koers belas") : L(", because your income is taxed at a lower rate (" + fP(lr, 0) + ") than the extra withdrawal (" + fP(rate, 0) + ")", ", want u inkomste word teen 'n laer koers (" + fP(lr, 0) + ") as die ekstra onttrekking (" + fP(rate, 0) + ") belas");
    s += ". ";
    if (worse) s += (p > 0.0005 && !offs ? L("The benefits of voluntary funds do not make up for the difference: after ", "Die voordele van vrywillige fondse maak nie op vir die verskil nie: ná ") : offs ? L("However, lump sum tax is paid at the start, and that money no longer grows for you: after ", "Enkelbedragbelasting word egter aan die begin betaal, en daardie geld groei nie meer vir u nie: ná ") : L("After ", "Ná ")) + yrsTxt(n) + L(" you are projected to end with " + fM(f.end.value) + ", instead of " + fM(C.end.value) + ".", " sou u na verwagting met " + fM(f.end.value) + " eindig, in plaas van " + fM(C.end.value) + ".");
    else s += L("After " + yrsTxt(n) + " you are projected to end with only " + fM(f.end.value - C.end.value) + " more (" + fP(g, 1) + "), so we prefer the simpler plan, with " + (some ? "less" : "no") + " lump sum tax.", "Ná " + yrsTxt(n) + " sou u na verwagting met net " + fM(f.end.value - C.end.value) + " meer eindig (" + fP(g, 1) + "), daarom verkies ons die eenvoudiger plan, " + (some ? "met minder" : "sonder") + " enkelbedragbelasting.");
    return s;
  }
  /* How to read the columns (the explanation of the old T6 letter). */
  function columnsText() {
    var rt = R.potRates(S.c, S.c.premium.part2), pc = wPct(S.res.all.C), al = S.res.all, sh = ["A", "B", "C"].every(function (k) { return al[k].sustainable; }) ? ["", ""] : [", for as long as the funds last", ", vir solank as die fondse hou"];
    return L("Column A is no withdrawal: all your retirement funds stay compulsory funds, growing at " + fP(rt.la, 1) + " per annum. Column B is the optimised result" + (pc ? " (" + fP(pc, 1) + " withdrawn)" : "") + ": the total of Column C, your living annuity, and Column D, your voluntary funds, which grow at " + fP(rt.wrapper, 1) + " per annum." + (sh[0] ? " Every column pays the same income after tax" + sh[0] + "." : "") + (showB() ? " The last column withdraws only the tax-free part, as is usually done." : ""),
      "Kolom A is geen onttrekking nie: al u aftreefondse bly verpligte fondse, met 'n groei van " + fP(rt.la, 1) + " per jaar. Kolom B is die geoptimeerde resultaat" + (pc ? " (" + fP(pc, 1) + " onttrek)" : "") + ": die totaal van Kolom C, u lewende annuïteit, en Kolom D, u vrywillige fondse, wat teen " + fP(rt.wrapper, 1) + " per jaar groei." + (sh[1] ? " Elke kolom betaal dieselfde inkomste ná belasting" + sh[1] + "." : "") + (showB() ? " Die laaste kolom onttrek net die belastingvrye deel, soos gewoonlik gedoen word." : ""));
  }
  function columnsTable(forReport) {
    var all = S.res.all, P = all.prep, x = taxOverPlan(), ks = colBtns(), c = S.c, defl = Math.pow(1 + R.realInflation(c), P.N + P.ytr), v = S.res.view;
    function row(lab, f, cls) { return "<tr" + (cls ? ' class="' + (forReport ? "rp-" : "") + cls + '"' : "") + '><td class="l">' + lab + "</td>" + ks.map(function (k) { return "<td>" + f(k) + "</td>"; }).join("") + "</tr>"; }
    var h = '<table class="' + (forReport ? "rp-t rp-cols" : "t cols") + '"><tr><th class="l"></th>' + ks.map(function (k) { var z = t(k).split(": "); return "<th>" + z[0] + (z[1] ? "<small>" + cap(z[1]) + "</small>" : "") + "</th>"; }).join("") + "</tr>";
    function lp(k, re) { return all[k].lumps.filter(function (l) { return !l.year && re.test(l.what); }).reduce(function (z, l) { return z + l.tax; }, 0); }

    if (P.eligiblePre > 1) {
      h += row(L("Pre-retirement withdrawal (once-off)", "Onttrekking voor aftrede (eenmalig)"), function (k) { return fR(all[k].presAmount || 0); });
      h += row(L("lump sum tax on it (withdrawal table)", "enkelbedragbelasting daarop (onttrekkingstabel)"), function (k) { return fR(lp(k, /^Pre-retirement/)); }, "mut");
    }
    h += row(L("Retirement withdrawal (up to ⅓)", "Onttrekking by aftrede (tot ⅓)"), function (k) { return fR(all[k].cashTaken || 0); });
    h += row(L("lump sum tax on it (retirement table)", "enkelbedragbelasting daarop (aftreetabel)"), function (k) { return fR(lp(k, /^Cash at/)); }, "mut");
    if (ks.some(function (k) { return lp(k, /^Severance/) > 1; })) h += row(L("Tax on severance package", "Belasting op skeidingspakket"), function (k) { return fR(lp(k, /^Severance/)); });
    h += row(L("Capital after tax at the start", "Kapitaal ná belasting aan die begin"), function (k) { return fM(all[k].start.total); }, "sub");
    h += row(L("Living annuity (Column C of Column B)", "Lewende annuïteit (Kolom C van Kolom B)"), function (k) { return fM(all[k].start.la); }, "mut");
    h += row(L("Voluntary funds (Column D of Column B)", "Vrywillige fondse (Kolom D van Kolom B)"), function (k) { return fM(all[k].start.total - all[k].start.la); }, "mut");
    h += row(L("<b>Optimal income from the living annuity</b>, a year", "<b>Optimale inkomste uit die lewende annuïteit</b>, per jaar"), function (k) { return "<b>" + drawWords(all[k], true) + "</b>"; });
    h += row(L("Capital after " + yrsTxt(P.N), "Kapitaal ná " + yrsTxt(P.N)), function (k) { return "<b>" + fM(all[k].end.value) + "</b>"; }, "best");
    h += row(L("in real terms", "in reële terme"), function (k) { return fM(all[k].end.value / defl); }, "mut");
    if (!forReport) h += row(L("Tax paid over the " + yrsTxt(P.N) + " *", "Belasting betaal oor die " + yrsTxt(P.N) + " *"), function (k) { return fM(x[k].during); });
    if (!forReport && v !== "balances") h += row(L("Tax on what is left at the end *", "Belasting op wat aan die einde oorbly *"), function (k) { return fM(x[k].end); });
    h += row(L("Total tax, " + (v === "balances" ? "with the lump sum tax *" : "with the lump sum tax and the tax at the end *"), "Totale belasting, " + (v === "balances" ? "met die enkelbedragbelasting *" : "met die enkelbedragbelasting en dié aan die einde *")), function (k) { return "<b>" + fM(x[k].total) + "</b>"; });
    return h + '</table><p class="' + (forReport ? "rp-small" : "note") + '">' + L("* In real terms (after inflation of " + fP(R.realInflation(c), 1) + " a year). The capital at the end is " + (v === "balances" ? "" : "after tax, ") + "valued as: ", "* In reële terme (ná inflasie van " + fP(R.realInflation(c), 1) + " per jaar). Die kapitaal aan die einde is " + (v === "balances" ? "" : "ná belasting, ") + "gewaardeer as: ") + viewLabel() + "." + (v === "balances" ? L(" This view counts no tax on what is left at the end.", " Hierdie waardering tel geen belasting op wat aan die einde oorbly nie.") : "") + "</p>";
  }
  /* When the recommendation is worth more than Column A and "Tax-free part only" (the old "break-even"). */
  function betterOffText(forReport) {
    var all = S.res.all, be = all.breakEven, n = all.prep.N, parts = [];
    if (!be) return "";
    [["A", noW() + L(" (Column A)", " (Kolom A)")], ["B", L("in the column “Tax-free part only”", "in die kolom “Net belastingvrye deel”")]].forEach(function (z) {
      if (sameStrategy(all.C.strategy, all[z[0]].strategy) || (z[0] === "B" && (recKind() === "draw" || !showB()))) return;
      var y = passYear(z[0]);
      parts.push(y ? L("more than " + z[1] + " from year " + y, "meer as " + z[1] + " vanaf jaar " + y) : L("not more than " + z[1] + " within the " + yrsTxt(n), "nie meer as " + z[1] + " binne die " + yrsTxt(n) + " nie"));
    });
    if (!parts.length) return "";
    var y = beYear(), s = L("<b>When you are better off:</b> your capital in Column B is ", "<b>Wanneer u beter af is:</b> u kapitaal in Kolom B is ") + parts.join(L(", and ", ", en ")) + ".";
    if (y && all.C.sustainable) s += y <= 10 ? L(" That is early, so the case for this plan is strong.", " Dit is vroeg, dus is die saak vir hierdie plan sterk.") : y <= 15 ? L(" That is reasonably soon.", " Dit is redelik gou.")
      : L(" The plan needs at least " + y + " years to be worthwhile; over a shorter period, withdrawing only the tax-free part may suit you better.", " Die plan het ten minste " + y + " jaar nodig om die moeite werd te wees; oor 'n korter tydperk kan dit u beter pas om net die belastingvrye deel te onttrek.");
    if (forReport && y) s += L(" See the gold row in section 6.", " Sien die goue reël in afdeling 6.");
    return s;
  }
  /* Notes at the end of the recommendation: what the advice rests on, stated plainly. */
  function noteItems() {
    var all = S.res.all, C = all.C, be = all.breakEven, k = recKind(), c = S.c, o = [], n = all.prep.N;
    if (k === "withdraw" || k === "free") {
      var w0 = c.premium.part2 > 0.0005 && !all.minFree ? taxOnlyWithdrawal() : null, w1 = wTotal(C);
      if (w0 != null && w0 < w1 - 1) {
        var lossEN = taxNowLater().taxPart < -1 ? " Without these benefits, withdrawing this much would leave you with less than no withdrawal." : "", lossAF = lossEN ? " Sonder hierdie voordele sou 'n onttrekking van hierdie grootte u met minder laat as geen onttrekking." : "";
        o.push(L((k === "withdraw" ? "Lump sum tax is paid at the start, so that money no longer grows for you. On tax alone, " : "On tax alone, ") + (w0 < 1 ? "it would therefore be optimal to make no withdrawal." : "the optimal withdrawal would therefore be " + fR(w0) + ".") + " With the benefits of voluntary funds included, it is " + fR(w1) + "." + lossEN,
          (k === "withdraw" ? "Enkelbedragbelasting word aan die begin betaal, dus groei daardie geld nie meer vir u nie. " : "") + "Op grond van belasting alleen sou " + (w0 < 1 ? "dit dus optimaal wees om geen onttrekking te maak nie." : "die optimale onttrekking dus " + fR(w0) + " wees.") + " Met die voordele van vrywillige fondse ingesluit, is dit " + fR(w1) + "." + lossAF));
      }
    }
    if (be && (showB() || !diffB()) && S.res.view !== "hisCash" && (be.yearCash == null || be.yearCash > (be.year || 0))) o.push(be.yearCash == null ? L("If the living annuity were paid out as cash on your death, Column B would not be ahead of " + (showB() ? "the other columns" : "Column A") + " within the " + yrsTxt(n) + ".", "As die lewende annuïteit by u dood in kontant uitbetaal word, sou Kolom B nie binne die " + yrsTxt(n) + " voor " + (showB() ? "die ander kolomme" : "Kolom A") + " wees nie.")
      : L("If the living annuity were paid out as cash on your death, Column B would be ahead of " + (showB() ? "the other columns" : "Column A") + " from year " + be.yearCash + ".", "As die lewende annuïteit by u dood in kontant uitbetaal word, sou Kolom B vanaf jaar " + be.yearCash + " voor " + (showB() ? "die ander kolomme" : "Kolom A") + " wees."));
    if (C.sustainable && !all.B.sustainable && !sameStrategy(all.B.strategy, C.strategy)) o.push(L("If you withdrew only the tax-free part, the income you need would run short from year " + (all.B.firstShortYear + 1) + ".", "As u net die belastingvrye deel onttrek, sou die inkomste wat u nodig het, vanaf jaar " + (all.B.firstShortYear + 1) + " kortkom."));
    if (k === "withdraw") o.push(L("Some clients choose to withdraw less, for instance to keep their pension protected against creditors, or because their spouse is not used to managing money.", "Sommige kliënte kies om minder te onttrek, byvoorbeeld om hul pensioen teen skuldeisers beskerm te hou, of omdat hul gade nie gewoond is daaraan om geld te bestuur nie."));
    o.push(L("These figures depend on our assumptions (section 5 of the report) and are projections, not guarantees. We review your plan every year.", "Hierdie syfers hang van ons aannames af (afdeling 5 van die verslag) en is projeksies, nie waarborge nie. Ons hersien u plan elke jaar."));
    return o;
  }
  function incomeMixText() {
    var c = S.c, y1 = S.res.all.C.rows[0], inc = y1.laIncome + y1.other + y1.withdrawal, g = fP(c.income.growth != null ? c.income.growth : c.assumptions.inflation, 1);
    var pt = [[y1.laIncome, L("the living annuity", "die lewende annuïteit")], [y1.withdrawal, L("voluntary funds", "vrywillige fondse")], [y1.other, L("your other income", "u ander inkomste")]].filter(function (z) { return z[0] / inc > 0.005; }).map(function (z) { return [fP(z[0] / inc, 0), z[1]]; });
    return L("Your income after tax is <b>" + fR(y1.afterTax) + "</b> in the first year and grows by " + g + " a year. ", "U inkomste ná belasting is <b>" + fR(y1.afterTax) + "</b> in die eerste jaar en groei met " + g + " per jaar. ") +
      (pt.length === 1 ? L("In the first year all of it comes from " + pt[0][1] + ".", "In die eerste jaar kom alles uit " + pt[0][1] + ".")
        : L("In the first year, before tax, ", "In die eerste jaar, voor belasting, kom ") + pt.map(function (z, i) { return z[0] + (i ? "" : L(" of it comes", " daarvan")) + L(" from ", " uit ") + z[1]; }).join(", ").replace(/, ([^,]*)$/, L(" and $1", " en $1")) + ".");
  }
  function recHtml(forReport) {
    var all = S.res.all, k = recKind(), hh = forReport ? "h3" : "h3", h = "", cn = costNote(), ct = costText(), wn = whyNotMore(), bt = betterOffText(forReport), sm = forReport ? "rp-small" : "note";
    function sec(title, body, cls) { return body ? '<div class="' + (forReport ? "rp-blk" : "rec-blk") + (cls ? " " + cls : "") + '"><h3>' + title + "</h3>" + body + "</div>" : ""; }
    h += sec(L("The result for you", "Die resultaat vir u"), "<p>" + headline() + "</p>" + (headDetail() ? headDetail().replace(/<\/p>$/, " ") : "<p>") + testedText() + "</p><p>" + adviserSentence() + "</p>", "doc-key");
    h += sec(L("The benefits to you", "Die voordele vir u"), "<p>" + getText() + "</p>");
    if (ct) h += sec(L("Your net tax effect", "U netto belastingeffek"), "<p>" + ct + "</p>" + (cn ? '<p class="' + sm + '">(' + cn + ")</p>" : ""));
    if (wn) h += sec(L("Why a larger withdrawal is not worthwhile", "Waarom 'n groter onttrekking nie die moeite werd is nie"), "<p>" + wn + "</p>");
    h += sec(L("Steps to follow", "Stappe om te volg"), '<ol class="' + (forReport ? "rp-rec" : "rec") + '">' + planWords(S.c, all.C).map(function (x) { return "<li>" + x + "</li>"; }).join("") + "</ol>");
    h += sec(L("The columns compared", "Die kolomme vergelyk"), "<p>" + columnsText() + "</p>" + columnsTable(forReport));
    if (bt) h += sec(L("When you are better off", "Wanneer u beter af is"), "<p>" + bt.replace(/^<b>.*?<\/b> /, "").replace(/^./, function (x) { return x.toUpperCase(); }) + "</p>", "doc-be be-g" + (beYear() ? (beYear() <= 10 ? 4 : beYear() <= 15 ? 3 : 2) : 2));
    h += sec(L("Please note", "Let asseblief op"), '<ol class="doc-abc">' + noteItems().map(function (x) { return "<li>" + x + "</li>"; }).join("") + "</ol>");
    // on the screen only, after the parts that the report also has, so that the paragraph numbers agree; in the report this stands in section 2
    if (!forReport) h += sec(L("The optimal income from your living annuity", "Die optimale inkomste uit u lewende annuïteit"), (drawText() ? "<p>" + drawText() + "</p>" : "") + "<p>" + incomeMixText() + "</p>");
    return h;
  }
  /* v1.0.3: every heading and chart has a number (1.1, 1.2 ...), in front of it in gold. Steps are 1, 2, 3 and notes (a), (b) by the style sheet. */
  function numberDoc(root, N) { var k = 0; root.querySelectorAll("h3,h4").forEach(function (h) { h.setAttribute("data-n", N + "." + (++k)); }); }
  /* For the adviser only (screen, never in the report): ages and life expectancy. */
  function adviserNote() {
    var c = S.c, P = S.res.all.prep, le = lifeExpAge(c), y = beYear(), end = P.ageRet + P.N;
    return '<p class="note adv-only"><b>' + L("Adviser only:", "Net vir die adviseur:") + "</b> " + L("the client is " + end + " after " + yrsTxt(P.N) + (y ? " and " + (P.ageRet + y) + " when Column B is ahead of both" : "") + (le ? "; the average life expectancy for this age is about " + le : "") + ". Choose a shorter period (screen “Client and spouse”) if it suits the client better.", "die kliënt is " + end + " ná " + yrsTxt(P.N) + (y ? " en " + (P.ageRet + y) + " wanneer Kolom B voor albei is" : "") + (le ? "; die gemiddelde lewensverwagting vir hierdie ouderdom is ongeveer " + le : "") + ". Kies 'n korter tydperk (skerm “Kliënt en gade”) as dit die kliënt beter pas.") + "</p>";
  }
  var LIFE_TABLE = [[60, 16.6, 20.5], [65, 14.0, 17.1], [70, 11.7, 14.1], [75, 9.7, 11.4], [80, 8.1, 9.1], [85, 6.5, 7.1], [90, 5.2, 5.5]];
  function lifeRow(age) { var row = null; LIFE_TABLE.forEach(function (r) { if (age >= r[0]) row = r; }); return row; }
  /** Average age the client can expect to reach (SA averages; null below 60). */
  function lifeExpAge(c) { var r = lifeRow(c.client.age); return r ? Math.round(c.client.age + (c.client.sex === "F" ? r[2] : r[1])) : null; }
  function marginalHere(e) { return e.wifeMarginal || 0; }
  /** Year from which the recommended plan (Column B) stays ahead of plan k in the selected view; null = not within the period. */
  function passYear(k) {
    var all = S.res.all; if (k === "C" || sameStrategy(all.C.strategy, all[k].strategy)) return null;
    return R.breakEvenYear(S.c, all.prep, all.C.rows, [all[k].rows]);
  }
  /** Row class and marker for year y: Column B shows from when it is ahead of both (gold); the other tables show where Column B passes them. */
  function rowMark(k, y) {
    var all = S.res.all, jY = all.prep.N, cls = "", mark = "";
    if (k === "C") { var beY = beYear(); if (y === beY) { cls = "rp-be "; mark = L("◄ better off", "◄ beter af"); } }
    else if (y === passYear(k)) { cls = "rp-pass "; mark = L("◄ B passes this", "◄ B kom verby"); }
    if (y === jY) { cls += "rp-judge "; if (!mark) mark = L("◄ end of period", "◄ einde van tydperk"); }
    if (y > jY) cls += "rp-after ";
    return { cls: cls, mark: mark };
  }
  /** Year-by-year table (the spreadsheet view). For Column B the living annuity is Column C and the voluntary funds Column D, as in T2. */
  function yearTableHtml(k, forReport) {
    var all = S.res.all, P = all.prep, beY = beYear(), jY = P.N, opt = k === "C";
    var cols = [["year", L("Year", "Jaar")], ["need", L("Income after tax", "Inkomste ná belasting"), 1], ["laRate", L("Income % from LA", "Inkomste % uit LA"), 2], ["laIncome", L("Income from LA", "Inkomste uit LA"), 1], ["other", L("Other income", "Ander inkomste"), 1], ["withdrawal", L("Income from voluntary", "Inkomste uit vrywillig"), 1], ["gain", L("Capital gain", "Kapitaalwins"), 1], ["taxTotal", L("Tax", "Belasting"), 1], ["marginalRate", L("Marg. rate", "Marg. koers"), 2], ["surplusInvested", L("Surplus invested", "Surplus belê"), 1],
      ["laEnd", opt ? L("Column C: LA", "Kolom C: LA") : L("Living annuity", "Lewende annuïteit"), 1], [function (y) { return y.reserveEnd + y.discEnd; }, opt ? L("Column D: voluntary", "Kolom D: vrywillig") : L("Voluntary funds", "Vrywillige fondse"), 1], [function (y) { return y.laEnd + y.reserveEnd + y.discEnd; }, opt ? L("Column B = C + D", "Kolom B = C + D") : L("Total capital", "Totale kapitaal"), 1]];
    var diffs = opt ? ["A", "B"].filter(function (d) { return d === "B" ? showB() : !sameStrategy(all.C.strategy, all[d].strategy); }) : [];
    var sm = forReport ? "rp-small" : "note", h = '<p class="' + sm + '">' + yearTableKey(k, beY, jY, diffs) + "</p>";
    h += '<table class="' + (forReport ? "rp-t rp-tiny" : "t small") + ' rp-years"><tr>' + cols.map(function (cc) { return "<th>" + cc[1] + "</th>"; }).join("") + "<th>" + L("Capital after tax", "Kapitaal ná belasting") + "</th>" +
      diffs.map(function (d) { return "<th>" + (d === "A" ? L("B less A", "B min A") : L("B less tax-free only", "B min net belastingvry")) + "</th>"; }).join("") + "<th></th></tr>" +
      all[k].rows.map(function (y, i) {
        var rm = rowMark(k, y.year);
        return '<tr class="' + rm.cls + '">' + cols.map(function (cc) { var v = typeof cc[0] === "function" ? cc[0](y) : y[cc[0]]; return "<td>" + (cc[2] === 1 ? grp(v) : cc[2] === 2 ? fP(v, 1) : v) + "</td>"; }).join("") + "<td>" + grp(y.views.value) + "</td>" +
          diffs.map(function (d) { var x = y.views.value - all[d].rows[i].views.value; return '<td class="' + (x >= -1 ? "rp-pos" : "rp-neg") + '">' + (x < -1 ? "−" : "") + grp(Math.abs(x)) + "</td>"; }).join("") +
          '<td class="rp-mark">' + rm.mark + "</td></tr>";
      }).join("") + "</table>";
    return h;
  }
  /** Key above the year-by-year table. */
  function yearTableKey(k, beY, jY, diffs) {
    var P = S.res.all.prep, h = "", py = passYear(k);
    if (k === "C" && beY) h += L('<span class="rp-key rp-be">Gold row</span> year ' + beY + ": from here Column B has more capital than " + (showB() ? "both other columns" : "Column A") + ". ", '<span class="rp-key rp-be">Goue reël</span> jaar ' + beY + ": vanaf hier het Kolom B meer kapitaal as " + (showB() ? "albei ander kolomme" : "Kolom A") + ". ");
    if (k !== "C") h += py ? L('<span class="rp-key rp-pass">Gold-outlined row</span> year ' + py + ": from here Column B has more capital than this column. ", '<span class="rp-key rp-pass">Goud-omlynde reël</span> jaar ' + py + ": vanaf hier het Kolom B meer kapitaal as hierdie kolom. ")
      : sameStrategy(S.res.all.C.strategy, S.res.all[k].strategy) ? L("This is the same as the optimised result (Column B). ", "Dit is dieselfde as die geoptimeerde resultaat (Kolom B). ") : L("Column B does not get ahead of this column within the period. ", "Kolom B kom nie binne die tydperk voor hierdie kolom nie. ");
    h += L('<span class="rp-key rp-judge">Shaded row</span> year ' + jY + ": the end of the period you chose. The results in this report are the amounts in this row", '<span class="rp-key rp-judge">Gekleurde reël</span> jaar ' + jY + ": die einde van die tydperk wat u gekies het. Die resultate in hierdie verslag is die bedrae in hierdie reël") + (P.NS > jY ? L(". The grey rows after it only show whether your income lasts.", ". Die grys reëls daarna wys net of u inkomste hou.") : ".");
    if (diffs.length) h += L(" The last columns show how much more (green) or less (red) capital Column B has each year.", " Die laaste kolomme toon hoeveel meer (groen) of minder (rooi) kapitaal Kolom B elke jaar het.");
    return h + " " + L("Capital after tax is valued as: ", "Kapitaal ná belasting is gewaardeer as: ") + viewLabel() + ".";
  }
  /* Shown at the top only when the recommended plan itself cannot pay the income. */
  function shortfallHtml(forReport) {
    var all = S.res.all, P = all.prep, C = all.C; if (C.sustainable) return "";
    var shortReal = C.rows.reduce(function (z, y) { return z + (y.shortfall || 0) / Math.pow(1 + R.realInflation(S.c), y.taxYearIndex + 0.5); }, 0);
    return '<div class="' + (forReport ? "rp-warn" : "err") + '">' + L("<b>Warning: your funds cannot pay the income you need (" + fR(S.c.income.need) + " a year now, rising every year) for the full " + yrsTxt(P.NS) + ".</b> " + (all.minFree ? "With the optimised result it runs short" : "The optimised result keeps the shortfall smallest: it runs short") + " from year " + (C.firstShortYear + 1) + ", by " + fM(shortReal) + " in total (in real terms). Consider a lower income or other assets.",
      "<b>Waarskuwing: u fondse kan nie die inkomste wat u nodig het (" + fR(S.c.income.need) + " per jaar nou, met jaarlikse verhogings) vir die volle " + yrsTxt(P.NS) + " betaal nie.</b> " + (all.minFree ? "Met die geoptimeerde resultaat kom dit" : "Die geoptimeerde resultaat hou die tekort die kleinste: dit kom") + " vanaf jaar " + (C.firstShortYear + 1) + " kort, met altesaam " + fM(shortReal) + " (in reële terme). Oorweeg 'n laer inkomste of ander bates.") + "</div>";
  }
  function heirsNote() {
    if (!S.c.spouse.has) return "";
    function test(e) { if (!(e.la > 3e6)) return null; var lr = e.herLumpTax / e.la, dr = e.wifeAvgRate; return lr < dr - 0.005 ? { lr: lr, dr: dr, wd: e.wifeDrawdown } : null; }
    var all = S.res.all, x = test(all.C.end), own = true; if (!x) { x = test(all.A.end); own = false; } if (!x) return "";
    return (own ? L("Because the living annuity is large, ", "Omdat die lewende annuïteit groot is, ") : L("With no withdrawal (Column A) the living annuity would be large, and ", "Sonder 'n onttrekking (Kolom A) sou die lewende annuïteit groot wees, en ")) +
      L("your heirs would pay less tax taking it as cash after your spouse's death (lump-sum tax is capped at 36%; about " + fP(x.lr, 0) + " here) than drawing it as income (taxed at up to 45%; about " + fP(x.dr, 0) + " on average at a " + fP(x.wd, 1) + " drawdown).", (own ? "sou " : "") + "u erfgename " + (own ? "" : "sou ") + "minder belasting betaal as hulle dit ná u gade se dood in kontant neem (enkelbedragbelasting is beperk tot 36%; ongeveer " + fP(x.lr, 0) + " hier) as om dit as inkomste te trek (belas teen tot 45%; ongeveer " + fP(x.dr, 0) + " gemiddeld teen 'n onttrekking van " + fP(x.wd, 1) + ").");
  }
  function curveHtml() {
    var cv = S.curve, c = S.c, xs = cv.map(function (p) { return fP(p.premium, 1); }), bo = betterOff();
    var vl = [{ x: c.premium.part2, label: L("premium used ", "premie gebruik ") + fP(c.premium.part2, 1), color: "#9b2c2c" }];
    if (bo != null && bo > 0 && bo < c.premium.part2 - 0.004) vl.push({ x: bo, label: L("better off from ", "beter af vanaf ") + fP(bo, 1), color: "#36274E" });
    return lineChart({ title: L("Capital after " + yrsTxt(periodN()) + " at different premiums (future rands)", "Kapitaal ná " + yrsTxt(periodN()) + " teen verskillende premies (toekomstige rand)"), x: xs, xNum: cv.map(function (p) { return p.premium; }), vlines: vl, yFmt: fAx, xTitle: L("Premium (compulsory funds grow this much less a year)", "Premie (verpligte fondse groei soveel minder per jaar)"),
      series: [{ name: t("A"), color: "#36274E", data: cv.map(function (p) { return p.At; }) }].concat(showB() ? [{ name: t("B"), color: "#8B6B4A", data: cv.map(function (p) { return p.Bt; }), dash: "6 4" }] : [], [
        { name: L("Column B: optimised result", "Kolom B: geoptimeerde resultaat"), color: "#9b2c2c", data: cv.map(function (p) { return p.fixedt; }), dash: "3 3", w: 2 }, { name: L("Column B, optimised again at each premium", "Kolom B, weer geoptimeer by elke premie"), color: "#C9A53A", data: cv.map(function (p) { return p.Ct; }), w: 3 }]) }) +
      '<p class="note">' + L("Where Column B (red, dotted) is above " + (showB() ? "the other columns" : "Column A") + ", you are better off with the withdrawal.", "Waar Kolom B (rooi, gestippel) bo " + (showB() ? "die ander kolomme" : "Kolom A") + " lê, is u beter af met die onttrekking.") + "</p>";
  }
  /* v0.8.5: the columns to show. "Tax-free part only" (key B) is left out when it is the same as the optimised result. */
  function diffB() { return !sameStrategy(S.res.all.B.strategy, S.res.all.C.strategy); }
  function showB() { return diffB() && !(S.c.settings && S.c.settings.hideTaxFree); }   // v1.0.3: the tick on the Comparison screen hides it on every screen and in the report
  /* Year from which Column B is ahead of every column that is shown. */
  function beYear() { var be = S.res.all.breakEven; return diffB() && !showB() ? passYear("A") : be && be.year; }
  function colBtns() { return showB() ? ["A", "C", "B"] : ["A", "C"]; }
  PAGES.years = function () {
    if (!S.res) return noRes();
    var k = colBtns().indexOf(S.yearPlan) >= 0 ? S.yearPlan : "C", h = "<h2>" + t("pYears") + "</h2>";
    h += '<div class="btnrow">' + colBtns().map(function (x) { return '<button class="btn' + (x === k ? " on" : "") + '" data-act="yearPlan" data-k="' + x + '">' + esc(t(x)) + "</button>"; }).join(" ") + "</div>";
    h += '<div class="card" style="overflow-x:auto">' + yearTableHtml(k, false) + '<p class="note">' + esc(T("Future rands. Flows are placed at mid-year. The adviser can provide an Excel workbook with every figure.")) + "</p></div>";
    return h;
  };
  /* Comparison at 5, 10, 15 years and the end of the period, in every way of valuing (screen and report section 4). */
  function compareTable(forReport) {
    var c = S.c, all = S.res.all, P = all.prep, pre = forReport ? "rp-" : "", tp = taxOverPlan(), ks = colBtns();
    var h = '<table class="' + (forReport ? "rp-t rp-wide" : "t") + '"><tr><th class="l"></th>' + ks.map(function (k) { return "<th>" + t(k) + "</th>"; }).join("") + "</tr>";
    h += '<tr><td class="l">' + L("What it means", "Wat dit beteken") + "</td>" + ks.map(function (k) { return '<td class="l">' + (k === "C" ? planShort(all.C).replace(/^./, function (x) { return x.toUpperCase(); }) + "." : t(k + "desc")) + "</td>"; }).join("") + "</tr>";
    h += '<tr><td class="l">' + L("Income after tax", "Inkomste ná belasting") + "</td>" + ks.map(function () { return "<td>" + L("the same", "dieselfde") + "</td>"; }).join("") + "</tr>";
    h += '<tr><td class="l">' + L("Lump sum tax", "Enkelbedragbelasting") + "</td>" + ks.map(function (k) { return "<td>" + fR(all[k].lumpTax) + "</td>"; }).join("") + "</tr>";
    h += '<tr><td class="l">' + L("Total tax over " + yrsTxt(P.N), "Totale belasting oor " + yrsTxt(P.N)) + (S.res.view === "balances" ? "" : L(", with the tax on what is left at the end", ", met die belasting op wat aan die einde oorbly")) + L(", in real terms", ", in reële terme") + "</td>" + ks.map(function (k) { return "<td>" + fM(tp[k].total) + "</td>"; }).join("") + "</tr>";
    all.milestones.forEach(function (m) {
      h += '<tr class="' + pre + 'sub"><td class="l" colspan="' + (ks.length + 1) + '">' + L("Capital after " + yrsTxt(m) + "", "Kapitaal ná " + yrsTxt(m) + "") + "</td></tr>";
      R.VIEWS.filter(function (v) { return c.spouse.has || (v !== "wifeKeeps" && v !== "wifeCash"); }).forEach(function (v) {
        h += "<tr" + (v === S.res.view ? ' class="' + pre + 'best"' : "") + '><td class="l">' + t("view_" + v) + "</td>" + ks.map(function (k) { var val = all[k].views[m][v]; return "<td>" + fM(val) + "</td>"; }).join("") + "</tr>";
      });
    });
    return h + "</table>";
  }
  function compareCharts(rep) {
    var all = S.res.all, N = all.prep.N, cut = function (r) { return r.slice(0, N); }, A = cut(all.A.rows), B = cut(all.B.rows), C = cut(all.C.rows), xs = A.map(function (r) { return r.year; }), yr = L("Year", "Jaar");
    function three(f) { return [{ name: t("A"), color: "#36274E", data: A.map(f) }, { name: t("C"), color: "#C9A53A", data: C.map(f), w: 3 }].concat(showB() ? [{ name: t("B"), color: "#8B6B4A", data: B.map(f), dash: "6 4" }] : []); }
    return [lineChart({ title: L("Capital after tax each year (future rands)", "Kapitaal ná belasting elke jaar (toekomstige rand)"), x: xs, xTitle: yr, h: rep ? 230 : 280, yFmt: fAx, series: three(function (r) { return r.views.value; }) }),
      lineChart({ title: L("Tax paid per year (without the lump sum tax)", "Belasting per jaar betaal (sonder die enkelbedragbelasting)"), x: xs, xTitle: yr, h: rep ? 200 : 280, yFmt: fAx, series: three(function (r) { return r.taxTotal; }) }),
      stackChart({ title: L("Where each year's income comes from (Column B, before tax)", "Waar elke jaar se inkomste vandaan kom (Kolom B, voor belasting)"), h: rep ? 190 : 240, x: xs, series: [{ name: L("Column C: living annuity", "Kolom C: lewende annuïteit"), color: "#36274E", data: C.map(function (r) { return r.laIncome; }) }, { name: L("Column D: voluntary funds", "Kolom D: vrywillige fondse"), color: "#C9A53A", data: C.map(function (r) { return r.withdrawal; }) }, { name: t("otherInc"), color: "#b9ad97", data: C.map(function (r) { return r.other; }) }] })];
  }
  PAGES.compare = function () {
    if (!S.res) return noRes();
    var h = "<h2>" + t("pCompare") + "</h2>", bt = betterOffText();
    if (bt) h += '<div class="be-box">' + bt + "</div>";
    if (diffB()) h += '<p><label class="t6-tick" style="margin:0"><input type="checkbox" id="showb" data-act="toggleB"' + (showB() ? " checked" : "") + "> " + L("Show the column “Tax-free part only”", "Wys die kolom “Net belastingvrye deel”") + '</label> <span class="note">' + L("(also applies to the other screens and the report)", "(geld ook vir die ander skerms en die verslag)") + "</span></p>";
    h += '<div class="card">' + compareTable(false) + '<p class="note">' + L("Capital in future rands; total tax in real terms. The highlighted line is the selected way of valuing.", "Kapitaal in toekomstige rand; totale belasting in reële terme. Die uitgeligte reël is die gekose waardering.") + "</p></div>";
    return h + compareCharts(false).map(function (x) { return '<div class="card">' + x + "</div>"; }).join("");
  };
  /* ===== T6 two-column comparison (v0.8.1): the layout and explanations of the old T6 sheet, with the tool's figures.
     Display only: every number comes from the same year rows as the other screens. ===== */
  function t6Html() {
    var c = S.c, all = S.res.all, P = all.prep, N = P.N, A = all.A, B = all.C, rt = R.potRates(c, c.premium.part2), v = S.res.view, cols = [A, B], tp = taxOverPlan();
    function tot(r) { return r.laEnd + r.reserveEnd + r.discEnd; }
    function sum(x, f) { return x.reduce(function (s, y) { return s + f(y); }, 0); }
    function lump(r, re) { return sum(r.lumps.filter(function (l) { return !l.year && re.test(l.what); }), function (l) { return l.tax; }); }
    function commuted(r, y) { return sum(r.lumps.filter(function (l) { return l.year === y; }), function (l) { return l.tax; }); }
    function tr(l, x, cls) { return '<tr class="' + (cls || "") + '"><td class="l">' + l + '</td><td class="y0"></td><td class="a">' + x[0] + '</td><td class="b">' + x[1] + "</td></tr>"; }
    function each(f) { return cols.map(f); }
    function inAny(f) { return cols.some(function (r) { return r.rows.slice(0, N).some(function (y) { return f(y) > 1; }); }); }
    var pre = each(function (r) { return lump(r, /^Pre-retirement/); }), third = each(function (r) { return lump(r, /^Cash at/); }), sev = each(function (r) { return lump(r, /^Severance/); });
    var vol = each(function (r) { return r.start.total - r.start.la; }), hasPre = P.eligiblePre > 1, hasVol = vol[0] > 1, short = cols.some(function (r) { return !r.sustainable && r.firstShortYear < N; }), final = v !== "balances";
    var y1 = A.rows[0], g = c.income.growth != null ? c.income.growth : c.assumptions.inflation, la = fP(rt.la, 1), vo = fP(rt.wrapper, 1), pc = wPct(B), other = inAny(function (y) { return y.other; }), surplus = inAny(function (y) { return y.surplusInvested; });
    var both = L(la + " compulsory part<br>" + vo + " voluntary part", la + " verpligte deel<br>" + vo + " vrywillige deel"), volTxt = hasVol ? L(" and voluntary investments", " en vrywillige beleggings") : "";
    var h = '<p class="t6-intro">' + L("The table below compares the optimised withdrawal after tax (Column B) with no withdrawal (Column A). In the case of no withdrawal (Column A), the compulsory funds grow at " + la + " per annum. In the optimised withdrawal (Column B), the voluntary part of the investment grows at " + vo + " per annum and the compulsory part at " + la + ". The same amount of after tax income is withdrawn in Column B as in Column A for the next " + yrsTxt(N) + (short ? ", for as long as the funds last" : "") + ": " + fR(y1.need) + " in the first year, increasing by " + fP(g, 1) + " every year. The income drawn from the living annuity is optimised in both columns (6)." + (P.ytr > 0 ? " The first year starts when you retire, in " + yrsTxt(P.ytr) + "." : "") + (hasVol ? " Voluntary investments you already have are included in both columns and grow at " + vo + "." : ""),
      "Die tabel hieronder vergelyk die optimale onttrekking ná belasting (Kolom B) met geen onttrekking (Kolom A). In die geval van geen onttrekking (Kolom A) groei die verpligte fondse teen " + la + " per jaar. In die optimale onttrekking (Kolom B) groei die vrywillige deel van die belegging teen " + vo + " per jaar en die verpligte deel teen " + la + ". Dieselfde bedrag inkomste ná belasting word in Kolom B as in Kolom A onttrek vir die volgende " + yrsTxt(N) + (short ? ", vir solank as die fondse hou" : "") + ": " + fR(y1.need) + " in die eerste jaar, met 'n verhoging van " + fP(g, 1) + " elke jaar. Die inkomste wat uit die lewende annuïteit getrek word, is in albei kolomme geoptimeer (6)." + (P.ytr > 0 ? " Die eerste jaar begin wanneer u aftree, oor " + yrsTxt(P.ytr) + "." : "") + (hasVol ? " Vrywillige beleggings wat u reeds het, is in albei kolomme ingesluit en groei teen " + vo + "." : "")) + "</p>";
    h += '<table class="t6"><thead><tr><th></th><th class="y0">' + L("Years", "Jare") + '</th><th class="ha">' + L("(5) Column A<br>No Withdrawal<small>Compulsory Funds</small>", "(5) Kolom A<br>Geen Onttrekking<small>Verpligte Fondse</small>") + '</th><th class="hb">' + L("Column B<br>Optimised Withdrawal<small>(Column C + D)</small>", "Kolom B<br>Optimale Onttrekking<small>(Kolom C + D)</small>") + "</th></tr></thead><tbody>";
    h += tr(L("Growth rate", "Groeikoers"), [hasVol ? both : la, both]);
    h += tr(L("Income", "Inkomste"), [L("The income you need", "Die inkomste wat u nodig het"), L("Income after tax in B = Income after tax in A", "Inkomste ná belasting in B = Inkomste ná belasting in A")]);
    h += tr(L("For CGT (1 or 2) persons", "Vir KWB (1 of 2) persone"), P.split ? [2, 2] : [1, 1]);
    if (sev[0] + sev[1] > 1) h += tr(L("Tax on severance package", "Belasting op skeidingspakket"), sev.map(fR));
    if (hasPre) h += tr(L("Optimised pre-retirement withdrawal (once-off): %", "Optimale onttrekking voor aftrede (eenmalig): %"), each(function (r) { return fP(r.presAmount / P.eligiblePre, 0); }));
    if (pc != null) h += tr(L("Optimised " + (hasPre ? "total withdrawal" : "retirement withdrawal") + ": % of all retirement funds", "Optimale " + (hasPre ? "totale onttrekking" : "onttrekking by aftrede") + ": % van al die aftreefondse"), [fP(0, 0), fP(pc, 1) + "<small>" + fR(wTotal(B)) + "</small>"], "opt");
    if (hasPre) {
      h += tr(L("Lump sum tax on pre-retirement withdrawal (withdrawal table)", "Enkelbedragbelasting op onttrekking voor aftrede (onttrekkingstabel)"), pre.map(fR));
      h += tr("<small>" + L("Column A = Total retirement funds" + volTxt + "<br>Column B = After tax pre-retirement withdrawal, the rest of the retirement funds" + volTxt + " (4)", "Kolom A = Totale aftreefondse" + volTxt + "<br>Kolom B = Onttrekking voor aftrede ná belasting, die res van die aftreefondse" + volTxt + " (4)") + "</small>", each(function (r, i) { return fR(r.start.total + third[i]); }), "o");
    }
    h += tr(L("Lump sum tax on retirement withdrawal (retirement table)", "Enkelbedragbelasting op onttrekking by aftrede (aftreetabel)"), third.map(fR));
    h += tr("<small>" + L("Column A = Total LA's" + volTxt + "<br>Column B = After tax " + (hasPre ? "pre-retirement and " : "") + "retirement withdrawal" + (hasPre ? "s" : "") + " (⅓), LA's" + volTxt + " (4.2)", "Kolom A = Totale LA's" + volTxt + "<br>Kolom B = Onttrekkings ná belasting" + (hasPre ? " voor aftrede en" : "") + " by aftrede (⅓), LA's" + volTxt + " (4.2)") + "</small>", each(function (r) { return fR(r.start.total); }), "o") + tr(L("Optimised income % from the living annuity (6)", "Geoptimeerde inkomste % uit die lewende annuïteit (6)"), each(function (r) { return drawWords(r, true); }), "opt") + "</tbody>";
    for (var i = 0; i < N; i++) (function (i) {
      var ys = each(function (r) { return r.rows[i]; }), beg = each(function (r) { return i ? tot(r.rows[i - 1]) : r.start.total; }), x = [], cm = each(function (r) { return commuted(r, i + 1); });
      function f(fn) { return ys.map(function (y, k) { return fn(y, k); }); }
      function add(l, vals, cls) { x.push([l, vals, cls || ""]); }
      add(L("Total value at beginning of the year", "Totale waarde aan die begin van die jaar"), beg.map(fR));
      add(L("Income % from living annuity (6)", "Inkomste % uit lewende annuïteit (6)"), f(function (y) { return y.la0 > 1 ? fP(y.laRate, 1) : "–"; }));
      add(L("% Income of total value", "% Inkomste van totale waarde"), f(function (y, k) { return fP(beg[k] > 1 ? (y.laIncome + y.withdrawal) / beg[k] : 0, 1); }));
      add(L("Income", "Inkomste"), f(function (y) { return fR(y.laIncome + y.withdrawal); }));
      if (other) add(L("Other income", "Ander inkomste"), f(function (y) { return fR(y.other); }));
      add(L("Tax", "Belasting"), f(function (y) { return fR(y.taxTotal); }));
      if (surplus) add(L("Invested again (income not needed) (2)", "Weer belê (inkomste nie nodig nie) (2)"), f(function (y) { return fR(y.surplusInvested); }));
      if (cm[0] + cm[1] > 1) add(L("Tax on small LA paid out in cash", "Belasting op klein LA in kontant uitbetaal"), cm.map(fR));
      add(L("Base", "Basis"), f(function (y) { return fR(y.discBase); }), "s");
      add(L("Growth from Base", "Groei vanaf Basis"), f(function (y) { return y.discBase > 1 ? fP(y.discEnd / y.discBase - 1, 0) : "–"; }), "s");
      add(L("Capital Gains", "Kapitaalwins"), f(function (y) { return fR(y.gain > 1 ? y.gain : 0); }), "s");
      add(L("Taxable Capital Gains", "Belasbare Kapitaalwins"), f(function (y) { return fR(y.gain > 1 ? y.taxableGainC + y.taxableGainS : 0); }), "s");
      add(L("Income after Tax (1)", "Inkomste ná Belasting (1)"), f(function (y) { return fR(y.afterTax); }), "k");
      add(L("Value at end of year", "Waarde aan die einde van die jaar"), f(function (y) { return fR(tot(y)); }), "v");
      if (final) add(L("Value at end of year if all tax is paid (3)", "Waarde as alle belasting betaal is (3)"), f(function (y) { return fR(y.views.value); }), "v2");
      h += '<tbody class="yr">' + x.map(function (z, j) { return '<tr class="' + z[2] + '"><td class="l">' + z[0] + "</td>" + (j ? "" : '<td class="y" rowspan="' + x.length + '">' + (i + 1) + "</td>") + '<td class="a">' + z[1][0] + '</td><td class="b">' + z[1][1] + "</td></tr>"; }).join("") + "</tbody>";
    })(i);
    h += "</table>";
    /* totals at the bottom, as in T6 */
    var endV = each(function (r) { return tot(r.rows[N - 1]); }), ft = each(function (r, k) { return final ? endV[k] - r.end.value : 0; });
    var per = each(function (r) { return sum(r.rows.slice(0, N), function (y) { return y.taxTotal + commuted(r, y.year); }); }), init = each(function (r, k) { return sev[k] + pre[k]; });
    var all7 = each(function (r, k) { return init[k] + third[k] + per[k] + ft[k]; }), ftL = L("Final tax on what is left (3)", "Finale belasting op wat oorbly (3)");
    h += '<div class="t6-keep"><h3>' + L("Final comparison after " + yrsTxt(N), "Finale vergelyking ná " + yrsTxt(N)) + '</h3><table class="t6"><tbody>' + tr(L("Value at end of year " + N, "Waarde aan die einde van jaar " + N), endV.map(fR)) + (final ? tr(ftL, ft.map(fR)) : "") + tr(L("Final Comparison Totals", "Finale Vergelykingstotale"), each(function (r) { return fR(r.end.value); }), "fin") + "</tbody><tbody>" +
      tr(hasPre && sev[0] + sev[1] < 1 ? L("Lump sum tax paid on pre-retirement withdrawal", "Enkelbedragbelasting betaal op onttrekking voor aftrede") : L("Initial Tax Paid", "Aanvanklike Belasting Betaal"), init.map(fR), "top") + tr(L("Lump sum tax paid on retirement withdrawal (⅓)", "Enkelbedragbelasting betaal op onttrekking by aftrede (⅓)"), third.map(fR)) + tr(L("Tax paid over period of " + yrsTxt(N), "Belasting betaal oor tydperk van " + yrsTxt(N)), per.map(fR)) + (final ? tr(ftL, ft.map(fR)) : "") + tr(L("Total Tax (7)", "Totale Belasting (7)"), all7.map(fR), "fin") + tr(L("Total Tax in real terms (8)", "Totale Belasting in reële terme (8)"), [fR(tp.A.total), fR(tp.C.total)]) + "</tbody></table>" +
      '<p class="t6-note">' + L("These figures depend on our assumptions, including the premium of " + fP(c.premium.part2, 1) + " a year at which voluntary funds are projected to grow above compulsory funds. We can adjust this premium with you. They are projections, not guarantees.", "Hierdie syfers hang van ons aannames af, insluitend die premie van " + fP(c.premium.part2, 1) + " per jaar waarteen vrywillige fondse na verwagting bo verpligte fondse groei. Ons kan hierdie premie saam met u aanpas. Dit is projeksies, nie waarborge nie.") + "</p></div>";
    /* how Columns C and D are made up (rows 239 to 255 of T6) */
    function kv(l, x, cls) { return '<tr class="' + (cls || "") + '"><td class="l">' + l + "</td><td>" + (x < -0.5 ? "−" + fR(-x) : fR(x)) + "</td></tr>"; }
    var fr = sum(B.fundsAtRet || [], function (f) { return f.total; }), ds = B.start.total - B.start.la, restC = B.start.la - (fr - B.cashTaken), laOld = c.existingLA.value || 0;
    var restD = ds - (B.presAmount - pre[1]) - (B.cashTaken - third[1]), gr = L(P.ytr > 0 ? " (with growth until you retire)" : "", P.ytr > 0 ? " (met groei totdat u aftree)" : "");
    h += '<div class="t6-keep"><h3>' + L("Calculation of Column C and Column D", "Berekening van Kolom C en Kolom D") + '</h3><p class="t6-small">' + L("Column B is the total of Column C (compulsory funds) and Column D (voluntary funds).", "Kolom B is die totaal van Kolom C (verpligte fondse) en Kolom D (vrywillige fondse).") + '</p><table class="t6 t6-kv"><tbody>' +
      kv(L("Retirement funds before any withdrawal", "Aftreefondse voor enige onttrekking") + gr, fr + B.presAmount) + (hasPre ? kv(L("Minus pre-retirement withdrawal (once-off)", "Minus onttrekking voor aftrede (eenmalig)"), -B.presAmount) : "") + kv(L("Minus retirement withdrawal (⅓)", "Minus onttrekking by aftrede (⅓)"), -B.cashTaken) + (Math.abs(restC) > 1 ? kv((laOld ? L("Living annuity you already have", "Lewende annuïteit wat u reeds het") : L("Other", "Ander")) + gr, restC) : "") + kv(L("Column C = LA's", "Kolom C = LA's"), B.start.la, "fin") + "</tbody><tbody>" +
      (hasPre ? kv(L("Pre-retirement withdrawal after tax", "Onttrekking voor aftrede ná belasting"), B.presAmount - pre[1], "top") : "") + kv(L("Retirement withdrawal (⅓)", "Onttrekking by aftrede (⅓)"), B.cashTaken, hasPre ? "" : "top") + kv(L("Minus lump sum tax on retirement withdrawal", "Minus enkelbedragbelasting op onttrekking by aftrede"), -third[1]) + (Math.abs(restD) > 1 ? kv((c.severanceNow > 0 ? L("Voluntary investments you already have, and the severance package after tax", "Vrywillige beleggings wat u reeds het, en die skeidingspakket ná belasting") : L("Voluntary investments you already have", "Vrywillige beleggings wat u reeds het")) + gr, restD) : "") + kv(L("Column D = Voluntary funds", "Kolom D = Vrywillige fondse"), ds, "fin") + "</tbody></table></div>";
    /* explanations */
    var tax3 = v === "wifeKeeps" ? L("the tax your spouse would still pay on it", "die belasting wat u gade nog daarop sou betaal") : v === "wifeCash" ? L("the tax if it is paid out in cash after your spouse's death", "die belasting as dit ná u gade se dood in kontant uitbetaal word") : L("the tax if it is paid out in cash on your death", "die belasting as dit by u dood in kontant uitbetaal word"), ex = [];
    ex.push([1, L("<b>Income after tax</b> is exactly the same in Column A and Column B every year" + (short ? ", for as long as the funds last" : "") + ", so that we compare apples with apples. What differs is how much must be drawn, and the tax on it.", "<b>Inkomste ná belasting</b> is elke jaar presies dieselfde in Kolom A en Kolom B" + (short ? ", vir solank as die fondse hou" : "") + ", sodat ons appels met appels vergelyk. Wat verskil, is hoeveel getrek moet word, en die belasting daarop.")]);
    if (surplus) ex.push([2, L("<b>Invested again:</b> in some years more is drawn from the living annuity than you need. The rest is invested as voluntary funds.", "<b>Weer belê:</b> in sommige jare word meer uit die lewende annuïteit getrek as wat u nodig het. Die res word as vrywillige fondse belê.")]);
    if (final) ex.push([3, L("<b>If all tax is paid:</b> the money in a living annuity has not been taxed yet. This line shows the value after " + tax3 + ", and after capital gains tax on the voluntary funds, so that the two columns can be compared fairly.", "<b>As alle belasting betaal is:</b> die geld in 'n lewende annuïteit is nog nie belas nie. Hierdie reël toon die waarde ná " + tax3 + ", en ná kapitaalwinsbelasting op die vrywillige fondse, sodat die twee kolomme regverdig vergelyk kan word.")]);
    ex.push([4, hasPre ? L("<b>After tax withdrawals:</b> the once-off pre-retirement withdrawal (4) is taxed on the withdrawal table and the retirement withdrawal, the ⅓ (4.2), on the retirement table. Both taxes have already been deducted from Column B.", "<b>Onttrekkings ná belasting:</b> die eenmalige onttrekking voor aftrede (4) word volgens die onttrekkingstabel belas en die onttrekking by aftrede, die ⅓ (4.2), volgens die aftreetabel. Albei belastings is reeds van Kolom B afgetrek.") : L("<b>After tax withdrawal:</b> the lump sum tax on the retirement withdrawal, the ⅓ (4.2), has already been deducted from Column B.", "<b>Onttrekking ná belasting:</b> die enkelbedragbelasting op die onttrekking by aftrede, die ⅓ (4.2), is reeds van Kolom B afgetrek.")]);
    ex.push([5, L("<b>Column A</b> is what happens if you make no withdrawal and only draw an income from the living annuity.", "<b>Kolom A</b> is wat gebeur as u geen onttrekking maak nie en net 'n inkomste uit die lewende annuïteit trek.")]);
    ex.push([6, L("<b>Optimised income from the living annuity:</b> you may draw between 2.5% and 17.5% a year. The optimiser works out the best rate for each column, because it depends on the tax brackets, your other income and your voluntary funds. Column A has its own optimal rate too.", "<b>Geoptimeerde inkomste uit die lewende annuïteit:</b> u mag tussen 2,5% en 17,5% per jaar trek. Die optimeerder bereken die beste koers vir elke kolom, want dit hang af van die belastingskale, u ander inkomste en u vrywillige fondse. Kolom A het ook sy eie optimale koers.")]);
    ex.push([7, L("<b>Total tax</b> adds up the tax of every year as it is paid, as in the original T6. These are the rands of each future year.", "<b>Totale belasting</b> tel die belasting van elke jaar op soos dit betaal word, soos in die oorspronklike T6. Dit is die rande van elke toekomstige jaar.")]);
    ex.push([8, L("<b>Total tax in real terms</b> is the same tax with inflation of " + fP(R.realInflation(c), 1) + " a year taken out, because a rand paid in " + yrsTxt(N) + " is worth less than a rand paid now. This is the fairer comparison with the tax you pay now, and the one we use in the optimised result.", "<b>Totale belasting in reële terme</b> is dieselfde belasting met inflasie van " + fP(R.realInflation(c), 1) + " per jaar uitgehaal, want 'n rand wat oor " + yrsTxt(N) + " betaal word, is minder werd as 'n rand wat nou betaal word. Dit is die regverdiger vergelyking met die belasting wat u nou betaal, en die een wat ons in die geoptimeerde resultaat gebruik.")]);
    h += '<div class="t6-keep"><h3>' + L("Explanations", "Verduidelikings") + '</h3><ol class="t6-ex">' + ex.map(function (e) { return '<li value="' + e[0] + '">' + e[1] + "</li>"; }).join("") + '</ol><p class="t6-small">' + L("Capital gains tax is calculated every year on the gain part of what is drawn from voluntary funds. <b>Base</b> is what was paid for these funds and <b>Growth from Base</b> is how much they have grown, both at the end of the year. Cash in the money market earns " + fP(rt.reserve, 1) + " a year and its interest is taxed every year.", "Kapitaalwinsbelasting word elke jaar bereken op die winsdeel van wat uit vrywillige fondse getrek word. <b>Basis</b> is wat vir hierdie fondse betaal is en <b>Groei vanaf Basis</b> is hoeveel dit gegroei het, albei aan die einde van die jaar. Kontant in die geldmark verdien " + fP(rt.reserve, 1) + " per jaar en die rente daarop word elke jaar belas.") + "</p></div>";
    return h;
  }
  /* Optional last page of the T6 print: the recommendation in short (off by default). */
  function t6Rec() {
    var ct = costText(), cn = costNote(), wn = whyNotMore();
    return "<h2>" + L("The optimised result in short", "Die geoptimeerde resultaat in kort") + '</h2><p class="rec-head">' + headline() + "</p>" + headDetail() + "<p>" + adviserSentence() + "</p><p>" + getText() + "</p>" + (ct ? "<h3>" + L("Your net tax effect", "U netto belastingeffek") + "</h3><p>" + ct + "</p>" : "") + (cn ? '<p class="t6-small">(' + cn + ")</p>" : "") + (wn ? "<h3>" + L("Why a larger withdrawal is not worthwhile", "Waarom 'n groter onttrekking nie die moeite werd is nie") + "</h3><p>" + wn + "</p>" : "") + "<h3>" + L("Steps to follow", "Stappe om te volg") + "</h3><ol>" + planWords(S.c, S.res.all.C).map(function (x) { return "<li>" + x + "</li>"; }).join("") + "</ol><h3>" + L("Please note", "Let asseblief op") + '</h3><ul class="t6-small">' + noteItems().map(function (x) { return "<li>" + x.replace(L(" (section 5 of the report)", " (afdeling 5 van die verslag)"), "") + "</li>"; }).join("") + "</ul>";
  }
  PAGES.t6 = function () {
    if (!S.res) return noRes();
    return "<h2>" + t("pT6") + '</h2><div class="btnrow" style="margin:0 0 12px"><button class="btn gold" data-act="printT6">' + L("Print T6", "Druk T6") + '</button> <label class="t6-tick"><input type="checkbox" id="t6rec"' + (S.t6rec ? " checked" : "") + "> " + L("Add the optimised result at the end", "Voeg die geoptimeerde resultaat aan die einde by") + '</label></div><p class="note">' + L("Prints only this comparison: choose <i>Save as PDF</i>. The normal report does not change.", "Druk net hierdie vergelyking: kies <i>Stoor as PDF</i>. Die gewone verslag verander nie.") + "</p>" + shortfallHtml(false) + '<div class="card t6-doc">' + t6Html() + "</div>";
  };
  function passTable(forReport) {
    var c = S.c, rows = S.res.all.C.rows.filter(function (y) { return y.year <= S.res.all.prep.N; }), has = c.spouse.has;
    return '<table class="' + (forReport ? "rp-t" : "t") + '"><tr>' + t("passCols").map(function (x) { return "<th>" + x + "</th>"; }).join("") + "</tr>" + rows.map(function (y, i) {
      if (forReport && i % 5 !== 0 && i !== rows.length - 1) return ""; var p = y.passOn;
      return "<tr><td>" + y.year + "</td><td>" + fR(p.la) + "</td>" + [p.wifeIncome, p.taxOnIncomeHim, p.taxOnIncomeHer, p.taxSaving, p.wifeThenChildrenCash].map(function (v) { return "<td>" + (has ? fR(v) : "—") + "</td>"; }).join("") + "<td>" + fR(p.childrenDirect) + "</td></tr>"; }).join("") + "</table>";
  }
  PAGES.pass = function () {
    if (!S.res) return noRes();
    var c = S.c, h = "<h2>" + t("pPass") + "</h2><div class=\"card\"><p>" + t("passText") + "</p>";
    if (!c.spouse.has) h += T('<p class="note">No spouse: the panel shows cash paid directly to the children (taxed as the client\'s lump sum).</p>');
    h += '<p class="note">' + L("The living annuity of the optimised result (Column C). Tax per year is shown for that year's income; the client's tax assumes the client draws it on top of other income.", "Die lewende annuïteit van die geoptimeerde resultaat (Kolom C). Belasting per jaar word getoon vir daardie jaar se inkomste; die kliënt se belasting veronderstel dat die kliënt dit bo-op ander inkomste trek.") + '</p><div class="scroll">' + passTable(false) + "</div>";
    var hn = heirsNote();
    h += (hn ? "<p><b>" + hn + "</b></p>" : "") + T('<p class="note">Estate duty is not considered: a living annuity is generally not dutiable (some commentators disagree). Confirm with the provider that later generations may continue the LA.</p></div>');
    return h;
  };
  PAGES.maths = function () {
    if (!S.res) return noRes();
    var all = S.res.all, h = "<h2>" + t("pMaths") + "</h2>";
    var cols = [["year", T("Year")], ["need", T("Need (after tax)"), 1], ["la0", T("LA start"), 1], ["laRate", T("Drawdown"), 2], ["laIncome", T("LA income"), 1], ["other", T("Other income"), 1], ["withdrawal", T("Voluntary withdrawal"), 1], ["fromReserve", T("from reserve"), 1], ["topUp", T("Reserve top-up"), 1], ["gain", T("Gains realised"), 1], ["taxableGainC", T("Taxable gain (client)"), 1], ["taxableGainS", T("Taxable gain (spouse)"), 1], ["interest", T("Interest"), 1], ["taxClient", T("Tax (client)"), 1], ["taxSpouseExtra", T("Extra tax (spouse)"), 1], ["taxTotal", T("Total tax"), 1], ["marginalRate", T("Marginal rate"), 2], ["afterTax", T("After-tax income"), 1], ["shortfall", T("Shortfall"), 1], ["surplusInvested", T("Surplus invested"), 1], ["laEnd", T("LA end"), 1], ["reserveEnd", T("Money market end"), 1], ["discEnd", T("Voluntary end"), 1], ["discBase", T("Voluntary base cost"), 1]];
    colBtns().forEach(function (k) {
      var r = all[k];
      h += "<details" + (k === "C" ? " open" : "") + "><summary>" + t(k) + "</summary>";
      h += "<h4>" + t("lumpWork") + "</h4>";
      if (!r.lumps.length) h += T('<p class="note">No lump sums.</p>');
      else { var tb = window.TAX_YEARS[S.c.taxYear]; h += '<table class="t"><tr>' + t("lumpCols").map(function (x) { return "<th>" + x + "</th>"; }).join("") + "</tr>" + r.lumps.map(function (l) { var bands = l.table === "withdrawal" ? tb.lumpWithdrawal : tb.lumpRetirement; return '<tr><td class="l">' + esc(lumpName(l.what)) + "</td><td>" + esc(lumpName(l.table)) + "</td><td>" + fR(l.amount) + "</td><td>" + fR(l.earlier) + "</td><td>" + fR(R.bandTax(l.earlier + l.amount, bands)) + "</td><td>" + fR(R.bandTax(l.earlier, bands)) + "</td><td>" + fR(l.tax) + "</td></tr>"; }).join("") + "</table>"; }
      h += "<h4>" + t("mathsTitle") + '</h4><div class="scroll"><table class="t rp-years"><tr>' + cols.map(function (cc) { return "<th>" + cc[1] + "</th>"; }).join("") + R.VIEWS.map(function (v) { return "<th>" + t("view_" + v).slice(0, 3) + " " + T("value") + "</th>"; }).join("") + "</tr>";
      r.rows.forEach(function (y) { var rm = rowMark(k, y.year); h += '<tr class="' + rm.cls + '">' + cols.map(function (cc) { var v = y[cc[0]]; return "<td>" + (cc[2] === 1 ? fN(v) : cc[2] === 2 ? fP(v, 1) : v) + "</td>"; }).join("") + R.VIEWS.map(function (v) { return "<td>" + fN(y.views[v]) + "</td>"; }).join("") + '<td class="rp-mark">' + rm.mark + "</td></tr>"; });
      h += "</table></div></details>";
    });
    var tn = taxNowLater(), P2 = all.prep, defl2 = Math.pow(1 + R.realInflation(S.c), P2.N + P2.ytr);
    var c0 = R.sameWithdrawal(S.c, all.C.strategy, P2, 0).end.value, a0 = R.columnA(S.c, P2, 0).end.value;
    h += '<div class="card"><h4 style="margin-top:0">' + L("How the advantage is split between tax and the premium", "Hoe die voordeel tussen belasting en die premie verdeel word") + '</h4><table class="t"><tr><th class="l">' + L("Step", "Stap") + "</th><th>" + T("Future rands") + "</th><th>" + L("In real terms", "In reële terme") + "</th></tr>" +
      '<tr><td class="l">' + L("Column B less Column A at the premium used (" + fP(S.c.premium.part2, 1) + "), after " + yrsTxt(P2.N), "Kolom B min Kolom A teen die premie gebruik (" + fP(S.c.premium.part2, 1) + "), ná " + yrsTxt(P2.N)) + "</td><td>" + fR(all.C.end.value - all.A.end.value) + "</td><td>" + fR(tn.total / defl2) + "</td></tr>" +
      '<tr><td class="l">' + L("Tax part: the same withdrawals at a premium of 0%, each with its own optimal income", "Belastingdeel: dieselfde onttrekkings teen 'n premie van 0%, elk met sy eie optimale inkomste") + " (" + fR(c0) + " − " + fR(a0) + ")</td><td>" + fR(c0 - a0) + "</td><td>" + fR(tn.taxPart / defl2) + "</td></tr>" +
      '<tr><td class="l">' + L("Premium part: the rest", "Premiedeel: die res") + "</td><td>" + fR(all.C.end.value - all.A.end.value - (c0 - a0)) + "</td><td>" + fR(tn.premPart / defl2) + '</td></tr></table><p class="note">' +
      L("At a premium of 0% compulsory and voluntary funds grow at the same rate, so what is left is the difference in tax; the rest comes from the premium. In real terms = future rands ÷ (1 + " + fP(R.realInflation(S.c), 1) + " inflation) for each year.", "Teen 'n premie van 0% groei verpligte en vrywillige fondse teen dieselfde koers, dus is wat oorbly die verskil in belasting; die res kom uit die premie. In reële terme = toekomstige rand ÷ (1 + " + fP(R.realInflation(S.c), 1) + " inflasie) vir elke jaar.") + "</p></div>";
    h += T('<p class="note">Rand amounts in future rands. Income, withdrawals, top-ups and surplus investments are placed at mid-year (half a year\'s growth before, half after). Tax tables are indexed each year by the tax bracket adjustment; rebates and interest exemptions change as the client and spouse get older.</p>');
    return h;
  };

  /* ---------- adviser pages ---------- */
  PAGES.tax = function () {
    var ty = window.TAX_YEARS[S.c.taxYear], h = "<h2>" + t("pTax") + " — " + esc(ty.label) + "</h2>";
    h += '<div class="card two"><div><h4>Income tax</h4><table class="t"><tr><th>From</th><th>Rate</th><th>Tax at start of band</th></tr>' + ty.brackets.map(function (b) { return "<tr><td>" + fR(b[0]) + "</td><td>" + fP(b[1], 0) + "</td><td>" + fR(R.bandTax(b[0], ty.brackets)) + "</td></tr>"; }).join("") + "</table>";
    h += '<p class="note">Rebates: primary ' + fR(ty.rebates.primary) + ", secondary (65+) " + fR(ty.rebates.secondary) + ", tertiary (75+) " + fR(ty.rebates.tertiary) + ". Interest exemption " + fR(ty.interestExemption.under65) + " / " + fR(ty.interestExemption.from65) + " (65+). CGT inclusion " + fP(ty.cgt.inclusion, 0) + ", annual exclusion " + fR(ty.cgt.annualExclusion) + ", year of death " + fR(ty.cgt.deathExclusion) + ".</p></div>";
    h += "<div><h4>Lump sums — retirement / severance</h4><table class=\"t\">" + ty.lumpRetirement.map(function (b) { return "<tr><td>from " + fR(b[0]) + "</td><td>" + fP(b[1], 0) + "</td></tr>"; }).join("") + "</table><h4>Lump sums — withdrawal</h4><table class=\"t\">" + ty.lumpWithdrawal.map(function (b) { return "<tr><td>from " + fR(b[0]) + "</td><td>" + fP(b[1], 0) + "</td></tr>"; }).join("") + "</table>";
    h += '<p class="note">LA drawdown ' + fP(ty.laMin, 1) + "–" + fP(ty.laMax, 1) + "; LA commutation " + fR(ty.laCommutation) + "; de minimis " + fR(ty.deMinimisAnnuity) + " (annuity part) / " + fR(ty.deMinimisTotal) + " (total). Checked: " + esc(ty.verified) + "</p></div></div>";
    if (S.fileKind === "kcas") return h;
    h += '<div class="card"><h4 style="margin-top:0">Updating the tax tables (each February, after the Budget)</h4><ol>' +
      "<li>Make a copy of this file first (keep the old version).</li>" +
      "<li>Open the HTML file in Notepad (right-click → Open with → Notepad). The first block at the top is marked <b>TAX-YEAR BLOCK</b>; its \"HOW TO UPDATE\" note lists every figure and the SARS / Treasury page where it is published.</li>" +
      "<li>Copy the latest year (for example \"2026/27\"), rename the copy (\"2027/28\"), change the figures that changed, and set CURRENT_TAX_YEAR to the new year. Save.</li>" +
      "<li>Open the file in Edge or Chrome, go to <b>Check calculations</b> and run the checks. A few checks compare against 2026/27 figures and are expected to change; everything else must pass.</li>" +
      "<li>Old client files keep their own tables: open them with More → Open a saved case in this version.</li></ol>" +
      '<p class="note">Alternatively, send the new Budget figures to Claude and ask for the block to be updated.</p></div>';
    return h;
  };
  PAGES.legacy = function () {
    var L = S.legacyIn || (S.legacyIn = { pres: 5e6, ra: 10e6, severance: 1e5, otherIncome: 2e5, gLA: 0.11, gV: 0.12, persons: 2, bracketAdj: 0.03, drawA: 0.06, yearsBeforeRetirement: 0, age: 63, years: 20, finalFrac: 0.5, presWithdrawalFrac: 0, laPct: 0.03 });
    var h = "<h2>" + t("pLegacy") + '</h2><p class="note">Reproduces the old spreadsheet (PPandLAvsVoluntarywithseverancepackage_andLA2025TaxTablesNew.xlsm) exactly, then removes its known flaws one at a time. For reconciliation only.</p>';
    var keys = [["pres", "Preservation fund", "R"], ["ra", "RA / pension", "R"], ["severance", "Severance / earlier lump sums", "R"], ["otherIncome", "LA and other income", "R"], ["gLA", "Growth LA", "%"], ["gV", "Growth voluntary", "%"], ["persons", "CGT persons", ""], ["bracketAdj", "Tax bracket adjustment", "%"], ["drawA", "Column A drawdown", "%"], ["age", "Client age", ""], ["years", "Years to optimise", ""], ["finalFrac", "Final-year withdrawal", "%"], ["presWithdrawalFrac", "Preservation withdrawal (of total)", "%"], ["laPct", "LA drawdown (B)", "%"]];
    h += '<div class="card"><div class="grid">' + keys.map(function (k) { var v = L[k[0]]; return '<div class="field"><label>' + k[1] + '</label><input type="text" data-legacy="' + k[0] + '" data-u="' + k[2] + '" value="' + (k[2] === "%" ? +(v * 100).toFixed(4) : k[2] === "R" ? grp(v) : v) + '"></div>'; }).join("") + '</div><p><button class="btn" data-act="runLegacy">Recalculate</button></p></div>';
    var r = R.runLegacy(L), y1 = r.rows[0];
    var isSample = L.pres === 5e6 && L.ra === 1e7 && L.severance === 1e5 && L.otherIncome === 2e5 && L.gLA === 0.11 && L.gV === 0.12 && L.persons === 2 && L.bracketAdj === 0.03 && L.drawA === 0.06 && L.age === 63 && L.years === 20 && L.finalFrac === 0.5 && L.presWithdrawalFrac === 0 && L.laPct === 0.03;
    var rows = [["Tax on severance (withdrawal table)", r.severanceTax, 13050], ["⅓ taken", r.thirdTaken, 5000000], ["Tax on ⅓", r.thirdTax, 1563750], ["⅓ to voluntary", r.thirdToVoluntary, 3436250], ["Year 1 A income", y1.A.income, 900000], ["Year 1 A tax", y1.A.tax, 311504.57], ["Year 1 A after tax", y1.A.after, 588495.43], ["Year 1 B LA income", y1.B.laIncome, 300000], ["Year 1 B LA tax", y1.B.laTax, 80382.21], ["Year 1 B voluntary withdrawal", y1.B.withdrawal, 368877.64], ["Year 1 B total after tax", y1.B.totalAfter, 588495.43], ["End A: LA", r.A_end, 39799466], ["End A: adjustment", r.A_adjustment, 1677775], ["End A: total", r.A_final, 41477240], ["End B: LA", r.B_la_end, 46609571], ["End B: voluntary", r.B_vol_end, 1562567], ["End B: total", r.B_final, 48172139], ["Total tax A", r.totalTaxA, 11033511], ["Total tax B", r.totalTaxB, 6883157], ["Optimiser target (E232)", r.optimiserTarget, 37951401]];
    h += '<div class="card"><h4 style="margin-top:0">Legacy mode</h4><table class="t"><tr><th class="l">Item</th><th>Tool</th>' + (isSample ? "<th>Spreadsheet</th><th>Difference</th>" : "") + "</tr>" + rows.map(function (x) { return '<tr><td class="l">' + x[0] + "</td><td>" + x[1].toFixed(2) + "</td>" + (isSample ? "<td>" + x[2].toFixed(2) + '</td><td class="' + (Math.abs(x[1] - x[2]) < 1 ? "ok" : "no") + '">' + (x[1] - x[2]).toFixed(2) + "</td>" : "") + "</tr>"; }).join("") + "</table></div>";
    var steps = [["0. Old spreadsheet as is", {}], ["1. Severance on the retirement/severance table", { severanceOnRetirementTable: true }], ["2. Other income grows at its own rate (3%)", { otherIncomeGrowth: 0.03 }], ["3. 2026/27 tax tables, R50 000 CGT exclusion", { currentTables: true }], ["4. Proper CGT; B grossed up to A's income", { properCGT: true, grossUp: true }], ["5. Like-for-like: both columns cashed out on death", { cashOnDeath: true }]];
    var fl = {}; h += '<div class="card"><h4 style="margin-top:0">Removing the old flaws one at a time</h4><table class="t"><tr><th class="l">Correction (cumulative)</th><th>A</th><th>B</th><th>B − A</th><th>Total tax A</th><th>Total tax B</th></tr>';
    steps.forEach(function (s) { fl = Object.assign({}, fl, s[1]); var x = R.runLegacy(L, fl), A = fl.cashOnDeath ? x.cash.A : x.A_final, B = fl.cashOnDeath ? x.cash.B : x.B_final; h += '<tr><td class="l">' + s[0] + "</td><td>" + fR(A) + "</td><td>" + fR(B) + "</td><td>" + fR(B - A) + "</td><td>" + fR(x.totalTaxA) + "</td><td>" + fR(x.totalTaxB) + "</td></tr>"; });
    h += "</table></div>";
    return h;
  };
  PAGES.tests = function () {
    var h = "<h2>" + t("pTests") + '</h2><p class="note">Runs automatic checks of every calculation (tax tables and rebates, lump-sum aggregation, CGT, the two-pot limits, the end views, and the reproduction of the old spreadsheet). Use it after changing the tax tables or receiving a new version of the tool.</p><p><button class="btn" data-act="runTests">' + t("testsRun") + "</button></p>";
    if (S.tests) { h += "<p><b>" + S.tests.passed + " / " + S.tests.total + "</b> " + t("passed") + '</p><table class="t">' + S.tests.results.map(function (r) { return '<tr><td class="l ' + (r.pass ? "ok" : "no") + '">' + (r.pass ? "✓ " : "✗ ") + esc(r.name) + "</td><td>" + (typeof r.got === "number" ? r.got.toFixed(2) : String(r.got)) + "</td></tr>"; }).join("") + "</table>"; }
    return h;
  };

  /* ---------- shared with the report / export section ---------- */
  window.RTO_UI = { S: S, t: t, esc: esc, grp: grp, fR: fR, fM: fM, fP: fP, fAx: fAx, fN: fN, lineChart: lineChart, stackChart: stackChart,
    taxOnlyWithdrawal: taxOnlyWithdrawal, colBtns: colBtns, drawText: drawText, drawWords: drawWords, cpiText: cpiText, t6Html: t6Html, t6Rec: t6Rec, T: T, L: L, lumpName: lumpName, yrsTxt: yrsTxt, pageFooterCss: pageFooterCss, modal: modal, yearTableHtml: yearTableHtml, derive: derive, firmDefaults: firmDefaults, normalizeCase: normalizeCase, fmtDate: fmtDate, isLocked: isLocked, lifeExpAge: lifeExpAge, fundName: fundName, growthLine: growthLine, planWords: planWords, planShort: planShort, beSentence: beSentence, verdictText: verdictText, sensTable: sensTable,
    recHtml: recHtml, recKind: recKind, numberDoc: numberDoc, headline: headline, headDetail: headDetail, netTax: netTax, testedText: testedText, getText: getText, costText: costText, costNote: costNote, whyNotMore: whyNotMore, noteItems: noteItems, betterOff: betterOff, betterOffText: betterOffText, whyBenefits: whyBenefits, whyTax: whyTax, whyBrackets: whyBrackets, compareTable: compareTable, compareCharts: compareCharts, passTable: passTable,
    shortfallHtml: shortfallHtml, heirsNote: heirsNote, taxNowLater: taxNowLater, taxOverPlan: taxOverPlan, bracketChart: bracketChart, avgRateChart: avgRateChart, rulesHtml: rulesHtml, viewLabel: viewLabel,
    sameStrategy: sameStrategy, premiumCurve: premiumCurve, curveHtml: curveHtml, part2Of: part2Of, clone: clone, today: today, safeName: safeName, download: download,
    newCase: newCase, saveForClient: saveForClient, passYear: passYear, recomputeNow: function () { recompute(); renderNav(); renderPage(); } };
  /* ---------- shell ---------- */
  var NAV = [["grpInputs", ["client", "pension", "voluntary", "income", "premium", "assump"]], ["grpResults", ["rec", "why", "years", "t6", "compare", "pass", "maths"]], ["grpAdviser", ["tax", "tests"]]];
  var PKEY = { client: "pClient", pension: "pPension", voluntary: "pVoluntary", income: "pIncome", premium: "pPremium", assump: "pAssump", rec: "pRec", why: "pWhy", years: "pYears", t6: "pT6", compare: "pCompare", pass: "pPass", maths: "pMaths", tax: "pTax", legacy: "pLegacy", tests: "pTests" };
  /* v1.0.4: the essence of the result, always in view below the menu. */
  function statusHtml() {
    var all = S.res.all, C = all.C, A = all.A, k = recKind(), pc = wPct(C), q = netTax(), y = beYear(), same = sameStrategy(C.strategy, A.strategy), g = A.end.value > 0 ? C.end.value / A.end.value - 1 : 0, h = "<b>" + t("pRec") + "</b>";
    function row(a, b) { h += '<div class="st-r"><span>' + a + "</span>" + b + "</div>"; }
    h += k === "withdraw" || k === "free" ? '<div class="st-m">' + (pc != null ? L("Withdraw ", "Onttrek ") + fP(pc, 1) : L("Withdraw", "Onttrek")) + "</div><div>" + fR(wTotal(C)) + "</div>" : '<div class="st-m">' + L("No withdrawal", "Geen onttrekking") + "</div>";
    if (C.start.la >= 1) row(L("Income from living annuity", "Inkomste uit lewende annuïteit"), drawWords(C));
    if (!same) {
      row(L("Net tax effect (real terms)", "Netto belastingeffek (reële terme)"), q.kind === "neutral" ? L("close to neutral", "byna neutraal") : (q.kind === "saving" ? L("saving of ", "besparing van ") : L("cost of ", "koste van ")) + fT(q.net));
      if (y) row(L("Better off", "Beter af"), L("from year ", "vanaf jaar ") + y);
      if (C.sustainable && Math.abs(g) >= 0.001) row(L("Capital after " + yrsTxt(periodN()), "Kapitaal ná " + yrsTxt(periodN())), fP(Math.abs(g), 0).replace(/^0\s?%/, "<1%") + (g > 0 ? L(" more than with no withdrawal", " meer as sonder \u2019n onttrekking") : L(" less than with no withdrawal", " minder as sonder \u2019n onttrekking")));
    }
    if (!C.sustainable) h += '<div class="st-w">' + L("Warning: the income does not last.", "Waarskuwing: die inkomste hou nie.") + "</div>";
    return h;
  }
  function renderNav() {
    var h = "";
    NAV.forEach(function (g) { h += '<div class="grp' + (g[0] === "grpAdviser" ? " adv-only" : "") + '">' + t(g[0]) + "</div>"; g[1].forEach(function (p) { h += '<a href="#" class="' + (S.page === p ? "on " : "") + (g[0] === "grpAdviser" ? "adv-only" : "") + '" data-page="' + p + '">' + t(PKEY[p]) + "</a>"; }); });
    var st = "";
    if (S.res) st = statusHtml();
    else st = t("noResults");
    h += '<div class="status">' + st + "</div>";
    $("nav").innerHTML = h;
  }
  function renderPage() { $("main").innerHTML = PAGES[S.page](); updateLive(); }
  function render() { renderNav(); if (["rec", "why", "years", "t6", "compare", "pass", "maths"].indexOf(S.page) >= 0 || !$("main").innerHTML) renderPage(); else updateLive(); }
  function download(name, text, type) { var a = document.createElement("a"); a.href = URL.createObjectURL(new Blob([text], { type: type || "application/json" })); a.download = name; document.body.appendChild(a); a.click(); setTimeout(function () { URL.revokeObjectURL(a.href); a.remove(); }, 500); }
  function safeName(s) { return String(s || "client").replace(/[\u2013\u2014]/g, "-").replace(/[^A-Za-z0-9\u00C0-\u017F ._-]/g, "").replace(/\s+/g, " ").trim() || "client"; }

  /* ---------- dialogs and saving (v0.7) ---------- */
  function modal(html, buttons, withPw, cb) {
    (function (resolve) {
      var bg = document.createElement("div"); bg.className = "modal-bg";
      bg.innerHTML = '<div class="modal">' + html + (withPw ? '<input type="password" id="modalPw" autocomplete="off"><div class="modal-err" id="modalErr"></div>' : "") +
        '<div class="btnrow">' + buttons.map(function (b, i) { return '<button class="btn' + (i === 0 ? " gold" : "") + '" data-mb="' + b[0] + '">' + esc(b[1]) + "</button>"; }).join(" ") + "</div></div>";
      document.body.appendChild(bg);
      var pw = bg.querySelector("#modalPw"); if (pw) pw.focus();
      bg.addEventListener("click", function (e) { var b = e.target.closest("[data-mb]"); if (!b) return; e.stopPropagation(); var r = { button: b.getAttribute("data-mb"), pw: pw ? pw.value : null, close: function () { bg.remove(); }, error: function (m) { bg.querySelector("#modalErr").textContent = m; } }; if (r.button === "cancel" || !withPw) bg.remove(); resolve(r); });
    })(cb);
  }
  function firmFromCase() { return { assumptions: clone(S.c.assumptions), premium: { answers: clone(S.c.premium.answers), weights: clone(S.c.premium.weights) }, years: S.c.client.judgeYears || 20 }; }
  function fileName() { return "Retirement plan - " + safeName(S.c.client.name) + ".html"; }
  function saveForClient() {
    var c = S.c, af = S.lang === "af";
    if (!c.client.name || !c.client.birthDate) { alert(T("Enter the client's name and birth date first (screen “Client and spouse”).")); return; }
    var pw = window.RTO_CONTAINER.clientPw(c.client.birthDate);
    var html = af ? "<h3>Stoor vir kliënt</h3><ul><li>'n Nuwe lêer word geskep vir <b>" + esc(c.client.name) + "</b>: <i>" + esc(fileName()) + "</i>. Stoor dit in die kliënt se eie lêergids.</li><li>Die kliënt se naam, geboortedatum en geslag (en dié van die gade) word in die lêer <b>gesluit</b>. Inkomste, fondse, beleggings, premie en aannames bly veranderbaar.</li><li>Die lêer maak oop met die kliënt se geboortedatum as wagwoord (<b>" + pw + "</b>) of met die meesterwagwoord. Alles daarin is versleutel.</li><li>Hierdie meesterlêer word nie verander nie; die kliënt se besonderhede word nie daarin gestoor nie.</li></ul>"
      : "<h3>Save for client</h3><ul><li>A new file is created for <b>" + esc(c.client.name) + "</b>: <i>" + esc(fileName()) + "</i>. Save it in the client's own folder.</li><li>The client's name, birth date and sex (and the spouse's) are <b>locked</b> in that file. Income, funds, investments, premium and assumptions stay changeable.</li><li>The file opens with the client's birth date as the password (<b>" + pw + "</b>) or with the master password. Everything in it is encrypted.</li><li>This master file is not changed; the client's details are not stored in it.</li></ul>";
    modal(html, [["ok", af ? "Stoor" : "Save"], ["cancel", af ? "Kanselleer" : "Cancel"]], false, function (r) {
      if (r.button !== "ok") return;
      window.RTO_CONTAINER.buildClientFile(c, window.RTO_FIRM || firmDefaults()).then(function (txt) { return window.RTO_CONTAINER.saveFile(fileName(), txt); })
        .then(function (ok) { if (ok) S.savedForClient = true; }).catch(function (err) { alert(T("Could not save: ") + err.message); });
    });
  }
  function saveThisFile() {
    window.RTO_CONTAINER.resaveClientFile(S.c, (window.RTO_CTX && window.RTO_CTX.firm) || firmDefaults()).then(function (txt) { return window.RTO_CONTAINER.saveFile(fileName(), txt); })
      .catch(function (err) { alert(T("Could not save: ") + err.message); });
  }
  function saveFirmDefaults() {
    var af = S.lang === "af", g = S.c.assumptions;
    var html = af ? "<h3>Stoor as maatskappy-verstekwaardes</h3><p>Dit verander die aannames en premie waarmee <b>almal</b> begin wanneer die meesterlêer oopgemaak word: groei " + fP(g.growth, 1) + ", geldmark " + fP(g.conservative, 1) + ", inflasie " + fP(g.inflation, 1) + ", inflasie vir reële terme " + fP(R.realInflation(S.c), 1) + ", skaalaanpassing " + fP(g.bracketIndexation, 1) + ", premie " + fP(part2Of(S.c), 1) + ", tydperk " + yrsTxt(S.c.client.judgeYears || 20) + ".</p><p>'n Nuwe meesterlêer word geskep. Stoor dit oor <i>Retirement Tax Optimiser.html</i> in die instrument se lêergids. Geen kliëntbesonderhede word daarin gestoor nie.</p><p>Tik die meesterwagwoord om voort te gaan:</p>"
      : "<h3>Save as firm defaults</h3><p>This changes the assumptions and premium that <b>everyone</b> starts with when the master file is opened: growth " + fP(g.growth, 1) + ", money market " + fP(g.conservative, 1) + ", inflation " + fP(g.inflation, 1) + ", inflation for real terms " + fP(R.realInflation(S.c), 1) + ", tax bracket adjustment " + fP(g.bracketIndexation, 1) + ", premium " + fP(part2Of(S.c), 1) + ", period " + yrsTxt(S.c.client.judgeYears || 20) + ".</p><p>A new master file is created. Save it over <i>Retirement Tax Optimiser.html</i> in the tool's folder. No client details are stored in it.</p><p>Type the master password to continue:</p>";
    modal(html, [["ok", af ? "Stoor" : "Save"], ["cancel", af ? "Kanselleer" : "Cancel"]], true, function (r) {
      if (r.button !== "ok") return;
      window.RTO_CONTAINER.checkMaster(r.pw).then(function (ok) {
        if (!ok) { r.error(af ? "Daardie wagwoord is nie korrek nie." : "That password is not correct."); return; }
        r.close();
        var firm = firmFromCase();
        window.RTO_CONTAINER.buildMasterFile(firm, r.pw).then(function (txt) { return window.RTO_CONTAINER.saveFile("Retirement Tax Optimiser.html", txt); })
          .then(function (saved) { if (saved) { window.RTO_FIRM = firm; if (window.RTO_CTX) window.RTO_CTX.firm = firm; } })
          .catch(function (err) { alert(T("Could not save: ") + err.message); });
      });
    });
  }

  function onClick(e) {
    var a = e.target.closest("[data-page],[data-act],[data-lang]");
    if (!a) { var m = document.getElementById("moreMenu"); if (m && !e.target.closest(".more")) m.classList.remove("open"); return; }
    if (a.hasAttribute("data-page")) { e.preventDefault(); S.page = a.getAttribute("data-page"); renderNav(); renderPage(); window.scrollTo(0, 0); return; }
    if (a.hasAttribute("data-lang")) { S.lang = a.getAttribute("data-lang"); setPrepared(); document.querySelectorAll("[data-lang]").forEach(function (b) { b.classList.toggle("on", b.getAttribute("data-lang") === S.lang); }); applyStatic(); renderNav(); renderPage(); return; }
    var act = a.getAttribute("data-act"), menu = document.getElementById("moreMenu");
    if (act === "moreMenu") { menu.classList.toggle("open"); return; }
    if (menu) menu.classList.remove("open");
    if (act === "growthInfl") { e.preventDefault(); S.c.income.growth = null; renderPage(); schedule(); return; }
    if (act === "toggleB") { S.c.settings = S.c.settings || {}; S.c.settings.hideTaxFree = !a.checked; renderPage(); return; }
    if (act === "yearPlan") { S.yearPlan = a.getAttribute("data-k"); renderPage(); return; }
    if (act === "resetDefaults") { var fd = firmDefaults(); if (a.getAttribute("data-where") === "premium") S.c.premium = fd.premium; else { S.c.assumptions = fd.assumptions; S.c.client.judgeYears = fd.years; S.c.client.incomeManual = false; derive(S.c); } renderPage(); schedule(); }
    if (act === "addFund") { S.c.funds.push({ kind: "ra", label: "", vested: 0, savings: 0, retirement: 0, onceOffUsed: false }); renderPage(); schedule(); }
    if (act === "delFund") { S.c.funds.splice(+a.getAttribute("data-i"), 1); renderPage(); schedule(); }
    if (act === "curve") { a.textContent = t("recalcing"); setTimeout(function () { premiumCurve(); $("curve").innerHTML = curveHtml(); }, 30); }
    if (act === "runTests") { S.tests = window.RTO_TESTS.run(); renderPage(); }
    if (act === "runLegacy") { document.querySelectorAll("[data-legacy]").forEach(function (el) { var u = el.getAttribute("data-u"), v = num(el.value); S.legacyIn[el.getAttribute("data-legacy")] = u === "%" ? v / 100 : v; }); renderPage(); }
    if (act === "applyTax") { try { var o = JSON.parse($("taxjson").value); Object.keys(window.TAX_YEARS).forEach(function (k) { delete window.TAX_YEARS[k]; }); Object.assign(window.TAX_YEARS, o); $("taxmsg").textContent = T("Applied for this session."); schedule(); } catch (err) { $("taxmsg").textContent = T("Not valid: ") + err.message; } }
    if (act === "saveClient") { saveForClient(); return; }
    if (act === "save") { saveThisFile(); return; }
    if (act === "saveDefaults") { saveFirmDefaults(); return; }
    if (act === "open") {
      var af = S.lang === "af";
      modal(af ? "<h3>Werk 'n ouer kliëntlêer by na hierdie weergawe</h3><p>Gebruik dit <b>net nadat 'n nuwe weergawe van die instrument vrygestel is</b>, om 'n kliënt se ouer lêer op datum te bring (nuutste belastingtabelle, berekeninge en bewoording). Die kliënt se eie premie en tydperk bly behoue; gebruik <i>Herstel na maatskappy-verstekwaardes</i> (skerms “Premie” en “Aannames”) vir die huidige verstekwaardes.</p><ol><li>Kies die kliënt se ouer lêer. Net sy syfers word gelees; die ou instrument daarin word geïgnoreer.</li><li>Kontroleer die skerms (ouer lêers vra een keer vir die geboortedatums).</li><li>Gebruik <b>Stoor vir kliënt</b> om die ou lêer in die kliënt se lêergids te vervang.</li></ol><p>Vir gewone werk dubbelklik net op die kliënt se lêer.</p>"
        : "<h3>Update an older client file to this version</h3><p>Use this <b>only after a new version of the tool has been released</b>, to bring a client's older file up to date (latest tax tables, calculations and wording). The client's own premium and period are kept; use <i>Reset to firm defaults</i> (screens “Premium” and “Assumptions”) for the current defaults.</p><ol><li>Choose the client's older file. Only the client's figures are read; the old tool inside it is ignored.</li><li>Check the screens (older files ask once for the birth dates).</li><li>Use <b>Save for client</b> to replace the old file in the client's folder.</li></ol><p>For normal work, just double-click the client's file.</p>",
        [["ok", af ? "Kies lêer…" : "Choose file…"], ["cancel", af ? "Kanselleer" : "Cancel"]], false, function (r) { if (r.button === "ok") $("fileOpen").click(); });
    }
    if (act === "new") { if (confirm(T("Start a new, empty case? Unsaved changes will be lost."))) { S.c = newCase(); S.page = "client"; renderPage(); recompute(); } }
    if (act === "print" || act === "printT6" || act === "excel" || act === "outcome" || act === "clientCopy") { if (!S.res) { alert(t("noResults")); return; } window.RTO_EXPORT[act](); return; }
    if (act === "sample") { S.c = sampleCase(); renderPage(); recompute(); }
    if (act === "example") { var w = a.getAttribute("data-ex"), ex = window.exampleClient(w), nc = newCase(); S.c = Object.assign(nc, clone(ex), { premium: nc.premium, assumptions: clone(window.FIRM_DEFAULTS), meta: nc.meta }); renderPage(); recompute(); }
  }
  function loadCase(o) { S.c = normalizeCase(Object.assign(newCase(), o.case || o)); S.page = "rec"; renderPage(); recompute(); }
  function onFile(e) {
    var f = e.target.files[0]; if (!f) return;
    var rd = new FileReader(); rd.onload = function () { try { var txt = rd.result, o;
      if (/id="rto-payload"/.test(txt)) { window.RTO_CONTAINER.readClientFile(txt).then(function (cs) { if (!cs) throw new Error(T("this file has no saved case in it")); loadCase(cs); }).catch(function () { alert(T("Could not read the case file: ") + T("it was not saved with this master password, or it has been altered.")); }); return; }
      if (/^\s*</.test(txt)) { var m = txt.match(/var RTO_PRELOADED_CASE = (\{[^\n]*?\});\s*\/\* the client's case/); if (!m) throw new Error(T("this file has no saved case in it")); o = JSON.parse(m[1]); }
      else o = JSON.parse(txt); loadCase(o); } catch (err) { alert(T("Could not read the case file: ") + err.message); } };
    rd.readAsText(f); e.target.value = "";
  }
  /* Printed page footer: verse, firm details and (v0.7) copyright / confidentiality with the client's name. */
  function pageFooterCss(first) {
    var af = S.lang === "af", nm = (S.c && S.c.client && S.c.client.name) || "";
    var q = function (x) { return String(x).replace(/\\/g, "\\\\").replace(/"/g, '\\"'); };
    var verse = af ? "\\201C Vertrou jou werk aan die Here toe, dan sal jou planne slaag.\\201D  (Spreuke 16:3)" : "\\201C Commit to the Lord whatever you do, and your plans will succeed.\\201D  (Proverbs 16:3)";
    var firm = "Kanaan Asset Managers  \\00B7  Kanaan Trust IT 676/97  \\00B7  " + (af ? "Gemagtigde Finansi\\00EBledienste-verskaffer" : "Authorised Financial Services Provider") + " FSP 528  \\00B7  " + (af ? "Peter Hulettweg 1" : "1 Peter Hulett Rd") + ", Salt Rock, 4420  \\00B7  Tel 031 561 2208  \\00B7  www.kanaantrust.com";
    var copy = "\\00A9 2026 Kanaan Asset Managers  \\00B7  " + (af ? "Vertroulik" + (nm ? ": opgestel vir " + q(nm) + " alleen" : "") + "  \\00B7  Moet nie aanstuur nie" : "Confidential" + (nm ? ": prepared for " + q(nm) + " only" : "") + "  \\00B7  Please do not forward");
    var foot = '"' + verse + "\\A " + firm + "\\A " + copy + '"';
    return "@media print{@page{@bottom-center{content:" + foot + "}}@page :first{" + (first ? "@bottom-center{content:" + foot + ';border-top:.6pt solid #c9bda6}@bottom-right{content:counter(page) " / " counter(pages)}' : "@bottom-center{content:none;border:0}") + "}}";
  }
  function applyStatic() {
    document.querySelectorAll("[data-t]").forEach(function (el) { el.textContent = t(el.getAttribute("data-t")); });
    document.querySelectorAll("[data-th]").forEach(function (el) { el.innerHTML = t(el.getAttribute("data-th")); });
    document.documentElement.lang = S.lang === "af" ? "af" : "en";
    var ps = document.getElementById("pageLang"); if (ps) ps.textContent = pageFooterCss();
  }

  /* ---------- start (v0.7): the loader has decrypted this file and passes its context in window.RTO_CTX ---------- */
  function setPrepared() {
    var pf = document.getElementById("preparedFor"); if (!pf) return;
    var af = S.lang === "af", v = (af ? "weergawe " : "version ") + (S.savedVersion || window.RTO_VERSION);
    pf.textContent = S.fileKind === "client" ? (af ? "Opgestel vir " : "Prepared for ") + (S.c.client.name || "") + (af ? " · Vertroulik · gestoor met " : " · Confidential · saved with ") + v : (af ? "Meester · " : "Master · ") + v;
  }
  function boot() {
    var C = window.RTO_CTX || { kind: "master", access: "adviser", dev: true };
    S.fileKind = C.kind; S.access = C.access; S.today = new Date();
    if (C.firm) window.RTO_FIRM = C.firm;
    if (C.lang) S.lang = C.lang;
    document.body.classList.add("file-" + C.kind);
    if (C.access === "client") document.body.classList.add("client");
    S.c = C.case ? normalizeCase(Object.assign(newCase(), clone(C.case))) : newCase();
    if (C.case) S.page = "rec";
    var cb = document.getElementById("clientBanner"); if (cb && C.kind === "client") cb.style.display = "block";
    S.savedVersion = C.savedVersion || window.RTO_VERSION;
    setPrepared();
    document.querySelectorAll("[data-lang]").forEach(function (b) { b.classList.toggle("on", b.getAttribute("data-lang") === S.lang); });
    document.addEventListener("click", onClick);
    document.addEventListener("input", function (e) { if (e.target.tagName !== "SELECT" && e.target.type !== "checkbox") onInput(e); });
    document.addEventListener("change", onInput);
    document.addEventListener("focusout", onBlur);
    $("fileOpen").addEventListener("change", onFile);
    window.addEventListener("beforeunload", function (e) { if (S.fileKind === "master" && S.c && S.c.client && S.c.client.name && !S.savedForClient) { e.preventDefault(); e.returnValue = ""; } });
    applyStatic(); renderNav(); renderPage(); recompute();
  }
  if (document.readyState === "loading") window.addEventListener("DOMContentLoaded", boot); else setTimeout(boot, 0);
})();
