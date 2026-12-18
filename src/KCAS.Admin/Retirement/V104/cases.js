/* Sample case: the R5m / R10m spreadsheet case expressed in the new tool's inputs. */
function sampleCase(over) {
  var c = {
    taxYear: "2026/27",
    client: { name: "Sample client (R5m / R10m)", age: 63, sex: "M", yearsToRetirement: 0, planToAge: 83 },
    spouse: { has: true, age: 63, sex: "F", income: 0, earlierLumpSums: 0, split: true },
    passOn: "wife",
    funds: [
      { kind: "preservation", label: "Preservation fund", vested: 5000000, savings: 0, retirement: 0, onceOffUsed: false },
      { kind: "ra", label: "RA / pension", vested: 10000000, savings: 0, retirement: 0 }
    ],
    existingLA: { value: 0, drawdown: 0 },
    earlier: { retirement: 0, withdrawal: 0 },
    severanceNow: 100000,
    voluntary: { wrapper: { value: 0, base: 0 }, direct: { value: 0, base: 0, drag: 0 }, reserve: { value: 0 } },
    income: { need: 588495.43, realIncrease: 0, other: 200000, otherGrowth: 0.03 },
    reserveRule: { type: "keep" },
    premium: { part2: 0 },
    assumptions: { growth: 0.12, conservative: 0.07, laConservativeShare: 0.25, inflation: 0.03, bracketIndexation: 0.03,
      indexExemptions: false, overrides: { la: 0.11, direct: 0.12, wrapper: 0.12, reserve: 0.12 } },
    settings: { newMoneyTo: "wrapper", sellOrder: "directFirst" }
  };
  return Object.assign(c, over || {});
}
if (typeof module !== "undefined") module.exports = { sampleCase: sampleCase };
/* Firm defaults (set by Kanaan Asset Managers, 15 Dec 2026; the premium is in taxyears.js). The master file carries its own copy (changed with
   "Save as firm defaults"); these are the values a newly built master starts with. */
var FIRM_DEFAULTS = {
  setOn: "15 Dec 2026",
  growth: 0.12, conservative: 0.08, laConservativeShare: 0, inflation: 0.06, realInflation: 0.05, bracketIndexation: 0.035,
  indexExemptions: false, overrides: {},
  cpiNote: "5.4% (Stats SA, Nov 2026); SARB inflation target 3% ± 1%."
};
/* Average official inflation (headline CPI, Stats SA, P0141 table B2), quoted next to the "in real terms" setting and in the report.
   Update every January / February: the average of the last 20 and of the last 10 calendar years. */
var CPI_AVERAGE = { to: 2025, y20: 0.055, y10: 0.049 };
/* The sample client (R5m preservation + R10m RA) on the firm's defaults. */
function sampleClientDefaults(over) {
  var c = sampleCase({
    client: { name: "Sample client", age: 63, sex: "M", yearsToRetirement: 0, planToAge: 95 },
    income: { need: 650000, realIncrease: 0, other: 200000, otherGrowth: 0.06 },
    reserveRule: { type: "totalYears", years: 2 },
    valuation: { wifeDrawdown: 0.05 },
    premium: { part2: 0.01 },
    assumptions: Object.assign({}, FIRM_DEFAULTS)
  });
  return Object.assign(c, over || {});
}
if (typeof module !== "undefined") { module.exports.FIRM_DEFAULTS = FIRM_DEFAULTS; module.exports.sampleClientDefaults = sampleClientDefaults; }

/* Built-in example clients: client 65, spouse 63 (no own income), split on, income for 30 years, period 20 years (v0.8), all vested, firm defaults. */
function exampleClient(which) {
  /* v0.7.1: totals R3m / R6m / R10m / R20m; voluntary ≈ 12.5% of the total (base cost 70%), money market ≈ 4%;
     income drawn from investments ≈ 6% / 4% / 4% / 2% of the total. */
  var sd = "30 Nov 2026";
  var funds = {
    modest: [{ kind: "ra", label: "Retirement annuity", vested: 2500000, savings: 0, retirement: 0, statementDate: sd }],
    ordinary: [{ kind: "pension", label: "Pension fund at employer", vested: 5000000, savings: 0, retirement: 0, statementDate: sd, mayResign: false }],
    middle: [{ kind: "preservation", label: "Preservation fund", vested: 3800000, savings: 0, retirement: 0, statementDate: sd }, { kind: "ra", label: "Retirement annuity", vested: 4500000, savings: 0, retirement: 0, statementDate: sd }],
    wealthy: [{ kind: "preservation", label: "Preservation fund", vested: 5500000, savings: 0, retirement: 0, statementDate: sd }, { kind: "ra", label: "Retirement annuity", vested: 11200000, savings: 0, retirement: 0, statementDate: sd }]
  }[which];
  var vol = { modest: [375000, 260000, 125000], ordinary: [750000, 525000, 250000], middle: [1250000, 875000, 450000], wealthy: [2500000, 1750000, 800000] }[which];
  // [after-tax income requirement, other taxable income]; Wealthy: R400k from investments + R300k other income (≈ R269k after tax)
  var inc = { modest: [180000, 0], ordinary: [240000, 0], middle: [400000, 0], wealthy: [670000, 300000] }[which];
  return sampleClientDefaults({ client: { name: "Example — " + which.charAt(0).toUpperCase() + which.slice(1), birthDate: "1961-06-01", age: 65, sex: "M", retireDate: "", yearsToRetirement: 0, planToAge: 95, judgeAge: 85, judgeYears: 20 },
    spouse: { has: true, name: "Spouse", birthDate: "1963-06-01", age: 63, sex: "F", income: 0, earlierLumpSums: 0, split: true }, endView: "wifeKeeps", existingLA: { value: 0, drawdown: 0 }, earlier: { retirement: 0, withdrawal: 0 },
    voluntary: { wrapper: { value: vol[0], base: vol[1] }, direct: { value: 0, base: 0, drag: 0 }, reserve: { value: vol[2] } },
    settings: { newMoneyTo: "wrapper", sellOrder: "directFirst" }, premium: { part2: 0.02 },
    funds: funds, severanceNow: 0, income: { need: inc[0], realIncrease: 0, other: inc[1], otherGrowth: 0.06 } });
}
if (typeof module !== "undefined") module.exports.exampleClient = exampleClient;
