using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

// 夏种财务专业版 服务器端：ASP.NET Core 8 + SQLite(WAL)，单一权威数据源
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls("http://0.0.0.0:8866");
var app = builder.Build();

var baseDir = AppContext.BaseDirectory;
var dataDir = Path.Combine(baseDir, "xiazhang-pro-data");
Directory.CreateDirectory(dataDir);
var dbPath = Path.Combine(dataDir, "xiazhang-pro.db");
var connStr = $"Data Source={dbPath}";

// 备份接管：若存在 restore.db（上次恢复请求接收的快照），启动时接管为主库，旧库另存
var restorePath = Path.Combine(dataDir, "restore.db");
if (File.Exists(restorePath))
{
    try
    {
        if (File.Exists(dbPath)) File.Move(dbPath, Path.Combine(dataDir, $"pre-restore-{DateTime.Now:yyyyMMdd-HHmmss}.db"), true);
        foreach (var suf in new[] { "-wal", "-shm" }) { var f = dbPath + suf; if (File.Exists(f)) File.Delete(f); }
        File.Move(restorePath, dbPath, true);
        Console.WriteLine("已接管恢复快照 restore.db 为主库（旧库已另存 pre-restore-*.db）");
    }
    catch (Exception ex) { Console.WriteLine("恢复快照接管失败：" + ex.Message); }
}

SqliteConnection Open()
{
    var c = new SqliteConnection(connStr);
    c.Open();
    using var p = c.CreateCommand();
    p.CommandText = "PRAGMA journal_mode=WAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
    p.ExecuteNonQuery();
    return c;
}
void Exec(string sql, params (string, object?)[] ps)
{
    using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql;
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
    cmd.ExecuteNonQuery();
}
List<Dictionary<string, object?>> Query(string sql, params (string, object?)[] ps)
{
    using var c = Open(); using var cmd = c.CreateCommand(); cmd.CommandText = sql;
    foreach (var (n, v) in ps) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
    using var r = cmd.ExecuteReader();
    var rows = new List<Dictionary<string, object?>>();
    while (r.Read())
    {
        var d = new Dictionary<string, object?>();
        for (int i = 0; i < r.FieldCount; i++) d[r.GetName(i)] = r.IsDBNull(i) ? null : r.GetValue(i);
        rows.Add(d);
    }
    return rows;
}
string Hash(string pw) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("xzpro$" + pw))).ToLowerInvariant();
string Now() => DateTime.UtcNow.ToString("o");
var writeLock = new SemaphoreSlim(1, 1); // 写操作排队，保证 50 并发下 SQLite 安全

