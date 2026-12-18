using System.IO;
using System.Text.Json;

namespace ComputerUsageStats;

/// <summary>
/// 统计数据持久化：每天一个文件（usage/yyyy-MM-dd.json），原子写入（临时文件 + 替换），
/// 保留最近 35 天。旧版单文件 usage.json 在首次启动时自动拆分迁移。
/// </summary>
public class UsageStore
{
    public class DayData
    {
        public Dictionary<string, long> Apps { get; set; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, long> Hours { get; set; } = new(); // key: "0".."23"
    }

    /// <summary>单日文件结构。</summary>
    private class DayFile
    {
        public string Date { get; set; } = "";
        public Dictionary<string, long> Apps { get; set; } = new();
        public Dictionary<string, long> Hours { get; set; } = new();
    }

    private static readonly string Dir = @"D:\电脑使用时间统计数据";
    private static readonly string UsageDir = Path.Combine(Dir, "usage");
    private static readonly string LegacyFile = Path.Combine(Dir, "usage.json");
    private static readonly string LegacyBackup = Path.Combine(Dir, "usage.legacy.json");

    /// <summary>保留天数：需覆盖"过去30天"视图，留 5 天余量。</summary>
    private const int RetentionDays = 35;

    /// <summary>最早可查询的日期。</summary>
    public static DateTime EarliestAvailable => DateTime.Today.AddDays(-(RetentionDays - 1));

    private readonly object _lock = new();
    private readonly Dictionary<string, DayData> _cache = new();
    private readonly HashSet<string> _dirty = new();
    private DateTime _lastSave = DateTime.MinValue;

    public UsageStore()
    {
        MigrateLegacy();
    }

    private static string FileFor(string dateKey) => Path.Combine(UsageDir, dateKey + ".json");

    // ---- 读取 ----

    public DayData GetDay(string dateKey)
    {
        lock (_lock)
        {
            return Copy(LoadDay(dateKey) ?? new DayData());
        }
    }

    /// <summary>最近 n 天（含今天）的日期键与日总量，按日期升序。</summary>
    public List<(string Date, long TotalSeconds)> GetRecentDays(int n) =>
        GetDaysEndingAt(DateTime.Today, n);

    /// <summary>以 endDate 为最后一天的连续 n 天，按日期升序。</summary>
    public List<(string Date, long TotalSeconds)> GetDaysEndingAt(DateTime endDate, int n)
    {
        lock (_lock)
        {
            var result = new List<(string, long)>();
            for (int i = n - 1; i >= 0; i--)
            {
                var key = endDate.AddDays(-i).ToString("yyyy-MM-dd");
                var day = LoadDay(key);
                result.Add((key, day == null ? 0 : SumApps(day.Apps)));
            }
            return result;
        }
    }

    /// <summary>最近 n 天各应用累计秒数，降序。</summary>
    public List<(string App, long Seconds)> GetAggregatedApps(int n) =>
        GetAggregatedAppsEndingAt(DateTime.Today, n);

    /// <summary>以 endDate 为最后一天的连续 n 天，各应用累计秒数，降序。</summary>
    public List<(string App, long Seconds)> GetAggregatedAppsEndingAt(DateTime endDate, int n)
    {
        lock (_lock)
        {
            var agg = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            for (int i = n - 1; i >= 0; i--)
            {
                var key = endDate.AddDays(-i).ToString("yyyy-MM-dd");
                var day = LoadDay(key);
                if (day == null) continue;

                foreach (var (app, secs) in day.Apps)
                {
                    if (IsFilteredApp(app)) continue;
                    agg[app] = agg.TryGetValue(app, out var v) ? v + secs : secs;
                }
            }
            return agg.OrderByDescending(kv => kv.Value).Select(kv => (kv.Key, kv.Value)).ToList();
        }
    }

