using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace XiazhangPro.Client;

// 数据接口解析库（纯逻辑，不依赖 WPF/Office）：
// Excel(.xlsx OpenXML 自解析)/CSV/TSV 表格、电子发票 OFD(zip+XML)/XML(数电票)/PDF 文本尽力提取。
public static class DataImport
{
    static DataImport() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); // 银行 GBK 编码 CSV
    // ---------- 通用 ----------
    public static string NormalizeDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        s = s.Trim().Trim('"');
        // Excel 日期序列号（如 46027 = 2026-01-05）
        if (double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var serial) && serial > 20000 && serial < 80000 && !s.Contains('-') && !s.Contains('/'))
            return DateTime.FromOADate(serial).ToString("yyyy-MM-dd");
        s = s.Replace("年", "-").Replace("月", "-").Replace("日", "").Replace("/", "-").Replace(".", "-");
        var m = Regex.Match(s, @"(\d{4})-(\d{1,2})-(\d{1,2})");
        if (m.Success && DateTime.TryParse($"{m.Groups[1].Value}-{int.Parse(m.Groups[2].Value):00}-{int.Parse(m.Groups[3].Value):00}", out var d))
            return d.ToString("yyyy-MM-dd");
        m = Regex.Match(s, @"^(\d{4})(\d{2})(\d{2})$");
        if (m.Success && DateTime.TryParse($"{m.Groups[1].Value}-{m.Groups[2].Value}-{m.Groups[3].Value}", out d))
            return d.ToString("yyyy-MM-dd");
        return "";
    }
    public static double ParseAmount(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return 0;
        s = s.Trim().Replace(",", "").Replace("¥", "").Replace("￥", "").Replace("元", "").Trim();
        bool neg = s.StartsWith("(") && s.EndsWith(")");
        if (neg) s = s[1..^1];
        return double.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? (neg ? -v : v) : 0;
    }
    static string ReadTextSmart(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF) return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch { return Encoding.GetEncoding("GB18030").GetString(bytes); } // 银行 CSV 常见 GBK
    }

    // ---------- 表格：xlsx / csv / tsv ----------
    public static List<string[]> ReadTable(string path)
    {
        var bytes = File.ReadAllBytes(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".xlsx" || (bytes.Length > 2 && bytes[0] == 'P' && bytes[1] == 'K'))
            return ParseXlsx(bytes);
        return ParseDelimited(ReadTextSmart(bytes));
    }
    public static List<string[]> ParseDelimited(string text)
    {
        var rows = new List<string[]>();
        var lines = text.Replace("\r\n", "\n").Replace("\r", "\n").Split('\n');
        char delim = lines.FirstOrDefault(l => l.Contains('\t')) != null && !lines.Any(l => l.Contains(',')) ? '\t' : ',';
        foreach (var line in lines)
        {
            if (line.Trim() == "") continue;
            var cells = new List<string>(); var cur = new StringBuilder(); bool inQ = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (inQ)
                {
                    if (c == '"' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                    else if (c == '"') inQ = false;
                    else cur.Append(c);
                }
                else if (c == '"') inQ = true;
                else if (c == delim) { cells.Add(cur.ToString().Trim()); cur.Clear(); }
                else cur.Append(c);
            }
            cells.Add(cur.ToString().Trim());
            rows.Add(cells.ToArray());
        }
        return rows;
    }
    static int ColIndex(string cellRef)
    {
        int idx = 0;
        foreach (char c in cellRef)
        {
            if (char.IsLetter(c)) idx = idx * 26 + (char.ToUpperInvariant(c) - 'A' + 1);
            else break;
        }
        return idx - 1;
    }
    public static List<string[]> ParseXlsx(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        string? ReadEntry(string name)
        {
            var e = zip.GetEntry(name) ?? zip.Entries.FirstOrDefault(x => x.FullName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (e == null) return null;
            using var sr = new StreamReader(e.Open(), Encoding.UTF8);
            return sr.ReadToEnd();
        }
        var shared = new List<string>();
        var ssXml = ReadEntry("xl/sharedStrings.xml");
        if (ssXml != null)
            foreach (var si in XDocument.Parse(ssXml).Root!.Elements().Where(e => e.Name.LocalName == "si"))
                shared.Add(string.Concat(si.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value)));
        // 定位第一个工作表
        string sheetPath = "xl/worksheets/sheet1.xml";
        var wbXml = ReadEntry("xl/workbook.xml");
        var relsXml = ReadEntry("xl/_rels/workbook.xml.rels");
        if (wbXml != null && relsXml != null)
        {
            var sheet = XDocument.Parse(wbXml).Descendants().FirstOrDefault(e => e.Name.LocalName == "sheet");
            var rid = sheet?.Attributes().FirstOrDefault(a => a.Name.LocalName == "id")?.Value;
            var rel = XDocument.Parse(relsXml).Descendants().FirstOrDefault(e => e.Name.LocalName == "Relationship" && e.Attribute("Id")?.Value == rid);
            var target = rel?.Attribute("Target")?.Value;
            if (!string.IsNullOrEmpty(target))
                sheetPath = target.StartsWith("/") ? target[1..] : target.StartsWith("xl/") ? target : "xl/" + target;
        }
        var sheetXml = ReadEntry(sheetPath);
        if (sheetXml == null)
        {
            var fe = zip.Entries.FirstOrDefault(e => e.FullName.StartsWith("xl/worksheets/") && e.FullName.EndsWith(".xml"));
            if (fe != null) using (var sr = new StreamReader(fe.Open(), Encoding.UTF8)) sheetXml = sr.ReadToEnd();
        }
        if (sheetXml == null) throw new InvalidDataException("Excel 文件里找不到工作表数据");
        var rows = new List<string[]>();
        foreach (var row in XDocument.Parse(sheetXml).Descendants().Where(e => e.Name.LocalName == "row"))
        {
            var cells = new Dictionary<int, string>();
            int next = 0;
            foreach (var c in row.Elements().Where(e => e.Name.LocalName == "c"))
            {
                int idx = c.Attribute("r")?.Value is { } r ? ColIndex(r) : next;
                next = idx + 1;
                string t = c.Attribute("t")?.Value ?? "";
                string val;
                if (t == "inlineStr")
                    val = string.Concat(c.Descendants().Where(e => e.Name.LocalName == "t").Select(e => e.Value));
                else
                {
                    var v = c.Elements().FirstOrDefault(e => e.Name.LocalName == "v")?.Value ?? "";
                    val = t == "s" && int.TryParse(v, out var si) && si >= 0 && si < shared.Count ? shared[si] : v;
                }
                cells[idx] = val.Trim();
            }
            if (cells.Count == 0) continue;
            int max = cells.Keys.Max();
            var arr = new string[max + 1];
            for (int i = 0; i <= max; i++) arr[i] = cells.GetValueOrDefault(i, "");
            if (arr.All(string.IsNullOrWhiteSpace)) continue;
            rows.Add(arr);
        }
        return rows;
    }
    // 按表头同义词自动匹配列（返回 字段->列号，-1=未匹配）
    public static Dictionary<string, int> AutoMap(string[] header, Dictionary<string, string[]> synonyms)
    {
        var map = new Dictionary<string, int>();
        foreach (var (field, names) in synonyms)
        {
            int found = -1;
            for (int i = 0; i < header.Length && found < 0; i++)
                foreach (var n in names)
                    if (header[i].Replace(" ", "").Contains(n, StringComparison.OrdinalIgnoreCase)) { found = i; break; }
            map[field] = found;
        }
        return map;
    }

    // ---------- 电子发票 ----------
    public record InvoiceFields(string No, string Date, string Seller, string Buyer, double Amount, double Tax, double Total, string Note);
    static readonly Dictionary<string, string[]> XmlTags = new()
    {
        ["no"] = new[] { "InvoiceNumber", "InvNo", "Fphm", "发票号码", "Number" },
        ["date"] = new[] { "IssueDate", "InvDate", "Kprq", "开票日期", "Date" },
        ["seller"] = new[] { "SellerName", "XsfMc", "销售方名称", "Seller" },
        ["buyer"] = new[] { "BuyerName", "GmfMc", "购买方名称", "Buyer" },
        ["amount"] = new[] { "TotalAmount", "AmountWithoutTax", "Je", "金额", "Amount" },
        ["tax"] = new[] { "TotalTax", "TaxAmount", "Se", "税额", "Tax" },
        ["total"] = new[] { "TotalAmountWithTax", "AmountWithTax", "Jshj", "价税合计", "Total" },
    };
    public static InvoiceFields? ParseInvoiceXml(string xml, string note)
    {
        XDocument doc;
        try { doc = XDocument.Parse(xml); } catch { return null; }
        string Find(string field)
        {
            foreach (var tag in XmlTags[field])
            {
                var el = doc.Descendants().FirstOrDefault(e => e.Name.LocalName.Equals(tag, StringComparison.OrdinalIgnoreCase) && e.Value.Trim() != "");
                if (el != null) return el.Value.Trim();
                var at = doc.Descendants().SelectMany(e => e.Attributes())
                    .FirstOrDefault(a => a.Name.LocalName.Equals(tag, StringComparison.OrdinalIgnoreCase) && a.Value.Trim() != "");
                if (at != null) return at.Value.Trim();
            }
            return "";
        }
        var f = new InvoiceFields(Find("no"), NormalizeDate(Find("date")), Find("seller"), Find("buyer"),
            ParseAmount(Find("amount")), ParseAmount(Find("tax")), ParseAmount(Find("total")), note);
        if (f.No == "" && f.Total == 0 && f.Amount == 0) return null;
        if (f.Total == 0 && f.Amount > 0) f = f with { Total = Math.Round(f.Amount + f.Tax, 2) };
        if (f.Amount == 0 && f.Total > 0) f = f with { Amount = Math.Round(f.Total - f.Tax, 2) };
        return f;
    }
    static InvoiceFields? FromText(string text, string note)
    {
        string M(string pattern) { var m = Regex.Match(text, pattern); return m.Success ? m.Groups[1].Value.Trim() : ""; }
        string no = M(@"发票号码[:：]?\s*(\d{8,20})");
        if (no == "") no = M(@"\b(\d{20})\b"); // 数电票 20 位号码
        string date = NormalizeDate(M(@"开票日期[:：]?\s*([0-9]{4}[-年][0-9]{1,2}[-月][0-9]{1,2}日?)"));
        string seller = M(@"销售方(?:名称)?[:：]\s*([^\s,，;；]{2,40})");
        string buyer = M(@"购买方(?:名称)?[:：]\s*([^\s,，;；]{2,40})");
        double amount = ParseAmount(M(@"(?:不含税)?金额[:：]?\s*[¥￥]?\s*([\d,]+\.\d{2})"));
        double tax = ParseAmount(M(@"税额[:：]?\s*[¥￥]?\s*([\d,]+\.\d{2})"));
        double total = ParseAmount(M(@"价税合计[^0-9¥￥]*[¥￥]?\s*([\d,]+\.\d{2})"));
        if (no == "" && total == 0 && amount == 0) return null;
        if (total == 0 && amount > 0) total = Math.Round(amount + tax, 2);
        if (amount == 0 && total > 0) amount = Math.Round(total - tax, 2);
        return new InvoiceFields(no, date, seller, buyer, amount, tax, total, note);
    }
    public static InvoiceFields? ParseOfd(byte[] bytes)
    {
        using var zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        var texts = new StringBuilder();
        foreach (var e in zip.Entries.Where(e => e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase)))
        {
            string xml;
            using (var sr = new StreamReader(e.Open(), Encoding.UTF8)) xml = sr.ReadToEnd();
            var f = ParseInvoiceXml(xml, "OFD内嵌XML");
            if (f != null && f.No != "") return f;
            try
            {
                var doc = XDocument.Parse(xml);
                foreach (var el in doc.Descendants().Where(x => x.Name.LocalName is "TextCode" or "Text" or "t"))
                    texts.Append(el.Value).Append(' ');
                foreach (var a in doc.Descendants().SelectMany(x => x.Attributes()))
                    texts.Append(a.Value).Append(' ');
            }
            catch { /* 非 XML 条目跳过 */ }
        }
        return FromText(texts.ToString(), "OFD文本层提取");
    }
    public static InvoiceFields? ParsePdf(byte[] bytes)
    {
        // 尽力提取 PDF 文本流（FlateDecode 解压 + Tj/TJ 字符串）；扫描件/图片发票无文本层则返回 null，不假装
        var sb = new StringBuilder();
        string raw = Encoding.Latin1.GetString(bytes);
        foreach (Match m in Regex.Matches(raw, @"stream\r?\n", RegexOptions.None))
        {
            int start = m.Index + m.Length;
            int end = raw.IndexOf("endstream", start, StringComparison.Ordinal);
            if (end < 0) continue;
            var chunk = bytes[start..end];
            string content;
            try
            {
                using var zs = new ZLibStream(new MemoryStream(chunk), CompressionMode.Decompress);
                using var ms = new MemoryStream();
                zs.CopyTo(ms);
                content = Encoding.Latin1.GetString(ms.ToArray());
            }
            catch { content = Encoding.Latin1.GetString(chunk); }
            foreach (Match t in Regex.Matches(content, @"\((?:\\.|[^()\\])*\)\s*Tj|\[(?:[^\]]*)\]\s*TJ|<([0-9A-Fa-f\s]+)>\s*Tj"))
            {
                string s = t.Value;
                foreach (Match p in Regex.Matches(s, @"\((?:\\.|[^()\\])*\)"))
                    sb.Append(DecodePdfString(p.Value[1..^1])).Append(' ');
                foreach (Match h in Regex.Matches(s, @"<([0-9A-Fa-f]{4,})>"))
                    sb.Append(DecodeHex(h.Groups[1].Value)).Append(' ');
            }
        }
        var f = FromText(sb.ToString(), "PDF文本提取（尽力解析，请核对）");
        return f;
    }
    static string DecodePdfString(string s)
    {
        var bytes = new List<byte>();
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\' && i + 1 < s.Length) { bytes.Add((byte)s[++i]); }
            else bytes.Add((byte)s[i]);
        }
        return DecodeBytes(bytes.ToArray());
    }
    static string DecodeHex(string hex)
    {
        hex = Regex.Replace(hex, @"\s", "");
        if (hex.Length % 2 == 1) hex += "0";
        var bytes = new byte[hex.Length / 2];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = Convert.ToByte(hex.Substring(i * 2, 2), 16);
        return DecodeBytes(bytes);
    }
    static string DecodeBytes(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
        int zeros = bytes.Count(b => b == 0);
        if (bytes.Length > 4 && zeros > bytes.Length / 4) return Encoding.BigEndianUnicode.GetString(bytes);
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch { try { return Encoding.GetEncoding("GB18030").GetString(bytes); } catch { return Encoding.Latin1.GetString(bytes); } }
    }
    public static InvoiceFields? ParseInvoiceFile(string path)
    {
        var bytes = File.ReadAllBytes(path);
        string ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".ofd" => ParseOfd(bytes),
            ".xml" => ParseInvoiceXml(ReadTextSmart(bytes), "XML数电票") ?? FromText(ReadTextSmart(bytes), "XML文本提取"),
            ".pdf" => ParsePdf(bytes),
            _ => (bytes.Length > 2 && bytes[0] == 'P' && bytes[1] == 'K') ? ParseOfd(bytes) : null,
        };
    }
}
