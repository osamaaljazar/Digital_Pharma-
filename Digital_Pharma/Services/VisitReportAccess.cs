using DB.DBB;
using Digital_Pharma.Models;

namespace Digital_Pharma.Services;

public static class VisitReportAccess
{
    public static IQueryable<CareLink> ActiveLinks(PharmaDbContext db) => db.CareLinks.Where(link =>
        link.Status == "active" && link.Doctor.IsVerified && link.Doctor.Status == DoctorApplicationStatus.Approved &&
        !link.Patient.IsAdmin && !link.Patient.IsDoctorApplicant && !link.Doctor.User!.IsAdmin &&
        (link.Doctor.User.LockoutEnd == null || link.Doctor.User.LockoutEnd <= DateTimeOffset.UtcNow));
}
