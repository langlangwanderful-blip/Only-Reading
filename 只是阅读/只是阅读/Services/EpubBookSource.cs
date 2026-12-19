using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using 只是阅读.Services.Epub;

namespace 只是阅读.Services
{
    /// <summary>EPUB 书籍源</summary>
    public sealed class EpubBookSource : IBookSource, IBookLinkSource
    {
        private readonly EpubBook _book;
        private readonly List<TocEntry> _toc;
        // 可热更新：字号/字体/行距变化时由 ReaderPage 直接更新，无需重开 zip/重解目录
        private BookStyle _style;
        /// <summary>章节 CSS 缓存（有界 LRU：厚书不会把全部样式表常驻内存）。</summary>
        private readonly LruCache<int, EpubCss?> _cssCache = new(16);
        /// <summary>按章节的 CSS 加载门：全局单门会把「邻章预取」与「当前章首次加载」
        /// 串行化——用户翻章时得等上一章的预取跑完，正好抵消预取的目的。
        /// LruCache 自身加锁，跨章节并发读写是安全的。</summary>
        private readonly System.Collections.Concurrent.ConcurrentDictionary<int, SemaphoreSlim>
            _cssChapterGates = new();
        /// <summary>章节原文缓存的默认字符预算（≈6MB 内存，原文与清洗后各一份共 12MB）。
        /// 单章上限 32MB 字符，只按条数限 8 条时最坏可常驻 8×32M 字符——必须加总预算。
        /// 拼音/日文注音书一章常有数十万~数百万字符，3M 预算会让当前章与邻章
        /// 反复互相驱逐；首次拿到章节后按规模自适应上调（见 AdaptTextBudget）。</summary>
        private const long MaxCachedTextChars = 3L * 1024 * 1024;
        private const long MaxCachedTextCharsCap = 16L * 1024 * 1024;
        /// <summary>已解码位图的总字节预算：把「100 条」这种随图片尺寸失控的条数上限
        /// 换成真实内存预算。单张超预算时仍保留最近一张，避免整缓存被清空。
        /// 40MB ≈ 单栏最大位图（约 700×900×4 ≈ 2.5MB）16 张，远超一屏可见插图数
        /// （当前页 ±1 页最多几张）；原来 96MB 在大图上会把离页后需要回收的原生
        /// 位图堆到上百 MB。</summary>
        private const long MaxCachedBitmapBytes = 40L * 1024 * 1024;

        /// <summary>章节 XHTML 原文缓存（纯文本，可安全跨多次分页复用；有界 LRU）。</summary>
        private readonly LruCache<int, string> _xhtmlCache =
            new(8, null, static s => (long)s.Length, MaxCachedTextChars);
        /// <summary>预处理（<see cref="XhtmlHelper.Clean"/>）后的章节原文缓存：跨切章/重排
        /// 复用，省掉每章一次整篇正则扫描。容量与 <see cref="_xhtmlCache"/> 对齐。</summary>
        private readonly LruCache<int, string> _cleanCache =
            new(8, null, static s => (long)s.Length, MaxCachedTextChars);

        /// <summary>
        /// 按章缓存已解析的 XDocument（纯数据、与 UI 线程无关）。
        /// 同一章在一次会话里通常被解析 2~5 次（首屏前缀 → 前缀放大 →
        /// 整章补齐 → 后台索引测量），缓存 DOM 后只付一次 XDocument.Parse。
        /// WinUI 的 Block/Inline 仍不能缓存（不能重复挂树），这里只复用解析中间层。
        /// </summary>
        private readonly LruCache<int, System.Xml.Linq.XDocument> _docCache = new(4);
        /// <summary>同一本书的章节解析串行化：缓存 XDocument 现在被多次解析复用，
        /// 必须保证任一时刻只有一个解析在遍历同一份 DOM。解析本身在 UI 线程执行，
        /// 这把锁不会降低实际吞吐，只防止取消中的旧解析与新解析交叉修改。</summary>
        private readonly SemaphoreSlim _chapterParseGate = new(1, 1);
        private bool _textBudgetAdapted;
        /// <summary>书内 @font-face 最多 16MB/个，且每个“族名 + URL”全书只解压一次。</summary>
        private const long MaxEmbeddedFontBytes = 16L * 1024 * 1024;
        /// <summary>单章 CSS 防护：同一样式表只解压一次，且拼接总量不能无限放大
        ///（EpubCss.Parse 的 4MB 截断发生在全部读取之后，挡不住前置解压开销）。</summary>
        private const int MaxCssLinksPerChapter = 512;
        private const int MaxCssCharsPerChapter = 4 * 1024 * 1024;
        /// <summary>单章图片尺寸预取上限；超出部分走解析期按需兜底。</summary>
        private const int MaxImageSizePrefetchPerChapter = 512;
        // 首屏解析、后台预分页、邻章预热可能同时进入字体注册路径：
        // 普通 HashSet 的 Contains+Add 竞态会破坏内部桶结构。
        private readonly ConcurrentDictionary<string, byte> _fontFacesLoaded =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>按首章规模调整文本/DOM 缓存预算：大章书不再被 3M 常量反复驱逐。</summary>
        private void AdaptTextBudget(int cleanedLength)
        {
            // DOM 单份内存约为清洗后原文的 3~6 倍：按「约 8MB 的 DOM 总预算 ÷ 单章规模」
            // 反推条数，大章少留、小章多留。这里每次都算（SetCapacity 幂等）：
            // 只看首章会让短首章的书按 6 条保留，后面遇到几十万字的大章就常驻几百 MB。
            int docCapacity = (int)Math.Clamp(
                8_000_000L / Math.Max(1L, (long)cleanedLength * 4), 2, 6);
            _docCache.SetCapacity(docCapacity);
            if (_textBudgetAdapted) return;
            _textBudgetAdapted = true;
            long budget = Math.Min(MaxCachedTextCharsCap,
                Math.Max(MaxCachedTextChars, (long)cleanedLength * 6));
            _xhtmlCache.SetMaxWeight(budget);
            _cleanCache.SetMaxWeight(budget);
        }
        /// <summary>
        /// 已解码图片缓存项：位图源 + 图片原始像素尺寸 + 实际解码宽度。
        /// 显示尺寸不再烘焙进缓存项，而是每次按「当前栏宽高 + 当前字号」算出来
        /// ——这样改字号/行距/边距时位图源可以直接复用，不必重新解码。
        /// </summary>
        private sealed class CachedImage
        {
            public required BitmapImage Source { get; init; }
            /// <summary>图片原始像素宽（解压前从文件头读到的）。</summary>
            public required int PixelWidth { get; init; }
            /// <summary>图片原始像素高。</summary>
            public required int PixelHeight { get; init; }
            /// <summary>该位图实际按多宽（物理像素，Physical 模式）解码的。</summary>
            public required int DecodeWidth { get; init; }

            /// <summary>估算的位图内存（宽 × 高 × 4）：LRU 按字节预算淘汰的依据。
            /// 高度按原始宽高比推出——旧实现只限制条数，长条插图单张就能占十几 MB。</summary>
            public long EstimatedBytes
            {
                get
                {
                    long w = Math.Max(1, DecodeWidth);
                    long h = PixelWidth > 0
                        ? Math.Max(1L, w * PixelHeight / PixelWidth)
                        : w;
                    return w * h * 4;
                }
            }
        }

        /// <summary>缓存命中时判断位图是否够清晰：位图的解码宽度必须覆盖当前
        /// 显示尺寸所需的物理像素。同一 src 以不同 hint 出现时（题花 1em、正文 3em），
        /// 小尺寸位图直接复用会让大图位置明显发糊。</summary>
        private static bool CanReuseCached(CachedImage cached, double qMaxW, double hBudget,
            double scale, ImageSizeHint? hint)
        {
            var (cw, _) = DisplaySize(cached.PixelWidth, cached.PixelHeight, qMaxW, hBudget, hint);
            int required = (int)Math.Ceiling(Math.Max(1, cw) * scale * ImageDecodeOversample);
            if (cached.PixelWidth > 0 && required > cached.PixelWidth)
                required = cached.PixelWidth;
            return cached.DecodeWidth >= required;
        }

        /// <summary>已解码图片（按 章节+src+量化宽高+DPI+字号 键缓存）：位图源可被多个 Image
        /// 元素安全共享，跨章节/重排复用免去重复解码。条数上限 100 只是防键爆炸的护栏，
        /// 真正的约束是 <see cref="MaxCachedBitmapBytes"/> 的 40MB 字节预算 —— 图文密集
        /// 章节翻页/回看时由 LRU 按真实占用驱逐，不会按条数失控。</summary>
        private readonly LruCache<string, CachedImage> _imageCache =
            new(100, null, static c => c.EstimatedBytes, MaxCachedBitmapBytes);

        /// <summary>已释放标记：离页后仍在途的后台解码不得再往缓存里写，
        /// 否则「离开阅读页立即归还内存」会被在途任务重新填满。</summary>
        private volatile bool _disposed;

        /// <summary>量化栏宽高到 32px 粒度（向下取整，≥16）：相近窗口尺寸复用同一缓存键，
        /// 且解码尺寸不超过任一实际栏宽（避免图文溢出导致分页引擎把整图推入下一栏留白栏）。</summary>
        private static double QuantizeSize(double v) => Math.Max(16, Math.Floor(v / 32) * 32);

        /// <summary>单张位图的解码面积上限（物理像素）：4M ≈ 16MB/张。
        /// 只限宽不限高时，长条图会按栏宽等比撑到极高，单张内存失控。
        /// 正常插图（含满栏大图）远低于上限，只有 5:1 以上的长条图会触顶；
        /// 与旧实现（2M DIP² 在 1.5x 屏幕上实际约 4.5M 物理像素）基本持平。</summary>
        private const double MaxDecodePixels = 4_000_000;

        /// <summary>解码超采样系数：按「显示尺寸 × 缩放比」的 1.1 倍解码。
        /// 位图略大于显示框时是轻微下采样，JPEG 色度抽样造成的软化会被抵消，
        /// 肉眼明显更实；面积 +21%，仍在 40MB 位图预算内。</summary>
        private const double ImageDecodeOversample = 1.1;

        // —— 章节样式/纯文本提取用正则：静态编译，避免每个章节重新解析 ——
        // 与 ImageTagRegex 同理：属性值里的 '>' 不能提前终止标签匹配，
        // 否则整条 <link> 被截断、样式表凭空丢失。
        private static readonly Regex LinkTagRegex =
            new(@"<link\b(?:""[^""]*""|'[^']*'|[^>""'])*>",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);
        /// <summary>CSS 里相对 url()：排除 data:、http(s):、根相对路径与片段。</summary>
        private static readonly Regex CssUrlRegex = new(
            @"url\(\s*(['""]?)(?!data:|https?:|/|#)([^'""\)]+)\1\s*\)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>定位标签结束的 '&gt;'，跳过引号属性值内的 '&gt;'。
        /// HTML 属性值里可以出现 '&gt;'，直接 IndexOf 会把标签提前截断。</summary>
        private static int FindTagEnd(string text, int start)
        {
            // 注释 / CDATA 里的引号不是属性引号：先按各自的结束标记定位。
            // 否则注释里出现一个单引号就会让扫描找不到 '>'，正文剥离时
            // 反而把整段注释当成普通文字漏出去。
            if (start + 2 < text.Length &&
                text[start] == '!' && text[start + 1] == '-' && text[start + 2] == '-')
            {
                int commentEnd = text.IndexOf("-->", start + 3, StringComparison.Ordinal);
                return commentEnd < 0 ? -1 : commentEnd + 2;
            }
            if (text.AsSpan(start).StartsWith("![CDATA[", StringComparison.Ordinal))
            {
                int cdataEnd = text.IndexOf("]]>", start + 8, StringComparison.Ordinal);
                return cdataEnd < 0 ? -1 : cdataEnd + 2;
            }
            char quote = '\0';
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (quote != '\0')
                {
                    if (c == quote) quote = '\0';
                    continue;
                }
                if (c == '>') return i;
                // 只有紧跟在 '=' 后面的引号才是属性值定界符。畸形 HTML 里
                // <div class=it's> 这种无引号属性值中的单引号不能当成定界符，
                // 否则扫描会一直找不到 '>'，正文剥离时把整段标签漏进纯文本。
                if ((c is '"' or '\'') && IsAttributeValueQuote(text, start, i))
                    quote = c;
            }
            return -1;
        }

