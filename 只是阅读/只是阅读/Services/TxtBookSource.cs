using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;

namespace 只是阅读.Services
{
    /// <summary>TXT 书籍源：自动识别编码（UTF-8 / GB18030），按常见中文分章规则切章。</summary>
    public sealed class TxtBookSource : IBookSource
    {
        // 一级标题：第…章/卷/部/篇/回/集、序跋类、Chapter N、N、标题
        private static readonly Regex ChapterPattern = new(
            "^\\s*(第[零〇一二三四五六七八九十百千万0-9０-９]+[章卷回部篇集][^\\n]{0,40}|楔子|序章|序言|前言|引子|尾声|后记|番外[^\\n]{0,30}|Chapter\\s+\\d+[^\\n]{0,40}|\\d{1,4}[、\\.．]\\s*[^\\n]{1,40})\\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        // 二级标题（小节）：第…节、多级编号（1.1 / 2.3.1）、§N
        private static readonly Regex SectionPattern = new(
            "^\\s*(第[零〇一二三四五六七八九十百千万0-9０-９]+节[^\\n]{0,40}|\\d{1,3}(?:\\.\\d{1,3})+[、\\.．]?\\s*[^\\n]{0,40}|§\\s*\\d+[^\\n]{0,40})\\s*$",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);

        private class TxtChapter
        {
            public string Title = "";
            public bool IsSection;
            public List<string> Lines = new();
        }

        private readonly List<TxtChapter> _chapters = new();
        private readonly List<TocEntry> _toc = new();
        // 可热更新：字号/字体/行距变化时由 ReaderPage 直接更新，无需重新读文件分章
        private BookStyle _style;

        static TxtBookSource()
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        }

        private TxtBookSource(BookStyle style)
        {
            _style = style;
        }

        /// <summary>导入的 TXT 上限：整本会被解码为字符串再分章，峰值内存约为文件的数倍。</summary>
        private const long MaxTxtBytes = 64L * 1024 * 1024;

        public static async Task<TxtBookSource> OpenAsync(string path, BookStyle style)
        {
            var info = new FileInfo(path);
            if (info.Exists && info.Length > MaxTxtBytes)
                throw new InvalidDataException("TXT 文件过大（上限 64 MB）");
            var bytes = await File.ReadAllBytesAsync(path);
            // 二次校验：FileInfo 拿不到 Length（StorageFile 缓存、符号链接、刚被替换）
            // 时上面的上限形同虚设，这里至少拦住后续「解码 + 分章」的内存翻倍
            if (bytes.LongLength > MaxTxtBytes)
                throw new InvalidDataException("TXT 文件过大（上限 64 MB）");
            var src = new TxtBookSource(style);
            // 编码探测（整文件 GetString）与分章正则是纯 CPU 大段（大 TXT 可达
            // 数百万字），统一放到线程池：无论调用方是否已包 Task.Run，
            // 都不会在 UI 线程执行
            await Task.Run(() =>
            {
                var text = Decode(bytes);
                src.SplitChapters(text);
            });
            return src;
        }

