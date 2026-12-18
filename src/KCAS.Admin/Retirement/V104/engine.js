/* =====================================================================
   RETIREMENT TAX OPTIMISER — CALCULATION ENGINE
   Kanaan Asset Managers
   ---------------------------------------------------------------------
   Plain JavaScript, pure functions, no UI.  Every rand figure the tool
   shows comes from the functions in this section.
   Sections:
     1. Tax primitives  (income tax, lump sums, CGT, indexation)
     2. Two-pot / eligibility rules
     3. Legacy mode      (reproduces the old spreadsheet; reconciliation only)
     4. Projection engine (the corrected model, §6 of the brief)
     5. Strategy search, break-even premium, benefits
   ===================================================================== */
(function (root) {
  "use strict";
  var TY = root.TAX_YEARS, CUR = root.CURRENT_TAX_YEAR;
  if (!TY && typeof require !== "undefined") { var t = require("./taxyears.js"); TY = t.TAX_YEARS; CUR = t.CURRENT_TAX_YEAR; }

  /* ---------------------------------------------------------------
     1. TAX PRIMITIVES
     --------------------------------------------------------------- */

  /** Tax on amount x from a table of [lowerBound, rate] bands (progressive). */
  function bandTax(x, bands) {
    if (!(x > 0)) return 0;
    var tax = 0;
    for (var i = 0; i < bands.length; i++) {
      var lo = bands[i][0], hi = i + 1 < bands.length ? bands[i + 1][0] : Infinity;
      if (x <= lo) break;
      tax += (Math.min(x, hi) - lo) * bands[i][1];
    }
    return tax;
  }
  /** Marginal rate at x. */
  function marginalRate(x, bands) {
    var r = bands[0][1];
    for (var i = 0; i < bands.length; i++) if (x > bands[i][0]) r = bands[i][1];
    return r;
  }
  /** Scale band lower bounds by factor f. */
  function scaleBands(bands, f) { return bands.map(function (b) { return [b[0] * f, b[1]]; }); }

  /**
   * Year-specific tax table: base tax year indexed by (1+idx)^n.
   * Brackets and rebates are indexed; interest exemption and CGT
   * exclusions are kept flat unless indexExemptions is true.
   */
  function indexedTable(base, idx, n, indexExemptions) {
    var f = Math.pow(1 + idx, n), fe = indexExemptions ? f : 1;
    return {
      brackets: scaleBands(base.brackets, f),
      rebates: { primary: base.rebates.primary * f, secondary: base.rebates.secondary * f, tertiary: base.rebates.tertiary * f },
      interestExemption: { under65: base.interestExemption.under65 * fe, from65: base.interestExemption.from65 * fe },
      cgt: { inclusion: base.cgt.inclusion, annualExclusion: base.cgt.annualExclusion * fe, deathExclusion: base.cgt.deathExclusion * fe },
      lumpRetirement: base.lumpRetirement, lumpWithdrawal: base.lumpWithdrawal,
      laMin: base.laMin, laMax: base.laMax, factor: f
    };
  }
  function rebateFor(age, tbl) {
    var r = tbl.rebates.primary;
    if (age >= 65) r += tbl.rebates.secondary;
    if (age >= 75) r += tbl.rebates.tertiary;
    return r;
  }
  /** Normal income tax for an individual of a given age. */
  function incomeTax(taxable, age, tbl) {
    return Math.max(bandTax(taxable, tbl.brackets) - rebateFor(age, tbl), 0);
  }
  function interestExemption(age, tbl) { return age >= 65 ? tbl.interestExemption.from65 : tbl.interestExemption.under65; }

  /**
   * Lump-sum tax with aggregation (§5.4):
   *   tax = table(this + all earlier lump sums) − table(earlier lump sums)
   * `kind` is "retirement" (retirement/severance/death table) or "withdrawal".
   */
  function lumpSumTax(amount, earlier, kind, tbl) {
    var bands = kind === "withdrawal" ? tbl.lumpWithdrawal : tbl.lumpRetirement;
    earlier = earlier || 0;
    return Math.max(bandTax(amount + earlier, bands) - bandTax(earlier, bands), 0);
  }

  /** Taxable capital gain for one person (net gain → after exclusion × inclusion). */
  /* Inflation used to show future amounts "in real terms" (v0.8.2, display only). The client's own cost of living is assumptions.inflation. */
  function realInflation(c) { var r = c.assumptions.realInflation; return typeof r === "number" && isFinite(r) ? r : 0.05; }
  function taxableGain(netGain, exclusion, inclusion) { return Math.max(netGain - exclusion, 0) * inclusion; }

  /* ---------------------------------------------------------------
     2. TWO-POT / ELIGIBILITY
     --------------------------------------------------------------- */
  /**
   * How much of a retirement-fund bucket may be taken in cash at retirement.
   * bucket = {vested, savings, retirement, kind}
   * kind: "pension" | "provident" | "providentVested" | "preservation" | "ra"
   * Rules (§5.5, §5.6):
   *  - vested: up to ⅓ in cash (provident vested rights: all of it)
   *  - savings component: may be taken in full (retirement lump-sum table)
   *  - retirement component: must be annuitised
   *  - de minimis: if retirement component + ⅔ of vested ≤ R240 000 → all cashable
   */
  function cashableAtRetirement(b, tax) {
    tax = tax || TY[CUR];
    var vested = b.vested || 0, savings = b.savings || 0, retirement = b.retirement || 0;
    var total = vested + savings + retirement;
    var annuitisable = retirement + (b.kind === "providentVested" ? 0 : vested * 2 / 3);
    if (annuitisable <= tax.deMinimisAnnuity) return { max: total, deMinimis: annuitisable > 0, total: total };
    var vestedCash = b.kind === "providentVested" ? vested : vested / 3;
    return { max: vestedCash + savings, deMinimis: false, total: total };
  }
  /**
   * Amount eligible for a once-off pre-retirement withdrawal (withdrawal table).
   * Only the vested component of a preservation fund (or of pension/provident
   * money moved to a preservation fund on leaving the employer before
   * retirement), and only if the once-off withdrawal is not used yet.
   * RAs are never eligible.
   */
  function preRetirementEligible(b) {
    if (b.kind === "ra" || b.kind === "providentVested") return 0;
    if ((b.kind === "pension" || b.kind === "provident") && !b.mayResign) return 0;   // at the employer: only if he may resign (withdrawal benefit) rather than retire
    if (b.kind === "preservation" && b.onceOffUsed) return 0;
    return b.vested || 0;
  }

  /* ---------------------------------------------------------------
     3. LEGACY MODE — reproduces "PPandLAvsVoluntarywithseverancepackage_
        andLA2025TaxTablesNew.xlsm" (sheets Summary / no / var / TBA).
        Used only to reconcile; each `flags` switch removes one of the
        old spreadsheet's known flaws (§7) so the user can see its effect.
     --------------------------------------------------------------- */
  var LEGACY_TABLE = {   // the tables inside the old file (2023/24 = 2024/25 = 2025/26)
    brackets: TY["2025/26"].brackets,
    thresholds: [[0, 95750], [65, 148217], [75, 165689]],
    lumpRetirement: TY["2025/26"].lumpRetirement, lumpWithdrawal: TY["2025/26"].lumpWithdrawal,
    cgtInclusion: 0.40, cgtExclusion: 40000
  };

  function runLegacy(inp, flags) {
    flags = flags || {};
    var N = inp.years, idx = inp.bracketAdj, gLA = inp.gLA, gV = inp.gV, P = inp.persons;
    var ytr = inp.yearsBeforeRetirement || 0;
    // --- table for projection year t (legacy: indexed from year 1; corrected: 2026/27 in year 1)
    function tableFor(t) {
      if (flags.currentTables) {
        var base = TY[CUR], tb = indexedTable(base, idx, t - 1 + ytr, false);
        return { brackets: tb.brackets, rebate: function (age) { return rebateFor(age, tb); }, cgtExcl: base.cgt.annualExclusion, factor: tb.factor };
      }
      var f = Math.pow(1 + idx, t + ytr);
      var br = scaleBands(LEGACY_TABLE.brackets, f);
      return {
        brackets: br, factor: f, cgtExcl: LEGACY_TABLE.cgtExclusion,
        rebate: function (age) {   // old file: rebate = age threshold × 18 %
          var th = LEGACY_TABLE.thresholds[0][1];
          LEGACY_TABLE.thresholds.forEach(function (r) { if (age >= r[0]) th = r[1]; });
          return th * f * 0.18;
        }
      };
    }
    function T(x, age, tb) { return Math.max(bandTax(x, tb.brackets) - tb.rebate(age), 0); }
    var lumpTbl = { lumpRetirement: scaleBands(LEGACY_TABLE.lumpRetirement, Math.pow(1 + idx, ytr)), lumpWithdrawal: LEGACY_TABLE.lumpWithdrawal };

    var out = { flags: flags, rows: [] };
    // Severance / earlier lump sums (Summary!D7)
    out.severanceTax = flags.severanceOnRetirementTable
      ? lumpSumTax(inp.severance, 0, "retirement", lumpTbl)
      : bandTax(inp.severance, LEGACY_TABLE.lumpWithdrawal);
    var total = inp.pres + inp.ra;
    // Preservation-fund withdrawal before retirement (var!D11)
    var wAmt = total * inp.presWithdrawalFrac;
    out.presTax = lumpSumTax(wAmt, inp.severance, "withdrawal", lumpTbl);
    var volStart = (wAmt - out.presTax) * Math.pow(1 + gV, ytr);
    var compAtRet = total * (1 - inp.presWithdrawalFrac) * Math.pow(1 + gLA, ytr);
    // ⅓ at retirement (var!D13)
    var third = compAtRet / 3;
    out.thirdTaken = third;
    out.thirdTax = lumpSumTax(third, wAmt + inp.severance, "retirement", lumpTbl);
    out.thirdToVoluntary = third - out.thirdTax;
    var LA_B = compAtRet * 2 / 3, V = volStart + out.thirdToVoluntary, base = V;
    out.laB0 = LA_B; out.vol0 = V;
    var LA_A = total * Math.pow(1 + gLA, ytr);
    var taxA = 0, taxB = out.presTax + out.thirdTax, adj = 0;
    var otherGrowth = flags.otherIncomeGrowth != null ? flags.otherIncomeGrowth : inp.drawA;
    for (var t = 1; t <= N; t++) {
      var tb = tableFor(t), age = inp.age + t;
      var other = inp.otherIncome * Math.pow(1 + otherGrowth, t - 1);
      var taxOther = T(other, age, tb);
      // Column A — everything in the LA at a fixed drawdown
      var incA = LA_A * inp.drawA, tA = T(incA + other, age, tb) - taxOther, afterA = incA - tA;
      var LA_A_end = LA_A * (1 + gLA) - incA;
      // Column B — LA at the optimised % + voluntary tops up to A's after-tax income
      var incL = LA_B * inp.laPct, tL = T(incL + other, age, tb) - taxOther, afterL = incL - tL;
      var gfb = ((1 + gV) * V - base) / base;               // growth from base
      function cgtFor(W) {
        var gain = gfb * W / (1 + gfb);
        if (flags.properCGT) {   // incremental tax on each person's taxable gain
          var tg = taxableGain(gain / P, tb.cgtExcl, LEGACY_TABLE.cgtInclusion);
          var cg = 0;
          for (var p = 0; p < P; p++) cg += (p === 0 ? (T(incL + other + tg, age, tb) - T(incL + other, age, tb)) : (T(tg, age, tb) - T(0, age, tb)));
          return { gain: gain, taxable: tg, tax: cg };
        }
        var tgl = Math.max(LEGACY_TABLE.cgtInclusion * (gain / P - tb.cgtExcl), 0);
        return { gain: gain, taxable: tgl, tax: P * marginalRate(tgl + incL + other, tb.brackets) * tgl };
      }
      var W = afterA - afterL, cg = cgtFor(W);
      if (flags.grossUp) {          // withdraw enough that after-CGT income equals Column A exactly
        for (var k = 0; k < 50; k++) { var W2 = afterA - afterL + cg.tax; if (Math.abs(W2 - W) < 1e-6) break; W = W2; cg = cgtFor(W); }
      }
      var afterV = W - cg.tax, afterB = afterL + afterV;
      var LA_B_end = LA_B * (1 + gLA) - incL, V_end = V * (1 + gV) - W;
      var baseEnd = base - (W - cg.gain);
      taxA += tA; taxB += tL + cg.tax;
      if (t <= 20) adj += (afterA - afterB) * Math.pow(1 + gV, 20 - t);   // old file hard-codes 20
      out.rows.push({ year: t, age: age, A: { la: LA_A, income: incA, tax: tA, after: afterA, laEnd: LA_A_end },
        B: { la: LA_B, laIncome: incL, laTax: tL, laAfter: afterL, vol: V, base: base, withdrawal: W, gain: cg.gain, taxableGain: cg.taxable, cgt: cg.tax, volAfter: afterV, totalAfter: afterB, laEnd: LA_B_end, volEnd: V_end, baseEnd: baseEnd } });
      LA_A = LA_A_end; LA_B = LA_B_end; V = V_end; base = baseEnd;
    }
    var last = out.rows[N - 1], tbN = tableFor(N), ageN = inp.age + N;
    // Old "final-year withdrawal" step (var!E222): 50 % of LA taxed as income alone + CGT on 50 % of voluntary
    var E = last.B.laEnd * inp.finalFrac, Etax = T(E, ageN, tbN);
    var F = last.B.volEnd * inp.finalFrac, Fbase = last.B.baseEnd;
    var fg = ((1 + gV) * F - Fbase) / Fbase, Fgain = fg * F / (1 + fg);
    var Ftaxable = Math.max(LEGACY_TABLE.cgtInclusion * (Fgain / P - tbN.cgtExcl), 0);
    var Ftax = P * marginalRate(Ftaxable + E, tbN.brackets) * Ftaxable;
    out.optimiserTarget = last.B.laEnd + last.B.volEnd - Etax - Ftax;
    out.finalStep = { E: E, Etax: Etax, F: F, Fgain: Fgain, Ftaxable: Ftaxable, Ftax: Ftax };
    out.A_end = last.A.laEnd; out.A_adjustment = adj; out.A_final = last.A.laEnd + adj;
    out.B_la_end = last.B.laEnd; out.B_vol_end = last.B.volEnd; out.B_final = last.B.laEnd + last.B.volEnd;
    out.totalTaxA = taxA; out.totalTaxB = taxB;
    // Like-for-like "passed on as cash" view (corrected end valuation, §6.7 view 3):
    //   LA paid as a lump sum on death: retirement table, aggregated with the client's earlier lump sums;
    //   voluntary: CGT on all unrealised gains on death (death exclusion), on top of that year's income.
    if (flags.cashOnDeath) {
      var base26 = TY[CUR], tbD = indexedTable(base26, idx, N - 1 + ytr, false);
      var earlierB = inp.severance + wAmt + third, earlierA = inp.severance;
      var laTaxA = lumpSumTax(last.A.laEnd, earlierA, "retirement", base26);
      var laTaxB = lumpSumTax(last.B.laEnd, earlierB, "retirement", base26);
      var ug = last.B.volEnd - last.B.baseEnd, cgD = 0, otherN = inp.otherIncome * Math.pow(1 + otherGrowth, N - 1);
      for (var p = 0; p < P; p++) {
        var tg = taxableGain(ug / P, base26.cgt.deathExclusion, base26.cgt.inclusion);
        var inc = p === 0 ? last.B.laIncome + otherN : 0;
        cgD += incomeTax(inc + tg, ageN, tbD) - incomeTax(inc, ageN, tbD);
      }
      // Column A voluntary: the old file adds back the extra income A received; with gross-up that is 0.
      out.cash = { A: last.A.laEnd - laTaxA + adj, A_laTax: laTaxA, B: last.B.laEnd - laTaxB + last.B.volEnd - cgD, B_laTax: laTaxB, B_cgt: cgD };
    }
    return out;
  }

  /* ---------------------------------------------------------------
     4. PROJECTION ENGINE (corrected model)
     ---------------------------------------------------------------
     Timing convention: each year starts on the policy anniversary.
     Income, sales, top-ups and surplus investments happen evenly
     through the year; this is approximated by placing them at
     mid-year (value grows half a year, flow, then the other half).
     --------------------------------------------------------------- */
  var SQ = Math.sqrt;

  /** Growth rates per pot (§4.5): blends unless an advanced override is given. */
  /* Growth rates (v0.7). Discretionary money grows at the growth return; compulsory money (retirement funds and
     living annuities) grows at the growth return LESS the premium; cash / money market at the money-market return.
     Overrides and the LA conservative share are no longer on the screens; they remain only for the old-spreadsheet
     reproduction in the tests. */
  function potRates(c, part2) {
    var a = c.assumptions, o = a.overrides || {};
    var g = a.growth, rc = a.conservative, s = a.laConservativeShare || 0;
    var p2 = part2 != null ? part2 : (c.premium ? c.premium.part2 || 0 : 0);   // the premium (one figure)
    return {
      la: (o.la != null ? o.la : (1 - s) * g + s * rc) - p2,
      direct: (o.direct != null ? o.direct : g) - ((c.voluntary.direct && c.voluntary.direct.drag) || 0),
      wrapper: o.wrapper != null ? o.wrapper : g,
      reserve: o.reserve != null ? o.reserve : rc,
      part2: p2
    };
  }

  /** Everything that does not depend on the strategy. */
  function prepare(c) {
    var base = TY[c.taxYear || CUR], a = c.assumptions;
    var ytr = c.client.yearsToRetirement || 0;
    var ageRet = c.client.age + ytr;
    // NS: years the income must last (plan-to age). N: years over which the advice is judged (judging age, default 90;
    // at least 5 years, never more than NS). An old case without a judging age is judged at the plan-to age.
    var NS = Math.max(1, Math.round(c.client.planToAge - ageRet));
    var ja = c.client.judgeAge, N = ja == null || ja === "" ? NS : Math.min(NS, Math.max(Math.round(ja - ageRet), Math.min(5, NS), 1));
    var funds = (c.funds || []).map(function (f) { return Object.assign({}, f); });
    var eligiblePre = funds.reduce(function (s, f) { return s + preRetirementEligible(f); }, 0);
    var hasSpouse = !!(c.spouse && c.spouse.has);
    return { base: base, ytr: ytr, ageRet: ageRet, N: N, NS: NS, funds: funds, eligiblePre: eligiblePre, hasSpouse: hasSpouse,
      split: hasSpouse && !!c.spouse.split, earlierClient: (c.earlier ? (c.earlier.retirement || 0) + (c.earlier.withdrawal || 0) : 0),
      earlierSpouse: hasSpouse ? (c.spouse.earlierLumpSums || 0) : 0 };
  }

  /** Cash options at retirement worth testing (lump-sum tax is linear between these points). */
  function cashOptions(maxCash, prior, tbl) {
    var pts = [0, maxCash];
    tbl.lumpRetirement.forEach(function (b) { var v = b[0] - prior; if (v > 0 && v < maxCash) pts.push(v); });
    pts.sort(function (x, y) { return x - y; });
    return pts.filter(function (v, i) { return i === 0 || v - pts[i - 1] > 0.5; });
  }

  /**
   * Run one strategy.
   * strategy = { presFrac: 0..1 of eligible pre-retirement amount,
   *              cash: rand taken in cash at retirement (capped at what is cashable),
   *              rule: {type:"need"} | {type:"fixed", rate} | {type:"bracket", k} }
   * opts = { detail: bool (year-by-year rows), part2: premium override, views: [years] }
   */
  function project(c, strategy, opts) {
    opts = opts || {};
    var P = opts.prep || prepare(c), base = P.base, a = c.assumptions, ytr = P.ytr;
    var rates = potRates(c, opts.part2), gLA = rates.la, gD = rates.direct, gX = rates.wrapper, rc = rates.reserve;
    var infl = a.inflation, idx = a.bracketIndexation, real = c.income.realIncrease || 0;
    // Income growth: one figure for the income requirement and the other income (default: inflation).
    var needG = c.income.growth != null ? c.income.growth : (1 + infl) * (1 + real) - 1;
    var otherG = c.income.growth != null ? c.income.growth : infl;
    var toWrapper = (c.settings && c.settings.newMoneyTo) !== "direct";
    var proportional = c.settings && c.settings.sellOrder === "proportional";
    var log = { lumps: [] };

    // ---------- Before retirement ----------
    var prior = P.earlierClient;                 // aggregation base for lump sums
    var tbl0 = indexedTable(base, idx, 0, a.indexExemptions);
    var r = c.voluntary.reserve.value || 0;
    var d = c.voluntary.direct.value || 0, db = c.voluntary.direct.base != null ? c.voluntary.direct.base : d;
    var x = c.voluntary.wrapper.value || 0, xb = c.voluntary.wrapper.base != null ? c.voluntary.wrapper.base : x;
    function addNew(amount) { if (toWrapper) { x += amount; xb += amount; } else { d += amount; db += amount; } }

    // Pre-retirement once-off withdrawal (withdrawal table), taken now
    var presAmt = (strategy.presFrac || 0) * P.eligiblePre, presTax = 0;
    if (presAmt > 0) {
      presTax = lumpSumTax(presAmt, prior, "withdrawal", tbl0);
      log.lumps.push({ what: "Pre-retirement withdrawal", table: "withdrawal", amount: presAmt, earlier: prior, tax: presTax });
      prior += presAmt; addNew(presAmt - presTax);
    }
    // Each fund grown to retirement, per two-pot component. Contributions until retirement
    // (only when retiring later) go ⅓ to the savings and ⅔ to the retirement component.
    var gr = Math.pow(1 + gLA, ytr), ann = ytr > 0 ? (gLA !== 0 ? (gr - 1) / gLA : ytr) : 0;
    var fundsAtRet = P.funds.map(function (f) {
      var pe = preRetirementEligible(f), share = pe > 0 && P.eligiblePre > 0 ? presAmt * pe / P.eligiblePre : 0;   // withdrawal taken pro rata from eligible vested money
      var contrib = ytr > 0 ? (f.contribution || 0) : 0;
      var g = { kind: f.kind, label: f.label, vested: Math.max((f.vested || 0) - share, 0) * gr + (f.contribToVested ? contrib * ann : 0), savings: (f.savings || 0) * gr + (f.contribToVested ? 0 : contrib / 3 * ann), retirement: (f.retirement || 0) * gr + (f.contribToVested ? 0 : contrib * 2 / 3 * ann), contributions: contrib * ytr };
      var cf = cashableAtRetirement(g, base);
      g.cashable = cf.max; g.deMinimis = cf.deMinimis; g.total = g.vested + g.savings + g.retirement;
      return g;
    });
    var pensionAtRet = fundsAtRet.reduce(function (s, f) { return s + f.total; }, 0);
    var maxCash = fundsAtRet.reduce(function (s, f) { return s + f.cashable; }, 0);
    var la = (c.existingLA ? c.existingLA.value || 0 : 0);
    la *= Math.pow(1 + gLA - (c.existingLA && ytr > 0 ? c.existingLA.drawdown || 0 : 0), ytr);
    r *= Math.pow(1 + rc, ytr); d *= Math.pow(1 + gD, ytr); x *= Math.pow(1 + gX, ytr);

    // ---------- At retirement ----------
    var tblR = indexedTable(base, idx, ytr, a.indexExemptions);
    var sev = c.severanceNow || 0, sevTax = 0;
    if (sev > 0) {
      sevTax = lumpSumTax(sev, prior, "retirement", tblR);
      log.lumps.push({ what: "Severance package", table: "retirement/severance", amount: sev, earlier: prior, tax: sevTax });
      prior += sev;
    }
    var cash = Math.min(Math.max(strategy.cash || 0, 0), maxCash), cashTax = 0;
    if (cash > 0) {
      cashTax = lumpSumTax(cash, prior, "retirement", tblR);
      log.lumps.push({ what: "Cash at retirement (⅓ / savings component)", table: "retirement", amount: cash, earlier: prior, tax: cashTax });
      prior += cash;
    }
    la += pensionAtRet - cash;
    var newCash = (sev - sevTax) + (cash - cashTax);
    var need0 = c.income.need * Math.pow(1 + needG, ytr);
    // The cash reserve covers the income drawn from investments: the need less what the other income leaves after its own tax.
    var O0 = (c.income.other || 0) * Math.pow(1 + otherG, ytr), tb0r = indexedTable(base, idx, ytr, a.indexExemptions);
    var resNeed0 = Math.max(need0 - (O0 - incomeTax(O0, P.ageRet, tb0r)), 0);
    // new cash first fills the reserve, the rest goes to the growth destination
    var rr = c.reserveRule || { type: "totalYears", years: 2 };
    // Reserve rule "volYears": N years of the income drawn from voluntary money.
    // Year 1 uses an estimate from the drawdown rule; later years use last year's withdrawal (+ inflation).
    var volIncomeEst = 0;
    if (rr.type === "volYears") {
      var tbE = indexedTable(base, idx, ytr, a.indexExemptions), ageE = P.ageRet;
      var OE = O0;
      var rl = strategy.rule || { type: "need" }, laE = la + pensionAtRet - cash, LE;
      if (rl.type === "fixed") LE = rl.rate * laE;
      else if (rl.type === "bracket") LE = tbE.brackets[Math.min(rl.k + 1, tbE.brackets.length - 1)][0] - OE;
      else LE = Infinity;
      LE = Math.min(Math.max(LE, tbE.laMin * laE), tbE.laMax * laE);
      volIncomeEst = Math.max(0, need0 - (LE + OE - incomeTax(LE + OE, ageE, tbE)));
    }
    var laCons = a.laConservativeShare || 0;
    var resTarget0 = rr.type === "years" ? rr.years * resNeed0 : rr.type === "totalYears" ? Math.max(rr.years * resNeed0 - (la + pensionAtRet - cash), 0) : rr.type === "volYears" ? rr.years * volIncomeEst : rr.type === "pct" ? rr.pct * (r + d + x + newCash) : null;
    if (resTarget0 != null && newCash > 0) { var fill = Math.min(newCash, Math.max(resTarget0 - r, 0)); r += fill; newCash -= fill; }
    if (newCash > 0) addNew(newCash);
    var lumpTaxTotal = presTax + sevTax + cashTax;
    var start = { la: la, reserve: r, direct: d, wrapper: x, total: la + r + d + x };

    // ---------- Year-by-year ----------
    var prevW = 0, rows = opts.detail ? [] : null, totTax = lumpTaxTotal, sustainable = true, firstShort = null, shortReal = 0;
    var sh = SQ(1 + gLA), sr = SQ(1 + rc), sd = SQ(1 + gD), sx = SQ(1 + gX), o0 = a.overrides || {};
    var views = {}, wantViews = opts.views || [P.N];
    var spouseInc0 = P.hasSpouse ? (c.spouse.income || 0) : 0;
    var ctxLast = null;
    for (var t = 0; t < P.NS; t++) {
      var n = ytr + t, tb = indexedTable(base, idx, n, a.indexExemptions);
      var ageC = P.ageRet + t, ageS = P.hasSpouse ? c.spouse.age + ytr + t : 0;
      var need = c.income.need * Math.pow(1 + needG, n);
      var O = (c.income.other || 0) * Math.pow(1 + otherG, n);
      var resNeed = Math.max(need - (O - incomeTax(O, P.ageRet + t, indexedTable(base, idx, n, a.indexExemptions))), 0);   // income drawn from investments
      var S = spouseInc0 * Math.pow(1 + infl, n);
      // Small LA: once its value is below the commutation threshold (R150 000), it may be taken in cash,
      // taxed on the retirement lump-sum table (aggregated with all earlier lump sums).
      if (la > 0 && la < base.laCommutation && !(c.settings && c.settings.commuteSmallLA === false)) {
        var cTax = lumpSumTax(la, prior, "retirement", base);
        log.lumps.push({ what: "Living annuity commuted in year " + (t + 1) + " (below " + Math.round(base.laCommutation) + ")", table: "retirement", amount: la, earlier: prior, tax: cTax, year: t + 1 });
        prior += la; totTax += cTax; addNew(la - cTax); la = 0;
      }
      var la0 = la, r0 = r, d0 = d, x0 = x;
      // LA growth this year: its money-market part holds the reserve first (option "totalYears"),
      // never less than the (legacy) minimum conservative share; the rest earns the compulsory growth rate.
      var laConsT = 0;
      if (o0.la == null && la > 0) {
        laConsT = Math.max(laCons * la, rr.type === "totalYears" ? Math.min(la, rr.years * resNeed) : 0);
        var gLAt = (laConsT * a.conservative + (la - laConsT) * (a.growth - rates.part2)) / la;   // growth part: compulsory rate (growth less premium)
        sh = SQ(1 + gLAt);
      }
      var laMid = la * sh, rMid = r * sr, dMid = d * sd, xMid = x * sx;
      // Reserve rule
      var target = rr.type === "years" ? rr.years * resNeed : rr.type === "totalYears" ? Math.max(rr.years * resNeed - laMid, 0) : rr.type === "volYears" ? rr.years * (t === 0 ? volIncomeEst : prevW * (1 + infl)) : rr.type === "pct" ? rr.pct * (r0 + d0 + x0) : null;
      var topUp = 0, excess = 0;
      if (target != null) { if (target > rMid) topUp = Math.min(target - rMid, dMid + xMid); else excess = rMid - target; }
      var shareC = P.split ? 0.5 : 1;
      var exC = interestExemption(ageC, tb), exS = interestExemption(ageS, tb);
      var excl = tb.cgt.annualExclusion, incl = tb.cgt.inclusion;

      // Sales of growth assets (pure: returns gains; does not change state)
      function sale(total) {
        var fromD, fromX, avail = dMid + xMid, g = 0;
        var growthPart = Math.min(total, avail);
        if (proportional && avail > 0) { fromD = growthPart * dMid / avail; fromX = growthPart - fromD; }
        else { fromD = Math.min(growthPart, dMid); fromX = growthPart - fromD; }
        if (fromD > 0) g += fromD * (dMid - db) / dMid;
        if (fromX > 0) g += fromX * (xMid - xb) / xMid;
        return { fromD: fromD, fromX: fromX, fromR: total - growthPart, gain: g };
      }
      function taxFor(L, W) {
        var s = sale(topUp + W);
        var rAfter = rMid + topUp - excess - s.fromR;
        var interest = (rMid - r0) + Math.max(rAfter, 0) * (sr - 1);
        var intC = interest * shareC, intS = interest - intC;
        var gC = s.gain * shareC, gS = s.gain - gC;
        var tgC = taxableGain(gC, excl, incl), tgS = taxableGain(gS, excl, incl);
        var baseC = L + O + Math.max(intC - exC, 0);
        var tC = incomeTax(baseC + tgC, ageC, tb);
        var tS = P.split ? incomeTax(S + Math.max(intS - exS, 0) + tgS, ageS, tb) - incomeTax(S, ageS, tb) : 0;
        return { total: tC + tS, client: tC, spouse: tS, sale: s, interest: interest, gC: gC, gS: gS, tgC: tgC, tgS: tgS, baseC: baseC, intTaxable: Math.max(intC - exC, 0) + (P.split ? Math.max(intS - exS, 0) : 0) };
      }
      // LA income per the drawdown rule (on the anniversary value)
      var Lmin = tb.laMin * la0, Lmax = Math.min(tb.laMax * la0, laMid), L;
      var rule = strategy.rule || { type: "need" };
      var Lpass = 0;
      for (var pass = 0; pass < 2; pass++) {
      if (rule.type === "fixed") L = rule.rate * la0;
      else if (rule.type === "bracket") {
        var top = tb.brackets[Math.min(rule.k + 1, tb.brackets.length - 1)][0];
        var est = taxFor(0, 0);
        L = top - O - Math.max(est.interest * shareC - exC, 0);
      } else {           // "need": LA alone (with other income) delivers the after-tax need
        L = need - O; for (var it = 0; it < 60; it++) { var L2 = need - O + taxFor(L, 0).total; if (Math.abs(L2 - L) < 0.01) { L = L2; break; } L = L2; }
      }
      L = Math.min(Math.max(L, Lmin), Lmax);
      // Option "totalYears": the LA's conservative part counts AFTER this year's drawdown; re-size the top-up once.
      if (rr.type === "totalYears" && pass === 0) {
        var tgt2 = Math.max(rr.years * resNeed - (laMid - L), 0);
        topUp = 0; excess = 0;
        if (tgt2 > rMid) topUp = Math.min(tgt2 - rMid, dMid + xMid); else excess = rMid - tgt2;
        target = tgt2; continue;
      }
      break;
      }
      // Voluntary withdrawal, grossed up so after-tax income equals the need exactly
      var tx0 = taxFor(L, 0), W = need - L - O + tx0.total, tx = tx0, surplus = 0;
      if (W <= 0) { surplus = -W; W = 0; }
      else { for (var j = 0; j < 60; j++) { tx = taxFor(L, W); var W2 = need - L - O + tx.total; if (Math.abs(W2 - W) < 0.01) { W = W2; break; } W = W2; } tx = taxFor(L, W); }
      // Not enough voluntary money: cancel the reserve rule for the year, use all
      // voluntary money and draw more from the LA (up to the 17.5% maximum).
      var shortfall = 0;
      if (W > 0 && topUp + W > dMid + xMid + Math.max(rMid + topUp - excess, 0) + 1e-6) {
        topUp = 0; excess = 0;
        W = dMid + xMid + rMid;
        var Lr = L;
        for (var q = 0; q < 60; q++) { var Lq = need - O - W + taxFor(Lr, W).total; Lq = Math.min(Math.max(Lq, L), Lmax); if (Math.abs(Lq - Lr) < 0.01) { Lr = Lq; break; } Lr = Lq; }
        L = Lr; tx = taxFor(L, W);
        var got = L + O + W - tx.total;
        if (got < need) shortfall = need - got;
        else {   // raising the LA income covered it with voluntary money to spare: withdraw only what is needed
          for (var j2 = 0; j2 < 60; j2++) { tx = taxFor(L, W); var W3 = Math.max(need - L - O + tx.total, 0); if (Math.abs(W3 - W) < 0.01) { W = W3; break; } W = W3; }
          tx = taxFor(L, W);
        }
      }
      if (shortfall > 1) {
        sustainable = false; if (firstShort == null) firstShort = t;
        shortReal += shortfall / Math.pow(1 + infl, n);
      }
      // Apply flows
      var s = tx.sale;
      if (s.fromD > 0) { db -= s.fromD * db / dMid; dMid -= s.fromD; }
      if (s.fromX > 0) { xb -= s.fromX * xb / xMid; xMid -= s.fromX; }
      rMid = Math.max(rMid + topUp - excess - s.fromR, 0);
      var invest = excess + surplus;
      if (toWrapper) { xMid += invest; xb += invest; } else { dMid += invest; db += invest; }
      laMid -= L;
      la = laMid * sh; r = rMid * sr; d = dMid * sd; x = xMid * sx;
      if (d < 1e-6) { d = 0; db = 0; } if (x < 1e-6) { x = 0; xb = 0; }
      totTax += tx.total; prevW = W;
      var ctx = { t: t, tb: tb, ageC: ageC, ageS: ageS, baseC: tx.baseC, gC: tx.gC, gS: tx.gS, S: S, L: L, O: O, interest: tx.interest };
      ctxLast = ctx;
      var wantV = opts.detail || wantViews.indexOf(t + 1) >= 0;
      var v = wantV ? endViews(c, P, ctx, { la: la, r: r, d: d, db: db, x: x, xb: xb }, prior) : null;
      if (v) views[t + 1] = v;
      if (rows) {
        var laTaxOwn = incomeTax(L + O + Math.max(tx.interest * shareC - exC, 0), ageC, tb) - incomeTax(O + Math.max(tx.interest * shareC - exC, 0), ageC, tb);
        rows.push({
          year: t + 1, taxYearIndex: n, ageClient: ageC, ageSpouse: P.hasSpouse ? ageS : null,
          need: need, other: O, la0: la0, laIncome: L, laRate: la0 > 0 ? L / la0 : 0, laTax: laTaxOwn,
          withdrawal: W, shortfall: shortfall, topUp: topUp, reserveTarget: target,
          consCover: rMid + Math.min(laMid, rr.years * resNeed), laReserve: laConsT, consRequired: rr.type === "totalYears" ? rr.years * resNeed : null, investmentNeed: resNeed, surplusInvested: surplus, excessToGrowth: excess,
          fromDirect: s.fromD, fromWrapper: s.fromX, fromReserve: s.fromR, gain: s.gain, taxableGainC: tx.tgC, taxableGainS: tx.tgS,
          interest: tx.interest, taxClient: tx.client, taxSpouseExtra: tx.spouse, taxTotal: tx.total,
          taxableC: tx.baseC + tx.tgC, effMarginal: (incomeTax(tx.baseC + tx.tgC + 10000, ageC, tb) - incomeTax(tx.baseC + tx.tgC, ageC, tb)) / 10000, bracketFloors: tb.brackets.map(function (b) { return b[0]; }), threshold: rebateFor(ageC, tb) / tb.brackets[0][1], deflator: Math.pow(1 + infl, n),
          marginalRate: marginalRate(tx.baseC + tx.tgC, tb.brackets), afterTax: L + O + W - tx.total - surplus,
          laEnd: la, reserveEnd: r, directEnd: d, directBase: db, wrapperEnd: x, wrapperBase: xb, discEnd: d + x, discBase: db + xb,
          incomeMixLA: (L + O + W) > 0 ? L / (L + O + W) : 0,
          views: v, sustainable: !(firstShort != null && firstShort <= t),
          passOn: passingOn(c, P, ctx, la, prior)
        });
      }
    }
    return {
      strategy: strategy, rates: rates, start: start, fundsAtRet: fundsAtRet, lumps: log.lumps, lumpTax: lumpTaxTotal, presAmount: presAmt, cashTaken: cash, maxCash: maxCash,
      totalTax: totTax, sustainable: sustainable, firstShortYear: firstShort, shortfallToday: shortReal, years: P.N, rows: rows, views: views,
      end: views[P.N], earlierAfter: prior
    };
  }

  /* End views — the value of the family's wealth at the end of a year, four ways:
       wifeKeeps (a) Wife inherits and keeps the LA for income (default with a spouse)
       wifeCash  (b) Cashed out after the wife: LA taxed as HER lump sum
       hisCash   (c) Cashed out on his death: LA taxed as HIS lump sum (default without a spouse)
       balances  (d) Balances as they are: no tax at the end
     Method for (a): if she draws the LA over time and the draws are discounted at
     the LA's own growth rate, the pre-tax draws are worth exactly today's LA value.
     So the after-tax worth is LA × (1 − τ), τ = her average income-tax rate on the
     LA income: [tax(her income + D) − tax(her income)] ÷ D, at her age (rebates) and
     that year's indexed tables, with D = her drawdown for valuation (default 5%,
     kept within 2.5%–17.5%). Voluntary money she inherits (spouses: no CGT) is
     valued after CGT on its unrealised gain at 40% × her marginal rate, i.e. as if
     she sells it gradually; the annual exclusion is ignored (slightly conservative). */
  var VIEWS = ["wifeKeeps", "wifeCash", "hisCash", "balances"];
  function defaultView(c) { return c.spouse && c.spouse.has ? "wifeKeeps" : "hisCash"; }
  function viewOf(c) { var v = c.endView || defaultView(c); if (!(c.spouse && c.spouse.has) && (v === "wifeKeeps" || v === "wifeCash")) v = "hisCash"; return v; }

  function endViews(c, P, ctx, st, priorClient) {
    var tb = ctx.tb, base = P.base, split = P.split, inc = tb.cgt.inclusion;
    var vol = st.r + st.d + st.x, ug = (st.d - st.db) + (st.x - st.xb);
    var o = { la: st.la, voluntary: vol, unrealisedGain: ug, laMaxIncome: st.la * tb.laMax };
    // (d) balances
    o.balances = st.la + vol;
    // (c) cashed out on his death: LA on the retirement table with HIS aggregation;
    //     his share of the voluntary money disposed of on death (death exclusion, his rates on top of the year's income);
    //     her share (if split) valued as if she sold it this year (annual exclusion, her rates).
    var shareC = split ? 0.5 : 1;
    var cgHis = incomeTax(ctx.baseC + taxableGain(ctx.gC + ug * shareC, tb.cgt.deathExclusion, inc), ctx.ageC, tb) - incomeTax(ctx.baseC + taxableGain(ctx.gC, tb.cgt.annualExclusion, inc), ctx.ageC, tb);
    var cgHer = split ? incomeTax(ctx.S + taxableGain(ctx.gS + ug * (1 - shareC), tb.cgt.annualExclusion, inc), ctx.ageS, tb) - incomeTax(ctx.S + taxableGain(ctx.gS, tb.cgt.annualExclusion, inc), ctx.ageS, tb) : 0;
    o.hisLumpTax = lumpSumTax(st.la, priorClient, "retirement", base);
    o.hisCGT = Math.max(cgHis, 0) + Math.max(cgHer, 0);
    o.hisCash = st.la - o.hisLumpTax + vol - o.hisCGT;
    if (P.hasSpouse) {
      var S = ctx.S, ageS = ctx.ageS;
      // (b) cashed out after the wife: her own R550 000 and bands, her earlier lump sums; all gains disposed of at her death
      o.herLumpTax = lumpSumTax(st.la, P.earlierSpouse, "retirement", base);
      o.herDeathCGT = Math.max(incomeTax(S + taxableGain(ug, tb.cgt.deathExclusion, inc), ageS, tb) - incomeTax(S, ageS, tb), 0);
      o.wifeCash = st.la - o.herLumpTax + vol - o.herDeathCGT;
      // (a) wife keeps the LA
      var wd = (c.valuation && c.valuation.wifeDrawdown != null) ? c.valuation.wifeDrawdown : 0.05;
      wd = Math.min(Math.max(wd, tb.laMin), tb.laMax);
      // She lives off both pots at the same drawdown w: LA draw D (fully taxable) and
      // voluntary draw V, of which the gain proportion is a capital gain (annual exclusion applies).
      var D = wd * st.la, V = wd * vol, G = vol > 0 ? V * Math.max(ug, 0) / vol : 0;
      var TG = taxableGain(G, tb.cgt.annualExclusion, inc);
      var tLA = incomeTax(S + D, ageS, tb) - incomeTax(S, ageS, tb);
      var tCG = incomeTax(S + D + TG, ageS, tb) - incomeTax(S + D, ageS, tb);
      var tau = D > 0 ? tLA / D : 0, tauV = V > 0 ? tCG / V : 0;
      o.wifeDrawdown = wd; o.wifeAvgRate = tau; o.wifeCGTRate = tauV; o.wifeMarginal = marginalRate(S + D + TG, tb.brackets);
      o.wifeAnnualDraw = D + V; o.wifeAnnualTax = tLA + tCG;
      o.wifeLATax = st.la * tau; o.wifeCGT = vol * tauV;
      o.wifeKeeps = st.la - o.wifeLATax + vol - o.wifeCGT;
    } else { o.wifeCash = o.hisCash; o.wifeKeeps = o.hisCash; }
    // brief view 2 kept for "show the maths": voluntary after CGT if all sold this year; LA locked
    var cg2 = incomeTax(ctx.baseC + taxableGain(ctx.gC + ug * shareC, tb.cgt.annualExclusion, inc), ctx.ageC, tb) - incomeTax(ctx.baseC + taxableGain(ctx.gC, tb.cgt.annualExclusion, inc), ctx.ageC, tb) + Math.max(cgHer, 0);
    o.allCapital = vol - Math.max(cg2, 0);
    o.value = o[viewOf(c)];
    return o;
  }

  /** "If he dies in this year" panel (§6.8). */
  function passingOn(c, P, ctx, la, priorClient) {
    var tb = ctx.tb, base = P.base, o = { la: la };
    o.childrenDirect = la - lumpSumTax(la, priorClient, "retirement", base);
    if (P.hasSpouse) {
      var L = ctx.L;
      var hisTax = incomeTax(ctx.baseC, ctx.ageC, tb) - incomeTax(ctx.baseC - L, ctx.ageC, tb);
      var herTax = incomeTax(ctx.S + L, ctx.ageS, tb) - incomeTax(ctx.S, ctx.ageS, tb);
      o.wifeIncome = L; o.taxOnIncomeHim = hisTax; o.taxOnIncomeHer = herTax; o.taxSaving = hisTax - herTax;
      o.wifeThenChildrenCash = la - lumpSumTax(la, P.earlierSpouse, "retirement", base);
    }
    return o;
  }

  /* ---------------------------------------------------------------
     5. STRATEGY SEARCH, PATHS, BREAK-EVEN
     --------------------------------------------------------------- */
  function drawdownRules(base) {
    var rules = [{ type: "need" }];
    for (var p = 25; p <= 175; p += 5) rules.push({ type: "fixed", rate: p / 1000 });
    for (var k = 0; k < base.brackets.length - 1; k++) rules.push({ type: "bracket", k: k });
    return rules;
  }
  function ruleLabel(rule, base) {
    if (rule.type === "need") return { en: "Draw what you need from the living annuity", af: "Trek wat u nodig het uit die lewende annuïteit" };
    if (rule.type === "fixed") return { en: "Draw " + (rule.rate * 100).toFixed(1) + "% a year from the living annuity (reviewed each year)", af: "Trek " + (rule.rate * 100).toFixed(1).replace(".", ",") + "% per jaar uit die lewende annuïteit (word elke jaar hersien)" };
    var rate = Math.round(base.brackets[rule.k][1] * 100);
    return { en: "Draw up to the top of the " + rate + "% tax bracket each year", af: "Trek elke jaar tot bo-aan die " + rate + "%-belastingskaal" };
  }
  /** Ranking (§6.3): a plan that meets the need every year beats one that does not;
      among plans that fall short, the smaller total shortfall (today's rands) wins;
      otherwise the higher value in the selected end view at the plan-to age wins. */
  function better(a, b) {
    if (!b) return true;
    if (a.sustainable !== b.sustainable) return a.sustainable;
    if (!a.sustainable && Math.abs(a.shortfallToday - b.shortfallToday) > 1) return a.shortfallToday < b.shortfallToday;
    return a.end.value > b.end.value;
  }

  /** Paths A and B (§2). */
  /* v0.8.3: the income drawn from the living annuity is optimised in EVERY column. pathA and pathB give the withdrawal
     with the simple rule "draw only what is needed" (the reference for what the optimal drawdown is worth);
     columnA and columnB give the same withdrawal with the best drawdown rule. */
  function bestDraw(c, presFrac, cash, P, part2) {
    var best = null;
    drawdownRules(P.base).forEach(function (rl) { var r = project(c, { presFrac: presFrac, cash: cash, rule: rl }, { prep: P, part2: part2 }); if (better(r, best)) best = r; });
    return best;
  }
  /* v0.8.6: the recommended withdrawal under other figures (premium, tax brackets), with the drawdown that is best for those
     figures. Every column must be treated the same way, otherwise our recommendation looks worse than it is. */
  function sameWithdrawal(c, s, P, part2) { return bestDraw(c, s.presFrac || 0, s.cash || 0, P || prepare(c), part2); }
  function columnA(c, P, part2) { return bestDraw(c, 0, 0, P || prepare(c), part2); }
  function columnB(c, P, part2) {
    P = P || prepare(c); var s = pathB(c, P), most = project(c, s, { prep: P, part2: part2 }).maxCash || 0;
    return bestDraw(c, 0, Math.min(s.cash, most), P, part2);
  }
  function pathA(c) { return { presFrac: 0, cash: 0, rule: { type: "need" } }; }
  function pathB(c, P) {
    P = P || prepare(c);
    var prior = P.earlierClient + (c.severanceNow || 0);
    var taxFree = Math.max(P.base.lumpRetirement[1][0] - prior, 0);
    return { presFrac: 0, cash: taxFree, rule: { type: "need" } };
  }

  /** Search for path C (§6.2). Coarse-to-fine on the pre-retirement withdrawal. */
  function optimise(c, opts) {
    opts = opts || {};
    var P = prepare(c), base = P.base, rules = drawdownRules(base), best = null, evals = 0;
    function tryS(s) { evals++; var r = project(c, s, { prep: P, part2: opts.part2 }); if (better(r, best)) best = r; return r; }
    function cashSet(presFrac) {
      var presAmt = presFrac * P.eligiblePre;
      var prior = P.earlierClient + presAmt + (c.severanceNow || 0);
      var probe = project(c, { presFrac: presFrac, cash: 1e15, rule: { type: "need" } }, { prep: P, part2: opts.part2 });
      return cashOptions(probe.maxCash, prior, base);
    }
    function sweep(presFrac) { cashSet(presFrac).forEach(function (cs) { rules.forEach(function (rl) { tryS({ presFrac: presFrac, cash: cs, rule: rl }); }); }); }
    var fracs = [0];
    if (P.eligiblePre > 0 && !opts.noPres) {
      fracs = []; for (var f = 0; f <= 100; f += opts.coarseStep || 10) fracs.push(f / 100);
      // withdrawal-table breakpoints
      base.lumpWithdrawal.forEach(function (b) { var v = (b[0] - P.earlierClient) / P.eligiblePre; if (v > 0 && v < 1) fracs.push(v); });
    }
    fracs.forEach(sweep);
    if (P.eligiblePre > 0 && !opts.coarseOnly && !opts.noPres) {
      var b0 = best.strategy.presFrac, step = (opts.coarseStep || 10) / 100;
      for (var g = Math.max(0, b0 - step); g <= Math.min(1, b0 + step) + 1e-9; g += 0.01) {
        var gf = Math.round(g * 100) / 100;
        cashSet(gf).forEach(function (cs) { tryS({ presFrac: gf, cash: cs, rule: best.strategy.rule }); });
      }
      sweep(best.strategy.presFrac);
    }
    best.evaluations = evals;
    return best;
  }

  /** Run A, B and C with detail. */
  /* Prefer a simpler plan when it is almost as good: the simplest of B (A only if nothing can be taken tax-free), the best plan without a
     pre-retirement withdrawal, and the best plan overall, whose value is within `simplerWithin`
     (default 2%) of the best. Simplicity: A, then B, then no pre-retirement withdrawal, then the rest. */
  /* Break-even: the first year from which plan s stays ahead of every reference plan (rows with views, selected view),
     looking only up to the judging horizon N. null = not ahead by then. */
  function breakEvenYear(c, P, sRows, refRowsList) {
    var v = viewOf(c), last = -1, n = Math.min(P.N, sRows.length);
    for (var i = 0; i < n; i++) for (var k = 0; k < refRowsList.length; k++) if (sRows[i].views[v] < refRowsList[k][i].views[v] - 1) last = i;
    return last + 1 >= n ? null : last + 2;
  }
  /* Grade of a break-even (4 very positive … 1 weak, 0 none): the more favourable of years-to-break-even and age at break-even. */
  var BE_YEARS = [10, 15, 20], BE_AGES = [75, 80, 85];
  function breakEvenGrade(year, ageRet) {
    if (year == null) return 0;
    var band = function (x, lim) { return x <= lim[0] ? 4 : x <= lim[1] ? 3 : x <= lim[2] ? 2 : 1; };
    return Math.max(band(year, BE_YEARS), band(ageRet + year, BE_AGES));
  }
  /* The simpler-plan margin widens when the best plan only pays off late. */
  function simplerTolerance(c, grade) {
    var s = c.settings || {}, base = s.simplerWithin != null ? s.simplerWithin : 0.02;
    if (grade === 2) return Math.max(base, s.simplerWithinModerate != null ? s.simplerWithinModerate : 0.04);
    if (grade <= 1) return Math.max(base, s.simplerWithinWeak != null ? s.simplerWithinWeak : 0.07);
    return base;
  }
  function chooseSimpler(c, best, P, part2) {
    var tol = c.settings && c.settings.simplerWithin != null ? c.settings.simplerWithin : 0.02;
    var cA = columnA(c, P, part2), cB = columnB(c, P, part2);
    if (best.sustainable && best.end.value > 0) {
      var all = function (s) { return project(c, s, { prep: P, detail: true, part2: part2 }); };
      var bRows = all(best.strategy).rows, refs = [all(cA.strategy).rows, all(cB.strategy).rows];
      var be = breakEvenYear(c, P, bRows, refs);
      tol = simplerTolerance(c, breakEvenGrade(be, P.ageRet));
    }
    /* v0.8.4: always recommend at least the tax-free part of the ⅓ (as far as it may be taken), even when no withdrawal
       would end slightly higher. The only exception: it would stop the income from lasting while the best plan lasts. */
    var out = function (x) { return (x.presAmount || 0) + (x.cashTaken || 0); }, free = cB.cashTaken || 0;
    var enough = function (x) { return out(x) >= free - 1; }, forced = !enough(best) && (cB.sustainable || !best.sustainable);
    var ok = function (x) { return x.sustainable && (!forced && !enough(best) || enough(x)); };
    if (!(tol > 0) || !best.sustainable || !(best.end.value > 0)) return forced ? { chosen: cB, best: best, simpler: true, minFree: true } : { chosen: best, best: best, simpler: false };
    var floor = best.end.value * (1 - tol), cands = free < 1 ? [cA, cB] : [cB];
    if (best.strategy.presFrac > 0) cands.push(optimise(c, { part2: part2, noPres: true }));
    for (var i = 0; i < cands.length; i++) if (ok(cands[i]) && cands[i].end.value >= floor) return { chosen: cands[i], best: best, simpler: JSON.stringify(cands[i].strategy) !== JSON.stringify(best.strategy), minFree: forced };
    return forced ? { chosen: cB, best: best, simpler: true, minFree: true } : { chosen: best, best: best, simpler: false };
  }
  function runAll(c, opts) {
    opts = opts || {};
    var P = prepare(c), N = P.N, ms = [5, 10, 15, N].filter(function (y, i, arr) { return y <= N && arr.indexOf(y) === i; });
    var C0 = optimise(c, { part2: opts.part2 }), pick = chooseSimpler(c, C0, P, opts.part2), C = pick.chosen;
    var det = function (s) { return project(c, s, { prep: P, detail: true, part2: opts.part2, views: ms }); };
    var out = { prep: P, milestones: ms, A: det(columnA(c, P, opts.part2).strategy), B: det(columnB(c, P, opts.part2).strategy), C: det(C.strategy),
      need: det({ presFrac: C.strategy.presFrac, cash: C.strategy.cash, rule: { type: "need" } }),   // our withdrawal, drawing only what is needed
      searchEvaluations: C0.evaluations,
      simpler: pick.simpler, minFree: !!pick.minFree, best: pick.simpler ? det(C0.strategy) : null };
    // Break-even of the recommended plan against A and B (whichever differ from it), selected view and view (c).
    var refs = [out.A, out.B].filter(function (r) { return JSON.stringify(r.strategy) !== JSON.stringify(out.C.strategy); }).map(function (r) { return r.rows; });
    var cv = Object.assign({}, c, { endView: "hisCash" });
    out.breakEven = refs.length ? { year: breakEvenYear(c, P, out.C.rows, refs), yearCash: breakEvenYear(cv, P, out.C.rows, refs) } : null;
    if (out.breakEven) out.breakEven.grade = breakEvenGrade(out.breakEven.year, P.ageRet);
    return out;
  }

  /** Value of a fixed strategy at premium p (passed-on-as-cash view at plan-to age). */
  function valueAt(c, s, p, P) { return project(c, s, { prep: P, part2: p }).end.value; }

  /**
   * Break-even premium of strategy s against strategy ref:
   * the Part-2 premium at which s is worth exactly as much as ref.
   * Returns null if s never catches up within [lo, hi].
   */
  function breakEven(c, s, ref, lo, hi) {
    var P = prepare(c); lo = lo == null ? -0.05 : lo; hi = hi == null ? 0.10 : hi;
    var f = function (p) { return valueAt(c, s, p, P) - valueAt(c, ref, p, P); };
    var flo = f(lo), fhi = f(hi);
    if (flo > 0 && fhi > 0) return { premium: lo, always: true };
    if (flo < 0 && fhi < 0) return null;
    for (var i = 0; i < 60; i++) { var m = (lo + hi) / 2, fm = f(m); if ((fm > 0) === (fhi > 0)) { hi = m; fhi = fm; } else { lo = m; flo = fm; } }
    return { premium: (lo + hi) / 2 };
  }

  /** Re-optimised value of A, B and C over a premium grid (for the chart). */
  function premiumCurve(c, grid) {
    var P = prepare(c);
    return grid.map(function (p) {
      var C = optimise(c, { part2: p, coarseOnly: true });
      return { premium: p, A: columnA(c, P, p).end.value, B: columnB(c, P, p).end.value, C: C.end.value, strategy: C.strategy };
    });
  }

  /** Structural (Part-1) premium: how much faster voluntary money grows than LA money, from asset mix alone. */
  /* Averaged over the first 10 years of the plan (end-of-year balances), so the
     reserve's share reflects the plan's actual voluntary money. If the plan holds
     (almost) no voluntary money, the mix is that of the most cash that could be moved. */
  /* "Your voluntary money can be X% in growth assets; your LA only Y%."
     Potential voluntary money = existing voluntary + the most that could be moved
     out at retirement (eligible pre-retirement withdrawal + cashable amount).
     It needs only the reserve (§6.6); the rest can be in growth assets. */
  function structuralPremium(c, res) {
    var rt = potRates(c, 0), P = prepare(c);
    var need0 = c.income.need * Math.pow((1 + c.assumptions.inflation) * (1 + (c.income.realIncrease || 0)), P.ytr);
    var probe = project(c, { presFrac: 1, cash: 1e15, rule: { type: "need" } }, { prep: P, part2: 0 });
    var existing = (c.voluntary.reserve.value || 0) + (c.voluntary.direct.value || 0) + (c.voluntary.wrapper.value || 0);
    var movable = Math.max(existing + P.eligiblePre + probe.maxCash + (c.severanceNow || 0), 1);
    var rr = c.reserveRule || { type: "totalYears", years: 2 };
    var laAll = (c.existingLA ? c.existingLA.value || 0 : 0) + P.funds.reduce(function (s2, f) { return s2 + (f.vested || 0) + (f.savings || 0) + (f.retirement || 0); }, 0) - P.eligiblePre - probe.maxCash;
    var resv = rr.type === "years" ? rr.years * need0 : rr.type === "totalYears" ? Math.max(rr.years * need0 - c.assumptions.laConservativeShare * Math.max(laAll, 0), 0) : rr.type === "volYears" ? 0 : rr.type === "pct" ? rr.pct * movable : (c.voluntary.reserve.value || 0);
    resv = Math.min(resv, movable);
    var gs = 1 - resv / movable;
    var vr = (1 - gs) * rt.reserve + gs * rt.wrapper;
    return { voluntaryRate: vr, laRate: rt.la, premium: vr - rt.la, growthShareVoluntary: gs, growthShareLA: 1 - c.assumptions.laConservativeShare, movable: movable, reserve: resv };
  }

  /* Sensitivity (bracket creep and growth): re-optimise under each scenario and check
     whether the recommended plan still beats A. All values in the selected view. */
  function sensitivity(c, baseStrategy) {
    var a = c.assumptions, sc = [
      { id: "base", idx: a.bracketIndexation },
      (c.premium && c.premium.part2 > 0.0125) ? { id: "prem1", idx: a.bracketIndexation, prem: 0.01 } : null,
      { id: "prem05", idx: a.bracketIndexation, prem: 0.005 }, { id: "prem0", idx: a.bracketIndexation, prem: 0 },
      { id: "idx2", idx: 0.02 }, { id: "idx4", idx: 0.04 }, { id: "idxInfl", idx: a.inflation }
    ].filter(Boolean);
    return sc.map(function (s) {
      var c2 = JSON.parse(JSON.stringify(c));
      c2.assumptions.bracketIndexation = s.idx; if (s.prem != null) c2.premium.part2 = s.prem;
      var P = prepare(c2), N = P.N, defl = Math.pow(1 + realInflation(c2), N + P.ytr);
      var A = columnA(c2, P), Cre = optimise(c2), Cb = s.id === "base" ? project(c2, baseStrategy, { prep: P }) : sameWithdrawal(c2, baseStrategy, P);
      return { id: s.id, idx: s.idx, prem: c2.premium.part2, strategy: Cre.strategy, reopt: Cre,
        cMinusA: Cre.end.value - A.end.value, baseMinusA: Cb.end.value - A.end.value, cMinusAToday: (Cre.end.value - A.end.value) / defl, baseMinusAToday: (Cb.end.value - A.end.value) / defl,
        baseHolds: Cb.sustainable === true && Cb.end.value >= A.end.value - 1 || (!A.sustainable && better(Cb, A)),
        samePlan: JSON.stringify(Cre.strategy) === JSON.stringify(baseStrategy) };
    });
  }
  /* Two-pot: the same search with the retirement component treated as vested (⅓ cashable),
     to show whether the two-pot limit costs the client anything. */
  function withoutTwoPot(c) {
    var ret = (c.funds || []).reduce(function (s, f) { return s + (f.retirement || 0) + (f.contribution || 0); }, 0);
    if (ret <= 0) return null;
    var c2 = JSON.parse(JSON.stringify(c));
    c2.funds.forEach(function (f) { f.vested = (f.vested || 0) + (f.retirement || 0); f.retirement = 0; f.contribToVested = true; });
    var C2 = optimise(c2);
    return { cash: C2.cashTaken + C2.presAmount, strategy: C2.strategy, value: C2.end.value };
  }
  function sensitivityVerdict(rows) {
    var fails = rows.filter(function (r) { return !r.baseHolds; }).map(function (r) { return r.id; });
    if (!fails.length) return "holdsAll";
    var prem = fails.some(function (f) { return /^prem/.test(f); }), creep = fails.some(function (f) { return /^idx/.test(f); });
    return prem && creep ? "dependsBoth" : prem ? "dependsPremium" : "dependsCreep";
  }

  var api = {
    sensitivity: sensitivity, sensitivityVerdict: sensitivityVerdict, withoutTwoPot: withoutTwoPot,
    project: project, prepare: prepare, optimise: optimise, runAll: runAll, breakEvenYear: breakEvenYear, breakEvenGrade: breakEvenGrade, simplerTolerance: simplerTolerance, pathA: pathA, pathB: pathB, sameWithdrawal: sameWithdrawal, columnA: columnA, columnB: columnB,
    breakEven: breakEven, chooseSimpler: chooseSimpler, premiumCurve: premiumCurve, structuralPremium: structuralPremium, potRates: potRates,
    drawdownRules: drawdownRules, VIEWS: VIEWS, defaultView: defaultView, viewOf: viewOf, better: better, ruleLabel: ruleLabel, cashOptions: cashOptions, endViews: endViews,
    bandTax: bandTax, marginalRate: marginalRate, scaleBands: scaleBands, indexedTable: indexedTable,
    rebateFor: rebateFor, incomeTax: incomeTax, interestExemption: interestExemption,
    realInflation: realInflation, lumpSumTax: lumpSumTax, taxableGain: taxableGain,
    cashableAtRetirement: cashableAtRetirement, preRetirementEligible: preRetirementEligible,
    runLegacy: runLegacy, LEGACY_TABLE: LEGACY_TABLE, TAX_YEARS: TY, CURRENT_TAX_YEAR: CUR
  };
  root.RTO = api;
  if (typeof module !== "undefined") module.exports = api;
})(typeof window !== "undefined" ? window : globalThis);
