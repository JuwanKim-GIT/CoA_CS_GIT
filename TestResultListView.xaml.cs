using Microsoft.Data.Sqlite;
using System.Data;
using System.Text;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows;
using System.Windows.Controls;

using DataFormats = System.Windows.DataFormats;

// 🎯 [WPF 전용 매싱 완벽 잠금] 마지막 남은 에러 3개를 저격하기 위한 최종 별칭 추가
using UserControl = System.Windows.Controls.UserControl;
using DataGrid = System.Windows.Controls.DataGrid;
using TextBox = System.Windows.Controls.TextBox;
using Button = System.Windows.Controls.Button;
using MessageBox = System.Windows.MessageBox;
using Binding = System.Windows.Data.Binding;
using Color = System.Windows.Media.Color;
using Orientation = System.Windows.Controls.Orientation;   // ◀ 추가 (Orientation 에러 해결)
using DataGridCell = System.Windows.Controls.DataGridCell; // ◀ 추가 (DataGridCell 에러 해결)
using Clipboard = System.Windows.Clipboard;               // ◀ 추가 (Clipboard 에러 해결)


namespace QCS
{
    public partial class TestResultListView : UserControl
    {
        private DataTable _dtSource = new DataTable();
        private DataGrid _dataGrid = new DataGrid();
        private readonly Dictionary<string, Dictionary<string, object>> _batchPending = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
        private static string RecordKey(DataRow r) => Convert.ToString(r["batch no", r.RowState == DataRowState.Deleted ? DataRowVersion.Original : DataRowVersion.Current]) + "\u001f" + Convert.ToString(r["no", r.RowState == DataRowState.Deleted ? DataRowVersion.Original : DataRowVersion.Current]);
        private static bool SameValue(object a, object b, string name)
        {
            if (name == "part") return (Convert.ToString(a) ?? "").TrimStart('0') == (Convert.ToString(b) ?? "").TrimStart('0');
            return string.Equals(Convert.ToString(a), Convert.ToString(b), StringComparison.Ordinal);
        }
        private static bool IsChanged(DataRow r)
        {
            if (r.RowState != DataRowState.Modified) return false;
            foreach (DataColumn col in r.Table.Columns)
                if (!SameValue(r[col, DataRowVersion.Original], r[col], col.ColumnName)) return true;
            return false;
        }

        private static object ToDbDouble(object value)
        {
            if (value == DBNull.Value || value == null) return DBNull.Value;
            return double.TryParse(value.ToString(), out double number) ? number : DBNull.Value;
        }

        // The grid formats values to five places. Never write a formatted copy of an untouched field.
        internal const string DisplayValuesSql = """
            CASE WHEN qmir_first_value IS NULL OR qmir_first_value = '?' THEN '' ELSE printf('%.5f', qmir_first_value) END AS [First Value],
            CASE WHEN qmir_last_value IS NULL OR qmir_last_value = '?' THEN '' ELSE printf('%.5f', qmir_last_value) END AS [Last Value],
            CASE WHEN qmir_ltol IS NULL OR qmir_ltol = '?' THEN '' ELSE printf('%.5f', qmir_ltol) END AS [Lower Limit],
            CASE WHEN qmir_utol IS NULL OR qmir_utol = '?' THEN '' ELSE printf('%.5f', qmir_utol) END AS [Upper Limit]
            """;

        internal static int UpdateChangedFields(SqliteConnection conn, SqliteTransaction tx, DataRow row, string actor)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            var sets = new List<string>();
            void Add(string field, string column, bool numeric = false)
            {
                object current = row[field];
                if (SameValue(row[field, DataRowVersion.Original], current, field)) return;
                sets.Add($"{column} = @{column}");
                cmd.Parameters.AddWithValue("@" + column, numeric ? ToDbDouble(current) : current);
            }

            Add("Characteristic", "qmir_charac");
            Add("First Value", "qmir_first_value", true);
            Add("Last Value", "qmir_last_value", true);
            Add("Lower Limit", "qmir_ltol", true);
            Add("Upper Limit", "qmir_utol", true);
            Add("UoM", "qmir_uom");
            Add("part", "qmir_part");
            Add("mfdate", "qmir_mf_date");
            if (sets.Count == 0) return 0;

            cmd.CommandText = $@"UPDATE qmir_det SET {string.Join(", ", sets)},
                qmir_upd_date = @Today, qmir_upd_psn = @Actor
                WHERE qmir_batch = @BatchKey AND qmir_no = @NoKey";
            cmd.Parameters.AddWithValue("@Today", DateTime.Today.ToString("yy/MM/dd"));
            cmd.Parameters.AddWithValue("@Actor", actor);
            cmd.Parameters.AddWithValue("@BatchKey", row["batch no", DataRowVersion.Original]);
            cmd.Parameters.AddWithValue("@NoKey", row["no", DataRowVersion.Original]);
            return cmd.ExecuteNonQuery();
        }

        private void NormalizeRevertedRows()
        {
            foreach (DataRow r in _dtSource.Rows)
                if (r.RowState == DataRowState.Modified && !IsChanged(r)) r.AcceptChanges();
        }
        private readonly bool _readOnly;

        public TestResultListView() : this(false) { }

        public TestResultListView(bool readOnly)
        {
            _readOnly = readOnly;
            InitializeComponent();
            this.Content = CreateTestResultListView();
        }

