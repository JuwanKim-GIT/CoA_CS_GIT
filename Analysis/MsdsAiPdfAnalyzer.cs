using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace QCS.Analysis
{
    // PDF 원본을 Responses API에 직접 전달한다. 기존 C# PDF 파서와 독립적이다.
    public sealed class MsdsAiPdfAnalyzer
    {
        private static readonly HttpClient Client = new HttpClient { Timeout = TimeSpan.FromMinutes(6) };
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> NoTemperatureModels = new(StringComparer.OrdinalIgnoreCase);
        private static readonly string[] FieldKeys = {
            "msds_product_name", "msds_supplier_name", "msds_sds_code", "msds_supplier_phone",
            "msds_supplier_address", "msds_revision_date", "msds_revision_number",
            "msds_un_number", "msds_flash_point", "msds_autoignition", "msds_vapor_pressure",
            "msds_moel_submission_no", "msds_lel", "msds_uel", "msds_hazard_codes", "msds_ppe", "msds_molecular_formula", "msds_physical_state", "msds_hazardous_goods_class", "msds_reactivity"
        };

        private const string SectionExtractionRules =
            "Build ingredients exclusively from the named composition rows in section 3. " +
            "Use sections 8 and 11 only to enrich those rows. Do not create a row from a name mentioned in those sections, even if it has its own CAS number. " +
            "For msds_autoignition, read only the auto-ignition temperature (자연발화온도 or 자연발화점) entry in section 9. " +
            "For msds_hazardous_goods_class, read only the 위험물안전관리법 entry in section 15. " +
            "For both fields quote the actual entry as source_text, preserving its explicit 자료 없음 or equivalent wording. " +
            "Return null if the entry is missing. Do not use flammability, flash point, or transport classifications as substitutes. ";

        private readonly string _apiKey;
        private readonly string _model;
        private readonly Action<string>? _progress;

        public MsdsAiPdfAnalyzer(string apiKey, string model) : this(apiKey, model, null) { }

        internal MsdsAiPdfAnalyzer(string apiKey, string model, Action<string>? progress)
        {
            if (string.IsNullOrWhiteSpace(apiKey)) throw new ArgumentException("API Key가 비어 있습니다.");
            if (string.IsNullOrWhiteSpace(model)) throw new ArgumentException("AI 모델이 비어 있습니다.");
            _apiKey = apiKey.Trim();
            _model = model.Trim();
            _progress = progress;
        }

        public async Task<MsdsAnalysisResult> AnalyzeAsync(string pdfPath, CancellationToken ct = default)
        {
            if (!File.Exists(pdfPath)) throw new FileNotFoundException("PDF를 찾을 수 없습니다.", pdfPath);
            byte[] bytes = await File.ReadAllBytesAsync(pdfPath, ct);
            if (bytes.Length > 45 * 1024 * 1024)
                throw new InvalidOperationException("PDF 크기가 45MB를 초과합니다. 파일을 나누어 분석하세요.");

            
            string prompt = "You are an MSDS/SDS extraction assistant. Read the attached PDF directly. " +
                "Return ONLY a JSON object with keys 'fields' (object), 'ingredients' (array), and 'warnings' (array of strings). " +
                "For each of these field keys provide an object {value: string|null, source_page: integer|null, source_text: string|null}: " +
                string.Join(", ", FieldKeys) + ". " +
                "ingredients must contain {name: string|null, cas_number: string|null, concentration_raw: string|null, twa: string|null, stel: string|null, oral_ld50: string|null, dermal_ld50: string|null, inhalation_lc50: string|null, source_page: integer|null, source_text: string|null}. " +
                SectionExtractionRules + "Use exact source evidence, do not infer or invent missing data. Use null when absent. " +
                "Keep supplier and importer distinct; supplier is the document's supplier/manufacturer. " +
                "Do not confuse first issue date with revision date. Do not merge ingredients sharing CAS unless document explicitly does. Enumerate every section 3 ingredient across page breaks, even if toxicity and exposure data are absent. Korean label 제품 등록 번호 is an MSDS submission number when explicitly printed. " +
                "Read H codes from the hazard statements entry in section 2 and preserve their printed notation and separators. If that entry explicitly says not classified, return that wording. " +
                "Preserve 'not applicable', 'not available', and 'not classified' literally instead of null when stated. " +
                "Preserve revision date and revision number exactly as printed. For each ingredient match section 8 TWA/STEL and section 11 oral LD50, dermal LD50, inhalation LC50 by explicit identity; never use mixture values or other routes. Retain all reported values, species, units, inequalities and exposure times verbatim. Preserve the printed separators and line breaks between multiple results. Do not convert units or infer missing values. When multiple LD50/LC50 entries exist for the same route and ingredient, list EVERY entry without omitting secondary or additional species/values; never paraphrase or translate printed route/form words (e.g. keep 가스 as 가스, 기체 as 기체, 증기 as 증기) and do not insert extra words like 흡입 inside parentheses unless explicitly printed that way. Extract physical state and molecular formula from explicit product information, hazardous goods classification from section 15, and reactivity as original section 10 wording, not a yes/no judgment. For supplier phone use the ordinary supplier Tel in section 1 only; never substitute emergency phone or fax. For msds_ppe extract explicit personal protective equipment in section 8. Molecular formula must be explicitly a molecular formula, never molecular weight. Hazardous goods classification must be the Korean Dangerous Substances Safety Management Act entry in section 15, never transport class from section 14. Reactivity must be the explicit chemical stability and hazardous reaction entry, not conditions to avoid; do not infer a boolean. For oral LD50 allow only oral (경구); exclude intraperitoneal (복강내), subcutaneous (피하), intravenous and other routes. For dermal LD50 allow only dermal (경피); exclude subcutaneous injection. For inhalation LC50 allow only explicit inhalation LC50. If no matching route exists return null. Check every returned toxicity line against its route and ingredient before returning JSON. Extract msds_moel_submission_no only from an explicitly labelled MSDS submission or product registration number in the document, never the filename or SDS code. If absent return null. For molecular formula return null if only molecular weight is present. Include every item of the section 15 dangerous goods entry including threshold quantity (역치). Respond in original document language.";

            var input = new object[] { new {
                role = "user",
                content = new object[] {
                    new { type = "input_text", text = prompt },
                    new { type = "input_file", filename = Path.GetFileName(pdfPath), file_data = "data:application/pdf;base64," + Convert.ToBase64String(bytes) }
                }
            } };
            return await SendAndParseAsync(input, pdfPath, MsdsEngineMode.AiDirect, ct);
        }

        // Hybrid: send only locally extracted text; never attach the PDF file.
        public async Task<MsdsAnalysisResult> AnalyzeTextAsync(string pdfPath, string fullText, CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(fullText))
                throw new InvalidOperationException("PDF에서 추출된 텍스트가 없습니다.");

            // PdfPig can return incorrect character mappings for embedded Korean fonts.
            // When the extracted Korean is visibly corrupted, use the original PDF
            // through the existing direct-PDF analysis path instead of feeding bad text to AI.
            if (LooksLikeBrokenKorean(fullText))
            {
                _progress?.Invoke("텍스트가 깨져 PDF 원본으로 AI 원추출을 진행합니다.");
                var direct = await AnalyzeAsync(pdfPath, ct);
                direct.Warnings.Add("로컬 PDF 텍스트 문자 매핑 이상 감지: PDF 원본 직접 분석으로 전환");
                return direct;
            }

            string prompt = "You are an MSDS/SDS extraction assistant. Analyze the FULL PDF text provided below, not an attached PDF. " +
                "Page markers [PAGE N] indicate source pages. Text may have imperfect table layout. " +
                "Return ONLY a JSON object with keys 'fields' (object), 'ingredients' (array), and 'warnings' (array of strings). " +
                "For each of these field keys provide an object {value: string|null, source_page: integer|null, source_text: string|null}: " +
                string.Join(", ", FieldKeys) + ". " +
                "ingredients must contain {name: string|null, cas_number: string|null, concentration_raw: string|null, twa: string|null, stel: string|null, oral_ld50: string|null, dermal_ld50: string|null, inhalation_lc50: string|null, source_page: integer|null, source_text: string|null}. " +
                SectionExtractionRules + "Use exact source evidence, do not infer or invent missing data. Use null when absent. " +
                "Keep supplier and importer distinct; supplier is the document's supplier/manufacturer. " +
                "Do not confuse first issue date with revision date. Do not merge ingredients sharing CAS unless document explicitly does. Enumerate every section 3 ingredient across page breaks, even if toxicity and exposure data are absent. Korean label 제품 등록 번호 is an MSDS submission number when explicitly printed. " +
                "Read H codes from the hazard statements entry in section 2 and preserve their printed notation and separators. If that entry explicitly says not classified, return that wording. " +
                "Preserve 'not applicable', 'not available', and 'not classified' literally instead of null when stated. " +
                "Preserve revision date and revision number exactly as printed. For each ingredient match section 8 TWA/STEL and section 11 oral LD50, dermal LD50, inhalation LC50 by explicit identity; never use mixture values or other routes. Retain all reported values, species, units, inequalities and exposure times verbatim. Preserve the printed separators and line breaks between multiple results. Do not convert units or infer missing values. When multiple LD50/LC50 entries exist for the same route and ingredient, list EVERY entry without omitting secondary or additional species/values; never paraphrase or translate printed route/form words (e.g. keep 가스 as 가스, 기체 as 기체, 증기 as 증기) and do not insert extra words like 흡입 inside parentheses unless explicitly printed that way. Extract physical state and molecular formula from explicit product information, hazardous goods classification from section 15, and reactivity as original section 10 wording, not a yes/no judgment. For supplier phone use the ordinary supplier Tel in section 1 only; never substitute emergency phone or fax. For msds_ppe extract explicit personal protective equipment in section 8. Molecular formula must be explicitly a molecular formula, never molecular weight. Hazardous goods classification must be the Korean Dangerous Substances Safety Management Act entry in section 15, never transport class from section 14. Reactivity must be the explicit chemical stability and hazardous reaction entry, not conditions to avoid; do not infer a boolean. For oral LD50 allow only oral (경구); exclude intraperitoneal (복강내), subcutaneous (피하), intravenous and other routes. For dermal LD50 allow only dermal (경피); exclude subcutaneous injection. For inhalation LC50 allow only explicit inhalation LC50. If no matching route exists return null. Check every returned toxicity line against its route and ingredient before returning JSON. Extract msds_moel_submission_no only from an explicitly labelled MSDS submission or product registration number in the document, never the filename or SDS code. If absent return null. For molecular formula return null if only molecular weight is present. Include every item of the section 15 dangerous goods entry including threshold quantity (역치). Respond in original document language.";

            var input = new object[] { new {
                role = "user",
                content = new object[] {
                    new { type = "input_text", text = prompt + "\n\n=== BEGIN MSDS TEXT ===\n" + fullText + "\n=== END MSDS TEXT ===" }
                }
            } };
            var result = await SendAndParseAsync(input, pdfPath, MsdsEngineMode.AiDirect, ct);
            // Section 3 CAS coverage is checked independently of the AI response.
            var section = Regex.Match(fullText, @"(?s)(?:^|\n)\s*3\s*[.．]\s*(?:구성\s*성분|성분의|Composition).*?(?=(?:^|\n)\s*4\s*[.．]\s*(?:응급|First\s*aid))", RegexOptions.IgnoreCase);
            if (section.Success)
            {
                var expected = Regex.Matches(section.Value, @"(?<!\d)\d{2,7}-\d{2}-\d(?!\d)").Cast<Match>().Select(m => m.Value).Distinct().ToArray();
                var missing = expected.Where(c => !result.Ingredients.Any(i => string.Equals(i.CasNumber?.Trim(), c, StringComparison.Ordinal))).ToArray();
                if (missing.Length > 0)
                {
                    _progress?.Invoke($"누락된 구성성분 {missing.Length}건을 확인하기 위해 AI 원추출을 다시 요청합니다.");
                    // Retry once with explicit missing CAS identifiers, not previous document values.
                    var retryInput = new object[] { new { role = "user", content = new object[] { new { type = "input_text", text = prompt + "\nReturn the COMPLETE document result. Section 3 includes these CAS identifiers; do not omit them: " + string.Join(", ", expected) + "\n" + fullText } } } };
                    MsdsAnalysisResult retry;
                    try { retry = await SendAndParseAsync(retryInput, pdfPath, MsdsEngineMode.AiDirect, ct); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception) { retry = new MsdsAnalysisResult(); result.Warnings.Add("구성성분 재분석 실패: 원문 확인 필요"); }
                    foreach (var c in missing)
                    {
                        var recovered = retry.Ingredients.Where(i => string.Equals(i.CasNumber?.Trim(), c, StringComparison.Ordinal)).ToArray();
                        if (recovered.Length > 0) result.Ingredients.AddRange(recovered);
                        else result.Warnings.Add("구성성분 누락 확인 필요: CAS " + c);
                    }
                    // Keep the original fields and existing ingredient rows unchanged.
                }
            }
            else result.Warnings.Add("3항 범위 자동 식별 실패: 구성성분 누락 여부 수동 확인 필요");
            return result;
        }

        private static bool LooksLikeBrokenKorean(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return false;
            // The pattern in SR1037 consists of dense mixed Hangul, CJK ideographs (including Extension A),
            // and symbols within what should be ordinary Korean prose.
            int hangul = 0, cjk = 0, extA = 0, replacement = 0;
            foreach (char ch in text)
            {
                if (ch >= '\uAC00' && ch <= '\uD7A3') hangul++;
                else if (ch >= '\u4E00' && ch <= '\u9FFF') cjk++;
                else if ((ch >= '\u3400' && ch <= '\u4DBF') || (ch >= '\u2E80' && ch <= '\u2FDF')) { cjk++; extA++; }
                else if (ch == '\uFFFD') replacement++;
            }
            return replacement >= 5 || extA >= 10 ||
                (hangul >= 30 && cjk >= 30 && cjk > hangul / 3);
        }

        internal async Task<string> RequestVerbatimAsync(string pdfPath, string prompt, string? fullText, CancellationToken ct)
        {
            var content = new List<object> { new { type = "input_text", text = prompt } };
            if (fullText != null)
                content.Add(new { type = "input_text", text = fullText });
            else
            {
                if (new FileInfo(pdfPath).Length > 45L * 1024 * 1024)
                    throw new InvalidOperationException("PDF 크기가 45MB를 초과합니다.");
                var bytes = await File.ReadAllBytesAsync(pdfPath, ct);
                content.Add(new { type = "input_file", filename = Path.GetFileName(pdfPath),
                    file_data = "data:application/pdf;base64," + Convert.ToBase64String(bytes) });
            }
            return await SendAsync(new object[] { new { role = "user", content } }, ct);
        }

        private Dictionary<string, object> BuildPayload(object input, bool includeTemperature)
        {
            var payload = new Dictionary<string, object>
            {
                ["model"] = _model,
                ["input"] = input,
                ["text"] = new { format = new { type = "json_object" } }
            };
            if (includeTemperature && !NoTemperatureModels.ContainsKey(_model))
                payload["temperature"] = 0;
            return payload;
        }

        private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(150);
        private const int MaxRetries = 2;

        private static bool IsTransientStatus(int statusCode) =>
            statusCode is 429 or 500 or 502 or 503 or 504;

        private async Task<(bool Ok, int StatusCode, string Body)> PostResponsesAsync(object payload, CancellationToken ct)
        {
            using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attemptCts.CancelAfter(AttemptTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/responses");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _apiKey);
            request.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            var responseTask = Client.SendAsync(request, attemptCts.Token);
            if (_progress != null)
            {
                using var noticeCts = CancellationTokenSource.CreateLinkedTokenSource(attemptCts.Token);
                var notice = Task.Delay(TimeSpan.FromSeconds(10), noticeCts.Token);
                if (await Task.WhenAny(responseTask, notice) == notice && notice.IsCompletedSuccessfully && !responseTask.IsCompleted)
                    _progress("AI 원추출 응답을 기다리는 중입니다.");
                noticeCts.Cancel();
            }
            using var response = await responseTask;
            string responseBody = await response.Content.ReadAsStringAsync(attemptCts.Token);
            return (response.IsSuccessStatusCode, (int)response.StatusCode, responseBody);
        }

        private async Task<string> SendAsync(object input, CancellationToken ct)
        {
            string responseBody = "";
            int statusCode = 0;
            bool ok = false;

            ct.ThrowIfCancellationRequested();
            _progress?.Invoke("AI 원추출을 요청하고 응답을 기다리는 중입니다.");
            for (int attempt = 0; attempt <= MaxRetries; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                bool sentTemperature = !NoTemperatureModels.ContainsKey(_model);
                string retryReason;
                try
                {
                    (ok, statusCode, responseBody) = await PostResponsesAsync(BuildPayload(input, includeTemperature: sentTemperature), ct);
                    if (!ok && sentTemperature && statusCode == 400 && responseBody.Contains("temperature", StringComparison.OrdinalIgnoreCase))
                    {
                        NoTemperatureModels[_model] = 1;
                        _progress?.Invoke("모델에 맞는 요청 설정으로 AI 원추출을 다시 요청합니다.");
                        (ok, statusCode, responseBody) = await PostResponsesAsync(BuildPayload(input, includeTemperature: false), ct);
                    }
                    if (ok) break;
                    if (!IsTransientStatus(statusCode) || attempt == MaxRetries)
                        throw new InvalidOperationException($"AI API 오류 {statusCode}: {SafeError(responseBody).Replace(_apiKey, "[REDACTED]")}");
                    retryReason = statusCode == 429 ? "요청 한도 초과" : "AI 서비스 일시 오류";
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    if (attempt == MaxRetries)
                        throw new InvalidOperationException($"AI API 응답 시간 초과 ({(int)AttemptTimeout.TotalSeconds}초, {MaxRetries + 1}회 시도)");
                    retryReason = "응답 시간 초과";
                }
                catch (HttpRequestException ex)
                {
                    if (attempt == MaxRetries)
                        throw new InvalidOperationException($"AI API 네트워크 오류 ({MaxRetries + 1}회 시도): {ex.Message}");
                    retryReason = "네트워크 연결 오류";
                }
                int retry = attempt + 1;
                int waitSeconds = 3 * retry;
                _progress?.Invoke($"{retryReason}로 {waitSeconds}초 후 AI 원추출 {retry}차 재시도 예정입니다.");
                await Task.Delay(TimeSpan.FromSeconds(waitSeconds), ct);
                _progress?.Invoke($"AI 원추출 {retry}차 재시도 중입니다.");
            }

            using var envelope = JsonDocument.Parse(responseBody);
            var root = envelope.RootElement;
            if (root.TryGetProperty("status", out var status) && status.GetString() != "completed")
                throw new InvalidOperationException("AI 응답이 완료되지 않았습니다: " + status.ToString());
            var texts = new List<string>();
            if (root.TryGetProperty("output", out var output) && output.ValueKind == JsonValueKind.Array)
                foreach (var item in output.EnumerateArray())
                    if (item.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
                        foreach (var block in content.EnumerateArray())
                            if (block.TryGetProperty("type", out var type) && type.GetString() == "output_text"
                                && block.TryGetProperty("text", out var txt)) texts.Add(txt.GetString() ?? "");
            if (texts.Count == 0) throw new InvalidOperationException("AI 응답에 분석 JSON이 없습니다.");
            return string.Join("\n", texts);
        }

        private async Task<MsdsAnalysisResult> SendAndParseAsync(object input, string pdfPath, MsdsEngineMode engine, CancellationToken ct)
        {
            string json = await SendAsync(input, ct);
            using var parsed = JsonDocument.Parse(json);
            var result = new MsdsAnalysisResult { FilePath = pdfPath, Engine = engine };
            var data = parsed.RootElement;
            if (!data.TryGetProperty("fields", out var fields) || fields.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("AI 응답의 fields 구조가 올바르지 않습니다.");
            foreach (var key in FieldKeys)
            {
                if (!fields.TryGetProperty(key, out var field)) continue;
                string? value = field.ValueKind == JsonValueKind.Object ? ReadString(field, "value") : field.ToString();
                if (string.IsNullOrWhiteSpace(value)) continue;
                if (key == "msds_molecular_formula" && (ReadString(field, "source_text") ?? "").Contains("분자량") && !(ReadString(field, "source_text") ?? "").Contains("분자식")) continue;
                result.Fields.Add(new MsdsExtractedField {
                    FieldKey = key, Value = value, Status = MsdsFieldStatus.NeedsReview,
                    SourcePage = ReadInt(field, "source_page"), SourceText = ReadString(field, "source_text")
                });
            }
            if (data.TryGetProperty("ingredients", out var ingredients) && ingredients.ValueKind == JsonValueKind.Array)
                foreach (var ing in ingredients.EnumerateArray())
                {
                    if (ing.ValueKind != JsonValueKind.Object) continue;
                    result.Ingredients.Add(new MsdsIngredient {
                        Name = ReadString(ing, "name"), CasNumber = ReadString(ing, "cas_number"),
                        ConcentrationRaw = ReadString(ing, "concentration_raw"),
                        Twa = ReadString(ing, "twa"),
                        Stel = ReadString(ing, "stel"),
                        OralLd50 = ReadString(ing, "oral_ld50"),
                        DermalLd50 = ReadString(ing, "dermal_ld50"),
                        InhalationLc50 = ReadString(ing, "inhalation_lc50"),

                        SourcePage = ReadInt(ing, "source_page"), SourceText = ReadString(ing, "source_text")
                    });
                }
            if (data.TryGetProperty("warnings", out var warnings) && warnings.ValueKind == JsonValueKind.Array)
                foreach (var w in warnings.EnumerateArray()) if (w.ValueKind == JsonValueKind.String) result.Warnings.Add(w.GetString() ?? "");
            return result;
        }

        private static string? ReadString(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind != JsonValueKind.Null
                ? v.ToString() : null;
        private static int? ReadInt(JsonElement obj, string name) =>
            obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int n) ? n : null;
        private static string SafeError(string body) => body.Length <= 700 ? body : body.Substring(0, 700);
    }
}
