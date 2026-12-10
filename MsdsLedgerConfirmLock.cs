using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;

namespace QCS
{
    /// <summary>
    /// 대장 개정 확정 진행 중(최대 3분) 타 PC의 MSDS 등록·수정·삭제 저장을 차단하는 공유 잠금.
    /// 별도 테이블 없이 기존 zx_code_mstr(MSDS_LEDGER_CONFIRM_LOCK / ACTIVE)을 사용한다.
    /// </summary>
    internal static class MsdsLedgerConfirmLock
    {
        private const string FieldName = "MSDS_LEDGER_CONFIRM_LOCK";
        private const string CodeValue = "ACTIVE";

        internal static bool TryAcquire(string actorName, long revisionNumber, TimeSpan duration, out string token, out string busyMessage)
        {
            token = "";
            busyMessage = "";
            string safeActor = string.IsNullOrWhiteSpace(actorName) ? Environment.UserName : actorName.Trim();
            string newToken = Guid.NewGuid().ToString("N");
            DateTimeOffset now = DateTimeOffset.UtcNow;
            DateTimeOffset expires = now.Add(duration);

            using var conn = new SqliteConnection(DatabaseManager.GetConnectionString("common"));
            conn.Open();
            using var tx = conn.BeginTransaction();

            string? current = ReadRaw(conn, tx);
            if (TryParseActive(current, now, out string holder, out _, out _, out long holderRevision))
            {
                busyMessage = FormatBusyMessage(holder, holderRevision);
                return false;
            }

            string payload = $"{safeActor}|{expires.ToString("O", CultureInfo.InvariantCulture)}|{newToken}|{revisionNumber}";
            WriteRaw(conn, tx, payload);
            tx.Commit();
            token = newToken;
            return true;
        }

        internal static void Renew(string token)
        {
            using var conn = new SqliteConnection(DatabaseManager.GetConnectionString("common"));
            conn.Open();
            using var tx = conn.BeginTransaction();
            var now = DateTimeOffset.UtcNow;
            string? current = ReadRaw(conn, tx);
            if (!TryParseActive(current, now, out _, out _, out string owner, out _) || owner != token)
                throw new InvalidOperationException("개정 확정 잠금이 만료되었습니다. 최신 상태를 확인한 후 다시 진행해 주세요.");

            var parts = current!.Split('|');
            parts[1] = now.AddMinutes(3).ToString("O", CultureInfo.InvariantCulture);
            WriteRaw(conn, tx, string.Join("|", parts));
            tx.Commit();
        }

        internal static void Release(string? token)
        {
            if (string.IsNullOrWhiteSpace(token)) return;
            try
            {
                using var conn = new SqliteConnection(DatabaseManager.GetConnectionString("common"));
                conn.Open();
                using var tx = conn.BeginTransaction();
                string? current = ReadRaw(conn, tx);
                if (!string.IsNullOrWhiteSpace(current))
                {
                    var parts = current.Split('|');
                    if (parts.Length >= 3 && string.Equals(parts[2], token, StringComparison.Ordinal))
                    {
                        WriteRaw(conn, tx, "");
                        tx.Commit();
                    }
                }
            }
            catch { }
        }

        internal static void ThrowIfLocked()
        {
            while (true)
            {
                DateTimeOffset now = DateTimeOffset.UtcNow;
                string? busyMessage = null;
                using (var conn = new SqliteConnection(DatabaseManager.GetConnectionString("common")))
                {
                    conn.Open();
                    string? current = ReadRaw(conn, null);
                    if (TryParseActive(current, now, out string holder, out _, out _, out long holderRevision))
                        busyMessage = FormatBusyMessage(holder, holderRevision);
                }
                if (busyMessage == null) return;
                if (!ShowRetryCancelDialog(busyMessage))
                    throw new OperationCanceledException("대장 개정 확정 진행 중으로 작업을 취소했습니다.");
            }
        }

