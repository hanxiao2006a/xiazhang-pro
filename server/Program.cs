using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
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
builder.Services.AddCors(o => o.AddDefaultPolicy(p => p.AllowAnyOrigin().AllowAnyHeader().AllowAnyMethod())); // v0.4.1 HTML版服务器同步：允许浏览器跨域调用（仍需登录令牌鉴权）
var app = builder.Build();
app.UseCors();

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
CREATE TABLE IF NOT EXISTS voucher_templates(id TEXT PRIMARY KEY, book_id TEXT, name TEXT, summary TEXT, lines_json TEXT, maker TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS report_templates(id TEXT PRIMARY KEY, book_id TEXT, name TEXT, rows_json TEXT, maker TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS cashflow_adjustments(id TEXT PRIMARY KEY, book_id TEXT, period_key TEXT, line_key TEXT, amount REAL DEFAULT 0, maker TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS tax_adjustments(id TEXT PRIMARY KEY, book_id TEXT, period_key TEXT, line_key TEXT, amount REAL DEFAULT 0, maker TEXT, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS stock_docs(id TEXT PRIMARY KEY, book_id TEXT, doc_no TEXT, doc_type TEXT, doc_date TEXT, partner_name TEXT, status TEXT DEFAULT 'draft', summary TEXT, maker TEXT, checker TEXT, voucher_id TEXT DEFAULT '', amount_total REAL DEFAULT 0, cost_total REAL DEFAULT 0, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS stock_doc_lines(id TEXT PRIMARY KEY, book_id TEXT, doc_id TEXT, product_name TEXT, unit TEXT DEFAULT '', qty REAL DEFAULT 0, price REAL DEFAULT 0, amount REAL DEFAULT 0, cost_price REAL DEFAULT 0, cost_amount REAL DEFAULT 0, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS stocktakes(id TEXT PRIMARY KEY, book_id TEXT, doc_no TEXT, doc_date TEXT, status TEXT DEFAULT 'draft', summary TEXT, maker TEXT, checker TEXT, voucher_id TEXT DEFAULT '', gain_amount REAL DEFAULT 0, loss_amount REAL DEFAULT 0, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS stocktake_lines(id TEXT PRIMARY KEY, book_id TEXT, stocktake_id TEXT, product_name TEXT, unit TEXT DEFAULT '', book_qty REAL DEFAULT 0, actual_qty REAL DEFAULT 0, diff_qty REAL DEFAULT 0, unit_cost REAL DEFAULT 0, diff_amount REAL DEFAULT 0, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS stock_settings(id TEXT PRIMARY KEY, book_id TEXT, cost_method TEXT DEFAULT 'moving_avg', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS payroll_settings(id TEXT PRIMARY KEY, book_id TEXT, threshold REAL DEFAULT 5000, pension_emp REAL DEFAULT 8, pension_co REAL DEFAULT 16, medical_emp REAL DEFAULT 2, medical_co REAL DEFAULT 6, unemployment_emp REAL DEFAULT 0.5, unemployment_co REAL DEFAULT 0.5, fund_emp REAL DEFAULT 7, fund_co REAL DEFAULT 7, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS payroll_employees(id TEXT PRIMARY KEY, book_id TEXT, user_name TEXT, bank_name TEXT DEFAULT '', bank_card TEXT DEFAULT '', special_deduction REAL DEFAULT 0, social_base REAL DEFAULT 0, fund_base REAL DEFAULT 0, tax_start_month INTEGER DEFAULT 1, version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS budgets(id TEXT PRIMARY KEY, book_id TEXT, year TEXT, month INTEGER DEFAULT 0, subject_code TEXT, subject_name TEXT DEFAULT '', dept TEXT DEFAULT '', amount REAL DEFAULT 0, summary TEXT DEFAULT '', maker TEXT DEFAULT '', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS contracts(id TEXT PRIMARY KEY, book_id TEXT, contract_no TEXT, title TEXT DEFAULT '', partner_name TEXT, kind TEXT DEFAULT '收款', amount REAL DEFAULT 0, sign_date TEXT DEFAULT '', end_date TEXT DEFAULT '', status TEXT DEFAULT '履行中', summary TEXT DEFAULT '', maker TEXT DEFAULT '', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS contract_plans(id TEXT PRIMARY KEY, book_id TEXT, contract_id TEXT, plan_date TEXT, amount REAL DEFAULT 0, paid_amount REAL DEFAULT 0, paid_date TEXT DEFAULT '', method TEXT DEFAULT '', summary TEXT DEFAULT '', maker TEXT DEFAULT '', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS expense_claims(id TEXT PRIMARY KEY, book_id TEXT, claim_no TEXT DEFAULT '', claimant TEXT DEFAULT '', claim_date TEXT DEFAULT '', reason TEXT DEFAULT '', dept TEXT DEFAULT '', pay_method TEXT DEFAULT '银行', pay_subject_code TEXT DEFAULT '1002', pay_subject_name TEXT DEFAULT '银行存款', total_amount REAL DEFAULT 0, status TEXT DEFAULT 'draft', attachment_note TEXT DEFAULT '', maker TEXT DEFAULT '', voucher_id TEXT DEFAULT '', voucher_no TEXT DEFAULT '', approval_instance_id TEXT DEFAULT '', reject_reason TEXT DEFAULT '', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS expense_lines(id TEXT PRIMARY KEY, book_id TEXT, claim_id TEXT, subject_code TEXT, subject_name TEXT DEFAULT '', amount REAL DEFAULT 0, summary TEXT DEFAULT '', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS approval_flows(id TEXT PRIMARY KEY, book_id TEXT DEFAULT '', biz_type TEXT, name TEXT DEFAULT '', steps_json TEXT DEFAULT '[]', enabled INTEGER DEFAULT 1, maker TEXT DEFAULT '', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS approval_instances(id TEXT PRIMARY KEY, book_id TEXT, biz_type TEXT, biz_id TEXT, title TEXT DEFAULT '', amount REAL DEFAULT 0, submitter TEXT DEFAULT '', status TEXT DEFAULT 'pending', current_step INTEGER DEFAULT 0, steps_json TEXT DEFAULT '[]', reject_reason TEXT DEFAULT '', submitted_at TEXT DEFAULT '', finished_at TEXT DEFAULT '', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS approval_records(id TEXT PRIMARY KEY, book_id TEXT, instance_id TEXT, biz_type TEXT, biz_id TEXT, step_index INTEGER DEFAULT 0, step_label TEXT DEFAULT '', approver TEXT DEFAULT '', action TEXT, comment TEXT DEFAULT '', acted_at TEXT DEFAULT '', version INTEGER DEFAULT 1, updated_at TEXT, updated_by TEXT, deleted INTEGER DEFAULT 0);

CREATE TABLE IF NOT EXISTS device_bindings(id TEXT PRIMARY KEY, device_code TEXT UNIQUE, device_name TEXT DEFAULT '', user_id TEXT, username TEXT, bound_by TEXT DEFAULT '', enabled INTEGER DEFAULT 1, created_at TEXT, updated_at TEXT, deleted INTEGER DEFAULT 0);
CREATE TABLE IF NOT EXISTS qr_login_requests(id TEXT PRIMARY KEY, token_hash TEXT UNIQUE, poll_hash TEXT, device_id TEXT, user_id TEXT, username TEXT, status TEXT DEFAULT 'pending', created_at TEXT, expires_at TEXT, decided_by TEXT DEFAULT '', decided_at TEXT DEFAULT '', session_token TEXT DEFAULT '');
CREATE TABLE IF NOT EXISTS employee_login_links(id TEXT PRIMARY KEY, token_hash TEXT UNIQUE, user_id TEXT, username TEXT, status TEXT DEFAULT 'pending', created_at TEXT, expires_at TEXT, created_by TEXT DEFAULT '', used_at TEXT DEFAULT '', device_code TEXT DEFAULT '');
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
// 补功能第1批：凭证记账/冲销标记列（旧库自动补列，旧凭证默认未记账未冲销）
foreach (var (col, def) in new[] { ("posted", "INTEGER DEFAULT 0"), ("posted_by", "TEXT DEFAULT ''"), ("posted_at", "TEXT DEFAULT ''"), ("reversed", "INTEGER DEFAULT 0"), ("reversal_of", "TEXT DEFAULT ''"), ("reversed_by_voucher", "TEXT DEFAULT ''") })
    if (Query($"SELECT name FROM pragma_table_info('vouchers') WHERE name='{col}'").Count == 0)
        Exec($"ALTER TABLE vouchers ADD COLUMN {col} {def}");
// 补功能第2批：数量金额账——科目数量核算标记/计量单位/期初数量/期初单价，分录数量列（旧库自动补列，旧数据默认0/空兼容）
foreach (var (col, def) in new[] { ("qty_enabled", "INTEGER DEFAULT 0"), ("unit", "TEXT DEFAULT ''"), ("opening_qty", "REAL DEFAULT 0"), ("opening_price", "REAL DEFAULT 0") })
    if (Query($"SELECT name FROM pragma_table_info('subjects') WHERE name='{col}'").Count == 0)
        Exec($"ALTER TABLE subjects ADD COLUMN {col} {def}");
if (Query("SELECT name FROM pragma_table_info('voucher_lines') WHERE name='quantity'").Count == 0)
    Exec("ALTER TABLE voucher_lines ADD COLUMN quantity REAL DEFAULT 0");
foreach (var m in new[] { "assets", "cashier", "aux" })
    foreach (var a in new[] { "view", "add", "edit", "delete", "audit", "print" })
        Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-admin',$m,$a)", ("$m", m), ("$a", a));
foreach (var m in new[] { "assets", "cashier", "aux" })
    foreach (var a in new[] { "view", "add", "edit" })
        Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee',$m,$a)", ("$m", m), ("$a", a));
// 补功能第3批：自定义报表模板/现金流量手工调整需报表新增/编辑权限（员工默认可建改，删除需报表删除权限或删自己建的）
foreach (var a in new[] { "view", "add", "edit" })
    Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee','reports',$a)", ("$a", a));
// 补功能第4批：税务+往来管理迁移（旧库自动补列，旧数据默认小规模/未勾选/未反核销兼容）
if (Query("SELECT name FROM pragma_table_info('books') WHERE name='taxpayer_type'").Count == 0)
    Exec("ALTER TABLE books ADD COLUMN taxpayer_type TEXT DEFAULT '小规模纳税人'");
foreach (var (col, def) in new[] { ("check_status", "TEXT DEFAULT '未勾选'"), ("check_period", "TEXT DEFAULT ''"), ("checked_by", "TEXT DEFAULT ''") })
    if (Query($"SELECT name FROM pragma_table_info('invoices') WHERE name='{col}'").Count == 0)
        Exec($"ALTER TABLE invoices ADD COLUMN {col} {def}");
foreach (var (col, def) in new[] { ("batch_id", "TEXT DEFAULT ''"), ("created_by", "TEXT DEFAULT ''"), ("reversed", "INTEGER DEFAULT 0"), ("reversed_by", "TEXT DEFAULT ''"), ("reversed_at", "TEXT DEFAULT ''") })
    if (Query($"SELECT name FROM pragma_table_info('settlements') WHERE name='{col}'").Count == 0)
        Exec($"ALTER TABLE settlements ADD COLUMN {col} {def}");
// 税务模块权限：管理员全权（下方通用授予不含 tax，这里单独补），员工默认查看/新增/编辑/打印（申报手工调整/勾选）；
// 往来/发票员工补打印权（催款单/账龄/勾选台账打印），反核销需往来删除权限（管理员默认有）。
foreach (var a in new[] { "view", "add", "edit", "delete", "audit", "print" })
    Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-admin','tax',$a)", ("$a", a));
foreach (var a in new[] { "view", "add", "edit", "print" })
    Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee','tax',$a)", ("$a", a));
foreach (var m in new[] { "ar_ap", "invoices" })
    Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee',$m,'print')", ("$m", m));
// 补功能第5批：库存细化+工资细化迁移（旧库自动补列，旧流水/旧工资默认无单据关联、未自动计算兼容）
if (Query("SELECT name FROM pragma_table_info('products') WHERE name='safety_stock'").Count == 0)
    Exec("ALTER TABLE products ADD COLUMN safety_stock REAL DEFAULT 0");
foreach (var (col, def) in new[] { ("doc_id", "TEXT DEFAULT ''"), ("doc_no", "TEXT DEFAULT ''"), ("cost_price", "REAL DEFAULT 0"), ("cost_amount", "REAL DEFAULT 0") })
    if (Query($"SELECT name FROM pragma_table_info('stock_moves') WHERE name='{col}'").Count == 0)
        Exec($"ALTER TABLE stock_moves ADD COLUMN {col} {def}");
foreach (var (col, def) in new[] { ("allowance", "REAL DEFAULT 0"), ("gross", "REAL DEFAULT 0"), ("special_deduction", "REAL DEFAULT 0"),
    ("pension_emp", "REAL DEFAULT 0"), ("medical_emp", "REAL DEFAULT 0"), ("unemployment_emp", "REAL DEFAULT 0"), ("fund_emp", "REAL DEFAULT 0"),
    ("pension_co", "REAL DEFAULT 0"), ("medical_co", "REAL DEFAULT 0"), ("unemployment_co", "REAL DEFAULT 0"), ("fund_co", "REAL DEFAULT 0"),
    ("company_social", "REAL DEFAULT 0"), ("company_cost", "REAL DEFAULT 0"), ("cum_gross", "REAL DEFAULT 0"), ("cum_taxable", "REAL DEFAULT 0"),
    ("cum_tax", "REAL DEFAULT 0"), ("bank_name", "TEXT DEFAULT ''"), ("bank_card", "TEXT DEFAULT ''"), ("auto_calc", "INTEGER DEFAULT 0"),
    ("voucher_id", "TEXT DEFAULT ''"), ("checker", "TEXT DEFAULT ''") })
    if (Query($"SELECT name FROM pragma_table_info('payroll') WHERE name='{col}'").Count == 0)
        Exec($"ALTER TABLE payroll ADD COLUMN {col} {def}");
// 库存/工资权限：管理员全权（下方通用授予已含 inventory/payroll）；员工补库存打印、工资新增/编辑/打印
// （旧版员工工资仅查看，算工资同步会被服务器拒绝；审核库存单据/盘点/工资仍需 audit 权限，管理员默认有，员工需管理员授权）
Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee','inventory','print')");
foreach (var a in new[] { "add", "edit", "print" })
    Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee','payroll',$a)", ("$a", a));
// 补功能第6批A：预算管理+合同管理权限（管理员全权，员工默认查看/新增/编辑/打印，删除需管理员授权）
foreach (var m in new[] { "budget", "contract" })
    foreach (var a in new[] { "view", "add", "edit", "delete", "audit", "print" })
        Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-admin',$m,$a)", ("$m", m), ("$a", a));
foreach (var m in new[] { "budget", "contract" })
    foreach (var a in new[] { "view", "add", "edit", "print" })
        Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee',$m,$a)", ("$m", m), ("$a", a));
// 补功能第6批B：费用报销+审批流迁移（凭证审批状态列，旧凭证默认未走审批兼容；
// 报销/审批表在上方建表区 CREATE IF NOT EXISTS，旧库启动自动补表）
foreach (var (col, def) in new[] { ("approval_status", "TEXT DEFAULT ''"), ("approval_instance_id", "TEXT DEFAULT ''") })
    if (Query($"SELECT name FROM pragma_table_info('vouchers') WHERE name='{col}'").Count == 0)
        Exec($"ALTER TABLE vouchers ADD COLUMN {col} {def}");
// 报销/审批权限：管理员全权；员工报销默认查看/新增/编辑/打印（删除需授权），
// 审批设置（approval 编辑）默认仅管理员，员工可查看待办/打印；具体审批人由审批链指定，不靠模块权限放行
foreach (var m in new[] { "expense", "approval" })
    foreach (var a in new[] { "view", "add", "edit", "delete", "audit", "print" })
        Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-admin',$m,$a)", ("$m", m), ("$a", a));
foreach (var a in new[] { "view", "add", "edit", "print" })
    Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee','expense',$a)", ("$a", a));
foreach (var a in new[] { "view", "print" })
    Exec("INSERT OR IGNORE INTO role_perms(role_id,module,action) VALUES('role-employee','approval',$a)", ("$a", a));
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
    // v0.4.4 权限开关全套：设过开关（permset:v2 标记）以勾选为准；旧员工无标记默认全开不锁人，
    // 但员工管理(users)不走默认全开，防借同步造账号提权。
    if (Query("SELECT 1 FROM user_perms WHERE user_id=$u AND module='permset' AND action='v2'", ("$u", u["id"])).Count > 0)
        return Query("SELECT 1 FROM user_perms WHERE user_id=$u AND module=$m AND action=$a", ("$u", u["id"]), ("$m", module), ("$a", action)).Count > 0;
    return module != "users";
}
bool PeriodLocked(string bookId, string ym) =>
    Query("SELECT 1 FROM periods WHERE book_id=$b AND ym=$y AND locked=1 AND deleted=0", ("$b", bookId), ("$y", ym)).Count > 0;
object Deny() => new { ok = false, err = "无权限" };
// 补功能第5批：个税累计预扣法（居民个人工资薪金综合所得年度税率表）+ 社保公积金比例计算，服务器与客户端同口径
double CumTaxSrv(double cumTaxable)
{
    if (cumTaxable <= 0) return 0;
    var brackets = new[] { (36000d, 0.03, 0d), (144000d, 0.10, 2520d), (300000d, 0.20, 16920d), (420000d, 0.25, 31920d), (660000d, 0.30, 52920d), (960000d, 0.35, 85920d), (double.MaxValue, 0.45, 181920d) };
    foreach (var (limit, rate, quick) in brackets)
        if (cumTaxable <= limit) return Math.Round(cumTaxable * rate - quick, 2);
    return 0;
}
double R2(double v) => Math.Round(v, 2);
object NeedLogin() => new { ok = false, err = "未登录或登录过期" };

app.MapGet("/", () => Results.Content($"<html><meta charset=utf-8><title>夏种财务专业版服务器</title><body style='font-family:sans-serif;padding:40px'><h2>夏种财务专业版 · 服务器运行中 ✅</h2><p>这个地址是给<b>员工客户端程序</b>填的，不用在浏览器里操作。</p><p>请在员工电脑打开 XiazhangPro.Client.exe，服务器地址填本机局域网 IP:{serverPort}（如 http://192.168.1.10:{serverPort}），员工号 hecunzhen 或 admin 登录。</p><p>服务器的启动/停止/端口/备份等管理，请在管理员电脑打开「夏种财务服务器管理」图形界面。</p></body></html>", "text/html"));
app.MapGet("/api/health", () => Results.Json(new { ok = true, app = "夏种财务专业版服务器", version = "0.4.7", port = serverPort }));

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
        ok = true, app = "夏种财务专业版服务器", version = "0.4.1", port = serverPort,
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

// ---------- v0.4.2 扫码授权登录：10 台电脑各绑一个员工，管理员扫码批准 ----------
// 安全：设备绑定码仅管理员可见/发放；登录令牌一次性、2 分钟过期、绑定员工与设备；
// 令牌与轮询密钥只存哈希；仅管理员可批准/拒绝；批准后会话只下发一次；全程审计日志。
string QrHash(string v) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("xzqr$" + v))).ToLowerInvariant();
string QrRand(int bytes) => Convert.ToHexString(RandomNumberGenerator.GetBytes(bytes)).ToLowerInvariant();
bool IsAdmin(Dictionary<string, object?> u) => (string?)u["role_id"] == "role-admin";
Dictionary<string, object?>? QrByToken(string token) =>
    string.IsNullOrWhiteSpace(token) ? null :
    Query("SELECT * FROM qr_login_requests WHERE token_hash=$h", ("$h", QrHash(token.Trim()))).FirstOrDefault();
bool QrExpired(Dictionary<string, object?> r) => DateTime.Parse((string)r["expires_at"]!) < DateTime.UtcNow;
object QrInfo(Dictionary<string, object?> r)
{
    var dev = Query("SELECT device_name FROM device_bindings WHERE id=$id", ("$id", r["device_id"])).FirstOrDefault();
    var usr = Query("SELECT name FROM users WHERE id=$id", ("$id", r["user_id"])).FirstOrDefault();
    return new { ok = true, username = r["username"], name = usr?["name"], device_name = dev?["device_name"],
        status = (string)r["status"]! == "pending" && QrExpired(r) ? "expired" : r["status"], expires_at = r["expires_at"] };
}
// 管理员：设备绑定列表（10 台可扩展）
app.MapGet("/api/qr/devices", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!IsAdmin(u)) return Results.Json(new { ok = false, err = "仅管理员可管理设备绑定" });
    var rows = Query("SELECT d.id,d.device_code,d.device_name,d.username,d.bound_by,d.enabled,d.created_at,d.updated_at,usr.name AS name FROM device_bindings d LEFT JOIN users usr ON usr.id=d.user_id WHERE d.deleted=0 ORDER BY d.created_at");
    return Results.Json(new { ok = true, devices = rows });
});
// 管理员：给员工生成设备绑定（返回设备绑定码，交给对应电脑首次绑定）
app.MapPost("/api/qr/devices/bind", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!IsAdmin(u)) return Results.Json(new { ok = false, err = "仅管理员可绑定设备" });
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var uname = b.GetValueOrDefault("username", "").Trim();
    var dname = b.GetValueOrDefault("device_name", "").Trim();
    if (uname == "") return Results.Json(new { ok = false, err = "请选择员工账号" });
    var emp = Query("SELECT * FROM users WHERE lower(username)=lower($u) AND deleted=0", ("$u", uname)).FirstOrDefault();
    if (emp == null) return Results.Json(new { ok = false, err = "员工账号不存在（请先在专业版客户端建员工）" });
    if ((long)(emp["enabled"] ?? 1L) == 0) return Results.Json(new { ok = false, err = "该员工账号已停用" });
    if (dname == "") dname = (string?)emp["name"] + "的电脑";
    await writeLock.WaitAsync();
    try
    {
        var id = Guid.NewGuid().ToString("N");
        var code = "XZ" + QrRand(8).ToUpperInvariant();
        Exec("INSERT INTO device_bindings(id,device_code,device_name,user_id,username,bound_by,enabled,created_at,updated_at,deleted) VALUES($id,$c,$dn,$uid,$un,$by,1,$t,$t,0)",
            ("$id", id), ("$c", code), ("$dn", dname), ("$uid", emp["id"]), ("$un", emp["username"]), ("$by", u["username"]), ("$t", Now()));
        Log((string)u["username"]!, "设备绑定", $"{dname} 绑定员工 {emp["username"]}");
        return Results.Json(new { ok = true, id, device_code = code, device_name = dname, username = emp["username"], name = emp["name"] });
    }
    finally { writeLock.Release(); }
});
// 管理员：解绑 / 重置设备码（旧码与待处理登录请求立即失效）
app.MapPost("/api/qr/devices/unbind", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!IsAdmin(u)) return Results.Json(new { ok = false, err = "仅管理员可解绑设备" });
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    await writeLock.WaitAsync();
    try
    {
        var d = Query("SELECT * FROM device_bindings WHERE id=$id AND deleted=0", ("$id", b.GetValueOrDefault("id", ""))).FirstOrDefault();
        if (d == null) return Results.Json(new { ok = false, err = "绑定不存在" });
        Exec("UPDATE device_bindings SET deleted=1, enabled=0, updated_at=$t WHERE id=$id", ("$t", Now()), ("$id", d["id"]));
        Exec("UPDATE qr_login_requests SET status='rejected', decided_by=$by, decided_at=$t WHERE device_id=$id AND status='pending'", ("$by", u["username"]), ("$t", Now()), ("$id", d["id"]));
        Log((string)u["username"]!, "设备解绑", $"{d["device_name"]}（{d["username"]}）");
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/qr/devices/reset", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!IsAdmin(u)) return Results.Json(new { ok = false, err = "仅管理员可重置设备码" });
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    await writeLock.WaitAsync();
    try
    {
        var d = Query("SELECT * FROM device_bindings WHERE id=$id AND deleted=0", ("$id", b.GetValueOrDefault("id", ""))).FirstOrDefault();
        if (d == null) return Results.Json(new { ok = false, err = "绑定不存在" });
        var code = "XZ" + QrRand(8).ToUpperInvariant();
        Exec("UPDATE device_bindings SET device_code=$c, updated_at=$t WHERE id=$id", ("$c", code), ("$t", Now()), ("$id", d["id"]));
        Exec("UPDATE qr_login_requests SET status='rejected', decided_by=$by, decided_at=$t WHERE device_id=$id AND status='pending'", ("$by", u["username"]), ("$t", Now()), ("$id", d["id"]));
        Log((string)u["username"]!, "设备码重置", $"{d["device_name"]}（{d["username"]}）");
        return Results.Json(new { ok = true, device_code = code });
    }
    finally { writeLock.Release(); }
});
// 员工电脑首次绑定校验：设备码 + 员工账号必须与管理员绑定一致
app.MapPost("/api/qr/device/check", async (HttpRequest req) =>
{
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var d = Query("SELECT * FROM device_bindings WHERE device_code=$c AND deleted=0 AND enabled=1", ("$c", b.GetValueOrDefault("device_code", "").Trim().ToUpperInvariant())).FirstOrDefault();
    if (d == null) return Results.Json(new { ok = false, err = "设备绑定码不正确或已解绑，请联系管理员" });
    var uname = b.GetValueOrDefault("username", "").Trim();
    if (uname != "" && !string.Equals(uname, (string?)d["username"], StringComparison.OrdinalIgnoreCase))
        return Results.Json(new { ok = false, err = "该设备码绑定的不是这个员工账号" });
    var emp = Query("SELECT name, enabled FROM users WHERE id=$id AND deleted=0", ("$id", d["user_id"])).FirstOrDefault();
    if (emp == null || (long)(emp["enabled"] ?? 1L) == 0) return Results.Json(new { ok = false, err = "绑定员工账号已停用" });
    return Results.Json(new { ok = true, username = d["username"], name = emp["name"], device_name = d["device_name"] });
});
// 员工电脑：生成一次性登录请求（二维码内容含令牌，2 分钟过期；新请求作废旧的待处理请求）
app.MapPost("/api/qr/request", async (HttpRequest req) =>
{
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var d = Query("SELECT * FROM device_bindings WHERE device_code=$c AND deleted=0 AND enabled=1", ("$c", b.GetValueOrDefault("device_code", "").Trim().ToUpperInvariant())).FirstOrDefault();
    if (d == null) return Results.Json(new { ok = false, err = "本机未绑定或已被解绑，请联系管理员重新绑定" });
    var emp = Query("SELECT * FROM users WHERE id=$id AND deleted=0", ("$id", d["user_id"])).FirstOrDefault();
    if (emp == null || (long)(emp["enabled"] ?? 1L) == 0) return Results.Json(new { ok = false, err = "绑定员工账号已停用" });
    await writeLock.WaitAsync();
    try
    {
        Exec("UPDATE qr_login_requests SET status='expired' WHERE device_id=$id AND status='pending'", ("$id", d["id"]));
        var id = Guid.NewGuid().ToString("N");
        var token = QrRand(32); var pollKey = QrRand(32);
        var exp = DateTime.UtcNow.AddMinutes(2);
        Exec("INSERT INTO qr_login_requests(id,token_hash,poll_hash,device_id,user_id,username,status,created_at,expires_at) VALUES($id,$th,$ph,$did,$uid,$un,'pending',$t,$e)",
            ("$id", id), ("$th", QrHash(token)), ("$ph", QrHash(pollKey)), ("$did", d["id"]), ("$uid", emp["id"]), ("$un", emp["username"]), ("$t", Now()), ("$e", exp.ToString("o")));
        Log((string)emp["username"]!, "扫码登录请求", $"{d["device_name"]} 生成登录二维码（2分钟有效）");
        return Results.Json(new { ok = true, request_id = id, token, poll_key = pollKey, username = emp["username"], name = emp["name"], device_name = d["device_name"], expires_at = exp.ToString("o") });
    }
    finally { writeLock.Release(); }
});
// 员工电脑轮询：批准后会话令牌只下发一次，随即请求作废
app.MapPost("/api/qr/poll", async (HttpRequest req) =>
{
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var r = Query("SELECT * FROM qr_login_requests WHERE id=$id", ("$id", b.GetValueOrDefault("request_id", ""))).FirstOrDefault();
    if (r == null || (string?)r["poll_hash"] != QrHash(b.GetValueOrDefault("poll_key", "")))
        return Results.Json(new { ok = false, err = "登录请求不存在" });
    var status = (string)r["status"]!;
    if (status == "pending" && QrExpired(r))
    {
        Exec("UPDATE qr_login_requests SET status='expired' WHERE id=$id AND status='pending'", ("$id", r["id"]));
        Log((string)r["username"]!, "扫码登录过期", "二维码超过2分钟未获授权");
        return Results.Json(new { ok = true, status = "expired" });
    }
    if (status == "approved")
    {
        await writeLock.WaitAsync();
        try
        {
            var cur = Query("SELECT * FROM qr_login_requests WHERE id=$id", ("$id", r["id"])).FirstOrDefault();
            if (cur == null || (string)cur["status"]! != "approved" || string.IsNullOrEmpty((string?)cur["session_token"]))
                return Results.Json(new { ok = true, status = "used" });
            Exec("UPDATE qr_login_requests SET status='used', session_token='' WHERE id=$id", ("$id", r["id"]));
            var emp = Query("SELECT id,username,name,role_id FROM users WHERE id=$id", ("$id", r["user_id"])).FirstOrDefault();
            Log((string)r["username"]!, "扫码登录成功", $"管理员 {r["decided_by"]} 已授权");
            return Results.Json(new { ok = true, status = "approved", token = cur["session_token"], user = emp });
        }
        finally { writeLock.Release(); }
    }
    return Results.Json(new { ok = true, status });
});
// 管理员扫码后查看请求（不消耗令牌），确认是本人电脑再批准
app.MapPost("/api/qr/info", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!IsAdmin(u)) return Results.Json(new { ok = false, err = "仅管理员可授权扫码登录" });
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var r = QrByToken(b.GetValueOrDefault("token", ""));
    if (r == null) return Results.Json(new { ok = false, err = "二维码无效" });
    return Results.Json(QrInfo(r));
});
// 管理员批准/拒绝（一次性：已处理/已过期不可再批）
app.MapPost("/api/qr/decide", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!IsAdmin(u)) return Results.Json(new { ok = false, err = "仅管理员可授权扫码登录" });
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var r = QrByToken(b.GetValueOrDefault("token", ""));
    if (r == null) return Results.Json(new { ok = false, err = "二维码无效" });
    await writeLock.WaitAsync();
    try
    {
        var cur = Query("SELECT * FROM qr_login_requests WHERE id=$id", ("$id", r["id"])).FirstOrDefault()!;
        if ((string)cur["status"]! != "pending")
            return Results.Json(new { ok = false, err = "该二维码已处理（" + cur["status"] + "），不能重复使用" });
        if (QrExpired(cur))
        {
            Exec("UPDATE qr_login_requests SET status='expired' WHERE id=$id", ("$id", cur["id"]));
            Log((string)u["username"]!, "扫码授权过期", $"{cur["username"]} 的二维码已过期");
            return Results.Json(new { ok = false, err = "二维码已过期（2分钟），请员工电脑重新生成" });
        }
        var approve = b.GetValueOrDefault("approve", "") == "true";
        if (!approve)
        {
            Exec("UPDATE qr_login_requests SET status='rejected', decided_by=$by, decided_at=$t WHERE id=$id", ("$by", u["username"]), ("$t", Now()), ("$id", cur["id"]));
            Log((string)u["username"]!, "扫码登录拒绝", $"拒绝 {cur["username"]} 的登录请求");
            return Results.Json(new { ok = true, status = "rejected" });
        }
        var emp = Query("SELECT * FROM users WHERE id=$id AND deleted=0", ("$id", cur["user_id"])).FirstOrDefault();
        if (emp == null || (long)(emp["enabled"] ?? 1L) == 0) return Results.Json(new { ok = false, err = "员工账号已停用，不能授权" });
        var tok = Guid.NewGuid().ToString("N");
        Exec("INSERT INTO sessions(token,user_id,expires) VALUES($t,$u,$e)", ("$t", tok), ("$u", emp["id"]), ("$e", DateTime.UtcNow.AddDays(7).ToString("o")));
        Exec("UPDATE qr_login_requests SET status='approved', decided_by=$by, decided_at=$t, session_token=$tok WHERE id=$id", ("$by", u["username"]), ("$t", Now()), ("$tok", tok), ("$id", cur["id"]));
        Log((string)u["username"]!, "扫码登录批准", $"授权 {cur["username"]} 登录");
        return Results.Json(new { ok = true, status = "approved", username = cur["username"] });
    }
    finally { writeLock.Release(); }
});

// 通用 CRUD（带版本与软删，供同步）
string[] Tables = { "users", "roles", "books", "subjects", "vouchers", "voucher_templates", "report_templates", "cashflow_adjustments", "tax_adjustments", "partners", "ar_ap_docs", "settlements", "invoices", "products", "stock_moves", "stock_docs", "stock_doc_lines", "stocktakes", "stocktake_lines", "stock_settings", "payroll", "payroll_settings", "payroll_employees", "budgets", "contracts", "contract_plans", "expense_claims", "expense_lines", "approval_flows", "approval_instances", "approval_records", "periods", "fixed_assets", "asset_depr", "bank_statements", "aux_items" };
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
            var module = ch.Table == "users" ? "users" : ch.Table == "roles" ? "roles" : ch.Table == "books" ? "books" : ch.Table == "subjects" ? "subjects" : ch.Table == "vouchers" || ch.Table == "voucher_templates" ? "vouchers" : ch.Table == "report_templates" || ch.Table == "cashflow_adjustments" ? "reports" : ch.Table == "tax_adjustments" ? "tax" : ch.Table == "invoices" ? "invoices" : ch.Table == "products" || ch.Table == "stock_moves" || ch.Table.StartsWith("stock") ? "inventory" : ch.Table.StartsWith("payroll") ? "payroll" : ch.Table == "budgets" ? "budget" : ch.Table.StartsWith("contract") ? "contract" : ch.Table.StartsWith("expense") ? "expense" : ch.Table.StartsWith("approval") ? "approval" : ch.Table == "periods" ? "close" : ch.Table == "fixed_assets" || ch.Table == "asset_depr" ? "assets" : ch.Table == "bank_statements" ? "cashier" : ch.Table == "aux_items" ? "aux" : "ar_ap";
            // 已结账期间凭证不可改删（服务器权威拦截；新旧期间都查，防改月份绕过）
            if (ch.Table == "vouchers" && ch.Fields.TryGetValue("book_id", out var pb) && ch.Fields.TryGetValue("ym", out var py) && PeriodLocked(pb, py)) continue;
            if (ch.Table == "vouchers" && ch.Fields.TryGetValue("id", out var existVid))
            {
                var existV = Query("SELECT book_id, ym, status, COALESCE(posted,0) AS posted, COALESCE(approval_status,'') AS approval_status FROM vouchers WHERE id=$id", ("$id", existVid));
                if (existV.Count > 0)
                {
                    // 已记账凭证锁定：同步推送不可改删（反记账仅管理员走专用接口）
                    if (Convert.ToInt64(existV[0]["posted"] ?? 0L) == 1) continue;
                    // 补功能第6批B：审批中的凭证锁定，同步不可改删（等审批通过自动审核或驳回退回后再改）
                    if ((string?)existV[0]["approval_status"] == "pending") continue;
                    if (PeriodLocked((string)existV[0]["book_id"]!, (string)existV[0]["ym"]!)) continue;
                    // 无审核权限不能靠同步把凭证改成已审核
                    if (ch.Fields.TryGetValue("status", out var inSt) && inSt == "audited" && (string?)existV[0]["status"] != "audited" && !Can(u, "vouchers", "audit")) continue;
                }
                else if (ch.Fields.TryGetValue("status", out var newSt) && newSt == "audited" && !Can(u, "vouchers", "audit")) continue;
            }
            var action = ch.Deleted ? "delete" : "edit";
            // 凭证/模板删除须真有删除权限（模板本人且有编辑权也可删自己的），不能借新增权限删
            if (ch.Deleted && (ch.Table == "vouchers" || ch.Table == "voucher_templates" || ch.Table == "report_templates" || ch.Table == "cashflow_adjustments" || ch.Table == "tax_adjustments" || ch.Table == "budgets" || ch.Table == "contracts" || ch.Table == "contract_plans" || ch.Table == "expense_claims" || ch.Table == "expense_lines" || ch.Table == "approval_flows"))
            {
                string delModule = ch.Table == "report_templates" || ch.Table == "cashflow_adjustments" ? "reports" : ch.Table == "tax_adjustments" ? "tax" : ch.Table == "budgets" ? "budget" : ch.Table.StartsWith("contract") ? "contract" : ch.Table.StartsWith("expense") ? "expense" : ch.Table == "approval_flows" ? "approval" : "vouchers";
                bool mayDelete = Can(u, delModule, "delete");
                if (!mayDelete && ch.Table != "vouchers" && ch.Table != "budgets" && !ch.Table.StartsWith("contract") && !ch.Table.StartsWith("expense") && ch.Table != "approval_flows" && Can(u, delModule, "edit") && ch.Fields.TryGetValue("id", out var tplId))
                {
                    var tplRow = Query($"SELECT maker FROM {ch.Table} WHERE id=$id", ("$id", tplId));
                    mayDelete = tplRow.Count > 0 && (string?)tplRow[0]["maker"] == (string?)u["username"];
                }
                if (!mayDelete) continue;
            }
            else if (!Can(u, module, action) && !Can(u, module, "add")) continue;
            // 补功能第4批同步守卫：反核销（settlements.reversed 置1）需往来删除权限，不能借编辑权绕过；
            // 发票勾选状态/账套纳税人类型只接受合法值，非法值整条拒绝防脏数据。
            if (ch.Table == "settlements" && ch.Fields.TryGetValue("reversed", out var revIn) && revIn == "1" && ch.Fields.TryGetValue("id", out var settleId))
            {
                var existS = Query("SELECT COALESCE(reversed,0) AS reversed FROM settlements WHERE id=$id", ("$id", settleId));
                if (existS.Count > 0 && Convert.ToInt64(existS[0]["reversed"] ?? 0L) == 0 && !Can(u, "ar_ap", "delete")) continue;
            }
            if (ch.Table == "invoices" && ch.Fields.TryGetValue("check_status", out var csIn)
                && csIn != "未勾选" && csIn != "已勾选" && csIn != "已抵扣") continue;
            if (ch.Table == "books" && ch.Fields.TryGetValue("taxpayer_type", out var ttIn)
                && ttIn != "小规模纳税人" && ttIn != "一般纳税人") continue;
            // 补功能第5批同步守卫：已审核出入库单/盘点单锁定（同步不可改删，审核只能走专用接口，防绕过成本计算）；
            // 同步推送不能把单据/工资直接置为已审核（需对应 audit 权限，且单据审核必须走接口生成流水）；
            // 成本方法/单据类型只接受合法值；工资 auto_calc=1 时服务器按累计预扣法+社保比例权威复算覆盖税额/社保/实发。
            if ((ch.Table == "stock_docs" || ch.Table == "stocktakes") && ch.Fields.TryGetValue("id", out var docIdIn))
            {
                var existDoc = Query($"SELECT status FROM {ch.Table} WHERE id=$id", ("$id", docIdIn));
                if (existDoc.Count > 0 && (string?)existDoc[0]["status"] == "audited") continue;
                if (ch.Fields.TryGetValue("status", out var docSt) && docSt == "audited") continue;
            }
            if ((ch.Table == "stock_doc_lines" || ch.Table == "stocktake_lines") && ch.Fields.TryGetValue(ch.Table == "stock_doc_lines" ? "doc_id" : "stocktake_id", out var parentId))
            {
                string parentTable = ch.Table == "stock_doc_lines" ? "stock_docs" : "stocktakes";
                var parent = Query($"SELECT status FROM {parentTable} WHERE id=$id", ("$id", parentId));
                if (parent.Count > 0 && (string?)parent[0]["status"] == "audited") continue;
            }
            if (ch.Table == "stock_docs" && ch.Fields.TryGetValue("doc_type", out var dtIn)
                && dtIn != "purchase_in" && dtIn != "sale_out" && dtIn != "other_in" && dtIn != "other_out") continue;
            if (ch.Table == "stock_settings" && ch.Fields.TryGetValue("cost_method", out var cmIn)
                && cmIn != "moving_avg" && cmIn != "fifo") continue;
            if (ch.Table == "payroll" && ch.Fields.TryGetValue("status", out var paySt) && paySt == "audited" && !Can(u, "payroll", "audit")) continue;
            if (ch.Table == "payroll" && !ch.Deleted && ch.Fields.GetValueOrDefault("auto_calc", "0") == "1"
                && ch.Fields.TryGetValue("book_id", out var payBook) && ch.Fields.TryGetValue("ym", out var payYm) && payYm.Length == 7)
            {
                double PF(string k) => double.TryParse(ch.Fields.GetValueOrDefault(k, "0"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
                string payName = ch.Fields.GetValueOrDefault("user_name", "");
                var setRow = Query("SELECT * FROM payroll_settings WHERE book_id=$b AND deleted=0 ORDER BY version DESC LIMIT 1", ("$b", payBook));
                double SR(string k, double def) => setRow.Count > 0 && setRow[0][k] != null ? Convert.ToDouble(setRow[0][k]) : def;
                var empRow = Query("SELECT * FROM payroll_employees WHERE book_id=$b AND user_name=$n AND deleted=0 ORDER BY version DESC LIMIT 1", ("$b", payBook), ("$n", payName));
                double ER(string k) => empRow.Count > 0 && empRow[0][k] != null ? Convert.ToDouble(empRow[0][k]) : 0;
                double gross = R2(PF("base") + PF("bonus") + PF("allowance"));
                double socialBase = ER("social_base") > 0 ? ER("social_base") : gross;
                double fundBase = ER("fund_base") > 0 ? ER("fund_base") : gross;
                double penE = R2(socialBase * SR("pension_emp", 8) / 100), medE = R2(socialBase * SR("medical_emp", 2) / 100),
                       uneE = R2(socialBase * SR("unemployment_emp", 0.5) / 100), fundE = R2(fundBase * SR("fund_emp", 7) / 100);
                double penC = R2(socialBase * SR("pension_co", 16) / 100), medC = R2(socialBase * SR("medical_co", 6) / 100),
                       uneC = R2(socialBase * SR("unemployment_co", 0.5) / 100), fundC = R2(fundBase * SR("fund_co", 7) / 100);
                double personal = R2(penE + medE + uneE + fundE), company = R2(penC + medC + uneC + fundC);
                double special = empRow.Count > 0 ? ER("special_deduction") : PF("special_deduction");
                int startMonth = empRow.Count > 0 ? Math.Clamp((int)ER("tax_start_month"), 1, 12) : 1;
                int curMonth = int.TryParse(payYm.Substring(5, 2), out var cm2) ? cm2 : 1;
                int months = Math.Max(1, curMonth - startMonth + 1);
                var prior = Query("SELECT COALESCE(SUM(CASE WHEN gross>0 THEN gross ELSE base+bonus+allowance END),0) AS g, COALESCE(SUM(special_deduction),0) AS sp, COALESCE(SUM(social),0) AS so, COALESCE(SUM(tax),0) AS tx FROM payroll WHERE book_id=$b AND user_name=$n AND deleted=0 AND substr(ym,1,4)=$y AND ym<$ym AND id<>$id",
                    ("$b", payBook), ("$n", payName), ("$y", payYm.Substring(0, 4)), ("$ym", payYm), ("$id", ch.Fields.GetValueOrDefault("id", "")));
                double cumGross = R2(Convert.ToDouble(prior[0]["g"]) + gross);
                double cumTaxable = R2(cumGross - SR("threshold", 5000) * months - (Convert.ToDouble(prior[0]["sp"]) + special) - (Convert.ToDouble(prior[0]["so"]) + personal));
                double cumTax = CumTaxSrv(cumTaxable);
                double monthTax = R2(Math.Max(0, cumTax - Convert.ToDouble(prior[0]["tx"])));
                string Inv(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
                ch.Fields["gross"] = Inv(gross); ch.Fields["special_deduction"] = Inv(special);
                ch.Fields["pension_emp"] = Inv(penE); ch.Fields["medical_emp"] = Inv(medE); ch.Fields["unemployment_emp"] = Inv(uneE); ch.Fields["fund_emp"] = Inv(fundE);
                ch.Fields["pension_co"] = Inv(penC); ch.Fields["medical_co"] = Inv(medC); ch.Fields["unemployment_co"] = Inv(uneC); ch.Fields["fund_co"] = Inv(fundC);
                ch.Fields["social"] = Inv(personal); ch.Fields["company_social"] = Inv(company); ch.Fields["company_cost"] = Inv(R2(gross + company));
                ch.Fields["tax"] = Inv(monthTax); ch.Fields["net"] = Inv(R2(gross - personal - monthTax - PF("deduct")));
                ch.Fields["cum_gross"] = Inv(cumGross); ch.Fields["cum_taxable"] = Inv(Math.Max(0, cumTaxable)); ch.Fields["cum_tax"] = Inv(cumTax);
                if (empRow.Count > 0)
                {
                    if (ch.Fields.GetValueOrDefault("bank_card", "") == "") ch.Fields["bank_card"] = (string?)empRow[0]["bank_card"] ?? "";
                    if (ch.Fields.GetValueOrDefault("bank_name", "") == "") ch.Fields["bank_name"] = (string?)empRow[0]["bank_name"] ?? "";
                }
            }
            // 补功能第6批A同步守卫：预算年度/月份/金额、合同类型/状态/日期、计划金额合法值校验，非法整条拒绝防脏数据
            if (!ch.Deleted && ch.Table == "budgets")
            {
                string by = ch.Fields.GetValueOrDefault("year", "");
                if (by.Length != 4 || !int.TryParse(by, out var byn) || byn < 2000 || byn > 2100) continue;
                if (!int.TryParse(ch.Fields.GetValueOrDefault("month", "0"), out var bm) || bm < 0 || bm > 12) continue;
                if (!double.TryParse(ch.Fields.GetValueOrDefault("amount", "0"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var ba) || ba < 0) continue;
                if (ch.Fields.GetValueOrDefault("subject_code", "").Trim() == "") continue;
            }
            if (!ch.Deleted && ch.Table == "contracts")
            {
                string ck = ch.Fields.GetValueOrDefault("kind", ""), cs = ch.Fields.GetValueOrDefault("status", "");
                if (ck != "收款" && ck != "付款") continue;
                if (cs != "履行中" && cs != "已完成" && cs != "已终止") continue;
                if (!double.TryParse(ch.Fields.GetValueOrDefault("amount", "0"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var ca) || ca < 0) continue;
                string sd = ch.Fields.GetValueOrDefault("sign_date", ""), ed = ch.Fields.GetValueOrDefault("end_date", "");
                if (sd != "" && !DateTime.TryParse(sd, out _)) continue;
                if (ed != "" && !DateTime.TryParse(ed, out _)) continue;
                if (sd != "" && ed != "" && string.CompareOrdinal(ed, sd) < 0) continue;
                if (ch.Fields.GetValueOrDefault("contract_no", "").Trim() == "" || ch.Fields.GetValueOrDefault("partner_name", "").Trim() == "") continue;
            }
            if (!ch.Deleted && ch.Table == "contract_plans")
            {
                if (!double.TryParse(ch.Fields.GetValueOrDefault("amount", "0"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var pa) || pa <= 0) continue;
                if (!double.TryParse(ch.Fields.GetValueOrDefault("paid_amount", "0"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var pp) || pp < 0 || pp > pa + 0.005) continue;
                if (!DateTime.TryParse(ch.Fields.GetValueOrDefault("plan_date", ""), out _)) continue;
                string pd = ch.Fields.GetValueOrDefault("paid_date", "");
                if (pd != "" && !DateTime.TryParse(pd, out _)) continue;
                if (ch.Fields.GetValueOrDefault("contract_id", "") == "") continue;
            }
            // 补功能第6批B同步守卫：审批实例/记录只能由服务器审批引擎写（同步推送一律拒绝，防伪造审批）；
            // 报销单状态只能经提交/审批/生成凭证接口流转，同步只能保存草稿（已驳回可改回草稿重提），
            // 待审批/已通过/已生成凭证的报销单及其明细锁定；审批流设置校验业务类型与步骤JSON合法值。
            if (ch.Table == "approval_instances" || ch.Table == "approval_records") continue;
            if (ch.Table == "expense_claims" && ch.Fields.TryGetValue("id", out var claimIdIn))
            {
                var existClaim = Query("SELECT status FROM expense_claims WHERE id=$id", ("$id", claimIdIn));
                string existSt = existClaim.Count > 0 ? (string?)existClaim[0]["status"] ?? "draft" : "draft";
                if (existSt == "pending" || existSt == "approved" || existSt == "vouchered") continue;
                string inSt2 = ch.Fields.GetValueOrDefault("status", "draft");
                if (!ch.Deleted && inSt2 != "draft") continue;
                if (!ch.Deleted)
                {
                    string pm = ch.Fields.GetValueOrDefault("pay_method", "银行");
                    if (pm != "现金" && pm != "银行" && pm != "其他应付") continue;
                    string cd = ch.Fields.GetValueOrDefault("claim_date", "");
                    if (cd != "" && !DateTime.TryParse(cd, out _)) continue;
                    if (!double.TryParse(ch.Fields.GetValueOrDefault("total_amount", "0"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var ta) || ta < 0) continue;
                }
            }
            if (ch.Table == "expense_lines" && !ch.Deleted)
            {
                if (!double.TryParse(ch.Fields.GetValueOrDefault("amount", "0"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var la) || la <= 0) continue;
                if (ch.Fields.GetValueOrDefault("subject_code", "").Trim() == "" || ch.Fields.GetValueOrDefault("claim_id", "") == "") continue;
                var parentClaim = Query("SELECT status FROM expense_claims WHERE id=$id", ("$id", ch.Fields.GetValueOrDefault("claim_id", "")));
                if (parentClaim.Count > 0 && (string?)parentClaim[0]["status"] is "pending" or "approved" or "vouchered") continue;
            }
            if (ch.Table == "expense_lines" && ch.Deleted && ch.Fields.TryGetValue("id", out var lineIdIn))
            {
                var existLine = Query("SELECT claim_id FROM expense_lines WHERE id=$id", ("$id", lineIdIn));
                if (existLine.Count > 0)
                {
                    var pc = Query("SELECT status FROM expense_claims WHERE id=$id", ("$id", existLine[0]["claim_id"]));
                    if (pc.Count > 0 && (string?)pc[0]["status"] is "pending" or "approved" or "vouchered") continue;
                }
            }
            if (!ch.Deleted && ch.Table == "approval_flows")
            {
                string bt = ch.Fields.GetValueOrDefault("biz_type", "");
                if (bt != "expense" && bt != "voucher") continue;
                try
                {
                    using var stepsDoc = JsonDocument.Parse(ch.Fields.GetValueOrDefault("steps_json", "[]"));
                    if (stepsDoc.RootElement.ValueKind != JsonValueKind.Array) continue;
                    bool badStep = false;
                    foreach (var stEl in stepsDoc.RootElement.EnumerateArray())
                    {
                        string ap = stEl.ValueKind == JsonValueKind.Object && stEl.TryGetProperty("approver", out var apEl) && apEl.ValueKind == JsonValueKind.String ? apEl.GetString() ?? "" : "";
                        double minAmt = stEl.ValueKind == JsonValueKind.Object && stEl.TryGetProperty("min_amount", out var maEl) && maEl.ValueKind == JsonValueKind.Number ? maEl.GetDouble() : -1;
                        if (ap.Trim() == "" || minAmt < 0) { badStep = true; break; }
                    }
                    if (badStep) continue;
                }
                catch { continue; }
            }
            // v0.4.4：离线新建员工/改权限排队同步——users 变更可带 perms_json 专属权限一并落库；
            // 仅管理员（或有 users 编辑权）可推送员工账号，防普通员工借同步造账号/提权；同名账号不同 id 拒绝防覆盖。
            string? userPermsJson = null;
            if (ch.Table == "users")
            {
                if ((string?)u["role_id"] != "role-admin" && !Can(u, "users", "edit")) continue;
                if (ch.Fields.TryGetValue("perms_json", out var pj)) { userPermsJson = pj; ch.Fields.Remove("perms_json"); }
                if (ch.Fields.TryGetValue("role_id", out var roleIn) && roleIn == "role-admin" && (string?)u["role_id"] != "role-admin") continue;
                if (ch.Fields.TryGetValue("username", out var unIn) && unIn.Trim() != "")
                {
                    var dup = Query("SELECT id FROM users WHERE lower(username)=lower($u)", ("$u", unIn.Trim()));
                    if (dup.Count > 0 && (string?)dup[0]["id"] != ch.Fields.GetValueOrDefault("id", "")) continue;
                }
                else if (Query("SELECT id FROM users WHERE id=$id", ("$id", ch.Fields.GetValueOrDefault("id", ""))).Count == 0)
                    continue; // 只带权限的变更：员工必须已在服务器存在（新建员工的变更带完整字段）
            }
            var cols = ch.Fields.Keys.Where(k => k.All(c => char.IsLetterOrDigit(c) || c == '_')).ToList();
            // 凭证/模板同步字段白名单：记账/冲销标记只能由服务器专用接口改，推送不能伪造
            if (ch.Table == "users") cols = cols.Where(k => new[] { "id", "username", "name", "pass_hash", "role_id", "enabled" }.Contains(k)).ToList();
            if (ch.Table == "vouchers") cols = cols.Where(k => new[] { "id", "book_id", "ym", "vno", "vdate", "summary", "status", "maker" }.Contains(k)).ToList();
            if (ch.Table == "voucher_templates") cols = cols.Where(k => new[] { "id", "book_id", "name", "summary", "lines_json", "maker" }.Contains(k)).ToList();
            if (ch.Table == "report_templates") cols = cols.Where(k => new[] { "id", "book_id", "name", "rows_json", "maker" }.Contains(k)).ToList();
            if (ch.Table == "cashflow_adjustments") cols = cols.Where(k => new[] { "id", "book_id", "period_key", "line_key", "amount", "maker" }.Contains(k)).ToList();
            if (ch.Table == "tax_adjustments") cols = cols.Where(k => new[] { "id", "book_id", "period_key", "line_key", "amount", "maker" }.Contains(k)).ToList();
            if (ch.Table == "stock_docs") cols = cols.Where(k => new[] { "id", "book_id", "doc_no", "doc_type", "doc_date", "partner_name", "status", "summary", "maker" }.Contains(k)).ToList();
            if (ch.Table == "stock_doc_lines") cols = cols.Where(k => new[] { "id", "book_id", "doc_id", "product_name", "unit", "qty", "price", "amount" }.Contains(k)).ToList();
            if (ch.Table == "stocktakes") cols = cols.Where(k => new[] { "id", "book_id", "doc_no", "doc_date", "status", "summary", "maker" }.Contains(k)).ToList();
            if (ch.Table == "stocktake_lines") cols = cols.Where(k => new[] { "id", "book_id", "stocktake_id", "product_name", "unit", "actual_qty" }.Contains(k)).ToList();
            if (ch.Table == "stock_settings") cols = cols.Where(k => new[] { "id", "book_id", "cost_method" }.Contains(k)).ToList();
            if (ch.Table == "payroll_settings") cols = cols.Where(k => new[] { "id", "book_id", "threshold", "pension_emp", "pension_co", "medical_emp", "medical_co", "unemployment_emp", "unemployment_co", "fund_emp", "fund_co" }.Contains(k)).ToList();
            if (ch.Table == "payroll_employees") cols = cols.Where(k => new[] { "id", "book_id", "user_name", "bank_name", "bank_card", "special_deduction", "social_base", "fund_base", "tax_start_month" }.Contains(k)).ToList();
            if (ch.Table == "budgets") cols = cols.Where(k => new[] { "id", "book_id", "year", "month", "subject_code", "subject_name", "dept", "amount", "summary", "maker" }.Contains(k)).ToList();
            if (ch.Table == "contracts") cols = cols.Where(k => new[] { "id", "book_id", "contract_no", "title", "partner_name", "kind", "amount", "sign_date", "end_date", "status", "summary", "maker" }.Contains(k)).ToList();
            if (ch.Table == "contract_plans") cols = cols.Where(k => new[] { "id", "book_id", "contract_id", "plan_date", "amount", "paid_amount", "paid_date", "method", "summary", "maker" }.Contains(k)).ToList();
            // 报销同步白名单：状态/凭证关联/审批实例只能由服务器接口改，推送不能伪造已通过/已生成凭证
            if (ch.Table == "expense_claims") cols = cols.Where(k => new[] { "id", "book_id", "claim_no", "claimant", "claim_date", "reason", "dept", "pay_method", "pay_subject_code", "pay_subject_name", "total_amount", "status", "attachment_note", "maker" }.Contains(k)).ToList();
            if (ch.Table == "expense_lines") cols = cols.Where(k => new[] { "id", "book_id", "claim_id", "subject_code", "subject_name", "amount", "summary" }.Contains(k)).ToList();
            if (ch.Table == "approval_flows") cols = cols.Where(k => new[] { "id", "book_id", "biz_type", "name", "steps_json", "enabled", "maker" }.Contains(k)).ToList();
            if (cols.Count == 0 || !ch.Fields.ContainsKey("id")) continue;
            long newVer = NextSeq(); // 全局序号，保证其他客户端按水位拉取不漏新记录
            var allCols = cols.Concat(new[] { "version", "updated_at", "updated_by", "deleted" }).Distinct().ToList();
            var sql = $"INSERT INTO {ch.Table}({string.Join(",", allCols)}) VALUES({string.Join(",", allCols.Select(c => "$" + c))}) " +
                      $"ON CONFLICT(id) DO UPDATE SET {string.Join(",", allCols.Where(c => c != "id").Select(c => $"{c}=$" + c))}";
            var ps = allCols.Select(c => ("$" + c, (object?)(c == "version" ? newVer : c == "updated_at" ? Now() : c == "updated_by" ? u["username"] : c == "deleted" ? (ch.Deleted ? 1L : 0L) : ch.Fields.GetValueOrDefault(c)))).ToArray();
            Exec(sql, ps);
            if (ch.Table == "users" && userPermsJson != null && !ch.Deleted)
            {
                try
                {
                    using var pjDoc = JsonDocument.Parse(userPermsJson);
                    Exec("DELETE FROM user_perms WHERE user_id=$u", ("$u", ch.Fields["id"]));
                    foreach (var pe in pjDoc.RootElement.EnumerateArray())
                    {
                        string pm = pe.TryGetProperty("Module", out var pmEl) ? pmEl.GetString() ?? "" : "";
                        string pa = pe.TryGetProperty("Action", out var paEl) ? paEl.GetString() ?? "" : "";
                        if (pm != "" && pa != "") Exec("INSERT OR IGNORE INTO user_perms(user_id,module,action) VALUES($u,$m,$a)", ("$u", ch.Fields["id"]), ("$m", pm), ("$a", pa));
                    }
                    Log((string)u["username"]!, "同步员工权限", ch.Fields.GetValueOrDefault("username", ch.Fields["id"]));
                }
                catch { }
            }
            if (ch.Table == "vouchers" && ch.Lines != null)
            {
                Exec("DELETE FROM voucher_lines WHERE voucher_id=$v", ("$v", ch.Fields["id"]));
                foreach (var ln in ch.Lines)
                    Exec("INSERT INTO voucher_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,aux_category,aux_item_id,aux_item_name,quantity) VALUES($id,$v,$c,$n,$d,$cr,$s,$ac,$ai,$an,$q)",
                        ("$id", ln.GetValueOrDefault("id", Guid.NewGuid().ToString("N"))), ("$v", ch.Fields["id"]),
                        ("$c", ln.GetValueOrDefault("subject_code", "")), ("$n", ln.GetValueOrDefault("subject_name", "")),
                        ("$d", double.TryParse(ln.GetValueOrDefault("debit", "0"), out var dv) ? dv : 0),
                        ("$cr", double.TryParse(ln.GetValueOrDefault("credit", "0"), out var cv) ? cv : 0),
                        ("$s", ln.GetValueOrDefault("summary", "")), ("$ac", ln.GetValueOrDefault("aux_category", "")),
                        ("$ai", ln.GetValueOrDefault("aux_item_id", "")), ("$an", ln.GetValueOrDefault("aux_item_name", "")),
                        ("$q", double.TryParse(ln.GetValueOrDefault("quantity", "0"), out var qv) ? qv : 0));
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
        var av = Query("SELECT book_id, ym, status, COALESCE(approval_status,'') AS approval_status FROM vouchers WHERE id=$id AND deleted=0", ("$id", body.GetValueOrDefault("id", "")));
        if (av.Count == 0) return Results.Json(new { ok = false, err = "凭证不存在" });
        if ((string?)av[0]["status"] == "audited") return Results.Json(new { ok = false, err = "凭证已审核" });
        if ((string?)av[0]["approval_status"] == "pending") return Results.Json(new { ok = false, err = "凭证正在审批流中，不能直接审核（请在「审批中心」逐级审批，通过后自动审核）" });
        if (PeriodLocked((string)av[0]["book_id"]!, (string)av[0]["ym"]!)) return Results.Json(new { ok = false, err = "该期间已结账锁定，不能审核" });
        var bal = Query("SELECT COALESCE(SUM(debit),0) AS dr, COALESCE(SUM(credit),0) AS cr FROM voucher_lines WHERE voucher_id=$id", ("$id", body.GetValueOrDefault("id", "")));
        if (Math.Abs(Convert.ToDouble(bal[0]["dr"]) - Convert.ToDouble(bal[0]["cr"])) >= 0.005) return Results.Json(new { ok = false, err = "借贷不平衡，不能审核" });
        Exec("UPDATE vouchers SET status='audited', checker=$c, approval_status='', version=$ver, updated_at=$t, updated_by=$u WHERE id=$id AND status='draft'",
            ("$c", u["username"]), ("$ver", NextSeq()), ("$t", Now()), ("$u", u["username"]), ("$id", body.GetValueOrDefault("id", "")));
        Log((string)u["username"]!, "审核凭证", body.GetValueOrDefault("id", ""));
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});

// ---------- 补功能第1批：常用凭证模板 / 凭证复制 / 红字冲销 / 批量审核 / 批量记账 ----------
string JStr(JsonElement b, string k) => b.ValueKind == JsonValueKind.Object && b.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
double JNum(JsonElement b, string k) => b.ValueKind == JsonValueKind.Object && b.TryGetProperty(k, out var v) ? (v.ValueKind == JsonValueKind.Number ? v.GetDouble() : double.TryParse(v.ValueKind == JsonValueKind.String ? v.GetString() : "", out var d) ? d : 0) : 0;
List<string> JIds(JsonElement b)
{
    var ids = new List<string>();
    if (b.ValueKind == JsonValueKind.Object && b.TryGetProperty("ids", out var arr) && arr.ValueKind == JsonValueKind.Array)
        foreach (var x in arr.EnumerateArray()) if (x.ValueKind == JsonValueKind.String && (x.GetString() ?? "") != "") ids.Add(x.GetString()!);
    var single = JStr(b, "id"); if (ids.Count == 0 && single != "") ids.Add(single);
    return ids.Distinct().ToList();
}
string NextVnoSrv(string book, string ym)
{
    int mx = 0;
    foreach (var r in Query("SELECT vno FROM vouchers WHERE book_id=$b AND ym=$y", ("$b", book), ("$y", ym)))
    {
        var s = (string?)r["vno"] ?? "";
        var dash = s.LastIndexOf('-');
        if (dash >= 0 && int.TryParse(s[(dash + 1)..], out var n) && n > mx) mx = n;
    }
    return "记-" + (mx + 1);
}
List<(string code, string name, double dr, double cr, string summary, string ac, string ai, string an, double qty)> LinesOfVoucher(string vid) =>
    Query("SELECT * FROM voucher_lines WHERE voucher_id=$v ORDER BY rowid", ("$v", vid))
        .Select(l => ((string?)l["subject_code"] ?? "", (string?)l["subject_name"] ?? "", Convert.ToDouble(l["debit"] ?? 0), Convert.ToDouble(l["credit"] ?? 0),
            (string?)l["summary"] ?? "", (string?)l["aux_category"] ?? "", (string?)l["aux_item_id"] ?? "", (string?)l["aux_item_name"] ?? "",
            l.TryGetValue("quantity", out var qv) ? Convert.ToDouble(qv ?? 0) : 0)).ToList();
(string id, string vno) CreateVoucherSrv(Dictionary<string, object?> u, string book, string vdate, string summary, string status,
    List<(string code, string name, double dr, double cr, string summary, string ac, string ai, string an, double qty)> lines, string reversalOf = "")
{
    string ym = vdate.Length >= 7 ? vdate[..7] : DateTime.Now.ToString("yyyy-MM");
    var id = Guid.NewGuid().ToString("N"); string vno = NextVnoSrv(book, ym);
    Exec("INSERT INTO vouchers(id,book_id,ym,vno,vdate,summary,status,maker,checker,posted,posted_by,posted_at,reversed,reversal_of,reversed_by_voucher,version,updated_at,updated_by,deleted) VALUES($id,$b,$y,$vno,$d,$s,$st,$m,$ck,0,'','',0,$ro,'',$ver,$t,$m,0)",
        ("$id", id), ("$b", book), ("$y", ym), ("$vno", vno), ("$d", vdate), ("$s", summary), ("$st", status),
        ("$m", u["username"]), ("$ck", status == "audited" ? u["username"] : ""), ("$ro", reversalOf), ("$ver", NextSeq()), ("$t", Now()));
    foreach (var l in lines)
        Exec("INSERT INTO voucher_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,aux_category,aux_item_id,aux_item_name,quantity) VALUES($id,$v,$c,$n,$dr,$cr,$s,$ac,$ai,$an,$q)",
            ("$id", Guid.NewGuid().ToString("N")), ("$v", id), ("$c", l.code), ("$n", l.name), ("$dr", l.dr), ("$cr", l.cr),
            ("$s", l.summary == "" ? summary : l.summary), ("$ac", l.ac), ("$ai", l.ai), ("$an", l.an), ("$q", l.qty));
    return (id, vno);
}
string LinesBalanceErr(List<(string code, string name, double dr, double cr, string summary, string ac, string ai, string an, double qty)> lines, bool allowZero)
{
    if (lines.Count < 2) return "分录至少2行";
    if (lines.Any(l => l.code == "")) return "分录科目编码不能为空";
    double td = lines.Sum(l => l.dr), tc = lines.Sum(l => l.cr);
    if (Math.Abs(td - tc) >= 0.005) return $"借贷不平衡：借方 {td:0.00} 贷方 {tc:0.00}";
    if (!allowZero && td <= 0) return "金额须大于0";
    return "";
}
List<(string code, string name, double dr, double cr, string summary, string ac, string ai, string an, double qty)> ParseLinesJson(JsonElement arr) =>
    arr.ValueKind == JsonValueKind.Array
        ? arr.EnumerateArray().Select(l => (JStr(l, "subject_code"), JStr(l, "subject_name"), JNum(l, "debit"), JNum(l, "credit"),
            JStr(l, "summary"), JStr(l, "aux_category"), JStr(l, "aux_item_id"), JStr(l, "aux_item_name"), JNum(l, "quantity"))).ToList()
        : new();
string ValidDateOrToday(string s) => DateTime.TryParse(s, out var d) ? d.ToString("yyyy-MM-dd") : DateTime.Now.ToString("yyyy-MM-dd");

// 存为常用模板：可从已有凭证存（voucher_id），也可直接传分录（当前录入框）；同账套同名覆盖更新
app.MapPost("/api/voucher-templates/save", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "vouchers", "add") && !Can(u, "vouchers", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    string book = JStr(b, "book_id"), name = JStr(b, "name").Trim(), summary = JStr(b, "summary").Trim(), srcId = JStr(b, "voucher_id");
    if (book == "" || name == "") return Results.Json(new { ok = false, err = "缺少账套或模板名称" });
    await writeLock.WaitAsync();
    try
    {
        List<(string code, string name, double dr, double cr, string summary, string ac, string ai, string an, double qty)> lines;
        if (srcId != "")
        {
            var src = Query("SELECT book_id, summary FROM vouchers WHERE id=$id AND deleted=0", ("$id", srcId));
            if (src.Count == 0 || (string?)src[0]["book_id"] != book) return Results.Json(new { ok = false, err = "源凭证不存在或不属于当前账套" });
            if (summary == "") summary = (string?)src[0]["summary"] ?? "";
            lines = LinesOfVoucher(srcId);
        }
        else lines = b.TryGetProperty("lines", out var la) ? ParseLinesJson(la) : new();
        var err = LinesBalanceErr(lines, allowZero: true);
        if (err != "") return Results.Json(new { ok = false, err });
        string linesJson = JsonSerializer.Serialize(lines.Select(l => new Dictionary<string, object?>
        {
            ["subject_code"] = l.code, ["subject_name"] = l.name, ["debit"] = l.dr, ["credit"] = l.cr,
            ["summary"] = l.summary, ["aux_category"] = l.ac, ["aux_item_id"] = l.ai, ["aux_item_name"] = l.an, ["quantity"] = l.qty
        }));
        var exist = Query("SELECT id FROM voucher_templates WHERE book_id=$b AND name=$n AND deleted=0", ("$b", book), ("$n", name));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        Exec("INSERT INTO voucher_templates(id,book_id,name,summary,lines_json,maker,version,updated_at,updated_by,deleted) VALUES($id,$b,$n,$s,$lj,$m,$ver,$t,$m,0) ON CONFLICT(id) DO UPDATE SET name=$n,summary=$s,lines_json=$lj,maker=$m,version=$ver,updated_at=$t,updated_by=$m,deleted=0",
            ("$id", id), ("$b", book), ("$n", name), ("$s", summary), ("$lj", linesJson), ("$m", u["username"]), ("$ver", NextSeq()), ("$t", Now()));
        Log((string)u["username"]!, "保存常用凭证模板", name);
        return Results.Json(new { ok = true, id, name, updated = exist.Count > 0 });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/voucher-templates/list", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "vouchers", "view")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    var rows = Query("SELECT id, book_id, name, summary, lines_json, maker FROM voucher_templates WHERE book_id=$b AND deleted=0 ORDER BY name", ("$b", JStr(b, "book_id")));
    return Results.Json(new { ok = true, templates = rows });
});
app.MapPost("/api/voucher-templates/delete", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    await writeLock.WaitAsync();
    try
    {
        var row = Query("SELECT name, maker FROM voucher_templates WHERE id=$id AND deleted=0", ("$id", JStr(b, "id")));
        if (row.Count == 0) return Results.Json(new { ok = false, err = "模板不存在" });
        bool may = Can(u, "vouchers", "delete") || (Can(u, "vouchers", "edit") && (string?)row[0]["maker"] == (string?)u["username"]);
        if (!may) return Results.Json(new { ok = false, err = "无删除模板权限（需凭证删除权限，或删除自己建的模板）" });
        Exec("UPDATE voucher_templates SET deleted=1, version=$ver, updated_at=$t, updated_by=$u WHERE id=$id",
            ("$ver", NextSeq()), ("$t", Now()), ("$u", u["username"]), ("$id", JStr(b, "id")));
        Log((string)u["username"]!, "删除常用凭证模板", (string?)row[0]["name"] ?? "");
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});
// 调入模板生成新凭证（草稿）：日期可改；金额可改（按比例缩放各行并校正平衡，金额不填/填0用模板原金额）
app.MapPost("/api/voucher-templates/apply", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "vouchers", "add") && !Can(u, "vouchers", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    await writeLock.WaitAsync();
    try
    {
        var row = Query("SELECT * FROM voucher_templates WHERE id=$id AND deleted=0", ("$id", JStr(b, "id")));
        if (row.Count == 0) return Results.Json(new { ok = false, err = "模板不存在" });
        string book = (string)row[0]["book_id"]!;
        string vdate = ValidDateOrToday(JStr(b, "vdate"));
        if (PeriodLocked(book, vdate[..7])) return Results.Json(new { ok = false, err = vdate[..7] + " 已结账锁定，不能生成凭证" });
        using var doc = JsonDocument.Parse((string?)row[0]["lines_json"] ?? "[]");
        var lines = ParseLinesJson(doc.RootElement);
        double amount = JNum(b, "amount"), total = lines.Sum(l => l.dr);
        if (amount > 0 && total > 0 && Math.Abs(amount - total) >= 0.005)
        {
            double f = amount / total;
            lines = lines.Select(l => (l.code, l.name, Math.Round(l.dr * f, 2), Math.Round(l.cr * f, 2), l.summary, l.ac, l.ai, l.an, l.qty)).ToList();
            double diff = Math.Round(lines.Sum(l => l.dr) - lines.Sum(l => l.cr), 2);
            if (diff != 0) // 差额校正到金额最大的贷方行，保证借贷平衡
            {
                int idx = lines.Select((l, i) => (l, i)).Where(x => x.l.cr > 0).OrderByDescending(x => x.l.cr).First().i;
                var x = lines[idx]; lines[idx] = (x.code, x.name, x.dr, Math.Round(x.cr + diff, 2), x.summary, x.ac, x.ai, x.an, x.qty);
            }
        }
        else if (amount > 0 && total <= 0)
        {
            // 模板金额为0（只存科目骨架）：借方行与贷方行各平分填入金额
            int nd = lines.Count(l => l.dr > 0 || (l.dr == 0 && l.cr == 0 && lines.IndexOf(l) == 0));
            lines = lines.Select((l, i) => i == 0 ? (l.code, l.name, amount, 0.0, l.summary, l.ac, l.ai, l.an, l.qty)
                : (l.code, l.name, 0.0, Math.Round(amount / Math.Max(1, lines.Count - 1), 2), l.summary, l.ac, l.ai, l.an, l.qty)).ToList();
            double diff = Math.Round(lines.Sum(l => l.dr) - lines.Sum(l => l.cr), 2);
            if (diff != 0 && lines.Count > 1) { var x = lines[^1]; lines[^1] = (x.code, x.name, x.dr, Math.Round(x.cr + diff, 2), x.summary, x.ac, x.ai, x.an, x.qty); }
            _ = nd;
        }
        var err = LinesBalanceErr(lines, allowZero: false);
        if (err != "") return Results.Json(new { ok = false, err = err + "（请填金额）" });
        string summary = JStr(b, "summary").Trim() is { Length: > 0 } s ? s : (string?)row[0]["summary"] ?? "";
        var (id, vno) = CreateVoucherSrv(u, book, vdate, summary, "draft", lines);
        Log((string)u["username"]!, "调入常用凭证模板", $"{row[0]["name"]} -> {vno}");
        return Results.Json(new { ok = true, id, vno, vdate });
    }
    finally { writeLock.Release(); }
});
// 凭证复制：新号/当前日期（可指定）/草稿，冲销与记账标记不带过来
app.MapPost("/api/vouchers/copy", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "vouchers", "add") && !Can(u, "vouchers", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    await writeLock.WaitAsync();
    try
    {
        var src = Query("SELECT * FROM vouchers WHERE id=$id AND deleted=0", ("$id", JStr(b, "id")));
        if (src.Count == 0) return Results.Json(new { ok = false, err = "凭证不存在" });
        string vdate = ValidDateOrToday(JStr(b, "vdate"));
        string book = (string)src[0]["book_id"]!;
        if (PeriodLocked(book, vdate[..7])) return Results.Json(new { ok = false, err = vdate[..7] + " 已结账锁定，不能复制凭证" });
        var lines = LinesOfVoucher(JStr(b, "id"));
        var err = LinesBalanceErr(lines, allowZero: false);
        if (err != "") return Results.Json(new { ok = false, err });
        var (id, vno) = CreateVoucherSrv(u, book, vdate, (string?)src[0]["summary"] ?? "", "draft", lines);
        Log((string)u["username"]!, "复制凭证", $"{src[0]["vno"]} -> {vno}");
        return Results.Json(new { ok = true, id, vno, vdate });
    }
    finally { writeLock.Release(); }
});
// 红字冲销：已审核凭证生成负数冲销凭证（已审核状态生效，摘要注明原凭证号，关联标记，防重复冲销）
app.MapPost("/api/vouchers/reverse", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "vouchers", "audit")) return Results.Json(new { ok = false, err = "无凭证审核权限，不能红字冲销" });
    var b = await req.ReadFromJsonAsync<JsonElement>();
    await writeLock.WaitAsync();
    try
    {
        var src = Query("SELECT * FROM vouchers WHERE id=$id AND deleted=0", ("$id", JStr(b, "id")));
        if (src.Count == 0) return Results.Json(new { ok = false, err = "凭证不存在" });
        var o = src[0];
        if ((string?)o["status"] != "audited") return Results.Json(new { ok = false, err = "只有已审核凭证才能红字冲销（草稿请直接改/删）" });
        if (Convert.ToInt64(o["reversed"] ?? 0L) == 1) return Results.Json(new { ok = false, err = "该凭证已冲销，不能重复冲销" });
        if (((string?)o["reversal_of"] ?? "") != "") return Results.Json(new { ok = false, err = "冲销凭证本身不能再冲销" });
        string vdate = ValidDateOrToday(JStr(b, "vdate"));
        string book = (string)o["book_id"]!;
        if (PeriodLocked(book, vdate[..7])) return Results.Json(new { ok = false, err = vdate[..7] + " 已结账锁定，不能生成冲销凭证" });
        var lines = LinesOfVoucher(JStr(b, "id")).Select(l => (l.code, l.name, -l.dr, -l.cr, l.summary, l.ac, l.ai, l.an, -l.qty)).ToList();
        if (lines.Count < 2) return Results.Json(new { ok = false, err = "原凭证分录不足2行" });
        string summary = $"冲销{o["ym"]} {o["vno"]}：{o["summary"]}";
        var (id, vno) = CreateVoucherSrv(u, book, vdate, summary, "audited", lines, reversalOf: JStr(b, "id"));
        Exec("UPDATE vouchers SET reversed=1, reversed_by_voucher=$rv, version=$ver, updated_at=$t, updated_by=$u WHERE id=$id",
            ("$rv", id), ("$ver", NextSeq()), ("$t", Now()), ("$u", u["username"]), ("$id", JStr(b, "id")));
        Log((string)u["username"]!, "红字冲销", $"{o["vno"]} -> {vno}");
        return Results.Json(new { ok = true, id, vno, vdate, summary });
    }
    finally { writeLock.Release(); }
});
// 批量审核/批量记账/反记账：逐条校验，逐条结果报告（部分成功不回滚已成功项）
async Task<IResult> BatchVoucherOp(HttpRequest req, string op)
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (op == "unpost")
    {
        if ((string?)u["role_id"] != "role-admin") return Results.Json(new { ok = false, err = "反记账仅管理员可操作" });
    }
    else if (!Can(u, "vouchers", "audit"))
        return Results.Json(new { ok = false, err = op == "audit" ? "无凭证审核权限" : "无凭证记账权限（需凭证审核权限）" });
    var b = await req.ReadFromJsonAsync<JsonElement>();
    var ids = JIds(b);
    if (ids.Count == 0) return Results.Json(new { ok = false, err = "请先勾选凭证" });
    await writeLock.WaitAsync();
    try
    {
        var results = new List<object>(); int okCount = 0;
        foreach (var vid in ids)
        {
            var rows = Query("SELECT * FROM vouchers WHERE id=$id AND deleted=0", ("$id", vid));
            string vno = rows.Count > 0 ? (string?)rows[0]["vno"] ?? vid : vid;
            string msg = "";
            if (rows.Count == 0) msg = "凭证不存在";
            else
            {
                var v = rows[0];
                bool posted = Convert.ToInt64(v["posted"] ?? 0L) == 1;
                if (PeriodLocked((string)v["book_id"]!, (string)v["ym"]!)) msg = "期间已结账锁定";
                else if (op == "audit" && (string?)v.GetValueOrDefault("approval_status") == "pending") msg = "审批流中，不能直接审核";
                else if (op == "audit")
                {
                    if ((string?)v["status"] == "audited") msg = "已审核，跳过";
                    else
                    {
                        var lines = LinesOfVoucher(vid);
                        var err = LinesBalanceErr(lines, allowZero: false);
                        if (err != "") msg = err;
                        else
                        {
                            Exec("UPDATE vouchers SET status='audited', checker=$c, approval_status='', version=$ver, updated_at=$t, updated_by=$u WHERE id=$id AND status='draft'",
                                ("$c", u["username"]), ("$ver", NextSeq()), ("$t", Now()), ("$u", u["username"]), ("$id", vid));
                            msg = "审核成功"; okCount++;
                        }
                    }
                }
                else if (op == "post")
                {
                    if ((string?)v["status"] != "audited") msg = "未审核，不能记账";
                    else if (posted) msg = "已记账，跳过";
                    else
                    {
                        Exec("UPDATE vouchers SET posted=1, posted_by=$c, posted_at=$t, version=$ver, updated_at=$t, updated_by=$u WHERE id=$id",
                            ("$c", u["username"]), ("$t", Now()), ("$ver", NextSeq()), ("$u", u["username"]), ("$id", vid));
                        msg = "记账成功（已锁定不可改删）"; okCount++;
                    }
                }
                else // unpost
                {
                    if (!posted) msg = "未记账，跳过";
                    else
                    {
                        Exec("UPDATE vouchers SET posted=0, posted_by='', posted_at='', version=$ver, updated_at=$t, updated_by=$u WHERE id=$id",
                            ("$ver", NextSeq()), ("$t", Now()), ("$u", u["username"]), ("$id", vid));
                        msg = "反记账成功（已解锁）"; okCount++;
                    }
                }
            }
            bool ok = msg.EndsWith("成功") || msg.Contains("成功（");
            results.Add(new { id = vid, vno, ok, msg });
        }
        Log((string)u["username"]!, op == "audit" ? "批量审核凭证" : op == "post" ? "批量记账" : "反记账", $"共{ids.Count}张 成功{okCount}张");
        return Results.Json(new { ok = true, total = ids.Count, success = okCount, results });
    }
    finally { writeLock.Release(); }
}
app.MapPost("/api/vouchers/batch-audit", (HttpRequest req) => BatchVoucherOp(req, "audit"));
app.MapPost("/api/vouchers/batch-post", (HttpRequest req) => BatchVoucherOp(req, "post"));
app.MapPost("/api/vouchers/unpost", (HttpRequest req) => BatchVoucherOp(req, "unpost"));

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
    string from = req.Query["from"].FirstOrDefault() ?? "", to = req.Query["to"].FirstOrDefault() ?? "";
    // 口径与五种账簿/客户端科目余额表一致：全部未删除凭证（含草稿）；from/to 为可选期间范围 yyyy-MM
    var rows = Query("SELECT l.subject_code, l.subject_name, SUM(l.debit) AS debit, SUM(l.credit) AS credit FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.book_id=$b AND v.deleted=0 AND ($f='' OR v.ym>=$f) AND ($t='' OR v.ym<=$t) GROUP BY l.subject_code, l.subject_name ORDER BY l.subject_code", ("$b", book), ("$f", from), ("$t", to));
    return Results.Json(new { ok = true, rows });
});
// ---------- 补功能第2批：五种账簿取数（与客户端本地账簿同一口径）----------
// 口径：当前账套全部未删除凭证（含草稿/已审核/已记账，与客户端科目余额表一致）；
// 期初=科目期初（按方向带符号，借正贷负）+起始期间以前分录；总账/明细/多栏按科目编码前缀汇总下级，数量金额账按所选科目精确取数。
string LMoney(double v) => v.ToString("#,##0.00");
string LQty(double v) => v == 0 ? "0" : v.ToString("#,##0.####");
string LPrice(double amt, double qty, double fallback = 0) => qty != 0 ? Math.Abs(amt / qty).ToString("#,##0.00##") : fallback != 0 ? fallback.ToString("#,##0.00##") : "";
string LDir(double bal) => bal > 0.004 ? "借" : bal < -0.004 ? "贷" : "平";
bool ValidYm(string s) => s.Length == 7 && s[4] == '-' && int.TryParse(s[..4], out _) && int.TryParse(s[5..7], out var mm) && mm >= 1 && mm <= 12;
(string title, string[] headers, List<string[]> rows, string err) BuildLedgerSrv(string type, string book, string from, string to, string subject)
{
    string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
    if (!ValidYm(from) || !ValidYm(to)) return ("", noH, noR, "期间格式应为 yyyy-MM");
    if (string.CompareOrdinal(from, to) > 0) return ("", noH, noR, "起始期间不能晚于结束期间");
    var bookRow = Query("SELECT company FROM books WHERE id=$b AND deleted=0", ("$b", book));
    if (bookRow.Count == 0) return ("", noH, noR, "账套不存在");
    string company = (string?)bookRow[0]["company"] ?? "";
    var subjects = Query("SELECT code, name, direction, COALESCE(opening,0) AS opening, COALESCE(qty_enabled,0) AS qty_enabled, COALESCE(unit,'') AS unit, COALESCE(opening_qty,0) AS opening_qty, COALESCE(opening_price,0) AS opening_price FROM subjects WHERE book_id=$b AND deleted=0 ORDER BY code", ("$b", book));
    var lines = Query("SELECT v.id AS vid, v.ym, v.vdate, v.vno, v.summary AS vsum, v.status, v.maker, v.checker, COALESCE(v.posted,0) AS posted, COALESCE(v.reversed,0) AS reversed, COALESCE(v.reversal_of,'') AS reversal_of, l.subject_code AS code, l.subject_name AS name, l.debit, l.credit, COALESCE(l.quantity,0) AS quantity, COALESCE(l.summary,'') AS lsum FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b ORDER BY v.vdate, v.vno, l.rowid", ("$b", book));
    string S(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
    double N(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
    string Status(Dictionary<string, object?> d) => N(d, "reversed") == 1 ? "已冲销" : S(d, "reversal_of") != "" ? "冲销凭证" : N(d, "posted") == 1 ? "已记账" : S(d, "status") == "audited" ? "已审核" : "草稿";
    bool InPeriod(Dictionary<string, object?> d) => string.CompareOrdinal(S(d, "ym"), from) >= 0 && string.CompareOrdinal(S(d, "ym"), to) <= 0;
    double OpeningAmt(string code, bool prefix) =>
        subjects.Where(x => prefix ? S(x, "code").StartsWith(code) : S(x, "code") == code)
            .Sum(x => N(x, "opening") * (S(x, "direction") == "贷" ? -1 : 1))
        + lines.Where(x => (prefix ? S(x, "code").StartsWith(code) : S(x, "code") == code) && string.CompareOrdinal(S(x, "ym"), from) < 0)
            .Sum(x => N(x, "debit") - N(x, "credit"));
    var subjByCode = subjects.GroupBy(x => S(x, "code")).ToDictionary(g => g.Key, g => g.First());
    string SubjLabel(string code) => subjByCode.TryGetValue(code, out var x) ? code + " " + S(x, "name") : code;
    string periodText = from == to ? from : from + " 至 " + to;

    if (type == "general")
    {
        var codes = new SortedSet<string>(subjects.Select(x => S(x, "code")).Where(c => c != ""));
        foreach (var l in lines) { var c = S(l, "code"); if (c == "") continue; codes.Add(c); if (c.Length > 4) codes.Add(c[..4]); }
        var rows = new List<string[]>();
        foreach (var code in codes)
        {
            double opening = OpeningAmt(code, true);
            var pl = lines.Where(x => S(x, "code").StartsWith(code) && InPeriod(x)).ToList();
            double dr = pl.Sum(x => N(x, "debit")), cr = pl.Sum(x => N(x, "credit")), bal = opening + dr - cr;
            string name = subjByCode.TryGetValue(code, out var sx) ? S(sx, "name") : "";
            rows.Add(new[] { code, name, SubjCatSrv(code), LDir(opening), LMoney(Math.Abs(opening)), LMoney(dr), LMoney(cr), LDir(bal), LMoney(Math.Abs(bal)) });
        }
        var top = rows.Where(r => r[0].Length == 4).ToList(); if (top.Count == 0) top = rows;
        double tOpen = top.Sum(r => (r[3] == "贷" ? -1 : 1) * double.Parse(r[4].Replace(",", "")));
        double tDr = lines.Where(InPeriod).Sum(x => N(x, "debit")), tCr = lines.Where(InPeriod).Sum(x => N(x, "credit"));
        double tBal = tOpen + tDr - tCr;
        rows.Add(new[] { "", "合计（一级科目）", "", LDir(tOpen), LMoney(Math.Abs(tOpen)), LMoney(tDr), LMoney(tCr), LDir(tBal), LMoney(Math.Abs(tBal)) });
        return ($"总账（{company} · {periodText}）", new[] { "科目编码", "科目名称", "类别", "期初方向", "期初余额", "本期借方", "本期贷方", "期末方向", "期末余额" }, rows, "");
    }
    if (type == "detail")
    {
        if (subject == "") return ("", noH, noR, "请选择明细账科目");
        double bal = OpeningAmt(subject, true);
        var rows = new List<string[]> { new[] { "", "", "期初余额", SubjLabel(subject), "", "", LDir(bal), LMoney(Math.Abs(bal)), "" } };
        double tDr = 0, tCr = 0;
        foreach (var l in lines.Where(x => S(x, "code").StartsWith(subject) && InPeriod(x)))
        {
            double dr = N(l, "debit"), cr = N(l, "credit"); tDr += dr; tCr += cr; bal += dr - cr;
            rows.Add(new[] { S(l, "vdate"), S(l, "vno"), S(l, "lsum") != "" ? S(l, "lsum") : S(l, "vsum"), S(l, "code") + " " + S(l, "name"), dr == 0 ? "" : LMoney(dr), cr == 0 ? "" : LMoney(cr), LDir(bal), LMoney(Math.Abs(bal)), Status(l) });
        }
        rows.Add(new[] { "", "", "本期合计", "", LMoney(tDr), LMoney(tCr), "", "", "" });
        rows.Add(new[] { "", "", "期末余额", SubjLabel(subject), "", "", LDir(bal), LMoney(Math.Abs(bal)), "" });
        return ($"明细账 {SubjLabel(subject)}（{company} · {periodText}）", new[] { "日期", "凭证字号", "摘要", "科目", "借方", "贷方", "方向", "余额", "状态" }, rows, "");
    }
    if (type == "multi")
    {
        if (subject == "") return ("", noH, noR, "请选择多栏账一级科目");
        var allCodes = new SortedSet<string>(subjects.Select(x => S(x, "code")).Concat(lines.Select(x => S(x, "code"))).Where(c => c != ""));
        var children = allCodes.Where(c => c != subject && c.StartsWith(subject)
            && !allCodes.Any(m => m != subject && m != c && c.StartsWith(m) && m.StartsWith(subject))).ToList();
        bool hasOwn = lines.Any(x => S(x, "code") == subject && InPeriod(x));
        if (children.Count == 0) children = new List<string> { subject };
        else if (hasOwn) children.Insert(0, subject);
        var headers = new List<string> { "日期", "凭证字号", "摘要", "借方合计", "贷方合计", "方向", "余额" };
        foreach (var c in children) { headers.Add(SubjLabel(c) + (c == subject ? " 本级借" : " 借")); headers.Add(SubjLabel(c) + (c == subject ? " 本级贷" : " 贷")); }
        double bal = OpeningAmt(subject, true);
        string[] MakeRow(string date, string vno, string sum, double dr, double cr, Dictionary<string, (double dr, double cr)>? cells, bool showBal)
        {
            var r = new List<string> { date, vno, sum, dr == 0 && cells != null ? "" : LMoney(dr), cr == 0 && cells != null ? "" : LMoney(cr), showBal ? LDir(bal) : "", showBal ? LMoney(Math.Abs(bal)) : "" };
            foreach (var c in children)
            {
                var cell = cells != null && cells.TryGetValue(c, out var v) ? v : (0, 0);
                r.Add(cell.dr == 0 ? "" : LMoney(cell.dr)); r.Add(cell.cr == 0 ? "" : LMoney(cell.cr));
            }
            return r.ToArray();
        }
        var rows = new List<string[]> { MakeRow("", "", "期初余额", 0, 0, new Dictionary<string, (double dr, double cr)>(), true) };
        double tDr = 0, tCr = 0; var totals = new Dictionary<string, (double dr, double cr)>();
        foreach (var g in lines.Where(x => S(x, "code").StartsWith(subject) && InPeriod(x)).GroupBy(x => S(x, "vid")))
        {
            var gl = g.ToList(); double dr = gl.Sum(x => N(x, "debit")), cr = gl.Sum(x => N(x, "credit"));
            tDr += dr; tCr += cr; bal += dr - cr;
            var cells = new Dictionary<string, (double dr, double cr)>();
            foreach (var l in gl)
            {
                string child = children.Where(c => S(l, "code").StartsWith(c)).OrderByDescending(c => c.Length).FirstOrDefault() ?? subject;
                var cur = cells.TryGetValue(child, out var v) ? v : (0, 0);
                cells[child] = (cur.dr + N(l, "debit"), cur.cr + N(l, "credit"));
                var tot = totals.TryGetValue(child, out var tv) ? tv : (0, 0);
                totals[child] = (tot.dr + N(l, "debit"), tot.cr + N(l, "credit"));
            }
            rows.Add(MakeRow(S(gl[0], "vdate"), S(gl[0], "vno"), S(gl[0], "vsum"), dr, cr, cells, true));
        }
        rows.Add(MakeRow("", "", "本期合计", tDr, tCr, totals, false));
        rows.Add(MakeRow("", "", "期末余额", 0, 0, new Dictionary<string, (double dr, double cr)>(), true));
        return ($"多栏账 {SubjLabel(subject)}（{company} · {periodText}）", headers.ToArray(), rows, "");
    }
    if (type == "qty")
    {
        if (subject == "") return ("", noH, noR, "请选择数量金额账科目");
        if (!subjByCode.TryGetValue(subject, out var sx)) return ("", noH, noR, "科目不存在");
        if (N(sx, "qty_enabled") != 1) return ("", noH, noR, "该科目未启用数量核算，请先在「科目」页勾选数量核算并填计量单位/期初数量");
        string unit = S(sx, "unit");
        double QtyDelta(Dictionary<string, object?> l) => ((N(l, "debit") != 0 ? 1 : 0) - (N(l, "credit") != 0 ? 1 : 0)) * N(l, "quantity");
        double balQty = N(sx, "opening_qty") * (S(sx, "direction") == "贷" ? -1 : 1)
            + lines.Where(x => S(x, "code") == subject && string.CompareOrdinal(S(x, "ym"), from) < 0).Sum(QtyDelta);
        double balAmt = OpeningAmt(subject, false);
        var rows = new List<string[]> { new[] { "", "", "期初结存", unit, "", "", "", "", "", "", LQty(balQty), LPrice(balAmt, balQty, N(sx, "opening_price")), LMoney(balAmt), "" } };
        double inQty = 0, inAmt = 0, outQty = 0, outAmt = 0;
        foreach (var l in lines.Where(x => S(x, "code") == subject && InPeriod(x)))
        {
            double dr = N(l, "debit"), cr = N(l, "credit"), q = N(l, "quantity");
            if (dr != 0) { inQty += q; inAmt += dr; }
            if (cr != 0) { outQty += q; outAmt += cr; }
            balQty += QtyDelta(l); balAmt += dr - cr;
            rows.Add(new[] { S(l, "vdate"), S(l, "vno"), S(l, "lsum") != "" ? S(l, "lsum") : S(l, "vsum"), unit,
                dr == 0 ? "" : LQty(q), dr == 0 ? "" : LPrice(dr, q), dr == 0 ? "" : LMoney(dr),
                cr == 0 ? "" : LQty(q), cr == 0 ? "" : LPrice(cr, q), cr == 0 ? "" : LMoney(cr),
                LQty(balQty), LPrice(balAmt, balQty), LMoney(balAmt), Status(l) });
        }
        rows.Add(new[] { "", "", "本期合计", unit, LQty(inQty), "", LMoney(inAmt), LQty(outQty), "", LMoney(outAmt), "", "", "", "" });
        rows.Add(new[] { "", "", "期末结存", unit, "", "", "", "", "", "", LQty(balQty), LPrice(balAmt, balQty), LMoney(balAmt), "" });
        return ($"数量金额账 {SubjLabel(subject)}（{company} · {periodText}）",
            new[] { "日期", "凭证字号", "摘要", "单位", "收数量", "收单价", "收金额", "发数量", "发单价", "发金额", "结存数量", "结存单价", "结存金额", "状态" }, rows, "");
    }
    if (type == "chrono")
    {
        var vouchers = Query("SELECT id, vdate, vno, summary, status, maker, checker, COALESCE(posted,0) AS posted, COALESCE(reversed,0) AS reversed, COALESCE(reversal_of,'') AS reversal_of FROM vouchers WHERE deleted=0 AND book_id=$b AND ym>=$f AND ym<=$t ORDER BY vdate, vno", ("$b", book), ("$f", from), ("$t", to));
        var rows = new List<string[]>(); double tDr = 0, tCr = 0;
        foreach (var v in vouchers)
        {
            var vl = lines.Where(x => S(x, "vid") == S(v, "id")).ToList();
            if (vl.Count == 0) { rows.Add(new[] { S(v, "vdate"), S(v, "vno"), S(v, "summary"), "", "", "", Status(v), S(v, "maker"), S(v, "checker"), N(v, "posted") == 1 ? "已记账" : "" }); continue; }
            foreach (var l in vl)
            {
                tDr += N(l, "debit"); tCr += N(l, "credit");
                rows.Add(new[] { S(v, "vdate"), S(v, "vno"), S(l, "lsum") != "" ? S(l, "lsum") : S(v, "summary"), S(l, "code") + " " + S(l, "name"),
                    N(l, "debit") == 0 ? "" : LMoney(N(l, "debit")), N(l, "credit") == 0 ? "" : LMoney(N(l, "credit")),
                    Status(v), S(v, "maker"), S(v, "checker"), N(v, "posted") == 1 ? "已记账" : "" });
            }
        }
        rows.Add(new[] { "", "", "本期合计（" + vouchers.Count + " 张凭证）", "", LMoney(tDr), LMoney(tCr), "", "", "", "" });
        return ($"序时账（{company} · {periodText}）", new[] { "日期", "凭证字号", "摘要", "科目", "借方", "贷方", "状态", "制单", "审核", "记账" }, rows, "");
    }
    return ("", noH, noR, "账簿类型应为 general/detail/multi/qty/chrono");
}
string SubjCatSrv(string code) => code.Length == 0 ? "" : code[0] switch { '1' => "资产", '2' => "负债", '3' => "权益", '4' => "成本", '5' => "损益", _ => "" };
app.MapGet("/api/ledger", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "ledger", "view")) return Results.Json(Deny());
    string Q(string k) => req.Query[k].FirstOrDefault() ?? "";
    string type = Q("type") == "" ? "general" : Q("type");
    string from = Q("from") == "" ? DateTime.Now.ToString("yyyy-MM") : Q("from");
    string to = Q("to") == "" ? from : Q("to");
    var (title, headers, rows, err) = BuildLedgerSrv(type, Q("book"), from, to, Q("subject").Trim());
    if (err != "") return Results.Json(new { ok = false, err });
    var bookRow = Query("SELECT company FROM books WHERE id=$b", ("$b", Q("book")));
    return Results.Json(new { ok = true, type, book = Q("book"), company = bookRow.Count > 0 ? bookRow[0]["company"] : "", from, to, subject = Q("subject").Trim(), title, headers, rows });
});
// ---------- 补功能第3批：报表扩展（现金流量表会小企03 / 科目汇总表 / 自定义报表公式取数）----------
// 口径与客户端本地报表一致：全部未删除凭证（含草稿/已审核/已记账）；期初=科目期初（按方向带符号，借正贷负）+起始期以前分录。
// 现金流量表直接法：期间内含现金类分录（1001/1002 含下级）的凭证，按对方科目分录逐行归类
// （对方行流量 = -(借-贷)，流入为正、流出为负；现金内部划转的对方行不计），手工调整存 cashflow_adjustments 表同步。
var CfDetailLines = new (string key, string cat, string name, bool inflow)[]
{
    ("1", "经营活动", "销售产成品、商品、提供劳务收到的现金", true),
    ("2", "经营活动", "收到其他与经营活动有关的现金", true),
    ("4", "经营活动", "购买原材料、商品、接受劳务支付的现金", false),
    ("5", "经营活动", "支付的职工薪酬", false),
    ("6", "经营活动", "支付的税费", false),
    ("7", "经营活动", "支付其他与经营活动有关的现金", false),
    ("10", "投资活动", "收回短期投资、长期债券投资和长期股权投资收到的现金", true),
    ("11", "投资活动", "取得投资收益收到的现金", true),
    ("12", "投资活动", "处置固定资产、无形资产和其他非流动资产收回的现金净额", true),
    ("14", "投资活动", "短期投资、长期债券投资和长期股权投资支付的现金", false),
    ("15", "投资活动", "购建固定资产、无形资产和其他非流动资产支付的现金", false),
    ("18", "筹资活动", "取得借款收到的现金", true),
    ("19", "筹资活动", "吸收投资者投资收到的现金", true),
    ("21", "筹资活动", "偿还借款本金支付的现金", false),
    ("22", "筹资活动", "偿还借款利息支付的现金", false),
    ("23", "筹资活动", "分配利润支付的现金", false),
};
string CfClassifySrv(string code, double flow, string name = "")
{
    bool P(params string[] ps) => ps.Any(p => code.StartsWith(p));
    if (P("5001", "5051", "6001", "6051", "1122", "2203")) return "1"; // 销售收入/应收账款/预收账款
    if (P("2211")) return "5"; // 应付职工薪酬
    // 销项税是销售收款的一部分（含税现金）、进项税是采购付款的一部分，不能归"支付的税费"（否则销售行少计、税费行出现负数）；已交/转出/其他应交税费才归税费行
    if (P("2221")) return name.Contains("销项") ? "1" : name.Contains("进项") && !name.Contains("转出") ? "4" : "6";
    if (P("5801", "6801")) return "6"; // 所得税费用
    if (P("1401", "1402", "1403", "1405", "1411", "4001", "4101", "2202", "1123", "5401", "5402")) return "4"; // 存货/生产成本/应付账款/预付账款
    if (P("1101", "1501", "1502", "1503", "1511")) return flow >= 0 ? "10" : "14"; // 短期/长期投资
    if (P("5111", "6111")) return "11"; // 投资收益
    if (P("1602", "1603", "1606")) return "12"; // 累计折旧/固定资产清理（处置对方行）
    if (P("1601", "1604", "1701", "1702", "1801")) return flow >= 0 ? "12" : "15"; // 固定资产/在建工程/无形资产
    if (P("2001", "2501")) return flow >= 0 ? "18" : "21"; // 短期/长期借款
    if (P("3001")) return flow >= 0 ? "19" : "23"; // 实收资本
    if (P("3104", "2231")) return "23"; // 利润分配/应付股利
    if (P("5603", "6603")) return "22"; // 财务费用（借款利息等）
    return flow >= 0 ? "2" : "7"; // 其余经营性往来/费用/营业外收支按方向归其他经营
}
bool IsCashCodeSrv(string code) => code.StartsWith("1001") || code.StartsWith("1002");
(string title, string[] headers, List<string[]> rows, string err, double beginCash, double endCash, double bookEndCash, double diff) BuildCashflowSrv(string book, string from, string to)
{
    string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
    if (!ValidYm(from) || !ValidYm(to)) return ("", noH, noR, "期间格式应为 yyyy-MM", 0, 0, 0, 0);
    if (string.CompareOrdinal(from, to) > 0) return ("", noH, noR, "起始期间不能晚于结束期间", 0, 0, 0, 0);
    var bookRow = Query("SELECT company FROM books WHERE id=$b AND deleted=0", ("$b", book));
    if (bookRow.Count == 0) return ("", noH, noR, "账套不存在", 0, 0, 0, 0);
    string company = (string?)bookRow[0]["company"] ?? "";
    var subjects = Query("SELECT code, direction, COALESCE(opening,0) AS opening FROM subjects WHERE book_id=$b AND deleted=0", ("$b", book));
    var lines = Query("SELECT v.id AS vid, v.ym, l.subject_code AS code, l.subject_name AS name, l.debit, l.credit FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b", ("$b", book));
    string S(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
    double N(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
    double cashOpening = subjects.Where(x => IsCashCodeSrv(S(x, "code"))).Sum(x => N(x, "opening") * (S(x, "direction") == "贷" ? -1 : 1));
    double beginCash = cashOpening + lines.Where(x => IsCashCodeSrv(S(x, "code")) && string.CompareOrdinal(S(x, "ym"), from) < 0).Sum(x => N(x, "debit") - N(x, "credit"));
    double bookEndCash = cashOpening + lines.Where(x => IsCashCodeSrv(S(x, "code")) && string.CompareOrdinal(S(x, "ym"), to) <= 0).Sum(x => N(x, "debit") - N(x, "credit"));
    var auto = CfDetailLines.ToDictionary(d => d.key, _ => 0.0);
    foreach (var g in lines.Where(x => string.CompareOrdinal(S(x, "ym"), from) >= 0 && string.CompareOrdinal(S(x, "ym"), to) <= 0).GroupBy(x => S(x, "vid")))
    {
        var gl = g.ToList();
        if (!gl.Any(x => IsCashCodeSrv(S(x, "code")))) continue;
        foreach (var l in gl.Where(x => !IsCashCodeSrv(S(x, "code"))))
        {
            double flow = -(N(l, "debit") - N(l, "credit"));
            if (flow == 0) continue;
            string key = CfClassifySrv(S(l, "code"), flow, S(l, "name"));
            var def = CfDetailLines.First(d => d.key == key);
            auto[key] += def.inflow ? flow : -flow;
        }
    }
    var adj = new Dictionary<string, double>();
    foreach (var r in Query("SELECT line_key, amount FROM cashflow_adjustments WHERE book_id=$b AND period_key=$p AND deleted=0", ("$b", book), ("$p", from + "_" + to)))
        if (auto.ContainsKey(S(r, "line_key"))) adj[S(r, "line_key")] = N(r, "amount");
    double Amt(string key) => auto[key] + adj.GetValueOrDefault(key);
    double Sum(params string[] keys) => keys.Sum(Amt);
    double opIn = Sum("1", "2"), opOut = Sum("4", "5", "6", "7"), opNet = opIn - opOut;
    double invIn = Sum("10", "11", "12"), invOut = Sum("14", "15"), invNet = invIn - invOut;
    double finIn = Sum("18", "19"), finOut = Sum("21", "22", "23"), finNet = finIn - finOut;
    double netChange = opNet + invNet + finNet;
    double endCash = beginCash + netChange;
    double diff = endCash - bookEndCash;
    var rows = new List<string[]>();
    void Detail(string key)
    {
        var d = CfDetailLines.First(x => x.key == key);
        double a = adj.GetValueOrDefault(key);
        string src = a == 0 ? "自动归类" : Math.Abs(auto[key]) < 0.005 ? $"手工调整 {LMoney(a)}" : $"自动 {LMoney(auto[key])} + 手工调整 {LMoney(a)}";
        rows.Add(new[] { d.cat, d.name, key, LMoney(Amt(key)), src });
    }
    void Total(string cat, string name, string key, double amt, string src = "") => rows.Add(new[] { cat, name, key, LMoney(amt), src });
    Detail("1"); Detail("2"); Total("经营活动", "经营活动现金流入小计", "3", opIn);
    Detail("4"); Detail("5"); Detail("6"); Detail("7"); Total("经营活动", "经营活动现金流出小计", "8", opOut);
    Total("经营活动", "经营活动产生的现金流量净额", "9", opNet);
    Detail("10"); Detail("11"); Detail("12"); Total("投资活动", "投资活动现金流入小计", "13", invIn);
    Detail("14"); Detail("15"); Total("投资活动", "投资活动现金流出小计", "16", invOut);
    Total("投资活动", "投资活动产生的现金流量净额", "17", invNet);
    Detail("18"); Detail("19"); Total("筹资活动", "筹资活动现金流入小计", "20", finIn);
    Detail("21"); Detail("22"); Detail("23"); Total("筹资活动", "筹资活动现金流出小计", "24", finOut);
    Total("筹资活动", "筹资活动产生的现金流量净额", "25", finNet);
    Total("现金勾稽", "现金净增加额", "26", netChange);
    Total("现金勾稽", "加：期初现金余额", "27", beginCash, "1001库存现金+1002银行存款 期初余额");
    Total("现金勾稽", "期末现金余额", "28", endCash, "期初 + 现金净增加额");
    rows.Add(new[] { "现金勾稽", "校验：期末现金与1001+1002科目余额核对", "—", LMoney(diff),
        Math.Abs(diff) < 0.01 ? $"✓ 勾稽相符（科目期末余额 {LMoney(bookEndCash)}）" : $"⚠ 差异 {LMoney(diff)}（科目期末余额 {LMoney(bookEndCash)}；请查手工调整或借贷不平的草稿凭证）" });
    string periodText = from == to ? from : from + " 至 " + to;
    return ($"现金流量表（会小企03表）（{company} · {periodText}）", new[] { "类别", "项目", "行次", "金额", "来源/说明" }, rows, "", beginCash, endCash, bookEndCash, diff);
}
(string title, string[] headers, List<string[]> rows, string err) BuildSubjectSummarySrv(string book, string from, string to)
{
    string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
    if (!ValidYm(from) || !ValidYm(to)) return ("", noH, noR, "期间格式应为 yyyy-MM");
    if (string.CompareOrdinal(from, to) > 0) return ("", noH, noR, "起始期间不能晚于结束期间");
    var bookRow = Query("SELECT company FROM books WHERE id=$b AND deleted=0", ("$b", book));
    if (bookRow.Count == 0) return ("", noH, noR, "账套不存在");
    string company = (string?)bookRow[0]["company"] ?? "";
    var subjName = Query("SELECT code, name FROM subjects WHERE book_id=$b AND deleted=0", ("$b", book))
        .GroupBy(x => (string?)x["code"] ?? "").ToDictionary(g => g.Key, g => (string?)g.First()["name"] ?? "");
    var lines = Query("SELECT v.id AS vid, l.subject_code AS code, l.subject_name AS name, l.debit, l.credit FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND v.ym>=$f AND v.ym<=$t", ("$b", book), ("$f", from), ("$t", to));
    string S(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
    double N(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
    var rows = new List<string[]>();
    double tDr = 0, tCr = 0;
    foreach (var g in lines.GroupBy(x => S(x, "code")).OrderBy(g => g.Key))
    {
        double dr = g.Sum(x => N(x, "debit")), cr = g.Sum(x => N(x, "credit"));
        tDr += dr; tCr += cr;
        string name = subjName.TryGetValue(g.Key, out var sn) && sn != "" ? sn : S(g.First(), "name");
        rows.Add(new[] { g.Key, name, SubjCatSrv(g.Key), LMoney(dr), LMoney(cr), LMoney(dr - cr), dr - cr > 0.004 ? "借" : dr - cr < -0.004 ? "贷" : "平" });
    }
    int vcount = lines.Select(x => S(x, "vid")).Distinct().Count();
    rows.Add(new[] { "", $"合计（{vcount} 张凭证）", "", LMoney(tDr), LMoney(tCr), LMoney(tDr - tCr), "" });
    rows.Add(new[] { "", Math.Abs(tDr - tCr) < 0.01 ? "校验：借方合计 = 贷方合计 ✓ 平衡" : "校验：借贷不平衡 ⚠ 请查借贷不平的草稿凭证", "", LMoney(tDr - tCr), "", "", "" });
    string periodText = from == to ? from : from + " 至 " + to;
    return ($"科目汇总表（{company} · {periodText}）", new[] { "科目编码", "科目名称", "类别", "借方发生额", "贷方发生额", "净发生额（借-贷）", "方向" }, rows, "");
}
// 自定义报表公式：期初余额(科目)/期末余额/借方发生/贷方发生/净发生（英文别名 QC/QM/JF/DF/FS），
// 科目可写区间 期末余额(1001:1002)；单科目按编码前缀汇总下级；行(n) 引用前面行结果；支持 + - * / 括号一元负号。
// 余额带符号：借方为正、贷方为负。公式为空的行视为标题行（金额留空）。
(List<string[]> rows, List<string> errors) CalcCustomReportSrv(string book, string from, string to, List<(string name, string formula)> defs)
{
    var rows = new List<string[]>(); var errors = new List<string>();
    var subjects = Query("SELECT code, direction, COALESCE(opening,0) AS opening FROM subjects WHERE book_id=$b AND deleted=0", ("$b", book));
    var lines = Query("SELECT v.ym, l.subject_code AS code, l.debit, l.credit FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b", ("$b", book));
    string S(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
    double N(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
    bool Match(string code, string a, string b) => b == "" ? code.StartsWith(a)
        : string.CompareOrdinal(code, a) >= 0 && (string.CompareOrdinal(code, b) <= 0 || code.StartsWith(b));
    double FuncVal(string fn, string arg, int rowNo)
    {
        var parts = arg.Replace('：', ':').Replace('~', ':').Split(':');
        string a = parts[0].Trim(), b = parts.Length > 1 ? parts[1].Trim() : "";
        if (a == "" || (parts.Length > 1 && b == "") || parts.Length > 2) throw new Exception($"科目参数「{arg}」写法应为 科目编码 或 起始:结束");
        if (b != "" && string.CompareOrdinal(a, b) > 0) throw new Exception($"科目区间「{arg}」起始不能大于结束");
        var ms = subjects.Where(x => Match(S(x, "code"), a, b)).ToList();
        var ml = lines.Where(x => Match(S(x, "code"), a, b)).ToList();
        if (ms.Count == 0 && ml.Count == 0) throw new Exception($"科目「{arg}」不存在（科目表与凭证中均无此编码）");
        double opening = ms.Sum(x => N(x, "opening") * (S(x, "direction") == "贷" ? -1 : 1));
        bool InP(Dictionary<string, object?> x) => string.CompareOrdinal(S(x, "ym"), from) >= 0 && string.CompareOrdinal(S(x, "ym"), to) <= 0;
        return fn switch
        {
            "QC" => opening + ml.Where(x => string.CompareOrdinal(S(x, "ym"), from) < 0).Sum(x => N(x, "debit") - N(x, "credit")),
            "QM" => opening + ml.Where(x => string.CompareOrdinal(S(x, "ym"), to) <= 0).Sum(x => N(x, "debit") - N(x, "credit")),
            "JF" => ml.Where(InP).Sum(x => N(x, "debit")),
            "DF" => ml.Where(InP).Sum(x => N(x, "credit")),
            _ => ml.Where(InP).Sum(x => N(x, "debit") - N(x, "credit")), // FS
        };
    }
    var fnAlias = new Dictionary<string, string>
    {
        ["期初余额"] = "QC", ["QC"] = "QC", ["期末余额"] = "QM", ["QM"] = "QM",
        ["借方发生"] = "JF", ["借方发生额"] = "JF", ["JF"] = "JF",
        ["贷方发生"] = "DF", ["贷方发生额"] = "DF", ["DF"] = "DF",
        ["净发生"] = "FS", ["净发生额"] = "FS", ["FS"] = "FS",
    };
    var values = new List<double?>();
    for (int i = 0; i < defs.Count; i++)
    {
        int rowNo = i + 1;
        string name = defs[i].name, formula = (defs[i].formula ?? "").Trim();
        if (formula == "") { values.Add(null); rows.Add(new[] { rowNo.ToString(), name, "", "" }); continue; }
        string f = formula.Replace("（", "(").Replace("）", ")").Replace("，", ",");
        int pos = 0;
        void Skip() { while (pos < f.Length && char.IsWhiteSpace(f[pos])) pos++; }
        double ParseExpr()
        {
            double v = ParseTerm();
            while (true) { Skip(); if (pos < f.Length && (f[pos] == '+' || f[pos] == '-')) { char op = f[pos++]; double r = ParseTerm(); v = op == '+' ? v + r : v - r; } else return v; }
        }
        double ParseTerm()
        {
            double v = ParseFactor();
            while (true)
            {
                Skip();
                if (pos < f.Length && (f[pos] == '*' || f[pos] == '/'))
                {
                    char op = f[pos++]; double r = ParseFactor();
                    if (op == '/' && r == 0) throw new Exception("除数为 0");
                    v = op == '*' ? v * r : v / r;
                }
                else return v;
            }
        }
        double ParseFactor()
        {
            Skip();
            if (pos >= f.Length) throw new Exception("公式不完整（末尾缺数字或函数）");
            char c = f[pos];
            if (c == '+' || c == '-') { pos++; double v = ParseFactor(); return c == '-' ? -v : v; }
            if (c == '(') { pos++; double v = ParseExpr(); Skip(); if (pos >= f.Length || f[pos] != ')') throw new Exception("括号不配对（缺右括号）"); pos++; return v; }
            if (char.IsDigit(c) || c == '.')
            {
                int st = pos; bool dot = false;
                while (pos < f.Length && (char.IsDigit(f[pos]) || (f[pos] == '.' && !dot))) { if (f[pos] == '.') dot = true; pos++; }
                if (!double.TryParse(f[st..pos], out var num)) throw new Exception($"数字「{f[st..pos]}」无法识别");
                return num;
            }
            if (char.IsLetter(c) || c == '_')
            {
                int st = pos;
                while (pos < f.Length && (char.IsLetterOrDigit(f[pos]) || f[pos] == '_')) pos++;
                string ident = f[st..pos];
                Skip();
                if (pos >= f.Length || f[pos] != '(') throw new Exception($"「{ident}」后应跟 (科目编码)，如 期末余额(1002)");
                pos++;
                int argSt = pos;
                while (pos < f.Length && f[pos] != ')') pos++;
                if (pos >= f.Length) throw new Exception($"函数「{ident}」缺右括号");
                string arg = f[argSt..pos].Trim(); pos++;
                if (ident == "行" || ident.Equals("R", StringComparison.OrdinalIgnoreCase) || ident.Equals("L", StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(arg, out var rn) || rn < 1) throw new Exception($"行引用「{ident}({arg})」应为正整数行号");
                    if (rn >= rowNo) throw new Exception($"行({rn}) 只能引用本行之前的行（当前第 {rowNo} 行）");
                    if (values[rn - 1] == null) throw new Exception($"行({rn}) 是标题行/错误行，无金额可引用");
                    return values[rn - 1]!.Value;
                }
                string fnKey = fnAlias.TryGetValue(ident, out var fk) ? fk
                    : fnAlias.TryGetValue(ident.ToUpperInvariant(), out var fk2) ? fk2 : "";
                if (fnKey == "") throw new Exception($"未知函数「{ident}」（可用：期初余额/期末余额/借方发生/贷方发生/净发生/行，英文 QC/QM/JF/DF/FS/R）");
                return FuncVal(fnKey, arg, rowNo);
            }
            throw new Exception($"第 {pos + 1} 个字符「{c}」无法识别");
        }
        try
        {
            double v = ParseExpr(); Skip();
            if (pos < f.Length) throw new Exception($"第 {pos + 1} 个字符起「{f[pos..]}」多余，请检查运算符/括号");
            values.Add(v);
            rows.Add(new[] { rowNo.ToString(), name, formula, LMoney(v) });
        }
        catch (Exception ex)
        {
            values.Add(null);
            errors.Add($"第 {rowNo} 行「{name}」公式错误：{ex.Message}");
            rows.Add(new[] { rowNo.ToString(), name, formula, "错误" });
        }
    }
    return (rows, errors);
}
app.MapGet("/api/reports/cashflow", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "reports", "view")) return Results.Json(Deny());
    string Q(string k) => req.Query[k].FirstOrDefault() ?? "";
    string from = Q("from") == "" ? DateTime.Now.ToString("yyyy-MM") : Q("from");
    string to = Q("to") == "" ? from : Q("to");
    var r = BuildCashflowSrv(Q("book"), from, to);
    if (r.err != "") return Results.Json(new { ok = false, err = r.err });
    return Results.Json(new { ok = true, book = Q("book"), from, to, title = r.title, headers = r.headers, rows = r.rows, begin_cash = r.beginCash, end_cash = r.endCash, book_end_cash = r.bookEndCash, diff = r.diff });
});
app.MapGet("/api/reports/subject-summary", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "reports", "view")) return Results.Json(Deny());
    string Q(string k) => req.Query[k].FirstOrDefault() ?? "";
    string from = Q("from") == "" ? DateTime.Now.ToString("yyyy-MM") : Q("from");
    string to = Q("to") == "" ? from : Q("to");
    var r = BuildSubjectSummarySrv(Q("book"), from, to);
    if (r.err != "") return Results.Json(new { ok = false, err = r.err });
    return Results.Json(new { ok = true, book = Q("book"), from, to, title = r.title, headers = r.headers, rows = r.rows });
});
app.MapPost("/api/reports/cashflow/adjust", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "reports", "add") && !Can(u, "reports", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    string book = JStr(b, "book_id"), from = JStr(b, "from"), to = JStr(b, "to"), lineKey = JStr(b, "line_key");
    bool clear = b.ValueKind == JsonValueKind.Object && b.TryGetProperty("clear", out var cl) && cl.ValueKind == JsonValueKind.True;
    if (!ValidYm(from) || !ValidYm(to) || string.CompareOrdinal(from, to) > 0) return Results.Json(new { ok = false, err = "期间格式应为 yyyy-MM 且起始不晚于结束" });
    if (!CfDetailLines.Any(d => d.key == lineKey)) return Results.Json(new { ok = false, err = "只能调整明细行（行次 1/2/4/5/6/7/10/11/12/14/15/18/19/21/22/23），小计/净额/期初期末自动计算" });
    if (Query("SELECT id FROM books WHERE id=$b AND deleted=0", ("$b", book)).Count == 0) return Results.Json(new { ok = false, err = "账套不存在" });
    await writeLock.WaitAsync();
    try
    {
        string periodKey = from + "_" + to;
        var exist = Query("SELECT id FROM cashflow_adjustments WHERE book_id=$b AND period_key=$p AND line_key=$k AND deleted=0", ("$b", book), ("$p", periodKey), ("$k", lineKey));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        double amount = clear ? 0 : JNum(b, "amount");
        Exec("INSERT INTO cashflow_adjustments(id,book_id,period_key,line_key,amount,maker,version,updated_at,updated_by,deleted) VALUES($id,$b,$p,$k,$a,$m,$ver,$t,$m,$del) ON CONFLICT(id) DO UPDATE SET amount=$a,maker=$m,version=$ver,updated_at=$t,updated_by=$m,deleted=$del",
            ("$id", id), ("$b", book), ("$p", periodKey), ("$k", lineKey), ("$a", amount), ("$m", u["username"]), ("$ver", NextSeq()), ("$t", Now()), ("$del", clear ? 1L : 0L));
        Log((string)u["username"]!, clear ? "清除现金流量手工调整" : "现金流量手工调整", $"{from}~{to} 行次{lineKey} {amount}");
        return Results.Json(new { ok = true, id });
    }
    finally { writeLock.Release(); }
});
List<(string name, string formula)> ParseReportRowsJson(JsonElement b)
{
    var defs = new List<(string, string)>();
    if (b.ValueKind == JsonValueKind.Object && b.TryGetProperty("rows", out var arr) && arr.ValueKind == JsonValueKind.Array)
        foreach (var it in arr.EnumerateArray())
            defs.Add((JStr(it, "name"), JStr(it, "formula")));
    return defs;
}
app.MapPost("/api/report-templates/save", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "reports", "add") && !Can(u, "reports", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    string book = JStr(b, "book_id"), name = JStr(b, "name").Trim();
    var defs = ParseReportRowsJson(b);
    if (name == "") return Results.Json(new { ok = false, err = "报表名称不能为空" });
    if (defs.Count == 0) return Results.Json(new { ok = false, err = "报表至少要有一行（行名+公式）" });
    if (defs.Count > 200) return Results.Json(new { ok = false, err = "报表行数不能超过 200 行" });
    if (defs.Any(d => d.name.Trim() == "" && d.formula.Trim() == "")) return Results.Json(new { ok = false, err = "有空白行（行名与公式都空），请删除或填写" });
    if (Query("SELECT id FROM books WHERE id=$b AND deleted=0", ("$b", book)).Count == 0) return Results.Json(new { ok = false, err = "账套不存在" });
    await writeLock.WaitAsync();
    try
    {
        var exist = Query("SELECT id FROM report_templates WHERE book_id=$b AND name=$n AND deleted=0", ("$b", book), ("$n", name));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        string rowsJson = System.Text.Json.JsonSerializer.Serialize(defs.Select(d => new { name = d.name, formula = d.formula }));
        Exec("INSERT INTO report_templates(id,book_id,name,rows_json,maker,version,updated_at,updated_by,deleted) VALUES($id,$b,$n,$rj,$m,$ver,$t,$m,0) ON CONFLICT(id) DO UPDATE SET name=$n,rows_json=$rj,maker=$m,version=$ver,updated_at=$t,updated_by=$m,deleted=0",
            ("$id", id), ("$b", book), ("$n", name), ("$rj", rowsJson), ("$m", u["username"]), ("$ver", NextSeq()), ("$t", Now()));
        Log((string)u["username"]!, "保存自定义报表模板", name);
        return Results.Json(new { ok = true, id, overwritten = exist.Count > 0 });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/report-templates/list", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "reports", "view")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    var rows = Query("SELECT id, book_id, name, rows_json, maker FROM report_templates WHERE book_id=$b AND deleted=0 ORDER BY name", ("$b", JStr(b, "book_id")));
    return Results.Json(new { ok = true, rows });
});
app.MapPost("/api/report-templates/delete", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    var row = Query("SELECT name, maker FROM report_templates WHERE id=$id AND deleted=0", ("$id", JStr(b, "id")));
    if (row.Count == 0) return Results.Json(new { ok = false, err = "报表模板不存在" });
    bool mayDelete = Can(u, "reports", "delete") || (Can(u, "reports", "edit") && (string?)row[0]["maker"] == (string?)u["username"]);
    if (!mayDelete) return Results.Json(new { ok = false, err = "无报表删除权限（只能删自己建的模板）" });
    await writeLock.WaitAsync();
    try
    {
        Exec("UPDATE report_templates SET deleted=1, version=$ver, updated_at=$t, updated_by=$u WHERE id=$id",
            ("$ver", NextSeq()), ("$t", Now()), ("$u", u["username"]), ("$id", JStr(b, "id")));
        Log((string)u["username"]!, "删除自定义报表模板", (string?)row[0]["name"] ?? "");
        return Results.Json(new { ok = true });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/reports/custom/calc", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "reports", "view")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    string book = JStr(b, "book_id"), from = JStr(b, "from"), to = JStr(b, "to");
    if (from == "") from = DateTime.Now.ToString("yyyy-MM");
    if (to == "") to = from;
    if (!ValidYm(from) || !ValidYm(to) || string.CompareOrdinal(from, to) > 0) return Results.Json(new { ok = false, err = "期间格式应为 yyyy-MM 且起始不晚于结束" });
    if (Query("SELECT id FROM books WHERE id=$b AND deleted=0", ("$b", book)).Count == 0) return Results.Json(new { ok = false, err = "账套不存在" });
    var defs = ParseReportRowsJson(b);
    if (defs.Count == 0) return Results.Json(new { ok = false, err = "报表至少要有一行（行名+公式）" });
    var (rows, errors) = CalcCustomReportSrv(book, from, to, defs);
    return Results.Json(new { ok = true, book, from, to, headers = new[] { "行号", "行名", "公式", "金额" }, rows, errors });
});
// ---------- 补功能第4批：税务（增值税申报表/发票认证勾选台账）+ 往来管理（账龄/核销细化）----------
// 口径与客户端本地计算一致：全部未删除凭证（含草稿）；发票台账金额按不含税金额登记；
// 销项/销售额取申报期销项发票，申报进项只计已勾选/已抵扣且勾选所属期在申报期内的进项发票税额
// （勾选所属期为空时按开票日期所属期）；2221 应交税费凭证作核对与期初留抵/进项转出/已缴取数
// （子科目按名称含「销项/进项/进项转出/已交·已缴」识别，无子科目时核对行如实显示、相关行可手工调整）。
// 手工调整存 tax_adjustments 表（账套+期间+行次）同步：明细行调整为增减额，s_rate 为征收率绝对值(%)。
// 诚实标注：本系统无法直连税务局接口（需税局账号/UK 税盘），勾选为本地台账，
// 税局平台勾选结果以 CSV 导入对账（/api/tax/invoice-check/import），不假装已对接税局。
var VatAdjustKeys = new[] { "g1", "g2", "g3", "g4", "g5", "g6", "g10", "s1", "s4", "s6", "s_rate" };
string NormCheckStatusSrv(string s) => s.Trim() switch
{
    "已勾选" or "已认证" or "勾选" or "认证" or "已确认" => "已勾选",
    "已抵扣" or "抵扣" or "已申报抵扣" => "已抵扣",
    "未勾选" or "未认证" or "未抵扣" or "" => "未勾选",
    _ => ""
};
(string title, string[] headers, List<string[]> rows, string err, string taxpayerType, double rate, double payable, double creditCarry) BuildVatSrv(string book, string from, string to, string typeIn)
{
    string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
    if (!ValidYm(from) || !ValidYm(to)) return ("", noH, noR, "期间格式应为 yyyy-MM", "", 0, 0, 0);
    if (string.CompareOrdinal(from, to) > 0) return ("", noH, noR, "起始期间不能晚于结束期间", "", 0, 0, 0);
    var bookRow = Query("SELECT company, tax_no, COALESCE(taxpayer_type,'小规模纳税人') AS taxpayer_type FROM books WHERE id=$b AND deleted=0", ("$b", book));
    if (bookRow.Count == 0) return ("", noH, noR, "账套不存在", "", 0, 0, 0);
    string company = (string?)bookRow[0]["company"] ?? "", taxNo = (string?)bookRow[0]["tax_no"] ?? "";
    string taxpayerType = typeIn == "一般纳税人" || typeIn == "general" ? "一般纳税人"
        : typeIn == "小规模纳税人" || typeIn == "small" ? "小规模纳税人"
        : (string?)bookRow[0]["taxpayer_type"] == "一般纳税人" ? "一般纳税人" : "小规模纳税人";
    bool general = taxpayerType == "一般纳税人";
    string S(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
    double N(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
    bool InP(string ym) => ym.Length >= 7 && string.CompareOrdinal(ym[..7], from) >= 0 && string.CompareOrdinal(ym[..7], to) <= 0;
    var invoices = Query("SELECT kind, inv_no, inv_date, partner_name, amount, tax, COALESCE(check_status,'未勾选') AS check_status, COALESCE(check_period,'') AS check_period FROM invoices WHERE book_id=$b AND deleted=0", ("$b", book));
    var outInv = invoices.Where(x => S(x, "kind") == "out" && InP(S(x, "inv_date"))).ToList();
    double salesAuto = Math.Round(outInv.Sum(x => N(x, "amount")), 2);
    double outputAuto = Math.Round(outInv.Sum(x => N(x, "tax")), 2);
    string EffCheckYm(Dictionary<string, object?> x) => ValidYm(S(x, "check_period")) ? S(x, "check_period") : S(x, "inv_date").Length >= 7 ? S(x, "inv_date")[..7] : "";
    var inChecked = invoices.Where(x => S(x, "kind") == "in" && (S(x, "check_status") == "已勾选" || S(x, "check_status") == "已抵扣") && InP(EffCheckYm(x))).ToList();
    double inputAuto = Math.Round(inChecked.Sum(x => N(x, "tax")), 2);
    double inputCheckedOnly = Math.Round(inChecked.Where(x => S(x, "check_status") == "已勾选").Sum(x => N(x, "tax")), 2);
    double inputDeducted = Math.Round(inChecked.Where(x => S(x, "check_status") == "已抵扣").Sum(x => N(x, "tax")), 2);
    var inUnchecked = invoices.Where(x => S(x, "kind") == "in" && S(x, "check_status") == "未勾选" && InP(S(x, "inv_date"))).ToList();
    double uncheckedTax = Math.Round(inUnchecked.Sum(x => N(x, "tax")), 2);
    // 2221 应交税费：期初余额（科目期初按方向带符号+起始期以前分录，借正贷负）与本期发生、子科目名称识别
    var subjects2221 = Query("SELECT code, name, direction, COALESCE(opening,0) AS opening FROM subjects WHERE book_id=$b AND deleted=0 AND code LIKE '2221%'", ("$b", book));
    var name2221 = subjects2221.GroupBy(x => S(x, "code")).ToDictionary(g => g.Key, g => S(g.First(), "name"));
    var lines2221 = Query("SELECT v.ym, l.subject_code AS code, l.subject_name AS name, l.debit, l.credit FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND l.subject_code LIKE '2221%'", ("$b", book));
    string LineName(Dictionary<string, object?> l) => S(l, "name") != "" ? S(l, "name") : name2221.GetValueOrDefault(S(l, "code"), "");
    double open2221 = subjects2221.Sum(x => N(x, "opening") * (S(x, "direction") == "贷" ? -1 : 1))
        + lines2221.Where(x => string.CompareOrdinal(S(x, "ym"), from) < 0).Sum(x => N(x, "debit") - N(x, "credit"));
    var period2221 = lines2221.Where(x => InP(S(x, "ym"))).ToList();
    double dr2221 = Math.Round(period2221.Sum(x => N(x, "debit")), 2), cr2221 = Math.Round(period2221.Sum(x => N(x, "credit")), 2);
    double end2221 = open2221 + dr2221 - cr2221;
    double SubNet(Func<string, bool> pred, bool creditPositive) => Math.Round(period2221.Where(x => pred(LineName(x)))
        .Sum(x => creditPositive ? N(x, "credit") - N(x, "debit") : N(x, "debit") - N(x, "credit")), 2);
    double vOutput = SubNet(n => n.Contains("销项"), true);
    double vTransfer = SubNet(n => n.Contains("进项") && n.Contains("转出"), true);
    double vInput = SubNet(n => n.Contains("进项") && !n.Contains("转出"), false);
    double vPaid = SubNet(n => n.Contains("已交") || n.Contains("已缴"), false);
    bool hasSub = period2221.Any(x => LineName(x).Contains("销项") || LineName(x).Contains("进项") || LineName(x).Contains("已交") || LineName(x).Contains("已缴"));
    var adj = new Dictionary<string, double>();
    foreach (var r in Query("SELECT line_key, amount FROM tax_adjustments WHERE book_id=$b AND period_key=$p AND deleted=0", ("$b", book), ("$p", from + "_" + to)))
        if (VatAdjustKeys.Contains(S(r, "line_key"))) adj[S(r, "line_key")] = N(r, "amount");
    double Adj(string k) => adj.GetValueOrDefault(k);
    string Src(double auto, string key, string autoSrc)
    {
        double a = Adj(key);
        return a == 0 ? autoSrc : Math.Abs(auto) < 0.005 ? $"手工调整 {LMoney(a)}" : $"自动 {LMoney(auto)} + 手工调整 {LMoney(a)}（{autoSrc}）";
    }
    string periodText = from == to ? from : from + " 至 " + to;
    string head = $"{company}" + (taxNo != "" ? $"（税号 {taxNo}）" : "") + $" · {periodText}";
    var rows = new List<string[]>();
    void Row(string no, string name, double amt, string src) => rows.Add(new[] { no, name, LMoney(Math.Round(amt, 2)), src });
    double payable, creditCarry = 0, rate = 0;
    if (general)
    {
        double sales = salesAuto + Adj("g1"), output = outputAuto + Adj("g2"), input = inputAuto + Adj("g3");
        double openCreditAuto = Math.Round(Math.Max(0, open2221), 2);
        double openCredit = openCreditAuto + Adj("g4");
        double transfer = vTransfer + Adj("g5"), exemptRefund = Adj("g6"), paid = vPaid + Adj("g10");
        double net = Math.Round(output - input - openCredit + transfer + exemptRefund, 2);
        payable = Math.Max(0, net); creditCarry = Math.Max(0, -net);
        Row("1", "按适用税率计税销售额", sales, Src(salesAuto, "g1", $"销项发票 {outInv.Count} 张不含税金额合计"));
        Row("2", "销项税额", output, Src(outputAuto, "g2", "销项发票税额合计"));
        Row("3", "进项税额", input, Src(inputAuto, "g3", $"已勾选/已抵扣进项发票 {inChecked.Count} 张（已勾选 {LMoney(inputCheckedOnly)} + 已抵扣 {LMoney(inputDeducted)}），未勾选不计"));
        Row("4", "上期留抵税额", openCredit, Src(openCreditAuto, "g4", "2221应交税费期初借方余额（无借方余额为0）"));
        Row("5", "进项税额转出", transfer, Src(vTransfer, "g5", hasSub ? "凭证2221进项税额转出子科目贷方净额" : "凭证无进项转出子科目分录，可手工调整"));
        Row("6", "免抵退应退税额", exemptRefund, Adj("g6") == 0 ? "无自动取数，需要时手工调整填入" : $"手工调整 {LMoney(Adj("g6"))}");
        Row("7", "应纳税额（2-3-4+5+6，为负转留抵）", net, "自动计算");
        Row("8", "期末留抵税额", creditCarry, net < 0 ? "应纳税额为负，结转下期抵扣" : "本期无留抵");
        Row("9", "本期应纳税额", payable, "自动计算（应纳税额与0取大）");
        Row("10", "本期已缴税额", paid, Src(vPaid, "g10", hasSub ? "凭证2221已交/已缴税金子科目借方净额" : "凭证无已交税金子科目分录，可手工调整"));
        Row("11", "本期应补（退）税额（9-10）", payable - paid, "自动计算，负数表示应退/多缴");
    }
    else
    {
        rate = adj.TryGetValue("s_rate", out var rv) ? rv : 3;
        double sales = salesAuto + Adj("s1");
        double calcTax = Math.Round(sales * rate / 100, 2);
        double relief = Adj("s4"), paid = vPaid + Adj("s6");
        payable = Math.Max(0, Math.Round(calcTax - relief, 2));
        Row("1", "销售额（不含税）", sales, Src(salesAuto, "s1", $"销项发票 {outInv.Count} 张不含税金额合计（台账金额按不含税登记，含税登记请手工调整）"));
        rows.Add(new[] { "2", "征收率", rate.ToString("0.##") + "%", adj.ContainsKey("s_rate") ? "已保存的征收率（税务页可改，按现行政策填写）" : "默认3%，优惠征收率请在税务页改后保存" });
        Row("3", "应纳税额（1×2）", calcTax, "自动计算");
        Row("4", "减免税额", relief, Adj("s4") == 0 ? "无自动取数，符合减免政策时手工调整填入" : $"手工调整 {LMoney(Adj("s4"))}");
        Row("5", "本期应纳税额（3-4，不小于0）", payable, relief > calcTax ? "减免超过应纳税额，本期应纳为0" : "自动计算");
        Row("6", "本期已缴税额", paid, Src(vPaid, "s6", hasSub ? "凭证2221已交/已缴税金子科目借方净额" : "凭证无已交税金子科目分录，可手工调整"));
        Row("7", "本期应补（退）税额（5-6）", payable - paid, "自动计算，负数表示应退/多缴");
    }
    // 核对区（不参与申报计算，只提示差异）
    Row("核对", "销项发票价税合计（金额+税额）", salesAuto + outputAuto, $"申报期销项发票 {outInv.Count} 张");
    Row("核对", "进项发票未勾选税额（未计入进项）", uncheckedTax, $"申报期开票未勾选进项 {inUnchecked.Count} 张，勾选后计入所属期进项");
    Row("核对", "凭证2221本期借方发生额", dr2221, "全部未删除凭证2221含下级");
    Row("核对", "凭证2221本期贷方发生额", cr2221, "全部未删除凭证2221含下级");
    Row("核对", "凭证2221期末余额（贷方为正）", -end2221, end2221 < -0.004 ? "贷方余额=应交未交" : end2221 > 0.004 ? "借方余额=留抵/预缴" : "余额为0");
    if (hasSub)
    {
        Row("核对", "凭证2221销项税额子科目贷方净额", vOutput, Math.Abs(vOutput - outputAuto) < 0.01 ? "与销项发票税额相符 ✓" : $"与销项发票税额差 {LMoney(vOutput - outputAuto)}，请核对发票台账与凭证");
        Row("核对", "凭证2221进项税额子科目借方净额", vInput, Math.Abs(vInput - inputAuto) < 0.01 ? "与已勾选进项税额相符 ✓" : $"与已勾选进项税额差 {LMoney(vInput - inputAuto)}，请核对勾选与凭证");
    }
    else
        rows.Add(new[] { "核对", "凭证2221子科目识别", "—", "2221无销项/进项/已交子科目分录，申报表以发票台账+勾选台账为准，2221仅作总额核对" });
    string title = general ? $"增值税纳税申报表（一般纳税人适用）主表（{head}）" : $"增值税纳税申报表（小规模纳税人适用）（{head}）";
    return (title, new[] { "行次", "项目", "金额", "来源/说明" }, rows, "", taxpayerType, rate, payable, creditCarry);
}
app.MapGet("/api/tax/vat", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "tax", "view") && !Can(u, "reports", "view")) return Results.Json(Deny());
    string Q(string k) => req.Query[k].FirstOrDefault() ?? "";
    string from = Q("from") == "" ? DateTime.Now.ToString("yyyy-MM") : Q("from");
    string to = Q("to") == "" ? from : Q("to");
    var r = BuildVatSrv(Q("book"), from, to, Q("type"));
    if (r.err != "") return Results.Json(new { ok = false, err = r.err });
    return Results.Json(new { ok = true, book = Q("book"), from, to, taxpayer_type = r.taxpayerType, rate = r.rate, payable = r.payable, credit_carry = r.creditCarry, title = r.title, headers = r.headers, rows = r.rows });
});
app.MapPost("/api/tax/adjust", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "tax", "add") && !Can(u, "tax", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    string book = JStr(b, "book_id"), from = JStr(b, "from"), to = JStr(b, "to"), lineKey = JStr(b, "line_key");
    bool clear = b.ValueKind == JsonValueKind.Object && b.TryGetProperty("clear", out var cl) && cl.ValueKind == JsonValueKind.True;
    if (!ValidYm(from) || !ValidYm(to) || string.CompareOrdinal(from, to) > 0) return Results.Json(new { ok = false, err = "期间格式应为 yyyy-MM 且起始不晚于结束" });
    if (!VatAdjustKeys.Contains(lineKey)) return Results.Json(new { ok = false, err = "只能调整申报表明细行（一般 g1/g2/g3/g4/g5/g6/g10，小规模 s1/s4/s6，征收率 s_rate），合计行自动计算" });
    double amount = clear ? 0 : JNum(b, "amount");
    if (lineKey == "s_rate" && !clear && (amount < 0 || amount > 100)) return Results.Json(new { ok = false, err = "征收率应在 0%~100% 之间" });
    if (Query("SELECT id FROM books WHERE id=$b AND deleted=0", ("$b", book)).Count == 0) return Results.Json(new { ok = false, err = "账套不存在" });
    await writeLock.WaitAsync();
    try
    {
        string periodKey = from + "_" + to;
        var exist = Query("SELECT id FROM tax_adjustments WHERE book_id=$b AND period_key=$p AND line_key=$k AND deleted=0", ("$b", book), ("$p", periodKey), ("$k", lineKey));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        Exec("INSERT INTO tax_adjustments(id,book_id,period_key,line_key,amount,maker,version,updated_at,updated_by,deleted) VALUES($id,$b,$p,$k,$a,$m,$ver,$t,$m,$del) ON CONFLICT(id) DO UPDATE SET amount=$a,maker=$m,version=$ver,updated_at=$t,updated_by=$m,deleted=$del",
            ("$id", id), ("$b", book), ("$p", periodKey), ("$k", lineKey), ("$a", amount), ("$m", u["username"]), ("$ver", NextSeq()), ("$t", Now()), ("$del", clear ? 1L : 0L));
        Log((string)u["username"]!, clear ? "清除增值税申报手工调整" : "增值税申报手工调整", $"{from}~{to} {lineKey} {amount}");
        return Results.Json(new { ok = true, id });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/books/taxpayer", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "books", "edit") && !Can(u, "books", "add")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    string book = JStr(b, "book_id"), type = JStr(b, "taxpayer_type");
    if (type != "小规模纳税人" && type != "一般纳税人") return Results.Json(new { ok = false, err = "纳税人类型应为 小规模纳税人 或 一般纳税人" });
    if (Query("SELECT id FROM books WHERE id=$b AND deleted=0", ("$b", book)).Count == 0) return Results.Json(new { ok = false, err = "账套不存在" });
    await writeLock.WaitAsync();
    try
    {
        Exec("UPDATE books SET taxpayer_type=$t, version=$ver, updated_at=$now, updated_by=$u WHERE id=$b",
            ("$t", type), ("$ver", NextSeq()), ("$now", Now()), ("$u", u["username"]), ("$b", book));
        Log((string)u["username"]!, "设置纳税人类型", type);
        return Results.Json(new { ok = true, taxpayer_type = type });
    }
    finally { writeLock.Release(); }
});
// 发票认证勾选（本地台账）：批量设置进项发票勾选状态/所属期
app.MapPost("/api/tax/invoice-check", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "invoices", "edit") && !Can(u, "tax", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    string status = NormCheckStatusSrv(JStr(b, "status")), period = JStr(b, "period").Trim();
    var ids = JIds(b);
    if (status == "") return Results.Json(new { ok = false, err = "勾选状态应为 未勾选/已勾选/已抵扣" });
    if (ids.Count == 0) return Results.Json(new { ok = false, err = "请先选择进项发票" });
    if (status != "未勾选" && !ValidYm(period)) return Results.Json(new { ok = false, err = "已勾选/已抵扣请填勾选所属期（yyyy-MM）" });
    await writeLock.WaitAsync();
    try
    {
        int updated = 0; var skipped = new List<string>();
        foreach (var id in ids)
        {
            var row = Query("SELECT kind, inv_no FROM invoices WHERE id=$id AND deleted=0", ("$id", id));
            if (row.Count == 0) { skipped.Add(id + "（不存在）"); continue; }
            if ((string?)row[0]["kind"] != "in") { skipped.Add((string?)row[0]["inv_no"] + "（销项发票不勾选）"); continue; }
            Exec("UPDATE invoices SET check_status=$s, check_period=$p, checked_by=$by, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$s", status), ("$p", status == "未勾选" ? "" : period), ("$by", status == "未勾选" ? "" : (string)u["username"]!),
                ("$ver", NextSeq()), ("$t", Now()), ("$id", id));
            updated++;
        }
        Log((string)u["username"]!, "发票勾选", $"{status} {period} 更新{updated} 跳过{skipped.Count}");
        return Results.Json(new { ok = true, updated, skipped });
    }
    finally { writeLock.Release(); }
});
// 税局平台勾选结果 CSV 导入对账（客户端解析 CSV 后传 rows）：按发票号码匹配进项发票，
// 税额不一致的行不更新只报告；台账无此号码/状态无法识别逐行报告，不假装直连税局。
app.MapPost("/api/tax/invoice-check/import", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "invoices", "edit") && !Can(u, "tax", "edit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    string book = JStr(b, "book_id"), defPeriod = JStr(b, "period").Trim();
    if (Query("SELECT id FROM books WHERE id=$b AND deleted=0", ("$b", book)).Count == 0) return Results.Json(new { ok = false, err = "账套不存在" });
    if (b.ValueKind != JsonValueKind.Object || !b.TryGetProperty("rows", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
        return Results.Json(new { ok = false, err = "无勾选结果数据" });
    await writeLock.WaitAsync();
    try
    {
        int updated = 0; var unmatched = new List<string>(); var mismatched = new List<string>(); var errors = new List<string>();
        foreach (var r in arr.EnumerateArray())
        {
            string no = JStr(r, "no").Trim(), status = NormCheckStatusSrv(JStr(r, "status"));
            string period = JStr(r, "period").Trim(); if (!ValidYm(period)) period = defPeriod;
            bool hasTax = r.ValueKind == JsonValueKind.Object && r.TryGetProperty("tax", out var txEl) && txEl.ValueKind == JsonValueKind.Number;
            double taxIn = hasTax ? JNum(r, "tax") : 0;
            if (no == "") { errors.Add("有行发票号码为空，已跳过"); continue; }
            if (status == "") { errors.Add($"{no}：勾选状态「{JStr(r, "status")}」无法识别（应为已勾选/已抵扣/未勾选）"); continue; }
            if (status != "未勾选" && !ValidYm(period)) { errors.Add($"{no}：缺勾选所属期（yyyy-MM）"); continue; }
            var row = Query("SELECT id, tax FROM invoices WHERE book_id=$b AND inv_no=$no AND kind='in' AND deleted=0", ("$b", book), ("$no", no));
            if (row.Count == 0) { unmatched.Add(no); continue; }
            double taxBook = Convert.ToDouble(row[0]["tax"] ?? 0);
            if (hasTax && Math.Abs(taxIn - taxBook) >= 0.01) { mismatched.Add($"{no}：文件税额 {taxIn:0.00} ≠ 台账税额 {taxBook:0.00}，未更新"); continue; }
            Exec("UPDATE invoices SET check_status=$s, check_period=$p, checked_by=$by, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$s", status), ("$p", status == "未勾选" ? "" : period), ("$by", status == "未勾选" ? "" : (string)u["username"]!),
                ("$ver", NextSeq()), ("$t", Now()), ("$id", row[0]["id"]));
            updated++;
        }
        Log((string)u["username"]!, "导入勾选结果对账", $"更新{updated} 未匹配{unmatched.Count} 税额不符{mismatched.Count} 错误{errors.Count}");
        return Results.Json(new { ok = true, updated, unmatched, mismatched, errors });
    }
    finally { writeLock.Release(); }
});
// ---------- 往来管理：账龄分析 / 核销细化（部分·多单·记录查询·反核销）----------
// 账龄分段按逾期天数（截止日-到期日；无到期日按单据日计账龄并在明细标注），未结清余额=金额-已核销。
var AgingBuckets = new[] { "未到期", "逾期1-30天", "逾期31-60天", "逾期61-90天", "逾期91-180天", "逾期180天以上" };
int AgingBucketIdx(int overdueDays) => overdueDays <= 0 ? 0 : overdueDays <= 30 ? 1 : overdueDays <= 60 ? 2 : overdueDays <= 90 ? 3 : overdueDays <= 180 ? 4 : 5;
(string title, string[] headers, List<string[]> rows, string[] detailHeaders, List<string[]> detailRows, string err) BuildAgingSrv(string book, string kindIn, string asofIn)
{
    string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
    var bookRow = Query("SELECT company FROM books WHERE id=$b AND deleted=0", ("$b", book));
    if (bookRow.Count == 0) return ("", noH, noR, noH, noR, "账套不存在");
    string company = (string?)bookRow[0]["company"] ?? "";
    DateTime asof = DateTime.TryParse(asofIn, out var ad) ? ad.Date : DateTime.Now.Date;
    string kind = kindIn == "payable" || kindIn == "应付" ? "payable" : kindIn == "receivable" || kindIn == "应收" ? "receivable" : "";
    var docs = Query("SELECT partner_name, kind, doc_date, due_date, amount, settled, summary FROM ar_ap_docs WHERE book_id=$b AND deleted=0 AND amount>settled AND ($k='' OR kind=$k) ORDER BY partner_name, due_date, doc_date",
        ("$b", book), ("$k", kind));
    string S(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
    double N(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
    var detail = new List<string[]>();
    var summaryMap = new Dictionary<string, double[]>();
    foreach (var d in docs)
    {
        double bal = Math.Round(N(d, "amount") - N(d, "settled"), 2);
        if (bal <= 0.004) continue;
        DateTime docDate = DateTime.TryParse(S(d, "doc_date"), out var dd) ? dd.Date : asof;
        bool hasDue = DateTime.TryParse(S(d, "due_date"), out var due);
        DateTime baseDate = hasDue ? due.Date : docDate;
        int ageDays = Math.Max(0, (asof - docDate).Days);
        int overdueDays = (asof - baseDate).Days;
        int bi = AgingBucketIdx(overdueDays);
        string kindText = S(d, "kind") == "payable" ? "应付" : "应收";
        detail.Add(new[] { S(d, "partner_name"), kindText, S(d, "doc_date"), hasDue ? S(d, "due_date") : "（无到期日，按单据日）",
            LMoney(N(d, "amount")), LMoney(N(d, "settled")), LMoney(bal), ageDays.ToString(),
            overdueDays > 0 ? overdueDays.ToString() : "0", AgingBuckets[bi], S(d, "summary") });
        string key = S(d, "partner_name") + "|" + kindText;
        if (!summaryMap.TryGetValue(key, out var arr)) summaryMap[key] = arr = new double[7];
        arr[bi] += bal; arr[6] += bal;
    }
    var rows = new List<string[]>();
    var totals = new Dictionary<string, double[]>();
    foreach (var kv in summaryMap.OrderBy(x => x.Key))
    {
        var parts = kv.Key.Split('|');
        rows.Add(new[] { parts[0], parts[1] }.Concat(kv.Value.Select(v => LMoney(v))).ToArray());
        if (!totals.TryGetValue(parts[1], out var t)) totals[parts[1]] = t = new double[7];
        for (int i = 0; i < 7; i++) t[i] += kv.Value[i];
    }
    foreach (var kv in totals.OrderBy(x => x.Key))
        rows.Add(new[] { "合计", kv.Key }.Concat(kv.Value.Select(v => LMoney(v))).ToArray());
    string kindText2 = kind == "payable" ? "应付" : kind == "receivable" ? "应收" : "应收应付";
    return ($"往来账龄分析（{kindText2}）（{company} · 截止 {asof:yyyy-MM-dd}）",
        new[] { "往来单位", "类型" }.Concat(AgingBuckets).Concat(new[] { "未结清合计" }).ToArray(), rows,
        new[] { "往来单位", "类型", "单据日", "到期日", "金额", "已核销", "未结清", "账龄天数", "逾期天数", "账龄分段", "摘要" }, detail, "");
}
app.MapGet("/api/arap/aging", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "ar_ap", "view")) return Results.Json(Deny());
    string Q(string k) => req.Query[k].FirstOrDefault() ?? "";
    var r = BuildAgingSrv(Q("book"), Q("kind"), Q("asof"));
    if (r.err != "") return Results.Json(new { ok = false, err = r.err });
    return Results.Json(new { ok = true, book = Q("book"), kind = Q("kind"), asof = Q("asof") == "" ? DateTime.Now.ToString("yyyy-MM-dd") : Q("asof"), title = r.title, headers = r.headers, rows = r.rows, detail_headers = r.detailHeaders, detail_rows = r.detailRows });
});
// 核销（部分/多单）：选中多张同类型单据填总金额，按到期日先后顺序分配，最后一张可部分核销；同一批次 batch_id。
app.MapPost("/api/arap/settle", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "ar_ap", "edit") && !Can(u, "ar_ap", "add")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<JsonElement>();
    string book = JStr(b, "book_id"), sdate = ValidDateOrToday(JStr(b, "sdate")), method = JStr(b, "method").Trim() is { Length: > 0 } mm ? mm : "银行";
    double amount = Math.Round(JNum(b, "amount"), 2);
    var ids = JIds(b);
    if (ids.Count == 0) return Results.Json(new { ok = false, err = "请先选择要核销的单据" });
    if (amount <= 0) return Results.Json(new { ok = false, err = "核销金额须大于0" });
    await writeLock.WaitAsync();
    try
    {
        var docs = new List<Dictionary<string, object?>>();
        foreach (var id in ids)
        {
            var row = Query("SELECT * FROM ar_ap_docs WHERE id=$id AND book_id=$b AND deleted=0", ("$id", id), ("$b", book));
            if (row.Count == 0) return Results.Json(new { ok = false, err = "有单据不存在或不属于当前账套" });
            docs.Add(row[0]);
        }
        if (docs.Select(d => (string?)d["kind"]).Distinct().Count() > 1)
            return Results.Json(new { ok = false, err = "应收与应付不能混在一起核销，请分开核销" });
        docs = docs.OrderBy(d => (string?)d["due_date"] ?? "").ThenBy(d => (string?)d["doc_date"] ?? "").ToList();
        double remainTotal = Math.Round(docs.Sum(d => Convert.ToDouble(d["amount"] ?? 0) - Convert.ToDouble(d["settled"] ?? 0)), 2);
        if (remainTotal <= 0.004) return Results.Json(new { ok = false, err = "选中单据已全部核销" });
        if (amount > remainTotal + 0.004) return Results.Json(new { ok = false, err = $"核销金额超过选中单据未核销余额合计（剩余 {remainTotal:0.00}）" });
        string batchId = Guid.NewGuid().ToString("N");
        double left = amount; var allocations = new List<object>();
        foreach (var d in docs)
        {
            if (left <= 0.004) break;
            double remain = Math.Round(Convert.ToDouble(d["amount"] ?? 0) - Convert.ToDouble(d["settled"] ?? 0), 2);
            if (remain <= 0.004) continue;
            double alloc = Math.Min(remain, left); left = Math.Round(left - alloc, 2);
            string sid = Guid.NewGuid().ToString("N");
            Exec("INSERT INTO settlements(id,book_id,doc_id,sdate,amount,method,batch_id,created_by,reversed,reversed_by,reversed_at,version,updated_at,updated_by,deleted) VALUES($id,$b,$doc,$d,$a,$m,$batch,$by,0,'','',$ver,$t,$by,0)",
                ("$id", sid), ("$b", book), ("$doc", d["id"]), ("$d", sdate), ("$a", alloc), ("$m", method), ("$batch", batchId),
                ("$by", u["username"]), ("$ver", NextSeq()), ("$t", Now()));
            Exec("UPDATE ar_ap_docs SET settled=ROUND(settled+$a,2), version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$a", alloc), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", d["id"]));
            allocations.Add(new { settlement_id = sid, doc_id = d["id"], partner_name = d["partner_name"], kind = d["kind"], amount = alloc, remain_after = Math.Round(remain - alloc, 2) });
        }
        Log((string)u["username"]!, "往来核销", $"{allocations.Count} 单 合计 {amount:0.00} {method} 批次 {batchId[..8]}");
        return Results.Json(new { ok = true, batch_id = batchId, total = amount, allocations });
    }
    finally { writeLock.Release(); }
});
app.MapGet("/api/arap/settlements", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "ar_ap", "view")) return Results.Json(Deny());
    string Q(string k) => req.Query[k].FirstOrDefault() ?? "";
    var rows = Query(@"SELECT s.id, COALESCE(s.batch_id,'') AS batch_id, s.sdate, s.amount, s.method, COALESCE(s.created_by,'') AS created_by,
        COALESCE(s.reversed,0) AS reversed, COALESCE(s.reversed_by,'') AS reversed_by, COALESCE(s.reversed_at,'') AS reversed_at,
        d.partner_name, d.kind, d.doc_date, d.due_date, d.amount AS doc_amount, d.settled AS doc_settled
        FROM settlements s LEFT JOIN ar_ap_docs d ON d.id=s.doc_id
        WHERE s.book_id=$b AND s.deleted=0 AND ($f='' OR s.sdate>=$f) AND ($t='' OR s.sdate<=$t)
        AND ($p='' OR d.partner_name LIKE $pl) ORDER BY s.sdate DESC, s.version DESC",
        ("$b", Q("book")), ("$f", Q("from")), ("$t", Q("to")), ("$p", Q("partner")), ("$pl", "%" + Q("partner") + "%"));
    return Results.Json(new { ok = true, rows });
});
// 反核销：按单条核销记录或整批次撤销，已核销金额同步扣回单据；需往来删除权限（管理员默认有）。
app.MapPost("/api/arap/settle/reverse", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "ar_ap", "delete")) return Results.Json(new { ok = false, err = "无往来删除权限，不能反核销（请管理员操作或授权）" });
    var b = await req.ReadFromJsonAsync<JsonElement>();
    string id = JStr(b, "id"), batchId = JStr(b, "batch_id");
    if (id == "" && batchId == "") return Results.Json(new { ok = false, err = "请先选择要反核销的核销记录" });
    await writeLock.WaitAsync();
    try
    {
        var rows = batchId != ""
            ? Query("SELECT * FROM settlements WHERE batch_id=$batch AND deleted=0 AND COALESCE(reversed,0)=0", ("$batch", batchId))
            : Query("SELECT * FROM settlements WHERE id=$id AND deleted=0 AND COALESCE(reversed,0)=0", ("$id", id));
        if (rows.Count == 0) return Results.Json(new { ok = false, err = "核销记录不存在或已反核销" });
        double total = 0;
        foreach (var srow in rows)
        {
            double amt = Convert.ToDouble(srow["amount"] ?? 0); total += amt;
            Exec("UPDATE settlements SET reversed=1, reversed_by=$by, reversed_at=$t, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$by", u["username"]), ("$t", Now()), ("$ver", NextSeq()), ("$id", srow["id"]));
            Exec("UPDATE ar_ap_docs SET settled=MAX(0, ROUND(settled-$a,2)), version=$ver, updated_at=$t, updated_by=$by WHERE id=$doc",
                ("$a", amt), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$doc", srow["doc_id"]));
        }
        Log((string)u["username"]!, "反核销", $"{rows.Count} 条 合计 {total:0.00}");
        return Results.Json(new { ok = true, count = rows.Count, total = Math.Round(total, 2) });
    }
    finally { writeLock.Release(); }
});


