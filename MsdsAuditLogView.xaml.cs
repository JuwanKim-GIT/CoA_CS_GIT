using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Data.Sqlite;
using UserControl = System.Windows.Controls.UserControl;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace QCS;

public partial class MsdsAuditLogView : UserControl
{
    private sealed record Detail(string Label, string Before, string After);
    private sealed record EventRow(string When, string User, string Operation, string Code, string Revision,
        string Summary, List<Detail> Details, string Program = "");

    private static readonly Dictionary<string, string> OperationNames = new()
    {
        ["SCREEN_OPENED"] = "화면 열기", ["MSDS_REGISTER"] = "신규 등록", ["MSDS_REVISION"] = "개정 등록",
        ["MSDS_EDIT"] = "일반 수정", ["MSDS_DELETE"] = "MSDS 삭제", ["REV_CONFIRM"] = "대장 확정",
        ["REV_CANCEL"] = "대장 확정취소", ["COA_ISSUE"] = "CoA 발행", ["TABLE_SAVE"] = "저장",
        ["DATA_IMPORT"] = "데이터 가져오기", ["REFERENCE_UPLOAD"] = "참조자료 등록",
        ["REFERENCE_DELETE"] = "참조자료 삭제", ["INSTRUCTION_SAVE"] = "지침 저장",
        ["INSTRUCTION_DELETE"] = "지침 삭제", ["INSTRUCTION_STATE"] = "지침 상태 변경",
        ["PROGRAM_PERMISSION"] = "프로그램 권한 변경", ["CODE_PERMISSION"] = "코드 권한 변경",
        ["USER_CODE_SAVE"] = "사용자코드 저장", ["USER_EDIT"] = "사용자 정보 수정",
        ["USER_LEVEL"] = "사용자 등급 변경", ["TEST_BULK_SAVE"] = "TestResult 일괄 저장",
        ["TEST_ARCHIVE"] = "Archive 이관", ["TEST_RESTORE"] = "Archive 복원",
        ["PROGRAM_SYNC"] = "프로그램 목록 동기화", ["USER_REGISTER"] = "사용자 등록"
    };

    private List<EventRow> _allRows = new();
    private readonly QhsGridPager _pager;

    public MsdsAuditLogView()
    {
        InitializeComponent();
        _pager = new QhsGridPager(ApplyPage);
        PagerHost.Content = _pager.Bar;
        FromDate.SelectedDate = ToDate.SelectedDate = DateTime.Today;
        foreach (var name in OperationNames.Values.Distinct())
            if (!OperationQuery.Items.OfType<ComboBoxItem>().Any(item => Equals(item.Content, name)))
                OperationQuery.Items.Add(new ComboBoxItem { Content = name });
        Loaded += (_, _) => Query();
    }

