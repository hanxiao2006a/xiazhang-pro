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
    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(8) };
    string _server = "http://127.0.0.1:8866", _token = "", _user = "", _userId = "";
    long _watermark;
    List<string> _voucherIds = new(); // 与凭证表格行顺序对应的凭证 id（审核选中用）
    // v0.3.3 界面复刻新增状态（仅界面层）
    string _curMonth = DateTime.Now.ToString("yyyy-MM"), _selBookId = "", _editBookId = "", _bookKey = "", _curPage = "home";
    int _bookPage = 1;
    bool _loadingCombo;
    bool _backupPromptShown, _loadingBackupUi, _backingUp; // 缓存数据备份弹窗/设置页状态
    readonly List<(string, CheckBox)> _assignChecks = new();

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
        """);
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
            await SyncAsync();
            EnterMain("在线");
        }
        catch
        {
            // 离线登录：本地缓存账号校验
            var u = QueryLocal("SELECT * FROM cache_users WHERE lower(username)=lower($u) AND deleted=0", ("$u", _user));
            if (u.Count > 0 && (string?)u[0]["pass_hash"] == Hash(Pw()))
            { _userId = (string)u[0]["id"]!; EnterMain("离线（本地缓存）"); }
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
        Upsert("users", "cache_users"); Upsert("books", "cache_books"); Upsert("subjects", "cache_subjects"); Upsert("vouchers", "cache_vouchers"); Upsert("ar_ap_docs", "cache_arap"); Upsert("settlements", "cache_settle"); Upsert("invoices", "cache_invoices"); Upsert("products", "cache_products"); Upsert("stock_moves", "cache_stock"); Upsert("payroll", "cache_payroll");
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
        SubjectsGrid.ItemsSource = QueryLocal("SELECT code, name, direction FROM cache_subjects WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", cur))
            .Select(d => new { 编码 = d["code"], 名称 = d["name"], 类别 = SubjCat((string?)d["code"] ?? ""), 方向 = d["direction"], 期初余额 = "0.00" }).ToList();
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
        var users = QueryLocal("SELECT username, name, role_id, enabled FROM cache_users WHERE deleted=0 ORDER BY username");
        UsersTitle.Text = $"新建员工（当前共 {users.Count} 人，可建 10 人以上）";
        UsersGrid.ItemsSource = users.Select(d => new { 账号 = d["username"], 姓名 = d["name"], 角色 = (string?)d["role_id"] == "role-admin" ? "管理员" : "员工", 权限 = (string?)d["role_id"] == "role-admin" ? "全部" : "记账", 状态 = Convert.ToInt64(d["enabled"] ?? 1L) == 1 ? "启用" : "停用" }).ToList();
        RefreshBalance(cur);
        // 设置页
        var me = QueryLocal("SELECT name, role_id FROM cache_users WHERE lower(username)=lower($u)", ("$u", _user));
        SettingsAccount.Text = $"当前账号：{(me.Count > 0 ? me[0]["name"] : _user)}（{_user}）· {(me.Count > 0 && (string?)me[0]["role_id"] == "role-admin" ? "管理员" : "员工")}";
        SettingsServer.Text = $"服务器地址：{_server}（登录页可改）";
        long pending = (long)(QueryLocal("SELECT COUNT(*) AS c FROM outbox")[0]["c"] ?? 0L);
        SettingsSync.Text = $"本地待同步变更 {pending} 条。{SyncText.Text}";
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
        var rows = QueryLocal("SELECT l.subject_code AS code, l.subject_name AS name, SUM(l.debit) AS dr, SUM(l.credit) AS cr FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b GROUP BY l.subject_code, l.subject_name ORDER BY l.subject_code", ("$b", cur));
        BalanceGrid.ItemsSource = rows.Select(d => new
        {
            科目 = $"{d["code"]} {d["name"]}", 类别 = SubjCat((string?)d["code"] ?? ""), 期初余额 = "0.00",
            本期借方 = Money(d["dr"]), 本期贷方 = Money(d["cr"]), 期末余额 = Money(Convert.ToDouble(d["dr"] ?? 0) - Convert.ToDouble(d["cr"] ?? 0))
        }).ToList();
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
        _editBookId = ""; BookFormTitle.Text = "新建账套"; BookSaveBtn.Content = "创建账套"; BookCancelBtn.Visibility = Visibility.Collapsed;
        _selBookId = id;
        RefreshGrids();
    }
    void OnNewSubject(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        string code = SubjCodeBox.Text.Trim(), name = SubjNameBox.Text.Trim(), dir = SubjDirBox.Text.Trim() == "贷" ? "贷" : "借";
        if (code == "" || name == "") { MessageBox.Show("请输入科目编码和名称"); return; }
        var exist = QueryLocal("SELECT id FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", code));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        if (exist.Count > 0) ExecLocal("UPDATE cache_subjects SET name=$n, direction=$d WHERE id=$id", ("$n", name), ("$d", dir), ("$id", id));
        else ExecLocal("INSERT INTO cache_subjects(id,book_id,code,name,direction,version,deleted) VALUES($id,$b,$c,$n,$d,1,0)", ("$id", id), ("$b", book), ("$c", code), ("$n", name), ("$d", dir));
        QueueChange("subjects", new() { ["id"] = id, ["book_id"] = book, ["code"] = code, ["name"] = name, ["direction"] = dir });
        RefreshGrids();
    }
    void OnNewVoucher(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (!double.TryParse(VAmountBox.Text, out var amt) || amt <= 0) { MessageBox.Show("金额不正确"); return; }
        var id = Guid.NewGuid().ToString("N");
        var ym = _curMonth; var vno = "记-" + DateTime.Now.ToString("HHmmss");
        ExecLocal("INSERT INTO cache_vouchers(id,book_id,ym,vno,vdate,summary,status,maker,checker,version,deleted) VALUES($id,$b,$ym,$vno,$d,$s,'draft',$m,'',1,0)",
            ("$id", id), ("$b", book), ("$ym", ym), ("$vno", vno), ("$d", DateTime.Now.ToString("yyyy-MM-dd")), ("$s", VSummaryBox.Text.Trim()), ("$m", _user));
        var lines = new[]
        {
            new Dictionary<string,string>{{"id",Guid.NewGuid().ToString("N")},{"subject_code",VDebitBox.Text.Trim()},{"subject_name",""},{"debit",amt.ToString()},{"credit","0"},{"summary",VSummaryBox.Text.Trim()}},
            new Dictionary<string,string>{{"id",Guid.NewGuid().ToString("N")},{"subject_code",VCreditBox.Text.Trim()},{"subject_name",""},{"debit","0"},{"credit",amt.ToString()},{"summary",VSummaryBox.Text.Trim()}}
        };
        QueueChange("vouchers", new() { ["id"] = id, ["book_id"] = book, ["ym"] = ym, ["vno"] = vno, ["vdate"] = DateTime.Now.ToString("yyyy-MM-dd"), ["summary"] = VSummaryBox.Text.Trim(), ["status"] = "draft", ["maker"] = _user }, lines: lines);
        RefreshGrids();
    }
    async void OnAuditVoucher(object sender, RoutedEventArgs e)
    {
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
        string msg;
        try { var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement; msg = d.GetProperty("ok").GetBoolean() ? "员工已创建（默认普通员工角色，可直接登录记账）" : "创建失败：" + (d.TryGetProperty("err", out var er) ? er.GetString() : "服务器拒绝"); }
        catch { msg = r.IsSuccessStatusCode ? "员工已创建" : "创建失败（服务器错误）"; }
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

    // ---------- v0.3.3 界面复刻：导航与页面 ----------
    static readonly string[] PageKeys = { "home", "bookset", "voucher", "ledger", "report", "invoice", "subject", "close", "users", "logs", "chat", "settings", "theme", "help", "arap", "stock", "payroll" };
    FrameworkElement PageEl(string key) => (FrameworkElement)FindName("Page" + char.ToUpper(key[0]) + key[1..]);
    void ShowPage(string key)
    {
        _curPage = key;
        foreach (var k in PageKeys) PageEl(k).Visibility = k == key ? Visibility.Visible : Visibility.Collapsed;
        foreach (var child in NavPanel.Children)
            if (child is RadioButton rb) rb.IsChecked = (string)rb.Tag == key;
        if (key == "logs") OnRefreshLogs(this, new RoutedEventArgs());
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
    void OnNotYet(object sender, RoutedEventArgs e) => MessageBox.Show("专业版暂无此功能，后续版本开放。", "夏种财务专业版");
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
}
