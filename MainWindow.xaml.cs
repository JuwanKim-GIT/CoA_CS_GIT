// 🎯 [WPF 전용 매싱 완벽 잠금] 파일 다이얼로그 모호성 해결을 위한 별칭 선언
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Collections.Generic;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Controls;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Data.Sqlite;
using System.Data;

// 🎯 [WPF 전용 매싱 완벽 잠금] 윈폼과 충돌하는 알림창 및 버튼 자물쇠 추가
using MessageBox = System.Windows.MessageBox;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using PasswordBox = System.Windows.Controls.PasswordBox;
using StackPanel = System.Windows.Controls.StackPanel;
using TextBlock = System.Windows.Controls.TextBlock;

namespace QCS
{
    public partial class MainWindow : Window
    {
        private string? _switchedUserId;
        private bool _isMsdsDbSaving;
        private readonly List<MsdsAiCorrectionWindow> _lockedSearchWindows = new();
        private System.Drawing.Icon? _taskbarBigIcon;
        private System.Drawing.Icon? _taskbarSmallIcon;

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

        protected override void OnSourceInitialized(EventArgs e)
        {
            base.OnSourceInitialized(e);
            ApplyWin32WindowIcons();
        }

        private void ApplyWin32WindowIcons()
        {
            try
            {
                var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
                if (hwnd == IntPtr.Zero) return;

                var uri = new Uri("pack://application:,,,/Resources/Icons/qhs.ico", UriKind.Absolute);
                var sriBig = System.Windows.Application.GetResourceStream(uri);
                if (sriBig?.Stream != null)
                {
                    using (sriBig.Stream)
                        _taskbarBigIcon = new System.Drawing.Icon(sriBig.Stream, new System.Drawing.Size(48, 48));
                    SendMessage(hwnd, 0x0080 /* WM_SETICON */, (IntPtr)1 /* ICON_BIG */, _taskbarBigIcon.Handle);
                }

                var sriSmall = System.Windows.Application.GetResourceStream(uri);
                if (sriSmall?.Stream != null)
                {
                    using (sriSmall.Stream)
                        _taskbarSmallIcon = new System.Drawing.Icon(sriSmall.Stream, new System.Drawing.Size(16, 16));
                    SendMessage(hwnd, 0x0080 /* WM_SETICON */, (IntPtr)0 /* ICON_SMALL */, _taskbarSmallIcon.Handle);
                }
            }
            catch { }
        }

        protected override void OnClosed(EventArgs e)
        {
            base.OnClosed(e);
            _taskbarBigIcon?.Dispose();
            _taskbarSmallIcon?.Dispose();
            _taskbarBigIcon = null;
            _taskbarSmallIcon = null;
        }

        internal void SetMsdsDbSaving(bool saving)
        {
            _isMsdsDbSaving = saving;
            MainContent.IsEnabled = !saving;
            if (saving)
            {
                foreach (var window in OwnedWindows.OfType<MsdsAiCorrectionWindow>().Where(window => window.IsEnabled))
                {
                    window.IsEnabled = false;
                    _lockedSearchWindows.Add(window);
                }
            }
            else
            {
                foreach (var window in _lockedSearchWindows) window.IsEnabled = true;
                _lockedSearchWindows.Clear();
            }
        }

        protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
        {
            base.OnClosing(e);
            if (!_isMsdsDbSaving) return;

            e.Cancel = true;
            MessageBox.Show(this, "MSDS DB 저장 작업 중입니다. 저장 결과를 확인한 후 종료해 주세요.",
                "QCS 종료", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        private static readonly Dictionary<string, string> ProgramIds = new(StringComparer.Ordinal)
        {
            ["TestResult 조회"] = "TestResultListView.xaml.cs#Inquiry",
            ["Item 조회"] = "ItemListView.xaml.cs#Inquiry",
            ["MSDS 조회"] = "MsdsManagementView.xaml.cs#Inquiry",
            ["참조자료 조회"] = "ReferenceDataView.xaml.cs#Inquiry",
            ["AI 교정학습 조회"] = "MsdsNaturalInstructionView.cs#Inquiry",
            ["제품 대장 개정 조회"] = "AuditHistoryView.xaml.cs#FG_Inquiry",
            ["원료 대장 개정 조회"] = "AuditHistoryView.xaml.cs#RM_Inquiry",
            ["공통코드 조회"] = "CodeListView.xaml.cs#Inquiry",
            ["사용자코드 조회"] = "UserCodeListView.xaml.cs#Inquiry",
            ["Audit Log 조회"] = "MsdsAuditLogView.xaml.cs",
            ["CoA 발행"] = "CoARegistryView.xaml.cs", ["COA 조회"] = "MainWindow.xaml.cs#Menu_CoaInq_Click",
            ["Item 관리"] = "ItemListView.xaml.cs", ["TestResult 관리"] = "TestResultListView.xaml.cs",
            ["AI 교정학습 관리"] = "MsdsLearningManagementView.xaml.cs",
            ["제품 MSDS 등록"] = QcsAuthorizationService.FgRegistrationProgramId, ["원료 MSDS 등록"] = QcsAuthorizationService.RmRegistrationProgramId, ["MSDS 관리"] = "MsdsManagementView.xaml.cs",
            ["MSDS 대장출력"] = "MsdsInventoryExportView.xaml.cs",
            ["제품 대장 개정 관리"] = "AuditHistoryView.xaml.cs#FG",
            ["원료 대장 개정 관리"] = "AuditHistoryView.xaml.cs#RM",
            ["참조자료 관리"] = "ReferenceDataView.xaml.cs", ["공통코드 관리"] = "CodeListView.xaml.cs", ["사용자코드 관리"] = "UserCodeListView.xaml.cs",
            ["DB 스키마 조회"] = "DatabaseSchemaView.xaml.cs", ["Data Import"] = "MainWindow.xaml.cs#MenuDataImport_Click",
            ["Data Export"] = "MainWindow.xaml.cs#MenuDataExport_Click"
        };
        internal static QcsAuditLog.ProgramInfo AuditProgram(string name) => new(
            ProgramIds.GetValueOrDefault(name) ?? (name switch
            {
                "사용자 관리" => "UserManagementView.xaml.cs",
                "프로그램 접근 권한 관리" => "AccessPermissionView.xaml.cs",
                "Admin 관리" => "AdminManagementView.xaml.cs",
                "사용자 전환" => "UserSwitchView.xaml.cs",
                _ => name
            }), name);

        private void RecordScreenOpened(string name)
        {
            var user = GetCurrentUser();
            if (user == null) return;
            try { QcsAuditLog.RecordScreenOpened(user, AuditProgram(name)); }
            catch (Exception ex) { SetRunStatus("감사 로그 기록 실패: " + ex.Message); }
        }

        public MainWindow()
        {
            InitializeComponent();
            Closed += (_, _) => { foreach (var tab in MainTabControl.Items.OfType<System.Windows.Controls.TabItem>()) if (tab.Content is MsdsLearningManagementView learning) learning.CloseDiagnostic(); };
            MainTabControl.SelectionChanged += (_, e) =>
            {
                if (!ReferenceEquals(e.OriginalSource, MainTabControl)) return;
                foreach (var removed in e.RemovedItems.OfType<System.Windows.Controls.TabItem>())
                {
                    if (removed.Content is MsdsRegistrationView reg) reg.CloseAnalysisReview();
                    else if (removed.Content is MsdsManagementView mgmt) mgmt.CloseAnalysisReview();
                }
            };
            // Windows identity can be shown without a database connection.
            // Name, department and activation state will be loaded from QHS_USERS
            // after DatabaseManager integration is available.
            CurrentUserText.Text = $"{Environment.UserName}(Windows ID)";
            UserStatusIcon.ToolTip = "사용자 활성화 상태 확인 전";
            Loaded += (_, _) =>
            {
                try { RefreshCurrentUserStatus(); }
                catch { /* Startup DB error is handled by existing initialization flow. */ }
            };

        }

        // Public UI update hooks for the future DB startup/user registration flow.
        // Database connection checks are intentionally NOT simulated here.
        public void SetRunStatus(string message)
        {
            RunStatusText.Text = message ?? string.Empty;
        }

        public void SetDatabaseStatus(int connected, int total, string? details = null)
        {
            if (total <= 0 || connected < 0 || connected > total)
                throw new ArgumentOutOfRangeException(nameof(connected));

            string dbMode = DatabaseManager.ActiveDatabaseMode == 1 ? "Network" : "Local";
            DatabaseStatusText.Text = connected == total
                ? $"DB 연결: {connected}/{total} 정상 ({dbMode})"
                : connected == 0
                    ? $"DB 연결: {connected}/{total} 연결 오류 ({dbMode})"
                    : $"DB 연결: {connected}/{total} 일부 오류 ({dbMode})";
            DatabaseStatusIcon.Fill = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
                    connected == total ? "#16A34A" : connected == 0 ? "#DC2626" : "#EAB308"));
            string dbFolder = System.IO.Path.GetDirectoryName(DatabaseManager.GetDbPath("common")) ?? "";
            DatabaseStatusText.ToolTip = $"접속 DB: {dbMode}\nDB 폴더: {dbFolder}\n{details ?? DatabaseStatusText.Text}";
        }

