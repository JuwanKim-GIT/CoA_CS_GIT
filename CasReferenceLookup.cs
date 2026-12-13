using Microsoft.Data.Sqlite;

namespace QCS;

internal static class CasReferenceLookup
{
    // 순서는 대장 AE:AJ와 등록·관리 화면의 참조자료 표시 순서다.
    internal static readonly string[] Types = ["인체", "사고", "제한", "중점", "잔류", "배출량"];

    internal static string Key(string? number)
    {
        string key = (number ?? "").Trim().Replace(" ", "");
        return key == "-" || key.Equals("NA", StringComparison.OrdinalIgnoreCase) ||
               key.Equals("NA--", StringComparison.OrdinalIgnoreCase) ? "" : key;
    }

    internal static Dictionary<string, Dictionary<string, string>> Read(
        SqliteConnection db, IEnumerable<string>? numbers = null)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        if (numbers == null) ReadRows(null);
        else
            foreach (var chunk in numbers.Select(Key).Where(n => n.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Chunk(500))
                ReadRows(chunk);
        return result;

        void ReadRows(string[]? keys)
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT casref_cas_no, casref_type, casref_value FROM casref_mstr";
            if (keys != null)
            {
                var names = new string[keys.Length];
                for (int i = 0; i < keys.Length; i++)
                {
                    names[i] = "$cas" + i;
                    cmd.Parameters.AddWithValue(names[i], keys[i]);
                }
                cmd.CommandText += $" WHERE REPLACE(TRIM(casref_cas_no, ' ' || char(9,10,13)), ' ', '') COLLATE NOCASE IN ({string.Join(",", names)})";
            }
            cmd.CommandText += " ORDER BY casref_id";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(0) || reader.IsDBNull(1)) continue;
                string cas = Key(reader.GetString(0)), type = reader.GetString(1);
                if (cas.Length == 0 || !Types.Contains(type)) continue;
                if (!result.TryGetValue(cas, out var byType)) result[cas] = byType = new();
                // 관리 화면·대장과 동일하게 첫 행을 사용한다. 첫 값이 비어 있어도 뒤 행으로 대체하지 않는다.
                byType.TryAdd(type, reader.IsDBNull(2) ? "" : reader.GetString(2));
            }
        }
    }
}
