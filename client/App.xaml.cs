using System.IO;
using System.Windows;
using System.Windows.Threading;

namespace XiazhangPro.Client;

public partial class App : Application
{
    public App()
    {
        // 全局未处理异常捕获（Han 2026-12-22 真机：双击图标无窗口无报错）：
        // 启动/运行崩溃写日志到程序目录与桌面「夏种财务错误日志.txt」并弹窗显示原因，不再静默消失。
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            LogError("未处理异常", e.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogError("后台任务异常", e.Exception);
            e.SetObserved();
        };
    }

    void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        string path = LogError("界面异常", e.Exception);
        e.Handled = true; // 弹窗告知后尽量保持程序运行，避免直接消失
        try
        {
            MessageBox.Show(
                "夏种财务遇到问题，已记录到错误日志：\n" + path + "\n\n原因：" + e.Exception.Message +
                "\n\n如果窗口没有出现，请把桌面上的「夏种财务错误日志.txt」发给作者排查。",
                "夏种财务专业版", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        catch { }
    }

    // 写错误日志：程序目录优先，桌面兜底；返回实际写入路径（都失败返回空串）
    public static string LogError(string stage, Exception? ex)
    {
        string text = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {stage}\r\n{ex}\r\n\r\n";
        string written = "";
        foreach (var dir in new[]
        {
            AppContext.BaseDirectory,
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.GetTempPath()
        })
        {
            try
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                string p = Path.Combine(dir, "夏种财务错误日志.txt");
                File.AppendAllText(p, text);
                if (written == "") written = p;
            }
            catch { }
        }
        return written;
    }
}
