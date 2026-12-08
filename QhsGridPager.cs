using System;
using System.Data;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Button = System.Windows.Controls.Button;
using Orientation = System.Windows.Controls.Orientation;
using TextBox = System.Windows.Controls.TextBox;

namespace QCS
{
    /// <summary>대용량 그리드 공통 하단 페이저 (페이지당 기본 1,000행)</summary>
    internal sealed class QhsGridPager
    {
        public const int DefaultPageSize = 1000;
        public StackPanel Bar { get; }
        public int PageSize { get; }
        public int CurrentPage { get; private set; } = 1;
        public int TotalPages { get; private set; } = 1;
        public long TotalRows { get; private set; }

        private readonly Button _btnFirst;
        private readonly Button _btnPrev;
        private readonly TextBox _txtPage;
        private readonly TextBlock _lblInfo;
        private readonly Button _btnNext;
        private readonly Button _btnLast;
        private readonly Action<int> _onPageRequested;

        public QhsGridPager(Action<int> onPageRequested, int pageSize = DefaultPageSize)
        {
            _onPageRequested = onPageRequested;
            PageSize = pageSize;

            Bar = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
                Margin = new Thickness(10, 4, 10, 8)
            };

            _btnFirst = new Button { Content = "<<", Width = 34, Height = 26, Margin = new Thickness(0, 0, 4, 0) };
            _btnPrev = new Button { Content = "<", Width = 34, Height = 26, Margin = new Thickness(0, 0, 8, 0) };
            _txtPage = new TextBox
            {
                Width = 52,
                Height = 26,
                Text = "1",
                TextAlignment = TextAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            };
            _lblInfo = new TextBlock
            {
                Text = "/ 1 페이지 (총 0건)",
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(2, 0, 8, 0)
            };
            _btnNext = new Button { Content = ">", Width = 34, Height = 26, Margin = new Thickness(0, 0, 4, 0) };
            _btnLast = new Button { Content = ">>", Width = 34, Height = 26 };

            Bar.Children.Add(_btnFirst);
            Bar.Children.Add(_btnPrev);
            Bar.Children.Add(_txtPage);
            Bar.Children.Add(_lblInfo);
            Bar.Children.Add(_btnNext);
            Bar.Children.Add(_btnLast);

            _btnFirst.Click += (_, _) => RequestPage(1);
            _btnPrev.Click += (_, _) => RequestPage(CurrentPage - 1);
            _btnNext.Click += (_, _) => RequestPage(CurrentPage + 1);
            _btnLast.Click += (_, _) => RequestPage(TotalPages);
            _txtPage.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    if (int.TryParse(_txtPage.Text.Trim(), out int p)) RequestPage(p);
                    else _txtPage.Text = CurrentPage.ToString();
                }
            };
            Update(1, 0);
        }

        private void RequestPage(int target)
        {
            int clamped = Math.Max(1, Math.Min(TotalPages, target));
            if (clamped == CurrentPage)
            {
                _txtPage.Text = CurrentPage.ToString();
                return;
            }
            _onPageRequested(clamped);
        }

        public void Update(int currentPage, long totalRows)
        {
            TotalRows = Math.Max(0, totalRows);
            TotalPages = Math.Max(1, (int)Math.Ceiling(TotalRows / (double)PageSize));
            CurrentPage = Math.Max(1, Math.Min(TotalPages, currentPage));
            _txtPage.Text = CurrentPage.ToString();
            _lblInfo.Text = $"/ {TotalPages:N0} 페이지 (총 {TotalRows:N0}건)";
            _btnFirst.IsEnabled = CurrentPage > 1;
            _btnPrev.IsEnabled = CurrentPage > 1;
            _btnNext.IsEnabled = CurrentPage < TotalPages;
            _btnLast.IsEnabled = CurrentPage < TotalPages;
        }

        /// <summary>DataTable(또는 DataView)에서 현재 페이지 분량(최대 PageSize행)만 슬라이스하여 새 DataTable로 반환한다.</summary>
        public static DataTable SlicePage(DataView sourceView, int page, int pageSize = DefaultPageSize)
        {
            DataTable result = sourceView.Table != null ? sourceView.Table.Clone() : new DataTable();
            int total = sourceView.Count;
            int start = Math.Max(0, (page - 1) * pageSize);
            int end = Math.Min(total, start + pageSize);
            for (int i = start; i < end; i++)
            {
                result.ImportRow(sourceView[i].Row);
            }
            return result;
        }
    }
}
