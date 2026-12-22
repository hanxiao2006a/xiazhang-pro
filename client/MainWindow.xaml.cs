using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Data.Sqlite;

namespace XiazhangPro.Client;

// 员工客户端：本地 SQLite 缓存 + 离线记账 + 联网增量同步
public partial class MainWindow : Window
{
    string _dbPath = System.IO.Path.Combine(AppContext.BaseDirectory, "xiazhang-pro-local.db"); // 程序目录不可写时 InitLocal 自动切 %AppData%\XiazhangPro
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) }; // 导入账套/聊天文件传送需要更长超时
    string _server = "http://127.0.0.1:8866", _token = "", _user = "", _userId = "";
    long _watermark;
    List<string> _voucherIds = new(); // 与凭证表格行顺序对应的凭证 id（审核选中用）
    // v0.3.4 界面复刻新增状态（仅界面层）
    string _curMonth = DateTime.Now.ToString("yyyy-MM"), _selBookId = "", _editBookId = "", _bookKey = "", _curPage = "home";
    int _bookPage = 1;
    bool _loadingCombo;
    bool _ready; // InitializeComponent+启动初始化完成标志：XAML 属性设置期触发的事件（IsChecked/SelectionChanged 等）在此之前一律忽略，防引用未就绪控件/本地库未建表崩溃（Han 2026-12-22 v0.3.7 真机报错）
    bool _backupPromptShown, _loadingBackupUi, _backingUp; // 缓存数据备份弹窗/设置页状态
    readonly List<(string, CheckBox)> _assignChecks = new();
    // v0.3.4 功能补全状态
    readonly HashSet<string> _perms = new();
    bool _isAdmin;
    List<string> _userIds = new();
    readonly List<(TextBox code, TextBox dr, TextBox cr, TextBox aux)> _extraLines = new();
    List<string> _assetIds = new(), _auxIds = new();
    DispatcherTimer? _chatTimer;
    string _chatSince = "";
    List<string> _chatFileIds = new();
    bool Can(string module, string action) => _isAdmin || _perms.Contains(module + ":" + action);
    // 自定义快捷键：按钮标识 -> (组合, 按钮名称, 板块)，存本地 meta 表 custom_shortcuts
    readonly Dictionary<string, (string combo, string name, string page)> _customKeys = new();
    ButtonBase? _lastRightBtn; DateTime _lastRightTime; bool _shortcutDialogOpen;

    public MainWindow()
    {
        InitializeComponent();
        // 防御式初始化（Han 2026-12-22 双击不启动）：单项失败写日志继续，绝不拖垮整个启动静默消失
        SafeStep("本地库初始化", InitLocal);
        SafeStep("月份初始化", InitMonths);
        SafeStep("主题恢复", ApplySavedTheme);
        SafeStep("自定义快捷键加载", LoadCustomShortcuts);
        _ready = true;
        PreviewKeyDown += OnShortcutKey;
        PreviewMouseRightButtonDown += OnButtonRightDoubleClick;
    }
    static void SafeStep(string stage, Action step)
    {
        try { step(); }
        catch (Exception ex) { App.LogError("启动-" + stage, ex); }
    }
    string Pw() => PassTextBox.Visibility == Visibility.Visible ? PassTextBox.Text : PassBox.Password;
    void InitMonths()
    {
        _loadingCombo = true;
        for (int i = -24; i <= 12; i++) MonthCombo.Items.Add(DateTime.Now.AddMonths(i).ToString("yyyy-MM"));
        MonthCombo.SelectedItem = _curMonth;
        _loadingCombo = false;
        BookYMBox.Text = _curMonth;
    }
    SqliteConnection OpenLocal()
    {
        var c = new SqliteConnection($"Data Source={_dbPath}"); c.Open();
        using var p = c.CreateCommand(); p.CommandText = "PRAGMA journal_mode=WAL;"; p.ExecuteNonQuery();
        return c;
    }
    void ExecLocal(string sql, params (string, object?)[] ps)
    {
        using var c = OpenLocal(); using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        cmd.ExecuteNonQuery();
    }
    List<Dictionary<string, object?>> QueryLocal(string sql, params (string, object?)[] ps)
    {
        using var c = OpenLocal(); using var cmd = c.CreateCommand(); cmd.CommandText = sql;
        foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        using var r = cmd.ExecuteReader(); var rows = new List<Dictionary<string, object?>>();
        while (r.Read()) { var d = new Dictionary<string, object?>(); for (int i = 0; i < r.FieldCount; i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i); rows.Add(d); }
        return rows;
    }
    void InitLocal()
    {
        try { InitLocalCore(); }
        catch (Exception ex)
        {
            // 程序目录不可写/本地库损坏锁定（如装在 Program Files、覆盖安装残留 WAL）：
            // 切到 %AppData%\XiazhangPro 重建本地缓存库再试，仍失败才抛出由 SafeStep 记录
            App.LogError("本地库初始化失败，切换 AppData 路径", ex);
            string dir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XiazhangPro");
            System.IO.Directory.CreateDirectory(dir);
            _dbPath = System.IO.Path.Combine(dir, "xiazhang-pro-local.db");
            InitLocalCore();
        }
    }
    void InitLocalCore()
    {
        ExecLocal("""
        CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY, v TEXT);
        CREATE TABLE IF NOT EXISTS cache_users(id TEXT PRIMARY KEY, username TEXT, name TEXT, pass_hash TEXT, role_id TEXT, enabled INTEGER, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_books(id TEXT PRIMARY KEY, company TEXT, tax_no TEXT, start_ym TEXT, standard TEXT, enabled INTEGER, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_subjects(id TEXT PRIMARY KEY, book_id TEXT, code TEXT, name TEXT, direction TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_vouchers(id TEXT PRIMARY KEY, book_id TEXT, ym TEXT, vno TEXT, vdate TEXT, summary TEXT, status TEXT, maker TEXT, checker TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_lines(id TEXT PRIMARY KEY, voucher_id TEXT, subject_code TEXT, subject_name TEXT, debit REAL, credit REAL, summary TEXT);
        CREATE TABLE IF NOT EXISTS outbox(id INTEGER PRIMARY KEY AUTOINCREMENT, payload TEXT, created TEXT);
        CREATE TABLE IF NOT EXISTS cache_arap(id TEXT PRIMARY KEY, book_id TEXT, partner_id TEXT, partner_name TEXT, kind TEXT, doc_date TEXT, due_date TEXT, amount REAL, settled REAL, summary TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_settle(id TEXT PRIMARY KEY, book_id TEXT, doc_id TEXT, sdate TEXT, amount REAL, method TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_invoices(id TEXT PRIMARY KEY, book_id TEXT, kind TEXT, inv_no TEXT, inv_date TEXT, partner_name TEXT, amount REAL, tax REAL, voucher_id TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_products(id TEXT PRIMARY KEY, book_id TEXT, code TEXT, name TEXT, unit TEXT, cost REAL, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_stock(id TEXT PRIMARY KEY, book_id TEXT, product_id TEXT, product_name TEXT, kind TEXT, qty REAL, price REAL, mdate TEXT, summary TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_payroll(id TEXT PRIMARY KEY, book_id TEXT, ym TEXT, user_id TEXT, user_name TEXT, base REAL, bonus REAL, deduct REAL, tax REAL, social REAL, net REAL, status TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_periods(id TEXT PRIMARY KEY, book_id TEXT, ym TEXT, locked INTEGER, transfer_voucher_id TEXT, closed_by TEXT, closed_at TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_user_perms(user_id TEXT, module TEXT, action TEXT);
        CREATE TABLE IF NOT EXISTS cache_assets(id TEXT PRIMARY KEY, book_id TEXT, code TEXT, name TEXT, category TEXT, original REAL, residual_rate REAL, years REAL, method TEXT, start_ym TEXT, dept TEXT, status TEXT, accum_dep REAL, disposed_ym TEXT, disposal_income REAL, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_asset_depr(id TEXT PRIMARY KEY, book_id TEXT, asset_id TEXT, ym TEXT, amount REAL, voucher_id TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_bank_stmt(id TEXT PRIMARY KEY, book_id TEXT, subject_code TEXT, entry_date TEXT, summary TEXT, income REAL, expense REAL, balance REAL, matched INTEGER, matched_line_id TEXT, source TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_aux_items(id TEXT PRIMARY KEY, book_id TEXT, category TEXT, code TEXT, name TEXT, version INTEGER, deleted INTEGER);
        """);
        if (QueryLocal("SELECT name FROM pragma_table_info('cache_subjects') WHERE name='opening'").Count == 0)
            ExecLocal("ALTER TABLE cache_subjects ADD COLUMN opening REAL DEFAULT 0");
        if (QueryLocal("SELECT name FROM pragma_table_info('cache_subjects') WHERE name='aux_category'").Count == 0)
            ExecLocal("ALTER TABLE cache_subjects ADD COLUMN aux_category TEXT DEFAULT ''");
        foreach (var col in new[] { "aux_category", "aux_item_id", "aux_item_name" })
            if (QueryLocal($"SELECT name FROM pragma_table_info('cache_lines') WHERE name='{col}'").Count == 0)
                ExecLocal($"ALTER TABLE cache_lines ADD COLUMN {col} TEXT DEFAULT ''");
        var m = QueryLocal("SELECT v FROM meta WHERE k='watermark'");
        _watermark = m.Count > 0 && m[0]["v"] is string wm && long.TryParse(wm, out var wv) ? wv : 0;
        var s = QueryLocal("SELECT v FROM meta WHERE k='server'");
        if (s.Count > 0 && s[0]["v"] is string sv && sv != "") ServerBox.Text = sv;
    }
    string Hash(string pw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("xzpro$" + pw))).ToLowerInvariant();
    string CurBook()
    {
        if (_selBookId != "" && QueryLocal("SELECT id FROM cache_books WHERE id=$id AND deleted=0", ("$id", _selBookId)).Count > 0) return _selBookId;
        var b = QueryLocal("SELECT id FROM cache_books WHERE deleted=0 AND enabled=1 LIMIT 1"); return b.Count > 0 ? (string)b[0]["id"]! : "";
    }

    async void OnLogin(object sender, RoutedEventArgs e)
    {
        _server = ServerBox.Text.Trim().TrimEnd('/');
        _user = UserBox.Text.Trim();
        ExecLocal("INSERT INTO meta(k,v) VALUES('server',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", _server));
        try
        {
            var resp = await _http.PostAsJsonAsync(_server + "/api/login", new { username = _user, password = Pw() });
            var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
            if (!doc.GetProperty("ok").GetBoolean()) { LoginMsg.Text = doc.GetProperty("err").GetString(); return; }
            _token = doc.GetProperty("token").GetString()!;
            _userId = doc.GetProperty("user").GetProperty("id").GetString()!;
            _isAdmin = doc.GetProperty("user").GetProperty("role_id").GetString() == "role-admin";
            _perms.Clear();
            if (doc.TryGetProperty("perms", out var pm))
                foreach (var pe in pm.EnumerateArray())
                    _perms.Add(pe.GetProperty("module").GetString() + ":" + pe.GetProperty("action").GetString());
            await SyncAsync();
            EnterMain("在线");
        }
        catch
        {
            // 离线登录：本地缓存账号校验
            var u = QueryLocal("SELECT * FROM cache_users WHERE lower(username)=lower($u) AND deleted=0", ("$u", _user));
            if (u.Count > 0 && (string?)u[0]["pass_hash"] == Hash(Pw()))
            {
                _userId = (string)u[0]["id"]!;
                _isAdmin = (string?)u[0]["role_id"] == "role-admin";
                _perms.Clear();
                foreach (var pr in QueryLocal("SELECT module, action FROM cache_user_perms WHERE user_id=$u", ("$u", _userId)))
                    _perms.Add(pr["module"] + ":" + pr["action"]);
                EnterMain("离线（本地缓存）");
            }
            else LoginMsg.Text = "连不上服务器，且本地无此账号缓存。请先联网登录一次。";
        }
    }
    void EnterMain(string mode)
    {
        LoginPanel.Visibility = Visibility.Collapsed; MainPanel.Visibility = Visibility.Visible;
        var me = QueryLocal("SELECT name, role_id FROM cache_users WHERE lower(username)=lower($u)", ("$u", _user));
        string nm = me.Count > 0 && (string?)me[0]["name"] is { Length: > 0 } n ? n : _user;
        string role = me.Count > 0 && (string?)me[0]["role_id"] == "role-admin" ? "管理员" : "员工";
        WhoText.Text = $"{nm}（{role}）";
        RefreshGrids();
        ShowPage("home");
        StartLan();
        Dispatcher.BeginInvoke(new Action(MaybeShowCacheBackupPrompt), DispatcherPriority.Background);
    }
    void OnLogout(object sender, RoutedEventArgs e)
    { StopLan(); _token = ""; MainPanel.Visibility = Visibility.Collapsed; LoginPanel.Visibility = Visibility.Visible; }

    async void OnSync(object sender, RoutedEventArgs e) => await SyncAsync();
    async Task SyncAsync()
    {
        if (string.IsNullOrEmpty(_token)) { SyncText.Text = "离线模式，联网登录后同步"; return; }
        try
        {
            // 推送 Outbox（服务器真正应用了才删除，避免权限被拒时静默丢数据）
            var ob = QueryLocal("SELECT id, payload FROM outbox ORDER BY id");
            foreach (var row in ob)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/sync/push") { Content = new StringContent((string)row["payload"]!, Encoding.UTF8, "application/json") };
                req.Headers.Add("X-Token", _token);
                var r = await _http.SendAsync(req);
                if (!r.IsSuccessStatusCode) continue;
                try
                {
                    var pd = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
                    if (pd.GetProperty("ok").GetBoolean() && pd.GetProperty("applied").GetInt32() >= 1)
                        ExecLocal("DELETE FROM outbox WHERE id=$id", ("$id", row["id"]));
                    else SyncText.Text = "有变更未被服务器接受（可能权限不足），已保留待重试";
                }
                catch { }
            }
            // 拉取增量（若服务器序号小于本地水位，说明换了服务器/库已重置，从头拉一遍）
            JsonElement doc = default;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var req2 = new HttpRequestMessage(HttpMethod.Get, $"{_server}/api/sync/pull?since={_watermark}");
                req2.Headers.Add("X-Token", _token);
                doc = JsonDocument.Parse(await (await _http.SendAsync(req2)).Content.ReadAsStringAsync()).RootElement;
                if (!doc.GetProperty("ok").GetBoolean()) { SyncText.Text = "同步失败：" + doc.GetProperty("err").GetString(); return; }
                if (doc.GetProperty("version").GetInt64() >= _watermark) break;
                _watermark = 0;
            }
            ApplyPull(doc.GetProperty("data"));
            _watermark = doc.GetProperty("version").GetInt64();
            ExecLocal("INSERT INTO meta(k,v) VALUES('watermark',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", _watermark.ToString()));
            SyncText.Text = $"已同步 {DateTime.Now:HH:mm:ss}（版本 {_watermark}）";
            RefreshGrids();
            AutoCacheBackup();
        }
        catch (Exception ex) { SyncText.Text = "同步失败（将离线工作）：" + ex.Message; }
    }
    void ApplyPull(JsonElement data)
    {
        void Upsert(string table, string cache)
        {
            if (!data.TryGetProperty(table, out var arr)) return;
            foreach (var row in arr.EnumerateArray())
            {
                var cols = row.EnumerateObject().Select(p => p.Name).Where(n => n != "updated_at" && n != "updated_by").ToList();
                var sql = $"INSERT INTO {cache}({string.Join(",", cols)}) VALUES({string.Join(",", cols.Select(c => "$" + c))}) ON CONFLICT(id) DO UPDATE SET {string.Join(",", cols.Where(c => c != "id").Select(c => $"{c}=$" + c))}";
                var ps = cols.Select(c => ("$" + c, (object?)(row.GetProperty(c).ValueKind == JsonValueKind.Null ? null : row.GetProperty(c).ValueKind == JsonValueKind.Number ? (row.GetProperty(c).TryGetInt64(out var iv) ? (object?)iv : row.GetProperty(c).GetDouble()) : row.GetProperty(c).GetString()))).ToArray(); // 小数金额不能用 GetInt64，会抛错中断同步
                try { ExecLocal(sql, ps); } catch { }
            }
        }
        Upsert("users", "cache_users"); Upsert("books", "cache_books"); Upsert("subjects", "cache_subjects"); Upsert("vouchers", "cache_vouchers"); Upsert("ar_ap_docs", "cache_arap"); Upsert("settlements", "cache_settle"); Upsert("invoices", "cache_invoices"); Upsert("products", "cache_products"); Upsert("stock_moves", "cache_stock"); Upsert("payroll", "cache_payroll"); Upsert("periods", "cache_periods"); Upsert("fixed_assets", "cache_assets"); Upsert("asset_depr", "cache_asset_depr"); Upsert("bank_statements", "cache_bank_stmt"); Upsert("aux_items", "cache_aux_items");
        if (data.TryGetProperty("user_perms", out var ups))
        {
            ExecLocal("DELETE FROM cache_user_perms");
            foreach (var up in ups.EnumerateArray())
                ExecLocal("INSERT INTO cache_user_perms(user_id,module,action) VALUES($u,$m,$a)",
                    ("$u", up.GetProperty("user_id").GetString()), ("$m", up.GetProperty("module").GetString()), ("$a", up.GetProperty("action").GetString()));
        }
        if (data.TryGetProperty("voucher_lines", out var lines))
        {
            ExecLocal("DELETE FROM cache_lines");
            foreach (var ln in lines.EnumerateArray())
                ExecLocal("INSERT INTO cache_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,aux_category,aux_item_id,aux_item_name) VALUES($id,$v,$c,$n,$d,$cr,$s,$ac,$ai,$an)",
                    ("$id", ln.GetProperty("id").GetString()), ("$v", ln.GetProperty("voucher_id").GetString()),
                    ("$c", ln.GetProperty("subject_code").GetString()), ("$n", ln.GetProperty("subject_name").GetString()),
                    ("$d", ln.GetProperty("debit").GetDouble()), ("$cr", ln.GetProperty("credit").GetDouble()), ("$s", ln.GetProperty("summary").GetString()),
                    ("$ac", ln.TryGetProperty("aux_category", out var ac) && ac.ValueKind == JsonValueKind.String ? ac.GetString() : ""),
                    ("$ai", ln.TryGetProperty("aux_item_id", out var ai) && ai.ValueKind == JsonValueKind.String ? ai.GetString() : ""),
                    ("$an", ln.TryGetProperty("aux_item_name", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() : ""));
        }
    }
    void QueueChange(string table, Dictionary<string, string> fields, bool deleted = false, object? lines = null)
    {
        var payload = JsonSerializer.Serialize(new { changes = new[] { new { table, fields, deleted, lines } } });
        ExecLocal("INSERT INTO outbox(payload,created) VALUES($p,$t)", ("$p", payload), ("$t", DateTime.UtcNow.ToString("o")));
        _ = SyncAsync();
    }
    void QueueMany(List<object> changes)
    {
        if (changes.Count == 0) return;
        // 分批入队，避免单个 payload 过大（999 账套等）
        for (int i = 0; i < changes.Count; i += 200)
        {
            var payload = JsonSerializer.Serialize(new { changes = changes.Skip(i).Take(200).ToArray() });
            ExecLocal("INSERT INTO outbox(payload,created) VALUES($p,$t)", ("$p", payload), ("$t", DateTime.UtcNow.ToString("o")));
        }
        _ = SyncAsync();
    }
    static object Chg(string table, Dictionary<string, string> fields, bool deleted = false, object? lines = null)
        => new { table, fields, deleted, lines };
    bool PeriodLockedLocal(string book, string ym) =>
        QueryLocal("SELECT id FROM cache_periods WHERE book_id=$b AND ym=$y AND locked=1 AND deleted=0", ("$b", book), ("$y", ym)).Count > 0;
    void RefreshGrids()
    {
        // 顶栏账套下拉 + hdrSub（照 HTML renderHdr）
        var books = QueryLocal("SELECT id, company, tax_no, start_ym, standard, enabled FROM cache_books WHERE deleted=0 ORDER BY company");
        _loadingCombo = true;
        BookCombo.Items.Clear();
        foreach (var b in books) BookCombo.Items.Add(new ComboBoxItem { Content = (string?)b["company"] ?? "", Tag = (string)b["id"]! });
        string cur = CurBook();
        foreach (ComboBoxItem it in BookCombo.Items) if ((string)it.Tag == cur) BookCombo.SelectedItem = it;
        if (BookCombo.SelectedItem == null && BookCombo.Items.Count > 0) BookCombo.SelectedIndex = 0;
        _loadingCombo = false;
        var curRow = books.FirstOrDefault(b => (string)b["id"]! == cur);
        int vcount = (int)(long)(QueryLocal("SELECT COUNT(*) AS c FROM cache_vouchers WHERE deleted=0 AND book_id=$b", ("$b", cur))[0]["c"] ?? 0L);
        HdrSub.Text = curRow != null ? $"{curRow["standard"]} · 凭证 {vcount} 张" : "999+账套 / 员工权限";
        QSmall0.Text = $"本月 {QueryLocal("SELECT COUNT(*) AS c FROM cache_vouchers WHERE deleted=0 AND book_id=$b AND ym=$m", ("$b", cur), ("$m", _curMonth))[0]["c"]} 张";
        RefreshHome(cur, curRow);
        RefreshBooks(books, cur);
        RefreshAssign();
        SubjectsGrid.ItemsSource = QueryLocal("SELECT code, name, direction, COALESCE(opening,0) AS opening, COALESCE(aux_category,'') AS aux_category FROM cache_subjects WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", cur))
            .Select(d => new { 编码 = d["code"], 名称 = d["name"], 类别 = SubjCat((string?)d["code"] ?? ""), 方向 = d["direction"], 期初余额 = Money(d["opening"]), 辅助核算 = (string?)d["aux_category"] is { Length: > 0 } ac ? ac : "无" }).ToList();
        SubjectTitle.Text = $"科目表（{(string?)curRow?["standard"] ?? "小企业会计准则"}）";
        var vrows = QueryLocal("SELECT v.id, v.vno, v.vdate, v.summary, v.status, v.maker, (SELECT COUNT(*) FROM cache_lines l WHERE l.voucher_id=v.id) AS nlines, (SELECT COALESCE(SUM(debit),0) FROM cache_lines l WHERE l.voucher_id=v.id) AS amt FROM cache_vouchers v WHERE v.deleted=0 AND v.book_id=$b ORDER BY v.vdate DESC", ("$b", cur));
        _voucherIds = vrows.Select(d => (string)d["id"]!).ToList();
        VouchersGrid.ItemsSource = vrows.Select(d => new { 日期 = d["vdate"], 字号 = d["vno"], 摘要 = d["summary"], 分录 = d["nlines"] + " 行", 金额 = Money(d["amt"]), 状态 = (string?)d["status"] == "audited" ? "已审核" : "草稿", 制单 = d["maker"] }).ToList();
        ArapGrid.ItemsSource = QueryLocal("SELECT partner_name, kind, amount, settled, due_date FROM cache_arap WHERE deleted=0 AND book_id=$b ORDER BY due_date", ("$b", cur))
            .Select(d => new { 往来单位 = d["partner_name"], 类型 = (string?)d["kind"] == "payable" ? "应付" : "应收", 金额 = Money(d["amount"]), 已核销 = Money(d["settled"]), 到期日 = d["due_date"] }).ToList();
        InvListTitle.Text = $"发票台账（{_curMonth}）";
        InvGrid.ItemsSource = QueryLocal("SELECT kind, inv_date, inv_no, partner_name, amount, tax FROM cache_invoices WHERE deleted=0 AND book_id=$b ORDER BY inv_date DESC", ("$b", cur))
            .Select(d => new { 类型 = (string?)d["kind"] == "in" ? "进项" : "销项", 日期 = d["inv_date"], 号码 = d["inv_no"], 对方 = d["partner_name"], 金额 = Money(d["amount"]), 税额 = Money(d["tax"]) }).ToList();
        StockGrid.ItemsSource = QueryLocal("SELECT product_name, kind, qty, price, mdate FROM cache_stock WHERE deleted=0 AND book_id=$b ORDER BY mdate DESC", ("$b", cur))
            .Select(d => new { 商品 = d["product_name"], 类型 = (string?)d["kind"] == "out" ? "出库" : "入库", 数量 = d["qty"], 单价 = Money(d["price"]), 日期 = d["mdate"] }).ToList();
        PayrollGrid.ItemsSource = QueryLocal("SELECT ym, user_name, base, bonus, net, status FROM cache_payroll WHERE deleted=0 AND book_id=$b ORDER BY ym DESC", ("$b", cur))
            .Select(d => new { 月份 = d["ym"], 员工 = d["user_name"], 基本工资 = Money(d["base"]), 奖金 = Money(d["bonus"]), 实发 = Money(d["net"]), 状态 = (string?)d["status"] == "audited" ? "已审核" : "草稿" }).ToList();
        var users = QueryLocal("SELECT id, username, name, role_id, enabled FROM cache_users WHERE deleted=0 ORDER BY username");
        _userIds = users.Select(d => (string)d["id"]!).ToList();
        UsersTitle.Text = $"新建员工（当前共 {users.Count} 人，可建 10 人以上）";
        UsersGrid.ItemsSource = users.Select(d => new { 账号 = d["username"], 姓名 = d["name"], 角色 = (string?)d["role_id"] == "role-admin" ? "管理员" : "员工", 权限 = (string?)d["role_id"] == "role-admin" ? "全部" : "记账", 状态 = Convert.ToInt64(d["enabled"] ?? 1L) == 1 ? "启用" : "停用" }).ToList();
        RefreshBalance(cur);
        RefreshReports(cur);
        RefreshAssets(cur); RefreshCashier(cur); RefreshAux(cur);
        RefreshCloseStatus(cur);
        ApplyPermGating();
        var lockedNow = PeriodLockedLocal(cur, _curMonth);
        if (lockedNow) HdrSub.Text += " · 本月已结账🔒";
        // 设置页
        var me = QueryLocal("SELECT name, role_id FROM cache_users WHERE lower(username)=lower($u)", ("$u", _user));
        SettingsAccount.Text = $"当前账号：{(me.Count > 0 ? me[0]["name"] : _user)}（{_user}）· {(me.Count > 0 && (string?)me[0]["role_id"] == "role-admin" ? "管理员" : "员工")}";
        SettingsServer.Text = $"服务器地址：{_server}（登录页可改）";
        long pending = (long)(QueryLocal("SELECT COUNT(*) AS c FROM outbox")[0]["c"] ?? 0L);
        SettingsSync.Text = $"本地待同步变更 {pending} 条。{SyncText.Text}";
        ResetAdminBtn.IsEnabled = _isAdmin;
        ResetAdminHint.Text = _isAdmin
            ? "把两个管理员账号（hecunzhen、admin）一键恢复为初始密码。重置后请立即在上方「修改密码」改成新密码。"
            : "把两个管理员账号（hecunzhen、admin）一键恢复为初始密码。仅管理员可用，当前是员工账号，已禁用。";
        RefreshCacheBackupUi();
    }
    static string Money(object? v) => Convert.ToDouble(v ?? 0).ToString("#,##0.00");
    static string SubjCat(string code) => code.Length == 0 ? "" : code[0] switch { '1' => "资产", '2' => "负债", '3' => "权益", '4' => "成本", '5' => "损益", _ => "" };
    double Bal(string cur, string prefix) // 本地缓存分录余额（借-贷），按科目编码前缀
    {
        var r = QueryLocal("SELECT COALESCE(SUM(l.debit-l.credit),0) AS s FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND v.ym<=$m AND l.subject_code LIKE $p",
            ("$b", cur), ("$m", _curMonth), ("$p", prefix + "%"));
        return Convert.ToDouble(r[0]["s"] ?? 0);
    }
    void RefreshHome(string cur, Dictionary<string, object?>? curRow)
    {
        IndTitle.Text = $"{_curMonth[..4]}年{int.Parse(_curMonth[5..7])}月财务指标";
        StatTitle.Text = $"{_curMonth} 经营概览";
        double cash = Bal(cur, "1001") + Bal(cur, "1002"), ar = Bal(cur, "1122"), inv = Bal(cur, "1405") + Bal(cur, "4001");
        double fa = Bal(cur, "1601") + Bal(cur, "1602"), ap = -Bal(cur, "2202"), tax = -Bal(cur, "2221");
        double rev = -Bal(cur, "5"), cost = Bal(cur, "5401") + Bal(cur, "5601") + Bal(cur, "5602") + Bal(cur, "5603");
        double net = rev - cost;
        var taxOut = QueryLocal("SELECT COALESCE(SUM(tax),0) AS s FROM cache_invoices WHERE deleted=0 AND book_id=$b AND kind='out'", ("$b", cur));
        double taxRate = rev != 0 ? Convert.ToDouble(taxOut[0]["s"] ?? 0) / rev * 100 : 0;
        string[] vals = { Money(cash), Money(ar), Money(inv), Money(fa), Money(ap), rev != 0 ? taxRate.ToString("0.00") + "%" : "--", Money(tax), Money(rev), Money(net), Money(net) };
        for (int i = 0; i < 10; i++) ((TextBlock)FindName("Ind" + i)).Text = vals[i];
        double assets = Bal(cur, "1"), liabEq = -Bal(cur, "2") - Bal(cur, "3");
        Stat0.Text = Money(assets); Stat1.Text = Money(liabEq); Stat2.Text = Money(rev); Stat3.Text = Money(net);
        if (curRow != null && !CoNameBox.IsKeyboardFocused)
        {
            CoNameBox.Text = (string?)curRow["company"] ?? ""; CoYMBox.Text = (string?)curRow["start_ym"] ?? "";
            CoStdBox.Text = (string?)curRow["standard"] ?? "小企业会计准则";
        }
    }
    void RefreshBooks(List<Dictionary<string, object?>> books, string cur)
    {
        BookListTitle.Text = $"账套列表（共 {books.Count} 个）";
        var list = books.Where(b => _bookKey == "" || ((string?)b["company"] ?? "").Contains(_bookKey) || ((string?)b["tax_no"] ?? "").Contains(_bookKey)).ToList();
        int pages = Math.Max(1, (int)Math.Ceiling(list.Count / 50.0));
        if (_bookPage > pages) _bookPage = pages; if (_bookPage < 1) _bookPage = 1;
        BookPagerText.Text = $"第 {_bookPage} / {pages} 页 · 筛选后 {list.Count} 个账套 · 每页 50";
        BooksGrid.ItemsSource = list.Skip((_bookPage - 1) * 50).Take(50).Select(b => new
        {
            Id = (string)b["id"]!,
            公司名称 = ((string?)b["company"] ?? "") + ((string)b["id"]! == cur ? "（当前）" : ""),
            税号 = string.IsNullOrEmpty((string?)b["tax_no"]) ? "-" : b["tax_no"],
            启用 = b["start_ym"], 准则 = b["standard"],
            负责员工 = AssignNames((string)b["id"]!),
            状态 = Convert.ToInt64(b["enabled"] ?? 1L) == 1 ? "启用" : "停用"
        }).ToList();
    }
    string AssignNames(string bookId)
    {
        var m = QueryLocal("SELECT v FROM meta WHERE k=$k", ("$k", "assign_" + bookId));
        return m.Count > 0 && (string?)m[0]["v"] is { Length: > 0 } v ? v : "-";
    }
    void RefreshAssign()
    {
        var staff = QueryLocal("SELECT id, username, name, role_id, enabled FROM cache_users WHERE deleted=0 AND lower(username)<>lower($u) ORDER BY username", ("$u", _user));
        var keep = _assignChecks.Where(c => c.Item2.IsChecked == true).Select(c => c.Item1).ToHashSet();
        AssignPanel.Children.Clear(); _assignChecks.Clear();
        if (staff.Count == 0) { AssignPanel.Children.Add(new TextBlock { Text = "暂无员工，先到「员工」页建立", FontSize = 14 }); return; }
        foreach (var u in staff)
        {
            bool en = Convert.ToInt64(u["enabled"] ?? 1L) == 1;
            var cb = new CheckBox
            {
                Content = $"{u["name"]}（{u["username"]}{((string?)u["role_id"] == "role-admin" ? "·管理员" : "")}{(en ? "" : "·已停用")}）",
                IsEnabled = en, IsChecked = keep.Contains((string)u["id"]!), Margin = new Thickness(0, 0, 14, 6)
            };
            _assignChecks.Add(((string)u["id"]!, cb));
            AssignPanel.Children.Add(cb);
        }
    }
    void RefreshBalance(string cur)
    {
        var bals = SubjectBalances(cur, _curMonth);
        BalanceGrid.ItemsSource = bals.OrderBy(kv => kv.Key).Select(kv => new
        {
            科目 = $"{kv.Key} {kv.Value.name}", 类别 = SubjCat(kv.Key), 期初余额 = Money(kv.Value.opening),
            本期借方 = Money(kv.Value.dr), 本期贷方 = Money(kv.Value.cr), 期末余额 = Money(kv.Value.bal)
        }).ToList();
    }
    // 科目余额（借方为正）：期初（按方向带符号）+ 截至所选月份分录；dr/cr 为所选月份发生额
    Dictionary<string, (string name, double opening, double dr, double cr, double bal)> SubjectBalances(string book, string uptoYm)
    {
        var map = new Dictionary<string, (string, double, double, double, double)>();
        foreach (var su in QueryLocal("SELECT code, name, direction, COALESCE(opening,0) AS opening FROM cache_subjects WHERE deleted=0 AND book_id=$b", ("$b", book)))
        {
            double op = Convert.ToDouble(su["opening"] ?? 0) * ((string?)su["direction"] == "贷" ? -1 : 1);
            map[(string)su["code"]!] = ((string?)su["name"] ?? "", op, 0, 0, op);
        }
        foreach (var l in QueryLocal("SELECT l.subject_code AS code, l.subject_name AS name, l.debit, l.credit, v.ym FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND v.ym<=$m", ("$b", book), ("$m", uptoYm)))
        {
            string code = (string?)l["code"] ?? ""; if (code == "") continue;
            if (!map.TryGetValue(code, out var cur2)) cur2 = ((string?)l["name"] ?? "", 0, 0, 0, 0);
            double dr = Convert.ToDouble(l["debit"] ?? 0), cr = Convert.ToDouble(l["credit"] ?? 0);
            bool thisMonth = (string?)l["ym"] == uptoYm;
            map[code] = (cur2.Item1, cur2.Item2, cur2.Item3 + (thisMonth ? dr : 0), cur2.Item4 + (thisMonth ? cr : 0), cur2.Item5 + dr - cr);
        }
        return map.ToDictionary(kv => kv.Key, kv => (kv.Value.Item1, kv.Value.Item2, kv.Value.Item3, kv.Value.Item4, kv.Value.Item5));
    }
    async void OnNewBook(object sender, RoutedEventArgs e)
    {
        var name = BookNameBox.Text.Trim(); if (name == "") { MessageBox.Show("请输入公司名称"); return; }
        string tax = BookTaxBox.Text.Trim(), ym = BookYMBox.Text.Trim() is { Length: 7 } y ? y : _curMonth, std = BookStdBox.Text.Trim();
        string id = _editBookId != "" ? _editBookId : Guid.NewGuid().ToString("N");
        if (_editBookId != "")
            ExecLocal("UPDATE cache_books SET company=$c, tax_no=$t, start_ym=$ym, standard=$s WHERE id=$id", ("$c", name), ("$t", tax), ("$ym", ym), ("$s", std), ("$id", id));
        else
            ExecLocal("INSERT INTO cache_books(id,company,tax_no,start_ym,standard,enabled,version,deleted) VALUES($id,$c,$t,$ym,$s,1,1,0)", ("$id", id), ("$c", name), ("$t", tax), ("$ym", ym), ("$s", std));
        QueueChange("books", new() { ["id"] = id, ["company"] = name, ["tax_no"] = tax, ["start_ym"] = ym, ["standard"] = std, ["enabled"] = "1" });
        // 分配员工（服务器 /api/books/assign，需联网；本机记录负责员工名用于列表显示）
        var picked = _assignChecks.Where(c => c.Item2.IsChecked == true).Select(c => c.Item1).ToList();
        var names = picked.Count == 0 ? new List<Dictionary<string, object?>>()
            : QueryLocal("SELECT name FROM cache_users WHERE id IN (" + string.Join(",", picked.Select((_, i) => "$p" + i)) + ")",
                picked.Select((v, i) => ("$p" + i, (object?)v)).ToArray());
        ExecLocal("INSERT INTO meta(k,v) VALUES($k,$v) ON CONFLICT(k) DO UPDATE SET v=$v",
            ("$k", "assign_" + id), ("$v", string.Join("、", names.Select(n => (string?)n["name"] ?? ""))));
        if (!string.IsNullOrEmpty(_token))
        {
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/books/assign") { Content = JsonContent.Create(new { BookId = id, UserIds = picked }) };
                req.Headers.Add("X-Token", _token);
                var r = await _http.SendAsync(req);
                AssignMsg.Text = r.IsSuccessStatusCode ? "员工分配已同步到服务器。" : "员工分配同步失败（可能无账套管理权限），本机已记录。";
            }
            catch { AssignMsg.Text = "员工分配未同步（离线），本机已记录，联网后请重新保存一次。"; }
        }
        else AssignMsg.Text = "离线模式：员工分配本机已记录，联网登录后请重新保存一次同步到服务器。";
        bool isNew = _editBookId == "";
        _editBookId = ""; BookFormTitle.Text = "新建账套"; BookSaveBtn.Content = "创建账套"; BookCancelBtn.Visibility = Visibility.Collapsed;
        _selBookId = id;
        if (isNew) SeedSubjects(id); // 新账套自动带小企业会计准则科目表，可直接做账
        RefreshGrids();
    }
    void OnNewSubject(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        string code = SubjCodeBox.Text.Trim(), name = SubjNameBox.Text.Trim(), dir = SubjDirBox.Text.Trim() == "贷" ? "贷" : "借";
        double.TryParse(SubjOpeningBox.Text, out var opening);
        string auxCat = SubjAuxBox.Text.Trim() == "无" ? "" : SubjAuxBox.Text.Trim();
        if (code == "" || name == "") { MessageBox.Show("请输入科目编码和名称"); return; }
        var exist = QueryLocal("SELECT id FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", code));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        if (exist.Count > 0) ExecLocal("UPDATE cache_subjects SET name=$n, direction=$d, opening=$o, aux_category=$ac WHERE id=$id", ("$n", name), ("$d", dir), ("$o", opening), ("$ac", auxCat), ("$id", id));
        else ExecLocal("INSERT INTO cache_subjects(id,book_id,code,name,direction,opening,aux_category,version,deleted) VALUES($id,$b,$c,$n,$d,$o,$ac,1,0)", ("$id", id), ("$b", book), ("$c", code), ("$n", name), ("$d", dir), ("$o", opening), ("$ac", auxCat));
        QueueChange("subjects", new() { ["id"] = id, ["book_id"] = book, ["code"] = code, ["name"] = name, ["direction"] = dir, ["opening"] = opening.ToString(), ["aux_category"] = auxCat });
        RefreshGrids();
    }
    string SubjNameOf(string book, string code)
    {
        var r = QueryLocal("SELECT name FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", code));
        return r.Count > 0 ? (string?)r[0]["name"] ?? "" : "";
    }
    void OnAddVoucherLine(object sender, RoutedEventArgs e)
    {
        var row = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var code = new TextBox { Width = 200, ToolTip = "科目编码" };
        var dr = new TextBox { Width = 140, ToolTip = "借方金额", Margin = new Thickness(10, 0, 0, 0) };
        var cr = new TextBox { Width = 140, ToolTip = "贷方金额", Margin = new Thickness(10, 0, 0, 0) };
        var aux = new TextBox { Width = 170, ToolTip = "辅助项（如 销售部）", Margin = new Thickness(10, 0, 0, 0) };
        var del = new Button { Content = "✕", Margin = new Thickness(10, 0, 0, 0) };
        var entry = (code, dr, cr, aux);
        del.Click += (_, _) => { VLinesPanel.Children.Remove(row); _extraLines.Remove(entry); UpdateVBalance(); };
        code.TextChanged += (_, _) => UpdateVBalance();
        dr.TextChanged += (_, _) => UpdateVBalance();
        cr.TextChanged += (_, _) => UpdateVBalance();
        row.Children.Add(new TextBlock { Text = "科目编码", Style = (Style)FindResource("FieldLabel"), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(code);
        row.Children.Add(new TextBlock { Text = "借方", Style = (Style)FindResource("FieldLabel"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) });
        row.Children.Add(dr);
        row.Children.Add(new TextBlock { Text = "贷方", Style = (Style)FindResource("FieldLabel"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) });
        row.Children.Add(cr);
        row.Children.Add(new TextBlock { Text = "辅助项", Style = (Style)FindResource("FieldLabel"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) });
        row.Children.Add(aux);
        row.Children.Add(del);
        VLinesPanel.Children.Add(row);
        _extraLines.Add(entry);
        UpdateVBalance();
    }
    void UpdateVBalance()
    {
        double td = 0, tc = 0;
        if (double.TryParse(VAmountBox.Text, out var amt)) { td += amt; tc += amt; }
        foreach (var (_, dr, cr, _) in _extraLines)
        {
            if (double.TryParse(dr.Text, out var d)) td += d;
            if (double.TryParse(cr.Text, out var c)) tc += c;
        }
        VBalanceText.Text = _extraLines.Count == 0 ? "" :
            $"借方合计 {td:#,##0.00} · 贷方合计 {tc:#,##0.00} · " + (Math.Abs(td - tc) < 0.005 && td > 0 ? "平衡 ✓" : $"差额 {td - tc:#,##0.00}（不平衡不能保存）");
        VBalanceText.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(Math.Abs(td - tc) < 0.005 ? "#166534" : "#B91C1C"));
    }
    void OnNewVoucher(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (PeriodLockedLocal(book, _curMonth)) { MessageBox.Show(_curMonth + " 已结账锁定，不能录入凭证。请先由管理员反结账。"); return; }
        var lineRows = new List<(string code, double dr, double cr, string aux)>();
        if (double.TryParse(VAmountBox.Text, out var amt) && amt > 0)
        {
            if (VDebitBox.Text.Trim() == "" || VCreditBox.Text.Trim() == "") { MessageBox.Show("请填借方、贷方科目编码"); return; }
            lineRows.Add((VDebitBox.Text.Trim(), amt, 0, VDebitAuxBox.Text.Trim()));
            lineRows.Add((VCreditBox.Text.Trim(), 0, amt, VCreditAuxBox.Text.Trim()));
        }
        foreach (var (code, dr, cr, aux) in _extraLines)
        {
            double.TryParse(dr.Text, out var d); double.TryParse(cr.Text, out var c);
            if (code.Text.Trim() == "" && d == 0 && c == 0) continue;
            if (code.Text.Trim() == "") { MessageBox.Show("附加分录行科目编码不能为空"); return; }
            lineRows.Add((code.Text.Trim(), d, c, aux.Text.Trim()));
        }
        if (lineRows.Count < 2) { MessageBox.Show("请填金额与借贷科目（或点「+ 加一行」录多行分录）"); return; }
        double td = lineRows.Sum(l => l.dr), tc = lineRows.Sum(l => l.cr);
        if (Math.Abs(td - tc) >= 0.005 || td <= 0) { MessageBox.Show($"借贷不平衡：借方 {td:#,##0.00} 贷方 {tc:#,##0.00} 差额 {td - tc:#,##0.00}"); return; }
        var id = Guid.NewGuid().ToString("N");
        var ym = _curMonth;
        int seqNo = (int)(long)(QueryLocal("SELECT COUNT(*) AS c FROM cache_vouchers WHERE deleted=0 AND book_id=$b AND ym=$m", ("$b", book), ("$m", ym))[0]["c"] ?? 0L) + 1;
        var vno = "记-" + seqNo;
        string vdate = ym == DateTime.Now.ToString("yyyy-MM") ? DateTime.Now.ToString("yyyy-MM-dd") : ym + "-01";
        ExecLocal("INSERT INTO cache_vouchers(id,book_id,ym,vno,vdate,summary,status,maker,checker,version,deleted) VALUES($id,$b,$ym,$vno,$d,$s,'draft',$m,'',1,0)",
            ("$id", id), ("$b", book), ("$ym", ym), ("$vno", vno), ("$d", vdate), ("$s", VSummaryBox.Text.Trim()), ("$m", _user));
        var lines = lineRows.Select(l =>
        {
            var (ac, ai) = AuxOf(book, l.code, l.aux);
            return new Dictionary<string, string>
            {
                ["id"] = Guid.NewGuid().ToString("N"), ["subject_code"] = l.code, ["subject_name"] = SubjNameOf(book, l.code),
                ["debit"] = l.dr.ToString(), ["credit"] = l.cr.ToString(), ["summary"] = VSummaryBox.Text.Trim(),
                ["aux_category"] = ac, ["aux_item_id"] = ai, ["aux_item_name"] = l.aux
            };
        }).ToArray();
        foreach (var ln in lines)
            ExecLocal("INSERT INTO cache_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,aux_category,aux_item_id,aux_item_name) VALUES($id,$v,$c,$n,$dr,$cr,$s,$ac,$ai,$an)",
                ("$id", ln["id"]), ("$v", id), ("$c", ln["subject_code"]), ("$n", ln["subject_name"]),
                ("$dr", double.Parse(ln["debit"])), ("$cr", double.Parse(ln["credit"])), ("$s", ln["summary"]),
                ("$ac", ln["aux_category"]), ("$ai", ln["aux_item_id"]), ("$an", ln["aux_item_name"]));
        QueueChange("vouchers", new() { ["id"] = id, ["book_id"] = book, ["ym"] = ym, ["vno"] = vno, ["vdate"] = vdate, ["summary"] = VSummaryBox.Text.Trim(), ["status"] = "draft", ["maker"] = _user }, lines: lines);
        VLinesPanel.Children.Clear(); _extraLines.Clear(); VBalanceText.Text = "";
        RefreshGrids();
    }
    async void OnAuditVoucher(object sender, RoutedEventArgs e)
    {
        if (!Can("vouchers", "audit")) { MessageBox.Show("无凭证审核权限（请管理员在「员工」页勾选「凭证审核」）"); return; }
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("审核需联网（服务器权威操作）"); return; }
        // 审核表格中选中的凭证；未选中时审核最新一张草稿
        string vid = "";
        int sel = VouchersGrid.SelectedIndex;
        if (sel >= 0 && sel < _voucherIds.Count) vid = _voucherIds[sel];
        if (vid != "")
        {
            var st = QueryLocal("SELECT status FROM cache_vouchers WHERE id=$id", ("$id", vid));
            if (st.Count > 0 && (string?)st[0]["status"] == "audited") { MessageBox.Show("选中的凭证已审核"); return; }
        }
        else
        {
            var rows = QueryLocal("SELECT id FROM cache_vouchers WHERE status='draft' AND deleted=0 ORDER BY vdate DESC LIMIT 1");
            if (rows.Count == 0) { MessageBox.Show("没有待审核凭证"); return; }
            vid = (string)rows[0]["id"]!;
        }
        var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/vouchers/audit") { Content = JsonContent.Create(new { id = vid }) };
        req.Headers.Add("X-Token", _token);
        await _http.SendAsync(req);
        await SyncAsync();
    }

    void OnNewArap(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (!double.TryParse(ArapAmountBox.Text, out var amt)) { MessageBox.Show("金额不正确"); return; }
        var id = Guid.NewGuid().ToString("N"); var kind = ArapKindBox.Text.Trim() == "应付" ? "payable" : "receivable";
        ExecLocal("INSERT INTO cache_arap(id,book_id,partner_id,partner_name,kind,doc_date,due_date,amount,settled,summary,version,deleted) VALUES($id,$b,'',$p,$k,$d,$due,$a,0,'',1,0)",
            ("$id", id), ("$b", book), ("$p", ArapPartnerBox.Text.Trim()), ("$k", kind), ("$d", DateTime.Now.ToString("yyyy-MM-dd")), ("$due", ArapDueBox.Text.Trim()), ("$a", amt));
        QueueChange("ar_ap_docs", new() { ["id"] = id, ["book_id"] = book, ["partner_id"] = "", ["partner_name"] = ArapPartnerBox.Text.Trim(), ["kind"] = kind, ["doc_date"] = DateTime.Now.ToString("yyyy-MM-dd"), ["due_date"] = ArapDueBox.Text.Trim(), ["amount"] = amt.ToString(), ["settled"] = "0", ["summary"] = "" });
        RefreshGrids();
    }
    void OnSettle(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); var rows = QueryLocal("SELECT id, partner_id, partner_name, kind, doc_date, due_date, amount, settled, summary FROM cache_arap WHERE deleted=0 AND amount>settled ORDER BY due_date LIMIT 1");
        if (rows.Count == 0) { MessageBox.Show("没有待核销单据"); return; }
        if (!double.TryParse(SettleAmountBox.Text, out var amt) || amt <= 0) { MessageBox.Show("核销金额不正确"); return; }
        var doc = rows[0];
        double total = Convert.ToDouble(doc["amount"]), settled = Convert.ToDouble(doc["settled"]);
        if (amt > total - settled) { MessageBox.Show($"核销金额超过未核销余额（剩余 {total - settled:0.00}）"); return; }
        var docId = (string)doc["id"]!; var sid = Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_settle(id,book_id,doc_id,sdate,amount,method,version,deleted) VALUES($id,$b,$d,$dt,$a,'银行',1,0)", ("$id", sid), ("$b", book), ("$d", docId), ("$dt", DateTime.Now.ToString("yyyy-MM-dd")), ("$a", amt));
        ExecLocal("UPDATE cache_arap SET settled=settled+$a WHERE id=$id", ("$a", amt), ("$id", docId));
        QueueChange("settlements", new() { ["id"] = sid, ["book_id"] = book, ["doc_id"] = docId, ["sdate"] = DateTime.Now.ToString("yyyy-MM-dd"), ["amount"] = amt.ToString(), ["method"] = "银行" });
        // 核销后单据的已核销金额也要同步到服务器，否则其他电脑看到的仍是未核销
        QueueChange("ar_ap_docs", new() { ["id"] = docId, ["book_id"] = book, ["partner_id"] = (string?)doc["partner_id"] ?? "", ["partner_name"] = (string?)doc["partner_name"] ?? "", ["kind"] = (string?)doc["kind"] ?? "receivable", ["doc_date"] = (string?)doc["doc_date"] ?? "", ["due_date"] = (string?)doc["due_date"] ?? "", ["amount"] = total.ToString(), ["settled"] = (settled + amt).ToString(), ["summary"] = (string?)doc["summary"] ?? "" });
        RefreshGrids();
    }
    void OnNewInvoice(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        double.TryParse(InvAmountBox.Text, out var amt); double.TryParse(InvTaxBox.Text, out var tax);
        var id = Guid.NewGuid().ToString("N"); var kind = InvKindBox.Text.Trim() == "进项" ? "in" : "out";
        ExecLocal("INSERT INTO cache_invoices(id,book_id,kind,inv_no,inv_date,partner_name,amount,tax,voucher_id,version,deleted) VALUES($id,$b,$k,$no,$d,$p,$a,$t,'',1,0)",
            ("$id", id), ("$b", book), ("$k", kind), ("$no", InvNoBox.Text.Trim()), ("$d", DateTime.Now.ToString("yyyy-MM-dd")), ("$p", InvPartnerBox.Text.Trim()), ("$a", amt), ("$t", tax));
        QueueChange("invoices", new() { ["id"] = id, ["book_id"] = book, ["kind"] = kind, ["inv_no"] = InvNoBox.Text.Trim(), ["inv_date"] = DateTime.Now.ToString("yyyy-MM-dd"), ["partner_name"] = InvPartnerBox.Text.Trim(), ["amount"] = amt.ToString(), ["tax"] = tax.ToString(), ["voucher_id"] = "" });
        RefreshGrids();
    }
    void OnNewStock(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        double.TryParse(StockQtyBox.Text, out var qty); double.TryParse(StockPriceBox.Text, out var price);
        var id = Guid.NewGuid().ToString("N"); var kind = StockKindBox.Text.Trim() == "出库" ? "out" : "in";
        ExecLocal("INSERT INTO cache_stock(id,book_id,product_id,product_name,kind,qty,price,mdate,summary,version,deleted) VALUES($id,$b,'',$p,$k,$q,$pr,$d,'',1,0)",
            ("$id", id), ("$b", book), ("$p", StockNameBox.Text.Trim()), ("$k", kind), ("$q", qty), ("$pr", price), ("$d", DateTime.Now.ToString("yyyy-MM-dd")));
        QueueChange("stock_moves", new() { ["id"] = id, ["book_id"] = book, ["product_id"] = "", ["product_name"] = StockNameBox.Text.Trim(), ["kind"] = kind, ["qty"] = qty.ToString(), ["price"] = price.ToString(), ["mdate"] = DateTime.Now.ToString("yyyy-MM-dd"), ["summary"] = "" });
        RefreshGrids();
    }
    void OnNewPayroll(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        double.TryParse(PayBaseBox.Text, out var b); double.TryParse(PayBonusBox.Text, out var bo); double.TryParse(PayTaxBox.Text, out var tax); double.TryParse(PaySocialBox.Text, out var soc);
        var net = b + bo - tax - soc; var id = Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_payroll(id,book_id,ym,user_id,user_name,base,bonus,deduct,tax,social,net,status,version,deleted) VALUES($id,$bk,$ym,'',$n,$b,$bo,0,$t,$s,$net,'draft',1,0)",
            ("$id", id), ("$bk", book), ("$ym", _curMonth), ("$n", PayNameBox.Text.Trim()), ("$b", b), ("$bo", bo), ("$t", tax), ("$s", soc), ("$net", net));
        QueueChange("payroll", new() { ["id"] = id, ["book_id"] = book, ["ym"] = _curMonth, ["user_id"] = "", ["user_name"] = PayNameBox.Text.Trim(), ["base"] = b.ToString(), ["bonus"] = bo.ToString(), ["deduct"] = "0", ["tax"] = tax.ToString(), ["social"] = soc.ToString(), ["net"] = net.ToString(), ["status"] = "draft" });
        RefreshGrids();
    }
    async void OnCreateUser(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("新建员工需联网（管理员操作）"); return; }
        var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/users/create") { Content = JsonContent.Create(new { username = NewUserBox.Text.Trim(), name = NewNameBox.Text.Trim(), password = NewPassBox.Text.Trim(), role_id = NewRoleBox.Text.Trim() == "管理员" ? "role-admin" : "role-employee" }) };
        req.Headers.Add("X-Token", _token);
        var r = await _http.SendAsync(req);
        string msg; string newId = "";
        try
        {
            var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
            if (d.GetProperty("ok").GetBoolean()) { newId = d.GetProperty("id").GetString() ?? ""; msg = "员工已创建，可直接登录记账"; }
            else msg = "创建失败：" + (d.TryGetProperty("err", out var er) ? er.GetString() : "服务器拒绝");
        }
        catch { msg = r.IsSuccessStatusCode ? "员工已创建" : "创建失败（服务器错误）"; }
        if (newId != "" && (PermAudit.IsChecked == true || PermClose.IsChecked == true || PermExport.IsChecked == true || PermBooks.IsChecked == true))
        {
            await PostUserPerms(newId);
            msg += "，专属权限已保存";
        }
        MessageBox.Show(msg);
        await SyncAsync();
    }
    async void OnBackup(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("备份需联网"); return; }
        var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/backup");
        req.Headers.Add("X-Token", _token);
        var r = await _http.SendAsync(req);
        string msg;
        try { var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement; msg = d.GetProperty("ok").GetBoolean() ? $"服务器备份完成：{d.GetProperty("file").GetString()}（在服务器 xiazhang-pro-data 文件夹）" : "备份失败：" + (d.TryGetProperty("err", out var er) ? er.GetString() : "服务器拒绝"); }
        catch { msg = r.IsSuccessStatusCode ? "服务器备份完成" : "备份失败（服务器错误）"; }
        MessageBox.Show(msg);
    }

    // ---------- v0.3.4 界面复刻：导航与页面 ----------
    static readonly string[] PageKeys = { "home", "bookset", "voucher", "ledger", "report", "invoice", "subject", "close", "users", "logs", "chat", "settings", "theme", "help", "arap", "stock", "payroll", "assets", "cashier", "aux" };
    FrameworkElement PageEl(string key) => (FrameworkElement)FindName("Page" + char.ToUpper(key[0]) + key[1..]);
    void ShowPage(string key)
    {
        _curPage = key;
        foreach (var k in PageKeys) PageEl(k).Visibility = k == key ? Visibility.Visible : Visibility.Collapsed;
        foreach (var child in NavPanel.Children)
            if (child is RadioButton rb) rb.IsChecked = (string)rb.Tag == key;
        if (key == "logs") OnRefreshLogs(this, new RoutedEventArgs());
        if (key == "chat") { _ = RefreshChatAsync(); StartChatTimer(); StartLan(); _ = RefreshWifiStatusAsync(); RefreshLanUi(); }
        if (key == "report") RefreshReports(CurBook());
        if (key == "close") RefreshCloseStatus(CurBook());
        if (key == "settings") _ = RefreshWifiStatusAsync();
        if (key == "settings" || key == "help") RefreshCustomShortcutLists();
        if (key == "assets") RefreshAssets(CurBook());
        if (key == "cashier") RefreshCashier(CurBook());
        if (key == "aux") RefreshAux(CurBook());
    }
    void OnNav(object sender, RoutedEventArgs e) { if (sender is RadioButton rb) ShowPage((string)rb.Tag); }
    void OnQCard(object sender, RoutedEventArgs e) { if (sender is Button b) ShowPage((string)b.Tag); }
    void OnBigPlus(object sender, RoutedEventArgs e) => ShowPage("voucher");
    void OnGoArap(object sender, RoutedEventArgs e) => ShowPage("arap");
    void OnGoStock(object sender, RoutedEventArgs e) => ShowPage("stock");
    void OnGoPayroll(object sender, RoutedEventArgs e) => ShowPage("payroll");
    void OnGoAssets(object sender, RoutedEventArgs e) => ShowPage("assets");
    void OnGoCashier(object sender, RoutedEventArgs e) => ShowPage("cashier");
    void OnGoAux(object sender, RoutedEventArgs e) => ShowPage("aux");
    void OnGoBookset(object sender, RoutedEventArgs e) => ShowPage("bookset");
    void OnGoSettings(object sender, RoutedEventArgs e) => ShowPage("settings");
    void OnGoTheme(object sender, RoutedEventArgs e) => ShowPage("theme");
    void OnGoHelp(object sender, RoutedEventArgs e) => ShowPage("help");
    void OnContact(object sender, RoutedEventArgs e) { Clipboard.SetText("710013903"); MessageBox.Show("作者 QQ 710013903 已复制。", "联系作者"); }
    void OnTogglePw(object sender, RoutedEventArgs e)
    {
        if (PassTextBox.Visibility == Visibility.Visible)
        { PassBox.Password = PassTextBox.Text; PassTextBox.Visibility = Visibility.Collapsed; PassBox.Visibility = Visibility.Visible; PwToggleBtn.Content = "显示"; }
        else
        { PassTextBox.Text = PassBox.Password; PassBox.Visibility = Visibility.Collapsed; PassTextBox.Visibility = Visibility.Visible; PwToggleBtn.Content = "隐藏"; }
    }
    void OnBookChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loadingCombo) return;
        if (BookCombo.SelectedItem is ComboBoxItem it) { _selBookId = (string)it.Tag; RefreshGrids(); }
    }
    void OnMonthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _loadingCombo) return;
        if (MonthCombo.SelectedItem is string m) { _curMonth = m; RefreshGrids(); }
    }
    void OnBookSearch(object sender, TextChangedEventArgs e) { if (!_ready) return; _bookKey = BookKeyBox.Text.Trim(); _bookPage = 1; RefreshGrids(); }
    void OnBookPrev(object sender, RoutedEventArgs e) { _bookPage--; RefreshGrids(); }
    void OnBookNext(object sender, RoutedEventArgs e) { _bookPage++; RefreshGrids(); }
    void OnEnterBook(object sender, RoutedEventArgs e)
    { if (sender is Button b) { _selBookId = (string)b.Tag; RefreshGrids(); ShowPage("home"); } }
    void OnEditBook(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        var rows = QueryLocal("SELECT * FROM cache_books WHERE id=$id", ("$id", (string)b.Tag));
        if (rows.Count == 0) return;
        var r = rows[0]; _editBookId = (string)b.Tag;
        BookNameBox.Text = (string?)r["company"] ?? ""; BookTaxBox.Text = (string?)r["tax_no"] ?? "";
        BookYMBox.Text = (string?)r["start_ym"] ?? _curMonth; BookStdBox.Text = (string?)r["standard"] ?? "小企业会计准则";
        BookFormTitle.Text = "编辑账套"; BookSaveBtn.Content = "保存修改"; BookCancelBtn.Visibility = Visibility.Visible;
        AssignMsg.Text = "勾选负责此账套的员工后点「保存修改」。";
    }
    void OnCancelEditBook(object sender, RoutedEventArgs e)
    {
        _editBookId = ""; BookNameBox.Text = ""; BookTaxBox.Text = ""; BookIndBox.Text = "";
        BookFormTitle.Text = "新建账套"; BookSaveBtn.Content = "创建账套"; BookCancelBtn.Visibility = Visibility.Collapsed;
    }
    void OnToggleBook(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        var rows = QueryLocal("SELECT * FROM cache_books WHERE id=$id", ("$id", (string)b.Tag));
        if (rows.Count == 0) return;
        var r = rows[0]; long en = Convert.ToInt64(r["enabled"] ?? 1L) == 1 ? 0 : 1;
        ExecLocal("UPDATE cache_books SET enabled=$e WHERE id=$id", ("$e", en), ("$id", (string)b.Tag));
        QueueChange("books", new() { ["id"] = (string)b.Tag, ["company"] = (string?)r["company"] ?? "", ["tax_no"] = (string?)r["tax_no"] ?? "", ["start_ym"] = (string?)r["start_ym"] ?? "", ["standard"] = (string?)r["standard"] ?? "", ["enabled"] = en.ToString() });
        RefreshGrids();
    }
    void OnDeleteBook(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        var rows = QueryLocal("SELECT company FROM cache_books WHERE id=$id", ("$id", (string)b.Tag));
        if (rows.Count == 0) return;
        if (MessageBox.Show($"确定删除账套「{rows[0]["company"]}」吗？删除将同步到服务器，此操作不可恢复！建议先点「整库备份」。",
            "删除账套", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        ExecLocal("UPDATE cache_books SET deleted=1 WHERE id=$id", ("$id", (string)b.Tag));
        QueueChange("books", new() { ["id"] = (string)b.Tag }, deleted: true);
        if (_selBookId == (string)b.Tag) _selBookId = "";
        RefreshGrids();
    }
    void OnSaveCompany(object sender, RoutedEventArgs e)
    {
        string cur = CurBook(); if (cur == "") { MessageBox.Show("请先新建账套"); return; }
        var rows = QueryLocal("SELECT * FROM cache_books WHERE id=$id", ("$id", cur));
        if (rows.Count == 0) return;
        string name = CoNameBox.Text.Trim(); if (name == "") { MessageBox.Show("请输入公司名称"); return; }
        ExecLocal("UPDATE cache_books SET company=$c, start_ym=$ym, standard=$s WHERE id=$id",
            ("$c", name), ("$ym", CoYMBox.Text.Trim()), ("$s", CoStdBox.Text.Trim()), ("$id", cur));
        QueueChange("books", new() { ["id"] = cur, ["company"] = name, ["tax_no"] = (string?)rows[0]["tax_no"] ?? "", ["start_ym"] = CoYMBox.Text.Trim(), ["standard"] = CoStdBox.Text.Trim(), ["enabled"] = "1" });
        MessageBox.Show("账套已保存。"); RefreshGrids();
    }
    // 整库备份：下载服务器快照 .db
    async void OnSnapshot(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("整库备份需联网登录"); return; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, _server + "/api/backup/snapshot");
            req.Headers.Add("X-Token", _token);
            var r = await _http.SendAsync(req);
            if (!r.IsSuccessStatusCode) { MessageBox.Show("整库备份失败（可能无备份权限）"); return; }
            var dlg = new SaveFileDialog { FileName = $"xiazhang-snapshot-{DateTime.Now:yyyyMMdd-HHmmss}.db", Filter = "数据库快照 (*.db)|*.db" };
            if (dlg.ShowDialog() != true) return;
            await System.IO.File.WriteAllBytesAsync(dlg.FileName, await r.Content.ReadAsByteArrayAsync());
            MessageBox.Show("整库备份已保存：" + dlg.FileName);
        }
        catch (Exception ex) { MessageBox.Show("整库备份失败：" + ex.Message); }
    }
    // 整库恢复：上传快照，重启服务器后接管
    async void OnRestore(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("整库恢复需联网登录（仅管理员）"); return; }
        var dlg = new OpenFileDialog { Filter = "数据库快照 (*.db)|*.db" };
        if (dlg.ShowDialog() != true) return;
        if (MessageBox.Show("恢复将覆盖服务器现有数据（重启服务器后生效）。确定继续？", "整库恢复",
            MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/backup/restore")
            { Content = new ByteArrayContent(await System.IO.File.ReadAllBytesAsync(dlg.FileName)) };
            req.Headers.Add("X-Token", _token);
            var r = await _http.SendAsync(req);
            MessageBox.Show(r.IsSuccessStatusCode ? "快照已接收，请重启服务器程序后自动接管。" : "恢复失败（仅管理员可恢复）");
        }
        catch (Exception ex) { MessageBox.Show("整库恢复失败：" + ex.Message); }
    }
    void ExportCsv(string title, string[] headers, IEnumerable<string[]> rows)
    {
        var dlg = new SaveFileDialog { FileName = title + ".csv", Filter = "CSV 文件 (*.csv)|*.csv" };
        if (dlg.ShowDialog() != true) return;
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(",", headers.Select(h => "\"" + h.Replace("\"", "\"\"") + "\"")));
        foreach (var r in rows) sb.AppendLine(string.Join(",", r.Select(c => "\"" + (c ?? "").Replace("\"", "\"\"") + "\"")));
        System.IO.File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        MessageBox.Show("已导出：" + dlg.FileName);
    }
    void OnExportVouchers(object sender, RoutedEventArgs e)
    {
        var rows = QueryLocal("SELECT vdate, vno, summary, status, maker FROM cache_vouchers WHERE deleted=0 AND book_id=$b ORDER BY vdate", ("$b", CurBook()));
        ExportCsv("凭证列表", new[] { "日期", "字号", "摘要", "状态", "制单" },
            rows.Select(d => new[] { $"{d["vdate"]}", $"{d["vno"]}", $"{d["summary"]}", (string?)d["status"] == "audited" ? "已审核" : "草稿", $"{d["maker"]}" }));
    }
    void OnExportInvoices(object sender, RoutedEventArgs e)
    {
        var rows = QueryLocal("SELECT kind, inv_date, inv_no, partner_name, amount, tax FROM cache_invoices WHERE deleted=0 AND book_id=$b ORDER BY inv_date", ("$b", CurBook()));
        ExportCsv("发票台账", new[] { "类型", "日期", "号码", "对方", "金额", "税额" },
            rows.Select(d => new[] { (string?)d["kind"] == "in" ? "进项" : "销项", $"{d["inv_date"]}", $"{d["inv_no"]}", $"{d["partner_name"]}", $"{d["amount"]}", $"{d["tax"]}" }));
    }
    void OnExportBalance(object sender, RoutedEventArgs e)
    {
        var rows = QueryLocal("SELECT l.subject_code AS code, l.subject_name AS name, SUM(l.debit) AS dr, SUM(l.credit) AS cr FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b GROUP BY l.subject_code, l.subject_name ORDER BY l.subject_code", ("$b", CurBook()));
        ExportCsv("科目余额表", new[] { "科目编码", "科目名称", "类别", "期初余额", "本期借方", "本期贷方", "期末余额" },
            rows.Select(d => new[] { $"{d["code"]}", $"{d["name"]}", SubjCat((string?)d["code"] ?? ""), "0.00", $"{d["dr"]}", $"{d["cr"]}", $"{Convert.ToDouble(d["dr"] ?? 0) - Convert.ToDouble(d["cr"] ?? 0)}" }));
    }
    void OnRefreshBalance(object sender, RoutedEventArgs e) => RefreshBalance(CurBook());
    async void OnRefreshLogs(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { LogsHint.Text = "离线模式：联网登录后可拉取服务器操作日志。"; return; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, _server + "/api/logs");
            req.Headers.Add("X-Token", _token);
            var doc = JsonDocument.Parse(await (await _http.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;
            if (!doc.GetProperty("ok").GetBoolean()) { LogsHint.Text = "无日志查看权限或拉取失败。"; return; }
            var logs = doc.GetProperty("logs").EnumerateArray().Select(l => new
            {
                时间 = l.TryGetProperty("t", out var t) ? t.GetString() : "",
                用户 = l.TryGetProperty("username", out var u) ? u.GetString() : "",
                动作 = l.TryGetProperty("action", out var a) ? a.GetString() : "",
                详情 = l.TryGetProperty("detail", out var d) ? d.GetString() : ""
            }).ToList();
            LogsTitle.Text = $"操作日志（共 {logs.Count} 条，显示最近 500 条）";
            LogsHint.Text = "服务器操作日志已刷新。";
            LogsGrid.ItemsSource = logs;
        }
        catch (Exception ex) { LogsHint.Text = "拉取日志失败：" + ex.Message; }
    }
    async void OnChangePass(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { CpMsg.Text = "修改密码需联网登录。"; return; }
        if (CpNewBox.Password.Length < 6) { CpMsg.Text = "新密码至少 6 位。"; return; }
        if (CpNewBox.Password != CpNew2Box.Password) { CpMsg.Text = "两次新密码不一致。"; return; }
        var me = QueryLocal("SELECT pass_hash FROM cache_users WHERE lower(username)=lower($u)", ("$u", _user));
        if (me.Count > 0 && (string?)me[0]["pass_hash"] != Hash(CpOldBox.Password)) { CpMsg.Text = "原密码不正确。"; return; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/users/password")
            { Content = JsonContent.Create(new { password = CpNewBox.Password }) };
            req.Headers.Add("X-Token", _token);
            var r = await _http.SendAsync(req);
            CpMsg.Text = r.IsSuccessStatusCode ? "密码修改成功，下次登录用新密码。" : "修改失败（服务器拒绝）。";
            if (r.IsSuccessStatusCode) await SyncAsync();
        }
        catch (Exception ex) { CpMsg.Text = "修改失败：" + ex.Message; }
    }
    async void OnResetAdminPass(object sender, RoutedEventArgs e)
    {
        if (!_isAdmin) { ResetAdminMsg.Text = "仅管理员可一键重置管理员密码。"; return; }
        if (string.IsNullOrEmpty(_token)) { ResetAdminMsg.Text = "一键重置需联网登录服务器。"; return; }
        var confirm = MessageBox.Show("确定一键重置管理员密码吗？\n\n两个管理员账号 hecunzhen 和 admin 的密码都将恢复为初始密码（admin 恢复为 admin123，hecunzhen 恢复为与 HTML 版管理员相同的初始密码），当前登录状态可能失效。\n\n重置后请立即修改密码。",
            "一键重置管理员密码", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK) return;
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/admin/reset-password")
            { Content = JsonContent.Create(new { }) };
            req.Headers.Add("X-Token", _token);
            var r = await _http.SendAsync(req);
            var text = await r.Content.ReadAsStringAsync();
            var ok = false; string err = "";
            try { var d = JsonDocument.Parse(text).RootElement; ok = d.TryGetProperty("ok", out var o) && o.GetBoolean(); if (d.TryGetProperty("err", out var er)) err = er.GetString() ?? ""; } catch { }
            ResetAdminMsg.Text = ok
                ? "重置成功：hecunzhen 与 admin 已恢复初始密码，请立即在上方「修改密码」改成新密码。"
                : "重置失败：" + (err != "" ? err : "服务器拒绝（请确认以管理员账号联网登录）。");
            if (ok) { MessageBox.Show("管理员密码已重置为初始密码。\n请立即修改密码，避免他人用初始密码登录。", "一键重置管理员密码"); await SyncAsync(); }
        }
        catch (Exception ex) { ResetAdminMsg.Text = "重置失败：" + ex.Message; }
    }
    // 主题 12 色（Han 2026-12-22：原 5 色保留，新增深海蓝/翡翠绿/酒红/紫罗兰/金黄/粉红/石墨灰）
    // 每套：侧栏深/浅色、强调色、页面背景渐变起/止；导航栏应用时浅色在上、深色在下
    static readonly Dictionary<string, (string, string, string, string, string)> Themes = new()
    {
        ["green"] = ("#06281C", "#0B4D33", "#22C55E", "#D9F2E3", "#F4FAF6"),
        ["blue"] = ("#0A1F44", "#1D4ED8", "#38BDF8", "#DBEAFE", "#EFF6FF"),
        ["purple"] = ("#2E1065", "#7C3AED", "#C084FC", "#EDE9FE", "#F5F3FF"),
        ["black"] = ("#0F172A", "#334155", "#FBBF24", "#E2E8F0", "#F8FAFC"),
        ["orange"] = ("#431407", "#C2410C", "#FB923C", "#FFEDD5", "#FFF7ED"),
        ["ocean"] = ("#042F3E", "#0E7490", "#22D3EE", "#CFFAFE", "#ECFEFF"),
        ["emerald"] = ("#022C22", "#047857", "#34D399", "#D1FAE5", "#ECFDF5"),
        ["wine"] = ("#3B0A14", "#9F1239", "#FB7185", "#FFE4E6", "#FFF1F2"),
        ["violet"] = ("#3B0764", "#A21CAF", "#E879F9", "#FAE8FF", "#FDF4FF"),
        ["amber"] = ("#451A03", "#D97706", "#FBBF24", "#FEF3C7", "#FFFBEB"),
        ["pink"] = ("#500724", "#DB2777", "#F9A8D4", "#FCE7F3", "#FDF2F8"),
        ["slate"] = ("#111827", "#4B5563", "#D1D5DB", "#E5E7EB", "#F9FAFB"),
    };
    static readonly Dictionary<string, string> ThemeNames = new()
    {
        ["green"] = "深绿", ["blue"] = "深蓝", ["purple"] = "紫晶", ["black"] = "墨黑",
        ["orange"] = "暖橙", ["ocean"] = "深海蓝", ["emerald"] = "翡翠绿", ["wine"] = "酒红",
        ["violet"] = "紫罗兰", ["amber"] = "金黄", ["pink"] = "粉红", ["slate"] = "石墨灰",
    };
    // 主题页选中标记：选中色块加深色描边框 + 「当前主题」文字（描边厚度 XAML 预留 3，切换不跳动）
    void MarkTheme(string id)
    {
        foreach (var child in ThemeGrid.Children)
            if (child is Button b)
                b.BorderBrush = new SolidColorBrush((string)b.Tag == id
                    ? (Color)ColorConverter.ConvertFromString("#111827") : Colors.Transparent);
        ThemeCurrent.Text = "当前主题：" + (ThemeNames.TryGetValue(id, out var n) ? n : id);
    }
    // 渐变方向 8 个 + 形式四种（Han 2026-12-22）：方向为浅色→深色流向，默认上→下（浅上深下）
    string _themeId = "green", _gradDir = "down", _gradForm = "linear";
    double _navAlpha = 100; // 导航栏背景透明度 %（Han 2026-12-22：设置里可调，默认不透明）
    static readonly Dictionary<string, (string, double, double, double, double)> GradDirs = new()
    {
        ["down"] = ("上→下", 0.5, 0, 0.5, 1), ["up"] = ("下→上", 0.5, 1, 0.5, 0),
        ["right"] = ("左→右", 0, 0.5, 1, 0.5), ["left"] = ("右→左", 1, 0.5, 0, 0.5),
        ["dr"] = ("左上→右下", 0, 0, 1, 1), ["dl"] = ("右上→左下", 1, 0, 0, 1),
        ["ur"] = ("左下→右上", 0, 1, 1, 0), ["ul"] = ("右下→左上", 1, 1, 0, 0),
    };
    static readonly Dictionary<string, string> GradForms = new()
    {
        ["linear"] = "线性渐变", ["radial"] = "径向渐变", ["diagonal"] = "对角渐变", ["band"] = "双色带渐变",
    };
    // 按当前方向+形式生成导航栏画刷：Item2 浅色、Item1 深色
    Brush MakeNavBrush((string, string, string, string, string) t)
    {
        Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        var light = C(t.Item2); var dark = C(t.Item1);
        var d = GradDirs.TryGetValue(_gradDir, out var v) ? v : GradDirs["down"];
        if (_gradForm == "radial")
        {
            // 径向：方向决定中心位置（起点向中心收拢），中心浅色向外扩散到深色
            var center = new Point(0.5 + (d.Item2 - 0.5) * 0.7, 0.5 + (d.Item3 - 0.5) * 0.7);
            var rb = new RadialGradientBrush { Center = center, GradientOrigin = center, RadiusX = 1.1, RadiusY = 0.85 };
            rb.GradientStops.Add(new GradientStop(light, 0));
            rb.GradientStops.Add(new GradientStop(dark, 1));
            rb.Opacity = Math.Clamp(_navAlpha, 0, 100) / 100; // 只透背景，文字图标不受影响
            return rb;
        }
        var dir = d;
        if (_gradForm == "diagonal")
        {
            // 对角：正向转成同走向的斜向，斜向保持不变
            var key = _gradDir switch { "down" => "dr", "up" => "ul", "right" => "dr", "left" => "dl", _ => _gradDir };
            dir = GradDirs[key];
        }
        var lb = new LinearGradientBrush { StartPoint = new Point(dir.Item2, dir.Item3), EndPoint = new Point(dir.Item4, dir.Item5) };
        lb.GradientStops.Add(new GradientStop(light, 0));
        if (_gradForm == "band") lb.GradientStops.Add(new GradientStop(dark, 0.5)); // 双色带：浅→深→浅三段
        lb.GradientStops.Add(new GradientStop(_gradForm == "band" ? light : dark, 1));
        lb.Opacity = Math.Clamp(_navAlpha, 0, 100) / 100; // 只透背景，文字图标不受影响
        return lb;
    }
    void MarkGradient()
    {
        void Mark(UniformGrid grid, string cur)
        {
            foreach (var child in grid.Children)
                if (child is Button b)
                {
                    bool sel = (string)b.Tag == cur;
                    b.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(sel ? "#3730A3" : "#FFFFFF"));
                    b.Foreground = new SolidColorBrush(sel ? Colors.White : (Color)ColorConverter.ConvertFromString("#3730A3"));
                }
        }
        Mark(GradDirGrid, _gradDir);
        Mark(GradFormGrid, _gradForm);
        GradCurrent.Text = "当前渐变：" + GradDirs[_gradDir].Item1 + " · " + GradForms[_gradForm];
    }
    void ApplyGradient()
    {
        if (Themes.TryGetValue(_themeId, out var t))
            Application.Current.Resources["NavBrush"] = MakeNavBrush(t);
        MarkGradient();
    }
