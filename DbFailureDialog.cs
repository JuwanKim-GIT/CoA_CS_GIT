using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;

namespace QCS;

internal static class DbFailureDialog
{
    internal static bool TryShow(Window? owner, string operation, Exception error, string? module)
    {
        Exception? cause = error;
        while (cause != null && cause is not SqliteException) cause = cause.InnerException;
        if (cause is not SqliteException sql || sql.SqliteErrorCode is not (5 or 6 or 8 or 10 or 14))
            return false;

        string initial = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {operation}\n" +
            $"연결 모드: {DatabaseManager.ActiveDatabaseMode}\n" +
            $"대상 DB: {(module == null ? "오류에서 확인 불가" : DatabaseManager.GetDbPath(module))}\n" +
            $"SQLite {sql.SqliteErrorCode}/{sql.SqliteExtendedErrorCode}: {sql.Message}";
        var window = new Window { Title = "DB 연결 오류", Width = 680, Height = 440,
            WindowStartupLocation = owner == null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner };
        if (owner != null) window.Owner = owner;
        var content = new DockPanel { Margin = new Thickness(14) };
        var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        DockPanel.SetDock(buttons, Dock.Bottom);
        var check = new Button { Content = "DB 상태 확인", Margin = new Thickness(0, 8, 8, 0) };
        var copy = new Button { Content = "진단 내용 복사", Margin = new Thickness(0, 8, 8, 0) };
        var close = new Button { Content = "닫기", IsCancel = true, Margin = new Thickness(0, 8, 0, 0) };
        buttons.Children.Add(check);
        buttons.Children.Add(copy);
        buttons.Children.Add(close);
        content.Children.Add(buttons);
        var report = new TextBox { Text = initial, IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        content.Children.Add(report);
        window.Content = content;
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            report.Text = initial + "\n\n읽기 상태 확인 중...";
            try
            {
                var results = await Task.WhenAll(Array.ConvertAll(DatabaseManager.RequiredModules,
                    name => Task.Run(() => Probe(name))));
                report.Text = initial + $"\n\n읽기 점검 {DateTime.Now:HH:mm:ss}\n" + string.Join("\n", results);
            }
            finally { check.IsEnabled = true; }
        };
        copy.Click += (_, _) =>
        {
            try { System.Windows.Clipboard.SetText(report.Text); }
            catch (System.Runtime.InteropServices.ExternalException) { report.SelectAll(); report.Focus(); }
        };
        window.ShowDialog();
        return true;
    }

    private static string Probe(string module)
    {
        var elapsed = Stopwatch.StartNew();
        string path = module;
        try
        {
            path = DatabaseManager.GetDbPath(module);
            var settings = new SqliteConnectionStringBuilder { DataSource = path,
                Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 3 };
            using var db = new SqliteConnection(settings.ToString());
            db.Open();
            using var query = db.CreateCommand();
            query.CommandText = "SELECT count(*) FROM sqlite_schema";
            query.ExecuteScalar();
            return $"{path} | 읽기 성공 | {elapsed.ElapsedMilliseconds} ms";
        }
        catch (Exception ex)
        {
            return $"{path} | 읽기 실패 | {elapsed.ElapsedMilliseconds} ms | {ex.Message}";
        }
    }
}
