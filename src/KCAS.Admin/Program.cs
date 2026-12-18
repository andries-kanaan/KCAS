using System.Net;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Negotiate;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using KCAS.Admin.Components;
using KCAS.Admin.Components.Account;
using KCAS.Admin.Data;
using KCAS.Admin.LegacyImport;
using KCAS.Admin.Security;

var builder = WebApplication.CreateBuilder(args);

builder.Logging.ClearProviders();
builder.Logging.AddConsole();
builder.Logging.AddDebug();

builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
    options.KnownProxies.Add(IPAddress.Loopback);
    options.KnownProxies.Add(IPAddress.IPv6Loopback);
});

// Add services to the container.
builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents();

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(builder.Environment.ContentRootPath, "App_Data", "DataProtectionKeys")));

builder.Services.AddCascadingAuthenticationState();
builder.Services.AddScoped<IdentityRedirectManager>();
builder.Services.AddScoped<AuthenticationStateProvider, IdentityRevalidatingAuthenticationStateProvider>();

builder.Services.AddAuthentication(options =>
    {
        options.DefaultScheme = IdentityConstants.ApplicationScheme;
        options.DefaultSignInScheme = IdentityConstants.ExternalScheme;
    })
    .AddIdentityCookies();

if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddAuthentication()
        .AddNegotiate();
}

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(KcasPolicies.AdministratorOnly, policy =>
        policy.RequireRole(KcasRoles.Administrator));
    options.AddPolicy(KcasPolicies.ApprovedAccount, policy =>
        policy.RequireAuthenticatedUser().AddRequirements(new ApprovedAccountRequirement()));
    options.AddPolicy(KcasPolicies.PerformanceFeesView, policy => policy.RequireAuthenticatedUser().RequireAssertion(context =>
        context.User.HasClaim(KcasClaimTypes.Permission, KcasPermissions.InvestmentsView) ||
        context.User.HasClaim(KcasClaimTypes.Permission, KcasPermissions.ComplianceManage) &&
        (context.User.IsInRole(KcasRoles.ComplianceAdministrator) || context.User.IsInRole(KcasRoles.ComplianceApprover))));
    foreach (var permission in KcasPermissions.All)
    {
        options.AddPolicy(permission, policy =>
        {
            if (permission.StartsWith("Employees.", StringComparison.Ordinal))
                policy.RequireAuthenticatedUser().AddRequirements(new EmployeePermissionRequirement(permission));
            else policy.RequireClaim(KcasClaimTypes.Permission, permission);
        });
    }
});
builder.Services.AddScoped<IAuthorizationHandler, EmployeePermissionAuthorizationHandler>();
builder.Services.AddScoped<IAuthorizationHandler, ApprovedAccountAuthorizationHandler>();

var connectionString = builder.Configuration.GetConnectionString("DefaultConnection") ?? throw new InvalidOperationException("Connection string 'DefaultConnection' not found.");
builder.Services.AddDbContext<ApplicationDbContext>(options =>
    options.UseMySQL(connectionString));
builder.Services.AddDbContextFactory<ApplicationDbContext>(options =>
    options.UseMySQL(connectionString), ServiceLifetime.Scoped);
builder.Services.AddScoped(provider =>
    new ClientSearchService(provider.GetRequiredService<IDbContextFactory<ApplicationDbContext>>()));
