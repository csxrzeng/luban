using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Luban.DataLoader.Builtin.Excel;

/// <summary>
/// 为 OpenXML(xlsx/xlsm) 中「有公式但无缓存值」的单元格做轻量求值。
/// ExcelDataReader 不计算公式，只读缓存；策划表常见的 "item_name_"&amp;B141 因此会导成空。
/// 仅支持：字符串/数字/布尔字面量、同表单元格引用、&amp; 拼接、+ - * /、括号、一元正负号；
/// 以及 shared 公式的相对引用展开。不支持 IF/INDEX/MATCH/命名区域/跨表等。
/// </summary>
internal static class XlsxSimpleFormulaFiller
{
    private static readonly NLog.Logger s_logger = NLog.LogManager.GetCurrentClassLogger();
    private static readonly XNamespace Ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace RNs = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace PkgRNs = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly Regex CellRefRegex = new(@"(\$?)([A-Za-z]+)(\$?)(\d+)", RegexOptions.Compiled);

    public static void FillMissingValues(string rawUrl, string sheetName, Stream openXmlStream, List<List<Cell>> excelRows)
    {
        if (openXmlStream == null || !openXmlStream.CanSeek || excelRows == null || excelRows.Count == 0)
        {
            return;
        }

        long pos = openXmlStream.Position;
        try
        {
            openXmlStream.Position = 0;
            var formulas = LoadSheetFormulas(openXmlStream, sheetName);
            if (formulas.Count == 0)
            {
                return;
            }

            var pending = new List<(int Row, int Col, string Formula)>();
            foreach (var kv in formulas)
            {
                int row = kv.Key.Row;
                int col = kv.Key.Col;
                if (!IsMissingValue(excelRows, row, col))
                {
                    continue;
                }
                pending.Add((row, col, kv.Value));
            }

            if (pending.Count == 0)
            {
                return;
            }

            int filled = 0;
            var unresolved = new List<(int Row, int Col, string Formula, string Reason)>();
            for (int pass = 0; pass < 8 && pending.Count > 0; pass++)
            {
                bool progress = false;
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    var item = pending[i];
                    if (!TryEvaluate(item.Formula, excelRows, out object value, out string reason))
                    {
                        if (pass == 7)
                        {
                            unresolved.Add((item.Row, item.Col, item.Formula, reason));
                        }
                        continue;
                    }

                    EnsureCell(excelRows, item.Row, item.Col, value);
                    pending.RemoveAt(i);
                    filled++;
                    progress = true;
                }

                if (!progress)
                {
                    foreach (var item in pending)
                    {
                        TryEvaluate(item.Formula, excelRows, out _, out string reason);
                        unresolved.Add((item.Row, item.Col, item.Formula, reason ?? "unsupported"));
                    }
                    break;
                }
            }

            if (filled > 0)
            {
                s_logger.Info("excel:{} sheet:{} 简单公式补全 {} 个无缓存单元格", rawUrl, sheetName, filled);
            }

            if (unresolved.Count > 0)
            {
                int unsupported = 0;
                foreach (var u in unresolved)
                {
                    if (u.Reason == "unsupported function")
                    {
                        unsupported++;
                    }
                }

                // IF/INDEX/MATCH 等辅助列很常见：只打一行摘要，避免刷屏
                if (unsupported == unresolved.Count)
                {
                    s_logger.Info("excel:{} sheet:{} 跳过 {} 个复杂公式(无缓存，保持空值；如 IF/INDEX/MATCH)",
                        rawUrl, sheetName, unresolved.Count);
                }
                else
                {
                    int show = Math.Min(5, unresolved.Count);
                    var sb = new StringBuilder();
                    for (int i = 0; i < show; i++)
                    {
                        var u = unresolved[i];
                        sb.Append(' ').Append(ToA1(u.Row, u.Col)).Append("=`").Append(u.Formula).Append("`(").Append(u.Reason).Append(')');
                    }
                    if (unresolved.Count > show)
                    {
                        sb.Append(" ...+").Append(unresolved.Count - show);
                    }
                    s_logger.Warn("excel:{} sheet:{} 有 {} 个无缓存公式未能简单求值，将保持空值:{}",
                        rawUrl, sheetName, unresolved.Count, sb.ToString());
                }
            }
        }
        finally
        {
            openXmlStream.Position = pos;
        }
    }

    private static Dictionary<(int Row, int Col), string> LoadSheetFormulas(Stream openXmlStream, string sheetName)
    {
        using var zip = new ZipArchive(openXmlStream, ZipArchiveMode.Read, leaveOpen: true);
        string sheetPath = FindSheetPath(zip, sheetName);
        if (sheetPath == null)
        {
            return new Dictionary<(int, int), string>();
        }

        var entry = zip.GetEntry(sheetPath) ?? zip.GetEntry(sheetPath.Replace('\\', '/'));
        if (entry == null)
        {
            return new Dictionary<(int, int), string>();
        }

        XDocument doc;
        using (var es = entry.Open())
        {
            doc = XDocument.Load(es);
        }

        var sharedMasters = new Dictionary<string, (int Row, int Col, string Formula)>();
        var result = new Dictionary<(int Row, int Col), string>();

        foreach (var c in doc.Descendants(Ns + "c"))
        {
            var f = c.Element(Ns + "f");
            if (f == null)
            {
                continue;
            }

            string refAddr = (string)c.Attribute("r");
            if (string.IsNullOrEmpty(refAddr) || !TryParseA1(refAddr, out int row, out int col))
            {
                continue;
            }

            string t = (string)f.Attribute("t");
            string si = (string)f.Attribute("si");
            string text = (f.Value ?? string.Empty).Trim();

            if (string.Equals(t, "shared", StringComparison.OrdinalIgnoreCase))
            {
                if (!string.IsNullOrEmpty(text))
                {
                    if (!string.IsNullOrEmpty(si))
                    {
                        sharedMasters[si] = (row, col, text);
                    }
                    result[(row, col)] = text;
                }
                else if (!string.IsNullOrEmpty(si) && sharedMasters.TryGetValue(si, out var master))
                {
                    result[(row, col)] = AdjustFormula(master.Formula, row - master.Row, col - master.Col);
                }
            }
            else if (!string.IsNullOrEmpty(text))
            {
                result[(row, col)] = text;
            }
        }

        return result;
    }

    private static string FindSheetPath(ZipArchive zip, string sheetName)
    {
        var workbookEntry = zip.GetEntry("xl/workbook.xml");
        var relsEntry = zip.GetEntry("xl/_rels/workbook.xml.rels");
        if (workbookEntry == null || relsEntry == null)
        {
            return null;
        }

        XDocument wb;
        XDocument rels;
        using (var s = workbookEntry.Open())
        {
            wb = XDocument.Load(s);
        }
        using (var s = relsEntry.Open())
        {
            rels = XDocument.Load(s);
        }

        var ridToTarget = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var rel in rels.Root?.Elements(PkgRNs + "Relationship") ?? Enumerable.Empty<XElement>())
        {
            string id = (string)rel.Attribute("Id");
            string target = (string)rel.Attribute("Target");
            if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(target))
            {
                ridToTarget[id] = target.Replace('\\', '/');
            }
        }

        foreach (var sheet in wb.Descendants(Ns + "sheet"))
        {
            string name = (string)sheet.Attribute("name");
            if (!string.Equals(name, sheetName, StringComparison.Ordinal))
            {
                continue;
            }
            string rid = (string)sheet.Attribute(RNs + "id");
            if (string.IsNullOrEmpty(rid) || !ridToTarget.TryGetValue(rid, out string target))
            {
                return null;
            }
            if (target.StartsWith("/"))
            {
                return target.TrimStart('/');
            }
            if (target.StartsWith("xl/", StringComparison.OrdinalIgnoreCase))
            {
                return target;
            }
            return "xl/" + target.TrimStart('/');
        }

        return null;
    }

    private static string AdjustFormula(string formula, int dRow, int dCol)
    {
        if (dRow == 0 && dCol == 0 || string.IsNullOrEmpty(formula))
        {
            return formula;
        }

        return CellRefRegex.Replace(formula, m =>
        {
            bool absCol = m.Groups[1].Value == "$";
            bool absRow = m.Groups[3].Value == "$";
            string letters = m.Groups[2].Value.ToUpperInvariant();
            int row1 = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
            int col0 = LettersToColumn(letters);
            int newCol = absCol ? col0 : col0 + dCol;
            int newRow = absRow ? row1 : row1 + dRow;
            if (newCol < 0 || newRow < 1)
            {
                return m.Value;
            }
            return (absCol ? "$" : "") + ColumnToLetters(newCol) + (absRow ? "$" : "") + newRow.ToString(CultureInfo.InvariantCulture);
        });
    }

    private static bool TryEvaluate(string formula, List<List<Cell>> rows, out object value, out string reason)
    {
        value = null;
        reason = null;
        if (string.IsNullOrWhiteSpace(formula))
        {
            reason = "empty formula";
            return false;
        }

        // 复杂函数直接跳过，保持空值（与改前行为一致）
        if (ContainsUnsupportedFunction(formula))
        {
            reason = "unsupported function";
            return false;
        }

        try
        {
            var p = new Parser(formula, rows);
            value = p.ParseExpression();
            p.ExpectEnd();
            return true;
        }
        catch (Exception e)
        {
            reason = e.Message;
            return false;
        }
    }

    private static bool ContainsUnsupportedFunction(string formula)
    {
        // 粗过滤：出现字母开头的函数调用且不是纯单元格
        foreach (Match m in Regex.Matches(formula, @"[A-Za-z_][A-Za-z0-9_\.]*\s*\("))
        {
            return true;
        }
        if (formula.Contains('!') || formula.Contains('['))
        {
            return true;
        }
        return false;
    }

    private static bool IsMissingValue(List<List<Cell>> rows, int row, int col)
    {
        if (row < 0 || row >= rows.Count)
        {
            return true;
        }
        var line = rows[row];
        if (col < 0 || col >= line.Count)
        {
            return true;
        }
        object v = line[col].Value;
        if (v == null)
        {
            return true;
        }
        if (v is string s)
        {
            return string.IsNullOrWhiteSpace(s);
        }
        return false;
    }

    private static void EnsureCell(List<List<Cell>> rows, int row, int col, object value)
    {
        while (rows.Count <= row)
        {
            rows.Add(new List<Cell>());
        }
        var line = rows[row];
        while (line.Count <= col)
        {
            line.Add(new Cell(row, line.Count, null));
        }
        line[col] = new Cell(row, col, value);
    }

    private static object GetCellValue(List<List<Cell>> rows, int row, int col)
    {
        if (row < 0 || row >= rows.Count || col < 0 || col >= rows[row].Count)
        {
            return "";
        }
        return rows[row][col].Value ?? "";
    }

    private static bool TryParseA1(string a1, out int row0, out int col0)
    {
        row0 = 0;
        col0 = 0;
        var m = CellRefRegex.Match(a1);
        if (!m.Success || m.Value.Length != a1.Length)
        {
            return false;
        }
        col0 = LettersToColumn(m.Groups[2].Value.ToUpperInvariant());
        int row1 = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture);
        row0 = row1 - 1;
        return row0 >= 0 && col0 >= 0;
    }

    private static int LettersToColumn(string letters)
    {
        int n = 0;
        foreach (char ch in letters)
        {
            n = n * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }
        return n - 1;
    }

    private static string ColumnToLetters(int col0)
    {
        int n = col0 + 1;
        var sb = new StringBuilder();
        while (n > 0)
        {
            n--;
            sb.Insert(0, (char)('A' + n % 26));
            n /= 26;
        }
        return sb.ToString();
    }

    private static string ToA1(int row0, int col0) => ColumnToLetters(col0) + (row0 + 1).ToString(CultureInfo.InvariantCulture);

    private sealed class Parser
    {
        private readonly string _text;
        private readonly List<List<Cell>> _rows;
        private int _i;

        public Parser(string text, List<List<Cell>> rows)
        {
            _text = text.TrimStart('=');
            _rows = rows;
            _i = 0;
        }

        public object ParseExpression() => ParseConcat();

        public void ExpectEnd()
        {
            SkipWs();
            if (_i < _text.Length)
            {
                throw new Exception($"unexpected '{_text[_i]}'");
            }
        }

        private object ParseConcat()
        {
            object left = ParseAdd();
            while (true)
            {
                SkipWs();
                if (Match('&'))
                {
                    object right = ParseAdd();
                    left = ToText(left) + ToText(right);
                    continue;
                }
                return left;
            }
        }

        private object ParseAdd()
        {
            object left = ParseMul();
            while (true)
            {
                SkipWs();
                if (Match('+'))
                {
                    left = ToNumber(left) + ToNumber(ParseMul());
                    continue;
                }
                if (Match('-'))
                {
                    left = ToNumber(left) - ToNumber(ParseMul());
                    continue;
                }
                return left;
            }
        }

        private object ParseMul()
        {
            object left = ParseUnary();
            while (true)
            {
                SkipWs();
                if (Match('*'))
                {
                    left = ToNumber(left) * ToNumber(ParseUnary());
                    continue;
                }
                if (Match('/'))
                {
                    double r = ToNumber(ParseUnary());
                    left = r == 0 ? double.NaN : ToNumber(left) / r;
                    continue;
                }
                return left;
            }
        }

        private object ParseUnary()
        {
            SkipWs();
            if (Match('+'))
            {
                return ToNumber(ParseUnary());
            }
            if (Match('-'))
            {
                return -ToNumber(ParseUnary());
            }
            return ParsePrimary();
        }

        private object ParsePrimary()
        {
            SkipWs();
            if (_i >= _text.Length)
            {
                throw new Exception("unexpected end");
            }

            if (Match('('))
            {
                object v = ParseExpression();
                SkipWs();
                if (!Match(')'))
                {
                    throw new Exception("missing ')'");
                }
                return v;
            }

            char ch = _text[_i];
            if (ch == '"')
            {
                return ParseString();
            }

            if (char.IsDigit(ch) || (ch == '.' && _i + 1 < _text.Length && char.IsDigit(_text[_i + 1])))
            {
                return ParseNumberLiteral();
            }

            if (StartsWithKeyword("TRUE"))
            {
                _i += 4;
                return true;
            }
            if (StartsWithKeyword("FALSE"))
            {
                _i += 5;
                return false;
            }

            if (ch == '$' || char.IsLetter(ch))
            {
                return ParseCellRef();
            }

            throw new Exception($"unsupported token '{ch}'");
        }

        private string ParseString()
        {
            _i++; // "
            var sb = new StringBuilder();
            while (_i < _text.Length)
            {
                char ch = _text[_i++];
                if (ch == '"')
                {
                    if (_i < _text.Length && _text[_i] == '"')
                    {
                        sb.Append('"');
                        _i++;
                        continue;
                    }
                    return sb.ToString();
                }
                sb.Append(ch);
            }
            throw new Exception("unterminated string");
        }

        private double ParseNumberLiteral()
        {
            int start = _i;
            while (_i < _text.Length && (char.IsDigit(_text[_i]) || _text[_i] == '.'))
            {
                _i++;
            }
            string s = _text.Substring(start, _i - start);
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
            {
                throw new Exception($"bad number '{s}'");
            }
            return d;
        }

        private object ParseCellRef()
        {
            int start = _i;
            var m = CellRefRegex.Match(_text, _i);
            if (!m.Success || m.Index != _i)
            {
                throw new Exception("bad cell ref");
            }
            _i = m.Index + m.Length;
            int col = LettersToColumn(m.Groups[2].Value.ToUpperInvariant());
            int row = int.Parse(m.Groups[4].Value, CultureInfo.InvariantCulture) - 1;
            object v = GetCellValue(_rows, row, col);
            if (IsBlank(v))
            {
                // 依赖尚未求值时让上层多轮重试
                throw new Exception($"ref {ToA1(row, col)} empty");
            }
            return v;
        }

        private bool StartsWithKeyword(string kw)
        {
            if (_i + kw.Length > _text.Length)
            {
                return false;
            }
            if (!string.Equals(_text.Substring(_i, kw.Length), kw, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
            int next = _i + kw.Length;
            return next >= _text.Length || !char.IsLetterOrDigit(_text[next]);
        }

        private void SkipWs()
        {
            while (_i < _text.Length && char.IsWhiteSpace(_text[_i]))
            {
                _i++;
            }
        }

        private bool Match(char ch)
        {
            if (_i < _text.Length && _text[_i] == ch)
            {
                _i++;
                return true;
            }
            return false;
        }

        private static string ToText(object v)
        {
            if (v == null)
            {
                return "";
            }
            if (v is double d)
            {
                if (Math.Abs(d - Math.Round(d)) < 1e-9)
                {
                    return Convert.ToInt64(Math.Round(d)).ToString(CultureInfo.InvariantCulture);
                }
                return d.ToString(CultureInfo.InvariantCulture);
            }
            if (v is float f)
            {
                return Convert.ToDouble(f).ToString(CultureInfo.InvariantCulture);
            }
            if (v is bool b)
            {
                return b ? "TRUE" : "FALSE";
            }
            return Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
        }

        private static double ToNumber(object v)
        {
            if (v == null || IsBlank(v))
            {
                return 0;
            }
            if (v is double d)
            {
                return d;
            }
            if (v is float f)
            {
                return f;
            }
            if (v is int i)
            {
                return i;
            }
            if (v is long l)
            {
                return l;
            }
            if (v is bool b)
            {
                return b ? 1 : 0;
            }
            if (v is string s)
            {
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double x))
                {
                    return x;
                }
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.CurrentCulture, out x))
                {
                    return x;
                }
            }
            throw new Exception($"not a number '{v}'");
        }

        private static bool IsBlank(object v)
        {
            if (v == null)
            {
                return true;
            }
            if (v is string s)
            {
                return string.IsNullOrWhiteSpace(s);
            }
            return false;
        }
    }
}