    private void Query()
    {
        try
        {
            var from = FromDate.SelectedDate?.Date;
            var to = ToDate.SelectedDate?.Date;
            if (from > to) throw new InvalidOperationException("시작일은 종료일보다 늦을 수 없습니다.");
            var until = to?.AddDays(1);
            using var db = DatabaseManager.OpenConnection("msds");
            var revisions = new Dictionary<long, string>();
            var components = new Dictionary<string, string>();
            var values = new Dictionary<(long Id, string Record, string Field), string?>();
            var events = new List<EventRow>();
            var representedLegacyRows = new Dictionary<long, string>();
            var representedRevisions = new HashSet<(string Action, string Number)>();
            var modules = new[] { "common", "msds", "coa", "quality", "reference", "message" };
            var fromOffset = ToOffset(from);
            var untilOffset = ToOffset(until);
            var moduleResults = System.Threading.Tasks.Task.WhenAll(modules.Select(module =>
                System.Threading.Tasks.Task.Run(() =>
                {
                    using var moduleDb = new SqliteConnection(DatabaseManager.GetConnectionString(module));
                    moduleDb.Open();
                    return (Module: module, Rows: QcsAuditLog.Read(moduleDb, fromOffset, untilOffset));
                }))).GetAwaiter().GetResult();
            foreach (var (module, moduleRows) in moduleResults)
            {
                foreach (var row in moduleRows)
                {
                    using var doc = JsonDocument.Parse(row.DetailsJson);
                    var json = doc.RootElement;
                    if (module == "msds" && json.ValueKind == JsonValueKind.Object &&
                        json.TryGetProperty("legacyLogId", out var id) && id.TryGetInt64(out long legacyId))
                    {
                        representedLegacyRows[legacyId] = row.Program.Name;
                        // Legacy MSDS details contain effective values calculated from both AI and manual fields.
                        // Keep that presentation and attach the common event's program information below.
                        continue;
                    }
                    if (row.Action is "REV_CONFIRM" or "REV_CANCEL")
                        representedRevisions.Add((row.Action, row.Target ?? ""));
                    events.Add(new(row.OccurredAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"), row.UserId,
                        OperationNames.GetValueOrDefault(row.Action, row.Action), row.Target ?? "", "",
                        row.AffectedCount is { } count ? $"{count:N0}건" : row.Program.Name,
                        ReadCommonDetails(json), row.Program.Name));
                }
            }
            foreach (var entry in MsdsAuditReader.Read(db, until: until))
            {
                var changes = MsdsAuditReader.ReadChanges(entry);
                var details = new List<Detail>();
                foreach (var change in changes.Where(change => change.Field == "msds_comp_cas_no"))
                    components[change.Record] = change.After ?? change.Before ?? change.Record;
                foreach (var group in changes.GroupBy(change => (change.Record, Field: MsdsAuditReader.FieldName(change.Field))))
                {
                    var (record, field) = group.Key;
                    string? Value() => values.GetValueOrDefault((entry.Id, record, field + "_mod")) ??
                        values.GetValueOrDefault((entry.Id, record, field + "_ai")) ??
                        values.GetValueOrDefault((entry.Id, record, field));
                    foreach (var change in group)
                        values.TryAdd((entry.Id, record, change.Field), change.Before);
                    var before = Value();
                    foreach (var change in group)
                        values[(entry.Id, record, change.Field)] = change.After;
                    var after = Value();
                    if (field == "msds_revision_no") revisions[entry.Id] = after ?? "";
                    if (entry.Type == "EDIT" && before == after) continue;
                    if (field is "msds_comp_parent_msds_id" or "msds_comp_msds_id" or "msds_comp_sort_order") continue;
                    var label = AuditHistoryView.AuditItemLabel(field);
                    if (record.Length > 0) label = $"CAS {components.GetValueOrDefault(record, record)} · {label}";
                    details.Add(new(label, MsdsAuditReader.Display(entry.Type == "EDIT" ? before : null),
                        MsdsAuditReader.Display(after)));
                }
                events.Add(new(entry.When, entry.User, entry.Operation, entry.Code,
                    revisions.GetValueOrDefault(entry.Id, ""), $"{details.Count}개 항목", details,
                    representedLegacyRows.GetValueOrDefault(entry.LogId, entry.Type == "EDIT" ? "MSDS 관리" : "MSDS 등록")));
            }
            AddLedgerEvents(db, events, representedRevisions);
            string user = UserQuery.Text.Trim();
            string code = CodeQuery.Text.Trim();
            string program = ProgramQuery.Text.Trim();
            string? operation = (OperationQuery.SelectedItem as ComboBoxItem)?.Content as string;
            var rows = events.Where(row => Within(row.When, from, until) &&
                row.User.Contains(user, StringComparison.OrdinalIgnoreCase) &&
                row.Code.Contains(code, StringComparison.OrdinalIgnoreCase) &&
                row.Program.Contains(program, StringComparison.OrdinalIgnoreCase) &&
                (operation is null or "전체" || row.Operation == operation))
                .OrderByDescending(row => row.When, StringComparer.Ordinal).ToList();
            _allRows = rows;
            ApplyPage(1);
        }
        catch (Exception ex)
        {
            _allRows = new();
            EventsGrid.ItemsSource = null;
            _pager.Update(1, 0);
            Status.Text = "감사 로그 조회 실패: " + ex.Message;
        }
    }