builder.Services.AddScoped<ClientCodeGenerator>();
builder.Services.AddScoped<ClientOperationsService>();
builder.Services.AddScoped<ClientOnboardingService>();
builder.Services.AddScoped<ClientBraRiskReportService>();
builder.Services.AddScoped<ClientVisibilityService>();
builder.Services.AddScoped<InvestmentSummaryService>();
builder.Services.AddScoped<IalMonthlyBalanceService>();
builder.Services.AddScoped<AimsMonthlyBalanceService>();
builder.Services.AddScoped<IalLegacyExportService>();
builder.Services.AddScoped<IalBalanceHistory>();
builder.Services.AddScoped<IalExchangeRates>();
builder.Services.AddHttpClient("IalOfficialExchangeRates", http => http.Timeout = TimeSpan.FromSeconds(8));
builder.Services.AddScoped<FundModelService>();
builder.Services.AddScoped<FundValuationService>();
builder.Services.AddScoped<FundWrapAllocationService>();
builder.Services.AddScoped<FundWrapHistoryService>();
builder.Services.AddScoped<FundNavHistoryService>();
builder.Services.AddScoped<FundModelTransferService>();
builder.Services.AddScoped<AumProjectionService>();
builder.Services.AddScoped<RetirementPlanService>();
builder.Services.AddScoped<FundModelRuntime>();
builder.Services.AddHttpClient("FundPublicPrices", client =>
{
    client.Timeout = TimeSpan.FromSeconds(30);
    client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 KCAS/1.0");
}).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All });
builder.Services.AddMemoryCache();
builder.Services.AddSingleton<FundModelMarketPrices>();
builder.Services.AddScoped<FundModelPriceRefreshService>();
if (!builder.Environment.IsEnvironment("Testing")) builder.Services.AddHostedService<FundModelJob>();
builder.Services.AddScoped<InvestmentReturnService>();
builder.Services.AddScoped<InvestmentFundingService>();
builder.Services.AddScoped<PerformanceFeeService>();
builder.Services.AddScoped<PerformanceFeeExports>();
builder.Services.AddScoped<InvestmentReconciliationService>();
builder.Services.AddScoped<ClientReviewTransferService>();
builder.Services.AddScoped<ClientDuplicateReviewTransferService>();
builder.Services.AddScoped<ClientReviewFamilyTransferService>();
builder.Services.AddScoped<ComplianceService>();
builder.Services.AddScoped<ClientEvidenceReadinessService>();
builder.Services.AddScoped<ClientEntityOwnershipService>();
builder.Services.AddScoped<ClientRiskAssessmentService>();
builder.Services.AddScoped<ClientOperationalVerificationService>();
builder.Services.AddScoped<ClientInactivityService>();
builder.Services.AddScoped<ClientPopulationSnapshot>();
builder.Services.AddScoped<ClientComplianceReviewService>();
builder.Services.AddScoped<ClientAdviceService>();
builder.Services.AddScoped<ClientAdvicePreparationService>();
builder.Services.AddScoped<ClientAdviceTransferService>();
builder.Services.AddSingleton<DocumentPathDisplayService>();
builder.Services.AddScoped<BusinessRiskAssessmentService>();
builder.Services.AddScoped<RmcpService>();
builder.Services.AddScoped<ComplianceWorkService>();
builder.Services.AddSingleton<InsuranceFiles>();
builder.Services.AddScoped<InsuranceService>();
builder.Services.AddScoped<UserActionService>();
builder.Services.AddScoped<ClientSanctionsCoverageService>();
builder.Services.AddOptions<SanctionsAutomationOptions>().BindConfiguration(SanctionsAutomationOptions.Section)
    .Validate(o => o.PollIntervalMinutes is >= 1 and <= 1440 && o.MaximumSourceAgeHours is >= 1 and <= 168 &&
        o.MinimumIndividuals >= 1 && o.MinimumEntities >= 1, "Invalid sanctions refresh configuration.").ValidateOnStart();
builder.Services.AddSingleton<SanctionsAutomationLock>();
builder.Services.AddHttpClient<ISanctionsFeed, OfficialSanctionsFeed>(http => http.Timeout = TimeSpan.FromSeconds(90))
    .ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
builder.Services.AddScoped<SanctionsAutomationService>();
builder.Services.AddScoped<ComplaintRegisterService>();
builder.Services.AddSingleton<EmployeeEvidenceFiles>();
builder.Services.AddScoped<EmployeeComplianceService>();
builder.Services.AddScoped<EmployeeTransferService>();
if (!builder.Environment.IsEnvironment("Testing"))
{
    builder.Services.AddHostedService<EmployeeReviewReminderJob>();
    builder.Services.AddHostedService<ClientInactivityJob>();
    builder.Services.AddHostedService<InsuranceReminderJob>();
    builder.Services.AddHostedService<SanctionsAutomationJob>();
}
builder.Services.AddScoped<InspectionService>();
builder.Services.AddScoped<GoAmlDailyCheckService>();
builder.Services.AddOptions<GoAmlReminderOptions>().BindConfiguration("GoAmlReminders")
    .PostConfigure(options => options.ApplyEnvironment(builder.Environment.EnvironmentName));
builder.Services.AddOptions<GoAmlSmtpOptions>().BindConfiguration("Email:Smtp");
builder.Services.AddSingleton<TimeProvider>(TimeProvider.System);
builder.Services.AddScoped<IGoAmlEmailSender, GoAmlSmtpEmailSender>();
builder.Services.AddScoped<GoAmlReminderService>();
if (!builder.Environment.IsEnvironment("Testing")) builder.Services.AddHostedService<GoAmlReminderJob>();
builder.Services.AddScoped<GoAmlTransferService>();
builder.Services.AddScoped<ComplianceProgrammeTransferService>();
builder.Services.AddSingleton<ClientEvidenceScanCoordinator>();
builder.Services.AddScoped<LegacyImportWebService>();
builder.Services.AddDatabaseDeveloperPageExceptionFilter();

builder.Services.AddIdentityCore<ApplicationUser>(options =>
    {
        options.SignIn.RequireConfirmedAccount = false;
        options.Stores.SchemaVersion = IdentitySchemaVersions.Version2;
        options.Stores.MaxLengthForKeys = 64;
        options.User.AllowedUserNameCharacters += "\\";
    })
    .AddRoles<IdentityRole>()
    .AddEntityFrameworkStores<ApplicationDbContext>()
    .AddSignInManager()
    .AddDefaultTokenProviders();

builder.Services.AddSingleton<IEmailSender<ApplicationUser>, IdentityNoOpEmailSender>();

var app = builder.Build();
app.MapFundModelReports();
app.MapAumProjectionReports();
app.MapRetirementWorkspace();
var webRoot = app.Environment.WebRootPath;

if (app.Configuration.GetValue("Database:MigrateOnStartup", false))
{
    using var scope = app.Services.CreateScope();
    var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
    await db.Database.MigrateAsync();
}

await KcasSecuritySeeder.SeedAsync(app.Services);
await ComplianceFoundationSeeder.SeedAsync(app.Services);
await FscaInspectionSeeder.SeedAsync(app.Services);

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseMigrationsEndPoint();
}
else
{
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);
app.UseForwardedHeaders();
app.UseHttpsRedirection();
app.UseStaticFiles();

