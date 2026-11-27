using System.ComponentModel.DataAnnotations;
using System.Text;
using System.Xml.Linq;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace DigitalPharma.MVC.Controllers;

[Authorize]
[AutoValidateAntiforgeryToken]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class ReadingController(IConfiguration configuration, IHttpClientFactory clients) : Controller
{
    public sealed record SpeechInput([Required, StringLength(6000)] string Text);

    [HttpPost, EnableRateLimiting("azureSpeech"), RequestSizeLimit(40000)]
    public async Task<IActionResult> Speak([FromBody] SpeechInput? input, CancellationToken cancellationToken)
    {
        if (!ModelState.IsValid || string.IsNullOrWhiteSpace(input?.Text)) return BadRequest();

        var key = configuration["AzureSpeech:Key"];
        var region = configuration["AzureSpeech:Region"]?.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(key) || region is not { Length: > 0 and <= 32 } ||
            !region.All(char.IsAsciiLetterOrDigit)) return StatusCode(StatusCodes.Status503ServiceUnavailable);

        XNamespace synthesis = "http://www.w3.org/2001/10/synthesis";
        var ssml = new XElement(synthesis + "speak",
            new XAttribute("version", "1.0"), new XAttribute(XNamespace.Xml + "lang", "ar-SA"),
            new XElement(synthesis + "voice", new XAttribute("name", "ar-SA-HamedNeural"), input.Text));
        using var outbound = new HttpRequestMessage(HttpMethod.Post, $"https://{region}.tts.speech.microsoft.com/cognitiveservices/v1")
        {
            Content = new StringContent(ssml.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "application/ssml+xml")
        };
        outbound.Headers.Add("Ocp-Apim-Subscription-Key", key);
        outbound.Headers.Add("X-Microsoft-OutputFormat", "audio-24khz-48kbitrate-mono-mp3");
        outbound.Headers.UserAgent.ParseAdd("DigitalPharma");

        try
        {
            using var response = await clients.CreateClient("AzureSpeech").SendAsync(outbound, cancellationToken);
            if (!response.IsSuccessStatusCode) return StatusCode(StatusCodes.Status502BadGateway);
            var audio = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return audio.Length == 0 ? StatusCode(StatusCodes.Status502BadGateway) : File(audio, "audio/mpeg");
        }
        catch (HttpRequestException) { return StatusCode(StatusCodes.Status502BadGateway); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return StatusCode(StatusCodes.Status504GatewayTimeout);
        }
    }
}
