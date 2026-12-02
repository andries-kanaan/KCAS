# Legacy KYC asset schedule reconciliation

In **Administration > Kanaan SQL imports**, use **Incremental reconciliation** with a full KanaanClients SQL export. **All mapped tables** includes the KYC asset schedules.

KanaanClients can rebuild a client's asset schedule from its investment balances, recreating the rows with different IDs. KCAS groups new and missing KYC rows for the same legacy client and excludes the replacement rows from bulk and individual import. New KYC rows for other clients can still be applied normally.

In **Reconcile KYC asset schedules**, expand a client to compare the previously imported and incoming rows. KCAS matches a line in place only when the administrator, policy number, product, classification and holding details establish a unique match in both directions. Multiple holdings can legitimately share one policy number. A rebuilt group that cannot be paired line by line requires evidence of a common creation batch and overlapping policies before a reviewer can approve the schedule.

Select the schedules you have reviewed, enter a separate reason for each, and choose **Approve selected schedules**. KCAS preserves the matched record IDs, adds incoming lines without a match, and moves unmatched previous lines out of the current schedule. The original rows and the actor, date, reason and decision are kept in that scan's import history. KCAS blocks approval if an affected record was edited locally, an incoming line would duplicate an unaffected record, an unmatched line has a linked recommendation, or the scan is stale. Keep any blocked group unchanged until reviewed.

This workflow only changes the selected KYC asset schedules. It does not update IAL or other administrator balances, import investment transactions, or alter compliance assessments. KCAS takes one backup for the batch, then applies each schedule in its own transaction and reports its result separately. A schedule that fails revalidation remains unchanged; others in the batch can still be approved.