        /// <summary>判断 index 处的引号是否位于属性赋值符 '=' 之后（允许中间空白）。</summary>
        private static bool IsAttributeValueQuote(string text, int tagStart, int index)
        {
            for (int i = index - 1; i >= tagStart; i--)
            {
                char c = text[i];
                if (char.IsWhiteSpace(c)) continue;
                return c == '=';
            }
            return false;
        }

        /// <summary>线性提取 &lt;style&gt; 块（带文档偏移，供与 &lt;link&gt; 按真实顺序合并）。
        /// 带 media 属性的块用 @media 包裹后交给 EpubCss 按当前主题判定：可判定的
        /// （如 prefers-color-scheme）按结果生效，不可判定的整块跳过；不安全或过长的
        /// media 值直接丢弃，避免破坏 CSS 结构。</summary>
        private static List<(int Offset, string Content)> CollectStyleBlocks(string xhtml)
        {
            var blocks = new List<(int, string)>();
            const string open = "<style";
            int i = 0;
            while (i < xhtml.Length)
            {
                int start = xhtml.IndexOf(open, i, StringComparison.OrdinalIgnoreCase);
                if (start < 0) break;
                int gt = FindTagEnd(xhtml, start + open.Length);
                if (gt < 0) break;
                int end = xhtml.IndexOf("</style", gt + 1, StringComparison.OrdinalIgnoreCase);
                if (end < 0)
                {
                    // 这个 <style> 没有闭合标签（章节被截断 / 标签写坏）：只跳过它自身，
                    // 继续扫描后面的样式块。原实现直接 break，一个畸形标签就让本章
                    // 余下全部 <style>/<link> 一起丢失，表现为"整章样式突然变素"。
                    i = gt + 1;
                    continue;
                }
                var media = Attr(xhtml[start..(gt + 1)], "media");
                var content = xhtml[(gt + 1)..end];
                if (string.IsNullOrWhiteSpace(media))
                    blocks.Add((start, content));
                else if (IsSafeStyleMedia(media))
                    // 不能直接把特性查询样式当无条件样式接受（浅色主题也会套用深色规则）；
                    // 包成 @media 后，EpubCss 的同一套判定同时覆盖 <style> 与外部 CSS。
                    blocks.Add((start, $"@media {media.Trim()} {{ {content} }}"));
                int close = FindTagEnd(xhtml, end + 7);
                i = close < 0 ? xhtml.Length : close + 1;
            }
            return blocks;
        }

        /// <summary>只接受可安全嵌入 @media 头部的 media 值：媒体类型/特性查询所需的
        /// 字母数字、空白与 (),:.-+% 以外的一律拒绝，避免属性值里的括号/大括号/引号
        /// 破坏后面拼接的 CSS 结构。长度上限同时防止超长属性放大解析成本。</summary>
        private static bool IsSafeStyleMedia(string media)
        {
            if (string.IsNullOrWhiteSpace(media) || media.Length > 512) return false;
            foreach (var c in media)
            {
                if (char.IsLetterOrDigit(c) || char.IsWhiteSpace(c)) continue;
                if (c is '(' or ')' or ',' or ':' or '.' or '-' or '+' or '%') continue;
                return false;
            }
            return true;
        }

        /// <summary>把外部 CSS 里的相对 url() 改写成相对「章节目录」的路径：
        /// 字体/背景图由书源按章节目录解析，否则 OEBPS/styles/main.css 中的
        /// fonts/a.otf 会被错解析成 OEBPS/text/fonts/a.otf。</summary>
        private static string RebaseCssUrls(string css, string cssZipPath, string chapterZipPath)
        {
            var fromDir = (Path.GetDirectoryName(chapterZipPath) ?? "").Replace('\\', '/');
            var toDir = (Path.GetDirectoryName(cssZipPath) ?? "").Replace('\\', '/');
            if (string.Equals(fromDir, toDir, StringComparison.OrdinalIgnoreCase)) return css;
            var fromParts = fromDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var toParts = toDir.Split('/', StringSplitOptions.RemoveEmptyEntries);
            int common = 0;
            while (common < fromParts.Length && common < toParts.Length &&
                   string.Equals(fromParts[common], toParts[common], StringComparison.OrdinalIgnoreCase))
                common++;
            var prefix = new System.Text.StringBuilder();
            for (int k = common; k < fromParts.Length; k++) prefix.Append("../");
            for (int k = common; k < toParts.Length; k++) prefix.Append(toParts[k]).Append('/');
            if (prefix.Length == 0) return css;
            var rel = prefix.ToString();
            return CssUrlRegex.Replace(css, m =>
                "url(" + m.Groups[1].Value + rel + m.Groups[2].Value + m.Groups[1].Value + ")");
        }

