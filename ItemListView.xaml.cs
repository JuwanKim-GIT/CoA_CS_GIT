using Microsoft.Data.Sqlite;
using System;
using System.Data;
using System.Text;
using System.Windows;
using System.Windows.Controls;

using DataFormats = System.Windows.DataFormats;

// 🎯 [WPF 전용 매싱 완벽 잠금] MessageBox와 Clipboard 별칭 최종 추가
using UserControl = System.Windows.Controls.UserControl;
using TextBox = System.Windows.Controls.TextBox;
using Button = System.Windows.Controls.Button;
using DataGrid = System.Windows.Controls.DataGrid;
using Orientation = System.Windows.Controls.Orientation;
using MessageBox = System.Windows.MessageBox;           // ◀ 추가 (MessageBox 모호성 해결)
using Clipboard = System.Windows.Clipboard;             // ◀ 추가 (Clipboard 모호성 해결)

using Excel = NetOffice.ExcelApi;

namespace QCS
{
    public partial class ItemListView : UserControl
    {
        private DataTable _dtSource = new DataTable();
        private DataGrid _dataGrid = new DataGrid();

        private readonly bool _readOnly;

        public ItemListView() : this(false) { }

        public ItemListView(bool readOnly)
        {
            _readOnly = readOnly;
            InitializeComponent();
            this.Content = CreateItemListView();
        }

