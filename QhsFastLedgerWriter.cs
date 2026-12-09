using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security;
using System.Text;
using System.Text.RegularExpressions;

namespace QCS
{
    internal static class QhsFastLedgerWriter
    {
        private static readonly string[] ColNames =
        {
            "A","B","C","D","E","F","G","H","I","J","K","L","M","N","O","P","Q","R","S","T",
            "U","V","W","X","Y","Z","AA","AB","AC","AD","AE","AF","AG","AH","AI","AJ","AK","AL","AM"
        };

        private static readonly string[] MergeCols =
            { "B","C","D","E","F","G","H","I","Q","R","S","T","U","V","Z","AA","AB","AC","AD","AM" };

        internal static string WriteAndOpen(
            string templatePath,
            string materialType,
            long revision,
            DateTime? confirmedOn,
            IReadOnlyList<(string[] Cells, decimal? AnnualQuantity, bool First)> lines,
            HashSet<string>? newCodes = null,
            HashSet<string>? changedCodes = null)
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "QHS_Ledger");
            Directory.CreateDirectory(tempDir);
            string fileName = $"MSDS_Inventory_{materialType}_REV{revision:D4}_{DateTime.Now:yyyyMMdd_HHmmss}.xlsm";
            string outPath = Path.Combine(tempDir, fileName);
            WriteFile(templatePath, outPath, revision, confirmedOn, lines, newCodes, changedCodes);
            Process.Start(new ProcessStartInfo(outPath) { UseShellExecute = true });
            return outPath;
        }

        internal static void WriteFile(string templatePath, string outPath, long revision, DateTime? confirmedOn,
            IReadOnlyList<(string[] Cells, decimal? AnnualQuantity, bool First)> lines,
            HashSet<string>? newCodes = null, HashSet<string>? changedCodes = null)
        {
            File.Copy(templatePath, outPath, overwrite: true);

            bool hasHighlights = (newCodes != null && newCodes.Count > 0) || (changedCodes != null && changedCodes.Count > 0);
            string styleNormalIdx = "";
            string styleNewIdx = "";
            string styleChangedIdx = "";

            using (var zip = ZipFile.Open(outPath, ZipArchiveMode.Update))
            {
                // 1. Convert .xltm template content-type to .xlsm workbook
                var ctEntry = zip.GetEntry("[Content_Types].xml");
                if (ctEntry != null)
                {
                    string ctXml;
                    using (var sr = new StreamReader(ctEntry.Open(), Encoding.UTF8)) ctXml = sr.ReadToEnd();
                    ctXml = ctXml.Replace(
                        "application/vnd.ms-excel.template.macroEnabled.main+xml",
                        "application/vnd.ms-excel.sheet.macroEnabled.main+xml");
                    ctEntry.Delete();
                    var newCt = zip.CreateEntry("[Content_Types].xml");
                    using var sw = new StreamWriter(newCt.Open(), new UTF8Encoding(false));
                    sw.Write(ctXml);
                }

                // 1-2. Append clean thin-black-border styles (Normal, New=light green, Changed=light yellow + dark red text)
                var stEntry = zip.GetEntry("xl/styles.xml");
                if (stEntry != null)
                {
                    string stXml;
                    using (var sr = new StreamReader(stEntry.Open(), Encoding.UTF8)) stXml = sr.ReadToEnd();
                    (stXml, styleNormalIdx, styleNewIdx, styleChangedIdx) = AppendLedgerStyles(stXml);
                    stEntry.Delete();
                    var newSt = zip.CreateEntry("xl/styles.xml");
                    using var sw = new StreamWriter(newSt.Open(), new UTF8Encoding(false));
                    sw.Write(stXml);
                }

                // 2. Rewrite xl/worksheets/sheet1.xml (rows 9..N + mergeCells)
                var shEntry = zip.GetEntry("xl/worksheets/sheet1.xml")
                    ?? throw new InvalidOperationException("템플릿에 sheet1.xml이 없습니다.");
                string shXml;
                using (var sr = new StreamReader(shEntry.Open(), Encoding.UTF8)) shXml = sr.ReadToEnd();

                // Extract per-column style index from template row 9 (fallback to empty)
                var colStyles = new string[39];
                var row9Match = Regex.Match(shXml, @"<row\s+r=""9""[^>]*>.*?</row>", RegexOptions.Singleline);
                if (row9Match.Success)
                {
                    foreach (Match cm in Regex.Matches(row9Match.Value, @"<c\s+r=""([A-Z]+)9""[^>]*?\bs=""(\d+)"""))
                    {
                        int idx = Array.IndexOf(ColNames, cm.Groups[1].Value);
                        if (idx >= 0) colStyles[idx] = cm.Groups[2].Value;
                    }
                }

                int sdStart = shXml.IndexOf("<sheetData>", StringComparison.Ordinal);
                int sdEnd = shXml.IndexOf("</sheetData>", StringComparison.Ordinal);
                if (sdStart < 0 || sdEnd < 0)
                    throw new InvalidOperationException("템플릿 sheetData 영역을 찾을 수 없습니다.");

                string headerRowsXml = shXml.Substring(sdStart + "<sheetData>".Length, sdEnd - (sdStart + "<sheetData>".Length));
                // Keep only rows 1..8
                var keptHeader = new StringBuilder();
                foreach (Match rm in Regex.Matches(headerRowsXml, @"<row\s+r=""(\d+)""[^>]*>.*?</row>", RegexOptions.Singleline))
                {
                    if (int.TryParse(rm.Groups[1].Value, out int rn) && rn <= 8)
                    {
                        string rowXml = rm.Value;
                        if (rn == 3)
                            rowXml = ReplaceCellInline(rowXml, "B3", "개정번호 : " + revision.ToString("D4"));
                        else if (rn == 4)
                            rowXml = ReplaceCellInline(rowXml, "B4", "개정일자 : " + (confirmedOn?.ToString("yyyy-MM-dd") ?? "(진행중)"));
                        else if (rn == 8 && hasHighlights)
                            rowXml = ReplaceCellInline(rowXml, "AN8", "변경 구분");
                        keptHeader.Append(rowXml);
                    }
                }

                // Build data rows 9..(8 + lines.Count)
                var dataRows = new StringBuilder(lines.Count * 600);
                for (int i = 0; i < lines.Count; i++)
                {
                    int rNum = i + 9;
                    var (cells, qty, _) = lines[i];
                    string code = (cells.Length > 0 ? cells[0] : "")?.Trim() ?? "";
                    bool isNew = hasHighlights && newCodes != null && newCodes.Contains(code);
                    bool isChanged = !isNew && hasHighlights && changedCodes != null && changedCodes.Contains(code);
                    string rowStyle = isNew ? styleNewIdx : (isChanged ? styleChangedIdx : styleNormalIdx);

                    dataRows.Append("<row r=\"").Append(rNum).Append("\" spans=\"1:40\">");
                    for (int c = 0; c < 39; c++)
                    {
                        string colRef = ColNames[c] + rNum;
                        string sIdx = !string.IsNullOrEmpty(rowStyle) ? rowStyle : colStyles[c];
                        string styleAttr = string.IsNullOrEmpty(sIdx) ? "" : $" s=\"{sIdx}\"";

                        if (c == 26 && qty.HasValue) // AA: AnnualQuantity
                        {
                            dataRows.Append("<c r=\"").Append(colRef).Append('"').Append(styleAttr)
                                .Append("><v>").Append(qty.Value.ToString(CultureInfo.InvariantCulture)).Append("</v></c>");
                        }
                        else if (c == 27 && qty.HasValue) // AB: =AA{r}/240
                        {
                            dataRows.Append("<c r=\"").Append(colRef).Append('"').Append(styleAttr)
                                .Append("><f>AA").Append(rNum).Append("/240</f></c>");
                        }
                        else
                        {
                            string val = c < cells.Length ? (cells[c] ?? "") : "";
                            if (val.Length > 0)
                            {
                                dataRows.Append("<c r=\"").Append(colRef).Append('"').Append(styleAttr)
                                    .Append(" t=\"inlineStr\"><is><t xml:space=\"preserve\">")
                                    .Append(EscapeXml(val))
                                    .Append("</t></is></c>");
                            }
                            else if (styleAttr.Length > 0)
                            {
                                dataRows.Append("<c r=\"").Append(colRef).Append('"').Append(styleAttr).Append("/>");
                            }
                        }
                    }
                    if (isNew || isChanged)
                    {
                        string statusLabel = isNew ? "신규" : "개정";
                        string stAttr = string.IsNullOrEmpty(rowStyle) ? "" : $" s=\"{rowStyle}\"";
                        dataRows.Append("<c r=\"AN").Append(rNum).Append('"').Append(stAttr)
                            .Append(" t=\"inlineStr\"><is><t>").Append(statusLabel).Append("</t></is></c>");
                    }
                    dataRows.Append("</row>");
                }

                // Rebuild sheetData
                string beforeSd = shXml.Substring(0, sdStart + "<sheetData>".Length);
                string afterSd = shXml.Substring(sdEnd);

                // Rebuild mergeCells (keep header merges <= row 8, add data merges >= row 9)
                var keptMerges = new List<string>();
                var mcMatch = Regex.Match(afterSd, @"<mergeCells\b[^>]*>.*?</mergeCells>", RegexOptions.Singleline);
                if (mcMatch.Success)
                {
                    foreach (Match m in Regex.Matches(mcMatch.Value, @"<mergeCell\s+ref=""([A-Z]+)(\d+):([A-Z]+)(\d+)""\s*/>"))
                    {
                        if (int.TryParse(m.Groups[2].Value, out int r1) && r1 <= 8)
                            keptMerges.Add(m.Value);
                    }
                }

                for (int start = 0; start < lines.Count;)
                {
                    int end = start + 1;
                    while (end < lines.Count && !lines[end].First) end++;
                    if (end - start > 1)
                    {
                        int r1 = start + 9;
                        int r2 = end + 8;
                        foreach (string col in MergeCols)
                            keptMerges.Add($"<mergeCell ref=\"{col}{r1}:{col}{r2}\"/>");
                    }
                    start = end;
                }

                string newMergeXml = keptMerges.Count > 0
                    ? $"<mergeCells count=\"{keptMerges.Count}\">{string.Join("", keptMerges)}</mergeCells>"
                    : "";

                if (mcMatch.Success)
                    afterSd = afterSd.Substring(0, mcMatch.Index) + newMergeXml + afterSd.Substring(mcMatch.Index + mcMatch.Length);
                else if (newMergeXml.Length > 0)
                    afterSd = afterSd.Replace("</sheetData>", "</sheetData>" + newMergeXml);

                // Remove stale calcChain/autoFilter if needed
                string finalXml = beforeSd + keptHeader + dataRows + afterSd;
                shEntry.Delete();
                var newSh = zip.CreateEntry("xl/worksheets/sheet1.xml");
                using (var sw = new StreamWriter(newSh.Open(), new UTF8Encoding(false)))
                    sw.Write(finalXml);

                var cc = zip.GetEntry("xl/calcChain.xml");
                cc?.Delete();
            }


        }

        private static (string Xml, string NormalStyleIdx, string NewStyleIdx, string ChangedStyleIdx) AppendLedgerStyles(string stXml)
        {
            // 1. Add normal black font and dark red font
            int fontIdx = 0;
            var fm = Regex.Match(stXml, @"<fonts\b[^>]*count=""(\d+)""[^>]*>");
            if (fm.Success)
            {
                fontIdx = int.Parse(fm.Groups[1].Value, CultureInfo.InvariantCulture);
                stXml = stXml.Replace(fm.Value, fm.Value.Replace($"count=\"{fontIdx}\"", $"count=\"{fontIdx + 2}\""));
                string blackFont = "<font><sz val=\"10\"/><color rgb=\"FF000000\"/><name val=\"맑은 고딕\"/></font>";
                string redFont = "<font><sz val=\"10\"/><color rgb=\"FFC00000\"/><name val=\"맑은 고딕\"/></font>";
                stXml = stXml.Replace("</fonts>", blackFont + redFont + "</fonts>");
            }

            // 2. Add thin black all-around border
            int borderIdx = 0;
            var bm = Regex.Match(stXml, @"<borders\b[^>]*count=""(\d+)""[^>]*>");
            if (bm.Success)
            {
                borderIdx = int.Parse(bm.Groups[1].Value, CultureInfo.InvariantCulture);
                stXml = stXml.Replace(bm.Value, bm.Value.Replace($"count=\"{borderIdx}\"", $"count=\"{borderIdx + 1}\""));
                string thinBorder = "<border><left style=\"thin\"><color rgb=\"FF000000\"/></left><right style=\"thin\"><color rgb=\"FF000000\"/></right><top style=\"thin\"><color rgb=\"FF000000\"/></top><bottom style=\"thin\"><color rgb=\"FF000000\"/></bottom><diagonal/></border>";
                stXml = stXml.Replace("</borders>", thinBorder + "</borders>");
            }

            // 3. Add three fills: white, light green (FFE2F0D9), light yellow (FFFFF2CC)
            int fillIdx = 0;
            var flm = Regex.Match(stXml, @"<fills\b[^>]*count=""(\d+)""[^>]*>");
            if (flm.Success)
            {
                fillIdx = int.Parse(flm.Groups[1].Value, CultureInfo.InvariantCulture);
                stXml = stXml.Replace(flm.Value, flm.Value.Replace($"count=\"{fillIdx}\"", $"count=\"{fillIdx + 3}\""));
                string whiteFill = "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFFFFFFF\"/><bgColor indexed=\"64\"/></patternFill></fill>";
                string greenFill = "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFE2F0D9\"/><bgColor indexed=\"64\"/></patternFill></fill>";
                string yellowFill = "<fill><patternFill patternType=\"solid\"><fgColor rgb=\"FFFFF2CC\"/><bgColor indexed=\"64\"/></patternFill></fill>";
                stXml = stXml.Replace("</fills>", whiteFill + greenFill + yellowFill + "</fills>");
            }

            // 4. Add three cellXfs (normal, new, changed)
            int xfIdx = 0;
            var xfm = Regex.Match(stXml, @"<cellXfs\b[^>]*count=""(\d+)""[^>]*>");
            if (xfm.Success)
            {
                xfIdx = int.Parse(xfm.Groups[1].Value, CultureInfo.InvariantCulture);
                stXml = stXml.Replace(xfm.Value, xfm.Value.Replace($"count=\"{xfIdx}\"", $"count=\"{xfIdx + 3}\""));
                string normXf = $"<xf numFmtId=\"0\" fontId=\"{fontIdx}\" fillId=\"{fillIdx}\" borderId=\"{borderIdx}\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"left\" vertical=\"top\" wrapText=\"1\"/></xf>";
                string newXf = $"<xf numFmtId=\"0\" fontId=\"{fontIdx}\" fillId=\"{fillIdx + 1}\" borderId=\"{borderIdx}\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"left\" vertical=\"top\" wrapText=\"1\"/></xf>";
                string chgXf = $"<xf numFmtId=\"0\" fontId=\"{fontIdx + 1}\" fillId=\"{fillIdx + 2}\" borderId=\"{borderIdx}\" xfId=\"0\" applyFont=\"1\" applyFill=\"1\" applyBorder=\"1\" applyAlignment=\"1\"><alignment horizontal=\"left\" vertical=\"top\" wrapText=\"1\"/></xf>";
                stXml = stXml.Replace("</cellXfs>", normXf + newXf + chgXf + "</cellXfs>");
                return (stXml,
                    xfIdx.ToString(CultureInfo.InvariantCulture),
                    (xfIdx + 1).ToString(CultureInfo.InvariantCulture),
                    (xfIdx + 2).ToString(CultureInfo.InvariantCulture));
            }
            return (stXml, "", "", "");
        }

        private static string ReplaceCellInline(string rowXml, string cellRef, string text)
        {
            string replacement = $"<c r=\"{cellRef}\" t=\"inlineStr\"><is><t>{EscapeXml(text)}</t></is></c>";
            var m = Regex.Match(rowXml, $@"<c\s+r=""{cellRef}""[^>]*(?:/>|>.*?</c>)", RegexOptions.Singleline);
            if (m.Success)
            {
                var sm = Regex.Match(m.Value, @"\bs=""(\d+)""");
                string sAttr = sm.Success ? $" s=\"{sm.Groups[1].Value}\"" : "";
                replacement = $"<c r=\"{cellRef}\"{sAttr} t=\"inlineStr\"><is><t>{EscapeXml(text)}</t></is></c>";
                return rowXml.Substring(0, m.Index) + replacement + rowXml.Substring(m.Index + m.Length);
            }
            return rowXml.Replace("</row>", replacement + "</row>");
        }

        private static string EscapeXml(string s)
        {
            // Strip illegal XML 1.0 control chars
            var sb = new StringBuilder(s.Length);
            foreach (char ch in s)
            {
                if (ch == '\t' || ch == '\n' || ch == '\r' || ch >= 0x20)
                    sb.Append(ch);
            }
            return SecurityElement.Escape(sb.ToString()) ?? "";
        }
    }
}
