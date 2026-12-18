using System.IO;
using System.Text.Json;

namespace PiDesk;

public static partial class Sessions
{
    private sealed record CachedIndexEntry(long Length, long MtimeTicks, SessionItem Item);

    private static readonly string IndexPath = Path.Combine(App.Storage, "session-index.json");

    private static readonly Dictionary<string, (long Length, DateTime Mtime, SessionItem Item)> Cache = LoadIndex();

    private static readonly string NamesPath = Path.Combine(App.Runtime, "session-names.json");

    private static readonly Dictionary<string, string> Names = LoadNames();

    private static readonly TimeSpan IndexFlushInterval = TimeSpan.FromSeconds(15);
    private static DateTime _lastIndexFlushUtc = DateTime.MinValue;
    private static bool _namesDirty;
    private static bool _indexDirty;

    private static Dictionary<string, (long Length, DateTime Mtime, SessionItem Item)> LoadIndex()
    {
        var map = new Dictionary<string, (long Length, DateTime Mtime, SessionItem Item)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(IndexPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, CachedIndexEntry>>(File.ReadAllText(IndexPath));
                if (parsed is not null)
                {
                    foreach (var (path, entry) in parsed)
                    {
                        if (entry?.Item is null) continue;
                        map[path] = (entry.Length, new DateTime(entry.MtimeTicks, DateTimeKind.Utc), entry.Item);
                    }
                }
            }
        }
        catch (Exception)
        {
            // 索引缓存损坏时重建即可
        }
        return map;
    }

    private static void FlushIndex(bool force = false)
    {
        if (!_indexDirty) return;
        var now = DateTime.UtcNow;
        if (!force && now - _lastIndexFlushUtc < IndexFlushInterval) return;
        try
        {
            var dir = Path.GetDirectoryName(IndexPath)!;
            Directory.CreateDirectory(dir);
            var payload = new Dictionary<string, CachedIndexEntry>(Cache.Count, StringComparer.OrdinalIgnoreCase);
            foreach (var (path, entry) in Cache)
            {
                payload[path] = new CachedIndexEntry(entry.Length, entry.Mtime.Ticks, entry.Item);
            }
            var temp = $"{IndexPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(payload));
            File.Move(temp, IndexPath, overwrite: true);
            _indexDirty = false;
            _lastIndexFlushUtc = now;
        }
        catch (Exception)
        {
            // 保留 _indexDirty，下次重试
        }
    }

    private static Dictionary<string, string> LoadNames()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (File.Exists(NamesPath))
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(NamesPath));
                if (parsed is not null)
                {
                    foreach (var pair in parsed) map[pair.Key] = pair.Value;
                }
            }
        }
        catch (Exception)
        {
            // 名字缓存损坏就重新扫
        }
        return map;
    }

    private static void RememberName(string file, string name)
    {
        if (string.IsNullOrEmpty(name)) return;
        if (Names.TryGetValue(file, out var existing) && existing == name) return;
        Names[file] = name;
        _namesDirty = true;
    }

    private static void FlushNames()
    {
        if (!_namesDirty) return;
        try
        {
            var dir = Path.GetDirectoryName(NamesPath)!;
            Directory.CreateDirectory(dir);
            var temp = $"{NamesPath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(Names));
            File.Move(temp, NamesPath, overwrite: true);
            _namesDirty = false;
        }
        catch (Exception)
        {
            // 保留 _namesDirty，下次重试
        }
    }
}