    private void ApplyPage(int page)
    {
        _pager.Update(page, _allRows.Count);
        var pageItems = _allRows.Skip((_pager.CurrentPage - 1) * _pager.PageSize).Take(_pager.PageSize).ToList();
        EventsGrid.ItemsSource = pageItems;
        EventsGrid.SelectedIndex = pageItems.Count > 0 ? 0 : -1;
        if (pageItems.Count == 0)
        {
            DetailTitle.Text = "선택 기록 상세";
            ChangedGrid.ItemsSource = null;
        }
        Status.Text = $"조회 {_allRows.Count:N0}건";
    }

    private static DateTimeOffset? ToOffset(DateTime? value) => value.HasValue ? new DateTimeOffset(value.Value) : null;

    private static List<Detail> ReadCommonDetails(JsonElement json)
    {
        var result = new List<Detail>();
        if (json.ValueKind != JsonValueKind.Object)
        {
            result.Add(new("상세", "—", json.ToString()));
            return result;
        }
        foreach (var property in json.EnumerateObject())
        {
            if (property.Name == "changes" && property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var change in property.Value.EnumerateArray())
                {
                    string? Field(string key) => change.ValueKind == JsonValueKind.Object &&
                        change.TryGetProperty(key, out var found) && found.ValueKind != JsonValueKind.Null
                        ? found.ToString() : null;
                    string label = string.Join(" · ", new[] { Field("target"), Field("field") }.Where(x => !string.IsNullOrEmpty(x)));
                    result.Add(new(label.Length == 0 ? "변경" : label,
                        MsdsAuditReader.Display(Field("old")), MsdsAuditReader.Display(Field("new") ?? Field("operation"))));
                }
            }
            else
                result.Add(new(property.Name, "—", property.Value.ToString()));
        }
        return result;
    }

    private static bool Within(string timestamp, DateTime? start, DateTime? end)
        => DateTime.TryParse(timestamp, out var value) && (!start.HasValue || value >= start) &&
            (!end.HasValue || value < end);

    private static void AddLedgerEvents(SqliteConnection db, List<EventRow> events, HashSet<(string Action, string Number)> represented)
    {
        using var check = db.CreateCommand();
        check.CommandText = "SELECT name FROM sqlite_master WHERE type='table' AND name IN ('rev_mstr','revh_hist')";
        var tables = new List<string>();
        using (var found = check.ExecuteReader()) while (found.Read()) tables.Add(found.GetString(0));
        foreach (var table in tables)
        {
            bool cancelled = table == "revh_hist";
            using var cmd = db.CreateCommand();
            cmd.CommandText = cancelled
                ? "SELECT revh_no, revh_cancelled_at, revh_cancelled_by, revh_cancel_reason FROM revh_hist"
                : "SELECT rev_no, rev_date, NULL, NULL FROM rev_mstr";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string Text(int index) => reader.IsDBNull(index) ? "" : Convert.ToString(reader.GetValue(index)) ?? "";
                string operation = cancelled ? "대장 확정취소" : "대장 확정";
                string number = long.TryParse(Text(0), out var parsed) ? parsed.ToString("D4") : Text(0);
                if (represented.Contains((cancelled ? "REV_CANCEL" : "REV_CONFIRM", number))) continue;
                var details = new List<Detail> { new("대장 개정번호", "—", number) };
                if (cancelled) details.Add(new("취소 사유", "—", Text(3)));
                events.Add(new(Text(1), Text(2), operation, number, "", $"대장 개정 {number}", details, "대장 개정 관리"));
            }
        }
    }

    private void Events_Changed(object sender, SelectionChangedEventArgs e)
    {
        var row = EventsGrid.SelectedItem as EventRow;
        DetailTitle.Text = row == null ? "선택 기록 상세" : $"선택 기록 상세  ·  {row.Operation}  {row.Code}";
        ChangedGrid.ItemsSource = row?.Details;
    }

    private void Query_Click(object sender, RoutedEventArgs e) => Query();
    private void Query_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; Query(); }
    }
}
