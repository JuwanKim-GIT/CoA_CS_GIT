using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Button = System.Windows.Controls.Button;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using DataGrid = System.Windows.Controls.DataGrid;
using MessageBox = System.Windows.MessageBox;
using Orientation = System.Windows.Controls.Orientation;
using SystemColors = System.Windows.SystemColors;
using TextBox = System.Windows.Controls.TextBox;

namespace QCS
{
    internal static class TestResultArchiveStore
    {
        private static readonly string[] Columns = { "no","charac","uom","batch","first_value","last_value","ltol","utol","char1","char2","char3","char4","deci1","deci2","deci3","deci4","upd_date","upd_psn","reg_date","reg_psn","part","mf_date" };

        private static readonly (string Key, string Header)[] GridColumns = {
            ("batch", "Batch No"), ("no", "No"), ("charac", "Chara"), ("uom", "UOM"),
            ("first_value", "first"), ("last_value", "last"), ("ltol", "ltol"), ("utol", "utol"),
            ("part", "part"), ("mf_date", "mf date"), ("reg_date", "등록일"), ("upd_date", "수정일"),
            ("archive_date", "이관일"), ("reg_psn", "regpsn"), ("upd_psn", "updpsn"),
            ("char1", "char1"), ("char2", "char2"), ("char3", "char3"), ("char4", "char4"),
            ("deci1", "deci1"), ("deci2", "deci2"), ("deci3", "deci3"), ("deci4", "deci4")
        };

        internal sealed record Filters(string Batch, DateTime? From, DateTime? To, DateTime? MfFrom, DateTime? MfTo)
        {
            internal bool HasConditions => Batch.Length > 0 || From.HasValue || To.HasValue || MfFrom.HasValue || MfTo.HasValue;
        }

        internal sealed record Page(DataTable Table, long Rows, long Batches, long Number,
            Dictionary<string, long> BatchSizes, string? Snapshot);
        internal sealed record Progress(string Message, int Done = 0, int Total = 0, int Rows = 0, long TotalRows = 0);
        internal sealed class TargetChangedException : InvalidOperationException
        {
            internal TargetChangedException() : base("작업 대상이 변경되었습니다. 다시 조회한 뒤 실행해 주세요. 이동된 데이터는 없습니다.") { }
        }

        internal static string GridHeader(string key) => GridColumns.First(column => column.Key == key).Header;

        private static SqliteConnection Open()
        {
            var connection = new SqliteConnection(DatabaseManager.GetConnectionString("quality"));
            try
            {
                connection.Open();
                return connection;
            }
            catch
            {
                connection.Dispose();
                throw;
            }
        }

        private static bool ArchiveExists(SqliteConnection connection)
        {
            using var command = new SqliteCommand("SELECT 1 FROM sqlite_master WHERE type='table' AND name='qmirh_hist'", connection);
            return command.ExecuteScalar() != null;
        }

        private static readonly object IndexLock = new();
        private static readonly HashSet<string> EnsuredIndexPaths = new(StringComparer.OrdinalIgnoreCase);

        internal static void EnsureBatchIndexes(SqliteConnection connection)
        {
            string key = connection.DataSource ?? "";
            lock (IndexLock)
            {
                if (EnsuredIndexPaths.Contains(key)) return;
            }
            try
            {
                using var active = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_qmir_batch_no ON qmir_det(qmir_batch COLLATE NOCASE, qmir_no)", connection);
                active.ExecuteNonQuery();
                if (ArchiveExists(connection))
                {
                    using var archive = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_qmirh_batch_no ON qmirh_hist(qmirh_batch COLLATE NOCASE, qmirh_no)", connection);
                    archive.ExecuteNonQuery();
                }
                lock (IndexLock)
                {
                    EnsuredIndexPaths.Add(key);
                }
            }
            catch (SqliteException) { }
        }

        private static void EnsureArchive(SqliteConnection connection, SqliteTransaction transaction)
        {
            using var pragma = new SqliteCommand("PRAGMA table_info(qmir_det)", connection, transaction);
            var fields = new List<string>();
            using (var reader = pragma.ExecuteReader())
            {
                while (reader.Read()) fields.Add("qmirh_" + reader.GetString(1).Substring(5) + " " + reader.GetString(2));
            }
            if (fields.Count != Columns.Length)
                throw new InvalidOperationException("qmir_det 필드 구조가 예상과 다릅니다. Archive 생성이 중단되었습니다.");

            fields.Add("qmirh_archive_date TEXT");
            fields.Add("PRIMARY KEY(qmirh_no,qmirh_batch)");
            using var command = new SqliteCommand("CREATE TABLE IF NOT EXISTS qmirh_hist (" + string.Join(",", fields) + ")", connection, transaction);
            command.ExecuteNonQuery();
            using var index = new SqliteCommand("CREATE INDEX IF NOT EXISTS idx_qmirh_batch_no ON qmirh_hist(qmirh_batch COLLATE NOCASE, qmirh_no)", connection, transaction);
            index.ExecuteNonQuery();
        }

