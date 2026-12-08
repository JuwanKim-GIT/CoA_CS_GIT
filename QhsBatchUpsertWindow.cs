using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Brushes = System.Windows.Media.Brushes;
using Button = System.Windows.Controls.Button;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;
using DataGrid = System.Windows.Controls.DataGrid;
using HorizontalAlignment = System.Windows.HorizontalAlignment;
using InputKey = System.Windows.Input.Key;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using Orientation = System.Windows.Controls.Orientation;

namespace QCS
{
    internal sealed record QhsBatchRowOutcome(DataRow SourceRow, string Action, string Error);

    /// <summary>ItemListView / CodeListView 공통 일괄 등록/수정 창 (TestResultBatchWindow 동일 상하 2단 구조)</summary>
    internal sealed class QhsBatchUpsertWindow : Window
    {
        private readonly string[] _columns;
        private readonly DataTable _pending;
        private readonly DataTable _results;
        private readonly DataGrid _inputGrid = new DataGrid();
        private readonly DataGrid _resultGrid = new DataGrid();
        private readonly TextBlock _inputCount = new TextBlock();
        private readonly TextBlock _summary = new TextBlock();
        private readonly Func<List<DataRow>, List<QhsBatchRowOutcome>> _onSave;
        private int _inserted, _updated, _unchanged;

        public bool Saved { get; private set; }