        // Compatibility overload for existing startup calls. Always use the DB role.
        public void SetCurrentUser(string windowsId, string name, string department, bool isActive)
        {
            try
            {
                var current = GetCurrentUser();
                SetCurrentUser(current?.WindowsId ?? windowsId, current?.Name ?? name, current?.UserLevel ?? 0);
            }
            catch
            {
                SetCurrentUser(windowsId, name, 0);
            }
        }

        public void SetCurrentUser(string windowsId, string name, int userLevel)
        {
            string role = userLevel == 9 ? "IT 관리자" : userLevel == 8 ? "시스템관리자" : userLevel == 1 ? "일반사용자" : "비활성";
            CurrentUserText.Text = $"{name}({windowsId}, {role})";
            UserStatusIcon.Fill = new System.Windows.Media.SolidColorBrush(
                (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(
                    userLevel == 0 ? "#94A3B8" : "#16A34A"));
            UserStatusIcon.ToolTip = role;
        }

        private QcsUser? _cachedCurrentUser;

        internal QcsUser? GetCurrentUser()
        {
            string activeId = _switchedUserId ?? Environment.UserName;
            if (_cachedCurrentUser != null) return _cachedCurrentUser;
            try
            {
                _cachedCurrentUser = StartupUserService.FindByWindowsId(activeId);
                return _cachedCurrentUser;
            }
            catch (Microsoft.Data.Sqlite.SqliteException)
            {
                Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
                try
                {
                    _cachedCurrentUser = StartupUserService.FindByWindowsId(activeId);
                    return _cachedCurrentUser;
                }
                catch
                {
                    return _cachedCurrentUser;
                }
            }
        }

        public void RefreshCurrentUserStatus()
        {
            _cachedCurrentUser = null;
            var current = GetCurrentUser();
            if (current != null) SetCurrentUser(current.WindowsId, current.Name, current.UserLevel);
            else SetCurrentUser(_switchedUserId ?? Environment.UserName, "사용자 확인 불가", 0);
        }

        private bool RequireProgramAccess(string tabHeader)
        {
            if (!ProgramIds.TryGetValue(tabHeader, out var programId)) return true;
            var current = GetCurrentUser();
            if (QcsAuthorizationService.CanAccessProgram(current, programId)) return true;
            SetRunStatus($"접근 제한: {tabHeader} 프로그램 사용권한이 없습니다.");
            MessageBox.Show("해당 프로그램의 사용권한이 없습니다.", "권한 안내", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }

        // ===================================================================
        // 📥 데이터 관리 - Import / Export 실구현 영역
        // ===================================================================

        private void MenuDataImport_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireProgramAccess("Data Import")) return;
            RecordScreenOpened("Data Import");
            var actor = GetCurrentUser();
            if (actor == null) return;
            string currentFolder = QcsExportPaths.AppBaseDirectory;

            OpenFileDialog openFileDialog = new OpenFileDialog
            {
                InitialDirectory = currentFolder,
                Filter = "데이터 파일 (*.csv;*.xlsx;*.xls)|*.csv;*.xlsx;*.xls|CSV 파일 (*.csv)|*.csv|Excel 파일 (*.xlsx;*.xls)|*.xlsx;*.xls|모든 파일 (*.*)|*.*",
                Title = "데이터 임포트 파일 선택"
            };

            if (openFileDialog.ShowDialog() == true)
            {
                try
                {
                    string ext = Path.GetExtension(openFileDialog.FileName).ToLower();
                    if (ext == ".xlsx" || ext == ".xls")
                        DatabaseManager.ImportExcelToSqlite(openFileDialog.FileName, actor);
                    else
                        DatabaseManager.ImportCsvToSqlite(openFileDialog.FileName, actor);

                    MessageBox.Show("데이터 임포트가 성공적으로 완료되었습니다.", "완료", MessageBoxButton.OK, MessageBoxImage.Information);
                }
                catch (InvalidOperationException)
                {
                    // DetectTableFromHeaders에서 이미 MessageBox 표시 후 throw 했으므로 추가 처리 불필요
                }
                catch (Exception ex)
                {
                    if (!DbFailureDialog.TryShow(this, "Data Import", ex, null))
                    QhsErrorDialog.Show($"임포트 중 오류 발생:\n{DatabaseManager.FormatDbError(ex)}", "에러", screen: "QHS 메인");
                }
            }
        }