        /// <summary>线性剥离标签并去掉 &lt;rt&gt;/&lt;rp&gt; 注音内容，
        /// 供纯文本 / 书签摘要使用；单次扫描，无回溯、无超时依赖。</summary>
        private static string StripMarkupForPlainText(string xhtml)
        {
            var sb = new System.Text.StringBuilder(Math.Min(xhtml.Length, 1 << 20));
            int i = 0;
            while (i < xhtml.Length)
            {
                if (xhtml[i] != '<') { sb.Append(xhtml[i++]); continue; }
                int gt = FindTagEnd(xhtml, i + 1);
                if (gt < 0)
                {
                    // 非严格 XHTML 里正文常有裸 "<"（"5<6"）：不能就此丢弃后半章
                    sb.Append('<');
                    i++;
                    continue;
                }
                int p = i + 1;
                while (p < gt && char.IsWhiteSpace(xhtml[p])) p++;
                bool markupPrefix = p < gt && xhtml[p] is '/' or '!' or '?';
                if (markupPrefix) p++;
                int nameStart = p;
                while (p < gt && (char.IsLetterOrDigit(xhtml[p]) || xhtml[p] == ':')) p++;
                var name = xhtml[nameStart..p];
                // 正文里的裸比较式（"若 a<y>z"）不是标签：只把 '<' 当普通字符，
                // 其余字符继续按正文处理，避免整段文字被当作标签吞掉。
                if (!markupPrefix && !IsLikelyMarkupTag(name))
                {
                    sb.Append('<');
                    i++;
                    continue;
                }
                i = gt + 1;
                // 注音内容与「非正文」元素整体跳过：style/script 的源码不能进纯文本
                //（书签摘要与「本章纯文本」都会带上 CSS/JS 垃圾）
                if (name.Equals("rt", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("rp", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("style", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("script", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("noscript", StringComparison.OrdinalIgnoreCase))
                {
                    var close = "</" + name;
                    int end = xhtml.IndexOf(close, i, StringComparison.OrdinalIgnoreCase);
                    if (end >= 0)
                    {
                        int endGt = xhtml.IndexOf('>', end + close.Length);
                        i = endGt < 0 ? xhtml.Length : endGt + 1;
                    }
                }
                sb.Append(' ');
            }
            return sb.ToString();
        }

        /// <summary>纯文本提取时只有这些名字（或带命名空间的标签）才按标签剥除；
        /// 其余形如 &lt;y&gt; 的片段多半是正文里的比较式，不能吞掉。</summary>
        private static readonly HashSet<string> PlainTextKnownTags =
            new(StringComparer.OrdinalIgnoreCase)
            {
                "html", "head", "body", "title", "meta", "link", "style", "script", "noscript",
                "p", "div", "span", "br", "hr", "img", "image", "a", "b", "i", "em", "strong",
                "u", "s", "small", "big", "strike", "tt", "h1", "h2", "h3", "h4", "h5", "h6",
                "ul", "ol", "li", "dl", "dt", "dd", "blockquote", "q", "cite", "pre", "code",
                "kbd", "samp", "var", "sup", "sub", "ruby", "rb", "rt", "rtc", "rp", "center", "font",
                "table", "thead", "tbody", "tfoot", "tr", "td", "th", "caption", "col", "colgroup",
                "section", "article", "nav", "aside", "header", "footer", "figure", "figcaption",
                "main", "svg", "video", "audio", "source", "input", "form", "label", "select",
                "option", "textarea", "iframe", "object", "embed", "param", "wbr", "ins", "del",
                "mark", "abbr", "bdi", "bdo", "time", "address", "details", "summary", "dialog",
                "template", "canvas", "map", "area", "track", "math"
            };

        private static bool IsLikelyMarkupTag(string name) =>
            name.Length > 0 && (name.Contains(':') || PlainTextKnownTags.Contains(name));

        private static readonly Regex WhitespaceRegex =
            new("\\s+", RegexOptions.Compiled);
        // Attr 正则按属性名缓存编译结果（实际只查 rel/href 两个）
        private static readonly Dictionary<string, Regex> AttrRegexCache =
            new(StringComparer.Ordinal);

        // —— 章节插图引用抽取：解析前先把本章全部 src 扫出来，一次性批量取尺寸 ——
        // 只匹配 <img> / <image> 标签本身，避免全文多遍正则扫描。
        // 属性值里允许出现 '>'（如 alt="a>b"）：[^>]* 会在引号内的 '>' 处提前截断，
        // 使 src 抽不到、插图尺寸预取落空。三个分支互斥（"…" / '…' / 其它非引号字符），
        // 不会产生灾难性回溯。
        private static readonly Regex ImageTagRegex =
            new(@"<\s*(?:img|image|svg)\b(?:""[^""]*""|'[^']*'|[^>""'])*>",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // src 优先；SVG 常见的 <image href> / <image xlink:href> 作为兜底
        // 属性名必须紧跟空白：\b 会把 data-src（懒加载模板的占位图）当成 src，
        // 导致预取的是占位图尺寸、真图走慢路径。
        private static readonly Regex ImgSrcAttrRegex =
            new(@"(?<=\s)src\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);
        // 与 GetAttrRegex 一致：属性名必须紧跟空白。\b 会把 data-href 里的 href
        // 也当成目标属性（连字符是单词边界），预取到占位图而不是真正的插图。
        private static readonly Regex ImgHrefAttrRegex =
            new(@"(?<=\s)(?:xlink:)?href\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
                RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private static Regex GetAttrRegex(string name)
        {
            lock (AttrRegexCache)
            {
                if (!AttrRegexCache.TryGetValue(name, out var rx))
                {
                    // 属性名必须紧跟空白：\b 会把 data-rel / data-src 里的 rel/src 也当成
                    // 目标属性（连字符是单词边界），导致取错值。
                    rx = new Regex(
                        $@"(?<=\s){Regex.Escape(name)}\s*=\s*(?:""([^""]*)""|'([^']*)'|([^\s>]+))",
                        RegexOptions.IgnoreCase | RegexOptions.Compiled);
                    AttrRegexCache[name] = rx;
                }
                return rx;
            }
        }

        /// <summary>
        /// 简易有界 LRU 缓存：命中或写入都把键提到最近位置，超容量时淘汰最久未用项。
        /// 仅用不跨 await 的短临界区锁；调用方已有的 _cssGate 只在外层单向进入本锁，
        /// 不存在反向获取，不会死锁。值类型为引用类型时允许显式缓存 null。
        /// </summary>
        private sealed class LruCache<TKey, TValue> where TKey : notnull
        {
            private int _capacity;
            /// <summary>可选的总权重上限（字节 / 字符数）。0 = 只按条数限制。
            /// 只按条数限制的问题：8 条 32MB 的章节原文、100 张长条插图，
            /// 条数看似有界，实际内存可达 GB 级。
            /// 可按首章规模自适应：大章/注音密集的书提高预算，避免反复驱逐重解析。</summary>
            private long _maxWeight;

            /// <summary>按当前章节规模调整条数上限。DOM 缓存的条数按单章大小反推，
            /// 大章后读小章会下调容量（此处只改上限，旧 DOM 在后续 Add 时由 EvictIfNeeded
            /// 按新上限逐出）——这是刻意的，目的是限制注音类大章后常驻内存；
            /// 下次访问会按新条数重新缓存。</summary>
            public void SetCapacity(int value)
            {
                lock (_gate) { _capacity = Math.Max(1, value); }
            }

            /// <summary>按书籍规模调整总权重预算。</summary>
            public void SetMaxWeight(long value)
            {
                lock (_gate) { _maxWeight = Math.Max(0, value); }
            }
            private readonly Func<TValue, long>? _weightOf;
            private long _weight;
            private readonly object _gate = new();
            private readonly LinkedList<(TKey Key, TValue Value)> _order = new();
            private readonly Dictionary<TKey, LinkedListNode<(TKey Key, TValue Value)>> _map;

            public LruCache(int capacity, System.Collections.Generic.IEqualityComparer<TKey>? comparer = null,
                Func<TValue, long>? weightOf = null, long maxWeight = 0)
            {
                _capacity = capacity;
                _map = new Dictionary<TKey, LinkedListNode<(TKey, TValue)>>(
                    Math.Max(1, capacity), comparer);
                _weightOf = weightOf;
                _maxWeight = maxWeight;
            }

            private long WeightOf(TValue value) => _weightOf?.Invoke(value) ?? 0;

            private volatile bool _frozen;
            /// <summary>冻结后不再接受写入：书源 Dispose 之后，在途的后台任务
            ///（延迟解码 / 邻章预取）不得把刚清空的缓存重新填满。</summary>
            public bool Frozen
            {
                get => _frozen;
                set => _frozen = value;
            }

            public bool TryGetValue(TKey key, out TValue value)
            {
                lock (_gate)
                {
                    if (_map.TryGetValue(key, out var node))
                    {
                        _order.Remove(node);
                        _order.AddFirst(node);
                        value = node.Value.Value;
                        return true;
                    }
                    value = default!;
                    return false;
                }
            }

            public void Add(TKey key, TValue value)
            {
                if (_frozen) return;
                lock (_gate)
                {
                    if (_frozen) return;
                    if (_map.TryGetValue(key, out var existing))
                    {
                        _weight -= WeightOf(existing.Value.Value);
                        _order.Remove(existing);
                        existing.Value = (key, value);
                        _order.AddFirst(existing);
                        _weight += WeightOf(value);
                        // 更新已有键也要淘汰：新值可能让总权重超过预算
                        EvictIfNeeded();
                        return;
                    }
                    var node = new LinkedListNode<(TKey, TValue)>((key, value));
                    _map[key] = node;
                    _order.AddFirst(node);
                    _weight += WeightOf(value);
                    EvictIfNeeded();
                }
            }

            /// <summary>条数与总权重双重淘汰；至少保留最近一项，避免单条就超预算时
            /// 把整个缓存清空（反而更容易反复命中失败）。调用方必须持有 _gate。</summary>
            private void EvictIfNeeded()
            {
                while ((_map.Count > _capacity || (_maxWeight > 0 && _weight > _maxWeight))
                       && _map.Count > 1 && _order.Last is { } last)
                {
                    _order.RemoveLast();
                    _map.Remove(last.Value.Key);
                    _weight -= WeightOf(last.Value.Value);
                }
            }

            public bool ContainsKey(TKey key)
            {
                lock (_gate) { return _map.ContainsKey(key); }
            }

            /// <summary>移除指定键（用于剔除无法在 UI 线程使用的后台解码位图）。</summary>
            public void Remove(TKey key)
            {
                lock (_gate)
                {
                    if (!_map.TryGetValue(key, out var node)) return;
                    _order.Remove(node);
                    _map.Remove(key);
                    _weight -= WeightOf(node.Value.Value);
                }
            }

            /// <summary>清空全部缓存项（书源 Dispose 时立即释放大字符串/已解码位图，
            /// 不必等待 GC）。</summary>
            public void Clear()
            {
                lock (_gate)
                {
                    _order.Clear();
                    _map.Clear();
                    _weight = 0;
                }
            }
        }

        private EpubBookSource(EpubBook book, List<TocEntry> toc, BookStyle style)
        {
            _book = book;
            _toc = toc;
            _style = style;
        }

        /// <summary>
        /// 打开 EPUB 并构建书源。<paramref name="seedSizes"/>：书库持久化的图片尺寸表，
        /// 作为 EpubBook 尺寸表预热种子——重开图多的书时免去全章图片头解压。
        /// </summary>
        public static async Task<EpubBookSource> OpenAsync(string path, BookStyle style,
            Dictionary<string, (int Width, int Height)>? seedSizes = null)
        {
            var book = await EpubBook.OpenAsync(path);
            try
            {
                book.SeedImageSizes(seedSizes);
                var rawToc = await book.GetTocAsync();
                var toc = new List<TocEntry>();
                foreach (var (title, level, idx, anchor) in rawToc)
                    toc.Add(new TocEntry
                    {
                        Title = title, Level = level, ChapterIndex = idx, Anchor = anchor ?? ""
                    });
                return new EpubBookSource(book, toc, style);
            }
            catch
            {
                // 目录解析/种子写入失败时 book 无人持有：不在这里释放，
                // 文件流要等 GC 终结才解锁，表现为「导入失败后删不掉/覆盖不了」
                book.Dispose();
                throw;
            }
        }

        public string Title => _book.Title;
        public string Author => _book.Author;
        public int ChapterCount => _book.SpineHrefs.Count;
        public IReadOnlyList<TocEntry> Toc => _toc;

        #region 正文超链接解析

        /// <summary>
        /// Calibre / Sigil 常见写法：纯片段 <c>#<目标文件名>_<锚点></c>
        /// 把目标文件与锚点一起编码在 fragment 里，例如
        /// <c>#Section36.xhtml_sigil_toc_id_36</c>（目录页跳正文）、
        /// <c>#TOC.xhtml_a1</c>（章末「返回目录」）。
        /// </summary>
        private static readonly Regex FragmentFileRegex = new(
            @"^(?<file>[^/\\#?]+?\.(?:xhtml|html|htm))_(?<anchor>.+)$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

        /// <summary>
        /// 由 href 片段与目标文件推导「锚点首选 + 备选」。
        /// 规范里 <c>href="file.xhtml#id"</c> 的 id 就是目标文档里的 id 原文，
        /// 但排版工具常把 id 写成「文件名_锚点」（InDesign 导出
        /// <c>id="TOC.xhtml_a1"</c>），而 href 有时只写锚点、有时只写整串。
        /// 两个形式都算候选，避免因命名差异定位不到、点击后毫无反应。
        /// </summary>
        private static (string Primary, string Alt) AnchorCandidates(string fragment, string? file)
        {
            if (string.IsNullOrEmpty(fragment)) return ("", "");
            if (string.IsNullOrEmpty(file)) return (fragment, "");
            var slash = file!.LastIndexOf('/');
            var name = slash >= 0 ? file[(slash + 1)..] : file;
            var prefix = name + "_";
            // href 给的是整串（TOC.xhtml_a1）：剥掉文件名前缀作为备选
            if (fragment.Length > prefix.Length &&
                fragment.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return (fragment, fragment[prefix.Length..]);
            // href 只给锚点（a1）：补上目标文件名作为备选
            return (fragment, prefix + fragment);
        }

        /// <summary>异常 href 不能影响阅读：全部兜住并返回「忽略」。</summary>
        public BookLinkTarget? ResolveLink(string href, string? sourceHref, int currentChapterIndex)
        {
            try
            {
                return ResolveLinkCore(href, sourceHref, currentChapterIndex);
            }
            catch (Exception ex)
            {
                App.Trace($"ResolveLink failed '{href}': {ex.Message}");
                return null;
            }
        }

        private BookLinkTarget? ResolveLinkCore(string href, string? sourceHref, int currentChapterIndex)
        {
            if (string.IsNullOrWhiteSpace(href)) return null;
            href = System.Net.WebUtility.HtmlDecode(href.Trim());
            if (href.Length == 0 || href == "#") return null;

            // ① 外部链接：只放行 http / https / mailto，其余绝对协议
            //（file:、ms-*:、javascript: 等）一律不处理
            if (Uri.TryCreate(href, UriKind.Absolute, out var absolute))
            {
                if (absolute.Scheme == Uri.UriSchemeHttp ||
                    absolute.Scheme == Uri.UriSchemeHttps ||
                    absolute.Scheme == Uri.UriSchemeMailto)
                    return new BookLinkTarget { Kind = BookLinkKind.External, Uri = absolute };
                return null;
            }

            // ② 拆出路径、片段，去掉查询串
            var hash = href.IndexOf('#');
            var path = hash >= 0 ? href[..hash] : href;
            var fragmentRaw = hash >= 0 ? href[(hash + 1)..] : "";
            var query = path.IndexOf('?');
            if (query >= 0) path = path[..query];
            var fragQuery = fragmentRaw.IndexOf('?');
            if (fragQuery >= 0) fragmentRaw = fragmentRaw[..fragQuery];
            // 保留解码前的路径：文件名含 %23/%3F 时必须由 FindSpineIndex
            // 先切 #/? 再解码；先解码会把 a%23b.xhtml 截成 a，链接永久失效。
            var pathRaw = path;
            path = Uri.UnescapeDataString(path).Replace('\\', '/').Trim();
            var fragment = Uri.UnescapeDataString(fragmentRaw).Trim();

            // ③ 相对路径的基准：链接所在章节的目录（解析时记录，无则退当前章）
            var basePath = !string.IsNullOrEmpty(sourceHref)
                ? sourceHref!
                : (currentChapterIndex >= 0 && currentChapterIndex < ChapterCount
                    ? _book.SpineHrefs[currentChapterIndex] : "");
            var slash = basePath.LastIndexOf('/');
            var baseDir = slash > 0 ? basePath[..slash] : "";

            // ④ 纯片段里隐含目标文件时拆出目标文件（锚点仍是片段原文）
            string? impliedFile = null;
            if (path.Length == 0 && fragment.Length > 0)
            {
                var match = FragmentFileRegex.Match(fragment);
                if (match.Success) impliedFile = match.Groups["file"].Value;
            }

            // ⑤ 目标文件 → spine 索引
            var file = path.Length > 0 ? path : impliedFile;
            var fileForIndex = pathRaw.Length > 0 ? pathRaw.Replace('\\', '/').Trim() : file;
            if (!string.IsNullOrEmpty(file))
            {
                var index = _book.FindSpineIndexForHref(fileForIndex ?? file, baseDir);
                if (index >= 0)
                {
                    // 目标在阅读顺序里：按 EPUB 语义直接跳到那一章（含锚点）。
                    // 本书的「返回目录」＝ <a href="#TOC.xhtml_a1">，目标文件
                    // TOC.xhtml 本身就是 spine 里的一章（出版社排好的目录页），
                    // 因此这里必须翻到那一章，而不是打开应用侧栏目录。
                    // 锚点保留片段原文：# 之后的整串才是目标文档里的 id，
                    // 工具取名差异（TOC.xhtml_a1 / a1）由备选形式兜住。
                    var (primary, alt) = AnchorCandidates(fragment, file);
                    return new BookLinkTarget
                    {
                        Kind = BookLinkKind.Chapter,
                        ChapterIndex = index,
                        Anchor = primary,
                        AltAnchor = alt
                    };
                }
                // 目标不在 spine（toc.ncx / linear="no" 的 nav.xhtml 等）：
                // 这类文件无法作为章节显示，退回打开应用侧栏目录，
                // 否则点击「返回目录」会毫无反应
                if (EpubBook.LooksLikeTocName(file) || _book.IsTocDocument(file))
                    return new BookLinkTarget { Kind = BookLinkKind.Toc };
                // 明确给了路径却找不到章节：不猜、不乱跳
                return null;
            }

            // ⑥ 纯片段：本章内锚点（脚注、注释回链等）
            if (fragment.Length == 0) return null;
            if (EpubBook.LooksLikeTocName(fragment))
                return new BookLinkTarget { Kind = BookLinkKind.Toc };
            var current = Math.Clamp(currentChapterIndex, 0, Math.Max(0, ChapterCount - 1));
            return new BookLinkTarget
            {
                Kind = BookLinkKind.Chapter,
                ChapterIndex = current,
                Anchor = fragment
            };
        }

        #endregion

        /// <summary>离页前导出已积累的图片原始尺寸表，由阅读页写回 LibraryBook，
        /// 下次打开可直接预热（Dispose 会清空书内的表）。</summary>
        public Dictionary<string, (int Width, int Height)>? SnapshotImageSizes() =>
            _book.SnapshotImageSizes();

        /// <summary>热更新排版样式：下一次章节解析即生效，不动容器、目录与缓存。</summary>
        public void UpdateStyle(BookStyle style) => _style = style;

        public string GetChapterTitle(int chapterIndex)
        {
            foreach (var e in _toc)
                if (e.ChapterIndex == chapterIndex) return e.Title;
            return $"第 {chapterIndex + 1} 节";
        }

        public async Task<ChapterContent> GetChapterBlocksAsync(int chapterIndex, double maxImageWidth,
            double maxImageHeight, double rasterizationScale = 1.0,
            double tableHeight = double.NaN, CancellationToken ct = default,
            int maxTopLevelNodes = int.MaxValue)
        {
            // 目录分组条目 / 脏索引会传入 -1 或越界章号：读到的空 XHTML 一旦
            // 写进三层缓存，同一书源内该索引就永远显示空白且不再重试。
            if ((uint)chapterIndex >= (uint)_book.SpineHrefs.Count)
                return new ChapterContent { Blocks = new List<Block>() };
            // 兜底：异常几何参数下给一个合理上限。必须用 IsFinite：
            // NaN <= 0 为 false、IsInfinity(NaN) 也为 false，会让 NaN 一路传到
            // 缓存键（"NaNxNaN"）与显示尺寸，最终整章插图变 1×1。
            if (!double.IsFinite(maxImageWidth) || maxImageWidth <= 0) maxImageWidth = 520;
            if (!double.IsFinite(maxImageHeight) || maxImageHeight <= 0) maxImageHeight = 720;

            // 表格高度预算独立于图片高度预算：滚动模式传 Infinity 表示不限制栏高，
            // 长表保持自然高度交给 ScrollViewer；分页模式沿用当前栏高。
            double tableBudgetHeight = double.IsNaN(tableHeight) ? maxImageHeight : tableHeight;

            // XHTML 原文与 CSS 可安全缓存（纯数据）；每次调用都重新解析生成全新的
            // Block/Inline 可视对象——同一 Block 不能重复挂到多个 RichTextBlock，
            // 因此绝不能缓存解析结果。
            if (!_xhtmlCache.TryGetValue(chapterIndex, out var xhtml))
            {
                xhtml = await _book.ReadChapterXhtmlAsync(chapterIndex, ct);
                // 空 XHTML 不入缓存：条目缺失 / 超过 32MB / 读取失败都会返回空串，
                // 一旦写进缓存，同一书源内该章就永远显示空白且不再重试
                //（磁盘可能只是暂时被占用）。空章节直接按空内容返回，也不必再清洗。
                if (string.IsNullOrEmpty(xhtml))
                    return new ChapterContent { Blocks = new List<Block>() };
                _xhtmlCache.Add(chapterIndex, xhtml);
            }

            // 预处理（去 DOCTYPE、替换命名实体）同样是整章线性正则扫描，拼音书一章
            // 常有数百 KB；它的结果只是字符串、与排版无关，缓存后可跨切章/重排复用。
            if (!_cleanCache.TryGetValue(chapterIndex, out var cleanedXhtml))
            {
                cleanedXhtml = XhtmlHelper.Clean(xhtml);
                _cleanCache.Add(chapterIndex, cleanedXhtml);
            }
            AdaptTextBudget(cleanedXhtml.Length);

            // 纯文字短章直接整章解析：首屏前缀解析本来就要先付一次 XDocument.Parse，
            // 额外构造几百个段落只有几十毫秒；而走「前缀 + 350ms 后整章重排」
            // 会把同样的段落完整排版两遍，纯文字长章的打开后卡顿主要来自这里。
            // 含图片/表格/注音的章节仍走前缀快路径，避免首屏被大量 UI 元素拖慢。
            int parseLimit = maxTopLevelNodes;
            if (maxTopLevelNodes != int.MaxValue && IsCheapTextChapter(cleanedXhtml))
                parseLimit = int.MaxValue;

            // 方向2：解析前先把本章插图 src 抽出来，在线程池里并行读尺寸
            // （每个 src 只解压前缀）。解析回调随后只查字典，彻底消除
            // 「每张图一次 await + 一次 UI 线程 WinRT 往返」。
            // 首屏快速路径（只解析前一小批块）不必为整章插图预取尺寸：漫画/图文书
            // 一章可达数百张，受句柄池并发限制会把首屏拖慢；只预取排在前面的
            // maxTopLevelNodes+8 张，余下的走解析回调里的按需兜底（随后整章补齐时
            // 会走本方法不限量的分支）。TXT 无插图不涉及。
            int sizePrefetchLimit = maxTopLevelNodes >= int.MaxValue
                ? MaxImageSizePrefetchPerChapter
                : Math.Min(MaxImageSizePrefetchPerChapter, Math.Max(32, maxTopLevelNodes + 8));
            // 图片尺寸预取与 CSS 加载互不依赖，旧版两次串行 await 在首屏关键路径上
            // 直接相加；并行等待后取各自结果（此时均已完成，不再产生等待）。
            var sizesTask = PreloadChapterImageSizesAsync(chapterIndex, xhtml, ct, sizePrefetchLimit);
            var cssTask = LoadChapterCssAsync(chapterIndex, xhtml, ct);
            await Task.WhenAll(sizesTask, cssTask);
            ct.ThrowIfCancellationRequested();
            var sizes = await sizesTask;
            var css = await cssTask;
            await EnsureEmbeddedFontsAsync(css, chapterIndex, ct);
            ct.ThrowIfCancellationRequested();

            // 复用本章 XDocument：同一章被重复分页时不再重复 XDocument.Parse。
            // 解析失败时不缓存、不传入，让解析器走原来的「整章降级为纯文本」路径。
            // 缓存文档在入库前已做一次性规整（空壳块级锚点前移），后续解析只读，
            // 不再每轮 new XDocument 深拷贝——深拷贝既阻塞 UI 线程，也会让
            // 按 XElement 缓存的 CSS/类名信息全部失效。
            // 同一书源的解析串行化：取消中的旧解析与新解析不能同时遍历/改写 DOM。
            await _chapterParseGate.WaitAsync(ct);
            try
            {
                System.Xml.Linq.XDocument? preparedDoc;
                bool normalizeAnchors = true;
                if (_docCache.TryGetValue(chapterIndex, out var cachedDoc))
                {
                    preparedDoc = cachedDoc;
                    normalizeAnchors = false;
                }
                else
                {
                    try
                    {
                        preparedDoc = await Task.Run(() =>
                        {
                            var doc = System.Xml.Linq.XDocument.Parse(cleanedXhtml);
                            XhtmlBlockParser.NormalizeDocumentForReuse(doc);
                            return doc;
                        }, ct);
                        _docCache.Add(chapterIndex, preparedDoc);
                        normalizeAnchors = false;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // 损坏 XHTML 仍会退化为纯文本，但必须留下线索：否则用户只看到
                        // 排版/插图/目录锚点突然消失，无法判断是书坏了还是程序坏了。
                        App.Trace($"chapter {chapterIndex} XHTML parse failed, fallback to plain text: " +
                                  $"{ex.GetType().Name}: {ex.Message}");
                        preparedDoc = null;
                    }
                }

                // 量化栏宽高：相近窗口尺寸复用同一缓存键；解码尺寸不超过任一实际栏宽，
                // 避免图文溢出导致分页引擎把整图推入下一栏、留下空白栏。
                double qMaxW = QuantizeSize(maxImageWidth);
                double qMaxH = QuantizeSize(maxImageHeight);
                // 高度预算 = 量化栏高 - 图片段上下呼吸间距 - 分页安全余量
                // （与 XhtmlHelper.MakeImageBlock、ReaderPage.NormalizeImageBlocks 同基准）
                double vGap = _style.FontSize * 0.5;
                double hBudget = qMaxH - 2 * vGap - 4;
                if (hBudget < 16) hBudget = Math.Max(16, qMaxH * 0.5);

                // 方向5：布局阶段只拿尺寸（前缀解压，KB 级），真正的全量解码延后到后台
                // 补解码。待解码项按 key 合并（同 key 只解码一次，多个 Image 共享同一位图源）。
                var pendingIndex = new Dictionary<string, PendingImage>(StringComparer.Ordinal);
                var pendingOrder = new List<PendingImage>();

                var content = await XhtmlBlockParser.ParseAsync(xhtml, _style, (src, hint) =>
                {
                    try
                    {
                        // 缓存键不再含字号：位图按「栏宽高 + DPI」解码一档，
                        // 显示尺寸每次按当前字号算，改字号/行距不再触发重新解码。
                        var imgKey = $"{chapterIndex}|{src}|{qMaxW:F0}x{qMaxH:F0}" +
                                     $"|s{rasterizationScale:0.###}";
                        if (_imageCache.TryGetValue(imgKey, out var cached) &&
                            CanReuseCached(cached, qMaxW, hBudget, rasterizationScale, hint))
                        {
                            var (cw, ch) = DisplaySize(cached.PixelWidth, cached.PixelHeight, qMaxW, hBudget, hint);
                            return Task.FromResult<Image?>(MakeImageElement(cw, ch, cached.Source));
                        }
                        // 命中但位图不够清晰：剔除旧条目，按当前尺寸重新解码
                        if (_imageCache.ContainsKey(imgKey)) _imageCache.Remove(imgKey);
                        if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                            return TryResolveDataUriAsync(src, imgKey, qMaxW, hBudget, hint);

                        if (sizes.TryGetValue(src, out var px) && px.Width > 0 && px.Height > 0)
                        {
                            var (w, h) = DisplaySize(px.Width, px.Height, qMaxW, hBudget, hint);
                            var (dw, dh) = DisplaySize(px.Width, px.Height, qMaxW, qMaxH, hint);
                            // 占位 Image（已定显示尺寸、无 Source）：照常参与分页；
                            // 后台解码完成后只需补上 Source 即渲染，布局绝不重排。
                            var img = MakeImageElement(w, h, null);
                            RegisterPending(pendingIndex, pendingOrder, imgKey, src, chapterIndex,
                                dw, dh, px.Width, px.Height, rasterizationScale, img);
                            return Task.FromResult<Image?>(img);
                        }

                        // 兜底：预扫描未覆盖到的 src（如脚本动态拼出的引用），走原来的异步读头
                        return ResolveImageSlowAsync(chapterIndex, src, qMaxW, qMaxH, hBudget,
                            rasterizationScale, pendingIndex, pendingOrder, hint);
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"image resolve failed: src={src} err={ex.Message}");
                        return Task.FromResult<Image?>(null);
                    }
                }, css, maxImageWidth, tableBudgetHeight, ct, cleanedXhtml, parseLimit,
                   preparedDoc,
                   // 本章在压缩包内的路径：正文里相对 href 的解析基准
                   _book.SpineHrefs[chapterIndex],
                   normalizeAnchors);

                content.PendingImages = pendingOrder;
                return content;
            }
            finally
            {
                _chapterParseGate.Release();
            }
        }

        /// <summary>
        /// 分页模式：扁平章节走“段落级懒加载”——首屏只解析前一小批顶层节点，
        /// 其余段落由排版流按需续解，不再整章一次性物化成 UI 对象。
        /// body 被单个容器整体包裹的章节退回前缀解析 + 整章补齐（与旧行为一致，
        /// 避免在半个块处截断），损坏/无 DOM 的章节同样退回旧路径。
        /// </summary>
        public async Task<ChapterContent> GetChapterBlocksStreamingAsync(
            int chapterIndex, double maxImageWidth, double maxImageHeight,
            double rasterizationScale, double tableHeight, CancellationToken ct,
            int initialTopLevelNodes, string? seekText = null)
        {
            if ((uint)chapterIndex >= (uint)_book.SpineHrefs.Count)
                return new ChapterContent { Blocks = new List<Block>() };
            if (!double.IsFinite(maxImageWidth) || maxImageWidth <= 0) maxImageWidth = 520;
            if (!double.IsFinite(maxImageHeight) || maxImageHeight <= 0) maxImageHeight = 720;
            double tableBudgetHeight = double.IsNaN(tableHeight) ? maxImageHeight : tableHeight;
            int initial = Math.Max(1, initialTopLevelNodes);

            if (!_xhtmlCache.TryGetValue(chapterIndex, out var xhtml))
            {
                xhtml = await _book.ReadChapterXhtmlAsync(chapterIndex, ct);
                // 与 GetChapterBlocksAsync 同一口径：空串不入缓存，否则本章永久空白。
                if (string.IsNullOrEmpty(xhtml))
                    return new ChapterContent { Blocks = new List<Block>() };
                _xhtmlCache.Add(chapterIndex, xhtml);
            }
            if (!_cleanCache.TryGetValue(chapterIndex, out var cleanedXhtml))
            {
                cleanedXhtml = XhtmlHelper.Clean(xhtml);
                _cleanCache.Add(chapterIndex, cleanedXhtml);
            }
            AdaptTextBudget(cleanedXhtml.Length);

            // 首屏只预取前几页可能用到的插图尺寸，其余在续解到对应段落时再补
            int sizePrefetchLimit = Math.Max(32, initial + 8);
            var sizesTask = PreloadChapterImageSizesAsync(chapterIndex, xhtml, ct, sizePrefetchLimit);
            var cssTask = LoadChapterCssAsync(chapterIndex, xhtml, ct);
            await Task.WhenAll(sizesTask, cssTask);
            ct.ThrowIfCancellationRequested();
            var sizes = await sizesTask;
            var css = await cssTask;
            await EnsureEmbeddedFontsAsync(css, chapterIndex, ct);
            ct.ThrowIfCancellationRequested();

            await _chapterParseGate.WaitAsync(ct);
            ChapterContent content;
            try
            {
                XDocument? preparedDoc;
                bool normalizeAnchors = true;
                if (_docCache.TryGetValue(chapterIndex, out var cachedDoc))
                {
                    preparedDoc = cachedDoc;
                    normalizeAnchors = false;
                }
                else
                {
                    try
                    {
                        preparedDoc = await Task.Run(() =>
                        {
                            var doc = XDocument.Parse(cleanedXhtml);
                            XhtmlBlockParser.NormalizeDocumentForReuse(doc);
                            return doc;
                        }, ct);
                        _docCache.Add(chapterIndex, preparedDoc);
                        normalizeAnchors = false;
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        App.Trace($"chapter {chapterIndex} XHTML parse failed, fallback to plain text: " +
                                  $"{ex.GetType().Name}: {ex.Message}");
                        preparedDoc = null;
                    }
                }

                double qMaxW = QuantizeSize(maxImageWidth);
                double qMaxH = QuantizeSize(maxImageHeight);
                double vGap = _style.FontSize * 0.5;
                double hBudget = qMaxH - 2 * vGap - 4;
                if (hBudget < 16) hBudget = Math.Max(16, qMaxH * 0.5);

                var pendingIndex = new Dictionary<string, PendingImage>(StringComparer.Ordinal);
                var pendingOrder = new List<PendingImage>();

                Func<string, ImageSizeHint?, Task<Image?>> resolver = (src, hint) =>
                {
                    try
                    {
                        var imgKey = $"{chapterIndex}|{src}|{qMaxW:F0}x{qMaxH:F0}" +
                                     $"|s{rasterizationScale:0.###}";
                        if (_imageCache.TryGetValue(imgKey, out var cached) &&
                            CanReuseCached(cached, qMaxW, hBudget, rasterizationScale, hint))
                        {
                            var (cw, ch) = DisplaySize(cached.PixelWidth, cached.PixelHeight, qMaxW, hBudget, hint);
                            return Task.FromResult<Image?>(MakeImageElement(cw, ch, cached.Source));
                        }
                        // 命中但位图不够清晰：剔除旧条目，按当前尺寸重新解码
                        if (_imageCache.ContainsKey(imgKey)) _imageCache.Remove(imgKey);
                        if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                            return TryResolveDataUriAsync(src, imgKey, qMaxW, hBudget, hint);
                        if (sizes.TryGetValue(src, out var px) && px.Width > 0 && px.Height > 0)
                        {
                            var (w, h) = DisplaySize(px.Width, px.Height, qMaxW, hBudget, hint);
                            var (dw, dh) = DisplaySize(px.Width, px.Height, qMaxW, qMaxH, hint);
                            var img = MakeImageElement(w, h, null);
                            RegisterPending(pendingIndex, pendingOrder, imgKey, src, chapterIndex,
                                dw, dh, px.Width, px.Height, rasterizationScale, img);
                            return Task.FromResult<Image?>(img);
                        }
                        return ResolveImageSlowAsync(chapterIndex, src, qMaxW, qMaxH, hBudget,
                            rasterizationScale, pendingIndex, pendingOrder, hint);
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"image resolve failed: src={src} err={ex.Message}");
                        return Task.FromResult<Image?>(null);
                    }
                };

                if (IsFlatTopLevelDocument(preparedDoc, initial))
                {
                    content = await XhtmlBlockParser.BeginParseAsync(
                        xhtml, _style, resolver, css, maxImageWidth, tableBudgetHeight, ct,
                        cleanedXhtml, initial, preparedDoc, _book.SpineHrefs[chapterIndex],
                        normalizeAnchors, seekText);
                }
                else
                {
                    // 容器包裹整章：沿用原有预算解析；纯文字短章仍整章解析，避免二遍排版
                    int parseLimit = IsCheapTextChapter(cleanedXhtml) ? int.MaxValue : initial;
                    content = await XhtmlBlockParser.ParseAsync(
                        xhtml, _style, resolver, css, maxImageWidth, tableBudgetHeight, ct,
                        cleanedXhtml, parseLimit, preparedDoc, _book.SpineHrefs[chapterIndex],
                        normalizeAnchors);
                }
                content.PendingImages = pendingOrder;
            }
            finally
            {
                _chapterParseGate.Release();
            }

            // 续解析同样要进入解析串行区：取消中的旧解析与新解析不能同时遍历 DOM
            if (content.ParseMoreAsync is { } more)
            {
                content.ParseMoreAsync = async token =>
                {
                    await _chapterParseGate.WaitAsync(token);
                    try { return await more(token); }
                    finally { _chapterParseGate.Release(); }
                };
            }
            return content;
        }

        /// <summary>body 的直接节点是否足够多、可以按顶层节点安全续解（扁平章节）。</summary>
        private static bool IsFlatTopLevelDocument(XDocument? doc, int minNodes)
        {
            if (doc?.Root == null) return false;
            var body = doc.Root.Descendants()
                           .FirstOrDefault(e => e.Name.LocalName == "body") ?? doc.Root;
            int count = 0;
            foreach (var node in body.Nodes())
            {
                if (node is XText text && string.IsNullOrWhiteSpace(text.Value)) continue;
                if (++count > minNodes) return true;
            }
            return false;
        }

        /// <summary>
        /// 按当前栏宽与高度预算算出插图的显示尺寸（等比、不超过原图）。
        /// 高度预算含「段上下呼吸间距 + 分页安全余量」，与分页引擎判定基准一致。
        /// <paramref name="hint"/> 为作者在 HTML 属性 / CSS 中指定的显示尺寸：
        /// 先按它把原图收窄到目标尺寸（只缩不放大，保持宽高比），再受栏宽高
        /// 预算钳制。没有提示时行为与从前一致（按原图像素尺寸）。
        /// </summary>
        private static (int Width, int Height) DisplaySize(int pixelW, int pixelH,
            double qMaxW, double hBudget, ImageSizeHint? hint = null)
        {
            if (pixelW <= 0 || pixelH <= 0) return (1, 1);
            double w = pixelW, h = pixelH;
            // 作者指定尺寸：装饰性小图（分隔点、题花）常是高分辨率源图 +
            // 很小的显示尺寸，不据此收窄会按原图像素尺寸撑满整栏
            double aw = hint?.Width ?? 0, ah = hint?.Height ?? 0;
            if (aw > 0 || ah > 0)
            {
                double s = 1.0;
                if (aw > 0) s = Math.Min(s, aw / w);
                if (ah > 0) s = Math.Min(s, ah / h);
                if (s < 1.0) { w *= s; h *= s; }
            }
            double scale = Math.Min(1.0, Math.Min(qMaxW / w, hBudget / h));
            int rw = Math.Max(1, (int)Math.Round(w * scale));
            int rh = Math.Max(1, (int)Math.Round(h * scale));
            return (rw, rh);
        }

        /// <summary>首屏整章解析的纯文字章长度上限：超过后仍走前缀快路径，
        /// 避免把一个几十万字的大章一次性物化成 Paragraph 拖慢首屏。</summary>
        private const int CheapTextChapterChars = 200_000;
        /// <summary>纯文字章允许夹带的装饰性插图上限。真实图文书一章数百张，
        /// 会走前缀路径；文学书常见的几张小插图不应因此触发整章重排。</summary>
        private const int CheapTextMaxImages = 16;

        /// <summary>
        /// 是否是「适合首屏一次性整章解析」的纯文字章节：不含表格/注音，
        /// 插图只允许少量装饰图，且长度有限。这种章节只排一遍，避免
        /// 前缀解析后再触发整章重排，把同一批段落完整排版两次（大章会卡顿数秒）。
        /// </summary>
        private static bool IsCheapTextChapter(string cleanedXhtml)
        {
            if (cleanedXhtml.Length == 0 || cleanedXhtml.Length > CheapTextChapterChars)
                return false;
            if (cleanedXhtml.IndexOf("<table", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cleanedXhtml.IndexOf("<ruby", StringComparison.OrdinalIgnoreCase) >= 0 ||
                cleanedXhtml.IndexOf("<svg", StringComparison.OrdinalIgnoreCase) >= 0)
                return false;
            int images = 0;
            int index = 0;
            while ((index = cleanedXhtml.IndexOf("<img", index, StringComparison.OrdinalIgnoreCase)) >= 0)
            {
                if (++images > CheapTextMaxImages) return false;
                index += 4;
            }
            return true;
        }

        /// <summary>
        /// 抽取一章 XHTML 里的全部图片引用（<![CDATA[<img src>]]> 与 SVG 的 <![CDATA[<image href/xlink:href>]]>）。
        /// 只做一遍轻量正则扫描，用于批量预取尺寸；个别漏网不影响正确性（解析时会走兜底）。
        /// </summary>
        private static IEnumerable<string> ExtractImageSources(string xhtml)
        {
            if (string.IsNullOrEmpty(xhtml)) yield break;
            foreach (Match tag in ImageTagRegex.Matches(xhtml))
            {
                var m = ImgSrcAttrRegex.Match(tag.Value);
                if (!m.Success) m = ImgHrefAttrRegex.Match(tag.Value);
                if (!m.Success) continue;
                var src = m.Groups[1].Success ? m.Groups[1].Value
                        : m.Groups[2].Success ? m.Groups[2].Value
                        : m.Groups[3].Value;
                // 原始标签里的属性值仍是 XML 实体形式（如 a&amp;b.jpg）：
                // 必须与 XDocument 解析后的属性值一致，否则尺寸表查表全落空。
                if (!string.IsNullOrWhiteSpace(src))
                    yield return System.Net.WebUtility.HtmlDecode(src);
            }
        }

        /// <summary>
        /// 批量预热本章全部插图的尺寸：只解析路径去重后交给 I/O 层并行读取，
        /// 读到的结果以「原始 src → 尺寸」返回，供解析阶段同步查表。
        /// 失败不影响任何功能（解析时会自动兜底）。
        /// </summary>
        private async Task<Dictionary<string, (int Width, int Height)>> PreloadChapterImageSizesAsync(
            int chapterIndex, string xhtml, CancellationToken ct = default,
            int maxSources = int.MaxValue)
        {
            var result = new Dictionary<string, (int Width, int Height)>(StringComparer.Ordinal);
            var pathBySrc = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var src in ExtractImageSources(xhtml))
            {
                // 只看前 maxSources 张（按文档顺序）：首屏快速路径没必要为整章图片解压头部
                if (pathBySrc.Count >= maxSources) break;
                if (pathBySrc.ContainsKey(src)) continue;
                var path = _book.ResolveImagePath(chapterIndex, src);
                if (path != null) pathBySrc[src] = path;
            }
            if (pathBySrc.Count == 0) return result;

            var byPath = await _book.PreloadImageSizesAsync(pathBySrc.Values, ct).ConfigureAwait(false);
            foreach (var kv in pathBySrc)
                if (byPath.TryGetValue(kv.Value, out var sz)) result[kv.Key] = sz;
            return result;
        }

        /// <summary>
        /// 内嵌 data URI 插图（data:image/png;base64,…）：这类 src 不走 zip 路径，
        /// ResolveImagePath 会明确拒绝，旧实现直接返回 null → 图片静默消失。
        /// 这里在 UI 线程解码后直接放入位图缓存，让常规缓存命中路径渲染它。
        /// </summary>
        private async Task<Image?> TryResolveDataUriAsync(string src, string imgKey,
            double qMaxW, double hBudget, ImageSizeHint? hint)
        {
            if (!src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)) return null;
            int comma = src.IndexOf(',');
            if (comma < 0) return null;
            byte[] bytes;
            try
            {
                var meta = src[..comma];
                var payload = src[(comma + 1)..];
                bytes = meta.EndsWith(";base64", StringComparison.OrdinalIgnoreCase)
                    ? Convert.FromBase64String(payload)
                    : System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(payload));
            }
            catch (Exception ex)
            {
                App.Trace($"data URI image decode failed: {ex.Message}");
                return null;
            }
            if (bytes.Length == 0) return null;
            try
            {
                var bmp = new BitmapImage();
                using (var ms = new MemoryStream(bytes))
                    await bmp.SetSourceAsync(ms.AsRandomAccessStream());
                if (bmp.PixelWidth <= 0 || bmp.PixelHeight <= 0) return null;
                var (w, h) = DisplaySize(bmp.PixelWidth, bmp.PixelHeight, qMaxW, hBudget, hint);
                _imageCache.Add(imgKey, new CachedImage
                {
                    Source = bmp,
                    PixelWidth = bmp.PixelWidth,
                    PixelHeight = bmp.PixelHeight,
                    DecodeWidth = bmp.PixelWidth
                });
                return MakeImageElement(w, h, bmp);
            }
            catch (Exception ex)
            {
                App.Trace($"data URI image render failed: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 慢路径：预扫描没有覆盖到的图片引用。保持旧行为——先查缓存，
        /// 再解压头部取尺寸，登记待解码。
        /// </summary>
        private async Task<Image?> ResolveImageSlowAsync(int chapterIndex, string src,
            double qMaxW, double qMaxH, double hBudget, double rasterizationScale,
            Dictionary<string, PendingImage> pendingIndex, List<PendingImage> pendingOrder,
            ImageSizeHint? hint = null)
        {
            try
            {
                var imgKey = $"{chapterIndex}|{src}|{qMaxW:F0}x{qMaxH:F0}" +
                             $"|s{rasterizationScale:0.###}";
                if (_imageCache.TryGetValue(imgKey, out var cached))
                {
                    var (cw, ch) = DisplaySize(cached.PixelWidth, cached.PixelHeight, qMaxW, hBudget, hint);
                    return MakeImageElement(cw, ch, cached.Source);
                }
                if (_imageCache.ContainsKey(imgKey)) _imageCache.Remove(imgKey);
                if (src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase))
                    return await TryResolveDataUriAsync(src, imgKey, qMaxW, hBudget, hint)
                        .ConfigureAwait(true);

                // 不用 ConfigureAwait(false)：后面要创建 Image / Paragraph 等
                // XAML 对象，必须回到调用方（UI 线程）的上下文执行。
                var header = await _book.ReadImageHeaderAsync(chapterIndex, src);
                if (header == null || header.Value.Width == 0 || header.Value.Height == 0)
                {
                    // 解头失败 ≠ 图片坏掉：前缀读取瞬时失败、句柄池争用、WIC 抖动
                    // 都会让解头拿不到尺寸。若就此丢图，这张图在本章内再没有第二次
                    // 机会（既没建 Image 元素、也没登记待解码，解码流水线的重试覆盖不到），
                    // 表现为永久空白。这里退回整条目读取 + 直接解码：既能拿到真实尺寸
                    // （占位尺寸必须准确，否则解码后尺寸突变会让分页重排），
                    // 也能立刻把图显示出来；真正损坏的图会在这一步失败并被丢弃。
                    App.Trace($"image header missing, fallback to full decode: chapter={chapterIndex} src={src}");
                    var fallback = await TryDecodeImageWithoutHeaderAsync(chapterIndex, src, imgKey,
                        qMaxW, hBudget, rasterizationScale, hint).ConfigureAwait(true);
                    if (fallback == null) return null;
                    return MakeImageElement(fallback.Value.Width, fallback.Value.Height, fallback.Value.Source);
                }
                var (w, h) = DisplaySize(header.Value.Width, header.Value.Height, qMaxW, hBudget, hint);
                var (dw, dh) = DisplaySize(header.Value.Width, header.Value.Height, qMaxW, qMaxH, hint);
                var img = MakeImageElement(w, h, null);
                RegisterPending(pendingIndex, pendingOrder, imgKey, src, chapterIndex,
                    dw, dh, header.Value.Width, header.Value.Height, rasterizationScale, img);
                return img;
            }
            catch (Exception ex)
            {
                App.Trace($"image resolve failed: src={src} err={ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 解头失败时的兜底：整条目读取 + 直接解码。
        /// 先用纯托管解析器从字节里取原始像素尺寸（不解码就能知道图有多大），
        /// 按显示尺寸算出解码宽度再解码，避免按解码后的尺寸反推显示大小导致图偏窄；
        /// 托管解析器不认识的格式才整图解码一次，从解码结果取尺寸。
        /// 返回 null 表示这张图确实解不出来（真坏图），调用方据此丢弃。
        /// </summary>
        private async Task<(int Width, int Height, BitmapImage Source)?> TryDecodeImageWithoutHeaderAsync(
            int chapterIndex, string src, string imgKey, double qMaxW, double hBudget,
            double rasterizationScale, ImageSizeHint? hint)
        {
            byte[]? bytes;
            try { bytes = await _book.ReadImageAsync(chapterIndex, src).ConfigureAwait(true); }
            catch (Exception ex)
            {
                App.Trace($"image bytes read failed: src={src} err={ex.Message}");
                return null;
            }
            if (bytes == null || bytes.Length == 0) return null;

            var orig = EpubBook.ParseImageSizeFromBytes(bytes);
            try
            {
                if (orig.HasValue)
                {
                    var (w, h) = DisplaySize(orig.Value.Width, orig.Value.Height, qMaxW, hBudget, hint);
                    double scale = rasterizationScale;
                    if (!double.IsFinite(scale) || scale < 1) scale = 1;
                    if (scale > 2) scale = 2;
                    int decodeWidth = (int)Math.Ceiling(Math.Max(1, w) * scale * ImageDecodeOversample);
                    if (decodeWidth > orig.Value.Width) decodeWidth = orig.Value.Width;
                    if (decodeWidth < 1) decodeWidth = 1;
                    var bmp = new BitmapImage
                    {
                        DecodePixelType = DecodePixelType.Physical,
                        DecodePixelWidth = decodeWidth
                    };
                    using (var ms = new MemoryStream(bytes, false))
                    using (IRandomAccessStream ras = ms.AsRandomAccessStream())
                    {
                        ras.Seek(0);
                        await bmp.SetSourceAsync(ras).AsTask().ConfigureAwait(true);
                    }
                    _imageCache.Add(imgKey, new CachedImage
                    {
                        Source = bmp,
                        PixelWidth = orig.Value.Width,
                        PixelHeight = orig.Value.Height,
                        DecodeWidth = decodeWidth
                    });
                    return (w, h, bmp);
                }

                // 托管解析器不认识的格式：整图解码一次，从解码结果拿尺寸
                var full = new BitmapImage();
                using (var ms = new MemoryStream(bytes, false))
                using (IRandomAccessStream ras = ms.AsRandomAccessStream())
                {
                    ras.Seek(0);
                    await full.SetSourceAsync(ras).AsTask().ConfigureAwait(true);
                }
                if (full.PixelWidth <= 0 || full.PixelHeight <= 0) return null;
                var (fw, fh) = DisplaySize(full.PixelWidth, full.PixelHeight, qMaxW, hBudget, hint);
                _imageCache.Add(imgKey, new CachedImage
                {
                    Source = full,
                    PixelWidth = full.PixelWidth,
                    PixelHeight = full.PixelHeight,
                    DecodeWidth = full.PixelWidth
                });
                return (fw, fh, full);
            }
            catch (Exception ex)
            {
                App.Trace($"image decode without header failed: src={src} err={ex.Message}");
                return null;
            }
        }

        /// <summary>样式表读取上限：CSS 不可能很大，设个小上限防止异常条目占内存。</summary>
        private const long MaxCssBytes = 2L * 1024 * 1024;

        /// <summary>
        /// 收集章节用到的全部 CSS：XHTML 内联 &lt;style&gt; 块 + head 中通过
        /// &lt;link rel=stylesheet&gt; 引用的外部样式表，按引用顺序拼接（后加载的优先级更高）。
        /// 结果按章节缓存，翻页/重排时不重复解压样式表。
        /// </summary>
        private async Task<EpubCss?> LoadChapterCssAsync(int chapterIndex, string xhtml,
            CancellationToken ct)
        {
            // 命中缓存直接返回，不必进任何门
            if (_cssCache.TryGetValue(chapterIndex, out var cacheHit)) return cacheHit;
            var cssGate = _cssChapterGates.GetOrAdd(chapterIndex, _ => new SemaphoreSlim(1, 1));
            await cssGate.WaitAsync(ct);
            try
            {
                // 同一章的上一个持锁调用可能刚被取消：拿到锁后先确认本轮仍然有效
                ct.ThrowIfCancellationRequested();
                if (_cssCache.TryGetValue(chapterIndex, out var cached)) return cached;

                var sb = new System.Text.StringBuilder();
                // 读取失败的样式表不能让残缺结果进入 LRU 缓存
                bool cssReadFailed = false;
                var seenCssPaths = new HashSet<string>(StringComparer.Ordinal);
                int cssLinkCount = 0;

                // link 与 style 按在文档中出现的真实顺序交错拼接：
                // 全 link 再全 style 会把 A→B→C 的级联顺序改成 A→C→B。
                var entries = new List<(int Offset, bool IsStyle, string Text)>();
                foreach (System.Text.RegularExpressions.Match lm in LinkTagRegex.Matches(xhtml))
                    entries.Add((lm.Index, false, lm.Value));
                foreach (var block in CollectStyleBlocks(xhtml))
                    entries.Add((block.Offset, true, block.Content));
                entries.Sort((a, b) => a.Offset.CompareTo(b.Offset));

                string chapterPath = (uint)chapterIndex < (uint)_book.SpineHrefs.Count
                    ? _book.SpineHrefs[chapterIndex] : "";
                foreach (var entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (entry.IsStyle)
                    {
                        sb.AppendLine(entry.Text);
                        if (sb.Length > MaxCssCharsPerChapter)
                        {
                            App.Trace($"chapter {chapterIndex} CSS inline budget exceeded, skip rest");
                            break;
                        }
                        continue;
                    }
                    var tag = entry.Text;
                    var rel = Attr(tag, "rel");
                    if (!rel.Contains("stylesheet", StringComparison.OrdinalIgnoreCase)) continue;
                    // 打印样式表不能参与屏幕排版；但 (min-width:…) 这类特性查询
                    // 是屏幕适配样式，必须接受，否则响应式 EPUB 会整章变素。
                    var media = Attr(tag, "media");
                    if (!string.IsNullOrWhiteSpace(media))
                    {
                        var m = media.ToLowerInvariant();
                        if (m.Contains("print") ||
                            (!m.Contains("all") && !m.Contains("screen") && !m.Contains('('))) continue;
                    }
                    var href = Attr(tag, "href");
                    if (string.IsNullOrWhiteSpace(href)) continue;
                    try
                    {
                        var path = _book.ResolveImagePath(chapterIndex, href);
                        if (path == null) continue;
                        if (!seenCssPaths.Add(path)) continue;
                        // 只统计真正要解压的 stylesheet：icon / 打印样式 / 空 href
                        // 不能消耗单章配额，否则合法 EPUB 的正样式表会被误跳过。
                        // 恶意 EPUB 仍不能靠重复引用放大：同路径已去重，且总量受限。
                        if (cssLinkCount >= MaxCssLinksPerChapter)
                        {
                            App.Trace($"chapter {chapterIndex} CSS link count exceeded, skip rest");
                            break;
                        }
                        cssLinkCount++;
                        // 取消直接贯穿到解压读取：翻章后不再继续 inflate 旧章 CSS
                        var bytes = await _book.ReadEntryBytesAsync(path, MaxCssBytes, ct)
                            .ConfigureAwait(false);
                        ct.ThrowIfCancellationRequested();
                        if (bytes is { Length: > 0 })
                        {
                            // 与章节正文共用编码探测：日文 Shift_JIS / 中文 GBK
                            // 样式表旧版硬编码 UTF-8 会整份乱码
                            var text = EpubBook.DecodeXmlText(bytes);
                            sb.AppendLine(RebaseCssUrls(text, path, chapterPath));
                            if (sb.Length > MaxCssCharsPerChapter)
                            {
                                App.Trace($"chapter {chapterIndex} CSS total budget exceeded, skip rest");
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex)
                    {
                        // 读取异常不能把残缺 CSS 当作完整结果缓存，下次打开还要能重试
                        cssReadFailed = true;
                        App.Trace($"chapter css read failed: {ex.Message}");
                    }
                }

                // 取消后绝不能把“半份 CSS”写进缓存：下次正常打开会拿到残缺样式
                ct.ThrowIfCancellationRequested();
                var css = EpubCss.Parse(sb.ToString());
                ct.ThrowIfCancellationRequested();
                // 有样式表读取失败时不缓存残缺结果，翻回该章会重新加载
                if (!cssReadFailed) _cssCache.Add(chapterIndex, css);
                return css;
            }
            finally
            {
                cssGate.Release();
            }
        }

        /// <summary>
        /// 按本书 CSS 里实际出现的 @font-face 按需解压并注册内嵌字体。
        /// 只在首次遇到该样式表时做一次 zip 读取 + 本地写盘；失败静默降级到
        /// 用户字体，绝不影响章节渲染。打开书籍时不会预读任何字体文件。
        /// </summary>
        private async Task EnsureEmbeddedFontsAsync(EpubCss? css, int chapterIndex,
            CancellationToken ct)
        {
            if (css == null || css.FontFaces.Count == 0) return;
            foreach (var (family, url, weight, style) in css.FontFaces)
            {
                // 同一族名的不同 URL/字重/样式必须分别加载，避免 regular/bold/italic
                // 相互覆盖导致字形与分页宽度都错。
                var fontKey = family.ToLowerInvariant() + "\u0000" + url +
                              "\u0000" + weight + "\u0000" + style;
                if (_fontFacesLoaded.ContainsKey(fontKey)) continue;
                try
                {
                    var path = _book.ResolveImagePath(chapterIndex, url);
                    if (path == null) continue;
                    // 不能用 ConfigureAwait(false)：紧接着要创建 FontFamily
                    // （WinUI XAML 对象），必须回到调用方的 UI 上下文，
                    // 否则 new FontFamily 抛 RPC_E_WRONG_THREAD 被下面 catch 吞掉，
                    // 表现为书内嵌字体静默失效。
                    var bytes = await _book.ReadEntryBytesAsync(path, MaxEmbeddedFontBytes, ct);
                    // 只有真正注册成功才标记：一次路径解析/写盘失败不该让
                    // 本会话永远放弃这个字体。
                    if (bytes is { Length: > 0 } &&
                        FontFamilyCache.RegisterEmbeddedFont(family, bytes, weight, style))
                        _fontFacesLoaded.TryAdd(fontKey, 0);
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    App.Trace($"embedded font '{family}' load failed: {ex.Message}");
                }
            }
        }

        /// <summary>从单个 HTML 标签文本中提取属性值（兼容单/双引号、无引号）。</summary>
        private static string Attr(string tag, string name)
        {
            var m = GetAttrRegex(name).Match(tag);
            if (!m.Success) return "";
            var raw = m.Groups[1].Success ? m.Groups[1].Value
                : m.Groups[2].Success ? m.Groups[2].Value
                : m.Groups[3].Value;
            // 这里读的是未经过 XDocument 的原始标签文本，属性值仍是 XML 实体形式。
            // 文件名含 & 时按规范写成 a&amp;b.css，不反转义会找不到样式表 / 字体。
            return System.Net.WebUtility.HtmlDecode(raw);
        }

        /// <summary>构造一个已确定显示尺寸的 Image（Source 可为空，供延迟解码占位）。</summary>
        private static Image MakeImageElement(double w, double h, ImageSource? source) => new()
        {
            Source = source,
            Stretch = Stretch.Uniform,
            Width = w,
            Height = h,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        /// <summary>把一张待解码插图登记进本次分页的待解码列表：按 key 合并，
        /// 同一 key 的多个 Image 元素共享一次解码结果。</summary>
        /// <param name="w">解码宽度（按栏宽上限，不含字号相关呼吸间距）。</param>
        /// <param name="h">解码高度。</param>
        /// <param name="pixelW">图片原始像素宽（供后续按不同栏宽/字号重算显示尺寸）。</param>
        /// <param name="pixelH">图片原始像素高。</param>
        private static void RegisterPending(Dictionary<string, PendingImage> index, List<PendingImage> order,
            string key, string src, int chapter, int w, int h, int pixelW, int pixelH,
            double scale, Image img)
        {
            if (index.TryGetValue(key, out var existing))
            {
                bool grew = w > existing.TargetWidth || h > existing.TargetHeight;
                // 流式续解析可能在解码完成后才遇到同一张图：此时调用方按 decoded 标志
                // 跳过重试，新 Target 必须直接继承已有 Source，否则该插图永久空白。
                // 但如果新位置更大，旧位图是按小尺寸解码的，不能复用；标记后让
                // 解码流水线忽略缓存并按新的最大尺寸重解一次。
                if (existing.Targets.Count > 0 && existing.Targets[0].Source != null && !grew)
                    img.Source = existing.Targets[0].Source;
                else if (grew && existing.Targets.Count > 0 && existing.Targets[0].Source != null)
                    existing.NeedsReDecode = true;
                existing.Targets.Add(img);
                // 同一张图在同一章里可能被指定了不同的显示尺寸（如题花一处 1em、
                // 一处 3em）：解码目标取各项的最大值，避免大尺寸那处被小尺寸
                // 的解码结果拉模糊
                existing.TargetWidth = Math.Max(existing.TargetWidth, w);
                existing.TargetHeight = Math.Max(existing.TargetHeight, h);
                return;
            }
            var pi = new PendingImage
            {
                CacheKey = key,
                Src = src,
                ChapterIndex = chapter,
                TargetWidth = w,
                TargetHeight = h,
                PixelWidth = pixelW,
                PixelHeight = pixelH,
                RasterizationScale = scale,
                Targets = new List<Image> { img }
            };
            index[key] = pi;
            order.Add(pi);
        }

        /// <summary>
        /// 只解码指定下标的插图，用于「只解当前页附近」的按需解码。
        /// 不在列表里的插图保持占位状态，翻到附近时再补解。
        /// 解码顺序沿用调用方给定的顺序（调用方按「距当前页远近」排过序，
        /// 快翻时先出眼前这一页）；重复下标只解一次。
        /// </summary>
        public Task DecodePendingRangeAsync(ChapterContent content, IEnumerable<int> indices,
            CancellationToken ct = default)
        {
            var items = content.PendingImages;
            var seen = new HashSet<int>();
            var ordered = new List<PendingImage>();
            foreach (var i in indices)
            {
                if ((uint)i >= (uint)items.Count) continue;
                if (!seen.Add(i)) continue;
                ordered.Add(items[i]);
            }
            return RunDecodePipelineAsync(ordered, null, ct);
        }

        /// <summary>解码预读窗口：同时在飞的解压任务数。</summary>
        private const int ReadAheadImages = 3;

        /// <summary>
        /// 解码流水线：解压（zip 读取）与像素解码（WIC）都尽量放在线程池上执行，
        /// 只有 <see cref="Image.Source"/> 赋值必须回到 UI 线程——图多章节的
        /// 「图片慢慢浮出 / 翻章顿卡」由此不再占用 UI 线程。个别环境下后台解码
        /// 或跨线程赋值不可用时，按项自动回退为 UI 线程解码（旧行为），
        /// 并在本进程内记住该结论，不再重复无效尝试。
        /// </summary>
        private async Task RunDecodePipelineAsync(List<PendingImage> ordered,
            IProgress<(int Done, int Total)>? progress, CancellationToken ct)
        {
            if (ordered.Count == 0) return;
            // 管道通常在 UI 线程上推进；个别宿主（无 DispatcherQueue 的上下文）取不到
            // 当前线程队列时回退主窗口队列，绝不能让 AssignSources 因 dq 为 null 而
            // 静默跳过赋值——那会让插图永久空白。
            var dq = DispatcherQueue.GetForCurrentThread() ?? App.MainWindowInstance?.DispatcherQueue;

            int total = ordered.Count;
            int done = 0;
            var queue = new Queue<PendingImage>(ordered);
            var inflight = new List<(PendingImage Item, Task<byte[]?> Task)>();

            // 装填预读窗口：已在位图缓存里的直接复用（不再解压一次），
            // 其余的排到线程池并行预读，让解压与解码形成流水线。
            void FillWindow()
            {
                while (inflight.Count < ReadAheadImages && queue.Count > 0)
                {
                    var next = queue.Dequeue();
                    // 新位置比已解码尺寸更大：旧缓存必须作废并按新尺寸重解，
                    // 否则大图位置会一直复用按小尺寸解码的模糊位图。
                    if (next.NeedsReDecode)
                    {
                        _imageCache.Remove(next.CacheKey);
                        next.NeedsReDecode = false;
                    }
                    if (_imageCache.TryGetValue(next.CacheKey, out var hit))
                    {
                        // 缓存命中的位图源也可能是后台线程创建的：统一走带兜底的赋值。
                        // 赋值失败绝不能计入完成，否则调用方不会再重试，图永久空白。
                        if (AssignSourcesSafe(dq, next, hit.Source, Array.Empty<byte>()))
                        {
                            done++;
                            progress?.Report((done, total));
                        }
                        else
                        {
                            // 坏缓存已在兜底里剔除：重新读一次字节并解码，
                            // 不要直接把这张图丢出队列（否则本轮再无机会显示）。
                            inflight.Add(StartRead(next, ct));
                        }
                        continue;
                    }
                    inflight.Add(StartRead(next, ct));
                }
            }

            FillWindow();
            while (inflight.Count > 0)
            {
                // 必须抛 OCE 而不是普通 return：调用方（ReaderPage）靠 catch(OCE)
                // 区分「目标页变了、没轮到的图不计失败」与「真的解码失败」。
                // 普通 return 会得到 Task 成功完成的假象，把没轮到的图计入失败次数，
                // 快翻几次后正常插图被误判为坏图、永久空白。
                ct.ThrowIfCancellationRequested();
                var (it, readTask) = inflight[0];
                inflight.RemoveAt(0);
                FillWindow();

                byte[]? bytes = null;
                bool failed = false;
                try { bytes = await readTask.ConfigureAwait(true); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    failed = true;
                    App.Trace($"read image failed: src={it.Src} " +
                              $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                }

                bool decoded = false;
                if (bytes is { Length: > 0 })
                {
                    var bmp = await DecodeImageAsync(it, bytes).ConfigureAwait(true);
                    if (bmp != null)
                    {
                        decoded = AssignSourcesSafe(dq, it, bmp, bytes);
                    }
                }
                else
                {
                    failed = true;
                    App.Trace(bytes == null
                        ? $"pending decode: read failed src={it.Src}"
                        : $"pending decode: empty bytes src={it.Src}");
                }

                // 失败项不计入完成：调用方按 (done < total) 判断是否还需要重试，
                // 原先把它算作已完成会让这张图在整个会话里永久空白。
                if (!failed && decoded)
                {
                    done++;
                    progress?.Report((done, total));
                }

                await Task.Yield();
            }
        }

        /// <summary>
        /// 解码一张插图。<see cref="BitmapImage"/> 是 XAML 依赖对象（线程亲和），
        /// 创建与 <c>SetSourceAsync</c> 必须留在 UI 线程——包进 <c>Task.Run</c> 必然
        /// 抛 RPC_E_WRONG_THREAD，且 WinRT 异常 Message 为空，日志里毫无线索；
        /// 每个进程第一批图还会白失败一次。CPU 密集的是 zip 解压（已在线程池完成），
        /// 解码本身交给 XAML 成像栈即可。
        /// </summary>
        private Task<BitmapImage?> DecodeImageAsync(PendingImage it, byte[] bytes) =>
            DecodeBytesAsync(it, bytes);

        /// <summary>
        /// 把位图源赋给全部目标 Image 元素；跨线程赋值失败（个别环境下后台创建的
        /// 位图源不能赋给 UI 线程的 Image）时，回退到「UI 线程重新解码再赋值」，
        /// 保证插图不会因兜底路径而空白。
        /// </summary>
        private bool AssignSourcesSafe(DispatcherQueue? dq, PendingImage it,
            BitmapImage bmp, byte[] bytes)
        {
            // 窗口队列已不可用时无法赋值，直接判定失败，让调用方保留重试机会。
            if (dq == null) return false;
            try
            {
                AssignSources(dq, it, bmp);
                return true;
            }
            catch (Exception ex)
            {
                // 位图无法赋给 UI 元素：必须从缓存剔除，否则后续每次缓存命中都会
                // 重复失败，永远显示不出图片。
                _imageCache.Remove(it.CacheKey);
                App.Trace($"assign image failed: src={it.Src} " +
                          $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}; re-decode");
                _ = ReDecodeAndAssignOnUiAsync(it, bytes);
                return false;
            }
        }

        /// <summary>UI 线程兜底：重新解码并赋值（缓存命中的传入字节为空时按需重读）。</summary>
        private async Task ReDecodeAndAssignOnUiAsync(PendingImage it, byte[] bytes)
        {
            try
            {
                if (bytes.Length == 0)
                    bytes = (await ReadBytesAsync(it).ConfigureAwait(true)) ?? Array.Empty<byte>();
                if (bytes.Length == 0) return;
                var bmp = await DecodeBytesAsync(it, bytes).ConfigureAwait(true);
                if (bmp != null)
                    AssignSources(
                        DispatcherQueue.GetForCurrentThread() ?? App.MainWindowInstance?.DispatcherQueue,
                        it, bmp);
            }
            catch (Exception ex)
            {
                App.Trace($"ui re-decode failed: src={it.Src} err={ex.Message}");
            }
        }

        /// <summary>把一张图的字节读取排到线程池，供流水线并行预读。</summary>
        private (PendingImage Item, Task<byte[]?> Task) StartRead(PendingImage it, CancellationToken ct) =>
            (it, Task.Run(async () =>
            {
                try { return await ReadBytesAsync(it, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    App.Trace($"read image failed: src={it.Src} err={ex.Message}");
                    return null;
                }
            }, ct));

        private async Task<byte[]?> ReadBytesAsync(PendingImage it, CancellationToken ct = default)
        {
            try { return await _book.ReadImageAsync(it.ChapterIndex, it.Src, ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                App.Trace($"read image failed: src={it.Src} err={ex.Message}");
                return null;
            }
        }

        private async Task<BitmapImage?> DecodeBytesAsync(PendingImage it, byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes, false);
                using IRandomAccessStream ras = ms.AsRandomAccessStream();
                ras.Seek(0);
                // 解码到「显示尺寸 × 设备缩放比」的物理像素：
                // 不能依赖 BitmapImage 的 Logical 模式——位图在 SetSourceAsync 时通常还没
                // 挂进可视树，取不到 XamlRoot 的缩放比就按 1x 解码，125%/150% 屏幕上再被
                // 系统放大，插图就是糊的。这里自己乘缩放比并显式按 Physical 解码，
                // 清晰度不再依赖解码时刻的运行时上下文。
                // 显示尺寸另按当前字号算出（≤ 解码尺寸），改字号/行距/边距无需重新解码。
                double scale = it.RasterizationScale;
                if (!double.IsFinite(scale) || scale < 1) scale = 1;
                if (scale > 2) scale = 2; // 200% 以上按 2x 封顶：再高只白占内存，肉眼无差异
                int decodeWidth = (int)Math.Ceiling(
                    Math.Max(1, it.TargetWidth) * scale * ImageDecodeOversample);
                // 超过原图像素宽没有意义：放大解码变不出细节，只多占内存
                if (it.PixelWidth > 0 && decodeWidth > it.PixelWidth) decodeWidth = it.PixelWidth;
                if (decodeWidth <= 0) decodeWidth = 1;
                // 面积上限只约束超长条插图（1:10 的漫画长图按栏宽等比会撑到数万像素高）：
                // 正常插图远低于上限；触顶时等比降采样，宽高比与观感不变。
                if (it.PixelWidth > 0 && it.PixelHeight > 0)
                {
                    double pixels = (double)decodeWidth * decodeWidth * it.PixelHeight / it.PixelWidth;
                    if (pixels > MaxDecodePixels)
                        decodeWidth = Math.Max(1, (int)Math.Round(
                            decodeWidth * Math.Sqrt(MaxDecodePixels / pixels)));
                }
                var bmp = new BitmapImage
                {
                    DecodePixelType = DecodePixelType.Physical,
                    DecodePixelWidth = decodeWidth
                };
                await bmp.SetSourceAsync(ras).AsTask().ConfigureAwait(true);
                // 已离页：位图仍返回给调用方（可能还有 Image 持有），但不再进缓存，
                // 否则 Dispose 清空的缓存会被在途解码重新填满
                if (_disposed) return bmp;
                _imageCache.Add(it.CacheKey, new CachedImage
                {
                    Source = bmp,
                    PixelWidth = it.PixelWidth,
                    PixelHeight = it.PixelHeight,
                    DecodeWidth = decodeWidth
                });
                return bmp;
            }
            catch (Exception ex)
            {
                App.Trace($"image decode failed: src={it.Src} err={ex.Message}");
                return null;
            }
        }

        private static void AssignSources(DispatcherQueue? dq, PendingImage it, BitmapImage bmp)
        {
            // dq 为 null 说明窗口队列已不可用：不能据此假定「在 UI 线程」，
            // 也不该抛异常触发兜底路径反复重解码；直接放弃本次赋值。
            if (dq == null) return;
            bool onUiThread = dq.HasThreadAccess;
            // 先判定再赋值：逐个 TryEnqueue 时若中途失败，会留下「部分 Image 已挂源、
            // 部分没有」的半成品状态，兜底路径只能整批重新解码再赋一次
            if (!onUiThread)
            {
                foreach (var img in it.Targets)
                    if (!dq.TryEnqueue(() => img.Source = bmp))
                        throw new InvalidOperationException("无法调度 UI 线程赋值图片");
                return;
            }
            foreach (var img in it.Targets) img.Source = bmp;
        }

        /// <summary>
        /// 方向6：当前章展示后后台预热相邻章节。仅预热 XHTML 原文与 CSS（复用现有缓存机制），
        /// 翻章时解析阶段零 I/O、几乎瞬时；图片解码本就在翻章后的后台流水线完成。
        /// 预热失败不影响任何功能；被取消（用户已翻章）时静默退出。
        /// </summary>
        public async Task PrefetchNeighborAsync(int chapterIndex, CancellationToken ct = default)
        {
            int next = chapterIndex + 1;
            if ((uint)next >= (uint)_book.SpineHrefs.Count) return;
            try
            {
                string xhtml;
                if (!_xhtmlCache.TryGetValue(next, out xhtml!))
                {
                    xhtml = await _book.ReadChapterXhtmlAsync(next, ct).ConfigureAwait(false);
                    // 与 GetChapterBlocksAsync 同口径：空串代表条目缺失/超限/临时
                    // 读取失败，缓存后同一书源内该章会永久空白且不再重试。
                    if (!string.IsNullOrEmpty(xhtml))
                        _xhtmlCache.Add(next, xhtml);
                }
                // 空串代表条目缺失/超限/临时读取失败。这里必须整体放弃预取：
                // 若继续跑 Clean 和 LoadChapterCssAsync，会把“清洗后的空串”和
                // “空 CSS”写进 _cleanCache/_cssCache；等真正翻到该章、XHTML 已
                // 读取成功时，仍会命中这两个空缓存，表现为永久空白/无样式。
                if (string.IsNullOrEmpty(xhtml)) return;

                var paths = new List<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var src in ExtractImageSources(xhtml))
                {
                    var p = _book.ResolveImagePath(next, src);
                    if (p != null && seen.Add(p)) paths.Add(p);
                }

                // CSS、插图尺寸、XHTML 预处理并行预热：尺寸只解压前缀且结果进整书
                // 尺寸表；Clean 是整章线性正则扫描，提前做掉，翻章首帧就不必在
                // UI 线程跑几百 KB~MB 的正文预处理。
                var cssTask = LoadChapterCssAsync(next, xhtml, ct);
                var sizeTask = paths.Count > 0
                    ? _book.PreloadImageSizesAsync(paths, ct)
                    : Task.FromResult(new Dictionary<string, (int Width, int Height)>());
                var cleanTask = Task.Run(() =>
                {
                    ct.ThrowIfCancellationRequested();
                    if (!_cleanCache.TryGetValue(next, out var cleaned))
                    {
                        cleaned = XhtmlHelper.Clean(xhtml);
                        _cleanCache.Add(next, cleaned);
                    }
                }, ct);
                await Task.WhenAll(cssTask, sizeTask, cleanTask).ConfigureAwait(false);
                App.Trace($"prefetch neighbor chapter {next} (xhtml+css+image sizes) done");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // 预取被下一章取代/离页取消属正常流程，不记为失败
            }
            catch (Exception ex)
            {
                App.Trace($"prefetch neighbor failed: {ex.Message}");
            }
        }

        private async Task<string> GetChapterXhtmlForTextAsync(int chapterIndex,
            CancellationToken ct)
        {
            // 与 GetChapterBlocksAsync 共用同一份章节原文缓存，避免重复解压
            if (!_xhtmlCache.TryGetValue(chapterIndex, out var xhtml))
            {
                xhtml = await _book.ReadChapterXhtmlAsync(chapterIndex, ct).ConfigureAwait(false);
                // 空串代表条目缺失/超限/临时读取失败；缓存会让该章永久空白，
                // 与 GetChapterBlocksAsync 的“空 XHTML 不入缓存”策略保持一致。
                if (!string.IsNullOrEmpty(xhtml))
                    _xhtmlCache.Add(chapterIndex, xhtml);
            }
            ct.ThrowIfCancellationRequested();
            return xhtml;
        }

        public async Task<string> GetChapterPlainTextAsync(int chapterIndex,
            CancellationToken ct = default)
        {
            var xhtml = await GetChapterXhtmlForTextAsync(chapterIndex, ct).ConfigureAwait(false);
            // 一次线性扫描同时剔除注音与标签，避免两遍全文正则。
            // 原文未经 XhtmlHelper.Clean，实体（&#160;/&nbsp; 等）必须在这里解码，
            // 否则书签摘要与进度文字会显示字面 "&nbsp;"，与正文不一致。
            var text = System.Net.WebUtility.HtmlDecode(StripMarkupForPlainText(xhtml));
            return WhitespaceRegex.Replace(text, " ").Trim();
        }

        public async Task<ChapterEstimateData> GetChapterEstimateDataAsync(int chapterIndex,
            CancellationToken ct = default)
        {
            // 与锚点偏移共用同一份解析后的 body DOM：字符数与全部锚点偏移一次取得。
            var xhtml = await GetChapterXhtmlForTextAsync(chapterIndex, ct).ConfigureAwait(false);
            return XhtmlBlockParser.GetChapterEstimateData(xhtml);
        }

        public void Dispose()
        {
            // 立即释放三类大对象：章节 XHTML 原文（每章最多 32MB 字符串）、
            // CSS、已解码位图（BitmapImage 的本机内存在包装对象被 GC/终结前
            // 不会归还）。书源离开阅读页即不可再用，清空不会影响任何功能。
            // 先冻结再清空：在途的后台解码/预取不得把刚清空的缓存重新填满。
            _disposed = true;
            _xhtmlCache.Frozen = true;
            _cleanCache.Frozen = true;
            _cssCache.Frozen = true;
            _imageCache.Frozen = true;
            _docCache.Frozen = true;
            _xhtmlCache.Clear();
            _cleanCache.Clear();
            _cssCache.Clear();
            _imageCache.Clear();
            _docCache.Clear();
            // 章节 CSS 门不 Dispose：在途加载仍可能 WaitAsync/Release，释放它会抛
            // ObjectDisposedException（与 ZipHandle.Gate 同一取舍）；清空字典即可。
            _cssChapterGates.Clear();
            _book.Dispose();
        }
    }
}
