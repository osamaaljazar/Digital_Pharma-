using DB.DBB;
using Digital_Pharma.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using System.Globalization;

namespace Digital_Pharma.Services;

public sealed class PatientAlertService(PharmaDbContext db, IMemoryCache cache)
{
    private static object ReminderKey(int userId, DoseNotification dose) =>
        (typeof(PatientAlertService), userId, dose.MedicationId, dose.Day, dose.Time);

    public void Snooze(int userId, DoseNotification dose) =>
        cache.Set(ReminderKey(userId, dose), true, TimeSpan.FromMinutes(15));

    public async Task<List<SystemNotification>> CurrentAsync(int userId)
    {
        var now = DoseSchedule.Now;
        var meds = await db.UserMedications.AsNoTracking().Where(m => m.UserId == userId && !m.IsStopped).ToListAsync();
        var records = await db.DoseRecords.AsNoTracking().Where(d => d.UserId == userId && d.Day == now.Date).Select(d => new { d.MedicationId, d.Time }).ToListAsync();
        var recorded = records.Select(r => (r.MedicationId, r.Time)).ToHashSet();
        var alerts = new List<SystemNotification>();

        foreach (var med in meds)
        {
            var stock = MedicationInsights.StockState(med);
            if (stock == "empty") alerts.Add(new("stock", "نفد مخزون الدواء", $"الكمية المسجلة لدواء {med.DrugName} وصلت إلى الصفر.", "Home", "MyMedications", "urgent"));
            else if (stock == "low") alerts.Add(new("stock", "مخزون منخفض", $"الكمية المسجلة لدواء {med.DrugName} منخفضة. راجع الكمية قبل نفادها.", "Home", "MyMedications", "review"));

            var expiry = MedicationInsights.ExpiryState(med);
            if (expiry == "expired") alerts.Add(new("expiry", "دواء منتهي الصلاحية", $"تاريخ الصلاحية المسجل لدواء {med.DrugName} انتهى. لا تستخدمه قبل سؤال الصيدلي.", "Home", "MyMedications", "urgent"));
            else if (expiry == "soon") alerts.Add(new("expiry", "صلاحية قريبة", $"اقترب تاريخ الصلاحية المسجل لدواء {med.DrugName}.", "Home", "MyMedications", "review"));

            foreach (var time in DoseSchedule.Times(med).Where(t => string.CompareOrdinal(t, now.ToString("HH:mm")) <= 0 && !recorded.Contains((med.Id, t))))
            {
                var dose = new DoseNotification(med.Id, now.Date, time, Convert.ToBase64String(med.RowVersion));
                if (cache.TryGetValue(ReminderKey(userId, dose), out _)) continue;
                var displayTime = TimeOnly.ParseExact(time, "HH:mm", CultureInfo.InvariantCulture)
                    .ToString("h:mm tt", CultureInfo.InvariantCulture);
                alerts.Add(new("dose", med.DrugName, displayTime, "Doses", "Index", "review") { Dose = dose });
            }
        }

        return alerts.OrderBy(a => a.Priority == "urgent" ? 0 : 1).ThenBy(a => a.Kind).ThenBy(a => a.Title).ToList();
    }
}
