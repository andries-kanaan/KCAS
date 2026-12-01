"""Extract a review pack from saved Kanaan Excel files; never edits or publishes data."""

import argparse
import csv
import hashlib
import json
import math
from datetime import date, datetime
from pathlib import Path

from openpyxl import load_workbook
from openpyxl.utils import column_index_from_string


SOURCES = [
    ("Offshore Fund Spreadsheet tmp.xlsm", "Equity Offshore", "USD", 9, "G", "C", [
        ("BNP Paribas", "AX", "BC"), ("Global X MSCI Argentina", "BF", "BK"),
        ("JP Morgan US Growth C USD", "BN", "BS"), ("Alger Focus Equity Z", "CT", "CY"),
        ("Xtrackers S&P 500 2x", "DB", "DG"),
    ]),
    ("Unit trust Spread sheet tmp.xlsm", "Global SA", "ZAR", 5, "H", "D", [
        ("Miplan IP Global Macro Fund B5", "Q", "V"), ("OLD MUTUAL GLOBAL EQUITY", "Y", "AD"),
        ("Satrix S&P 500 Feeder", "BM", "BR"),
    ]),
]


def number(n):
    return isinstance(n, (int, float)) and not isinstance(n, bool) and math.isfinite(n)


def month(d):
    return d.year * 12 + d.month


def sheet_rows(sheet, first_row, columns):
    columns = {k: column_index_from_string(v) for k, v in columns.items()}
    for i, row in enumerate(sheet.iter_rows(min_row=first_row, max_col=max(columns.values()), values_only=True), first_row):
        yield i, {k: row[j - 1] for k, j in columns.items()}


def extract_prices(book, layout, cutoff, filename):
    sheet = book["AllFunds"]
    out = []
    for name, dates, prices in layout:
        title = sheet[dates + "1"].value
        if not isinstance(title, str) or name.casefold() not in title.casefold():
            raise ValueError(f"Unexpected share class label for {name} at {dates}1.")
        change = column_index_from_string(dates) + 1
        from openpyxl.utils import get_column_letter
        rows = sheet_rows(sheet, 10, {"date": dates, "price": prices, "change": get_column_letter(change)})
        seen = set()
        previous = None
        for row, obs in rows:
            d, p, r = obs["date"], obs["price"], obs["change"]
            if not isinstance(d, datetime) or d.year < 1990 or month(d) > month(cutoff):
                continue
            if not number(p) and not number(r):
                continue
            notes = []
            if month(d) in seen:
                notes.append("Duplicate month; resolve before import")
            if not number(p) or p <= 0:
                notes.append("No positive NAV")
            if previous and previous[0] + 1 != month(d):
                notes.append("Gap or duplicate in history")
            if previous and previous[0] + 1 == month(d) and number(p) and p > 0 and number(r):
                if abs(p / previous[1] - 1 - r) > .001:
                    notes.append("NAV change differs from recorded return; check basis, unit scale or distribution")
            out.append([title.replace("\n", " "), d.date().isoformat(), p, r,
                        f"{filename} / AllFunds!{prices}{row}", "; ".join(notes)])
            seen.add(month(d))
            previous = (month(d), p) if number(p) and p > 0 else None
    return out


def run(source, output, cutoff):
    output.mkdir(exist_ok=False)
    manifest = {"purpose": "Pilot evidence candidates, not import-ready statements or approved prices", "cutoff": cutoff.isoformat(), "funds": []}
    for filename, fund, currency, _, nav, car, layout in SOURCES:
        path = source / filename
        with path.open("rb") as f:
            sha = hashlib.file_digest(f, "sha256").hexdigest()
        book = load_workbook(path, data_only=True, read_only=True, keep_links=False)
        try:
            prices = extract_prices(book, layout, cutoff, filename)
            fund_candidates = []
            for row, obs in sheet_rows(book[fund], 10, {"date": "A", "nav": nav, "car": car}):
                d = obs["date"]
                if isinstance(d, datetime) and 1990 <= d.year and month(d) <= month(cutoff) and number(obs["nav"]) and obs["nav"] > 0:
                    fund_candidates.append([d.date().isoformat(), obs["nav"], obs["car"],
                                            f"{filename} / {fund}!{nav}{row}"])
            for suffix, headings, rows in [
                ("underlying-price-review", ["Share class label", "Date as labelled", "NAV or price", "Recorded monthly return", "Source", "Review flag"], prices),
                ("fund-NAV-review", ["Date as labelled", "Fund NAV", "Workbook CAR candidate", "Source"], fund_candidates),
            ]:
                with (output / f"{fund} - {suffix}.csv").open("x", newline="", encoding="utf-8-sig") as stream:
                    writer = csv.writer(stream)
                    writer.writerow(headings)
                    writer.writerows(rows)
            manifest["funds"].append({"fund": fund, "fundCurrency": currency, "file": filename, "sha256": sha,
                                      "underlyingRows": len(prices), "flaggedRows": sum(bool(r[-1]) for r in prices),
                                      "fundNavRows": len(fund_candidates),
                                      "lastFundNavCandidate": max((r[0] for r in fund_candidates), default=None)})
        finally:
            book.close()
    with (output / "Source manifest.json").open("x", encoding="utf-8") as stream:
        json.dump(manifest, stream, indent=2)
    print(json.dumps(manifest, indent=2))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("workbook_folder", type=Path)
    parser.add_argument("new_review_folder", type=Path)
    parser.add_argument("--through-month", required=True, help="Last completed month, YYYY-MM")
    args = parser.parse_args()
    cutoff = date.fromisoformat(args.through_month + "-01")
    if month(cutoff) >= month(date.today()):
        parser.error("Select a completed month; current-month placeholders are not evidence.")
    run(args.workbook_folder, args.new_review_folder, cutoff)
