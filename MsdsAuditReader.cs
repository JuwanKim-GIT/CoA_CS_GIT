using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace QCS;

internal static class MsdsAuditReader
{
    internal sealed record Entry(long Id, string Code, string When, string User, string Type, string Content, long LogId)
    {
        public string Operation => Type switch
        {
            "NEW" => "신규 등록", "REV" => "개정 등록", "EDIT" => "일반 수정", _ => Type
        };
    }

    internal sealed record Change(string Record, string Field, string? Before, string? After);

    internal static List<Entry> Read(SqliteConnection db, long? id = null,
        DateTime? from = null, DateTime? until = null)
    {
        using var cmd = db.CreateCommand();
        var conditions = new List<string>();
        if (id.HasValue) { conditions.Add("audit_log_msds_id=$id"); cmd.Parameters.AddWithValue("$id", id.Value); }
        if (from.HasValue) { conditions.Add("audit_log_datetime >= $from"); cmd.Parameters.AddWithValue("$from", from.Value.ToString("yyyy-MM-dd HH:mm:ss")); }
        if (until.HasValue) { conditions.Add("audit_log_datetime < $until"); cmd.Parameters.AddWithValue("$until", until.Value.ToString("yyyy-MM-dd HH:mm:ss")); }
        cmd.CommandText = @"SELECT audit_log_msds_id, audit_log_graco_code, audit_log_datetime,
            audit_log_user_id, audit_log_action, audit_log_content, audit_log_log_id FROM audit_log_hist"
            + (conditions.Count == 0 ? "" : " WHERE " + string.Join(" AND ", conditions))
            + " ORDER BY audit_log_datetime, rowid";
        using var reader = cmd.ExecuteReader();
        var entries = new List<Entry>();
        while (reader.Read())
        {
            string T(int index) => reader.IsDBNull(index) ? "" : Convert.ToString(reader.GetValue(index)) ?? "";
            string content = T(5);
            string type = T(4) == "UPDATE" ? "EDIT" : T(4);
            try
            {
                using var json = JsonDocument.Parse(content);
                if (json.RootElement.ValueKind == JsonValueKind.Object &&
                    json.RootElement.TryGetProperty("registration_type", out var property))
                    type = property.GetString() ?? type;
            }
            catch (JsonException) { }
            entries.Add(new(long.TryParse(T(0), out var key) ? key : 0, T(1), T(2), T(3), type, content, reader.GetInt64(6)));
        }
        return entries;
    }

    internal static string FieldName(string field) => field.EndsWith("_mod", StringComparison.Ordinal)
        ? field[..^4] : field.EndsWith("_ai", StringComparison.Ordinal) ? field[..^3] : field;

    internal static List<Change> ReadChanges(Entry entry)
    {
        var result = new List<Change>();
        try
        {
            using var doc = JsonDocument.Parse(entry.Content);
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("changes", out var changes) || changes.ValueKind != JsonValueKind.Array)
                return result;
            foreach (var row in changes.EnumerateArray())
            {
                string? Get(string name) => row.TryGetProperty(name, out var value) &&
                    value.ValueKind != JsonValueKind.Null ? value.ToString() : null;
                string? table = Get("table"), record = Get("record_id"), field = Get("field");
                if (table is not ("msds_mstr" or "msds_comp_dtl") || field == null ||
                    (table == "msds_mstr" && record != entry.Id.ToString())) continue;
                result.Add(new(table == "msds_mstr" ? "" : record ?? "", field, Get("old"), Get("new")));
            }
        }
        catch (JsonException) { }
        return result;
    }

    internal static string Display(string? value) => value == null ? "—" : value.Length == 0 ? "(공란)" : value;
}
