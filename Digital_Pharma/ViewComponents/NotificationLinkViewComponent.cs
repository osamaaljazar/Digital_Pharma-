using System.Security.Claims;
using DB.DBB;
using Digital_Pharma.Services;
using Digital_Pharma.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
namespace DigitalPharma.MVC.ViewComponents;
public sealed record NotificationNavModel(int Count, int? LatestId, string? DoctorName,
    IReadOnlyList<SystemNotification> Alerts, IReadOnlyList<DoctorNotificationPreview> Updates);
public sealed record DoctorNotificationPreview(int Id, string? DoctorName, DateTimeOffset CreatedAt, bool IsUnread);
public class NotificationLinkViewComponent(PharmaDbContext db,PatientAlertService alerts):ViewComponent {
 public async Task<IViewComponentResult> InvokeAsync(){
  var id=int.Parse(HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
  var unread=db.PatientNotifications.AsNoTracking().Where(n=>n.PatientId==id && n.ReadAt==null);
  var current = await alerts.CurrentAsync(id);
  var count = await unread.CountAsync() + current.Count;
  var updates = await db.PatientNotifications.AsNoTracking()
   .Where(notification => notification.PatientId == id)
   .OrderByDescending(notification => notification.Id).Take(3)
   .Select(notification => new DoctorNotificationPreview(notification.Id, notification.Change.DoctorName,
     notification.Change.CreatedAt, notification.ReadAt == null)).ToListAsync();
  var latest=await unread.Include(n=>n.Change).OrderByDescending(n=>n.Id).Select(n=>new {n.Id,n.Change.DoctorName}).FirstOrDefaultAsync();
  return View(new NotificationNavModel(count, latest?.Id, latest?.DoctorName, current.Take(3).ToList(), updates));
 }
}
