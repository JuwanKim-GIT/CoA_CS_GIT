using System.Data;
using System.IO;
using System.Windows.Controls;
using Microsoft.Data.Sqlite;
using QCS;

// dotnet run --project Tests/QHS.Regression
// 업무 DB·사용자 환경설정과 분리한다. 스키마 조회 외에는 SQLite 메모리 DB만 쓴다.
internal static class Program
{
    [STAThread]
    private static int Main()
    {
        (string Name, Action Run)[] cases =
        [
            ("15-1 / 2-1 시험값 표시와 원본 보존", TestResult),
            ("27-1 스키마 6종과 읽기 전용 조회", Schema),
            ("29-8 Item 부분 수정과 품목번호", Items),
            ("29-8 공통코드 CSV와 열 매핑", Codes),
            ("29-8 잘못된 입력과 빈 셀", MissingColumns),
            ("29-9 CoA 등록자·수정자·감사 작업자", Actor),
            ("29-11 CAS 개별·일괄 조회 일치", References),
            ("6-1 MSDS 확정본과 혼합 삭제 방지", Confirmed),
            ("6-3 MSDS 삭제 후 ID 재사용 방지", Sequence)
        ];
        int failed = 0;
        foreach (var test in cases)
        {
            try { test.Run(); Console.WriteLine($"PASS  {test.Name}"); }
            catch (Exception ex) { failed++; Console.Error.WriteLine($"FAIL  {test.Name}\n{ex}"); }
        }
        Console.WriteLine($"{cases.Length - failed}/{cases.Length} passed");
        return failed == 0 ? 0 : 1;
    }

    private static void Equal(object? expected, object? actual)
    {
        if (!Equals(expected, actual)) throw new Exception($"Expected [{expected}] but got [{actual}]");
    }

