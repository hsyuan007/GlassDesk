using System.Windows.Interop;
using System.Windows.Media;
using GlassDesk.Services;

namespace GlassDesk;

/// <summary>
/// 自定义超轻启动入口：
/// 1) 守护进程模式 (--tray-guard) 完全跳过 WPF / WinForms 初始化，仅占 ~3-5 MB 私有内存；
/// 2) 主进程模式在任何 WPF 窗口或 MediaContext 诞生之前第一时间锁死 RenderMode.SoftwareOnly，
///    彻底杜绝 nvd3dumx.dll / nvgpucomp64.dll / D3DCompiler_47_cor3.dll 加载，节省 35+ MB 内存与零 GPU 干扰。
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

        // 在创建 WPF Application 前锁死全局纯软件渲染，确保永不触发 NVIDIA D3D9 驱动加载
        RenderOptions.ProcessRenderMode = RenderMode.SoftwareOnly;

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