        internal static string DateExpression(string field)
        {
            return "(CASE " +
                "WHEN " + field + " GLOB '[0-9][0-9]/[0-9][0-9]/[0-9][0-9]' " +
                "OR " + field + " GLOB '[0-9][0-9]-[0-9][0-9]-[0-9][0-9]' " +
                "THEN '20'||substr(" + field + ",1,2)||'-'||substr(" + field + ",4,2)||'-'||substr(" + field + ",7,2) " +
                "WHEN " + field + " GLOB '[0-9][0-9][0-9][0-9]-[0-9][0-9]-[0-9][0-9]' " +
                "OR " + field + " GLOB '[0-9][0-9][0-9][0-9]/[0-9][0-9]/[0-9][0-9]' " +
                "THEN substr(" + field + ",1,4)||'-'||substr(" + field + ",6,2)||'-'||substr(" + field + ",9,2) " +
                "ELSE NULL END)";
        }

        private static string BatchQuery(bool restoring, Filters filters, SqliteCommand command)
        {
            string prefix = restoring ? "qmirh_" : "qmir_";
            string table = restoring ? "qmirh_hist" : "qmir_det";
            string batch = prefix + "batch";
            string AddRange(string field, string parameter, DateTime? from, DateTime? to)
            {
                var conditions = new List<string>();
                if (from.HasValue)
                {
                    command.Parameters.AddWithValue("@" + parameter + "From", from.Value.ToString("yyyy-MM-dd"));
                    conditions.Add(DateExpression(prefix + field) + " >= @" + parameter + "From");
                }
                if (to.HasValue)
                {
                    command.Parameters.AddWithValue("@" + parameter + "To", to.Value.ToString("yyyy-MM-dd"));
                    conditions.Add(DateExpression(prefix + field) + " <= @" + parameter + "To");
                }
                return conditions.Count == 0 ? "1=1" : string.Join(" AND ", conditions);
            }

            var conditions = new List<string> { batch + " IS NOT NULL", batch + " <> ''" };
            if (filters.Batch.Length > 0)
            {
                conditions.Add(batch + " LIKE @batch");
                command.Parameters.AddWithValue("@batch", filters.Batch + "%");
            }
            var dates = AddRange(restoring ? "archive_date" : "reg_date", "primary", filters.From, filters.To) +
                " AND " + AddRange("mf_date", "mf", filters.MfFrom, filters.MfTo);
            string source = $"SELECT {batch} FROM {table} WHERE {string.Join(" AND ", conditions)}";
            return restoring
                ? $"{source} AND {dates} GROUP BY {batch}"
                : $"{source} GROUP BY {batch} HAVING COUNT(*)=SUM(CASE WHEN {dates} THEN 1 ELSE 0 END)";
        }

        // The main TestResult screen still counts matching archive rows using its own filters.
        internal static (long rows, long batches) CountMatches(string batch, string part, DateTime? from, DateTime? to)
        {
            using var connection = Open();
            if (!ArchiveExists(connection)) return (0, 0);
            using var command = connection.CreateCommand();
            if (batch.Length == 0 && part.Length == 0 && !from.HasValue && !to.HasValue)
            {
                command.CommandText = "SELECT COUNT(*) FROM qmirh_hist";
                return (Convert.ToInt64(command.ExecuteScalar()), 0);
            }
            var conditions = new List<string> { "1=1" };
            if (batch.Length > 0)
            {
                if (!batch.Contains('%') && !batch.Contains('_'))
                {
                    conditions.Add("qmirh_batch COLLATE NOCASE >= @batchStart AND qmirh_batch COLLATE NOCASE < @batchEnd");
                    command.Parameters.AddWithValue("@batchStart", batch);
                    command.Parameters.AddWithValue("@batchEnd", batch + "\uFFFF");
                }
                else
                {
                    conditions.Add("qmirh_batch LIKE @batch");
                    command.Parameters.AddWithValue("@batch", batch + "%");
                }
            }
            if (part.Length > 0)
            {
                conditions.Add("qmirh_part LIKE @part");
                command.Parameters.AddWithValue("@part", "%" + part + "%");
            }
            if (from.HasValue)
            {
                conditions.Add(DateExpression("qmirh_mf_date") + ">=@from");
                command.Parameters.AddWithValue("@from", from.Value.ToString("yyyy-MM-dd"));
            }
            if (to.HasValue)
            {
                conditions.Add(DateExpression("qmirh_mf_date") + "<=@to");
                command.Parameters.AddWithValue("@to", to.Value.ToString("yyyy-MM-dd"));
            }
            command.CommandText = "SELECT COUNT(*) FROM qmirh_hist WHERE " + string.Join(" AND ", conditions);
            return (Convert.ToInt64(command.ExecuteScalar()), 0);
        }

