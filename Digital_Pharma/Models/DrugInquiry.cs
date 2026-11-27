namespace Digital_Pharma.Models;

public sealed class DrugInquiry
{
    public int Id { get; set; }
    public int UserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string DrugName { get; set; } = "";
    public string ResultJson { get; set; } = "";
}
