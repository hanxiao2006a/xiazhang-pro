using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
// CS0104 修复：ImplicitUsings 引入 WinForms 命名空间后与 WPF 同名类型冲突，显式别名锁定 WPF 版
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;

namespace XiazhangPro.ServerManager;

// 服务器图形管理界面入口：单实例 + 全局异常捕获（崩溃写日志并弹窗，不静默消失）
public partial class App : Application
{
    private static Mutex? _mutex;

    protected override void OnStartup(StartupEventArgs e)
    {
        // 一键添加防火墙规则时以管理员身份自重启：只做这一件事后退出
        if (e.Args.Contains("--add-firewall"))
        {
            // 必须全限定：Application.MainWindow 属性会遮蔽同名类型 MainWindow，
            // 写 MainWindow. 会被解析成 Window 实例成员（CS1061/CS8130）
            var (ok, msg) = XiazhangPro.ServerManager.MainWindow.AddFirewallRuleDirect();
            MessageBox.Show(ok ? "防火墙放行规则已添加：夏种财务专业版服务器。\n员工电脑现在可以连接本机服务器了。"
                               : "添加防火墙规则失败：\n" + msg + "\n\n可手动处理：Windows 安全中心 → 防火墙 → 允许应用通过防火墙，勾选 XiazhangPro.Server。",
                "夏种财务服务器管理", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            Shutdown();
            return;
        }

        _mutex = new Mutex(true, "XiazhangPro.ServerManager.SingleInstance", out var createdNew);
        if (!createdNew)
        {
            MessageBox.Show("夏种财务服务器管理已经在运行了，请在任务栏找到它的窗口。", "夏种财务服务器管理",
                MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, args) => { ReportCrash(args.Exception); args.Handled = true; };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            if (args.ExceptionObject is Exception ex) ReportCrash(ex);
        };
        TaskScheduler.UnobservedTaskException += (_, args) => args.SetObserved();
        base.OnStartup(e);
    }

    private static void ReportCrash(Exception ex)
    {
        var logPath = "";
        try
        {
            logPath = Path.Combine(AppContext.BaseDirectory, "夏种财务服务器管理错误日志.txt");
            File.AppendAllText(logPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {ex}\n\n");
        }
        catch { }
        try
        {
            MessageBox.Show($"服务器管理界面遇到问题，已记录到错误日志：\n{logPath}\n\n原因：{ex.Message}",
                "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { }
    }
}