        internal static bool ShowRetryCancelDialog(string message)
        {
            var app = System.Windows.Application.Current;
            if (app?.Dispatcher == null) return false;
            return app.Dispatcher.Invoke(() =>
            {
                bool retry = false;
                var dialog = new Window
                {
                    Title = "대장 개정 확정 진행 중",
                    Width = 440,
                    SizeToContent = SizeToContent.Height,
                    ResizeMode = ResizeMode.NoResize,
                    WindowStartupLocation = WindowStartupLocation.CenterOwner,
                    ShowInTaskbar = false,
                    Owner = app.MainWindow is { IsVisible: true } main ? main : null
                };
                var root = new StackPanel { Margin = new Thickness(20) };
                root.Children.Add(new TextBlock
                {
                    Text = message,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 13,
                    Margin = new Thickness(0, 0, 0, 18)
                });
                var buttons = new StackPanel
                {
                    Orientation = System.Windows.Controls.Orientation.Horizontal,
                    HorizontalAlignment = System.Windows.HorizontalAlignment.Right
                };
                var retryBtn = new System.Windows.Controls.Button
                {
                    Content = "재시도",
                    Width = 88,
                    Height = 30,
                    IsDefault = true,
                    Margin = new Thickness(0, 0, 8, 0)
                };
                retryBtn.Click += (_, _) => { retry = true; dialog.DialogResult = true; };
                var cancelBtn = new System.Windows.Controls.Button
                {
                    Content = "취소",
                    Width = 88,
                    Height = 30,
                    IsCancel = true
                };
                buttons.Children.Add(retryBtn);
                buttons.Children.Add(cancelBtn);
                root.Children.Add(buttons);
                dialog.Content = root;
                dialog.ShowDialog();
                return retry;
            });
        }

        private static string FormatBusyMessage(string holder, long revisionNumber) =>
            revisionNumber > 0
                ? $"현재 {holder}님이 대장 개정 확정(REV {revisionNumber:D4})을 진행 중입니다.\n확정이 완료된 후 다시 시도해 주세요."
                : $"현재 {holder}님이 대장 개정 확정을 진행 중입니다.\n확정이 완료된 후 다시 시도해 주세요.";

        private static string? ReadRaw(SqliteConnection conn, SqliteTransaction? tx)
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT zx_code_cmmt FROM zx_code_mstr WHERE zx_code_fldname = $fld AND COALESCE(zx_code_value, '') = $val LIMIT 1";
            cmd.Parameters.AddWithValue("$fld", FieldName);
            cmd.Parameters.AddWithValue("$val", CodeValue);
            object? obj = cmd.ExecuteScalar();
            return obj == null || obj == DBNull.Value ? null : Convert.ToString(obj);
        }

        private static void WriteRaw(SqliteConnection conn, SqliteTransaction tx, string value)
        {
            using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = "UPDATE zx_code_mstr SET zx_code_cmmt = $val WHERE zx_code_fldname = $fld AND COALESCE(zx_code_value, '') = $code";
            upd.Parameters.AddWithValue("$fld", FieldName);
            upd.Parameters.AddWithValue("$code", CodeValue);
            upd.Parameters.AddWithValue("$val", value);
            if (upd.ExecuteNonQuery() > 0) return;

            using var ins = conn.CreateCommand();
            ins.Transaction = tx;
            ins.CommandText = "INSERT INTO zx_code_mstr (zx_code_fldname, zx_code_value, zx_code_cmmt, zx_code_desc1, zx_code_desc2) VALUES ($fld, $code, $val, '대장 개정 확정 잠금', '')";
            ins.Parameters.AddWithValue("$fld", FieldName);
            ins.Parameters.AddWithValue("$code", CodeValue);
            ins.Parameters.AddWithValue("$val", value);
            ins.ExecuteNonQuery();
        }

        private static bool TryParseActive(string? raw, DateTimeOffset now, out string holder, out DateTimeOffset expires, out string token, out long revisionNumber)
        {
            holder = "";
            expires = DateTimeOffset.MinValue;
            token = "";
            revisionNumber = 0;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            var parts = raw.Split('|');
            if (parts.Length < 3) return false;
            if (!DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out expires))
                return false;
            if (expires <= now) return false;
            holder = parts[0];
            token = parts[2];
            if (parts.Length >= 4) long.TryParse(parts[3], out revisionNumber);
            return true;
        }
    }
}