        private void MenuDataExport_Click(object sender, RoutedEventArgs e)
        {
            if (!RequireProgramAccess("Data Export")) return;
            RecordScreenOpened("Data Export");
            MessageBox.Show("Data Export 기능은 현재 준비 중입니다.", "안내", MessageBoxButton.OK, MessageBoxImage.Information);
        }

        // ===================================================================
        // 🧱 XAML 연결용 실구현 영역 (탭 동적 생성 및 연동)
        // ===================================================================

        private void AddOrSelectTab(string tabHeader, UIElement? customContent = null)
        {
            if (!RequireProgramAccess(tabHeader)) return;
            foreach (TabItem item in MainTabControl.Items)
            {
                if (item.Tag != null && item.Tag.ToString() == tabHeader)
                {
                    MainTabControl.SelectedItem = item;
                    return;
                }
            }

            TabItem newTab = new TabItem
            {
                Tag = tabHeader,
                Padding = new Thickness(10, 5, 10, 5)
            };

            Grid headerGrid = new Grid();
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });

            TextBlock txtTitle = new TextBlock
            {
                Text = tabHeader,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 10, 0)
            };
            Grid.SetColumn(txtTitle, 0);
            headerGrid.Children.Add(txtTitle);

            Button btnClose = new Button
            {
                Content = "×",
                FontSize = 14,
                FontWeight = FontWeights.Bold,
                Width = 16,
                Height = 16,
                HorizontalContentAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Cursor = System.Windows.Input.Cursors.Hand,
                Background = System.Windows.Media.Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = System.Windows.Media.Brushes.DimGray
            };

            btnClose.MouseEnter += (s, e) => btnClose.Foreground = System.Windows.Media.Brushes.Red;
            btnClose.MouseLeave += (s, e) => btnClose.Foreground = System.Windows.Media.Brushes.DimGray;

            btnClose.Click += (s, e) =>
            {
                e.Handled = true;
                if (newTab.Content is UserCodeListView view && !view.CanDiscardChanges()) return;
                if (newTab.Content is MsdsLearningManagementView learning) learning.CloseDiagnostic();
                if (newTab.Content is MsdsRegistrationView registration) registration.CloseAnalysisReview();
                if (newTab.Content is MsdsManagementView management) management.CloseAnalysisReview();
                MainTabControl.Items.Remove(newTab);
            };

            Grid.SetColumn(btnClose, 1);
            headerGrid.Children.Add(btnClose);
            newTab.Header = headerGrid;

            newTab.Content = customContent ?? new TextBlock
            {
                Text = $"{tabHeader} 화면이 준비 중입니다.",
                Margin = new Thickness(20),
                FontSize = 16,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                VerticalAlignment = System.Windows.VerticalAlignment.Center
            };

            MainTabControl.Items.Add(newTab);
            MainTabControl.SelectedItem = newTab;
            RecordScreenOpened(tabHeader);
        }

        private void Menu_Item_Click(object sender, RoutedEventArgs e)
        {
            ItemListView itemListView = new ItemListView();
            AddOrSelectTab("Item 관리", itemListView);
        }

        private void Menu_Test_Click(object sender, RoutedEventArgs e)
        {
            TestResultListView testListView = new TestResultListView();
            AddOrSelectTab("TestResult 관리", testListView);
        }

        private void Menu_UserCode_Click(object sender, RoutedEventArgs e)
        {
            if (RequireProgramAccess("사용자코드 관리")) AddOrSelectTab("사용자코드 관리", new UserCodeListView());
        }

        private void Menu_Code_Click(object sender, RoutedEventArgs e)
        {
            if (GetCurrentUser()?.UserLevel != 9) { SetRunStatus("공통코드 관리: Admin 전용입니다."); MessageBox.Show("해당 프로그램은 Admin 전용입니다.", "권한 안내", MessageBoxButton.OK, MessageBoxImage.Information); return; }
            CodeListView codeListView = new CodeListView();
            AddOrSelectTab("공통코드 관리", codeListView);
        }

        private void Menu_CoaReg_Click(object sender, RoutedEventArgs e)
        {
            CoARegistryView registryView = new CoARegistryView();
            AddOrSelectTab("CoA 발행", registryView);
        }


        private void OpenInquiry(string header, Func<UIElement> createView)
        {
            if (RequireProgramAccess(header))
                AddOrSelectTab(header, createView());
        }

        private void Menu_TestInquiry_Click(object sender, RoutedEventArgs e)
            => OpenInquiry("TestResult 조회", () => new TestResultListView(readOnly: true));

        private void Menu_ItemInquiry_Click(object sender, RoutedEventArgs e)
            => OpenInquiry("Item 조회", () => new ItemListView(readOnly: true));

        private void Menu_MsdsInquiry_Click(object sender, RoutedEventArgs e)
            => OpenInquiry("MSDS 조회", () => new MsdsManagementView(readOnly: true));

        private void Menu_ReferenceInquiry_Click(object sender, RoutedEventArgs e)
            => OpenInquiry("참조자료 조회", () => new ReferenceDataView(readOnly: true));

        private void Menu_LearningInquiry_Click(object sender, RoutedEventArgs e)
            => OpenInquiry("AI 교정학습 조회", () => new MsdsNaturalInstructionView(readOnly: true));

        private void Menu_FgRevisionInquiry_Click(object sender, RoutedEventArgs e)
            => OpenInquiry("제품 대장 개정 조회", () => new AuditHistoryView("FG", readOnly: true));

        private void Menu_RmRevisionInquiry_Click(object sender, RoutedEventArgs e)
            => OpenInquiry("원료 대장 개정 조회", () => new AuditHistoryView("RM", readOnly: true));

        private void Menu_CodeInquiry_Click(object sender, RoutedEventArgs e)
            => OpenInquiry("공통코드 조회", () => new CodeListView(readOnly: true));

        private void Menu_UserCodeInquiry_Click(object sender, RoutedEventArgs e)
            => OpenInquiry("사용자코드 조회", () => new UserCodeListView(readOnly: true));

        private void Menu_CoaInq_Click(object sender, RoutedEventArgs e)
        {
            OpenInquiry("COA 조회", () => new CoaInquiryView());
        }

        // =====================================================
        // MSDS 메뉴
        // =====================================================

        private void Menu_MsdsLearning_Click(object sender, RoutedEventArgs e)
        {
            if (RequireProgramAccess("AI 교정학습 관리")) AddOrSelectTab("AI 교정학습 관리", new MsdsNaturalInstructionView());
        }

        private void Menu_MsdsReg_Click(object sender, RoutedEventArgs e)
        {
            if (RequireProgramAccess("제품 MSDS 등록")) AddOrSelectTab("제품 MSDS 등록", new MsdsRegistrationView("FG"));
        }

        private void Menu_MsdsRawReg_Click(object sender, RoutedEventArgs e)
        {
            if (RequireProgramAccess("원료 MSDS 등록")) AddOrSelectTab("원료 MSDS 등록", new MsdsRegistrationView("RM"));
        }

        private void Menu_MsdsManage_Click(object sender, RoutedEventArgs e)
        {
            AddOrSelectTab("MSDS 관리", new MsdsManagementView());
        }

        private void Menu_RmInventory_Click(object sender, RoutedEventArgs e)
        {
            AddOrSelectTab("MSDS 대장출력", new MsdsInventoryExportView());
        }

        private void Menu_MsdsAuditLog_Click(object sender, RoutedEventArgs e)
        {
            OpenInquiry("Audit Log 조회", () => new MsdsAuditLogView());
        }

        private void Menu_FgAuditHistory_Click(object sender, RoutedEventArgs e)
        {
            if (RequireProgramAccess("제품 대장 개정 관리")) AddOrSelectTab("제품 대장 개정 관리", new AuditHistoryView("FG"));
        }

        private void Menu_RmAuditHistory_Click(object sender, RoutedEventArgs e)
        {
            if (RequireProgramAccess("원료 대장 개정 관리")) AddOrSelectTab("원료 대장 개정 관리", new AuditHistoryView("RM"));
        }

        private void Menu_MsdsReference_Click(object sender, RoutedEventArgs e)
        {
            AddOrSelectTab("참조자료 관리", new ReferenceDataView());
        }


        // =====================================================
        // 시스템 메뉴
        // =====================================================

        private void Menu_UserManage_Click(object sender, RoutedEventArgs e)
        {
            var current = GetCurrentUser();
            if (current == null || !QcsAuthorizationService.CanManageUsers(current.UserLevel))
            {
                SetRunStatus("접근 제한: 사용자 관리는 시스템관리자 이상만 사용할 수 있습니다.");
                MessageBox.Show("사용자 관리는 시스템관리자 이상만 사용할 수 있습니다.", "권한 안내", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            AddOrSelectTab("사용자 관리", new UserManagementView());
        }

        private void Menu_AccessManage_Click(object sender, RoutedEventArgs e)
        {
            var current = GetCurrentUser();
            if (current == null || !QcsAuthorizationService.CanManageProgramPermissions(current.UserLevel))
            {
                SetRunStatus("접근 제한: 프로그램 권한 관리는 시스템관리자 이상만 사용할 수 있습니다.");
                MessageBox.Show("프로그램 권한 관리는 시스템관리자 이상만 사용할 수 있습니다.", "권한 안내", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            AddOrSelectTab("프로그램 접근 권한 관리", new AccessPermissionView());
        }

        private void Menu_AdminManage_Click(object sender, RoutedEventArgs e)
        {
            var current = GetCurrentUser();
            if (current?.UserLevel != QcsAuthorizationService.LevelAdmin)
            {
                SetRunStatus("접근 제한: Admin 관리는 IT 관리자 전용입니다.");
                MessageBox.Show("Admin 관리는 IT 관리자만 사용할 수 있습니다.", "권한 안내", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            AddOrSelectTab("Admin 관리", new AdminManagementView());
        }

        private void Menu_SwitchUser_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new Window
            {
                Title = "사용자 전환", Width = 410, SizeToContent = SizeToContent.Height,
                ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Background = System.Windows.Media.Brushes.White,
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Malgun Gothic")
            };
            var panel = new StackPanel { Margin = new Thickness(24) };
            dialog.Content = panel;
            panel.Children.Add(new TextBlock { Text = "사용자 ID", Margin = new Thickness(0, 0, 0, 6) });
            var idInput = new TextBox { Height = 34, Padding = new Thickness(8, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center };
            panel.Children.Add(idInput);
            panel.Children.Add(new TextBlock { Text = "비밀번호", Margin = new Thickness(0, 16, 0, 6) });
            var passwordInput = new PasswordBox { Height = 34, Padding = new Thickness(8, 0, 8, 0),
                VerticalContentAlignment = VerticalAlignment.Center };
            panel.Children.Add(passwordInput);
            var hint = new TextBlock { Foreground = System.Windows.Media.Brushes.Firebrick,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
            panel.Children.Add(hint);
            var buttons = new StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Right,
                Margin = new Thickness(0, 22, 0, 0) };
            var cancel = new Button { Content = "취소", Width = 85, Height = 34, IsCancel = true };
            var confirm = new Button { Content = "전환", Width = 85, Height = 34, IsDefault = true,
                Margin = new Thickness(8, 0, 0, 0) };
            if (System.Windows.Application.Current.TryFindResource("QcsActionButton") is Style actionStyle)
                cancel.Style = actionStyle;
            if (System.Windows.Application.Current.TryFindResource("QcsPrimaryButton") is Style primaryStyle)
                confirm.Style = primaryStyle;
            cancel.Click += (_, _) => dialog.DialogResult = false;
            QcsUser? authenticated = null;
            confirm.Click += (_, _) =>
            {
                try
                {
                    authenticated = StartupUserService.AuthenticateSwitch(idInput.Text, passwordInput.Password);
                    if (authenticated == null)
                    {
                        hint.Text = "사용자 ID 또는 비밀번호가 올바르지 않습니다.";
                        passwordInput.Clear();
                        passwordInput.Focus();
                        SetRunStatus("사용자 전환 실패: 인증 정보가 일치하지 않습니다.");
                        return;
                    }
                    dialog.DialogResult = true;
                }
                catch (Exception ex)
                {
                    hint.Text = "인증 처리 중 오류가 발생했습니다.";
                    SetRunStatus("사용자 전환 실패: DB 인증 오류");
                    QhsErrorDialog.Show(dialog, ex.Message, "사용자 인증 오류", screen: "QHS 메인");
                }
            };
            buttons.Children.Add(cancel);
            buttons.Children.Add(confirm);
            panel.Children.Add(buttons);
            dialog.Loaded += (_, _) => idInput.Focus();
            RecordScreenOpened("사용자 전환");
            if (QcsModal.Show(dialog, this) == true && authenticated != null)
            {
                foreach (var tab in MainTabControl.Items.OfType<TabItem>().ToList())
                    if (tab.Content is UserCodeListView view && !view.CanDiscardChanges()) { SetRunStatus("사용자 전환 취소"); return; }
                foreach (var tab in MainTabControl.Items.OfType<TabItem>())
                    if (tab.Content is CodeListView codes && !codes.CanDiscardChanges()) { SetRunStatus("사용자 전환 취소"); return; }
                foreach (var window in System.Windows.Application.Current.Windows.OfType<Window>().Reverse().ToList())
                {
                    if (window == this || !System.Windows.Application.Current.Windows.OfType<Window>().Contains(window)) continue;
                    window.Close();
                    if (System.Windows.Application.Current.Windows.OfType<Window>().Contains(window)) { SetRunStatus("사용자 전환 취소"); return; }
                }
                MainTabControl.Items.Clear();
                _switchedUserId = authenticated.WindowsId;
                RefreshCurrentUserStatus();
                SetRunStatus($"사용자 전환 완료: {authenticated.Name} ({authenticated.WindowsId})");
            }
            else
            {
                SetRunStatus("사용자 전환 취소: 기존 사용자를 유지합니다.");
            }
        }

        private void Menu_DatabaseSchema_Click(object sender, RoutedEventArgs e)
        {
            AddOrSelectTab("DB 스키마 조회", new DatabaseSchemaView());
        }
    }
}