    private static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception($"Expected {typeof(T).Name}");
    }

    private static SqliteConnection Open(string schema, string path = ":memory:")
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString());
        db.Open();
        Execute(db, schema);
        return db;
    }

    private static object? Execute(SqliteConnection db, string sql, SqliteTransaction? tx = null)
    {
        using var cmd = new SqliteCommand(sql, db, tx);
        return cmd.ExecuteScalar();
    }

    private static void TestResult()
    {
        using var db = Open("""
            CREATE TABLE qmir_det(qmir_batch TEXT, qmir_no TEXT, qmir_charac TEXT, qmir_first_value REAL,
                qmir_last_value REAL, qmir_ltol REAL, qmir_utol REAL, qmir_upd_date TEXT, qmir_upd_psn TEXT);
            INSERT INTO qmir_det VALUES ('A','1','X','?',NULL,'',0,NULL,NULL),
                ('A','2','Y',100,1.0602,1.23456789,0.00001,NULL,NULL);
            """);
        using var cmd = db.CreateCommand();
        cmd.CommandText = $"""
            SELECT qmir_batch AS [batch no], qmir_no AS [no], qmir_charac AS Characteristic,
                {TestResultListView.DisplayValuesSql}, 'kg' AS UoM, 'P' AS part, '' AS mfdate
            FROM qmir_det ORDER BY qmir_no
            """;
        var table = new DataTable();
        using (var reader = cmd.ExecuteReader()) table.Load(reader);
        string[] expected = ["", "", "0.00000", "0.00000", "100.00000", "1.06020", "1.23457", "0.00001"];
        for (int i = 0; i < expected.Length; i++) Equal(expected[i], table.Rows[i / 4][3 + i % 4]);
        using var tx = db.BeginTransaction();
        foreach (DataRow row in table.Rows)
        {
            row["Characteristic"] = "edited";
            Equal(1, TestResultListView.UpdateChangedFields(db, tx, row, "qa-user"));
        }
        tx.Commit();
        Equal(1L, Execute(db, """
            SELECT count(*) FROM qmir_det WHERE qmir_first_value='?' AND qmir_last_value IS NULL
                AND qmir_ltol='' AND qmir_utol=0 AND qmir_upd_psn='qa-user'
            """));
        Equal(1.23456789, Execute(db, "SELECT qmir_ltol FROM qmir_det WHERE qmir_no='2'"));
    }

    private static void Schema()
    {
        var view = new DatabaseSchemaView();
        var selector = (ComboBox)view.FindName("ModuleBox");
        Equal("coa", selector.SelectedValue);
        var keys = selector.Items.Cast<ComboBoxItem>().Select(i => (string)i.Tag).ToArray();
        Equal(6, keys.Length);
        Equal(true, DatabaseManager.RequiredModules.ToHashSet().SetEquals(keys));
        Equal(true, ((DataGrid)view.FindName("ResultsGrid")).IsReadOnly);

        string file = Path.GetTempFileName();
        try
        {
            using (Open("CREATE TABLE sample(id INTEGER PRIMARY KEY AUTOINCREMENT); CREATE VIEW v AS SELECT * FROM sample", file)) { }
            var before = File.ReadAllBytes(file);
            var rows = DatabaseSchemaView.ReadSchema(file);
            Equal(2, rows.Rows.Count);
            Equal("sample", rows.Rows[0]["name"]);
            Equal("view", rows.Rows[1]["type"]);
            Equal(true, before.SequenceEqual(File.ReadAllBytes(file)));
        }
        finally { File.Delete(file); }
        Throws<FileNotFoundException>(() => DatabaseSchemaView.ReadSchema(file));
        Equal(false, File.Exists(file));
    }

    private const string CodeSchema = """
        CREATE TABLE zx_code_mstr(zx_code_fldname TEXT, zx_code_value TEXT, zx_code_cmmt TEXT,
            zx_code_desc1 TEXT, zx_code_desc2 TEXT, zx_code_char1 TEXT, zx_code_char2 TEXT);
        INSERT INTO zx_code_mstr VALUES('F','01','old','first','second',NULL,'end');
        """;

    private static List<QhsBatchRowOutcome> Apply(SqliteConnection db, QhsBatchData batch, string text, string delimiter = ",")
    {
        var data = new DataTable();
        foreach (var name in batch.Columns) data.Columns.Add(name, typeof(string));
        batch.Append(data, QhsBatchData.ReadText(text, delimiter));
        using var tx = db.BeginTransaction();
        var result = batch.Apply(tx, data.AsEnumerable().ToList());
        tx.Commit();
        return result;
    }

    private static void Items()
    {
        using var db = Open("""
            CREATE TABLE pt2_mstr(pt2_domain TEXT, pt2_part TEXT, pt2_part_type TEXT, pt2_desc1 TEXT,
                pt2_desc2 TEXT, pt2_color_code TEXT, pt2_um TEXT, pt2_alt_um1 TEXT, pt2_conv1 REAL,
                pt2_shelf TEXT, pt2_mfg_part TEXT, pt2_prod_line TEXT, pt2_deci1 REAL);
            INSERT INTO pt2_mstr(pt2_domain,pt2_part,pt2_part_type,pt2_desc1,pt2_conv1) VALUES('A','00013','P','old',1.56789);
            """);
        var result = Apply(db, QhsBatchData.Items, "pt2_part\tpt2_desc1\tpt2_domain\n13\t청색, 유광\tA\n14\t신규\tA", "\t");
        Equal("수정", result[0].Action);
        Equal("신규", result[1].Action);
        Equal(1L, Execute(db, """
            SELECT count(*) FROM pt2_mstr WHERE pt2_part='00013' AND pt2_desc1='청색, 유광'
                AND pt2_part_type='P' AND pt2_conv1=1.56789 AND pt2_shelf IS NULL
            """));
        Equal("변경없음", Apply(db, QhsBatchData.Items, "A,13").Single().Action);
    }

    private static void Codes()
    {
        using var db = Open(CodeSchema);
        var result = Apply(db, QhsBatchData.Codes,
            "\uFEFFCode Value,Remark,Comment,Field Name\n01,skip,\"A, \"\"B\"\"\",F\n02,,\"one\ntwo\",F");
        Equal("수정", result[0].Action);
        Equal("신규", result[1].Action);
        Equal("A, \"B\"", Execute(db, "SELECT zx_code_cmmt FROM zx_code_mstr WHERE zx_code_value='01'"));
        Equal("first", Execute(db, "SELECT zx_code_desc1 FROM zx_code_mstr WHERE zx_code_value='01'"));
        Equal("one\ntwo", result[1].SourceRow["Comment"].ToString()!.ReplaceLineEndings("\n"));
        Apply(db, QhsBatchData.Codes, "zx_code_fldname,zx_code_desc2,zx_code_value\nF,txt,01");
        Equal("txt", Execute(db, "SELECT zx_code_desc2 FROM zx_code_mstr WHERE zx_code_value='01'"));
    }

    private static void MissingColumns()
    {
        using var db = Open(CodeSchema);
        var batch = QhsBatchData.Codes;
        Apply(db, batch, "F,01,");
        Equal("", Execute(db, "SELECT zx_code_cmmt FROM zx_code_mstr"));
        Equal("first", Execute(db, "SELECT zx_code_desc1 FROM zx_code_mstr"));
        Equal(DBNull.Value, Execute(db, "SELECT zx_code_char1 FROM zx_code_mstr"));
        Equal(true, Apply(db, batch, "F").Single().Error.Length > 0);
        Throws<InvalidDataException>(() => Apply(db, batch, "Comment,Description1\na,b"));
        Throws<InvalidDataException>(() => Apply(db, batch, "Field Name,Comment\nF,wrong"));
        Throws<InvalidDataException>(() => Apply(db, batch, "Field Name,Code Value,Comment,Comment\nF,01,a,b"));
        Throws<InvalidDataException>(() => Apply(db, batch, "F,01,valid\nF,02,\"open"));
        Equal("", Execute(db, "SELECT zx_code_cmmt FROM zx_code_mstr"));
        Equal(1L, Execute(db, "SELECT count(*) FROM zx_code_mstr"));
    }

    private static void Actor()
    {
        using var db = Open("""
            CREATE TABLE coa_mstr(coa_no TEXT, coa_customer TEXT, coa_proj_name TEXT, coa_proj_no TEXT,
                coa_reg_date TEXT, coa_reg_psn TEXT, coa_upd_date TEXT, coa_upd_psn TEXT, coa_char4 TEXT);
            """);
        QcsAuditLog.InitializeStorage(db);
        var actor = new QcsUser("qa-switched", "검증", "QA", 1);
        using var tx = db.BeginTransaction();
        CoARegistryView.InsertMaster(tx, actor, "QA01", "test", "project", "P1", "");
        QcsAuditLog.RecordCompletedChange(tx, actor, MainWindow.AuditProgram("CoA 발행"), "COA_ISSUE", "QA01", 1);
        tx.Commit();
        Equal(actor.WindowsId, Execute(db, "SELECT coa_reg_psn FROM coa_mstr"));
        Equal(actor.WindowsId, Execute(db, "SELECT coa_upd_psn FROM coa_mstr"));
        Equal(actor.WindowsId, QcsAuditLog.Read(db).Single().UserId);
    }

    private static void References()
    {
        using var db = Open("""
            CREATE TABLE casref_mstr(casref_id INTEGER PRIMARY KEY, casref_cas_no TEXT, casref_type TEXT, casref_value TEXT);
            INSERT INTO casref_mstr VALUES(8,'10-01','사고','late'), (2,' 10- 01 ','사고','first'),
                (3,'10-01','인체',NULL), (4,'10-01','인체','second'), (5,'-','인체','x'), (6,'10-01','기타','z');
            """);
        string[] numbers = Enumerable.Range(1, 501).Select(i => $"TEST-{i}").Append("10 -01").ToArray();
        foreach (var result in new[] { CasReferenceLookup.Read(db), CasReferenceLookup.Read(db, numbers), CasReferenceLookup.Read(db, ["10-01"]) })
        {
            Equal(1, result.Count);
            Equal(2, result["10-01"].Count);
            Equal("first", result["10-01"]["사고"]);
            Equal("", result["10-01"]["인체"]);
        }
        Equal(0, CasReferenceLookup.Read(db, ["NA", "", "-"]).Count);
    }

    private const string MsdsSchema = """
        CREATE TABLE msds_mstr(msds_msds_id INTEGER PRIMARY KEY AUTOINCREMENT);
        CREATE TABLE rev_mstr(rev_no INTEGER);
        CREATE TABLE revh_hist(revh_no INTEGER);
        CREATE TABLE audit_log_hist(audit_log_msds_id INTEGER, audit_log_rev_no INTEGER, audit_log_action TEXT);
        CREATE TABLE ai_apply_mstr(ai_apply_msds_id INTEGER);
        CREATE TABLE reg_result_dtl(reg_result_msds_id INTEGER);
        CREATE TABLE extract_result_dtl(extract_result_msds_id INTEGER);
        CREATE TABLE msds_comp_dtl(msds_comp_parent_msds_id INTEGER);
        CREATE TABLE msds_oper_dtl(msds_oper_parent_msds_id INTEGER);
        INSERT INTO msds_mstr VALUES (2544),(2545);
        INSERT INTO ai_apply_mstr VALUES (2545);
        INSERT INTO audit_log_hist VALUES (2544,2000,'INSERT'),(2545,2001,'INSERT');
        INSERT INTO rev_mstr VALUES(2000);
        """;

    private static void Confirmed()
    {
        using var db = Open(MsdsSchema);
        using var tx = db.BeginTransaction();
        Throws<InvalidOperationException>(() => MsdsManagementView.DeletePendingDocuments(db, tx, [2545, 2544]));
        Equal(2L, Execute(db, "SELECT count(*) FROM msds_mstr", tx));
        Equal(2545L, Execute(db, "SELECT ai_apply_msds_id FROM ai_apply_mstr", tx));
        Execute(db, "INSERT INTO rev_mstr VALUES(2001)", tx);
        Throws<InvalidOperationException>(() => MsdsManagementView.DeletePendingDocuments(db, tx, [2545]));
        tx.Rollback();
    }

    private static void Sequence()
    {
        using var db = Open(MsdsSchema);
        using (var tx = db.BeginTransaction())
        {
            MsdsDbRegistration.RequireDocumentIdSequence(db, tx);
            MsdsManagementView.DeletePendingDocuments(db, tx, [2545]);
            tx.Commit();
        }
        Equal(DBNull.Value, Execute(db, "SELECT ai_apply_msds_id FROM ai_apply_mstr"));
        Equal(2L, Execute(db, "SELECT count(*) FROM audit_log_hist"));
        Equal(2546L, Execute(db, "INSERT INTO msds_mstr DEFAULT VALUES RETURNING msds_msds_id"));
        using var old = Open("CREATE TABLE msds_mstr(msds_msds_id INTEGER PRIMARY KEY)");
        using var oldTx = old.BeginTransaction();
        Throws<InvalidOperationException>(() => MsdsDbRegistration.RequireDocumentIdSequence(old, oldTx));
    }
}
