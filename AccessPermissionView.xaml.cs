using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using Menu = System.Windows.Controls.Menu;
using MenuItem = System.Windows.Controls.MenuItem;
using MessageBox = System.Windows.MessageBox;
using UserControl = System.Windows.Controls.UserControl;

namespace QCS
{
    public partial class AccessPermissionView : UserControl
    {
        private sealed class ProgramRow
        {
            public string Category { get; set; } = "";
            public string MenuName { get; set; } = "";
            public string FileName { get; set; } = "";
            public string Description { get; set; } = "";
            public string Permission { get; set; } = "";
            public string AdminOnly { get; set; } = "N";
            public string ProgramType { get; set; } = "MENU";
            public string AdminOnlyText => string.Equals(AdminOnly, "Y", StringComparison.OrdinalIgnoreCase) ? "Y" : "N";
            public string DisplayPath => ProgramType == "SUB" ? "    ↳ " + MenuName : Category + "  >  " + MenuName;
        }
        private sealed class UserRow
        {
            public string Id { get; set; } = "";
            public string Name { get; set; } = "";
            public int Level { get; set; }
            public string LevelText => Level == 9 ? "IT 관리자" : Level == 8 ? "시스템관리자" : Level == 1 ? "일반사용자" : "비활성";
            public string Display => Id + "  (" + Name + ")";
        }

        private readonly ObservableCollection<ProgramRow> _programs = new();
        private readonly ObservableCollection<UserRow> _allowed = new();
        private readonly List<UserRow> _users = new();
        private ProgramRow? _selected;
        private bool _loading;
        private QcsUser? _actor;
        private bool IsAdmin => _actor?.UserLevel == QcsAuthorizationService.LevelAdmin;
        private bool CanManage => _actor != null && QcsAuthorizationService.CanManageProgramPermissions(_actor.UserLevel);

        public AccessPermissionView()
        {
            InitializeComponent();
            ProgramsGrid.ItemsSource = _programs;
            AllowedGrid.ItemsSource = _allowed;
            Loaded += (_, _) => InitializeView();
        }

        private void Report(string message)
        {
            StatusText.Text = message;
            if (Window.GetWindow(this) is MainWindow main) main.SetRunStatus(message);
        }

