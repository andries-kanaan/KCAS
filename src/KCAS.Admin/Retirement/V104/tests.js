/* Unit tests for the calculation engine. Run in Node (node tests.js) or in the browser (RTO_TESTS.run()). */
(function (root) {
  var R = root.RTO || (typeof require !== "undefined" ? require("./engine.js") : null);
  var sampleCase = root.sampleCase || (typeof require !== "undefined" ? require("./cases.js").sampleCase : null);
  function run() {
    var results = [], T = R.TAX_YEARS["2026/27"], tb = R.indexedTable(T, 0, 0, false);
    function eq(name, got, exp, tol) { tol = tol == null ? 0.005 : tol; results.push({ name: name, got: got, exp: exp, pass: Math.abs(got - exp) <= tol }); }
    function ok(name, cond) { results.push({ name: name, got: cond, exp: true, pass: !!cond }); }

    // --- Income tax 2026/27: fixed amounts in the SARS table follow from the brackets
    eq("Bracket sum to 383 100 = 79 998", R.bandTax(383100, T.brackets), 79998);
    eq("Bracket sum to 530 200 = 125 599", R.bandTax(530200, T.brackets), 125599);
    eq("Bracket sum to 695 800 = 185 215", R.bandTax(695800, T.brackets), 185215);
    eq("Bracket sum to 887 000 = 259 783", R.bandTax(887000, T.brackets), 259783);
    eq("Bracket sum to 1 878 600 = 666 339", R.bandTax(1878600, T.brackets), 666339);
    // --- Rebates by age; thresholds are where tax becomes zero
    eq("Tax R1m, age 60", R.incomeTax(1000000, 60, tb), 288293);
    eq("Tax R1m, age 66 (secondary rebate)", R.incomeTax(1000000, 66, tb), 278528);
    eq("Tax R1m, age 76 (tertiary rebate)", R.incomeTax(1000000, 76, tb), 275279);
    eq("Threshold <65: R99 000 → no tax", R.incomeTax(99000, 64, tb), 0);
    eq("Threshold 65–74: R153 250 → no tax", R.incomeTax(153250, 70, tb), 0);
    eq("Threshold 75+: R171 300 → no tax", R.incomeTax(171300, 80, tb), 0);
    eq("Interest exemption <65", R.interestExemption(64, tb), 23800);
    eq("Interest exemption 65+", R.interestExemption(65, tb), 34500);
    // --- Indexation
    var t10 = R.indexedTable(T, 0.034, 10, false);
    eq("Indexed lowest bracket top after 10 years @3.4%", t10.brackets[1][0], 245100 * Math.pow(1.034, 10), 0.01);
    eq("Interest exemption not indexed by default", t10.interestExemption.under65, 23800);
    // --- Lump sums and aggregation
    eq("Retirement table: R550 000 tax-free", R.lumpSumTax(550000, 0, "retirement", T), 0);
    eq("Retirement table: R770 000", R.lumpSumTax(770000, 0, "retirement", T), 39600);
    eq("Retirement table: R5m with R100k earlier (sample)", R.lumpSumTax(5000000, 100000, "retirement", T), 1563750);
    eq("Withdrawal table: R100 000 (old severance error)", R.lumpSumTax(100000, 0, "withdrawal", T), 13050);
    eq("Severance R100 000 on retirement table", R.lumpSumTax(100000, 0, "retirement", T), 0);
    eq("Withdrawal R500k before retirement", R.lumpSumTax(500000, 0, "withdrawal", T), 85050);
    eq("…then R1m at retirement is aggregated (uses up the R550k)", R.lumpSumTax(1000000, 500000, "retirement", T), 267750);
    eq("…versus R1m at retirement with no earlier withdrawal", R.lumpSumTax(1000000, 0, "retirement", T), 101700);
    // --- CGT
    eq("Taxable gain: R150k gain, R50k exclusion, 40%", R.taxableGain(150000, 50000, 0.4), 40000);
    eq("Taxable gain below exclusion", R.taxableGain(30000, 50000, 0.4), 0);
    // --- Two-pot / eligibility
    eq("RA R10m vested: ⅓ cashable", R.cashableAtRetirement({ kind: "ra", vested: 10e6 }).max, 10e6 / 3, 0.01);
    eq("Provident vested rights: all cashable", R.cashableAtRetirement({ kind: "providentVested", vested: 1e6 }).max, 1e6);
    eq("De minimis: RA R300k (⅔ = R200k ≤ R240k) all cashable", R.cashableAtRetirement({ kind: "ra", vested: 300000 }).max, 300000);
    eq("Above de minimis: RA R400k → ⅓", R.cashableAtRetirement({ kind: "ra", vested: 400000 }).max, 400000 / 3, 0.01);
    eq("Savings component fully cashable, retirement component not", R.cashableAtRetirement({ kind: "pension", vested: 0, savings: 50000, retirement: 900000 }).max, 50000);
    eq("RA: no pre-retirement withdrawal", R.preRetirementEligible({ kind: "ra", vested: 1e6 }), 0);
    eq("Preservation: once-off already used", R.preRetirementEligible({ kind: "preservation", vested: 1e6, onceOffUsed: true }), 0);
    eq("Preservation: vested only eligible", R.preRetirementEligible({ kind: "preservation", vested: 1e6, savings: 2e5, retirement: 3e5 }), 1e6);

    // --- Legacy reconciliation (§10)
    var L = R.runLegacy({ pres: 5e6, ra: 10e6, severance: 1e5, otherIncome: 2e5, gLA: 0.11, gV: 0.12, persons: 2, bracketAdj: 0.03,
      drawA: 0.06, yearsBeforeRetirement: 0, age: 63, years: 20, finalFrac: 0.5, presWithdrawalFrac: 0, laPct: 0.03 });
    eq("Legacy: Y1 Column A tax", L.rows[0].A.tax, 311504.57, 0.01);
    eq("Legacy: Y1 Column B voluntary withdrawal", L.rows[0].B.withdrawal, 368877.64, 0.01);
    eq("Legacy: Y20 Column A final", L.A_final, 41477240, 1);
    eq("Legacy: Y20 Column B final", L.B_final, 48172139, 1);
    eq("Legacy: total tax A", L.totalTaxA, 11033511, 1);
    eq("Legacy: total tax B", L.totalTaxB, 6883157, 1);
    eq("Legacy: optimiser target", L.optimiserTarget, 37951401, 1);

    // --- Projection engine properties
    var c = sampleCase({ income: { need: 770000, realIncrease: 0, other: 200000, otherGrowth: 0.03 } });
    ["A", "B", "full"].forEach(function (p) {
      var s = p === "A" ? R.pathA(c) : p === "B" ? R.pathB(c) : { presFrac: 0, cash: 5e6, rule: { type: "fixed", rate: 0.03 } };
      var r = R.project(c, s, { detail: true });
      var worst = 0, rateOK = true;
      r.rows.forEach(function (y) { worst = Math.max(worst, Math.abs(y.afterTax - y.need)); if (y.laRate < 0.025 - 1e-9 || y.laRate > 0.175 + 1e-9) rateOK = false; });
      ok("Path " + p + ": after-tax income equals the need every year (max gap R" + worst.toFixed(2) + ")", worst < 1);
      ok("Path " + p + ": LA drawdown always within 2.5%–17.5%", rateOK);
    });
    var rB = R.project(c, R.pathB(c), { detail: true });
    eq("Path B takes the remaining tax-free amount (R550k − R100k severance)", rB.cashTaken, 450000, 0.01);
    eq("Path B lump-sum tax is nil", rB.lumpTax, 0, 0.01);
    var rebOK = rB.rows.some(function (y) { return y.ageClient === 65; }) && rB.rows.some(function (y) { return y.ageClient === 75; });
    ok("Projection passes ages 65 and 75 (rebates step up)", rebOK);
    // Spouse split lowers tax when income is split
    var cs = sampleCase({ voluntary: { wrapper: { value: 0, base: 0 }, direct: { value: 0, base: 0, drag: 0 }, reserve: { value: 3e6 } }, reserveRule: { type: "keep" } });
    var on = R.project(cs, R.pathA(cs)), off = R.project(Object.assign({}, cs, { spouse: Object.assign({}, cs.spouse, { split: false }) }), R.pathA(cs));
    ok("Splitting interest with spouse reduces lifetime tax", on.totalTax < off.totalTax);
    // Optimiser never does worse than A or B
    var C = R.optimise(c), vA = R.project(c, R.pathA(c)).end.value, vB = rB.end.value;
    ok("Optimised plan ≥ path A and path B", C.end.value >= vA - 0.01 && C.end.value >= vB - 0.01);
    // --- v0.8.3: the drawdown from the living annuity is optimised in every column
    var cA = R.columnA(c), cB = R.columnB(c), allR = R.runAll(c), Pd = R.prepare(c);
    ok("Column A and standard advice: optimal drawdown ≥ drawing only what is needed", cA.end.value >= vA - 0.01 && cB.end.value >= vB - 0.01);
    ok("Column A beats every fixed drawdown rate from 2.5% to 17.5%", R.drawdownRules(Pd.base).every(function (rl) { var r = R.project(c, { presFrac: 0, cash: 0, rule: rl }, { prep: Pd }); return !R.better(r, cA); }));
    ok("Column A makes no withdrawal; the results use the optimised columns", cA.cashTaken === 0 && cA.presAmount === 0 && JSON.stringify(allR.A.strategy) === JSON.stringify(cA.strategy) && JSON.stringify(allR.B.strategy) === JSON.stringify(cB.strategy));
    ok("Recommendation within the simpler-plan margin of the best plan and not below Column A", allR.C.end.value >= allR.A.end.value - 1);
    var lo = sampleCase({ funds: [{ kind: "ra", vested: 0 }], existingLA: { value: 8e6, drawdown: 0.05 }, severanceNow: 0, income: { need: 300000, realIncrease: 0, other: 0, otherGrowth: 0.03 } }), lr = R.runAll(lo);
    ok("Only a living annuity: all columns are the same, at the optimal drawdown", JSON.stringify(lr.A.strategy) === JSON.stringify(lr.C.strategy) && JSON.stringify(lr.B.strategy) === JSON.stringify(lr.C.strategy) && lr.A.end.value >= lr.need.end.value - 0.01);
    // --- v0.8.4: at least the tax-free part is always recommended
    [[1.5e6, 9e6, 0.02], [1.5e6, 9e6, 0], [3e6, 5e6, 0], [6e5, 2e7, 0], [8e6, 2e6, 0]].forEach(function (z) {
      var fc = sampleCase({ funds: [{ kind: "ra", vested: z[0] }], severanceNow: 0, income: { need: 400000, realIncrease: 0, other: 0, otherGrowth: 0.03 }, premium: { part2: z[2] } }); fc.voluntary.wrapper = { value: z[1], base: z[1] * 0.7 };
      var fr = R.runAll(fc), tf = Math.min(550000, z[0] / 3);
      ok("RA R" + z[0] / 1e6 + "m, voluntary R" + z[1] / 1e6 + "m, premium " + z[2] * 100 + "%: at least the tax-free part is withdrawn", fr.C.presAmount + fr.C.cashTaken >= tf - 1);
    });
    var used = sampleCase({ funds: [{ kind: "ra", vested: 1.5e6 }], severanceNow: 0, earlier: { retirement: 3e6, withdrawal: 0 }, premium: { part2: 0 } }), ur = R.runAll(used);
    ok("Tax-free part already used up: no forced withdrawal", ur.minFree === false);
    // --- Two-pot contributions before retirement
    var ct = sampleCase({ client: { name: "x", age: 55, sex: "M", yearsToRetirement: 5, planToAge: 90 }, funds: [{ kind: "ra", vested: 1e6, savings: 0, retirement: 0, contribution: 120000 }],
      assumptions: Object.assign({}, c.assumptions, { overrides: { la: 0.10, direct: 0.10, wrapper: 0.10, reserve: 0.10 } }) });
    var pc = R.project(ct, R.pathA(ct)), fa = pc.fundsAtRet[0], ann5 = (Math.pow(1.1, 5) - 1) / 0.1;
    eq("Contributions: ⅓ to the savings component", fa.savings, 40000 * ann5, 0.01);
    eq("Contributions: ⅔ to the retirement component", fa.retirement, 80000 * ann5, 0.01);
    eq("Cashable = ⅓ of vested + all of savings", fa.cashable, 1e6 * Math.pow(1.1, 5) / 3 + 40000 * ann5, 0.01);
    // --- Small LA commuted below R150 000
    var sm = sampleCase({ funds: [{ kind: "ra", vested: 600000 }], severanceNow: 0, income: { need: 60000, realIncrease: 0, other: 0, otherGrowth: 0.03 } });
    var rs2 = R.project(sm, { presFrac: 0, cash: 0, rule: { type: "fixed", rate: 0.175 } }, { detail: true });
    var com = rs2.lumps.filter(function (l) { return /commuted/.test(l.what); })[0];
    ok("LA below R150 000 is commuted (retirement table, aggregated)", com && com.amount < 150000 && Math.abs(com.tax - R.lumpSumTax(com.amount, com.earlier, "retirement", T)) < 0.01);
    ok("…and the LA is empty afterwards", rs2.rows[rs2.rows.length - 1].laEnd === 0);
    // --- One income-growth figure
    var K = root.exampleClient ? { exampleClient: root.exampleClient, sampleClientDefaults: root.sampleClientDefaults } : require("./cases.js");
    var g1 = K.sampleClientDefaults({ income: { need: 650000, other: 200000, growth: 0.05 } }), r5 = R.project(g1, R.pathA(g1), { detail: true });
    eq("Income requirement grows at the chosen rate (5%)", r5.rows[10].need, 650000 * Math.pow(1.05, 10), 0.01);
    eq("Other income grows at the same rate", r5.rows[10].other, 200000 * Math.pow(1.05, 10), 0.01);
    // --- v0.8.6: the recommended withdrawal at a premium of 0%, with the income that is optimal there
    ["modest", "ordinary", "middle", "wealthy"].forEach(function (n) {
      var ec = K.exampleClient(n); ec.premium.part2 = 0.02; var er = R.runAll(ec), Pe = R.prepare(ec), own = R.sameWithdrawal(ec, er.C.strategy, Pe, 0), kept = R.project(ec, er.C.strategy, { prep: Pe, part2: 0 }), o0 = R.optimise(ec, { part2: 0 });
      ok(n + ", tax alone: recommended withdrawal with its best income ≥ with the income for 2%, ≤ the optimum, and better than no withdrawal", own.end.value >= kept.end.value - 0.01 && own.end.value <= o0.end.value + 0.01 && own.end.value > R.columnA(ec, Pe, 0).end.value);
    });
    // --- Simpler plan within 2%
    var oc = K.exampleClient("modest"); oc.funds = [{ kind: "ra", label: "Retirement annuity", vested: 2000000, savings: 0, retirement: 0, statementDate: "30 Nov 2026" }]; oc.voluntary = { wrapper: { value: 0, base: 0 }, direct: { value: 0, base: 0, drag: 0 }, reserve: { value: 0 } }; oc.income.need = 120000; oc.premium.part2 = 0.01;   // the v0.6 "Ordinary" case
    oc = K.exampleClient("modest"); oc.premium.part2 = 0.02; oc.assumptions = Object.assign({}, K.FIRM_DEFAULTS || root.FIRM_DEFAULTS);   // v0.8.3: with every column at its optimal drawdown, the Modest example is the simpler-plan case
    var allO = R.runAll(oc);
    ok("Modest example, 2%: a simpler plan within 2% is recommended instead of the best one", allO.simpler === true && allO.C.end.value >= allO.best.end.value * 0.98 - 1);
    // --- End views
    ok("Default view with spouse: wife keeps the LA", R.viewOf(c) === "wifeKeeps");
    var single = sampleCase({ spouse: { has: false } });
    ok("Default view without spouse: cashed out on his death", R.viewOf(single) === "hisCash");
    var rs = R.project(single, R.pathB(single));
    ok("No spouse: views (a) and (b) fall back to (c)", rs.end.wifeKeeps === rs.end.hisCash && rs.end.wifeCash === rs.end.hisCash);
    var rFull = R.project(c, { presFrac: 0, cash: 5e6, rule: { type: "fixed", rate: 0.03 } });
    ok("After he took the ⅓, her own R550 000 and bands make (b) ≥ (c)", rFull.end.wifeCash >= rFull.end.hisCash);
    eq("(c) LA tax uses his aggregation (incl. ⅓ and severance)", rFull.end.hisLumpTax, R.lumpSumTax(rFull.end.la, 5.1e6, "retirement", T), 0.01);
    eq("(b) LA tax uses her aggregation (no earlier lump sums)", rFull.end.herLumpTax, R.lumpSumTax(rFull.end.la, 0, "retirement", T), 0.01);
    // (a) method check: LA R10m, wife 70, no own income, 5% drawdown, 2026/27 tables
    var Pm = R.prepare(c), ctxm = { tb: tb, ageC: 70, ageS: 70, baseC: 0, gC: 0, gS: 0, S: 0, L: 0 };
    var vm = R.endViews(c, Pm, ctxm, { la: 1e7, r: 0, d: 0, db: 0, x: 0, xb: 0 }, 0);
    eq("(a) her tax on R500 000 LA income at 70 = R88 652", vm.wifeAvgRate * 500000, 88652, 0.01);
    eq("(a) LA after her income tax = R10m × (1 − 17.73%)", vm.wifeKeeps, 1e7 - 88652 * 20, 0.5);
    // Reserve option 3: total conservative money covers N years of need every year (while money lasts)
    var sc = root.sampleClientDefaults ? root.sampleClientDefaults() : require("./cases.js").sampleClientDefaults({ income: { need: 650000, realIncrease: 0, other: 200000, otherGrowth: 0.06 } });
    ["A", "C"].forEach(function (p) {
      var st = p === "A" ? R.pathA(sc) : R.optimise(sc).strategy, rr = R.project(sc, st, { detail: true }), bad = 0;
      rr.rows.forEach(function (y) { if (y.shortfall < 1 && y.consCover < y.consRequired - 1) bad++; });
      ok("Option 3, path " + p + ": reserve + LA conservative part ≥ 2 years of need in every year (" + bad + " years short)", bad === 0);
    });
    var hi = R.project(sc, { presFrac: 0, cash: 5e6, rule: { type: "fixed", rate: 0.175 } }, { detail: true }), topped = hi.rows.some(function (y) { return y.topUp > 1; });
    ok("Reserve: when a 17.5% drawdown shrinks the LA below 2 years of need, voluntary money tops it up", topped);
    var y0 = R.project(sc, R.pathA(sc), { detail: true }).rows[0];
    var invNeed = 650000 - (200000 - R.incomeTax(200000, 63, R.indexedTable(T, 0.035, 0, false)));
    eq("Reserve held in the LA first: LA money-market part = 2 years of the income drawn from investments", y0.laReserve, 2 * invNeed, 1);
    eq("…and voluntary money holds no reserve while the LA covers it", y0.reserveEnd, 0, 1);
    var r1 = R.potRates(sc, 0.01);
    ok("One premium (v0.7): voluntary funds grow at the growth return (12%); compulsory funds at 1% less (11%)", Math.abs(r1.la - 0.11) < 1e-12 && Math.abs(r1.wrapper - 0.12) < 1e-12);
    ok("(d) balances = LA + voluntary", Math.abs(rFull.end.balances - rFull.end.la - rFull.end.voluntary) < 0.01);
    // Judging age and break-even grading (v0.6)
    var jc = K.exampleClient("middle"), Pj = R.prepare(jc);
    ok("Period of 20 years: a 65-year-old is compared over 20 years, the income checked over 30", Pj.N === 20 && Pj.NS === 30);
    var jOld = JSON.parse(JSON.stringify(jc)); jOld.client.age = 88; var Po = R.prepare(jOld);
    ok("An 88-year-old is judged over at least 5 years (age 93), within the income horizon", Po.N === 5 && Po.NS === 7);
    var jr = R.project(jc, R.pathA(jc), { prep: Pj, detail: true });
    ok("Projection runs to the income horizon; the end value is taken at the end of the period", jr.rows.length === 30 && jr.end === jr.views[20]);
    ok("Break-even grade: 8 years at 73 → very positive; 18 years at 83 → moderate; 30 years at 75 (young client) → very positive; 22 years at 87 → weak; none → 0",
      R.breakEvenGrade(8, 65) === 4 && R.breakEvenGrade(18, 65) === 2 && R.breakEvenGrade(30, 45) === 4 && R.breakEvenGrade(22, 65) === 1 && R.breakEvenGrade(null, 65) === 0);
    ok("Simpler-plan margin widens with a late break-even: 2% / 4% / 7%", R.simplerTolerance(jc, 4) === 0.02 && R.simplerTolerance(jc, 2) === 0.04 && R.simplerTolerance(jc, 1) === 0.07);
    // v0.8: firm default premium 2.0% (compulsory funds grow at 10% when voluntary funds grow at 12%)
    var Q8 = root.PREMIUM_QUESTIONNAIRE || require("./taxyears.js").PREMIUM_QUESTIONNAIRE, q8 = Q8.items.reduce(function (t, i) { return t + (i.on ? (i.group === "minus" ? -1 : 1) * i.value : 0); }, 0);
    ok("Firm default premium: the four ticked benefits add up to 2.0%, so compulsory funds grow at 10%", Math.abs(q8 - 0.02) < 1e-12 && Math.abs(R.potRates(jc, q8).la - 0.10) < 1e-12);
    var pass = results.filter(function (r) { return r.pass; }).length;
    return { results: results, passed: pass, total: results.length };
  }
  root.RTO_TESTS = { run: run };
  if (typeof module !== "undefined" && require.main === module) {
    var o = run(); o.results.forEach(function (r) { console.log((r.pass ? "PASS " : "FAIL ") + r.name + (r.pass ? "" : "  got " + r.got + " expected " + r.exp)); });
    console.log(o.passed + " / " + o.total + " passed");
  }
})(typeof window !== "undefined" ? window : globalThis);