// ---------- 初始化表 ----------
Exec("""
CREATE TABLE IF NOT EXISTS users(id TEXT PRIMARY KEY, username TEXT UNIQUE, name TEXT, pass_hash TEXT, role_id TEXT, enabled INTEGER DEFAULT 1, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS roles(id TEXT PRIMARY KEY, name TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS role_perms(role_id TEXT, module TEXT, action TEXT, PRIMARY KEY(role_id, module, action));
CREATE TABLE IF NOT EXISTS books(id TEXT PRIMARY KEY, company TEXT, tax_no TEXT, start_ym TEXT, standard TEXT, enabled INTEGER DEFAULT 1, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS book_users(book_id TEXT, user_id TEXT, PRIMARY KEY(book_id, user_id));
CREATE TABLE IF NOT EXISTS subjects(id TEXT PRIMARY KEY, book_id TEXT, code TEXT, name TEXT, direction TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS vouchers(id TEXT PRIMARY KEY, book_id TEXT, ym TEXT, vno TEXT, vdate TEXT, summary TEXT, status TEXT DEFAULT 'draft', maker TEXT, checker TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS voucher_lines(id TEXT PRIMARY KEY, voucher_id TEXT, subject_code TEXT, subject_name TEXT, debit REAL DEFAULT 0, credit REAL DEFAULT 0, summary TEXT);
CREATE TABLE IF NOT EXISTS partners(id TEXT PRIMARY KEY, book_id TEXT, name TEXT, type TEXT, tax_no TEXT, contact TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS logs(id INTEGER PRIMARY KEY AUTOINCREMENT, t TEXT, username TEXT, action TEXT, detail TEXT);
CREATE TABLE IF NOT EXISTS sessions(token TEXT PRIMARY KEY, user_id TEXT, expires TEXT);
CREATE TABLE IF NOT EXISTS ar_ap_docs(id TEXT PRIMARY KEY, book_id TEXT, partner_id TEXT, partner_name TEXT, kind TEXT, doc_date TEXT, due_date TEXT, amount REAL, settled REAL DEFAULT 0, summary TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS settlements(id TEXT PRIMARY KEY, book_id TEXT, doc_id TEXT, sdate TEXT, amount REAL, method TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS invoices(id TEXT PRIMARY KEY, book_id TEXT, kind TEXT, inv_no TEXT, inv_date TEXT, partner_name TEXT, amount REAL, tax REAL, voucher_id TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS products(id TEXT PRIMARY KEY, book_id TEXT, code TEXT, name TEXT, unit TEXT, cost REAL DEFAULT 0, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS stock_moves(id TEXT PRIMARY KEY, book_id TEXT, product_id TEXT, product_name TEXT, kind TEXT, qty REAL, price REAL, mdate TEXT, summary TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS payroll(id TEXT PRIMARY KEY, book_id TEXT, ym TEXT, user_id TEXT, user_name TEXT, base REAL, bonus REAL, deduct REAL, tax REAL, social REAL, net REAL, status TEXT DEFAULT 'draft', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
""");
if (Query("SELECT id FROM users WHERE username='admin'").Count == 0)
{
    Exec("INSERT INTO roles(id,name,updated_at,updated_by) VALUES('role-admin','系统管理员',$t,'system')", ("$t", Now()));
    Exec("INSERT INTO users(id,username,name,pass_hash,role_id,updated_at,updated_by) VALUES('u-admin','admin','管理员',$h,'role-admin',$t,'system')",
        ("$h", Hash("admin123")), ("$t", Now()));
    foreach (var m in new[] { "books", "subjects", "vouchers", "ledger", "reports", "ar_ap", "invoices", "inventory", "payroll", "users", "roles", "backup", "logs" })
        foreach (var a in new[] { "view", "add", "edit", "delete", "audit", "print" })
            Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-admin',$m,$a)", ("$m", m), ("$a", a));
}
void Log(string user, string action, string detail = "") => Exec("INSERT INTO logs(t,username,action,detail) VALUES($t,$u,$a,$d)", ("$t", Now()), ("$u", user), ("$a", action), ("$d", detail));

// 全局同步序号：所有表的 version 统一取全局递增序号，客户端按水位拉取才不会漏掉新记录
Exec("CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY, v INTEGER)");
if (Query("SELECT v FROM meta WHERE k='seq'").Count == 0)
{
    var mx = Query("SELECT COALESCE(MAX(version),0) AS v FROM (SELECT version FROM users UNION ALL SELECT version FROM roles UNION ALL SELECT version FROM books UNION ALL SELECT version FROM subjects UNION ALL SELECT version FROM vouchers UNION ALL SELECT version FROM partners UNION ALL SELECT version FROM ar_ap_docs UNION ALL SELECT version FROM settlements UNION ALL SELECT version FROM invoices UNION ALL SELECT version FROM products UNION ALL SELECT version FROM stock_moves UNION ALL SELECT version FROM payroll)");
    Exec("INSERT INTO meta(k,v) VALUES('seq',$v)", ("$v", mx[0]["v"]));
}
long NextSeq()
{
    Exec("UPDATE meta SET v=v+1 WHERE k='seq'");
    return (long)Query("SELECT v FROM meta WHERE k='seq'")[0]["v"]!;
}
// 默认员工角色：新建员工默认归入此角色，保证员工能记账同步（管理员可在权限接口细化）
if (Query("SELECT id FROM roles WHERE id='role-employee'").Count == 0)
{
    Exec("INSERT INTO roles(id,name,updated_at,updated_by) VALUES('role-employee','普通员工',$t,'system')", ("$t", Now()));
    var empPerms = new Dictionary<string, string[]>
    {
        ["books"] = new[] { "view" }, ["subjects"] = new[] { "view", "add", "edit" },
        ["vouchers"] = new[] { "view", "add", "edit" }, ["ledger"] = new[] { "view" }, ["reports"] = new[] { "view" },
        ["ar_ap"] = new[] { "view", "add", "edit" }, ["invoices"] = new[] { "view", "add", "edit" },
        ["inventory"] = new[] { "view", "add", "edit" }, ["payroll"] = new[] { "view" }
    };
    foreach (var (m, acts) in empPerms)
        foreach (var a in acts)
            Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee',$m,$a)", ("$m", m), ("$a", a));
}

