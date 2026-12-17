using System.ComponentModel.DataAnnotations;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed class ClientReviewTransferService(
    ApplicationDbContext db,
    IConfiguration configuration,
    IHostEnvironment environment)
{
    private const string PackageMagic = "KCAS-CLIENT-REVIEW-1";
    private const int PackageVersion = 6;
    private const int Pbkdf2Iterations = 300_000;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    public string StorageRoot => ResolveStorageRoot();

    public async Task<List<ClientReviewTransferClientOption>> LoadClientOptionsAsync(
        bool includePartial = false,
        CancellationToken cancellationToken = default) =>
        await db.Clients.AsNoTracking()
            .Where(client => client.RiskAssessments.Any(assessment =>
                assessment.Status == ClientRiskAssessmentStatuses.Finalised ||
                assessment.Status == ClientRiskAssessmentStatuses.Approved) ||
                (includePartial && (client.LifecycleReviewedAtUtc != null ||
                    client.InvestmentReconciliationReviews.Any() ||
                    client.EvidenceItems.Any() || client.RiskAssessments.Any(assessment =>
                        assessment.Status == ClientRiskAssessmentStatuses.Draft))))
            .OrderBy(client => client.DisplayName)
            .ThenBy(client => client.SurnameOrEntityName)
            .Select(client => new ClientReviewTransferClientOption(
                client.Id,
                client.LegacyClientId,
                client.KanaanId,
                client.DisplayName,
                client.SurnameOrEntityName,
                client.LifecycleStatus))
            .ToListAsync(cancellationToken);

    public async Task<List<ClientReviewBatchTransferGroup>> LoadBatchCandidatesAsync(
        DateOnly completedSince,
        bool includePartial = false,
        CancellationToken cancellationToken = default)
    {
        var sinceUtc = completedSince.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var completedClients = await db.Clients.AsNoTracking()
            .Where(client => client.RiskAssessments.Any(assessment =>
                (assessment.Status == ClientRiskAssessmentStatuses.Finalised ||
                 assessment.Status == ClientRiskAssessmentStatuses.Approved) &&
                ((assessment.ApprovedAtUtc ?? assessment.FinalisedAtUtc) ?? assessment.UpdatedAtUtc) >= sinceUtc) ||
                (includePartial && (client.UpdatedAtUtc >= sinceUtc ||
                    client.LifecycleReviewedAtUtc >= sinceUtc ||
                    client.InvestmentReconciliationReviews.Any(item => item.ReviewedAtUtc >= sinceUtc) ||
                    client.EvidenceItems.Any(item => item.CreatedAtUtc >= sinceUtc) ||
                    client.RiskAssessments.Any(item => item.Status == ClientRiskAssessmentStatuses.Draft &&
                        item.UpdatedAtUtc >= sinceUtc)) &&
                    !client.RiskAssessments.Any(assessment =>
                        assessment.Status == ClientRiskAssessmentStatuses.Finalised ||
                        assessment.Status == ClientRiskAssessmentStatuses.Approved) &&
                    (client.LifecycleReviewedAtUtc != null ||
                     client.InvestmentReconciliationReviews.Any() ||
                     client.EvidenceItems.Any() || client.RiskAssessments.Any(assessment =>
                         assessment.Status == ClientRiskAssessmentStatuses.Draft))))
            .Select(client => new
            {
                client.Id,
                client.LegacyClientId,
                client.KanaanId,
                client.DisplayName,
                client.SurnameOrEntityName,
                client.LifecycleStatus,
                client.UpdatedAtUtc,
                client.LifecycleReviewedAtUtc,
                LatestInvestmentReviewAtUtc = client.InvestmentReconciliationReviews
                    .Select(item => (DateTime?)item.ReviewedAtUtc).Max(),
                LatestEvidenceAtUtc = client.EvidenceItems
                    .Select(item => (DateTime?)item.CreatedAtUtc).Max(),
                LatestDraftAtUtc = client.RiskAssessments
                    .Where(item => item.Status == ClientRiskAssessmentStatuses.Draft)
                    .Select(item => (DateTime?)item.UpdatedAtUtc).Max(),
                Assessment = client.RiskAssessments
                    .Where(assessment =>
                        assessment.Status == ClientRiskAssessmentStatuses.Finalised ||
                        assessment.Status == ClientRiskAssessmentStatuses.Approved)
                    .OrderByDescending(assessment => (assessment.ApprovedAtUtc ?? assessment.FinalisedAtUtc) ?? assessment.UpdatedAtUtc)
                    .ThenByDescending(assessment => assessment.Id)
                    .Select(assessment => new
                    {
                        assessment.Status,
                        assessment.FinalRating,
                        CompletedAtUtc = (assessment.ApprovedAtUtc ?? assessment.FinalisedAtUtc) ?? assessment.UpdatedAtUtc
                    })
                    .FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        var familyIds = completedClients
            .Select(client => client.KanaanId)
            .Where(kanaanId => !string.IsNullOrWhiteSpace(kanaanId))
            .Select(kanaanId => kanaanId!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var familyMembers = familyIds.Count == 0
            ? []
            : (await db.Clients.AsNoTracking()
                .Where(client => client.KanaanId != null && client.KanaanId != "")
                .Select(client => new
                {
                    client.Id,
                    client.LegacyClientId,
                    client.KanaanId,
                    client.DisplayName,
                    client.SurnameOrEntityName,
                    client.LifecycleStatus,
                    client.UpdatedAtUtc,
                    client.LifecycleReviewedAtUtc,
                    LatestInvestmentReviewAtUtc = client.InvestmentReconciliationReviews
                        .Select(item => (DateTime?)item.ReviewedAtUtc).Max(),
                    LatestEvidenceAtUtc = client.EvidenceItems
                        .Select(item => (DateTime?)item.CreatedAtUtc).Max(),
                    LatestDraftAtUtc = client.RiskAssessments
                        .Where(item => item.Status == ClientRiskAssessmentStatuses.Draft)
                        .Select(item => (DateTime?)item.UpdatedAtUtc).Max(),
                    HasProgress = client.LifecycleReviewedAtUtc != null ||
                        client.InvestmentReconciliationReviews.Any() ||
                        client.EvidenceItems.Any() || client.RiskAssessments.Any(assessment =>
                            assessment.Status == ClientRiskAssessmentStatuses.Draft),
                    Assessment = client.RiskAssessments
                        .Where(assessment =>
                            assessment.Status == ClientRiskAssessmentStatuses.Finalised ||
                            assessment.Status == ClientRiskAssessmentStatuses.Approved)
                        .OrderByDescending(assessment => (assessment.ApprovedAtUtc ?? assessment.FinalisedAtUtc) ?? assessment.UpdatedAtUtc)
                        .ThenByDescending(assessment => assessment.Id)
                        .Select(assessment => new
                        {
                            assessment.Status,
                            assessment.FinalRating,
                            CompletedAtUtc = (assessment.ApprovedAtUtc ?? assessment.FinalisedAtUtc) ?? assessment.UpdatedAtUtc
                        })
                        .FirstOrDefault()
                })
                .ToListAsync(cancellationToken))
                .Where(client => familyIds.Contains(client.KanaanId!, StringComparer.OrdinalIgnoreCase))
                .ToList();

        var groups = new List<ClientReviewBatchTransferGroup>();
        var familyKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var familyId in familyIds.OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
        {
            var members = familyMembers
                .Where(member => string.Equals(member.KanaanId, familyId, StringComparison.OrdinalIgnoreCase))
                .Select(member => new ClientReviewBatchTransferMember(
                    member.Id,
                    member.LegacyClientId,
                    member.DisplayName,
                    member.SurnameOrEntityName,
                    member.LifecycleStatus,
                    member.Assessment?.Status ?? (includePartial && member.HasProgress ? "Partial" : null),
                    member.Assessment?.FinalRating,
                    member.Assessment?.CompletedAtUtc ?? (includePartial && member.HasProgress
                        ? LatestPartialTime(member.UpdatedAtUtc, member.LifecycleReviewedAtUtc,
                            member.LatestInvestmentReviewAtUtc, member.LatestEvidenceAtUtc,
                            member.LatestDraftAtUtc) : null),
                    member.Assessment?.CompletedAtUtc >= sinceUtc ||
                        (includePartial && member.Assessment is null && member.HasProgress &&
                            LatestPartialTime(member.UpdatedAtUtc, member.LifecycleReviewedAtUtc,
                                member.LatestInvestmentReviewAtUtc, member.LatestEvidenceAtUtc,
                                member.LatestDraftAtUtc) >= sinceUtc)))
                .OrderBy(member => member.DisplayName, StringComparer.OrdinalIgnoreCase)
                .ToList();
            var triggerMembers = members.Where(member => member.IsEligibleByDate).ToList();
            if (triggerMembers.Count == 0)
            {
                continue;
            }

            var completedMemberCount = members.Count(member => member.IsTransferable);
            groups.Add(new ClientReviewBatchTransferGroup(
                $"family:{familyId}",
                familyId,
                triggerMembers.Min(member => member.ClientId),
                members.Count > 1,
                completedMemberCount >= 2,
                triggerMembers.Max(member => member.CompletedAtUtc)!.Value,
                members));
            familyKeys.Add(familyId);
        }

        foreach (var client in completedClients
            .Where(client => string.IsNullOrWhiteSpace(client.KanaanId) || !familyKeys.Contains(client.KanaanId))
            .OrderBy(client => client.DisplayName, StringComparer.OrdinalIgnoreCase))
        {
            var member = new ClientReviewBatchTransferMember(
                client.Id,
                client.LegacyClientId,
                client.DisplayName,
                client.SurnameOrEntityName,
                client.LifecycleStatus,
                client.Assessment?.Status ?? "Partial",
                client.Assessment?.FinalRating,
                (client.Assessment?.CompletedAtUtc ?? LatestPartialTime(client.UpdatedAtUtc,
                    client.LifecycleReviewedAtUtc, client.LatestInvestmentReviewAtUtc,
                    client.LatestEvidenceAtUtc, client.LatestDraftAtUtc))!.Value,
                true);
            groups.Add(new ClientReviewBatchTransferGroup(
                $"client:{client.Id}",
                null,
                client.Id,
                false,
                false,
                (client.Assessment?.CompletedAtUtc ?? LatestPartialTime(client.UpdatedAtUtc,
                    client.LifecycleReviewedAtUtc, client.LatestInvestmentReviewAtUtc,
                    client.LatestEvidenceAtUtc, client.LatestDraftAtUtc))!.Value,
                [member]));
        }

        return groups
            .OrderByDescending(group => group.LatestCompletedAtUtc)
            .ThenBy(group => group.Label, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<ClientReviewExportResult> ExportAsync(
        int clientId,
        string passphrase,
        string? userName,
        string reason,
        bool includePartial = false,
        CancellationToken cancellationToken = default)
    {
        ValidatePassphrase(passphrase);
        var user = Require(userName, "A signed-in exporter is required.");
        reason = Require(reason, "An export reason is required.");

        var payload = await CreateEmbeddedExportAsync(
            clientId, passphrase, user, reason, includePartial, cancellationToken);
        var directory = Path.Combine(StorageRoot, "outgoing");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, payload.FileName);
        await File.WriteAllBytesAsync(path, payload.EncryptedPackage, cancellationToken);

        var record = new ClientReviewTransferRecord
        {
            PackageId = payload.Package.PackageId,
            Direction = ClientReviewTransferDirections.Outgoing,
            ContentSha256 = payload.ContentSha256,
            ClientId = clientId,
            Status = ClientReviewTransferStatuses.Exported,
            FileName = payload.FileName,
            StoragePath = path,
            SummaryJson = JsonSerializer.Serialize(PackageSummary(payload.Package), JsonOptions)
        };
        db.ClientReviewTransferRecords.Add(record);
        await db.SaveChangesAsync(cancellationToken);
        db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
        {
            EntityType = nameof(ClientReviewTransferRecord),
            EntityId = checked((int)record.Id),
            Action = "ClientReviewPackageExported",
            NewValueJson = record.SummaryJson,
            UserName = user,
            Reason = reason
        });
        await db.SaveChangesAsync(cancellationToken);

        return new ClientReviewExportResult(
            payload.Package.PackageId,
            payload.FileName,
            path,
            payload.EncryptedPackage.Length,
            payload.ContentSha256);
    }

    public async Task<ClientReviewBatchArchiveResult> CreateBatchArchiveAsync(
        IReadOnlyCollection<ClientReviewBatchArchiveItem> packages,
        string? userName,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var user = Require(userName, "A signed-in exporter is required.");
        reason = Require(reason, "An export reason is required.");
        if (packages.Count == 0)
        {
            throw new ValidationException("Select at least one package to archive.");
        }
        foreach (var package in packages)
        {
            if (!File.Exists(package.StoragePath))
            {
                throw new FileNotFoundException("A generated transfer package could not be found.", package.StoragePath);
            }
        }

        var createdAtUtc = DateTime.UtcNow;
        var archiveId = Guid.NewGuid().ToString("D");
        var archiveToken = archiveId.Replace("-", "")[..12];
        var directory = Path.Combine(StorageRoot, "outgoing");
        Directory.CreateDirectory(directory);
        var fileName = $"KCAS-review-batch-{createdAtUtc:yyyyMMdd}-{archiveToken}.zip";
        var path = Path.Combine(directory, fileName);

        if (File.Exists(path))
        {
            File.Delete(path);
        }

        var entryNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (var package in packages)
            {
                var entryName = UniqueZipEntryName(package.FileName, entryNames);
                archive.CreateEntryFromFile(package.StoragePath, entryName, CompressionLevel.NoCompression);
            }
        }

        var contentSha256 = await Sha256FileAsync(path, cancellationToken);
        var summary = JsonSerializer.Serialize(new
        {
            ArchiveId = archiveId,
            CreatedAtUtc = createdAtUtc,
            ExportedBy = user,
            ExportReason = reason,
            PackageCount = packages.Count,
            Packages = packages.Select(package => new
            {
                package.PackageId,
                package.FileName,
                package.Label,
                package.MemberCount
            })
        }, JsonOptions);

        var record = new ClientReviewTransferRecord
        {
            PackageId = archiveId,
            Direction = ClientReviewTransferDirections.Outgoing,
            ContentSha256 = contentSha256,
            ClientId = packages.First().ClientId,
            Status = ClientReviewTransferStatuses.Exported,
            FileName = fileName,
            StoragePath = path,
            SummaryJson = summary
        };
        db.ClientReviewTransferRecords.Add(record);
        await db.SaveChangesAsync(cancellationToken);
        db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
        {
            EntityType = nameof(ClientReviewTransferRecord),
            EntityId = checked((int)record.Id),
            Action = "ClientReviewBatchArchiveExported",
            NewValueJson = summary,
            UserName = user,
            Reason = reason
        });
        await db.SaveChangesAsync(cancellationToken);

        return new ClientReviewBatchArchiveResult(
            archiveId,
            fileName,
            path,
            new FileInfo(path).Length,
            contentSha256,
            packages.Count);
    }

    internal async Task<ClientReviewEmbeddedExport> CreateEmbeddedExportAsync(
        int clientId,
        string passphrase,
        string user,
        string reason,
        bool includePartial = false,
        CancellationToken cancellationToken = default)
    {
        ValidatePassphrase(passphrase);
        user = Require(user, "A signed-in exporter is required.");
        reason = Require(reason, "An export reason is required.");

        var client = await db.Clients.AsNoTracking()
            .Include(item => item.EntityProfile)
            .Include(item => item.RelatedParties).ThenInclude(item => item.Roles)
            .Include(item => item.RelatedParties).ThenInclude(item => item.EvidenceLinks).ThenInclude(item => item.EvidenceItem)
            .Include(item => item.InvestmentAccounts).ThenInclude(item => item.Transactions)
            .Include(item => item.InvestmentReconciliationReviews).ThenInclude(item => item.RelatedInvestmentAccount).ThenInclude(item => item!.Client)
            .Include(item => item.FundValuations)
            .Include(item => item.EvidenceItems).ThenInclude(item => item.Requirement)
            .Include(item => item.EvidenceItems).ThenInclude(item => item.InvestmentLinks).ThenInclude(link => link.InvestmentAccount)
            .Include(item => item.EvidenceExceptions).ThenInclude(item => item.Requirement)
            .Include(item => item.VerificationItems)
            .Include(item => item.RiskAssessments)
                .ThenInclude(item => item.MethodologyVersion)
            .Include(item => item.RiskAssessments)
                .ThenInclude(item => item.Responses)
                    .ThenInclude(item => item.FactorDefinition)
            .Include(item => item.RiskAssessments)
                .ThenInclude(item => item.Responses)
                    .ThenInclude(item => item.SelectedOption)
            .Include(item => item.RiskAssessments)
                .ThenInclude(item => item.Responses)
                    .ThenInclude(item => item.EvidenceItem)
            .Include(item => item.RiskAssessments)
                .ThenInclude(item => item.Approvals)
            .AsSplitQuery()
            .SingleOrDefaultAsync(item => item.Id == clientId, cancellationToken)
            ?? throw new KeyNotFoundException("Client not found.");

        var assessment = client.RiskAssessments
            .Where(item => item.Status is ClientRiskAssessmentStatuses.Finalised or
                ClientRiskAssessmentStatuses.Approved)
            .OrderByDescending(item => item.EffectiveDate)
            .ThenByDescending(item => item.Id)
            .FirstOrDefault() ?? (includePartial
                ? client.RiskAssessments.Where(item => item.Status == ClientRiskAssessmentStatuses.Draft)
                    .OrderByDescending(item => item.Id).FirstOrDefault()
                : null);
        if (assessment is null && (!includePartial ||
            client.LifecycleReviewedAtUtc is null && client.InvestmentReconciliationReviews.Count == 0 &&
            client.EvidenceItems.Count == 0 &&
            !client.RiskAssessments.Any(item => item.Status == ClientRiskAssessmentStatuses.Draft)))
        {
            throw new InvalidOperationException(
                "Only a finalised assessment or a client with recorded partial review work can be transferred.");
        }

        var activeClientFolderRoot = await LoadActiveClientFolderRootAsync(cancellationToken);
        var exportClientFolder = ResolveTransferClientFolder(client, activeClientFolderRoot)
            ?? client.ClientFolder;
        if (!string.Equals(client.ClientFolder, exportClientFolder, StringComparison.OrdinalIgnoreCase))
        {
            var oldClientFolder = client.ClientFolder;
            await db.Clients
                .Where(item => item.Id == client.Id)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(item => item.ClientFolder, exportClientFolder)
                    .SetProperty(item => item.UpdatedAtUtc, DateTime.UtcNow), cancellationToken);
            db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
            {
                EntityType = nameof(Client),
                EntityId = client.Id,
                Action = "ClientFolderNormalisedForReviewExport",
                OldValueJson = JsonSerializer.Serialize(new { ClientFolder = oldClientFolder }, JsonOptions),
                NewValueJson = JsonSerializer.Serialize(new { ClientFolder = exportClientFolder }, JsonOptions),
                UserName = user,
                Reason = reason
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        var package = BuildPackage(client, assessment, user, reason, exportClientFolder);
        package.Client.RelationshipEnd = await ClientOperationalVerificationService.LoadRelationshipEndAsync(db, client, cancellationToken);
        var braReport = await db.ClientBraRiskReports.AsNoTracking().Where(item => item.ClientId == clientId)
            .OrderByDescending(item => item.Id).FirstOrDefaultAsync(cancellationToken);
        if (braReport is not null)
            package.BraRiskReport = ClientBraRiskReportPackage.FromReport(braReport);
        package.Onboarding = await ClientOnboardingTransfer.ExportAsync(db, client, package, cancellationToken);
        package.FundingConnections = await InvestmentFundingTransfer.ExportAsync(db, client, cancellationToken);
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(package, JsonOptions);
        var contentSha256 = Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant();
        var encrypted = Encrypt(plaintext, passphrase);
        var fileName = BuildPackageFileName(
            client.Id,
            client.KanaanId,
            client.SurnameOrEntityName,
            package.CreatedAtUtc,
            package.PackageId);
        return new ClientReviewEmbeddedExport(package, fileName, encrypted, contentSha256);
    }

    public async Task<ClientReviewTransferPreview> PreviewAsync(
        byte[] encryptedPackage,
        string passphrase,
        CancellationToken cancellationToken = default)
    {
        ValidatePassphrase(passphrase);
        var package = DecryptPackage(encryptedPackage, passphrase, out var contentSha256);
        var conflicts = new List<string>();
        var warnings = new List<string>();

        if (package.FormatVersion is not (2 or 3 or 4 or 5 or PackageVersion))
        {
            conflicts.Add(
                $"Package format {package.FormatVersion} is not supported by this KCAS version.");
        }
        ValidatePackageStructure(package, conflicts);

        var client = await ResolveClientAsync(package.Client, cancellationToken);
        if (client is null)
        {
            conflicts.Add("No unique live client matches the package Legacy Client ID and Kanaan ID.");
        }

        var alreadyApplied = await db.ClientReviewTransferRecords.AsNoTracking().AnyAsync(record =>
            record.Direction == ClientReviewTransferDirections.Incoming &&
            record.Status == ClientReviewTransferStatuses.Applied &&
            (record.PackageId == package.PackageId || record.ContentSha256 == contentSha256),
            cancellationToken);
        if (alreadyApplied)
        {
            warnings.Add("This package, or identical package content, has already been applied.");
        }

        RiskMethodologyVersion? methodology = null;
        string? targetClientFolder = null;
        int? supersededAssessmentId = null;
        string? supersededPackageId = null;
        string? expectedOnboardingFingerprint = null;
        if (client is not null)
        {
            if (conflicts.Count == 0)
                expectedOnboardingFingerprint = await ClientOnboardingTransfer.PreviewAsync(db, client.Id, package, conflicts, warnings, cancellationToken);
            if (package.Assessment is not null)
            {
                var methodologyResolution = await ResolveMethodologyAsync(
                    package.Assessment, asNoTracking: true, cancellationToken);
                methodology = methodologyResolution.Methodology;
                if (methodologyResolution.Error is not null) conflicts.Add(methodologyResolution.Error);
                if (methodologyResolution.Warning is not null) warnings.Add(methodologyResolution.Warning);
            }
            else
            {
                warnings.Add("Partial review only: no assessment will be finalised on live; outstanding evidence and investment blockers remain visible.");
            }

            if (client.LifecycleStatus != ClientLifecycleStatuses.Unreviewed &&
                client.LifecycleReviewedAtUtc.HasValue &&
                client.LifecycleStatus != package.Client.LifecycleStatus)
            {
                conflicts.Add(
                    $"Live lifecycle is {client.LifecycleStatus}, but the package records " +
                    $"{package.Client.LifecycleStatus}.");
            }
            if (!string.Equals(client.ClientCategory, package.Client.ClientCategory, StringComparison.OrdinalIgnoreCase))
            {
                warnings.Add(
                    $"Client category will change from {client.ClientCategory} to {package.Client.ClientCategory}.");
            }

            targetClientFolder = client.ClientFolder;
            if (!string.IsNullOrWhiteSpace(package.Client.ClientFolder))
            {
                var liveRoot = await LoadActiveClientFolderRootAsync(cancellationToken);
                if (string.IsNullOrWhiteSpace(liveRoot))
                {
                    if (IsPartialReview(package))
                        warnings.Add("Partial review: no active live evidence root; the existing client folder will be retained.");
                    else
                        conflicts.Add("The package contains a client folder, but live KCAS has no active client evidence root.");
                }
                else
                {
                    targetClientFolder = MapClientFolderToLiveRoot(package.Client.ClientFolder, liveRoot);
                    if (targetClientFolder is null)
                    {
                        if (IsPartialReview(package))
                            warnings.Add("Partial review: the source folder cannot be mapped; the existing live folder will be retained.");
                        else
                            conflicts.Add($"Client folder '{package.Client.ClientFolder}' is outside the recognised local/live client roots and cannot be mapped safely.");
                        if (IsPartialReview(package)) targetClientFolder = client.ClientFolder;
                    }
                    else if (!Directory.Exists(targetClientFolder))
                    {
                        if (IsPartialReview(package))
                        {
                            warnings.Add($"Partial review: mapped folder '{targetClientFolder}' is absent; the existing live folder will be retained.");
                            targetClientFolder = client.ClientFolder;
                        }
                        else
                            conflicts.Add($"Mapped client folder '{targetClientFolder}' does not exist on this KCAS server.");
                    }
                    else if (!string.Equals(client.ClientFolder, targetClientFolder, StringComparison.OrdinalIgnoreCase))
                    {
                        warnings.Add(
                            $"Client folder will map from '{package.Client.ClientFolder}' to '{targetClientFolder}'.");
                    }
                }
            }

            var activeAssessments = await db.ClientRiskAssessments.AsNoTracking()
                .Include(item => item.MethodologyVersion)
                .Include(item => item.Responses).ThenInclude(item => item.FactorDefinition)
                .Include(item => item.Responses).ThenInclude(item => item.SelectedOption)
                .Include(item => item.Approvals)
                .Where(item => item.ClientId == client.Id &&
                    item.Status != ClientRiskAssessmentStatuses.Superseded)
                .ToListAsync(cancellationToken);
            if (!alreadyApplied && activeAssessments.Count > 0)
            {
                if (IsPartialReview(package))
                {
                    conflicts.Add("Live already has an assessment. A partial package cannot overwrite or downgrade it.");
                }
                else
                {
                    var reconciliation = await EvaluateAssessmentReconciliationAsync(
                        client.Id, activeAssessments, package, cancellationToken);
                    if (!reconciliation.CanReconcile)
                    {
                        conflicts.Add(reconciliation.Message);
                    }
                    else
                    {
                        supersededAssessmentId = reconciliation.AssessmentId;
                        supersededPackageId = reconciliation.PreviousPackageId;
                        warnings.Add(reconciliation.Message);
                    }
                }
            }

            var liveAccounts = await db.ClientInvestmentAccounts.AsNoTracking()
                .Include(item => item.Transactions)
                .Include(item => item.Client)
                .Where(item => item.ClientId == client.Id)
                .ToListAsync(cancellationToken);
            var linkedLiveAccounts = await LoadLinkedInvestmentAccountsAsync(client, asNoTracking: true, cancellationToken);
            var liveValuations = await db.ClientFundValuations.AsNoTracking()
                .Where(item => item.ClientId == client.Id)
                .ToListAsync(cancellationToken);
            var liveReviews = await db.ClientInvestmentReconciliationReviews.AsNoTracking()
                .Where(item => item.ClientId == client.Id)
                .ToListAsync(cancellationToken);
            await StageCurrentAccountsAsync(client, package.InvestmentReconciliations,
                liveAccounts, liveValuations, persist: false, warnings, conflicts, null, cancellationToken);
            var previewReviews = new List<PreviewInvestmentReconciliationReview>();
            foreach (var source in package.InvestmentReconciliations)
            {
                var match = MatchInvestmentAccount(liveAccounts, source.LegacyInvestmentAccountId, source.AccountNumber, source.Administrator,
                    source.InvestmentDate, source.ProductName, source.FundName);
                if (match is null)
                {
                    var creatableValuations = FindCurrentAccountCreationValuations(source, liveAccounts, liveValuations);
                    if (creatableValuations.Count == 0)
                    {
                        conflicts.Add($"Investment account '{source.AccountNumber ?? source.LegacyInvestmentAccountId?.ToString() ?? "unknown"}' could not be matched uniquely on live.");
                        continue;
                    }
                    match = BuildCurrentAccountFromValuations(client.Id, source, creatableValuations, userName: null);
                    warnings.Add(
                        $"Investment {source.AccountNumber}: live has matching current valuation rows but no account row; KCAS will create the account row during import.");
                    liveAccounts.Add(match);
                }
                var previewAccountNumberChange = AlignCurrentAccountNumberToReviewedValuations(
                    match, source, liveValuations);
                if (previewAccountNumberChange is not null)
                {
                    warnings.Add(
                        $"Investment {previewAccountNumberChange.Value.OldAccountNumber}: account number will change to {previewAccountNumberChange.Value.NewAccountNumber} to match the reviewed package and live current valuations.");
                }
                if (match.SurrenderDate != source.SurrenderDate)
                {
                    warnings.Add($"Investment {match.AccountNumber}: surrender/transfer date will change from {match.SurrenderDate?.ToString("yyyy-MM-dd") ?? "blank"} to {source.SurrenderDate?.ToString("yyyy-MM-dd") ?? "blank"}.");
                }
                ClientInvestmentAccount? related = null;
                if (source.RelatedLegacyInvestmentAccountId.HasValue || !string.IsNullOrWhiteSpace(source.RelatedAccountNumber))
                {
                    related = await ResolveRelatedInvestmentAccountAsync(
                        source, liveAccounts, linkedLiveAccounts, asNoTracking: true, cancellationToken);
                    if (related is null)
                    {
                        conflicts.Add(RelatedInvestmentMatchError(source));
                    }
                }
                var matchedValuations = ClientInvestmentStatusClassifier.MatchingValuations(match, liveValuations);
                var outcomeError = InvestmentReconciliationService.ValidateOutcome(
                    source.Outcome,
                    source.SurrenderDate,
                    source.RelatedLegacyInvestmentAccountId.HasValue || !string.IsNullOrWhiteSpace(source.RelatedAccountNumber),
                    related is not null && related.ClientId != match.ClientId,
                    matchedValuations);
                if (outcomeError is not null)
                {
                    conflicts.Add($"Investment {match.AccountNumber}: {outcomeError}");
                }
                var oldSurrenderDate = match.SurrenderDate;
                if (source.Outcome == ClientInvestmentReconciliationOutcomes.Current)
                {
                    match.SurrenderDate = null;
                }
                else if (source.Outcome != ClientInvestmentReconciliationOutcomes.WrongClientDuplicate)
                {
                    match.SurrenderDate = source.SurrenderDate;
                }
                conflicts.AddRange(ApplyTransactionCorrections(match, source));
                var portableSnapshot = CalculatePortableInvestmentSnapshot(match, matchedValuations);
                if (!InvestmentSnapshotMatchesOrCurrent(source, match, matchedValuations, portableSnapshot))
                {
                    conflicts.Add(
                        $"Investment {match.AccountNumber}: the live account, transactions or valuations differ from the reviewed package snapshot.");
                }
                previewReviews.Add(new PreviewInvestmentReconciliationReview(
                    match,
                    new ClientInvestmentReconciliationReview
                    {
                        ClientId = client.Id,
                        ClientInvestmentAccountId = match.Id,
                        Outcome = source.Outcome,
                        RelatedClientInvestmentAccountId = related?.Id,
                        AppliedSurrenderDate = match.SurrenderDate,
                        EvidenceReference = source.EvidenceReference,
                        Reason = source.Reason,
                        SnapshotSha256 = InvestmentReconciliationService.CalculateSnapshot(match, matchedValuations),
                        ReviewedAtUtc = source.ReviewedAtUtc,
                        ReviewedBy = source.ReviewedBy
                    }));
            }

            foreach (var coverage in package.Evidence.SelectMany(item => item.CoveredInvestments))
            {
                if (MatchInvestmentAccount(
                        liveAccounts,
                        coverage.LegacyInvestmentAccountId,
                        coverage.AccountNumber,
                        coverage.Administrator,
                        coverage.InvestmentDate,
                        coverage.ProductName,
                        coverage.FundName) is null)
                {
                    conflicts.Add(
                        $"Source-of-funds investment '{coverage.AccountNumber ?? coverage.LegacyInvestmentAccountId?.ToString() ?? "unknown"}' could not be matched uniquely on live.");
                }
            }

            if (!IsPartialReview(package))
                conflicts.AddRange(ValidatePreviewInvestmentCompleteness(
                    client, liveAccounts, liveValuations, liveReviews, previewReviews));
        }

        if (methodology is not null)
        {
            foreach (var response in package.Assessment!.Responses)
            {
                var factor = methodology.Factors.SingleOrDefault(item =>
                    item.Code.Equals(response.FactorCode, StringComparison.OrdinalIgnoreCase));
                if (factor is null)
                {
                    conflicts.Add($"Risk factor '{response.FactorCode}' is missing on live.");
                    continue;
                }
                if (!factor.Options.Any(option =>
                        option.Code.Equals(response.OptionCode, StringComparison.OrdinalIgnoreCase)))
                {
                    conflicts.Add(
                        $"Option '{response.OptionCode}' for factor '{response.FactorCode}' is missing on live.");
                }
            }
        }

        var existingEvidenceCount = 0;
        if (client is not null)
        {
            var hashes = package.Evidence
                .Where(item => !string.IsNullOrWhiteSpace(item.FileSha256))
                .Select(item => item.FileSha256!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var existingHashes = await db.ClientEvidenceItems.AsNoTracking()
                .Where(item => item.ClientId == client.Id && item.FileSha256 != null)
                .Select(item => item.FileSha256!)
                .ToListAsync(cancellationToken);
            existingEvidenceCount = existingHashes.Count(hashes.Contains);
        }

        if (client is not null && conflicts.Count == 0)
            await InvestmentFundingTransfer.InspectAsync(db, package, warnings, null, cancellationToken);
        return new ClientReviewTransferPreview
        {
            Package = package,
            ContentSha256 = contentSha256,
            TargetClientId = client?.Id,
            TargetClientName = client?.DisplayName,
            TargetClientFolder = targetClientFolder,
            SupersededAssessmentId = supersededAssessmentId,
            SupersededPackageId = supersededPackageId,
            ExpectedOnboardingFingerprint = expectedOnboardingFingerprint,
            AlreadyApplied = alreadyApplied,
            ExistingEvidenceCount = existingEvidenceCount,
            NewEvidenceCount = package.Evidence.Count - existingEvidenceCount,
            Conflicts = conflicts,
            Warnings = warnings
        };
    }

    public async Task<ClientReviewImportResult> ApplyAsync(
        byte[] encryptedPackage,
        string passphrase,
        string? userName,
        string reason,
        CancellationToken cancellationToken = default)
    {
        var user = Require(userName, "A signed-in importer is required.");
        reason = Require(reason, "An import approval reason is required.");
        var preview = await PreviewAsync(encryptedPackage, passphrase, cancellationToken);
        if (preview.AlreadyApplied)
        {
            throw new InvalidOperationException("This client review package has already been applied.");
        }
        if (!preview.CanApply || !preview.TargetClientId.HasValue)
        {
            throw new InvalidOperationException(
                "The package has unresolved conflicts and cannot be applied.");
        }

        var package = preview.Package;
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT Id FROM Clients WHERE Id = {preview.TargetClientId.Value} FOR UPDATE", cancellationToken);
        if (package.Onboarding is not null && preview.ExpectedOnboardingFingerprint !=
            await ClientOnboardingTransfer.LocalFingerprintAsync(db, preview.TargetClientId.Value, cancellationToken))
            throw new InvalidOperationException("Live acceptance work changed during import. Preview the package again.");
        var client = await db.Clients
            .Include(item => item.EntityProfile)
            .Include(item => item.RelatedParties).ThenInclude(item => item.Roles)
            .Include(item => item.RelatedParties).ThenInclude(item => item.EvidenceLinks)
            .Include(item => item.InvestmentAccounts).ThenInclude(item => item.Transactions)
            .Include(item => item.FundValuations)
            .SingleAsync(item => item.Id == preview.TargetClientId.Value, cancellationToken);
        var linkedInvestmentAccounts = await LoadLinkedInvestmentAccountsAsync(client, asNoTracking: false, cancellationToken);
        RiskMethodologyVersion? methodology = null;
        if (package.Assessment is not null)
        {
            var methodologyResolution = await ResolveMethodologyAsync(
                package.Assessment, asNoTracking: false, cancellationToken);
            methodology = methodologyResolution.Methodology
                ?? throw new InvalidOperationException(
                    methodologyResolution.Error ?? "The package methodology could not be resolved on live.");
        }

        var liveRoot = await LoadActiveClientFolderRootAsync(cancellationToken);
        var mappedClientFolder = client.ClientFolder;
        if (!string.IsNullOrWhiteSpace(package.Client.ClientFolder) && !IsPartialReview(package))
        {
            if (string.IsNullOrWhiteSpace(liveRoot))
            {
                throw new InvalidOperationException("Live KCAS has no active client evidence root.");
            }
            mappedClientFolder = MapClientFolderToLiveRoot(package.Client.ClientFolder, liveRoot)
                ?? throw new InvalidOperationException("The package client folder cannot be mapped safely to the live root.");
        }

        var relationshipEnd = package.Client.LifecycleStatus == ClientLifecycleStatuses.Closed
            ? package.Client.RelationshipEnd ?? await ClientOperationalVerificationService.LoadRelationshipEndAsync(db, client, cancellationToken)
            : null;
        var oldClientClassification = JsonSerializer.Serialize(new
        {
            client.ClientCategory,
            client.ClientCategorySource,
            client.LifecycleStatus,
            client.ClientFolder
        });
        client.ClientCategory = package.Client.ClientCategory;
        client.RequiresClientAcceptance |= package.Client.RequiresClientAcceptance ||
            package.Client.LifecycleStatus == ClientLifecycleStatuses.Prospect;
        client.ClientCategorySource = package.Client.ClientCategorySource;
        client.ClientCategoryReason = package.Client.ClientCategoryReason;
        client.ClientCategoryUpdatedAtUtc = package.Client.ClientCategoryUpdatedAtUtc;
        client.ClientCategoryUpdatedBy = package.Client.ClientCategoryUpdatedBy;
        client.LifecycleStatus = package.Client.LifecycleStatus;
        client.LifecycleReason = package.Client.LifecycleReason;
        client.LifecycleReviewedAtUtc = package.Client.LifecycleReviewedAtUtc;
        client.LifecycleReviewedBy = package.Client.LifecycleReviewedBy;
        client.ClientFolder = IsPartialReview(package) ? preview.TargetClientFolder : mappedClientFolder;
        client.IsActive = ClientLifecycleStatuses.IsContinuingRelationship(package.Client.LifecycleStatus);
        client.UpdatedAtUtc = DateTime.UtcNow;
        db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
        {
            EntityType = nameof(Client),
            EntityId = client.Id,
            Action = "ClientClassificationImported",
            OldValueJson = oldClientClassification,
            NewValueJson = JsonSerializer.Serialize(new
            {
                client.ClientCategory,
                client.ClientCategorySource,
                client.LifecycleStatus,
                client.ClientFolder,
                RelationshipEnd = relationshipEnd,
                SourcePackageId = package.PackageId
            }),
            UserName = user,
            Reason = reason
        });

        if (package.EntityProfile is not null)
        {
            client.EntityProfile ??= new ClientEntityProfile { ClientId = client.Id };
            var profile = client.EntityProfile;
            profile.LegalForm = package.EntityProfile.LegalForm;
            profile.RegistrationNumber = package.EntityProfile.RegistrationNumber;
            profile.RegistrationCountry = package.EntityProfile.RegistrationCountry;
            profile.EstablishmentDate = package.EntityProfile.EstablishmentDate;
            profile.NatureOfBusinessOrPurpose = package.EntityProfile.NatureOfBusinessOrPurpose;
            profile.OwnershipReviewStatus = package.EntityProfile.OwnershipReviewStatus;
            profile.ControlConclusion = package.EntityProfile.ControlConclusion;
            profile.ControlConclusionReason = package.EntityProfile.ControlConclusionReason;
            profile.OwnershipReviewedAtUtc = package.EntityProfile.OwnershipReviewedAtUtc;
            profile.OwnershipReviewedBy = package.EntityProfile.OwnershipReviewedBy;
            profile.NextOwnershipReviewDate = package.EntityProfile.NextOwnershipReviewDate;
            profile.UpdatedAtUtc = DateTime.UtcNow;
            profile.UpdatedBy = user;
        }

        var partyByKey = new Dictionary<string, ClientRelatedParty>(StringComparer.OrdinalIgnoreCase);
        foreach (var source in package.RelatedParties)
        {
            var party = MatchRelatedParty(client.RelatedParties, source)
                ?? new ClientRelatedParty { ClientId = client.Id };
            if (party.Id == 0 && !client.RelatedParties.Contains(party))
            {
                client.RelatedParties.Add(party);
            }
            party.PartyType = source.PartyType;
            party.DisplayName = source.DisplayName;
            party.SouthAfricanIdNumber = source.SouthAfricanIdNumber;
            party.PassportNumber = source.PassportNumber;
            party.PassportCountry = source.PassportCountry;
            party.RegistrationNumber = source.RegistrationNumber;
            party.BirthDate = source.BirthDate;
            party.Nationality = source.Nationality;
            party.CountryOfResidence = source.CountryOfResidence;
            party.OwnershipPercent = source.OwnershipPercent;
            party.ControlBasis = source.ControlBasis;
            party.AuthorityBasis = source.AuthorityBasis;
            party.EffectiveFrom = source.EffectiveFrom;
            party.EffectiveTo = source.EffectiveTo;
            party.IsActive = source.IsActive;
            party.Notes = source.Notes;
            party.UpdatedAtUtc = DateTime.UtcNow;
            party.UpdatedBy = user;
            db.ClientRelatedPartyRoles.RemoveRange(party.Roles);
            party.Roles.Clear();
            foreach (var role in source.Roles.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                party.Roles.Add(new ClientRelatedPartyRole { RoleCode = role });
            }
            partyByKey[source.PartyKey] = party;
        }
        await db.SaveChangesAsync(cancellationToken);

        var stagedAccountWarnings = new List<string>();
        var stagedAccountConflicts = new List<string>();
        await StageCurrentAccountsAsync(client, package.InvestmentReconciliations,
            client.InvestmentAccounts, client.FundValuations, persist: true,
            stagedAccountWarnings, stagedAccountConflicts, user, cancellationToken);
        if (stagedAccountConflicts.Count > 0)
        {
            throw new InvalidOperationException(string.Join(" ", stagedAccountConflicts));
        }

        foreach (var source in package.InvestmentReconciliations)
        {
            var account = MatchInvestmentAccount(client.InvestmentAccounts, source.LegacyInvestmentAccountId, source.AccountNumber, source.Administrator,
                source.InvestmentDate, source.ProductName, source.FundName);
            if (account is null)
            {
                var creatableValuations = FindCurrentAccountCreationValuations(source, client.InvestmentAccounts, client.FundValuations);
                if (creatableValuations.Count == 0)
                {
                    throw new InvalidOperationException($"Investment account '{source.AccountNumber}' could not be matched uniquely on live.");
                }
                account = BuildCurrentAccountFromValuations(client.Id, source, creatableValuations, user);
                client.InvestmentAccounts.Add(account);
                db.ClientInvestmentAccounts.Add(account);
                await db.SaveChangesAsync(cancellationToken);
            }
            var accountNumberChange = AlignCurrentAccountNumberToReviewedValuations(
                account, source, client.FundValuations);
            if (accountNumberChange is not null)
            {
                db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
                {
                    EntityType = nameof(ClientInvestmentAccount),
                    EntityId = account.Id,
                    Action = "InvestmentAccountNumberImported",
                    OldValueJson = JsonSerializer.Serialize(new { AccountNumber = accountNumberChange.Value.OldAccountNumber }),
                    NewValueJson = JsonSerializer.Serialize(new
                    {
                        AccountNumber = accountNumberChange.Value.NewAccountNumber,
                        SourcePackageId = package.PackageId
                    }),
                    UserName = user,
                    Reason = reason
                });
            }
            ClientInvestmentAccount? related = null;
            if (source.RelatedLegacyInvestmentAccountId.HasValue || !string.IsNullOrWhiteSpace(source.RelatedAccountNumber))
            {
                related = await ResolveRelatedInvestmentAccountAsync(
                    source, client.InvestmentAccounts, linkedInvestmentAccounts,
                    asNoTracking: false, cancellationToken)
                    ?? throw new InvalidOperationException(RelatedInvestmentMatchError(source));
            }
            var oldSurrenderDate = account.SurrenderDate;
            var matchedValuations = ClientInvestmentStatusClassifier.MatchingValuations(account, client.FundValuations);
            var outcomeError = InvestmentReconciliationService.ValidateOutcome(
                source.Outcome,
                source.SurrenderDate,
                related is not null,
                related is not null && related.ClientId != account.ClientId,
                matchedValuations);
            if (outcomeError is not null)
            {
                throw new InvalidOperationException($"Investment {account.AccountNumber}: {outcomeError}");
            }
            if (source.Outcome == ClientInvestmentReconciliationOutcomes.Current)
            {
                account.SurrenderDate = null;
            }
            else if (source.Outcome != ClientInvestmentReconciliationOutcomes.WrongClientDuplicate)
            {
                account.SurrenderDate = source.SurrenderDate;
            }
            var transactionCorrections = ApplyTransactionCorrections(account, source);
            if (transactionCorrections.Count > 0)
            {
                throw new InvalidOperationException(string.Join(" ", transactionCorrections));
            }
            foreach (var correction in source.TransactionCorrections)
            {
                var corrected = account.Transactions.Single(item =>
                    item.LegacyInvestmentHistoryId == correction.LegacyInvestmentHistoryId);
                db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
                {
                    EntityType = nameof(ClientInvestmentTransaction),
                    EntityId = corrected.Id,
                    Action = "ReviewedInvestmentTransactionCorrectionImported",
                    OldValueJson = JsonSerializer.Serialize(new { Description = correction.OriginalDescription }),
                    NewValueJson = JsonSerializer.Serialize(new { Description = correction.CorrectedDescription, SourcePackageId = package.PackageId }),
                    UserName = user,
                    Reason = reason
                });
            }
            var portableSnapshot = CalculatePortableInvestmentSnapshot(account, matchedValuations);
            if (!InvestmentSnapshotMatchesOrCurrent(source, account, matchedValuations, portableSnapshot))
            {
                throw new InvalidOperationException(
                    $"Investment {account.AccountNumber}: the live account, transactions or valuations differ from the reviewed package snapshot.");
            }
            account.UpdatedBy = user;
            db.ClientInvestmentReconciliationReviews.Add(new ClientInvestmentReconciliationReview
            {
                ClientId = client.Id,
                ClientInvestmentAccountId = account.Id,
                Outcome = source.Outcome,
                RelatedClientInvestmentAccountId = related?.Id,
                AppliedSurrenderDate = account.SurrenderDate,
                EvidenceReference = source.EvidenceReference,
                Reason = source.Reason,
                SnapshotSha256 = InvestmentReconciliationService.CalculateSnapshot(account, matchedValuations),
                ReviewedAtUtc = source.ReviewedAtUtc,
                ReviewedBy = source.ReviewedBy
            });
            db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
            {
                EntityType = nameof(ClientInvestmentAccount),
                EntityId = account.Id,
                Action = "InvestmentReconciliationImported",
                OldValueJson = JsonSerializer.Serialize(new { SurrenderDate = oldSurrenderDate }),
                NewValueJson = JsonSerializer.Serialize(new
                {
                    source.Outcome,
                    AppliedSurrenderDate = account.SurrenderDate,
                    RelatedClientInvestmentAccountId = related?.Id,
                    source.EvidenceReference,
                    SourcePackageId = package.PackageId
                }),
                UserName = user,
                Reason = reason
            });
        }

        var requirements = await db.ClientEvidenceRequirements
            .Where(item => item.Status == ClientEvidenceRequirementStatuses.Active)
            .ToListAsync(cancellationToken);
        var evidenceByKey = new Dictionary<string, ClientEvidenceItem>(
            StringComparer.OrdinalIgnoreCase);
        var existingEvidence = await db.ClientEvidenceItems
            .Where(item => item.ClientId == client.Id)
            .ToListAsync(cancellationToken);
        foreach (var item in existingEvidence)
        {
            evidenceByKey[EvidenceKey(item)] = item;
            evidenceByKey.TryAdd(LegacyEvidenceKey(item), item);
        }

        foreach (var source in package.Evidence)
        {
            var key = source.EvidenceKey;
            var mappedSourcePath = ClientEvidenceFileResolver.PreferredServerPath(
                source.SourcePath,
                source.RelativePath,
                source.FileName,
                mappedClientFolder,
                liveRoot);
            partyByKey.TryGetValue(source.RelatedPartyKey ?? "", out var screeningParty);
            if (evidenceByKey.TryGetValue(key, out var existingItem))
            {
                if (!string.IsNullOrWhiteSpace(mappedSourcePath))
                {
                    existingItem.SourcePath = mappedSourcePath;
                    existingItem.RelativePath = source.RelativePath;
                    existingItem.FileName = source.FileName;
                    existingItem.UpdatedAtUtc = DateTime.UtcNow;
                    existingItem.UpdatedBy = user;
                }
                if (source.ScreeningReviewedAtUtc is not null)
                {
                    existingItem.ScreeningReviewedAtUtc = source.ScreeningReviewedAtUtc;
                    existingItem.ScreeningPerformedBy = source.ScreeningPerformedBy;
                    existingItem.ScreeningSources = source.ScreeningSources;
                    existingItem.UpdatedAtUtc = DateTime.UtcNow;
                    existingItem.UpdatedBy = user;
                }
                if (screeningParty is not null && existingItem.ClientRelatedPartyId != screeningParty.Id)
                {
                    existingItem.ClientRelatedPartyId = screeningParty.Id;
                    existingItem.UpdatedAtUtc = DateTime.UtcNow;
                    existingItem.UpdatedBy = user;
                }
                continue;
            }

            var requirement = MatchRequirement(
                requirements, client.ClientCategory, source.RequirementEvidenceType, source.RequirementTitle);
            var item = new ClientEvidenceItem
            {
                ClientId = client.Id,
                ClientEvidenceRequirementId = requirement?.Id,
                EvidenceType = source.EvidenceType,
                Title = source.Title,
                SourcePath = mappedSourcePath,
                RelativePath = source.RelativePath,
                FileName = source.FileName,
                FileSha256 = source.FileSha256,
                FileSizeBytes = source.FileSizeBytes,
                FileLastWriteTimeUtc = source.FileLastWriteTimeUtc,
                ReceivedDate = source.ReceivedDate,
                VerifiedDate = source.VerifiedDate,
                ExpiryDate = source.ExpiryDate,
                Reviewer = source.Reviewer,
                ScreeningReviewDate = source.ScreeningReviewDate,
                ScreeningReviewedAtUtc = source.ScreeningReviewedAtUtc,
                ScreeningPerformedBy = source.ScreeningPerformedBy,
                ScreeningSources = source.ScreeningSources,
                ScreeningSubjectType = source.ScreeningSubjectType,
                ScreeningSubjectName = source.ScreeningSubjectName,
                ScreeningOutcome = source.ScreeningOutcome,
                ScreeningRiskSignal = source.ScreeningRiskSignal,
                ClientRelatedPartyId = screeningParty?.Id,
                EscalationRequired = source.EscalationRequired,
                Status = source.Status,
                OwnershipStatus = source.OwnershipStatus,
                OwnershipConfidence = source.OwnershipConfidence,
                OwnershipReason = source.OwnershipReason,
                OwnershipReviewedAtUtc = source.OwnershipReviewedAtUtc,
                OwnershipReviewedBy = source.OwnershipReviewedBy,
                SelectionStatus = source.SelectionStatus,
                SelectionConfidence = source.SelectionConfidence,
                SelectionReason = source.SelectionReason,
                SelectedAtUtc = source.SelectedAtUtc,
                SelectedBy = source.SelectedBy,
                VerificationPolicy = source.VerificationPolicy,
                Notes = source.Notes,
                CreatedAtUtc = source.CreatedAtUtc,
                UpdatedAtUtc = DateTime.UtcNow,
                UpdatedBy = user
            };
            db.ClientEvidenceItems.Add(item);
            evidenceByKey[key] = item;
        }
        await db.SaveChangesAsync(cancellationToken);

        foreach (var source in package.Evidence.Where(item => item.CoveredInvestments.Count > 0))
        {
            if (!evidenceByKey.TryGetValue(source.EvidenceKey, out var evidenceItem))
            {
                continue;
            }

            var existingLinks = await db.ClientEvidenceInvestmentLinks
                .Where(link => link.ClientEvidenceItemId == evidenceItem.Id)
                .ToListAsync(cancellationToken);
            db.ClientEvidenceInvestmentLinks.RemoveRange(existingLinks);
            foreach (var accountReference in source.CoveredInvestments)
            {
                var account = MatchInvestmentAccount(
                    client.InvestmentAccounts,
                    accountReference.LegacyInvestmentAccountId,
                    accountReference.AccountNumber,
                    accountReference.Administrator,
                    accountReference.InvestmentDate,
                    accountReference.ProductName,
                    accountReference.FundName)
                    ?? throw new InvalidOperationException(
                        $"Source-of-funds investment '{accountReference.AccountNumber ?? accountReference.LegacyInvestmentAccountId?.ToString() ?? "unknown"}' could not be matched uniquely on live.");
                db.ClientEvidenceInvestmentLinks.Add(new ClientEvidenceInvestmentLink
                {
                    ClientEvidenceItemId = evidenceItem.Id,
                    ClientInvestmentAccountId = account.Id,
                    LinkedAtUtc = DateTime.UtcNow,
                    LinkedBy = user
                });
            }
        }
        await db.SaveChangesAsync(cancellationToken);

        foreach (var sourceParty in package.RelatedParties)
        {
            var party = partyByKey[sourceParty.PartyKey];
            foreach (var sourceLink in sourceParty.EvidenceLinks)
            {
                if (!evidenceByKey.TryGetValue(sourceLink.EvidenceKey, out var linkedEvidence))
                {
                    throw new InvalidOperationException(
                        $"Related-party evidence '{sourceLink.EvidenceKey}' is missing from the package import.");
                }
                var exists = await db.ClientRelatedPartyEvidenceLinks.AnyAsync(link =>
                    link.ClientRelatedPartyId == party.Id &&
                    link.ClientEvidenceItemId == linkedEvidence.Id &&
                    link.Purpose == sourceLink.Purpose, cancellationToken);
                if (!exists)
                {
                    db.ClientRelatedPartyEvidenceLinks.Add(new ClientRelatedPartyEvidenceLink
                    {
                        ClientRelatedPartyId = party.Id,
                        ClientEvidenceItemId = linkedEvidence.Id,
                        Purpose = sourceLink.Purpose,
                        LinkedAtUtc = sourceLink.LinkedAtUtc,
                        LinkedBy = sourceLink.LinkedBy
                    });
                }
            }
        }
        db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
        {
            EntityType = nameof(ClientEntityProfile),
            EntityId = client.EntityProfile?.Id ?? client.Id,
            Action = "EntityOwnershipImported",
            NewValueJson = JsonSerializer.Serialize(new
            {
                RelatedPartyCount = package.RelatedParties.Count,
                EvidenceLinkCount = package.RelatedParties.Sum(party => party.EvidenceLinks.Count),
                SourcePackageId = package.PackageId
            }),
            UserName = user,
            Reason = reason
        });

        foreach (var source in package.Exceptions)
        {
            var requirement = MatchRequirement(
                requirements, client.ClientCategory, source.RequirementEvidenceType, source.RequirementTitle);
            if (requirement is null)
            {
                throw new InvalidOperationException(
                    $"Evidence requirement '{source.RequirementTitle}' is missing on live.");
            }
            var exists = await db.ClientEvidenceExceptions.AnyAsync(item =>
                item.ClientId == client.Id &&
                item.ClientEvidenceRequirementId == requirement.Id &&
                item.IsActive, cancellationToken);
            if (!exists)
            {
                db.ClientEvidenceExceptions.Add(new ClientEvidenceException
                {
                    ClientId = client.Id,
                    ClientEvidenceRequirementId = requirement.Id,
                    Reason = source.Reason,
                    ApprovedBy = source.ApprovedBy,
                    ApprovedAtUtc = source.ApprovedAtUtc,
                    ReviewDate = source.ReviewDate,
                    IsActive = source.IsActive
                });
            }
        }

        foreach (var source in package.VerificationItems)
        {
            var exists = await db.ClientVerificationItems.AnyAsync(item =>
                item.ClientId == client.Id &&
                item.FieldCode == source.FieldCode &&
                item.SourceReference == source.SourceReference &&
                item.Status == source.Status, cancellationToken);
            if (!exists)
            {
                db.ClientVerificationItems.Add(new ClientVerificationItem
                {
                    ClientId = client.Id,
                    FieldCode = source.FieldCode,
                    FieldLabel = source.FieldLabel,
                    ChangeType = source.ChangeType,
                    ExistingValue = source.ExistingValue,
                    ProposedValue = source.ProposedValue,
                    SourceReference = source.SourceReference,
                    Recommendation = source.Recommendation,
                    Status = source.Status,
                    IsBlocking = source.IsBlocking,
                    CreatedAtUtc = source.CreatedAtUtc,
                    CreatedBy = source.CreatedBy,
                    DecidedAtUtc = source.DecidedAtUtc,
                    DecidedBy = source.DecidedBy,
                    DecisionReason = source.DecisionReason,
                    AppliedAtUtc = source.AppliedAtUtc,
                    AppliedBy = source.AppliedBy
                });
            }
        }

        await db.SaveChangesAsync(cancellationToken);
        await InvestmentFundingTransfer.InspectAsync(db, package, preview.Warnings, user, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        if (package.Assessment is null)
        {
            await ImportBraRiskAsync(package, client.Id, evidenceByKey, user, reason, cancellationToken);
            var onboardingReceipt = await ClientOnboardingTransfer.ApplyAsync(db, client, package, evidenceByKey, user, reason, cancellationToken);
            var partialIncomingDirectory = Path.Combine(StorageRoot, "incoming");
            Directory.CreateDirectory(partialIncomingDirectory);
            var partialFileName = BuildPackageFileName(client.Id, client.KanaanId,
                client.SurnameOrEntityName, package.CreatedAtUtc, package.PackageId);
            var partialStoragePath = Path.Combine(partialIncomingDirectory, partialFileName);
            await File.WriteAllBytesAsync(partialStoragePath, encryptedPackage, cancellationToken);
            var partialRecord = new ClientReviewTransferRecord
            {
                PackageId = package.PackageId,
                Direction = ClientReviewTransferDirections.Incoming,
                ContentSha256 = preview.ContentSha256,
                ClientId = client.Id,
                Status = ClientReviewTransferStatuses.Applied,
                FileName = partialFileName,
                StoragePath = partialStoragePath,
                SummaryJson = JsonSerializer.Serialize(PackageSummary(package, onboardingReceipt: onboardingReceipt), JsonOptions),
                AppliedAtUtc = DateTime.UtcNow,
                AppliedBy = user
            };
            db.ClientReviewTransferRecords.Add(partialRecord);
            await db.SaveChangesAsync(cancellationToken);
            db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
            {
                EntityType = nameof(ClientReviewTransferRecord),
                EntityId = checked((int)partialRecord.Id),
                Action = "PartialClientReviewPackageApplied",
                NewValueJson = partialRecord.SummaryJson,
                UserName = user,
                Reason = reason
            });
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new ClientReviewImportResult(package.PackageId, client.Id,
                client.DisplayName, null, preview.NewEvidenceCount, partialFileName, partialStoragePath);
        }
        var readiness = await new ClientEvidenceReadinessService(db).LoadClientReadinessAsync(client.Id);
        if (!IsPartialReview(package) && !readiness.IsReadyForRiskAssessment)
        {
            throw new InvalidOperationException(
                $"The imported client review is not evidence-ready on live; {readiness.BlockedCount} blocking item(s) remain.");
        }
        var investmentReadiness = await new InvestmentReconciliationService(db)
            .LoadClientReviewAsync(client.Id, cancellationToken);
        if (!IsPartialReview(package) && !investmentReadiness.IsComplete)
        {
            var blockerCount = investmentReadiness.Accounts.Count(item => !item.IsVerified) +
                               investmentReadiness.UnmatchedIssues.Count;
            throw new InvalidOperationException(
                $"The imported investment reconciliation is incomplete on live; {blockerCount} item(s) remain.");
        }
        var blockingVerificationCount = await db.ClientVerificationItems.CountAsync(item =>
            item.ClientId == client.Id &&
            item.Status == ClientVerificationStatuses.Pending &&
            item.IsBlocking, cancellationToken);
        if (!IsPartialReview(package) && blockingVerificationCount > 0)
        {
            throw new InvalidOperationException(
                $"The imported client review has {blockingVerificationCount} blocking verification item(s) on live.");
        }

        ClientRiskAssessment? supersededAssessment = null;
        string? supersededAssessmentOldStatus = null;
        if (preview.SupersededAssessmentId.HasValue)
        {
            supersededAssessment = await db.ClientRiskAssessments.SingleOrDefaultAsync(item =>
                item.Id == preview.SupersededAssessmentId.Value &&
                item.ClientId == client.Id &&
                item.Status != ClientRiskAssessmentStatuses.Superseded,
                cancellationToken) ?? throw new InvalidOperationException(
                    "The assessment selected for package reconciliation changed before the import could be applied.");
            supersededAssessmentOldStatus = supersededAssessment.Status;
            supersededAssessment.Status = ClientRiskAssessmentStatuses.Superseded;
            supersededAssessment.UpdatedAtUtc = DateTime.UtcNow;
        }

        var assessment = new ClientRiskAssessment
        {
            ClientId = client.Id,
            RiskMethodologyVersionId = methodology!.Id,
            PreviousAssessmentId = supersededAssessment?.Id,
            Status = package.Assessment.Status,
            CalculatedScore = package.Assessment.CalculatedScore,
            CalculatedRating = package.Assessment.CalculatedRating,
            FinalRating = package.Assessment.FinalRating,
            IsOverride = package.Assessment.IsOverride,
            OverrideReason = package.Assessment.OverrideReason,
            HasPepExposure = package.Assessment.HasPepExposure,
            HasSanctionsConcern = package.Assessment.HasSanctionsConcern,
            HasAdverseInformation = package.Assessment.HasAdverseInformation,
            RequiresEdd = package.Assessment.RequiresEdd,
            StandardControlsApplied = package.Assessment.StandardControlsApplied,
            Narrative = package.Assessment.Narrative,
            EffectiveDate = package.Assessment.EffectiveDate,
            NextReviewDate = package.Assessment.NextReviewDate,
            CreatedAtUtc = package.Assessment.CreatedAtUtc,
            UpdatedAtUtc = DateTime.UtcNow,
            FinalisedAtUtc = package.Assessment.FinalisedAtUtc,
            ApprovedAtUtc = package.Assessment.ApprovedAtUtc,
            ReviewTriggerType = package.Assessment.ReviewTriggerType,
            ReviewTriggerReason = package.Assessment.ReviewTriggerReason,
            ReviewTriggeredAtUtc = package.Assessment.ReviewTriggeredAtUtc,
            PreparedBy = package.Assessment.PreparedBy,
            FinalisedBy = package.Assessment.FinalisedBy,
            ReviewTriggeredBy = package.Assessment.ReviewTriggeredBy,
            SnapshotJson = package.Assessment.SnapshotJson
        };
        foreach (var source in package.Assessment.Responses)
        {
            var factor = methodology.Factors.Single(item =>
                item.Code.Equals(source.FactorCode, StringComparison.OrdinalIgnoreCase));
            var option = factor.Options.Single(item =>
                item.Code.Equals(source.OptionCode, StringComparison.OrdinalIgnoreCase));
            evidenceByKey.TryGetValue(source.EvidenceKey ?? "", out var evidence);
            assessment.Responses.Add(new ClientRiskAssessmentResponse
            {
                RiskFactorDefinitionId = factor.Id,
                RiskFactorOptionId = option.Id,
                ClientEvidenceItemId = evidence?.Id,
                Score = source.Score,
                WeightedScore = source.WeightedScore,
                Explanation = source.Explanation,
                ConfirmedAtUtc = source.ConfirmedAtUtc,
                ConfirmedBy = source.ConfirmedBy
            });
        }
        foreach (var source in package.Assessment.Approvals)
        {
            assessment.Approvals.Add(new ClientRiskAssessmentApproval
            {
                Approver = source.Approver,
                Decision = source.Decision,
                Reason = source.Reason,
                DecidedAtUtc = source.DecidedAtUtc
            });
        }
        db.ClientRiskAssessments.Add(assessment);
        await db.SaveChangesAsync(cancellationToken);
        await ImportBraRiskAsync(package, client.Id, evidenceByKey, user, reason, cancellationToken);
        var completedOnboardingReceipt = await ClientOnboardingTransfer.ApplyAsync(db, client, package, evidenceByKey, user, reason, cancellationToken);
        if (supersededAssessment is not null)
        {
            db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
            {
                EntityType = nameof(ClientRiskAssessment),
                EntityId = supersededAssessment.Id,
                Action = "ClientRiskAssessmentSupersededByReviewImport",
                OldValueJson = JsonSerializer.Serialize(new
                {
                    Status = supersededAssessmentOldStatus,
                    PreviousPackageId = preview.SupersededPackageId
                }),
                NewValueJson = JsonSerializer.Serialize(new
                {
                    supersededAssessment.Status,
                    ReplacementAssessmentId = assessment.Id,
                    SourcePackageId = package.PackageId
                }),
                UserName = user,
                Reason = reason
            });
        }

        var incomingDirectory = Path.Combine(StorageRoot, "incoming");
        Directory.CreateDirectory(incomingDirectory);
        var fileName = BuildPackageFileName(
            client.Id,
            client.KanaanId,
            client.SurnameOrEntityName,
            package.CreatedAtUtc,
            package.PackageId);
        var storagePath = Path.Combine(incomingDirectory, fileName);
        await File.WriteAllBytesAsync(storagePath, encryptedPackage, cancellationToken);
        var record = new ClientReviewTransferRecord
        {
            PackageId = package.PackageId,
            Direction = ClientReviewTransferDirections.Incoming,
            ContentSha256 = preview.ContentSha256,
            ClientId = client.Id,
            Status = ClientReviewTransferStatuses.Applied,
            FileName = fileName,
            StoragePath = storagePath,
            SummaryJson = JsonSerializer.Serialize(
                PackageSummary(package, assessment.Id, supersededAssessment?.Id, completedOnboardingReceipt), JsonOptions),
            AppliedAtUtc = DateTime.UtcNow,
            AppliedBy = user
        };
        db.ClientReviewTransferRecords.Add(record);
        await db.SaveChangesAsync(cancellationToken);
        db.ComplianceAuditEvents.Add(new ComplianceAuditEvent
        {
            EntityType = nameof(ClientReviewTransferRecord),
            EntityId = checked((int)record.Id),
            Action = "ClientReviewPackageApplied",
            NewValueJson = record.SummaryJson,
            UserName = user,
            Reason = reason
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new ClientReviewImportResult(
            package.PackageId, client.Id, client.DisplayName, assessment.Id,
            preview.NewEvidenceCount, fileName, storagePath);
    }

    private async Task ImportBraRiskAsync(ClientReviewPackage package, int clientId,
        IReadOnlyDictionary<string, ClientEvidenceItem> evidenceByKey, string user, string reason, CancellationToken cancellationToken)
    {
        if (package.BraRiskReport is not { } sourceBra) return;
        foreach (var control in sourceBra.Content.Scenarios.SelectMany(item => item.Evidence))
            control.EvidenceItemId = evidenceByKey[control.EvidenceKey].Id;
        var imported = new ClientBraRiskReport { ClientId = clientId, BraReference = sourceBra.BraReference, MethodVersion = sourceBra.MethodVersion,
            SourceContentHash = sourceBra.SourceContentHash, PerformedBy = sourceBra.PerformedBy, RecordedBy = sourceBra.RecordedBy,
            RecordedAtUtc = sourceBra.RecordedAtUtc, ContentJson = JsonSerializer.Serialize(sourceBra.Content), ImportPackageId = package.PackageId };
        db.ClientBraRiskReports.Add(imported);
        await db.SaveChangesAsync(cancellationToken);
        db.ComplianceAuditEvents.Add(new() { EntityType = nameof(ClientBraRiskReport), EntityId = imported.Id,
            Action = "SourceBraClientRiskImported", UserName = user, Reason = reason,
            NewValueJson = JsonSerializer.Serialize(new { imported.Id, imported.ImportPackageId, imported.PerformedBy }) });
    }

    private static ClientReviewPackage BuildPackage(
        Client client,
        ClientRiskAssessment? assessment,
        string exportedBy,
        string reason,
        string? clientFolderOverride = null)
    {
        var partyKeys = client.RelatedParties.ToDictionary(
            party => party.Id,
            party => $"party:{party.Id}");
        var relatedPartyEvidenceIds = client.RelatedParties
            .SelectMany(party => party.EvidenceLinks)
            .Select(link => link.ClientEvidenceItemId)
            .ToHashSet();
        var evidence = client.EvidenceItems
            .Where(item =>
                item.VerifiedDate.HasValue &&
                item.Status == ClientEvidenceStatuses.Verified &&
                item.OwnershipStatus == ClientEvidenceOwnershipStatuses.Confirmed &&
                (item.SelectionStatus == ClientEvidenceSelectionStatuses.Current ||
                 item.InvestmentLinks.Count > 0 ||
                 item.ClientRelatedPartyId.HasValue ||
                 relatedPartyEvidenceIds.Contains(item.Id) ||
                 item.EvidenceType is "PepPip" or "SanctionsTfs" or "AdverseInformation"))
            .OrderBy(item => item.EvidenceType)
            .ThenBy(item => item.FileName)
            .Select(item => new ClientReviewEvidencePackage
            {
                EvidenceKey = EvidenceKey(item),
                RelatedPartyKey = item.ClientRelatedPartyId.HasValue &&
                    partyKeys.TryGetValue(item.ClientRelatedPartyId.Value, out var partyKey)
                        ? partyKey
                        : null,
                RequirementEvidenceType = item.Requirement?.EvidenceType,
                RequirementTitle = item.Requirement?.Title,
                EvidenceType = item.EvidenceType,
                Title = item.Title,
                SourcePath = item.SourcePath,
                RelativePath = item.RelativePath,
                FileName = item.FileName,
                FileSha256 = item.FileSha256,
                FileSizeBytes = item.FileSizeBytes,
                FileLastWriteTimeUtc = item.FileLastWriteTimeUtc,
                ReceivedDate = item.ReceivedDate,
                VerifiedDate = item.VerifiedDate,
                ExpiryDate = item.ExpiryDate,
                Reviewer = item.Reviewer,
                ScreeningReviewDate = item.ScreeningReviewDate,
                ScreeningReviewedAtUtc = item.ScreeningReviewedAtUtc,
                ScreeningPerformedBy = item.ScreeningPerformedBy,
                ScreeningSources = item.ScreeningSources,
                ScreeningSubjectType = item.ScreeningSubjectType,
                ScreeningSubjectName = item.ScreeningSubjectName,
                ScreeningOutcome = item.ScreeningOutcome,
                ScreeningRiskSignal = item.ScreeningRiskSignal,
                EscalationRequired = item.EscalationRequired,
                Status = item.Status,
                OwnershipStatus = item.OwnershipStatus,
                OwnershipConfidence = item.OwnershipConfidence,
                OwnershipReason = item.OwnershipReason,
                OwnershipReviewedAtUtc = item.OwnershipReviewedAtUtc,
                OwnershipReviewedBy = item.OwnershipReviewedBy,
                SelectionStatus = item.SelectionStatus,
                SelectionConfidence = item.SelectionConfidence,
                SelectionReason = item.SelectionReason,
                SelectedAtUtc = item.SelectedAtUtc,
                SelectedBy = item.SelectedBy,
                VerificationPolicy = item.VerificationPolicy,
                Notes = item.Notes,
                CreatedAtUtc = item.CreatedAtUtc,
                CoveredInvestments = item.InvestmentLinks.Select(link => new ClientReviewEvidenceInvestmentPackage
                {
                    LegacyInvestmentAccountId = link.InvestmentAccount.LegacyInvestmentAccountId,
                    AccountNumber = link.InvestmentAccount.AccountNumber,
                    Administrator = link.InvestmentAccount.Administrator,
                    InvestmentDate = link.InvestmentAccount.InvestmentDate,
                    ProductName = link.InvestmentAccount.ProductName,
                    FundName = link.InvestmentAccount.FundName
                }).ToList()
            })
            .ToList();

        return new ClientReviewPackage
        {
            FormatVersion = PackageVersion,
            PackageId = Guid.NewGuid().ToString("D"),
            CreatedAtUtc = DateTime.UtcNow,
            ExportedBy = exportedBy,
            ExportReason = reason,
            SourceEnvironment = Environment.MachineName,
            Client = new ClientReviewClientPackage
            {
                LegacyClientId = client.LegacyClientId,
                KanaanId = client.KanaanId,
                DisplayName = client.DisplayName,
                ClientFolder = clientFolderOverride ?? client.ClientFolder,
                ClientCategory = client.ClientCategory,
                RequiresClientAcceptance = client.RequiresClientAcceptance,
                ClientCategorySource = client.ClientCategorySource,
                ClientCategoryReason = client.ClientCategoryReason,
                ClientCategoryUpdatedAtUtc = client.ClientCategoryUpdatedAtUtc,
                ClientCategoryUpdatedBy = client.ClientCategoryUpdatedBy,
                LifecycleStatus = client.LifecycleStatus,
                LifecycleReason = client.LifecycleReason,
                LifecycleReviewedAtUtc = client.LifecycleReviewedAtUtc,
                LifecycleReviewedBy = client.LifecycleReviewedBy
            },
            EntityProfile = client.EntityProfile is null ? null : new ClientReviewEntityProfilePackage
            {
                LegalForm = client.EntityProfile.LegalForm,
                RegistrationNumber = client.EntityProfile.RegistrationNumber,
                RegistrationCountry = client.EntityProfile.RegistrationCountry,
                EstablishmentDate = client.EntityProfile.EstablishmentDate,
                NatureOfBusinessOrPurpose = client.EntityProfile.NatureOfBusinessOrPurpose,
                OwnershipReviewStatus = client.EntityProfile.OwnershipReviewStatus,
                ControlConclusion = client.EntityProfile.ControlConclusion,
                ControlConclusionReason = client.EntityProfile.ControlConclusionReason,
                OwnershipReviewedAtUtc = client.EntityProfile.OwnershipReviewedAtUtc,
                OwnershipReviewedBy = client.EntityProfile.OwnershipReviewedBy,
                NextOwnershipReviewDate = client.EntityProfile.NextOwnershipReviewDate
            },
            RelatedParties = client.RelatedParties
                .OrderBy(party => party.Id)
                .Select(party => new ClientReviewRelatedPartyPackage
                {
                    PartyKey = partyKeys[party.Id],
                    PartyType = party.PartyType,
                    DisplayName = party.DisplayName,
                    SouthAfricanIdNumber = party.SouthAfricanIdNumber,
                    PassportNumber = party.PassportNumber,
                    PassportCountry = party.PassportCountry,
                    RegistrationNumber = party.RegistrationNumber,
                    BirthDate = party.BirthDate,
                    Nationality = party.Nationality,
                    CountryOfResidence = party.CountryOfResidence,
                    OwnershipPercent = party.OwnershipPercent,
                    ControlBasis = party.ControlBasis,
                    AuthorityBasis = party.AuthorityBasis,
                    EffectiveFrom = party.EffectiveFrom,
                    EffectiveTo = party.EffectiveTo,
                    IsActive = party.IsActive,
                    Notes = party.Notes,
                    Roles = party.Roles.Select(role => role.RoleCode).OrderBy(role => role).ToList(),
                    EvidenceLinks = party.EvidenceLinks.Select(link => new ClientReviewRelatedPartyEvidenceLinkPackage
                    {
                        EvidenceKey = EvidenceKey(link.EvidenceItem),
                        Purpose = link.Purpose,
                        LinkedAtUtc = link.LinkedAtUtc,
                        LinkedBy = link.LinkedBy
                    }).ToList()
                }).ToList(),
            Evidence = evidence,
            Exceptions = client.EvidenceExceptions
                .Where(item => item.IsActive)
                .Select(item => new ClientReviewExceptionPackage
                {
                    RequirementEvidenceType = item.Requirement.EvidenceType,
                    RequirementTitle = item.Requirement.Title,
                    Reason = item.Reason,
                    ApprovedBy = item.ApprovedBy,
                    ApprovedAtUtc = item.ApprovedAtUtc,
                    ReviewDate = item.ReviewDate,
                    IsActive = item.IsActive
                }).ToList(),
            VerificationItems = client.VerificationItems
                .Where(item => assessment is null ||
                    assessment.Status == ClientRiskAssessmentStatuses.Draft ||
                    item.Status != ClientVerificationStatuses.Pending)
                .Select(item => new ClientReviewVerificationPackage
                {
                    FieldCode = item.FieldCode,
                    FieldLabel = item.FieldLabel,
                    ChangeType = item.ChangeType,
                    ExistingValue = item.ExistingValue,
                    ProposedValue = item.ProposedValue,
                    SourceReference = item.SourceReference,
                    Recommendation = item.Recommendation,
                    Status = item.Status,
                    IsBlocking = item.IsBlocking,
                    CreatedAtUtc = item.CreatedAtUtc,
                    CreatedBy = item.CreatedBy,
                    DecidedAtUtc = item.DecidedAtUtc,
                    DecidedBy = item.DecidedBy,
                    DecisionReason = item.DecisionReason,
                    AppliedAtUtc = item.AppliedAtUtc,
                    AppliedBy = item.AppliedBy
                }).ToList(),
            InvestmentReconciliations = client.InvestmentAccounts
                .Select(account => new
                {
                    Account = account,
                    Valuations = ClientInvestmentStatusClassifier.MatchingValuations(account, client.FundValuations),
                    Review = client.InvestmentReconciliationReviews
                        .Where(review => review.ClientInvestmentAccountId == account.Id)
                        .OrderByDescending(review => review.ReviewedAtUtc)
                        .ThenByDescending(review => review.Id)
                        .FirstOrDefault()
                })
                .Select(entry => new
                {
                    entry.Account,
                    entry.Valuations,
                    Snapshot = InvestmentReconciliationService.CalculateSnapshot(entry.Account, entry.Valuations),
                    entry.Review
                })
                .Where(entry => entry.Review is not null &&
                    entry.Review.Outcome != ClientInvestmentReconciliationOutcomes.NeedsFollowUp &&
                    InvestmentReconciliationService.ReviewMatchesCurrentState(
                        entry.Review, entry.Account, entry.Valuations, entry.Snapshot))
                .Select(entry =>
                {
                    var related = entry.Review!.RelatedClientInvestmentAccountId.HasValue
                        ? entry.Review.RelatedInvestmentAccount ??
                          client.InvestmentAccounts.FirstOrDefault(account => account.Id == entry.Review.RelatedClientInvestmentAccountId.Value)
                        : null;
                    return new ClientReviewInvestmentReconciliationPackage
                    {
                        LegacyInvestmentAccountId = entry.Account.LegacyInvestmentAccountId,
                        AccountNumber = entry.Account.AccountNumber,
                        Administrator = entry.Account.Administrator,
                        InvestmentDate = entry.Account.InvestmentDate,
                        ProductName = entry.Account.ProductName,
                        ProductType = entry.Account.ProductType,
                        FundName = entry.Account.FundName,
                        TransactionCount = entry.Account.Transactions.Count(transaction => !transaction.IsDeleted),
                        CurrentValuations = entry.Review.Outcome == ClientInvestmentReconciliationOutcomes.Current &&
                                            !entry.Account.LegacyInvestmentAccountId.HasValue
                            ? entry.Valuations.Select(valuation => new ClientReviewCurrentValuationPackage
                            {
                                LegacyFundId = valuation.LegacyFundId,
                                ValuationDate = valuation.ValuationDate,
                                AmountZar = valuation.AmountZar,
                                AmountForeign = valuation.AmountForeign,
                                InvestmentUniqueNumber = valuation.InvestmentUniqueNumber,
                                Administrator = valuation.Administrator,
                                FundName = valuation.FundName,
                                ProductName = valuation.ProductName,
                                ProductType = valuation.ProductType
                            }).ToList() : [],
                        TransactionCorrections = entry.Account.Transactions
                            .Where(transaction => !transaction.IsDeleted && transaction.LegacyInvestmentHistoryId.HasValue)
                            .Select(transaction => new { Transaction = transaction, Original = ImportedTransactionDescription(transaction) })
                            .Where(item => item.Original is not null && item.Original != item.Transaction.Description)
                            .Select(item => new ClientReviewTransactionCorrectionPackage
                            {
                                LegacyInvestmentHistoryId = item.Transaction.LegacyInvestmentHistoryId!.Value,
                                OriginalDescription = item.Original,
                                CorrectedDescription = item.Transaction.Description
                            }).ToList(),
                        Outcome = entry.Review.Outcome,
                        SurrenderDate = entry.Account.SurrenderDate,
                        PortableSnapshotSha256 = CalculatePortableInvestmentSnapshot(
                            entry.Account, entry.Valuations),
                        RelatedLegacyInvestmentAccountId = related?.LegacyInvestmentAccountId,
                        RelatedAccountNumber = related?.AccountNumber,
                        RelatedAdministrator = related?.Administrator,
                        RelatedInvestmentDate = related?.InvestmentDate,
                        RelatedProductName = related?.ProductName,
                        RelatedFundName = related?.FundName,
                        RelatedClientLegacyId = related?.Client.LegacyClientId,
                        RelatedClientKanaanId = related?.Client.KanaanId,
                        EvidenceReference = entry.Review.EvidenceReference,
                        Reason = entry.Review.Reason,
                        ReviewedAtUtc = entry.Review.ReviewedAtUtc,
                        ReviewedBy = entry.Review.ReviewedBy
                    };
                }).ToList(),
            Assessment = assessment is null ? null : new ClientReviewAssessmentPackage
            {
                MethodologyName = assessment.MethodologyVersion!.Name,
                MethodologyVersionLabel = assessment.MethodologyVersion.VersionLabel,
                MethodologyStatus = assessment.MethodologyVersion.Status,
                Status = assessment.Status,
                CalculatedScore = assessment.CalculatedScore,
                CalculatedRating = assessment.CalculatedRating,
                FinalRating = assessment.FinalRating,
                IsOverride = assessment.IsOverride,
                OverrideReason = assessment.OverrideReason,
                HasPepExposure = assessment.HasPepExposure,
                HasSanctionsConcern = assessment.HasSanctionsConcern,
                HasAdverseInformation = assessment.HasAdverseInformation,
                RequiresEdd = assessment.RequiresEdd,
                StandardControlsApplied = assessment.StandardControlsApplied,
                Narrative = assessment.Narrative,
                EffectiveDate = assessment.EffectiveDate,
                NextReviewDate = assessment.NextReviewDate,
                CreatedAtUtc = assessment.CreatedAtUtc,
                FinalisedAtUtc = assessment.FinalisedAtUtc,
                ApprovedAtUtc = assessment.ApprovedAtUtc,
                ReviewTriggerType = assessment.ReviewTriggerType,
                ReviewTriggerReason = assessment.ReviewTriggerReason,
                ReviewTriggeredAtUtc = assessment.ReviewTriggeredAtUtc,
                PreparedBy = assessment.PreparedBy,
                FinalisedBy = assessment.FinalisedBy,
                ReviewTriggeredBy = assessment.ReviewTriggeredBy,
                SnapshotJson = assessment.SnapshotJson,
                Responses = assessment.Responses
                    .OrderBy(item => item.FactorDefinition!.SortOrder)
                    .Select(item => new ClientReviewResponsePackage
                    {
                        FactorCode = item.FactorDefinition!.Code,
                        OptionCode = item.SelectedOption!.Code,
                        EvidenceKey = item.EvidenceItem is null ||
                            !evidence.Any(source => source.EvidenceKey == EvidenceKey(item.EvidenceItem))
                            ? null
                            : EvidenceKey(item.EvidenceItem),
                        Score = item.Score,
                        WeightedScore = item.WeightedScore,
                        Explanation = item.Explanation,
                        ConfirmedAtUtc = item.ConfirmedAtUtc,
                        ConfirmedBy = item.ConfirmedBy
                    }).ToList(),
                Approvals = assessment.Approvals.Select(item => new ClientReviewApprovalPackage
                {
                    Approver = item.Approver,
                    Decision = item.Decision,
                    Reason = item.Reason,
                    DecidedAtUtc = item.DecidedAtUtc
                }).ToList()
            }
        };
    }

    private async Task<Client?> ResolveClientAsync(
        ClientReviewClientPackage source,
        CancellationToken cancellationToken)
    {
        Client? match;
        if (source.LegacyClientId.HasValue)
        {
            match = await db.Clients.AsNoTracking().SingleOrDefaultAsync(
                item => item.LegacyClientId == source.LegacyClientId.Value,
                cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(source.KanaanId))
        {
            var matches = await db.Clients.AsNoTracking()
                .Where(item => item.KanaanId == source.KanaanId)
                .Take(2)
                .ToListAsync(cancellationToken);
            match = matches.Count == 1 ? matches[0] : null;
        }
        else
        {
            match = null;
        }
        if (match is null) return null;
        if (source.LegacyClientId.HasValue && match.LegacyClientId != source.LegacyClientId ||
            !string.IsNullOrWhiteSpace(source.KanaanId) &&
            !string.Equals(match.KanaanId, source.KanaanId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        return match;
    }

    private async Task<AssessmentReconciliationDecision> EvaluateAssessmentReconciliationAsync(
        int clientId,
        IReadOnlyList<ClientRiskAssessment> activeAssessments,
        ClientReviewPackage incomingPackage,
        CancellationToken cancellationToken)
    {
        const string defaultConflict =
            "The live client already has an assessment in progress or a current assessment. " +
            "The transfer will not overwrite live work that cannot be linked to an earlier imported package.";
        if (activeAssessments.Count != 1 ||
            activeAssessments[0].Status is not (ClientRiskAssessmentStatuses.Finalised or ClientRiskAssessmentStatuses.Approved))
        {
            return new(false, null, null, defaultConflict);
        }

        var assessment = activeAssessments[0];
        var currentFingerprint = AssessmentFingerprint(assessment);
        var records = await db.ClientReviewTransferRecords.AsNoTracking()
            .Where(record => record.ClientId == clientId &&
                record.Direction == ClientReviewTransferDirections.Incoming &&
                record.Status == ClientReviewTransferStatuses.Applied)
            .OrderByDescending(record => record.AppliedAtUtc)
            .ThenByDescending(record => record.Id)
            .ToListAsync(cancellationToken);

        foreach (var record in records)
        {
            ClientReviewTransferPackageSummary? summary;
            try
            {
                summary = JsonSerializer.Deserialize<ClientReviewTransferPackageSummary>(record.SummaryJson, JsonOptions);
            }
            catch (JsonException)
            {
                continue;
            }
            if (summary is null)
            {
                continue;
            }

            var isLinked = summary.ImportedAssessmentId == assessment.Id;
            if (!isLinked && summary.ImportedAssessmentId is null)
            {
                isLinked = LegacyImportedAssessmentMatches(assessment, record, summary);
            }
            if (!isLinked)
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(summary.AssessmentFingerprint) &&
                !string.Equals(summary.AssessmentFingerprint, currentFingerprint, StringComparison.OrdinalIgnoreCase))
            {
                return new(false, null, null,
                    "The live assessment was imported previously but has since changed on live. Reconcile those changes manually before importing a replacement package.");
            }
            if (incomingPackage.CreatedAtUtc <= summary.CreatedAtUtc)
            {
                return new(false, null, null,
                    "The package is not newer than the assessment package already applied on live.");
            }

            return new(true, assessment.Id, record.PackageId,
                $"The current live assessment came from package {record.PackageId}. It will be superseded by this newer package after the reviewed data is reconciled.");
        }

        return new(false, null, null, defaultConflict);
    }

    private static bool LegacyImportedAssessmentMatches(
        ClientRiskAssessment assessment,
        ClientReviewTransferRecord record,
        ClientReviewTransferPackageSummary summary)
    {
        if (!record.AppliedAtUtc.HasValue ||
            Math.Abs((record.AppliedAtUtc.Value - assessment.UpdatedAtUtc).TotalMinutes) > 10)
        {
            return false;
        }
        return string.Equals(summary.MethodologyName, assessment.MethodologyVersion?.Name, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(summary.MethodologyVersionLabel, assessment.MethodologyVersion?.VersionLabel, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(summary.Status, assessment.Status, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(summary.FinalRating, assessment.FinalRating, StringComparison.OrdinalIgnoreCase) &&
            summary.EffectiveDate == assessment.EffectiveDate;
    }

    private static string AssessmentFingerprint(ClientReviewAssessmentPackage assessment) =>
        HashJson(new
        {
            assessment.MethodologyName,
            assessment.MethodologyVersionLabel,
            assessment.Status,
            assessment.CalculatedScore,
            assessment.CalculatedRating,
            assessment.FinalRating,
            assessment.IsOverride,
            assessment.OverrideReason,
            assessment.HasPepExposure,
            assessment.HasSanctionsConcern,
            assessment.HasAdverseInformation,
            assessment.RequiresEdd,
            assessment.StandardControlsApplied,
            assessment.Narrative,
            assessment.EffectiveDate,
            assessment.NextReviewDate,
            assessment.CreatedAtUtc,
            assessment.FinalisedAtUtc,
            assessment.ApprovedAtUtc,
            assessment.ReviewTriggerType,
            assessment.ReviewTriggerReason,
            assessment.ReviewTriggeredAtUtc,
            assessment.PreparedBy,
            assessment.FinalisedBy,
            assessment.ReviewTriggeredBy,
            assessment.SnapshotJson,
            Responses = assessment.Responses.OrderBy(item => item.FactorCode).Select(item => new
            {
                item.FactorCode,
                item.OptionCode,
                item.Score,
                item.WeightedScore,
                item.Explanation,
                item.ConfirmedAtUtc,
                item.ConfirmedBy
            }),
            Approvals = assessment.Approvals.OrderBy(item => item.Approver).ThenBy(item => item.DecidedAtUtc).Select(item => new
            {
                item.Approver,
                item.Decision,
                item.Reason,
                item.DecidedAtUtc
            })
        });

    private static string AssessmentFingerprint(ClientRiskAssessment assessment) =>
        HashJson(new
        {
            MethodologyName = assessment.MethodologyVersion?.Name,
            MethodologyVersionLabel = assessment.MethodologyVersion?.VersionLabel,
            assessment.Status,
            assessment.CalculatedScore,
            assessment.CalculatedRating,
            assessment.FinalRating,
            assessment.IsOverride,
            assessment.OverrideReason,
            assessment.HasPepExposure,
            assessment.HasSanctionsConcern,
            assessment.HasAdverseInformation,
            assessment.RequiresEdd,
            assessment.StandardControlsApplied,
            assessment.Narrative,
            assessment.EffectiveDate,
            assessment.NextReviewDate,
            assessment.CreatedAtUtc,
            assessment.FinalisedAtUtc,
            assessment.ApprovedAtUtc,
            assessment.ReviewTriggerType,
            assessment.ReviewTriggerReason,
            assessment.ReviewTriggeredAtUtc,
            assessment.PreparedBy,
            assessment.FinalisedBy,
            assessment.ReviewTriggeredBy,
            assessment.SnapshotJson,
            Responses = assessment.Responses.OrderBy(item => item.FactorDefinition!.Code).Select(item => new
            {
                FactorCode = item.FactorDefinition!.Code,
                OptionCode = item.SelectedOption!.Code,
                item.Score,
                item.WeightedScore,
                item.Explanation,
                item.ConfirmedAtUtc,
                item.ConfirmedBy
            }),
            Approvals = assessment.Approvals.OrderBy(item => item.Approver).ThenBy(item => item.DecidedAtUtc).Select(item => new
            {
                item.Approver,
                item.Decision,
                item.Reason,
                item.DecidedAtUtc
            })
        });

    private static string HashJson(object value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value, JsonOptions))).ToLowerInvariant();

    private async Task<string?> LoadActiveClientFolderRootAsync(CancellationToken cancellationToken) =>
        await db.ClientEvidenceScanRoots.AsNoTracking()
            .Where(root => root.IsActive)
            .OrderByDescending(root => root.Id)
            .Select(root => root.RootPath)
            .FirstOrDefaultAsync(cancellationToken);

    private async Task<List<ClientInvestmentAccount>> LoadLinkedInvestmentAccountsAsync(
        Client client,
        bool asNoTracking,
        CancellationToken cancellationToken)
    {
        var normalizedFolder = string.IsNullOrWhiteSpace(client.ClientFolder) ? null : client.ClientFolder.Trim();
        var query = db.ClientInvestmentAccounts
            .Include(account => account.Transactions)
            .Include(account => account.Client)
            .Where(account =>
                account.ClientId != client.Id &&
                ((!string.IsNullOrWhiteSpace(client.KanaanId) && account.Client.KanaanId == client.KanaanId) ||
                 (normalizedFolder != null && account.Client.ClientFolder == normalizedFolder)));
        if (asNoTracking)
        {
            query = query.AsNoTracking();
        }
        return await query.ToListAsync(cancellationToken);
    }

    private static IEnumerable<ClientInvestmentAccount> RelatedInvestmentCandidates(
        string outcome,
        IEnumerable<ClientInvestmentAccount> clientAccounts,
        IEnumerable<ClientInvestmentAccount> linkedAccounts)
    {
        return outcome is ClientInvestmentReconciliationOutcomes.Transferred or
            ClientInvestmentReconciliationOutcomes.WrongClientDuplicate or
            ClientInvestmentReconciliationOutcomes.DuplicateContinuation
            ? clientAccounts.Concat(linkedAccounts)
            : clientAccounts;
    }

    private async Task<ClientInvestmentAccount?> ResolveRelatedInvestmentAccountAsync(
        ClientReviewInvestmentReconciliationPackage source,
        IEnumerable<ClientInvestmentAccount> clientAccounts,
        IEnumerable<ClientInvestmentAccount> linkedAccounts,
        bool asNoTracking,
        CancellationToken cancellationToken)
    {
        var scoped = MatchInvestmentAccount(
            RelatedInvestmentCandidates(source.Outcome, clientAccounts, linkedAccounts),
            source.RelatedLegacyInvestmentAccountId,
            source.RelatedAccountNumber,
            source.RelatedAdministrator,
            source.RelatedInvestmentDate,
            source.RelatedProductName,
            source.RelatedFundName);
        if (scoped is not null && RelatedOwnerMatches(scoped, source))
        {
            return scoped;
        }

        if (source.Outcome is not (ClientInvestmentReconciliationOutcomes.Transferred or
            ClientInvestmentReconciliationOutcomes.WrongClientDuplicate or
            ClientInvestmentReconciliationOutcomes.DuplicateContinuation) ||
            !source.RelatedClientLegacyId.HasValue)
        {
            return null;
        }

        var query = db.ClientInvestmentAccounts
            .Include(account => account.Client)
            .Where(account => account.Client.LegacyClientId == source.RelatedClientLegacyId.Value);
        var ownerAccounts = asNoTracking
            ? await query.AsNoTracking().ToListAsync(cancellationToken)
            : await query.ToListAsync(cancellationToken);
        return MatchInvestmentAccount(
            ownerAccounts.Where(account => RelatedOwnerMatches(account, source)),
            source.RelatedLegacyInvestmentAccountId,
            source.RelatedAccountNumber,
            source.RelatedAdministrator,
            source.RelatedInvestmentDate,
            source.RelatedProductName,
            source.RelatedFundName);
    }

    private static bool RelatedOwnerMatches(
        ClientInvestmentAccount account,
        ClientReviewInvestmentReconciliationPackage source) =>
        (!source.RelatedClientLegacyId.HasValue ||
         account.Client.LegacyClientId == source.RelatedClientLegacyId.Value) &&
        (string.IsNullOrWhiteSpace(source.RelatedClientKanaanId) ||
         string.Equals(account.Client.KanaanId, source.RelatedClientKanaanId,
             StringComparison.OrdinalIgnoreCase));

    private static string RelatedInvestmentMatchError(ClientReviewInvestmentReconciliationPackage source) =>
        $"Related investment '{source.RelatedAccountNumber ?? source.RelatedLegacyInvestmentAccountId?.ToString() ?? "unknown"}' " +
        $"for '{source.AccountNumber}' could not be matched uniquely on live" +
        (source.RelatedClientLegacyId.HasValue
            ? $" under related client legacy ID {source.RelatedClientLegacyId.Value}."
            : ".");

    internal static string? MapClientFolderToLiveRoot(string? sourceFolder, string? liveRoot)
    {
        if (string.IsNullOrWhiteSpace(sourceFolder) || string.IsNullOrWhiteSpace(liveRoot))
        {
            return null;
        }
        var source = NormalizeWindowsPath(sourceFolder);
        var destinationRoot = NormalizeWindowsPath(liveRoot).TrimEnd('\\');
        var recognisedRoots = new[]
        {
            @"C:\Download\_kanaan\ClientsKanaan",
            @"E:\Userdata\Kanaan Trust\Clients",
            @"Z:\Userdata\Kanaan Trust\Clients",
            @"E:\Kanaan Trust\Clients\Clients",
            @"Z:\Kanaan Trust\Clients\Clients",
            @"E:\Kanaan Trust\Clients",
            @"Z:\Kanaan Trust\Clients",
            destinationRoot
        };
        foreach (var root in recognisedRoots
            .Select(NormalizeWindowsPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(root => root.Length))
        {
            if (!source.Equals(root, StringComparison.OrdinalIgnoreCase) &&
                !source.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var relative = source[root.Length..].TrimStart('\\');
            var segments = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Any(segment => segment is "." or ".."))
            {
                return null;
            }
            return segments.Length == 0
                ? destinationRoot
                : destinationRoot + "\\" + string.Join("\\", segments);
        }
        return null;
    }

    private static string? ResolveTransferClientFolder(Client client, string? activeClientFolderRoot)
    {
        var folderFromEvidence = InferClientFolderFromEvidence(client.EvidenceItems
            .Where(item => item.Status == ClientEvidenceStatuses.Verified &&
                           item.OwnershipStatus == ClientEvidenceOwnershipStatuses.Confirmed)
            .Select(item => item.SourcePath), activeClientFolderRoot);
        if (folderFromEvidence is not null)
        {
            return folderFromEvidence;
        }
        return MapClientFolderToLiveRoot(client.ClientFolder, activeClientFolderRoot);
    }

    internal static string? InferClientFolderFromEvidence(IEnumerable<string?> verifiedPaths, string? activeClientFolderRoot)
    {
        if (string.IsNullOrWhiteSpace(activeClientFolderRoot))
        {
            return null;
        }
        var root = NormalizeWindowsPath(activeClientFolderRoot).TrimEnd('\\');
        var candidateFolders = verifiedPaths
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(path => NormalizeWindowsPath(path!))
            .Where(path => path.StartsWith(root + "\\", StringComparison.OrdinalIgnoreCase))
            .Select(path =>
            {
                var relative = path[root.Length..].TrimStart('\\');
                var segments = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
                return segments.Length == 0 || segments.Any(segment => segment is "." or "..")
                    ? null
                    : root + "\\" + segments[0];
            })
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return candidateFolders.Count == 1 ? candidateFolders[0] : null;
    }

    private static string NormalizeWindowsPath(string path) =>
        path.Trim().Replace('/', '\\').TrimEnd('\\');

    private static bool IsPartialReview(ClientReviewPackage package) =>
        package.Assessment?.Status is not (ClientRiskAssessmentStatuses.Finalised or
            ClientRiskAssessmentStatuses.Approved);

    private ClientReviewPackage DecryptPackage(
        byte[] encrypted,
        string passphrase,
        out string contentSha256)
    {
        try
        {
            var plaintext = Decrypt(encrypted, passphrase);
            contentSha256 = Convert.ToHexString(SHA256.HashData(plaintext)).ToLowerInvariant();
            var package = JsonSerializer.Deserialize<ClientReviewPackage>(plaintext, JsonOptions)
                ?? throw new ValidationException("The package payload is empty.");
            if (string.IsNullOrWhiteSpace(package.PackageId) ||
                package.Client is null ||
                package.FormatVersion <= 2 && package.Assessment is null)
            {
                throw new ValidationException("The package payload is incomplete.");
            }
            package.RelatedParties ??= [];
            package.Evidence ??= [];
            package.Exceptions ??= [];
            package.VerificationItems ??= [];
            package.InvestmentReconciliations ??= [];
            foreach (var review in package.InvestmentReconciliations)
            {
                review.CurrentValuations ??= [];
                review.TransactionCorrections ??= [];
            }
            if (package.Assessment is not null)
            {
                package.Assessment.Responses ??= [];
                package.Assessment.Approvals ??= [];
            }
            foreach (var party in package.RelatedParties)
            {
                party.Roles ??= [];
                party.EvidenceLinks ??= [];
            }
            return package;
        }
        catch (CryptographicException)
        {
            throw new ValidationException(
                "The package could not be decrypted. Check the passphrase and package integrity.");
        }
        catch (JsonException)
        {
            throw new ValidationException("The decrypted package is not valid KCAS review data.");
        }
        catch (EndOfStreamException)
        {
            throw new ValidationException("The encrypted package is truncated or invalid.");
        }
        catch (IOException)
        {
            throw new ValidationException("The encrypted package could not be read.");
        }
    }

    internal static byte[] Encrypt(byte[] plaintext, string passphrase)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(
            passphrase, salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(key, 16))
        {
            aes.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.UTF8.GetBytes(PackageMagic));
        }
        CryptographicOperations.ZeroMemory(key);

        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(PackageMagic);
        writer.Write(Pbkdf2Iterations);
        writer.Write(salt.Length);
        writer.Write(salt);
        writer.Write(nonce.Length);
        writer.Write(nonce);
        writer.Write(tag.Length);
        writer.Write(tag);
        writer.Write(ciphertext.Length);
        writer.Write(ciphertext);
        return stream.ToArray();
    }

    internal static byte[] Decrypt(byte[] encrypted, string passphrase)
    {
        using var stream = new MemoryStream(encrypted);
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        if (reader.ReadString() != PackageMagic)
        {
            throw new ValidationException("This is not a KCAS client review package.");
        }
        var iterations = reader.ReadInt32();
        if (iterations < 100_000 || iterations > 1_000_000)
        {
            throw new ValidationException("The package encryption parameters are invalid.");
        }
        var salt = ReadExact(reader, 16, "salt");
        var nonce = ReadExact(reader, 12, "nonce");
        var tag = ReadExact(reader, 16, "authentication tag");
        var ciphertextLength = reader.ReadInt32();
        if (ciphertextLength < 1 || ciphertextLength > 25 * 1024 * 1024 ||
            ciphertextLength > stream.Length - stream.Position)
        {
            throw new ValidationException("The package payload length is invalid.");
        }
        var ciphertext = reader.ReadBytes(ciphertextLength);
        var plaintext = new byte[ciphertext.Length];
        var key = Rfc2898DeriveBytes.Pbkdf2(
            passphrase, salt, iterations, HashAlgorithmName.SHA256, 32);
        using (var aes = new AesGcm(key, 16))
        {
            aes.Decrypt(nonce, ciphertext, tag, plaintext, Encoding.UTF8.GetBytes(PackageMagic));
        }
        CryptographicOperations.ZeroMemory(key);
        return plaintext;
    }

    private static byte[] ReadExact(BinaryReader reader, int expectedLength, string label)
    {
        if (reader.ReadInt32() != expectedLength)
        {
            throw new ValidationException($"The package {label} is invalid.");
        }
        var value = reader.ReadBytes(expectedLength);
        if (value.Length != expectedLength)
        {
            throw new ValidationException($"The package {label} is truncated.");
        }
        return value;
    }

    private string ResolveStorageRoot()
    {
        var configured = configuration["ClientReviewTransfers:StorageRoot"];
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return Path.GetFullPath(configured);
        }
        const string productionSharedRoot = @"D:\Deploy\KCAS\shared";
        if (Directory.Exists(productionSharedRoot))
        {
            return Path.Combine(productionSharedRoot, "client-review-packages");
        }
        return Path.GetFullPath(Path.Combine(
            environment.ContentRootPath, "..", "..", "backups", "client-review-packages"));
    }

    private async Task<MethodologyResolution> ResolveMethodologyAsync(
        ClientReviewAssessmentPackage assessment,
        bool asNoTracking,
        CancellationToken cancellationToken)
    {
        IQueryable<RiskMethodologyVersion> query = db.RiskMethodologyVersions
            .Include(item => item.Factors).ThenInclude(item => item.Options);
        if (asNoTracking)
        {
            query = query.AsNoTracking();
        }

        var candidates = await query
            .Where(item => item.Name == assessment.MethodologyName)
            .ToListAsync(cancellationToken);
        var exact = candidates.Where(item => string.Equals(
            item.VersionLabel,
            assessment.MethodologyVersionLabel,
            StringComparison.OrdinalIgnoreCase)).ToList();
        if (exact.Count == 1)
        {
            return new MethodologyResolution(exact[0], null, null);
        }
        if (exact.Count > 1)
        {
            return new MethodologyResolution(null, null,
                $"More than one live methodology matches '{assessment.MethodologyName} {assessment.MethodologyVersionLabel}'.");
        }
        if (candidates.Count == 0)
        {
            return new MethodologyResolution(null, null,
                $"The live methodology '{assessment.MethodologyName} {assessment.MethodologyVersionLabel}' was not found.");
        }
        if (candidates.Count > 1)
        {
            return new MethodologyResolution(null, null,
                $"The live methodology label differs from '{assessment.MethodologyVersionLabel}', and more than one '{assessment.MethodologyName}' version exists. Activate or rename the intended version before importing.");
        }

        var candidate = candidates[0];
        var compatibilityErrors = MethodologyCompatibilityErrors(candidate, assessment);
        if (compatibilityErrors.Count > 0)
        {
            return new MethodologyResolution(null, null,
                $"The same-named live methodology '{candidate.Name} {candidate.VersionLabel}' is not compatible with the package: {string.Join("; ", compatibilityErrors)}");
        }

        return new MethodologyResolution(
            candidate,
            $"Methodology matched by compatible structure. Package uses '{assessment.MethodologyVersionLabel}' ({assessment.MethodologyStatus}); live uses '{candidate.VersionLabel}' ({candidate.Status}).",
            null);
    }

    private static List<string> MethodologyCompatibilityErrors(
        RiskMethodologyVersion methodology,
        ClientReviewAssessmentPackage assessment)
    {
        var errors = new List<string>();
        var responsesByFactor = assessment.Responses
            .GroupBy(item => item.FactorCode, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.ToList(), StringComparer.OrdinalIgnoreCase);
        if (responsesByFactor.Any(entry => entry.Value.Count != 1))
        {
            errors.Add("package factor responses are duplicated");
        }
        if (responsesByFactor.Count != methodology.Factors.Count)
        {
            errors.Add($"package has {responsesByFactor.Count} factor response(s), live has {methodology.Factors.Count}");
        }

        foreach (var factor in methodology.Factors)
        {
            if (!responsesByFactor.TryGetValue(factor.Code, out var matches) || matches.Count != 1)
            {
                errors.Add($"factor '{factor.Code}' is missing");
                continue;
            }

            var response = matches[0];
            var options = factor.Options.Where(item => string.Equals(
                item.Code, response.OptionCode, StringComparison.OrdinalIgnoreCase)).ToList();
            if (options.Count != 1)
            {
                errors.Add($"option '{factor.Code}/{response.OptionCode}' is missing or duplicated");
                continue;
            }

            var option = options[0];
            if (option.Score != response.Score)
            {
                errors.Add($"option '{factor.Code}/{option.Code}' score differs");
            }
            if (response.WeightedScore != response.Score * factor.Weight)
            {
                errors.Add($"factor '{factor.Code}' weight differs");
            }
        }

        return errors;
    }

    private sealed record MethodologyResolution(
        RiskMethodologyVersion? Methodology,
        string? Warning,
        string? Error);

    private static void ValidatePackageStructure(ClientReviewPackage package, ICollection<string> conflicts)
    {
        try { InvestmentFundingTransfer.Validate(package); }
        catch (ValidationException ex) { conflicts.Add(ex.Message); }
        if (package.Onboarding is { } onboarding)
        {
            try { ClientOnboardingTransfer.Validate(onboarding, package); }
            catch (ValidationException ex) { conflicts.Add(ex.Message); }
        }
        if (package.Assessment is not null && package.Assessment.Status is not
            (ClientRiskAssessmentStatuses.Draft or ClientRiskAssessmentStatuses.Finalised or
                ClientRiskAssessmentStatuses.Approved))
        {
            conflicts.Add("The package assessment status is not transferable.");
        }
        if (package.Client.ClientCategory is not (ClientCategories.NaturalPerson or
            ClientCategories.LegalPerson or ClientCategories.Trust or ClientCategories.Other))
        {
            conflicts.Add($"Client category '{package.Client.ClientCategory}' is not supported.");
        }

        var partyKeys = package.RelatedParties.Select(party => party.PartyKey).ToList();
        if (partyKeys.Any(string.IsNullOrWhiteSpace) ||
            partyKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != partyKeys.Count)
        {
            conflicts.Add("Related-party keys are missing or duplicated in the package.");
        }
        var partyKeySet = partyKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var evidenceKeys = package.Evidence.Select(item => item.EvidenceKey).ToList();
        if (evidenceKeys.Any(string.IsNullOrWhiteSpace) ||
            evidenceKeys.Distinct(StringComparer.OrdinalIgnoreCase).Count() != evidenceKeys.Count)
        {
            conflicts.Add("Evidence keys are missing or duplicated in the package.");
        }
        var evidenceKeySet = evidenceKeys.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (package.BraRiskReport is { } braReport)
        {
            try
            {
                if (braReport.MethodVersion != ClientBraRiskMethod.Version || string.IsNullOrWhiteSpace(braReport.BraReference) ||
                    string.IsNullOrWhiteSpace(braReport.PerformedBy) || string.IsNullOrWhiteSpace(braReport.RecordedBy) ||
                    braReport.RecordedAtUtc == default || braReport.RecordedAtUtc > DateTime.UtcNow.AddMinutes(1) ||
                    braReport.SourceContentHash?.Length != 64)
                    throw new ValidationException("The BRA-linked report method/source/provenance is invalid.");
                ClientBraRiskMethod.Validate(braReport.Content);
                if (braReport.Content.Scenarios.SelectMany(item => item.Evidence).Any(item => !evidenceKeySet.Contains(item.EvidenceKey)))
                    throw new ValidationException("BRA-linked report control evidence is missing from the package.");
                foreach (var control in braReport.Content.Scenarios.SelectMany(item => item.Evidence))
                {
                    var proof = package.Evidence.Single(item => item.EvidenceKey == control.EvidenceKey);
                    if (proof.EvidenceType != control.EvidenceType || proof.Title != control.Title ||
                        !string.Equals(proof.FileSha256, control.FileSha256, StringComparison.OrdinalIgnoreCase))
                        throw new ValidationException("BRA-linked report control provenance differs from its packaged evidence.");
                }
            }
            catch (ValidationException ex) { conflicts.Add(ex.Message); }
        }

        if (!IsPartialReview(package) &&
            package.Client.ClientCategory is ClientCategories.Trust or ClientCategories.LegalPerson &&
            package.EntityProfile is null)
        {
            conflicts.Add("The entity ownership profile is missing from the package.");
        }
        foreach (var party in package.RelatedParties)
        {
            if (!ClientRelatedPartyTypes.All.Contains(party.PartyType))
            {
                conflicts.Add($"Related party '{party.DisplayName}' has an invalid type.");
            }
            if (party.Roles.Any(role => !ClientRelatedPartyRoles.All.Contains(role)))
            {
                conflicts.Add($"Related party '{party.DisplayName}' has an invalid role.");
            }
            foreach (var link in party.EvidenceLinks)
            {
                if (!evidenceKeySet.Contains(link.EvidenceKey))
                {
                    conflicts.Add($"Related-party evidence for '{party.DisplayName}' is missing from the package.");
                }
                if (!ClientRelatedPartyEvidencePurposes.All.Contains(link.Purpose))
                {
                    conflicts.Add($"Related-party evidence for '{party.DisplayName}' has an invalid purpose.");
                }
            }
        }
        foreach (var item in package.Evidence.Where(item => !string.IsNullOrWhiteSpace(item.RelatedPartyKey)))
        {
            if (!partyKeySet.Contains(item.RelatedPartyKey!))
            {
                conflicts.Add($"Evidence '{item.Title}' refers to a related party that is missing from the package.");
            }
        }
        foreach (var response in (package.Assessment?.Responses ?? []).Where(response => !string.IsNullOrWhiteSpace(response.EvidenceKey)))
        {
            if (!evidenceKeySet.Contains(response.EvidenceKey!))
            {
                conflicts.Add($"Risk factor '{response.FactorCode}' refers to evidence that is missing from the package.");
            }
        }
        foreach (var investment in package.InvestmentReconciliations)
        {
            if (investment.PortableSnapshotSha256.Length != 64 ||
                investment.PortableSnapshotSha256.Any(character => !Uri.IsHexDigit(character)))
            {
                conflicts.Add($"Investment '{investment.AccountNumber}' has an invalid portable review snapshot.");
            }
        }
    }

    private static ClientRelatedParty? MatchRelatedParty(
        IEnumerable<ClientRelatedParty> parties,
        ClientReviewRelatedPartyPackage source)
    {
        var list = parties.ToList();
        List<ClientRelatedParty> matches;
        if (!string.IsNullOrWhiteSpace(source.SouthAfricanIdNumber))
        {
            matches = list.Where(party => party.SouthAfricanIdNumber == source.SouthAfricanIdNumber).ToList();
        }
        else if (!string.IsNullOrWhiteSpace(source.PassportNumber))
        {
            matches = list.Where(party =>
                string.Equals(party.PassportNumber, source.PassportNumber, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(party.PassportCountry, source.PassportCountry, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        else if (!string.IsNullOrWhiteSpace(source.RegistrationNumber))
        {
            matches = list.Where(party =>
                string.Equals(party.RegistrationNumber, source.RegistrationNumber, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        else
        {
            matches = list.Where(party =>
                party.PartyType == source.PartyType &&
                string.Equals(party.DisplayName, source.DisplayName, StringComparison.OrdinalIgnoreCase) &&
                party.BirthDate == source.BirthDate).ToList();
        }
        return matches.Count switch
        {
            0 => null,
            1 => matches[0],
            _ => throw new InvalidOperationException($"Related party '{source.DisplayName}' could not be matched uniquely on live.")
        };
    }

    private static string CalculatePortableInvestmentSnapshot(
        ClientInvestmentAccount account,
        IEnumerable<ClientFundValuation> valuations)
    {
        var payload = JsonSerializer.Serialize(new
        {
            account.InvestmentDate,
            account.SurrenderDate,
            account.Administrator,
            account.AccountNumber,
            account.ProductName,
            account.ProductType,
            account.FundName,
            Transactions = account.Transactions.Where(item => !item.IsDeleted)
                .OrderBy(item => item.LegacyInvestmentHistoryId)
                .ThenBy(item => item.TransactionDate)
                .ThenBy(item => item.Description)
                .Select(item => new
                {
                    item.LegacyInvestmentHistoryId,
                    item.TransactionDate,
                    item.Description,
                    item.ExchangeRate,
                    item.InvestmentAmountForeign,
                    item.InvestmentAmountZar,
                    item.WithdrawalAmountForeign,
                    item.WithdrawalAmountZar,
                    item.BalanceForeign,
                    item.BalanceZar
                }),
            Valuations = valuations
                .OrderBy(item => item.LegacyFundId)
                .ThenBy(item => item.ValuationDate)
                .ThenBy(item => item.FundName)
                .Select(item => new
                {
                    item.LegacyFundId,
                    item.ValuationDate,
                    item.AmountZar,
                    item.AmountForeign,
                    item.InvestmentUniqueNumber,
                    item.Administrator,
                    item.FundName
                })
        });
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static string? ImportedTransactionDescription(ClientInvestmentTransaction transaction)
    {
        if (string.IsNullOrWhiteSpace(transaction.PayloadJson)) return null;
        try
        {
            using var payload = JsonDocument.Parse(transaction.PayloadJson);
            return payload.RootElement.TryGetProperty("description", out var description) &&
                   description.ValueKind == JsonValueKind.String
                ? description.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static List<string> ApplyTransactionCorrections(
        ClientInvestmentAccount account,
        ClientReviewInvestmentReconciliationPackage source)
    {
        var conflicts = new List<string>();
        foreach (var correction in source.TransactionCorrections)
        {
            var matches = account.Transactions.Where(item =>
                !item.IsDeleted && item.LegacyInvestmentHistoryId == correction.LegacyInvestmentHistoryId).ToList();
            if (matches.Count != 1 ||
                (matches[0].Description != correction.OriginalDescription &&
                 matches[0].Description != correction.CorrectedDescription))
            {
                conflicts.Add($"Investment {account.AccountNumber}: transaction {correction.LegacyInvestmentHistoryId} " +
                    "does not match the reviewed correction baseline.");
                continue;
            }
            matches[0].Description = correction.CorrectedDescription;
        }
        return conflicts;
    }

    private static bool InvestmentSnapshotMatchesOrCurrent(
        ClientReviewInvestmentReconciliationPackage source,
        ClientInvestmentAccount account,
        IReadOnlyList<ClientFundValuation> matchedValuations,
        string portableSnapshot)
    {
        if (string.Equals(source.PortableSnapshotSha256, portableSnapshot, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (source.Outcome != ClientInvestmentReconciliationOutcomes.Current)
        {
            return false;
        }

        var status = ClientInvestmentStatusClassifier.Evaluate(account, matchedValuations);
        return status.IsCurrent && matchedValuations.Count > 0 && !account.SurrenderDate.HasValue;
    }

    private static List<string> ValidatePreviewInvestmentCompleteness(
        Client client,
        IReadOnlyCollection<ClientInvestmentAccount> accounts,
        IReadOnlyCollection<ClientFundValuation> valuations,
        IReadOnlyCollection<ClientInvestmentReconciliationReview> existingReviews,
        IReadOnlyCollection<PreviewInvestmentReconciliationReview> packageReviews)
    {
        if (accounts.Count == 0 && valuations.Count == 0)
        {
            return [];
        }

        var simulatedClient = new Client
        {
            Id = client.Id,
            LegacyClientId = client.LegacyClientId,
            KanaanId = client.KanaanId,
            DisplayName = client.DisplayName,
            SurnameOrEntityName = client.SurnameOrEntityName
        };
        foreach (var account in accounts)
        {
            simulatedClient.InvestmentAccounts.Add(account);
        }
        foreach (var valuation in valuations)
        {
            simulatedClient.FundValuations.Add(valuation);
        }

        var issues = InvestmentReconciliationService.BuildIssues(simulatedClient);
        var unmatchedIssues = issues.Where(issue => issue.AccountIds.Count == 0).ToList();
        var unreconciledAccounts = new List<ClientInvestmentAccount>();

        foreach (var account in accounts)
        {
            var matchedValuations = ClientInvestmentStatusClassifier.MatchingValuations(account, valuations);
            var snapshot = InvestmentReconciliationService.CalculateSnapshot(account, matchedValuations);
            var packageReview = packageReviews
                .Where(item => ReferenceEquals(item.Account, account))
                .OrderByDescending(item => item.Review.ReviewedAtUtc)
                .FirstOrDefault()
                ?.Review;
            if (packageReview is not null &&
                packageReview.Outcome != ClientInvestmentReconciliationOutcomes.NeedsFollowUp &&
                InvestmentReconciliationService.ReviewMatchesCurrentState(packageReview, account, matchedValuations, snapshot))
            {
                continue;
            }

            var existingReview = account.Id == 0
                ? null
                : existingReviews
                    .Where(review => review.ClientInvestmentAccountId == account.Id)
                    .OrderByDescending(review => review.ReviewedAtUtc)
                    .ThenByDescending(review => review.Id)
                    .FirstOrDefault();
            if (existingReview is not null &&
                existingReview.Outcome != ClientInvestmentReconciliationOutcomes.NeedsFollowUp &&
                InvestmentReconciliationService.ReviewMatchesCurrentState(existingReview, account, matchedValuations, snapshot))
            {
                continue;
            }

            unreconciledAccounts.Add(account);
        }

        var blockerCount = unreconciledAccounts.Count + unmatchedIssues.Count;
        if (blockerCount == 0)
        {
            return [];
        }

        var details = unreconciledAccounts
            .Select(account => string.IsNullOrWhiteSpace(account.AccountNumber)
                ? $"account #{account.LegacyInvestmentAccountId?.ToString() ?? account.Id.ToString()}"
                : account.AccountNumber!)
            .Concat(unmatchedIssues.Select(issue => issue.IssueLabel))
            .Take(6)
            .ToList();
        var suffix = details.Count == 0 ? "" : $" ({string.Join(", ", details)})";
        return
        [
            $"{client.DisplayName}: package would leave investment reconciliation incomplete on live; {blockerCount} item(s) would remain{suffix}."
        ];
    }

    private static IReadOnlyList<ClientFundValuation> FindCurrentAccountCreationValuations(
        ClientReviewInvestmentReconciliationPackage source,
        IEnumerable<ClientInvestmentAccount> existingAccounts,
        IEnumerable<ClientFundValuation> valuations)
    {
        if (source.Outcome != ClientInvestmentReconciliationOutcomes.Current)
        {
            return [];
        }

        var normalized = ClientInvestmentStatusClassifier.NormalizeAccountNumber(source.AccountNumber);
        if (normalized is null)
        {
            return [];
        }

        if (existingAccounts.Any(account => string.Equals(
                ClientInvestmentStatusClassifier.NormalizeAccountNumber(account.AccountNumber),
                normalized,
                StringComparison.OrdinalIgnoreCase)))
        {
            return [];
        }

        return valuations
            .Where(valuation => string.Equals(
                ClientInvestmentStatusClassifier.NormalizeAccountNumber(valuation.InvestmentUniqueNumber),
                normalized,
                StringComparison.OrdinalIgnoreCase))
            .OrderBy(valuation => valuation.LegacyFundId)
            .ThenBy(valuation => valuation.ValuationDate)
            .ThenBy(valuation => valuation.FundName)
            .ToList();
    }

    private static DateTime? LatestPartialTime(params DateTime?[] values) => values.Max();

    private async Task StageCurrentAccountsAsync(
        Client client,
        IEnumerable<ClientReviewInvestmentReconciliationPackage> reviews,
        ICollection<ClientInvestmentAccount> accounts,
        ICollection<ClientFundValuation> valuations,
        bool persist,
        List<string> warnings,
        List<string> conflicts,
        string? user,
        CancellationToken cancellationToken)
    {
        foreach (var source in reviews.Where(item => item.Outcome == ClientInvestmentReconciliationOutcomes.Current))
        {
            if (MatchInvestmentAccount(accounts, source.LegacyInvestmentAccountId, source.AccountNumber,
                    source.Administrator, source.InvestmentDate, source.ProductName, source.FundName) is not null)
            {
                continue;
            }
            var normalized = ClientInvestmentStatusClassifier.NormalizeAccountNumber(source.AccountNumber);
            if (normalized is null || accounts.Any(item => string.Equals(
                    ClientInvestmentStatusClassifier.NormalizeAccountNumber(item.AccountNumber), normalized,
                    StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            var matchingValuations = FindCurrentAccountCreationValuations(source, accounts, valuations);
            if (matchingValuations.Count == 0 && source.LegacyInvestmentAccountId is null &&
                source.TransactionCount == 0 && source.CurrentValuations.Count > 0)
            {
                var portable = source.CurrentValuations;
                if (portable.Any(item => item.LegacyFundId >= 0 || item.ValuationDate is null ||
                    (item.AmountZar is null && item.AmountForeign is null) ||
                    !string.Equals(ClientInvestmentStatusClassifier.NormalizeAccountNumber(item.InvestmentUniqueNumber),
                        normalized, StringComparison.OrdinalIgnoreCase)))
                {
                    conflicts.Add($"Investment {source.AccountNumber}: the portable current valuation is incomplete or does not match the account.");
                    continue;
                }
                var ids = portable.Select(item => item.LegacyFundId).ToList();
                if (ids.Distinct().Count() != ids.Count ||
                    await db.ClientFundValuations.AsNoTracking().AnyAsync(item => ids.Contains(item.LegacyFundId), cancellationToken))
                {
                    conflicts.Add($"Investment {source.AccountNumber}: a portable valuation identifier is already used on live.");
                    continue;
                }
                foreach (var item in portable)
                {
                    var valuation = new ClientFundValuation
                    {
                        ClientId = client.Id,
                        LegacyClientId = client.LegacyClientId,
                        KanaanId = client.KanaanId,
                        LegacyFundId = item.LegacyFundId,
                        ValuationDate = item.ValuationDate,
                        AmountZar = item.AmountZar,
                        AmountForeign = item.AmountForeign,
                        InvestmentUniqueNumber = item.InvestmentUniqueNumber,
                        Administrator = item.Administrator,
                        FundName = item.FundName,
                        ProductName = item.ProductName,
                        ProductType = item.ProductType,
                        PayloadJson = JsonSerializer.Serialize(new
                        {
                            source = "Reviewed client package current valuation",
                            source.AccountNumber,
                            item.ValuationDate,
                            item.AmountZar,
                            item.AmountForeign
                        }, JsonOptions)
                    };
                    valuations.Add(valuation);
                    if (persist) db.ClientFundValuations.Add(valuation);
                }
                matchingValuations = FindCurrentAccountCreationValuations(source, accounts, valuations);
                warnings.Add($"Investment {source.AccountNumber}: the reviewed current valuation will be added on live.");
            }
            if (matchingValuations.Count == 0) continue;
            var account = BuildCurrentAccountFromValuations(client.Id, source, matchingValuations, user);
            account.Client = client;
            account.InvestmentDate = source.InvestmentDate;
            account.ProductName = source.ProductName;
            account.ProductType = source.ProductType;
            account.FundName = source.FundName ?? account.FundName;
            accounts.Add(account);
            if (persist) db.ClientInvestmentAccounts.Add(account);
            warnings.Add($"Investment {source.AccountNumber}: the current account will be created on live from the reviewed provider position.");
        }
        if (persist) await db.SaveChangesAsync(cancellationToken);
    }

    internal static (string? OldAccountNumber, string NewAccountNumber)? AlignCurrentAccountNumberToReviewedValuations(
        ClientInvestmentAccount account,
        ClientReviewInvestmentReconciliationPackage source,
        IEnumerable<ClientFundValuation> valuations)
    {
        if (source.Outcome != ClientInvestmentReconciliationOutcomes.Current ||
            !source.LegacyInvestmentAccountId.HasValue ||
            account.LegacyInvestmentAccountId != source.LegacyInvestmentAccountId ||
            string.IsNullOrWhiteSpace(source.AccountNumber))
        {
            return null;
        }

        var reviewedNumber = source.AccountNumber.Trim();
        var reviewedNormalized = ClientInvestmentStatusClassifier.NormalizeAccountNumber(reviewedNumber);
        var liveNormalized = ClientInvestmentStatusClassifier.NormalizeAccountNumber(account.AccountNumber);
        if (reviewedNormalized is null ||
            string.Equals(reviewedNormalized, liveNormalized, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var matchingValuations = valuations.Where(valuation => string.Equals(
            ClientInvestmentStatusClassifier.NormalizeAccountNumber(valuation.InvestmentUniqueNumber),
            reviewedNormalized,
            StringComparison.OrdinalIgnoreCase)).ToList();
        if (matchingValuations.Count == 0 || !matchingValuations.Any(valuation =>
                valuation.AmountZar.HasValue || valuation.AmountForeign.HasValue))
        {
            return null;
        }

        var oldAccountNumber = account.AccountNumber;
        account.AccountNumber = reviewedNumber;
        return (oldAccountNumber, reviewedNumber);
    }

    private static ClientInvestmentAccount BuildCurrentAccountFromValuations(
        int clientId,
        ClientReviewInvestmentReconciliationPackage source,
        IReadOnlyList<ClientFundValuation> valuations,
        string? userName)
    {
        var administrator = !string.IsNullOrWhiteSpace(source.Administrator)
            ? source.Administrator.Trim()
            : string.Join(", ", valuations
                .Select(valuation => valuation.Administrator)
                .Where(value => !string.IsNullOrWhiteSpace(value))
                .Distinct(StringComparer.OrdinalIgnoreCase));
        var fundName = string.Join(", ", valuations
            .Select(valuation => valuation.FundName)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Distinct(StringComparer.OrdinalIgnoreCase));

        return new ClientInvestmentAccount
        {
            ClientId = clientId,
            AccountNumber = source.AccountNumber,
            Administrator = string.IsNullOrWhiteSpace(administrator) ? null : administrator,
            FundName = string.IsNullOrWhiteSpace(fundName) ? null : fundName,
            SurrenderDate = null,
            UpdatedBy = userName,
            PayloadJson = JsonSerializer.Serialize(new
            {
                source = "Review transfer current valuation account creation",
                source.AccountNumber,
                source.Administrator,
                ValuationIds = valuations.Select(valuation => valuation.Id).ToList()
            }, JsonOptions)
        };
    }

    private static ClientEvidenceRequirement? MatchRequirement(
        IEnumerable<ClientEvidenceRequirement> requirements,
        string clientCategory,
        string? evidenceType,
        string? title) =>
        requirements
            .Where(item =>
                item.ClientCategory == "All" || item.ClientCategory == clientCategory)
            .OrderByDescending(item => item.ClientCategory == clientCategory)
            .FirstOrDefault(item =>
                !string.IsNullOrWhiteSpace(title) &&
                item.Title.Equals(title, StringComparison.OrdinalIgnoreCase))
        ?? requirements
            .Where(item =>
                item.ClientCategory == "All" || item.ClientCategory == clientCategory)
            .OrderByDescending(item => item.ClientCategory == clientCategory)
            .FirstOrDefault(item =>
                !string.IsNullOrWhiteSpace(evidenceType) &&
                item.EvidenceType.Equals(evidenceType, StringComparison.OrdinalIgnoreCase));

    private static ClientReviewTransferPackageSummary PackageSummary(
        ClientReviewPackage package,
        int? importedAssessmentId = null,
        int? supersededAssessmentId = null,
        ClientOnboardingImportReceipt? onboardingReceipt = null) => new()
    {
        PackageId = package.PackageId,
        CreatedAtUtc = package.CreatedAtUtc,
        ExportedBy = package.ExportedBy,
        SourceEnvironment = package.SourceEnvironment,
        LegacyClientId = package.Client.LegacyClientId,
        KanaanId = package.Client.KanaanId,
        DisplayName = package.Client.DisplayName,
        ClientFolder = package.Client.ClientFolder,
        EvidenceCount = package.Evidence.Count,
        ExceptionCount = package.Exceptions.Count,
        RelatedPartyCount = package.RelatedParties.Count,
        InvestmentReconciliationCount = package.InvestmentReconciliations.Count,
        MethodologyName = package.Assessment?.MethodologyName ?? "",
        MethodologyVersionLabel = package.Assessment?.MethodologyVersionLabel,
        Status = package.Assessment?.Status ?? "Partial",
        FinalRating = package.Assessment?.FinalRating,
        EffectiveDate = package.Assessment?.EffectiveDate,
        ImportedAssessmentId = importedAssessmentId,
        SupersededAssessmentId = supersededAssessmentId,
        AssessmentFingerprint = package.Assessment is null ? null : AssessmentFingerprint(package.Assessment),
        OnboardingReceipt = onboardingReceipt,
        AcceptanceReviewCount = package.Onboarding?.Reviews.Count ?? 0,
        AcceptanceDecisionCount = package.Onboarding?.Decisions.Count ?? 0,
        HasAcceptancePreparation = package.Onboarding?.Preparation is not null
    };

    internal static string EvidenceKey(ClientEvidenceItem item) =>
        EvidenceKey(item.FileSha256, item.EvidenceType, item.FileName, item.Title,
            item.ScreeningSubjectType, item.ScreeningSubjectName, item.ScreeningReviewDate);

    private static string EvidenceKey(
        string? hash,
        string evidenceType,
        string? fileName,
        string? title,
        string? screeningSubjectType,
        string? screeningSubjectName,
        DateOnly? screeningReviewDate)
    {
        var metadata = string.Join("|", new[]
        {
            evidenceType.Trim().ToLowerInvariant(),
            fileName?.Trim().ToLowerInvariant() ?? "",
            title?.Trim().ToLowerInvariant() ?? "",
            screeningSubjectType?.Trim().ToLowerInvariant() ?? "",
            screeningSubjectName?.Trim().ToLowerInvariant() ?? "",
            screeningReviewDate?.ToString("yyyy-MM-dd") ?? ""
        });
        var metadataHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(metadata))).ToLowerInvariant();
        return string.IsNullOrWhiteSpace(hash)
            ? $"meta:{metadataHash}"
            : $"sha256:{hash.Trim().ToLowerInvariant()}:meta:{metadataHash}";
    }

    private static string LegacyEvidenceKey(ClientEvidenceItem item) =>
        string.IsNullOrWhiteSpace(item.FileSha256)
            ? EvidenceKey(item)
            : $"sha256:{item.FileSha256.Trim().ToLowerInvariant()}";

    private static string UniqueZipEntryName(string fileName, HashSet<string> usedNames)
    {
        var safeName = Path.GetFileName(fileName);
        if (string.IsNullOrWhiteSpace(safeName))
        {
            safeName = "package.kcas-review";
        }

        var candidate = safeName;
        var extension = Path.GetExtension(safeName);
        var stem = Path.GetFileNameWithoutExtension(safeName);
        var suffix = 2;
        while (!usedNames.Add(candidate))
        {
            candidate = $"{stem}-{suffix}{extension}";
            suffix++;
        }

        return candidate;
    }

    private static async Task<string> Sha256FileAsync(
        string path,
        CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    internal static ClientInvestmentAccount? MatchInvestmentAccount(
        IEnumerable<ClientInvestmentAccount> accounts,
        int? legacyInvestmentAccountId,
        string? accountNumber,
        string? administrator,
        DateOnly? investmentDate = null,
        string? productName = null,
        string? fundName = null)
    {
        var list = accounts.ToList();
        if (legacyInvestmentAccountId.HasValue)
        {
            var legacyMatch = list.SingleOrDefault(item => item.LegacyInvestmentAccountId == legacyInvestmentAccountId.Value);
            if (legacyMatch is not null)
            {
                return legacyMatch;
            }
        }
        var normalized = ClientInvestmentStatusClassifier.NormalizeAccountNumber(accountNumber);
        if (normalized is null)
        {
            return null;
        }
        var matches = list.Where(item => string.Equals(
            ClientInvestmentStatusClassifier.NormalizeAccountNumber(item.AccountNumber),
            normalized,
            StringComparison.OrdinalIgnoreCase)).ToList();
        if (matches.Count == 1) return matches[0];
        var administratorMatches = matches.Where(item =>
            !string.IsNullOrWhiteSpace(administrator) &&
            !string.IsNullOrWhiteSpace(item.Administrator) &&
            (item.Administrator.Equals(administrator, StringComparison.OrdinalIgnoreCase) ||
             item.Administrator.Contains(administrator, StringComparison.OrdinalIgnoreCase) ||
             administrator.Contains(item.Administrator, StringComparison.OrdinalIgnoreCase))).ToList();
        if (administratorMatches.Count == 1) return administratorMatches[0];

        var candidates = administratorMatches.Count > 1 ? administratorMatches : matches;
        if (investmentDate.HasValue)
        {
            var dated = candidates.Where(item => item.InvestmentDate == investmentDate).ToList();
            if (dated.Count == 1) return dated[0];
            if (dated.Count > 1) candidates = dated;
        }
        if (!string.IsNullOrWhiteSpace(productName))
        {
            var products = candidates.Where(item => string.Equals(item.ProductName, productName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (products.Count == 1) return products[0];
            if (products.Count > 1) candidates = products;
        }
        if (!string.IsNullOrWhiteSpace(fundName))
        {
            var funds = candidates.Where(item => string.Equals(item.FundName, fundName, StringComparison.OrdinalIgnoreCase)).ToList();
            if (funds.Count == 1) return funds[0];
        }
        return null;
    }

    internal static void ValidatePassphrase(string passphrase)
    {
        if (string.IsNullOrWhiteSpace(passphrase) || passphrase.Length < 7)
        {
            throw new ValidationException("Use a package passphrase of at least 7 characters.");
        }
    }

    private static string Require(string? value, string message) =>
        string.IsNullOrWhiteSpace(value) ? throw new ValidationException(message) : value.Trim();

    private static string BuildPackageFileName(
        int clientId,
        string? kanaanId,
        string clientLabel,
        DateTime createdAtUtc,
        string packageId)
    {
        var label = SafeFileNameSegment(clientLabel, 60);
        var familyId = SafeFileNameSegment(kanaanId, 30);
        var packageToken = SafeFileNameSegment(packageId.Replace("-", ""), 12);
        var familySegment = string.IsNullOrWhiteSpace(familyId) ? "" : $"-K{familyId}";
        return $"KCAS-review{familySegment}-C{clientId}-{label}-{createdAtUtc:yyyyMMdd}-{packageToken}.kcas-review";
    }

    private static string SafeFileNameSegment(string? value, int maximumLength)
    {
        var builder = new StringBuilder();
        foreach (var character in value ?? "")
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        var safe = builder.ToString().Trim('-');
        if (safe.Length > maximumLength)
        {
            safe = safe[..maximumLength].TrimEnd('-');
        }
        return string.IsNullOrWhiteSpace(safe) ? "client" : safe;
    }

    private sealed record PreviewInvestmentReconciliationReview(
        ClientInvestmentAccount Account,
        ClientInvestmentReconciliationReview Review);
}

public sealed class ClientReviewPackage
{
    public int FormatVersion { get; set; }
    public string PackageId { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public string ExportedBy { get; set; } = "";
    public string ExportReason { get; set; } = "";
    public string SourceEnvironment { get; set; } = "";
    public ClientReviewClientPackage Client { get; set; } = new();
    public ClientReviewEntityProfilePackage? EntityProfile { get; set; }
    public List<ClientReviewRelatedPartyPackage> RelatedParties { get; set; } = [];
    public List<ClientReviewEvidencePackage> Evidence { get; set; } = [];
    public List<ClientReviewExceptionPackage> Exceptions { get; set; } = [];
    public List<ClientReviewVerificationPackage> VerificationItems { get; set; } = [];
    public List<ClientReviewInvestmentReconciliationPackage> InvestmentReconciliations { get; set; } = [];
    public List<InvestmentFundingConnectionPackage> FundingConnections { get; set; } = [];
    public ClientReviewAssessmentPackage? Assessment { get; set; }
    public ClientBraRiskReportPackage? BraRiskReport { get; set; }
    public ClientOnboardingTransferPackage? Onboarding { get; set; }
}

public sealed class ClientReviewClientPackage
{
    public bool RequiresClientAcceptance { get; set; }
    public int? LegacyClientId { get; set; }
    public string? KanaanId { get; set; }
    public string DisplayName { get; set; } = "";
    public string? ClientFolder { get; set; }
    public string ClientCategory { get; set; } = "";
    public string ClientCategorySource { get; set; } = ClientCategorySources.Unknown;
    public string? ClientCategoryReason { get; set; }
    public DateTime? ClientCategoryUpdatedAtUtc { get; set; }
    public string? ClientCategoryUpdatedBy { get; set; }
    public string LifecycleStatus { get; set; } = "";
    public string? LifecycleReason { get; set; }
    public DateTime? LifecycleReviewedAtUtc { get; set; }
    public string? LifecycleReviewedBy { get; set; }
    public ClientRelationshipEnd? RelationshipEnd { get; set; }
}

public sealed class ClientReviewEntityProfilePackage
{
    public string? LegalForm { get; set; }
    public string? RegistrationNumber { get; set; }
    public string? RegistrationCountry { get; set; }
    public DateOnly? EstablishmentDate { get; set; }
    public string? NatureOfBusinessOrPurpose { get; set; }
    public string OwnershipReviewStatus { get; set; } = ClientOwnershipReviewStatuses.Draft;
    public string? ControlConclusion { get; set; }
    public string? ControlConclusionReason { get; set; }
    public DateTime? OwnershipReviewedAtUtc { get; set; }
    public string? OwnershipReviewedBy { get; set; }
    public DateOnly? NextOwnershipReviewDate { get; set; }
}

public sealed class ClientReviewRelatedPartyPackage
{
    public string PartyKey { get; set; } = "";
    public string PartyType { get; set; } = ClientRelatedPartyTypes.NaturalPerson;
    public string DisplayName { get; set; } = "";
    public string? SouthAfricanIdNumber { get; set; }
    public string? PassportNumber { get; set; }
    public string? PassportCountry { get; set; }
    public string? RegistrationNumber { get; set; }
    public DateOnly? BirthDate { get; set; }
    public string? Nationality { get; set; }
    public string? CountryOfResidence { get; set; }
    public decimal? OwnershipPercent { get; set; }
    public string? ControlBasis { get; set; }
    public string? AuthorityBasis { get; set; }
    public DateOnly? EffectiveFrom { get; set; }
    public DateOnly? EffectiveTo { get; set; }
    public bool IsActive { get; set; }
    public string? Notes { get; set; }
    public List<string> Roles { get; set; } = [];
    public List<ClientReviewRelatedPartyEvidenceLinkPackage> EvidenceLinks { get; set; } = [];
}

public sealed class ClientReviewRelatedPartyEvidenceLinkPackage
{
    public string EvidenceKey { get; set; } = "";
    public string Purpose { get; set; } = ClientRelatedPartyEvidencePurposes.Other;
    public DateTime LinkedAtUtc { get; set; }
    public string? LinkedBy { get; set; }
}

public sealed class ClientReviewEvidencePackage
{
    public string EvidenceKey { get; set; } = "";
    public string? RelatedPartyKey { get; set; }
    public string? RequirementEvidenceType { get; set; }
    public string? RequirementTitle { get; set; }
    public string EvidenceType { get; set; } = "";
    public string Title { get; set; } = "";
    public string? SourcePath { get; set; }
    public string? RelativePath { get; set; }
    public string? FileName { get; set; }
    public string? FileSha256 { get; set; }
    public long? FileSizeBytes { get; set; }
    public DateTime? FileLastWriteTimeUtc { get; set; }
    public DateOnly? ReceivedDate { get; set; }
    public DateOnly? VerifiedDate { get; set; }
    public DateOnly? ExpiryDate { get; set; }
    public string? Reviewer { get; set; }
    public DateOnly? ScreeningReviewDate { get; set; }
    public DateTime? ScreeningReviewedAtUtc { get; set; }
    public string? ScreeningPerformedBy { get; set; }
    public string? ScreeningSources { get; set; }
    public string? ScreeningSubjectType { get; set; }
    public string? ScreeningSubjectName { get; set; }
    public string? ScreeningOutcome { get; set; }
    public string? ScreeningRiskSignal { get; set; }
    public bool EscalationRequired { get; set; }
    public string Status { get; set; } = "";
    public string OwnershipStatus { get; set; } = "";
    public int? OwnershipConfidence { get; set; }
    public string? OwnershipReason { get; set; }
    public DateTime? OwnershipReviewedAtUtc { get; set; }
    public string? OwnershipReviewedBy { get; set; }
    public string SelectionStatus { get; set; } = "";
    public int? SelectionConfidence { get; set; }
    public string? SelectionReason { get; set; }
    public DateTime? SelectedAtUtc { get; set; }
    public string? SelectedBy { get; set; }
    public string VerificationPolicy { get; set; } = "";
    public string? Notes { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public List<ClientReviewEvidenceInvestmentPackage> CoveredInvestments { get; set; } = [];
}

public sealed class ClientReviewEvidenceInvestmentPackage
{
    public int? LegacyInvestmentAccountId { get; set; }
    public string? AccountNumber { get; set; }
    public string? Administrator { get; set; }
    public DateOnly? InvestmentDate { get; set; }
    public string? ProductName { get; set; }
    public string? FundName { get; set; }
}

public sealed class ClientReviewExceptionPackage
{
    public string RequirementEvidenceType { get; set; } = "";
    public string RequirementTitle { get; set; } = "";
    public string Reason { get; set; } = "";
    public string ApprovedBy { get; set; } = "";
    public DateTime ApprovedAtUtc { get; set; }
    public DateOnly? ReviewDate { get; set; }
    public bool IsActive { get; set; }
}

public sealed class ClientReviewVerificationPackage
{
    public string FieldCode { get; set; } = "";
    public string FieldLabel { get; set; } = "";
    public string ChangeType { get; set; } = "";
    public string? ExistingValue { get; set; }
    public string? ProposedValue { get; set; }
    public string SourceReference { get; set; } = "";
    public string? Recommendation { get; set; }
    public string Status { get; set; } = "";
    public bool IsBlocking { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public string CreatedBy { get; set; } = "";
    public DateTime? DecidedAtUtc { get; set; }
    public string? DecidedBy { get; set; }
    public string? DecisionReason { get; set; }
    public DateTime? AppliedAtUtc { get; set; }
    public string? AppliedBy { get; set; }
}

public sealed class ClientReviewInvestmentReconciliationPackage
{
    public int? LegacyInvestmentAccountId { get; set; }
    public string? AccountNumber { get; set; }
    public string? Administrator { get; set; }
    public DateOnly? InvestmentDate { get; set; }
    public string? ProductName { get; set; }
    public string? ProductType { get; set; }
    public string? FundName { get; set; }
    public int TransactionCount { get; set; }
    public List<ClientReviewCurrentValuationPackage> CurrentValuations { get; set; } = [];
    public List<ClientReviewTransactionCorrectionPackage> TransactionCorrections { get; set; } = [];
    public string Outcome { get; set; } = "";
    public DateOnly? SurrenderDate { get; set; }
    public string PortableSnapshotSha256 { get; set; } = "";
    public int? RelatedLegacyInvestmentAccountId { get; set; }
    public string? RelatedAccountNumber { get; set; }
    public string? RelatedAdministrator { get; set; }
    public DateOnly? RelatedInvestmentDate { get; set; }
    public string? RelatedProductName { get; set; }
    public string? RelatedFundName { get; set; }
    public int? RelatedClientLegacyId { get; set; }
    public string? RelatedClientKanaanId { get; set; }
    public string EvidenceReference { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime ReviewedAtUtc { get; set; }
    public string ReviewedBy { get; set; } = "";
}

public sealed class ClientReviewCurrentValuationPackage
{
    public int LegacyFundId { get; set; }
    public DateOnly? ValuationDate { get; set; }
    public decimal? AmountZar { get; set; }
    public decimal? AmountForeign { get; set; }
    public string? InvestmentUniqueNumber { get; set; }
    public string? Administrator { get; set; }
    public string FundName { get; set; } = "";
    public string? ProductName { get; set; }
    public string? ProductType { get; set; }
}

public sealed class ClientReviewTransactionCorrectionPackage
{
    public int LegacyInvestmentHistoryId { get; set; }
    public string? OriginalDescription { get; set; }
    public string? CorrectedDescription { get; set; }
}

public sealed class ClientReviewAssessmentPackage
{
    public string MethodologyName { get; set; } = "";
    public string? MethodologyVersionLabel { get; set; }
    public string MethodologyStatus { get; set; } = "";
    public string Status { get; set; } = "";
    public decimal CalculatedScore { get; set; }
    public string? CalculatedRating { get; set; }
    public string? FinalRating { get; set; }
    public bool IsOverride { get; set; }
    public string? OverrideReason { get; set; }
    public bool HasPepExposure { get; set; }
    public bool HasSanctionsConcern { get; set; }
    public bool HasAdverseInformation { get; set; }
    public bool RequiresEdd { get; set; }
    public bool StandardControlsApplied { get; set; }
    public string? Narrative { get; set; }
    public DateOnly? EffectiveDate { get; set; }
    public DateOnly? NextReviewDate { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime? FinalisedAtUtc { get; set; }
    public DateTime? ApprovedAtUtc { get; set; }
    public string ReviewTriggerType { get; set; } = "";
    public string? ReviewTriggerReason { get; set; }
    public DateTime? ReviewTriggeredAtUtc { get; set; }
    public string? PreparedBy { get; set; }
    public string? FinalisedBy { get; set; }
    public string? ReviewTriggeredBy { get; set; }
    public string? SnapshotJson { get; set; }
    public List<ClientReviewResponsePackage> Responses { get; set; } = [];
    public List<ClientReviewApprovalPackage> Approvals { get; set; } = [];
}

public sealed class ClientReviewResponsePackage
{
    public string FactorCode { get; set; } = "";
    public string OptionCode { get; set; } = "";
    public string? EvidenceKey { get; set; }
    public int Score { get; set; }
    public decimal WeightedScore { get; set; }
    public string? Explanation { get; set; }
    public DateTime? ConfirmedAtUtc { get; set; }
    public string? ConfirmedBy { get; set; }
}

public sealed class ClientReviewApprovalPackage
{
    public string Approver { get; set; } = "";
    public string Decision { get; set; } = "";
    public string Reason { get; set; } = "";
    public DateTime DecidedAtUtc { get; set; }
}

public sealed class ClientReviewTransferPreview
{
    public ClientReviewPackage Package { get; init; } = new();
    public string ContentSha256 { get; init; } = "";
    public int? TargetClientId { get; init; }
    public string? TargetClientName { get; init; }
    public string? TargetClientFolder { get; init; }
    public int? SupersededAssessmentId { get; init; }
    public string? SupersededPackageId { get; init; }
    public bool AlreadyApplied { get; init; }
    public int ExistingEvidenceCount { get; init; }
    public int NewEvidenceCount { get; init; }
    public string? ExpectedOnboardingFingerprint { get; init; }
    public List<string> Conflicts { get; init; } = [];
    public List<string> Warnings { get; init; } = [];
    public bool CanApply => !AlreadyApplied && Conflicts.Count == 0;
}

public sealed record ClientReviewExportResult(
    string PackageId,
    string FileName,
    string StoragePath,
    long SizeBytes,
    string ContentSha256);

public sealed record ClientReviewBatchArchiveItem(
    string Label,
    string PackageId,
    string FileName,
    string StoragePath,
    int ClientId,
    int MemberCount);

public sealed record ClientReviewBatchArchiveResult(
    string PackageId,
    string FileName,
    string StoragePath,
    long SizeBytes,
    string ContentSha256,
    int PackageCount);

public sealed record ClientReviewTransferClientOption(
    int Id,
    int? LegacyClientId,
    string? KanaanId,
    string DisplayName,
    string? SurnameOrEntityName,
    string LifecycleStatus);

public sealed record ClientReviewBatchTransferGroup(
    string GroupKey,
    string? KanaanId,
    int AnchorClientId,
    bool IsFamilyGroup,
    bool CanExportFamilyBundle,
    DateTime LatestCompletedAtUtc,
    List<ClientReviewBatchTransferMember> Members)
{
    public string Label => IsFamilyGroup && !string.IsNullOrWhiteSpace(KanaanId)
        ? $"Kanaan ID {KanaanId}"
        : Members.FirstOrDefault()?.FullName ?? "Client";
    public int IncludedMemberCount => Members.Count(member => member.IsTransferable);
    public int EligibleSinceCount => Members.Count(member => member.IsEligibleByDate);
    public int ExcludedMemberCount => Members.Count(member => !member.IsTransferable);
}

public sealed record ClientReviewBatchTransferMember(
    int ClientId,
    int? LegacyClientId,
    string DisplayName,
    string? SurnameOrEntityName,
    string LifecycleStatus,
    string? AssessmentStatus,
    string? FinalRating,
    DateTime? CompletedAtUtc,
    bool IsEligibleByDate)
{
    public bool HasCompletedAssessment => AssessmentStatus is ClientRiskAssessmentStatuses.Finalised or ClientRiskAssessmentStatuses.Approved;
    public bool IsTransferable => HasCompletedAssessment || AssessmentStatus == "Partial";
    public string FullName
    {
        get
        {
            var displayName = DisplayName.Trim();
            var surname = SurnameOrEntityName?.Trim();
            return string.IsNullOrWhiteSpace(surname) ||
                string.Equals(displayName, surname, StringComparison.OrdinalIgnoreCase)
                    ? displayName
                    : $"{displayName} {surname}";
        }
    }
}

internal sealed record ClientReviewEmbeddedExport(
    ClientReviewPackage Package,
    string FileName,
    byte[] EncryptedPackage,
    string ContentSha256);

internal sealed record AssessmentReconciliationDecision(
    bool CanReconcile,
    int? AssessmentId,
    string? PreviousPackageId,
    string Message);

internal sealed class ClientReviewTransferPackageSummary
{
    public ClientOnboardingImportReceipt? OnboardingReceipt { get; set; }
    public bool HasAcceptancePreparation { get; set; }
    public int AcceptanceReviewCount { get; set; }
    public int AcceptanceDecisionCount { get; set; }
    public string PackageId { get; set; } = "";
    public DateTime CreatedAtUtc { get; set; }
    public string ExportedBy { get; set; } = "";
    public string SourceEnvironment { get; set; } = "";
    public int? LegacyClientId { get; set; }
    public string? KanaanId { get; set; }
    public string DisplayName { get; set; } = "";
    public string? ClientFolder { get; set; }
    public int EvidenceCount { get; set; }
    public int ExceptionCount { get; set; }
    public int RelatedPartyCount { get; set; }
    public int InvestmentReconciliationCount { get; set; }
    public string MethodologyName { get; set; } = "";
    public string? MethodologyVersionLabel { get; set; }
    public string Status { get; set; } = "";
    public string? FinalRating { get; set; }
    public DateOnly? EffectiveDate { get; set; }
    public int? ImportedAssessmentId { get; set; }
    public int? SupersededAssessmentId { get; set; }
    public string? AssessmentFingerprint { get; set; }
}

public sealed record ClientReviewImportResult(
    string PackageId,
    int ClientId,
    string ClientDisplayName,
    int? AssessmentId,
    int EvidenceImported,
    string FileName,
    string StoragePath);
