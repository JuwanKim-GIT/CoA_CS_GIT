using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace QCS.Analysis;

internal static class MsdsGhsPictogramTrial
{
    private static readonly Regex Heading = new(
        @"^\s*(?:제\s*)?(?<section>[23])\s*[.．)]\s*(?:유해성|구성\s*성분|Hazards?\s+identification|Composition)",
        RegexOptions.IgnoreCase);
    private static readonly Regex PictogramLabel = new(@"그림\s*문자|\bpictograms?\b", RegexOptions.IgnoreCase);

    internal static async Task<(byte[] Bytes, int[] Pages)> ReadSectionAsync(string path, CancellationToken ct)
    {
        var documentText = await new MsdsPdfTextExtractor().ExtractAsync(path, ct);
        var found = new List<int>();
        bool insideSection = false;
        foreach (var page in documentText.Pages)
        {
            bool containsLabel = false;
            foreach (string line in page.Text.Split('\n'))
            {
                var heading = Heading.Match(line);
                if (heading.Success) insideSection = heading.Groups["section"].Value == "2";
                if (insideSection && PictogramLabel.IsMatch(line))
                    containsLabel = true;
            }
            if (containsLabel) found.Add(page.PageNumber);
        }
        var pages = found.Distinct().ToArray();
        if (pages.Length == 0)
            throw new InvalidOperationException("PDF 2항에서 그림문자 영역을 찾지 못했습니다. 원문 확인이 필요합니다.");

        return await Task.Run(() =>
        {
            using var input = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            using var output = new PdfDocument();
            foreach (int page in pages)
            {
                ct.ThrowIfCancellationRequested();
                output.AddPage(input.Pages[page - 1]);
            }
            using var stream = new MemoryStream();
            output.Save(stream, false);
            return (stream.ToArray(), pages);
        }, ct);
    }

    internal static string? CanonicalCodes(string value)
    {
        var codes = Regex.Split(value.Trim(), @"[,;\s]+").Where(code => code.Length > 0).ToArray();
        return codes.Length > 0 && codes.All(code => Regex.IsMatch(code, @"^GHS0[1-9]$"))
            ? string.Join(", ", codes.Distinct(StringComparer.Ordinal)) : null;
    }
}