// ---------- v0.4.5 员工专属登录二维码/链接：管理员生成，一次性、7 天过期，重生成旧码失效 ----------
// 员工扫码/打开链接后在客户端「员工链接登录」粘贴链接（或扫码得到链接）免密登录并绑定本机设备；
// 令牌只存哈希，兑换即作废，全程审计日志。
app.MapPost("/api/qr/employee-link", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!IsAdmin(u) && !Can(u, "users", "add")) return Results.Json(new { ok = false, err = "仅管理员可生成员工登录二维码" });
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var uid = b.GetValueOrDefault("user_id", "").Trim();
    var uname = b.GetValueOrDefault("username", "").Trim();
    var emp = uid != "" ? Query("SELECT * FROM users WHERE id=$id AND deleted=0", ("$id", uid)).FirstOrDefault()
                        : Query("SELECT * FROM users WHERE lower(username)=lower($u) AND deleted=0", ("$u", uname)).FirstOrDefault();
    if (emp == null) return Results.Json(new { ok = false, err = "员工账号不存在（请先创建并同步到服务器）" });
    if ((long)(emp["enabled"] ?? 1L) == 0) return Results.Json(new { ok = false, err = "该员工账号已停用，不能生成登录二维码" });
    await writeLock.WaitAsync();
    try
    {
        Exec("UPDATE employee_login_links SET status='expired' WHERE user_id=$id AND status='pending'", ("$id", emp["id"]));
        var token = QrRand(32);
        var exp = DateTime.UtcNow.AddDays(7);
        Exec("INSERT INTO employee_login_links(id,token_hash,user_id,username,status,created_at,expires_at,created_by) VALUES($id,$th,$uid,$un,'pending',$t,$e,$by)",
            ("$id", Guid.NewGuid().ToString("N")), ("$th", QrHash(token)), ("$uid", emp["id"]), ("$un", emp["username"]), ("$t", Now()), ("$e", exp.ToString("o")), ("$by", u["username"]));
        Log((string)u["username"]!, "生成员工登录二维码", $"{emp["username"]} 专属链接（一次性，7天有效）");
        return Results.Json(new { ok = true, token, username = emp["username"], name = emp["name"], expires_at = exp.ToString("o") });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/qr/employee-redeem", async (HttpRequest req) =>
{
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    var token = b.GetValueOrDefault("token", "").Trim();
    if (token == "") return Results.Json(new { ok = false, err = "链接无效" });
    var link = Query("SELECT * FROM employee_login_links WHERE token_hash=$h", ("$h", QrHash(token))).FirstOrDefault();
    if (link == null) return Results.Json(new { ok = false, err = "登录链接无效，请联系管理员重新生成" });
    if ((string)link["status"]! != "pending") return Results.Json(new { ok = false, err = "该登录链接已使用或已失效，请联系管理员重新生成" });
    if (DateTime.Parse((string)link["expires_at"]!) < DateTime.UtcNow) return Results.Json(new { ok = false, err = "登录链接已过期（7天），请联系管理员重新生成" });
    var emp = Query("SELECT * FROM users WHERE id=$id AND deleted=0", ("$id", link["user_id"])).FirstOrDefault();
    if (emp == null || (long)(emp["enabled"] ?? 1L) == 0) return Results.Json(new { ok = false, err = "员工账号已停用" });
    await writeLock.WaitAsync();
    try
    {
        var cur = Query("SELECT * FROM employee_login_links WHERE id=$id", ("$id", link["id"])).FirstOrDefault()!;
        if ((string)cur["status"]! != "pending") return Results.Json(new { ok = false, err = "该登录链接已使用，不能重复使用" });
        var dname = b.GetValueOrDefault("device_name", "").Trim();
        if (dname == "") dname = (string?)emp["name"] + "的电脑";
        var deviceCode = QrRand(6).ToUpperInvariant();
        Exec("INSERT INTO device_bindings(id,device_code,device_name,user_id,username,bound_by,enabled,created_at,updated_at,deleted) VALUES($id,$c,$dn,$uid,$un,'员工链接登录',1,$t,$t,0)",
            ("$id", Guid.NewGuid().ToString("N")), ("$c", deviceCode), ("$dn", dname), ("$uid", emp["id"]), ("$un", emp["username"]), ("$t", Now()));
        Exec("UPDATE employee_login_links SET status='used', used_at=$t, device_code=$c WHERE id=$id", ("$t", Now()), ("$c", deviceCode), ("$id", link["id"]));
        var tok = Guid.NewGuid().ToString("N");
        Exec("INSERT INTO sessions(token,user_id,expires) VALUES($t,$u,$e)", ("$t", tok), ("$u", emp["id"]), ("$e", DateTime.UtcNow.AddDays(7).ToString("o")));
        Log((string)emp["username"]!, "员工链接登录", $"{dname} 扫码/链接免密登录并绑定设备");
        var perms = Query("SELECT module, action FROM user_perms WHERE user_id=$u", ("$u", emp["id"]));
        if (perms.Count == 0) perms = Query("SELECT module, action FROM role_perms WHERE role_id=$r", ("$r", emp["role_id"]));
        return Results.Json(new { ok = true, token = tok, device_code = deviceCode, user = new { id = emp["id"], username = emp["username"], name = emp["name"], role_id = emp["role_id"] }, perms });
    }
    finally { writeLock.Release(); }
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
    if (Query("SELECT id FROM users WHERE deleted=0").Count >= 200)
        return Results.Json(new { ok = false, err = "员工已达上限 200 人，不能再新增" });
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
    return Results.Json(new { ok = true, app = "夏种财务专业版员工数据包", version = "0.4.1", users });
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

// ---------- v0.4.1 HTML版服务器同步：账套列表 + 按 HTML 版格式导出账套 JSON ----------
app.MapGet("/api/books/list", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "books", "view")) return Results.Json(Deny());
    var books = Query("SELECT id, company, tax_no, start_ym, standard, COALESCE(taxpayer_type,'小规模纳税人') AS taxpayer_type, updated_at FROM books WHERE deleted=0 ORDER BY company");
    foreach (var b in books)
    {
        b["subjects"] = Query("SELECT COUNT(*) AS c FROM subjects WHERE book_id=$b AND deleted=0", ("$b", b["id"]))[0]["c"];
        b["vouchers"] = Query("SELECT COUNT(*) AS c FROM vouchers WHERE book_id=$b AND deleted=0", ("$b", b["id"]))[0]["c"];
        b["invoices"] = Query("SELECT COUNT(*) AS c FROM invoices WHERE book_id=$b AND deleted=0", ("$b", b["id"]))[0]["c"];
        b["data_updated_at"] = Query("SELECT MAX(t) AS t FROM (SELECT MAX(updated_at) AS t FROM vouchers WHERE book_id=$b UNION ALL SELECT MAX(updated_at) FROM subjects WHERE book_id=$b UNION ALL SELECT MAX(updated_at) FROM invoices WHERE book_id=$b UNION ALL SELECT MAX(updated_at) FROM books WHERE id=$b)", ("$b", b["id"]))[0]["t"];
    }
    return Results.Json(new { ok = true, books });
});
app.MapGet("/api/books/export", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "books", "view")) return Results.Json(Deny());
    string id = req.Query["id"].FirstOrDefault() ?? "";
    var bk = Query("SELECT * FROM books WHERE id=$id AND deleted=0", ("$id", id));
    if (bk.Count == 0) return Results.Json(new { ok = false, err = "账套不存在" });
    var b = bk[0];
    string TypeOf(string code) => code.StartsWith("1") ? "asset" : code.StartsWith("2") ? "liability" : code.StartsWith("3") ? "equity" : code.StartsWith("4") ? "cost" : "profit";
    var subjects = Query("SELECT code, name, direction, COALESCE(opening,0) AS opening, COALESCE(qty_enabled,0) AS qty_enabled, COALESCE(unit,'') AS unit, COALESCE(opening_qty,0) AS opening_qty, COALESCE(opening_price,0) AS opening_price FROM subjects WHERE book_id=$b AND deleted=0 ORDER BY code", ("$b", id))
        .Select(r => new Dictionary<string, object?>
        {
            ["code"] = r["code"], ["name"] = r["name"], ["type"] = TypeOf((string)r["code"]!),
            ["dir"] = (string?)r["direction"] == "贷" ? "credit" : "debit", ["opening"] = r["opening"],
            ["qtyEnabled"] = Convert.ToInt64(r["qty_enabled"] ?? 0L) == 1, ["unit"] = r["unit"],
            ["opening_qty"] = r["opening_qty"], ["opening_price"] = r["opening_price"]
        }).ToList();
    var vouchers = new List<Dictionary<string, object?>>();
    foreach (var v in Query("SELECT id, vno, vdate, summary, status FROM vouchers WHERE book_id=$b AND deleted=0 ORDER BY vdate, vno", ("$b", id)))
    {
        string vno = (string?)v["vno"] ?? "";
        string word = "记"; int no = 0;
        var m = System.Text.RegularExpressions.Regex.Match(vno, @"^(.*)-(\d+)$");
        if (m.Success) { word = m.Groups[1].Value; int.TryParse(m.Groups[2].Value, out no); }
        var lines = Query("SELECT subject_code, debit, credit, COALESCE(quantity,0) AS quantity FROM voucher_lines WHERE voucher_id=$v", ("$v", v["id"]))
            .Select(l => new Dictionary<string, object?> { ["code"] = l["subject_code"], ["debit"] = l["debit"], ["credit"] = l["credit"], ["quantity"] = l["quantity"] }).ToList();
        vouchers.Add(new Dictionary<string, object?>
        {
            ["id"] = v["id"], ["date"] = v["vdate"], ["word"] = word, ["no"] = no,
            ["summary"] = v["summary"], ["lines"] = lines, ["audited"] = (string?)v["status"] == "audited"
        });
    }
    var invoices = Query("SELECT id, kind, inv_no, inv_date, partner_name, amount, tax FROM invoices WHERE book_id=$b AND deleted=0 ORDER BY inv_date", ("$b", id))
        .Select(r => new Dictionary<string, object?>
        {
            ["id"] = r["id"], ["kind"] = r["kind"], ["date"] = r["inv_date"], ["no"] = r["inv_no"],
            ["party"] = r["partner_name"], ["amount"] = r["amount"], ["tax"] = r["tax"]
        }).ToList();
    var locked = Query("SELECT ym FROM periods WHERE book_id=$b AND locked=1 AND deleted=0 ORDER BY ym", ("$b", id)).Select(r => r["ym"]).ToList();
    Log((string)u["username"]!, "HTML同步导出账套", (string?)b["company"] ?? "");
    return Results.Json(new
    {
        ok = true,
        book = new
        {
            company = b["company"], taxNo = b["tax_no"], startYM = b["start_ym"], standard = b["standard"],
            taxpayerType = b.TryGetValue("taxpayer_type", out var tt) && tt != null ? tt : "小规模纳税人"
        },
        data = new
        {
            company = b["company"], startYM = b["start_ym"], standard = b["standard"],
            subjects, vouchers, invoices, locked, seq = vouchers.Count + invoices.Count + 100
        }
    });
});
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
                string? replaceBookId = null;
                var dupRows = Query("SELECT id FROM books WHERE company=$c AND deleted=0", ("$c", company));
                if (dupRows.Count > 0)
                {
                    if (mode == "skip") { skipped++; continue; }
                    if (mode == "replace")
                    {
                        // v0.4.1 HTML版一键上传覆盖：删旧账套及其全部子数据，再按导入内容重建（调用方已二次确认）
                        // 只清核心账套数据（科目/凭证/发票/结账期间），保留账套本身与扩展模块数据（固定资产/库存/工资等不受 HTML 同步影响）
                        foreach (var dr in dupRows)
                        {
                            string oldId = (string)dr["id"]!;
                            Exec("DELETE FROM voucher_lines WHERE voucher_id IN (SELECT id FROM vouchers WHERE book_id=$b)", ("$b", oldId));
                            foreach (var t in new[] { "subjects", "vouchers", "invoices", "periods" })
                                Exec($"DELETE FROM {t} WHERE book_id=$b", ("$b", oldId));
                            Exec("UPDATE books SET updated_at=$now, updated_by=$by, version=$ver WHERE id=$b", ("$now", Now()), ("$by", u["username"]), ("$ver", NextSeq()), ("$b", oldId));
                            replaceBookId = oldId;
                        }
                    }
                    else company += "（导入" + DateTime.Now.ToString("MMddHHmm") + "）";
                }
                string bookId = replaceBookId ?? Guid.NewGuid().ToString("N");
                string startYm = GS(meta, "startYM") is { Length: 7 } sy ? sy : GS(data, "startYM") is { Length: 7 } sy2 ? sy2 : DateTime.Now.ToString("yyyy-MM");
                string taxpayerType = GS(meta, "taxpayerType") is { Length: > 0 } tt0 ? tt0 : GS(meta, "taxpayer_type") is { Length: > 0 } tt1 ? tt1 : GS(data, "taxpayerType");
                if (taxpayerType != "一般纳税人") taxpayerType = "小规模纳税人";
                if (replaceBookId == null)
                    Exec("INSERT INTO books(id,company,tax_no,start_ym,standard,taxpayer_type,enabled,version,updated_at,updated_by) VALUES($id,$c,$t,$ym,$s,$tt,1,$ver,$now,$by)",
                        ("$id", bookId), ("$c", company), ("$t", GS(meta, "taxNo")), ("$ym", startYm),
                        ("$s", GS(meta, "standard") is { Length: > 0 } st ? st : "小企业会计准则"), ("$tt", taxpayerType), ("$ver", NextSeq()), ("$now", Now()), ("$by", u["username"]));
                else
                    Exec("UPDATE books SET tax_no=$t, start_ym=$ym, standard=$s, taxpayer_type=$tt WHERE id=$id",
                        ("$id", bookId), ("$t", GS(meta, "taxNo")), ("$ym", startYm),
                        ("$s", GS(meta, "standard") is { Length: > 0 } st2 ? st2 : "小企业会计准则"), ("$tt", taxpayerType));
                nb++;
                var subjNames = new Dictionary<string, string>();
                if (data.TryGetProperty("subjects", out var subs) && subs.ValueKind == System.Text.Json.JsonValueKind.Array)
                    foreach (var se in subs.EnumerateArray())
                    {
                        string code = GS(se, "code"); if (code == "") continue;
                        subjNames[code] = GS(se, "name");
                        double opening = se.TryGetProperty("opening", out var ov) && ov.ValueKind == System.Text.Json.JsonValueKind.Number ? ov.GetDouble() : 0;
                        string dir = GS(se, "dir") == "credit" || GS(se, "direction") == "贷" ? "贷" : "借";
                        double GN(string k) => se.TryGetProperty(k, out var nv3) && nv3.ValueKind == System.Text.Json.JsonValueKind.Number ? nv3.GetDouble() : 0;
                        Exec("INSERT INTO subjects(id,book_id,code,name,direction,opening,qty_enabled,unit,opening_qty,opening_price,version,updated_at,updated_by) VALUES($id,$b,$c,$n,$d,$o,$qe,$un,$oq,$op,$ver,$now,$by)",
                            ("$id", Guid.NewGuid().ToString("N")), ("$b", bookId), ("$c", code), ("$n", GS(se, "name")), ("$d", dir), ("$o", opening),
                            ("$qe", GN("qty_enabled") != 0 || (se.TryGetProperty("qtyEnabled", out var qe) && qe.ValueKind == System.Text.Json.JsonValueKind.True) ? 1 : 0),
                            ("$un", GS(se, "unit")), ("$oq", GN("opening_qty")), ("$op", GN("opening_price")),
                            ("$ver", NextSeq()), ("$now", Now()), ("$by", u["username"]));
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
                                double qty = le.TryGetProperty("quantity", out var qv2) && qv2.ValueKind == System.Text.Json.JsonValueKind.Number ? qv2.GetDouble() : 0;
                                Exec("INSERT INTO voucher_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,quantity) VALUES($id,$v,$c,$n,$dr,$cr,$s,$q)",
                                    ("$id", Guid.NewGuid().ToString("N")), ("$v", vid), ("$c", code),
                                    ("$n", subjNames.GetValueOrDefault(code, GS(le, "subject_name"))), ("$dr", dr), ("$cr", cr), ("$s", GS(ve, "summary")), ("$q", qty));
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
string MakeVoucherSrv(Dictionary<string, object?> u, string book, string ym, string summary, bool audited, List<(string code, string name, double dr, double cr)> lines, string vdate = "")
{
    var id = Guid.NewGuid().ToString("N");
    var cnt = Query("SELECT COUNT(*) AS c FROM vouchers WHERE deleted=0 AND book_id=$b AND ym=$y", ("$b", book), ("$y", ym));
    string vno = "记-" + ((long)cnt[0]["c"]! + 1);
    Exec("INSERT INTO vouchers(id,book_id,ym,vno,vdate,summary,status,maker,checker,version,updated_at,updated_by,deleted) VALUES($id,$b,$y,$vno,$d,$s,$st,$m,$ck,$ver,$t,$m,0)",
        ("$id", id), ("$b", book), ("$y", ym), ("$vno", vno), ("$d", vdate.Length == 10 ? vdate : ym + "-28"), ("$s", summary),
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
                ("5602", SubjNameSrv(book, "5602", "管理费用"), Math.Round(total, 2), 0),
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
        if (gain < 0) lines.Add(("5711", SubjNameSrv(book, "5711", "营业外支出"), -gain, 0));
        lines.Add(("1601", SubjNameSrv(book, "1601", "固定资产"), 0, original));
        if (gain > 0) lines.Add(("5051", SubjNameSrv(book, "5051", "其他业务收入"), 0, gain));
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


// ---------- 补功能第5批：库存细化（出入库单据流/成本核算/盘点/预警）+ 工资细化（个税累计预扣/社保公积金/代发） ----------
// 库存口径：库存余额由已审核单据生成的 stock_moves（+旧版直接登记流水）按日期序重放计算；草稿单据不影响库存。
// 成本方法按账套设置（stock_settings.cost_method）：moving_avg 移动平均 / fifo 先进先出，出库成本在审核时服务器权威计算。
string CostMethodSrv(string book)
{
    var r = Query("SELECT cost_method FROM stock_settings WHERE book_id=$b AND deleted=0 ORDER BY version DESC LIMIT 1", ("$b", book));
    return r.Count > 0 && (string?)r[0]["cost_method"] == "fifo" ? "fifo" : "moving_avg";
}
Dictionary<string, StockStateSrv> ReplayStockSrv(string book, string method)
{
    var states = new Dictionary<string, StockStateSrv>();
    var moves = Query("SELECT product_name, kind, qty, price FROM stock_moves WHERE book_id=$b AND deleted=0 ORDER BY mdate, version, rowid", ("$b", book));
    foreach (var m in moves)
    {
        string name = (string?)m["product_name"] ?? "";
        if (name == "") continue;
        if (!states.TryGetValue(name, out var st)) { st = new StockStateSrv(); states[name] = st; }
        double qty = D(m["qty"]), price = D(m["price"]);
        if ((string?)m["kind"] == "out") ApplyOutSrv(st, qty, method);
        else ApplyInSrv(st, qty, price, method);
    }
    foreach (var pr in Query("SELECT name, unit FROM products WHERE book_id=$b AND deleted=0", ("$b", book)))
    {
        string name = (string?)pr["name"] ?? "";
        if (name == "") continue;
        if (!states.TryGetValue(name, out var st)) { st = new StockStateSrv(); states[name] = st; }
        st.Unit = (string?)pr["unit"] ?? "";
    }
    return states;
}
void ApplyInSrv(StockStateSrv st, double qty, double price, string method)
{
    st.Qty = R2(st.Qty + qty);
    st.Amount = R2(st.Amount + qty * price);
    if (method == "fifo" && qty > 0) st.Layers.Add((qty, price));
}
double ApplyOutSrv(StockStateSrv st, double qty, string method)
{
    double cost;
    if (method == "fifo")
    {
        double remain = qty; cost = 0;
        while (remain > 0.000001 && st.Layers.Count > 0)
        {
            var (lq, lp) = st.Layers[0];
            double take = Math.Min(lq, remain);
            cost += take * lp; remain -= take;
            if (lq - take <= 0.000001) st.Layers.RemoveAt(0); else st.Layers[0] = (lq - take, lp);
        }
        if (remain > 0.000001) cost += remain * (st.Qty > 0 ? st.Amount / st.Qty : 0); // 历史负库存兜底（新单据审核前已拦截不足）
    }
    else
    {
        double avg = st.Qty > 0.000001 ? st.Amount / st.Qty : 0;
        cost = qty * avg;
    }
    cost = R2(cost);
    st.Qty = R2(st.Qty - qty);
    st.Amount = R2(st.Amount - cost);
    if (Math.Abs(st.Qty) < 0.000001) { st.Qty = 0; st.Amount = 0; }
    return cost;
}
List<object> StockBalanceRowsSrv(string book, bool warningsOnly = false)
{
    string method = CostMethodSrv(book);
    var states = ReplayStockSrv(book, method);
    var safety = Query("SELECT name, unit, COALESCE(safety_stock,0) AS ss FROM products WHERE book_id=$b AND deleted=0", ("$b", book))
        .GroupBy(r => (string?)r["name"] ?? "").ToDictionary(g => g.Key, g => g.First());
    return states.OrderBy(kv => kv.Key).Where(kv => !warningsOnly || (safety.TryGetValue(kv.Key, out var pw) && D(pw["ss"]) > 0 && kv.Value.Qty < D(pw["ss"])) || kv.Value.Qty < 0).Select(kv =>
    {
        double ss = safety.TryGetValue(kv.Key, out var pr) ? D(pr["ss"]) : 0;
        double avg = kv.Value.Qty > 0.000001 ? R2(kv.Value.Amount / kv.Value.Qty) : 0;
        return (object)new
        {
            product_name = kv.Key, unit = kv.Value.Unit, qty = kv.Value.Qty, avg_cost = avg,
            amount = R2(kv.Value.Amount), safety_stock = ss,
            warning = ss > 0 && kv.Value.Qty < ss ? $"低于安全库存（差 {R2(ss - kv.Value.Qty)}）" : kv.Value.Qty < 0 ? "负库存" : ""
        };
    }).ToList();
}
app.MapGet("/api/stock/balance", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "inventory", "view")) return Results.Json(Deny());
    string book = req.Query["book_id"].FirstOrDefault() ?? "";
    return Results.Json(new { ok = true, method = CostMethodSrv(book), rows = StockBalanceRowsSrv(book) });
});
app.MapGet("/api/stock/warnings", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "inventory", "view")) return Results.Json(Deny());
    string book = req.Query["book_id"].FirstOrDefault() ?? "";
    var rows = StockBalanceRowsSrv(book, warningsOnly: true);
    return Results.Json(new { ok = true, method = CostMethodSrv(book), rows });
});
app.MapPost("/api/stock/docs/audit", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "inventory", "audit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string id = b.GetValueOrDefault("id", "");
    bool genVoucher = b.GetValueOrDefault("gen_voucher", "1") == "1";
    bool voucherAudited = b.GetValueOrDefault("voucher_audited", "0") == "1";
    if (genVoucher && voucherAudited && !Can(u, "vouchers", "audit")) return Results.Json(new { ok = false, err = "无凭证审核权限，不能生成已审核凭证（请选草稿凭证）" });
    await writeLock.WaitAsync();
    try
    {
        var docs = Query("SELECT * FROM stock_docs WHERE id=$id AND deleted=0", ("$id", id));
        if (docs.Count == 0) return Results.Json(new { ok = false, err = "单据不存在（请先同步）" });
        var doc = docs[0];
        if ((string?)doc["status"] == "audited") return Results.Json(new { ok = false, err = "单据已审核，不能重复审核" });
        string book = (string)doc["book_id"]!, docType = (string?)doc["doc_type"] ?? "", docDate = (string?)doc["doc_date"] ?? "";
        if (docDate.Length != 10) return Results.Json(new { ok = false, err = "单据日期格式应为 yyyy-MM-dd" });
        string ym = docDate.Substring(0, 7);
        if (PeriodLocked(book, ym)) return Results.Json(new { ok = false, err = ym + " 已结账锁定，不能审核单据" });
        var lines = Query("SELECT * FROM stock_doc_lines WHERE doc_id=$id AND deleted=0 ORDER BY rowid", ("$id", id));
        if (lines.Count == 0) return Results.Json(new { ok = false, err = "单据无明细行" });
        bool isOut = docType == "sale_out" || docType == "other_out";
        string method = CostMethodSrv(book);
        var states = ReplayStockSrv(book, method);
        // 先在副本状态上试算全部明细（库存不足整单拒绝，不落半截流水）
        var trial = states.ToDictionary(kv => kv.Key, kv => new StockStateSrv { Qty = kv.Value.Qty, Amount = kv.Value.Amount, Layers = kv.Value.Layers.ToList(), Unit = kv.Value.Unit });
        var lineCosts = new List<(Dictionary<string, object?> line, double costPrice, double costAmount)>();
        double amountTotal = 0, costTotal = 0;
        foreach (var ln in lines)
        {
            string name = (string?)ln["product_name"] ?? "";
            double qty = D(ln["qty"]), price = D(ln["price"]);
            if (name == "" || qty <= 0) return Results.Json(new { ok = false, err = $"明细「{name}」数量须大于0" });
            if (!trial.TryGetValue(name, out var st)) { st = new StockStateSrv(); trial[name] = st; }
            amountTotal = R2(amountTotal + qty * price);
            if (isOut)
            {
                if (st.Qty + 0.000001 < qty) return Results.Json(new { ok = false, err = $"库存不足：{name} 现有 {st.Qty}，出库 {qty}，整单未审核" });
                double cost = ApplyOutSrv(st, qty, method);
                lineCosts.Add((ln, qty > 0 ? R2(cost / qty) : 0, cost));
                costTotal = R2(costTotal + cost);
            }
            else
            {
                if (price < 0) return Results.Json(new { ok = false, err = $"明细「{name}」入库单价不能为负" });
                ApplyInSrv(st, qty, price, method);
                lineCosts.Add((ln, price, R2(qty * price)));
                costTotal = R2(costTotal + qty * price);
            }
        }
        string docNo = (string?)doc["doc_no"] ?? "";
        string typeName = docType switch { "purchase_in" => "采购入库单", "sale_out" => "销售出库单", "other_in" => "其他入库单", _ => "其他出库单" };
        foreach (var (ln, costPrice, costAmount) in lineCosts)
        {
            Exec("UPDATE stock_doc_lines SET cost_price=$cp, cost_amount=$ca, amount=$amt, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$cp", costPrice), ("$ca", costAmount), ("$amt", R2(D(ln["qty"]) * D(ln["price"]))), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", ln["id"]));
            Exec("INSERT INTO stock_moves(id,book_id,product_id,product_name,kind,qty,price,mdate,summary,doc_id,doc_no,cost_price,cost_amount,version,updated_at,updated_by,deleted) VALUES($id,$b,'',$p,$k,$q,$pr,$d,$s,$doc,$no,$cp,$ca,$ver,$t,$by,0)",
                ("$id", Guid.NewGuid().ToString("N")), ("$b", book), ("$p", ln["product_name"]), ("$k", isOut ? "out" : "in"),
                ("$q", D(ln["qty"])), ("$pr", D(ln["price"])), ("$d", docDate), ("$s", $"{typeName} {docNo}"), ("$doc", id), ("$no", docNo),
                ("$cp", costPrice), ("$ca", costAmount), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]));
        }
        string voucherId = "";
        if (genVoucher)
        {
            var vl = new List<(string, string, double, double)>();
            string summary = $"{typeName} {docNo}" + ((string?)doc["partner_name"] is { Length: > 0 } pn ? " " + pn : "");
            if (docType == "purchase_in") { vl.Add(("1405", SubjNameSrv(book, "1405", "库存商品"), amountTotal, 0)); vl.Add(("2202", SubjNameSrv(book, "2202", "应付账款"), 0, amountTotal)); }
            else if (docType == "sale_out")
            {
                if (amountTotal > 0) { vl.Add(("1122", SubjNameSrv(book, "1122", "应收账款"), amountTotal, 0)); vl.Add(("5001", SubjNameSrv(book, "5001", "主营业务收入"), 0, amountTotal)); }
                if (costTotal > 0) { vl.Add(("5401", SubjNameSrv(book, "5401", "主营业务成本"), costTotal, 0)); vl.Add(("1405", SubjNameSrv(book, "1405", "库存商品"), 0, costTotal)); }
            }
            else if (docType == "other_in") { vl.Add(("1405", SubjNameSrv(book, "1405", "库存商品"), amountTotal, 0)); vl.Add(("5051", SubjNameSrv(book, "5051", "其他业务收入"), 0, amountTotal)); }
            else { vl.Add(("5602", SubjNameSrv(book, "5602", "管理费用"), costTotal, 0)); vl.Add(("1405", SubjNameSrv(book, "1405", "库存商品"), 0, costTotal)); }
            vl = vl.Where(x => x.Item3 > 0 || x.Item4 > 0).ToList();
            if (vl.Count >= 2) voucherId = MakeVoucherSrv(u, book, ym, summary, voucherAudited, vl, docDate);
        }
        Exec("UPDATE stock_docs SET status='audited', checker=$c, voucher_id=$v, amount_total=$amt, cost_total=$cost, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
            ("$c", u["username"]), ("$v", voucherId), ("$amt", amountTotal), ("$cost", costTotal), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", id));
        Log((string)u["username"]!, "审核出入库单", $"{typeName} {docNo} 金额 {amountTotal:0.00} 成本 {costTotal:0.00} 方法 {(method == "fifo" ? "先进先出" : "移动平均")}");
        return Results.Json(new { ok = true, amount_total = amountTotal, cost_total = costTotal, voucher_id = voucherId, method,
            lines = lineCosts.Select(x => new { product_name = x.line["product_name"], qty = D(x.line["qty"]), price = D(x.line["price"]), cost_price = x.costPrice, cost_amount = x.costAmount }).ToList() });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/stock/stocktake/audit", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "inventory", "audit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string id = b.GetValueOrDefault("id", "");
    bool genVoucher = b.GetValueOrDefault("gen_voucher", "1") == "1";
    bool voucherAudited = b.GetValueOrDefault("voucher_audited", "0") == "1";
    if (genVoucher && voucherAudited && !Can(u, "vouchers", "audit")) return Results.Json(new { ok = false, err = "无凭证审核权限，不能生成已审核凭证（请选草稿凭证）" });
    await writeLock.WaitAsync();
    try
    {
        var docs = Query("SELECT * FROM stocktakes WHERE id=$id AND deleted=0", ("$id", id));
        if (docs.Count == 0) return Results.Json(new { ok = false, err = "盘点单不存在（请先同步）" });
        var doc = docs[0];
        if ((string?)doc["status"] == "audited") return Results.Json(new { ok = false, err = "盘点单已审核，不能重复审核" });
        string book = (string)doc["book_id"]!, docDate = (string?)doc["doc_date"] ?? "";
        if (docDate.Length != 10) return Results.Json(new { ok = false, err = "盘点日期格式应为 yyyy-MM-dd" });
        string ym = docDate.Substring(0, 7);
        if (PeriodLocked(book, ym)) return Results.Json(new { ok = false, err = ym + " 已结账锁定，不能审核盘点单" });
        var lines = Query("SELECT * FROM stocktake_lines WHERE stocktake_id=$id AND deleted=0 ORDER BY rowid", ("$id", id));
        if (lines.Count == 0) return Results.Json(new { ok = false, err = "盘点单无明细行" });
        string method = CostMethodSrv(book);
        var states = ReplayStockSrv(book, method);
        string docNo = (string?)doc["doc_no"] ?? "";
        double gain = 0, loss = 0; var resultLines = new List<object>(); var zeroCost = new List<string>();
        foreach (var ln in lines)
        {
            string name = (string?)ln["product_name"] ?? "";
            double actual = D(ln["actual_qty"]);
            if (name == "" || actual < 0) return Results.Json(new { ok = false, err = $"盘点明细「{name}」实盘数不能为负" });
            states.TryGetValue(name, out var st);
            double bookQty = st?.Qty ?? 0;
            double unitCost = st != null && st.Qty > 0.000001 ? R2(st.Amount / st.Qty) : 0;
            double diffQty = R2(actual - bookQty);
            double diffAmount = R2(diffQty * unitCost);
            if (diffQty > 0 && unitCost == 0) zeroCost.Add(name);
            if (diffAmount > 0) gain = R2(gain + diffAmount); else loss = R2(loss - diffAmount);
            Exec("UPDATE stocktake_lines SET book_qty=$bq, diff_qty=$dq, unit_cost=$uc, diff_amount=$da, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$bq", bookQty), ("$dq", diffQty), ("$uc", unitCost), ("$da", diffAmount), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", ln["id"]));
            if (Math.Abs(diffQty) > 0.000001)
                Exec("INSERT INTO stock_moves(id,book_id,product_id,product_name,kind,qty,price,mdate,summary,doc_id,doc_no,cost_price,cost_amount,version,updated_at,updated_by,deleted) VALUES($id,$b,'',$p,$k,$q,$pr,$d,$s,$doc,$no,$cp,$ca,$ver,$t,$by,0)",
                    ("$id", Guid.NewGuid().ToString("N")), ("$b", book), ("$p", name), ("$k", diffQty > 0 ? "in" : "out"),
                    ("$q", Math.Abs(diffQty)), ("$pr", unitCost), ("$d", docDate), ("$s", $"盘点单 {docNo} {(diffQty > 0 ? "盘盈" : "盘亏")}"), ("$doc", id), ("$no", docNo),
                    ("$cp", unitCost), ("$ca", Math.Abs(diffAmount)), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]));
            if (st == null) { st = new StockStateSrv(); states[name] = st; }
            st.Qty = actual; st.Amount = R2(st.Amount + diffAmount); // 同商品多行时下一行账面按已调整后数量
            resultLines.Add(new { product_name = name, book_qty = bookQty, actual_qty = actual, diff_qty = diffQty, unit_cost = unitCost, diff_amount = diffAmount });
        }
        string voucherId = "";
        if (genVoucher && (gain > 0 || loss > 0))
        {
            var vl = new List<(string, string, double, double)>();
            if (gain > 0) { vl.Add(("1405", SubjNameSrv(book, "1405", "库存商品"), gain, 0)); vl.Add(("5051", SubjNameSrv(book, "5051", "其他业务收入"), 0, gain)); }
            if (loss > 0) { vl.Add(("5711", SubjNameSrv(book, "5711", "营业外支出"), loss, 0)); vl.Add(("1405", SubjNameSrv(book, "1405", "库存商品"), 0, loss)); }
            voucherId = MakeVoucherSrv(u, book, ym, $"库存盘点 {docNo} 盘盈 {gain:0.00} 盘亏 {loss:0.00}", voucherAudited, vl, docDate);
        }
        Exec("UPDATE stocktakes SET status='audited', checker=$c, voucher_id=$v, gain_amount=$g, loss_amount=$l, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
            ("$c", u["username"]), ("$v", voucherId), ("$g", gain), ("$l", loss), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", id));
        Log((string)u["username"]!, "审核盘点单", $"{docNo} 盘盈 {gain:0.00} 盘亏 {loss:0.00}");
        return Results.Json(new { ok = true, gain_amount = gain, loss_amount = loss, voucher_id = voucherId, lines = resultLines, zero_cost = zeroCost });
    }
    finally { writeLock.Release(); }
});
// 工资试算（不落库）：与同步推送复算同一口径，供客户端预览核对
app.MapPost("/api/payroll/calc", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "payroll", "view") && !Can(u, "payroll", "add")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string book = b.GetValueOrDefault("book_id", ""), ym = b.GetValueOrDefault("ym", ""), name = b.GetValueOrDefault("user_name", "");
    if (book == "" || ym.Length != 7 || name == "") return Results.Json(new { ok = false, err = "缺少账套/月份/员工姓名" });
    double BP(string k) => double.TryParse(b.GetValueOrDefault(k, "0"), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0;
    var setRow = Query("SELECT * FROM payroll_settings WHERE book_id=$b AND deleted=0 ORDER BY version DESC LIMIT 1", ("$b", book));
    double SR(string k, double def) => setRow.Count > 0 && setRow[0][k] != null ? Convert.ToDouble(setRow[0][k]) : def;
    var empRow = Query("SELECT * FROM payroll_employees WHERE book_id=$b AND user_name=$n AND deleted=0 ORDER BY version DESC LIMIT 1", ("$b", book), ("$n", name));
    double ER(string k) => empRow.Count > 0 && empRow[0][k] != null ? Convert.ToDouble(empRow[0][k]) : 0;
    double gross = R2(BP("base") + BP("bonus") + BP("allowance"));
    double socialBase = ER("social_base") > 0 ? ER("social_base") : gross;
    double fundBase = ER("fund_base") > 0 ? ER("fund_base") : gross;
    double penE = R2(socialBase * SR("pension_emp", 8) / 100), medE = R2(socialBase * SR("medical_emp", 2) / 100),
           uneE = R2(socialBase * SR("unemployment_emp", 0.5) / 100), fundE = R2(fundBase * SR("fund_emp", 7) / 100);
    double penC = R2(socialBase * SR("pension_co", 16) / 100), medC = R2(socialBase * SR("medical_co", 6) / 100),
           uneC = R2(socialBase * SR("unemployment_co", 0.5) / 100), fundC = R2(fundBase * SR("fund_co", 7) / 100);
    double personal = R2(penE + medE + uneE + fundE), company = R2(penC + medC + uneC + fundC);
    double special = empRow.Count > 0 ? ER("special_deduction") : BP("special_deduction");
    int startMonth = empRow.Count > 0 ? Math.Clamp((int)ER("tax_start_month"), 1, 12) : 1;
    int months = Math.Max(1, (int.TryParse(ym.Substring(5, 2), out var cm3) ? cm3 : 1) - startMonth + 1);
    var prior = Query("SELECT COALESCE(SUM(CASE WHEN gross>0 THEN gross ELSE base+bonus+allowance END),0) AS g, COALESCE(SUM(special_deduction),0) AS sp, COALESCE(SUM(social),0) AS so, COALESCE(SUM(tax),0) AS tx FROM payroll WHERE book_id=$b AND user_name=$n AND deleted=0 AND substr(ym,1,4)=$y AND ym<$ym",
        ("$b", book), ("$n", name), ("$y", ym.Substring(0, 4)), ("$ym", ym));
    double cumGross = R2(Convert.ToDouble(prior[0]["g"]) + gross);
    double cumTaxable = R2(cumGross - SR("threshold", 5000) * months - (Convert.ToDouble(prior[0]["sp"]) + special) - (Convert.ToDouble(prior[0]["so"]) + personal));
    double cumTax = CumTaxSrv(cumTaxable);
    double monthTax = R2(Math.Max(0, cumTax - Convert.ToDouble(prior[0]["tx"])));
    return Results.Json(new { ok = true, gross, social_base = socialBase, fund_base = fundBase, special_deduction = special, months,
        pension_emp = penE, medical_emp = medE, unemployment_emp = uneE, fund_emp = fundE, personal_total = personal,
        pension_co = penC, medical_co = medC, unemployment_co = uneC, fund_co = fundC, company_total = company,
        company_cost = R2(gross + company), cum_gross = cumGross, cum_taxable = Math.Max(0, cumTaxable), cum_tax = cumTax,
        prior_tax = Convert.ToDouble(prior[0]["tx"]), tax = monthTax, net = R2(gross - personal - monthTax - BP("deduct")) });
});
app.MapPost("/api/payroll/audit", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "payroll", "audit")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string book = b.GetValueOrDefault("book_id", ""), ym = b.GetValueOrDefault("ym", "");
    if (book == "" || ym.Length != 7) return Results.Json(new { ok = false, err = "缺少账套或月份" });
    if (PeriodLocked(book, ym)) return Results.Json(new { ok = false, err = ym + " 已结账锁定，不能审核工资" });
    await writeLock.WaitAsync();
    try
    {
        var rows = Query("SELECT id FROM payroll WHERE book_id=$b AND ym=$y AND deleted=0 AND status<>'audited'", ("$b", book), ("$y", ym));
        foreach (var r in rows)
            Exec("UPDATE payroll SET status='audited', checker=$c, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$c", u["username"]), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", r["id"]));
        Log((string)u["username"]!, "审核工资", $"{ym} {rows.Count} 人");
        return Results.Json(new { ok = true, count = rows.Count });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/payroll/voucher", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "payroll", "edit") && !Can(u, "vouchers", "add")) return Results.Json(Deny());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string book = b.GetValueOrDefault("book_id", ""), ym = b.GetValueOrDefault("ym", "");
    bool audited = b.GetValueOrDefault("audited", "0") == "1";
    if (audited && !Can(u, "vouchers", "audit")) return Results.Json(new { ok = false, err = "无凭证审核权限，不能生成已审核凭证（请选草稿）" });
    if (book == "" || ym.Length != 7) return Results.Json(new { ok = false, err = "缺少账套或月份" });
    if (PeriodLocked(book, ym)) return Results.Json(new { ok = false, err = ym + " 已结账锁定，不能生成工资凭证" });
    await writeLock.WaitAsync();
    try
    {
        var rows = Query("SELECT * FROM payroll WHERE book_id=$b AND ym=$y AND deleted=0 AND COALESCE(voucher_id,'')=''", ("$b", book), ("$y", ym));
        if (rows.Count == 0) return Results.Json(new { ok = false, err = ym + " 无未生成凭证的工资记录（可能已生成过）" });
        double gross = R2(rows.Sum(r => D(r["gross"]) > 0 ? D(r["gross"]) : D(r["base"]) + D(r["bonus"]) + D(r["allowance"])));
        double personal = R2(rows.Sum(r => D(r["social"]))), company = R2(rows.Sum(r => D(r["company_social"])));
        double tax = R2(rows.Sum(r => D(r["tax"]))), net = R2(rows.Sum(r => D(r["net"]))), deduct = R2(rows.Sum(r => D(r["deduct"])));
        double debitTotal = R2(gross + company);
        var vl = new List<(string, string, double, double)> { ("5602", SubjNameSrv(book, "5602", "管理费用"), debitTotal, 0) };
        if (net > 0) vl.Add(("2211", SubjNameSrv(book, "2211", "应付职工薪酬"), 0, net));
        if (R2(personal + company) > 0) vl.Add(("2211", SubjNameSrv(book, "2211", "应付职工薪酬") + "-社保公积金", 0, R2(personal + company)));
        if (tax > 0) vl.Add(("2221", SubjNameSrv(book, "2221", "应交税费") + "-代扣个税", 0, tax));
        if (deduct > 0) vl.Add(("1221", SubjNameSrv(book, "1221", "其他应收款"), 0, deduct));
        string vid = MakeVoucherSrv(u, book, ym, $"{ym} 计提工资及社保公积金（{rows.Count}人，应发 {gross:0.00} 单位社保公积金 {company:0.00}）", audited, vl);
        foreach (var r in rows)
            Exec("UPDATE payroll SET voucher_id=$v, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$v", vid), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", r["id"]));
        Log((string)u["username"]!, "生成工资凭证", $"{ym} {rows.Count} 人 借方 {debitTotal:0.00}");
        return Results.Json(new { ok = true, voucher_id = vid, count = rows.Count, gross, company_social = company, tax, net, debit_total = debitTotal });
    }
    finally { writeLock.Release(); }
});
app.MapGet("/api/payroll/bank-file", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "payroll", "view")) return Results.Json(Deny());
    string book = req.Query["book_id"].FirstOrDefault() ?? "", ym = req.Query["ym"].FirstOrDefault() ?? "";
    var rows = Query("SELECT user_name, bank_name, bank_card, net, status FROM payroll WHERE book_id=$b AND ym=$y AND deleted=0 ORDER BY user_name", ("$b", book), ("$y", ym));
    var ready = rows.Where(r => ((string?)r["bank_card"] ?? "").Trim() != "").Select(r => new { name = r["user_name"], bank_name = r["bank_name"], bank_card = r["bank_card"], amount = R2(D(r["net"])), status = r["status"] }).ToList();
    var missing = rows.Where(r => ((string?)r["bank_card"] ?? "").Trim() == "").Select(r => (string?)r["user_name"] ?? "").ToList();
    return Results.Json(new { ok = true, rows = ready, missing, total = R2(ready.Sum(r => r.amount)) });
});