        private static string ReadTarget(SqliteCommand command, string source, string prefix, List<string>? keys = null)
        {
            command.CommandText = $"SELECT {prefix}batch,{prefix}no {source} ORDER BY {prefix}batch COLLATE BINARY,{prefix}no COLLATE BINARY";
            using var reader = command.ExecuteReader();
            using var sha = SHA256.Create();
            using var stream = new CryptoStream(Stream.Null, sha, CryptoStreamMode.Write);
            using var writer = new BinaryWriter(stream);
            string? lastBatch = null;
            while (reader.Read())
            {
                string batch = reader.GetString(0);
                if (batch != lastBatch)
                {
                    keys?.Add(batch);
                    lastBatch = batch;
                }
                writer.Write(batch);
                writer.Write(!reader.IsDBNull(1));
                if (!reader.IsDBNull(1)) writer.Write(reader.GetString(1));
            }
            stream.FlushFinalBlock();
            return Convert.ToHexString(sha.Hash!);
        }

        internal static Page Search(bool restoring, Filters filters, long page, int pageSize, bool captureTarget)
        {
            using var connection = Open();
            if (restoring && !ArchiveExists(connection)) return new Page(new DataTable(), 0, 0, 1, new(), null);
            using var transaction = connection.BeginTransaction(deferred: true);
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            string prefix = restoring ? "qmirh_" : "qmir_";
            string tableName = restoring ? "qmirh_hist" : "qmir_det";
            string source = filters.HasConditions
                ? $"FROM {tableName} WHERE {prefix}batch IN ({BatchQuery(restoring, filters, command)})"
                : $"FROM {tableName} WHERE {prefix}batch IS NOT NULL AND {prefix}batch <> ''";
            command.CommandText = $"SELECT COUNT(*),COUNT(DISTINCT {prefix}batch) {source}";
            long rows, batches;
            using (var counts = command.ExecuteReader())
            {
                counts.Read();
                rows = counts.GetInt64(0);
                batches = counts.GetInt64(1);
            }

            page = Math.Clamp(page, 1, Math.Max(1, (rows + pageSize - 1) / pageSize));
            string? snapshot = captureTarget && filters.HasConditions && batches > 0 ? ReadTarget(command, source, prefix) : null;
            string fields = string.Join(",", GridColumns.Select(column =>
                !restoring && column.Key == "archive_date" ? "NULL AS [archive_date]" : prefix + column.Key + " AS [" + column.Key + "]"));
            command.CommandText = $"SELECT {fields} {source} ORDER BY {prefix}batch,{prefix}no LIMIT @limit OFFSET @offset";
            command.Parameters.AddWithValue("@limit", pageSize);
            command.Parameters.AddWithValue("@offset", (page - 1) * pageSize);
            var table = new DataTable();
            // Legacy numeric columns can also contain text markers such as '?'.
            using (var reader = command.ExecuteReader())
            {
                for (int i = 0; i < reader.FieldCount; i++) table.Columns.Add(reader.GetName(i), typeof(string));
                while (reader.Read())
                {
                    var row = table.NewRow();
                    for (int i = 0; i < reader.FieldCount; i++)
                        row[i] = reader.IsDBNull(i) ? DBNull.Value :
                            Convert.ToString(reader.GetValue(i), System.Globalization.CultureInfo.InvariantCulture) ?? "";
                    table.Rows.Add(row);
                }
            }

            var batchSizes = new Dictionary<string, long>(StringComparer.Ordinal);
            if (table.Rows.Count > 0)
            {
                using var sizes = new SqliteCommand(
                    $"SELECT value,(SELECT COUNT(*) FROM {tableName} WHERE {prefix}batch COLLATE NOCASE=value AND {prefix}batch COLLATE BINARY=value) " +
                    "FROM json_each(@keys)", connection, transaction);
                var batchesOnPage = table.AsEnumerable().Select(row => row.Field<string>("batch")!).Distinct(StringComparer.Ordinal);
                sizes.Parameters.AddWithValue("@keys", System.Text.Json.JsonSerializer.Serialize(batchesOnPage));
                using var reader = sizes.ExecuteReader();
                while (reader.Read()) batchSizes.Add(reader.GetString(0), reader.GetInt64(1));
            }
            return new Page(table, rows, batches, page, batchSizes, snapshot);
        }

