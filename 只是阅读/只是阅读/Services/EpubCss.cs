using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace 只是阅读.Services
{
    /// <summary>
    /// 轻量 EPUB 样式表解析器：支持类选择器（.cls）、标签选择器（p/body）、
    /// 标签+类（p.cls）、id 选择器与后代选择器链，以及常见排版属性的读取。
    /// @font-face 单独提取；屏幕适用的 @media/@supports 解包后参与级联，
    /// 打印/不兼容 at 规则整块丢弃（见 StripAtRuleBlocks）。不支持伪类与
    /// 属性选择器；不做完整 CSS 引擎，只覆盖电子书排版实际使用的属性。
    /// </summary>
    public sealed class EpubCss
    {
        private sealed class Rule
        {
            // CSS class 名按规范大小写敏感；标签名与属性名才忽略大小写
            public HashSet<string> Classes = new(StringComparer.Ordinal);
            public string? Tag;
            /// <summary>id 选择器（如 #content）：按元素 id 精确匹配。</summary>
            public string? Id;
            public Dictionary<string, string> Decls = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>带 !important 的属性名集合。级联时 important 声明不可被普通声明覆盖。</summary>
            public HashSet<string> Important = new(StringComparer.OrdinalIgnoreCase);
            /// <summary>特异性（id=100、class=10、tag=1）：同一档内特异性高的规则胜出。</summary>
            public int Specificity;
            /// <summary>规则在样式表中的出现次序，用于跨分桶稳定级联。</summary>
            public int SourceOrder;
            /// <summary>完整选择器链（从左到右，含后代/子代组合符分隔出的每一级）。
            /// null = 该规则无法精确匹配（选择器含不支持的级），<see cref="MatchExact"/>
            /// 对其永不命中。 <see cref="Match"/> 的近似匹配只看最后一级；图片尺寸
            /// 这类“误伤全体图片”代价高的属性必须用 <see cref="MatchExact"/>
            /// 按完整链精确匹配。</summary>
            public List<Compound>? Chain;
            /// <summary>选择器是否含组合符（多级）。单级规则可以只看最后一级；
            /// 多级规则必须按完整链匹配，否则“.poem p{...}”会作用到全书所有 p。</summary>
            public bool MultiLevel;
        }

        /// <summary>一级复合选择器：标签 + 若干类 + 至多一个 id（* 为通用级）。</summary>
        private sealed class Compound
        {
            public bool Universal;
            public string? Tag;
            public HashSet<string> Classes = new(StringComparer.Ordinal);
            public string? Id;
            /// <summary>与左侧相邻级的组合符：true = 子代（&gt;，必须直接父级），
            /// false = 后代（空格，任意祖先）。</summary>
            public bool ChildCombinator;
        }

        // —— 规则索引（严格保持旧版合并语义：先应用全部“纯标签规则”（样式表顺序），
        //     再应用全部“带类规则”（样式表顺序，同层后者覆盖前者）——
        /// <summary>纯标签规则按标签名分桶（桶内保持样式表先后顺序）。</summary>
        private readonly Dictionary<string, List<Rule>> _tagRules =
            new(StringComparer.OrdinalIgnoreCase);
        /// <summary>全部带类规则（含“标签+类”），按样式表顺序保存。</summary>
        private readonly List<Rule> _classRules = new();
        /// <summary>类名 → 带类规则在 <see cref="_classRules"/> 中的下标（各桶内下标递增）。</summary>
        private readonly Dictionary<string, List<int>> _classIndex =
            new(StringComparer.Ordinal);
        /// <summary>id 规则按 id 名分桶（桶内保持样式表顺序）。</summary>
        private readonly Dictionary<string, List<Rule>> _idRules =
            new(StringComparer.Ordinal);
        /// <summary>全部规则（含完整选择器链），按样式表顺序——供 <see cref="MatchExact"/> 精确匹配。</summary>
        private readonly List<Rule> _allRules = new();
        /// <summary>按特异性稳定排序的全表副本（MatchExact 每元素遍历，避免重复排序分配）。</summary>
        private List<Rule> _allRulesSorted = new();

        /// <summary>@font-face 声明列表：同一族名可能有多个 URL（不同字重/变体/章节），
        /// 只记录不加载 IO，由 EpubBookSource 在首次遇到该样式表时按需解压并注册。</summary>
        private readonly List<(string Family, string Url, string Weight, string Style)> _fontFaces = new();
        public IReadOnlyList<(string Family, string Url, string Weight, string Style)> FontFaces => _fontFaces;

        private static readonly Regex FontFaceDeclRegex = new(
            @"(font-family|src|font-weight|font-style)\s*:\s*([^;}]+)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, CssRegexTimeout);
        private static readonly Regex FontFaceUrlRegex = new(
            @"url\(\s*['""]?([^'"")]+)['""]?\s*\)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled, CssRegexTimeout);

        /// <summary>
        /// MatchExact 结果缓存：同一元素在 IsHidden / IsBlockLevel / GetImageSizeHint
        /// 里被查询多次，每次都要三次全表遍历 + 祖先回溯（并 new HashSet）。
        /// 条目挂在 XElement 上随 DOM 一起回收，不延长章节文档生命周期。
        /// </summary>
        private sealed class MatchEntry
        {
            public bool Computed;
            public Dictionary<string, string>? Decls;
        }
        private readonly ConditionalWeakTable<XElement, MatchEntry> _exactCache = new();

        /// <summary>
        /// 普通样式匹配结果缓存：同一章在一次会话里会被解析 2~5 次（首屏前缀、
        /// 整章补齐、目录/后台测量），日文书又常「每字一个 span/ruby」，元素数是
        /// 普通书的数倍。每次重新收集命中规则并合并声明是纯 CPU 浪费：结果只取决于
        /// 元素与已固定的样式表，挂在 XElement 上随 DOM 回收，可安全跨解析复用。
        /// 结果字典只被读取（ApplyCssToStyle 等），不会被调用方改写。
        /// </summary>
        private readonly ConditionalWeakTable<XElement, MatchEntry> _matchCache = new();

        /// <summary>class 属性拆分结果按元素缓存（Match 与 MatchExact 共用）。</summary>
        private sealed class ClassEntry
        {
            public bool Computed;
            public string[] Classes = Array.Empty<string>();
        }
        private static readonly ConditionalWeakTable<XElement, ClassEntry> ClassCache = new();

        private int RuleCount =>
            _classRules.Count + _idRules.Values.Sum(v => v.Count) +
            _tagRules.Values.Sum(v => v.Count);

        /// <summary>所有 CSS 正则的统一超时：解析在 UI 线程执行，恶意/损坏样式表
        /// 造成的灾难性回溯必须表现为「样式解析失败」，而不是卡死整个窗口。
        ///
        /// 必须是属性而不是静态字段：静态字段按声明顺序初始化，本文件里
        /// FontFaceDeclRegex / FontFaceUrlRegex 声明在 RulePattern 之前；字段形式会让
        /// 它们先读到 default(TimeSpan) = 0，而 Regex 不接受零超时，于是抛
        /// ArgumentOutOfRangeException、整个类型初始化失败（表现为所有章节加载失败）。
        /// 属性在调用时求值，与声明位置无关。</summary>
        private static TimeSpan CssRegexTimeout => TimeSpan.FromMilliseconds(500);

        private static readonly Regex RulePattern =
            new(@"([^{}]+)\{([^{}]*)\}", RegexOptions.Compiled, CssRegexTimeout);
        /// <summary>线性移除 CSS 注释：遇到 /* 直接跳到其后第一个 */，未闭合时截断剩余文本。
        /// 替代 /\*.*?\*/ 惰性正则——后者在大量未闭合注释上会产生 O(n²) 回溯。</summary>
        private static string StripComments(string css)
        {
            if (css.IndexOf("/*", StringComparison.Ordinal) < 0) return css;
            var sb = new System.Text.StringBuilder(css.Length);
            int i = 0;
            while (i < css.Length)
            {
                if (i + 1 < css.Length && css[i] == '/' && css[i + 1] == '*')
                {
                    int end = css.IndexOf("*/", i + 2, StringComparison.Ordinal);
                    if (end < 0) break;
                    i = end + 2;
                    continue;
                }
                sb.Append(css[i++]);
            }
            return sb.ToString();
        }
        private static readonly Regex ImportantPattern =
            new(@"!\s*important\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled);
        private static readonly Regex TagNamePattern =
            new("^[a-z][a-z0-9]*$", RegexOptions.Compiled);

        /// <summary>
        /// 按组合符拆分选择器链：返回每段复合选择器及「与左侧相邻段」的组合符
        ///（true = 子代 '&gt;'，false = 后代空格）。'+' / '~' 兄弟组合符不支持，
        /// 返回 null 让整条规则不可解析——绝不退化成后代/最后一级的宽匹配。
        /// 旧实现用正则一次性切分，组合符信息全部丢失，'>' 被当作后代处理。
        /// </summary>
        private static List<(string Part, bool Child)>? SplitSelectorChain(string sel)
        {
            var parts = new List<(string Part, bool Child)>();
            int start = 0;
            bool pendingChild = false;
            for (int i = 0; i < sel.Length; i++)
            {
                char c = sel[i];
                if (c != ' ' && c != '\t' && c != '\r' && c != '\n' &&
                    c != '>' && c != '+' && c != '~')
                    continue;
                int runStart = i;
                bool runChild = false;
                while (i < sel.Length &&
                       (sel[i] == ' ' || sel[i] == '\t' || sel[i] == '\r' ||
                        sel[i] == '\n' || sel[i] == '>' || sel[i] == '+' || sel[i] == '~'))
                {
                    if (sel[i] == '+' || sel[i] == '~') return null;
                    if (sel[i] == '>') runChild = true;
                    i++;
                }
                var part = sel[start..runStart].Trim();
                if (part.Length == 0) return null;
                parts.Add((part, pendingChild));
                pendingChild = runChild;
                start = i;
                i--; // 恢复 for 循环的 ++，从组合符之后继续扫描
            }
            var last = sel[start..].Trim();
            if (last.Length == 0) return null;
            parts.Add((last, pendingChild));
            return parts;
        }

        /// <summary>解析一段或多段拼接的 CSS 文本；无有效规则时返回 null。</summary>
        public static EpubCss? Parse(string css)
        {
            if (string.IsNullOrWhiteSpace(css)) return null;
            // 整包样式表由多份 CSS 拼接而成，单文件的大小限制挡不住总量：
            // 超限截断 + 正则超时都退化为「无样式表」，绝不让 UI 线程卡在解析里。
            const int MaxCssChars = 4 * 1024 * 1024;
            if (css.Length > MaxCssChars)
            {
                App.Trace($"CSS too large ({css.Length} chars), truncated to {MaxCssChars}");
                css = css[..MaxCssChars];
            }
            try { return ParseCore(css); }
            catch (System.Text.RegularExpressions.RegexMatchTimeoutException)
            {
                App.Trace("CSS parse timed out, fallback to default style");
                return null;
            }
        }

        private static EpubCss? ParseCore(string css)
        {
            var sheet = new EpubCss();

            // 去掉注释，避免把注释里的大括号/属性误当规则
            css = StripComments(css);

            // 先单独提取 @font-face（旧实现整块丢弃，书内嵌字体完全不生效），
            // 再按原逻辑移除其余 at 规则，保证级联解析行为不变。
            ExtractFontFaces(css, sheet._fontFaces);

            // 先整体移除 @media/@supports/@page 等 at 规则块：旧实现靠正则逐段匹配，
            // 无法处理嵌套大括号，@media 内的声明会被拆成外层规则的残留片段，
            // 既可能误应用，也会漏掉真正的媒体查询语义。本阅读器只面向屏幕排版，
            // 丢弃这些块是最安全的近似（@media print 也不应影响屏幕显示）。
            css = StripAtRuleBlocks(css);

            foreach (System.Text.RegularExpressions.Match m in RulePattern.Matches(css))
            {
                var selectorText = m.Groups[1].Value;
                var body = m.Groups[2].Value;
                // 残留的 at 规则头部片段，忽略
                if (selectorText.Contains('@')) continue;

                var decls = ParseDecls(body, out var importantKeys);
                if (decls.Count == 0) continue;

                foreach (var rawSel in selectorText.Split(','))
                {
                    var sel = rawSel.Trim();
                    if (sel.Length == 0 || sel == "*") continue;
                    // 拆分复合选择器链（保留每级与左侧的组合符：空格=后代，'>'=子代）
                    var parts = SplitSelectorChain(sel);
                    // 选择器链长度上限：超长链会让 ChainMatches 递归组合爆炸 / 栈溢出，
                    // 且没有任何现实 EPUB 需要 8 级以上后代选择器
                    if (parts == null || parts.Count > 8) continue;
                    var last = parts[^1].Part;
                    var rule = ParseSelector(last);
                    if (rule == null) continue;
                    rule.Decls = decls;
                    rule.Important = importantKeys;
                    rule.MultiLevel = parts.Count > 1;
                    // 完整选择器链：每一级都能解析才收录（含后代/子代选择器）。
                    // 任一级解析失败（伪类/属性选择器等）时该规则在 Match/MatchExact
                    // 中永不命中——绝不退化为“最后一级”的宽匹配，否则
                    // “.box img{width:20px}”之类的规则会误伤全书所有图片。
                    var chain = new List<Compound>();
                    bool chainOk = true;
                    foreach (var (partText, child) in parts)
                    {
                        var c = ParseCompound(partText);
                        if (c == null) { chainOk = false; break; }
                        c.ChildCombinator = child;
                        chain.Add(c);
                    }
                    rule.Chain = chainOk && chain.Count > 0 ? chain : null;
                    sheet.AddRule(rule);
                }
            }

            if (sheet.RuleCount == 0 && sheet._fontFaces.Count == 0) return null;
            sheet.FinishSorting();
            return sheet;
        }

        /// <summary>
        /// 从 CSS 顶层扫描 @font-face 块，记录族名与首个 url(...)。
        /// 不打开 zip、不写文件；字体字节的读取与注册由书源按需完成，
        /// 打开书籍时不会为了可能用不到的字体付出 IO。
        /// </summary>
        private static void ExtractFontFaces(string css,
            List<(string Family, string Url, string Weight, string Style)> into)
        {
            int i = 0;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                int at = css.IndexOf("@font-face", i, StringComparison.OrdinalIgnoreCase);
                if (at < 0) return;
                int open = css.IndexOf('{', at + 10);
                if (open < 0) return;
                int close = css.IndexOf('}', open + 1);
                if (close < 0) return;
                i = close + 1;

                string? family = null, src = null;
                string weight = "400", style = "normal";
                foreach (System.Text.RegularExpressions.Match m in
                         FontFaceDeclRegex.Matches(css[(open + 1)..close]))
                {
                    var declKey = m.Groups[1].Value.Trim().ToLowerInvariant();
                    var value = m.Groups[2].Value.Trim();
                    if (declKey == "font-family") family = value;
                    else if (declKey == "src") src = value;
                    else if (declKey == "font-weight") weight = NormalizeFontWeight(value);
                    else if (declKey == "font-style") style = NormalizeFontStyle(value);
                }
                if (string.IsNullOrEmpty(family) || string.IsNullOrEmpty(src)) continue;
                var um = FontFaceUrlRegex.Match(src);
                if (!um.Success) continue;
                // font-family 允许 fallback 列表（"MyFont", sans-serif）：
                // 查找端只取第一项，注册键必须与之完全一致，否则内嵌字体永远命中不到。
                var name = family.Split(',')[0].Trim().Trim('"', '\'').Trim();
                var url = um.Groups[1].Value.Trim();
                if (name.Length == 0 || url.Length == 0) continue;
                // 同章可能重复声明同一 URL；族名大小写不敏感，URL 保持原样区分。
                var fontKey = name.ToLowerInvariant() + "\u0000" + url +
                              "\u0000" + weight + "\u0000" + style;
                if (seen.Add(fontKey)) into.Add((name, url, weight, style));
            }
        }

        private static string NormalizeFontWeight(string value)
        {
            var v = value.Trim().ToLowerInvariant();
            if (v == "bold") return "700";
            if (v == "normal") return "400";
            return int.TryParse(v, out int n) && n >= 100 && n <= 900
                ? n.ToString()
                : "400";
        }

        private static string NormalizeFontStyle(string value)
        {
            var v = value.Trim().ToLowerInvariant();
            return v is "italic" or "oblique" ? "italic" : "normal";
        }

        /// <summary>按特异性稳定排序一份全表副本（同特异性仍保持样式表顺序）。</summary>
        private void FinishSorting() =>
            _allRulesSorted = _allRules.OrderBy(r => r.Specificity).ToList();

        /// <summary>
        /// 移除顶层 at 规则（@media/@supports/@import/@charset 等）。
        /// 必须按 CSS 词法扫描而不是“找下一个大括号”：@import/@charset 是无块语句，
        /// 若从 @ 一直删到其后第一条规则的 “{...}”，紧随 @import 的正常规则会被整条吞掉。
        /// 这里只在顶层（大括号深度 0）识别 @；字符串与注释内的字符不参与结构判断，
        /// 无块语句删到顶层分号，有块语句删到配对的大括号为止。
        /// </summary>
        private static string StripAtRuleBlocks(string css)
        {
            if (css.IndexOf('@') < 0) return css;
            var sb = new System.Text.StringBuilder(css.Length);
            int i = 0;
            int depth = 0;
            while (i < css.Length)
            {
                char c = css[i];
                if (c == '/' && i + 1 < css.Length && css[i + 1] == '*')
                {
                    // 注释整体保留（Parse 已先去注释，这里只防御未预处理的调用）
                    int end = css.IndexOf("*/", i + 2);
                    int stop = end < 0 ? css.Length : end + 2;
                    sb.Append(css, i, stop - i);
                    i = stop;
                    continue;
                }
                if (c is '"' or '\'')
                {
                    int end = SkipCssString(css, i);
                    sb.Append(css, i, end - i);
                    i = end;
                    continue;
                }
                if (c == '{') { depth++; sb.Append(c); i++; continue; }
                if (c == '}') { if (depth > 0) depth--; sb.Append(c); i++; continue; }
                if (c == '@' && depth == 0)
                {
                    int end = SkipAtRule(css, i);
                    if (TryUnwrapAtRule(css[i..end], out var inner))
                        sb.Append(inner);
                    i = end;
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        /// <summary>屏幕媒体查询/功能查询解包：只展开明确适用于屏幕的 @media，
        /// @supports 只展开非 not 形式；其余 at 规则仍整块丢弃，行为与旧版一致。
        /// @media 的 only/not 前缀需先剥离再判断：not 对整条查询的屏幕适用性取反
        ///（not screen 不适用屏幕，not print 适用屏幕）。</summary>
        private static bool TryUnwrapAtRule(string segment, out string inner)
        {
            inner = "";
            int brace = FindTopLevelBrace(segment);
            if (brace < 0) return false;
            int close = segment.LastIndexOf('}');
            if (close <= brace) return false;
            var head = segment[..brace].TrimStart();
            bool eligible;
            if (head.StartsWith("@media", StringComparison.OrdinalIgnoreCase))
            {
                eligible = MediaQueryApplies(head[6..].Trim());
            }
            else if (head.StartsWith("@supports", StringComparison.OrdinalIgnoreCase))
            {
                var query = head[9..].Trim().ToLowerInvariant();
                eligible = !query.StartsWith("not ", StringComparison.Ordinal) &&
                           !query.StartsWith("not(", StringComparison.Ordinal);
            }
            else eligible = false;
            if (!eligible) return false;
            // 递归处理内部可能嵌套的 at 规则；这里只保留声明规则。
            inner = StripAtRuleBlocks(segment[(brace + 1)..close]);
            return true;
        }

        /// <summary>
        /// 判断 @media 查询（逗号列表为“或”）在当前阅读环境下是否成立。
        /// 只展开能明确判定的条件：屏幕类型、prefers-color-scheme（结合当前主题）。
        /// 无法判定的特性（宽度/方向/hover 等）使该分支失效而不是一律展开——
        /// 旧实现只要分支里出现 '(' 就展开，导致 (prefers-color-scheme: dark)
        /// 的深色规则被套到浅色主题上。
        /// </summary>
        private static bool MediaQueryApplies(string query)
        {
            foreach (var rawBranch in query.Split(','))
            {
                var branch = rawBranch.Trim().ToLowerInvariant();
                if (branch.Length == 0) continue;
                bool negated = false;
                if (branch.StartsWith("only ", StringComparison.Ordinal))
                    branch = branch[5..].TrimStart();
                if (branch.StartsWith("not ", StringComparison.Ordinal))
                {
                    negated = true;
                    branch = branch[4..].TrimStart();
                }
                else if (branch.StartsWith("not(", StringComparison.Ordinal))
                {
                    negated = true;
                    branch = branch[3..].TrimStart();
                }
                var (decidable, applies) = EvaluateMediaBranch(branch);
                if (!decidable) continue; // 不可判定的分支不当作命中
                if (negated ? !applies : applies) return true;
            }
            return false;
        }

        /// <summary>把任意 CSS 空白折叠成单个半角空格。合法媒体查询允许在 and 两侧
        /// 换行或用制表符，若只按字面 " and " 切分会整块误判为不适用。</summary>
        private static string CollapseMediaWhitespace(string branch)
        {
            var sb = new System.Text.StringBuilder(branch.Length);
            bool pendingSpace = false;
            foreach (var c in branch)
            {
                if (char.IsWhiteSpace(c)) { pendingSpace = true; continue; }
                if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
                sb.Append(c);
            }
            return sb.ToString();
        }

        /// <summary>求值单条媒体查询（媒体类型 + and 连接的若干特性）。</summary>
        private static (bool Decidable, bool Applies) EvaluateMediaBranch(string branch)
        {
            bool applies = true;
            bool any = false;
            foreach (var raw in CollapseMediaWhitespace(branch)
                         .Split(" and ", StringSplitOptions.RemoveEmptyEntries))
            {
                var token = raw.Trim();
                if (token.Length == 0) continue;
                any = true;
                if (token.StartsWith('('))
                {
                    var (decidable, value) = EvaluateMediaFeature(token);
                    if (!decidable) return (false, false);
                    applies &= value;
                }
                else
                {
                    // 媒体类型：本阅读器只在屏幕上显示
                    if (token is "all" or "screen") continue;
                    return (true, false); // print / speech / handheld 等一律不适用
                }
            }
            return any ? (true, applies) : (false, false);
        }

        /// <summary>求值单个媒体特性：只支持能结合阅读器状态判定的少数特性。</summary>
        private static (bool Decidable, bool Applies) EvaluateMediaFeature(string token)
        {
            if (token.Length < 2 || token[^1] != ')') return (false, false);
            var body = token[1..^1].Trim();
            if (body.Length == 0) return (false, false);
            int colon = body.IndexOf(':');
            if (colon < 0)
            {
                // 布尔特性：color 恒真（阅读器是彩色屏），其余不判定
                return body.ToLowerInvariant() switch
                {
                    "color" => (true, true),
                    "monochrome" => (true, false),
                    _ => (false, false)
                };
            }
            var name = body[..colon].Trim().ToLowerInvariant();
            var value = body[(colon + 1)..].Trim().ToLowerInvariant();
            if (name == "prefers-color-scheme")
            {
                bool dark = ReaderSettings.Current.ThemeIndex == 1;
                return value switch
                {
                    "dark" => (true, dark),
                    "light" => (true, !dark),
                    _ => (false, false)
                };
            }
            // 宽度/方向/hover 等依赖真实视口或输入设备，静态解析阶段无法可靠判定：
            // 保持不展开（宁可少应用一条媒体规则，也不把桌面版式套到分页栏上）。
            return (false, false);
        }

        private static int FindTopLevelBrace(string css)
        {
            int paren = 0;
            for (int i = 0; i < css.Length; i++)
            {
                char c = css[i];
                if (c == '/' && i + 1 < css.Length && css[i + 1] == '*')
                {
                    int end = css.IndexOf("*/", i + 2);
                    i = end < 0 ? css.Length : end + 1;
                    continue;
                }
                if (c is '"' or '\'') { i = SkipCssString(css, i) - 1; continue; }
                if (c == '(') paren++;
                else if (c == ')') { if (paren > 0) paren--; }
                else if (c == '{' && paren == 0) return i;
            }
            return -1;
        }

        /// <summary>跳过一段字符串（含引号，处理反斜杠转义），返回结束位置之后的下标。</summary>
        private static int SkipCssString(string css, int quoteIndex)
        {
            char quote = css[quoteIndex];
            int i = quoteIndex + 1;
            while (i < css.Length)
            {
                char c = css[i];
                if (c == '\\') { i += 2; continue; }
                if (c == quote) return i + 1;
                i++;
            }
            return css.Length;
        }

        /// <summary>跳过一个顶层 at 规则：无块语句到分号，有块语句到配对的大括号。</summary>
        private static int SkipAtRule(string css, int atIndex)
        {
            int i = atIndex + 1;
            int blockDepth = 0; // 已进入 at 规则块后的内部大括号深度
            int parenDepth = 0; // 预声明里的括号深度：url(data:...) 内的分号/大括号不算结构
            while (i < css.Length)
            {
                char c = css[i];
                if (c == '/' && i + 1 < css.Length && css[i + 1] == '*')
                {
                    int end = css.IndexOf("*/", i + 2);
                    i = end < 0 ? css.Length : end + 2;
                    continue;
                }
                if (c is '"' or '\'') { i = SkipCssString(css, i); continue; }
                if (c == '(') { parenDepth++; i++; continue; }
                if (c == ')') { if (parenDepth > 0) parenDepth--; i++; continue; }
                if (c == '{' && parenDepth == 0) { blockDepth++; i++; continue; }
                if (c == '}')
                {
                    if (parenDepth > 0) { i++; continue; }
                    if (blockDepth == 0) return i; // 不属于 at 规则的游离右括号，交回主循环
                    blockDepth--;
                    i++;
                    if (blockDepth == 0) return i; // at 规则块结束
                    continue;
                }
                if (c == ';' && blockDepth == 0 && parenDepth == 0)
                    return i + 1; // @import/@charset 等无块语句
                i++;
            }
            return css.Length;
        }

        /// <summary>把规则放入对应索引桶，保持样式表中的解析先后顺序。</summary>
        private void AddRule(Rule rule)
        {
            // 特异性：id(100) > class 数量(10/个) > tag(1)。同档内后出现者胜出，
            // 由应用顺序（样式表顺序）保证。只按「标签 < 类 < id」三档分桶不够：
            // 同一档里 .a.b 会被 .c 覆盖，与 CSS 级联相反。
            rule.Specificity = ComputeSpecificity(rule);
            rule.SourceOrder = _allRules.Count;
            // 完整链索引（供 MatchExact 精确匹配，与下面的近似索引并行）
            _allRules.Add(rule);

            // id 规则按 id 分桶：id 特异性最高，且绝不能落进“无类规则”桶
            // （后者按标签名索引，id 规则没有标签会取到空键）。
            if (rule.Id != null)
            {
                GetValueOrCreate(_idRules, rule.Id).Add(rule);
                return;
            }

            if (rule.Classes.Count == 0)
            {
                // 组合选择器最后一级是通用选择器（".calibre *{...}"）时，
                // ParseCompound("*") 只给出 Universal 标记，Tag/Classes/Id 全为空。
                // 该规则已保存在 _allRules 中供 MatchExact 使用，绝不能把 null 当字典键。
                if (rule.Tag is null) return;
                var bucket = GetValueOrCreate(_tagRules, rule.Tag);
                bucket.Add(rule);
                return;
            }

            int index = _classRules.Count;
            _classRules.Add(rule);
            foreach (var c in rule.Classes)
                GetValueOrCreate(_classIndex, c).Add(index);
        }

        /// <summary>按完整选择器链计算特异性：#toc p 必须比后面的 p 更高。
        /// 链解析失败时退回最后一级，至少保持原有单级规则的行为。</summary>
        private static int ComputeSpecificity(Rule rule)
        {
            if (rule.Chain == null || rule.Chain.Count == 0)
                return (rule.Id != null ? 100 : 0) +
                       rule.Classes.Count * 10 +
                       (rule.Tag != null ? 1 : 0);
            int score = 0;
            foreach (var c in rule.Chain)
            {
                if (c.Id != null) score += 100;
                score += c.Classes.Count * 10;
                if (c.Tag != null) score += 1;
            }
            return score;
        }

        /// <summary>字典中不存在键时创建并加入空列表，返回该桶。</summary>
        private static List<T> GetValueOrCreate<TKey, T>(
            Dictionary<TKey, List<T>> dict, TKey key) where TKey : notnull
        {
            if (!dict.TryGetValue(key, out var bucket))
            {
                bucket = new List<T>();
                dict[key] = bucket;
            }
            return bucket;
        }

        private static Rule? ParseSelector(string sel)
        {
            // 直接复用 ParseCompound：标签 / 类 / id 可任意顺序混合（#id、p#id、
            // .a#b、p.a#b），并拒绝伪类/属性选择器等不支持形态。
            // 旧实现遇到 ‘#’ 即截断，导致 “#content{...}” 变成空选择器整条被丢弃。
            var compound = ParseCompound(sel);
            if (compound == null) return null;
            var rule = new Rule { Tag = compound.Tag, Id = compound.Id };
            foreach (var c in compound.Classes) rule.Classes.Add(c);
            return rule;
        }

        /// <summary>
        /// 解析一级复合选择器（tag / .cls / #id / tag.cls.cls / *）。类与 id 可按
        /// 任意顺序混合（.a.b#c、p#x.y）。含伪类/伪元素/属性选择器时返回 null
        /// （本解析器不支持，调用方应放弃整条选择器）。
        /// </summary>
        private static Compound? ParseCompound(string sel)
        {
            sel = sel.Trim();
            if (sel.Length == 0) return null;
            if (sel == "*") return new Compound { Universal = true };
            if (sel.Contains(':') || sel.Contains('[')) return null;

            var c = new Compound();
            int pos = 0;
            while (pos < sel.Length && sel[pos] != '.' && sel[pos] != '#') pos++;
            var tagPart = sel[..pos];
            if (tagPart.Length > 0)
            {
                var tag = tagPart.ToLowerInvariant();
                if (!TagNamePattern.IsMatch(tag)) return null;
                c.Tag = tag;
            }
            while (pos < sel.Length)
            {
                char kind = sel[pos++];
                int start = pos;
                while (pos < sel.Length && sel[pos] != '.' && sel[pos] != '#') pos++;
                var name = sel[start..pos];
                if (name.Length == 0) return null;
                if (kind == '.') c.Classes.Add(name);
                else c.Id = name;
            }
            if (c.Tag == null && c.Classes.Count == 0 && c.Id == null) return null;
            return c;
        }

        /// <summary>
        /// 完整选择器链精确匹配：按选择器链逐级匹配元素及其祖先（后代组合符语义；
        /// + / ~ 的相邻要求忽略， EPUB 排版场景足够近似）。与 <see cref="Match"/> 的
        /// “只取最后一级”近似不同：这里若按最后一级近似，“.box img{width:20px}”
        /// 会被应用到全书所有图片上，把插图全缩成小图；“.box span{display:block}”
        /// 也会把全书 span 都升级成块级、打散段落结构。适用于图片 width/height、
        /// display 这类“误伤面大”的属性。合并顺序同样为先纯标签规则、后带类规则
        /// （类特异性更高）。
        /// </summary>
        public Dictionary<string, string>? MatchExact(XElement el)
        {
            if (_allRules.Count == 0 || el == null) return null;

            // 同一元素的精确匹配结果只算一次：日文书常「每字一个 span/ruby」，
            // 元素数是普通书的数倍，且每个元素被三个判定各查一次。
            var entry = _exactCache.GetValue(el, static _ => new MatchEntry());
            if (entry.Computed) return entry.Decls;

            var rules = _allRulesSorted.Count > 0 ? _allRulesSorted : _allRules;

            // 与 Match 保持一致的 tag → class → id 顺序：纯 id 规则 Classes 为空，
            // 若按 Classes.Count 划分会被当成最低特异性，导致图片尺寸/display 判定
            // 与文字样式给出相反结果。段内按特异性升序（同特异性仍是样式表顺序）。
            // 一次遍历分桶即可：原先把整张规则表扫描三遍，日文 EPUB 每字一个
            // span/ruby、元素数成倍增加，纯枚举与分类判定也是可观的开销。
            // 命中仍按 tag → class → id 拼接（段内保持样式表顺序），与三遍扫描
            // 的结果逐条一致；链匹配次数也保持不变。
            var hits = new List<Rule>();
            List<Rule>? classHits = null, idHits = null;
            foreach (var r in rules)
            {
                if (r.Id != null)
                {
                    if (ChainMatches(r.Chain, el)) (idHits ??= new List<Rule>()).Add(r);
                }
                else if (r.Classes.Count > 0)
                {
                    if (ChainMatches(r.Chain, el)) (classHits ??= new List<Rule>()).Add(r);
                }
                else if (ChainMatches(r.Chain, el))
                {
                    hits.Add(r);
                }
            }
            if (classHits != null) hits.AddRange(classHits);
            if (idHits != null) hits.AddRange(idHits);

            Dictionary<string, string>? merged = null;
            if (hits.Count > 0)
            {
                foreach (var r in hits) ApplyDecls(ref merged, r, onlyImportant: false);
                foreach (var r in hits) ApplyDecls(ref merged, r, onlyImportant: true);
            }
            entry.Decls = merged;
            entry.Computed = true;
            return merged;
        }

        /// <summary>完整选择器链是否命中该元素（自右向左，允许中间级跳过祖先层级）。</summary>
        private static bool ChainMatches(List<Compound>? chain, XElement el)
        {
            if (chain == null || chain.Count == 0) return false;
            // 记忆化「(层号, 元素) 已判定失败」：链匹配对每个祖先回溯，最坏是
            // 组合爆炸；畸形 XHTML（深嵌套 + 长后代选择器）足以让 UI 线程卡死。
            var visited = new HashSet<(int, XElement)>();
            return MatchFrom(chain, chain.Count - 1, el, visited);
        }

        private static bool MatchFrom(List<Compound> chain, int idx, XElement node,
            HashSet<(int, XElement)> visited)
        {
            if (!visited.Add((idx, node))) return false;
            if (!CompoundMatches(chain[idx], node)) return false;
            if (idx == 0) return true;
            // chain[idx].ChildCombinator 描述它与左侧一级的关系：
            // '>' 只允许直接父级；空格允许任意严格祖先（带回溯）。
            if (chain[idx].ChildCombinator)
                return node.Parent != null && MatchFrom(chain, idx - 1, node.Parent, visited);
            for (var anc = node.Parent; anc != null; anc = anc.Parent)
                if (MatchFrom(chain, idx - 1, anc, visited)) return true;
            return false;
        }

        private static bool CompoundMatches(Compound c, XElement el)
        {
            if (c.Universal) return true;
            if (c.Tag != null &&
                !el.Name.LocalName.Equals(c.Tag, StringComparison.OrdinalIgnoreCase))
                return false;
            if (c.Id != null &&
                !string.Equals(el.Attribute("id")?.Value, c.Id, StringComparison.Ordinal))
                return false;
            foreach (var cls in c.Classes)
            {
                // 链匹配会对每条规则的每一级祖先反复判定类名，复用按元素缓存的
                // class 拆分结果，避免日文 EPUB 深嵌套时的大量临时数组分配
                var own = ClassesOf(el);
                if (own.Length == 0) return false;
                bool found = false;
                foreach (var oc in own)
                    if (string.Equals(oc, cls, StringComparison.Ordinal))
                    { found = true; break; }
                if (!found) return false;
            }
            return true;
        }

        private static Dictionary<string, string> ParseDecls(string body,
            out HashSet<string> importantKeys)
        {
            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            importantKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int start = 0, depth = 0;
            char quote = '\0';
            // 引号 / url(...) 内的分号与冒号不参与切分，否则 data URI 会被切成垃圾声明
            for (int i = 0; i < body.Length; i++)
            {
                char c = body[i];
                if (quote != '\0')
                {
                    if (c == '\\') { i++; continue; }
                    if (c == quote) quote = '\0';
                    continue;
                }
                if (c is '"' or '\'') { quote = c; continue; }
                if (c is '(' or '{') { depth++; continue; }
                if (c is ')' or '}') { if (depth > 0) depth--; continue; }
                if (c == ';' && depth == 0)
                {
                    AddDecl(dict, importantKeys, body[start..i]);
                    start = i + 1;
                }
            }
            AddDecl(dict, importantKeys, body[start..]);
            return dict;
        }

        private static void AddDecl(Dictionary<string, string> dict, ISet<string> important,
            string pair)
        {
            int ci = -1, depth = 0;
            char quote = '\0';
            for (int i = 0; i < pair.Length; i++)
            {
                char c = pair[i];
                if (quote != '\0')
                {
                    if (c == '\\') { i++; continue; }
                    if (c == quote) quote = '\0';
                    continue;
                }
                if (c is '"' or '\'') { quote = c; continue; }
                if (c is '(' or '{') { depth++; continue; }
                if (c is ')' or '}') { if (depth > 0) depth--; continue; }
                if (c == ':' && depth == 0) { ci = i; break; }
            }
            if (ci <= 0) return;
            var key = pair[..ci].Trim().ToLowerInvariant();
            var raw = pair[(ci + 1)..].Trim();
            // !important 必须记下来参与级联：只剥离标记会让作者明确锁定的声明
            // 被后续任意低特异性规则覆盖
            bool isImportant = ImportantPattern.IsMatch(raw);
            var val = StripImportant(raw);
            if (key.Length > 0 && val.Length > 0)
            {
                // 同一规则内后续普通声明不能撤销前面的 !important
                if (!isImportant && dict.ContainsKey(key) && important.Contains(key)) return;
                dict[key] = val;
                if (isImportant) important.Add(key);
                else important.Remove(key);
            }
        }

        /// <summary>
        /// 去掉声明值末尾的 !important 标记（兼容 “! important” 等空白写法）。
        /// 标记本身必须剥离，否则 “14px !important” 无法通过长度/颜色解析；
        /// 而它带来的优先级由 <see cref="Rule.Important"/> 在合并阶段单独处理。
        /// </summary>
        private static string StripImportant(string value) =>
            ImportantPattern.Replace(value, "").Trim();

        /// <summary>
        /// 合并匹配某元素的全部声明：标签规则打底，类规则按样式表顺序覆盖
        /// （类选择器特异性高于标签选择器）。
        /// 规则在 Parse 时已按标签名/类名建好索引，此处只遍历与本元素相关的桶，
        /// 不再全表扫描样式表。
        /// 多级选择器（含空格/&gt;等组合符）必须按完整链匹配：旧实现只看最后一级，
        /// “.poem p{text-indent:0}”会把全书所有段落都改掉。单级选择器命中时
        /// 组合符链只有一级，走 ChainMatches 同样是精确的。
        /// </summary>
        public Dictionary<string, string>? Match(XElement el)
        {
            if (el == null) return null;
            var entry = _matchCache.GetValue(el, static _ => new MatchEntry());
            if (entry.Computed) return entry.Decls;

            var hits = CollectHits(el);
            Dictionary<string, string>? merged = null;
            if (hits.Count > 0)
            {
                // 普通声明先应用，!important 最后应用：作者用 !important 锁定的排版
                // 不能被后续任意低特异性规则覆盖
                foreach (var r in hits) ApplyDecls(ref merged, r, onlyImportant: false);
                foreach (var r in hits) ApplyDecls(ref merged, r, onlyImportant: true);
            }
            entry.Decls = merged;
            entry.Computed = true;
            return merged;
        }

        /// <summary>收集命中元素的规则：标签规则 → 类规则（特异性升序）→ id 规则（特异性升序）。
        /// 同特异性保持样式表顺序（类规则用下标、id 桶用稳定 OrderBy）。</summary>
        private List<Rule> CollectHits(XElement el)
        {
            var hits = new List<Rule>();
            string t = el.Name.LocalName.ToLowerInvariant();

            if (_tagRules.TryGetValue(t, out var tagBucket))
                foreach (var r in tagBucket)
                    if (RuleApplies(r, el)) hits.Add(r);

            // 第二段：带类规则（特异性高于标签）。收集元素任一类名桶里的候选，
            // 元素通常只有 1~3 个类、候选很少，用列表去重避免 HashSet 分配。
            var classes = ClassesOf(el);
            if (classes.Length > 0)
            {
                List<int>? candidates = null;
                HashSet<int>? seen = null;
                for (int i = 0; i < classes.Length; i++)
                {
                    if (!_classIndex.TryGetValue(classes[i], out var bucket)) continue;
                    foreach (var idx in bucket)
                    {
                        candidates ??= new List<int>();
                        seen ??= new HashSet<int>();
                        // 旧版 List.Contains 是 O(规则数) 的线性查重，
                        // 类名密集的日文 EPUB 里这一层会退化成平方复杂度
                        if (seen.Add(idx)) candidates.Add(idx);
                    }
                }
                if (candidates != null)
                {
                    // 特异性低的先应用、高的后覆盖；同特异性按样式表顺序（下标）
                    candidates.Sort((a, b) =>
                    {
                        int c = _classRules[a].Specificity.CompareTo(_classRules[b].Specificity);
                        return c != 0 ? c : a.CompareTo(b);
                    });
                    foreach (var idx in candidates)
                    {
                        var r = _classRules[idx];
                        // 标签+类规则：标签名必须也匹配
                        if (r.Tag != null && r.Tag != t) continue;
                        if (RuleApplies(r, el)) hits.Add(r);
                    }
                }
            }

            // 第三段：id 规则（特异性最高）。同一 id 下仍可能有「#id」与「#id.cls」，
            // 按特异性升序保证后者胜出。
            var id = el.Attribute("id")?.Value;
            if (!string.IsNullOrEmpty(id) && _idRules.TryGetValue(id, out var idBucket))
                foreach (var r in idBucket)
                    if (RuleApplies(r, el)) hits.Add(r);

            // 最终按特异性统一排序：低特异性标签规则不能覆盖后面的高特异性类规则。
            // 同特异性按源顺序，保持“后者胜出”的 CSS 级联语义。
            hits.Sort((a, b) =>
            {
                int c = a.Specificity.CompareTo(b.Specificity);
                return c != 0 ? c : a.SourceOrder.CompareTo(b.SourceOrder);
            });
            return hits;
        }

        /// <summary>规则是否命中元素：有完整链时精确匹配；多级但链不可解析时放弃
        /// （避免退化为最后一级的全局宽匹配）；单级规则按标签/类集判定。</summary>
        private static bool RuleApplies(Rule r, XElement el)
        {
            if (r.Chain != null && r.Chain.Count > 0)
                return ChainMatches(r.Chain, el);
            if (r.MultiLevel) return false;
            if (r.Id != null &&
                !string.Equals(el.Attribute("id")?.Value, r.Id, StringComparison.Ordinal))
                return false;
            if (r.Classes.Count > 0 && !ClassesMatch(r.Classes, el)) return false;
            return r.Tag == null ||
                   el.Name.LocalName.Equals(r.Tag, StringComparison.OrdinalIgnoreCase);
        }

        private static bool ClassesMatch(HashSet<string> required, XElement el)
        {
            // 复用 ClassesOf 按元素缓存的拆分结果：旧实现每判一条规则都要把
            // class 属性 Split 一次，类名密集的日文 EPUB 里是上万个临时数组。
            var own = ClassesOf(el);
            if (own.Length == 0) return false;
            foreach (var cls in required)
            {
                bool found = false;
                foreach (var oc in own)
                    if (string.Equals(oc, cls, StringComparison.Ordinal))
                    { found = true; break; }
                if (!found) return false;
            }
            return true;
        }

        private static string[] ClassesOf(XElement el)
        {
            var entry = ClassCache.GetValue(el, static _ => new ClassEntry());
            if (!entry.Computed)
            {
                var own = el.Attribute("class")?.Value;
                entry.Classes = string.IsNullOrWhiteSpace(own)
                    ? Array.Empty<string>()
                    : own.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                entry.Computed = true;
            }
            return entry.Classes;
        }

        /// <summary>
        /// 把一条命中规则的声明合并进结果：首条复制建表（避免污染规则自身的声明表），
        /// 之后直接按键覆盖（等价旧版每条规则都整体复制一次字典的结果，但只复制一次）。
        /// </summary>
        private static void ApplyDecls(
            ref Dictionary<string, string>? merged, Rule rule, bool onlyImportant)
        {
            if (onlyImportant && rule.Important.Count == 0) return;
            merged ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in rule.Decls)
            {
                // 两趟应用：第一趟只写普通声明，第二趟只写 !important 声明
                if (rule.Important.Contains(kv.Key) != onlyImportant) continue;
                merged[kv.Key] = kv.Value;
            }
        }

        /// <summary>
        /// 解析长度值为 DIP。em/rem/% 按 currentEm 缩放；px 原样；pt×1.333。
        /// 无法解析返回 null。
        /// </summary>
        public static double? Length(string? raw, double currentEm)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim().ToLowerInvariant();
            double ratio;
            // 必须先判 rem："1.2rem".EndsWith("em") 同样为 true，先截 "em" 会留下
            // 尾部的 'r' 使数字解析失败，导致 EPUB 中常见的 rem 字号/缩进声明整体失效。
            if (s.EndsWith("rem"))
            {
                if (!TryRatio(s[..^3].Trim(), out ratio)) return null;
                return Finite(ratio * currentEm);
            }
            if (s.EndsWith("em"))
            {
                if (!TryRatio(s[..^2].Trim(), out ratio)) return null;
                return Finite(ratio * currentEm);
            }
            if (s.EndsWith("%"))
            {
                if (!TryRatio(s[..^1].Trim(), out ratio)) return null;
                return Finite(ratio / 100.0 * currentEm);
            }
            if (s.EndsWith("px"))
            {
                if (!TryRatio(s[..^2].Trim(), out ratio)) return null;
                return ratio;
            }
            if (s.EndsWith("pt"))
            {
                if (!TryRatio(s[..^2].Trim(), out ratio)) return null;
                return Finite(ratio * 96.0 / 72.0);
            }
            if (TryRatio(s.TrimEnd('p', 'x'), out ratio))
                return ratio;
            return null;
        }

        /// <summary>解析为有限且非负的数值；TryParse 默认会接受 NaN / Infinity / 1e309，
        /// 这些值会让 Math.Clamp 与所有 x&lt;0 / x&gt;max 防线失效并写进 WinUI 依赖属性。</summary>
        private static bool TryRatio(string text, out double ratio)
        {
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out ratio)
                && double.IsFinite(ratio) && ratio >= 0)
                return true;
            ratio = 0;
            return false;
        }

        private static double? Finite(double v) =>
            double.IsFinite(v) && v >= 0 ? v : (double?)null;

        /// <summary>解析 font-weight 是否加粗（bold/bolder/≥600）；normal/≤500 返回 false；未知返回 null。</summary>
        public static bool? Bold(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim().ToLowerInvariant();
            if (s is "bold" or "bolder") return true;
            if (s is "normal" or "lighter") return false;
            if (int.TryParse(s, out var w)) return w >= 600;
            return null;
        }
    }
}
