using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows.Data;

namespace QCS
{
    public sealed class CasRefLookupConverter : IValueConverter
    {
        private static readonly object CacheLock = new();
        private static DateTime _cacheLoadedAt = DateTime.MinValue;
        private static Dictionary<string, Dictionary<string, string>> _cache = new(StringComparer.OrdinalIgnoreCase);

        internal static void Invalidate()
        {
            lock (CacheLock) _cacheLoadedAt = DateTime.MinValue;
        }

        private static Dictionary<string, Dictionary<string, string>> GetCache()
        {
            lock (CacheLock)
            {
                if ((DateTime.UtcNow - _cacheLoadedAt).TotalSeconds < 30 && _cache.Count > 0)
                    return _cache;

                try
                {
                    using var conn = DatabaseManager.OpenConnection("reference");
                    _cache = CasReferenceLookup.Read(conn);
                    _cacheLoadedAt = DateTime.UtcNow;
                }
                catch { }
                return _cache;
            }
        }

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            string cas = CasReferenceLookup.Key(System.Convert.ToString(value));
            string type = (System.Convert.ToString(parameter) ?? "").Trim();
            if (cas.Length == 0 || type.Length == 0) return "";
            var cache = GetCache();
            return cache.TryGetValue(cas, out var byType) && byType.TryGetValue(type, out var text) ? text : "";
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            System.Windows.Data.Binding.DoNothing;
    }
}