        internal static (int batches, int rows) Transfer(bool restoring, Filters filters, string[]? selected,
            long expectedBatches, string? expectedSnapshot, QcsUser actor, IProgress<Progress> progress, long expectedRows = 0)
        {
            if (selected == null && (!filters.HasConditions || expectedSnapshot == null))
                throw new InvalidOperationException("조회 조건을 입력하고 다시 조회한 뒤 실행해 주세요.");
            using var connection = Open();
            bool archiveExists = ArchiveExists(connection);
            if (restoring && !archiveExists) throw new InvalidOperationException("아카이브가 존재하지 않습니다.");
            using var transaction = connection.BeginTransaction();
            using var query = connection.CreateCommand();
            query.Transaction = transaction;
            string batchQuery = BatchQuery(restoring, filters, query);
            var keys = new List<string>();
            if (selected == null)
            {
                string prefix = restoring ? "qmirh_" : "qmir_";
                string source = $"FROM {(restoring ? "qmirh_hist" : "qmir_det")} WHERE {prefix}batch IN ({batchQuery})";
                if (ReadTarget(query, source, prefix, keys) != expectedSnapshot) throw new TargetChangedException();
            }
            else
            {
                query.CommandText = $"SELECT value FROM json_each(@selected) WHERE value IN ({batchQuery}) GROUP BY value";
                query.Parameters.AddWithValue("@selected", System.Text.Json.JsonSerializer.Serialize(selected));
                using var reader = query.ExecuteReader();
                while (reader.Read())
                {
                    keys.Add(reader.GetString(0));
                }
            }
            if (keys.Count != expectedBatches)
                throw new TargetChangedException();

            if (!archiveExists) EnsureArchive(connection, transaction);
            string from = restoring ? "qmirh_hist" : "qmir_det";
            string to = restoring ? "qmir_det" : "qmirh_hist";
            string fromPrefix = restoring ? "qmirh_" : "qmir_";
            string toPrefix = restoring ? "qmir_" : "qmirh_";
            string fields = string.Join(",", Columns.Select(column => toPrefix + column));
            string values = string.Join(",", Columns.Select(column =>
                restoring && column == "upd_date" ? "@today" : fromPrefix + column));
            if (!restoring)
            {
                fields += ",qmirh_archive_date";
                values += ",@today";
            }
            // Use the existing NOCASE index while retaining exact Batch identity.
            string batchCondition = $"{fromPrefix}batch COLLATE NOCASE=@key AND {fromPrefix}batch COLLATE BINARY=@key";
            using var insert = new SqliteCommand($"INSERT INTO {to} ({fields}) SELECT {values} FROM {from} WHERE {batchCondition}", connection, transaction);
            using var delete = new SqliteCommand($"DELETE FROM {from} WHERE {batchCondition}", connection, transaction);
            var insertKey = insert.Parameters.Add("@key", SqliteType.Text);
            var deleteKey = delete.Parameters.Add("@key", SqliteType.Text);
            insert.Parameters.AddWithValue("@today", DateTime.Today.ToString("yy/MM/dd"));

            string action = restoring ? "복원" : "이관";
            int rows = 0;
            var timer = System.Diagnostics.Stopwatch.StartNew();
            progress.Report(new Progress($"데이터를 {action}하는 중", 0, keys.Count, 0, expectedRows));
            for (int i = 0; i < keys.Count; i++)
            {
                insertKey.Value = keys[i];
                deleteKey.Value = keys[i];
                int changed = insert.ExecuteNonQuery();
                if (changed == 0 || delete.ExecuteNonQuery() != changed)
                    throw new InvalidOperationException($"대상 행 수가 일치하지 않습니다. Batch {keys[i]}");
                rows += changed;
                if (timer.ElapsedMilliseconds >= 100 || i + 1 == keys.Count)
                {
                    progress.Report(new Progress($"데이터를 {action}하는 중", i + 1, keys.Count, rows, expectedRows));
                    timer.Restart();
                }
            }

            progress.Report(new Progress($"{action} 결과를 저장하는 중…"));
            QcsAuditLog.RecordCompletedChange(transaction, actor, MainWindow.AuditProgram("TestResult 관리"),
                restoring ? "TEST_RESTORE" : "TEST_ARCHIVE", to, rows, new { batches = keys });
            transaction.Commit();
            return (keys.Count, rows);
        }
    }

    internal sealed class TestResultArchiveWindow : TestResultArchiveDialog
    {
        public bool Restored => Changed;

        public TestResultArchiveWindow(string batch, DateTime? from, DateTime? to, bool readOnly)
            : base(true, readOnly, batch, from, to) { }
    }

    internal sealed class TestResultArchiveMoveWindow : TestResultArchiveDialog
    {
        public bool MovedAnything => Changed;

        public TestResultArchiveMoveWindow() : base(false, false, "", null, null) { }
    }