        private UIElement CreateItemListView()
        {
            DockPanel mainPanel = new DockPanel();

            // 검색/작업 영역: 기존 그리드 및 DB 편집 로직과 독립적으로 구성
            var outerBar = new StackPanel { Margin = new Thickness(10, 10, 10, 5) };
            var searchBar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 7) };
            var actionBar = new DockPanel { LastChildFill = true };
            var actionButtons = new WrapPanel { Orientation = Orientation.Horizontal };
            TextBlock lblSearch1 = new TextBlock { Text = "검색어 1:", VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.DimGray };
            TextBox txtSearch1 = new TextBox { Width = 150, Height = 28,
                VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 16, 4) };
            TextBlock lblSearch2 = new TextBlock { Text = "검색어 2:", VerticalAlignment = VerticalAlignment.Center,
                FontWeight = FontWeights.Bold, Foreground = System.Windows.Media.Brushes.DimGray };
            TextBox txtSearch2 = new TextBox { Width = 150, Height = 28,
                VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 16, 4) };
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

            searchBar.Children.Add(lblSearch1);
            searchBar.Children.Add(txtSearch1);
            searchBar.Children.Add(lblSearch2);
            searchBar.Children.Add(txtSearch2);
            searchBar.Children.Add(btnSearch);
            searchBar.Children.Add(btnAll);
            Button btnBatchUpsert = new Button { Content = "일괄 등록/수정", Width = 104, Height = 28, Margin = new Thickness(0, 0, 8, 4) };
            if (!_readOnly) actionButtons.Children.Add(btnDelete);
            if (!_readOnly) actionButtons.Children.Add(btnSave);
            actionButtons.Children.Add(btnExport);
            if (!_readOnly) actionButtons.Children.Add(btnBatchUpsert);
            DockPanel.SetDock(actionButtons, Dock.Left);
            actionBar.Children.Add(actionButtons);
            actionBar.Children.Add(lblStatus);
            outerBar.Children.Add(searchBar);
            outerBar.Children.Add(actionBar);
            DockPanel.SetDock(outerBar, Dock.Top);
            mainPanel.Children.Add(outerBar);

            _dataGrid = new DataGrid
            {
                Margin = new Thickness(10, 5, 10, 6),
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
                ClipboardCopyMode = DataGridClipboardCopyMode.ExcludeHeader
            };

            _dataGrid.AutoGeneratingColumn += (s, e) =>
            {
                if (e.PropertyName == "pt2_desc1" || e.PropertyName == "pt2_desc2")
                {
                    e.Column.Width = new DataGridLength(280);
                }

                if (e.PropertyName == "pt2_desc1")
                {
                    _dataGrid.FrozenColumnCount = e.Column.DisplayIndex + 1;
                }
            };

            if (!_readOnly) _dataGrid.PreviewKeyDown += DataGrid_PreviewKeyDown;

            DataTable fullSource = new DataTable();
            QhsGridPager? pager = null;

            // DataRowState 기반 실시간 건수 표시 (추가/수정/삭제 모두 포함)
            Action updateStatus = () =>
            {
                int added = 0, modified = 0, deleted = 0, visible = 0;
                foreach (DataRow row in _dtSource.Rows)
                {
                    switch (row.RowState)
                    {
                        case DataRowState.Added: added++; visible++; break;
                        case DataRowState.Modified: modified++; visible++; break;
                        case DataRowState.Deleted: deleted++; break;
                        default: visible++; break;
                    }
                }
                lblStatus.Text = $"표시: {visible:N0}건 (전체 {fullSource.Rows.Count:N0}건)  │  신규: {added}건  │  수정: {modified}건  │  삭제: {deleted}건";
            };
            Action<DataTable> watchTable = table =>
            {
                table.RowChanged += (sender, args) => updateStatus();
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
                    else if (row.RowState == DataRowState.Modified) modified++;
                    else if (row.RowState == DataRowState.Deleted) deleted++;
                }
                if (added + modified + deleted == 0) return true;
                return MessageBox.Show(
                    $"저장하지 않은 변경 사항이 있습니다.\n신규: {added}건 / 수정: {modified}건 / 삭제: {deleted}건\n계속하면 변경 내용이 사라집니다. 계속하시겠습니까?",
                    "미저장 변경 사항", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
            };

            Action<int, bool> applyPage = (targetPage, checkDiscard) =>
            {
                if (checkDiscard && !confirmDiscard()) return;
                pager?.Update(targetPage, fullSource.Rows.Count);
                int curPage = pager?.CurrentPage ?? 1;
                var sliced = QhsGridPager.SlicePage(fullSource.DefaultView, curPage, QhsGridPager.DefaultPageSize);
                sliced.AcceptChanges();
                _dtSource = sliced;
                _dataGrid.ItemsSource = null;
                _dataGrid.ItemsSource = _dtSource.DefaultView;
                watchTable(_dtSource);
            };

            pager = new QhsGridPager(p => applyPage(p, true));
            DockPanel.SetDock(pager.Bar, Dock.Bottom);
            mainPanel.Children.Add(pager.Bar);
            mainPanel.Children.Add(_dataGrid);

            bool skipDiscardOnce = false;

            // 데이터 조회 로직
            Action ActionSearch = () =>
            {
                if (!skipDiscardOnce && !confirmDiscard()) return;
                skipDiscardOnce = false;
                DataTable loadedTable = new DataTable();
                string key1 = txtSearch1.Text.Trim();
                string key2 = txtSearch2.Text.Trim();

                try
                {
                    using (var conn = new SqliteConnection(DatabaseManager.GetConnectionString("reference")))
                    {
                        conn.Open();
                        StringBuilder sql = new StringBuilder();
                        sql.AppendLine("SELECT ");
                        sql.AppendLine("    pt2_domain, pt2_part, pt2_part_type, pt2_desc1, pt2_desc2, "); // 🎯 pt2_domain 컬럼 명시적 조회 추가
                        sql.AppendLine("    pt2_color_code, pt2_um, pt2_alt_um1,  ");
                        sql.AppendLine("    CAST(pt2_conv1 AS TEXT) AS pt2_conv1, ");
                        sql.AppendLine("    CAST(pt2_shelf AS TEXT) AS pt2_shelf, ");
                        sql.AppendLine("    pt2_mfg_part, pt2_prod_line, ");
                        sql.AppendLine("    CAST(pt2_deci1 AS TEXT) AS pt2_deci1 ");
                        sql.AppendLine("FROM pt2_mstr WHERE 1=1");

                        if (!string.IsNullOrEmpty(key1))
                        {
                            sql.AppendLine(@"AND (pt2_part LIKE @likeKey1 
                                               OR pt2_mfg_part LIKE @likeKey1 
                                               OR pt2_desc1 LIKE @likeKey1 
                                               OR pt2_desc2 LIKE @likeKey1)");
                        }

                        if (!string.IsNullOrEmpty(key2))
                        {
                            sql.AppendLine(@"AND (pt2_part LIKE @likeKey2 
                                               OR pt2_mfg_part LIKE @likeKey2 
                                               OR pt2_desc1 LIKE @likeKey2 
                                               OR pt2_desc2 LIKE @likeKey2)");
                        }

                        using (var cmd = new SqliteCommand(sql.ToString(), conn))
                        {
                            if (!string.IsNullOrEmpty(key1)) cmd.Parameters.AddWithValue("@likeKey1", $"%{key1}%");
                            if (!string.IsNullOrEmpty(key2)) cmd.Parameters.AddWithValue("@likeKey2", $"%{key2}%");

                            using (var reader = cmd.ExecuteReader())
                            {
                                loadedTable.Load(reader);
                            }
                        }
                    }
                    fullSource = loadedTable;
                    applyPage(1, false);
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"데이터 조회 중 에러 발생:\n{ex.Message}", "조회 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };

            // 데이터 일괄 저장 로직
            Action ActionSave = () =>
            {
                _dataGrid.CommitEdit(DataGridEditingUnit.Cell, true);
                _dataGrid.CommitEdit(DataGridEditingUnit.Row, true);

                int updateCount = 0;
                int insertCount = 0;
                int deleteCount = 0;

                try
                {
                    using (var conn = new SqliteConnection(DatabaseManager.GetConnectionString("reference")))
                    {
                        conn.Open();
                        using (var tx = conn.BeginTransaction())
                        {
                            foreach (DataRow row in _dtSource.Rows)
                            {
                                // ① 삭제된 행 처리 (Deleted)
                                if (row.RowState == DataRowState.Deleted)
                                {
                                    // 🎯 pt2_domain + pt2_part 복합 키 조건으로 삭제 타격
                                    string deleteQuery = "DELETE FROM pt2_mstr WHERE pt2_domain = @DomainKey AND pt2_part = @PartKey;";
                                    using (var cmd = new SqliteCommand(deleteQuery, conn, tx))
                                    {
                                        cmd.Parameters.AddWithValue("@DomainKey", row["pt2_domain", DataRowVersion.Original]);
                                        cmd.Parameters.AddWithValue("@PartKey", row["pt2_part", DataRowVersion.Original]);
                                        deleteCount += cmd.ExecuteNonQuery();
                                    }
                                }
                                // ② 수정된 행 처리 (Modified)
                                else if (row.RowState == DataRowState.Modified)
                                {
                                    // 🎯 pt2_domain + pt2_part 복합 키 조건으로 업데이트 타격
                                    string updateQuery = @"
                                        UPDATE pt2_mstr 
                                        SET pt2_part_type = @PartType,
                                            pt2_desc1 = @Desc1,
                                            pt2_desc2 = @Desc2,
                                            pt2_color_code = @ColorCode,
                                            pt2_um = @Um,
                                            pt2_alt_um1 = @AltUm1,
                                            pt2_conv1 = @Conv1,
                                            pt2_shelf = @Shelf,
                                            pt2_mfg_part = @MfgPart,
                                            pt2_prod_line = @ProdLine,
                                            pt2_deci1 = @Deci1
                                        WHERE pt2_domain = @DomainKey AND pt2_part = @PartKey;";

                                    using (var cmd = new SqliteCommand(updateQuery, conn, tx))
                                    {
                                        cmd.Parameters.AddWithValue("@PartType", row["pt2_part_type"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@Desc1", row["pt2_desc1"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@Desc2", row["pt2_desc2"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@ColorCode", row["pt2_color_code"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@Um", row["pt2_um"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@AltUm1", row["pt2_alt_um1"] ?? DBNull.Value);

                                        double.TryParse(row["pt2_conv1"]?.ToString(), out double cVal);
                                        int.TryParse(row["pt2_shelf"]?.ToString(), out int sVal);
                                        double.TryParse(row["pt2_deci1"]?.ToString(), out double d1Val);

                                        cmd.Parameters.AddWithValue("@Conv1", cVal);
                                        cmd.Parameters.AddWithValue("@Shelf", sVal);
                                        cmd.Parameters.AddWithValue("@MfgPart", row["pt2_mfg_part"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@ProdLine", row["pt2_prod_line"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@Deci1", d1Val);

                                        cmd.Parameters.AddWithValue("@DomainKey", row["pt2_domain", DataRowVersion.Original]);
                                        cmd.Parameters.AddWithValue("@PartKey", row["pt2_part", DataRowVersion.Original]);
                                        updateCount += cmd.ExecuteNonQuery();
                                    }
                                }
                                // ③ 새로 추가된 행 처리 (Added)
                                else if (row.RowState == DataRowState.Added)
                                {
                                    // 복합 기본키 누락 방어막
                                    if (row["pt2_domain"] == DBNull.Value || string.IsNullOrEmpty(row["pt2_domain"].ToString())) continue;
                                    if (row["pt2_part"] == DBNull.Value || string.IsNullOrEmpty(row["pt2_part"].ToString())) continue;

                                    string insertQuery = @"
                                        INSERT INTO pt2_mstr (
                                            pt2_domain, pt2_part, pt2_part_type, pt2_desc1, pt2_desc2, 
                                            pt2_color_code, pt2_um, pt2_alt_um1, pt2_conv1, 
                                            pt2_shelf, pt2_mfg_part, pt2_prod_line, pt2_deci1
                                        ) VALUES (
                                            @Domain, @Part, @PartType, @Desc1, @Desc2, 
                                            @ColorCode, @Um, @AltUm1, @Conv1, 
                                            @Shelf, @MfgPart, @ProdLine, @Deci1
                                        );";

                                    using (var cmd = new SqliteCommand(insertQuery, conn, tx))
                                    {
                                        cmd.Parameters.AddWithValue("@Domain", row["pt2_domain"]);
                                        cmd.Parameters.AddWithValue("@Part", row["pt2_part"]);
                                        cmd.Parameters.AddWithValue("@PartType", row["pt2_part_type"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@Desc1", row["pt2_desc1"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@Desc2", row["pt2_desc2"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@ColorCode", row["pt2_color_code"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@Um", row["pt2_um"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@AltUm1", row["pt2_alt_um1"] ?? DBNull.Value);

                                        double.TryParse(row["pt2_conv1"]?.ToString(), out double cVal);
                                        int.TryParse(row["pt2_shelf"]?.ToString(), out int sVal);
                                        double.TryParse(row["pt2_deci1"]?.ToString(), out double d1Val);

                                        cmd.Parameters.AddWithValue("@Conv1", cVal);
                                        cmd.Parameters.AddWithValue("@Shelf", sVal);
                                        cmd.Parameters.AddWithValue("@MfgPart", row["pt2_mfg_part"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@ProdLine", row["pt2_prod_line"] ?? DBNull.Value);
                                        cmd.Parameters.AddWithValue("@Deci1", d1Val);

                                        insertCount += cmd.ExecuteNonQuery();
                                    }
                                }
                            }
                            QcsAuditLog.RecordChange(this, tx, "Item 관리", "TABLE_SAVE", "pt2_mstr",
                                insertCount + updateCount + deleteCount, new { insertCount, updateCount, deleteCount, changes = QcsAuditLog.DescribeRows(_dtSource, true, "pt2_domain", "pt2_part") });
                            tx.Commit();
                        }
                    }

                    if (updateCount > 0 || insertCount > 0 || deleteCount > 0)
                    {
                        MessageBox.Show($"품목 정보 저장이 완료되었습니다!\n(수정: {updateCount}건, 추가: {insertCount}건, 삭제: {deleteCount}건)", "저장 완료", MessageBoxButton.OK, MessageBoxImage.Information);
                        _dtSource.AcceptChanges(); // DB 저장 완료 후 재조회 시 미저장 경고 방지
                        ActionSearch();
                    }
                    else
                    {
                        MessageBox.Show("변경된 데이터가 없습니다.", "알림", MessageBoxButton.OK, MessageBoxImage.Information);
                    }
                }
                catch (Exception ex)
                {
                    if (!DbFailureDialog.TryShow(Window.GetWindow(this), "품목 저장", ex, "reference"))
                    MessageBox.Show($"데이터 저장 중 오류가 발생했습니다:\n{DatabaseManager.FormatDbError(ex)}", "저장 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                }
            };

            // 선택삭제 마우스 이벤트 핸들러
            btnDelete.Click += (s, e) =>
            {
                if (_dataGrid.SelectedItems.Count == 0)
                {
                    MessageBox.Show("삭제할 품목 행을 선택해 주세요.", "알림", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                if (MessageBox.Show("선택한 품목들을 화면에서 제거하시겠습니까?\n(최종 DB 반영은 '저장' 버튼을 누르셔야 처리됩니다.)", "삭제 확인", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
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

            // 아이템 목록 엑셀 화면 직출력 기능
            btnExport.Click += (s, e) =>
            {
                if (_dtSource == null || _dtSource.Rows.Count == 0)
                {
                    MessageBox.Show("출력할 데이터가 없습니다.", "알림", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                Excel.Application? excelApp = null;
                Excel.Workbook? wb = null;
                Excel.Worksheet? ws = null;

                try
                {
                    excelApp = new Excel.Application();
                    excelApp.Visible = false;
                    excelApp.DisplayAlerts = false;

                    wb = excelApp.Workbooks.Add();
                    ws = (Excel.Worksheet)wb.Sheets[1];
                    ws.Name = "ItemList_View";

                    QhsExcelHelper.WriteDataTableFast(ws, fullSource);

                    excelApp.DisplayAlerts = true;
                    QhsExcelHelper.ShowMaximizedForeground(excelApp);

                    wb = null;
                    excelApp = null;
                }
                catch (Exception ex)
                {
                    MessageBox.Show($"엑셀을 화면에 띄우는 중 오류가 발생했습니다:\n{ex.Message}", "오류", MessageBoxButton.OK, MessageBoxImage.Error);
                    if (wb != null) { wb.Dispose(); wb = null; }
                    if (excelApp != null) { excelApp.Quit(); excelApp.Dispose(); excelApp = null; }
                }
            };

            btnSearch.Click += (s, e) => ActionSearch();
            btnAll.Click += (s, e) =>
            {
                // 기존 검색 조건을 보존할 수 있도록 확인 후에만 초기화
                if (!confirmDiscard()) return;
                txtSearch1.Clear();
                txtSearch2.Clear();
                skipDiscardOnce = true;
                ActionSearch();
            };
            btnSave.Click += (s, e) => ActionSave();
            btnBatchUpsert.Click += (s, e) =>
            {
                if (!confirmDiscard()) return;
                string[] cols =
                {
                    "pt2_domain", "pt2_part", "pt2_part_type", "pt2_desc1", "pt2_desc2",
                    "pt2_color_code", "pt2_um", "pt2_alt_um1", "pt2_conv1", "pt2_shelf",
                    "pt2_mfg_part", "pt2_prod_line", "pt2_deci1"
                };
                var dlg = new QhsBatchUpsertWindow(
                    "Item 일괄 등록 / 수정",
                    "Excel에서 복사(Ctrl+C) 후 Ctrl+V 또는 [파일 불러오기]로 입력 후 [DB 저장]을 누르세요.",
                    cols,
                    rows =>
                    {
                        var outcomes = new List<QhsBatchRowOutcome>(rows.Count);
                        int ins = 0, upd = 0;
                        using var conn = new SqliteConnection(DatabaseManager.GetConnectionString("reference"));
                        conn.Open();
                        using var tx = conn.BeginTransaction();
                        foreach (DataRow r in rows)
                        {
                            string domain = Convert.ToString(r["pt2_domain"])?.Trim() ?? "";
                            string part = Convert.ToString(r["pt2_part"])?.Trim() ?? "";
                            if (string.IsNullOrEmpty(part))
                            {
                                outcomes.Add(new QhsBatchRowOutcome(r, "", "pt2_part 값이 비어 있습니다."));
                                continue;
                            }

                            string normPart = part.TrimStart('0');
                            if (normPart.Length == 0) normPart = "0";

                            using var chk = new SqliteCommand(
                                @"SELECT pt2_part FROM pt2_mstr
                                  WHERE pt2_domain = @d
                                    AND (pt2_part = @p OR COALESCE(NULLIF(LTRIM(pt2_part, '0'), ''), '0') = @np)
                                  LIMIT 1;", conn, tx);
                            chk.Parameters.AddWithValue("@d", domain);
                            chk.Parameters.AddWithValue("@p", part);
                            chk.Parameters.AddWithValue("@np", normPart);
                            string? existingPart = Convert.ToString(chk.ExecuteScalar());
                            bool exists = !string.IsNullOrEmpty(existingPart);

                            if (exists)
                            {
                                string uSql = @"UPDATE pt2_mstr SET
                                    pt2_part_type=@pt, pt2_desc1=@d1, pt2_desc2=@d2, pt2_color_code=@cc,
                                    pt2_um=@um, pt2_alt_um1=@aum, pt2_conv1=@c1, pt2_shelf=@sh,
                                    pt2_mfg_part=@mp, pt2_prod_line=@pl, pt2_deci1=@dc1
                                    WHERE pt2_domain=@d AND pt2_part=@p;";
                                using var cmd = new SqliteCommand(uSql, conn, tx);
                                cmd.Parameters.AddWithValue("@d", domain);
                                cmd.Parameters.AddWithValue("@p", existingPart!);
                                cmd.Parameters.AddWithValue("@pt", Convert.ToString(r["pt2_part_type"]) ?? "");
                                cmd.Parameters.AddWithValue("@d1", Convert.ToString(r["pt2_desc1"]) ?? "");
                                cmd.Parameters.AddWithValue("@d2", Convert.ToString(r["pt2_desc2"]) ?? "");
                                cmd.Parameters.AddWithValue("@cc", Convert.ToString(r["pt2_color_code"]) ?? "");
                                cmd.Parameters.AddWithValue("@um", Convert.ToString(r["pt2_um"]) ?? "");
                                cmd.Parameters.AddWithValue("@aum", Convert.ToString(r["pt2_alt_um1"]) ?? "");
                                cmd.Parameters.AddWithValue("@c1", Convert.ToString(r["pt2_conv1"]) ?? "");
                                cmd.Parameters.AddWithValue("@sh", Convert.ToString(r["pt2_shelf"]) ?? "");
                                cmd.Parameters.AddWithValue("@mp", Convert.ToString(r["pt2_mfg_part"]) ?? "");
                                cmd.Parameters.AddWithValue("@pl", Convert.ToString(r["pt2_prod_line"]) ?? "");
                                cmd.Parameters.AddWithValue("@dc1", Convert.ToString(r["pt2_deci1"]) ?? "");
                                cmd.ExecuteNonQuery();
                                upd++;
                                outcomes.Add(new QhsBatchRowOutcome(r, "수정", ""));
                            }
                            else
                            {
                                string iSql = @"INSERT INTO pt2_mstr
                                    (pt2_domain, pt2_part, pt2_part_type, pt2_desc1, pt2_desc2, pt2_color_code,
                                     pt2_um, pt2_alt_um1, pt2_conv1, pt2_shelf, pt2_mfg_part, pt2_prod_line, pt2_deci1)
                                    VALUES (@d, @p, @pt, @d1, @d2, @cc, @um, @aum, @c1, @sh, @mp, @pl, @dc1);";
                                using var cmd = new SqliteCommand(iSql, conn, tx);
                                cmd.Parameters.AddWithValue("@d", domain);
                                cmd.Parameters.AddWithValue("@p", part);
                                cmd.Parameters.AddWithValue("@pt", Convert.ToString(r["pt2_part_type"]) ?? "");
                                cmd.Parameters.AddWithValue("@d1", Convert.ToString(r["pt2_desc1"]) ?? "");
                                cmd.Parameters.AddWithValue("@d2", Convert.ToString(r["pt2_desc2"]) ?? "");
                                cmd.Parameters.AddWithValue("@cc", Convert.ToString(r["pt2_color_code"]) ?? "");
                                cmd.Parameters.AddWithValue("@um", Convert.ToString(r["pt2_um"]) ?? "");
                                cmd.Parameters.AddWithValue("@aum", Convert.ToString(r["pt2_alt_um1"]) ?? "");
                                cmd.Parameters.AddWithValue("@c1", Convert.ToString(r["pt2_conv1"]) ?? "");
                                cmd.Parameters.AddWithValue("@sh", Convert.ToString(r["pt2_shelf"]) ?? "");
                                cmd.Parameters.AddWithValue("@mp", Convert.ToString(r["pt2_mfg_part"]) ?? "");
                                cmd.Parameters.AddWithValue("@pl", Convert.ToString(r["pt2_prod_line"]) ?? "");
                                cmd.Parameters.AddWithValue("@dc1", Convert.ToString(r["pt2_deci1"]) ?? "");
                                cmd.ExecuteNonQuery();
                                ins++;
                                outcomes.Add(new QhsBatchRowOutcome(r, "신규", ""));
                            }
                        }
                        if (ins > 0) QcsAuditLog.RecordChange(this, tx, "아이템 목록", "ITEM_BATCH_INSERT", "pt2_mstr", ins);
                        if (upd > 0) QcsAuditLog.RecordChange(this, tx, "아이템 목록", "ITEM_BATCH_UPDATE", "pt2_mstr", upd);
                        tx.Commit();
                        return outcomes;
                    });
                dlg.Owner = Window.GetWindow(this);
                dlg.ShowDialog();
                if (dlg.Saved)
                {
                    skipDiscardOnce = true;
                    ActionSearch();
                }
            };
            txtSearch1.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) ActionSearch(); };
            txtSearch2.KeyDown += (s, e) => { if (e.Key == System.Windows.Input.Key.Enter) ActionSearch(); };

            ActionSearch();

            return mainPanel;
        }

        // 🎯 [핵심 기능] 시작 열(Column) 인덱스 추적 및 메일 HTML/일반 TSV 복사-붙여넣기 완벽 대응
        private void DataGrid_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.V && (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Control) == System.Windows.Input.ModifierKeys.Control)
            {
                e.Handled = true; // WPF 순정 기본 셀 붙여넣기 차단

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

                // 3. 현재 선택된 행(Row) 및 열(Column) 시작 위치 추적
                int startRowIndex = _dataGrid.SelectedIndex;
                if (startRowIndex < 0 && _dataGrid.CurrentItem != null)
                {
                    startRowIndex = _dataGrid.Items.IndexOf(_dataGrid.CurrentItem);
                }
                if (startRowIndex < 0) startRowIndex = _dtSource.Rows.Count;

                int startColumnIndex = 0;
                if (_dataGrid.CurrentCell.IsValid && _dataGrid.CurrentCell.Column != null)
                {
                    startColumnIndex = _dataGrid.CurrentCell.Column.DisplayIndex;
                }

                // 4. 추적된 셀 위치부터 데이터 매핑
                for (int i = 0; i < parsedTable.Count; i++)
                {
                    List<string> rowCells = parsedTable[i];
                    int targetRowIndex = startRowIndex + i;

                    DataRow? targetRow = null;

                    // Target 행 찾기 또는 새 행 생성
                    if (targetRowIndex < _dtSource.Rows.Count)
                    {
                        targetRow = _dtSource.Rows[targetRowIndex];
                        if (targetRow.RowState == DataRowState.Deleted) continue;
                    }
                    else
                    {
                        targetRow = _dtSource.NewRow();
                        _dtSource.Rows.Add(targetRow);
                    }

                    // 5. 선택한 열 위치부터 순서대로 매핑하여 붙여넣기
                    for (int j = 0; j < rowCells.Count; j++)
                    {
                        int targetColumnIndex = startColumnIndex + j;

                        if (targetColumnIndex < _dtSource.Columns.Count)
                        {
                            string colName = _dtSource.Columns[targetColumnIndex].ColumnName;
                            string cellVal = rowCells[j].Replace(" ", "").Trim();
                            targetRow[colName] = cellVal;
                        }
                    }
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