using System.ComponentModel.DataAnnotations;
using System.Text.Json;
using KCAS.Admin.Data;

namespace KCAS.Admin.Tests;

public class RetirementPlanTests
{
    [Fact]
    public void Current_balances_are_grouped_by_account_without_reusing_history_or_one_off_rates()
    {
        var today = new DateOnly(2026, 4, 1);
        var client = new Client();
        client.InvestmentAccounts.Add(new() { Id = 1, AccountNumber = "LA1", Transactions =
        {
            new() { TransactionDate = today.AddDays(-1), InvestmentFrequency = "Monthly", AnnualIncreasePercent = 4m, IsFinal = true },
            new() { TransactionDate = today, InvestmentFrequency = "Once Off", AnnualIncreasePercent = 12m, IsFinal = true }
        } });
        client.InvestmentAccounts.Add(new() { Id = 2, AccountNumber = "OLD", Transactions =
        {
            new() { TransactionDate = today.AddYears(-2), BalanceZar = 80000m }
        } });
        foreach (var value in new[] { 40000m, 15000m })
            client.FundValuations.Add(new() { InvestmentUniqueNumber = "LA1", ProductType = "Compulsory, LA", AmountZar = value, ValuationDate = today });
        var balance = Assert.Single(RetirementPlanService.Balances(client, today));
        Assert.Equal(55000m, balance.Value);
        Assert.Equal("annuity", balance.Kind);
        Assert.Equal(0.04m, RetirementPlanService.AnnuityRate([balance], today));
        Assert.Null(RetirementPlanService.AnnuityRate([balance, balance with { Rate = null }], today));
        Assert.Null(RetirementPlanService.AnnuityRate([balance], today.AddDays(-2)));
    }

    [Fact]
    public void Only_unambiguous_matched_accounts_are_preselected()
    {
        var today = new DateOnly(2026, 4, 1);
        var client = new Client();
        client.InvestmentAccounts.Add(new() { Id = 1, AccountNumber = "INV1" });
        client.FundValuations.Add(new() { InvestmentUniqueNumber = "INV1", ProductName = "Stable Offshore",
            ProductType = "Offshore", AmountZar = 900m, ValuationDate = today });
        Assert.Equal("voluntary", Assert.Single(RetirementPlanService.Balances(client, today)).Kind);
        client.FundValuations.Add(new() { InvestmentUniqueNumber = "INV1", ProductName = "Unknown",
            ProductType = "Offshore", AmountZar = 200m, ValuationDate = today });
        var mixed = Assert.Single(RetirementPlanService.Balances(client, today));
        Assert.True(mixed.Check);
        Assert.Empty(mixed.Kind);
    }

    [Fact]
    public void Protected_workspace_contains_the_engine_languages_and_reports()
    {
        var html = RetirementWorkspace.Build();
        Assert.Contains("data-act=\"print\"", html);
        Assert.Contains("printT6", html);
        Assert.Contains("data-lang=\"af\"", html);
        Assert.Contains("kcas-retirement", html);
        Assert.Contains("data:image/jpeg;base64,", html);
        Assert.DoesNotContain("<script src=", html);
        Assert.DoesNotContain("<script>", html);
        var client = RetirementWorkspace.BuildClient();
        Assert.Contains("id=\"lockedPlan\">__PLAN_CIPHERTEXT__", client);
        Assert.Contains("script-src 'sha256-", client);
        Assert.Contains("access:'client'", client);
        Assert.DoesNotContain("kcas-retirement", client);
        Assert.DoesNotContain("data-act=\"outcome\"", client);
        Assert.DoesNotContain("data-act=\"excel\"", client);
    }

    private static RetirementPlan Example(string language = "en", object? result = null)
    {
        var snapshot = JsonSerializer.SerializeToElement(new
        {
            lang = language,
            @case = new { client = new { name = "Synthetic" }, spouse = new { }, funds = Array.Empty<object>(),
                voluntary = new { }, income = new { }, assumptions = new { }, reserveRule = new { },
                premium = new { }, existingLA = new { }, settings = new { } },
            result
        });
        return new(Guid.NewGuid(), RetirementWorkspace.Version, "Plan", new DateOnly(2026, 12, 1), null, snapshot);
    }

    [Fact]
    public void Draft_and_calculated_snapshots_survive_history_serialisation()
    {
        var draft = Example();
        var plan = Example("af", new { value = 851034m });
        foreach (var item in new[] { draft, plan })
        {
            var saved = JsonSerializer.Deserialize<RetirementPlan>(JsonSerializer.Serialize(item))!;
            RetirementPlanService.Validate(saved);
            Assert.Equal(item.AsOf, saved.AsOf);
            Assert.Equal(item.Key, saved.Key);
            Assert.Equal(item == plan, saved.Calculated);
        }
    }

    [Fact]
    public void Rejects_incompatible_or_invalid_saved_plans()
    {
        var plan = Example();
        Assert.Throws<ValidationException>(() => RetirementPlanService.Validate(plan with { Engine = "old" }));
        Assert.Throws<ValidationException>(() => RetirementPlanService.Validate(Example("bad")));
        Assert.Throws<ValidationException>(() => RetirementPlanService.Validate(plan with { Name = " " }));
        Assert.Throws<ValidationException>(() => RetirementPlanService.Validate(Example(result: new { __proto__ = new { } })));
        Assert.Throws<ValidationException>(() => RetirementPlanService.Validate(Example(result: new string('a', RetirementPlanService.Limit))));
    }
}
