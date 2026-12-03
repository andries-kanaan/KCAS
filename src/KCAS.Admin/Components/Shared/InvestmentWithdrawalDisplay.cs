using KCAS.Admin.Data;

namespace KCAS.Admin.Components.Shared;

internal static class InvestmentWithdrawalDisplay
{
    public static string? Label(ClientInvestmentTransaction transaction, string? currency)
    {
        var frequency = transaction.InvestmentFrequency?.Trim();
        if (IsRecurring(frequency) && transaction.AnnualIncreasePercent is > 0m)
            return $"{frequency} at {transaction.AnnualIncreasePercent:0.####}% p.a.";

        var zar = transaction.WithdrawalAmountZar is { } local && local != 0m ? $"R {local:N2}" : null;
        var foreign = transaction.WithdrawalAmountForeign is { } overseas && overseas != 0m
            ? $"{currency ?? "Foreign"} {overseas:N2}" : null;
        var amount = foreign is null ? zar : zar is null ? foreign : $"{foreign} / {zar}";
        return amount is null || string.IsNullOrEmpty(frequency) ? amount : $"{frequency}: {amount}";
    }

    public static ClientInvestmentTransaction? LatestInstruction(IEnumerable<ClientInvestmentTransaction> transactions, DateOnly asOf) =>
        transactions.Where(t => t.IsFinal && !t.IsDeleted && t.TransactionDate <= asOf &&
                IsPaymentFrequency(t.InvestmentFrequency?.Trim()) &&
                (t.AnnualIncreasePercent is > 0m || t.WithdrawalAmountZar is > 0m || t.WithdrawalAmountForeign is > 0m))
            .OrderByDescending(t => t.TransactionDate)
            .ThenByDescending(t => t.LegacyInvestmentHistoryId)
            .ThenByDescending(t => t.Id)
            .FirstOrDefault();

    private static bool IsRecurring(string? frequency) => IsPaymentFrequency(frequency) ||
        (frequency?.EndsWith(" Internal Switch", StringComparison.OrdinalIgnoreCase) == true &&
            IsPaymentFrequency(frequency[..^" Internal Switch".Length]));

    private static bool IsPaymentFrequency(string? frequency) => frequency?.ToUpperInvariant() is
        "MONTHLY" or "QUARTERLY" or "BI-ANNUAL" or "HALF YEARLY" or "HALF-YEARLY" or "ANNUALLY" or "YEARLY";
}