app.UseAuthentication();
app.UseAuthorization();
app.UseAntiforgery();

app.MapGet("/kcas.css", () =>
    Results.Text(File.ReadAllText(Path.Combine(webRoot, "app.css")), "text/css"));

app.MapGet("/kcas-bootstrap.css", () =>
    Results.Text(File.ReadAllText(Path.Combine(webRoot, "lib", "bootstrap", "dist", "css", "bootstrap.min.css")), "text/css"));

app.MapGet("/health/live", () => Results.Ok(new { status = "Healthy" }));
app.MapGet("/compliance/sanctions/snapshots/{id:int}/file", async Task<IResult> (int id, HttpContext context, SanctionsAutomationService sanctions) =>
{
    try
    {
        var snapshot = await sanctions.SnapshotAsync(id, context.User);
        return snapshot is null ? Results.NotFound() : Results.File(snapshot.Payload, "application/xml", $"FIC-UN-sanctions-snapshot-{id}.xml");
    }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
}).RequireAuthorization(KcasPermissions.ComplianceView);
app.MapGet("/compliance/complaints/export", async Task<IResult> (HttpContext context, ComplaintRegisterService complaints, string? search, string? status, DateOnly? from, DateOnly? to) =>
{
    try { return Results.File(await complaints.ExportCsvAsync(context.User, search, status, from, to), "text/csv", $"KCAS-complaints-{DateTime.Today:yyyy-MM-dd}.csv"); }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
    catch (System.ComponentModel.DataAnnotations.ValidationException ex) { return Results.BadRequest(ex.Message); }
}).RequireAuthorization(KcasPermissions.ComplianceView);
app.MapGet("/compliance/employees/transfers/{id}/download", async Task<IResult> (
    string id, HttpContext context, EmployeeTransferService transfers) =>
{
    try
    {
        var result = await transfers.DownloadAsync(id, context.User);
        return result is null ? Results.NotFound() : Results.File(result.Value.Content, "application/octet-stream", result.Value.FileName);
    }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
}).RequireAuthorization(KcasPermissions.EmployeesTransfer);
app.MapGet("/compliance/employees/documents/{id:int}/file", async Task<IResult> (
    int id, HttpContext context, EmployeeComplianceService employees) =>
{
    try
    {
        var evidence = await employees.OpenDocumentAsync(id, context.User);
        if (evidence is null) return Results.NotFound();
        var types = new FileExtensionContentTypeProvider();
        if (!types.TryGetContentType(evidence.Value.FileName, out var contentType)) contentType = "application/octet-stream";
        return Results.File(evidence.Value.Stream, contentType, enableRangeProcessing: true);
    }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
    catch (System.ComponentModel.DataAnnotations.ValidationException ex) { return Results.BadRequest(ex.Message); }
}).RequireAuthorization(KcasPermissions.EmployeesView);
app.MapGet("/compliance/employees/checks/{id:int}/file", async Task<IResult> (
    int id, HttpContext context, EmployeeComplianceService employees) =>
{
    try
    {
        var evidence = await employees.OpenEvidenceAsync(id, context.User);
        if (evidence is null) return Results.NotFound();
        var types = new FileExtensionContentTypeProvider();
        if (!types.TryGetContentType(evidence.Value.FileName, out var contentType)) contentType = "application/octet-stream";
        return Results.File(evidence.Value.Stream, contentType, enableRangeProcessing: true);
    }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
    catch (System.ComponentModel.DataAnnotations.ValidationException ex) { return Results.BadRequest(ex.Message); }
}).RequireAuthorization(KcasPermissions.EmployeesView);
app.MapGet("/health/ready", async (ApplicationDbContext db, CancellationToken cancellationToken) =>
    await db.Database.CanConnectAsync(cancellationToken)
        ? Results.Ok(new { status = "Healthy" })
        : Results.Json(new { status = "Unhealthy" }, statusCode: StatusCodes.Status503ServiceUnavailable));

app.MapGet("/client-evidence/items/{id:int}/file", async Task<IResult> (int id, ApplicationDbContext db, CancellationToken cancellationToken) =>
{
    var item = await db.ClientEvidenceItems.AsNoTracking()
        .Where(item => item.Id == id)
        .Select(item => new
        {
            item.SourcePath,
            item.RelativePath,
            item.FileName,
            item.Client.ClientFolder
        })
        .SingleOrDefaultAsync(cancellationToken);
    var activeServerRoot = await db.ClientEvidenceScanRoots.AsNoTracking()
        .Where(root => root.IsActive)
        .OrderByDescending(root => root.Id)
        .Select(root => root.RootPath)
        .FirstOrDefaultAsync(cancellationToken);
    var resolvedPath = item is null
        ? null
        : ClientEvidenceFileResolver.ResolveExistingPath(
            item.SourcePath, item.RelativePath, item.FileName, item.ClientFolder, activeServerRoot);
    if (resolvedPath is null)
    {
        return Results.NotFound();
    }

    var contentTypeProvider = new FileExtensionContentTypeProvider();
    if (!contentTypeProvider.TryGetContentType(resolvedPath, out var contentType))
    {
        contentType = "application/octet-stream";
    }

    return Results.File(File.OpenRead(resolvedPath), contentType, enableRangeProcessing: true);
}).RequireAuthorization(KcasPermissions.ComplianceView);

