using System.Text.RegularExpressions;
﻿using Digital_Pharma.Models;
using System.Text.Json;

namespace Digital_Pharma.Services
{
    public class OpenFdaService
    {
        private readonly HttpClient _httpClient;

        public OpenFdaService(HttpClient httpClient)
        {
            _httpClient = httpClient;
        }

        public async Task<OpenFdaResponse?> GetDrugDataAsync(string drugName)
        {
            if (string.IsNullOrEmpty(drugName)) return null;

            string encodedDrugName = Uri.EscapeDataString(drugName);
            string url = $"https://api.fda.gov/drug/label.json?search=(openfda.brand_name:\"{encodedDrugName}\"+openfda.generic_name:\"{encodedDrugName}\")&limit=1";

            try
            {
                var response = await _httpClient.GetAsync(url);
                if (response.IsSuccessStatusCode)
                {
                    string jsonString = await response.Content.ReadAsStringAsync();
                    var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                    return JsonSerializer.Deserialize<OpenFdaResponse>(jsonString, options);
                }
            }
            catch (Exception ex)
            {
                Console.WriteLine($"Error fetching {drugName}: {ex.Message}");
            }
            return null;
        }

        // ── Autocomplete suggestions ───────────────────────────────────────────
        public async Task<List<string>> GetDrugSuggestionsAsync(string query, CancellationToken cancellationToken = default)
        {
            var words = Regex.Matches(query.ToLowerInvariant(), @"[\p{L}\p{Nd}]+")
                .Select(match => match.Value).Take(6).ToArray();
            if (words.Length == 0 || words.Sum(word => word.Length) < 2) return [];

            var fields = new[] { "brand_name", "generic_name", "substance_name" };
            var search = string.Join(" OR ", fields.Select(field =>
                "(" + string.Join(" AND ", words.Select(word => $"openfda.{field}:{word}*")) + ")"));
            var url = "https://api.fda.gov/drug/label.json?limit=20&search=" + Uri.EscapeDataString(search);
            var labelsTask = ReadSuggestionsAsync<OpenFdaResponse>(url, cancellationToken);
            var spellingTask = query.Length >= 4
                ? ReadSuggestionsAsync<JsonElement>(
                    "https://rxnav.nlm.nih.gov/REST/spellingsuggestions.json?name=" + Uri.EscapeDataString(query),
                    cancellationToken)
                : Task.FromResult(default(JsonElement));
            await Task.WhenAll(labelsTask, spellingTask);

            var data = await labelsTask;
            var spelling = await spellingTask;
            var corrections = spelling.ValueKind == JsonValueKind.Object &&
                spelling.TryGetProperty("suggestionGroup", out var group) &&
                group.TryGetProperty("suggestionList", out var list) &&
                list.TryGetProperty("suggestion", out var names) && names.ValueKind == JsonValueKind.Array
                ? names.EnumerateArray().Select(name => name.GetString()).OfType<string>()
                : Enumerable.Empty<string>();

            return (data?.Results ?? [])
                .SelectMany(result => (result.OpenFda?.BrandName ?? [])
                    .Concat(result.OpenFda?.GenericName ?? []).Concat(result.OpenFda?.SubstanceName ?? []))
                .Concat(corrections)
                .Where(name => !string.IsNullOrWhiteSpace(name) && name.Length <= 100 &&
                    !name.Equals(query, StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderByDescending(name => name.StartsWith(query, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(name => name.Contains(query, StringComparison.OrdinalIgnoreCase))
                .Take(16).ToList();
        }

        private async Task<T?> ReadSuggestionsAsync<T>(string url, CancellationToken cancellationToken)
        {
            try
            {
                using var response = await _httpClient.GetAsync(url, cancellationToken);
                if (!response.IsSuccessStatusCode) return default;

                using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                return await JsonSerializer.DeserializeAsync<T>(stream, cancellationToken: cancellationToken);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or OperationCanceledException)
            {
                return default;
            }
        }
    }
}
