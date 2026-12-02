namespace KCAS.Admin.Data;

public sealed record IalPolicyOwner(string Account, int LegacyClientId, string Name, string Product, string ProductType, bool Closed,
    int? ClientId = null, IalSurrenderEvidence? Surrender = null);
public sealed record IalSurrenderEvidence(int InvestmentAccountId, int TransactionId, DateOnly Date);
public sealed record IalAbsentPolicyDecision(string Account, string Reason);
public sealed record IalStatementZero(int LegacyClientId, string Currency)
{
    private const string Label = "Not listed on IAL statement";
    public string Fund => Currency == "GBP" ? Label + " (GBP)" : Label;
    internal static bool IsLabel(string fund) => fund == Label || fund == Label + " (GBP)";
}
public sealed record IalPolicyChange(string Account, string Status, string Detail, int Updated = 0, int Added = 0, int Retired = 0,
    int? ClientId = null, string? ClientName = null, bool AdministratorFollowUp = false, IalSurrenderEvidence? Surrender = null,
    bool CanRecordAbsent = false, IalAbsentPolicyDecision? AbsenceDecision = null, IalStatementZero? StatementZero = null);

internal static class IalPolicyReconciliation
{
    internal const string ConfirmedSurrender = "Confirmed surrender";
    internal const string RecordedAbsent = "Absent from statement";

    internal static bool IsFullRepurchase(string? description) => description?.Trim().TrimEnd('.').ToUpperInvariant() is
        "FULL REPURCHASE" or "FULL SURRENDER" or "FULL REDEMPTION" or "FULL WITHDRAWAL";

    internal static IalBalanceMatch Match(IalStatement statement, IReadOnlyList<IalBalanceMap> current,
        IReadOnlyList<IalPolicyOwner> owners, IReadOnlyList<IalHistoricalHolding> archive,
        IReadOnlyDictionary<int, string>? clientNames = null,
        IReadOnlyDictionary<string, IalAbsentPolicyDecision>? absenceDecisions = null)
    {
        var positions = statement.Positions.Where(p => p.Product.Equals(IalMonthlyStatement.ClientProduct, StringComparison.OrdinalIgnoreCase))
            .ToLookup(p => p.Account, StringComparer.OrdinalIgnoreCase);
        var existing = current.ToLookup(p => p.Account, StringComparer.OrdinalIgnoreCase);
        var reportedAccounts = statement.Positions.Select(p => p.Account).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var accountOwners = owners.ToLookup(p => p.Account, StringComparer.OrdinalIgnoreCase);
        var archived = archive.ToLookup(p => p.Account, StringComparer.OrdinalIgnoreCase);
        var accounts = positions.Select(g => g.Key).Concat(existing.Select(g => g.Key))
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase);

        var matched = new List<IalBalanceRow>();
        var retained = new List<IalBalanceMap>();
        var retired = new List<IalBalanceMap>();
        var held = new List<IalPolicyChange>();
        var reviewed = new List<IalPolicyChange>();
        var outOfScope = statement.Positions.Length - positions.Sum(g => g.Count());
        var belowThreshold = 0;