        public QhsBatchUpsertWindow(
            string title,
            string guideText,
            string[] columns,
            Func<List<DataRow>, List<QhsBatchRowOutcome>> onSave)
        {
            _columns = columns;
            _onSave = onSave;
            _pending = CreateTable(columns);
            _results = CreateTable(columns);

            Title = title;
            var wa = SystemParameters.WorkArea;
            Width = Math.Min(1360, Math.Max(820, wa.Width * 0.92));
            Height = Math.Min(840, Math.Max(520, wa.Height * 0.90));
            MinWidth = Math.Min(820, wa.Width * 0.80);
            MinHeight = Math.Min(520, wa.Height * 0.75);
            WindowStartupLocation = WindowStartupLocation.CenterScreen;

            var root = new DockPanel { Margin = new Thickness(12) };
            Content = root;

            var footer = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 8, 0, 0)
            };
            var closeBtn = new Button { Content = "닫기", Width = 90, Height = 32 };
            closeBtn.Click += (_, _) => Close();
            footer.Children.Add(closeBtn);
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);

            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(9) });
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            root.Children.Add(grid);

            // 상단 · 저장 전 데이터
            var upper = new DockPanel();
            Grid.SetRow(upper, 0);
            grid.Children.Add(upper);

            var upperBar = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            DockPanel.SetDock(upperBar, Dock.Top);
            upper.Children.Add(upperBar);

            var saveBtn = new Button
            {
                Content = "DB 저장",
                Width = 100,
                Height = 32,
                FontWeight = FontWeights.SemiBold,
                Background = new SolidColorBrush(Color.FromRgb(45, 101, 204)),
                Foreground = Brushes.White
            };
            saveBtn.Click += (_, _) => SavePending();
            DockPanel.SetDock(saveBtn, Dock.Right);
            upperBar.Children.Add(saveBtn);

            var clearBtn = new Button
            {
                Content = "전체 비우기",
                Width = 96,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0)
            };
            clearBtn.Click += (_, _) => { _pending.Rows.Clear(); UpdateSummary(); };
            DockPanel.SetDock(clearBtn, Dock.Right);
            upperBar.Children.Add(clearBtn);

            var importBtn = new Button
            {
                Content = "파일 불러오기",
                Width = 110,
                Height = 32,
                Margin = new Thickness(0, 0, 8, 0)
            };
            importBtn.Click += (_, _) => ImportFile();
            DockPanel.SetDock(importBtn, Dock.Right);
            upperBar.Children.Add(importBtn);

            var label = new StackPanel { Orientation = Orientation.Vertical };
            label.Children.Add(new TextBlock { Text = "상단 · 저장 전 데이터", FontSize = 15, FontWeight = FontWeights.SemiBold });
            _inputCount.Foreground = Brushes.DimGray;
            _inputCount.Text = guideText;
            label.Children.Add(_inputCount);
            upperBar.Children.Add(label);

            SetupGrid(_inputGrid, _pending, upper: true);
            upper.Children.Add(_inputGrid);

            var separator = new Border { Background = Brushes.LightGray, Height = 1, Margin = new Thickness(0, 4, 0, 4) };
            Grid.SetRow(separator, 1);
            grid.Children.Add(separator);

            // 하단 · 처리 결과
            var lower = new DockPanel();
            Grid.SetRow(lower, 2);
            grid.Children.Add(lower);

            _summary.FontWeight = FontWeights.SemiBold;
            _summary.FontSize = 15;
            _summary.Margin = new Thickness(0, 0, 0, 7);
            DockPanel.SetDock(_summary, Dock.Top);
            lower.Children.Add(_summary);

            SetupGrid(_resultGrid, _results, upper: false);
            lower.Children.Add(_resultGrid);

            UpdateSummary();
            PreviewKeyDown += (_, e) =>
            {
                if (e.Key == InputKey.V && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
                {
                    e.Handled = true;
                    PasteText(Clipboard.GetText());
                }
            };
        }

        private static DataTable CreateTable(string[] columns)
        {
            var t = new DataTable();
            foreach (var n in columns) t.Columns.Add(n, typeof(string));
            t.Columns.Add("처리", typeof(string));
            t.Columns.Add("오류 사유", typeof(string));
            return t;
        }

        private static void SetupGrid(DataGrid g, DataTable table, bool upper)
        {
            g.ItemsSource = table.DefaultView;
            g.IsReadOnly = !upper;
            g.CanUserAddRows = false;
            g.CanUserDeleteRows = upper;
            g.AutoGenerateColumns = true;
            g.EnableRowVirtualization = true;
            g.EnableColumnVirtualization = true;
            g.GridLinesVisibility = DataGridGridLinesVisibility.All;
            g.Background = Brushes.White;
            g.AutoGeneratingColumn += (_, e) =>
            {
                if (e.PropertyName == "처리" && upper) { e.Cancel = true; return; }
                if (e.PropertyName == "오류 사유" && !upper) { e.Cancel = true; return; }
                if (e.PropertyName == "처리") e.Column.Width = new DataGridLength(72);
                else if (e.PropertyName == "오류 사유")
                {
                    e.Column.IsReadOnly = true;
                    e.Column.Width = new DataGridLength(1, DataGridLengthUnitType.Star);
                    e.Column.MinWidth = 150;
                }
                else e.Column.Width = DataGridLength.Auto;
            };
            if (upper)
            {
                g.LoadingRow += (_, e) =>
                {
                    e.Row.ClearValue(DataGridRow.BackgroundProperty);
                    e.Row.Dispatcher.BeginInvoke(new Action(() =>
                    {
                        if (e.Row.Item is not DataRowView rv) return;
                        string err = Convert.ToString(rv["오류 사유"]) ?? "";
                        if (!string.IsNullOrEmpty(err))
                            e.Row.Background = new SolidColorBrush(Color.FromRgb(253, 236, 236));
                    }));
                };
            }
        }

        private void PasteText(string? clip)
        {
            if (string.IsNullOrWhiteSpace(clip)) return;
            _inputGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            _inputGrid.CommitEdit(DataGridEditingUnit.Row, true);

            string[] lines = clip.Replace("\r\n", "\n").Replace("\r", "\n")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;

            int startIdx = 0;
            // 첫 줄이 헤더명과 같으면 자동 스킵
            string[] firstCells = lines[0].Split('\t');
            if (firstCells.Length > 0 && string.Equals(firstCells[0].Trim(), _columns[0], StringComparison.OrdinalIgnoreCase))
                startIdx = 1;

            for (int i = startIdx; i < lines.Length; i++)
            {
                string[] cells = lines[i].Split('\t');
                if (cells.All(string.IsNullOrWhiteSpace)) continue;
                DataRow row = _pending.NewRow();
                for (int c = 0; c < _columns.Length; c++)
                    row[c] = c < cells.Length ? cells[c].Trim() : "";
                row["처리"] = "";
                row["오류 사유"] = "";
                _pending.Rows.Add(row);
            }
            UpdateSummary();
        }

        private void ImportFile()
        {
            var dlg = new OpenFileDialog
            {
                Title = "일괄 등록 파일 선택",
                Filter = "Excel/CSV 파일 (*.xlsx;*.xls;*.csv;*.tsv;*.txt)|*.xlsx;*.xls;*.csv;*.tsv;*.txt|Excel 파일 (*.xlsx;*.xls)|*.xlsx;*.xls|CSV/텍스트 파일 (*.csv;*.tsv;*.txt)|*.csv;*.tsv;*.txt|모든 파일 (*.*)|*.*"
            };
            if (dlg.ShowDialog(this) != true) return;
            try
            {
                string ext = Path.GetExtension(dlg.FileName).ToLowerInvariant();
                if (ext == ".xlsx" || ext == ".xls")
                {
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    var rows = new List<string[]>();
                    using (var stream = File.Open(dlg.FileName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var reader = ExcelDataReader.ExcelReaderFactory.CreateReader(stream))
                    {
                        while (reader.Read())
                        {
                            int colCount = Math.Min(reader.FieldCount, _columns.Length);
                            var cells = new string[colCount];
                            bool any = false;
                            for (int i = 0; i < colCount; i++)
                            {
                                object? val = reader.GetValue(i);
                                string text = val is DateTime dt
                                    ? dt.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
                                    : Convert.ToString(val, System.Globalization.CultureInfo.InvariantCulture) ?? "";
                                cells[i] = text.Trim();
                                if (!string.IsNullOrWhiteSpace(cells[i])) any = true;
                            }
                            if (any) rows.Add(cells);
                        }
                    }

                    int startIdx = 0;
                    if (rows.Count > 0 && rows[0].Length > 0 &&
                        string.Equals(rows[0][0], _columns[0], StringComparison.OrdinalIgnoreCase))
                        startIdx = 1;

                    for (int i = startIdx; i < rows.Count; i++)
                    {
                        DataRow row = _pending.NewRow();
                        for (int c = 0; c < _columns.Length; c++)
                            row[c] = c < rows[i].Length ? rows[i][c] : "";
                        row["처리"] = "";
                        row["오류 사유"] = "";
                        _pending.Rows.Add(row);
                    }
                    UpdateSummary();
                }
                else
                {
                    Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                    string content = File.ReadAllText(dlg.FileName, Encoding.UTF8);
                    if (content.Contains('\uFFFD')) content = File.ReadAllText(dlg.FileName, Encoding.GetEncoding(949));
                    if (ext == ".csv") content = content.Replace(',', '\t');
                    PasteText(content);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show("파일 불러오기 실패:\n" + ex.Message, "오류", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void SavePending()
        {
            _inputGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            _inputGrid.CommitEdit(DataGridEditingUnit.Row, true);

            var rows = _pending.Rows.Cast<DataRow>().Where(r => r.RowState != DataRowState.Deleted).ToList();
            if (rows.Count == 0)
            {
                MessageBox.Show("저장할 데이터가 없습니다. Excel에서 복사 후 Ctrl+V로 붙여넣어 주세요.", "알림", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }

            try
            {
                var outcomes = _onSave(rows);
                var toRemove = new List<DataRow>();
                foreach (var o in outcomes)
                {
                    if (!string.IsNullOrEmpty(o.Error))
                    {
                        o.SourceRow["오류 사유"] = o.Error;
                    }
                    else
                    {
                        DataRow done = _results.NewRow();
                        foreach (var col in _columns) done[col] = o.SourceRow[col];
                        done["처리"] = o.Action;
                        done["오류 사유"] = "";
                        _results.Rows.Add(done);
                        if (o.Action == "신규") _inserted++;
                        else if (o.Action == "수정") _updated++;
                        else _unchanged++;
                        toRemove.Add(o.SourceRow);
                        Saved = true;
                    }
                }
                foreach (var r in toRemove) _pending.Rows.Remove(r);
                _inputGrid.Items.Refresh();
                UpdateSummary();
            }
            catch (Exception ex)
            {
                MessageBox.Show("DB 저장 중 오류가 발생했습니다:\n" + DatabaseManager.FormatDbError(ex),
                    "저장 오류", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private void UpdateSummary()
        {
            int pendingCount = _pending.Rows.Count;
            int errCount = _pending.Rows.Cast<DataRow>().Count(r => !string.IsNullOrEmpty(Convert.ToString(r["오류 사유"])));
            _inputCount.Text = $"대기 {pendingCount:N0}건 (오류 {errCount:N0}건) · Excel 복사 후 Ctrl+V 또는 [파일 불러오기]";
            _summary.Text = $"하단 · 처리 결과  (신규 {_inserted:N0}건 / 수정 {_updated:N0}건 / 변경없음 {_unchanged:N0}건)";
        }
    }
}