// ---------- 鉴权 ----------
Dictionary<string, object?>? Auth(HttpRequest req)
{
    var tok = req.Headers["X-Token"].FirstOrDefault();
    if (string.IsNullOrEmpty(tok)) return null;
    var s = Query("SELECT user_id, expires FROM sessions WHERE token=$t", ("$t", tok));
    if (s.Count == 0 || DateTime.Parse((string)s[0]["expires"]!) < DateTime.UtcNow) return null;
    var u = Query("SELECT * FROM users WHERE id=$id AND enabled=1 AND deleted=0", ("$id", s[0]["user_id"]));
    return u.Count > 0 ? u[0] : null;
}
bool Can(Dictionary<string, object?> u, string module, string action)
{
    if ((string?)u["role_id"] == "role-admin") return true;
    return Query("SELECT 1 FROM role_perms WHERE role_id=$r AND module=$m AND action=$a", ("$r", u["role_id"]), ("$m", module), ("$a", action)).Count > 0;
}
object Deny() => new { ok = false, err = "无权限" };
object NeedLogin() => new { ok = false, err = "未登录或登录过期" };

app.MapGet("/", () => Results.Content("<html><meta charset=utf-8><title>夏种财务专业版服务器</title><body style='font-family:sans-serif;padding:40px'><h2>夏种财务专业版 · 服务器运行中 ✅</h2><p>这个地址是给<b>员工客户端程序</b>填的，不用在浏览器里操作。</p><p>请在员工电脑打开 XiazhangPro.Client.exe，服务器地址填本机局域网 IP:8866（如 http://192.168.1.10:8866），员工号 admin 登录。</p></body></html>", "text/html"));
app.MapGet("/api/health", () => Results.Json(new { ok = true, app = "夏种财务专业版服务器", version = "0.3.2" }));
app.MapPost("/api/login", async (HttpRequest req) =>
{
    var body = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var u = Query("SELECT * FROM users WHERE lower(username)=lower($u) AND deleted=0", ("$u", body.GetValueOrDefault("username", "")));
    if (u.Count == 0) return Results.Json(new { ok = false, err = "账号不存在" });
    if ((long)(u[0]["enabled"] ?? 1L) == 0) return Results.Json(new { ok = false, err = "账号已停用" });
    if ((string?)u[0]["pass_hash"] != Hash(body.GetValueOrDefault("password", ""))) return Results.Json(new { ok = false, err = "密码不正确" });
    var tok = Guid.NewGuid().ToString("N");
    Exec("INSERT INTO sessions(token,user_id,expires) VALUES($t,$u,$e)", ("$t", tok), ("$u", u[0]["id"]), ("$e", DateTime.UtcNow.AddDays(7).ToString("o")));
    Log((string)u[0]["username"]!, "登录");
    var perms = Query("SELECT module, action FROM role_perms WHERE role_id=$r", ("$r", u[0]["role_id"]));
    return Results.Json(new { ok = true, token = tok, user = new { id = u[0]["id"], username = u[0]["username"], name = u[0]["name"], role_id = u[0]["role_id"] }, perms });
});
app.MapPost("/api/logout", (HttpRequest req) => { Exec("DELETE FROM sessions WHERE token=$t", ("$t", req.Headers["X-Token"].FirstOrDefault() ?? "")); return Results.Json(new { ok = true }); });

