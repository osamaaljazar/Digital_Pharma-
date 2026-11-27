using System.Security.Claims;
using DB.DBB;
using Digital_Pharma.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace DigitalPharma.MVC.ViewComponents;

public sealed class DoctorReportNotificationsViewComponent(PharmaDbContext db) : ViewComponent
{
    public async Task<IViewComponentResult> InvokeAsync()
    {
        var doctorId = int.Parse(HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
        var links = VisitReportAccess.ActiveLinks(db).Where(link => link.Doctor.UserId == doctorId).Select(link => link.Id);
        var count = await db.SharedVisitReports.CountAsync(report => report.ReadAt == null && links.Contains(report.CareLinkId));
        return View(count);
    }
}