// ---------- 补功能第6批A：预算执行对比 / 合同到期与逾期提醒（与客户端同口径） ----------
// 预算实际发生取全部未删除凭证分录（科目编码前缀含下级；借方科目取借-贷、贷方科目取贷-借；
// 部门预算只取辅助类别=部门且辅助项=该部门的分录）。month=0 为年度预算，1-12 为月度预算。
app.MapGet("/api/budget/execution", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "budget", "view")) return Results.Json(Deny());
    string book = req.Query["book_id"].FirstOrDefault() ?? "", year = req.Query["year"].FirstOrDefault() ?? DateTime.Now.ToString("yyyy");
    var rows = new List<object>();
    foreach (var b in Query("SELECT * FROM budgets WHERE book_id=$b AND year=$y AND deleted=0 ORDER BY subject_code, dept, month", ("$b", book), ("$y", year)))
    {
        string code = (string?)b["subject_code"] ?? "", dept = (string?)b["dept"] ?? "";
        int month = (int)Convert.ToInt64(b["month"] ?? 0L);
        string from = month == 0 ? year + "-01" : year + "-" + month.ToString("00");
        string to = month == 0 ? year + "-12" : from;
        var dirRow = Query("SELECT direction FROM subjects WHERE book_id=$b AND code=$c AND deleted=0 LIMIT 1", ("$b", book), ("$c", code));
        bool credit = dirRow.Count > 0 && (string?)dirRow[0]["direction"] == "贷";
        var act = Query("SELECT COALESCE(SUM(l.debit),0) AS dr, COALESCE(SUM(l.credit),0) AS cr FROM voucher_lines l JOIN vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND v.ym>=$f AND v.ym<=$t AND l.subject_code LIKE $p AND ($d='' OR (COALESCE(l.aux_category,'')='部门' AND COALESCE(l.aux_item_name,'')=$d))",
            ("$b", book), ("$f", from), ("$t", to), ("$p", code + "%"), ("$d", dept));
        double budget = R2(D(b["amount"])), actual = R2(credit ? D(act[0]["cr"]) - D(act[0]["dr"]) : D(act[0]["dr"]) - D(act[0]["cr"]));
        rows.Add(new
        {
            id = b["id"], year, month, subject_code = code, subject_name = b["subject_name"], dept,
            budget, actual, diff = R2(budget - actual),
            rate = budget > 0 ? Math.Round(actual / budget * 100, 2) : 0,
            warn = !credit && actual > budget + 0.005 ? "超支" : budget > 0 && actual >= budget * 0.9 && actual <= budget + 0.005 ? "接近预算" : credit && actual > budget + 0.005 && budget > 0 ? "超额完成" : ""
        });
    }
    return Results.Json(new { ok = true, book_id = book, year, rows });
});
// 合同提醒：履行中合同 30 天内到期（含已过期未完成）+ 已逾期未收付计划（计划日<今天且已收付<计划额）
app.MapGet("/api/contracts/reminders", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "contract", "view")) return Results.Json(Deny());
    string book = req.Query["book_id"].FirstOrDefault() ?? "";
    string today = DateTime.Now.ToString("yyyy-MM-dd"), limit = DateTime.Now.AddDays(30).ToString("yyyy-MM-dd");
    var expiring = Query("SELECT * FROM contracts WHERE book_id=$b AND deleted=0 AND status='履行中' AND end_date<>'' AND end_date<=$l ORDER BY end_date", ("$b", book), ("$l", limit))
        .Select(c => new
        {
            id = c["id"], contract_no = c["contract_no"], title = c["title"], partner_name = c["partner_name"], kind = c["kind"],
            amount = R2(D(c["amount"])), end_date = c["end_date"],
            days = DateTime.TryParse((string?)c["end_date"], out var ed) ? (int)(ed.Date - DateTime.Now.Date).TotalDays : 0,
            expired = string.CompareOrdinal((string?)c["end_date"] ?? "", today) < 0
        }).ToList();
    var overdue = Query("SELECT p.*, c.contract_no, c.partner_name, c.kind FROM contract_plans p JOIN contracts c ON c.id=p.contract_id WHERE p.book_id=$b AND p.deleted=0 AND c.deleted=0 AND c.status='履行中' AND p.plan_date<$t AND p.paid_amount<p.amount-0.005 ORDER BY p.plan_date", ("$b", book), ("$t", today))
        .Select(p => new
        {
            id = p["id"], contract_id = p["contract_id"], contract_no = p["contract_no"], partner_name = p["partner_name"], kind = p["kind"],
            plan_date = p["plan_date"], amount = R2(D(p["amount"])), paid_amount = R2(D(p["paid_amount"])),
            unpaid = R2(D(p["amount"]) - D(p["paid_amount"])),
            overdue_days = DateTime.TryParse((string?)p["plan_date"], out var pd2) ? (int)(DateTime.Now.Date - pd2.Date).TotalDays : 0
        }).ToList();
    return Results.Json(new { ok = true, book_id = book, today, expiring, overdue });
});