// 通用 CRUD（带版本与软删，供同步）
string[] Tables = { "users", "roles", "books", "subjects", "vouchers", "partners", "ar_ap_docs", "settlements", "invoices", "products", "stock_moves", "payroll" };
app.MapGet("/api/sync/pull", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    long since = long.TryParse(req.Query["since"], out var s) ? s : 0;
    var data = new Dictionary<string, object>();
    foreach (var t in Tables)
        data[t] = Query($"SELECT * FROM {t} WHERE version>$s ORDER BY version", ("$s", since));
    data["voucher_lines"] = Query("SELECT * FROM voucher_lines");
    data["role_perms"] = Query("SELECT * FROM role_perms");
    data["book_users"] = Query("SELECT * FROM book_users");
    var seqRow = Query("SELECT v FROM meta WHERE k='seq'");
    long curSeq = seqRow.Count > 0 ? (long)seqRow[0]["v"]! : 0;
    return Results.Json(new { ok = true, version = curSeq, data });
});
app.MapPost("/api/sync/push", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    var body = await req.ReadFromJsonAsync<PushBody>();
    if (body?.Changes == null) return Results.Json(new { ok = false, err = "无变更" });
    await writeLock.WaitAsync();
    try
    {
        int applied = 0;
        foreach (var ch in body.Changes)
        {
            if (!Tables.Contains(ch.Table)) continue;
            var module = ch.Table == "users" ? "users" : ch.Table == "roles" ? "roles" : ch.Table == "books" ? "books" : ch.Table == "subjects" ? "subjects" : ch.Table == "vouchers" ? "vouchers" : ch.Table == "invoices" ? "invoices" : ch.Table == "products" || ch.Table == "stock_moves" ? "inventory" : ch.Table == "payroll" ? "payroll" : "ar_ap";
            var action = ch.Deleted ? "delete" : "edit";
            if (!Can(u, module, action) && !Can(u, module, "add")) continue;
            var cols = ch.Fields.Keys.Where(k => k.All(c => char.IsLetterOrDigit(c) || c == '_')).ToList();
            if (cols.Count == 0 || !ch.Fields.ContainsKey("id")) continue;
            long newVer = NextSeq(); // 全局序号，保证其他客户端按水位拉取不漏新记录
            var allCols = cols.Concat(new[] { "version", "updated_at", "updated_by", "deleted" }).Distinct().ToList();
            var sql = $"INSERT INTO {ch.Table}({string.Join(",", allCols)}) VALUES({string.Join(",", allCols.Select(c => "$" + c))}) " +
                      $"ON CONFLICT(id) DO UPDATE SET {string.Join(",", allCols.Where(c => c != "id").Select(c => $"{c}=$" + c))}";
            var ps = allCols.Select(c => ("$" + c, (object?)(c == "version" ? newVer : c == "updated_at" ? Now() : c == "updated_by" ? u["username"] : c == "deleted" ? (ch.Deleted ? 1L : 0L) : ch.Fields.GetValueOrDefault(c)))).ToArray();
            Exec(sql, ps);
            if (ch.Table == "vouchers" && ch.Lines != null)
            {
                Exec("DELETE FROM voucher_lines WHERE voucher_id=$v", ("$v", ch.Fields["id"]));
                foreach (var ln in ch.Lines)
                    Exec("INSERT INTO voucher_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary) VALUES($id,$v,$c,$n,$d,$cr,$s)",
                        ("$id", ln.GetValueOrDefault("id", Guid.NewGuid().ToString("N"))), ("$v", ch.Fields["id"]),
                        ("$c", ln.GetValueOrDefault("subject_code", "")), ("$n", ln.GetValueOrDefault("subject_name", "")),
                        ("$d", double.TryParse(ln.GetValueOrDefault("debit", "0"), out var dv) ? dv : 0),
                        ("$cr", double.TryParse(ln.GetValueOrDefault("credit", "0"), out var cv) ? cv : 0),
                        ("$s", ln.GetValueOrDefault("summary", "")));
            }
            applied++;
        }
        Log((string)u["username"]!, "同步推送", $"应用 {applied} 条");
        return Results.Json(new { ok = true, applied });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/vouchers/audit", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "vouchers", "audit")) return Results.Json(Deny());
    var body = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    await writeLock.WaitAsync();
    try
    {
        Exec("UPDATE vouchers SET status='audited', checker=$c, version=$ver, updated_at=$t, updated_by=$u WHERE id=$id AND status='draft'",
            ("$c", u["username"]), ("$ver", NextSeq()), ("$t", Now()), ("$u", u["username"]), ("$id", body.GetValueOrDefault("id", "")));
        Log((string)u["username"]!, "审核凭证", body.GetValueOrDefault("id", ""));
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});
app.MapGet("/api/logs", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "logs", "view")) return Results.Json(Deny());
    return Results.Json(new { ok = true, logs = Query("SELECT * FROM logs ORDER BY id DESC LIMIT 500") });
});
app.MapPost("/api/backup", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "backup", "add")) return Results.Json(Deny());
    var name = $"backup-{DateTime.Now:yyyyMMdd-HHmmss-fff}.db";
    var dest = Path.Combine(dataDir, name);
    using (var c = Open()) { using var cmd = c.CreateCommand(); cmd.CommandText = $"VACUUM INTO '{dest.Replace("'", "''")}'"; cmd.ExecuteNonQuery(); }
    Log((string)u["username"]!, "备份数据库", name);
    return Results.Json(new { ok = true, file = name });
});