// 极简风格图标（Han 2026-12-22）：单色线条/简约符号替代彩色 emoji，颜色跟随主题强调色
    static readonly Dictionary<string, string> MinimalIcons = new()
    {
        ["home"] = "⌂", ["bookset"] = "▣", ["voucher"] = "✎", ["ledger"] = "▤",
        ["report"] = "◔", ["invoice"] = "▭", ["subject"] = "◈", ["close"] = "◉",
        ["users"] = "◍", ["logs"] = "☰", ["chat"] = "✉", ["settings"] = "⚙",
        ["theme"] = "◑", ["help"] = "?", ["assets"] = "▦", ["cashier"] = "▥", ["aux"] = "◧",
    };
    readonly Dictionary<string, string> _defaultIcons = new();
    bool _applyingMinimalIcon;
    void ApplyMinimalIcon(bool on)
    {
        _applyingMinimalIcon = true;
        MinimalIconCheck.IsChecked = on;
        _applyingMinimalIcon = false;
        foreach (var child in NavPanel.Children)
        {
            if (child is not RadioButton rb || rb.Content is not StackPanel sp || sp.Children.Count == 0) continue;
            if (sp.Children[0] is not TextBlock icon) continue;
            var tag = (string)rb.Tag;
            if (!_defaultIcons.ContainsKey(tag)) _defaultIcons[tag] = icon.Text;
            if (on && MinimalIcons.TryGetValue(tag, out var sym))
            {
                icon.Text = sym;
                icon.FontSize = 18;
                icon.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            }
            else
            {
                icon.Text = _defaultIcons[tag];
                icon.FontSize = 16;
                icon.ClearValue(TextBlock.ForegroundProperty);
            }
        }
    }
    void OnMinimalIconToggle(object sender, RoutedEventArgs e)
    {
        if (!_ready || _applyingMinimalIcon) return;
        bool on = MinimalIconCheck.IsChecked == true;
        ApplyMinimalIcon(on);
        ExecLocal("INSERT INTO meta(k,v) VALUES('minimalicon',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", on ? "1" : "0"));
    }
    void OnGradDir(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || !GradDirs.ContainsKey((string)b.Tag)) return;
        _gradDir = (string)b.Tag;
        ApplyGradient();
        ExecLocal("INSERT INTO meta(k,v) VALUES('graddir',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", _gradDir));
    }
    void OnGradForm(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || !GradForms.ContainsKey((string)b.Tag)) return;
        _gradForm = (string)b.Tag;
        ApplyGradient();
        ExecLocal("INSERT INTO meta(k,v) VALUES('gradform',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", _gradForm));
    }
    void ApplyTheme(string id, bool resetBg = true)
    {
        if (!Themes.TryGetValue(id, out var t)) return;
        _themeId = id;
        Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        var res = Application.Current.Resources;
        // 导航栏渐变：按所选方向+形式生成（默认上→下线性，浅色在上、深色在底）
        res["NavBrush"] = MakeNavBrush(t);

        res["LoginBgBrush"] = new LinearGradientBrush(C(t.Item1), C(t.Item2), 65);
        res["AccentBrush"] = new SolidColorBrush(C(t.Item3));
        // 点选主题恢复主题背景（Han 2026-12-22：自定义背景与 12 主题并存）；启动恢复时不覆盖已保存的自定义背景
        if (resetBg) { _bgMode = "theme"; SaveBg(); }
        res["MainBgBrush"] = _bgMode == "theme"
            ? new LinearGradientBrush(C(t.Item4), C(t.Item5), 65)
            : MakeCustomBgBrush();
        MarkTheme(id);
        MarkGradient();
        MarkBg();
        ExecLocal("INSERT INTO meta(k,v) VALUES('theme',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", id));
    }
    // 自定义背景色（Han 2026-12-22）：纯色或渐变起止两色覆盖页面主区背景，本机保存重启恢复
    string _bgMode = "theme", _bgStart = "#D9F2E3", _bgEnd = "#F4FAF6"; // theme/solid/gradient
    Brush MakeCustomBgBrush()
    {
        Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        return _bgMode == "gradient"
            ? new LinearGradientBrush(C(_bgStart), C(_bgEnd), 65)
            : new SolidColorBrush(C(_bgStart));
    }
    void SaveBg()
    {
        ExecLocal("INSERT INTO meta(k,v) VALUES('bgmode',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", _bgMode));
        ExecLocal("INSERT INTO meta(k,v) VALUES('bgstart',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", _bgStart));
        ExecLocal("INSERT INTO meta(k,v) VALUES('bgend',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", _bgEnd));
    }
    static bool TryParseHex(string? s, out string hex)
    {
        hex = "";
        s = (s ?? "").Trim().TrimStart('#');
        if (s.Length == 3) s = string.Concat(s.Select(ch => new string(ch, 2))); // #RGB 展开
        if (s.Length != 6 || !s.All(Uri.IsHexDigit)) return false;
        hex = "#" + s.ToUpperInvariant();
        return true;
    }
    static double Luminance(string hex)
    {
        var c = (Color)ColorConverter.ConvertFromString(hex);
        return (0.299 * c.R + 0.587 * c.G + 0.114 * c.B) / 255.0;
    }
    void MarkBg()
    {
        foreach (var child in BgModeGrid.Children)
            if (child is Button b)
            {
                bool sel = (string)b.Tag == _bgMode;
                b.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(sel ? "#3730A3" : "#FFFFFF"));
                b.Foreground = new SolidColorBrush(sel ? Colors.White : (Color)ColorConverter.ConvertFromString("#3730A3"));
            }
        BgStartHex.Text = _bgStart; BgEndHex.Text = _bgEnd;
        BgStartSwatch.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_bgStart));
        BgEndSwatch.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(_bgEnd));
        BgCurrent.Text = _bgMode switch
        {
            "solid" => $"当前背景：自定义纯色 {_bgStart}",
            "gradient" => $"当前背景：自定义渐变 {_bgStart} → {_bgEnd}",
            _ => "当前背景：主题背景（" + (ThemeNames.TryGetValue(_themeId, out var n) ? n : _themeId) + "）",
        };
        bool dark = _bgMode != "theme" &&
            (Luminance(_bgStart) < 0.35 || (_bgMode == "gradient" && Luminance(_bgEnd) < 0.35));
        BgWarn.Visibility = dark ? Visibility.Visible : Visibility.Collapsed;
        if (dark) BgWarn.Text = "⚠ 背景色较深，卡片外的文字可能看不清，建议改选浅色背景。";
    }
    void ApplyCustomBg()
    {
        Application.Current.Resources["MainBgBrush"] = MakeCustomBgBrush(); // 预览卡绑定同一资源，同步呈现
        SaveBg();
        MarkBg();
    }
    void OnBgMode(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        _bgMode = (string)b.Tag;
        ApplyCustomBg();
    }
    void OnBgStartApply(object sender, RoutedEventArgs e)
    {
        if (!TryParseHex(BgStartHex.Text, out var hex))
        { MessageBox.Show("起始色格式不对，请填十六进制颜色，如 #D9F2E3。", "自定义背景色"); return; }
        _bgStart = hex;
        if (_bgMode == "theme") _bgMode = "solid";
        ApplyCustomBg();
    }
    void OnBgEndApply(object sender, RoutedEventArgs e)
    {
        if (!TryParseHex(BgEndHex.Text, out var hex))
        { MessageBox.Show("结束色格式不对，请填十六进制颜色，如 #F4FAF6。", "自定义背景色"); return; }
        _bgEnd = hex;
        _bgMode = "gradient";
        ApplyCustomBg();
    }
    void OnBgPalette(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b || !TryParseHex((string)b.Tag, out var hex)) return;
        if (BgTargetEnd.IsChecked == true) { _bgEnd = hex; _bgMode = "gradient"; }
        else { _bgStart = hex; if (_bgMode == "theme") _bgMode = "solid"; }
        ApplyCustomBg();
    }
    void OnBgRestoreTheme(object sender, RoutedEventArgs e)
    {
        _bgMode = "theme";
        SaveBg();
        if (Themes.TryGetValue(_themeId, out var t))
        {
            Color C(string h) => (Color)ColorConverter.ConvertFromString(h);
            Application.Current.Resources["MainBgBrush"] = new LinearGradientBrush(C(t.Item4), C(t.Item5), 65);
        }
        MarkBg();
    }
    // meta 空值安全读取：v 为 NULL 时旧写法 ContainsKey((string)null) 会抛异常拖垮启动
    string? MetaStr(string k)
    {
        var r = QueryLocal("SELECT v FROM meta WHERE k=$k", ("$k", k));
        return r.Count > 0 ? r[0]["v"] as string : null;
    }
    void ApplySavedTheme()
    {
        if (MetaStr("graddir") is string gd && GradDirs.ContainsKey(gd)) _gradDir = gd;
        if (MetaStr("gradform") is string gf && GradForms.ContainsKey(gf)) _gradForm = gf;
        if (double.TryParse(MetaStr("navalpha"), out var nav)) { _navAlpha = Math.Clamp(nav, 0, 100); NavAlphaSlider.Value = _navAlpha; NavAlphaVal.Text = $"{(int)_navAlpha}%"; }
        // 自定义背景色恢复（先读再应用主题，启动不覆盖已保存的自定义背景）
        if (MetaStr("bgmode") is "solid" or "gradient") _bgMode = MetaStr("bgmode")!;
        if (TryParseHex(MetaStr("bgstart"), out var bsh)) _bgStart = bsh;
        if (TryParseHex(MetaStr("bgend"), out var beh)) _bgEnd = beh;
        if (MetaStr("theme") is string th && Themes.ContainsKey(th)) ApplyTheme(th, resetBg: false);
        else { MarkTheme("green"); ApplyGradient(); if (_bgMode != "theme") ApplyCustomBg(); else MarkBg(); }
        if (double.TryParse(MetaStr("alpha"), out var av)) { AlphaSlider.Value = Math.Clamp(av, 30, 100); SetAlpha(av); }
        ApplyNavDivider(MetaStr("navdivider") != "0");
        ApplyMinimalIcon(MetaStr("minimalicon") == "1");
    }
    void OnTheme(object sender, RoutedEventArgs e) { if (sender is Button b) ApplyTheme((string)b.Tag); }
    // 导航分割线开关（Han 2026-12-22：设置里可关闭；偏好与主题同存本地 meta 表，默认显示）
    bool _applyingNavDivider;
    void ApplyNavDivider(bool show)
    {
        _applyingNavDivider = true;
        NavDividerCheck.IsChecked = show;
        _applyingNavDivider = false;
        foreach (var child in NavPanel.Children)
            if (child is Border) ((Border)child).Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }
    void OnNavDividerToggle(object sender, RoutedEventArgs e)
    {
        if (!_ready || _applyingNavDivider) return;
        bool show = NavDividerCheck.IsChecked == true;
        ApplyNavDivider(show);
        ExecLocal("INSERT INTO meta(k,v) VALUES('navdivider',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", show ? "1" : "0"));
    }
    void SetAlpha(double v)
    {
        byte alpha = (byte)Math.Round(255 * Math.Clamp(v, 30, 100) / 100);
        Application.Current.Resources["CardBg"] = new SolidColorBrush(Color.FromArgb(alpha, 255, 255, 255));
        AlphaVal.Text = $"{(int)v}%";
        ExecLocal("INSERT INTO meta(k,v) VALUES('alpha',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", ((int)v).ToString()));
    }
    void OnAlpha(object sender, RoutedPropertyChangedEventArgs<double> e) { if (_ready && IsLoaded) SetAlpha(e.NewValue); }
    void OnAlphaReset(object sender, RoutedEventArgs e) { AlphaSlider.Value = 100; SetAlpha(100); }
    // 导航栏背景透明度（Han 2026-12-22）：0–100%，只透渐变背景画刷，文字图标清晰；本机保存重启恢复
    void SetNavAlpha(double v)
    {
        _navAlpha = Math.Clamp(v, 0, 100);
        NavAlphaVal.Text = $"{(int)_navAlpha}%";
        ApplyGradient(); // 按当前主题/方向/形式重建 NavBrush 并带上透明度
        ExecLocal("INSERT INTO meta(k,v) VALUES('navalpha',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", ((int)_navAlpha).ToString()));
    }
    void OnNavAlpha(object sender, RoutedPropertyChangedEventArgs<double> e) { if (_ready && IsLoaded) SetNavAlpha(e.NewValue); }
    void OnNavAlphaReset(object sender, RoutedEventArgs e) { NavAlphaSlider.Value = 100; SetNavAlpha(100); }
    // ---------- 缓存数据备份（Han 2026-12-22：登录弹窗提示，可跳过；参照 HTML 版缓存文件设置） ----------
    // 配置存 %AppData%\XiazhangPro\cache-backup.ini（dir=备份文件夹 / prompt=1提示0不再提示 / last=最近备份时间）
    static string CacheBackupCfgPath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XiazhangPro", "cache-backup.ini");
    Dictionary<string, string> LoadCacheBackupCfg()
    {
        var d = new Dictionary<string, string>();
        try
        {
            if (System.IO.File.Exists(CacheBackupCfgPath))
                foreach (var line in System.IO.File.ReadAllLines(CacheBackupCfgPath))
                { int i = line.IndexOf('='); if (i > 0) d[line[..i].Trim()] = line[(i + 1)..].Trim(); }
        }
        catch { }
        return d;
    }
    void SaveCacheBackupCfg(Dictionary<string, string> d)
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(CacheBackupCfgPath)!);
            System.IO.File.WriteAllLines(CacheBackupCfgPath, d.Select(kv => kv.Key + "=" + kv.Value));
        }
        catch { }
    }
    string CacheBackupDir() => LoadCacheBackupCfg().TryGetValue("dir", out var v) ? v : "";
    bool CacheBackupPromptOn() => !LoadCacheBackupCfg().TryGetValue("prompt", out var v) || v != "0";

    // 把本地缓存库一致性快照到备份文件夹（VACUUM INTO，连 WAL 里未落盘的数据一起），保留最近 10 份
    bool DoCacheBackup(out string msg)
    {
        msg = "";
        if (_backingUp) { msg = "备份进行中"; return false; }
        string dir = CacheBackupDir();
        if (string.IsNullOrWhiteSpace(dir)) { msg = "尚未设置备份文件夹"; return false; }
        _backingUp = true;
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            string name = $"xiazhang-cache-{DateTime.Now:yyyyMMdd-HHmmss}.db";
            string dest = System.IO.Path.Combine(dir, name);
            if (System.IO.File.Exists(dest))
                dest = System.IO.Path.Combine(dir, $"xiazhang-cache-{DateTime.Now:yyyyMMdd-HHmmss-fff}.db");
            using (var c = OpenLocal())
            using (var cmd = c.CreateCommand())
            { cmd.CommandText = "VACUUM INTO '" + dest.Replace("'", "''") + "'"; cmd.ExecuteNonQuery(); }
            // 清理旧备份，只删本程序生成的 xiazhang-cache-*.db，保留最近 10 份
            foreach (var f in System.IO.Directory.GetFiles(dir, "xiazhang-cache-*.db")
                         .OrderByDescending(f => f).Skip(10))
                try { System.IO.File.Delete(f); } catch { }
            var cfg = LoadCacheBackupCfg(); cfg["last"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"); SaveCacheBackupCfg(cfg);
            msg = dest;
            return true;
        }
        catch (Exception ex) { msg = ex.Message; return false; }
        finally { _backingUp = false; }
    }
    void AutoCacheBackup() // 每次同步成功后自动备份（已设置文件夹才执行，失败不打扰，只在同步状态里提示）
    {
        if (string.IsNullOrWhiteSpace(CacheBackupDir())) return;
        if (!DoCacheBackup(out var msg)) SyncText.Text += $"（缓存自动备份失败：{msg}）";
        RefreshCacheBackupUi();
    }
    bool PickCacheBackupFolder() // 选文件夹 → 保存 → 立即备份一份；取消返回 false
    {
        var dlg = new OpenFolderDialog
        {
            Title = "选择缓存数据备份文件夹（建议选网盘同步文件夹，可自动同步到云端）",
            Multiselect = false
        };
        string cur = CacheBackupDir();
        if (!string.IsNullOrWhiteSpace(cur) && System.IO.Directory.Exists(cur)) dlg.InitialDirectory = cur;
        if (dlg.ShowDialog() != true) return false;
        var cfg = LoadCacheBackupCfg();
        cfg["dir"] = dlg.FolderName; cfg["prompt"] = "0"; // 已设置，不再弹窗
        SaveCacheBackupCfg(cfg);
        bool ok = DoCacheBackup(out var msg);
        MessageBox.Show(ok ? $"缓存数据已备份到：\n{msg}\n\n之后每次同步完成会自动备份一份（保留最近 10 份）。"
                           : $"备份文件夹已保存：{dlg.FolderName}\n但首次备份失败：{msg}\n请检查文件夹是否可写，之后可在「设置 → 缓存数据备份」里重试。",
            "缓存数据备份", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        RefreshCacheBackupUi();
        return true;
    }
    void MaybeShowCacheBackupPrompt() // 登录进入主界面后：未设置且未永久跳过 → 弹窗（本次运行只弹一次）
    {
        if (_backupPromptShown) return;
        if (!string.IsNullOrWhiteSpace(CacheBackupDir()) || !CacheBackupPromptOn()) return;
        _backupPromptShown = true;
        var body = new StackPanel();
        body.Children.Add(new TextBlock
        {
            Text = "缓存数据备份设置", FontSize = 19, FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#1E3A8A")), Margin = new Thickness(0, 0, 0, 12)
        });
        body.Children.Add(new TextBlock
        {
            Text = "本机缓存数据（离线记账、本地账套缓存）可以自动备份到你指定的文件夹，建议选择网盘同步文件夹（如百度网盘、微云的同步目录），备份文件会随网盘自动同步到云端，换电脑或重装也不怕丢。\n\n设置后每次同步完成会自动备份一份（保留最近 10 份）。也可以先跳过，之后在「设置 → 缓存数据备份」里再设置。",
            FontSize = 14, TextWrapping = TextWrapping.Wrap, LineHeight = 22,
            Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#334155"))
        });
        var btns = new WrapPanel { Margin = new Thickness(0, 18, 0, 0) };
        var win = new Window
        {
            Title = "缓存数据备份设置", Width = 540, SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
            Background = Application.Current.Resources["MainBgBrush"] as Brush ?? Brushes.White
        };
        Button MkBtn(string text, bool primary, Action onClick)
        {
            var b = new Button { Content = text, Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(16, 9, 16, 9) };
            if (primary)
            {
                b.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#DCFCE7"));
                b.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#166534"));
            }
            b.Click += (_, _) => onClick();
            return b;
        }
        btns.Children.Add(MkBtn("选择备份文件夹", true, () => { if (PickCacheBackupFolder()) win.Close(); }));
        btns.Children.Add(MkBtn("已设置，跳过", false, () =>
        {
            var cfg = LoadCacheBackupCfg(); cfg["prompt"] = "0"; SaveCacheBackupCfg(cfg); // 永久不再弹窗
            RefreshCacheBackupUi(); win.Close();
        }));
        btns.Children.Add(MkBtn("本次跳过", false, () => win.Close())); // 下次登录再提示
        body.Children.Add(btns);
        win.Content = new Border
        {
            Background = Brushes.White, CornerRadius = new CornerRadius(16),
            Margin = new Thickness(14), Padding = new Thickness(20), Child = body,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.12, Color = Colors.Black }
        };
        win.ShowDialog();
    }
    void RefreshCacheBackupUi() // 设置页「缓存数据备份」卡片刷新
    {
        if (CacheBackupInfo == null) return;
        var cfg = LoadCacheBackupCfg();
        string dir = cfg.TryGetValue("dir", out var d) ? d : "";
        string last = cfg.TryGetValue("last", out var l) ? l : "尚未备份";
        CacheBackupInfo.Text = string.IsNullOrWhiteSpace(dir)
            ? "尚未设置备份文件夹。设置后每次同步完成会自动把本机缓存数据备份一份到该文件夹（保留最近 10 份），建议选网盘同步文件夹实现自动同步到云端。"
            : $"备份文件夹：{dir}\n最近备份：{last}（每次同步完成自动备份，保留最近 10 份）";
        _loadingBackupUi = true;
        CacheBackupPromptCheck.IsChecked = CacheBackupPromptOn() && string.IsNullOrWhiteSpace(dir);
        _loadingBackupUi = false;
    }
    void OnCacheBackupPick(object sender, RoutedEventArgs e) => PickCacheBackupFolder();
    void OnCacheBackupNow(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CacheBackupDir())) { PickCacheBackupFolder(); return; }
        bool ok = DoCacheBackup(out var msg);
        MessageBox.Show(ok ? $"缓存数据已备份到：\n{msg}" : $"备份失败：{msg}\n请检查备份文件夹是否可写，或重新选择文件夹。",
            "缓存数据备份", MessageBoxButton.OK, ok ? MessageBoxImage.Information : MessageBoxImage.Warning);
        RefreshCacheBackupUi();
    }
    void OnCacheBackupPromptToggle(object sender, RoutedEventArgs e)
    {
        if (!_ready || _loadingBackupUi) return;
        var cfg = LoadCacheBackupCfg();
        cfg["prompt"] = CacheBackupPromptCheck.IsChecked == true ? "1" : "0";
        SaveCacheBackupCfg(cfg);
        RefreshCacheBackupUi();
    }
    // ---------- v0.3.4 功能补全（Han 2026-12-22：全部做成真功能，可做账使用） ----------
    static readonly (string code, string name, string dir)[] DefSubjects =
    {
        ("1001","库存现金","借"),("1002","银行存款","借"),("1122","应收账款","借"),("1221","其他应收款","借"),
        ("1405","库存商品","借"),("1601","固定资产","借"),("1602","累计折旧","贷"),("2001","短期借款","贷"),
        ("2202","应付账款","贷"),("2211","应付职工薪酬","贷"),("2221","应交税费","贷"),("3001","实收资本","贷"),
        ("3103","本年利润","贷"),("3104","利润分配","贷"),("4001","生产成本","借"),("5001","主营业务收入","贷"),
        ("5051","其他业务收入","贷"),("5401","主营业务成本","借"),("5402","其他业务成本","借"),("5601","销售费用","借"),
        ("5602","管理费用","借"),("5603","财务费用","借"),("5711","营业外支出","借"),("5801","所得税费用","借")
    };
    void SeedSubjects(string bookId)
    {
        var changes = new List<object>();
        foreach (var (code, name, dir) in DefSubjects)
        {
            if (QueryLocal("SELECT id FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", bookId), ("$c", code)).Count > 0) continue;
            var id = Guid.NewGuid().ToString("N");
            ExecLocal("INSERT INTO cache_subjects(id,book_id,code,name,direction,opening,version,deleted) VALUES($id,$b,$c,$n,$d,0,1,0)",
                ("$id", id), ("$b", bookId), ("$c", code), ("$n", name), ("$d", dir));
            changes.Add(Chg("subjects", new() { ["id"] = id, ["book_id"] = bookId, ["code"] = code, ["name"] = name, ["direction"] = dir, ["opening"] = "0" }));
        }
        QueueMany(changes);
    }
    void ApplyPermGating()
    {
        if (BtnAudit != null) BtnAudit.IsEnabled = Can("vouchers", "audit");
        if (BtnCloseMonth != null) BtnCloseMonth.IsEnabled = Can("close", "edit");
        if (BtnReopenMonth != null) BtnReopenMonth.IsEnabled = _isAdmin || Can("close", "delete");
        if (BtnBsExcel != null) BtnBsExcel.IsEnabled = Can("export", "view") || Can("reports", "view");
        if (BtnPlExcel != null) BtnPlExcel.IsEnabled = Can("export", "view") || Can("reports", "view");
        if (BtnSaveAsset != null) BtnSaveAsset.IsEnabled = Can("assets", "add") || Can("assets", "edit");
        if (BtnDepreciate != null) BtnDepreciate.IsEnabled = Can("assets", "edit") || Can("assets", "add");
        if (BtnDisposeAsset != null) BtnDisposeAsset.IsEnabled = Can("assets", "edit");
        if (BtnImportStatement != null) BtnImportStatement.IsEnabled = Can("cashier", "add") || Can("cashier", "edit");
        if (BtnImportVouchers != null) BtnImportVouchers.IsEnabled = Can("vouchers", "add") || Can("vouchers", "edit");
        if (BtnImportEInvoice != null) BtnImportEInvoice.IsEnabled = Can("invoices", "add") || Can("invoices", "edit");
        if (BtnGenVouchers != null) BtnGenVouchers.IsEnabled = Can("cashier", "edit") || Can("vouchers", "add");
        if (BtnAddStatement != null) BtnAddStatement.IsEnabled = Can("cashier", "add") || Can("cashier", "edit");
        if (BtnReconcile != null) BtnReconcile.IsEnabled = Can("cashier", "edit");
        if (BtnSaveAux != null) BtnSaveAux.IsEnabled = Can("aux", "add") || Can("aux", "edit");
    }
    // ----- 报表：资产负债表（会小企01）/ 利润表（会小企02） -----
    (List<string[]> rows, double assets, double liabEq) BuildBs(string book)
    {
        var bals = SubjectBalances(book, _curMonth);
        var rows = new List<string[]>();
        double assets = 0, liab = 0, equity = 0, pl = 0;
        foreach (var kv in bals.OrderBy(k => k.Key))
        {
            double bal = kv.Value.bal;
            if (Math.Abs(bal) < 0.005) continue;
            char c = kv.Key[0];
            if (c == '1' || c == '4') { assets += bal; rows.Add(new[] { "资产", kv.Key + " " + kv.Value.name, Money(bal) }); }
            else if (c == '2') { liab += -bal; rows.Add(new[] { "负债", kv.Key + " " + kv.Value.name, Money(-bal) }); }
            else if (c == '3') { equity += -bal; rows.Add(new[] { "所有者权益", kv.Key + " " + kv.Value.name, Money(-bal) }); }
            else if (c == '5') pl += -bal;
        }
        if (Math.Abs(pl) >= 0.005) { equity += pl; rows.Add(new[] { "所有者权益", "未结转损益（本年利润）", Money(pl) }); }
        rows.Add(new[] { "合计", "资产总计", Money(assets) });
        rows.Add(new[] { "合计", "负债合计", Money(liab) });
        rows.Add(new[] { "合计", "所有者权益合计", Money(equity) });
        rows.Add(new[] { "合计", "负债和所有者权益总计", Money(liab + equity) });
        rows.Add(new[] { "校验", Math.Abs(assets - liab - equity) < 0.01 ? "资产 = 负债 + 权益 ✓ 平衡" : "差额（请查期初/凭证）", Money(assets - liab - equity) });
        return (rows, assets, liab + equity);
    }
    double PlAct(string book, string prefix, bool ytd)
    {
        string from = ytd ? _curMonth[..4] + "-01" : _curMonth;
        var r = QueryLocal("SELECT COALESCE(SUM(l.debit-l.credit),0) AS s FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND v.ym>=$f AND v.ym<=$m AND l.subject_code LIKE $p",
            ("$b", book), ("$f", from), ("$m", _curMonth), ("$p", prefix + "%"));
        return Convert.ToDouble(r[0]["s"] ?? 0);
    }
    List<string[]> BuildPl(string book)
    {
        (double rev, double cost, double sell, double admin, double fin, double nonop, double tax) Calc(bool ytd)
        {
            double rev = -(PlAct(book, "5001", ytd) + PlAct(book, "5051", ytd));
            double cost = PlAct(book, "5401", ytd) + PlAct(book, "5402", ytd);
            return (rev, cost, PlAct(book, "5601", ytd), PlAct(book, "5602", ytd), PlAct(book, "5603", ytd), PlAct(book, "5711", ytd), PlAct(book, "5801", ytd));
        }
        var m = Calc(false); var y = Calc(true);
        double opM = m.rev - m.cost - m.sell - m.admin - m.fin, opY = y.rev - y.cost - y.sell - y.admin - y.fin;
        double pfM = opM - m.nonop, pfY = opY - y.nonop;
        return new List<string[]>
        {
            new[] { "一、营业收入", Money(m.rev), Money(y.rev) },
            new[] { "减：营业成本", Money(m.cost), Money(y.cost) },
            new[] { "销售费用", Money(m.sell), Money(y.sell) },
            new[] { "管理费用", Money(m.admin), Money(y.admin) },
            new[] { "财务费用", Money(m.fin), Money(y.fin) },
            new[] { "二、营业利润", Money(opM), Money(opY) },
            new[] { "减：营业外支出", Money(m.nonop), Money(y.nonop) },
            new[] { "三、利润总额", Money(pfM), Money(pfY) },
            new[] { "减：所得税费用", Money(m.tax), Money(y.tax) },
            new[] { "四、净利润", Money(pfM - m.tax), Money(pfY - y.tax) },
        };
    }
    void RefreshReports(string book)
    {
        if (BsGrid == null || PlGrid == null) return;
        var bs = BuildBs(book);
        BsGrid.ItemsSource = bs.rows.Select(r => new { 类别 = r[0], 项目 = r[1], 期末余额 = r[2] }).ToList();
        PlGrid.ItemsSource = BuildPl(book).Select(r => new { 项目 = r[0], 本月金额 = r[1], 本年累计 = r[2] }).ToList();
        var bn = QueryLocal("SELECT company FROM cache_books WHERE id=$id", ("$id", book));
        ReportTitle.Text = $"财务报表（{(bn.Count > 0 ? bn[0]["company"] : "未选账套")} · {_curMonth}）";
    }
    void ExportExcel(string title, string[] headers, List<string[]> rows)
    {
        var dlg = new SaveFileDialog { FileName = title + ".xls", Filter = "Excel 文件 (*.xls)|*.xls" };
        if (dlg.ShowDialog() != true) return;
        var sb = new StringBuilder();
        sb.Append("<html><head><meta charset=utf-8></head><body><h3>").Append(title).Append("</h3><table border=1><tr>");
        foreach (var h in headers) sb.Append("<th>").Append(h).Append("</th>");
        sb.Append("</tr>");
        foreach (var r in rows)
        {
            sb.Append("<tr>");
            foreach (var c in r) sb.Append("<td>").Append((c ?? "").Replace("<", "&lt;")).Append("</td>");
            sb.Append("</tr>");
        }
        sb.Append("</table></body></html>");
        System.IO.File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        MessageBox.Show("已导出（Excel 可直接打开）：" + dlg.FileName);
    }
    void OnExportBsExcel(object sender, RoutedEventArgs e) => ExportExcel("资产负债表-会小企01-" + _curMonth, new[] { "类别", "项目", "期末余额" }, BuildBs(CurBook()).rows);
    void OnExportPlExcel(object sender, RoutedEventArgs e) => ExportExcel("利润表-会小企02-" + _curMonth, new[] { "项目", "本月金额", "本年累计" }, BuildPl(CurBook()));
    void OnExportBsCsv(object sender, RoutedEventArgs e) => ExportCsv("资产负债表-" + _curMonth, new[] { "类别", "项目", "期末余额" }, BuildBs(CurBook()).rows);
    void OnExportPlCsv(object sender, RoutedEventArgs e) => ExportCsv("利润表-" + _curMonth, new[] { "项目", "本月金额", "本年累计" }, BuildPl(CurBook()));
    void OnPrintReport(object sender, RoutedEventArgs e)
    {
        var dlg = new System.Windows.Controls.PrintDialog();
        if (dlg.ShowDialog() != true) return;
        var doc = new System.Windows.Documents.FlowDocument { PageWidth = dlg.PrintableAreaWidth, PageHeight = dlg.PrintableAreaHeight, PagePadding = new Thickness(40) };
        void AddTable(string title, string[] headers, List<string[]> rows)
        {
            doc.Blocks.Add(new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(title)) { FontSize = 18, FontWeight = FontWeights.Bold });
            var table = new System.Windows.Documents.Table();
            foreach (var _ in headers) table.Columns.Add(new System.Windows.Documents.TableColumn());
            var group = new System.Windows.Documents.TableRowGroup();
            var head = new System.Windows.Documents.TableRow();
            foreach (var h in headers) head.Cells.Add(new System.Windows.Documents.TableCell(new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(h)) { FontWeight = FontWeights.Bold }));
            group.Rows.Add(head);
            foreach (var r in rows)
            {
                var tr = new System.Windows.Documents.TableRow();
                foreach (var c in r) tr.Cells.Add(new System.Windows.Documents.TableCell(new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(c ?? ""))));
                group.Rows.Add(tr);
            }
            table.RowGroups.Add(group);
            doc.Blocks.Add(table);
        }
        AddTable("资产负债表（会小企01表）" + _curMonth, new[] { "类别", "项目", "期末余额" }, BuildBs(CurBook()).rows);
        AddTable("利润表（会小企02表）" + _curMonth, new[] { "项目", "本月金额", "本年累计" }, BuildPl(CurBook()));
        dlg.PrintDocument(((System.Windows.Documents.IDocumentPaginatorSource)doc).DocumentPaginator, "夏种财务报表");
    }
    // ----- 期末结账/反结账 -----
    void RefreshCloseStatus(string book)
    {
        if (CloseStatus == null) return;
        var locked = QueryLocal("SELECT ym, closed_by FROM cache_periods WHERE book_id=$b AND locked=1 AND deleted=0 ORDER BY ym", ("$b", book));
        bool cur = locked.Any(r => (string?)r["ym"] == _curMonth);
        CloseStatus.Text = $"当前账套 {_curMonth}：" + (cur ? "已结账锁定 🔒" : "未结账") +
            "；已结账月份：" + (locked.Count == 0 ? "无" : string.Join("、", locked.Select(r => r["ym"])));
        CloseStatus.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString(cur ? "#B91C1C" : "#166534"));
    }
    async Task PeriodApi(string path, string confirmText)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("结账/反结账需联网（服务器权威操作）"); return; }
        if (MessageBox.Show(confirmText, "期末结账", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + path) { Content = JsonContent.Create(new { book_id = book, ym = _curMonth }) };
            req.Headers.Add("X-Token", _token);
            var d = JsonDocument.Parse(await (await _http.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;
            MessageBox.Show(d.GetProperty("ok").GetBoolean()
                ? (path.Contains("close") ? _curMonth + " 结账完成" + (d.TryGetProperty("transfer", out var t) && t.GetBoolean() ? "，已生成结转损益凭证" : "（本月无损益发生）") : _curMonth + " 已反结账解锁，结转凭证已删除")
                : "操作失败：" + (d.TryGetProperty("err", out var er) ? er.GetString() : "服务器拒绝"));
            await SyncAsync();
        }
        catch (Exception ex) { MessageBox.Show("操作失败：" + ex.Message); }
    }
    async void OnCloseMonth(object sender, RoutedEventArgs e)
    {
        var book = CurBook();
        long unaud = (long)(QueryLocal("SELECT COUNT(*) AS c FROM cache_vouchers WHERE deleted=0 AND book_id=$b AND ym=$m AND status<>'audited'", ("$b", book), ("$m", _curMonth))[0]["c"] ?? 0L);
        await PeriodApi("/api/periods/close", $"确定对当前账套 {_curMonth} 结转损益并结账？" + (unaud > 0 ? $"\n注意：本月还有 {unaud} 张凭证未审核，未审核凭证不计入结转。" : ""));
    }
    async void OnReopenMonth(object sender, RoutedEventArgs e)
        => await PeriodApi("/api/periods/reopen", $"确定反结账 {_curMonth}？将解锁该期间并删除结转损益凭证。");
    // ----- 导入/导出账套、示例、999、清空 -----
    async void OnImportBook(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("导入账套需联网登录（写入服务器）"); return; }
        var dlg = new OpenFileDialog { Filter = "账套 JSON (*.json)|*.json|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        string text = await System.IO.File.ReadAllTextAsync(dlg.FileName);
        async Task<JsonElement> Post(string mode)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/import/book" + (mode == "" ? "" : "?mode=" + mode))
            { Content = new StringContent(text, Encoding.UTF8, "application/json") };
            req.Headers.Add("X-Token", _token);
            return JsonDocument.Parse(await (await _http.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;
        }
        try
        {
            var d = await Post("");
            if (!d.GetProperty("ok").GetBoolean() && d.TryGetProperty("need_confirm", out var nc) && nc.GetBoolean())
            {
                var ans = MessageBox.Show((d.TryGetProperty("err", out var er) ? er.GetString() : "账套已存在") +
                    "\n\n点「是」改名后导入（公司名后加导入时间）；点「否」跳过重名账套；点「取消」放弃导入。",
                    "导入账套", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
                if (ans == MessageBoxResult.Cancel) return;
                d = await Post(ans == MessageBoxResult.Yes ? "rename" : "skip");
            }
            if (d.GetProperty("ok").GetBoolean())
            {
                MessageBox.Show($"导入成功：账套 {d.GetProperty("books")} 个、科目 {d.GetProperty("subjects")} 个、凭证 {d.GetProperty("vouchers")} 张、发票 {d.GetProperty("invoices")} 张、跳过 {d.GetProperty("skipped")} 个。");
                await SyncAsync();
            }
            else MessageBox.Show("导入失败：" + (d.TryGetProperty("err", out var er2) ? er2.GetString() : "服务器拒绝"));
        }
        catch (Exception ex) { MessageBox.Show("导入失败：" + ex.Message); }
    }
    void OnExportBookJson(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        var b = QueryLocal("SELECT * FROM cache_books WHERE id=$id", ("$id", book))[0];
        var subjects = QueryLocal("SELECT code, name, direction, COALESCE(opening,0) AS opening FROM cache_subjects WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", book))
            .Select(d => new { code = d["code"], name = d["name"], dir = (string?)d["direction"] == "贷" ? "credit" : "debit", opening = Convert.ToDouble(d["opening"] ?? 0) }).ToList();
        var vouchers = QueryLocal("SELECT id, vdate, vno, summary, status FROM cache_vouchers WHERE deleted=0 AND book_id=$b ORDER BY vdate", ("$b", book))
            .Select(v => new
            {
                date = v["vdate"], word = ((string?)v["vno"] ?? "记").Split('-')[0],
                no = int.TryParse(((string?)v["vno"] ?? "").Split('-').LastOrDefault(), out var n) ? n : 0,
                summary = v["summary"], audited = (string?)v["status"] == "audited",
                lines = QueryLocal("SELECT subject_code, debit, credit FROM cache_lines WHERE voucher_id=$v", ("$v", v["id"]))
                    .Select(l => new { code = l["subject_code"], debit = Convert.ToDouble(l["debit"] ?? 0), credit = Convert.ToDouble(l["credit"] ?? 0) }).ToList()
            }).ToList();
        var payload = new
        {
            book = new { company = b["company"], taxNo = b["tax_no"], startYM = b["start_ym"], standard = b["standard"], industry = "" },
            data = new
            {
                company = b["company"], startYM = b["start_ym"], standard = b["standard"], subjects, vouchers,
                invoices = QueryLocal("SELECT kind, inv_date, inv_no, partner_name, amount, tax FROM cache_invoices WHERE deleted=0 AND book_id=$b", ("$b", book))
                    .Select(d => new { kind = d["kind"], date = d["inv_date"], no = d["inv_no"], party = d["partner_name"], amount = Convert.ToDouble(d["amount"] ?? 0), tax = Convert.ToDouble(d["tax"] ?? 0) }).ToList(),
                locked = QueryLocal("SELECT ym FROM cache_periods WHERE book_id=$b AND locked=1 AND deleted=0", ("$b", book)).Select(d => (string)d["ym"]!).ToList()
            }
        };
        var dlg = new SaveFileDialog { FileName = "夏种财务账套备份-" + b["company"] + ".json", Filter = "JSON 文件 (*.json)|*.json" };
        if (dlg.ShowDialog() != true) return;
        System.IO.File.WriteAllText(dlg.FileName, JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(true));
        MessageBox.Show("账套备份已导出：" + dlg.FileName + "\n（与 HTML 版格式互通，可在账套页「导入账套」恢复）");
    }
    void OnLoadSample(object sender, RoutedEventArgs e)
    {
        var exist = QueryLocal("SELECT id FROM cache_books WHERE company='夏种商贸有限公司（示例）' AND deleted=0");
        if (exist.Count > 0) { _selBookId = (string)exist[0]["id"]!; RefreshGrids(); MessageBox.Show("示例账套已存在，已切换到它。"); return; }
        string bookId = Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_books(id,company,tax_no,start_ym,standard,enabled,version,deleted) VALUES($id,'夏种商贸有限公司（示例）','91310000MA1SAMPLE','2026-01','小企业会计准则',1,1,0)", ("$id", bookId));
        var changes = new List<object> { Chg("books", new() { ["id"] = bookId, ["company"] = "夏种商贸有限公司（示例）", ["tax_no"] = "91310000MA1SAMPLE", ["start_ym"] = "2026-01", ["standard"] = "小企业会计准则", ["enabled"] = "1" }) };
        foreach (var (code, name, dir) in DefSubjects)
        {
            var sid = Guid.NewGuid().ToString("N");
            ExecLocal("INSERT INTO cache_subjects(id,book_id,code,name,direction,opening,version,deleted) VALUES($id,$b,$c,$n,$d,0,1,0)", ("$id", sid), ("$b", bookId), ("$c", code), ("$n", name), ("$d", dir));
            changes.Add(Chg("subjects", new() { ["id"] = sid, ["book_id"] = bookId, ["code"] = code, ["name"] = name, ["direction"] = dir, ["opening"] = "0" }));
        }
        var sample = new (string date, string word, string summary, (string code, double dr, double cr)[] lines)[]
        {
            ("2026-01-02","收","股东投入资本金", new[]{("1002",500000d,0d),("3001",0d,500000d)}),
            ("2026-01-03","付","购入库存商品", new[]{("1405",200000d,0d),("2202",0d,200000d)}),
            ("2026-01-05","付","支付货款", new[]{("2202",120000d,0d),("1002",0d,120000d)}),
            ("2026-01-10","记","销售商品", new[]{("1122",226000d,0d),("5001",0d,200000d),("2221",0d,26000d)}),
            ("2026-01-10","转","结转销售成本", new[]{("5401",130000d,0d),("1405",0d,130000d)}),
            ("2026-01-15","收","收到客户货款", new[]{("1002",150000d,0d),("1122",0d,150000d)}),
            ("2026-01-20","付","支付房租", new[]{("5602",8000d,0d),("1002",0d,8000d)}),
            ("2026-01-25","记","计提工资", new[]{("5602",30000d,0d),("2211",0d,30000d)}),
            ("2026-01-28","付","银行手续费", new[]{("5603",200d,0d),("1002",0d,200d)}),
        };
        int no = 0;
        foreach (var v in sample)
        {
            no++;
            var vid = Guid.NewGuid().ToString("N");
            ExecLocal("INSERT INTO cache_vouchers(id,book_id,ym,vno,vdate,summary,status,maker,checker,version,deleted) VALUES($id,$b,'2026-01',$vno,$d,$s,'audited',$m,$m,1,0)",
                ("$id", vid), ("$b", bookId), ("$vno", v.word + "-" + no), ("$d", v.date), ("$s", v.summary), ("$m", _user));
            var lines = v.lines.Select(l => new Dictionary<string, string>
            {
                ["id"] = Guid.NewGuid().ToString("N"), ["subject_code"] = l.code,
                ["subject_name"] = DefSubjects.First(x => x.code == l.code).name,
                ["debit"] = l.dr.ToString(), ["credit"] = l.cr.ToString(), ["summary"] = v.summary
            }).ToArray();
            foreach (var ln in lines)
                ExecLocal("INSERT INTO cache_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary) VALUES($id,$v,$c,$n,$dr,$cr,$s)",
                    ("$id", ln["id"]), ("$v", vid), ("$c", ln["subject_code"]), ("$n", ln["subject_name"]), ("$dr", double.Parse(ln["debit"])), ("$cr", double.Parse(ln["credit"])), ("$s", v.summary));
            changes.Add(Chg("vouchers", new() { ["id"] = vid, ["book_id"] = bookId, ["ym"] = "2026-01", ["vno"] = v.word + "-" + no, ["vdate"] = v.date, ["summary"] = v.summary, ["status"] = "audited", ["maker"] = _user }, lines: lines));
        }
        QueueMany(changes);
        _selBookId = bookId; _curMonth = "2026-01";
        RefreshGrids();
        MessageBox.Show("示例账套已载入（2026-01 共 9 张已审核凭证），可到账簿/报表页查看效果。");
    }
    void OnGen999(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("生成 999 个测试账套（验证大列表搜索分页）？已存在的测试账套不重复生成。", "生成999测试账套", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var changes = new List<object>(); int made = 0;
        for (int i = 1; i <= 999; i++)
        {
            string company = $"测试账套{i:000}有限公司";
            if (QueryLocal("SELECT id FROM cache_books WHERE company=$c AND deleted=0", ("$c", company)).Count > 0) continue;
            string id = Guid.NewGuid().ToString("N");
            string tax = $"91310000MA1TEST{i:000}";
            ExecLocal("INSERT INTO cache_books(id,company,tax_no,start_ym,standard,enabled,version,deleted) VALUES($id,$c,$t,'2026-01','小企业会计准则',1,1,0)", ("$id", id), ("$c", company), ("$t", tax));
            changes.Add(Chg("books", new() { ["id"] = id, ["company"] = company, ["tax_no"] = tax, ["start_ym"] = "2026-01", ["standard"] = "小企业会计准则", ["enabled"] = "1" }));
            made++;
        }
        QueueMany(changes);
        RefreshGrids();
        MessageBox.Show($"已生成 {made} 个测试账套，正在同步到服务器。");
    }
    void OnClear999(object sender, RoutedEventArgs e)
    {
        var tests = QueryLocal("SELECT id, company FROM cache_books WHERE deleted=0 AND company LIKE '测试账套%有限公司'");
        if (tests.Count == 0) { MessageBox.Show("没有测试账套"); return; }
        if (MessageBox.Show($"确定清除 {tests.Count} 个测试账套？删除将同步到服务器。", "清除测试账套", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var changes = new List<object>();
        foreach (var t in tests)
        {
            ExecLocal("UPDATE cache_books SET deleted=1 WHERE id=$id", ("$id", t["id"]));
            changes.Add(Chg("books", new() { ["id"] = (string)t["id"]! }, deleted: true));
        }
        QueueMany(changes);
        RefreshGrids();
        MessageBox.Show($"已清除 {tests.Count} 个测试账套。");
    }
    void OnClearAll(object sender, RoutedEventArgs e)
    {
        if (!_isAdmin) { MessageBox.Show("仅管理员可清空重来"); return; }
        if (MessageBox.Show("清空重来将删除全部账套、科目、凭证、发票、库存、工资数据并同步到服务器（员工账号保留）。\n强烈建议先「整库备份」。确定继续？", "清空重来", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (MessageBox.Show("再次确认：真的清空全部业务数据？此操作不可恢复！", "清空重来", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var changes = new List<object>();
        foreach (var (table, cache) in new[] { ("books", "cache_books"), ("subjects", "cache_subjects"), ("vouchers", "cache_vouchers"), ("invoices", "cache_invoices"), ("ar_ap_docs", "cache_arap"), ("settlements", "cache_settle"), ("stock_moves", "cache_stock"), ("payroll", "cache_payroll"), ("periods", "cache_periods") })
        {
            foreach (var r in QueryLocal($"SELECT id FROM {cache} WHERE deleted=0"))
                changes.Add(Chg(table, new() { ["id"] = (string)r["id"]! }, deleted: true));
            ExecLocal($"UPDATE {cache} SET deleted=1");
        }
        ExecLocal("DELETE FROM cache_lines");
        QueueMany(changes);
        _selBookId = "";
        RefreshGrids();
        MessageBox.Show("已清空全部业务数据，正在同步到服务器。");
    }
    // ----- 员工权限开关 / 数据包 -----
    List<object> PermsFromChecks()
    {
        var list = new List<object>();
        void Add(string m, params string[] acts) { foreach (var a in acts) list.Add(new { Module = m, Action = a }); }
        Add("books", "view"); Add("subjects", "view", "add", "edit");
        Add("vouchers", "view", "add", "edit"); Add("ledger", "view"); Add("reports", "view");
        Add("ar_ap", "view", "add", "edit"); Add("invoices", "view", "add", "edit");
        Add("inventory", "view", "add", "edit"); Add("payroll", "view"); Add("chat", "view", "add"); Add("close", "view");
        if (PermAudit.IsChecked == true) Add("vouchers", "audit");
        if (PermClose.IsChecked == true) Add("close", "edit", "delete");
        if (PermExport.IsChecked == true) Add("export", "view", "add");
        if (PermBooks.IsChecked == true) Add("books", "add", "edit", "delete");
        return list;
    }
    async Task PostUserPerms(string userId)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/users/perms")
        { Content = JsonContent.Create(new { UserId = userId, Perms = PermsFromChecks() }) };
        req.Headers.Add("X-Token", _token);
        await _http.SendAsync(req);
    }
    void OnUserSel(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        int i = UsersGrid.SelectedIndex;
        if (i < 0 || i >= _userIds.Count) return;
        var perms = QueryLocal("SELECT module, action FROM cache_user_perms WHERE user_id=$u", ("$u", _userIds[i]))
            .Select(r => r["module"] + ":" + r["action"]).ToHashSet();
        PermAudit.IsChecked = perms.Contains("vouchers:audit");
        PermClose.IsChecked = perms.Contains("close:edit");
        PermExport.IsChecked = perms.Contains("export:add");
        PermBooks.IsChecked = perms.Contains("books:edit");
    }
    async void OnSaveUserPerms(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("保存权限需联网（管理员操作）"); return; }
        int i = UsersGrid.SelectedIndex;
        if (i < 0 || i >= _userIds.Count) { MessageBox.Show("请先在员工列表选中一名员工"); return; }
        var u = QueryLocal("SELECT username, role_id FROM cache_users WHERE id=$id", ("$id", _userIds[i]));
        if (u.Count > 0 && (string?)u[0]["role_id"] == "role-admin") { MessageBox.Show("管理员拥有全部权限，无需设置开关"); return; }
        try
        {
            await PostUserPerms(_userIds[i]);
            MessageBox.Show($"员工 {u[0]["username"]} 的专属权限已保存，下次登录生效。");
            await SyncAsync();
        }
        catch (Exception ex) { MessageBox.Show("保存失败：" + ex.Message); }
    }
    async void OnExportUsers(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("导出员工数据包需联网登录（仅管理员）"); return; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, _server + "/api/users/export");
            req.Headers.Add("X-Token", _token);
            var text = await (await _http.SendAsync(req)).Content.ReadAsStringAsync();
            var d = JsonDocument.Parse(text).RootElement;
            if (!d.GetProperty("ok").GetBoolean()) { MessageBox.Show("导出失败：仅管理员可导出"); return; }
            var dlg = new SaveFileDialog { FileName = "夏种财务员工数据包.json", Filter = "JSON 文件 (*.json)|*.json" };
            if (dlg.ShowDialog() != true) return;
            await System.IO.File.WriteAllTextAsync(dlg.FileName, text, new UTF8Encoding(true));
            MessageBox.Show("员工数据包已导出：" + dlg.FileName + "\n（含密码加密哈希，请妥善保管；可在另一台服务器「导入员工数据包」恢复账号与权限）");
        }
        catch (Exception ex) { MessageBox.Show("导出失败：" + ex.Message); }
    }
    async void OnImportUsers(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("导入员工需联网登录"); return; }
        var dlg = new OpenFileDialog { Filter = "员工数据包/CSV (*.json;*.csv)|*.json;*.csv|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/users/import")
            { Content = new StringContent(await System.IO.File.ReadAllTextAsync(dlg.FileName), Encoding.UTF8, "text/plain") };
            req.Headers.Add("X-Token", _token);
            var d = JsonDocument.Parse(await (await _http.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;
            MessageBox.Show(d.GetProperty("ok").GetBoolean()
                ? $"导入完成：新建 {d.GetProperty("created")} 人，跳过已存在 {d.GetProperty("skipped")} 人。"
                : "导入失败：" + (d.TryGetProperty("err", out var er) ? er.GetString() : "服务器拒绝"));
            await SyncAsync();
        }
        catch (Exception ex) { MessageBox.Show("导入失败：" + ex.Message); }
    }
    // ----- 聊天与文件传送 -----
    void StartChatTimer()
    {
        _chatTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _chatTimer.Tick -= ChatTick; _chatTimer.Tick += ChatTick;
        _chatTimer.Start();
    }
    async void ChatTick(object? sender, EventArgs e) { if (_curPage == "chat") await RefreshChatAsync(); }
    async void OnChatConnect(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { ChatStatus.Text = "离线模式：联网登录后可聊天/传文件。"; return; }
        StartChatTimer();
        await RefreshChatAsync();
        ChatStatus.Text = $"已连接服务器 {_server}，每 5 秒自动刷新。";
    }
    void OnChatDisconnect(object sender, RoutedEventArgs e)
    {
        _chatTimer?.Stop();
        ChatStatus.Text = "已断开自动刷新（可点「刷新」手动拉取，点「连接」恢复）。";
    }
    async void OnChatRefresh(object sender, RoutedEventArgs e) => await RefreshChatAsync();
    async Task RefreshChatAsync()
    {
        if (string.IsNullOrEmpty(_token)) { ChatStatus.Text = "离线模式：联网登录后可聊天/传文件。"; return; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, _server + "/api/chat/list?since=" + Uri.EscapeDataString(_chatSince));
            req.Headers.Add("X-Token", _token);
            var d = JsonDocument.Parse(await (await _http.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;
            if (!d.GetProperty("ok").GetBoolean()) { ChatStatus.Text = "无聊天权限或拉取失败。"; return; }
            foreach (var m in d.GetProperty("messages").EnumerateArray())
            {
                string created = m.GetProperty("created").GetString() ?? "";
                string local = DateTime.TryParse(created, out var dt) ? dt.ToLocalTime().ToString("MM-dd HH:mm") : created;
                ChatList.Items.Add($"[{local}] {m.GetProperty("sender_name").GetString()}（{m.GetProperty("sender").GetString()}）：{m.GetProperty("text").GetString()}");
                if (string.CompareOrdinal(created, _chatSince) > 0) _chatSince = created;
            }
            if (ChatList.Items.Count > 0) ChatList.ScrollIntoView(ChatList.Items[^1]);
            var files = d.GetProperty("files").EnumerateArray().ToList();
            _chatFileIds = files.Select(f => f.GetProperty("id").GetString() ?? "").ToList();
            ChatFilesGrid.ItemsSource = files.Select(f => new
            {
                文件名 = f.GetProperty("name").GetString(),
                大小KB = Math.Round(f.GetProperty("size").GetInt64() / 1024.0, 1),
                发送者 = f.GetProperty("sender_name").GetString(),
                时间 = DateTime.TryParse(f.GetProperty("created").GetString(), out var fd) ? fd.ToLocalTime().ToString("yyyy-MM-dd HH:mm") : ""
            }).ToList();
        }
        catch (Exception ex) { ChatStatus.Text = "拉取失败：" + ex.Message; }
    }
    async void OnChatSend(object sender, RoutedEventArgs e)
    {
        var text = ChatInput.Text.Trim(); if (text == "") return;
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("发送需联网登录"); return; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/chat/send") { Content = JsonContent.Create(new { text }) };
            req.Headers.Add("X-Token", _token);
            var d = JsonDocument.Parse(await (await _http.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;
            if (d.GetProperty("ok").GetBoolean()) { ChatInput.Text = ""; await RefreshChatAsync(); }
            else MessageBox.Show("发送失败：" + (d.TryGetProperty("err", out var er) ? er.GetString() : "无权限"));
        }
        catch (Exception ex) { MessageBox.Show("发送失败：" + ex.Message); }
    }
    async void OnChatUpload(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("上传需联网登录"); return; }
        var dlg = new OpenFileDialog { Filter = "所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        var fi = new System.IO.FileInfo(dlg.FileName);
        if (fi.Length > 50 * 1024 * 1024) { MessageBox.Show("文件超过 50MB 上限"); return; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/chat/upload")
            { Content = new ByteArrayContent(await System.IO.File.ReadAllBytesAsync(dlg.FileName)) };
            req.Headers.Add("X-Token", _token);
            req.Headers.Add("X-File-Name", Uri.EscapeDataString(fi.Name));
            using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromMinutes(5));
            var d = JsonDocument.Parse(await (await _http.SendAsync(req, cts.Token)).Content.ReadAsStringAsync()).RootElement;
            MessageBox.Show(d.GetProperty("ok").GetBoolean() ? "文件已传送：" + fi.Name : "上传失败：" + (d.TryGetProperty("err", out var er) ? er.GetString() : "服务器拒绝"));
            await RefreshChatAsync();
        }
        catch (Exception ex) { MessageBox.Show("上传失败：" + ex.Message); }
    }
    async void OnChatDownload(object sender, RoutedEventArgs e)
    {
        int i = ChatFilesGrid.SelectedIndex;
        if (i < 0 || i >= _chatFileIds.Count) { MessageBox.Show("请先选中一个文件"); return; }
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("下载需联网登录"); return; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Get, _server + "/api/chat/file?id=" + _chatFileIds[i]);
            req.Headers.Add("X-Token", _token);
            var r = await _http.SendAsync(req);
            if (!r.IsSuccessStatusCode) { MessageBox.Show("下载失败（文件不存在或无权限）"); return; }
            string name = r.Content.Headers.ContentDisposition?.FileNameStar ?? r.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "下载文件";
            var dlg = new SaveFileDialog { FileName = name, Filter = "所有文件 (*.*)|*.*" };
            if (dlg.ShowDialog() != true) return;
            await System.IO.File.WriteAllBytesAsync(dlg.FileName, await r.Content.ReadAsByteArrayAsync());
            MessageBox.Show("已下载：" + dlg.FileName);
        }
        catch (Exception ex) { MessageBox.Show("下载失败：" + ex.Message); }
    }

    // ===== WiFi 连接（设置页，netsh wlan 真连接）=====
    readonly List<(string ssid, int signal, string auth)> _wifiNets = new();
    string _wifiCurrentSsid = "";
    bool _wifiBusy;

    // 异步跑 netsh（chcp 65001 让中文 Windows 输出 UTF-8，避免乱码），不卡界面
    static async Task<(int code, string output)> RunNetshAsync(string args, int timeoutSec = 30)
    {
        var psi = new System.Diagnostics.ProcessStartInfo("cmd.exe", "/c chcp 65001>nul & netsh " + args)
        {
            RedirectStandardOutput = true, RedirectStandardError = true,
            UseShellExecute = false, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        var outTask = p.StandardOutput.ReadToEndAsync();
        var errTask = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } return (-1, "命令超时"); }
        string output = (await outTask) + (await errTask);
        return (p.ExitCode, output.Trim());
    }
    static string WifiNoAdapterReason(string output)
    {
        if (output.Contains("没有无线接口") || output.Contains("no wireless interface", StringComparison.OrdinalIgnoreCase)
            || output.Contains("There is no wireless", StringComparison.OrdinalIgnoreCase))
            return "本机无无线网卡（台式机常见），无法使用 WiFi，请用网线连接。";
        if (output.Contains("服务没有运行") || output.Contains("service is not running", StringComparison.OrdinalIgnoreCase)
            || output.Contains("WLAN AutoConfig"))
            return "Windows 无线服务（WLAN AutoConfig）未运行，请在「服务」里启动它，或检查 WiFi 开关是否打开。";
        return "";
    }
    static string NetshVal(string line) { int i = line.IndexOf(':'); return i >= 0 ? line[(i + 1)..].Trim() : ""; }

    async Task RefreshWifiStatusAsync()
    {
        if (_wifiBusy) return;
        try
        {
            var (_, output) = await RunNetshAsync("wlan show interfaces");
            string noAdapter = WifiNoAdapterReason(output);
            if (noAdapter != "") { WifiStatus.Text = "当前连接：" + noAdapter; _wifiCurrentSsid = ""; WifiDisconnectBtn.IsEnabled = false; return; }
            string ssid = "", signal = "", state = "";
            foreach (var raw in output.Split('\n'))
            {
                string line = raw.Trim();
                if (line.StartsWith("SSID") && !line.StartsWith("BSSID")) ssid = NetshVal(line);
                else if (line.StartsWith("信号") || line.StartsWith("Signal")) signal = NetshVal(line);
                else if (line.StartsWith("状态") || line.StartsWith("State")) state = NetshVal(line);
            }
            bool connected = state.Contains("已连接") || state.Equals("connected", StringComparison.OrdinalIgnoreCase);
            _wifiCurrentSsid = connected ? ssid : "";
            WifiStatus.Text = connected
                ? $"当前连接：{ssid}（信号 {signal}）"
                : "当前连接：未连接 WiFi（点「扫描附近 WiFi」选网络连接）";
            WifiDisconnectBtn.IsEnabled = connected;
        }
        catch (Exception ex) { WifiStatus.Text = "当前连接：读取失败：" + ex.Message; }
    }
    async void OnWifiRefresh(object sender, RoutedEventArgs e) => await RefreshWifiStatusAsync();

    async void OnWifiScan(object sender, RoutedEventArgs e)
    {
        if (_wifiBusy) return;
        _wifiBusy = true; WifiScanBtn.IsEnabled = false; WifiMsg.Text = "正在扫描附近 WiFi…";
        try
        {
            var (_, output) = await RunNetshAsync("wlan show networks mode=bssid", 40);
            string noAdapter = WifiNoAdapterReason(output);
            if (noAdapter != "") { WifiMsg.Text = noAdapter; WifiStatus.Text = "当前连接：" + noAdapter; return; }
            var found = new Dictionary<string, (int signal, string auth)>();
            string curSsid = "", curAuth = "";
            foreach (var raw in output.Split('\n'))
            {
                string line = raw.Trim();
                if (System.Text.RegularExpressions.Regex.IsMatch(line, @"^SSID\s+\d+\s*:"))
                { curSsid = NetshVal(line); curAuth = ""; }
                else if (line.StartsWith("身份验证") || line.StartsWith("Authentication")) curAuth = NetshVal(line);
                else if ((line.StartsWith("信号") || line.StartsWith("Signal")) && curSsid != "")
                {
                    int sig = int.TryParse(NetshVal(line).TrimEnd('%'), out var v) ? v : 0;
                    if (!found.TryGetValue(curSsid, out var old) || sig > old.signal) found[curSsid] = (sig, curAuth);
                }
            }
            _wifiNets.Clear();
            foreach (var kv in found.OrderByDescending(k => k.Value.signal)) _wifiNets.Add((kv.Key, kv.Value.signal, kv.Value.auth));
            WifiList.Items.Clear();
            foreach (var n in _wifiNets)
                WifiList.Items.Add($"{n.ssid}    信号 {n.signal}%    {n.auth}" + (n.ssid == _wifiCurrentSsid ? "    （已连接）" : ""));
            WifiMsg.Text = _wifiNets.Count > 0
                ? $"扫到 {_wifiNets.Count} 个网络，选中一个、输入密码点「连接」。"
                : "没扫到 WiFi 网络：请确认 WiFi 已打开、路由器在附近，再重新扫描。";
        }
        catch (Exception ex) { WifiMsg.Text = "扫描失败：" + ex.Message; }
        finally { _wifiBusy = false; WifiScanBtn.IsEnabled = true; }
    }
    void OnWifiSelect(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        int i = WifiList.SelectedIndex;
        if (i < 0 || i >= _wifiNets.Count) { WifiSelLabel.Text = "未选中网络"; return; }
        var n = _wifiNets[i];
        bool open = n.auth.Contains("开放") || n.auth.Contains("Open", StringComparison.OrdinalIgnoreCase);
        WifiSelLabel.Text = "选中：" + n.ssid + (open ? "（开放网络，无需密码）" : "");
        if (!open) WifiPassBox.Focus();
    }
    static string XmlEsc(string v) => v.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    static string WifiProfileXml(string ssid, string auth, string password)
    {
        bool open = auth.Contains("开放") || auth.Contains("Open", StringComparison.OrdinalIgnoreCase);
        string hex = Convert.ToHexString(Encoding.UTF8.GetBytes(ssid));
        string sec = open
            ? "<authEncryption><authentication>open</authentication><encryption>none</encryption><useOneX>false</useOneX></authEncryption>"
            : $"<authEncryption><authentication>{(auth.Contains("WPA3") ? "WPA3SAE" : "WPA2PSK")}</authentication><encryption>AES</encryption><useOneX>false</useOneX></authEncryption>"
              + $"<sharedKey><keyType>passPhrase</keyType><protected>false</protected><keyMaterial>{XmlEsc(password)}</keyMaterial></sharedKey>";
        return "<?xml version=\"1.0\"?><WLANProfile xmlns=\"http://www.microsoft.com/networking/WLAN/profile/v1\">"
            + $"<name>{XmlEsc(ssid)}</name><SSIDConfig><SSID><hex>{hex}</hex><name>{XmlEsc(ssid)}</name></SSID></SSIDConfig>"
            + "<connectionType>ESS</connectionType><connectionMode>manual</connectionMode>"
            + $"<MSM><security>{sec}</security></MSM></WLANProfile>";
    }
    async void OnWifiConnect(object sender, RoutedEventArgs e)
    {
        if (_wifiBusy) return;
        int i = WifiList.SelectedIndex;
        if (i < 0 || i >= _wifiNets.Count) { WifiMsg.Text = "请先扫描并选中一个 WiFi 网络。"; return; }
        var n = _wifiNets[i];
        string password = WifiPassBox.Password;
        bool open = n.auth.Contains("开放") || n.auth.Contains("Open", StringComparison.OrdinalIgnoreCase);
        if (!open && password.Length == 0 && n.ssid != _wifiCurrentSsid)
        {
            // 没填密码：先试已有保存配置（如以前连过），不行再提示填密码
        }
        _wifiBusy = true; WifiConnectBtn.IsEnabled = false;
        WifiMsg.Text = $"正在连接 {n.ssid}…";
        try
        {
            string safeName = n.ssid.Replace("\"", "'");
            bool needProfile = open || password.Length > 0;
            if (needProfile)
            {
                string tmp = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "xiazhang-wifi-" + Guid.NewGuid().ToString("N") + ".xml");
                try
                {
                    await System.IO.File.WriteAllTextAsync(tmp, WifiProfileXml(n.ssid, n.auth, password), Encoding.UTF8);
                    var (addCode, addOut) = await RunNetshAsync($"wlan add profile filename=\"{tmp}\" user=all");
                    if (addCode != 0 && !addOut.Contains("已添加") && !addOut.Contains("added", StringComparison.OrdinalIgnoreCase))
                    { WifiMsg.Text = "添加 WiFi 配置失败：" + addOut; return; }
                }
                finally { try { System.IO.File.Delete(tmp); } catch { } } // 临时文件含密码，用完即删
            }
            var (code, output) = await RunNetshAsync($"wlan connect name=\"{safeName}\" ssid=\"{safeName}\"");
            if (code != 0 && output.Contains("没有") && password.Length == 0 && !open)
            { WifiMsg.Text = "这个网络没有保存的配置，请在密码框输入 WiFi 密码再点「连接」。"; return; }
            // 轮询确认真的连上（netsh 返回成功不等于已连上，密码错会在这里暴露）
            for (int t = 0; t < 10; t++)
            {
                await Task.Delay(1500);
                var (_, ifOut) = await RunNetshAsync("wlan show interfaces");
                string ssid = "", state = "";
                foreach (var raw in ifOut.Split('\n'))
                {
                    string line = raw.Trim();
                    if (line.StartsWith("SSID") && !line.StartsWith("BSSID")) ssid = NetshVal(line);
                    else if (line.StartsWith("状态") || line.StartsWith("State")) state = NetshVal(line);
                }
                if (ssid == n.ssid && (state.Contains("已连接") || state.Equals("connected", StringComparison.OrdinalIgnoreCase)))
                {
                    WifiPassBox.Password = "";
                    await RefreshWifiStatusAsync();
                    WifiMsg.Text = $"已连接 {n.ssid}。正在测服务器连通…";
                    WifiMsg.Text += " " + await TestServerConnAsync();
                    StartLan(); _ = LanBroadcastAsync(); RefreshLanUi();
                    return;
                }
            }
            WifiMsg.Text = $"连接 {n.ssid} 未成功：多半是密码不对，或信号太弱。请核对密码后重试。";
            await RefreshWifiStatusAsync();
        }
        catch (Exception ex) { WifiMsg.Text = "连接失败：" + ex.Message; }
        finally { _wifiBusy = false; WifiConnectBtn.IsEnabled = true; }
    }
    async void OnWifiDisconnect(object sender, RoutedEventArgs e)
    {
        if (_wifiBusy) return;
        _wifiBusy = true;
        try
        {
            var (code, output) = await RunNetshAsync("wlan disconnect");
            WifiMsg.Text = code == 0 ? "已断开 WiFi 连接。" : "断开失败：" + output;
            await RefreshWifiStatusAsync();
        }
        catch (Exception ex) { WifiMsg.Text = "断开失败：" + ex.Message; }
        finally { _wifiBusy = false; }
    }
    async Task<string> TestServerConnAsync()
    {
        try
        {
            var uri = new Uri(_server);
            int port = uri.Port > 0 ? uri.Port : 8866;
            using var tcp = new System.Net.Sockets.TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(uri.Host, port, cts.Token);
            return $"服务器 {uri.Host}:{port} 连通 ✓，可以登录做账。";
        }
        catch { return $"服务器 {_server} 连不通：请确认连的是公司 WiFi、服务器电脑已开机且服务器程序在运行。"; }
    }
    async void OnWifiTestServer(object sender, RoutedEventArgs e)
    {
        WifiMsg.Text = "正在测服务器连通…";
        WifiMsg.Text = await TestServerConnAsync();
    }

    // ===== 局域网直连（同一 WiFi：UDP 广播发现 + TCP 直连聊天/文件）=====
    const int LanUdpPort = 29866, LanTcpPort = 29867;
    System.Net.Sockets.UdpClient? _lanUdp;
    System.Net.Sockets.TcpListener? _lanListener;
    CancellationTokenSource? _lanCts;
    readonly Dictionary<string, (string account, string name, int port, DateTime seen)> _lanPeers = new();
    List<string> _lanPeerIps = new();
    string MyName()
    {
        try { var me = QueryLocal("SELECT name FROM cache_users WHERE lower(username)=lower($u)", ("$u", _user));
              if (me.Count > 0 && (string?)me[0]["name"] is { Length: > 0 } n) return n; } catch { }
        return _user;
    }
    void StartLan()
    {
        if (_lanCts != null || string.IsNullOrEmpty(_user)) return;
        try
        {
            _lanCts = new CancellationTokenSource();
            _lanUdp = new System.Net.Sockets.UdpClient();
            _lanUdp.Client.SetSocketOption(System.Net.Sockets.SocketOptionLevel.Socket, System.Net.Sockets.SocketOptionName.ReuseAddress, true);
            _lanUdp.Client.Bind(new System.Net.IPEndPoint(System.Net.IPAddress.Any, LanUdpPort));
            _lanUdp.EnableBroadcast = true;
            _lanListener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Any, LanTcpPort);
            _lanListener.Start();
            _ = LanBroadcastLoopAsync(_lanCts.Token);
            _ = LanReceiveLoopAsync(_lanCts.Token);
            _ = LanAcceptLoopAsync(_lanCts.Token);
            _ = LanExpiryLoopAsync(_lanCts.Token);
        }
        catch (Exception ex)
        {
            _lanCts = null;
            Dispatcher.BeginInvoke(new Action(() => LanStatus.Text =
                "局域网直连启动失败：" + ex.Message + "（端口被占用或防火墙拦截时，Windows 防火墙弹窗请点「允许访问」）"));
        }
    }
    void StopLan()
    {
        try { _lanCts?.Cancel(); } catch { }
        try { _lanUdp?.Close(); } catch { }
        try { _lanListener?.Stop(); } catch { }
        _lanCts = null; _lanUdp = null; _lanListener = null;
        lock (_lanPeers) _lanPeers.Clear();
    }
    async Task LanBroadcastAsync()
    {
        if (_lanUdp == null) return;
        string payload = $"XHCWLAN1|{_user}|{MyName().Replace("|", " ")}|{LanTcpPort}";
        byte[] data = Encoding.UTF8.GetBytes(payload);
        try { await _lanUdp.SendAsync(data, data.Length, new System.Net.IPEndPoint(System.Net.IPAddress.Broadcast, LanUdpPort)); } catch { }
    }
    async Task LanBroadcastLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            await LanBroadcastAsync();
            try { await Task.Delay(3000, ct); } catch { break; }
        }
    }
    async Task LanReceiveLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _lanUdp != null)
        {
            try
            {
                var r = await _lanUdp.ReceiveAsync(ct);
                string text = Encoding.UTF8.GetString(r.Buffer);
                var parts = text.Split('|');
                if (parts.Length != 4 || parts[0] != "XHCWLAN1") continue; // 只认本软件协议
                string ip = r.RemoteEndPoint.Address.ToString();
                if (parts[1] == _user && IsLocalIp(ip)) continue; // 忽略自己
                int port = int.TryParse(parts[3], out var p) ? p : LanTcpPort;
                lock (_lanPeers) _lanPeers[ip] = (parts[1], parts[2], port, DateTime.Now);
                Dispatcher.BeginInvoke(new Action(RefreshLanUi));
            }
            catch (OperationCanceledException) { break; }
            catch { if (ct.IsCancellationRequested) break; }
        }
    }
    static bool IsLocalIp(string ip)
    {
        try { return System.Net.Dns.GetHostAddresses(System.Net.Dns.GetHostName()).Any(a => a.ToString() == ip); }
        catch { return false; }
    }
    async Task LanExpiryLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await Task.Delay(4000, ct); } catch { break; }
            Dispatcher.BeginInvoke(new Action(RefreshLanUi));
        }
    }
    void RefreshLanUi()
    {
        string selIp = LanPeerList.SelectedIndex >= 0 && LanPeerList.SelectedIndex < _lanPeerIps.Count
            ? _lanPeerIps[LanPeerList.SelectedIndex] : "";
        List<KeyValuePair<string, (string account, string name, int port, DateTime seen)>> peers;
        lock (_lanPeers)
        {
            foreach (var k in _lanPeers.Where(kv => (DateTime.Now - kv.Value.seen).TotalSeconds > 12).Select(kv => kv.Key).ToList())
                _lanPeers.Remove(k);
            peers = _lanPeers.OrderBy(kv => kv.Value.name).ToList();
        }
        _lanPeerIps = peers.Select(kv => kv.Key).ToList();
        LanPeerList.Items.Clear();
        foreach (var kv in peers) LanPeerList.Items.Add($"{kv.Value.name}（{kv.Value.account}）  {kv.Key}  局域网在线");
        int idx = _lanPeerIps.IndexOf(selIp);
        if (idx >= 0) LanPeerList.SelectedIndex = idx;
        LanStatus.Text = peers.Count > 0
            ? $"局域网在线员工 {peers.Count} 人（同一 WiFi 直连，不经服务器）。选中员工即可发消息/直传文件。"
            : (_wifiCurrentSsid != ""
                ? $"已连 WiFi「{_wifiCurrentSsid}」，暂未发现局域网员工：请确认对方也连同一 WiFi 且已登录打开本软件。"
                : "未发现局域网员工：请先点「去连 WiFi」连上公司 WiFi，对方也要连同一 WiFi 并登录本软件。");
    }
    void OnLanSelect(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        int i = LanPeerList.SelectedIndex;
        LanSelLabel.Text = i >= 0 && i < _lanPeerIps.Count ? "选中：" + LanPeerList.Items[i] : "未选中员工";
    }
    void OnGoWifiSettings(object sender, RoutedEventArgs e) => ShowPage("settings");
    async void OnLanRefresh(object sender, RoutedEventArgs e)
    {
        StartLan();
        await RefreshWifiStatusAsync();
        await LanBroadcastAsync();
        RefreshLanUi();
        LanMsg.Text = "已重新广播发现，稍等几秒列表自动刷新。";
    }
    (string ip, int port, string label)? SelectedPeer()
    {
        int i = LanPeerList.SelectedIndex;
        if (i < 0 || i >= _lanPeerIps.Count) { LanMsg.Text = "请先在局域网在线列表里选中一位员工。"; return null; }
        string ip = _lanPeerIps[i];
        lock (_lanPeers) { if (_lanPeers.TryGetValue(ip, out var p)) return (ip, p.port, $"{p.name}（{p.account}）"); }
        LanMsg.Text = "该员工已离线，请刷新发现。"; return null;
    }
    static string B64(string v) => Convert.ToBase64String(Encoding.UTF8.GetBytes(v));
    static string UnB64(string v) { try { return Encoding.UTF8.GetString(Convert.FromBase64String(v)); } catch { return ""; } }
    async Task<System.Net.Sockets.TcpClient> LanConnectAsync(string ip, int port, int timeoutSec = 5)
    {
        var tcp = new System.Net.Sockets.TcpClient();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        await tcp.ConnectAsync(ip, port, cts.Token);
        return tcp;
    }
    async void OnLanSend(object sender, RoutedEventArgs e)
    {
        var peer = SelectedPeer(); if (peer == null) return;
        string text = LanInput.Text.Trim(); if (text == "") return;
        try
        {
            using var tcp = await LanConnectAsync(peer.Value.ip, peer.Value.port);
            var stream = tcp.GetStream();
            byte[] line = Encoding.UTF8.GetBytes($"XHCW1 MSG {_user} {B64(MyName())} {B64(text)}\n");
            await stream.WriteAsync(line);
            var buf = new byte[64];
            int n = await stream.ReadAsync(buf);
            if (Encoding.UTF8.GetString(buf, 0, n).StartsWith("OK"))
            {
                ChatList.Items.Add($"[局域网直连→{peer.Value.label}] {MyName()}（{_user}）：{text}");
                ChatList.ScrollIntoView(ChatList.Items[^1]);
                LanInput.Text = "";
                LanMsg.Text = "直连消息已送达 " + peer.Value.label;
            }
            else LanMsg.Text = "对方未确认收到，请重试。";
        }
        catch (Exception ex) { LanMsg.Text = "直连发送失败：" + ex.Message + "（确认对方在线、同一 WiFi、防火墙已允许）"; }
    }
    async void OnLanSendFile(object sender, RoutedEventArgs e)
    {
        var peer = SelectedPeer(); if (peer == null) return;
        var dlg = new OpenFileDialog { Title = "选择要直传的文件" };
        if (dlg.ShowDialog() != true) return;
        var fi = new System.IO.FileInfo(dlg.FileName);
        LanProgress.Visibility = Visibility.Visible; LanProgress.Value = 0;
        try
        {
            using var tcp = await LanConnectAsync(peer.Value.ip, peer.Value.port);
            var stream = tcp.GetStream();
            byte[] head = Encoding.UTF8.GetBytes($"XHCW1 FILE {_user} {B64(MyName())} {B64(fi.Name)} {fi.Length}\n");
            await stream.WriteAsync(head);
            LanMsg.Text = $"等待 {peer.Value.label} 确认接收 {fi.Name}…";
            string reply = await ReadLineAsync(stream, 120);
            if (reply != "READY") { LanMsg.Text = "对方拒绝接收或超时未确认。"; return; }
            await using var fs = System.IO.File.OpenRead(fi.FullName);
            var buf = new byte[65536]; long sent = 0; int n;
            while ((n = await fs.ReadAsync(buf)) > 0)
            {
                await stream.WriteAsync(buf.AsMemory(0, n));
                sent += n;
                LanProgress.Value = fi.Length > 0 ? sent * 100.0 / fi.Length : 100;
                LanMsg.Text = $"直传 {fi.Name}：{sent / 1024} / {fi.Length / 1024} KB";
            }
            string done = await ReadLineAsync(stream, 60);
            LanMsg.Text = done == "DONE" ? $"文件 {fi.Name} 已直传给 {peer.Value.label} ✓" : "文件已发送，对方未确认完成。";
            ChatList.Items.Add($"[局域网直连文件→{peer.Value.label}] {fi.Name}（{fi.Length / 1024} KB）");
        }
        catch (Exception ex) { LanMsg.Text = "直传失败：" + ex.Message; }
        finally { LanProgress.Visibility = Visibility.Collapsed; }
    }
    static async Task<string> ReadLineAsync(System.Net.Sockets.NetworkStream stream, int timeoutSec)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSec));
        var bytes = new List<byte>();
        var one = new byte[1];
        while (bytes.Count < 8192)
        {
            int n = await stream.ReadAsync(one.AsMemory(0, 1), cts.Token);
            if (n == 0) break;
            if (one[0] == (byte)'\n') break;
            bytes.Add(one[0]);
        }
        return Encoding.UTF8.GetString(bytes.ToArray()).Trim();
    }
    async Task LanAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested && _lanListener != null)
        {
            try
            {
                var client = await _lanListener.AcceptTcpClientAsync(ct);
                _ = LanHandleClientAsync(client);
            }
            catch (OperationCanceledException) { break; }
            catch { if (ct.IsCancellationRequested) break; }
        }
    }
    async Task LanHandleClientAsync(System.Net.Sockets.TcpClient client)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                string head = await ReadLineAsync(stream, 15);
                var parts = head.Split(' ');
                if (parts.Length < 5 || parts[0] != "XHCW1") return; // 只接受本软件协议
                string fromAccount = parts[2], fromName = UnB64(parts[3]);
                if (parts[1] == "MSG")
                {
                    string text = UnB64(parts[4]);
                    await stream.WriteAsync(Encoding.UTF8.GetBytes("OK\n"));
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        ChatList.Items.Add($"[局域网直连] {fromName}（{fromAccount}）：{text}");
                        ChatList.ScrollIntoView(ChatList.Items[^1]);
                        LanMsg.Text = $"收到 {fromName} 的局域网直连消息。";
                    }));
                }
                else if (parts[1] == "FILE" && parts.Length >= 6)
                {
                    string fileName = System.IO.Path.GetFileName(UnB64(parts[4])); // 防路径穿越，只取文件名
                    long size = long.TryParse(parts[5], out var sz) ? sz : -1;
                    if (fileName == "" || size < 0 || size > 2L * 1024 * 1024 * 1024)
                    { await stream.WriteAsync(Encoding.UTF8.GetBytes("NO\n")); return; }
                    string? savePath = null;
                    await Dispatcher.InvokeAsync(() =>
                    {
                        var ask = MessageBox.Show(
                            $"{fromName}（{fromAccount}）通过局域网直传文件：\n{fileName}（{size / 1024} KB）\n\n接收并保存吗？（不会自动打开）",
                            "局域网文件传送", MessageBoxButton.YesNo, MessageBoxImage.Question);
                        if (ask != MessageBoxResult.Yes) return;
                        string downloads = System.IO.Path.Combine(
                            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
                        var dlg = new SaveFileDialog
                        {
                            FileName = fileName,
                            InitialDirectory = System.IO.Directory.Exists(downloads) ? downloads : "",
                            Filter = "所有文件 (*.*)|*.*"
                        };
                        if (dlg.ShowDialog() == true) savePath = dlg.FileName;
                    });
                    if (savePath == null) { await stream.WriteAsync(Encoding.UTF8.GetBytes("NO\n")); return; }
                    await stream.WriteAsync(Encoding.UTF8.GetBytes("READY\n"));
                    long got = 0;
                    await using (var fs = System.IO.File.Create(savePath))
                    {
                        var buf = new byte[65536];
                        while (got < size)
                        {
                            int n = await stream.ReadAsync(buf.AsMemory(0, (int)Math.Min(buf.Length, size - got)));
                            if (n == 0) break;
                            await fs.WriteAsync(buf.AsMemory(0, n));
                            got += n;
                            double pct = size > 0 ? got * 100.0 / size : 100;
                            Dispatcher.BeginInvoke(new Action(() =>
                            {
                                LanProgress.Visibility = Visibility.Visible; LanProgress.Value = pct;
                                LanMsg.Text = $"接收 {fileName}：{got / 1024} / {size / 1024} KB";
                            }));
                        }
                    }
                    await stream.WriteAsync(Encoding.UTF8.GetBytes(got == size ? "DONE\n" : "ERR\n"));
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        LanProgress.Visibility = Visibility.Collapsed;
                        LanMsg.Text = got == size ? $"已接收文件保存到：{savePath}" : "接收不完整，文件可能损坏。";
                        ChatList.Items.Add($"[局域网直连文件] {fromName}（{fromAccount}）传来 {fileName}，已保存：{savePath}");
                    }));
                }
            }
            catch { /* 对方断开等，静默 */ }
        }
    }

    // ===== 快捷键（参考用友财务软件习惯，v0.3.5）=====
    // 原则：只映射已有真功能；无对应功能的页面不设假键。单键字母不设，打字不误触发；
    // F 功能键与 Ctrl/Alt 组合在输入框聚焦时同样生效（与用友一致）。
    void OnShortcutKey(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
        var mod = System.Windows.Input.Keyboard.Modifiers;
        bool ctrl = (mod & System.Windows.Input.ModifierKeys.Control) != 0;
        bool alt = (mod & System.Windows.Input.ModifierKeys.Alt) != 0;
        var none = new RoutedEventArgs();
        if (_shortcutDialogOpen) return;
        // 自定义快捷键优先（可覆盖内置键，设置时已冲突提示）
        if (TryCustomShortcut(key, mod)) { e.Handled = true; return; }

        // 登录页：Enter 登录
        if (LoginPanel.Visibility == Visibility.Visible)
        {
            if (key == System.Windows.Input.Key.Enter && !ctrl && !alt) { OnLogin(this, none); e.Handled = true; }
            return;
        }

        // Alt+1~9/0 快速切换导航页
        if (alt && !ctrl)
        {
            string[] navPages = { "home", "bookset", "voucher", "ledger", "report", "invoice", "subject", "close", "users", "chat" };
            int idx = key switch
            {
                System.Windows.Input.Key.D1 or System.Windows.Input.Key.NumPad1 => 0,
                System.Windows.Input.Key.D2 or System.Windows.Input.Key.NumPad2 => 1,
                System.Windows.Input.Key.D3 or System.Windows.Input.Key.NumPad3 => 2,
                System.Windows.Input.Key.D4 or System.Windows.Input.Key.NumPad4 => 3,
                System.Windows.Input.Key.D5 or System.Windows.Input.Key.NumPad5 => 4,
                System.Windows.Input.Key.D6 or System.Windows.Input.Key.NumPad6 => 5,
                System.Windows.Input.Key.D7 or System.Windows.Input.Key.NumPad7 => 6,
                System.Windows.Input.Key.D8 or System.Windows.Input.Key.NumPad8 => 7,
                System.Windows.Input.Key.D9 or System.Windows.Input.Key.NumPad9 => 8,
                System.Windows.Input.Key.D0 or System.Windows.Input.Key.NumPad0 => 9,
                _ => -1
            };
            if (idx >= 0) { ShowPage(navPages[idx]); e.Handled = true; }
            return;
        }

        // Ctrl+Enter 保存凭证（凭证页）；Enter：聊天发送 / 凭证录入下一字段
        if (key == System.Windows.Input.Key.Enter)
        {
            if (ctrl && _curPage == "voucher") { OnNewVoucher(this, none); e.Handled = true; return; }
            if (!ctrl && !alt && System.Windows.Input.Keyboard.FocusedElement == ChatInput)
            { OnChatSend(this, none); e.Handled = true; return; }
            if (!ctrl && !alt && _curPage == "voucher" && System.Windows.Input.Keyboard.FocusedElement is TextBox)
            {
                (System.Windows.Input.Keyboard.FocusedElement as UIElement)?.MoveFocus(
                    new System.Windows.Input.TraversalRequest(System.Windows.Input.FocusNavigationDirection.Next));
                e.Handled = true; return;
            }
            return;
        }

        if (ctrl && !alt)
        {
            switch (key)
            {
                case System.Windows.Input.Key.S: if (ShortcutSave()) e.Handled = true; return;
                case System.Windows.Input.Key.N: if (ShortcutNew()) e.Handled = true; return;
                case System.Windows.Input.Key.F: FocusPageSearch(); e.Handled = true; return;
                case System.Windows.Input.Key.P: if (ShortcutPrint()) e.Handled = true; return;
                case System.Windows.Input.Key.E: if (ShortcutExport()) e.Handled = true; return;
                case System.Windows.Input.Key.D: if (ShortcutDelete()) e.Handled = true; return;
                default: return;
            }
        }
        if (alt) return;

        switch (key)
        {
            case System.Windows.Input.Key.F1: ShowPage("help"); e.Handled = true; break;
            case System.Windows.Input.Key.F2: // 新增凭证
                ShowPage("voucher"); VSummaryBox.Focus(); VSummaryBox.SelectAll(); e.Handled = true; break;
            case System.Windows.Input.Key.F3: if (ShortcutSave()) e.Handled = true; break;
            case System.Windows.Input.Key.F4: // 审核选中凭证
                if (_curPage != "voucher") ShowPage("voucher");
                OnAuditVoucher(this, none); e.Handled = true; break;
            case System.Windows.Input.Key.F5: // 同步 + 当前页刷新
                OnSync(this, none);
                if (_curPage == "ledger") OnRefreshBalance(this, none);
                else if (_curPage == "logs") OnRefreshLogs(this, none);
                else if (_curPage == "chat") OnChatRefresh(this, none);
                else if (_curPage == "report") RefreshReports(CurBook());
                else if (_curPage == "bookset") RefreshGrids();
                e.Handled = true; break;
            case System.Windows.Input.Key.F6: FocusPageSearch(); e.Handled = true; break;
            case System.Windows.Input.Key.F7: if (ShortcutPrint()) e.Handled = true; break;
            case System.Windows.Input.Key.F8: if (ShortcutExport()) e.Handled = true; break;
            case System.Windows.Input.Key.Escape:
                if (_curPage == "bookset" && _editBookId != "") OnCancelEditBook(this, none);
                else if (_curPage != "home") ShowPage("home");
                else return;
                e.Handled = true; break;
        }
    }

    // ---------- v0.3.6 三大板块：固定资产 / 出纳管理 / 辅助核算 ----------
    static string ComboText(ComboBox cb) => (cb.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? cb.Text.Trim();
    static double Num(string s) => double.TryParse(s.Trim().TrimEnd('%'), out var v) ? v : 0;
    async Task<JsonElement?> ApiPost(string path, object body)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("此操作需联网登录服务器（服务器权威计算）"); return null; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + path) { Content = JsonContent.Create(body) };
            req.Headers.Add("X-Token", _token);
            var doc = JsonDocument.Parse(await (await _http.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;
            if (!doc.GetProperty("ok").GetBoolean()) { MessageBox.Show(doc.TryGetProperty("err", out var e) ? e.GetString() : "操作失败"); return null; }
            return doc;
        }
        catch (Exception ex) { MessageBox.Show("操作失败：" + ex.Message); return null; }
    }
    // 固定资产
    void RefreshAssets(string cur)
    {
        if (AssetsGrid == null) return;
        if (AssetStartBox.Text.Trim() == "") AssetStartBox.Text = _curMonth;
        var rows = QueryLocal("SELECT * FROM cache_assets WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", cur));
        _assetIds = rows.Select(d => (string)d["id"]!).ToList();
        AssetsGrid.ItemsSource = rows.Select(d =>
        {
            double orig = Convert.ToDouble(d["original"] ?? 0), rate = Convert.ToDouble(d["residual_rate"] ?? 0), yrs = Convert.ToDouble(d["years"] ?? 0), acc = Convert.ToDouble(d["accum_dep"] ?? 0);
            double mon = yrs > 0 ? Math.Round(orig * (1 - rate) / (yrs * 12), 2) : 0;
            return new { 编号 = d["code"], 名称 = d["name"], 类别 = d["category"], 原值 = Money(orig), 残值率 = (rate * 100).ToString("0.##") + "%", 年限 = yrs, 月折旧 = Money(mon), 累计折旧 = Money(acc), 净值 = Money(orig - acc), 启用 = d["start_ym"], 部门 = d["dept"], 状态 = d["status"] };
        }).ToList();
        AssetDeprGrid.ItemsSource = QueryLocal("SELECT a.code, a.name, d.ym, d.amount FROM cache_asset_depr d LEFT JOIN cache_assets a ON a.id=d.asset_id WHERE d.deleted=0 AND d.book_id=$b AND d.ym=$m ORDER BY a.code", ("$b", cur), ("$m", _curMonth))
            .Select(d => new { 编号 = d["code"], 名称 = d["name"], 月份 = d["ym"], 本月折旧 = Money(d["amount"]) }).ToList();
    }
    void OnSaveAsset(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        string code = AssetCodeBox.Text.Trim(), name = AssetNameBox.Text.Trim();
        double orig = Num(AssetOriginalBox.Text), rate = Num(AssetResidualBox.Text) / 100, yrs = Num(AssetYearsBox.Text);
        string start = AssetStartBox.Text.Trim();
        if (code == "" || name == "") { MessageBox.Show("请填资产编号和名称"); return; }
        if (orig <= 0 || yrs <= 0 || rate < 0 || rate >= 1) { MessageBox.Show("原值/年限须大于0，残值率在0~99%之间"); return; }
        if (start.Length != 7) { MessageBox.Show("启用年月格式 yyyy-MM"); return; }
        var exist = QueryLocal("SELECT id, accum_dep FROM cache_assets WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", code));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        double acc = exist.Count > 0 ? Convert.ToDouble(exist[0]["accum_dep"] ?? 0) : 0;
        var f = new Dictionary<string, string> { ["id"] = id, ["book_id"] = book, ["code"] = code, ["name"] = name, ["category"] = ComboText(AssetCatBox), ["original"] = orig.ToString(), ["residual_rate"] = rate.ToString(), ["years"] = yrs.ToString(), ["method"] = ComboText(AssetMethodBox), ["start_ym"] = start, ["dept"] = AssetDeptBox.Text.Trim(), ["status"] = ComboText(AssetStatusBox), ["accum_dep"] = acc.ToString(), ["disposed_ym"] = "", ["disposal_income"] = "0" };
        ExecLocal("INSERT INTO cache_assets(id,book_id,code,name,category,original,residual_rate,years,method,start_ym,dept,status,accum_dep,disposed_ym,disposal_income,version,deleted) VALUES($id,$b,$c,$n,$cat,$o,$r,$y,$m,$s,$dept,$st,$acc,'',0,1,0) ON CONFLICT(id) DO UPDATE SET code=$c,name=$n,category=$cat,original=$o,residual_rate=$r,years=$y,method=$m,start_ym=$s,dept=$dept,status=$st",
            ("$id", id), ("$b", book), ("$c", code), ("$n", name), ("$cat", f["category"]), ("$o", orig), ("$r", rate), ("$y", yrs), ("$m", f["method"]), ("$s", start), ("$dept", f["dept"]), ("$st", f["status"]), ("$acc", acc));
        QueueChange("fixed_assets", f);
        AssetHint.Text = $"资产卡片已保存：{code} {name}，月折旧 {Money(Math.Round(orig * (1 - rate) / (yrs * 12), 2))} 元。";
        RefreshGrids();
    }
    async void OnDepreciateAssets(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        await SyncAsync();
        var doc = await ApiPost("/api/assets/depreciate", new Dictionary<string, string> { ["book_id"] = book, ["ym"] = _curMonth, ["audited"] = AssetAuditedCheck.IsChecked == true ? "1" : "0" });
        if (doc == null) return;
        await SyncAsync();
        int cnt = doc.Value.GetProperty("count").GetInt32(); double total = doc.Value.GetProperty("total").GetDouble();
        AssetHint.Text = cnt > 0 ? $"{_curMonth} 已计提折旧 {cnt} 项，合计 {Money(total)} 元，折旧凭证已生成（{(AssetAuditedCheck.IsChecked == true ? "已审核" : "草稿")}）。" : $"{_curMonth} 无可计提资产（本月已计提过、未启用或已提足）。";
        RefreshGrids();
    }
    async void OnDisposeAsset(object sender, RoutedEventArgs e)
    {
        int sel = AssetsGrid.SelectedIndex;
        if (sel < 0 || sel >= _assetIds.Count) { MessageBox.Show("请先在资产清单选中要处置的资产"); return; }
        double income = Num(AssetIncomeBox.Text);
        if (MessageBox.Show($"确认处置选中资产？处置收入 {Money(income)} 元，将生成清理凭证（借银行存款/累计折旧/营业外支出，贷固定资产/营业外收入）。", "资产处置", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await SyncAsync();
        var doc = await ApiPost("/api/assets/dispose", new Dictionary<string, string> { ["id"] = _assetIds[sel], ["ym"] = _curMonth, ["income"] = income.ToString(), ["audited"] = AssetAuditedCheck.IsChecked == true ? "1" : "0" });
        if (doc == null) return;
        await SyncAsync();
        AssetHint.Text = $"资产已处置：净值 {Money(doc.Value.GetProperty("net").GetDouble())} 元，处置损益 {Money(doc.Value.GetProperty("gain").GetDouble())} 元，清理凭证已生成。";
        RefreshGrids();
    }
    void OnExportAssets(object sender, RoutedEventArgs e)
    {
        var rows = QueryLocal("SELECT * FROM cache_assets WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", CurBook()));
        ExportCsv("固定资产清单", new[] { "编号", "名称", "类别", "原值", "残值率", "年限", "月折旧", "累计折旧", "净值", "启用年月", "部门", "状态" },
            rows.Select(d => { double o = Convert.ToDouble(d["original"] ?? 0), r = Convert.ToDouble(d["residual_rate"] ?? 0), y = Convert.ToDouble(d["years"] ?? 0), a = Convert.ToDouble(d["accum_dep"] ?? 0);
                return new[] { $"{d["code"]}", $"{d["name"]}", $"{d["category"]}", Money(o), (r * 100).ToString("0.##") + "%", $"{y}", Money(y > 0 ? Math.Round(o * (1 - r) / (y * 12), 2) : 0), Money(a), Money(o - a), $"{d["start_ym"]}", $"{d["dept"]}", $"{d["status"]}" }; }));
    }
    void OnExportAssetDepr(object sender, RoutedEventArgs e)
    {
        var rows = QueryLocal("SELECT a.code, a.name, d.ym, d.amount FROM cache_asset_depr d LEFT JOIN cache_assets a ON a.id=d.asset_id WHERE d.deleted=0 AND d.book_id=$b ORDER BY d.ym, a.code", ("$b", CurBook()));
        ExportCsv("折旧汇总表", new[] { "编号", "名称", "月份", "折旧额" }, rows.Select(d => new[] { $"{d["code"]}", $"{d["name"]}", $"{d["ym"]}", Money(d["amount"]) }));
    }
    void OnPrintAssets(object sender, RoutedEventArgs e) => PrintGrid(AssetsGrid, "固定资产清单");
    // 出纳管理
    string CashierSubj() => ComboText(CashierSubjBox).Split(' ')[0];
    List<Dictionary<string, object?>> JournalRows(string cur, string subj) =>
        QueryLocal("SELECT l.id AS line_id, v.vdate, v.vno, v.summary, l.debit, l.credit FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND l.subject_code=$s AND v.ym=$m ORDER BY v.vdate, v.vno", ("$b", cur), ("$s", subj), ("$m", _curMonth));
    void RefreshCashier(string cur)
    {
        if (JournalGrid == null) return;
        string subj = CashierSubj();
        var subjRow = QueryLocal("SELECT direction, COALESCE(opening,0) AS opening FROM cache_subjects WHERE book_id=$b AND code=$s AND deleted=0", ("$b", cur), ("$s", subj));
        double bal = subjRow.Count > 0 ? Convert.ToDouble(subjRow[0]["opening"] ?? 0) * ((string?)subjRow[0]["direction"] == "贷" ? -1 : 1) : 0;
        var before = QueryLocal("SELECT COALESCE(SUM(l.debit-l.credit),0) AS s FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND l.subject_code=$s AND v.ym<$m", ("$b", cur), ("$s", subj), ("$m", _curMonth));
        bal += Convert.ToDouble(before[0]["s"] ?? 0);
        var jrows = new List<object> { new { 日期 = _curMonth + "-01", 字号 = "", 摘要 = "期初余额", 收入 = "", 支出 = "", 余额 = Money(bal) } };
        foreach (var d in JournalRows(cur, subj))
        {
            double dr = Convert.ToDouble(d["debit"] ?? 0), cr = Convert.ToDouble(d["credit"] ?? 0); bal += dr - cr;
            jrows.Add(new { 日期 = $"{d["vdate"]}", 字号 = $"{d["vno"]}", 摘要 = $"{d["summary"]}", 收入 = dr > 0 ? Money(dr) : "", 支出 = cr > 0 ? Money(cr) : "", 余额 = Money(bal) });
        }
        JournalGrid.ItemsSource = jrows;
        StatementGrid.ItemsSource = QueryLocal("SELECT entry_date, summary, income, expense, balance, matched FROM cache_bank_stmt WHERE deleted=0 AND book_id=$b AND subject_code=$s AND substr(entry_date,1,7)=$m ORDER BY entry_date", ("$b", cur), ("$s", subj), ("$m", _curMonth))
            .Select(d => new { 日期 = d["entry_date"], 摘要 = d["summary"], 收入 = Money(d["income"]), 支出 = Money(d["expense"]), 余额 = Money(d["balance"]), 对账 = Convert.ToInt64(d["matched"] ?? 0L) == 1 ? "已勾对✓" : "未达" }).ToList();
    }
    void OnRefreshCashier(object sender, RoutedEventArgs e) { RefreshCashier(CurBook()); CashierHint.Text = "日记账已刷新（按凭证分录自动生成）。"; }
    void OnStatementTemplate(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { FileName = "银行对账单导入模板.csv", Filter = "CSV 文件 (*.csv)|*.csv" };
        if (dlg.ShowDialog() != true) return;
        System.IO.File.WriteAllText(dlg.FileName, "日期,摘要,收入,支出,余额\r\n2026-01-05,收到货款,10000,0,10000\r\n2026-01-08,支付房租,0,3000,7000\r\n", new UTF8Encoding(true));
        MessageBox.Show("模板已保存：" + dlg.FileName + "\n按模板填好后点「导入银行对账单」；各银行导出的 Excel(.xlsx) 流水可直接导入，导入时做列映射即可。");
    }
    async void OnImportStatement(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        var dlg = new OpenFileDialog { Filter = "银行流水/对账单 (*.xlsx;*.csv;*.tsv;*.txt)|*.xlsx;*.csv;*.tsv;*.txt|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        List<string[]> table;
        try { table = DataImport.ReadTable(dlg.FileName); }
        catch (Exception ex) { MessageBox.Show("文件解析失败：" + ex.Message); return; }
        if (table.Count < 2) { MessageBox.Show("文件里没有数据行（第一行应为表头）"); return; }
        var header = table[0];
        var fields = new List<(string, string, bool)> { ("date", "日期", true), ("summary", "摘要", false), ("partner", "对方户名", false),
            ("income", "收入", false), ("expense", "支出", false), ("amount", "金额（正收入负支出）", false), ("balance", "余额", false) };
        var synonyms = new Dictionary<string, string[]> { ["date"] = new[] { "交易日期", "日期", "记账日期" },
            ["summary"] = new[] { "摘要", "交易摘要", "用途", "备注" }, ["partner"] = new[] { "对方户名", "对方名称", "对方账号名称", "对方" },
            ["income"] = new[] { "收入", "贷方发生额", "贷方金额", "存入" }, ["expense"] = new[] { "支出", "借方发生额", "借方金额", "支取" },
            ["amount"] = new[] { "交易金额", "发生额", "金额" }, ["balance"] = new[] { "余额", "账户余额" } };
        var map = ShowColumnMapDialog("导入银行流水 · 列映射", header, fields, synonyms, table.Skip(1).ToList());
        if (map == null) return;
        if (map["income"] < 0 && map["expense"] < 0 && map["amount"] < 0)
        { MessageBox.Show("收入/支出/金额至少对应一列"); return; }
        var rows = new List<object>(); int bad = 0;
        for (int i = 1; i < table.Count; i++)
        {
            var r = table[i];
            string date = DataImport.NormalizeDate(Cell(r, map["date"]));
            if (date == "") { if (r.Any(c => c.Trim() != "")) bad++; continue; }
            double inc = DataImport.ParseAmount(Cell(r, map["income"])), exp = DataImport.ParseAmount(Cell(r, map["expense"]));
            if (map["amount"] >= 0 && inc == 0 && exp == 0)
            {
                double amt = DataImport.ParseAmount(Cell(r, map["amount"]));
                if (amt >= 0) inc = amt; else exp = -amt;
            }
            rows.Add(new { date, summary = Cell(r, map["summary"]), income = Math.Abs(inc), expense = Math.Abs(exp),
                balance = DataImport.ParseAmount(Cell(r, map["balance"])), partner = Cell(r, map["partner"]) });
        }
        if (rows.Count == 0) { MessageBox.Show("没读到有效行（日期列对应是否正确？）"); return; }
        await SyncAsync();
        var doc = await ApiPost("/api/cashier/import", new { bookId = book, subjectCode = CashierSubj(), rows });
        if (doc == null) return;
        int count = doc.Value.GetProperty("count").GetInt32();
        // 导入后自动对账联动
        string reconMsg = "";
        var rec = await ApiPostFull("/api/cashier/reconcile", new Dictionary<string, string> { ["book_id"] = book, ["subject_code"] = CashierSubj(), ["ym"] = _curMonth });
        if (rec != null && rec.Value.GetProperty("ok").GetBoolean())
            reconMsg = $"已自动对账：勾对 {rec.Value.GetProperty("matched").GetInt32()} 条，未达对账单 {rec.Value.GetProperty("unmatched_statement").GetInt32()} 条。可用「流水生成凭证」处理未达流水。";
        await SyncAsync();
        CashierHint.Text = $"银行流水已导入 {count} 条" + (bad > 0 ? $"（{bad} 行日期无效已跳过）" : "") + "。" + reconMsg;
        RefreshGrids();
    }
    void OnAddStatement(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (!DateTime.TryParse(StmtDateBox.Text.Trim(), out var dt)) { MessageBox.Show("日期格式 yyyy-MM-dd"); return; }
        string id = Guid.NewGuid().ToString("N"); string subj = CashierSubj();
        double inc = Num(StmtIncomeBox.Text), exp = Num(StmtExpenseBox.Text), bal = Num(StmtBalanceBox.Text);
        ExecLocal("INSERT INTO cache_bank_stmt(id,book_id,subject_code,entry_date,summary,income,expense,balance,matched,matched_line_id,source,version,deleted) VALUES($id,$b,$s,$d,$sum,$inc,$exp,$bal,0,'','登记',1,0)",
            ("$id", id), ("$b", book), ("$s", subj), ("$d", dt.ToString("yyyy-MM-dd")), ("$sum", StmtSummaryBox.Text.Trim()), ("$inc", inc), ("$exp", exp), ("$bal", bal));
        QueueChange("bank_statements", new() { ["id"] = id, ["book_id"] = book, ["subject_code"] = subj, ["entry_date"] = dt.ToString("yyyy-MM-dd"), ["summary"] = StmtSummaryBox.Text.Trim(), ["income"] = inc.ToString(), ["expense"] = exp.ToString(), ["balance"] = bal.ToString(), ["matched"] = "0", ["matched_line_id"] = "", ["source"] = "登记" });
        CashierHint.Text = "对账单已登记一行。";
        RefreshGrids();
    }
    async void OnReconcile(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        await SyncAsync();
        var doc = await ApiPost("/api/cashier/reconcile", new Dictionary<string, string> { ["book_id"] = book, ["subject_code"] = CashierSubj(), ["ym"] = _curMonth });
        if (doc == null) return;
        await SyncAsync();
        CashierHint.Text = $"自动对账完成：勾对 {doc.Value.GetProperty("matched").GetInt32()} 条，未达对账单 {doc.Value.GetProperty("unmatched_statement").GetInt32()} 条，未达账面 {doc.Value.GetProperty("unmatched_book").GetInt32()} 条。";
        RefreshGrids(); BuildRecon();
    }
    List<string[]> BuildRecon()
    {
        string cur = CurBook(), subj = CashierSubj();
        var subjRow = QueryLocal("SELECT direction, COALESCE(opening,0) AS opening FROM cache_subjects WHERE book_id=$b AND code=$s AND deleted=0", ("$b", cur), ("$s", subj));
        double bookBal = subjRow.Count > 0 ? Convert.ToDouble(subjRow[0]["opening"] ?? 0) * ((string?)subjRow[0]["direction"] == "贷" ? -1 : 1) : 0;
        var sum = QueryLocal("SELECT COALESCE(SUM(l.debit-l.credit),0) AS s FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND l.subject_code=$s AND v.ym<=$m", ("$b", cur), ("$s", subj), ("$m", _curMonth));
        bookBal = Math.Round(bookBal + Convert.ToDouble(sum[0]["s"] ?? 0), 2);
        var last = QueryLocal("SELECT balance FROM cache_bank_stmt WHERE deleted=0 AND book_id=$b AND subject_code=$s AND substr(entry_date,1,7)<=$m ORDER BY entry_date DESC, version DESC LIMIT 1", ("$b", cur), ("$s", subj), ("$m", _curMonth));
        double stmtBal = last.Count > 0 ? Convert.ToDouble(last[0]["balance"] ?? 0) : 0;
        var unBook = QueryLocal("SELECT v.vdate, v.vno, v.summary, l.debit, l.credit FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND l.subject_code=$s AND v.ym=$m AND l.id NOT IN (SELECT matched_line_id FROM cache_bank_stmt WHERE matched=1 AND matched_line_id<>'') ORDER BY v.vdate", ("$b", cur), ("$s", subj), ("$m", _curMonth));
        var unStmt = QueryLocal("SELECT entry_date, summary, income, expense FROM cache_bank_stmt WHERE deleted=0 AND book_id=$b AND subject_code=$s AND matched=0 AND substr(entry_date,1,7)=$m ORDER BY entry_date", ("$b", cur), ("$s", subj), ("$m", _curMonth));
        double adjBook = Math.Round(bookBal + unStmt.Sum(r => Convert.ToDouble(r["income"] ?? 0) - Convert.ToDouble(r["expense"] ?? 0)), 2);
        double adjStmt = Math.Round(stmtBal + unBook.Sum(r => Convert.ToDouble(r["debit"] ?? 0) - Convert.ToDouble(r["credit"] ?? 0)), 2);
        var rows = new List<string[]> { new[] { "账面余额", "", "", Money(bookBal) } };
        foreach (var r in unStmt) rows.Add(new[] { "加/减：银行已收付企业未入账", $"{r["entry_date"]} {r["summary"]}", Money(Convert.ToDouble(r["income"] ?? 0) - Convert.ToDouble(r["expense"] ?? 0)), "" });
        rows.Add(new[] { "调节后账面余额", "", "", Money(adjBook) });
        rows.Add(new[] { "对账单余额", "", "", Money(stmtBal) });
        foreach (var r in unBook) rows.Add(new[] { "加/减：企业已收付银行未入账", $"{r["vdate"]} {r["vno"]} {r["summary"]}", Money(Convert.ToDouble(r["debit"] ?? 0) - Convert.ToDouble(r["credit"] ?? 0)), "" });
        rows.Add(new[] { "调节后对账单余额", "", "", Money(adjStmt) });
        rows.Add(new[] { "校验", Math.Abs(adjBook - adjStmt) < 0.01 ? "调节后相符 ✓" : "调节后不符，请查未达账项", "", Money(adjBook - adjStmt) });
        ReconGrid.ItemsSource = rows.Select(r => new { 项目 = r[0], 明细 = r[1], 金额 = r[2], 余额 = r[3] }).ToList();
        return rows;
    }
    void OnReconciliation(object sender, RoutedEventArgs e) { BuildRecon(); CashierHint.Text = "余额调节表已生成（未达账项见表内明细）。"; }
    void OnExportRecon(object sender, RoutedEventArgs e) => ExportCsv("银行存款余额调节表", new[] { "项目", "明细", "金额", "余额" }, BuildRecon());
    void OnPrintJournal(object sender, RoutedEventArgs e) => PrintGrid(JournalGrid, "日记账 " + _curMonth);
    // 辅助核算
    (string cat, string itemId) AuxOf(string book, string subjectCode, string auxName)
    {
        if (auxName == "") return ("", "");
        var s = QueryLocal("SELECT COALESCE(aux_category,'') AS ac FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", subjectCode));
        string cat = s.Count > 0 ? (string?)s[0]["ac"] ?? "" : "";
        if (cat == "") cat = "部门";
        var it = QueryLocal("SELECT id FROM cache_aux_items WHERE book_id=$b AND category=$cat AND name=$n AND deleted=0", ("$b", book), ("$cat", cat), ("$n", auxName));
        return (cat, it.Count > 0 ? (string)it[0]["id"]! : "");
    }
    void RefreshAux(string cur)
    {
        if (AuxItemsGrid == null) return;
        var rows = QueryLocal("SELECT * FROM cache_aux_items WHERE deleted=0 AND book_id=$b ORDER BY category, code", ("$b", cur));
        _auxIds = rows.Select(d => (string)d["id"]!).ToList();
        AuxItemsGrid.ItemsSource = rows.Select(d => new { 类别 = d["category"], 编码 = d["code"], 名称 = d["name"] }).ToList();
        RefreshAuxBalance(cur);
    }
    List<string[]> AuxBalanceRows(string cur)
    {
        string cat = ComboText(AuxQueryCatBox); if (cat == "全部") cat = "";
        return QueryLocal("SELECT COALESCE(l.aux_category,'') AS category, l.aux_item_name AS item, l.subject_code, l.subject_name, SUM(l.debit) AS dr, SUM(l.credit) AS cr FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND v.ym<=$m AND COALESCE(l.aux_item_name,'')<>'' AND ($c='' OR l.aux_category=$c) GROUP BY l.aux_category, l.aux_item_name, l.subject_code ORDER BY l.aux_category, l.aux_item_name, l.subject_code", ("$b", cur), ("$m", _curMonth), ("$c", cat))
            .Select(d => new[] { $"{d["category"]}", $"{d["item"]}", $"{d["subject_code"]} {d["subject_name"]}", Money(d["dr"]), Money(d["cr"]), Money(Convert.ToDouble(d["dr"] ?? 0) - Convert.ToDouble(d["cr"] ?? 0)) }).ToList();
    }
    void RefreshAuxBalance(string cur)
    {
        if (AuxBalanceGrid == null) return;
        AuxBalanceGrid.ItemsSource = AuxBalanceRows(cur).Select(r => new { 类别 = r[0], 辅助项 = r[1], 科目 = r[2], 借方合计 = r[3], 贷方合计 = r[4], 余额 = r[5] }).ToList();
    }
    void OnSaveAuxItem(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        string cat = ComboText(AuxCatBox), code = AuxCodeBox.Text.Trim(), name = AuxNameBox.Text.Trim();
        if (code == "" || name == "") { MessageBox.Show("请填辅助项编码和名称"); return; }
        var exist = QueryLocal("SELECT id FROM cache_aux_items WHERE book_id=$b AND category=$cat AND code=$c AND deleted=0", ("$b", book), ("$cat", cat), ("$c", code));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_aux_items(id,book_id,category,code,name,version,deleted) VALUES($id,$b,$cat,$c,$n,1,0) ON CONFLICT(id) DO UPDATE SET category=$cat,code=$c,name=$n",
            ("$id", id), ("$b", book), ("$cat", cat), ("$c", code), ("$n", name));
        QueueChange("aux_items", new() { ["id"] = id, ["book_id"] = book, ["category"] = cat, ["code"] = code, ["name"] = name });
        AuxHint.Text = $"辅助项已保存：{cat} {code} {name}。到「科目」页给科目挂「{cat}」，录凭证时填辅助项名称即可。";
        RefreshGrids();
    }
    void OnDeleteAuxItem(object sender, RoutedEventArgs e)
    {
        int sel = AuxItemsGrid.SelectedIndex;
        if (sel < 0 || sel >= _auxIds.Count) { MessageBox.Show("请先在档案列表选中要删除的辅助项"); return; }
        if (!Can("aux", "delete") && !_isAdmin) { MessageBox.Show("无辅助核算删除权限"); return; }
        string id = _auxIds[sel];
        var row = QueryLocal("SELECT book_id, category, code, name FROM cache_aux_items WHERE id=$id", ("$id", id));
        ExecLocal("UPDATE cache_aux_items SET deleted=1 WHERE id=$id", ("$id", id));
        if (row.Count > 0) QueueChange("aux_items", new() { ["id"] = id, ["book_id"] = $"{row[0]["book_id"]}", ["category"] = $"{row[0]["category"]}", ["code"] = $"{row[0]["code"]}", ["name"] = $"{row[0]["name"]}" }, deleted: true);
        AuxHint.Text = "辅助项已删除（历史凭证上的辅助项名称保留）。";
        RefreshGrids();
    }
    void OnRefreshAuxBalance(object sender, RoutedEventArgs e) { RefreshAuxBalance(CurBook()); AuxHint.Text = "辅助余额已刷新（截至顶栏所选月份）。"; }
    void OnExportAuxBalance(object sender, RoutedEventArgs e) => ExportCsv("辅助余额表", new[] { "类别", "辅助项", "科目", "借方合计", "贷方合计", "余额" }, AuxBalanceRows(CurBook()));
    void OnPrintAuxBalance(object sender, RoutedEventArgs e) => PrintGrid(AuxBalanceGrid, "辅助余额表");

    // F3 / Ctrl+S：保存（按当前页映射已有保存动作；无保存动作的页返回 false 不设假键）
    bool ShortcutSave()
    {
        var none = new RoutedEventArgs();
        switch (_curPage)
        {
            case "voucher": OnNewVoucher(this, none); return true;
            case "bookset": OnNewBook(this, none); return true;
            case "subject": OnNewSubject(this, none); return true;
            case "invoice": OnNewInvoice(this, none); return true;
            case "users": OnCreateUser(this, none); return true;
            case "arap": OnNewArap(this, none); return true;
            case "stock": OnNewStock(this, none); return true;
            case "payroll": OnNewPayroll(this, none); return true;
            case "assets": OnSaveAsset(this, none); return true;
            case "cashier": OnAddStatement(this, none); return true;
            case "aux": OnSaveAuxItem(this, none); return true;
            default: return false;
        }
    }

    // Ctrl+N：新建（清空当前页录入框并聚焦首字段；账套页取消编辑回到新建）
    bool ShortcutNew()
    {
        switch (_curPage)
        {
            case "voucher":
                VSummaryBox.Text = ""; VDebitBox.Text = ""; VCreditBox.Text = ""; VAmountBox.Text = "";
                ShowPage("voucher"); VSummaryBox.Focus(); return true;
            case "bookset":
                OnCancelEditBook(this, new RoutedEventArgs()); BookNameBox.Focus(); return true;
            case "subject": case "invoice": case "users": case "arap": case "stock": case "payroll": case "assets": case "cashier": case "aux":
                ClearPageInputs(); FocusPageSearch(); return true;
            default: return false;
        }
    }

    // F8 / Ctrl+E：导出（按当前页映射已有导出动作）
    bool ShortcutExport()
    {
        var none = new RoutedEventArgs();
        switch (_curPage)
        {
            case "voucher": OnExportVouchers(this, none); return true;
            case "ledger": OnExportBalance(this, none); return true;
            case "report": OnExportBsExcel(this, none); return true;
            case "invoice": OnExportInvoices(this, none); return true;
            case "users": OnExportUsers(this, none); return true;
            case "bookset": OnExportBookJson(this, none); return true;
            case "assets": OnExportAssets(this, none); return true;
            case "cashier": OnExportRecon(this, none); return true;
            case "aux": OnExportAuxBalance(this, none); return true;
            default: return false;
        }
    }

    // F7 / Ctrl+P：打印（报表页打印双表；其余列表页打印当前表格）
    bool ShortcutPrint()
    {
        var none = new RoutedEventArgs();
        switch (_curPage)
        {
            case "report": OnPrintReport(this, none); return true;
            case "voucher": PrintGrid(VouchersGrid, "凭证列表 " + _curMonth); return true;
            case "ledger": PrintGrid(BalanceGrid, "科目余额表 " + _curMonth); return true;
            case "bookset": PrintGrid(BooksGrid, "账套列表"); return true;
            case "invoice": PrintGrid(InvGrid, "发票台账"); return true;
            case "subject": PrintGrid(SubjectsGrid, "科目表"); return true;
            case "users": PrintGrid(UsersGrid, "员工列表"); return true;
            case "logs": PrintGrid(LogsGrid, "操作日志"); return true;
            case "arap": PrintGrid(ArapGrid, "应收应付"); return true;
            case "stock": PrintGrid(StockGrid, "库存"); return true;
            case "payroll": PrintGrid(PayrollGrid, "工资表 " + _curMonth); return true;
            case "chat": PrintGrid(ChatFilesGrid, "聊天文件列表"); return true;
            case "assets": PrintGrid(AssetsGrid, "固定资产清单"); return true;
            case "cashier": PrintGrid(JournalGrid, "日记账 " + _curMonth); return true;
            case "aux": PrintGrid(AuxBalanceGrid, "辅助余额表"); return true;
            default: return false;
        }
    }

    void PrintGrid(DataGrid grid, string title)
    {
        var items = grid.ItemsSource as System.Collections.IEnumerable;
        var rows = new List<object>();
        if (items != null) foreach (var it in items) if (it != null) rows.Add(it);
        if (rows.Count == 0) { MessageBox.Show("当前表格无数据可打印。"); return; }
        var props = rows[0].GetType().GetProperties();
        var dlg = new PrintDialog();
        if (dlg.ShowDialog() != true) return;
        var doc = new System.Windows.Documents.FlowDocument
        { PageWidth = dlg.PrintableAreaWidth, PageHeight = dlg.PrintableAreaHeight, PagePadding = new Thickness(40) };
        doc.Blocks.Add(new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(title))
        { FontSize = 18, FontWeight = FontWeights.Bold });
        var table = new System.Windows.Documents.Table();
        foreach (var _ in props) table.Columns.Add(new System.Windows.Documents.TableColumn());
        var group = new System.Windows.Documents.TableRowGroup();
        var head = new System.Windows.Documents.TableRow();
        foreach (var p in props)
            head.Cells.Add(new System.Windows.Documents.TableCell(
                new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(p.Name)) { FontWeight = FontWeights.Bold }));
        group.Rows.Add(head);
        foreach (var r in rows)
        {
            var tr = new System.Windows.Documents.TableRow();
            foreach (var p in props)
                tr.Cells.Add(new System.Windows.Documents.TableCell(
                    new System.Windows.Documents.Paragraph(new System.Windows.Documents.Run(p.GetValue(r)?.ToString() ?? ""))));
            group.Rows.Add(tr);
        }
        table.RowGroups.Add(group);
        doc.Blocks.Add(table);
        dlg.PrintDocument(((System.Windows.Documents.IDocumentPaginatorSource)doc).DocumentPaginator, title);
    }

    // Ctrl+D：删除选中（仅账套页有删除选中账套的真功能，带原有二次确认）
    bool ShortcutDelete()
    {
        if (_curPage != "bookset") return false;
        var item = BooksGrid.SelectedItem;
        if (item == null) { MessageBox.Show("请先在账套列表选中要删除的账套。"); return true; }
        var id = item.GetType().GetProperty("Id")?.GetValue(item)?.ToString() ?? "";
        if (id == "") return false;
        OnDeleteBook(new Button { Tag = id }, new RoutedEventArgs());
        return true;
    }

    // F6 / Ctrl+F：聚焦当前页查询/首录入框
    void FocusPageSearch()
    {
        TextBox? box = _curPage switch
        {
            "bookset" => BookKeyBox,
            "voucher" => VSummaryBox,
            "subject" => SubjCodeBox,
            "invoice" => InvNoBox,
            "users" => NewUserBox,
            "chat" => ChatInput,
            _ => FirstTextBox(PageEl(_curPage))
        };
        box?.Focus(); box?.SelectAll();
    }

    TextBox? FirstTextBox(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox tb && tb.Visibility == Visibility.Visible) return tb;
            var found = FirstTextBox(child);
            if (found != null) return found;
        }
        return null;
    }

    void ClearPageInputs()
    {
        void Walk(DependencyObject root)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is TextBox tb) tb.Text = "";
                Walk(child);
            }
        }
        Walk(PageEl(_curPage));
    }

    // ===== 自定义快捷键（Han 2026-12-22：右击2下任意按钮自定义；设置页统一管理）=====
    static readonly Dictionary<string, string> PageNames = new()
    {
        ["home"] = "首页", ["bookset"] = "账套", ["voucher"] = "凭证", ["ledger"] = "账簿",
        ["report"] = "报表", ["invoice"] = "发票", ["subject"] = "科目", ["close"] = "结账",
        ["users"] = "员工", ["logs"] = "日志", ["chat"] = "聊天文件", ["settings"] = "设置",
        ["theme"] = "主题", ["help"] = "帮助", ["arap"] = "应收应付", ["stock"] = "库存",
        ["payroll"] = "工资", ["assets"] = "固定资产", ["cashier"] = "出纳管理", ["aux"] = "辅助核算", ["nav"] = "导航栏", ["login"] = "登录页", ["top"] = "顶部栏"
    };
    static string PageDisplay(string page) => PageNames.TryGetValue(page, out var n) ? n : page;

    void LoadCustomShortcuts()
    {
        _customKeys.Clear();
        try
        {
            var rows = QueryLocal("SELECT v FROM meta WHERE k='custom_shortcuts'");
            if (rows.Count == 0 || rows[0]["v"] is not string json || json == "") return;
            using var doc = JsonDocument.Parse(json);
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                var v = p.Value;
                _customKeys[p.Name] = (v.GetProperty("combo").GetString() ?? "",
                    v.GetProperty("name").GetString() ?? "", v.GetProperty("page").GetString() ?? "");
            }
        }
        catch { _customKeys.Clear(); }
    }
    void SaveCustomShortcuts()
    {
        var obj = _customKeys.ToDictionary(kv => kv.Key,
            kv => new Dictionary<string, string> { ["combo"] = kv.Value.combo, ["name"] = kv.Value.name, ["page"] = kv.Value.page });
        ExecLocal("INSERT INTO meta(k,v) VALUES('custom_shortcuts',$v) ON CONFLICT(k) DO UPDATE SET v=$v",
            ("$v", JsonSerializer.Serialize(obj)));
        RefreshCustomShortcutLists();
    }

    static string KeyPart(System.Windows.Input.Key key)
    {
        var s = key.ToString();
        if (s.Length == 2 && s[0] == 'D' && char.IsDigit(s[1])) return s[1].ToString();
        if (s.StartsWith("NumPad") && s.Length == 7) return s[6].ToString();
        return s;
    }
    static string ComboOf(System.Windows.Input.Key key, System.Windows.Input.ModifierKeys mod)
    {
        var parts = new List<string>();
        if ((mod & System.Windows.Input.ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((mod & System.Windows.Input.ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((mod & System.Windows.Input.ModifierKeys.Shift) != 0) parts.Add("Shift");
        parts.Add(KeyPart(key));
        return string.Join("+", parts);
    }
    static readonly HashSet<string> BuiltinCombos = new()
    {
        "F1","F2","F3","F4","F5","F6","F7","F8","Ctrl+S","Ctrl+N","Ctrl+F","Ctrl+P","Ctrl+E","Ctrl+D",
        "Ctrl+Enter","Escape","Alt+1","Alt+2","Alt+3","Alt+4","Alt+5","Alt+6","Alt+7","Alt+8","Alt+9","Alt+0"
    };

    IEnumerable<ButtonBase> AllButtons()
    {
        var list = new List<ButtonBase>();
        void Walk(DependencyObject root)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is ButtonBase b) list.Add(b);
                Walk(child);
            }
        }
        Walk(this);
        return list;
    }
    static string ButtonDisplayName(ButtonBase b)
    {
        string? text = b.Content switch
        {
            string s => s,
            StackPanel sp => string.Join(" ", sp.Children.OfType<TextBlock>().Select(t => t.Text)),
            TextBlock tb => tb.Text,
            _ => null
        };
        text = (text ?? "").Trim();
        if (text == "") text = (b.ToolTip as string ?? "").Trim();
        if (text == "") text = b.Name != "" ? b.Name : "按钮";
        return text.Length > 30 ? text[..30] : text;
    }
    string ButtonPage(ButtonBase b)
    {
        DependencyObject? cur = b;
        while (cur != null)
        {
            if (cur is FrameworkElement fe && fe.Name.StartsWith("Page") && fe.Name.Length > 4)
            {
                var k = char.ToLower(fe.Name[4]) + fe.Name[5..];
                if (PageKeys.Contains(k)) return k;
            }
            if (cur is FrameworkElement f2 && f2.Name == "NavPanel") return "nav";
            if (cur is FrameworkElement f3 && f3.Name == "LoginPanel") return "login";
            cur = VisualTreeHelper.GetParent(cur);
        }
        return "top";
    }
    // 标识优先控件名；列表行按钮（如账套进入/删除）用 Tag 区分，避免快捷键触发错行
    string ButtonBaseKey(ButtonBase b, string page, string name) =>
        page + "|" + (b.Name != "" ? "#" + b.Name
            : b.Tag is string tag && tag != "" ? name + "@" + tag : name);
    string ButtonKey(ButtonBase b, out string name, out string page)
    {
        name = ButtonDisplayName(b); page = ButtonPage(b);
        var baseKey = ButtonBaseKey(b, page, name);
        var same = AllButtons().Where(o => ButtonBaseKey(o, ButtonPage(o), ButtonDisplayName(o)) == baseKey).ToList();
        if (same.Count <= 1) return baseKey;
        int idx = same.IndexOf(b);
        return baseKey + "|" + (idx < 0 ? 0 : idx);
    }
    ButtonBase? FindButtonByKey(string keyId)
    {
        foreach (var b in AllButtons())
            if (ButtonKey(b, out _, out _) == keyId) return b;
        return null;
    }

    // 右击2下任意按钮 -> 自定义快捷键对话框（单次右键不干扰）
    void OnButtonRightDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_shortcutDialogOpen) return;
        DependencyObject? cur = e.OriginalSource as DependencyObject;
        ButtonBase? btn = null;
        while (cur != null && cur != this)
        {
            if (cur is ButtonBase bb) { btn = bb; break; }
            if (cur is TextBox || cur is PasswordBox || cur is ComboBox) return;
            cur = VisualTreeHelper.GetParent(cur);
        }
        if (btn == null) return;
        var now = DateTime.Now;
        if (_lastRightBtn == btn && (now - _lastRightTime).TotalMilliseconds <= 700)
        {
            _lastRightBtn = null;
            e.Handled = true;
            var keyId = ButtonKey(btn, out var name, out var page);
            OpenCustomShortcutDialog(keyId, name, page);
        }
        else { _lastRightBtn = btn; _lastRightTime = now; }
    }

    void OpenCustomShortcutDialog(string keyId, string name, string page)
    {
        if (_shortcutDialogOpen) return;
        _shortcutDialogOpen = true;
        string? captured = null;
        var hasCustom = _customKeys.TryGetValue(keyId, out var cur);
        var win = new Window
        {
            Title = "自定义快捷键", Width = 480, SizeToContent = SizeToContent.Height,
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false
        };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = $"为「{name}」设置快捷键", FontSize = 17, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0x1E, 0x3A, 0x8A)) });
        panel.Children.Add(new TextBlock
        {
            Text = $"所在板块：{PageDisplay(page)}　当前快捷键：{(hasCustom ? cur.combo : "无（未自定义）")}",
            FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)), Margin = new Thickness(0, 6, 0, 12)
        });
        var captureText = new TextBlock
        {
            Text = "点击这里，然后按下新的快捷键组合\nCtrl/Alt/Shift + 字母/数字/F键，或单独 F1~F12；Esc 取消",
            FontSize = 14, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap
        };
        var capture = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0xEE, 0xF2, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xC7, 0xD2, 0xFE)), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(16), Focusable = true, Child = captureText
        };
        panel.Children.Add(capture);
        var status = new TextBlock { FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        panel.Children.Add(status);
        var saveBtn = new Button { Content = "保存", IsEnabled = false, Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(18, 8, 18, 8) };
        var clearBtn = new Button { Content = "清除自定义", IsEnabled = hasCustom, Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(14, 8, 14, 8) };
        var cancelBtn = new Button { Content = "取消", Padding = new Thickness(18, 8, 18, 8) };
        var row = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };
        row.Children.Add(saveBtn); row.Children.Add(clearBtn); row.Children.Add(cancelBtn);
        panel.Children.Add(row);
        win.Content = panel;

        capture.MouseLeftButtonDown += (_, _) => capture.Focus();
        win.PreviewKeyDown += (_, e) =>
        {
            var key = e.Key == System.Windows.Input.Key.System ? e.SystemKey : e.Key;
            if (key is System.Windows.Input.Key.LeftCtrl or System.Windows.Input.Key.RightCtrl
                or System.Windows.Input.Key.LeftAlt or System.Windows.Input.Key.RightAlt
                or System.Windows.Input.Key.LeftShift or System.Windows.Input.Key.RightShift
                or System.Windows.Input.Key.LWin or System.Windows.Input.Key.RWin) return;
            e.Handled = true;
            if (key == System.Windows.Input.Key.Escape) { win.Close(); return; }
            var mod = System.Windows.Input.Keyboard.Modifiers;
            bool isF = key >= System.Windows.Input.Key.F1 && key <= System.Windows.Input.Key.F12;
            bool isMain = (key >= System.Windows.Input.Key.A && key <= System.Windows.Input.Key.Z)
                || (key >= System.Windows.Input.Key.D0 && key <= System.Windows.Input.Key.D9)
                || (key >= System.Windows.Input.Key.NumPad0 && key <= System.Windows.Input.Key.NumPad9) || isF
                || key is System.Windows.Input.Key.Delete or System.Windows.Input.Key.Insert
                or System.Windows.Input.Key.Home or System.Windows.Input.Key.End
                or System.Windows.Input.Key.PageUp or System.Windows.Input.Key.PageDown;
            if (!isMain) { status.Text = "这个键不能用作快捷键，请按字母、数字或 F 键组合。"; return; }
            if (!isF && mod == System.Windows.Input.ModifierKeys.None)
            { status.Text = "单按字母/数字会和打字冲突，请加 Ctrl、Alt 或 Shift 组合（F 键可单独用）。"; return; }
            captured = ComboOf(key, mod);
            captureText.Text = "新快捷键：" + captured;
            status.Text = "";
            saveBtn.IsEnabled = true;
        };
        saveBtn.Click += (_, _) =>
        {
            if (captured == null) return;
            var other = _customKeys.FirstOrDefault(kv => kv.Key != keyId && kv.Value.combo == captured);
            if (other.Key != null)
            {
                var r = MessageBox.Show($"「{captured}」已被「{other.Value.name}」（{PageDisplay(other.Value.page)}）使用。\n点「是」覆盖（对方的自定义将被移除），点「否」改按其他组合。",
                    "快捷键冲突", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (r != MessageBoxResult.Yes) { capture.Focus(); return; }
                _customKeys.Remove(other.Key);
            }
            else if (BuiltinCombos.Contains(captured))
            {
                var r = MessageBox.Show($"「{captured}」是软件内置快捷键。保存后自定义将优先于内置功能。\n确定覆盖吗？",
                    "与内置快捷键冲突", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                if (r != MessageBoxResult.Yes) { capture.Focus(); return; }
            }
            _customKeys[keyId] = (captured, name, page);
            SaveCustomShortcuts();
            win.Close();
            MessageBox.Show($"已保存：「{name}」快捷键 {captured}，立即生效。", "自定义快捷键");
        };
        clearBtn.Click += (_, _) =>
        {
            _customKeys.Remove(keyId);
            SaveCustomShortcuts();
            win.Close();
            MessageBox.Show($"已清除「{name}」的自定义快捷键。", "自定义快捷键");
        };
        cancelBtn.Click += (_, _) => win.Close();
        win.Closed += (_, _) => _shortcutDialogOpen = false;
        win.Loaded += (_, _) => capture.Focus();
        win.ShowDialog();
    }

    bool TryCustomShortcut(System.Windows.Input.Key key, System.Windows.Input.ModifierKeys mod)
    {
        if (_customKeys.Count == 0) return false;
        if (key is System.Windows.Input.Key.LeftCtrl or System.Windows.Input.Key.RightCtrl
            or System.Windows.Input.Key.LeftAlt or System.Windows.Input.Key.RightAlt
            or System.Windows.Input.Key.LeftShift or System.Windows.Input.Key.RightShift) return false;
        bool ctrlAlt = (mod & (System.Windows.Input.ModifierKeys.Control | System.Windows.Input.ModifierKeys.Alt)) != 0;
        bool isF = key >= System.Windows.Input.Key.F1 && key <= System.Windows.Input.Key.F12;
        // 输入框内：无 Ctrl/Alt 的组合不触发，避免打字误触
        if (!ctrlAlt && !isF && System.Windows.Input.Keyboard.FocusedElement is TextBox or PasswordBox) return false;
        var combo = ComboOf(key, mod);
        var hit = _customKeys.FirstOrDefault(kv => kv.Value.combo == combo);
        if (hit.Key == null) return false;
        var (c, name, page) = hit.Value;
        var btn = FindButtonByKey(hit.Key);
        if (btn == null)
        {
            MessageBox.Show($"按钮「{name}」（{PageDisplay(page)}）当前不在界面上（可能在列表行里），请先打开对应板块再按 {c}。", "自定义快捷键");
            return true;
        }
        if (PageKeys.Contains(page) && _curPage != page) ShowPage(page);
        if (!btn.IsEnabled)
        {
            MessageBox.Show($"按钮「{name}」当前不可用（灰色状态），快捷键 {c} 未执行。", "自定义快捷键");
            return true;
        }
        if (btn is RadioButton rb) rb.IsChecked = true;
        btn.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, btn));
        return true;
    }

    void RefreshCustomShortcutLists()
    {
        if (CustomShortcutList == null || CustomShortcutHelpList == null) return;
        CustomShortcutList.Children.Clear();
        CustomShortcutHelpList.Children.Clear();
        if (_customKeys.Count == 0)
        {
            var hint = "暂无自定义快捷键。右击2下任意按钮即可自定义。";
            CustomShortcutList.Children.Add(new TextBlock { Text = hint, FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)) });
            CustomShortcutHelpList.Children.Add(new TextBlock { Text = hint, FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)) });
            return;
        }
        foreach (var kv in _customKeys.OrderBy(k => k.Value.page).ThenBy(k => k.Value.name))
        {
            var (combo, name, page) = kv.Value;
            var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(120) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var nameTb = new TextBlock { Text = name, FontSize = 14, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
            var pageTb = new TextBlock { Text = PageDisplay(page), FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)), VerticalAlignment = VerticalAlignment.Center };
            var comboTb = new TextBlock { Text = combo, FontSize = 14, FontWeight = FontWeights.Bold, Foreground = new SolidColorBrush(Color.FromRgb(0x37, 0x30, 0xA3)), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(pageTb, 1); Grid.SetColumn(comboTb, 2);
            grid.Children.Add(nameTb); grid.Children.Add(pageTb); grid.Children.Add(comboTb);
            var editBtn = new Button { Content = "修改", Tag = kv.Key, Margin = new Thickness(0, 0, 8, 0), Padding = new Thickness(12, 6, 12, 6) };
            editBtn.Click += OnEditCustomShortcut;
            var delBtn = new Button { Content = "删除", Tag = kv.Key, Padding = new Thickness(12, 6, 12, 6) };
            delBtn.Click += OnDeleteCustomShortcut;
            Grid.SetColumn(editBtn, 3); Grid.SetColumn(delBtn, 4);
            grid.Children.Add(editBtn); grid.Children.Add(delBtn);
            CustomShortcutList.Children.Add(grid);

            var helpRow = new Grid { Margin = new Thickness(0, 0, 0, 2) };
            helpRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            helpRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            helpRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
            var hCombo = new TextBlock { Text = combo, FontSize = 14, FontWeight = FontWeights.Bold };
            var hName = new TextBlock { Text = name, FontSize = 14, TextWrapping = TextWrapping.Wrap };
            var hPage = new TextBlock { Text = PageDisplay(page), FontSize = 14, Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)) };
            Grid.SetColumn(hName, 1); Grid.SetColumn(hPage, 2);
            helpRow.Children.Add(hCombo); helpRow.Children.Add(hName); helpRow.Children.Add(hPage);
            CustomShortcutHelpList.Children.Add(helpRow);
        }
    }
    void OnEditCustomShortcut(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string keyId && _customKeys.TryGetValue(keyId, out var v))
            OpenCustomShortcutDialog(keyId, v.name, v.page);
    }
    void OnDeleteCustomShortcut(object sender, RoutedEventArgs e)
    {
        if (sender is Button b && b.Tag is string keyId && _customKeys.TryGetValue(keyId, out var v))
        {
            if (MessageBox.Show($"删除「{v.name}」的自定义快捷键 {v.combo}？", "自定义快捷键管理",
                    MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            _customKeys.Remove(keyId);
            SaveCustomShortcuts();
        }
    }
    void OnClearCustomShortcuts(object sender, RoutedEventArgs e)
    {
        if (_customKeys.Count == 0) { MessageBox.Show("暂无自定义快捷键。右击2下任意按钮即可自定义。", "自定义快捷键管理"); return; }
        if (MessageBox.Show($"清除全部 {_customKeys.Count} 个自定义快捷键？内置快捷键不受影响。", "自定义快捷键管理",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _customKeys.Clear();
        SaveCustomShortcuts();
        MessageBox.Show("已清除全部自定义快捷键。", "自定义快捷键管理");
    }
    // ---------- 数据接口：Excel导入凭证 / 电子发票导入 / 银行流水增强 ----------
    async Task<JsonElement?> ApiPostFull(string path, object body) // 不吞错误详情（校验报告用）
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("此操作需联网登录服务器（服务器权威校验落库）"); return null; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + path) { Content = JsonContent.Create(body) };
            req.Headers.Add("X-Token", _token);
            return JsonDocument.Parse(await (await _http.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;
        }
        catch (Exception ex) { MessageBox.Show("操作失败：" + ex.Message); return null; }
    }
    Window MkDialog(string title, double width = 640)
    {
        return new Window
        {
            Title = title, Width = width, SizeToContent = SizeToContent.Height, MaxHeight = 760,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, Owner = this,
            ShowInTaskbar = false,
            Background = Application.Current.Resources["MainBgBrush"] as Brush ?? Brushes.White
        };
    }
    static Border DialogCard(UIElement child) => new Border
    {
        Background = Brushes.White, CornerRadius = new CornerRadius(16), Margin = new Thickness(14),
        Padding = new Thickness(20), Child = child,
        Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 12, ShadowDepth = 2, Opacity = 0.12, Color = Colors.Black }
    };
    static Button MkDlgBtn(string text, bool primary, Action onClick)
    {
        var b = new Button { Content = text, Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(16, 9, 16, 9) };
        if (primary)
        {
            b.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#DCFCE7"));
            b.Foreground = new SolidColorBrush((Color)ColorConverter.ConvertFromString("#166534"));
        }
        b.Click += (_, _) => onClick();
        return b;
    }
    // 列映射弹窗：fields=(键,标签,必填)，返回 键->列号（-1=不导入该列），取消返回 null
    Dictionary<string, int>? ShowColumnMapDialog(string title, string[] header, List<(string key, string label, bool required)> fields,
        Dictionary<string, string[]> synonyms, List<string[]> preview)
    {
        var auto = DataImport.AutoMap(header, synonyms);
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 8) });
        body.Children.Add(new TextBlock { Text = "把文件里的列对应到下面的字段（已按表头自动匹配，可改）。预览前 3 行：\n" +
            string.Join("\n", preview.Take(3).Select(r => string.Join(" | ", r))), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        var combos = new Dictionary<string, ComboBox>();
        foreach (var (key, label, required) in fields)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            row.Children.Add(new TextBlock { Text = label + (required ? " *" : ""), Width = 150, FontSize = 14, VerticalAlignment = VerticalAlignment.Center });
            var cb = new ComboBox { Width = 320 };
            cb.Items.Add("（无此列）");
            for (int i = 0; i < header.Length; i++) cb.Items.Add($"第{i + 1}列：{header[i]}");
            cb.SelectedIndex = auto.GetValueOrDefault(key, -1) + 1;
            combos[key] = cb;
            row.Children.Add(cb);
            body.Children.Add(row);
        }
        Dictionary<string, int>? result = null;
        var win = MkDialog(title);
        var btns = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        btns.Children.Add(MkDlgBtn("确定", true, () =>
        {
            result = combos.ToDictionary(kv => kv.Key, kv => kv.Value.SelectedIndex - 1);
            var missing = fields.Where(f => f.required && result[f.key] < 0).Select(f => f.label).ToList();
            if (missing.Count > 0) { MessageBox.Show("必填列未对应：" + string.Join("、", missing)); result = null; return; }
            win.Close();
        }));
        btns.Children.Add(MkDlgBtn("取消", false, () => win.Close()));
        body.Children.Add(btns);
        win.Content = DialogCard(new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        win.ShowDialog();
        return result;
    }
    // 校验报告弹窗：返回 (确认, 是否已审核)
    (bool ok, bool audited) ShowImportReport(string title, string report, bool auditedOption)
    {
        bool ok = false, audited = false;
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = title, FontSize = 17, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 10) });
        body.Children.Add(new TextBox { Text = report, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, Height = 340,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, FontSize = 13 });
        var chk = new CheckBox { Content = "导入为已审核（不勾为草稿）", Margin = new Thickness(0, 12, 0, 0), FontSize = 14,
            Visibility = auditedOption ? Visibility.Visible : Visibility.Collapsed };
        body.Children.Add(chk);
        var win = MkDialog(title, 700);
        var btns = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        btns.Children.Add(MkDlgBtn("确认导入", true, () => { ok = true; audited = chk.IsChecked == true; win.Close(); }));
        btns.Children.Add(MkDlgBtn("取消", false, () => win.Close()));
        body.Children.Add(btns);
        win.Content = DialogCard(body);
        win.ShowDialog();
        return (ok, audited);
    }
    static string Cell(string[] row, int idx) => idx >= 0 && idx < row.Length ? row[idx].Trim() : "";
    void OnVoucherTemplate(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { FileName = "凭证导入模板.csv", Filter = "CSV 文件（Excel可打开） (*.csv)|*.csv" };
        if (dlg.ShowDialog() != true) return;
        System.IO.File.WriteAllText(dlg.FileName,
            "日期,凭证字,凭证号,摘要,科目编码,借方,贷方,辅助项\r\n" +
            "2026-01-05,记,1,收到货款,1002,10000,,\r\n" +
            "2026-01-05,记,1,收到货款,6001,,10000,\r\n" +
            "2026-01-08,记,2,支付房租,6602,3000,,销售部\r\n" +
            "2026-01-08,记,2,支付房租,1002,,3000,\r\n" +
            "说明：同凭证号为一张凭证（凭证号可留空，按日期+摘要自动分组编号）；科目编码必须是账套已有科目；每张凭证借贷必须平衡；辅助项填部门/项目/往来单位名称（可空）。也可用 Excel 打开本模板另存为 .xlsx 再导入。\r\n",
            new UTF8Encoding(true));
        MessageBox.Show("模板已保存：" + dlg.FileName + "\n填好后点「Excel导入凭证」选文件导入（.xlsx/.csv 均可）。");
    }
    async void OnImportVouchers(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (!Can("vouchers", "add") && !Can("vouchers", "edit")) { MessageBox.Show("无凭证新增权限"); return; }
        var dlg = new OpenFileDialog { Filter = "Excel/CSV 凭证文件 (*.xlsx;*.csv;*.tsv;*.txt)|*.xlsx;*.csv;*.tsv;*.txt|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        List<string[]> table;
        try { table = DataImport.ReadTable(dlg.FileName); }
        catch (Exception ex) { MessageBox.Show("文件解析失败：" + ex.Message); return; }
        if (table.Count < 2) { MessageBox.Show("文件里没有数据行（第一行应为表头）"); return; }
        var header = table[0];
        var fields = new List<(string, string, bool)> { ("date", "日期", true), ("word", "凭证字", false), ("no", "凭证号", false),
            ("summary", "摘要", true), ("code", "科目编码", true), ("debit", "借方金额", false), ("credit", "贷方金额", false), ("aux", "辅助项", false) };
        var synonyms = new Dictionary<string, string[]> { ["date"] = new[] { "日期" }, ["word"] = new[] { "凭证字", "字" },
            ["no"] = new[] { "凭证号", "号" }, ["summary"] = new[] { "摘要" }, ["code"] = new[] { "科目编码", "科目代码", "编码" },
            ["debit"] = new[] { "借方" }, ["credit"] = new[] { "贷方" }, ["aux"] = new[] { "辅助" } };
        var map = ShowColumnMapDialog("Excel导入凭证 · 列映射", header, fields, synonyms, table.Skip(1).ToList());
        if (map == null) return;
        if (map["debit"] < 0 && map["credit"] < 0) { MessageBox.Show("借方/贷方至少对应一列"); return; }
        var subjects = QueryLocal("SELECT code FROM cache_subjects WHERE book_id=$b AND deleted=0", ("$b", book))
            .Select(r => (string)r["code"]!).ToHashSet();
        var rows = new List<object>(); var errors = new List<string>();
        var groups = new Dictionary<string, (double dr, double cr, int n, string desc)>();
        for (int i = 1; i < table.Count; i++)
        {
            var r = table[i]; int line = i + 1;
            string dateRaw = Cell(r, map["date"]), code = Cell(r, map["code"]), summary = Cell(r, map["summary"]);
            if (dateRaw == "" && code == "" && summary == "") continue;
            if (summary.StartsWith("说明")) continue;
            string date = DataImport.NormalizeDate(dateRaw);
            double dr = DataImport.ParseAmount(Cell(r, map["debit"])), cr = DataImport.ParseAmount(Cell(r, map["credit"]));
            if (date == "") errors.Add($"第{line}行：日期无效「{dateRaw}」");
            if (!subjects.Contains(code)) errors.Add($"第{line}行：科目编码「{code}」不存在（本地缓存）");
            if (dr > 0 && cr > 0) errors.Add($"第{line}行：借方贷方不能同时有金额");
            if (dr == 0 && cr == 0) errors.Add($"第{line}行：借贷金额均为 0");
            string word = Cell(r, map["word"]), no = Cell(r, map["no"]);
            string key = no != "" ? $"{date}|{word}|{no}" : $"{date}|{word}|{summary}";
            var g = groups.GetValueOrDefault(key);
            groups[key] = (g.dr + dr, g.cr + cr, g.n + 1, $"{date} {summary}");
            rows.Add(new { line, date, word, no, summary, code, debit = dr, credit = cr, aux = Cell(r, map["aux"]) });
        }
        foreach (var g in groups.Values)
        {
            if (Math.Abs(Math.Round(g.dr, 2) - Math.Round(g.cr, 2)) >= 0.005)
                errors.Add($"凭证「{g.desc}」借贷不平：借 {g.dr:0.00} ≠ 贷 {g.cr:0.00}");
            if (g.n < 2) errors.Add($"凭证「{g.desc}」只有 1 行分录");
        }
        string report = $"文件：{System.IO.Path.GetFileName(dlg.FileName)}\n共 {rows.Count} 行分录、{groups.Count} 张凭证。\n" +
            (errors.Count == 0 ? "本地校验通过（服务器还会再校验一遍）。" : $"发现 {errors.Count} 个问题（有错将不导入任何凭证，请修正文件后重试）：\n" + string.Join("\n", errors.Take(50)));
        var (ok, audited) = ShowImportReport("Excel导入凭证 · 校验报告", report, Can("vouchers", "audit"));
        if (!ok) return;
        if (errors.Count > 0) { MessageBox.Show("校验未通过，未导入。请按报告修正文件后重试。"); return; }
        await SyncAsync();
        var doc = await ApiPostFull("/api/import/vouchers", new { bookId = book, audited, rows });
        if (doc == null) return;
        if (!doc.Value.GetProperty("ok").GetBoolean())
        {
            string errs = doc.Value.TryGetProperty("errors", out var es) ? "\n" + string.Join("\n", es.EnumerateArray().Select(x => x.GetString())) : "";
            MessageBox.Show((doc.Value.TryGetProperty("err", out var er) ? er.GetString() : "导入失败") + errs);
            return;
        }
        await SyncAsync(); RefreshGrids();
        MessageBox.Show($"导入成功：{doc.Value.GetProperty("vouchers").GetInt32()} 张凭证、{doc.Value.GetProperty("lines").GetInt32()} 行分录（{(audited ? "已审核" : "草稿")}）。");
    }
    async void OnImportEInvoices(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (!Can("invoices", "add") && !Can("invoices", "edit")) { MessageBox.Show("无发票新增权限"); return; }
        var dlg = new OpenFileDialog { Multiselect = true, Filter = "电子发票 (*.ofd;*.xml;*.pdf)|*.ofd;*.xml;*.pdf|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        var rows = new List<object>(); var lines = new List<string>();
        foreach (var file in dlg.FileNames)
        {
            string name = System.IO.Path.GetFileName(file);
            DataImport.InvoiceFields? f = null;
            try { f = DataImport.ParseInvoiceFile(file); } catch (Exception ex) { lines.Add($"✗ {name}：解析失败 {ex.Message}"); continue; }
            if (f == null) { lines.Add($"✗ {name}：未识别到发票字段（PDF 扫描件无文本层无法提取，请手工登记）"); continue; }
            rows.Add(new { no = f.No, date = f.Date, seller = f.Seller, buyer = f.Buyer, amount = f.Amount, tax = f.Tax, total = f.Total, source = name });
            lines.Add($"✓ {name}（{f.Note}）：号码 {f.No} 日期 {f.Date} 销售方 {f.Seller} 购买方 {f.Buyer} 金额 {Money(f.Amount)} 税额 {Money(f.Tax)} 价税合计 {Money(f.Total)}");
        }
        if (rows.Count == 0) { MessageBox.Show("没有可导入的发票：\n" + string.Join("\n", lines)); return; }
        string kindDefault = ComboText(InvKindBox) == "销项" ? "out" : "in";
        var (ok, _) = ShowImportReport("导入电子发票 · 识别报告",
            string.Join("\n", lines) + $"\n\n共 {rows.Count} 张可导入，重复号码将自动跳过。类型按本公司是购买方/销售方自动判定，判定不了按当前所选「{ComboText(InvKindBox)}」。PDF 为文本尽力提取，请核对金额。", false);
        if (!ok) return;
        await SyncAsync();
        var doc = await ApiPostFull("/api/import/invoices", new { bookId = book, kindDefault, rows });
        if (doc == null) return;
        if (!doc.Value.GetProperty("ok").GetBoolean())
        { MessageBox.Show(doc.Value.TryGetProperty("err", out var er) ? er.GetString() : "导入失败"); return; }
        await SyncAsync(); RefreshGrids();
        var skipped = doc.Value.GetProperty("skipped").EnumerateArray().Select(x => x.GetString()).ToList();
        var errs = doc.Value.GetProperty("errors").EnumerateArray().Select(x => x.GetString()).ToList();
        MessageBox.Show($"导入完成：成功 {doc.Value.GetProperty("imported").GetInt32()} 张" +
            (skipped.Count > 0 ? $"\n重复跳过 {skipped.Count} 张：{string.Join("、", skipped)}" : "") +
            (errs.Count > 0 ? "\n" + string.Join("\n", errs) : ""));
    }
    async void OnGenVouchersFromStatement(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (!Can("cashier", "edit") && !Can("vouchers", "add")) { MessageBox.Show("无出纳编辑/凭证新增权限"); return; }
        var saved = QueryLocal("SELECT v FROM meta WHERE k='gen_rules'");
        string rulesText = saved.Count > 0 ? (string)saved[0]["v"]! :
            "房租=6602\n工资=2211\n货款=6001\n手续费=6603\n利息=6603\n税=2221";
        bool ok = false, audited = false; string edited = rulesText;
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = "流水生成凭证 · 规则设置", FontSize = 17, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 8) });
        body.Children.Add(new TextBlock { Text = $"把本月（{_curMonth}）未达银行流水按关键词批量生成凭证：收入借{ComboText(CashierSubjBox)}贷对方科目，支出反之，生成后流水自动勾对。\n每行一条规则：关键词=科目编码（匹配摘要或对方户名，从上往下先命中先用）。", FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        var box = new TextBox { Text = rulesText, AcceptsReturn = true, Height = 170, FontSize = 14, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        body.Children.Add(box);
        var chk = new CheckBox { Content = "生成为已审核（不勾为草稿）", Margin = new Thickness(0, 12, 0, 0), FontSize = 14, IsEnabled = Can("vouchers", "audit") };
        body.Children.Add(chk);
        var win = MkDialog("流水生成凭证");
        var btns = new WrapPanel { Margin = new Thickness(0, 14, 0, 0) };
        btns.Children.Add(MkDlgBtn("按规则生成", true, () => { ok = true; audited = chk.IsChecked == true; edited = box.Text; win.Close(); }));
        btns.Children.Add(MkDlgBtn("取消", false, () => win.Close()));
        body.Children.Add(btns);
        win.Content = DialogCard(body);
        win.ShowDialog();
        if (!ok) return;
        ExecLocal("INSERT INTO meta(k,v) VALUES('gen_rules',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", edited));
        var rules = new List<object>();
        foreach (var line in edited.Replace("\r", "").Split('\n'))
        {
            var p = line.Split('=', '＝');
            if (p.Length == 2 && p[0].Trim() != "" && p[1].Trim() != "")
                rules.Add(new { keyword = p[0].Trim(), code = p[1].Trim() });
        }
        if (rules.Count == 0) { MessageBox.Show("规则为空，请按「关键词=科目编码」每行一条填写"); return; }
        await SyncAsync();
        var doc = await ApiPostFull("/api/cashier/gen-vouchers", new { bookId = book, subjectCode = CashierSubj(), ym = _curMonth, audited, rules });
        if (doc == null) return;
        if (!doc.Value.GetProperty("ok").GetBoolean())
        { MessageBox.Show(doc.Value.TryGetProperty("err", out var er) ? er.GetString() : "生成失败"); return; }
        await SyncAsync(); RefreshGrids();
        var skipped = doc.Value.GetProperty("skipped").EnumerateArray().Select(x => x.GetString()).ToList();
        CashierHint.Text = $"流水生成凭证完成：生成 {doc.Value.GetProperty("created").GetInt32()} 张（{(audited ? "已审核" : "草稿")}），跳过 {skipped.Count} 条（无规则命中）。";
        MessageBox.Show(CashierHint.Text + (skipped.Count > 0 ? "\n跳过明细：\n" + string.Join("\n", skipped.Take(30)) : ""));
    }
}
