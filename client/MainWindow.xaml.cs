using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Microsoft.Data.Sqlite;

namespace XiazhangPro.Client;

// 员工客户端：本地 SQLite 缓存 + 离线记账 + 联网增量同步
public partial class MainWindow : Window
{
    readonly string _dbPath = System.IO.Path.Combine(AppContext.BaseDirectory, "xiazhang-pro-local.db");
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(3) }; // 导入账套/聊天文件传送需要更长超时
    string _server = "http://127.0.0.1:8866", _token = "", _user = "", _userId = "";
    long _watermark;
    List<string> _voucherIds = new(); // 与凭证表格行顺序对应的凭证 id（审核选中用）
    // v0.3.4 界面复刻新增状态（仅界面层）
    string _curMonth = DateTime.Now.ToString("yyyy-MM"), _selBookId = "", _editBookId = "", _bookKey = "", _curPage = "home";
    int _bookPage = 1;
    bool _loadingCombo;
    bool _backupPromptShown, _loadingBackupUi, _backingUp; // 缓存数据备份弹窗/设置页状态
    readonly List<(string, CheckBox)> _assignChecks = new();
    // v0.3.4 功能补全状态
    readonly HashSet<string> _perms = new();
    bool _isAdmin;
    List<string> _userIds = new();
    readonly List<(TextBox code, TextBox dr, TextBox cr)> _extraLines = new();
    DispatcherTimer? _chatTimer;
    string _chatSince = "";
    List<string> _chatFileIds = new();
    bool Can(string module, string action) => _isAdmin || _perms.Contains(module + ":" + action);

    public MainWindow() { InitializeComponent(); InitLocal(); InitMonths(); ApplySavedTheme(); }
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
        """);
        if (QueryLocal("SELECT name FROM pragma_table_info('cache_subjects') WHERE name='opening'").Count == 0)
            ExecLocal("ALTER TABLE cache_subjects ADD COLUMN opening REAL DEFAULT 0");
        var m = QueryLocal("SELECT v FROM meta WHERE k='watermark'");
        _watermark = m.Count > 0 ? long.Parse((string)m[0]["v"]!) : 0;
        var s = QueryLocal("SELECT v FROM meta WHERE k='server'");
        if (s.Count > 0) ServerBox.Text = (string)s[0]["v"]!;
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
        Dispatcher.BeginInvoke(new Action(MaybeShowCacheBackupPrompt), DispatcherPriority.Background);
    }
    void OnLogout(object sender, RoutedEventArgs e)
    { _token = ""; MainPanel.Visibility = Visibility.Collapsed; LoginPanel.Visibility = Visibility.Visible; }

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
        Upsert("users", "cache_users"); Upsert("books", "cache_books"); Upsert("subjects", "cache_subjects"); Upsert("vouchers", "cache_vouchers"); Upsert("ar_ap_docs", "cache_arap"); Upsert("settlements", "cache_settle"); Upsert("invoices", "cache_invoices"); Upsert("products", "cache_products"); Upsert("stock_moves", "cache_stock"); Upsert("payroll", "cache_payroll"); Upsert("periods", "cache_periods");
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
                ExecLocal("INSERT INTO cache_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary) VALUES($id,$v,$c,$n,$d,$cr,$s)",
                    ("$id", ln.GetProperty("id").GetString()), ("$v", ln.GetProperty("voucher_id").GetString()),
                    ("$c", ln.GetProperty("subject_code").GetString()), ("$n", ln.GetProperty("subject_name").GetString()),
                    ("$d", ln.GetProperty("debit").GetDouble()), ("$cr", ln.GetProperty("credit").GetDouble()), ("$s", ln.GetProperty("summary").GetString()));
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
        SubjectsGrid.ItemsSource = QueryLocal("SELECT code, name, direction, COALESCE(opening,0) AS opening FROM cache_subjects WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", cur))
            .Select(d => new { 编码 = d["code"], 名称 = d["name"], 类别 = SubjCat((string?)d["code"] ?? ""), 方向 = d["direction"], 期初余额 = Money(d["opening"]) }).ToList();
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
        if (code == "" || name == "") { MessageBox.Show("请输入科目编码和名称"); return; }
        var exist = QueryLocal("SELECT id FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", code));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        if (exist.Count > 0) ExecLocal("UPDATE cache_subjects SET name=$n, direction=$d, opening=$o WHERE id=$id", ("$n", name), ("$d", dir), ("$o", opening), ("$id", id));
        else ExecLocal("INSERT INTO cache_subjects(id,book_id,code,name,direction,opening,version,deleted) VALUES($id,$b,$c,$n,$d,$o,1,0)", ("$id", id), ("$b", book), ("$c", code), ("$n", name), ("$d", dir), ("$o", opening));
        QueueChange("subjects", new() { ["id"] = id, ["book_id"] = book, ["code"] = code, ["name"] = name, ["direction"] = dir, ["opening"] = opening.ToString() });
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
        var del = new Button { Content = "✕", Margin = new Thickness(10, 0, 0, 0) };
        var entry = (code, dr, cr);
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
        row.Children.Add(del);
        VLinesPanel.Children.Add(row);
        _extraLines.Add(entry);
        UpdateVBalance();
    }
    void UpdateVBalance()
    {
        double td = 0, tc = 0;
        if (double.TryParse(VAmountBox.Text, out var amt)) { td += amt; tc += amt; }
        foreach (var (_, dr, cr) in _extraLines)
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
        var lineRows = new List<(string code, double dr, double cr)>();
        if (double.TryParse(VAmountBox.Text, out var amt) && amt > 0)
        {
            if (VDebitBox.Text.Trim() == "" || VCreditBox.Text.Trim() == "") { MessageBox.Show("请填借方、贷方科目编码"); return; }
            lineRows.Add((VDebitBox.Text.Trim(), amt, 0));
            lineRows.Add((VCreditBox.Text.Trim(), 0, amt));
        }
        foreach (var (code, dr, cr) in _extraLines)
        {
            double.TryParse(dr.Text, out var d); double.TryParse(cr.Text, out var c);
            if (code.Text.Trim() == "" && d == 0 && c == 0) continue;
            if (code.Text.Trim() == "") { MessageBox.Show("附加分录行科目编码不能为空"); return; }
            lineRows.Add((code.Text.Trim(), d, c));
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
        var lines = lineRows.Select(l => new Dictionary<string, string>
        {
            ["id"] = Guid.NewGuid().ToString("N"), ["subject_code"] = l.code, ["subject_name"] = SubjNameOf(book, l.code),
            ["debit"] = l.dr.ToString(), ["credit"] = l.cr.ToString(), ["summary"] = VSummaryBox.Text.Trim()
        }).ToArray();
        foreach (var ln in lines)
            ExecLocal("INSERT INTO cache_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary) VALUES($id,$v,$c,$n,$dr,$cr,$s)",
                ("$id", ln["id"]), ("$v", id), ("$c", ln["subject_code"]), ("$n", ln["subject_name"]),
                ("$dr", double.Parse(ln["debit"])), ("$cr", double.Parse(ln["credit"])), ("$s", ln["summary"]));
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
    static readonly string[] PageKeys = { "home", "bookset", "voucher", "ledger", "report", "invoice", "subject", "close", "users", "logs", "chat", "settings", "theme", "help", "arap", "stock", "payroll" };
    FrameworkElement PageEl(string key) => (FrameworkElement)FindName("Page" + char.ToUpper(key[0]) + key[1..]);
    void ShowPage(string key)
    {
        _curPage = key;
        foreach (var k in PageKeys) PageEl(k).Visibility = k == key ? Visibility.Visible : Visibility.Collapsed;
        foreach (var child in NavPanel.Children)
            if (child is RadioButton rb) rb.IsChecked = (string)rb.Tag == key;
        if (key == "logs") OnRefreshLogs(this, new RoutedEventArgs());
        if (key == "chat") { _ = RefreshChatAsync(); StartChatTimer(); }
        if (key == "report") RefreshReports(CurBook());
        if (key == "close") RefreshCloseStatus(CurBook());
    }
    void OnNav(object sender, RoutedEventArgs e) { if (sender is RadioButton rb) ShowPage((string)rb.Tag); }
    void OnQCard(object sender, RoutedEventArgs e) { if (sender is Button b) ShowPage((string)b.Tag); }
    void OnBigPlus(object sender, RoutedEventArgs e) => ShowPage("voucher");
    void OnGoArap(object sender, RoutedEventArgs e) => ShowPage("arap");
    void OnGoStock(object sender, RoutedEventArgs e) => ShowPage("stock");
    void OnGoPayroll(object sender, RoutedEventArgs e) => ShowPage("payroll");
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
        if (_loadingCombo) return;
        if (BookCombo.SelectedItem is ComboBoxItem it) { _selBookId = (string)it.Tag; RefreshGrids(); }
    }
    void OnMonthChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loadingCombo) return;
        if (MonthCombo.SelectedItem is string m) { _curMonth = m; RefreshGrids(); }
    }
    void OnBookSearch(object sender, TextChangedEventArgs e) { _bookKey = BookKeyBox.Text.Trim(); _bookPage = 1; RefreshGrids(); }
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
    // 主题（照 HTML THEMES 5 种）
    static readonly Dictionary<string, (string, string, string, string, string)> Themes = new()
    {
        ["green"] = ("#06281C", "#0B4D33", "#22C55E", "#D9F2E3", "#F4FAF6"),
        ["blue"] = ("#0A1F44", "#1D4ED8", "#38BDF8", "#DBEAFE", "#EFF6FF"),
        ["purple"] = ("#2E1065", "#7C3AED", "#C084FC", "#EDE9FE", "#F5F3FF"),
        ["black"] = ("#0F172A", "#334155", "#FBBF24", "#E2E8F0", "#F8FAFC"),
        ["orange"] = ("#431407", "#C2410C", "#FB923C", "#FFEDD5", "#FFF7ED"),
    };
    void ApplyTheme(string id)
    {
        if (!Themes.TryGetValue(id, out var t)) return;
        Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex);
        var res = Application.Current.Resources;
        res["NavBrush"] = new LinearGradientBrush(C(t.Item1), C(t.Item2), 90);
        res["LoginBgBrush"] = new LinearGradientBrush(C(t.Item1), C(t.Item2), 65);
        res["AccentBrush"] = new SolidColorBrush(C(t.Item3));
        res["MainBgBrush"] = new LinearGradientBrush(C(t.Item4), C(t.Item5), 65);
        ExecLocal("INSERT INTO meta(k,v) VALUES('theme',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", id));
    }
    void ApplySavedTheme()
    {
        var m = QueryLocal("SELECT v FROM meta WHERE k='theme'");
        if (m.Count > 0) ApplyTheme((string)m[0]["v"]!);
        var a = QueryLocal("SELECT v FROM meta WHERE k='alpha'");
        if (a.Count > 0 && double.TryParse((string)a[0]["v"]!, out var av)) { AlphaSlider.Value = av; SetAlpha(av); }
    }
    void OnTheme(object sender, RoutedEventArgs e) { if (sender is Button b) ApplyTheme((string)b.Tag); }
    void SetAlpha(double v)
    {
        byte alpha = (byte)Math.Round(255 * Math.Clamp(v, 30, 100) / 100);
        Application.Current.Resources["CardBg"] = new SolidColorBrush(Color.FromArgb(alpha, 255, 255, 255));
        AlphaVal.Text = $"{(int)v}%";
        ExecLocal("INSERT INTO meta(k,v) VALUES('alpha',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", ((int)v).ToString()));
    }
    void OnAlpha(object sender, RoutedPropertyChangedEventArgs<double> e) { if (IsLoaded) SetAlpha(e.NewValue); }
    void OnAlphaReset(object sender, RoutedEventArgs e) { AlphaSlider.Value = 100; SetAlpha(100); }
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
        if (_loadingBackupUi) return;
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
}