    /// <summary>加载某天（带内存缓存）；文件不存在返回 null。</summary>
    private DayData? LoadDay(string dateKey)
    {
        if (_cache.TryGetValue(dateKey, out var cached)) return cached;

        var file = FileFor(dateKey);
        if (!File.Exists(file)) return null;

        try
        {
            var data = JsonSerializer.Deserialize<DayFile>(File.ReadAllText(file));
            if (data == null) return null;

            var day = new DayData
            {
                Apps = NormalizeApps(data.Apps),
                Hours = new Dictionary<string, long>(data.Hours),
            };
            _cache[dateKey] = day;
            return day;
        }
        catch
        {
            return null;
        }
    }

    // ---- 写入 ----

    public void AddSeconds(string dateKey, int hour, string appName, long seconds)
    {
        lock (_lock)
        {
            if (!_cache.TryGetValue(dateKey, out var day))
            {
                day = LoadDay(dateKey) ?? new DayData();
                _cache[dateKey] = day;
            }

            day.Apps[appName] = day.Apps.TryGetValue(appName, out var v) ? v + seconds : seconds;
            var hk = hour.ToString();
            day.Hours[hk] = day.Hours.TryGetValue(hk, out var h) ? h + seconds : seconds;

            _dirty.Add(dateKey); // 跨天时前一天的数据也会被写盘
        }
    }

    /// <summary>节流保存：距上次保存超过 30 秒才真正写盘。</summary>
    public void SaveThrottled()
    {
        if ((DateTime.UtcNow - _lastSave).TotalSeconds < 30)
            return;
        SaveNow();
    }

    public void SaveNow()
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(UsageDir);

                // 写入所有有变化的天（通常只有今天；跨天瞬间会包含前一天）
                foreach (var key in _dirty.ToList())
                {
                    if (_cache.TryGetValue(key, out var day))
                        WriteAtomic(FileFor(key), key, day);
                }
                _dirty.Clear();

                // 清理超期文件
                var cutoff = DateTime.Today.AddDays(-(RetentionDays - 1));
                foreach (var file in Directory.GetFiles(UsageDir, "*.json"))
                {
                    var name = Path.GetFileNameWithoutExtension(file);
                    if (DateTime.TryParse(name, out var date) && date < cutoff)
                    {
                        try { File.Delete(file); } catch { }
                        _cache.Remove(name);
                    }
                }