app.MapGet("/compliance/insurance/documents/{id:int}/file", async Task<IResult> (int id, ApplicationDbContext db, InsuranceFiles files, CancellationToken cancellationToken) =>
{
    var document = await db.InsuranceDocuments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
    if (document is null) return Results.NotFound();
    try
    {
        var path = files.Resolve(document.RelativePath);
        if (!File.Exists(path)) return Results.NotFound("The mapped PI cover document is missing.");
        if (await files.FingerprintAsync(document.RelativePath, cancellationToken) != document.Sha256)
            return Results.Conflict("This file differs from the reviewed document. Refresh the controlled link before use.");
        var types = new FileExtensionContentTypeProvider();
        if (!types.TryGetContentType(path, out var contentType)) contentType = "application/octet-stream";
        return Results.File(File.OpenRead(path), contentType, enableRangeProcessing: true);
    }
    catch (System.ComponentModel.DataAnnotations.ValidationException) { return Results.NotFound(); }
}).RequireAuthorization(KcasPermissions.ComplianceView);

app.MapGet("/compliance/evidence/{id:int}/file", async Task<IResult> (int id, ApplicationDbContext db, CancellationToken cancellationToken) =>
{
    var evidence = await db.ComplianceEvidence.AsNoTracking().SingleOrDefaultAsync(item => item.Id == id, cancellationToken);
    if (evidence is null || string.IsNullOrWhiteSpace(evidence.Location) || !File.Exists(evidence.Location))
    {
        return Results.NotFound();
    }

    var contentTypeProvider = new FileExtensionContentTypeProvider();
    if (!contentTypeProvider.TryGetContentType(evidence.Location, out var contentType))
    {
        contentType = "application/octet-stream";
    }

    return Results.File(File.OpenRead(evidence.Location), contentType, enableRangeProcessing: true);
}).RequireAuthorization(KcasPermissions.ComplianceView);

app.MapPost("/compliance/goaml/open", async Task<IResult> (HttpContext context,
    IAntiforgery antiforgery, GoAmlDailyCheckService goAml) =>
{
    try { await antiforgery.ValidateRequestAsync(context); }
    catch (AntiforgeryValidationException) { return Results.BadRequest("Reload KCAS before opening goAML."); }
    var portal = await goAml.RecordAccessAsync(context.User.Identity?.Name);
    return Results.Redirect(portal);
}).RequireAuthorization(KcasPermissions.ComplianceManage);

app.MapPost("/imports/{runId:long}/kyc-schedules/approve", async Task<IResult> (
    long runId, HttpContext context, IAntiforgery antiforgery, LegacyImportWebService imports) =>
{
    try { await antiforgery.ValidateRequestAsync(context); }
    catch (AntiforgeryValidationException) { return Results.BadRequest("Reload the import scan before approving a KYC schedule."); }

    var form = await context.Request.ReadFormAsync();
    var selected = form["selectedClientIds"];
    if (runId <= 0 || selected.Count is 0 or > 100)
        return Results.BadRequest("Select between 1 and 100 KYC schedules to approve.");
    var selections = new List<LegacyKycScheduleSelection>(selected.Count);
    var seen = new HashSet<int>();
    foreach (var value in selected)
    {
        if (!int.TryParse(value, out var legacyClientId) || legacyClientId <= 0 || !seen.Add(legacyClientId))
            return Results.BadRequest("The schedule selection is invalid. Return to the scan and try again.");
        var stamp = form[$"stamp_{legacyClientId}"];
        var reason = form[$"reason_{legacyClientId}"].ToString().Trim();
        if (stamp.Count != 1 || stamp[0] is not { Length: 64 } hash || !hash.All(Uri.IsHexDigit) || reason.Length is 0 or > 1000)
            return Results.BadRequest("Enter a review reason for each selected KYC schedule before approving.");
        selections.Add(new(legacyClientId, hash, reason));
    }

    try
    {
        var job = await imports.StartKycScheduleApprovalAsync(runId, selections, context.User, context.RequestAborted);
        return Results.Redirect($"/imports/{runId}/kyc-schedules/jobs/{job.Id:D}");
    }
    catch (UnauthorizedAccessException)
    {
        return Results.Forbid();
    }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "KYC schedule batch approval could not start for import run {RunId}.", runId);
        return Results.Redirect($"/imports/{runId}?kycApprovalError=1#kyc-schedules");
    }
}).RequireAuthorization(KcasPolicies.AdministratorOnly, KcasPermissions.LegacyImportsApply);

