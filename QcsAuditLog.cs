using System;
using System.Collections.Generic;
using System.Globalization;
using System.Data;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace QCS;

internal static class QcsAuditLog
{
    internal const string ScreenOpened = "SCREEN_OPENED";
    internal const string ChangeCompleted = "CHANGE_COMPLETED";

    internal sealed record ProgramInfo(string Id, string Name);

    internal sealed record Entry(string Id, DateTimeOffset OccurredAt, string UserId, string UserName,
        ProgramInfo Program, string EventType, string Action, string? Target, int? AffectedCount, string DetailsJson);

    // Called by DB deployment for each module that stores audit events.
    internal static void InitializeStorage(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS main.qhs_audith_hist (
                qhs_audith_id TEXT NOT NULL PRIMARY KEY,
                qhs_audith_datetime TEXT NOT NULL,
                qhs_audith_user_id TEXT NOT NULL,
                qhs_audith_user_name TEXT NOT NULL,
                qhs_audith_program_id TEXT NOT NULL,
                qhs_audith_program_name TEXT NOT NULL,
                qhs_audith_event_type TEXT NOT NULL,
                qhs_audith_action TEXT NOT NULL,
                qhs_audith_target TEXT,
                qhs_audith_count INTEGER,
                qhs_audith_detail_json TEXT NOT NULL,
                CHECK (
                    (qhs_audith_event_type = 'SCREEN_OPENED' AND qhs_audith_count IS NULL)
                    OR (qhs_audith_event_type = 'CHANGE_COMPLETED' AND qhs_audith_count IS NOT NULL AND qhs_audith_count > 0)
                )
            );
            CREATE INDEX IF NOT EXISTS main.qhs_audith_datetime_idx
                ON qhs_audith_hist (qhs_audith_datetime, qhs_audith_id);
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    internal static void RecordScreenOpened(QcsUser user, ProgramInfo program)
    {
        using var connection = new SqliteConnection(DatabaseManager.GetConnectionString("common"));
        connection.Open();
        RecordScreenOpened(connection, user, program);
    }

    internal static void RecordScreenOpened(SqliteConnection connection, QcsUser user, ProgramInfo program)
        => Insert(connection, null, user, program, ScreenOpened, ScreenOpened, null, null, null);

    // Call once per completed operation, after all business writes and before committing their transaction.
    // The caller owns the transaction and must roll it back if this insert fails.
    internal static void RecordCompletedChange(SqliteTransaction transaction, QcsUser user, ProgramInfo program,
        string action, string? target, int affectedCount, object? details = null)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        ArgumentException.ThrowIfNullOrWhiteSpace(action);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(affectedCount);
        var connection = transaction.Connection ?? throw new InvalidOperationException("감사 로그에 활성 트랜잭션이 필요합니다.");
        Insert(connection, transaction, user, program, ChangeCompleted, action, target, affectedCount, details);
    }

    internal static void RecordChange(System.Windows.DependencyObject view, SqliteTransaction transaction,
        string program, string action, string? target, int affectedCount, object? details = null)
    {
        if (affectedCount <= 0) return;
        var user = RequireActor(view);
        RecordCompletedChange(transaction, user, MainWindow.AuditProgram(program), action, target, affectedCount, details);
    }

    internal static QcsUser RequireActor(System.Windows.DependencyObject view)
    {
        for (var window = System.Windows.Window.GetWindow(view); window != null; window = window.Owner)
            if (window is MainWindow main && main.GetCurrentUser() is { } user)
                return user;
        throw new InvalidOperationException("감사 로그 작업자를 확인할 수 없습니다.");
    }

