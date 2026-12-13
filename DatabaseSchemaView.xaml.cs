using System.Data;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using UserControl = System.Windows.Controls.UserControl;

namespace QCS;

public partial class DatabaseSchemaView : UserControl
{
    public DatabaseSchemaView()
    {
        InitializeComponent();
        Loaded += (_, _) => RefreshData();
    }

    private void ModuleBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (IsLoaded) RefreshData();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshData();

    private void RefreshData()
    {
        ResultsGrid.ItemsSource = null;
        if (ModuleBox.SelectedItem is not ComboBoxItem { Tag: string module } item) return;
        try
        {
            var data = ReadSchema(DatabaseManager.GetDbPath(module));
            ResultsGrid.ItemsSource = data.DefaultView;
            StatusText.Text = $"{item.Content}  |  조회 {data.Rows.Count:N0}건  |  {DateTime.Now:yyyy-MM-dd HH:mm:ss}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"{item.Content} 조회 실패: {ex.Message}";
            QhsErrorDialog.Show(ex.Message, "DB 조회 오류", screen: "DB 스키마 조회");
        }
    }

    internal static DataTable ReadSchema(string path)
    {
        if (!File.Exists(path)) throw new FileNotFoundException("DB 파일이 없습니다.", path);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = SqliteOpenMode.ReadOnly, DefaultTimeout = 10, Pooling = false
        };
        using var db = new SqliteConnection(builder.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT type, name, tbl_name, sql FROM sqlite_master WHERE name NOT LIKE 'sqlite_%' ORDER BY type, name";
        using var reader = cmd.ExecuteReader();
        var data = new DataTable();
        data.Load(reader);
        return data;
    }
}
