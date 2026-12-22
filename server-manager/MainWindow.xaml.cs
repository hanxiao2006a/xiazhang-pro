using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
// CS0104 修复：ImplicitUsings 引入 WinForms 命名空间后与 WPF 同名类型冲突，显式别名锁定 WPF 版
using Application = System.Windows.Application;
using Button = System.Windows.Controls.Button;
using TextBox = System.Windows.Controls.TextBox;
using MessageBox = System.Windows.MessageBox;
using Clipboard = System.Windows.Clipboard;
using Color = System.Windows.Media.Color;

namespace XiazhangPro.ServerManager;

// 夏种财务专业版 服务器图形管理界面
// 真实联动：进程检测 + 本机回环管理接口（/api/local/*）+ server.log 文件日志，不假状态。
// 原控制台启动方式（启动服务器.bat / 双击服务器 exe）不受影响；关闭本窗口不停止服务器。
public partial class MainWindow : Window
{
    private const string ServerExeName = "XiazhangPro.Server.exe";
    private const string FirewallRuleName = "夏种财务专业版服务器";
    private const string AutostartTaskName = "XiazhangProServer";

    private static readonly HttpClient Http = new(new HttpClientHandler { UseProxy = false })
    {
        Timeout = TimeSpan.FromSeconds(3)
    };

