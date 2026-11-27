namespace Digital_Pharma.Models;

public sealed class InteractionHistoryPage
{
    public List<InteractionHistoryGroup> Groups { get; set; } = [];
    public int Page { get; set; } = 1;
    public bool HasNext { get; set; }
}

public sealed class InteractionHistoryGroup
{
    public string Key { get; set; } = "";
    public string Kind { get; set; } = "pair";
    public string Severity { get; set; } = "unknown";
    public string EvidenceStatus { get; set; } = "legacy";
    public DateTimeOffset EvaluatedAt { get; set; }
    public List<Search> Results { get; set; } = [];
    public static string SeverityLabel(string? severity, string evidenceStatus) => severity switch
    {
        "safe" when evidenceStatus == "complete" => "لم تظهر إشارة تداخل",
        "caution" => "انتباه",
        "moderate" => "متوسط",
        "serious" => "خطير",
        "critical" => "خطر شديد",
        _ => "غير مكتمل"
    };

    public int DrugCount => Results.SelectMany(r => new[] { r.Drug1Name, r.Drug2Name }).Distinct(StringComparer.OrdinalIgnoreCase).Count();
}