// ---------- 补功能第6批B：费用报销 + 多级审批流（报销/凭证共用引擎） ----------
// 审批链 steps_json：[{approver:员工号, approver_name:姓名, role_label:主管/财务/老板, min_amount:金额阈值}]
// 金额阈值分级：单据金额 >= 该级 min_amount 时该级才参与（如主管0、财务1000、老板10000：
// 800元只到主管，5000元主管→财务，20000元主管→财务→老板）。提交时把适用链快照进实例，
// 之后改设置不影响在途单据。未设置审批流或无适用级时自动通过并留痕（明确提示，不假装有人审过）。
// 审批实例/记录只能由本引擎写（同步推送已拦截）；管理员可代审（记录注明原审批人）。
List<(string approver, string name, string label, double min)> ParseStepsSrv(string json)
{
    var list = new List<(string, string, string, double)>();
    try
    {
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return list;
        foreach (var el in doc.RootElement.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            string G(string k) => el.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
            double min = el.TryGetProperty("min_amount", out var mv) && mv.ValueKind == JsonValueKind.Number ? mv.GetDouble() : 0;
            if (G("approver").Trim() != "") list.Add((G("approver").Trim(), G("approver_name"), G("role_label"), Math.Round(min, 2)));
        }
    }
    catch { }
    return list;
}
string StepsJsonSrv(List<(string approver, string name, string label, double min)> steps) =>
    JsonSerializer.Serialize(steps.Select(x => new { approver = x.approver, approver_name = x.name, role_label = x.label, min_amount = x.min }).ToList());