    internal static bool IsSensitiveTarget(string? target) =>
        !string.IsNullOrEmpty(target) &&
        (target.Contains("API_KEY", StringComparison.OrdinalIgnoreCase) ||
         target.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
         target.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) ||
         target.Contains("TOKEN", StringComparison.OrdinalIgnoreCase));

    internal static object[] DescribeRows(DataTable table, bool includeValues, params string[] keys) =>
        DescribeRows(table, includeValues, null, 200, keys);

    internal static object[] DescribeRows(DataTable table, bool includeValues,
        Func<string, bool>? maskTarget, int maxEntries, params string[] keys)
    {
        var changes = new List<object>();
        int totalChanges = 0;
        foreach (DataRow row in table.Rows)
        {
            if (row.RowState is not (DataRowState.Added or DataRowState.Modified or DataRowState.Deleted)) continue;
            string? Value(DataColumn column, DataRowVersion version) =>
                row.HasVersion(version) && row[column, version] is not DBNull
                    ? Convert.ToString(row[column, version], CultureInfo.InvariantCulture) : null;
            var version = row.RowState == DataRowState.Added ? DataRowVersion.Current : DataRowVersion.Original;
            string target = string.Join("/", keys.Where(table.Columns.Contains)
                .Select(key => Convert.ToString(row[key, version], CultureInfo.InvariantCulture))
                .Where(v => !string.IsNullOrEmpty(v)));
            bool masked = maskTarget != null && maskTarget(target);
            foreach (DataColumn column in table.Columns)
            {
                var before = Value(column, DataRowVersion.Original);
                var after = Value(column, DataRowVersion.Current);
                if (before == after) continue;
                totalChanges++;
                if (maxEntries > 0 && changes.Count >= maxEntries) continue;
                string? oldVal = !includeValues ? null : masked && !string.IsNullOrEmpty(before) ? "***" : before;
                string? newVal = !includeValues ? null : masked && !string.IsNullOrEmpty(after) ? "***" : after;
                changes.Add(new { target, field = column.ColumnName, old = oldVal,
                    @new = newVal, operation = row.RowState.ToString() });
            }
        }
        if (maxEntries > 0 && totalChanges > maxEntries)
        {
            changes.Add(new
            {
                target = "(요약)",
                field = $"외 {totalChanges - maxEntries:N0}건 생략",
                old = (string?)null,
                @new = $"총 {totalChanges:N0}건 중 상위 {maxEntries:N0}건만 기록",
                operation = "TRUNCATED"
            });
        }
        return changes.ToArray();
    }

    private static void Insert(SqliteConnection connection, SqliteTransaction? transaction, QcsUser user,
        ProgramInfo program, string eventType, string action, string? target, int? affectedCount, object? details)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(program);
        ArgumentException.ThrowIfNullOrWhiteSpace(user.WindowsId);
        ArgumentException.ThrowIfNullOrWhiteSpace(program.Id);
        ArgumentException.ThrowIfNullOrWhiteSpace(program.Name);

        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO main.qhs_audith_hist (
                qhs_audith_id, qhs_audith_datetime, qhs_audith_user_id, qhs_audith_user_name,
                qhs_audith_program_id, qhs_audith_program_name, qhs_audith_event_type,
                qhs_audith_action, qhs_audith_target, qhs_audith_count, qhs_audith_detail_json
            ) VALUES (
                $id, $when, $userId, $userName, $programId, $programName, $eventType,
                $action, $target, $count, $details
            );
            """;
        command.Parameters.AddWithValue("$id", Guid.NewGuid().ToString("N"));
        command.Parameters.AddWithValue("$when", Timestamp(DateTimeOffset.UtcNow));
        command.Parameters.AddWithValue("$userId", user.WindowsId);
        command.Parameters.AddWithValue("$userName", user.Name);
        command.Parameters.AddWithValue("$programId", program.Id);
        command.Parameters.AddWithValue("$programName", program.Name);
        command.Parameters.AddWithValue("$eventType", eventType);
        command.Parameters.AddWithValue("$action", action);
        command.Parameters.AddWithValue("$target", (object?)target ?? DBNull.Value);
        command.Parameters.AddWithValue("$count", (object?)affectedCount ?? DBNull.Value);
        string detailsJson = details == null ? "{}" : JsonSerializer.Serialize(details);
        const int maxDetailBytes = 256 * 1024;
        if (detailsJson.Length > maxDetailBytes)
        {
            detailsJson = JsonSerializer.Serialize(new
            {
                truncated = true,
                originalLength = detailsJson.Length,
                summary = $"상세 로그 용량 초과({detailsJson.Length:N0}자)로 요약 저장됨",
                affectedCount
            });
        }
        command.Parameters.AddWithValue("$details", detailsJson);
        command.ExecuteNonQuery();
    }

    internal static List<Entry> Read(SqliteConnection connection, DateTimeOffset? from = null, DateTimeOffset? until = null)
    {
        var entries = new List<Entry>();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1 FROM main.sqlite_master WHERE type = 'table' AND name = 'qhs_audith_hist'";
        if (command.ExecuteScalar() is null) return entries;

        command.CommandText = """
            SELECT qhs_audith_id, qhs_audith_datetime, qhs_audith_user_id, qhs_audith_user_name,
                qhs_audith_program_id, qhs_audith_program_name, qhs_audith_event_type,
                qhs_audith_action, qhs_audith_target, qhs_audith_count, qhs_audith_detail_json
            FROM main.qhs_audith_hist WHERE 1=1
            """;
        if (from.HasValue)
        {
            command.CommandText += " AND qhs_audith_datetime >= $from";
            command.Parameters.AddWithValue("$from", Timestamp(from.Value));
        }
        if (until.HasValue)
        {
            command.CommandText += " AND qhs_audith_datetime < $until";
            command.Parameters.AddWithValue("$until", Timestamp(until.Value));
        }
        command.CommandText += " ORDER BY qhs_audith_datetime DESC, qhs_audith_id DESC";

        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            entries.Add(new Entry(reader.GetString(0), DateTimeOffset.ParseExact(reader.GetString(1), "O",
                CultureInfo.InvariantCulture), reader.GetString(2), reader.GetString(3),
                new ProgramInfo(reader.GetString(4), reader.GetString(5)), reader.GetString(6), reader.GetString(7),
                reader.IsDBNull(8) ? null : reader.GetString(8), reader.IsDBNull(9) ? null : reader.GetInt32(9),
                reader.GetString(10)));
        }
        return entries;
    }

    private static string Timestamp(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
}
