using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Data;
using Microsoft.Data.Sqlite;

namespace QCS
{
    public sealed class CasRefLookupConverter : IValueConverter
    {
        private static readonly object CacheLock = new();
        private static DateTime _cacheLoadedAt = DateTime.MinValue;
        private static Dictionary<string, Dictionary<string, string>> _cache = new(StringComparer.OrdinalIgnoreCase);

        private static Dictionary<string, Dictionary<string, string>> GetCache()
        {
            lock (CacheLock)
            {
                if ((DateTime.UtcNow - _cacheLoadedAt).TotalSeconds < 30 && _cache.Count > 0)
                    return _cache;

                var next = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                try
                {
                    using var conn = DatabaseManager.OpenConnection("reference");
                    using var cmd = conn.CreateCommand();
                    cmd.CommandText = @"SELECT casref_cas_no, casref_type, casref_value FROM casref_mstr
                        WHERE casref_type IN ('인체','사고','제한','중점','잔류','배출량')
                        ORDER BY casref_id";
                    using var reader = cmd.ExecuteReader();
                    while (reader.Read())
                    {
                        string cas = reader.IsDBNull(0) ? "" : (reader.GetString(0) ?? "").Trim().Replace(" ", "");
                        string type = reader.IsDBNull(1) ? "" : (reader.GetString(1) ?? "").Trim();
                        string val = reader.IsDBNull(2) ? "" : (reader.GetString(2) ?? "").Trim();
                        if (cas.Length == 0 || type.Length == 0) continue;
                        if (!next.TryGetValue(cas, out var byType))
                        {
                            byType = new Dictionary<string, string>(StringComparer.Ordinal);
                            next[cas] = byType;
                        }
                        if (!byType.ContainsKey(type))
                            byType[type] = val;
                    }
                    _cache = next;
                    _cacheLoadedAt = DateTime.UtcNow;
                }
                catch { }
                return _cache;
            }
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string cas = (System.Convert.ToString(value) ?? "").Trim().Replace(" ", "");
            string type = (System.Convert.ToString(parameter) ?? "").Trim();
            if (cas.Length == 0 || type.Length == 0) return "";
            var cache = GetCache();
            return cache.TryGetValue(cas, out var byType) && byType.TryGetValue(type, out var text) ? text : "";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            System.Windows.Data.Binding.DoNothing;
    }
}
