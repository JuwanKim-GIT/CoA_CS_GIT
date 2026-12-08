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
        int extractedPageCount = documentText.Pages.Count;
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
            if (containsLabel)
            {
                found.Add(page.PageNumber);
                if (page.PageNumber + 1 <= extractedPageCount)
                    found.Add(page.PageNumber + 1);
            }
        }
        var pages = found.Distinct().OrderBy(p => p).ToArray();

        return await Task.Run(() =>
        {
            using var input = PdfReader.Open(path, PdfDocumentOpenMode.Import);
            if (input.PageCount == 0)
                throw new InvalidOperationException("PDF에 페이지가 없습니다.");

            // 아웃라인/이미지 기반 PDF 등 텍스트 기반 2항 탐색 실패 시 앞 1~3페이지 폴백 전달
            int[] targetPages = pages.Length > 0
                ? pages.Where(p => p >= 1 && p <= input.PageCount).ToArray()
                : Enumerable.Range(1, Math.Min(3, input.PageCount)).ToArray();

            using var output = new PdfDocument();
            foreach (int page in targetPages)
            {
                ct.ThrowIfCancellationRequested();
                output.AddPage(input.Pages[page - 1]);
            }
            using var stream = new MemoryStream();
            output.Save(stream, false);
            return (stream.ToArray(), targetPages);
        }, ct);
    }

    internal static string? CanonicalCodes(string value)
    {
        var codes = Regex.Split(value.Trim(), @"[,;\s]+").Where(code => code.Length > 0).ToArray();
        return codes.Length > 0 && codes.All(code => Regex.IsMatch(code, @"^GHS0[1-9]$"))
            ? string.Join(", ", codes.Distinct(StringComparer.Ordinal)) : null;
    }
}