// ---------- 二期：应收应付/发票 报表 ----------
app.MapGet("/api/reports/aging", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "ar_ap", "view")) return Results.Json(Deny());
    var book = req.Query["book"].FirstOrDefault() ?? "";
    var rows = Query("SELECT partner_name, kind, SUM(amount-settled) AS balance, MIN(due_date) AS earliest_due FROM ar_ap_docs WHERE book_id=$b AND deleted=0 AND amount>settled GROUP BY partner_name, kind", ("$b", book));
    return Results.Json(new { ok = true, rows });
});
app.MapGet("/api/reports/balance", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "ledger", "view")) return Results.Json(Deny());
    var book = req.Query["book"].FirstOrDefault() ?? "";
    var rows = Query("SELECT l.subject_code, l.subject_name, SUM(l.debit) AS debit, SUM(l.credit) AS credit FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.book_id=$b AND v.deleted=0 AND v.status='audited' GROUP BY l.subject_code, l.subject_name ORDER BY l.subject_code", ("$b", book));
    return Results.Json(new { ok = true, rows });
});
// ---------- 四期：员工/角色权限管理 ----------
app.MapPost("/api/users/create", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "users", "add")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var uname = b.GetValueOrDefault("username", "").Trim();
    if (uname == "") return Results.Json(new { ok = false, err = "员工号不能为空" });
    if (Query("SELECT id FROM users WHERE lower(username)=lower($u)", ("$u", uname)).Count > 0)
        return Results.Json(new { ok = false, err = "员工号已存在" });
    var roleId = b.GetValueOrDefault("role_id", "");
    if (string.IsNullOrWhiteSpace(roleId)) roleId = "role-employee"; // 默认普通员工角色，保证能记账同步
    await writeLock.WaitAsync();
    try
    {
        var id = Guid.NewGuid().ToString("N");
        Exec("INSERT INTO users(id,username,name,pass_hash,role_id,enabled,version,updated_at,updated_by) VALUES($id,$un,$n,$h,$r,1,$ver,$t,$by)",
            ("$id", id), ("$un", uname), ("$n", b.GetValueOrDefault("name", "")), ("$h", Hash(b.GetValueOrDefault("password", "123456"))), ("$r", roleId), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]));
        Log((string)u["username"]!, "新建员工", uname);
        return Results.Json(new { ok = true, id });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/users/password", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var target = b.GetValueOrDefault("user_id", (string)u["id"]!);
    if (target != (string)u["id"]! && !Can(u, "users", "edit")) return Results.Json(Deny());
    await writeLock.WaitAsync();
    try
    {
        Exec("UPDATE users SET pass_hash=$h, version=$ver, updated_at=$t WHERE id=$id", ("$h", Hash(b.GetValueOrDefault("password", ""))), ("$ver", NextSeq()), ("$t", Now()), ("$id", target));
        Log((string)u["username"]!, "修改密码", target);
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/roles/perms", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "roles", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<RolePermsBody>();
    if (b == null) return Results.Json(new { ok = false, err = "参数错误" });
    await writeLock.WaitAsync();
    try
    {
        Exec("INSERT INTO roles(id,name,version,updated_at,updated_by) VALUES($id,$n,$ver,$t,$by) ON CONFLICT(id) DO UPDATE SET name=$n, version=$ver, updated_at=$t",
            ("$id", b.RoleId), ("$n", b.RoleName), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]));
        Exec("DELETE FROM role_perms WHERE role_id=$r", ("$r", b.RoleId));
        foreach (var p in b.Perms ?? new()) Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES($r,$m,$a)", ("$r", b.RoleId), ("$m", p.Module), ("$a", p.Action));
        Log((string)u["username"]!, "设置角色权限", b.RoleName);
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/books/assign", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "books", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<AssignBody>();
    if (b == null) return Results.Json(new { ok = false, err = "参数错误" });
    await writeLock.WaitAsync();
    try
    {
        Exec("DELETE FROM book_users WHERE book_id=$b", ("$b", b.BookId));
        foreach (var uid in b.UserIds ?? new()) Exec("INSERT OR IGNORE INTO book_users(book_id,user_id) VALUES($b,$u)", ("$b", b.BookId), ("$u", uid));
        Log((string)u["username"]!, "分配账套", b.BookId);
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});
// ---------- 四期：备份快照/接管 ----------
app.MapGet("/api/backup/snapshot", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "backup", "view")) return Results.Json(Deny());
    var dest = Path.Combine(dataDir, "snapshot.db");
    if (File.Exists(dest)) File.Delete(dest); // VACUUM INTO 目标已存在会报错，先删旧快照
    using (var c = Open()) { using var cmd = c.CreateCommand(); cmd.CommandText = $"VACUUM INTO '{dest.Replace("'", "''")}'"; cmd.ExecuteNonQuery(); }
    return Results.File(File.ReadAllBytes(dest), "application/octet-stream", $"xiazhang-snapshot-{DateTime.Now:yyyyMMdd-HHmmss}.db");
});
app.MapPost("/api/backup/restore", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if ((string?)u["role_id"] != "role-admin") return Results.Json(Deny());
    var dest = Path.Combine(dataDir, "restore.db");
    await using (var fs = File.Create(dest)) await req.Body.CopyToAsync(fs);
    Log((string)u["username"]!, "恢复备份", "快照已接收，重启服务器后生效");
    return Results.Json(new { ok = true, note = "快照已接收，重启服务器后自动接管" });
});
Console.WriteLine("==================================================");
Console.WriteLine("夏种财务专业版 服务器端已启动");
Console.WriteLine("局域网地址: http://<本机IP>:8866  数据文件: " + dbPath);
Console.WriteLine("初始管理员: admin / admin123（登录后请修改密码）");
Console.WriteLine("关闭此窗口即停止服务器。");

Console.WriteLine("==================================================");
app.Run();

record PushBody(List<Change>? Changes);
record RolePermsBody(string RoleId, string RoleName, List<PermItem>? Perms);
record PermItem(string Module, string Action);
record AssignBody(string BookId, List<string>? UserIds);
record Change(string Table, Dictionary<string, string> Fields, bool Deleted, List<Dictionary<string, string>>? Lines);
