using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace QCS;

internal static class QcsExportPaths
{
    internal static string AppBaseDirectory
    {
        get
        {
            string exeDir = Path.GetDirectoryName(Environment.ProcessPath) is { Length: > 0 } dir
                ? Path.GetFullPath(dir)
                : Path.GetFullPath(AppContext.BaseDirectory);

            // 1) Visual Studio 개발 실행(bin\Debug 또는 bin\Release): 프로젝트 루트 반환
            DirectoryInfo? current = new DirectoryInfo(exeDir);
            while (current != null)
            {
                if (current.Name.Equals("bin", StringComparison.OrdinalIgnoreCase))
                {
                    string relativePath = Path.GetRelativePath(current.FullName, exeDir);
                    string configuration = relativePath.Split(Path.DirectorySeparatorChar)[0];
                    if ((configuration.Equals("Debug", StringComparison.OrdinalIgnoreCase) ||
                         configuration.Equals("Release", StringComparison.OrdinalIgnoreCase)) &&
                        current.Parent != null &&
                        File.Exists(Path.Combine(current.Parent.FullName, "QHS.csproj")))
                    {
                        return current.Parent.FullName;
                    }
                    break;
                }
                current = current.Parent;
            }

            // 2) bin\ 분리 배포 실행: 상위 폴더에 설정 파일이 있으면 상위 폴더 반환
            var info = new DirectoryInfo(exeDir);
            if (info.Name.Equals("bin", StringComparison.OrdinalIgnoreCase) && info.Parent != null)
            {
                string parent = info.Parent.FullName;
                if (File.Exists(Path.Combine(parent, "Database.json")) ||
                    File.Exists(Path.Combine(parent, "QHS.ini")))
                {
                    return parent;
                }
            }

            return exeDir;
        }
    }

    private static (string? Network, string Local) Read(string group, string key, string localDefault)
    {
        bool useNetwork = DatabaseManager.ActiveDatabaseMode == 1;
        string? network = null;
        string local = localDefault;
        using var connection = new SqliteConnection(DatabaseManager.GetConnectionString("common"));
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = @"SELECT zx_code_value, zx_code_cmmt FROM zx_code_mstr
                               WHERE zx_code_fldname = $group AND zx_code_value IN ($network, $local)";
        command.Parameters.AddWithValue("$group", group);
        command.Parameters.AddWithValue("$network", key + "_N");
        command.Parameters.AddWithValue("$local", key + "_L");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            string? path = reader.IsDBNull(1) ? null : reader.GetString(1).Trim();
            if (string.IsNullOrEmpty(path)) continue;
            if (reader.GetString(0) == key + "_N") network = path;
            else local = path;
        }
        return (useNetwork ? network : null, Path.GetFullPath(local, AppBaseDirectory));
    }

    internal static (string Path, bool IsLocal) Template(string key, string file, bool allowLocal = true)
    {
        var paths = Read("TEMPLATE_PATH", key, "QHS_xltm");
        if (DatabaseManager.ActiveDatabaseMode == 1)
        {
            if (string.IsNullOrWhiteSpace(paths.Network))
                throw new IOException($"[MOD1] 네트워크 템플릿 경로({key}_N)가 공통코드에 설정되어 있지 않습니다.");
            string networkFile = Path.Combine(paths.Network, file);
            using var stream = File.Open(networkFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return (networkFile, false);
        }

        string localFile = Path.Combine(paths.Local, file);
        using var localStream = File.Open(localFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return (localFile, true);
    }

    internal static (string? Network, string Local) Output(string key) =>
        Read("OUTPUT_PATH", key, Path.Combine("OUTPUT", key));

    internal static string ResolveOutputDirectory(string key, string localDefault)
    {
        var paths = Read("OUTPUT_PATH", key, localDefault);
        if (DatabaseManager.ActiveDatabaseMode == 1)
        {
            if (string.IsNullOrWhiteSpace(paths.Network))
                throw new IOException($"[MOD1] 네트워크 출력 경로({key}_N)가 공통코드에 설정되어 있지 않습니다.");
            return paths.Network;
        }
        return paths.Local;
    }

    internal static (string Path, bool IsLocal) Save(string key, string file, Action<string> write, bool allowLocal = true)
    {
        var paths = Output(key);
        if (DatabaseManager.ActiveDatabaseMode == 1)
        {
            if (string.IsNullOrWhiteSpace(paths.Network))
                throw new IOException($"[MOD1] 네트워크 출력 경로({key}_N)가 공통코드에 설정되어 있지 않습니다.");
            return (WriteFile(paths.Network, file, write), false);
        }
        return (WriteFile(paths.Local, file, write), true);
    }

    private static string WriteFile(string directory, string file, Action<string> write)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, file);
        var temporary = Path.Combine(directory, Guid.NewGuid().ToString("N") + Path.GetExtension(file));
        try
        {
            write(temporary);
            File.Move(temporary, path);
            return path;
        }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
}

