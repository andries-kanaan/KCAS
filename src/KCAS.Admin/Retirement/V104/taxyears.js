/* =====================================================================
   TAX-YEAR BLOCK  —  every figure that changes yearly lives here.
   ---------------------------------------------------------------------
   HOW TO UPDATE (each February, after the Budget speech):
   1. Copy the latest year's object, give it the new key (e.g. "2027/28").
   2. Update each figure from these official sources:
      - brackets, rebates, thresholds:
          SARS "Rates of tax for individuals"
          https://www.sars.gov.za/tax-rates/income-tax/rates-of-tax-for-individuals/
      - interestExemption: SARS Budget FAQ / Budget Tax Guide (Treasury)
      - cgt (inclusion, annual exclusion, death exclusion):
          https://www.sars.gov.za/tax-rates/income-tax/capital-gains-tax-cgt/
      - lumpRetirement, lumpWithdrawal:
          https://www.sars.gov.za/tax-rates/income-tax/retirement-lump-sum-benefits/
      - laCommutation, deMinimisTotal, deMinimisAnnuity:
          Budget Review / Rates and Monetary Amounts Bill (Treasury),
          Income Tax Act definitions of "living annuity" and "retirement interest".
      - bracketIndexation: new lowest bracket top ÷ previous lowest bracket top − 1.
   3. Set CURRENT_TAX_YEAR to the new key.
   4. Fill in `verified` with the date and who checked it.
   Brackets are given as [lower bound, marginal rate]; the fixed amounts
   (e.g. "44 118 + 26%") are calculated from them, so they cannot go out of step.
   ===================================================================== */
var TAX_YEARS = {
  "2026/27": {
    label: "2026/27 (1 Mar 2026 – 28 Feb 2027)",
    verified: "14 Dec 2026 against SARS rates page, SARS Budget 2026 FAQ, Treasury Budget 2026 Tax Guide, Momentum Budget 2026 legal update",
    brackets: [[0, 0.18], [245100, 0.26], [383100, 0.31], [530200, 0.36], [695800, 0.39], [887000, 0.41], [1878600, 0.45]],
    rebates: { primary: 17820, secondary: 9765, tertiary: 3249 },
    thresholds: { under65: 99000, from65: 153250, from75: 171300 },   // for display; tax engine uses rebates
    interestExemption: { under65: 23800, from65: 34500 },
    cgt: { inclusion: 0.40, annualExclusion: 50000, deathExclusion: 440000 },
    lumpRetirement: [[0, 0], [550000, 0.18], [770000, 0.27], [1155000, 0.36]],
    lumpWithdrawal: [[0, 0], [27500, 0.18], [726000, 0.27], [1089000, 0.36]],
    laMin: 0.025, laMax: 0.175,
    laCommutation: 150000,       // LA may be commuted in full if value falls below this (per insurer/fund)
    deMinimisTotal: 360000,      // retirement component + non-vested part of vested component below this → may be taken fully in cash
    deMinimisAnnuity: 240000,    // = two-thirds of R360 000 (the annuitisable portion); quoted as "R240 000" in the Rates Bill
    bracketIndexation: 0.0337    // 245 100 / 237 100 − 1 (Budget 2026)
  },
  "2025/26": {
    label: "2025/26 (1 Mar 2025 – 28 Feb 2026) — reference only (same as 2023/24 and 2024/25)",
    verified: "14 Dec 2026 against SARS archive",
    brackets: [[0, 0.18], [237100, 0.26], [370500, 0.31], [512800, 0.36], [673000, 0.39], [857900, 0.41], [1817000, 0.45]],
    rebates: { primary: 17235, secondary: 9444, tertiary: 3145 },
    thresholds: { under65: 95750, from65: 148217, from75: 165689 },
    interestExemption: { under65: 23800, from65: 34500 },
    cgt: { inclusion: 0.40, annualExclusion: 40000, deathExclusion: 300000 },
    lumpRetirement: [[0, 0], [550000, 0.18], [770000, 0.27], [1155000, 0.36]],
    lumpWithdrawal: [[0, 0], [27500, 0.18], [726000, 0.27], [1089000, 0.36]],
    laMin: 0.025, laMax: 0.175,
    laCommutation: 125000, deMinimisTotal: 247500, deMinimisAnnuity: 165000,
    bracketIndexation: 0.0
  }
};
var CURRENT_TAX_YEAR = "2026/27";

/* =====================================================================
   PREMIUM QUESTIONNAIRE — the ticked items add up to the client's premium (clamped 0–4%). Weights set by Gert, 15 Dec 2026 (v0.8: 2.0% in total).
   ===================================================================== */
var PREMIUM_QUESTIONNAIRE = {
  /* Each item has a slider from 0% to 2% (steps of 0.1%). Ticked items count:
     the "plus" items add, the "minus" items subtract. Default: the four plus items
     ticked, adding up to 2.0%; the minus items unticked. Total kept between 0% and 4%. */
  min: 0.0, max: 0.04, sliderMax: 0.02, step: 0.001,
  items: [
    { id: "liquidity",   group: "plus",  value: 0.006, on: true,  en: "Liquidity — the money is available in full whenever it is needed (emergencies, large expenses, family)", af: "Likiditeit — die geld is ten volle beskikbaar wanneer dit nodig is (noodgevalle, groot uitgawes, familie)" },
    { id: "flexibility", group: "plus",  value: 0.006, on: true,  en: "Investment flexibility — it can be invested in anything: alternatives, hedge funds, gold, property, a business, no offshore limits", af: "Beleggingsbuigsaamheid — dit kan in enigiets belê word: alternatiewe beleggings, verskansingsfondse, goud, eiendom, 'n besigheid, geen buitelandse perke nie" },
    { id: "sovereign",   group: "plus",  value: 0.006, on: true,  en: "Sovereign risk mitigation — it can be held truly outside South Africa (SA-specific risk, emigration, children abroad)", af: "Beperking van landsrisiko — dit kan werklik buite Suid-Afrika gehou word (SA-spesifieke risiko, emigrasie, kinders in die buiteland)" },
    { id: "income",      group: "plus",  value: 0.002, on: true,  en: "Income control — any amount can be drawn, without the 2.5% minimum and 17.5% maximum", af: "Inkomstebeheer — enige bedrag kan onttrek word, sonder die 2,5%-minimum en 17,5%-maksimum" },
    { id: "creditor",    group: "minus", value: 0.005, on: false, en: "Creditor protection is important (business or professional risk); a living annuity is protected", af: "Beskerming teen skuldeisers is belangrik (besigheids- of beroepsrisiko); 'n lewende annuïteit is beskerm" },
    { id: "spouseprot",  group: "minus", value: 0.005, on: false, en: "The spouse would struggle to manage capital; a living annuity protects the spouse's income", af: "Die gade sou sukkel om kapitaal te bestuur; 'n lewende annuïteit beskerm die gade se inkomste" },
    { id: "estate",      group: "minus", value: 0.003, on: false, en: "Estate liquidity or estate duty is a concern (a living annuity is usually outside the estate)", af: "Boedellikiditeit of boedelbelasting is 'n bekommernis ('n lewende annuïteit is gewoonlik buite die boedel)" }
  ]
};

if (typeof module !== "undefined") module.exports = { TAX_YEARS: TAX_YEARS, CURRENT_TAX_YEAR: CURRENT_TAX_YEAR, PREMIUM_QUESTIONNAIRE: PREMIUM_QUESTIONNAIRE };