        foreach (var account in accounts)
        {
            var rows = positions[account].ToArray();
            var before = existing[account].ToArray();
            var liveOwners = accountOwners[account].Where(x => !x.Closed).ToArray();
            var archiveProof = archived[account].Where(h => h.LegacyClientId is > 0 && rows.Any(p =>
                p.TradingCurrency == h.Currency && p.NativeValue is decimal native &&
                IalMonthlyStatement.Money(native) == h.Native && IalMonthlyStatement.Alias(h.Fund, p.Instrument))).ToArray();
            var clientIds = before.Select(m => m.LegacyClientId).Concat(liveOwners.Select(o => o.LegacyClientId))
                .Concat(archiveProof.Select(a => a.LegacyClientId!.Value)).Distinct().ToArray();

            if (rows.Length == 0)
            {
                var absent = !reportedAccounts.Contains(account);
                var ownership = accountOwners[account].ToArray();
                var owner = ownership.Length == 1 && ownership[0].LegacyClientId > 0 &&
                    before.All(holding => holding.LegacyClientId == ownership[0].LegacyClientId) ? ownership[0] : null;
                var canRecordAbsent = absent && before.Length > 0 && owner is not null;
                if (absent && before.Length > 0 && owner is { Closed: true, Surrender: { } proof } &&
                    proof.Date <= statement.Date && before.All(holding => holding.PreviousDate <= proof.Date ||
                        holding.PreviousUsd == 0 && IalStatementZero.IsLabel(holding.Fund)))
                {
                    retired.AddRange(before);
                    reviewed.Add(new(account, ConfirmedSurrender,
                        $"Full surrender recorded on {proof.Date:dd MMM yyyy}; transaction #{proof.TransactionId} left a zero balance. Remove the current balances and keep the previous history.",
                        Retired: before.Length, ClientId: owner.ClientId, ClientName: owner.Name, Surrender: proof));
                }
                else if (canRecordAbsent && absenceDecisions?.GetValueOrDefault(account) is { } decision)
                {
                    retired.AddRange(before);
                    var currency = before.All(holding => IalMonthlyStatement.IsSterling(holding.Fund)) ? "GBP" : "USD";
                    reviewed.Add(new(account, RecordedAbsent, "Record zero at this statement date because no holding was reported. This does not record a surrender or payout.",
                        Retired: before.Length, ClientId: owner!.ClientId, ClientName: owner.Name, AdministratorFollowUp: true,
                        CanRecordAbsent: true, AbsenceDecision: decision, StatementZero: new(owner.LegacyClientId, currency)));
                }
                else if (absent)
                {
                    held.Add(new(account, "Review", "The policy is absent and KCAS could not verify its full surrender. Previous balances and dates will not change.",
                        ClientId: owner?.ClientId, ClientName: owner?.Name ?? before.FirstOrDefault()?.Name, AdministratorFollowUp: true,
                        CanRecordAbsent: canRecordAbsent));
                    retained.AddRange(before);
                }
                else
                    Hold("The account is reported outside the linked policy scope. Keep its previous balances and dates.");
                continue;
            }
            if (clientIds.Length != 1 || clientIds[0] <= 0 || liveOwners.Length == 0 && accountOwners[account].Any(x => x.Closed))
            {
                Hold("KCAS could not establish one current policy owner from its records and the verified archive.");
                continue;
            }
            if (!HasCompleteCoverage(rows))
            {
                Hold("Policy coverage could not be confirmed: expected distinct instruments, one account currency and approximately 100% of the account.");
                continue;
            }

            var next = new List<IalBalanceRow>();
            var obsolete = new List<IalBalanceMap>();
            var handled = new HashSet<int>();
            string? error = null;
            foreach (var holding in before)
            {
                var exact = rows.Where(p => p.InstrumentAccount.Equals(holding.InstrumentAccount, StringComparison.OrdinalIgnoreCase) &&
                    p.Code.Equals(holding.InstrumentCode, StringComparison.OrdinalIgnoreCase)).ToArray();
                var candidates = exact.Length > 0 ? exact : rows.Where(p => IalMonthlyStatement.Alias(holding.Fund, p.Instrument)).ToArray();
                if (candidates.Length == 0) { obsolete.Add(holding); continue; }
                if (candidates.Length != 1 || !handled.Add(candidates[0].Row))
                {
                    error = $"Existing holding {holding.Fund} matches more than one record, or shares a match with another holding.";
                    break;
                }
                var position = candidates[0];
                if (!CanValue(position) || (position.TradingCurrency == "GBP") != IalMonthlyStatement.IsSterling(holding.Fund))
                {
                    error = $"Row {position.Row} ({holding.Fund}) has an unsupported amount or currency.";
                    break;
                }
                if (position.NativeValue == 0) obsolete.Add(holding);
                else next.Add(new(holding, position));
            }

            var skipped = 0;
            if (error is null)
            {
                foreach (var position in rows.Where(p => !handled.Contains(p.Row)))
                {
                    if (position.NativeValue == 0 || IalMonthlyStatement.LowValue(position) &&
                        !IsCashDebit(position) && !archiveProof.Any(h => h.Currency == position.TradingCurrency &&
                            IalMonthlyStatement.Alias(h.Fund, position.Instrument) &&
                            position.NativeValue is decimal native && h.Native == IalMonthlyStatement.Money(native)))
                    { skipped++; continue; }
                    if (!CanValue(position))
                    {
                        error = $"New row {position.Row} ({position.Instrument}) has an unsupported amount or currency.";
                        break;
                    }
                    var fund = FundLabel(position);
                    if (fund.Length > 256 || next.Any(r => r.Map.Fund.Equals(fund, StringComparison.OrdinalIgnoreCase)))
                    {
                        error = $"Row {position.Row} has an overlong or duplicate fund label for this policy.";
                        break;
                    }
                    var template = before.FirstOrDefault();
                    var owner = liveOwners.FirstOrDefault();
                    next.Add(new(new(-position.Row, template?.CompanyCode ?? account, account, clientIds[0],
                        template?.Name ?? owner?.Name ?? clientNames?.GetValueOrDefault(clientIds[0]) ?? "", fund, null, null, template?.Description ?? "",
                        template?.Product ?? owner?.Product ?? position.Product, template?.ProductType ?? owner?.ProductType ?? "",
                        IalMonthlyStatement.Administrator, position.InstrumentAccount, position.Code), position));
                }
            }

            if (error is not null)
            {
                Hold(error + " No balances on this policy will change.");
                continue;
            }
            matched.AddRange(next);
            retired.AddRange(obsolete);
            belowThreshold += skipped;
            var added = next.Count(r => r.Map.Id < 0);
            reviewed.Add(new(account, "Reconciled", "", next.Count - added, added, obsolete.Count));

            void Hold(string detail)
            {
                held.Add(new(account, "Review", detail));
                retained.AddRange(before);
            }
        }