app.MapGet("/imports/{runId:long}/kyc-schedules/jobs/{jobId:guid}", IResult (
    long runId, Guid jobId, HttpContext context, LegacyImportWebService imports) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var scan = $"/imports/{runId}";
    if (imports.GetKycScheduleJob(jobId, runId, context.User) is not { } approval || approval.IsFailed)
        return Results.Redirect($"{scan}?kycApprovalError=1#kyc-schedules");
    if (approval.IsCompleted)
        return Results.Redirect($"{scan}?kycApprovalJob={jobId:D}#kyc-schedules");

    var statusUrl = $"{scan}/kyc-schedules/jobs/{jobId:D}";
    var message = System.Net.WebUtility.HtmlEncode(approval.Message);
    return Results.Content($"""
        <!doctype html>
        <html lang="en">
          <head>
            <meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="refresh" content="3;url={statusUrl}">
            <title>KCAS | Approving KYC schedules</title>
          </head>
          <body class="p-4" style="font: 1rem system-ui, sans-serif">
            <main>
              <h1>Approving KYC schedules</h1>
              <p role="status">{message}</p>
              <p><progress max="100" value="{approval.Percent}" aria-label="Approval progress"></progress></p>
              <p><a href="{statusUrl}">Check status</a></p>
            </main>
          </body>
        </html>
        """, "text/html");
}).RequireAuthorization(KcasPolicies.AdministratorOnly, KcasPermissions.LegacyImportsApply);

app.MapGet("/compliance/goaml/checks/{id:int}/evidence", async Task<IResult> (
    int id,
    GoAmlDailyCheckService goAml,
    CancellationToken cancellationToken) =>
{
    var evidence = await goAml.OpenEvidenceAsync(id, cancellationToken);
    return evidence is null
        ? Results.NotFound()
        : Results.File(evidence.Stream, evidence.ContentType, evidence.FileName, enableRangeProcessing: true);
}).RequireAuthorization(KcasPermissions.ComplianceView);

app.MapGet("/compliance/goaml/transfers/{packageId}/download", async Task<IResult> (
    string packageId,
    ApplicationDbContext db,
    CancellationToken cancellationToken) =>
{
    var record = await db.GoAmlTransferRecords.AsNoTracking()
        .SingleOrDefaultAsync(item =>
            item.Direction == GoAmlTransferDirections.Outgoing &&
            item.PackageId == packageId,
            cancellationToken);
    if (record is null || !File.Exists(record.StoragePath))
    {
        return Results.NotFound();
    }

    return Results.File(
        record.StoragePath,
        "application/vnd.kcas.goaml-transfer",
        record.FileName);
}).RequireAuthorization(KcasPolicies.AdministratorOnly);

app.MapGet("/compliance/programme-transfers/{packageId}/download", async Task<IResult> (
    string packageId,
    ComplianceProgrammeTransferService transfers,
    CancellationToken cancellationToken) =>
{
    var package = await transfers.OpenExportAsync(packageId, cancellationToken);
    if (package is null)
    {
        return Results.NotFound();
    }

    return Results.File(
        package.StoragePath,
        "application/vnd.kcas.compliance-programme",
        package.FileName);
}).RequireAuthorization(KcasPolicies.AdministratorOnly);

app.MapGet("/investments/performance-fees/{profileId:int}/claims/{claimId:int}/preview.pdf", async Task<IResult> (
    int profileId, int claimId, HttpContext context, PerformanceFeeExports exports) =>
{
    try { return Results.File(await exports.PreviewAsync(profileId, claimId, context.User), "application/pdf", $"KCAS-PDF-draft-{claimId}.pdf"); }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
    catch (InvalidOperationException) { return Results.NotFound(); }
}).RequireAuthorization(KcasPolicies.PerformanceFeesView);

app.MapGet("/investments/performance-fees/{profileId:int}/mandates/{key}.pdf", async Task<IResult> (
    int profileId, string key, HttpContext context, PerformanceFeeService service) =>
{
    if (key.Length != 64 || !key.All(Uri.IsHexDigit)) return Results.NotFound();
    try
    {
        var file = await service.OpenMandateDocumentAsync(profileId, key, context.User);
        if (file is null) return Results.NotFound();
        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.File(file, "application/pdf", enableRangeProcessing: true);
    }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
    catch (InvalidOperationException) { return Results.NotFound(); }
}).RequireAuthorization(KcasPolicies.PerformanceFeesView);

