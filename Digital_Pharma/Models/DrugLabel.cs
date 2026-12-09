using System.Text.Json;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;
namespace Digital_Pharma.Models;
public class DrugLabel {
 [JsonPropertyName("id")] public string Id {get;set;}="";
 [JsonPropertyName("set_id")] public string SetId {get;set;}="";
 [JsonPropertyName("effective_time")] public string EffectiveTime {get;set;}="";
 [JsonPropertyName("openfda")] public LabelNames Names {get;set;}=new();
 [JsonPropertyName("contraindications")] public string[] Contraindications {get;set;}=[];
 [JsonPropertyName("warnings")] public string[] Warnings {get;set;}=[];
 [JsonPropertyName("warnings_and_cautions")] public string[] WarningsAndCautions {get;set;}=[];
 [JsonPropertyName("pregnancy")] public string[] Pregnancy {get;set;}=[];
 [JsonPropertyName("pregnancy_or_breast_feeding")] public string[] PregnancyOrBreastFeeding {get;set;}=[];
 [JsonPropertyName("drug_interactions")] public string[] Interactions {get;set;}=[];
 [JsonPropertyName("active_ingredient")] public string[] ActiveIngredient {get;set;}=[];
 [JsonPropertyName("inactive_ingredient")] public string[] InactiveIngredients {get;set;}=[];
 [JsonPropertyName("dosage_and_administration")] public string[] Directions {get;set;}=[];
 [JsonPropertyName("indications_and_usage")] public string[] Indications {get;set;}=[];
 public DrugLabel Normalize() {
  static string[] Clean(string[]? values)=>(values??[]).Where(v=>!string.IsNullOrWhiteSpace(v)).ToArray();
  Names??=new(); Names.Brand=Clean(Names.Brand);Names.Generic=Clean(Names.Generic);Names.Substances=Clean(Names.Substances);
  Names.Manufacturers=Clean(Names.Manufacturers);Names.Routes=Clean(Names.Routes);Names.Ndc=Clean(Names.Ndc);
  Contraindications=Clean(Contraindications);Warnings=Clean(Warnings);WarningsAndCautions=Clean(WarningsAndCautions);
  Pregnancy=Clean(Pregnancy);PregnancyOrBreastFeeding=Clean(PregnancyOrBreastFeeding);Interactions=Clean(Interactions);
  ActiveIngredient=Clean(ActiveIngredient);InactiveIngredients=Clean(InactiveIngredients);
  Directions=Clean(Directions);Indications=Clean(Indications);return this;
 }
 public static string? RouteNameArabic(string route) => route.Trim().ToUpperInvariant() switch
 {
  "ORAL" => "عن طريق الفم",
  "RECTAL" => "عن طريق الشرج",
  "VAGINAL" => "عن طريق المهبل",
  "TOPICAL" => "استعمال موضعي",
  "CUTANEOUS" => "على الجلد",
  "TRANSDERMAL" => "عبر الجلد",
  "SUBLINGUAL" => "تحت اللسان",
  "BUCCAL" => "داخل الخد",
  "NASAL" => "عن طريق الأنف",
  "RESPIRATORY (INHALATION)" or "INHALATION" => "عن طريق الاستنشاق",
  "OPHTHALMIC" => "للعين",
  "OTIC" or "AURICULAR (OTIC)" => "للأذن",
  "INTRAVENOUS" => "عن طريق الوريد",
  "INTRAMUSCULAR" => "عن طريق العضل",
  "SUBCUTANEOUS" => "تحت الجلد",
  "INTRADERMAL" => "داخل الجلد",
  "INTRATHECAL" => "داخل القراب",
  _ => null
 };

 internal string ProductComparisonKey()
 {
  // Without a strength, directions, and inactive ingredients, retain the individual label.
  if (Names.Brand.Length == 0 || Names.Substances.Length == 0 || Names.Manufacturers.Length == 0 ||
      Names.Routes.Length == 0 || Names.Ndc.Length == 0 || InactiveIngredients.Length == 0 || Directions.Length == 0 ||
      !ActiveIngredient.Any(value => Regex.IsMatch(value, @"[0-9]+(?:[.,][0-9]+)?\s*(?:mcg|µg|mg|g|ml|iu|units?)\b|[0-9]+(?:[.,][0-9]+)?\s*%", RegexOptions.IgnoreCase)))
   return "label:" + Id;

  static string[] Canonical(string[] values) => values
   .Select(value => Regex.Replace(value.Trim(), @"\s+", " ").ToUpperInvariant())
   .Distinct().Order(StringComparer.Ordinal).ToArray();

  return JsonSerializer.Serialize(new[]
  {
   Names.Brand, Names.Generic, Names.Substances, Names.Manufacturers, Names.Routes,
   ActiveIngredient, InactiveIngredients, Directions, Contraindications, Warnings, WarningsAndCautions,
   Pregnancy, PregnancyOrBreastFeeding, Interactions, Indications
  }.Select(Canonical));
 }
 [JsonIgnore] public string DisplayName=>Names.Brand.FirstOrDefault()??Names.Generic.FirstOrDefault()??"منتج دون اسم";
 [JsonIgnore] public string SourceUrl=>Guid.TryParse(SetId,out var guid) ? "https://dailymed.nlm.nih.gov/dailymed/drugInfo.cfm?setid="+guid : "https://api.fda.gov/drug/label.json?search=id:"+Uri.EscapeDataString(Id);
}
public class LabelNames {
 [JsonPropertyName("brand_name")] public string[] Brand {get;set;}=[];
 [JsonPropertyName("generic_name")] public string[] Generic {get;set;}=[];
 [JsonPropertyName("substance_name")] public string[] Substances {get;set;}=[];
 [JsonPropertyName("manufacturer_name")] public string[] Manufacturers {get;set;}=[];
 [JsonPropertyName("route")] public string[] Routes {get;set;}=[];
 [JsonPropertyName("product_ndc")] public string[] Ndc {get;set;}=[];
}
public record LabelLookup(List<DrugLabel> Labels,string? Error=null)
{
 public bool SourceUnavailable { get; init; }
}
public class LabelSearchPage {
 public string Query {get;set;}="";
 public int? MedicationId {get;set;}
 public LabelLookup Lookup {get;set;}=new([]);
 public bool CanEnterManually => !MedicationId.HasValue && Query.Trim().Length is >= 2 and <= 100 && !Lookup.SourceUnavailable;
 public List<DrugLabel[]> ProductCards() => Lookup.Labels
  .GroupBy(label => label.ProductComparisonKey(), StringComparer.Ordinal)
  .Select(group => group.DistinctBy(label => label.Id).ToArray())
  .OrderByDescending(group => group[0].Names.Brand.Contains(Query.Trim(), StringComparer.OrdinalIgnoreCase))
  .ThenByDescending(group => group[0].Names.Generic.Contains(Query.Trim(), StringComparer.OrdinalIgnoreCase))
  .ToList();
}

