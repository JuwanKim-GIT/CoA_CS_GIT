using System.Data;
using System.IO;
using Microsoft.Data.Sqlite;
using System.Text;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;   // TextFieldParser
using ExcelDataReader;

namespace QCS
{
    /// <summary>
    /// QCS SQLite DB 연결 및 데이터 Import를 관리하는 정적 서비스 클래스.
    /// </summary>
    public static class DatabaseManager
    {
        // 설정 파일은 실제 QCS.exe가 있는 폴더에서 읽는다.
        private sealed class DatabaseSettings
        {
            public string NetworkDbFolder { get; set; } = "";
            public Dictionary<string, string> Databases { get; set; } = new(StringComparer.OrdinalIgnoreCase);
            public ConnectionSettings Connection { get; set; } = new();
        }

        private sealed class ConnectionSettings
        {
            public int DefaultTimeout { get; set; } = 10;
            public bool Pooling { get; set; } = true;
        }

        internal static readonly string[] RequiredModules =
            { "msds", "coa", "quality", "reference", "common", "message" };

        private static readonly Lazy<DatabaseSettings> Settings = new(LoadSettings);
        private static readonly Lazy<int> DatabaseMode = new(LoadDatabaseMode);

        private static int LoadDatabaseMode()
        {
            string iniPath = Path.Combine(QcsExportPaths.AppBaseDirectory, "QHS.ini");
            if (!File.Exists(iniPath))
                throw new FileNotFoundException($"DB 실행환경 설정 파일이 없습니다: {iniPath}", iniPath);

            bool inDatabaseSection = false;
            foreach (string rawLine in File.ReadAllLines(iniPath))
            {
                string line = rawLine.Trim().TrimStart('\uFEFF');
                if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#")) continue;
                if (line.StartsWith("[") && line.EndsWith("]"))
                {
                    inDatabaseSection = line.Equals("[Database]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }
                if (!inDatabaseSection) continue;
                int separator = line.IndexOf('=');
                if (separator < 0 || !line[..separator].Trim().Equals("MOD", StringComparison.OrdinalIgnoreCase)) continue;
                string value = line[(separator + 1)..].Trim();
                if (value == "1") return 1;
                if (value == "2") return 2;
                throw new InvalidDataException("QHS.ini: MOD는 1(Network) 또는 2(Local)만 허용합니다.");
            }
            throw new InvalidDataException("QHS.ini: [Database] 섹션에 MOD 설정이 없습니다.");
        }

        public static int ActiveDatabaseMode => DatabaseMode.Value;

        private static DatabaseSettings Config => Settings.Value;
        private static Dictionary<string, string> DbFiles => Config.Databases;

        private static DatabaseSettings LoadSettings()
        {
            string configPath = Path.Combine(QcsExportPaths.AppBaseDirectory, "Database.json");
            if (!File.Exists(configPath))
                throw new FileNotFoundException($"DB 설정 파일이 없습니다: {configPath}", configPath);

            DatabaseSettings settings;
            try
            {
                settings = JsonSerializer.Deserialize<DatabaseSettings>(File.ReadAllText(configPath),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true })
                    ?? throw new InvalidDataException("설정 내용이 비어 있습니다.");
            }
            catch (JsonException ex)
            {
                throw new InvalidDataException($"Database.json 형식 오류: {ex.Message}", ex);
            }

            if (DatabaseMode.Value == 1 && string.IsNullOrWhiteSpace(settings.NetworkDbFolder))
                throw new InvalidDataException("Database.json: NetworkDbFolder가 비어 있습니다.");
            settings.Databases = new Dictionary<string, string>(settings.Databases ?? new(),
                StringComparer.OrdinalIgnoreCase);
            foreach (string module in RequiredModules)
            {
                if (!settings.Databases.TryGetValue(module, out string? file) ||
                    string.IsNullOrWhiteSpace(file) || file != Path.GetFileName(file))
                    throw new InvalidDataException($"Database.json: {module} DB 파일명이 올바르지 않습니다.");
            }
            if (settings.Connection is null || settings.Connection.DefaultTimeout < 0)
                throw new InvalidDataException("Database.json: Connection 설정이 올바르지 않습니다.");
            return settings;
        }

        private static string GetLocalDbFolder() =>
            Path.Combine(QcsExportPaths.AppBaseDirectory, "QHS_DB");

        public static string GetDbPath(string module)
        {
            string folder = DatabaseMode.Value == 1
                ? Config.NetworkDbFolder
                : GetLocalDbFolder();
            return Path.Combine(folder, DbFiles[module]);
        }

        public static string GetConnectionString(string module) =>
            new SqliteConnectionStringBuilder
            {
                DataSource = GetDbPath(module),
                Mode = SqliteOpenMode.ReadWrite,
                DefaultTimeout = Config.Connection.DefaultTimeout,
                Pooling = Config.Connection.Pooling
            }.ToString();

        /// <summary>
        /// DataTable.Load(SqliteDataReader)는 내부 GetSchemaTable()이 네트워크 DB에서 큰 지연을 유발하므로
        /// 직접 행을 읽어 DataTable을 구성한다.
        /// </summary>
        public static DataTable LoadTableFast(SqliteDataReader reader)
        {
            var table = new DataTable();
            int fieldCount = reader.FieldCount;
            for (int i = 0; i < fieldCount; i++)
                table.Columns.Add(reader.GetName(i), typeof(string));
            table.BeginLoadData();
            var values = new object[fieldCount];
            while (reader.Read())
            {
                for (int i = 0; i < fieldCount; i++)
                    values[i] = reader.IsDBNull(i) ? DBNull.Value : (reader.GetValue(i)?.ToString() ?? "");
                table.Rows.Add(values);
            }
            table.EndLoadData();
            table.AcceptChanges();
            return table;
        }

        /// <summary>SMB 네트워크 유휴 끊김 등으로 인한 일시적 SQLite 오류(Error 10: disk I/O, Error 14: unable to open) 여부</summary>
        public static bool IsTransientNetworkError(Exception ex)
        {
            for (Exception? cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is SqliteException sqlEx && (sqlEx.SqliteErrorCode == 10 || sqlEx.SqliteErrorCode == 14))
                    return true;
            }
            return false;
        }

