using KCAS.Admin.Data;

namespace KCAS.Admin.Tests;

public sealed class UserActionDismissalTests
{
    [Fact]
    public void ChangesInActionDueDateOrRevisionInvalidateDismissalButNameCorrectionsDoNot()
    {
        var item = new UserActionItem("task:23", "Synthetic client", "Check sanctions coverage",
            "/compliance/sanctions/1/subjects/2", new DateOnly(2026, 12, 5), "revision-1");

        Assert.Equal(item.DismissalToken, (item with { Subject = "Corrected client name" }).DismissalToken);
        Assert.NotEqual(item.DismissalToken, (item with { Key = "task:24" }).DismissalToken);
        Assert.NotEqual(item.DismissalToken, (item with { Action = "Refresh official sanctions source" }).DismissalToken);
        Assert.NotEqual(item.DismissalToken, (item with { DueDate = item.DueDate!.Value.AddDays(1) }).DismissalToken);
        Assert.NotEqual(item.DismissalToken, (item with { Revision = "revision-2" }).DismissalToken);
        Assert.Matches("^[A-F0-9]{64}$", item.DismissalToken);
    }
}
