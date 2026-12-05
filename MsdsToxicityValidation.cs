using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;

namespace QCS;

internal static class MsdsToxicityValidation
{
    private static readonly Regex Metric = new(@"\b(?:LD\s*50|LC\s*50|ATE)\b", RegexOptions.IgnoreCase);
    private static readonly Regex Route = new(@"경구|경피|흡입|복강내|피하|정맥(?:내)?|\b(?:oral|dermal|inhal(?:ation|ed)?|intraperitoneal|subcutaneous|intravenous)\b", RegexOptions.IgnoreCase);
    private static readonly Regex InhalationForm = new(@"먼지|연무|분진|미스트|증기|가스|기체|\b(?:mist|dust|vapou?r|gas|aerosol)\b", RegexOptions.IgnoreCase);
    private static readonly Regex ExposureTime = new(@"\d+(?:[.,]\d+)?\s*(?:시간|분|hours?\b|hrs?\b|h\b|minutes?\b|min\b)", RegexOptions.IgnoreCase);
    private static readonly Regex Cas = new(@"(?<!\d)\d{2,7}-\d{2}-\d(?!\d)");
    private static readonly Regex Quantity = new(
        @"(?<sign>[<>]=?|[≤≥~≈])?\s*(?<number>\d[\d.,]*)\s*(?<unit>(?:[a-zμµ]{1,4})\s*/\s*(?:kg|m[³3]|g|l)(?:\s+(?:body\s*weight|b\.?w\.?|체중))?|pp[mb])(?![a-z])",
        RegexOptions.IgnoreCase);
    private static readonly Regex AnimalLabel = new(@"(?:\bAnimal|실험동물|생물종)\s*[:：]\s*(?<animal>[^,;()\r\n]+)",
        RegexOptions.IgnoreCase);
    private static readonly Regex Label = new(@"\b(?:L[DC]\s*50|oral|dermal|inhalation)\b|경구|경피|흡입", RegexOptions.IgnoreCase);
    private static readonly Regex LeadingLabel = new(
        @"^\s*(?:(?:LD|LC)\s*50|경구|경피|흡입|oral\b|dermal\b|inhalation\b)[\s:–-]+", RegexOptions.IgnoreCase);

    internal static bool Supports(string field) => field is "oral_ld50" or "dermal_ld50" or "inhalation_lc50";

    private static string RouteCode(string value) => value.ToUpperInvariant() switch
    {
        "경구" or "ORAL" => "oral_ld50",
        "경피" or "DERMAL" => "dermal_ld50",
        "흡입" or "INHALATION" or "INHALED" or "INHAL" => "inhalation_lc50",
        _ => ""
    };

    internal static string[] ResultLines(string value) => value.Split(new[] { "\r\n", "\n", "\r" },
        StringSplitOptions.RemoveEmptyEntries).Where(line => !string.IsNullOrWhiteSpace(line)).ToArray();

    internal static string SelectRepresentativeLine(string value, string[][] priority)
    {
        var lines = ResultLines(value);
        if (lines.Length <= 1) return value;

        foreach (var group in priority)
        {
            foreach (string line in lines)
            {
                string text = RemoveLeadingLabel(line);
                if (group.Any(species => text.StartsWith(species, StringComparison.OrdinalIgnoreCase) &&
                    (text.Length == species.Length || !char.IsLetterOrDigit(text[species.Length]))) ||
                    group.Any(species => Regex.IsMatch(text,
                        @"(?:\bAnimal|실험동물|생물종)\s*[:：]\s*" + Regex.Escape(species) + @"(?![\p{L}\p{N}])",
                        RegexOptions.IgnoreCase)))
                    return line;
            }
        }
        return value;
    }

    private static string RemoveLeadingLabel(string value)
    {
        for (var prefix = LeadingLabel.Match(value); prefix.Success; prefix = LeadingLabel.Match(value))
            value = value[prefix.Length..];
        return value.TrimStart();
    }

    private static string Compact(string value) =>
        string.Concat(value.Where(ch => !char.IsWhiteSpace(ch))).ToUpperInvariant();

