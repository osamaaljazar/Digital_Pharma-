using System.ComponentModel.DataAnnotations;

namespace Digital_Pharma.Models;

public sealed class ManualMedicationInput
{
    [Required(ErrorMessage = "أدخل اسم الدواء كما هو مكتوب على العبوة.")]
    [StringLength(200, ErrorMessage = "اسم الدواء طويل جدًا.")]
    public string Name { get; set; } = "";

    [StringLength(80, ErrorMessage = "بيان التركيز طويل جدًا.")]
    public string? Strength { get; set; }

    [StringLength(120, ErrorMessage = "اسم الشركة طويل جدًا.")]
    public string? Manufacturer { get; set; }

    public bool Confirmed { get; set; }
}