        private static string Decode(byte[] bytes)
        {
            // BOM 优先
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            // UTF-32 BOM 的前两字节与 UTF-16LE 完全相同，必须先判 4 字节形式，
            // 否则整本 UTF-32LE TXT 会被按 UTF-16LE 解成满屏 \0 与乱码。
            if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE &&
                bytes[2] == 0x00 && bytes[3] == 0x00)
                return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
            if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 &&
                bytes[2] == 0xFE && bytes[3] == 0xFF)
                return new UTF32Encoding(bigEndian: true, byteOrderMark: true)
                    .GetString(bytes, 4, bytes.Length - 4);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
            // 无 BOM 的 UTF-16 启发式：按字节奇偶位置的 0 分布判断（英文/数字为主的
            // TXT 极明显；纯中文无 0 字节，无法可靠区分，仍走下面的 UTF-8 探测）
            if (LooksLikeUtf16(bytes, evenZero: true))
                return Encoding.BigEndianUnicode.GetString(bytes);
            if (LooksLikeUtf16(bytes, evenZero: false))
                return Encoding.Unicode.GetString(bytes);
            // 严格 UTF-8 必须在 CJK-UTF16 启发式之前：UTF-8 自带合法性校验，
            // 是唯一能「正向确认」的编码。反过来做的话，纯中文 UTF-8（三字节
            // E4-E9/80-BF/80-BF）的 CJK 码位比例正好卡在 pairs/3 阈值上，
            // 整本正常书会被当成 UTF-16 解成乱码。零字节判定已在上方排除了
            // 无 BOM 的 UTF-16 英文，这里不会误吃 "H\0e\0l\0l\0o\0"。
            try
            {
                var strict = new UTF8Encoding(false, true);
                return strict.GetString(bytes);
            }
            catch (DecoderFallbackException) { }

            // 纯中文 UTF-16 没有 0 字节、也不是合法 UTF-8：按 CJK 码位分布再判一次
            if (LooksLikeCjkUtf16(bytes, out bool littleEndian))
                return (littleEndian ? Encoding.Unicode : Encoding.BigEndianUnicode).GetString(bytes);

