using System.ComponentModel.DataAnnotations;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record FundModelPackageHistory(string FundKey, long SourceEventId, string Action, string Actor, DateTime AtUtc, string DetailJson);

internal static class FundModelTransferHistory
{
    internal static Task<List<ModelEvent>> LoadAsync(ApplicationDbContext db) =>
        db.ModelEvents.AsNoTracking().Where(e => e.FundId != null &&
            (e.Action == FundNavHistoryService.Saved || e.Action == FundValuationService.Published ||
             e.Action == FundWrapHistoryService.Saved || e.Action == FundWrapAllocationService.AllocationRecorded ||
             e.Action == FundWrapAllocationService.ScenarioSaved || e.Action == FundWrapAllocationService.CloseRecorded))
            .OrderBy(e => e.Id).ToListAsync();

    internal static string Label(string action) => action switch
    {
        FundNavHistoryService.Saved => "Unit NAV growth history",
        FundValuationService.Published => "Published valuations",
        FundWrapHistoryService.Saved => "Workbook growth history",
        FundWrapAllocationService.AllocationRecorded => "Dated wrap allocations",
        FundWrapAllocationService.ScenarioSaved => "Wrap scenarios",
        FundWrapAllocationService.CloseRecorded => "Dated wrap prices",
        _ => throw new ValidationException("Unsupported fund history record.")
    };

    internal static object Read(string action, string json) => (action switch
    {
        FundNavHistoryService.Saved => FundModelJson.Read<FundNavHistoryInput>(json),
        FundValuationService.Published => FundModelJson.Read<FundValuationService.PublishedInput>(json),
        FundWrapHistoryService.Saved => FundModelJson.Read<WrapHistoryImport>(json),
        FundWrapAllocationService.AllocationRecorded => FundModelJson.Read<WrapAllocation>(json),
        FundWrapAllocationService.ScenarioSaved => FundModelJson.Read<WrapScenario>(json),
        FundWrapAllocationService.CloseRecorded => (object)FundModelJson.Read<WrapClose>(json),
        _ => throw new ValidationException("Unsupported fund history record.")
    }) ?? throw new ValidationException("A fund history record is empty.");

    internal static IEnumerable<string> SecurityKeys(object input) => input switch
    {
        FundValuationService.PublishedInput valuation => valuation.Input.Positions.Select(p => p.Security),
        WrapHistoryImport history => history.ModelWeights.Holdings.Select(h => h.Security),
        WrapAllocation allocation => allocation.Weights.Holdings.Select(h => h.Security),
        WrapScenario scenario => scenario.Weights.Holdings.Select(h => h.Security),
        WrapClose close => close.Quotes.Select(q => q.Security),
        _ => []
    };

    internal static void Validate(ModelFund fund, object input, IReadOnlyDictionary<string, string> registered)
    {
        var sameCurrency = registered.Where(s => s.Value == fund.Currency).Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        switch (input)
        {
            case FundNavHistoryInput nav when nav.Currency == fund.Currency:
                _ = FundNavHistoryService.Calculate(nav);
                break;
            case FundValuationService.PublishedInput valuation when valuation.Currency == fund.Currency:
                // Archived funds can still transfer their previously published records.
                var review = FundValuationService.Validate(new ModelFund { Name = fund.Name, Currency = fund.Currency },
                    valuation.Input, registered);
                if (review.Blockers.Length > 0) throw new ValidationException(string.Join(" ", review.Blockers));
                break;
            case WrapHistoryImport history:
                FundWrapHistoryService.Validate(history, sameCurrency);
                break;
            case WrapAllocation allocation:
                FundWrapAllocationService.ValidateDateAndReference(allocation.EffectiveOn, allocation.Reference);
                FundWrapAllocationService.ValidateWeights(allocation.Weights, sameCurrency);
                break;
            case WrapScenario scenario when scenario.Name.Length is > 0 and <= 100:
                FundWrapAllocationService.ValidateWeights(scenario.Weights, sameCurrency);
                break;
            case WrapClose close:
                FundWrapAllocationService.ValidateClose(close, sameCurrency);
                break;
            default:
                throw new ValidationException("Invalid fund history record or mismatched currency.");
        }
    }

    internal static string Digest(string action, string detail) =>
        FundModelService.Hash(FundModelJson.Write(Read(action, detail)));

    internal static string Summary(FundModelPackageHistory[] incoming)
    {
        var latest = Read(incoming[^1].Action, incoming[^1].DetailJson);
        return latest switch
        {
            FundNavHistoryInput nav => $"{nav.Points.Length} NAV observations through {nav.Points.Max(p => p.AsOf):yyyy-MM-dd}",
            WrapHistoryImport wrap => $"{wrap.Months.Length} growth months through {wrap.Months[^1].MonthEnd:yyyy-MM}",
            _ => $"{incoming.Length} records"
        };
    }
}