        private void InitializeView()
        {
            try
            {
                QcsAuthorizationService.EnsureSecurityMetadata();
                _actor = (Window.GetWindow(this) as MainWindow)?.GetCurrentUser() ?? StartupUserService.FindCurrentUser();
                SaveButton.IsEnabled = SyncButton.IsEnabled = CanManage;
                LoadUsers();
                SyncPrograms(CanManage);
                Report(CanManage ? "접근 권한 관리 준비 완료" : "조회 전용: 시스템관리자 이상만 권한을 변경할 수 있습니다.");
            }
            catch (Exception ex)
            {
                Report("권한 관리 조회 실패: " + ex.Message);
                MessageBox.Show(ex.Message, "접근 권한 관리", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }

        private static SqliteConnection OpenCommon()
        {
            var connection = new SqliteConnection(DatabaseManager.GetConnectionString("common"));
            connection.Open(); return connection;
        }

        private void LoadUsers()
        {
            _users.Clear();
            using var conn = OpenCommon();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT zx_code_value,zx_code_desc1,zx_code_cmmt FROM zx_code_mstr WHERE zx_code_fldname='QCS_USERS' ORDER BY zx_code_value";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                string Get(int i) => reader.IsDBNull(i) ? "" : reader.GetValue(i).ToString() ?? "";
                _users.Add(new UserRow { Id = Get(0), Name = Get(1), Level = StartupUserService.ParseLevel(Get(2)) });
            }
            UserCombo.ItemsSource = _users.Where(u => u.Level != 0 && (IsAdmin || u.Level != 9)).ToList();
        }

        private List<ProgramRow> DiscoverMenu()
        {
            var main = Window.GetWindow(this);
            if (main == null) throw new InvalidOperationException("메인 화면을 찾을 수 없습니다.");
            var menu = FindMenu(main);
            if (menu == null) throw new InvalidOperationException("메인 메뉴를 찾을 수 없습니다.");
            var result = new List<ProgramRow>();
            foreach (var item in menu.Items.OfType<MenuItem>())
            {
                string category = item.Header?.ToString() ?? "";
                foreach (var child in item.Items.OfType<MenuItem>())
                {
                    string name = child.Header?.ToString() ?? "";
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (child.Tag is not string file || string.IsNullOrWhiteSpace(file)) continue;
                    result.Add(new ProgramRow { Category = category, MenuName = name, FileName = file, Description = category + " > " + name, ProgramType = "MENU" });
                    foreach (var sub in QcsAuthorizationService.SubPrograms.Where(x => x.ParentId == file))
                        result.Add(new ProgramRow { Category = category, MenuName = sub.Name, FileName = sub.Id, Description = category + " > " + name + " > " + sub.Name, ProgramType = "SUB" });
                }
            }
            return result;
        }

        private static Menu? FindMenu(DependencyObject root)
        {
            foreach (object child in LogicalTreeHelper.GetChildren(root))
            {
                if (child is Menu menu) return menu;
                if (child is DependencyObject d)
                {
                    var found = FindMenu(d);
                    if (found != null) return found;
                }
            }
            return null;
        }

        private void SyncPrograms(bool insertMissing, bool recordAudit = false)
        {
            var discovered = DiscoverMenu();
            var selectedFile = _selected?.FileName;
            using var conn = OpenCommon();
            if (insertMissing)
            {
                using var transaction = conn.BeginTransaction();
                int affected = 0;
                foreach (var item in discovered)
                {
                    using var cmd = conn.CreateCommand(); cmd.Transaction = transaction;
                    cmd.CommandText = @"INSERT INTO zx_code_mstr (zx_code_fldname,zx_code_value,zx_code_desc1,zx_code_desc2,zx_code_cmmt,zx_code_char1,zx_code_char2)
SELECT 'QCS_APPLICATIONS',$file,$menu,$desc,'','N',$type WHERE NOT EXISTS
(SELECT 1 FROM zx_code_mstr WHERE zx_code_fldname='QCS_APPLICATIONS' AND zx_code_value=$file)";
                    cmd.Parameters.AddWithValue("$file", item.FileName);
                    cmd.Parameters.AddWithValue("$menu", item.MenuName);
                    cmd.Parameters.AddWithValue("$desc", item.Description);
                    cmd.Parameters.AddWithValue("$type", item.ProgramType);
                    int inserted = cmd.ExecuteNonQuery();
                    cmd.CommandText = @"UPDATE zx_code_mstr SET zx_code_desc1=$menu,zx_code_desc2=$desc,zx_code_char2=$type WHERE zx_code_fldname='QCS_APPLICATIONS' AND zx_code_value=$file AND (COALESCE(zx_code_desc1,'')<>$menu OR COALESCE(zx_code_desc2,'')<>$desc OR COALESCE(zx_code_char2,'')<>$type)";
                    affected += inserted + cmd.ExecuteNonQuery();
                }
                if (recordAudit)
                    QcsAuditLog.RecordChange(this, transaction, "프로그램 접근 권한 관리", "PROGRAM_SYNC", "QCS_APPLICATIONS", affected);
                transaction.Commit();
                QcsAuthorizationService.EnsureSecurityMetadata();
            }

            using var load = conn.CreateCommand();
            load.CommandText = "SELECT zx_code_value,zx_code_desc1,zx_code_desc2,zx_code_cmmt,zx_code_char1,zx_code_char2 FROM zx_code_mstr WHERE zx_code_fldname='QCS_APPLICATIONS'";
            using var reader = load.ExecuteReader();
            var saved = new Dictionary<string, (string menu, string desc, string permission, string adminOnly, string type)>(StringComparer.OrdinalIgnoreCase);
            while (reader.Read())
            {
                string Get(int i) => reader.IsDBNull(i) ? "" : reader.GetValue(i).ToString() ?? "";
                saved[Get(0)] = (Get(1), Get(2), Get(3), Get(4), Get(5));
            }

            _loading = true;
            _programs.Clear();
            foreach (var found in discovered)
            {
                if (saved.TryGetValue(found.FileName, out var row))
                {
                    found.Permission = row.permission;
                    found.AdminOnly = string.IsNullOrWhiteSpace(row.adminOnly) ? "N" : row.adminOnly;
                }
                _programs.Add(found);
            }
            _loading = false;
            CountText.Text = $"프로그램: {_programs.Count}건";
            ProgramsGrid.SelectedItem = _programs.FirstOrDefault(x => x.FileName == selectedFile) ?? _programs.FirstOrDefault();
        }

        private void Programs_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_loading) return;
            _selected = ProgramsGrid.SelectedItem as ProgramRow;
            _loading = true;
            _allowed.Clear();
            MenuPathText.Text = "메뉴 경로: " + (_selected?.DisplayPath ?? "-");
            FileText.Text = "프로그램명: " + (_selected?.FileName ?? "-");
            DescriptionText.Text = "설명: " + (_selected?.Description ?? "-");
            TypeText.Text = "유형: " + (_selected?.ProgramType ?? "-");
            bool all = _selected?.Permission.Trim() == "*";
            AllowAllCheck.IsChecked = all;
            AdminOnlyCheck.IsChecked = string.Equals(_selected?.AdminOnly, "Y", StringComparison.OrdinalIgnoreCase);
            if (_selected != null && !all)
            {
                foreach (var id in _selected.Permission.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase))
                    _allowed.Add(_users.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase)) ?? new UserRow { Id = id, Name = "(미등록 계정)" });
            }
            _loading = false;
            UpdateControls();
        }

        private void UpdateControls()
        {
            bool enabled = CanManage && _selected != null && AllowAllCheck.IsChecked != true;
            AllowAllCheck.IsEnabled = CanManage && _selected != null;
            AdminOnlyCheck.IsEnabled = IsAdmin && _selected != null;
            UserCombo.IsEnabled = AddButton.IsEnabled = AllowedGrid.IsEnabled = RemoveButton.IsEnabled = enabled;
            SaveButton.IsEnabled = CanManage && _selected != null;
        }

        private void AllowAll_Changed(object sender, RoutedEventArgs e) { if (!_loading) UpdateControls(); }
        private void Add_Click(object sender, RoutedEventArgs e)
        {
            if (!CanManage || AllowAllCheck.IsChecked == true || UserCombo.SelectedItem is not UserRow user) return;
            if (!IsAdmin && user.Level == 9) { Report("Admin 계정의 프로그램 권한은 SO가 변경할 수 없습니다."); return; }
            if (_allowed.Any(x => x.Id.Equals(user.Id, StringComparison.OrdinalIgnoreCase))) { Report("이미 추가된 사용자입니다."); return; }
            _allowed.Add(user);
        }
        private void Remove_Click(object sender, RoutedEventArgs e)
        {
            if (!CanManage || AllowedGrid.SelectedItem is not UserRow user) return;
            if (!IsAdmin && user.Level == 9) { Report("Admin 계정의 프로그램 권한은 SO가 변경할 수 없습니다."); return; }
            _allowed.Remove(user);
        }
        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            Programs_SelectionChanged(this, new SelectionChangedEventArgs(System.Windows.Controls.Primitives.Selector.SelectionChangedEvent, new List<object>(), new List<object>()));
            Report("권한 변경 취소");
        }
        private void Sync_Click(object sender, RoutedEventArgs e)
        {
            if (!CanManage) return;
            try { SyncPrograms(true, recordAudit: true); Report("프로그램 목록 동기화 완료"); }
            catch (Exception ex) { Report("동기화 실패: " + ex.Message); MessageBox.Show(ex.Message, "동기화 오류", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
        private void Save_Click(object sender, RoutedEventArgs e)
        {
            if (!CanManage || _selected == null || _actor == null) return;
            string permission = AllowAllCheck.IsChecked == true ? "*" : string.Join(",", _allowed.Select(x => x.Id));
            string adminOnly = AdminOnlyCheck.IsChecked == true ? "Y" : "N";
            try
            {
                using var conn = OpenCommon();
                using var tx = conn.BeginTransaction();
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = IsAdmin
                    ? @"UPDATE zx_code_mstr SET zx_code_cmmt=$permission,zx_code_char1=$adminOnly
WHERE zx_code_fldname='QCS_APPLICATIONS' AND zx_code_value=$file
AND EXISTS (SELECT 1 FROM zx_code_mstr WHERE zx_code_fldname='QCS_USERS' AND zx_code_value=$actor COLLATE NOCASE AND zx_code_cmmt='9')"
                    : @"UPDATE zx_code_mstr SET zx_code_cmmt=$permission
WHERE zx_code_fldname='QCS_APPLICATIONS' AND zx_code_value=$file
AND EXISTS (SELECT 1 FROM zx_code_mstr WHERE zx_code_fldname='QCS_USERS' AND zx_code_value=$actor COLLATE NOCASE AND zx_code_cmmt='8')";
                cmd.Parameters.AddWithValue("$permission", permission);
                cmd.Parameters.AddWithValue("$adminOnly", adminOnly);
                cmd.Parameters.AddWithValue("$file", _selected.FileName);
                cmd.Parameters.AddWithValue("$actor", _actor.WindowsId);
                if (cmd.ExecuteNonQuery() != 1) { Report("권한 저장 제한: 현재 사용자 권한 또는 프로그램 등록 상태를 확인하세요."); return; }
                QcsAuditLog.RecordCompletedChange(tx, _actor, MainWindow.AuditProgram("프로그램 접근 권한 관리"),
                    "PROGRAM_PERMISSION", _selected.FileName, 1, new
                    {
                        changes = new[]
                        {
                            new { field = "허용 사용자", old = _selected.Permission, @new = permission },
                            new { field = "Admin 전용", old = _selected.AdminOnly, @new = IsAdmin ? adminOnly : _selected.AdminOnly }
                        }
                    });
                tx.Commit();
                _selected.Permission = permission;
                if (IsAdmin) _selected.AdminOnly = adminOnly;
                SyncPrograms(false);
                Report($"{_selected?.MenuName}: 접근 권한 저장 완료");
            }
            catch (Exception ex) { Report("권한 저장 실패: " + ex.Message); MessageBox.Show(ex.Message, "권한 저장 오류", MessageBoxButton.OK, MessageBoxImage.Error); }
        }
    }
}
