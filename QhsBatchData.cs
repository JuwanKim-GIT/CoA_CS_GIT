using System.Data;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using Microsoft.VisualBasic.FileIO;

namespace QCS;

// 일괄등록 전용. SQL 식별자는 파일에서 가져오지 않고 아래 두 목록에서만 선택한다.
internal sealed class QhsBatchData
{
    internal static readonly QhsBatchData Items = new("pt2_mstr",
        ["pt2_domain", "pt2_part", "pt2_part_type", "pt2_desc1", "pt2_desc2",
         "pt2_color_code", "pt2_um", "pt2_alt_um1", "pt2_conv1", "pt2_shelf",
         "pt2_mfg_part", "pt2_prod_line", "pt2_deci1"]);

    internal static readonly QhsBatchData Codes = new("zx_code_mstr",
        ["zx_code_fldname", "zx_code_value", "zx_code_cmmt", "zx_code_desc1",
         "zx_code_desc2", "zx_code_char1", "zx_code_char2"],
        ["Field Name", "Code Value", "Comment", "Description1", "Description2", "Char#1", "Char#2"]);

    private readonly string _table;
    private readonly string[] _fields;
    internal string[] Columns { get; }

    private QhsBatchData(string table, string[] fields, string[]? labels = null)
    {
        _table = table;
        _fields = fields;
        Columns = labels ?? fields;
    }

    internal static List<string[]> ReadText(string text, string delimiter)
    {
        using var parser = new TextFieldParser(new StringReader(text.TrimStart('\uFEFF')))
        {
            HasFieldsEnclosedInQuotes = true,
            TrimWhiteSpace = true
        };
        parser.SetDelimiters(delimiter);
        var rows = new List<string[]>();
        while (!parser.EndOfData)
        {
            try
            {
                if (parser.ReadFields() is { } cells) rows.Add(cells);
            }
            catch (MalformedLineException ex)
            {
                throw new InvalidDataException($"{ex.LineNumber}행의 큰따옴표와 구분자를 확인하세요.", ex);
            }
        }
        return rows;
    }

    internal static List<string[]> ReadFile(string path)
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is not (".xlsx" or ".xls"))
        {
            string content;
            try { content = File.ReadAllText(path, new UTF8Encoding(false, true)); }
            catch (DecoderFallbackException) { content = File.ReadAllText(path, Encoding.GetEncoding(949)); }
            return ReadText(content, ext == ".csv" ? "," : "\t");
        }

        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = ExcelDataReader.ExcelReaderFactory.CreateReader(stream);
        var rows = new List<string[]>();
        while (reader.Read())
        {
            var cells = new string[reader.FieldCount];
            for (int i = 0; i < cells.Length; i++)
            {
                object? value = reader.GetValue(i);
                cells[i] = value is DateTime date
                    ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                    : Convert.ToString(value, CultureInfo.InvariantCulture) ?? "";
            }
            rows.Add(cells);
        }
        return rows;
    }

    private int ColumnIndex(string cell)
    {
        string name = cell.Trim();
        for (int i = 0; i < Columns.Length; i++)
            if (name.Equals(Columns[i], StringComparison.OrdinalIgnoreCase) ||
                name.Equals(_fields[i], StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    internal void Append(DataTable target, List<string[]> input)
    {
        int start = input.FindIndex(row => row.Any(c => !string.IsNullOrWhiteSpace(c)));
        if (start < 0) return;
        var map = input[start].Select(ColumnIndex).ToArray();
        bool hasHeader = map.Contains(0) || map.Contains(1) || map.Count(i => i >= 0) >= 2;
        if (hasHeader)
        {
            if (!map.Contains(0) || !map.Contains(1))
                throw new InvalidDataException($"머리글에 {Columns[0]}, {Columns[1]} 열이 모두 필요합니다.");
            var duplicate = map.Where(i => i >= 0).GroupBy(i => i).FirstOrDefault(g => g.Count() > 1);
            if (duplicate != null) throw new InvalidDataException($"{Columns[duplicate.Key]} 열이 중복되었습니다.");
            start++;
        }
        else map = Enumerable.Range(0, Columns.Length).ToArray();

        for (int r = start; r < input.Count; r++)
        {
            var cells = input[r];
            if (cells.All(string.IsNullOrWhiteSpace)) continue;
            var row = target.NewRow();
            // 누락된 열은 DBNull로 두고, 입력한 빈 셀은 ""로 구별한다.
            for (int c = 0; c < Math.Min(cells.Length, map.Length); c++)
                if (map[c] >= 0) row[Columns[map[c]]] = cells[c].Trim();
            target.Rows.Add(row);
        }
    }

    internal List<QhsBatchRowOutcome> Apply(SqliteTransaction tx, List<DataRow> rows)
    {
        var db = tx.Connection ?? throw new InvalidOperationException("DB 연결이 닫혔습니다.");
        var outcomes = new List<QhsBatchRowOutcome>(rows.Count);
        bool item = this == Items;
        foreach (var row in rows)
        {
            string Value(int i) => (row.Field<string>(Columns[i]) ?? "").Trim();
            if (row.IsNull(Columns[0]) || row.IsNull(Columns[1]))
            {
                outcomes.Add(new(row, "", $"{Columns[0]}, {Columns[1]} 열을 확인하세요."));
                continue;
            }
            int required = item ? 1 : 0;
            if (Value(required).Length == 0)
            {
                outcomes.Add(new(row, "", $"{Columns[required]} 값이 비어 있습니다."));
                continue;
            }

            using var check = db.CreateCommand();
            check.Transaction = tx;
            check.CommandText = item
                ? @"SELECT pt2_part FROM pt2_mstr WHERE pt2_domain = $a AND
                    (pt2_part = $b OR COALESCE(NULLIF(LTRIM(pt2_part,'0'),''),'0') = $part) LIMIT 1"
                : "SELECT zx_code_value FROM zx_code_mstr WHERE zx_code_fldname = $a AND zx_code_value = $b LIMIT 1";
            check.Parameters.AddWithValue("$a", Value(0));
            check.Parameters.AddWithValue("$b", Value(1));
            if (item)
            {
                string part = Value(1).TrimStart('0');
                check.Parameters.AddWithValue("$part", part.Length == 0 ? "0" : part);
            }
            object? existing = check.ExecuteScalar();
            using var command = db.CreateCommand();
            command.Transaction = tx;
            if (existing != null)
            {
                var set = new List<string>();
                for (int i = 2; i < Columns.Length; i++)
                {
                    if (row.IsNull(Columns[i])) continue;
                    set.Add($"{_fields[i]} = $v{i}");
                    command.Parameters.AddWithValue($"$v{i}", Value(i));
                }
                if (set.Count == 0)
                {
                    outcomes.Add(new(row, "변경없음", ""));
                    continue;
                }
                command.CommandText = $"UPDATE {_table} SET {string.Join(", ", set)} WHERE {_fields[0]} = $a AND {_fields[1]} = $b";
                command.Parameters.AddWithValue("$a", Value(0));
                command.Parameters.AddWithValue("$b", existing);
            }
            else
            {
                var parameters = new string[Columns.Length];
                for (int i = 0; i < Columns.Length; i++)
                {
                    parameters[i] = $"$v{i}";
                    command.Parameters.AddWithValue(parameters[i], Value(i));
                }
                command.CommandText = $"INSERT INTO {_table} ({string.Join(",", _fields)}) VALUES ({string.Join(",", parameters)})";
            }
            command.ExecuteNonQuery();
            outcomes.Add(new(row, existing == null ? "신규" : "수정", ""));
        }
        return outcomes;
    }
}
