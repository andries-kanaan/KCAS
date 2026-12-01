using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using KCAS.Admin.Security;
using Microsoft.EntityFrameworkCore;

namespace KCAS.Admin.Data;

public sealed record ClientAcceptanceBraBasis(int DocumentId, string Title, string Version, string Status, string Location)
{
    public const string DocumentType = "Client acceptance BRA basis";

    public bool IsDraft => Status is ComplianceStatuses.Draft or ComplianceStatuses.Review;
    public string Label => $"{Title}, {Version} ({(IsDraft ? "working draft" : Status)})";

    public static async Task<int> RegisterAsync(ApplicationDbContext db, ClaimsPrincipal principal,
        string title, string version, string location, string reason, string? approvalReference = null)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var user = principal.Identity?.IsAuthenticated == true
            ? await db.Users.AsNoTracking().SingleOrDefaultAsync(x => x.Id == userId && x.IsApproved)
            : null;
        if (user is null) throw new UnauthorizedAccessException("An approved Compliance account is required.");
        var permissions = await (from link in db.UserRoles where link.UserId == user.Id
            join claim in db.RoleClaims on link.RoleId equals claim.RoleId
            where claim.ClaimType == KcasClaimTypes.Permission
            select claim.ClaimValue).ToListAsync();
        if (!permissions.Contains(KcasPermissions.ComplianceManage) ||
            (approvalReference is not null && !permissions.Contains(KcasPermissions.ComplianceApprove)))
            throw new UnauthorizedAccessException("Current permission to register this BRA status is required.");

        title = Required(title, 191, "Title");
        version = Required(version, 191, "Version");
        location = Required(location, 1024, "Document location");
        reason = Required(reason, 1024, "Change reason");
        if (approvalReference is not null) approvalReference = Required(approvalReference, 1024, "Signed approval reference");
        var status = approvalReference is null ? ComplianceStatuses.Draft : ComplianceStatuses.Approved;
        var existing = await db.ControlledDocuments.AsNoTracking().Where(x => x.DocumentType == DocumentType &&
            x.Title == title && x.VersionReference == version && x.Status == status).ToListAsync();
        if (existing.Count != 0)
            throw new ValidationException("This BRA version and status are already recorded. Use a new version for a changed source.");

        return await new ComplianceService(db).SaveDocumentAsync(new()
        {
            DocumentType = DocumentType, Title = title, VersionReference = version, Location = location,
            Status = status, Notes = approvalReference,
        }, user.Email ?? user.UserName ?? user.Id, reason);
    }

    private static string Required(string value, int maximum, string label)
        => !string.IsNullOrWhiteSpace(value) && value.Trim().Length <= maximum
            ? value.Trim()
            : throw new ValidationException($"{label} is required (maximum {maximum} characters).");

    internal static async Task<(bool Configured, ClientAcceptanceBraBasis? Basis)> LoadAsync(ApplicationDbContext db)
    {
        var documents = await db.ControlledDocuments.AsNoTracking().Where(x => x.DocumentType == DocumentType)
            .OrderByDescending(x => x.Id).ToListAsync();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var document = documents
            .Where(x => (x.Status is ComplianceStatuses.Active or ComplianceStatuses.Approved or ComplianceStatuses.Draft or ComplianceStatuses.Review) &&
                (x.EffectiveDate is null || x.EffectiveDate <= today) && !string.IsNullOrWhiteSpace(x.VersionReference) &&
                !string.IsNullOrWhiteSpace(x.Location))
            .OrderByDescending(x => x.Status is ComplianceStatuses.Active or ComplianceStatuses.Approved)
            .FirstOrDefault();
        return (documents.Count > 0, document is null ? null :
            new(document.Id, document.Title, document.VersionReference!, document.Status, document.Location!));
    }
}