    private static bool SameQuantity(Match left, Match right)
    {
        if (!left.Success || !right.Success) return false;
        string Sign(Match match) => match.Groups["sign"].Value.Replace("≥", ">=").Replace("≤", "<=");
        string Unit(Match match) => Compact(match.Groups["unit"].Value);
        bool Number(Match match, out decimal number) => decimal.TryParse(match.Groups["number"].Value,
            NumberStyles.AllowDecimalPoint | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out number);
        return Sign(left) == Sign(right) && Unit(left) == Unit(right) &&
            Number(left, out var lhs) && Number(right, out var rhs) && lhs == rhs;
    }

    private static string Animal(string input, Match quantity)
    {
        string prefix = InhalationForm.Replace(Label.Replace(input[..quantity.Index], ""), "").Trim(' ', '\t', '-', '–', ':', '(');
        if (prefix.Length > 0) return prefix;
        var explicitAnimal = AnimalLabel.Match(input);
        if (explicitAnimal.Success) return explicitAnimal.Groups["animal"].Value.Trim();
        return Regex.Match(input[(quantity.Index + quantity.Length)..], @"^\s*\((?<animal>[^()]+)\)").Groups["animal"].Value.Trim();
    }

    private static bool SameQualifiers(string left, string right) =>
        ExposureTime.Matches(left).Select(m => Compact(m.Value)).SequenceEqual(ExposureTime.Matches(right).Select(m => Compact(m.Value))) &&
        InhalationForm.Matches(left).Select(m => m.Value).SequenceEqual(InhalationForm.Matches(right).Select(m => m.Value));

    internal static string? FindEvidence(string path, int pageNumber, string cas, string ingredient, string value, string field, CancellationToken ct)
    {
        var expected = Quantity.Match(value);
        string requiredMetric = field == "inhalation_lc50" ? "LC50" : "LD50";
        if (!expected.Success || Quantity.Matches(value).Count != 1 ||
            Metric.Matches(value).Any(metric => Compact(metric.Value) != requiredMetric) ||
            Route.Matches(value).Any(route => RouteCode(route.Value) != field)) return null;
        using var document = PdfDocument.Open(path);
        if (pageNumber < 1 || pageNumber > document.NumberOfPages) return null;
        string name = Compact(ingredient);
        string animal = Animal(value, expected);
        string excerpt = Compact(value);
        double? ownerX = null;
        // A component header can be at the bottom of the preceding page.
        for (int number = Math.Max(1, pageNumber - 1); number <= pageNumber; number++)
        {
            foreach (var line in ReadLines(document.GetPage(number)))
            {
                ct.ThrowIfCancellationRequested();
                var metric = Metric.Match(line.Text);
                string heading = metric.Success ? line.Text[..metric.Index] : line.Text;
                var identifiers = Cas.Matches(heading);
                bool named = identifiers.Count > 0
                    ? identifiers.Any(match => match.Value == cas)
                    : name.Length >= 3 && Regex.Replace(Compact(heading), @"[\s:：-]+$", "") == name;
                if (named) ownerX = line.Left;
                else if (identifiers.Count > 0 || (ownerX.HasValue && line.Left <= ownerX.Value + 12 &&
                    (!metric.Success || heading.Trim().Length > 0)))
                    ownerX = null;

                if (number != pageNumber || !ownerX.HasValue || !metric.Success ||
                    Compact(metric.Value) != requiredMetric) continue;
                string result = line.Text[metric.Index..];
                var sourceQuantity = Quantity.Match(result);
                if (!sourceQuantity.Success || !Route.Matches(result[..sourceQuantity.Index]).Any(route => RouteCode(route.Value) == field) ||
                    Route.Matches(result[..sourceQuantity.Index]).Any(route => RouteCode(route.Value) != field)) continue;
                if (SameQuantity(expected, sourceQuantity) && Compact(result).Contains(excerpt, StringComparison.Ordinal) &&
                    (animal.Length == 0 || string.Equals(animal, Animal(result, sourceQuantity), StringComparison.Ordinal)) &&
                    SameQualifiers(value, result))
                    return line.Text;
            }
        }
        return null;
    }

    private static IEnumerable<(double Left, string Text)> ReadLines(Page page)
    {
        foreach (var group in page.GetWords().GroupBy(word => Math.Round(word.BoundingBox.Bottom / 3.0) * 3)
                     .OrderByDescending(group => group.Key))
        {
            var words = group.OrderBy(word => word.BoundingBox.Left).ToArray();
            yield return (words[0].BoundingBox.Left, string.Join(" ", words.Select(word => word.Text)));
        }
    }
}
