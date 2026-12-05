using System.Text.Json;
using KCAS.Admin.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace KCAS.Admin.Tests;

[Collection(KcasTestCollection.Name)]
public sealed class ClientReviewTransferServiceTests(KcasWebApplicationFactory factory)
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Partial_review_import_preserves_draft_assessment_status_and_acceptance_gate(bool sourceRequiresAcceptance, bool liveRequiresAcceptance)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ClientReviewTransferService>();
        var compliance = scope.ServiceProvider.GetRequiredService<ComplianceService>();
        var methodologyId = await db.RiskMethodologyVersions
            .Where(item => item.Status == ComplianceStatuses.Draft ||
                item.Status == ComplianceStatuses.Review ||
                item.Status == ComplianceStatuses.Approved ||
                item.Status == ComplianceStatuses.Active)
            .OrderByDescending(item => item.Id)
            .Select(item => item.Id)
            .FirstOrDefaultAsync();
        if (methodologyId == 0)
        {
            methodologyId = await compliance.CreateKanaanStarterMethodologyAsync(
                "reviewer@example.test", "Prepare draft transfer test methodology.");
        }
        var client = new Client
        {
            LegacyClientId = await NextLegacyClientIdAsync(db),
            KanaanId = $"DRAFT-{Guid.NewGuid():N}"[..24],
            DisplayName = "Draft transfer client",
            SurnameOrEntityName = "Draft transfer client",
            RequiresClientAcceptance = sourceRequiresAcceptance,
            ClientCategory = ClientCategories.NaturalPerson,
            LifecycleStatus = ClientLifecycleStatuses.Historical,
            LifecycleReason = "Historical client review in progress.",
            LifecycleReviewedAtUtc = DateTime.UtcNow,
            LifecycleReviewedBy = "reviewer@example.test",
            UpdatedAtUtc = DateTime.UtcNow
        };
        var draft = new ClientRiskAssessment
        {
            Client = client,
            RiskMethodologyVersionId = methodologyId,
            Status = ClientRiskAssessmentStatuses.Draft,
            EffectiveDate = DateOnly.FromDateTime(DateTime.Today),
            PreparedBy = "reviewer@example.test",
            Narrative = "Draft pending documentary evidence."
        };
        client.RiskAssessments.Add(draft);
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        const string passphrase = "draft-transfer-test";
        var export = await service.ExportAsync(client.Id, passphrase,
            "reviewer@example.test", "Transfer draft work.", includePartial: true);
        var encrypted = await File.ReadAllBytesAsync(export.StoragePath);
        db.ClientRiskAssessments.Remove(draft);
        client.RequiresClientAcceptance = liveRequiresAcceptance;
        client.LifecycleStatus = ClientLifecycleStatuses.Unreviewed;
        client.LifecycleReason = null;
        client.LifecycleReviewedAtUtc = null;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var preview = await service.PreviewAsync(encrypted, passphrase);
        Assert.True(preview.CanApply, string.Join("; ", preview.Conflicts));
        Assert.Equal(ClientRiskAssessmentStatuses.Draft, preview.Package.Assessment?.Status);
        Assert.Equal(sourceRequiresAcceptance, preview.Package.Client.RequiresClientAcceptance);
        var imported = await service.ApplyAsync(encrypted, passphrase,
            "reviewer@example.test", "Apply draft work.");
        Assert.NotNull(imported.AssessmentId);
        var liveAssessment = await db.ClientRiskAssessments.AsNoTracking()
            .SingleAsync(item => item.ClientId == client.Id);
        Assert.Equal(ClientRiskAssessmentStatuses.Draft, liveAssessment.Status);
        Assert.Null(liveAssessment.FinalisedAtUtc);
        Assert.Equal(sourceRequiresAcceptance || liveRequiresAcceptance,
            (await db.Clients.AsNoTracking().SingleAsync(x => x.Id == client.Id)).RequiresClientAcceptance);
        Assert.False(await db.ClientAcceptanceDecisions.AnyAsync(x => x.ClientId == client.Id));
    }

    [Fact]
    public async Task Partial_review_transfers_recorded_lifecycle_without_creating_an_assessment()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ClientReviewTransferService>();
        var familyService = scope.ServiceProvider.GetRequiredService<ClientReviewFamilyTransferService>();
        var investmentService = scope.ServiceProvider.GetRequiredService<InvestmentReconciliationService>();
        var legacyId = await NextLegacyClientIdAsync(db);
        var familyId = $"PARTIAL-{Guid.NewGuid():N}"[..24];
        var sourceFolder = $@"C:\Download\_kanaan\ClientsKanaan\MISSING-{Guid.NewGuid():N}";
        var reviewedAtUtc = DateTime.UtcNow;
        var clients = new[]
        {
            new Client
            {
                LegacyClientId = legacyId,
                KanaanId = familyId,
                DisplayName = "Partial historical client",
                SurnameOrEntityName = "Partial test",
                ClientFolder = sourceFolder,
                ClientCategory = ClientCategories.NaturalPerson,
                LifecycleStatus = ClientLifecycleStatuses.Historical,
                LifecycleReason = "Recorded historical relationship.",
                LifecycleReviewedAtUtc = reviewedAtUtc,
                LifecycleReviewedBy = "reviewer@example.test",
                UpdatedAtUtc = DateTime.UtcNow
            },
            new Client
            {
                LegacyClientId = legacyId + 1,
                KanaanId = familyId,
                DisplayName = "Partial current client",
                SurnameOrEntityName = "Partial test",
                ClientFolder = sourceFolder,
                ClientCategory = ClientCategories.NaturalPerson,
                LifecycleStatus = ClientLifecycleStatuses.Current,
                LifecycleReason = "Recorded current relationship.",
                LifecycleReviewedAtUtc = reviewedAtUtc,
                LifecycleReviewedBy = "reviewer@example.test",
                UpdatedAtUtc = DateTime.UtcNow
            }
        };
        var account = new ClientInvestmentAccount
        {
            Client = clients[0],
            LegacyInvestmentAccountId = legacyId + 10000,
            LegacyClientId = legacyId,
            AccountNumber = $"PARTIAL-{legacyId}",
            Administrator = "Test provider",
            InvestmentDate = new DateOnly(2018, 1, 1)
        };
        account.Transactions.Add(new ClientInvestmentTransaction
        {
            InvestmentAccount = account,
            TransactionDate = new DateOnly(2020, 5, 1),
            Description = "Full withdrawal",
            WithdrawalAmountZar = 10_000m
        });
        clients[0].InvestmentAccounts.Add(account);
        db.Clients.AddRange(clients);
        await db.SaveChangesAsync();
        await investmentService.ReviewAccountAsync(clients[0].Id, account.Id,
            new ClientInvestmentReconciliationReviewRequest
            {
                Outcome = ClientInvestmentReconciliationOutcomes.HistoricalSurrendered,
                SurrenderDate = new DateOnly(2020, 5, 1),
                EvidenceReference = "Recorded provider withdrawal transaction.",
                Reason = "The account was fully withdrawn."
            }, "reviewer@example.test");

        const string passphrase = "partial-transfer-test";
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ExportAsync(
            clients[0].Id, passphrase, "reviewer@example.test", "Without partial opt-in."));
        var options = await service.LoadClientOptionsAsync(includePartial: true);
        Assert.Contains(options, item => item.Id == clients[0].Id);
        Assert.Contains(options, item => item.Id == clients[1].Id);
        var family = await familyService.LoadFamilyAsync(clients[0].Id);
        Assert.NotNull(family);
        Assert.All(family.Members.Where(item => item.ClientId == clients[0].Id ||
            item.ClientId == clients[1].Id), item => Assert.True(item.HasPartialWork));
        var groups = await service.LoadBatchCandidatesAsync(
            DateOnly.FromDateTime(reviewedAtUtc), includePartial: true);
        Assert.True(groups.Any(item => item.KanaanId == familyId),
            $"Partial family was absent. Groups: {string.Join(", ", groups.Select(item => item.KanaanId ?? item.Label))}");
        var partialGroup = Assert.Single(groups, item => item.KanaanId == familyId);
        Assert.True(partialGroup.CanExportFamilyBundle);
        Assert.All(partialGroup.Members, item => Assert.Equal("Partial", item.AssessmentStatus));
        var bundle = await familyService.ExportAsync(clients[0].Id, passphrase,
            "reviewer@example.test", "Transfer partial family progress.", includePartial: true);
        Assert.Equal(2, bundle.MemberCount);
        var exported = await service.ExportAsync(clients[0].Id, passphrase,
            "reviewer@example.test", "Transfer partial progress.", includePartial: true);
        var encrypted = await File.ReadAllBytesAsync(exported.StoragePath);

        // Model live as a separate environment with no assessment or local review work.
        foreach (var client in clients)
        {
            client.LifecycleStatus = ClientLifecycleStatuses.Unreviewed;
            client.LifecycleReason = null;
            client.LifecycleReviewedAtUtc = null;
            client.LifecycleReviewedBy = null;
            client.ClientFolder = $@"Z:\Kanaan Trust\Clients\Clients\MISSING-{legacyId}";
        }
        db.ClientInvestmentReconciliationReviews.RemoveRange(await db.ClientInvestmentReconciliationReviews
            .Where(item => item.ClientId == clients[0].Id).ToListAsync());
        account.SurrenderDate = null;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var preview = await service.PreviewAsync(encrypted, passphrase);
        Assert.True(preview.CanApply, string.Join("; ", preview.Conflicts));
        Assert.Null(preview.Package.Assessment);
        Assert.Contains(preview.Warnings, item => item.Contains("Partial review", StringComparison.OrdinalIgnoreCase));
        var imported = await service.ApplyAsync(encrypted, passphrase,
            "reviewer@example.test", "Apply partial progress.");
        Assert.Null(imported.AssessmentId);
        var liveClient = await db.Clients.AsNoTracking().SingleAsync(item => item.Id == clients[0].Id);
        Assert.Equal(ClientLifecycleStatuses.Historical, liveClient.LifecycleStatus);
        Assert.False(await db.ClientRiskAssessments.AnyAsync(item => item.ClientId == clients[0].Id));
        var liveReview = await db.ClientInvestmentReconciliationReviews.AsNoTracking()
            .SingleAsync(item => item.ClientId == clients[0].Id);
        Assert.Equal(ClientInvestmentReconciliationOutcomes.HistoricalSurrendered, liveReview.Outcome);
        Assert.Equal(new DateOnly(2020, 5, 1), liveReview.AppliedSurrenderDate);

        var familyBytes = await File.ReadAllBytesAsync(bundle.StoragePath);
        var familyPreview = await familyService.PreviewAsync(familyBytes, passphrase);
        Assert.Equal(2, familyPreview.Members.Count);
        Assert.All(familyPreview.Members, item => Assert.True(item.CanApply));
        var familyImport = await familyService.ApplyAsync(familyBytes, passphrase,
            "reviewer@example.test", "Apply remaining partial family member.");
        Assert.Equal(2, familyImport.Members.Count(item => item.Status == "Applied"));
        Assert.False(await db.ClientRiskAssessments.AnyAsync(item => item.ClientId == clients[1].Id));
    }

    [Fact]
    public async Task Completed_review_exports_previews_applies_once_and_rejects_duplicate_import()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ClientReviewTransferService>();
        var readinessService = scope.ServiceProvider.GetRequiredService<ClientEvidenceReadinessService>();
        var compliance = scope.ServiceProvider.GetRequiredService<ComplianceService>();
        await readinessService.LoadDashboardAsync();
        var methodology = await db.RiskMethodologyVersions
            .Include(item => item.Factors).ThenInclude(item => item.Options)
            .Where(item =>
                item.Status == ComplianceStatuses.Review ||
                item.Status == ComplianceStatuses.Approved ||
                item.Status == ComplianceStatuses.Active)
            .OrderByDescending(item => item.Id)
            .FirstOrDefaultAsync();
        if (methodology is null)
        {
            var methodologyId = await compliance.CreateKanaanStarterMethodologyAsync(
                "reviewer@example.test",
                "Create transfer test methodology.");
            await compliance.SubmitMethodologyAsync(
                methodologyId,
                "reviewer@example.test",
                "Make transfer test methodology available.");
            methodology = await db.RiskMethodologyVersions
                .Include(item => item.Factors).ThenInclude(item => item.Options)
                .SingleAsync(item => item.Id == methodologyId);
        }
        var today = DateOnly.FromDateTime(DateTime.Today);
        var liveRoot = Path.Combine(Path.GetTempPath(), $"kcas-transfer-{Guid.NewGuid():N}");
        var liveClientFolder = Path.Combine(liveRoot, "TRANSFER PILOT");
        var applicableRequirements = await db.ClientEvidenceRequirements
            .Where(item => item.Status == ClientEvidenceRequirementStatuses.Active &&
                (item.ClientCategory == "All" || item.ClientCategory == ClientCategories.NaturalPerson))
            .ToListAsync();
        var client = new Client
        {
            LegacyClientId = await NextLegacyClientIdAsync(db),
            KanaanId = "TRANSFER-99123",
            DisplayName = "Transfer Pilot",
            SurnameOrEntityName = "Transfer / Pilot: Unsafe?",
            ClientFolder = @"C:\Download\_kanaan\ClientsKanaan\TRANSFER PILOT",
            ClientCategory = ClientCategories.NaturalPerson,
            LifecycleStatus = ClientLifecycleStatuses.Current,
            LifecycleReason = "Current relationship confirmed for transfer test.",
            LifecycleReviewedAtUtc = DateTime.UtcNow,
            LifecycleReviewedBy = "reviewer@example.test",
            IsActive = true
        };
        var evidence = new ClientEvidenceItem
        {
            Client = client,
            ClientEvidenceRequirementId = applicableRequirements.Single(item => item.EvidenceType == "Identity").Id,
            EvidenceType = "Identity",
            Title = "Verified identity",
            FileName = "identity.pdf",
            FileSha256 = new string('a', 64),
            VerifiedDate = today,
            Reviewer = "reviewer@example.test",
            Status = ClientEvidenceStatuses.Verified,
            OwnershipStatus = ClientEvidenceOwnershipStatuses.Confirmed,
            SelectionStatus = ClientEvidenceSelectionStatuses.Current
        };
        client.EvidenceItems.Add(evidence);
        var sharedDocumentRequirement = applicableRequirements.First(item => item.EvidenceType != "Identity");
        var sharedDocumentEvidence = new ClientEvidenceItem
        {
            Client = client,
            ClientEvidenceRequirementId = sharedDocumentRequirement.Id,
            EvidenceType = sharedDocumentRequirement.EvidenceType,
            Title = $"Verified {sharedDocumentRequirement.Title}",
            FileName = "identity.pdf",
            FileSha256 = evidence.FileSha256,
            VerifiedDate = today,
            Reviewer = "reviewer@example.test",
            Status = ClientEvidenceStatuses.Verified,
            OwnershipStatus = ClientEvidenceOwnershipStatuses.Confirmed,
            SelectionStatus = ClientEvidenceSelectionStatuses.Current
        };
        client.EvidenceItems.Add(sharedDocumentEvidence);
        foreach (var requirement in applicableRequirements.Where(item =>
                     item.EvidenceType != "Identity" && item.Id != sharedDocumentRequirement.Id))
        {
            client.EvidenceExceptions.Add(new ClientEvidenceException
            {
                Requirement = requirement,
                Reason = $"Transfer test exception for {requirement.EvidenceType}.",
                ApprovedBy = "reviewer@example.test",
                ReviewDate = today.AddYears(3)
            });
        }
        var assessment = new ClientRiskAssessment
        {
            Client = client,
            MethodologyVersion = methodology,
            Status = ClientRiskAssessmentStatuses.Finalised,
            CalculatedScore = methodology.Factors.Sum(factor => factor.Options.First().Score),
            CalculatedRating = "Standard",
            FinalRating = "Standard",
            StandardControlsApplied = true,
            Narrative = "Completed transfer test assessment.",
            EffectiveDate = today,
            NextReviewDate = today.AddYears(3),
            PreparedBy = "reviewer@example.test",
            FinalisedBy = "reviewer@example.test",
            FinalisedAtUtc = DateTime.UtcNow,
            Responses = methodology.Factors.Select(factor =>
            {
                var option = factor.Options.OrderBy(item => item.SortOrder).First();
                return new ClientRiskAssessmentResponse
                {
                    FactorDefinition = factor,
                    SelectedOption = option,
                    EvidenceItem = evidence,
                    Score = option.Score,
                    WeightedScore = option.Score * factor.Weight,
                    Explanation = $"Confirmed {factor.Name}.",
                    ConfirmedAtUtc = DateTime.UtcNow,
                    ConfirmedBy = "reviewer@example.test"
                };
            }).ToList()
        };
        client.RiskAssessments.Add(assessment);
        db.Clients.Add(client);
        db.ClientEvidenceScanRoots.Add(new ClientEvidenceScanRoot
        {
            RootPath = liveRoot,
            IsActive = true,
            UpdatedBy = "reviewer@example.test"
        });
        await db.SaveChangesAsync();

        const string passphrase = "transfer-test-passphrase";
        var export = await service.ExportAsync(
            client.Id, passphrase, "reviewer@example.test", "Prepare live transfer test.");
        Assert.Matches(
            @"^KCAS-review-KTRANSFER-99123-C\d+-Transfer-Pilot-Unsafe-\d{8}-[a-f0-9]{12}\.kcas-review$",
            export.FileName);
        var encrypted = await File.ReadAllBytesAsync(export.StoragePath);

        // Simulate the separate live environment before validating methodology compatibility.
        db.ClientRiskAssessments.Remove(assessment);
        await db.SaveChangesAsync();

        var originalMethodologyLabel = methodology.VersionLabel;
        var originalMethodologyStatus = methodology.Status;
        methodology.VersionLabel = "Working draft live label";
        methodology.Status = ComplianceStatuses.Draft;
        var changedOption = assessment.Responses.First().SelectedOption!;
        var originalOptionScore = changedOption.Score;
        changedOption.Score++;
        await db.SaveChangesAsync();

        var incompatibleMethodologyPreview = await service.PreviewAsync(encrypted, passphrase);
        Assert.False(incompatibleMethodologyPreview.CanApply);
        Assert.Contains(incompatibleMethodologyPreview.Conflicts, conflict =>
            conflict.Contains("not compatible", StringComparison.OrdinalIgnoreCase) &&
            conflict.Contains("score differs", StringComparison.OrdinalIgnoreCase));

        changedOption.Score = originalOptionScore;
        await db.SaveChangesAsync();

        db.ClientEvidenceItems.RemoveRange(evidence, sharedDocumentEvidence);
        db.ClientEvidenceExceptions.RemoveRange(client.EvidenceExceptions);
        client.LifecycleStatus = ClientLifecycleStatuses.Unreviewed;
        client.LifecycleReason = null;
        client.LifecycleReviewedAtUtc = null;
        client.LifecycleReviewedBy = null;
        client.ClientFolder = @"Z:\Userdata\Kanaan Trust\Clients\OLD TRANSFER PILOT";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var missingFolderPreview = await service.PreviewAsync(encrypted, passphrase);
        Assert.False(missingFolderPreview.CanApply);
        Assert.Contains(missingFolderPreview.Conflicts, conflict =>
            conflict.Contains("does not exist", StringComparison.OrdinalIgnoreCase));

        var mappedLiveClientFolder = Assert.IsType<string>(missingFolderPreview.TargetClientFolder);
        Directory.CreateDirectory(mappedLiveClientFolder);
        var preview = await service.PreviewAsync(encrypted, passphrase);
        Assert.True(preview.CanApply);
        Assert.Equal(client.Id, preview.TargetClientId);
        Assert.Equal(2, preview.NewEvidenceCount);
        Assert.Equal(mappedLiveClientFolder, preview.TargetClientFolder);
        Assert.Contains(preview.Warnings, warning =>
            warning.Contains("Client folder will map", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(preview.Warnings, warning =>
            warning.Contains("Methodology matched by compatible structure", StringComparison.OrdinalIgnoreCase) &&
            warning.Contains("Working draft live label", StringComparison.OrdinalIgnoreCase));

        var imported = await service.ApplyAsync(
            encrypted,
            passphrase,
            "live-importer@example.test",
            "Approved after matching the client and methodology.");
        Assert.Equal(client.Id, imported.ClientId);

        var importedMethodology = await db.RiskMethodologyVersions.SingleAsync(item => item.Id == methodology.Id);
        importedMethodology.VersionLabel = originalMethodologyLabel;
        importedMethodology.Status = originalMethodologyStatus;
        await db.SaveChangesAsync();

        var restoredClient = await db.Clients.AsNoTracking().SingleAsync(item => item.Id == client.Id);
        Assert.Equal(ClientLifecycleStatuses.Current, restoredClient.LifecycleStatus);
        Assert.Equal(mappedLiveClientFolder, restoredClient.ClientFolder);
        Assert.Equal(2, await db.ClientEvidenceItems.AsNoTracking()
            .CountAsync(item => item.ClientId == client.Id));
        var expectedEvidencePath = ClientEvidenceFileResolver.PreferredServerPath(
            null, null, "identity.pdf", mappedLiveClientFolder, liveRoot);
        Assert.All(await db.ClientEvidenceItems.AsNoTracking()
            .Where(item => item.ClientId == client.Id)
            .Select(item => item.SourcePath)
            .ToListAsync(), sourcePath => Assert.Equal(expectedEvidencePath, sourcePath));
        Assert.Equal(applicableRequirements.Count - 2, await db.ClientEvidenceExceptions.AsNoTracking()
            .CountAsync(item => item.ClientId == client.Id));
        Assert.Single(await db.ClientRiskAssessments.AsNoTracking()
            .Where(item => item.ClientId == client.Id).ToListAsync());
        Assert.Contains(await db.ComplianceAuditEvents.AsNoTracking().ToListAsync(), item =>
            item.Action == "ClientReviewPackageApplied" &&
            item.UserName == "live-importer@example.test");

        var priorIncomingRecord = await db.ClientReviewTransferRecords.SingleAsync(item =>
            item.Direction == ClientReviewTransferDirections.Incoming &&
            item.PackageId == imported.PackageId);
        var legacySummary = System.Text.Json.JsonSerializer.Deserialize<ClientReviewTransferPackageSummary>(
            priorIncomingRecord.SummaryJson,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
        legacySummary.ImportedAssessmentId = null;
        legacySummary.SupersededAssessmentId = null;
        legacySummary.AssessmentFingerprint = null;
        priorIncomingRecord.SummaryJson = System.Text.Json.JsonSerializer.Serialize(
            legacySummary,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        await db.SaveChangesAsync();

        var newerExport = await service.ExportAsync(
            client.Id, passphrase, "reviewer@example.test", "Export a more complete reviewed package.");
        var newerEncrypted = await File.ReadAllBytesAsync(newerExport.StoragePath);
        var reconciliationPreview = await service.PreviewAsync(newerEncrypted, passphrase);
        Assert.True(reconciliationPreview.CanApply, string.Join(" | ", reconciliationPreview.Conflicts));
        Assert.Equal(imported.AssessmentId, reconciliationPreview.SupersededAssessmentId);
        Assert.Contains(reconciliationPreview.Warnings, warning =>
            warning.Contains("superseded", StringComparison.OrdinalIgnoreCase));

        var reconciled = await service.ApplyAsync(
            newerEncrypted,
            passphrase,
            "live-importer@example.test",
            "Reconcile a newer completed review package.");
        var assessments = await db.ClientRiskAssessments.AsNoTracking()
            .Where(item => item.ClientId == client.Id)
            .OrderBy(item => item.Id)
            .ToListAsync();
        Assert.Equal(2, assessments.Count);
        Assert.Equal(ClientRiskAssessmentStatuses.Superseded, assessments[0].Status);
        Assert.Equal(assessments[0].Id, assessments[1].PreviousAssessmentId);
        Assert.Equal(reconciled.AssessmentId, assessments[1].Id);

        var liveEditedAssessment = await db.ClientRiskAssessments.SingleAsync(item =>
            item.Id == reconciled.AssessmentId);
        liveEditedAssessment.Narrative = "Edited independently on live after the import.";
        liveEditedAssessment.UpdatedAtUtc = DateTime.UtcNow.AddMinutes(1);
        await db.SaveChangesAsync();
        var postEditExport = await service.ExportAsync(
            client.Id, passphrase, "reviewer@example.test", "Attempt transfer after a live edit.");
        var postEditPreview = await service.PreviewAsync(
            await File.ReadAllBytesAsync(postEditExport.StoragePath), passphrase);
        Assert.False(postEditPreview.CanApply);
        Assert.Contains(postEditPreview.Conflicts, conflict =>
            conflict.Contains("changed on live", StringComparison.OrdinalIgnoreCase));

        var duplicatePreview = await service.PreviewAsync(encrypted, passphrase);
        Assert.True(duplicatePreview.AlreadyApplied);
        Assert.False(duplicatePreview.CanApply);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ApplyAsync(
            encrypted,
            passphrase,
            "live-importer@example.test",
            "Attempt duplicate."));
    }

    [Fact]
    public async Task Export_normalises_stale_client_folder_from_confirmed_evidence_paths()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ClientReviewTransferService>();
        var readinessService = scope.ServiceProvider.GetRequiredService<ClientEvidenceReadinessService>();
        await readinessService.LoadDashboardAsync();
        var methodology = await db.RiskMethodologyVersions
            .Include(item => item.Factors).ThenInclude(item => item.Options)
            .Where(item =>
                item.Status == ComplianceStatuses.Review ||
                item.Status == ComplianceStatuses.Approved ||
                item.Status == ComplianceStatuses.Active)
            .OrderByDescending(item => item.Id)
            .FirstAsync();
        var identityRequirement = await db.ClientEvidenceRequirements
            .FirstAsync(item => item.Status == ClientEvidenceRequirementStatuses.Active &&
                item.EvidenceType == "Identity");
        var today = DateOnly.FromDateTime(DateTime.Today);
        var client = new Client
        {
            LegacyClientId = await NextLegacyClientIdAsync(db),
            KanaanId = "TRANSFER-FOLDER-99124",
            DisplayName = "Wilna Folder Transfer",
            SurnameOrEntityName = "Enslin",
            ClientFolder = @"Z:\Kanaan Trust\Clients\Clients\Enslin W",
            ClientCategory = ClientCategories.NaturalPerson,
            LifecycleStatus = ClientLifecycleStatuses.Current,
            LifecycleReason = "Current relationship confirmed for transfer folder test.",
            LifecycleReviewedAtUtc = DateTime.UtcNow,
            LifecycleReviewedBy = "reviewer@example.test",
            IsActive = true
        };
        var evidence = new ClientEvidenceItem
        {
            Client = client,
            ClientEvidenceRequirementId = identityRequirement.Id,
            EvidenceType = "Identity",
            Title = "Wilna identity evidence",
            FileName = "identity.pdf",
            SourcePath = @"C:\Download\_kanaan\ClientsKanaan\ENSLIN W\Storage Data\FICA\identity.pdf",
            RelativePath = @"Storage Data\FICA\identity.pdf",
            FileSha256 = new string('b', 64),
            VerifiedDate = today,
            Reviewer = "reviewer@example.test",
            Status = ClientEvidenceStatuses.Verified,
            OwnershipStatus = ClientEvidenceOwnershipStatuses.Confirmed,
            SelectionStatus = ClientEvidenceSelectionStatuses.Current
        };
        client.EvidenceItems.Add(evidence);
        client.RiskAssessments.Add(new ClientRiskAssessment
        {
            MethodologyVersion = methodology,
            Status = ClientRiskAssessmentStatuses.Finalised,
            CalculatedScore = 0,
            CalculatedRating = "Standard",
            FinalRating = "Standard",
            StandardControlsApplied = true,
            Narrative = "Completed transfer folder test assessment.",
            EffectiveDate = today,
            NextReviewDate = today.AddYears(3),
            PreparedBy = "reviewer@example.test",
            FinalisedBy = "reviewer@example.test",
            FinalisedAtUtc = DateTime.UtcNow
        });
        db.ClientEvidenceScanRoots.Add(new ClientEvidenceScanRoot
        {
            RootPath = @"C:\Download\_kanaan\ClientsKanaan",
            IsActive = true,
            UpdatedBy = "reviewer@example.test"
        });
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        var export = await service.ExportAsync(
            client.Id,
            "folder-transfer-passphrase",
            "reviewer@example.test",
            "Prepare package after confirmed evidence folder review.");

        Assert.NotNull(export.PackageId);
        db.ChangeTracker.Clear();
        var reloaded = await db.Clients.AsNoTracking().SingleAsync(item => item.Id == client.Id);
        Assert.Equal(@"C:\Download\_kanaan\ClientsKanaan\ENSLIN W", reloaded.ClientFolder);
        Assert.True(await db.ComplianceAuditEvents.AsNoTracking().AnyAsync(item =>
            item.EntityType == nameof(Client) &&
            item.EntityId == client.Id &&
            item.Action == "ClientFolderNormalisedForReviewExport"));
    }

    [Fact]
    public async Task Preview_allows_current_valuation_account_to_be_created_when_live_account_row_is_missing()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ClientReviewTransferService>();
        var readinessService = scope.ServiceProvider.GetRequiredService<ClientEvidenceReadinessService>();
        var compliance = scope.ServiceProvider.GetRequiredService<ComplianceService>();
        var investmentService = new InvestmentReconciliationService(db);
        await readinessService.LoadDashboardAsync();
        var methodology = await db.RiskMethodologyVersions
            .Include(item => item.Factors).ThenInclude(item => item.Options)
            .Where(item =>
                item.Status == ComplianceStatuses.Review ||
                item.Status == ComplianceStatuses.Approved ||
                item.Status == ComplianceStatuses.Active)
            .OrderByDescending(item => item.Id)
            .FirstOrDefaultAsync();
        if (methodology is null)
        {
            var methodologyId = await compliance.CreateKanaanStarterMethodologyAsync(
                "reviewer@example.test", "Create transfer test methodology.");
            await compliance.SubmitMethodologyAsync(
                methodologyId, "reviewer@example.test", "Make transfer test methodology available.");
            methodology = await db.RiskMethodologyVersions
                .Include(item => item.Factors).ThenInclude(item => item.Options)
                .SingleAsync(item => item.Id == methodologyId);
        }
        var identityRequirement = await db.ClientEvidenceRequirements
            .FirstAsync(item => item.Status == ClientEvidenceRequirementStatuses.Active &&
                item.EvidenceType == "Identity");
        var today = DateOnly.FromDateTime(DateTime.Today);
        var client = new Client
        {
            LegacyClientId = await NextLegacyClientIdAsync(db),
            KanaanId = "TRANSFER-MISSING-ACCOUNT",
            DisplayName = "Missing Current Account Transfer",
            SurnameOrEntityName = "Missing Current Account Transfer",
            ClientCategory = ClientCategories.NaturalPerson,
            LifecycleStatus = ClientLifecycleStatuses.Current,
            LifecycleReason = "Current relationship confirmed for transfer missing-account test.",
            LifecycleReviewedAtUtc = DateTime.UtcNow,
            LifecycleReviewedBy = "reviewer@example.test",
            IsActive = true
        };
        var evidence = new ClientEvidenceItem
        {
            Client = client,
            ClientEvidenceRequirementId = identityRequirement.Id,
            EvidenceType = "Identity",
            Title = "Verified identity evidence",
            FileName = "identity.pdf",
            FileSha256 = new string('c', 64),
            VerifiedDate = today,
            Reviewer = "reviewer@example.test",
            Status = ClientEvidenceStatuses.Verified,
            OwnershipStatus = ClientEvidenceOwnershipStatuses.Confirmed,
            SelectionStatus = ClientEvidenceSelectionStatuses.Current
        };
        var account = new ClientInvestmentAccount
        {
            Client = client,
            AccountNumber = "RRA5057319",
            Administrator = "AIMS, ABSA",
            FundName = "Compulsory SA",
            ProductName = "Retirement Annuity",
            InvestmentDate = today.AddYears(-5)
        };
        client.EvidenceItems.Add(evidence);
        client.InvestmentAccounts.Add(account);
        var applicableRequirements = await db.ClientEvidenceRequirements
            .Where(item => item.Status == ClientEvidenceRequirementStatuses.Active &&
                (item.ClientCategory == "All" || item.ClientCategory == ClientCategories.NaturalPerson))
            .ToListAsync();
        foreach (var requirement in applicableRequirements.Where(item => item.Id != identityRequirement.Id))
        {
            client.EvidenceExceptions.Add(new ClientEvidenceException
            {
                Requirement = requirement,
                Reason = $"Missing current account transfer test exception for {requirement.EvidenceType}.",
                ApprovedBy = "reviewer@example.test",
                ReviewDate = today.AddYears(3)
            });
        }
        client.FundValuations.Add(new ClientFundValuation
        {
            LegacyFundId = Math.Min(await db.ClientFundValuations.MinAsync(x => (int?)x.LegacyFundId) ?? 0, 0) - 10,
            InvestmentUniqueNumber = "RRA5057319",
            Administrator = "AIMS, ABSA",
            FundName = "Compulsory SA",
            AmountZar = 8_916.93m,
            ValuationDate = today
        });
        var assessment = new ClientRiskAssessment
        {
            Client = client,
            MethodologyVersion = methodology,
            Status = ClientRiskAssessmentStatuses.Finalised,
            CalculatedScore = 0,
            CalculatedRating = "Standard",
            FinalRating = "Standard",
            StandardControlsApplied = true,
            Narrative = "Completed transfer missing-account test assessment.",
            EffectiveDate = today,
            NextReviewDate = today.AddYears(3),
            PreparedBy = "reviewer@example.test",
            FinalisedBy = "reviewer@example.test",
            FinalisedAtUtc = DateTime.UtcNow
        };
        client.RiskAssessments.Add(assessment);
        db.Clients.Add(client);
        await db.SaveChangesAsync();

        await investmentService.ReviewAccountAsync(client.Id, account.Id, new ClientInvestmentReconciliationReviewRequest
        {
            Outcome = ClientInvestmentReconciliationOutcomes.Current,
            EvidenceReference = "Current valuation for RRA5057319",
            Reason = "Current valuation and account match verified."
        }, "reviewer@example.test");

        var export = await service.ExportAsync(
            client.Id,
            "missing-account-passphrase",
            "reviewer@example.test",
            "Prepare package with valuation-derived current account.");
        var encrypted = await File.ReadAllBytesAsync(export.StoragePath);

        db.ClientRiskAssessments.Remove(assessment);
        db.ClientInvestmentReconciliationReviews.RemoveRange(
            await db.ClientInvestmentReconciliationReviews.Where(item => item.ClientId == client.Id).ToListAsync());
        db.ClientInvestmentAccounts.Remove(account);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var preview = await service.PreviewAsync(encrypted, "missing-account-passphrase");

        Assert.True(preview.CanApply, string.Join(" | ", preview.Conflicts));
        Assert.Contains(preview.Warnings, warning =>
            warning.Contains("current account will be created", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(preview.Conflicts, conflict =>
            conflict.Contains("RRA5057319", StringComparison.OrdinalIgnoreCase));

        db.ClientFundValuations.RemoveRange(await db.ClientFundValuations
            .Where(item => item.ClientId == client.Id).ToListAsync());
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var missingValuationPreview = await service.PreviewAsync(encrypted, "missing-account-passphrase");
        Assert.True(missingValuationPreview.CanApply, string.Join(" | ", missingValuationPreview.Conflicts));
        Assert.Contains(missingValuationPreview.Warnings, warning =>
            warning.Contains("reviewed current valuation will be added", StringComparison.OrdinalIgnoreCase));
        await service.ApplyAsync(encrypted, "missing-account-passphrase", "live-importer@example.test",
            "Import reviewed current account and valuation.");
        Assert.Single(await db.ClientInvestmentAccounts.AsNoTracking()
            .Where(item => item.ClientId == client.Id && item.AccountNumber == "RRA5057319").ToListAsync());
        Assert.Single(await db.ClientFundValuations.AsNoTracking()
            .Where(item => item.ClientId == client.Id && item.InvestmentUniqueNumber == "RRA5057319").ToListAsync());
    }

    [Theory]
    [InlineData(ClientInvestmentReconciliationOutcomes.Transferred)]
    [InlineData(ClientInvestmentReconciliationOutcomes.DuplicateContinuation)]
    public async Task Import_matches_cross_client_related_investment_by_owner_when_live_folders_differ(string outcome)
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ClientReviewTransferService>();
        var readinessService = scope.ServiceProvider.GetRequiredService<ClientEvidenceReadinessService>();
        var compliance = scope.ServiceProvider.GetRequiredService<ComplianceService>();
        var investmentService = new InvestmentReconciliationService(db);
        var isContinuation = outcome == ClientInvestmentReconciliationOutcomes.DuplicateContinuation;
        var sourceLegacyClientId = await NextLegacyClientIdAsync(db);
        var relatedLegacyClientId = sourceLegacyClientId + 1;
        var sourceLegacyAccountId = (await db.ClientInvestmentAccounts.MaxAsync(x => x.LegacyInvestmentAccountId) ?? 0) + 10;
        var relatedLegacyAccountId = sourceLegacyAccountId + 1;
        var transactionLegacyId = (await db.ClientInvestmentTransactions.MaxAsync(x => x.LegacyInvestmentHistoryId) ?? 0) + 10;
        await readinessService.LoadDashboardAsync();
        var methodology = await db.RiskMethodologyVersions
            .Include(item => item.Factors).ThenInclude(item => item.Options)
            .Where(item =>
                item.Status == ComplianceStatuses.Review ||
                item.Status == ComplianceStatuses.Approved ||
                item.Status == ComplianceStatuses.Active)
            .OrderByDescending(item => item.Id)
            .FirstOrDefaultAsync();
        if (methodology is null)
        {
            var methodologyId = await compliance.CreateKanaanStarterMethodologyAsync(
                "reviewer@example.test",
                "Create transfer test methodology.");
            await compliance.SubmitMethodologyAsync(
                methodologyId,
                "reviewer@example.test",
                "Make transfer test methodology available.");
            methodology = await db.RiskMethodologyVersions
                .Include(item => item.Factors).ThenInclude(item => item.Options)
                .SingleAsync(item => item.Id == methodologyId);
        }
        var applicableRequirements = await db.ClientEvidenceRequirements
            .Where(item => item.Status == ClientEvidenceRequirementStatuses.Active &&
                (item.ClientCategory == "All" || item.ClientCategory == ClientCategories.NaturalPerson))
            .ToListAsync();
        var identityRequirement = applicableRequirements.Single(item => item.EvidenceType == "Identity");
        var today = DateOnly.FromDateTime(DateTime.Today);
        var sourceFolder = Path.Combine(Path.GetTempPath(), "kcas-related-transfer", Guid.NewGuid().ToString("N"));
        var client = new Client
        {
            LegacyClientId = sourceLegacyClientId,
            KanaanId = "TRANSFER-FAMILY-RELATED",
            DisplayName = "Family Transfer Source",
            SurnameOrEntityName = "Family Transfer Source",
            ClientCategory = ClientCategories.NaturalPerson,
            LifecycleStatus = ClientLifecycleStatuses.Current,
            LifecycleReason = "Current relationship confirmed for linked transfer test.",
            LifecycleReviewedAtUtc = DateTime.UtcNow,
            LifecycleReviewedBy = "reviewer@example.test",
            ClientFolder = sourceFolder,
            IsActive = true
        };
        var linkedClient = new Client
        {
            LegacyClientId = relatedLegacyClientId,
            KanaanId = $"RELATED-{Guid.NewGuid():N}"[..30],
            DisplayName = "Family Transfer Joint",
            SurnameOrEntityName = "Family Transfer Joint",
            ClientCategory = ClientCategories.NaturalPerson,
            LifecycleStatus = ClientLifecycleStatuses.Current,
            ClientFolder = sourceFolder,
            IsActive = true
        };
        var evidence = new ClientEvidenceItem
        {
            Client = client,
            ClientEvidenceRequirementId = identityRequirement.Id,
            EvidenceType = "Identity",
            Title = "Verified identity evidence",
            FileName = "identity.pdf",
            FileSha256 = new string('d', 64),
            VerifiedDate = today,
            Reviewer = "reviewer@example.test",
            Status = ClientEvidenceStatuses.Verified,
            OwnershipStatus = ClientEvidenceOwnershipStatuses.Confirmed,
            SelectionStatus = ClientEvidenceSelectionStatuses.Current
        };
        var sourceAccount = new ClientInvestmentAccount
        {
            Client = client,
            LegacyInvestmentAccountId = sourceLegacyAccountId,
            LegacyClientId = client.LegacyClientId,
            AccountNumber = "12307",
            Administrator = "Sanne",
            FundName = "Kanaan Hedge FoF"
        };
        sourceAccount.Transactions.Add(new ClientInvestmentTransaction
        {
            LegacyInvestmentHistoryId = transactionLegacyId,
            TransactionDate = new DateOnly(2017, 1, 1),
            Description = "Corrected transfer description",
            PayloadJson = "{\"description\":\"Original transfer description\"}"
        });
        var relatedAccount = new ClientInvestmentAccount
        {
            Client = linkedClient,
            LegacyInvestmentAccountId = relatedLegacyAccountId,
            LegacyClientId = linkedClient.LegacyClientId,
            AccountNumber = "IW70075",
            Administrator = "International Assurance Limited PCC",
            FundName = "Moriah Global"
        };
        client.EvidenceItems.Add(evidence);
        client.InvestmentAccounts.Add(sourceAccount);
        linkedClient.InvestmentAccounts.Add(relatedAccount);
        foreach (var requirement in applicableRequirements.Where(item => item.Id != identityRequirement.Id))
        {
            client.EvidenceExceptions.Add(new ClientEvidenceException
            {
                Requirement = requirement,
                Reason = $"Linked family transfer test exception for {requirement.EvidenceType}.",
                ApprovedBy = "reviewer@example.test",
                ReviewDate = today.AddYears(3)
            });
        }
        var assessment = new ClientRiskAssessment
        {
            Client = client,
            MethodologyVersion = methodology,
            Status = ClientRiskAssessmentStatuses.Finalised,
            CalculatedScore = 0,
            CalculatedRating = "Standard",
            FinalRating = "Standard",
            StandardControlsApplied = true,
            Narrative = "Completed linked family transfer assessment.",
            EffectiveDate = today,
            NextReviewDate = today.AddYears(3),
            PreparedBy = "reviewer@example.test",
            FinalisedBy = "reviewer@example.test",
            FinalisedAtUtc = DateTime.UtcNow
        };
        client.RiskAssessments.Add(assessment);
        db.Clients.AddRange(client, linkedClient);
        await db.SaveChangesAsync();

        var effectiveDate = outcome == ClientInvestmentReconciliationOutcomes.Transferred
            ? new DateOnly(2020, 1, 28)
            : (DateOnly?)null;
        await investmentService.ReviewAccountAsync(client.Id, sourceAccount.Id, new ClientInvestmentReconciliationReviewRequest
        {
            Outcome = outcome,
            SurrenderDate = effectiveDate,
            RelatedAccountId = relatedAccount.Id,
            EvidenceReference = "Redemption and transfer records into joint offshore investment.",
            Reason = "The source investment is linked to the related family account."
        }, "reviewer@example.test");

        var export = await service.ExportAsync(
            client.Id,
            "family-related-passphrase",
            "reviewer@example.test",
            "Prepare package with linked family transfer.");
        var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var package = JsonSerializer.Deserialize<ClientReviewPackage>(
            ClientReviewTransferService.Decrypt(
                await File.ReadAllBytesAsync(export.StoragePath), "family-related-passphrase"),
            jsonOptions)!;
        var packagedReview = Assert.Single(package.InvestmentReconciliations);
        Assert.Equal(linkedClient.LegacyClientId, packagedReview.RelatedClientLegacyId);
        Assert.Equal(linkedClient.KanaanId, packagedReview.RelatedClientKanaanId);
        package.Client.ClientFolder = null;
        var encrypted = ClientReviewTransferService.Encrypt(
            JsonSerializer.SerializeToUtf8Bytes(package, jsonOptions), "family-related-passphrase");

        db.ClientRiskAssessments.Remove(assessment);
        db.ClientInvestmentReconciliationReviews.RemoveRange(
            await db.ClientInvestmentReconciliationReviews.Where(item => item.ClientId == client.Id).ToListAsync());
        sourceAccount.SurrenderDate = null;
        sourceAccount.Transactions.Single().Description = "Original transfer description";
        client.ClientFolder = null;
        linkedClient.ClientFolder = Path.Combine(Path.GetTempPath(), "kcas-related-transfer", Guid.NewGuid().ToString("N"));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var liveTransaction = await db.ClientInvestmentTransactions
            .SingleAsync(item => item.LegacyInvestmentHistoryId == transactionLegacyId);
        liveTransaction.Description = "Independent live correction";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var conflictingPreview = await service.PreviewAsync(encrypted, "family-related-passphrase");
        Assert.False(conflictingPreview.CanApply);
        Assert.Contains(conflictingPreview.Conflicts, conflict =>
            conflict.Contains($"transaction {transactionLegacyId}", StringComparison.OrdinalIgnoreCase));
        liveTransaction = await db.ClientInvestmentTransactions
            .SingleAsync(item => item.LegacyInvestmentHistoryId == transactionLegacyId);
        liveTransaction.Description = "Original transfer description";
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var preview = await service.PreviewAsync(encrypted, "family-related-passphrase");

        Assert.True(preview.CanApply, string.Join(" | ", preview.Conflicts));

        await service.ApplyAsync(
            encrypted,
            "family-related-passphrase",
            "live-importer@example.test",
            "Approved linked family transfer.");

        var importedReview = await db.ClientInvestmentReconciliationReviews.AsNoTracking()
            .Where(item => item.ClientId == client.Id)
            .OrderByDescending(item => item.Id)
            .FirstAsync();
        Assert.Equal(relatedAccount.Id, importedReview.RelatedClientInvestmentAccountId);
        Assert.Equal("Corrected transfer description", await db.ClientInvestmentTransactions.AsNoTracking()
            .Where(item => item.LegacyInvestmentHistoryId == transactionLegacyId)
            .Select(item => item.Description).SingleAsync());
        Assert.Equal(effectiveDate, await db.ClientInvestmentAccounts.AsNoTracking()
            .Where(item => item.Id == sourceAccount.Id)
            .Select(item => item.SurrenderDate)
            .SingleAsync());
    }

    [Fact]
    public async Task Shared_kanaan_id_import_restores_trust_ownership_and_rejects_current_value_for_surrendered_account()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var service = scope.ServiceProvider.GetRequiredService<ClientReviewTransferService>();
        var readinessService = scope.ServiceProvider.GetRequiredService<ClientEvidenceReadinessService>();
        var investmentService = new InvestmentReconciliationService(db);
        await readinessService.LoadDashboardAsync();
        var methodology = await db.RiskMethodologyVersions
            .Include(item => item.Factors).ThenInclude(item => item.Options)
            .Where(item => item.Status == ComplianceStatuses.Review ||
                           item.Status == ComplianceStatuses.Approved ||
                           item.Status == ComplianceStatuses.Active)
            .OrderByDescending(item => item.Id)
            .FirstAsync();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var nextReview = today.AddYears(3);
        var requirements = await db.ClientEvidenceRequirements
            .Where(item => item.Status == ClientEvidenceRequirementStatuses.Active &&
                (item.ClientCategory == "All" || item.ClientCategory == ClientCategories.Trust))
            .ToListAsync();

        var client = new Client
        {
            LegacyClientId = await NextLegacyClientIdAsync(db),
            KanaanId = $"SHARED-{Guid.NewGuid():N}"[..30],
            DisplayName = "Shared Transfer Trust",
            SurnameOrEntityName = "Shared Transfer Trust",
            ClientCategory = ClientCategories.Trust,
            ClientCategorySource = ClientCategorySources.Manual,
            ClientCategoryReason = "Trust deed verified.",
            LifecycleStatus = ClientLifecycleStatuses.Current,
            LifecycleReason = "Ongoing trust relationship.",
            LifecycleReviewedAtUtc = DateTime.UtcNow,
            LifecycleReviewedBy = "reviewer@example.test",
            IsActive = true
        };
        client.EntityProfile = new ClientEntityProfile
        {
            Client = client,
            LegalForm = "Inter vivos family trust",
            RegistrationNumber = "IT-TRANSFER/2026",
            RegistrationCountry = "South Africa",
            NatureOfBusinessOrPurpose = "Hold family assets.",
            OwnershipReviewStatus = ClientOwnershipReviewStatuses.Complete,
            ControlConclusion = ClientControlConclusions.NaturalPersonsIdentified,
            ControlConclusionReason = "Founder, trustee, beneficiary and controller identified.",
            OwnershipReviewedAtUtc = DateTime.UtcNow,
            OwnershipReviewedBy = "reviewer@example.test",
            NextOwnershipReviewDate = nextReview
        };
        var party = new ClientRelatedParty
        {
            Client = client,
            PartyType = ClientRelatedPartyTypes.NaturalPerson,
            DisplayName = "Transfer Trustee",
            SouthAfricanIdNumber = "8001015009087",
            BirthDate = new DateOnly(1980, 1, 1),
            Nationality = "South African",
            CountryOfResidence = "South Africa",
            ControlBasis = "Named founder, beneficial owner and controlling trustee.",
            AuthorityBasis = "Signed trust deed and trustee resolution.",
            EffectiveFrom = today,
            IsActive = true
        };
        foreach (var role in new[]
        {
            ClientRelatedPartyRoles.Founder,
            ClientRelatedPartyRoles.Trustee,
            ClientRelatedPartyRoles.Beneficiary,
            ClientRelatedPartyRoles.BeneficialOwner,
            ClientRelatedPartyRoles.Controller
        })
        {
            party.Roles.Add(new ClientRelatedPartyRole { RoleCode = role });
        }
        client.RelatedParties.Add(party);

        var identity = new ClientEvidenceItem
        {
            Client = client,
            ClientEvidenceRequirementId = requirements.First(item => item.EvidenceType == "Identity").Id,
            EvidenceType = "Identity",
            Title = "Trustee identity and authority",
            FileName = "trustee-identity.pdf",
            FileSha256 = new string('b', 64),
            VerifiedDate = today,
            Reviewer = "reviewer@example.test",
            Status = ClientEvidenceStatuses.Verified,
            OwnershipStatus = ClientEvidenceOwnershipStatuses.Confirmed,
            SelectionStatus = ClientEvidenceSelectionStatuses.Current
        };
        client.EvidenceItems.Add(identity);
        foreach (var purpose in new[]
        {
            ClientRelatedPartyEvidencePurposes.Identity,
            ClientRelatedPartyEvidencePurposes.RoleAuthority,
            ClientRelatedPartyEvidencePurposes.OwnershipControl
        })
        {
            party.EvidenceLinks.Add(new ClientRelatedPartyEvidenceLink
            {
                RelatedParty = party,
                EvidenceItem = identity,
                Purpose = purpose,
                LinkedBy = "reviewer@example.test"
            });
        }
        foreach (var evidenceType in new[] { "PepPip", "SanctionsTfs" })
        {
            client.EvidenceItems.Add(new ClientEvidenceItem
            {
                Client = client,
                RelatedParty = party,
                ClientEvidenceRequirementId = requirements.First(item => item.EvidenceType == evidenceType).Id,
                EvidenceType = evidenceType,
                Title = $"{evidenceType}: Transfer Trustee",
                VerifiedDate = today,
                ScreeningReviewDate = today,
                ScreeningSubjectType = ClientEvidenceScreeningSubjectTypes.Trustee,
                ScreeningSubjectName = party.DisplayName,
                ScreeningOutcome = ClientEvidenceScreeningOutcomes.NoMatch,
                ScreeningRiskSignal = ClientEvidenceRiskSignals.Low,
                Reviewer = "reviewer@example.test",
                Status = ClientEvidenceStatuses.Verified,
                OwnershipStatus = ClientEvidenceOwnershipStatuses.Confirmed,
                SelectionStatus = ClientEvidenceSelectionStatuses.Candidate
            });
        }
        foreach (var requirement in requirements)
        {
            client.EvidenceExceptions.Add(new ClientEvidenceException
            {
                Requirement = requirement,
                Reason = $"Transfer package test evidence rationale for {requirement.EvidenceType}.",
                ApprovedBy = "reviewer@example.test",
                ReviewDate = nextReview
            });
        }

        var account = new ClientInvestmentAccount
        {
            Client = client,
            LegacyInvestmentAccountId = (await db.ClientInvestmentAccounts.MaxAsync(x => x.LegacyInvestmentAccountId) ?? 0) + 10,
            LegacyClientId = client.LegacyClientId,
            AccountNumber = "TRUST-CLOSED-1",
            Administrator = "Test Administrator",
            InvestmentDate = new DateOnly(2018, 1, 1)
        };
        account.Transactions.Add(new ClientInvestmentTransaction
        {
            InvestmentAccount = account,
            LegacyInvestmentHistoryId = (await db.ClientInvestmentTransactions.MaxAsync(x => x.LegacyInvestmentHistoryId) ?? 0) + 10,
            LegacyInvestmentAccountId = account.LegacyInvestmentAccountId,
            TransactionDate = new DateOnly(2022, 1, 11),
            Description = "Full surrender",
            WithdrawalAmountZar = 100_000m
        });
        client.InvestmentAccounts.Add(account);
        db.Clients.Add(client);
        db.Clients.Add(new Client
        {
            LegacyClientId = client.LegacyClientId + 1,
            KanaanId = client.KanaanId,
            DisplayName = "Linked household client",
            SurnameOrEntityName = "Linked household client",
            LifecycleStatus = ClientLifecycleStatuses.Unreviewed
        });
        await db.SaveChangesAsync();

        await investmentService.ReviewAccountAsync(client.Id, account.Id, new ClientInvestmentReconciliationReviewRequest
        {
            Outcome = ClientInvestmentReconciliationOutcomes.HistoricalSurrendered,
            SurrenderDate = new DateOnly(2022, 1, 11),
            EvidenceReference = "Signed full-surrender instruction.",
            Reason = "No current value remains and the effective surrender date is verified."
        }, "reviewer@example.test");

        var assessment = new ClientRiskAssessment
        {
            ClientId = client.Id,
            MethodologyVersion = methodology,
            Status = ClientRiskAssessmentStatuses.Finalised,
            CalculatedScore = methodology.Factors.Sum(factor => factor.Options.First().Score),
            CalculatedRating = "Standard",
            FinalRating = "Standard",
            StandardControlsApplied = true,
            Narrative = "Completed trust transfer assessment.",
            EffectiveDate = today,
            NextReviewDate = nextReview,
            PreparedBy = "reviewer@example.test",
            FinalisedBy = "reviewer@example.test",
            FinalisedAtUtc = DateTime.UtcNow,
            Responses = methodology.Factors.Select(factor =>
            {
                var option = factor.Options.OrderBy(item => item.SortOrder).First();
                return new ClientRiskAssessmentResponse
                {
                    FactorDefinition = factor,
                    SelectedOption = option,
                    EvidenceItem = identity,
                    Score = option.Score,
                    WeightedScore = option.Score * factor.Weight,
                    Explanation = $"Confirmed {factor.Name}.",
                    ConfirmedAtUtc = DateTime.UtcNow,
                    ConfirmedBy = "reviewer@example.test"
                };
            }).ToList()
        };
        db.ClientRiskAssessments.Add(assessment);
        await db.SaveChangesAsync();

        const string passphrase = "shared-trust-transfer-passphrase";
        var export = await service.ExportAsync(client.Id, passphrase, "reviewer@example.test", "Export completed trust review.");
        var encrypted = await File.ReadAllBytesAsync(export.StoragePath);

        db.ClientRiskAssessments.Remove(assessment);
        db.ClientRelatedPartyEvidenceLinks.RemoveRange(await db.ClientRelatedPartyEvidenceLinks
            .Where(link => link.RelatedParty.ClientId == client.Id).ToListAsync());
        db.ClientEvidenceItems.RemoveRange(await db.ClientEvidenceItems.Where(item => item.ClientId == client.Id).ToListAsync());
        db.ClientEvidenceExceptions.RemoveRange(await db.ClientEvidenceExceptions.Where(item => item.ClientId == client.Id).ToListAsync());
        db.ClientRelatedPartyRoles.RemoveRange(await db.ClientRelatedPartyRoles.Where(role => role.RelatedParty.ClientId == client.Id).ToListAsync());
        db.ClientRelatedParties.RemoveRange(await db.ClientRelatedParties.Where(item => item.ClientId == client.Id).ToListAsync());
        db.ClientEntityProfiles.RemoveRange(await db.ClientEntityProfiles.Where(item => item.ClientId == client.Id).ToListAsync());
        db.ClientInvestmentReconciliationReviews.RemoveRange(await db.ClientInvestmentReconciliationReviews.Where(item => item.ClientId == client.Id).ToListAsync());
        account.LegacyInvestmentAccountId = null;
        account.SurrenderDate = null;
        client.ClientCategory = ClientCategories.LegalPerson;
        client.ClientCategorySource = ClientCategorySources.EvidenceScanInferred;
        client.LifecycleStatus = ClientLifecycleStatuses.Unreviewed;
        client.LifecycleReason = null;
        client.LifecycleReviewedAtUtc = null;
        client.LifecycleReviewedBy = null;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var conflictingValuation = new ClientFundValuation
        {
            ClientId = client.Id,
            LegacyFundId = (await db.ClientFundValuations.MaxAsync(x => (int?)x.LegacyFundId) ?? 0) + 10,
            LegacyClientId = client.LegacyClientId,
            KanaanId = client.KanaanId,
            FundName = "Still current fund",
            Administrator = account.Administrator,
            InvestmentUniqueNumber = account.AccountNumber,
            AmountZar = 25_000m,
            ValuationDate = today
        };
        db.ClientFundValuations.Add(conflictingValuation);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var rejectedPreview = await service.PreviewAsync(encrypted, passphrase);
        Assert.Equal(client.Id, rejectedPreview.TargetClientId);
        Assert.False(rejectedPreview.CanApply);
        Assert.Contains(rejectedPreview.Conflicts, message =>
            message.Contains("current valuation", StringComparison.OrdinalIgnoreCase));

        db.ClientFundValuations.Remove(await db.ClientFundValuations.SingleAsync(item => item.Id == conflictingValuation.Id));
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var preview = await service.PreviewAsync(encrypted, passphrase);
        Assert.True(preview.CanApply, string.Join(Environment.NewLine, preview.Conflicts));
        Assert.Equal(client.Id, preview.TargetClientId);
        Assert.Single(preview.Package.InvestmentReconciliations);
        Assert.Single(preview.Package.RelatedParties);

        await service.ApplyAsync(encrypted, passphrase, "live-importer@example.test", "Approved trust transfer.");

        var restored = await db.Clients.AsNoTracking()
            .Include(item => item.EntityProfile)
            .Include(item => item.RelatedParties).ThenInclude(item => item.Roles)
            .Include(item => item.RelatedParties).ThenInclude(item => item.EvidenceLinks)
            .SingleAsync(item => item.Id == client.Id);
        Assert.Equal(ClientCategories.Trust, restored.ClientCategory);
        Assert.Equal(ClientOwnershipReviewStatuses.Complete, restored.EntityProfile!.OwnershipReviewStatus);
        var restoredParty = Assert.Single(restored.RelatedParties);
        Assert.Contains(restoredParty.Roles, role => role.RoleCode == ClientRelatedPartyRoles.Controller);
        Assert.Equal(3, restoredParty.EvidenceLinks.Count);
        Assert.Equal(2, await db.ClientEvidenceItems.AsNoTracking().CountAsync(item =>
            item.ClientId == client.Id && item.ClientRelatedPartyId == restoredParty.Id &&
            (item.EvidenceType == "PepPip" || item.EvidenceType == "SanctionsTfs")));
        Assert.Equal(new DateOnly(2022, 1, 11), await db.ClientInvestmentAccounts.AsNoTracking()
            .Where(item => item.Id == account.Id).Select(item => item.SurrenderDate).SingleAsync());
        Assert.True((await investmentService.LoadClientReviewAsync(client.Id)).IsComplete);
        Assert.True((await new ClientEvidenceReadinessService(db).LoadClientReadinessAsync(client.Id)).IsReadyForRiskAssessment);
    }

    [Fact]
    public async Task Family_bundle_exports_linked_clients_and_imports_each_member_independently()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var familyTransfers = scope.ServiceProvider.GetRequiredService<ClientReviewFamilyTransferService>();
        var readiness = scope.ServiceProvider.GetRequiredService<ClientEvidenceReadinessService>();
        await readiness.LoadDashboardAsync();
        var methodology = await db.RiskMethodologyVersions
            .Include(item => item.Factors).ThenInclude(item => item.Options)
            .Where(item => item.Status == ComplianceStatuses.Review ||
                           item.Status == ComplianceStatuses.Approved ||
                           item.Status == ComplianceStatuses.Active)
            .OrderByDescending(item => item.Id)
            .FirstAsync();
        var requirements = await db.ClientEvidenceRequirements
            .Where(item => item.Status == ClientEvidenceRequirementStatuses.Active &&
                (item.ClientCategory == "All" || item.ClientCategory == ClientCategories.NaturalPerson))
            .ToListAsync();
        var familyId = $"FAMILY-{Guid.NewGuid():N}"[..30];
        var legacySeed = await NextLegacyClientIdAsync(db);
        var first = ReviewedNaturalPerson(
            legacySeed, familyId, "Family Transfer One", 'c', methodology, requirements);
        var second = ReviewedNaturalPerson(
            legacySeed + 1, familyId, "Family Transfer Two", 'd', methodology, requirements);
        var excluded = new Client
        {
            LegacyClientId = legacySeed + 2,
            KanaanId = familyId,
            DisplayName = "Family Transfer Pending",
            SurnameOrEntityName = "Family Transfer Pending",
            ClientCategory = ClientCategories.NaturalPerson,
            LifecycleStatus = ClientLifecycleStatuses.Unreviewed
        };
        db.Clients.AddRange(first, second, excluded);
        await db.SaveChangesAsync();

        var family = await familyTransfers.LoadFamilyAsync(first.Id);
        Assert.NotNull(family);
        Assert.Equal(3, family.Members.Count);
        Assert.Equal(2, family.Members.Count(member => member.HasCompletedAssessment));

        const string passphrase = "family-transfer-passphrase";
        var exported = await familyTransfers.ExportAsync(
            first.Id, passphrase, "reviewer@example.test", "Transfer reviewed household together.");
        Assert.Equal(2, exported.MemberCount);
        Assert.Equal(1, exported.ExcludedMemberCount);
        Assert.EndsWith(".kcas-family-review", exported.FileName);
        var encrypted = await File.ReadAllBytesAsync(exported.StoragePath);
        Assert.True(ClientReviewFamilyTransferService.IsFamilyBundle(encrypted));

        var clientIds = new[] { first.Id, second.Id };
        db.ClientRiskAssessments.RemoveRange(await db.ClientRiskAssessments
            .Where(item => clientIds.Contains(item.ClientId)).ToListAsync());
        db.ClientEvidenceItems.RemoveRange(await db.ClientEvidenceItems
            .Where(item => clientIds.Contains(item.ClientId)).ToListAsync());
        db.ClientEvidenceExceptions.RemoveRange(await db.ClientEvidenceExceptions
            .Where(item => clientIds.Contains(item.ClientId)).ToListAsync());
        first.LifecycleStatus = ClientLifecycleStatuses.Unreviewed;
        second.LifecycleStatus = ClientLifecycleStatuses.Unreviewed;
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var preview = await familyTransfers.PreviewAsync(encrypted, passphrase);
        Assert.True(preview.CanApply);
        Assert.Equal(2, preview.Members.Count);
        Assert.All(preview.Members, member => Assert.True(member.CanApply));
        Assert.Equal(clientIds.Order(), preview.Members
            .Select(member => member.ClientPreview!.TargetClientId!.Value).Order());
        var firstPackageId = preview.Members.Single(member =>
            member.ClientPreview!.TargetClientId == first.Id).Manifest.PackageId;
        var secondPackageId = preview.Members.Single(member =>
            member.ClientPreview!.TargetClientId == second.Id).Manifest.PackageId;

        var firstImport = await familyTransfers.ApplyAsync(
            encrypted, passphrase, "live-importer@example.test", "Approve first household member.",
            [firstPackageId]);
        Assert.Single(firstImport.Members);
        Assert.Equal("Applied", firstImport.Members[0].Status);
        Assert.True(await db.ClientRiskAssessments.AnyAsync(item => item.ClientId == first.Id));
        Assert.False(await db.ClientRiskAssessments.AnyAsync(item => item.ClientId == second.Id));

        var resumedPreview = await familyTransfers.PreviewAsync(encrypted, passphrase);
        Assert.True(resumedPreview.CanApply);
        Assert.True(resumedPreview.Members.Single(member =>
            member.Manifest.PackageId == firstPackageId).ClientPreview!.AlreadyApplied);
        Assert.True(resumedPreview.Members.Single(member =>
            member.Manifest.PackageId == secondPackageId).CanApply);

        var secondImport = await familyTransfers.ApplyAsync(
            encrypted, passphrase, "live-importer@example.test", "Approve remaining household member.",
            [secondPackageId]);
        Assert.Equal("Applied", Assert.Single(secondImport.Members).Status);
        var completedPreview = await familyTransfers.PreviewAsync(encrypted, passphrase);
        Assert.False(completedPreview.CanApply);
        Assert.All(completedPreview.Members, member => Assert.True(member.ClientPreview!.AlreadyApplied));
    }

    [Fact]
    public async Task Batch_candidates_group_completed_assessments_since_date()
    {
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var transferService = scope.ServiceProvider.GetRequiredService<ClientReviewTransferService>();
        var readiness = scope.ServiceProvider.GetRequiredService<ClientEvidenceReadinessService>();
        await readiness.LoadDashboardAsync();
        var methodology = await db.RiskMethodologyVersions
            .Include(item => item.Factors).ThenInclude(item => item.Options)
            .Where(item => item.Status == ComplianceStatuses.Review ||
                           item.Status == ComplianceStatuses.Approved ||
                           item.Status == ComplianceStatuses.Active)
            .OrderByDescending(item => item.Id)
            .FirstAsync();
        var requirements = await db.ClientEvidenceRequirements
            .Where(item => item.Status == ClientEvidenceRequirementStatuses.Active &&
                (item.ClientCategory == "All" || item.ClientCategory == ClientCategories.NaturalPerson))
            .ToListAsync();
        var since = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-7));
        var afterSince = DateTime.UtcNow.AddDays(-1);
        var beforeSince = DateTime.UtcNow.AddDays(-20);
        var familyId = $"BATCH-{Guid.NewGuid():N}"[..30];
        var legacySeed = await NextLegacyClientIdAsync(db);
        var recentFamily = ReviewedNaturalPerson(
            legacySeed, familyId, "Batch Family Recent", 'e', methodology, requirements);
        recentFamily.RiskAssessments.Single().FinalisedAtUtc = afterSince;
        var olderFamily = ReviewedNaturalPerson(
            legacySeed + 1, familyId, "Batch Family Older", 'f', methodology, requirements);
        olderFamily.RiskAssessments.Single().FinalisedAtUtc = beforeSince;
        var excludedFamily = new Client
        {
            LegacyClientId = legacySeed + 2,
            KanaanId = familyId,
            DisplayName = "Batch Family Pending",
            SurnameOrEntityName = "Batch Family Pending",
            ClientCategory = ClientCategories.NaturalPerson,
            LifecycleStatus = ClientLifecycleStatuses.Unreviewed
        };
        var standalone = ReviewedNaturalPerson(
            legacySeed + 3, "", "Batch Standalone Recent", 'a', methodology, requirements);
        standalone.RiskAssessments.Single().FinalisedAtUtc = afterSince;
        var tooOld = ReviewedNaturalPerson(
            legacySeed + 4, "", "Batch Standalone Old", 'b', methodology, requirements);
        tooOld.RiskAssessments.Single().FinalisedAtUtc = beforeSince;
        db.Clients.AddRange(recentFamily, olderFamily, excludedFamily, standalone, tooOld);
        await db.SaveChangesAsync();

        var groups = await transferService.LoadBatchCandidatesAsync(since);

        var family = groups.Single(group => group.KanaanId == familyId);
        Assert.True(family.IsFamilyGroup);
        Assert.True(family.CanExportFamilyBundle);
        Assert.Equal(2, family.IncludedMemberCount);
        Assert.Equal(1, family.EligibleSinceCount);
        Assert.Equal(1, family.ExcludedMemberCount);
        Assert.Contains(family.Members, member => member.DisplayName == "Batch Family Older" && !member.IsEligibleByDate);

        var standaloneGroup = groups.Single(group => group.Members.Any(member => member.ClientId == standalone.Id));
        Assert.False(standaloneGroup.IsFamilyGroup);
        Assert.False(standaloneGroup.CanExportFamilyBundle);
        Assert.DoesNotContain(groups, group => group.Members.Any(member => member.ClientId == tooOld.Id));
    }

    [Fact]
    public void Client_folder_mapping_preserves_relative_path_and_uses_active_live_drive()
    {
        Assert.Equal(
            @"E:\Userdata\Kanaan Trust\Clients\BADENHORST PN",
            ClientReviewTransferService.MapClientFolderToLiveRoot(
                @"C:\Download\_kanaan\ClientsKanaan\BADENHORST PN",
                @"E:\Userdata\Kanaan Trust\Clients"));
        Assert.Equal(
            @"Z:\Userdata\Kanaan Trust\Clients\BADENHORST PN",
            ClientReviewTransferService.MapClientFolderToLiveRoot(
                @"C:\Download\_kanaan\ClientsKanaan\BADENHORST PN",
                @"Z:\Userdata\Kanaan Trust\Clients"));
        Assert.Equal(
            @"Z:\Userdata\Kanaan Trust\Clients\Family\BADENHORST PN",
            ClientReviewTransferService.MapClientFolderToLiveRoot(
                @"E:\Userdata\Kanaan Trust\Clients\Family\BADENHORST PN",
                @"Z:\Userdata\Kanaan Trust\Clients"));
        Assert.Equal(
            @"C:\Download\_kanaan\ClientsKanaan\Enslin W",
            ClientReviewTransferService.MapClientFolderToLiveRoot(
                @"Z:\Kanaan Trust\Clients\Clients\Enslin W",
                @"C:\Download\_kanaan\ClientsKanaan"));
        Assert.Equal(
            @"E:\Userdata\Kanaan Trust\Clients\Enslin W",
            ClientReviewTransferService.MapClientFolderToLiveRoot(
                @"Z:\Kanaan Trust\Clients\Clients\Enslin W",
                @"E:\Userdata\Kanaan Trust\Clients"));
        Assert.Null(ClientReviewTransferService.MapClientFolderToLiveRoot(
            @"C:\Download\_kanaan\ClientsKanaan-archive\BADENHORST PN",
            @"E:\Userdata\Kanaan Trust\Clients"));
    }

    [Fact]
    public async Task Preview_rejects_wrong_passphrase()
    {
        using var scope = factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<ClientReviewTransferService>();

        var exception = await Assert.ThrowsAsync<System.ComponentModel.DataAnnotations.ValidationException>(
            () => service.PreviewAsync([1, 2, 3, 4], "wrong-passphrase-long"));

        Assert.Contains("package", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Current_review_can_align_legacy_matched_account_number_to_live_valuations()
    {
        var account = new ClientInvestmentAccount
        {
            LegacyInvestmentAccountId = 1709,
            AccountNumber = "PLA50018823"
        };
        var package = new ClientReviewInvestmentReconciliationPackage
        {
            LegacyInvestmentAccountId = 1709,
            AccountNumber = "LA50018823",
            Outcome = ClientInvestmentReconciliationOutcomes.Current
        };
        var valuations = new[]
        {
            new ClientFundValuation
            {
                InvestmentUniqueNumber = "LA50018823",
                AmountZar = 1_216_653.21m
            }
        };

        var change = ClientReviewTransferService.AlignCurrentAccountNumberToReviewedValuations(
            account, package, valuations);

        Assert.NotNull(change);
        Assert.Equal("PLA50018823", change.Value.OldAccountNumber);
        Assert.Equal("LA50018823", change.Value.NewAccountNumber);
        Assert.Equal("LA50018823", account.AccountNumber);
    }

    [Fact]
    public void Account_number_is_not_aligned_without_supporting_current_valuation()
    {
        var account = new ClientInvestmentAccount
        {
            LegacyInvestmentAccountId = 1709,
            AccountNumber = "PLA50018823"
        };
        var package = new ClientReviewInvestmentReconciliationPackage
        {
            LegacyInvestmentAccountId = 1709,
            AccountNumber = "LA50018823",
            Outcome = ClientInvestmentReconciliationOutcomes.Current
        };

        var change = ClientReviewTransferService.AlignCurrentAccountNumberToReviewedValuations(
            account, package, []);

        Assert.Null(change);
        Assert.Equal("PLA50018823", account.AccountNumber);
    }

    private static async Task<int> NextLegacyClientIdAsync(ApplicationDbContext db)
        => (await db.Clients.MaxAsync(x => x.LegacyClientId) ?? 0) + 10;

    private static Client ReviewedNaturalPerson(
        int legacyClientId,
        string kanaanId,
        string displayName,
        char evidenceHashCharacter,
        RiskMethodologyVersion methodology,
        IReadOnlyCollection<ClientEvidenceRequirement> requirements)
    {
        var today = DateOnly.FromDateTime(DateTime.Today);
        var client = new Client
        {
            LegacyClientId = legacyClientId,
            KanaanId = kanaanId,
            DisplayName = displayName,
            SurnameOrEntityName = displayName,
            ClientCategory = ClientCategories.NaturalPerson,
            LifecycleStatus = ClientLifecycleStatuses.Current,
            LifecycleReason = "Current relationship confirmed for family transfer test.",
            LifecycleReviewedAtUtc = DateTime.UtcNow,
            LifecycleReviewedBy = "reviewer@example.test",
            IsActive = true
        };
        var identityRequirement = requirements.Single(item => item.EvidenceType == "Identity");
        var evidence = new ClientEvidenceItem
        {
            Client = client,
            ClientEvidenceRequirementId = identityRequirement.Id,
            EvidenceType = "Identity",
            Title = $"Verified identity for {displayName}",
            FileName = $"identity-{legacyClientId}.pdf",
            FileSha256 = new string(evidenceHashCharacter, 64),
            VerifiedDate = today,
            Reviewer = "reviewer@example.test",
            Status = ClientEvidenceStatuses.Verified,
            OwnershipStatus = ClientEvidenceOwnershipStatuses.Confirmed,
            SelectionStatus = ClientEvidenceSelectionStatuses.Current
        };
        client.EvidenceItems.Add(evidence);
        foreach (var requirement in requirements.Where(item => item.Id != identityRequirement.Id))
        {
            client.EvidenceExceptions.Add(new ClientEvidenceException
            {
                Requirement = requirement,
                Reason = $"Family transfer test exception for {requirement.EvidenceType}.",
                ApprovedBy = "reviewer@example.test",
                ReviewDate = today.AddYears(3)
            });
        }
        client.RiskAssessments.Add(new ClientRiskAssessment
        {
            MethodologyVersion = methodology,
            Status = ClientRiskAssessmentStatuses.Finalised,
            CalculatedScore = methodology.Factors.Sum(factor => factor.Options.First().Score),
            CalculatedRating = "Standard",
            FinalRating = "Standard",
            StandardControlsApplied = true,
            Narrative = $"Completed assessment for {displayName}.",
            EffectiveDate = today,
            NextReviewDate = today.AddYears(3),
            PreparedBy = "reviewer@example.test",
            FinalisedBy = "reviewer@example.test",
            FinalisedAtUtc = DateTime.UtcNow,
            Responses = methodology.Factors.Select(factor =>
            {
                var option = factor.Options.OrderBy(item => item.SortOrder).First();
                return new ClientRiskAssessmentResponse
                {
                    FactorDefinition = factor,
                    SelectedOption = option,
                    EvidenceItem = evidence,
                    Score = option.Score,
                    WeightedScore = option.Score * factor.Weight,
                    Explanation = $"Confirmed {factor.Name}.",
                    ConfirmedAtUtc = DateTime.UtcNow,
                    ConfirmedBy = "reviewer@example.test"
                };
            }).ToList()
        });
        return client;
    }
}
