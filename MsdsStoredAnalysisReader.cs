using System;
using System.Data;
using Microsoft.Data.Sqlite;

namespace QCS;

internal static class MsdsStoredAnalysisReader
{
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
        string S(DataRow r,string k)=>r.Table.Columns.Contains(k)&&!r.IsNull(k)?Convert.ToString(r[k])??"":"";
        void Add(DataRow r,string dbField,string code,string label,int? order=null) {
            var row=new MsdsUnifiedMemory.Row { MsdsId=id.ToString(),Category=order.HasValue?"구성성분":"기본정보",Order=order,FieldCode=code,FieldName=label,ValueAi=S(r,dbField+"_ai"),CasNumber=order.HasValue?S(r,"msds_comp_cas_no"):"",IngredientName=order.HasValue?S(r,"msds_comp_name"):"" };
            string final=r.Table.Columns.Contains(dbField+"_mod")&&!r.IsNull(dbField+"_mod")?S(r,dbField+"_mod"):row.ValueAi;
            row.DbField = dbField; row.AuditRecord = order.HasValue ? S(r,"msds_comp_msds_id") : "";
            m.Rows.Add(row);
            if (!includeHistory) { row.ValueAi=final; return; }
            using var cmd=db.CreateCommand(); cmd.CommandText="SELECT d.ai_applyd_learning_id,d.ai_applyd_learning_version,d.ai_applyd_instruction,d.ai_applyd_rule_type,d.ai_applyd_sequence,d.ai_applyd_value_before,d.ai_applyd_value_after,d.ai_applyd_status,d.ai_applyd_value_ai FROM ai_applyd_det d JOIN ai_apply_mstr a ON a.ai_apply_id=d.ai_applyd_apply_id WHERE a.ai_apply_msds_id=$id AND d.ai_applyd_target_item_key=$key AND COALESCE(d.ai_applyd_cas_no,'')=$cas AND COALESCE(d.ai_applyd_ingredient_name,'')=$name ORDER BY a.ai_apply_id,d.ai_applyd_execution_order"; cmd.Parameters.AddWithValue("$id",id);cmd.Parameters.AddWithValue("$key",$"{row.Category}:{row.Order}:{code}");cmd.Parameters.AddWithValue("$cas",row.CasNumber);cmd.Parameters.AddWithValue("$name",row.IngredientName);
            using var reader=cmd.ExecuteReader(); string T(int i)=>reader.IsDBNull(i)?"":Convert.ToString(reader.GetValue(i))??"";
            while(reader.Read()) { row.ValueAi=T(8); var step=new MsdsUnifiedMemory.NaturalStep(row,T(0),int.TryParse(T(1),out var ver)?ver:0,T(2),T(3),int.TryParse(T(4),out var seq)?seq:0,T(5),T(6),null,"",T(7),null,DateTime.MinValue); m.NaturalHistory.Add(step); if(step.Status=="APPLIED") {row.ValueCorrection=step.After;row.AiApplied=true;} }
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
