using System;
using System.Data;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Excel = NetOffice.ExcelApi;

namespace QCS
{
    internal static class QhsExcelHelper
    {
        private const int SwMaximize = 3;

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        /// <summary>Excel COM 창(NetOffice 또는 dynamic COM)을 최대화하고 화면 전면(최상단)으로 활성화한다.</summary>
        internal static void ShowMaximizedForeground(object? excelApp)
        {
            if (excelApp == null) return;
            IntPtr hwnd = IntPtr.Zero;
            try
            {
                if (excelApp is Excel.Application netOfficeApp)
                {
                    try { netOfficeApp.Visible = true; } catch { }
                    try { netOfficeApp.WindowState = Excel.Enums.XlWindowState.xlMaximized; } catch { }
                    try { hwnd = new IntPtr(netOfficeApp.Hwnd); } catch { }
                }
                else
                {
                    dynamic dyn = excelApp;
                    try { dyn.Visible = true; } catch { }
                    try { dyn.WindowState = -4137; /* xlMaximized */ } catch { }
                    try { hwnd = new IntPtr((int)dyn.Hwnd); } catch { }
                }
            }
            catch { }

            try
            {
                if (hwnd == IntPtr.Zero) return;
                ShowWindow(hwnd, SwMaximize);
                if (SetForegroundWindow(hwnd)) return;

                IntPtr fg = GetForegroundWindow();
                uint fgThread = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
                uint curThread = GetCurrentThreadId();
                if (fgThread != 0 && fgThread != curThread)
                {
                    AttachThreadInput(curThread, fgThread, true);
                    try
                    {
                        ShowWindow(hwnd, SwMaximize);
                        SetForegroundWindow(hwnd);
                    }
                    finally
                    {
                        AttachThreadInput(curThread, fgThread, false);
                    }
                }
            }
            catch { }
        }

        /// <summary>저장된 Excel 파일을 최대화 상태로 연다.</summary>
        internal static void OpenFileMaximized(string filePath)
        {
            Process.Start(new ProcessStartInfo(filePath)
            {
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Maximized
            });
        }

        /// <summary>DataTable 전체를 2차원 배열 청크(기본 10,000행)로 워크시트에 고속 출력한다.</summary>
        internal static void WriteDataTableFast(Excel.Worksheet ws, DataTable dt, int chunkSize = 10000)
        {
            int colCount = dt.Columns.Count;
            if (colCount == 0) return;

            var header = new object[1, colCount];
            for (int c = 0; c < colCount; c++) header[0, c] = dt.Columns[c].ColumnName;
            ws.Range(ws.Cells[1, 1], ws.Cells[1, colCount]).Value2 = header;
            ws.Range(ws.Cells[1, 1], ws.Cells[1, colCount]).Font.Bold = true;

            int totalRows = dt.Rows.Count;
            int written = 0;
            while (written < totalRows)
            {
                int batch = Math.Min(chunkSize, totalRows - written);
                var data = new object[batch, colCount];
                for (int r = 0; r < batch; r++)
                {
                    var row = dt.Rows[written + r];
                    for (int c = 0; c < colCount; c++)
                    {
                        var val = row[c];
                        data[r, c] = val == null || val == DBNull.Value ? "" : Convert.ToString(val) ?? "";
                    }
                }
                int startRow = written + 2;
                ws.Range(ws.Cells[startRow, 1], ws.Cells[startRow + batch - 1, colCount]).Value2 = data;
                written += batch;
            }
            try { ws.Columns.AutoFit(); } catch { }
        }
    }
}
