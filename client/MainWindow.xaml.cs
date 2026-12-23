using System.Data;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Imaging;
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
    List<object> _voucherRowObjs = new(); // 与凭证表格行对应的行对象（多选映射 id 用）
    List<string> _templateIds = new();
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
    readonly List<(TextBox code, TextBox dr, TextBox cr, TextBox aux, TextBox qty)> _extraLines = new();
    string _ledgerType = "general"; // 补功能第2批：当前账簿类型 general/detail/multi/qty/chrono
    List<string> _customTemplateIds = new(); DataTable? _customDesignDt; // 补功能第3批：自定义报表设计器
    // 补功能第4批：税务+往来（表格行对象映射 id 多选用；税务页查看类型与账套设置分开，保存才写账套）
    List<string> _arapIds = new(), _invIds = new(), _settleRecIds = new(), _settleRecBatches = new();
    List<object> _arapRowObjs = new(), _invRowObjs = new();
    string _taxViewType = "", _taxBookId = "";
    List<string> _assetIds = new(), _auxIds = new();
    // 补功能第5批：库存单据/盘点/工资细化状态（表格行映射 id、当前单据明细、盘点明细表）
    List<string> _stockDocIds = new(), _stocktakeIds = new(), _payEmpIds = new(), _payrollIds = new();
    // 补功能第6批A：预算/合同状态（表格行映射 id、选中合同、刷新防重入）
    List<string> _budgetIds = new(), _contractIds = new(), _expireIds = new(), _planIds = new(), _overduePlanIds = new();
    string _selContractId = "", _budgetUiBook = ""; bool _bcRefreshing;
    // 补功能第6批B：费用报销/审批流状态（表格行映射 id、选中报销单/审批实例、报销明细草稿行）
    List<string> _expenseIds = new(), _approvalIds = new(), _approvalBizIds = new();
    string _selExpenseId = "", _selApprovalId = "", _expenseUiBook = ""; bool _eaRefreshing;
    readonly List<(string code, string name, double amount, string summary)> _expenseDraftLines = new();
    List<object> _payrollRowObjs = new();
    readonly List<(string name, string unit, double qty, double price)> _stockDraftLines = new();
    DataTable? _stocktakeDt; string _stockUiBook = "", _payUiBook = ""; bool _payEmpWired;
    DispatcherTimer? _chatTimer;
    string _chatSince = "";
    List<string> _chatFileIds = new();
    // v0.4.5 权限开关全套：管理员全开；旧员工无 permset:v2 标记默认全开不锁人；设过开关以勾选为准。
    bool Can(string module, string action) => _isAdmin || _perms.Contains(module + ":" + action) || (module != "users" && !_perms.Contains("permset:v2")); // 员工管理不走旧员工默认全开，防提权
    // v0.4.5：离线（本地缓存）登录后管理员操作先自动重连服务器（本机 127.0.0.1 优先兜底），
    // 用登录页保留的账号密码静默重新登录拿令牌；连不上返回原因，调用方走本地保存+排队同步，不再以「需联网」拦截。
    async Task<(bool ok, string reason)> EnsureOnlineAsync()
    {
        if (!string.IsNullOrEmpty(_token)) return (true, "");
        string pw = "";
        try { pw = Pw(); } catch { }
        if (_user == "" || pw == "") return (false, "当前是离线登录且登录密码未保留");
        var candidates = new List<string>();
        foreach (var c in new[] { _server, ServerBox.Text.Trim().TrimEnd('/'), "http://127.0.0.1:8866" })
            if (c != "" && !candidates.Contains(c)) candidates.Add(c);
        string lastErr = "";
        foreach (var srv in candidates)
        {
            try
            {
                using var cts = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(6));
                var resp = await _http.PostAsJsonAsync(srv + "/api/login", new { username = _user, password = pw }, cts.Token);
                var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
                if (!doc.GetProperty("ok").GetBoolean()) { lastErr = doc.TryGetProperty("err", out var e0) ? e0.GetString() ?? "服务器拒绝登录" : "服务器拒绝登录"; continue; }
                _server = srv;
                _token = doc.GetProperty("token").GetString() ?? "";
                _userId = doc.GetProperty("user").GetProperty("id").GetString()!;
                _isAdmin = doc.GetProperty("user").GetProperty("role_id").GetString() == "role-admin";
                _perms.Clear();
                if (doc.TryGetProperty("perms", out var pm))
                    foreach (var pe in pm.EnumerateArray())
                        _perms.Add(pe.GetProperty("module").GetString() + ":" + pe.GetProperty("action").GetString());
                ExecLocal("INSERT INTO meta(k,v) VALUES('server',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", _server));
                return (true, "");
            }
            catch (Exception ex) { lastErr = ex.Message; }
        }
        return (false, $"连不上服务器（已试 {string.Join("、", candidates)}）：{lastErr}");
    }
    // v0.4.5：把员工与专属权限写进本地缓存（列表立即显示、离线可登录、开关立即生效）
    void SaveUserLocal(string id, string username, string name, string passHash, string roleId, List<(string m, string a)> perms)
    {
        ExecLocal("INSERT INTO cache_users(id,username,name,pass_hash,role_id,enabled,version,deleted) VALUES($id,$un,$n,$h,$r,1,1,0) ON CONFLICT(id) DO UPDATE SET username=$un,name=$n,pass_hash=$h,role_id=$r,enabled=1,deleted=0",
            ("$id", id), ("$un", username), ("$n", name), ("$h", passHash), ("$r", roleId));
        SavePermsLocal(id, perms);
    }
    void SavePermsLocal(string userId, List<(string m, string a)> perms)
    {
        ExecLocal("DELETE FROM cache_user_perms WHERE user_id=$u", ("$u", userId));
        foreach (var (m, a) in perms)
            ExecLocal("INSERT INTO cache_user_perms(user_id,module,action) VALUES($u,$m,$a)", ("$u", userId), ("$m", m), ("$a", a));
    }
    static string PermsJson(List<(string m, string a)> perms) =>
        JsonSerializer.Serialize(perms.Select(p => new { Module = p.m, Action = p.a }).ToList());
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
        foreach (var cb in new[] { LedgerFromBox, LedgerToBox, ReportFromBox, ReportToBox, TaxFromBox, TaxToBox })
        {
            for (int i = -24; i <= 12; i++) cb.Items.Add(DateTime.Now.AddMonths(i).ToString("yyyy-MM"));
            cb.Text = _curMonth;
        }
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
        CREATE TABLE IF NOT EXISTS cache_voucher_templates(id TEXT PRIMARY KEY, book_id TEXT, name TEXT, summary TEXT, lines_json TEXT, maker TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_report_templates(id TEXT PRIMARY KEY, book_id TEXT, name TEXT, rows_json TEXT, maker TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_cashflow_adjustments(id TEXT PRIMARY KEY, book_id TEXT, period_key TEXT, line_key TEXT, amount REAL, maker TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_tax_adjustments(id TEXT PRIMARY KEY, book_id TEXT, period_key TEXT, line_key TEXT, amount REAL, maker TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_stock_docs(id TEXT PRIMARY KEY, book_id TEXT, doc_no TEXT, doc_type TEXT, doc_date TEXT, partner_name TEXT, status TEXT, summary TEXT, maker TEXT, checker TEXT, voucher_id TEXT, amount_total REAL, cost_total REAL, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_stock_doc_lines(id TEXT PRIMARY KEY, book_id TEXT, doc_id TEXT, product_name TEXT, unit TEXT, qty REAL, price REAL, amount REAL, cost_price REAL, cost_amount REAL, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_stocktakes(id TEXT PRIMARY KEY, book_id TEXT, doc_no TEXT, doc_date TEXT, status TEXT, summary TEXT, maker TEXT, checker TEXT, voucher_id TEXT, gain_amount REAL, loss_amount REAL, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_stocktake_lines(id TEXT PRIMARY KEY, book_id TEXT, stocktake_id TEXT, product_name TEXT, unit TEXT, book_qty REAL, actual_qty REAL, diff_qty REAL, unit_cost REAL, diff_amount REAL, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_stock_settings(id TEXT PRIMARY KEY, book_id TEXT, cost_method TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_payroll_settings(id TEXT PRIMARY KEY, book_id TEXT, threshold REAL, pension_emp REAL, pension_co REAL, medical_emp REAL, medical_co REAL, unemployment_emp REAL, unemployment_co REAL, fund_emp REAL, fund_co REAL, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_payroll_employees(id TEXT PRIMARY KEY, book_id TEXT, user_name TEXT, bank_name TEXT, bank_card TEXT, special_deduction REAL, social_base REAL, fund_base REAL, tax_start_month INTEGER, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_budgets(id TEXT PRIMARY KEY, book_id TEXT, year TEXT, month INTEGER, subject_code TEXT, subject_name TEXT, dept TEXT, amount REAL, summary TEXT, maker TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_contracts(id TEXT PRIMARY KEY, book_id TEXT, contract_no TEXT, title TEXT, partner_name TEXT, kind TEXT, amount REAL, sign_date TEXT, end_date TEXT, status TEXT, summary TEXT, maker TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_contract_plans(id TEXT PRIMARY KEY, book_id TEXT, contract_id TEXT, plan_date TEXT, amount REAL, paid_amount REAL, paid_date TEXT, method TEXT, summary TEXT, maker TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_expense_claims(id TEXT PRIMARY KEY, book_id TEXT, claim_no TEXT, claimant TEXT, claim_date TEXT, reason TEXT, dept TEXT, pay_method TEXT, pay_subject_code TEXT, pay_subject_name TEXT, total_amount REAL, status TEXT, attachment_note TEXT, maker TEXT, voucher_id TEXT, voucher_no TEXT, approval_instance_id TEXT, reject_reason TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_expense_lines(id TEXT PRIMARY KEY, book_id TEXT, claim_id TEXT, subject_code TEXT, subject_name TEXT, amount REAL, summary TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_approval_flows(id TEXT PRIMARY KEY, book_id TEXT, biz_type TEXT, name TEXT, steps_json TEXT, enabled INTEGER, maker TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_approval_instances(id TEXT PRIMARY KEY, book_id TEXT, biz_type TEXT, biz_id TEXT, title TEXT, amount REAL, submitter TEXT, status TEXT, current_step INTEGER, steps_json TEXT, reject_reason TEXT, submitted_at TEXT, finished_at TEXT, version INTEGER, deleted INTEGER);
        CREATE TABLE IF NOT EXISTS cache_approval_records(id TEXT PRIMARY KEY, book_id TEXT, instance_id TEXT, biz_type TEXT, biz_id TEXT, step_index INTEGER, step_label TEXT, approver TEXT, action TEXT, comment TEXT, acted_at TEXT, version INTEGER, deleted INTEGER);
        """);
        // 补功能第6批B：凭证审批状态列（旧本地库自动补列）
        foreach (var (col, def) in new[] { ("approval_status", "TEXT DEFAULT ''"), ("approval_instance_id", "TEXT DEFAULT ''") })
            if (QueryLocal($"SELECT name FROM pragma_table_info('cache_vouchers') WHERE name='{col}'").Count == 0)
                ExecLocal($"ALTER TABLE cache_vouchers ADD COLUMN {col} {def}");
        // 补功能第5批：安全库存/流水单据关联与成本/工资细化列（旧本地库自动补列）
        if (QueryLocal("SELECT name FROM pragma_table_info('cache_products') WHERE name='safety_stock'").Count == 0)
            ExecLocal("ALTER TABLE cache_products ADD COLUMN safety_stock REAL DEFAULT 0");
        foreach (var (col, def) in new[] { ("doc_id", "TEXT DEFAULT ''"), ("doc_no", "TEXT DEFAULT ''"), ("cost_price", "REAL DEFAULT 0"), ("cost_amount", "REAL DEFAULT 0") })
            if (QueryLocal($"SELECT name FROM pragma_table_info('cache_stock') WHERE name='{col}'").Count == 0)
                ExecLocal($"ALTER TABLE cache_stock ADD COLUMN {col} {def}");
        foreach (var (col, def) in new[] { ("allowance", "REAL DEFAULT 0"), ("gross", "REAL DEFAULT 0"), ("special_deduction", "REAL DEFAULT 0"),
            ("pension_emp", "REAL DEFAULT 0"), ("medical_emp", "REAL DEFAULT 0"), ("unemployment_emp", "REAL DEFAULT 0"), ("fund_emp", "REAL DEFAULT 0"),
            ("pension_co", "REAL DEFAULT 0"), ("medical_co", "REAL DEFAULT 0"), ("unemployment_co", "REAL DEFAULT 0"), ("fund_co", "REAL DEFAULT 0"),
            ("company_social", "REAL DEFAULT 0"), ("company_cost", "REAL DEFAULT 0"), ("cum_gross", "REAL DEFAULT 0"), ("cum_taxable", "REAL DEFAULT 0"),
            ("cum_tax", "REAL DEFAULT 0"), ("bank_name", "TEXT DEFAULT ''"), ("bank_card", "TEXT DEFAULT ''"), ("auto_calc", "INTEGER DEFAULT 0"),
            ("voucher_id", "TEXT DEFAULT ''"), ("checker", "TEXT DEFAULT ''") })
            if (QueryLocal($"SELECT name FROM pragma_table_info('cache_payroll') WHERE name='{col}'").Count == 0)
                ExecLocal($"ALTER TABLE cache_payroll ADD COLUMN {col} {def}");
        // 补功能第4批：纳税人类型/发票勾选/核销批次反核销列（旧本地库自动补列，旧数据默认小规模/未勾选兼容）
        if (QueryLocal("SELECT name FROM pragma_table_info('cache_books') WHERE name='taxpayer_type'").Count == 0)
            ExecLocal("ALTER TABLE cache_books ADD COLUMN taxpayer_type TEXT DEFAULT '小规模纳税人'");
        foreach (var (col, def) in new[] { ("check_status", "TEXT DEFAULT '未勾选'"), ("check_period", "TEXT DEFAULT ''"), ("checked_by", "TEXT DEFAULT ''") })
            if (QueryLocal($"SELECT name FROM pragma_table_info('cache_invoices') WHERE name='{col}'").Count == 0)
                ExecLocal($"ALTER TABLE cache_invoices ADD COLUMN {col} {def}");
        foreach (var (col, def) in new[] { ("batch_id", "TEXT DEFAULT ''"), ("created_by", "TEXT DEFAULT ''"), ("reversed", "INTEGER DEFAULT 0"), ("reversed_by", "TEXT DEFAULT ''"), ("reversed_at", "TEXT DEFAULT ''") })
            if (QueryLocal($"SELECT name FROM pragma_table_info('cache_settle') WHERE name='{col}'").Count == 0)
                ExecLocal($"ALTER TABLE cache_settle ADD COLUMN {col} {def}");
        if (QueryLocal("SELECT name FROM pragma_table_info('cache_subjects') WHERE name='opening'").Count == 0)
            ExecLocal("ALTER TABLE cache_subjects ADD COLUMN opening REAL DEFAULT 0");
        if (QueryLocal("SELECT name FROM pragma_table_info('cache_subjects') WHERE name='aux_category'").Count == 0)
            ExecLocal("ALTER TABLE cache_subjects ADD COLUMN aux_category TEXT DEFAULT ''");
        foreach (var col in new[] { "aux_category", "aux_item_id", "aux_item_name" })
            if (QueryLocal($"SELECT name FROM pragma_table_info('cache_lines') WHERE name='{col}'").Count == 0)
                ExecLocal($"ALTER TABLE cache_lines ADD COLUMN {col} TEXT DEFAULT ''");
        // 补功能第2批：数量金额账列（旧本地库自动补列，旧数据默认0/空兼容）
        foreach (var (col, def) in new[] { ("qty_enabled", "INTEGER DEFAULT 0"), ("unit", "TEXT DEFAULT ''"), ("opening_qty", "REAL DEFAULT 0"), ("opening_price", "REAL DEFAULT 0") })
            if (QueryLocal($"SELECT name FROM pragma_table_info('cache_subjects') WHERE name='{col}'").Count == 0)
                ExecLocal($"ALTER TABLE cache_subjects ADD COLUMN {col} {def}");
        if (QueryLocal("SELECT name FROM pragma_table_info('cache_lines') WHERE name='quantity'").Count == 0)
            ExecLocal("ALTER TABLE cache_lines ADD COLUMN quantity REAL DEFAULT 0");
        // 补功能第1批：凭证记账/冲销标记列（旧本地库自动补列）
        foreach (var (col, def) in new[] { ("posted", "INTEGER DEFAULT 0"), ("posted_by", "TEXT DEFAULT ''"), ("posted_at", "TEXT DEFAULT ''"), ("reversed", "INTEGER DEFAULT 0"), ("reversal_of", "TEXT DEFAULT ''"), ("reversed_by_voucher", "TEXT DEFAULT ''") })
            if (QueryLocal($"SELECT name FROM pragma_table_info('cache_vouchers') WHERE name='{col}'").Count == 0)
                ExecLocal($"ALTER TABLE cache_vouchers ADD COLUMN {col} {def}");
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
        Upsert("users", "cache_users"); Upsert("books", "cache_books"); Upsert("subjects", "cache_subjects"); Upsert("vouchers", "cache_vouchers"); Upsert("ar_ap_docs", "cache_arap"); Upsert("settlements", "cache_settle"); Upsert("invoices", "cache_invoices"); Upsert("products", "cache_products"); Upsert("stock_moves", "cache_stock"); Upsert("payroll", "cache_payroll"); Upsert("periods", "cache_periods"); Upsert("fixed_assets", "cache_assets"); Upsert("asset_depr", "cache_asset_depr"); Upsert("bank_statements", "cache_bank_stmt"); Upsert("aux_items", "cache_aux_items"); Upsert("voucher_templates", "cache_voucher_templates"); Upsert("report_templates", "cache_report_templates"); Upsert("cashflow_adjustments", "cache_cashflow_adjustments"); Upsert("tax_adjustments", "cache_tax_adjustments"); Upsert("stock_docs", "cache_stock_docs"); Upsert("stock_doc_lines", "cache_stock_doc_lines"); Upsert("stocktakes", "cache_stocktakes"); Upsert("stocktake_lines", "cache_stocktake_lines"); Upsert("stock_settings", "cache_stock_settings"); Upsert("payroll_settings", "cache_payroll_settings"); Upsert("payroll_employees", "cache_payroll_employees"); Upsert("budgets", "cache_budgets"); Upsert("contracts", "cache_contracts"); Upsert("contract_plans", "cache_contract_plans"); Upsert("expense_claims", "cache_expense_claims"); Upsert("expense_lines", "cache_expense_lines"); Upsert("approval_flows", "cache_approval_flows"); Upsert("approval_instances", "cache_approval_instances"); Upsert("approval_records", "cache_approval_records");
        if (data.TryGetProperty("user_perms", out var ups))
        {
            // v0.4.5：离线新建/改权限还没同步成功的员工，拉取不能把本地专属权限冲掉
            var pendingPerms = QueryLocal("SELECT user_id, module, action FROM cache_user_perms WHERE user_id IN (SELECT id FROM cache_users)").ToList();
            var pendingIds = QueryLocal("SELECT payload FROM outbox").Select(r => (string?)r["payload"] ?? "")
                .Where(p => p.Contains("\"users\"")).ToList();
            ExecLocal("DELETE FROM cache_user_perms");
            foreach (var up in ups.EnumerateArray())
                ExecLocal("INSERT INTO cache_user_perms(user_id,module,action) VALUES($u,$m,$a)",
                    ("$u", up.GetProperty("user_id").GetString()), ("$m", up.GetProperty("module").GetString()), ("$a", up.GetProperty("action").GetString()));
            if (pendingIds.Count > 0)
                foreach (var pp in pendingPerms)
                {
                    string uid = (string)pp["user_id"]!;
                    if (!pendingIds.Any(p => p.Contains(uid))) continue;
                    if (QueryLocal("SELECT 1 FROM cache_user_perms WHERE user_id=$u AND module=$m AND action=$a", ("$u", uid), ("$m", pp["module"]), ("$a", pp["action"])).Count == 0)
                        ExecLocal("INSERT INTO cache_user_perms(user_id,module,action) VALUES($u,$m,$a)", ("$u", uid), ("$m", pp["module"]), ("$a", pp["action"]));
                }
        }
        if (data.TryGetProperty("voucher_lines", out var lines))
        {
            ExecLocal("DELETE FROM cache_lines");
            foreach (var ln in lines.EnumerateArray())
                ExecLocal("INSERT INTO cache_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,aux_category,aux_item_id,aux_item_name,quantity) VALUES($id,$v,$c,$n,$d,$cr,$s,$ac,$ai,$an,$q)",
                    ("$id", ln.GetProperty("id").GetString()), ("$v", ln.GetProperty("voucher_id").GetString()),
                    ("$c", ln.GetProperty("subject_code").GetString()), ("$n", ln.GetProperty("subject_name").GetString()),
                    ("$d", ln.GetProperty("debit").GetDouble()), ("$cr", ln.GetProperty("credit").GetDouble()), ("$s", ln.GetProperty("summary").GetString()),
                    ("$ac", ln.TryGetProperty("aux_category", out var ac) && ac.ValueKind == JsonValueKind.String ? ac.GetString() : ""),
                    ("$ai", ln.TryGetProperty("aux_item_id", out var ai) && ai.ValueKind == JsonValueKind.String ? ai.GetString() : ""),
                    ("$an", ln.TryGetProperty("aux_item_name", out var an) && an.ValueKind == JsonValueKind.String ? an.GetString() : ""),
                    ("$q", ln.TryGetProperty("quantity", out var qv) && qv.ValueKind == JsonValueKind.Number ? qv.GetDouble() : 0));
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
        var books = QueryLocal("SELECT id, company, tax_no, start_ym, standard, enabled, COALESCE(taxpayer_type,'小规模纳税人') AS taxpayer_type FROM cache_books WHERE deleted=0 ORDER BY company");
        _loadingCombo = true;
        BookCombo.Items.Clear();
        foreach (var b in books) BookCombo.Items.Add(new ComboBoxItem { Content = (string?)b["company"] ?? "", Tag = (string)b["id"]! });
        string cur = CurBook();
        foreach (ComboBoxItem it in BookCombo.Items) if ((string)it.Tag == cur) BookCombo.SelectedItem = it;
        if (BookCombo.SelectedItem == null && BookCombo.Items.Count > 0) BookCombo.SelectedIndex = 0;
        _loadingCombo = false;
        var curRow = books.FirstOrDefault(b => (string)b["id"]! == cur);
        int vcount = (int)(long)(QueryLocal("SELECT COUNT(*) AS c FROM cache_vouchers WHERE deleted=0 AND book_id=$b", ("$b", cur))[0]["c"] ?? 0L);
        HdrSub.Text = curRow != null ? $"{curRow["standard"]} · {curRow["taxpayer_type"]} · 凭证 {vcount} 张" : "999+账套 / 员工权限";
        QSmall0.Text = $"本月 {QueryLocal("SELECT COUNT(*) AS c FROM cache_vouchers WHERE deleted=0 AND book_id=$b AND ym=$m", ("$b", cur), ("$m", _curMonth))[0]["c"]} 张";
        RefreshHome(cur, curRow);
        RefreshBooks(books, cur);
        RefreshAssign();
        SubjectsGrid.ItemsSource = QueryLocal("SELECT code, name, direction, COALESCE(opening,0) AS opening, COALESCE(aux_category,'') AS aux_category, COALESCE(qty_enabled,0) AS qty_enabled, COALESCE(unit,'') AS unit, COALESCE(opening_qty,0) AS opening_qty, COALESCE(opening_price,0) AS opening_price FROM cache_subjects WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", cur))
            .Select(d => new { 编码 = d["code"], 名称 = d["name"], 类别 = SubjCat((string?)d["code"] ?? ""), 方向 = d["direction"], 期初余额 = Money(d["opening"]), 辅助核算 = (string?)d["aux_category"] is { Length: > 0 } ac ? ac : "无", 数量核算 = Convert.ToInt64(d["qty_enabled"] ?? 0L) == 1 ? "是" : "否", 计量单位 = d["unit"], 期初数量 = QtyFmt(Convert.ToDouble(d["opening_qty"] ?? 0)), 期初单价 = PriceFmt(Convert.ToDouble(d["opening_price"] ?? 0)) }).ToList();
        SubjectTitle.Text = $"科目表（{(string?)curRow?["standard"] ?? "小企业会计准则"}）";
        var vrows = QueryLocal("SELECT v.id, v.vno, v.vdate, v.summary, v.status, v.maker, v.checker, COALESCE(v.posted,0) AS posted, v.posted_by, COALESCE(v.reversed,0) AS reversed, COALESCE(v.reversal_of,'') AS reversal_of, COALESCE(v.approval_status,'') AS approval_status, (SELECT COUNT(*) FROM cache_lines l WHERE l.voucher_id=v.id) AS nlines, (SELECT COALESCE(SUM(debit),0) FROM cache_lines l WHERE l.voucher_id=v.id) AS amt FROM cache_vouchers v WHERE v.deleted=0 AND v.book_id=$b ORDER BY v.vdate DESC, v.vno DESC", ("$b", cur));
        _voucherIds = vrows.Select(d => (string)d["id"]!).ToList();
        var vrowObjs = vrows.Select(d => (object)new
        {
            日期 = d["vdate"], 字号 = d["vno"], 摘要 = d["summary"], 分录 = d["nlines"] + " 行", 金额 = Money(d["amt"]),
            状态 = Convert.ToInt64(d["reversed"] ?? 0L) == 1 ? "已冲销" : ((string?)d["reversal_of"] ?? "") != "" ? "冲销凭证"
                : Convert.ToInt64(d["posted"] ?? 0L) == 1 ? "已记账" : (string?)d["status"] == "audited" ? "已审核"
                : (string?)d["approval_status"] == "pending" ? "待审批" : (string?)d["approval_status"] == "rejected" ? "审批驳回" : "草稿",
            制单 = d["maker"], 审核 = d["checker"], 记账 = d["posted_by"]
        }).ToList();
        _voucherRowObjs = vrowObjs;
        VouchersGrid.ItemsSource = vrowObjs;
        var arapRows = QueryLocal("SELECT id, partner_name, kind, doc_date, due_date, amount, settled, summary FROM cache_arap WHERE deleted=0 AND book_id=$b ORDER BY due_date, doc_date", ("$b", cur));
        _arapIds = arapRows.Select(d => (string)d["id"]!).ToList();
        _arapRowObjs = arapRows.Select(d =>
        {
            double amt = Convert.ToDouble(d["amount"] ?? 0), st = Convert.ToDouble(d["settled"] ?? 0);
            return (object)new
            {
                往来单位 = d["partner_name"], 类型 = (string?)d["kind"] == "payable" ? "应付" : "应收",
                单据日 = d["doc_date"], 到期日 = d["due_date"], 金额 = Money(amt), 已核销 = Money(st), 未核销 = Money(amt - st),
                状态 = amt - st <= 0.004 ? "已结清" : st > 0.004 ? "部分核销" : "未核销", 摘要 = d["summary"]
            };
        }).ToList();
        ArapGrid.ItemsSource = _arapRowObjs;
        InvListTitle.Text = $"发票台账（{_curMonth}）";
        var invRows = QueryLocal("SELECT id, kind, inv_date, inv_no, partner_name, amount, tax, COALESCE(check_status,'未勾选') AS check_status, COALESCE(check_period,'') AS check_period, COALESCE(checked_by,'') AS checked_by FROM cache_invoices WHERE deleted=0 AND book_id=$b ORDER BY inv_date DESC", ("$b", cur));
        _invIds = invRows.Select(d => (string)d["id"]!).ToList();
        _invRowObjs = invRows.Select(d => (object)new
        {
            类型 = (string?)d["kind"] == "in" ? "进项" : "销项", 日期 = d["inv_date"], 号码 = d["inv_no"], 对方 = d["partner_name"],
            金额 = Money(d["amount"]), 税额 = Money(d["tax"]),
            勾选状态 = (string?)d["kind"] == "in" ? d["check_status"] : "—", 勾选所属期 = d["check_period"], 勾选人 = d["checked_by"]
        }).ToList();
        InvGrid.ItemsSource = _invRowObjs;
        RefreshStockPayroll(cur); // 补功能第5批：库存单据/余额预警/盘点 + 工资细化
        var users = QueryLocal("SELECT id, username, name, role_id, enabled FROM cache_users WHERE deleted=0 ORDER BY username");
        _userIds = users.Select(d => (string)d["id"]!).ToList();
        UsersTitle.Text = $"新建员工（当前共 {users.Count} 人，上限 200 人）";
        // 设置页员工二维码：员工下拉同步（保留已选）
        var qrSel = EmpQrUserBox.SelectedItem as string;
        EmpQrUserBox.ItemsSource = users.Select(d => $"{d["username"]}（{d["name"]}）").ToList();
        if (qrSel != null && EmpQrUserBox.Items.Contains(qrSel)) EmpQrUserBox.SelectedItem = qrSel;
        UsersGrid.ItemsSource = users.Select(d => new { 账号 = d["username"], 姓名 = d["name"], 角色 = (string?)d["role_id"] == "role-admin" ? "管理员" : "员工", 权限 = (string?)d["role_id"] == "role-admin" ? "全部" : "记账", 状态 = Convert.ToInt64(d["enabled"] ?? 1L) == 1 ? "启用" : "停用" }).ToList();
        RefreshLedger(cur);
        RefreshReports(cur);
        RefreshAssets(cur); RefreshCashier(cur); RefreshAux(cur);
        RefreshTaxArap(cur);
        RefreshBudgetContract(cur); // 补功能第6批A：预算执行对比 + 合同台账/到期逾期提醒（含首页提醒卡）
        RefreshExpenseApproval(cur); // 补功能第6批B：报销单列表 + 待我审批（含首页提醒卡）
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
            启用 = b["start_ym"], 准则 = b["standard"], 纳税人类型 = b["taxpayer_type"],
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
    void RefreshBalance(string cur) => RefreshLedger(cur); // 旧入口兼容：账簿页已扩展五种账簿
    // ===== 补功能第2批：五种账簿（总账/明细账/多栏账/数量金额账/序时账）=====
    // 口径与服务器 /api/ledger 一致：全部未删除凭证（含草稿/已审核/已记账，与科目余额表一致）；
    // 期初=科目期初（按方向带符号，借正贷负）+起始期间以前分录；总账/明细/多栏按编码前缀汇总下级，数量金额账按所选科目精确取数。
    static string QtyFmt(double v) => v == 0 ? "0" : v.ToString("#,##0.####");
    static string PriceFmt(double v) => v == 0 ? "" : v.ToString("#,##0.00##");
    static string PriceOf(double amt, double qty, double fallback = 0) => qty != 0 ? Math.Abs(amt / qty).ToString("#,##0.00##") : PriceFmt(fallback);
    static string DirText(double bal) => bal > 0.004 ? "借" : bal < -0.004 ? "贷" : "平";
    static bool ValidYm(string s) => s.Length == 7 && s[4] == '-' && int.TryParse(s[..4], out _) && int.TryParse(s[5..7], out var mm) && mm >= 1 && mm <= 12;
    string CurBookName()
    {
        var r = QueryLocal("SELECT company FROM cache_books WHERE id=$id AND deleted=0", ("$id", CurBook()));
        return r.Count > 0 ? (string?)r[0]["company"] ?? "" : "";
    }
    static string LedgerComboCode(ComboBox cb)
    {
        if (cb.SelectedItem is ComboBoxItem it && it.Tag is string tag && tag != "") return tag;
        var t = cb.Text.Trim();
        return t == "" ? "" : t.Split(' ')[0].Trim();
    }
    void FillLedgerCombo(ComboBox cb, List<(string code, string label)> items, string keep, string fallback)
    {
        cb.Items.Clear();
        foreach (var (code, label) in items) cb.Items.Add(new ComboBoxItem { Content = label, Tag = code });
        string chosen = items.Any(x => x.code == keep) ? keep : items.Any(x => x.code == fallback) ? fallback : items.Count > 0 ? items[0].code : "";
        cb.Text = items.FirstOrDefault(x => x.code == chosen).label ?? "";
        foreach (ComboBoxItem it in cb.Items) if ((string)it.Tag == chosen) cb.SelectedItem = it;
    }
    (string title, string[] headers, List<string[]> rows, string err) RefreshLedger(string cur, bool notify = false)
    {
        string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
        if (BalanceGrid == null || LedgerFromBox == null) return ("", noH, noR, "");
        if (LedgerFromBox.Text.Trim() == "") LedgerFromBox.Text = _curMonth;
        if (LedgerToBox.Text.Trim() == "") LedgerToBox.Text = LedgerFromBox.Text.Trim();
        string keepDetail = LedgerComboCode(LedgerSubjectBox), keepMulti = LedgerComboCode(LedgerMultiSubjectBox), keepQty = LedgerComboCode(LedgerQtySubjectBox);
        var subjects = cur == "" ? new List<Dictionary<string, object?>>()
            : QueryLocal("SELECT code, name, COALESCE(qty_enabled,0) AS qty_enabled, COALESCE(unit,'') AS unit FROM cache_subjects WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", cur));
        string CodeOf(Dictionary<string, object?> d) => (string?)d["code"] ?? "";
        var allItems = subjects.Select(d => (CodeOf(d), CodeOf(d) + " " + d["name"])).ToList();
        var topItems = subjects.Where(d => CodeOf(d).Length == 4).Select(d => (CodeOf(d), CodeOf(d) + " " + d["name"])).ToList();
        if (topItems.Count == 0) topItems = allItems;
        var qtyItems = subjects.Where(d => Convert.ToInt64(d["qty_enabled"] ?? 0L) == 1)
            .Select(d => (CodeOf(d), CodeOf(d) + " " + d["name"] + ((string?)d["unit"] is { Length: > 0 } un ? "（" + un + "）" : ""))).ToList();
        string defDetail = allItems.Any(x => x.Item1 == "1002") ? "1002" : allItems.FirstOrDefault().Item1 ?? "";
        string defMulti = topItems.FirstOrDefault(x => subjects.Any(d => CodeOf(d) != x.Item1 && CodeOf(d).StartsWith(x.Item1))).Item1
            ?? (topItems.Any(x => x.Item1 == "1405") ? "1405" : topItems.FirstOrDefault().Item1 ?? "");
        FillLedgerCombo(LedgerSubjectBox, allItems, keepDetail, defDetail);
        FillLedgerCombo(LedgerMultiSubjectBox, topItems, keepMulti, defMulti);
        FillLedgerCombo(LedgerQtySubjectBox, qtyItems, keepQty, qtyItems.FirstOrDefault().Item1 ?? "");
        LedgerSubjectBox.IsEnabled = _ledgerType == "detail";
        LedgerMultiSubjectBox.IsEnabled = _ledgerType == "multi";
        LedgerQtySubjectBox.IsEnabled = _ledgerType == "qty";
        string subject = _ledgerType switch { "detail" => LedgerComboCode(LedgerSubjectBox), "multi" => LedgerComboCode(LedgerMultiSubjectBox), "qty" => LedgerComboCode(LedgerQtySubjectBox), _ => "" };
        var result = BuildLedgerClient(_ledgerType, cur, LedgerFromBox.Text.Trim(), LedgerToBox.Text.Trim(), subject);
        LedgerTitle.Text = result.err == "" ? result.title : "账簿";
        LedgerHint.Text = result.err != "" ? result.err
            : $"当前账套「{CurBookName()}」· 期间 {LedgerFromBox.Text.Trim()} 至 {LedgerToBox.Text.Trim()} · 口径：全部未删除凭证（含草稿），期初=科目期初+起始期以前分录，与服务器账簿接口同口径。分页打印带页眉账套/期间/页码；新按钮适用自定义快捷键（右击2下设置）。";
        BalanceGrid.ItemsSource = ToDataTable(result.headers, result.rows).DefaultView;
        if (notify && result.err != "") MessageBox.Show(result.err, "账簿查询");
        return result;
    }
    static DataTable ToDataTable(string[] headers, List<string[]> rows)
    {
        var dt = new DataTable();
        var used = new HashSet<string>();
        foreach (var h in headers)
        {
            string name = h == "" ? "列" : h;
            while (!used.Add(name)) name += " ";
            dt.Columns.Add(name, typeof(string));
        }
        foreach (var r in rows)
        {
            var cells = new object[headers.Length];
            for (int i = 0; i < headers.Length; i++) cells[i] = i < r.Length ? r[i] ?? "" : "";
            dt.Rows.Add(cells);
        }
        return dt;
    }
    void OnLedgerType(object sender, RoutedEventArgs e)
    {
        if (!_ready) return;
        if (sender is RadioButton rb && rb.Tag is string t) { _ledgerType = t; RefreshLedger(CurBook()); }
    }
    void OnLedgerQuery(object sender, RoutedEventArgs e) => RefreshLedger(CurBook(), notify: true);
    void OnExportLedgerCsv(object sender, RoutedEventArgs e)
    {
        var r = RefreshLedger(CurBook(), notify: true);
        if (r.err != "") return;
        ExportCsv(r.title, r.headers, r.rows);
    }
    void OnExportLedgerExcel(object sender, RoutedEventArgs e)
    {
        var r = RefreshLedger(CurBook(), notify: true);
        if (r.err != "") return;
        ExportExcel(r.title, r.headers, r.rows);
    }
    void OnPrintLedger(object sender, RoutedEventArgs e)
    {
        var r = RefreshLedger(CurBook(), notify: true);
        if (r.err != "") return;
        string period = LedgerFromBox.Text.Trim() == LedgerToBox.Text.Trim() ? LedgerFromBox.Text.Trim() : LedgerFromBox.Text.Trim() + " 至 " + LedgerToBox.Text.Trim();
        PrintTablePaged(r.title, r.headers, r.rows, CurBookName(), period);
    }
    (string title, string[] headers, List<string[]> rows, string err) BuildLedgerClient(string type, string book, string from, string to, string subject)
    {
        string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
        if (book == "") return ("", noH, noR, "请先新建/选择账套");
        if (!ValidYm(from) || !ValidYm(to)) return ("", noH, noR, "期间格式应为 yyyy-MM（如 2026-01）");
        if (string.CompareOrdinal(from, to) > 0) return ("", noH, noR, "起始期间不能晚于结束期间");
        var bookRow = QueryLocal("SELECT company FROM cache_books WHERE id=$b AND deleted=0", ("$b", book));
        if (bookRow.Count == 0) return ("", noH, noR, "账套不存在");
        string company = (string?)bookRow[0]["company"] ?? "";
        var subjects = QueryLocal("SELECT code, name, direction, COALESCE(opening,0) AS opening, COALESCE(qty_enabled,0) AS qty_enabled, COALESCE(unit,'') AS unit, COALESCE(opening_qty,0) AS opening_qty, COALESCE(opening_price,0) AS opening_price FROM cache_subjects WHERE book_id=$b AND deleted=0 ORDER BY code", ("$b", book));
        var lines = QueryLocal("SELECT v.id AS vid, v.ym, v.vdate, v.vno, v.summary AS vsum, v.status, v.maker, v.checker, COALESCE(v.posted,0) AS posted, COALESCE(v.reversed,0) AS reversed, COALESCE(v.reversal_of,'') AS reversal_of, l.subject_code AS code, l.subject_name AS name, l.debit, l.credit, COALESCE(l.quantity,0) AS quantity, COALESCE(l.summary,'') AS lsum FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b ORDER BY v.vdate, v.vno, l.rowid", ("$b", book));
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
                rows.Add(new[] { code, name, SubjCat(code), DirText(opening), Money(Math.Abs(opening)), Money(dr), Money(cr), DirText(bal), Money(Math.Abs(bal)) });
            }
            var top = rows.Where(r => r[0].Length == 4).ToList(); if (top.Count == 0) top = rows;
            double tOpen = top.Sum(r => (r[3] == "贷" ? -1 : 1) * double.Parse(r[4].Replace(",", "")));
            double tDr = lines.Where(InPeriod).Sum(x => N(x, "debit")), tCr = lines.Where(InPeriod).Sum(x => N(x, "credit"));
            double tBal = tOpen + tDr - tCr;
            rows.Add(new[] { "", "合计（一级科目）", "", DirText(tOpen), Money(Math.Abs(tOpen)), Money(tDr), Money(tCr), DirText(tBal), Money(Math.Abs(tBal)) });
            return ($"总账（{company} · {periodText}）", new[] { "科目编码", "科目名称", "类别", "期初方向", "期初余额", "本期借方", "本期贷方", "期末方向", "期末余额" }, rows, "");
        }
        if (type == "detail")
        {
            if (subject == "") return ("", noH, noR, "请选择明细账科目");
            double bal = OpeningAmt(subject, true);
            var rows = new List<string[]> { new[] { "", "", "期初余额", SubjLabel(subject), "", "", DirText(bal), Money(Math.Abs(bal)), "" } };
            double tDr = 0, tCr = 0;
            foreach (var l in lines.Where(x => S(x, "code").StartsWith(subject) && InPeriod(x)))
            {
                double dr = N(l, "debit"), cr = N(l, "credit"); tDr += dr; tCr += cr; bal += dr - cr;
                rows.Add(new[] { S(l, "vdate"), S(l, "vno"), S(l, "lsum") != "" ? S(l, "lsum") : S(l, "vsum"), S(l, "code") + " " + S(l, "name"), dr == 0 ? "" : Money(dr), cr == 0 ? "" : Money(cr), DirText(bal), Money(Math.Abs(bal)), Status(l) });
            }
            rows.Add(new[] { "", "", "本期合计", "", Money(tDr), Money(tCr), "", "", "" });
            rows.Add(new[] { "", "", "期末余额", SubjLabel(subject), "", "", DirText(bal), Money(Math.Abs(bal)), "" });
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
                var r = new List<string> { date, vno, sum, dr == 0 && cells != null ? "" : Money(dr), cr == 0 && cells != null ? "" : Money(cr), showBal ? DirText(bal) : "", showBal ? Money(Math.Abs(bal)) : "" };
                foreach (var c in children)
                {
                    var cell = cells != null && cells.TryGetValue(c, out var v) ? v : (0, 0);
                    r.Add(cell.dr == 0 ? "" : Money(cell.dr)); r.Add(cell.cr == 0 ? "" : Money(cell.cr));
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
            if (subject == "") return ("", noH, noR, "暂无数量核算科目：请先到「科目」页给科目（如1405库存商品）勾选数量核算、填计量单位/期初数量/期初单价并保存，再录凭证时填数量。");
            if (!subjByCode.TryGetValue(subject, out var sx)) return ("", noH, noR, "科目不存在");
            if (N(sx, "qty_enabled") != 1) return ("", noH, noR, "该科目未启用数量核算，请先在「科目」页勾选数量核算并填计量单位/期初数量");
            string unit = S(sx, "unit");
            double QtyDelta(Dictionary<string, object?> l) => ((N(l, "debit") != 0 ? 1 : 0) - (N(l, "credit") != 0 ? 1 : 0)) * N(l, "quantity");
            double balQty = N(sx, "opening_qty") * (S(sx, "direction") == "贷" ? -1 : 1)
                + lines.Where(x => S(x, "code") == subject && string.CompareOrdinal(S(x, "ym"), from) < 0).Sum(QtyDelta);
            double balAmt = OpeningAmt(subject, false);
            var rows = new List<string[]> { new[] { "", "", "期初结存", unit, "", "", "", "", "", "", QtyFmt(balQty), PriceOf(balAmt, balQty, N(sx, "opening_price")), Money(balAmt), "" } };
            double inQty = 0, inAmt = 0, outQty = 0, outAmt = 0;
            foreach (var l in lines.Where(x => S(x, "code") == subject && InPeriod(x)))
            {
                double dr = N(l, "debit"), cr = N(l, "credit"), q = N(l, "quantity");
                if (dr != 0) { inQty += q; inAmt += dr; }
                if (cr != 0) { outQty += q; outAmt += cr; }
                balQty += QtyDelta(l); balAmt += dr - cr;
                rows.Add(new[] { S(l, "vdate"), S(l, "vno"), S(l, "lsum") != "" ? S(l, "lsum") : S(l, "vsum"), unit,
                    dr == 0 ? "" : QtyFmt(q), dr == 0 ? "" : PriceOf(dr, q), dr == 0 ? "" : Money(dr),
                    cr == 0 ? "" : QtyFmt(q), cr == 0 ? "" : PriceOf(cr, q), cr == 0 ? "" : Money(cr),
                    QtyFmt(balQty), PriceOf(balAmt, balQty), Money(balAmt), Status(l) });
            }
            rows.Add(new[] { "", "", "本期合计", unit, QtyFmt(inQty), "", Money(inAmt), QtyFmt(outQty), "", Money(outAmt), "", "", "", "" });
            rows.Add(new[] { "", "", "期末结存", unit, "", "", "", "", "", "", QtyFmt(balQty), PriceOf(balAmt, balQty), Money(balAmt), "" });
            return ($"数量金额账 {SubjLabel(subject)}（{company} · {periodText}）",
                new[] { "日期", "凭证字号", "摘要", "单位", "收数量", "收单价", "收金额", "发数量", "发单价", "发金额", "结存数量", "结存单价", "结存金额", "状态" }, rows, "");
        }
        if (type == "chrono")
        {
            var vouchers = QueryLocal("SELECT id, vdate, vno, summary, status, maker, checker, COALESCE(posted,0) AS posted, COALESCE(reversed,0) AS reversed, COALESCE(reversal_of,'') AS reversal_of FROM cache_vouchers WHERE deleted=0 AND book_id=$b AND ym>=$f AND ym<=$t ORDER BY vdate, vno", ("$b", book), ("$f", from), ("$t", to));
            var rows = new List<string[]>(); double tDr = 0, tCr = 0;
            foreach (var v in vouchers)
            {
                var vl = lines.Where(x => S(x, "vid") == S(v, "id")).ToList();
                if (vl.Count == 0) { rows.Add(new[] { S(v, "vdate"), S(v, "vno"), S(v, "summary"), "", "", "", Status(v), S(v, "maker"), S(v, "checker"), N(v, "posted") == 1 ? "已记账" : "" }); continue; }
                foreach (var l in vl)
                {
                    tDr += N(l, "debit"); tCr += N(l, "credit");
                    rows.Add(new[] { S(v, "vdate"), S(v, "vno"), S(l, "lsum") != "" ? S(l, "lsum") : S(v, "summary"), S(l, "code") + " " + S(l, "name"),
                        N(l, "debit") == 0 ? "" : Money(N(l, "debit")), N(l, "credit") == 0 ? "" : Money(N(l, "credit")),
                        Status(v), S(v, "maker"), S(v, "checker"), N(v, "posted") == 1 ? "已记账" : "" });
                }
            }
            rows.Add(new[] { "", "", "本期合计（" + vouchers.Count + " 张凭证）", "", Money(tDr), Money(tCr), "", "", "", "" });
            return ($"序时账（{company} · {periodText}）", new[] { "日期", "凭证字号", "摘要", "科目", "借方", "贷方", "状态", "制单", "审核", "记账" }, rows, "");
        }
        return ("", noH, noR, "账簿类型应为 general/detail/multi/qty/chrono");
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
        if (!Can("books", "add") && !Can("books", "edit")) { MessageBox.Show("无账套管理权限，不能新建/编辑账套（请管理员在「员工」页勾选「账套管理」）。"); return; }
        var name = BookNameBox.Text.Trim(); if (name == "") { MessageBox.Show("请输入公司名称"); return; }
        string tax = BookTaxBox.Text.Trim(), ym = BookYMBox.Text.Trim() is { Length: 7 } y ? y : _curMonth, std = BookStdBox.Text.Trim();
        string taxpayer = ComboText(BookTaxpayerBox) == "一般纳税人" ? "一般纳税人" : "小规模纳税人";
        string id = _editBookId != "" ? _editBookId : Guid.NewGuid().ToString("N");
        if (_editBookId != "")
            ExecLocal("UPDATE cache_books SET company=$c, tax_no=$t, start_ym=$ym, standard=$s, taxpayer_type=$tt WHERE id=$id", ("$c", name), ("$t", tax), ("$ym", ym), ("$s", std), ("$tt", taxpayer), ("$id", id));
        else
            ExecLocal("INSERT INTO cache_books(id,company,tax_no,start_ym,standard,taxpayer_type,enabled,version,deleted) VALUES($id,$c,$t,$ym,$s,$tt,1,1,0)", ("$id", id), ("$c", name), ("$t", tax), ("$ym", ym), ("$s", std), ("$tt", taxpayer));
        QueueChange("books", new() { ["id"] = id, ["company"] = name, ["tax_no"] = tax, ["start_ym"] = ym, ["standard"] = std, ["taxpayer_type"] = taxpayer, ["enabled"] = "1" });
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
        bool qtyEnabled = SubjQtyCheck.IsChecked == true;
        string unit = SubjUnitBox.Text.Trim();
        double.TryParse(SubjOpeningQtyBox.Text, out var openingQty);
        double.TryParse(SubjOpeningPriceBox.Text, out var openingPrice);
        if (code == "" || name == "") { MessageBox.Show("请输入科目编码和名称"); return; }
        if (qtyEnabled && unit == "") { MessageBox.Show("数量核算科目请填计量单位（如 件/公斤/箱）"); return; }
        if (openingQty < 0 || openingPrice < 0) { MessageBox.Show("期初数量/期初单价不能为负数"); return; }
        if (opening == 0 && openingQty > 0 && openingPrice > 0) { opening = Math.Round(openingQty * openingPrice, 2); SubjOpeningBox.Text = opening.ToString("0.00"); }
        var exist = QueryLocal("SELECT id FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", code));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        if (exist.Count > 0) ExecLocal("UPDATE cache_subjects SET name=$n, direction=$d, opening=$o, aux_category=$ac, qty_enabled=$qe, unit=$un, opening_qty=$oq, opening_price=$op WHERE id=$id", ("$n", name), ("$d", dir), ("$o", opening), ("$ac", auxCat), ("$qe", qtyEnabled ? 1 : 0), ("$un", unit), ("$oq", openingQty), ("$op", openingPrice), ("$id", id));
        else ExecLocal("INSERT INTO cache_subjects(id,book_id,code,name,direction,opening,aux_category,qty_enabled,unit,opening_qty,opening_price,version,deleted) VALUES($id,$b,$c,$n,$d,$o,$ac,$qe,$un,$oq,$op,1,0)", ("$id", id), ("$b", book), ("$c", code), ("$n", name), ("$d", dir), ("$o", opening), ("$ac", auxCat), ("$qe", qtyEnabled ? 1 : 0), ("$un", unit), ("$oq", openingQty), ("$op", openingPrice));
        QueueChange("subjects", new() { ["id"] = id, ["book_id"] = book, ["code"] = code, ["name"] = name, ["direction"] = dir, ["opening"] = opening.ToString(), ["aux_category"] = auxCat, ["qty_enabled"] = qtyEnabled ? "1" : "0", ["unit"] = unit, ["opening_qty"] = openingQty.ToString(), ["opening_price"] = openingPrice.ToString() });
        RefreshGrids();
    }
    bool QtyEnabledOf(string book, string code)
    {
        var r = QueryLocal("SELECT COALESCE(qty_enabled,0) AS qe FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", code));
        return r.Count > 0 && Convert.ToInt64(r[0]["qe"] ?? 0L) == 1;
    }
    // 数量可选填：留空=0；填了须为非负数且科目已启用数量核算
    bool ParseQty(string book, string code, string text, out double qty, out string err)
    {
        qty = 0; err = "";
        if (text.Trim() == "") return true;
        if (!double.TryParse(text.Trim(), out qty) || qty < 0) { err = $"科目 {code} 数量应填非负数"; return false; }
        if (qty > 0 && !QtyEnabledOf(book, code)) { err = $"科目 {code} 未启用数量核算，不能填数量。请先到「科目」页勾选数量核算并填计量单位，或清空数量。"; return false; }
        return true;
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
        var qty = new TextBox { Width = 110, ToolTip = "数量（可选，数量核算科目填）", Margin = new Thickness(10, 0, 0, 0) };
        var del = new Button { Content = "✕", Margin = new Thickness(10, 0, 0, 0) };
        var entry = (code, dr, cr, aux, qty);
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
        row.Children.Add(new TextBlock { Text = "数量", Style = (Style)FindResource("FieldLabel"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(10, 0, 0, 0) });
        row.Children.Add(qty);
        row.Children.Add(del);
        VLinesPanel.Children.Add(row);
        _extraLines.Add(entry);
        UpdateVBalance();
    }
    void UpdateVBalance()
    {
        double td = 0, tc = 0;
        if (double.TryParse(VAmountBox.Text, out var amt)) { td += amt; tc += amt; }
        foreach (var (_, dr, cr, _, _) in _extraLines)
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
        if (!Can("vouchers", "add")) { MessageBox.Show("管理员未给你开通「凭证录入」权限。"); return; }
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (PeriodLockedLocal(book, _curMonth)) { MessageBox.Show(_curMonth + " 已结账锁定，不能录入凭证。请先由管理员反结账。"); return; }
        var lineRows = new List<(string code, double dr, double cr, string aux, double qty)>();
        if (double.TryParse(VAmountBox.Text, out var amt) && amt > 0)
        {
            if (VDebitBox.Text.Trim() == "" || VCreditBox.Text.Trim() == "") { MessageBox.Show("请填借方、贷方科目编码"); return; }
            if (!ParseQty(book, VDebitBox.Text.Trim(), VDebitQtyBox.Text, out var dq, out var qe1)) { MessageBox.Show(qe1); return; }
            if (!ParseQty(book, VCreditBox.Text.Trim(), VCreditQtyBox.Text, out var cq, out var qe2)) { MessageBox.Show(qe2); return; }
            lineRows.Add((VDebitBox.Text.Trim(), amt, 0, VDebitAuxBox.Text.Trim(), dq));
            lineRows.Add((VCreditBox.Text.Trim(), 0, amt, VCreditAuxBox.Text.Trim(), cq));
        }
        foreach (var (code, dr, cr, aux, qtyBox) in _extraLines)
        {
            double.TryParse(dr.Text, out var d); double.TryParse(cr.Text, out var c);
            if (code.Text.Trim() == "" && d == 0 && c == 0) continue;
            if (code.Text.Trim() == "") { MessageBox.Show("附加分录行科目编码不能为空"); return; }
            if (!ParseQty(book, code.Text.Trim(), qtyBox.Text, out var q, out var qe3)) { MessageBox.Show(qe3); return; }
            lineRows.Add((code.Text.Trim(), d, c, aux.Text.Trim(), q));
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
                ["aux_category"] = ac, ["aux_item_id"] = ai, ["aux_item_name"] = l.aux, ["quantity"] = l.qty.ToString()
            };
        }).ToArray();
        foreach (var ln in lines)
            ExecLocal("INSERT INTO cache_lines(id,voucher_id,subject_code,subject_name,debit,credit,summary,aux_category,aux_item_id,aux_item_name,quantity) VALUES($id,$v,$c,$n,$dr,$cr,$s,$ac,$ai,$an,$q)",
                ("$id", ln["id"]), ("$v", id), ("$c", ln["subject_code"]), ("$n", ln["subject_name"]),
                ("$dr", double.Parse(ln["debit"])), ("$cr", double.Parse(ln["credit"])), ("$s", ln["summary"]),
                ("$ac", ln["aux_category"]), ("$ai", ln["aux_item_id"]), ("$an", ln["aux_item_name"]), ("$q", double.Parse(ln["quantity"])));
        QueueChange("vouchers", new() { ["id"] = id, ["book_id"] = book, ["ym"] = ym, ["vno"] = vno, ["vdate"] = vdate, ["summary"] = VSummaryBox.Text.Trim(), ["status"] = "draft", ["maker"] = _user }, lines: lines);
        VLinesPanel.Children.Clear(); _extraLines.Clear(); VBalanceText.Text = ""; VDebitQtyBox.Text = ""; VCreditQtyBox.Text = "";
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


    // ===== 补功能第1批：常用凭证模板 / 凭证复制 / 红字冲销 / 批量审核 / 批量记账 =====
    List<string> SelectedVoucherIds() =>
        VouchersGrid.SelectedItems.Cast<object>()
            .Select(o => _voucherRowObjs.IndexOf(o))
            .Where(i => i >= 0 && i < _voucherIds.Count)
            .Select(i => _voucherIds[i]).Distinct().ToList();
    string? PromptText(string title, string label, string def)
    {
        var win = new Window { Title = title, Width = 440, SizeToContent = SizeToContent.Height, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false };
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = label, FontSize = 14, TextWrapping = TextWrapping.Wrap });
        var box = new TextBox { Text = def, Margin = new Thickness(0, 10, 0, 0), FontSize = 15 };
        panel.Children.Add(box);
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button { Content = "确定", Margin = new Thickness(0, 0, 10, 0) };
        var cancel = new Button { Content = "取消" };
        string? result = null;
        ok.Click += (_, _) => { result = box.Text.Trim(); win.Close(); };
        cancel.Click += (_, _) => win.Close();
        row.Children.Add(ok); row.Children.Add(cancel); panel.Children.Add(row);
        win.Content = panel; box.Focus(); box.SelectAll();
        win.ShowDialog();
        return result;
    }
    // 当前录入框分录（存模板用；与保存凭证同一口径）
    List<Dictionary<string, object>>? CollectEntryLines(string book, out string err)
    {
        err = "";
        var lineRows = new List<(string code, double dr, double cr, string aux, double qty)>();
        if (!ParseQty(book, VDebitBox.Text.Trim(), VDebitQtyBox.Text, out var dq, out err)) return null;
        if (!ParseQty(book, VCreditBox.Text.Trim(), VCreditQtyBox.Text, out var cq, out err)) return null;
        if (double.TryParse(VAmountBox.Text, out var amt) && amt != 0)
        {
            if (VDebitBox.Text.Trim() == "" || VCreditBox.Text.Trim() == "") { err = "请填借方、贷方科目编码"; return null; }
            lineRows.Add((VDebitBox.Text.Trim(), amt, 0, VDebitAuxBox.Text.Trim(), dq));
            lineRows.Add((VCreditBox.Text.Trim(), 0, amt, VCreditAuxBox.Text.Trim(), cq));
        }
        else if (VDebitBox.Text.Trim() != "" || VCreditBox.Text.Trim() != "")
        {
            // 金额留空也可存科目骨架模板，调入时再填金额
            if (VDebitBox.Text.Trim() != "") lineRows.Add((VDebitBox.Text.Trim(), 0, 0, VDebitAuxBox.Text.Trim(), dq));
            if (VCreditBox.Text.Trim() != "") lineRows.Add((VCreditBox.Text.Trim(), 0, 0, VCreditAuxBox.Text.Trim(), cq));
        }
        foreach (var (code, dr, cr, aux, qtyBox) in _extraLines)
        {
            double.TryParse(dr.Text, out var d); double.TryParse(cr.Text, out var cc);
            if (code.Text.Trim() == "" && d == 0 && cc == 0) continue;
            if (code.Text.Trim() == "") { err = "附加分录行科目编码不能为空"; return null; }
            if (!ParseQty(book, code.Text.Trim(), qtyBox.Text, out var q, out err)) return null;
            lineRows.Add((code.Text.Trim(), d, cc, aux.Text.Trim(), q));
        }
        if (lineRows.Count < 2) { err = "请先选中一张凭证，或在录入框填好借贷科目再存模板"; return null; }
        double td = lineRows.Sum(l => l.dr), tc = lineRows.Sum(l => l.cr);
        if (Math.Abs(td - tc) >= 0.005) { err = $"借贷不平衡：借方 {td:#,##0.00} 贷方 {tc:#,##0.00}"; return null; }
        return lineRows.Select(l =>
        {
            var (ac, ai) = AuxOf(book, l.code, l.aux);
            return new Dictionary<string, object>
            {
                ["subject_code"] = l.code, ["subject_name"] = SubjNameOf(book, l.code),
                ["debit"] = l.dr, ["credit"] = l.cr, ["summary"] = VSummaryBox.Text.Trim(),
                ["aux_category"] = ac, ["aux_item_id"] = ai, ["aux_item_name"] = l.aux, ["quantity"] = l.qty
            };
        }).ToList();
    }
    async void OnSaveVoucherTemplate(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (!Can("vouchers", "add") && !Can("vouchers", "edit")) { MessageBox.Show("无凭证新增/编辑权限，不能存模板"); return; }
        var sel = SelectedVoucherIds();
        string defName = VSummaryBox.Text.Trim();
        if (sel.Count > 0)
        {
            var r = QueryLocal("SELECT summary FROM cache_vouchers WHERE id=$id", ("$id", sel[0]));
            if (r.Count > 0 && defName == "") defName = (string?)r[0]["summary"] ?? "";
        }
        var name = PromptText("存为常用模板", sel.Count > 0 ? "把选中凭证存为常用模板，模板名称（同名覆盖更新）：" : "把当前录入框分录存为常用模板，模板名称（同名覆盖更新）：", defName);
        if (string.IsNullOrEmpty(name)) return;
        await SyncAsync();
        JsonElement? doc;
        if (sel.Count > 0)
            doc = await ApiPost("/api/voucher-templates/save", new { book_id = book, name, summary = VSummaryBox.Text.Trim(), voucher_id = sel[0] });
        else
        {
            var lines = CollectEntryLines(book, out var err);
            if (lines == null) { MessageBox.Show(err); return; }
            doc = await ApiPost("/api/voucher-templates/save", new { book_id = book, name, summary = VSummaryBox.Text.Trim(), lines });
        }
        if (doc == null) return;
        await SyncAsync();
        MessageBox.Show($"常用模板「{name}」已保存（服务器同步，其他电脑登录后可用）。点「常用模板」可调入生成新凭证。", "常用凭证模板");
    }
    async void OnVoucherTemplates(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        await SyncAsync();
        var rows = QueryLocal("SELECT id, name, summary, lines_json, maker FROM cache_voucher_templates WHERE book_id=$b AND deleted=0 ORDER BY name", ("$b", book));
        if (rows.Count == 0) { MessageBox.Show("当前账套还没有常用模板。选中一张凭证（或填好录入框）点「存为常用模板」即可创建。", "常用凭证模板"); return; }
        _templateIds = rows.Select(d => (string)d["id"]!).ToList();
        var win = new Window { Title = "常用凭证模板", Width = 640, Height = 560, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = "选中模板后可改日期/金额/摘要，再调入生成新凭证（草稿）", FontSize = 14, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap });
        var list = new ListBox { Height = 220, Margin = new Thickness(0, 10, 0, 0), FontSize = 14 };
        foreach (var d in rows)
        {
            double total = 0; int n = 0;
            try
            {
                using var jd = JsonDocument.Parse((string?)d["lines_json"] ?? "[]");
                foreach (var l in jd.RootElement.EnumerateArray()) { n++; if (l.TryGetProperty("debit", out var dv)) total += dv.GetDouble(); }
            }
            catch { }
            list.Items.Add($"{d["name"]}　|　{d["summary"]}　|　{n} 行 · 金额 {Money(total)}　|　{d["maker"]}");
        }
        list.SelectedIndex = 0;
        panel.Children.Add(list);
        var dateBox = new TextBox { Text = DateTime.Now.ToString("yyyy-MM-dd"), Width = 140, ToolTip = "凭证日期 yyyy-MM-dd" };
        var amtBox = new TextBox { Width = 140, ToolTip = "金额（留空用模板原金额；改金额按比例缩放各分录行）" };
        var sumBox = new TextBox { Width = 260, ToolTip = "摘要（留空用模板摘要）" };
        var fields = new WrapPanel { Margin = new Thickness(0, 12, 0, 0) };
        fields.Children.Add(new TextBlock { Text = "日期", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0) }); fields.Children.Add(dateBox);
        fields.Children.Add(new TextBlock { Text = "金额", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0) }); fields.Children.Add(amtBox);
        fields.Children.Add(new TextBlock { Text = "摘要", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0) }); fields.Children.Add(sumBox);
        panel.Children.Add(fields);
        var btnRow = new WrapPanel { Margin = new Thickness(0, 16, 0, 0) };
        var applyBtn = new Button { Content = "调入生成新凭证", Margin = new Thickness(0, 0, 10, 0) };
        var delBtn = new Button { Content = "删除模板", Margin = new Thickness(0, 0, 10, 0) };
        var closeBtn = new Button { Content = "关闭" };
        btnRow.Children.Add(applyBtn); btnRow.Children.Add(delBtn); btnRow.Children.Add(closeBtn);
        panel.Children.Add(btnRow);
        var hint = new TextBlock { FontSize = 13, Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0),
            Text = "金额改动按比例缩放模板各分录行并自动校正借贷平衡；模板金额为0时填金额将填入借贷行。删除模板需凭证删除权限，或删除自己建的模板。" };
        panel.Children.Add(hint);
        applyBtn.Click += async (_, _) =>
        {
            int sel = list.SelectedIndex; if (sel < 0 || sel >= _templateIds.Count) { MessageBox.Show("请先选中模板"); return; }
            double.TryParse(amtBox.Text.Trim(), out var amount);
            var doc = await ApiPost("/api/voucher-templates/apply", new { id = _templateIds[sel], vdate = dateBox.Text.Trim(), amount, summary = sumBox.Text.Trim() });
            if (doc == null) return;
            await SyncAsync(); RefreshGrids();
            MessageBox.Show($"已调入生成新凭证 {doc.Value.GetProperty("vno").GetString()}（{doc.Value.GetProperty("vdate").GetString()}，草稿），在凭证列表可查看/审核。", "常用凭证模板");
            win.Close();
        };
        delBtn.Click += async (_, _) =>
        {
            int sel = list.SelectedIndex; if (sel < 0 || sel >= _templateIds.Count) { MessageBox.Show("请先选中模板"); return; }
            if (MessageBox.Show("确认删除选中模板？已生成的凭证不受影响。", "删除模板", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
            var doc = await ApiPost("/api/voucher-templates/delete", new { id = _templateIds[sel] });
            if (doc == null) return;
            await SyncAsync(); RefreshGrids();
            MessageBox.Show("模板已删除。", "常用凭证模板");
            win.Close();
        };
        closeBtn.Click += (_, _) => win.Close();
        win.Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        win.ShowDialog();
    }
    async void OnCopyVoucher(object sender, RoutedEventArgs e)
    {
        if (!Can("vouchers", "add") && !Can("vouchers", "edit")) { MessageBox.Show("无凭证新增/编辑权限，不能复制凭证"); return; }
        var sel = SelectedVoucherIds();
        if (sel.Count == 0) { MessageBox.Show("请先在凭证列表选中要复制的凭证"); return; }
        await SyncAsync();
        var doc = await ApiPost("/api/vouchers/copy", new { id = sel[0], vdate = DateTime.Now.ToString("yyyy-MM-dd") });
        if (doc == null) return;
        await SyncAsync(); RefreshGrids();
        MessageBox.Show($"已复制为新凭证 {doc.Value.GetProperty("vno").GetString()}（{doc.Value.GetProperty("vdate").GetString()}，草稿）。", "凭证复制");
    }
    async void OnReverseVoucher(object sender, RoutedEventArgs e)
    {
        if (!Can("vouchers", "audit")) { MessageBox.Show("无凭证审核权限，不能红字冲销"); return; }
        var sel = SelectedVoucherIds();
        if (sel.Count == 0) { MessageBox.Show("请先在凭证列表选中要冲销的已审核凭证"); return; }
        var r = QueryLocal("SELECT vno, ym, summary, status, COALESCE(reversed,0) AS reversed FROM cache_vouchers WHERE id=$id", ("$id", sel[0]));
        string desc = r.Count > 0 ? $"{r[0]["ym"]} {r[0]["vno"]}「{r[0]["summary"]}」" : "选中凭证";
        if (MessageBox.Show($"确认红字冲销 {desc}？\n将生成金额为负数的冲销凭证（已审核生效），原凭证标记已冲销、不能重复冲销。", "红字冲销", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await SyncAsync();
        var doc = await ApiPost("/api/vouchers/reverse", new { id = sel[0], vdate = DateTime.Now.ToString("yyyy-MM-dd") });
        if (doc == null) return;
        await SyncAsync(); RefreshGrids();
        MessageBox.Show($"冲销凭证已生成：{doc.Value.GetProperty("vno").GetString()}「{doc.Value.GetProperty("summary").GetString()}」（负数红字，已审核）。", "红字冲销");
    }
    void OnSelectAllVouchers(object sender, RoutedEventArgs e) => VouchersGrid.SelectAll();
    void OnInvertSelectVouchers(object sender, RoutedEventArgs e)
    {
        var cur = VouchersGrid.SelectedItems.Cast<object>().ToHashSet();
        VouchersGrid.SelectedItems.Clear();
        foreach (var item in VouchersGrid.Items) if (!cur.Contains(item)) VouchersGrid.SelectedItems.Add(item);
    }
    async void BatchVoucherUi(string path, string title, string confirmVerb)
    {
        var sel = SelectedVoucherIds();
        if (sel.Count == 0) { MessageBox.Show("请先多选凭证（Ctrl 点选/Shift 连选，或全选/反选）"); return; }
        if (MessageBox.Show($"确认对选中的 {sel.Count} 张凭证{confirmVerb}？逐条校验并报告结果。", title, MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await SyncAsync();
        var doc = await ApiPost(path, new { ids = sel });
        if (doc == null) return;
        await SyncAsync(); RefreshGrids();
        var sb = new StringBuilder();
        sb.AppendLine($"{title}完成：共 {doc.Value.GetProperty("total").GetInt32()} 张，成功 {doc.Value.GetProperty("success").GetInt32()} 张。");
        foreach (var it in doc.Value.GetProperty("results").EnumerateArray())
            sb.AppendLine($"{(it.GetProperty("ok").GetBoolean() ? "✓" : "✕")} {it.GetProperty("vno").GetString()}：{it.GetProperty("msg").GetString()}");
        MessageBox.Show(sb.ToString(), title + " · 逐条报告");
    }
    void OnBatchAuditVouchers(object sender, RoutedEventArgs e)
    {
        if (!Can("vouchers", "audit")) { MessageBox.Show("无凭证审核权限（请管理员在「员工」页勾选「凭证审核」）"); return; }
        BatchVoucherUi("/api/vouchers/batch-audit", "批量审核", "批量审核");
    }
    void OnBatchPostVouchers(object sender, RoutedEventArgs e)
    {
        if (!Can("vouchers", "audit")) { MessageBox.Show("无凭证记账权限（需凭证审核权限）"); return; }
        BatchVoucherUi("/api/vouchers/batch-post", "批量记账", "批量记账（记账后锁定不可改删）");
    }
    void OnUnpostVouchers(object sender, RoutedEventArgs e)
    {
        if (!_isAdmin) { MessageBox.Show("反记账仅管理员可操作"); return; }
        BatchVoucherUi("/api/vouchers/unpost", "反记账", "反记账（解除锁定）");
    }

    void OnNewArap(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        string partner = ArapPartnerBox.Text.Trim();
        if (partner == "") { MessageBox.Show("请填往来单位"); return; }
        if (!double.TryParse(ArapAmountBox.Text, out var amt) || amt <= 0) { MessageBox.Show("金额不正确（须大于0）"); return; }
        string docDate = ArapDocDateBox.Text.Trim();
        if (docDate == "") docDate = DateTime.Now.ToString("yyyy-MM-dd");
        else if (!DateTime.TryParse(docDate, out var dd)) { MessageBox.Show("单据日格式应为 yyyy-MM-dd"); return; }
        else docDate = dd.ToString("yyyy-MM-dd");
        string due = ArapDueBox.Text.Trim();
        if (due != "" && !DateTime.TryParse(due, out var dueD)) { MessageBox.Show("到期日格式应为 yyyy-MM-dd"); return; }
        else if (due != "") due = DateTime.Parse(due).ToString("yyyy-MM-dd");
        var id = Guid.NewGuid().ToString("N"); var kind = ArapKindBox.Text.Trim() == "应付" ? "payable" : "receivable";
        string summary = ArapSummaryBox.Text.Trim();
        ExecLocal("INSERT INTO cache_arap(id,book_id,partner_id,partner_name,kind,doc_date,due_date,amount,settled,summary,version,deleted) VALUES($id,$b,'',$p,$k,$d,$due,$a,0,$s,1,0)",
            ("$id", id), ("$b", book), ("$p", partner), ("$k", kind), ("$d", docDate), ("$due", due), ("$a", amt), ("$s", summary));
        QueueChange("ar_ap_docs", new() { ["id"] = id, ["book_id"] = book, ["partner_id"] = "", ["partner_name"] = partner, ["kind"] = kind, ["doc_date"] = docDate, ["due_date"] = due, ["amount"] = amt.ToString(System.Globalization.CultureInfo.InvariantCulture), ["settled"] = "0", ["summary"] = summary });
        RefreshGrids();
    }
    void OnSettle(object sender, RoutedEventArgs e)
    {
        // 核销最早一笔（当前账套未结清单据按到期日先后），与多单核销同一分配/批次逻辑
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        if (!Can("ar_ap", "add") && !Can("ar_ap", "edit")) { MessageBox.Show("无往来编辑权限，不能核销"); return; }
        var rows = QueryLocal("SELECT * FROM cache_arap WHERE deleted=0 AND book_id=$b AND amount>settled ORDER BY due_date, doc_date LIMIT 1", ("$b", book));
        if (rows.Count == 0) { MessageBox.Show("没有待核销单据"); return; }
        var (amount, sdate, method, err) = SettleInputs();
        if (err != "") { MessageBox.Show(err); return; }
        var (batchId, allocText, serr) = SettleDocsLocal(rows, amount, sdate, method);
        if (serr != "") { MessageBox.Show(serr, "往来核销"); return; }
        ArapSettleHint.Text = $"核销完成（{method} {sdate}，批次 {batchId[..8]}）：\n" + string.Join("\n", allocText) + "\n正在同步到服务器。";
        RefreshGrids();
    }
    void OnNewInvoice(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        double.TryParse(InvAmountBox.Text, out var amt); double.TryParse(InvTaxBox.Text, out var tax);
        var id = Guid.NewGuid().ToString("N"); var kind = InvKindBox.Text.Trim() == "进项" ? "in" : "out";
        string checkStatus = kind == "in" ? "未勾选" : "未勾选";
        ExecLocal("INSERT INTO cache_invoices(id,book_id,kind,inv_no,inv_date,partner_name,amount,tax,voucher_id,check_status,check_period,checked_by,version,deleted) VALUES($id,$b,$k,$no,$d,$p,$a,$t,'',$cs,'','',1,0)",
            ("$id", id), ("$b", book), ("$k", kind), ("$no", InvNoBox.Text.Trim()), ("$d", DateTime.Now.ToString("yyyy-MM-dd")), ("$p", InvPartnerBox.Text.Trim()), ("$a", amt), ("$t", tax), ("$cs", checkStatus));
        QueueChange("invoices", new() { ["id"] = id, ["book_id"] = book, ["kind"] = kind, ["inv_no"] = InvNoBox.Text.Trim(), ["inv_date"] = DateTime.Now.ToString("yyyy-MM-dd"), ["partner_name"] = InvPartnerBox.Text.Trim(), ["amount"] = amt.ToString(System.Globalization.CultureInfo.InvariantCulture), ["tax"] = tax.ToString(System.Globalization.CultureInfo.InvariantCulture), ["voucher_id"] = "", ["check_status"] = checkStatus, ["check_period"] = "", ["checked_by"] = "" });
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
    void OnNewPayroll(object sender, RoutedEventArgs e) => SavePayroll(); // 第5批B：个税累计预扣+社保公积金自动计算保存
    async void OnCreateUser(object sender, RoutedEventArgs e)
    {
        // v0.4.5 修复：本机/局域网部署新建员工不再被「需联网」拦截——先自动重连服务器直接创建；
        // 真连不上时先在本机建好（可立即在本机登录、权限开关立即生效）并排队，联网同步后其他电脑可登录。
        if (!_isAdmin && !Can("users", "add")) { MessageBox.Show("仅管理员可新建员工（当前账号无员工管理权限）。"); return; }
        string username = NewUserBox.Text.Trim(), name = NewNameBox.Text.Trim();
        string password = NewPassBox.Text.Trim(); bool defaultPw = password == "";
        if (defaultPw) password = "123456";
        string roleId = NewRoleBox.Text.Trim() == "管理员" ? "role-admin" : "role-employee";
        if (username == "") { MessageBox.Show("请先填写员工账号（登录账号），再点「创建员工」。", "新建员工"); NewUserBox.Focus(); return; }
        if (QueryLocal("SELECT id FROM cache_users WHERE deleted=0").Count >= 200)
        { MessageBox.Show("员工已达上限 200 人，不能再新增。", "新建员工"); return; }
        if (name == "") name = username;
        if (QueryLocal("SELECT id FROM cache_users WHERE lower(username)=lower($u) AND deleted=0", ("$u", username)).Count > 0)
        { MessageBox.Show($"员工号「{username}」已存在，请换一个账号。", "新建员工"); return; }
        var perms = PermPairsFromChecks();
        string localId = Guid.NewGuid().ToString("N");
        var (online, reason) = await EnsureOnlineAsync();
        if (online)
        {
            try
            {
                var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/users/create")
                { Content = JsonContent.Create(new { username, name, password, role_id = roleId }) };
                req.Headers.Add("X-Token", _token);
                var r = await _http.SendAsync(req);
                var d = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement;
                if (d.GetProperty("ok").GetBoolean())
                {
                    string newId = d.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? localId : localId;
                    await PostUserPerms(newId); // 权限开关随新员工一并保存（全不勾也保存，开关为准）
                    SaveUserLocal(newId, username, name, Hash(password), roleId, perms);
                    ClearNewUserForm(); RefreshGrids();
                    MessageBox.Show($"员工「{name}」（账号 {username}）已创建并保存到服务器，可直接在员工电脑登录记账。" +
                        (defaultPw ? "\n初始密码为默认 123456，请让员工登录后立即修改。" : "") +
                        "\n权限开关已随员工保存（凭证审核/结账/导出/账套管理按勾选生效）。", "新建员工");
                    await SyncAsync();
                    return;
                }
                string err = d.TryGetProperty("err", out var er) ? er.GetString() ?? "服务器拒绝" : "服务器拒绝";
                MessageBox.Show("创建失败：" + err + "\n（如提示员工号已存在，请换账号；其他情况请确认服务器已启动后重试。）", "新建员工");
                return;
            }
            catch (Exception ex) { reason = "连接服务器失败：" + ex.Message; _token = ""; }
        }
        // 离线兜底：本机先建 + 排队同步（服务器收到 users 变更时一并落专属权限）
        SaveUserLocal(localId, username, name, Hash(password), roleId, perms);
        QueueChange("users", new() { ["id"] = localId, ["username"] = username, ["name"] = name,
            ["pass_hash"] = Hash(password), ["role_id"] = roleId, ["enabled"] = "1", ["perms_json"] = PermsJson(perms) });
        ClearNewUserForm(); RefreshGrids();
        MessageBox.Show($"员工「{name}」（账号 {username}）已在本机创建，权限开关已保存，本机可立即用该账号登录。" +
            (defaultPw ? "\n初始密码为默认 123456，请让员工登录后立即修改。" : "") +
            $"\n\n暂时还没同步到服务器，原因：{reason}。\n解决办法：确认服务器电脑已启动「夏种财务服务器管理/启动服务器」、登录页服务器地址正确（如 http://127.0.0.1:8866 或管理员电脑局域网 IP:8866），然后点顶栏「同步」——同步成功后员工即可在其他电脑登录。", "新建员工（本机已建，待同步）");
    }
    void ClearNewUserForm()
    {
        NewUserBox.Text = ""; NewNameBox.Text = ""; NewPassBox.Text = "";
        NewRoleBox.SelectedIndex = 0;
        foreach (var cb in PermChecks()) cb.IsChecked = true; // 新员工默认全开，管理员按需取消勾选
    }
    // v0.4.5 员工专属登录二维码/链接：只在「设置」页生成查看（创建员工不弹窗）
    byte[]? _empQrPng;
    async void OnEmpQrGen(object sender, RoutedEventArgs e)
    {
        if (!_isAdmin && !Can("users", "add")) { EmpQrMsg.Text = "仅管理员可生成员工登录二维码。"; return; }
        string sel = EmpQrUserBox.SelectedItem as string ?? "";
        string uname = sel.Split('（')[0].Trim();
        if (uname == "") { EmpQrMsg.Text = "请先选择员工。"; return; }
        var (online, reason) = await EnsureOnlineAsync();
        if (!online) { EmpQrMsg.Text = "生成二维码需连上服务器：" + reason + "。请确认服务器已启动后重试。"; return; }
        try
        {
            var req = new HttpRequestMessage(HttpMethod.Post, _server + "/api/qr/employee-link")
            { Content = JsonContent.Create(new { username = uname }) };
            req.Headers.Add("X-Token", _token);
            var d = JsonDocument.Parse(await (await _http.SendAsync(req)).Content.ReadAsStringAsync()).RootElement;
            if (!d.GetProperty("ok").GetBoolean()) { EmpQrMsg.Text = "生成失败：" + (d.TryGetProperty("err", out var er) ? er.GetString() : "服务器拒绝"); return; }
            string link = _server + "/#emp-login?token=" + d.GetProperty("token").GetString() + "&user=" + Uri.EscapeDataString(uname);
            EmpQrLinkBox.Text = link;
            using var gen = new QRCoder.QRCodeGenerator();
            using var data = gen.CreateQrCode(link, QRCoder.QRCodeGenerator.ECCLevel.M);
            _empQrPng = new QRCoder.PngByteQRCode(data).GetGraphic(8);
            var bmp = new BitmapImage();
            bmp.BeginInit(); bmp.StreamSource = new System.IO.MemoryStream(_empQrPng); bmp.CacheOption = BitmapCacheOption.OnLoad; bmp.EndInit();
            EmpQrImage.Source = bmp;
            EmpQrMsg.Text = $"已生成 {d.GetProperty("name").GetString()}（{uname}）专属二维码：一次性、7 天有效，重新生成旧码失效。把图片或链接发给该员工即可。";
        }
        catch (Exception ex) { EmpQrMsg.Text = "生成失败：" + ex.Message; }
    }
    void OnEmpQrCopy(object sender, RoutedEventArgs e)
    {
        if (EmpQrLinkBox.Text.Trim() == "") { EmpQrMsg.Text = "请先生成二维码/链接。"; return; }
        Clipboard.SetText(EmpQrLinkBox.Text.Trim());
        EmpQrMsg.Text = "登录链接已复制，可粘贴发给该员工。";
    }
    void OnEmpQrSave(object sender, RoutedEventArgs e)
    {
        if (_empQrPng == null) { EmpQrMsg.Text = "请先生成二维码。"; return; }
        var dlg = new SaveFileDialog { Filter = "PNG 图片 (*.png)|*.png", FileName = "员工登录二维码.png" };
        if (dlg.ShowDialog() == true) { System.IO.File.WriteAllBytes(dlg.FileName, _empQrPng); EmpQrMsg.Text = "二维码图片已保存：" + dlg.FileName; }
    }
    // 登录页：粘贴管理员发的员工链接免密登录并绑定本机
    async void OnEmpLinkLogin(object sender, RoutedEventArgs e)
    {
        var box = new TextBox { TextWrapping = TextWrapping.Wrap, Height = 80, Margin = new Thickness(12) };
        var okBtn = new Button { Content = "登录", Width = 100, Margin = new Thickness(12, 0, 12, 12), IsDefault = true };
        var panel = new StackPanel();
        panel.Children.Add(new TextBlock { Text = "粘贴管理员发的员工登录链接（扫码得到的链接也可粘贴）：", Margin = new Thickness(12, 12, 12, 0), TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(box); panel.Children.Add(okBtn);
        var win = new Window { Title = "员工链接登录", Width = 520, Height = 260, Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, Content = panel };
        okBtn.Click += (_, _) => win.DialogResult = true;
        if (win.ShowDialog() != true) return;
        string link = box.Text.Trim();
        string token = "", server = ServerBox.Text.Trim().TrimEnd('/');
        var m = System.Text.RegularExpressions.Regex.Match(link, @"token=([0-9a-fA-F]+)");
        if (m.Success) token = m.Groups[1].Value;
        var sm = System.Text.RegularExpressions.Regex.Match(link, @"^(https?://[^/#]+)");
        if (sm.Success) server = sm.Groups[1].Value;
        if (token == "") { LoginMsg.Text = "链接里没有找到登录令牌，请粘贴完整链接。"; return; }
        _server = server; ServerBox.Text = server;
        try
        {
            var resp = await _http.PostAsJsonAsync(_server + "/api/qr/employee-redeem",
                new { token, device_name = Environment.MachineName });
            var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()).RootElement;
            if (!doc.GetProperty("ok").GetBoolean()) { LoginMsg.Text = doc.GetProperty("err").GetString(); return; }
            _token = doc.GetProperty("token").GetString() ?? "";
            _user = doc.GetProperty("user").GetProperty("username").GetString() ?? "";
            _userId = doc.GetProperty("user").GetProperty("id").GetString()!;
            _isAdmin = doc.GetProperty("user").GetProperty("role_id").GetString() == "role-admin";
            _perms.Clear();
            if (doc.TryGetProperty("perms", out var pm))
                foreach (var pe in pm.EnumerateArray())
                    _perms.Add(pe.GetProperty("module").GetString() + ":" + pe.GetProperty("action").GetString());
            ExecLocal("INSERT INTO meta(k,v) VALUES('server',$v) ON CONFLICT(k) DO UPDATE SET v=$v", ("$v", _server));
            await SyncAsync();
            EnterMain("员工链接登录（已绑定本机）");
        }
        catch (Exception ex) { LoginMsg.Text = "链接登录失败：" + ex.Message + "。请确认服务器地址可达。"; }
    }
    // v0.4.5 新增醒目「新增员工」按钮：清空表单并定位到新建表单
    void OnAddEmployee(object sender, RoutedEventArgs e)
    {
        ShowPage("users");
        ClearNewUserForm();
        UsersGrid.SelectedIndex = -1;
        NewUserBox.Focus();
        UsersTitle.Text = "新建员工（填写账号/姓名/初始密码，勾好权限开关后点「创建员工」）";
    }
    async void OnBackup(object sender, RoutedEventArgs e)
    {
        if (!Can("backup", "add")) { MessageBox.Show("管理员未给你开通「备份恢复」权限。"); return; }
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
    static readonly string[] PageKeys = { "home", "bookset", "voucher", "ledger", "report", "invoice", "tax", "subject", "close", "users", "logs", "chat", "settings", "theme", "help", "arap", "stock", "payroll", "assets", "cashier", "aux", "budget", "contract", "expense", "approval", "dataapi" };
    FrameworkElement PageEl(string key) => (FrameworkElement)FindName("Page" + char.ToUpper(key[0]) + key[1..]);
    // v0.4.5：页面入口按权限开关限制（未勾选对应模块进不去）
    string? PagePermModule(string key) => key switch
    {
        "report" => "reports", "invoice" => "invoices", "tax" => "tax", "stock" => "inventory",
        "payroll" => "payroll", "assets" => "assets", "cashier" => "cashier", "budget" => "budget",
        "contract" => "contract", "expense" => "expense", "approval" => "approval", "dataapi" => "import",
        "users" => "users", "chat" => "chat", "settings" => "settings", _ => null
    };
    void ShowPage(string key)
    {
        var pm = PagePermModule(key);
        if (pm != null && !Can(pm, "view") && !(pm == "import" && Can("import", "add")) && !(pm == "users" && Can("users", "edit")) && !(pm == "settings" && Can("settings", "edit")))
        { MessageBox.Show("管理员未给你开通此功能权限，如需使用请联系管理员在「员工」页勾选对应权限开关。"); return; }
        _curPage = key;
        foreach (var k in PageKeys) PageEl(k).Visibility = k == key ? Visibility.Visible : Visibility.Collapsed;
        foreach (var child in NavPanel.Children)
            if (child is RadioButton rb) rb.IsChecked = (string)rb.Tag == key;
        NavLocateCurrent();
        if (key == "logs") OnRefreshLogs(this, new RoutedEventArgs());
        if (key == "chat") { _ = RefreshChatAsync(); StartChatTimer(); StartLan(); _ = RefreshWifiStatusAsync(); RefreshLanUi(); }
        if (key == "report") RefreshReports(CurBook());
        if (key == "close") RefreshCloseStatus(CurBook());
        if (key == "settings") _ = RefreshWifiStatusAsync();
        if (key == "settings" || key == "help") RefreshCustomShortcutLists();
        if (key == "assets") RefreshAssets(CurBook());
        if (key == "cashier") RefreshCashier(CurBook());
        if (key == "aux") RefreshAux(CurBook());
        if (key == "ledger") RefreshLedger(CurBook());
        if (key == "tax" || key == "invoice" || key == "arap") RefreshTaxArap(CurBook());
        if (key == "stock" || key == "payroll") RefreshStockPayroll(CurBook());
        if (key == "budget" || key == "contract") RefreshBudgetContract(CurBook());
        if (key == "expense" || key == "approval") RefreshExpenseApproval(CurBook());
    }
    void OnNav(object sender, RoutedEventArgs e) { if (sender is RadioButton rb) ShowPage((string)rb.Tag); }
    // v0.4.6 导航栏翻页（Han 2026-12-23，三端一致）：放不下时顶部▲上一页/底部▼下一页，翻 0.85 屏；
    // 到顶/到底禁用，无溢出隐藏，当前项自动定位；滚轮照常，不干扰点击。
    void OnNavPageUp(object sender, RoutedEventArgs e) { if (_ready) NavScroll.ScrollToVerticalOffset(Math.Max(0, NavScroll.VerticalOffset - NavScroll.ViewportHeight * 0.85)); }
    void OnNavPageDown(object sender, RoutedEventArgs e) { if (_ready) NavScroll.ScrollToVerticalOffset(NavScroll.VerticalOffset + NavScroll.ViewportHeight * 0.85); }
    void OnNavScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (!_ready) return;
        bool overflow = NavScroll.ExtentHeight > NavScroll.ViewportHeight + 4;
        NavPageUp.Visibility = NavPageDown.Visibility = overflow ? Visibility.Visible : Visibility.Collapsed;
        NavPageUp.IsEnabled = NavScroll.VerticalOffset > 2;
        NavPageDown.IsEnabled = NavScroll.VerticalOffset + NavScroll.ViewportHeight < NavScroll.ExtentHeight - 2;
    }
    void OnWindowSizeChanged(object sender, SizeChangedEventArgs e) { if (_ready) NavLocateCurrent(); }
    void NavLocateCurrent()
    {
        if (!_ready) return;
        foreach (var child in NavPanel.Children)
            if (child is RadioButton rb && rb.IsChecked == true) { rb.BringIntoView(); break; }
    }
    void OnQCard(object sender, RoutedEventArgs e) { if (sender is Button b) ShowPage((string)b.Tag); }
    void OnBigPlus(object sender, RoutedEventArgs e) => ShowPage("voucher");
    void OnGoArap(object sender, RoutedEventArgs e) => ShowPage("arap");
    void OnGoStock(object sender, RoutedEventArgs e) => ShowPage("stock");
    void OnGoPayroll(object sender, RoutedEventArgs e) => ShowPage("payroll");
    void OnGoAssets(object sender, RoutedEventArgs e) => ShowPage("assets");
    void OnGoCashier(object sender, RoutedEventArgs e) => ShowPage("cashier");
    void OnGoAux(object sender, RoutedEventArgs e) => ShowPage("aux");
    void OnGoBudget(object sender, RoutedEventArgs e) => ShowPage("budget");
    void OnGoContract(object sender, RoutedEventArgs e) => ShowPage("contract");
    void OnGoExpense(object sender, RoutedEventArgs e) => ShowPage("expense");
    void OnGoApproval(object sender, RoutedEventArgs e) => ShowPage("approval");
    void OnGoTax(object sender, RoutedEventArgs e) => ShowPage("tax");
    void OnGoInvoice(object sender, RoutedEventArgs e) => ShowPage("invoice");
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
        if (MonthCombo.SelectedItem is string m) { _curMonth = m; LedgerFromBox.Text = m; LedgerToBox.Text = m; ReportFromBox.Text = m; ReportToBox.Text = m; TaxFromBox.Text = m; TaxToBox.Text = m; if (CheckPeriodBox != null) CheckPeriodBox.Text = m; RefreshGrids(); }
    }
    void OnBookSearch(object sender, TextChangedEventArgs e) { if (!_ready) return; _bookKey = BookKeyBox.Text.Trim(); _bookPage = 1; RefreshGrids(); }
    void OnBookPrev(object sender, RoutedEventArgs e) { _bookPage--; RefreshGrids(); }
    void OnBookNext(object sender, RoutedEventArgs e) { _bookPage++; RefreshGrids(); }
    void OnEnterBook(object sender, RoutedEventArgs e)
    { if (sender is Button b) { _selBookId = (string)b.Tag; RefreshGrids(); ShowPage("home"); } }
    void OnEditBook(object sender, RoutedEventArgs e)
    {
        if (!Can("books", "edit") && !Can("books", "add")) { MessageBox.Show("无账套管理权限，不能编辑账套（请管理员在「员工」页勾选「账套管理」）。"); return; }
        if (sender is not Button b) return;
        var rows = QueryLocal("SELECT * FROM cache_books WHERE id=$id", ("$id", (string)b.Tag));
        if (rows.Count == 0) return;
        var r = rows[0]; _editBookId = (string)b.Tag;
        BookNameBox.Text = (string?)r["company"] ?? ""; BookTaxBox.Text = (string?)r["tax_no"] ?? "";
        BookYMBox.Text = (string?)r["start_ym"] ?? _curMonth; BookStdBox.Text = (string?)r["standard"] ?? "小企业会计准则";
        BookTaxpayerBox.Text = (string?)r["taxpayer_type"] == "一般纳税人" ? "一般纳税人" : "小规模纳税人";
        BookFormTitle.Text = "编辑账套"; BookSaveBtn.Content = "保存修改"; BookCancelBtn.Visibility = Visibility.Visible;
        AssignMsg.Text = "勾选负责此账套的员工后点「保存修改」。";
    }
    void OnCancelEditBook(object sender, RoutedEventArgs e)
    {
        _editBookId = ""; BookNameBox.Text = ""; BookTaxBox.Text = ""; BookIndBox.Text = ""; BookTaxpayerBox.Text = "小规模纳税人";
        BookFormTitle.Text = "新建账套"; BookSaveBtn.Content = "创建账套"; BookCancelBtn.Visibility = Visibility.Collapsed;
    }
    void OnToggleBook(object sender, RoutedEventArgs e)
    {
        if (!Can("books", "edit")) { MessageBox.Show("无账套管理权限，不能启用/停用账套（请管理员在「员工」页勾选「账套管理」）。"); return; }
        if (sender is not Button b) return;
        var rows = QueryLocal("SELECT * FROM cache_books WHERE id=$id", ("$id", (string)b.Tag));
        if (rows.Count == 0) return;
        var r = rows[0]; long en = Convert.ToInt64(r["enabled"] ?? 1L) == 1 ? 0 : 1;
        ExecLocal("UPDATE cache_books SET enabled=$e WHERE id=$id", ("$e", en), ("$id", (string)b.Tag));
        QueueChange("books", new() { ["id"] = (string)b.Tag, ["company"] = (string?)r["company"] ?? "", ["tax_no"] = (string?)r["tax_no"] ?? "", ["start_ym"] = (string?)r["start_ym"] ?? "", ["standard"] = (string?)r["standard"] ?? "", ["taxpayer_type"] = (string?)r["taxpayer_type"] == "一般纳税人" ? "一般纳税人" : "小规模纳税人", ["enabled"] = en.ToString() });
        RefreshGrids();
    }
    void OnDeleteBook(object sender, RoutedEventArgs e)
    {
        if (!Can("books", "delete")) { MessageBox.Show("无账套管理权限，不能删除账套（请管理员在「员工」页勾选「账套管理」）。"); return; }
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
        if (!Can("books", "edit") && !Can("books", "add")) { MessageBox.Show("无账套管理权限，不能修改账套信息（请管理员在「员工」页勾选「账套管理」）。"); return; }
        string cur = CurBook(); if (cur == "") { MessageBox.Show("请先新建账套"); return; }
        var rows = QueryLocal("SELECT * FROM cache_books WHERE id=$id", ("$id", cur));
        if (rows.Count == 0) return;
        string name = CoNameBox.Text.Trim(); if (name == "") { MessageBox.Show("请输入公司名称"); return; }
        ExecLocal("UPDATE cache_books SET company=$c, start_ym=$ym, standard=$s WHERE id=$id",
            ("$c", name), ("$ym", CoYMBox.Text.Trim()), ("$s", CoStdBox.Text.Trim()), ("$id", cur));
        QueueChange("books", new() { ["id"] = cur, ["company"] = name, ["tax_no"] = (string?)rows[0]["tax_no"] ?? "", ["start_ym"] = CoYMBox.Text.Trim(), ["standard"] = CoStdBox.Text.Trim(), ["taxpayer_type"] = (string?)rows[0]["taxpayer_type"] == "一般纳税人" ? "一般纳税人" : "小规模纳税人", ["enabled"] = "1" });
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
        if (!Can("backup", "edit")) { MessageBox.Show("管理员未给你开通「备份恢复」权限。"); return; }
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
    bool ExportAllowed()
    {
        if (Can("export", "add") || Can("export", "view")) return true;
        MessageBox.Show("无导出权限（请管理员在「员工」页选中你并勾选「导出」开关后保存，重新登录生效）。", "导出受限");
        return false;
    }
    void ExportCsv(string title, string[] headers, IEnumerable<string[]> rows)
    {
        if (!ExportAllowed()) return;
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
        var rows = QueryLocal("SELECT kind, inv_date, inv_no, partner_name, amount, tax, COALESCE(check_status,'未勾选') AS check_status, COALESCE(check_period,'') AS check_period FROM cache_invoices WHERE deleted=0 AND book_id=$b ORDER BY inv_date", ("$b", CurBook()));
        ExportCsv("发票台账", new[] { "类型", "日期", "号码", "对方", "金额", "税额", "勾选状态", "勾选所属期" },
            rows.Select(d => new[] { (string?)d["kind"] == "in" ? "进项" : "销项", $"{d["inv_date"]}", $"{d["inv_no"]}", $"{d["partner_name"]}", $"{d["amount"]}", $"{d["tax"]}", (string?)d["kind"] == "in" ? $"{d["check_status"]}" : "", $"{d["check_period"]}" }));
    }
    void OnExportBalance(object sender, RoutedEventArgs e) => OnExportLedgerCsv(sender, e); // 旧入口兼容
    void OnRefreshBalance(object sender, RoutedEventArgs e) => RefreshLedger(CurBook());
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
        ("2202","应付账款","贷"),("2211","应付职工薪酬","贷"),("2221","应交税费","贷"),("2241","其他应付款","贷"),("3001","实收资本","贷"),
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
        if (BtnSaveTemplate != null) BtnSaveTemplate.IsEnabled = Can("vouchers", "add") || Can("vouchers", "edit");
        if (BtnCopyVoucher != null) BtnCopyVoucher.IsEnabled = Can("vouchers", "add") || Can("vouchers", "edit");
        if (BtnReverseVoucher != null) BtnReverseVoucher.IsEnabled = Can("vouchers", "audit");
        if (BtnBatchAudit != null) BtnBatchAudit.IsEnabled = Can("vouchers", "audit");
        if (BtnBatchPost != null) BtnBatchPost.IsEnabled = Can("vouchers", "audit");
        if (BtnUnpost != null) BtnUnpost.IsEnabled = _isAdmin;
        if (BtnCloseMonth != null) BtnCloseMonth.IsEnabled = Can("close", "edit");
        if (BtnReopenMonth != null) BtnReopenMonth.IsEnabled = _isAdmin || Can("close", "delete");
        if (BtnBsExcel != null) BtnBsExcel.IsEnabled = Can("export", "view") || Can("export", "add");
        if (BtnPlExcel != null) BtnPlExcel.IsEnabled = Can("export", "view") || Can("export", "add");
        bool repEdit = Can("reports", "add") || Can("reports", "edit");
        if (BtnCfAdjustSave != null) BtnCfAdjustSave.IsEnabled = repEdit;
        if (BtnCfAdjustClear != null) BtnCfAdjustClear.IsEnabled = repEdit;
        if (BtnCustomSave != null) BtnCustomSave.IsEnabled = repEdit;
        if (BtnCustomDelete != null) BtnCustomDelete.IsEnabled = repEdit || Can("reports", "delete");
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
        // 补功能第4批：税务调整/勾选/纳税人类型/核销/反核销权限门控（服务器同步守卫同口径）
        bool taxEdit = Can("tax", "add") || Can("tax", "edit");
        if (BtnTaxAdjustSave != null) BtnTaxAdjustSave.IsEnabled = taxEdit;
        if (BtnTaxAdjustClear != null) BtnTaxAdjustClear.IsEnabled = taxEdit;
        if (BtnTaxRateSave != null) BtnTaxRateSave.IsEnabled = taxEdit;
        if (BtnSaveTaxpayer != null) BtnSaveTaxpayer.IsEnabled = Can("books", "add") || Can("books", "edit");
        bool invEdit = Can("invoices", "add") || Can("invoices", "edit") || taxEdit;
        if (BtnCheckSelected != null) BtnCheckSelected.IsEnabled = invEdit;
        if (BtnDeductSelected != null) BtnDeductSelected.IsEnabled = invEdit;
        if (BtnUncheckSelected != null) BtnUncheckSelected.IsEnabled = invEdit;
        if (BtnImportCheckCsv != null) BtnImportCheckCsv.IsEnabled = invEdit;
        bool arapEdit = Can("ar_ap", "add") || Can("ar_ap", "edit");
        if (BtnNewArap != null) BtnNewArap.IsEnabled = arapEdit;
        if (BtnSettleSelected != null) BtnSettleSelected.IsEnabled = arapEdit;
        if (BtnSettleEarliest != null) BtnSettleEarliest.IsEnabled = arapEdit;
        if (BtnReverseSettle != null) BtnReverseSettle.IsEnabled = Can("ar_ap", "delete");
        if (BtnReverseSettleBatch != null) BtnReverseSettleBatch.IsEnabled = Can("ar_ap", "delete");
        // 补功能第5批：库存单据/盘点/工资权限门控（服务器守卫同口径；审核需 audit，管理员默认有）
        bool stockEdit = Can("inventory", "add") || Can("inventory", "edit");
        if (BtnStockMethodSave != null) BtnStockMethodSave.IsEnabled = stockEdit;
        if (BtnStockSafetySave != null) BtnStockSafetySave.IsEnabled = stockEdit;
        if (BtnStockAddLine != null) BtnStockAddLine.IsEnabled = stockEdit;
        if (BtnStockSaveDoc != null) BtnStockSaveDoc.IsEnabled = stockEdit;
        if (BtnStockAuditDoc != null) BtnStockAuditDoc.IsEnabled = Can("inventory", "audit");
        if (BtnStockDeleteDoc != null) BtnStockDeleteDoc.IsEnabled = stockEdit;
        if (BtnStocktakeFill != null) BtnStocktakeFill.IsEnabled = stockEdit;
        if (BtnStocktakeSave != null) BtnStocktakeSave.IsEnabled = stockEdit;
        if (BtnStocktakeAudit != null) BtnStocktakeAudit.IsEnabled = Can("inventory", "audit");
        if (BtnStocktakeDelete != null) BtnStocktakeDelete.IsEnabled = stockEdit;
        bool payEdit = Can("payroll", "add") || Can("payroll", "edit");
        if (BtnPaySettingsSave != null) BtnPaySettingsSave.IsEnabled = payEdit;
        if (BtnPayEmpSave != null) BtnPayEmpSave.IsEnabled = payEdit;
        if (BtnPayEmpDelete != null) BtnPayEmpDelete.IsEnabled = payEdit;
        if (BtnNewPayroll != null) BtnNewPayroll.IsEnabled = payEdit;
        if (BtnPayAudit != null) BtnPayAudit.IsEnabled = Can("payroll", "audit");
        if (BtnPayVoucher != null) BtnPayVoucher.IsEnabled = Can("payroll", "edit") || Can("vouchers", "add");
        // 补功能第6批A：预算/合同权限门控（服务器守卫同口径；删除需 delete，管理员默认有）
        bool budgetEdit = Can("budget", "add") || Can("budget", "edit");
        if (BtnBudgetSave != null) BtnBudgetSave.IsEnabled = budgetEdit;
        if (BtnBudgetSpread != null) BtnBudgetSpread.IsEnabled = budgetEdit;
        if (BtnBudgetDelete != null) BtnBudgetDelete.IsEnabled = Can("budget", "delete");
        bool contractEdit = Can("contract", "add") || Can("contract", "edit");
        if (BtnContractSave != null) BtnContractSave.IsEnabled = contractEdit;
        if (BtnContractDelete != null) BtnContractDelete.IsEnabled = Can("contract", "delete");
        if (BtnPlanAdd != null) BtnPlanAdd.IsEnabled = contractEdit;
        if (BtnPlanRegister != null) BtnPlanRegister.IsEnabled = contractEdit;
        if (BtnPlanDelete != null) BtnPlanDelete.IsEnabled = Can("contract", "delete");
        // 补功能第6批B：报销/审批权限门控（审批同意/驳回由审批链指定人操作，服务器校验，不按模块权限禁用）
        bool expenseEdit = Can("expense", "add") || Can("expense", "edit");
        if (BtnExpenseAddLine != null) BtnExpenseAddLine.IsEnabled = expenseEdit;
        if (BtnExpenseRemoveLine != null) BtnExpenseRemoveLine.IsEnabled = expenseEdit;
        if (BtnExpenseSave != null) BtnExpenseSave.IsEnabled = expenseEdit;
        if (BtnExpenseSubmit != null) BtnExpenseSubmit.IsEnabled = expenseEdit;
        if (BtnExpenseVoucher != null) BtnExpenseVoucher.IsEnabled = expenseEdit || Can("vouchers", "add");
        if (BtnExpenseDelete != null) BtnExpenseDelete.IsEnabled = Can("expense", "delete");
        bool approvalEdit = _isAdmin || Can("approval", "add") || Can("approval", "edit");
        if (BtnApprovalFlowSave != null) BtnApprovalFlowSave.IsEnabled = approvalEdit;
        if (BtnApprovalStepAdd != null) BtnApprovalStepAdd.IsEnabled = approvalEdit;
        if (BtnApprovalStepRemove != null) BtnApprovalStepRemove.IsEnabled = approvalEdit;
        if (BtnSubmitVoucherApproval != null) BtnSubmitVoucherApproval.IsEnabled = Can("vouchers", "add") || Can("vouchers", "edit");
        // v0.4.5 权限开关全套：导航入口禁用 + 数据导入/备份/员工/聊天/设置功能拦截
        if (NavPanel != null)
            foreach (var child in NavPanel.Children)
                if (child is RadioButton rb && rb.Tag is string tag)
                {
                    var pm = PagePermModule(tag);
                    rb.IsEnabled = pm == null || Can(pm, "view") || (pm == "import" && Can("import", "add"))
                        || (pm == "users" && Can("users", "edit")) || (pm == "settings" && Can("settings", "edit"));
                }
        bool canImport = Can("import", "add");
        if (BtnImportVouchers != null) BtnImportVouchers.IsEnabled = BtnImportVouchers.IsEnabled && canImport;
        if (BtnImportEInvoice != null) BtnImportEInvoice.IsEnabled = BtnImportEInvoice.IsEnabled && canImport;
        if (BtnImportStatement != null) BtnImportStatement.IsEnabled = BtnImportStatement.IsEnabled && canImport;
        if (BtnImportCheckCsv != null) BtnImportCheckCsv.IsEnabled = BtnImportCheckCsv.IsEnabled && canImport;
        if (BtnSaveSubject != null) BtnSaveSubject.IsEnabled = Can("subjects", "edit");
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
        RefreshReportExtensions(book);
    }
    void ExportExcel(string title, string[] headers, List<string[]> rows)
    {
        if (!ExportAllowed()) return;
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
    // ===== 补功能第3批：报表扩展（现金流量表会小企03 / 科目汇总表 / 自定义报表公式取数）=====
    // 口径与服务器 /api/reports/* 一致：全部未删除凭证（含草稿）；期初=科目期初（按方向带符号）+起始期以前分录。
    // 现金流量表直接法：期间内含现金类分录（1001/1002 含下级）的凭证按对方科目逐行归类，手工调整存服务器同步。
    static readonly (string key, string cat, string name, bool inflow)[] CfDetailLines =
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
    static string CfClassify(string code, double flow, string name = "")
    {
        bool P(params string[] ps) => ps.Any(p => code.StartsWith(p));
        if (P("5001", "5051", "6001", "6051", "1122", "2203")) return "1";
        if (P("2211")) return "5";
        // 销项税是销售收款的一部分（含税现金）、进项税是采购付款的一部分，不能归"支付的税费"（与服务器同口径）
        if (P("2221")) return name.Contains("销项") ? "1" : name.Contains("进项") && !name.Contains("转出") ? "4" : "6";
        if (P("5801", "6801")) return "6";
        if (P("1401", "1402", "1403", "1405", "1411", "4001", "4101", "2202", "1123", "5401", "5402")) return "4";
        if (P("1101", "1501", "1502", "1503", "1511")) return flow >= 0 ? "10" : "14";
        if (P("5111", "6111")) return "11";
        if (P("1602", "1603", "1606")) return "12";
        if (P("1601", "1604", "1701", "1702", "1801")) return flow >= 0 ? "12" : "15";
        if (P("2001", "2501")) return flow >= 0 ? "18" : "21";
        if (P("3001")) return flow >= 0 ? "19" : "23";
        if (P("3104", "2231")) return "23";
        if (P("5603", "6603")) return "22";
        return flow >= 0 ? "2" : "7";
    }
    static bool IsCashCode(string code) => code.StartsWith("1001") || code.StartsWith("1002");
    (string from, string to, string err) ReportPeriod()
    {
        if (ReportFromBox == null) return (_curMonth, _curMonth, "");
        if (ReportFromBox.Text.Trim() == "") ReportFromBox.Text = _curMonth;
        if (ReportToBox.Text.Trim() == "") ReportToBox.Text = ReportFromBox.Text.Trim();
        string from = ReportFromBox.Text.Trim(), to = ReportToBox.Text.Trim();
        if (!ValidYm(from) || !ValidYm(to)) return (from, to, "期间格式应为 yyyy-MM（如 2026-01）");
        if (string.CompareOrdinal(from, to) > 0) return (from, to, "起始期间不能晚于结束期间");
        return (from, to, "");
    }
    string ReportPeriodText() { var (f, t, _) = ReportPeriod(); return f == t ? f : f + " 至 " + t; }
    void OnReportNav(object sender, RoutedEventArgs e)
    {
        if (sender is not Button b) return;
        FrameworkElement? card = (string?)b.Tag switch
        {
            "bs" => CardBs, "pl" => CardPl, "cf" => CardCf, "summary" => CardSummary, "custom" => CardCustom, _ => null
        };
        card?.BringIntoView();
    }
    void OnReportQuery(object sender, RoutedEventArgs e)
    {
        var (_, _, err) = ReportPeriod();
        if (err != "") { MessageBox.Show(err, "报表查询"); return; }
        RefreshReports(CurBook());
    }
    (string title, string[] headers, List<string[]> rows, string err) BuildCashflow(string book, string from, string to)
    {
        string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
        if (book == "") return ("", noH, noR, "请先新建/选择账套");
        if (!ValidYm(from) || !ValidYm(to)) return ("", noH, noR, "期间格式应为 yyyy-MM（如 2026-01）");
        if (string.CompareOrdinal(from, to) > 0) return ("", noH, noR, "起始期间不能晚于结束期间");
        var bookRow = QueryLocal("SELECT company FROM cache_books WHERE id=$b AND deleted=0", ("$b", book));
        if (bookRow.Count == 0) return ("", noH, noR, "账套不存在");
        string company = (string?)bookRow[0]["company"] ?? "";
        var subjects = QueryLocal("SELECT code, direction, COALESCE(opening,0) AS opening FROM cache_subjects WHERE book_id=$b AND deleted=0", ("$b", book));
        var lines = QueryLocal("SELECT v.id AS vid, v.ym, l.subject_code AS code, l.subject_name AS name, l.debit, l.credit FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b", ("$b", book));
        string S(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
        double N(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
        double cashOpening = subjects.Where(x => IsCashCode(S(x, "code"))).Sum(x => N(x, "opening") * (S(x, "direction") == "贷" ? -1 : 1));
        double beginCash = cashOpening + lines.Where(x => IsCashCode(S(x, "code")) && string.CompareOrdinal(S(x, "ym"), from) < 0).Sum(x => N(x, "debit") - N(x, "credit"));
        double bookEndCash = cashOpening + lines.Where(x => IsCashCode(S(x, "code")) && string.CompareOrdinal(S(x, "ym"), to) <= 0).Sum(x => N(x, "debit") - N(x, "credit"));
        var auto = CfDetailLines.ToDictionary(d => d.key, _ => 0.0);
        foreach (var g in lines.Where(x => string.CompareOrdinal(S(x, "ym"), from) >= 0 && string.CompareOrdinal(S(x, "ym"), to) <= 0).GroupBy(x => S(x, "vid")))
        {
            var gl = g.ToList();
            if (!gl.Any(x => IsCashCode(S(x, "code")))) continue;
            foreach (var l in gl.Where(x => !IsCashCode(S(x, "code"))))
            {
                double flow = -(N(l, "debit") - N(l, "credit"));
                if (flow == 0) continue;
                string key = CfClassify(S(l, "code"), flow, S(l, "name"));
                var def = CfDetailLines.First(d => d.key == key);
                auto[key] += def.inflow ? flow : -flow;
            }
        }
        var adj = new Dictionary<string, double>();
        foreach (var r in QueryLocal("SELECT line_key, amount FROM cache_cashflow_adjustments WHERE book_id=$b AND period_key=$p AND deleted=0", ("$b", book), ("$p", from + "_" + to)))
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
            string src = a == 0 ? "自动归类" : Math.Abs(auto[key]) < 0.005 ? $"手工调整 {Money(a)}" : $"自动 {Money(auto[key])} + 手工调整 {Money(a)}";
            rows.Add(new[] { d.cat, d.name, key, Money(Amt(key)), src });
        }
        void Total(string cat, string name, string key, double amt, string src = "") => rows.Add(new[] { cat, name, key, Money(amt), src });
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
        rows.Add(new[] { "现金勾稽", "校验：期末现金与1001+1002科目余额核对", "—", Money(diff),
            Math.Abs(diff) < 0.01 ? $"✓ 勾稽相符（科目期末余额 {Money(bookEndCash)}）" : $"⚠ 差异 {Money(diff)}（科目期末余额 {Money(bookEndCash)}；请查手工调整或借贷不平的草稿凭证）" });
        string periodText = from == to ? from : from + " 至 " + to;
        return ($"现金流量表（会小企03表）（{company} · {periodText}）", new[] { "类别", "项目", "行次", "金额", "来源/说明" }, rows, "");
    }
    (string title, string[] headers, List<string[]> rows, string err) BuildSubjectSummary(string book, string from, string to)
    {
        string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
        if (book == "") return ("", noH, noR, "请先新建/选择账套");
        if (!ValidYm(from) || !ValidYm(to)) return ("", noH, noR, "期间格式应为 yyyy-MM（如 2026-01）");
        if (string.CompareOrdinal(from, to) > 0) return ("", noH, noR, "起始期间不能晚于结束期间");
        var bookRow = QueryLocal("SELECT company FROM cache_books WHERE id=$b AND deleted=0", ("$b", book));
        if (bookRow.Count == 0) return ("", noH, noR, "账套不存在");
        string company = (string?)bookRow[0]["company"] ?? "";
        var subjName = QueryLocal("SELECT code, name FROM cache_subjects WHERE book_id=$b AND deleted=0", ("$b", book))
            .GroupBy(x => (string?)x["code"] ?? "").ToDictionary(g => g.Key, g => (string?)g.First()["name"] ?? "");
        var lines = QueryLocal("SELECT v.id AS vid, l.subject_code AS code, l.subject_name AS name, l.debit, l.credit FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND v.ym>=$f AND v.ym<=$t", ("$b", book), ("$f", from), ("$t", to));
        string S(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
        double N(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
        var rows = new List<string[]>();
        double tDr = 0, tCr = 0;
        foreach (var g in lines.GroupBy(x => S(x, "code")).OrderBy(g => g.Key))
        {
            double dr = g.Sum(x => N(x, "debit")), cr = g.Sum(x => N(x, "credit"));
            tDr += dr; tCr += cr;
            string name = subjName.TryGetValue(g.Key, out var sn) && sn != "" ? sn : S(g.First(), "name");
            rows.Add(new[] { g.Key, name, SubjCat(g.Key), Money(dr), Money(cr), Money(dr - cr), dr - cr > 0.004 ? "借" : dr - cr < -0.004 ? "贷" : "平" });
        }
        int vcount = lines.Select(x => S(x, "vid")).Distinct().Count();
        rows.Add(new[] { "", $"合计（{vcount} 张凭证）", "", Money(tDr), Money(tCr), Money(tDr - tCr), "" });
        rows.Add(new[] { "", Math.Abs(tDr - tCr) < 0.01 ? "校验：借方合计 = 贷方合计 ✓ 平衡" : "校验：借贷不平衡 ⚠ 请查借贷不平的草稿凭证", "", Money(tDr - tCr), "", "", "" });
        string periodText = from == to ? from : from + " 至 " + to;
        return ($"科目汇总表（{company} · {periodText}）", new[] { "科目编码", "科目名称", "类别", "借方发生额", "贷方发生额", "净发生额（借-贷）", "方向" }, rows, "");
    }
    // 自定义报表公式取数（与服务器 CalcCustomReportSrv 同一语法/口径）
    (List<string[]> rows, List<string> errors) CalcCustomReport(string book, string from, string to, List<(string name, string formula)> defs)
    {
        var rows = new List<string[]>(); var errors = new List<string>();
        var subjects = QueryLocal("SELECT code, direction, COALESCE(opening,0) AS opening FROM cache_subjects WHERE book_id=$b AND deleted=0", ("$b", book));
        var lines = QueryLocal("SELECT v.ym, l.subject_code AS code, l.debit, l.credit FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b", ("$b", book));
        string S(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
        double N(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
        bool Match(string code, string a, string b) => b == "" ? code.StartsWith(a)
            : string.CompareOrdinal(code, a) >= 0 && (string.CompareOrdinal(code, b) <= 0 || code.StartsWith(b));
        double FuncVal(string fn, string arg)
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
                _ => ml.Where(InP).Sum(x => N(x, "debit") - N(x, "credit")),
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
                    return FuncVal(fnKey, arg);
                }
                throw new Exception($"第 {pos + 1} 个字符「{c}」无法识别");
            }
            try
            {
                double v = ParseExpr(); Skip();
                if (pos < f.Length) throw new Exception($"第 {pos + 1} 个字符起「{f[pos..]}」多余，请检查运算符/括号");
                values.Add(v);
                rows.Add(new[] { rowNo.ToString(), name, formula, Money(v) });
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
    void RefreshReportExtensions(string book)
    {
        if (CfGrid == null || SummaryGrid == null || CustomPreviewGrid == null) return;
        var (from, to, perr) = ReportPeriod();
        (string title, string[] headers, List<string[]> rows, string err) cf = perr != "" ? ("", Array.Empty<string>(), new List<string[]>(), perr) : BuildCashflow(book, from, to);
        CfTitle.Text = cf.err == "" ? cf.title : "现金流量表（会小企03表）";
        if (cf.err != "") CfHint.Text = cf.err;
        CfGrid.ItemsSource = ToDataTable(cf.headers.Length > 0 ? cf.headers : new[] { "类别", "项目", "行次", "金额", "来源/说明" }, cf.rows).DefaultView;
        (string title, string[] headers, List<string[]> rows, string err) sm = perr != "" ? ("", Array.Empty<string>(), new List<string[]>(), perr) : BuildSubjectSummary(book, from, to);
        SummaryTitle.Text = sm.err == "" ? sm.title : "科目汇总表";
        if (sm.err != "") SummaryHint.Text = sm.err;
        SummaryGrid.ItemsSource = ToDataTable(sm.headers.Length > 0 ? sm.headers : new[] { "科目编码", "科目名称", "类别", "借方发生额", "贷方发生额", "净发生额（借-贷）", "方向" }, sm.rows).DefaultView;
        EnsureCustomDesign();
        FillCustomTemplates(book);
        RefreshCustomPreview(book, notify: false);
    }
    void EnsureCustomDesign()
    {
        if (_customDesignDt != null) return;
        _customDesignDt = new DataTable();
        _customDesignDt.Columns.Add("行名", typeof(string));
        _customDesignDt.Columns.Add("公式", typeof(string));
        _customDesignDt.Rows.Add("货币资金（库存现金+银行存款）", "期末余额(1001:1002)");
        _customDesignDt.Rows.Add("应收账款期末余额", "期末余额(1122)");
        _customDesignDt.Rows.Add("本期营业收入", "-(净发生(5001)+净发生(5051))");
        _customDesignDt.Rows.Add("本期期间费用", "净发生(5601)+净发生(5602)+净发生(5603)");
        _customDesignDt.Rows.Add("本期利润估算（收入-费用）", "行(3)-行(4)");
        CustomDesignGrid.ItemsSource = _customDesignDt.DefaultView;
    }
    List<(string name, string formula)> CustomDesignRows()
    {
        EnsureCustomDesign();
        CustomDesignGrid.CommitEdit(DataGridEditingUnit.Row, true);
        var defs = new List<(string, string)>();
        foreach (DataRow r in _customDesignDt!.Rows)
        {
            if (r.RowState == DataRowState.Deleted) continue;
            defs.Add(((r["行名"]?.ToString() ?? "").Trim(), (r["公式"]?.ToString() ?? "").Trim()));
        }
        return defs;
    }
    void FillCustomTemplates(string book)
    {
        if (CustomTemplateBox == null) return;
        string keep = CustomTemplateBox.Text;
        var rows = book == "" ? new List<Dictionary<string, object?>>()
            : QueryLocal("SELECT id, name FROM cache_report_templates WHERE book_id=$b AND deleted=0 ORDER BY name", ("$b", book));
        _customTemplateIds = rows.Select(r => (string)r["id"]!).ToList();
        CustomTemplateBox.Items.Clear();
        foreach (var r in rows) CustomTemplateBox.Items.Add(new ComboBoxItem { Content = (string?)r["name"] ?? "", Tag = (string)r["id"]! });
        CustomTemplateBox.Text = keep;
    }
    (string id, string name) SelectedCustomTemplate()
    {
        if (CustomTemplateBox.SelectedItem is ComboBoxItem it && it.Tag is string id && CustomTemplateBox.Text.Trim() == (string?)it.Content)
            return (id, CustomTemplateBox.Text.Trim());
        string name = CustomTemplateBox.Text.Trim();
        var rows = QueryLocal("SELECT id FROM cache_report_templates WHERE book_id=$b AND name=$n AND deleted=0", ("$b", CurBook()), ("$n", name));
        return (rows.Count > 0 ? (string)rows[0]["id"]! : "", name);
    }
    (List<string[]> rows, List<string> errors) RefreshCustomPreview(string book, bool notify)
    {
        var (from, to, perr) = ReportPeriod();
        if (perr != "" || book == "")
        {
            if (notify) MessageBox.Show(perr != "" ? perr : "请先新建/选择账套", "自定义报表");
            CustomPreviewGrid.ItemsSource = ToDataTable(new[] { "行号", "行名", "公式", "金额" }, new List<string[]>()).DefaultView;
            return (new List<string[]>(), new List<string> { perr });
        }
        var defs = CustomDesignRows();
        var (rows, errors) = CalcCustomReport(book, from, to, defs);
        CustomPreviewGrid.ItemsSource = ToDataTable(new[] { "行号", "行名", "公式", "金额" }, rows).DefaultView;
        if (errors.Count > 0)
        {
            CustomHint.Text = "公式有误（共 " + errors.Count + " 行）：" + string.Join("；", errors.Take(5)) + (errors.Count > 5 ? "……" : "");
            if (notify) MessageBox.Show(string.Join("\n", errors), "自定义报表公式错误");
        }
        else CustomHint.Text = $"计算完成（{ReportPeriodText()}，共 {rows.Count} 行，无公式错误）。函数：期初余额/期末余额/借方发生/贷方发生/净发生（QC/QM/JF/DF/FS），区间如 期末余额(1001:1002)，行(1) 引用前面行，余额借正贷负。";
        return (rows, errors);
    }
    string CustomReportTitle()
    {
        string name = CustomTemplateBox.Text.Trim();
        return (name == "" ? "自定义报表" : name) + "（" + CurBookName() + " · " + ReportPeriodText() + "）";
    }
    void OnCustomCalc(object sender, RoutedEventArgs e) => RefreshCustomPreview(CurBook(), notify: true);
    void OnCustomAddRow(object sender, RoutedEventArgs e)
    {
        EnsureCustomDesign();
        _customDesignDt!.Rows.Add("", "");
        CustomDesignGrid.SelectedIndex = _customDesignDt.Rows.Count - 1;
    }
    void OnCustomDelRow(object sender, RoutedEventArgs e)
    {
        EnsureCustomDesign();
        if (CustomDesignGrid.SelectedItem is DataRowView drv) drv.Row.Delete();
        else { MessageBox.Show("请先在设计表格中选中要删除的行"); return; }
        RefreshCustomPreview(CurBook(), notify: false);
    }
    void OnCustomNew(object sender, RoutedEventArgs e)
    {
        _customDesignDt = null;
        EnsureCustomDesign();
        CustomTemplateBox.Text = "";
        RefreshCustomPreview(CurBook(), notify: false);
    }
    void OnCustomLoad(object sender, RoutedEventArgs e)
    {
        var (id, name) = SelectedCustomTemplate();
        if (id == "") { MessageBox.Show("请先在「已保存模板」中选择要载入的报表"); return; }
        var rows = QueryLocal("SELECT rows_json FROM cache_report_templates WHERE id=$id AND deleted=0", ("$id", id));
        if (rows.Count == 0) { MessageBox.Show("模板不存在（可能已被删除，请同步后重试）"); return; }
        try
        {
            var defs = new List<(string, string)>();
            using var doc = JsonDocument.Parse((string?)rows[0]["rows_json"] ?? "[]");
            foreach (var it in doc.RootElement.EnumerateArray())
                defs.Add((it.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "", it.TryGetProperty("formula", out var f) ? f.GetString() ?? "" : ""));
            _customDesignDt = new DataTable();
            _customDesignDt.Columns.Add("行名", typeof(string));
            _customDesignDt.Columns.Add("公式", typeof(string));
            foreach (var d in defs) _customDesignDt.Rows.Add(d.Item1, d.Item2);
            if (defs.Count == 0) _customDesignDt.Rows.Add("", "");
            CustomDesignGrid.ItemsSource = _customDesignDt.DefaultView;
            CustomTemplateBox.Text = name;
            RefreshCustomPreview(CurBook(), notify: true);
        }
        catch (Exception ex) { MessageBox.Show("模板数据损坏，无法载入：" + ex.Message); }
    }
    async void OnCustomSave(object sender, RoutedEventArgs e)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        string name = CustomTemplateBox.Text.Trim();
        if (name == "") { MessageBox.Show("请先在「已保存模板」框输入报表名称再保存"); return; }
        var defs = CustomDesignRows();
        if (defs.Count == 0) { MessageBox.Show("报表至少要有一行（行名+公式）"); return; }
        if (defs.Count > 200) { MessageBox.Show("报表行数不能超过 200 行"); return; }
        if (defs.Any(d => d.name == "" && d.formula == "")) { MessageBox.Show("有空白行（行名与公式都空），请删除或填写后再保存"); return; }
        var (_, errors) = RefreshCustomPreview(book, notify: false);
        if (errors.Count > 0 && MessageBox.Show("公式有 " + errors.Count + " 行错误：\n" + string.Join("\n", errors) + "\n\n仍要保存模板吗？", "自定义报表", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (!string.IsNullOrEmpty(_token))
        {
            var doc = await ApiPost("/api/report-templates/save", new { book_id = book, name, rows = defs.Select(d => new { name = d.name, formula = d.formula }).ToArray() });
            if (doc == null) return;
            await SyncAsync();
            MessageBox.Show("自定义报表模板「" + name + "」已保存到服务器，多台电脑同步可见。");
        }
        else
        {
            var exist = QueryLocal("SELECT id FROM cache_report_templates WHERE book_id=$b AND name=$n AND deleted=0", ("$b", book), ("$n", name));
            string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
            string rowsJson = JsonSerializer.Serialize(defs.Select(d => new { name = d.name, formula = d.formula }));
            ExecLocal("INSERT INTO cache_report_templates(id,book_id,name,rows_json,maker,version,deleted) VALUES($id,$b,$n,$rj,$m,1,0) ON CONFLICT(id) DO UPDATE SET name=$n,rows_json=$rj,maker=$m,deleted=0",
                ("$id", id), ("$b", book), ("$n", name), ("$rj", rowsJson), ("$m", _user));
            QueueChange("report_templates", new() { ["id"] = id, ["book_id"] = book, ["name"] = name, ["rows_json"] = rowsJson, ["maker"] = _user });
            MessageBox.Show("离线已保存模板「" + name + "」到本机，联网同步后上传服务器。");
        }
        RefreshReports(book);
        CustomTemplateBox.Text = name;
    }
    async void OnCustomDelete(object sender, RoutedEventArgs e)
    {
        var (id, name) = SelectedCustomTemplate();
        if (id == "") { MessageBox.Show("请先在「已保存模板」中选择要删除的报表"); return; }
        if (MessageBox.Show($"确定删除自定义报表模板「{name}」？", "自定义报表", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        if (!string.IsNullOrEmpty(_token))
        {
            var doc = await ApiPost("/api/report-templates/delete", new { id });
            if (doc == null) return;
            await SyncAsync();
        }
        else
        {
            ExecLocal("UPDATE cache_report_templates SET deleted=1 WHERE id=$id", ("$id", id));
            QueueChange("report_templates", new() { ["id"] = id }, deleted: true);
        }
        CustomTemplateBox.Text = "";
        RefreshReports(CurBook());
        MessageBox.Show("模板「" + name + "」已删除。");
    }
    string? SelectedCfLineKey(bool forAdjust)
    {
        if (CfGrid.SelectedItem is not DataRowView drv) { MessageBox.Show("请先在现金流量表中选中要调整的明细行"); return null; }
        string key = drv.Row["行次"]?.ToString() ?? "";
        if (!CfDetailLines.Any(d => d.key == key))
        {
            MessageBox.Show("只能调整明细行（行次 1/2/4/5/6/7/10/11/12/14/15/18/19/21/22/23），小计/净额/期初期末自动计算");
            return null;
        }
        return key;
    }
    void SaveCfAdjustment(bool clear)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        var (from, to, perr) = ReportPeriod();
        if (perr != "") { MessageBox.Show(perr, "现金流量表"); return; }
        string? key = SelectedCfLineKey(true); if (key == null) return;
        double amount = 0;
        if (!clear && !double.TryParse(CfAdjustBox.Text.Trim(), out amount))
        { MessageBox.Show("请填手工调整金额（在自动金额上增减，可填负数，如 1000 或 -500）"); return; }
        string periodKey = from + "_" + to;
        var exist = QueryLocal("SELECT id FROM cache_cashflow_adjustments WHERE book_id=$b AND period_key=$p AND line_key=$k AND deleted=0", ("$b", book), ("$p", periodKey), ("$k", key));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_cashflow_adjustments(id,book_id,period_key,line_key,amount,maker,version,deleted) VALUES($id,$b,$p,$k,$a,$m,1,$del) ON CONFLICT(id) DO UPDATE SET amount=$a,maker=$m,deleted=$del",
            ("$id", id), ("$b", book), ("$p", periodKey), ("$k", key), ("$a", clear ? 0 : amount), ("$m", _user), ("$del", clear ? 1 : 0));
        QueueChange("cashflow_adjustments", new() { ["id"] = id, ["book_id"] = book, ["period_key"] = periodKey, ["line_key"] = key, ["amount"] = (clear ? 0 : amount).ToString(System.Globalization.CultureInfo.InvariantCulture), ["maker"] = _user }, deleted: clear);
        RefreshReports(book);
        MessageBox.Show(clear ? $"行次 {key} 的手工调整已清除，恢复自动归类金额。" : $"行次 {key} 手工调整 {Money(amount)} 已保存（存服务器同步），小计/净额/期末现金已重算勾稽。");
    }
    void OnCfAdjustSave(object sender, RoutedEventArgs e) => SaveCfAdjustment(clear: false);
    void OnCfAdjustClear(object sender, RoutedEventArgs e) => SaveCfAdjustment(clear: true);
    void OnExportCfCsv(object sender, RoutedEventArgs e)
    {
        var (from, to, _) = ReportPeriod(); var r = BuildCashflow(CurBook(), from, to);
        if (r.err != "") { MessageBox.Show(r.err); return; }
        ExportCsv(r.title, r.headers, r.rows);
    }
    void OnExportCfExcel(object sender, RoutedEventArgs e)
    {
        var (from, to, _) = ReportPeriod(); var r = BuildCashflow(CurBook(), from, to);
        if (r.err != "") { MessageBox.Show(r.err); return; }
        ExportExcel(r.title, r.headers, r.rows);
    }
    void OnPrintCf(object sender, RoutedEventArgs e)
    {
        var (from, to, _) = ReportPeriod(); var r = BuildCashflow(CurBook(), from, to);
        if (r.err != "") { MessageBox.Show(r.err); return; }
        PrintTablePaged(r.title, r.headers, r.rows, CurBookName(), ReportPeriodText());
    }
    void OnExportSummaryCsv(object sender, RoutedEventArgs e)
    {
        var (from, to, _) = ReportPeriod(); var r = BuildSubjectSummary(CurBook(), from, to);
        if (r.err != "") { MessageBox.Show(r.err); return; }
        ExportCsv(r.title, r.headers, r.rows);
    }
    void OnExportSummaryExcel(object sender, RoutedEventArgs e)
    {
        var (from, to, _) = ReportPeriod(); var r = BuildSubjectSummary(CurBook(), from, to);
        if (r.err != "") { MessageBox.Show(r.err); return; }
        ExportExcel(r.title, r.headers, r.rows);
    }
    void OnPrintSummary(object sender, RoutedEventArgs e)
    {
        var (from, to, _) = ReportPeriod(); var r = BuildSubjectSummary(CurBook(), from, to);
        if (r.err != "") { MessageBox.Show(r.err); return; }
        PrintTablePaged(r.title, r.headers, r.rows, CurBookName(), ReportPeriodText());
    }
    bool CustomExportReady(out List<string[]> rows)
    {
        var (r, errors) = RefreshCustomPreview(CurBook(), notify: false);
        rows = r;
        if (errors.Count > 0) { MessageBox.Show("公式有误，先改好再导出/打印：\n" + string.Join("\n", errors), "自定义报表公式错误"); return false; }
        return true;
    }
    void OnExportCustomCsv(object sender, RoutedEventArgs e)
    { if (CustomExportReady(out var rows)) ExportCsv(CustomReportTitle(), new[] { "行号", "行名", "公式", "金额" }, rows); }
    void OnExportCustomExcel(object sender, RoutedEventArgs e)
    { if (CustomExportReady(out var rows)) ExportExcel(CustomReportTitle(), new[] { "行号", "行名", "公式", "金额" }, rows); }
    void OnPrintCustom(object sender, RoutedEventArgs e)
    { if (CustomExportReady(out var rows)) PrintTablePaged(CustomReportTitle(), new[] { "行号", "行名", "公式", "金额" }, rows, CurBookName(), ReportPeriodText()); }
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
        bool reopen = path.Contains("reopen");
        if (reopen ? !(_isAdmin || Can("close", "delete")) : !Can("close", "edit"))
        { MessageBox.Show(reopen ? "无反结账权限（需管理员或「结账」开关）。" : "无结账权限（请管理员在「员工」页勾选「结账」开关）。"); return; }
        var (online, reason) = await EnsureOnlineAsync();
        if (!online) { MessageBox.Show($"结账/反结账是服务器权威操作，暂时连不上服务器：{reason}。\n解决办法：确认服务器已启动、登录页服务器地址正确后重试。"); return; }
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
        var subjects = QueryLocal("SELECT code, name, direction, COALESCE(opening,0) AS opening, COALESCE(qty_enabled,0) AS qty_enabled, COALESCE(unit,'') AS unit, COALESCE(opening_qty,0) AS opening_qty, COALESCE(opening_price,0) AS opening_price FROM cache_subjects WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", book))
            .Select(d => new { code = d["code"], name = d["name"], dir = (string?)d["direction"] == "贷" ? "credit" : "debit", opening = Convert.ToDouble(d["opening"] ?? 0), qty_enabled = Convert.ToInt64(d["qty_enabled"] ?? 0L), unit = d["unit"], opening_qty = Convert.ToDouble(d["opening_qty"] ?? 0), opening_price = Convert.ToDouble(d["opening_price"] ?? 0) }).ToList();
        var vouchers = QueryLocal("SELECT id, vdate, vno, summary, status FROM cache_vouchers WHERE deleted=0 AND book_id=$b ORDER BY vdate", ("$b", book))
            .Select(v => new
            {
                date = v["vdate"], word = ((string?)v["vno"] ?? "记").Split('-')[0],
                no = int.TryParse(((string?)v["vno"] ?? "").Split('-').LastOrDefault(), out var n) ? n : 0,
                summary = v["summary"], audited = (string?)v["status"] == "audited",
                lines = QueryLocal("SELECT subject_code, debit, credit, COALESCE(quantity,0) AS quantity FROM cache_lines WHERE voucher_id=$v", ("$v", v["id"]))
                    .Select(l => new { code = l["subject_code"], debit = Convert.ToDouble(l["debit"] ?? 0), credit = Convert.ToDouble(l["credit"] ?? 0), quantity = Convert.ToDouble(l["quantity"] ?? 0) }).ToList()
            }).ToList();
        var payload = new
        {
            book = new { company = b["company"], taxNo = b["tax_no"], startYM = b["start_ym"], standard = b["standard"], taxpayerType = (string?)b["taxpayer_type"] == "一般纳税人" ? "一般纳税人" : "小规模纳税人", industry = "" },
            data = new
            {
                company = b["company"], startYM = b["start_ym"], standard = b["standard"], subjects, vouchers,
                invoices = QueryLocal("SELECT kind, inv_date, inv_no, partner_name, amount, tax, COALESCE(check_status,'未勾选') AS check_status, COALESCE(check_period,'') AS check_period FROM cache_invoices WHERE deleted=0 AND book_id=$b", ("$b", book))
                    .Select(d => new { kind = d["kind"], date = d["inv_date"], no = d["inv_no"], party = d["partner_name"], amount = Convert.ToDouble(d["amount"] ?? 0), tax = Convert.ToDouble(d["tax"] ?? 0), checkStatus = d["check_status"], checkPeriod = d["check_period"] }).ToList(),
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
        if (MessageBox.Show("清空重来将删除全部账套、科目、凭证、发票、库存、工资、预算、合同、报销、审批设置数据并同步到服务器（员工账号保留）。\n强烈建议先「整库备份」。确定继续？", "清空重来", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        if (MessageBox.Show("再次确认：真的清空全部业务数据？此操作不可恢复！", "清空重来", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var changes = new List<object>();
        foreach (var (table, cache) in new[] { ("books", "cache_books"), ("subjects", "cache_subjects"), ("vouchers", "cache_vouchers"), ("invoices", "cache_invoices"), ("ar_ap_docs", "cache_arap"), ("settlements", "cache_settle"), ("stock_moves", "cache_stock"), ("stock_docs", "cache_stock_docs"), ("stock_doc_lines", "cache_stock_doc_lines"), ("stocktakes", "cache_stocktakes"), ("stocktake_lines", "cache_stocktake_lines"), ("stock_settings", "cache_stock_settings"), ("payroll", "cache_payroll"), ("payroll_settings", "cache_payroll_settings"), ("payroll_employees", "cache_payroll_employees"), ("budgets", "cache_budgets"), ("contracts", "cache_contracts"), ("contract_plans", "cache_contract_plans"), ("expense_claims", "cache_expense_claims"), ("expense_lines", "cache_expense_lines"), ("approval_flows", "cache_approval_flows"), ("periods", "cache_periods"), ("tax_adjustments", "cache_tax_adjustments") })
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
    List<object> PermsFromChecks() => PermPairsFromChecks().Select(p => (object)new { Module = p.m, Action = p.a }).ToList();
    // v0.4.5 权限开关全套（20 项）：勾选才给对应模块权限，未勾选页面入口禁用+功能拦截；permset:v2 标记区分旧员工默认全开。
    CheckBox[] PermChecks() => new[] { PermVoucherAdd, PermVoucherDelete, PermAudit, PermClose, PermExport, PermBooks,
        PermSubject, PermInvoice, PermTax, PermReport, PermAssets, PermCashier, PermStock, PermPayroll,
        PermBudgetApproval, PermImport, PermBackup, PermUsers, PermChat, PermSettings };
    List<(string m, string a)> PermPairsFromChecks()
    {
        var list = new List<(string m, string a)>();
        void Add(string m, params string[] acts) { foreach (var a in acts) list.Add((m, a)); }
        Add("permset", "v2");
        Add("books", "view"); Add("ledger", "view");
        Add("ar_ap", "view", "add", "edit", "print"); Add("aux", "view", "add", "edit");
        Add("vouchers", "view");
        if (PermVoucherAdd.IsChecked == true) Add("vouchers", "add", "edit");
        if (PermVoucherDelete.IsChecked == true) Add("vouchers", "delete");
        if (PermAudit.IsChecked == true) Add("vouchers", "audit");
        if (PermClose.IsChecked == true) Add("close", "view", "edit", "delete"); else Add("close", "view");
        if (PermExport.IsChecked == true) Add("export", "view", "add");
        if (PermBooks.IsChecked == true) Add("books", "add", "edit", "delete");
        if (PermSubject.IsChecked == true) Add("subjects", "view", "add", "edit", "delete"); else Add("subjects", "view");
        if (PermInvoice.IsChecked == true) Add("invoices", "view", "add", "edit", "print", "delete");
        if (PermTax.IsChecked == true) Add("tax", "view", "add", "edit", "print");
        if (PermReport.IsChecked == true) Add("reports", "view", "add", "edit", "delete", "print");
        if (PermAssets.IsChecked == true) Add("assets", "view", "add", "edit", "delete", "print");
        if (PermCashier.IsChecked == true) Add("cashier", "view", "add", "edit", "delete", "print");
        if (PermStock.IsChecked == true) Add("inventory", "view", "add", "edit", "audit", "delete", "print");
        if (PermPayroll.IsChecked == true) Add("payroll", "view", "add", "edit", "audit", "delete", "print");
        if (PermBudgetApproval.IsChecked == true)
        {
            Add("budget", "view", "add", "edit", "delete", "print");
            Add("contract", "view", "add", "edit", "delete", "print");
            Add("expense", "view", "add", "edit", "delete", "print");
            Add("approval", "view", "add", "edit", "print");
        }
        if (PermImport.IsChecked == true) Add("import", "view", "add", "edit");
        if (PermBackup.IsChecked == true) Add("backup", "view", "add", "edit");
        if (PermUsers.IsChecked == true) Add("users", "view", "add", "edit", "delete");
        if (PermChat.IsChecked == true) Add("chat", "view", "add", "edit");
        if (PermSettings.IsChecked == true) Add("settings", "view", "edit");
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
        bool legacy = !perms.Contains("permset:v2"); // 旧员工无新标记：默认全开显示，保存后按勾选生效
        bool On(string k) => legacy || perms.Contains(k);
        PermVoucherAdd.IsChecked = On("vouchers:add");
        PermVoucherDelete.IsChecked = On("vouchers:delete");
        PermAudit.IsChecked = On("vouchers:audit");
        PermClose.IsChecked = On("close:edit");
        PermExport.IsChecked = On("export:add");
        PermBooks.IsChecked = On("books:edit");
        PermSubject.IsChecked = On("subjects:edit");
        PermInvoice.IsChecked = On("invoices:view");
        PermTax.IsChecked = On("tax:view");
        PermReport.IsChecked = On("reports:view");
        PermAssets.IsChecked = On("assets:view");
        PermCashier.IsChecked = On("cashier:view");
        PermStock.IsChecked = On("inventory:view");
        PermPayroll.IsChecked = On("payroll:view");
        PermBudgetApproval.IsChecked = On("budget:view");
        PermImport.IsChecked = On("import:add");
        PermBackup.IsChecked = On("backup:add");
        PermUsers.IsChecked = On("users:edit");
        PermChat.IsChecked = On("chat:view");
        PermSettings.IsChecked = On("settings:edit");
    }
    async void OnSaveUserPerms(object sender, RoutedEventArgs e)
    {
        // v0.4.5：保存权限同样不再被「需联网」拦截——自动重连直存服务器，连不上先存本机并排队同步。
        if (!_isAdmin && !Can("users", "edit")) { MessageBox.Show("仅管理员可设置员工权限。"); return; }
        int i = UsersGrid.SelectedIndex;
        if (i < 0 || i >= _userIds.Count) { MessageBox.Show("请先在员工列表选中一名员工，再改权限开关保存。"); return; }
        string uid = _userIds[i];
        var u = QueryLocal("SELECT username, role_id FROM cache_users WHERE id=$id", ("$id", uid));
        if (u.Count == 0) { MessageBox.Show("所选员工不存在，请刷新员工列表。"); return; }
        if ((string?)u[0]["role_id"] == "role-admin") { MessageBox.Show("管理员拥有全部权限，无需设置开关"); return; }
        var perms = PermPairsFromChecks();
        SavePermsLocal(uid, perms); // 本机立即生效
        var (online, reason) = await EnsureOnlineAsync();
        if (online)
        {
            try
            {
                await PostUserPerms(uid);
                MessageBox.Show($"员工 {u[0]["username"]} 的权限开关已保存到服务器，下次登录生效（20 项权限开关按勾选限制）。");
                await SyncAsync();
                return;
            }
            catch (Exception ex) { reason = "连接服务器失败：" + ex.Message; _token = ""; }
        }
        QueueChange("users", new() { ["id"] = uid, ["perms_json"] = PermsJson(perms) });
        MessageBox.Show($"员工 {u[0]["username"]} 的权限开关已保存在本机并排队同步，下次登录生效。" +
            $"\n暂时还没同步到服务器，原因：{reason}。\n解决办法：确认服务器已启动、登录页服务器地址正确后点顶栏「同步」即可。", "保存员工权限（本机已存，待同步）");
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
        if (!Can("chat", "add")) { MessageBox.Show("管理员未给你开通「聊天文件」权限。"); return; }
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
                else if (_curPage == "tax" || _curPage == "invoice" || _curPage == "arap") RefreshTaxArap(CurBook());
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
    // ---------- 补功能第5批A：库存细化（出入库单据流/成本核算/盘点/预警） ----------
    // 口径与服务器一致：余额由已审核单据流水（+旧直接登记流水）按日期序重放；草稿不影响库存；
    // 出库成本审核时服务器权威计算（移动平均/先进先出），本地重放仅供余额/预警/盘点账面预览。
    static double InvD(object? v) => Convert.ToDouble(v ?? 0);
    static string InvS(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
    static double R2c(double v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
    string CostMethodLocal(string book)
    {
        var r = QueryLocal("SELECT cost_method FROM cache_stock_settings WHERE book_id=$b AND deleted=0 ORDER BY version DESC LIMIT 1", ("$b", book));
        return r.Count > 0 && (string?)r[0]["cost_method"] == "fifo" ? "fifo" : "moving_avg";
    }
    List<(string name, string unit, double qty, double avg, double amount, double safety, string warning)> StockBalanceLocal(string book)
    {
        string method = CostMethodLocal(book);
        var states = new Dictionary<string, (double qty, double amount, string unit, List<(double q, double p)> layers)>();
        foreach (var m in QueryLocal("SELECT product_name, kind, qty, price FROM cache_stock WHERE book_id=$b AND deleted=0 ORDER BY mdate, version, rowid", ("$b", book)))
        {
            string name = (string?)m["product_name"] ?? ""; if (name == "") continue;
            if (!states.TryGetValue(name, out var st)) { st = (0, 0, "", new()); states[name] = st; }
            double qty = InvD(m["qty"]), price = InvD(m["price"]);
            if ((string?)m["kind"] == "out")
            {
                double cost;
                if (method == "fifo")
                {
                    double remain = qty; cost = 0;
                    while (remain > 0.000001 && st.layers.Count > 0)
                    {
                        var (lq, lp) = st.layers[0]; double take = Math.Min(lq, remain);
                        cost += take * lp; remain -= take;
                        if (lq - take <= 0.000001) st.layers.RemoveAt(0); else st.layers[0] = (lq - take, lp);
                    }
                    if (remain > 0.000001) cost += remain * (st.qty > 0 ? st.amount / st.qty : 0);
                }
                else cost = qty * (st.qty > 0.000001 ? st.amount / st.qty : 0);
                st.qty = R2c(st.qty - qty); st.amount = R2c(st.amount - R2c(cost));
                if (Math.Abs(st.qty) < 0.000001) { st.qty = 0; st.amount = 0; }
            }
            else
            {
                st.qty = R2c(st.qty + qty); st.amount = R2c(st.amount + qty * price);
                if (method == "fifo" && qty > 0) st.layers.Add((qty, price));
            }
            states[name] = st;
        }
        var safety = new Dictionary<string, (string unit, double ss)>();
        foreach (var pr in QueryLocal("SELECT name, unit, COALESCE(safety_stock,0) AS ss FROM cache_products WHERE book_id=$b AND deleted=0", ("$b", book)))
        {
            string name = (string?)pr["name"] ?? ""; if (name == "") continue;
            safety[name] = ((string?)pr["unit"] ?? "", InvD(pr["ss"]));
            if (!states.ContainsKey(name)) states[name] = (0, 0, "", new());
        }
        return states.OrderBy(kv => kv.Key).Select(kv =>
        {
            double ss = safety.TryGetValue(kv.Key, out var pr) ? pr.ss : 0;
            string unit = safety.TryGetValue(kv.Key, out var pr2) ? pr2.unit : kv.Value.unit;
            double avg = kv.Value.qty > 0.000001 ? R2c(kv.Value.amount / kv.Value.qty) : 0;
            string warn = ss > 0 && kv.Value.qty < ss ? $"⚠低于安全库存（差 {QtyFmt(R2c(ss - kv.Value.qty))}）" : kv.Value.qty < 0 ? "⚠负库存" : "";
            return (kv.Key, unit, kv.Value.qty, avg, R2c(kv.Value.amount), ss, warn);
        }).ToList();
    }
    void RefreshStockPayroll(string cur) { RefreshStock(cur); RefreshPayroll(cur); }
    void RefreshStock(string cur)
    {
        if (StockDocsGrid == null) return;
        if (_stockUiBook != cur)
        {
            _stockUiBook = cur; _stockDraftLines.Clear(); _stocktakeDt = null;
            StockMethodBox.Text = CostMethodLocal(cur) == "fifo" ? "先进先出法" : "移动平均法";
            if (StockDocDateBox.Text.Trim() == "") StockDocDateBox.Text = DateTime.Now.ToString("yyyy-MM-dd");
            if (StocktakeDateBox.Text.Trim() == "") StocktakeDateBox.Text = DateTime.Now.ToString("yyyy-MM-dd");
            if (StockDocTypeBox.Text.Trim() == "") StockDocTypeBox.Text = "采购入库单";
        }
        var docs = QueryLocal("SELECT * FROM cache_stock_docs WHERE deleted=0 AND book_id=$b ORDER BY doc_date DESC, doc_no DESC", ("$b", cur));
        _stockDocIds = docs.Select(d => (string)d["id"]!).ToList();
        StockDocsGrid.ItemsSource = docs.Select(d => new
        {
            单号 = d["doc_no"], 类型 = StockDocTypeName((string?)d["doc_type"] ?? ""), 日期 = d["doc_date"], 往来单位 = d["partner_name"],
            状态 = (string?)d["status"] == "audited" ? "已审核" : "草稿", 金额 = Money(d["amount_total"]), 成本 = Money(d["cost_total"]),
            制单 = d["maker"], 审核 = d["checker"], 凭证 = (string?)d["voucher_id"] is { Length: > 0 } ? "已生成" : "", 摘要 = d["summary"]
        }).ToList();
        StockDocLinesGrid.ItemsSource = _stockDraftLines.Select((l, i) => new
        { 行号 = i + 1, 商品 = l.name, 单位 = l.unit, 数量 = QtyFmt(l.qty), 单价 = PriceFmt(l.price), 金额 = Money(R2c(l.qty * l.price)) }).ToList();
        var bal = StockBalanceLocal(cur);
        StockBalanceGrid.ItemsSource = bal.Select(r => new
        {
            商品 = r.name, 单位 = r.unit, 结存数量 = QtyFmt(r.qty), 结存单价 = PriceFmt(r.avg), 结存金额 = Money(r.amount),
            安全库存 = r.safety > 0 ? QtyFmt(r.safety) : "未设", 预警 = r.warning
        }).ToList();
        var warns = bal.Where(r => r.warning != "").ToList();
        StockWarnText.Text = $"成本方法：{(CostMethodLocal(cur) == "fifo" ? "先进先出法（按最早入库批次结转出库成本）" : "移动平均法（按结存平均单价结转出库成本）")}。"
            + (warns.Count == 0 ? "当前无库存预警。" : $"⚠ 库存预警 {warns.Count} 项：" + string.Join("；", warns.Select(r => $"{r.name} 结存 {QtyFmt(r.qty)}{r.unit}，{r.warning}")));
        var takes = QueryLocal("SELECT * FROM cache_stocktakes WHERE deleted=0 AND book_id=$b ORDER BY doc_date DESC, doc_no DESC", ("$b", cur));
        _stocktakeIds = takes.Select(d => (string)d["id"]!).ToList();
        StocktakeGrid.ItemsSource = takes.Select(d => new
        {
            单号 = d["doc_no"], 日期 = d["doc_date"], 状态 = (string?)d["status"] == "audited" ? "已审核" : "草稿",
            盘盈金额 = Money(d["gain_amount"]), 盘亏金额 = Money(d["loss_amount"]), 制单 = d["maker"], 审核 = d["checker"],
            凭证 = (string?)d["voucher_id"] is { Length: > 0 } ? "已生成" : "", 摘要 = d["summary"]
        }).ToList();
        if (_stocktakeDt == null) _stocktakeDt = NewStocktakeDt();
        StocktakeLinesGrid.ItemsSource = _stocktakeDt.DefaultView;
        StockGrid.ItemsSource = QueryLocal("SELECT * FROM cache_stock WHERE deleted=0 AND book_id=$b ORDER BY mdate DESC, version DESC", ("$b", cur))
            .Select(d => new
            {
                日期 = d["mdate"], 商品 = d["product_name"], 类型 = (string?)d["kind"] == "out" ? "出库" : "入库",
                数量 = QtyFmt(InvD(d["qty"])), 单价 = PriceFmt(InvD(d["price"])), 金额 = Money(R2c(InvD(d["qty"]) * InvD(d["price"]))),
                成本单价 = PriceFmt(InvD(d["cost_price"])), 成本金额 = Money(d["cost_amount"]),
                单据号 = d["doc_no"], 摘要 = d["summary"]
            }).ToList();
    }
    static string StockDocTypeName(string t) => t switch
    { "purchase_in" => "采购入库单", "sale_out" => "销售出库单", "other_in" => "其他入库单", "other_out" => "其他出库单", _ => t };
    static string StockDocTypeCode(string name) => name switch
    { "销售出库单" => "sale_out", "其他入库单" => "other_in", "其他出库单" => "other_out", _ => "purchase_in" };
    static bool StockDate(string text, out string date)
    {
        date = text.Trim();
        if (date == "") { date = DateTime.Now.ToString("yyyy-MM-dd"); return true; }
        if (DateTime.TryParse(date, out var d)) { date = d.ToString("yyyy-MM-dd"); return true; }
        return false;
    }
    void OnStockMethodSave(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        string method = ComboText(StockMethodBox).Contains("先进先出") ? "fifo" : "moving_avg";
        string id = "stockset-" + book;
        ExecLocal("INSERT INTO cache_stock_settings(id,book_id,cost_method,version,deleted) VALUES($id,$b,$m,1,0) ON CONFLICT(id) DO UPDATE SET cost_method=$m,deleted=0",
            ("$id", id), ("$b", book), ("$m", method));
        QueueChange("stock_settings", new() { ["id"] = id, ["book_id"] = book, ["cost_method"] = method });
        StockHint.Text = $"成本核算方法已保存：{(method == "fifo" ? "先进先出法" : "移动平均法")}（按账套，之后审核的出库单按此结转成本；已审核单据成本不变）。";
        RefreshGrids();
    }
    void OnStockSafetySave(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        string name = StockSafetyNameBox.Text.Trim(), unit = StockSafetyUnitBox.Text.Trim();
        if (name == "") { MessageBox.Show("请填要设置安全库存的商品名称"); return; }
        if (!double.TryParse(StockSafetyQtyBox.Text.Trim(), out var ss) || ss < 0) { MessageBox.Show("安全库存下限须为不小于0的数字（0=不预警）"); return; }
        var exist = QueryLocal("SELECT id, code, cost FROM cache_products WHERE book_id=$b AND name=$n AND deleted=0", ("$b", book), ("$n", name));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        if (unit == "" && exist.Count > 0)
        {
            var u = QueryLocal("SELECT unit FROM cache_products WHERE id=$id", ("$id", id));
            if (u.Count > 0) unit = (string?)u[0]["unit"] ?? "";
        }
        ExecLocal("INSERT INTO cache_products(id,book_id,code,name,unit,cost,safety_stock,version,deleted) VALUES($id,$b,'',$n,$u,0,$ss,1,0) ON CONFLICT(id) DO UPDATE SET name=$n,unit=$u,safety_stock=$ss,deleted=0",
            ("$id", id), ("$b", book), ("$n", name), ("$u", unit), ("$ss", ss));
        QueueChange("products", new() { ["id"] = id, ["book_id"] = book, ["name"] = name, ["unit"] = unit, ["safety_stock"] = InvS(ss) });
        StockHint.Text = ss > 0 ? $"安全库存已保存：{name} 下限 {QtyFmt(ss)}{unit}，结存低于此数时预警。" : $"安全库存已保存：{name} 不预警（下限0）。";
        RefreshGrids();
    }
    void OnStockWarnings(object sender, RoutedEventArgs e)
    {
        RefreshStock(CurBook());
        var warns = StockBalanceLocal(CurBook()).Where(r => r.warning != "").ToList();
        MessageBox.Show(warns.Count == 0 ? "当前无库存预警（结存均不低于安全库存下限）。" :
            "库存预警：\n" + string.Join("\n", warns.Select(r => $"{r.name}：结存 {QtyFmt(r.qty)}{r.unit}，安全库存 {QtyFmt(r.safety)}{r.unit}，{r.warning}")), "库存预警");
    }
    void OnStockAddLine(object sender, RoutedEventArgs e)
    {
        string name = StockNameBox.Text.Trim();
        if (name == "") { MessageBox.Show("请填商品名称"); return; }
        if (!double.TryParse(StockQtyBox.Text.Trim(), out var qty) || qty <= 0) { MessageBox.Show("数量须大于0"); return; }
        if (!double.TryParse(StockPriceBox.Text.Trim() == "" ? "0" : StockPriceBox.Text.Trim(), out var price) || price < 0) { MessageBox.Show("单价须为不小于0的数字"); return; }
        _stockDraftLines.Add((name, StockUnitBox.Text.Trim(), qty, price));
        StockHint.Text = $"已加入明细 {_stockDraftLines.Count} 行：{name} {QtyFmt(qty)} × {PriceFmt(price)}。继续加行或点「保存草稿单据」。";
        RefreshStock(CurBook());
    }
    void OnStockClearLines(object sender, RoutedEventArgs e)
    {
        _stockDraftLines.Clear(); StockHint.Text = "当前单据明细已清空。"; RefreshStock(CurBook());
    }
    void OnStockSaveDoc(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (_stockDraftLines.Count == 0) { MessageBox.Show("请先填商品/数量/单价并点「加入单据明细」"); return; }
        if (!StockDate(StockDocDateBox.Text, out var date)) { MessageBox.Show("单据日期格式应为 yyyy-MM-dd"); return; }
        string type = StockDocTypeCode(ComboText(StockDocTypeBox));
        string prefix = type switch { "purchase_in" => "RK", "sale_out" => "CK", "other_in" => "QTRK", _ => "QTCK" };
        int seq = QueryLocal("SELECT COUNT(*) AS c FROM cache_stock_docs WHERE book_id=$b AND doc_no LIKE $p", ("$b", book), ("$p", prefix + date.Replace("-", "") + "%"))[0]["c"] is long c ? (int)c + 1 : 1;
        string docNo = $"{prefix}{date.Replace("-", "")}-{seq:000}";
        string id = Guid.NewGuid().ToString("N");
        double total = R2c(_stockDraftLines.Sum(l => l.qty * l.price));
        ExecLocal("INSERT INTO cache_stock_docs(id,book_id,doc_no,doc_type,doc_date,partner_name,status,summary,maker,checker,voucher_id,amount_total,cost_total,version,deleted) VALUES($id,$b,$no,$t,$d,$p,'draft',$s,$m,'','',$amt,0,1,0)",
            ("$id", id), ("$b", book), ("$no", docNo), ("$t", type), ("$d", date), ("$p", StockPartnerBox.Text.Trim()),
            ("$s", StockDocSummaryBox.Text.Trim()), ("$m", _user), ("$amt", total));
        var changes = new List<object> { Chg("stock_docs", new Dictionary<string, string>
            { ["id"] = id, ["book_id"] = book, ["doc_no"] = docNo, ["doc_type"] = type, ["doc_date"] = date,
              ["partner_name"] = StockPartnerBox.Text.Trim(), ["status"] = "draft", ["summary"] = StockDocSummaryBox.Text.Trim(), ["maker"] = _user }) };
        foreach (var l in _stockDraftLines)
        {
            string lid = Guid.NewGuid().ToString("N");
            ExecLocal("INSERT INTO cache_stock_doc_lines(id,book_id,doc_id,product_name,unit,qty,price,amount,cost_price,cost_amount,version,deleted) VALUES($id,$b,$doc,$n,$u,$q,$pr,$amt,0,0,1,0)",
                ("$id", lid), ("$b", book), ("$doc", id), ("$n", l.name), ("$u", l.unit), ("$q", l.qty), ("$pr", l.price), ("$amt", R2c(l.qty * l.price)));
            changes.Add(Chg("stock_doc_lines", new Dictionary<string, string>
                { ["id"] = lid, ["book_id"] = book, ["doc_id"] = id, ["product_name"] = l.name, ["unit"] = l.unit,
                  ["qty"] = InvS(l.qty), ["price"] = InvS(l.price), ["amount"] = InvS(R2c(l.qty * l.price)) }));
        }
        QueueMany(changes);
        int lineCount = _stockDraftLines.Count; _stockDraftLines.Clear();
        StockHint.Text = $"{StockDocTypeName(type)} {docNo} 草稿已保存（{lineCount} 行，金额 {Money(total)}）。草稿不影响库存；在列表选中后点「审核选中单据」更新库存。";
        RefreshGrids();
    }
    async void OnStockAuditDoc(object sender, RoutedEventArgs e)
    {
        int sel = StockDocsGrid.SelectedIndex;
        if (sel < 0 || sel >= _stockDocIds.Count) { MessageBox.Show("请先在出入库单据列表选中要审核的草稿单据"); return; }
        string id = _stockDocIds[sel];
        var row = QueryLocal("SELECT doc_no, doc_type, status FROM cache_stock_docs WHERE id=$id AND deleted=0", ("$id", id));
        if (row.Count == 0) { MessageBox.Show("单据不存在，请先同步"); return; }
        if ((string?)row[0]["status"] == "audited") { MessageBox.Show("该单据已审核，不能重复审核"); return; }
        if (MessageBox.Show($"确认审核{StockDocTypeName((string?)row[0]["doc_type"] ?? "")} {row[0]["doc_no"]}？审核后更新库存并按{(CostMethodLocal(CurBook()) == "fifo" ? "先进先出法" : "移动平均法")}计算出库成本，不可改删。", "审核出入库单", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await SyncAsync();
        var doc = await ApiPost("/api/stock/docs/audit", new Dictionary<string, string>
        { ["id"] = id, ["gen_voucher"] = StockGenVoucherCheck.IsChecked == true ? "1" : "0",
          ["voucher_audited"] = StockVoucherAuditedCheck.IsChecked == true ? "1" : "0" });
        if (doc == null) return;
        await SyncAsync();
        double amt = doc.Value.GetProperty("amount_total").GetDouble(), cost = doc.Value.GetProperty("cost_total").GetDouble();
        string vid = doc.Value.TryGetProperty("voucher_id", out var v) ? v.GetString() ?? "" : "";
        StockHint.Text = $"单据已审核：金额 {Money(amt)}，成本 {Money(cost)}（{(doc.Value.GetProperty("method").GetString() == "fifo" ? "先进先出" : "移动平均")}），库存已更新" + (vid != "" ? "，凭证已生成。" : "，未生成凭证。");
        RefreshGrids();
    }
    void OnStockDeleteDoc(object sender, RoutedEventArgs e)
    {
        int sel = StockDocsGrid.SelectedIndex;
        if (sel < 0 || sel >= _stockDocIds.Count) { MessageBox.Show("请先在出入库单据列表选中要删除的草稿"); return; }
        string id = _stockDocIds[sel];
        var row = QueryLocal("SELECT doc_no, status FROM cache_stock_docs WHERE id=$id AND deleted=0", ("$id", id));
        if (row.Count == 0 || (string?)row[0]["status"] == "audited") { MessageBox.Show("已审核单据锁定，不能删除"); return; }
        if (MessageBox.Show($"确认删除草稿单据 {row[0]["doc_no"]}？", "删除草稿", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var changes = new List<object>();
        foreach (var ln in QueryLocal("SELECT id FROM cache_stock_doc_lines WHERE doc_id=$id AND deleted=0", ("$id", id)))
        {
            ExecLocal("UPDATE cache_stock_doc_lines SET deleted=1 WHERE id=$id", ("$id", ln["id"]));
            changes.Add(Chg("stock_doc_lines", new Dictionary<string, string> { ["id"] = (string)ln["id"]!, ["doc_id"] = id }, deleted: true));
        }
        ExecLocal("UPDATE cache_stock_docs SET deleted=1 WHERE id=$id", ("$id", id));
        changes.Add(Chg("stock_docs", new Dictionary<string, string> { ["id"] = id }, deleted: true));
        QueueMany(changes);
        StockHint.Text = $"草稿单据 {row[0]["doc_no"]} 已删除。";
        RefreshGrids();
    }
    void OnStockPrintDocs(object sender, RoutedEventArgs e) => PrintGrid(StockDocsGrid, "出入库单据列表");
    void OnStockPrintBalance(object sender, RoutedEventArgs e) => PrintGrid(StockBalanceGrid, "库存余额与预警");
    void OnStockPrintMoves(object sender, RoutedEventArgs e) => PrintGrid(StockGrid, "库存流水");
    void OnStockExportBalance(object sender, RoutedEventArgs e) =>
        ExportCsv("库存余额与预警", new[] { "商品", "单位", "结存数量", "结存单价", "结存金额", "安全库存", "预警" },
            StockBalanceLocal(CurBook()).Select(r => new[] { r.name, r.unit, QtyFmt(r.qty), PriceFmt(r.avg), Money(r.amount), r.safety > 0 ? QtyFmt(r.safety) : "未设", r.warning }));
    void OnStockExportMoves(object sender, RoutedEventArgs e) =>
        ExportCsv("库存流水", new[] { "日期", "商品", "类型", "数量", "单价", "金额", "成本单价", "成本金额", "单据号", "摘要" },
            QueryLocal("SELECT * FROM cache_stock WHERE deleted=0 AND book_id=$b ORDER BY mdate, version", ("$b", CurBook()))
                .Select(d => new[] { $"{d["mdate"]}", $"{d["product_name"]}", (string?)d["kind"] == "out" ? "出库" : "入库", QtyFmt(InvD(d["qty"])),
                    PriceFmt(InvD(d["price"])), Money(R2c(InvD(d["qty"]) * InvD(d["price"]))), PriceFmt(InvD(d["cost_price"])), Money(d["cost_amount"]), $"{d["doc_no"]}", $"{d["summary"]}" }));
    static DataTable NewStocktakeDt()
    {
        var dt = new DataTable();
        dt.Columns.Add("商品"); dt.Columns.Add("单位"); dt.Columns.Add("账面数"); dt.Columns.Add("实盘数");
        dt.Columns.Add("差异数量"); dt.Columns.Add("单位成本"); dt.Columns.Add("差异金额");
        foreach (DataColumn c in dt.Columns) if (c.ColumnName is "账面数" or "差异数量" or "单位成本" or "差异金额") c.ReadOnly = true;
        return dt;
    }
    void OnStocktakeFill(object sender, RoutedEventArgs e)
    {
        var bal = StockBalanceLocal(CurBook()).Where(r => r.qty != 0 || r.safety > 0).ToList();
        _stocktakeDt = NewStocktakeDt();
        foreach (var r in bal)
            _stocktakeDt.Rows.Add(r.name, r.unit, QtyFmt(r.qty), QtyFmt(r.qty), "0", PriceFmt(r.avg), "0.00");
        StocktakeLinesGrid.ItemsSource = _stocktakeDt.DefaultView;
        StocktakeHint.Text = bal.Count == 0 ? "当前库存余额为空，请用「手工加一行」录入盘点明细。" :
            $"已按库存余额生成盘点明细 {bal.Count} 行，请逐行改「实盘数」，再点「保存盘点草稿」。";
    }
    void OnStocktakeAddLine(object sender, RoutedEventArgs e)
    {
        string name = StockNameBox.Text.Trim();
        if (name == "") { MessageBox.Show("请先在上方填商品名称（数量填实盘数）"); return; }
        if (!double.TryParse(StockQtyBox.Text.Trim() == "" ? "0" : StockQtyBox.Text.Trim(), out var actual) || actual < 0) { MessageBox.Show("实盘数须为不小于0的数字"); return; }
        _stocktakeDt ??= NewStocktakeDt();
        if (_stocktakeDt.Rows.Cast<DataRow>().Any(r => $"{r["商品"]}" == name)) { MessageBox.Show($"盘点明细已有「{name}」，请直接改其行实盘数"); return; }
        var bal = StockBalanceLocal(CurBook()).FirstOrDefault(r => r.name == name);
        double bookQty = bal.name == name ? bal.qty : 0, avg = bal.name == name ? bal.avg : 0;
        string unit = StockUnitBox.Text.Trim() != "" ? StockUnitBox.Text.Trim() : bal.unit ?? "";
        _stocktakeDt.Rows.Add(name, unit, QtyFmt(bookQty), QtyFmt(actual), QtyFmt(R2c(actual - bookQty)), PriceFmt(avg), Money(R2c((actual - bookQty) * avg)));
        StocktakeLinesGrid.ItemsSource = _stocktakeDt.DefaultView;
        StocktakeHint.Text = $"已加盘点行：{name} 账面 {QtyFmt(bookQty)}，实盘 {QtyFmt(actual)}。";
    }
    void OnStocktakeSave(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        StocktakeLinesGrid.CommitEdit(DataGridEditingUnit.Row, true);
        if (_stocktakeDt == null || _stocktakeDt.Rows.Count == 0) { MessageBox.Show("请先生成或手工加入盘点明细"); return; }
        if (!StockDate(StocktakeDateBox.Text, out var date)) { MessageBox.Show("盘点日期格式应为 yyyy-MM-dd"); return; }
        var bal = StockBalanceLocal(book).ToDictionary(r => r.name);
        var lines = new List<(string name, string unit, double bookQty, double actual, double avg)>();
        foreach (DataRow r in _stocktakeDt.Rows)
        {
            string name = $"{r["商品"]}".Trim(); if (name == "") continue;
            if (!double.TryParse($"{r["实盘数"]}".Trim(), out var actual) || actual < 0) { MessageBox.Show($"「{name}」实盘数须为不小于0的数字"); return; }
            if (lines.Any(l => l.name == name)) { MessageBox.Show($"盘点明细「{name}」重复，请合并为一行"); return; }
            bal.TryGetValue(name, out var b);
            lines.Add((name, $"{r["单位"]}".Trim(), b.name == name ? b.qty : 0, actual, b.name == name ? b.avg : 0));
        }
        if (lines.Count == 0) { MessageBox.Show("盘点明细为空"); return; }
        int seq = QueryLocal("SELECT COUNT(*) AS c FROM cache_stocktakes WHERE book_id=$b AND doc_no LIKE $p", ("$b", book), ("$p", "PD" + date.Replace("-", "") + "%"))[0]["c"] is long c ? (int)c + 1 : 1;
        string docNo = $"PD{date.Replace("-", "")}-{seq:000}", id = Guid.NewGuid().ToString("N");
        double gain = R2c(lines.Where(l => l.actual > l.bookQty).Sum(l => (l.actual - l.bookQty) * l.avg));
        double loss = R2c(lines.Where(l => l.actual < l.bookQty).Sum(l => (l.bookQty - l.actual) * l.avg));
        ExecLocal("INSERT INTO cache_stocktakes(id,book_id,doc_no,doc_date,status,summary,maker,checker,voucher_id,gain_amount,loss_amount,version,deleted) VALUES($id,$b,$no,$d,'draft','',$m,'','',$g,$l,1,0)",
            ("$id", id), ("$b", book), ("$no", docNo), ("$d", date), ("$m", _user), ("$g", gain), ("$l", loss));
        var changes = new List<object> { Chg("stocktakes", new Dictionary<string, string>
            { ["id"] = id, ["book_id"] = book, ["doc_no"] = docNo, ["doc_date"] = date, ["status"] = "draft", ["summary"] = "", ["maker"] = _user }) };
        foreach (var l in lines)
        {
            string lid = Guid.NewGuid().ToString("N");
            ExecLocal("INSERT INTO cache_stocktake_lines(id,book_id,stocktake_id,product_name,unit,book_qty,actual_qty,diff_qty,unit_cost,diff_amount,version,deleted) VALUES($id,$b,$doc,$n,$u,$bq,$aq,$dq,$uc,$da,1,0)",
                ("$id", lid), ("$b", book), ("$doc", id), ("$n", l.name), ("$u", l.unit), ("$bq", l.bookQty), ("$aq", l.actual),
                ("$dq", R2c(l.actual - l.bookQty)), ("$uc", l.avg), ("$da", R2c((l.actual - l.bookQty) * l.avg)));
            changes.Add(Chg("stocktake_lines", new Dictionary<string, string>
                { ["id"] = lid, ["book_id"] = book, ["stocktake_id"] = id, ["product_name"] = l.name, ["unit"] = l.unit, ["actual_qty"] = InvS(l.actual) }));
        }
        QueueMany(changes);
        StocktakeHint.Text = $"盘点单 {docNo} 草稿已保存（{lines.Count} 行，预览盘盈 {Money(gain)} / 盘亏 {Money(loss)}）。在列表选中后审核，服务器按审核时账面与单位成本重算并更新库存。";
        RefreshGrids();
    }
    async void OnStocktakeAudit(object sender, RoutedEventArgs e)
    {
        int sel = StocktakeGrid.SelectedIndex;
        if (sel < 0 || sel >= _stocktakeIds.Count) { MessageBox.Show("请先在盘点单列表选中要审核的草稿"); return; }
        string id = _stocktakeIds[sel];
        var row = QueryLocal("SELECT doc_no, status FROM cache_stocktakes WHERE id=$id AND deleted=0", ("$id", id));
        if (row.Count == 0) { MessageBox.Show("盘点单不存在，请先同步"); return; }
        if ((string?)row[0]["status"] == "audited") { MessageBox.Show("该盘点单已审核，不能重复审核"); return; }
        if (MessageBox.Show($"确认审核盘点单 {row[0]["doc_no"]}？审核后按实盘数更新库存并生成盘盈盘亏凭证（勾选时），不可改删。", "审核盘点单", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await SyncAsync();
        var doc = await ApiPost("/api/stock/stocktake/audit", new Dictionary<string, string>
        { ["id"] = id, ["gen_voucher"] = StocktakeGenVoucherCheck.IsChecked == true ? "1" : "0",
          ["voucher_audited"] = StocktakeVoucherAuditedCheck.IsChecked == true ? "1" : "0" });
        if (doc == null) return;
        await SyncAsync();
        double gain = doc.Value.GetProperty("gain_amount").GetDouble(), loss = doc.Value.GetProperty("loss_amount").GetDouble();
        string vid = doc.Value.TryGetProperty("voucher_id", out var v) ? v.GetString() ?? "" : "";
        string zero = doc.Value.TryGetProperty("zero_cost", out var z) && z.GetArrayLength() > 0
            ? "；注意：" + string.Join("、", z.EnumerateArray().Select(x => x.GetString())) + " 盘盈但账面单位成本为0，盘盈金额按0计" : "";
        StocktakeHint.Text = $"盘点单已审核：盘盈 {Money(gain)}，盘亏 {Money(loss)}，库存已按实盘数更新" + (vid != "" ? "，盘盈盘亏凭证已生成。" : "，未生成凭证。") + zero;
        RefreshGrids();
    }
    void OnStocktakeDelete(object sender, RoutedEventArgs e)
    {
        int sel = StocktakeGrid.SelectedIndex;
        if (sel < 0 || sel >= _stocktakeIds.Count) { MessageBox.Show("请先在盘点单列表选中要删除的草稿"); return; }
        string id = _stocktakeIds[sel];
        var row = QueryLocal("SELECT doc_no, status FROM cache_stocktakes WHERE id=$id AND deleted=0", ("$id", id));
        if (row.Count == 0 || (string?)row[0]["status"] == "audited") { MessageBox.Show("已审核盘点单锁定，不能删除"); return; }
        if (MessageBox.Show($"确认删除盘点草稿 {row[0]["doc_no"]}？", "删除盘点草稿", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        var changes = new List<object>();
        foreach (var ln in QueryLocal("SELECT id FROM cache_stocktake_lines WHERE stocktake_id=$id AND deleted=0", ("$id", id)))
        {
            ExecLocal("UPDATE cache_stocktake_lines SET deleted=1 WHERE id=$id", ("$id", ln["id"]));
            changes.Add(Chg("stocktake_lines", new Dictionary<string, string> { ["id"] = (string)ln["id"]!, ["stocktake_id"] = id }, deleted: true));
        }
        ExecLocal("UPDATE cache_stocktakes SET deleted=1 WHERE id=$id", ("$id", id));
        changes.Add(Chg("stocktakes", new Dictionary<string, string> { ["id"] = id }, deleted: true));
        QueueMany(changes);
        StocktakeHint.Text = $"盘点草稿 {row[0]["doc_no"]} 已删除。";
        RefreshGrids();
    }
    void OnStocktakePrint(object sender, RoutedEventArgs e) => PrintGrid(StocktakeGrid, "库存盘点单列表");
    // ---------- 补功能第5批B：工资细化（个税累计预扣/社保公积金/工资条/银行代发） ----------
    // 口径与服务器一致：社保=缴费基数（档案基数>0用档案，否则应发）×比例逐项四舍五入到分；
    // 个税累计预扣：累计应纳税所得=累计应发-起征点×累计月数-累计专项附加-累计社保个人，按年度税率表算累计税额减已预扣；
    // 本地即时计算供离线使用，同步推送 auto_calc=1 时服务器同口径权威复算覆盖。
    static double PayR2(double v) => Math.Round(v, 2); // 与服务器 R2 同口径（银行家舍入）
    static string PayS(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
    static string PayAmt(double v) => PayR2(v).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture);
    sealed record PayCalc(double Gross, double Special, double PenE, double MedE, double UneE, double FundE, double Personal,
        double PenC, double MedC, double UneC, double FundC, double Company, double CompanyCost,
        double CumGross, double CumTaxable, double CumTax, double PriorTax, double Tax, double Net, int Months, double SocialBase, double FundBase);
    Dictionary<string, double> PaySettingsLocal(string book)
    {
        var d = new Dictionary<string, double> { ["threshold"] = 5000, ["pension_emp"] = 8, ["pension_co"] = 16, ["medical_emp"] = 2, ["medical_co"] = 6,
            ["unemployment_emp"] = 0.5, ["unemployment_co"] = 0.5, ["fund_emp"] = 7, ["fund_co"] = 7 };
        var r = QueryLocal("SELECT * FROM cache_payroll_settings WHERE book_id=$b AND deleted=0 ORDER BY version DESC LIMIT 1", ("$b", book));
        if (r.Count > 0) foreach (var k in d.Keys.ToList()) if (r[0].TryGetValue(k, out var v) && v != null) d[k] = Convert.ToDouble(v);
        return d;
    }
    Dictionary<string, object?>? PayEmpLocal(string book, string name)
    {
        var r = QueryLocal("SELECT * FROM cache_payroll_employees WHERE book_id=$b AND user_name=$n AND deleted=0 ORDER BY version DESC LIMIT 1", ("$b", book), ("$n", name));
        return r.Count > 0 ? r[0] : null;
    }
    static double CumTaxLocal(double cumTaxable)
    {
        if (cumTaxable <= 0) return 0;
        var brackets = new[] { (36000d, 0.03, 0d), (144000d, 0.10, 2520d), (300000d, 0.20, 16920d), (420000d, 0.25, 31920d), (660000d, 0.30, 52920d), (960000d, 0.35, 85920d), (double.MaxValue, 0.45, 181920d) };
        foreach (var (limit, rate, quick) in brackets)
            if (cumTaxable <= limit) return Math.Round(cumTaxable * rate - quick, 2);
        return 0;
    }
    PayCalc CalcPayrollLocal(string book, string ym, string name, double baseAmt, double bonus, double allowance, double deduct, string excludeId = "")
    {
        var s = PaySettingsLocal(book); var emp = PayEmpLocal(book, name);
        double ER(string k) => emp != null && emp.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
        double gross = PayR2(baseAmt + bonus + allowance);
        double socialBase = ER("social_base") > 0 ? ER("social_base") : gross;
        double fundBase = ER("fund_base") > 0 ? ER("fund_base") : gross;
        double penE = PayR2(socialBase * s["pension_emp"] / 100), medE = PayR2(socialBase * s["medical_emp"] / 100),
               uneE = PayR2(socialBase * s["unemployment_emp"] / 100), fundE = PayR2(fundBase * s["fund_emp"] / 100);
        double penC = PayR2(socialBase * s["pension_co"] / 100), medC = PayR2(socialBase * s["medical_co"] / 100),
               uneC = PayR2(socialBase * s["unemployment_co"] / 100), fundC = PayR2(fundBase * s["fund_co"] / 100);
        double personal = PayR2(penE + medE + uneE + fundE), company = PayR2(penC + medC + uneC + fundC);
        double special = emp != null ? ER("special_deduction") : 0;
        int startMonth = emp != null ? Math.Clamp((int)ER("tax_start_month"), 1, 12) : 1;
        int curMonth = ym.Length == 7 && int.TryParse(ym.Substring(5, 2), out var cm) ? cm : 1;
        int months = Math.Max(1, curMonth - startMonth + 1);
        var prior = QueryLocal("SELECT COALESCE(SUM(CASE WHEN gross>0 THEN gross ELSE base+bonus+COALESCE(allowance,0) END),0) AS g, COALESCE(SUM(COALESCE(special_deduction,0)),0) AS sp, COALESCE(SUM(social),0) AS so, COALESCE(SUM(tax),0) AS tx FROM cache_payroll WHERE book_id=$b AND user_name=$n AND deleted=0 AND substr(ym,1,4)=$y AND ym<$ym AND id<>$id",
            ("$b", book), ("$n", name), ("$y", ym.Length >= 4 ? ym.Substring(0, 4) : ""), ("$ym", ym), ("$id", excludeId));
        double cumGross = PayR2(Convert.ToDouble(prior[0]["g"]) + gross);
        double cumTaxableRaw = PayR2(cumGross - s["threshold"] * months - (Convert.ToDouble(prior[0]["sp"]) + special) - (Convert.ToDouble(prior[0]["so"]) + personal));
        double cumTax = CumTaxLocal(cumTaxableRaw);
        double priorTax = Convert.ToDouble(prior[0]["tx"]);
        double tax = PayR2(Math.Max(0, cumTax - priorTax));
        return new PayCalc(gross, special, penE, medE, uneE, fundE, personal, penC, medC, uneC, fundC, company,
            PayR2(gross + company), cumGross, Math.Max(0, cumTaxableRaw), cumTax, priorTax, tax,
            PayR2(gross - personal - tax - deduct), months, socialBase, fundBase);
    }
    List<Dictionary<string, object?>> PayRowsLocal(string book, string ym) =>
        QueryLocal("SELECT * FROM cache_payroll WHERE book_id=$b AND ym=$y AND deleted=0 ORDER BY user_name", ("$b", book), ("$y", ym));
    static double PayGrossOf(Dictionary<string, object?> d) =>
        InvD(d["gross"]) > 0 ? InvD(d["gross"]) : PayR2(InvD(d["base"]) + InvD(d["bonus"]) + InvD(d["allowance"]));
    static string MaskCard(string card)
    {
        card = (card ?? "").Replace(" ", "");
        return card.Length <= 4 ? card : "****" + card.Substring(card.Length - 4);
    }
    void RefreshPayroll(string cur)
    {
        if (PayrollGrid == null || PayEmpGrid == null) return;
        if (_payUiBook != cur || PayThresholdBox.Text.Trim() == "")
        {
            _payUiBook = cur;
            var s = PaySettingsLocal(cur);
            PayThresholdBox.Text = PayS(s["threshold"]); PayPensionEmpBox.Text = PayS(s["pension_emp"]); PayPensionCoBox.Text = PayS(s["pension_co"]);
            PayMedicalEmpBox.Text = PayS(s["medical_emp"]); PayMedicalCoBox.Text = PayS(s["medical_co"]);
            PayUnempEmpBox.Text = PayS(s["unemployment_emp"]); PayUnempCoBox.Text = PayS(s["unemployment_co"]);
            PayFundEmpBox.Text = PayS(s["fund_emp"]); PayFundCoBox.Text = PayS(s["fund_co"]);
            if (PayTaxStartBox.Text.Trim() == "") PayTaxStartBox.Text = "1";
        }
        if (!_payEmpWired)
        {
            _payEmpWired = true;
            PayEmpGrid.SelectionChanged += (_, _) =>
            {
                int i = PayEmpGrid.SelectedIndex;
                if (i < 0 || i >= _payEmpIds.Count) return;
                var r = QueryLocal("SELECT * FROM cache_payroll_employees WHERE id=$id AND deleted=0", ("$id", _payEmpIds[i]));
                if (r.Count == 0) return;
                var d = r[0];
                PayEmpNameBox.Text = (string?)d["user_name"] ?? ""; PayBankNameBox.Text = (string?)d["bank_name"] ?? "";
                PayBankCardBox.Text = (string?)d["bank_card"] ?? ""; PaySpecialBox.Text = PayS(InvD(d["special_deduction"]));
                PaySocialBaseBox.Text = PayS(InvD(d["social_base"])); PayFundBaseBox.Text = PayS(InvD(d["fund_base"]));
                PayTaxStartBox.Text = Math.Clamp((int)InvD(d["tax_start_month"]), 1, 12).ToString();
            };
        }
        var emps = QueryLocal("SELECT * FROM cache_payroll_employees WHERE book_id=$b AND deleted=0 ORDER BY user_name", ("$b", cur));
        _payEmpIds = emps.Select(d => (string)d["id"]!).ToList();
        PayEmpGrid.ItemsSource = emps.Select(d => new
        {
            员工 = d["user_name"], 开户银行 = d["bank_name"], 银行卡号 = MaskCard((string?)d["bank_card"] ?? ""),
            专项附加扣除 = Money(d["special_deduction"]), 社保基数 = InvD(d["social_base"]) > 0 ? Money(d["social_base"]) : "按应发",
            公积金基数 = InvD(d["fund_base"]) > 0 ? Money(d["fund_base"]) : "按应发",
            个税起始月 = Math.Clamp((int)InvD(d["tax_start_month"]), 1, 12)
        }).ToList();
        var rows = PayRowsLocal(cur, _curMonth);
        _payrollIds = rows.Select(d => (string)d["id"]!).ToList();
        _payrollRowObjs = rows.Select(d => (object)new
        {
            员工 = d["user_name"], 基本工资 = Money(d["base"]), 奖金 = Money(d["bonus"]), 津贴 = Money(d["allowance"]),
            应发 = Money(PayGrossOf(d)), 专项附加 = Money(d["special_deduction"]),
            养老个人 = Money(d["pension_emp"]), 医疗个人 = Money(d["medical_emp"]), 失业个人 = Money(d["unemployment_emp"]), 公积金个人 = Money(d["fund_emp"]),
            社保公积金个人 = Money(d["social"]), 个税 = Money(d["tax"]), 其他扣款 = Money(d["deduct"]), 实发 = Money(d["net"]),
            单位社保公积金 = Money(d["company_social"]), 单位成本 = Money(d["company_cost"]),
            累计应发 = Money(d["cum_gross"]), 累计应纳税所得 = Money(d["cum_taxable"]), 累计税额 = Money(d["cum_tax"]),
            开户银行 = d["bank_name"], 卡号 = MaskCard((string?)d["bank_card"] ?? ""),
            状态 = (string?)d["status"] == "audited" ? "已审核" : "草稿", 审核人 = d["checker"],
            凭证 = (string?)d["voucher_id"] is { Length: > 0 } ? "已生成" : ""
        }).ToList();
        PayrollGrid.ItemsSource = _payrollRowObjs;
        double Sum(Func<Dictionary<string, object?>, double> f) => PayR2(rows.Sum(f));
        int audited = rows.Count(d => (string?)d["status"] == "audited");
        PayListTitle.Text = rows.Count == 0 ? $"工资表（{_curMonth}，暂无记录）" :
            $"工资表（{_curMonth}）：{rows.Count} 人，应发 {Money(Sum(PayGrossOf))}，社保公积金个人 {Money(Sum(d => InvD(d["social"])))}，个税 {Money(Sum(d => InvD(d["tax"])))}，实发 {Money(Sum(d => InvD(d["net"])))}，单位社保公积金 {Money(Sum(d => InvD(d["company_social"])))}，单位成本 {Money(Sum(d => InvD(d["company_cost"])))}；已审核 {audited}/{rows.Count}";
    }
    void OnPaySettingsSave(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        var vals = new Dictionary<string, double>
        {
            ["threshold"] = Num(PayThresholdBox.Text), ["pension_emp"] = Num(PayPensionEmpBox.Text), ["pension_co"] = Num(PayPensionCoBox.Text),
            ["medical_emp"] = Num(PayMedicalEmpBox.Text), ["medical_co"] = Num(PayMedicalCoBox.Text),
            ["unemployment_emp"] = Num(PayUnempEmpBox.Text), ["unemployment_co"] = Num(PayUnempCoBox.Text),
            ["fund_emp"] = Num(PayFundEmpBox.Text), ["fund_co"] = Num(PayFundCoBox.Text)
        };
        if (vals["threshold"] < 0 || vals.Any(kv => kv.Key != "threshold" && (kv.Value < 0 || kv.Value > 100)))
        { MessageBox.Show("起征点不能为负，各项比例须在 0~100% 之间"); return; }
        var exist = QueryLocal("SELECT id FROM cache_payroll_settings WHERE book_id=$b AND deleted=0 ORDER BY version DESC LIMIT 1", ("$b", book));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_payroll_settings(id,book_id,threshold,pension_emp,pension_co,medical_emp,medical_co,unemployment_emp,unemployment_co,fund_emp,fund_co,version,deleted) VALUES($id,$b,$th,$pe,$pc,$me,$mc,$ue,$uc,$fe,$fc,1,0) ON CONFLICT(id) DO UPDATE SET threshold=$th,pension_emp=$pe,pension_co=$pc,medical_emp=$me,medical_co=$mc,unemployment_emp=$ue,unemployment_co=$uc,fund_emp=$fe,fund_co=$fc,deleted=0",
            ("$id", id), ("$b", book), ("$th", vals["threshold"]), ("$pe", vals["pension_emp"]), ("$pc", vals["pension_co"]),
            ("$me", vals["medical_emp"]), ("$mc", vals["medical_co"]), ("$ue", vals["unemployment_emp"]), ("$uc", vals["unemployment_co"]),
            ("$fe", vals["fund_emp"]), ("$fc", vals["fund_co"]));
        var f = new Dictionary<string, string> { ["id"] = id, ["book_id"] = book };
        foreach (var kv in vals) f[kv.Key] = PayS(kv.Value);
        QueueChange("payroll_settings", f);
        _payUiBook = ""; // 刷新时按已保存值回填
        PaySettingsHint.Text = $"比例设置已保存（起征点 {Money(vals["threshold"])}，养老 {vals["pension_emp"]}/{vals["pension_co"]}、医疗 {vals["medical_emp"]}/{vals["medical_co"]}、失业 {vals["unemployment_emp"]}/{vals["unemployment_co"]}、公积金 {vals["fund_emp"]}/{vals["fund_co"]}，个人/单位%）。之后计算工资自动按此扣缴；已算月份需逐人重新保存才按新比例重算。";
        RefreshGrids();
    }
    void OnPayEmpSave(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        string name = PayEmpNameBox.Text.Trim(), bank = PayBankNameBox.Text.Trim(), card = PayBankCardBox.Text.Replace(" ", "").Replace("-", "").Trim();
        double special = Num(PaySpecialBox.Text), socialBase = Num(PaySocialBaseBox.Text), fundBase = Num(PayFundBaseBox.Text);
        int startMonth = (int)Num(PayTaxStartBox.Text); if (startMonth == 0) startMonth = 1;
        if (name == "") { MessageBox.Show("请填员工姓名"); return; }
        if (card != "" && (card.Length < 8 || card.Length > 30 || !card.All(char.IsDigit)))
        { MessageBox.Show("银行卡号应为 8~30 位数字（银行代发用），请核对"); return; }
        if (special < 0 || socialBase < 0 || fundBase < 0 || startMonth < 1 || startMonth > 12)
        { MessageBox.Show("专项附加扣除/缴费基数不能为负，个税起始月须在 1~12"); return; }
        var exist = PayEmpLocal(book, name);
        string id = exist != null ? (string)exist["id"]! : Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_payroll_employees(id,book_id,user_name,bank_name,bank_card,special_deduction,social_base,fund_base,tax_start_month,version,deleted) VALUES($id,$b,$n,$bn,$bc,$sp,$sb,$fb,$tm,1,0) ON CONFLICT(id) DO UPDATE SET user_name=$n,bank_name=$bn,bank_card=$bc,special_deduction=$sp,social_base=$sb,fund_base=$fb,tax_start_month=$tm,deleted=0",
            ("$id", id), ("$b", book), ("$n", name), ("$bn", bank), ("$bc", card), ("$sp", special), ("$sb", socialBase), ("$fb", fundBase), ("$tm", startMonth));
        QueueChange("payroll_employees", new() { ["id"] = id, ["book_id"] = book, ["user_name"] = name, ["bank_name"] = bank, ["bank_card"] = card,
            ["special_deduction"] = PayS(special), ["social_base"] = PayS(socialBase), ["fund_base"] = PayS(fundBase), ["tax_start_month"] = startMonth.ToString() });
        if (PayNameBox.Text.Trim() == "") PayNameBox.Text = name;
        PayEmpHint.Text = $"员工档案已保存：{name}（专项附加 {Money(special)}/月，社保基数 {(socialBase > 0 ? Money(socialBase) : "按应发")}，公积金基数 {(fundBase > 0 ? Money(fundBase) : "按应发")}，个税起始月 {startMonth}，卡号 {(card == "" ? "未填" : MaskCard(card))}）。";
        RefreshGrids();
    }
    void OnPayEmpDelete(object sender, RoutedEventArgs e)
    {
        int sel = PayEmpGrid.SelectedIndex;
        if (sel < 0 || sel >= _payEmpIds.Count) { MessageBox.Show("请先在员工档案列表选中要删除的档案"); return; }
        string id = _payEmpIds[sel];
        var r = QueryLocal("SELECT user_name FROM cache_payroll_employees WHERE id=$id AND deleted=0", ("$id", id));
        if (r.Count == 0) return;
        if (MessageBox.Show($"确认删除员工档案「{r[0]["user_name"]}」？已算工资记录不受影响，之后算工资将无专项附加/基数/卡号档案。", "删除员工档案", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        ExecLocal("UPDATE cache_payroll_employees SET deleted=1 WHERE id=$id", ("$id", id));
        QueueChange("payroll_employees", new() { ["id"] = id, ["book_id"] = CurBook(), ["user_name"] = (string?)r[0]["user_name"] ?? "" }, deleted: true);
        PayEmpHint.Text = $"员工档案「{r[0]["user_name"]}」已删除。";
        RefreshGrids();
    }
    bool PayInput(out string book, out string name, out double baseAmt, out double bonus, out double allowance, out double deduct)
    {
        book = CurBook(); name = PayNameBox.Text.Trim();
        baseAmt = Num(PayBaseBox.Text); bonus = Num(PayBonusBox.Text); allowance = Num(PayAllowanceBox.Text); deduct = Num(PayDeductBox.Text);
        if (book == "") { MessageBox.Show("请先新建账套"); return false; }
        if (name == "") { MessageBox.Show("请填员工姓名（与员工档案同名自动取专项附加/基数/卡号）"); return false; }
        if (baseAmt < 0 || bonus < 0 || allowance < 0 || deduct < 0) { MessageBox.Show("基本工资/奖金/津贴/其他扣款不能为负"); return false; }
        if (baseAmt + bonus + allowance <= 0) { MessageBox.Show("应发工资（基本+奖金+津贴）须大于 0"); return false; }
        return true;
    }
    string PayCalcText(string name, PayCalc c, double deduct) =>
        $"{name} {_curMonth}：应发 {Money(c.Gross)}（社保基数 {Money(c.SocialBase)}、公积金基数 {Money(c.FundBase)}），" +
        $"社保公积金个人 {Money(c.Personal)}（养老 {Money(c.PenE)}+医疗 {Money(c.MedE)}+失业 {Money(c.UneE)}+公积金 {Money(c.FundE)}），" +
        $"单位 {Money(c.Company)}（养老 {Money(c.PenC)}+医疗 {Money(c.MedC)}+失业 {Money(c.UneC)}+公积金 {Money(c.FundC)}），单位成本 {Money(c.CompanyCost)}；" +
        $"累计预扣（累计 {c.Months} 个月）：累计应发 {Money(c.CumGross)}，累计应纳税所得 {Money(c.CumTaxable)}（专项附加 {Money(c.Special)}/月），" +
        $"累计税额 {Money(c.CumTax)}-已预扣 {Money(c.PriorTax)}=本月个税 {Money(c.Tax)}；其他扣款 {Money(deduct)}，实发 {Money(c.Net)}。";
    async void OnPayCalcPreview(object sender, RoutedEventArgs e)
    {
        if (!PayInput(out var book, out var name, out var b, out var bo, out var al, out var de)) return;
        var exist = QueryLocal("SELECT id FROM cache_payroll WHERE book_id=$b AND ym=$y AND user_name=$n AND deleted=0", ("$b", book), ("$y", _curMonth), ("$n", name));
        var c = CalcPayrollLocal(book, _curMonth, name, b, bo, al, de, exist.Count > 0 ? (string)exist[0]["id"]! : "");
        PayTaxBox.Text = PayAmt(c.Tax); PaySocialBox.Text = PayAmt(c.Personal);
        string text = "试算预览（未保存）：" + PayCalcText(name, c, de);
        PayHint.Text = text;
        if (!string.IsNullOrEmpty(_token))
        {
            var doc = await ApiPostFull("/api/payroll/calc", new Dictionary<string, string>
            {
                ["book_id"] = book, ["ym"] = _curMonth, ["user_name"] = name,
                ["base"] = PayS(b), ["bonus"] = PayS(bo), ["allowance"] = PayS(al), ["deduct"] = PayS(de)
            });
            if (doc is { } d && d.TryGetProperty("ok", out var ok) && ok.GetBoolean())
            {
                double sTax = d.GetProperty("tax").GetDouble(), sPersonal = d.GetProperty("personal_total").GetDouble();
                PayHint.Text = text + (Math.Abs(sTax - c.Tax) < 0.005 && Math.Abs(sPersonal - c.Personal) < 0.005
                    ? " 服务器试算一致 ✓"
                    : $" 服务器试算：个税 {Money(sTax)}、社保个人 {Money(sPersonal)}（与本地不同，多为比例设置/员工档案尚未同步，保存同步后以服务器复算为准）。");
            }
        }
    }
    void SavePayroll()
    {
        if (!PayInput(out var book, out var name, out var b, out var bo, out var al, out var de)) return;
        if (PeriodLockedLocal(book, _curMonth)) { MessageBox.Show(_curMonth + " 已结账锁定，不能计算/修改工资"); return; }
        var exist = QueryLocal("SELECT * FROM cache_payroll WHERE book_id=$b AND ym=$y AND user_name=$n AND deleted=0", ("$b", book), ("$y", _curMonth), ("$n", name));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        if (exist.Count > 0 && (string?)exist[0]["status"] == "audited")
        { MessageBox.Show($"{name} {_curMonth} 工资已审核锁定，不能修改重算"); return; }
        if (exist.Count > 0 && (string?)exist[0]["voucher_id"] is { Length: > 0 })
        { MessageBox.Show($"{name} {_curMonth} 工资已生成凭证，不能修改重算（请先处理原凭证）"); return; }
        var c = CalcPayrollLocal(book, _curMonth, name, b, bo, al, de, id);
        var emp = PayEmpLocal(book, name);
        string bankName = emp != null ? (string?)emp["bank_name"] ?? "" : exist.Count > 0 ? (string?)exist[0]["bank_name"] ?? "" : "";
        string bankCard = emp != null ? (string?)emp["bank_card"] ?? "" : exist.Count > 0 ? (string?)exist[0]["bank_card"] ?? "" : "";
        ExecLocal("""
            INSERT INTO cache_payroll(id,book_id,ym,user_id,user_name,base,bonus,allowance,deduct,gross,special_deduction,
              pension_emp,medical_emp,unemployment_emp,fund_emp,pension_co,medical_co,unemployment_co,fund_co,
              tax,social,company_social,company_cost,cum_gross,cum_taxable,cum_tax,bank_name,bank_card,auto_calc,net,status,checker,voucher_id,version,deleted)
            VALUES($id,$bk,$ym,'',$n,$b,$bo,$al,$de,$gr,$sp,$pe,$me,$ue,$fe,$pc,$mc,$uc,$fc,$t,$s,$cs,$cc,$cg,$ct,$ctx,$bn,$bc,1,$net,'draft','','',1,0)
            ON CONFLICT(id) DO UPDATE SET base=$b,bonus=$bo,allowance=$al,deduct=$de,gross=$gr,special_deduction=$sp,
              pension_emp=$pe,medical_emp=$me,unemployment_emp=$ue,fund_emp=$fe,pension_co=$pc,medical_co=$mc,unemployment_co=$uc,fund_co=$fc,
              tax=$t,social=$s,company_social=$cs,company_cost=$cc,cum_gross=$cg,cum_taxable=$ct,cum_tax=$ctx,
              bank_name=$bn,bank_card=$bc,auto_calc=1,net=$net,status='draft',checker='',deleted=0
            """,
            ("$id", id), ("$bk", book), ("$ym", _curMonth), ("$n", name), ("$b", b), ("$bo", bo), ("$al", al), ("$de", de),
            ("$gr", c.Gross), ("$sp", c.Special), ("$pe", c.PenE), ("$me", c.MedE), ("$ue", c.UneE), ("$fe", c.FundE),
            ("$pc", c.PenC), ("$mc", c.MedC), ("$uc", c.UneC), ("$fc", c.FundC), ("$t", c.Tax), ("$s", c.Personal),
            ("$cs", c.Company), ("$cc", c.CompanyCost), ("$cg", c.CumGross), ("$ct", c.CumTaxable), ("$ctx", c.CumTax),
            ("$bn", bankName), ("$bc", bankCard), ("$net", c.Net));
        QueueChange("payroll", new()
        {
            ["id"] = id, ["book_id"] = book, ["ym"] = _curMonth, ["user_id"] = "", ["user_name"] = name,
            ["base"] = PayS(b), ["bonus"] = PayS(bo), ["allowance"] = PayS(al), ["deduct"] = PayS(de),
            ["gross"] = PayS(c.Gross), ["special_deduction"] = PayS(c.Special),
            ["pension_emp"] = PayS(c.PenE), ["medical_emp"] = PayS(c.MedE), ["unemployment_emp"] = PayS(c.UneE), ["fund_emp"] = PayS(c.FundE),
            ["pension_co"] = PayS(c.PenC), ["medical_co"] = PayS(c.MedC), ["unemployment_co"] = PayS(c.UneC), ["fund_co"] = PayS(c.FundC),
            ["tax"] = PayS(c.Tax), ["social"] = PayS(c.Personal), ["company_social"] = PayS(c.Company), ["company_cost"] = PayS(c.CompanyCost),
            ["cum_gross"] = PayS(c.CumGross), ["cum_taxable"] = PayS(c.CumTaxable), ["cum_tax"] = PayS(c.CumTax),
            ["bank_name"] = bankName, ["bank_card"] = bankCard, ["auto_calc"] = "1", ["net"] = PayS(c.Net), ["status"] = "draft"
        });
        PayTaxBox.Text = PayAmt(c.Tax); PaySocialBox.Text = PayAmt(c.Personal);
        var later = QueryLocal("SELECT COUNT(*) AS c FROM cache_payroll WHERE book_id=$b AND user_name=$n AND deleted=0 AND substr(ym,1,4)=$y AND ym>$ym",
            ("$b", book), ("$n", name), ("$y", _curMonth.Substring(0, 4)), ("$ym", _curMonth));
        PayHint.Text = (exist.Count > 0 ? "已修改重算：" : "已计算保存：") + PayCalcText(name, c, de)
            + (Convert.ToInt64(later[0]["c"] ?? 0L) > 0 ? " 注意：本年后续月份已有该员工工资，累计个税受本月影响，请逐月重新保存后续月份。" : "")
            + (bankCard == "" ? " 该员工未填银行卡号，银行代发将跳过（请在员工档案补卡号后重新保存本月工资）。" : "");
        RefreshGrids();
    }
    async void OnPayAudit(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (!Can("payroll", "audit")) { MessageBox.Show("无工资审核权限（需管理员授权）"); return; }
        if (PeriodLockedLocal(book, _curMonth)) { MessageBox.Show(_curMonth + " 已结账锁定，不能审核工资"); return; }
        var rows = PayRowsLocal(book, _curMonth).Where(d => (string?)d["status"] != "audited").ToList();
        if (rows.Count == 0) { MessageBox.Show(_curMonth + " 无待审核工资（可能尚未计算或已全部审核）"); return; }
        if (MessageBox.Show($"确认审核 {_curMonth} 工资 {rows.Count} 人？审核后锁定，不能修改重算。", "审核本月工资", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        if (!string.IsNullOrEmpty(_token))
        {
            await SyncAsync(); // 先推送待同步工资，服务器按其数据审核
            var doc = await ApiPost("/api/payroll/audit", new Dictionary<string, string> { ["book_id"] = book, ["ym"] = _curMonth });
            if (doc == null) return;
            await SyncAsync();
            PayListHint.Text = $"{_curMonth} 工资已审核 {doc.Value.GetProperty("count").GetInt32()} 人（服务器确认）。";
        }
        else
        {
            var changes = new List<object>();
            foreach (var d in rows)
            {
                ExecLocal("UPDATE cache_payroll SET status='audited', checker=$c WHERE id=$id", ("$c", _user), ("$id", d["id"]));
                changes.Add(Chg("payroll", new Dictionary<string, string> { ["id"] = (string)d["id"]!, ["book_id"] = book, ["ym"] = _curMonth,
                    ["user_name"] = (string?)d["user_name"] ?? "", ["status"] = "audited", ["checker"] = _user }));
            }
            QueueMany(changes);
            PayListHint.Text = $"{_curMonth} 工资已离线审核 {rows.Count} 人，联网同步时服务器校验审核权限后生效。";
        }
        RefreshGrids();
    }
    async void OnPayVoucher(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("生成工资凭证需联网登录服务器（服务器权威生成凭证）"); return; }
        if (PeriodLockedLocal(book, _curMonth)) { MessageBox.Show(_curMonth + " 已结账锁定，不能生成工资凭证"); return; }
        var rows = PayRowsLocal(book, _curMonth).Where(d => (string?)d["voucher_id"] is not { Length: > 0 }).ToList();
        if (rows.Count == 0) { MessageBox.Show(_curMonth + " 无未生成凭证的工资记录（可能尚未计算或已生成过）"); return; }
        double gross = PayR2(rows.Sum(PayGrossOf)), company = PayR2(rows.Sum(d => InvD(d["company_social"]))),
               personal = PayR2(rows.Sum(d => InvD(d["social"]))), tax = PayR2(rows.Sum(d => InvD(d["tax"]))), net = PayR2(rows.Sum(d => InvD(d["net"])));
        bool audited = PayVoucherAuditedCheck.IsChecked == true;
        if (MessageBox.Show($"为 {_curMonth} {rows.Count} 人生成工资凭证（{(audited ? "已审核" : "草稿")}）？\n借 5602 管理费用 {Money(PayR2(gross + company))}（应发 {Money(gross)}+单位社保公积金 {Money(company)}）\n贷 2211 应付职工薪酬 {Money(net)}（实发）+ {Money(PayR2(personal + company))}（社保公积金）\n贷 2221 代扣个税 {Money(tax)}",
                "生成工资凭证", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await SyncAsync();
        var doc = await ApiPost("/api/payroll/voucher", new Dictionary<string, string>
            { ["book_id"] = book, ["ym"] = _curMonth, ["audited"] = audited ? "1" : "0" });
        if (doc == null) return;
        await SyncAsync();
        PayListHint.Text = $"工资凭证已生成：{doc.Value.GetProperty("count").GetInt32()} 人，借方合计 {Money(doc.Value.GetProperty("debit_total").GetDouble())}（{(audited ? "已审核" : "草稿")}），可在凭证页查看。";
        RefreshGrids();
        MessageBox.Show(PayListHint.Text);
    }
    void OnPaySlipsPrint(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        var all = PayRowsLocal(book, _curMonth);
        var selIdx = PayrollGrid.SelectedItems.Cast<object>()
            .Select(o => _payrollRowObjs.IndexOf(o)).Where(i => i >= 0 && i < all.Count).Distinct().OrderBy(i => i).ToList();
        var rows = selIdx.Count > 0 ? selIdx.Select(i => all[i]).ToList() : all;
        if (rows.Count == 0) { MessageBox.Show(_curMonth + " 暂无工资记录可打印工资条"); return; }
        var dlg = new PrintDialog();
        if (dlg.ShowDialog() != true) return;
        double pageW = dlg.PrintableAreaWidth, pageH = dlg.PrintableAreaHeight;
        var doc = new System.Windows.Documents.FixedDocument();
        doc.DocumentPaginator.PageSize = new Size(pageW, pageH);
        string company = CurBookName();
        for (int pi = 0; pi < rows.Count; pi++)
        {
            var d = rows[pi];
            var page = new System.Windows.Documents.FixedPage { Width = pageW, Height = pageH };
            var panel = new StackPanel { Margin = new Thickness(48, 42, 48, 42), Width = Math.Max(300, pageW - 96) };
            panel.Children.Add(new TextBlock { Text = $"{company} 工资条", FontSize = 20, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center });
            panel.Children.Add(new TextBlock
            {
                Text = $"月份：{_curMonth}　员工：{d["user_name"]}　状态：{((string?)d["status"] == "audited" ? "已审核" : "草稿")}　打印日期：{DateTime.Now:yyyy-MM-dd}",
                FontSize = 13, Margin = new Thickness(0, 10, 0, 14), HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69))
            });
            void Line(string label, string value, bool bold = false)
            {
                var g = new Grid();
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(170) });
                var a = new TextBlock { Text = label, FontSize = bold ? 15 : 13, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, Margin = new Thickness(8, 5, 8, 5) };
                var b2 = new TextBlock { Text = value, FontSize = bold ? 15 : 13, FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, Margin = new Thickness(8, 5, 8, 5), TextAlignment = TextAlignment.Right };
                var border = new Border { BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)), BorderThickness = new Thickness(0.5),
                    Background = bold ? new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)) : Brushes.White };
                Grid.SetColumn(b2, 1); g.Children.Add(a); g.Children.Add(b2); border.Child = g;
                panel.Children.Add(border);
            }
            Line("基本工资", Money(d["base"])); Line("奖金", Money(d["bonus"])); Line("津贴补贴", Money(d["allowance"]));
            Line("应发工资", Money(PayGrossOf(d)), true);
            Line("专项附加扣除（计税扣除，非扣款）", Money(d["special_deduction"]));
            Line("养老个人", Money(d["pension_emp"])); Line("医疗个人", Money(d["medical_emp"]));
            Line("失业个人", Money(d["unemployment_emp"])); Line("公积金个人", Money(d["fund_emp"]));
            Line("社保公积金个人合计", Money(d["social"]), true);
            Line("个人所得税（累计预扣）", Money(d["tax"]));
            Line("其他扣款", Money(d["deduct"]));
            Line("实发工资", Money(d["net"]), true);
            Line("单位社保公积金（单位承担，参考）", Money(d["company_social"]));
            Line("本年累计应发 / 累计应纳税所得 / 累计税额", $"{Money(d["cum_gross"])} / {Money(d["cum_taxable"])} / {Money(d["cum_tax"])}");
            if ((string?)d["bank_card"] is { Length: > 0 })
                Line("代发银行 / 卡号", $"{d["bank_name"]} {MaskCard((string)d["bank_card"]!)}");
            panel.Children.Add(new TextBlock { Text = "✂ - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - - -",
                FontSize = 12, Margin = new Thickness(0, 22, 0, 0), HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromRgb(0x94, 0xA3, 0xB8)) });
            panel.Children.Add(new TextBlock { Text = $"第 {pi + 1} 页 / 共 {rows.Count} 页（逐人一页）", FontSize = 11,
                Margin = new Thickness(0, 10, 0, 0), HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)) });
            page.Children.Add(panel);
            var content = new System.Windows.Documents.PageContent();
            ((System.Windows.Markup.IAddChild)content).AddChild(page);
            doc.Pages.Add(content);
        }
        dlg.PrintDocument(doc.DocumentPaginator, $"工资条 {_curMonth}");
        PayListHint.Text = $"已送打印工资条 {rows.Count} 人（逐人一页{(selIdx.Count > 0 ? "，仅选中员工" : "，本月全部")}）。";
    }
    void OnPayBankExport(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        var rows = PayRowsLocal(book, _curMonth);
        if (rows.Count == 0) { MessageBox.Show(_curMonth + " 暂无工资记录可导出银行代发文件"); return; }
        var ready = new List<string[]>(); var missing = new List<string>();
        foreach (var d in rows)
        {
            string name = (string?)d["user_name"] ?? "";
            string card = ((string?)d["bank_card"] ?? "").Replace(" ", "");
            string bank = (string?)d["bank_name"] ?? "";
            if (card == "")
            {
                var emp = PayEmpLocal(book, name);
                if (emp != null) { card = ((string?)emp["bank_card"] ?? "").Replace(" ", ""); if (bank == "") bank = (string?)emp["bank_name"] ?? ""; }
            }
            if (card == "") { missing.Add(name); continue; }
            ready.Add(new[] { name, bank, card, PayAmt(InvD(d["net"])), _curMonth + "工资" });
        }
        if (ready.Count == 0)
        { MessageBox.Show("本月员工均未填银行卡号，无法导出代发文件。请先在「员工工资档案」补卡号，并重新保存本月工资。\n无卡号：" + string.Join("、", missing)); return; }
        var dlg = new SaveFileDialog { FileName = $"银行代发-{_curMonth}.csv", Filter = "CSV 文件 (*.csv)|*.csv" };
        if (dlg.ShowDialog() != true) return;
        var sb = new StringBuilder();
        sb.AppendLine("姓名,开户银行,银行卡号,金额,备注");
        foreach (var r in ready)
            sb.AppendLine(string.Join(",", r.Select(c => "\"" + (c ?? "").Replace("\"", "\"\"") + "\"")));
        System.IO.File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        double total = PayR2(ready.Sum(r => double.Parse(r[3], System.Globalization.CultureInfo.InvariantCulture)));
        string msg = $"银行代发CSV已导出：{dlg.FileName}\n{ready.Count} 人，合计 {Money(total)} 元（列：姓名/开户银行/银行卡号/金额/备注）。"
            + (missing.Count > 0 ? $"\n无卡号已跳过 {missing.Count} 人：{string.Join("、", missing)}（补档案卡号后重新保存工资再导出）。" : "")
            + "\n上传网银前请按开户银行代发模板核对列序与格式。";
        PayListHint.Text = msg.Replace("\n", " ");
        MessageBox.Show(msg);
    }
    void OnPayExportCsv(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        var rows = PayRowsLocal(book, _curMonth);
        if (rows.Count == 0) { MessageBox.Show(_curMonth + " 暂无工资记录可导出"); return; }
        var headers = new[] { "月份", "员工", "基本工资", "奖金", "津贴", "应发", "专项附加扣除", "养老个人", "医疗个人", "失业个人", "公积金个人",
            "社保公积金个人", "个税", "其他扣款", "实发", "养老单位", "医疗单位", "失业单位", "公积金单位", "单位社保公积金", "单位成本",
            "累计应发", "累计应纳税所得", "累计税额", "开户银行", "银行卡号", "状态", "审核人" };
        string[] Row(Dictionary<string, object?> d) => new[]
        {
            _curMonth, (string?)d["user_name"] ?? "", PayAmt(InvD(d["base"])), PayAmt(InvD(d["bonus"])), PayAmt(InvD(d["allowance"])),
            PayAmt(PayGrossOf(d)), PayAmt(InvD(d["special_deduction"])), PayAmt(InvD(d["pension_emp"])), PayAmt(InvD(d["medical_emp"])),
            PayAmt(InvD(d["unemployment_emp"])), PayAmt(InvD(d["fund_emp"])), PayAmt(InvD(d["social"])), PayAmt(InvD(d["tax"])),
            PayAmt(InvD(d["deduct"])), PayAmt(InvD(d["net"])), PayAmt(InvD(d["pension_co"])), PayAmt(InvD(d["medical_co"])),
            PayAmt(InvD(d["unemployment_co"])), PayAmt(InvD(d["fund_co"])), PayAmt(InvD(d["company_social"])), PayAmt(InvD(d["company_cost"])),
            PayAmt(InvD(d["cum_gross"])), PayAmt(InvD(d["cum_taxable"])), PayAmt(InvD(d["cum_tax"])),
            (string?)d["bank_name"] ?? "", (string?)d["bank_card"] ?? "", (string?)d["status"] == "audited" ? "已审核" : "草稿", (string?)d["checker"] ?? ""
        };
        var list = rows.Select(Row).ToList();
        double S(Func<Dictionary<string, object?>, double> f) => PayR2(rows.Sum(f));
        list.Add(new[] { _curMonth, "合计", PayAmt(S(d => InvD(d["base"]))), PayAmt(S(d => InvD(d["bonus"]))), PayAmt(S(d => InvD(d["allowance"]))),
            PayAmt(S(PayGrossOf)), PayAmt(S(d => InvD(d["special_deduction"]))), PayAmt(S(d => InvD(d["pension_emp"]))), PayAmt(S(d => InvD(d["medical_emp"]))),
            PayAmt(S(d => InvD(d["unemployment_emp"]))), PayAmt(S(d => InvD(d["fund_emp"]))), PayAmt(S(d => InvD(d["social"]))), PayAmt(S(d => InvD(d["tax"]))),
            PayAmt(S(d => InvD(d["deduct"]))), PayAmt(S(d => InvD(d["net"]))), PayAmt(S(d => InvD(d["pension_co"]))), PayAmt(S(d => InvD(d["medical_co"]))),
            PayAmt(S(d => InvD(d["unemployment_co"]))), PayAmt(S(d => InvD(d["fund_co"]))), PayAmt(S(d => InvD(d["company_social"]))), PayAmt(S(d => InvD(d["company_cost"]))),
            "", "", "", "", "", "", "" });
        ExportCsv($"工资表-{_curMonth}", headers, list);
    }
    void OnPayPrintTable(object sender, RoutedEventArgs e)
    {
        var book = CurBook(); if (book == "") { MessageBox.Show("请先新建账套"); return; }
        var rows = PayRowsLocal(book, _curMonth);
        if (rows.Count == 0) { MessageBox.Show(_curMonth + " 暂无工资记录可打印"); return; }
        var headers = new[] { "员工", "基本", "奖金", "津贴", "应发", "社保公积金个人", "个税", "其他扣款", "实发", "单位社保公积金", "单位成本", "状态" };
        var list = rows.Select(d => new[]
        {
            (string?)d["user_name"] ?? "", Money(d["base"]), Money(d["bonus"]), Money(d["allowance"]), Money(PayGrossOf(d)),
            Money(d["social"]), Money(d["tax"]), Money(d["deduct"]), Money(d["net"]), Money(d["company_social"]), Money(d["company_cost"]),
            (string?)d["status"] == "audited" ? "已审核" : "草稿"
        }).ToList();
        double S(Func<Dictionary<string, object?>, double> f) => PayR2(rows.Sum(f));
        list.Add(new[] { "合计", Money(S(d => InvD(d["base"]))), Money(S(d => InvD(d["bonus"]))), Money(S(d => InvD(d["allowance"]))),
            Money(S(PayGrossOf)), Money(S(d => InvD(d["social"]))), Money(S(d => InvD(d["tax"]))), Money(S(d => InvD(d["deduct"]))),
            Money(S(d => InvD(d["net"]))), Money(S(d => InvD(d["company_social"]))), Money(S(d => InvD(d["company_cost"]))), "" });
        PrintTablePaged($"工资表 {_curMonth}", headers, list, CurBookName(), _curMonth);
    }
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

    // ===== 补功能第4批：税务（增值税申报表/进项勾选台账）+ 往来管理（账龄/催款单/核销细化）=====
    // 口径与服务器 /api/tax/*、/api/arap/* 一致：全部未删除凭证（含草稿）；发票金额按不含税登记；
    // 申报进项只计已勾选/已抵扣且勾选所属期在申报期内的进项税额；2221子科目按名称识别作核对/转出/已缴。
    // 诚实标注：无法直连税务局接口（需税局账号/UK），勾选为本地台账，税局结果 CSV 导入对账。
    // 本地先行+同步推送（离线可用），服务器同步守卫校验勾选状态/纳税人类型合法值与反核销权限。
    static string InvNum(double v) => v.ToString(System.Globalization.CultureInfo.InvariantCulture);
    static List<string> SelectedIds(DataGrid grid, List<object> rowObjs, List<string> ids)
    {
        var result = new List<string>();
        foreach (var item in grid.SelectedItems)
            for (int i = 0; i < rowObjs.Count && i < ids.Count; i++)
                if (ReferenceEquals(rowObjs[i], item)) { result.Add(ids[i]); break; }
        return result.Distinct().ToList();
    }
    string BookTaxpayerType(string book)
    {
        var r = QueryLocal("SELECT COALESCE(taxpayer_type,'小规模纳税人') AS t FROM cache_books WHERE id=$id AND deleted=0", ("$id", book));
        return r.Count > 0 && (string?)r[0]["t"] == "一般纳税人" ? "一般纳税人" : "小规模纳税人";
    }
    void RefreshTaxArap(string cur)
    {
        if (TaxGrid == null || AgingGrid == null) return;
        if (cur != _taxBookId) { _taxBookId = cur; _taxViewType = ""; }
        if (CheckPeriodBox.Text.Trim() == "") CheckPeriodBox.Text = _curMonth;
        if (TaxFromBox.Text.Trim() == "") TaxFromBox.Text = _curMonth;
        if (TaxToBox.Text.Trim() == "") TaxToBox.Text = TaxFromBox.Text.Trim();
        if (AgingAsOfBox.Text.Trim() == "") AgingAsOfBox.Text = DateTime.Now.ToString("yyyy-MM-dd");
        if (SettleDateBox.Text.Trim() == "") SettleDateBox.Text = DateTime.Now.ToString("yyyy-MM-dd");
        RefreshTax(cur);
        RefreshAging(cur);
        RefreshDunningPartners(cur);
        RefreshSettleRecords(cur);
    }
    (string title, string[] headers, List<string[]> rows, string err, string taxpayerType, double rate, double payable, double creditCarry, string checkSummary)
        BuildVatClient(string book, string from, string to, string typeIn)
    {
        string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
        if (book == "") return ("", noH, noR, "请先新建/选择账套", "", 0, 0, 0, "");
        if (!ValidYm(from) || !ValidYm(to)) return ("", noH, noR, "期间格式应为 yyyy-MM（如 2026-12）", "", 0, 0, 0, "");
        if (string.CompareOrdinal(from, to) > 0) return ("", noH, noR, "起始期间不能晚于结束期间", "", 0, 0, 0, "");
        var bookRow = QueryLocal("SELECT company, tax_no, COALESCE(taxpayer_type,'小规模纳税人') AS taxpayer_type FROM cache_books WHERE id=$b AND deleted=0", ("$b", book));
        if (bookRow.Count == 0) return ("", noH, noR, "账套不存在", "", 0, 0, 0, "");
        string company = (string?)bookRow[0]["company"] ?? "", taxNo = (string?)bookRow[0]["tax_no"] ?? "";
        string taxpayerType = typeIn == "一般纳税人" ? "一般纳税人" : typeIn == "小规模纳税人" ? "小规模纳税人"
            : (string?)bookRow[0]["taxpayer_type"] == "一般纳税人" ? "一般纳税人" : "小规模纳税人";
        bool general = taxpayerType == "一般纳税人";
        string S(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) ? v?.ToString() ?? "" : "";
        double N(Dictionary<string, object?> d, string k) => d.TryGetValue(k, out var v) && v != null ? Convert.ToDouble(v) : 0;
        bool InP(string ym) => ym.Length >= 7 && string.CompareOrdinal(ym[..7], from) >= 0 && string.CompareOrdinal(ym[..7], to) <= 0;
        var invoices = QueryLocal("SELECT kind, inv_no, inv_date, partner_name, amount, tax, COALESCE(check_status,'未勾选') AS check_status, COALESCE(check_period,'') AS check_period FROM cache_invoices WHERE book_id=$b AND deleted=0", ("$b", book));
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
        var subjects2221 = QueryLocal("SELECT code, name, direction, COALESCE(opening,0) AS opening FROM cache_subjects WHERE book_id=$b AND deleted=0 AND code LIKE '2221%'", ("$b", book));
        var name2221 = subjects2221.GroupBy(x => S(x, "code")).ToDictionary(g => g.Key, g => S(g.First(), "name"));
        var lines2221 = QueryLocal("SELECT v.ym, l.subject_code AS code, l.subject_name AS name, l.debit, l.credit FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND l.subject_code LIKE '2221%'", ("$b", book));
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
        foreach (var r in QueryLocal("SELECT line_key, amount FROM cache_tax_adjustments WHERE book_id=$b AND period_key=$p AND deleted=0", ("$b", book), ("$p", from + "_" + to)))
            adj[S(r, "line_key")] = N(r, "amount");
        double Adj(string k) => adj.GetValueOrDefault(k);
        string Src(double auto, string key, string autoSrc)
        {
            double a = Adj(key);
            return a == 0 ? autoSrc : Math.Abs(auto) < 0.005 ? $"手工调整 {Money(a)}" : $"自动 {Money(auto)} + 手工调整 {Money(a)}（{autoSrc}）";
        }
        string periodText = from == to ? from : from + " 至 " + to;
        string head = company + (taxNo != "" ? $"（税号 {taxNo}）" : "") + $" · {periodText}";
        var rows = new List<string[]>();
        void Row(string no, string name, double amt, string src) => rows.Add(new[] { no, name, Money(Math.Round(amt, 2)), src });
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
            Row("3", "进项税额", input, Src(inputAuto, "g3", $"已勾选/已抵扣进项发票 {inChecked.Count} 张（已勾选 {Money(inputCheckedOnly)} + 已抵扣 {Money(inputDeducted)}），未勾选不计"));
            Row("4", "上期留抵税额", openCredit, Src(openCreditAuto, "g4", "2221应交税费期初借方余额（无借方余额为0）"));
            Row("5", "进项税额转出", transfer, Src(vTransfer, "g5", hasSub ? "凭证2221进项税额转出子科目贷方净额" : "凭证无进项转出子科目分录，可手工调整"));
            Row("6", "免抵退应退税额", exemptRefund, Adj("g6") == 0 ? "无自动取数，需要时手工调整填入" : $"手工调整 {Money(Adj("g6"))}");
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
            Row("4", "减免税额", relief, Adj("s4") == 0 ? "无自动取数，符合减免政策时手工调整填入" : $"手工调整 {Money(Adj("s4"))}");
            Row("5", "本期应纳税额（3-4，不小于0）", payable, relief > calcTax ? "减免超过应纳税额，本期应纳为0" : "自动计算");
            Row("6", "本期已缴税额", paid, Src(vPaid, "s6", hasSub ? "凭证2221已交/已缴税金子科目借方净额" : "凭证无已交税金子科目分录，可手工调整"));
            Row("7", "本期应补（退）税额（5-6）", payable - paid, "自动计算，负数表示应退/多缴");
        }
        Row("核对", "销项发票价税合计（金额+税额）", salesAuto + outputAuto, $"申报期销项发票 {outInv.Count} 张");
        Row("核对", "进项发票未勾选税额（未计入进项）", uncheckedTax, $"申报期开票未勾选进项 {inUnchecked.Count} 张，勾选后计入所属期进项");
        Row("核对", "凭证2221本期借方发生额", dr2221, "全部未删除凭证2221含下级");
        Row("核对", "凭证2221本期贷方发生额", cr2221, "全部未删除凭证2221含下级");
        Row("核对", "凭证2221期末余额（贷方为正）", -end2221, end2221 < -0.004 ? "贷方余额=应交未交" : end2221 > 0.004 ? "借方余额=留抵/预缴" : "余额为0");
        if (hasSub)
        {
            Row("核对", "凭证2221销项税额子科目贷方净额", vOutput, Math.Abs(vOutput - outputAuto) < 0.01 ? "与销项发票税额相符 ✓" : $"与销项发票税额差 {Money(vOutput - outputAuto)}，请核对发票台账与凭证");
            Row("核对", "凭证2221进项税额子科目借方净额", vInput, Math.Abs(vInput - inputAuto) < 0.01 ? "与已勾选进项税额相符 ✓" : $"与已勾选进项税额差 {Money(vInput - inputAuto)}，请核对勾选与凭证");
        }
        else
            rows.Add(new[] { "核对", "凭证2221子科目识别", "—", "2221无销项/进项/已交子科目分录，申报表以发票台账+勾选台账为准，2221仅作总额核对" });
        string title = general ? $"增值税纳税申报表（一般纳税人适用）主表（{head}）" : $"增值税纳税申报表（小规模纳税人适用）（{head}）";
        string checkSummary = $"申报期 {periodText}：已勾选进项 {inChecked.Count(x => S(x, "check_status") == "已勾选")} 张税额 {Money(inputCheckedOnly)} 元，"
            + $"已抵扣 {inChecked.Count(x => S(x, "check_status") == "已抵扣")} 张税额 {Money(inputDeducted)} 元，合计计入进项 {Money(inputAuto)} 元；"
            + $"申报期开票未勾选 {inUnchecked.Count} 张税额 {Money(uncheckedTax)} 元（未计入抵扣）。";
        return (title, new[] { "行次", "项目", "金额", "来源/说明" }, rows, "", taxpayerType, rate, payable, creditCarry, checkSummary);
    }
    (string from, string to, string type) TaxPeriodType(string book)
    {
        string from = TaxFromBox.Text.Trim() == "" ? _curMonth : TaxFromBox.Text.Trim();
        string to = TaxToBox.Text.Trim() == "" ? from : TaxToBox.Text.Trim();
        string type = _taxViewType != "" ? _taxViewType : BookTaxpayerType(book);
        return (from, to, type);
    }
    void RefreshTax(string cur)
    {
        if (TaxGrid == null) return;
        var (from, to, type) = TaxPeriodType(cur);
        if (!TaxTypeBox.IsKeyboardFocused) TaxTypeBox.Text = type;
        var r = BuildVatClient(cur, from, to, type);
        TaxTitle.Text = r.err == "" ? r.title : "增值税纳税申报表";
        TaxGrid.ItemsSource = ToDataTable(r.headers, r.rows).DefaultView;
        string savedType = BookTaxpayerType(cur);
        TaxHint.Text = r.err != "" ? r.err
            : $"当前账套「{CurBookName()}」纳税人类型：{savedType}" + (type != savedType ? $"（正在预览{type}表，点「保存纳税人类型」才写入账套）" : "")
              + $" · 申报期 {from} 至 {to} · 本期应纳税额 {Money(r.payable)} 元" + (r.creditCarry > 0 ? $" · 期末留抵 {Money(r.creditCarry)} 元" : "")
              + "。口径：发票台账+勾选台账+凭证2221，明细行可手工调整；与服务器 /api/tax/vat 同口径。";
        TaxCheckSummaryText.Text = r.err == "" ? r.checkSummary : "";
        CheckSummaryText.Text = r.err == "" ? "勾选汇总：" + r.checkSummary : "";
        if (!TaxRateBox.IsKeyboardFocused) TaxRateBox.Text = (r.rate == 0 ? 3 : r.rate).ToString("0.##");
        // 手工调整行下拉（按表型，保留已选）
        string keepKey = (TaxAdjustLineBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        var items = type == "一般纳税人"
            ? new[] { ("g1", "1 按适用税率计税销售额"), ("g2", "2 销项税额"), ("g3", "3 进项税额"), ("g4", "4 上期留抵税额"), ("g5", "5 进项税额转出"), ("g6", "6 免抵退应退税额"), ("g10", "10 本期已缴税额") }
            : new[] { ("s1", "1 销售额"), ("s4", "4 减免税额"), ("s6", "6 本期已缴税额") };
        TaxAdjustLineBox.Items.Clear();
        foreach (var (k, label) in items) TaxAdjustLineBox.Items.Add(new ComboBoxItem { Content = label, Tag = k });
        foreach (ComboBoxItem it in TaxAdjustLineBox.Items) if ((string)it.Tag == keepKey) TaxAdjustLineBox.SelectedItem = it;
        if (TaxAdjustLineBox.SelectedItem == null && TaxAdjustLineBox.Items.Count > 0) TaxAdjustLineBox.SelectedIndex = 0;
    }
    void OnTaxQuery(object sender, RoutedEventArgs e)
    {
        _taxViewType = ComboText(TaxTypeBox) == "一般纳税人" ? "一般纳税人" : "小规模纳税人";
        RefreshTax(CurBook());
        var (from, to, type) = TaxPeriodType(CurBook());
        var r = BuildVatClient(CurBook(), from, to, type);
        if (r.err != "") MessageBox.Show(r.err, "增值税申报表");
    }
    void OnSaveTaxpayer(object sender, RoutedEventArgs e)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        if (!Can("books", "add") && !Can("books", "edit")) { MessageBox.Show("无账套编辑权限，不能设置纳税人类型（请管理员操作）"); return; }
        string type = ComboText(TaxTypeBox) == "一般纳税人" ? "一般纳税人" : "小规模纳税人";
        var row = QueryLocal("SELECT * FROM cache_books WHERE id=$id AND deleted=0", ("$id", book));
        if (row.Count == 0) { MessageBox.Show("账套不存在"); return; }
        var b = row[0];
        ExecLocal("UPDATE cache_books SET taxpayer_type=$t WHERE id=$id", ("$t", type), ("$id", book));
        QueueChange("books", new()
        {
            ["id"] = book, ["company"] = (string?)b["company"] ?? "", ["tax_no"] = (string?)b["tax_no"] ?? "",
            ["start_ym"] = (string?)b["start_ym"] ?? "", ["standard"] = (string?)b["standard"] ?? "",
            ["taxpayer_type"] = type, ["enabled"] = Convert.ToInt64(b["enabled"] ?? 1L).ToString()
        });
        _taxViewType = type;
        TaxHint.Text = $"纳税人类型已保存为「{type}」，申报表已按此表型重算，正在同步到服务器。";
        RefreshGrids();
    }
    void SaveTaxAdjustment(string key, double amount, bool clear)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        if (!Can("tax", "add") && !Can("tax", "edit")) { MessageBox.Show("无税务编辑权限，不能手工调整申报表"); return; }
        var (from, to, _) = TaxPeriodType(book);
        if (!ValidYm(from) || !ValidYm(to) || string.CompareOrdinal(from, to) > 0) { MessageBox.Show("申报期格式应为 yyyy-MM 且起始不晚于结束"); return; }
        string periodKey = from + "_" + to;
        var exist = QueryLocal("SELECT id FROM cache_tax_adjustments WHERE book_id=$b AND period_key=$p AND line_key=$k AND deleted=0",
            ("$b", book), ("$p", periodKey), ("$k", key));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_tax_adjustments(id,book_id,period_key,line_key,amount,maker,version,deleted) VALUES($id,$b,$p,$k,$a,$m,1,$del) ON CONFLICT(id) DO UPDATE SET amount=$a,maker=$m,deleted=$del",
            ("$id", id), ("$b", book), ("$p", periodKey), ("$k", key), ("$a", clear ? 0 : amount), ("$m", _user), ("$del", clear ? 1 : 0));
        QueueChange("tax_adjustments", new()
        {
            ["id"] = id, ["book_id"] = book, ["period_key"] = periodKey, ["line_key"] = key,
            ["amount"] = InvNum(clear ? 0 : amount), ["maker"] = _user
        }, deleted: clear);
        RefreshTax(book);
    }
    void OnTaxAdjustSave(object sender, RoutedEventArgs e)
    {
        string key = (TaxAdjustLineBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        if (key == "") { MessageBox.Show("请先选择手工调整行"); return; }
        if (!double.TryParse(TaxAdjustBox.Text.Trim(), out var amount)) { MessageBox.Show("调整金额不正确（填增减额，可负数）"); return; }
        SaveTaxAdjustment(key, amount, clear: false);
        TaxHint.Text += $" 已保存调整行 {key} {Money(amount)} 元。";
    }
    void OnTaxAdjustClear(object sender, RoutedEventArgs e)
    {
        string key = (TaxAdjustLineBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        if (key == "") { MessageBox.Show("请先选择手工调整行"); return; }
        SaveTaxAdjustment(key, 0, clear: true);
        TaxHint.Text += $" 已清除调整行 {key}，恢复自动金额。";
    }
    void OnTaxRateSave(object sender, RoutedEventArgs e)
    {
        if (!double.TryParse(TaxRateBox.Text.Trim().TrimEnd('%'), out var rate) || rate < 0 || rate > 100)
        { MessageBox.Show("征收率应在 0%~100% 之间（如 3 或 1）"); return; }
        SaveTaxAdjustment("s_rate", rate, clear: false);
        TaxHint.Text += $" 征收率已保存为 {rate:0.##}%。";
    }
    (string title, string[] headers, List<string[]> rows, string period) TaxExportReady()
    {
        string book = CurBook();
        var (from, to, type) = TaxPeriodType(book);
        var r = BuildVatClient(book, from, to, type);
        if (r.err != "") { MessageBox.Show(r.err, "增值税申报表"); return ("", Array.Empty<string>(), new(), ""); }
        return (r.title, r.headers, r.rows, from == to ? from : from + " 至 " + to);
    }
    void OnTaxExportCsv(object sender, RoutedEventArgs e)
    { var r = TaxExportReady(); if (r.title != "") ExportCsv(r.title, r.headers, r.rows); }
    void OnTaxExportExcel(object sender, RoutedEventArgs e)
    { var r = TaxExportReady(); if (r.title != "") ExportExcel(r.title, r.headers, r.rows); }
    void OnTaxPrint(object sender, RoutedEventArgs e)
    { var r = TaxExportReady(); if (r.title != "") PrintTablePaged(r.title, r.headers, r.rows, CurBookName(), r.period); }

    // ----- 进项发票认证勾选（本地台账 + CSV 对账）-----
    static string NormCheckStatus(string s) => s.Trim() switch
    {
        "已勾选" or "已认证" or "勾选" or "认证" or "已确认" => "已勾选",
        "已抵扣" or "抵扣" or "已申报抵扣" => "已抵扣",
        "未勾选" or "未认证" or "未抵扣" or "" => "未勾选",
        _ => ""
    };
    object? UpdateInvoiceCheckLocal(string id, string status, string period)
    {
        var row = QueryLocal("SELECT * FROM cache_invoices WHERE id=$id AND deleted=0", ("$id", id));
        if (row.Count == 0) return null;
        var d = row[0];
        string by = status == "未勾选" ? "" : _user;
        string per = status == "未勾选" ? "" : period;
        ExecLocal("UPDATE cache_invoices SET check_status=$s, check_period=$p, checked_by=$by WHERE id=$id",
            ("$s", status), ("$p", per), ("$by", by), ("$id", id));
        return Chg("invoices", new()
        {
            ["id"] = id, ["book_id"] = (string?)d["book_id"] ?? "", ["kind"] = (string?)d["kind"] ?? "in",
            ["inv_no"] = (string?)d["inv_no"] ?? "", ["inv_date"] = (string?)d["inv_date"] ?? "",
            ["partner_name"] = (string?)d["partner_name"] ?? "",
            ["amount"] = InvNum(Convert.ToDouble(d["amount"] ?? 0)), ["tax"] = InvNum(Convert.ToDouble(d["tax"] ?? 0)),
            ["voucher_id"] = (string?)d["voucher_id"] ?? "",
            ["check_status"] = status, ["check_period"] = per, ["checked_by"] = by
        });
    }
    void ApplyCheckSelected(string status)
    {
        if (!Can("invoices", "add") && !Can("invoices", "edit") && !Can("tax", "edit"))
        { MessageBox.Show("无发票/税务编辑权限，不能勾选"); return; }
        var ids = SelectedIds(InvGrid, _invRowObjs, _invIds);
        if (ids.Count == 0) { MessageBox.Show("请先在发票台账多选进项发票（Ctrl 点选/Shift 连选）"); return; }
        string period = CheckPeriodBox.Text.Trim();
        if (status != "未勾选" && !ValidYm(period)) { MessageBox.Show("请填勾选所属期（yyyy-MM，如 2026-12）"); return; }
        var changes = new List<object>(); int updated = 0; var skipped = new List<string>();
        foreach (var id in ids)
        {
            var row = QueryLocal("SELECT kind, inv_no FROM cache_invoices WHERE id=$id AND deleted=0", ("$id", id));
            if (row.Count == 0) { skipped.Add(id + "（不存在）"); continue; }
            if ((string?)row[0]["kind"] != "in") { skipped.Add($"{row[0]["inv_no"]}（销项发票不勾选）"); continue; }
            var chg = UpdateInvoiceCheckLocal(id, status, period);
            if (chg != null) { changes.Add(chg); updated++; }
        }
        QueueMany(changes);
        CheckHint.Text = $"勾选完成：{status}" + (status == "未勾选" ? "" : $"（所属期 {period}）") + $" 更新 {updated} 张"
            + (skipped.Count > 0 ? $"，跳过 {skipped.Count} 张：{string.Join("、", skipped)}" : "") + "。正在同步到服务器，申报表进项已重算。";
        RefreshGrids();
    }
    void OnCheckSelected(object sender, RoutedEventArgs e) => ApplyCheckSelected("已勾选");
    void OnDeductSelected(object sender, RoutedEventArgs e) => ApplyCheckSelected("已抵扣");
    void OnUncheckSelected(object sender, RoutedEventArgs e) => ApplyCheckSelected("未勾选");
    void OnDownloadCheckTemplate(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog { FileName = "勾选结果对账模板.csv", Filter = "CSV 文件 (*.csv)|*.csv" };
        if (dlg.ShowDialog() != true) return;
        var sb = new StringBuilder();
        sb.AppendLine("发票号码,勾选状态,勾选所属期,税额");
        sb.AppendLine("12345678,已勾选,2026-12,1300.00");
        sb.AppendLine("87654321,已抵扣,2026-12,260.00");
        System.IO.File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        MessageBox.Show("模板已保存：" + dlg.FileName + "\n勾选状态填 已勾选/已抵扣/未勾选（已认证按已勾选处理），所属期 yyyy-MM，税额可空（填了会与台账核对，不符不更新）。", "勾选对账模板");
    }
    void OnImportCheckCsv(object sender, RoutedEventArgs e)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        if (!Can("invoices", "add") && !Can("invoices", "edit") && !Can("tax", "edit"))
        { MessageBox.Show("无发票/税务编辑权限，不能导入勾选结果"); return; }
        var dlg = new OpenFileDialog { Filter = "勾选结果文件 (*.csv;*.tsv;*.xlsx)|*.csv;*.tsv;*.xlsx|所有文件 (*.*)|*.*" };
        if (dlg.ShowDialog() != true) return;
        List<string[]> table;
        try { table = DataImport.ReadTable(dlg.FileName); }
        catch (Exception ex) { MessageBox.Show("文件解析失败：" + ex.Message); return; }
        if (table.Count < 2) { MessageBox.Show("文件无数据行（需表头+至少一行：发票号码,勾选状态,勾选所属期,税额）"); return; }
        var header = table[0];
        int FindCol(params string[] keys)
        {
            for (int i = 0; i < header.Length; i++)
                if (keys.Any(k => header[i].Contains(k))) return i;
            return -1;
        }
        int cNo = FindCol("发票号码", "发票号", "号码"), cStatus = FindCol("勾选状态", "认证状态", "勾选结果", "状态"),
            cPeriod = FindCol("勾选所属期", "所属期", "认证所属期", "勾选月份"), cTax = FindCol("税额");
        if (cNo < 0 || cStatus < 0)
        { MessageBox.Show("表头未识别：需含「发票号码」和「勾选状态」列，可先下载对账模板按模板整理。"); return; }
        string defPeriod = CheckPeriodBox.Text.Trim();
        var changes = new List<object>(); int updated = 0;
        var unmatched = new List<string>(); var mismatched = new List<string>(); var errors = new List<string>();
        string Cell(string[] r, int c) => c >= 0 && c < r.Length ? r[c].Trim() : "";
        foreach (var r in table.Skip(1))
        {
            string no = Cell(r, cNo), status = NormCheckStatus(Cell(r, cStatus));
            string period = Cell(r, cPeriod);
            if (period.Length == 6 && period.All(char.IsDigit)) period = period[..4] + "-" + period[4..];
            if (period.Length >= 10) period = period[..7];
            if (!ValidYm(period)) period = defPeriod;
            string taxText = Cell(r, cTax);
            bool hasTax = taxText != "";
            double taxIn = hasTax ? DataImport.ParseAmount(taxText) : 0;
            if (no == "") { errors.Add("有行发票号码为空，已跳过"); continue; }
            if (status == "") { errors.Add($"{no}：勾选状态「{Cell(r, cStatus)}」无法识别"); continue; }
            if (status != "未勾选" && !ValidYm(period)) { errors.Add($"{no}：缺勾选所属期（yyyy-MM）"); continue; }
            var row = QueryLocal("SELECT id, tax FROM cache_invoices WHERE book_id=$b AND inv_no=$no AND kind='in' AND deleted=0",
                ("$b", book), ("$no", no));
            if (row.Count == 0) { unmatched.Add(no); continue; }
            double taxBook = Convert.ToDouble(row[0]["tax"] ?? 0);
            if (hasTax && Math.Abs(taxIn - taxBook) >= 0.01)
            { mismatched.Add($"{no}：文件税额 {taxIn:0.00} ≠ 台账税额 {taxBook:0.00}，未更新"); continue; }
            var chg = UpdateInvoiceCheckLocal((string)row[0]["id"]!, status, period);
            if (chg != null) { changes.Add(chg); updated++; }
        }
        QueueMany(changes);
        var sb = new StringBuilder();
        sb.AppendLine($"勾选结果对账导入完成：更新 {updated} 张。");
        if (unmatched.Count > 0) sb.AppendLine($"台账无此进项发票号码 {unmatched.Count} 张：{string.Join("、", unmatched)}（请先登记/导入电子发票）");
        if (mismatched.Count > 0) sb.AppendLine("税额不符未更新：\n" + string.Join("\n", mismatched));
        if (errors.Count > 0) sb.AppendLine("错误行：\n" + string.Join("\n", errors));
        sb.AppendLine("注：本地台账对账，未直连税务局；申报表进项已按勾选所属期重算。");
        CheckHint.Text = sb.ToString();
        MessageBox.Show(sb.ToString(), "导入勾选结果对账");
        RefreshGrids();
    }

    // ----- 往来账龄 / 催款单 / 核销细化 -----
    static readonly string[] AgingBuckets = { "未到期", "逾期1-30天", "逾期31-60天", "逾期61-90天", "逾期91-180天", "逾期180天以上" };
    static int AgingBucketIdx(int overdueDays) => overdueDays <= 0 ? 0 : overdueDays <= 30 ? 1 : overdueDays <= 60 ? 2 : overdueDays <= 90 ? 3 : overdueDays <= 180 ? 4 : 5;
    (string title, string[] headers, List<string[]> rows, string[] detailHeaders, List<string[]> detailRows, string err)
        BuildAgingClient(string book, string kindIn, string asofIn)
    {
        string[] noH = Array.Empty<string>(); var noR = new List<string[]>();
        if (book == "") return ("", noH, noR, noH, noR, "请先新建/选择账套");
        var bookRow = QueryLocal("SELECT company FROM cache_books WHERE id=$b AND deleted=0", ("$b", book));
        if (bookRow.Count == 0) return ("", noH, noR, noH, noR, "账套不存在");
        string company = (string?)bookRow[0]["company"] ?? "";
        DateTime asof = DateTime.TryParse(asofIn, out var ad) ? ad.Date : DateTime.Now.Date;
        string kind = kindIn == "应付" || kindIn == "payable" ? "payable" : kindIn == "应收" || kindIn == "receivable" ? "receivable" : "";
        var docs = QueryLocal("SELECT partner_name, kind, doc_date, due_date, amount, settled, summary FROM cache_arap WHERE book_id=$b AND deleted=0 AND amount>settled AND ($k='' OR kind=$k) ORDER BY partner_name, due_date, doc_date",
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
                Money(N(d, "amount")), Money(N(d, "settled")), Money(bal), ageDays.ToString(),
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
            rows.Add(new[] { parts[0], parts[1] }.Concat(kv.Value.Select(v => Money(v))).ToArray());
            if (!totals.TryGetValue(parts[1], out var t)) totals[parts[1]] = t = new double[7];
            for (int i = 0; i < 7; i++) t[i] += kv.Value[i];
        }
        foreach (var kv in totals.OrderBy(x => x.Key))
            rows.Add(new[] { "合计", kv.Key }.Concat(kv.Value.Select(v => Money(v))).ToArray());
        string kindText2 = kind == "payable" ? "应付" : kind == "receivable" ? "应收" : "应收应付";
        return ($"往来账龄分析（{kindText2}）（{company} · 截止 {asof:yyyy-MM-dd}）",
            new[] { "往来单位", "类型" }.Concat(AgingBuckets).Concat(new[] { "未结清合计" }).ToArray(), rows,
            new[] { "往来单位", "类型", "单据日", "到期日", "金额", "已核销", "未结清", "账龄天数", "逾期天数", "账龄分段", "摘要" }, detail, "");
    }
    void RefreshAging(string cur)
    {
        if (AgingGrid == null) return;
        var r = BuildAgingClient(cur, ComboText(AgingKindBox), AgingAsOfBox.Text.Trim());
        AgingTitle.Text = r.err == "" ? r.title : "账龄汇总（按往来单位）";
        AgingGrid.ItemsSource = ToDataTable(r.headers, r.rows).DefaultView;
        AgingDetailGrid.ItemsSource = ToDataTable(r.detailHeaders, r.detailRows).DefaultView;
    }
    void OnAgingQuery(object sender, RoutedEventArgs e)
    {
        RefreshAging(CurBook());
        var r = BuildAgingClient(CurBook(), ComboText(AgingKindBox), AgingAsOfBox.Text.Trim());
        if (r.err != "") MessageBox.Show(r.err, "往来账龄分析");
    }
    (string title, string[] headers, List<string[]> rows) AgingReady(bool detail)
    {
        var r = BuildAgingClient(CurBook(), ComboText(AgingKindBox), AgingAsOfBox.Text.Trim());
        if (r.err != "") { MessageBox.Show(r.err, "往来账龄分析"); return ("", Array.Empty<string>(), new()); }
        return detail ? (r.title + " 明细", r.detailHeaders, r.detailRows) : (r.title, r.headers, r.rows);
    }
    void OnAgingExportCsv(object sender, RoutedEventArgs e)
    { var r = AgingReady(false); if (r.title != "") ExportCsv(r.title, r.headers, r.rows); }
    void OnAgingExportExcel(object sender, RoutedEventArgs e)
    { var r = AgingReady(false); if (r.title != "") ExportExcel(r.title, r.headers, r.rows); }
    void OnAgingPrint(object sender, RoutedEventArgs e)
    { var r = AgingReady(false); if (r.title != "") PrintTablePaged(r.title, r.headers, r.rows, CurBookName(), AgingAsOfBox.Text.Trim()); }
    void OnAgingDetailPrint(object sender, RoutedEventArgs e)
    { var r = AgingReady(true); if (r.title != "") PrintTablePaged(r.title, r.headers, r.rows, CurBookName(), AgingAsOfBox.Text.Trim()); }

    void RefreshDunningPartners(string cur)
    {
        if (DunningPartnerBox == null) return;
        string keep = DunningPartnerBox.Text.Trim();
        var partners = QueryLocal("SELECT DISTINCT partner_name FROM cache_arap WHERE book_id=$b AND deleted=0 AND kind='receivable' AND amount>settled ORDER BY partner_name", ("$b", cur))
            .Select(d => (string?)d["partner_name"] ?? "").Where(x => x != "").ToList();
        DunningPartnerBox.Items.Clear();
        foreach (var p in partners) DunningPartnerBox.Items.Add(p);
        DunningPartnerBox.Text = keep;
    }
    (string partner, string[] headers, List<string[]> rows, double total, int maxOverdue, string err) BuildDunning(string book, string partner)
    {
        string[] headers = { "客户", "单据日", "到期日", "金额", "已核销", "未结清", "账龄天数", "逾期天数", "账龄分段", "摘要" };
        if (book == "") return (partner, headers, new(), 0, 0, "请先新建/选择账套");
        if (partner == "") return (partner, headers, new(), 0, 0, "请先选择客户（或在应收应付列表选中该客户单据）");
        var docs = QueryLocal("SELECT partner_name, doc_date, due_date, amount, settled, summary FROM cache_arap WHERE book_id=$b AND deleted=0 AND kind='receivable' AND partner_name=$p AND amount>settled ORDER BY due_date, doc_date",
            ("$b", book), ("$p", partner));
        var rows = new List<string[]>(); double total = 0; int maxOverdue = 0;
        var asof = DateTime.Now.Date;
        foreach (var d in docs)
        {
            double amt = Convert.ToDouble(d["amount"] ?? 0), st = Convert.ToDouble(d["settled"] ?? 0), bal = Math.Round(amt - st, 2);
            if (bal <= 0.004) continue;
            DateTime docDate = DateTime.TryParse((string?)d["doc_date"], out var dd) ? dd.Date : asof;
            bool hasDue = DateTime.TryParse((string?)d["due_date"], out var due);
            int age = Math.Max(0, (asof - docDate).Days);
            int overdue = (asof - (hasDue ? due.Date : docDate)).Days;
            maxOverdue = Math.Max(maxOverdue, overdue);
            total += bal;
            rows.Add(new[] { partner, $"{d["doc_date"]}", hasDue ? $"{d["due_date"]}" : "（无到期日，按单据日）",
                Money(amt), Money(st), Money(bal), age.ToString(), overdue > 0 ? overdue.ToString() : "0",
                AgingBuckets[AgingBucketIdx(overdue)], $"{d["summary"]}" });
        }
        if (rows.Count == 0) return (partner, headers, rows, 0, 0, $"客户「{partner}」无未结清应收单据");
        rows.Add(new[] { partner, "", "未结清合计", "", "", Money(total), "", maxOverdue > 0 ? maxOverdue.ToString() : "0", "", $"共 {rows.Count} 张单据" });
        return (partner, headers, rows, Math.Round(total, 2), maxOverdue, "");
    }
    string DunningPartnerPick()
    {
        string partner = DunningPartnerBox.Text.Trim();
        if (partner == "")
        {
            var ids = SelectedIds(ArapGrid, _arapRowObjs, _arapIds);
            if (ids.Count > 0)
            {
                var row = QueryLocal("SELECT partner_name FROM cache_arap WHERE id=$id", ("$id", ids[0]));
                if (row.Count > 0) { partner = (string?)row[0]["partner_name"] ?? ""; DunningPartnerBox.Text = partner; }
            }
        }
        return partner;
    }
    void OnDunningPreview(object sender, RoutedEventArgs e)
    {
        var r = BuildDunning(CurBook(), DunningPartnerPick());
        if (r.err != "") { MessageBox.Show(r.err, "催款单"); return; }
        DunningGrid.ItemsSource = ToDataTable(r.headers, r.rows).DefaultView;
        DunningHint.Text = $"催款单：客户「{r.partner}」未结清合计 {Money(r.total)} 元，最长逾期 {Math.Max(0, r.maxOverdue)} 天，生成日期 {DateTime.Now:yyyy-MM-dd}。点「打印催款单」打印或导出 CSV 发客户对账。";
    }
    void OnDunningPrint(object sender, RoutedEventArgs e)
    {
        var r = BuildDunning(CurBook(), DunningPartnerPick());
        if (r.err != "") { MessageBox.Show(r.err, "催款单"); return; }
        DunningGrid.ItemsSource = ToDataTable(r.headers, r.rows).DefaultView;
        PrintTablePaged($"催款单（客户：{r.partner} · 未结清合计 {Money(r.total)} 元 · {CurBookName()}）",
            r.headers, r.rows, CurBookName(), DateTime.Now.ToString("yyyy-MM-dd"));
    }
    void OnDunningExportCsv(object sender, RoutedEventArgs e)
    {
        var r = BuildDunning(CurBook(), DunningPartnerPick());
        if (r.err != "") { MessageBox.Show(r.err, "催款单"); return; }
        ExportCsv($"催款单-{r.partner}-{DateTime.Now:yyyyMMdd}", r.headers, r.rows);
    }

    // 核销分配（本地先行+同步；与服务器 /api/arap/settle 同口径：同类型、到期日先后、末张可部分、同批次）
    (string batchId, List<string> allocText, string err) SettleDocsLocal(List<Dictionary<string, object?>> docs, double amount, string sdate, string method)
    {
        string book = CurBook();
        if (docs.Count == 0) return ("", new(), "请先选择要核销的单据");
        if (amount <= 0) return ("", new(), "核销金额须大于0");
        if (docs.Select(d => (string?)d["kind"]).Distinct().Count() > 1) return ("", new(), "应收与应付不能混在一起核销，请分开核销");
        docs = docs.OrderBy(d => (string?)d["due_date"] ?? "").ThenBy(d => (string?)d["doc_date"] ?? "").ToList();
        double remainTotal = Math.Round(docs.Sum(d => Convert.ToDouble(d["amount"] ?? 0) - Convert.ToDouble(d["settled"] ?? 0)), 2);
        if (remainTotal <= 0.004) return ("", new(), "选中单据已全部核销");
        if (amount > remainTotal + 0.004) return ("", new(), $"核销金额超过选中单据未核销余额合计（剩余 {remainTotal:0.00}）");
        string batchId = Guid.NewGuid().ToString("N");
        double left = Math.Round(amount, 2);
        var changes = new List<object>(); var allocText = new List<string>();
        foreach (var d in docs)
        {
            if (left <= 0.004) break;
            double remain = Math.Round(Convert.ToDouble(d["amount"] ?? 0) - Convert.ToDouble(d["settled"] ?? 0), 2);
            if (remain <= 0.004) continue;
            double alloc = Math.Min(remain, left); left = Math.Round(left - alloc, 2);
            string sid = Guid.NewGuid().ToString("N"), docId = (string)d["id"]!;
            double newSettled = Math.Round(Convert.ToDouble(d["settled"] ?? 0) + alloc, 2);
            ExecLocal("INSERT INTO cache_settle(id,book_id,doc_id,sdate,amount,method,batch_id,created_by,reversed,reversed_by,reversed_at,version,deleted) VALUES($id,$b,$doc,$d,$a,$m,$batch,$by,0,'','',1,0)",
                ("$id", sid), ("$b", book), ("$doc", docId), ("$d", sdate), ("$a", alloc), ("$m", method), ("$batch", batchId), ("$by", _user));
            ExecLocal("UPDATE cache_arap SET settled=$s WHERE id=$id", ("$s", newSettled), ("$id", docId));
            changes.Add(Chg("settlements", new()
            {
                ["id"] = sid, ["book_id"] = book, ["doc_id"] = docId, ["sdate"] = sdate,
                ["amount"] = InvNum(alloc), ["method"] = method, ["batch_id"] = batchId,
                ["created_by"] = _user, ["reversed"] = "0", ["reversed_by"] = "", ["reversed_at"] = ""
            }));
            changes.Add(Chg("ar_ap_docs", new()
            {
                ["id"] = docId, ["book_id"] = book, ["partner_id"] = (string?)d["partner_id"] ?? "",
                ["partner_name"] = (string?)d["partner_name"] ?? "", ["kind"] = (string?)d["kind"] ?? "receivable",
                ["doc_date"] = (string?)d["doc_date"] ?? "", ["due_date"] = (string?)d["due_date"] ?? "",
                ["amount"] = InvNum(Convert.ToDouble(d["amount"] ?? 0)), ["settled"] = InvNum(newSettled),
                ["summary"] = (string?)d["summary"] ?? ""
            }));
            allocText.Add($"{d["partner_name"]}（到期 {d["due_date"]}）核销 {Money(alloc)} 元，剩余 {Money(remain - alloc)} 元");
        }
        QueueMany(changes);
        return (batchId, allocText, "");
    }
    (double amount, string sdate, string method, string err) SettleInputs()
    {
        if (!double.TryParse(SettleAmountBox.Text.Trim(), out var amount) || amount <= 0)
            return (0, "", "", "核销金额不正确（须大于0）");
        string sdate = SettleDateBox.Text.Trim();
        if (sdate == "") sdate = DateTime.Now.ToString("yyyy-MM-dd");
        else if (!DateTime.TryParse(sdate, out var sd)) return (0, "", "", "核销日期格式应为 yyyy-MM-dd");
        else sdate = sd.ToString("yyyy-MM-dd");
        string method = ComboText(SettleMethodBox); if (method == "") method = "银行";
        return (Math.Round(amount, 2), sdate, method, "");
    }
    void OnSettleSelected(object sender, RoutedEventArgs e)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        if (!Can("ar_ap", "add") && !Can("ar_ap", "edit")) { MessageBox.Show("无往来编辑权限，不能核销"); return; }
        var ids = SelectedIds(ArapGrid, _arapRowObjs, _arapIds);
        if (ids.Count == 0) { MessageBox.Show("请先在应收应付列表多选单据（Ctrl 点选/Shift 连选）"); return; }
        var (amount, sdate, method, err) = SettleInputs();
        if (err != "") { MessageBox.Show(err); return; }
        var docs = new List<Dictionary<string, object?>>();
        foreach (var id in ids)
        {
            var row = QueryLocal("SELECT * FROM cache_arap WHERE id=$id AND book_id=$b AND deleted=0", ("$id", id), ("$b", book));
            if (row.Count == 0) { MessageBox.Show("有单据不存在或不属于当前账套，请刷新后重试"); return; }
            docs.Add(row[0]);
        }
        var (batchId, allocText, serr) = SettleDocsLocal(docs, amount, sdate, method);
        if (serr != "") { MessageBox.Show(serr, "往来核销"); return; }
        ArapSettleHint.Text = $"核销完成（{method} {sdate}，批次 {batchId[..8]}）：\n" + string.Join("\n", allocText) + "\n正在同步到服务器。";
        RefreshGrids();
    }
    void RefreshSettleRecords(string cur)
    {
        if (SettleRecGrid == null) return;
        string partner = SettleRecPartnerBox.Text.Trim(), from = SettleRecFromBox.Text.Trim(), to = SettleRecToBox.Text.Trim();
        var rows = QueryLocal(@"SELECT s.id, COALESCE(s.batch_id,'') AS batch_id, s.sdate, s.amount, s.method,
            COALESCE(s.created_by,'') AS created_by, COALESCE(s.reversed,0) AS reversed,
            COALESCE(s.reversed_by,'') AS reversed_by, COALESCE(s.reversed_at,'') AS reversed_at,
            d.partner_name, d.kind, d.doc_date, d.due_date
            FROM cache_settle s LEFT JOIN cache_arap d ON d.id=s.doc_id
            WHERE s.book_id=$b AND s.deleted=0 AND ($f='' OR s.sdate>=$f) AND ($t='' OR s.sdate<=$t)
            AND ($p='' OR d.partner_name LIKE $pl) ORDER BY s.sdate DESC, s.rowid DESC",
            ("$b", cur), ("$f", from), ("$t", to), ("$p", partner), ("$pl", "%" + partner + "%"));
        _settleRecIds = rows.Select(d => (string)d["id"]!).ToList();
        _settleRecBatches = rows.Select(d => (string?)d["batch_id"] ?? "").ToList();
        SettleRecGrid.ItemsSource = rows.Select(d => new
        {
            核销日期 = d["sdate"], 往来单位 = d["partner_name"], 类型 = (string?)d["kind"] == "payable" ? "应付" : "应收",
            核销金额 = Money(d["amount"]), 方式 = d["method"],
            批次 = ((string?)d["batch_id"] ?? "").Length >= 8 ? ((string)d["batch_id"]!)[..8] : d["batch_id"],
            核销人 = d["created_by"],
            状态 = Convert.ToInt64(d["reversed"] ?? 0L) == 1 ? "已反核销" : "有效",
            反核销人 = d["reversed_by"], 单据日 = d["doc_date"], 到期日 = d["due_date"]
        }).ToList();
    }
    void OnSettleRecQuery(object sender, RoutedEventArgs e) => RefreshSettleRecords(CurBook());
    List<string[]> SettleRecRows()
    {
        string partner = SettleRecPartnerBox.Text.Trim(), from = SettleRecFromBox.Text.Trim(), to = SettleRecToBox.Text.Trim();
        return QueryLocal(@"SELECT s.sdate, d.partner_name, d.kind, s.amount, s.method, COALESCE(s.batch_id,'') AS batch_id,
            COALESCE(s.created_by,'') AS created_by, COALESCE(s.reversed,0) AS reversed, COALESCE(s.reversed_by,'') AS reversed_by
            FROM cache_settle s LEFT JOIN cache_arap d ON d.id=s.doc_id
            WHERE s.book_id=$b AND s.deleted=0 AND ($f='' OR s.sdate>=$f) AND ($t='' OR s.sdate<=$t)
            AND ($p='' OR d.partner_name LIKE $pl) ORDER BY s.sdate DESC, s.rowid DESC",
            ("$b", CurBook()), ("$f", from), ("$t", to), ("$p", partner), ("$pl", "%" + partner + "%"))
            .Select(d => new[] { $"{d["sdate"]}", $"{d["partner_name"]}", (string?)d["kind"] == "payable" ? "应付" : "应收",
                Money(d["amount"]), $"{d["method"]}", ((string?)d["batch_id"] ?? "").Length >= 8 ? ((string)d["batch_id"]!)[..8] : $"{d["batch_id"]}",
                $"{d["created_by"]}", Convert.ToInt64(d["reversed"] ?? 0L) == 1 ? "已反核销" : "有效", $"{d["reversed_by"]}" }).ToList();
    }
    static readonly string[] SettleRecHeaders = { "核销日期", "往来单位", "类型", "核销金额", "方式", "批次", "核销人", "状态", "反核销人" };
    void OnSettleRecExportCsv(object sender, RoutedEventArgs e) => ExportCsv("核销记录", SettleRecHeaders, SettleRecRows());
    void OnSettleRecPrint(object sender, RoutedEventArgs e)
        => PrintTablePaged($"往来核销记录（{CurBookName()}）", SettleRecHeaders, SettleRecRows(), CurBookName(), DateTime.Now.ToString("yyyy-MM-dd"));
    void ReverseSettlementsLocal(List<Dictionary<string, object?>> rows, string label)
    {
        if (!Can("ar_ap", "delete")) { MessageBox.Show("无往来删除权限，不能反核销（请管理员操作或授权）"); return; }
        var valid = rows.Where(r => Convert.ToInt64(r["reversed"] ?? 0L) == 0).ToList();
        if (valid.Count == 0) { MessageBox.Show("核销记录不存在或已反核销"); return; }
        double total = valid.Sum(r => Convert.ToDouble(r["amount"] ?? 0));
        if (MessageBox.Show($"确定反核销{label}共 {valid.Count} 条、合计 {Money(total)} 元？已核销金额将扣回对应单据，记录保留标记「已反核销」。",
            "反核销", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var changes = new List<object>();
        string now = DateTime.UtcNow.ToString("o");
        foreach (var srow in valid)
        {
            double amt = Convert.ToDouble(srow["amount"] ?? 0);
            string sid = (string)srow["id"]!, docId = (string?)srow["doc_id"] ?? "";
            ExecLocal("UPDATE cache_settle SET reversed=1, reversed_by=$by, reversed_at=$t WHERE id=$id",
                ("$by", _user), ("$t", now), ("$id", sid));
            changes.Add(Chg("settlements", new()
            {
                ["id"] = sid, ["book_id"] = (string?)srow["book_id"] ?? CurBook(), ["doc_id"] = docId,
                ["sdate"] = (string?)srow["sdate"] ?? "", ["amount"] = InvNum(amt),
                ["method"] = (string?)srow["method"] ?? "银行", ["batch_id"] = (string?)srow["batch_id"] ?? "",
                ["created_by"] = (string?)srow["created_by"] ?? "", ["reversed"] = "1",
                ["reversed_by"] = _user, ["reversed_at"] = now
            }));
            var doc = QueryLocal("SELECT * FROM cache_arap WHERE id=$id", ("$id", docId));
            if (doc.Count > 0)
            {
                var d = doc[0];
                double newSettled = Math.Max(0, Math.Round(Convert.ToDouble(d["settled"] ?? 0) - amt, 2));
                ExecLocal("UPDATE cache_arap SET settled=$s WHERE id=$id", ("$s", newSettled), ("$id", docId));
                changes.Add(Chg("ar_ap_docs", new()
                {
                    ["id"] = docId, ["book_id"] = (string?)d["book_id"] ?? CurBook(), ["partner_id"] = (string?)d["partner_id"] ?? "",
                    ["partner_name"] = (string?)d["partner_name"] ?? "", ["kind"] = (string?)d["kind"] ?? "receivable",
                    ["doc_date"] = (string?)d["doc_date"] ?? "", ["due_date"] = (string?)d["due_date"] ?? "",
                    ["amount"] = InvNum(Convert.ToDouble(d["amount"] ?? 0)), ["settled"] = InvNum(newSettled),
                    ["summary"] = (string?)d["summary"] ?? ""
                }));
            }
        }
        QueueMany(changes);
        ArapSettleHint.Text = $"反核销完成：{valid.Count} 条，合计 {Money(total)} 元，已扣回单据，正在同步到服务器。";
        RefreshGrids();
    }
    void OnReverseSettle(object sender, RoutedEventArgs e)
    {
        int sel = SettleRecGrid.SelectedIndex;
        if (sel < 0 || sel >= _settleRecIds.Count) { MessageBox.Show("请先在核销记录列表选中一条记录"); return; }
        var rows = QueryLocal("SELECT * FROM cache_settle WHERE id=$id AND deleted=0", ("$id", _settleRecIds[sel]));
        ReverseSettlementsLocal(rows, "选中记录");
    }
    void OnReverseSettleBatch(object sender, RoutedEventArgs e)
    {
        int sel = SettleRecGrid.SelectedIndex;
        if (sel < 0 || sel >= _settleRecBatches.Count) { MessageBox.Show("请先在核销记录列表选中一条记录（按其批次整批反核销）"); return; }
        string batch = _settleRecBatches[sel];
        if (batch == "") { MessageBox.Show("该记录无批次号（旧版核销），请用「反核销选中」单条撤销"); return; }
        var rows = QueryLocal("SELECT * FROM cache_settle WHERE batch_id=$b AND deleted=0", ("$b", batch));
        ReverseSettlementsLocal(rows, $"批次 {batch[..Math.Min(8, batch.Length)]}");
    }

    // ===== 补功能第6批A：预算管理 + 合同管理 =====
    // 预算：按账套+年度+科目（可按部门辅助）编制年度(month=0)/月度预算，实际发生取凭证分录执行对比，超支标红；
    // 合同：台账+30天到期提醒（首页同步）+分期收付款计划/已收付登记/逾期提醒。数据经服务器同步（budgets/contracts/contract_plans）。
    static bool ValidDate10(string s) => s.Length == 10 && DateTime.TryParse(s, out _);
    string BudgetYear() => BudgetYearBox.Text.Trim() is { Length: 4 } y && int.TryParse(y, out _) ? y : _curMonth[..4];
    void RefreshBudgetContract(string cur)
    {
        if (BudgetGrid == null || ContractGrid == null) return;
        RefreshBudget(cur);
        RefreshContract(cur);
    }
    void RefreshBudget(string cur)
    {
        if (BudgetYearBox.Text.Trim() == "") BudgetYearBox.Text = _curMonth[..4];
        if (_budgetUiBook != cur || BudgetSubjectBox.Items.Count == 0)
        {
            _budgetUiBook = cur;
            string keepSubj = BudgetSubjectBox.Text, keepDept = BudgetDeptBox.Text;
            BudgetSubjectBox.Items.Clear();
            if (cur != "")
                foreach (var d in QueryLocal("SELECT code, name FROM cache_subjects WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", cur)))
                    BudgetSubjectBox.Items.Add($"{d["code"]} {d["name"]}");
            BudgetDeptBox.Items.Clear();
            BudgetDeptBox.Items.Add("");
            if (cur != "")
                foreach (var d in QueryLocal("SELECT name FROM cache_aux_items WHERE deleted=0 AND book_id=$b AND category='部门' ORDER BY code, name", ("$b", cur)))
                    BudgetDeptBox.Items.Add((string?)d["name"] ?? "");
            BudgetSubjectBox.Text = keepSubj; BudgetDeptBox.Text = keepDept;
        }
        var (headers, rows, ids, warn) = BuildBudgetRows(cur);
        _budgetIds = ids;
        _bcRefreshing = true;
        BudgetGrid.ItemsSource = rows.Select(r => new
        {
            年度 = r[0], 期间 = r[1], 科目 = r[2], 部门 = r[3], 预算金额 = r[4], 实际发生 = r[5],
            完成率 = r[6], 差额 = r[7], 预警 = r[8], 说明 = r[9]
        }).ToList();
        _bcRefreshing = false;
        BudgetTitle.Text = $"预算执行对比（{CurBookName()} · {BudgetYear()}年 · 共 {rows.Count} 条{(warn > 0 ? $" · ⚠ 超支 {warn} 条" : "")}）";
    }
    (string[] headers, List<string[]> rows, List<string> ids, int warn) BuildBudgetRows(string cur)
    {
        string[] headers = { "年度", "期间", "科目", "部门", "预算金额", "实际发生", "完成率", "差额（预算-实际）", "预警", "说明" };
        var rows = new List<string[]>(); var ids = new List<string>(); int warn = 0;
        if (cur == "") return (headers, rows, ids, warn);
        string year = BudgetYear();
        foreach (var b in QueryLocal("SELECT * FROM cache_budgets WHERE deleted=0 AND book_id=$b AND year=$y ORDER BY subject_code, dept, month", ("$b", cur), ("$y", year)))
        {
            string code = (string?)b["subject_code"] ?? "", dept = (string?)b["dept"] ?? "";
            int month = (int)Convert.ToInt64(b["month"] ?? 0L);
            string from = month == 0 ? year + "-01" : $"{year}-{month:00}", to = month == 0 ? year + "-12" : from;
            var dirRow = QueryLocal("SELECT direction FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0 LIMIT 1", ("$b", cur), ("$c", code));
            bool credit = dirRow.Count > 0 && (string?)dirRow[0]["direction"] == "贷";
            var act = QueryLocal("SELECT COALESCE(SUM(l.debit),0) AS dr, COALESCE(SUM(l.credit),0) AS cr FROM cache_lines l JOIN cache_vouchers v ON v.id=l.voucher_id WHERE v.deleted=0 AND v.book_id=$b AND v.ym>=$f AND v.ym<=$t AND l.subject_code LIKE $p AND ($d='' OR (COALESCE(l.aux_category,'')='部门' AND COALESCE(l.aux_item_name,'')=$d))",
                ("$b", cur), ("$f", from), ("$t", to), ("$p", code + "%"), ("$d", dept));
            double budget = Convert.ToDouble(b["amount"] ?? 0);
            double actual = credit ? Convert.ToDouble(act[0]["cr"] ?? 0) - Convert.ToDouble(act[0]["dr"] ?? 0)
                                   : Convert.ToDouble(act[0]["dr"] ?? 0) - Convert.ToDouble(act[0]["cr"] ?? 0);
            string warnText = !credit && actual > budget + 0.005 ? "⚠ 超支"
                : budget > 0 && actual >= budget * 0.9 && actual <= budget + 0.005 ? "接近预算"
                : credit && budget > 0 && actual > budget + 0.005 ? "超额完成" : "";
            if (warnText == "⚠ 超支") warn++;
            ids.Add((string)b["id"]!);
            rows.Add(new[]
            {
                year, month == 0 ? "全年" : month + "月",
                code + " " + ((string?)b["subject_name"] ?? ""), dept == "" ? "全部部门" : dept,
                Money(budget), Money(actual), budget > 0 ? (actual / budget * 100).ToString("0.00") + "%" : "—",
                Money(budget - actual), warnText, (string?)b["summary"] ?? ""
            });
        }
        return (headers, rows, ids, warn);
    }
    (string year, string code, string name, string dept, int month, double amount, string err) BudgetForm()
    {
        string year = BudgetYearBox.Text.Trim();
        if (year.Length != 4 || !int.TryParse(year, out var yn) || yn < 2000 || yn > 2100) return ("", "", "", "", 0, 0, "年度应为4位年份（如 2026）");
        string code = BudgetSubjectBox.Text.Trim().Split(' ')[0].Trim();
        if (code == "") return ("", "", "", "", 0, 0, "请选择或输入科目编码");
        var subj = QueryLocal("SELECT name FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", CurBook()), ("$c", code));
        if (subj.Count == 0) return ("", "", "", "", 0, 0, $"科目 {code} 不在当前账套科目表里，请先在「科目」页维护或改选已有科目");
        string dept = BudgetDeptBox.Text.Trim(); if (dept == "全部部门") dept = "";
        int month = BudgetMonthBox.SelectedIndex; // 0=全年，1-12=月份（与下拉顺序一致）
        if (!double.TryParse(BudgetAmountBox.Text.Trim(), out var amount) || amount < 0) return ("", "", "", "", 0, 0, "预算金额不正确（须为不小于0的数字）");
        return (year, code, (string?)subj[0]["name"] ?? "", dept, month, Math.Round(amount, 2), "");
    }
    void SaveBudgetRow(string book, string year, string code, string name, string dept, int month, double amount, string summary, List<object> changes)
    {
        var exist = QueryLocal("SELECT id FROM cache_budgets WHERE book_id=$b AND year=$y AND month=$m AND subject_code=$c AND COALESCE(dept,'')=$d AND deleted=0",
            ("$b", book), ("$y", year), ("$m", month), ("$c", code), ("$d", dept));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        ExecLocal("INSERT INTO cache_budgets(id,book_id,year,month,subject_code,subject_name,dept,amount,summary,maker,version,deleted) VALUES($id,$b,$y,$m,$c,$n,$d,$a,$s,$mk,1,0) ON CONFLICT(id) DO UPDATE SET subject_name=$n,amount=$a,summary=$s,maker=$mk,deleted=0",
            ("$id", id), ("$b", book), ("$y", year), ("$m", month), ("$c", code), ("$n", name), ("$d", dept), ("$a", amount), ("$s", summary), ("$mk", _user));
        changes.Add(Chg("budgets", new() { ["id"] = id, ["book_id"] = book, ["year"] = year, ["month"] = month.ToString(), ["subject_code"] = code, ["subject_name"] = name, ["dept"] = dept, ["amount"] = InvNum(amount), ["summary"] = summary, ["maker"] = _user }));
    }
    void OnBudgetSave(object sender, RoutedEventArgs e)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        if (!Can("budget", "add") && !Can("budget", "edit")) { MessageBox.Show("无预算新增/编辑权限（需管理员授权）"); return; }
        var f = BudgetForm(); if (f.err != "") { MessageBox.Show(f.err, "预算编制"); return; }
        var changes = new List<object>();
        SaveBudgetRow(book, f.year, f.code, f.name, f.dept, f.month, f.amount, BudgetSummaryBox.Text.Trim(), changes);
        QueueMany(changes);
        BudgetHint.Text = $"已保存 {f.year}年{(f.month == 0 ? "全年" : f.month + "月")}预算：{f.code} {f.name}{(f.dept == "" ? "" : "（" + f.dept + "）")} {Money(f.amount)} 元，正在同步到服务器。";
        RefreshBudget(book);
    }
    void OnBudgetSpread(object sender, RoutedEventArgs e)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        if (!Can("budget", "add") && !Can("budget", "edit")) { MessageBox.Show("无预算新增/编辑权限（需管理员授权）"); return; }
        var f = BudgetForm(); if (f.err != "") { MessageBox.Show(f.err, "预算编制"); return; }
        if (f.amount <= 0) { MessageBox.Show("平均分摊的年度总额须大于0", "预算编制"); return; }
        var existMonths = QueryLocal("SELECT COUNT(*) AS c FROM cache_budgets WHERE book_id=$b AND year=$y AND month BETWEEN 1 AND 12 AND subject_code=$c AND COALESCE(dept,'')=$d AND deleted=0",
            ("$b", book), ("$y", f.year), ("$c", f.code), ("$d", f.dept));
        if (Convert.ToInt64(existMonths[0]["c"] ?? 0L) > 0 &&
            MessageBox.Show($"该科目{f.year}年已有月度预算，平均分摊将覆盖1-12月金额。确定继续？", "预算分摊", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var changes = new List<object>();
        string summary = BudgetSummaryBox.Text.Trim();
        SaveBudgetRow(book, f.year, f.code, f.name, f.dept, 0, f.amount, summary, changes);
        double each = Math.Round(f.amount / 12, 2);
        for (int m = 1; m <= 12; m++)
            SaveBudgetRow(book, f.year, f.code, f.name, f.dept, m, m == 12 ? Math.Round(f.amount - each * 11, 2) : each, summary, changes);
        QueueMany(changes);
        BudgetMonthBox.SelectedIndex = 0;
        BudgetHint.Text = $"已分摊：{f.year}年 {f.code} {f.name}{(f.dept == "" ? "" : "（" + f.dept + "）")} 年度 {Money(f.amount)} 元，1-11月各 {Money(each)} 元、12月 {Money(f.amount - each * 11)} 元，正在同步。";
        RefreshBudget(book);
    }
    void OnBudgetDelete(object sender, RoutedEventArgs e)
    {
        int sel = BudgetGrid.SelectedIndex;
        if (sel < 0 || sel >= _budgetIds.Count) { MessageBox.Show("请先在执行对比表选中一条预算"); return; }
        if (!Can("budget", "delete")) { MessageBox.Show("无预算删除权限（需管理员授权）"); return; }
        if (MessageBox.Show("确定删除选中的预算？删除将同步到服务器。", "删除预算", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        ExecLocal("UPDATE cache_budgets SET deleted=1 WHERE id=$id", ("$id", _budgetIds[sel]));
        QueueChange("budgets", new() { ["id"] = _budgetIds[sel] }, deleted: true);
        BudgetHint.Text = "已删除选中预算，正在同步到服务器。";
        RefreshBudget(CurBook());
    }
    void OnBudgetSel(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _bcRefreshing) return;
        int sel = BudgetGrid.SelectedIndex;
        if (sel < 0 || sel >= _budgetIds.Count) return;
        var r = QueryLocal("SELECT * FROM cache_budgets WHERE id=$id AND deleted=0", ("$id", _budgetIds[sel]));
        if (r.Count == 0) return;
        BudgetYearBox.Text = (string?)r[0]["year"] ?? "";
        BudgetSubjectBox.Text = $"{r[0]["subject_code"]} {r[0]["subject_name"]}";
        BudgetDeptBox.Text = (string?)r[0]["dept"] ?? "";
        BudgetMonthBox.SelectedIndex = (int)Convert.ToInt64(r[0]["month"] ?? 0L);
        BudgetAmountBox.Text = InvNum(Convert.ToDouble(r[0]["amount"] ?? 0));
        BudgetSummaryBox.Text = (string?)r[0]["summary"] ?? "";
    }
    void OnBudgetQuery(object sender, RoutedEventArgs e) => RefreshBudget(CurBook());
    void OnBudgetExport(object sender, RoutedEventArgs e)
    {
        var (headers, rows, _, _) = BuildBudgetRows(CurBook());
        if (rows.Count == 0) { MessageBox.Show("当前年度暂无预算可导出，先编制预算。"); return; }
        ExportCsv($"预算执行对比-{BudgetYear()}", headers, rows);
    }
    void OnBudgetPrint(object sender, RoutedEventArgs e)
    {
        var (headers, rows, _, _) = BuildBudgetRows(CurBook());
        if (rows.Count == 0) { MessageBox.Show("当前年度暂无预算可打印，先编制预算。"); return; }
        PrintTablePaged($"预算执行对比 {BudgetYear()}年", headers, rows, CurBookName(), BudgetYear() + "年");
    }

    string ContractRemindText(Dictionary<string, object?> c, out int days)
    {
        days = 0;
        if ((string?)c["status"] != "履行中" || !DateTime.TryParse((string?)c["end_date"], out var end)) return "";
        days = (int)(end.Date - DateTime.Now.Date).TotalDays;
        return days < 0 ? "⚠ 已过期" : days <= 30 ? $"⚠ {days}天后到期" : "";
    }
    Dictionary<string, (double planned, double paid)> PlanSums(string cur) =>
        QueryLocal("SELECT contract_id, COALESCE(SUM(amount),0) AS planned, COALESCE(SUM(paid_amount),0) AS paid FROM cache_contract_plans WHERE deleted=0 AND book_id=$b GROUP BY contract_id", ("$b", cur))
            .ToDictionary(d => (string)d["contract_id"]!, d => (Convert.ToDouble(d["planned"] ?? 0), Convert.ToDouble(d["paid"] ?? 0)));
    (string[] headers, List<string[]> rows, List<string> ids) BuildContractRows(string cur, bool expiringOnly)
    {
        string[] headers = { "合同编号", "合同名称", "对方单位", "收/付款", "合同金额", "签订日", "到期日", "状态", "计划合计", "已收付", "未收付", "提醒", "说明" };
        var rows = new List<string[]>(); var ids = new List<string>();
        if (cur == "") return (headers, rows, ids);
        var sums = PlanSums(cur);
        string limit = DateTime.Now.AddDays(30).ToString("yyyy-MM-dd");
        var list = QueryLocal("SELECT * FROM cache_contracts WHERE deleted=0 AND book_id=$b ORDER BY end_date, contract_no", ("$b", cur));
        foreach (var c in list)
        {
            string remind = ContractRemindText(c, out _);
            if (expiringOnly && !((string?)c["status"] == "履行中" && ((string?)c["end_date"] ?? "") != "" && string.CompareOrdinal((string?)c["end_date"], limit) <= 0)) continue;
            var (planned, paid) = sums.GetValueOrDefault((string)c["id"]!);
            double amount = Convert.ToDouble(c["amount"] ?? 0);
            ids.Add((string)c["id"]!);
            rows.Add(new[]
            {
                (string?)c["contract_no"] ?? "", (string?)c["title"] ?? "", (string?)c["partner_name"] ?? "",
                (string?)c["kind"] ?? "", Money(amount), (string?)c["sign_date"] ?? "", (string?)c["end_date"] ?? "",
                (string?)c["status"] ?? "", Money(planned), Money(paid), Money(amount - paid), remind, (string?)c["summary"] ?? ""
            });
        }
        return (headers, rows, ids);
    }
    static string PlanStatusText(Dictionary<string, object?> p)
    {
        double amount = Convert.ToDouble(p["amount"] ?? 0), paid = Convert.ToDouble(p["paid_amount"] ?? 0);
        if (paid >= amount - 0.005) return "已收付清";
        if (DateTime.TryParse((string?)p["plan_date"], out var d) && d.Date < DateTime.Now.Date) return "⚠ 逾期";
        return paid > 0.005 ? "部分收付" : "未到期";
    }
    (string[] headers, List<string[]> rows, List<string> ids) BuildPlanRows(string cur, string contractId, bool overdueOnly)
    {
        string[] headers = { "合同编号", "对方单位", "收/付款", "计划日期", "计划金额", "已收付", "未收付", "状态", "逾期天数", "最近收付日", "方式", "说明" };
        var rows = new List<string[]>(); var ids = new List<string>();
        if (cur == "") return (headers, rows, ids);
        var list = QueryLocal("SELECT p.*, c.contract_no, c.partner_name, c.kind, c.status AS cstatus FROM cache_contract_plans p JOIN cache_contracts c ON c.id=p.contract_id WHERE p.deleted=0 AND c.deleted=0 AND p.book_id=$b AND ($cid='' OR p.contract_id=$cid) ORDER BY p.plan_date, c.contract_no",
            ("$b", cur), ("$cid", contractId));
        foreach (var p in list)
        {
            string status = PlanStatusText(p);
            if (overdueOnly && !(status == "⚠ 逾期" && (string?)p["cstatus"] == "履行中")) continue;
            double amount = Convert.ToDouble(p["amount"] ?? 0), paid = Convert.ToDouble(p["paid_amount"] ?? 0);
            int overdueDays = status == "⚠ 逾期" && DateTime.TryParse((string?)p["plan_date"], out var d) ? (int)(DateTime.Now.Date - d.Date).TotalDays : 0;
            ids.Add((string)p["id"]!);
            rows.Add(new[]
            {
                (string?)p["contract_no"] ?? "", (string?)p["partner_name"] ?? "", (string?)p["kind"] ?? "",
                (string?)p["plan_date"] ?? "", Money(amount), Money(paid), Money(amount - paid), status,
                overdueDays > 0 ? overdueDays.ToString() : "", (string?)p["paid_date"] ?? "", (string?)p["method"] ?? "", (string?)p["summary"] ?? ""
            });
        }
        return (headers, rows, ids);
    }
    void RefreshContract(string cur)
    {
        var (headers, rows, ids) = BuildContractRows(cur, expiringOnly: false);
        _contractIds = ids;
        var (_, expRows, expIds) = BuildContractRows(cur, expiringOnly: true);
        _expireIds = expIds;
        var (_, overdueRows, overdueIds) = BuildPlanRows(cur, "", overdueOnly: true);
        _overduePlanIds = overdueIds;
        if (_selContractId != "" && !ids.Contains(_selContractId)) _selContractId = "";
        _bcRefreshing = true;
        ContractGrid.ItemsSource = rows.Select(r => new
        {
            合同编号 = r[0], 合同名称 = r[1], 对方单位 = r[2], 收付款 = r[3], 合同金额 = r[4], 签订日 = r[5],
            到期日 = r[6], 状态 = r[7], 计划合计 = r[8], 已收付 = r[9], 未收付 = r[10], 提醒 = r[11], 说明 = r[12]
        }).ToList();
        ContractExpireGrid.ItemsSource = expRows.Select(r => new
        {
            合同编号 = r[0], 合同名称 = r[1], 对方单位 = r[2], 收付款 = r[3], 合同金额 = r[4],
            到期日 = r[6], 状态 = r[7], 未收付 = r[10], 提醒 = r[11]
        }).ToList();
        PlanOverdueGrid.ItemsSource = overdueRows.Select(r => new
        {
            合同编号 = r[0], 对方单位 = r[1], 收付款 = r[2], 计划日期 = r[3], 计划金额 = r[4],
            已收付 = r[5], 未收付 = r[6], 状态 = r[7], 逾期天数 = r[8], 说明 = r[11]
        }).ToList();
        int selIdx = _selContractId == "" ? -1 : ids.IndexOf(_selContractId);
        ContractGrid.SelectedIndex = selIdx;
        _bcRefreshing = false;
        ContractTitle.Text = $"合同台账（{CurBookName()} · 共 {rows.Count} 份{(expRows.Count > 0 ? $" · ⚠ 30天内到期/已过期 {expRows.Count} 份" : "")}{(overdueRows.Count > 0 ? $" · ⚠ 逾期计划 {overdueRows.Count} 期" : "")}）";
        RefreshPlans(cur);
        RefreshContractHome(cur, expRows, overdueRows);
    }
    void RefreshPlans(string cur)
    {
        var (_, rows, ids) = _selContractId == "" ? (Array.Empty<string>(), new List<string[]>(), new List<string>())
            : BuildPlanRows(cur, _selContractId, overdueOnly: false);
        _planIds = ids;
        _bcRefreshing = true;
        PlanGrid.ItemsSource = rows.Select(r => new
        {
            计划日期 = r[3], 计划金额 = r[4], 已收付 = r[5], 未收付 = r[6], 状态 = r[7],
            逾期天数 = r[8], 最近收付日 = r[9], 方式 = r[10], 说明 = r[11]
        }).ToList();
        _bcRefreshing = false;
        if (_selContractId == "") { PlanTitle.Text = "收付款计划（先在台账选中合同）"; return; }
        var c = QueryLocal("SELECT contract_no, partner_name, kind, amount FROM cache_contracts WHERE id=$id AND deleted=0", ("$id", _selContractId));
        if (c.Count == 0) { PlanTitle.Text = "收付款计划（先在台账选中合同）"; return; }
        double planned = rows.Sum(r => Num(r[4].Replace(",", ""))), paid = rows.Sum(r => Num(r[5].Replace(",", "")));
        PlanTitle.Text = $"收付款计划（{c[0]["contract_no"]} · {c[0]["partner_name"]} · {c[0]["kind"]} · 合同额 {Money(c[0]["amount"])} · 计划合计 {Money(planned)} · 已收付 {Money(paid)}）";
    }
    void RefreshContractHome(string cur, List<string[]>? expRows = null, List<string[]>? overdueRows = null)
    {
        if (HomeContractHint == null) return;
        expRows ??= BuildContractRows(cur, expiringOnly: true).rows;
        overdueRows ??= BuildPlanRows(cur, "", overdueOnly: true).rows;
        if (expRows.Count == 0 && overdueRows.Count == 0)
        { HomeContractHint.Text = "暂无提醒：当前账套没有30天内到期/已过期的履行中合同，也没有逾期未收付计划。"; return; }
        var parts = new List<string>();
        foreach (var r in expRows.Take(5)) parts.Add($"合同 {r[0]}（{r[2]}，{r[3]} {r[4]} 元）到期日 {r[6]}，{r[11]}");
        if (expRows.Count > 5) parts.Add($"另有 {expRows.Count - 5} 份合同临近到期/已过期");
        if (overdueRows.Count > 0)
        {
            double unpaid = overdueRows.Sum(r => Num(r[6].Replace(",", "")));
            parts.Add($"⚠ 逾期收付款计划 {overdueRows.Count} 期，未收付合计 {Money(unpaid)} 元（最早计划日 {overdueRows[0][3]}，合同 {overdueRows[0][0]}）");
        }
        HomeContractHint.Text = string.Join("；", parts) + "。点「查看合同管理」处理。";
    }
    void LoadContractForm(string id)
    {
        var r = QueryLocal("SELECT * FROM cache_contracts WHERE id=$id AND deleted=0", ("$id", id));
        if (r.Count == 0) return;
        _selContractId = id;
        ContractNoBox.Text = (string?)r[0]["contract_no"] ?? "";
        ContractTitleBox.Text = (string?)r[0]["title"] ?? "";
        ContractPartnerBox.Text = (string?)r[0]["partner_name"] ?? "";
        ContractKindBox.Text = (string?)r[0]["kind"] == "付款" ? "付款" : "收款";
        ContractAmountBox.Text = InvNum(Convert.ToDouble(r[0]["amount"] ?? 0));
        ContractSignBox.Text = (string?)r[0]["sign_date"] ?? "";
        ContractEndBox.Text = (string?)r[0]["end_date"] ?? "";
        ContractStatusBox.Text = (string?)r[0]["status"] ?? "履行中";
        ContractSummaryBox.Text = (string?)r[0]["summary"] ?? "";
        RefreshPlans(CurBook());
    }
    void OnContractSel(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _bcRefreshing) return;
        int sel = ContractGrid.SelectedIndex;
        if (sel >= 0 && sel < _contractIds.Count) LoadContractForm(_contractIds[sel]);
    }
    void OnContractExpireSel(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _bcRefreshing) return;
        int sel = ContractExpireGrid.SelectedIndex;
        if (sel < 0 || sel >= _expireIds.Count) return;
        LoadContractForm(_expireIds[sel]);
        int idx = _contractIds.IndexOf(_expireIds[sel]);
        _bcRefreshing = true; ContractGrid.SelectedIndex = idx; _bcRefreshing = false;
    }
    void OnContractSave(object sender, RoutedEventArgs e)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        if (!Can("contract", "add") && !Can("contract", "edit")) { MessageBox.Show("无合同新增/编辑权限（需管理员授权）"); return; }
        string no = ContractNoBox.Text.Trim(), partner = ContractPartnerBox.Text.Trim();
        if (no == "" || partner == "") { MessageBox.Show("合同编号和对方单位必填", "合同台账"); return; }
        if (!double.TryParse(ContractAmountBox.Text.Trim(), out var amount) || amount < 0) { MessageBox.Show("合同金额不正确（须为不小于0的数字）", "合同台账"); return; }
        string sign = ContractSignBox.Text.Trim(), end = ContractEndBox.Text.Trim();
        if (sign != "" && !ValidDate10(sign)) { MessageBox.Show("签订日格式应为 yyyy-MM-dd", "合同台账"); return; }
        if (end != "" && !ValidDate10(end)) { MessageBox.Show("到期日格式应为 yyyy-MM-dd", "合同台账"); return; }
        if (sign != "" && end != "" && string.CompareOrdinal(end, sign) < 0) { MessageBox.Show("到期日不能早于签订日", "合同台账"); return; }
        string kind = ComboText(ContractKindBox) == "付款" ? "付款" : "收款";
        string status = ComboText(ContractStatusBox);
        if (status != "履行中" && status != "已完成" && status != "已终止") status = "履行中";
        var exist = QueryLocal("SELECT id FROM cache_contracts WHERE book_id=$b AND contract_no=$n AND deleted=0", ("$b", book), ("$n", no));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        string title = ContractTitleBox.Text.Trim(), summary = ContractSummaryBox.Text.Trim();
        ExecLocal("INSERT INTO cache_contracts(id,book_id,contract_no,title,partner_name,kind,amount,sign_date,end_date,status,summary,maker,version,deleted) VALUES($id,$b,$no,$t,$p,$k,$a,$sd,$ed,$st,$s,$mk,1,0) ON CONFLICT(id) DO UPDATE SET title=$t,partner_name=$p,kind=$k,amount=$a,sign_date=$sd,end_date=$ed,status=$st,summary=$s,maker=$mk,deleted=0",
            ("$id", id), ("$b", book), ("$no", no), ("$t", title), ("$p", partner), ("$k", kind), ("$a", Math.Round(amount, 2)),
            ("$sd", sign), ("$ed", end), ("$st", status), ("$s", summary), ("$mk", _user));
        QueueChange("contracts", new()
        {
            ["id"] = id, ["book_id"] = book, ["contract_no"] = no, ["title"] = title, ["partner_name"] = partner,
            ["kind"] = kind, ["amount"] = InvNum(Math.Round(amount, 2)), ["sign_date"] = sign, ["end_date"] = end,
            ["status"] = status, ["summary"] = summary, ["maker"] = _user
        });
        _selContractId = id;
        ContractHint.Text = $"已保存合同 {no}（{partner}，{kind} {Money(amount)} 元，{status}），正在同步到服务器。{(end == "" ? "" : "到期日 " + end + "，30天内到期将自动提醒。")}";
        RefreshContract(book);
    }
    void OnContractNew(object sender, RoutedEventArgs e)
    {
        _selContractId = "";
        ContractNoBox.Text = ""; ContractTitleBox.Text = ""; ContractPartnerBox.Text = "";
        ContractKindBox.SelectedIndex = 0; ContractAmountBox.Text = "";
        ContractSignBox.Text = DateTime.Now.ToString("yyyy-MM-dd"); ContractEndBox.Text = "";
        ContractStatusBox.SelectedIndex = 0; ContractSummaryBox.Text = "";
        _bcRefreshing = true; ContractGrid.SelectedIndex = -1; _bcRefreshing = false;
        RefreshPlans(CurBook());
        ContractNoBox.Focus();
    }
    void OnContractDelete(object sender, RoutedEventArgs e)
    {
        if (_selContractId == "") { MessageBox.Show("请先在台账选中要删除的合同"); return; }
        if (!Can("contract", "delete")) { MessageBox.Show("无合同删除权限（需管理员授权）"); return; }
        var plans = QueryLocal("SELECT id FROM cache_contract_plans WHERE contract_id=$c AND deleted=0", ("$c", _selContractId));
        if (MessageBox.Show($"确定删除选中的合同及其 {plans.Count} 期收付款计划？删除将同步到服务器。", "删除合同", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var changes = new List<object>();
        foreach (var p in plans)
        {
            ExecLocal("UPDATE cache_contract_plans SET deleted=1 WHERE id=$id", ("$id", p["id"]));
            changes.Add(Chg("contract_plans", new() { ["id"] = (string)p["id"]! }, deleted: true));
        }
        ExecLocal("UPDATE cache_contracts SET deleted=1 WHERE id=$id", ("$id", _selContractId));
        changes.Add(Chg("contracts", new() { ["id"] = _selContractId }, deleted: true));
        QueueMany(changes);
        _selContractId = "";
        ContractHint.Text = "已删除选中合同及收付款计划，正在同步到服务器。";
        RefreshContract(CurBook());
    }
    void OnContractQuery(object sender, RoutedEventArgs e) => RefreshContract(CurBook());
    void OnContractExport(object sender, RoutedEventArgs e)
    {
        var (headers, rows, _) = BuildContractRows(CurBook(), expiringOnly: false);
        if (rows.Count == 0) { MessageBox.Show("当前账套暂无合同可导出，先登记合同。"); return; }
        ExportCsv("合同台账", headers, rows);
    }
    void OnContractPrint(object sender, RoutedEventArgs e)
    {
        var (headers, rows, _) = BuildContractRows(CurBook(), expiringOnly: false);
        if (rows.Count == 0) { MessageBox.Show("当前账套暂无合同可打印，先登记合同。"); return; }
        PrintTablePaged("合同台账", headers, rows, CurBookName(), DateTime.Now.ToString("yyyy-MM-dd"));
    }
    void OnPlanAdd(object sender, RoutedEventArgs e)
    {
        string book = CurBook();
        if (_selContractId == "") { MessageBox.Show("请先在合同台账选中合同，再添加收付款计划"); return; }
        if (!Can("contract", "add") && !Can("contract", "edit")) { MessageBox.Show("无合同新增/编辑权限（需管理员授权）"); return; }
        string date = PlanDateBox.Text.Trim();
        if (!ValidDate10(date)) { MessageBox.Show("计划日期格式应为 yyyy-MM-dd", "收付款计划"); return; }
        if (!double.TryParse(PlanAmountBox.Text.Trim(), out var amount) || amount <= 0) { MessageBox.Show("计划金额不正确（须大于0）", "收付款计划"); return; }
        string id = Guid.NewGuid().ToString("N"), summary = PlanSummaryBox.Text.Trim();
        ExecLocal("INSERT INTO cache_contract_plans(id,book_id,contract_id,plan_date,amount,paid_amount,paid_date,method,summary,maker,version,deleted) VALUES($id,$b,$c,$d,$a,0,'','',$s,$mk,1,0)",
            ("$id", id), ("$b", book), ("$c", _selContractId), ("$d", date), ("$a", Math.Round(amount, 2)), ("$s", summary), ("$mk", _user));
        QueueChange("contract_plans", new()
        {
            ["id"] = id, ["book_id"] = book, ["contract_id"] = _selContractId, ["plan_date"] = date,
            ["amount"] = InvNum(Math.Round(amount, 2)), ["paid_amount"] = "0", ["paid_date"] = "", ["method"] = "",
            ["summary"] = summary, ["maker"] = _user
        });
        ContractHint.Text = $"已添加计划：{date} {Money(amount)} 元，正在同步到服务器。";
        RefreshContract(book);
    }
    void OnPlanSel(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _bcRefreshing) return;
        int sel = PlanGrid.SelectedIndex;
        if (sel < 0 || sel >= _planIds.Count) return;
        var r = QueryLocal("SELECT amount, paid_amount FROM cache_contract_plans WHERE id=$id AND deleted=0", ("$id", _planIds[sel]));
        if (r.Count == 0) return;
        double remain = Convert.ToDouble(r[0]["amount"] ?? 0) - Convert.ToDouble(r[0]["paid_amount"] ?? 0);
        PlanPaidBox.Text = remain > 0 ? InvNum(Math.Round(remain, 2)) : "";
        if (PlanPaidDateBox.Text.Trim() == "") PlanPaidDateBox.Text = DateTime.Now.ToString("yyyy-MM-dd");
    }
    void OnPlanOverdueSel(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _bcRefreshing) return;
        int sel = PlanOverdueGrid.SelectedIndex;
        if (sel < 0 || sel >= _overduePlanIds.Count) return;
        var r = QueryLocal("SELECT contract_id FROM cache_contract_plans WHERE id=$id AND deleted=0", ("$id", _overduePlanIds[sel]));
        if (r.Count == 0) return;
        LoadContractForm((string)r[0]["contract_id"]!);
        int idx = _planIds.IndexOf(_overduePlanIds[sel]);
        _bcRefreshing = true; PlanGrid.SelectedIndex = idx; _bcRefreshing = false;
        OnPlanSel(this, new SelectionChangedEventArgs(Selector.SelectionChangedEvent, new List<object>(), new List<object>()));
    }
    void OnPlanRegister(object sender, RoutedEventArgs e)
    {
        int sel = PlanGrid.SelectedIndex;
        if (sel < 0 || sel >= _planIds.Count) { MessageBox.Show("请先在收付款计划表选中一期计划"); return; }
        if (!Can("contract", "add") && !Can("contract", "edit")) { MessageBox.Show("无合同新增/编辑权限（需管理员授权）"); return; }
        if (!double.TryParse(PlanPaidBox.Text.Trim(), out var add) || add <= 0) { MessageBox.Show("本次已收/付金额不正确（须大于0）", "登记已收付"); return; }
        string paidDate = PlanPaidDateBox.Text.Trim();
        if (paidDate == "") paidDate = DateTime.Now.ToString("yyyy-MM-dd");
        if (!ValidDate10(paidDate)) { MessageBox.Show("收/付日期格式应为 yyyy-MM-dd", "登记已收付"); return; }
        var r = QueryLocal("SELECT * FROM cache_contract_plans WHERE id=$id AND deleted=0", ("$id", _planIds[sel]));
        if (r.Count == 0) { MessageBox.Show("该计划不存在或已删除，请刷新后重试"); return; }
        double amount = Convert.ToDouble(r[0]["amount"] ?? 0), paid = Convert.ToDouble(r[0]["paid_amount"] ?? 0);
        if (paid + add > amount + 0.005) { MessageBox.Show($"登记后累计 {Money(paid + add)} 元将超过本期计划 {Money(amount)} 元（已收付 {Money(paid)} 元），请改小金额。", "登记已收付"); return; }
        double newPaid = Math.Round(paid + add, 2);
        string method = PlanMethodBox.Text.Trim();
        ExecLocal("UPDATE cache_contract_plans SET paid_amount=$p, paid_date=$d, method=$m WHERE id=$id",
            ("$p", newPaid), ("$d", paidDate), ("$m", method), ("$id", _planIds[sel]));
        QueueChange("contract_plans", new()
        {
            ["id"] = _planIds[sel], ["book_id"] = (string)r[0]["book_id"]!, ["contract_id"] = (string)r[0]["contract_id"]!,
            ["plan_date"] = (string?)r[0]["plan_date"] ?? "", ["amount"] = InvNum(amount), ["paid_amount"] = InvNum(newPaid),
            ["paid_date"] = paidDate, ["method"] = method, ["summary"] = (string?)r[0]["summary"] ?? "", ["maker"] = _user
        });
        ContractHint.Text = $"已登记：本期累计已收付 {Money(newPaid)} / 计划 {Money(amount)} 元{(newPaid >= amount - 0.005 ? "，本期已收付清" : $"，还差 {Money(amount - newPaid)} 元")}，正在同步。";
        RefreshContract(CurBook());
    }
    void OnPlanDelete(object sender, RoutedEventArgs e)
    {
        int sel = PlanGrid.SelectedIndex;
        if (sel < 0 || sel >= _planIds.Count) { MessageBox.Show("请先在收付款计划表选中要删除的计划"); return; }
        if (!Can("contract", "delete")) { MessageBox.Show("无合同删除权限（需管理员授权）"); return; }
        if (MessageBox.Show("确定删除选中的收付款计划？删除将同步到服务器。", "删除计划", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        ExecLocal("UPDATE cache_contract_plans SET deleted=1 WHERE id=$id", ("$id", _planIds[sel]));
        QueueChange("contract_plans", new() { ["id"] = _planIds[sel] }, deleted: true);
        ContractHint.Text = "已删除选中计划，正在同步到服务器。";
        RefreshContract(CurBook());
    }
    void OnPlanExport(object sender, RoutedEventArgs e)
    {
        var (headers, rows, _) = BuildPlanRows(CurBook(), "", overdueOnly: false);
        if (rows.Count == 0) { MessageBox.Show("当前账套暂无收付款计划可导出。"); return; }
        ExportCsv("合同收付款计划", headers, rows);
    }
    void OnPlanPrint(object sender, RoutedEventArgs e)
    {
        var (headers, rows, _) = BuildPlanRows(CurBook(), "", overdueOnly: false);
        if (rows.Count == 0) { MessageBox.Show("当前账套暂无收付款计划可打印。"); return; }
        PrintTablePaged("合同收付款计划", headers, rows, CurBookName(), DateTime.Now.ToString("yyyy-MM-dd"));
    }

    // ===== 补功能第6批B：费用报销 + 多级审批流（报销/凭证共用引擎）=====
    // 报销单草稿本地保存+同步，提交/审批/生成凭证走服务器接口（权威校验状态/审批人/借贷平衡）；
    // 审批链 steps_json 与服务器同格式：approver/approver_name/role_label/min_amount（金额阈值分级）。
    readonly List<(string approver, string name, string label, double min)> _approvalStepDraft = new();
    string _approvalFlowLoadedKey = "";
    static List<(string approver, string name, string label, double min)> ParseStepsClient(string json)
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
    static string StepsJsonClient(List<(string approver, string name, string label, double min)> steps) =>
        JsonSerializer.Serialize(steps.Select(x => new { approver = x.approver, approver_name = x.name, role_label = x.label, min_amount = x.min }).ToList());
    static string ExpenseStatusText(string st) => st switch
    {
        "pending" => "待审批", "approved" => "已通过", "rejected" => "已驳回", "vouchered" => "已生成凭证", _ => "草稿"
    };
    static string ApprovalActionText(string a) => a switch
    {
        "submit" => "提交", "approve" => "同意", "reject" => "驳回", "cancel" => "撤回", "auto_approve" => "自动通过", _ => a
    };
    (string approver, string label, int step, int total) CurrentApproverLocal(string bizId)
    {
        var inst = QueryLocal("SELECT * FROM cache_approval_instances WHERE biz_id=$z AND status='pending' AND deleted=0 ORDER BY submitted_at DESC LIMIT 1", ("$z", bizId));
        if (inst.Count == 0) return ("", "", 0, 0);
        var steps = ParseStepsClient((string?)inst[0]["steps_json"] ?? "[]");
        int cur = (int)Convert.ToInt64(inst[0]["current_step"] ?? 0L);
        return cur >= 0 && cur < steps.Count ? (steps[cur].approver, steps[cur].label, cur + 1, steps.Count) : ("", "", cur + 1, steps.Count);
    }
    void RefreshExpenseApproval(string cur)
    {
        if (ExpenseGrid == null || ApprovalGrid == null) return;
        RefreshExpense(cur);
        RefreshApproval(cur);
    }
    void RefreshExpense(string cur)
    {
        if (ExpenseDateBox.Text.Trim() == "") ExpenseDateBox.Text = DateTime.Now.ToString("yyyy-MM-dd");
        if (ExpenseClaimantBox.Text.Trim() == "")
        {
            var me = QueryLocal("SELECT name FROM cache_users WHERE lower(username)=lower($u)", ("$u", _user));
            ExpenseClaimantBox.Text = me.Count > 0 && (string?)me[0]["name"] is { Length: > 0 } n ? n : _user;
        }
        if (_expenseUiBook != cur || ExpenseSubjectBox.Items.Count == 0)
        {
            _expenseUiBook = cur;
            string keepSubj = ExpenseSubjectBox.Text, keepDept = ExpenseDeptBox.Text, keepClaimant = ExpenseClaimantBox.Text;
            ExpenseSubjectBox.Items.Clear();
            if (cur != "")
                foreach (var d in QueryLocal("SELECT code, name FROM cache_subjects WHERE deleted=0 AND book_id=$b ORDER BY code", ("$b", cur)))
                    ExpenseSubjectBox.Items.Add($"{d["code"]} {d["name"]}");
            ExpenseDeptBox.Items.Clear(); ExpenseDeptBox.Items.Add("");
            if (cur != "")
                foreach (var d in QueryLocal("SELECT name FROM cache_aux_items WHERE deleted=0 AND book_id=$b AND category='部门' ORDER BY code, name", ("$b", cur)))
                    ExpenseDeptBox.Items.Add((string?)d["name"] ?? "");
            ExpenseClaimantBox.Items.Clear();
            foreach (var d in QueryLocal("SELECT username, name FROM cache_users WHERE deleted=0 ORDER BY username"))
                ExpenseClaimantBox.Items.Add((string?)d["name"] is { Length: > 0 } nm ? nm : (string?)d["username"] ?? "");
            ExpenseSubjectBox.Text = keepSubj; ExpenseDeptBox.Text = keepDept; ExpenseClaimantBox.Text = keepClaimant;
        }
        var (headers, rows, ids) = BuildExpenseRows(cur);
        _expenseIds = ids;
        _eaRefreshing = true;
        ExpenseGrid.ItemsSource = rows.Select(r => new
        {
            报销单号 = r[0], 报销人 = r[1], 日期 = r[2], 事由 = r[3], 部门 = r[4], 付款方式 = r[5],
            合计金额 = r[6], 状态 = r[7], 当前审批人 = r[8], 凭证号 = r[9], 附件说明 = r[10], 驳回原因 = r[11]
        }).ToList();
        int selIdx = _selExpenseId == "" ? -1 : ids.IndexOf(_selExpenseId);
        ExpenseGrid.SelectedIndex = selIdx;
        _eaRefreshing = false;
        int pending = rows.Count(r => r[7] == "待审批"), approved = rows.Count(r => r[7] == "已通过");
        ExpenseTitle.Text = $"报销单列表（{CurBookName()} · 共 {rows.Count} 张{(pending > 0 ? $" · 待审批 {pending} 张" : "")}{(approved > 0 ? $" · 已通过待生成凭证 {approved} 张" : "")}）";
        RefreshExpenseDraft();
    }
    (string[] headers, List<string[]> rows, List<string> ids) BuildExpenseRows(string cur)
    {
        string[] headers = { "报销单号", "报销人", "日期", "事由", "部门", "付款方式", "合计金额", "状态", "当前审批人", "凭证号", "附件说明", "驳回原因" };
        var rows = new List<string[]>(); var ids = new List<string>();
        if (cur == "") return (headers, rows, ids);
        foreach (var c in QueryLocal("SELECT * FROM cache_expense_claims WHERE deleted=0 AND book_id=$b ORDER BY claim_date DESC, claim_no DESC", ("$b", cur)))
        {
            string id = (string)c["id"]!, st = (string?)c["status"] ?? "draft";
            string approverText = "";
            if (st == "pending")
            {
                var ca = CurrentApproverLocal(id);
                approverText = ca.approver == "" ? "" : $"{ca.label} {ca.approver}（第{ca.step}/{ca.total}级）";
            }
            ids.Add(id);
            rows.Add(new[]
            {
                (string?)c["claim_no"] ?? "", (string?)c["claimant"] ?? "", (string?)c["claim_date"] ?? "",
                (string?)c["reason"] ?? "", (string?)c["dept"] ?? "", (string?)c["pay_method"] ?? "",
                Money(c["total_amount"]), ExpenseStatusText(st), approverText,
                (string?)c["voucher_no"] ?? "", (string?)c["attachment_note"] ?? "", (string?)c["reject_reason"] ?? ""
            });
        }
        return (headers, rows, ids);
    }
    void RefreshExpenseDraft()
    {
        if (ExpenseDraftGrid == null) return;
        ExpenseDraftGrid.ItemsSource = _expenseDraftLines.Select((l, i) => new
        {
            行号 = i + 1, 费用科目 = l.code + " " + l.name, 金额 = Money(l.amount), 明细摘要 = l.summary
        }).ToList();
        ExpenseTotalText.Text = $"合计：{Money(_expenseDraftLines.Sum(l => l.amount))} 元（{_expenseDraftLines.Count} 行明细）";
    }
    void OnExpenseAddLine(object sender, RoutedEventArgs e)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        if (!Can("expense", "add") && !Can("expense", "edit")) { MessageBox.Show("无费用报销新增/编辑权限（需管理员授权）"); return; }
        string code = ExpenseSubjectBox.Text.Trim().Split(' ')[0].Trim();
        if (code == "") { MessageBox.Show("请选择或输入费用科目编码", "费用报销"); return; }
        var subj = QueryLocal("SELECT name FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", code));
        if (subj.Count == 0) { MessageBox.Show($"科目 {code} 不在当前账套科目表里，请先在「科目」页维护或改选已有科目", "费用报销"); return; }
        if (!double.TryParse(ExpenseLineAmountBox.Text.Trim(), out var amount) || amount <= 0)
        { MessageBox.Show("明细金额不正确（须大于0）", "费用报销"); return; }
        _expenseDraftLines.Add((code, (string?)subj[0]["name"] ?? "", Math.Round(amount, 2), ExpenseLineSummaryBox.Text.Trim()));
        ExpenseLineAmountBox.Text = ""; ExpenseLineSummaryBox.Text = "";
        RefreshExpenseDraft();
        ExpenseSubjectBox.Focus();
    }
    void OnExpenseRemoveLine(object sender, RoutedEventArgs e)
    {
        int sel = ExpenseDraftGrid.SelectedIndex;
        if (sel < 0 || sel >= _expenseDraftLines.Count) { MessageBox.Show("请先在明细表选中要删除的行"); return; }
        _expenseDraftLines.RemoveAt(sel);
        RefreshExpenseDraft();
    }
    string SaveExpenseDraft()
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return ""; }
        if (!Can("expense", "add") && !Can("expense", "edit")) { MessageBox.Show("无费用报销新增/编辑权限（需管理员授权）"); return ""; }
        string claimant = ExpenseClaimantBox.Text.Trim(), reason = ExpenseReasonBox.Text.Trim(), date = ExpenseDateBox.Text.Trim();
        if (claimant == "" || reason == "") { MessageBox.Show("报销人和事由必填", "费用报销"); return ""; }
        if (!ValidDate10(date)) { MessageBox.Show("报销日期格式应为 yyyy-MM-dd", "费用报销"); return ""; }
        if (_expenseDraftLines.Count == 0) { MessageBox.Show("请先逐行加入报销明细（科目+金额）", "费用报销"); return ""; }
        string id = _selExpenseId;
        if (id != "")
        {
            var exist = QueryLocal("SELECT status, book_id FROM cache_expense_claims WHERE id=$id AND deleted=0", ("$id", id));
            if (exist.Count == 0 || (string?)exist[0]["book_id"] != book) id = "";
            else if ((string?)exist[0]["status"] is "pending" or "approved" or "vouchered")
            { MessageBox.Show($"选中报销单状态为「{ExpenseStatusText((string?)exist[0]["status"] ?? "")}」，已锁定不可修改。如需新填请点「新建报销单」。", "费用报销"); return ""; }
        }
        if (id == "") id = Guid.NewGuid().ToString("N");
        string no = ExpenseNoBox.Text.Trim();
        if (no == "") no = "BX-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string payText = ComboText(ExpensePayBox);
        string payMethod = payText.StartsWith("现金") ? "现金" : payText.StartsWith("其他应付") ? "其他应付" : "银行";
        var (payCode, payName) = payMethod == "现金" ? ("1001", "库存现金") : payMethod == "其他应付" ? ("2241", "其他应付款") : ("1002", "银行存款");
        var paySubj = QueryLocal("SELECT name FROM cache_subjects WHERE book_id=$b AND code=$c AND deleted=0", ("$b", book), ("$c", payCode));
        if (paySubj.Count > 0 && (string?)paySubj[0]["name"] is { Length: > 0 } pn) payName = pn;
        double total = Math.Round(_expenseDraftLines.Sum(l => l.amount), 2);
        string dept = ExpenseDeptBox.Text.Trim(), attach = ExpenseAttachBox.Text.Trim();
        var changes = new List<object>();
        foreach (var old in QueryLocal("SELECT id FROM cache_expense_lines WHERE claim_id=$id AND deleted=0", ("$id", id)))
        {
            ExecLocal("UPDATE cache_expense_lines SET deleted=1 WHERE id=$id", ("$id", old["id"]));
            changes.Add(Chg("expense_lines", new() { ["id"] = (string)old["id"]! }, deleted: true));
        }
        ExecLocal("INSERT INTO cache_expense_claims(id,book_id,claim_no,claimant,claim_date,reason,dept,pay_method,pay_subject_code,pay_subject_name,total_amount,status,attachment_note,maker,voucher_id,voucher_no,approval_instance_id,reject_reason,version,deleted) VALUES($id,$b,$no,$cl,$d,$r,$dept,$pm,$pc,$pn,$ta,'draft',$at,$mk,'','','','',1,0) ON CONFLICT(id) DO UPDATE SET claim_no=$no,claimant=$cl,claim_date=$d,reason=$r,dept=$dept,pay_method=$pm,pay_subject_code=$pc,pay_subject_name=$pn,total_amount=$ta,status='draft',attachment_note=$at,maker=$mk,deleted=0",
            ("$id", id), ("$b", book), ("$no", no), ("$cl", claimant), ("$d", date), ("$r", reason), ("$dept", dept),
            ("$pm", payMethod), ("$pc", payCode), ("$pn", payName), ("$ta", total), ("$at", attach), ("$mk", _user));
        changes.Add(Chg("expense_claims", new()
        {
            ["id"] = id, ["book_id"] = book, ["claim_no"] = no, ["claimant"] = claimant, ["claim_date"] = date,
            ["reason"] = reason, ["dept"] = dept, ["pay_method"] = payMethod, ["pay_subject_code"] = payCode,
            ["pay_subject_name"] = payName, ["total_amount"] = InvNum(total), ["status"] = "draft",
            ["attachment_note"] = attach, ["maker"] = _user
        }));
        foreach (var l in _expenseDraftLines)
        {
            string lineId = Guid.NewGuid().ToString("N");
            ExecLocal("INSERT INTO cache_expense_lines(id,book_id,claim_id,subject_code,subject_name,amount,summary,version,deleted) VALUES($id,$b,$cid,$c,$n,$a,$s,1,0)",
                ("$id", lineId), ("$b", book), ("$cid", id), ("$c", l.code), ("$n", l.name), ("$a", l.amount), ("$s", l.summary));
            changes.Add(Chg("expense_lines", new()
            {
                ["id"] = lineId, ["book_id"] = book, ["claim_id"] = id, ["subject_code"] = l.code,
                ["subject_name"] = l.name, ["amount"] = InvNum(l.amount), ["summary"] = l.summary
            }));
        }
        QueueMany(changes);
        _selExpenseId = id;
        ExpenseNoBox.Text = no;
        ExpenseHint.Text = $"已保存草稿报销单 {no}（{claimant}，合计 {Money(total)} 元），正在同步到服务器。点「提交审批」进入审批流。";
        RefreshExpense(book);
        return id;
    }
    void OnExpenseSave(object sender, RoutedEventArgs e) => SaveExpenseDraft();
    void OnExpenseNew(object sender, RoutedEventArgs e)
    {
        _selExpenseId = "";
        ExpenseNoBox.Text = ""; ExpenseReasonBox.Text = ""; ExpenseAttachBox.Text = "";
        ExpenseDateBox.Text = DateTime.Now.ToString("yyyy-MM-dd");
        _expenseDraftLines.Clear();
        _eaRefreshing = true; ExpenseGrid.SelectedIndex = -1; _eaRefreshing = false;
        RefreshExpenseDraft();
        ExpenseHint.Text = "已新建空白报销单：填报销人/事由，逐行加入明细后保存草稿。";
        ExpenseReasonBox.Focus();
    }
    void LoadExpenseForm(string id)
    {
        var r = QueryLocal("SELECT * FROM cache_expense_claims WHERE id=$id AND deleted=0", ("$id", id));
        if (r.Count == 0) return;
        _selExpenseId = id;
        ExpenseNoBox.Text = (string?)r[0]["claim_no"] ?? "";
        ExpenseClaimantBox.Text = (string?)r[0]["claimant"] ?? "";
        ExpenseDateBox.Text = (string?)r[0]["claim_date"] ?? "";
        ExpenseReasonBox.Text = (string?)r[0]["reason"] ?? "";
        ExpenseDeptBox.Text = (string?)r[0]["dept"] ?? "";
        ExpensePayBox.SelectedIndex = (string?)r[0]["pay_method"] == "现金" ? 1 : (string?)r[0]["pay_method"] == "其他应付" ? 2 : 0;
        ExpenseAttachBox.Text = (string?)r[0]["attachment_note"] ?? "";
        _expenseDraftLines.Clear();
        foreach (var l in QueryLocal("SELECT * FROM cache_expense_lines WHERE claim_id=$id AND deleted=0 ORDER BY rowid", ("$id", id)))
            _expenseDraftLines.Add(((string?)l["subject_code"] ?? "", (string?)l["subject_name"] ?? "",
                Convert.ToDouble(l["amount"] ?? 0), (string?)l["summary"] ?? ""));
        RefreshExpenseDraft();
        string st = (string?)r[0]["status"] ?? "draft";
        ExpenseHint.Text = st == "rejected"
            ? $"报销单 {r[0]["claim_no"]} 已驳回，原因：{r[0]["reject_reason"]}。改好后保存草稿再重新提交审批。"
            : $"已选中报销单 {r[0]["claim_no"]}（{ExpenseStatusText(st)}，合计 {Money(r[0]["total_amount"])} 元{((string?)r[0]["voucher_no"] is { Length: > 0 } vn ? "，凭证 " + vn : "")}）。";
    }
    void OnExpenseSel(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _eaRefreshing) return;
        int sel = ExpenseGrid.SelectedIndex;
        if (sel >= 0 && sel < _expenseIds.Count) LoadExpenseForm(_expenseIds[sel]);
    }
    void OnExpenseDelete(object sender, RoutedEventArgs e)
    {
        if (_selExpenseId == "") { MessageBox.Show("请先在报销单列表选中要删除的报销单"); return; }
        if (!Can("expense", "delete")) { MessageBox.Show("无费用报销删除权限（需管理员授权）"); return; }
        var r = QueryLocal("SELECT claim_no, status FROM cache_expense_claims WHERE id=$id AND deleted=0", ("$id", _selExpenseId));
        if (r.Count == 0) return;
        if ((string?)r[0]["status"] is "pending" or "approved" or "vouchered")
        { MessageBox.Show($"状态为「{ExpenseStatusText((string?)r[0]["status"] ?? "")}」的报销单不能删除。", "删除报销单"); return; }
        if (MessageBox.Show($"确定删除报销单 {r[0]["claim_no"]} 及其明细？删除将同步到服务器。", "删除报销单", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        var changes = new List<object>();
        foreach (var l in QueryLocal("SELECT id FROM cache_expense_lines WHERE claim_id=$id AND deleted=0", ("$id", _selExpenseId)))
        {
            ExecLocal("UPDATE cache_expense_lines SET deleted=1 WHERE id=$id", ("$id", l["id"]));
            changes.Add(Chg("expense_lines", new() { ["id"] = (string)l["id"]! }, deleted: true));
        }
        ExecLocal("UPDATE cache_expense_claims SET deleted=1 WHERE id=$id", ("$id", _selExpenseId));
        changes.Add(Chg("expense_claims", new() { ["id"] = _selExpenseId }, deleted: true));
        QueueMany(changes);
        _selExpenseId = ""; _expenseDraftLines.Clear();
        ExpenseHint.Text = "已删除选中报销单，正在同步到服务器。";
        RefreshExpense(CurBook());
    }
    async void OnExpenseSubmit(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("提交审批需联网登录服务器（审批引擎在服务器）"); return; }
        string id = SaveExpenseDraft();
        if (id == "") return;
        await SyncAsync();
        var doc = await ApiPost("/api/approval/submit", new Dictionary<string, string> { ["biz_type"] = "expense", ["biz_id"] = id });
        if (doc == null) return;
        await SyncAsync();
        bool auto = doc.Value.TryGetProperty("auto_approved", out var av) && av.ValueKind == JsonValueKind.True;
        ExpenseHint.Text = auto
            ? "已提交：未设置审批流或金额未达任何审批级阈值，系统自动通过并留痕。现在可点「生成凭证」。"
            : $"已提交审批（{doc.Value.GetProperty("total_steps").GetInt32()} 级：{doc.Value.GetProperty("chain").GetString()}），当前待 {doc.Value.GetProperty("current_label").GetString()} {doc.Value.GetProperty("current_approver").GetString()} 审批。";
        RefreshExpenseApproval(CurBook());
    }
    async void OnExpenseVoucher(object sender, RoutedEventArgs e)
    {
        if (_selExpenseId == "") { MessageBox.Show("请先在报销单列表选中已通过的报销单"); return; }
        var r = QueryLocal("SELECT claim_no, status, total_amount FROM cache_expense_claims WHERE id=$id AND deleted=0", ("$id", _selExpenseId));
        if (r.Count == 0) return;
        if ((string?)r[0]["status"] != "approved")
        { MessageBox.Show($"只有审批通过的报销单才能生成凭证（当前「{ExpenseStatusText((string?)r[0]["status"] ?? "")}」）。", "生成凭证"); return; }
        if (MessageBox.Show($"为报销单 {r[0]["claim_no"]} 生成凭证？借各费用科目合计 {Money(r[0]["total_amount"])} 元，贷付款科目同额（{(ExpenseVoucherAuditedCheck.IsChecked == true ? "已审核" : "草稿")}）。", "生成凭证", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await SyncAsync();
        var doc = await ApiPost("/api/expense/voucher", new Dictionary<string, string>
        { ["id"] = _selExpenseId, ["audited"] = ExpenseVoucherAuditedCheck.IsChecked == true ? "1" : "0" });
        if (doc == null) return;
        await SyncAsync();
        ExpenseHint.Text = $"已生成凭证 {doc.Value.GetProperty("voucher_no").GetString()}：借费用 {Money(doc.Value.GetProperty("total").GetDouble())} 元，贷 {doc.Value.GetProperty("pay_subject_code").GetString()} {doc.Value.GetProperty("pay_subject_name").GetString()}，借贷平衡。可在「凭证」页查看。";
        RefreshExpenseApproval(CurBook());
    }
    void OnExpensePrint(object sender, RoutedEventArgs e)
    {
        if (_selExpenseId == "") { MessageBox.Show("请先在报销单列表选中要打印的报销单"); return; }
        var r = QueryLocal("SELECT * FROM cache_expense_claims WHERE id=$id AND deleted=0", ("$id", _selExpenseId));
        if (r.Count == 0) return;
        var c = r[0];
        var rows = new List<string[]>
        {
            new[] { "报销人", (string?)c["claimant"] ?? "", "" },
            new[] { "报销日期", (string?)c["claim_date"] ?? "", "" },
            new[] { "事由", (string?)c["reason"] ?? "", "" },
            new[] { "部门", (string?)c["dept"] ?? "", "" },
            new[] { "付款方式", $"{c["pay_method"]}（贷 {c["pay_subject_code"]} {c["pay_subject_name"]}）", "" },
            new[] { "附件说明", (string?)c["attachment_note"] ?? "", "" },
        };
        foreach (var l in QueryLocal("SELECT * FROM cache_expense_lines WHERE claim_id=$id AND deleted=0 ORDER BY rowid", ("$id", _selExpenseId)))
            rows.Add(new[] { $"{l["subject_code"]} {l["subject_name"]}", (string?)l["summary"] ?? "", Money(l["amount"]) });
        rows.Add(new[] { "合计", ExpenseStatusText((string?)c["status"] ?? "draft") + ((string?)c["voucher_no"] is { Length: > 0 } vn ? "，凭证 " + vn : ""), Money(c["total_amount"]) });
        foreach (var rec in QueryLocal("SELECT * FROM cache_approval_records WHERE biz_id=$z AND deleted=0 ORDER BY acted_at, version", ("$z", _selExpenseId)))
            rows.Add(new[] { "审批记录", $"{rec["acted_at"]} {rec["approver"]} {ApprovalActionText((string?)rec["action"] ?? "")} {rec["comment"]}", "" });
        PrintTablePaged($"费用报销单 {c["claim_no"]}", new[] { "项目/科目", "说明", "金额" }, rows, CurBookName(), (string?)c["claim_date"] ?? "");
    }
    void OnExpenseExport(object sender, RoutedEventArgs e)
    {
        var (headers, rows, _) = BuildExpenseRows(CurBook());
        if (rows.Count == 0) { MessageBox.Show("当前账套暂无报销单可导出，先填报报销单。"); return; }
        ExportCsv("费用报销列表", headers, rows);
    }
    async void OnSubmitVoucherApproval(object sender, RoutedEventArgs e)
    {
        int sel = VouchersGrid.SelectedIndex;
        if (sel < 0 || sel >= _voucherIds.Count) { MessageBox.Show("请先在凭证列表选中要提交审批的草稿凭证"); return; }
        if (string.IsNullOrEmpty(_token)) { MessageBox.Show("提交审批需联网登录服务器（审批引擎在服务器）"); return; }
        string vid = _voucherIds[sel];
        var r = QueryLocal("SELECT vno, status, COALESCE(approval_status,'') AS approval_status FROM cache_vouchers WHERE id=$id AND deleted=0", ("$id", vid));
        if (r.Count == 0) return;
        if ((string?)r[0]["status"] == "audited") { MessageBox.Show($"凭证 {r[0]["vno"]} 已审核，无需提交审批。"); return; }
        if ((string?)r[0]["approval_status"] == "pending") { MessageBox.Show($"凭证 {r[0]["vno"]} 已在审批中，请在「审批中心」处理。"); return; }
        if (MessageBox.Show($"把凭证 {r[0]["vno"]} 提交多级审批？逐级通过后自动审核，驳回退回修改。审批链在「审批中心」设置。", "凭证提交审批", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await SyncAsync();
        var doc = await ApiPost("/api/approval/submit", new Dictionary<string, string> { ["biz_type"] = "voucher", ["biz_id"] = vid });
        if (doc == null) return;
        await SyncAsync();
        bool auto = doc.Value.TryGetProperty("auto_approved", out var av) && av.ValueKind == JsonValueKind.True;
        MessageBox.Show(auto
            ? $"凭证 {r[0]["vno"]} 已提交：未设置审批流或金额未达阈值，自动通过并已审核（留痕）。"
            : $"凭证 {r[0]["vno"]} 已提交审批（{doc.Value.GetProperty("total_steps").GetInt32()} 级：{doc.Value.GetProperty("chain").GetString()}），当前待 {doc.Value.GetProperty("current_label").GetString()} {doc.Value.GetProperty("current_approver").GetString()} 审批。", "凭证提交审批");
        RefreshGrids();
    }
    void RefreshApproval(string cur)
    {
        // 审批人下拉（员工号 姓名）
        string keepUser = ApprovalStepUserBox.Text;
        ApprovalStepUserBox.Items.Clear();
        foreach (var d in QueryLocal("SELECT username, name FROM cache_users WHERE deleted=0 AND enabled=1 ORDER BY username"))
            ApprovalStepUserBox.Items.Add($"{d["username"]} {d["name"]}");
        ApprovalStepUserBox.Text = keepUser;
        var (headers, rows, ids, bizIds, mineCount) = BuildApprovalRows(cur);
        _approvalIds = ids; _approvalBizIds = bizIds;
        _eaRefreshing = true;
        ApprovalGrid.ItemsSource = rows.Select(r => new
        {
            类型 = r[0], 单据 = r[1], 金额 = r[2], 提交人 = r[3], 提交时间 = r[4],
            进度 = r[5], 当前审批人 = r[6], 审批链 = r[7], 关系 = r[8]
        }).ToList();
        int selIdx = _selApprovalId == "" ? -1 : ids.IndexOf(_selApprovalId);
        ApprovalGrid.SelectedIndex = selIdx;
        _eaRefreshing = false;
        ApprovalTitle.Text = $"待我审批（{CurBookName()} · 待我处理 {mineCount} 条 · 列表共 {rows.Count} 条含我提交的{(_isAdmin ? "，管理员可见全部" : "")}）";
        RefreshApprovalHome(cur, mineCount);
        RefreshApprovalRecords(cur);
        string flowKey = cur + "|" + ApprovalBizType();
        if (_approvalFlowLoadedKey != flowKey) LoadApprovalFlow(cur);
        RefreshApprovalSteps();
    }
    string ApprovalBizType() => ComboText(ApprovalBizBox) == "凭证" ? "voucher" : "expense";
    (string[] headers, List<string[]> rows, List<string> ids, List<string> bizIds, int mine) BuildApprovalRows(string cur)
    {
        string[] headers = { "类型", "单据", "金额", "提交人", "提交时间", "进度", "当前审批人", "审批链", "关系" };
        var rows = new List<string[]>(); var ids = new List<string>(); var bizIds = new List<string>(); int mine = 0;
        if (cur == "") return (headers, rows, ids, bizIds, mine);
        foreach (var inst in QueryLocal("SELECT * FROM cache_approval_instances WHERE book_id=$b AND status='pending' AND deleted=0 ORDER BY submitted_at", ("$b", cur)))
        {
            var steps = ParseStepsClient((string?)inst["steps_json"] ?? "[]");
            int step = (int)Convert.ToInt64(inst["current_step"] ?? 0L);
            string approver = step >= 0 && step < steps.Count ? steps[step].approver : "";
            string label = step >= 0 && step < steps.Count ? steps[step].label : "";
            bool isMine = string.Equals(approver, _user, StringComparison.OrdinalIgnoreCase);
            bool isSubmitter = string.Equals((string?)inst["submitter"], _user, StringComparison.OrdinalIgnoreCase);
            if (isMine) mine++;
            if (!isMine && !isSubmitter && !_isAdmin) continue;
            ids.Add((string)inst["id"]!); bizIds.Add((string?)inst["biz_id"] ?? "");
            rows.Add(new[]
            {
                (string?)inst["biz_type"] == "expense" ? "费用报销" : "凭证",
                (string?)inst["title"] ?? "", Money(inst["amount"]), (string?)inst["submitter"] ?? "",
                (string?)inst["submitted_at"] ?? "", $"第{step + 1}/{steps.Count}级",
                (label == "" ? "" : label + " ") + approver,
                string.Join(" → ", steps.Select(x => (x.label == "" ? "" : x.label + " ") + x.approver + (x.min > 0 ? $"（≥{Money(x.min)}）" : ""))),
                isMine ? "待我审批" : isSubmitter ? "我提交的" : "管理员查看"
            });
        }
        return (headers, rows, ids, bizIds, mine);
    }
    void RefreshApprovalHome(string cur, int? mineCount = null)
    {
        if (HomeApprovalHint == null) return;
        var (_, rows, _, _, mine) = BuildApprovalRows(cur);
        mineCount ??= mine;
        if (mineCount == 0)
        {
            HomeApprovalHint.Text = "暂无待我审批的单据。报销单/凭证提交审批后，当前级审批人登录即可在这里看到提醒。";
            return;
        }
        var parts = rows.Where(r => r[8] == "待我审批").Take(5)
            .Select(r => $"{r[0]}「{r[1]}」{r[2]} 元（{r[5]}，提交人 {r[3]}）").ToList();
        HomeApprovalHint.Text = $"⚠ 待我审批 {mineCount} 条：" + string.Join("；", parts) +
            (mineCount > 5 ? $"；另有 {mineCount - 5} 条" : "") + "。点「去审批中心处理」。";
    }
    (string[] headers, List<string[]> rows) BuildApprovalRecordRows(string cur)
    {
        string[] headers = { "时间", "类型", "单据", "级次", "审批人/操作人", "动作", "意见/原因" };
        var rows = new List<string[]>();
        if (cur == "") return (headers, rows);
        string sql = _selApprovalId != ""
            ? "SELECT r.*, i.title FROM cache_approval_records r LEFT JOIN cache_approval_instances i ON i.id=r.instance_id WHERE r.deleted=0 AND r.instance_id=$k ORDER BY r.acted_at, r.version"
            : "SELECT r.*, i.title FROM cache_approval_records r LEFT JOIN cache_approval_instances i ON i.id=r.instance_id WHERE r.deleted=0 AND r.book_id=$k ORDER BY r.acted_at DESC, r.version DESC LIMIT 100";
        foreach (var rec in QueryLocal(sql, ("$k", _selApprovalId != "" ? _selApprovalId : cur)))
            rows.Add(new[]
            {
                (string?)rec["acted_at"] ?? "",
                (string?)rec["biz_type"] == "expense" ? "费用报销" : "凭证",
                (string?)rec["title"] ?? (string?)rec["biz_id"] ?? "",
                ((string?)rec["step_label"] is { Length: > 0 } sl ? sl + " " : "") + "第" + (Convert.ToInt64(rec["step_index"] ?? 0L) + 1) + "级",
                (string?)rec["approver"] ?? "", ApprovalActionText((string?)rec["action"] ?? ""),
                (string?)rec["comment"] ?? ""
            });
        return (headers, rows);
    }
    void RefreshApprovalRecords(string cur)
    {
        if (ApprovalRecordGrid == null) return;
        var (_, rows) = BuildApprovalRecordRows(cur);
        ApprovalRecordGrid.ItemsSource = rows.Select(r => new
        {
            时间 = r[0], 类型 = r[1], 单据 = r[2], 级次 = r[3], 操作人 = r[4], 动作 = r[5], 意见原因 = r[6]
        }).ToList();
        ApprovalRecordTitle.Text = _selApprovalId != "" ? "审批记录（选中单据，留痕）" : "审批记录（当前账套最近100条，留痕）";
    }
    void OnApprovalSel(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _eaRefreshing) return;
        int sel = ApprovalGrid.SelectedIndex;
        _selApprovalId = sel >= 0 && sel < _approvalIds.Count ? _approvalIds[sel] : "";
        RefreshApprovalRecords(CurBook());
    }
    async void ActApproval(string action)
    {
        if (_selApprovalId == "") { MessageBox.Show("请先在待办列表选中要处理的单据"); return; }
        string comment = ApprovalCommentBox.Text.Trim();
        if (action == "reject" && comment == "") { MessageBox.Show("驳回必须填写驳回原因（单据将退回提交人修改）", "审批驳回"); ApprovalCommentBox.Focus(); return; }
        if (action == "cancel" && MessageBox.Show("撤回该单据的审批？单据退回草稿，可修改后重新提交。", "撤回审批", MessageBoxButton.YesNo) != MessageBoxResult.Yes) return;
        await SyncAsync();
        var doc = await ApiPost("/api/approval/act", new Dictionary<string, string>
        { ["instance_id"] = _selApprovalId, ["action"] = action, ["comment"] = comment });
        if (doc == null) return;
        await SyncAsync();
        ApprovalCommentBox.Text = "";
        bool finished = doc.Value.TryGetProperty("finished", out var fv) && fv.ValueKind == JsonValueKind.True;
        string status = doc.Value.TryGetProperty("status", out var sv) ? sv.GetString() ?? "" : "";
        ApprovalHint.Text = action == "cancel" ? "已撤回审批，单据退回草稿。"
            : action == "reject" ? "已驳回，单据退回提交人修改（原因已留痕）。"
            : finished ? "审批全部通过：" + (status == "approved" ? "报销单可生成凭证 / 凭证已自动审核。" : status)
            : $"本级已通过，进入第 {doc.Value.GetProperty("step").GetInt32() + 1}/{doc.Value.GetProperty("total_steps").GetInt32()} 级，待 {doc.Value.GetProperty("current_label").GetString()} {doc.Value.GetProperty("current_approver").GetString()} 审批。";
        _selApprovalId = "";
        RefreshGrids();
    }
    void OnApprovalApprove(object sender, RoutedEventArgs e) => ActApproval("approve");
    void OnApprovalReject(object sender, RoutedEventArgs e) => ActApproval("reject");
    void OnApprovalCancel(object sender, RoutedEventArgs e) => ActApproval("cancel");
    async void OnApprovalRefresh(object sender, RoutedEventArgs e)
    {
        await SyncAsync();
        RefreshApproval(CurBook());
        ApprovalHint.Text = "待办已刷新（已同步服务器）。";
    }
    void OnApprovalRecordExport(object sender, RoutedEventArgs e)
    {
        var (headers, rows) = BuildApprovalRecordRows(CurBook());
        if (rows.Count == 0) { MessageBox.Show("暂无审批记录可导出。"); return; }
        ExportCsv("审批记录", headers, rows);
    }
    void OnApprovalRecordPrint(object sender, RoutedEventArgs e)
    {
        var (headers, rows) = BuildApprovalRecordRows(CurBook());
        if (rows.Count == 0) { MessageBox.Show("暂无审批记录可打印。"); return; }
        PrintTablePaged("审批记录", headers, rows, CurBookName(), DateTime.Now.ToString("yyyy-MM-dd"));
    }
    void RefreshApprovalSteps()
    {
        if (ApprovalStepGrid == null) return;
        ApprovalStepGrid.ItemsSource = _approvalStepDraft.Select((x, i) => new
        {
            级次 = i + 1, 名称 = x.label, 审批人 = x.approver + (x.name == "" ? "" : " " + x.name),
            金额阈值 = x.min <= 0 ? "全部金额" : "≥ " + Money(x.min) + " 元"
        }).ToList();
    }
    void LoadApprovalFlow(string cur)
    {
        _approvalFlowLoadedKey = cur + "|" + ApprovalBizType();
        _approvalStepDraft.Clear();
        var flow = cur == "" ? new List<Dictionary<string, object?>>()
            : QueryLocal("SELECT * FROM cache_approval_flows WHERE book_id=$b AND biz_type=$bt AND deleted=0 ORDER BY version DESC LIMIT 1",
                ("$b", cur), ("$bt", ApprovalBizType()));
        if (flow.Count == 0)
        {
            ApprovalFlowNameBox.Text = ApprovalBizType() == "expense" ? "报销审批流" : "凭证审批流";
            ApprovalFlowEnabledCheck.IsChecked = true;
            RefreshApprovalSteps();
            return;
        }
        ApprovalFlowNameBox.Text = (string?)flow[0]["name"] ?? "";
        ApprovalFlowEnabledCheck.IsChecked = Convert.ToInt64(flow[0]["enabled"] ?? 1L) == 1;
        _approvalStepDraft.AddRange(ParseStepsClient((string?)flow[0]["steps_json"] ?? "[]"));
        RefreshApprovalSteps();
    }
    void OnApprovalFlowLoad(object sender, RoutedEventArgs e)
    {
        LoadApprovalFlow(CurBook());
        ApprovalHint.Text = _approvalStepDraft.Count == 0
            ? $"当前账套「{ComboText(ApprovalBizBox)}」尚未设置审批流：逐级加入审批人后点「保存审批流」。未设置时提交自动通过并留痕。"
            : $"已载入「{ComboText(ApprovalBizBox)}」审批流：{string.Join(" → ", _approvalStepDraft.Select(x => x.label + " " + x.approver))}。";
    }
    void OnApprovalBizChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready) return;
        LoadApprovalFlow(CurBook());
    }
    void OnApprovalStepAdd(object sender, RoutedEventArgs e)
    {
        if (!_isAdmin && !Can("approval", "edit") && !Can("approval", "add"))
        { MessageBox.Show("审批流设置仅管理员或有审批编辑权限者可改"); return; }
        string label = ComboText(ApprovalStepLabelBox).Trim();
        if (label == "") label = "审批";
        string approver = ApprovalStepUserBox.Text.Trim().Split(' ')[0].Trim();
        if (approver == "") { MessageBox.Show("请选择审批人（员工号）", "审批流设置"); return; }
        var user = QueryLocal("SELECT username, name FROM cache_users WHERE lower(username)=lower($u) AND deleted=0 AND enabled=1", ("$u", approver));
        if (user.Count == 0) { MessageBox.Show($"审批人 {approver} 不是启用的员工账号，请从下拉选择已有员工（先在「员工」页建号）", "审批流设置"); return; }
        if (!double.TryParse(ApprovalStepMinBox.Text.Trim(), out var min) || min < 0)
        { MessageBox.Show("金额阈值不正确（须为不小于0的数字，0=全部金额都审本级）", "审批流设置"); return; }
        _approvalStepDraft.Add(((string)user[0]["username"]!, (string?)user[0]["name"] ?? "", label, Math.Round(min, 2)));
        RefreshApprovalSteps();
        ApprovalHint.Text = $"已加入第 {_approvalStepDraft.Count} 级：{label} {user[0]["username"]}（{(min <= 0 ? "全部金额" : "金额≥" + Money(min) + "元")}）。全部加完点「保存审批流」。";
    }
    void OnApprovalStepRemove(object sender, RoutedEventArgs e)
    {
        int sel = ApprovalStepGrid.SelectedIndex;
        if (sel < 0 || sel >= _approvalStepDraft.Count) { MessageBox.Show("请先在审批链表格选中要删除的级"); return; }
        _approvalStepDraft.RemoveAt(sel);
        RefreshApprovalSteps();
    }
    void OnApprovalFlowSave(object sender, RoutedEventArgs e)
    {
        string book = CurBook(); if (book == "") { MessageBox.Show("请先新建/选择账套"); return; }
        if (!_isAdmin && !Can("approval", "edit") && !Can("approval", "add"))
        { MessageBox.Show("审批流设置仅管理员或有审批编辑权限者可改"); return; }
        string bizType = ApprovalBizType();
        bool enabled = ApprovalFlowEnabledCheck.IsChecked == true;
        if (enabled && _approvalStepDraft.Count == 0)
        { MessageBox.Show("审批链为空：请先逐级加入审批人（如主管→财务→老板），或取消勾选「启用」保存为停用。", "审批流设置"); return; }
        var exist = QueryLocal("SELECT id FROM cache_approval_flows WHERE book_id=$b AND biz_type=$bt AND deleted=0 ORDER BY version DESC LIMIT 1",
            ("$b", book), ("$bt", bizType));
        string id = exist.Count > 0 ? (string)exist[0]["id"]! : Guid.NewGuid().ToString("N");
        string name = ApprovalFlowNameBox.Text.Trim();
        if (name == "") name = bizType == "expense" ? "报销审批流" : "凭证审批流";
        string stepsJson = StepsJsonClient(_approvalStepDraft);
        ExecLocal("INSERT INTO cache_approval_flows(id,book_id,biz_type,name,steps_json,enabled,maker,version,deleted) VALUES($id,$b,$bt,$n,$sj,$en,$mk,1,0) ON CONFLICT(id) DO UPDATE SET name=$n,steps_json=$sj,enabled=$en,maker=$mk,deleted=0",
            ("$id", id), ("$b", book), ("$bt", bizType), ("$n", name), ("$sj", stepsJson), ("$en", enabled ? 1 : 0), ("$mk", _user));
        QueueChange("approval_flows", new()
        {
            ["id"] = id, ["book_id"] = book, ["biz_type"] = bizType, ["name"] = name,
            ["steps_json"] = stepsJson, ["enabled"] = enabled ? "1" : "0", ["maker"] = _user
        });
        _approvalFlowLoadedKey = book + "|" + bizType;
        ApprovalHint.Text = enabled
            ? $"已保存「{ComboText(ApprovalBizBox)}」审批流：{string.Join(" → ", _approvalStepDraft.Select(x => x.label + " " + x.approver + (x.min > 0 ? "（≥" + Money(x.min) + "）" : "")))}，正在同步到服务器。"
            : $"已停用「{ComboText(ApprovalBizBox)}」审批流，提交将自动通过并留痕。";
    }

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
            case "stock": if (_stockDraftLines.Count > 0) OnStockSaveDoc(this, none); else OnStockAddLine(this, none); return true;
            case "payroll": OnNewPayroll(this, none); return true;
            case "assets": OnSaveAsset(this, none); return true;
            case "cashier": OnAddStatement(this, none); return true;
            case "aux": OnSaveAuxItem(this, none); return true;
            case "tax": OnTaxQuery(this, none); return true;
            case "budget": OnBudgetSave(this, none); return true;
            case "contract": OnContractSave(this, none); return true;
            case "expense": OnExpenseSave(this, none); return true;
            case "approval": OnApprovalFlowSave(this, none); return true;
            default: return false;
        }
    }

    // Ctrl+N：新建（清空当前页录入框并聚焦首字段；账套页取消编辑回到新建）
    bool ShortcutNew()
    {
        switch (_curPage)
        {
            case "voucher":
                VSummaryBox.Text = ""; VDebitBox.Text = ""; VCreditBox.Text = ""; VAmountBox.Text = ""; VDebitQtyBox.Text = ""; VCreditQtyBox.Text = ""; VDebitAuxBox.Text = ""; VCreditAuxBox.Text = "";
                ShowPage("voucher"); VSummaryBox.Focus(); return true;
            case "bookset":
                OnCancelEditBook(this, new RoutedEventArgs()); BookNameBox.Focus(); return true;
            case "subject": case "invoice": case "users": case "arap": case "stock": case "payroll": case "assets": case "cashier": case "aux": case "budget": case "contract": case "expense": case "approval":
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
            case "ledger": OnExportLedgerCsv(this, none); return true;
            case "report": OnExportBsExcel(this, none); return true;
            case "invoice": OnExportInvoices(this, none); return true;
            case "users": OnExportUsers(this, none); return true;
            case "bookset": OnExportBookJson(this, none); return true;
            case "assets": OnExportAssets(this, none); return true;
            case "cashier": OnExportRecon(this, none); return true;
            case "aux": OnExportAuxBalance(this, none); return true;
            case "tax": OnTaxExportCsv(this, none); return true;
            case "arap": OnAgingExportCsv(this, none); return true;
            case "stock": OnStockExportBalance(this, none); return true;
            case "payroll": OnPayBankExport(this, none); return true;
            case "budget": OnBudgetExport(this, none); return true;
            case "contract": OnContractExport(this, none); return true;
            case "expense": OnExpenseExport(this, none); return true;
            case "approval": OnApprovalRecordExport(this, none); return true;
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
            case "ledger": OnPrintLedger(this, none); return true;
            case "bookset": PrintGrid(BooksGrid, "账套列表"); return true;
            case "invoice": PrintGrid(InvGrid, "发票台账"); return true;
            case "subject": PrintGrid(SubjectsGrid, "科目表"); return true;
            case "users": PrintGrid(UsersGrid, "员工列表"); return true;
            case "logs": PrintGrid(LogsGrid, "操作日志"); return true;
            case "arap": PrintGrid(ArapGrid, "应收应付"); return true;
            case "stock": OnStockPrintBalance(this, none); return true;
            case "payroll": OnPaySlipsPrint(this, none); return true;
            case "chat": PrintGrid(ChatFilesGrid, "聊天文件列表"); return true;
            case "assets": PrintGrid(AssetsGrid, "固定资产清单"); return true;
            case "cashier": PrintGrid(JournalGrid, "日记账 " + _curMonth); return true;
            case "aux": PrintGrid(AuxBalanceGrid, "辅助余额表"); return true;
            case "tax": OnTaxPrint(this, none); return true;
            case "budget": OnBudgetPrint(this, none); return true;
            case "contract": OnContractPrint(this, none); return true;
            case "expense": OnExpensePrint(this, none); return true;
            case "approval": OnApprovalRecordPrint(this, none); return true;
            default: return false;
        }
    }

    void PrintGrid(DataGrid grid, string title)
    {
        var items = grid.ItemsSource as System.Collections.IEnumerable;
        var rows = new List<object>();
        if (items != null) foreach (var it in items) if (it != null) rows.Add(it);
        if (rows.Count == 0) { MessageBox.Show("当前表格无数据可打印。"); return; }
        // DataTable 视图（账簿页）按列名/单元格取数；匿名对象按属性取数
        if (rows[0] is DataRowView)
        {
            var dv = (DataView)grid.ItemsSource!;
            var headers = dv.Table!.Columns.Cast<DataColumn>().Select(c => c.ColumnName.TrimEnd()).ToArray();
            var cells = rows.Cast<DataRowView>().Select(r => headers.Select((_, i) => r[i]?.ToString() ?? "").ToArray()).ToList();
            PrintTablePaged(title, headers, cells, CurBookName(), _curMonth);
            return;
        }
        var props = rows[0].GetType().GetProperties();
        PrintTablePaged(title, props.Select(p => p.Name).ToArray(),
            rows.Select(r => props.Select(p => p.GetValue(r)?.ToString() ?? "").ToArray()).ToList(), CurBookName(), _curMonth);
    }

    // 通用表格分页打印：每页页眉（标题/账套/期间/打印日期）+ 重复表头 + 页脚页码（第几页/共几页）
    void PrintTablePaged(string title, string[] headers, List<string[]> rows, string bookName, string period)
    {
        if (headers.Length == 0 || rows.Count == 0) { MessageBox.Show("当前表格无数据可打印。"); return; }
        var dlg = new PrintDialog();
        if (dlg.ShowDialog() != true) return;
        double pageW = dlg.PrintableAreaWidth, pageH = dlg.PrintableAreaHeight;
        const double margin = 40;
        double contentW = Math.Max(200, pageW - margin * 2);
        double fontSize = headers.Length > 12 ? 9 : headers.Length > 9 ? 10 : 11;
        // 列宽按表头与内容长度加权分配（长文本列更宽，金额列够用即可）
        var weights = headers.Select((h, i) =>
        {
            int maxLen = h.Length;
            foreach (var r in rows.Take(200)) if (i < r.Length) maxLen = Math.Max(maxLen, Math.Min((r[i] ?? "").Length, 30));
            return Math.Max(4, maxLen);
        }).ToArray();
        double totalWeight = weights.Sum();
        var colW = weights.Select(w => Math.Max(36, contentW * w / totalWeight)).ToArray();
        double scale = contentW / colW.Sum();
        for (int i = 0; i < colW.Length; i++) colW[i] *= scale;

        Grid MakeRow(string[] cells, bool bold, bool shade)
        {
            var g = new Grid();
            foreach (var w in colW) g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(w) });
            for (int i = 0; i < headers.Length; i++)
            {
                var tb = new TextBlock
                {
                    Text = i < cells.Length ? cells[i] ?? "" : "", FontSize = fontSize, TextWrapping = TextWrapping.Wrap,
                    FontWeight = bold ? FontWeights.Bold : FontWeights.Normal, Margin = new Thickness(4, 2, 4, 2)
                };
                var border = new Border
                {
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xCB, 0xD5, 0xE1)), BorderThickness = new Thickness(0.5),
                    Background = shade ? new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9)) : Brushes.White, Child = tb
                };
                Grid.SetColumn(border, i);
                g.Children.Add(border);
            }
            return g;
        }
        double MeasureH(UIElement el)
        {
            el.Measure(new Size(contentW, double.PositiveInfinity));
            return el.DesiredSize.Height;
        }
        // 分页：页眉+表头每页重复，数据行按实际高度装页
        var headerRow = MakeRow(headers, true, true);
        double headerH = MeasureH(headerRow);
        double titleH = 64, footerH = 28;
        double availH = pageH - margin * 2 - titleH - headerH - footerH;
        if (availH < 60) availH = 60;
        var pages = new List<List<string[]>>();
        var curPage = new List<string[]>();
        double used = 0;
        foreach (var r in rows)
        {
            double h = MeasureH(MakeRow(r, false, false));
            if (curPage.Count > 0 && used + h > availH) { pages.Add(curPage); curPage = new List<string[]>(); used = 0; }
            curPage.Add(r); used += h;
        }
        if (curPage.Count > 0 || pages.Count == 0) pages.Add(curPage);

        var doc = new System.Windows.Documents.FixedDocument();
        doc.DocumentPaginator.PageSize = new Size(pageW, pageH);
        for (int pi = 0; pi < pages.Count; pi++)
        {
            var page = new System.Windows.Documents.FixedPage { Width = pageW, Height = pageH };
            var root = new Grid { Width = pageW, Height = pageH };
            var panel = new StackPanel { Margin = new Thickness(margin, margin, margin, margin + footerH) };
            panel.Children.Add(new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.Bold, TextWrapping = TextWrapping.Wrap });
            panel.Children.Add(new TextBlock
            {
                Text = $"账套：{(bookName == "" ? "（未选账套）" : bookName)}　期间：{period}　打印日期：{DateTime.Now:yyyy-MM-dd HH:mm}",
                FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)), Margin = new Thickness(0, 4, 0, 10), TextWrapping = TextWrapping.Wrap
            });
            panel.Children.Add(MakeRow(headers, true, true));
            foreach (var r in pages[pi]) panel.Children.Add(MakeRow(r, false, false));
            root.Children.Add(panel);
            var footer = new TextBlock
            {
                Text = $"第 {pi + 1} 页 / 共 {pages.Count} 页", FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, margin - 8)
            };
            root.Children.Add(footer);
            page.Children.Add(root);
            var content = new System.Windows.Documents.PageContent();
            ((System.Windows.Markup.IAddChild)content).AddChild(page);
            doc.Pages.Add(content);
        }
        dlg.PrintDocument(doc.DocumentPaginator, title);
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
        ["payroll"] = "工资", ["tax"] = "税务", ["assets"] = "固定资产", ["cashier"] = "出纳管理", ["aux"] = "辅助核算", ["budget"] = "预算管理", ["contract"] = "合同管理", ["expense"] = "费用报销", ["approval"] = "审批中心", ["nav"] = "导航栏", ["login"] = "登录页", ["top"] = "顶部栏"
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
            "2026-01-05,记,1,收到货款,5001,,10000,\r\n" +
            "2026-01-08,记,2,支付房租,5602,3000,,销售部\r\n" +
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
            "房租=5602\n工资=2211\n货款=5001\n手续费=5603\n利息=5603\n税=2221";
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
