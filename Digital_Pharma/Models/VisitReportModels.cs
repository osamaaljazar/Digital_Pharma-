using System.ComponentModel.DataAnnotations;

namespace Digital_Pharma.Models;

public class VisitReportOptions
{
    public bool IncludeProfile { get; set; }
    public bool IncludeConditions { get; set; }
    public bool IncludeAllergies { get; set; }
    public bool IncludeMedications { get; set; }
    public bool IncludeDoseSummary { get; set; }
    public bool IncludeRecentChecks { get; set; }
    [StringLength(500)] public string? VisitNote { get; set; }
}

public class VisitReportPage
{
    public DateTimeOffset GeneratedAt { get; set; }
    public int PatientId { get; set; }
    public string? PatientName { get; set; }
    public int PatientAge { get; set; }
    public string? PatientGender { get; set; }
    public VisitReportOptions Options { get; set; } = new();
    public List<string> Conditions { get; set; } = [];
    public List<VisitReportAllergy> Allergies { get; set; } = [];
    public List<VisitReportMedication> Medications { get; set; } = [];
    public int TakenLast30Days { get; set; }
    public int SkippedLast30Days { get; set; }
    public List<VisitReportCheck> RecentChecks { get; set; } = [];
    public string? DoctorName { get; set; }
}

public sealed record VisitReportAllergy(string Name, string Reaction, string ReportedSeverity);
public sealed record VisitReportMedication(string DrugName, decimal? DoseAmount, string? DoseUnit,
    string ScheduleKind, string? DailyTimes, string? Instructions);
public sealed record VisitReportCheck(string Drug1Name, string Drug2Name, string? Severity, DateTimeOffset Date);
public sealed record VisitReportRecipient(int LinkId, string DoctorName);
public sealed record VisitReportInboxItem(long Id, string PatientName, DateTimeOffset SentAt, bool IsUnread);

public sealed class SharedVisitReport
{
    public long Id { get; set; }
    public int CareLinkId { get; set; }
    public CareLink CareLink { get; set; } = null!;
    public Guid PreviewId { get; set; }
    public string SnapshotJson { get; set; } = "";
    public DateTimeOffset SentAt { get; set; }
    public DateTimeOffset? ReadAt { get; set; }
}

public class ShareManagementPage
{
    public int SearchId { get; set; }
    public string Drug1Name { get; set; } = "";
    public string Drug2Name { get; set; } = "";
    public bool IsActive { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? NewShareUrl { get; set; }
}
