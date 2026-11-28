using System.Security.Claims;
using DB.DBB;
using Digital_Pharma.Models;
using Digital_Pharma.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
namespace DigitalPharma.MVC.Controllers;
[Authorize(Roles="Patient"),AutoValidateAntiforgeryToken]
[ResponseCache(NoStore=true,Location=ResponseCacheLocation.None)]
public sealed class HealthController(PharmaDbContext db,HealthPageService pages, IDrugLabelClient labels, GeminiAiService ai):Controller {
 private int UserId=>int.Parse(User.FindFirstValue(ClaimTypes.NameIdentifier)!);
 public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next) {
  var result=await next();
  if(result.Exception is not ProtectedDataUnavailableException error ||
   context.RouteData.Values["action"] as string is not (nameof(Index) or nameof(Review))) return;

  HttpContext.RequestServices.GetRequiredService<ILogger<HealthController>>()
   .LogWarning(error,"Protected health data could not be loaded for request {RequestId}.",HttpContext.TraceIdentifier);
  result.ExceptionHandled=true;
  Response.StatusCode=StatusCodes.Status503ServiceUnavailable;
  result.Result=View("Unavailable");
 }
 [HttpGet] public async Task<IActionResult> Index()=>View(await pages.LoadAsync(UserId));
 [HttpGet] public async Task<IActionResult> Review()=>View((await pages.LoadAsync(UserId)).Review);
 [HttpPost] public async Task<IActionResult> Save([Bind(Prefix="Profile")] HealthProfileInput input) {
  input.ConditionCodes=input.ConditionCodes.Distinct().ToList();
  if(input.ConditionCodes.Count>30 || input.ConditionCodes.Any(c=>!HealthCatalog.Conditions.Any(d=>d.Code==c))) ModelState.AddModelError("","اختر حالات من القائمة المعروفة.");
  if(!ModelState.IsValid){var page=await pages.LoadAsync(UserId);page.Profile=input;return View("Index",page);}
  var user=await db.Users.SingleAsync(u=>u.Id==UserId);
  if(input.Version!=Convert.ToBase64String(user.HealthRowVersion))return Conflict("تغير ملفك في نافذة أخرى. أعد تحميل الصفحة قبل الحفظ.");
  var old=await db.PatientConditions.Where(c=>c.UserId==UserId).ToListAsync();
  db.PatientConditions.RemoveRange(old.Where(c=>!input.ConditionCodes.Contains(c.Code)));
  foreach(var code in input.ConditionCodes.Where(c=>old.All(x=>x.Code!=c)))db.PatientConditions.Add(new(){UserId=UserId,Code=code});
  user.HealthNotes=input.OtherNotes?.Trim();user.ProfileCompleted=true;
  user.HealthUpdatedAt=DateTimeOffset.UtcNow;
  // Keep the existing AI context in sync, without treating free text as a structured diagnosis.
  user.MedicalConditions=string.Join("، ",HealthCatalog.Conditions.Where(c=>input.ConditionCodes.Contains(c.Code)).Select(c=>c.Name)
   .Concat(string.IsNullOrWhiteSpace(user.HealthNotes)?[]:new[]{user.HealthNotes}));
  try {await db.SaveChangesAsync();}catch(DbUpdateConcurrencyException){return Conflict("تغير الملف أثناء الحفظ. أعد تحميل الصفحة.");}
  TempData["Success"]="تم تحديث الملف وتحديث مراجعة أدويتك.";
  return RedirectToAction(nameof(Index));
 }
 [HttpPost, EnableRateLimiting("aiChat")]
 public async Task<IActionResult> ChangeCondition(string? code, bool add, string version, string? name)
 {
  name = name?.Trim();
  if (!ModelState.IsValid) return BadRequest();
  if (code == null && (name is not { Length: >= 1 and <= 100 } || name.Any(char.IsControl)))
  {
   if (!add) return BadRequest();
   return await InvalidConditionAsync(name, "اكتب اسم حالة صحية صحيحة.");
  }
  code ??= HealthCatalog.Conditions.FirstOrDefault(condition =>
   string.Equals(condition.Name, name, StringComparison.OrdinalIgnoreCase))?.Code;
  if (code != null && !HealthCatalog.Conditions.Any(condition => condition.Code == code))
   return BadRequest("اختر حالة من القائمة أو اكتب اسمها.");

  var user = await db.Users.SingleAsync(account => account.Id == UserId);
  if (version != Convert.ToBase64String(user.HealthRowVersion))
   return Conflict("تغيّر ملفك. أعد تحميل الصفحة قبل المحاولة.");

  var codes = await db.PatientConditions.Where(condition => condition.UserId == UserId)
   .Select(condition => condition.Code).ToListAsync();
  var notes = user.HealthNotes;
  if (code != null)
  {
   if (add && !codes.Contains(code)) codes.Add(code);
   if (!add) codes.Remove(code);
  }
  else
  {
   var names = HealthProfileInput.NoteLines(notes);
   if (add && !names.Contains(name!, StringComparer.OrdinalIgnoreCase))
   {
    var suggestion = HealthCatalog.SuggestCondition(name!);
    if (suggestion != null)
    {
     ViewData["ConditionSuggestion"] = suggestion;
     return await InvalidConditionAsync(name, $"هل تقصد {suggestion.Name}؟");
    }
    var recognized = await ai.RecognizesHealthTermAsync(name!, true, HttpContext.RequestAborted);
    if (recognized != true)
     return await InvalidConditionAsync(name, recognized == null
      ? "تعذّر التحقق من اسم الحالة الآن. حاول لاحقًا أو اختر حالة من القائمة."
      : "اكتب اسم حالة صحية صحيحة.");
    names.Add(name!);
   }
   if (!add) names.RemoveAll(value => string.Equals(value, name, StringComparison.OrdinalIgnoreCase));
   notes = string.Join("\n", names);
   if (notes.Length > 2000) return BadRequest("بلغت الحد الأقصى لأسماء الحالات المسجّلة.");
  }

  return await Save(new HealthProfileInput
  {
   ConditionCodes = codes,
   OtherNotes = notes,
   Version = version
  });
 }
 private async Task<IActionResult> InvalidConditionAsync(string? name, string message)
 {
  ViewData["ConditionName"] = name;
  ViewData["ConditionNameError"] = message;
  return View(nameof(Index), await pages.LoadAsync(UserId));
 }

 private async Task<(bool Found, Dictionary<string,string> Options)> AllergyOptionsAsync(string name, CancellationToken ct)
 {
  var key = HealthCatalog.Normalize(name);
  var saved = await db.UserMedications.AsNoTracking().Where(m => m.UserId == UserId && m.LabelJson != null).ToListAsync(ct);
  var matches = saved.Where(m => HealthCatalog.Normalize(m.DrugName) == key)
   .Select(HealthReviewEngine.ReadLabel).OfType<DrugLabel>().ToList();
  if (matches.Count == 0)
  {
   var lookup = await labels.SearchAsync(name, ct);
   matches = lookup.Labels.Where(label => label.Names.Brand.Concat(label.Names.Generic).Concat(label.Names.Substances)
    .Any(value => HealthCatalog.Normalize(value) == key)).ToList();
  }
  if (matches.Count == 0) return (false, new());
  var options = SharedActiveIngredients(matches);

  var setIds = matches.Select(label => label.SetId).Distinct().ToList();
  if (setIds.Count == 1)
   foreach (var ingredient in await labels.InactiveIngredientsAsync(setIds[0], ct))
    options.TryAdd("inactive:" + HealthCatalog.Normalize(ingredient), ingredient);
  return (true, options);
 }

 private static Dictionary<string,string> SharedActiveIngredients(List<DrugLabel> labels)
 {
  var shared = labels[0].Names.Substances.DistinctBy(HealthCatalog.Normalize);
  foreach (var label in labels.Skip(1))
   shared = shared.IntersectBy(label.Names.Substances.Select(HealthCatalog.Normalize), HealthCatalog.Normalize);
  return shared.ToDictionary(HealthCatalog.Normalize, ingredient => ingredient);
 }

 [HttpPost, EnableRateLimiting("aiChat")]
 public async Task<IActionResult> AllergyIngredients(string? name, CancellationToken ct)
 {
  if (name?.Trim() is not { Length: >= 2 and <= 100 } term)
   return Json(Array.Empty<object>());
  var (_, options) = await AllergyOptionsAsync(term, ct);
  return Json(options.Select(option => new { key = option.Key, name = option.Value }));
 }

 [HttpGet] public async Task<IActionResult> EditAllergy(int id) {
  var page=await pages.LoadAsync(UserId);var item=page.Allergies.SingleOrDefault(a=>a.Id==id);if(item==null)return NotFound();
  page.Allergy=new AllergyInput {Id=item.Id,Name=item.Name,SubstanceKey=item.SubstanceKey,Reaction=item.Reaction,ReportedSeverity=item.ReportedSeverity,Version=Convert.ToBase64String(item.RowVersion)};
  page.AllergyIngredientOptions = new();
  if (item.SubstanceKey is { } savedKey) page.AllergyIngredientOptions[savedKey] = savedKey.Replace("inactive:", "");
  return View("Index",page);
 }
 [HttpPost, EnableRateLimiting("aiChat")] public async Task<IActionResult> SaveAllergy([Bind(Prefix="Allergy")] AllergyInput input) {
  var page=await pages.LoadAsync(UserId);
  if(input.ReportedSeverity is not ("unknown" or "mild" or "moderate" or "severe"))ModelState.AddModelError("","شدة التفاعل غير صالحة.");
  var existing = input.Id == 0 ? null : await db.PatientAllergies.SingleOrDefaultAsync(a => a.Id == input.Id && a.UserId == UserId);
  if (input.Id != 0 && existing == null) return NotFound();
  if (existing != null && input.Version != Convert.ToBase64String(existing.RowVersion))
   return Conflict("تغير سجل الحساسية؛ أعد تحميل الصفحة.");

  var name = input.Name?.Trim() ?? "";
  var sameName = existing != null && string.Equals(name, existing.Name, StringComparison.OrdinalIgnoreCase);
  page.AllergyIngredientOptions = new();
  if (!sameName && (name.Length is < 2 or > 100 || name.Any(char.IsControl)))
   ModelState.AddModelError("Allergy.Name", "اكتب اسمًا بين حرفين و100 حرف.");
  if (ModelState.IsValid)
  {
   var (found, options) = await AllergyOptionsAsync(name, HttpContext.RequestAborted);
   page.AllergyIngredientOptions = options;
   if (sameName && existing!.SubstanceKey is { } savedKey)
    options.TryAdd(savedKey, savedKey.Replace("inactive:", ""));
   if (!string.IsNullOrEmpty(input.SubstanceKey) && !options.ContainsKey(input.SubstanceKey))
    ModelState.AddModelError("", "اختر مادة من نشرة الدواء الذي كتبته.");
   else if (!found && !sameName)
   {
    var recognized = await ai.RecognizesHealthTermAsync(name, false, HttpContext.RequestAborted);
    if (recognized != true)
     ModelState.AddModelError("", recognized == null
      ? "تعذّر التحقق من الاسم الآن. حاول لاحقًا أو اكتب الاسم الموجود على العبوة."
      : "لم نتعرّف على الاسم كدواء أو مادة قد تسبب الحساسية. تحقّق من الاسم وحاول مجددًا.");
   }
  }
  if (!ModelState.IsValid) { page.Allergy = input; return View("Index", page); }
  var item = existing ?? new PatientAllergy { UserId = UserId };
  if (existing == null) db.PatientAllergies.Add(item);
  item.SubstanceKey = string.IsNullOrWhiteSpace(input.SubstanceKey) ? null : input.SubstanceKey;
  item.Name = name;
  item.Reaction=input.Reaction.Trim();item.ReportedSeverity=input.ReportedSeverity;
  var user = await db.Users.SingleAsync(account => account.Id == UserId);
  user.HealthUpdatedAt = DateTimeOffset.UtcNow;
  try {await db.SaveChangesAsync();}catch(DbUpdateConcurrencyException){return Conflict("تغير سجل الحساسية؛ أعد تحميل الصفحة.");}
  TempData["Success"]="حُفظت الحساسية وأعيدت مراجعة المواد الفعالة.";
  return RedirectToAction(nameof(Index));
 }
 [HttpPost] public async Task<IActionResult> DeleteAllergy(int id,string version) {
  var item=await db.PatientAllergies.SingleOrDefaultAsync(a=>a.Id==id && a.UserId==UserId);
  if(item==null)return NotFound();if(version!=Convert.ToBase64String(item.RowVersion))return Conflict("تغير السجل؛ أعد تحميل الصفحة.");
  db.PatientAllergies.Remove(item);
  var user = await db.Users.SingleAsync(account => account.Id == UserId);
  user.HealthUpdatedAt = DateTimeOffset.UtcNow;
  try {await db.SaveChangesAsync();}catch(DbUpdateConcurrencyException){return Conflict("تغير السجل؛ أعد تحميل الصفحة.");}
  TempData["Success"]="حُذفت الحساسية وأعيد حساب التنبيهات.";
  return RedirectToAction(nameof(Index));
 }
}

