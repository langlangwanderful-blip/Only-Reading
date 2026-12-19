using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace 只是阅读.Services
{
    /// <summary>表格行带的重建上下文：同一张表的所有行带共享同一个 <see cref="TableKey"/>。</summary>
    internal sealed class TableBandInfo
    {
        /// <summary>表格节点引用（仅用于把同一张表的相邻行带归为一组）。</summary>
        public required object TableKey { get; init; }
        /// <summary>行带序号，0 为首带。</summary>
        public int BandIndex { get; init; }
        /// <summary>组装完成后的实测高度（已含 Viewbox 缩放），解析时写入。
        /// 分页阶段可直接复用，免去对同一行带反复做整带 Measure；
        /// 行带可视元素在本次解析结果生命周期内不变、栏宽相同，高度是稳定的。</summary>
        public double MeasuredHeight { get; init; }
        /// <summary>是否允许在分页阶段按剩余栏高重建（仅原始解析的首带为 true）。</summary>
        public bool CanAdapt { get; init; }
        /// <summary>按指定首带高度预算重建该表全部行带的回调。</summary>
        public Func<double, Task<List<Block>>>? Rebuild { get; init; }
    }

    /// <summary>XHTML 预处理：清理 DOCTYPE 与 HTML 命名实体，使其可被 XML 解析器读取。</summary>
    public static class XhtmlHelper
    {
        /// <summary>DOCTYPE 段结束位置（处理内部子集 [...] 与引号内的 '&gt;'）。
        /// 返回第一个真正结束符之后的下标；旧正则会在第一个 '&gt;' 处截断，
        /// 残留文本让 XDocument.Parse 抛异常、整章降级为纯文本。</summary>
        private static int SkipDoctype(string text, int start)
        {
            int j = start;
            bool inSubset = false;
            char quote = '\0';
            for (; j < text.Length; j++)
            {
                char c = text[j];
                if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                if (c is '"' or '\'') { quote = c; continue; }
                if (c == '[') { inSubset = true; continue; }
                if (c == ']' && inSubset) { inSubset = false; continue; }
                if (c == '>' && !inSubset) return j + 1;
            }
            return j;
        }

        private static bool IsDoctypeStart(string text, int i) =>
            i + 9 <= text.Length &&
            string.Compare(text, i, "<!DOCTYPE", 0, 9,
                StringComparison.OrdinalIgnoreCase) == 0;

        /// <summary>XML 声明必须是文档第一个节点。部分工具在 BOM 之后插入换行/空格，
        /// 会让 XDocument.Parse 抛「意外的 XML 声明」，整章降级为纯文本并丢掉插图。
        /// 只裁掉声明之前的空白，正文一个字符不动。</summary>
        private static string TrimBeforeXmlDeclaration(string text)
        {
            if (text.Length == 0 || !char.IsWhiteSpace(text[0])) return text;
            int p = 0;
            while (p < text.Length && char.IsWhiteSpace(text[p])) p++;
            if (p + 5 <= text.Length &&
                string.Compare(text, p, "<?xml", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
                return text.Substring(p);
            return text;
        }

        /// <summary>是否使用了未声明的 xlink 前缀（SVG 封面/插图常见写法）。</summary>
        private static bool NeedsXlinkNamespace(string text) =>
            text.Contains("xlink:", StringComparison.Ordinal) &&
            !text.Contains("xmlns:xlink", StringComparison.OrdinalIgnoreCase);

        /// <summary>把 xmlns:xlink 注入根元素，避免 xlink:href 让 XDocument.Parse 抛
        /// 「未声明的前缀」而整章降级。已有声明时原样返回。</summary>
        private static string EnsureXlinkNamespace(string text)
        {
            if (!NeedsXlinkNamespace(text)) return text;
            int i = 0;
            if (string.Compare(text, 0, "<?xml", 0, 5, StringComparison.OrdinalIgnoreCase) == 0)
            {
                int q = text.IndexOf("?>", 5, StringComparison.Ordinal);
                if (q >= 0) i = q + 2;
            }
            for (; i < text.Length; i++)
            {
                if (text[i] != '<' || i + 1 >= text.Length) continue;
                char c = text[i + 1];
                if (c is '?' or '!' or '/' || !IsAsciiLetter(c)) continue;
                int j = i + 1, quote = '\0';
                for (; j < text.Length; j++)
                {
                    char ch = text[j];
                    if (quote != '\0') { if (ch == quote) quote = '\0'; continue; }
                    if (ch is '"' or '\'') { quote = ch; continue; }
                    if (ch == '>') break;
                }
                if (j >= text.Length) return text;
                int insert = j > i + 1 && text[j - 1] == '/' ? j - 1 : j;
                var sb = new StringBuilder(text.Length + 48);
                sb.Append(text, 0, insert);
                sb.Append(" xmlns:xlink=\"http://www.w3.org/1999/xlink\"");
                sb.Append(text, insert, text.Length - insert);
                return sb.ToString();
            }
            return text;
        }

        /// <summary>CDATA 段缺少结尾 ']]>' 时 XDocument.Parse 会抛「意外的文件结尾」。
        /// 快速检测（正常闭合的 CDATA 不算），决定是否必须走 CleanCore。</summary>
        private static bool HasUnclosedCData(string text)
        {
            int i = 0;
            while ((i = text.IndexOf("<![CDATA[", i, StringComparison.Ordinal)) >= 0)
            {
                int end = text.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                if (end < 0) return true;
                i = end + 3;
            }
            return false;
        }

        /// <summary>提取 DOCTYPE 内部子集里的 &lt;!ENTITY name "value"&gt; 声明。
        /// 跳过 DOCTYPE 时这些声明会被一起删除，正文里的 &amp;name; 就变成字面文本；
        /// 这里把值解码后交给 CleanCore 直接替换，避免交给 XML 解析器处理 DTD。</summary>
        private static Dictionary<string, string>? ExtractDoctypeEntities(string text)
        {
            Dictionary<string, string>? result = null;
            int search = 0;
            while (search < text.Length)
            {
                int dt = text.IndexOf("<!DOCTYPE", search, StringComparison.OrdinalIgnoreCase);
                if (dt < 0) break;
                int end = SkipDoctype(text, dt + 9);
                int lb = text.IndexOf('[', dt + 9);
                int rb = lb >= 0 && lb < end ? text.IndexOf(']', lb + 1) : -1;
                if (lb >= 0 && rb > lb)
                {
                    var subset = text.AsSpan(lb + 1, rb - lb - 1);
                    int p = 0;
                    while (p < subset.Length)
                    {
                        int e = subset[p..].IndexOf("<!ENTITY", StringComparison.OrdinalIgnoreCase);
                        if (e < 0) break;
                        p += e + 8;
                        while (p < subset.Length && char.IsWhiteSpace(subset[p])) p++;
                        int ns = p;
                        while (p < subset.Length && (char.IsLetterOrDigit(subset[p]) ||
                               subset[p] is '_' or ':' or '-')) p++;
                        if (p == ns) continue;
                        var name = subset[ns..p].ToString();
                        while (p < subset.Length && char.IsWhiteSpace(subset[p])) p++;
                        if (p >= subset.Length || subset[p] is not ('"' or '\'')) continue;
                        char q = subset[p++];
                        int vs = p;
                        while (p < subset.Length && subset[p] != q) p++;
                        if (p > vs)
                        {
                            result ??= new Dictionary<string, string>(StringComparer.Ordinal);
                            result[name] = EscapeXml(
                                System.Net.WebUtility.HtmlDecode(subset[vs..p].ToString()));
                        }
                        if (p < subset.Length) p++;
                    }
                }
                search = Math.Max(end, search + 1);
            }
            return result;
        }

        /// <summary>命名实体最大长度：与旧实现一致（semi - i &lt;= 32）。
        /// 只在 33 字符窗口内查找分号，避免每个裸 &amp; 都扫到文末的 O(n²)。</summary>
        private const int MaxEntityBodyLen = 31;

        private static bool IsNumericEntity(ReadOnlySpan<char> body)
        {
            if (body.Length <= 1 || body[0] != '#') return false;
            int start = 1;
            // XML 1.0 CharRef 的十六进制前缀只有小写 'x'；大写 'X' 是 HTML 写法，
            // 若原样保留会让 XDocument.Parse 抛异常。交给后面的字面文本转义处理。
            bool hex = body.Length > 2 && body[1] == 'x';
            if (hex) start = 2;
            for (int k = start; k < body.Length; k++)
            {
                char c = body[k];
                if (hex ? !Uri.IsHexDigit(c) : !char.IsDigit(c)) return false;
            }
            return true;
        }

        /// <summary>数字字符引用的码点必须是 XML 1.0 合法字符：
        /// 控制字符、代理区、0 或 &gt;0x10FFFF 都会让 XDocument.Parse 抛 XmlException，
        /// 进而把整章降级为纯文本（丢掉所有样式与图片）。</summary>
        private static bool IsValidXmlNumericEntity(ReadOnlySpan<char> body)
        {
            // 与 IsNumericEntity 同一口径：只有小写 'x' 才是 XML 十六进制前缀。
            bool hex = body.Length > 2 && body[1] == 'x';
            int start = hex ? 2 : 1;
            long cp = 0;
            for (int k = start; k < body.Length; k++)
            {
                char c = body[k];
                int d = c >= '0' && c <= '9' ? c - '0'
                    : hex && c >= 'a' && c <= 'f' ? c - 'a' + 10
                    : hex && c >= 'A' && c <= 'F' ? c - 'A' + 10
                    : -1;
                if (d < 0) return false;
                cp = cp * (hex ? 16 : 10) + d;
                if (cp > 0x10FFFF) return false;
            }
            return cp == 0x9 || cp == 0xA || cp == 0xD ||
                   (cp >= 0x20 && cp <= 0xD7FF) ||
                   (cp >= 0xE000 && cp <= 0xFFFD) ||
                   (cp >= 0x10000 && cp <= 0x10FFFF);
        }

        /// <summary>NamedEntityRegex 的词法：&amp; + 一个 ASCII 字母 + 至少一个
        /// ASCII 字母/数字 + ';'。只有这一类实体会被解码/替换。</summary>
        private static bool IsStrictNamedEntity(ReadOnlySpan<char> body)
        {
            if (body.Length < 2) return false;
            char c0 = body[0];
            if (!((c0 >= 'a' && c0 <= 'z') || (c0 >= 'A' && c0 <= 'Z'))) return false;
            for (int k = 1; k < body.Length; k++)
            {
                char c = body[k];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9');
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>旧 EscapeBareAmpersands 的宽松判定：这类实体不解码，原样保留。</summary>
        private static bool IsLooseNamedEntity(ReadOnlySpan<char> body)
        {
            if (body.Length == 0 || !char.IsLetter(body[0])) return false;
            foreach (var c in body)
                if (!char.IsLetterOrDigit(c)) return false;
            return true;
        }

        /// <summary>命名实体替换结果缓存：同一实体在一章里可能出现上千次
        /// （&amp;nbsp;、&amp;#x3000; 在日文/注音 EPUB 里尤其密集），
        /// 避免重复 HtmlDecode + SecurityElement.Escape。</summary>
        private static readonly Dictionary<string, string> ResolvedEntities =
            new(StringComparer.Ordinal);
        private static readonly object ResolvedEntitiesGate = new();

        private static string ResolveNamedEntity(string name, string original)
        {
            lock (ResolvedEntitiesGate)
            {
                if (ResolvedEntities.TryGetValue(name, out var cached)) return cached;
                string result;
                // 大小写敏感实体优先（希腊大写、Dagger/Prime、双线箭头等）
                if (CaseSensitiveEntities.TryGetValue(name, out var csv)) result = csv;
                else if (NamedEntities.TryGetValue(name, out var v)) result = EscapeXml(v);
                // 框架完整 HTML4 实体表兜底（&eacute; 等）；未知实体保留字面文本而非吞成空格
                else result = EscapeXml(System.Net.WebUtility.HtmlDecode(original));
                if (ResolvedEntities.Count > 512) ResolvedEntities.Clear();
                ResolvedEntities[name] = result;
                return result;
            }
        }

        /// <summary>HTML 空元素名：XHTML 要求写成 &lt;br/&gt;，但 Calibre 等转换工具
        /// 常产出裸 &lt;br&gt;。严格的 XDocument.Parse 会因此抛 XmlException，
        /// 整章降级为纯文本并丢掉全部插图、样式与锚点（实例：某书广告页的二维码）。</summary>
        private static readonly HashSet<string> HtmlVoidElements = new(StringComparer.OrdinalIgnoreCase)
        {
            "area", "base", "br", "col", "embed", "hr", "img", "input",
            "link", "meta", "param", "source", "track", "wbr"
        };

        private static bool IsAsciiLetter(char c) =>
            c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';

        /// <summary>
        /// 判断 text[start] 是否是一个尚未自闭合的 HTML 空元素开始标签。
        /// 属性值里的 '&gt;' 不提前结束标签；遇到 '&lt;' 视为标签未闭合，不做处理；
        /// 已经写成 &lt;br/&gt; 的也不动。命中时返回 '&gt;' 的下标，调用方在该处补 '/'。
        /// </summary>
        private static bool TryFindBareVoidTagEnd(string text, int start, out int gt)
        {
            gt = -1;
            int i = start + 1;
            if (i >= text.Length || !IsAsciiLetter(text[i])) return false;
            int nameStart = i++;
            while (i < text.Length && (IsAsciiLetter(text[i]) || char.IsDigit(text[i]) ||
                                       text[i] is ':' or '_' or '-')) i++;
            if (!HtmlVoidElements.Contains(text.Substring(nameStart, i - nameStart))) return false;

            char quote = '\0';
            for (; i < text.Length; i++)
            {
                char c = text[i];
                if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                if (c is '"' or '\'') { quote = c; continue; }
                if (c == '<') return false;
                if (c != '>') continue;
                if (i > start + 1 && text[i - 1] == '/') return false;
                gt = i;
                return true;
            }
            return false;
        }

        /// <summary>Clean 零分配快速路径的判定：是否存在需要补 '/' 的空元素。</summary>
        private static bool HasBareVoidTag(string text)
        {
            int i = 0;
            while ((i = text.IndexOf('<', i)) >= 0)
            {
                if (TryFindBareVoidTagEnd(text, i, out _)) return true;
                i++;
            }
            return false;
        }

        /// <summary>
        /// 单遍清洗：移除 DOCTYPE、替换命名实体、转义裸 &amp;、原样保留 CDATA
        /// 与数字实体；并把裸 HTML 空元素补成 XML 自闭合形式。
        /// 旧实现是「StripDoctype 全扫 + Regex.Replace 全扫 +
        /// EscapeBareAmpersands 全扫」三遍，且每个 &amp; 都用 IndexOf(';') 搜到文末。
        /// 这里合并为一遍，行为逐项对齐旧实现（含未知实体的 &amp;amp; 转义）。
        /// </summary>
        private static string CleanCore(string text,
            IReadOnlyDictionary<string, string>? customEntities = null)
        {
            var sb = new StringBuilder(text.Length + 16);
            int i = 0;
            int selfCloseAt = -1; // 裸空元素的 '>' 下标：到此处补 '/'
            while (i < text.Length)
            {
                char c = text[i];
                if (i == selfCloseAt && c == '>')
                {
                    sb.Append('/').Append('>');
                    i++;
                    selfCloseAt = -1;
                    continue;
                }
                if (c == '<' && IsDoctypeStart(text, i))
                {
                    i = SkipDoctype(text, i + 9);
                    continue;
                }
                if (c == '<' && IsCDataStart(text, i))
                {
                    int end = text.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                    if (end < 0)
                    {
                        // 截断的 CDATA：补上结束标记，保住其中的正文并让整章 XML 良构
                        sb.Append(text, i, text.Length - i).Append("]]>");
                        break;
                    }
                    sb.Append(text, i, end + 3 - i);
                    i = end + 3;
                    continue;
                }
                if (c == '<' && TryFindBareVoidTagEnd(text, i, out var bareVoidEnd))
                    selfCloseAt = bareVoidEnd;
                if (c == '&')
                {
                    int remaining = text.Length - i - 1;
                    int semi = remaining > 0
                        ? text.IndexOf(';', i + 1, Math.Min(MaxEntityBodyLen + 1, remaining))
                        : -1;
                    if (semi > i + 1)
                    {
                        var body = text.AsSpan(i + 1, semi - i - 1);
                        if (IsNumericEntity(body))
                        {
                            if (IsValidXmlNumericEntity(body))
                                sb.Append(text, i, semi - i + 1);
                            else
                                // 非法码点：转成字面文本，保住整章的 XML 结构
                                sb.Append("&amp;").Append(text, i + 1, semi - i - 1).Append(';');
                            i = semi + 1;
                            continue;
                        }
                        // DOCTYPE 内部子集声明的实体优先于通用实体表：
                        // SkipDoctype 会删掉声明本身，不在这里替换就只剩字面文本
                        if (customEntities != null &&
                            customEntities.TryGetValue(body.ToString(), out var custom))
                        {
                            sb.Append(custom);
                            i = semi + 1;
                            continue;
                        }
                        if (IsStrictNamedEntity(body))
                        {
                            sb.Append(ResolveNamedEntity(body.ToString(),
                                text.Substring(i, semi - i + 1)));
                            i = semi + 1;
                            continue;
                        }
                        if (IsLooseNamedEntity(body))
                        {
                            // 未声明的实体（&a;、&é; 等）原样保留会让 XML 解析失败；
                            // 与严格命名实体走同一套解析，未知的一律转成字面文本。
                            sb.Append(ResolveNamedEntity(body.ToString(),
                                text.Substring(i, semi - i + 1)));
                            i = semi + 1;
                            continue;
                        }
                    }
                    sb.Append("&amp;");
                    i++;
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }


        private static readonly Dictionary<string, string> NamedEntities = new(StringComparer.OrdinalIgnoreCase)
        {
            // 排版空格必须是对应 Unicode 字符：统一成 U+0020 后会被 NormalizeText
            // 折叠成一个普通空格，中文首行缩进（&emsp;&emsp;）与不换行语义全部丢失。
            ["nbsp"] = "\u00A0", ["ensp"] = "\u2002", ["emsp"] = "\u2003", ["thinsp"] = "\u2009",
            ["copy"] = "©", ["reg"] = "®", ["trade"] = "™",
            ["hellip"] = "…", ["mdash"] = "—", ["ndash"] = "–",
            ["lsquo"] = "'", ["rsquo"] = "'", ["sbquo"] = "‚",
            ["ldquo"] = "\"", ["rdquo"] = "\"", ["bdquo"] = "„",
            ["laquo"] = "«", ["raquo"] = "»", ["lsaquo"] = "‹", ["rsaquo"] = "›",
            ["middot"] = "·", ["bull"] = "•", ["dagger"] = "†",
            ["deg"] = "°", ["plusmn"] = "±", ["times"] = "×", ["divide"] = "÷",
            ["lt"] = "<", ["gt"] = ">", ["amp"] = "&", ["quot"] = "\"", ["apos"] = "'",
            // 箭头（双线大写形式 lArr/rArr… 大小写敏感，见 CaseSensitiveEntities）
            ["larr"] = "←", ["uarr"] = "↑", ["rarr"] = "→", ["darr"] = "↓",
            ["harr"] = "↔",
            // 货币
            ["cent"] = "¢", ["pound"] = "£", ["curren"] = "¤", ["yen"] = "¥",
            ["euro"] = "€",
            // 标点 / 排版符号（Prime/Dagger 大小写敏感，见 CaseSensitiveEntities）
            ["sect"] = "§", ["para"] = "¶", ["permil"] = "‰", ["prime"] = "′",
            ["micro"] = "µ", ["macr"] = "¯", ["acute"] = "´",
            ["cedil"] = "¸", ["uml"] = "¨", ["ordf"] = "ª", ["ordm"] = "º",
            ["not"] = "¬", ["brvbar"] = "¦", ["shy"] = "\u00AD",
            // 分数 / 上标数字
            ["frac14"] = "¼", ["frac12"] = "½", ["frac34"] = "¾",
            ["sup1"] = "¹", ["sup2"] = "²", ["sup3"] = "³",
            // 数学运算符
            ["forall"] = "∀", ["part"] = "∂", ["exists"] = "∃", ["empty"] = "∅",
            ["nabla"] = "∇", ["isin"] = "∈", ["notin"] = "∉", ["ni"] = "∋",
            ["prod"] = "∏", ["sum"] = "∑", ["minus"] = "−", ["lowast"] = "∗",
            ["radic"] = "√", ["prop"] = "∝", ["infin"] = "∞", ["ang"] = "∠",
            ["and"] = "∧", ["or"] = "∨", ["cap"] = "∩", ["cup"] = "∪",
            ["int"] = "∫", ["there4"] = "∴", ["sim"] = "∼", ["cong"] = "≅",
            ["asymp"] = "≈", ["ne"] = "≠", ["equiv"] = "≡", ["le"] = "≤",
            ["ge"] = "≥", ["sub"] = "⊂", ["sup"] = "⊃", ["nsub"] = "⊄",
            ["sube"] = "⊆", ["supe"] = "⊇", ["oplus"] = "⊕", ["otimes"] = "⊗",
            ["perp"] = "⊥", ["sdot"] = "⋅",
            // 希腊字母（小写；大写形式大小写敏感，见 CaseSensitiveEntities）
            ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ",
            ["epsilon"] = "ε", ["zeta"] = "ζ", ["eta"] = "η", ["theta"] = "θ",
            ["iota"] = "ι", ["kappa"] = "κ", ["lambda"] = "λ", ["mu"] = "μ",
            ["nu"] = "ν", ["xi"] = "ξ", ["omicron"] = "ο", ["pi"] = "π",
            ["rho"] = "ρ", ["sigma"] = "σ", ["tau"] = "τ", ["upsilon"] = "υ",
            ["phi"] = "φ", ["chi"] = "χ", ["psi"] = "ψ", ["omega"] = "ω",
            // Latin 扩展（大写形式大小写敏感，见 CaseSensitiveEntities）
            ["oelig"] = "œ", ["scaron"] = "š",
            ["fnof"] = "ƒ", ["circ"] = "ˆ", ["tilde"] = "˜",
        };

        /// <summary>
        /// 大小写敏感实体：HTML 实体本身区分大小写（&amp;alpha;≠&amp;Alpha;、
        /// &amp;dagger;≠&amp;Dagger;），而 <see cref="NamedEntities"/> 为兼容
        /// &amp;NBSP; 等不规范写法采用忽略大小写比较，无法同时容纳大小写两个键，
        /// 故首字母大写的实体在此精确匹配，查询时优先于忽略大小写表。
        /// </summary>
        private static readonly Dictionary<string, string> CaseSensitiveEntities = new(StringComparer.Ordinal)
        {
            ["Dagger"] = "‡", ["Prime"] = "″",
            ["lArr"] = "⇐", ["uArr"] = "⇑", ["rArr"] = "⇒", ["dArr"] = "⇓", ["hArr"] = "⇔",
            ["Alpha"] = "Α", ["Beta"] = "Β", ["Gamma"] = "Γ", ["Delta"] = "Δ",
            ["Epsilon"] = "Ε", ["Zeta"] = "Ζ", ["Eta"] = "Η", ["Theta"] = "Θ",
            ["Iota"] = "Ι", ["Kappa"] = "Κ", ["Lambda"] = "Λ", ["Mu"] = "Μ",
            ["Nu"] = "Ν", ["Xi"] = "Ξ", ["Omicron"] = "Ο", ["Pi"] = "Π",
            ["Rho"] = "Ρ", ["Sigma"] = "Σ", ["Tau"] = "Τ", ["Upsilon"] = "Υ",
            ["Phi"] = "Φ", ["Chi"] = "Χ", ["Psi"] = "Ψ", ["Omega"] = "Ω",
            ["OElig"] = "Œ", ["Scaron"] = "Š", ["Yuml"] = "Ÿ",
        };

        /// <summary>剔除 XML 1.0 不允许的控制字符（0x00–0x08、0x0B、0x0C、0x0E–0x1F、
        /// 0xFFFE/0xFFFF）与未配对的 UTF-16 代理项。OCR 或转换工具产出的章节里常见，
        /// 存在一个就会让 <c>XDocument.Parse</c> 抛 XmlException、整章退化为纯文本。
        /// 合法的代理对（增补平面汉字、emoji 等）必须原样保留，不能误删。</summary>
        private static string StripInvalidXmlChars(string text)
        {
            int i = 0;
            for (; i < text.Length; i++)
            {
                char c = text[i];
                if ((c < 0x20 && c != '\t' && c != '\n' && c != '\r') || c is '\uFFFE' or '\uFFFF')
                    break;
                if (char.IsHighSurrogate(c))
                {
                    // 合法代理对：跳过低位继续扫；孤立高代理需要进入清理路径
                    if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { i++; continue; }
                    break;
                }
                if (char.IsLowSurrogate(c)) break; // 孤立低代理
            }
            if (i >= text.Length) return text; // 绝大多数章节：扫一遍原样返回

            var sb = new System.Text.StringBuilder(text.Length);
            sb.Append(text, 0, i);
            for (; i < text.Length; i++)
            {
                char c = text[i];
                if (c < 0x20 && c != '\t' && c != '\n' && c != '\r') continue;
                if (c is '\uFFFE' or '\uFFFF') continue;
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                    {
                        sb.Append(c).Append(text[i + 1]);
                        i++;
                    }
                    continue; // 孤立高代理：丢弃
                }
                if (char.IsLowSurrogate(c)) continue; // 孤立低代理：丢弃
                sb.Append(c);
            }
            return sb.ToString();
        }

        public static string Clean(string xhtml)
        {
            if (string.IsNullOrEmpty(xhtml)) return "";
            xhtml = StripInvalidXmlChars(xhtml);
            xhtml = TrimBeforeXmlDeclaration(xhtml);
            var entities = ExtractDoctypeEntities(xhtml);
            // 快速路径：整章既没有 DOCTYPE、没有 '&'、没有裸空元素、也没有
            // 未闭合 CDATA / 未声明 xlink 时直接返回原串（零分配）
            if (xhtml.IndexOf("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) < 0 &&
                xhtml.IndexOf('&') < 0 && !HasBareVoidTag(xhtml) &&
                !HasUnclosedCData(xhtml) && !NeedsXlinkNamespace(xhtml))
                return xhtml;
            return EnsureXlinkNamespace(CleanCore(xhtml, entities));
        }

        /// <summary>标签容忍自动闭合的元素（HTML 允许省略结束标签）。</summary>
        private static readonly HashSet<string> HtmlAutoCloseTags = new(StringComparer.OrdinalIgnoreCase)
        { "p", "li", "dt", "dd", "tr", "td", "th", "option", "thead", "tbody", "tfoot" };

        /// <summary>
        /// 只在 XDocument.Parse 已经失败后调用：把 HTML 风格的未闭合/错配标签补成 XML
        /// 良构形式。对本来良构的输入返回 null（表示无需修复），不修改调用方原文。
        /// 这是「整章降级为纯文本」之前的最后一道修复，即使保守也不会让原本能显示的
        /// 章节变得更差——只有当前必然全丢的章节才会用到它。
        /// </summary>
        public static string? TryRepairWellFormedness(string xhtml)
        {
            if (string.IsNullOrEmpty(xhtml) || IsWellFormed(xhtml)) return null;
            var repaired = BalanceTags(xhtml);
            if (ReferenceEquals(repaired, xhtml) || !IsWellFormed(repaired)) return null;
            return repaired;
        }

        private static bool IsWellFormed(string text)
        {
            try { XDocument.Parse(text); return true; }
            catch { return false; }
        }

        private static int FindTagEnd(string text, int start)
        {
            char quote = '\0';
            for (int j = start; j < text.Length; j++)
            {
                char c = text[j];
                if (quote != '\0') { if (c == quote) quote = '\0'; continue; }
                if (c is '"' or '\'') { quote = c; continue; }
                if (c == '>') return j;
            }
            return -1;
        }

        private static string BalanceTags(string text)
        {
            var sb = new StringBuilder(text.Length + 64);
            var stack = new List<string>();
            int i = 0;
            while (i < text.Length)
            {
                if (text[i] != '<') { sb.Append(text[i++]); continue; }
                if (i + 4 <= text.Length && string.CompareOrdinal(text, i, "<!--", 0, 4) == 0)
                {
                    int e = text.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    e = e < 0 ? text.Length : e + 3;
                    sb.Append(text, i, e - i); i = e; continue;
                }
                if (IsCDataStart(text, i))
                {
                    int e = text.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                    e = e < 0 ? text.Length : e + 3;
                    sb.Append(text, i, e - i); i = e; continue;
                }
                if (i + 2 <= text.Length && text[i + 1] == '?')
                {
                    int e = text.IndexOf("?>", i + 2, StringComparison.Ordinal);
                    e = e < 0 ? text.Length : e + 2;
                    sb.Append(text, i, e - i); i = e; continue;
                }
                if (IsDoctypeStart(text, i))
                {
                    int e = SkipDoctype(text, i + 9);
                    sb.Append(text, i, e - i); i = e; continue;
                }

                int gt = FindTagEnd(text, i + 1);
                if (gt < 0) { sb.Append(text[i++]); continue; }
                var content = text.AsSpan(i + 1, gt - i - 1);
                bool closing = content.Length > 0 && content[0] == '/';
                var nameSpan = closing ? content[1..] : content;
                int n = 0;
                while (n < nameSpan.Length && (char.IsLetterOrDigit(nameSpan[n]) ||
                       nameSpan[n] is ':' or '_' or '-')) n++;
                var name = nameSpan[..n].ToString();
                bool selfClosing = content.Length > 0 && content[^1] == '/';
                if (name.Length == 0 || selfClosing || HtmlVoidElements.Contains(name))
                {
                    sb.Append(text, i, gt - i + 1); i = gt + 1; continue;
                }

                if (closing)
                {
                    int found = -1;
                    for (int k = stack.Count - 1; k >= 0; k--)
                        if (string.Equals(stack[k], name, StringComparison.OrdinalIgnoreCase))
                        { found = k; break; }
                    if (found < 0) { i = gt + 1; continue; } // 孤立结束标签：丢弃
                    for (int k = stack.Count - 1; k > found; k--)
                    { sb.Append("</").Append(stack[k]).Append('>'); stack.RemoveAt(k); }
                    stack.RemoveAt(found);
                    sb.Append(text, i, gt - i + 1); i = gt + 1; continue;
                }

                if (stack.Count > 0 && HtmlAutoCloseTags.Contains(name))
                {
                    int top = stack.Count - 1;
                    if (string.Equals(stack[top], name, StringComparison.OrdinalIgnoreCase))
                    { sb.Append("</").Append(stack[top]).Append('>'); stack.RemoveAt(top); }
                }
                stack.Add(name);
                sb.Append(text, i, gt - i + 1);
                i = gt + 1;
            }
            for (int k = stack.Count - 1; k >= 0; k--)
                sb.Append("</").Append(stack[k]).Append('>');
            return sb.ToString();
        }

        private static string EscapeXml(string text) =>
            System.Security.SecurityElement.Escape(text) ?? "";

        /// <summary>该位置是否为 CDATA 段开头（越界时安全返回 false）。</summary>
        private static bool IsCDataStart(string text, int index) =>
            index + 9 <= text.Length &&
            string.CompareOrdinal(text, index, "<![CDATA[", 0, 9) == 0;

        /// <summary>
        /// 与旧 "\\s+" → " " 正则等价的手写折叠：无空白的文本节点直接返回原串
        /// （零分配），连续空白折叠为一个空格。每个 XText / 每个 ruby 都会调用，
        /// 是拼音章节里调用次数最多的函数。
        /// </summary>
        public static string NormalizeText(string text)
        {
            if (string.IsNullOrEmpty(text)) return text ?? "";
            int i = 0;
            while (i < text.Length && !char.IsWhiteSpace(text[i])) i++;
            if (i >= text.Length) return text;

            var sb = new StringBuilder(text.Length);
            sb.Append(text, 0, i);
            bool pendingSpace = false;
            for (; i < text.Length; i++)
            {
                char c = text[i];
                if (IsLayoutSpace(c))
                {
                    // &nbsp; / &emsp; 等排版空格原样保留，不参与普通空白折叠
                    sb.Append(c);
                    pendingSpace = false;
                }
                else if (char.IsWhiteSpace(c))
                {
                    if (pendingSpace) continue;
                    sb.Append(' ');
                    pendingSpace = true;
                }
                else
                {
                    sb.Append(c);
                    pendingSpace = false;
                }
            }
            return sb.ToString();
        }

        /// <summary>排版空格：由 HTML 空白类实体还原出的空格，以及中文实体书常用的
        /// 字面全角空格 U+3000（&amp;#x3000;）。必须原样保留其字形宽度：
        /// 段首两个 U+3000 就是作者写下的两字首行缩进，折叠成半角空格后只剩一点点。</summary>
        private static bool IsLayoutSpace(char c) =>
            c is '\u00A0' or '\u2002' or '\u2003' or '\u2007' or '\u2009' or '\u202F' or '\u3000';
    }

    /// <summary>
    /// 作者为插图指定的显示尺寸（DIP）。来自 HTML width/height 属性、内联 style
    /// 或外部 CSS 的 width/height（max-width/max-height 折叠为同轴上限）。
    /// null 轴 = 未指定。排版引擎据此把高分辨率插图收窄到作者意图的尺寸
    /// （只缩不放大），否则按原图像素尺寸撑满栏宽——装饰性小图（分隔点、
    /// 题花）会被排成巨图。
    /// </summary>
    public readonly record struct ImageSizeHint(double? Width, double? Height);

}
