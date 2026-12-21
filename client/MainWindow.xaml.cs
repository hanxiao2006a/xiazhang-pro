using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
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

    public MainWindow() { InitializeComponent(); InitLocal(); }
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
    string CurBook() { var b = QueryLocal("SELECT id FROM cache_books WHERE deleted=0 AND enabled=1 LIMIT 1"); return b.Count > 0 ? (string)b[0]["id"]! : ""; }

    async void OnLogin(object sender, RoutedEventArgs e)
    {
        _server = ServerBox.Text.Trim().TrimEnd('/');
        _user = UserBox.Text.Trim();
        ExecLocal("INSERT INTO meta(k,v) VALUES('server',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", _server));
        try
        {
            var resp = await _http.PostAsJsonAsync(_server + "/api/login", new { username = _user, password = PassBox.Password });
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
            if (u.Count > 0 && (string?)u[0]["pass_hash"] == Hash(PassBox.Password))
            { _userId = (string)u[0]["id"]!; EnterMain("离线（本地缓存）"); }
            else LoginMsg.Text = "连不上服务器，且本地无此账号缓存。请先联网登录一次。";
        }
    }
    void EnterMain(string mode)
    {
        LoginPanel.Visibility = Visibility.Collapsed; MainPanel.Visibility = Visibility.Visible;
        WhoText.Text = $"员工号 {_user} · {mode}";
        RefreshGrids();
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
        BooksGrid.ItemsSource = QueryLocal("SELECT company AS 公司, tax_no AS 税号, start_ym AS 启用, standard AS 准则, enabled AS 启用状态 FROM cache_books WHERE deleted=0").Select(d => new { 公司 = d["公司"], 税号 = d["税号"], 启用 = d["启用"], 准则 = d["准则"] }).ToList();
        SubjectsGrid.ItemsSource = QueryLocal("SELECT code AS 编码, name AS 名称, direction AS 方向 FROM cache_subjects WHERE deleted=0 ORDER BY code").Select(d => new { 编码 = d["编码"], 名称 = d["名称"], 方向 = d["方向"] }).ToList();
        var vrows = QueryLocal("SELECT id, vno AS 凭证号, vdate AS 日期, summary AS 摘要, status AS 状态, maker AS 制单 FROM cache_vouchers WHERE deleted=0 ORDER BY vdate DESC");
        _voucherIds = vrows.Select(d => (string)d["id"]!).ToList();
        VouchersGrid.ItemsSource = vrows.Select(d => new { 凭证号 = d["凭证号"], 日期 = d["日期"], 摘要 = d["摘要"], 状态 = d["状态"], 制单 = d["制单"] }).ToList();
        ArapGrid.ItemsSource = QueryLocal("SELECT partner_name AS 往来单位, kind AS 类型, amount AS 金额, settled AS 已核销, due_date AS 到期日 FROM cache_arap WHERE deleted=0 ORDER BY due_date").Select(d => new { 往来单位 = d["往来单位"], 类型 = d["类型"], 金额 = d["金额"], 已核销 = d["已核销"], 到期日 = d["到期日"] }).ToList();
        InvGrid.ItemsSource = QueryLocal("SELECT kind AS 类型, inv_no AS 发票号, partner_name AS 往来单位, amount AS 金额, tax AS 税额 FROM cache_invoices WHERE deleted=0 ORDER BY inv_date DESC").Select(d => new { 类型 = d["类型"], 发票号 = d["发票号"], 往来单位 = d["往来单位"], 金额 = d["金额"], 税额 = d["税额"] }).ToList();
        StockGrid.ItemsSource = QueryLocal("SELECT product_name AS 商品, kind AS 类型, qty AS 数量, price AS 单价, mdate AS 日期 FROM cache_stock WHERE deleted=0 ORDER BY mdate DESC").Select(d => new { 商品 = d["商品"], 类型 = d["类型"], 数量 = d["数量"], 单价 = d["单价"], 日期 = d["日期"] }).ToList();
        PayrollGrid.ItemsSource = QueryLocal("SELECT ym AS 月份, user_name AS 员工, base AS 基本工资, bonus AS 奖金, net AS 实发, status AS 状态 FROM cache_payroll WHERE deleted=0 ORDER BY ym DESC").Select(d => new { 月份 = d["月份"], 员工 = d["员工"], 基本工资 = d["基本工资"], 奖金 = d["奖金"], 实发 = d["实发"], 状态 = d["状态"] }).ToList();
        UsersGrid.ItemsSource = QueryLocal("SELECT username AS 员工号, name AS 姓名, role_id AS 角色, enabled AS 启用 FROM cache_users WHERE deleted=0").Select(d => new { 员工号 = d["员工号"], 姓名 = d["姓名"], 角色 = d["角色"], 启用 = d["启用"] }).ToList();
    }
    void OnNewBook(object sender, RoutedEventArgs e)
    {
        var name = BookNameBox.Text.Trim(); if (name == "") { MessageBox.Show("请输入公司名称"); return; }
        var id = Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_books(id,company,tax_no,start_ym,standard,enabled,version,deleted) VALUES($id,$c,'',$ym,'小企业会计准则',1,1,0)", ("$id", id), ("$c", name), ("$ym", DateTime.Now.ToString("yyyy-MM")));
        QueueChange("books", new() { ["id"] = id, ["company"] = name, ["tax_no"] = "", ["start_ym"] = DateTime.Now.ToString("yyyy-MM"), ["standard"] = "小企业会计准则", ["enabled"] = "1" });
        RefreshGrids();
    }
    void OnNewSubject(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        var id = Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_subjects(id,book_id,code,name,direction,version,deleted) VALUES($id,$b,$c,$n,'借',1,0)", ("$id", id), ("$b", book), ("$c", SubjCodeBox.Text.Trim()), ("$n", SubjNameBox.Text.Trim()));
        QueueChange("subjects", new() { ["id"] = id, ["book_id"] = book, ["code"] = SubjCodeBox.Text.Trim(), ["name"] = SubjNameBox.Text.Trim(), ["direction"] = "借" });
        RefreshGrids();
    }
    void OnNewVoucher(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (!double.TryParse(VAmountBox.Text, out var amt) || amt <= 0) { MessageBox.Show("金额不正确"); return; }
        var id = Guid.NewGuid().ToString("N");
        var ym = DateTime.Now.ToString("yyyy-MM"); var vno = "记-" + DateTime.Now.ToString("HHmmss");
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
            ("$id", id), ("$bk", book), ("$ym", DateTime.Now.ToString("yyyy-MM")), ("$n", PayNameBox.Text.Trim()), ("$b", b), ("$bo", bo), ("$t", tax), ("$s", soc), ("$net", net));
        QueueChange("payroll", new() { ["id"] = id, ["book_id"] = book, ["ym"] = DateTime.Now.ToString("yyyy-MM"), ["user_id"] = "", ["user_name"] = PayNameBox.Text.Trim(), ["base"] = b.ToString(), ["bonus"] = bo.ToString(), ["deduct"] = "0", ["tax"] = tax.ToString(), ["social"] = soc.ToString(), ["net"] = net.ToString(), ["status"] = "draft" });
        RefreshGrids();
    }
    async void OnCreateUser(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("新建员工需联网（管理员操作）"); return; }
        var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/users/create") { Content = JsonContent.Create(new { username = NewUserBox.Text.Trim(), name = NewNameBox.Text.Trim(), password = NewPassBox.Text.Trim(), role_id = "" }) };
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
}
