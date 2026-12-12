using System;
using System.Data;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace QCS;

internal static class MsdsStoredAnalysisReader
{
    private sealed record Correction(string Id, int Version, string Instruction, string Kind,
        int Sequence, string Before, string After, string Status, string Original);

    // Fetch all matching steps once, retaining the original execution order within each field.
    private static Dictionary<(string Key, string Cas, string Name), List<Correction>> ReadHistory(
        SqliteConnection db, long id)
    {
        var history = new Dictionary<(string, string, string), List<Correction>>();
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT d.ai_applyd_target_item_key, d.ai_applyd_cas_no, d.ai_applyd_ingredient_name,
                   d.ai_applyd_learning_id, d.ai_applyd_learning_version, d.ai_applyd_instruction,
                   d.ai_applyd_rule_type, d.ai_applyd_sequence, d.ai_applyd_value_before,
                   d.ai_applyd_value_after, d.ai_applyd_status, d.ai_applyd_value_ai
              FROM ai_apply_mstr a JOIN ai_applyd_det d ON d.ai_applyd_apply_id = a.ai_apply_id
             WHERE a.ai_apply_msds_id = $id
             ORDER BY a.ai_apply_id, d.ai_applyd_execution_order
            """;
        cmd.Parameters.AddWithValue("$id", id);
        using var reader = cmd.ExecuteReader();
        string Text(int i) => reader.IsDBNull(i) ? "" : Convert.ToString(reader.GetValue(i)) ?? "";
        int Number(int i) => int.TryParse(Text(i), out int n) ? n : 0;
        while (reader.Read())
        {
            var key = (Text(0), Text(1), Text(2));
            if (!history.TryGetValue(key, out var steps)) history[key] = steps = new();
            steps.Add(new(Text(3), Number(4), Text(5), Text(6), Number(7),
                          Text(8), Text(9), Text(10), Text(11)));
        }
        return history;
    }

    internal static string CasKey(string cas) => cas.Trim().Replace(" ", "");

    internal static Dictionary<string, Dictionary<string, List<string>>> ReadReferences(
        SqliteConnection db, IEnumerable<string> numbers)
    {
        var result = new Dictionary<string, Dictionary<string, List<string>>>(StringComparer.Ordinal);
        foreach (var chunk in numbers.Select(CasKey).Where(n => n.Length != 0).Distinct().Chunk(500))
        {
            using var cmd = db.CreateCommand();
            var names = new string[chunk.Length];
            for (int i = 0; i < chunk.Length; i++)
            {
                names[i] = "$cas" + i;
                cmd.Parameters.AddWithValue(names[i], chunk[i]);
            }
            cmd.CommandText = $"""
                SELECT REPLACE(TRIM(casref_cas_no), ' ', ''), casref_type, casref_value
                  FROM casref_mstr
                 WHERE REPLACE(TRIM(casref_cas_no), ' ', '') IN ({string.Join(",", names)})
                   AND casref_type IN ('인체','사고','제한','중점','잔류','배출량')
                 ORDER BY casref_id
                """;
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
            {
                if (reader.IsDBNull(2) || string.IsNullOrWhiteSpace(reader.GetString(2))) continue;
                string cas = reader.GetString(0), type = reader.GetString(1), value = reader.GetString(2);
                if (!result.TryGetValue(cas, out var found)) result[cas] = found = new();
                if (!found.TryGetValue(type, out var entries)) found[type] = entries = new();
                if (!entries.Contains(value)) entries.Add(value);
            }
        }
        return result;
    }

    internal static Dictionary<(string, int), string> ReadRuleNames(SqliteConnection db)
    {
        var names = new Dictionary<(string, int), string>();
        try
        {
            using var cmd = db.CreateCommand();
            cmd.CommandText = "SELECT ai_learning_id, ai_learning_version, ai_learning_name FROM ai_learning_mstr";
            using var reader = cmd.ExecuteReader();
            while (reader.Read())
                if (!reader.IsDBNull(2) && !string.IsNullOrWhiteSpace(reader.GetString(2)))
                    names[(reader.GetString(0), Convert.ToInt32(reader.GetValue(1)))] = reader.GetString(2);
        }
        catch (SqliteException) { /* Fall back to the stored rule ID. */ }
        return names;
    }

    internal static MsdsUnifiedMemory? ReadPrior(SqliteConnection db, string type, string code, long? beforeId = null)
    {
        // Registration compares with the latest stored document. Management compares with its predecessor.
        using var master = db.CreateCommand();
        string condition = beforeId.HasValue ? "msds_msds_id < $id" : "msds_is_latest = 'Y'";
        master.CommandText = $"""
            SELECT * FROM msds_mstr WHERE msds_material_type=$type AND msds_graco_code=$code
              AND {condition} AND COALESCE(msds_is_deleted,0)=0
            ORDER BY msds_msds_id DESC LIMIT 1
            """;
        master.Parameters.AddWithValue("$type", type);
        master.Parameters.AddWithValue("$code", code);
        if (beforeId.HasValue) master.Parameters.AddWithValue("$id", beforeId.Value);
        var header = ReadRows(master);
        if (header.Rows.Count == 0) return null;
        long id = Convert.ToInt64(header.Rows[0]["msds_msds_id"]);
        using var details = db.CreateCommand();
        details.CommandText = "SELECT * FROM msds_comp_dtl WHERE msds_comp_parent_msds_id=$id ORDER BY msds_comp_sort_order";
        details.Parameters.AddWithValue("$id", id);
        return ReadStored(db, id, header.Rows[0], ReadRows(details), includeHistory: false);
    }

    // Avoid schema and key discovery by DataTable.Load for these read-only snapshots.
    private static DataTable ReadRows(SqliteCommand command)
    {
        using var reader = command.ExecuteReader();
        var table = new DataTable();
        for (int i = 0; i < reader.FieldCount; i++) table.Columns.Add(reader.GetName(i), typeof(object));
        var values = new object[reader.FieldCount];
        while (reader.Read())
        {
            reader.GetValues(values);
            table.Rows.Add(values);
        }
        return table;
    }

    internal static string ReadGhsPictograms(SqliteConnection db, long msdsId)
    {
        using var cmd = db.CreateCommand();
        cmd.CommandText = """
            SELECT d.ai_applyd_value_final
            FROM ai_applyd_det d
            JOIN ai_apply_mstr a ON a.ai_apply_id = d.ai_applyd_apply_id
            WHERE a.ai_apply_msds_id = $id AND d.ai_applyd_field_code = $field
              AND d.ai_applyd_status = 'APPLIED'
            ORDER BY a.ai_apply_id DESC, d.ai_applyd_execution_order DESC
            LIMIT 1
            """;
        cmd.Parameters.AddWithValue("$id", msdsId);
        cmd.Parameters.AddWithValue("$field", MsdsNaturalInstructionEngine.GhsField);
        return Convert.ToString(cmd.ExecuteScalar()) ?? "";
    }

    internal static MsdsUnifiedMemory ReadStored(SqliteConnection db,long id,DataRow master,DataTable? details,bool includeHistory=true) {
        var m=new MsdsUnifiedMemory();
        var history = includeHistory ? ReadHistory(db, id) : null;
        string S(DataRow r,string k)=>r.Table.Columns.Contains(k)&&!r.IsNull(k)?Convert.ToString(r[k])??"":"";
        void Add(DataRow r,string dbField,string code,string label,int? order=null) {
            var row=new MsdsUnifiedMemory.Row { MsdsId=id.ToString(),Category=order.HasValue?"구성성분":"기본정보",Order=order,FieldCode=code,FieldName=label,ValueAi=S(r,dbField+"_ai"),CasNumber=order.HasValue?S(r,"msds_comp_cas_no"):"",IngredientName=order.HasValue?S(r,"msds_comp_name"):"" };
            string final=r.Table.Columns.Contains(dbField+"_mod")&&!r.IsNull(dbField+"_mod")?S(r,dbField+"_mod"):row.ValueAi;
            row.DbField = dbField; row.AuditRecord = order.HasValue ? S(r,"msds_comp_msds_id") : "";
            m.Rows.Add(row);
            if (history == null) { row.ValueAi = final; return; }
            var key = ($"{row.Category}:{row.Order}:{code}", row.CasNumber, row.IngredientName);
            if (history.TryGetValue(key, out var steps))
            {
                foreach (var step in steps)
                {
                    row.ValueAi = step.Original;
                    m.NaturalHistory.Add(new(row, step.Id, step.Version, step.Instruction, step.Kind,
                        step.Sequence, step.Before, step.After, null, "", step.Status, null, DateTime.MinValue));
                    if (step.Status == "APPLIED")
                    {
                        row.ValueCorrection = step.After;
                        row.AiApplied = true;
                    }
                }
            }
            if(final!=(row.ValueCorrection??row.ValueAi)) row.ValueMod=final;
        }
        if (!includeHistory)
        {
            foreach (var (column, code, label) in new[]
            {
                ("msds_graco_code", "GracoCodeBox", "Graco Code"),
                ("msds_material_type", "MaterialTypeDisplay", "원료/제품 구분"),
                ("msds_file_name", "FileNameBox", "파일명")
            })
            {
                m.Rows.Add(new MsdsUnifiedMemory.Row
                {
                    MsdsId = id.ToString(), Category = "기본정보", FieldCode = code,
                    FieldName = label, ValueAi = S(master, column)
                });
            }
        }
        foreach(var (column,code,label) in new[]{("moel_submission_no","MoelSubmissionBox","노동부 제출번호"),("product_name","ProductNameBox","제품명"),("supplier_name","SupplierNameBox","공급업체"),("supplier_phone","PhoneBox","전화"),("supplier_address","AddressBox","주소"),("revision_date","RevisionDateBox","개정일"),("revision_no","RevisionNumberBox","개정번호"),("h_codes","HazardCodesBox","유해·위험 문구"),("corrosive_flag","CorrosivityBox","부식성"),("toxicity","ToxicityBox","독성치"),("ppe","PersonalProtectionBox","개인보호구"),("lel","LelBox","LEL"),("uel","UelBox","UEL"),("flash_point","FlashPointBox","인화점"),("autoignition_temp","AutoIgnitionBox","자연발화점"),("vapor_pressure","VaporPressureBox","증기압"),("un_number","UnNumberBox","UN 번호"),("molecular_formula","MolecularFormulaBox","분자식"),("physical_state","PhysicalStateBox","물리적 상태"),("hazardous_goods_class","HazardousGoodsBox","위험물 분류"),("reactivity","ReactivityBox","반응성")}) Add(master,"msds_"+column,code,label);
        if(details!=null) foreach(DataRow r in details.Rows) if(r.RowState!=DataRowState.Deleted&&int.TryParse(S(r,"msds_comp_sort_order"),out var order)) for(int i=0;i<MsdsUnifiedMemory.IngredientCodes.Length;i++) Add(r,"msds_comp_"+MsdsUnifiedMemory.IngredientCodes[i],MsdsUnifiedMemory.IngredientCodes[i],MsdsUnifiedMemory.IngredientNames[i],order);
        return m;
    }
}