app.MapGet("/investments/performance-fees/{profileId:int}/statements/{statementId:int}/original.xlsx", async Task<IResult> (
    int profileId, int statementId, HttpContext context, PerformanceFeeService service) =>
{
    try { var file = await service.DownloadStatementAsync(profileId, statementId, context.User); return Results.File(file.Content, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", file.FileName); }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
    catch (InvalidOperationException) { return Results.NotFound(); }
}).RequireAuthorization(KcasPolicies.PerformanceFeesView);

app.MapGet("/investments/performance-fees/client-preview.zip", async Task<IResult> (
    int profileId, string ids, HttpContext context, PerformanceFeeExports exports) =>
{
    var parts = ids.Split(',', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length is 0 or > 200 || parts.Any(x => !int.TryParse(x, out var id) || id <= 0)) return Results.BadRequest("Select valid client drafts.");
    try { return Results.File(await exports.ClientPreviewAsync(profileId, parts.Select(int.Parse).ToArray(), context.User), "application/zip", $"KCAS-client-PDF-review-DRAFT-{DateTime.Today:yyyy-MM-dd}.zip"); }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
    catch (System.ComponentModel.DataAnnotations.ValidationException ex) { return Results.BadRequest(ex.Message); }
}).RequireAuthorization(KcasPolicies.PerformanceFeesView);

app.MapGet("/investments/performance-fees/client-summary.pdf", async Task<IResult> (
    int profileId, string ids, bool? draft, HttpContext context, PerformanceFeeExports exports) =>
{
    var parts = ids.Split(',', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length is 0 or > 200 || parts.Any(x => !int.TryParse(x, out var id) || id <= 0)) return Results.BadRequest("Select valid client calculations.");
    try { return Results.File(await exports.ClientSummaryAsync(profileId, parts.Select(int.Parse).ToArray(), context.User, draft ?? true), "application/pdf", $"KCAS-client-PDF-summary-{(draft ?? true ? "DRAFT-" : "")}{DateTime.Today:yyyy-MM-dd}.pdf"); }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
    catch (System.ComponentModel.DataAnnotations.ValidationException ex) { return Results.BadRequest(ex.Message); }
}).RequireAuthorization(KcasPolicies.PerformanceFeesView);

app.MapGet("/investments/performance-fees/client-report.zip", async Task<IResult> (
    int profileId, string ids, HttpContext context, PerformanceFeeExports exports) =>
{
    var parts = ids.Split(',', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length is 0 or > 200 || parts.Any(x => !int.TryParse(x, out var id) || id <= 0)) return Results.BadRequest("Select valid client reviews.");
    try { return Results.File(await exports.ClientReportAsync(profileId, parts.Select(int.Parse).ToArray(), context.User), "application/zip", $"KCAS-client-PDF-review-{DateTime.Today:yyyy-MM-dd}.zip"); }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
    catch (System.ComponentModel.DataAnnotations.ValidationException ex) { return Results.BadRequest(ex.Message); }
}).RequireAuthorization(KcasPermissions.InvestmentsManage);

app.MapGet("/investments/performance-fees/submission.zip", async Task<IResult> (
    string ids, HttpContext context, PerformanceFeeExports exports) =>
{
    var parts = ids.Split(',', StringSplitOptions.RemoveEmptyEntries);
    if (parts.Length is 0 or > 200 || parts.Any(x => !int.TryParse(x, out var id) || id <= 0)) return Results.BadRequest("Select valid approved claims.");
    try { return Results.File(await exports.PackageAsync(parts.Select(int.Parse).ToArray(), context.User), "application/zip", $"KCAS-PDF-claims-{DateTime.Today:yyyy-MM-dd}.zip"); }
    catch (UnauthorizedAccessException) { return Results.Forbid(); }
    catch (System.ComponentModel.DataAnnotations.ValidationException ex) { return Results.BadRequest(ex.Message); }
}).RequireAuthorization(KcasPermissions.InvestmentsManage);

app.MapGet("/investments/monthly-balance-import/aims/{id:long}/kanaanclients", async Task<IResult> (
    long id, AimsMonthlyBalanceService imports, HttpContext context) =>
{
    try
    {
        var csv = await imports.DownloadAsync(id, context.User);
        return csv is null ? Results.NotFound() : Results.File(csv, "text/csv; charset=utf-8", "aims.csv");
    }
    catch (UnauthorizedAccessException)
    {
        return Results.Forbid();
    }
}).RequireAuthorization(KcasPolicies.AdministratorOnly);

app.MapGet("/investments/monthly-balance-import/{id:long}/kanaanclients.zip", async Task<IResult> (
    long id, HttpContext context, IalMonthlyBalanceService imports) =>
{
    try
    {
        var bundle = await imports.LegacyBundleAsync(id, context.User);
        return bundle is { } file
            ? Results.File(file.Bytes, "application/zip", $"IAL-KanaanClients-{file.Date:yyyy-MM-dd}.zip")
            : Results.NotFound();
    }
    catch (UnauthorizedAccessException)
    {
        return Results.Forbid();
    }
}).RequireAuthorization(KcasPolicies.AdministratorOnly);

app.MapGet("/investments/summary.csv", async Task<IResult> (
    HttpContext context,
    InvestmentSummaryService investments,
    CancellationToken cancellationToken) =>
{
    var query = ParseInvestmentSummaryQuery(context.Request.Query);
    var csv = await investments.ExportCsvAsync(query, cancellationToken);
    return Results.File(
        csv,
        "text/csv; charset=utf-8",
        $"KCAS-investment-summary-{DateTime.Today:yyyy-MM-dd}.csv");
}).RequireAuthorization(KcasPermissions.InvestmentsView);

app.MapGet("/investments/summary.pdf", async Task<IResult> (
    HttpContext context,
    InvestmentSummaryService investments,
    CancellationToken cancellationToken) =>
{
    var query = ParseInvestmentSummaryQuery(context.Request.Query);
    var pdf = await investments.ExportPdfAsync(query, cancellationToken);
    return Results.File(
        pdf,
        "application/pdf",
        $"KCAS-investment-summary-{DateTime.Today:yyyy-MM-dd}.pdf");
}).RequireAuthorization(KcasPermissions.InvestmentsView);

app.MapGet("/advice/{caseId:int}/record.pdf", async Task<IResult> (
    int caseId,
    ClientAdviceService advice) =>
{
    var pdf = await advice.ExportPdfAsync(caseId);
    return Results.File(pdf, "application/pdf", $"KCAS-advice-record-{caseId}-{DateTime.Today:yyyy-MM-dd}.pdf");
}).RequireAuthorization(KcasPermissions.AdviceView);

app.MapGet("/advice/{caseId:int}/draft-preview.pdf", async Task<IResult> (
    int caseId,
    HttpContext context,
    ClientAdviceService advice) =>
{
    var pdf = await advice.ExportDraftPreviewPdfAsync(caseId, context.User.Identity?.Name);
    return Results.File(pdf, "application/pdf", $"DRAFT-KCAS-advice-record-{caseId}-{DateTime.Today:yyyy-MM-dd}.pdf");
}).RequireAuthorization(KcasPermissions.AdvicePrepare);

app.MapGet("/advice/{caseId:int}/approved-sample.pdf", async Task<IResult> (
    int caseId,
    ClientAdviceService advice) =>
{
    var pdf = await advice.ExportApprovedSamplePdfAsync(caseId);
    return Results.File(pdf, "application/pdf", $"SAMPLE-KCAS-advice-record-{caseId}-{DateTime.Today:yyyy-MM-dd}.pdf");
}).RequireAuthorization(KcasPermissions.AdvicePrepare);

app.MapGet("/advice/{caseId:int}/review-manifest.json", async Task<IResult> (
    int caseId,
    ClientAdviceService advice) =>
{
    var json = await advice.ExportReviewManifestAsync(caseId);
    return Results.File(json, "application/json", $"KCAS-advice-review-{caseId}.json");
}).RequireAuthorization(KcasPermissions.AdviceView);

app.MapGet("/advice/documents/{id:int}/file", async Task<IResult> (
    int id,
    ApplicationDbContext db,
    CancellationToken cancellationToken) =>
{
    var document = await db.ClientAdviceDocuments.AsNoTracking()
        .Where(item => item.Id == id)
        .Select(item => new { item.SourcePath, item.FileName, item.Client.ClientFolder })
        .SingleOrDefaultAsync(cancellationToken);
    var activeServerRoot = await db.ClientEvidenceScanRoots.AsNoTracking()
        .Where(root => root.IsActive).OrderByDescending(root => root.Id)
        .Select(root => root.RootPath).FirstOrDefaultAsync(cancellationToken);
    var path = document is null ? null : ClientEvidenceFileResolver.ResolveExistingPath(
        document.SourcePath, null, document.FileName, document.ClientFolder, activeServerRoot);
    if (path is null) return Results.NotFound();
    var contentTypes = new FileExtensionContentTypeProvider();
    if (!contentTypes.TryGetContentType(path, out var contentType)) contentType = "application/octet-stream";
    return Results.File(File.OpenRead(path), contentType, enableRangeProcessing: true);
}).RequireAuthorization(KcasPermissions.AdviceView);

app.MapGet("/advice/transfers/{packageId}/download", async Task<IResult> (
    string packageId,
    ClientAdviceTransferService transfers,
    CancellationToken cancellationToken) =>
{
    var package = await transfers.OpenExportAsync(packageId, cancellationToken);
    return package is null
        ? Results.NotFound()
        : Results.File(package.Path, "application/vnd.kcas.client-advice", package.FileName);
}).RequireAuthorization(KcasPolicies.AdministratorOnly);

app.MapGet("/clients/operational-review/population.zip", async Task<IResult> (
    HttpContext context, ClientPopulationSnapshot population, CancellationToken cancellationToken) =>
{
    context.Response.Headers.CacheControl = "no-store";
    var snapshot = await population.ExportAsync(context.Request.Host.Value ?? "Not recorded", cancellationToken);
    return Results.File(snapshot.Contents, "application/zip", snapshot.FileName);
}).RequireAuthorization(KcasPolicies.AdministratorOnly, KcasPermissions.ClientsView);

app.MapGet("/compliance/client-risk/register.csv", async Task<IResult> (
    HttpContext context,
    ClientRiskAssessmentService risk,
    CancellationToken cancellationToken) =>
{
    var query = ParseClientRiskRegisterQuery(context.Request.Query);
    var csv = await risk.ExportRegisterCsvAsync(query, cancellationToken);
    var asAtDate = query.AsAtDate ?? DateOnly.FromDateTime(DateTime.Today);
    return Results.File(
        csv,
        "text/csv; charset=utf-8",
        $"KCAS-client-risk-register-{asAtDate:yyyy-MM-dd}.csv");
}).RequireAuthorization(KcasPermissions.RiskAssessmentsView);

app.MapGet("/compliance/client-risk/register.json", async Task<IResult> (
    HttpContext context,
    ClientRiskAssessmentService risk,
    CancellationToken cancellationToken) =>
{
    var query = ParseClientRiskRegisterQuery(context.Request.Query);
    var snapshot = await risk.ExportRegisterSnapshotAsync(query, cancellationToken);
    var asAtDate = query.AsAtDate ?? DateOnly.FromDateTime(DateTime.Today);
    return Results.File(
        snapshot,
        "application/json",
        $"KCAS-client-risk-register-{asAtDate:yyyy-MM-dd}.json");
}).RequireAuthorization(KcasPermissions.InspectionsExport);

app.MapGet("/compliance/review-transfers/{packageId}/download", async Task<IResult> (
    string packageId,
    ApplicationDbContext db,
    CancellationToken cancellationToken) =>
{
    var record = await db.ClientReviewTransferRecords.AsNoTracking()
        .SingleOrDefaultAsync(item =>
            item.Direction == ClientReviewTransferDirections.Outgoing &&
            item.PackageId == packageId,
            cancellationToken);
    if (record is null || !File.Exists(record.StoragePath))
    {
        return Results.NotFound();
    }

    var contentType = record.FileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
        ? "application/zip"
        : "application/vnd.kcas.client-review";
    return Results.File(
        record.StoragePath,
        contentType,
        record.FileName);
}).RequireAuthorization(KcasPolicies.AdministratorOnly);

app.MapGet("/compliance/inspections/{id:int}/export.json", async Task<IResult> (int id, InspectionService inspections) =>
{
    var pack = await inspections.LoadPrintableAsync(id);
    var safeReference = string.Concat(pack.Reference.Select(character =>
        char.IsLetterOrDigit(character) || character is '-' or '_' ? character : '-'));
    return Results.File(
        Encoding.UTF8.GetBytes(pack.SnapshotJson),
        "application/json",
        $"KCAS-inspection-{safeReference}.json");
}).RequireAuthorization(KcasPermissions.InspectionsExport);

app.MapGet("/fund-models/transfers/{id}/download", async Task<IResult> (string id, FundModelTransferService transfers, HttpContext context) =>
{
    try { var file=await transfers.DownloadAsync(id,context.User);return file is null?Results.NotFound():Results.File(file.Value.Content,"application/octet-stream",file.Value.FileName); }
    catch(UnauthorizedAccessException){return Results.Forbid();}
}).RequireAuthorization(KcasPolicies.AdministratorOnly);
app.MapStaticAssets();
app.MapRazorComponents<App>()
    .AddInteractiveServerRenderMode();

// Add additional endpoints required by the Identity /Account Razor components.
app.MapAdditionalIdentityEndpoints();

if (!app.Environment.IsEnvironment("Testing"))
{
    app.MapGet("/Account/WindowsLogin", async (
        HttpContext context,
        UserManager<ApplicationUser> userManager,
        SignInManager<ApplicationUser> signInManager,
        RoleManager<IdentityRole> roleManager) =>
    {
        if (context.User.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(context.User.Identity.Name))
        {
            return Results.Challenge(
                new AuthenticationProperties { RedirectUri = context.Request.PathBase + context.Request.Path + context.Request.QueryString },
                [NegotiateDefaults.AuthenticationScheme]);
        }

        var windowsAccountName = context.User.Identity.Name;
        var user = await userManager.Users.SingleOrDefaultAsync(user => user.WindowsAccountName == windowsAccountName);
        if (user is null)
        {
            user = new ApplicationUser
            {
                UserName = windowsAccountName,
                WindowsAccountName = windowsAccountName,
                DisplayName = windowsAccountName,
                IsApproved = false,
                CreatedAtUtc = DateTime.UtcNow
            };

            var createResult = await userManager.CreateAsync(user);
            if (!createResult.Succeeded)
            {
                return Results.BadRequest(string.Join("; ", createResult.Errors.Select(error => error.Description)));
            }
        }

        await signInManager.SignInAsync(user, isPersistent: false);
        return Results.LocalRedirect(user.IsApproved
            ? await KcasPostLoginRedirects.GetApprovedUserPathAsync(userManager, roleManager, user)
            : "/Account/PendingApproval");
    })
    .RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = NegotiateDefaults.AuthenticationScheme });
}

