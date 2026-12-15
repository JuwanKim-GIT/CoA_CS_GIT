using System.Data;
using System.Globalization;
using System.IO;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Text.Json;
using Binding = System.Windows.Data.Binding;
using Clipboard = System.Windows.Clipboard;
using DataFormats = System.Windows.DataFormats;
using System.Windows.Input;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;

// WPF / Windows Forms 이름 충돌 방지
using UserControl = System.Windows.Controls.UserControl;
using TextBox = System.Windows.Controls.TextBox;
using MessageBox = System.Windows.MessageBox;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;
using MouseButtonEventArgs = System.Windows.Input.MouseButtonEventArgs;
using VisualTreeHelper = System.Windows.Media.VisualTreeHelper;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace QCS
{
 public partial class MsdsManagementView : UserControl
 {
  private MsdsStoredReviewWindow? _analysisReview;
  private bool _reviewRefreshPending;
  private int _reviewVersion;

  private static string LedgerStatusSql(SqliteConnection db, SqliteTransaction? transaction = null)
  {
   using var command = db.CreateCommand();
   command.Transaction = transaction;
   command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='revh_hist')";
   bool hasCancellations = Convert.ToInt64(command.ExecuteScalar()) != 0;
   string active = hasCancellations ? " AND NOT EXISTS (SELECT 1 FROM revh_hist h WHERE h.revh_no=r.rev_no)" : "";
   string match = hasCancellations ? "(r.rev_no=a.audit_log_rev_no OR (r.rev_no>a.audit_log_rev_no AND (CAST(r.rev_no AS INTEGER) / 1000) = (CAST(a.audit_log_rev_no AS INTEGER) / 1000) AND EXISTS(SELECT 1 FROM revh_hist c WHERE c.revh_no=a.audit_log_rev_no)))" : "r.rev_no=a.audit_log_rev_no";
   return $@"SELECT a.audit_log_msds_id, a.audit_log_rev_no,
      (SELECT MIN(r.rev_no) FROM rev_mstr r WHERE {match}{active}) AS confirmed_revision
      FROM audit_log_hist a WHERE a.audit_log_action IN ('INSERT','UPDATE')";
  }

  private static bool IsLedgerConfirmed(SqliteConnection db, long id, SqliteTransaction? transaction = null)
  {
   using var command = db.CreateCommand();
   command.Transaction = transaction;
   command.CommandText = $"SELECT EXISTS(SELECT 1 FROM ({LedgerStatusSql(db, transaction)}) WHERE audit_log_msds_id=$id AND confirmed_revision IS NOT NULL)";
   command.Parameters.AddWithValue("$id", id);
   return Convert.ToInt64(command.ExecuteScalar()) != 0;
  }

  private void PopulateLedgerStatus(SqliteConnection db)
  {
   _master.Columns.Add("LedgerLabel", typeof(string));
   _master.Columns.Add("LedgerConfirmed", typeof(bool)).DefaultValue = false;
   _master.Columns.Add("LedgerPending", typeof(bool)).DefaultValue = false;
   var groups = ReadTable(db, LedgerStatusSql(db)).AsEnumerable().ToLookup(row => row.Field<string>("audit_log_msds_id"));
   long pendingFg = MsdsDbRegistration.GetPendingRevisionForAudit("FG");
   long pendingRm = MsdsDbRegistration.GetPendingRevisionForAudit("RM");
   foreach (DataRow row in _master.Rows)
   {
    var entries = groups[Convert.ToString(row["msds_msds_id"])];
    long? confirmed = entries
     .Select(entry => long.TryParse(entry.Field<string>("confirmed_revision"), out var revision) ? (long?)revision : null).Max();
    bool isRm = string.Equals(Convert.ToString(row["msds_material_type"]), "RM", StringComparison.OrdinalIgnoreCase);
    long pending = isRm ? pendingRm : pendingFg;
    row["LedgerConfirmed"] = confirmed.HasValue;
    row["LedgerPending"] = !confirmed.HasValue && entries.Any(entry => entry.Field<string>("audit_log_rev_no") != null);
    row["LedgerLabel"] = confirmed.HasValue ? $"{confirmed:D4} (확정)" :
     (bool)row["LedgerPending"] ? $"{pending:D4} (진행 중)" : "—";
   }
  }

  private void RawContent_Checked(object sender, RoutedEventArgs e)
  {
   if (RawContentColumn != null)
    RawContentColumn.Visibility = sender is System.Windows.Controls.CheckBox { IsChecked: true } ? Visibility.Visible : Visibility.Collapsed;
  }

  private void DetailGrid_LoadingRow(object sender, DataGridRowEventArgs e)
   => e.Row.Header = e.Row.GetIndex() + 1;

  internal void CloseAnalysisReview() => _analysisReview?.Close();
  private void QueueAnalysisReviewRefresh()
  {
   if (_analysisReview == null || _reviewRefreshPending) return;
   _reviewRefreshPending = true;
   _reviewVersion++;
   Dispatcher.BeginInvoke(new Action(() =>
   {
    _reviewRefreshPending = false;
    RefreshAnalysisReview();
   }), System.Windows.Threading.DispatcherPriority.Background);
  }

  private async void RefreshAnalysisReview()
  {
   var window = _analysisReview;
   if (window == null) return;
   int request = _reviewVersion;
   if (MasterGrid.SelectedItems.Count != 1 || MasterGrid.SelectedItem is not DataRowView master ||
       _detailId is not long id || !long.TryParse(Value(master, "msds_msds_id"), out long selectedId) || id != selectedId)
   {
    window.SetData("조회할 MSDS 한 건을 선택하세요.", new(), new(), new());
    return;
   }

   bool Current() => request == _reviewVersion && ReferenceEquals(window, _analysisReview)
    && _detailId == id && MasterGrid.SelectedItem is DataRowView selected && ReferenceEquals(selected.Row, master.Row);
   try
   {
    // Snapshot only the selected MSDS. Bound tables stay on the UI thread.
    var header = master.Row.Table.Clone();
    header.ImportRow(master.Row);
    var details = _detailTable?.Copy();
    string code = Value(master, "msds_graco_code"), type = Value(master, "msds_material_type");
    string revision = Value(master, "msds_revision_no");
    string heading = $"Graco Code  {code}    ·    MSDS 개정번호  {revision}    ·    {Value(master, "msds_product_name")}";
    window.ShowLoading();
    var result = await System.Threading.Tasks.Task.Run(() =>
    {
     var timer = Stopwatch.StartNew();
     using var db = OpenReadOnly();
     var memory = MsdsStoredAnalysisReader.ReadStored(db, id, header.Rows[0], details);
     long currentMs = timer.ElapsedMilliseconds;
     var prior = MsdsStoredAnalysisReader.ReadPrior(db, type, code, id);
     static (string, bool, string, string) Key(MsdsUnifiedMemory.Row row) =>
      row.Order.HasValue ? (row.FieldCode, true, row.CasNumber, row.IngredientName) : (row.FieldCode, false, "", "");
     var previous = prior?.Rows.ToLookup(Key);
     var items = memory.Rows.Select(row =>
     {
      string label = row.Order.HasValue ? $"{row.IngredientName} (CAS {row.CasNumber}) · {row.FieldName}" : row.FieldName;
      var matches = previous?[Key(row)];
      bool differs = matches != null && (!matches.Any() ||
       (matches.Count() == 1 && matches.First().FinalValue != row.FinalValue));
      return new StoredAnalysisItem(row, row.AuditRecord, row.DbField, label, differs);
     }).ToList();
     long compareMs = timer.ElapsedMilliseconds;
     var history = MsdsStoredReviewWindow.BuildHistory(items, MsdsAuditReader.Read(db, id));
     Debug.WriteLine($"[MSDS 관리 분석결과] 교정 {currentMs}ms, 직전 자료 비교 {compareMs - currentMs}ms, 변경이력 {timer.ElapsedMilliseconds - compareMs}ms");
     return (items, memory.NaturalHistory, history);
    });
    if (Current()) window.SetData(heading, result.items, result.NaturalHistory, result.history);
   }
   catch (Exception ex)
   {
    if (!Current()) return;
    window.SetData("분석결과 조회 실패: " + ex.Message, new(), new(), new());
    PublishStatus("분석결과 조회 실패: " + ex.Message);
   }
  }

  private void ReviewAnalysis_Click(object sender, RoutedEventArgs e)
  {
   if (_analysisReview != null)
   {
    _analysisReview.SetEditMode(_editing && !_readOnly);
    QueueAnalysisReviewRefresh();
    if (_analysisReview.WindowState == WindowState.Minimized) _analysisReview.WindowState = WindowState.Normal;
    _analysisReview.Activate();
    return;
   }
   if (MasterGrid.SelectedItems.Count != 1 || !_detailId.HasValue)
   {
    PublishStatus("조회할 MSDS 한 건을 선택하세요.");
    return;
   }
   var window = new MsdsStoredReviewWindow { Owner = Window.GetWindow(this) };
   window.SetEditMode(_editing && !_readOnly);
   window.ApplyFieldValue = ApplyStoredReviewEdit;
   window.SearchValue = SearchStoredReviewValueAsync;
   _analysisReview = window;
   window.Closed += (_, _) => { _analysisReview = null; _reviewVersion++; };
   window.ShowLoading();
   window.Show();
   QueueAnalysisReviewRefresh();
  }

  private void ApplyStoredReviewEdit(StoredAnalysisItem item, string value)
  {
   if (!_editing || _readOnly) return;
   if (!item.Source.Order.HasValue)
   {
    var stack = new Stack<DependencyObject>();
    stack.Push(BasicFields);
    while (stack.Count > 0)
    {
     var cur = stack.Pop();
     if (cur is TextBox box && string.Equals(box.Tag as string, item.Field, StringComparison.OrdinalIgnoreCase) && !box.IsReadOnly)
     {
      box.Text = value;
      return;
     }
     for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(cur); i++)
      stack.Push(System.Windows.Media.VisualTreeHelper.GetChild(cur, i));
    }
    return;
   }
   if (_detailTable == null || !_detailTable.Columns.Contains(item.Field)) return;
   foreach (DataRow row in _detailTable.Rows)
   {
    if (row.RowState == DataRowState.Deleted) continue;
    string rowId = row.Table.Columns.Contains("msds_comp_msds_id") ? Convert.ToString(row["msds_comp_msds_id"]) ?? "" : "";
    bool match = (!string.IsNullOrEmpty(rowId) && rowId == item.Record) ||
     (row.Table.Columns.Contains("msds_comp_sort_order") && int.TryParse(Convert.ToString(row["msds_comp_sort_order"]), out int ord) && ord == item.Source.Order.Value);
    if (match)
    {
     row[item.Field] = value;
     return;
    }
   }
  }

  private async System.Threading.Tasks.Task<string?> SearchStoredReviewValueAsync(StoredAnalysisItem item, string currentValue)
  {
   if (!_editing || _readOnly || _analysisReview == null || MasterGrid.SelectedItem is not DataRowView master) return null;
   string filePath = Value(master, "msds_file_path");
   if (string.IsNullOrWhiteSpace(filePath) || !System.IO.File.Exists(filePath))
   {
    MessageBox.Show(_analysisReview, "원본 PDF 파일을 찾을 수 없어 항목값 검색을 실행할 수 없습니다.", "항목값 검색", MessageBoxButton.OK, MessageBoxImage.Information);
    return null;
   }
   var extractor = new Analysis.MsdsPdfTextExtractor();
   var text = await extractor.ExtractAsync(filePath);
   string key = item.Source.Order.HasValue
    ? MsdsIngredientLearningKey.Key(item.Source.CasNumber, item.Source.FieldCode switch
    {
     "content_raw" => "ConcentrationRaw", "twa" => "Twa", "stel" => "Stel",
     "oral_ld50" => "OralLd50", "dermal_ld50" => "DermalLd50", "inhalation_lc50" => "InhalationLc50", _ => ""
    })
    : item.Source.FieldCode;
   var analysis = new Analysis.MsdsAnalysisResult();
   var search = new MsdsAiCorrectionWindow(() => _editing && !_readOnly) { Owner = _analysisReview };
   string? selected = null;
   search.SingleValueSelected = result => selected = result;
   string title = $"{Value(master, "msds_graco_code")} · {item.Label}";
   search.SetDocument(title, filePath, text, analysis,
    new Dictionary<string, string> { [key] = currentValue },
    new Dictionary<string, string> { [key] = item.RawOriginal });
   search.ShowDialog();
   return selected;
  }

  private static bool IsLatest(DataRowView row)
  {
   var value = Value(row, "msds_is_latest");
   return value == "1" || value.Equals("Y", StringComparison.OrdinalIgnoreCase);
  }
  // UI keeps the existing field names; database persists AI and optional MOD separately.
  private static readonly string[] BasicAiFields = {
   "msds_moel_submission_no", "msds_product_name", "msds_supplier_name", "msds_supplier_phone",
   "msds_supplier_address", "msds_revision_date", "msds_revision_no", "msds_h_codes",
   "msds_corrosive_flag", "msds_toxicity", "msds_ppe", "msds_lel", "msds_uel",
   "msds_flash_point", "msds_autoignition_temp", "msds_vapor_pressure", "msds_un_number",
   "msds_molecular_formula", "msds_physical_state", "msds_hazardous_goods_class", "msds_reactivity"
  };
  private static readonly string[] ComponentAiFields = {
   "msds_comp_content_raw", "msds_comp_content_min", "msds_comp_content_max",
   "msds_comp_content_calculated", "msds_comp_twa", "msds_comp_stel",
   "msds_comp_oral_ld50", "msds_comp_dermal_ld50", "msds_comp_inhalation_lc50"
  };
  private static void AddEffectiveColumns(DataTable table, IEnumerable<string> fields)
  {
   foreach (var field in fields)
   {
    if (table.Columns.Contains(field)) continue;
    if (!table.Columns.Contains(field + "_ai") || !table.Columns.Contains(field + "_mod"))
     throw new InvalidOperationException("MSDS AI/MOD DB 필드 누락: " + field);
    table.Columns.Add(field, typeof(string));
    foreach (DataRow row in table.Rows)
     row[field] = row.IsNull(field + "_mod") ? Convert.ToString(row[field + "_ai"]) ?? "" : Convert.ToString(row[field + "_mod"]) ?? "";
   }
   table.AcceptChanges();
  }
  private static void WriteModifiedValue(SqliteCommand cmd, List<string> sets, string field, string finalValue, object? originalAi)
  {
   var original = originalAi is null || originalAi is DBNull ? "" : Convert.ToString(originalAi) ?? "";
   sets.Add("\"" + field + "_mod\"=@" + field + "_mod");
   cmd.Parameters.AddWithValue("@" + field + "_mod", finalValue == original ? DBNull.Value : finalValue);
  }
  private DataTable _master = new DataTable();
  private string _selectedPdfPath = "";
  private bool _previewExpanded = true;
  private bool _filesExpanded = true;

   private long? _detailId;
   private readonly Dictionary<long, string> _componentSearch = new();
  private int _previewRequest;
  private readonly string _previewHost = "qcs-msds-" + Guid.NewGuid().ToString("N") + ".example";
   private bool _editing;
   private bool _restoringSelection;
   private DataTable? _detailTable;
   private long? _editingId;
   private DataRowView? _lockedMasterRow;
  private readonly bool _readOnly;

  public MsdsManagementView() : this(false) { }

  public MsdsManagementView(bool readOnly)
  {
      _readOnly = readOnly;
   InitializeComponent();
      if (_readOnly)
      {
          ScreenTitle.Text = "MSDS 조회";
       EditButton.Visibility = System.Windows.Visibility.Collapsed;
          DeleteButton.Visibility = System.Windows.Visibility.Collapsed;
          AddDetailButton.Visibility = System.Windows.Visibility.Collapsed;
          RemoveDetailButton.Visibility = System.Windows.Visibility.Collapsed;
      }
   Loaded += (_, __) => { UpdateAdaptiveScale(); RefreshData(); };
   SizeChanged += (_, __) => UpdateAdaptiveScale();
  }
  private void MaterialFilter_Checked(object sender, RoutedEventArgs e)
  {
   if (!IsLoaded || _editing || _master.Columns.Count == 0 || SearchText == null) return;
   try { ApplyFilter(); }
   catch (FormatException ex) { PublishStatus("검색 조건 오류: " + ex.Message); }
  }
  private IEnumerable<TextBox> BasicTextBoxes() => DescendantTextBoxes(BasicFields);
  private static IEnumerable<TextBox> DescendantTextBoxes(System.Windows.DependencyObject root)
  {
   for (int i=0;i<System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);i++)
   {
    var child=System.Windows.Media.VisualTreeHelper.GetChild(root,i);
    if (child is TextBox box) yield return box;
    else foreach(var nested in DescendantTextBoxes(child)) yield return nested;
   }
  }
  private double _currentUiScale = 1.0;
  private void UpdateAdaptiveScale()
  {
   if (ManagementRoot == null || ActualWidth <= 0 || ActualHeight <= 0) return;
   double scale = Math.Min(1.0, Math.Min(ActualWidth / 1550.0, ActualHeight / 850.0));
   scale = Math.Max(0.70, scale);
   if (Math.Abs(scale - _currentUiScale) < 0.015) return;
   _currentUiScale = scale;
   ManagementRoot.LayoutTransform = new System.Windows.Media.ScaleTransform(scale, scale);
  }
  private void DateField_SelectionChanged(object sender, SelectionChangedEventArgs e)
  {
   if (DateFrom == null || DateTo == null || DateField == null) return;
   if (DateField.SelectedIndex == 0) { DateFrom.SelectedDate = null; DateTo.SelectedDate = null; }
   else { DateFrom.SelectedDate ??= DateTime.Today; DateTo.SelectedDate ??= DateTime.Today; }
  }
  private void ResetSearch_Click(object sender, RoutedEventArgs e)
  {
   if (_editing) return;
   if (!ConfirmDiscard()) return;
   if (TypeAll != null) TypeAll.IsChecked = true;
   if (DateField != null) DateField.SelectedIndex = 0;
   if (DateFrom != null) DateFrom.SelectedDate = null;
   if (DateTo != null) DateTo.SelectedDate = null;
   if (SearchText != null) SearchText.Clear();
   if (LatestOnly != null) LatestOnly.IsChecked = true;
   RefreshData();
  }
  private string? ResolveDateColumn()
  {
   if (DateField.SelectedIndex <= 0) return null;
   string[] candidates = DateField.SelectedIndex switch
   {
    1 => new[] { "msds_revision_date" },
    2 => new[] { "msds_created_at", "msds_registered_at", "msds_upload_date", "msds_uploaded_at", "msds_created_date", "msds_reg_date" },
    3 => new[] { "msds_updated_at", "msds_modified_at", "msds_modified_date", "msds_update_date" },
    _ => Array.Empty<string>()
   };
   string? column = candidates.FirstOrDefault(_master.Columns.Contains);
   if (column == null) throw new InvalidOperationException($"{((ComboBoxItem)DateField.SelectedItem).Content} 컬럼을 현재 MSDS DB에서 확인할 수 없습니다. DB 스키마 확인이 필요합니다.");
   return column;
  }
  private static bool DateMatches(string raw, DateTime? from, DateTime? to)
  {
   if (string.IsNullOrWhiteSpace(raw)) return false;
   if (!DateTime.TryParse(raw, CultureInfo.CurrentCulture, DateTimeStyles.None, out var date) &&
       !DateTime.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return false;
   return (!from.HasValue || date.Date >= from.Value.Date) && (!to.HasValue || date.Date <= to.Value.Date);
  }
  private static string Value(DataRowView row, string key) => row.Row.Table.Columns.Contains(key) ? Convert.ToString(row[key]) ?? "" : "";
   private void PublishStatus(string message)
   {
    if (Window.GetWindow(this) is MainWindow main) main.SetRunStatus(message);
   }
   private void Search_Click(object sender, RoutedEventArgs e) { if (_editing) return; if (ConfirmDiscard()) RefreshData(); }
   private void Search_KeyDown(object sender, KeyEventArgs e)
   {
    if (e.Key == Key.Enter) { if (!_editing && ConfirmDiscard()) RefreshData(); e.Handled = true; }
   }
   // Same expression semantics as UserManagementView: implicit AND, &, |, AND, OR, parentheses.
   private sealed class SearchParser
   {
    private readonly List<string> _tokens;
    private readonly Func<string, bool> _matches;
    private int _pos;
    public SearchParser(string query, Func<string, bool> matches)
    {
     _tokens = Regex.Matches(query, @"\(|\)|\&|\||[^\s()&|]+").Select(m => m.Value).ToList();
     _matches = matches;
    }
    private string? Peek() => _pos < _tokens.Count ? _tokens[_pos] : null;
    private bool Is(string value) => string.Equals(Peek(), value, StringComparison.OrdinalIgnoreCase);
    private bool Take(string value) { if (!Is(value)) return false; _pos++; return true; }
    public bool Evaluate()
    {
     if (_tokens.Count == 0) return true;
     bool result = ParseOr();
     if (Peek() != null) throw new FormatException("검색 연산자 또는 괄호를 확인해 주세요.");
     return result;
    }
    private bool ParseOr()
    {
     bool result = ParseAnd();
     while (Take("OR") || Take("|")) { bool right = ParseAnd(); result = result || right; }
     return result;
    }
    private bool ParseAnd()
    {
     bool result = ParseAtom();
     while (Peek() != null && !Is(")") && !Is("OR") && !Is("|"))
     { Take("AND"); Take("&"); bool right = ParseAtom(); result = result && right; }
     return result;
    }
    private bool ParseAtom()
    {
     if (Take("(")) { bool result = ParseOr(); if (!Take(")")) throw new FormatException("닫는 괄호 ')'가 없습니다."); return result; }
     var term = Peek();
     if (term == null || Is(")") || Is("AND") || Is("OR") || Is("&") || Is("|")) throw new FormatException("검색어 또는 괄호가 필요합니다.");
     _pos++; return _matches(term);
    }
   }
   private bool Matches(DataRowView row, string term)
   {
    string[] fields = { "msds_msds_id", "msds_graco_code", "msds_product_name", "msds_supplier_name" };
    if (fields.Any(f => Value(row, f).Contains(term, StringComparison.OrdinalIgnoreCase))) return true;
    return long.TryParse(Value(row, "msds_msds_id"), out long id) &&
     _componentSearch.TryGetValue(id, out string? content) && content.Contains(term, StringComparison.OrdinalIgnoreCase);
   }
   private void ApplyFilter()
   {
    if (_master.Columns.Count == 0) return;
    string query = SearchText.Text.Trim();
    _ = new SearchParser(query, _ => false).Evaluate();
    string? dateColumn = ResolveDateColumn();
    DateTime? from = DateFrom.SelectedDate, to = DateTo.SelectedDate;
    if (dateColumn != null && from.HasValue && to.HasValue && from > to) throw new FormatException("시작일은 종료일보다 늦을 수 없습니다.");
    var matched = _master.DefaultView.Cast<DataRowView>().Where(row =>
     (dateColumn == null || (!from.HasValue && !to.HasValue) || DateMatches(Value(row, dateColumn), from, to)) &&
     (LatestOnly.IsChecked != true || IsLatest(row)) &&
     (TypeAll.IsChecked == true || (TypeFg.IsChecked == true && Value(row,"msds_material_type").Equals("FG", StringComparison.OrdinalIgnoreCase)) || (TypeRm.IsChecked == true && Value(row,"msds_material_type").Equals("RM", StringComparison.OrdinalIgnoreCase))) &&
     new SearchParser(query, term => Matches(row, term)).Evaluate()).ToList();
    // DataView.RowFilter cannot express multi-table AND/OR reliably; retain the complete master table.
    MasterGrid.ItemsSource = matched;
    MasterGrid.SelectedItems.Clear();
    ClearDetails();
    UpdateSelectionUi();
   }
   private void UpdateSelectionUi()
   {
    if (MasterGrid == null || CountText == null || DeleteButton == null) return;
    int shown = MasterGrid.ItemsSource is System.Collections.ICollection rows ? rows.Count : 0;
    int selected = MasterGrid.SelectedItems.Count;
    CountText.Text = $"조회 {shown}건 / 전체 {_master.Rows.Count}건 / 선택 {selected}건";
    DeleteButton.IsEnabled = !_readOnly && !_editing && selected > 0 &&
     MasterGrid.SelectedItems.Cast<DataRowView>().All(row => Equals(row["LedgerConfirmed"], false));
    if (EditButton != null) EditButton.IsEnabled = !_editing && selected == 1 && MasterGrid.SelectedItem is DataRowView selectedRow && !Equals(selectedRow["LedgerConfirmed"], true);
   }
  private static DataTable ReadTable(SqliteConnection connection, string sql, long? id = null)
  {
   using var cmd = connection.CreateCommand(); cmd.CommandText=sql;
   if (id.HasValue) cmd.Parameters.AddWithValue("$id", id.Value);
   using var reader=cmd.ExecuteReader(); var result=new DataTable();
   for(int i=0;i<reader.FieldCount;i++) result.Columns.Add(reader.GetName(i), typeof(string));
   while(reader.Read()) { var row=result.NewRow(); for(int i=0;i<reader.FieldCount;i++) row[i]=reader.IsDBNull(i)?DBNull.Value:Convert.ToString(reader.GetValue(i))??""; result.Rows.Add(row); }
   return result;
  }
  private static SqliteConnection OpenReadOnly()
  {
   string dbPath=DatabaseManager.GetDbPath("msds");
   if(string.IsNullOrWhiteSpace(dbPath)||!File.Exists(dbPath)) throw new FileNotFoundException("QCS DB 파일이 존재하지 않습니다. DB 연결 상태를 확인하세요.",dbPath);
   var builder=new SqliteConnectionStringBuilder { DataSource=dbPath,Mode=SqliteOpenMode.ReadOnly,DefaultTimeout=10,Pooling=true };
   var connection=new SqliteConnection(builder.ToString()); connection.Open(); return connection;
  }
  private void RefreshData()
  {
   if (_editing) return;
   try
   {
    using var connection=OpenReadOnly();
    _master=ReadTable(connection,"SELECT * FROM msds_mstr ORDER BY msds_msds_id DESC");
    AddEffectiveColumns(_master, BasicAiFields);
    PopulateLedgerStatus(connection);
    _componentSearch.Clear();
    var components = ReadTable(connection, "SELECT msds_comp_parent_msds_id, msds_comp_name, msds_comp_cas_no FROM msds_comp_dtl");
    foreach (DataRow component in components.Rows)
    {
     if (!long.TryParse(Convert.ToString(component["msds_comp_parent_msds_id"]), out long parentId)) continue;
     string entry = (Convert.ToString(component["msds_comp_name"]) ?? "") + " " + (Convert.ToString(component["msds_comp_cas_no"]) ?? "");
     _componentSearch[parentId] = (_componentSearch.TryGetValue(parentId, out string? existing) ? existing + " " : "") + entry;
    }
    DetailGrid.ItemsSource=null;
    ClearDetails(); ApplyFilter();
    StatusText.Text=$"DB: {DatabaseManager.GetDbPath("msds")} | 마지막 조회: {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
    PublishStatus($"MSDS 조회 완료: {CountText.Text}");
   }
   catch(FormatException ex) { PublishStatus("MSDS 검색식 오류: " + ex.Message); MessageBox.Show(ex.Message,"검색식 오류",MessageBoxButton.OK,MessageBoxImage.Warning); }
   catch(Exception ex) { StatusText.Text="DB 조회 실패: "+ex.Message; PublishStatus("MSDS 조회 실패: " + ex.Message); QhsErrorDialog.Show(ex.Message,"MSDS DB 조회 오류", screen: "MSDS 관리"); }
  }
   private void ClearDetails()
  {
   if (_editing) return;
    _detailId = null;
    _detailTable=null; QueueAnalysisReviewRefresh();
   foreach(var box in BasicTextBoxes())
    if (box.Tag is string) box.Text="";
   IsLatestCombo.SelectedIndex = -1;
   GhsPictogramBox.Clear();
   DetailGrid.ItemsSource=null; DetailCount.Text="구성성분 (0건)";
   _selectedPdfPath=""; PdfFileName.Text="선택된 PDF 없음";
   _previewRequest++;
   if(PdfBrowser.CoreWebView2 != null) PdfBrowser.CoreWebView2.Navigate("about:blank");
   PreviewFallback.Visibility=Visibility.Visible;
   PreviewMessage.Text="MSDS를 선택하세요.";
  }
  // 수정 중에는 목록의 다른 행을 선택할 수 없지만 스크롤은 유지한다.
  private void MasterGrid_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
  {
    if (!_editing) return;
    System.Windows.DependencyObject? node = e.OriginalSource as System.Windows.DependencyObject;
    while (node != null && node is not System.Windows.Controls.DataGridRow && node != MasterGrid)
      node = VisualTreeHelper.GetParent(node);
    if (node is System.Windows.Controls.DataGridRow row && !ReferenceEquals(row.Item, _lockedMasterRow)) e.Handled = true;
  }
  private void MasterGrid_PreviewKeyDown(object sender, KeyEventArgs e)
  {
    if (!_editing) return;
    if (e.Key == Key.Up || e.Key == Key.Down || e.Key == Key.Home || e.Key == Key.End ||
        e.Key == Key.PageUp || e.Key == Key.PageDown || e.Key == Key.Space ||
        (e.Key == Key.A && (Keyboard.Modifiers & ModifierKeys.Control) != 0)) e.Handled = true;
  }
  private void MasterGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
  {
    if (!ReferenceEquals(e.OriginalSource, MasterGrid)) return;
    if (_editing && !_restoringSelection)
    {
      if (MasterGrid.SelectedItems.Count != 1 || !ReferenceEquals(MasterGrid.SelectedItem, _lockedMasterRow))
      {
        _restoringSelection = true;
        try { MasterGrid.SelectedItems.Clear(); if (_lockedMasterRow != null) MasterGrid.SelectedItem = _lockedMasterRow; }
        finally { _restoringSelection = false; }
      }
      return;
    }
   QueueAnalysisReviewRefresh();
   UpdateSelectionUi();
   if(MasterGrid.SelectedItem is not DataRowView row || !long.TryParse(Value(row,"msds_msds_id"),out long id)) { ClearDetails(); return; }
   if (_detailId == id) return;
   _detailId = id;
   foreach(var box in BasicTextBoxes())
    if(box.Tag is string key) box.Text=key=="msds_is_latest" ? (IsLatest(row)?"예":"아니오") : key=="msds_material_type" ? (Value(row,key)=="RM" ? "원료(RM)" : Value(row,key)=="FG" ? "제품(FG)" : Value(row,key)) : Value(row,key);
   IsLatestCombo.SelectedIndex = IsLatest(row) ? 0 : 1;
   GhsPictogramBox.Clear();
   _selectedPdfPath=Value(row,"msds_file_path");
   PdfFileName.Text=Value(row,"msds_file_name");
   LoadPreview();
   try
   {
    using var connection=OpenReadOnly();
    var detail=ReadTable(connection,"SELECT * FROM msds_comp_dtl WHERE msds_comp_parent_msds_id = $id ORDER BY msds_comp_sort_order, msds_comp_msds_id",id);
    AddEffectiveColumns(detail, ComponentAiFields);
    _detailTable=detail; detail.AcceptChanges(); DetailGrid.ItemsSource=detail.DefaultView; DetailCount.Text=$"구성성분 ({detail.Rows.Count}건) — MSDS ID: {id}";
    try { GhsPictogramBox.Text = MsdsStoredAnalysisReader.ReadGhsPictograms(connection, id); }
    catch (SqliteException ex) { PublishStatus("GHS 그림문자 조회 실패: " + DatabaseManager.FormatDbError(ex)); }
   }
   catch(Exception ex) { _detailId=null; _detailTable=null; DetailGrid.ItemsSource=null; DetailCount.Text="구성성분 조회 실패"; StatusText.Text="구성성분 조회 실패: "+DatabaseManager.FormatDbError(ex); }
  }
  private TextBox[] ReferenceBoxes => new[] { HumanReferenceBox, AccidentReferenceBox, RestrictReferenceBox, PriorityReferenceBox, PersistReferenceBox, EmissionReferenceBox };
  private void DetailGrid_SelectionChanged(object sender, SelectionChangedEventArgs e) => LoadCasReferences();
  private void DetailGrid_CurrentCellChanged(object? sender, EventArgs e) => LoadCasReferences();
  private void LoadCasReferences()
  {
   foreach (var box in ReferenceBoxes) box.Clear();
   // CellOrRowHeader 모드에서는 SelectedItem이 null이어도 CurrentCell.Item은 선택된 성분입니다.
   var component = DetailGrid.CurrentCell.Item as DataRowView
    ?? DetailGrid.SelectedItem as DataRowView
    ?? DetailGrid.SelectedCells.Select(cell => cell.Item).OfType<DataRowView>().FirstOrDefault();
   if (component == null) { CasReferenceStatus.Text = "  ·  구성성분 행을 선택하세요"; return; }
   string cas = CasReferenceLookup.Key(Value(component, "msds_comp_cas_no"));
   if (cas.Length == 0)
   { CasReferenceStatus.Text = "  ·  유효한 CAS 번호가 없습니다"; return; }
   CasReferenceStatus.Text = "  ·  CAS " + cas + " 조회 중";
   try
   {
    var builder = new SqliteConnectionStringBuilder { DataSource = DatabaseManager.GetDbPath("reference"), Mode = SqliteOpenMode.ReadOnly, Pooling = true };
    using var conn = new SqliteConnection(builder.ToString()); conn.Open();
    var found = CasReferenceLookup.Read(conn, [cas]).GetValueOrDefault(cas) ?? new();
    for (int i = 0; i < CasReferenceLookup.Types.Length; i++)
     ReferenceBoxes[i].Text = found.TryGetValue(CasReferenceLookup.Types[i], out string? value)
      ? (string.IsNullOrWhiteSpace(value) ? "(참조자료 값 없음)" : value) : "(일치 자료 없음)";
    CasReferenceStatus.Text = $"  ·  CAS {cas} / 일치 유형 {found.Count}건";
   }
   catch (Exception ex)
   {
    CasReferenceStatus.Text = "  ·  조회 오류: " + ex.Message;
    PublishStatus("CAS 참조정보 조회 실패: " + ex.Message);
   }
  }
  private async void LoadPreview()
  {
   int request = ++_previewRequest;
   PreviewFallback.Visibility=Visibility.Visible;
   if(string.IsNullOrWhiteSpace(_selectedPdfPath)||!File.Exists(_selectedPdfPath))
   { PreviewMessage.Text="PDF 파일을 찾을 수 없습니다."; if(PdfBrowser.CoreWebView2 != null) PdfBrowser.CoreWebView2.Navigate("about:blank"); return; }
   PreviewMessage.Text="PDF 원문을 불러오는 중입니다.";
   if(!_previewExpanded) return;
   try
   {
    await PdfBrowser.EnsureCoreWebView2Async();
    if(request != _previewRequest || !_previewExpanded) return;
    string fullPath = Path.GetFullPath(_selectedPdfPath);
    var uri = new Uri(fullPath);
    if (uri.IsUnc)
    {
     // 기존 공유폴더 경로 처리 유지.
     PdfBrowser.CoreWebView2.Navigate(uri.AbsoluteUri);
    }
    else
    {
     // 로컬/OneDrive 한글 경로를 file URI 대신 가상 HTTPS 주소로 제공.
     string folder = Path.GetDirectoryName(fullPath) ?? throw new IOException("PDF 폴더를 확인할 수 없습니다.");
     PdfBrowser.CoreWebView2.SetVirtualHostNameToFolderMapping(_previewHost, folder,
      Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Deny);
     PdfBrowser.CoreWebView2.Navigate("https://" + _previewHost + "/" + Uri.EscapeDataString(Path.GetFileName(fullPath)));
    }
    PreviewFallback.Visibility=Visibility.Collapsed;
   }
   catch(Exception ex) { PreviewMessage.Text="PDF 미리보기 오류: " + ex.Message; PreviewFallback.Visibility=Visibility.Visible; }
  }
   // 접기 전에 사용자가 조절한 실제 너비를 저장하고, 펼칠 때 복원한다.
   // Star 비율을 축소된 영역에 재적용하면 0에 가까운 폭이 되는 현상을 방지한다.
   private double _savedFilesWidth;
   private double _savedPreviewWidth;

   private void TogglePreview_Click(object sender, RoutedEventArgs e)
   {
    var columns = WorkspaceGrid.ColumnDefinitions;
    if (_previewExpanded)
    {
     _savedPreviewWidth = Math.Max(0, columns[4].ActualWidth);
     _previewExpanded = false;
     PreviewPanel.Visibility = Visibility.Collapsed;
     RightSplitter.Visibility = Visibility.Collapsed;
     columns[4].Width = new GridLength(0);
     columns[3].Width = new GridLength(0);
    }
    else
    {
     _previewExpanded = true;
     columns[3].Width = new GridLength(6);
     double available = Math.Max(0, WorkspaceGrid.ActualWidth - 12);
     double target = _savedPreviewWidth > 100 ? _savedPreviewWidth : available * 0.30;
     columns[4].Width = new GridLength(Math.Min(target, available * 0.65));
     PreviewPanel.Visibility = Visibility.Visible;
     RightSplitter.Visibility = Visibility.Visible;
     LoadPreview();
    }
    TogglePreviewButton.Content = _previewExpanded ? "▣  원문 접기" : "▣  원문 보기";
    PublishStatus(_previewExpanded ? "PDF 원문 표시" : "PDF 원문 감춤");
   }

   private void ToggleFiles_Click(object sender, RoutedEventArgs e)
   {
    var columns = WorkspaceGrid.ColumnDefinitions;
    if (_filesExpanded)
    {
     _savedFilesWidth = Math.Max(0, columns[0].ActualWidth);
     _filesExpanded = false;
     FilesPanel.Visibility = Visibility.Collapsed;
     LeftSplitter.Visibility = Visibility.Collapsed;
     columns[0].Width = new GridLength(0);
     columns[1].Width = new GridLength(0);
    }
    else
    {
     _filesExpanded = true;
     columns[1].Width = new GridLength(6);
     double available = Math.Max(0, WorkspaceGrid.ActualWidth - 12);
     double target = _savedFilesWidth > 100 ? _savedFilesWidth : available * 0.25;
     columns[0].Width = new GridLength(Math.Min(target, available * 0.65));
     FilesPanel.Visibility = Visibility.Visible;
     LeftSplitter.Visibility = Visibility.Visible;
    }
    ToggleFilesButton.Content = _filesExpanded ? "☰  목록 접기" : "☰  MSDS 목록";
    PublishStatus(_filesExpanded ? "MSDS 목록 펼침" : "MSDS 목록 접음");
   }
   private bool ConfirmDiscard()
   {
     if (!_editing) return true;
     if (MessageBox.Show("저장하지 않은 변경사항을 취소하시겠습니까?", "MSDS 수정 취소", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return false;
     ExitEditMode();
     return true;
   }
   private void SetEditMode(bool enabled)
   {
     _editing = enabled;
     IsLatestCombo.IsEnabled = enabled;
   _analysisReview?.SetEditMode(_editing && !_readOnly);
     QueueAnalysisReviewRefresh();
     EditButton.Visibility = enabled || _readOnly ? Visibility.Collapsed : Visibility.Visible;
     SaveEditButton.Visibility = CancelEditButton.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
     AddDetailButton.IsEnabled = RemoveDetailButton.IsEnabled = enabled;
     DetailGrid.IsReadOnly = !enabled;
     IngredientNameColumn.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
     DetailGrid.CanUserAddRows = false;
     DetailGrid.CanUserDeleteRows = false;
     foreach (var box in BasicTextBoxes())
       if (box.Tag is string key)
         box.IsReadOnly = !enabled || key == "msds_msds_id" || key == "msds_file_name" || key == "msds_material_type";
     SearchText.IsEnabled = LatestOnly.IsEnabled = SearchButton.IsEnabled = !enabled;
     TypeAll.IsEnabled = TypeFg.IsEnabled = TypeRm.IsEnabled = !enabled;
     DateField.IsEnabled = DateFrom.IsEnabled = DateTo.IsEnabled = !enabled;
     var normalBg = (SolidColorBrush)new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString("#EAF3FF"));
     var editableBg = (SolidColorBrush)new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString("#FFFFFF"));
     foreach (var box in BasicTextBoxes())
       if (box.Tag is string key)
       {
         bool locked = key == "msds_msds_id" || key == "msds_file_name" || key == "msds_material_type";
         box.Background = enabled && !locked ? editableBg : normalBg;
         box.Foreground = enabled && !locked ? System.Windows.Media.Brushes.Black : new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString("#1E3A5F"));
         box.BorderBrush = enabled && !locked ? new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString("#8DB4E8")) : new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString("#CED8E5"));
       }
     DetailGrid.RowBackground = new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString(enabled ? "#FFFFFF" : "#F0F6FF"));
     DetailGrid.AlternatingRowBackground = new SolidColorBrush((System.Windows.Media.Color)ColorConverter.ConvertFromString(enabled ? "#F7FAFE" : "#EAF3FF"));
     UpdateSelectionUi();
   }
   private void ExitEditMode()
   {
     _editingId = null;
     _lockedMasterRow = null;
     SetEditMode(false);
   }
   private void Edit_Click(object sender, RoutedEventArgs e)
   {
      if (_readOnly) return;

     if (_detailId == null || MasterGrid.SelectedItems.Count != 1) { PublishStatus("수정할 MSDS 한 건을 선택하세요."); return; }
     try
     {
      using var db = OpenReadOnly();
      if (IsLedgerConfirmed(db, _detailId.Value))
      {
       RefreshData();
       PublishStatus("대장에 확정된 MSDS는 수정할 수 없습니다.");
       return;
      }
     }
     catch (Exception ex)
     {
      PublishStatus("대장 개정 상태를 조회할 수 없습니다: " + ex.Message);
      return;
     }
     _editingId = _detailId;
     _lockedMasterRow = MasterGrid.SelectedItem as DataRowView;
     _detailTable?.AcceptChanges();
     SetEditMode(true);
     PublishStatus($"MSDS ID {_editingId}: 수정 모드");
   }
   private void CancelEdit_Click(object sender, RoutedEventArgs e)
   {
     if (!ConfirmDiscard()) return;
     var id = _detailId;
     ExitEditMode();
     _detailId = null;
     foreach (var box in BasicTextBoxes()) box.Text = "";
     if (MasterGrid.SelectedItem is DataRowView row) MasterGrid_SelectionChanged(MasterGrid, new SelectionChangedEventArgs(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new System.Collections.ArrayList(), new System.Collections.ArrayList()));
     PublishStatus($"MSDS ID {id}: 수정 취소");
   }
   private void AddDetail_Click(object sender, RoutedEventArgs e)
   {
      if (_readOnly) return;

     if (!_editing || _detailTable == null) return;
     DetailGrid.CommitEdit(DataGridEditingUnit.Cell, true);
     DetailGrid.CommitEdit(DataGridEditingUnit.Row, true);
     var row = _detailTable.NewRow();
     if (_detailTable.Columns.Contains("msds_comp_parent_msds_id")) row["msds_comp_parent_msds_id"] = _editingId!.Value.ToString();
     if (_detailTable.Columns.Contains("msds_comp_sort_order")) row["msds_comp_sort_order"] = (_detailTable.Rows.Count + 1).ToString();
     _detailTable.Rows.Add(row);
     DetailGrid.SelectedItem = _detailTable.DefaultView[_detailTable.DefaultView.Count - 1];
     DetailGrid.ScrollIntoView(DetailGrid.SelectedItem);
     DetailCount.Text = $"구성성분 ({_detailTable.DefaultView.Count}건) — MSDS ID: {_editingId}";
   }
   private void RemoveDetail_Click(object sender, RoutedEventArgs e)
   {
      if (_readOnly) return;

     if (!_editing || _detailTable == null) return;
     DetailGrid.CommitEdit(DataGridEditingUnit.Cell, true);
     DetailGrid.CommitEdit(DataGridEditingUnit.Row, true);
     var selected = DetailGrid.SelectedCells.Select(c => c.Item).Concat(DetailGrid.SelectedItems.Cast<object>()).OfType<DataRowView>().Distinct().ToList();
     if (selected.Count == 0) { PublishStatus("삭제할 구성성분 행을 선택하세요."); return; }
     foreach (var row in selected) row.Row.Delete();
     DetailCount.Text = $"구성성분 ({_detailTable.DefaultView.Count}건) — MSDS ID: {_editingId}";
   }
   private void DetailGrid_PreviewKeyDown(object sender, KeyEventArgs e)
   {
     if (e.Key != Key.V || (Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
     if (!_editing || _detailTable == null) { e.Handled = true; return; }
     e.Handled = true;
     DetailGrid.CommitEdit(DataGridEditingUnit.Cell, true);
     DetailGrid.CommitEdit(DataGridEditingUnit.Row, true);
     string content = Clipboard.ContainsText() ? Clipboard.GetText() : "";
     if (Clipboard.ContainsData(DataFormats.Html))
     {
       var html = Clipboard.GetData(DataFormats.Html) as string;
       if (!string.IsNullOrWhiteSpace(html))
       {
         var rows = Regex.Matches(html, @"<tr\b[^>]*>(.*?)</tr>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
         var parsed = new List<string>();
         foreach (Match tr in rows)
         {
           var cells = Regex.Matches(tr.Groups[1].Value, @"<t[dh]\b[^>]*>(.*?)</t[dh]>", RegexOptions.IgnoreCase | RegexOptions.Singleline);
           if (cells.Count == 0) continue;
           parsed.Add(string.Join("\t", cells.Cast<Match>().Select(m => System.Net.WebUtility.HtmlDecode(Regex.Replace(m.Groups[1].Value, @"<[^>]+>", "")).Trim())));
         }
         if (parsed.Count > 0) content = string.Join("\n", parsed);
       }
     }
     if (string.IsNullOrWhiteSpace(content)) return;
     var lines = content.Replace("\r\n", "\n").Replace('\r','\n').TrimEnd('\n').Split('\n');
     var columns = DetailGrid.Columns.OrderBy(c => c.DisplayIndex).OfType<DataGridBoundColumn>().ToList();
     var startColumn = DetailGrid.CurrentCell.Column == null ? 0 : DetailGrid.CurrentCell.Column.DisplayIndex;
     int startRow = DetailGrid.SelectedIndex;
     if (startRow < 0 && DetailGrid.CurrentItem != null) startRow = DetailGrid.Items.IndexOf(DetailGrid.CurrentItem);
     if (startRow < 0) startRow = _detailTable.DefaultView.Count;
     for (int i=0;i<lines.Length;i++)
     {
       var cells=lines[i].Split('\t');
       while (_detailTable.DefaultView.Count <= startRow+i)
       {
         var row=_detailTable.NewRow();
         if (_detailTable.Columns.Contains("msds_comp_parent_msds_id")) row["msds_comp_parent_msds_id"]=_editingId!.Value.ToString();
         if (_detailTable.Columns.Contains("msds_comp_sort_order")) row["msds_comp_sort_order"]=(_detailTable.Rows.Count+1).ToString();
         _detailTable.Rows.Add(row);
       }
       var target=_detailTable.DefaultView[startRow+i];
       for(int j=0;j<cells.Length && startColumn+j<columns.Count;j++)
       {
         if (columns[startColumn+j].Binding is Binding binding && binding.Path?.Path is string path)
         {
           var key=path.Trim('[',']');
           if (_detailTable.Columns.Contains(key)) target[key]=cells[j];
         }
       }
     }
     DetailCount.Text=$"구성성분 ({_detailTable.DefaultView.Count}건) — MSDS ID: {_editingId}";
   }
   private static HashSet<string> GetDbColumns(SqliteConnection conn, string table)
   {
     using var cmd=conn.CreateCommand(); cmd.CommandText=$"PRAGMA table_info({table})";
     using var reader=cmd.ExecuteReader(); var cols=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
     while(reader.Read()) cols.Add(reader.GetString(1));
     return cols;
   }
   private static Dictionary<string, object?> ReadAuditMaster(SqliteConnection conn, SqliteTransaction tx, long id)
   {
    using var cmd=conn.CreateCommand();cmd.Transaction=tx;
    cmd.CommandText="SELECT * FROM msds_mstr WHERE msds_msds_id=$id";cmd.Parameters.AddWithValue("$id",id);
    using var reader=cmd.ExecuteReader();
    var data=new Dictionary<string,object?>(StringComparer.OrdinalIgnoreCase);
    if(reader.Read())for(int i=0;i<reader.FieldCount;i++)data[reader.GetName(i)]=reader.IsDBNull(i)?null:reader.GetValue(i);
    return data;
   }
   private static Dictionary<long, Dictionary<string,object?>> ReadAuditComponents(SqliteConnection conn, SqliteTransaction tx, long id)
   {
    using var cmd=conn.CreateCommand();cmd.Transaction=tx;
    cmd.CommandText="SELECT * FROM msds_comp_dtl WHERE msds_comp_parent_msds_id=$id";cmd.Parameters.AddWithValue("$id",id);
    using var reader=cmd.ExecuteReader();
    var rows=new Dictionary<long,Dictionary<string,object?>>();
    while(reader.Read())
    {
     var row=new Dictionary<string,object?>(StringComparer.OrdinalIgnoreCase);
     for(int i=0;i<reader.FieldCount;i++)row[reader.GetName(i)]=reader.IsDBNull(i)?null:reader.GetValue(i);
     rows[Convert.ToInt64(row["msds_comp_msds_id"])]=row;
    }
    return rows;
   }
   private static void AddAuditDiff(List<object> changes,string table,long recordId,Dictionary<string,object?> before,Dictionary<string,object?> after)
   {
    foreach(var key in before.Keys.Union(after.Keys))
    {
     before.TryGetValue(key,out var oldValue);after.TryGetValue(key,out var newValue);
     if(string.Equals(Convert.ToString(oldValue,CultureInfo.InvariantCulture),Convert.ToString(newValue,CultureInfo.InvariantCulture),StringComparison.Ordinal))continue;
     changes.Add(new { table,record_id=recordId,field=key,old=oldValue,@new=newValue });
    }
   }
   private void SaveEdit_Click(object sender, RoutedEventArgs e)
   {
      if (_readOnly) return;

     if (!_editing || !_editingId.HasValue || _detailTable == null) return;
     DetailGrid.CommitEdit(DataGridEditingUnit.Cell,true);
     DetailGrid.CommitEdit(DataGridEditingUnit.Row,true);
     if (MessageBox.Show("기본정보 및 구성성분 변경사항을 DB에 저장하시겠습니까?", "MSDS 수정 확인", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) { PublishStatus("MSDS 수정 저장 취소"); return; }
     long id=_editingId.Value;
     try
     {
       string dbPath=DatabaseManager.GetDbPath("msds");
       var builder=new SqliteConnectionStringBuilder { DataSource=dbPath, Mode=SqliteOpenMode.ReadWrite, DefaultTimeout=10, Pooling=false };
       using var conn=new SqliteConnection(builder.ToString()); conn.Open();
       using (var pragma=conn.CreateCommand()) { pragma.CommandText="PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;"; pragma.ExecuteNonQuery(); }
       string editingMaterialType = Convert.ToString((MasterGrid.SelectedItem as DataRowView)?["msds_material_type"]) ?? "FG";
       var pendingAuditRevision=MsdsDbRegistration.GetPendingRevisionForAudit(editingMaterialType);
       var masterColumns=GetDbColumns(conn,"msds_mstr");
       var detailColumns=GetDbColumns(conn,"msds_comp_dtl");
       MsdsLedgerConfirmLock.ThrowIfLocked();
       using var tx=conn.BeginTransaction();
       if (IsLedgerConfirmed(conn, id, tx)) throw new InvalidOperationException("대장에 확정된 MSDS는 저장할 수 없습니다.");
       var beforeMaster=ReadAuditMaster(conn,tx,id);
       var beforeComponents=ReadAuditComponents(conn,tx,id);
       // Never silently discard an editable value because a DB column is absent.
       var editableBoxes=BasicTextBoxes().Where(b=>b.Tag is string key && key!="msds_msds_id" && key!="msds_file_name" && key!="msds_material_type").ToList();
       var missingColumns=editableBoxes.Where(b=>b.Tag is string key && !masterColumns.Contains(key) && !(BasicAiFields.Contains(key) && masterColumns.Contains(key+"_ai") && masterColumns.Contains(key+"_mod"))).Select(b=>(string)b.Tag).Distinct().ToArray();
       if(missingColumns.Length>0) throw new InvalidOperationException("MSDS 기본정보 DB 필드 누락: "+string.Join(", ",missingColumns));
       var fields=editableBoxes;
       using (var cmd=conn.CreateCommand())
       {
         cmd.Transaction=tx;
         var sets=new List<string>();
         foreach(var box in fields)
         {
           string key=(string)box.Tag;
           if (BasicAiFields.Contains(key))
            WriteModifiedValue(cmd, sets, key, box.Text, beforeMaster.GetValueOrDefault(key + "_ai"));
           else
           {
            sets.Add($"\"{key}\"=@{key}");
            cmd.Parameters.AddWithValue("@"+key, key=="msds_is_latest" ? (box.Text.Trim()=="예" || box.Text.Trim().Equals("Y", StringComparison.OrdinalIgnoreCase) || box.Text.Trim()=="1" ? "Y":"N") : box.Text);
           }
         }
         string selectedLatest = (IsLatestCombo.SelectedItem as ComboBoxItem)?.Tag as string ?? (IsLatestCombo.SelectedIndex == 0 ? "Y" : "N");
         sets.Add("\"msds_is_latest\"=@msds_is_latest");
         cmd.Parameters.AddWithValue("@msds_is_latest", selectedLatest);
         if (sets.Count>0)
         {
           cmd.CommandText="UPDATE msds_mstr SET "+string.Join(",",sets)+" WHERE msds_msds_id=@id";
           cmd.Parameters.AddWithValue("@id",id);
           if(cmd.ExecuteNonQuery()!=1) throw new InvalidOperationException("MSDS 기본정보 저장 대상이 정확히 1건이 아닙니다.");
         }
         if (selectedLatest == "Y")
         {
           using var demote = conn.CreateCommand();
           demote.Transaction = tx;
           demote.CommandText = @"UPDATE msds_mstr SET msds_is_latest='N'
             WHERE msds_material_type=@mtype AND msds_graco_code=@gcode AND msds_msds_id<>@id AND COALESCE(msds_is_deleted,0)=0";
           demote.Parameters.AddWithValue("@mtype", beforeMaster.GetValueOrDefault("msds_material_type") ?? "");
           demote.Parameters.AddWithValue("@gcode", beforeMaster.GetValueOrDefault("msds_graco_code") ?? "");
           demote.Parameters.AddWithValue("@id", id);
           demote.ExecuteNonQuery();
         }
       }
       string pk="msds_comp_msds_id";
       if (!detailColumns.Contains(pk)) throw new InvalidOperationException("구성성분 고유 ID 컬럼을 확인할 수 없습니다.");
       foreach(DataRow row in _detailTable.Rows)
       {
         if(row.RowState==DataRowState.Unchanged) continue;
         using var cmd=conn.CreateCommand();cmd.Transaction=tx;
         if(row.RowState==DataRowState.Deleted)
         {
           cmd.CommandText=$"DELETE FROM msds_comp_dtl WHERE \"{pk}\"=@pk AND msds_comp_parent_msds_id=@parent";
           cmd.Parameters.AddWithValue("@pk",row[pk,DataRowVersion.Original]);cmd.Parameters.AddWithValue("@parent",id);
           if(cmd.ExecuteNonQuery()!=1) throw new InvalidOperationException("구성성분 삭제 대상이 변경되었습니다.");
           continue;
         }
         var visible=DetailGrid.Columns.OfType<DataGridBoundColumn>()
          .Select(c=>(c.Binding as Binding)?.Path?.Path?.Trim('[',']'))
          .OfType<string>().Where(c=>!string.IsNullOrWhiteSpace(c)).Distinct().ToList();
         var direct=visible.Where(c=>!ComponentAiFields.Contains(c) && detailColumns.Contains(c)).ToList();
         var aiFields=visible.Where(ComponentAiFields.Contains).ToList();
         if(row.RowState==DataRowState.Added)
         {
           var keys=direct.Concat(new[]{"msds_comp_parent_msds_id","msds_comp_sort_order"})
            .Concat(aiFields.Select(c=>c+"_mod")).Where(detailColumns.Contains).Distinct().ToList();
           cmd.CommandText="INSERT INTO msds_comp_dtl ("+string.Join(",",keys.Select(k=>"\""+k+"\""))+") VALUES ("+string.Join(",",keys.Select((k,i)=>"@p"+i))+")";
           for(int i=0;i<keys.Count;i++)
           {
            string key=keys[i];
            object value=key=="msds_comp_parent_msds_id" ? id : key.EndsWith("_mod",StringComparison.Ordinal)
             ? (string.IsNullOrEmpty(Convert.ToString(row[key[..^4]])) ? DBNull.Value : row[key[..^4]])
             : row[key] is DBNull ? DBNull.Value : row[key];
            cmd.Parameters.AddWithValue("@p"+i,value);
           }
         }
         else
         {
           var sets=new List<string>();
           int i=0;
           foreach(var key in direct)
           {
            sets.Add("\""+key+"\"=@p"+i);
            cmd.Parameters.AddWithValue("@p"+i,row[key]); i++;
           }
           foreach(var key in aiFields)
           {
            sets.Add("\""+key+"_mod\"=@p"+i);
            string original=Convert.ToString(row[key+"_ai"])??"";
            string edited=Convert.ToString(row[key])??"";
            cmd.Parameters.AddWithValue("@p"+i,edited==original ? DBNull.Value : edited); i++;
           }
           if(sets.Count==0) continue;
           cmd.CommandText="UPDATE msds_comp_dtl SET "+string.Join(",",sets)+" WHERE "+"\""+pk+"\"=@pk AND msds_comp_parent_msds_id=@parent";
           cmd.Parameters.AddWithValue("@pk",row[pk]);cmd.Parameters.AddWithValue("@parent",id);
         }
         if(cmd.ExecuteNonQuery()!=1) throw new InvalidOperationException("구성성분 저장 건수가 일치하지 않습니다.");
       }
       var afterMaster=ReadAuditMaster(conn,tx,id);
       var afterComponents=ReadAuditComponents(conn,tx,id);
       var changes=new List<object>();
       AddAuditDiff(changes,"msds_mstr",id,beforeMaster,afterMaster);
       foreach(var componentId in beforeComponents.Keys.Union(afterComponents.Keys))
       {
        beforeComponents.TryGetValue(componentId,out var oldRow);
        afterComponents.TryGetValue(componentId,out var newRow);
        AddAuditDiff(changes,"msds_comp_dtl",componentId,
          oldRow??new Dictionary<string,object?>(),newRow??new Dictionary<string,object?>());
       }
       if(changes.Count>0)
       {
        string nowStamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        if (masterColumns.Contains("msds_updated_at"))
        {
         using var updAt = conn.CreateCommand(); updAt.Transaction = tx;
         updAt.CommandText = "UPDATE msds_mstr SET msds_updated_at=$now WHERE msds_msds_id=$id";
         updAt.Parameters.AddWithValue("$now", nowStamp);
         updAt.Parameters.AddWithValue("$id", id);
         updAt.ExecuteNonQuery();
        }
        var required=new[]{"audit_log_msds_id","audit_log_product_name","audit_log_content","audit_log_user_id","audit_log_action","audit_log_datetime","audit_log_graco_code","audit_log_rev_no"};
        var auditCols=GetDbColumns(conn,"audit_log_hist");
        if(required.Any(k=>!auditCols.Contains(k)))throw new InvalidOperationException("Audit DB 스키마에 필요한 컬럼이 없습니다.");
        using var audit=conn.CreateCommand();audit.Transaction=tx;
        audit.CommandText=@"INSERT INTO audit_log_hist
         (audit_log_msds_id,audit_log_product_name,audit_log_content,audit_log_user_id,audit_log_action,audit_log_datetime,audit_log_graco_code,audit_log_rev_no)
         VALUES ($id,$name,$content,$user,'UPDATE',$date,$code,$rev) RETURNING audit_log_log_id";
        audit.Parameters.AddWithValue("$id",id);
        audit.Parameters.AddWithValue("$name",afterMaster.GetValueOrDefault("msds_product_name_mod")??afterMaster.GetValueOrDefault("msds_product_name_ai")??DBNull.Value);
        audit.Parameters.AddWithValue("$content",JsonSerializer.Serialize(new { registration_type="EDIT",changes }));
        var actor = QcsAuditLog.RequireActor(this);
        audit.Parameters.AddWithValue("$user",actor.WindowsId);
        audit.Parameters.AddWithValue("$date",nowStamp);
        audit.Parameters.AddWithValue("$code",afterMaster.GetValueOrDefault("msds_graco_code")??DBNull.Value);
        audit.Parameters.AddWithValue("$rev", pendingAuditRevision);
        long legacyLogId = Convert.ToInt64(audit.ExecuteScalar());
        QcsAuditLog.RecordCompletedChange(tx, actor, MainWindow.AuditProgram("MSDS 관리"), "MSDS_EDIT",
            Convert.ToString(afterMaster.GetValueOrDefault("msds_graco_code")), 1,
            new { legacyLogId, revision = pendingAuditRevision, changes });
       }
       tx.Commit();
       ExitEditMode();
       RefreshData();
       var matching=MasterGrid.Items.Cast<DataRowView>().FirstOrDefault(r=>Value(r,"msds_msds_id")==id.ToString());
       if(matching!=null) MasterGrid.SelectedItem=matching;
       PublishStatus($"MSDS ID {id}: 수정 저장 완료");
     }
     catch(Exception ex) { PublishStatus("MSDS 수정 저장 실패: "+ex.Message); QhsErrorDialog.Show(ex.Message,"MSDS 저장 오류", screen: "MSDS 관리"); }
   }

  private void OpenPdf_Click(object sender,RoutedEventArgs e)
  {
   if(string.IsNullOrWhiteSpace(_selectedPdfPath)||!File.Exists(_selectedPdfPath)) { QhsErrorDialog.Show("원본 PDF 파일을 찾을 수 없습니다.","PDF 열기", screen: "MSDS 관리"); return; }
   try { Process.Start(new ProcessStartInfo { FileName=_selectedPdfPath,UseShellExecute=true }); }
   catch(Exception ex) { QhsErrorDialog.Show(ex.Message,"PDF 열기 실패", screen: "MSDS 관리"); }
  }
  internal static void DeletePendingDocuments(SqliteConnection connection, SqliteTransaction transaction, long[] ids)
  {
   // A different PC may have confirmed the ledger while the selection or dialog was open.
   foreach (long id in ids)
    if (IsLedgerConfirmed(connection, id, transaction))
     throw new InvalidOperationException($"확정된 MSDS(ID {id})가 포함되어 있어 선택한 문서를 삭제하지 않았습니다.");

   string[] statements = {
    // 적용 이력은 독립 보존하고 삭제 대상 MSDS의 FK 연결만 해제한다.
    "UPDATE ai_apply_mstr SET ai_apply_msds_id=NULL WHERE ai_apply_msds_id=$id",
    "DELETE FROM reg_result_dtl WHERE reg_result_msds_id=$id",
    "DELETE FROM extract_result_dtl WHERE extract_result_msds_id=$id",
    "DELETE FROM msds_comp_dtl WHERE msds_comp_parent_msds_id=$id",
    "DELETE FROM msds_oper_dtl WHERE msds_oper_parent_msds_id=$id",
    "DELETE FROM msds_mstr WHERE msds_msds_id=$id"
   };
   foreach (long id in ids)
   {
    foreach (string sql in statements)
    {
     using var cmd = connection.CreateCommand();
     cmd.Transaction = transaction;
     cmd.CommandText = sql;
     cmd.Parameters.AddWithValue("$id", id);
     int count = cmd.ExecuteNonQuery();
     if (sql.StartsWith("DELETE FROM msds_mstr", StringComparison.Ordinal) && count != 1)
      throw new InvalidOperationException($"MSDS ID {id}: 삭제 대상이 없거나 이미 삭제되었습니다.");
    }
   }
  }

  private void DeleteSelected_Click(object sender, RoutedEventArgs e)
  {
    if (_readOnly || _editing) return;
    if (MasterGrid.SelectedItems.Cast<DataRowView>().Any(row => !Equals(row["LedgerConfirmed"], false)))
    { PublishStatus("대장에 확정된 MSDS는 삭제할 수 없습니다."); return; }
    var selected = MasterGrid.SelectedItems.Cast<DataRowView>()
     .Select(row => new { IdText = Value(row, "msds_msds_id"), Name = Value(row, "msds_file_name"), Code = Value(row, "msds_graco_code"), Path = Value(row, "msds_file_path") })
     .ToList();
    if (selected.Count == 0) { PublishStatus("삭제할 MSDS를 선택하세요."); return; }
    if (selected.Any(row => !long.TryParse(row.IdText, out _)))
    { PublishStatus("MSDS 삭제 제한: 유효하지 않은 ID가 있습니다."); return; }
    if (MessageBox.Show($"선택한 MSDS {selected.Count}건을 DB에서 영구 삭제하시겠습니까?\n\n" +
      "관련 구성성분·사용 및 보관 정보·규제·추출 결과도 삭제됩니다.\n" +
      "등록 PDF와 개정 이력, AI 교정학습·적용 이력은 보존합니다.",
      "MSDS 일괄 삭제 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
    { PublishStatus($"MSDS {selected.Count}건 삭제 취소"); return; }
    try
    {
     string dbPath = DatabaseManager.GetDbPath("msds");
     if (string.IsNullOrWhiteSpace(dbPath) || !File.Exists(dbPath)) throw new FileNotFoundException("DB 파일을 찾을 수 없습니다.", dbPath);
     var builder = new SqliteConnectionStringBuilder { DataSource = dbPath, Mode = SqliteOpenMode.ReadWrite, DefaultTimeout = 10, Pooling = false };
     using var connection = new SqliteConnection(builder.ToString());
     connection.Open();
     using (var pragma = connection.CreateCommand()) { pragma.CommandText = "PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;"; pragma.ExecuteNonQuery(); }
     MsdsLedgerConfirmLock.ThrowIfLocked();
     using (var transaction = connection.BeginTransaction())
     {
      DeletePendingDocuments(connection, transaction, selected.Select(row => long.Parse(row.IdText)).ToArray());
      QcsAuditLog.RecordChange(this, transaction, "MSDS 관리", "MSDS_DELETE",
          string.Join(", ", selected.Select(row => row.Code)), selected.Count,
          new { changes = selected.Select(row => new { target = row.Code, old = new { id = row.IdText, file = row.Name } }).ToArray() });
      transaction.Commit();
     }
     RefreshData();
     string message = $"MSDS {selected.Count}건 삭제 완료 (PDF 및 AI 교정 적용 이력 보존)";
     StatusText.Text = message;
     PublishStatus(message);
    }
    catch (Exception ex)
    {
     StatusText.Text = "DB 레코드 삭제 실패: " + ex.Message;
     PublishStatus("MSDS 삭제 실패: " + ex.Message);
     QhsErrorDialog.Show(ex.Message, "MSDS DB 삭제 오류", screen: "MSDS 관리");
    }
   }
 }
}
