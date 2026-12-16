using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace PiDesk;

public partial class App : Application
{
#if CONPTY_PREVIEW
    internal static readonly string Storage = Environment.GetEnvironmentVariable("PI_DESK_PREVIEW_HOME")
        ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDeskPreview");
    internal static readonly string Runtime = Environment.GetEnvironmentVariable("PI_DESK_PREVIEW_HOME")
        ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk");
    private const string InstanceName = "PiDesk.Preview";
#else
    internal static readonly string Storage = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PiDesk");
    internal static readonly string Runtime = Storage;
    private const string InstanceName = "PiDesk";
#endif
    private Mutex? _hostMutex;
    private bool _ownsHostMutex;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hwnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hwnd);

    protected override void OnStartup(StartupEventArgs e)
    {
        bool createdNew;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var sid = identity.User?.Value ?? throw new InvalidOperationException("无法读取当前用户 SID。");
            var mutexName = $@"Global\{InstanceName}.HostInstance.{sid}";
            _hostMutex = new Mutex(initiallyOwned: true, mutexName, out createdNew);
        }
        catch (Exception error)
        {
            TerminalWindow.Log($"宿主单实例互斥初始化异常，本次启动已取消：{error.Message}");
            Shutdown(1);
            return;
        }

        if (!createdNew)
        {
            TryFocusExistingInstance();
            Shutdown(0);
            return;
        }
        _ownsHostMutex = true;

        // WPF 默认走 D3D9 硬件渲染，在 ToDesk / 远控虚拟显卡 / 合盖无屏环境下容易整窗隐形透明；
        // PiDesk 自身只绘制静态深色侧栏与标题栏（终端由 WindowsTerminal 独立 GPU 渲染），默认软件渲染更稳且省显存。
        if (!e.Args.Contains("--hardware-render", StringComparer.OrdinalIgnoreCase))
        {
            RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;
        }
        UseRightwardMenuDrop();
        base.OnStartup(e);
    }

    // 菜单统一从鼠标右侧弹出。Windows「惯用手」为右手（触屏设备默认）时 WPF 会把菜单和子菜单弹到左侧，
    // 用鼠标操作时像弹错了方向。WPF 没有公开开关，只能改 SystemParameters 的缓存字段；字段不存在时保持系统行为。
    private static void UseRightwardMenuDrop()
    {
        var field = typeof(SystemParameters).GetField("_menuDropAlignment", BindingFlags.NonPublic | BindingFlags.Static);
        if (field?.FieldType != typeof(bool)) return;
        // 先读一次属性让缓存生效，再覆盖缓存值；系统设置变化会使缓存失效，届时重新覆盖。
        void Apply()
        {
            if (SystemParameters.MenuDropAlignment) field.SetValue(null, false);
        }
        Apply();
        SystemParameters.StaticPropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SystemParameters.MenuDropAlignment)) Apply();
        };
    }

    protected override void OnExit(ExitEventArgs e)
    {
        if (_hostMutex is not null)
        {
            if (_ownsHostMutex)
            {
                try { _hostMutex.ReleaseMutex(); } catch { }
            }
            _ownsHostMutex = false;
            _hostMutex.Dispose();
            _hostMutex = null;
        }
        base.OnExit(e);
    }

    private static void TryFocusExistingInstance()
    {
        try
        {
            var currentPid = Environment.ProcessId;
            // 首个实例可能仍在启动、句柄尚未就绪，短时间内重试避免用户看不到任何反应。
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (true)
            {
                foreach (var proc in Process.GetProcessesByName(InstanceName))
                {
                    using (proc)
                    {
                        if (proc.Id == currentPid) continue;
                        var hwnd = proc.MainWindowHandle;
                        if (hwnd == IntPtr.Zero) continue;
                        if (IsIconic(hwnd)) ShowWindow(hwnd, 9); // SW_RESTORE
                        Native.SetForegroundWindow(hwnd);
                        return;
                    }
                }
                if (DateTime.UtcNow >= deadline) return;
                Thread.Sleep(100);
            }
        }
        catch
        {
            // Ignore foreground failure.
        }
    }
}
