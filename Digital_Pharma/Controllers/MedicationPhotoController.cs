using Digital_Pharma.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using System.Text.Json;

namespace DigitalPharma.MVC.Controllers;

[Authorize]
public sealed class MedicationPhotoController(GeminiAiService gemini, ILogger<MedicationPhotoController> logger) : Controller
{
    private const int MaxImageBytes = 5 * 1024 * 1024;

    [HttpPost, ValidateAntiForgeryToken, EnableRateLimiting("aiChat")]
    [RequestSizeLimit(MaxImageBytes + 65536)]
    public async Task<IActionResult> Read(IFormFile? photo, CancellationToken cancellationToken)
    {
        if (photo is null || photo.Length is < 12 or > MaxImageBytes)
            return BadRequest(new { message = "اختر صورة بحجم لا يتجاوز 5 ميغابايت." });

        using var contents = new MemoryStream((int)photo.Length);
        await photo.CopyToAsync(contents, cancellationToken);
        var bytes = contents.ToArray();
        var mimeType = DetectImageType(bytes);
        if (mimeType == null)
            return BadRequest(new { message = "اختر صورة بصيغة JPG أو PNG أو WebP." });

        try
        {
            var result = await gemini.ReadMedicationPhotoAsync(bytes, mimeType, cancellationToken);
            if (result.Name == null)
                return UnprocessableEntity(new { message = "تعذّرت قراءة الاسم. صوّر واجهة العبوة بوضوح أو اكتب الاسم." });
            return Json(result);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is HttpRequestException or InvalidOperationException or JsonException or KeyNotFoundException
                or IndexOutOfRangeException or OperationCanceledException)
        {
            logger.LogWarning("Medication photo reading failed ({FailureType}).", exception.GetType().Name);
            return StatusCode(503, new { message = "قراءة الصور غير متاحة الآن. يمكنك كتابة اسم الدواء." });
        }
    }

    private static string? DetectImageType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 12) return null;
        if (bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff) return "image/jpeg";
        if (bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (bytes.StartsWith("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8)) return "image/webp";
        return null;
    }
}
