using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace ComputerUsageStats;

/// <summary>前台窗口轮询统计：记录当前前台应用，把轮询间隔累加到它的使用时长。</summary>
public class AppUsageTracker
{
    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int count);

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int count);

    /// <summary>前台应用变化时触发（进程名, 显示名, 窗口标题）。</summary>
    public event Action<string, string, string>? ForegroundAppChanged;

    private readonly Dictionary<int, string> _displayNames = new();

    /// <summary>各应用最后一次被计时的时刻（仅内存，重启后为空）。</summary>
    private readonly Dictionary<string, DateTime> _lastSeen = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>查询某应用最后一次被计时的时间。</summary>
    public bool TryGetLastSeen(string displayName, out DateTime when) =>
        _lastSeen.TryGetValue(displayName, out when);

    /// <summary>轮询一次：把 interval 秒计入当前前台应用；跨天时归档到正确的日期。</summary>
    public void Record(UsageStore store, double intervalSeconds)
    {
        var now = DateTime.Now;
        var (pid, procName, display) = GetForegroundApp();
        if (procName == null)
            return;

        // 注：不排除自身进程——详情统计窗口被使用时会正常计入"电脑使用时间统计"。
        // 小组件本体带 WS_EX_NOACTIVATE 不抢焦点，因此不会自己给自己刷时长。

        // 锁屏界面（LockApp.exe）不计入，避免待机时间被算作使用
        if (procName.Equals("LockApp", StringComparison.OrdinalIgnoreCase) ||
            display.StartsWith("LockApp", StringComparison.OrdinalIgnoreCase))
            return;

        // 仅显示桌面、没有窗口激活时不计时
        if (IsDesktopWindow(GetForegroundWindow()))
            return;

        store.AddSeconds(now.ToString("yyyy-MM-dd"), now.Hour, display, (long)Math.Round(intervalSeconds));
        _lastSeen[display] = now;
    }

    /// <summary>判断窗口是否为桌面本身（点桌面、Win+D 之后的前台窗口）。</summary>
    private static bool IsDesktopWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (hwnd == GetShellWindow()) return true;

        var name = new StringBuilder(64);
        GetClassName(hwnd, name, 64);
        return name.ToString() is "Progman" or "WorkerW";
    }

    private (uint pid, string? procName, string displayName) GetForegroundApp()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero)
            return (0, null, "");

        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0)
            return (0, null, "");

        string procName;
        try
        {
            using var proc = Process.GetProcessById((int)pid);
            procName = proc.ProcessName;
        }
        catch
        {
            // 进程刚退出
            return (0, null, "");
        }

        if (!_displayNames.TryGetValue((int)pid, out var display))
        {
            var (desc, path) = GetProcessInfo((int)pid);
            display = desc ?? procName;
            _displayNames[(int)pid] = display;
            AppIconProvider.Register(display, path);
        }

        var title = new StringBuilder(256);
        GetWindowText(hwnd, title, 256);
        ForegroundAppChanged?.Invoke(procName, display, title.ToString());
        return (pid, procName, display);
    }

    /// <summary>取进程的文件描述（显示名）与可执行文件路径。</summary>
    private static (string? description, string? path) GetProcessInfo(int pid)
    {
        try
        {
            // 优先用更宽松的 API（受保护进程 MainModule 会抛异常）
            var path = AppIconProvider.GetProcessPath(pid);
            if (string.IsNullOrEmpty(path))
                path = Process.GetProcessById(pid).MainModule?.FileName;

            if (path == null || !System.IO.File.Exists(path))
                return (null, null);

            var info = FileVersionInfo.GetVersionInfo(path);
            var desc = string.IsNullOrWhiteSpace(info.FileDescription) ? null : info.FileDescription;
            return (desc, path);
        }
        catch
        {
            return (null, null);
        }
    }
}