        // 기존 메인 상태표시줄을 사용하며, 긴 동기 조회 직전 메시지를 화면에 반영합니다.
        private void ReportLoadStatus(string message)
        {
            if (System.Windows.Window.GetWindow(this) is MainWindow main)
            {
                main.SetRunStatus(message);
                Dispatcher.Invoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() => { }));
            }
        }

        private UIElement CreateTestResultListView()
        {
            DockPanel mainPanel = new DockPanel();

            // 검색/작업 영역: 기존 그리드 및 DB 편집 로직과 독립적으로 구성
            var outerBar = new StackPanel { Margin = new Thickness(10, 10, 10, 5) };
            var searchBar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 7) };
            var actionBar = new DockPanel { LastChildFill = true };
            var actionButtons = new WrapPanel { Orientation = Orientation.Horizontal };
            TextBlock lblBatch = new TextBlock { Text = "Batch No:", VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.DimGray };
            TextBox txtBatch = new TextBox { Width = 145, Height = 28,
                VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 12, 4) };
            TextBlock lblPart = new TextBlock { Text = "Material No:", VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.DimGray };
            TextBox txtPart = new TextBox { Width = 145, Height = 28,
                VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 12, 4) };
            TextBlock lblMfDate = new TextBlock { Text = "Manufacturing Date:", VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.DimGray };
            DatePicker dateFrom = new DatePicker { Width = 135, Height = 28, Margin = new Thickness(6, 0, 4, 4) };
            TextBlock lblDateTo = new TextBlock { Text = "~", VerticalAlignment = VerticalAlignment.Center };
            DatePicker dateTo = new DatePicker { Width = 135, Height = 28, Margin = new Thickness(4, 0, 12, 4) };
            TestResultDateInput.Attach(dateFrom);
            TestResultDateInput.Attach(dateTo);
            Button btnSearch = new Button { Content = "검색", Width = 78, Height = 28, Margin = new Thickness(0, 0, 6, 4) };
            Button btnAll = new Button { Content = "전체조회", Width = 86, Height = 28, Margin = new Thickness(0, 0, 6, 4) };
            Button btnDelete = new Button { Content = "선택삭제", Width = 86, Height = 28,
                Margin = new Thickness(0, 0, 12, 4), Background = System.Windows.Media.Brushes.MistyRose };
            Button btnSave = new Button { Content = "저장", Width = 86, Height = 28,
                Margin = new Thickness(0, 0, 8, 4), Background = System.Windows.Media.Brushes.LightBlue, FontWeight = FontWeights.Bold };
            Button btnExport = new Button { Content = "엑셀출력", Width = 86, Height = 28,
                Margin = new Thickness(0, 0, 8, 4), Background = System.Windows.Media.Brushes.LightGreen, FontWeight = FontWeights.Bold };
            TextBlock lblStatus = new TextBlock { Text = "조회: 0건  │  신규: 0건  │  수정: 0건  │  삭제: 0건",
                VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                TextAlignment = TextAlignment.Right, Margin = new Thickness(12, 0, 4, 4),
                Foreground = System.Windows.Media.Brushes.DimGray, FontWeight = FontWeights.SemiBold };

            searchBar.Children.Add(lblBatch);
            searchBar.Children.Add(txtBatch);
            searchBar.Children.Add(lblPart);
            searchBar.Children.Add(txtPart);
            searchBar.Children.Add(lblMfDate);
            searchBar.Children.Add(dateFrom);
            searchBar.Children.Add(lblDateTo);
            searchBar.Children.Add(dateTo);
            searchBar.Children.Add(btnSearch);
            searchBar.Children.Add(btnAll);
            Button btnBulk = new Button { Content = "일괄 등록/수정", Width = 118, Height = 28, Margin = new Thickness(0,0,8,4) };
            Button btnArchive = new Button { Content = "Archive 조회", Width = 112, Height = 28, Margin = new Thickness(0,0,8,4) };
            Button btnMoveArchive = new Button { Content = "Archive 이관", Width = 112, Height = 28, Margin = new Thickness(0,0,8,4) };
            if (!_readOnly) actionButtons.Children.Add(btnDelete);
            if (!_readOnly) actionButtons.Children.Add(btnSave);
            actionButtons.Children.Add(btnExport);
            if (!_readOnly) actionButtons.Children.Add(btnBulk);
            var lblArchiveCount = new TextBlock { Text = "(Archive: 조회 전)", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4,0,10,4) };
            actionButtons.Children.Add(btnArchive);
            if (!_readOnly) actionButtons.Children.Add(btnMoveArchive);
            DockPanel.SetDock(actionButtons, Dock.Left);
            actionBar.Children.Add(actionButtons);
            var rightStatus = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
            rightStatus.Children.Add(lblStatus);
            rightStatus.Children.Add(lblArchiveCount);
            actionBar.Children.Add(rightStatus);
            outerBar.Children.Add(searchBar);
            outerBar.Children.Add(actionBar);
            DockPanel.SetDock(outerBar, Dock.Top);
            mainPanel.Children.Add(outerBar);

            // 하단 페이지 이동 바 (<< < [현재페이지] / 전체페이지 > >>)
            var pagerBar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(10, 2, 10, 8)
            };
            var btnFirstPage = new Button { Content = "<<", Width = 36, Height = 26, Margin = new Thickness(0, 0, 4, 0), IsEnabled = false };
            var btnPrevPage = new Button { Content = "<", Width = 32, Height = 26, Margin = new Thickness(0, 0, 8, 0), IsEnabled = false };
            var txtPageInput = new TextBox
            {
                Text = "1",
                Width = 54,
                Height = 26,
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            };
            var lblPageSummary = new TextBlock
            {
                Text = "/ 1 페이지 (총 0건)",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0)
            };
            var btnNextPage = new Button { Content = ">", Width = 32, Height = 26, Margin = new Thickness(0, 0, 4, 0), IsEnabled = false };
            var btnLastPage = new Button { Content = ">>", Width = 36, Height = 26, IsEnabled = false };
            pagerBar.Children.Add(btnFirstPage);
            pagerBar.Children.Add(btnPrevPage);
            pagerBar.Children.Add(txtPageInput);
            pagerBar.Children.Add(lblPageSummary);
            pagerBar.Children.Add(btnNextPage);
            pagerBar.Children.Add(btnLastPage);
            DockPanel.SetDock(pagerBar, Dock.Bottom);
            mainPanel.Children.Add(pagerBar);

            _dataGrid = new DataGrid
            {
                Margin = new Thickness(10, 5, 10, 10),
                IsReadOnly = _readOnly,
                CanUserAddRows = false,
                CanUserDeleteRows = !_readOnly,
                AutoGenerateColumns = true,
                GridLinesVisibility = DataGridGridLinesVisibility.All,
                Background = System.Windows.Media.Brushes.White,
                ColumnWidth = new DataGridLength(1, DataGridLengthUnitType.Auto),

                RowHeaderWidth = 22,

                SelectionMode = DataGridSelectionMode.Extended,
                SelectionUnit = DataGridSelectionUnit.CellOrRowHeader,
                ClipboardCopyMode = DataGridClipboardCopyMode.ExcludeHeader,
                EnableRowVirtualization = true,
                EnableColumnVirtualization = true
            };

            // Keep recycling enabled even for large result sets.
            VirtualizingPanel.SetIsVirtualizing(_dataGrid, true);
            VirtualizingPanel.SetVirtualizationMode(_dataGrid, VirtualizationMode.Recycling);
            ScrollViewer.SetCanContentScroll(_dataGrid, true);

            _dataGrid.AutoGeneratingColumn += (s, e) =>
            {
                string colName = e.PropertyName;
                if (colName == "batch no" || colName == "no" || colName == "reg_date" || colName == "upd_date") e.Column.IsReadOnly = true;


                if (colName == "no")
                {
                    e.Column.Width = new DataGridLength(50);
                }
                else if (colName == "Characteristic")
                {
                    e.Column.Width = new DataGridLength(350);
                }
                else if (colName == "UoM")
                {
                    e.Column.Width = new DataGridLength(60);
                }
                else if (colName == "First Value" || colName == "Last Value" || colName == "Lower Limit" || colName == "Upper Limit")
                {
                    e.Column.Width = new DataGridLength(100);

                    var rightAlignStyle = new Style(typeof(DataGridCell));
                    rightAlignStyle.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
                    e.Column.CellStyle = rightAlignStyle;
                }
            };

            // 🎯 [이벤트 연결] 엑셀 대량 붙여넣기 감지기 드디어 장착!
            // Preserve the existing main-grid clipboard paste workflow.
            if (!_readOnly) _dataGrid.PreviewKeyDown += DataGrid_PreviewKeyDown;
            _dataGrid.CellEditEnding += (sender,e) => {
                if (e.EditAction != DataGridEditAction.Commit) return;
                // Read the edited TextBox value before the DataGrid commits its row.
                // Otherwise the batch propagation can lag until the next Enter.
                if (e.Row.Item is DataRowView rv && e.EditingElement is TextBox editor &&
                    e.Column is DataGridBoundColumn bound && bound.Binding is Binding binding)
                {
                    string field = binding.Path?.Path?.Trim('[', ']') ?? "";
                    if (field == "part" || field == "mfdate")
                    {
                        string batch = Convert.ToString(rv["batch no"]) ?? "";
                        string value = editor.Text;
                        if (field == "mfdate")
                        {
                            if (!TestResultDateInput.TryNormalize(value, out var normalized))
                            {
                                MessageBox.Show("제조일자가 올바르지 않습니다. 예: 250101", "날짜 입력", MessageBoxButton.OK, MessageBoxImage.Warning);
                                e.Cancel = true;
                                return;
                            }
                            value = normalized;
                            editor.Text = value;
                        }
                        Dispatcher.BeginInvoke(new Action(() => {
                            foreach (DataRow r in _dtSource.Rows)
                                if (r.RowState != DataRowState.Deleted &&
                                    string.Equals(Convert.ToString(r["batch no"]), batch, StringComparison.Ordinal) &&
                                    !SameValue(r[field], value, field)) r[field] = value;
                            NormalizeRevertedRows();
                            HighlightChangedCells();
                        }), System.Windows.Threading.DispatcherPriority.Background);
                        return;
                    }
                }
                Dispatcher.BeginInvoke(new Action(() => { NormalizeRevertedRows(); HighlightChangedCells(); }),
                    System.Windows.Threading.DispatcherPriority.Background);
            };
            _dataGrid.LoadingRow += (sender,e) => {
                // A row remains identifiable even when scrolled out of view.
                e.Row.ToolTip = "변경된 셀은 빨간색으로 표시됩니다.";
                Dispatcher.BeginInvoke(new Action(HighlightChangedCells));
            };
            _dataGrid.CurrentCellChanged += (sender,e) => Dispatcher.BeginInvoke(new Action(HighlightChangedCells));

            var gridHost = new Grid();
            gridHost.Children.Add(_dataGrid);
            var loadingOverlay = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(190, 255, 255, 255)),
                Visibility = Visibility.Collapsed,
                Child = new TextBlock
                {
                    Text = "데이터 조회 중입니다...",
                    FontSize = 15,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromRgb(30, 58, 95)),
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            };
            gridHost.Children.Add(loadingOverlay);
            mainPanel.Children.Add(gridHost);

            int archiveCountVersion = 0;
            Action refreshArchiveCount = () => {
                int version = ++archiveCountVersion;
                string batch = txtBatch.Text.Trim(), part = txtPart.Text.Trim();
                DateTime? from = dateFrom.SelectedDate, to = dateTo.SelectedDate;
                lblArchiveCount.Text = "(Archive: 조회 중)";
                _ = System.Threading.Tasks.Task.Run(() => TestResultArchiveStore.CountMatches(batch, part, from, to))
                    .ContinueWith(task => Dispatcher.BeginInvoke(new Action(() => {
                        if (version != archiveCountVersion) return;
                        lblArchiveCount.Text = task.IsFaulted ? "(Archive: 조회 오류)" : $"(Archive: {task.Result.rows:N0}건)";
                    })));
            };
            bool resultTruncated = false;
            int currentRowLimit = 0;

            // DataRowState 기반 실시간 건수 표시 (추가/수정/삭제 모두 포함)
            Action updateStatus = () =>
            {
                int added = 0, modified = 0, deleted = 0, visible = 0;
                foreach (DataRow row in _dtSource.Rows)
                {
                    switch (row.RowState)
                    {
                        case DataRowState.Added: added++; visible++; break;
                        case DataRowState.Modified: if (IsChanged(row)) modified++; visible++; break;
                        case DataRowState.Deleted: deleted++; break;
                        default: visible++; break;
                    }
                }
                lblStatus.Text = $"조회: {visible}건  │  신규: {added}건  │  수정: {modified}건  │  삭제: {deleted}건";
                if (resultTruncated) lblStatus.Text += $"  │  최대 {currentRowLimit}건 표시 (검색 범위를 좁혀주세요)";
            };
            Action<DataTable> watchTable = table =>
            {
                table.RowChanged += (sender, args) => { updateStatus(); Dispatcher.BeginInvoke(new Action(HighlightChangedCells)); };
                table.RowDeleted += (sender, args) => updateStatus();
                table.TableNewRow += (sender, args) => updateStatus();
                updateStatus();
            };
            Func<bool> confirmDiscard = () =>
            {
                // 셀/행 편집 중인 값도 먼저 DataTable에 반영
                _dataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                _dataGrid.CommitEdit(DataGridEditingUnit.Row, true);
                int added = 0, modified = 0, deleted = 0;
                foreach (DataRow row in _dtSource.Rows)
                {
                    if (row.RowState == DataRowState.Added) added++;
                    else if (row.RowState == DataRowState.Modified && IsChanged(row)) modified++;
                    else if (row.RowState == DataRowState.Deleted) deleted++;
                }
                if (added + modified + deleted == 0) return true;
                return MessageBox.Show(
                    $"저장하지 않은 변경 사항이 있습니다.\n신규: {added}건 / 수정: {modified}건 / 삭제: {deleted}건\n계속하면 변경 내용이 사라집니다. 계속하시겠습니까?",
                    "미저장 변경 사항", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
            };

            bool skipDiscardOnce = false;
            const int PageSize = 1000;
            int currentPage = 1;
            int totalPages = 1;
            long totalRowCount = 0;
            int searchRequestId = 0;

            Action updatePagerUi = () =>
            {
                txtPageInput.Text = currentPage.ToString();
                lblPageSummary.Text = $"/ {totalPages:N0} 페이지 (총 {totalRowCount:N0}건)";
                btnFirstPage.IsEnabled = currentPage > 1;
                btnPrevPage.IsEnabled = currentPage > 1;
                btnNextPage.IsEnabled = currentPage < totalPages;
                btnLastPage.IsEnabled = currentPage < totalPages;
            };

            // 데이터 조회 로직 (1,000건 단위 페이지 조회 + 비동기 로딩)
            Action ActionSearch = async () =>
            {
                if (!skipDiscardOnce && !confirmDiscard()) return;
                skipDiscardOnce = false;
                string batchKey = txtBatch.Text.Trim();
                string partKey = txtPart.Text.Trim();
                DateTime? dFrom = dateFrom.SelectedDate?.Date;
                DateTime? dTo = dateTo.SelectedDate?.Date;
                if (dFrom.HasValue && dTo.HasValue && dFrom.Value > dTo.Value)
                {
                    MessageBox.Show("제조일자 시작일은 종료일보다 늦을 수 없습니다.", "검색 조건", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                int reqId = ++searchRequestId;
                int requestedPage = Math.Max(1, currentPage);
                outerBar.IsEnabled = false;
                pagerBar.IsEnabled = false;
                loadingOverlay.Visibility = Visibility.Visible;
                Cursor = System.Windows.Input.Cursors.Wait;
                ReportLoadStatus("TestResult: 조회 중...");

                void LogPerf(string msg, bool reset = false)
                {
                    try
                    {
                        string logPath = System.IO.Path.Combine(QcsExportPaths.AppBaseDirectory, "testresult_perf.log");
                        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] [req={reqId}] {msg}\r\n";
                        if (reset) System.IO.File.WriteAllText(logPath, line);
                        else System.IO.File.AppendAllText(logPath, line);
                    }
                    catch { }
                }

                try
                {
                    var swTotal = System.Diagnostics.Stopwatch.StartNew();
                    LogPerf($"START (MOD={DatabaseManager.ActiveDatabaseMode}, page={requestedPage}, batch='{batchKey}', part='{partKey}', from='{dFrom:yyyy-MM-dd}', to='{dTo:yyyy-MM-dd}')", reset: true);
                    var queryResult = await System.Threading.Tasks.Task.Run(() => DatabaseManager.ExecuteWithRetry(() =>
                    {
                        var table = new DataTable();
                        long totalCount = 0;
                        int actualPage = requestedPage;
                        int pages = 1;
                        long openMs = 0, idxMs = 0, countMs = 0, selectMs = 0;
                        var sw = System.Diagnostics.Stopwatch.StartNew();

                        using (var conn = new SqliteConnection(DatabaseManager.GetConnectionString("quality")))
                        {
                            sw.Restart();
                            conn.Open();
                            openMs = sw.ElapsedMilliseconds;
                            LogPerf($"Open: {openMs}ms");

                            sw.Restart();
                            TestResultArchiveStore.EnsureBatchIndexes(conn);
                            idxMs = sw.ElapsedMilliseconds;
                            LogPerf($"Idx: {idxMs}ms");

                            const string mfDateIso = @"(CASE
                                WHEN qmir_mf_date GLOB '[0-9][0-9]/[0-9][0-9]/[0-9][0-9]'
                                    THEN '20' || substr(qmir_mf_date,1,2) || '-' || substr(qmir_mf_date,4,2) || '-' || substr(qmir_mf_date,7,2)
                                WHEN qmir_mf_date GLOB '[0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]*'
                                    THEN substr(qmir_mf_date,1,10)
                                WHEN qmir_mf_date GLOB '[0-9][0-9]/[0-9][0-9]/[0-9][0-9][0-9][0-9]'
                                    THEN substr(qmir_mf_date,7,4) || '-' || substr(qmir_mf_date,4,2) || '-' || substr(qmir_mf_date,1,2)
                                ELSE NULL END)";

                            bool batchUseRange = !string.IsNullOrEmpty(batchKey) && !batchKey.Contains('%') && !batchKey.Contains('_');
                            var whereClause = new StringBuilder("WHERE 1=1 ");
                            if (batchUseRange) whereClause.AppendLine("AND qmir_batch COLLATE NOCASE >= @batchStart AND qmir_batch COLLATE NOCASE < @batchEnd");
                            else if (!string.IsNullOrEmpty(batchKey)) whereClause.AppendLine("AND qmir_batch LIKE @batchLike");
                            if (!string.IsNullOrEmpty(partKey)) whereClause.AppendLine("AND qmir_part LIKE @partLike");
                            if (dFrom.HasValue) whereClause.AppendLine("AND " + mfDateIso + " >= @dateFrom");
                            if (dTo.HasValue) whereClause.AppendLine("AND " + mfDateIso + " <= @dateTo");

                            void BindParams(SqliteCommand c)
                            {
                                if (batchUseRange)
                                {
                                    c.Parameters.AddWithValue("@batchStart", batchKey);
                                    c.Parameters.AddWithValue("@batchEnd", batchKey + "\uFFFF");
                                }
                                else if (!string.IsNullOrEmpty(batchKey)) c.Parameters.AddWithValue("@batchLike", batchKey + "%");
                                if (!string.IsNullOrEmpty(partKey)) c.Parameters.AddWithValue("@partLike", "%" + partKey + "%");
                                if (dFrom.HasValue) c.Parameters.AddWithValue("@dateFrom", dFrom.Value.ToString("yyyy-MM-dd"));
                                if (dTo.HasValue) c.Parameters.AddWithValue("@dateTo", dTo.Value.ToString("yyyy-MM-dd"));
                            }

                            sw.Restart();
                            using (var countCmd = new SqliteCommand("SELECT COUNT(*) FROM qmir_det " + whereClause, conn))
                            {
                                BindParams(countCmd);
                                totalCount = Convert.ToInt64(countCmd.ExecuteScalar());
                            }
                            countMs = sw.ElapsedMilliseconds;
                            LogPerf($"Count: {countMs}ms (total={totalCount})");

                            pages = Math.Max(1, (int)Math.Ceiling(totalCount / (double)PageSize));
                            actualPage = Math.Clamp(requestedPage, 1, pages);
                            int offset = (actualPage - 1) * PageSize;

                            bool useDeferredJoin = string.IsNullOrEmpty(partKey) && !dFrom.HasValue && !dTo.HasValue
                                && (string.IsNullOrEmpty(batchKey) || batchUseRange);

                            var sql = new StringBuilder();
                            sql.AppendLine("SELECT ");
                            sql.AppendLine("    qmir_batch AS [batch no], ");
                            sql.AppendLine("    qmir_no AS [no], ");
                            sql.AppendLine("    qmir_charac AS [Characteristic], ");
                            sql.AppendLine(DisplayValuesSql + ",");
                            sql.AppendLine("    qmir_uom AS [UoM], ");
                            sql.AppendLine("    qmir_part AS [part], ");
                            sql.AppendLine("    qmir_mf_date AS [mfdate], ");
                            sql.AppendLine("    qmir_reg_date AS [reg_date], ");
                            sql.AppendLine("    qmir_upd_date AS [upd_date] ");
                            if (useDeferredJoin)
                            {
                                sql.AppendLine("FROM (SELECT rowid AS _rid FROM qmir_det " + whereClause);
                                sql.AppendLine("      ORDER BY qmir_batch COLLATE NOCASE DESC, qmir_no DESC LIMIT @limit OFFSET @offset) _p");
                                sql.AppendLine("JOIN qmir_det ON qmir_det.rowid = _p._rid");
                                sql.AppendLine("ORDER BY qmir_batch COLLATE NOCASE DESC, qmir_no DESC");
                            }
                            else
                            {
                                sql.AppendLine("FROM qmir_det " + whereClause);
                                sql.AppendLine("ORDER BY qmir_batch COLLATE NOCASE DESC, qmir_no DESC LIMIT @limit OFFSET @offset");
                            }

                            sw.Restart();
                            using (var cmd = new SqliteCommand(sql.ToString(), conn))
                            {
                                BindParams(cmd);
                                cmd.Parameters.AddWithValue("@limit", PageSize);
                                cmd.Parameters.AddWithValue("@offset", offset);
                                using (var reader = cmd.ExecuteReader())
                                {
                                    table = DatabaseManager.LoadTableFast(reader);
                                }
                            }
                            selectMs = sw.ElapsedMilliseconds;
                            LogPerf($"Select: {selectMs}ms (rows={table.Rows.Count})");
                        }
                        return (table, totalCount, actualPage, pages, openMs, idxMs, countMs, selectMs);
                    }));

                    if (reqId != searchRequestId) return;

                    var swUi = System.Diagnostics.Stopwatch.StartNew();
                    totalRowCount = queryResult.totalCount;
                    totalPages = queryResult.pages;
                    currentPage = queryResult.actualPage;
                    resultTruncated = false;
                    currentRowLimit = PageSize;
                    _dtSource = queryResult.table;
                    _dataGrid.AutoGenerateColumns = true;
                    _dataGrid.ItemsSource = null;
                    _dataGrid.ItemsSource = _dtSource.DefaultView;
                    if (_dataGrid.Items.Count > 0) _dataGrid.ScrollIntoView(_dataGrid.Items[0]);
                    outerBar.IsEnabled = true;
                    pagerBar.IsEnabled = true;
                    loadingOverlay.Visibility = Visibility.Collapsed;
                    Cursor = null;
                    updatePagerUi();
                    refreshArchiveCount();
                    watchTable(_dtSource);
                    _dataGrid.Focus();
                    swUi.Stop();
                    swTotal.Stop();
                    string perf = $"Open {queryResult.openMs}ms | Idx {queryResult.idxMs}ms | Count {queryResult.countMs}ms | Select {queryResult.selectMs}ms | UI {swUi.ElapsedMilliseconds}ms | Total {swTotal.ElapsedMilliseconds}ms";
                    LogPerf($"DONE ({_dtSource.Rows.Count}/{totalRowCount}): {perf}");
                    ReportLoadStatus($"TestResult: 조회 완료 ({_dtSource.Rows.Count:N0}건 / 전체 {totalRowCount:N0}건) [{perf}]");
                }
                catch (Exception ex)
                {
                    if (reqId != searchRequestId) return;
                    outerBar.IsEnabled = true;
                    pagerBar.IsEnabled = true;
                    loadingOverlay.Visibility = Visibility.Collapsed;
                    Cursor = null;
                    updatePagerUi();
                    ReportLoadStatus("TestResult: 조회 실패 - " + ex.Message);
                    if (!DbFailureDialog.TryShow(Window.GetWindow(this), "TestResult 처리", ex, "quality"))
                    QhsErrorDialog.Show($"데이터 조회 중 에러 발생:\n{DatabaseManager.FormatDbError(ex)}", "조회 오류", screen: "TestResult 관리");
                }
            };

            Action<int> goToPage = (targetPage) =>
            {
                int clamped = Math.Clamp(targetPage, 1, Math.Max(1, totalPages));
                if (clamped == currentPage && _dtSource.Rows.Count > 0)
                {
                    txtPageInput.Text = currentPage.ToString();
                    return;
                }
                currentPage = clamped;
                ActionSearch();
            };

            btnFirstPage.Click += (s, e) => goToPage(1);
            btnPrevPage.Click += (s, e) => goToPage(currentPage - 1);
            btnNextPage.Click += (s, e) => goToPage(currentPage + 1);
            btnLastPage.Click += (s, e) => goToPage(totalPages);
            txtPageInput.KeyDown += (s, e) =>
            {
                if (e.Key != System.Windows.Input.Key.Enter) return;
                e.Handled = true;
                if (int.TryParse(txtPageInput.Text.Trim(), out int p)) goToPage(p);
                else txtPageInput.Text = currentPage.ToString();
            };

            // 기본 단축키 유지 + 화면 전체에서 Ctrl+PageUp(이전 페이지) / Ctrl+PageDown(다음 페이지) 연속 동작
            this.PreviewKeyDown += (s, e) =>
            {
                if (!pagerBar.IsEnabled) return;
                if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.PageUp)
                {
                    e.Handled = true;
                    if (currentPage > 1) goToPage(currentPage - 1);
                }
                else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.PageDown)
                {
                    e.Handled = true;
                    if (currentPage < totalPages) goToPage(currentPage + 1);
                }
            };

            // 데이터 일괄 저장 로직
            Action ActionSave = () =>
            {
                _dataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                _dataGrid.CommitEdit(DataGridEditingUnit.Row, true);

                NormalizeRevertedRows();
                int updateCount = 0;
                int insertCount = 0;
                int deleteCount = 0;

                // Track only explicitly changed batch-wide fields, including edits made by Excel paste.
                var batchChanges = new Dictionary<string, Dictionary<string, object>>(StringComparer.Ordinal);
                foreach (DataRow row in _dtSource.Rows)
                {
                    if (row.RowState != DataRowState.Modified) continue;
                    string batch = Convert.ToString(row["batch no", DataRowVersion.Original]) ?? "";
                    if (batch.Length == 0) continue;
                    foreach (string field in new[] { "part", "mfdate" })
                    {
                        object before = row[field, DataRowVersion.Original];
                        object after = row[field, DataRowVersion.Current];
                        if (SameValue(before, after, field)) continue;
                        if (!batchChanges.TryGetValue(batch, out var changes))
                            batchChanges[batch] = changes = new Dictionary<string, object>();
                        if (changes.TryGetValue(field, out var existing) && !Equals(existing, after))
                        {
                            MessageBox.Show($"Batch {batch}의 {field} 수정값이 서로 다릅니다. 값을 통일한 후 저장해 주세요.",
                                "Batch 일괄 수정", MessageBoxButton.OK, MessageBoxImage.Warning);
                            return;
                        }
                        changes[field] = after;
                    }
                }

                try
                {
                    using (var conn = new SqliteConnection(DatabaseManager.GetConnectionString("quality")))
                    {
                        conn.Open();
                        if (batchChanges.Count > 0)
                        {
                            var info = new StringBuilder();
                            foreach (var entry in batchChanges)
                            {
                                using (var countCmd = new SqliteCommand("SELECT COUNT(*) FROM qmir_det WHERE qmir_batch=@batch", conn))
                                {
                                    countCmd.Parameters.AddWithValue("@batch", entry.Key);
                                    long count = Convert.ToInt64(countCmd.ExecuteScalar());
                                    info.AppendLine($"Batch {entry.Key}: {count}건 ({string.Join(", ", entry.Value.Keys)})");
                                }
                            }
                            if (MessageBox.Show("다음 Batch의 전체 레코드에 수정값을 적용하시겠습니까?\n" + info,
                                "Batch 일괄 수정 확인", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                                return;
                        }
                        var actor = QcsAuditLog.RequireActor(this);
                        using (var tx = conn.BeginTransaction())
                        {
                            int directOutsideBatch = 0;
                            foreach (DataRow row in _dtSource.Rows)
                            {
                                if (row.RowState == DataRowState.Deleted)
                                {
                                    string deleteQuery = "DELETE FROM qmir_det WHERE qmir_batch = @BatchKey AND qmir_no = @NoKey;";
                                    using (var cmd = new SqliteCommand(deleteQuery, conn, tx))
                                    {
                                        cmd.Parameters.AddWithValue("@BatchKey", row["batch no", DataRowVersion.Original]);
                                        cmd.Parameters.AddWithValue("@NoKey", row["no", DataRowVersion.Original]);
                                        int deleted = cmd.ExecuteNonQuery();
                                        deleteCount += deleted;
                                        directOutsideBatch += deleted;
                                    }
                                }
                                else if (row.RowState == DataRowState.Modified)
                                {
                                    int updated = UpdateChangedFields(conn, tx, row, actor.WindowsId);
                                    updateCount += updated;
                                    string batchKey = row["batch no"]?.ToString() ?? "";
                                    if (!batchChanges.ContainsKey(batchKey)) directOutsideBatch += updated;
                                }
                                else if (row.RowState == DataRowState.Added)
                                {
                                    if (row["batch no"] == DBNull.Value || string.IsNullOrEmpty(row["batch no"].ToString())) continue;
                                    if (row["no"] == DBNull.Value || string.IsNullOrEmpty(row["no"].ToString())) continue;

                                    string insertQuery = @"
                                        INSERT INTO qmir_det (
                                            qmir_batch, qmir_no, qmir_charac, qmir_first_value, 
                                            qmir_last_value, qmir_ltol, qmir_utol, qmir_uom, 
                                            qmir_part, qmir_mf_date, qmir_reg_date, qmir_upd_date, qmir_reg_psn, qmir_upd_psn
                                        ) VALUES (
                                            @Batch, @No, @Charac, @FirstVal, 
                                            @LastVal, @Ltol, @Utol, @Uom, 
                                            @Part, @MfDate, @Today, @Today, @Actor, @Actor
                                        );";

                                    using (var cmd = new SqliteCommand(insertQuery, conn, tx))
                                    {
                                        cmd.Parameters.AddWithValue("@Batch", row["batch no"]);
                                        cmd.Parameters.AddWithValue("@No", row["no"]);
                                        cmd.Parameters.AddWithValue("@Charac", row["Characteristic"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@FirstVal", ToDbDouble(row["First Value"]));
                                        cmd.Parameters.AddWithValue("@LastVal", ToDbDouble(row["Last Value"]));
                                        cmd.Parameters.AddWithValue("@Ltol", ToDbDouble(row["Lower Limit"]));
                                        cmd.Parameters.AddWithValue("@Utol", ToDbDouble(row["Upper Limit"]));
                                        cmd.Parameters.AddWithValue("@Uom", row["UoM"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@Part", row["part"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@MfDate", row["mfdate"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@Today", DateTime.Today.ToString("yy/MM/dd"));
                                        cmd.Parameters.AddWithValue("@Actor", actor.WindowsId);
                                        int inserted = cmd.ExecuteNonQuery();
                                        insertCount += inserted;
                                        string batchKey = row["batch no"]?.ToString() ?? "";
                                        if (!batchChanges.ContainsKey(batchKey)) directOutsideBatch += inserted;
                                    }
                                }
                            }
                            int propagated = 0;
                            foreach (var entry in batchChanges)
                            {
                                var sets = new List<string>();
                                if (entry.Value.ContainsKey("part")) sets.Add("qmir_part = @part");
                                if (entry.Value.ContainsKey("mfdate")) sets.Add("qmir_mf_date = @mfdate");
                                sets.Add("qmir_upd_date = @today");
                                // Already matching rows in the same batch keep their last editor.
                                string changed = string.Join(" OR ", entry.Value.Keys.Select(
                                    key => key == "part" ? "qmir_part IS NOT @part" : "qmir_mf_date IS NOT @mfdate"));
                                sets.Add($"qmir_upd_psn = CASE WHEN {changed} THEN @actor ELSE qmir_upd_psn END");
                                using (var cmd = new SqliteCommand("UPDATE qmir_det SET " + string.Join(", ", sets) + " WHERE qmir_batch = @batch", conn, tx))
                                {
                                    cmd.Parameters.AddWithValue("@batch", entry.Key);
                                    cmd.Parameters.AddWithValue("@actor", actor.WindowsId);
                                    cmd.Parameters.AddWithValue("@today", DateTime.Today.ToString("yy/MM/dd"));
                                    if (entry.Value.TryGetValue("part", out var part)) cmd.Parameters.AddWithValue("@part", part ?? DBNull.Value);
                                    if (entry.Value.TryGetValue("mfdate", out var mfdate)) cmd.Parameters.AddWithValue("@mfdate", mfdate ?? DBNull.Value);
                                    propagated += cmd.ExecuteNonQuery();
                                }
                            }
                            int affected = propagated + directOutsideBatch;
                            if (affected > 0)
                                QcsAuditLog.RecordCompletedChange(tx, actor, MainWindow.AuditProgram("TestResult 관리"),
                                    "TABLE_SAVE", "qmir_det", affected, new { insertCount, updateCount, deleteCount,
                                        batchChanges, changes = QcsAuditLog.DescribeRows(_dtSource, true, "batch no", "no") });
                            tx.Commit();
                        }
                    }

                    if (updateCount > 0 || insertCount > 0 || deleteCount > 0 || _dtSource.Rows.Count > 0)
                    {
                        MessageBox.Show($"실험 결과 저장이 완료되었습니다!\n(수정: {updateCount}건, 추가: {insertCount}건, 삭제: {deleteCount}건)", "저장 완료", MessageBoxButton.OK, MessageBoxImage.Information);
                        skipDiscardOnce = true; // 저장 완료: 기존 DataTable 전체 AcceptChanges 이벤트 폭주 방지
                        ActionSearch();
                    }
                    else
                    {
                        MessageBox.Show("변경된 데이터가 없습니다.", "알림", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
                catch (Exception ex)
                {
                    if (!DbFailureDialog.TryShow(Window.GetWindow(this), "TestResult 처리", ex, "quality"))
                    QhsErrorDialog.Show($"데이터 저장 중 오류가 발생했습니다:\n{DatabaseManager.FormatDbError(ex)}", "저장 오류", screen: "TestResult 관리");
                }
            };

            // 선택삭제 마우스 이벤트 결합
            btnDelete.Click += (s, e) =>
            {
                if (_dataGrid.SelectedItems.Count == 0)
                {
                    MessageBox.Show("삭제할 결과 행을 선택해 주세요.", "알림", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (MessageBox.Show("선택한 행들을 화면에서 제거하시겠습니까?\n(최종 DB 반영은 '저장' 버튼을 누르셔야 처리됩니다.)", "삭제 확인", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                {
                    System.Collections.ArrayList selectedList = new System.Collections.ArrayList(_dataGrid.SelectedItems);
                    foreach (var item in selectedList)
                    {
                        if (item is DataRowView rowView)
                        {
                            rowView.Row.Delete();
                        }
                    }
                }
            };

            // 엑셀 화면 직출력 기능 (현재 조회 조건의 전체 데이터 출력)
            btnExport.Click += async (s, e) =>
            {
                if (_dtSource == null || _dtSource.Rows.Count == 0)
                {
                    MessageBox.Show("출력할 데이터가 없습니다.", "알림", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                string batchKey = txtBatch.Text.Trim();
                string partKey = txtPart.Text.Trim();
                DateTime? dFrom = dateFrom.SelectedDate;
                DateTime? dTo = dateTo.SelectedDate;

                outerBar.IsEnabled = false;
                pagerBar.IsEnabled = false;
                loadingOverlay.Visibility = Visibility.Visible;
                Cursor = System.Windows.Input.Cursors.Wait;
                ReportLoadStatus("TestResult: 전체 데이터 엑셀 출력 준비 중...");

                dynamic? excelApp = null;
                dynamic? wb = null;
                dynamic? ws = null;

                try
                {
                    DataTable exportTable = await System.Threading.Tasks.Task.Run(() =>
                    {
                        var table = new DataTable();
                        using (var conn = new SqliteConnection(DatabaseManager.GetConnectionString("quality")))
                        {
                            conn.Open();
                            const string mfDateIso = @"(CASE
                                WHEN qmir_mf_date GLOB '[0-9][0-9]/[0-9][0-9]/[0-9][0-9]'
                                    THEN '20' || substr(qmir_mf_date,1,2) || '-' || substr(qmir_mf_date,4,2) || '-' || substr(qmir_mf_date,7,2)
                                WHEN qmir_mf_date GLOB '[0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]*'
                                    THEN substr(qmir_mf_date,1,10)
                                WHEN qmir_mf_date GLOB '[0-9][0-9]/[0-9][0-9]/[0-9][0-9][0-9][0-9]'
                                    THEN substr(qmir_mf_date,7,4) || '-' || substr(qmir_mf_date,4,2) || '-' || substr(qmir_mf_date,1,2)
                                ELSE NULL END)";
                            var whereClause = new StringBuilder("WHERE 1=1 ");
                            if (!string.IsNullOrEmpty(batchKey)) whereClause.AppendLine("AND qmir_batch LIKE @batchLike");
                            if (!string.IsNullOrEmpty(partKey)) whereClause.AppendLine("AND qmir_part LIKE @partLike");
                            if (dFrom.HasValue) whereClause.AppendLine("AND " + mfDateIso + " >= @dateFrom");
                            if (dTo.HasValue) whereClause.AppendLine("AND " + mfDateIso + " <= @dateTo");

                            const string noNatural = @"CASE
                                WHEN qmir_no <> '' AND qmir_no NOT GLOB '*[^0-9]*' THEN CAST(qmir_no AS INTEGER)
                                WHEN instr(qmir_no, '/') > 0 AND
                                     substr(qmir_no, length(rtrim(qmir_no, '0123456789')) + 1) <> ''
                                     THEN CAST(substr(qmir_no, length(rtrim(qmir_no, '0123456789')) + 1) AS INTEGER)
                                ELSE NULL END";

                            var sql = new StringBuilder();
                            sql.AppendLine("SELECT ");
                            sql.AppendLine("    qmir_batch AS [batch no], ");
                            sql.AppendLine("    qmir_no AS [no], ");
                            sql.AppendLine("    qmir_charac AS [Characteristic], ");
                            sql.AppendLine("    printf('%.5f', qmir_first_value) AS [First Value], ");
                            sql.AppendLine("    printf('%.5f', qmir_last_value) AS [Last Value], ");
                            sql.AppendLine("    printf('%.5f', qmir_ltol) AS [Lower Limit], ");
                            sql.AppendLine("    printf('%.5f', qmir_utol) AS [Upper Limit], ");
                            sql.AppendLine("    qmir_uom AS [UoM], ");
                            sql.AppendLine("    qmir_part AS [part], ");
                            sql.AppendLine("    qmir_mf_date AS [mfdate], ");
                            sql.AppendLine("    qmir_reg_date AS [reg_date], ");
                            sql.AppendLine("    qmir_upd_date AS [upd_date] ");
                            sql.AppendLine("FROM qmir_det " + whereClause);
                            sql.AppendLine(@"ORDER BY COALESCE(NULLIF(qmir_upd_date,''), qmir_reg_date) DESC,
                                qmir_batch ASC,
                                CASE WHEN qmir_no <> '' AND qmir_no NOT GLOB '*[^0-9]*' THEN ''
                                     WHEN instr(qmir_no,'/') > 0 THEN rtrim(qmir_no, '0123456789')
                                     ELSE qmir_no END ASC,");
                            sql.AppendLine(noNatural + " ASC, qmir_no ASC");

                            using (var cmd = new SqliteCommand(sql.ToString(), conn))
                            {
                                if (!string.IsNullOrEmpty(batchKey)) cmd.Parameters.AddWithValue("@batchLike", batchKey + "%");
                                if (!string.IsNullOrEmpty(partKey)) cmd.Parameters.AddWithValue("@partLike", "%" + partKey + "%");
                                if (dFrom.HasValue) cmd.Parameters.AddWithValue("@dateFrom", dFrom.Value.ToString("yyyy-MM-dd"));
                                if (dTo.HasValue) cmd.Parameters.AddWithValue("@dateTo", dTo.Value.ToString("yyyy-MM-dd"));
                                using (var reader = cmd.ExecuteReader())
                                    table = DatabaseManager.LoadTableFast(reader);
                            }
                        }
                        return table;
                    });

                    if (exportTable.Rows.Count == 0)
                    {
                        MessageBox.Show("출력할 데이터가 없습니다.", "알림", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    excelApp = QhsExcelHelper.CreateApplication();
                    excelApp.Visible = false;
                    excelApp.DisplayAlerts = false;

                    wb = excelApp.Workbooks.Add();
                    ws = wb.Sheets[1];
                    ws.Name = "TestResult_View";

                    int colCount = exportTable.Columns.Count;
                    int totalRows = exportTable.Rows.Count;

                    var headerRow = new object[1, colCount];
                    for (int c = 0; c < colCount; c++)
                        headerRow[0, c] = exportTable.Columns[c].ColumnName;
                    ws.Range[ws.Cells[1, 1], ws.Cells[1, colCount]].Value2 = headerRow;

                    const int chunkSize = 10000;
                    for (int start = 0; start < totalRows; start += chunkSize)
                    {
                        int count = Math.Min(chunkSize, totalRows - start);
                        var chunk = new object[count, colCount];
                        for (int r = 0; r < count; r++)
                        {
                            DataRow row = exportTable.Rows[start + r];
                            for (int c = 0; c < colCount; c++)
                                chunk[r, c] = row[c]?.ToString() ?? "";
                        }
                        int excelStart = start + 2;
                        ws.Range[ws.Cells[excelStart, 1], ws.Cells[excelStart + count - 1, colCount]].Value2 = chunk;
                    }

                    excelApp.DisplayAlerts = true;
                    QhsExcelHelper.ShowMaximizedForeground(excelApp);
                    ReportLoadStatus($"TestResult: 엑셀 출력 완료 ({totalRows:N0}건)");

                    wb = null;
                    excelApp = null;
                }
                catch (Exception ex)
                {
                    QhsErrorDialog.Show($"엑셀을 화면에 띄우는 중 오류가 발생했습니다:\n{ex.Message}", "오류", screen: "TestResult 관리");
                    if (wb != null) { try { wb.Close(false); } catch { } finally { QhsExcelHelper.ReleaseComObject(wb); wb = null; } }
                    if (excelApp != null) { excelApp.Quit(); QhsExcelHelper.ReleaseComObject(excelApp); excelApp = null; }
                }
                finally
                {
                    outerBar.IsEnabled = true;
                    pagerBar.IsEnabled = true;
                    loadingOverlay.Visibility = Visibility.Collapsed;
                    Cursor = null;
                }
            };

            // 메인 윈도우에 연결된 뒤 초기 조회하여 공통 상태표시줄을 사용할 수 있게 합니다.
            void InitialSearch(object sender, System.Windows.RoutedEventArgs args)
            {
                Loaded -= InitialSearch;
                ReportLoadStatus("TestResult: 초기 조회 준비 중...");
                ActionSearch();
            }
            Loaded += InitialSearch;

            btnSearch.Click += (s, e) => { currentPage = 1; ActionSearch(); };
            btnAll.Click += (s, e) =>
            {
                // 기존 검색 조건을 보존할 수 있도록 확인 후에만 초기화
                if (!confirmDiscard()) return;
                txtBatch.Clear();
                txtPart.Clear();
                dateFrom.SelectedDate = null;
                dateTo.SelectedDate = null;
                skipDiscardOnce = true;
                currentPage = 1;
                ActionSearch();
            };
            btnSave.Click += (s, e) => ActionSave();
            btnBulk.Click += (s,e) => {
                _dataGrid.CommitEdit(DataGridEditingUnit.Cell,true);
                _dataGrid.CommitEdit(DataGridEditingUnit.Row,true);
                bool dirty = _dtSource.Rows.Cast<DataRow>().Any(r => r.RowState == DataRowState.Deleted || r.RowState == DataRowState.Added || IsChanged(r));
                if (dirty)
                {
                    var answer = MessageBox.Show("저장되지 않은 데이터가 존재합니다. 저장하시겠습니까?\n예: 저장 / 아니요: 저장하지 않음 / 취소", "미저장 데이터",MessageBoxButton.YesNoCancel,MessageBoxImage.Question);
                    if (answer == MessageBoxResult.Cancel) return;
                    if (answer == MessageBoxResult.Yes) { ActionSave(); if (_dtSource.Rows.Cast<DataRow>().Any(r => r.RowState == DataRowState.Deleted || r.RowState == DataRowState.Added || IsChanged(r))) return; }
                    else { _dtSource.RejectChanges(); updateStatus(); }
                }
                var win = new TestResultBatchWindow { Owner = Window.GetWindow(this) };
                win.ShowDialog();
                if (win.SavedAnything) { skipDiscardOnce = true; ActionSearch(); }
            };
            btnArchive.Click += (s,e) => {
                if (!confirmDiscard()) return;
                var win = new TestResultArchiveWindow(txtBatch.Text.Trim(), dateFrom.SelectedDate, dateTo.SelectedDate, _readOnly) { Owner = Window.GetWindow(this) };
                win.ShowDialog(); if (win.Restored) { skipDiscardOnce = true; ActionSearch(); } else refreshArchiveCount();
            };
            btnMoveArchive.Click += (s,e) => {
                if (!confirmDiscard()) return;
                var dlg = new TestResultArchiveMoveWindow { Owner = Window.GetWindow(this) };
                dlg.ShowDialog();
                if (dlg.MovedAnything) { skipDiscardOnce = true; ActionSearch(); }
                else refreshArchiveCount();
            };
            txtBatch.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) { currentPage = 1; ActionSearch(); } };
            txtPart.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) { currentPage = 1; ActionSearch(); } };

            return mainPanel;
        }

        private void PropagateBatchFields()
        {
            if (_dtSource == null) return;
            var changes = new Dictionary<string,Dictionary<string,object>>(StringComparer.Ordinal);
            foreach (DataRow r in _dtSource.Rows)
            {
                if (r.RowState != DataRowState.Modified || !r.HasVersion(DataRowVersion.Original)) continue;
                string batch = Convert.ToString(r["batch no"]) ?? "";
                foreach (string field in new[]{"part","mfdate"})
                {
                    if (SameValue(r[field,DataRowVersion.Original],r[field],field)) continue;
                    if (!changes.TryGetValue(batch,out var fields)) changes[batch]=fields=new Dictionary<string,object>();
                    fields[field]=r[field];
                }
            }
            foreach (DataRow r in _dtSource.Rows)
            {
                if (r.RowState == DataRowState.Deleted) continue;
                if (!changes.TryGetValue(Convert.ToString(r["batch no"]) ?? "",out var fields)) continue;
                foreach (var change in fields) if (!SameValue(r[change.Key],change.Value,change.Key)) r[change.Key]=change.Value;
            }
        }
        private static IEnumerable<T> VisibleDescendants<T>(DependencyObject parent) where T : DependencyObject
        {
            for (int i=0;i<VisualTreeHelper.GetChildrenCount(parent);i++)
            {
                var child=VisualTreeHelper.GetChild(parent,i);
                if (child is T match) yield return match;
                foreach (var nested in VisibleDescendants<T>(child)) yield return nested;
            }
        }
        private void HighlightChangedCells()
        {
            if (_dataGrid == null || _dtSource == null) return;
            // Visit realized cells only; do not iterate hundreds of thousands of virtualized rows.
            foreach (var cell in VisibleDescendants<DataGridCell>(_dataGrid))
            {
                var row = FindParent<DataGridRow>(cell);
                if (row?.Item is not DataRowView rv || cell.Column is not DataGridBoundColumn col || col.Binding is not Binding binding) continue;
                string name = binding.Path?.Path?.Trim('[',']') ?? "";
                if (!rv.Row.Table.Columns.Contains(name)) continue;
                bool changed = rv.Row.RowState == DataRowState.Modified && rv.Row.HasVersion(DataRowVersion.Original)
                    && !SameValue(rv.Row[name,DataRowVersion.Original],rv.Row[name],name);
                if (changed) cell.Background = new SolidColorBrush(Color.FromRgb(255,105,105));
                else cell.ClearValue(DataGridCell.BackgroundProperty);
            }
        }
        private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
        {
            DependencyObject? current = child;
            while (current != null)
            {
                if (current is T found) return found;
                current = VisualTreeHelper.GetParent(current);
            }
            return null;
        }

        // 🎯 [핵심 기능] 시작 열(Column) 인덱스 추적 및 메일 HTML/일반 TSV 복사-붙여넣기 완벽 대응
        private void DataGrid_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.V && (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == System.Windows.Input.ModifierKeys.Control)
            {
                e.Handled = true; // WPF 순정 붙여넣기 차단

                List<List<string>>? parsedTable = null;

                // 1. 아웃룩/웹메일 HTML 표 우선 파싱
                if (Clipboard.ContainsData(DataFormats.Html))
                {
                    string? htmlText = Clipboard.GetData(DataFormats.Html) as string;
                    if (!string.IsNullOrEmpty(htmlText))
                    {
                        parsedTable = ParseHtmlTable(htmlText);
                    }
                }

                // 2. HTML 실패 시 일반 텍스트(TSV) 파싱
                if (parsedTable == null || parsedTable.Count == 0)
                {
                    string clipboardText = Clipboard.GetText();
                    if (string.IsNullOrWhiteSpace(clipboardText)) return;
                    parsedTable = ParseTsvWithQuotes(clipboardText);
                }

                if (parsedTable == null || parsedTable.Count == 0) return;

                // Paste into existing visible rows and editable columns only.
                _dataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                _dataGrid.CommitEdit(DataGridEditingUnit.Row, true);
                int startRowIndex = _dataGrid.CurrentItem == null ? _dataGrid.SelectedIndex : _dataGrid.Items.IndexOf(_dataGrid.CurrentItem);
                if (startRowIndex < 0) return;
                int startColumnIndex = _dataGrid.CurrentCell.IsValid && _dataGrid.CurrentCell.Column != null
                    ? _dataGrid.CurrentCell.Column.DisplayIndex : 0;
                var visibleRows = _dataGrid.Items.OfType<DataRowView>().ToList();
                var orderedColumns = _dataGrid.Columns.OrderBy(c => c.DisplayIndex).ToList();
                try
                {
                    for (int i = 0; i < parsedTable.Count && startRowIndex + i < visibleRows.Count; i++)
                    {
                        var targetRow = visibleRows[startRowIndex + i].Row;
                        if (targetRow.RowState == DataRowState.Deleted) continue;
                        for (int j = 0; j < parsedTable[i].Count && startColumnIndex + j < orderedColumns.Count; j++)
                        {
                            var col = orderedColumns[startColumnIndex + j];
                            if (col.IsReadOnly || col is not DataGridBoundColumn bound || bound.Binding is not Binding binding) continue;
                            string name = binding.Path?.Path?.Trim('[', ']') ?? "";
                            if (!_dtSource.Columns.Contains(name) || name == "batch no" || name == "no") continue;
                            string value = parsedTable[i][j].Trim();
                            targetRow[name] = value;
                        }
                    }
                    NormalizeRevertedRows();
                    HighlightChangedCells();
                }
                catch (Exception ex)
                {
                    QhsErrorDialog.Show("붙여넣기 오류: " + ex.Message, "오류", screen: "TestResult 관리");
                }

            }
        }

        /// <summary>
        /// 🎯 메일/웹 HTML 표 구조(tr, td)를 직접 추출하는 파서
        /// </summary>
        private List<List<string>> ParseHtmlTable(string html)
        {
            var table = new List<List<string>>();

            try
            {
                var trMatches = System.Text.RegularExpressions.Regex.Matches(
                    html, @"<tr[^>]*>(.*?)</tr>", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                foreach (System.Text.RegularExpressions.Match trMatch in trMatches)
                {
                    var row = new List<string>();
                    var tdMatches = System.Text.RegularExpressions.Regex.Matches(
                        trMatch.Groups[1].Value, @"<t[dh][^>]*>(.*?)</t[dh]>", System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

                    foreach (System.Text.RegularExpressions.Match tdMatch in tdMatches)
                    {
                        string cellHtml = tdMatch.Groups[1].Value;
                        string cellText = System.Text.RegularExpressions.Regex.Replace(cellHtml, @"<[^>]+>", "").Trim();
                        cellText = System.Net.WebUtility.HtmlDecode(cellText);
                        cellText = System.Text.RegularExpressions.Regex.Replace(cellText, @"\s+", " ").Trim();
                        row.Add(cellText);
                    }

                    if (row.Count > 0 && row.Exists(s => !string.IsNullOrEmpty(s)))
                    {
                        table.Add(row);
                    }
                }
            }
            catch { }

            return table;
        }

        /// <summary>
        /// 🎯 일반 TSV(텍스트) 파서 (쌍따옴표 내 줄바꿈 보존)
        /// </summary>
        private List<List<string>> ParseTsvWithQuotes(string text)
        {
            var result = new List<List<string>>();
            var currentRow = new List<string>();
            var currentCell = new System.Text.StringBuilder();
            bool inQuotes = false;

            string normalized = text.Replace("\r\n", "\n").Replace("\r", "\n");

            for (int i = 0; i < normalized.Length; i++)
            {
                char c = normalized[i];

                if (c == '"')
                {
                    if (inQuotes && i + 1 < normalized.Length && normalized[i + 1] == '"')
                    {
                        currentCell.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = !inQuotes;
                    }
                }
                else if (c == '\t' && !inQuotes)
                {
                    currentRow.Add(currentCell.ToString().Trim());
                    currentCell.Clear();
                }
                else if (c == '\n' && !inQuotes)
                {
                    currentRow.Add(currentCell.ToString().Trim());
                    currentCell.Clear();

                    if (currentRow.Exists(s => !string.IsNullOrWhiteSpace(s)))
                    {
                        result.Add(currentRow);
                    }
                    currentRow = new List<string>();
                }
                else
                {
                    currentCell.Append(c);
                }
            }

            if (currentCell.Length > 0 || currentRow.Count > 0)
            {
                currentRow.Add(currentCell.ToString().Trim());
                if (currentRow.Exists(s => !string.IsNullOrWhiteSpace(s)))
                {
                    result.Add(currentRow);
                }
            }

            return result;
        }
    }
}
