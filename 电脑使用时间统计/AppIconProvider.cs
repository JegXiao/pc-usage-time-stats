using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Color = System.Windows.Media.Color;
using ImageSource = System.Windows.Media.ImageSource;
using Icon = System.Drawing.Icon;

namespace ComputerUsageStats;

/// <summary>
/// 应用图标与代表色：按显示名解析 exe 路径并提取图标，
/// 环形图颜色取图标像素平均色（提饱和度并约束亮度，保证深浅色主题下都可辨）。
/// </summary>
public static class AppIconProvider
{
    private static readonly string MapFile =
        Path.Combine(@"D:\电脑使用时间统计数据", "apppaths.json");

    private static readonly Dictionary<string, string> _paths = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);

    private class CacheEntry
    {
        public ImageSource? Icon;
        public Color Average;
        public bool Computed;
    }

    static AppIconProvider()
    {
        LoadMap();
    }

    // ---- 路径登记（由统计核心调用） ----

    public static void Register(string displayName, string? exePath)
    {
        if (string.IsNullOrWhiteSpace(displayName) || string.IsNullOrWhiteSpace(exePath)) return;
        if (_paths.TryGetValue(displayName, out var old) && string.Equals(old, exePath, StringComparison.OrdinalIgnoreCase))
            return;

        _paths[displayName] = exePath;
        _cache.Remove(displayName);
        SaveMap();
    }

    /// <summary>
    /// 启动时扫描当前运行中的进程，补齐"显示名 → exe 路径"映射，
    /// 让历史应用（此刻未运行）也能显示图标。批量更新后只落盘一次。
    /// </summary>
    public static void ScanRunning()
    {
        bool changed = false;
        foreach (var proc in System.Diagnostics.Process.GetProcesses())
        {
            try
            {
                var path = GetProcessPath(proc.Id);
                if (string.IsNullOrEmpty(path)) continue;

                var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(path);
                var desc = string.IsNullOrWhiteSpace(info.FileDescription) ? proc.ProcessName : info.FileDescription;

                if (_paths.TryGetValue(desc, out var old) && string.Equals(old, path, StringComparison.OrdinalIgnoreCase))
                    continue;

                _paths[desc] = path;
                _cache.Remove(desc);
                changed = true;
            }
            catch
            {
                // 系统进程无权限读取，跳过
            }
            finally
            {
                proc.Dispose();
            }
        }

        if (changed) SaveMap();
    }

    // ---- 进程路径读取 ----

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr handle, int flags,
        System.Text.StringBuilder path, ref int size);

    private const uint ProcessQueryLimitedInformation = 0x1000;

    /// <summary>
    /// 取进程 exe 路径。比 Process.MainModule 更宽松，可读取提权/受保护进程
    /// （MainModule 在跨位数或权限不足时会直接抛异常）。
    /// </summary>
    public static string? GetProcessPath(int pid)
    {
        var h = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (h == IntPtr.Zero) return null;

        try
        {
            var sb = new System.Text.StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    // ---- 对外查询 ----

    public static ImageSource? GetIcon(string displayName) => Ensure(displayName).Icon;

    /// <summary>已记录的 exe 完整路径；没有记录时返回 null。</summary>
    public static string? GetPath(string displayName) =>
        _paths.TryGetValue(displayName, out var path) ? path : null;

    /// <summary>图标平均色；取不到图标时返回 null。</summary>
    public static Color? GetAverageColor(string displayName)
    {
        var e = Ensure(displayName);
        return e.Computed && e.Icon != null ? e.Average : null;
    }

    private static CacheEntry Ensure(string displayName)
    {
        if (_cache.TryGetValue(displayName, out var entry))
            return entry;

        entry = new CacheEntry();
        try
        {
            if (_paths.TryGetValue(displayName, out var path) && File.Exists(path))
            {
                using var icon = Icon.ExtractAssociatedIcon(path);
                if (icon != null)
                {
                    entry.Average = ComputeAverageColor(icon);
                    var bs = Imaging.CreateBitmapSourceFromHIcon(
                        icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    bs.Freeze();
                    entry.Icon = bs;
                }
            }
        }
        catch
        {
            // 取不到图标：调用方回退到色点 / 调色板
        }

        entry.Computed = true;
        _cache[displayName] = entry;
        return entry;
    }

    // ---- 平均色 ----

    private static Color ComputeAverageColor(Icon icon)
    {
        using var bmp = icon.ToBitmap();
        using var small = new System.Drawing.Bitmap(bmp, new System.Drawing.Size(16, 16));

        long r = 0, g = 0, b = 0;
        int n = 0;
        for (int y = 0; y < 16; y++)
        {
            for (int x = 0; x < 16; x++)
            {
                var p = small.GetPixel(x, y);
                if (p.A < 100) continue; // 跳过透明像素，避免把边缘混成灰
                r += p.R; g += p.G; b += p.B; n++;
            }
        }
        if (n == 0) return Color.FromRgb(0x8A, 0x8A, 0x8A);

        var avg = Color.FromRgb((byte)(r / n), (byte)(g / n), (byte)(b / n));
        return NormalizeForRing(avg);
    }

    /// <summary>提饱和度、约束亮度，避免纯白/纯黑图标在圆环上不可见。</summary>
    private static Color NormalizeForRing(Color c)
    {
        RgbToHsv(c.R, c.G, c.B, out var h, out var s, out var v);

        if (s < 0.08)
        {
            // 近似灰阶图标：保持中性，只保证亮度可辨
            s = 0.05;
            v = Math.Clamp(v, 0.45, 0.75);
        }
        else
        {
            s = Math.Clamp(s * 1.5 + 0.12, 0.42, 0.95);
            v = Math.Clamp(v, 0.45, 0.9);
        }

        HsvToRgb(h, s, v, out var r, out var g, out var b);
        return Color.FromRgb(r, g, b);
    }

    private static void RgbToHsv(byte r8, byte g8, byte b8, out double h, out double s, out double v)
    {
        double r = r8 / 255.0, g = g8 / 255.0, b = b8 / 255.0;
        double max = Math.Max(r, Math.Max(g, b));
        double min = Math.Min(r, Math.Min(g, b));
        double d = max - min;

        v = max;
        s = max <= 0 ? 0 : d / max;

        if (d <= 0) { h = 0; return; }
        if (max == r) h = 60 * (((g - b) / d) % 6);
        else if (max == g) h = 60 * ((b - r) / d + 2);
        else h = 60 * ((r - g) / d + 4);
        if (h < 0) h += 360;
    }

    private static void HsvToRgb(double h, double s, double v, out byte r8, out byte g8, out byte b8)
    {
        double c = v * s;
        double x = c * (1 - Math.Abs((h / 60 % 2) - 1));
        double m = v - c;
        double r, g, b;

        if (h < 60) (r, g, b) = (c, x, 0);
        else if (h < 120) (r, g, b) = (x, c, 0);
        else if (h < 180) (r, g, b) = (0, c, x);
        else if (h < 240) (r, g, b) = (0, x, c);
        else if (h < 300) (r, g, b) = (x, 0, c);
        else (r, g, b) = (c, 0, x);

        r8 = (byte)Math.Round((r + m) * 255);
        g8 = (byte)Math.Round((g + m) * 255);
        b8 = (byte)Math.Round((b + m) * 255);
    }

    // ---- 路径映射持久化 ----

    private static void LoadMap()
    {
        try
        {
            if (!File.Exists(MapFile)) return;
            var loaded = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(MapFile));
            if (loaded == null) return;
            foreach (var (k, v) in loaded) _paths[k] = v;
        }
        catch
        {
            // 损坏则从空开始
        }
    }

    private static void SaveMap()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(MapFile)!);
            File.WriteAllText(MapFile, JsonSerializer.Serialize(_paths, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch
        {
            // 写失败下次再试
        }
    }
}