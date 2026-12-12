using System;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Threading;
using System.Windows.Input;
using QCS.Analysis;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using Microsoft.Data.Sqlite;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

// WPF와 Windows Forms 클래스 이름 충돌 방지
using UserControl = System.Windows.Controls.UserControl;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;


namespace QCS
{
    public partial class MsdsRegistrationView : UserControl
    {
        // 기존 AI 교정·학습 자동 적용 임시 중지 (재활성화 시 true)
        private static readonly bool EnableAiLearning = false;
        private readonly string _registrationType;
        private string RegistrationProgramId => _registrationType == "RM" ? QcsAuthorizationService.RmRegistrationProgramId : QcsAuthorizationService.FgRegistrationProgramId;
        private bool CanRegister() => QcsAuthorizationService.CanAccessProgram((Window.GetWindow(this) as MainWindow)?.GetCurrentUser() ?? StartupUserService.FindCurrentUser(), RegistrationProgramId);
        private sealed class PdfItem
        {
            public int Index { get; set; }
            public string FileName { get; set; } = "";
            public string GracoCode => MsdsDbRegistration.GracoCode(FileName);
            public string FileSize
            {
                get
                {
                    if (!File.Exists(FullPath)) return "";
                    long bytes = new FileInfo(FullPath).Length;
                    return bytes >= 1048576 ? $"{bytes / 1048576.0:F1} MB" : $"{bytes / 1024.0:F0} KB";
                }
            }
            public string FullPath { get; set; } = "";
            public string MaterialType { get; set; } = "";
            public string RegistrationKind { get; set; } = "확인중";
            public string Status { get; set; } = "대기";
            public MsdsAnalysisResult? Parsed { get; set; }
            public MsdsUnifiedMemory Unified { get; } = new();
            public DateTime? AnalysisStarted { get; set; }
            public DateTime? AnalysisFinished { get; set; }
            public string AnalysisModel { get; set; } = "";
            public string AnalysisStatus { get; set; } = "대기";
            public string AnalysisDisplay { get; set; } = "대기";
            public bool Dirty { get; set; }
            public List<MsdsLearningEntry> Applied { get; set; } = new();
            public Dictionary<string,MsdsLearningEntry> Pending { get; set; } = new();
            public Dictionary<string,MsdsLearningEntry> SavedLearning { get; set; } = new();
        }

        private sealed class IngredientEdit
        {
            public int Index { get; set; }
            public string Name { get; set; } = "";
            public string CasNumber { get; set; } = "";
            public string ConcentrationRaw { get; set; } = "";
            public string Twa { get; set; } = "";
            public string Stel { get; set; } = "";
            public string OralLd50 { get; set; } = "";
            public string DermalLd50 { get; set; } = "";
            public string InhalationLc50 { get; set; } = "";

            public string Minimum => FormatAmount(MsdsDbRegistration.Amounts(ConcentrationRaw).Item1);
            public string Maximum => FormatAmount(MsdsDbRegistration.Amounts(ConcentrationRaw).Item2);
            public string Calculated => FormatAmount(MsdsDbRegistration.Amounts(ConcentrationRaw).Item3);
            private static string FormatAmount(double? value) => value?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "";
        }

        private PdfItem? _displayedItem;
        private bool _loadingFields;
        private bool _revertingSelection;
        private readonly string[] _editableFieldNames =
        {
            "ProductNameBox", "SupplierNameBox", "GracoCodeBox", "RevisionDateBox",
            "RevisionNumberBox", "PhoneBox", "AddressBox", "UnNumberBox", "HazardCodesBox",
            "AutoIgnitionBox", "VaporPressureBox", "LelBox", "UelBox", "FlashPointBox",
            "CorrosivityBox", "PersonalProtectionBox", "MoelSubmissionBox", "MolecularFormulaBox", "PhysicalStateBox", "HazardousGoodsBox", "ToxicityBox", "ReactivityBox"
        };
        private System.Collections.Generic.Dictionary<string, string> CaptureFields()
        {
            var values = new System.Collections.Generic.Dictionary<string, string>();
            foreach (var name in _editableFieldNames)
                if (FindName(name) is System.Windows.Controls.TextBox box) values[name] = box.Text;
            return values;
        }
        private System.Collections.Generic.List<IngredientEdit> CaptureIngredients() =>
            IngredientsGrid.Items.OfType<IngredientEdit>().Select(v => new IngredientEdit
            { Index = v.Index, Name = v.Name, CasNumber = v.CasNumber,
              ConcentrationRaw = v.ConcentrationRaw, Twa = v.Twa, Stel = v.Stel, OralLd50 = v.OralLd50, DermalLd50 = v.DermalLd50, InhalationLc50 = v.InhalationLc50 }).ToList();
        private void PublishStatus(string message)
        {
            if (System.Windows.Window.GetWindow(this) is MainWindow main)
                main.SetRunStatus(message);
        }

        private void SetStatus(PdfItem item, string value)
        {
            item.Status = value;
            FilesGrid.Items.Refresh();
        }
        // UI 상태만 갱신한다. 실제 저장·추가·삭제 조건과 처리 로직은 기존 메서드에서 검증한다.
        private void UpdateActionButtons()
        {
            if (DbSaveButton == null || AddIngredientButton == null || RemoveIngredientButton == null) return;
            QueueAnalysisReviewRefresh();
            bool typeEditable = false;
            MaterialTypeRaw.IsEnabled = typeEditable;
            MaterialTypeProduct.IsEnabled = typeEditable;
            if (ExportAnalysisButton != null) ExportAnalysisButton.IsEnabled = !_isAnalyzing && _displayedItem?.Parsed != null;
            DbSaveButton.IsEnabled = !_isSavingDb && !_isAnalyzing && FilesGrid != null && FilesGrid.SelectedItems.Cast<PdfItem>().Any(v => v.Unified.Confirmed);
            bool canEditIngredients = !_isAnalyzing && _displayedItem?.Parsed != null;
            AddIngredientButton.IsEnabled = canEditIngredients;
            RemoveIngredientButton.IsEnabled = canEditIngredients && IngredientsGrid?.SelectedItem != null;
        }

        private static readonly string[] CasReferenceTypes = { "인체", "사고", "제한", "중점", "잔류", "배출량" };
        private System.Windows.Controls.TextBox[] ReferenceBoxes => new[]
        { HumanReferenceBox, AccidentReferenceBox, RestrictReferenceBox,
          PriorityReferenceBox, PersistReferenceBox, EmissionReferenceBox };

        private void ClearCasReferences()
        {
            foreach (var box in ReferenceBoxes) box.Clear();
        }

        private void LoadCasReferences()
        {
            ClearCasReferences();
            if (IngredientsGrid.SelectedItem is not IngredientEdit ingredient ||
                string.IsNullOrWhiteSpace(ingredient.CasNumber)) return;
            try
            {
                var found = ReadCasReferences(ingredient.CasNumber);
                for (int i = 0; i < CasReferenceTypes.Length; i++)
                    if (found.TryGetValue(CasReferenceTypes[i], out var entries))
                        ReferenceBoxes[i].Text = string.Join(Environment.NewLine, entries);
            }
            catch (Exception ex)
            {
                PublishStatus("CAS 참조정보 조회 실패: " + ex.Message);
            }
        }

        private static Dictionary<string, List<string>> ReadCasReferences(string casNumber)
        {
            var key = MsdsStoredAnalysisReader.CasKey(casNumber);
            return ReadCasReferences(new[] { key }).GetValueOrDefault(key) ?? new();
        }

