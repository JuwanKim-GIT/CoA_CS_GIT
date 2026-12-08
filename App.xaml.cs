using System;
using System.Linq;
using System.Windows;
using MessageBox = System.Windows.MessageBox;

namespace QCS
{
    public partial class App : System.Windows.Application
    {
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window, object> HookedChildWindows = new();

        private const uint ES_CONTINUOUS = 0x80000000;
        private const uint ES_SYSTEM_REQUIRED = 0x00000001;

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern uint SetThreadExecutionState(uint esFlags);

        private static void OnSessionSwitch(object sender, Microsoft.Win32.SessionSwitchEventArgs e)
        {
            if (e.Reason == Microsoft.Win32.SessionSwitchReason.SessionUnlock ||
                e.Reason == Microsoft.Win32.SessionSwitchReason.ConsoleConnect ||
                e.Reason == Microsoft.Win32.SessionSwitchReason.RemoteConnect)
            {
                try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
            }
        }

        private static void OnPowerModeChanged(object sender, Microsoft.Win32.PowerModeChangedEventArgs e)
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume)
            {
                try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            try { SetThreadExecutionState(ES_CONTINUOUS); } catch { }
            try
            {
                Microsoft.Win32.SystemEvents.SessionSwitch -= OnSessionSwitch;
                Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            }
            catch { }
            base.OnExit(e);
        }

        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            try { SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED); } catch { }
            try
            {
                Microsoft.Win32.SystemEvents.SessionSwitch += OnSessionSwitch;
                Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
            }
            catch { }
            DispatcherUnhandledException += (_, args) =>
            {
                if (args.Exception is Microsoft.Data.Sqlite.SqliteException sqlEx ||
                    args.Exception.InnerException is Microsoft.Data.Sqlite.SqliteException)
                {
                    try { Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools(); } catch { }
                    MessageBox.Show(
                        "네트워크 DB 연결이 일시적으로 끊겼거나 잠금이 발생했습니다.\n연결 풀을 초기화했으니 방금 작업을 다시 시도해 주세요.\n\n상세: " + args.Exception.Message,
                        "QHS DB 연결 복구", MessageBoxButton.OK, MessageBoxImage.Warning);
                    args.Handled = true;
                    return;
                }
                MessageBox.Show(
                    "작업 중 예기치 않은 오류가 발생했습니다.\n\n" + args.Exception.Message,
                    "QHS 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                args.Handled = true;
            };
            DataGridPersonalization.Install();
            EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
            {
                if (sender is Window child && child.Owner is Window owner && HookedChildWindows.TryAdd(child, owner))
                {
                    child.Closed += (_, _) =>
                    {
                        try
                        {
                            if (owner.IsLoaded && owner.IsVisible)
                            {
                                if (owner.WindowState == WindowState.Minimized)
                                    owner.WindowState = WindowState.Normal;
                                owner.Activate();
                            }
                        }
                        catch { }
                    };
                }
            }));
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                // 개별 DB 상태는 초기화 성공 여부와 별개로 확인한다.
                var dbStates = StartupUserService.CheckDatabases();
                // 기존 초기화(ATTACH, 인덱스 준비 등)는 그대로 실행한다.
                // 일부 DB가 실패한 경우에도 정상 DB를 사용하는 기능은 유지한다.
                try { DatabaseManager.Initialize(); }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine("DB 초기화 경고: " + ex.Message); }

                if (dbStates["common"] != "정상")
                {
                    MessageBox.Show("사용자 정보를 저장하는 common DB에 연결할 수 없습니다.\n" + dbStates["common"],
                        "QHS 시작 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                    Shutdown(1); return;
                }

                QcsAuthorizationService.EnsureSecurityMetadata();

                QcsUser? user = StartupUserService.FindCurrentUser();
                if (user is null)
                {
                    var registration = new FirstUserRegistrationWindow();
                    if (registration.ShowDialog() != true) { Shutdown(); return; }
                    user = registration.RegisteredUser;
                }

                if (user == null || !QcsAuthorizationService.IsActive(user.UserLevel))
                {
                    MessageBox.Show("비활성 계정은 QHS 프로그램을 사용할 수 없습니다.\n시스템관리자 또는 IT 관리자에게 활성화를 요청해 주세요.",
                        "QHS 사용 제한", MessageBoxButton.OK, MessageBoxImage.Information);
                    Shutdown(); return;
                }

                var main = new MainWindow();
                MainWindow = main;
                int connected = dbStates.Values.Count(v => v == "정상");
                string details = string.Join("\n", dbStates.Select(v => v.Key + ": " + v.Value));
                main.SetDatabaseStatus(connected, dbStates.Count, details);
                if (user != null) main.SetCurrentUser(user.WindowsId, user.Name, user.UserLevel);
                main.SetRunStatus(connected == dbStates.Count ? "준비 완료" : "일부 DB 연결 오류");
                ShutdownMode = ShutdownMode.OnMainWindowClose;
                main.Show();
            }
            catch (Exception ex)
            {
                MessageBox.Show("프로그램 시작 중 오류가 발생했습니다.\n" + ex.Message,
                    "QHS 시작 오류", MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }
    }
}