app.Run();

static InvestmentSummaryQuery ParseInvestmentSummaryQuery(IQueryCollection values)
{
    var clientId = int.TryParse(values["clientId"], out var parsedClientId)
        ? parsedClientId
        : (int?)null;
    var sortDescending = bool.TryParse(values["sortDescending"], out var parsedSortDescending) &&
                         parsedSortDescending;
    var staleAfterDays = int.TryParse(values["staleAfterDays"], out var parsedStaleAfterDays)
        ? Math.Clamp(parsedStaleAfterDays, 1, 3650)
        : 90;
    var scope = values["scope"].ToString();
    if (scope is not (InvestmentSummaryScopes.Current or InvestmentSummaryScopes.Historical or InvestmentSummaryScopes.All))
    {
        scope = InvestmentSummaryScopes.Current;
    }

    return new InvestmentSummaryQuery(
        ClientId: clientId,
        KanaanId: values["kanaanId"],
        Search: values["search"],
        LifecycleStatus: values["lifecycleStatus"],
        FundName: values["fundName"],
        Administrator: values["administrator"],
        Scope: scope,
        SortColumn: string.IsNullOrWhiteSpace(values["sortColumn"]) ? "client" : values["sortColumn"].ToString(),
        SortDescending: sortDescending,
        StaleAfterDays: staleAfterDays);
}

static ClientRiskRegisterQuery ParseClientRiskRegisterQuery(IQueryCollection values)
{
    var asAtDate = DateOnly.TryParse(values["asAtDate"], out var parsedAsAtDate)
        ? parsedAsAtDate
        : DateOnly.FromDateTime(DateTime.Today);
    bool? requiresEdd = bool.TryParse(values["requiresEdd"], out var parsedRequiresEdd)
        ? parsedRequiresEdd
        : null;
    return new ClientRiskRegisterQuery(
        values["search"],
        values["rating"],
        values["status"],
        values["reviewState"],
        values["coverageState"],
        values["readinessState"],
        requiresEdd,
        asAtDate);
}

public partial class Program;
