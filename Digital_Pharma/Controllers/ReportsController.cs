using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using System.Security.Claims;
using DB.DBB;
using Digital_Pharma.Models;
using Digital_Pharma.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DigitalPharma.MVC.Controllers;

[Authorize]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
[AutoValidateAntiforgeryToken]
public class ReportsController(PharmaDbContext db, IDataProtectionProvider protection) : Controller
{
    private int UserId => int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);

    private sealed record ReportPreview(Guid Id, VisitReportPage Page);

    private ITimeLimitedDataProtector PreviewProtector() =>
        protection.CreateProtector("DigitalPharma.VisitReportPreview.v1", UserId.ToString()).ToTimeLimitedDataProtector();

    [HttpGet, Authorize(Roles = AccountRoles.Patient)]
    public IActionResult Index() => View(new VisitReportOptions { IncludeProfile = true });

    [HttpPost, Authorize(Roles = AccountRoles.Patient)]
    public async Task<IActionResult> Preview(VisitReportOptions options, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid) return View("Index", options);
        if (!(options.IncludeProfile || options.IncludeConditions || options.IncludeAllergies ||
              options.IncludeMedications || options.IncludeDoseSummary || options.IncludeRecentChecks))
        {
            ModelState.AddModelError("", "اختر قسماً واحداً على الأقل لإدراجه في التقرير.");
            return View("Index", options);
        }

        var patient = await db.Users.AsNoTracking().SingleAsync(u => u.Id == UserId, cancellationToken);
        var page = new VisitReportPage
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            PatientId = patient.Id,
            PatientName = options.IncludeProfile ? patient.UserName : null,
            PatientAge = options.IncludeProfile ? patient.Age : 0,
            PatientGender = options.IncludeProfile ? patient.Gender : null,
            Options = options
        };

        if (options.IncludeConditions)
        {
            var codes = await db.PatientConditions.AsNoTracking().Where(c => c.UserId == UserId)
                .Select(c => c.Code).ToListAsync(cancellationToken);
            page.Conditions = codes.Select(code => HealthCatalog.Conditions.FirstOrDefault(c => c.Code == code)?.Name ?? code).ToList();
        }
        if (options.IncludeAllergies)
            page.Allergies = await db.PatientAllergies.AsNoTracking().Where(a => a.UserId == UserId).OrderBy(a => a.Id).Select(a => new VisitReportAllergy(a.Name, a.Reaction, a.ReportedSeverity)).ToListAsync(cancellationToken);
        if (options.IncludeMedications)
            page.Medications = await db.UserMedications.AsNoTracking().Where(m => m.UserId == UserId && !m.IsStopped).OrderBy(m => m.DrugName).Select(m => new VisitReportMedication(m.DrugName, m.DoseAmount, m.DoseUnit, m.ScheduleKind, m.DailyTimes, m.Instructions)).ToListAsync(cancellationToken);
        if (options.IncludeDoseSummary)
        {
            var since = DateTime.Today.AddDays(-29);
            var doses = await db.DoseRecords.AsNoTracking().Where(d => d.UserId == UserId && d.Day >= since)
                .Select(d => d.Status).ToListAsync(cancellationToken);
            page.TakenLast30Days = doses.Count(s => s == "taken");
            page.SkippedLast30Days = doses.Count(s => s == "skipped");
        }
        if (options.IncludeRecentChecks)
            page.RecentChecks = await db.Searches.AsNoTracking().Where(s => s.UserId == UserId)
                .OrderByDescending(s => s.EvaluatedAt).ThenByDescending(s => s.SearchDate).Take(10)
                .Select(s => new VisitReportCheck(s.Drug1Name, s.Drug2Name, s.Severity, s.EvaluatedAt ?? new DateTimeOffset(s.SearchDate))).ToListAsync(cancellationToken);

        if (options.IncludeProfile)
            page.DoctorName = await db.CareLinks.AsNoTracking().Where(l => l.PatientId == UserId && l.Status == "active")
                .Select(l => l.Doctor.FullName).FirstOrDefaultAsync(cancellationToken);
        await PreparePreviewAsync(new ReportPreview(Guid.NewGuid(), page), cancellationToken);
        return View("Preview", page);
    }

    private async Task PreparePreviewAsync(ReportPreview preview, CancellationToken cancellationToken)
    {
        var recipients = await VisitReportAccess.ActiveLinks(db).AsNoTracking().Where(link => link.PatientId == UserId)
            .Select(link => new VisitReportRecipient(link.Id, link.Doctor.FullName)).ToListAsync(cancellationToken);
        ViewData["ReportRecipients"] = recipients.OrderBy(recipient => recipient.DoctorName).ToList();
        if (recipients.Count > 0)
            ViewData["ReportPreviewToken"] = PreviewProtector().Protect(JsonSerializer.Serialize(preview), TimeSpan.FromMinutes(30));
    }

    [HttpPost, Authorize(Roles = AccountRoles.Patient)]
    public async Task<IActionResult> Send(int linkId, string? previewToken, CancellationToken cancellationToken)
    {
        ReportPreview? preview;
        try
        {
            preview = string.IsNullOrEmpty(previewToken) ? null :
                JsonSerializer.Deserialize<ReportPreview>(PreviewProtector().Unprotect(previewToken));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            preview = null;
        }
        if (preview is null || preview.Page.PatientId != UserId)
        {
            ModelState.AddModelError("", "انتهت صلاحية المعاينة. افتح التقرير من جديد لإرساله.");
            return View("Index", new VisitReportOptions());
        }

        var sent = await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
            if (!await VisitReportAccess.ActiveLinks(db).AnyAsync(link => link.Id == linkId && link.PatientId == UserId, cancellationToken))
                return false;
            if (!await db.SharedVisitReports.AnyAsync(report => report.CareLinkId == linkId && report.PreviewId == preview.Id, cancellationToken))
            {
                db.SharedVisitReports.Add(new SharedVisitReport
                {
                    CareLinkId = linkId, PreviewId = preview.Id, SentAt = DateTimeOffset.UtcNow,
                    SnapshotJson = JsonSerializer.Serialize(preview.Page)
                });
                await db.SaveChangesAsync(cancellationToken);
            }
            await transaction.CommitAsync(cancellationToken);
            return true;
        });
        ViewData[sent ? "ReportSent" : "ReportSendError"] = sent
            ? "تم إرسال التقرير." : "لم يعد الطبيب مرتبطًا بملفك. اختر طبيبًا مرتبطًا لإرسال التقرير.";
        await PreparePreviewAsync(preview, cancellationToken);
        return View("Preview", preview.Page);
    }

    [HttpGet, Authorize(Roles = AccountRoles.Doctor)]
    public async Task<IActionResult> Inbox(CancellationToken cancellationToken)
    {
        var activeLinks = VisitReportAccess.ActiveLinks(db).Where(link => link.Doctor.UserId == UserId).Select(link => link.Id);
        var reports = await db.SharedVisitReports.AsNoTracking().Where(report => activeLinks.Contains(report.CareLinkId))
            .OrderByDescending(report => report.Id)
            .Select(report => new VisitReportInboxItem(report.Id, report.CareLink.Patient.UserName, report.SentAt, report.ReadAt == null))
            .ToListAsync(cancellationToken);
        return View(reports);
    }

    [HttpPost, Authorize(Roles = AccountRoles.Doctor)]
    public async Task<IActionResult> Read(long id, CancellationToken cancellationToken)
    {
        var activeLinks = VisitReportAccess.ActiveLinks(db).Where(link => link.Doctor.UserId == UserId).Select(link => link.Id);
        var visible = db.SharedVisitReports.Where(report => report.Id == id && activeLinks.Contains(report.CareLinkId));
        await visible.Where(report => report.ReadAt == null).ExecuteUpdateAsync(setters => setters
            .SetProperty(report => report.ReadAt, DateTimeOffset.UtcNow), cancellationToken);
        return RedirectToAction(nameof(Received), new { id });
    }

    [HttpGet, Authorize(Roles = AccountRoles.Doctor)]
    public async Task<IActionResult> Received(long id, CancellationToken cancellationToken)
    {
        var page = await LoadReceivedAsync(id, cancellationToken);
        if (page is null) return NotFound();
        ViewData["ReceivedReport"] = true;
        ViewData["ReceivedReportId"] = id;
        return View("Preview", page);
    }

    [HttpGet, Authorize(Roles = AccountRoles.Doctor)]
    public async Task<IActionResult> Download(long id, [FromServices] IRazorViewEngine views,
        [FromServices] VisitReportPdf pdf, CancellationToken cancellationToken)
    {
        var page = await LoadReceivedAsync(id, cancellationToken);
        if (page is null) return NotFound();

        var result = views.GetView(null, "/Views/Reports/Download.cshtml", isMainPage: true);
        if (!result.Success || result.View is not { } view)
            return StatusCode(StatusCodes.Status500InternalServerError);
        using var writer = new StringWriter();
        var data = new ViewDataDictionary<VisitReportPage>(ViewData, page);
        await view.RenderAsync(new ViewContext(ControllerContext, view, data, TempData, writer, new HtmlHelperOptions()));
        var bytes = await pdf.CreateAsync(writer.ToString(), cancellationToken);
        if (bytes is null)
        {
            TempData["ReportDownloadError"] = "تعذّر تنزيل PDF. يمكنك حفظه من خيار الطباعة.";
            return RedirectToAction(nameof(Received), new { id });
        }
        return File(bytes, "application/pdf", $"Digital-Pharma-Report-{id}.pdf");
    }

    private async Task<VisitReportPage?> LoadReceivedAsync(long id, CancellationToken cancellationToken)
    {
        var activeLinks = VisitReportAccess.ActiveLinks(db).Where(link => link.Doctor.UserId == UserId).Select(link => link.Id);
        var snapshot = await db.SharedVisitReports.AsNoTracking()
            .Where(report => report.Id == id && activeLinks.Contains(report.CareLinkId))
            .Select(report => report.SnapshotJson).SingleOrDefaultAsync(cancellationToken);
        return snapshot is null ? null : JsonSerializer.Deserialize<VisitReportPage>(snapshot);
    }
}
