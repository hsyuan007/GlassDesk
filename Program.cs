using System.Runtime.CompilerServices;
using System.Windows.Interop;
using System.Windows.Media;
using GlassDesk.Services;

namespace GlassDesk;

/// <summary>
/// 自定义超轻启动入口：
/// 1) 守护进程模式 (--tray-guard) 通过 NoInlining 彻底隔离 WPF 程序集 JIT 加载，极低私有内存；
/// 2) 主进程模式在任何 WPF 窗口或 MediaContext 诞生之前第一时间锁死 RenderMode.SoftwareOnly，
///    彻底杜绝显卡驱动与显存占用，节省 35+ MB 内存与零 GPU 干扰。
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--tray-guard", var owner])
        {
            TrayLayout.WaitForOwner(owner);
            return;
        }

        RunWpfApplication();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void RunWpfApplication()
    {
        // 在创建 WPF Application 前锁死全局纯软件渲染，确保永不触发 GPU D3D 驱动加载
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
