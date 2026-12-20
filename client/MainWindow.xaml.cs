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
            // 推送 Outbox
            var ob = QueryLocal("SELECT id, payload FROM outbox ORDER BY id");
            foreach (var row in ob)
            {
                var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/sync/push") { Content = new StringContent((string)row["payload"]!, Encoding.UTF8, "application/json") };
                req.Headers.Add("X-Token", _token);
                var r = await _http.SendAsync(req);
                if (r.IsSuccessStatusCode) ExecLocal("DELETE FROM outbox WHERE id=$id", ("$id", row["id"]));
            }
            // 拉取增量
            var req2 = new HttpRequestMessage(HttpMethod.Get, $"{_server}/api/sync/pull?since={_watermark}");
            req2.Headers.Add("X-Token", _token);
            var doc = JsonDocument.Parse(await (await _http.SendAsync(req2)).Content.ReadAsStringAsync()).RootElement;
            if (!doc.GetProperty("ok").GetBoolean()) { SyncText.Text = "同步失败：" + doc.GetProperty("err").GetString(); return; }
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
                var ps = cols.Select(c => ("$" + c, (object?)(row.GetProperty(c).ValueKind == JsonValueKind.Null ? null : row.GetProperty(c).ValueKind == JsonValueKind.Number ? row.GetProperty(c).GetInt64() : row.GetProperty(c).GetString()))).ToArray();
                try { ExecLocal(sql, ps); } catch { }
            }
        }
        Upsert("users", "cache_users"); Upsert("books", "cache_books"); Upsert("subjects", "cache_subjects"); Upsert("vouchers", "cache_vouchers");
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
        VouchersGrid.ItemsSource = QueryLocal("SELECT vno AS 凭证号, vdate AS 日期, summary AS 摘要, status AS 状态, maker AS 制单 FROM cache_vouchers WHERE deleted=0 ORDER BY vdate DESC").Select(d => new { 凭证号 = d["凭证号"], 日期 = d["日期"], 摘要 = d["摘要"], 状态 = d["状态"], 制单 = d["制单"] }).ToList();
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
        var rows = QueryLocal("SELECT id FROM cache_vouchers WHERE status='draft' AND deleted=0 ORDER BY vdate DESC LIMIT 1");
        if (rows.Count == 0) { MessageBox.Show("没有待审核凭证"); return; }
        var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/vouchers/audit") { Content = JsonContent.Create(new { id = (string)rows[0]["id"]! }) };
        req.Headers.Add("X-Token", _token);
        await _http.SendAsync(req);
        await SyncAsync();
    }
}
