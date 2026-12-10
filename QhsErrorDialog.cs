using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Button = System.Windows.Controls.Button;
using Image = System.Windows.Controls.Image;
using Orientation = System.Windows.Controls.Orientation;

namespace QCS;

internal static class QhsErrorDialog
{
    internal static void Show(string message, string title = "오류", string screen = "QHS", [CallerFilePath] string sourceFile = "")
    {
        var owner = System.Windows.Application.Current?.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive);
        Show(owner, message, title, screen, sourceFile);
    }

    internal static void Show(Window? owner, string message, string title = "오류", string screen = "QHS", [CallerFilePath] string sourceFile = "")
    {
        string report = $"[QHS 오류]\n발생 시각: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n화면: {screen}\n소스 파일: {System.IO.Path.GetFileName(sourceFile)}\n오류 제목: {title}\n\n{message}";
        var dialog = new Window
        {
            Title = title, Width = 560, MaxHeight = SystemParameters.WorkArea.Height,
            SizeToContent = SizeToContent.Height, ShowInTaskbar = false,
            WindowStartupLocation = owner is { IsVisible: true }
                ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen
        };
        if (owner is { IsVisible: true }) dialog.Owner = owner;

        var content = new DockPanel { Margin = new Thickness(16) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = System.Windows.HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var status = new TextBlock { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
        var copy = new Button { Content = "오류 내용 복사", Padding = new Thickness(10, 4, 10, 4), Margin = new Thickness(0, 0, 8, 0) };
        var close = new Button { Content = "확인", MinWidth = 76, IsDefault = true, IsCancel = true };
        copy.Click += (_, _) =>
        {
            try
            {
                System.Windows.Clipboard.SetText(report);
                status.Text = "복사했습니다.";
            }
            catch (System.Runtime.InteropServices.ExternalException)
            {
                status.Text = "복사 실패. 다시 눌러 주세요.";
            }
        };
        footer.Children.Add(status);
        footer.Children.Add(copy);
        footer.Children.Add(close);
        DockPanel.SetDock(footer, Dock.Bottom);
        content.Children.Add(footer);
        using var icon = System.Drawing.SystemIcons.Error;
        var image = new Image
        {
            Width = 32, Height = 32, Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Source = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                icon.Handle, Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions())
        };
        DockPanel.SetDock(image, Dock.Left);
        content.Children.Add(image);
        content.Children.Add(new ScrollViewer
        {
            MaxHeight = Math.Max(100, SystemParameters.WorkArea.Height - 140),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap }
        });
        dialog.Content = content;
        dialog.ShowDialog();
    }
}