    private string? _serverDir;
    private string? _serverExe;
    private int _port = 8866;
    private bool _running;
    private bool _busy;
    private bool _ready;
    private long _lastLogLength = -1;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(2.5) };

    public MainWindow()
    {
        InitializeComponent();
        try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        AutoScrollCheck.IsChecked = true;
        LocateServer();
        _port = ReadPortIni();
        PortBox.Text = _port.ToString();
        RefreshIps();
        _ready = true;
        _timer.Tick += async (_, _) => await RefreshAllAsync();
        _timer.Start();
        _ = RefreshAllAsync();
    }

    // ---------- 定位服务器程序 ----------
    // 安装版：管理界面与服务器同在 {app}\服务器；绿色版：同在 服务器-管理员笔记本；
    // 也兼容管理界面放在上一层（安装根目录/绿色包根目录）的情况。
    internal static string? LocateServerExe()
    {
        var baseDir = AppContext.BaseDirectory;
        var candidates = new[]
        {
            baseDir,
            Path.Combine(baseDir, "服务器"),
            Path.Combine(baseDir, "服务器-管理员笔记本"),
            Path.GetFullPath(Path.Combine(baseDir, "..", "服务器")),
            Path.GetFullPath(Path.Combine(baseDir, "..", "服务器-管理员笔记本")),
        };
        foreach (var dir in candidates)
        {
            var exe = Path.Combine(dir, ServerExeName);
            if (File.Exists(exe)) return exe;
        }
        return null;
    }

    private void LocateServer()
    {
        _serverExe = LocateServerExe();
        _serverDir = _serverExe == null ? null : Path.GetDirectoryName(_serverExe);
    }

    private string DataDir => _serverDir == null ? "" : Path.Combine(_serverDir, "xiazhang-pro-data");
    private string DbPath => Path.Combine(DataDir, "xiazhang-pro.db");
    private string LogPath => Path.Combine(DataDir, "server.log");
    private string IniPath => _serverDir == null ? "" : Path.Combine(_serverDir, "server.ini");

    private int ReadPortIni()
    {
        try
        {
            if (_serverDir != null && File.Exists(IniPath))
                foreach (var line in File.ReadAllLines(IniPath))
                {
                    var t = line.Trim();
                    if (t.StartsWith("port=", StringComparison.OrdinalIgnoreCase)
                        && int.TryParse(t[5..].Trim(), out var p) && p is >= 1 and <= 65535)
                        return p;
                }
        }
        catch { }
        return 8866;
    }

    private void WritePortIni(int port)
    {
        var lines = new List<string>();
        var replaced = false;
        if (File.Exists(IniPath))
            foreach (var line in File.ReadAllLines(IniPath))
            {
                if (line.Trim().StartsWith("port=", StringComparison.OrdinalIgnoreCase))
                {
                    if (!replaced) { lines.Add($"port={port}"); replaced = true; }
                }
                else lines.Add(line);
            }
        if (!replaced) lines.Add($"port={port}");
        File.WriteAllLines(IniPath, lines);
    }

    // ---------- 状态刷新 ----------
    private async Task RefreshAllAsync()
    {
        if (!_ready || _busy) return;
        _busy = true;
        try
        {
            LocateServer();
            if (_serverExe == null)
            {
                SetLamp("#B3261E");
                StatusText.Text = "未找到服务器程序 XiazhangPro.Server.exe（本机可能只装了员工版）";
                FooterText.Text = "服务器管理界面要装在管理员电脑上：重新运行安装程序，勾选「服务器」组件；绿色版请把本程序放在「服务器-管理员笔记本」文件夹里或其上一层。";
                StartBtn.IsEnabled = StopBtn.IsEnabled = RestartBtn.IsEnabled = false;
                return;
            }

            var procs = FindServerProcesses();
            var status = await TryGetJsonAsync($"http://127.0.0.1:{_port}/api/local/status");
            var health = status ?? await TryGetJsonAsync($"http://127.0.0.1:{_port}/api/health");
            _running = procs.Count > 0 || health != null;

            StartBtn.IsEnabled = !_running;
            StopBtn.IsEnabled = _running;
            RestartBtn.IsEnabled = _running;

            if (_running)
            {
                SetLamp("#2ECC71");
                StatusText.Text = $"服务器运行中 · 端口 {_port} · 员工可连接";
            }
            else
            {
                SetLamp("#9AA79E");
                StatusText.Text = "服务器已停止 · 点「启动服务器」开启";
            }

            ListenText.Text = _running ? $"0.0.0.0:{_port}（局域网可连）" : $"未监听（配置端口 {_port}）";
            ProcessText.Text = procs.Count > 0
                ? string.Join("、", procs.Select(p => $"{ServerExeName}（PID {p.Id}）"))
                : _running ? "接口可达（进程路径未能读取）" : "无";

            if (status != null)
            {
                VersionText.Text = "v" + GetStr(status, "version");
                StartTimeText.Text = $"{GetStr(status, "startTime")}（已运行 {FormatUptime(GetLong(status, "uptimeSeconds"))}）";
                CountsText.Text = $"{GetLong(status, "books")} 个账套 / {GetLong(status, "users")} 个账号";
                var sessions = GetLong(status, "sessionCount");
                var names = new List<string>();
                if (status.Value.TryGetProperty("onlineUsers", out var online) && online.ValueKind == JsonValueKind.Array)
                    foreach (var u in online.EnumerateArray())
                    {
                        var un = GetStr(u, "username"); var nm = GetStr(u, "name");
                        names.Add(string.IsNullOrEmpty(nm) || nm == un ? un : $"{un}（{nm}）");
                    }
                OnlineText.Text = sessions == 0 ? "暂无登录会话" : $"{sessions} 个会话：" + string.Join("、", names);
                DbPathText.Text = GetStr(status, "dbPath");
                DbSizeText.Text = $"{FormatSize(GetLong(status, "dbSize"))}（数据目录共 {FormatSize(GetLong(status, "dataDirSize"))}）";
                DataDirText.Text = GetStr(status, "dataDir");
                var lb = GetStr(status, "lastBackup");
                LastBackupText.Text = string.IsNullOrEmpty(lb) ? "尚无备份" : $"{lb}（{GetStr(status, "lastBackupTime")}）";
            }
            else
            {
                VersionText.Text = health != null ? "v" + GetStr(health, "version") + "（旧版服务器，无详细状态）" : "—";
                StartTimeText.Text = procs.Count > 0 ? SafeStartTime(procs[0]) : "—";
                OnlineText.Text = _running ? "未知（服务器版本较旧，升级后可看）" : "—";
                CountsText.Text = "—";
                RefreshLocalDataInfo();
            }

            RefreshAutostartState();
            RefreshFirewallState();
            RefreshLog();
        }
        catch (Exception ex)
        {
            FooterText.Text = "状态刷新出错：" + ex.Message;
        }
        finally { _busy = false; }
    }

    private void RefreshLocalDataInfo()
    {
        DbPathText.Text = DbPath;
        DataDirText.Text = DataDir;
        long SizeOf(string f) { try { var fi = new FileInfo(f); return fi.Exists ? fi.Length : 0; } catch { return 0; } }
        var dbSize = SizeOf(DbPath) + SizeOf(DbPath + "-wal") + SizeOf(DbPath + "-shm");
        long total = 0; string lastBackup = ""; var lastTime = DateTime.MinValue;
        try
        {
            if (Directory.Exists(DataDir))
                foreach (var f in Directory.GetFiles(DataDir))
                {
                    total += SizeOf(f);
                    var n = Path.GetFileName(f);
                    if (n.StartsWith("backup-") && n.EndsWith(".db"))
                    {
                        var t = File.GetLastWriteTime(f);
                        if (t > lastTime) { lastTime = t; lastBackup = n; }
                    }
                }
        }
        catch { }
        DbSizeText.Text = dbSize == 0 ? "尚无数据文件（服务器还没运行过）" : $"{FormatSize(dbSize)}（数据目录共 {FormatSize(total)}）";
        LastBackupText.Text = lastBackup == "" ? "尚无备份" : $"{lastBackup}（{lastTime:yyyy-MM-dd HH:mm:ss}）";
    }

    private List<Process> FindServerProcesses()
    {
        var list = new List<Process>();
        try
        {
            foreach (var p in Process.GetProcessesByName("XiazhangPro.Server"))
            {
                try
                {
                    var path = p.MainModule?.FileName;
                    // 路径能读到且不是本目录的服务器（比如另一份拷贝）则不算本机这份
                    if (path != null && _serverExe != null
                        && !string.Equals(Path.GetFullPath(path), Path.GetFullPath(_serverExe), StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                catch { /* 权限不足读不到路径，按同名进程算 */ }
                list.Add(p);
            }
        }
        catch { }
        return list;
    }

    private static string SafeStartTime(Process p)
    {
        try { return p.StartTime.ToString("yyyy-MM-dd HH:mm:ss"); } catch { return "—"; }
    }

    private void SetLamp(string hex) =>
        StatusLamp.Fill = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));

    private async Task<JsonElement?> TryGetJsonAsync(string url)
    {
        try
        {
            using var resp = await Http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            var text = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            if (doc.RootElement.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False) return null;
            return doc.RootElement.Clone();
        }
        catch { return null; }
    }

    private async Task<JsonElement?> TryPostJsonAsync(string url)
    {
        try
        {
            using var resp = await Http.PostAsync(url, null);
            var text = await resp.Content.ReadAsStringAsync();
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch { return null; }
    }

    private static string GetStr(JsonElement? e, string name) =>
        e != null && e.Value.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static long GetLong(JsonElement? e, string name) =>
        e != null && e.Value.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? n : 0;

    private static string FormatSize(long bytes)
    {
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / 1024.0 / 1024:F1} MB";
        return $"{bytes / 1024.0 / 1024 / 1024:F2} GB";
    }

    private static string FormatUptime(long seconds)
    {
        var t = TimeSpan.FromSeconds(seconds);
        if (t.TotalDays >= 1) return $"{(int)t.TotalDays} 天 {t.Hours} 小时";
        if (t.TotalHours >= 1) return $"{(int)t.TotalHours} 小时 {t.Minutes} 分";
        if (t.TotalMinutes >= 1) return $"{(int)t.TotalMinutes} 分 {t.Seconds} 秒";
        return $"{t.Seconds} 秒";
    }

    // ---------- 启动 / 停止 / 重启 ----------
    private async void OnStart(object sender, RoutedEventArgs e) => await StartServerAsync(null);

    private async Task<bool> StartServerAsync(string? args)
    {
        LocateServer();
        if (_serverExe == null || _serverDir == null)
        {
            MessageBox.Show("未找到服务器程序 XiazhangPro.Server.exe，请确认本机安装了「服务器」组件。", "夏种财务服务器管理",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        if (FindServerProcesses().Count > 0 || await TryGetJsonAsync($"http://127.0.0.1:{_port}/api/health") != null)
        {
            MessageBox.Show("服务器已经在运行了，不用重复启动。", "夏种财务服务器管理",
                MessageBoxButton.OK, MessageBoxImage.Information);
            await RefreshAllAsync();
            return true;
        }
        SetLamp("#E67E22");
        StatusText.Text = "服务器启动中…";
        Process? proc = null;
        try
        {
            proc = Process.Start(new ProcessStartInfo
            {
                FileName = _serverExe,
                Arguments = args ?? "",
                WorkingDirectory = _serverDir,
                UseShellExecute = false,
                CreateNoWindow = true, // 不弹黑窗口；日志看本界面右侧（server.log）
            });
        }
        catch (Exception ex)
        {
            MessageBox.Show("启动服务器失败：" + ex.Message, "夏种财务服务器管理",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            await RefreshAllAsync();
            return false;
        }
        for (var i = 0; i < 40; i++)
        {
            await Task.Delay(500);
            if (await TryGetJsonAsync($"http://127.0.0.1:{_port}/api/health") != null)
            {
                FooterText.Text = $"[{DateTime.Now:HH:mm:ss}] 服务器已启动，员工客户端地址见左侧列表（端口 {_port}）。关闭本窗口不会停止服务器。";
                await RefreshAllAsync();
                return true;
            }
            if (proc != null && proc.HasExited) break;
        }
        MessageBox.Show($"服务器启动后没有响应（端口 {_port}）。\n常见原因：端口被占用（旧服务器没关干净）、数据目录不可写。\n请看右侧日志，或把端口改一个再试。",
            "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        await RefreshAllAsync();
        return false;
    }

    private async void OnStop(object sender, RoutedEventArgs e) => await StopServerAsync(confirm: true);

    private async Task<bool> StopServerAsync(bool confirm)
    {
        if (confirm && MessageBox.Show("确定停止服务器吗？\n员工客户端将断开连接（已保存的数据不丢，离线可继续记账，联网后同步）。",
                "停止服务器", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return false;

        StatusText.Text = "服务器停止中…";
        // 先走优雅停机接口（新版服务器），不行再结束进程
        await TryPostJsonAsync($"http://127.0.0.1:{_port}/api/local/shutdown");
        for (var i = 0; i < 16; i++)
        {
            await Task.Delay(500);
            if (FindServerProcesses().Count == 0 && await TryGetJsonAsync($"http://127.0.0.1:{_port}/api/health") == null)
            {
                FooterText.Text = $"[{DateTime.Now:HH:mm:ss}] 服务器已停止。";
                await RefreshAllAsync();
                return true;
            }
        }
        var procs = FindServerProcesses();
        if (procs.Count > 0)
        {
            if (MessageBox.Show("服务器没有正常退出（可能是旧版服务器）。\n是否强制结束服务器进程？已保存数据不丢，正在录入未保存的可能丢失。",
                    "强制停止", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            {
                await RefreshAllAsync();
                return false;
            }
            foreach (var p in procs)
            {
                try { p.Kill(entireProcessTree: true); } catch { }
            }
            await Task.Delay(1000);
        }
        FooterText.Text = $"[{DateTime.Now:HH:mm:ss}] 服务器已停止。";
        await RefreshAllAsync();
        return FindServerProcesses().Count == 0;
    }

    private async void OnRestart(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确定重启服务器吗？员工客户端会短暂断开，重启后自动重连同步。",
                "重启服务器", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        if (await StopServerAsync(confirm: false))
            await StartServerAsync(null);
    }

    // ---------- 连接地址 ----------
    private void RefreshIps()
    {
        AddressList.Items.Clear();
        var ips = new List<string>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var addr in ni.GetIPProperties().UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var ip = addr.Address.ToString();
                    if (ip.StartsWith("169.254.")) continue; // 无效自动地址
                    ips.Add(ip);
                    AddressList.Items.Add($"http://{ip}:{_port}    （{ni.Name}）");
                }
            }
        }
        catch { }
        if (ips.Count == 0)
            AddressList.Items.Add($"未检测到局域网 IP，请检查网线/WiFi（本机测试可用 http://127.0.0.1:{_port}）");
        else
            AddressList.SelectedIndex = 0;
    }

    private void OnRefreshIps(object sender, RoutedEventArgs e)
    {
        RefreshIps();
        FooterText.Text = $"[{DateTime.Now:HH:mm:ss}] 本机 IP 已刷新。";
    }

    private void OnCopyAddress(object sender, RoutedEventArgs e)
    {
        var item = AddressList.SelectedItem?.ToString() ?? AddressList.Items.OfType<object>().FirstOrDefault()?.ToString() ?? "";
        var addr = item.Split(' ')[0].Trim();
        if (!addr.StartsWith("http://"))
        {
            MessageBox.Show("没有可复制的地址，请先连接局域网后点「刷新本机IP」。", "夏种财务服务器管理",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try
        {
            Clipboard.SetText(addr);
            FooterText.Text = $"[{DateTime.Now:HH:mm:ss}] 已复制 {addr}，发给员工填到客户端服务器地址即可。";
        }
        catch (Exception ex)
        {
            MessageBox.Show("复制失败：" + ex.Message, "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnOpenHome(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo($"http://127.0.0.1:{_port}/") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show("打开浏览器失败：" + ex.Message, "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    // ---------- 设置：端口 / 自启 / 防火墙 ----------
    private async void OnSavePort(object sender, RoutedEventArgs e)
    {
        if (_serverDir == null)
        {
            MessageBox.Show("未找到服务器程序，无法保存端口。", "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port is < 1 or > 65535)
        {
            MessageBox.Show("端口要填 1–65535 的数字（建议 1024 以上，如 8866）。", "夏种财务服务器管理",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            PortBox.Text = _port.ToString();
            return;
        }
        if (port == _port)
        {
            MessageBox.Show($"端口已经是 {port}，不用改。", "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try { WritePortIni(port); }
        catch (Exception ex)
        {
            MessageBox.Show("保存端口失败（server.ini 写不进去）：" + ex.Message, "夏种财务服务器管理",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        var oldPort = _port;
        _port = port;
        RefreshIps();
        if (_running)
        {
            if (MessageBox.Show($"端口已保存：{oldPort} → {port}，重启服务器后生效。\n现在就重启吗？（员工客户端地址端口也要同步改）",
                    "保存端口", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK)
            {
                // 停旧端口上的服务器：优雅停机接口在旧端口
                await TryPostJsonAsync($"http://127.0.0.1:{oldPort}/api/local/shutdown");
                for (var i = 0; i < 16 && FindServerProcesses().Count > 0; i++) await Task.Delay(500);
                foreach (var p in FindServerProcesses()) { try { p.Kill(entireProcessTree: true); } catch { } }
                await Task.Delay(800);
                await StartServerAsync(null);
                return;
            }
            FooterText.Text = $"端口已保存为 {port}，下次启动服务器生效（当前仍在 {oldPort} 运行）。";
        }
        else
        {
            FooterText.Text = $"端口已保存为 {port}，启动服务器后生效。";
        }
        await RefreshAllAsync();
    }

    private static (int Exit, string Output) RunCapture(string file, string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = file,
                Arguments = arguments,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            try { psi.StandardOutputEncoding = Encoding.GetEncoding(936); psi.StandardErrorEncoding = Encoding.GetEncoding(936); } catch { }
            using var p = Process.Start(psi)!;
            var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
            p.WaitForExit(15000);
            return (p.ExitCode, output.Trim());
        }
        catch (Exception ex) { return (-1, ex.Message); }
    }

    private bool AutostartExists() => RunCapture("schtasks.exe", $"/Query /TN {AutostartTaskName}").Exit == 0;

    private void RefreshAutostartState()
    {
        var on = AutostartExists();
        AutostartText.Text = on ? "已开启（登录 Windows 自动启动）" : "未开启";
        AutostartBtn.Content = on ? "关闭自启" : "开启自启";
    }

    private void OnToggleAutostart(object sender, RoutedEventArgs e)
    {
        if (_serverExe == null)
        {
            MessageBox.Show("未找到服务器程序，无法设置开机自启。", "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (AutostartExists())
        {
            var (exit, output) = RunCapture("schtasks.exe", $"/Delete /TN {AutostartTaskName} /F");
            MessageBox.Show(exit == 0 ? "开机自启已关闭。" : "关闭自启失败：\n" + output, "夏种财务服务器管理",
                MessageBoxButton.OK, exit == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        else
        {
            var (exit, output) = RunCapture("schtasks.exe",
                $"/Create /TN {AutostartTaskName} /TR \"\\\"{_serverExe}\\\"\" /SC ONLOGON /RL LIMITED /F");
            MessageBox.Show(exit == 0 ? "开机自启已开启：登录 Windows 后服务器自动启动（无黑窗口，状态在本界面看）。"
                                      : "开启自启失败：\n" + output, "夏种财务服务器管理",
                MessageBoxButton.OK, exit == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
        }
        RefreshAutostartState();
    }

    private static bool FirewallRuleExists()
    {
        var (_, output) = RunCapture("netsh.exe", $"advfirewall firewall show rule name=\"{FirewallRuleName}\"");
        return output.Contains(FirewallRuleName) && !output.Contains("没有与指定标准相匹配的规则")
               && !output.Contains("No rules match");
    }

    private void RefreshFirewallState()
    {
        var ok = FirewallRuleExists();
        FirewallText.Text = ok ? "已放行（员工可连）" : "未放行（员工可能连不上）";
        FirewallBtn.IsEnabled = !ok;
        FirewallBtn.Content = ok ? "已放行" : "一键放行";
    }

    internal static bool IsAdmin()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    // 管理员身份下直接加规则（App --add-firewall 与本界面已是管理员时共用）
    internal static (bool Ok, string Msg) AddFirewallRuleDirect()
    {
        var exe = LocateServerExe();
        if (exe == null) return (false, "未找到服务器程序 XiazhangPro.Server.exe。");
        // 先删旧规则再加，保证程序路径是最新的（换目录覆盖安装后旧规则指向旧路径）
        RunCapture("netsh.exe", $"advfirewall firewall delete rule name=\"{FirewallRuleName}\"");
        var (exit, output) = RunCapture("netsh.exe",
            $"advfirewall firewall add rule name=\"{FirewallRuleName}\" dir=in action=allow program=\"{exe}\" enable=yes profile=any");
        return exit == 0 || FirewallRuleExists() ? (true, output) : (false, output);
    }

    private void OnAddFirewall(object sender, RoutedEventArgs e)
    {
        if (IsAdmin())
        {
            var (ok, msg) = AddFirewallRuleDirect();
            MessageBox.Show(ok ? "防火墙放行规则已添加，员工电脑现在可以连接本机服务器了。" : "添加防火墙规则失败：\n" + msg,
                "夏种财务服务器管理", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
            RefreshFirewallState();
            return;
        }
        if (MessageBox.Show("添加防火墙放行规则需要管理员权限，Windows 会弹出授权窗口，请点「是」。继续吗？",
                "一键放行", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
            return;
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Environment.ProcessPath!,
                Arguments = "--add-firewall",
                UseShellExecute = true,
                Verb = "runas",
            };
            using var p = Process.Start(psi);
            p?.WaitForExit(60000);
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            MessageBox.Show("你取消了管理员授权，防火墙规则没有添加。\n员工连不上时可再点「一键放行」，或在首次启动服务器的防火墙弹窗点「允许访问」。",
                "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show("请求管理员权限失败：" + ex.Message, "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        RefreshFirewallState();
    }

    // ---------- 数据与维护 ----------
    private async void OnBackup(object sender, RoutedEventArgs e)
    {
        if (_serverDir == null)
        {
            MessageBox.Show("未找到服务器程序，无法备份。", "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_running)
        {
            var result = await TryPostJsonAsync($"http://127.0.0.1:{_port}/api/local/backup");
            if (result != null && result.Value.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
            {
                MessageBox.Show($"备份完成：{GetStr(result, "file")}（{FormatSize(GetLong(result, "size"))}）\n位置：{GetStr(result, "path")}\n建议再拷一份到 U 盘或网盘。",
                    "立即备份数据", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            else
            {
                MessageBox.Show("备份失败：" + (result == null ? "服务器接口无响应（可能是旧版服务器，请升级后重试，或先停止服务器再备份）" : GetStr(result, "err")),
                    "立即备份数据", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        else
        {
            if (!File.Exists(DbPath))
            {
                MessageBox.Show("还没有数据文件（服务器尚未运行过），无数据可备份。先启动一次服务器生成数据。",
                    "立即备份数据", MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            try
            {
                var name = $"backup-{DateTime.Now:yyyyMMdd-HHmmss}.db";
                var dest = Path.Combine(DataDir, name);
                File.Copy(DbPath, dest);
                MessageBox.Show($"备份完成：{name}（{FormatSize(new FileInfo(dest).Length)}）\n位置：{dest}\n建议再拷一份到 U 盘或网盘。",
                    "立即备份数据", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception ex)
            {
                MessageBox.Show("备份失败：" + ex.Message, "立即备份数据", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        await RefreshAllAsync();
    }

    private void OnOpenDataDir(object sender, RoutedEventArgs e)
    {
        if (_serverDir == null)
        {
            MessageBox.Show("未找到服务器程序。", "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            Directory.CreateDirectory(DataDir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{DataDir}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("打开数据文件夹失败：" + ex.Message, "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void OnResetAdmin(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确定重置管理员密码吗？\nhecunzhen 与 admin 两个管理员都会恢复初始密码（admin / admin123；hecunzhen 与 HTML 版管理员相同），所有已登录会话失效。",
                "重置管理员密码", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        if (MessageBox.Show("再次确认：重置后请立即用初始密码登录客户端并改密码。继续重置？",
                "重置管理员密码", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;

        if (_running)
        {
            var result = await TryPostJsonAsync($"http://127.0.0.1:{_port}/api/local/reset-admin");
            if (result != null && result.Value.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True)
                MessageBox.Show("管理员密码已重置为初始密码，请立即登录客户端修改密码。", "重置管理员密码",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            else
                MessageBox.Show("重置失败：" + (result == null
                        ? "服务器接口无响应（可能是旧版服务器）。请停止服务器后，再点本按钮（会以重置方式启动服务器），或双击安装目录「重置管理员密码.bat」。"
                        : GetStr(result, "err")),
                    "重置管理员密码", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            // 服务器未运行：以 --reset-admin 启动，启动时重置一次且服务器保持运行
            if (await StartServerAsync("--reset-admin"))
                MessageBox.Show("服务器已启动并完成管理员密码重置（初始密码见上），请立即登录客户端修改密码。",
                    "重置管理员密码", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        await RefreshAllAsync();
    }

    // ---------- 日志 ----------
    private void RefreshLog()
    {
        try
        {
            if (_serverDir == null || !File.Exists(LogPath))
            {
                if (_lastLogLength != 0)
                {
                    LogBox.Text = "暂无日志（服务器运行后，登录/备份/停机等记录会写到 xiazhang-pro-data\\server.log）。";
                    _lastLogLength = 0;
                }
                return;
            }
            var len = new FileInfo(LogPath).Length;
            if (len == _lastLogLength) return;
            _lastLogLength = len;
            string[] lines;
            using (var fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(fs, Encoding.UTF8))
                lines = reader.ReadToEnd().Split('\n');
            LogBox.Text = string.Join("\n", lines.TakeLast(300)).TrimEnd();
            if (AutoScrollCheck.IsChecked == true) LogBox.ScrollToEnd();
        }
        catch { /* 日志读失败不打扰主界面 */ }
    }

    private void OnRefreshLog(object sender, RoutedEventArgs e)
    {
        _lastLogLength = -1;
        RefreshLog();
    }

    private void OnOpenLogFile(object sender, RoutedEventArgs e)
    {
        if (_serverDir == null || !File.Exists(LogPath))
        {
            MessageBox.Show("日志文件还不存在（服务器运行后生成 xiazhang-pro-data\\server.log）。",
                "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        try { Process.Start(new ProcessStartInfo(LogPath) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show("打开日志文件失败：" + ex.Message, "夏种财务服务器管理", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void OnRefreshAll(object sender, RoutedEventArgs e)
    {
        _port = ReadPortIni();
        PortBox.Text = _port.ToString();
        RefreshIps();
        await RefreshAllAsync();
        FooterText.Text = $"[{DateTime.Now:HH:mm:ss}] 状态已刷新。关闭本窗口不会停止服务器。";
    }
}
