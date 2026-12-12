using Microsoft.Data.Sqlite;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

using System.Windows.Controls.Primitives;

using DataFormats = System.Windows.DataFormats;

// 🎯 [WPF 전용 매싱 강제 지정] 남은 28개 에러를 격파하기 위한 별칭 추가
using MessageBox = System.Windows.MessageBox;
using UserControl = System.Windows.Controls.UserControl;
using TextBox = System.Windows.Controls.TextBox;
using Button = System.Windows.Controls.Button;
using DataGrid = System.Windows.Controls.DataGrid;       // Grid 컨트롤 모호성 해결
using Clipboard = System.Windows.Clipboard;             // 클립보드 기능 모호성 해결
using KeyEventArgs = System.Windows.Input.KeyEventArgs; // 2층 PreviewKeyDown 이벤트 모호성 해결
using Orientation = System.Windows.Controls.Orientation; // Orientation 레이아웃 모호성 해결

using Excel = NetOffice.ExcelApi;

namespace QCS
{
    /// <summary>
    /// Interaction logic for CoARegistryView.xaml
    /// </summary>
    public partial class CoARegistryView : UserControl
    {
        // 입력용 그리드와 연동될 동적 컬렉션
        private ObservableCollection<PreviewItem> _inputList = new ObservableCollection<PreviewItem>();
        private bool _syncingGridSelection;

        public CoARegistryView()
        {
            InitializeComponent();
            CheckAndInitStartNumber();
            DgInput.ItemsSource = _inputList;
        }

