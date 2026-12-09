using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Caching.Memory;

namespace Digital_Pharma.Services;

public sealed class MedicationPackageImage(HttpClient http, IMemoryCache cache)
{
    private static readonly XNamespace Hl7 = "urn:hl7-org:v3";

    public async Task<string?> FindAsync(Guid setId, Guid labelId, CancellationToken cancellationToken)
    {
        var cacheKey = (typeof(MedicationPackageImage), setId, labelId);
        if (cache.TryGetValue(cacheKey, out string? cached)) return cached;

        try
        {
            using var response = await http.GetAsync(
                $"https://dailymed.nlm.nih.gov/dailymed/services/v2/spls/{setId:D}.xml", cancellationToken);
            if (!response.IsSuccessStatusCode) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                Async = true,
                DtdProcessing = DtdProcessing.Prohibit,
                MaxCharactersInDocument = 4_000_000
            });
            var document = await XDocument.LoadAsync(reader, LoadOptions.None, cancellationToken);
            var filename = FindFilename(document, setId, labelId);
            var url = filename is null
                ? null
                : $"https://dailymed.nlm.nih.gov/dailymed/image.cfm?setid={setId:D}&name={Uri.EscapeDataString(filename)}";
            cache.Set(cacheKey, url, TimeSpan.FromHours(1));
            return url;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
            ex is HttpRequestException or OperationCanceledException or XmlException or IOException)
        {
            return null;
        }
    }

    private static string? FindFilename(XDocument document, Guid setId, Guid labelId)
    {
        var root = document.Root;
        if (root?.Name != Hl7 + "document" ||
            !Matches(root.Element(Hl7 + "setId"), setId) ||
            !Matches(root.Element(Hl7 + "id"), labelId))
            return null;

        // A label with multiple products cannot safely supply one package image for the card.
        var products = root.Descendants(Hl7 + "manufacturedProduct")
            .Where(product => product.Element(Hl7 + "code") is not null);
        if (products.Take(2).Count() != 1) return null;

        var files = new List<string>();
        foreach (var panel in root.Descendants(Hl7 + "section")
            .Where(section => (string?)section.Element(Hl7 + "code")?.Attribute("code") == "51945-4"))
        {
            var references = panel.Element(Hl7 + "text")?.Descendants(Hl7 + "renderMultiMedia")
                .Select(render => (string?)render.Attribute("referencedObject")).OfType<string>().ToHashSet();
            foreach (var media in panel.Descendants(Hl7 + "observationMedia"))
            {
                if (references?.Contains((string?)media.Attribute("ID") ?? "") != true) continue;
                var value = media.Element(Hl7 + "value");
                var name = (string?)value?.Element(Hl7 + "reference")?.Attribute("value");
                if ((string?)value?.Attribute("mediaType") is ("image/jpeg" or "image/png" or "image/gif") &&
                    name is { Length: > 0 and <= 255 } && !name.Contains('/') && !name.Contains('\\'))
                    files.Add(name);
            }
        }
        var uniqueFiles = files.Distinct(StringComparer.Ordinal).Take(2).ToArray();
        return uniqueFiles.Length == 1 ? uniqueFiles[0] : null;
    }

    private static bool Matches(XElement? identifier, Guid expected) =>
        Guid.TryParse((string?)identifier?.Attribute("root"), out var actual) && actual == expected;
}