        /// <summary>일시적 SMB/SQLite 오류(Error 10, 14) 발생 시 커넥션 풀을 초기화하고 짧은 대기 후 재시도한다.</summary>
        public static T ExecuteWithRetry<T>(Func<T> action, int maxRetries = 2)
        {
            int[] delaysMs = { 500, 1000, 1500 };
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    return action();
                }
                catch (Exception ex) when (attempt < maxRetries && IsTransientNetworkError(ex))
                {
                    try { SqliteConnection.ClearAllPools(); } catch { }
                    System.Threading.Thread.Sleep(delaysMs[Math.Min(attempt, delaysMs.Length - 1)]);
                }
            }
        }

        /// <summary>모듈 DB를 기본 DB로 열고 나머지 DB를 ATTACH한다. 호출자가 using으로 닫아야 한다.</summary>
        public static SqliteConnection OpenConnection(string module)
        {
            if (!DbFiles.ContainsKey(module)) throw new ArgumentException($"알 수 없는 DB 모듈: {module}");
            return ExecuteWithRetry(() =>
            {
                var conn = new SqliteConnection(GetConnectionString(module));
                try
                {
                    conn.Open();
                    // 연결 풀에서 재사용된 SQLite 연결에 기존 ATTACH가 남아 있을 수 있다.
                    // 이미 연결된 별칭은 건너뛰되, 실제 DB 파일 경로가 다른 경우 오류로 처리한다.
                    var attached = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    using (var listCmd = conn.CreateCommand())
                    {
                        listCmd.CommandText = "PRAGMA database_list;";
                        using var reader = listCmd.ExecuteReader();
                        while (reader.Read())
                            attached[reader.GetString(1)] = reader.IsDBNull(2) ? "" : reader.GetString(2);
                    }
                    foreach (var item in DbFiles)
                    {
                        if (item.Key.Equals(module, StringComparison.OrdinalIgnoreCase)) continue;
                        string expectedPath = Path.GetFullPath(GetDbPath(item.Key));
                        if (attached.TryGetValue(item.Key, out string? existingPath))
                        {
                            if (!string.Equals(Path.GetFullPath(existingPath), expectedPath,
                                StringComparison.OrdinalIgnoreCase))
                                throw new InvalidOperationException(
                                    $"DB ATTACH 별칭 '{item.Key}'이(가) 다른 파일을 가리킵니다: {existingPath}");
                            continue;
                        }
                        using var cmd = conn.CreateCommand();
                        cmd.CommandText = $"ATTACH DATABASE $path AS \"{item.Key}\";";
                        cmd.Parameters.AddWithValue("$path", expectedPath);
                        cmd.ExecuteNonQuery();
                    }
                    return conn;
                }
                catch { conn.Dispose(); throw; }
            });
        }

        private static string ModuleForTable(string tableName) => tableName switch
        {
            "pt2_mstr" or "cas_ref_mstr" => "reference",
            "qmir_det" => "quality", "zx_code_mstr" => "common", "msg_mstr" => "message",
            "coa_mstr" or "coad_det" => "coa", _ => "msds"
        };

        // ── 정적 필드 ────────────────────────────────────
        private static string _localDbPath = string.Empty;
        private static string _activeConnectionString = string.Empty;

        // ── 공개 속성 ────────────────────────────────────
        /// <summary>현재 활성 DB 연결문자열. 모든 View는 이 값을 사용하여 DB에 접속한다.</summary>
        public static string ActiveConnectionString => _activeConnectionString;

        /// <summary>현재 활성 DB 파일의 절대 경로</summary>
        public static string ActiveDbPath => _localDbPath;

        /// <summary>선택된 DB 파일 전체 경로</summary>
        public static string LocalDbPath => _localDbPath;

        /// <summary>단일 로컬 DB 체제이므로 항상 true 반환</summary>
        public static bool IsOnline => false;

        // ── 이벤트 ────────────────────────────────────────
        /// <summary>DB 접속 상태 변경 이벤트 (기존 UI 호환용)</summary>
        public static event Action<bool>? StatusChanged;

        // ── 공개 메서드 ──────────────────────────────────

        /// <summary>
        /// 주어진 DB 파일 경로에 대해 접속 가능 여부를 반환한다.
        /// </summary>
        public static bool TestConnection(string dbPath)
        {
            if (!File.Exists(dbPath))
                return false;

            try
            {
                string testConnStr = $"Data Source={dbPath};Default Timeout=3;Pooling=False;";
                using (var conn = new SqliteConnection(testConnStr))
                {
                    conn.Open();
                    using (var cmd = new SqliteCommand("SELECT 1;", conn))
                    {
                        cmd.ExecuteScalar();
                    }
                }
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 앱 시작 시 1회 호출한다. QCS.ini 모드에 따라 Database.json의 DB 파일명을 사용한다.
        /// </summary>
        public static void Initialize()
        {
            foreach (var item in DbFiles)
            {
                if (!File.Exists(GetDbPath(item.Key)))
                    throw new FileNotFoundException($"SQLite DB 파일을 찾을 수 없습니다: {GetDbPath(item.Key)}");
            }
            // 구형 UI의 ActiveConnectionString 호환용. 이 문자열만으로는 ATTACH가 수행되지 않는다.
            _localDbPath = GetDbPath("coa");
            _activeConnectionString = GetConnectionString("coa");
            using (var conn = OpenConnection("coa"))
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT 1;";
                cmd.ExecuteScalar();
            }
            CreateIndicesForce();
            StatusChanged?.Invoke(true);
        }

        /// <summary>
        /// [기존 UI 호환용] 단일 로컬 DB 체제이므로 재연결 동작 없이 알림만 표시
        /// </summary>
        public static void TryReconnectOnline()
        {
            System.Windows.MessageBox.Show(
                DatabaseMode.Value == 1
                    ? "현재 네트워크 공유폴더의 6개 SQLite DB를 사용합니다."
                    : $"로컬 QHS_DB 폴더({GetLocalDbFolder()})에 있는 6개 SQLite DB를 사용합니다.",
                "DB 상태",
                System.Windows.MessageBoxButton.OK,
                System.Windows.MessageBoxImage.Information);
        }

        // ── 내부 메서드 ──────────────────────────────────
        /// <summary>
        /// 기본 인덱스를 생성한다.
        /// </summary>
        private static void CreateIndicesForce()
        {
            var indexes = new (string module, string sql)[]
            {
                ("reference", "CREATE INDEX IF NOT EXISTS idx_pt2_mstr_part ON pt2_mstr (pt2_part);"),
                ("quality", "CREATE INDEX IF NOT EXISTS idx_qmir_det_batch ON qmir_det (qmir_batch);"),
                ("common", "CREATE INDEX IF NOT EXISTS idx_zx_code_mstr_composite ON zx_code_mstr (zx_code_fldname, zx_code_value);")
            };
            foreach (var (module, sql) in indexes)
            {
                try
                {
                    using var conn = new SqliteConnection(GetConnectionString(module));
                    conn.Open();
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Debug.WriteLine($"{module} 인덱스 생성 실패: {ex.Message}");
                }
            }
        }

        // ================================================================
        // 📥 Data Import 영역 (Excel / CSV)
        // ================================================================

        internal static void ImportExcelToSqlite(string filePath, QcsUser actor)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

            string[] cleanedHeaders;
            var allRows = new List<string[]>();

            using (var stream = File.Open(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = ExcelReaderFactory.CreateReader(stream))
            {
                if (!reader.Read())
                    return;

                int colCount = reader.FieldCount;
                cleanedHeaders = new string[colCount];
                for (int col = 0; col < colCount; col++)
                {
                    string rawHeader = reader.GetValue(col)?.ToString() ?? "";
                    cleanedHeaders[col] = rawHeader.Replace("#", "").Replace("\"", "").Trim();
                }

                while (reader.Read())
                {
                    string[] fields = new string[colCount];
                    bool hasData = false;

                    for (int col = 0; col < colCount; col++)
                    {
                        string fieldValue = reader.GetValue(col)?.ToString() ?? "";
                        fields[col] = fieldValue;
                        if (!string.IsNullOrEmpty(fieldValue))
                            hasData = true;
                    }

                    if (hasData)
                        allRows.Add(fields);
                }
            }

            if (allRows.Count == 0)
                return;

            var (tableName, _) = DetectTableFromHeaders(cleanedHeaders);
            BlockDisallowedDirectImport(tableName);
            int itemPartColumn = PrepareItemImport(tableName, cleanedHeaders, allRows);

            using (var conn = new SqliteConnection(GetConnectionString(ModuleForTable(tableName))))
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                {
                    foreach (var fields in allRows)
                    {
                        ResolveExistingItemCode(conn, transaction, cleanedHeaders, fields, itemPartColumn);
                        ExecuteInsertOrReplace(conn, transaction, tableName, cleanedHeaders, fields);
                    }
                    QcsAuditLog.RecordCompletedChange(transaction, actor, MainWindow.AuditProgram("Data Import"),
                        "DATA_IMPORT", tableName, allRows.Count, new { file = Path.GetFileName(filePath) });
                    transaction.Commit();
                }
            }
        }

        /// <summary>SQLite 잠금 초과(SQLITE_BUSY/SQLITE_LOCKED) 시 사용자 친화적 한글 안내를 포함한 오류 메시지를 반환한다.</summary>
        internal static string FormatDbError(Exception ex)
        {
            for (Exception? cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is SqliteException sqliteEx && (sqliteEx.SqliteErrorCode == 5 || sqliteEx.SqliteErrorCode == 6))
                {
                    try { SqliteConnection.ClearAllPools(); } catch { }
                    return $"다른 PC에서 데이터베이스를 사용 중입니다. 잠시 후 다시 시도해 주세요.\n({ex.Message})";
                }
            }
            return ex.Message;
        }

        internal static void ImportCsvToSqlite(string filePath, QcsUser actor)
        {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var encoding = System.Text.Encoding.GetEncoding("euc-kr");

            string[] cleanedHeaders;
            using (var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(stream, encoding))
            {
                if (reader.EndOfStream)
                    return;

                string? firstLine = reader.ReadLine();
                if (string.IsNullOrWhiteSpace(firstLine))
                    return;

                string[] rawHeaders = firstLine.Split(',');
                cleanedHeaders = rawHeaders
                    .Select(h => h.Replace("#", "").Replace("\"", "").Trim())
                    .ToArray();
            }

            var (tableName, _) = DetectTableFromHeaders(cleanedHeaders);
            BlockDisallowedDirectImport(tableName);

            // DB 쓰기 잠금 구간을 최소화하기 위해 CSV 읽기·파싱을 트랜잭션 밖에서 먼저 완료한다.
            var allRows = new List<string[]>();
            using (var parser = new TextFieldParser(filePath, encoding))
            {
                parser.TextFieldType = FieldType.Delimited;
                parser.SetDelimiters(",");
                parser.HasFieldsEnclosedInQuotes = true;

                if (!parser.EndOfData)
                    parser.ReadLine();

                while (!parser.EndOfData)
                {
                    string[]? fields = parser.ReadFields();
                    if (fields == null || fields.Length == 0)
                        continue;

                    allRows.Add(fields);
                }
            }

            if (allRows.Count == 0)
                return;

            int itemPartColumn = PrepareItemImport(tableName, cleanedHeaders, allRows);
            using (var conn = new SqliteConnection(GetConnectionString(ModuleForTable(tableName))))
            {
                conn.Open();
                using (var transaction = conn.BeginTransaction())
                {
                    foreach (var fields in allRows)
                    {
                        ResolveExistingItemCode(conn, transaction, cleanedHeaders, fields, itemPartColumn);
                        ExecuteInsertOrReplace(conn, transaction, tableName, cleanedHeaders, fields);
                    }
                    QcsAuditLog.RecordCompletedChange(transaction, actor, MainWindow.AuditProgram("Data Import"),
                        "DATA_IMPORT", tableName, allRows.Count, new { file = Path.GetFileName(filePath) });
                    transaction.Commit();
                }
            }
        }

        private static void BlockDisallowedDirectImport(string tableName)
        {
            if (string.Equals(tableName, "qmir_det", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(tableName, "zx_code_mstr", StringComparison.OrdinalIgnoreCase))
            {
                string label = string.Equals(tableName, "qmir_det", StringComparison.OrdinalIgnoreCase)
                    ? "TestResult(시험결과)"
                    : "공통코드(zx_code_mstr)";
                System.Windows.MessageBox.Show(
                    $"{label} 데이터는 Data Import로 직접 가져올 수 없습니다.\n각 관리 화면의 일괄등록 기능을 이용해 주세요.",
                    "Data Import 제한",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Warning);
                throw new InvalidOperationException($"Data Import 제한: {tableName}");
            }
        }

        private static int PrepareItemImport(string tableName, string[] headers, List<string[]> rows)
        {
            if (tableName != "pt2_mstr")
                return -1;

            int domain = Array.FindIndex(headers, h => h.Equals("pt2_domain", StringComparison.OrdinalIgnoreCase));
            int part = Array.FindIndex(headers, h => h.Equals("pt2_part", StringComparison.OrdinalIgnoreCase));
            var valueColumns = Enumerable.Range(0, headers.Length)
                .Where(i => i != domain && i != part && !string.IsNullOrWhiteSpace(headers[i]))
                .ToArray();

            var groups = new Dictionary<(string Domain, string Part), List<(string Code, string[] Fields)>>();
            foreach (var row in rows)
            {
                if (row.Length <= Math.Max(domain, part) ||
                    string.IsNullOrWhiteSpace(row[domain]) || string.IsNullOrWhiteSpace(row[part]))
                    throw new InvalidOperationException("Item 가져오기에는 도메인과 품목코드가 필요합니다.");

                string original = row[part];
                if (original.All(char.IsAsciiDigit))
                    row[part] = original.TrimStart('0').PadLeft(1, '0');
                var key = (row[domain], row[part]);
                if (!groups.TryGetValue(key, out var group))
                    groups[key] = group = new();
                group.Add((original, row));
            }

            foreach (var (key, group) in groups)
            {
                var first = group[0];
                if (!group.Any(row => row.Code != first.Code))
                    continue;
                if (group.Any(row => valueColumns.Any(i =>
                    row.Fields.ElementAtOrDefault(i) != first.Fields.ElementAtOrDefault(i))))
                    throw new InvalidOperationException(
                        $"품목 {key.Domain}/{key.Part}의 서로 다른 코드 표기에 입력값이 다릅니다. 한 행으로 정리한 후 다시 가져오세요.");
            }
            return part;
        }

        private static void ResolveExistingItemCode(
            SqliteConnection connection, SqliteTransaction transaction, string[] headers, string[] fields, int part)
        {
            if (part < 0 || !fields[part].All(char.IsAsciiDigit))
                return;

            int domain = Array.FindIndex(headers, h => h.Equals("pt2_domain", StringComparison.OrdinalIgnoreCase));
            string code = fields[part];
            using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = """
                SELECT pt2_part FROM pt2_mstr
                WHERE pt2_domain = @domain AND LTRIM(pt2_part, '0') = @trimmed
                  AND pt2_part <> '' AND pt2_part NOT GLOB '*[^0-9]*'
                ORDER BY pt2_part = @code DESC
                LIMIT 2
                """;
            command.Parameters.AddWithValue("@domain", fields[domain]);
            command.Parameters.AddWithValue("@trimmed", code == "0" ? "" : code);
            command.Parameters.AddWithValue("@code", code);
            using var reader = command.ExecuteReader();
            if (!reader.Read())
                return;

            string existing = reader.GetString(0);
            if (existing != code && reader.Read())
                throw new InvalidOperationException(
                    $"품목 {fields[domain]}/{code}에 해당하는 기존 코드가 여러 개입니다. 품목코드를 확인한 후 다시 가져오세요.");
            fields[part] = existing;
        }

        private static (string tableName, string[] requiredKeys) DetectTableFromHeaders(string[] headers)
        {
            var headerSet = new HashSet<string>(headers, StringComparer.OrdinalIgnoreCase);

            var tableRequiredFields = new Dictionary<string, string[]>
            {
                { "pt2_mstr",     new[] { "pt2_domain", "pt2_part" } },
                { "qmir_det",     new[] { "qmir_batch", "qmir_no" } },
                { "zx_code_mstr", new[] { "zx_code_fldname", "zx_code_value" } }
            };

            foreach (var kvp in tableRequiredFields)
            {
                if (kvp.Value.All(f => headerSet.Contains(f)))
                    return (kvp.Key, kvp.Value);
            }

            string bestGuessTable = "";
            string[] bestGuessRequired = Array.Empty<string>();
            int bestMatchCount = 0;

            foreach (var kvp in tableRequiredFields)
            {
                int matchCount = kvp.Value.Count(f => headerSet.Contains(f));
                if (matchCount > bestMatchCount)
                {
                    bestMatchCount = matchCount;
                    bestGuessTable = kvp.Key;
                    bestGuessRequired = kvp.Value;
                }
            }

            if (bestMatchCount == 0)
            {
                string allPossibleFields = string.Join(", ",
                    tableRequiredFields.Values.SelectMany(v => v).Distinct());

                QhsErrorDialog.Show(
                    $"CSV 헤더에서 인식 가능한 필드를 찾을 수 없습니다.\n\n" +
                    $"CSV 헤더: {string.Join(", ", headers)}\n\n" +
                    $"인식 가능한 전체 필수 필드: {allPossibleFields}",
                    "데이터 임포트 오류", screen: "DB 초기 설정");

                throw new InvalidOperationException("CSV 헤더 필드 인식 실패");
            }

            var missingFromBest = bestGuessRequired.Where(f => !headerSet.Contains(f)).ToArray();
            string allRequired = string.Join(", ", bestGuessRequired);
            string missingList = string.Join(", ", missingFromBest);

            QhsErrorDialog.Show(
                $"CSV 헤더에 필수 필드가 누락되었습니다.\n\n" +
                $"대상 테이블: {bestGuessTable}\n" +
                $"전체 필수 필드: {allRequired}\n" +
                $"누락된 필드: {missingList}",
                "데이터 임포트 오류", screen: "DB 초기 설정");

            throw new InvalidOperationException("필수 필드 누락");
        }

        private static void ExecuteInsertOrReplace(
            SqliteConnection conn,
            SqliteTransaction trans,
            string tableName,
            string[] headers,
            string[] fields)
        {
            int length = Math.Min(headers.Length, fields.Length);

            var columns = new List<string>();
            var parameters = new List<string>();

            for (int i = 0; i < length; i++)
            {
                if (string.IsNullOrWhiteSpace(headers[i]))
                    continue;

                columns.Add(headers[i]);
                parameters.Add($"@{headers[i]}");
            }

            StringBuilder sql = new StringBuilder();
            bool itemImport = tableName == "pt2_mstr";
            string insert = itemImport ? "INSERT" : "INSERT OR REPLACE";
            sql.AppendLine($"{insert} INTO {tableName} ({string.Join(", ", columns)})");
            sql.AppendLine($"VALUES ({string.Join(", ", parameters)})");
            if (itemImport)
            {
                var updates = columns.Where(column =>
                    !column.Equals("pt2_domain", StringComparison.OrdinalIgnoreCase) &&
                    !column.Equals("pt2_part", StringComparison.OrdinalIgnoreCase))
                    .Select(column => $"{column}=excluded.{column}").ToList();
                sql.Append("ON CONFLICT(pt2_domain, pt2_part) ");
                sql.Append(updates.Count == 0 ? "DO NOTHING" : "DO UPDATE SET " + string.Join(", ", updates));
            }

            using (var cmd = new SqliteCommand(sql.ToString(), conn, trans))
            {
                for (int i = 0; i < length; i++)
                {
                    if (string.IsNullOrWhiteSpace(headers[i]))
                        continue;

                    cmd.Parameters.AddWithValue($"@{headers[i]}", fields[i] ?? (object)DBNull.Value);
                }
                cmd.ExecuteNonQuery();
            }
        }
    }
}