        private static Dictionary<string, Dictionary<string, List<string>>> ReadCasReferences(string[] numbers)
        {
            if (numbers.Length == 0) return new();
            using var db = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = DatabaseManager.GetDbPath("reference"), Mode = SqliteOpenMode.ReadOnly, Pooling = false
            }.ToString());
            db.Open();
            return MsdsStoredAnalysisReader.ReadReferences(db, numbers);
        }

        private void IngredientsGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            UpdateActionButtons();
            LoadCasReferences();
        }

        private bool SaveDisplayed()
        {
            if (_displayedItem == null || _isAnalyzing || _isSavingDb || _displayedItem.Parsed == null) return false;
            IngredientsGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Cell, true);
            IngredientsGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true);
            try
            {
                _displayedItem.RegistrationKind = MsdsDbRegistration.GetRegistrationStatus(
                    _displayedItem.MaterialType, MsdsDbRegistration.GracoCode(_displayedItem.FileName),
                    RevisionNumberBox.Text, RevisionDateBox.Text);
                FilesGrid.Items.Refresh();
            }
            catch (Exception ex)
            {
                PublishStatus("등록 구분 확인 실패: " + ex.Message);
                return false;
            }
            foreach (var field in CaptureFields()) _displayedItem.Unified.SaveBasic(field.Key, field.Value);
            _displayedItem.SavedLearning = new(_displayedItem.Pending);
            UpdateUnifiedIngredients(_displayedItem, CaptureIngredients());
            _displayedItem.Unified.Confirmed = true;
            _displayedItem.Dirty = false;
            SetStatus(_displayedItem, "확인완료");
            UpdateActionButtons();
            PublishStatus($"MSDS 검토 결과 저장 완료: {_displayedItem.FileName}");
            return true;
        }
        private void SaveCurrent_Click(object sender, RoutedEventArgs e) => SaveDisplayed();

        private bool _isSavingDb;

        private async void DbSave_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || _isSavingDb) return;
            if (_correctionWindow?.HasChanges == true)
            {
                PublishStatus("항목값 검색 창의 수정값을 먼저 저장하거나 취소해 주세요.");
                _correctionWindow.Activate();
                return;
            }
            if (!CanRegister()) { PublishStatus("MSDS 등록 권한이 없습니다."); return; }
            // 현재 편집 중인 셀까지 반영한다.
            IngredientsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            IngredientsGrid.CommitEdit(DataGridEditingUnit.Row, true);
            if (_displayedItem?.Dirty == true)
            {
                System.Windows.MessageBox.Show("현재 PDF의 수정사항을 먼저 [저장]해 주세요.", "DB 저장", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            var targets = FilesGrid.SelectedItems.Cast<PdfItem>().Where(v => v.Unified.Confirmed).ToList();
            if (targets.Count == 0)
            {
                System.Windows.MessageBox.Show("선택한 PDF 중 DB에 저장할 확인완료 항목이 없습니다.", "DB 저장", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (System.Windows.MessageBox.Show($"확인완료 {targets.Count}건을 DB에 저장하시겠습니까?", "DB 저장 확인",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                PublishStatus("MSDS DB 저장 취소");
                return;
            }
            _isSavingDb = true;
            var mainWindow = Window.GetWindow(this) as MainWindow;
            int success = 0, failed = 0;
            try
            {
                mainWindow?.SetMsdsDbSaving(true);
                DbSaveButton.IsEnabled = false;
                PublishStatus($"MSDS DB 저장 중 (0/{targets.Count}건 처리)");
                foreach (var item in targets)
                {
                    if (!CanRegister() || item.MaterialType != _registrationType) { PublishStatus("MSDS 등록 권한 또는 제품/원료 구분이 일치하지 않습니다."); break; }
                    var values = item.Unified.FinalBasics();
                    var ingredients = item.Unified.Ingredients.Select(v => new MsdsDbRegistration.Ingredient
                    {
                        Name = v.Name, CasNumber = v.CasNumber, ConcentrationRaw = v.Final(0),
                        Twa = v.Final(4), Stel = v.Final(5),
                        OralLd50 = v.Final(6), DermalLd50 = v.Final(7),
                        InhalationLc50 = v.Final(8), SortOrder = v.Order ?? 0,
                        Original = new MsdsDbRegistration.Ingredient { SortOrder = v.Order ?? 0, Name = v.Name, CasNumber = v.CasNumber,
                            ConcentrationRaw = v.OriginalForStorage(0), Twa = v.OriginalForStorage(4), Stel = v.OriginalForStorage(5),
                            OralLd50 = v.OriginalForStorage(6), DermalLd50 = v.OriginalForStorage(7), InhalationLc50 = v.OriginalForStorage(8) }
                    }).ToList();
                    var snapshot = new MsdsDbRegistration.Document
                    {
                        NaturalHistory = item.Unified.NaturalHistory.ToList(), NaturalActor = item.Unified.NaturalActor,
                        FilePath = item.FullPath, MaterialType = item.MaterialType, Values = values, OriginalValues = item.Unified.Basics.ToDictionary(r => r.FieldCode, r => r.ValueAi, StringComparer.Ordinal), Ingredients = ingredients, Learning = item.SavedLearning.Values.ToList(), Applied = item.Applied.ToList()
                    };
                    bool allowLocalPdf = mainWindow?.GetCurrentUser()?.UserLevel == QcsAuthorizationService.LevelAdmin;
                    var actor = (Window.GetWindow(this) as MainWindow)?.GetCurrentUser()
                        ?? throw new InvalidOperationException("감사 로그 작업자를 확인할 수 없습니다.");
                    var result = await Task.Run(() => MsdsDbRegistration.Save(snapshot, allowLocalPdf, actor));
                    if (result.Duplicate)
                    {
                        item.RegistrationKind = "중복";
                        SetStatus(item, "중복");
                        failed++;
                    }
                    else if (result.Success)
                    {
                        if (ReferenceEquals(_displayedItem, item)) _displayedItem = null;
                        _files.Remove(item);
                        success++;
                    }
                    else
                    {
                        SetStatus(item, result.Stage == "PDF" ? "PDF복사실패" : "DB저장실패");
                        failed++;
                        ShowDbSaveMessage($"{item.FileName}\n{result.Message}", "DB 저장 오류", MessageBoxImage.Warning);
                    }
                    PublishStatus($"MSDS DB 저장 중 ({success + failed}/{targets.Count}건 처리)");
                }

                var summary = $"성공 {success}건 / 실패 {failed}건 / 미처리 {targets.Count - success - failed}건";
                PublishStatus($"MSDS DB 저장 결과: {summary}");
                ShowDbSaveMessage(summary, "DB 저장 결과");
            }
            catch (Exception ex)
            {
                PublishStatus($"MSDS DB 저장 중단: 성공 {success}건 / 실패 {failed}건");
                ShowDbSaveMessage($"성공 {success}건 / 실패 {failed}건\n{ex.Message}",
                    "DB 저장 중단", MessageBoxImage.Warning);
            }
            finally
            {
                _isSavingDb = false;
                mainWindow?.SetMsdsDbSaving(false);
                FilesGrid.Items.Refresh();
                UpdateCount();
                UpdateActionButtons();
            }

            void ShowDbSaveMessage(string message, string title, MessageBoxImage image = MessageBoxImage.Information)
            {
                var registrationTitle = _registrationType == "RM" ? "원료 MSDS 등록" : "제품 MSDS 등록";
                if (mainWindow != null)
                    System.Windows.MessageBox.Show(mainWindow, message, $"{registrationTitle} - {title}", MessageBoxButton.OK, image);
                else
                    System.Windows.MessageBox.Show(message, $"{registrationTitle} - {title}", MessageBoxButton.OK, image);
            }
        }

        private void AddIngredient_Click(object sender, RoutedEventArgs e)
        {
            if (_displayedItem?.Parsed == null || _isAnalyzing) return;
            IngredientsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            IngredientsGrid.CommitEdit(DataGridEditingUnit.Row, true);
            var rows = CaptureIngredients();
            rows.Add(new IngredientEdit { Index = rows.Count + 1 });
            IngredientsGrid.ItemsSource = rows;
            IngredientsGrid.SelectedItem = rows[^1];
            IngredientsGrid.ScrollIntoView(rows[^1]);
            MarkDirty();
            UpdateActionButtons();
        }

        private void RemoveIngredient_Click(object sender, RoutedEventArgs e)
        {
            if (_displayedItem?.Parsed == null || _isAnalyzing) return;
            if (IngredientsGrid.SelectedItem is not IngredientEdit selected) return;
            IngredientsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            IngredientsGrid.CommitEdit(DataGridEditingUnit.Row, true);
            var rows = CaptureIngredients();
            int index = IngredientsGrid.Items.OfType<IngredientEdit>().ToList().IndexOf(selected);
            if (index < 0) return;
            rows.RemoveAt(index);
            for (int i = 0; i < rows.Count; i++) rows[i].Index = i + 1;
            IngredientsGrid.ItemsSource = rows;
            MarkDirty();
            UpdateActionButtons();
        }

        private void EditableField_TextChanged(object sender, TextChangedEventArgs e) => MarkDirty();
        private void IngredientsGrid_CellEditEnding(object sender, DataGridCellEditEndingEventArgs e) =>
            Dispatcher.BeginInvoke(new Action(MarkDirty), System.Windows.Threading.DispatcherPriority.Background);
        private void MarkDirty()
        {
            if (_loadingFields || _isAnalyzing || _displayedItem?.Parsed == null) return;
            _displayedItem.Dirty = true;
            if (_displayedItem.Unified.Confirmed)
            {
                _displayedItem.Unified.Confirmed = false;
                SetStatus(_displayedItem, _displayedItem.AnalysisDisplay);
            }
            UpdateActionButtons();
        }
        private bool ConfirmLeave()
        {
            if (_displayedItem?.Dirty != true)
            {
                // 분석 결과를 수정하지 않았다면 파일 이동 시 자동 확인완료 처리한다.
                if (_displayedItem?.Parsed != null && !_displayedItem.Unified.Confirmed && !_isAnalyzing)
                    SaveDisplayed();
                return true;
            }
            var result = System.Windows.MessageBox.Show(
                "현재 파일의 변경사항을 저장하시겠습니까?\n예: 저장 / 아니요: 저장 안 함 / 취소: 이동 취소",
                "변경사항 저장 확인", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (result == MessageBoxResult.Cancel) return false;
            if (result == MessageBoxResult.Yes) SaveDisplayed();
            else
            {
                _displayedItem.Pending = new(_displayedItem.SavedLearning);
                _displayedItem.Dirty = false;
                _displayedItem.Unified.Confirmed = _displayedItem.Unified.Confirmed;
                SetStatus(_displayedItem, _displayedItem.Unified.Confirmed ? "확인완료" : _displayedItem.AnalysisDisplay);
            }
            return true;
        }
        private void ClearWork(PdfItem item)
        {
            item.Applied.Clear(); item.Pending.Clear(); item.SavedLearning.Clear();
            item.Unified.Clear();
            item.Parsed = null;
            item.AnalysisStarted = null; item.AnalysisFinished = null; item.AnalysisModel = "";
            item.Dirty = false;
            item.AnalysisStatus = "대기";
            item.AnalysisDisplay = "대기";
            item.Status = "대기";
        }
        // 분석 직후 AI 원본을 통합 테이블에 보관한다. 별도의 원본 사본은 만들지 않는다.
        private static void InitializeUnifiedMemory(PdfItem item, MsdsAnalysisResult result)
        {
            BuildUnifiedMemory(item, result);
        }
        private static Dictionary<string, string> BuildOriginalAiSnapshot(PdfItem item)
        {
            var snapshot = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (ui, field, _) in UnifiedFields)
                if (item.Unified.Basic(ui) is { } row) snapshot[field] = row.ValueAi;
            foreach (var row in item.Unified.Ingredients)
            {
                if (string.IsNullOrWhiteSpace(row.CasNumber) ||
                    item.Unified.Ingredients.Count(v => v.CasNumber.Trim() == row.CasNumber.Trim()) != 1) continue;
                var original = new IngredientEdit
                {
                    Name = row.Name, CasNumber = row.CasNumber, ConcentrationRaw = row.Ai(0),
                    Twa = row.Ai(4), Stel = row.Ai(5), OralLd50 = row.Ai(6),
                    DermalLd50 = row.Ai(7), InhalationLc50 = row.Ai(8)
                };
                foreach (var property in MsdsIngredientLearningKey.Fields)
                    snapshot[MsdsIngredientLearningKey.Key(row.CasNumber, property)] =
                        MsdsIngredientLearningKey.Get(original, property) ?? "";
            }
            return snapshot;
        }
        private static List<IngredientEdit> UnifiedIngredientEdits(PdfItem item) =>
            item.Unified.Ingredients.Select(v => new IngredientEdit
            {
                Index = v.Order ?? 0, Name = v.Name, CasNumber = v.CasNumber,
                ConcentrationRaw = v.Final(0), Twa = v.Final(4),
                Stel = v.Final(5), OralLd50 = v.Final(6),
                DermalLd50 = v.Final(7), InhalationLc50 = v.Final(8)
            }).ToList();
        private static readonly (string Ui, string Field, string Name)[] UnifiedFields =
        {
            ("GracoCodeBox", "msds_sds_code", "Graco Code"),
            ("RevisionDateBox", "msds_revision_date", "개정일"),
            ("RevisionNumberBox", "msds_revision_number", "개정번호"),
            ("ProductNameBox", "msds_product_name", "원료(제품)명"),
            ("SupplierNameBox", "msds_supplier_name", "공급업체명"),
            ("PhoneBox", "msds_supplier_phone", "공급업체 전화"),
            ("AddressBox", "msds_supplier_address", "공급업체 주소"),
            ("MoelSubmissionBox", "msds_moel_submission_no", "노동부 제출번호"),
            ("HazardCodesBox", "msds_hazard_codes", "유해·위험 문구"),
            ("CorrosivityBox", "msds_corrosive_flag", "피부 부식성/자극성"),
            ("PersonalProtectionBox", "msds_ppe", "개인보호구"),
            ("ReactivityBox", "msds_reactivity", "반응성"),
            ("LelBox", "msds_lel", "폭발하한계 (LEL)"),
            ("UelBox", "msds_uel", "폭발상한계 (UEL)"),
            ("FlashPointBox", "msds_flash_point", "인화점"),
            ("AutoIgnitionBox", "msds_autoignition", "자연발화점"),
            ("VaporPressureBox", "msds_vapor_pressure", "증기압"),
            ("UnNumberBox", "msds_un_number", "UN 번호"),
            ("MolecularFormulaBox", "msds_molecular_formula", "분자식"),
            ("PhysicalStateBox", "msds_physical_state", "물리적 상태"),
            ("HazardousGoodsBox", "msds_hazardous_goods_class", "위험물 분류"),
            ("ToxicityBox", "msds_toxicity", "독성치")
        };

        private static void BuildUnifiedMemory(PdfItem item, MsdsAnalysisResult result)
        {
            item.Unified.Clear();
            var fields = result.Fields.GroupBy(f => f.FieldKey)
                .ToDictionary(g => g.Key, g => g.First().Value ?? "", StringComparer.Ordinal);
            foreach (var (ui, key, name) in UnifiedFields)
                item.Unified.Rows.Add(new MsdsUnifiedMemory.Row
                {
                    MsdsId = item.GracoCode, Category = "기본정보", FieldCode = ui,
                    FieldName = name, ValueAi = ui == "GracoCodeBox" ? item.GracoCode :
                        fields.TryGetValue(key, out var value) ? value : "",
                    SourcePage = result.Fields.FirstOrDefault(f => f.FieldKey == key)?.SourcePage
                });
            item.Unified.Rows.Add(new MsdsUnifiedMemory.Row
            {
                MsdsId = item.GracoCode, Category = "기본정보", FieldCode = "MaterialTypeDisplay",
                FieldName = "원료/제품 구분", ValueAi = item.MaterialType
            });
            item.Unified.Rows.Add(new MsdsUnifiedMemory.Row
            {
                MsdsId = item.GracoCode, Category = "기본정보", FieldCode = "FileNameBox",
                FieldName = "파일명", ValueAi = item.FileName
            });
            foreach (var (ingredient, index) in result.Ingredients.Select((v, i) => (v, i)))
            {
                var raw = ingredient.ConcentrationRaw ?? "";
                var amounts = MsdsDbRegistration.Amounts(raw);
                string Format(double? number) => number?.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) ?? "";
                var values = new[] { raw, Format(amounts.Item1), Format(amounts.Item2), Format(amounts.Item3),
                    ingredient.Twa ?? "", ingredient.Stel ?? "", ingredient.OralLd50 ?? "",
                    ingredient.DermalLd50 ?? "", ingredient.InhalationLc50 ?? "" };
                for (int i = 0; i < MsdsUnifiedMemory.IngredientCodes.Length; i++)
                    item.Unified.Rows.Add(new MsdsUnifiedMemory.Row
                    {
                        MsdsId = item.GracoCode, Category = "구성성분", Order = index + 1,
                        CasNumber = ingredient.CasNumber ?? "", IngredientName = ingredient.Name ?? "",
                        FieldCode = MsdsUnifiedMemory.IngredientCodes[i],
                        FieldName = MsdsUnifiedMemory.IngredientNames[i], ValueAi = values[i],
                        SourcePage = ingredient.SourcePage
                    });
            }
        }

        private static void UpdateUnifiedIngredients(PdfItem item, IEnumerable<IngredientEdit> ingredients)
            => UpdateUnifiedIngredients(item.Unified,item.GracoCode,ingredients);
        private static void UpdateUnifiedIngredients(MsdsUnifiedMemory memory,string gracoCode,IEnumerable<IngredientEdit> ingredients)
        {
            var saved = ingredients.ToList();
            var previous = memory.Rows.Where(r => r.Category == "구성성분").ToList();
            var used = new HashSet<int>();
            var next = new List<MsdsUnifiedMemory.Row>();
            foreach (var v in saved)
            {
                // Match by original row order first, then CAS/name. Preserve AI originals.
                var match = previous.FirstOrDefault(r => !used.Contains(r.Order ?? 0) && r.Order == v.Index &&
                    r.CasNumber == v.CasNumber && r.IngredientName == v.Name)
                    ?? previous.FirstOrDefault(r => !used.Contains(r.Order ?? 0) &&
                        r.CasNumber == v.CasNumber && r.IngredientName == v.Name);
                var oldOrder = match?.Order ?? 0;
                if (match != null) used.Add(oldOrder);
                var values = new[] { v.ConcentrationRaw, v.Minimum, v.Maximum, v.Calculated,
                    v.Twa, v.Stel, v.OralLd50, v.DermalLd50, v.InhalationLc50 };
                for (int i = 0; i < values.Length; i++)
                {
                    var code = MsdsUnifiedMemory.IngredientCodes[i];
                    var row = match == null ? null : previous.FirstOrDefault(r => r.Order == oldOrder && r.FieldCode == code);
                    if (row == null)
                        row = new MsdsUnifiedMemory.Row { MsdsId = gracoCode, Category = "구성성분",
                            FieldCode = code, FieldName = MsdsUnifiedMemory.IngredientNames[i] };
                    row.Order = v.Index;
                    row.CasNumber = v.CasNumber;
                    row.IngredientName = v.Name;
                    var baseline = row.AiApplied && row.ValueCorrection != null ? row.ValueCorrection : row.ValueAi;
                    row.ValueMod = values[i] == baseline ? null : values[i];
                    next.Add(row);
                }
            }
            memory.Rows.RemoveAll(r => r.Category == "구성성분");
            memory.Rows.AddRange(next);
        }

        private void ApplySameDocumentLearning(PdfItem item, MsdsAnalysisResult result)
        {
            try { item.Applied=MsdsSameDocumentLearning.Apply(item.FullPath,result); var count=item.Applied.Count; LogList.Items.Insert(0,$"{DateTime.Now:HH:mm:ss}  {item.FileName}: 동일 PDF 학습 {count}필드 반영"); }
            catch(Exception ex) { LogList.Items.Insert(0,$"{DateTime.Now:HH:mm:ss}  {item.FileName}: 학습 조회 실패 (기존 분석 유지) - {ex.Message}"); }
        }
        private async Task ApplySimilarDocumentLearningAsync(PdfItem item, MsdsAnalysisResult result, CancellationToken ct)
        {
            try
            {
                var entries = await MsdsSimilarDocumentLearning.ApplyAsync(item.FullPath, item.MaterialType, result, item.Applied, ct, message => LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: S03 {message}"));
                item.Applied.AddRange(entries);
                var ingredientEntries = await MsdsSimilarDocumentLearning.ApplyIngredientAsync(item.FullPath,
                    item.MaterialType, result, item.Applied, ct, message => LogList.Items.Insert(0,
                    $"{DateTime.Now:HH:mm:ss}  {item.FileName}: {message}"));
                item.Applied.AddRange(ingredientEntries);
                LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: S01~S06 유사 PDF 학습 {entries.Count + ingredientEntries.Count}필드 반영 (검증 필요)");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: S03 학습 실패 (기존 분석 유지) - {ex.Message}"); }
        }
        private void SetAnalysisResult(PdfItem item, MsdsAnalysisResult result)
        {
            item.Parsed = result;
            item.AnalysisFinished = DateTime.Now;
            item.AnalysisStatus = "분석완료";
            // 신뢰도 산식은 추후 검증: 현재는 실제 계산하지 않은 수치를 표시하지 않는다.
            item.AnalysisDisplay = "분석완료";
            item.Status = item.AnalysisDisplay;
        }

        private readonly ObservableCollection<PdfItem> _files = new();
        private readonly MsdsPdfTextExtractor _textExtractor = new();
        private readonly MsdsLocalFieldParser _fieldParser = new();
        private bool _isAnalyzing;
        private CancellationTokenSource? _analysisCts;

        private sealed class AiModelOption
        {
            public string Value { get; set; } = "";
            public string Description { get; set; } = "";
        }

        private static List<AiModelOption> ReadAiModels()
        {
            using var conn = new SqliteConnection(
                DatabaseManager.GetConnectionString("common"));
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT zx_code_value, zx_code_desc1 FROM zx_code_mstr
                                WHERE zx_code_fldname = 'API_model'
                                  AND COALESCE(zx_code_value, '') <> ''
                                ORDER BY zx_code_value";
            var options = new List<AiModelOption>();
            using (var reader = cmd.ExecuteReader())
            {
                while (reader.Read())
                {
                    var value = reader.IsDBNull(0) ? "" : reader.GetString(0).Trim();
                    if (value.Length == 0) continue;
                    var desc = reader.IsDBNull(1) ? value : reader.GetString(1).Trim();
                    options.Add(new AiModelOption { Value = value, Description = desc.Length == 0 ? value : desc });
                }
            }
            if (options.Count == 0)
                throw new InvalidOperationException("API_model 공통코드가 등록되어 있지 않습니다.");
            return options;
        }

        private static string ResolveDefaultAiModel(List<AiModelOption> options)
        {
            var defaultModel = GetAiSetting("MSDS_AI_Model", required: false);
            if (string.IsNullOrWhiteSpace(defaultModel)) defaultModel = "gpt-4.1-mini";
            return options.Any(o => o.Value == defaultModel)
                ? defaultModel : options[0].Value;
        }

        private void LoadAiModels()
        {
            var options = ReadAiModels();
            AiModelComboBox.ItemsSource = options;
            AiModelComboBox.SelectedValue = ResolveDefaultAiModel(options);
        }

        private string GetSelectedAiModel()
        {
            if (AiModelComboBox.SelectedValue is string value && !string.IsNullOrWhiteSpace(value))
                return value;
            throw new InvalidOperationException("AI 모델을 선택해 주세요.");
        }

        // 선택된 콤보박스에만 분석 방식과 모델명을 함께 표시한다.
        // 드롭다운 목록과 SelectedValue(실제 분석에 전달하는 모델 값)는 변경하지 않는다.
        private void UpdateAnalysisModeDisplay(string? rule = null)
        {
            if (AnalysisModeDisplay == null) return;
            try
            {
                rule ??= GetMsdsAnalysisRule();
                string mode = rule switch
                {
                    "1" => "AI Only",
                    "2" => "C# Only",
                    "3" => "C# + AI",
                    _ => "설정 확인"
                };
                string model = rule == "2" ? "AI 미사용"
                    : (AiModelComboBox.SelectedItem as AiModelOption)?.Description ?? "모델 미선택";
                AnalysisModeDisplay.Text = $"{mode} | {model}";
                AnalysisModeDisplay.ToolTip = rule switch
                {
                    "1" => "PDF 원본을 AI에 전달하여 분석",
                    "2" => "C# 텍스트 추출 및 JSON 규칙으로 분석",
                    "3" => "C#으로 추출한 텍스트를 AI로 분석",
                    _ => "분석 방식 설정을 확인해 주세요."
                };
            }
            catch
            {
                AnalysisModeDisplay.Text = "분석 방식 확인 필요";
                AnalysisModeDisplay.ToolTip = "MSDS_Analysis_rule 설정을 확인해 주세요.";
            }
        }

        private void RefreshAiModelAvailability()
        {
            try
            {
                string rule = GetMsdsAnalysisRule();
                AiModelComboBox.IsEnabled = !_isAnalyzing && rule != "2";
                UpdateAnalysisModeDisplay(rule);
            }
            catch
            {
                AiModelComboBox.IsEnabled = false;
                UpdateAnalysisModeDisplay();
            }
        }

        public MsdsRegistrationView() : this("FG") { }
        public MsdsRegistrationView(string materialType)
        {
            _registrationType = materialType == "RM" ? "RM" : "FG";
            InitializeComponent();
            PreviewKeyDown += (_, e) =>
            {
                if (!MsdsAnalysisReviewWindow.IsSaveShortcut(e)) return;
                e.Handled = true;
                if (!e.IsRepeat && SaveCurrentButton.IsEnabled) SaveDisplayed();
            };
            MaterialTypeRaw.IsChecked = _registrationType == "RM";
            MaterialTypeProduct.IsChecked = _registrationType == "FG";
            MaterialTypeRaw.IsEnabled = MaterialTypeProduct.IsEnabled = false;
            OpenLogButton.IsEnabled = LogList.Items.Count > 0;
            ((System.Collections.Specialized.INotifyCollectionChanged)LogList.Items).CollectionChanged += (_,__) => OpenLogButton.IsEnabled = LogList.Items.Count > 0;

            FilesGrid.ItemsSource = _files;
            AiModelComboBox.SelectionChanged += (_, _) => UpdateAnalysisModeDisplay();
            try { LoadAiModels(); }
            catch (Exception ex)
            {
                AiModelComboBox.IsEnabled = false;
                LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  AI 모델 목록 조회 오류: {ex.Message}");
            }
            UpdateCount();
            UpdateActionButtons();
            SizeChanged += (_, _) => { UpdateAdaptiveScale(); UpdateResponsiveLayout(); };
            Loaded += (_, _) => { UpdateAdaptiveScale(); UpdateResponsiveLayout(); UpdateMaterialTypeDisplay(); UpdateLogHeight(); UpdateNavigation(); RefreshAiModelAvailability(); };
            SizeChanged += (_, _) => UpdateLogHeight();
        }

        // Session-only panel visibility and RM/FG choice. No automatic restoration.
        private bool _restoringMaterialType;
        private void MaterialType_Checked(object sender, RoutedEventArgs e)
        {
            if (_restoringMaterialType || MaterialTypeRaw == null || MaterialTypeProduct == null) return;
            if (_displayedItem == null) { UpdateMaterialTypeDisplay(); return; }
            var selected = MaterialTypeRaw.IsChecked == true ? "RM" : "FG";
            if (_displayedItem.MaterialType == selected) { UpdateMaterialTypeDisplay(); return; }
            if (_isAnalyzing || _displayedItem.Parsed != null || _displayedItem.AnalysisStarted != null)
            {
                _restoringMaterialType = true;
                try { MaterialTypeRaw.IsChecked = _displayedItem.MaterialType == "RM"; MaterialTypeProduct.IsChecked = _displayedItem.MaterialType == "FG"; }
                finally { _restoringMaterialType = false; }
                PublishStatus("분석 시작 후 원료/제품 구분은 변경할 수 없습니다.");
                return;
            }
            _displayedItem.MaterialType = selected;
            UpdateMaterialTypeDisplay();
            _displayedItem.Unified.Confirmed = false; // Reconfirm before DB save after classification change.
            SetStatus(_displayedItem, "구분변경");
            FilesGrid.Items.Refresh();
            UpdateActionButtons();
        }
        private void UpdateMaterialTypeDisplay()
        {
            if (MaterialTypeDisplay == null || MaterialTypeRaw == null) return;
            string type = _displayedItem?.MaterialType ?? (MaterialTypeRaw.IsChecked == true ? "RM" : "FG");
            MaterialTypeDisplay.Text = type == "RM" ? "원료(RM)" : "제품(FG)";
        }
        private bool? _filesOverride;
        private bool? _previewOverride;

        private void ToggleFiles_Click(object sender, RoutedEventArgs e)
        {
            _filesOverride = FilesPanel.Visibility != Visibility.Visible;
            UpdateResponsiveLayout();
            PublishStatus(FilesPanel.Visibility == Visibility.Visible ? "PDF 등록 영역 펼침" : "PDF 등록 영역 접음");
        }

        private void TogglePreview_Click(object sender, RoutedEventArgs e)
        {
            _previewOverride = PreviewPanel.Visibility != Visibility.Visible;
            UpdateResponsiveLayout();
            PublishStatus(PreviewPanel.Visibility == Visibility.Visible ? "PDF 원문 표시" : "PDF 원문 감춤");
        }

        private bool _logExpanded = true;
        private bool _layoutUpdating;
        private int _lastLayoutMode = -1;
        private bool _lastFilesVisible;
        private bool _lastPreviewVisible;

        private void OpenLog_Click(object sender, RoutedEventArgs e)
        {
            if (LogList.Items.Count == 0) { PublishStatus("열 수 있는 분석 로그가 없습니다."); return; }
            try
            {
                var folder = System.IO.Path.GetTempPath();
                var path = System.IO.Path.Combine(folder, "QCS_MSDS_Log_" + DateTime.Now.ToString("yyyyMMdd_HHmmss_fffffff") + ".txt");
                var text = string.Join(Environment.NewLine, LogList.Items.Cast<object>().Select(x=>x?.ToString() ?? ""));
                try { var secret = GetAiSetting("MSDS_API_KEY"); if (!string.IsNullOrEmpty(secret)) text = text.Replace(secret, "[REDACTED]", StringComparison.Ordinal); } catch { /* No configured key available. */ }
                System.IO.File.WriteAllText(path, text, new System.Text.UTF8Encoding(true));
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", "\"" + path + "\"") { UseShellExecute = true });
                PublishStatus("분석 로그 열기 완료 (저장 필요 시 메모장에서 다른 이름으로 저장)");
            }
            catch (Exception ex) { PublishStatus("분석 로그 열기 실패: " + ex.Message); }
        }

        private void ToggleLog_Click(object sender, RoutedEventArgs e)
        {
            _logExpanded = !_logExpanded;
            UpdateLogHeight();
            LogList.Visibility = _logExpanded ? Visibility.Visible : Visibility.Collapsed;
            ToggleLogButton.Content = _logExpanded ? "로그 접기 ▲" : "로그 펼치기 ▼";
            PublishStatus(_logExpanded ? "분석 로그 펼침" : "분석 로그 접음");
        }

        private void UpdateLogHeight()
        {
            if (LogRow == null || FilesPanel == null) return;
            // 목록 최소 높이를 확보하고 나머지 가용 공간 안에서 로그를 확장한다.
            double available = Math.Max(0, FilesPanel.ActualHeight - 11 * 2 - 43 - 36 - 32 - 38 - 34 - 35 - 110);
            LogRow.Height = new GridLength(_logExpanded ? Math.Min(270, available) : 0);
        }

        private void UpdateNavigation()
        {
            if (FilesGrid == null || FirstFileButton == null) return;
            int i = FilesGrid.SelectedItem is PdfItem item ? _files.IndexOf(item) : -1;
            CurrentFileText.Text = i < 0 ? "-----" : MsdsDbRegistration.GracoCode(_files[i].FileName);
            CurrentFileText.ToolTip = i < 0 ? "선택 파일 없음" : _files[i].FileName;
            FirstFileButton.IsEnabled = PreviousFileButton.IsEnabled = !_isAnalyzing && i > 0;
            NextFileButton.IsEnabled = LastFileButton.IsEnabled = !_isAnalyzing && i >= 0 && i < _files.Count - 1;
        }
        private void SelectFile(int index)
        {
            if (_isAnalyzing || index < 0 || index >= _files.Count) return;
            FilesGrid.SelectedItem = _files[index];
            FilesGrid.ScrollIntoView(_files[index]);
            UpdateNavigation();
        }
        private void FirstFile_Click(object sender, RoutedEventArgs e) => SelectFile(0);
        private void PreviousFile_Click(object sender, RoutedEventArgs e) => SelectFile(FilesGrid.SelectedIndex - 1);
        private void NextFile_Click(object sender, RoutedEventArgs e) => SelectFile(FilesGrid.SelectedIndex + 1);
        private void LastFile_Click(object sender, RoutedEventArgs e) => SelectFile(_files.Count - 1);
        private void FileSearchBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            string term = FileSearchBox.Text.Trim();
            if (term.Length == 0 || _files.Count == 0) return;
            int start = FilesGrid.SelectedIndex;
            for (int offset = 1; offset <= _files.Count; offset++)
            {
                int index = (start + offset + _files.Count) % _files.Count;
                if (_files[index].FileName.Contains(term, StringComparison.OrdinalIgnoreCase))
                { SelectFile(index); FileSearchBox.Dispatcher.BeginInvoke(new Action(() => FileSearchBox.Focus()), System.Windows.Threading.DispatcherPriority.Input); return; }
            }
        }
        private async Task ApplyNaturalInstructionsAsync(PdfItem item, string key, string model, CancellationToken ct,
            Action<int, int, string> progress, bool ghsOnly = false)
        {
            try
            {
                int count = await MsdsNaturalInstructionEngine.ApplyAsync(item.Unified, item.FullPath, item.MaterialType, key, model,
                    ((Window.GetWindow(this) as MainWindow)?.GetCurrentUser() ?? StartupUserService.FindCurrentUser())?.WindowsId ?? Environment.UserName,
                    UnifiedFields.ToDictionary(x => x.Ui, x => x.Field), CanRegister,
                    message => LogAnalysis(item, message), ct, progress, ghsOnly);
                if (count > 0) LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: 자연어 교정 {count}건 (검증 필요)");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: 자연어 교정 실패 - {ex.Message}");
                PublishStatus("자연어 교정 실패: 원본 분석 결과 확인 필요");
            }
        }

        private void LogAnalysis(PdfItem item, string message) =>
            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: {message}");

        private static bool IsNaturalTargetEnabled(string type)
        {
            try { return MsdsNaturalInstructionEngine.Enabled(type); }
            catch { return false; }
        }

        private bool CanApplyAiLearning()
        {
            var user = (Window.GetWindow(this) as MainWindow)?.GetCurrentUser() ?? StartupUserService.FindCurrentUser();
            return false; // Legacy learning disabled until the natural-language engine is approved.
        }

        private bool CanUseAiCorrection()
        {
            var user = (Window.GetWindow(this) as MainWindow)?.GetCurrentUser() ?? StartupUserService.FindCurrentUser();
            return user?.UserLevel == QcsAuthorizationService.LevelAdmin
                && QcsAuthorizationService.CanAccessProgram(user, RegistrationProgramId);
        }

        private void ReportAnalysisProgress(int completed, int total, double itemProgress = 0, string stage = "")
        {
            double percent = total == 0 ? 0 : 100 * (completed + itemProgress) / total;
            AnalysisProgressBar.Value = percent;
            AnalysisProgressPercent.Text = $"{percent:0.##}%";
            AnalysisProgressText.Text = stage.Length == 0 ? $"{completed} / {total}건 처리" :
                $"{completed} / {total}건 처리 · {stage}";
            AnalysisProgressText.ToolTip = AnalysisProgressText.Text;
        }

        private void SetAnalysisUi(bool analyzing)
        {
            _isAnalyzing = analyzing;
            if (!analyzing && _analysisCts?.IsCancellationRequested == true)
                AnalysisProgressText.Text += " · 중지됨";
            FilesGrid.IsEnabled = !analyzing;
            FileSearchBox.IsEnabled = !analyzing;
            // 화면 내 데이터 수정 및 파일 추가/삭제를 모두 잠근다. 로그와 진행률은 유지한다.
            StartAnalysisButton.Visibility = analyzing ? Visibility.Collapsed : Visibility.Visible;
            StopAnalysisButton.Visibility = analyzing ? Visibility.Visible : Visibility.Collapsed;
            StopAnalysisButton.IsHitTestVisible = true;
            foreach (var button in FindVisualChildren<System.Windows.Controls.Button>(FilesPanel))
                if (!ReferenceEquals(button, StopAnalysisButton) && !ReferenceEquals(button, ToggleLogButton))
                    button.IsEnabled = !analyzing;
            BottomClearButton.IsEnabled = !analyzing;
            RailAddButton.IsEnabled = !analyzing;
            MaterialTypeProduct.IsEnabled = false;
            MaterialTypeRaw.IsEnabled = false;
            foreach (var check in FindVisualChildren<System.Windows.Controls.CheckBox>(this)) check.IsEnabled = !analyzing;
            foreach (var box in FindVisualChildren<System.Windows.Controls.TextBox>(this))
                if (!ReferenceEquals(box, FileSearchBox) && !ReferenceEquals(box, FileNameBox) && !ReferenceEquals(box, GracoCodeBox))
                    box.IsReadOnly = analyzing || ReferenceEquals(box, MaterialTypeDisplay) || ReferenceEquals(box, GhsPictogramBox);
            if (_correctionWindow is { } correction)
            {
                correction.IsEnabled = !analyzing;
                if (analyzing) correction.SetDocument("분석 중");
                else _ = RefreshCorrectionDocumentAsync();
            }
            SaveCurrentButton.IsEnabled = !analyzing && _displayedItem?.Parsed != null;
            AiCorrectionButton.IsEnabled = !analyzing && _displayedItem?.Parsed != null && CanRegister();
            RefreshAiModelAvailability();
            UpdateCount();
            UpdateNavigation();
        }
        private static System.Collections.Generic.IEnumerable<T> FindVisualChildren<T>(System.Windows.DependencyObject parent) where T : System.Windows.DependencyObject
        {
            for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
                if (child is T found) yield return found;
                foreach (var nested in FindVisualChildren<T>(child)) yield return nested;
            }
        }
        private void StopAnalysis_Click(object sender, RoutedEventArgs e)
        {
            StopAnalysisButton.IsEnabled = false;
            _analysisCts?.Cancel();
            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  분석 중지 요청");
            PublishStatus("MSDS 분석 중지 요청");
        }
        // Scale the MSDS registration workspace, not the user-selected panel visibility.
        // Keep a readable minimum; scrollbars remain available for narrow layouts.
        private void UpdateAdaptiveScale()
        {
            if (RegistrationRoot == null || ActualWidth <= 0 || ActualHeight <= 0) return;
            double scale = Math.Min(1.0, Math.Min(ActualWidth / 1550.0, ActualHeight / 850.0));
            scale = Math.Max(0.70, scale);
            if (Math.Abs(_currentUiScale - scale) < 0.015) return;
            _currentUiScale = scale;
            RegistrationRoot.LayoutTransform = new System.Windows.Media.ScaleTransform(scale, scale);
        }
        private double _currentUiScale = 1.0;

        private void UpdateResponsiveLayout()
        {
            if (_layoutUpdating || WorkspaceGrid == null || FilesPanel == null ||
                FilesRail == null || PreviewPanel == null) return;

            // ActualWidth는 레이아웃 결과에 따라 달라질 수 있으므로
            // 최상위 컨테이너의 가용 폭을 기준으로 모드를 결정한다.
            double width = ActualWidth - 16;
            if (width <= 0) return;
            int mode = width >= 1450 ? 2 : width >= 900 ? 1 : 0;
            bool showFiles = _filesOverride ?? true;
            bool showPreview = _previewOverride ?? true;

            // 창 크기 변경 이벤트 중 반복해서 Star/Pixel 폭을 덮어쓰지 않는다.
            // 패널 표시 상태 또는 화면 구간이 바뀔 때만 재배치한다.
            if (_lastLayoutMode == mode && _lastFilesVisible == showFiles &&
                _lastPreviewVisible == showPreview) return;

            _layoutUpdating = true;
            try
            {
                _lastLayoutMode = mode;
                _lastFilesVisible = showFiles;
                _lastPreviewVisible = showPreview;
                FilesPanel.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
                FilesRail.Visibility = showFiles ? Visibility.Collapsed : Visibility.Visible;
                LeftSplitter.Visibility = showFiles ? Visibility.Visible : Visibility.Collapsed;
                PreviewPanel.Visibility = showPreview ? Visibility.Visible : Visibility.Collapsed;
                RightSplitter.Visibility = showPreview ? Visibility.Visible : Visibility.Collapsed;

                var columns = WorkspaceGrid.ColumnDefinitions;
                // PDF 등록 영역은 고정 상한 폭을 사용하여 최대화 시 화면을 독점하지 않는다.
                columns[0].Width = new GridLength(showFiles ? (mode == 2 ? 340 : 300) : 44);
                columns[1].Width = new GridLength(showFiles ? 6 : 5);
                columns[3].Width = new GridLength(showPreview ? 6 : 0);
                columns[2].Width = new GridLength(showPreview ? (mode == 2 ? 42 : 60) : 1, GridUnitType.Star);
                columns[4].Width = showPreview
                    ? new GridLength(mode == 2 ? 32 : 40, GridUnitType.Star)
                    : new GridLength(0);

                ToggleFilesButton.Content = showFiles ? "◀  PDF 등록 접기" : "☰  PDF 등록 펼치기";
                TogglePreviewButton.Content = showPreview ? "▣  원문 감추기" : "▣  원문 보기";
            }
            finally { _layoutUpdating = false; }
        }

        private void AddFiles_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFileDialog
            {
                Title = "MSDS PDF 파일 선택",
                Filter = "PDF 파일 (*.pdf)|*.pdf",
                Multiselect = true
            };
            if (dialog.ShowDialog() == true) AddPaths(dialog.FileNames);
        }

        private void AddFolder_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new OpenFolderDialog { Title = "MSDS PDF 폴더 선택" };
            if (dialog.ShowDialog() != true) return;
            try { AddPaths(Directory.EnumerateFiles(dialog.FolderName, "*", SearchOption.TopDirectoryOnly)
                .Where(p => string.Equals(Path.GetExtension(p), ".pdf", StringComparison.OrdinalIgnoreCase))); }
            catch (Exception ex) { QhsErrorDialog.Show(ex.Message, "폴더 읽기 오류", screen: "MSDS 등록"); }
        }

        private void AddPaths(System.Collections.Generic.IEnumerable<string> paths)
        {
            var materialType = _registrationType;
            int added = 0, skipped = 0;
            foreach (var path in paths)
            {
                if (!File.Exists(path)) continue;
                var fullPath = Path.GetFullPath(path);
                if (_files.Any(x => string.Equals(x.FullPath, fullPath, StringComparison.OrdinalIgnoreCase)))
                {
                    skipped++;
                    continue;
                }
                string name = Path.GetFileName(path);
                string gracoCode = MsdsDbRegistration.GracoCode(path);
                string kind;
                try { kind = MsdsDbRegistration.GetRegistrationStatus(materialType, gracoCode); }
                catch (Exception ex)
                {
                    QhsErrorDialog.Show("MSDS 등록 상태 조회에 실패했습니다.\n" + ex.Message,
                        "DB 조회 오류", screen: "MSDS 등록");
                    return;
                }
                _files.Add(new PdfItem { Index = _files.Count + 1, FileName = name,
                    FullPath = fullPath, MaterialType = materialType, RegistrationKind = kind });
                added++;
            }
            FilesGrid.Items.Refresh();
            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  PDF {added}건 추가, 목록 중복 {skipped}건 제외");
            UpdateCount();
            PublishStatus($"PDF 파일 {added}건 추가, 목록 중복 {skipped}건 제외");
            if (FilesGrid.SelectedItem == null && _files.Count > 0) FilesGrid.SelectedIndex = 0;
        }

        private async void FilesGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_revertingSelection || _isAnalyzing) return;
            var incoming = FilesGrid.SelectedItem as PdfItem;
            bool changingDocument = !ReferenceEquals(_displayedItem, incoming);
            if (changingDocument)
            {
                _revertingSelection = true;
                try
                {
                    if (!ConfirmCorrectionDocumentChange(out bool saved) || (!saved && !ConfirmLeave()))
                    {
                        FilesGrid.SelectedItem = _displayedItem;
                        UpdateNavigation();
                        return;
                    }
                }
                finally { _revertingSelection = false; }
            }
            UpdateNavigation();
            UpdateActionButtons();
            if (incoming is not PdfItem item)
            {
                _displayedItem = null;
                ResetPreview();
                UpdateActionButtons();
                if (changingDocument) await RefreshCorrectionDocumentAsync();
                return;
            }
            if (!changingDocument) return;
            _displayedItem = item;
            _restoringMaterialType = true;
            try
            {
                MaterialTypeRaw.IsChecked = item.MaterialType == "RM";
                MaterialTypeProduct.IsChecked = item.MaterialType != "RM";
            }
            finally { _restoringMaterialType = false; }
            UpdateMaterialTypeDisplay();
            UpdateActionButtons();
            FileNameBox.Text = item.FileName;
            ShowExtractedFields(item);
            _ = RefreshCorrectionDocumentAsync();
            try
            {
                // WebView2는 비동기로 초기화된다. 초기화 완료 후 선택된 PDF를 연다.
                await PdfBrowser.EnsureCoreWebView2Async();
                // 초기화 도중 사용자가 다른 파일을 선택하거나 목록을 비울 수 있다.
                if (!ReferenceEquals(FilesGrid.SelectedItem, item)) return;
                PdfBrowser.CoreWebView2.Navigate(new Uri(Path.GetFullPath(item.FullPath)).AbsoluteUri);
            }
            catch (Exception ex)
            {
                LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  미리보기 실패: {ex.Message}");
            }
        }

        private void RemoveSelected_Click(object sender, RoutedEventArgs e)
        {
            if (_correctionWindow?.HasChanges == true)
            {
                PublishStatus("항목값 검색 창의 수정값을 먼저 저장하거나 취소해 주세요.");
                _correctionWindow.Activate();
                return;
            }
            if (_isAnalyzing) { PublishStatus("분석 중에는 파일을 제거할 수 없습니다."); return; }
            var selected = FilesGrid.SelectedItems.Cast<PdfItem>().ToList();
            if (selected.Count == 0) { PublishStatus("제거할 PDF를 선택해 주세요."); return; }
            if (selected.Any(item => item.Status != "대기") && System.Windows.MessageBox.Show(
                $"선택한 {selected.Count}건의 PDF와 작업 내용을 목록에서 제거하시겠습니까?", "파일 제거 확인",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _displayedItem = null;
            foreach (var item in selected) _files.Remove(item);
            for (int i = 0; i < _files.Count; i++) _files[i].Index = i + 1;
            FilesGrid.Items.Refresh();
            UpdateCount();
            if (_files.Count == 0) { ResetPreview(); _ = RefreshCorrectionDocumentAsync(); }
            else FilesGrid.SelectedIndex = Math.Min(selected[0].Index - 1, _files.Count - 1);
            PublishStatus($"PDF {selected.Count}건을 목록에서 제거했습니다.");
        }

        private void Clear_Click(object sender, RoutedEventArgs e)
        {
            if (_correctionWindow?.HasChanges == true)
            {
                PublishStatus("항목값 검색 창의 수정값을 먼저 저장하거나 취소해 주세요.");
                _correctionWindow.Activate();
                return;
            }
            if (_files.Any(f => f.Status != "대기") && System.Windows.MessageBox.Show(
                "목록과 지금까지의 작업 내용을 모두 삭제하시겠습니까?", "목록 초기화",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _displayedItem = null;
            _files.Clear();
            UpdateCount();
            ResetPreview();
            _ = RefreshCorrectionDocumentAsync();
            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  목록 초기화");
            PublishStatus("PDF 목록 초기화 완료");
        }

        private void ResetPreview()
        {
            _loadingFields = true;
            FileNameBox.Clear();
            ProductNameBox.Clear();
            SupplierNameBox.Clear();
            GhsPictogramBox.Clear();
            IngredientsGrid.ItemsSource = null;
            ClearCasReferences();
            ClearAdditionalFields();
            _loadingFields = false;
            SaveCurrentButton.IsEnabled = false;
            AiCorrectionButton.IsEnabled = false;
            UpdateActionButtons();
            if (PdfBrowser.CoreWebView2 != null)
                PdfBrowser.CoreWebView2.Navigate("about:blank");
        }

        private static string GetMsdsAnalysisRule()
        {
            using var conn = new SqliteConnection(
                DatabaseManager.GetConnectionString("common"));
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT zx_code_cmmt
                                FROM zx_code_mstr
                                WHERE zx_code_fldname = @fieldName
                                  AND COALESCE(zx_code_value, '') = ''";
            cmd.Parameters.AddWithValue("@fieldName", "MSDS_Analysis_rule");
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
                throw new InvalidOperationException("MSDS_Analysis_rule 설정 레코드가 없습니다.");
            string rule = reader.IsDBNull(0) ? "" : reader.GetValue(0).ToString()?.Trim() ?? "";
            if (reader.Read())
                throw new InvalidOperationException("MSDS_Analysis_rule 설정 레코드가 중복되었습니다.");
            if (rule != "1" && rule != "2" && rule != "3")
                throw new InvalidOperationException($"Comment 값이 올바르지 않습니다: '{rule}' (1, 2, 3만 허용)");
            return rule;
        }

        // 공통코드의 Comment 컬럼에서 AI 설정값을 조회한다.
        internal static async Task<MsdsUnifiedMemory> TrialNaturalInstructionAsync(string path, string type,
            MsdsNaturalInstructionEngine.Rule draft, bool selectedOnly, Func<bool> authorized, CancellationToken ct)
        {
            if (!authorized()) throw new InvalidOperationException("Admin 권한이 필요합니다.");
            var key = GetAiSetting("MSDS_API_KEY");
            var model = ResolveDefaultAiModel(ReadAiModels());
            if (MsdsNaturalInstructionEngine.IsGhsRule(draft) &&
                (draft.Scope is "GLOBAL" or "GROUP" || (draft.Scope == "PRODUCT" && draft.Graco.Length > 0)))
            {
                var trialMemory = new MsdsUnifiedMemory();
                await MsdsNaturalInstructionEngine.TrialAsync(trialMemory, path, type, key, model,
                    new Dictionary<string, string>(), authorized, draft, selectedOnly, ct);
                return trialMemory;
            }
            var item = new PdfItem { FileName = Path.GetFileName(path), FullPath = path, MaterialType = type };
            var analyzer = new MsdsAiPdfAnalyzer(key, model);
            BuildUnifiedMemory(item, await analyzer.AnalyzeAsync(path, ct));
            var aliases = UnifiedFields.ToDictionary(x => x.Ui, x => x.Field, StringComparer.OrdinalIgnoreCase);
            await MsdsNaturalInstructionEngine.TrialAsync(item.Unified, path, type, key, model, aliases, authorized, draft, selectedOnly, ct);
            return item.Unified;
        }

        internal static async Task<(MsdsUnifiedMemory Memory, Dictionary<string, string> StoredFinals)> TrialNaturalInstructionFromStoredAsync(
            long msdsId, string materialType, MsdsNaturalInstructionEngine.Rule draft, bool selectedOnly,
            Func<bool> authorized, CancellationToken ct)
        {
            if (!authorized()) throw new InvalidOperationException("Admin 권한이 필요합니다.");
            var key = GetAiSetting("MSDS_API_KEY");
            var model = ResolveDefaultAiModel(ReadAiModels());

            var memory = new MsdsUnifiedMemory();
            var storedFinals = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string pdfPath = "";
            string gracoCode = "";

            using (var conn = new SqliteConnection(DatabaseManager.GetConnectionString("msds")))
            {
                conn.Open();
                var dbCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var colCmd = conn.CreateCommand())
                {
                    colCmd.CommandText = "PRAGMA table_info(msds_mstr)";
                    using var cr = colCmd.ExecuteReader();
                    while (cr.Read()) dbCols.Add(cr.GetString(1));
                }

                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT * FROM msds_mstr WHERE msds_msds_id = $id LIMIT 1";
                cmd.Parameters.AddWithValue("$id", msdsId);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                    throw new InvalidOperationException($"등록된 MSDS(ID: {msdsId})를 찾을 수 없습니다.");

                string ReadCol(string col)
                {
                    if (!dbCols.Contains(col)) return "";
                    int ord = reader.GetOrdinal(col);
                    return reader.IsDBNull(ord) ? "" : Convert.ToString(reader.GetValue(ord)) ?? "";
                }

                gracoCode = ReadCol("msds_graco_code");
                pdfPath = ReadCol("msds_file_path");
                if (!string.IsNullOrWhiteSpace(pdfPath) && !File.Exists(pdfPath))
                {
                    var pdfOut = QcsExportPaths.Output("MSDS_PDF");
                    string fileName = Path.GetFileName(pdfPath);
                    string localCandidate = Path.Combine(pdfOut.Local, fileName);
                    if (File.Exists(localCandidate)) pdfPath = localCandidate;
                    else if (!string.IsNullOrWhiteSpace(pdfOut.Network))
                    {
                        string netCandidate = Path.Combine(pdfOut.Network, fileName);
                        if (File.Exists(netCandidate)) pdfPath = netCandidate;
                    }
                }

                foreach (var (ui, fieldKey, name) in UnifiedFields)
                {
                    string aiCol = fieldKey + "_ai";
                    string modCol = fieldKey + "_mod";
                    string aiVal = ui == "GracoCodeBox" ? gracoCode : ReadCol(aiCol);
                    string modVal = ReadCol(modCol);
                    if (string.IsNullOrWhiteSpace(aiVal) && fieldKey == "msds_hazard_codes")
                        aiVal = ReadCol("msds_h_codes_ai");
                    if (string.IsNullOrWhiteSpace(modVal) && fieldKey == "msds_hazard_codes")
                        modVal = ReadCol("msds_h_codes_mod");
                    string finalVal = !string.IsNullOrWhiteSpace(modVal) ? modVal : aiVal;
                    storedFinals[ui] = finalVal;

                    memory.Rows.Add(new MsdsUnifiedMemory.Row
                    {
                        MsdsId = gracoCode,
                        Category = "기본정보",
                        FieldCode = ui,
                        FieldName = name,
                        ValueAi = aiVal
                    });
                }

                // 구성성분(msds_comp_dtl) 원추출값도 함께 적재하여 TWA/STEL/독성치 등 구성성분 지침 시험을 지원한다.
                var compCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                using (var cc = conn.CreateCommand())
                {
                    cc.CommandText = "PRAGMA table_info(msds_comp_dtl)";
                    using var ccr = cc.ExecuteReader();
                    while (ccr.Read()) compCols.Add(ccr.GetString(1));
                }
                using (var compCmd = conn.CreateCommand())
                {
                    compCmd.CommandText = "SELECT * FROM msds_comp_dtl WHERE msds_comp_parent_msds_id = $id ORDER BY msds_comp_sort_order, msds_comp_msds_id";
                    compCmd.Parameters.AddWithValue("$id", msdsId);
                    using var compReader = compCmd.ExecuteReader();
                    int fallbackOrder = 0;
                    while (compReader.Read())
                    {
                        fallbackOrder++;
                        string ReadCompCol(string col)
                        {
                            if (!compCols.Contains(col)) return "";
                            int ord = compReader.GetOrdinal(col);
                            return compReader.IsDBNull(ord) ? "" : Convert.ToString(compReader.GetValue(ord)) ?? "";
                        }
                        int order = int.TryParse(ReadCompCol("msds_comp_sort_order"), out var parsedOrder) ? parsedOrder : fallbackOrder;
                        string casNo = ReadCompCol("msds_comp_cas_no");
                        string compName = ReadCompCol("msds_comp_name");
                        for (int i = 0; i < MsdsUnifiedMemory.IngredientCodes.Length; i++)
                        {
                            string code = MsdsUnifiedMemory.IngredientCodes[i];
                            string label = MsdsUnifiedMemory.IngredientNames[i];
                            string dbPrefix = "msds_comp_" + code;
                            string aiVal = ReadCompCol(dbPrefix + "_ai");
                            string modVal = ReadCompCol(dbPrefix + "_mod");
                            string finalVal = !string.IsNullOrWhiteSpace(modVal) ? modVal : aiVal;
                            storedFinals[$"구성성분:{order}:{code}"] = finalVal;
                            memory.Rows.Add(new MsdsUnifiedMemory.Row
                            {
                                MsdsId = gracoCode,
                                Category = "구성성분",
                                Order = order,
                                FieldCode = code,
                                FieldName = label,
                                CasNumber = casNo,
                                IngredientName = compName,
                                ValueAi = aiVal
                            });
                        }
                    }
                }
            }

            var aliases = UnifiedFields.ToDictionary(x => x.Ui, x => x.Field, StringComparer.OrdinalIgnoreCase);
            await MsdsNaturalInstructionEngine.TrialAsync(memory, pdfPath, materialType, key, model, aliases, authorized, draft, selectedOnly, ct);
            return (memory, storedFinals);
        }

        private static string GetAiSetting(string fieldName, bool required = true)
        {
            using var conn = new SqliteConnection(
                DatabaseManager.GetConnectionString("common"));
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = @"SELECT zx_code_cmmt FROM zx_code_mstr
                                WHERE zx_code_fldname = @fieldName
                                  AND COALESCE(zx_code_value, '') = ''";
            cmd.Parameters.AddWithValue("@fieldName", fieldName);
            using var reader = cmd.ExecuteReader();
            if (!reader.Read())
            {
                if (!required) return "";
                throw new InvalidOperationException(fieldName + " 설정 레코드가 없습니다.");
            }
            string value = reader.IsDBNull(0) ? "" : reader.GetValue(0).ToString()?.Trim() ?? "";
            if (reader.Read()) throw new InvalidOperationException(fieldName + " 설정이 중복되었습니다.");
            if (required && string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException(fieldName + "의 Comment 값이 비어 있습니다.");
            return value;
        }

        private bool PrepareNewAnalysis()
        {
            if (_files.Any(f => f.Status != "대기") && System.Windows.MessageBox.Show(
                "완료되지 않은 항목이 존재합니다.\n지금까지의 작업을 무시하고 처음부터 다시 시도하시겠습니까?",
                "재분석 확인", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
                return false;
            foreach (var item in _files) ClearWork(item);
            if (FilesGrid.SelectedItem is PdfItem selected) ShowExtractedFields(selected);
            FilesGrid.Items.Refresh();
            return true;
        }
        private void FinishCancelledAnalysis()
        {
            if (_analysisCts?.IsCancellationRequested != true) return;
            foreach (var item in _files)
            {
                if (item.Status == "분석 중")
                {
                    item.AnalysisStatus = "중지됨";
                    item.Status = "중지됨";
                }
            }
            FilesGrid.Items.Refresh();
        }

        // 등록된 PDF 전체에 대해 로컬 텍스트 추출 테스트를 실행한다.
        // 이 단계에서는 AI 분석, 필드 추출, DB 저장을 수행하지 않는다.
        private async void StartAnalysis_Click(object sender, RoutedEventArgs e)
        {
            if (_correctionWindow?.HasChanges == true)
            {
                PublishStatus("항목값 검색 창의 수정값을 먼저 저장하거나 취소해 주세요.");
                _correctionWindow.Activate();
                return;
            }
            if (_isAnalyzing || _files.Count == 0) return;
            PublishStatus($"MSDS 분석 시작: {_files.Count}건");
            // DB 설정에 따라 분석 모듈을 선택한다.
            string analysisRule;
            bool verbatim;
            try
            {
                analysisRule = GetMsdsAnalysisRule();
                verbatim = analysisRule != "2" && MsdsVerbatimExtractor.IsEnabled();
            }
            catch (Exception ex)
            {
                QhsErrorDialog.Show("MSDS 분석 설정 조회 오류: " + ex.Message, "분석 중단", screen: "MSDS 등록");
                return;
            }

            RefreshAiModelAvailability();
            // 1: AI Only - PDF 원본을 AI에 전달하고 기존 검토 화면에 표시한다.
            if (analysisRule == "1")
            {
                string apiKey, model;
                try
                {
                    apiKey = GetAiSetting("MSDS_API_KEY");
                    model = GetSelectedAiModel();
                }
                catch (Exception ex)
                {
                    QhsErrorDialog.Show("AI 설정 조회 오류: " + ex.Message, "분석 중단", screen: "MSDS 등록");
                    return;
                }

                if (!PrepareNewAnalysis()) return;
                _analysisCts = new CancellationTokenSource();
                SetAnalysisUi(true);
                var aiTargets = _files.ToArray();
                int aiProcessed = 0;
                ReportAnalysisProgress(0, aiTargets.Length);
                LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  AI PDF 분석 시작 ({aiTargets.Length}건, {model})");
                try
                {
                    foreach (var item in aiTargets)
                    {
                        if (_analysisCts!.IsCancellationRequested) break;
                        item.Status = "분석 중";
                        item.AnalysisStarted = DateTime.Now; item.AnalysisModel = model;
                        FilesGrid.Items.Refresh();
                        try
                        {
                            ReportAnalysisProgress(aiProcessed, aiTargets.Length, 0, $"{item.GracoCode} · AI 원추출");
                            LogAnalysis(item, "PDF 원본으로 AI 원추출을 시작합니다.");
                            var analyzer = new MsdsAiPdfAnalyzer(apiKey, model, message =>
                            {
                                LogAnalysis(item, message);
                                ReportAnalysisProgress(aiProcessed, aiTargets.Length, 0, $"{item.GracoCode} · {message}");
                            });
                            var aiResult = verbatim
                                ? await MsdsVerbatimExtractor.AnalyzeAsync(analyzer, item.FullPath,
                                    null, false, _analysisCts!.Token)
                                : await analyzer.AnalyzeAsync(item.FullPath, _analysisCts!.Token);
                            InitializeUnifiedMemory(item, aiResult);
                            ReportAnalysisProgress(aiProcessed, aiTargets.Length, 0.4, $"{item.GracoCode} · AI 원추출 완료");
                            LogAnalysis(item, "AI 원추출 완료. 분석 결과를 검토합니다.");
                            if (!verbatim && EnableAiLearning && CanApplyAiLearning())
                            {
                                ApplySameDocumentLearning(item, aiResult);
                                await ApplySimilarDocumentLearningAsync(item, aiResult, _analysisCts!.Token);
                            }
                            await ApplyNaturalInstructionsAsync(item, apiKey, model, _analysisCts!.Token,
                                (started, total, field) => ReportAnalysisProgress(aiProcessed, aiTargets.Length,
                                    0.4 + 0.5 * started / total,
                                    $"{item.GracoCode} · 교정 {started + 1}/{total} · {field}"), ghsOnly: verbatim);
                            if (verbatim)
                                foreach (var warning in aiResult.Warnings)
                                    LogList.Items.Insert(0, $"{item.FileName}: {warning}");
                            ReportAnalysisProgress(aiProcessed, aiTargets.Length, 0.9, $"{item.GracoCode} · 결과 반영");
                            MsdsAiResultFiles.Save(item.FullPath, aiResult);
                            SetAnalysisResult(item, aiResult);
                            if (ReferenceEquals(FilesGrid.SelectedItem, item)) ShowExtractedFields(item);
                            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: AI 추출 {aiResult.Fields.Count}필드, 성분 {aiResult.Ingredients.Count}건 (검증 필요)");
                        }
                        catch (OperationCanceledException) when (_analysisCts?.IsCancellationRequested == true)
                        {
                            item.Status = "중지됨";
                            break;
                        }
                        catch (Exception ex)
                        {
                            item.Status = "분석완료";
                            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: AI 분석 오류 - {ex.Message}");
                        }
                        aiProcessed++;
                        ReportAnalysisProgress(aiProcessed, aiTargets.Length);
                        FilesGrid.Items.Refresh();
                    }
                    LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  AI PDF 분석 종료");
                    PublishStatus(_analysisCts?.IsCancellationRequested == true ? "MSDS 분석 중지됨" : "MSDS 분석 처리 종료");
                }
                finally
                {
                    FinishCancelledAnalysis();
                    SaveAutomaticAnalysisText();
                    SetAnalysisUi(false);
                    _analysisCts?.Dispose();
                    _analysisCts = null;
                    StopAnalysisButton.IsEnabled = true;
                }
                return;
            }

            // 3: C#에서 PDF 전체 텍스트를 추출한 뒤 AI에 텍스트만 전달한다.
            if (analysisRule == "3")
            {
                string apiKey, model;
                try
                {
                    apiKey = GetAiSetting("MSDS_API_KEY");
                    model = GetSelectedAiModel();
                }
                catch (Exception ex)
                {
                    QhsErrorDialog.Show("AI 설정 조회 오류: " + ex.Message, "분석 중단", screen: "MSDS 등록");
                    return;
                }

                if (!PrepareNewAnalysis()) return;
                _analysisCts = new CancellationTokenSource();
                SetAnalysisUi(true);
                var targetsHybrid = _files.ToArray();
                int processedHybrid = 0;
                ReportAnalysisProgress(0, targetsHybrid.Length);
                LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  C# + AI 전체 텍스트 분석 시작 ({targetsHybrid.Length}건, {model})");
                try
                {
                    foreach (var item in targetsHybrid)
                    {
                        if (_analysisCts!.IsCancellationRequested) break;
                        item.Status = "분석 중";
                        item.AnalysisStarted = DateTime.Now; item.AnalysisModel = model;
                        FilesGrid.Items.Refresh();
                        try
                        {
                            ReportAnalysisProgress(processedHybrid, targetsHybrid.Length, 0, $"{item.GracoCode} · PDF 텍스트 읽기");
                            var extracted = await _textExtractor.ExtractAsync(item.FullPath, _analysisCts.Token);
                            if (!extracted.HasExtractableText)
                                throw new InvalidOperationException("PDF에 추출 가능한 텍스트가 없습니다. (OCR 미지원)");
                            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: {extracted.PageCount}페이지, 텍스트 {extracted.FullText.Length:N0}자 → AI 전달");
                            ReportAnalysisProgress(processedHybrid, targetsHybrid.Length, 0.1, $"{item.GracoCode} · AI 원추출");
                            LogAnalysis(item, "PDF에서 읽은 텍스트로 AI 원추출을 시작합니다.");
                            var analyzer = new MsdsAiPdfAnalyzer(apiKey, model, message =>
                            {
                                LogAnalysis(item, message);
                                ReportAnalysisProgress(processedHybrid, targetsHybrid.Length, 0.1, $"{item.GracoCode} · {message}");
                            });
                            var aiResult = verbatim
                                ? await MsdsVerbatimExtractor.AnalyzeAsync(analyzer, item.FullPath, extracted, true, _analysisCts.Token)
                                : await analyzer.AnalyzeTextAsync(item.FullPath, extracted.FullText, _analysisCts.Token);
                            InitializeUnifiedMemory(item, aiResult);
                            ReportAnalysisProgress(processedHybrid, targetsHybrid.Length, 0.4, $"{item.GracoCode} · AI 원추출 완료");
                            LogAnalysis(item, "AI 원추출 완료. 분석 결과를 검토합니다.");
                            if (!verbatim && EnableAiLearning && CanApplyAiLearning())
                            {
                                ApplySameDocumentLearning(item, aiResult);
                                await ApplySimilarDocumentLearningAsync(item, aiResult, _analysisCts!.Token);
                            }
                            await ApplyNaturalInstructionsAsync(item, apiKey, model, _analysisCts!.Token,
                                (started, total, field) => ReportAnalysisProgress(processedHybrid, targetsHybrid.Length,
                                    0.4 + 0.5 * started / total,
                                    $"{item.GracoCode} · 교정 {started + 1}/{total} · {field}"), ghsOnly: verbatim);
                            if (verbatim)
                                foreach (var warning in aiResult.Warnings)
                                    LogList.Items.Insert(0, $"{item.FileName}: {warning}");
                            ReportAnalysisProgress(processedHybrid, targetsHybrid.Length, 0.9, $"{item.GracoCode} · 결과 반영");
                            MsdsAiResultFiles.Save(item.FullPath, aiResult);
                            SetAnalysisResult(item, aiResult);
                            if (ReferenceEquals(FilesGrid.SelectedItem, item)) ShowExtractedFields(item);
                            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: 하이브리드 추출 {aiResult.Fields.Count}필드, 성분 {aiResult.Ingredients.Count}건 (검증 필요)");
                        }
                        catch (OperationCanceledException) when (_analysisCts?.IsCancellationRequested == true)
                        {
                            item.Status = "중지됨";
                            break;
                        }
                        catch (Exception ex)
                        {
                            item.Status = "분석오류";
                            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: 하이브리드 분석 오류 - {ex.Message}");
                        }
                        processedHybrid++;
                        ReportAnalysisProgress(processedHybrid, targetsHybrid.Length);
                        FilesGrid.Items.Refresh();
                    }
                    LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  C# + AI 전체 텍스트 분석 종료");
                    PublishStatus(_analysisCts?.IsCancellationRequested == true ? "MSDS 분석 중지됨" : "MSDS 분석 처리 종료");
                }
                finally
                {
                    FinishCancelledAnalysis();
                    SaveAutomaticAnalysisText();
                    SetAnalysisUi(false);
                    _analysisCts?.Dispose();
                    _analysisCts = null;
                    StopAnalysisButton.IsEnabled = true;
                }
                return;
            }

            // 2: 기존 C# 분석 경로를 변경하지 않는다.
            // JSON 오류 시 기존 분석 결과를 변경하지 않는다.
            MsdsRuleSet rules;
            try { rules = MsdsRuleLoader.Load(); }
            catch (Exception ex)
            {
                QhsErrorDialog.Show("파싱 규칙 오류: " + ex.Message, "JSON 규칙 확인", screen: "MSDS 등록");
                return;
            }
            if (!PrepareNewAnalysis()) return;
            _analysisCts = new CancellationTokenSource();
            SetAnalysisUi(true);
            var targets = _files.ToArray();
            int processed = 0;
            ReportAnalysisProgress(0, targets.Length);
            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  PDF 텍스트 추출 시작 ({targets.Length}건)");
            try
            {
                foreach (var item in targets)
                {
                    if (_analysisCts!.IsCancellationRequested) break;
                    item.Status = "분석 중";
                        item.AnalysisStarted = DateTime.Now; item.AnalysisModel = "C# Local";
                    FilesGrid.Items.Refresh();
                    try
                    {
                        ReportAnalysisProgress(processed, targets.Length, 0, $"{item.GracoCode} · PDF 텍스트 읽기");
                        var result = await _textExtractor.ExtractAsync(item.FullPath, _analysisCts!.Token);
                        ReportAnalysisProgress(processed, targets.Length, 0.4, $"{item.GracoCode} · C# 항목 추출");
                        var parsed = _fieldParser.Parse(result, rules);
                        InitializeUnifiedMemory(item, parsed);
                        ReportAnalysisProgress(processed, targets.Length, 0.9, $"{item.GracoCode} · 결과 반영");
                        MsdsTempFiles.Save(item.FullPath, result, parsed);
                        SetAnalysisResult(item, parsed);
                        if (ReferenceEquals(FilesGrid.SelectedItem, item)) ShowExtractedFields(item);
                        if (result.HasExtractableText)
                            LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: 후보 필드 {parsed.Fields.Count(f => f.Value != null)}건, CAS {parsed.Ingredients.Count}건 (원문 확인 필요)");
                        string detail = result.HasExtractableText
                            ? $"{result.PageCount}페이지, 텍스트 {result.FullText.Length:N0}자"
                            : $"{result.PageCount}페이지, 텍스트 없음 (수동 입력 대상)";
                        LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: {detail}");
                    }
                    catch (OperationCanceledException) when (_analysisCts?.IsCancellationRequested == true)
                    {
                        item.Status = "중지됨";
                        break;
                    }
                    catch (Exception ex)
                    {
                        item.Status = "분석완료";
                        LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  {item.FileName}: 오류 - {ex.Message}");
                    }
                    processed++;
                    ReportAnalysisProgress(processed, targets.Length);
                    FilesGrid.Items.Refresh();
                }
                LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  PDF 텍스트 추출 종료");
                PublishStatus(_analysisCts?.IsCancellationRequested == true ? "MSDS 분석 중지됨" : "MSDS 분석 처리 종료");
            }
            finally
            {
                FinishCancelledAnalysis();
                SaveAutomaticAnalysisText();
                SetAnalysisUi(false);
                _analysisCts?.Dispose();
                _analysisCts = null;
                StopAnalysisButton.IsEnabled = true;
            }
        }

        // 파일별 추출 결과를 표시한다. DB 저장이나 자동 검증은 수행하지 않는다.
        private void ClearAdditionalFields()
        {
            foreach (var box in new[] { GracoCodeBox, RevisionDateBox, RevisionNumberBox,
                PhoneBox, AddressBox, UnNumberBox, HazardCodesBox, AutoIgnitionBox,
                VaporPressureBox, LelBox, UelBox, FlashPointBox,
                CorrosivityBox, PersonalProtectionBox, MolecularFormulaBox, PhysicalStateBox, HazardousGoodsBox, ReactivityBox }) box.Clear();
        }

        private static string ExtractMoelNumber(PdfItem item)
        {
            return item.Parsed?.Fields.FirstOrDefault(f => f.FieldKey == "msds_moel_submission_no")?.Value ?? "";
        }

        private MsdsAiCorrectionWindow? _correctionWindow;
        private int _correctionLoadVersion;

        private void RawConcentrationVisibility_Changed(object sender, RoutedEventArgs e)
        {
            RawConcentrationColumn.Visibility =
                sender is System.Windows.Controls.CheckBox { IsChecked: true } ? Visibility.Visible : Visibility.Collapsed;
        }

        private async void AiCorrection_Click(object sender, RoutedEventArgs e)
        {
            if (_isAnalyzing || _isSavingDb || _displayedItem?.Parsed == null) return;
            if (!CanRegister())
            {
                PublishStatus("항목값 검색 접근 제한: 프로그램 사용권한이 없습니다.");
                return;
            }
            if (_correctionWindow != null)
            {
                if (_correctionWindow.WindowState == WindowState.Minimized)
                    _correctionWindow.WindowState = WindowState.Normal;
                _correctionWindow.Activate();
                return;
            }

            var window = new MsdsAiCorrectionWindow(() => !_isAnalyzing && !_isSavingDb && CanRegister())
            {
                Owner = Window.GetWindow(this)
            };
            _correctionWindow = window;
            window.Closed += (_, _) => _correctionWindow = null;
            window.Show();
            await RefreshCorrectionDocumentAsync();
        }

        private async Task RefreshCorrectionDocumentAsync()
        {
            if (_correctionWindow is not { } window) return;
            var version = ++_correctionLoadVersion;
            var item = _displayedItem;
            var analysis = item?.Parsed;
            string title = item == null ? "선택된 PDF 없음" : $"{item.GracoCode} · {item.FileName}";
            window.ApplyChanges = null;
            window.SetDocument(title, item?.FullPath ?? "");
            if (item == null || analysis == null) return;

            bool IsCurrent() => version == _correctionLoadVersion && ReferenceEquals(window, _correctionWindow)
                && ReferenceEquals(item, _displayedItem) && ReferenceEquals(analysis, item.Parsed);
            try
            {
                var pdfText = await _textExtractor.ExtractAsync(item.FullPath);
                if (!IsCurrent()) return;
                var values = CaptureFields();
                var rows = CaptureIngredients();
                foreach (var row in rows.Where(r => rows.Count(x => x.CasNumber.Trim() == r.CasNumber.Trim()) == 1))
                    foreach (var field in MsdsIngredientLearningKey.Fields)
                    {
                        var key = MsdsIngredientLearningKey.Key(row.CasNumber, field);
                        if (MsdsIngredientLearningKey.Parse(key, out _, out _)) values[key] = MsdsIngredientLearningKey.Get(row, field) ?? "";
                    }
                window.SetDocument(title, item.FullPath, pdfText, analysis, values, BuildOriginalAiSnapshot(item));
                window.ApplyChanges = changes => IsCurrent() && ApplyCorrectionChanges(item, changes);
            }
            catch (Exception ex)
            {
                if (!IsCurrent()) return;
                window.SetDocument($"{title} — 원문 읽기 실패: {ex.Message}");
                PublishStatus("항목값 검색 실행 실패: " + ex.Message);
            }
        }

        private bool ApplyCorrectionChanges(PdfItem item, IReadOnlyDictionary<string, string> changes)
        {
            if (!ReferenceEquals(item, _displayedItem) || _isAnalyzing || _isSavingDb || !CanRegister()) return false;
            IngredientsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            IngredientsGrid.CommitEdit(DataGridEditingUnit.Row, true);
            var rows = CaptureIngredients();
            _loadingFields = true;
            try
            {
                foreach (var entry in changes)
                    if (FindName(entry.Key) is System.Windows.Controls.TextBox box)
                        box.Text = entry.Value;
                    else if (MsdsIngredientLearningKey.Parse(entry.Key, out var cas, out var field))
                    {
                        var matches = rows.Where(r => r.CasNumber.Trim() == cas).ToList();
                        if (matches.Count == 1) MsdsIngredientLearningKey.Set(matches[0], field, entry.Value);
                    }
                IngredientsGrid.ItemsSource = rows;
            }
            finally { _loadingFields = false; }
            foreach (var key in changes.Keys) item.Pending.Remove(key);
            MarkDirty();
            PublishStatus($"항목값 {changes.Count}개 항목 적용: {item.FileName} (DB 저장 전)");
            return true;
        }

        private bool ConfirmCorrectionDocumentChange(out bool saved)
        {
            saved = false;
            return _correctionWindow == null || _displayedItem is not { } item ||
                _correctionWindow.ConfirmDocumentChange(changes =>
                {
                    if (!ApplyCorrectionChanges(item, changes)) return false;
                    SaveDisplayed();
                    return !item.Dirty;
                }, out saved);
        }

        private void ShowExtractedFields(PdfItem item)
        {
            _loadingFields = true;
            string Get(string key) => item.Parsed?.Fields.FirstOrDefault(f => f.FieldKey == key)?.Value ?? "";
            ProductNameBox.Text = Get("msds_product_name");
            SupplierNameBox.Text = Get("msds_supplier_name");
            GracoCodeBox.Text = MsdsDbRegistration.GracoCode(item.FileName);
            RevisionDateBox.Text = Get("msds_revision_date");
            RevisionNumberBox.Text = Get("msds_revision_number");
            MoelSubmissionBox.Text = ExtractMoelNumber(item);
            PhoneBox.Text = Get("msds_supplier_phone");
            AddressBox.Text = Get("msds_supplier_address");
            UnNumberBox.Text = Get("msds_un_number");
            HazardCodesBox.Text = Get("msds_hazard_codes");
            GhsPictogramBox.Text = item.Unified.Basic(MsdsNaturalInstructionEngine.GhsField)?.FinalValue ?? "";
            AutoIgnitionBox.Text = Get("msds_autoignition");
            VaporPressureBox.Text = Get("msds_vapor_pressure");
            LelBox.Text = Get("msds_lel");
            UelBox.Text = Get("msds_uel");
            FlashPointBox.Text = Get("msds_flash_point");
            CorrosivityBox.Text = Get("msds_corrosive_flag");
            PersonalProtectionBox.Text = Get("msds_ppe");
            MolecularFormulaBox.Text = Get("msds_molecular_formula");
            PhysicalStateBox.Text = Get("msds_physical_state");
            HazardousGoodsBox.Text = Get("msds_hazardous_goods_class");
            ToxicityBox.Text = Get("msds_toxicity");
            ReactivityBox.Text = Get("msds_reactivity");

            foreach (var row in item.Unified.Basics)
                if (FindName(row.FieldCode) is System.Windows.Controls.TextBox box) box.Text = row.FinalValue;
            if (item.Parsed != null)
            {
                try
                {
                    item.RegistrationKind = MsdsDbRegistration.GetRegistrationStatus(item.MaterialType,
                        MsdsDbRegistration.GracoCode(item.FileName), RevisionNumberBox.Text, RevisionDateBox.Text);
                    FilesGrid.Items.Refresh();
                }
                catch (Exception ex)
                {
                    item.RegistrationKind = "확인필요";
                    PublishStatus("등록 구분 확인 실패: " + ex.Message);
                }
            }
            IngredientsGrid.ItemsSource = UnifiedIngredientEdits(item);
            _loadingFields = false;
            LoadCasReferences();
            SaveCurrentButton.IsEnabled = !_isAnalyzing && item.Parsed != null;
            AiCorrectionButton.IsEnabled = !_isAnalyzing && item.Parsed != null && CanRegister();
            UpdateActionButtons();
        }

        private static string FriendlyFieldName(string key) => key switch
        {
            "ProductNameBox" or "msds_product_name" => "제품명",
            "SupplierNameBox" or "msds_supplier_name" => "공급업체",
            "GracoCodeBox" => "Graco Code(검토값)",
            "RevisionDateBox" or "msds_revision_date" => "개정일",
            "RevisionNumberBox" or "msds_revision_number" => "개정번호",
            "PhoneBox" or "msds_supplier_phone" => "공급업체 전화번호",
            "AddressBox" or "msds_supplier_address" => "공급업체 주소",
            "UnNumberBox" or "msds_un_number" => "UN 번호",
            "HazardCodesBox" or "msds_hazard_codes" => "유해·위험 문구",
            "AutoIgnitionBox" or "msds_autoignition" => "자연발화온도",
            "VaporPressureBox" or "msds_vapor_pressure" => "증기압",
            "LelBox" or "msds_lel" => "폭발하한(LEL)",
            "UelBox" or "msds_uel" => "폭발상한(UEL)",
            "FlashPointBox" or "msds_flash_point" => "인화점",
            "CorrosivityBox" or "msds_corrosive_flag" => "부식성·자극성",
            "PersonalProtectionBox" or "msds_ppe" => "개인보호구",
            "MoelSubmissionBox" or "msds_moel_submission_no" => "노동부 제출번호",
            "MolecularFormulaBox" or "msds_molecular_formula" => "분자식",
            "PhysicalStateBox" or "msds_physical_state" => "물리적 상태",
            "HazardousGoodsBox" or "msds_hazardous_goods_class" => "위험물 분류",
            "ToxicityBox" or "msds_toxicity" => "독성치",
            "ReactivityBox" or "msds_reactivity" => "반응성",
            _ => key
        };

        private static string[] ParseFriendlyLog(string raw)
        {
            var time = "";
            var message = raw.Trim();
            if (message.Length >= 8 && TimeSpan.TryParse(message.Substring(0, 8), out _))
            { time = message.Substring(0, 8); message = message.Substring(8).Trim(); }
            var file = "전체 작업";
            var separator = message.IndexOf(": ", StringComparison.Ordinal);
            if (separator > 0 && message.Substring(0, separator).Contains(".pdf", StringComparison.OrdinalIgnoreCase))
            { file = message.Substring(0, separator); message = message.Substring(separator + 2).Trim(); }
            string stage = "작업 기록", result = "안내";
            if (message.Contains("교정", StringComparison.OrdinalIgnoreCase) || message.Contains("학습", StringComparison.OrdinalIgnoreCase)) stage = "교정학습";
            else if (message.Contains("AI", StringComparison.OrdinalIgnoreCase) || message.Contains("하이브리드")) stage = "AI 분석";
            else if (message.Contains("텍스트") || message.Contains("페이지")) stage = "PDF 읽기";
            else if (message.Contains("성분") || message.Contains("CAS")) stage = "구성성분 분석";
            else if (message.Contains("PDF") || message.Contains("목록")) stage = "파일 관리";
            if (message.Contains("재시도") || message.Contains("다시 요청")) result = "재시도";
            else if (message.Contains("실패") || message.Contains("오류")) result = "실패";
            else if (message.Contains("중지") || message.Contains("취소")) result = "중지/취소";
            else if (message.Contains("기다리는 중")) result = "응답 대기";
            else if (message.Contains("시작")) result = "시작";
            else if (message.Contains("반영") || message.Contains("적용")) result = "적용";
            else if (message.Contains("종료") || message.Contains("완료") || message.Contains("추출") || message.Contains("전달")) result = "성공";
            else if (message.Contains("제외") || message.Contains("건너")) result = "건너뜀";
            message = message.Replace("(검증 필요)", "(원문 확인 필요)").Replace("S03 학습", "유사 문서(S03) 교정학습")
                .Replace("S01~S06 유사 PDF 학습", "유사 문서 교정학습").Replace("AI 추출", "AI 분석으로 추출한 항목")
                .Replace("하이브리드 추출", "PDF 텍스트 및 AI 분석으로 추출한 항목");
            return new[] { time, file, stage, result, message };
        }

        private void SaveAutomaticAnalysisText()
        {
            try
            {
                var analyzed = _files.Where(v => v.Parsed != null).ToList();
                if (analyzed.Count == 0) return;
                var file = $"QCS_MSDS_Analysis_AUTO_{DateTime.Now:yyyyMMdd_HHmmss_fffffff}.txt";
                var text = new StringBuilder();
                text.AppendLine("QCS MSDS 분석결과 (검토용 스냅샷)");
                foreach (var item in analyzed)
                {
                    text.AppendLine($"\n파일명: {item.FileName} | 구분: {item.MaterialType} | 모델: {item.AnalysisModel}");
                    foreach (var row in item.Unified.Rows)
                    {
                        text.AppendLine($"[{row.Category}] {row.Order} {row.CasNumber} {row.IngredientName} {row.FieldCode} {row.FieldName}");
                        text.AppendLine($"  ValueAi: {row.ValueAi}\n  ValueCorrection: {row.ValueCorrection}\n  ValueMod: {row.ValueMod}\n  FinalValue: {row.FinalValue}");
                        text.AppendLine($"  AI적용: {(row.AiApplied ? "Y" : "N")} | 지침: {row.LearningNo} | 검증: {row.Verification} | 페이지: {row.SourcePage} | 근거: {row.SourceEvidence}");
                    }
                }
                text.AppendLine("\n[처리 로그]");
                foreach (var entry in LogList.Items.Cast<object>().Reverse()) text.AppendLine(entry?.ToString());
                string output = text.ToString();
                string secret = "";
                try { secret = GetAiSetting("MSDS_API_KEY"); } catch { }
                if (!string.IsNullOrEmpty(secret)) output = output.Replace(secret, "[REDACTED]", StringComparison.Ordinal);
                var (path, _) = QcsExportPaths.Save("AI_ANALYSIS_RESULTS", file,
                    destination => System.IO.File.WriteAllText(destination, output, new UTF8Encoding(true)));
                LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  분석 결과 TXT 저장 완료: {System.IO.Path.GetFileName(path)}");
            }
            catch (Exception ex)
            {
                LogList.Items.Insert(0, $"{DateTime.Now:HH:mm:ss}  분석 결과 TXT 저장 실패: {ex.GetType().Name}");
            }
        }

        private MsdsAnalysisReviewWindow? _analysisReview;
        private bool _reviewRefreshPending;
        private int _reviewVersion;
        private (PdfItem Item, string Type, string Code, string CasNumbers) _reviewKey;
        private Task<MsdsAnalysisReviewWindow.Comparison>? _reviewLookup;
        internal void CloseAnalysisReview()
        {
            _analysisReview?.Close();
            _correctionWindow?.Close();
        }
        private void QueueAnalysisReviewRefresh()
        {
            if (_analysisReview == null || _reviewRefreshPending) return;
            _reviewRefreshPending = true;
            _reviewVersion++;
            Dispatcher.BeginInvoke(new Action(() => { _reviewRefreshPending=false; RefreshAnalysisReview(); }), System.Windows.Threading.DispatcherPriority.Background);
        }
        private async void RefreshAnalysisReview()
        {
            var window = _analysisReview;
            if (window == null) return;
            int request = ++_reviewVersion;
            var item = _displayedItem;
            if (_isAnalyzing || item?.Parsed == null)
            {
                window.SetComparison(null, null);
                window.SetData(null, notice: _isAnalyzing ? "분석 진행 중입니다." : "분석 완료된 PDF를 선택하세요.");
                return;
            }

            bool Current() => request == _reviewVersion && ReferenceEquals(window, _analysisReview)
                && ReferenceEquals(item, _displayedItem) && !_isAnalyzing;
            try
            {
                // Read WPF controls only on the dispatcher. Edits may arrive while the lookup is in flight.
                var snapshot = item.Unified.CopyForReview();
                foreach (var field in CaptureFields()) snapshot.SaveBasic(field.Key, field.Value);
                string code = item.GracoCode, type = item.MaterialType;
                UpdateUnifiedIngredients(snapshot, code, CaptureIngredients());
                var numbers = snapshot.Rows.Where(r => r.Order.HasValue)
                    .Select(r => MsdsStoredAnalysisReader.CasKey(r.CasNumber))
                    .Where(n => n.Length != 0).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToArray();
                var key = (item, type, code, string.Join("\u001f", numbers));
                if (_reviewLookup == null || _reviewKey != key)
                {
                    _reviewKey = key;
                    window.SetComparison(item, null);
                    window.ShowLoading();
                    _reviewLookup = Task.Run(() => ReadReviewComparison(type, code, numbers));
                }

                var comparison = await _reviewLookup;
                if (!Current()) return;
                window.SetComparison(item, comparison);
                window.ApplyDraft = edits => ApplyReviewDraft(item, edits);
                window.SearchValue = (row, value) => SearchReviewValueAsync(item, row, value);
                window.SetData(snapshot, code + " / " + item.FileName, materialType: type,
                    analysisTime: item.AnalysisFinished?.ToString("yyyy-MM-dd HH:mm:ss") ?? "", gracoCode: code);
            }
            catch (Exception ex)
            {
                if (!Current()) return;
                _reviewLookup = null;
                window.SetComparison(item, null);
                window.SetData(null, notice: "분석결과 조회 실패: " + ex.Message);
            }
        }

        private static MsdsAnalysisReviewWindow.Comparison ReadReviewComparison(string type, string code, string[] numbers)
        {
            // The previous MSDS and rule names belong to the same module. Do not attach the other five DBs.
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var (prior, names) = DatabaseManager.ExecuteWithRetry(() =>
            {
                var settings = new SqliteConnectionStringBuilder(DatabaseManager.GetConnectionString("msds"))
                    { Mode = SqliteOpenMode.ReadOnly };
                using var db = new SqliteConnection(settings.ToString());
                db.Open();
                return (MsdsStoredAnalysisReader.ReadPrior(db, type, code), MsdsStoredAnalysisReader.ReadRuleNames(db));
            });
            long msdsMs = timer.ElapsedMilliseconds;
            Dictionary<string, Dictionary<string, List<string>>> references;
            string warning = "";
            try { references = ReadCasReferences(numbers); }
            catch (SqliteException ex)
            {
                references = new();
                warning = "참조자료 조회 실패: " + ex.Message;
            }
            System.Diagnostics.Debug.WriteLine($"[MSDS 등록 분석결과] 직전 자료·지침 {msdsMs}ms, CAS {numbers.Length}건 {timer.ElapsedMilliseconds - msdsMs}ms");
            return new(prior, names, references, warning);
        }

        private bool ApplyReviewDraft(PdfItem item, IReadOnlyList<(MsdsUnifiedMemory.Row Row, string Value)> edits)
        {
            if (!ReferenceEquals(item, _displayedItem) || _isAnalyzing || _isSavingDb || !CanRegister()) return false;
            IngredientsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
            IngredientsGrid.CommitEdit(DataGridEditingUnit.Row, true);
            var rows = CaptureIngredients();
            var fields = new Dictionary<string, string>();
            foreach (var (source, value) in edits)
            {
                if (source.Order is not int order)
                {
                    if (FindName(source.FieldCode) is not System.Windows.Controls.TextBox) return false;
                    fields[source.FieldCode] = value;
                    continue;
                }
                var matches = rows.Where(row => row.Index == order && row.CasNumber == source.CasNumber
                    && row.Name == source.IngredientName).ToArray();
                if (matches.Length != 1) return false;
                var row = matches[0];
                switch (source.FieldCode)
                {
                    case "content_raw": row.ConcentrationRaw = value; break;
                    case "twa": row.Twa = value; break;
                    case "stel": row.Stel = value; break;
                    case "oral_ld50": row.OralLd50 = value; break;
                    case "dermal_ld50": row.DermalLd50 = value; break;
                    case "inhalation_lc50": row.InhalationLc50 = value; break;
                    default: return false;
                }
            }

            _loadingFields = true;
            try
            {
                foreach (var field in fields)
                {
                    ((System.Windows.Controls.TextBox)FindName(field.Key)).Text = field.Value;
                    item.Pending.Remove(field.Key);
                }
                IngredientsGrid.ItemsSource = rows;
                foreach (var (source, _) in edits.Where(edit => edit.Row.Order.HasValue))
                {
                    string property = ReviewIngredientProperty(source.FieldCode);
                    if (property.Length > 0)
                        item.Pending.Remove(MsdsIngredientLearningKey.Key(source.CasNumber, property));
                }
            }
            finally { _loadingFields = false; }
            MarkDirty();
            return true;
        }

        private static string ReviewIngredientProperty(string code) => code switch
        {
            "content_raw" => "ConcentrationRaw",
            "twa" => "Twa", "stel" => "Stel", "oral_ld50" => "OralLd50",
            "dermal_ld50" => "DermalLd50", "inhalation_lc50" => "InhalationLc50",
            _ => ""
        };

        private async Task<string?> SearchReviewValueAsync(PdfItem item, MsdsUnifiedMemory.Row row, string value)
        {
            if (_analysisReview == null || item.Parsed is not { } analysis || !ReferenceEquals(item, _displayedItem)) return null;
            var owner = _analysisReview;
            var text = await _textExtractor.ExtractAsync(item.FullPath);
            if (!ReferenceEquals(owner, _analysisReview) || !ReferenceEquals(item, _displayedItem) ||
                !ReferenceEquals(analysis, item.Parsed)) return null;

            string key = row.Order.HasValue ? MsdsIngredientLearningKey.Key(row.CasNumber,
                ReviewIngredientProperty(row.FieldCode)) : row.FieldCode;
            var search = new MsdsAiCorrectionWindow(() => !_isAnalyzing && !_isSavingDb && CanRegister()) { Owner = owner };
            string? selected = null;
            search.SingleValueSelected = result => selected = result;
            search.SetDocument($"{item.GracoCode} · {row.IngredientName} {row.CasNumber}", item.FullPath, text,
                analysis, new Dictionary<string, string> { [key] = value }, BuildOriginalAiSnapshot(item));
            search.ShowDialog();
            return selected;
        }

        private void ExportAnalysis_Click(object sender, RoutedEventArgs e)
        {
            if (_analysisReview != null)
            {
                if (_analysisReview.WindowState == WindowState.Minimized) _analysisReview.WindowState = WindowState.Normal;
                _analysisReview.Activate();
                // A second explicit request can retry a failed reference lookup.
                if (_reviewLookup is { IsCompletedSuccessfully: true } && _reviewLookup.Result.ReferenceWarning.Length > 0)
                    _reviewLookup = null;
                QueueAnalysisReviewRefresh();
                return;
            }
            if (_isAnalyzing || _displayedItem?.Parsed == null) { PublishStatus("분석 완료된 PDF를 선택하세요."); return; }
            var window = new MsdsAnalysisReviewWindow(ExportReviewAnalysis)
                { Owner = Window.GetWindow(this) };
            _analysisReview = window;
            window.BeforeExport = RefreshAnalysisReview;
            window.SaveCurrent = () => SaveCurrentButton.IsEnabled && SaveDisplayed();
            window.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_analysisReview, window)) return;
                _analysisReview = null;
                _reviewVersion++;
                _reviewLookup = null;
                _reviewKey = default;
            };
            window.Show();
            QueueAnalysisReviewRefresh();
        }

        private void ExportReviewAnalysis(bool all, bool jsonOutput)
        {
            if (_isAnalyzing || !_files.Any(v => v.Parsed != null)) return;
            if (!IngredientsGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Cell, true) ||
                !IngredientsGrid.CommitEdit(System.Windows.Controls.DataGridEditingUnit.Row, true))
            { PublishStatus("편집 중인 성분값을 확인해 주세요."); return; }
            try
            {
                var current = _displayedItem;
                if (!all && current?.Parsed == null) return;
                string code = all ? "ALL" : MsdsAnalysisReviewWindow.ExportCode(current!.GracoCode);
                string extension = jsonOutput ? "json" : "xlsx";
                var file = $"QCS_MSDS_Analysis_{code}_{DateTime.Now:yyyyMMdd_HHmmss_fffffff}.{extension}";
                // Export the same 16-column rows used in memory; no separate report data store.
                var analyzed = _files.Where(v => v.Parsed != null && (all || ReferenceEquals(v, current))).ToList();
                var excelRows = new List<string[]>
                {
                    new[] { "MSDS ID", "구분", "구성성분 순번", "CAS No.", "성분명", "항목코드", "항목명",
                        "AI 최초", "AI 교정", "사용자 수정", "최종", "AI교정학습No", "AI적용",
                        "검증상태", "원문페이지", "원문근거" }
                };
                foreach (var item in analyzed)
                {
                    // Reflect unsaved edits on the active screen without changing the confirmed state.
                    if (ReferenceEquals(item, _displayedItem))
                    {
                        foreach (var field in CaptureFields()) item.Unified.SaveBasic(field.Key, field.Value);
                        UpdateUnifiedIngredients(item, CaptureIngredients());
                    }
                    foreach (var row in item.Unified.Rows)
                        excelRows.Add(new[]
                        {
                            row.MsdsId, row.Category, row.Order?.ToString() ?? "", row.CasNumber,
                            row.IngredientName, row.FieldCode, row.FieldName, row.ValueAi,
                            row.ValueCorrection ?? "", row.ValueMod ?? "", row.FinalValue,
                            row.LearningNo, row.AiApplied ? "Y" : "N", row.Verification,
                            row.SourcePage?.ToString() ?? "", row.SourceEvidence
                        });
                }
                var logRows = new List<string[]> { new[] { "기록시간", "MSDS 파일명", "처리 단계", "처리 결과", "상세 내용" } };
                foreach (var item in analyzed)
                {
                    var duration = item.AnalysisStarted.HasValue && item.AnalysisFinished.HasValue
                        ? (item.AnalysisFinished.Value - item.AnalysisStarted.Value).TotalSeconds.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)
                        : "";
                    logRows.Add(new[] { item.AnalysisFinished?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                        item.FileName, "AI 분석 요약", item.AnalysisStatus,
                        $"모델: {item.AnalysisModel}; 시작: {item.AnalysisStarted:yyyy-MM-dd HH:mm:ss}; 종료: {item.AnalysisFinished:yyyy-MM-dd HH:mm:ss}; 소요시간: {duration}초; 구성성분: {item.Parsed?.Ingredients.Count ?? 0}건; 교정학습 적용: {item.Unified.Rows.Count(r => r.AiApplied)}건" });
                }
                foreach (var entry in LogList.Items.Cast<object>().Reverse())
                {
                    string message = entry?.ToString() ?? "";
                    if (all || message.Contains(current!.FileName, StringComparison.OrdinalIgnoreCase))
                        logRows.Add(ParseFriendlyLog(message));
                }

                // 원문 로그/필드에 API 키가 섞인 경우 Excel에도 기록하지 않는다.
                string secretKey = "";
                try { secretKey = GetAiSetting("MSDS_API_KEY") ?? ""; } catch { }
                if (!string.IsNullOrEmpty(secretKey))
                {
                    foreach (var row in excelRows.Concat(logRows))
                        for (int i = 0; i < row.Length; i++) row[i] = row[i].Replace(secretKey, "[REDACTED]", StringComparison.Ordinal);
                }
                var (outputPath, _) = QcsExportPaths.Save("AI_ANALYSIS_RESULTS", file, destination =>
                {
                    if (jsonOutput)
                    {
                        var payload = new
                        {
                            formatVersion = 1,
                            exportedAt = DateTimeOffset.Now.ToString("O"),
                            analysisColumns = excelRows[0],
                            analysisRows = excelRows.Skip(1).ToArray(),
                            logColumns = logRows[0],
                            logRows = logRows.Skip(1).ToArray()
                        };
                        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
                        System.IO.File.WriteAllText(destination, json, new UTF8Encoding(false));
                    }
                    else
                    {
                        var reportRows = new List<string[]> { new[] { "MSDS ID", "구분", "순번", "CAS No.", "성분명", "항목", "최초 추출값", "AI 교정값", "사용자 수정값", "최종값" } };
                        reportRows.AddRange(excelRows.Skip(1).Select(row => new[] { row[0], row[1], row[2], row[3], row[4], row[6], row[7], row[8], row[9], row[10] }));
                        MsdsAnalysisExcelWriter.SaveSheets(destination, new (string Name, IReadOnlyList<string[]> Rows)[] { ("분석결과", reportRows) });
                    }
                });
                PublishStatus("분석결과 저장 완료: " + outputPath);
                if (!jsonOutput)
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(outputPath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                PublishStatus("분석결과 출력 실패: " + ex.Message);
                QhsErrorDialog.Show(ex.Message, "분석결과 출력", screen: "MSDS 등록");
            }
        }

        private void UpdateCount()
        {
            FileCountText.Text = $"등록된 파일 {_files.Count}건";
            StartAnalysisButton.IsEnabled = _files.Count > 0 && !_isAnalyzing;
            UpdateNavigation();
            UpdateActionButtons();
        }
    }
}
