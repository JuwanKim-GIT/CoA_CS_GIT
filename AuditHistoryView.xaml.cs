using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Diagnostics;
using System.IO.Compression;
using System.Xml.Linq;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Microsoft.Data.Sqlite;
using UserControl = System.Windows.Controls.UserControl;
using MessageBox = System.Windows.MessageBox;

namespace QCS
{
    public partial class AuditHistoryView : UserControl
    {
        private sealed record Revision(long Number, string Label, DateTime? Date = null, string CancelledOn = "", string CancelledBy = "", string CancelReason = "")
        {
            internal bool IsCancelled => CancelledOn.Length > 0;
        }
        private sealed record AuditItem(string GracoCode, string When, string User, string Action, string Product, long Rev, string Content, string MsdsId, string MsdsRevision, string Operation);
        private sealed record DetailGroup(string RecordId, string Title);
        private static readonly DetailGroup BasicDetailGroup = new("", "");
        private sealed record ChangeItem(string Label, string Value, string Field, DetailGroup Group);
        private sealed record AuditField(string Table, string RecordId, string Field, string? Value);
        private readonly List<AuditItem> _all = new();
        private List<AuditItem> _filtered = new();
        private readonly QhsGridPager _pager;
        private bool _loading;

        private readonly string _materialType;
        private readonly bool _readOnly;
        private long RevRangeMin => _materialType == "RM" ? 2000 : 1000;
        private long RevRangeMax => _materialType == "RM" ? 2999 : 1999;
        private string MaterialLabel => _materialType == "RM" ? "원료" : "제품";
        private string ProgramTitle => _readOnly ? $"{MaterialLabel} 대장 개정 조회" : $"{MaterialLabel} 대장 개정 관리";

        public AuditHistoryView() : this("FG", false) { }

        public AuditHistoryView(bool readOnly) : this("FG", readOnly) { }

        public AuditHistoryView(string materialType, bool readOnly = false)
        {
            _materialType = string.Equals(materialType, "RM", StringComparison.OrdinalIgnoreCase) ? "RM" : "FG";
            _readOnly = readOnly;
            InitializeComponent();
            ScreenTitle.Text = ProgramTitle;
            if (_readOnly)
            {
                LedgerPanelTitle.Text = $"{MaterialLabel} 대장 및 개정이력 출력";
                RevisionManageButton.Visibility = System.Windows.Visibility.Collapsed;
            }
            Loaded += (_, _) => { if (RevisionCombo.Items.Count == 0) LoadRevisions(); };
            _pager = new QhsGridPager(ApplyHistoryPage);
            PagerHost.Content = _pager.Bar;
        }

        private static string ColumnName(HashSet<string> columns, params string[] candidates) =>
            candidates.FirstOrDefault(columns.Contains) ?? string.Empty;

        private static HashSet<string> Columns(SqliteConnection db, string table)
        {
            var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = db.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info(\"{table}\")";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) result.Add(reader.GetString(1));
            return result;
        }

        private static string SqlText(SqliteDataReader reader, int index) => reader.IsDBNull(index) ? "" : Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? "";