                WriteSpecDoc();
                _lastSave = DateTime.UtcNow;
            }
            catch
            {
                // 写盘失败下次再试
            }
        }
    }

    /// <summary>
    /// 原子写入：先写 .tmp 再替换目标文件。读方（如记事本）只会看到替换前或替换后的
    /// 完整文件，不会读到半截内容。
    /// </summary>
    private static void WriteAtomic(string path, string dateKey, DayData day)
    {
        var payload = new DayFile
        {
            Date = dateKey,
            Apps = new Dictionary<string, long>(day.Apps),
            Hours = new Dictionary<string, long>(day.Hours),
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        var tmp = path + ".tmp";

        File.WriteAllText(tmp, json);
        if (File.Exists(path))
            File.Replace(tmp, path, null);
        else
            File.Move(tmp, path);
    }

    // ---- 旧版迁移 ----

    /// <summary>把旧版单文件 usage.json 拆分为每天一个文件，原文件改名为 usage.legacy.json。</summary>
    private void MigrateLegacy()
    {
        if (!File.Exists(LegacyFile)) return;

        try
        {
            var days = ParseLegacy(File.ReadAllText(LegacyFile));
            if (days == null) return;

            Directory.CreateDirectory(UsageDir);
            foreach (var (key, day) in days)
            {
                var file = FileFor(key);
                if (!File.Exists(file))
                    WriteAtomic(file, key, day);
                _cache[key] = day;
            }

            File.Move(LegacyFile, LegacyBackup, true);
        }
        catch
        {
            // 迁移失败则保留原文件，下次再试
        }
    }

    /// <summary>解析 v1/v2 旧格式。</summary>
    private static Dictionary<string, DayData>? ParseLegacy(string json)
    {
        var result = new Dictionary<string, DayData>();
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        if (!root.TryGetProperty("Days", out var daysEl) || daysEl.ValueKind != JsonValueKind.Object)
            return null;

        bool isV2 = root.TryGetProperty("Version", out var ver) && ver.TryGetInt32(out var vn) && vn >= 2;

        foreach (var dayProp in daysEl.EnumerateObject())
        {
            var day = new DayData();

            if (isV2)
            {
                if (dayProp.Value.TryGetProperty("Apps", out var appsEl))
                    foreach (var app in appsEl.EnumerateObject())
                        if (app.Value.TryGetInt64(out var secs))
                            day.Apps[app.Name] = day.Apps.TryGetValue(app.Name, out var old) ? old + secs : secs;

                if (dayProp.Value.TryGetProperty("Hours", out var hoursEl))
                    foreach (var h in hoursEl.EnumerateObject())
                        if (h.Value.TryGetInt64(out var secs))
                            day.Hours[h.Name] = secs;
            }
            else
            {
                // v1：Days.{date}.{app: secs}
                foreach (var app in dayProp.Value.EnumerateObject())
                    if (app.Value.TryGetInt64(out var secs))
                        day.Apps[app.Name] = day.Apps.TryGetValue(app.Name, out var old) ? old + secs : secs;
            }

            if (day.Apps.Count > 0 || day.Hours.Count > 0)
                result[dayProp.Name] = day;
        }

        return result;
    }

    // ---- 工具 ----

    /// <summary>合并仅大小写不同的应用键，并统一为不区分大小写的字典。</summary>
    private static Dictionary<string, long> NormalizeApps(Dictionary<string, long> apps)
    {
        var merged = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, seconds) in apps)
            merged[key] = merged.TryGetValue(key, out var existing) ? existing + seconds : seconds;
        return merged;
    }

    private static DayData Copy(DayData d)
    {
        var apps = new Dictionary<string, long>(d.Apps);
        foreach (var key in apps.Keys.Where(IsFilteredApp).ToList())
            apps.Remove(key);

        return new DayData
        {
            Apps = apps,
            Hours = new Dictionary<string, long>(d.Hours),
        };
    }

    /// <summary>锁屏应用（LockApp）始终不计入统计与展示。</summary>
    private static bool IsFilteredApp(string appName) =>
        appName.StartsWith("LockApp", StringComparison.OrdinalIgnoreCase);

    private static long SumApps(Dictionary<string, long> apps) =>
        apps.Where(kv => !IsFilteredApp(kv.Key)).Sum(kv => kv.Value);

    /// <summary>数据交换规范说明，随数据文件一同维护（每次保存刷新，保持与程序同步）。</summary>
    private static void WriteSpecDoc()
    {
        var doc = Path.Combine(Dir, "数据格式说明.txt");
        File.WriteAllText(doc, """
            电脑使用时间统计 - 数据格式说明
            ================================

            目录结构：
              usage\yyyy-MM-dd.json   每天一个数据文件（推荐直接阅读此文件）
              settings.json           窗口位置/尺寸与统计选项
              apppaths.json           应用显示名 → exe 路径（图标/打开路径用）
              数据格式说明.txt        本说明

            单日文件结构（UTF-8）：
            {
              "Date": "2026-12-13",
              "Apps": { "应用显示名": 秒数, ... },   // 各应用当日累计前台时长
              "Hours": { "17": 秒数, ... }           // 按小时分布，key 为 0-23
            }

            规则：
            - 单位为秒（整数）；中文显示名以 JSON 标准转义存储，解析后即中文。
            - 应用显示名优先取 exe 的文件描述，否则为进程名。
            - 写入为原子操作（先写 .tmp 再替换），用编辑器打开时不会读到半截内容。
            - 保留最近 35 天，更早的日期文件在保存时自动删除。
            - 旧版单文件 usage.json 已自动拆分迁移，原文件保留为 usage.legacy.json，
              确认无误后可自行删除。
            - 手动编辑后重启小组件生效；格式错误时该天数据按空处理。
            """);
    }
}