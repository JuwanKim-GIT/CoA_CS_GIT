using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using ComboBox = System.Windows.Controls.ComboBox;
using Binding = System.Windows.Data.Binding;
using SystemColors = System.Windows.SystemColors;
using TabControl = System.Windows.Controls.TabControl;
using TabItem = System.Windows.Controls.TabItem;
using Brushes = System.Windows.Media.Brushes;
using Color = System.Windows.Media.Color;
using SolidColorBrush = System.Windows.Media.SolidColorBrush;
using Orientation = System.Windows.Controls.Orientation;

namespace QCS;
internal sealed class MsdsAnalysisReviewWindow : Window
{
    internal Action? BeforeExport { get; set; }
    private MsdsUnifiedMemory _memory = new();
    private readonly TextBlock _heading = new() { FontSize=18, FontWeight=FontWeights.SemiBold };
    private readonly WrapPanel _info = new();
    private readonly TextBlock _notice = new() { TextWrapping=TextWrapping.Wrap, Foreground=Paint(71,85,105) };
    private Button? _export;

    internal Func<bool>? SaveCurrent { get; set; }

    internal static bool IsSaveShortcut(System.Windows.Input.KeyEventArgs e) =>
        e.Key == System.Windows.Input.Key.S &&
        System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control;
    private bool _hasData;
    private string _gracoCode = "";
    private readonly string _placementPath = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "QCS", "analysis-review-window.json");
    private sealed record Placement(double Left,double Top,double Width,double Height,bool Maximized);
    private void RestorePlacement() {
        try { var p=System.Text.Json.JsonSerializer.Deserialize<Placement>(System.IO.File.ReadAllText(_placementPath));
            if(p==null || !double.IsFinite(p.Left)||!double.IsFinite(p.Top)||!double.IsFinite(p.Width)||!double.IsFinite(p.Height)) return;
            var rect=new Rect(p.Left,p.Top,p.Width,p.Height);
            var desktop=new Rect(SystemParameters.VirtualScreenLeft,SystemParameters.VirtualScreenTop,SystemParameters.VirtualScreenWidth,SystemParameters.VirtualScreenHeight);
            rect.Intersect(desktop); if(rect.IsEmpty||rect.Width<100||rect.Height<100) return;
            WindowStartupLocation=WindowStartupLocation.Manual; Left=p.Left;Top=p.Top;Width=Math.Max(MinWidth,p.Width);Height=Math.Max(MinHeight,p.Height); if(p.Maximized) WindowState=WindowState.Maximized;
        } catch { }
    }
    private void SavePlacement() { try { var r=RestoreBounds; if(r.IsEmpty) return; System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(_placementPath)!); System.IO.File.WriteAllText(_placementPath,System.Text.Json.JsonSerializer.Serialize(new Placement(r.Left,r.Top,r.Width,r.Height,WindowState==WindowState.Maximized))); } catch { } }
    internal void SetData(MsdsUnifiedMemory? memory,string title="",string materialType="",string analysisTime="",string gracoCode="",string notice="") {
        _gracoCode = gracoCode; _hasData=memory!=null; _memory=memory??new MsdsUnifiedMemory(); _heading.Text=_hasData?title:"분석결과 없음"; _info.Children.Clear();
        void Info(string label,string? value) { var panel=new StackPanel { Margin=new Thickness(0,0,18,6) }; panel.Children.Add(new TextBlock { Text=label,Foreground=Paint(71,85,105) }); panel.Children.Add(new TextBlock { Text=Show(value),FontWeight=FontWeights.SemiBold,TextWrapping=TextWrapping.Wrap,MaxWidth=340 }); _info.Children.Add(panel); }
        if(_hasData) { Info("GracoCode",gracoCode); Info("제품명",_memory.Basic("ProductNameBox")?.FinalValue); Info("구분",materialType=="RM"?"원료 (RM)":materialType=="FG"?"제품 (FG)":materialType); Info("분석일시",analysisTime); Info("공급업체",_memory.Basic("SupplierNameBox")?.FinalValue); }
        _notice.Text=!_hasData?(notice.Length>0?notice:"분석 완료된 MSDS를 선택하세요."):"";
        _notice.Visibility=string.IsNullOrEmpty(_notice.Text)?Visibility.Collapsed:Visibility.Visible;
        if(_export!=null) _export.IsEnabled=_hasData; Refresh();
    }
    private readonly DataGrid _values = MakeGrid(), _steps = MakeGrid();
    private readonly TextBox _instruction = new() { IsReadOnly=true, TextWrapping=TextWrapping.Wrap, VerticalScrollBarVisibility=ScrollBarVisibility.Auto };
    private MsdsUnifiedMemory? _prior;
    private object? _document;
    private readonly Dictionary<(int?, string), (MsdsUnifiedMemory.Row Row, string Value)> _draft = new();
    private readonly Dictionary<object, Dictionary<(int?, string), (MsdsUnifiedMemory.Row Row, string Value)>> _draftsByDocument = new();
    private readonly HashSet<string> _collapsed = new();
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _references = new();
    internal Func<IReadOnlyList<(MsdsUnifiedMemory.Row Row, string Value)>, bool>? ApplyDraft { get; set; }
    internal Func<MsdsUnifiedMemory.Row, string, System.Threading.Tasks.Task<string?>>? SearchValue { get; set; }
    private IReadOnlyDictionary<string, string> ReadReferences(string cas)
    {
        try { return MsdsRegistrationView.ReadCasReferences(cas).ToDictionary(pair => pair.Key, pair => string.Join(Environment.NewLine, pair.Value)); }
        catch (SqliteException ex) { _status.Text = "참조자료 조회 실패: " + ex.Message; return new Dictionary<string, string>(); }
    }

    internal void SetComparison(object? document, MsdsUnifiedMemory? prior)
    {
        if (!ReferenceEquals(_document, document))
        {
            if (_document != null && _draft.Count > 0)
                _draftsByDocument[_document] = new(_draft);
            _draft.Clear();
            if (document != null && _draftsByDocument.Remove(document, out var saved))
                foreach (var pair in saved) _draft.Add(pair.Key, pair.Value);
            _collapsed.Clear();
            _references.Clear();
        }
        _document = document;
        _prior = prior;
        string? revision = prior?.Basic("RevisionNumberBox")?.FinalValue;
        _values.Columns[1].Header = string.IsNullOrWhiteSpace(revision)
            ? "직전 MSDS 최종값" : $"직전 MSDS 최종값 ({revision})";
    }
    private readonly ComboBox _filter = new() { Width=150 };
    private readonly TextBlock _total = new(), _corrected = new(), _modified = new();
    private readonly Dictionary<(string,int),string> _ruleNames = new();
    private static SolidColorBrush Paint(byte r,byte g,byte b)=>new(Color.FromRgb(r,g,b));
    private static string Show(string? value)=>string.IsNullOrWhiteSpace(value)?"—":value;
    private readonly TextBlock _status = new();
    private sealed class DisplayRow
    {
        public MsdsUnifiedMemory.Row? Source { get; init; }
        public string Item { get; init; } = "";
        public string Ai => Source?.ValueAi ?? "";
        public string Correction => Source?.ValueCorrection ?? "";
        public string Previous { get; init; } = "";
        public string User { get; set; } = "";
        public string? Group { get; init; }
        public bool Editable { get; init; }
        public bool CanApply { get; init; }
        public System.Windows.Media.Brush? Difference { get; init; }
        public Visibility ApplyVisibility => CanApply ? Visibility.Visible : Visibility.Collapsed;
        public string ItemTooltip => Item;
    }
    private sealed record StepRow(int Sequence, string Rule, int Version, string Kind, string Before, string After, string Status, string Instruction);
    private sealed class SingleLineConverter : System.Windows.Data.IValueConverter
    {
        internal static readonly SingleLineConverter Instance = new();
        public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            value is string text ? text.Replace("\r\n", " ").Replace('\r', ' ').Replace('\n', ' ') : value;
        public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
            throw new NotSupportedException();
    }
    private static DataGrid MakeGrid() => new() { AutoGenerateColumns=false, IsReadOnly=true, CanUserAddRows=false, SelectionMode=DataGridSelectionMode.Single, SelectionUnit=DataGridSelectionUnit.FullRow };
    private void Setup(DataGrid grid, params (string Header,string Path,double Width)[] columns)
    {
        grid.Style=TryFindResource("QcsGrid") as Style; 
        grid.RowHeight=30; grid.MinRowHeight=30;
        var cellStyle=new Style(typeof(DataGridCell));
        cellStyle.Setters.Add(new Setter(DataGridCell.BackgroundProperty,Brushes.Transparent));
        cellStyle.Setters.Add(new Setter(DataGridCell.BorderThicknessProperty,new Thickness(0)));
        var selected=new Trigger { Property=DataGridCell.IsSelectedProperty,Value=true };
        selected.Setters.Add(new Setter(DataGridCell.BackgroundProperty,Paint(219,234,254)));
        selected.Setters.Add(new Setter(DataGridCell.ForegroundProperty,Paint(30,58,95)));
        cellStyle.Triggers.Add(selected); grid.CellStyle=cellStyle;
        grid.Resources[SystemColors.InactiveSelectionHighlightBrushKey]=Paint(219,234,254);
        grid.Resources[SystemColors.InactiveSelectionHighlightTextBrushKey]=Paint(30,58,95);
        foreach(var c in columns) {
            var style=new Style(typeof(TextBlock));
            style.Setters.Add(new Setter(TextBlock.TextWrappingProperty,TextWrapping.Wrap));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty,TextTrimming.CharacterEllipsis));
            style.Setters.Add(new Setter(TextBlock.LineStackingStrategyProperty,LineStackingStrategy.BlockLineHeight));
            style.Setters.Add(new Setter(TextBlock.LineHeightProperty,17d));
            style.Setters.Add(new Setter(TextBlock.PaddingProperty,new Thickness(8,4,8,4)));
            if(c.Path=="Correction"||c.Path=="User") style.Setters.Add(new Setter(TextBlock.ForegroundProperty,c.Path=="Correction"?Paint(37,99,235):Paint(21,128,61)));
            style.Setters.Add(new Setter(TextBlock.VerticalAlignmentProperty,VerticalAlignment.Center));
            style.Setters.Add(new Setter(FrameworkElement.ToolTipProperty,new Binding(c.Path == "Item" ? "ItemTooltip" : c.Path)));
            grid.Columns.Add(new DataGridTextColumn { Header=c.Header, Binding=new Binding(c.Path), Width=new DataGridLength(c.Width,DataGridLengthUnitType.Star), ElementStyle=style });
        }
        grid.PreviewMouseDoubleClick += (_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source) return;
            DependencyObject? cur = source;
            System.Windows.Controls.Primitives.Thumb? thumb = null;
            while (cur != null)
            {
                if (cur is System.Windows.Controls.Primitives.Thumb t) { thumb = t; break; }
                cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
            }
            if (thumb == null || thumb.Name != "PART_BottomHeaderGripper") return;
            cur = thumb;
            DataGridRow? row = null;
            while (cur != null)
            {
                if (cur is DataGridRow r) { row = r; break; }
                cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
            }
            if (row == null) return;
            row.Height = double.IsNaN(row.Height) ? grid.MinRowHeight : double.NaN;
            e.Handled = true;
        };
    }
    private Button Action(string name, Action action) { var b=new Button { Content=name, MinWidth=100, Height=34, Margin=new Thickness(4), Style=TryFindResource("QcsPrimaryButton") as Style }; b.Click+=(_,_)=>action(); return b; }
    internal MsdsAnalysisReviewWindow(MsdsUnifiedMemory memory,string title,List<string[]>? logs,Action<bool, bool>? exportAnalysis=null,string materialType="",string analysisTime="",string gracoCode="")
    {
        LoadRuleNames(); Title="QCS - MSDS 분석결과 조회"; Width=1250; Height=820; MinWidth=850; MinHeight=550; WindowStartupLocation=WindowStartupLocation.CenterOwner;
        RestorePlacement();
        PreviewKeyDown += (_, e) =>
        {
            if (SaveCurrent is not { } save || !IsSaveShortcut(e)) return;
            e.Handled = true;
            if (!e.IsRepeat && _hasData && ApplyEdits() && save())
                _status.Text = "현재 MSDS 수정값을 저장했습니다.";
        };
        Closing += (_, e) =>
        {
            CommitEdit();
            if ((_draft.Count > 0 || _draftsByDocument.Count > 0) &&
                System.Windows.MessageBox.Show(this, "등록 화면에 적용하지 않은 수정값이 있습니다. 창을 닫을까요?",
                    "분석결과 조회", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            {
                e.Cancel = true;
                return;
            }
            SavePlacement();
        };
        var root=new DockPanel { Margin=new Thickness(12) }; Content=root;
        var top=new StackPanel(); DockPanel.SetDock(top,Dock.Top); root.Children.Add(top);
        var header = new Grid { Margin = new Thickness(0,0,0,8) };
        header.ColumnDefinitions.Add(new ColumnDefinition());
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        header.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        top.Children.Add(header);
        var counts=new StackPanel { Orientation=Orientation.Horizontal,VerticalAlignment=VerticalAlignment.Center }; Grid.SetColumn(counts,1); header.Children.Add(counts);
        var identity=new StackPanel(); header.Children.Add(identity); identity.Children.Add(_heading); identity.Children.Add(_info); top.Children.Add(_notice);
        void CountCard(string label,TextBlock value,SolidColorBrush color) { var panel=new StackPanel(); panel.Children.Add(new TextBlock { Text=label }); value.FontSize=20;value.FontWeight=FontWeights.SemiBold;value.Foreground=color;panel.Children.Add(value); counts.Children.Add(new System.Windows.Controls.Border { Background=Paint(241,245,249),CornerRadius=new CornerRadius(5),Padding=new Thickness(12,6,12,6),Margin=new Thickness(0,0,8,0),MinWidth=105,Child=panel }); }
        CountCard("전체 항목",_total,Paint(30,58,95)); CountCard("AI 교정 항목",_corrected,Paint(37,99,235)); CountCard("사용자 수정 항목",_modified,Paint(21,128,61));
        var filters=new DockPanel { Margin=new Thickness(0,4,0,8) }; top.Children.Add(filters);
        var filterPanel=new StackPanel { Orientation=Orientation.Horizontal }; DockPanel.SetDock(filterPanel,Dock.Right); filters.Children.Add(filterPanel);
        filterPanel.Children.Add(new TextBlock { Text="조회 필터  ",VerticalAlignment=VerticalAlignment.Center }); filterPanel.Children.Add(_filter);
        foreach(var label in new[]{"전체","AI 교정","사용자 수정","변경 항목"}) _filter.Items.Add(label);
        var bottom=new DockPanel(); DockPanel.SetDock(bottom,Dock.Bottom); root.Children.Add(bottom);
        var actions=new StackPanel { Orientation=Orientation.Horizontal, HorizontalAlignment=System.Windows.HorizontalAlignment.Right }; DockPanel.SetDock(actions,Dock.Right); bottom.Children.Add(actions);
        _export=Action("Output", () => ChooseOutput(exportAnalysis)); actions.Children.Add(_export); actions.Children.Add(Action("닫기",Close)); bottom.Children.Add(_status);
        var body=new Grid(); root.Children.Add(body);
        body.RowDefinitions.Add(new RowDefinition { Height=new GridLength(65,GridUnitType.Star),MinHeight=120 }); body.RowDefinitions.Add(new RowDefinition { Height=new GridLength(5) }); body.RowDefinitions.Add(new RowDefinition { Height=new GridLength(35,GridUnitType.Star),MinHeight=150 });
        Setup(_values,("항목명 / 성분","Item",2),("최초 추출값","Ai",2),("AI 교정값","Correction",2),("사용자 수정값","User",2));
        ConfigureEditing();
        body.Children.Add(_values);
        var split=new GridSplitter { HorizontalAlignment=System.Windows.HorizontalAlignment.Stretch, Background=System.Windows.Media.Brushes.LightGray, ResizeDirection=GridResizeDirection.Rows }; Grid.SetRow(split,1); body.Children.Add(split);
        var historyToggle=new System.Windows.Controls.Expander { Header="AI 교정학습 적용 내역", IsExpanded=true, FontWeight=FontWeights.SemiBold }; Grid.SetRow(historyToggle,2); body.Children.Add(historyToggle);
        var lower=new Grid(); historyToggle.Content=lower; lower.RowDefinitions.Add(new RowDefinition { Height=new GridLength(2,GridUnitType.Star) }); lower.RowDefinitions.Add(new RowDefinition { Height=new GridLength(1,GridUnitType.Star) });
        Setup(_steps,("순서","Sequence",0.4),("지침명","Rule",1.2),("버전","Version",0.4),("유형","Kind",1),("교정 전","Before",2),("교정 후","After",2),("결과","Status",0.7)); lower.Children.Add(_steps);
        var instructionToggle=new System.Windows.Controls.Expander { Header="자연어 지침 상세",IsExpanded=true,Margin=new Thickness(0,6,0,0),Content=_instruction }; Grid.SetRow(instructionToggle,1); lower.Children.Add(instructionToggle); _instruction.Padding=new Thickness(8);
        GridLength historyHeight=body.RowDefinitions[2].Height, instructionHeight=lower.RowDefinitions[1].Height;
        historyToggle.Collapsed+=(_,e)=>{if(!ReferenceEquals(e.Source,historyToggle)) return;historyHeight=body.RowDefinitions[2].Height;body.RowDefinitions[2].MinHeight=0;body.RowDefinitions[2].Height=GridLength.Auto;split.Visibility=Visibility.Collapsed;body.RowDefinitions[1].Height=new GridLength(0);};
        historyToggle.Expanded+=(_,e)=>{if(!ReferenceEquals(e.Source,historyToggle)) return;body.RowDefinitions[2].Height=historyHeight;body.RowDefinitions[2].MinHeight=150;split.Visibility=Visibility.Visible;body.RowDefinitions[1].Height=new GridLength(5);};
        instructionToggle.Collapsed+=(_,_)=>{instructionHeight=lower.RowDefinitions[1].Height;lower.RowDefinitions[1].Height=GridLength.Auto;};
        instructionToggle.Expanded+=(_,_)=>lower.RowDefinitions[1].Height=instructionHeight;
        _values.SelectionChanged+=(_,_)=> { _steps.ItemsSource=(_values.SelectedItem is DisplayRow { Source: { } source } ? Steps(source) : Enumerable.Empty<StepRow>()).ToList(); _steps.SelectedIndex=0; _instruction.Text=(_steps.SelectedItem as StepRow)?.Instruction ?? "적용 이력 없음"; };
        root.SizeChanged += (_, _) =>
        {
            bool compact = root.ActualWidth < 980;
            Grid.SetRow(counts,compact ? 1 : 0);
            Grid.SetColumn(counts,compact ? 0 : 1);
            counts.Margin = compact ? new Thickness(0,4,0,0) : new Thickness(8,0,0,0);
            _filter.Width = compact ? 120 : 150;
            foreach (Button button in actions.Children)
            {
                button.MinWidth = compact ? 80 : 100;
                button.Margin = compact ? new Thickness(2) : new Thickness(4);
            }
            if (historyToggle.IsExpanded)
                body.RowDefinitions[2].MinHeight = root.ActualHeight < 650 ? 110 : 150;
        };
        _steps.SelectionChanged+=(_,_)=>_instruction.Text=(_steps.SelectedItem as StepRow)?.Instruction ?? "적용 이력 없음";
        _filter.SelectionChanged+=(_,_)=>Refresh(); _filter.SelectedIndex=0; SetData(memory,title,materialType,analysisTime,gracoCode);
    }
    private IEnumerable<StepRow> Steps(MsdsUnifiedMemory.Row r)=>_memory.NaturalHistory.Where(s=>ReferenceEquals(s.Target,r)).Select(s=>new StepRow(s.Sequence,_ruleNames.TryGetValue((s.RuleId,s.Version),out var name)?name:s.RuleId,s.Version,s.Kind,s.Before,s.After,ResultLabel(s),s.Instruction));
    private static string Normalize(string value)
    {
        var text = System.Text.RegularExpressions.Regex.Replace(value.Trim(), @"\s+", " ");
        return System.Text.RegularExpressions.Regex.Replace(text, @"\s*([,;()℃℉])\s*", "$1");
    }

    private static bool Equivalent(string previous, string current)
    {
        if (string.IsNullOrWhiteSpace(previous) || string.IsNullOrWhiteSpace(current))
            return false;

        // 1. 공백·줄바꿈·구두점 차이만 있는 경우 동일 처리
        static string StripPunctuation(string text) =>
            System.Text.RegularExpressions.Regex.Replace(Normalize(text), @"[\s,.;:：()\[\]·\-]+", "");
        if (string.Equals(StripPunctuation(previous), StripPunctuation(current), StringComparison.OrdinalIgnoreCase))
            return true;

        // 2. 뒤쪽 괄호 부가설명 유무만 다른 경우
        string pNorm = Normalize(previous).TrimEnd('.');
        string cNorm = Normalize(current).TrimEnd('.');
        const string supplemental = @"^([^()]+)\(([^()]+)\)$";
        var oldVal = System.Text.RegularExpressions.Regex.Match(pNorm, supplemental);
        var newVal = System.Text.RegularExpressions.Regex.Match(cNorm, supplemental);
        if ((oldVal.Success && string.Equals(oldVal.Groups[1].Value.Trim(), cNorm, StringComparison.OrdinalIgnoreCase)) ||
            (newVal.Success && string.Equals(newVal.Groups[1].Value.Trim(), pNorm, StringComparison.OrdinalIgnoreCase)))
            return true;

        // 3. 공통 수치·부등호·단위·시간 비교 (독성치·인화점·LEL/UEL·TWA/STEL 등 전체 항목 공통)
        var oldMeasures = ExtractMeasurements(previous);
        var newMeasures = ExtractMeasurements(current);
        return oldMeasures.Count > 0 && oldMeasures.SequenceEqual(newMeasures, StringComparer.OrdinalIgnoreCase);
    }

    private static List<string> ExtractMeasurements(string text)
    {
        const string pattern = @"(?<ineq>[<>≤≥]=?|[<>])?\s*(?<num>\d+(?:\.\d+)?)\s*(?<unit>mg/m[³3]|mg/kg|g/kg|µg/kg|μg/kg|mg/l|g/l|ppm|ppb|mmHg|kPa|hPa|Pa|°\s*[CF]|℃|℉|%|mg|kg|g|µg|μg|시간|hrs?|h\b|분|mins?|초)";
        var matches = System.Text.RegularExpressions.Regex.Matches(text, pattern, System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        var list = new List<string>(matches.Count);
        foreach (System.Text.RegularExpressions.Match m in matches)
        {
            string ineq = m.Groups["ineq"].Value switch
            {
                "<=" => "≤",
                ">=" => "≥",
                var x => x
            };
            string num = decimal.TryParse(m.Groups["num"].Value, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var d)
                ? d.ToString("0.############################", System.Globalization.CultureInfo.InvariantCulture)
                : m.Groups["num"].Value;
            string rawUnit = System.Text.RegularExpressions.Regex.Replace(m.Groups["unit"].Value, @"\s+", "").ToLowerInvariant();
            string unit = rawUnit switch
            {
                "mg/m3" => "mg/m³",
                "μg/kg" => "µg/kg",
                "μg" => "µg",
                "°c" => "℃",
                "°f" => "℉",
                "hr" or "hrs" or "h" => "시간",
                "min" or "mins" => "분",
                _ => rawUnit
            };
            list.Add(ineq + num + unit);
        }
        list.Sort(StringComparer.OrdinalIgnoreCase);
        return list;
    }

    private static (string Cas, string Name) Identity(MsdsUnifiedMemory.Row row) =>
        (MsdsIngredientLearningKey.NormalizeCas(row.CasNumber), row.IngredientName.Trim().ToUpperInvariant());

    private void ConfigureEditing()
    {
        _values.IsReadOnly = false;
        foreach (var column in _values.Columns) column.IsReadOnly = true;
        var user = (DataGridTextColumn)_values.Columns[3];
        user.IsReadOnly = false;
        user.Binding = new Binding(nameof(DisplayRow.User)) { Mode = System.Windows.Data.BindingMode.TwoWay };
        var userTemplate = new FrameworkElementFactory(typeof(TextBlock));
        userTemplate.SetBinding(TextBlock.TextProperty, new Binding(nameof(DisplayRow.User)));
        userTemplate.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(DisplayRow.User)));
        userTemplate.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        userTemplate.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        userTemplate.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        userTemplate.SetValue(TextBlock.MarginProperty, new Thickness(8,4,8,4));
        var editTemplate = new FrameworkElementFactory(typeof(TextBox));
        editTemplate.SetBinding(TextBox.TextProperty, new Binding(nameof(DisplayRow.User)) {
            Mode = System.Windows.Data.BindingMode.TwoWay, UpdateSourceTrigger = System.Windows.Data.UpdateSourceTrigger.PropertyChanged });
        var userColumn = new DataGridTemplateColumn { Header = user.Header, Width = user.Width,
            CellTemplate = new DataTemplate { VisualTree = userTemplate },
            CellEditingTemplate = new DataTemplate { VisualTree = editTemplate } };
        _values.Columns.RemoveAt(3);
        _values.Columns.Add(userColumn);

        var panel = new FrameworkElementFactory(typeof(DockPanel));
        panel.SetBinding(System.Windows.Controls.Panel.BackgroundProperty, new Binding(nameof(DisplayRow.Difference)));
        var button = new FrameworkElementFactory(typeof(Button));
        button.SetValue(DockPanel.DockProperty, Dock.Right);
        button.SetValue(ContentControl.ContentProperty, "적용");
        button.SetValue(FrameworkElement.MarginProperty, new Thickness(3, 2, 4, 2));
        button.SetBinding(VisibilityProperty, new Binding(nameof(DisplayRow.ApplyVisibility)));
        button.AddHandler(Button.ClickEvent, new RoutedEventHandler((sender, _) =>
        {
            if ((sender as Button)?.DataContext is DisplayRow { CanApply: true } row)
            {
                CommitEdit();
                SetDraft(row, row.Previous);
                ApplyEdits();
            }
        }));
        panel.AppendChild(button);
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding(nameof(DisplayRow.Previous)));
        text.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(DisplayRow.Previous)));
        text.SetValue(TextBlock.MarginProperty, new Thickness(8,4,4,4));
        text.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        panel.AppendChild(text);
        _values.Columns.Insert(1, new DataGridTemplateColumn {
            Header = "직전 MSDS 최종값", Width = new DataGridLength(2, DataGridLengthUnitType.Star), IsReadOnly = true,
            CellTemplate = new DataTemplate { VisualTree = panel }
        });

        _values.PreviewTextInput += (_, e) =>
        {
            if (e.Handled || e.OriginalSource is TextBox || string.IsNullOrEmpty(e.Text) ||
                char.IsControl(e.Text[0]) || _values.SelectedItem is not DisplayRow { Editable: true } row) return;

            _values.ScrollIntoView(row, userColumn);
            _values.UpdateLayout();
            _values.CurrentCell = new DataGridCellInfo(row, userColumn);
            if (!_values.BeginEdit()) return;

            row.User = e.Text;
            e.Handled = true;
            _values.Dispatcher.InvokeAsync(() =>
            {
                if (!ReferenceEquals(_values.CurrentItem, row) || _values.CurrentColumn != userColumn) return;
                if (userColumn.GetCellContent(row) is not { } content ||
                    FindEditor(content) is not { } editor ||
                    FindCell(editor) is not { IsEditing: true }) return;

                editor.SetCurrentValue(TextBox.TextProperty, row.User);
                System.Windows.Input.Keyboard.Focus(editor);
                editor.CaretIndex = editor.Text.Length;
            }, System.Windows.Threading.DispatcherPriority.Input);
        };

        _values.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Enter ||
                e.OriginalSource is Button ||
                _values.SelectedItem is not DisplayRow { Editable: true } ||
                _values.CurrentColumn != userColumn ||
                (_draft.Count == 0 && FindCell(e.OriginalSource) is not { IsEditing: true })) return;

            e.Handled = true;
            ApplyEdits();
        };

        _values.BeginningEdit += (_, e) => e.Cancel = e.Row.Item is not DisplayRow { Editable: true };
        _values.CellEditEnding += (_, e) =>
        {
            if (e.EditAction == DataGridEditAction.Commit && e.Row.Item is DisplayRow { Editable: true } row)
                SetDraft(row, row.User);
            else if (e.Row.Item is DisplayRow { Source: { } source } canceled)
                canceled.User = _draft.TryGetValue((source.Order, source.FieldCode), out var d) ? d.Value : source.ValueMod ?? "";
        };
        _values.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (FindCell(e.OriginalSource) is not { } cell || cell.Column != _values.Columns[0] ||
                cell.DataContext is not DisplayRow { Group: { } group }) return;
            e.Handled = true;
            CommitEdit();
            if (!_collapsed.Add(group)) _collapsed.Remove(group);
            Refresh();
        };
        _values.PreviewMouseDoubleClick += async (_, e) =>
        {
            if (FindCell(e.OriginalSource) is not { } cell || cell.DataContext is not DisplayRow row) return;
            if (cell.Column != userColumn || !row.Editable || row.Source == null || SearchValue == null) return;
            e.Handled = true;
            CommitEdit();
            var document = _document;
            try
            {
                string? value = await SearchValue(row.Source, _draft.ContainsKey((row.Source.Order, row.Source.FieldCode)) ? row.User : row.Source.FinalValue);
                if (value != null && ReferenceEquals(document, _document))
                {
                    SetDraft(row, value);
                    ApplyEdits();
                }
            }
            catch (Exception ex) { _status.Text = "항목값검색 실패: " + ex.Message; }
        };
    }

    private static TextBox? FindEditor(DependencyObject element)
    {
        if (element is TextBox editor) return editor;
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(element); i++)
        {
            if (FindEditor(System.Windows.Media.VisualTreeHelper.GetChild(element, i)) is { } child)
                return child;
        }
        return null;
    }

    private static DataGridCell? FindCell(object original)
    {
        var hit = original as DependencyObject;
        while (hit is System.Windows.Media.Visual && hit is not DataGridCell)
            hit = System.Windows.Media.VisualTreeHelper.GetParent(hit);
        return hit as DataGridCell;
    }

    private void SetDraft(DisplayRow row, string value)
    {
        if (row.Source is { } source)
            _draft[(source.Order, source.FieldCode)] = (source, value);
    }

    private void CommitEdit()
    {
        _values.CommitEdit(DataGridEditingUnit.Cell, true);
        _values.CommitEdit(DataGridEditingUnit.Row, true);
    }

    private bool ApplyEdits()
    {
        if (!_values.CommitEdit(DataGridEditingUnit.Cell, true) ||
            !_values.CommitEdit(DataGridEditingUnit.Row, true)) return false;
        if (_draft.Count == 0) return true;
        if (ApplyDraft?.Invoke(_draft.Values.ToList()) != true)
        {
            _status.Text = "등록 화면에 적용할 수 없습니다. 현재 선택한 MSDS를 확인하세요.";
            return false;
        }
        _draft.Clear();
        BeforeExport?.Invoke();
        _status.Text = "등록 화면에 적용했습니다.";
        return true;
    }

    private void Refresh()
    {
        if (_values.Columns.Count < 5) return;
        _values.Columns[1].Visibility = _prior == null ? Visibility.Collapsed : Visibility.Visible;
        var previous = (_values.SelectedItem as DisplayRow)?.Source;
        var rows = _memory.Rows;
        var items = new List<DisplayRow>();
        var priorRows = _prior?.Rows ?? new List<MsdsUnifiedMemory.Row>();
        var priorGroups = priorRows.Where(r => r.Order.HasValue).GroupBy(r => r.Order).ToList();
        var groups = rows.Where(r => r.Order.HasValue).GroupBy(r => r.Order).ToList();

        void Add(MsdsUnifiedMemory.Row row, MsdsUnifiedMemory.Row? old, bool missing = false)
        {
            var key = (row.Order, row.FieldCode);
            bool drafted = _draft.TryGetValue(key, out var draft);
            string current = drafted ? draft.Value : row.FinalValue;
            bool different = _prior != null && row.FieldCode != "FileNameBox" && (old == null || missing || old.FinalValue != current);
            bool equivalent = different && old != null && !missing && Equivalent(old.FinalValue, current);
            bool visible = _filter.SelectedIndex switch
            {
                1 => row.ValueCorrection != null,
                2 => drafted || row.ValueMod != null,
                3 => different || drafted || row.ValueCorrection != null || row.ValueMod != null,
                _ => true
            };
            if (!visible) return;
            bool editable = ApplyDraft != null && !missing && row.FieldCode is not
                ("GracoCodeBox" or "MaterialTypeDisplay" or "FileNameBox" or "content_min" or "content_max" or
                 "content_calculated" or MsdsNaturalInstructionEngine.GhsField);
            items.Add(new DisplayRow { Source = row, Item = row.FieldName, Previous = old?.FinalValue ?? "",
                User = drafted ? draft.Value : row.ValueMod ?? "", Editable = editable,
                CanApply = editable && old != null && different,
                Difference = different ? equivalent ? Paint(219,234,254) : Paint(254,226,226) : null });
        }

        items.Add(new DisplayRow { Item = "기본정보" });
        foreach (var row in _memory.Basics)
            Add(row, priorRows.FirstOrDefault(r => !r.Order.HasValue && r.FieldCode == row.FieldCode));

        bool isAllFilter = _filter.SelectedIndex == 0;
        items.Add(new DisplayRow { Item = "구성성분" });
        foreach (var group in groups)
        {
            var first = group.First();
            var identity = Identity(first);
            var matches = priorGroups.Where(g => Identity(g.First()) == identity).ToList();
            var old = matches.Count == 1 && groups.Count(g => Identity(g.First()) == identity) == 1 ? matches[0] : null;
            string groupKey = "current:" + group.Key;
            bool collapsed = _collapsed.Contains(groupKey);
            int beforeCount = items.Count;
            items.Add(new DisplayRow { Group = groupKey, Item = $"{(collapsed ? "▸" : "▾")} {first.IngredientName} ({first.CasNumber})" });
            if (collapsed)
            {
                if (!isAllFilter) items.RemoveAt(beforeCount);
                continue;
            }
            int headerIndex = beforeCount;
            foreach (var row in group)
                Add(row, old?.FirstOrDefault(r => r.FieldCode == row.FieldCode));
            if (!isAllFilter && items.Count == headerIndex + 1)
            {
                items.RemoveAt(headerIndex);
                continue;
            }
            if (isAllFilter)
            {
                if (!_references.TryGetValue(first.CasNumber, out var refs))
                {
                    refs = ReadReferences(first.CasNumber);
                    _references[first.CasNumber] = refs;
                }
                foreach (var type in new[] { "인체", "사고", "제한", "중점", "잔류", "배출량" })
                {
                    string label = $"    {type}";
                    items.Add(new DisplayRow { Item = refs.TryGetValue(type, out var value) && !string.IsNullOrEmpty(value)
                        ? $"{label}   {value}" : label });
                }
            }
        }

        foreach (var group in priorGroups.Where(old => !groups.Any(g => Identity(g.First()) == Identity(old.First()))))
        {
            var first = group.First();
            string groupKey = "previous:" + group.Key;
            bool collapsed = _collapsed.Contains(groupKey);
            int headerIndex = items.Count;
            items.Add(new DisplayRow { Group = groupKey, Item = $"{(collapsed ? "▸" : "▾")} {first.IngredientName} ({first.CasNumber}) · 이번 분석에 없음" });
            if (collapsed)
            {
                if (!isAllFilter) items.RemoveAt(headerIndex);
                continue;
            }
            foreach (var row in group)
                Add(new MsdsUnifiedMemory.Row { FieldName = row.FieldName }, row, true);
            if (!isAllFilter && items.Count == headerIndex + 1)
                items.RemoveAt(headerIndex);
        }
        _total.Text = $"{rows.Count} 건";
        _corrected.Text = $"{rows.Count(r => r.ValueCorrection != null)} 건";
        _modified.Text = $"{rows.Count(r => r.ValueMod != null || _draft.ContainsKey((r.Order, r.FieldCode)))} 건";
        _values.ItemsSource = items;
        _values.SelectedItem = items.FirstOrDefault(x => previous != null && x.Source?.FieldCode == previous.FieldCode
            && x.Source.Order == previous.Order) ?? items.FirstOrDefault(x => x.Source != null);
    }
    private static string ResultLabel(MsdsUnifiedMemory.NaturalStep step) => step.Status switch
    {
        "APPLIED" => "교정 적용",
        "UNCHANGED" => "변경 없음",
        "SKIPPED" => string.IsNullOrWhiteSpace(step.Before) ? "조건 불충족 (값 없음)" : "조건 불충족 (값 있음)",
        "FAILED" => "교정 실패",
        _ => step.Status
    };
    private void LoadRuleNames() {
        try {
            using var db=new SqliteConnection(DatabaseManager.GetConnectionString("msds")); db.Open();
            using var cmd=db.CreateCommand(); cmd.CommandText="SELECT ai_learning_id,ai_learning_version,ai_learning_name FROM ai_learning_mstr";
            using var reader=cmd.ExecuteReader(); while(reader.Read()) if(!reader.IsDBNull(2)&&!string.IsNullOrWhiteSpace(reader.GetString(2))) _ruleNames[(reader.GetString(0),Convert.ToInt32(reader.GetValue(1)))]=reader.GetString(2);
        } catch(SqliteException) { /* Keep historical rule ID if name lookup is unavailable. */ }
    }
    internal static string ExportCode(string code)
    {
        string safe = string.Concat(code.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_'));
        return safe.Length > 0 ? safe : "CURRENT";
    }

    private void ChooseOutput(Action<bool, bool>? exportAnalysis)
    {
        var dialog = new Window
        {
            Title = "분석결과 출력", Owner = this, Width = 320, SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize, WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var panel = new StackPanel { Margin = new Thickness(16) };
        dialog.Content = panel;
        var current = new System.Windows.Controls.RadioButton { Content = "현재 MSDS", GroupName = "Scope", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
        var all = new System.Windows.Controls.RadioButton { Content = "전체 MSDS", GroupName = "Scope", IsEnabled = exportAnalysis != null };
        var excel = new System.Windows.Controls.RadioButton { Content = "Excel", GroupName = "Format", IsChecked = true, Margin = new Thickness(0, 0, 16, 0) };
        var json = new System.Windows.Controls.RadioButton { Content = "JSON", GroupName = "Format" };
        AddOptions("출력 범위", current, all);
        AddOptions("파일 형식", excel, json);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right };
        var save = new Button { Content = "출력", IsDefault = true, MinWidth = 72, Margin = new Thickness(0, 0, 8, 0) };
        save.Click += (_, _) => dialog.DialogResult = true;
        buttons.Children.Add(save);
        buttons.Children.Add(new Button { Content = "취소", IsCancel = true, MinWidth = 72 });
        panel.Children.Add(buttons);

        if (dialog.ShowDialog() == true)
        {
            if (exportAnalysis != null) exportAnalysis(all.IsChecked == true, json.IsChecked == true);
            else Export(json.IsChecked == true);
        }

        void AddOptions(string label, UIElement first, UIElement second)
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 0, 0, 6) });
            var options = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 16) };
            options.Children.Add(first);
            options.Children.Add(second);
            panel.Children.Add(options);
        }
    }

    private void Export(bool json) {
        try {
            BeforeExport?.Invoke();
            if(!_hasData) return;
            string extension = json ? "json" : "xlsx";
            string file = $"QCS_MSDS_Review_{ExportCode(_gracoCode)}_{DateTime.Now:yyyyMMdd_HHmmss_fffffff}.{extension}";
            var rows=new List<string[]> {new[]{"MSDS ID","구분","순번","CAS No.","성분명","항목","최초 추출값","AI 교정값","사용자 수정값","최종값"}};
            rows.AddRange(_memory.Rows.OrderBy(r=>r.Category=="기본정보"?0:1).Select(r=>new[]{r.MsdsId,r.Category,r.Order?.ToString()??"",r.CasNumber,r.IngredientName,r.FieldName,r.ValueAi,r.ValueCorrection??"",r.ValueMod??"",r.FinalValue}));
            var output = QcsExportPaths.Save("AI_ANALYSIS_RESULTS", file, path =>
            {
                if (json)
                    System.IO.File.WriteAllText(path, System.Text.Json.JsonSerializer.Serialize(
                        new { formatVersion = 1, analysisColumns = rows[0], analysisRows = rows.Skip(1) },
                        new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                else
                    MsdsAnalysisExcelWriter.SaveSheets(path, new (string Name, IReadOnlyList<string[]> Rows)[] { ("분석결과", rows) });
            });
            _status.Text = $"분석결과 저장: {output.Path}";
            if (!json)
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(output.Path) { UseShellExecute = true });
        } catch(Exception ex) { _status.Text="분석결과 출력 실패: "+ex.Message; }
    }
}
