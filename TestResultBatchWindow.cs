using Microsoft.Data.Sqlite;
using System.Data;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DataGrid = System.Windows.Controls.DataGrid;
using DataGridCell = System.Windows.Controls.DataGridCell;
using Button = System.Windows.Controls.Button;
using MessageBox = System.Windows.MessageBox;
using Clipboard = System.Windows.Clipboard;
using Orientation = System.Windows.Controls.Orientation;
using Window = System.Windows.Window;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using InputKey = System.Windows.Input.Key;

namespace QCS
{
    // Separate, self-contained bulk entry window. Never modifies the main grid's pending edits.
    internal sealed class TestResultBatchWindow : Window
    {
        private static readonly string[] Names = { "batch no", "no", "Characteristic", "First Value", "Last Value", "Lower Limit", "Upper Limit", "UoM", "part", "mfdate" };
        private static readonly string[] DbNames = { "qmir_batch", "qmir_no", "qmir_charac", "qmir_first_value", "qmir_last_value", "qmir_ltol", "qmir_utol", "qmir_uom", "qmir_part", "qmir_mf_date" };
        private readonly DataTable pending = CreateTable(true);
        private readonly DataTable results = CreateTable(true);
        private readonly DataGrid inputGrid = new DataGrid();
        private readonly DataGrid resultGrid = new DataGrid();
        private readonly TextBlock summary = new TextBlock();
        private readonly System.Windows.Controls.CheckBox overwriteMf = new System.Windows.Controls.CheckBox { Content = "mf date 덮어쓰기", IsChecked = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12,0,12,0) };
        private readonly TextBlock inputCount = new TextBlock();
        private int inserted, updated, unchanged;
        public bool SavedAnything { get; private set; }
        private static DataTable CreateTable(bool includeStatus)
        {
            var t = new DataTable();
            foreach (var n in Names) t.Columns.Add(n, typeof(string));
            if (includeStatus) { t.Columns.Add("처리", typeof(string)); t.Columns.Add("오류 사유", typeof(string)); }
            return t;
        }
        public TestResultBatchWindow()
        {
            Title = "Test Result 일괄 등록 / 수정";
            var wa = SystemParameters.WorkArea;
            Width = Math.Min(1360, Math.Max(820, wa.Width * 0.94));
            Height = Math.Min(850, Math.Max(520, wa.Height * 0.92));
            MinWidth = Math.Min(820, wa.Width * 0.85);
            MinHeight = Math.Min(520, wa.Height * 0.8);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            var root = new DockPanel { Margin = new Thickness(12) };
            Content = root;
            var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            var close = new Button { Content = "닫기", Width = 90, Height = 32 };
            close.Click += (s,e) => Close(); footer.Children.Add(close);
            DockPanel.SetDock(footer, Dock.Bottom); root.Children.Add(footer);
            var grid = new Grid(); grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(9) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.Children.Add(grid);
            var upper = new DockPanel(); Grid.SetRow(upper,0); grid.Children.Add(upper);
            var upperBar = new DockPanel { Margin = new Thickness(0,0,0,6) };
            DockPanel.SetDock(upperBar,Dock.Top); upper.Children.Add(upperBar);
            var save = new Button { Content = "DB 저장", Width = 100, Height = 32, FontWeight = FontWeights.SemiBold, Background = new SolidColorBrush(Color.FromRgb(45,101,204)), Foreground = Brushes.White };
            save.Click += (s,e) => SavePending(); DockPanel.SetDock(save,Dock.Right); upperBar.Children.Add(save);
            var importBtn = new Button { Content = "파일 불러오기", Width = 110, Height = 32, Margin = new Thickness(0,0,8,0) };
            importBtn.Click += (s,e) => ImportFile(); DockPanel.SetDock(importBtn,Dock.Right); upperBar.Children.Add(importBtn);
            var templateBtn = new Button { Content = "템플릿 열기", Width = 100, Height = 32, Margin = new Thickness(0,0,8,0) };
            templateBtn.Click += (s,e) => OpenTemplate(); DockPanel.SetDock(templateBtn,Dock.Right); upperBar.Children.Add(templateBtn);
            DockPanel.SetDock(overwriteMf,Dock.Right); upperBar.Children.Add(overwriteMf);
            var label = new StackPanel { Orientation = Orientation.Vertical };
            label.Children.Add(new TextBlock { Text = "상단 · 저장 전 데이터", FontSize = 15, FontWeight = FontWeights.SemiBold });
            label.Children.Add(inputCount);
            upperBar.Children.Add(label);
            SetupGrid(inputGrid, pending, true); upper.Children.Add(inputGrid);
            var separator = new Border { Background = Brushes.LightGray, Height = 1, Margin = new Thickness(0,4,0,4) }; Grid.SetRow(separator,1); grid.Children.Add(separator);
            var lower = new DockPanel(); Grid.SetRow(lower,2); grid.Children.Add(lower);
            summary.FontWeight = FontWeights.SemiBold; summary.FontSize = 15; summary.Margin = new Thickness(0,0,0,7);
            DockPanel.SetDock(summary,Dock.Top); lower.Children.Add(summary);
            SetupGrid(resultGrid,results,false); lower.Children.Add(resultGrid);
            UpdateSummary();
            PreviewKeyDown += (s,e) => { if (e.Key == InputKey.V && Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) { e.Handled = true; Paste(); } };
        }
        private static void SetupGrid(DataGrid g, DataTable table, bool upper)
        {
            g.ItemsSource = table.DefaultView; g.IsReadOnly = true; g.CanUserAddRows = false;
            g.AutoGenerateColumns = true; g.EnableRowVirtualization = true; g.EnableColumnVirtualization = true;
            g.GridLinesVisibility = DataGridGridLinesVisibility.All;
            g.AutoGeneratingColumn += (s,e) => {
                if (e.PropertyName == "처리" && upper) { e.Cancel = true; return; }
                if (e.PropertyName == "오류 사유" && !upper) { e.Cancel = true; return; }
                if (e.PropertyName == "Characteristic") e.Column.Width = new DataGridLength(190);
                else if (e.PropertyName == "batch no") e.Column.Width = new DataGridLength(105);
                else if (e.PropertyName == "no") e.Column.Width = new DataGridLength(95);
                else if (e.PropertyName is "First Value" or "Last Value" or "Lower Limit" or "Upper Limit") e.Column.Width = new DataGridLength(72);
                else if (e.PropertyName == "UoM") e.Column.Width = new DataGridLength(52);
                else if (e.PropertyName == "part") e.Column.Width = new DataGridLength(78);
                else if (e.PropertyName == "mfdate") e.Column.Width = new DataGridLength(72);
                else if (e.PropertyName == "처리") e.Column.Width = new DataGridLength(68);
                else if (e.PropertyName == "오류 사유") { e.Column.Width = new DataGridLength(1, DataGridLengthUnitType.Star); e.Column.MinWidth = 150; }
                else e.Column.Width = new DataGridLength(90);
            };
            if (upper) g.LoadingRow += (s,e) => {
                e.Row.ClearValue(DataGridRow.BackgroundProperty);
                e.Row.Dispatcher.BeginInvoke(new Action(() => {
                    if (e.Row.Item is not DataRowView rv) return;
                    string error = Convert.ToString(rv["오류 사유"]) ?? "";
                    foreach (var column in g.Columns)
                    {
                        if (column is not DataGridBoundColumn bound || bound.Binding is not System.Windows.Data.Binding binding) continue;
                        string name = binding.Path?.Path?.Trim('[',']') ?? "";
                        var content = column.GetCellContent(rv);
                        if (content == null) continue;
                        var cell = content.Parent as DataGridCell;
                        if (cell == null) continue;
                        bool isError = (error.Contains("Archive", StringComparison.OrdinalIgnoreCase) && (name == "batch no" || name == "오류 사유"))
                            || (!error.Contains("Archive", StringComparison.OrdinalIgnoreCase) && error.Contains(name, StringComparison.OrdinalIgnoreCase))
                            || (error.Contains("필수") && (name=="batch no" || name=="no") && string.IsNullOrWhiteSpace(Convert.ToString(rv[name])))
                            || (name=="오류 사유" && error.Length>0);
                        if (isError) cell.Background = new SolidColorBrush(Color.FromRgb(255,105,105));
                        else cell.ClearValue(DataGridCell.BackgroundProperty);
                    }
                }));
            };
        }
        private void UpdateSummary()
        {
            inputCount.Text = $"Ctrl+V: 선택 셀과 무관하게 전체 교체 · 입력 {pending.Rows.Count}건 · 셀 직접 수정 불가";
            summary.Text = $"하단 · 저장 완료 누적 결과    신규 {inserted}건  |  수정 {updated}건  |  변경 없음 {unchanged}건";
        }
        private static List<string[]> ParseClipboard()
        {
            var text = Clipboard.GetText();
            var rows = new List<string[]>();
            if (string.IsNullOrWhiteSpace(text)) return rows;
            // TSV from Excel; preserve empty cells, trailing blank line and quoted tabs/newlines.
            var cells = new List<string>(); var cell = new StringBuilder(); bool quoted = false;
            string normalized = text.Replace("\r\n", "\n").Replace('\r','\n');
            foreach (char ch in normalized)
            {
                if (ch == '"') { quoted = !quoted; continue; }
                if (ch == '\t' && !quoted) { cells.Add(cell.ToString()); cell.Clear(); }
                else if (ch == '\n' && !quoted) {
                    cells.Add(cell.ToString()); cell.Clear();
                    if (cells.Any(x => !string.IsNullOrWhiteSpace(x))) rows.Add(cells.ToArray());
                    cells = new List<string>();
                } else cell.Append(ch);
            }
            if (cell.Length > 0 || cells.Count > 0) { cells.Add(cell.ToString()); if (cells.Any(x=>!string.IsNullOrWhiteSpace(x))) rows.Add(cells.ToArray()); }
            return rows;
        }
        private void LoadRows(List<string[]> rows)
        {
            pending.Clear();
            foreach (var cells in rows)
            {
                var r = pending.NewRow();
                for (int i=0;i<Math.Min(cells.Length,Names.Length);i++) r[i] = cells[i].Trim();
                if (TestResultDateInput.TryNormalize(Convert.ToString(r["mfdate"]), out var dateValue))
                    r["mfdate"] = dateValue;
                if (cells.Length != Names.Length) r["오류 사유"] = $"열 개수 오류 ({cells.Length}/{Names.Length})";
                pending.Rows.Add(r);
            }
            UpdateSummary(); inputGrid.Items.Refresh();
        }
        private void Paste()
        {
            try
            {
                var rows = ParseClipboard(); if (rows.Count == 0) return;
                LoadRows(rows);
            }
            catch (Exception ex) { QhsErrorDialog.Show("붙여넣기 오류: " + ex.Message, screen: "TestResult 관리 → 일괄등록"); }
        }
        private void ImportFile()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Test Result 일괄 등록 파일 선택",
                Filter = "Excel/CSV 파일 (*.xlsx;*.xlsm;*.xls;*.csv)|*.xlsx;*.xlsm;*.xls;*.csv|Excel 파일 (*.xlsx;*.xlsm;*.xls)|*.xlsx;*.xlsm;*.xls|CSV 파일 (*.csv)|*.csv|모든 파일 (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                string ext = System.IO.Path.GetExtension(dlg.FileName).ToLowerInvariant();
                var rows = ext == ".csv" ? ReadCsvRows(dlg.FileName) : ReadExcelRows(dlg.FileName);
                if (rows.Count > 0 && IsHeaderRow(rows[0])) rows.RemoveAt(0);
                if (rows.Count == 0)
                {
                    MessageBox.Show("불러올 데이터가 없습니다.", "파일 불러오기", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
                LoadRows(rows);
            }
            catch (Exception ex)
            {
                QhsErrorDialog.Show("파일 불러오기 오류: " + ex.Message, "오류", screen: "TestResult 관리 → 일괄등록");
            }
        }
        private static bool IsHeaderRow(string[] row)
        {
            if (row.Length == 0) return false;
            string first = row[0].Trim();
            return first.Equals("batch no", StringComparison.OrdinalIgnoreCase) ||
                   first.Equals("qmir_batch", StringComparison.OrdinalIgnoreCase) ||
                   first.Equals("batch", StringComparison.OrdinalIgnoreCase);
        }
        private static List<string[]> ReadExcelRows(string filePath)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var rows = new List<string[]>();
            using var stream = System.IO.File.Open(filePath, System.IO.FileMode.Open, System.IO.FileAccess.Read, System.IO.FileShare.ReadWrite);
            using var reader = ExcelDataReader.ExcelReaderFactory.CreateReader(stream);
            while (reader.Read())
            {
                int colCount = Math.Min(reader.FieldCount, Names.Length);
                var cells = new string[colCount];
                bool any = false;
                for (int i = 0; i < colCount; i++)
                {
                    object? val = reader.GetValue(i);
                    string text = val is DateTime dt ? dt.ToString("yy/MM/dd", CultureInfo.InvariantCulture) : Convert.ToString(val, CultureInfo.InvariantCulture) ?? "";
                    cells[i] = text.Trim();
                    if (!string.IsNullOrWhiteSpace(cells[i])) any = true;
                }
                if (any) rows.Add(cells);
            }
            return rows;
        }
        private static List<string[]> ReadCsvRows(string filePath)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            string text = System.IO.File.ReadAllText(filePath, Encoding.UTF8);
            if (text.Contains('\uFFFD')) text = System.IO.File.ReadAllText(filePath, Encoding.GetEncoding(949));
            var rows = new List<string[]>();
            var cells = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false;
            string normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
            for (int i = 0; i < normalized.Length; i++)
            {
                char ch = normalized[i];
                if (ch == '"')
                {
                    if (quoted && i + 1 < normalized.Length && normalized[i + 1] == '"') { cell.Append('"'); i++; }
                    else quoted = !quoted;
                }
                else if (ch == ',' && !quoted) { cells.Add(cell.ToString().Trim()); cell.Clear(); }
                else if (ch == '\n' && !quoted)
                {
                    cells.Add(cell.ToString().Trim()); cell.Clear();
                    if (cells.Any(x => !string.IsNullOrWhiteSpace(x))) rows.Add(cells.ToArray());
                    cells = new List<string>();
                }
                else cell.Append(ch);
            }
            if (cell.Length > 0 || cells.Count > 0)
            {
                cells.Add(cell.ToString().Trim());
                if (cells.Any(x => !string.IsNullOrWhiteSpace(x))) rows.Add(cells.ToArray());
            }
            return rows;
        }
        private static string NormalizePart(string? value)
        {
            string s = (value ?? "").Trim();
            if (s.Length > 0 && s.All(char.IsDigit)) return s.TrimStart('0').PadLeft(1,'0');
            return s;
        }
        private static bool EqualValue(string name, object? before, string? after)
        {
            if (name == "part") return NormalizePart(Convert.ToString(before)) == NormalizePart(after);
            if (name is "First Value" or "Last Value" or "Lower Limit" or "Upper Limit")
            {
                return TryParseTestValue(Convert.ToString(before, CultureInfo.InvariantCulture), out var a)
                    && TryParseTestValue(after, out var b) && a.Equals(b);
            }
            return string.Equals(Convert.ToString(before) ?? "", after ?? "", StringComparison.Ordinal);
        }
        private static bool TryParseTestValue(string? text, out object value)
        {
            // Keep the literal "?" distinct from both SQL NULL and numeric zero.
            value = DBNull.Value;
            if (string.IsNullOrWhiteSpace(text)) return true;
            if (text == "?")
            {
                value = text;
                return true;
            }
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number)
                && !double.TryParse(text, NumberStyles.Float, CultureInfo.CurrentCulture, out number))
                return false;
            value = number;
            return true;
        }
        private static string Key(DataRow row) => Convert.ToString(row["batch no"]) + "\u001f" + Convert.ToString(row["no"]);
        private static bool ExistsInDatabase(SqliteConnection conn, SqliteTransaction tx, DataRow row)
        {
            using var cmd = new SqliteCommand("SELECT EXISTS(SELECT 1 FROM qmir_det WHERE qmir_batch=@batch AND qmir_no=@no)", conn, tx);
            cmd.Parameters.AddWithValue("@batch", row["batch no"]);
            cmd.Parameters.AddWithValue("@no", row["no"]);
            return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        }
        private static bool ArchiveTableExists(SqliteConnection conn, SqliteTransaction tx)
        {
            using var cmd = new SqliteCommand("SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name='qmirh_hist')", conn, tx);
            return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        }
        private static bool ExistsInArchive(SqliteConnection conn, SqliteTransaction tx, DataRow row)
        {
            using var cmd = new SqliteCommand("SELECT EXISTS(SELECT 1 FROM qmirh_hist WHERE qmirh_batch=@batch AND qmirh_no=@no)", conn, tx);
            cmd.Parameters.AddWithValue("@batch", row["batch no"]);
            cmd.Parameters.AddWithValue("@no", row["no"]);
            return Convert.ToInt64(cmd.ExecuteScalar()) == 1;
        }
        private void SavePending()
        {
            if (pending.Rows.Count == 0) return;
            var latest = new Dictionary<string,DataRow>(StringComparer.Ordinal);
            foreach (DataRow r in pending.Rows) latest[Key(r)] = r;
            var candidates = latest.Values.ToList();
            var groups = candidates.GroupBy(r => Convert.ToString(r["batch no"]) ?? "",StringComparer.Ordinal).ToList();
            var completed = new List<(DataRow row,string status)>();
            try
            {
                using (var conn = new SqliteConnection(DatabaseManager.GetConnectionString("quality")))
                {
                    conn.Open();
                    using var tx = conn.BeginTransaction();
                    var actor = QcsAuditLog.RequireActor(this);
                    bool hasArchiveTable = ArchiveTableExists(conn, tx);
                    foreach (var group in groups)
                    {
                        var errors = new Dictionary<DataRow,string>();
                        foreach (var r in group)
                        {
                            string error = Convert.ToString(r["오류 사유"]) ?? "";
                            if (string.IsNullOrWhiteSpace(Convert.ToString(r["batch no"]))) error = "Batch No 필수";
                            else if (string.IsNullOrWhiteSpace(Convert.ToString(r["no"]))) error = "No 필수";
                            else if (string.IsNullOrWhiteSpace(Convert.ToString(r["part"]))) error = "part 필수";
                            else foreach (int i in new[]{3,4,5,6})
                                if (!TryParseTestValue(Convert.ToString(r[i]), out _)) { error = Names[i] + " 숫자 오류"; break; }
                            if (error.Length == 0 && hasArchiveTable && ExistsInArchive(conn, tx, r))
                                error = "Archive에 이미 존재하는 Batch/No";
                            if (error.Length == 0 && (overwriteMf.IsChecked == true || !ExistsInDatabase(conn, tx, r)))
                            {
                                string mfText = Convert.ToString(r["mfdate"]) ?? "";
                                if (string.IsNullOrWhiteSpace(mfText))
                                    error = "mfdate 필수";
                                else if (!TestResultDateInput.TryNormalize(mfText, out _))
                                    error = "mfdate 날짜 오류";
                            }
                            if (error.Length > 0) errors[r] = error;
                        }
                        // Batch-wide fields must be consistent within each pasted Batch.
                        foreach (string name in new[]{"part","mfdate"})
                        {
                            if (name == "mfdate" && overwriteMf.IsChecked != true) continue;
                            var vals = group.Select(r=>name == "part" ? NormalizePart(Convert.ToString(r[name])) : Convert.ToString(r[name]) ?? "").Distinct().ToList();
                            if (vals.Count > 1) foreach (var r in group) errors[r] = name + " Batch 내 값 불일치";
                        }
                        if (errors.Count > 0)
                        {
                            foreach (var r in group) r["오류 사유"] = errors.TryGetValue(r,out var msg) ? msg : "동일 Batch 오류로 저장 보류";
                            continue;
                        }
                        tx.Save("test_result_batch");
                        {
                            try
                            {
                                var uploadQGroups = new HashSet<string>(
                                    group.Select(r => QNumberGroup(Convert.ToString(r["no"]))),
                                    StringComparer.OrdinalIgnoreCase);
                                bool replacedBatchOldQ = DeleteOtherQGroups(conn, tx, group.Key, uploadQGroups) > 0;
                                var groupDone = new List<(DataRow row,string status)>();
                                foreach (var r in group)
                                {
                                    string status = SaveRow(conn, tx, r, overwriteMf.IsChecked == true, actor.WindowsId, replacedBatchOldQ);
                                    groupDone.Add((r,status));
                                }
                                tx.Release("test_result_batch");
                                completed.AddRange(groupDone);
                            }
                            catch (Exception ex)
                            {
                                tx.Rollback("test_result_batch");
                                tx.Release("test_result_batch");
                                foreach (var r in group) r["오류 사유"] = "DB 오류: " + ex.Message;
                            }
                        }
                    }
                    if (completed.Count > 0)
                        QcsAuditLog.RecordCompletedChange(tx, actor, MainWindow.AuditProgram("TestResult 관리"),
                            "TEST_BULK_SAVE", "qmir_det", completed.Count,
                            new { rows = completed.Select(item => new { batch = item.row["batch no"], number = item.row["no"], item.status }).ToArray() });
                    tx.Commit();
                }
                foreach (var item in completed)
                {
                    var dest = results.NewRow();
                    for (int i=0;i<Names.Length;i++) dest[i] = item.row[i];
                    dest["처리"] = item.status; results.Rows.Add(dest);
                    if (item.status == "신규") inserted++;
                    else if (item.status == "수정") updated++;
                    else unchanged++;
                }
                if (completed.Count > 0) SavedAnything = true;
                // Keep only failed batches in the upper grid; successful rows are already committed.
                var successfulKeys = new HashSet<string>(completed.Select(c=>Key(c.row)),StringComparer.Ordinal);
                var keep = pending.Rows.Cast<DataRow>().Where(r => !successfulKeys.Contains(Key(r))).ToList();
                var copies = keep.Select(r=>r.ItemArray.ToArray()).ToList(); pending.Clear();
                foreach (var a in copies) pending.Rows.Add(a);
                UpdateSummary(); inputGrid.Items.Refresh();
            }
            catch (Exception ex) { QhsErrorDialog.Show("일괄 저장 실패: " + DatabaseManager.FormatDbError(ex),"DB 오류", screen: "TestResult 관리 → 일괄등록"); }
        }

        private static string QNumberGroup(string? no)
        {
            string trimmed = (no ?? "").Trim();
            if (trimmed.StartsWith("Q/", StringComparison.OrdinalIgnoreCase))
            {
                string[] parts = trimmed.Split('/');
                if (parts.Length >= 2 && !string.IsNullOrWhiteSpace(parts[1]))
                    return ("Q/" + parts[1]).ToUpperInvariant();
            }
            return "LEGACY";
        }

        private static int DeleteOtherQGroups(SqliteConnection conn, SqliteTransaction tx, string batchNo, HashSet<string> keepGroups)
        {
            var toDelete = new List<string>();
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT qmir_no FROM qmir_det WHERE qmir_batch=@batch";
                sel.Parameters.AddWithValue("@batch", batchNo);
                using var reader = sel.ExecuteReader();
                while (reader.Read())
                {
                    string existingNo = reader.IsDBNull(0) ? "" : reader.GetString(0);
                    if (!keepGroups.Contains(QNumberGroup(existingNo)))
                        toDelete.Add(existingNo);
                }
            }
            int deleted = 0;
            foreach (string oldNo in toDelete)
            {
                using var del = conn.CreateCommand();
                del.Transaction = tx;
                del.CommandText = "DELETE FROM qmir_det WHERE qmir_batch=@batch AND qmir_no=@no";
                del.Parameters.AddWithValue("@batch", batchNo);
                del.Parameters.AddWithValue("@no", oldNo);
                deleted += del.ExecuteNonQuery();
            }
            return deleted;
        }

        private static string SaveRow(SqliteConnection conn, SqliteTransaction tx, DataRow row,
            bool overwriteDate, string userId, bool replacedBatchOldQ = false)
        {
            const string where = " WHERE qmir_batch=@v0 AND qmir_no=@v1";
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("@v0", row[0]);
            cmd.Parameters.AddWithValue("@v1", row[1]);
            cmd.CommandText = "SELECT " + string.Join(",", DbNames.Skip(2)) + " FROM qmir_det" + where;
            bool exists, changed = false;
            object? existingPart = null;
            using (var reader = cmd.ExecuteReader())
            {
                exists = reader.Read();
                if (exists)
                {
                    existingPart = reader["qmir_part"];
                    for (int i = 2; i < Names.Length; i++)
                    {
                        if (i == 9 && !overwriteDate) continue;
                        if (EqualValue(Names[i], reader.GetValue(i - 2), Convert.ToString(row[i]))) continue;
                        changed = true;
                        break;
                    }
                }
            }

            cmd.Parameters.AddWithValue("@today", DateTime.Today.ToString("yy/MM/dd"));
            if (exists && !changed)
            {
                // 기존 명시적 재저장 규칙에 따라 날짜만 갱신하고 작업자와 시험값은 유지한다.
                cmd.CommandText = "UPDATE qmir_det SET qmir_upd_date=@today" + where;
                cmd.ExecuteNonQuery();
                return "변경 없음";
            }

            cmd.Parameters.AddWithValue("@actor", userId);
            var sets = new List<string>();
            for (int i = 2; i < DbNames.Length; i++)
            {
                if (exists && i == 9 && !overwriteDate) continue;
                object value = row[i];
                if (i >= 3 && i <= 6 && !TryParseTestValue(Convert.ToString(value), out value))
                    throw new FormatException(Names[i] + " 숫자 오류");
                // Preserve existing zero padding for semantically equal part numbers.
                if (i == 8 && existingPart != null && EqualValue(Names[i], existingPart, Convert.ToString(value)))
                    value = existingPart;
                cmd.Parameters.AddWithValue("@v" + i, value);
                if (exists) sets.Add(DbNames[i] + "=@v" + i);
            }
            cmd.CommandText = exists
                ? "UPDATE qmir_det SET " + string.Join(",", sets) + ",qmir_upd_date=@today,qmir_upd_psn=@actor" + where
                : "INSERT INTO qmir_det (" + string.Join(",", DbNames) + ",qmir_reg_date,qmir_upd_date,qmir_reg_psn,qmir_upd_psn)" +
                  " VALUES (" + string.Join(",", Enumerable.Range(0, DbNames.Length).Select(i => "@v" + i)) + ",@today,@today,@actor,@actor)";
            cmd.ExecuteNonQuery();
            return (exists || replacedBatchOldQ) ? "수정" : "신규";
        }

        private void OpenTemplate()
        {
            const string fileName = "QC_TestResult_Upload_Template.xltm";
            string? templatePath = null;
            try
            {
                templatePath = QcsExportPaths.Template("COA", fileName).Path;
            }
            catch
            {
                string localFallback = System.IO.Path.Combine(QcsExportPaths.AppBaseDirectory, "QHS_xltm", fileName);
                if (System.IO.File.Exists(localFallback))
                    templatePath = localFallback;
            }

            if (string.IsNullOrWhiteSpace(templatePath) || !System.IO.File.Exists(templatePath))
            {
                QhsErrorDialog.Show($"템플릿 파일을 찾을 수 없습니다.\n({fileName})", "알림", screen: "TestResult 관리 → 일괄등록");
                return;
            }

            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = templatePath,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                QhsErrorDialog.Show("템플릿 열기 실패: " + ex.Message, "오류", screen: "TestResult 관리 → 일괄등록");
            }
        }
    }
}