        /// <summary>
        /// 프로그램 최초 실행 시 zx_code_mstr에서 시작 번호를 조회하고, 없으면 유효한 값을 입력받아 생성하는 메서드
        /// </summary>
        private void CheckAndInitStartNumber()
        {
            // Online 모드일 경우 시작번호 팝업을 건너뛰고 바로 리턴 (301번대 사용)
            if (DatabaseManager.IsOnline)
                return;

            bool hasConfig = false;

            try
            {
                using (var conn = DatabaseManager.OpenConnection("coa"))
                {

                    // 1. 기존에 설정된 고유 시작 번호 필드가 있는지 조회 (Read)
                    string checkQuery = "SELECT COUNT(*) FROM zx_code_mstr WHERE zx_code_fldname = 'CoA_CS_Start_Num';";
                    using (var cmd = new Microsoft.Data.Sqlite.SqliteCommand(checkQuery, conn))
                    {
                        long count = (long)(cmd.ExecuteScalar() ?? throw new InvalidOperationException("COUNT query returned null."));
                        if (count > 0) hasConfig = true;
                    }

                    // 2. 설정값이 이미 존재한다면 예외 없이 즉시 통과! (아무것도 건드리지 않음)
                    if (hasConfig) return;

                    // 3. 설정값이 없으면 올바른 값을 입력받기 위한 입력창 가동
                    string userInput = "";
                    List<string> validInputs = new List<string> { "501", "601", "701", "801", "901" };

                    while (true)
                    {
                        string tempValue = "";
                        bool isCanceled = true;

                        //  중복과 불필요한 윈폼 찌꺼기 경로 코드를 완전히 걷어내고 정석으로 마감
                        Window inputWindow = new Window
                        {
                            Title = "최초 실행 설정 (User Configuration)",
                            Width = 400,
                            SizeToContent = SizeToContent.Height,
                            WindowStartupLocation = WindowStartupLocation.CenterScreen, // 한 줄만 깔끔하게 유지
                            ResizeMode = ResizeMode.NoResize,
                            Topmost = true // 쉼표나 별도 선언 없이 깔끔하게 true로 닫기
                        };
                        StackPanel sp = new StackPanel { Margin = new Thickness(20) }; // 마진을 넓혀 여백 확보
                        TextBlock txtMsg = new TextBlock
                        {
                            Text = "오프라인 사용자 구분을 위한 고유 시작 번호를 입력해 주세요.\n\n[입력 가능 값]: 501, 601, 701, 801, 901",
                            Margin = new Thickness(0, 0, 0, 12),
                            TextWrapping = TextWrapping.Wrap
                        };
                        TextBox txtInput = new TextBox { Height = 26, Text = "501", VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 0, 15) };

                        // 🎯 버튼 구역 상단 여백 보정
                        Grid btnGrid = new Grid { Margin = new Thickness(0, 5, 0, 0) };
                        btnGrid.ColumnDefinitions.Add(new ColumnDefinition());
                        btnGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
                        btnGrid.ColumnDefinitions.Add(new ColumnDefinition());

                        Button btnOk = new Button { Content = "확인", Height = 26 };
                        Button btnCancel = new Button { Content = "취소", Height = 26 };

                        // 🎯 [이벤트 핸들러] 확인/취소 시 플래그 제어 및 창 닫기
                        btnOk.Click += (s, e) => { isCanceled = false; tempValue = txtInput.Text.Trim(); inputWindow.Close(); };
                        btnCancel.Click += (s, e) => { inputWindow.Close(); };

                        Grid.SetColumn(btnOk, 0);
                        Grid.SetColumn(btnCancel, 2);
                        btnGrid.Children.Add(btnOk);
                        btnGrid.Children.Add(btnCancel);

                        sp.Children.Add(txtMsg);
                        sp.Children.Add(txtInput);
                        sp.Children.Add(btnGrid);
                        inputWindow.Content = sp;

                        // 모달 팝업으로 기동 (WPF 순정 엔진 작동)
                        inputWindow.ShowDialog();

                        // 🎯 사용자가 취소를 누르거나 입력을 비워둔 경우 방어벽
                        if (isCanceled || string.IsNullOrEmpty(tempValue))
                        {
                            MessageBox.Show("초기 설정 없이는 CoA 발행 기능을 이용할 수 없습니다.\n조회 및 발행 기능이 비활성화됩니다.", "알림", MessageBoxButton.OK, MessageBoxImage.Warning);
                            this.IsEnabled = false;
                            return;
                        }

                        // 유효성 검사 성공 시 userInput 변수에 값을 채우고 루프 탈출
                        if (validInputs.Contains(tempValue))
                        {
                            userInput = tempValue;
                            break;
                        }

                        MessageBox.Show("잘못된 입력입니다!\n시작 번호는 반드시 501, 601, 701, 801, 901 중 하나여야만 합니다.", "경고", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }






                    // 4. 검증 완료된 값을 zx_code_mstr 테이블에 최종 생성 (Write)
                    // 와니의 규칙: zx_code_value는 빈 값, zx_code_cmmt에 입력값 주입
                    string insertQuery = @"
                        INSERT INTO zx_code_mstr (zx_code_fldname, zx_code_value, zx_code_cmmt, zx_code_desc1, zx_code_desc2)
                        VALUES ('CoA_CS_Start_Num', '', @UserValue, '오프라인 유저 구분 시작번호', '');

                        INSERT INTO zx_code_mstr (zx_code_fldname, zx_code_value, zx_code_cmmt, zx_code_desc1, zx_code_desc2)
                        VALUES ('CoA_CS_Next_Num', '', @UserValue, '다음 CoA 발행 순번', '');";


                    using (var insertCmd = new Microsoft.Data.Sqlite.SqliteCommand(insertQuery, conn))
                    {
                        insertCmd.Parameters.AddWithValue("@UserValue", userInput);
                        insertCmd.ExecuteNonQuery();
                    }

                    MessageBox.Show($"사용자 초기 설정이 완료되었습니다!\n지정된 시작 번호 대역: {userInput}", "성공", MessageBoxButton.OK, MessageBoxImage.Information);
                }
            }
            catch (Exception ex)
            {
                // UI 잠금 기능인 `this.IsEnabled = false;`를 완전히 제거하여 그리드 오작동을 원천 차단!
                QhsErrorDialog.Show($"초기 설정 검사 중 오류가 발생했습니다:\n{ex.Message}", "시스템 오류", screen: "CoA 발행");
            }
        }
        /// <summary>
        /// New 버튼 클릭 이벤트 핸들러 (마스터, 수량, 크로마스칸, 배치 및 날짜/만료일 통합 검증)
        /// </summary>
        private string ReserveCoaNumber()
        {
            string today = DateTime.Now.ToString("yyyyMMdd");
            using (var conn = DatabaseManager.OpenConnection("coa"))
            {
                using (var busy = new SqliteCommand("PRAGMA busy_timeout = 10000;", conn)) busy.ExecuteNonQuery();
                // BEGIN IMMEDIATE: 다른 사용자가 동일한 Next_Num을 읽지 못하도록 먼저 쓰기 잠금을 확보한다.
                using (var begin = new SqliteCommand("BEGIN IMMEDIATE;", conn)) begin.ExecuteNonQuery();
                try
                {
                    string ReadCode(string name)
                    {
                        using (var cmd = new SqliteCommand("SELECT zx_code_cmmt FROM zx_code_mstr WHERE zx_code_fldname = @Name LIMIT 1;", conn))
                        {
                            cmd.Parameters.AddWithValue("@Name", name);
                            return cmd.ExecuteScalar()?.ToString()?.Trim() ?? "";
                        }
                    }
                    void WriteCode(string name, string value)
                    {
                        using (var cmd = new SqliteCommand("UPDATE zx_code_mstr SET zx_code_cmmt = @Value WHERE zx_code_fldname = @Name;", conn))
                        {
                            cmd.Parameters.AddWithValue("@Value", value);
                            cmd.Parameters.AddWithValue("@Name", name);
                            if (cmd.ExecuteNonQuery() > 0) return;
                        }
                        using (var cmd = new SqliteCommand("INSERT INTO zx_code_mstr (zx_code_fldname, zx_code_value, zx_code_cmmt) VALUES (@Name, @Name, @Value);", conn))
                        {
                            cmd.Parameters.AddWithValue("@Name", name);
                            cmd.Parameters.AddWithValue("@Value", value);
                            cmd.ExecuteNonQuery();
                        }
                    }
                    string startText = ReadCode("CoA_CS_Start_Num");
                    if (!int.TryParse(startText, out int start) || start < 0)
                        throw new InvalidOperationException("CoA_CS_Start_Num 설정값이 올바르지 않습니다.");
                    string prefix = $"CoA-{today}-{startText[0]}";
                    string markerName = "CoA_CS_Last_Reserve_Date";
                    string lastDate = ReadCode(markerName);
                    string nextText = ReadCode("CoA_CS_Next_Num");
                    if (!int.TryParse(nextText, out int next)) next = start;
                    if (lastDate != today)
                    {
                        // 기존 발행번호가 있는 경우 가장 큰 번호 이후로 이어서 예약한다.
                        using (var cmd = new SqliteCommand("SELECT coa_no FROM coa_mstr WHERE coa_no LIKE @Prefix || '%' ORDER BY coa_no DESC LIMIT 1;", conn))
                        {
                            cmd.Parameters.AddWithValue("@Prefix", prefix);
                            string latest = cmd.ExecuteScalar()?.ToString() ?? "";
                            string suffix = latest.Length > 0 ? latest.Substring(latest.LastIndexOf('-') + 1) : "";
                            if (int.TryParse(suffix, out int lastIssued)) next = Math.Max(start, lastIssued + 1);
                            else if (lastDate.Length == 0 && next > start) { /* 기존 당일 미발행 예약을 보호 */ }
                            else next = start;
                        }
                        WriteCode(markerName, today);
                    }
                    int reserved = next;
                    WriteCode("CoA_CS_Next_Num", checked(reserved + 1).ToString());
                    using (var commit = new SqliteCommand("COMMIT;", conn)) commit.ExecuteNonQuery();
                    return $"CoA-{today}-{reserved:D3}";
                }
                catch
                {
                    using (var rollback = new SqliteCommand("ROLLBACK;", conn)) rollback.ExecuteNonQuery();
                    throw;
                }
            }
        }
        private void BtnNew_Click(object sender, RoutedEventArgs e)
        {
            if (_inputList.Count == 0)
            {
                MessageBox.Show("입력 그리드에 데이터가 존재하지 않습니다.", "경고", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 번호는 New 클릭 시 예약한다. SQLite 쓰기 트랜잭션으로 동시 예약을 직렬화한다.
            if (string.IsNullOrEmpty(TxtCoaNo.Text))
            {
                try
                {
                    TxtCoaNo.Text = ReserveCoaNumber();
                }
                catch (Exception ex)
                {
                    QhsErrorDialog.Show($"CoA 번호 예약 실패: {ex.Message}", "오류", screen: "CoA 발행");
                    return;
                }
            }

            // 하단 결과 그리드 리셋
            TblPreview.ItemsSource = null;
            TblDetail.ItemsSource = null;

            List<PreviewItem> previewList = new List<PreviewItem>();

            // 전체 검증에 하나의 읽기 연결을 재사용한다.
            using (var validationConn = DatabaseManager.OpenConnection("coa"))
            {
                EnsurePt2PartLtrimIndex(validationConn);
                foreach (var inputItem in _inputList)
                {
                // 🎯 [수정] 기본값 초기화 구역
                string statusVal = "O";
                string msgVal = "Valid";
                string desc1Val = "";
                string desc2Val = "";
                string shelfVal = "0";
                string conv1Val = "0";
                string colorCodeVal = inputItem.ColorCode;
                string mfDateVal = inputItem.MfDate != null ? inputItem.MfDate.Trim() : "";
                string expDateVal = "";

                // [단계 1] QTY 유효성 검증 로직
                string rawQty = inputItem.Qty != null ? inputItem.Qty.Trim() : "0";
                if (string.IsNullOrEmpty(rawQty) || rawQty == "?" || !double.TryParse(rawQty, out double parsedQty) || parsedQty <= 0)
                {
                    statusVal = "X";
                    msgVal = "Wrong QTY";
                }

                // 입력 그리드는 그대로 두고 조회·미리보기·저장·발행에 같은 품목코드를 사용한다.
                string cleanItemCode = NormalizeItemCode(inputItem.BaseItemCode);

                // [단계 2] pt2_mstr 대조 진행
                if (statusVal == "O" && !string.IsNullOrEmpty(cleanItemCode))
                {
                    {
                        var conn = validationConn;
                        using (var cmd = ItemLookup(conn, cleanItemCode))
                        {
                            using (var reader = cmd.ExecuteReader())
                            {
                                if (reader.Read())
                                {
                                    desc1Val = reader["pt2_desc1"] != DBNull.Value ? reader["pt2_desc1"].ToString()?.Trim() ?? "" : "";
                                    desc2Val = reader["pt2_desc2"] != DBNull.Value ? reader["pt2_desc2"].ToString()?.Trim() ?? "" : "";
                                    shelfVal = reader["pt2_shelf"] != DBNull.Value ? reader["pt2_shelf"].ToString()?.Trim() ?? "" : "0";
                                    conv1Val = reader["pt2_conv1"] != DBNull.Value ? reader["pt2_conv1"].ToString()?.Trim() ?? "" : "0";
                                    string mstrColor = reader["pt2_color_code"] != DBNull.Value ? reader["pt2_color_code"].ToString()?.Trim() ?? "" : "";

                                    if (string.IsNullOrEmpty(colorCodeVal) || colorCodeVal == "-")
                                    {
                                        colorCodeVal = mstrColor;
                                    }

                                    // pt2_shelf 유효성 검증 (Wrong Shelf) → statusVal은 'O' 유지
                                    bool isShelfOk = int.TryParse(shelfVal, out int shelfCheck) && shelfCheck > 0;
                                    if (!isShelfOk)
                                    {
                                        msgVal = "Wrong Shelf";
                                    }

                                    // pt2_conv1 유효성 검증 (Wrong QTY) → statusVal을 'X'로 처리
                                    bool isConv1Ok = double.TryParse(conv1Val, out double conv1Check) && conv1Check > 0;
                                    if (!isConv1Ok)
                                    {
                                        statusVal = "X";
                                        msgVal = "Wrong QTY";
                                    }
                                }
                                else
                                {
                                    statusVal = "X";
                                    msgVal = "Wrong Item";
                                }
                            }
                        }
                    }
                }
                else if (statusVal == "O" && string.IsNullOrEmpty(cleanItemCode))
                {
                    statusVal = "X";
                    msgVal = "Wrong Item";
                }

                // [단계 3] CHS(Chromascan) 코드가 존재할 때 zx_code_mstr 대조 및 품명 치환
                string chsCode = inputItem.ChsCode != null ? inputItem.ChsCode.Trim() : "";

                if (statusVal == "O" && !string.IsNullOrEmpty(chsCode) && chsCode != "-")
                {
                    bool isChsValid = false;

                    {
                        var conn = validationConn;
                        string zxQuery = @"
                            SELECT zx_code_cmmt, zx_code_desc2 
                            FROM zx_code_mstr 
                            WHERE zx_code_fldname = 'CoA_ChromaScan' AND zx_code_value = @ChsCode 
                            LIMIT 1;";

                        using (var zxCmd = new SqliteCommand(zxQuery, conn))
                        {
                            zxCmd.Parameters.AddWithValue("@ChsCode", chsCode);
                            using (var zxReader = zxCmd.ExecuteReader())
                            {
                                if (zxReader.Read())
                                {
                                    isChsValid = true;

                                    try
                                    {
                                        string[] descParts = desc1Val.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                                        if (descParts.Length >= 3)
                                        {
                                            string targetPart = descParts[2];
                                            string baseColorCode = targetPart.Split('/')[0];
                                            if (!string.IsNullOrEmpty(baseColorCode))
                                            {
                                                desc1Val = desc1Val.Replace(baseColorCode, chsCode);
                                            }
                                        }
                                    }
                                    catch { }

                                    string zxDesc2 = zxReader["zx_code_desc2"] != DBNull.Value ? zxReader["zx_code_desc2"].ToString()?.Trim() ?? "" : "";
                                    if (!string.IsNullOrEmpty(zxDesc2))
                                    {
                                        desc2Val = zxDesc2;
                                    }

                                    string zxCmmt = zxReader["zx_code_cmmt"] != DBNull.Value ? zxReader["zx_code_cmmt"].ToString()?.Trim() ?? "" : "";
                                    if ((string.IsNullOrEmpty(colorCodeVal) || colorCodeVal == "-") && !string.IsNullOrEmpty(zxCmmt))
                                    {
                                        colorCodeVal = zxCmmt;
                                    }
                                }
                            }
                        }
                    }

                    if (!isChsValid)
                    {
                        statusVal = "X";
                        msgVal = "Wrong CHS";
                    }
                }

                // [단계 4] qmir_det 대조 및 날짜/만료일 계산 처리 🌟
                string batchNo = inputItem.BatchNumber != null ? inputItem.BatchNumber.Trim() : "";

                if (statusVal == "O")
                {
                    bool isBatchValid = false;
                    bool isArchivedBatch = false;
                    string dbMfDate = "";
                    string rawQmirItem = "";

                    {
                        var conn = validationConn;
                        // qmir_batch 번호로 데이터가 존재하는지 대조 및 필요한 컬럼 추출
                        string qmirQuery = "SELECT qmir_mf_date, qmir_part FROM qmir_det WHERE qmir_batch = @BatchNo LIMIT 1;";

                        using (var qmirCmd = new SqliteCommand(qmirQuery, conn))
                        {
                            qmirCmd.Parameters.AddWithValue("@BatchNo", batchNo);
                            using (var qmirReader = qmirCmd.ExecuteReader())
                            {
                                if (qmirReader.Read())
                                {
                                    isBatchValid = true;
                                    dbMfDate = qmirReader["qmir_mf_date"] != DBNull.Value ? qmirReader["qmir_mf_date"].ToString()?.Trim() ?? "" : "";
                                    rawQmirItem = qmirReader["qmir_part"] != DBNull.Value ? qmirReader["qmir_part"].ToString()?.Trim() ?? "" : "";
                                }
                            }
                        }

                        // qmir_det에 없으면 Archive(qmirh_hist)에서 읽기 전용 참조
                        if (!isBatchValid && ArchiveTableExists(conn))
                        {
                            string archQuery = "SELECT qmirh_mf_date, qmirh_part FROM qmirh_hist WHERE qmirh_batch = @BatchNo LIMIT 1;";
                            using (var archCmd = new SqliteCommand(archQuery, conn))
                            {
                                archCmd.Parameters.AddWithValue("@BatchNo", batchNo);
                                using (var archReader = archCmd.ExecuteReader())
                                {
                                    if (archReader.Read())
                                    {
                                        isBatchValid = true;
                                        isArchivedBatch = true;
                                        dbMfDate = archReader["qmirh_mf_date"] != DBNull.Value ? archReader["qmirh_mf_date"].ToString()?.Trim() ?? "" : "";
                                        rawQmirItem = archReader["qmirh_part"] != DBNull.Value ? archReader["qmirh_part"].ToString()?.Trim() ?? "" : "";
                                    }
                                }
                            }
                        }
                    }

                    if (isBatchValid)
                    {
                        // 화면 입력 제조일자가 누락되었거나 대시(-)면 DB 제조일자로 자동 바인딩
                        if (string.IsNullOrEmpty(mfDateVal) || mfDateVal == "-")
                        {
                            mfDateVal = dbMfDate;
                        }

                        if (string.IsNullOrEmpty(mfDateVal) || mfDateVal == "-")
                        {
                            statusVal = "X";
                            msgVal = "Wrong Date";
                        }
                        else
                        {
                            // 날짜 포맷 유연하게 파싱 처리 (2026-07-06, 2026/07/06, 26-07-06, 20260706 등 대응)
                            string cleanDateStr = mfDateVal.Replace("/", "-").Replace(".", "-").Trim();
                            string[] formats = { "yyyy-MM-dd", "yy-MM-dd", "yyyyMMdd", "yyyy-MM-dd HH:mm:ss" };

                            // 날짜 문자열 공백 기준 첫 번째 파트만 추출 (시분초 잘라내기 방어)
                            if (cleanDateStr.Contains(" "))
                            {
                                cleanDateStr = cleanDateStr.Split(' ')[0];
                            }

                            if (DateTime.TryParseExact(cleanDateStr, formats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out DateTime dtMf))
                            {
                                // 보존기한(Shelf)을 날짜 수치로 더해서 유효기간(EXP. Date) 역산 처리
                                if (int.TryParse(shelfVal, out int shelfDays) && shelfDays > 0)
                                {
                                    DateTime dtExp = dtMf.AddDays(shelfDays - 1); // 파index 가동 규칙 반영
                                    expDateVal = dtExp.ToString("yyyy-MM-dd");
                                    mfDateVal = dtMf.ToString("yyyy-MM-dd"); // 화면 출력도 깔끔하게 통일
                                }
                            }
                            else
                            {
                                statusVal = "X";
                                msgVal = "Wrong Date";
                            }
                        }

                        // [단계 4-2] 파이썬 엔진 품질 연동 스펙 검증 (Wrong FINI 시리즈 완벽 보정)
                        if (statusVal == "O")
                        {
                            string cleanQmirItem = NormalizeItemCode(rawQmirItem);

                            bool isQmirPtValid = false;
                            string mfgPartVal = "";

                            if (!string.IsNullOrEmpty(cleanQmirItem))
                            {
                                {
                                    var conn = validationConn;
                                    using (var finiCmd = ItemLookup(conn, cleanQmirItem))
                                    {
                                        using (var finiReader = finiCmd.ExecuteReader())
                                        {
                                            if (finiReader.Read())
                                            {
                                                isQmirPtValid = true;
                                                mfgPartVal = finiReader["pt2_mfg_part"] != DBNull.Value ? finiReader["pt2_mfg_part"].ToString()?.Trim() ?? "" : "";
                                            }
                                        }
                                    }
                                }
                            }

                            // 대소문자 무시 비교를 위해 ToUpper 처리
                            string currentCombinedDesc = $"{desc1Val} {desc2Val}".Trim().ToUpper();
                            string upperMfgPart = mfgPartVal.ToUpper();
                            string upperChsCode = chsCode.ToUpper();

                            // 💡 와니 말대로 statusVal은 "O"로 유지하면서 msgVal만 덮어쓰기 가동!
                            if (!isQmirPtValid)
                            {
                                msgVal = "Wrong FINI1";
                            }
                            else if (string.IsNullOrEmpty(mfgPartVal))
                            {
                                msgVal = "Wrong FINI3";
                            }
                            // 크로마스칸 코드가 비어있거나 대시(-)이고, 완제품 파트 6자리가 품명에 포함되지 않는 경우
                            else if ((string.IsNullOrEmpty(upperChsCode) || upperChsCode == "-") &&
                                     (upperMfgPart.Length < 6 || !currentCombinedDesc.Contains(upperMfgPart.Substring(0, 6))))
                            {
                                msgVal = "Wrong FINI2";
                            }
                            else if (isArchivedBatch)
                            {
                                msgVal = "Archived Batch";
                            }
                        }
                    }
                    else
                    {
                        statusVal = "X";
                        msgVal = "Wrong Batch";
                    }
                }

                // [단계 5] 내용량(LTQTY) 계산 및 conv1 수치 검증
                string ltqtyVal = "0.00";
                if (statusVal == "O" || msgVal.StartsWith("Wrong FINI"))
                {
                    if (double.TryParse(conv1Val, out double floatConv) && floatConv > 0)
                    {
                        ltqtyVal = floatConv.ToString("F2");
                    }
                }

                // 최종 가공된 품명 1과 2 결합
                string finalDesc = $"{desc1Val} {desc2Val}".Trim();

                // 2층 프리뷰 그리드 모델에 바인딩 데이터 생성
                PreviewItem item = new PreviewItem
                {
                    Valid = statusVal,
                    ErrorMsg = msgVal,
                    BaseItemCode = cleanItemCode,
                    Desc = finalDesc,
                    BatchNumber = inputItem.BatchNumber ?? "",
                    ChsCode = inputItem.ChsCode ?? "",
                    ColorCode = string.IsNullOrEmpty(colorCodeVal) ? "" : colorCodeVal,
                    Qty = inputItem.Qty ?? "",
                    LtQty = ltqtyVal,
                    MfDate = string.IsNullOrEmpty(mfDateVal) ? "" : mfDateVal,
                    Shelf = shelfVal,
                    ExpDate = expDateVal,
                    PjtNo = inputItem.PjtNo
                };

                previewList.Add(item);
            }

            }

            // 하단 2층 프리뷰 그리드에 소스 적용하여 화면 갱신
            TblPreview.ItemsSource = previewList;
        }

        /// <summary>
        /// 2층 그리드에서 행을 선택하면 실행되는 감지기 (FullRow 매칭 버전)
        /// </summary>
        // 1층 선택은 2층에 영향을 주지 않는다. 2층 -> 1층 연동만 유지한다.
        private bool _inputRowHeaderSelected;

        private void DgInput_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            var source = e.OriginalSource as DependencyObject;
            while (source != null && source != DgInput)
            {
                if (source is DataGridRowHeader)
                {
                    _inputRowHeaderSelected = true;
                    return;
                }
                if (source is DataGridCell)
                {
                    _inputRowHeaderSelected = false;
                    return;
                }
                source = System.Windows.Media.VisualTreeHelper.GetParent(source);
            }
            _inputRowHeaderSelected = false;
        }

        private void TblPreview_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 행 단위 선택 모드에서 현재 선택된 아이템을 안전하게 캐스팅
            if (TblPreview.SelectedItem is PreviewItem selectedItem)
            {
                // 검증 결과와 입력 목록은 New 처리 시 동일한 순서로 생성된다.
                // Batch No가 중복될 수 있으므로 값 검색이 아닌 행 인덱스로 연결한다.
                int previewRowIndex = TblPreview.SelectedIndex;
                if (previewRowIndex >= 0 && previewRowIndex < _inputList.Count)
                {
                    // CellOrRowHeader 모드를 변경하지 않고 해당 입력 행을 선택/표시한다.
                    if (!_syncingGridSelection)
                    {
                        try
                        {
                            _syncingGridSelection = true;
                            _inputRowHeaderSelected = false;
                            DgInput.SelectedIndex = previewRowIndex;
                            DgInput.ScrollIntoView(_inputList[previewRowIndex]);
                        }
                        finally { _syncingGridSelection = false; }
                    }
                }

                string batchNo = selectedItem.BatchNumber != null
                    ? selectedItem.BatchNumber.Replace("\r", "").Replace("\n", "").Trim()
                    : "";

                if (string.IsNullOrEmpty(batchNo) || batchNo == "-")
                {
                    TblDetail.ItemsSource = null;
                    return;
                }

                List<DetailItem> detailList = new List<DetailItem>();
                var perf = System.Diagnostics.Stopwatch.StartNew();
                long openedMs = 0, queriedMs = 0, boundMs = 0;

                try
                {
                    using (var conn = DatabaseManager.OpenConnection("coa"))
                    {
                        openedMs = perf.ElapsedMilliseconds;

                        void LoadDetailsFrom(string queryText)
                        {
                            using (var cmd = new SqliteCommand(queryText, conn))
                            {
                                cmd.Parameters.AddWithValue("@BatchNo", batchNo);
                                using (var reader = cmd.ExecuteReader())
                                {
                                    while (reader.Read())
                                    {
                                        string FormatTo5(object val)
                                        {
                                            if (val == DBNull.Value || val == null) return "";
                                            string raw = (val.ToString() ?? "").Replace("?", "").Trim();
                                            if (double.TryParse(raw, out double d)) return d.ToString("F5");
                                            return raw;
                                        }

                                        DetailItem detail = new DetailItem
                                        {
                                            No = reader["qmir_no"] != DBNull.Value ? reader["qmir_no"].ToString()?.Trim() ?? "" : "",
                                            Characteristic = reader["qmir_charac"] != DBNull.Value ? reader["qmir_charac"].ToString()?.Trim() ?? "" : "",
                                            FirstValue = FormatTo5(reader["qmir_first_value"]),
                                            LastValue = FormatTo5(reader["qmir_last_value"]),
                                            Uom = reader["qmir_uom"] != DBNull.Value ? reader["qmir_uom"].ToString()?.Trim() ?? "" : "",
                                            LowerLimit = FormatTo5(reader["qmir_ltol"]),
                                            UpperLimit = FormatTo5(reader["qmir_utol"]),
                                            MfDateDetail = reader["qmir_mf_date"] != DBNull.Value ? reader["qmir_mf_date"].ToString()?.Trim() ?? "" : "",
                                            ItemCode = reader["qmir_part"] != DBNull.Value ? reader["qmir_part"].ToString()?.Trim() ?? "" : ""
                                        };

                                        detailList.Add(detail);
                                    }
                                }
                            }
                        }

                        LoadDetailsFrom(@"
                            SELECT qmir_no, qmir_charac, qmir_first_value, qmir_last_value, 
                                   qmir_uom, qmir_ltol, qmir_utol, qmir_mf_date, qmir_part 
                            FROM qmir_det 
                            WHERE qmir_batch = @BatchNo;");

                        if (detailList.Count == 0 && ArchiveTableExists(conn))
                        {
                            LoadDetailsFrom(@"
                                SELECT qmirh_no AS qmir_no, qmirh_charac AS qmir_charac, qmirh_first_value AS qmir_first_value, qmirh_last_value AS qmir_last_value,
                                       qmirh_uom AS qmir_uom, qmirh_ltol AS qmir_ltol, qmirh_utol AS qmir_utol, qmirh_mf_date AS qmir_mf_date, qmirh_part AS qmir_part
                                FROM qmirh_hist
                                WHERE qmirh_batch = @BatchNo;");
                        }
                    }

                    queriedMs = perf.ElapsedMilliseconds;
                    TblDetail.ItemsSource = detailList;
                    boundMs = perf.ElapsedMilliseconds;
                    System.Diagnostics.Debug.WriteLine($"[CoA 품질조회] Batch={batchNo}, DB연결={openedMs}ms, SQL/읽기={queriedMs-openedMs}ms, 바인딩={boundMs-queriedMs}ms, 총={boundMs}ms, 행수={detailList.Count}");
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"3층 상세 조회 에러 ({perf.ElapsedMilliseconds}ms): {ex}");
                }
            }
        }

        internal static string NormalizeItemCode(string? input)
        {
            string code = input?.Trim() ?? "";
            return code.Length != 0 && code.All(char.IsAsciiDigit)
                ? code.TrimStart('0').PadLeft(1, '0') : code;
        }

        private static SqliteCommand ItemLookup(SqliteConnection connection, string code)
        {
            // 숫자만 기존 18자리 표기도 허용한다. 두 표기가 공존하면 표준 코드를 우선한다.
            const string select = "SELECT pt2_desc1, pt2_desc2, pt2_shelf, pt2_conv1, pt2_color_code, pt2_mfg_part FROM pt2_mstr ";
            var cmd = connection.CreateCommand();
            cmd.Parameters.AddWithValue("@code", code);
            if (code.Length != 0 && code.All(char.IsAsciiDigit))
            {
                cmd.CommandText = select + "WHERE LTRIM(pt2_part, '0') = @digits AND pt2_part <> '' " +
                    "ORDER BY pt2_part = @code DESC LIMIT 1";
                cmd.Parameters.AddWithValue("@digits", code == "0" ? "" : code);
            }
            else
            {
                cmd.CommandText = select + "WHERE pt2_part = @code LIMIT 1";
            }
            return cmd;
        }

        private static bool _pt2LtrimIndexChecked;

        private static void EnsurePt2PartLtrimIndex(SqliteConnection conn)
        {
            if (_pt2LtrimIndexChecked) return;
            try
            {
                using var checkCmd = new SqliteCommand("SELECT 1 FROM reference.sqlite_master WHERE type='index' AND name='idx_pt2_part_ltrim' LIMIT 1;", conn);
                if (checkCmd.ExecuteScalar() == null)
                {
                    using var createCmd = new SqliteCommand("CREATE INDEX IF NOT EXISTS reference.idx_pt2_part_ltrim ON pt2_mstr(LTRIM(pt2_part, '0'));", conn);
                    createCmd.ExecuteNonQuery();
                }
                _pt2LtrimIndexChecked = true;
            }
            catch
            {
                // 인덱스 생성 중 잠금 등이 발생해도 조회 자체는 계속 진행
            }
        }

        private static bool ArchiveTableExists(SqliteConnection conn)
        {
            using var cmd = new SqliteCommand("SELECT 1 FROM quality.sqlite_master WHERE type='table' AND name='qmirh_hist' LIMIT 1;", conn);
            return cmd.ExecuteScalar() != null;
        }




        // 🎯 Register 버튼 클릭 이벤트 핸들러 (1단계 유효성 검사 파트)
        private void BtnRegister_Click(object sender, RoutedEventArgs e)
        {
            // ===================================================================
            // [1단계] 화면 입력 데이터 유효성 최종 검사
            // ===================================================================

            // ① 상단 고객사명 입력 칸(TxtCust)이 비어있는지 검사
            string custName = TxtCust.Text.Trim();
            if (string.IsNullOrEmpty(custName))
            {
                MessageBox.Show("고객사명(Cust Name)은 필수 입력 항목입니다.", "경고", MessageBoxButton.OK, MessageBoxImage.Warning);
                TxtCust.Focus();
                return; // 프로세스 즉시 중단 (방어벽 작동)
            }

            // ② 2층 프리뷰 그리드(TblPreview)에 조회된 행이 존재하는지 검사
            int rowCount = TblPreview.Items.Count;
            if (rowCount == 0)
            {
                MessageBox.Show("출력할 데이터가 없습니다. 먼저 New 조회를 수행하세요.", "경고", MessageBoxButton.OK, MessageBoxImage.Warning);
                return; // 프로세스 즉시 중단 (방어벽 작동)
            }

            // ③ 그리드 내부에 정상 데이터(Valid 상태가 'O')인 행이 단 하나라도 존재하는지 확인
            bool hasValidRow = false;

            for (int idx = 0; idx < rowCount; idx++)
            {
                var rowData = TblPreview.Items[idx];

                if (rowData != null)
                {
                    string statusVal = "";

                    // 와니의 순정 PreviewItem 클래스 모델 바인딩 구조에 맞춰 Valid 속성 추출
                    if (rowData is PreviewItem previewItem)
                    {
                        statusVal = previewItem.Valid?.Trim() ?? "";
                    }

                    // 정상 발행 가능한 라인이 하나라도 있다면 패스!
                    if (statusVal == "O")
                    {
                        hasValidRow = true;
                        break; // 하나라도 찾으면 루프 조기 탈출
                    }
                }
            }

            // 정상 데이터('O')가 하나도 없으면 발행을 원천 차단
            if (!hasValidRow)
            {
                MessageBox.Show("발행 가능한 정상 데이터(Status: O)가 존재하지 않습니다.\n에러 내역을 확인해 주세요.", "경고", MessageBoxButton.OK, MessageBoxImage.Warning);
                return; // 프로세스 즉시 중단 (방어벽 작동)
            }

            string coaMasterNo = TxtCoaNo.Text.Trim();
            if (string.IsNullOrEmpty(coaMasterNo))
            {
                MessageBox.Show("CoA 번호가 생성되지 않았습니다. 먼저 New 버튼을 눌러주세요.", "경고", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            // ❌ (알림창은 5단계 최종 완료 구역으로 이동하므로 여기서는 삭제!)


            // ===================================================================
            // [3단계] 성적서 순정 엑셀 템플릿 로드 및 시트 복사
            // ===================================================================
            string templateFile = "New_CoA_Form_Eng.xltm";
            if (RdoKo.IsChecked == true) templateFile = "New_CoA_Form_Kor.xltm";
            else if (RdoRu.IsChecked == true) templateFile = "New_CoA_form_Rus.xltm";
            else if (RdoJa.IsChecked == true) templateFile = "New_CoA_form_Jpn.xltm";

            string templatePath;
            try
            {
                var template = QcsExportPaths.Template("COA", templateFile);
                templatePath = template.Path;
                if (template.IsLocal)
                    MessageBox.Show($"CoA template (local): {templatePath}", "QCS", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                QhsErrorDialog.Show(ex.Message, "CoA template", screen: "CoA 발행");
                return;
            }

            string docsDir;
            try
            {
                docsDir = QcsExportPaths.ResolveOutputDirectory("COA_DOCS", "CoA_Docs");
            }
            catch (Exception ex)
            {
                QhsErrorDialog.Show(ex.Message, "CoA 저장 경로", screen: "CoA 발행");
                return;
            }

            if (!System.IO.Directory.Exists(docsDir))
            {
                System.IO.Directory.CreateDirectory(docsDir);
            }

            string saveFilename = $"{coaMasterNo}.xlsx";
            string savePath = System.IO.Path.Combine(docsDir, saveFilename).Replace("/", "\\");

            Excel.Application? excelApp = null;
            Excel.Workbook? wb = null;
            string? tempTemplatePath = null;

            try
            {
                string openTemplatePath = templatePath;
                if (templatePath.StartsWith(@"\\", StringComparison.Ordinal))
                {
                    tempTemplatePath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"QCS_CoA_{Guid.NewGuid():N}{System.IO.Path.GetExtension(templatePath)}");
                    System.IO.File.Copy(templatePath, tempTemplatePath, true);
                    openTemplatePath = tempTemplatePath;
                }

                excelApp = new Excel.Application();
                excelApp.Visible = false;
                excelApp.DisplayAlerts = false;
                excelApp.ScreenUpdating = false;

                wb = excelApp.Workbooks.Open(openTemplatePath);
                Excel.Worksheet baseWs = (Excel.Worksheet)wb.Sheets[1];

                using var loopConn = DatabaseManager.OpenConnection("coa");
                var coaMethodMap = new Dictionary<string, (string Desc1, string Desc2)>(StringComparer.OrdinalIgnoreCase);
                using (var preCmd = new Microsoft.Data.Sqlite.SqliteCommand("SELECT UPPER(TRIM(zx_code_cmmt)), zx_code_desc1, zx_code_desc2 FROM zx_code_mstr WHERE zx_code_fldname = 'CoA_Method'", loopConn))
                using (var preReader = preCmd.ExecuteReader())
                {
                    while (preReader.Read())
                    {
                        string k = preReader.IsDBNull(0) ? "" : preReader.GetString(0);
                        if (!string.IsNullOrEmpty(k) && !coaMethodMap.ContainsKey(k))
                            coaMethodMap[k] = (preReader.IsDBNull(1) ? "" : preReader.GetString(1), preReader.IsDBNull(2) ? "" : preReader.GetString(2));
                    }
                }
                int validLineIdx = 0;

                for (int idx = 0; idx < rowCount; idx++)
                {
                    var rowData = TblPreview.Items[idx];
                    string statusVal = "";

                    if (rowData is PreviewItem previewItem)
                    {
                        statusVal = previewItem.Valid?.Trim() ?? "";
                    }

                    if (statusVal != "O") continue;

                    validLineIdx++;
                    string sheetCoaId = $"{coaMasterNo}-{validLineIdx:D3}";

                    Excel.Worksheet ws;
                    if (validLineIdx == 1)
                    {
                        ws = baseWs;
                        ws.Name = sheetCoaId;
                    }
                    else
                    {
                        baseWs.Copy(wb.Sheets[validLineIdx]);
                        ws = (Excel.Worksheet)wb.Sheets[validLineIdx];
                        ws.Name = sheetCoaId;
                    }

                    // ===================================================================
                    // [4단계] 엑셀 템플릿 데이터 칼매핑 및 파일 저장
                    // ===================================================================
                    string issuedItemCode = "";
                    string combinedDesc = "";
                    string batchStr = "";
                    string colorRaw = "";
                    string qtyStr = "0";
                    string ltqtyStr = "0";
                    string mfDateRaw = "";
                    string expDateRaw = "";
                    string pjtNoRaw = "";

                    if (rowData is PreviewItem pi)
                    {
                        issuedItemCode = pi.BaseItemCode ?? "";
                        combinedDesc = pi.Desc ?? "";
                        batchStr = pi.BatchNumber ?? "";
                        colorRaw = pi.ColorCode ?? "";
                        qtyStr = pi.Qty ?? "0";
                        ltqtyStr = pi.LtQty ?? "0";
                        mfDateRaw = pi.MfDate ?? "";
                        expDateRaw = pi.ExpDate ?? "";
                        pjtNoRaw = pi.PjtNo ?? "";
                    }

                    // 날짜 포맷팅 로컬 헬퍼 (DD.MM.YYYY 스타일 변환)
                    string FormatToDotStyle(string dateText)
                    {
                        string clean = dateText.Replace("/", "-").Replace(".", "-").Trim();
                        string[] tokens = clean.Split('-');
                        if (tokens.Length == 3)
                        {
                            string year = tokens[0];
                            if (year.Length == 2) year = "20" + year;
                            return $"{tokens[2]}.{tokens[1]}.{year}";
                        }
                        return dateText;
                    }

                    string formattedMfDate = FormatToDotStyle(mfDateRaw);
                    string formattedExpDate = FormatToDotStyle(expDateRaw);

                    // 내용량 통합 수식 연산 문자열 세팅
                    string cleanLtQty = ltqtyStr.Replace("LT", "").Trim();
                    string volumeCombined = $"{cleanLtQty}LT X {qtyStr}EA";
                    try
                    {
                        double totalVol = Convert.ToDouble(cleanLtQty.Replace(",", "")) * Convert.ToDouble(qtyStr.Replace(",", ""));
                        volumeCombined = $"{cleanLtQty}LT X {qtyStr}EA = {totalVol:F2}LT";
                    }
                    catch { }

                    // ① 상단 마스터 고정 셀 주소 데이터 매핑 주입 (NetOffice 소괄호 문법 반영)
                    ((Excel.Range)ws.Cells[1, 3]).Value = sheetCoaId; // C1
                    ((Excel.Range)ws.Range("M9")).Value = custName;

                    if (!string.IsNullOrEmpty(TxtPjt.Text.Trim()))
                    {
                        ((Excel.Range)ws.Range("B12")).Value = "Project Name  :";
                        ((Excel.Range)ws.Range("D12")).Value = TxtPjt.Text.Trim();
                    }
                    else
                    {
                        ((Excel.Range)ws.Range("B12")).Value = "";
                        ((Excel.Range)ws.Range("D12")).Value = "";
                    }

                    if (!string.IsNullOrEmpty(pjtNoRaw))
                    {
                        ((Excel.Range)ws.Range("B13")).Value = "Project No       :";
                        ((Excel.Range)ws.Range("D13")).Value = pjtNoRaw;
                    }
                    else
                    {
                        ((Excel.Range)ws.Range("B13")).Value = "";
                        ((Excel.Range)ws.Range("D13")).Value = "";
                    }

                    var itemCell = (Excel.Range)ws.Range("D5");
                    itemCell.NumberFormat = "@";
                    itemCell.Value = issuedItemCode;
                    ((Excel.Range)ws.Range("D6")).Value = combinedDesc;
                    ((Excel.Range)ws.Range("D8")).Value = batchStr;
                    ((Excel.Range)ws.Range("D9")).Value = formattedMfDate;
                    ((Excel.Range)ws.Range("D10")).Value = formattedExpDate;
                    ((Excel.Range)ws.Range("D11")).Value = volumeCombined;
                    ((Excel.Range)ws.Range("M8")).Value = colorRaw;

                    // ② 하단 품질 상세 스펙 주입 구역 (21행 기본 잔상 제거 및 SQLite 주입)
                    // 🎯 Range 추출 후 ClearContents() 메서드를 소괄호 체인으로 직접 가동
                    ((Excel.Range)ws.Range("A21:O32")).ClearContents();

                    int startRow = 21;
                    int excelRowOffset = 0;

                    {
                        string detailQuery = "SELECT qmir_charac, qmir_first_value, qmir_uom, qmir_ltol, qmir_utol FROM qmir_det WHERE qmir_batch = @BatchNo;";
                        bool useArchive = false;
                        using (var cntCmd = new Microsoft.Data.Sqlite.SqliteCommand("SELECT COUNT(*) FROM qmir_det WHERE qmir_batch = @BatchNo;", loopConn))
                        {
                            cntCmd.Parameters.AddWithValue("@BatchNo", batchStr);
                            if (Convert.ToInt64(cntCmd.ExecuteScalar()) == 0 && ArchiveTableExists(loopConn))
                                useArchive = true;
                        }
                        if (useArchive)
                            detailQuery = "SELECT qmirh_charac AS qmir_charac, qmirh_first_value AS qmir_first_value, qmirh_uom AS qmir_uom, qmirh_ltol AS qmir_ltol, qmirh_utol AS qmir_utol FROM qmirh_hist WHERE qmirh_batch = @BatchNo;";

                        using (var detCmd = new Microsoft.Data.Sqlite.SqliteCommand(detailQuery, loopConn))
                        {
                            detCmd.Parameters.AddWithValue("@BatchNo", batchStr);
                            using (var reader = detCmd.ExecuteReader())
                            {
                                // 🎯 [교정] ? 문자가 들어오면 엑셀에 블랭크("")로 치환하는 로컬 헬퍼 함수
                                string FilterQuestionMark(string? text)
                                {
                                    if (string.IsNullOrEmpty(text)) return "";
                                    string clean = text.Trim();
                                    return clean == "?" ? "" : clean;
                                }

                                while (reader.Read())
                                {
                                    int currentExcelRow = startRow + excelRowOffset;

                                    string charTxt = reader["qmir_charac"]?.ToString() ?? "";
                                    // 🎯 아래 3개 변수에 필터 함수 적용!
                                    string firstTxt = FilterQuestionMark(reader["qmir_first_value"]?.ToString());
                                    string uomTxt = reader["qmir_uom"]?.ToString() ?? "";
                                    string lowerTxt = FilterQuestionMark(reader["qmir_ltol"]?.ToString());
                                    string upperTxt = FilterQuestionMark(reader["qmir_utol"]?.ToString());

                                    string methodTxt = "";
                                    string zxUomTxt = "";

                                    if (coaMethodMap.TryGetValue(charTxt.Trim().ToUpper(), out var methodInfo))
                                    {
                                        methodTxt = methodInfo.Desc1;
                                        zxUomTxt = methodInfo.Desc2;
                                    }

                                    string finalUom = !string.IsNullOrEmpty(zxUomTxt) ? zxUomTxt : uomTxt;

                                    // 정석 지정 셀 주소에 데이터 삽입
                                    ((Excel.Range)ws.Range($"A{currentExcelRow}")).Value = "";
                                    ((Excel.Range)ws.Range($"B{currentExcelRow}")).Value = charTxt;
                                    ((Excel.Range)ws.Range($"F{currentExcelRow}")).Value = methodTxt;
                                    ((Excel.Range)ws.Range($"J{currentExcelRow}")).Value = lowerTxt; // 👈 블랭크 처리됨
                                    ((Excel.Range)ws.Range($"K{currentExcelRow}")).Value = "";
                                    ((Excel.Range)ws.Range($"L{currentExcelRow}")).Value = upperTxt; // 👈 블랭크 처리됨
                                    ((Excel.Range)ws.Range($"M{currentExcelRow}")).Value = firstTxt; // 👈 블랭크 처리됨
                                    ((Excel.Range)ws.Range($"O{currentExcelRow}")).Value = finalUom;

                                    excelRowOffset++;
                                }
                            }
                        }
                    }
                }

                // ③ 껍데기 Basic 시트 삭제 및 최종 저장 후 자동 열기
                try
                {
                    excelApp.DisplayAlerts = false;
                    ((Excel.Worksheet)wb.Sheets["Basic"])?.Delete();
                }
                catch { }
                finally { excelApp.DisplayAlerts = true; }

                // 🎯 NetOffice 규칙에 맞춰 파일 포맷 번호(51 = xlsx) 지정 및 임시 경로에 먼저 저장
                // (DB 커밋 성공 후 최종 Output 폴더로 복사해 미등록 파일 잔존을 방지)
                string tempOutputPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"QCS_CoA_{Guid.NewGuid():N}.xlsx");
                bool preserveTempOutput = false;
                wb.SaveAs(tempOutputPath, 51);
                wb.Close(false);
                wb.Dispose();
                wb = null;

                excelApp.Quit();
                excelApp.Dispose();
                excelApp = null;

                try
                {
                    // ===================================================================
                    // [5단계] DB 최종 마스터/디테일 저장 (성공 후 Output 폴더 최종 저장)
                    // ===================================================================
                    using (var conn = DatabaseManager.OpenConnection("coa"))
                    {
                        using (var tx = conn.BeginTransaction())
                        {
                            try
                            {
                                string masterPjtNo = "";
                                if (rowCount > 0)
                                {
                                    if (TblPreview.Items[0] is PreviewItem firstRow)
                                        masterPjtNo = firstRow.PjtNo ?? "";
                                }

                                // ① coa_mstr 마스터 테이블 인서트
                                string syncFlag = DatabaseManager.IsOnline ? "" : "1";
                                string insertMstrQuery = @"
                                        INSERT INTO coa_mstr (
                                            coa_no, coa_customer, coa_proj_name, coa_proj_no, 
                                            coa_reg_date, coa_reg_psn, coa_upd_date, coa_upd_psn, coa_char4
                                        ) VALUES (
                                            @CoaNo, @CoaCustomer, @CoaProjName, @CoaProjNo, 
                                            @RegDate, 'System', @UpdDate, 'System', @SyncFlag
                                        );";

                                using (var mstrCmd = new Microsoft.Data.Sqlite.SqliteCommand(insertMstrQuery, conn, tx))
                                {
                                    mstrCmd.Parameters.AddWithValue("@CoaNo", coaMasterNo);
                                    mstrCmd.Parameters.AddWithValue("@CoaCustomer", custName);
                                    mstrCmd.Parameters.AddWithValue("@CoaProjName", TxtPjt.Text.Trim());
                                    mstrCmd.Parameters.AddWithValue("@CoaProjNo", masterPjtNo);
                                    mstrCmd.Parameters.AddWithValue("@RegDate", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                                    mstrCmd.Parameters.AddWithValue("@UpdDate", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
                                    mstrCmd.Parameters.AddWithValue("@SyncFlag", syncFlag);
                                    mstrCmd.ExecuteNonQuery();
                                }

                                // ② coad_det 디테일 테이블 인서트
                                int detLineSeq = 0;
                                for (int idx = 0; idx < rowCount; idx++)
                                {
                                    var rowData = TblPreview.Items[idx];
                                    if (rowData is not PreviewItem dynamicRow) continue;
                                    string statusVal = dynamicRow.Valid?.Trim() ?? "";

                                    if (statusVal != "O") continue;
                                    detLineSeq++; // 1부터 시작하는 라인 순번 (coad_line)

                                    string issuedItemCode = dynamicRow.BaseItemCode ?? "";
                                    string combinedDesc = dynamicRow.Desc ?? "";
                                    string batchStr = dynamicRow.BatchNumber ?? "";
                                    string colorRaw = dynamicRow.ColorCode ?? "";
                                    string qtyStr = dynamicRow.Qty ?? "0";
                                    string ltqtyStr = dynamicRow.LtQty ?? "0";
                                    string mfDateRaw = dynamicRow.MfDate ?? "";
                                    string expDateRaw = dynamicRow.ExpDate ?? "";

                                    string insertDetQuery = @"
                                            INSERT INTO coad_det (
                                                coad_no, coad_line, coad_part, coad_desc1, 
                                                coad_batch, coad_color_code, coad_qty, coad_ltqty, 
                                                coad_mf_date, coad_exp_date, coad_char4
                                            ) VALUES (
                                                @CoadNo, @CoadLine, @CoadPart, @CoadDesc1, 
                                                @CoadBatch, @CoadColorCode, @CoadQty, @CoadLtQty, 
                                                @CoadMfDate, @CoadExpDate, @SyncFlag
                                            );";

                                    using (var detCmd = new Microsoft.Data.Sqlite.SqliteCommand(insertDetQuery, conn, tx))
                                    {
                                        detCmd.Parameters.AddWithValue("@CoadNo", coaMasterNo); // 마스터키와 매싱
                                        detCmd.Parameters.AddWithValue("@CoadLine", detLineSeq);
                                        detCmd.Parameters.AddWithValue("@CoadPart", issuedItemCode);
                                        detCmd.Parameters.AddWithValue("@CoadDesc1", combinedDesc);
                                        detCmd.Parameters.AddWithValue("@CoadBatch", batchStr);
                                        detCmd.Parameters.AddWithValue("@CoadColorCode", colorRaw);
                                        detCmd.Parameters.AddWithValue("@CoadQty", Convert.ToDouble(qtyStr.Replace(",", "")));
                                        detCmd.Parameters.AddWithValue("@CoadLtQty", Convert.ToDouble(ltqtyStr.Replace("LT", "").Replace(",", "").Trim()));
                                        detCmd.Parameters.AddWithValue("@CoadMfDate", mfDateRaw);
                                        detCmd.Parameters.AddWithValue("@CoadExpDate", expDateRaw);
                                        detCmd.Parameters.AddWithValue("@SyncFlag", syncFlag);
                                        detCmd.ExecuteNonQuery();
                                    }
                                }

                                QcsAuditLog.RecordChange(this, tx, "CoA 발행", "COA_ISSUE", coaMasterNo, 1,
                                    new { customer = custName, project = masterPjtNo });
                                tx.Commit(); // 최종 승인
                            }
                            catch (Exception dbEx)
                            {
                                tx.Rollback();
                                throw new Exception($"DB 저장 중 오류가 발생하여 롤백되었습니다:\n{DatabaseManager.FormatDbError(dbEx)}", dbEx);
                            }
                        }
                    }

                    // DB 저장 완료 후 최종 Output 폴더에 파일 복사 및 최대화 상태로 열기
                    try
                    {
                        System.IO.File.Copy(tempOutputPath, savePath, true);
                    }
                    catch (Exception copyError) when (copyError is System.IO.IOException or UnauthorizedAccessException)
                    {
                        preserveTempOutput = true;
                        string message = $"CoA {coaMasterNo} DB 등록 완료. 지정 폴더에 파일을 저장하지 못했습니다.\n{copyError.Message}\n임시 파일: {tempOutputPath}";
                        try
                        {
                            QhsExcelHelper.OpenFileMaximized(tempOutputPath);
                            message += $"\nExcel에서 [다른 이름으로 저장]으로 {saveFilename} 파일을 저장해 주세요.";
                        }
                        catch (Exception openError)
                        {
                            message += $"\n임시 파일 열기 실패: {openError.Message}\n위 경로의 파일을 직접 열어 저장해 주세요.";
                        }
                        QhsErrorDialog.Show(message, "CoA 발행 파일 저장 안내", screen: "CoA 발행");
                    }
                    if (!preserveTempOutput && System.IO.File.Exists(savePath))
                    {
                        QhsExcelHelper.OpenFileMaximized(savePath);
                    }
                }
                finally
                {
                    if (!preserveTempOutput && System.IO.File.Exists(tempOutputPath))
                    {
                        try { System.IO.File.Delete(tempOutputPath); } catch { }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!DbFailureDialog.TryShow(Window.GetWindow(this), "CoA 발행", ex, "coa"))
                QhsErrorDialog.Show(
                    DatabaseManager.FormatDbError(ex),
                    "CoA 발행 오류", screen: "CoA 발행");

                return;
            }
            finally
            {
                if (wb != null) { try { wb.Close(false); } finally { wb.Dispose(); wb = null; } }
                if (excelApp != null) { try { excelApp.Quit(); } finally { excelApp.Dispose(); excelApp = null; } }
                if (!string.IsNullOrEmpty(tempTemplatePath)) { try { System.IO.File.Delete(tempTemplatePath); } catch { } }
            }

            //// ③ 성적서 정상 발행 알림창 출력
            //MessageBox.Show($"성적서 : {coaMasterNo} 가 정상 발행되었습니다.", "알림", MessageBoxButton.OK, MessageBoxImage.Information);


            // ④ [교정] 화면 UI 싹 비우고 리셋하기
            TxtCust.Text = "";
            TxtPjt.Text = "";
            TxtCoaNo.Text = "";

            // 🎯 와니 아이디어 반영! 1층 입력, 2층 프리뷰, 3층 상세까지 통째로 올킬 청소
            BtnClear_Click(null, null);
        }






        /// <summary>
        /// 🎯 [추가] Clear 버튼 클릭 시 상단 입력 그리드와 하단 프리뷰를 싹 초기화
        /// </summary>
        private void BtnClear_Click(object? sender, RoutedEventArgs? e)
        {
            // 상단 입력 데이터 컬렉션 완전히 비우기
            _inputList.Clear();

            // 하단 결과 그리드들도 깨끗하게 초기화
            TblPreview.ItemsSource = null;
            TblDetail.ItemsSource = null;
            TxtCoaNo.Text = "";
        }

        /// <summary>
        /// 입력 그리드에서 Ctrl+V 키 입력 시 메일 HTML 표 및 일반 TSV 붙여넣기를 완벽 대응하는 이벤트 핸들러
        /// </summary>
        private void DgInput_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Delete && !DgInput.IsReadOnly)
            {
                // 명시적으로 행 헤더를 선택한 경우에만 기본 행 삭제 허용.
                if (_inputRowHeaderSelected && DgInput.SelectedItems.Count > 0)
                    return;

                // 셀 선택 시에는 행을 삭제하지 않고 선택된 셀 값만 비운다.
                e.Handled = true;
                var cells = new List<DataGridCellInfo>(DgInput.SelectedCells);
                if (cells.Count == 0 && DgInput.CurrentCell.Item != null && DgInput.CurrentCell.Column != null)
                    cells.Add(DgInput.CurrentCell);

                foreach (var cell in cells)
                {
                    if (cell.Item is not PreviewItem item || cell.Column == null) continue;
                    switch (cell.Column.DisplayIndex)
                    {
                        case 0: item.BaseItemCode = ""; break;
                        case 1: item.BatchNumber = ""; break;
                        case 2: item.Qty = ""; break;
                        case 3: item.ChsCode = ""; break;
                        case 4: item.MfDate = ""; break;
                        case 5: item.ColorCode = ""; break;
                        case 6: item.PjtNo = ""; break;
                    }
                }
                // 현재 셀 및 행 편집 트랜잭션 종료
                DgInput.CommitEdit(DataGridEditingUnit.Cell, true);
                DgInput.CommitEdit(DataGridEditingUnit.Row, true);

                // 데이터 갱신
                DgInput.Items.Refresh();
                return;
            }

            if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
            {
                e.Handled = true; // WPF 기본 붙여넣기 동작 차단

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

                // 편집 진행 중인 셀/행 커밋
                DgInput.CommitEdit(DataGridEditingUnit.Cell, true);
                DgInput.CommitEdit(DataGridEditingUnit.Row, true);

                // 3. 선택한 행(Row) 시작 위치 계산
                int startRowIndex = DgInput.SelectedIndex;
                if (startRowIndex < 0 && DgInput.CurrentCell.IsValid && DgInput.CurrentCell.Item != null)
                {
                    startRowIndex = DgInput.Items.IndexOf(DgInput.CurrentCell.Item);
                }
                if (startRowIndex < 0) startRowIndex = _inputList.Count;

                // 4. 선택한 열(Column) 시작 위치 추적
                int startColumnIndex = 0;
                if (DgInput.CurrentCell.IsValid && DgInput.CurrentCell.Column != null)
                {
                    startColumnIndex = DgInput.CurrentCell.Column.DisplayIndex;
                }

                // 5. 셀 위치부터 데이터 매핑
                for (int i = 0; i < parsedTable.Count; i++)
                {
                    List<string> rowCells = parsedTable[i];
                    int targetRowIndex = startRowIndex + i;

                    PreviewItem? targetItem = null;

                    if (targetRowIndex < _inputList.Count)
                    {
                        targetItem = _inputList[targetRowIndex];
                    }
                    else
                    {
                        targetItem = new PreviewItem();
                        _inputList.Add(targetItem);
                    }

                    for (int j = 0; j < rowCells.Count; j++)
                    {
                        int targetColumnIndex = startColumnIndex + j;
                        string rawVal = rowCells[j].Trim();
                        // 🎯 "-" 값이나 빈 텍스트가 들어오면 깔끔하게 공백("")으로 처리
                        string cleanVal = (rawVal == "-" || string.IsNullOrEmpty(rawVal)) ? "" : rawVal;

                        switch (targetColumnIndex)
                        {
                            case 0: targetItem.BaseItemCode = cleanVal; break; // 품목코드
                            case 1: targetItem.BatchNumber = cleanVal; break;  // 배치번호
                            case 2: targetItem.Qty = cleanVal; break;          // 수량 (QTY)
                            case 3: targetItem.ChsCode = cleanVal; break;      // CHS 코드
                            case 4: targetItem.MfDate = cleanVal; break;       // 제조일자
                            case 5: targetItem.ColorCode = cleanVal; break;    // 컬러코드
                            case 6: targetItem.PjtNo = cleanVal; break;        // PJT 번호
                        }
                    }
                }

                // 뷰 강제 리프레시 (UI 갱신)
                var selectedIndex = DgInput.SelectedIndex;
                DgInput.ItemsSource = null;
                DgInput.ItemsSource = _inputList;
                DgInput.SelectedIndex = selectedIndex;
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

    /// <summary>
    /// 1층 프리뷰 그리드(TblPreview)의 각 열과 1:1로 매칭되는 데이터 모델 클래스 (바깥으로 분리)
    /// </summary>
    public class PreviewItem
    {
        public string Valid { get; set; } = "OK";
        public string ErrorMsg { get; set; } = "";
        public string BaseItemCode { get; set; } = "";
        public string Desc { get; set; } = "";
        public string BatchNumber { get; set; } = "";
        public string ChsCode { get; set; } = "";
        public string ColorCode { get; set; } = "";
        public string Qty { get; set; } = "0";
        public string LtQty { get; set; } = "";
        public string MfDate { get; set; } = "";
        public string Shelf { get; set; } = "";
        public string ExpDate { get; set; } = "";
        public string PjtNo { get; set; } = "";
    }

    /// <summary>
    /// 3층 품질특성 상세 내역 그리드 데이터 모델 클래스
    /// </summary>
    public class DetailItem
    {
        public string No { get; set; } = "";
        public string Characteristic { get; set; } = "";
        public string FirstValue { get; set; } = "";
        public string LastValue { get; set; } = "";
        public string Uom { get; set; } = "";
        public string LowerLimit { get; set; } = "";
        public string UpperLimit { get; set; } = "";
        public string MfDateDetail { get; set; } = "";
        public string ItemCode { get; set; } = "";
    }
}