            try
            {
                return Encoding.GetEncoding("GB18030").GetString(bytes);
            }
            catch (Exception ex)
            {
                App.Trace($"GB18030 decode unavailable: {ex.GetType().Name}: {ex.Message}");
                return Encoding.UTF8.GetString(bytes);
            }
        }

        /// <summary>
        /// 无 BOM UTF-16 探测：UTF-16LE 时高字节（奇数位）通常为 0，UTF-16BE 时
        /// 低字节（偶数位）为 0。只在样本足够且一侧 0 占比压倒性时才认定，
        /// 避免把普通单字节编码误判成 UTF-16。
        /// </summary>
        private static bool LooksLikeUtf16(byte[] bytes, bool evenZero)
        {
            int pairs = Math.Min(bytes.Length / 2, 4096);
            if (pairs < 8) return false;
            int zeroTarget = 0;
            int zeroOther = 0;
            int start = evenZero ? 0 : 1;
            int other = evenZero ? 1 : 0;
            for (int i = 0; i < pairs; i++)
            {
                if (bytes[i * 2 + start] == 0) zeroTarget++;
                if (bytes[i * 2 + other] == 0) zeroOther++;
            }
            return zeroTarget >= pairs * 6 / 10 && zeroOther <= pairs / 10;
        }

        /// <summary>
        /// 无 BOM 且 0 字节很少的纯中文 UTF-16 判定：按两个字节序统计 CJK 码位占比，
        /// 同时用低字节比例排除普通 ASCII/UTF-8 文本（它们的字节对偶尔也会落在 CJK 区间）。
        /// </summary>
        private static bool LooksLikeCjkUtf16(byte[] bytes, out bool littleEndian)
        {
            littleEndian = true;
            if (bytes.Length < 32 || bytes.Length % 2 != 0) return false;
            int pairs = Math.Min(bytes.Length / 2, 2048);
            int leCjk = 0, beCjk = 0, low = 0;
            for (int i = 0; i < pairs; i++)
            {
                int a = bytes[i * 2], b = bytes[i * 2 + 1];
                if (a < 0x80) low++;
                if (b < 0x80) low++;
                int le = a | (b << 8), be = (a << 8) | b;
                if (le is >= 0x4E00 and <= 0x9FFF) leCjk++;
                if (be is >= 0x4E00 and <= 0x9FFF) beCjk++;
            }
            // 普通 ASCII / UTF-8 英文几乎全是单字节，直接排除
            if (low > pairs * 14 / 10) return false;
            if (Math.Max(leCjk, beCjk) < pairs / 3) return false;
            littleEndian = leCjk >= beCjk;
            return true;
        }

        /// <summary>
        /// 按行拆分（\r\n / \r / \n 均视为换行），语义与
        /// <c>text.Replace("\r\n","\n").Replace('\r','\n').Split('\n')</c> 完全一致，
        /// 但不产生两份整串中间结果和一个巨型 string[]——64MB 的 TXT 光这两步
        /// 就要额外吃约 300MB 峰值内存。
        /// </summary>
        private static IEnumerable<string> EnumerateLines(string text)
        {
            int start = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\n')
                {
                    yield return text[start..i];
                    start = i + 1;
                }
                else if (c == '\r')
                {
                    yield return text[start..i];
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    start = i + 1;
                }
            }
            // 与 Split 一致：末尾即使为空也产出一个空段
            yield return text[start..];
        }

        private void SplitChapters(string text)
        {
            var lines = EnumerateLines(text);
            TxtChapter current = new() { Title = "正文开始" };
            // 是否已经遇到过标题行：用于区分“文件开头的第一个标题”与“紧随上一标题的
            // 连续标题”。后者常见于“第X卷 卷名”下一行紧跟“第Y章 章名”——
            // 旧逻辑只看当前单元有无正文行，连续标题时会用章名直接覆盖卷名且不留单元，
            // 卷名便从目录中消失。
            bool seenHeading = false;
            foreach (var raw in lines)
            {
                var line = raw.TrimEnd();
                // 先判一级章标题，再判二级小节标题，避免“第…节”被章规则抢先匹配
                bool isChapter = line.Trim().Length <= 42 && ChapterPattern.IsMatch(line);
                bool isSection = !isChapter && line.Trim().Length <= 42 && SectionPattern.IsMatch(line);
                if (isChapter || isSection)
                {
                    var title = line.Trim();
                    // 首个标题之前若已有实质正文（楔子式开篇），正文仍归“正文开始”单元；
                    // 只有空行不算正文，首个标题可直接认领初始单元（并清掉前导空行）
                    bool hasBodyText = current.Lines.Exists(l => l.Trim().Length > 0);
                    if (seenHeading || hasBodyText)
                    {
                        // 闭合上一单元：即使它还没有正文（卷/部标题独立成单元），
                        // 也必须保留，不能让新标题覆盖它的名字
                        _chapters.Add(current);
                        current = new TxtChapter { Title = title, IsSection = isSection };
                    }
                    else
                    {
                        // 文件开头（允许前面有若干空行）的第一个标题：直接作为首个单元标题
                        current.Lines.Clear();
                        current.Title = title;
                        current.IsSection = isSection;
                    }
                    seenHeading = true;
                }
                else
                {
                    current.Lines.Add(line);
                }
            }
            _chapters.Add(current);

            // 若整本只有一章但很长，按固定行数切段，保证分页性能
            if (_chapters.Count == 1 && _chapters[0].Lines.Count > 400)
            {
                var all = _chapters[0].Lines;
                _chapters.Clear();
                for (int i = 0; i < all.Count; i += 300)
                {
                    var c = new TxtChapter { Title = $"第 {_chapters.Count + 1} 部分" };
                    c.Lines.AddRange(all.GetRange(i, Math.Min(300, all.Count - i)));
                    _chapters.Add(c);
                }
            }

            // 小节只有在其之前出现过一级章标题时才缩进为二级，否则按一级展示
            bool seenTopChapter = false;
            for (int i = 0; i < _chapters.Count; i++)
            {
                var ch = _chapters[i];
                var title = ch.Title;
                if (string.IsNullOrWhiteSpace(title)) title = $"第 {i + 1} 部分";
                var level = ch.IsSection && seenTopChapter ? 1 : 0;
                if (!ch.IsSection) seenTopChapter = true;
                _toc.Add(new TocEntry { Title = title, Level = level, ChapterIndex = i });
            }
        }

        public string Title => "";
        public string Author => "";
        public int ChapterCount => _chapters.Count;
        public IReadOnlyList<TocEntry> Toc => _toc;

        /// <summary>热更新排版样式：下一次章节取段即生效，不重新读文件/分章。</summary>
        public void UpdateStyle(BookStyle style) => _style = style;

        public string GetChapterTitle(int chapterIndex) =>
            (uint)chapterIndex < (uint)_chapters.Count ? _chapters[chapterIndex].Title : "";

        public Task<ChapterContent> GetChapterBlocksAsync(int chapterIndex, double maxImageWidth,
            double maxImageHeight, double rasterizationScale = 1.0,
            double tableHeight = double.NaN, CancellationToken ct = default,
            int maxTopLevelNodes = int.MaxValue)
        {
            // 本方法同步构造 UI 对象但返回 Task：取消必须表现为 canceled Task，
            // 而不是从方法体同步抛 OperationCanceledException，否则与 EPUB 书源
            // 的 await/取消语义不一致。
            if (ct.IsCancellationRequested) return Task.FromCanceled<ChapterContent>(ct);
            // 0 或负数预算会让首屏返回空 Blocks 并误报「后面还有内容」
            maxTopLevelNodes = Math.Max(1, maxTopLevelNodes);
            var blocks = new List<Block>();
            // 与 EPUB 书源遵守同一契约：首屏先构造一批顶层块，余下内容用
            // HasMoreTopLevel 标记，由阅读页随后整章补齐。纯文字短章（行数/字数
            // 有限）直接整章构造，避免前缀解析后再整章重排把同一批段落排两遍。
            bool hasMore = false;
            if ((uint)chapterIndex < (uint)_chapters.Count)
            {
                var chapter = _chapters[chapterIndex];

                // 纯文字短章首屏直接整章构造：每行只是一个 Paragraph，
                // 一次建完比「前缀 + 350ms 后整章重排」把同一批段落排两遍更快。
                // 超长章节仍走前缀快路径，避免首屏等待几千个段落。
                int effectiveMax = maxTopLevelNodes;
                if (maxTopLevelNodes != int.MaxValue && IsCheapTextChapter(chapter))
                    effectiveMax = int.MaxValue;

                if (effectiveMax > 0)
                {
                    blocks.Add(new Paragraph
                    {
                        Inlines = { new Run { Text = chapter.Title, FontWeight = Microsoft.UI.Text.FontWeights.Bold } },
                        FontSize = _style.FontSize * 1.35,
                        FontFamily = FontFamilyCache.Get(_style.FontFamily),
                        LineHeight = _style.FontSize * (_style.LineSpacing + 0.2),
                        LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                        Margin = new Thickness(0, 0, 0, _style.ParagraphGap + _style.FontSize * 0.55)
                    });
                }

                int lineNo = 0;
                foreach (var line in chapter.Lines)
                {
                    // 大 TXT 单章可达数万行：周期性响应取消，避免离页后仍在构造；
                    // 返回 canceled Task 而非同步抛异常，保持 Task 契约一致
                    if ((++lineNo & 0xFF) == 0 && ct.IsCancellationRequested)
                        return Task.FromCanceled<ChapterContent>(ct);
                    var t = line.Trim();
                    if (t.Length == 0) continue;
                    // 单行超长（无换行的网文/日志转 TXT）不能整行塞进一个 Paragraph：
                    // 几千字的单个文本块会让测量与排版一次处理巨量文本。按句读/空白
                    // 拆成多个段落，文字内容与顺序保持不变，首段保留首行缩进。
                    bool firstChunk = true;
                    foreach (var chunk in SplitLongLine(t))
                    {
                        if (blocks.Count >= effectiveMax) { hasMore = true; break; }
                        blocks.Add(MakeBodyParagraph(chunk, firstChunk));
                        firstChunk = false;
                    }
                    if (hasMore) break;
                }
            }
            return Task.FromResult(new ChapterContent { Blocks = blocks, HasMoreTopLevel = hasMore });
        }

        public Task<string> GetChapterPlainTextAsync(int chapterIndex,
            CancellationToken ct = default)
        {
            // 与 GetChapterBlocksAsync 一致：取消表现为 canceled Task，不在调用处同步抛出。
            if (ct.IsCancellationRequested) return Task.FromCanceled<string>(ct);
            if ((uint)chapterIndex >= (uint)_chapters.Count) return Task.FromResult("");
            var lines = _chapters[chapterIndex].Lines;
            // 大章 Join 会在调用线程一次性分配整章字符串（书签摘要只取前几十字，
            // 估算表也会逐章调用）。行数多时丢给线程池，避免卡住 UI 线程。
            if (lines.Count >= 512)
                return Task.Run(() => string.Join(" ", lines), ct);
            var text = string.Join(" ", lines);
            if (ct.IsCancellationRequested) return Task.FromCanceled<string>(ct);
            return Task.FromResult(text);
        }

        /// <summary>首屏整章构造的上限：超过后仍走前缀+后台补齐，
        /// 避免大 TXT 单章（数万行）在首屏一次性建出上万个 Paragraph。</summary>
        private const int CheapChapterLines = 1200;
        private const int CheapChapterChars = 120_000;

        private static bool IsCheapTextChapter(TxtChapter chapter)
        {
            if (chapter.Lines.Count > CheapChapterLines) return false;
            int chars = 0;
            foreach (var line in chapter.Lines)
            {
                chars += line.Length;
                if (chars > CheapChapterChars) return false;
            }
            return true;
        }

        /// <summary>单行超过该字符数时按句读/空白拆分，避免生成单个巨型 Paragraph。</summary>
        private const int MaxLineChunk = 2000;

        /// <summary>正文段落：同一逻辑行拆出的后续段不再重复首行缩进。</summary>
        private Paragraph MakeBodyParagraph(string text, bool firstChunk) => new Paragraph
        {
            Inlines = { new Run { Text = text } },
            FontSize = _style.FontSize,
            FontFamily = FontFamilyCache.Get(_style.FontFamily),
            LineHeight = _style.LineHeight,
            LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
            TextIndent = firstChunk ? _style.FontSize * 2 : 0,
            Margin = new Thickness(0, 0, 0, _style.ParagraphGap)
        };

        /// <summary>把超长行拆成每块 ≤ <see cref="MaxLineChunk"/> 字符的片段：
        /// 从上限往回找最近的句读/空白切分（至少保留一半长度），找不到则硬切。
        /// 所有片段顺序拼接与原文一致（仅行首尾 Trim 会去掉空白）。</summary>
        private static IEnumerable<string> SplitLongLine(string line)
        {
            if (line.Length <= MaxLineChunk)
            {
                yield return line;
                yield break;
            }
            int start = 0;
            while (start < line.Length)
            {
                if (line.Length - start <= MaxLineChunk)
                {
                    yield return line[start..];
                    yield break;
                }
                int limit = start + MaxLineChunk;
                int cut = limit;
                for (int i = limit; i > start + MaxLineChunk / 2; i--)
                {
                    if (IsChunkBoundary(line[i - 1])) { cut = i; break; }
                }
                yield return line[start..cut];
                start = cut;
            }
        }

        private static bool IsChunkBoundary(char c) =>
            c is '。' or '！' or '？' or '；' or '…' or '，' or '、' or
                 '.' or '!' or '?' or ';' or ',' or ' ' or '\t';

        public void Dispose()
        {
            // TXT 打开时全书正文按章行列表常驻，大 TXT 可达数十 MB；
            // 离开阅读页立即释放，不等 GC
            _chapters.Clear();
            // 目录也一并清空：否则 Dispose 后 ChapterCount 为 0 而 Toc 仍返回完整目录，
            // 状态不自洽（GetChapterTitle 会返回空串）
            _toc.Clear();
        }
    }
}
