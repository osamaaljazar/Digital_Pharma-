using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Digital_Pharma.Services;

internal static partial class ArabicAnalysisText
{
    // Correct the known mixed-script spelling without rewriting medicine names or advice.
    [GeneratedRegex(@"الهي[سsScCсС][تtTтТ][اaAаА]مين")]
    private static partial Regex MixedHistamine();

    public static string Normalize(string text) => MixedHistamine().Replace(text, "الهيستامين");

    [GeneratedRegex(@"[\p{L}\p{M}\p{Nd}]+")]
    private static partial Regex Words();

    internal const string UnreadableSection = "تعذّر عرض هذا الجزء بوضوح. أعد الفحص للحصول على نص واضح.";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.Create(UnicodeRanges.All)
    };

    internal static string SanitizeGeneratedJson(string json, out bool hasUnreadableText)
    {
        var unreadable = false;
        var root = JsonNode.Parse(json);
        Sanitize(root);
        hasUnreadableText = unreadable;
        return root?.ToJsonString(JsonOptions) ?? "{}";

        JsonNode? Sanitize(JsonNode? node)
        {
            switch (node)
            {
                case JsonValue value when value.TryGetValue<string>(out var text):
                    var normalized = Normalize(text);
                    if (HasMixedScriptWord(normalized))
                    {
                        unreadable = true;
                        return JsonValue.Create(UnreadableSection);
                    }
                    return normalized == text ? node : JsonValue.Create(normalized);
                case JsonObject obj:
                    foreach (var key in obj.Select(property => property.Key).ToArray())
                    {
                        var original = obj[key];
                        var result = Sanitize(original);
                        if (!ReferenceEquals(original, result)) obj[key] = result;
                    }
                    break;
                case JsonArray array:
                    for (var index = 0; index < array.Count; index++)
                    {
                        var original = array[index];
                        var result = Sanitize(original);
                        if (!ReferenceEquals(original, result)) array[index] = result;
                    }
                    break;
            }
            return node;
        }
    }

    private static bool HasMixedScriptWord(string text)
    {
        foreach (Match word in Words().Matches(text))
        {
            var arabic = false;
            var other = false;
            foreach (var character in word.Value.Where(char.IsLetter))
            {
                if (character is >= '؀' and <= 'ۿ' or >= 'ݐ' and <= 'ݿ' or >= 'ࢠ' and <= 'ࣿ')
                    arabic = true;
                else
                    other = true;
                if (arabic && other) return true;
            }
        }
        return false;
    }

    public const string LanguageInstruction =
        "اكتب الكلمات العربية بأحرف عربية فقط. اكتب أسماء الأدوية والمختصرات الإنجليزية كما هي، دون خلط الأحرف العربية والأجنبية داخل الكلمة الواحدة. ";
}
