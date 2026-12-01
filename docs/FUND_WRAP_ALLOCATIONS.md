# Dated wrap allocations

Use **Investments > Fund modelling > Global SA > Wrap allocations**. A model wrap has no standalone IAL-style statement. The published factsheet series, the dated allocation-based calculation and individual account returns are different things.

- **Record allocation** only when the weights were actually applied. Enter the effective close, source and same-currency underlying weights plus cash, totalling 100%. Changes do not overwrite earlier dates. A same-date correction requires a new evidence reference explaining it; the previous revision remains visible.
- **Record dated prices** with the source and same-basis price or total-return index of the outgoing and incoming securities at a mid-month close. Supplied closes are scoped to this fund and do not replace shared month-end history. A correction can add or replace a security's specific basis without deleting the other observed closes.
- **Calculate monthly growth** compounds the return before and after each effective close. Weights drift with returns between allocation changes; month-end does not rebalance the wrap. A month-end change affects the next month's returns. Missing rebalance prices block the month by default. The explicit estimate option interpolates geometrically between available month-end prices and marks affected months. Missing month-end prices are not invented.
- **New what-if scenario** saves a comparison allocation, not an effective allocation. A saved scenario uses its weights once at the report's opening close and drifts from there. A scenario never replaces historical weights.
- Gross means before wrap-level fees, not before charges already reflected in the underlying prices. An optional documented annual asset-based fee is shown separately as a modeled drag; cash and fees compound ACT/365. This does not calculate performance-driven fees or client-specific charges, publish a NAV, or update AUM defaults.
- Allocation records, scenario revisions and dated prices are local fund records. Existing fund model transfers do not yet carry them.

## Separate workbook growth history

**Growth history** shows the source return, reconstructed return and linked growth index. The Global SA pilot uses the workbook's stored monthly returns through March 2024. From April 2024 it uses the workbook's fixed 30% Old Mutual / 45% MiPlan / 25% Satrix weights and subtracts 1.8% / 12 each month. This reproduces the workbook method, not an effective-weight replay or the 4% cash comparison. Expand a calculated month to see sources for its inputs. Import only completed months; do not turn a fee-only placeholder into recorded performance. The history uses the existing fund audit records and does not change published valuations or AUM defaults.