    internal abstract class TestResultArchiveDialog : Window
    {
        private const int PageSize = 1000;
        private readonly bool _restoring;
        private readonly bool _readOnly;
        private readonly DataGrid _grid = new DataGrid {
            IsReadOnly = true, AutoGenerateColumns = true, EnableRowVirtualization = true,
            EnableColumnVirtualization = true, SelectionMode = DataGridSelectionMode.Extended,
            SelectionUnit = DataGridSelectionUnit.FullRow
        };
        private readonly TextBox _batch = new TextBox { Width = 270, Margin = new Thickness(0, 0, 8, 0) };
        private readonly DatePicker _from = new DatePicker { Width = 130 };
        private readonly DatePicker _to = new DatePicker { Width = 130 };
        private readonly DatePicker _mfFrom = new DatePicker { Width = 130 };
        private readonly DatePicker _mfTo = new DatePicker { Width = 130 };
        private readonly StackPanel _filters = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
        private readonly TextBlock _status = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        private readonly System.Windows.Controls.ProgressBar _progress = new System.Windows.Controls.ProgressBar {
            Height = 5, Margin = new Thickness(0, 4, 12, 0), Visibility = Visibility.Collapsed
        };
        private readonly Button _first = NewButton("<<");
        private readonly Button _previous = NewButton("<");
        private readonly Button _next = NewButton(">");
        private readonly Button _last = NewButton(">>");
        private readonly TextBox _pageInput = new TextBox { Width = 54, TextAlignment = TextAlignment.Center };
        private readonly TextBlock _pageText = new TextBlock { VerticalAlignment = VerticalAlignment.Center };
        private readonly Button _selected;
        private readonly Button _all;
        private TestResultArchiveStore.Filters? _applied;
        private string? _snapshot;
        private long _confirmedBatches;
        private readonly Dictionary<string, long> _selectedBatches = new(StringComparer.Ordinal);
        private Dictionary<string, long> _batchSizes = new(StringComparer.Ordinal);
        private ILookup<string, DataRowView> _pageBatches = Array.Empty<DataRowView>().ToLookup(BatchOf);
        private DataRowView? _anchor;
        private bool _syncingSelection;
        private long _page = 1;
        private long _rows;
        private long _batches;
        private long PageCount => Math.Max(1, (_rows + PageSize - 1) / PageSize);
        private bool _busy;
        private bool _writing;
        protected bool Changed { get; private set; }

