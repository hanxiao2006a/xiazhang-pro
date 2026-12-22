using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

// 夏种财务专业版 服务器端：ASP.NET Core 8 + SQLite(WAL)，单一权威数据源
// 端口配置：默认 8866；服务器管理界面可改 server.ini（与服务器程序同目录，port=端口），重启生效；--port=端口 / 环境变量 XIAZHANG_PORT 优先
var serverBaseDir = AppContext.BaseDirectory;
int serverPort = 8866;
try
{
    var iniPath = Path.Combine(serverBaseDir, "server.ini");
    if (File.Exists(iniPath))
        foreach (var line in File.ReadAllLines(iniPath))
        {
            var t = line.Trim();
            if (t.StartsWith("port=", StringComparison.OrdinalIgnoreCase) && int.TryParse(t.Substring(5).Trim(), out var ip) && ip >= 1 && ip <= 65535) serverPort = ip;
        }
    if (int.TryParse(Environment.GetEnvironmentVariable("XIAZHANG_PORT"), out var ep) && ep >= 1 && ep <= 65535) serverPort = ep;
    foreach (var a in args)
        if (a.StartsWith("--port=") && int.TryParse(a.Substring(7), out var ap) && ap >= 1 && ap <= 65535) serverPort = ap;
}
catch { /* 配置读失败用默认端口，不阻止启动 */ }
var serverStartTime = DateTime.Now;
var builder = WebApplication.CreateBuilder(args);
builder.WebHost.UseUrls($"http://0.0.0.0:{serverPort}");
builder.WebHost.ConfigureKestrel(o => o.Limits.MaxRequestBodySize = 60 * 1024 * 1024); // 聊天文件上传上限 50MB + 余量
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
CREATE TABLE IF NOT EXISTS periods(id TEXT PRIMARY KEY, book_id TEXT, ym TEXT, locked INTEGER DEFAULT 0, transfer_voucher_id TEXT, closed_by TEXT, closed_at TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS user_perms(user_id TEXT, module TEXT, action TEXT, PRIMARY KEY(user_id, module, action));
CREATE TABLE IF NOT EXISTS chat_messages(id TEXT PRIMARY KEY, sender TEXT, sender_name TEXT, text TEXT, created TEXT);
CREATE TABLE IF NOT EXISTS chat_files(id TEXT PRIMARY KEY, sender TEXT, sender_name TEXT, name TEXT, size INTEGER, stored TEXT, created TEXT);
CREATE TABLE IF NOT EXISTS payroll(id TEXT PRIMARY KEY, book_id TEXT, ym TEXT, user_id TEXT, user_name TEXT, base REAL, bonus REAL, deduct REAL, tax REAL, social REAL, net REAL, status TEXT DEFAULT 'draft', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS fixed_assets(id TEXT PRIMARY KEY, book_id TEXT, code TEXT, name TEXT, category TEXT, original REAL DEFAULT 0, residual_rate REAL DEFAULT 0.05, years REAL DEFAULT 5, method TEXT DEFAULT '年限平均法', start_ym TEXT, dept TEXT, status TEXT DEFAULT '在用', accum_dep REAL DEFAULT 0, disposed_ym TEXT, disposal_income REAL DEFAULT 0, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS asset_depr(id TEXT PRIMARY KEY, book_id TEXT, asset_id TEXT, ym TEXT, amount REAL DEFAULT 0, voucher_id TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS bank_statements(id TEXT PRIMARY KEY, book_id TEXT, subject_code TEXT, entry_date TEXT, summary TEXT, income REAL DEFAULT 0, expense REAL DEFAULT 0, balance REAL DEFAULT 0, matched INTEGER DEFAULT 0, matched_line_id TEXT, source TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS aux_items(id TEXT PRIMARY KEY, book_id TEXT, category TEXT, code TEXT, name TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
""");
// v0.3.6 三大板块迁移：科目挂辅助类别、凭证分录辅助项（旧库自动补列，旧凭证辅助为空兼容）
if (Query("SELECT name FROM pragma_table_info('subjects') WHERE name='aux_category'").Count == 0)
    Exec("ALTER TABLE subjects ADD COLUMN aux_category TEXT DEFAULT ''");
foreach (var col in new[] { "aux_category", "aux_item_id", "aux_item_name" })
    if (Query($"SELECT name FROM pragma_table_info('voucher_lines') WHERE name='{col}'").Count == 0)
        Exec($"ALTER TABLE voucher_lines ADD COLUMN {col} TEXT DEFAULT ''");
// 数据接口：银行流水对方户名列（旧库自动补列）
if (Query("SELECT name FROM pragma_table_info('bank_statements') WHERE name='partner_name'").Count == 0)
    Exec("ALTER TABLE bank_statements ADD COLUMN partner_name TEXT DEFAULT ''");
foreach (var m in new[] { "assets", "cashier", "aux" })
    foreach (var a in new[] { "view", "add", "edit", "delete", "audit", "print" })
        Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-admin',$m,$a)", ("$m", m), ("$a", a));
foreach (var m in new[] { "assets", "cashier", "aux" })
    foreach (var a in new[] { "view", "add", "edit" })
        Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee',$m,$a)", ("$m", m), ("$a", a));
// 管理员角色与权限（全新库种子；旧库已存在则不重复建）
if (Query("SELECT id FROM roles WHERE id='role-admin'").Count == 0)
    Exec("INSERT INTO roles(id,name,updated_at,updated_by) VALUES('role-admin','系统管理员',$t,'system')", ("$t", Now()));
foreach (var m in new[] { "books", "subjects", "vouchers", "ledger", "reports", "ar_ap", "invoices", "inventory", "payroll", "users", "roles", "backup", "logs" })
    foreach (var a in new[] { "view", "add", "edit", "delete", "audit", "print" })
        Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-admin',$m,$a)", ("$m", m), ("$a", a));
// v0.3.4: subjects 增加期初余额列（旧库自动补列）
if (Query("SELECT name FROM pragma_table_info('subjects') WHERE name='opening'").Count == 0)
    Exec("ALTER TABLE subjects ADD COLUMN opening REAL DEFAULT 0");
// v0.3.4: 补齐结账/聊天/导出模块权限（已有角色也生效）
foreach (var a in new[] { "view", "add", "edit", "delete", "audit", "print" })
    foreach (var m in new[] { "close", "chat", "export" })
        Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-admin',$m,$a)", ("$m", m), ("$a", a));
foreach (var (m, acts) in new Dictionary<string, string[]> { ["close"] = new[] { "view" }, ["chat"] = new[] { "view", "add" }, ["export"] = new[] { "view" } })
    foreach (var a in acts)
        Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee',$m,$a)", ("$m", m), ("$a", a));
var serverLogPath = Path.Combine(dataDir, "server.log");
try { var lf = new FileInfo(serverLogPath); if (lf.Exists && lf.Length > 5 * 1024 * 1024) File.Move(serverLogPath, serverLogPath + ".old", true); } catch { }
var fileLogLock = new object();
void FileLog(string msg)
{
    try { lock (fileLogLock) File.AppendAllText(serverLogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {msg}\n"); } catch { }
}
void Log(string user, string action, string detail = "")
{
    Exec("INSERT INTO logs(t,username,action,detail) VALUES($t,$u,$a,$d)", ("$t", Now()), ("$u", user), ("$a", action), ("$d", detail));
    FileLog($"[{user}] {action} {detail}".TrimEnd());
}

// 全局同步序号：所有表的 version 统一取全局递增序号，客户端按水位拉取才不会漏掉新记录
Exec("CREATE TABLE IF NOT EXISTS meta(k TEXT PRIMARY KEY, v INTEGER)");
if (Query("SELECT v FROM meta WHERE k='seq'").Count == 0)
{
    var mx = Query("SELECT COALESCE(MAX(version),0) AS v FROM (SELECT version FROM users UNION ALL SELECT version FROM roles UNION ALL SELECT version FROM books UNION ALL SELECT version FROM subjects UNION ALL SELECT version FROM vouchers UNION ALL SELECT version FROM partners UNION ALL SELECT version FROM ar_ap_docs UNION ALL SELECT version FROM settlements UNION ALL SELECT version FROM invoices UNION ALL SELECT version FROM products UNION ALL SELECT version FROM stock_moves UNION ALL SELECT version FROM payroll UNION ALL SELECT version FROM fixed_assets UNION ALL SELECT version FROM asset_depr UNION ALL SELECT version FROM bank_statements UNION ALL SELECT version FROM aux_items)");
    Exec("INSERT INTO meta(k,v) VALUES('seq',$v)", ("$v", mx[0]["v"]));
}
long NextSeq()
{
    Exec("UPDATE meta SET v=v+1 WHERE k='seq'");
    return (long)Query("SELECT v FROM meta WHERE k='seq'")[0]["v"]!;
}
// 初始管理员密码（Han 指定）：hecunzhen 与 HTML 版管理员相同；admin 为 admin123。
// 一键重置（设置页按钮 / --reset-admin）恢复为这两个初始密码；平时改密码后保留，服务器启动不再自动重置。
const string HecunzhenInitPw = "nanbate1";
const string AdminInitPw = "admin123";
void EnsureAdmin(string username, string id, string initPw, bool resetPw, string by)
{
    var rows = Query("SELECT id FROM users WHERE username=$u", ("$u", username));
    if (rows.Count == 0)
    {
        Exec("INSERT INTO users(id,username,name,pass_hash,role_id,enabled,version,updated_at,updated_by,deleted) VALUES($id,$u,'管理员',$h,'role-admin',1,$ver,$t,$by,0)",
            ("$id", id), ("$u", username), ("$h", Hash(initPw)), ("$ver", NextSeq()), ("$t", Now()), ("$by", by));
        Log(by, "seed-admin", $"管理员 {username} 已创建（初始密码）");
    }
    else if (resetPw)
    {
        Exec("UPDATE users SET pass_hash=$h, role_id='role-admin', enabled=1, deleted=0, version=$ver, updated_at=$t, updated_by=$by WHERE username=$u",
            ("$h", Hash(initPw)), ("$ver", NextSeq()), ("$t", Now()), ("$by", by), ("$u", username));
        Exec("DELETE FROM sessions WHERE user_id IN (SELECT id FROM users WHERE username=$u)", ("$u", username));
    }
    else
    {
        // 仅确保管理员角色/启用/未删除，不动密码（改后保留）
        Exec("UPDATE users SET role_id='role-admin', enabled=1, deleted=0, version=$ver, updated_at=$t, updated_by=$by WHERE username=$u AND (role_id<>'role-admin' OR enabled<>1 OR deleted<>0)",
            ("$ver", NextSeq()), ("$t", Now()), ("$by", by), ("$u", username));
    }
}
void ResetAdminPasswords(string by)
{
    EnsureAdmin("hecunzhen", "u-hecunzhen", HecunzhenInitPw, true, by);
    EnsureAdmin("admin", "u-admin", AdminInitPw, true, by);
    Log(by, "reset-admin-password", "一键重置管理员密码：hecunzhen 与 admin 已恢复初始密码");
}

// 初始管理员 hecunzhen（与 HTML 版管理员一致，Han 指定）：全新库种子此账号；
// 旧库（v0.3.2/v0.3.3）启动迁移时若该账号不存在自动补建为管理员，已存在则不动其密码。
EnsureAdmin("hecunzhen", "u-hecunzhen", HecunzhenInitPw, false, "system");
// 原 admin 管理员保留不删（Han 指定）：确保账号存在（不存在则以初始密码 admin123 创建）；
// 已存在则不动密码——改密码后保留，服务器启动不再自动重置（重置走一键按钮/--reset-admin）。
EnsureAdmin("admin", "u-admin", AdminInitPw, false, "system");
// 本机兜底：忘了管理员密码登不进去时，在服务器电脑以 --reset-admin 启动一次即重置两个管理员为初始密码。
if (args.Contains("--reset-admin"))
{
    ResetAdminPasswords("console");
    Console.WriteLine("已一键重置管理员密码：hecunzhen 与 admin 已恢复初始密码，请登录后立即修改密码。");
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
    // v0.3.4 员工细粒度权限：该员工设过专属权限则以专属为准，否则用角色权限
    if (Query("SELECT 1 FROM user_perms WHERE user_id=$u LIMIT 1", ("$u", u["id"])).Count > 0)
        return Query("SELECT 1 FROM user_perms WHERE user_id=$u AND module=$m AND action=$a", ("$u", u["id"]), ("$m", module), ("$a", action)).Count > 0;
    return Query("SELECT 1 FROM role_perms WHERE role_id=$r AND module=$m AND action=$a", ("$r", u["role_id"]), ("$m", module), ("$a", action)).Count > 0;
}
bool PeriodLocked(string bookId, string ym) =>
    Query("SELECT 1 FROM periods WHERE book_id=$b AND ym=$y AND locked=1 AND deleted=0", ("$b", bookId), ("$y", ym)).Count > 0;
object Deny() => new { ok = false, err = "无权限" };
object NeedLogin() => new { ok = false, err = "未登录或登录过期" };

app.MapGet("/", () => Results.Content($"<html><meta charset=utf-8><title>夏种财务专业版服务器</title><body style='font-family:sans-serif;padding:40px'><h2>夏种财务专业版 · 服务器运行中 ✅</h2><p>这个地址是给<b>员工客户端程序</b>填的，不用在浏览器里操作。</p><p>请在员工电脑打开 XiazhangPro.Client.exe，服务器地址填本机局域网 IP:{serverPort}（如 http://192.168.1.10:{serverPort}），员工号 hecunzhen 或 admin 登录。</p><p>服务器的启动/停止/端口/备份等管理，请在管理员电脑打开「夏种财务服务器管理」图形界面。</p></body></html>", "text/html"));
app.MapGet("/api/health", () => Results.Json(new { ok = true, app = "夏种财务专业版服务器", version = "0.3.9", port = serverPort }));

// ---------- 本机管理接口（仅 127.0.0.1 回环，服务器图形管理界面专用；局域网其他电脑访问一律拒绝） ----------
bool IsLoopback(HttpRequest req)
{
    var ip = req.HttpContext.Connection.RemoteIpAddress;
    return ip != null && System.Net.IPAddress.IsLoopback(ip);
}
object LocalDeny() => new { ok = false, err = "本机管理接口仅允许服务器本机访问" };
app.MapGet("/api/local/status", (HttpRequest req) =>
{
    if (!IsLoopback(req)) return Results.Json(LocalDeny());
    long SizeOf(string f) { try { var fi = new FileInfo(f); return fi.Exists ? fi.Length : 0; } catch { return 0; } }
    long dataTotal = 0; string lastBackup = ""; DateTime lastBackupTime = DateTime.MinValue;
    try
    {
        foreach (var f in Directory.GetFiles(dataDir))
        {
            dataTotal += SizeOf(f);
            var n = Path.GetFileName(f);
            if (n.StartsWith("backup-") && n.EndsWith(".db")) { var t = File.GetLastWriteTime(f); if (t > lastBackupTime) { lastBackupTime = t; lastBackup = n; } }
        }
    }
    catch { }
    var nowIso = DateTime.UtcNow.ToString("o");
    var online = Query("SELECT DISTINCT u.username AS username, u.name AS name FROM sessions s JOIN users u ON u.id=s.user_id WHERE s.expires>$now AND u.deleted=0 ORDER BY u.username", ("$now", nowIso));
    var sessionCount = Query("SELECT COUNT(*) AS c FROM sessions WHERE expires>$now", ("$now", nowIso))[0]["c"];
    return Results.Json(new
    {
        ok = true, app = "夏种财务专业版服务器", version = "0.3.9", port = serverPort,
        listen = $"0.0.0.0:{serverPort}", startTime = serverStartTime.ToString("yyyy-MM-dd HH:mm:ss"),
        uptimeSeconds = (long)(DateTime.Now - serverStartTime).TotalSeconds,
        dataDir, dbPath, dbSize = SizeOf(dbPath) + SizeOf(dbPath + "-wal") + SizeOf(dbPath + "-shm"),
        dataDirSize = dataTotal, logPath = serverLogPath,
        books = Query("SELECT COUNT(*) AS c FROM books WHERE deleted=0")[0]["c"],
        users = Query("SELECT COUNT(*) AS c FROM users WHERE deleted=0")[0]["c"],
        sessionCount, onlineUsers = online,
        lastBackup, lastBackupTime = lastBackupTime == DateTime.MinValue ? "" : lastBackupTime.ToString("yyyy-MM-dd HH:mm:ss")
    });
});
app.MapGet("/api/local/logs", (HttpRequest req) =>
{
    if (!IsLoopback(req)) return Results.Json(LocalDeny());
    int limit = int.TryParse(req.Query["limit"].FirstOrDefault(), out var l) ? Math.Clamp(l, 1, 1000) : 200;
    return Results.Json(new { ok = true, logs = Query($"SELECT t, username, action, detail FROM logs ORDER BY id DESC LIMIT {limit}") });
});
app.MapPost("/api/local/backup", async (HttpRequest req) =>
{
    if (!IsLoopback(req)) return Results.Json(LocalDeny());
    await writeLock.WaitAsync();
    try
    {
        var name = $"backup-{DateTime.Now:yyyyMMdd-HHmmss-fff}.db";
        var dest = Path.Combine(dataDir, name);
        using (var c = Open()) { using var cmd = c.CreateCommand(); cmd.CommandText = $"VACUUM INTO '{dest.Replace("'", "''")}'"; cmd.ExecuteNonQuery(); }
        Log("server-manager", "手动备份数据库", name);
        return Results.Json(new { ok = true, file = name, path = dest, size = new FileInfo(dest).Length });
    }
    catch (Exception ex) { return Results.Json(new { ok = false, err = "备份失败：" + ex.Message }); }
    finally { writeLock.Release(); }
});
app.MapPost("/api/local/reset-admin", async (HttpRequest req) =>
{
    if (!IsLoopback(req)) return Results.Json(LocalDeny());
    await writeLock.WaitAsync();
    try { ResetAdminPasswords("server-manager"); return Results.Json(new { ok = true }); }
    catch (Exception ex) { return Results.Json(new { ok = false, err = "重置失败：" + ex.Message }); }
    finally { writeLock.Release(); }
});
app.MapPost("/api/local/shutdown", (HttpRequest req, IHostApplicationLifetime life) =>
{
    if (!IsLoopback(req)) return Results.Json(LocalDeny());
    Log("server-manager", "停止服务器", "管理界面请求优雅停机");
    _ = Task.Run(async () => { await Task.Delay(300); life.StopApplication(); });
    return Results.Json(new { ok = true });
});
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
    var perms = Query("SELECT module, action FROM user_perms WHERE user_id=$u", ("$u", u[0]["id"]));
    if (perms.Count == 0) perms = Query("SELECT module, action FROM role_perms WHERE role_id=$r", ("$r", u[0]["role_id"]));
    return Results.Json(new { ok = true, token = tok, user = new { id = u[0]["id"], username = u[0]["username"], name = u[0]["name"], role_id = u[0]["role_id"] }, perms });
});
app.MapPost("/api/logout", (HttpRequest req) => { Exec("DELETE FROM sessions WHERE token=$t", ("$t", req.Headers["X-Token"].FirstOrDefault() ?? "")); return Results.Json(new { ok = true }); });

// 通用 CRUD（带版本与软删，供同步）
string[] Tables = { "users", "roles", "books", "subjects", "vouchers", "partners", "ar_ap_docs", "settlements", "invoices", "products", "stock_moves", "payroll", "periods", "fixed_assets", "asset_depr", "bank_statements", "aux_items" };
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
    data["user_perms"] = Query("SELECT * FROM user_perms");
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
            var module = ch.Table == "users" ? "users" : ch.Table == "roles" ? "roles" : ch.Table == "books" ? "books" : ch.Table == "subjects" ? "subjects" : ch.Table == "vouchers" ? "vouchers" : ch.Table == "invoices" ? "invoices" : ch.Table == "products" || ch.Table == "stock_moves" ? "inventory" : ch.Table == "payroll" ? "payroll" : ch.Table == "periods" ? "close" : ch.Table == "fixed_assets" || ch.Table == "asset_depr" ? "assets" : ch.Table == "bank_statements" ? "cashier" : ch.Table == "aux_items" ? "aux" : "ar_ap";
            // 已结账期间凭证不可改删（服务器权威拦截）
            if (ch.Table == "vouchers" && ch.Fields.TryGetValue("book_id", out var pb) && ch.Fields.TryGetValue("ym", out var py) && PeriodLocked(pb, py)) continue;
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
                    Exec("INSERT INTO voucher_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,aux_category,aux_item_id,aux_item_name) VALUES($id,$v,$c,$n,$d,$cr,$s,$ac,$ai,$an)",
                        ("$id", ln.GetValueOrDefault("id", Guid.NewGuid().ToString("N"))), ("$v", ch.Fields["id"]),
                        ("$c", ln.GetValueOrDefault("subject_code", "")), ("$n", ln.GetValueOrDefault("subject_name", "")),
                        ("$d", double.TryParse(ln.GetValueOrDefault("debit", "0"), out var dv) ? dv : 0),
                        ("$cr", double.TryParse(ln.GetValueOrDefault("credit", "0"), out var cv) ? cv : 0),
                        ("$s", ln.GetValueOrDefault("summary", "")), ("$ac", ln.GetValueOrDefault("aux_category", "")),
                        ("$ai", ln.GetValueOrDefault("aux_item_id", "")), ("$an", ln.GetValueOrDefault("aux_item_name", "")));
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
        var av = Query("SELECT book_id, ym FROM vouchers WHERE id=$id", ("$id", body.GetValueOrDefault("id", "")));
        if (av.Count > 0 && PeriodLocked((string)av[0]["book_id"]!, (string)av[0]["ym"]!)) return Results.Json(new { ok = false, err = "该期间已结账锁定，不能审核" });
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
    if (b.GetValueOrDefault("password", "").Length < 6) return Results.Json(new { ok = false, err = "新密码至少 6 位" });
    await writeLock.WaitAsync();
    try
    {
        Exec("UPDATE users SET pass_hash=$h, version=$ver, updated_at=$t WHERE id=$id", ("$h", Hash(b.GetValueOrDefault("password", ""))), ("$ver", NextSeq()), ("$t", Now()), ("$id", target));
        Log((string)u["username"]!, "修改密码", target);
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/admin/reset-password", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if ((string?)u["role_id"] != "role-admin") return Results.Json(new { ok = false, err = "仅管理员可一键重置管理员密码" });
    await writeLock.WaitAsync();
    try
    {
        ResetAdminPasswords((string)u["username"]!);
        return Results.Json(new { ok = true, note = "hecunzhen 与 admin 已恢复初始密码，请立即修改密码" });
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

// ---------- v0.3.4: 期末结账/反结账 ----------
app.MapPost("/api/periods/close", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "close", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string book = b.GetValueOrDefault("book_id", ""), ym = b.GetValueOrDefault("ym", "");
    if (book == "" || ym.Length != 7) return Results.Json(new { ok = false, err = "参数错误" });
    await writeLock.WaitAsync();
    try
    {
        if (PeriodLocked(book, ym)) return Results.Json(new { ok = false, err = ym + " 已结账" });
        // 本月损益类科目（5xxx）已审核凭证发生额，结转到本年利润 3103
        var rows = Query("SELECT l.subject_code AS code, l.subject_name AS name, SUM(l.debit-l.credit) AS bal FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.book_id=$b AND v.ym=$y AND v.deleted=0 AND v.status='audited' AND l.subject_code LIKE '5%' GROUP BY l.subject_code, l.subject_name", ("$b", book), ("$y", ym));
        string transferId = "";
        var lines = new List<(string code, string name, double dr, double cr)>();
        double net = 0;
        foreach (var r in rows)
        {
            double bal = Convert.ToDouble(r["bal"] ?? 0);
            if (Math.Abs(bal) < 0.005) continue;
            net -= bal;
            lines.Add(((string)r["code"]!, (string?)r["name"] ?? "", bal > 0 ? 0 : -bal, bal > 0 ? bal : 0));
        }
        if (lines.Count > 0)
        {
            lines.Add(("3103", "本年利润", net >= 0 ? 0 : -net, net >= 0 ? net : 0));
            transferId = Guid.NewGuid().ToString("N");
            var cnt = Query("SELECT COUNT(*) AS c FROM vouchers WHERE book_id=$b AND ym=$y AND deleted=0", ("$b", book), ("$y", ym));
            Exec("INSERT INTO vouchers(id,book_id,ym,vno,vdate,summary,status,maker,checker,version,updated_at,updated_by) VALUES($id,$b,$y,$vno,$d,'结转损益','audited',$m,$m,$ver,$t,$m)",
                ("$id", transferId), ("$b", book), ("$y", ym), ("$vno", "转-" + ((long)cnt[0]["c"]! + 1)), ("$d", ym + "-28"), ("$m", u["username"]), ("$ver", NextSeq()), ("$t", Now()));
            foreach (var ln in lines)
                Exec("INSERT INTO voucher_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary) VALUES($id,$v,$c,$n,$dr,$cr,'结转损益')",
                    ("$id", Guid.NewGuid().ToString("N")), ("$v", transferId), ("$c", ln.code), ("$n", ln.name), ("$dr", ln.dr), ("$cr", ln.cr));
        }
        Exec("INSERT INTO periods(id,book_id,ym,locked,transfer_voucher_id,closed_by,closed_at,version,updated_at,updated_by,deleted) VALUES($id,$b,$y,1,$tv,$by,$t,$ver,$t,$by,0) ON CONFLICT(id) DO UPDATE SET locked=1, transfer_voucher_id=$tv, closed_by=$by, closed_at=$t, version=$ver, updated_at=$t, deleted=0",
            ("$id", book + "|" + ym), ("$b", book), ("$y", ym), ("$tv", transferId), ("$by", u["username"]), ("$t", Now()), ("$ver", NextSeq()));
        Log((string)u["username"]!, "期末结账", ym + (transferId == "" ? "（无损益）" : "（已生成结转凭证）"));
        return Results.Json(new { ok = true, transfer = transferId != "", net });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/periods/reopen", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if ((string?)u["role_id"] != "role-admin" && !Can(u, "close", "delete")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string book = b.GetValueOrDefault("book_id", ""), ym = b.GetValueOrDefault("ym", "");
    await writeLock.WaitAsync();
    try
    {
        var p = Query("SELECT transfer_voucher_id FROM periods WHERE book_id=$b AND ym=$y AND locked=1", ("$b", book), ("$y", ym));
        if (p.Count == 0) return Results.Json(new { ok = false, err = ym + " 未结账" });
        var tv = (string?)p[0]["transfer_voucher_id"] ?? "";
        if (tv != "") Exec("UPDATE vouchers SET deleted=1, version=$ver, updated_at=$t WHERE id=$id", ("$ver", NextSeq()), ("$t", Now()), ("$id", tv));
        Exec("UPDATE periods SET locked=0, transfer_voucher_id='', version=$ver, updated_at=$t WHERE book_id=$b AND ym=$y", ("$ver", NextSeq()), ("$t", Now()), ("$b", book), ("$y", ym));
        Log((string)u["username"]!, "反结账", ym);
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});
// ---------- v0.3.4: 员工细粒度权限 ----------
app.MapPost("/api/users/perms", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "users", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<UserPermsBody>();
    if (b == null || string.IsNullOrEmpty(b.UserId)) return Results.Json(new { ok = false, err = "参数错误" });
    await writeLock.WaitAsync();
    try
    {
        Exec("DELETE FROM user_perms WHERE user_id=$u", ("$u", b.UserId));
        foreach (var p in b.Perms ?? new()) Exec("INSERT OR IGNORE INTO user_perms(user_id,module,action) VALUES($u,$m,$a)", ("$u", b.UserId), ("$m", p.Module), ("$a", p.Action));
        Log((string)u["username"]!, "设置员工权限", b.UserId + " 共 " + (b.Perms?.Count ?? 0) + " 项");
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});
// ---------- v0.3.4: 员工数据包导出/导入 + CSV 批量导入 ----------
app.MapGet("/api/users/export", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if ((string?)u["role_id"] != "role-admin") return Results.Json(Deny());
    var users = Query("SELECT id, username, name, pass_hash, role_id, enabled FROM users WHERE deleted=0");
    foreach (var x in users) x["perms"] = Query("SELECT module, action FROM user_perms WHERE user_id=$u", ("$u", x["id"]));
    Log((string)u["username"]!, "导出员工数据包", users.Count + " 人");
    return Results.Json(new { ok = true, app = "夏种财务专业版员工数据包", version = "0.3.9", users });
});
app.MapPost("/api/users/import", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "users", "add")) return Results.Json(Deny());
    var text = await new StreamReader(req.Body).ReadToEndAsync();
    var items = new List<(string un, string name, string pw, string hash, string role, List<PermItem> perms)>();
    try
    {
        if (text.TrimStart().StartsWith("{") || text.TrimStart().StartsWith("["))
        {
            using var doc = System.Text.Json.JsonDocument.Parse(text);
            var arr = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array ? doc.RootElement
                : doc.RootElement.GetProperty("users");
            foreach (var e in arr.EnumerateArray())
            {
                string G(string k) => e.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
                var perms = new List<PermItem>();
                if (e.TryGetProperty("perms", out var pa) && pa.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var pe in pa.EnumerateArray())
                        perms.Add(new PermItem(pe.GetProperty("module").GetString() ?? "", pe.GetProperty("action").GetString() ?? ""));
                items.Add((G("username"), G("name"), G("password"), G("pass_hash"), G("role_id") is { Length: > 0 } r ? r : (G("role") == "管理员" || G("role") == "admin" ? "role-admin" : "role-employee"), perms));
            }
        }
        else // CSV: 账号,姓名,密码,角色（首行可为表头）
        {
            foreach (var line in text.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0))
            {
                var f = line.Split(',').Select(x => x.Trim().Trim('"')).ToArray();
                if (f.Length < 1 || f[0] == "账号" || f[0].Equals("username", StringComparison.OrdinalIgnoreCase)) continue;
                items.Add((f[0], f.Length > 1 ? f[1] : "", f.Length > 2 ? f[2] : "123456", "",
                    f.Length > 3 && (f[3] == "管理员" || f[3] == "admin") ? "role-admin" : "role-employee", new List<PermItem>()));
            }
        }
    }
    catch { return Results.Json(new { ok = false, err = "文件格式不正确（支持员工数据包 JSON 或 CSV：账号,姓名,密码,角色）" }); }
    await writeLock.WaitAsync();
    try
    {
        int ok = 0, skip = 0;
        foreach (var it in items)
        {
            if (it.un == "" || Query("SELECT id FROM users WHERE lower(username)=lower($u)", ("$u", it.un)).Count > 0) { skip++; continue; }
            var id = Guid.NewGuid().ToString("N");
            Exec("INSERT INTO users(id,username,name,pass_hash,role_id,enabled,version,updated_at,updated_by) VALUES($id,$un,$n,$h,$r,1,$ver,$t,$by)",
                ("$id", id), ("$un", it.un), ("$n", it.name), ("$h", it.hash != "" ? it.hash : Hash(it.pw == "" ? "123456" : it.pw)), ("$r", it.role), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]));
            foreach (var p in it.perms) Exec("INSERT OR IGNORE INTO user_perms(user_id,module,action) VALUES($u,$m,$a)", ("$u", id), ("$m", p.Module), ("$a", p.Action));
            ok++;
        }
        Log((string)u["username"]!, "导入员工", $"成功 {ok} 跳过 {skip}");
        return Results.Json(new { ok = true, created = ok, skipped = skip });
    }
    finally { writeLock.Release(); }
});
// ---------- v0.3.4: 导入账套（HTML 版单账套/整库 JSON） ----------
app.MapPost("/api/import/book", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "books", "add")) return Results.Json(Deny());
    string mode = req.Query["mode"].FirstOrDefault() ?? ""; // rename=重名改名导入 skip=重名跳过 空=先检查
    var text = await new StreamReader(req.Body).ReadToEndAsync();
    System.Text.Json.JsonDocument doc;
    try { doc = System.Text.Json.JsonDocument.Parse(text); }
    catch { return Results.Json(new { ok = false, err = "文件不是有效的 JSON" }); }
    using (doc)
    {
        var root = doc.RootElement;
        var bookList = new List<(System.Text.Json.JsonElement meta, System.Text.Json.JsonElement data)>();
        if (root.ValueKind == System.Text.Json.JsonValueKind.Object && root.TryGetProperty("books", out var booksArr) && booksArr.ValueKind == System.Text.Json.JsonValueKind.Array)
            foreach (var bk in booksArr.EnumerateArray())
                if (bk.TryGetProperty("data", out var d)) bookList.Add((bk, d));
        if (bookList.Count == 0 && root.TryGetProperty("data", out var single))
            bookList.Add((root.TryGetProperty("book", out var bm) ? bm : root, single));
        if (bookList.Count == 0 && root.TryGetProperty("subjects", out _) && root.TryGetProperty("vouchers", out _))
            bookList.Add((root, root));
        if (bookList.Count == 0) return Results.Json(new { ok = false, err = "未识别的账套文件（需 HTML 版导出的账套/整库 JSON）" });
        string GS(System.Text.Json.JsonElement e, string k) => e.ValueKind == System.Text.Json.JsonValueKind.Object && e.TryGetProperty(k, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String ? v.GetString() ?? "" : "";
        var dupNames = bookList.Select(x => GS(x.meta, "company") is { Length: > 0 } c ? c : GS(x.data, "company"))
            .Where(c => c != "" && Query("SELECT id FROM books WHERE company=$c AND deleted=0", ("$c", c)).Count > 0).Distinct().ToList();
        if (dupNames.Count > 0 && mode == "")
            return Results.Json(new { ok = false, need_confirm = true, duplicates = dupNames, err = "以下账套已存在：" + string.Join("、", dupNames) });
        await writeLock.WaitAsync();
        try
        {
            int nb = 0, ns = 0, nv = 0, ni = 0, skipped = 0;
            foreach (var (meta, data) in bookList)
            {
                string company = GS(meta, "company") is { Length: > 0 } c0 ? c0 : GS(data, "company");
                if (company == "") company = "导入账套";
                if (Query("SELECT id FROM books WHERE company=$c AND deleted=0", ("$c", company)).Count > 0)
                {
                    if (mode == "skip") { skipped++; continue; }
                    company += "（导入" + DateTime.Now.ToString("MMddHHmm") + "）";
                }
                string bookId = Guid.NewGuid().ToString("N");
                string startYm = GS(meta, "startYM") is { Length: 7 } sy ? sy : GS(data, "startYM") is { Length: 7 } sy2 ? sy2 : DateTime.Now.ToString("yyyy-MM");
                Exec("INSERT INTO books(id,company,tax_no,start_ym,standard,enabled,version,updated_at,updated_by) VALUES($id,$c,$t,$ym,$s,1,$ver,$now,$by)",
                    ("$id", bookId), ("$c", company), ("$t", GS(meta, "taxNo")), ("$ym", startYm),
                    ("$s", GS(meta, "standard") is { Length: > 0 } st ? st : "小企业会计准则"), ("$ver", NextSeq()), ("$now", Now()), ("$by", u["username"]));
                nb++;
                var subjNames = new Dictionary<string, string>();
                if (data.TryGetProperty("subjects", out var subs) && subs.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var se in subs.EnumerateArray())
                    {
                        string code = GS(se, "code"); if (code == "") continue;
                        subjNames[code] = GS(se, "name");
                        double opening = se.TryGetProperty("opening", out var ov) && ov.ValueKind == System.Text.Json.JsonValueKind.Number ? ov.GetDouble() : 0;
                        string dir = GS(se, "dir") == "credit" || GS(se, "direction") == "贷" ? "贷" : "借";
                        Exec("INSERT INTO subjects(id,book_id,code,name,direction,opening,version,updated_at,updated_by) VALUES($id,$b,$c,$n,$d,$o,$ver,$now,$by)",
                            ("$id", Guid.NewGuid().ToString("N")), ("$b", bookId), ("$c", code), ("$n", GS(se, "name")), ("$d", dir), ("$o", opening), ("$ver", NextSeq()), ("$now", Now()), ("$by", u["username"]));
                        ns++;
                    }
                if (data.TryGetProperty("vouchers", out var vchs) && vchs.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var ve in vchs.EnumerateArray())
                    {
                        string date = GS(ve, "date"); if (date.Length < 7) continue;
                        string vid = Guid.NewGuid().ToString("N");
                        string word = GS(ve, "word"); int no = ve.TryGetProperty("no", out var nv2) && nv2.ValueKind == System.Text.Json.JsonValueKind.Number ? nv2.GetInt32() : 0;
                        bool audited = ve.TryGetProperty("audited", out var av) && av.ValueKind == System.Text.Json.JsonValueKind.True;
                        Exec("INSERT INTO vouchers(id,book_id,ym,vno,vdate,summary,status,maker,checker,version,updated_at,updated_by) VALUES($id,$b,$ym,$vno,$d,$s,$st,$m,$ck,$ver,$now,$by)",
                            ("$id", vid), ("$b", bookId), ("$ym", date[..7]), ("$vno", (word == "" ? "记" : word) + "-" + no), ("$d", date),
                            ("$s", GS(ve, "summary")), ("$st", audited ? "audited" : "draft"), ("$m", u["username"]), ("$ck", audited ? u["username"] : ""), ("$ver", NextSeq()), ("$now", Now()), ("$by", u["username"]));
                        nv++;
                        if (ve.TryGetProperty("lines", out var lns) && lns.ValueKind == System.Text.Json.JsonValueKind.Array)
                            foreach (var le in lns.EnumerateArray())
                            {
                                string code = GS(le, "code") is { Length: > 0 } lc ? lc : GS(le, "subject_code");
                                double dr = le.TryGetProperty("debit", out var dv) && dv.ValueKind == System.Text.Json.JsonValueKind.Number ? dv.GetDouble() : 0;
                                double cr = le.TryGetProperty("credit", out var cv) && cv.ValueKind == System.Text.Json.JsonValueKind.Number ? cv.GetDouble() : 0;
                                Exec("INSERT INTO voucher_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary) VALUES($id,$v,$c,$n,$dr,$cr,$s)",
                                    ("$id", Guid.NewGuid().ToString("N")), ("$v", vid), ("$c", code),
                                    ("$n", subjNames.GetValueOrDefault(code, GS(le, "subject_name"))), ("$dr", dr), ("$cr", cr), ("$s", GS(ve, "summary")));
                            }
                    }
                if (data.TryGetProperty("invoices", out var invs) && invs.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var ie in invs.EnumerateArray())
                    {
                        Exec("INSERT INTO invoices(id,book_id,kind,inv_no,inv_date,partner_name,amount,tax,voucher_id,version,updated_at,updated_by) VALUES($id,$b,$k,$no,$d,$p,$a,$t,'',$ver,$now,$by)",
                            ("$id", Guid.NewGuid().ToString("N")), ("$b", bookId), ("$k", GS(ie, "kind") == "in" ? "in" : "out"),
                            ("$no", GS(ie, "no")), ("$d", GS(ie, "date")), ("$p", GS(ie, "party")),
                            ("$a", ie.TryGetProperty("amount", out var am) && am.ValueKind == System.Text.Json.JsonValueKind.Number ? am.GetDouble() : 0),
                            ("$t", ie.TryGetProperty("tax", out var tx) && tx.ValueKind == System.Text.Json.JsonValueKind.Number ? tx.GetDouble() : 0),
                            ("$ver", NextSeq()), ("$now", Now()), ("$by", u["username"]));
                        ni++;
                    }
                if (data.TryGetProperty("locked", out var lks) && lks.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var le in lks.EnumerateArray())
                        if (le.ValueKind == System.Text.Json.JsonValueKind.String && le.GetString() is { Length: 7 } ym2)
                            Exec("INSERT OR IGNORE INTO periods(id,book_id,ym,locked,transfer_voucher_id,closed_by,closed_at,version,updated_at,updated_by) VALUES($id,$b,$y,1,'',$by,$now,$ver,$now,$by)",
                                ("$id", bookId + "|" + ym2), ("$b", bookId), ("$y", ym2), ("$by", u["username"]), ("$now", Now()), ("$ver", NextSeq()));
            }
            Log((string)u["username"]!, "导入账套", $"账套{nb} 科目{ns} 凭证{nv} 发票{ni} 跳过{skipped}");
            return Results.Json(new { ok = true, books = nb, subjects = ns, vouchers = nv, invoices = ni, skipped });
        }
        finally { writeLock.Release(); }
    }
});
// ---------- v0.3.4: 聊天与文件传送 ----------
var chatDir = Path.Combine(dataDir, "chat-files");
Directory.CreateDirectory(chatDir);
app.MapPost("/api/chat/send", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "chat", "add")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var text = b.GetValueOrDefault("text", "").Trim();
    if (text == "") return Results.Json(new { ok = false, err = "消息不能为空" });
    if (text.Length > 2000) text = text[..2000];
    Exec("INSERT INTO chat_messages(id,sender,sender_name,text,created) VALUES($id,$s,$n,$t,$c)",
        ("$id", Guid.NewGuid().ToString("N")), ("$s", u["username"]), ("$n", u["name"]), ("$t", text), ("$c", Now()));
    return Results.Json(new { ok = true });
});
app.MapGet("/api/chat/list", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "chat", "view")) return Results.Json(Deny());
    var since = req.Query["since"].FirstOrDefault() ?? "";
    var msgs = Query("SELECT sender, sender_name, text, created FROM chat_messages WHERE created>$s ORDER BY created LIMIT 200", ("$s", since));
    var files = Query("SELECT id, sender, sender_name, name, size, created FROM chat_files ORDER BY created DESC LIMIT 100");
    return Results.Json(new { ok = true, messages = msgs, files });
});
app.MapPost("/api/chat/upload", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "chat", "add")) return Results.Json(Deny());
    string name = Uri.UnescapeDataString(req.Headers["X-File-Name"].FirstOrDefault() ?? "file");
    name = Path.GetFileName(name);
    if (req.ContentLength > 50 * 1024 * 1024) return Results.Json(new { ok = false, err = "文件超过 50MB 上限" });
    var id = Guid.NewGuid().ToString("N");
    var stored = id + ".bin";
    await using (var fs = File.Create(Path.Combine(chatDir, stored))) await req.Body.CopyToAsync(fs);
    long size = new FileInfo(Path.Combine(chatDir, stored)).Length;
    if (size > 50 * 1024 * 1024) { File.Delete(Path.Combine(chatDir, stored)); return Results.Json(new { ok = false, err = "文件超过 50MB 上限" }); }
    Exec("INSERT INTO chat_files(id,sender,sender_name,name,size,stored,created) VALUES($id,$s,$n,$name,$size,$st,$c)",
        ("$id", id), ("$s", u["username"]), ("$n", u["name"]), ("$name", name), ("$size", size), ("$st", stored), ("$c", Now()));
    Log((string)u["username"]!, "传送文件", name);
    return Results.Json(new { ok = true, id, name, size });
});
app.MapGet("/api/chat/file", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "chat", "view")) return Results.Json(Deny());
    var id = req.Query["id"].FirstOrDefault() ?? "";
    var f = Query("SELECT name, stored FROM chat_files WHERE id=$id", ("$id", id));
    if (f.Count == 0) return Results.Json(new { ok = false, err = "文件不存在" });
    var path = Path.Combine(chatDir, (string)f[0]["stored"]!);
    if (!File.Exists(path)) return Results.Json(new { ok = false, err = "文件已丢失" });
    return Results.File(File.ReadAllBytes(path), "application/octet-stream", (string)f[0]["name"]!);
});

// ---------- v0.3.6 三大板块：固定资产 / 出纳管理 / 辅助核算 ----------
double D(object? v) => v == null ? 0 : Convert.ToDouble(v);
string SubjNameSrv(string book, string code, string fallback)
{
    var r = Query("SELECT name FROM subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", code));
    return r.Count > 0 && (string?)r[0]["name"] is { Length: > 0 } n ? n : fallback;
}
string MakeVoucherSrv(Dictionary<string, object?> u, string book, string ym, string summary, bool audited, List<(string code, string name, double dr, double cr)> lines)
{
    var id = Guid.NewGuid().ToString("N");
    var cnt = Query("SELECT COUNT(*) AS c FROM vouchers WHERE deleted=0 AND book_id=$b AND ym=$y", ("$b", book), ("$y", ym));
    string vno = "记-" + ((long)cnt[0]["c"]! + 1);
    Exec("INSERT INTO vouchers(id,book_id,ym,vno,vdate,summary,status,maker,checker,version,updated_at,updated_by,deleted) VALUES($id,$b,$y,$vno,$d,$s,$st,$m,$ck,$ver,$t,$m,0)",
        ("$id", id), ("$b", book), ("$y", ym), ("$vno", vno), ("$d", ym + "-28"), ("$s", summary),
        ("$st", audited ? "audited" : "draft"), ("$m", u["username"]), ("$ck", audited ? u["username"] : ""), ("$ver", NextSeq()), ("$t", Now()));
    foreach (var l in lines)
        Exec("INSERT INTO voucher_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,aux_category,aux_item_id,aux_item_name) VALUES($id,$v,$c,$n,$d,$cr,$s,'','','')",
            ("$id", Guid.NewGuid().ToString("N")), ("$v", id), ("$c", l.code), ("$n", l.name), ("$d", l.dr), ("$cr", l.cr), ("$s", summary));
    return id;
}
app.MapPost("/api/assets/depreciate", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "assets", "edit") && !Can(u, "assets", "add")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string book = b.GetValueOrDefault("book_id", ""), ym = b.GetValueOrDefault("ym", "");
    bool audited = b.GetValueOrDefault("audited", "1") == "1";
    if (book == "" || ym.Length != 7) return Results.Json(new { ok = false, err = "缺少账套或月份" });
    if (PeriodLocked(book, ym)) return Results.Json(new { ok = false, err = ym + " 已结账锁定，不能计提折旧" });
    await writeLock.WaitAsync();
    try
    {
        var assets = Query("SELECT * FROM fixed_assets WHERE deleted=0 AND book_id=$b AND status='在用' AND start_ym<=$y", ("$b", book), ("$y", ym));
        double total = 0; int count = 0; var items = new List<object>();
        foreach (var a in assets)
        {
            string aid = (string)a["id"]!;
            if (Query("SELECT id FROM asset_depr WHERE asset_id=$a AND ym=$y AND deleted=0", ("$a", aid), ("$y", ym)).Count > 0) continue;
            double original = D(a["original"]), rate = D(a["residual_rate"]), years = D(a["years"]);
            if (original <= 0 || years <= 0) continue;
            double monthly = Math.Round(original * (1 - rate) / (years * 12), 2);
            double accum = D(a["accum_dep"]), cap = Math.Round(original * (1 - rate), 2);
            if (accum >= cap) continue;
            if (accum + monthly > cap) monthly = Math.Round(cap - accum, 2);
            if (monthly <= 0) continue;
            Exec("INSERT INTO asset_depr(id,book_id,asset_id,ym,amount,voucher_id,version,updated_at,updated_by,deleted) VALUES($id,$b,$a,$y,$amt,'',$ver,$t,$by,0)",
                ("$id", aid + "|" + ym), ("$b", book), ("$a", aid), ("$y", ym), ("$amt", monthly), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]));
            Exec("UPDATE fixed_assets SET accum_dep=$acc, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$acc", Math.Round(accum + monthly, 2)), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", aid));
            total += monthly; count++;
            items.Add(new { asset_id = aid, code = a["code"], name = a["name"], amount = monthly });
        }
        string voucherId = "";
        if (count > 0 && total > 0)
        {
            voucherId = MakeVoucherSrv(u, book, ym, ym + " 计提固定资产折旧", audited, new()
            {
                ("6602", SubjNameSrv(book, "6602", "管理费用"), Math.Round(total, 2), 0),
                ("1602", SubjNameSrv(book, "1602", "累计折旧"), 0, Math.Round(total, 2))
            });
            Exec("UPDATE asset_depr SET voucher_id=$v WHERE book_id=$b AND ym=$y AND voucher_id=''", ("$v", voucherId), ("$b", book), ("$y", ym));
        }
        Log((string)u["username"]!, "计提折旧", $"{ym} {count} 项 合计 {total:0.00}");
        return Results.Json(new { ok = true, count, total = Math.Round(total, 2), voucher_id = voucherId, items });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/assets/dispose", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "assets", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string id = b.GetValueOrDefault("id", ""), ym = b.GetValueOrDefault("ym", "");
    double income = double.TryParse(b.GetValueOrDefault("income", "0"), out var iv) ? iv : 0;
    bool audited = b.GetValueOrDefault("audited", "1") == "1";
    var rows = Query("SELECT * FROM fixed_assets WHERE id=$id AND deleted=0", ("$id", id));
    if (rows.Count == 0) return Results.Json(new { ok = false, err = "资产不存在" });
    var a = rows[0]; string book = (string)a["book_id"]!;
    if ((string?)a["status"] == "已处置") return Results.Json(new { ok = false, err = "该资产已处置" });
    if (ym.Length != 7) return Results.Json(new { ok = false, err = "缺少处置月份" });
    if (PeriodLocked(book, ym)) return Results.Json(new { ok = false, err = ym + " 已结账锁定，不能处置" });
    await writeLock.WaitAsync();
    try
    {
        double original = D(a["original"]), accum = D(a["accum_dep"]);
        double net = Math.Round(original - accum, 2), gain = Math.Round(income - net, 2);
        var lines = new List<(string, string, double, double)>();
        if (income > 0) lines.Add(("1002", SubjNameSrv(book, "1002", "银行存款"), income, 0));
        if (accum > 0) lines.Add(("1602", SubjNameSrv(book, "1602", "累计折旧"), accum, 0));
        if (gain < 0) lines.Add(("6711", SubjNameSrv(book, "6711", "营业外支出"), -gain, 0));
        lines.Add(("1601", SubjNameSrv(book, "1601", "固定资产"), 0, original));
        if (gain > 0) lines.Add(("6301", SubjNameSrv(book, "6301", "营业外收入"), 0, gain));
        string voucherId = MakeVoucherSrv(u, book, ym, $"固定资产处置：{a["code"]} {a["name"]}", audited, lines);
        Exec("UPDATE fixed_assets SET status='已处置', disposed_ym=$y, disposal_income=$inc, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
            ("$y", ym), ("$inc", income), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", id));
        Log((string)u["username"]!, "资产处置", $"{a["code"]} {a["name"]} 收入 {income:0.00} 净值 {net:0.00}");
        return Results.Json(new { ok = true, voucher_id = voucherId, net, gain });
    }
    finally { writeLock.Release(); }
});
app.MapGet("/api/cashier/journal", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "cashier", "view")) return Results.Json(Deny());
    string book = req.Query["book_id"].FirstOrDefault() ?? "", subj = req.Query["subject_code"].FirstOrDefault() ?? "1002", ym = req.Query["ym"].FirstOrDefault() ?? "";
    var rows = Query("SELECT l.id AS line_id, v.vdate, v.vno, v.summary, l.debit, l.credit FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND l.subject_code=$s AND v.ym=$y ORDER BY v.vdate, v.vno",
        ("$b", book), ("$s", subj), ("$y", ym));
    return Results.Json(new { ok = true, rows });
});
app.MapPost("/api/cashier/import", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "cashier", "add") && !Can(u, "cashier", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<CashierImportBody>();
    if (b == null || b.BookId == "" || b.Rows == null) return Results.Json(new { ok = false, err = "无对账单数据" });
    await writeLock.WaitAsync();
    try
    {
        int n = 0;
        foreach (var r in b.Rows)
        {
            Exec("INSERT INTO bank_statements(id,book_id,subject_code,entry_date,summary,income,expense,balance,matched,matched_line_id,source,partner_name,version,updated_at,updated_by,deleted) VALUES($id,$b,$s,$d,$sum,$inc,$exp,$bal,0,'','导入',$pn,$ver,$t,$by,0)",
                ("$id", Guid.NewGuid().ToString("N")), ("$b", b.BookId), ("$s", b.SubjectCode), ("$d", r.Date), ("$sum", r.Summary), ("$pn", r.Partner ?? ""),
                ("$inc", r.Income), ("$exp", r.Expense), ("$bal", r.Balance), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]));
            n++;
        }
        Log((string)u["username"]!, "导入银行对账单", $"{b.SubjectCode} {n} 条");
        return Results.Json(new { ok = true, count = n });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/cashier/reconcile", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "cashier", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string book = b.GetValueOrDefault("book_id", ""), subj = b.GetValueOrDefault("subject_code", "1002"), ym = b.GetValueOrDefault("ym", "");
    await writeLock.WaitAsync();
    try
    {
        var stmts = Query("SELECT * FROM bank_statements WHERE deleted=0 AND book_id=$b AND subject_code=$s AND matched=0 AND substr(entry_date,1,7)=$y ORDER BY entry_date",
            ("$b", book), ("$s", subj), ("$y", ym));
        var lines = Query("SELECT l.id, v.vdate, l.debit, l.credit FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND l.subject_code=$s AND v.ym=$y AND l.id NOT IN (SELECT matched_line_id FROM bank_statements WHERE matched=1 AND matched_line_id<>'') ORDER BY v.vdate",
            ("$b", book), ("$s", subj), ("$y", ym));
        int matched = 0;
        foreach (var st in stmts)
        {
            double inc = D(st["income"]), exp = D(st["expense"]);
            var cand = lines.FirstOrDefault(l => (string?)l["vdate"] == (string?)st["entry_date"] && Math.Abs(D(l["debit"]) - inc) < 0.005 && Math.Abs(D(l["credit"]) - exp) < 0.005)
                    ?? lines.FirstOrDefault(l => Math.Abs(D(l["debit"]) - inc) < 0.005 && Math.Abs(D(l["credit"]) - exp) < 0.005 && (inc > 0 || exp > 0));
            if (cand == null) continue;
            Exec("UPDATE bank_statements SET matched=1, matched_line_id=$l, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$l", cand["id"]), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", st["id"]));
            lines.Remove(cand); matched++;
        }
        Log((string)u["username"]!, "银行自动对账", $"{subj} {ym} 勾对 {matched} 条");
        return Results.Json(new { ok = true, matched, unmatched_statement = stmts.Count - matched, unmatched_book = lines.Count });
    }
    finally { writeLock.Release(); }
});
app.MapGet("/api/cashier/reconciliation", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "cashier", "view")) return Results.Json(Deny());
    string book = req.Query["book_id"].FirstOrDefault() ?? "", subj = req.Query["subject_code"].FirstOrDefault() ?? "1002", ym = req.Query["ym"].FirstOrDefault() ?? "";
    var subjRow = Query("SELECT direction, COALESCE(opening,0) AS opening FROM subjects WHERE book_id=$b AND code=$s AND deleted=0", ("$b", book), ("$s", subj));
    double opening = subjRow.Count > 0 ? D(subjRow[0]["opening"]) * ((string?)subjRow[0]["direction"] == "贷" ? -1 : 1) : 0;
    var sum = Query("SELECT COALESCE(SUM(l.debit-l.credit),0) AS s FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND l.subject_code=$s AND v.ym<=$y",
        ("$b", book), ("$s", subj), ("$y", ym));
    double bookBal = Math.Round(opening + D(sum[0]["s"]), 2);
    var last = Query("SELECT balance FROM bank_statements WHERE deleted=0 AND book_id=$b AND subject_code=$s AND substr(entry_date,1,7)<=$y ORDER BY entry_date DESC, version DESC LIMIT 1",
        ("$b", book), ("$s", subj), ("$y", ym));
    double stmtBal = last.Count > 0 ? D(last[0]["balance"]) : 0;
    var unBook = Query("SELECT v.vdate, v.vno, v.summary, l.debit, l.credit FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND l.subject_code=$s AND v.ym=$y AND l.id NOT IN (SELECT matched_line_id FROM bank_statements WHERE matched=1 AND matched_line_id<>'') ORDER BY v.vdate",
        ("$b", book), ("$s", subj), ("$y", ym));
    var unStmt = Query("SELECT entry_date, summary, income, expense, balance FROM bank_statements WHERE deleted=0 AND book_id=$b AND subject_code=$s AND matched=0 AND substr(entry_date,1,7)=$y ORDER BY entry_date",
        ("$b", book), ("$s", subj), ("$y", ym));
    double adjBook = Math.Round(bookBal + unStmt.Sum(r => D(r["income"]) - D(r["expense"])), 2);
    double adjStmt = Math.Round(stmtBal + unBook.Sum(r => D(r["debit"]) - D(r["credit"])), 2);
    return Results.Json(new { ok = true, book_balance = bookBal, statement_balance = stmtBal, unmatched_book = unBook, unmatched_statement = unStmt, adjusted_book = adjBook, adjusted_statement = adjStmt, balanced = Math.Abs(adjBook - adjStmt) < 0.01 });
});
app.MapGet("/api/aux/balance", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "aux", "view")) return Results.Json(Deny());
    string book = req.Query["book_id"].FirstOrDefault() ?? "", cat = req.Query["category"].FirstOrDefault() ?? "", ym = req.Query["ym"].FirstOrDefault() ?? "9999-12";
    var rows = Query("SELECT l.aux_category AS category, l.aux_item_name AS item, l.subject_code, l.subject_name, SUM(l.debit) AS debit, SUM(l.credit) AS credit, SUM(l.debit-l.credit) AS balance FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND v.ym<=$y AND l.aux_item_name<>'' AND ($c='' OR l.aux_category=$c) GROUP BY l.aux_category, l.aux_item_name, l.subject_code ORDER BY l.aux_category, l.aux_item_name, l.subject_code",
        ("$b", book), ("$y", ym), ("$c", cat));
    return Results.Json(new { ok = true, rows });
});

// ---------- 数据接口：Excel 批量导入凭证 / 电子发票导入 / 流水生成凭证（服务器权威校验落库） ----------
app.MapPost("/api/import/vouchers", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "vouchers", "add") && !Can(u, "vouchers", "edit")) return Results.Json(Deny());
    if (await req.ReadFromJsonAsync<ImportVouchersBody>() is not { } b || b.BookId == "" || b.Rows == null || b.Rows.Count == 0)
        return Results.Json(new { ok = false, err = "无凭证数据" });
    if (b.Audited && !Can(u, "vouchers", "audit")) return Results.Json(new { ok = false, err = "无审核权限，不能以已审核状态导入（请选草稿）" });
    await writeLock.WaitAsync();
    try
    {
        var errors = new List<string>();
        var subjects = Query("SELECT code, name, COALESCE(aux_category,'') AS ac FROM subjects WHERE book_id=$b AND deleted=0", ("$b", b.BookId))
            .ToDictionary(r => (string)r["code"]!, r => r);
        if (subjects.Count == 0) return Results.Json(new { ok = false, err = "账套不存在或无科目" });
        var groups = new Dictionary<string, List<ImportVoucherRow>>();
        foreach (var r in b.Rows)
        {
            string key = r.No.Trim() != "" ? $"{r.Date}|{r.Word}|{r.No.Trim()}" : $"{r.Date}|{r.Word}|{r.Summary}";
            if (!groups.TryGetValue(key, out var g)) groups[key] = g = new();
            g.Add(r);
        }
        foreach (var r in b.Rows)
        {
            if (!DateTime.TryParse(r.Date, out _)) errors.Add($"第{r.Line}行：日期无效「{r.Date}」");
            else if (PeriodLocked(b.BookId, r.Date[..7])) errors.Add($"第{r.Line}行：{r.Date[..7]} 已结账锁定");
            if (!subjects.ContainsKey(r.Code.Trim())) errors.Add($"第{r.Line}行：科目编码「{r.Code}」不存在");
            if (r.Debit < 0 || r.Credit < 0) errors.Add($"第{r.Line}行：借贷金额不能为负数");
            if (r.Debit > 0 && r.Credit > 0) errors.Add($"第{r.Line}行：借方贷方不能同时有金额");
            if (r.Debit == 0 && r.Credit == 0) errors.Add($"第{r.Line}行：借贷金额均为 0");
        }
        foreach (var (key, g) in groups)
        {
            double dr = Math.Round(g.Sum(x => x.Debit), 2), cr = Math.Round(g.Sum(x => x.Credit), 2);
            if (Math.Abs(dr - cr) >= 0.005)
                errors.Add($"凭证「{g[0].Date} {g[0].Summary}」借贷不平：借 {dr:0.00} ≠ 贷 {cr:0.00}（第{string.Join("、", g.Select(x => x.Line))}行）");
            if (g.Count < 2) errors.Add($"凭证「{g[0].Date} {g[0].Summary}」只有 1 行分录");
        }
        if (errors.Count > 0)
            return Results.Json(new { ok = false, err = "校验未通过，未导入任何凭证", errors });
        int nv = 0, nl = 0;
        var seqByYm = new Dictionary<string, int>();
        foreach (var (key, g) in groups.OrderBy(kv => kv.Value[0].Date))
        {
            var first = g[0]; string ym = first.Date[..7];
            string word = first.Word.Trim() == "" ? "记" : first.Word.Trim();
            string vno;
            if (first.No.Trim() != "") vno = word + "-" + first.No.Trim();
            else
            {
                if (!seqByYm.TryGetValue(ym, out int seq))
                    seq = (int)(long)Query("SELECT COUNT(*) AS c FROM vouchers WHERE book_id=$b AND ym=$y AND deleted=0", ("$b", b.BookId), ("$y", ym))[0]["c"]!;
                seqByYm[ym] = ++seq;
                vno = word + "-" + seq;
            }
            string vid = Guid.NewGuid().ToString("N");
            Exec("INSERT INTO vouchers(id,book_id,ym,vno,vdate,summary,status,maker,checker,version,updated_at,updated_by,deleted) VALUES($id,$b,$ym,$vno,$d,$s,$st,$m,$ck,$ver,$now,$by,0)",
                ("$id", vid), ("$b", b.BookId), ("$ym", ym), ("$vno", vno), ("$d", first.Date), ("$s", first.Summary),
                ("$st", b.Audited ? "audited" : "draft"), ("$m", u["username"]), ("$ck", b.Audited ? u["username"] : ""),
                ("$ver", NextSeq()), ("$now", Now()), ("$by", u["username"]));
            nv++;
            foreach (var r in g)
            {
                var subj = subjects[r.Code.Trim()];
                string auxCat = r.Aux.Trim() == "" ? "" : (string?)subj["ac"] ?? "";
                if (r.Aux.Trim() != "" && auxCat == "") auxCat = "部门";
                var auxItem = r.Aux.Trim() == "" ? null : Query("SELECT id FROM aux_items WHERE book_id=$b AND category=$c AND name=$n AND deleted=0", ("$b", b.BookId), ("$c", auxCat), ("$n", r.Aux.Trim()));
                Exec("INSERT INTO voucher_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,aux_category,aux_item_id,aux_item_name) VALUES($id,$v,$c,$n,$dr,$cr,$s,$ac,$ai,$an)",
                    ("$id", Guid.NewGuid().ToString("N")), ("$v", vid), ("$c", r.Code.Trim()), ("$n", subj["name"]),
                    ("$dr", Math.Round(r.Debit, 2)), ("$cr", Math.Round(r.Credit, 2)), ("$s", r.Summary),
                    ("$ac", auxCat), ("$ai", auxItem is { Count: > 0 } ? auxItem[0]["id"] : ""), ("$an", r.Aux.Trim()));
                nl++;
            }
        }
        Log((string)u["username"]!, "Excel批量导入凭证", $"{nv} 张 {nl} 行（{(b.Audited ? "已审核" : "草稿")}）");
        return Results.Json(new { ok = true, vouchers = nv, lines = nl });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/import/invoices", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "invoices", "add") && !Can(u, "invoices", "edit")) return Results.Json(Deny());
    if (await req.ReadFromJsonAsync<ImportInvoicesBody>() is not { } b || b.BookId == "" || b.Rows == null || b.Rows.Count == 0)
        return Results.Json(new { ok = false, err = "无发票数据" });
    await writeLock.WaitAsync();
    try
    {
        var book = Query("SELECT company FROM books WHERE id=$b AND deleted=0", ("$b", b.BookId));
        if (book.Count == 0) return Results.Json(new { ok = false, err = "账套不存在" });
        string company = (string?)book[0]["company"] ?? "";
        int imported = 0; var skipped = new List<string>(); var errors = new List<string>();
        foreach (var r in b.Rows)
        {
            if (r.No.Trim() == "") { errors.Add($"「{r.Source}」未识别到发票号码，已跳过"); continue; }
            if (Query("SELECT id FROM invoices WHERE book_id=$b AND inv_no=$no AND deleted=0", ("$b", b.BookId), ("$no", r.No.Trim())).Count > 0)
            { skipped.Add(r.No.Trim()); continue; }
            string kind = company != "" && r.Buyer.Contains(company) ? "in" : company != "" && r.Seller.Contains(company) ? "out" : b.KindDefault == "out" ? "out" : "in";
            string partner = kind == "in" ? r.Seller : r.Buyer;
            double amount = r.Amount > 0 ? r.Amount : Math.Round(r.Total - r.Tax, 2);
            Exec("INSERT INTO invoices(id,book_id,kind,inv_no,inv_date,partner_name,amount,tax,voucher_id,version,updated_at,updated_by,deleted) VALUES($id,$b,$k,$no,$d,$p,$a,$t,'',$ver,$now,$by,0)",
                ("$id", Guid.NewGuid().ToString("N")), ("$b", b.BookId), ("$k", kind), ("$no", r.No.Trim()),
                ("$d", r.Date), ("$p", partner), ("$a", Math.Round(amount, 2)), ("$t", Math.Round(r.Tax, 2)),
                ("$ver", NextSeq()), ("$now", Now()), ("$by", u["username"]));
            imported++;
        }
        Log((string)u["username"]!, "导入电子发票", $"导入{imported} 重复跳过{skipped.Count} 失败{errors.Count}");
        return Results.Json(new { ok = true, imported, skipped, errors });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/cashier/gen-vouchers", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "cashier", "edit") && !Can(u, "vouchers", "add")) return Results.Json(Deny());
    if (await req.ReadFromJsonAsync<GenVouchersBody>() is not { } b || b.BookId == "" || b.Rules == null || b.Rules.Count == 0)
        return Results.Json(new { ok = false, err = "请先设置生成规则（关键词=科目编码）" });
    if (b.Audited && !Can(u, "vouchers", "audit")) return Results.Json(new { ok = false, err = "无审核权限，不能生成已审核凭证（请选草稿）" });
    await writeLock.WaitAsync();
    try
    {
        if (PeriodLocked(b.BookId, b.Ym)) return Results.Json(new { ok = false, err = $"{b.Ym} 已结账锁定，不能生成凭证" });
        var subjects = Query("SELECT code, name FROM subjects WHERE book_id=$b AND deleted=0", ("$b", b.BookId))
            .ToDictionary(r => (string)r["code"]!, r => (string?)r["name"] ?? "");
        if (!subjects.ContainsKey(b.SubjectCode)) return Results.Json(new { ok = false, err = $"日记账科目 {b.SubjectCode} 不存在" });
        var badRules = b.Rules.Where(r => !subjects.ContainsKey(r.Code.Trim())).Select(r => $"{r.Keyword}={r.Code}").ToList();
        if (badRules.Count > 0) return Results.Json(new { ok = false, err = "规则科目不存在：" + string.Join("、", badRules) });
        var stmts = Query("SELECT * FROM bank_statements WHERE deleted=0 AND book_id=$b AND subject_code=$s AND matched=0 AND substr(entry_date,1,7)=$y ORDER BY entry_date",
            ("$b", b.BookId), ("$s", b.SubjectCode), ("$y", b.Ym));
        int created = 0; var skipped = new List<string>();
        int seq = (int)(long)Query("SELECT COUNT(*) AS c FROM vouchers WHERE book_id=$b AND ym=$y AND deleted=0", ("$b", b.BookId), ("$y", b.Ym))[0]["c"]!;
        foreach (var st in stmts)
        {
            string summary = (string?)st["summary"] ?? "", partner = (string?)st["partner_name"] ?? "";
            double inc = Math.Round(D(st["income"]), 2), exp = Math.Round(D(st["expense"]), 2);
            var rule = b.Rules.FirstOrDefault(r => r.Keyword.Trim() != "" &&
                (summary.Contains(r.Keyword.Trim(), StringComparison.OrdinalIgnoreCase) || partner.Contains(r.Keyword.Trim(), StringComparison.OrdinalIgnoreCase)));
            if (rule == null || (inc == 0 && exp == 0)) { skipped.Add($"{st["entry_date"]} {summary}"); continue; }
            string vid = Guid.NewGuid().ToString("N");
            string bankLineId = Guid.NewGuid().ToString("N");
            Exec("INSERT INTO vouchers(id,book_id,ym,vno,vdate,summary,status,maker,checker,version,updated_at,updated_by,deleted) VALUES($id,$b,$ym,$vno,$d,$s,$st,$m,$ck,$ver,$now,$by,0)",
                ("$id", vid), ("$b", b.BookId), ("$ym", b.Ym), ("$vno", "记-" + (++seq)), ("$d", st["entry_date"]),
                ("$s", summary == "" ? partner : summary), ("$st", b.Audited ? "audited" : "draft"), ("$m", u["username"]),
                ("$ck", b.Audited ? u["username"] : ""), ("$ver", NextSeq()), ("$now", Now()), ("$by", u["username"]));
            void Line(string id, string code, double dr, double cr) =>
                Exec("INSERT INTO voucher_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,aux_category,aux_item_id,aux_item_name) VALUES($id,$v,$c,$n,$dr,$cr,$s,'','','')",
                    ("$id", id), ("$v", vid), ("$c", code), ("$n", subjects[code]), ("$dr", dr), ("$cr", cr), ("$s", summary));
            if (inc > 0) { Line(bankLineId, b.SubjectCode, inc, 0); Line(Guid.NewGuid().ToString("N"), rule.Code.Trim(), 0, inc); }
            else { Line(Guid.NewGuid().ToString("N"), rule.Code.Trim(), exp, 0); Line(bankLineId, b.SubjectCode, 0, exp); }
            Exec("UPDATE bank_statements SET matched=1, matched_line_id=$l, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$l", bankLineId), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", st["id"]));
            created++;
        }
        Log((string)u["username"]!, "流水生成凭证", $"{b.Ym} 生成{created} 跳过{skipped.Count}");
        return Results.Json(new { ok = true, created, skipped });
    }
    finally { writeLock.Release(); }
});


Console.WriteLine("==================================================");
Console.WriteLine("夏种财务专业版 服务器端已启动");
Console.WriteLine($"局域网地址: http://<本机IP>:{serverPort}  数据文件: " + dbPath);
Console.WriteLine("图形管理: 打开「夏种财务服务器管理」可启动/停止/改端口/备份/看日志（本黑窗口方式照常可用）。");
FileLog($"服务器已启动 端口 {serverPort} 数据文件 {dbPath}");
Console.WriteLine("初始管理员: hecunzhen（密码与 HTML 版管理员相同）+ admin / admin123，首次登录后请修改密码");
Console.WriteLine("忘了管理员密码：关掉服务器后以参数 --reset-admin 重新启动一次（或双击安装目录「重置管理员密码.bat」），两个管理员恢复初始密码。");
Console.WriteLine("关闭此窗口即停止服务器。");

Console.WriteLine("==================================================");
app.Run();

record PushBody(List<Change>? Changes);
record RolePermsBody(string RoleId, string RoleName, List<PermItem>? Perms);
record PermItem(string Module, string Action);
record AssignBody(string BookId, List<string>? UserIds);
record UserPermsBody(string UserId, List<PermItem>? Perms);
record Change(string Table, Dictionary<string, string> Fields, bool Deleted, List<Dictionary<string, string>>? Lines);
record CashierImportBody(string BookId, string SubjectCode, List<CashierRow>? Rows);
record CashierRow(string Date, string Summary, double Income, double Expense, double Balance, string? Partner = null);
record ImportVouchersBody(string BookId, bool Audited, List<ImportVoucherRow>? Rows);
record ImportVoucherRow(int Line, string Date, string Word, string No, string Summary, string Code, double Debit, double Credit, string Aux);
record ImportInvoicesBody(string BookId, string KindDefault, List<ImportInvoiceRow>? Rows);
record ImportInvoiceRow(string No, string Date, string Seller, string Buyer, double Amount, double Tax, double Total, string Source);
record GenVouchersBody(string BookId, string SubjectCode, string Ym, bool Audited, List<GenRule>? Rules);
record GenRule(string Keyword, string Code);