        return new(matched.ToArray(), retained.ToArray(), [], [], [], outOfScope + belowThreshold,
            retired.ToArray(), reviewed.Concat(held).ToArray());
    }

    private static bool HasCompleteCoverage(IalPosition[] rows)
    {
        if (rows.Select(p => (p.InstrumentAccount.ToUpperInvariant(), p.Code.ToUpperInvariant())).Distinct().Count() != rows.Length ||
            rows.Select(p => p.PreferredCurrency).Distinct().Count() != 1) return false;
        if (rows.All(p => p.Share == 0 && p.SystemValue == 0 && p.NativeValue == 0)) return true;
        return Math.Abs(rows.Sum(p => p.Share) - 100m) <= Math.Max(.1m, rows.Length * .005m);
    }

    private static bool CanValue(IalPosition p) => p.NativeValue is decimal value &&
        (value >= 0 && p.SystemValue >= 0 || IsCashDebit(p));

    private static bool IsCashDebit(IalPosition p) => p.NativeValue is < 0 && p.SystemValue < 0 &&
        p.Instrument.Equals($"CIL Treasury account ({p.TradingCurrency})", StringComparison.OrdinalIgnoreCase);

    private static string FundLabel(IalPosition p) => p.Instrument switch
    {
        "Moriah Global FoF (USD)" => "Moriah Global",
        "Stable Offshore FoF (USD)" => "Stable Offshore",
        "Equity Offshore FoF (USD)" => "Equity Offshore",
        _ => p.TradingCurrency == "GBP" && !IalMonthlyStatement.IsSterling(p.Instrument) ? p.Instrument + " (GBP)" : p.Instrument
    };
}