        private void LoadRevisions()
        {
            try
            {
                _loading = true;
                long pending;
                using (var common = new SqliteConnection(DatabaseManager.GetConnectionString("common")))
                {
                    common.Open();
                    using var cmd = common.CreateCommand();
                    cmd.CommandText = "SELECT zx_code_cmmt FROM zx_code_mstr WHERE zx_code_fldname=$field AND UPPER(TRIM(COALESCE(zx_code_value,'')))=$type";
                    cmd.Parameters.AddWithValue("$field", "MSDS_REV_NEXT_NUMBER");
                    cmd.Parameters.AddWithValue("$type", _materialType);
                    var numbers = new List<long>();
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read()) if (!reader.IsDBNull(0) && long.TryParse(reader.GetValue(0)?.ToString()?.Trim(), out var parsed)) numbers.Add(parsed);
                    if (numbers.Count != 1 || numbers[0] <= 0) throw new InvalidOperationException($"현재 진행중인 {MaterialLabel} 대장 REV 설정(MSDS_REV_NEXT_NUMBER/{_materialType})이 유효하지 않습니다.");
                    pending = numbers[0];
                }
                var revisions = new List<Revision> { new(pending, $"{pending:D4} (진행중)") };
                using (var db = new SqliteConnection(DatabaseManager.GetConnectionString("msds")))
                {
                    db.Open();
                    var cols = Columns(db, "rev_mstr");
                    var noCol = ColumnName(cols, "rev_no", "rev_mstr_no", "rev_number", "rev_mstr_rev_no", "rev_mstr_number");
                    var dateCol = ColumnName(cols, "rev_date", "rev_mstr_date", "rev_revision_date", "rev_mstr_revision_date", "rev_confirmed_at", "rev_mstr_created_at", "rev_created_at", "rev_reg_date", "rev_mstr_reg_date", "rev_datetime", "rev_mstr_datetime");
                    if (string.IsNullOrEmpty(dateCol)) dateCol = cols.FirstOrDefault(c => c.Contains("date", StringComparison.OrdinalIgnoreCase) || c.Contains("일자", StringComparison.OrdinalIgnoreCase)) ?? "";
                    if (string.IsNullOrEmpty(noCol) || string.IsNullOrEmpty(dateCol))
                        throw new InvalidOperationException("rev_mstr의 개정번호/개정일자 컬럼명을 확인할 수 없습니다. 실제 스키마 확인이 필요합니다.");
                    var cancellations = ReadCancellations(db);
                    using var cmd = db.CreateCommand();
                    cmd.CommandText = $"SELECT \"{noCol}\", \"{dateCol}\" FROM rev_mstr WHERE \"{noCol}\" IS NOT NULL AND CAST(\"{noCol}\" AS INTEGER) BETWEEN $minRev AND $maxRev ORDER BY CAST(\"{noCol}\" AS INTEGER) DESC";
                    cmd.Parameters.AddWithValue("$minRev", RevRangeMin);
                    cmd.Parameters.AddWithValue("$maxRev", RevRangeMax);
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        if (!long.TryParse(SqlText(reader, 0), out long number) || number == pending) continue;
                        string date = SqlText(reader, 1);
                        if (DateTime.TryParse(date, out var parsed)) date = parsed.ToString("yyyy-MM-dd");
                        var cancelled = cancellations.GetValueOrDefault(number);
                        string state = cancelled.When == null ? "확정" : "취소";
                        revisions.Add(new Revision(number, $"{number:D4} ({state} · {date})",
                            DateTime.TryParse(date, out var confirmed) ? confirmed : null,
                            cancelled.When ?? "", cancelled.User ?? "", cancelled.Reason ?? ""));
                    }
                }
                RevisionCombo.ItemsSource = revisions;
                var ordered = revisions.OrderBy(r => r.Number).ToList();
                FromRevCombo.ItemsSource = ordered;
                ToRevCombo.ItemsSource = ordered;
                if (ordered.Count > 0) { FromRevCombo.SelectedIndex = 0; ToRevCombo.SelectedIndex = ordered.Count - 1; }
                RevisionCombo.SelectedIndex = 0;
            }
            catch (Exception ex) { ShowError("대장 REV 목록 조회 실패", ex); }
            finally { _loading = false; }
            LoadHistory();
        }

        private void RevisionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (LedgerExportButton != null && RevisionManageButton != null)
            {
                var revision = RevisionCombo.SelectedItem as Revision;
                LedgerExportButton.IsEnabled = revision != null;
                RevisionManageButton.IsEnabled = revision != null && !revision.IsCancelled &&
                    (revision.Date == null || CanCancelRevision(revision));
            }
            if (!_loading) LoadHistory();
        }

        private void RefreshClick(object sender, RoutedEventArgs e) => LoadRevisions();

        private bool CanCancelRevision(Revision revision) =>
            !revision.IsCancelled && revision.Date.HasValue &&
            (RevisionCombo.ItemsSource as IEnumerable<Revision>)?
                .Where(item => item.Date.HasValue).Max(item => (long?)item.Number) == revision.Number;

        private void RevisionManageClick(object sender, RoutedEventArgs e)
        {
            if (_readOnly) return;

            if (RevisionCombo.SelectedItem is not Revision revision || revision.IsCancelled) return;
            if (revision.Date == null) ConfirmLedger(revision);
            else if (CanCancelRevision(revision)) CancelLedgerClick(sender, e);
        }

        private bool CanUseLocalLedgerPaths =>
            (Window.GetWindow(this) as MainWindow)?.GetCurrentUser()?.UserLevel == QcsAuthorizationService.LevelAdmin;

        private void OpenSavedLedger(Revision revision, DateTime date, string material)
        {
            var output = QcsExportPaths.Output("MSDS_INVENTORY");
            string name = $"MSDS_Inventory_{material}_REV{revision.Number:D4}_{date:yyyyMMdd}.xlsx";
            string? path = output.Network == null ? null : Path.Combine(output.Network, name);
            bool local = false;
            if ((path == null || !File.Exists(path)) &&
                (Window.GetWindow(this) as MainWindow)?.GetCurrentUser()?.UserLevel == QcsAuthorizationService.LevelAdmin)
            {
                path = Path.Combine(output.Local, name);
                local = true;
            }
            if (path == null || !File.Exists(path))
            {
                SetStatus($"서버 미보관: {name}");
                MessageBox.Show($"확정된 대장 원본 파일을 찾을 수 없습니다.\n파일명: {name}", "대장 출력", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            if (revision.IsCancelled)
                MessageBox.Show($"REV {revision.Number:D4} 취소본을 엽니다.", "대장 출력", MessageBoxButton.OK, MessageBoxImage.Information);
            // 확정 대장 원본 변조를 막기 위해 임시 폴더에 읽기 전용 사본을 만들어 연다.
            string viewDir = Path.Combine(Path.GetTempPath(), "QCS_LedgerView_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(viewDir);
            string viewCopy = Path.Combine(viewDir, name);
            File.Copy(path, viewCopy, true);
            try { File.SetAttributes(viewCopy, File.GetAttributes(viewCopy) | FileAttributes.ReadOnly); } catch { }
            Process.Start(new ProcessStartInfo(viewCopy) { UseShellExecute = true });
            SetStatus($"{(revision.IsCancelled ? "취소본 · " : "")}{(local ? "로컬 저장본" : "확정 대장")} (읽기 전용 사본 열기): {name}");
        }

        private static Dictionary<long, (string When, string User, string Reason)> ReadCancellations(SqliteConnection db)
        {
            var result = new Dictionary<long, (string, string, string)>();
            if (Columns(db, "revh_hist").Count == 0) return result;
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT revh_no, revh_cancelled_at, revh_cancelled_by, revh_cancel_reason FROM revh_hist";
            using var reader = cmd.ExecuteReader();
            while (reader.Read()) result[reader.GetInt64(0)] = (SqlText(reader, 1), SqlText(reader, 2), SqlText(reader, 3));
            return result;
        }

        private void CancelLedgerClick(object sender, RoutedEventArgs e)
        {
            if (_readOnly) return;

            if (RevisionCombo.SelectedItem is not Revision revision || revision.Date == null || revision.IsCancelled) return;
            var panel = new StackPanel { Margin = new Thickness(14) };
            panel.Children.Add(new TextBlock { Text = $"REV {revision.Number:D4} · {revision.Date:yyyy-MM-dd}\n취소 사유를 입력해 주세요." });
            var reason = new System.Windows.Controls.TextBox { Margin = new Thickness(0, 8, 0, 8), Height = 66, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true };
            panel.Children.Add(reason);
            var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
            var accept = new System.Windows.Controls.Button { Content = "개정 확정 취소", IsEnabled = false, Padding = new Thickness(10, 5, 10, 5) };
            var close = new System.Windows.Controls.Button { Content = "닫기", IsCancel = true, Margin = new Thickness(6, 0, 0, 0), Padding = new Thickness(10, 5, 10, 5) };
            buttons.Children.Add(accept);
            buttons.Children.Add(close);
            panel.Children.Add(buttons);
            var dialog = new Window { Owner = Window.GetWindow(this), Title = "개정 확정 취소", Width = 430,
                SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize, Content = panel };
            reason.TextChanged += (_, _) => accept.IsEnabled = !string.IsNullOrWhiteSpace(reason.Text);
            accept.Click += (_, _) => dialog.DialogResult = true;
            if (dialog.ShowDialog() != true) return;

            try
            {
                using var db = new SqliteConnection(DatabaseManager.GetConnectionString("msds"));
                db.Open();
                using var tx = db.BeginTransaction();
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"CREATE TABLE IF NOT EXISTS revh_hist (
                    revh_no INTEGER PRIMARY KEY, revh_cancelled_at TEXT NOT NULL,
                    revh_cancelled_by TEXT NOT NULL, revh_cancel_reason TEXT NOT NULL)";
                cmd.ExecuteNonQuery();
                cmd.CommandText = @"INSERT INTO revh_hist (revh_no, revh_cancelled_at, revh_cancelled_by, revh_cancel_reason)
                    SELECT $rev, $date, $user, $reason WHERE $rev = (SELECT MAX(rev_no) FROM rev_mstr WHERE rev_no BETWEEN $minRev AND $maxRev)
                    AND NOT EXISTS (SELECT 1 FROM revh_hist WHERE revh_no = $rev)";
                cmd.Parameters.AddWithValue("$rev", revision.Number);
                cmd.Parameters.AddWithValue("$minRev", RevRangeMin);
                cmd.Parameters.AddWithValue("$maxRev", RevRangeMax);
                cmd.Parameters.AddWithValue("$date", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$user", (Window.GetWindow(this) as MainWindow)?.GetCurrentUser()?.WindowsId ?? Environment.UserName);
                cmd.Parameters.AddWithValue("$reason", reason.Text.Trim());
                if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("현재 취소 가능한 최신 확정 REV를 다시 확인해 주세요.");
                QcsAuditLog.RecordChange(this, tx, ProgramTitle, "REV_CANCEL", revision.Number.ToString("D4"), 1,
                    new { changes = new[] { new { field = "상태", old = "확정", @new = "확정취소" } }, reason = reason.Text.Trim() });
                tx.Commit();
                LoadRevisions();
                SetStatus($"REV {revision.Number:D4} 확정 취소 완료");
            }
            catch (Exception ex) { ShowError("개정 확정 취소 실패", ex); }
        }

        private void SearchClick(object sender, RoutedEventArgs e) => ApplyFilter();
        private void SearchKeyDown(object sender, System.Windows.Input.KeyEventArgs e) { if (e.Key == Key.Enter) { ApplyFilter(); e.Handled = true; } }

        private void LoadHistory()
        {
            if (_loading || RevisionCombo.SelectedItem is not Revision selected) return;
            try
            {
                _all.Clear();
                using var db = new SqliteConnection(DatabaseManager.GetConnectionString("msds"));
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT h.audit_log_graco_code, h.audit_log_datetime, h.audit_log_user_id,
                        h.audit_log_action, h.audit_log_product_name, h.audit_log_rev_no, h.audit_log_content, h.audit_log_msds_id,
                        COALESCE(NULLIF(m.msds_revision_no_mod, ''), NULLIF(m.msds_revision_no_ai, ''), '')
                    FROM audit_log_hist h
                    LEFT JOIN msds_mstr m ON CAST(m.msds_msds_id AS TEXT) = CAST(h.audit_log_msds_id AS TEXT)
                    WHERE h.audit_log_rev_no BETWEEN $from AND $rev
                      AND UPPER(COALESCE(m.msds_material_type, $type)) = $type
                    ORDER BY h.audit_log_graco_code COLLATE NOCASE, h.audit_log_datetime DESC, h.audit_log_user_id COLLATE NOCASE";
                long previous = FindComparisonRevision(selected.Number)?.Number ?? 0;
                long from = ReadCancellations(db).Keys
                    .Where(number => number > previous && number < selected.Number)
                    .DefaultIfEmpty(selected.Number).Min();
                cmd.Parameters.AddWithValue("$from", from);
                cmd.Parameters.AddWithValue("$rev", selected.Number);
                cmd.Parameters.AddWithValue("$type", _materialType);
                using var reader = cmd.ExecuteReader();
                while (reader.Read())
                {
                    string content = SqlText(reader, 6);
                    string msdsId = SqlText(reader, 7);
                    var (type, fields) = ReadAuditFields(content);
                    string operation = type switch
                    {
                        "NEW" => "신규",
                        "REV" => "개정",
                        "EDIT" => "일반 수정",
                        _ => SqlText(reader, 3) == "UPDATE" ? "일반 수정" : "미분류"
                    };
                    string msdsRevision = FinalAuditValue(fields.Where(field => field.Table == "msds_mstr" &&
                        field.RecordId == msdsId), "msds_revision_no");
                    if (string.IsNullOrWhiteSpace(msdsRevision)) msdsRevision = SqlText(reader, 8);
                    _all.Add(new AuditItem(SqlText(reader, 0), SqlText(reader, 1), SqlText(reader, 2),
                        SqlText(reader, 3), SqlText(reader, 4), reader.GetInt64(5), content, msdsId, msdsRevision, operation));
                }
                ApplyFilter();
            }
            catch (Exception ex) { ShowError("Audit 이력 조회 실패", ex); }
        }

        private void ApplyFilter()
        {
            string term = SearchBox.Text.Trim();
            _filtered = _all.Where(x => term.Length == 0 ||
                new[] { x.GracoCode, x.When, x.User, x.Action, x.Product, x.Content, x.Rev.ToString(), x.MsdsRevision, x.Operation }
                    .Any(s => s.Contains(term, StringComparison.OrdinalIgnoreCase))).ToList();
            ApplyHistoryPage(1);
        }

        private void ApplyHistoryPage(int page)
        {
            _pager.Update(page, _filtered.Count);
            var pageItems = _filtered.Skip((_pager.CurrentPage - 1) * _pager.PageSize).Take(_pager.PageSize).ToList();
            HistoryGrid.ItemsSource = pageItems;
            CountText.Text = $"조회 결과: {_filtered.Count:N0}건";
            HistoryGrid.SelectedIndex = pageItems.Count > 0 ? 0 : -1;
            if (pageItems.Count == 0) ClearDetail();
        }

        private static string JsonValue(JsonElement element)
        {
            if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) return "";
            return element.ValueKind == JsonValueKind.String ? element.GetString() ?? "" : element.ToString();
        }
        private static string Property(JsonElement element, string name) => element.TryGetProperty(name, out var value) ? JsonValue(value) : "";
        private static (string Type, List<AuditField> Fields) ReadAuditFields(string content)
        {
            var fields = new List<AuditField>();
            try
            {
                using var document = JsonDocument.Parse(content);
                var root = document.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return ("", fields);
                if (root.TryGetProperty("changes", out var changes) && changes.ValueKind == JsonValueKind.Array)
                {
                    foreach (var entry in changes.EnumerateArray())
                    {
                        if (entry.ValueKind != JsonValueKind.Object) continue;
                        fields.Add(new AuditField(Property(entry, "table"), Property(entry, "record_id"),
                            Property(entry, "field"),
                            entry.TryGetProperty("new", out var value) && value.ValueKind != JsonValueKind.Null
                                ? JsonValue(value) : null));
                    }
                }
                return (Property(root, "registration_type"), fields);
            }
            catch (JsonException) { return ("", fields); }
        }

        private static string AuditFieldName(string field) =>
            field.EndsWith("_ai", StringComparison.Ordinal) ? field[..^3] :
            field.EndsWith("_mod", StringComparison.Ordinal) ? field[..^4] : field;

        private static string FinalAuditValue(IEnumerable<AuditField> fields, string name)
        {
            var matches = fields.Where(field => AuditFieldName(field.Field) == name).ToArray();
            return matches.FirstOrDefault(field => field.Field == name + "_mod" && field.Value != null)?.Value
                ?? matches.FirstOrDefault(field => field.Field == name || field.Field == name + "_ai")?.Value
                ?? matches.FirstOrDefault()?.Value ?? "";
        }

        internal static string AuditItemLabel(string field) => field switch
        {
            "msds_product_name" => "제품명",
            "msds_supplier_name" => "공급업체",
            "msds_supplier_phone" => "연락처",
            "msds_supplier_address" => "주소",
            "msds_revision_no" => "개정번호",
            "msds_revision_date" => "개정일자",
            "msds_material_type" => "품목구분",
            "msds_graco_code" => "Graco Code",
            "msds_file_path" => "파일 경로",
            "msds_is_latest" => "최신 여부",
            "msds_registered_at" => "등록일시",
            "msds_updated_at" => "수정일시",
            "msds_is_deleted" => "삭제 여부",
            "msds_moel_submission_no" => "제출번호",
            "msds_h_codes" => "유해·위험 문구 코드",
            "msds_corrosive_flag" => "피부 부식성/자극성",
            "msds_toxicity" => "독성",
            "msds_ppe" => "보호구",
            "msds_lel" => "폭발 하한",
            "msds_uel" => "폭발 상한",
            "msds_flash_point" => "인화점",
            "msds_autoignition_temp" => "자연발화 온도",
            "msds_vapor_pressure" => "증기압",
            "msds_un_number" => "UN 번호",
            "msds_molecular_formula" => "분자식",
            "msds_physical_state" => "물리적 상태",
            "msds_hazardous_goods_class" => "위험물 분류",
            "msds_reactivity" => "반응성",
            "msds_comp_name" => "성분명",
            "msds_comp_cas_no" => "CAS No.",
            "msds_comp_content_raw" => "함량",
            "msds_comp_content_min" => "최소 함량",
            "msds_comp_content_max" => "최대 함량",
            "msds_comp_content_calculated" => "계산 함량",
            "msds_comp_twa" => "TWA",
            "msds_comp_stel" => "STEL",
            "msds_comp_oral_ld50" => "경구 LD50",
            "msds_comp_dermal_ld50" => "경피 LD50",
            "msds_comp_inhalation_lc50" => "흡입 LC50",
            _ => field
        };

        private void HistorySelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (HistoryGrid.SelectedItem is not AuditItem item) { ClearDetail(); return; }
            DetailGraco.Text = item.GracoCode;
            DetailRev.Text = item.Rev.ToString("D4");
            DetailDate.Text = item.When;
            DetailUser.Text = item.User;
            DetailAction.Text = item.Operation;
            DetailProduct.Text = item.Product;
            var (_, fields) = ReadAuditFields(item.Content);
            var changes = new List<ChangeItem>();
            foreach (var record in fields.Where(field => field.Field.Length > 0 &&
                (field.Table != "msds_mstr" || field.RecordId == item.MsdsId))
                .GroupBy(field => (field.Table, field.RecordId)))
            {
                var group = BasicDetailGroup;
                if (record.Key.Table == "msds_comp_dtl")
                {
                    string name = FinalAuditValue(record, "msds_comp_name").Trim();
                    string cas = FinalAuditValue(record, "msds_comp_cas_no").Trim();
                    if (name.Length == 0)
                        name = cas.Length == 0 && record.Key.RecordId.Length > 0
                            ? $"구성성분 (ID {record.Key.RecordId})" : "구성성분";
                    string title = cas.Length > 0 ? $"{name} ({cas})" : name;
                    group = new DetailGroup(record.Key.RecordId, title);
                }
                foreach (string field in record.Select(entry => AuditFieldName(entry.Field)).Distinct())
                {
                    if (field is "msds_file_name" or "msds_file_hash" or
                        "msds_comp_parent_msds_id" or "msds_comp_name" or
                        "msds_comp_cas_no" or "msds_comp_sort_order") continue;

                    string label = AuditItemLabel(field);
                    if (record.Key.Table == "msds_mstr" && label != field)
                        label = $"{label}({field})";
                    changes.Add(new ChangeItem(label, FinalAuditValue(record, field), field, group));
                }
            }
            if (fields.Count == 0 && !string.IsNullOrWhiteSpace(item.Content))
                changes.Add(new ChangeItem("원본 이력", item.Content, "", BasicDetailGroup));

            var view = new ListCollectionView(changes.OrderBy(change => change.Group != BasicDetailGroup).ToList());
            view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ChangeItem.Group)));
            ChangesGrid.ItemsSource = view;
        }
        private void ClearDetail()
        {
            DetailGraco.Text = DetailRev.Text = DetailDate.Text = DetailUser.Text = DetailAction.Text = DetailProduct.Text = "";
            ChangesGrid.ItemsSource = null;
        }
        private void OpenOriginalClick(object sender, RoutedEventArgs e)
        {
            if (HistoryGrid.SelectedItem is not AuditItem item) { SetStatus("MSDS 이력을 먼저 선택해 주세요."); return; }
            try
            {
                using var db = new SqliteConnection(DatabaseManager.GetConnectionString("msds"));
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = "SELECT msds_file_path FROM msds_mstr WHERE msds_msds_id=$id";
                cmd.Parameters.AddWithValue("$id", item.MsdsId);
                using var reader = cmd.ExecuteReader();
                var paths = new List<string>();
                while (reader.Read()) if (!reader.IsDBNull(0)) paths.Add(reader.GetString(0));
                if (paths.Count != 1) { SetStatus("해당 이력에 연결된 PDF를 단일 파일로 특정할 수 없습니다. MSDS 관리 화면에서 확인해 주세요."); return; }
                if (!File.Exists(paths[0])) { SetStatus("PDF 파일을 찾을 수 없습니다: " + paths[0]); return; }
                Process.Start(new ProcessStartInfo(paths[0]) { UseShellExecute = true });
                SetStatus("MSDS 원문을 열었습니다.");
            }
            catch (Exception ex) { ShowError("MSDS 원문 열기 실패", ex); }
        }

        private sealed record InventoryLine(string[] Cells, decimal? AnnualQuantity, bool First);

        private static List<(string MfgPart, decimal Qty)> ReadAnnualQuantities(string materialType)
        {
            string partType = string.Equals(materialType, "RM", StringComparison.OrdinalIgnoreCase) ? "RAW" : "FINI";
            using var connection = DatabaseManager.OpenConnection("reference");
            using var command = connection.CreateCommand();
            command.CommandText = @"SELECT TRIM(pt2_mfg_part), pt2_deci1 FROM pt2_mstr
                WHERE pt2_part_type = $partType AND TRIM(pt2_mfg_part) <> '' AND pt2_deci1 IS NOT NULL
                ORDER BY pt2_domain, pt2_part";
            command.Parameters.AddWithValue("$partType", partType);
            using var reader = command.ExecuteReader();
            var quantities = new List<(string MfgPart, decimal Qty)>();
            while (reader.Read()) quantities.Add((reader.GetString(0), reader.GetDecimal(1)));
            return quantities;
        }

        private static decimal? SumMatchedAnnualQuantity(List<(string MfgPart, decimal Qty)> quantities, string gracoCode)
        {
            string key = gracoCode.Trim();
            if (key.Length == 0) return null;
            bool matched = false;
            decimal total = 0m;
            foreach (var (mfgPart, qty) in quantities)
            {
                if (mfgPart.IndexOf(key, StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    matched = true;
                    total += qty;
                }
            }
            return matched ? total : null;
        }

        private static string ReadField(SqliteDataReader reader, IReadOnlyDictionary<string, int> positions, string column)
        {
            if (!positions.TryGetValue(column, out int index) || reader.IsDBNull(index)) return "";
            return Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture) ?? "";
        }

        // Keep the ledger's CAS reference values consistent with MSDS 조회/관리:
        // first casref_id for each CAS/type, using casref_value.
        private static Dictionary<string, string[]> ReadInventoryCasReferences()
        {
            var values = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            var types = new[] { "인체", "사고", "제한", "중점", "잔류", "배출량" };
            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = DatabaseManager.GetDbPath("reference"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            };
            using var db = new SqliteConnection(builder.ToString());
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"SELECT casref_cas_no, casref_type, casref_value FROM casref_mstr
                WHERE casref_type IN ('인체','사고','제한','중점','잔류','배출량')
                ORDER BY casref_id";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string cas = reader.IsDBNull(0) ? "" : (reader.GetString(0) ?? "").Trim().Replace(" ", "");
                string type = reader.IsDBNull(1) ? "" : (reader.GetString(1) ?? "").Trim();
                if (cas.Length == 0) continue;
                int index = Array.IndexOf(types, type);
                if (index < 0) continue;
                if (!values.TryGetValue(cas, out var entries))
                {
                    entries = new string[6];
                    values.Add(cas, entries);
                }
                // Match the management view's first-row selection, even if its value is blank.
                if (entries[index] == null)
                    entries[index] = reader.IsDBNull(2) ? "" : reader.GetString(2);
            }
            return values;
        }

        private static List<InventoryLine> ReadInventory(string materialType, bool latestOnly, Dictionary<string, string[]>? preloadedCas = null)
        {
            var result = new List<InventoryLine>();
            var casReferences = preloadedCas ?? ReadInventoryCasReferences();
            var quantities = ReadAnnualQuantities(materialType);
            using var db = new SqliteConnection(DatabaseManager.GetConnectionString("msds"));
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"SELECT m.*,
                    COALESCE(m.msds_product_name_mod, m.msds_product_name_ai) AS msds_product_name,
                    COALESCE(m.msds_supplier_name_mod, m.msds_supplier_name_ai) AS msds_supplier_name,
                    COALESCE(m.msds_supplier_phone_mod, m.msds_supplier_phone_ai) AS msds_supplier_phone,
                    COALESCE(m.msds_supplier_address_mod, m.msds_supplier_address_ai) AS msds_supplier_address,
                    COALESCE(m.msds_revision_date_mod, m.msds_revision_date_ai) AS msds_revision_date,
                    COALESCE(m.msds_revision_no_mod, m.msds_revision_no_ai) AS msds_revision_no,
                    COALESCE(m.msds_h_codes_mod, m.msds_h_codes_ai) AS msds_h_codes,
                    COALESCE(m.msds_corrosive_flag_mod, m.msds_corrosive_flag_ai) AS msds_corrosive_flag,
                    COALESCE(m.msds_lel_mod, m.msds_lel_ai) AS msds_lel,
                    COALESCE(m.msds_uel_mod, m.msds_uel_ai) AS msds_uel,
                    COALESCE(m.msds_flash_point_mod, m.msds_flash_point_ai) AS msds_flash_point,
                    COALESCE(m.msds_autoignition_temp_mod, m.msds_autoignition_temp_ai) AS msds_autoignition_temp,
                    COALESCE(m.msds_vapor_pressure_mod, m.msds_vapor_pressure_ai) AS msds_vapor_pressure,
                    COALESCE(m.msds_reactivity_mod, m.msds_reactivity_ai) AS msds_reactivity,
                    COALESCE(m.msds_un_number_mod, m.msds_un_number_ai) AS msds_un_number,
                    COALESCE(m.msds_moel_submission_no_mod, m.msds_moel_submission_no_ai) AS msds_moel_submission_no,
                    COALESCE(m.msds_physical_state_mod, m.msds_physical_state_ai) AS msds_physical_state,
                    COALESCE(m.msds_hazardous_goods_class_mod, m.msds_hazardous_goods_class_ai) AS msds_hazardous_goods_class,
                    c.msds_comp_name,
                    c.msds_comp_cas_no,
                    COALESCE(c.msds_comp_content_raw_mod, c.msds_comp_content_raw_ai) AS msds_comp_content_raw,
                    COALESCE(c.msds_comp_content_max_mod, c.msds_comp_content_max_ai) AS msds_comp_content_max,
                    COALESCE(c.msds_comp_twa_mod, c.msds_comp_twa_ai) AS msds_comp_twa,
                    COALESCE(c.msds_comp_stel_mod, c.msds_comp_stel_ai) AS msds_comp_stel,
                    COALESCE(c.msds_comp_oral_ld50_mod, c.msds_comp_oral_ld50_ai) AS msds_comp_oral_ld50,
                    COALESCE(c.msds_comp_dermal_ld50_mod, c.msds_comp_dermal_ld50_ai) AS msds_comp_dermal_ld50,
                    COALESCE(c.msds_comp_inhalation_lc50_mod, c.msds_comp_inhalation_lc50_ai) AS msds_comp_inhalation_lc50,
                    COALESCE(m.msds_molecular_formula_mod, m.msds_molecular_formula_ai) AS msds_comp_molecular_formula
                FROM msds_mstr m LEFT JOIN msds_comp_dtl c ON c.msds_comp_parent_msds_id=m.msds_msds_id
                WHERE m.msds_material_type=$type AND COALESCE(m.msds_is_deleted,0)=0
                AND ($latest=0 OR UPPER(TRIM(CAST(m.msds_is_latest AS TEXT))) IN ('1','Y','YES'))
                ORDER BY m.msds_graco_code COLLATE NOCASE, m.msds_msds_id DESC,
                         c.msds_comp_sort_order, c.msds_comp_msds_id";
            cmd.Parameters.AddWithValue("$type", materialType);
            cmd.Parameters.AddWithValue("$latest", latestOnly ? 1 : 0);
            using var reader = cmd.ExecuteReader();
            var pos = Enumerable.Range(0, reader.FieldCount).ToDictionary(reader.GetName, i => i, StringComparer.OrdinalIgnoreCase);
            long lastId = -1;
            while (reader.Read())
            {
                string V(string key) => ReadField(reader, pos, key);
                bool first = long.TryParse(V("msds_msds_id"), out long id) && id != lastId;
                if (first) lastId = id;
                var cells = new string[39]; // Excel A:AM (1-based columns 1..39)
                cells[0] = V("msds_graco_code");
                if (first)
                {
                    cells[1] = V("msds_product_name"); cells[2] = V("msds_supplier_name");
                    cells[3] = V("msds_supplier_phone"); cells[4] = V("msds_supplier_address");
                    cells[5] = V("msds_revision_date"); cells[6] = V("msds_revision_no");
                    cells[7] = V("msds_h_codes"); cells[8] = V("msds_corrosive_flag");
                    cells[16] = V("msds_lel"); cells[17] = V("msds_uel");
                    cells[18] = V("msds_flash_point"); cells[19] = V("msds_autoignition_temp");
                    cells[20] = V("msds_vapor_pressure"); cells[21] = V("msds_reactivity");
                    cells[25] = V("msds_un_number"); cells[38] = V("msds_moel_submission_no");
                    cells[28] = V("msds_physical_state"); // AC
                    cells[29] = V("msds_hazardous_goods_class"); // AD
                }
                cells[9] = V("msds_comp_name"); cells[10] = V("msds_comp_cas_no");
                cells[11] = V("msds_comp_content_raw"); cells[12] = V("msds_comp_content_max");
                cells[13] = V("msds_comp_molecular_formula");
                cells[14] = V("msds_comp_twa"); cells[15] = V("msds_comp_stel");
                cells[22] = V("msds_comp_oral_ld50"); // W: 경구 LD50
                cells[23] = V("msds_comp_dermal_ld50"); // X: 경피 LD50
                cells[24] = V("msds_comp_inhalation_lc50"); // Y: 흡입 LC50
                string cas = V("msds_comp_cas_no").Trim().Replace(" ", "");
                if (casReferences.TryGetValue(cas, out var referenceValues))
                    for (int i = 0; i < 6; i++) cells[30 + i] = referenceValues[i] ?? ""; // AE:AJ
                decimal? quantity = first ? SumMatchedAnnualQuantity(quantities, cells[0]) : null;
                result.Add(new InventoryLine(cells, quantity, first));
            }
            return result;
        }

        private static (string Path, bool IsLocal) TemplatePath(string materialType, bool allowLocal) =>
            QcsExportPaths.Template("MSDS_INVENTORY", materialType == "RM"
                ? "원료 유해위험물질목록.xltm" : "제품 유해위험물질목록.xltm", allowLocal);

        private static bool OpenInventoryWorkbooks(List<InventoryLine>? rm, List<InventoryLine>? fg, long revision, DateTime? confirmedOn, Revision? basis, bool highlightChanges, bool allowLocal, out string? savedDirectory, out bool localOutput, Action? beforeSaveToOutput = null)
        {
            savedDirectory = null;
            localOutput = false;
            if (rm == null && fg == null) return false;
            bool localTemplate = false;
            var excelType = Type.GetTypeFromProgID("Excel.Application")
                ?? throw new InvalidOperationException("Microsoft Excel이 설치되어 있지 않습니다.");
            dynamic excel = Activator.CreateInstance(excelType)
                ?? throw new InvalidOperationException("Microsoft Excel을 실행할 수 없습니다.");
            dynamic? rmBook = null, fgBook = null;
            try
            {
                excel.Visible = false;
                excel.DisplayAlerts = false;
                excel.AutomationSecurity = 3;
                if (rm != null)
                {
                    var template = TemplatePath("RM", allowLocal);
                    localTemplate |= template.IsLocal;
                    rmBook = excel.Workbooks.Add(template.Path);
                    FillInventorySheet(rmBook, rm, revision, confirmedOn);
                    ApplyComparison(rmBook, rm, "RM", basis, highlightChanges, confirmedOn != null, allowLocal);
                }
                if (fg != null)
                {
                    var template = TemplatePath("FG", allowLocal);
                    localTemplate |= template.IsLocal;
                    fgBook = excel.Workbooks.Add(template.Path);
                    FillInventorySheet(fgBook, fg, revision, confirmedOn);
                    ApplyComparison(fgBook, fg, "FG", basis, highlightChanges, confirmedOn != null, allowLocal);
                }
                if (confirmedOn is DateTime date)
                {
                    var output = QcsExportPaths.Output("MSDS_INVENTORY");
                    string scratch = Path.Combine(Path.GetTempPath(), "QCS-" + Guid.NewGuid().ToString("N"));
                    Directory.CreateDirectory(scratch);
                    string rmTemp = Path.Combine(scratch, "RM.xlsx");
                    string fgTemp = Path.Combine(scratch, "FG.xlsx");
                    try
                    {
                        rmBook!.SaveAs(rmTemp, 51);
                        fgBook!.SaveAs(fgTemp, 51);
                        rmBook.Close(false);
                        fgBook.Close(false);
                        rmBook = fgBook = null;
                        if (DatabaseManager.ActiveDatabaseMode == 1 && string.IsNullOrWhiteSpace(output.Network))
                            throw new IOException("[MOD1] 서버 대장 저장 경로(MSDS_INVENTORY_N)가 공통코드에 설정되어 있지 않습니다.");
                        // DB 개정 확정을 먼저 완료한 뒤 Output 폴더에 최종 저장한다.
                        beforeSaveToOutput?.Invoke();
                        if (DatabaseManager.ActiveDatabaseMode == 1)
                        {
                            SaveInventoryPair(rmTemp, fgTemp, output.Network!, revision, date);
                            savedDirectory = output.Network;
                        }
                        else
                        {
                            SaveInventoryPair(rmTemp, fgTemp, output.Local, revision, date);
                            savedDirectory = output.Local;
                            localOutput = true;
                        }
                    }
                    finally
                    {
                        DeleteStagedFiles(scratch, rmTemp, fgTemp);
                    }
                    excel.Quit();
                    return localTemplate;
                }
                excel.DisplayAlerts = true;
                QhsExcelHelper.ShowMaximizedForeground((object)excel);
                dynamic firstBook = rmBook ?? fgBook!;
                firstBook.Activate();
                firstBook.Worksheets[1].Activate();
                return localTemplate;
            }
            catch
            {
                try { if (fgBook != null) fgBook.Close(false); } catch { }
                try { if (rmBook != null) rmBook.Close(false); } catch { }
                try { excel.Quit(); } catch { }
                throw;
            }
        }

        private static void ApplyComparison(dynamic book, List<InventoryLine> current, string type,
            Revision? basis, bool highlightChanges, bool confirm, bool allowLocal)
        {
            if (!confirm && !highlightChanges) return;
            var output = QcsExportPaths.Output("MSDS_INVENTORY");
            string? priorName = basis?.Date is DateTime date
                ? $"MSDS_Inventory_{type}_REV{basis.Number:D4}_{date:yyyyMMdd}.xlsx" : null;
            string? priorPath = priorName != null && output.Network != null ? Path.Combine(output.Network, priorName) : null;
            if (allowLocal && priorName != null && (priorPath == null || !File.Exists(priorPath)))
            {
                var local = Path.Combine(output.Local, priorName);
                if (File.Exists(local)) priorPath = local;
            }

            dynamic main = book.Worksheets[1];
            if (priorPath == null || !File.Exists(priorPath))
            {
                main.Cells[3, 8].Value2 = basis == null
                    ? "비교 기준 대장 없음" : $"비교 기준 REV {basis.Number:D4} 파일 없음";
                return;
            }

            using var input = File.Open(priorPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            using var reader = ExcelDataReader.ExcelReaderFactory.CreateOpenXmlReader(input);
            var old = new List<string[]>();
            int rowNumber = 0;
            while (reader.Read())
            {
                if (++rowNumber < 9) continue;
                var row = new string[39];
                for (int col = 0; col < Math.Min(reader.FieldCount, row.Length); col++)
                    row[col] = Convert.ToString(reader.GetValue(col), CultureInfo.InvariantCulture) ?? "";
                if (!string.IsNullOrWhiteSpace(row[0])) old.Add(row);
            }

            var previous = IndexRows(old);
            var now = IndexRows(current.Select(line =>
            {
                var cells = (string[])line.Cells.Clone();
                if (line.AnnualQuantity is decimal quantity)
                {
                    cells[26] = ((double)quantity).ToString("G15", CultureInfo.InvariantCulture);
                    cells[27] = ((double)quantity / 240).ToString("G15", CultureInfo.InvariantCulture);
                }
                return cells;
            }));
            var previousItems = old.GroupBy(row => row[0].Trim(), StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
            var itemColumns = new HashSet<int> { 1, 2, 3, 4, 5, 6, 7, 8, 16, 17, 18, 19, 20, 21, 25, 26, 27, 28, 29, 38 };
            var records = new List<string[]> { new[] { "Graco Code", "구분", "항목", "변경 전", "변경 후" } };
            var newlyAdded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var changedItems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var changedCells = new List<(int Row, int Column)>();
            foreach (var entry in now)
            {
                var (cells, index) = entry.Value;
                if (!previousItems.TryGetValue(cells[0].Trim(), out var previousItem))
                {
                    if (newlyAdded.Add(cells[0].Trim())) records.Add(new[] { cells[0], "신규", "품목", "", cells[1] ?? "" });
                    continue;
                }
                bool hasComponent = previous.Remove(entry.Key, out var oldRow);
                if (!hasComponent)
                {
                    records.Add(new[] { cells[0], "추가", "구성성분", "", cells[9] ?? "" });
                    changedItems.Add(cells[0].Trim());
                    if (highlightChanges)
                        for (int col = 9; col < cells.Length; col++)
                            if (!itemColumns.Contains(col) && !string.IsNullOrEmpty(cells[col]))
                                changedCells.Add((index + 9, col + 1));
                }
                for (int col = 1; col < cells.Length; col++)
                {
                    bool itemColumn = itemColumns.Contains(col);
                    if (itemColumn ? !current[index].First : !hasComponent) continue;
                    string before = (itemColumn ? previousItem[col] : oldRow.Cells[col]) ?? "";
                    string after = cells[col] ?? "";
                    if (before == after || (col is 26 or 27 && EquivalentNumber(before, after))) continue;
                    string column = col < 26 ? ((char)('A' + col)).ToString() : "A" + (char)('A' + col - 26);
                    records.Add(new[] { cells[0], "수정", column, before, after });
                    changedItems.Add(cells[0].Trim());
                    if (highlightChanges) changedCells.Add((index + 9, col + 1));
                }
            }
            var currentCodes = current.Select(line => line.Cells[0].Trim()).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var removed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in previous.Values)
            {
                var cells = entry.Cells;
                bool itemExists = currentCodes.Contains(cells[0].Trim());
                if (itemExists) changedItems.Add(cells[0].Trim());
                if (itemExists || removed.Add(cells[0]))
                    records.Add(new[] { cells[0], "제외", itemExists ? "구성성분" : "품목", cells[itemExists ? 9 : 1] ?? "", "" });
            }

            main.Cells[3, 8].Value2 = $"비교 기준 REV {basis!.Number:D4}";
            if (highlightChanges)
            {
                ApplyInventoryHighlights(main, current, newlyAdded, changedItems, changedCells);
            }
        }

        private static void ApplyInventoryHighlights(dynamic sheet, List<InventoryLine> lines,
            HashSet<string> newItems, HashSet<string> changedItems, List<(int Row, int Column)> changedCells)
        {
            const int lightGreen = 0xD9F0E2;
            const int lightYellow = 0xCCF2FF;
            const int darkRed = 0x0000C0;

            sheet.Range["AN8"].Value2 = "변경 구분";
            sheet.Range["AN8"].Font.Bold = true;
            if (lines.Count == 0) return;

            var statuses = new object?[lines.Count, 1];
            for (int first = 0; first < lines.Count;)
            {
                int end = first + 1;
                while (end < lines.Count && !lines[end].First) end++;
                string code = lines[first].Cells[0].Trim();
                bool isNew = newItems.Contains(code);
                if (isNew || changedItems.Contains(code))
                {
                    sheet.Range["A" + (first + 9), "AN" + (end + 8)].Interior.Color =
                        isNew ? lightGreen : lightYellow;
                    for (int row = first; row < end; row++)
                        statuses[row, 0] = isNew ? "신규" : "변경";
                }
                first = end;
            }
            foreach (var (row, column) in changedCells)
                sheet.Cells[row, column].MergeArea.Font.Color = darkRed;

            int last = lines.Count + 8;
            sheet.Range["AN9", "AN" + last].Value2 = statuses;
            if ((bool)sheet.AutoFilterMode) sheet.AutoFilterMode = false;
            sheet.Range["A8", "AN" + last].AutoFilter(1, Type.Missing, 1, Type.Missing, true);
        }

        private static bool EquivalentNumber(string before, string after) =>
            double.TryParse(before, NumberStyles.Float, CultureInfo.InvariantCulture, out double first) &&
            double.TryParse(after, NumberStyles.Float, CultureInfo.InvariantCulture, out double second) &&
            Math.Abs(first - second) <= Math.Max(Math.Abs(first), Math.Abs(second)) * 1e-13;

        private static Dictionary<(string Code, string Component, int Occurrence), (string[] Cells, int Index)>
            IndexRows(IEnumerable<string[]> rows)
        {
            var result = new Dictionary<(string, string, int), (string[], int)>();
            var counts = new Dictionary<(string, string), int>();
            int index = 0;
            foreach (var row in rows)
            {
                string code = row[0].Trim().ToUpperInvariant();
                string component = (row[10] ?? "").Trim().ToUpperInvariant();
                if (component.Length == 0) component = (row[9] ?? "").Trim().ToUpperInvariant();
                int occurrence = counts.GetValueOrDefault((code, component));
                counts[(code, component)] = occurrence + 1;
                result[(code, component, occurrence)] = (row, index++);
            }
            return result;
        }

        private static void SaveInventoryPair(string rmSource, string fgSource, string directory, long revision, DateTime date)
        {
            string suffix = $"REV{revision:D4}_{date:yyyyMMdd}.xlsx";
            string rmPath = Path.Combine(directory, $"MSDS_Inventory_RM_{suffix}");
            string fgPath = Path.Combine(directory, $"MSDS_Inventory_FG_{suffix}");
            bool overwrite = false;
            if (File.Exists(rmPath) || File.Exists(fgPath))
            {
                var confirm = System.Windows.MessageBox.Show(
                    $"REV {revision:D4} 대장 파일이 이미 존재합니다.\n기존 파일을 덮어쓰고 개정을 확정하시겠습니까?\n\n경로: {directory}",
                    "기존 파일 덮어쓰기 확인",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (confirm != MessageBoxResult.Yes)
                    throw new InvalidOperationException("기존 파일 덮어쓰기를 취소하여 개정 확정이 중단되었습니다.");
                overwrite = true;
            }

            string stage = Path.Combine(directory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stage);
            string rmTemp = Path.Combine(stage, "RM.xlsx");
            string fgTemp = Path.Combine(stage, "FG.xlsx");
            bool publishedRm = false;
            try
            {
                File.Copy(rmSource, rmTemp);
                File.Copy(fgSource, fgTemp);
                if (overwrite)
                {
                    if (File.Exists(rmPath)) try { File.SetAttributes(rmPath, File.GetAttributes(rmPath) & ~FileAttributes.ReadOnly); } catch { }
                    if (File.Exists(fgPath)) try { File.SetAttributes(fgPath, File.GetAttributes(fgPath) & ~FileAttributes.ReadOnly); } catch { }
                }
                File.Move(rmTemp, rmPath, overwrite);
                publishedRm = true;
                File.Move(fgTemp, fgPath, overwrite);
                // 확정 대장 원본 실수 덮어쓰기 방지를 위해 읽기 전용 속성 부여
                try { File.SetAttributes(rmPath, File.GetAttributes(rmPath) | FileAttributes.ReadOnly); } catch { }
                try { File.SetAttributes(fgPath, File.GetAttributes(fgPath) | FileAttributes.ReadOnly); } catch { }
            }
            catch (Exception original)
            {
                if (publishedRm && !overwrite)
                {
                    try { File.Delete(rmPath); }
                    catch (Exception cleanup) when (cleanup is IOException or UnauthorizedAccessException)
                    {
                        throw new InvalidOperationException($"일부 파일이 남았습니다: {rmPath}", new AggregateException(original, cleanup));
                    }
                }
                if (!overwrite && (File.Exists(rmPath) || File.Exists(fgPath)))
                    throw new InvalidOperationException($"REV {revision:D4} 파일이 이미 있습니다: {directory}", original);
                throw;
            }
            finally
            {
                DeleteStagedFiles(stage, rmTemp, fgTemp);
            }
        }

        private static void DeleteStagedFiles(string directory, string rm, string fg)
        {
            try
            {
                File.Delete(rm);
                File.Delete(fg);
                Directory.Delete(directory);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static void FillInventorySheet(dynamic book, List<InventoryLine> lines, long revision, DateTime? confirmedOn)
        {
            dynamic app = book.Application;
            bool prevScreenUpdating = true;
            bool prevEnableEvents = true;
            int prevCalc = -4105; // xlCalculationAutomatic
            try { prevScreenUpdating = (bool)app.ScreenUpdating; app.ScreenUpdating = false; } catch { }
            try { prevEnableEvents = (bool)app.EnableEvents; app.EnableEvents = false; } catch { }
            try { prevCalc = Convert.ToInt32(app.Calculation); app.Calculation = -4135; } catch { } // xlCalculationManual
            try
            {
            dynamic sheet = book.Worksheets[1];
            int last = Math.Max(9, Convert.ToInt32(sheet.UsedRange.Row) + Convert.ToInt32(sheet.UsedRange.Rows.Count) - 1);
            // Also accept older server templates that still contain example rows.
            sheet.Range["A9", "AM" + last].UnMerge();
            sheet.Range["A9", "AM" + last].Clear();
            sheet.Range["B3"].Value2 = "개정번호 : " + revision.ToString("D4");
            // The revision date is not finalized by a simple print; do not invent it.
            sheet.Range["B4"].Value2 = "개정일자 : " + (confirmedOn?.ToString("yyyy-MM-dd") ?? "(진행중)");
            if (lines.Count == 0) return;
            int count = lines.Count;
            var values = new object?[count, 39];
            var formulas = new object?[count, 1];
            for (int row = 0; row < count; row++)
            {
                for (int col = 0; col < 39; col++)
                {
                    string? value = lines[row].Cells[col];
                    // Excel's text prefix preserves leading zeroes and formula-like text.
                    if (!string.IsNullOrEmpty(value)) values[row, col] = "'" + value;
                }
                if (lines[row].AnnualQuantity is not decimal amount) continue;
                values[row, 26] = (double)amount;
                formulas[row, 0] = $"=AA{row + 9}/240";
            }
            dynamic range = sheet.Range["A9", "AM" + (8 + count)];
            range.Font.Name = "맑은 고딕";
            range.Font.Size = 10;
            range.Font.Color = 0x000000;
            range.Interior.Color = 0xFFFFFF;
            range.WrapText = true;
            range.ShrinkToFit = false;
            range.Borders.LineStyle = 1; // xlContinuous
            range.Value2 = values;
            dynamic formulaRange = sheet.Range["AB9", "AB" + (8 + count)];
            formulaRange.Formula = formulas;
            try
            {
                sheet.Range["AA9", "AB" + (8 + count)].NumberFormat = "0.##########";
            }
            catch (System.Runtime.InteropServices.COMException ex) when (ex.HResult == unchecked((int)0x800A03EC))
            {
                // The workbook can still display and calculate using the template format.
            }
            for (int start = 0; start < count;)
            {
                int end = start + 1;
                while (end < count && !lines[end].First) end++;
                if (end - start > 1)
                {
                    foreach (string column in new[] { "B","C","D","E","F","G","H","I","Q","R","S","T","U","V","Z","AA","AB","AC","AD","AM" })
                        sheet.Range[column + (start + 9), column + (end + 8)].Merge();
                }
                start = end;
            }
            // Excel constants: xlLeft = -4131, xlTop = -4160.
            // Apply to data rows only; preserve template header alignment.
            range.HorizontalAlignment = -4131;
            range.VerticalAlignment = -4160;
            range.RowHeight = sheet.StandardHeight;
            if ((bool)sheet.AutoFilterMode) sheet.AutoFilterMode = false;
            sheet.Range["A8", "AL" + (8 + count)].AutoFilter(1, Type.Missing, 1, Type.Missing, true);
            sheet.PageSetup.PrintArea = "$A$1:$AM$" + (8 + count);
            }
            finally
            {
                try { app.Calculation = prevCalc; } catch { }
                try { app.EnableEvents = prevEnableEvents; } catch { }
                try { app.ScreenUpdating = prevScreenUpdating; } catch { }
            }
        }

        private sealed record ExportChoice(string Material, bool LatestOnly, bool HighlightChanges);

        private ExportChoice? AskExportMode(Window? owner, Revision revision)
        {
            var dialog = new Window
            {
                Title = "대장 출력",
                Width = 520, Height = 400,
                MinWidth = 520, MinHeight = 400,
                ResizeMode = ResizeMode.NoResize,
                WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner,
                ShowInTaskbar = false,
                Background = System.Windows.Media.Brushes.White,
                FontFamily = new System.Windows.Media.FontFamily("Malgun Gothic"),
                FontSize = 13
            };
            if (owner != null) dialog.Owner = owner;

            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var header = new Border
            {
                Background = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#214B7E")!,
                Padding = new System.Windows.Thickness(20, 15, 20, 15)
            };
            header.Child = new TextBlock
            {
                Text = $"대장 출력  ·  REV {revision.Label}",
                Foreground = System.Windows.Media.Brushes.White,
                FontSize = 16,
                FontWeight = FontWeights.SemiBold
            };
            root.Children.Add(header);

            var body = new StackPanel { Margin = new Thickness(24, 20, 24, 12) };
            Grid.SetRow(body, 1);
            body.Children.Add(new TextBlock
            {
                Text = "출력할 대장을 선택해 주세요.",
                FontWeight = FontWeights.SemiBold,
                Foreground = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#1E3A5F")!,
                Margin = new Thickness(0, 0, 0, 13)
            });
            var choices = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
            var fg = new System.Windows.Controls.RadioButton { Content = "제품(FG)", GroupName = "LedgerExportMaterial",
                IsChecked = true, Margin = new Thickness(0, 0, 22, 0) };
            var rm = new System.Windows.Controls.RadioButton { Content = "원료(RM)", GroupName = "LedgerExportMaterial" };
            choices.Children.Add(fg);
            choices.Children.Add(rm);
            body.Children.Add(choices);
            var range = new System.Windows.Controls.ComboBox { Margin = new Thickness(0, 12, 0, 6) };
            range.Items.Add("최신 MSDS만");
            range.Items.Add("전체 MSDS(이전 개정판 포함)");
            range.SelectedIndex = 0;
            var changes = new System.Windows.Controls.CheckBox { Content = "바뀐 항목 강조표시" };
            if (revision.Date == null)
            {
                body.Children.Add(range);
                body.Children.Add(changes);
                range.SelectionChanged += (_, _) => changes.IsEnabled = range.SelectedIndex == 0;
            }
            root.Children.Add(body);

            var footer = new Border
            {
                BorderBrush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#DCE4EF")!,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new System.Windows.Thickness(20, 13, 20, 13)
            };
            Grid.SetRow(footer, 2);
            var buttons = new StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right
            };
            ExportChoice? selectedChoice = null;
            System.Windows.Controls.Button CreateButton(string label, bool primary, Action action)
            {
                var button = new System.Windows.Controls.Button
                {
                    Content = label, Width = 112, Height = 36,
                    Margin = new Thickness(6, 0, 0, 0),
                    Cursor = System.Windows.Input.Cursors.Hand
                };
                if (primary)
                {
                    // Use the same explicit QCS primary button style as the main screen.
                    if (TryFindResource("QcsPrimaryButton") is Style style) button.Style = style;
                }
                else
                {
                    button.Background = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#F1F5F9")!;
                    button.Foreground = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#1E3A5F")!;
                    button.BorderBrush = (System.Windows.Media.Brush)new System.Windows.Media.BrushConverter().ConvertFromString("#CBD5E1")!;
                }
                button.Click += (_, _) => action();
                buttons.Children.Add(button);
                return button;
            }
            CreateButton(revision.Date.HasValue ? "열기" : "출력", true, () =>
            {
                selectedChoice = new ExportChoice(rm.IsChecked == true ? "RM" : "FG", range.SelectedIndex == 0,
                    range.SelectedIndex == 0 && changes.IsChecked == true);
                dialog.DialogResult = true;
            });
            CreateButton("취소", false, () => dialog.DialogResult = false);
            footer.Child = buttons;
            root.Children.Add(footer);
            dialog.Content = root;
            return dialog.ShowDialog() == true ? selectedChoice : null;
        }

        private Revision? FindComparisonRevision(long revision) =>
            (RevisionCombo.ItemsSource as IEnumerable<Revision>)?
                .Where(item => item.Date.HasValue && !item.IsCancelled && item.Number < revision)
                .OrderByDescending(item => item.Number).FirstOrDefault();

        private static (HashSet<string> NewCodes, HashSet<string> ChangedCodes) ReadPendingChangeCodes(long revNo, string materialType)
        {
            var newCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var changedCodes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var conn = DatabaseManager.OpenConnection("msds");
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT TRIM(h.audit_log_graco_code), UPPER(TRIM(h.audit_log_action)), h.audit_log_content
                FROM audit_log_hist h
                LEFT JOIN msds_mstr m ON m.msds_msds_id = h.audit_log_msds_id
                WHERE h.audit_log_rev_no = $rev
                  AND (m.msds_material_type = $type OR m.msds_material_type IS NULL)";
            cmd.Parameters.AddWithValue("$rev", revNo);
            cmd.Parameters.AddWithValue("$type", materialType);
            using var r = cmd.ExecuteReader();
            while (r.Read())
            {
                string code = r.IsDBNull(0) ? "" : r.GetString(0);
                string action = r.IsDBNull(1) ? "" : r.GetString(1);
                string content = r.IsDBNull(2) ? "" : r.GetString(2);
                if (code.Length == 0) continue;
                if (action == "INSERT")
                {
                    string regType = "";
                    try
                    {
                        using var doc = JsonDocument.Parse(content);
                        if (doc.RootElement.ValueKind == JsonValueKind.Object)
                            regType = Property(doc.RootElement, "registration_type");
                    }
                    catch (JsonException) { }
                    if (regType.Equals("REV", StringComparison.OrdinalIgnoreCase)) changedCodes.Add(code);
                    else newCodes.Add(code);
                }
                else
                {
                    changedCodes.Add(code);
                }
            }
            changedCodes.ExceptWith(newCodes);
            return (newCodes, changedCodes);
        }

        private async void LedgerExportClick(object sender, RoutedEventArgs e)
        {
            if (RevisionCombo.SelectedItem is not Revision selected) return;
            try
            {
                string material = _materialType;
                if (selected.Date is DateTime date)
                {
                    OpenSavedLedger(selected, date, material);
                    return;
                }
                if (selected.Number != ReadPendingRevision())
                {
                    LoadRevisions();
                    SetStatus("진행 중인 REV가 변경되었습니다. 다시 선택해 주세요.");
                    return;
                }

                bool allowLocal = CanUseLocalLedgerPaths;
                LedgerExportButton.IsEnabled = false;
                SetStatus($"대장 출력 생성 중... ({material} REV {selected.Number:D4})");
                try
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var result = await System.Threading.Tasks.Task.Run(() =>
                    {
                        var lines = ReadInventory(material, latestOnly: true);
                        var (newCodes, changedCodes) = ReadPendingChangeCodes(selected.Number, material);
                        var (templatePath, localTemplate) = TemplatePath(material, allowLocal);
                        var tuples = lines.Select(l => (l.Cells, l.AnnualQuantity, l.First)).ToList();
                        QhsFastLedgerWriter.WriteAndOpen(templatePath, material, selected.Number, null, tuples, newCodes, changedCodes);
                        return (lines.Count, localTemplate);
                    });
                    SetStatus($"대장 출력 완료: {material} {result.Count:N0}행 ({sw.Elapsed.TotalSeconds:0.1}초).{(result.localTemplate ? " (로컬 템플릿 사용)" : "")}");
                }
                finally
                {
                    LedgerExportButton.IsEnabled = RevisionCombo.SelectedItem != null;
                }
            }
            catch (Exception ex) { ShowError("대장 출력 실패", ex); }
        }

        private async void ConfirmLedger(Revision selected)
        {
            string lockToken = "";
            try
            {
                if (selected.Number != ReadPendingRevision())
                {
                    LoadRevisions();
                    SetStatus("진행 중인 REV가 변경되었습니다. 다시 선택해 주세요.");
                    return;
                }
                string actorName = (Window.GetWindow(this) as MainWindow)?.GetCurrentUser()?.Name ?? Environment.UserName;
                while (!MsdsLedgerConfirmLock.TryAcquire(actorName, selected.Number, TimeSpan.FromMinutes(3), out lockToken, out string busyMsg))
                {
                    if (!MsdsLedgerConfirmLock.ShowRetryCancelDialog(busyMsg)) return;
                }

                string snapshot = ReadMsdsSnapshot();
                var basis = FindComparisonRevision(selected.Number);
                if (!ConfirmExportSummaryFast(selected.Number, basis)) return;

                SetStatus($"REV {selected.Number:D4} 대장 생성 및 개정 확정 중...");
                IsEnabled = false;
                Cursor = System.Windows.Input.Cursors.Wait;
                List<InventoryLine> rm;
                List<InventoryLine> fg;
                try
                {
                    var loaded = await System.Threading.Tasks.Task.Run(() =>
                    {
                        var cas = ReadInventoryCasReferences();
                        return (rmLines: ReadInventory("RM", true, cas), fgLines: ReadInventory("FG", true, cas));
                    });
                    rm = loaded.rmLines;
                    fg = loaded.fgLines;
                }
                finally
                {
                    IsEnabled = true;
                    Cursor = null;
                }

                DateTime confirmedOn = DateTime.Today;
                bool localTemplate = OpenInventoryWorkbooks(rm, fg, selected.Number, confirmedOn, basis,
                    true, CanUseLocalLedgerPaths, out string? savedDirectory, out bool localOutput,
                    beforeSaveToOutput: () => ConfirmRevision(selected.Number, confirmedOn, snapshot));
                LoadRevisions();
                SetStatus($"REV {selected.Number:D4} 개정 확정 완료. RM {rm.Count}행, FG {fg.Count}행 저장." +
                    $"{(localTemplate ? " (로컬 템플릿 사용)" : "")} {(localOutput ? "로컬 저장: " : "")}{savedDirectory}");
            }
            catch (Exception ex) { ShowError("개정 확정 실패", new InvalidOperationException(DatabaseManager.FormatDbError(ex), ex)); }
            finally { MsdsLedgerConfirmLock.Release(lockToken); }
        }

        private static string ReadMsdsSnapshot(SqliteConnection? existingConn = null, SqliteTransaction? tx = null)
        {
            bool owns = existingConn == null;
            var db = existingConn ?? new SqliteConnection(DatabaseManager.GetConnectionString("msds"));
            try
            {
                if (owns) db.Open();
                using var cmd = db.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = @"SELECT COUNT(*), COALESCE(MAX(msds_msds_id), 0), COALESCE(SUM(CASE WHEN COALESCE(msds_is_latest,'')='Y' THEN 1 ELSE 0 END), 0)
                    FROM msds_mstr WHERE COALESCE(msds_is_deleted, 0) = 0";
                using var r = cmd.ExecuteReader();
                r.Read();
                return $"{r.GetInt64(0)}|{r.GetInt64(1)}|{r.GetInt64(2)}";
            }
            finally { if (owns) db.Dispose(); }
        }

        private bool ConfirmExportSummaryFast(long revision, Revision? basis)
        {
            var rm = new List<InventoryLine>();
            var fg = new List<InventoryLine>();
            using (var db = new SqliteConnection(DatabaseManager.GetConnectionString("msds")))
            {
                db.Open();
                using var cmd = db.CreateCommand();
                cmd.CommandText = @"SELECT DISTINCT UPPER(TRIM(COALESCE(msds_material_type,''))), TRIM(COALESCE(msds_graco_code,''))
                    FROM msds_mstr WHERE COALESCE(msds_is_deleted,0)=0 AND COALESCE(msds_is_latest,'')='Y'";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    string t = r.IsDBNull(0) ? "" : r.GetString(0);
                    string code = r.IsDBNull(1) ? "" : r.GetString(1);
                    if (string.IsNullOrEmpty(code)) continue;
                    var dummy = new InventoryLine(new[] { code }, null, true);
                    if (t == "RM") rm.Add(dummy);
                    else if (t == "FG") fg.Add(dummy);
                }
            }
            return ConfirmExportSummary(revision, basis, rm, fg);
        }

        private bool ConfirmExportSummary(long revision, Revision? basis, List<InventoryLine> rm, List<InventoryLine> fg)
        {
            using var db = new SqliteConnection(DatabaseManager.GetConnectionString("msds"));
            db.Open();
            long? firstCancelled = ReadCancellations(db).Keys
                .Where(number => number > (basis?.Number ?? 0) && number < revision)
                .OrderBy(number => number).Select(number => (long?)number).FirstOrDefault();
            var (newCodes, updatedCodes, _) = ReadRevisionCodes(db, firstCancelled ?? revision, revision);
            static int Count(List<InventoryLine> lines, SortedSet<string> codes) =>
                lines.Select(line => line.Cells[0]).Where(codes.Contains).Distinct(StringComparer.OrdinalIgnoreCase).Count();
            var output = QcsExportPaths.Output("MSDS_INVENTORY");
            static System.Windows.Media.SolidColorBrush Color(byte r, byte g, byte b) =>
                new(System.Windows.Media.Color.FromRgb(r, g, b));

            var ink = Color(20, 31, 48);
            var muted = Color(75, 85, 99);
            var line = Color(211, 218, 228);
            var soft = Color(244, 246, 249);
            var content = new StackPanel { Margin = new Thickness(24) };
            content.Children.Add(new TextBlock
            {
                Text = $"REV {revision:D4} 개정 확정", FontSize = 24, FontWeight = FontWeights.Bold,
                Foreground = ink
            });
            content.Children.Add(new TextBlock
            {
                Text = $"직전 유효 REV {basis?.Number.ToString("D4") ?? "없음"}",
                Margin = new Thickness(0, 4, 0, 16), Foreground = muted
            });

            var counts = new Grid();
            counts.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            counts.ColumnDefinitions.Add(new ColumnDefinition());
            counts.ColumnDefinitions.Add(new ColumnDefinition());
            void AddCountRow(string ledger, string added, string revised, bool header = false)
            {
                int row = counts.RowDefinitions.Count;
                counts.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                string[] values = [ledger, added, revised];
                for (int col = 0; col < values.Length; col++)
                {
                    var cell = new Border
                    {
                        Background = header ? soft : System.Windows.Media.Brushes.White,
                        BorderBrush = line, BorderThickness = new Thickness(col == 0 ? 0 : 1, row == 0 ? 0 : 1, 0, 0),
                        Padding = new Thickness(10, 8, 10, 8),
                        Child = new TextBlock { Text = values[col], Foreground = ink,
                            FontWeight = header ? FontWeights.SemiBold : FontWeights.Normal,
                            TextAlignment = TextAlignment.Center }
                    };
                    Grid.SetRow(cell, row);
                    Grid.SetColumn(cell, col);
                    counts.Children.Add(cell);
                }
            }
            AddCountRow("대장", "신규", "개정", true);
            AddCountRow("원료 (RM)", $"{Count(rm, newCodes)}건", $"{Count(rm, updatedCodes)}건");
            AddCountRow("제품 (FG)", $"{Count(fg, newCodes)}건", $"{Count(fg, updatedCodes)}건");
            content.Children.Add(new Border { BorderBrush = line, BorderThickness = new Thickness(1), Child = counts });

            if (newCodes.Count + updatedCodes.Count == 0)
            {
                content.Children.Add(new Border
                {
                    Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(10, 8, 10, 8),
                    BorderBrush = Color(246, 206, 116), BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(5), Background = Color(255, 247, 224),
                    Child = new TextBlock { Text = "신규·개정 품목이 0건입니다.", Foreground = Color(120, 64, 10) }
                });
            }
            if (firstCancelled is long cancelled)
                content.Children.Add(new TextBlock { Text = $"REV {cancelled:D4} 취소 변경분 포함",
                    Margin = new Thickness(0, 10, 0, 0), Foreground = muted });

            content.Children.Add(new TextBlock { Text = "저장 위치", Margin = new Thickness(0, 14, 0, 5),
                FontWeight = FontWeights.SemiBold, Foreground = ink });
            content.Children.Add(new System.Windows.Controls.TextBox
            {
                Text = output.Network ?? (CanUseLocalLedgerPaths ? output.Local : "서버 경로 미설정"), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 12,
                Padding = new Thickness(8, 6, 8, 6), Background = soft, BorderBrush = line, Foreground = ink
            });
            var timerText = new TextBlock { Text = "개정 확정 진행 중 (타 PC MSDS 저장 제한 · 남은 시간 03:00)",
                Margin = new Thickness(0, 12, 0, 0), FontWeight = FontWeights.SemiBold, Foreground = Color(180, 35, 50) };
            content.Children.Add(timerText);
            content.Children.Add(new TextBlock { Text = "MSDS 등록·관리 작업이 모두 끝났는지 확인해 주세요. 3분이 지나면 창이 자동으로 닫힙니다.",
                Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap, Foreground = muted });

            var buttons = new StackPanel { Margin = new Thickness(0, 18, 0, 0),
                Orientation = System.Windows.Controls.Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
            var save = new System.Windows.Controls.Button { Content = "확정 저장", Width = 112, Height = 36 };
            var cancel = new System.Windows.Controls.Button { Content = "취소", IsCancel = true, Width = 112, Height = 36,
                Margin = new Thickness(8, 0, 0, 0), Background = System.Windows.Media.Brushes.White,
                Foreground = ink, BorderBrush = line, BorderThickness = new Thickness(1) };
            if (TryFindResource("QcsPrimaryButton") is Style primary) save.Style = primary;
            if (TryFindResource("QcsActionButton") is Style secondary) cancel.Style = secondary;
            buttons.Children.Add(save);
            buttons.Children.Add(cancel);
            content.Children.Add(buttons);
            var dialog = new Window { Owner = Window.GetWindow(this), Title = "개정 확정", Width = 600,
                FontFamily = new System.Windows.Media.FontFamily("Malgun Gothic"), FontSize = 13,
                Background = System.Windows.Media.Brushes.White, ShowInTaskbar = false,
                SizeToContent = SizeToContent.Height, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                ResizeMode = ResizeMode.NoResize, Content = content };
            int remainingSeconds = 180;
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            timer.Tick += (_, _) =>
            {
                remainingSeconds--;
                if (remainingSeconds <= 0)
                {
                    timer.Stop();
                    dialog.DialogResult = false;
                    dialog.Close();
                    return;
                }
                timerText.Text = $"개정 확정 진행 중 (타 PC MSDS 저장 제한 · 남은 시간 {remainingSeconds / 60:D2}:{remainingSeconds % 60:D2})";
            };
            dialog.Closed += (_, _) => timer.Stop();
            save.Click += (_, _) => { timer.Stop(); dialog.DialogResult = true; };
            timer.Start();
            return dialog.ShowDialog() == true;
        }

        private long ReadPendingRevision()
        {
            using var common = new SqliteConnection(DatabaseManager.GetConnectionString("common"));
            common.Open();
            using var cmd = common.CreateCommand();
            cmd.CommandText = "SELECT zx_code_cmmt FROM zx_code_mstr WHERE zx_code_fldname='MSDS_REV_NEXT_NUMBER' AND UPPER(TRIM(COALESCE(zx_code_value,'')))=$type";
            cmd.Parameters.AddWithValue("$type", _materialType);
            var values = new List<long>();
            using var r = cmd.ExecuteReader();
            while (r.Read()) if (!r.IsDBNull(0) && long.TryParse(r.GetValue(0)?.ToString()?.Trim(), out var parsed)) values.Add(parsed);
            if (values.Count != 1 || values[0] < 1) throw new InvalidOperationException($"진행중 {MaterialLabel} REV 설정(MSDS_REV_NEXT_NUMBER/{_materialType})을 확인할 수 없습니다.");
            return values[0];
        }

        private void ConfirmRevision(long rev, DateTime date, string expectedSnapshot)
        {
            // Attach Common DB to the MSDS connection and keep both writes in one SQLite transaction.
            // A second confirmation is required before this method is called.
            var commonPath = DatabaseManager.GetDbPath("common");
            using var db = new SqliteConnection(DatabaseManager.GetConnectionString("msds"));
            db.Open();
            bool attachedCommon = false;
            try
            {
                bool alreadyAttached = false;
                using (var checkAttach = db.CreateCommand())
                {
                    checkAttach.CommandText = "PRAGMA database_list";
                    using var r = checkAttach.ExecuteReader();
                    while (r.Read())
                    {
                        if (string.Equals(r.GetString(1), "common", StringComparison.OrdinalIgnoreCase))
                        {
                            alreadyAttached = true;
                            break;
                        }
                    }
                }
                if (!alreadyAttached)
                {
                    using var attach = db.CreateCommand();
                    attach.CommandText = "ATTACH DATABASE $path AS common";
                    attach.Parameters.AddWithValue("$path", commonPath);
                    attach.ExecuteNonQuery();
                    attachedCommon = true;
                }
                using var tx = db.BeginTransaction();
                try
                {
                    using (var verify = db.CreateCommand())
                    {
                        verify.Transaction = tx;
                        verify.CommandText = "SELECT COUNT(*) FROM common.zx_code_mstr WHERE zx_code_fldname='MSDS_REV_NEXT_NUMBER' AND UPPER(TRIM(COALESCE(zx_code_value,'')))=$type AND CAST(TRIM(zx_code_cmmt) AS INTEGER)=$rev";
                        verify.Parameters.AddWithValue("$type", _materialType);
                        verify.Parameters.AddWithValue("$rev", rev);
                        if (Convert.ToInt64(verify.ExecuteScalar()) != 1)
                            throw new InvalidOperationException("진행중 REV가 변경되어 개정을 중단했습니다.");
                    }
                    if (!string.Equals(ReadMsdsSnapshot(db, tx), expectedSnapshot, StringComparison.Ordinal))
                        throw new InvalidOperationException("확정 처리 중 다른 사용자가 MSDS를 등록·수정했습니다. 최신 내용으로 다시 확인 후 진행해 주세요.");
                    using (var insert = db.CreateCommand())
                    {
                        insert.Transaction = tx;
                        insert.CommandText = "INSERT INTO rev_mstr (rev_no,rev_date) VALUES ($rev,$date)";
                        insert.Parameters.AddWithValue("$rev", rev);
                        insert.Parameters.AddWithValue("$date", date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                        if (insert.ExecuteNonQuery() != 1) throw new InvalidOperationException("개정 이력 등록에 실패했습니다.");
                    }
                    using (var update = db.CreateCommand())
                    {
                        update.Transaction = tx;
                        update.CommandText = "UPDATE common.zx_code_mstr SET zx_code_cmmt=$next WHERE zx_code_fldname='MSDS_REV_NEXT_NUMBER' AND UPPER(TRIM(COALESCE(zx_code_value,'')))=$type AND CAST(TRIM(zx_code_cmmt) AS INTEGER)=$rev";
                        update.Parameters.AddWithValue("$type", _materialType);
                        update.Parameters.AddWithValue("$rev", rev);
                        update.Parameters.AddWithValue("$next", checked(rev + 1).ToString(CultureInfo.InvariantCulture));
                        if (update.ExecuteNonQuery() != 1) throw new InvalidOperationException("다음 REV 갱신에 실패했습니다.");
                    }
                    QcsAuditLog.RecordChange(this, tx, ProgramTitle, "REV_CONFIRM", rev.ToString("D4"), 1,
                        new { changes = new[] { new { field = "상태", old = "진행 중", @new = "확정" } }, date });
                    tx.Commit();
                }
                catch { tx.Rollback(); throw; }
            }
            finally
            {
                if (attachedCommon)
                {
                    try
                    {
                        using var detach = db.CreateCommand();
                        detach.CommandText = "DETACH DATABASE common";
                        detach.ExecuteNonQuery();
                    }
                    catch { }
                }
            }
        }

        private void HistoryExportClick(object sender, RoutedEventArgs e)
        {
            if (FromRevCombo.SelectedItem is not Revision from || ToRevCombo.SelectedItem is not Revision to) return;
            if (from.Number > to.Number) { SetStatus("From REV는 To REV보다 클 수 없습니다."); return; }
            if (to.Number - from.Number > 1000) { SetStatus("개정이력 출력 범위는 최대 1,000개 REV까지 지정해 주세요."); return; }
            try
            {
                var rows = new List<string[]> { new[] { "개정번호", "개정일자", "상태", "신규", "개정", "일반수정", "비고" } };
                var mergeRanges = new List<(int StartRow, int EndRow)>();
                using var db = new SqliteConnection(DatabaseManager.GetConnectionString("msds"));
                db.Open();
                var dateMap = new Dictionary<long, string>();
                using (var cmd = db.CreateCommand())
                {
                    var cols = Columns(db, "rev_mstr");
                    var dateCol = ColumnName(cols, "rev_date", "rev_mstr_date", "rev_revision_date", "rev_mstr_revision_date", "rev_confirmed_at", "rev_mstr_created_at", "rev_created_at", "rev_reg_date", "rev_mstr_reg_date", "rev_datetime", "rev_mstr_datetime");
                    if (dateCol.Length == 0) dateCol = cols.FirstOrDefault(c => c.Contains("date", StringComparison.OrdinalIgnoreCase)) ?? "";
                    if (dateCol.Length > 0)
                    {
                        cmd.CommandText = $"SELECT rev_no, \"{dateCol}\" FROM rev_mstr";
                        using var r = cmd.ExecuteReader();
                        while (r.Read()) if (long.TryParse(SqlText(r, 0), out long rev)) dateMap[rev] = SqlText(r, 1);
                    }
                }
                var cancellations = ReadCancellations(db);
                var known = (RevisionCombo.ItemsSource as IEnumerable<Revision>) ?? Enumerable.Empty<Revision>();
                foreach (var item in known.Where(item => item.Number >= from.Number && item.Number <= to.Number).OrderBy(item => item.Number))
                {
                    long rev = item.Number;
                    long previousValid = dateMap.Keys.Where(number => number < rev && !cancellations.ContainsKey(number))
                        .DefaultIfEmpty(0).Max();
                    long[] carried = cancellations.Keys.Where(number => number > previousValid && number < rev).OrderBy(number => number).ToArray();
                    long start = carried.Length == 0 ? rev : carried[0];
                    var (newCodes, updatedCodes, editedCodes) = ReadRevisionCodes(db, start, rev);
                    var cancelled = cancellations.GetValueOrDefault(rev);
                    string state = cancelled.When != null ? "취소" : dateMap.ContainsKey(rev) ? "확정" : "진행중";
                    var remarkParts = new List<string>();
                    if (!string.IsNullOrWhiteSpace(cancelled.When)) remarkParts.Add($"취소일시: {cancelled.When}");
                    if (!string.IsNullOrWhiteSpace(cancelled.User)) remarkParts.Add($"취소자: {cancelled.User}");
                    if (!string.IsNullOrWhiteSpace(cancelled.Reason)) remarkParts.Add($"취소사유: {cancelled.Reason}");
                    if (carried.Length > 0) remarkParts.Add(string.Join(", ", carried.Select(number => $"REV {number:D4}")) + " 취소 후 변경분 포함");
                    string remark = string.Join(" / ", remarkParts);

                    var ns = newCodes.ToList(); var us = updatedCodes.ToList(); var es = editedCodes.ToList();
                    var count = Math.Max(1, Math.Max(ns.Count, Math.Max(us.Count, es.Count)));
                    int startRow = rows.Count + 1;
                    for (int i = 0; i < count; i++)
                        rows.Add(new[] {
                            i == 0 ? rev.ToString("D4") : "",
                            i == 0 ? dateMap.GetValueOrDefault(rev, "") : "",
                            i == 0 ? state : "",
                            i < ns.Count ? ns[i] : "",
                            i < us.Count ? us[i] : "",
                            i < es.Count ? es[i] : "",
                            i == 0 ? remark : ""
                        });
                    if (count > 1) mergeRanges.Add((startRow, startRow + count - 1));
                }
                OpenExcelWorkbook(new() { ("개정이력", rows) }, mergeRanges, new[] { 1, 2, 3, 7 });
                SetStatus("개정이력 Excel을 열었습니다. 저장 여부는 Excel에서 직접 선택해 주세요.");
            }
            catch (Exception ex) { ShowError("개정이력 출력 실패", ex); }
        }

        private static (SortedSet<string> New, SortedSet<string> Updated, SortedSet<string> Edited) ReadRevisionCodes(SqliteConnection db, long from, long to)
        {
            var newCodes = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var updatedCodes = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            var editedCodes = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            using var cmd = db.CreateCommand();
            cmd.CommandText = @"SELECT audit_log_graco_code, audit_log_action, audit_log_content FROM audit_log_hist
                                WHERE audit_log_rev_no BETWEEN $from AND $to";
            cmd.Parameters.AddWithValue("$from", from);
            cmd.Parameters.AddWithValue("$to", to);
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string code = SqlText(reader, 0);
                string action = SqlText(reader, 1);
                if (string.IsNullOrWhiteSpace(code)) continue;
                if (action.Equals("INSERT", StringComparison.OrdinalIgnoreCase))
                {
                    string type = "";
                    try
                    {
                        using var document = JsonDocument.Parse(SqlText(reader, 2));
                        if (document.RootElement.ValueKind == JsonValueKind.Object)
                            type = Property(document.RootElement, "registration_type");
                    }
                    catch (JsonException) { }
                    if (type.Equals("REV", StringComparison.OrdinalIgnoreCase)) updatedCodes.Add(code);
                    else newCodes.Add(code);
                }
                else if (action.Equals("UPDATE", StringComparison.OrdinalIgnoreCase)) editedCodes.Add(code);
            }
            updatedCodes.ExceptWith(newCodes);
            return (newCodes, updatedCodes, editedCodes);
        }

        private static void OpenExcelWorkbook(
            List<(string Name, List<string[]> Rows)> sheets,
            List<(int StartRow, int EndRow)>? mergeRanges = null,
            int[]? mergeColumns = null)
        {
            // Excel COM creates an unsaved workbook in memory; no temporary or output file is written.
            var excelType = Type.GetTypeFromProgID("Excel.Application");
            if (excelType == null)
                throw new InvalidOperationException("Microsoft Excel이 설치되어 있지 않거나 COM 등록을 찾을 수 없습니다.");

            dynamic excel = Activator.CreateInstance(excelType)
                ?? throw new InvalidOperationException("Microsoft Excel을 실행할 수 없습니다.");
            dynamic? workbook = null;
            try
            {
                excel.Visible = false;
                excel.DisplayAlerts = false;
                excel.ScreenUpdating = false;
                workbook = excel.Workbooks.Add();
                for (int i = 0; i < sheets.Count; i++)
                {
                    dynamic sheet = i == 0
                        ? workbook.Worksheets[1]
                        : workbook.Worksheets.Add(Type.Missing, workbook.Worksheets[workbook.Worksheets.Count]);
                    sheet.Name = sheets[i].Name;
                    var rows = sheets[i].Rows;
                    if (rows.Count > 0)
                    {
                        var columns = rows[0].Length;
                        var data = new object[rows.Count, columns];
                        for (int r = 0; r < rows.Count; r++)
                            for (int c = 0; c < columns; c++)
                                data[r, c] = rows[r][c];
                        dynamic range = sheet.Range[sheet.Cells[1, 1], sheet.Cells[rows.Count, columns]];
                        range.NumberFormat = "@";
                        range.Value2 = data;
                        range.Borders.LineStyle = 1; // xlContinuous
                        range.VerticalAlignment = -4108; // xlCenter
                        dynamic header = sheet.Range[sheet.Cells[1, 1], sheet.Cells[1, columns]];
                        header.Font.Bold = true;
                        header.Interior.Color = 0xF5EAE2;
                        header.HorizontalAlignment = -4108; // xlCenter
                        if (i == 0 && mergeRanges != null && mergeColumns != null)
                        {
                            foreach (var (sRow, eRow) in mergeRanges)
                            {
                                foreach (int col in mergeColumns)
                                    sheet.Range[sheet.Cells[sRow, col], sheet.Cells[eRow, col]].Merge();
                            }
                        }
                        sheet.Columns.AutoFit();
                    }
                }
                excel.ScreenUpdating = true;
                excel.DisplayAlerts = true;
                QhsExcelHelper.ShowMaximizedForeground((object)excel);
                workbook.Activate();
                workbook.Worksheets[1].Activate();
            }
            catch
            {
                try { if (workbook != null) workbook.Close(false); } catch { }
                try { excel.Quit(); } catch { }
                throw;
            }
        }

        private static void BringExcelToFront(dynamic excel)
        {
            IntPtr window;
            try { window = new IntPtr(Convert.ToInt64(excel.Hwnd)); }
            catch (COMException) { return; }
            if (window == IntPtr.Zero) return;

            const int restore = 9;
            if (IsIconic(window)) ShowWindow(window, restore);
            if (SetForegroundWindow(window)) return;

            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero || foreground == window) return;
            uint foregroundThread = GetWindowThreadProcessId(foreground, IntPtr.Zero);
            uint currentThread = GetCurrentThreadId();
            if (foregroundThread == 0 || foregroundThread == currentThread ||
                !AttachThreadInput(currentThread, foregroundThread, true)) return;
            try { SetForegroundWindow(window); }
            finally { AttachThreadInput(currentThread, foregroundThread, false); }
        }

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr window);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr window, int command);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr processId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint thread, uint otherThread, bool attach);

        private void SetStatus(string message)
        {
            if (Window.GetWindow(this) is MainWindow main) main.SetRunStatus(message);
            else MessageBox.Show(message, "QCS", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        private void ShowError(string title, Exception ex)
        {
            if (Window.GetWindow(this) is MainWindow main) main.SetRunStatus($"{title}: {ex.Message}");
            MessageBox.Show($"{title}\n{ex.Message}", "QCS", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
