using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace QCS;

internal sealed record StoredAnalysisItem(MsdsUnifiedMemory.Row Source, string Record, string Field, string Label,
    bool Differs)
{
    public string Original => MsdsAuditReader.Display(Source.ValueAi);
    public string Correction => MsdsAuditReader.Display(Source.ValueCorrection);
    public string Modified => MsdsAuditReader.Display(Source.ValueMod);
}

public partial class MsdsStoredReviewWindow : Window
{
    private sealed record HistoryGroup(string Record, string Field, string Label)
    {
        public override string ToString() => Label;
    }
    private sealed record HistoryRow(HistoryGroup Group, string When, string User, string Operation, string Before, string After, bool Edited);
    private List<StoredAnalysisItem> _items = new();
    private List<MsdsUnifiedMemory.NaturalStep> _steps = new();
    private List<(string Record, string Field, HistoryRow Row)> _history = new();

    public MsdsStoredReviewWindow() => InitializeComponent();

    internal void SetData(string heading, List<StoredAnalysisItem> items,
        List<MsdsUnifiedMemory.NaturalStep> steps, IReadOnlyList<MsdsAuditReader.Entry> events)
    {
        if (Heading.Text != heading) AllFields.IsChecked = false;
        Heading.Text = heading;
        _items = items;
        _steps = steps;
        _history = BuildHistory(items, events);
        ApplyFilter();
    }

    private static List<(string Record, string Field, HistoryRow Row)> BuildHistory(
        List<StoredAnalysisItem> items, IReadOnlyList<MsdsAuditReader.Entry> events)
    {
        var result = new List<(string, string, HistoryRow)>();
        var values = new Dictionary<(string Record, string Field), string?>();
        var labels = items.GroupBy(item => (item.Record, item.Field))
            .ToDictionary(group => group.Key, group => group.First().Label);
        foreach (var entry in events)
        {
            var changes = MsdsAuditReader.ReadChanges(entry);
            foreach (var change in changes.Where(change => change.Field == "msds_comp_cas_no"))
                values[(change.Record, change.Field)] = change.After;
            foreach (var group in changes.GroupBy(change => (change.Record, Field: MsdsAuditReader.FieldName(change.Field))))
            {
                var (record, field) = group.Key;
                string? Current() => values.GetValueOrDefault((record, field + "_mod")) ??
                    values.GetValueOrDefault((record, field + "_ai")) ?? values.GetValueOrDefault((record, field));
                foreach (var change in group)
                    values.TryAdd((record, change.Field), change.Before);
                var before = Current();
                foreach (var change in group)
                    values[(record, change.Field)] = change.After;
                var after = Current();
                bool edited = entry.Type == "EDIT";
                if (edited && before == after) continue;
                if (!labels.TryGetValue(group.Key, out string? label))
                {
                    if (!(field.StartsWith("msds_comp_", StringComparison.Ordinal) && field is not
                        ("msds_comp_parent_msds_id" or "msds_comp_msds_id" or "msds_comp_sort_order"))) continue;
                    var cas = values.GetValueOrDefault((record, "msds_comp_cas_no")) ?? record;
                    int index = Array.IndexOf(MsdsUnifiedMemory.IngredientCodes, field["msds_comp_".Length..]);
                    string fieldLabel = index >= 0 ? MsdsUnifiedMemory.IngredientNames[index] :
                        field == "msds_comp_name" ? "성분명" : field == "msds_comp_cas_no" ? "CAS 번호" : field;
                    label = $"CAS {cas} · {fieldLabel}";
                }
                result.Add((record, field, new(new HistoryGroup(record, field, label), entry.When, entry.User, entry.Operation,
                    MsdsAuditReader.Display(edited ? before : null), MsdsAuditReader.Display(after), edited)));
            }
        }
        result.Reverse();
        return result;
    }

    private void ApplyFilter()
    {
        if (AnalysisGrid == null) return;
        var selected = AnalysisGrid.SelectedItem as StoredAnalysisItem;
        var filtered = _items.Where(item => Filter.SelectedIndex switch
        {
            1 => item.Source.ValueCorrection != null,
            2 => item.Source.ValueMod != null,
            3 => item.Differs || item.Source.ValueCorrection != null || item.Source.ValueMod != null,
            _ => true
        }).ToList();
        AnalysisGrid.ItemsSource = filtered;
        AnalysisGrid.SelectedItem = filtered.FirstOrDefault(item => item.Record == selected?.Record && item.Field == selected?.Field)
            ?? filtered.FirstOrDefault();
        RefreshDetails();
    }

    private void RefreshDetails()
    {
        if (HistoryGrid == null || CorrectionGrid == null) return;
        var selected = AnalysisGrid.SelectedItem as StoredAnalysisItem;
        CorrectionGrid.ItemsSource = _steps.Where(step => ReferenceEquals(step.Target, selected?.Source)).ToList();
        var edited = _history.Where(entry => entry.Row.Edited).Select(entry => (entry.Record, entry.Field)).ToHashSet();
        var rows = _history.Where(entry => AllFields.IsChecked == true
                ? edited.Contains((entry.Record, entry.Field))
                : entry.Record == selected?.Record && entry.Field == selected?.Field)
            .Select(entry => entry.Row).ToList();
        var view = new ListCollectionView(rows);
        view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(HistoryRow.Group)));
        HistoryGrid.ItemsSource = view;
    }

    private void Analysis_Changed(object sender, SelectionChangedEventArgs e) => RefreshDetails();
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) => ApplyFilter();
    private void Scope_Changed(object sender, RoutedEventArgs e) => RefreshDetails();
    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
