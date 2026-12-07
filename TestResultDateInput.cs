using System;
using System.Globalization;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace QCS
{
    internal static class TestResultDateInput
    {
        internal static bool TryNormalize(string? input, out string formatted)
        {
            formatted = "";
            string s = (input ?? "").Trim();
            if (s.Length == 0) return true;
            string[] patterns = { "yyMMdd", "yyyyMMdd", "yy/MM/dd", "yyyy/MM/dd", "yy-MM-dd", "yyyy-MM-dd", "yy.MM.dd", "yyyy.MM.dd" };
            if (!DateTime.TryParseExact(s, patterns, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return false;
            formatted = d.ToString("yy/MM/dd", CultureInfo.InvariantCulture);
            return true;
        }
        internal static bool NormalizeDatePicker(DatePicker picker, bool allowCalendarDisplay = false)
        {
            var input = allowCalendarDisplay ? CalendarInput(picker) : null;
            string s = (input?.Text ?? picker.Text).Trim();
            if (s.Length == 0) { picker.SelectedDate = null; return true; }
            DateTime date;
            if (TryNormalize(s, out var normalized))
            {
                if (!DateTime.TryParseExact(normalized, "yy/MM/dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date)) return false;
            }
            else
            {
                if (!allowCalendarDisplay) return false;
                var culture = picker.Language.GetSpecificCulture();
                if (!DateTime.TryParseExact(s, new[] { "d", "D" }, culture, DateTimeStyles.AllowWhiteSpaces, out date) &&
                    !DateTime.TryParseExact(s, new[] { "yy-MM-dd(ddd)", "yyyy-MM-dd(ddd)" },
                        CultureInfo.GetCultureInfo("ko-KR"), DateTimeStyles.AllowWhiteSpaces, out date))
                    return false;
                normalized = date.ToString("yy/MM/dd", CultureInfo.InvariantCulture);
            }
            picker.SelectedDate = date;
            if (allowCalendarDisplay)
            {
                var culture = picker.Language.GetSpecificCulture();
                normalized = date.ToString(picker.SelectedDateFormat == DatePickerFormat.Long ? "D" : "d", culture);
                if (input != null && input.Text != normalized) input.Text = normalized;
            }
            picker.Text = normalized;
            return true;
        }

        private static DatePickerTextBox? CalendarInput(DatePicker picker) =>
            picker.Template?.FindName("PART_TextBox", picker) as DatePickerTextBox;

        internal static void Attach(DatePicker picker, bool allowCalendarDisplay = false)
        {
            if (allowCalendarDisplay)
            {
                picker.PreviewLostKeyboardFocus += (sender, e) =>
                {
                    if (!ReferenceEquals(e.OldFocus, CalendarInput(picker))) return;
                    if (!NormalizeDatePicker(picker, allowCalendarDisplay: true))
                        ShowInvalidDate();
                };
                picker.PreviewKeyDown += (sender, e) =>
                {
                    if (e.Key != Key.Enter || !ReferenceEquals(Keyboard.FocusedElement, CalendarInput(picker))) return;
                    e.Handled = true;
                    if (NormalizeDatePicker(picker, allowCalendarDisplay: true))
                        picker.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
                    else
                        ShowInvalidDate();
                };
                return;
            }
            picker.LostKeyboardFocus += (s,e) => {
                if (!NormalizeDatePicker(picker))
                    ShowInvalidDate();
            };
            picker.KeyDown += (s,e) => { if(e.Key == Key.Enter && NormalizeDatePicker(picker)) picker.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)); };
        }

        private static void ShowInvalidDate() =>
            System.Windows.MessageBox.Show("날짜 형식이 올바르지 않습니다. 예: 250101", "날짜 입력",
                System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Warning);
    }
}