        protected TestResultArchiveDialog(bool restoring, bool readOnly, string batch, DateTime? mfFrom, DateTime? mfTo)
        {
            _restoring = restoring;
            _readOnly = readOnly;
            string action = restoring ? "복원" : "이관";
            Title = "Test Result Archive " + (restoring ? "조회" : "이관");
            Width = 1300;
            Height = 750;
            MinWidth = 690;
            MinHeight = 420;
            WindowStartupLocation = WindowStartupLocation.CenterOwner;
            _batch.Text = batch;
            _mfFrom.SelectedDate = mfFrom;
            _mfTo.SelectedDate = mfTo;
            _selected = NewButton($"선택 Batch {action}");
            _all = NewButton($"조회 전체 {action}");

            var root = new DockPanel { Margin = new Thickness(12) };
            Content = root;
            DockPanel.SetDock(_filters, Dock.Top);
            root.Children.Add(_filters);
            _filters.Children.Add(DateLine(restoring ? "이관일" : "등록일", _from, _to));
            _filters.Children.Add(DateLine("MF Date", _mfFrom, _mfTo));
            var batchLine = NewLine("Batch No");
            batchLine.Children.Add(_batch);
            var search = NewButton("조회");
            var reset = NewButton("초기화");
            batchLine.Children.Add(search);
            batchLine.Children.Add(reset);
            _filters.Children.Add(batchLine);

            var tint = new SolidColorBrush(restoring ? Color.FromRgb(230, 241, 255) : Color.FromRgb(255, 240, 216));
            var selectionBackground = SystemParameters.HighContrast
                ? SystemColors.HighlightBrush : new SolidColorBrush(Color.FromRgb(8, 121, 208));
            var selectionForeground = SystemParameters.HighContrast ? SystemColors.HighlightTextBrush : Brushes.White;
            _grid.Resources[SystemColors.HighlightBrushKey] = selectionBackground;
            _grid.Resources[SystemColors.InactiveSelectionHighlightBrushKey] = selectionBackground;
            _grid.Resources[SystemColors.HighlightTextBrushKey] = selectionForeground;
            _grid.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = selectionForeground;
            var footer = new DockPanel { Background = tint, MinHeight = 45, Margin = new Thickness(0, 6, 0, 0) };
            DockPanel.SetDock(footer, Dock.Bottom);
            root.Children.Add(footer);
            var actions = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            if (!readOnly)
            {
                actions.Children.Add(_selected);
                actions.Children.Add(_all);
            }
            DockPanel.SetDock(actions, Dock.Right);
            footer.Children.Add(actions);
            var statusBar = new StackPanel { Margin = new Thickness(10, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            statusBar.Children.Add(_status);
            statusBar.Children.Add(_progress);
            footer.Children.Add(statusBar);

            var pager = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(0, 8, 0, 0) };
            DockPanel.SetDock(pager, Dock.Bottom);
            root.Children.Add(pager);
            foreach (var control in new FrameworkElement[] { _first, _previous, _pageInput, _pageText, _next, _last })
                pager.Children.Add(control);
            root.Children.Add(new Border { Background = tint, Padding = new Thickness(4), Child = _grid });

            search.Click += async (_, _) => await SearchFromInputs();
            reset.Click += async (_, _) =>
            {
                _from.SelectedDate = _to.SelectedDate = _mfFrom.SelectedDate = _mfTo.SelectedDate = null;
                _from.Text = _to.Text = _mfFrom.Text = _mfTo.Text = "";
                _batch.Clear();
                _applied = null;
                ClearResults();
                _status.Text = "조회 조건을 초기화했습니다.";
                await SearchFromInputs();
            };
            _batch.KeyDown += async (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                await SearchFromInputs();
            };
            _first.Click += async (_, _) => await GoToPage(1);
            _previous.Click += async (_, _) => await GoToPage(_page - 1);
            _next.Click += async (_, _) => await GoToPage(_page + 1);
            _last.Click += async (_, _) => await GoToPage(PageCount);
            _pageInput.KeyDown += async (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                e.Handled = true;
                if (long.TryParse(_pageInput.Text, out long page)) await GoToPage(page);
                _pageInput.Text = _page.ToString();
            };
            PreviewKeyDown += async (_, e) =>
            {
                if (Keyboard.Modifiers != ModifierKeys.Control || (e.Key != Key.PageUp && e.Key != Key.PageDown)) return;
                e.Handled = true;
                await GoToPage(e.Key == Key.PageUp ? _page - 1 : _page + 1);
            };
            _selected.Click += async (_, _) => await Transfer(false);
            _all.Click += async (_, _) => await Transfer(true);
            _grid.AutoGeneratingColumn += (_, e) => e.Column.Header = TestResultArchiveStore.GridHeader(e.PropertyName);
            _grid.PreviewMouseLeftButtonDown += SelectBatchFromRow;
            _grid.SelectionChanged += SyncKeyboardSelection;
            Closing += (_, e) => { if (_writing) e.Cancel = true; };
            if (restoring) Loaded += async (_, _) => await SearchFromInputs();
            UpdateControls();
        }

        private static Button NewButton(string label) => new Button {
            Content = label, MinWidth = 36, Height = 27, Padding = new Thickness(9, 0, 9, 0),
            Margin = new Thickness(3, 0, 3, 0)
        };

        private static StackPanel NewLine(string label)
        {
            var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
            line.Children.Add(new TextBlock { Text = label, Width = 92, VerticalAlignment = VerticalAlignment.Center });
            return line;
        }

        private static StackPanel DateLine(string label, DatePicker from, DatePicker to)
        {
            var line = NewLine(label);
            TestResultDateInput.Attach(from, allowCalendarDisplay: true);
            TestResultDateInput.Attach(to, allowCalendarDisplay: true);
            line.Children.Add(from);
            line.Children.Add(new TextBlock { Text = "  ~  ", VerticalAlignment = VerticalAlignment.Center });
            line.Children.Add(to);
            return line;
        }

        private void UpdateControls()
        {
            _filters.IsEnabled = !_busy;
            _grid.IsEnabled = !_busy;
            _first.IsEnabled = _previous.IsEnabled = !_busy && _page > 1;
            _next.IsEnabled = _last.IsEnabled = !_busy && _page < PageCount;
            _pageInput.IsEnabled = !_busy && _rows > 0;
            _selected.IsEnabled = !_readOnly && !_busy && _applied != null && _selectedBatches.Count > 0;
            _all.IsEnabled = !_readOnly && !_busy && _snapshot != null && _batches > 0;
            _pageInput.Text = _page.ToString();
            _pageText.Text = $" / {PageCount:N0} 페이지 (총 {_rows:N0}건) ";
        }

        private void ClearResults()
        {
            _snapshot = null;
            _confirmedBatches = 0;
            _rows = _batches = 0;
            _page = 1;
            SetPageRows(null);
            UpdateControls();
        }

        private static string BatchOf(DataRowView row) => (string)row["batch"];

        private void SetPageRows(TestResultArchiveStore.Page? result, bool keepSelection = false)
        {
            if (!keepSelection) _selectedBatches.Clear();
            var rows = result?.Table.DefaultView;
            _batchSizes = result?.BatchSizes ?? new Dictionary<string, long>(StringComparer.Ordinal);
            _pageBatches = (rows?.Cast<DataRowView>() ?? Enumerable.Empty<DataRowView>()).ToLookup(BatchOf, StringComparer.Ordinal);
            foreach (var batch in _batchSizes)
                if (_selectedBatches.ContainsKey(batch.Key)) _selectedBatches[batch.Key] = batch.Value;

            _anchor = null;
            _syncingSelection = true;
            try
            {
                _grid.ItemsSource = rows;
                ApplyBatchSelection();
            }
            finally
            {
                _syncingSelection = false;
            }
        }

        private void SelectBatchFromRow(object sender, MouseButtonEventArgs e)
        {
            if (_busy || e.OriginalSource is not DependencyObject source ||
                ItemsControl.ContainerFromElement(_grid, source) is not DataGridRow container ||
                container.Item is not DataRowView row) return;

            e.Handled = true;
            bool extend = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            bool toggle = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
            string batch = BatchOf(row);
            if (!toggle) _selectedBatches.Clear();
            if (extend)
            {
                int last = container.GetIndex();
                int first = _anchor == null ? last : _grid.Items.IndexOf(_anchor);
                for (int i = Math.Min(first, last); i <= Math.Max(first, last); i++)
                    AddSelectedBatch(BatchOf((DataRowView)_grid.Items[i]));
            }
            else
            {
                if (!toggle || !_selectedBatches.Remove(batch)) AddSelectedBatch(batch);
                _anchor = row;
            }

            _syncingSelection = true;
            try
            {
                var cell = FindCell(source);
                var column = cell?.Column ?? _grid.CurrentColumn ?? _grid.Columns[0];
                _grid.CurrentCell = new DataGridCellInfo(row, column);
                if (cell == null || !cell.Focus()) _grid.Focus();
                ApplyBatchSelection();
            }
            finally
            {
                _syncingSelection = false;
            }
            ShowSelection();
        }

        private static DataGridCell? FindCell(DependencyObject? source)
        {
            while (source != null && source is not DataGridRow)
            {
                if (source is DataGridCell cell) return cell;
                source = source is Visual ? VisualTreeHelper.GetParent(source) :
                    (source as FrameworkContentElement)?.Parent;
            }
            return null;
        }

        private void SyncKeyboardSelection(object sender, SelectionChangedEventArgs e)
        {
            if (_syncingSelection || _busy || !ReferenceEquals(e.OriginalSource, _grid)) return;
            bool modifier = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
            if (!modifier) _selectedBatches.Clear();
            foreach (var row in e.RemovedItems.OfType<DataRowView>()) _selectedBatches.Remove(BatchOf(row));
            foreach (var row in e.AddedItems.OfType<DataRowView>()) AddSelectedBatch(BatchOf(row));
            // Preserve the Batch when navigation changes the current row within its selected rows.
            if (!modifier && _grid.SelectedItem is DataRowView current)
            {
                AddSelectedBatch(BatchOf(current));
                _anchor = current;
            }

            _syncingSelection = true;
            try { ApplyBatchSelection(); }
            finally { _syncingSelection = false; }
            ShowSelection();
        }

        private void AddSelectedBatch(string batch) => _selectedBatches[batch] = _batchSizes[batch];

        private void ApplyBatchSelection()
        {
            foreach (var row in _grid.SelectedItems.OfType<DataRowView>().ToArray())
                if (!_selectedBatches.ContainsKey(BatchOf(row))) _grid.SelectedItems.Remove(row);
            var selectedRows = _grid.SelectedItems.OfType<DataRowView>().ToHashSet();
            foreach (string batch in _selectedBatches.Keys)
                foreach (var row in _pageBatches[batch])
                    if (!selectedRows.Contains(row)) _grid.SelectedItems.Add(row);
        }

        private string QueryStatus() => _rows == 0 ? "조회 결과 없음" : $"조회 완료 · {_batches:N0}개 Batch / {_rows:N0}행";

        private void ShowSelection()
        {
            _status.Text = _selectedBatches.Count == 0 ? QueryStatus() :
                $"선택 {_selectedBatches.Count:N0}개 Batch · 전체 {_selectedBatches.Values.Sum():N0}행";
            UpdateControls();
        }

        private async Task SearchFromInputs()
        {
            if (_busy) return;
            foreach (var (from, to) in new[] { (_from, _to), (_mfFrom, _mfTo) })
            {
                if (!TestResultDateInput.NormalizeDatePicker(from, allowCalendarDisplay: true) ||
                    !TestResultDateInput.NormalizeDatePicker(to, allowCalendarDisplay: true))
                {
                    _status.Text = "날짜 입력값이 올바르지 않습니다.";
                    return;
                }
                if (from.SelectedDate > to.SelectedDate)
                {
                    _status.Text = "시작 날짜가 종료 날짜보다 늦습니다.";
                    return;
                }
            }
            var filters = new TestResultArchiveStore.Filters(_batch.Text.Trim(), _from.SelectedDate, _to.SelectedDate,
                _mfFrom.SelectedDate, _mfTo.SelectedDate);
            await LoadPage(filters, 1);
        }

        private async Task GoToPage(long page)
        {
            if (_busy || _applied == null) return;
            page = Math.Clamp(page, 1, PageCount);
            if (page != _page) await LoadPage(_applied, page, keepSelection: true);
        }

        private async Task LoadPage(TestResultArchiveStore.Filters filters, long page, string? completion = null,
            bool keepSelection = false)
        {
            _busy = true;
            UpdateControls();
            _status.Text = completion ?? "데이터를 조회하는 중…";
            try
            {
                var result = await Task.Run(() => TestResultArchiveStore.Search(_restoring, filters, page, PageSize, !keepSelection && !_readOnly));
                _applied = filters;
                if (!keepSelection)
                {
                    _snapshot = result.Snapshot;
                    _confirmedBatches = result.Batches;
                }
                _rows = result.Rows;
                _batches = result.Batches;
                _page = result.Number;
                SetPageRows(result, keepSelection);
                ShowSelection();
                if (completion != null) _status.Text = completion;
            }
            catch (Exception ex)
            {
                _applied = null;
                ClearResults();
                _status.Text = (completion == null ? "" : completion + " · ") + "목록 조회 실패: " + DatabaseManager.FormatDbError(ex);
                QhsErrorDialog.Show(this, _status.Text, "조회 오류", screen: "TestResult 관리 → 보관·복원");
            }
            finally
            {
                _busy = false;
                UpdateControls();
            }
        }

        private async Task Transfer(bool all)
        {
            var filters = _applied;
            if (_busy || _readOnly || filters == null) return;
            if (all && _snapshot == null) return;
            var selected = all ? null : _selectedBatches.Keys.ToArray();
            string? snapshot = _snapshot;
            long count = selected?.Length ?? _confirmedBatches;
            if (count == 0) return;
            string action = _restoring ? "복원" : "이관";
            long expectedRows = all ? _rows : _selectedBatches.Values.Sum();
            string scope = all ? $"{count:N0}개 Batch / {expectedRows:N0}행" :
                $"선택한 {count:N0}개 Batch / {expectedRows:N0}행";
            if (MessageBox.Show(this, $"{scope}을 {action}하시겠습니까?",
                $"Archive {action}", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;

            _busy = _writing = true;
            UpdateControls();
            var progress = new Progress<TestResultArchiveStore.Progress>(value =>
            {
                if (_writing) ShowProgress(value);
            });
            ShowProgress(new TestResultArchiveStore.Progress($"{action}할 데이터를 확인하는 중…"));
            string completion;
            try
            {
                var actor = QcsAuditLog.RequireActor(this);
                var result = await Task.Run(() => TestResultArchiveStore.Transfer(_restoring, filters, selected, count, snapshot, actor, progress, expectedRows));
                Changed = true;
                completion = $"{result.batches:N0}개 Batch / {result.rows:N0}행 {action} 완료";
            }
            catch (TestResultArchiveStore.TargetChangedException ex)
            {
                _applied = null;
                _snapshot = null;
                _status.Text = ex.Message;
                QhsErrorDialog.Show(this, ex.Message, $"Archive {action}", screen: "TestResult 관리 → 보관·복원");
                return;
            }
            catch (Exception ex)
            {
                _status.Text = $"{action} 실패: {DatabaseManager.FormatDbError(ex)}";
                QhsErrorDialog.Show(this, _status.Text, "오류", screen: "TestResult 관리 → 보관·복원");
                return;
            }
            finally
            {
                _writing = _busy = false;
                _progress.Visibility = Visibility.Collapsed;
                UpdateControls();
            }
            await LoadPage(filters, 1, completion);
        }

        private void ShowProgress(TestResultArchiveStore.Progress value)
        {
            if (value.Total == 0)
            {
                _status.Text = value.Message;
            }
            else if (value.TotalRows > 0)
            {
                _status.Text = $"{value.Message} ({value.Done:N0} / {value.Total:N0} Batch · {value.Rows:N0} / {value.TotalRows:N0}행)";
            }
            else
            {
                _status.Text = $"{value.Message} ({value.Done:N0} / {value.Total:N0} Batch · {value.Rows:N0}행)";
            }
            _progress.IsIndeterminate = value.Total == 0;
            _progress.Maximum = Math.Max(1, value.Total);
            _progress.Value = value.Done;
            _progress.Visibility = Visibility.Visible;
        }
    }
}
