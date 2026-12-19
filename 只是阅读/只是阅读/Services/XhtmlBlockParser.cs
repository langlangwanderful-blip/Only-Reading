using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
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
    /// <summary>
    /// 将 XHTML 渲染为原生 WinUI 文档块（Paragraph / Run / Image 等），不使用任何网页技术。
    /// </summary>
    public static class XhtmlBlockParser
    {
        private class Style
        {
            public bool Bold, Italic, Underline, Strike;
            public double? FontSize;
            public Brush? Foreground;
            public string? FontFamily;
            /// <summary>ruby-position: under —— 注音放在基字下方。</summary>
            public bool RubyUnder;
            /// <summary>text-emphasis-style: dot —— 逐字傍点。</summary>
            public bool EmphasisDot;
            /// <summary>writing-mode: vertical-*: WinUI 文档模型无竖排，
            /// 用于触发「不生成横排注音覆盖层」的安全降级。</summary>
            public bool VerticalWriting;
            /// <summary>当前文字处于 <a href> 内：记录原始 href，供生成可点击 Hyperlink。
            /// 嵌套 <a> 时保持外层值，避免产生嵌套 Hyperlink（WinUI 禁止）。</summary>
            public string? LinkHref;
            public Style Clone() => (Style)MemberwiseClone();
        }

        /// <summary>块级递归的最大深度，防止恶意构造的深层嵌套 XML 导致栈溢出。</summary>
        private const int MaxBlockDepth = 48;
        /// <summary>行内递归的最大深度。</summary>
        private const int MaxInlineDepth = 80;
        /// <summary>原子块（整表/插图）与栏底之间的安全余量，必须与
        /// ReaderPage.ImageFitEpsilon 保持一致：块高（含段距）+ 余量 ≤ 栏高时
        /// 整块在全新空栏中一定排得下，不会被溢出链推入下一栏而留下空白栏。</summary>
        private const double ImageFitEpsilon = 4;

        /// <summary>
        /// 首屏解析预算：按「元素」而不是 body 的直接子节点计数。
        /// 旧实现只限制顶层节点，body&gt;div 包住整章的 EPUB 会一次性物化整章；
        /// 这里把预算传进嵌套容器，任何一层用完就停止，保证首屏只解析一小批块。
        /// 预算为 null 表示整章解析（后台补齐 / 目录测量）。
        /// </summary>
        internal sealed class BlockBudget
        {
            private int _remaining;
            public bool Exhausted { get; private set; }

            public BlockBudget(int limit) => _remaining = Math.Max(0, limit);

            /// <summary>取一个预算；已用完时置 Exhausted 并返回 false。</summary>
            public bool TryTake()
            {
                if (_remaining <= 0)
                {
                    Exhausted = true;
                    return false;
                }
                _remaining--;
                return true;
            }
        }

        #region 解析热路径缓存

        /// <summary>
        /// 单个 XHTML 元素的派生信息（类列表/内联样式/显式对齐/类名居中兜底/
        /// 备注块判定/显式颜色）。这些属性每章被不同排版阶段重复查询 4~6 次，
        /// 用 ConditionalWeakTable 挂在元素上只算一次；条目随 XElement 被 GC
        /// 自动回收，不会延长章节文档的生命周期。
        /// </summary>
        private sealed class ElInfo
        {
            public IReadOnlyList<string> Classes = Array.Empty<string>();
            public bool ClassesComputed;
            public Dictionary<string, string>? Styles;
            public bool StylesComputed;
            public TextAlignment? InlineAlign;
            public bool AlignComputed;
            public bool? CenterHeuristic;
            public bool? IsAnnotation;
            public Brush? OwnColor;
            public bool ColorComputed;
            /// <summary>CSS display:block 判定（含内联 style 优先）。</summary>
            public bool IsBlock;
            public bool BlockComputed;
        }

        private static readonly ConditionalWeakTable<XElement, ElInfo> _elInfo = new();

        private static ElInfo Info(XElement el) =>
            _elInfo.GetValue(el, static _ => new ElInfo());

        /// <summary>
        /// 单次 ParseAsync 期间的主题画刷缓存。用 AsyncLocal 而非普通静态字段：
        /// 预热任务与阅读页的解析可能交错，静态字段会被另一路解析置空或串用画刷；
        /// AsyncLocal 为每个异步流提供独立作用域，await 前后仍然有效。
        /// </summary>
        private static readonly System.Threading.AsyncLocal<Dictionary<string, Brush?>?> _scopedBrushes = new();

        /// <summary>本次解析所属章节在压缩包内的路径。与主题画刷作用域相同，
        /// 用 AsyncLocal 按异步流隔离：一次解析里并行的另一章不会串用基准路径。
        /// 只在 <a href> 生成可点击对象时读取，供点击时解析相对路径。</summary>
        private static readonly System.Threading.AsyncLocal<string?> _scopedSourceHref = new();

        /// <summary>CSS 颜色原文 → 画刷的全局有界缓存：相同颜色值全书共享同一画刷
        /// （与主题资源画刷的共享方式一致），避免每命中一条规则就新建画刷。</summary>
        private static readonly Dictionary<string, Brush?> _colorBrushCache =
            new(StringComparer.Ordinal);
        /// <summary>保护 <see cref="_colorBrushCache"/>：并发解析会同时读写同一字典
        ///（旧实现无锁，Dictionary 并发写可能抛异常或结构损坏）。</summary>
        private static readonly object _colorBrushGate = new();
        private const int ColorBrushCacheMax = 512;

        // —— UI 线程周期让位 ——
        // 注音（拼音/振假名）章节的 XAML 物化是整段同步 CPU 活，长章节可连续占用
        // UI 线程数秒：窗口不泵消息会被系统标为"未响应"，加载转圈也会冻结。
        // 解析在 UI 线程进行，每隔约 16ms 主动 Yield 一次（回到 DispatcherQueue
        // 队列尾部，让输入/绘制/合成消息先处理），翻页点击不必等一整段解析结束。
        private const long PumpIntervalMs = 16;
        [ThreadStatic] private static long t_lastPumpTick;

        /// <summary>距上次让位超过间隔时让出一次 UI 线程；未到间隔直接同步返回。</summary>
        private static async ValueTask PumpUiAsync()
        {
            long now = Environment.TickCount64;
            if (now - t_lastPumpTick < PumpIntervalMs) return;
            t_lastPumpTick = now;
            // Task.Yield 把续体排回当前 SynchronizationContext（DispatcherQueue），
            // 期间待处理的输入/绘制消息得以执行，转圈动画持续、窗口保持响应
            await Task.Yield();
        }

        #endregion

        #region 主题色 / CSS 属性解析

        /// <summary>从系统主题资源取画刷（资源实例随明暗主题自动切换颜色）。
        /// 单次解析内缓存：同一资源键每次返回的实例与实时查询完全一致，
        /// 但不重复查询资源字典。</summary>
        private static Brush? ThemeBrush(string key)
        {
            var scoped = _scopedBrushes.Value;
            if (scoped != null && scoped.TryGetValue(key, out var cached)) return cached;

            Brush? b = null;
            try
            {
                if (Microsoft.UI.Xaml.Application.Current?.Resources.TryGetValue(key, out var v) == true
                    && v is Brush found) b = found;
            }
            catch (Exception ex)
            {
                // 资源键缺失/跨线程访问原本被完全吞掉，结果只是一个 null 画刷，
                // 表现为「整段文字不绘制」，线上无从排查
                App.Trace($"theme brush '{key}' unavailable: " +
                          $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
            }

            // 用索引赋值而不是 Add：并发解析曾让两个作用域同时写入同一字典
            if (scoped != null) scoped[key] = b;
            return b;
        }

        /// <summary>正文次级色（引用、备注、图注、hr 分隔符等辅助文字）。</summary>
        /// <remarks>
        /// 必须按「阅读器自己的主题」取，不能用系统资源画刷。
        /// 证据：ThemeBrush 读 Application.Current.Resources，只跟随系统 RequestedTheme；
        /// 而 App.ApplyAppThemeCore 只设窗口根元素的 RequestedTheme，从不设
        /// Application.RequestedTheme。系统浅色下 TextFillColorSecondaryBrush 是深灰
        /// （#9E000000 一系），阅读器切夜间后它不会变，于是深底上的分隔线、图注仍是深灰。
        /// 夜间改显式浅灰（比正文 #FFA8A8A8 略暗，保留“次级”层次）；白天保持原链路不变。
        /// </remarks>
        private static Brush? _secondaryDarkBrush;
        private static Brush? SecondaryBrush
        {
            get
            {
                if (!IsDarkReadingTheme()) return ThemeBrush("TextFillColorSecondaryBrush");
                // 深色值固定，缓存实例可跨段落共享（Brush 是可共享的依赖对象）
                return _secondaryDarkBrush ??= ArgbBrush("#B3A8A8A8")
                    ?? ThemeBrush("TextFillColorSecondaryBrush");
            }
        }
        /// <summary>系统强调色（链接、高亮、标记）。</summary>
        private static Brush? AccentBrush => ThemeBrush("AccentTextFillColorPrimaryBrush");

        private static readonly Dictionary<string, Windows.UI.Color> NamedColors =
            new(StringComparer.OrdinalIgnoreCase)
            {
                ["black"] = Windows.UI.Color.FromArgb(255, 0, 0, 0),
                ["white"] = Windows.UI.Color.FromArgb(255, 255, 255, 255),
                ["red"] = Windows.UI.Color.FromArgb(255, 208, 49, 40),
                ["green"] = Windows.UI.Color.FromArgb(255, 16, 137, 62),
                ["blue"] = Windows.UI.Color.FromArgb(255, 0, 120, 212),
                ["yellow"] = Windows.UI.Color.FromArgb(255, 255, 200, 0),
                ["orange"] = Windows.UI.Color.FromArgb(255, 220, 108, 0),
                ["purple"] = Windows.UI.Color.FromArgb(255, 136, 23, 152),
                ["gray"] = Windows.UI.Color.FromArgb(255, 128, 128, 128),
                ["grey"] = Windows.UI.Color.FromArgb(255, 128, 128, 128),
                ["pink"] = Windows.UI.Color.FromArgb(255, 232, 120, 144),
                ["brown"] = Windows.UI.Color.FromArgb(255, 120, 72, 40),
                ["cyan"] = Windows.UI.Color.FromArgb(255, 0, 168, 168),
                ["navy"] = Windows.UI.Color.FromArgb(255, 0, 0, 128),
                ["maroon"] = Windows.UI.Color.FromArgb(255, 128, 0, 0),
                ["olive"] = Windows.UI.Color.FromArgb(255, 128, 128, 0),
                ["teal"] = Windows.UI.Color.FromArgb(255, 0, 128, 128),
                ["silver"] = Windows.UI.Color.FromArgb(255, 192, 192, 192),
                ["gold"] = Windows.UI.Color.FromArgb(255, 218, 165, 32),
            };

        private static readonly Regex RgbaRegex = new(
            @"rgba?\(\s*(\d+)\s*,\s*(\d+)\s*,\s*(\d+)\s*(?:,\s*([\d.]+)\s*)?\)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>
        /// 解析项目内部的 AARRGGBB 十六进制色（ReaderSettings.GetThemeColors 的
        /// 返回值），字节序与 CSS RRGGBBAA 相反——务必与 ReaderPage.Hex 保持一致。
        /// 绝不能拿 ParseCssColor 解析这类值：那会把 "#FF26221C" 读成近透明红、
        /// 把 "#FFA8A8A8" 读成粉色，正是表格文字发粉的根因。
        /// </summary>
        private static Brush? ArgbBrush(string? argb)
        {
            if (string.IsNullOrWhiteSpace(argb)) return null;
            try
            {
                var s = argb.Trim().TrimStart('#');
                if (s.Length != 8) return null;
                return new SolidColorBrush(Windows.UI.Color.FromArgb(
                    Convert.ToByte(s[..2], 16), Convert.ToByte(s[2..4], 16),
                    Convert.ToByte(s[4..6], 16), Convert.ToByte(s[6..8], 16)));
            }
            catch { return null; }
        }
        /// <summary>折叠空白（body 直属文本成段时用）。</summary>
        private static readonly Regex BlockWhitespaceRegex = new(
            "\\s+", RegexOptions.Compiled);

        /// <summary>解析 CSS <b>文字色</b>：与 <see cref="ParseCssColor"/> 相同语法，
        /// 但夜间主题下把作者写死的深色文字提亮为主题前景色。
        ///
        /// 证据：本书 CSS 有 p.kindle-cn-frame-zsdtext1{color:#000000}（图注标题），
        /// 原样解析成纯黑画刷后在深色背景上完全看不见。项目对单元格"背景色"早有
        /// 夜间压暗逻辑（CellBackgroundOf），但"文字色"缺少对称处理——这里补上。
        /// 只对近黑/深色下手，保留白字（橙底白字）与彩色（#EE1475 问答字）等语义色。
        /// 白天主题原样返回，行为不变。</summary>
        private static Brush? ParseTextColor(string? raw)
        {
            var brush = ParseCssColor(raw);
            if (!IsDarkReadingTheme() || brush is not SolidColorBrush solid) return brush;
            var c = solid.Color;
            // 只在 alpha 可见、且明显偏暗时提亮；亮度阈值 0.35 可覆盖 #000000 /
            // black / #333 等，而不会误伤中灰与所有彩色语义字。
            if (c.A == 0 || LuminanceOf(c) > 0.35) return brush;
            // 必须用阅读器自己的主题前景色，绝不能用 ThemeBrush("TextFillColorPrimaryBrush")：
            // 后者跟随 Application.RequestedTheme（本机系统主题=浅色，取值 E4000000 黑），
            // 而阅读器深色是 GetThemeColors() 的自定义主题、不改系统主题，两者脱节——
            // 运行时证据：深色下图文同行段落 pFG/run0 都被写成 E4000000，文字反变纯黑看不清。
            var fg = ArgbBrush(ReaderSettings.Current.GetThemeColors().Foreground);
            return fg ?? brush;
        }

        /// <summary>解析 CSS 颜色：#RGB / #RGBA / #RRGGBB / #RRGGBBAA /
        /// rgb(r,g,b) / rgba(r,g,b,a) / 常见颜色名。失败返回 null。
        /// 结果按颜色原文全局缓存：全书成千上万个元素反复引用同一批颜色值。</summary>
        private static Brush? ParseCssColor(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim().TrimEnd(';').Trim();
            // 加锁：并发解析（当前章 + 邻章预热）曾同时写同一字典，
            // Dictionary 并发写会抛 InvalidOperationException 或损坏结构
            lock (_colorBrushGate)
            {
                if (_colorBrushCache.TryGetValue(s, out var cached)) return cached;

                var brush = TryParseCssColor(s);
                // 有界缓存：极少数书籍使用海量随机颜色时也不会无限增长，超限整体清空
                if (_colorBrushCache.Count >= ColorBrushCacheMax) _colorBrushCache.Clear();
                _colorBrushCache[s] = brush;
                return brush;
            }
        }

        private static Brush? TryParseCssColor(string s)
        {
            try
            {
                Windows.UI.Color c;
                if (s.StartsWith("#"))
                {
                    // CSS 十六进制颜色：3 位 #RGB、4 位 #RGBA、6 位 #RRGGBB、
                    // 8 位 #RRGGBBAA。8 位的后两位是 alpha（不是前两位）——
                    // 旧实现按 AARRGGBB 解析，半透明色会整体偏色/变透明。
                    var hex = s[1..].Trim();
                    if (hex.Length is 3 or 4)
                        hex = string.Concat(hex.Select(ch => new string(ch, 2)));
                    if (hex.Length == 6) hex += "FF";
                    if (hex.Length != 8) return null;
                    c = Windows.UI.Color.FromArgb(
                        Convert.ToByte(hex[6..8], 16), Convert.ToByte(hex[0..2], 16),
                        Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16));
                }
                else
                {
                    var m = RgbaRegex.Match(s);
                    if (m.Success)
                    {
                        double alpha = m.Groups[4].Success
                            ? double.Parse(m.Groups[4].Value,
                                System.Globalization.CultureInfo.InvariantCulture)
                            : 1.0;
                        // alpha 必须钳制在 [0,1]：超界值直接转 byte 会回绕成完全错误的透明度
                        if (double.IsNaN(alpha)) alpha = 1.0;
                        alpha = Math.Clamp(alpha, 0.0, 1.0);
                        byte a = (byte)Math.Round(alpha * 255);
                        c = Windows.UI.Color.FromArgb(a,
                            byte.Parse(m.Groups[1].Value), byte.Parse(m.Groups[2].Value),
                            byte.Parse(m.Groups[3].Value));
                    }
                    else if (NamedColors.TryGetValue(s, out var nc)) c = nc;
                    else return null;
                }
                return new SolidColorBrush(c);
            }
            catch { return null; }
        }

        /// <summary>
        /// 一次性解析元素内联 style：按 ';' 切段、首个 ':' 分键值，键小写，
        /// 值去首尾空白与结尾 !important。结果缓存在元素上，替代旧版每次查询
        /// 都跑两个正则的 GetCssProperty，解析口径与其完全一致。
        /// </summary>
        private static Dictionary<string, string>? GetStyleDecls(XElement el)
        {
            var info = Info(el);
            if (info.StylesComputed) return info.Styles;
            info.StylesComputed = true;
            var style = el.Attribute("style")?.Value;
            if (string.IsNullOrWhiteSpace(style)) return null;

            Dictionary<string, string>? dict = null;
            foreach (var segment in SplitInlineDecls(style))
            {
                int ci = IndexOfTopLevelColon(segment);
                if (ci <= 0) continue;
                var key = segment[..ci].Trim().ToLowerInvariant();
                if (key.Length == 0) continue;
                var val = segment[(ci + 1)..].Trim();
                // 剥离内联声明末尾的 !important：否则长度/颜色/对齐值会因附带该标记而解析失败
                val = StripImportantSuffix(val);
                if (val.Length == 0) continue;
                dict ??= new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                // CSS 语义：同一属性重复声明时后出现的胜出（与 EpubCss 的 dict[key]=val
                // 同一口径）。原先「首条生效」会让 style="text-indent:2em;text-indent:0"
                // 以及「简写 + 长写」组合取到被覆盖的那条。
                dict[key] = val;
            }
            info.Styles = dict;
            return dict;
        }

        /// <summary>按顶层分号切分内联 style：引号与 url(...) 内的分号不参与切分。</summary>
        private static IEnumerable<string> SplitInlineDecls(string style)
        {
            int start = 0, depth = 0;
            char quote = '\0';
            for (int i = 0; i < style.Length; i++)
            {
                char c = style[i];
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
                    yield return style[start..i];
                    start = i + 1;
                }
            }
            yield return style[start..];
        }

        /// <summary>找顶层冒号：url(data:image/png;base64,...) 里的冒号不是声明分隔符。</summary>
        private static int IndexOfTopLevelColon(string segment)
        {
            int depth = 0;
            char quote = '\0';
            for (int i = 0; i < segment.Length; i++)
            {
                char c = segment[i];
                if (quote != '\0')
                {
                    if (c == '\\') { i++; continue; }
                    if (c == quote) quote = '\0';
                    continue;
                }
                if (c is '"' or '\'') { quote = c; continue; }
                if (c is '(' or '{') { depth++; continue; }
                if (c is ')' or '}') { if (depth > 0) depth--; continue; }
                if (c == ':' && depth == 0) return i;
            }
            return -1;
        }

        /// <summary>读取元素内联 CSS 中的指定属性值（如 color、text-align），未指定返回 null。</summary>
        private static string? GetStyleValue(XElement el, string name) =>
            GetStyleDecls(el) is { } d && d.TryGetValue(name, out var v) ? v : null;

        /// <summary>剥掉值末尾形态为 !important 的标记（允许中间空白）；无标记原样返回。</summary>
        private static string StripImportantSuffix(string value)
        {
            int bang = value.IndexOf('!');
            if (bang < 0) return value;
            int i = bang + 1;
            while (i < value.Length && char.IsWhiteSpace(value[i])) i++;
            const string important = "important";
            if (i + important.Length <= value.Length &&
                value.AsSpan(i, important.Length)
                     .Equals(important, StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrWhiteSpace(value[(i + important.Length)..]))
                return value[..bang].Trim();
            return value;
        }

        /// <summary>元素显式指定的文字颜色（style:color / color 属性），未指定返回 null。
        /// 结果按元素缓存。</summary>
        private static Brush? GetElementColor(XElement el)
        {
            var info = Info(el);
            if (info.ColorComputed) return info.OwnColor;
            info.ColorComputed = true;
            info.OwnColor = ParseTextColor(
                GetStyleValue(el, "color") ?? el.Attribute("color")?.Value);
            return info.OwnColor;
        }

        /// <summary>解析块级对齐：HTML align 属性 + CSS text-align，未指定返回 null。
        /// 结果按元素缓存。</summary>
        private static TextAlignment? InlineAlignOf(XElement el)
        {
            var info = Info(el);
            if (info.AlignComputed) return info.InlineAlign;
            info.AlignComputed = true;
            var raw = el.Attribute("align")?.Value?.Trim().ToLowerInvariant();
            // align="" 等同未指定，不能遮蔽内联/CSS 的 text-align。
            if (string.IsNullOrEmpty(raw))
                raw = GetStyleValue(el, "text-align")?.Trim().ToLowerInvariant();
            info.InlineAlign = raw switch
            {
                "center" => TextAlignment.Center,
                "right" => TextAlignment.Right,
                "end" => TextAlignment.Right,
                "justify" => TextAlignment.Justify,
                "left" or "start" => TextAlignment.Left,
                _ => null
            };
            return info.InlineAlign;
        }

        /// <summary>
        /// 段落最终对齐：内联 align/style &gt; 外部 CSS 类 &gt; 类名语义兜底 &gt;
        /// 父容器继承（CSS text-align 是继承属性）&gt; 兜底值。
        /// </summary>
        private static TextAlignment AlignOf(
            XElement el, EpubCss? css, TextAlignment? inherited, TextAlignment fallback)
        {
            var inline = InlineAlignOf(el);
            if (inline.HasValue) return inline.Value;

            var decls = css?.Match(el);
            var cssAlign = ParseAlignValue(decls != null && decls.TryGetValue("text-align", out var v1)
                ? v1 : null);
            if (cssAlign.HasValue) return cssAlign.Value;

            var heuristic = HeuristicAlign(el);
            if (heuristic.HasValue) return heuristic.Value;

            return inherited ?? fallback;
        }

        private static TextAlignment? ParseAlignValue(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            return raw.Trim().ToLowerInvariant() switch
            {
                "center" => TextAlignment.Center,
                "right" or "end" => TextAlignment.Right,
                "justify" => TextAlignment.Justify,
                "left" or "start" => TextAlignment.Left,
                _ => null
            };
        }

        /// <summary>外部 CSS 类声明的对齐（含类名语义兜底），不看内联属性与继承。</summary>
        private static TextAlignment? CssOrHeuristicAlign(XElement el, EpubCss? css)
        {
            if (css != null)
            {
                var decls = css.Match(el);
                if (decls != null && decls.TryGetValue("text-align", out var v))
                {
                    var a = ParseAlignValue(v);
                    if (a.HasValue) return a;
                }
            }
            return HeuristicAlign(el);
        }

        /// <summary>计算元素内文本继承的行内样式：叠加外部 CSS 类声明（字重/颜色/字体/字号等）。</summary>
        private static Style CssRunStyle(
            Style src, XElement el, BookStyle bs, EpubCss? css, double baseEm)
        {
            var s = src.Clone();
            var decls = css?.Match(el);
            ApplyCssToStyle(s, decls, bs, s.FontSize ?? baseEm, css);
            return s;
        }

        /// <summary>读取元素 class 列表（按元素缓存，避免同一元素 4~6 次重复 Split）。</summary>
        private static IReadOnlyList<string> ClassesOf(XElement el)
        {
            var info = Info(el);
            if (info.ClassesComputed) return info.Classes;
            info.ClassesComputed = true;
            var c = el.Attribute("class")?.Value;
            if (string.IsNullOrWhiteSpace(c)) return info.Classes; // 已是空数组
            var classes = c.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            info.Classes = classes;
            return classes;
        }

        /// <summary>
        /// 无样式表或样式表缺失时的类名语义兜底：Calibre 等工具生成的类名常含
        /// -r- / -c- / -l-、right / center / left 等对齐标记。
        /// </summary>
        private static TextAlignment? HeuristicAlign(XElement el)
        {
            var info = Info(el);
            if (info.CenterHeuristic.HasValue)
                return info.CenterHeuristic.Value ? TextAlignment.Center : null;

            // 只在类名里识别明确的"居中"。绝不能把 right/left/start/end 当对齐信号：
            // 这类类名大量用于表示"右栏/左栏/侧边位置"等布局语义（如中英对照圣经
            // td.right / td.left），其 CSS 并未设置 text-align，误判会导致英文整列靠右。
            // 右/左对齐只应来自显式 align 属性或 CSS text-align。
            bool center = false;
            var cls = el.Attribute("class")?.Value;
            if (!string.IsNullOrWhiteSpace(cls))
            {
                // 等价旧版 Regex.Split(cls.ToLowerInvariant(), "[^a-z]+") 切段，
                // 不分配正则与 HashSet：逐字符扫描，在每个纯字母词边界判断
                int start = -1;
                for (int i = 0; i <= cls.Length; i++)
                {
                    bool isLetter = i < cls.Length && char.ToLowerInvariant(cls[i]) is >= 'a' and <= 'z';
                    if (isLetter)
                    {
                        if (start < 0) start = i;
                    }
                    else if (start >= 0)
                    {
                        if (IsCenterToken(cls, start, i - start)) { center = true; break; }
                        start = -1;
                    }
                }
            }
            info.CenterHeuristic = center;
            return center ? TextAlignment.Center : null;
        }

        /// <summary>小写后的类名词片段是否为"居中"语义词。
        /// text-center 被非字母字符切成 text+center，故 center 已覆盖，无需单列。</summary>
        private static bool IsCenterToken(string cls, int start, int length)
        {
            var token = cls.AsSpan(start, length);
            return length == 6 && (token.Equals("center", StringComparison.OrdinalIgnoreCase)
                                || token.Equals("centre", StringComparison.OrdinalIgnoreCase))
                || length == 10 && token.Equals("textcenter", StringComparison.OrdinalIgnoreCase)
                || length == 11 && token.Equals("aligncenter", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 把一条 CSS 声明集合应用到行内样式（字重/字形/装饰线/颜色/字号）。
        /// 刻意不含 font-family：全书字体统一跟随阅读设置，详见方法内说明。
        /// currentEm 为 em/rem/% 单位的计算基准。
        /// </summary>
        private static Style ApplyCssToStyle(
            Style s, Dictionary<string, string>? d, BookStyle bs, double currentEm, EpubCss? css)
        {
            if (d == null) return s;
            if (d.TryGetValue("font-weight", out var w))
            {
                var b = EpubCss.Bold(w);
                if (b.HasValue) s.Bold = b.Value;
            }
            if (d.TryGetValue("font-style", out var fs))
            {
                var v = fs.Trim().ToLowerInvariant();
                if (v is "italic" or "oblique") s.Italic = true;
                else if (v == "normal") s.Italic = false;
            }
            var deco = d.TryGetValue("text-decoration-line", out var dl) ? dl
                : d.TryGetValue("text-decoration", out var dd) ? dd : null;
            if (!string.IsNullOrWhiteSpace(deco))
            {
                var v = deco!.ToLowerInvariant();
                if (v.Contains("none")) { s.Underline = false; s.Strike = false; }
                else
                {
                    if (v.Contains("underline")) s.Underline = true;
                    if (v.Contains("line-through")) s.Strike = true;
                }
            }
            if (d.TryGetValue("color", out var color))
            {
                var brush = ParseTextColor(color);
                if (brush != null) s.Foreground = brush;
            }
            // 注意：书内 CSS 的 font-family 有意不应用。用户在阅读设置中选择的字体是
            // 全书正文字体（含各级标题、引文、列表、表格等），EPUB 样式表常给 h1~h6
            // 等标签单独指定字体（如 sans-serif/宋体），若照搬会造成"正文跟随设置、
            // 标题仍是旧字体"的割裂。唯一例外是代码类内容（pre/code/kbd 等），其等宽
            // 字体由标签语义单独设置，不经过 CSS。
            if (d.TryGetValue("font-size", out var size))
            {
                var px = ResolveFontSize(size, currentEm);
                if (px.HasValue) s.FontSize = px.Value;
            }
            // 书内 font-family 默认仍忽略（全书跟随阅读设置），唯一例外是
            // 本书 CSS 通过 @font-face 注册成功的内嵌字体——日文/注音书常用
            // 专用字体，缺失时会整段回退成方框。
            if (d.TryGetValue("font-family", out var ff) && !string.IsNullOrWhiteSpace(ff))
            {
                var first = ff.Split(',')[0].Trim().Trim('"', '\'').Trim();
                var embedded = FontFamilyCache.FindEmbedded(first,
                    s.Bold ? "700" : "400", s.Italic ? "italic" : "normal");
                if (embedded != null) s.FontFamily = embedded.Source;
            }
            // 子级显式声明必须能覆盖父级继承值；只置 true 会让 over 无法复位 under。
            if (d.TryGetValue("ruby-position", out var rpos))
                s.RubyUnder = rpos.IndexOf("under", StringComparison.OrdinalIgnoreCase) >= 0;
            var emph = d.TryGetValue("text-emphasis-style", out var es) ? es
                : d.TryGetValue("text-emphasis", out var te) ? te : null;
            if (!string.IsNullOrEmpty(emph))
            {
                var ev = emph!.ToLowerInvariant();
                if (ev.Contains("none")) s.EmphasisDot = false;
                else if (ev.Contains("dot") || ev.Contains("circle") || ev.Contains("filled") ||
                         ev.Contains("sesame") || ev.Contains("triangle")) s.EmphasisDot = true;
            }
            if (d.TryGetValue("writing-mode", out var wm))
                s.VerticalWriting = wm.IndexOf("vertical", StringComparison.OrdinalIgnoreCase) >= 0;
            return s;
        }

        /// <summary>CSS font-size：em/rem/% 相对当前字号；px/pt 绝对值；关键字档位。</summary>
        private static double? ResolveFontSize(string raw, double currentEm)
        {
            var s = raw.Trim().ToLowerInvariant();
            double? v = EpubCss.Length(s, currentEm);
            if (v.HasValue && double.IsFinite(v.Value) && v.Value > 0)
                return Math.Clamp(v.Value, 6, 72);
            return s switch
            {
                "xx-small" => currentEm * 0.6, "x-small" => currentEm * 0.75,
                "small" => currentEm * 0.83, "medium" => currentEm,
                "large" => currentEm * 1.17, "x-large" => currentEm * 1.4,
                "xx-large" => currentEm * 1.7, "smaller" => currentEm * 0.83,
                "larger" => currentEm * 1.2, _ => null
            };
        }

        /// <summary>CSS 允许负的 margin-left / text-indent（悬挂缩进）。
        /// EpubCss.Length 为保护字号等依赖属性只接受非负值，这里单独还原符号，
        /// 否则 XhtmlBlockParser 里处理负值的分支永远不可达。</summary>
        private static double? SignedLength(string? raw, double em)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim();
            bool negative = s.StartsWith('-');
            if (negative) s = s[1..].TrimStart();
            var value = EpubCss.Length(s, em);
            return value.HasValue && negative ? -value.Value : value;
        }

        /// <summary>
        /// 把 CSS 块级布局声明（text-indent / margin-left / padding-left）应用到段落，
        /// 返回最终首行缩进（null 表示沿用引擎默认缩进）。
        /// </summary>
        private static void ApplyCssBlockLayout(
            Paragraph p, Dictionary<string, string>? d, BookStyle bs)
        {
            if (d == null) return;
            var em = p.FontSize;
            double extraLeft = 0;
            foreach (var key in new[] { "margin-left", "padding-left" })
            {
                if (d.TryGetValue(key, out var ml))
                {
                    var len = SignedLength(ml, em);
                    if (len.HasValue) extraLeft += len.Value;
                }
            }
            if (d.TryGetValue("text-indent", out var ti))
            {
                var len = SignedLength(ti, em) ?? 0;
                if (len <= 0.5)
                {
                    // 显式 0 / 负值（悬挂缩进简化处理）：无首行缩进
                    p.TextIndent = 0;
                    if (len < 0) extraLeft += Math.Abs(len);
                }
                else
                {
                    p.TextIndent = len;
                }
            }
            if (extraLeft > 0)
                p.Margin = new Thickness(p.Margin.Left + extraLeft, p.Margin.Top,
                    p.Margin.Right, p.Margin.Bottom);
        }

        /// <summary>
        /// 把元素外部 CSS 类的块级声明（字号/字体/颜色/字重/缩进/边距）应用到段落，
        /// 并返回用于其内部文本的行内样式。baseEm 是 em 字号的计算基准（父级字号）。
        /// </summary>
        private static Style ApplyElementBlockCss(
            Paragraph p, Style preferred, XElement el, BookStyle bs,
            EpubCss? css, double baseEm)
        {
            var d = css?.Match(el);
            if (d == null) return preferred;

            var rs = preferred.Clone();
            // CSS 字号相对父级（baseEm）计算，先清掉"首选字号"避免被当成基准
            var keepSize = rs.FontSize;
            rs.FontSize = null;
            ApplyCssToStyle(rs, d, bs, baseEm, css);
            if (rs.FontSize == null) rs.FontSize = keepSize;

            if (rs.FontSize.HasValue && Math.Abs(rs.FontSize.Value - p.FontSize) > 0.1)
            {
                p.LineHeight *= rs.FontSize.Value / p.FontSize;
                p.FontSize = rs.FontSize.Value;
            }
            if (rs.Foreground != null) p.Foreground = rs.Foreground;
            // 字体族刻意不覆盖：段落始终保持用户在阅读设置中选择的字体，
            // 书内 CSS 的 font-family 已在 ApplyCssToStyle 中忽略。
            ApplyCssBlockLayout(p, d, bs);
            return rs;
        }

        private static readonly Regex AnnotationRegex = new(
            @"(note|annotation|comment|footnote|endnote|tip|hint|notice|remark|sidebar|marginalia|aside)",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>识别"备注/脚注/提示"类辅助内容块的 class 语义（按元素缓存）。</summary>
        private static bool IsAnnotationBlock(XElement el)
        {
            var info = Info(el);
            if (info.IsAnnotation.HasValue) return info.IsAnnotation.Value;
            var cls = (el.Attribute("class")?.Value ?? "") + " " +
                      (el.Attribute("id")?.Value ?? "");
            bool result = AnnotationRegex.IsMatch(cls);
            info.IsAnnotation = result;
            return result;
        }

        private static readonly Regex FootnoteTypeRegex = new(
            @"(^|[\s;])(footnote|endnote|rearnote|note|doc-footnote|doc-endnote)($|[\s;])",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        /// <summary>EPUB3 语义：epub:type / role 标注的脚注、尾注容器。</summary>
        private static bool IsFootnoteContainer(XElement el)
        {
            if (IsAnnotationBlock(el)) return true;
            var epubType = el.Attribute(
                XNamespace.Get("http://www.idpf.org/2007/ops") + "type")?.Value ?? "";
            if (epubType.Length > 0 && FootnoteTypeRegex.IsMatch(epubType)) return true;
            var role = el.Attribute("role")?.Value ?? "";
            return role.IndexOf("doc-footnote", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   role.IndexOf("doc-endnote", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        /// <summary>
        /// 收集整章脚注定义：锚点名 → 注释正文。扫描的是完整 DOM，不受首屏
        /// 解析预算影响——注释通常在章末（几十页之后），正文只排了前几页时
        /// 点击 [1] 也要能立即弹出内容，而不是跳转失败或等整章排完。
        /// 典型结构：
        ///   &lt;p class="note"&gt;&lt;a id="m1"&gt;&lt;/a&gt;&lt;a href="#w1"&gt;[1]&lt;/a&gt; 正文&lt;/p&gt;
        /// 以及 &lt;aside epub:type="footnote" id="fn1"&gt;正文&lt;/aside&gt;。
        /// </summary>
        private static Dictionary<string, string> CollectFootnotes(XElement body)
        {
            var notes = new Dictionary<string, string>(StringComparer.Ordinal);
            // 多个 id 常落在同一个脚注容器：缓存容器文本，避免对每个 id 重复遍历。
            var unitTexts = new Dictionary<XElement, string>();
            foreach (var el in body.DescendantsAndSelf())
            {
                var id = el.Attribute("id")?.Value?.Trim();
                if (string.IsNullOrEmpty(id)) continue;
                var unit = FindFootnoteUnit(el, body);
                if (unit == null) continue;
                if (!unitTexts.TryGetValue(unit, out var text))
                {
                    text = NormalizeNoteText(unit.Value);
                    unitTexts[unit] = text;
                }
                if (text.Length == 0) continue;
                notes.TryAdd(id, text);
            }
            return notes;
        }

        /// <summary>从带 id 的元素向上找最近的脚注容器；行内锚点（&lt;a id&gt;）
        /// 使用容器文本，块级 id（&lt;p id="fn1"&gt;）使用自身文本。</summary>
        private static XElement? FindFootnoteUnit(XElement idElement, XElement body)
        {
            XElement? container = null;
            for (var cur = idElement; cur != null && cur != body; cur = cur.Parent)
            {
                if (IsFootnoteContainer(cur)) { container = cur; break; }
            }
            if (container == null) return null;

            if (!ReferenceEquals(idElement, container) &&
                !IsInlineAnchorTag(idElement.Name.LocalName) &&
                !string.IsNullOrWhiteSpace(idElement.Value))
                return idElement;
            return container;
        }

        private static bool IsInlineAnchorTag(string tag) =>
            tag.Equals("a", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("span", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("em", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("strong", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("i", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("b", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("sup", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("sub", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("small", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("cite", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("abbr", StringComparison.OrdinalIgnoreCase) ||
            tag.Equals("code", StringComparison.OrdinalIgnoreCase);

        /// <summary>注释正文规整：折叠换行/连续空白，保留开头的 [1] 编号。</summary>
        private static string NormalizeNoteText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new System.Text.StringBuilder(text.Length);
            bool pendingSpace = false;
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c) || c == '\u00A0')
                {
                    pendingSpace = sb.Length > 0;
                    continue;
                }
                if (pendingSpace)
                {
                    sb.Append(' ');
                    pendingSpace = false;
                }
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        #endregion

        /// <summary>
        /// 将 XHTML 渲染为原生 WinUI 文档块（Paragraph / Run / Image 等）。
        /// 解析入口为本次解析建立"主题画刷作用域"，结束（含异常）后释放：
        /// 作用域内 ThemeBrush 每个资源键只查一次资源字典；不跨解析缓存，
        /// 保证明暗切换后的下一章节取到的是新主题画刷。
        /// </summary>
        /// <param name="imageResolver">输入图片 src 与作者尺寸提示，返回已按栏宽高定好尺寸的 Image（可为 null）</param>
        /// <param name="css">章节关联的外部/内联样式表（可为 null）</param>
        /// <param name="columnWidth">当前栏宽（DIP）：表格行带按此定宽、长表按栏高拆带分页</param>
        /// <param name="columnHeight">当前栏高（DIP）：表格每个行带不超过该高度</param>
        public static async Task<ChapterContent> ParseAsync(
            string xhtml, BookStyle bs,
            Func<string, ImageSizeHint?, Task<Image?>>? imageResolver = null,
            EpubCss? css = null,
            double columnWidth = 520, double columnHeight = 720,
            CancellationToken ct = default,
            string? preparedXhtml = null,
            int maxTopLevelNodes = int.MaxValue,
            XDocument? preparedDoc = null,
            string? sourceHref = null,
            bool normalizeAnchors = true)
        {
            _scopedBrushes.Value = new Dictionary<string, Brush?>();
            _scopedSourceHref.Value = sourceHref;
            try
            {
                return await ParseCoreAsync(xhtml, bs, imageResolver, css, columnWidth, columnHeight,
                    ct, preparedXhtml, maxTopLevelNodes, preparedDoc, normalizeAnchors);
            }
            finally
            {
                _scopedBrushes.Value = null;
                _scopedSourceHref.Value = null;
            }
        }

        /// <summary>
        /// 流式解析入口（段落级懒加载）：先解析前 <paramref name="initialTopLevelNodes"/> 个
        /// 顶层节点立即返回，余下内容由 <see cref="ChapterContent.ParseMoreAsync"/> 按需续解。
        /// 仅适用于 body 直接子节点足够多的“扁平”章节；容器整体包裹整章的 EPUB
        /// 仍应走 <see cref="ParseAsync"/> 的前缀路径，避免在半个块处截断。
        /// </summary>
        public static async Task<ChapterContent> BeginParseAsync(
            string xhtml, BookStyle bs,
            Func<string, ImageSizeHint?, Task<Image?>>? imageResolver,
            EpubCss? css, double columnWidth, double columnHeight,
            CancellationToken ct, string? preparedXhtml, int initialTopLevelNodes,
            XDocument? preparedDoc, string? sourceHref, bool normalizeAnchors,
            string? seekText = null)
        {
            var blocks = new List<Block>();
            var anchors = new Dictionary<string, FrameworkElement>();
            var cleaned = preparedXhtml ?? XhtmlHelper.Clean(xhtml);
            XDocument doc;
            try
            {
                doc = preparedDoc ?? await Task.Run(() => XDocument.Parse(cleaned), ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 与整章解析同一套修复：先尝试标签配平，实在不行才退化为纯文本
                XDocument? recovered = null;
                var repaired = XhtmlHelper.TryRepairWellFormedness(cleaned);
                if (repaired != null)
                {
                    try { recovered = XDocument.Parse(repaired); cleaned = repaired; }
                    catch { }
                }
                if (recovered != null)
                {
                    doc = recovered;
                    App.Trace($"streaming XHTML repaired by tag balancing: {ex.Message}");
                }
                else
                {
                    App.Trace($"streaming XHTML parse failed, fallback to plain text: " +
                              $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                    var plain = System.Net.WebUtility.HtmlDecode(
                        Regex.Replace(cleaned, "<[^>]+>", Environment.NewLine));
                    foreach (var line in plain.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        blocks.Add(MakeParagraph(line.Trim(), bs));
                    return new ChapterContent { Blocks = blocks, IsComplete = true };
                }
            }

            var body = FindElement(doc.Root, "body") ?? doc.Root;
            if (body == null)
                return new ChapterContent { Blocks = blocks, IsComplete = true };

            if (normalizeAnchors)
                RelocateEmptyBlockAnchors(body);

            var style = new Style();
            ApplyCssToStyle(style, css?.Match(body), bs, bs.FontSize, css);
            var bodyAlign = InlineAlignOf(body);

            string normalizedSeek = "";
            if (!string.IsNullOrEmpty(seekText))
            {
                var sb = new System.Text.StringBuilder(seekText.Length);
                foreach (char c in seekText)
                    if (!char.IsWhiteSpace(c) && !char.IsControl(c) && c != '\uFFFC') sb.Append(c);
                if (sb.Length >= 4) normalizedSeek = sb.ToString();
            }

            var state = new ParseSessionState
            {
                Body = body,
                Nodes = body.Nodes().GetEnumerator(),
                Style = style,
                BookStyle = bs,
                BodyAlign = bodyAlign,
                ImageResolver = imageResolver,
                Css = css,
                ColumnWidth = columnWidth,
                ColumnHeight = columnHeight,
                Anchors = anchors,
                Blocks = blocks,
                ScopedBrushes = new Dictionary<string, Brush?>(),
                SourceHref = sourceHref,
                SeekText = normalizedSeek,
                Seeking = normalizedSeek.Length > 0,
                SkippedAnchorsBeforeStart = new HashSet<string>(StringComparer.Ordinal)
            };

            var content = new ChapterContent
            {
                Blocks = blocks,
                Anchors = anchors,
                SkippedAnchorIdsBeforeStart = state.SkippedAnchorsBeforeStart,
                SkippedAnchorOffsetsBeforeStart = state.SkippedAnchorOffsets,
                Footnotes = CollectFootnotes(body),
                IsComplete = false
            };
            // 续解批次略大于首屏：首屏要快，后续按页推进时可以一次多解一点，
            // 减少「翻一页停一次」的节奏感。
            int nextChunk = Math.Max(initialTopLevelNodes, 16) * 4;
            content.ParseMoreAsync = async token =>
            {
                int added = await RunSessionChunkAsync(state, nextChunk, token);
                // 完成状态/标题必须回写到内容对象：排版流据此判断「已经没有更多段落」，
                // 漏写会让它在续解返回 0 块后仍继续请求，直接空转卡死 UI 线程。
                content.IsComplete = state.Complete;
                content.Heading = state.Heading ?? content.Heading;
                content.NavigationOnly = state.NavigationOnly;
                return added;
            };

            await RunSessionChunkAsync(state, Math.Max(1, initialTopLevelNodes), ct);
            content.Heading = state.Heading;
            content.IsComplete = state.Complete;
            content.NavigationOnly = state.NavigationOnly;
            return content;
        }

        /// <summary>流式解析会话状态：顶层节点枚举器与跨批次的锚点/样式上下文。</summary>
        private sealed class ParseSessionState
        {
            public required XElement Body;
            public required IEnumerator<XNode> Nodes;
            public required Style Style;
            public required BookStyle BookStyle;
            public required TextAlignment? BodyAlign;
            public required Func<string, ImageSizeHint?, Task<Image?>>? ImageResolver;
            public required EpubCss? Css;
            public required double ColumnWidth;
            public required double ColumnHeight;
            public required Dictionary<string, FrameworkElement> Anchors;
            public required List<Block> Blocks;
            public required Dictionary<string, Brush?> ScopedBrushes;
            public required string? SourceHref;
            public string? Heading;
            public bool Complete;
            /// <summary>整章只有导航、没有可读正文：阅读页据此跳过这一页。</summary>
            public bool NavigationOnly;
            /// <summary>重开书籍直达当前页：先跳过锚点之前的节点，不创建任何 UI 对象。</summary>
            public string SeekText = "";
            public bool Seeking;
            /// <summary>上一个被跳过节点的文本尾部：锚点可能跨节点边界。</summary>
            public string SeekTail = "";
            /// <summary>被 seek 跳过的节点里出现过的 id：它们都在排版起点之前，
            /// 虽然没有物化成标记元素，阅读页仍需据此识别同页目录条目组。</summary>
            public HashSet<string> SkippedAnchorsBeforeStart = new(StringComparer.Ordinal);
            /// <summary>被跳过的锚点 → 锚点之前的正文字符数（0 起，只统计非空白字符）。
            /// 目录页码用它按正文位置估算章内页，紧挨在文件开头的多个条目会落在同一页。</summary>
            public Dictionary<string, int> SkippedAnchorOffsets = new(StringComparer.Ordinal);
            /// <summary>已跳过的顶层节点的正文字符数累计（与纯文本估算同量级）。</summary>
            public long SkippedTextChars;
        }

        /// <summary>执行一批续解：设置本批次的主题画刷/来源路径作用域后解析。</summary>
        private static async Task<int> RunSessionChunkAsync(
            ParseSessionState s, int maxTopLevelNodes, CancellationToken ct)
        {
            _scopedBrushes.Value = s.ScopedBrushes;
            _scopedSourceHref.Value = s.SourceHref;
            try
            {
                return await ParseSessionChunkAsync(s, maxTopLevelNodes, ct);
            }
            finally
            {
                _scopedBrushes.Value = null;
                _scopedSourceHref.Value = null;
            }
        }

        /// <summary>续解一批顶层节点。批次边界永远落在完整节点之间，保证可继续。
        /// 若带 seekText，则先只做“节点文本匹配”，把锚点之前的节点整体跳过、
        /// 不创建任何 UI 对象；命中节点后才开始物化。</summary>
        private static async Task<int> ParseSessionChunkAsync(
            ParseSessionState s, int maxTopLevelNodes, CancellationToken ct)
        {
            if (s.Complete) return 0;
            const int ChunkBlockBudget = 96;
            int start = s.Blocks.Count;
            int taken = 0;
            t_lastPumpTick = Environment.TickCount64;
            while (taken < maxTopLevelNodes)
            {
                ct.ThrowIfCancellationRequested();
                if (!s.Nodes.MoveNext())
                {
                    if (s.Seeking)
                    {
                        // 整章都没匹配到锚点：安全退回从章首正常解析（此时还没物化任何块）
                        s.Seeking = false;
                        s.SeekTail = "";
                        s.SkippedAnchorsBeforeStart.Clear();
                        s.SkippedAnchorOffsets.Clear();
                        s.SkippedTextChars = 0;
                        s.Nodes.Dispose();
                        s.Nodes = s.Body.Nodes().GetEnumerator();
                        continue;
                    }
                    s.Complete = true;
                    break;
                }
                var node = s.Nodes.Current;

                if (s.Seeking)
                {
                    // 这些节点稍后会被整体跳过、不创建任何 UI 对象，锚点标记也随之
                    // 不存在。记下它们的 id 和正文偏移（同样不物化）：阅读页据此
                    // 知道这些目录条目排在本次排版起点之前，并按正文位置估算页码。
                    // 紧挨在文件开头的「第一册」「第一部」字符位置都接近 0，
                    // 会落在同一估算页，而不是按目录序号被摊到半章之外。
                    s.SkippedTextChars += CollectAnchorIdsAndOffsets(node,
                        s.SkippedTextChars, s.SkippedAnchorsBeforeStart, s.SkippedAnchorOffsets);
                    var norm = NormalizeNodeText(node);
                    if (norm.Length == 0) continue;
                    var combined = s.SeekTail + norm;
                    int hit = combined.IndexOf(s.SeekText, StringComparison.Ordinal);
                    if (hit < 0)
                    {
                        // 只保留尾部：锚点可能跨两个节点边界
                        s.SeekTail = norm.Length > 64 ? norm.Substring(norm.Length - 64) : norm;
                        continue;
                    }
                    if (hit < s.SeekTail.Length)
                    {
                        // 命中位置落在上一个被跳过的节点里：不能从当前节点开始，
                        // 退回章首正常解析，宁可慢也不能丢内容。
                        s.Seeking = false;
                        s.SeekTail = "";
                        s.SkippedAnchorsBeforeStart.Clear();
                        s.SkippedAnchorOffsets.Clear();
                        s.SkippedTextChars = 0;
                        s.Nodes.Dispose();
                        s.Nodes = s.Body.Nodes().GetEnumerator();
                        continue;
                    }
                    s.Seeking = false;
                    s.SeekTail = "";
                    // 从这里开始物化这个节点
                }

                if (node is XText text)
                {
                    if (string.IsNullOrWhiteSpace(text.Value)) continue;
                    var value = BlockWhitespaceRegex.Replace(text.Value, " ").Trim();
                    if (value.Length == 0) continue;
                    s.Blocks.Add(MakeParagraph(value, s.BookStyle,
                        s.BodyAlign ?? TextAlignment.Left));
                    taken++;
                }
                else if (node is XElement el)
                {
                    await CollectBlockAsync(el, s.Blocks, s.Style, s.BookStyle, s.ImageResolver,
                        0, s.BodyAlign, s.Css, s.Anchors, s.ColumnWidth, s.ColumnHeight, null);
                    taken++;
                }
                // 每处理一个顶层块让出一次：解析与排版交替推进，不长期占用 UI 线程
                await PumpUiAsync();
                // 块数预算：只在节点边界收口，避免一个节点很少但内容极多的章节
                // 被一次续解整章物化（锚点定位会因此退回“全量解析”）。
                if (s.Blocks.Count - start >= ChunkBlockBudget) break;
            }

            if (s.Complete)
            {
                if (s.Blocks.Count == 0)
                {
                    // 没有任何可见块：只有导航（landmarks 等）的“导航页”标记出来，
                    // 供阅读页跳过；其余空条目（缺失/超限/损坏）仍显示占位提示。
                    s.NavigationOnly = IsNavigationOnlyBody(s.Body);
                    s.Blocks.Add(MakeParagraph("（本章节为空）", s.BookStyle));
                }
                s.Heading ??= FindChapterHeading(s.Body);
                s.Nodes.Dispose();
            }
            else if (s.Heading == null)
            {
                // 标题通常在首批内容里；没找到就下一批继续找（不阻塞首屏）
                s.Heading = FindChapterHeading(s.Body);
            }

            // 收尾只处理本批新增块：段落收尾是按块独立完成的，重复处理只会浪费
            if (s.Blocks.Count > start)
                FinalizeParagraphs(s.Blocks.GetRange(start, s.Blocks.Count - start), s.BookStyle);

            return s.Blocks.Count - start;
        }

        /// <summary>页码估算与锚点偏移共用的字符计数口径：忽略空白、控制符与对象替代符。</summary>
        public static int CountEstimateChars(string? text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int count = 0;
            foreach (char c in text)
                if (!char.IsWhiteSpace(c) && !char.IsControl(c) && c != '\uFFFC')
                    count++;
            return count;
        }

        /// <summary>一次解析同时得到正文字符数与全部锚点偏移：
        /// 走与排版一致的 XhtmlHelper.Clean + XDocument.Parse + NormalizeDocumentForReuse，
        /// 再复用 CollectAnchorIdsAndOffsets 逐顶层节点累计，确保估算与锚点偏移逐字同口径。
        /// 这样未访问过的章节也能按锚点正文位置显示目录页码，不必等视觉树定位。</summary>
        public static ChapterEstimateData GetChapterEstimateData(string xhtml)
        {
            var data = new ChapterEstimateData();
            if (string.IsNullOrEmpty(xhtml)) return data;
            string cleaned = xhtml;
            try
            {
                cleaned = XhtmlHelper.Clean(xhtml);
                XDocument doc;
                try { doc = XDocument.Parse(cleaned); }
                catch
                {
                    var repaired = XhtmlHelper.TryRepairWellFormedness(cleaned);
                    if (repaired == null) throw;
                    doc = XDocument.Parse(repaired);
                    cleaned = repaired;
                }
                // 与书源缓存的文档完全一致：空壳块级锚点先前移，锚点 id 才能对上目录。
                NormalizeDocumentForReuse(doc);
                var body = FindElement(doc.Root, "body") ?? doc.Root;
                if (body == null) return data;

                long pos = 0;
                var ids = new HashSet<string>(StringComparer.Ordinal);
                foreach (var node in body.Nodes())
                    pos += CollectAnchorIdsAndOffsets(node, pos, ids, data.AnchorOffsets);
                data.Chars = (int)Math.Min(pos, int.MaxValue);
                return data;
            }
            catch (Exception ex)
            {
                App.Trace($"GetChapterEstimateData fallback: {ex.Message}");
                // 与 BeginParseAsync 的降级分支一致：HtmlDecode + 标签换行后按同一口径计数。
                var plain = System.Net.WebUtility.HtmlDecode(
                    Regex.Replace(cleaned, "<[^>]+>", Environment.NewLine));
                data.Chars = CountEstimateChars(plain);
                return data;
            }
        }

        /// <summary>收集节点内可作为跳转目标的 id（以及旧版 &lt;a name&gt;），
        /// 同时返回该节点的正文字符数，并记录每个锚点之前的累计字符数。
        /// 计数口径与 <see cref="CountEstimateChars"/> 完全一致。
        /// 供 seek 跳过节点时登记“起点之前的锚点”及其正文位置。</summary>
        private static long CollectAnchorIdsAndOffsets(XNode node, long baseOffset,
            HashSet<string> ids, Dictionary<string, int> offsets)
        {
            long pos = baseOffset;
            // 显式栈代替递归：XDocument 默认不限制嵌套深度，恶意/畸形 XHTML
            // 的深层嵌套会在递归 Walk 里触发不可捕获的 StackOverflow（进程直接终止）。
            // 压栈时反序，弹出顺序仍与文档顺序一致。
            var stack = new Stack<XNode>();
            stack.Push(node);
            while (stack.Count > 0)
            {
                var current = stack.Pop();
                if (current is XText text)
                {
                    pos += CountEstimateChars(text.Value);
                    continue;
                }
                if (current is not XElement el) continue;
                var name = el.Name.LocalName;
                if (name.Equals("rt", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("rp", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("style", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("script", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("noscript", StringComparison.OrdinalIgnoreCase))
                    continue;
                var id = el.Attribute("id")?.Value;
                if (string.IsNullOrWhiteSpace(id) &&
                    name.Equals("a", StringComparison.OrdinalIgnoreCase))
                    id = el.Attribute("name")?.Value;
                if (!string.IsNullOrWhiteSpace(id))
                {
                    id = id.Trim();
                    ids.Add(id);
                    offsets.TryAdd(id, (int)Math.Min(pos, int.MaxValue));
                }
                foreach (var child in el.Nodes().Reverse()) stack.Push(child);
            }
            return pos - baseOffset;
        }

        /// <summary>节点文本去空白/控制符，用于锚点定位（不创建任何可视对象）。</summary>
        private static string NormalizeNodeText(XNode node)
        {
            string raw = node switch
            {
                XText t => t.Value,
                XElement e => e.Value,
                _ => ""
            };
            if (string.IsNullOrEmpty(raw)) return "";
            var sb = new System.Text.StringBuilder(raw.Length);
            foreach (char c in raw)
                if (!char.IsWhiteSpace(c) && !char.IsControl(c) && c != '\uFFFC')
                    sb.Append(c);
            return sb.ToString();
        }

        /// <param name="preparedXhtml">已执行过 <see cref="Clean"/> 的同一章节原文。书源会缓存
        /// 这一结果（纯字符串、与排版无关），避免每次切章/重排都对整章再做一遍去 DOCTYPE
        /// 与命名实体替换的线性正则扫描。</param>
        private static async Task<ChapterContent> ParseCoreAsync(
            string xhtml, BookStyle bs,
            Func<string, ImageSizeHint?, Task<Image?>>? imageResolver = null,
            EpubCss? css = null,
            double columnWidth = 520, double columnHeight = 720,
            CancellationToken ct = default,
            string? preparedXhtml = null,
            int maxTopLevelNodes = int.MaxValue,
            XDocument? preparedDoc = null,
            bool normalizeAnchors = true)
        {
            var blocks = new List<Block>();
            var anchors = new Dictionary<string, FrameworkElement>();
            XDocument doc;
            var cleaned = preparedXhtml ?? XhtmlHelper.Clean(xhtml);
            long rubyColumnsBefore = _rubyColumnsBuilt;
            try
            {
                // XML 解析是纯 CPU 工作（拼音书一章的 XHTML 常有数百 KB、上万个 ruby 标签）。
                // 书源会缓存按章的 XDocument：同一章在首屏前缀、前缀放大、整章补齐、
                // 后台索引测量中会被解析 2~5 次，复用 DOM 后只付一次 XDocument.Parse。
                doc = preparedDoc ?? await Task.Run(() => XDocument.Parse(cleaned), ct);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // 最后一道修复：HTML 风格的未闭合/错配标签会让 XDocument.Parse 抛异常，
                // 原来直接降级纯文本、插图/链接/样式全丢。只在解析已失败后尝试配平，
                // 良构章节永远不会走到这里；修复不出来才沿用原来的纯文本兜底。
                XDocument? recovered = null;
                var repaired = XhtmlHelper.TryRepairWellFormedness(cleaned);
                if (repaired != null)
                {
                    try { recovered = XDocument.Parse(repaired); cleaned = repaired; }
                    catch { /* 修复仍失败，走下面的兜底 */ }
                }
                if (recovered != null)
                {
                    doc = recovered;
                    App.Trace($"XHTML repaired by tag balancing: {ex.Message}");
                }
                else
                {
                    // 记录失败原因与偏移：整章结构（标题/强调/图片/CSS）都会丢失，
                    // 不留日志的话线上完全无法定位是哪本书、哪一章。
                    App.Trace($"XHTML parse failed, fallback to plain text: " +
                              $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                    // 完全无法解析时退化为纯文本：Clean 已把命名实体重新转义过，
                    // 这里必须先反转义，否则正文会出现 &amp;/&lt;/&#160; 字面量。
                    var plain = System.Net.WebUtility.HtmlDecode(
                        Regex.Replace(cleaned, "<[^>]+>", Environment.NewLine));
                    foreach (var line in plain.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                        blocks.Add(MakeParagraph(line.Trim(), bs));
                    return new ChapterContent { Blocks = blocks };
                }
            }

            var body = FindElement(doc.Root, "body") ?? doc.Root;
            if (body == null)
                return new ChapterContent { Blocks = blocks };

            // 空壳块级锚点（<div id="sec"></div>、<p id="sec"/>）自身不产生任何可视块，
            // 段落级 RegisterAnchor 永远不会被调用，目录锚点随之丢失（点击只能退回章首）。
            // 先把这类 id 前移到紧随其后、有内容且无 id 的兄弟元素上。
            // 复用的缓存文档已在书源侧预先规整过，跳过这轮 O(节点数) 的扫描。
            if (normalizeAnchors)
                RelocateEmptyBlockAnchors(body);

            var style = new Style();
            // body 上的 writing-mode / text-emphasis / ruby-position / 内嵌字体
            // 等整章声明也要进入初始样式，否则只有块级元素上的声明才会生效
            ApplyCssToStyle(style, css?.Match(body), bs, bs.FontSize, css);
            // body 自身可能统一指定整章对齐（常见于 EPUB：<body style="text-align:justify">）
            var bodyAlign = InlineAlignOf(body);
            // 重置让位计时：本章解析从 0 开始计算 40ms 预算
            t_lastPumpTick = Environment.TickCount64;
            // 按 Nodes() 而不是 Elements() 遍历：body 直属的非空白文本节点
            //（<body>正文<div>...</div>续文</body>、无 <p> 的极简 EPUB）也必须成段，
            // 旧实现只遍历元素，直属文字会被整段丢弃。
            // 首屏快速路径：只为前几页解析一小批块，余下内容标记 HasMoreTopLevel
            // 交给阅读页随后整章补齐。预算按元素计数并传入嵌套容器——只限制顶层
            // 节点时，body>div 包住整章的 EPUB 会在首屏把整章物化出来。
            var budget = maxTopLevelNodes == int.MaxValue ? null : new BlockBudget(maxTopLevelNodes);
            bool hasMoreTopLevel = false;
            foreach (var node in body.Nodes())
            {
                // 后台预分页在读者切书/进阅读页时会被取消：每个顶层块之间检查一次，
                // 让一章的解析在几十毫秒内让出，不再和读者首屏分页抢 UI 线程。
                ct.ThrowIfCancellationRequested();
                if (node is XText text)
                {
                    if (string.IsNullOrWhiteSpace(text.Value)) continue;
                    var value = BlockWhitespaceRegex.Replace(text.Value, " ").Trim();
                    if (value.Length > 0)
                    {
                        if (budget != null && !budget.TryTake()) { hasMoreTopLevel = true; break; }
                        blocks.Add(MakeParagraph(value, bs, bodyAlign ?? TextAlignment.Left));
                    }
                    continue;
                }
                if (node is not XElement el) continue;
                await CollectBlockAsync(el, blocks, style, bs, imageResolver, 0, bodyAlign, css,
                    anchors, columnWidth, columnHeight, budget);
                if (budget?.Exhausted == true) { hasMoreTopLevel = true; break; }
                // 长注音章节：每个顶层块处理后检查一次，保证 UI 线程周期可响应
                await PumpUiAsync();
            }

            bool navigationOnly = false;
            if (blocks.Count == 0)
            {
                // 只有导航（landmarks 等）的“导航页”标记出来，供阅读页跳过；
                // 其余空条目（缺失/超限/损坏）仍显示占位提示。
                navigationOnly = IsNavigationOnlyBody(body);
                blocks.Add(MakeParagraph("（本章节为空）", bs));
            }
            FinalizeParagraphs(blocks, bs);
            // 拼音书专项观测：本次解析构造了多少个注音列（每列 2 个 InlineUIContainer）、
            // 字形宽度测量的命中情况。用来判断瓶颈在"元素构造/排版"还是"宽度实测"。
            if (_rubyColumnsBuilt > rubyColumnsBefore)
                App.Trace($"ruby parse columns={_rubyColumnsBuilt - rubyColumnsBefore} " +
                          $"total={_rubyColumnsBuilt} widthCache hit={_rubyWidthHits} miss={_rubyWidthMisses}");
            return new ChapterContent
            {
                Blocks = blocks,
                Anchors = anchors,
                Heading = FindChapterHeading(body),
                HasMoreTopLevel = hasMoreTopLevel,
                NavigationOnly = navigationOnly,
                Footnotes = CollectFootnotes(body)
            };
        }

        /// <summary>
        /// 取章节文件自身的标题：正文第一个 h1（没有则 h2）的文字。用于顶栏章节名——
        /// 目录条目可能把多个章节指向同一个文件或指错文件，而文件自身的标题永远
        /// 与读者眼前的内容一致。空白归一后为空或过长（整段被误标成标题）时返回 null，
        /// 交给目录条目兜底。
        /// </summary>
        private static string? FindChapterHeading(XElement body)
        {
            // 单遍扫描同时记录 h1/h2：原实现对整章 DOM 扫描两次，
            // 无标题章节每批 ParseMore 都会重复付这份开销。
            XElement? h1 = null, h2 = null;
            foreach (var e in body.Descendants())
            {
                if (h1 == null && e.Name.LocalName == "h1") h1 = e;
                else if (h2 == null && e.Name.LocalName == "h2") h2 = e;
                if (h1 != null) break;
            }
            var el = h1 ?? h2;
            if (el == null) return null;
            var text = string.Join(' ', el.Value.Split(
                new[] { ' ', '\t', '\r', '\n', '\u00A0' }, StringSplitOptions.RemoveEmptyEntries));
            return text.Length == 0 || text.Length > 80 ? null : text;
        }

        /// <summary>创建锚点标记（1×1 全透明、不参与命中测试，但属于可视树，
        /// 可沿视觉树确定它落在哪个栏/页）。用 1px 而非 0 是确保文本引擎在溢出栏中
        /// 一定会实例化该内联元素。</summary>
        private static FrameworkElement CreateAnchorMarker() =>
            new Border { Width = 1, Height = 1, Opacity = 0, IsHitTestVisible = false };

        /// <summary>
        /// 若元素是跳转目标（id，或旧版 &lt;a name="x"&gt;），在段落开头插入零尺寸标记
        /// 并登记到锚点表。
        /// </summary>
        private static void RegisterAnchor(XElement el, Paragraph p,
            Dictionary<string, FrameworkElement> anchors)
        {
            var name = el.Attribute("id")?.Value
                       ?? (el.Name.LocalName.Equals("a", StringComparison.OrdinalIgnoreCase)
                           ? el.Attribute("name")?.Value : null);
            if (string.IsNullOrWhiteSpace(name)) return;
            name = name.Trim();
            if (anchors.ContainsKey(name)) return;
            var marker = CreateAnchorMarker();
            p.Inlines.Insert(0, new InlineUIContainer { Child = marker });
            anchors[name] = marker;
        }

        /// <summary>
        /// 空壳块级锚点（&lt;div id="sec"&gt;&lt;/div&gt;、&lt;p id="sec"/&gt;）不产生可视块，
        /// 段落级的 RegisterAnchor 永远不会被调用，目录锚点因此无法定位。把这类元素的
        /// id 前移到紧随其后第一个"有内容且无 id"的兄弟元素：跳转落点与作者意图一致，
        /// 而空元素本就不渲染，视觉上没有任何变化。仅处理原生块级 id；行内锚点
        /// （&lt;a id&gt;/&lt;span id&gt;）由 AddInlinesAsync 直接插入标记，不受影响。
        /// </summary>
        private static void RelocateEmptyBlockAnchors(XElement body)
        {
            // 连续空锚点会对同一批后续兄弟反复做后代扫描；按元素缓存判定结果。
            var renderable = new Dictionary<XElement, bool>();
            bool IsRenderable(XElement e)
            {
                if (!renderable.TryGetValue(e, out var value))
                {
                    value = HasRenderableContent(e);
                    renderable[e] = value;
                }
                return value;
            }
            foreach (var el in body.Descendants().ToList())
            {
                if (!BlockTags.Contains(el.Name.LocalName)) continue;
                var name = el.Attribute("id")?.Value;
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (IsRenderable(el)) continue;

                var target = el.ElementsAfterSelf()
                    .FirstOrDefault(IsRenderable);
                if (target == null) continue;

                el.Attribute("id")?.Remove();
                // 用零尺寸行内锚点承载 id，而不是覆盖目标的 id：
                // 连续的多个空锚点（<div id=a></div><div id=b></div><p>正文</p>）
                // 会把同一目标作为落点，直接 SetAttributeValue 会让后一个 id
                // 覆盖前一个（后一个随之丢失、目录跳转失效）。
                var anchor = new XElement("span", new XAttribute("id", name.Trim()));
                if (target.Name.LocalName is "img" or "image" or "br" or "hr"
                    or "input" or "video" or "audio")
                {
                    // 不能挂子节点的空元素：退回属性方式（仅当其自身没有 id）
                    if (string.IsNullOrWhiteSpace(target.Attribute("id")?.Value))
                        target.SetAttributeValue("id", name.Trim());
                }
                else
                {
                    target.AddFirst(anchor);
                }
            }
        }

        /// <summary>
        /// 在书源缓存 XDocument 之前做一次一次性规整（空壳块级锚点前移）。
        /// 之后同一章的所有解析都直接复用该文档（normalizeAnchors:false），
        /// 既避免每次深拷贝，也让按元素缓存的样式/类名信息跨轮次命中。
        /// </summary>
        internal static void NormalizeDocumentForReuse(XDocument doc)
        {
            // HTML 风格的 EPUB 里会出现 <TABLE>/<TR>/<TD>/<RT> 这类大写标签：
            // XML 解析保留原始大小写，而本文件的块分派（case "table"）与大量
            // LocalName 精确比较都按小写名写死，大写标签会被当成未知元素，
            // 整张表 / 注音内容因此被丢掉。这里按 HTML 的大小写不敏感语义
            // 统一小写元素名（只改元素名，不动属性、文本与命名空间），
            // 下游所有比较随即命中；文档每章只规整一次，开销可忽略。
            if (doc.Root != null) LowercaseElementNames(doc.Root);
            var body = FindElement(doc.Root, "body") ?? doc.Root;
            if (body != null)
                RelocateEmptyBlockAnchors(body);
        }

        /// <summary>HTML 属性名大小写不敏感，但 XDocument 属性查找区分大小写。
        /// 只规整下游会按固定小写名读取的属性；不动属性值（id="ABC" 必须保持）
        /// 与命名空间声明（xmlns:xlink 的 local name 含冒号前缀）。</summary>
        private static readonly HashSet<string> HtmlAttributeNames = new(StringComparer.Ordinal)
        {
            "src", "srcset", "href", "id", "class", "style", "width", "height",
            "alt", "title", "name", "colspan", "rowspan", "lang", "type", "rel", "media",
            // 这些属性同样被块解析器按精确小写 XName 读取：
            // align(对齐)、color(文字颜色)、role(脚注语义)、border(表格边框)、span(col 列数)。
            "align", "color", "role", "border", "span"
        };

        private static void LowercaseElementNames(XElement el)
        {
            var name = el.Name;
            var local = name.LocalName;
            bool hasUpper = false;
            foreach (var c in local)
                if (char.IsUpper(c)) { hasUpper = true; break; }
            if (hasUpper)
                el.Name = XName.Get(local.ToLowerInvariant(), name.NamespaceName);

            foreach (var attr in el.Attributes().ToList())
            {
                if (attr.IsNamespaceDeclaration) continue;
                var al = attr.Name.LocalName;
                bool upper = false;
                foreach (var c in al)
                    if (char.IsUpper(c)) { upper = true; break; }
                if (!upper || !HtmlAttributeNames.Contains(al.ToLowerInvariant())) continue;
                var ns = attr.Name.NamespaceName;
                var target = XName.Get(al.ToLowerInvariant(), ns);
                // 大小写重复属性：<img SRC="a" src="b"> 在 XML 里是两个合法属性，
                // XDocument.Parse 会通过；但归一化成同一个小写名后，若照常 Add
                // 会抛 InvalidOperationException: Duplicate attribute，整章降级为
                // 纯文本、插图全部丢失。HTML 语义下属性名不区分大小写，这种写法
                // 等价于同一属性写了两遍：保留已存在的目标属性（优先原本就是小写的
                // 那个，值由下游按小写名查到），丢弃这个大小写重复的项。
                // 判重用完整 XName（含命名空间），避免误伤 xlink:href 这类带前缀属性。
                if (el.Attribute(target) != null)
                {
                    attr.Remove();
                    continue;
                }
                // XAttribute.Name 只读：移除后按小写名重新加回（值原样保留）
                var value = attr.Value;
                attr.Remove();
                el.Add(new XAttribute(target, value));
            }
            foreach (var child in el.Elements())
                LowercaseElementNames(child);
        }

        /// <summary>元素是否含有会被排入书页的内容（非空白文字或图片/音视频类元素）。
        /// 注意必须包含元素自身：空壳锚点前移的目标可能就是一个裸 &lt;img&gt;，
        /// 它没有任何后代，只看 Descendants 会把它误判为空，锚点又退回章首。</summary>
        private static bool HasRenderableContent(XElement el)
        {
            if (el.Name.LocalName is "img" or "image" or "svg" or "video" or "audio")
                return true;
            foreach (var t in el.DescendantNodes().OfType<XText>())
                if (!string.IsNullOrWhiteSpace(t.Value)) return true;
            return el.Descendants().Any(d =>
                d.Name.LocalName is "img" or "image" or "svg" or "video" or "audio");
        }

        /// <summary>
        /// 目录页 nav 所在章节是否还有正文内容。Calibre 转出的 EPUB2 常把整页目录
        /// 作为独立 spine 条目（guide 里 type="toc"），此时 nav 本身就是这一章的
        /// 全部内容；若照 EPUB3「nav 与正文同文件、跳过以免重复目录」处理，读者
        /// 就会看到「本章节为空」。逐层检查 nav 分支外的兄弟节点，只有确实还有
        /// 正文（文字/图片）时才判定为需要跳过的嵌入目录。其它 nav（landmarks 等）
        /// 属于导航而非正文，不参与判定。
        /// </summary>
        private static bool HasBodyContentOutsideNav(XElement nav)
        {
            XElement branch = nav;
            while (branch.Parent is XElement parent)
            {
                foreach (var node in parent.Nodes())
                {
                    if (ReferenceEquals(node, branch)) continue;
                    if (node is XText t)
                    {
                        if (!string.IsNullOrWhiteSpace(t.Value)) return true;
                    }
                    else if (node is XElement sibling &&
                             !sibling.Name.LocalName.Equals("nav", StringComparison.OrdinalIgnoreCase) &&
                             HasRenderableContent(sibling))
                    {
                        return true;
                    }
                }
                bool atBody = parent.Name.LocalName.Equals("body", StringComparison.OrdinalIgnoreCase);
                branch = parent;
                // body 层检查完即止：head/title 等元信息不算正文
                if (atBody) break;
            }
            return false;
        }

        /// <summary>
        /// 整篇只有导航（landmarks / page-list 等非 toc 的 &lt;nav&gt;）：Calibre、
        /// Kindle 转制的 EPUB 会把这类“导航页”做成独立 spine 条目，通常还用
        /// <c>display:none</c> 或 <c>hidden</c> 属性藏起来。这种文件里没有任何
        /// 可读正文，其它阅读器不会把它翻成一页；本应用若照常给它一张
        /// 「本章节为空」的占位页，读者就会在目录后看到一页只剩提示文字的空白页。
        /// 含 &lt;nav type="toc"&gt; 的文档不在此列：它本身就是读者要看的目录页。
        /// </summary>
        private static bool IsNavigationOnlyBody(XElement body)
        {
            bool hasNavigation = false, hasTocNavigation = false;
            if (HasReadableContentOutsideNav(body, false, ref hasNavigation, ref hasTocNavigation))
                return false;
            return hasNavigation && !hasTocNavigation;
        }

        /// <summary>nav 分支之外是否还有可读内容（非空白文字、图片、音视频）。
        /// nav 内部的文字（“Landmarks”“Table of Contents”等）属于导航本身的标签，
        /// 不算正文。只在下标为 0 块的空章节上调用，开销可忽略。</summary>
        private static bool HasReadableContentOutsideNav(XElement element, bool insideNavigation,
            ref bool hasNavigation, ref bool hasTocNavigation)
        {
            foreach (var node in element.Nodes())
            {
                if (node is XText text)
                {
                    if (!insideNavigation && !string.IsNullOrWhiteSpace(text.Value)) return true;
                    continue;
                }
                if (node is not XElement child) continue;
                bool isNavigation =
                    child.Name.LocalName.Equals("nav", StringComparison.OrdinalIgnoreCase);
                if (isNavigation)
                {
                    hasNavigation = true;
                    var type = child.Attribute(XName.Get("type", "http://www.idpf.org/2007/ops"))?.Value
                               ?? child.Attribute("type")?.Value;
                    if (type != null && type.Contains("toc", StringComparison.OrdinalIgnoreCase))
                        hasTocNavigation = true;
                }
                bool inside = insideNavigation || isNavigation;
                // 图片/音视频自身没有文本后代：nav 之外出现即视为有正文内容
                if (!inside && child.Name.LocalName.ToLowerInvariant() is
                        "img" or "image" or "svg" or "video" or "audio")
                    return true;
                if (HasReadableContentOutsideNav(child, inside, ref hasNavigation, ref hasTocNavigation))
                    return true;
            }
            return false;
        }

        private static XElement? FindElement(XElement? root, string localName)
        {
            if (root == null) return null;
            // 迭代 + 节点预算：深层嵌套的畸形 XHTML 不能触发不可捕获的 StackOverflowException
            var stack = new Stack<XElement>();
            stack.Push(root);
            int visited = 0;
            while (stack.Count > 0)
            {
                var e = stack.Pop();
                if (++visited > MaxBlockDepth * 200) return root;
                if (e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase)) return e;
                foreach (var child in e.Elements()) stack.Push(child);
            }
            return root;
        }

        private static Paragraph MakeParagraph(string text, BookStyle bs, TextAlignment align = TextAlignment.Left)
        {
            return new Paragraph
            {
                Inlines = { new Run { Text = text } },
                FontSize = bs.FontSize,
                FontFamily = FontFamilyCache.Get(bs.FontFamily),
                LineHeight = bs.LineHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextAlignment = align,
                // 居中/右对齐段落不应带首行缩进（缩进只属于左对齐/两端对齐的中文正文）
                TextIndent = IndentFor(align, bs),
                Margin = new Thickness(0, 0, 0, bs.ParagraphGap)
            };
        }

        private static Paragraph MakeStyledParagraph(BookStyle bs, TextAlignment align = TextAlignment.Left)
        {
            return new Paragraph
            {
                FontSize = bs.FontSize,
                FontFamily = FontFamilyCache.Get(bs.FontFamily),
                LineHeight = bs.LineHeight,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextAlignment = align,
                TextIndent = IndentFor(align, bs),
                Margin = new Thickness(0, 0, 0, bs.ParagraphGap)
            };
        }

        /// <summary>容器既有直属文本又有块级子元素时，把直属文本单独成段插入；
        /// 之前的特例分支只递归 Elements()，这部分正文会被整段丢弃。</summary>
        private static void AddDirectTextParagraph(List<Block> blocks, int index, XElement el,
            Style runStyle, BookStyle bs, TextAlignment align)
        {
            var sb = new StringBuilder();
            foreach (var node in el.Nodes())
                if (node is XText text) sb.Append(text.Value);
            var raw = XhtmlHelper.NormalizeText(sb.ToString());
            if (string.IsNullOrWhiteSpace(raw)) return;
            var p = MakeStyledParagraph(bs, align);
            AddTextRun(p.Inlines, raw, runStyle);
            blocks.Insert(index, p);
        }

        /// <summary>左对齐/两端对齐的中文正文保留两个字首行缩进；居中/右对齐不缩进。</summary>
        private static double IndentFor(TextAlignment align, BookStyle bs) =>
            align is TextAlignment.Left or TextAlignment.Justify ? bs.FontSize * 2 : 0;

        private static readonly HashSet<string> BlockTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "p", "div", "section", "article", "header", "footer", "aside", "main",
            "h1", "h2", "h3", "h4", "h5", "h6", "blockquote", "pre", "li",
            "figure", "figcaption", "table", "tr", "td", "th", "hr", "svg", "img", "image", "br",
            "dl", "dt", "dd", "address", "caption", "center", "details", "summary",
            "nav", "dialog", "figuregroup"
        };

        /// <summary>
        /// 不参与正文排版的元素：样式表 / 脚本 / 元信息 / 嵌入模板。
        /// Calibre 等工具常把 &lt;style&gt; 直接放在 &lt;body&gt; 里，若按普通元素处理
        /// （旧行为），CSS 源码会被当成一段正文排进书页，并污染纯文本与书签摘要。
        /// </summary>
        private static readonly HashSet<string> SkipTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "script", "style", "noscript", "head", "title", "link", "meta",
            "base", "template"
        };

        /// <summary>
        /// 行内媒体标签：在 HTML 语义里属于行内内容。&lt;p&gt; 内出现的图片
        /// （如问答框"小头像 + 问句"）必须与文字同段渲染——若按块级子元素拆开，
        /// 一句话会被劈成"上图下文"，图标独占一行、文字另起一段。
        /// </summary>
        private static readonly HashSet<string> InlineMediaTags = new(StringComparer.OrdinalIgnoreCase)
        {
            "img", "image", "svg"
        };

        /// <summary>
        /// 段首/段尾行内图片标记：解析阶段写入 <see cref="Image.Tag"/>，
        /// 图片规范化阶段据此不把图片拆成独立插图段，保持图标与文字同一行。
        /// </summary>
        internal const string InlineImageIntent = "yuedu-inline-image";

        /// <summary>
        /// 提取图片地址，兼容 &lt;img src&gt;、&lt;image href&gt;、&lt;image xlink:href&gt;
        /// （属性前缀命名空间各异，按 LocalName 匹配即可）。
        /// </summary>
        private static string? GetImageSrc(XElement el)
        {
            var src = el.Attribute("src")?.Value;
            if (!string.IsNullOrWhiteSpace(src)) return src;
            var href = el.Attributes()
                .FirstOrDefault(a => a.Name.LocalName == "href")?.Value;
            if (!string.IsNullOrWhiteSpace(href)) return href;
            // 响应式写法：只有 srcset 的 <img>（部分转换工具产出）旧实现会整张丢弃，
            // 这里取第一个候选（浏览器在 1x 屏上的默认行为）
            var srcset = el.Attribute("srcset")?.Value;
            if (string.IsNullOrWhiteSpace(srcset)) return null;
            foreach (var candidate in srcset.Split(','))
            {
                var parts = candidate.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0 && parts[0].Length > 0) return parts[0];
            }
            return null;
        }

        /// <summary>
        /// 提取作者为插图指定的显示尺寸（DIP）。来源按优先级（高→低）：
        /// 内联 style &gt; 外部/内联 CSS 规则 &gt; HTML width/height 属性
        /// （与浏览器层叠规则一致）；每个轴独立取最高可用优先级。
        /// max-width/max-height 折叠为同轴的上限（再收窄一层）。
        /// 单位支持 px / em / rem / pt / 无单位数字 / %（百分比相对栏宽）。
        /// 解析不到任何尺寸时返回全 null 提示（按原图像素尺寸排版）。
        /// </summary>
        private static ImageSizeHint GetImageSizeHint(
            XElement el, BookStyle bs, EpubCss? css, double colW)
        {
            double em = bs.FontSize > 0 ? bs.FontSize : 14;
            // 栏宽未知（0）时百分比退回 520：行内路径多数拿得到真实栏宽，
            // 个别深处调用拿不到时也不至于把百分比图整张丢掉
            double containerW = colW > 0 ? colW : 520;

            // 图片尺寸必须按完整选择器链精确匹配：近似匹配（只取最后一级）会把
            // ".box img{width:20px}"误应用到全书所有图片，把插图全缩成小图
            var decls = css?.MatchExact(el);
            string? Css(string name) =>
                decls != null && decls.TryGetValue(name, out var v) ? v : null;

            double? w = FirstImageLength(
                GetStyleValue(el, "width"), Css("width"), el.Attribute("width")?.Value, em, containerW);
            double? h = FirstImageLength(
                GetStyleValue(el, "height"), Css("height"), el.Attribute("height")?.Value, em, containerW);
            // max-* 只作为上限继续收窄（img{max-width:100%} 之类不改变既有行为）
            double? maxW = FirstImageLength(
                GetStyleValue(el, "max-width"), Css("max-width"), null, em, containerW);
            double? maxH = FirstImageLength(
                GetStyleValue(el, "max-height"), Css("max-height"), null, em, containerW);
            if (maxW.HasValue && maxW.Value > 0)
                w = w.HasValue && w.Value > 0 ? Math.Min(w.Value, maxW.Value) : maxW.Value;
            if (maxH.HasValue && maxH.Value > 0)
                h = h.HasValue && h.Value > 0 ? Math.Min(h.Value, maxH.Value) : maxH.Value;

            return new ImageSizeHint(w, h);
        }

        /// <summary>按优先级取第一个可解析的长度值（内联 &gt; CSS &gt; HTML 属性）。</summary>
        private static double? FirstImageLength(
            string? inline, string? css, string? attr, double em, double containerW)
        {
            var v = ParseImageLength(inline, em, containerW)
                    ?? ParseImageLength(css, em, containerW)
                    ?? ParseImageLength(attr, em, containerW);
            return v is > 0 ? v : null;
        }

        /// <summary>
        /// 解析图片尺寸值为 DIP：px/em/rem/pt/无单位数字原样换算；% 相对容器宽度
        /// （ EpubCss.Length 把 % 当 em 比例，图片的 % 是相对包含块，必须分开处理）。
        /// auto/inherit/无法识别返回 null。
        /// </summary>
        private static double? ParseImageLength(string? raw, double em, double containerW)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var s = raw.Trim().ToLowerInvariant();
            if (s.EndsWith('%'))
            {
                if (double.TryParse(s[..^1].Trim(),
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out var pct))
                    return pct / 100.0 * containerW;
                return null;
            }
            return EpubCss.Length(s, em);
        }

        /// <summary>
        /// 元素在 CSS 意义上是否是块级（display:block）。Calibre 等转换工具大量使用
        /// "&lt;span class=calibreN&gt; + .calibreN{display:block;text-align:center}&gt;"
        /// 表达块级内容（标题下的题花、居中署名行）。若只把 span 当行内元素，它的
        /// text-align 永远不参与块对齐计算（块对齐只看段落自身/继承），署名与图注
        /// 就会莫名靠左。内联 style 优先于样式表；inline-block 等仍算行内。
        /// display 与图片尺寸一样必须按完整选择器链精确匹配：近似匹配（只取最后
        /// 一级）会把 ".box span{display:block}" 升级成全书 span 皆块级，段落结构
        /// 会被打散。结果按元素缓存。
        /// </summary>
        private static bool IsBlockLevel(XElement el, EpubCss? css)
        {
            var info = Info(el);
            if (info.BlockComputed) return info.IsBlock;
            info.BlockComputed = true;

            bool block = false;
            var inline = GetStyleValue(el, "display");
            if (inline != null)
            {
                block = inline.Trim().ToLowerInvariant() == "block";
            }
            else if (css != null)
            {
                var decls = css.MatchExact(el);
                if (decls != null && decls.TryGetValue("display", out var d))
                    block = d.Trim().ToLowerInvariant() == "block";
            }
            info.IsBlock = block;
            return block;
        }

        /// <summary>
        /// 标题（h1~h6）内部的子元素是否应当拆成独立块。
        /// 只有真正的块级容器（div/section/... 或 CSS display:block）才算；
        /// 标题末尾的行内小图（星号、点号）保持与标题同行，避免题名与题花被硬拆。
        /// </summary>
        private static bool IsHeadingSubBlock(XElement el, EpubCss? css)
        {
            var name = el.Name.LocalName;
            if (name.Equals("br", StringComparison.OrdinalIgnoreCase)) return false;
            if (SkipTags.Contains(name)) return false;
            bool blockLevel = IsBlockLevel(el, css);
            if (InlineMediaTags.Contains(name) && !blockLevel) return false;
            return BlockTags.Contains(name) || blockLevel;
        }

        /// <summary>
        /// 按文档顺序收集标题内部的块级子元素（只取最外层，块内嵌套不再重复展开）。
        /// </summary>
        private static List<XElement> HeadingBlockDescendants(XElement root, EpubCss? css)
        {
            var list = new List<XElement>();
            // 与 CollectAnchorIdsAndOffsets 同理：用显式栈避免深层标题嵌套
            // 触发递归 StackOverflow；反序压栈保持文档顺序。
            var stack = new Stack<XElement>();
            foreach (var child in root.Elements().Reverse()) stack.Push(child);
            while (stack.Count > 0)
            {
                var node = stack.Pop();
                if (IsHeadingSubBlock(node, css)) { list.Add(node); continue; }
                foreach (var child in node.Elements().Reverse()) stack.Push(child);
            }
            return list;
        }

        /// <summary>
        /// 作者显式隐藏的元素：display:none / visibility:hidden。
        /// EPUB 用它隐藏脚注回链、「返回目录」提示、双份无障碍文本和 &lt;nav&gt; 目录页；
        /// 不处理会把它们当正文排出来。内联 style 优先于样式表（与 IsBlockLevel 同口径）。
        /// </summary>
        private static bool IsHidden(XElement el, EpubCss? css)
        {
            // MatchExact 是线性扫描全表规则：display 与 visibility 共用一次结果，
            // 原先每个元素要扫描两遍。
            // 注意：不管有没有内联 display 都要查样式表——CSS 里的 visibility:hidden
            // 同样要生效；原先仅在内联 display 缺失时才查表，导致
            // <div style="display:block" class="hidden"> 这类隐藏语义被漏判。
            var inlineDisplay = GetStyleValue(el, "display");
            Dictionary<string, string>? decls = null;
            if (css != null)
                decls = css.MatchExact(el);
            if (inlineDisplay != null)
            {
                if (inlineDisplay.Trim().Equals("none", StringComparison.OrdinalIgnoreCase)) return true;
            }
            else if (decls != null && decls.TryGetValue("display", out var d) &&
                     d.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            var inlineVisibility = GetStyleValue(el, "visibility");
            if (inlineVisibility != null)
                return inlineVisibility.Trim().Equals("hidden", StringComparison.OrdinalIgnoreCase);
            if (decls != null && decls.TryGetValue("visibility", out var v))
                return v.Trim().Equals("hidden", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        /// <summary>
        /// EPUB3 的目录页 <c>&lt;nav epub:type="toc"&gt;</c> 与正文同文件时不是正文，不能排出来；
        /// 但若整章只有这个目录页（独立 spine 条目），它就是本章内容，必须照常渲染。
        /// </summary>
        private static bool IsNavToc(XElement el)
        {
            if (el.Name.LocalName != "nav") return false;
            var type = el.Attribute(XName.Get("type", "http://www.idpf.org/2007/ops"))?.Value
                       ?? el.Attribute("type")?.Value;
            if (type == null || !type.Contains("toc", StringComparison.OrdinalIgnoreCase))
                return false;
            return HasBodyContentOutsideNav(el);
        }

        /// <summary>
        /// CSS list-style-type:none（或 list-style:none）的列表不生成序号/圆点。
        /// Calibre 目录页普遍这样写；旧实现无条件补 "1. "，目录条目会多出源文件
        /// 没有的编号。逐项也检查 li，兼容单项覆盖列表容器的写法。
        /// </summary>
        private static bool HasNoListMarker(XElement el, EpubCss? css)
        {
            string? raw = GetStyleValue(el, "list-style-type") ?? GetStyleValue(el, "list-style");
            if (raw == null && css?.MatchExact(el) is { } decls)
            {
                decls.TryGetValue("list-style-type", out raw);
                if (raw == null) decls.TryGetValue("list-style", out raw);
            }
            if (string.IsNullOrWhiteSpace(raw)) return false;
            // 简写可能是 "none inside"；none 作为首个值才去掉标记
            var first = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
            return first?.Equals("none", StringComparison.OrdinalIgnoreCase) == true;
        }

        /// <summary>
        /// 收集一章 XHTML 引用的全部图片地址（去重、保持文档顺序），供后台预热使用。
        /// 覆盖排版时会真正解析的三类来源：块级 &lt;img&gt;/&lt;svg&gt;/&lt;image&gt;、
        /// &lt;svg&gt; 内嵌 &lt;image&gt;、行内 &lt;img&gt;。文档损坏时返回空序列——
        /// 预热只是优化，绝不能因此影响正常打开。
        /// </summary>
        public static IReadOnlyList<string> CollectImageSources(string xhtml)
        {
            if (string.IsNullOrEmpty(xhtml)) return Array.Empty<string>();
            try
            {
                var doc = XDocument.Parse(XhtmlHelper.Clean(xhtml));
                // 与排版主路径一致：先归一元素/属性大小写，否则 <IMG SRC="a.jpg">
                // 的元素名能命中，但 GetImageSrc 按小写 XName 读不到 SRC。
                NormalizeDocumentForReuse(doc);
                var root = doc.Root;
                if (root == null) return Array.Empty<string>();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                var result = new List<string>();
                foreach (var el in root.Descendants())
                {
                    var name = el.Name.LocalName;
                    if (!name.Equals("img", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("image", StringComparison.OrdinalIgnoreCase) &&
                        !name.Equals("svg", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var src = GetImageSrc(el);
                    if (string.IsNullOrWhiteSpace(src)) continue;
                    if (seen.Add(src)) result.Add(src);
                }
                return result;
            }
            catch (Exception ex)
            {
                App.Trace($"CollectImageSources failed: {ex.GetType().Name}: {ex.Message}");
                return Array.Empty<string>();
            }
        }

        private static async Task CollectBlockAsync(
            XElement el, List<Block> blocks, Style style, BookStyle bs,
            Func<string, ImageSizeHint?, Task<Image?>>? imageResolver, int depth,
            TextAlignment? inheritedAlign = null, EpubCss? css = null,
            Dictionary<string, FrameworkElement>? anchors = null,
            double colW = 0, double colH = 0, BlockBudget? budget = null)
        {
            // 样式表 / 脚本 / 元信息：不产生任何块，也不取其文本内容
            //（放在深度判断之前，避免深层 <style> 被退化分支当正文取走）
            if (SkipTags.Contains(el.Name.LocalName)) return;
            // 换行符不是独立块：不占首屏预算
            if (el.Name.LocalName.Equals("br", StringComparison.OrdinalIgnoreCase)) return;
            // 作者显式隐藏（脚注回链、双份无障碍文本等）：不排版
            if (IsHidden(el, css)) return;
            // EPUB3 目录页 <nav epub:type="toc"> 与正文同文件时必须跳过，避免重复目录；
            // 整章本身就是目录页时 IsNavToc 返回 false，照常排版。
            if (IsNavToc(el)) return;
            // 首屏预算：嵌套在 body>div 里的段落也在这里计数，用完立即返回；
            // 父级容器看到 Exhausted 后会停止继续展开兄弟节点。
            if (budget != null && !budget.TryTake()) return;

            // 过深的嵌套退化为单个段落（取其文本内容），杜绝 StackOverflow 导致进程崩溃
            if (depth > MaxBlockDepth)
            {
                var flat = MakeStyledParagraph(bs,
                    AlignOf(el, css, inheritedAlign, TextAlignment.Left));
                var flatStyle = CssRunStyle(style, el, bs, css, bs.FontSize);
                await AddInlinesAsync(el, flat.Inlines, flatStyle, bs, imageResolver, 0, css, anchors, colW);
                if (HasContent(flat))
                {
                    if (anchors != null) RegisterAnchor(el, flat, anchors);
                    blocks.Add(flat);
                }
                return;
            }

            var tag = el.Name.LocalName;
            switch (tag.ToLowerInvariant())
            {
                case "h1":
                case "h2":
                case "h3":
                case "h4":
                case "h5":
                case "h6":
                {
                    var level = int.Parse(tag[1].ToString());
                    var s = style.Clone();
                    s.Bold = true;
                    // 层级分明的字号阶梯：h1 是章/卷级大标题，h2~h6 依次收敛，
                    // h5/h6 与正文同号，完全依靠粗细与留白区分
                    double scale = level switch
                    {
                        1 => 1.50, 2 => 1.30, 3 => 1.16,
                        4 => 1.07, 5 => 1.0, _ => 1.0
                    };
                    s.FontSize = bs.FontSize * scale;
                    double fs = s.FontSize.Value;
                    // 对齐：内联 align/style > 外部 CSS 类 > 父容器继承。
                    // 有样式表时未声明 text-align 就按 CSS 继承（默认左对齐）——
                    // 与浏览器/其它阅读器一致；旧实现无条件把 h1/h2 居中，会让
                    // “标题左对齐 + 题花居中”这类正常版式整块歪掉。
                    // 只有完全没有样式表时才启用“大标题居中”的启发式。
                    var align = InlineAlignOf(el)
                        ?? CssOrHeuristicAlign(el, css)
                        ?? (level <= 2 && css == null
                                ? TextAlignment.Center
                                : inheritedAlign ?? TextAlignment.Left);
                    // 标题前后留白：级别越高越舒展；h6 用次级色表示"弱标题"
                    double before = level switch
                    {
                        1 => bs.FontSize * 0.9, 2 => bs.FontSize * 0.75,
                        3 => bs.FontSize * 0.6, 4 => bs.FontSize * 0.5,
                        _ => bs.FontSize * 0.4
                    };
                    double after = level switch
                    {
                        1 => bs.FontSize * 0.55, 2 => bs.FontSize * 0.45,
                        3 => bs.FontSize * 0.35, _ => bs.FontSize * 0.25
                    };
                    var p = new Paragraph
                    {
                        FontSize = fs,
                        FontFamily = FontFamilyCache.Get(bs.FontFamily),
                        LineHeight = fs * (level <= 2 ? 1.45 : 1.4),
                        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                        TextAlignment = align,
                        TextIndent = 0,
                        Margin = new Thickness(0, before, 0, after)
                    };
                    // 主题资源缺失时 ThemeBrush 返回 null；赋 null 会清空继承前景，
                    // 文字照常占位却不再绘制——必须判空后再赋
                    if (level >= 6 && SecondaryBrush is { } h6Brush) p.Foreground = h6Brush;
                    // 外部 CSS 类（如 .parttitle）可覆盖标题字体/字号/颜色/缩进
                    s = ApplyElementBlockCss(p, s, el, bs, css, bs.FontSize);
                    // 标题内部偶尔嵌着块级子元素（Calibre 常见写法：
                    // <h1><span><b>题名</b><div class="dot"><img/></div></span></h1>）。
                    // 这些子块（题花、分隔点、署名）必须自成一段：旧实现把它们当行内内容
                    // 收进标题段落，题花紧贴题名右侧、标题还被打上题花的 text-align。
                    var headingSubBlocks = HeadingBlockDescendants(el, css);
                    await AddInlinesAsync(el, p.Inlines, s, bs, imageResolver, 0, css, anchors, colW,
                        skipHeadingSubBlocks: headingSubBlocks.Count > 0);
                    if (HasContent(p)) { if (anchors != null) RegisterAnchor(el, p, anchors); blocks.Add(p); }
                    for (int i = 0; i < headingSubBlocks.Count; i++)
                    {
                        await CollectBlockAsync(headingSubBlocks[i], blocks, style, bs, imageResolver,
                            depth + 1, align, css, anchors, colW, colH, budget);
                        if (budget?.Exhausted == true) break;
                    }
                    return;
                }
                case "blockquote":
                {
                    // 引文：整段缩进 + 次级文字色 + 上下留白，中文不使用伪斜体
                    // 对齐沿继承链向下传递（blockquote 或其内部 p 可显式指定对齐）
                    var quoteAlign = AlignOf(el, css, inheritedAlign, TextAlignment.Left);
                    var inner = new List<Block>();
                    foreach (var child in el.Elements())
                    {
                        await CollectBlockAsync(child, inner, style, bs, imageResolver,
                            depth + 1, quoteAlign, css, anchors, colW, colH, budget);
                        if (budget?.Exhausted == true) break;
                    }
                    if (inner.Count > 0)
                    {
                        // 有块级子元素时不能对整个 el 再 AddInlinesAsync（会重复子块文本），
                        // 只把直属文本单独成段。
                        AddDirectTextParagraph(inner, 0, el,
                            CssRunStyle(style, el, bs, css, bs.FontSize), bs, quoteAlign);
                    }
                    else if (budget?.Exhausted != true)
                    {
                        var p = MakeStyledParagraph(bs, quoteAlign);
                        var quoteStyle = CssRunStyle(style, el, bs, css, bs.FontSize);
                        await AddInlinesAsync(el, p.Inlines, quoteStyle, bs, imageResolver, 0, css, anchors, colW);
                        if (HasContent(p)) inner.Add(p);
                    }
                    var quoteColor = SecondaryBrush;
                    for (int i = 0; i < inner.Count; i++)
                    {
                        if (inner[i] is not Paragraph pp) continue;
                        bool last = i == inner.Count - 1;
                        pp.Margin = new Thickness(bs.FontSize * 1.4, i == 0 ? bs.FontSize * 0.4 : 0,
                            bs.FontSize * 0.4, last ? bs.FontSize * 0.4 : bs.ParagraphGap * 0.6);
                        pp.TextIndent = 0;
                        if (quoteColor != null) pp.Foreground = quoteColor;
                    }
                    blocks.AddRange(inner);
                    return;
                }
                case "pre":
                {
                    // 代码/原文块：等宽字体、保留换行、次级色、整体缩进
                    var lines = el.Value.Replace("\r\n", "\n").Replace('\r', '\n')
                        .Trim('\n').Split('\n');
                    var para = new Paragraph
                    {
                        FontFamily = FontFamilyCache.Get("Consolas,Courier New"),
                        FontSize = bs.FontSize * 0.85,
                        LineHeight = bs.FontSize * 1.35,
                        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                        TextIndent = 0,
                        Margin = new Thickness(bs.FontSize * 0.6, bs.FontSize * 0.3,
                            bs.FontSize * 0.4, bs.ParagraphGap)
                    };
                    if (SecondaryBrush is { } preBrush) para.Foreground = preBrush;
                    for (int i = 0; i < lines.Length; i++)
                    {
                        if (i > 0) para.Inlines.Add(new LineBreak());
                        para.Inlines.Add(new Run { Text = lines[i] });
                    }
                    if (anchors != null) RegisterAnchor(el, para, anchors);
                    blocks.Add(para);
                    return;
                }
                case "ul":
                case "ol":
                case "dir":
                case "menu":
                {
                    int i = 1;
                    bool ordered = tag.Equals("ol", StringComparison.OrdinalIgnoreCase);
                    bool listNoMarker = HasNoListMarker(el, css);
                    // 列表容器的对齐向各条目继承；li 自身可覆盖
                    var listAlign = AlignOf(el, css, inheritedAlign, TextAlignment.Left);
                    foreach (var li in el.Elements())
                    {
                        if (!li.Name.LocalName.Equals("li", StringComparison.OrdinalIgnoreCase)) continue;
                        // 列表项各自成段：每一项都占首屏预算，超长列表不会一次全建出来
                        if (budget != null && !budget.TryTake()) break;
                        var liAlign = AlignOf(li, css, listAlign, TextAlignment.Left);
                        var p = new Paragraph
                        {
                            FontSize = bs.FontSize,
                            FontFamily = FontFamilyCache.Get(bs.FontFamily),
                            LineHeight = bs.LineHeight,
                            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                            TextAlignment = liAlign,
                            TextIndent = 0,
                            Margin = new Thickness(bs.FontSize * 1.2, 0, 0, bs.ParagraphGap * 0.6)
                        };
                        var marker = listNoMarker || HasNoListMarker(li, css)
                            ? "" : ordered ? $"{i}. " : "•  ";
                        if (marker.Length > 0) p.Inlines.Add(new Run { Text = marker });
                        var liStyle = ApplyElementBlockCss(p, style, li, bs, css, bs.FontSize);
                        await AddInlinesAsync(li, p.Inlines, liStyle, bs, imageResolver, 0, css, anchors, colW);
                        if (HasContent(p))
                        {
                            if (anchors != null)
                            {
                                // li 自身的 id 才是目录条目最常见的落点（"第 N 节"列表项）；
                                // 容器 id 只在第一项登记一次即可。
                                RegisterAnchor(li, p, anchors);
                                RegisterAnchor(el, p, anchors);
                            }
                            blocks.Add(p);
                        }
                        i++;
                    }
                    return;
                }
                case "dl":
                {
                    // 定义列表直接递归，dt/dd 在各自 case 里排版
                    var dlAlign = AlignOf(el, css, inheritedAlign, TextAlignment.Left);
                    if (budget?.Exhausted != true)
                        AddDirectTextParagraph(blocks, blocks.Count, el, style, bs, dlAlign);
                    foreach (var child in el.Elements())
                    {
                        await CollectBlockAsync(child, blocks, style, bs, imageResolver,
                            depth + 1, dlAlign, css, anchors, colW, colH, budget);
                        if (budget?.Exhausted == true) break;
                    }
                    return;
                }
                case "dt":
                {
                    // 术语名：加粗，与正文同级
                    var s = style.Clone(); s.Bold = true;
                    var p = MakeStyledParagraph(bs,
                        AlignOf(el, css, inheritedAlign, TextAlignment.Left));
                    p.Margin = new Thickness(0, bs.ParagraphGap * 0.5, 0, bs.ParagraphGap * 0.2);
                    s = ApplyElementBlockCss(p, s, el, bs, css, bs.FontSize);
                    await AddInlinesAsync(el, p.Inlines, s, bs, imageResolver, 0, css, anchors, colW);
                    if (HasContent(p)) { if (anchors != null) RegisterAnchor(el, p, anchors); blocks.Add(p); }
                    return;
                }
                case "dd":
                {
                    // 术语解释：左缩进、段后紧凑
                    var p = MakeStyledParagraph(bs,
                        AlignOf(el, css, inheritedAlign, TextAlignment.Left));
                    p.Margin = new Thickness(bs.FontSize * 1.4, 0, 0, bs.ParagraphGap * 0.6);
                    p.TextIndent = 0;
                    var ddStyle = ApplyElementBlockCss(p, style, el, bs, css, bs.FontSize);
                    await AddInlinesAsync(el, p.Inlines, ddStyle, bs, imageResolver, 0, css, anchors, colW);
                    if (HasContent(p)) { if (anchors != null) RegisterAnchor(el, p, anchors); blocks.Add(p); }
                    return;
                }
                case "address":
                {
                    // 地址/署名块：斜体 + 次级色
                    var s = style.Clone(); s.Italic = true;
                    var p = MakeStyledParagraph(bs,
                        AlignOf(el, css, inheritedAlign, TextAlignment.Left));
                    if (SecondaryBrush is { } addrBrush) p.Foreground = addrBrush;
                    s = ApplyElementBlockCss(p, s, el, bs, css, bs.FontSize);
                    await AddInlinesAsync(el, p.Inlines, s, bs, imageResolver, 0, css, anchors, colW);
                    if (HasContent(p)) { if (anchors != null) RegisterAnchor(el, p, anchors); blocks.Add(p); }
                    return;
                }
                case "figcaption":
                case "caption":
                {
                    // 图注 / 表注：小一号、次级色、默认居中、无首行缩进；显式对齐优先
                    var p = MakeStyledParagraph(bs,
                        InlineAlignOf(el) ?? CssOrHeuristicAlign(el, css)
                                        ?? inheritedAlign ?? TextAlignment.Center);
                    p.FontSize = bs.FontSize * 0.85;
                    p.LineHeight = bs.FontSize * 1.3;
                    if (SecondaryBrush is { } capBrush) p.Foreground = capBrush;
                    p.TextIndent = 0;
                    p.Margin = new Thickness(0, bs.FontSize * 0.2, 0, bs.ParagraphGap);
                    var capStyle = ApplyElementBlockCss(p, style, el, bs, css, bs.FontSize);
                    await AddInlinesAsync(el, p.Inlines, capStyle, bs, imageResolver, 0, css, anchors, colW);
                    if (HasContent(p)) { if (anchors != null) RegisterAnchor(el, p, anchors); blocks.Add(p); }
                    return;
                }
                case "center":
                {
                    // 已废弃的 center 标签：容器则递归（强制子段居中），纯文本直接居中成段
                    var inner = new List<Block>();
                    foreach (var child in el.Elements())
                    {
                        await CollectBlockAsync(child, inner, style, bs, imageResolver,
                            depth + 1, TextAlignment.Center, css, anchors, colW, colH, budget);
                        if (budget?.Exhausted == true) break;
                    }
                    if (inner.Count == 0 && budget?.Exhausted != true)
                    {
                        var p = MakeStyledParagraph(bs, TextAlignment.Center);
                        await AddInlinesAsync(el, p.Inlines, style, bs, imageResolver, 0, css, anchors, colW);
                        if (HasContent(p)) { if (anchors != null) RegisterAnchor(el, p, anchors); blocks.Add(p); }
                    }
                    else
                    {
                        if (inner.Count > 0)
                            AddDirectTextParagraph(inner, 0, el, style, bs, TextAlignment.Center);
                        foreach (var b in inner)
                            if (b is Paragraph cp) cp.TextAlignment = TextAlignment.Center;
                        blocks.AddRange(inner);
                    }
                    return;
                }
                case "summary":
                {
                    // 折叠标题：加粗显示，对齐可显式指定/继承
                    var s = style.Clone(); s.Bold = true;
                    var p = MakeStyledParagraph(bs,
                        AlignOf(el, css, inheritedAlign, TextAlignment.Left));
                    s = ApplyElementBlockCss(p, s, el, bs, css, bs.FontSize);
                    await AddInlinesAsync(el, p.Inlines, s, bs, imageResolver, 0, css, anchors, colW);
                    if (HasContent(p)) { if (anchors != null) RegisterAnchor(el, p, anchors); blocks.Add(p); }
                    return;
                }
                case "details":
                {
                    // 无法折叠，按普通容器展开全部内容
                    var detailsAlign = AlignOf(el, css, inheritedAlign, TextAlignment.Left);
                    if (budget?.Exhausted != true)
                        AddDirectTextParagraph(blocks, blocks.Count, el, style, bs, detailsAlign);
                    foreach (var child in el.Elements())
                    {
                        await CollectBlockAsync(child, blocks, style, bs, imageResolver,
                            depth + 1, detailsAlign, css, anchors, colW, colH, budget);
                        if (budget?.Exhausted == true) break;
                    }
                    return;
                }
                case "hr":
                {
                    var hrPara = new Paragraph
                    {
                        Inlines = { new Run { Text = "* * *" } },
                        FontSize = bs.FontSize,
                        TextAlignment = TextAlignment.Center,
                        TextIndent = 0,
                        Margin = new Thickness(0, bs.FontSize * 0.6, 0, bs.FontSize * 0.6)
                    };
                    if (SecondaryBrush is { } hrBrush) hrPara.Foreground = hrBrush;
                    blocks.Add(hrPara);
                    return;
                }
                case "img":
                case "svg":
                case "image":
                {
                    // 普通 <img src>、<svg><image xlink:href/href>（EPUB 封面常见写法）都覆盖
                    var src = GetImageSrc(el);
                    if (src != null && imageResolver != null)
                    {
                        // 作者在属性/CSS 里指定的显示尺寸必须传给书源：高分辨率装饰图
                        // （分隔点、题花）只按原图像素尺寸排版会撑满整栏
                        var hint = GetImageSizeHint(el, bs, css, colW);
                        var image = await imageResolver(src, hint);
                        if (image != null)
                        {
                            var block = MakeImageBlock(image, bs);
                            // 块级图片也可能带 id，目录跳转需要锚点标记。
                            if (anchors != null && block is Paragraph imageParagraph)
                                RegisterAnchor(el, imageParagraph, anchors);
                            blocks.Add(block);
                        }
                        else App.Trace($"image dropped (block): src={src}");
                    }
                    // svg 容器内部可能还嵌着 image 元素
                    foreach (var child in el.Descendants())
                    {
                        if (!child.Name.LocalName.Equals("image", StringComparison.OrdinalIgnoreCase)) continue;
                        var csrc = GetImageSrc(child);
                        if (csrc == null || imageResolver == null) continue;
                        var cimage = await imageResolver(csrc, GetImageSizeHint(child, bs, css, colW));
                        if (cimage != null) blocks.Add(MakeImageBlock(cimage, bs));
                        else App.Trace($"image dropped (svg child): src={csrc}");
                    }
                    return;
                }
                case "br":
                    return;
                case "table":
                {
                    // WinUI 纯原生 RichTextBlock 的 InlineUIContainer 是不可拆分的原子块，
                    // 内嵌 Grid 表格无法随溢出链跨页（Readest 等 Web 内核阅读器依赖浏览器
                    // 原生 table + CSS 多栏，原生阅读器则普遍把窄表线性化）。
                    //  · 列数 ≤ 1：完全拍平，每个 <td>/<th> 产出一个普通文本段落；
                    //  · 列数 = 2：整表能放进一栏时按真实表格排版（保留边框与并排结构），
                    //    超过一栏（如中英双栏长对照）才退回拍平，由溢出链自然跨栏/跨页；
                    //  · 列数 > 2 的宽表：保留等列宽 Grid 表格形态（逐行块）。
                    int tableCols = GetTableColumnCount(el);
                    bool twoColGrid = tableCols == 2 && colW > 16 &&
                        !el.Ancestors().Any(a => a.Name.LocalName == "table");
                    if (tableCols >= 0 && (tableCols <= 1 || (tableCols == 2 && !twoColGrid)))
                    {
                        await FlattenTableAsync(el, blocks, style, bs, imageResolver,
                            depth + 1, inheritedAlign, css, anchors, budget);
                    }
                    else if (twoColGrid)
                    {
                        // 两列表格：≤10 行的短表先按表格形态构建；若整表超过一栏，
                        // 则退回拍平（10 行以上的长表改走行带跨页，见 BuildTableBlocksAsync）。
                        // 文本型短表按内容自适应宽度（浏览器 table:auto 的收缩行为），
                        // 避免"五脏｜六腑"这类小表被拉满整栏。
                        // 图版表格（并列图片 + 图注）例外：拍平会让同一行的图片各占一栏、
                        // 图注被抽出来堆叠在后一张图下面。这类表必须保留表格行带，
                        // 按"图片行 + 说明行"整组分页，图注才能始终紧跟各自的图片。
                        bool figureGrid = IsFigureGridTable(el);
                        var gridBlocks = await BuildTableBlocksAsync(
                            el, style, bs, imageResolver, depth + 1, inheritedAlign, css,
                            anchors, colW, colH,
                            flattenFallback: figureGrid ? null : () => FlattenTableAsync(
                                el, blocks, style, bs, imageResolver,
                                depth + 1, inheritedAlign, css, anchors, budget),
                            autoWidth: true,
                            showBorders: !figureGrid || TableHasVisibleBorders(el, css));
                        blocks.AddRange(gridBlocks);
                    }
                    else
                    {
                        var gridBlocks = await BuildTableBlocksAsync(
                            el, style, bs, imageResolver, depth + 1, inheritedAlign, css,
                            anchors, colW, colH);
                        blocks.AddRange(gridBlocks);
                    }
                    return;
                }
                case "tr":
                {
                    // 游离 <tr>（不在规范 <table> 内，极少见）：退化为逐单元格成段
                    var trAlign = AlignOf(el, css, inheritedAlign, TextAlignment.Left);
                    foreach (var child in el.Elements())
                    {
                        await CollectBlockAsync(child, blocks, style, bs, imageResolver,
                            depth + 1, trAlign, css, anchors, colW, colH, budget);
                        if (budget?.Exhausted == true) break;
                    }
                    return;
                }
                case "td":
                case "th":
                {
                    // 游离 <td>/<th>（不在 <table>/<tr> 内）：作为普通段落兜底
                    bool isHeader = tag.Equals("th", StringComparison.OrdinalIgnoreCase);
                    var cellStyle = style;
                    if (isHeader) { cellStyle = style.Clone(); cellStyle.Bold = true; }
                    var cellAlign = AlignOf(el, css, inheritedAlign,
                        isHeader ? TextAlignment.Center : TextAlignment.Left);
                    var p = MakeStyledParagraph(bs, cellAlign);
                    cellStyle = ApplyElementBlockCss(p, cellStyle, el, bs, css, bs.FontSize);
                    await AddInlinesAsync(el, p.Inlines, cellStyle, bs, imageResolver, 0, css, anchors, colW);
                    if (HasContent(p)) { if (anchors != null) RegisterAnchor(el, p, anchors); blocks.Add(p); }
                    return;
                }
            }

            // 通用容器：如果直接包含块级元素则按文档顺序递归（文本与子元素交错输出），否则作为段落。
            // 注意 img/image 也视为块级子元素：像 <div class="cover"><img/></div> 这类封面
            // 必须让图片独立成段（无首行缩进、无正文行高约束），否则大图会被当行内内容撑破/溢出。
            // CSS display:block 的 span 同样算块级（Calibre 的居中署名/题花写法）：
            // 不识别时它会被吞进所在段落，其 text-align 永远不参与块对齐而莫名靠左。
            // 例外：<p> 本身是纯行内容器，其内的 img/image/svg 属于行内内容，必须留在同一段，
            // 否则"小头像 + 问句"会被拆成图片段与文字段（图标独占一行、文字另起一段）。
            bool isParagraphElement = tag.Equals("p", StringComparison.OrdinalIgnoreCase);
            bool hasBlockChildren = el.Elements().Any(c =>
                (BlockTags.Contains(c.Name.LocalName) || IsBlockLevel(c, css)) &&
                !c.Name.LocalName.Equals("br", StringComparison.OrdinalIgnoreCase) &&
                !(isParagraphElement && InlineMediaTags.Contains(c.Name.LocalName)));
            // 本元素生效的对齐：内联 > 外部 CSS 类 > 类名兜底 > 父容器继承
            var effectiveAlign = AlignOf(el, css, inheritedAlign, TextAlignment.Left);
            // 向子块继承的对齐同样经过 CSS 解析，<div class="r"> 内的 <p> 才能跟着右对齐
            var alignToChildren = InlineAlignOf(el) ?? CssOrHeuristicAlign(el, css) ?? inheritedAlign;
            // 容器自身 CSS 类带来的字体样式（字号/字体/颜色/字重）也向后代文本继承
            var containerStyle = CssRunStyle(style, el, bs, css,
                style.FontSize ?? bs.FontSize);
            bool annotation = IsAnnotationBlock(el);
            if (hasBlockChildren && depth < 8)
            {
                var inner = new List<Block>();
                var textBuffer = new StringBuilder();
                void FlushText()
                {
                    if (textBuffer.Length > 0)
                    {
                        // 容器直属文字同样独立成段：也要计入首屏预算
                        if (budget != null && !budget.TryTake())
                        {
                            textBuffer.Clear();
                            return;
                        }
                        var t = XhtmlHelper.NormalizeText(textBuffer.ToString());
                        if (t.Length > 0)
                        {
                            var tp = MakeParagraph(t, bs, effectiveAlign);
                            // 前景画刷只能"有值才设"：Paragraph.Foreground 赋 null 会清空
                            // 从 RichTextBlock 继承的前景，文字照常占位排版却不绘制——
                            // 表现为整段内容"消失"（问答框文字丢失即此因）。
                            if (containerStyle.Foreground != null)
                                tp.Foreground = containerStyle.Foreground;
                            if (containerStyle.FontSize.HasValue)
                            {
                                tp.LineHeight *= containerStyle.FontSize.Value / tp.FontSize;
                                tp.FontSize = containerStyle.FontSize.Value;
                            }
                            // 字体族不覆盖，tp 已在创建时使用用户字体（bs.FontFamily）
                            inner.Add(tp);
                        }
                        textBuffer.Clear();
                    }
                }

                foreach (var node in el.Nodes())
                {
                    if (node is XText xt)
                    {
                        textBuffer.Append(xt.Value);
                    }
                    else if (node is XElement ce)
                    {
                        FlushText();
                        if (budget?.Exhausted == true) break;
                        await CollectBlockAsync(ce, inner, containerStyle, bs, imageResolver,
                            depth + 1, alignToChildren, css, anchors, colW, colH, budget);
                        // body 下单个大容器（Calibre 常见结构：body>div 包全书）时，
                        // 顶层循环只泵一次，真正的大量段落都在这里，逐子块让位
                        await PumpUiAsync();
                        if (budget?.Exhausted == true) break;
                    }
                }
                FlushText();
                if (annotation) ApplyAnnotationStyle(inner, bs);
                // 容器自身是跳转目标（EPUB3 常见 <section id="..."><p>…</p></section>）：
                // 本分支的块全部由子元素产出，容器自身的 id 不会经过 RegisterAnchor，
                // 目录指向该 id 时会定位失败而停在章首。把锚点标记挂到它产出的第一个段落。
                if (anchors != null && inner.Count > 0 && inner[0] is Paragraph firstParagraph)
                    RegisterAnchor(el, firstParagraph, anchors);
                blocks.AddRange(inner);
            }
            else
            {
                var p = MakeStyledParagraph(bs, effectiveAlign);
                // 外部 CSS 类（class）先应用：字号/颜色/字重/缩进/边距
                var inlineStyle = ApplyElementBlockCss(p, style, el, bs, css, bs.FontSize);
                // 内联 style 属性与已废弃的 <font color> 中，颜色/字号优先级最高；
                // font-family 有意忽略：全书字体统一跟随阅读设置（代码类标签除外）
                var ownColor = GetElementColor(el);
                var ownSizeRaw = GetStyleValue(el, "font-size");
                if (ownColor != null || ownSizeRaw != null)
                {
                    inlineStyle = inlineStyle.Clone();
                    if (ownColor != null) { inlineStyle.Foreground = ownColor; p.Foreground = ownColor; }
                    var ownSize = ResolveFontSize(ownSizeRaw ?? "", bs.FontSize);
                    if (ownSize.HasValue)
                    {
                        p.LineHeight *= ownSize.Value / p.FontSize;
                        p.FontSize = ownSize.Value;
                        inlineStyle.FontSize = ownSize.Value;
                    }
                }
                await AddInlinesAsync(el, p.Inlines, inlineStyle, bs, imageResolver, 0, css, anchors, colW);
                if (HasContent(p))
                {
                    if (anchors != null) RegisterAnchor(el, p, anchors);
                    if (annotation) ApplyAnnotationStyle(new List<Block> { p }, bs);
                    blocks.Add(p);
                }
            }
        }

        /// <summary>把"备注/脚注/提示"类块统一渲染为小号、次级色、缩进的辅助文字。</summary>
        private static void ApplyAnnotationStyle(List<Block> inner, BookStyle bs)
        {
            var color = SecondaryBrush;
            foreach (var b in inner)
            {
                if (b is not Paragraph p) continue;
                p.FontSize = bs.FontSize * 0.86;
                p.LineHeight = bs.FontSize * 1.35;
                // 与文件其余画刷赋值一致：资源缺失时 null 会清空继承前景，
                // 文字占位照常绘制却不渲染，表现为内容“消失”。缺画刷时保留继承色。
                if (color is { }) p.Foreground = color;
                p.Margin = new Thickness(bs.FontSize * 1.2, p.Margin.Top, bs.FontSize * 0.3,
                    bs.ParagraphGap * 0.7);
            }
        }

        private static bool HasContent(Paragraph p)
        {
            foreach (var inline in p.Inlines)
            {
                if (inline is Run r && !string.IsNullOrWhiteSpace(r.Text)) return true;
                if (inline is InlineUIContainer) return true;
                // 超链接包着的文字同样算内容：Hyperlink 派生自 Span、本身不是 Run，
                // 只认 Run 会把「整段都是链接」的段落（书内目录页的每条条目、
                // 脚注链接行）判成空段整段丢弃——版面上只留下空白，
                // 而段落里那个 1px 锚点标记又撑住了行高，看起来像"少了东西"
                if (inline is Span span && HasVisibleInlineText(span.Inlines)) return true;
            }
            return false;
        }

        /// <summary>行内集合里是否有可见文字（含 Span / Hyperlink 内的嵌套文字）。</summary>
        private static bool HasVisibleInlineText(IEnumerable<Inline> inlines)
        {
            foreach (var inline in inlines)
            {
                if (inline is Run run && !string.IsNullOrWhiteSpace(run.Text)) return true;
                if (inline is Span span && HasVisibleInlineText(span.Inlines)) return true;
            }
            return false;
        }

        /// <summary>
        /// 图片独立成段：不缩进；上下各留半个字高的呼吸间距——图片紧贴文字
        /// 会显得局促，也与正文段后距的视觉节奏一致。
        /// 行高策略必须用 MaxHeight：行盒高度会随图片真实高度增长，
        /// 分页引擎才能在"当前栏剩余高度放不下整图"时把图片行整体移到
        /// 下一栏/下一页开头。若用 BlockLineHeight 且不设 LineHeight，
        /// 行盒只有普通文字行高，引擎会误判页尾放得下，图片便在栏底
        /// 被裁切、溢出屏幕。
        /// 注意：此间距必须与 EpubBookSource 解码高度预算、
        /// ReaderPage.NormalizeImageBlocks 使用同一基准（bs.FontSize × 0.5），
        /// 否则"图高 + 段距 + 余量 ≤ 栏高"的空栏容纳判定会失真。
        /// </summary>
        private static Block MakeImageBlock(Image image, BookStyle bs)
        {
            double gap = bs.FontSize * 0.5;
            var p = new Paragraph
            {
                Inlines = { new InlineUIContainer { Child = image } },
                TextAlignment = TextAlignment.Center,
                Margin = new Thickness(0, gap, 0, gap),
                TextIndent = 0,
                LineStackingStrategy = LineStackingStrategy.MaxHeight
            };
            // 行盒高度必须显式撑到图片实际高度：MaxHeight 只决定“取行内最大值”，
            // 若不同时给出 LineHeight，WinUI 会退回普通字体行高，图片行就能在栏底
            // 被切掉一半（表现为“图片溢出屏幕”）。与本文件里 ruby 注音段落
            //（MaxHeight + 显式 LineHeight）是同一处理方式。
            // 行盒高度 = 图片高后，图片行成为不可分割整体：放不下时整行移入下一栏，
            // 既不会被裁，也不必靠“一律换栏”去兜底——后者会在栏内留下大片空白。
            double imgH = image.Height;
            if (!double.IsNaN(imgH) && imgH > 0) p.LineHeight = imgH;
            return p;
        }

        // —— 表格渲染 ——

        /// <summary>
        /// 估算表格列数：取各行直接单元格 colspan 宽度之和的最大值
        /// （&lt;=2 的窄表用于决定是否线性化）。无行返回 -1。
        /// 只统计"最近 table 祖先是本表"的行，排除嵌套表格干扰。
        /// </summary>
        private static int GetTableColumnCount(XElement table)
        {
            int cols = -1;
            foreach (var tr in TableRowsOf(table))
            {
                int w = tr.Elements()
                    .Where(e => e.Name.LocalName is "td" or "th")
                    .Sum(c => Math.Max(1, ParseSpan(c.Attribute("colspan")?.Value)));
                if (w > cols) cols = w;
            }
            return cols;
        }

        /// <summary>
        /// 两列表格是否是"图版"结构（并列插图 + 图注）：含图片，且每格只有图片或
        /// 短说明文字。拍平这种表会把同一行的图片拆到不同栏、图注抽出来堆成列表，
        /// 必须保留表格行带排版。长文本对照表不算图版，仍按原有逻辑拍平。
        /// </summary>
        private static bool IsFigureGridTable(XElement table)
        {
            const int MaxCellText = 160;
            bool hasImage = false;
            foreach (var tr in TableRowsOf(table))
            {
                foreach (var cell in tr.Elements().Where(e => e.Name.LocalName is "td" or "th"))
                {
                    if (cell.Descendants().Any(e =>
                            e.Name.LocalName is "img" or "image" or "svg"))
                        hasImage = true;
                    if (XhtmlHelper.NormalizeText(cell.Value).Length > MaxCellText)
                        return false;
                }
            }
            return hasImage;
        }

        /// <summary>
        /// 表格是否声明了可见边框（border 属性，或 table/td/th 上的 CSS 边框声明）。
        /// 供"图版"表格决定是否画格线：原书的图文排版表通常不带边框，
        /// 画满格线会把插图圈成一格格方框，与正文排版格格不入。
        /// </summary>
        private static bool TableHasVisibleBorders(XElement table, EpubCss? css)
        {
            var borderAttr = table.Attribute("border")?.Value;
            if (!string.IsNullOrWhiteSpace(borderAttr) &&
                double.TryParse(borderAttr.Trim(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var bw) && bw > 0)
                return true;
            if (HasVisibleBorderDecl(table, css)) return true;
            foreach (var cell in table.Descendants().Where(e => e.Name.LocalName is "td" or "th"))
                if (HasVisibleBorderDecl(cell, css)) return true;
            return false;
        }

        private static bool HasVisibleBorderDecl(XElement el, EpubCss? css)
        {
            var inline = GetStyleDecls(el);
            if (inline != null && inline.Any(kv => IsVisibleBorderDecl(kv.Key, kv.Value)))
                return true;
            var decls = css?.Match(el);
            return decls != null && decls.Any(kv => IsVisibleBorderDecl(kv.Key, kv.Value));
        }

        /// <summary>只认真正会画出格线的声明；border-collapse/border-spacing/border-radius
        /// 等不产生线条的属性不算。</summary>
        private static bool IsVisibleBorderDecl(string name, string value)
        {
            switch (name)
            {
                case "border":
                case "border-top":
                case "border-right":
                case "border-bottom":
                case "border-left":
                case "border-width":
                case "border-style":
                case "border-top-width":
                case "border-right-width":
                case "border-bottom-width":
                case "border-left-width":
                case "border-top-style":
                case "border-right-style":
                case "border-bottom-style":
                case "border-left-style":
                    break;
                default:
                    return false;
            }
            var v = value.Trim().ToLowerInvariant();
            return v.Length > 0 && v is not ("none" or "hidden" or "0" or "0px" or "0em");
        }

        /// <summary>本表直接拥有的 tr（最近 table 祖先必须是本表，排除嵌套表）。</summary>
        private static List<XElement> TableRowsOf(XElement table) =>
            table.Descendants()
                .Where(e => e.Name.LocalName == "tr" &&
                            ReferenceEquals(
                                e.Ancestors().FirstOrDefault(a => a.Name.LocalName == "table"),
                                table))
                .ToList();

        /// <summary>
        /// 把列数 ≤ 2 的窄表完全拍平：按文档顺序遍历每个 &lt;td&gt;/&lt;th&gt;，
        /// 各自经主解析递归产出普通文本 Block（支持富文本、图片、嵌套表），并取消首行缩进。
        /// 产出的都是纯 Block（非 InlineUIContainer），由 RichTextBlock 溢出链自然
        /// 跨栏/跨页，内容再长也不会溢出屏幕；表头单元格仍按 th 规则加粗居中。
        /// </summary>
        private static async Task FlattenTableAsync(
            XElement table, List<Block> blocks, Style style, BookStyle bs,
            Func<string, ImageSizeHint?, Task<Image?>>? imageResolver, int depth,
            TextAlignment? inheritedAlign, EpubCss? css,
            Dictionary<string, FrameworkElement>? anchors, BlockBudget? budget = null)
        {
            bool tableAnchorRegistered = false;
            foreach (var tr in TableRowsOf(table))
            {
                foreach (var cell in tr.Elements().Where(e =>
                             e.Name.LocalName is "td" or "th"))
                {
                    // 表格拍平也必须消耗首屏预算，否则一个超大表会绕过 maxTopLevelNodes
                    if (budget != null && !budget.TryTake()) return;
                    var cellBlocks = new List<Block>();
                    await CollectBlockAsync(cell, cellBlocks, style, bs, imageResolver,
                        depth, inheritedAlign, css, anchors, 0, 0);
                    // 表格自身若是跳转目标，登记到第一个生成的段落；网格分支已有同样处理。
                    if (!tableAnchorRegistered && anchors != null)
                    {
                        var firstPara = cellBlocks.OfType<Paragraph>().FirstOrDefault();
                        if (firstPara != null)
                        {
                            RegisterAnchor(table, firstPara, anchors);
                            tableAnchorRegistered = true;
                        }
                    }
                    // 拍平后单元格即正文段落：撤掉 EPUB 为"表格单元格"设的样式，
                    //  1) text-indent:0（单元格惯例）→ 恢复正文首行缩进两字；
                    //  2) 单元格的左右 padding（原双栏并排时的列间距）→ 清除，
                    //     避免上下排列时某一列整体内缩、两列不对齐。
                    //    垂直段距保留。
                    foreach (var b in cellBlocks)
                    {
                        if (b is not Paragraph pp) continue;
                        pp.TextIndent = IndentFor(pp.TextAlignment, bs);
                        pp.Margin = new Thickness(0, pp.Margin.Top, 0, pp.Margin.Bottom);
                    }
                    blocks.AddRange(cellBlocks);
                }
            }
        }

        /// <summary>表格分区：表头行在每一栏重复，表尾行只出现在最后一带。</summary>
        private enum TableSection
        {
            Header,
            Body,
            Footer
        }

        /// <summary>表格最大列数：畸形 EPUB 常出现 colspan="99999" 之类的值，
        /// 不设上限会让列宽数组/Grid.ColumnDefinitions 与占用表爆炸，直接卡死 UI。</summary>
        private const int MaxTableColumns = 64;

        /// <summary>逻辑单元格：XHTML 节点 + 跨行列数 + 是否表头。</summary>
        private sealed class TableCellModel
        {
            public required XElement Element { get; init; }
            public int ColSpan = 1;
            public int RowSpan = 1;
            public int Col;
            public bool IsHeader;
        }

        /// <summary>逻辑表格行：保留分区与单元格原点，便于按"行带"重复表头。</summary>
        private sealed class TableRowModel
        {
            public TableSection Section;
            public List<TableCellModel> Cells = new();
        }

        /// <summary>
        /// 把列数 &gt; 2 的 &lt;table&gt; 渲染为"行带"序列：每个行带都是独立的
        /// 无文字原子 Paragraph，由 RichTextBlock 溢出链逐栏/逐页排版——长表因此能
        /// 自然跨页，而不是被整体等比缩小到一栏里。
        ///  · 整表自然高度不超过一栏时仍输出单个原子块，保持原有短表行为；
        ///  · 超过一栏时按"行"切带：切带允许穿过合并单元格，表头在每一带重复、
        ///    tfoot 只出现在最后一带、caption 只出现在首带；跨带的合并格在续带中
        ///    重建并把 RowSpan 截断到带内行数；只有单行（或表头+表尾）仍高于一栏
        ///    时才退化为 Viewbox 缩放；
        ///  · 列宽优先取 colgroup/col 与首行单元格的 width 提示，其余列均分；
        ///  · 滚动模式（colH 为无穷大）与嵌套表格不限制高度、不分带。
        /// 边框采用"共享单线"：仅最左列画左线、最右列画右线、每格画下边线、
        /// 行带首行画上边线；被跨行/跨列覆盖的位置不生成占位格，避免合并格内出现伪线。
        /// </summary>
        private static async Task<List<Block>> BuildTableBlocksAsync(
            XElement table, Style baseStyle, BookStyle bs,
            Func<string, ImageSizeHint?, Task<Image?>>? imageResolver, int depth,
            TextAlignment? inheritedAlign, EpubCss? css,
            Dictionary<string, FrameworkElement>? anchors,
            double colW = 0, double colH = 0,
            double firstBandBudget = double.NaN, bool forceBanding = false,
            bool allowAdaptive = true, Func<Task>? flattenFallback = null,
            bool autoWidth = false, bool showBorders = true)
        {
            var result = new List<Block>();
            double tableW = colW > 16 ? colW : 520;

            // 滚动模式不限制表格高度，由外层 ScrollViewer 承载自然高度；
            // 嵌套表格已被外层行带约束，再按栏高拆分只会造成双重分带。
            bool nested = table.Ancestors().Any(a => a.Name.LocalName == "table");
            bool limitHeight = !nested && colH > 32 &&
                               !double.IsInfinity(colH) && !double.IsNaN(colH);
            double tableGap = bs.ParagraphGap;
            double tableBudget = limitHeight
                ? Math.Max(24, colH - ImageFitEpsilon - tableGap)
                : double.PositiveInfinity;

            // 分页阶段传入当前栏实际剩余高度：首带按该高度打包，其余带仍按整栏高。
            // 这样表格可以先填满当前栏的空白、到下一栏再重复表头续排，而不是整带跳栏。
            double firstBudget = tableBudget;
            if (limitHeight && !double.IsNaN(firstBandBudget))
                firstBudget = Math.Min(tableBudget,
                    Math.Max(24, firstBandBudget - ImageFitEpsilon - tableGap));

            // 1) 逻辑行模型：分区、二维列位、限制在行组内的 rowspan
            var rows = BuildTableRows(table, css);
            if (rows.Count == 0) return result;
            // 超长表格：不能静默丢弃后续行——长词汇表、年表、索引表的第 401 行起
            // 全是正文，直接 Take 截断会让整段内容凭空消失且无任何提示。
            // 有拍平兜底时改为拍成普通段落（内容完整，且天然跨页、不产生 O(N²)
            // 的整表重建）；图版表格无拍平兜底（图片必须留在表格格内）则保留
            // 全部行带，仅关闭自适应重建，避免反复重建整表的开销。
            const int MaxTableRows = 400;
            bool oversized = rows.Count > MaxTableRows;
            if (oversized && flattenFallback != null)
            {
                App.Trace($"table flatten fallback: rows={rows.Count} > {MaxTableRows}");
                await flattenFallback();
                return result;
            }

            // 拍平只作为"行带也排不下"的兜底：行数多少不再作为判据。
            // 若按行数区分（例如 ≤10 行拍平、>10 行保留表格），同一本书里行数
            // 不同的两列表格会一半是表、一半是普通段落，形态前后不一致。
            // 现在统一先按行带排版，只有某一不可拆行组高于一整栏、必须靠
            // 等比缩放才塞得下时才拍平（见下方组装循环）。
            Func<Task>? flatten = flattenFallback;

            // 首带重建回调：只在初次解析时创建；重建结果不允许再次自适应，避免循环。
            // 带拍平兜底的两列表格同样参与重建：整表放不进当前栏剩余空白时改按行带
            // 续排（重建时禁止再拍平），首带从当前栏继续，后续带在下一栏重复表头。
            // 否则整表会被推到下一栏，当前栏留出大片空白，表格与其标题也被栏/页分开。
            Func<double, Task<List<Block>>>? adaptiveRebuild = null;
            // 图版表格超长（无拍平兜底）时关闭自适应：它会在分页阶段按剩余栏高
            // 反复重建整表，行越多代价越高。保留全部行带即可，内容一条不丢。
            if (allowAdaptive && limitHeight && !nested && !oversized)
            {
                adaptiveRebuild = budget => BuildTableBlocksAsync(
                    table, baseStyle, bs, imageResolver, depth, inheritedAlign, css,
                    anchors, colW, colH, budget, forceBanding: true, allowAdaptive: false,
                    flattenFallback: null, autoWidth: autoWidth,
                    showBorders: showBorders);
            }

            int colCount = 0;
            foreach (var row in rows)
                foreach (var cell in row.Cells)
                    colCount = Math.Max(colCount, cell.Col + cell.ColSpan);
            int colGroupCount = 0;
            foreach (var col in TableColElements(table))
            {
                colGroupCount += Math.Max(1, ParseSpan(col.Attribute("span")?.Value));
                if (colGroupCount >= MaxTableColumns) break;
            }
            colCount = Math.Min(MaxTableColumns, Math.Max(colCount, colGroupCount));
            if (colCount == 0) return result;

            double[] widths = ComputeTableColumnWidths(table, rows, colCount, bs, tableW);
            // 格线色必须按「阅读器自己的主题」取，不能用系统描边资源。
            //
            // 证据：ThemeBrush 读的是 Application.Current.Resources，那是系统主题字典，
            // 只跟随 Application.RequestedTheme，完全不认识 ReaderSettings.ThemeIndex。
            // generic.xaml 里 CardStrokeColorDefault 在 Default(Dark) 字典是 #19000000、
            // Light 字典是 #0F000000 —— 两者都是「半透明黑」。阅读器切到夜间时系统主题
            // 并没有跟着切，取到的仍是这族黑色，于是深色底上格线依旧是暗色、不随主题变浅。
            // 这和「图文同行黑字」同源：拿系统资源去实现自定义主题，必然脱节。
            //
            // 阅读器夜间：显式取浅色半透明（与正文前景 #FFA8A8A8 同族，在 #FF1C1C1E 底上
            // 呈中性灰，既看得清又不刺眼）；白天：保持原有系统描边资源链路，观感不变。
            Brush? lineBrush = showBorders
                ? (IsDarkReadingTheme()
                    ? ArgbBrush("#40FFFFFF")
                        ?? new SolidColorBrush(Windows.UI.Color.FromArgb(0x40, 255, 255, 255))
                    : ThemeBrush("CardStrokeColorDefaultBrush")
                        ?? ThemeBrush("ControlStrokeColorDefaultBrush")
                        ?? ThemeBrush("SurfaceStrokeColorDefaultBrush")
                        ?? new SolidColorBrush(Windows.UI.Color.FromArgb(0x33, 0, 0, 0)))
                : null;

            var headerRows = rows.Where(r => r.Section == TableSection.Header).ToList();
            var bodyRows = rows.Where(r => r.Section == TableSection.Body).ToList();
            var footerRows = rows.Where(r => r.Section == TableSection.Footer).ToList();
            var captionEl = table.Elements().FirstOrDefault(e => e.Name.LocalName == "caption");

            double CellWidthOf(TableCellModel cell)
            {
                int span = Math.Max(1, Math.Min(cell.ColSpan, colCount - cell.Col));
                double w = 0;
                for (int i = 0; i < span && cell.Col + i < colCount; i++)
                    w += widths[cell.Col + i];
                return Math.Max(8, w);
            }

            // 2) 每个逻辑单元格只构建一次：测量、分带都复用同一份可视元素
            var rowHolders = new Dictionary<TableRowModel, List<(Border Holder, TableCellModel Cell)>>();
            foreach (var row in rows)
            {
                var holders = new List<(Border, TableCellModel)>(row.Cells.Count);
                foreach (var cell in row.Cells)
                {
                    holders.Add((await CreateTableCellHolderAsync(
                        cell.Element, cell.IsHeader, baseStyle, bs, imageResolver, depth, css,
                        anchors, inheritedAlign, CellWidthOf(cell), colH), cell));
                }
                rowHolders[row] = holders;
                // 大宽表逐行构建可能包含大量富文本单元格，每行后让出一次 UI 线程
                await PumpUiAsync();
            }

            Border? captionHolder = null;
            if (captionEl != null)
            {
                captionHolder = await CreateTableCaptionAsync(
                    captionEl, baseStyle, bs, imageResolver, depth, css, anchors,
                    inheritedAlign, tableW, colH);
                await PumpUiAsync();
            }

            // 2.5) 文本型两列表格：作者未给表格定宽时按单元格内容自适应收窄，
            // 复现浏览器 table:auto 的 shrink-to-fit（"五脏｜六腑"这类短表不再拉满整栏）。
            // 含图片的表格不参与：图片尺寸依赖格宽，收窄会反复缩小成不可读。
            if (autoWidth && limitHeight &&
                !HasExplicitTableWidth(table, css, bs, tableW) &&
                !table.Descendants().Any(e => e.Name.LocalName is "img" or "image" or "svg"))
            {
                var contentWidths = new double[colCount];
                foreach (var row in rows)
                {
                    foreach (var (holder, cell) in rowHolders[row])
                    {
                        // 合并单元格的宽度是跨列结果，无法归到单列，跳过
                        if (cell.ColSpan != 1 || cell.RowSpan != 1) continue;
                        holder.Measure(new Windows.Foundation.Size(
                            double.PositiveInfinity, double.PositiveInfinity));
                        if (holder.DesiredSize.Width > contentWidths[cell.Col])
                            contentWidths[cell.Col] = holder.DesiredSize.Width;
                    }
                }
                if (contentWidths.All(w => w > 8))
                {
                    // RichTextBlock 在无限宽度下测得的期望宽度略小于实际排版宽度
                    // （子像素取整），直接采用会让最后一两个字被挤到下一行；
                    // 每列补 1 个字宽的余量，接近浏览器自动表格的实际列宽表现。
                    for (int i = 0; i < colCount; i++)
                        contentWidths[i] += bs.FontSize;
                    double contentTotal = contentWidths.Sum();
                    if (contentTotal < tableW - 0.5)
                    {
                        widths = contentWidths;
                        tableW = contentTotal;
                    }
                }
            }

            // 3) 整表测量：能放进一栏（或本来就不限高）时保持单块原子输出
            int fullRowCount = rows.Count + (captionHolder != null ? 1 : 0);
            var fullGrid = NewTableGrid(widths, tableW, fullRowCount);
            int fullRow = 0;
            if (captionHolder != null)
            {
                Grid.SetRow(captionHolder, fullRow++);
                Grid.SetColumn(captionHolder, 0);
                Grid.SetColumnSpan(captionHolder, colCount);
                fullGrid.Children.Add(captionHolder);
            }
            bool fullFirstRow = true;
            foreach (var row in rows)
            {
                foreach (var (holder, cell) in rowHolders[row])
                    AttachTableCell(fullGrid, holder, cell, fullRow, colCount,
                        fullFirstRow, lineBrush);
                fullRow++;
                fullFirstRow = false;
            }
            // 放弃行带重建时，按原始行列/边框把单元格挂回整表网格：
            // 行带测量会临时搬走单元格，跨带合并格还可能被截断 rowspan，
            // 必须还原成最初的单块表格，分页层才能继续按整表原子处理。
            void RestoreFullGrid()
            {
                fullGrid.Children.Clear();
                int row = 0;
                if (captionHolder != null)
                {
                    Grid.SetRow(captionHolder, row++);
                    Grid.SetColumn(captionHolder, 0);
                    Grid.SetColumnSpan(captionHolder, colCount);
                    fullGrid.Children.Add(captionHolder);
                }
                bool first = true;
                foreach (var rowModel in rows)
                {
                    foreach (var (holder, cell) in rowHolders[rowModel])
                        AttachTableCell(fullGrid, holder, cell, row, colCount,
                            first, lineBrush);
                    row++;
                    first = false;
                }
            }
            fullGrid.Measure(new Windows.Foundation.Size(tableW, double.PositiveInfinity));
            double naturalH = fullGrid.DesiredSize.Height;
            App.Trace($"table layout: cols={colCount} rows={rows.Count} h={naturalH:F0} " +
                      $"budget={tableBudget:F0} first={firstBudget:F0} force={forceBanding} " +
                      $"flatten={flatten != null} adapt={adaptiveRebuild != null}");

            // 需要分带：超过整栏高，或分页阶段要求按更小的首带预算强制拆分
            // （短表也可能放不进当前栏剩余空白，需要先拆出可放下的一段）。
            bool needsBanding = limitHeight &&
                (naturalH > tableBudget ||
                 (forceBanding && naturalH > firstBudget + 0.5));
            if (!limitHeight || !needsBanding)
            {
                var paragraph = MakeTableParagraph(fullGrid, tableGap,
                    adaptiveRebuild == null
                        ? null
                        : new TableBandInfo
                        {
                            TableKey = table,
                            BandIndex = 0,
                            CanAdapt = true,
                            Rebuild = adaptiveRebuild,
                            // 解析时已实测：分页阶段复用，避免同一张表被反复整表 Measure
                            MeasuredHeight = naturalH
                        });
                if (anchors != null) RegisterAnchor(table, paragraph, anchors);
                result.Add(paragraph);
                return result;
            }

            // 4) 长表：解除整表网格的父子关系，按不可再分块打包成行带（高度以组装后实测为准）
            fullGrid.Children.Clear();

            // 图片行与其后的说明行在视觉上是一组（图在上、说明在下，逐列对应）。
            // 打包行带时把它们当成不可拆单元：跨页/跨栏只允许在单元边界切分，
            // 否则纯图片行会单独留在上一栏（还可能被首带剩余预算压得很小），
            // 说明文字却跑到下一栏顶部。只有单元本身高于一整栏时才整组等比缩放。
            bool IsImageOnlyRow(TableRowModel row)
            {
                bool hasImage = false;
                foreach (var cell in row.Cells)
                {
                    if (cell.Element.Descendants().Any(e =>
                            e.Name.LocalName is "img" or "image" or "svg"))
                        hasImage = true;
                    if (!string.IsNullOrWhiteSpace(cell.Element.Value)) return false;
                }
                return hasImage;
            }

            var groups = new List<(int Start, int End)>();
            for (int i = 0; i < bodyRows.Count;)
            {
                if (IsImageOnlyRow(bodyRows[i]) && i + 1 < bodyRows.Count &&
                    !IsImageOnlyRow(bodyRows[i + 1]))
                {
                    groups.Add((i, i + 1));
                    i += 2;
                }
                else
                {
                    groups.Add((i, i));
                    i++;
                }
            }

            // 5) 按"组"打包行带：rowspan 不再把相连行锁成不可拆组，切带允许穿过
            //    合并单元格。跨带的合并格在续带中重建，RowSpan 截断到本带覆盖的行数。
            var bands = new List<(int Start, int End, bool Footer)>();
            // 每一带各自的高度预算：首带可能是分页阶段传入的剩余栏高，
            // 单行超高时按该带的预算缩放，才能塞进当前栏剩余空白而不被页底裁切。
            var bandBudgets = new List<double>();
            // 该带是否禁止按"剩余栏高"缩放：图片行+说明行整组放不进当前栏剩余
            // 空间、但能放进一整栏时，保持原尺寸整组落到下一栏，而不是把图片压小。
            var bandKeepTogether = new List<bool>();

            async Task<Border> CreateContinuationHolderAsync(TableCellModel cell)
            {
                if (ContinuationShouldRepeat(cell.Element))
                {
                    // 短标签（如类别名）每带重复，保证续页仍能看出合并格的语义；
                    // 锚点已由首带登记，续接格不再重复登记
                    return await CreateTableCellHolderAsync(
                        cell.Element, cell.IsHeader, baseStyle, bs, imageResolver,
                        depth, css, null, inheritedAlign, CellWidthOf(cell), colH);
                }
                // 图片/长文本在首带已完整显示，续带只保留边框与背景，避免每页重复
                return new Border
                {
                    Background = cell.IsHeader
                        ? ThemeBrush("SubtleFillColorSecondaryBrush") : null,
                    MinHeight = Math.Max(18, bs.FontSize * 1.4)
                };
            }

            async Task<(Grid Visual, double Height)> AssembleBandAsync(
                int bandIndex, int start, int end, bool includeFooter,
                bool includeCaption, bool keep)
            {
                int bodyCount = end >= start ? end - start + 1 : 0;
                int rowCount = (includeCaption ? 1 : 0) + headerRows.Count +
                               bodyCount + (includeFooter ? footerRows.Count : 0);
                var grid = NewTableGrid(widths, tableW, Math.Max(1, rowCount));
                int r = 0;
                if (includeCaption && captionHolder != null)
                {
                    Grid.SetRow(captionHolder, r++);
                    Grid.SetColumn(captionHolder, 0);
                    Grid.SetColumnSpan(captionHolder, colCount);
                    grid.Children.Add(captionHolder);
                }

                bool firstRow = true;
                foreach (var headerRow in headerRows)
                {
                    if (bandIndex == 0)
                    {
                        foreach (var (holder, cell) in rowHolders[headerRow])
                            AttachTableCell(grid, holder, cell, r, colCount,
                                firstRow, lineBrush);
                    }
                    else
                    {
                        // 同一元素不能同时挂在两个父级：重复表头重建可视元素
                        foreach (var cell in headerRow.Cells)
                        {
                            var holder = await CreateTableCellHolderAsync(
                                cell.Element, cell.IsHeader, baseStyle, bs, imageResolver,
                                depth, css, null, inheritedAlign, CellWidthOf(cell), colH);
                            AttachTableCell(grid, holder, cell, r, colCount,
                                firstRow, lineBrush);
                        }
                    }
                    firstRow = false;
                    r++;
                }

                if (bodyCount > 0)
                {
                    // 起点在更早行带、但覆盖本带的合并格：重建 holder 并截断跨度；
                    // 它们都从本带第一行正文开始续接，顶线关闭以免在合并区域内切线。
                    for (int i = 0; i < start; i++)
                    {
                        foreach (var cell in bodyRows[i].Cells)
                        {
                            int cellEnd = i + Math.Max(1, cell.RowSpan) - 1;
                            if (cellEnd < start) continue;
                            int span = Math.Min(cellEnd, end) - start + 1;
                            var holder = await CreateContinuationHolderAsync(cell);
                            AttachTableCell(grid, holder, cell, r, colCount,
                                false, lineBrush, span, false);
                        }
                    }
                    for (int i = start; i <= end; i++)
                    {
                        foreach (var (holder, cell) in rowHolders[bodyRows[i]])
                        {
                            // 合并格只跨本带剩余行，超出部分由下一带的续接格承担
                            int span = Math.Min(Math.Max(1, cell.RowSpan), end - i + 1);
                            AttachTableCell(grid, holder, cell, r, colCount,
                                firstRow, lineBrush, span, null);
                        }
                        firstRow = false;
                        r++;
                    }
                }

                if (includeFooter)
                {
                    foreach (var footerRow in footerRows)
                    {
                        foreach (var (holder, cell) in rowHolders[footerRow])
                            AttachTableCell(grid, holder, cell, r, colCount,
                                firstRow, lineBrush);
                        firstRow = false;
                        r++;
                    }
                }

                // 高度以组装完成后的实测值为准：估算无法反映 rowspan 图片、单元格
                // 内边距与换行，偏小会让行带被页底裁切
                grid.Measure(new Windows.Foundation.Size(tableW, double.PositiveInfinity));
                double h = grid.DesiredSize.Height;
                if (!keep) grid.Children.Clear();
                return (grid, h);
            }

            int packGroup = 0;
            bool isFirstBand = true;
            while (packGroup < groups.Count)
            {
                // 首带按 firstBudget（可能是分页阶段传入的剩余栏高），其余带按整栏预算。
                // 组装后的实测高度已包含表头与 caption，预算按整带比较即可；
                // 若再从预算里扣一次表头高度，每带都会少排一行、提前换栏。
                double bandBudget = isFirstBand ? Math.Min(tableBudget, firstBudget) : tableBudget;
                int bandStart = groups[packGroup].Start;
                int bandEnd = groups[packGroup].End;
                bool keepTogether = bandEnd > bandStart;
                // 先量首组：它放不进当前预算时，本带至少也要包含完整的组，
                // 否则图片行与说明行会被剩余栏高强行切开。
                var firstProbe = await AssembleBandAsync(bands.Count, bandStart, bandEnd,
                    false, isFirstBand, false);
                bool firstGroupFits = firstProbe.Height <= bandBudget + 0.5;
                int lo = packGroup;
                if (firstGroupFits)
                {
                    // 行带高度随组数单调不减，用二分找到当前预算能放下的最远切分点；
                    // 切分点只能落在组边界，组内的图片行与说明行不会被拆开。
                    // 组装后按实测高度判断，避免估算误差造成页底裁切。
                    int hi = groups.Count - 1;
                    while (lo < hi)
                    {
                        int mid = lo + (hi - lo + 1) / 2;
                        var probe = await AssembleBandAsync(bands.Count, bandStart,
                            groups[mid].End, false, isFirstBand, false);
                        if (probe.Height <= bandBudget + 0.5) lo = mid;
                        else hi = mid - 1;
                    }
                }
                bands.Add((bandStart, groups[lo].End, false));
                bandBudgets.Add(bandBudget);
                bandKeepTogether.Add(keepTogether && !firstGroupFits);
                packGroup = lo + 1;
                isFirstBand = false;
            }
            if (bands.Count == 0)
            {
                bands.Add((0, -1, false));
                bandBudgets.Add(Math.Min(tableBudget, firstBudget));
                bandKeepTogether.Add(false);
            }

            // tfoot 只出现在最后一带：放得下就并入最后一带，否则单独成带
            if (footerRows.Count > 0)
            {
                var last = bands[^1];
                bool lastIsFirst = bands.Count == 1;
                var probe = await AssembleBandAsync(bands.Count - 1, last.Start,
                    last.End, true, lastIsFirst, false);
                // 末带若是按剩余栏高重建的首带，表尾并入后也必须仍在该带预算内
                if (probe.Height <= bandBudgets[^1] + 0.5)
                    bands[^1] = (last.Start, last.End, true);
                else
                {
                    bands.Add((0, -1, true));
                    bandBudgets.Add(tableBudget);
                    bandKeepTogether.Add(false);
                }
            }

            // 6) 组装每一带：表头每带重复（仅有首带保留原始元素与锚点），
            //    跨带的合并格由续接格补足，tfoot 只进指定带。
            var paragraphs = new List<Paragraph>(bands.Count);
            for (int bi = 0; bi < bands.Count; bi++)
            {
                var (start, end, includeFooter) = bands[bi];
                bool includeCaption = bi == 0 && captionHolder != null;
                var built = await AssembleBandAsync(bi, start, end, includeFooter,
                    includeCaption, true);
                var grid = built.Visual;
                double bandHeight = built.Height;

                // 分页阶段按剩余栏高重建时，首带必须能按原尺寸放下。
                // 需要等比缩放才塞得下，说明当前栏剩余空白连首行（或首组图片行）
                // 都容不下；此时强行压缩只会把表格文字缩成不可读的小块。
                // 放弃重建、还原整表，让分页层把整表顺延到下一栏/下一页，
                // 当前栏宁可留白，也不裁字、不压字。
                if (forceBanding && bi == 0 && bandHeight > bandBudgets[0] + 0.5)
                {
                    grid.Children.Clear();
                    RestoreFullGrid();
                    App.Trace($"table rebuild abort: first band h={bandHeight:F0} " +
                              $"budget={bandBudgets[0]:F0} — 整表顺延");
                    return result;
                }

                FrameworkElement visual = grid;
                // 缩放后的高度不能超过该带自身预算：重建出的首带预算等于当前栏
                // 剩余空白，若仍按整栏高缩放，行带会再次放不下而被推到下一栏。
                // 图片行+说明行整组不拆的带例外：它本就应该整组落到下一栏，
                // 只有整组本身高于一整栏时才缩到整栏高。
                double bandLimit = bandKeepTogether[bi]
                    ? tableBudget
                    : Math.Min(tableBudget, bandBudgets[bi]);
                if (bandHeight > bandLimit + 0.5)
                {
                    // 该带已连一整栏都排不下，只能等比缩放。文本型两列表格此时
                    // 退化拍平更可读：缩放会把正文压成难以辨认的小字，而拍平后
                    // 每个单元格都是普通段落，由溢出链自然跨栏/跨页。
                    // 图版表格（flatten == null）仍走缩放，图片不能被线性化。
                    // 分页阶段的重建（forceBanding）绝不拍平：它只返回行带列表，
                    // 拍平会把内容写进调用方的 blocks，造成重复内容。
                    if (flatten != null && !forceBanding)
                    {
                        grid.Children.Clear();
                        App.Trace($"table flatten fallback: band={bi} h={bandHeight:F0} " +
                                  $"limit={bandLimit:F0}");
                        await flatten();
                        return result;
                    }
                    // 单行（或表头+表尾）仍高于一栏：只有这一带退化为等比缩放，
                    // 其余行带仍正常跨页
                    visual = new Viewbox
                    {
                        Child = grid,
                        Width = tableW,
                        Height = bandLimit,
                        Stretch = Stretch.Uniform,
                        StretchDirection = StretchDirection.DownOnly,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top
                    };
                }
                if (forceBanding)
                    App.Trace($"table band {bi}: rows={start}..{end} h={bandHeight:F0} " +
                              $"limit={bandLimit:F0} scaled={visual is Viewbox}");

                // 带与带之间不留段距，避免同一栏内的长表出现断缝；
                // 最后一带保留段后距，与普通正文段落节奏一致
                double gap = bi == bands.Count - 1 ? tableGap : 0;
                paragraphs.Add(MakeTableParagraph(visual, gap, new TableBandInfo
                {
                    TableKey = table,
                    BandIndex = bi,
                    // 只有原始解析的首带可自适应；重建后的行带不再二次拆分
                    CanAdapt = bi == 0 && adaptiveRebuild != null,
                    Rebuild = bi == 0 ? adaptiveRebuild : null,
                    // Viewbox 包裹时实际高度就是 bandLimit；否则为组装实测高度。
                    // 分页阶段复用该值，省去 TableRunColumns 与主循环的重复整带 Measure。
                    MeasuredHeight = visual is Viewbox ? bandLimit : bandHeight
                }));
            }

            if (anchors != null && paragraphs.Count > 0)
                RegisterAnchor(table, paragraphs[0], anchors);
            result.AddRange(paragraphs);
            return result;
        }

        /// <summary>表格行带段落：原子 InlineUIContainer，LineStackingStrategy 必须为
        /// MaxHeight，否则分页引擎会按普通文字行高误判页尾放得下而裁切行带。
        /// 重建信息挂在行带可视元素的 Tag 上（Paragraph 在 WinUI 中为密封类）。</summary>
        private static Paragraph MakeTableParagraph(
            FrameworkElement visual, double bottomGap, TableBandInfo? info = null)
        {
            if (info != null) visual.Tag = info;
            return new Paragraph
            {
                Inlines = { new InlineUIContainer { Child = visual } },
                TextAlignment = TextAlignment.Left,
                Margin = new Thickness(0, 0, 0, bottomGap),
                TextIndent = 0,
                LineStackingStrategy = LineStackingStrategy.MaxHeight
            };
        }

        /// <summary>按列宽建立空表格网格：所有行带共用同一套列宽，跨带列线才能对齐。</summary>
        private static Grid NewTableGrid(double[] widths, double tableW, int rowCount)
        {
            var grid = new Grid
            {
                Width = tableW,
                HorizontalAlignment = HorizontalAlignment.Left
            };
            foreach (var w in widths)
                grid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(Math.Max(1, w), GridUnitType.Pixel)
                });
            for (int i = 0; i < rowCount; i++)
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            return grid;
        }

        /// <summary>把单元格容器挂到网格：显式重置行列跨度（元素会在测量网格与行带网格间复用）。
        /// 行带边界穿过合并单元格时，由 rowSpanOverride 截断跨度、topBorderOverride 关闭
        /// 续接格的顶线，避免在合并区域内部画出"合并结束"的横线。</summary>
        private static void AttachTableCell(Grid grid, Border holder, TableCellModel cell,
            int row, int colCount, bool firstRow, Brush? lineBrush,
            int? rowSpanOverride = null, bool? topBorderOverride = null)
        {
            int colSpan = Math.Max(1, Math.Min(cell.ColSpan, colCount - cell.Col));
            ApplyTableCellBorders(holder, cell.Col, colSpan, colCount,
                topBorderOverride ?? firstRow, lineBrush);
            Grid.SetRow(holder, row);
            Grid.SetColumn(holder, cell.Col);
            Grid.SetColumnSpan(holder, colSpan);
            Grid.SetRowSpan(holder, Math.Max(1, rowSpanOverride ?? cell.RowSpan));
            grid.Children.Add(holder);
        }

        /// <summary>
        /// 续带中是否重复显示合并单元格内容：只有不含图片的短文字标签（如类别名）
        /// 才重复，保证每页都能看到语义；图片或长文本在续带留空，避免整表重复膨胀。
        /// </summary>
        private static bool ContinuationShouldRepeat(XElement cellEl)
        {
            if (cellEl.Descendants().Any(e =>
                    e.Name.LocalName is "img" or "image" or "svg"))
                return false;
            var text = cellEl.Value?.Trim();
            return !string.IsNullOrEmpty(text) && text.Length <= 24;
        }

        /// <summary>
        /// 共享单线边框：每格只画左边线与下边线（相邻分隔线由右侧格子的左边线提供），
        /// 最右列额外画右线、行带首行额外画顶线，形成完整的外框；
        /// 被跨格覆盖的位置不生成占位元素，因此合并格内部不会出现伪分隔线。
        /// </summary>
        private static void ApplyTableCellBorders(Border holder, int col, int colSpan,
            int colCount, bool firstRow, Brush? lineBrush)
        {
            if (lineBrush == null)
            {
                // 图版表格（并列图文）通常无边框：不画格线，避免把插图圈成方框
                holder.BorderThickness = new Thickness(0);
                return;
            }
            holder.BorderBrush = lineBrush;
            holder.BorderThickness = new Thickness(
                1,
                firstRow ? 1 : 0,
                col + colSpan >= colCount ? 1 : 0,
                1);
        }

        /// <summary>创建一个单元格容器：富文本按本格列宽排版，图片按格宽夹紧。</summary>
        private static async Task<Border> CreateTableCellHolderAsync(
            XElement cellEl, bool isHeader, Style baseStyle, BookStyle bs,
            Func<string, ImageSizeHint?, Task<Image?>>? imageResolver, int depth, EpubCss? css,
            Dictionary<string, FrameworkElement>? anchors, TextAlignment? inheritedAlign,
            double cellW, double cellH)
        {
            var cellStyle = baseStyle.Clone();
            if (isHeader) cellStyle.Bold = true;
            var decls = css?.Match(cellEl);
            // 单元格文字统一水平居中：图版说明格常被作者 CSS 写成 text-align:justify，
            // 窄格两端对齐后会显得整块文字贴左；正文的左右对齐也不应继承进表格。
            var cellAlign = TextAlignment.Center;
            // 证据：正文的 RichTextBlock 在 ReaderPage 里都设了正文前景画刷，
            // 但单元格这个由解析器独立创建、此前未设 Foreground——WinUI 默认黑色，
            // 深色主题下表格内文字因此变成黑字黑底（截图实锤 (3,3,3)）。
            // 用与正文一致的前景色（夜间浅灰 / 白天深褐），保持观感统一。
            Brush? cellFg = null;
            try
            {
                var fgHex = ReaderSettings.Current.GetThemeColors().Foreground;
                cellFg = ArgbBrush(fgHex);
            }
            catch { cellFg = ThemeBrush("TextFillColorPrimaryBrush"); }
            var rtb = new RichTextBlock
            {
                Foreground = cellFg,
                FontSize = bs.FontSize,
                FontFamily = FontFamilyCache.Get(bs.FontFamily),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = cellAlign,
                IsTextSelectionEnabled = true,
                Padding = CellPaddingOf(cellEl, decls, bs.FontSize),
                // 上下居中：行高由同行最高单元格（常为插图）决定，文字格在其内
                // 垂直居中，避免说明文字顶在格子最上方、下方留出一块空白。
                VerticalAlignment = VerticalAlignment.Center
            };
            await FillCellAsync(cellEl, rtb, cellStyle, bs, imageResolver,
                depth, css, anchors, cellAlign, cellW, cellH);
            return new Border
            {
                Child = rtb,
                Background = CellBackgroundOf(cellEl, decls, isHeader)
            };
        }

        /// <summary>
        /// 单元格内边距：优先作者 CSS 的 padding（<c>td.kindle-cn-table-rn</c> 等常给
        /// 0.5em），未指定时沿用引擎默认的 6/3 紧凑留白。padding 的 em 基准是单元格字号，
        /// 需先解析 td 自身的 font-size（如 0.85em），不能直接用正文字号。
        /// </summary>
        private static Thickness CellPaddingOf(
            XElement cellEl, Dictionary<string, string>? decls, double baseEm)
        {
            double em = baseEm;
            var fs = GetStyleValue(cellEl, "font-size");
            if (string.IsNullOrWhiteSpace(fs) && decls != null)
                decls.TryGetValue("font-size", out fs);
            if (!string.IsNullOrWhiteSpace(fs))
                em = ResolveFontSize(fs!, baseEm) ?? baseEm;

            var raw = GetStyleValue(cellEl, "padding");
            if (string.IsNullOrWhiteSpace(raw) && decls != null)
                decls.TryGetValue("padding", out raw);
            var fallback = new Thickness(6, 3, 6, 3);
            if (string.IsNullOrWhiteSpace(raw)) return fallback;

            var parts = raw.Trim().Split(
                new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length is < 1 or > 4) return fallback;
            var values = new double[parts.Length];
            for (int i = 0; i < parts.Length; i++)
            {
                var len = EpubCss.Length(parts[i], em);
                if (!len.HasValue) return fallback;
                values[i] = len.Value;
            }
            double t, r, b, l;
            switch (values.Length)
            {
                case 1: t = r = b = l = values[0]; break;
                case 2: t = b = values[0]; r = l = values[1]; break;
                case 3: t = values[0]; r = l = values[1]; b = values[2]; break;
                default: t = values[0]; r = values[1]; b = values[2]; l = values[3]; break;
            }
            // 异常大的声明（如误写百分号）不采用，避免把格子撑爆
            if (t < 0 || r < 0 || b < 0 || l < 0 ||
                Math.Max(Math.Max(t, b), Math.Max(l, r)) > em * 3)
                return fallback;
            return new Thickness(l, t, r, b);
        }

        /// <summary>
        /// 单元格背景：优先作者 CSS 的 background-color / background 简写。
        /// 夜间主题下把过亮的底色整体压暗，避免浅灰底 + 夜间浅色文字看不清；
        /// 作者未给底色时表头沿用主题浅色填充（保持原有观感）。
        /// </summary>
        private static Brush? CellBackgroundOf(
            XElement cellEl, Dictionary<string, string>? decls, bool isHeader)
        {
            var raw = GetStyleValue(cellEl, "background-color");
            if (string.IsNullOrWhiteSpace(raw) && decls != null)
                decls.TryGetValue("background-color", out raw);
            if (string.IsNullOrWhiteSpace(raw))
            {
                var shorthand = GetStyleValue(cellEl, "background");
                if (string.IsNullOrWhiteSpace(shorthand) && decls != null)
                    decls.TryGetValue("background", out shorthand);
                raw = BackgroundColorToken(shorthand);
            }

            var brush = ParseCssColor(raw);
            if (brush is SolidColorBrush solid)
            {
                var c = solid.Color;
                if (c.A == 0)
                    brush = null;
                else if (IsDarkReadingTheme() && LuminanceOf(c) > 0.5)
                    brush = new SolidColorBrush(Windows.UI.Color.FromArgb(
                        255,
                        (byte)(c.R * 0.18), (byte)(c.G * 0.18), (byte)(c.B * 0.18)));
            }
            return brush ?? (isHeader ? ThemeBrush("SubtleFillColorSecondaryBrush") : null);
        }

        /// <summary>从 background 简写里挑出颜色 token（跳过 url()/repeat/position 等）。</summary>
        private static string? BackgroundColorToken(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            foreach (var part in raw.Split(
                new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                var token = part.Trim(',');
                if (token.StartsWith("#") || token.StartsWith("rgb", StringComparison.OrdinalIgnoreCase)
                    || NamedColors.ContainsKey(token))
                    return token;
            }
            return null;
        }

        /// <summary>颜色相对亮度（0~1），用于判断作者底色在夜间是否需要压暗。</summary>
        private static double LuminanceOf(Windows.UI.Color c) =>
            (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;

        /// <summary>当前阅读主题是否为夜间（夜间不照搬作者的高亮底色）。</summary>
        private static bool IsDarkReadingTheme()
        {
            try { return ReaderSettings.Current.ThemeIndex == 1; }
            catch { return false; }
        }

        /// <summary>创建 caption 容器：跨满整行、无边框，只出现在首带。</summary>
        private static async Task<Border> CreateTableCaptionAsync(
            XElement caption, Style baseStyle, BookStyle bs,
            Func<string, ImageSizeHint?, Task<Image?>>? imageResolver, int depth, EpubCss? css,
            Dictionary<string, FrameworkElement>? anchors, TextAlignment? inheritedAlign,
            double tableW, double tableH)
        {
            var align = AlignOf(caption, css, inheritedAlign, TextAlignment.Center);
            var rtb = new RichTextBlock
            {
                FontSize = bs.FontSize,
                FontFamily = FontFamilyCache.Get(bs.FontFamily),
                TextWrapping = TextWrapping.Wrap,
                TextAlignment = align,
                IsTextSelectionEnabled = true,
                Padding = new Thickness(0)
            };
            await FillCellAsync(caption, rtb, baseStyle.Clone(), bs, imageResolver,
                depth, css, anchors, align, tableW, tableH);
            return new Border
            {
                Child = rtb,
                Padding = new Thickness(0, 0, 0, 4)
            };
        }

        /// <summary>表格内 &lt;colgroup&gt;/&lt;col&gt; 元素（按文档顺序）。</summary>
        private static List<XElement> TableColElements(XElement table)
        {
            var cols = new List<XElement>();
            foreach (var child in table.Elements())
            {
                if (child.Name.LocalName == "col") cols.Add(child);
                else if (child.Name.LocalName == "colgroup")
                    cols.AddRange(child.Elements().Where(c => c.Name.LocalName == "col"));
            }
            return cols;
        }

        /// <summary>读取单元格/列的 width 属性或内联 style 宽度，换算为 DIP。</summary>
        private static double? TableWidthHint(XElement el, BookStyle bs, double tableW)
        {
            var raw = el.Attribute("width")?.Value;
            if (string.IsNullOrWhiteSpace(raw)) raw = GetStyleValue(el, "width");
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var v = ParseImageLength(raw, bs.FontSize, tableW);
            return v is > 0 ? v : null;
        }

        /// <summary>表格是否有作者显式指定的宽度（属性 / 内联 style / 样式表 / col 宽度）。
        /// 显式定宽的表格不得按内容收窄，否则会破坏整栏宽表（如 width:100% 的对照表）。</summary>
        private static bool HasExplicitTableWidth(
            XElement table, EpubCss? css, BookStyle bs, double tableW)
        {
            if (!string.IsNullOrWhiteSpace(table.Attribute("width")?.Value)) return true;
            if (!string.IsNullOrWhiteSpace(GetStyleValue(table, "width"))) return true;
            var decls = css?.Match(table);
            if (decls != null && decls.TryGetValue("width", out var cssW) &&
                !string.IsNullOrWhiteSpace(cssW) &&
                !cssW.Trim().Equals("auto", StringComparison.OrdinalIgnoreCase))
                return true;
            foreach (var col in TableColElements(table))
                if (TableWidthHint(col, bs, tableW).HasValue) return true;
            return false;
        }

        /// <summary>
        /// 计算表格列宽：colgroup/col 优先，其次首行单元格 width（colspan 时按列均分），
        /// 未指定的列均分剩余宽度，最后归一到表宽。所有行带共用同一套列宽。
        /// </summary>
        private static double[] ComputeTableColumnWidths(
            XElement table, List<TableRowModel> rows, int colCount, BookStyle bs, double tableW)
        {
            var widths = new double[colCount];

            int ci = 0;
            foreach (var col in TableColElements(table))
            {
                int span = Math.Max(1, ParseSpan(col.Attribute("span")?.Value));
                var hint = TableWidthHint(col, bs, tableW);
                for (int k = 0; k < span && ci < colCount; k++, ci++)
                    if (hint.HasValue && widths[ci] <= 0) widths[ci] = hint.Value;
            }

            if (rows.Count > 0)
            {
                foreach (var cell in rows[0].Cells)
                {
                    var hint = TableWidthHint(cell.Element, bs, tableW);
                    if (!hint.HasValue) continue;
                    int span = Math.Max(1, Math.Min(cell.ColSpan, colCount - cell.Col));
                    bool specifiedByCol = false;
                    for (int k = 0; k < span; k++)
                        if (widths[cell.Col + k] > 0) { specifiedByCol = true; break; }
                    if (specifiedByCol) continue;
                    double each = Math.Max(8, hint.Value / span);
                    for (int k = 0; k < span; k++) widths[cell.Col + k] = each;
                }
            }

            int autoCount = widths.Count(w => w <= 0);
            if (autoCount > 0)
            {
                double specified = widths.Where(w => w > 0).Sum();
                double remain = tableW - specified;
                double each = remain > 8 * autoCount
                    ? remain / autoCount
                    : Math.Max(8, tableW * 0.25 / autoCount);
                for (int i = 0; i < colCount; i++)
                    if (widths[i] <= 0) widths[i] = each;
            }

            double total = widths.Sum();
            if (total > 0 && Math.Abs(total - tableW) > 0.5)
            {
                for (int i = 0; i < colCount; i++)
                    widths[i] = widths[i] * tableW / total;
            }
            return widths;
        }

        /// <summary>
        /// 建立逻辑表格行模型：thead/tbody/tfoot 分区、二维列位、按行组截断 rowspan。
        /// 没有 thead 时，把正文开头连续的"表头样式"行（整行 th、CSS/内联加粗、
        /// 空角格等）提升为重复表头；表头块内的 rowspan 不得跨入正文。
        /// </summary>
        private static List<TableRowModel> BuildTableRows(XElement table, EpubCss? css)
        {
            var header = new List<TableRowModel>();
            var body = new List<TableRowModel>();
            var footer = new List<TableRowModel>();

            // 同一个行组（thead/tbody/tfoot，或 table 下的直属 tr）一起放置，
            // 保证 rowspan 只在本行组内生效
            var grouped = new Dictionary<XElement, List<XElement>>();
            var order = new List<XElement>();
            foreach (var tr in TableRowsOf(table))
            {
                var groupEl = tr.Ancestors().FirstOrDefault(a =>
                    a.Name.LocalName is "thead" or "tbody" or "tfoot") ?? table;
                if (!grouped.TryGetValue(groupEl, out var list))
                {
                    list = new List<XElement>();
                    grouped[groupEl] = list;
                    order.Add(groupEl);
                }
                list.Add(tr);
            }

            foreach (var groupEl in order)
            {
                var section = groupEl.Name.LocalName switch
                {
                    "thead" => TableSection.Header,
                    "tfoot" => TableSection.Footer,
                    _ => TableSection.Body
                };
                PlaceTableRows(grouped[groupEl], section,
                    section == TableSection.Header ? header :
                    section == TableSection.Footer ? footer : body);
            }

            if (header.Count == 0 && body.Count > 1)
            {
                // 开头连续的表头样式行都提升（支持多行表头）；至多提升 2 行，
                // 避免把"整表都是 th"的表误当成超多行表头；至少要留下 1 行正文。
                const int MaxPromotedHeaderRows = 2;
                int promote = 0;
                bool sawHeader = false;
                while (promote < Math.Min(body.Count - 1, MaxPromotedHeaderRows))
                {
                    var row = body[promote];
                    if (row.Cells.Count == 0) break;
                    bool rowHasHeader = false;
                    bool allHeaderLike = true;
                    foreach (var cell in row.Cells)
                    {
                        bool headerLike = IsHeaderLikeCell(cell.Element, css);
                        if (!headerLike && !IsEmptyTableCell(cell.Element))
                        {
                            allHeaderLike = false;
                            break;
                        }
                        if (headerLike) rowHasHeader = true;
                    }
                    // 整行空格子（间隔行）不能当表头
                    if (!allHeaderLike || (!sawHeader && !rowHasHeader)) break;
                    sawHeader |= rowHasHeader;
                    promote++;
                }

                // 表头块必须自洽：块内单元格的 rowspan 不能伸进正文行，
                // 否则重复表头时会丢失被合并格覆盖的正文单元格。
                // 从末尾逐行收缩，直到跨度不再越界。
                while (promote > 0)
                {
                    bool crosses = false;
                    for (int i = 0; i < promote && !crosses; i++)
                    {
                        foreach (var cell in body[i].Cells)
                        {
                            if (i + Math.Max(1, cell.RowSpan) - 1 >= promote)
                            {
                                crosses = true;
                                break;
                            }
                        }
                    }
                    if (!crosses) break;
                    promote--;
                }

                if (promote > 0)
                {
                    for (int i = 0; i < promote; i++)
                    {
                        body[i].Section = TableSection.Header;
                        header.Add(body[i]);
                    }
                    body.RemoveRange(0, promote);
                }
            }

            var all = new List<TableRowModel>(header.Count + body.Count + footer.Count);
            all.AddRange(header);
            all.AddRange(body);
            all.AddRange(footer);
            return all;
        }

        /// <summary>
        /// 单元格是否"表头样式"：th、CSS/内联 font-weight 加粗，或整格内容被
        /// b/strong 包裹（Calibre 等工具生成的 td 表头常是这两种写法）。
        /// 含图片的格子不参与，避免把图片行误判成表头。
        /// </summary>
        private static bool IsHeaderLikeCell(XElement cellEl, EpubCss? css)
        {
            if (cellEl.Name.LocalName == "th") return true;
            if (cellEl.Descendants().Any(e =>
                    e.Name.LocalName is "img" or "image" or "svg"))
                return false;

            var inlineBold = EpubCss.Bold(GetStyleValue(cellEl, "font-weight"));
            if (inlineBold.HasValue) return inlineBold.Value;

            var decls = css?.Match(cellEl);
            if (decls != null && decls.TryGetValue("font-weight", out var weight))
            {
                var cssBold = EpubCss.Bold(weight);
                if (cssBold.HasValue) return cssBold.Value;
            }

            // <td><b>标题</b></td>：整格只有加粗行内元素，且没有裸露文本
            var children = cellEl.Elements().ToList();
            return children.Count > 0 &&
                   children.All(e => e.Name.LocalName is "b" or "strong") &&
                   cellEl.Nodes().OfType<XText>().All(t => string.IsNullOrWhiteSpace(t.Value)) &&
                   !string.IsNullOrWhiteSpace(XhtmlHelper.NormalizeText(cellEl.Value));
        }

        /// <summary>空格子（无文字、无图片）：只允许作为表头行的角格参与提升。</summary>
        private static bool IsEmptyTableCell(XElement cellEl) =>
            string.IsNullOrWhiteSpace(XhtmlHelper.NormalizeText(cellEl.Value)) &&
            !cellEl.Descendants().Any(e => e.Name.LocalName is "img" or "image" or "svg");


        /// <summary>把一个行组内的 tr 放置成逻辑行（列位自动跳过已被 rowspan 占据的格子）。</summary>
        private static void PlaceTableRows(List<XElement> trs, TableSection section,
            List<TableRowModel> into)
        {
            var occupied = new Dictionary<(int Row, int Col), TableCellModel>();
            for (int r = 0; r < trs.Count; r++)
            {
                var row = new TableRowModel { Section = section };
                int c = 0;
                foreach (var cellEl in trs[r].Elements().Where(e =>
                             e.Name.LocalName is "td" or "th"))
                {
                    while (occupied.ContainsKey((r, c))) c++;
                    // 列数已到上限：后续单元格丢弃，避免列位越界与网格膨胀
                    if (c >= MaxTableColumns) break;
                    var rowSpanRaw = cellEl.Attribute("rowspan")?.Value?.Trim();
                    int rowSpan = rowSpanRaw == "0"
                        ? Math.Max(1, trs.Count - r)
                        : Math.Max(1, ParseSpan(rowSpanRaw));
                    var cell = new TableCellModel
                    {
                        Element = cellEl,
                        ColSpan = Math.Min(
                            Math.Max(1, ParseSpan(cellEl.Attribute("colspan")?.Value)),
                            MaxTableColumns - c),
                        RowSpan = Math.Min(rowSpan, trs.Count - r),
                        Col = c,
                        IsHeader = section == TableSection.Header ||
                                   cellEl.Name.LocalName == "th"
                    };
                    row.Cells.Add(cell);
                    for (int k = 0; k < cell.ColSpan; k++)
                        occupied[(r, c + k)] = cell;
                    for (int rr = 1; rr < cell.RowSpan; rr++)
                        for (int k = 0; k < cell.ColSpan; k++)
                            occupied[(r + rr, c + k)] = cell;
                    c += cell.ColSpan;
                }
                into.Add(row);
            }
        }

        private static int ParseSpan(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return 1;
            // 容错："2" / "2*"（老式 EPUB）/ 非数字；上限防止畸形值撑爆表格
            var num = new string(raw.Trim().TakeWhile(char.IsDigit).ToArray());
            return int.TryParse(num, out var v) && v > 0
                ? Math.Min(v, MaxTableColumns)
                : 1;
        }

        /// <summary>
        /// 填充一个单元格：含块级子元素时逐块加入单元格 RTB；否则作为单段落收集行内
        /// 富文本（文字 + b/i/a 等行内样式 + 图片）。夹在块之间的零散文本兜底成段。
        /// </summary>
        private static async Task FillCellAsync(
            XElement cellEl, RichTextBlock rtb, Style cellStyle, BookStyle bs,
            Func<string, ImageSizeHint?, Task<Image?>>? imageResolver, int depth, EpubCss? css,
            Dictionary<string, FrameworkElement>? anchors, TextAlignment cellAlign,
            double cellW = 0, double cellH = 0)
        {
            // <br/> 不是块级元素：若把它当块级子元素，单元格会走逐块分支，
            // 而直属文本（<br/> 后的说明文字）只能 Insert(0, ...) 塞到最前，
            // 造成"粗体标题"排在"说明文字"之后（顺序颠倒）。
            // 排除 br 后走行内分支，按节点顺序自然得到 [标签][换行][说明]。
            bool hasBlockChild = cellEl.Elements().Any(c2 =>
                BlockTags.Contains(c2.Name.LocalName) &&
                !c2.Name.LocalName.Equals("br", StringComparison.OrdinalIgnoreCase));
            if (hasBlockChild)
            {
                var cellBlocks = new List<Block>();
                var textBuffer = new System.Text.StringBuilder();
                async Task FlushTextAsync()
                {
                    if (textBuffer.Length == 0) return;
                    var t = XhtmlHelper.NormalizeText(textBuffer.ToString()).Trim();
                    textBuffer.Clear();
                    if (t.Length == 0) return;
                    var tp = MakeParagraph(t, bs, cellAlign);
                    // 单元格自身不是正文 <p>：浏览器里 td 文本没有 text-indent
                    tp.TextIndent = 0;
                    cellBlocks.Add(tp);
                }
                // 按文档顺序输出：直属文本夹在块之间时，必须落在它实际出现的位置，
                // 不能统一 Insert(0)（否则"粗体标题 + 说明文字"会前后颠倒）
                foreach (var node in cellEl.Nodes())
                {
                    if (node is XText xt)
                    {
                        textBuffer.Append(xt.Value);
                    }
                    else if (node is XElement ce)
                    {
                        await FlushTextAsync();
                        await CollectBlockAsync(ce, cellBlocks, cellStyle, bs, imageResolver,
                            depth + 1, cellAlign, css, anchors, cellW, cellH);
                    }
                }
                await FlushTextAsync();
                foreach (var b in cellBlocks) rtb.Blocks.Add(b);
            }
            else
            {
                var p = MakeStyledParagraph(bs, cellAlign);
                // 同上：裸文本放进 td 时不加首行缩进（td 的 CSS 若显式声明
                // text-indent，仍由 ApplyElementBlockCss 覆盖）
                p.TextIndent = 0;
                var inlineStyle = ApplyElementBlockCss(p, cellStyle, cellEl, bs, css, bs.FontSize);
                await AddInlinesAsync(cellEl, p.Inlines, inlineStyle, bs, imageResolver, 0, css, anchors, cellW);
                if (HasContent(p)) rtb.Blocks.Add(p);
            }
            // 空单元格给一个最小空段，保留格子形状
            if (rtb.Blocks.Count == 0)
                rtb.Blocks.Add(new Paragraph { FontSize = bs.FontSize });
            // 单元格内的图片按"本格可用宽度"夹紧：图片解析时只按整栏宽度定尺寸，
            // 窄格里的宽图会撑破格子边框（InlineUIContainer 不裁剪、直接溢出）。
            // 行内小图与独立图段一视同仁，统一在挂进格子前过一遍。
            ClampImagesToWidth(rtb, cellW - rtb.Padding.Left - rtb.Padding.Right - 2);
            // 夹紧之后重设行盒：单元格内的段落不经过 ReaderPage.NormalizeImageBlocks，
            // 只设 MaxHeight 时行盒仍按字体行高推进，图片会压住下一段、在格底被裁。
            ApplyImageLineBox(rtb, bs.LineHeight);
        }

        /// <summary>
        /// 给单元格里「只含图片」的段落补行盒高度。夹紧图片宽度后图片高度会变，
        /// 所以必须在 ClampImagesToWidth 之后调用，行高取夹紧后的实际图高。
        /// 含文字的段落不动：行内小图本就该按文字行高排。
        /// </summary>
        private static void ApplyImageLineBox(RichTextBlock rtb, double minLineHeight)
        {
            foreach (var block in rtb.Blocks)
            {
                if (block is not Paragraph p) continue;
                double maxH = 0;
                bool hasText = false;
                ScanInlines(p.Inlines, ref maxH, ref hasText);
                if (hasText || maxH <= 0) continue;
                p.LineStackingStrategy = LineStackingStrategy.MaxHeight;
                p.LineHeight = minLineHeight > 0 ? Math.Max(maxH, minLineHeight) : maxH;
                p.TextIndent = 0;
            }
        }

        private static void ScanInlines(InlineCollection inlines, ref double maxH, ref bool hasText)
        {
            foreach (var inl in inlines)
            {
                switch (inl)
                {
                    case InlineUIContainer { Child: Image img }:
                        double h = img.Height;
                        if (!double.IsNaN(h) && h > maxH) maxH = h;
                        break;
                    case Run run:
                        if (!string.IsNullOrWhiteSpace(run.Text)) hasText = true;
                        break;
                    case LineBreak:
                        break;
                    case Hyperlink link:
                        ScanInlines(link.Inlines, ref maxH, ref hasText);
                        break;
                    case Span span:
                        // Hyperlink 继承自 Span，必须排在前面，否则该分支不可达
                        ScanInlines(span.Inlines, ref maxH, ref hasText);
                        break;
                    default:
                        // 其它行内元素（含未知类型）保守当成文字：宁可维持原行高，
                        // 也不要给含文字的段落强行撑高行盒。
                        hasText = true;
                        break;
                }
            }
        }

        /// <summary>
        /// 把容器内全部段落的行内图片夹紧到指定可用宽度（只缩不放大，保持宽高比）。
        /// 单元格边距已由调用方从可用宽度中扣除。
        /// </summary>
        private static void ClampImagesToWidth(RichTextBlock rtb, double availWidth)
        {
            if (availWidth <= 8) return;
            foreach (var b in rtb.Blocks)
            {
                if (b is not Paragraph p) continue;
                foreach (var inl in p.Inlines)
                {
                    if (inl is not InlineUIContainer { Child: Image img }) continue;
                    if (double.IsNaN(img.Width) || img.Width <= availWidth) continue;
                    double k = availWidth / img.Width;
                    img.Width = availWidth;
                    if (!double.IsNaN(img.Height) && img.Height > 0)
                        img.Height = Math.Max(1, img.Height * k);
                }
            }
        }

        private static async Task AddInlinesAsync(
            XElement el, InlineCollection inlines, Style style, BookStyle bs,
            Func<string, ImageSizeHint?, Task<Image?>>? imageResolver, int depth, EpubCss? css = null,
            Dictionary<string, FrameworkElement>? anchors = null, double colW = 0,
            bool skipHeadingSubBlocks = false)
        {
            // 连续 <ruby> 合并：拼音书几乎每个汉字一个 <ruby>，逐元素生成
            // InlineUIContainer 时一章会产生数千个容器，是打开拼音章节最耗时的一环。
            // 这里仍先把相邻注音列攒起来（省去逐元素的样式/几何重建），
            // 输出时按「一列一个拼音覆盖层 + 一个原生基字 Run」逐列落盘——
            // 逐列才能保证断行时拼音跟着自己的字走（组级覆盖层会掉在上一行）。
            var rubyCols = new List<RubyColumn>();
            Style? rubyStyle = null;

            void FlushRuby()
            {
                if (rubyCols.Count == 0) return;
                EmitRubyColumns(inlines, rubyCols, rubyStyle!, bs);
                rubyCols.Clear();
                rubyStyle = null;
            }

            foreach (var node in el.Nodes())
            {
                if (node is XText text)
                {
                    FlushRuby();
                    var t = XhtmlHelper.NormalizeText(text.Value);
                    if (t.Length == 0) continue;
                    if (style.EmphasisDot) AddEmphasisColumns(inlines, t, style, bs);
                    else AddTextRun(inlines, t, style);
                }
                else if (node is XElement child)
                {
                    // 行内出现的 <style>/<script> 同样丢弃：否则 <p>文字<script>…</script></p>
                    // 会把脚本源码当成正文 Run 排进段落
                    if (SkipTags.Contains(child.Name.LocalName)) continue;
                    // 标题内的块级子元素由调用方单独成段，这里不再当行内内容收进来
                    if (skipHeadingSubBlocks && IsHeadingSubBlock(child, css)) continue;

                    var tag = child.Name.LocalName.ToLowerInvariant();

                    // 注音元素不是普通行内修饰：先把基字/注音拆成列攒起来，
                    // 连续注音共用同一样式时合并成组。
                    if (tag == "ruby" && depth < MaxInlineDepth)
                    {
                        var (baseText, rtText) = ReadRubyText(child);
                        if (baseText.Length == 0) continue;
                        if (rtText.Length == 0)
                        {
                            // 只有注音标记没有注音内容：退化为普通文字
                            FlushRuby();
                            AddTextRun(inlines, baseText, style);
                            continue;
                        }
                        // 竖排（writing-mode: vertical-rl）：WinUI 的 RichTextBlock
                        // 没有竖排文档模型，逐列覆盖层是按横排几何构造的，照搬会
                        // 产出方向错误的 DOM 且数量上万。降级为行内括号注音，
                        // 读音不丢、仍按横排阅读，同时避免无谓的构造开销。
                        if (style.VerticalWriting)
                        {
                            FlushRuby();
                            AddTextRun(inlines, baseText + "\uFF08" + rtText + "\uFF09", style);
                            continue;
                        }
                        // rubyStyle 只会等于本次调用的 style（FlushRuby 会置回 null），
                        // 旧的「样式不同先 flush」判断永远不成立，已删除。
                        rubyStyle = style;
                        AppendRubyColumns(rubyCols, baseText, rtText);
                        // 只在异常超长连续注音时兜底切组；正常段落会在标点/空格处自然 flush。
                        if (rubyCols.Count >= RubyPendingColumnsMax) FlushRuby();
                        continue;
                    }

                    FlushRuby();

                    // 嵌套过深时压平为纯文本，防止 StackOverflow。
                    // ruby 仍要走 ReadRubyText，否则 <rt> 读音会混进正文。
                    if (depth >= MaxInlineDepth)
                    {
                        var flat = tag == "ruby"
                            ? XhtmlHelper.NormalizeText(ReadRubyText(child).Base)
                            : XhtmlHelper.NormalizeText(child.Value);
                        if (flat.Length > 0) AddTextRun(inlines, flat, style);
                        continue;
                    }

                    switch (tag)
                    {
                        case "br":
                            inlines.Add(new LineBreak());
                            continue;
                        case "img":
                        case "image":
                        {
                            var src = GetImageSrc(child);
                            if (src != null && imageResolver != null)
                            {
                                // 行内小图同样尊重作者指定尺寸：只按原图像素尺寸渲染时，
                                // 高分辨率装饰图会在行内被放大到原图大小
                                var bmp = await imageResolver(src,
                                    GetImageSizeHint(child, bs, css, colW));
                                if (bmp != null)
                                    inlines.Add(new InlineUIContainer { Child = bmp });
                                else
                                    App.Trace($"image dropped (inline): src={src}");
                            }
                            continue;
                        }
                        case "wbr":
                            continue;
                    }

                    // 其余标签都产出一段继承样式，按语义修饰后递归
                    var s = style.Clone();
                    bool quote = false;
                    switch (tag)
                    {
                        // 强调：粗体
                        case "b":
                        case "strong":
                            s.Bold = true;
                            break;
                        // 斜体：强调、术语引用、作品名、定义术语
                        case "i":
                        case "em":
                        case "cite":
                        case "dfn":
                            s.Italic = true;
                            break;
                        // 下划线 / 修订插入
                        case "u":
                        case "ins":
                            s.Underline = true;
                            break;
                        // 删除线 / 修订删除
                        case "s":
                        case "del":
                        case "strike":
                            s.Strike = true;
                            break;
                        // 上标 / 下标：缩小到 70%
                        case "sup":
                        case "sub":
                            s.FontSize = (s.FontSize ?? bs.FontSize) * 0.7;
                            break;
                        // 小号 / 大号文字
                        case "small":
                            s.FontSize = (s.FontSize ?? bs.FontSize) * 0.82;
                            break;
                        case "big":
                            s.FontSize = (s.FontSize ?? bs.FontSize) * 1.15;
                            break;
                        // 行内代码 / 键盘按键 / 程序示例 / 打字机 / 变量：等宽字体
                        case "code":
                        case "kbd":
                        case "samp":
                        case "tt":
                        case "var":
                            s.FontFamily = "Consolas,Courier New";
                            s.FontSize = (s.FontSize ?? bs.FontSize) * 0.9;
                            if (tag == "var") s.Italic = true;
                            break;
                        // 标记/高亮：Run 不支持背景色，用强调色 + 加粗表达高亮
                        case "mark":
                            s.Bold = true;
                            s.Foreground ??= AccentBrush;
                            break;
                        // 超链接：强调色 + 下划线，并把 href 向下传递，
                        // 由 AddTextRun 为每个 Run 包一层可点击的 Hyperlink
                        case "a":
                            s.Underline = true;
                            s.Foreground ??= AccentBrush;
                            if (style.LinkHref == null)
                                s.LinkHref = ReadLinkHref(child);
                            break;
                        // 短引用：自动补中文引号
                        case "q":
                            quote = true;
                            s.Italic = true;
                            break;
                        // span / abbr / font / time / 其余未知标签：仅继承，
                        // 颜色与字体族在下面统一读取元素属性
                        default:
                            break;
                    }

                    // 外部 CSS 类（span class="bold" 等）：在标签语义之后、
                    // 内联 style 属性之前应用
                    var cssDecls = css?.Match(child);
                    ApplyCssToStyle(s, cssDecls, bs, s.FontSize ?? bs.FontSize, css);

                    // 元素自身显式指定的颜色 / 字号优先级最高
                    // （<font color="red">、<span style="color:#xxx;font-size:…">）；
                    // font-family 有意忽略，保证全书字体统一（代码类标签已在上表单独处理）
                    var ownColor = GetElementColor(child);
                    if (ownColor != null) s.Foreground = ownColor;
                    var ownSize = ResolveFontSize(GetStyleValue(child, "font-size") ?? "",
                        s.FontSize ?? bs.FontSize);
                    if (ownSize.HasValue) s.FontSize = ownSize.Value;

                    if (quote) inlines.Add(MakeRun("\u201C", s));
                    // 行内跳转目标（<a name/id>、<span id>）：登记到当前段落（尚未 Add，
                    // blocks.Count 即其索引）
                    var inlineAnchor = child.Attribute("id")?.Value
                        ?? (tag == "a" ? child.Attribute("name")?.Value : null);
                    FrameworkElement? inlineMarker = null;
                    if (anchors != null && !string.IsNullOrWhiteSpace(inlineAnchor))
                    {
                        var key = inlineAnchor!.Trim();
                        if (!anchors.ContainsKey(key))
                        {
                            inlineMarker = CreateAnchorMarker();
                            inlines.Add(new InlineUIContainer { Child = inlineMarker });
                            anchors[key] = inlineMarker;
                        }
                    }
                    await AddInlinesAsync(child, inlines, s, bs, imageResolver, depth + 1, css, anchors, colW,
                        skipHeadingSubBlocks);
                    if (quote) inlines.Add(MakeRun("\u201D", s));
                }
            }

            FlushRuby();
        }

        /// <summary>
        /// 生成一个文字 Run；当前处于 <a href> 内时单独包一层可点击 Hyperlink。
        ///
        /// 关键点：WinUI 的 Hyperlink.Inlines 只允许 Run / Span，
        /// InlineUIContainer（图片、注音列、零尺寸锚点标记）放进去会抛
        /// E_INVALIDARG。所以这里按「每个 Run 各包一层」而不是把整个 <a>
        /// 子树包起来——图片、锚点标记仍留在原 InlineCollection，完全不影响
        /// 原有排版，也不会因为一个图片链接就让整章解析失败。
        /// </summary>
        private static void AddTextRun(InlineCollection inlines, string text, Style style)
        {
            var href = style.LinkHref;
            if (string.IsNullOrEmpty(href))
            {
                inlines.Add(MakeRun(text, style));
                return;
            }
            try
            {
                var link = new Hyperlink();
                // 不设 NavigateUri：设了会由系统直接拉起浏览器，Click 里无法取消。
                // Run 自身已带下划线（case "a"），关掉 Hyperlink 的默认下划线避免叠两道。
                link.UnderlineStyle = UnderlineStyle.None;
                link.Inlines.Add(MakeRun(text, style));
                // 先挂处理器再入树：Attach 若抛异常，catch 只补一份静态文字，
                // 不会出现“Hyperlink 已加入 + catch 再加一份”的重复文本。
                BookLinkRouter.Attach(link, href!, _scopedSourceHref.Value);
                inlines.Add(link);
            }
            catch (Exception ex)
            {
                // 任一环节异常都退回「原来的静态文字」，绝不让整章排版失败
                App.Trace($"hyperlink create failed: {ex.Message}");
                inlines.Add(MakeRun(text, style));
            }
        }

        /// <summary>协议黑名单：这些 href 不生成可点击对象（不执行脚本、不打开本地文件）。</summary>
        private static readonly string[] UnsafeLinkSchemes =
            { "javascript:", "vbscript:", "data:", "file:", "about:", "blob:" };

        /// <summary>读取 <a> 的 href（兼容 xlink:href），过滤危险协议与空链接。</summary>
        private static string? ReadLinkHref(XElement a)
        {
            var href = a.Attribute("href")?.Value
                ?? a.Attribute(XNamespace.Get("http://www.w3.org/1999/xlink") + "href")?.Value;
            if (string.IsNullOrWhiteSpace(href)) return null;
            // XDocument.Parse 已经解过 XML 实体，不能再 HtmlDecode 一次，
            // 否则 href="x?a=&amp;amp;" 会被二次解码成 x?a=&，参数被改变。
            href = href.Trim();
            if (href.Length == 0 || href == "#") return null;
            if (HasUnsafeLinkScheme(href)) return null;
            return href;
        }

        /// <summary>判断 href 是否使用危险协议。比较前先去掉空白与控制字符：
        /// <c>java&amp;#9;script:</c> 经 HtmlDecode 会变成含制表符的
        /// <c>java\tscript:</c>，直接前缀匹配会被绕过。只用于判定，
        /// 返回给调用方的仍是原始 href（相对路径里的空格不能被改写）。</summary>
        private static bool HasUnsafeLinkScheme(string href)
        {
            var compact = new System.Text.StringBuilder(href.Length);
            foreach (var c in href)
            {
                // Format 类字符（零宽空格、ZWJ 等）不是空白，但会被部分解析器
                // 忽略；java\u200Bscript: 这种写法也要按 javascript: 处理。
                if (!char.IsControl(c) && !char.IsWhiteSpace(c) &&
                    char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format)
                    compact.Append(c);
            }
            if (compact.Length == 0) return false;
            var value = compact.ToString();
            foreach (var bad in UnsafeLinkSchemes)
                if (value.StartsWith(bad, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static Run MakeRun(string text, Style style)
        {
            var run = new Run { Text = text };
            if (style.Bold) run.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
            if (style.Italic) run.FontStyle = Windows.UI.Text.FontStyle.Italic;
            // 下划线与删除线可叠加（TextDecorations 是位标志）
            Windows.UI.Text.TextDecorations deco = 0;
            if (style.Underline) deco |= Windows.UI.Text.TextDecorations.Underline;
            if (style.Strike) deco |= Windows.UI.Text.TextDecorations.Strikethrough;
            if (deco != 0) run.TextDecorations = deco;
            if (style.FontSize.HasValue) run.FontSize = style.FontSize.Value;
            if (style.Foreground != null) run.Foreground = style.Foreground;
            if (!string.IsNullOrEmpty(style.FontFamily))
                run.FontFamily = FontFamilyCache.Get(style.FontFamily);
            return run;
        }

        /// <summary>连续注音积累上限：仅防异常超长段，正常会在标点/空格处自动切组。</summary>
        private const int RubyPendingColumnsMax = 64;

        /// <summary>拼音相对正文字号的比例。0.42em 与纸质拼音绘本接近：
        /// 常见 2~4 字母音节基本能落在汉字宽度内，不会逼着正文拉大字距。</summary>
        private const double RubyScale = 0.42;

        /// <summary>一个注音列：基字 + 其上方注音。</summary>
        private readonly record struct RubyColumn(string Base, string Reading);

        /// <summary>
        /// 读取 &lt;ruby&gt; 的基字与注音文本：基字递归收集除 &lt;rt&gt;/&lt;rp&gt; 外的全部
        /// 文本（兼容 &lt;ruby&gt;&lt;span&gt;漢&lt;/span&gt;&lt;rt&gt;kan&lt;/rt&gt;&lt;/ruby&gt; 这类
        /// 没有 &lt;rb&gt;、基字又被内联标签包裹的写法）；&lt;rt&gt; 多段之间用空格连接。
        /// </summary>
        private static (string Base, string Reading) ReadRubyText(XElement ruby)
        {
            string baseText = XhtmlHelper.NormalizeText(CollectRubyBase(ruby)).Trim();

            // 手写遍历：旧版 Where().ToList() + Select() + string.Join() 为每个
            // <ruby> 生成迭代器、List、中间字符串；拼音书一章上万个 ruby。
            var sb = new StringBuilder();
            bool any = false;
            foreach (var e in ruby.Elements())
            {
                if (!string.Equals(e.Name.LocalName, "rt", StringComparison.Ordinal)) continue;
                if (any) sb.Append(' ');
                sb.Append(e.Value);
                any = true;
            }
            string rtText = any ? XhtmlHelper.NormalizeText(sb.ToString()).Trim() : "";
            return (baseText, rtText);
        }

        /// <summary>单次注音组最多生成的列数（每列都要新建 Canvas/TextBlock/多个 Inline）。</summary>
        private const int MaxRubyColumns = 64;
        /// <summary>text-emphasis 与注音一样逐字物化 UI 元素，必须有同级上限。</summary>
        private const int MaxEmphasisColumns = 64;
        private const int MaxEmphasisTextChars = 4096;

        /// <summary>递归收集注音基字文本：跳过 &lt;rt&gt;（注音）与 &lt;rp&gt;（兼容括号）。
        /// 带深度上限，深层嵌套的畸形 ruby 不能触发不可捕获的栈溢出。</summary>
        private static string CollectRubyBase(XElement node, int depth = 0)
        {
            if (depth > MaxInlineDepth) return node.Value;
            var sb = new StringBuilder();
            foreach (var n in node.Nodes())
            {
                if (n is XText t)
                {
                    sb.Append(t.Value);
                }
                else if (n is XElement e)
                {
                    var name = e.Name.LocalName;
                    if (name is "rt" or "rp") continue;
                    sb.Append(CollectRubyBase(e, depth + 1));
                }
            }
            return sb.ToString();
        }

        /// <summary>
        /// 把基字与注音拆成逐字对应的列（注音按空格逐字对应，如「北 京 / běi jīng」）；
        /// 字数对不上时整组一列、居中显示。
        /// </summary>
        private static void AppendRubyColumns(List<RubyColumn> cols, string baseText, string rtText)
        {
            // 超长注音组整组一列：逐字建列会为几十万字创建数百万 UI 元素
            if (baseText.Length > MaxRubyColumns || rtText.Length > 4096)
            {
                cols.Add(new RubyColumn(baseText, rtText));
                return;
            }
            var readings = rtText.Split(new[] { ' ', '\t', '\u00A0' },
                StringSplitOptions.RemoveEmptyEntries);
            // 按 Rune（而非 UTF-16 char）逐字对应：不拆开代理对，也不为
            // 每个基字生成 List<string> + 每字一个临时 string 的迭代器链。
            int baseCount = 0;
            foreach (var _ in baseText.EnumerateRunes()) baseCount++;
            if (readings.Length == baseCount && baseCount > 0)
            {
                int offset = 0, idx = 0;
                foreach (var rune in baseText.EnumerateRunes())
                {
                    int len = rune.Utf16SequenceLength;
                    cols.Add(new RubyColumn(baseText.Substring(offset, len), readings[idx++]));
                    offset += len;
                }
            }
            else
            {
                cols.Add(new RubyColumn(baseText, rtText));
            }
        }

        /// <summary>
        /// 把一列注音输出为「拼音覆盖层 + 原生基字 Run」：
        /// 1) 一个零宽 Canvas（Tag=RubyTag）承载这一列的拼音，挂为 InlineUIContainer：
        ///    容器底边贴正文基线、从基线向上延伸 (0.7+1.0)em，拼音绘制在行盒顶部；
        /// 2) 基字写成真正的 Run，进入 RichTextBlock 文本流——原生可选中/可复制；
        /// 3) 容器与基字之间插 U+2060（WordJoiner），阻止断行把两者拆到两行；
        /// 4) 拼音按「基字实测宽的一半」居中，Canvas.Left = baseW/2 - blockW/2。
        ///    必须逐列一个覆盖层，不能整组一个：整组覆盖层时，一旦该组被栏宽切断、
        ///    后半组落到下一行，拼音仍留在上一行原处（右缘还被裁掉），表现就是
        ///    "换行那几个字没有拼音 / 拼音跑到上一行尾巴"。逐列后拼音永远跟着基字走。
        /// </summary>
        /// <summary>累计构造的注音列数（trace 观测用）。</summary>
        private static long _rubyColumnsBuilt;

        private static void AddRubyColumn(
            InlineCollection inlines, RubyColumn col, Style style, BookStyle bs,
            bool emphasis = false)
        {
            _rubyColumnsBuilt++;
            double em = style.FontSize ?? bs.FontSize;
            string family = string.IsNullOrEmpty(style.FontFamily) ? bs.FontFamily : style.FontFamily!;
            var weight = style.Bold ? Microsoft.UI.Text.FontWeights.Bold
                                    : Microsoft.UI.Text.FontWeights.Normal;
            Brush? fg = style.Foreground;
            var familyObj = FontFamilyCache.Get(family);

            // 拼音区 0.7em 容纳 0.5em 字号自然行高（约 0.67em，不能压紧，否则字形被裁）；
            // 基字区 1.0em 贴底 = 正文基线。傍点用同一覆盖层，字号略大。
            const double RubyLineH = 0.70;
            const double EmphasisScale = 0.55;
            double rubyEm = emphasis ? EmphasisScale : RubyScale;

            // 单个全角基字（日文振假名/中文拼音书里绝大多数列）宽度恒为 1em：
            // 直接给出，省掉每列一次 Rune 枚举与宽度函数调用。代理对高位字符
            // 不会命中 IsFullWidthRune，仍走原测量路径，结果不变。
            double baseW = col.Base.Length == 1 && IsFullWidthRune(col.Base[0])
                ? em
                : MeasureRubyText(col.Base, em, family, weight.Weight);
            double rubyW = MeasureRubyText(col.Reading, em * rubyEm, family, weight.Weight);
            // 拼音块只留极小余量：块宽越接近实际音节宽，相邻两列的拼音才不会叠成
            // 一条连续字母串（块宽比列距大多少，就会盖住邻居多少）。
            double blockW = Math.Max(rubyW + 2, baseW + 2);
            // 列距：像纸质拼音绘本那样，只在长音节确实放不下时把这一列略微撑开；
            // 上限 1.45em，避免"每个汉字之间都拉开半格"的松散发排。
            double pitch = Math.Min(Math.Max(baseW, rubyW) + 1.5, em * 1.45);

            var canvas = new Canvas
            {
                Width = 0,
                Height = em * (RubyLineH + 1.0),
                Tag = RubyTag,
                IsHitTestVisible = false
            };
            var rt = new TextBlock
            {
                Text = col.Reading,
                FontSize = em * rubyEm,
                FontFamily = familyObj,
                FontWeight = weight,
                Width = blockW,
                Height = em * RubyLineH,
                LineHeight = em * RubyLineH,
                LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                TextWrapping = TextWrapping.NoWrap,
                TextAlignment = TextAlignment.Center,
                IsTextSelectionEnabled = false,
                IsHitTestVisible = false
            };
            if (fg != null) rt.Foreground = fg;
            Canvas.SetLeft(rt, baseW * 0.5 - blockW * 0.5);
            // ruby-position: under —— 注音移到基字下方（横排体系下的近似）
            Canvas.SetTop(rt, style.RubyUnder && !emphasis ? em * 1.0 : 0);
            canvas.Children.Add(rt);

            inlines.Add(new InlineUIContainer { Child = canvas });
            // WordJoiner：禁止在覆盖层与基字之间断行，拼音不会与自己的字分开
            inlines.Add(new Run { Text = "\u2060" });
            var run = new Run
            {
                Text = col.Base,
                FontSize = em,
                FontFamily = familyObj,
                FontWeight = weight
            };
            if (fg != null) run.Foreground = fg;
            inlines.Add(run);

            // 零高占位把列距撑到 pitch：宽度差按本列实测汉字宽算，
            // 每列独立计算，不会像整组统一列距那样逐列累积误差。
            double gap = pitch - baseW;
            if (gap > 0.1)
            {
                inlines.Add(new InlineUIContainer
                {
                    Child = new Canvas { Width = gap, Height = 0, IsHitTestVisible = false }
                });
            }
        }

        /// <summary>
        /// 把连续注音列逐列输出（基字为原生 Run、拼音为逐列覆盖层，
        /// 见 <see cref="AddRubyColumn"/>）。列与列之间保持默认断行机会，
        /// 断行时拼音随基字一起换行。
        /// </summary>
        private static void EmitRubyColumns(
            InlineCollection inlines, List<RubyColumn> cols, Style style, BookStyle bs)
        {
            foreach (var col in cols)
                AddRubyColumn(inlines, col, style, bs);
        }

        /// <summary>
        /// text-emphasis-style: dot —— WinUI 的 Run 没有傍点属性，这里复用注音
        /// 覆盖层逐字画一个居中的圆点（横排体系下的近似实现）。只对带 emphasis
        /// 的文本生效，普通章节不增加任何对象。
        /// </summary>
        private static void AddEmphasisColumns(
            InlineCollection inlines, string text, Style style, BookStyle bs)
        {
            // 与 AppendRubyColumns 同理：超长文本逐字生成 Canvas/TextBlock/Run
            // 会耗尽 UI 线程与内存；超限直接退化为普通文本，丢弃装饰但不丢正文。
            if (text.Length > MaxEmphasisTextChars)
            {
                AddTextRun(inlines, text, style);
                return;
            }
            int offset = 0;
            int columns = 0;
            foreach (var rune in text.EnumerateRunes())
            {
                if (columns >= MaxEmphasisColumns)
                {
                    AddTextRun(inlines, text[offset..], style);
                    return;
                }
                int len = rune.Utf16SequenceLength;
                AddRubyColumn(inlines, new RubyColumn(text.Substring(offset, len), "\u2022"),
                    style, bs, emphasis: true);
                offset += len;
                columns++;
            }
        }

        // —— 注音文本宽度测量 ——
        // 旧实现每列（≈每个汉字）调用 2 次 TextBlock.Measure，未命中缓存时走
        // WinRT/DWrite 按字形字体回退，是日文/拼音注音章节最贵的 UI 线程调用。
        // 现在分三层：
        //   ① 全角 CJK 字形宽度恒等于 1em，直接按 Rune 计数换算，零测量、零锁；
        //   ② 其余文本（拉丁拼音音节等）缓存 "宽度 / 字号" 比值，字号不进键，
        //      改字号、切双栏都不会让整章缓存失效；
        //   ③ 极少数新文本才真正 Measure 一次。
        // 缓存与复用的 TextBlock 必须加锁：当前章 + 邻章预热会并发访问。
        private static readonly object _rubyGate = new();
        private static TextBlock? _rubyMeasureTb;
        private static readonly Dictionary<(string Text, string Family, ushort Weight), double>
            _rubyWidthCache = new();
        /// <summary>插入顺序（用于超限时按 FIFO 淘汰最早的 1/4）。</summary>
        private static readonly Queue<(string Text, string Family, ushort Weight)>
            _rubyWidthOrder = new();
        /// <summary>
        /// 比值缓存上限。原为 8192 且超限**整体清空**——拼音书一章就有上千个不重复的
        /// 音节，很容易打满并清空。改为按 FIFO 淘汰 1/4，跨章、跨字号复用。
        /// </summary>
        private const int RubyWidthCacheMax = 65536;

        /// <summary>测量缓存命中/未命中计数（仅用于 trace 观测）。</summary>
        private static long _rubyWidthHits, _rubyWidthMisses;

        /// <summary>CJK / 全角字符：这些字形在等宽全角字体里宽度恒为 1em。</summary>
        private static bool IsFullWidthRune(int cp) =>
            (cp >= 0x1100 && cp <= 0x115F) ||   // 韩文字母
            (cp >= 0x2E80 && cp <= 0xA4CF) ||   // CJK 部首、标点、假名、汉字
            (cp >= 0xAC00 && cp <= 0xD7A3) ||   // 韩文音节
            (cp >= 0xF900 && cp <= 0xFAFF) ||   // CJK 兼容汉字
            (cp >= 0xFE10 && cp <= 0xFE6F) ||   // 全角标点
            (cp >= 0xFF01 && cp <= 0xFF60) ||   // 全角 ASCII / 半角片假名
            (cp >= 0xFFE0 && cp <= 0xFFE6) ||
            (cp >= 0x20000 && cp <= 0x3FFFD);   // CJK 扩展 B~F

        private static double MeasureRubyText(string text, double fontSize, string family, ushort weight)
        {
            if (text.Length == 0 || fontSize <= 0) return 0;

            int fullWidth = 0;
            bool allFullWidth = true;
            foreach (var rune in text.EnumerateRunes())
            {
                if (!IsFullWidthRune(rune.Value)) { allFullWidth = false; break; }
                fullWidth++;
            }
            // 全角基字 / 日文假名注音：宽度与字号严格成正比，无需 WinRT 往返
            if (allFullWidth) return fullWidth * fontSize;

            var key = (text, family, weight);
            lock (_rubyGate)
            {
                if (_rubyWidthCache.TryGetValue(key, out var ratio))
                {
                    _rubyWidthHits++;
                    return ratio * fontSize;
                }
                _rubyWidthMisses++;

                var tb = _rubyMeasureTb ??= new TextBlock();
                tb.Text = text;
                tb.FontSize = fontSize;
                tb.FontFamily = FontFamilyCache.Get(family);
                tb.FontWeight = new Windows.UI.Text.FontWeight { Weight = weight };
                // 不挂树、无限宽实测；结果按字号归一化，供其它字号复用
                tb.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
                double measured = tb.DesiredSize.Width / fontSize;

                if (_rubyWidthCache.Count >= RubyWidthCacheMax)
                {
                    int drop = Math.Max(1, RubyWidthCacheMax / 4);
                    while (drop-- > 0 && _rubyWidthOrder.Count > 0)
                        _rubyWidthCache.Remove(_rubyWidthOrder.Dequeue());
                }
                _rubyWidthCache[key] = measured;
                _rubyWidthOrder.Enqueue(key);
                return measured * fontSize;
            }
        }


        /// <summary>标记注音容器，供段落行高规整识别。</summary>
        private const string RubyTag = "ruby-inline";

        /// <summary>段落内容指纹：供分页层跨「同一章的重复解析」缓存段落实测高度。
        /// 挂在 Paragraph 上随对象回收；只含影响折行与高度的属性与文本。</summary>
        private sealed class FingerprintBox { public string Value = ""; }
        private static readonly ConditionalWeakTable<Paragraph, FingerprintBox> ParagraphFingerprints = new();

        public static string? GetParagraphFingerprint(Block block) =>
            block is Paragraph p && ParagraphFingerprints.TryGetValue(p, out var box)
                ? box.Value
                : null;

        private static void AppendParagraphGeometry(StringBuilder sb, Paragraph p)
        {
            sb.Append(p.FontSize).Append('|').Append(p.LineHeight).Append('|')
              .Append((int)p.LineStackingStrategy).Append('|')
              .Append(p.TextIndent).Append('|').Append((int)p.TextAlignment).Append('|')
              .Append(p.Margin.Left).Append(',').Append(p.Margin.Top).Append(',')
              .Append(p.Margin.Right).Append(',').Append(p.Margin.Bottom).Append('|')
              .Append(p.FontFamily?.Source).Append('|')
              .Append(p.FontWeight.Weight).Append('|');
        }

        /// <summary>
        /// 段落收尾：一次遍历同时完成「段首/段尾行内图片标记」「含注音段落
        /// 行高规整」与「内容指纹」。旧实现各自全量遍历 blocks 一遍，其中行高
        /// 规整还用 p.Inlines.Any(LINQ) 再扫一遍行内元素；拼音书一章有数千段落、
        /// 上万行内元素，合并后省掉一遍完整遍历和每段的委托分配。
        /// </summary>
        private static void FinalizeParagraphs(List<Block> blocks, BookStyle bs)
        {
            // 注音块自然高 1.7em（0.7em 拼音区 + 1.0em 汉字区）；上一行汉字
            // 约 0.12em 下伸部 + 0.1em 呼吸空间 → 1.92em。比旧的 2.0em 少 4%，
            // 一页多容纳约一行，溢出栏数与二分探针次数同比减少。
            const double RubyLineHeightEm = 1.92;

            foreach (var block in blocks)
            {
                if (block is not Paragraph p || p.Inlines.Count == 0) continue;
                Inline? first = null;
                Inline? last = null;
                bool hasText = false;
                bool hasRuby = false;
                var fp = new StringBuilder(128);
                AppendParagraphGeometry(fp, p);
                // 同一段落里连续 Run 的字号/字体/字重几乎总是相同，逐字注音列尤其明显。
                // 几何前缀只在变化时格式化一次并复用：省掉上千个 Run 各自做
                // double/ushort 格式化和长字体名拼接，指纹字符串本身与原来逐字一致，
                // FlowHeightCache 的键与命中行为完全不变。
                string? lastGeometry = null;
                double lastSize = 0;
                string? lastFamily = null;
                ushort lastWeight = 0;
                foreach (var inl in p.Inlines)
                {
                    if (inl is Run r)
                    {
                        double size = r.FontSize;
                        string? family = r.FontFamily?.Source;
                        ushort weight = r.FontWeight.Weight;
                        if (lastGeometry == null || size != lastSize ||
                            !string.Equals(family, lastFamily, StringComparison.Ordinal) ||
                            weight != lastWeight)
                        {
                            lastGeometry = $"T{size}:{family}:{weight}:";
                            lastSize = size;
                            lastFamily = family;
                            lastWeight = weight;
                        }
                        fp.Append(lastGeometry).Append(r.Text).Append('|');
                        if (string.IsNullOrWhiteSpace(r.Text)) continue;
                        hasText = true;
                    }
                    else if (inl is InlineUIContainer iu)
                    {
                        fp.Append('U');
                        if (iu.Child is FrameworkElement fe)
                            fp.Append(fe.Width).Append('x').Append(fe.Height);
                        fp.Append('|');
                        // 1×1 锚点标记不是可见内容，不参与"段首/段尾"判定
                        if (iu.Child is Border) continue;
                        if (iu.Child is FrameworkElement rf && ReferenceEquals(rf.Tag, RubyTag))
                            hasRuby = true;
                    }
                    else fp.Append('O').Append('|');
                    first ??= inl;
                    last = inl;
                }

                if (hasText) // 纯图片段仍按插图独立成段处理
                {
                    bool head = first is InlineUIContainer { Child: Image };
                    bool tail = last is InlineUIContainer { Child: Image };
                    if (head && first is InlineUIContainer { Child: Image hImg })
                    {
                        hImg.Tag = InlineImageIntent;
                        p.TextIndent = 0;
                    }
                    if (tail && last is InlineUIContainer { Child: Image tImg })
                        tImg.Tag = InlineImageIntent;
                }

                if (hasRuby)
                {
                    p.LineStackingStrategy = LineStackingStrategy.MaxHeight;
                    double em = p.FontSize > 0 ? p.FontSize : bs.FontSize;
                    double need = em * RubyLineHeightEm;
                    if (p.LineHeight < need) p.LineHeight = need;
                }

                // 指纹必须包含最终行高（上面可能刚改过）
                fp.Append('#').Append(p.LineHeight).Append('#')
                  .Append((int)p.LineStackingStrategy).Append('#').Append(p.TextIndent);
                var box = ParagraphFingerprints.GetValue(p, static _ => new FingerprintBox());
                box.Value = fp.ToString();
            }
        }

    }

}