void AddApprovalRecordSrv(string book, string instanceId, string bizType, string bizId, int stepIndex, string stepLabel, string approver, string action, string comment)
{
    Exec("INSERT INTO approval_records(id,book_id,instance_id,biz_type,biz_id,step_index,step_label,approver,action,comment,acted_at,version,updated_at,updated_by,deleted) VALUES($id,$b,$inst,$bt,$biz,$si,$sl,$ap,$ac,$cm,$at,$ver,$t,$ap,0)",
        ("$id", Guid.NewGuid().ToString("N")), ("$b", book), ("$inst", instanceId), ("$bt", bizType), ("$biz", bizId),
        ("$si", stepIndex), ("$sl", stepLabel), ("$ap", approver), ("$ac", action), ("$cm", comment),
        ("$at", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("$ver", NextSeq()), ("$t", Now()));
}
List<(string approver, string name, string label, double min)> ApplicableStepsSrv(string book, string bizType, double amount)
{
    var flow = Query("SELECT steps_json FROM approval_flows WHERE biz_type=$bt AND enabled=1 AND deleted=0 AND (book_id=$b OR book_id='') ORDER BY CASE WHEN book_id=$b THEN 0 ELSE 1 END, version DESC LIMIT 1",
        ("$bt", bizType), ("$b", book));
    if (flow.Count == 0) return new();
    return ParseStepsSrv((string?)flow[0]["steps_json"] ?? "[]").Where(x => amount + 0.005 >= x.min).ToList();
}
string ApprovalBizNameSrv(string bizType) => bizType == "expense" ? "费用报销" : "凭证";
void ApplyApprovalFinalSrv(Dictionary<string, object?> u, Dictionary<string, object?> inst, bool approved, string comment)
{
    string bizType = (string?)inst["biz_type"] ?? "", bizId = (string?)inst["biz_id"] ?? "";
    if (bizType == "expense")
        Exec("UPDATE expense_claims SET status=$st, reject_reason=$rr, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
            ("$st", approved ? "approved" : "rejected"), ("$rr", approved ? "" : comment),
            ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", bizId));
    else if (approved)
        Exec("UPDATE vouchers SET status='audited', checker=$c, approval_status='approved', version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
            ("$c", u["username"]), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", bizId));
    else
        Exec("UPDATE vouchers SET approval_status='rejected', version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
            ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", bizId));
}
app.MapPost("/api/approval/submit", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string bizType = b.GetValueOrDefault("biz_type", ""), bizId = b.GetValueOrDefault("biz_id", "");
    if ((bizType != "expense" && bizType != "voucher") || bizId == "") return Results.Json(new { ok = false, err = "缺少业务类型或单据" });
    await writeLock.WaitAsync();
    try
    {
        string book = "", title = ""; double amount = 0;
        if (bizType == "expense")
        {
            if (!Can(u, "expense", "add") && !Can(u, "expense", "edit")) return Results.Json(new { ok = false, err = "无费用报销新增/编辑权限" });
            var rows = Query("SELECT * FROM expense_claims WHERE id=$id AND deleted=0", ("$id", bizId));
            if (rows.Count == 0) return Results.Json(new { ok = false, err = "报销单不存在（请先保存并同步）" });
            var c = rows[0]; book = (string?)c["book_id"] ?? "";
            string st = (string?)c["status"] ?? "draft";
            if (st == "pending") return Results.Json(new { ok = false, err = "报销单已在审批中" });
            if (st == "approved") return Results.Json(new { ok = false, err = "报销单已审批通过，请生成凭证" });
            if (st == "vouchered") return Results.Json(new { ok = false, err = "报销单已生成凭证" });
            if (((string?)c["claimant"] ?? "").Trim() == "" || ((string?)c["reason"] ?? "").Trim() == "")
                return Results.Json(new { ok = false, err = "报销人和事由必填" });
            string claimDate = (string?)c["claim_date"] ?? "";
            if (!DateTime.TryParse(claimDate, out _)) return Results.Json(new { ok = false, err = "报销日期格式应为 yyyy-MM-dd" });
            var lines = Query("SELECT * FROM expense_lines WHERE claim_id=$id AND deleted=0 ORDER BY rowid", ("$id", bizId));
            if (lines.Count == 0) return Results.Json(new { ok = false, err = "报销单没有明细行，请先加入明细并保存" });
            foreach (var l in lines)
            {
                if (D(l["amount"]) <= 0) return Results.Json(new { ok = false, err = "明细金额须大于0" });
                string code = (string?)l["subject_code"] ?? "";
                if (Query("SELECT id FROM subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", code)).Count == 0)
                    return Results.Json(new { ok = false, err = $"明细科目 {code} 不在当前账套科目表里，请先在「科目」页维护" });
            }
            amount = R2(lines.Sum(l => D(l["amount"])));
            string payMethod = (string?)c["pay_method"] ?? "银行";
            var (payCode, payName) = payMethod == "现金" ? ("1001", "库存现金") : payMethod == "其他应付" ? ("2241", "其他应付款") : ("1002", "银行存款");
            Exec("UPDATE expense_claims SET total_amount=$ta, pay_subject_code=$pc, pay_subject_name=$pn, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$ta", amount), ("$pc", payCode), ("$pn", SubjNameSrv(book, payCode, payName)),
                ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", bizId));
            title = $"报销单 {(string?)c["claim_no"]} {(string?)c["claimant"]}：{(string?)c["reason"]}";
        }
        else
        {
            if (!Can(u, "vouchers", "add") && !Can(u, "vouchers", "edit")) return Results.Json(new { ok = false, err = "无凭证新增/编辑权限" });
            var rows = Query("SELECT * FROM vouchers WHERE id=$id AND deleted=0", ("$id", bizId));
            if (rows.Count == 0) return Results.Json(new { ok = false, err = "凭证不存在（请先保存并同步）" });
            var v = rows[0]; book = (string?)v["book_id"] ?? "";
            if ((string?)v["status"] == "audited") return Results.Json(new { ok = false, err = "凭证已审核，无需提交审批" });
            if (Convert.ToInt64(v["posted"] ?? 0L) == 1) return Results.Json(new { ok = false, err = "凭证已记账" });
            if ((string?)v.GetValueOrDefault("approval_status") == "pending") return Results.Json(new { ok = false, err = "凭证已在审批中" });
            if (PeriodLocked(book, (string?)v["ym"] ?? "")) return Results.Json(new { ok = false, err = "该期间已结账锁定，不能提交审批" });
            var vlines = LinesOfVoucher(bizId);
            string balErr = LinesBalanceErr(vlines, allowZero: false);
            if (balErr != "") return Results.Json(new { ok = false, err = balErr });
            amount = R2(vlines.Sum(l => l.dr));
            title = $"凭证 {(string?)v["vno"]}：{(string?)v["summary"]}";
        }
        var steps = ApplicableStepsSrv(book, bizType, amount);
        foreach (var step in steps)
            if (Query("SELECT id FROM users WHERE lower(username)=lower($u) AND enabled=1 AND deleted=0", ("$u", step.approver)).Count == 0)
                return Results.Json(new { ok = false, err = $"审批人 {step.approver}（{step.label}）不是启用的员工账号，请在「审批中心」修正审批流设置" });
        string instId = Guid.NewGuid().ToString("N");
        bool auto = steps.Count == 0;
        Exec("INSERT INTO approval_instances(id,book_id,biz_type,biz_id,title,amount,submitter,status,current_step,steps_json,reject_reason,submitted_at,finished_at,version,updated_at,updated_by,deleted) VALUES($id,$b,$bt,$biz,$ti,$amt,$sub,$st,0,$sj,'',$sa,$fa,$ver,$t,$sub,0)",
            ("$id", instId), ("$b", book), ("$bt", bizType), ("$biz", bizId), ("$ti", title), ("$amt", amount),
            ("$sub", u["username"]), ("$st", auto ? "approved" : "pending"), ("$sj", StepsJsonSrv(steps)),
            ("$sa", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("$fa", auto ? DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") : ""),
            ("$ver", NextSeq()), ("$t", Now()));
        AddApprovalRecordSrv(book, instId, bizType, bizId, 0, "", (string)u["username"]!, "submit",
            auto ? "提交审批（未设置审批流或金额未达任何审批级阈值）" : $"提交审批，共 {steps.Count} 级：{string.Join(" → ", steps.Select(x => (x.label == "" ? x.approver : x.label + " " + x.approver)))}");
        var inst = Query("SELECT * FROM approval_instances WHERE id=$id", ("$id", instId))[0];
        if (auto)
        {
            AddApprovalRecordSrv(book, instId, bizType, bizId, 0, "", (string)u["username"]!, "auto_approve", "无适用审批级，自动通过");
            ApplyApprovalFinalSrv(u, inst, true, "");
        }
        else if (bizType == "expense")
            Exec("UPDATE expense_claims SET status='pending', approval_instance_id=$inst, reject_reason='', version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$inst", instId), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", bizId));
        else
            Exec("UPDATE vouchers SET approval_status='pending', approval_instance_id=$inst, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$inst", instId), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", bizId));
        if (auto && bizType == "expense")
            Exec("UPDATE expense_claims SET approval_instance_id=$inst, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$inst", instId), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", bizId));
        if (auto && bizType == "voucher")
            Exec("UPDATE vouchers SET approval_instance_id=$inst, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$inst", instId), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", bizId));
        Log((string)u["username"]!, "提交审批", $"{ApprovalBizNameSrv(bizType)} {title} 金额 {amount:0.00} {(auto ? "自动通过" : steps.Count + "级")}");
        return Results.Json(new
        {
            ok = true, instance_id = instId, amount, auto_approved = auto, total_steps = steps.Count,
            current_approver = auto ? "" : steps[0].approver, current_label = auto ? "" : steps[0].label,
            chain = string.Join(" → ", steps.Select(x => (x.label == "" ? "" : x.label + " ") + x.approver + (x.min > 0 ? $"（≥{x.min:0.00}）" : "")))
        });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/approval/act", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string instId = b.GetValueOrDefault("instance_id", ""), action = b.GetValueOrDefault("action", ""), comment = b.GetValueOrDefault("comment", "").Trim();
    if (instId == "" || (action != "approve" && action != "reject" && action != "cancel"))
        return Results.Json(new { ok = false, err = "缺少审批实例或动作不合法" });
    if (action == "reject" && comment == "") return Results.Json(new { ok = false, err = "驳回必须填写驳回原因" });
    await writeLock.WaitAsync();
    try
    {
        var rows = Query("SELECT * FROM approval_instances WHERE id=$id AND deleted=0", ("$id", instId));
        if (rows.Count == 0) return Results.Json(new { ok = false, err = "审批实例不存在" });
        var inst = rows[0];
        if ((string?)inst["status"] != "pending") return Results.Json(new { ok = false, err = "该单据已审批结束（" + inst["status"] + "），不能重复审批" });
        string book = (string?)inst["book_id"] ?? "", bizType = (string?)inst["biz_type"] ?? "", bizId = (string?)inst["biz_id"] ?? "";
        var steps = ParseStepsSrv((string?)inst["steps_json"] ?? "[]");
        int cur = (int)Convert.ToInt64(inst["current_step"] ?? 0L);
        if (action == "cancel")
        {
            if (!string.Equals((string?)inst["submitter"], (string?)u["username"], StringComparison.OrdinalIgnoreCase) && (string?)u["role_id"] != "role-admin")
                return Results.Json(new { ok = false, err = "只有提交人或管理员可撤回审批" });
            Exec("UPDATE approval_instances SET status='cancelled', finished_at=$fa, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$fa", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", instId));
            if (bizType == "expense")
                Exec("UPDATE expense_claims SET status='draft', version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                    ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", bizId));
            else
                Exec("UPDATE vouchers SET approval_status='', version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                    ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", bizId));
            AddApprovalRecordSrv(book, instId, bizType, bizId, cur, cur < steps.Count ? steps[cur].label : "", (string)u["username"]!, "cancel", comment == "" ? "撤回审批" : comment);
            Log((string)u["username"]!, "撤回审批", (string?)inst["title"] ?? "");
            return Results.Json(new { ok = true, status = "cancelled", finished = true });
        }
        if (cur < 0 || cur >= steps.Count) return Results.Json(new { ok = false, err = "审批链状态异常，请联系管理员" });
        var step = steps[cur];
        bool isApprover = string.Equals(step.approver, (string?)u["username"], StringComparison.OrdinalIgnoreCase);
        bool isAdmin = (string?)u["role_id"] == "role-admin";
        if (!isApprover && !isAdmin)
            return Results.Json(new { ok = false, err = $"当前级审批人是 {step.approver}（{step.label}），您不是当前审批人" });
        string note = comment;
        if (!isApprover && isAdmin) note = $"[管理员代审，原审批人 {step.approver}]" + (comment == "" ? "" : " " + comment);
        if (action == "reject")
        {
            Exec("UPDATE approval_instances SET status='rejected', reject_reason=$rr, finished_at=$fa, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$rr", comment), ("$fa", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")),
                ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", instId));
            AddApprovalRecordSrv(book, instId, bizType, bizId, cur, step.label, (string)u["username"]!, "reject", note);
            ApplyApprovalFinalSrv(u, inst, false, comment);
            Log((string)u["username"]!, "审批驳回", $"{inst["title"]} 原因：{comment}");
            return Results.Json(new { ok = true, status = "rejected", finished = true, step = cur + 1, total_steps = steps.Count });
        }
        AddApprovalRecordSrv(book, instId, bizType, bizId, cur, step.label, (string)u["username"]!, "approve", note == "" ? "同意" : note);
        if (cur + 1 < steps.Count)
        {
            Exec("UPDATE approval_instances SET current_step=$cs, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
                ("$cs", cur + 1), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", instId));
            Log((string)u["username"]!, "审批通过一级", $"{inst["title"]} 第{cur + 1}/{steps.Count}级，下一级 {steps[cur + 1].approver}");
            return Results.Json(new { ok = true, status = "pending", finished = false, step = cur + 1, total_steps = steps.Count, current_approver = steps[cur + 1].approver, current_label = steps[cur + 1].label });
        }
        Exec("UPDATE approval_instances SET status='approved', current_step=$cs, finished_at=$fa, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
            ("$cs", steps.Count), ("$fa", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")),
            ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", instId));
        ApplyApprovalFinalSrv(u, inst, true, "");
        Log((string)u["username"]!, "审批全部通过", $"{inst["title"]} {(bizType == "voucher" ? "凭证已自动审核" : "报销单已通过，可生成凭证")}");
        return Results.Json(new { ok = true, status = "approved", finished = true, step = steps.Count, total_steps = steps.Count });
    }
    finally { writeLock.Release(); }
});
app.MapPost("/api/expense/voucher", async (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "expense", "edit") && !Can(u, "vouchers", "add")) return Results.Json(new { ok = false, err = "无生成凭证权限（需报销编辑或凭证新增）" });
    var b = await req.ReadFromJsonAsync<Dictionary<string, string>>() ?? new();
    string id = b.GetValueOrDefault("id", "");
    bool audited = b.GetValueOrDefault("audited", "0") == "1";
    if (audited && !Can(u, "vouchers", "audit")) return Results.Json(new { ok = false, err = "无凭证审核权限，不能生成已审核凭证（请选草稿）" });
    await writeLock.WaitAsync();
    try
    {
        var rows = Query("SELECT * FROM expense_claims WHERE id=$id AND deleted=0", ("$id", id));
        if (rows.Count == 0) return Results.Json(new { ok = false, err = "报销单不存在" });
        var c = rows[0]; string book = (string?)c["book_id"] ?? "";
        if ((string?)c["status"] == "vouchered") return Results.Json(new { ok = false, err = "报销单已生成凭证 " + c["voucher_no"] + "，不能重复生成" });
        if ((string?)c["status"] != "approved") return Results.Json(new { ok = false, err = "只有审批通过的报销单才能生成凭证（当前状态 " + c["status"] + "）" });
        string claimDate = (string?)c["claim_date"] ?? DateTime.Now.ToString("yyyy-MM-dd");
        string ym = claimDate.Length >= 7 ? claimDate[..7] : DateTime.Now.ToString("yyyy-MM");
        if (PeriodLocked(book, ym)) return Results.Json(new { ok = false, err = ym + " 已结账锁定，不能生成报销凭证（请改报销日期到未结账期间后重新审批，或反结账）" });
        var lines = Query("SELECT * FROM expense_lines WHERE claim_id=$id AND deleted=0 ORDER BY rowid", ("$id", id));
        if (lines.Count == 0) return Results.Json(new { ok = false, err = "报销单没有明细行" });
        double total = R2(lines.Sum(l => D(l["amount"])));
        string dept = (string?)c["dept"] ?? "";
        string summary = $"费用报销 {(string?)c["claim_no"]} {(string?)c["claimant"]}：{(string?)c["reason"]}";
        var vl = lines.Select(l => ((string?)l["subject_code"] ?? "", (string?)l["subject_name"] ?? "", R2(D(l["amount"])), 0d,
            ((string?)l["summary"] ?? "") == "" ? summary : (string)l["summary"]!,
            dept == "" ? "" : "部门", "", dept, 0d)).ToList();
        string payCode = (string?)c["pay_subject_code"] is { Length: > 0 } pc ? pc : "1002";
        string payName = (string?)c["pay_subject_name"] is { Length: > 0 } pn ? pn : SubjNameSrv(book, payCode, "银行存款");
        vl.Add((payCode, payName, 0d, total, summary, "", "", "", 0d));
        string balErr = LinesBalanceErr(vl, allowZero: false);
        if (balErr != "") return Results.Json(new { ok = false, err = balErr });
        var (vid, vno) = CreateVoucherSrv(u, book, claimDate, summary, audited ? "audited" : "draft", vl);
        Exec("UPDATE expense_claims SET status='vouchered', voucher_id=$vid, voucher_no=$vno, total_amount=$ta, version=$ver, updated_at=$t, updated_by=$by WHERE id=$id",
            ("$vid", vid), ("$vno", vno), ("$ta", total), ("$ver", NextSeq()), ("$t", Now()), ("$by", u["username"]), ("$id", id));
        Log((string)u["username"]!, "报销生成凭证", $"{c["claim_no"]} -> {vno} 借费用 {total:0.00} 贷{payCode}{payName}");
        return Results.Json(new { ok = true, voucher_id = vid, voucher_no = vno, total, debit_total = total, credit_total = total, pay_subject_code = payCode, pay_subject_name = payName, audited });
    }
    finally { writeLock.Release(); }
});
app.MapGet("/api/approval/pending", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "approval", "view") && !Can(u, "expense", "view") && !Can(u, "vouchers", "view")) return Results.Json(Deny());
    string book = req.Query["book_id"].FirstOrDefault() ?? "";
    bool isAdmin = (string?)u["role_id"] == "role-admin";
    var rows = new List<object>(); int mine = 0;
    foreach (var inst in Query("SELECT * FROM approval_instances WHERE status='pending' AND deleted=0 AND ($b='' OR book_id=$b) ORDER BY submitted_at", ("$b", book)))
    {
        var steps = ParseStepsSrv((string?)inst["steps_json"] ?? "[]");
        int cur = (int)Convert.ToInt64(inst["current_step"] ?? 0L);
        string approver = cur >= 0 && cur < steps.Count ? steps[cur].approver : "";
        string label = cur >= 0 && cur < steps.Count ? steps[cur].label : "";
        bool isMine = string.Equals(approver, (string?)u["username"], StringComparison.OrdinalIgnoreCase);
        if (isMine) mine++;
        if (!isMine && !isAdmin) continue;
        rows.Add(new
        {
            instance_id = inst["id"], book_id = inst["book_id"], biz_type = inst["biz_type"], biz_id = inst["biz_id"],
            title = inst["title"], amount = R2(D(inst["amount"])), submitter = inst["submitter"],
            step = cur + 1, total_steps = steps.Count, current_approver = approver, current_label = label,
            mine = isMine, submitted_at = inst["submitted_at"],
            chain = string.Join(" → ", steps.Select(x => (x.label == "" ? "" : x.label + " ") + x.approver))
        });
    }
    return Results.Json(new { ok = true, mine_count = mine, rows });
});
app.MapGet("/api/approval/records", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "approval", "view") && !Can(u, "expense", "view") && !Can(u, "vouchers", "view")) return Results.Json(Deny());
    string instId = req.Query["instance_id"].FirstOrDefault() ?? "", bizId = req.Query["biz_id"].FirstOrDefault() ?? "";
    var rows = Query("SELECT * FROM approval_records WHERE deleted=0 AND ($i='' OR instance_id=$i) AND ($z='' OR biz_id=$z) ORDER BY acted_at, version", ("$i", instId), ("$z", bizId))
        .Select(r => new
        {
            id = r["id"], instance_id = r["instance_id"], biz_type = r["biz_type"], biz_id = r["biz_id"],
            step = Convert.ToInt64(r["step_index"] ?? 0L) + 1, step_label = r["step_label"], approver = r["approver"],
            action = r["action"], comment = r["comment"], acted_at = r["acted_at"]
        }).ToList();
    return Results.Json(new { ok = true, rows });
});
app.MapGet("/api/expense/list", (HttpRequest req) =>
{
    var u = Auth(req); if (u == null) return Results.Json(NeedLogin());
    if (!Can(u, "expense", "view")) return Results.Json(Deny());
    string book = req.Query["book_id"].FirstOrDefault() ?? "", status = req.Query["status"].FirstOrDefault() ?? "";
    var rows = Query("SELECT * FROM expense_claims WHERE deleted=0 AND ($b='' OR book_id=$b) AND ($s='' OR status=$s) ORDER BY claim_date DESC, claim_no DESC", ("$b", book), ("$s", status))
        .Select(c => new
        {
            id = c["id"], book_id = c["book_id"], claim_no = c["claim_no"], claimant = c["claimant"], claim_date = c["claim_date"],
            reason = c["reason"], dept = c["dept"], pay_method = c["pay_method"], pay_subject_code = c["pay_subject_code"],
            total_amount = R2(D(c["total_amount"])), status = c["status"], voucher_no = c["voucher_no"], reject_reason = c["reject_reason"]
        }).ToList();
    return Results.Json(new { ok = true, rows });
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
sealed class StockStateSrv { public double Qty; public double Amount; public List<(double qty, double price)> Layers = new(); public string Unit = ""; }
