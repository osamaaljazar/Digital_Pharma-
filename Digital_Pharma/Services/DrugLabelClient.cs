using System.Xml.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Digital_Pharma.Models;
namespace Digital_Pharma.Services;
public interface IDrugLabelClient {
 Task<LabelLookup> SearchAsync(string query,CancellationToken ct=default);
 Task<string[]> InactiveIngredientsAsync(string setId,CancellationToken ct=default);
 Task<LabelLookup> ByIdAsync(string id,CancellationToken ct=default);
}
public sealed class DrugLabelClient(HttpClient http):IDrugLabelClient {
 public Task<LabelLookup> SearchAsync(string query,CancellationToken ct=default) {
  if(query.Trim().Length is <2 or >100) return Task.FromResult(new LabelLookup([],"أدخل اسم الدواء بين حرفين و100 حرف."));
  var term=Regex.Replace(query.Trim(),@"[^\p{L}\p{N} \-]"," ");
  var search=$"(openfda.brand_name:\"{term}\" OR openfda.generic_name:\"{term}\" OR openfda.substance_name:\"{term}\")";
  return Fetch(search,8,ct);
 }
 public Task<LabelLookup> ByIdAsync(string id,CancellationToken ct=default)=>
  Guid.TryParse(id,out var guid) ? Fetch($"id:\"{guid}\"",1,ct) : Task.FromResult(new LabelLookup([],"معرف النشرة غير صالح."));
 public async Task<string[]> InactiveIngredientsAsync(string setId,CancellationToken ct=default) {
  if (!Guid.TryParse(setId,out var id)) return [];
  try {
   using var response = await http.GetAsync($"https://dailymed.nlm.nih.gov/dailymed/services/v2/spls/{id}.xml", ct);
   if (!response.IsSuccessStatusCode) return [];
   await using var stream = await response.Content.ReadAsStreamAsync(ct);
   var document = await XDocument.LoadAsync(stream, LoadOptions.None, ct);
   XNamespace hl7 = "urn:hl7-org:v3";
   var recipes = document.Descendants(hl7 + "manufacturedProduct")
    .Select(product => product.Elements(hl7 + "ingredient").ToList())
    .Where(ingredients => ingredients.Count > 0)
    .Select(ingredients => ingredients.Where(ingredient => (string?)ingredient.Attribute("classCode") == "IACT")
     .Select(ingredient => (string?)ingredient.Element(hl7 + "ingredientSubstance")?.Element(hl7 + "name"))
     .OfType<string>().Where(name => !string.IsNullOrWhiteSpace(name))
     .ToHashSet(StringComparer.OrdinalIgnoreCase)).ToList();
   return recipes.Count == 0 ? [] : recipes[0].Where(name => recipes.All(recipe => recipe.Contains(name))).ToArray();
  } catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException) {
   return [];
  }
 }

 private async Task<LabelLookup> Fetch(string search,int limit,CancellationToken ct) {
  try {
   using var response=await http.GetAsync("https://api.fda.gov/drug/label.json?search="+Uri.EscapeDataString(search)+"&limit="+limit,ct);
   if(response.StatusCode==HttpStatusCode.NotFound) return new([],"لم نجد منتجاً مطابقاً؛ جرّب الاسم الإنجليزي أو المادة الفعالة. لا يوجد تطابق مؤكد.");
   if(!response.IsSuccessStatusCode) return new([],"تعذّر البحث في النشرات. حاول مرة أخرى.") { SourceUnavailable = true };
   using var stream=await response.Content.ReadAsStreamAsync(ct);
   using var doc=await JsonDocument.ParseAsync(stream,cancellationToken:ct);
   var labels=doc.RootElement.GetProperty("results").Deserialize<List<DrugLabel>>()??[];
   return new(labels.Where(l=>l!=null && Guid.TryParse(l.Id,out _)).Select(l=>l.Normalize()).ToList());
  } catch(Exception e) when(e is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException) {
   return new([],"تعذّر البحث في النشرات. حاول مرة أخرى.") { SourceUnavailable = true };
  }
 }
}

