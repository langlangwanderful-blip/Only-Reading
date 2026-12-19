using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace 只是阅读.Services.Epub
{
    /// <summary>
    /// EPUB 解析器：解析 container.xml / OPF / NCX / NAV，提取元数据、目录、章节内容与封面。
    /// </summary>
    public sealed class EpubBook : IDisposable
    {
        private static readonly XNamespace OpfNs = "http://www.idpf.org/2007/opf";
        private static readonly XNamespace DcNs = "http://purl.org/dc/elements/1.1/";
        private static readonly XNamespace NcxNs = "http://www.daisy.org/z3986/2005/ncx/";

        // —— 解码热路径：每读一个章节/样式表都要做一次编码探测 ——
        // 旧的 Encoding.RegisterProvider 每章调用一次、正则每次动态 Match，
        // 日文 Shift_JIS/EUC-JP、中文 GBK 书还要反复 GetEncoding。
        private static readonly Regex EncodingDeclRegex = new(
            @"(?:encoding|charset)\s*=\s*[""']?\s*([A-Za-z0-9._:-]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        /// <summary>编码声明只在 XML 声明 / meta 标签里有效：正文中的
        /// "charset=xxx" 文本（代码示例、自定义属性）不能决定整章编码。</summary>
        private static readonly Regex EncodingTagRegex = new(
            @"<\?xml[^>]*\?>|<meta\b[^>]*>",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        /// <summary>CSS 的标准编码声明 @charset "GBK";（没有等号）。</summary>
        private static readonly Regex CssCharsetRegex = new(
            @"@charset\s+[""']?\s*([A-Za-z0-9._:-]+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
        private static readonly Dictionary<string, Encoding> LegacyEncodings =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly object EncodingGate = new();
        private static int _encodingProviderRegistered;
        private static readonly UTF8Encoding Utf8Tolerant = new(false, false);

        /// <summary>目录标题提取正则：旧版每次用插值动态构造 3 个未编译正则，
        /// 千章书开书时逐章调用，改为静态编译。</summary>
        private static readonly Regex[] ChapterLabelPatterns =
        {
            new(@"<title\b[^>]*>(.*?)</title>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled),
            new(@"<h1\b[^>]*>(.*?)</h1>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled),
            new(@"<h2\b[^>]*>(.*?)</h2>",
                RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.Compiled),
        };

        /// <summary>
        /// 一个独立的「文件流 + ZipArchive + 访问门」三元组。ZipArchive 非线程安全且
        /// 内部共享一个可定位流，无法并发解压；为让多张图片的解压真正并行，这里为
        /// 同一个 epub 文件开多个句柄（FileShare.Read），每个句柄自带一把门。
        /// </summary>
        private sealed class ZipHandle : IDisposable
        {
            public FileStream Stream = null!;
            public ZipArchive Zip = null!;
            public readonly SemaphoreSlim Gate = new(1, 1);
            private int _disposeRequested;
            internal int ReleaseAttempts;
            /// <summary>底层 ZipArchive/FileStream 已被释放：即使 Gate 里还有许可，
            /// 也绝不能再把该句柄租给新的读取任务。</summary>
            internal volatile bool Released;

            public void Dispose()
            {
                // 幂等：OpenHandle 的失败路径与 EpubBook.Dispose 可能先后触发同一次释放。
                if (Interlocked.Exchange(ref _disposeRequested, 1) != 0) return;
                // 空闲句柄立即同步释放：正常路径零等待、零额外线程开销。
                // 旧实现这里固定 Gate.Wait(200)，每次 Dispose 最多白等 200ms。
                if (Gate.Wait(0))
                {
                    ReleaseCore();
                    return;
                }
                // 仍有在途解压：旧实现等 200ms 拿不到门就直接 return，把 FileStream /
                // ZipArchive 丢给 GC；Windows 上文件句柄会长期不释放，删书、覆盖、目录
                // 迁移都会失败。改为交给后台队列延迟释放：既不打断在途读取，
                // 也保证句柄最终被真正关闭。
                HandleReleaser.Enqueue(this);
            }

            internal void ReleaseCore()
            {
                Released = true;
                try { Zip?.Dispose(); } catch { }
                try { Stream?.Dispose(); } catch { }
                // 不 Dispose Gate：在途租借方 finally 里仍会 Release，提前 Dispose 会抛
                // ObjectDisposedException。SemaphoreSlim 极小，留给 GC 回收即可。
                try { Gate.Release(); } catch { }
            }
        }

        /// <summary>
        /// 延迟释放队列：单个低优先级后台线程串行等待在途解压结束，再关闭文件句柄。
        /// 只有「Dispose 时恰好仍有读取在进行」才会启动线程；空闲时阻塞在事件上，
        /// 不轮询、不占 CPU。在途读取超时后不会丢弃句柄，而是退避后继续重试，
        /// 保证句柄最终一定被真正关闭。
        /// </summary>
        private static class HandleReleaser
        {
            private static readonly ConcurrentQueue<ZipHandle> Queue = new();
            private static readonly AutoResetEvent Signal = new(false);
            private static int _workerStarted;
            private const int MaxAttempts = 12;

            internal static void Enqueue(ZipHandle handle)
            {
                Queue.Enqueue(handle);
                Signal.Set();
                if (Interlocked.CompareExchange(ref _workerStarted, 1, 0) == 0)
                {
                    var thread = new Thread(Loop)
                    {
                        IsBackground = true,
                        Name = "YueduZipHandleReleaser",
                        Priority = ThreadPriority.BelowNormal
                    };
                    thread.Start();
                }
            }

            private static void Loop()
            {
                while (true)
                {
                    try
                    {
                        if (!Queue.TryDequeue(out var handle))
                        {
                            Signal.WaitOne(1000);
                            continue;
                        }
                        if (handle.Gate.Wait(2000))
                        {
                            handle.ReleaseCore();
                            continue;
                        }
                        // 绝不因为超过重试次数就丢弃句柄：那会让 ZipArchive/FileStream
                        // 永久泄漏，导致删书、目录迁移失败。超过阈值后只降频重试。
                        int attempts = Interlocked.Increment(ref handle.ReleaseAttempts);
                        if (attempts == MaxAttempts)
                            App.Trace("EpubBook: zip handle still busy after deferred release limit; keep retrying");
                        if (attempts >= MaxAttempts)
                            Thread.Sleep(1000);
                        Queue.Enqueue(handle);
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"EpubBook: deferred handle release failed: {ex.Message}");
                        try { Signal.WaitOne(200); } catch { }
                    }
                }
            }
        }

        private readonly string _filePath;
        private readonly string _opfDir;
        /// <summary>句柄池保护锁：池扩容、租借下标与释放都在此锁内串行。</summary>
        private readonly object _poolGate = new();
        private readonly List<ZipHandle> _handles = new();
        /// <summary>已释放标记：此后不再接受新的句柄租借/扩容，避免向已清空的池里加句柄。</summary>
        private volatile bool _disposed;
        private int _rr;
        /// <summary>句柄池上限：够跑满解压流水线，又不至于占太多文件句柄。
        /// zip 解压是 CPU 密集活，并行度直接决定图多章节「尺寸预取 / 解码预读」的
        /// 吞吐上限；桌面端文件句柄充裕，取 8 路。</summary>
        private const int MaxHandles = 8;

        /// <summary>zip 内路径（规范化：反斜杠转正斜杠）→ 条目真实 FullName 的映射。
        /// 首次访问时构建一次，之后 FindEntry 是 O(1)，不再对 Entries 做线性扫描。</summary>
        private Dictionary<string, string>? _entryNameMap;
        /// <summary>大小写不同但指向不同条目的路径：大小写兜底必须禁用，避免取错资源。</summary>
        private readonly HashSet<string> _ambiguousEntryNames =
            new(StringComparer.OrdinalIgnoreCase);

        /// <summary>图片原始像素尺寸表：zip 内路径 → (宽, 高)。整书级缓存，
        /// 跨章节、跨重排复用——改字号/边距/栏宽都不再为取尺寸重复解压图片。</summary>
        private readonly Dictionary<string, (int Width, int Height)> _sizeTable =
            new(StringComparer.Ordinal);
        /// <summary>进行中的尺寸解析（同一张图并发只解一次）。当前章解析与邻章预取
        /// 会同时请求同一批 path，旧实现各解一遍，每张图最多 4 次 entry.Open()。</summary>
        private readonly Dictionary<string, Task<(int Width, int Height)?>> _sizeInFlight =
            new(StringComparer.Ordinal);
        /// <summary>已确认解析不出尺寸的条目（损坏/非标准格式）。不记的话每次重排都会
        /// 重走「多段前缀解压 + WIC 解头 + 整条目解压」全套流程。</summary>
        private readonly HashSet<string> _sizeFailures = new(StringComparer.Ordinal);
        private const int MaxSizeFailures = 2000;
        private readonly object _sizeGate = new();
        /// <summary>只在 Dispose 时取消，用于中止在途尺寸解压；每个调用方的取消
        /// 只取消自己的等待（WaitAsync），不取消单飞任务，避免一个调用方取消
        /// 连带影响正在等同一张图的其它调用方。</summary>
        private readonly CancellationTokenSource _sizeAbortCts = new();
        /// <summary>单次批量预取最多打开的图片条目数；其余走解析期按需兜底。</summary>
        private const int MaxImageSizePrefetchBatch = 512;
        /// <summary>条目名映射表专用锁（不与 _poolGate 混用，避免持池门做文件 I/O 级枚举）。</summary>
        private readonly object _entryMapGate = new();
        /// <summary>尺寸表 / 失败表的插入顺序：满时淘汰最旧，而不是拒绝写入或整表清空。</summary>
        private readonly Queue<string> _sizeTableOrder = new();
        private readonly Queue<string> _sizeFailureOrder = new();

        /// <summary>已解压的图片原始字节缓存（有界：按总字节预算 LRU 淘汰）。
        /// 让「取头部」与「全量解码」两阶段不会把同一张图解压两遍。
        /// 单张上限原为 1MB：漫画/摄影类 EPUB 的整页插图几乎张张超限，导致
        /// 「取尺寸解压一次前缀 + 全量解码再整张解压一次 + 重排又解压一次」的
        /// 反复 inflate（纯 CPU 开销）。桌面端内存充裕，放宽到单张 8MB / 总预算 24MB，
        /// 仍受 LRU 总预算约束，书源释放时整体归还。</summary>
        private const long MaxCachedImageBytes = 24L * 1024 * 1024;
        private const int MaxSingleCachedImage = 8 * 1024 * 1024;
        private readonly object _bytesGate = new();
        private readonly LinkedList<(string Key, byte[] Bytes)> _bytesOrder = new();
        private readonly Dictionary<string, LinkedListNode<(string Key, byte[] Bytes)>> _bytesMap =
            new(StringComparer.Ordinal);
        private long _cachedImageBytes;

        /// <summary>manifest id → item（OpenAsync 装配后只读）：spine 查找 O(1)。</summary>
        private Dictionary<string, ManifestItem> _manifestById = new(StringComparer.Ordinal);

        /// <summary>spine href → 索引（忽略大小写，懒构建）：目录 href 解析从
        /// O(目录条目×章节数) 降为 O(目录条目)。SpineHrefs 装配后不再变化，可安全缓存。</summary>
        private Dictionary<string, int>? _spineIndex;
        private Dictionary<string, int> SpineIndex
        {
            get
            {
                lock (_poolGate)
                    return _spineIndex ??= BuildSpineIndex();
            }
        }

        private Dictionary<string, int> BuildSpineIndex()
        {
            var map = new Dictionary<string, int>(SpineHrefs.Count, StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < SpineHrefs.Count; i++)
                if (!map.ContainsKey(SpineHrefs[i])) map[SpineHrefs[i]] = i;
            return map;
        }

        public string Title { get; private set; } = "";
        public string Author { get; private set; } = "";
        /// <summary>EPUB2 &lt;meta name="cover" content="…"&gt; 指定的封面 manifest 项 id（可能为空）。</summary>
        public string? CoverItemId { get; private set; }

        public record ManifestItem(string Id, string Href, string MediaType, string Properties);

        public List<ManifestItem> Manifest { get; } = new();
        /// <summary>阅读顺序中的章节 href（已合并 OPF 目录前缀，使用 / 分隔）</summary>
        public List<string> SpineHrefs { get; } = new();

        private EpubBook(ZipHandle handle, string opfDir)
        {
            _filePath = handle.Stream.Name;
            _opfDir = opfDir;
            _handles.Add(handle);
        }

        /// <summary>打开一个新的 zip 句柄（FileOptions.RandomAccess：图片多的书随机读为主）。</summary>
        private static ZipHandle OpenHandle(string path)
        {
            var h = new ZipHandle();
            try
            {
                // FileShare.Delete：删书时即使阅读页/预分页仍持有句柄，目录也能删掉
                //（否则要等整个会话结束才可能清理，用户会看到「书删了文件还在」）。
                h.Stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.Read | FileShare.Delete,
                    CopyBufferSize, FileOptions.RandomAccess);
                h.Zip = new ZipArchive(h.Stream, ZipArchiveMode.Read);
                return h;
            }
            catch
            {
                h.Dispose();
                throw;
            }
        }

        /// <summary>
        /// 租借一个空闲句柄：优先取轮询到的空闲句柄；全忙且池未满时扩容后再取；
        /// 池已满则等待该句柄释放并直接持有（始终「先获取再返回」，不会留下孤儿等待者）。
        /// 调用方必须在 finally 中 Release(句柄)。
        /// </summary>
        /// <summary>拿到门许可后再校验一次：Dispose 可能刚刚清空句柄池并释放了
        /// 底层 ZipArchive，此时 Gate 里会重新出现一个「看起来空闲」的许可。</summary>
        private bool IsHandleUsable(ZipHandle h)
        {
            if (h.Released) return false;
            lock (_poolGate) return !_disposed && _handles.Contains(h);
        }

        private async Task<ZipHandle> RentAsync(CancellationToken ct = default)
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                ZipHandle h;
                bool canGrow;
                lock (_poolGate)
                {
                    int n = _handles.Count;
                    if (_disposed || n == 0) throw new ObjectDisposedException(nameof(EpubBook));
                    int i = (int)((uint)Interlocked.Increment(ref _rr) % (uint)n);
                    h = _handles[i];
                    canGrow = n < MaxHandles;
                }
                if (h.Gate.Wait(0, ct))
                {
                    if (IsHandleUsable(h)) return h;
                    h.Gate.Release();
                    continue;
                }

                if (canGrow)
                {
                    ZipHandle? nh = null;
                    lock (_poolGate)
                    {
                        if (_disposed) throw new ObjectDisposedException(nameof(EpubBook));
                        if (_handles.Count < MaxHandles) nh = OpenHandle(_filePath);
                        if (nh != null) _handles.Add(nh);
                    }
                    if (nh != null && nh.Gate.Wait(0, ct))
                    {
                        if (IsHandleUsable(nh)) return nh;
                        nh.Gate.Release();
                    }
                }

                await h.Gate.WaitAsync(ct).ConfigureAwait(false);
                if (IsHandleUsable(h)) return h;
                h.Gate.Release();
            }
        }

        private static void Release(ZipHandle h) => h.Gate.Release();

        public static async Task<EpubBook> OpenAsync(string path)
        {
            ZipHandle? handle = null;
            try
            {
                handle = OpenHandle(path);
                var zip = handle.Zip;

                // container.xml 是打开整本书的唯一入口：大小写/分隔符不规范的
                // EPUB 很常见，不能只做 ZipArchive 的大小写敏感直查。这里只在
                // 打开时扫一次条目表，代价可忽略。
                var containerEntry = zip.GetEntry("META-INF/container.xml")
                    ?? zip.Entries.FirstOrDefault(e => string.Equals(
                        e.FullName.Replace('\\', '/'), "META-INF/container.xml",
                        StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("缺少 META-INF/container.xml，不是有效的 EPUB");
                string opfPath;
                // 限长读取 + 安全 XML 解析：恶意 EPUB 可用高压缩比的 container.xml/OPF
                // 让 ReadToEndAsync 无上限分配内存；同时显式忽略 DTD 以兼容带 DOCTYPE 的旧书
                using (var containerStream = containerEntry.Open())
                {
                    var containerBytes = await TryReadAllBytesLimitedAsync(containerStream, MaxMetaBytes)
                        ?? throw new InvalidDataException("container.xml 解压后过大");
                    var doc = ParseMetaXml(DecodeXmlText(containerBytes));
                    opfPath = doc.Descendants()
                        .FirstOrDefault(e => e.Name.LocalName == "rootfile")
                        ?.Attribute("full-path")?.Value
                        ?? throw new InvalidDataException("container.xml 中缺少 rootfile full-path");
                }
                // 与 ResolvePath 同序：先在原始串上切片段/查询串，再做 URL 解码，
                // 否则文件名里的 %23/%3F 会被误当分隔符截断
                opfPath = opfPath.Replace('\\', '/');
                int opfCut = opfPath.IndexOfAny(new[] { '#', '?' });
                if (opfCut >= 0) opfPath = opfPath[..opfCut];
                try { opfPath = Uri.UnescapeDataString(opfPath); }
                catch (UriFormatException) { }
                // rootfile full-path 也可能写成 /OEBPS/content.opf 或含 ../：
                // 与正文 href 用同一套规范化，否则 FindEntry 查不到条目，整本书打不开。
                opfPath = opfPath.TrimStart('/');
                var opfParts = new List<string>();
                foreach (var part in opfPath.Split('/'))
                {
                    if (part == "..") { if (opfParts.Count > 0) opfParts.RemoveAt(opfParts.Count - 1); }
                    else if (part != "." && part.Length > 0) opfParts.Add(part);
                }
                opfPath = string.Join('/', opfParts);

                var opfDir = opfPath.Contains('/') ? opfPath[..opfPath.LastIndexOf('/')] : "";
                var book = new EpubBook(handle, opfDir);

                XDocument opf;
                await handle.Gate.WaitAsync();
                try
                {
                    var opfEntry = book.FindEntry(handle, opfPath)
                        ?? throw new InvalidDataException($"缺少 OPF 文件：{opfPath}");
                    using var opfStream = opfEntry.Open();
                    var opfBytes = await TryReadAllBytesLimitedAsync(opfStream, MaxMetaBytes)
                        ?? throw new InvalidDataException("OPF 解压后过大");
                    opf = ParseMetaXml(DecodeXmlText(opfBytes));
                }
                finally
                {
                    handle.Gate.Release();
                }
                if (opf.Root == null)
                    throw new InvalidDataException("OPF 文件结构无效（缺少根节点）");

                var meta = OpfElement(opf.Root, "metadata");
                if (meta != null)
                {
                    book.Title = OpfElement(meta, "title")?.Value.Trim() ?? "";
                    book.Author = OpfElement(meta, "creator")?.Value.Trim() ?? "";

                    // EPUB2 封面声明：<meta name="cover" content="<manifest item id>"/>
                    // （EPUB3 改用 item properties="cover-image"）。部分制作工具不写
                    // 命名空间前缀，因此同时按 LocalName 兜底匹配。
                    book.CoverItemId = meta.Elements()
                        .FirstOrDefault(e => e.Name.LocalName == "meta" &&
                                            (e.Attribute("name")?.Value
                                             .Equals("cover", StringComparison.OrdinalIgnoreCase) ?? false))
                        ?.Attribute("content")?.Value;
                }

                var manifestEl = OpfElement(opf.Root, "manifest");
                if (manifestEl != null)
                {
                    foreach (var item in OpfElements(manifestEl, "item"))
                    {
                        book.Manifest.Add(new ManifestItem(
                            item.Attribute("id")?.Value ?? "",
                            item.Attribute("href")?.Value ?? "",
                            item.Attribute("media-type")?.Value ?? "",
                            item.Attribute("properties")?.Value ?? ""));
                    }
                }
                // manifest id → item 字典：spine 装配从 O(spine×manifest) 降为 O(spine)。
                // 千章大书能省几十毫秒，且发生在书库转场时的后台预热阶段
                book._manifestById = new(StringComparer.Ordinal);
                foreach (var m in book.Manifest)
                    if (!string.IsNullOrEmpty(m.Id) && !book._manifestById.ContainsKey(m.Id))
                        book._manifestById[m.Id] = m;

                var spineEl = OpfElement(opf.Root, "spine");
                if (spineEl != null)
                {
                    foreach (var itemref in OpfElements(spineEl, "itemref"))
                    {
                        var idref = itemref.Attribute("idref")?.Value ?? "";
                        book._manifestById.TryGetValue(idref, out var m);
                        if (m == null) continue;
                        // linear="no" 不属于主阅读顺序（辅助页 / 广告页 / 注释页）：
                        // 当成正文章节会让目录与页码整体偏移
                        if (string.Equals(itemref.Attribute("linear")?.Value, "no",
                                StringComparison.OrdinalIgnoreCase)) continue;
                        // href 为空时 ResolvePath 会解析成 OPF 所在目录本身，
                        // 加进 spine 就得到一章「永远空白」的章节
                        if (string.IsNullOrWhiteSpace(m.Href)) continue;
                        // 封面页（cover.xhtml）有时 media-type 不是标准 xhtml，
                        // 只要引用的文件能当作章节/封面读取（html 或未知类型）就纳入 spine
                        if (IsChapterItem(m) || IsCoverLikeItem(m))
                            book.SpineHrefs.Add(book.ResolvePath(m.Href));
                    }
                }
                // 最后兜底：spine 缺失（非规范 OPF）或全部条目都不可用时，
                // 按 manifest 中 html 项的顺序成章。否则 ChapterCount 为 0，
                // 上层会直接判「这本书打不开」。
                if (book.SpineHrefs.Count == 0)
                {
                    foreach (var m in book.Manifest)
                    {
                        if (string.IsNullOrWhiteSpace(m.Href)) continue;
                        if (IsChapterItem(m))
                            book.SpineHrefs.Add(book.ResolvePath(m.Href));
                    }
                }

                return book;
            }
            catch
            {
                // 解析失败时必须释放文件句柄，否则导入的书文件会被锁定且无法删除
                handle?.Dispose();
                throw;
            }
        }

        /// <summary>先按 OPF 默认命名空间精确查找，未命中再按 LocalName 兜底。</summary>
        /// <remarks>
        /// 非规范 EPUB 常见三种写法：OPF 完全没有 xmlns、命名空间大小写不同、
        /// 或把 metadata/manifest/spine 包在别的命名空间容器里。精确匹配下这些书
        /// 一个元素也取不到，最终 ChapterCount 为 0、整本书打不开。
        /// </remarks>
        private static XElement? OpfElement(XElement parent, string localName) =>
            parent.Element(OpfNs + localName)
            ?? parent.Elements().FirstOrDefault(e => e.Name.LocalName == localName);

        /// <inheritdoc cref="OpfElement"/>
        private static IEnumerable<XElement> OpfElements(XElement parent, string localName)
        {
            var exact = parent.Elements(OpfNs + localName).ToList();
            if (exact.Count > 0) return exact;
            return parent.Elements().Where(e => e.Name.LocalName == localName);
        }

        /// <summary>
        /// 封面兜底项：media-type 缺失/非标准，但 href 看起来是 html/xhtml 的 spine 项。
        /// 封面页常被工具标成 application/xml 等，导致被严格的章节过滤误排除。
        /// </summary>
        private static bool IsCoverLikeItem(ManifestItem m)
        {
            if (!string.IsNullOrEmpty(m.MediaType) &&
                m.MediaType.Contains("xhtml", StringComparison.OrdinalIgnoreCase))
                return false; // 已由 IsChapterItem 处理
            var href = (m.Href ?? "").ToLowerInvariant();
            int cut = href.IndexOfAny(new[] { '#', '?' });
            if (cut >= 0) href = href[..cut];
            return href.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                || href.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase)
                || href.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>判断 spine 中的 manifest 项是否为正文章节（兼容缺失/非标准 media-type 的情况）。</summary>
        private static bool IsChapterItem(ManifestItem m)
        {
            if (m.MediaType.Contains("xhtml", StringComparison.OrdinalIgnoreCase) ||
                m.MediaType.Contains("html", StringComparison.OrdinalIgnoreCase))
                return true;
            var href = m.Href.Split('#')[0];
            return href.EndsWith(".xhtml", StringComparison.OrdinalIgnoreCase) ||
                   href.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                   href.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>将相对 href 解析为 zip 内路径（相对 OPF 所在目录）。</summary>
        public string ResolvePath(string href)
        {
            href = (href ?? "").Replace('\\', '/');
            // 片段与查询串不属于 zip 内路径；锚点由 AnchorOf 单独从原 href 保留。
            // 必须在 URL 解码**之前**切掉：文件名里的 %23/%3F 解码成 #/? 后
            // 会被误当分隔符，把 a%23b.xhtml 截成 a（该章永久空白）。
            // 与 ResolveImagePath 的处理顺序保持一致。
            int cut = href.IndexOfAny(new[] { '#', '?' });
            if (cut >= 0) href = href[..cut];
            try { href = Uri.UnescapeDataString(href); }
            catch (UriFormatException) { /* 非法百分号转义：按原样使用，不让整本书打不开 */ }
            // 以 / 开头是「相对压缩包根目录」，不是相对 OPF 目录。
            // 必须在 TrimStart 之前记住：否则 /OEBPS/Text/c1.xhtml 会被拼成
            // OEBPS/OEBPS/Text/c1.xhtml，spine 与封面整条路径失效。
            bool rootRelative = href.StartsWith('/');
            href = href.TrimStart('/');
            // 无论 OPF 是否位于压缩包根目录，都必须走同一套 . / .. 规范化：
            // 旧实现在 _opfDir 为空时提前返回，导致两条解析路径对同一 href 结果不一致。
            var combined = rootRelative || string.IsNullOrEmpty(_opfDir)
                ? href
                : _opfDir + "/" + href;
            var parts = new List<string>();
            foreach (var p in combined.Split('/'))
            {
                if (p == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
                else if (p != "." && p.Length > 0) parts.Add(p);
            }
            return string.Join('/', parts);
        }

        /// <summary>
        /// 按 zip 内路径查条目：先走 ZipArchive 的哈希直查；未命中再用一次性构建的
        /// 「规范化路径 → 真实 FullName」字典兜底（兼容大小写/分隔符差异），
        /// 避免对 Entries 做 O(n) 全表扫描——图片多的大书条目可达数千。
        /// 调用方必须已持有该句柄的访问门（ZipArchive.Entries 与 GetEntry 都不是线程安全的）。
        /// </summary>
        private ZipArchiveEntry? FindEntry(ZipHandle handle, string zipPath)
        {
            var direct = handle.Zip.GetEntry(zipPath);
            if (direct != null) return direct;

            var normalized = zipPath.Replace('\\', '/');
            // 先构建映射以填充歧义集合，再决定是否允许大小写兜底。
            var map = _entryNameMap ?? BuildEntryNameMap(handle);
            // 同目录存在 A.png / a.png 时，大小写不敏感兜底无法判断引用意图；
            // 宁可返回 null 让上层按需兜底，也不能随机取第一个条目。
            if (_ambiguousEntryNames.Contains(normalized)) return null;
            if (map.TryGetValue(normalized, out var actual))
            {
                var e = handle.Zip.GetEntry(actual);
                if (e != null) return e;
            }
            return null;
        }

        /// <summary>构建路径映射表。调用方必须已持有 <paramref name="handle"/> 的访问门；
        /// 用当前句柄而不是固定主句柄枚举，既避免无门访问，也兼容主句柄已被释放的情形。</summary>
        private Dictionary<string, string> BuildEntryNameMap(ZipHandle handle)
        {
            // 独立于 _poolGate：枚举数千条目 + 建字典要几十毫秒，放在池门里会
            // 连带阻塞 UI 线程上其他句柄的租借/归还（SpineIndex 访问）
            lock (_entryMapGate)
            {
                if (_entryNameMap != null) return _entryNameMap;
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var e in handle.Zip.Entries)
                {
                    var key = e.FullName.Replace('\\', '/');
                    if (map.TryGetValue(key, out var prior))
                    {
                        // 仅大小写不同但确实是两条不同条目：标记为歧义，禁用模糊匹配。
                        if (!string.Equals(prior, e.FullName, StringComparison.Ordinal))
                            _ambiguousEntryNames.Add(key);
                    }
                    else map[key] = e.FullName;
                }
                _entryNameMap = map;
                return map;
            }
        }

        /// <summary>按 zip 内路径读取文本（样式表/NAV/NCX 等）：内部租借句柄并在门内完成查找与读取，
        /// 不向调用方暴露只能在持门期间使用的 ZipArchiveEntry。</summary>
        private async Task<string?> ReadEntryTextByPathAsync(string zipPath, long maxBytes)
        {
            var h = await RentAsync(_sizeAbortCts.Token);
            try
            {
                var entry = FindEntry(h, zipPath);
                if (entry == null) return null;
                return await ReadEntryTextLimitedAsync(entry, maxBytes).ConfigureAwait(false);
            }
            finally
            {
                Release(h);
            }
        }

        public async Task<string> ReadChapterXhtmlAsync(int spineIndex, CancellationToken ct = default)
        {
            if ((uint)spineIndex >= (uint)SpineHrefs.Count) return "";
            var h = await RentAsync(ct);
            try
            {
                var href = SpineHrefs[spineIndex];
                var entry = FindEntry(h, href);
                if (entry == null)
                {
                    // spine 指向 zip 里不存在的条目（大小写 / 百分号编码映射失败或书本身残缺）：
                    // 上层只会显示“本章节为空”。此前连一行日志都不留，线上无法定位。
                    App.Trace($"EPUB chapter {spineIndex} missing entry: '{href}'");
                    return "";
                }
                var text = await ReadEntryTextLimitedAsync(entry, MaxHtmlBytes, ct);
                // 超限/缺失一律按空章节处理（上层会显示“本章节为空”），不让超大条目压垮内存
                if (text == null)
                    App.Trace($"EPUB chapter {spineIndex} skipped: entry over {MaxHtmlBytes} bytes '{href}'");
                return text ?? "";
            }
            finally
            {
                Release(h);
            }
        }

        /// <summary>解压后允许的最大图片字节数，防止恶意 EPUB 用超大图片造成内存耗尽。</summary>
        private const long MaxImageBytes = 32L * 1024 * 1024;

        /// <summary>解压后允许的最大 XHTML/NCX/NAV 字节数：章节全文此前无任何上限。</summary>
        private const long MaxHtmlBytes = 32L * 1024 * 1024;

        private const int CopyBufferSize = 81920;

        /// <summary>
        /// 限长地把 zip 条目流读到字节数组：解压过程中一旦累计超过 maxBytes 立即放弃，
        /// 返回 null。不能先 CopyToAsync 再检查长度——zip 炸弹在解压阶段就会耗尽内存。
        /// </summary>
        /// <param name="expectedLength">条目声明的解压后长度：读到的字节数与之不符时
        ///（DEFLATE 流被截断，CRC 只在读满 entry.Length 后才校验）返回 null，
        /// 避免把半张图的字节当成完整图片缓存下来、此后反复渲染失败。</param>
        private static async Task<byte[]?> TryReadAllBytesLimitedAsync(Stream source, long maxBytes,
            long? expectedLength = null, CancellationToken ct = default)
        {
            using var ms = new MemoryStream();
            var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferSize);
            try
            {
                long total = 0;
                int read;
                // ct 真正作用到解压读取上：离页/切章后不必再解压完整张图
                while ((read = await source.ReadAsync(
                           buffer.AsMemory(0, CopyBufferSize), ct)) > 0)
                {
                    total += read;
                    if (total > maxBytes) return null;
                    ms.Write(buffer, 0, read);
                }
                if (expectedLength is long expected && total != expected)
                {
                    App.Trace($"zip entry short read: expected={expected} actual={total}");
                    return null;
                }
                return ms.ToArray();
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        /// <summary>
        /// 限长读取文本条目（UTF-8，StreamReader 负责剥离 BOM）；超限时返回 null，
        /// 由调用方按“该条目不存在/不可用”降级，行为与旧的 null entry 分支一致。
        /// </summary>
        private static async Task<string?> ReadEntryTextLimitedAsync(ZipArchiveEntry entry, long maxBytes,
            CancellationToken ct = default)
        {
            using var source = entry.Open();
            var bytes = await TryReadAllBytesLimitedAsync(source, maxBytes, entry.Length, ct);
            if (bytes == null) return null;
            return DecodeXmlText(bytes);
        }

        /// <summary>元数据（container.xml / OPF）解压后上限，防止高压缩比条目耗尽内存。</summary>
        private const long MaxMetaBytes = 2L * 1024 * 1024;

        /// <summary>按 BOM 或 XML 声明的 encoding 解码，未声明时按 UTF-8。
        /// 强制 UTF-8 会让声明 GBK/GB2312 的国产 EPUB 书名、目录、正文全部乱码。</summary>
        /// <summary>公开给书源读 CSS 复用：CSS 也可能是 Shift_JIS/GBK，
        /// 旧实现硬编码 UTF-8 会让非 UTF-8 样式表整份乱码。</summary>
        internal static string DecodeXmlText(byte[] bytes)
        {
            // UTF-32 BOM 必须先判：FF FE 00 00 与 UTF-16LE 的 FF FE 前缀相同
            if (bytes.Length >= 4 && bytes[0] == 0xFF && bytes[1] == 0xFE &&
                bytes[2] == 0x00 && bytes[3] == 0x00)
                return Encoding.UTF32.GetString(bytes, 4, bytes.Length - 4);
            if (bytes.Length >= 4 && bytes[0] == 0x00 && bytes[1] == 0x00 &&
                bytes[2] == 0xFE && bytes[3] == 0xFF)
                return new UTF32Encoding(bigEndian: true, byteOrderMark: true)
                    .GetString(bytes, 4, bytes.Length - 4);
            if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
            if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
            if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

            // 512 字节不够：XML 声明前若有长注释、空白或版权头，encoding 会落在窗口外，
            // GBK / Shift_JIS 章节就被按 UTF-8 解成替换字符。64KB 仍是一次极小分配，
            // 足以覆盖正常 XHTML 的 head 与前置注释。
            var head = Encoding.ASCII.GetString(bytes, 0, Math.Min(64 * 1024, bytes.Length));
            // 同时匹配 XML 声明（encoding="gbk"）与 HTML meta（content="text/html; charset=gbk"）：
            // 大量转换工具产出的章节是 .html，只认 XML 声明会把整章按 UTF-8 解成替换字符。
            string? declared = null;
            // 先取文档自身的声明（<?xml encoding> / <meta charset>）：这是章节编码的
            // 权威来源，且只在 XML 声明 / meta 标签内匹配，避免正文里的 charset= 文本误判。
            foreach (Match tag in EncodingTagRegex.Matches(head))
            {
                var decl = EncodingDeclRegex.Match(tag.Value);
                if (decl.Success) { declared = decl.Groups[1].Value; break; }
            }
            // @charset 只是 CSS 的规则，仅在前两者都缺失时兜底。此前它优先级更高：
            // 章节内嵌 <style>@charset "Shift_JIS";</style> 会覆盖文档声明，
            // 把整章按错误编码解出一屏替换字符。
            if (string.IsNullOrEmpty(declared))
            {
                var cssCharset = CssCharsetRegex.Match(head);
                if (cssCharset.Success) declared = cssCharset.Groups[1].Value;
            }
            if (!string.IsNullOrEmpty(declared))
            {
                var name = declared;
                if (!name.Equals("utf-8", StringComparison.OrdinalIgnoreCase) &&
                    !name.Equals("utf8", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        // RegisterProvider 与 GetEncoding 必须在同一临界区内完成：
                        // 旧实现先把标志置 1 再在锁外注册，另一线程可能看到 1 后
                        // 立即 GetEncoding，此时提供程序尚未挂载，GBK/Shift_JIS
                        // 会落到 UTF-8 容错分支而整章乱码。
                        Encoding enc;
                        lock (EncodingGate)
                        {
                            if (_encodingProviderRegistered == 0)
                            {
                                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                                _encodingProviderRegistered = 1;
                            }
                            if (!LegacyEncodings.TryGetValue(name, out var cached))
                            {
                                cached = Encoding.GetEncoding(name);
                                LegacyEncodings[name] = cached;
                            }
                            enc = cached;
                        }
                        return enc.GetString(bytes);
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"EPUB encoding '{name}' unsupported: {ex.Message}");
                    }
                }
            }
            // 容错解码：个别非法字节不应让整章变成空串
            return Utf8Tolerant.GetString(bytes);
        }

        /// <summary>解析元数据 XML：忽略 DTD 且禁用外部实体，带 DOCTYPE 的旧 EPUB 也能打开。</summary>
        private static XDocument ParseMetaXml(string text)
        {
            var settings = new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Ignore,
                XmlResolver = null,
                MaxCharactersFromEntities = 4096
            };
            using var sr = new StringReader(text);
            using var xr = System.Xml.XmlReader.Create(sr, settings);
            return XDocument.Load(xr);
        }

        /// <summary>读取章节引用的图片（src 相对章节文件）。只读取压缩包内部条目。
        /// zip 访问由句柄池的每句柄门串行化（后台预热/延迟解码与 UI 线程解析并存时安全）。</summary>
        public async Task<byte[]?> ReadImageAsync(int spineIndex, string imgSrc,
            CancellationToken ct = default)
        {
            var path = ResolveImagePath(spineIndex, imgSrc);
            if (path == null) return null;

            if (TryGetCachedBytes(path, out var cached)) return cached;

            var h = await RentAsync(ct);
            try
            {
                var bytes = await ReadImageBytesCoreAsync(h, path, ct);
                if (bytes != null && bytes.Length > 0) AddCachedBytes(path, bytes);
                return bytes;
            }
            finally
            {
                Release(h);
            }
        }

        /// <summary>无门核心：按已解析出的 zip 内路径读取字节。调用方必须已持有该句柄的门。</summary>
        private async Task<byte[]?> ReadImageBytesCoreAsync(ZipHandle h, string path,
            CancellationToken ct = default)
        {
            // 与取尺寸同一套查找：大小写/分隔符不一致时走一次性映射兜底，
            // 杜绝「尺寸取到了、整图却读不到」的空白插图
            var entry = FindEntry(h, path);
            if (entry == null) return null;
            // 解压过程中限长：超限直接返回 null，避免恶意条目解压时耗尽内存
            using var s = entry.Open();
            return await TryReadAllBytesLimitedAsync(s, MaxImageBytes, entry.Length, ct);
        }

        /// <summary>
        /// 读取任意 zip 条目的字节（样式表等），不进图片字节缓存——
        /// 免得 CSS 文本去挤占原本留给插图的缓存预算。
        /// </summary>
        public async Task<byte[]?> ReadEntryBytesAsync(string zipPath, long maxBytes = MaxHtmlBytes,
            CancellationToken ct = default)
        {
            var h = await RentAsync(ct);
            try
            {
                var entry = FindEntry(h, zipPath);
                if (entry == null) return null;
                using var s = entry.Open();
                return await TryReadAllBytesLimitedAsync(s, maxBytes, entry.Length, ct)
                    .ConfigureAwait(false);
            }
            finally
            {
                Release(h);
            }
        }

        // —— 图片原始字节缓存（有界 LRU，按总字节预算淘汰）——
        private bool TryGetCachedBytes(string key, out byte[] bytes)
        {
            lock (_bytesGate)
            {
                if (_bytesMap.TryGetValue(key, out var node))
                {
                    _bytesOrder.Remove(node);
                    _bytesOrder.AddFirst(node);
                    bytes = node.Value.Bytes;
                    return true;
                }
                bytes = Array.Empty<byte>();
                return false;
            }
        }

        private void AddCachedBytes(string key, byte[] bytes)
        {
            if (bytes.Length > MaxSingleCachedImage) return;
            lock (_bytesGate)
            {
                // Dispose 之后不再接受写入：在途的后台解码会把刚清空的缓存重新填满，
                // 让「离开阅读页立即归还内存」失效
                if (_disposed) return;
                if (_bytesMap.TryGetValue(key, out var existing))
                {
                    _cachedImageBytes -= existing.Value.Bytes.Length;
                    _bytesOrder.Remove(existing);
                    _bytesMap.Remove(key);
                }
                var node = _bytesOrder.AddFirst((key, bytes));
                _bytesMap[key] = node;
                _cachedImageBytes += bytes.Length;

                while (_cachedImageBytes > MaxCachedImageBytes && _bytesOrder.Last is { } last)
                {
                    _bytesOrder.RemoveLast();
                    _bytesMap.Remove(last.Value.Key);
                    _cachedImageBytes -= last.Value.Bytes.Length;
                }
            }
        }

        /// <summary>清空原始字节缓存（书源释放时立即归还大数组）。</summary>
        public void ClearImageByteCache()
        {
            lock (_bytesGate)
            {
                _bytesOrder.Clear();
                _bytesMap.Clear();
                _cachedImageBytes = 0;
            }
        }

        /// <summary>
        /// 把 &lt;img src&gt; 解析为 zip 内规范路径（去片段/查询串、反转义、
        /// 相对章节目录合并、规范化 . / ..）。外部资源（http(s)/data URI）与
        /// 越界路径返回 null。解析失败（如章节下标越界）同样返回 null。
        /// 公开给书源做「本章图片批量预扫描」用（先解析再批量读尺寸）。
        /// </summary>
        public string? ResolveImagePath(int spineIndex, string imgSrc)
        {
            if ((uint)spineIndex >= (uint)SpineHrefs.Count) return null;

            var src = imgSrc;
            // 去掉片段标识与查询串
            var cut = src.IndexOfAny(new[] { '#', '?' });
            if (cut >= 0) src = src[..cut];
            // 非法百分号转义（如文件名里的 100%.jpg）会让 UnescapeDataString 抛
            // UriFormatException；与 ResolvePath 一致按原串继续，不让整章因此白屏。
            try { src = Uri.UnescapeDataString(src); }
            catch (UriFormatException) { }
            src = src.Replace('\\', '/').Trim();
            if (src.Length == 0) return null;
            // 外部资源（http(s) / data URI）一律不加载
            if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                src.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return null;

            string combined;
            if (src.StartsWith('/'))
            {
                combined = src; // 以 / 开头表示相对压缩包根目录
            }
            else
            {
                var chapterPath = SpineHrefs[spineIndex];
                var dir = chapterPath.Contains('/') ? chapterPath[..chapterPath.LastIndexOf('/')] : "";
                combined = string.IsNullOrEmpty(dir) ? src : dir + "/" + src;
            }

            // 规范化 . / ..；越过根目录的 .. 会被直接丢弃（zip-slip 防护）
            var parts = new List<string>();
            foreach (var p in combined.Split('/'))
            {
                if (p == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
                else if (p != "." && p.Length > 0) parts.Add(p);
            }
            return string.Join('/', parts);
        }

        /// <summary>托管解析失败时的兜底前缀长度：交给 WIC 解头（少数 EXIF/ICC 巨大的 JPEG）。</summary>
        private const int HeaderFallbackBytes = 256 * 1024;

        /// <summary>
        /// 取一张图的像素宽高：优先查整书尺寸表，未命中才解压极小前缀并用纯托管代码
        /// 解析文件头（无 WinRT 跨线程调用）；仍失败再退化为 WIC 解头、最后整条目解头。
        /// 结果写入尺寸表，后续（重排 / 翻回 / 目录跳转）零 I/O。
        /// </summary>
        public async Task<(int Width, int Height)?> GetImageSizeAsync(string zipPath,
            CancellationToken ct = default)
        {
            if (string.IsNullOrEmpty(zipPath)) return null;
            lock (_sizeGate)
            {
                if (_sizeTable.TryGetValue(zipPath, out var hit)) return hit;
                // 负缓存不能挡住后续请求：一次瞬时解头失败（WIC 抖动、句柄池争用、
                // 前缀截断）若被永久记住，这张图整个会话都不会创建 Image 元素，
                // 连解码流水线的重试都覆盖不到。真正的坏图重读代价仅为一次前缀解压。
            }

            // 单飞：同一张图只允许一个解压任务，其余调用者等它的结果。
            // 任务本身只接受 Dispose 级取消（共享任务不能被单个调用方的取消拖垮）；
            // 各调用方用 WaitAsync(ct) 取消自己的等待，离页/切章不再空等。
            Task<(int Width, int Height)?> task;
            bool owner = false;
            lock (_sizeGate)
            {
                if (_sizeTable.TryGetValue(zipPath, out var hit)) return hit;
                if (!_sizeInFlight.TryGetValue(zipPath, out var running))
                {
                    running = Task.Run(() => GetImageSizeCoreAsync(zipPath, _sizeAbortCts.Token));
                    _sizeInFlight[zipPath] = running;
                    owner = true;
                }
                task = running;
            }
            if (owner)
            {
                // 只在共享任务真正结束时注销；调用方取消自己的等待不能注销在途任务，
                // 否则后续请求会再解压同一张图，单飞失效。
                _ = task.ContinueWith(_ =>
                {
                    lock (_sizeGate)
                    {
                        if (_sizeInFlight.TryGetValue(zipPath, out var current) &&
                            ReferenceEquals(current, task))
                            _sizeInFlight.Remove(zipPath);
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously,
                   TaskScheduler.Default);
            }
            try
            {
                return await task.WaitAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 调用方取消等待，或 Dispose 取消了共享解压：都按「无尺寸」降级。
                return null;
            }
            catch (ObjectDisposedException)
            {
                // 书源在解析途中被释放：按「无尺寸」降级，不向调用方抛
                return null;
            }
        }

        private async Task<(int Width, int Height)?> GetImageSizeCoreAsync(string zipPath,
            CancellationToken ct)
        {
            var h = await RentAsync(ct);
            try
            {
                var entry = FindEntry(h, zipPath);
                if (entry == null) return null;

                // 只解压一次前缀（256KB）：原先 8KB→64KB→256KB 三档各自 entry.Open()，
                // 后一档完全覆盖前一档，同一张图会被从头 inflate 三遍（带 EXIF/ICC 的
                // JPEG 累计多解压 ~330KB）。托管解析是纯数组扫描，先试它；失败再交给 WIC。
                using (var s = entry.Open())
                {
                    var prefix = await TryReadPrefixLimitedAsync(s, HeaderFallbackBytes, ct);
                    if (prefix != null)
                    {
                        var managed = TryParseImageSize(prefix);
                        if (managed.HasValue) return Remember(zipPath, managed.Value);

                        var size = await TryDecodeSizeAsync(prefix);
                        if (size.HasValue) return Remember(zipPath, size.Value);
                    }
                }

                // 3) 最后退化：整条目读取后再解头
                var bytes = await ReadImageBytesCoreAsync(h, zipPath, ct);
                if (bytes != null && bytes.Length > 0)
                {
                    var size = await TryDecodeSizeAsync(bytes);
                    if (size.HasValue) return Remember(zipPath, size.Value);
                }
                // 记负缓存：损坏/非标准图片不再在每次重排时重走上面整套流程
                MarkSizeFailure(zipPath);
                return null;
            }
            finally
            {
                Release(h);
            }
        }

        /// <summary>记录「这张图解不出尺寸」。有界：超限清空重来，避免异常书撑爆内存。</summary>
        private void MarkSizeFailure(string zipPath)
        {
            lock (_sizeGate)
            {
                // 离页后已清空的负缓存不能被在途预取重新填满
                if (_disposed) return;
                if (!_sizeFailures.Add(zipPath)) return;
                _sizeFailureOrder.Enqueue(zipPath);
                // 满时淘汰最旧：原先整表 Clear 会让一批已知损坏的图重新走完整解码流程
                while (_sizeFailures.Count > MaxSizeFailures && _sizeFailureOrder.Count > 0)
                    _sizeFailures.Remove(_sizeFailureOrder.Dequeue());
            }
        }

        /// <summary>尺寸表条目上限：漫画/摄影类 EPUB 可达数千张图，表无上限会随阅读
        /// 持续膨胀，并被整表写进 library.json（每次翻页都可能触发全量重写）。
        /// 超出后不再新增——取不到尺寸的图退化为「读 8KB 头部」，代价很小。</summary>
        private const int MaxSizeTableEntries = 4000;

        private (int Width, int Height) Remember(string zipPath, (int Width, int Height) size)
        {
            lock (_sizeGate)
            {
                // Dispose 之后不再写入（在途的尺寸预取会把刚清空的表重新填满）
                if (_disposed) return size;
                if (_sizeTable.ContainsKey(zipPath)) return size;
                // 满时淘汰最旧：原先「满则拒写」会让超出的图每次重排都重新解压一遍
                while (_sizeTable.Count >= MaxSizeTableEntries && _sizeTableOrder.Count > 0)
                {
                    var oldest = _sizeTableOrder.Dequeue();
                    if (_sizeTable.Remove(oldest)) break;
                }
                _sizeTable[zipPath] = size;
                _sizeTableOrder.Enqueue(zipPath);
            }
            return size;
        }

        /// <summary>
        /// 批量预取尺寸：把一章用到的图片一次性在后台读出并填入尺寸表，
        /// 使随后的解析阶段「零 I/O、零 UI 线程往返」。并发度受句柄池上限约束。
        /// 个别图片失败不影响其他图片，也不影响后续解析（会再走一次单张兜底）。
        /// </summary>
        public async Task<Dictionary<string, (int Width, int Height)>> PreloadImageSizesAsync(
            IEnumerable<string> zipPaths, CancellationToken ct = default)
        {
            var result = new Dictionary<string, (int Width, int Height)>(StringComparer.Ordinal);
            var todo = new List<string>();
            var queued = new HashSet<string>(StringComparer.Ordinal);
            lock (_sizeGate)
                foreach (var p in zipPaths)
                {
                    if (string.IsNullOrEmpty(p)) continue;
                    if (_sizeTable.TryGetValue(p, out var known)) { result[p] = known; continue; }
                    if (queued.Add(p)) todo.Add(p);
                }
            if (todo.Count == 0) return result;
            // 恶意章节可构造海量唯一 src。这里设硬上限：超出的图片在解析期按需兜底，
            // 不会因为一次预取创建几十万个 Task/字典项把内存打满。
            if (todo.Count > MaxImageSizePrefetchBatch)
            {
                App.Trace($"EPUB image size prefetch capped: {todo.Count} -> {MaxImageSizePrefetchBatch}");
                todo.RemoveRange(MaxImageSizePrefetchBatch, todo.Count - MaxImageSizePrefetchBatch);
            }

            using var throttler = new SemaphoreSlim(MaxHandles, MaxHandles);
            var tasks = todo.Select(async p =>
            {
                if (ct.IsCancellationRequested) return;
                await throttler.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    if (ct.IsCancellationRequested) return;
                    // GetImageSizeAsync 内部已把解析放到线程池（单飞任务），这里不再套 Task.Run，
                    // 免得同一张图多一次调度、也免得等待方重复排队
                    var sz = await GetImageSizeAsync(p, ct).ConfigureAwait(false);
                    if (sz.HasValue) lock (result) result[p] = sz.Value;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    App.Trace($"image size preload failed '{p}': {ex.Message}");
                }
                finally { throttler.Release(); }
            });
            await Task.WhenAll(tasks).ConfigureAwait(false);
            return result;
        }

        /// <summary>
        /// 纯托管解析常见图片格式的像素宽高：PNG / JPEG / GIF / BMP / WebP。
        /// 只需文件最前面几 KB，比起一次 WinRT BitmapDecoder 往返便宜一个数量级。
        /// 解析不出返回 null（由调用方退到 WIC）。
        /// </summary>
        private static (int Width, int Height)? TryParseImageSize(byte[] b)
        {
            int len = b.Length;
            if (len < 16) return null;

            // PNG: 89 50 4E 47 0D 0A 1A 0A，IHDR 宽高为大端 int32（偏移 16 / 20）
            if (b[0] == 0x89 && b[1] == 0x50 && b[2] == 0x4E && b[3] == 0x47 &&
                b[4] == 0x0D && b[5] == 0x0A && b[6] == 0x1A && b[7] == 0x0A)
            {
                if (len < 24) return null;
                int w = BE32(b, 16);
                int h = BE32(b, 20);
                return (w > 0 && h > 0) ? (w, h) : null;
            }

            // GIF87a / GIF89a：宽高为小端 ushort（偏移 6 / 8）
            if (b[0] == (byte)'G' && b[1] == (byte)'I' && b[2] == (byte)'F')
            {
                if (len < 10) return null;
                int w = b[6] | (b[7] << 8);
                int h = b[8] | (b[9] << 8);
                return (w > 0 && h > 0) ? (w, h) : null;
            }

            // BMP: 'BM'，DIB 头大小在偏移 14；BITMAPINFOHEADER(40) 的宽高在 18 / 22（高可负=自上而下）
            if (b[0] == (byte)'B' && b[1] == (byte)'M')
            {
                if (len < 26) return null;
                int dib = b[14] | (b[15] << 8) | (b[16] << 16) | (b[17] << 24);
                if (dib == 40)
                {
                    int w = b[18] | (b[19] << 8) | (b[20] << 16) | (b[21] << 24);
                    int h = b[22] | (b[23] << 8) | (b[24] << 16) | (b[25] << 24);
                    if (h < 0) h = -h;
                    return (w > 0 && h > 0) ? (w, h) : null;
                }
                return null;
            }

            // JPEG: FF D8 开头，遍历段找 SOFn（C0~CF，排除 DHT/JPG/DAC）
            if (b[0] == 0xFF && b[1] == 0xD8)
            {
                int pos = 2;
                while (pos + 9 <= len)
                {
                    if (b[pos] != 0xFF) { pos++; continue; } // 填充字节
                    byte marker = b[pos + 1];
                    if (marker == 0xFF) { pos++; continue; }  // 连续填充
                    if (marker == 0xD8 || marker == 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                    { pos += 2; continue; }                  // 无长度字段的标记
                    if (marker == 0xD9) return null;           // EOI 前无 SOF
                    int segLen = (b[pos + 2] << 8) | b[pos + 3];
                    bool isSof = marker >= 0xC0 && marker <= 0xCF &&
                                 marker != 0xC4 && marker != 0xC8 && marker != 0xCC;
                    if (isSof)
                    {
                        int h = (b[pos + 5] << 8) | b[pos + 6];
                        int w = (b[pos + 7] << 8) | b[pos + 8];
                        return (w > 0 && h > 0) ? (w, h) : null;
                    }
                    if (segLen < 2) return null;
                    pos += 2 + segLen;
                }
                return null;
            }

            // WebP: RIFF....WEBP + 块类型
            if (b[0] == (byte)'R' && b[1] == (byte)'I' && b[2] == (byte)'F' && b[3] == (byte)'F' &&
                b[8] == (byte)'W' && b[9] == (byte)'E' && b[10] == (byte)'B' && b[11] == (byte)'P')
            {
                if (len < 30) return null;
                string chunk = System.Text.Encoding.ASCII.GetString(b, 12, 4);
                if (chunk == "VP8 ")
                {
                    // 关键帧起始码 9D 01 2A 位于块数据偏移 3（文件偏移 23），其后紧跟随宽/高（各 14bit）
                    if (b[23] == 0x9D && b[24] == 0x01 && b[25] == 0x2A)
                    {
                        int w = (b[26] | (b[27] << 8)) & 0x3FFF;
                        int h = (b[28] | (b[29] << 8)) & 0x3FFF;
                        return (w > 0 && h > 0) ? (w, h) : null;
                    }
                    return null;
                }
                if (chunk == "VP8L")
                {
                    // 签名 0x2F 后按 LSB 优先打包：14bit 宽-1、14bit 高-1
                    if ((b[20] & 0xFF) != 0x2F) return null;
                    uint bits = (uint)(b[21] | (b[22] << 8) | (b[23] << 16) | (b[24] << 24));
                    int w = (int)(bits & 0x3FFF) + 1;
                    int h = (int)((bits >> 14) & 0x3FFF) + 1;
                    return (w > 0 && h > 0) ? (w, h) : null;
                }
                if (chunk == "VP8X")
                {
                    // 画布宽高各为 24bit 小端，存的是「实际值 - 1」
                    uint w = (uint)(b[24] | (b[25] << 8) | (b[26] << 16)) + 1;
                    uint h = (uint)(b[27] | (b[28] << 8) | (b[29] << 16)) + 1;
                    return (w > 0 && h > 0) ? ((int)w, (int)h) : null;
                }
                return null;
            }

            return null;
        }

        private static int BE32(byte[] b, int off) =>
            (b[off] << 24) | (b[off + 1] << 16) | (b[off + 2] << 8) | b[off + 3];

        /// <summary>
        /// 从完整图片字节里解析原始像素宽高（纯托管，无 WIC、无句柄池）。
        /// 供「解头失败」时的兜底路径使用：那里已经拿到了整条目字节，
        /// 再解一次头就能拿到真实尺寸，不必把图整个解码一遍才知道多大。
        /// </summary>
        public static (int Width, int Height)? ParseImageSizeFromBytes(byte[]? bytes) =>
            bytes is { Length: > 0 } ? TryParseImageSize(bytes) : null;

        /// <summary>用 WIC 从一段（可能是前缀的）图片字节里解出宽高；失败返回 null。</summary>
        private static async Task<(int Width, int Height)?> TryDecodeSizeAsync(byte[] bytes)
        {
            try
            {
                using var ms = new MemoryStream(bytes, false);
                // WinRT 的 IClosable 投影为 IDisposable：不释放会累积 COM 引用与内部缓冲
                using IRandomAccessStream ras = ms.AsRandomAccessStream();
                // 该 WinRT 投影既未实现 IDisposable 也没有 Close；ras 由 using 释放，
                // 解码器是纯托管包装，交由 GC 回收即可
                var dec = await BitmapDecoder.CreateAsync(ras);
                if (dec.PixelWidth > 0 && dec.PixelHeight > 0)
                    return ((int)dec.PixelWidth, (int)dec.PixelHeight);
                return null;
            }
            catch (Exception ex)
            {
                // 记录类型 + HRESULT：WIC 失败常常 ex.Message 为空（如 WINCODEC_ERR_*），
                // 只写 Message 的日志等于没有线索
                App.Trace($"image size decode failed: {ex.GetType().Name} " +
                          $"0x{ex.HResult:X8}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// 只解图片头部，拿到像素宽高（不为布局解码整张图）。保留旧接口语义：
        /// 头部不在前缀内时自动退化为整条目读取后再解。拿不到尺寸返回 null。
        /// </summary>
        public async Task<(int Width, int Height)?> ReadImageHeaderAsync(int spineIndex, string imgSrc)
        {
            var path = ResolveImagePath(spineIndex, imgSrc);
            return path == null ? null : await GetImageSizeAsync(path);
        }

        /// <summary>限长读前缀：最多 maxBytes 字节，读满即止（不为读头部解压整张图）。</summary>
        private static async Task<byte[]?> TryReadPrefixLimitedAsync(Stream source, int maxBytes,
            CancellationToken ct = default)
        {
            var ms = new MemoryStream(maxBytes);
            var buffer = ArrayPool<byte>.Shared.Rent(Math.Min(CopyBufferSize, maxBytes));
            try
            {
                long total = 0;
                int read;
                while (total < maxBytes)
                {
                    ct.ThrowIfCancellationRequested();
                    int want = (int)Math.Min(buffer.Length, maxBytes - total);
                    read = await source.ReadAsync(buffer.AsMemory(0, want), ct);
                    if (read <= 0) break;
                    ms.Write(buffer, 0, read);
                    total += read;
                }
                return ms.Length > 0 ? ms.ToArray() : null;
            }
            finally { ArrayPool<byte>.Shared.Return(buffer); }
        }

        public async Task<byte[]?> GetCoverBytesAsync()
        {
            // 封面项选择优先级：
            // 1) EPUB3：item properties 含 cover-image；
            // 2) EPUB2：<meta name="cover" content="id"> 指定的 manifest 项；
            // 3) id 为 cover / cover-image；
            // 4) href 文件名含 cover 的图片；
            // 5) 以上都没有时取 manifest 中的第一张图片（多数无规范声明的 EPUB 封面即首图）。
            //
            // 图片判定不能只看 media-type：不少转换工具不填 media-type，或填成
            // application/octet-stream，此时封面项一个都选不出来，书架封面永久空白。
            // 明确声明成非图片类型（xhtml/css…）时仍按非图片处理。
            static bool HasImageExtension(string? href)
            {
                var h = (href ?? "").Split('#')[0].Split('?')[0].ToLowerInvariant();
                return h.EndsWith(".jpg") || h.EndsWith(".jpeg") || h.EndsWith(".png") ||
                       h.EndsWith(".gif") || h.EndsWith(".webp") || h.EndsWith(".bmp") ||
                       h.EndsWith(".tif") || h.EndsWith(".tiff") || h.EndsWith(".svg") ||
                       h.EndsWith(".avif") || h.EndsWith(".jpe");
            }

            static bool IsImage(ManifestItem m)
            {
                var mt = (m.MediaType ?? "").Trim();
                if (mt.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) return true;
                if (mt.Length == 0 || mt.Contains("octet-stream", StringComparison.OrdinalIgnoreCase))
                    return HasImageExtension(m.Href);
                return false;
            }

            // properties 是空格分隔的 token 列表，大小写不敏感
            static bool HasProp(ManifestItem m, string prop) =>
                m.Properties.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Any(p => p.Equals(prop, StringComparison.OrdinalIgnoreCase));

            // 每个候选都必须过 IsImage：很多制作工具把 <meta name="cover"> 指向
            // 封面**页**（cover.xhtml），把它当图片返回会让书库封面永久空白。
            var cover = Manifest.FirstOrDefault(m =>
                    IsImage(m) && HasProp(m, "cover-image"))
                ?? (!string.IsNullOrEmpty(CoverItemId)
                    ? Manifest.FirstOrDefault(m =>
                        IsImage(m) && m.Id.Equals(CoverItemId, StringComparison.OrdinalIgnoreCase))
                    : null)
                ?? Manifest.FirstOrDefault(m =>
                    IsImage(m) &&
                    (m.Id.Equals("cover", StringComparison.OrdinalIgnoreCase) ||
                     m.Id.Equals("cover-image", StringComparison.OrdinalIgnoreCase)))
                ?? Manifest.FirstOrDefault(m =>
                    IsImage(m) && m.Href.Contains("cover", StringComparison.OrdinalIgnoreCase))
                ?? Manifest.FirstOrDefault(IsImage);
            if (cover == null) return null;
            var h = await RentAsync(_sizeAbortCts.Token);
            try
            {
                var entry = FindEntry(h, ResolvePath(cover.Href));
                if (entry == null) return null;
                using var s = entry.Open();
                return await TryReadAllBytesLimitedAsync(s, MaxImageBytes, entry.Length);
            }
            finally
            {
                Release(h);
            }
        }

        /// <summary>解析目录（优先 EPUB3 NAV，其次 NCX），返回(标题, 层级, spine索引, 锚点)。
        /// 无链接的分组标题（如“第一部”，自身不可定位章节）保留为 SpineIndex = -1：
        /// 只用于目录层级展示，丢弃它会让其子项变成“孤儿层级”被误挂到前一个兄弟下面。</summary>
        public async Task<List<(string Title, int Level, int SpineIndex, string Anchor)>> GetTocAsync()
        {
            var nav = Manifest.FirstOrDefault(m =>
                m.Properties.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("nav"));
            if (nav != null)
            {
                // 整段（读取 + 解析）都必须兜底：NAV 条目损坏/超限不能导致整本书打不开，
                // 失败时与 NCX 一样降级，继续尝试 NCX 或自动生成目录
                try
                {
                    // 超限/缺失（null）视为 NAV 不可用，自动降级到 NCX / 自动生成目录
                    var navRaw = await ReadEntryTextByPathAsync(
                        ResolvePath(nav.Href), MaxHtmlBytes);
                    if (navRaw != null)
                    {
                        var doc = XDocument.Parse(XhtmlHelper.Clean(navRaw));
                        var navEl = FindTocNav(doc);
                        if (navEl != null)
                        {
                            var list = new List<(string, int, int, string)>();
                            var navDir = ResolvePath(nav.Href);
                            var baseDir = navDir.Contains('/') ? navDir[..navDir.LastIndexOf('/')] : "";
                            // 根 <ol>：优先直接子级，兼容被 div/header 等包裹的情况
                            var rootOl = navEl.Elements().FirstOrDefault(e => e.Name.LocalName == "ol")
                                ?? navEl.Descendants().FirstOrDefault(e => e.Name.LocalName == "ol");
                            ParseNavList(rootOl, 0, baseDir, list);
                            // 至少有一条能定位到正文才采用；全是不可定位的分组则继续降级
                            if (list.Any(t => t.Item3 >= 0))
                            {
                                await SafeAlignTocAsync(list);
                                return list;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    // 单个 NAV 损坏不应导致整本书无法打开：退化为 NCX / 自动生成章节列表
                    App.Trace($"EpubBook NAV parse failed: {ex.Message}");
                }
            }

            var ncx = Manifest.FirstOrDefault(m => m.MediaType == "application/x-dtbncx+xml")
                ?? Manifest.FirstOrDefault(m => m.Href.EndsWith(".ncx", StringComparison.OrdinalIgnoreCase));
            if (ncx != null)
            {
                try
                {
                    // 与 NAV 分支一致先清理 DOCTYPE / 命名实体，否则带实体声明的 NCX 会直接抛异常；
                    // 超限（null）抛异常走本方法 catch，统一降级为自动生成章节列表
                    var ncxRaw = await ReadEntryTextByPathAsync(ResolvePath(ncx.Href), MaxHtmlBytes)
                        ?? throw new InvalidDataException("NCX entry too large");
                    var doc = XDocument.Parse(XhtmlHelper.Clean(ncxRaw));
                    var list = new List<(string, int, int, string)>();
                    // NCX 的 content src 相对 NCX 文件自身目录解析（NCX 可能位于 OPF 的子目录）
                    var ncxPath = ResolvePath(ncx.Href);
                    var ncxBaseDir = ncxPath.Contains('/') ? ncxPath[..ncxPath.LastIndexOf('/')] : "";
                    // 优先按 NCX 命名空间查找，命名空间不规范时退化为 LocalName 匹配
                    var navMap = doc.Descendants(NcxNs + "navMap").FirstOrDefault()
                        ?? doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "navMap");
                    if (navMap != null)
                        foreach (var np in NcxPointsInOrder(ChildElements(navMap, "navPoint").ToList()))
                            ParseNcxPoint(np, 0, list, ncxBaseDir);
                    // 解析出可定位条目才返回；空目录继续向下走自动生成兜底
                    if (list.Any(t => t.Item3 >= 0))
                    {
                        await SafeAlignTocAsync(list);
                        return list;
                    }
                }
                catch (Exception ex)
                {
                    // 单个 NCX 损坏不应导致整本书无法打开：退化为自动生成章节列表
                    App.Trace($"EpubBook NCX parse failed: {ex.Message}");
                }
            }

            // 无目录：生成章节列表
            var fallback = new List<(string, int, int, string)>();
            for (int i = 0; i < SpineHrefs.Count; i++)
                fallback.Add(($"第 {i + 1} 节", 0, i, ""));
            return fallback;
        }

        /// <summary>章文件名 → 可用来核对目录标题的标签集合（&lt;title&gt;/h1/h2，已归一化）。
        /// 校正目录时按需读取，且同一章只读一次。</summary>
        private readonly Dictionary<int, string[]> _chapterLabels = new();

        /// <summary>邻近查找窗口：这类制作错误通常把条目指向前/后 1~2 个文件。</summary>
        private const int TocAlignWindow = 4;

        /// <summary>
        /// 校正目录条目的“条目 → 章节”链接。部分转换工具生成的 NCX/NAV 会批量错位：
        /// 条目标题本身正确，href 却指向上一两章的文件（实例：“Part 1”指向目录页、
        /// “目录”指向编者序）。照 href 跳转就成了“点 A 进 B”，高亮也会落在错误标题上。
        /// 章节文件自身的 &lt;title&gt;/首个标题与条目标题一致，因此以它为基准：
        /// 仅当原目标明显不匹配时，才把条目改指邻近真正匹配的章节；找不到就保持原样，
        /// 不做猜测。带锚点的“同章小节”不参与（目标通常是对的）；但分组条目
        /// （Part N / 第 N 部）即使带锚点也要校正——它们的锚点常指向别的分部，
        /// 这种情况下以第一个可定位子项的章节为准，并清空旧锚点。
        /// </summary>
        private async Task SafeAlignTocAsync(List<(string Title, int Level, int SpineIndex, string Anchor)> list)
        {
            // 校正是增强：任一步失败都必须整体退回原始目录，不能留下半校正状态
            var original = list.ToArray();
            try
            {
                // 每个条目的“第一个可定位后代章节”：分组条目（Part N / 第 N 部）自身
                // 的链接可能指向别的分部，但子项通常指向正确正文，用它做兜底锚点。
                // O(n)：旧版对每个条目向后做一次线性扫描，深层目录/千章书是 O(n²)。
                // 先求「右侧第一个 Level <= 本层」的边界（单调栈），再求
                // 「右侧第一个可定位章节」；两者组合与原逐项扫描完全等价：
                // 扫描会在边界处停止，取边界之前第一个 SpineIndex >= 0 的条目。
                int n = list.Count;
                var firstChild = new int[n];
                var nextBoundary = new int[n];
                var stack = new Stack<int>();
                for (int i = n - 1; i >= 0; i--)
                {
                    while (stack.Count > 0 && list[stack.Peek()].Level > list[i].Level)
                        stack.Pop();
                    nextBoundary[i] = stack.Count > 0 ? stack.Peek() : n;
                    stack.Push(i);
                }
                var nextLocated = new int[n + 1];
                nextLocated[n] = -1;
                for (int i = n - 1; i >= 0; i--)
                    nextLocated[i] = list[i].SpineIndex >= 0 ? i : nextLocated[i + 1];
                for (int i = 0; i < n; i++)
                {
                    int candidate = nextLocated[i + 1];
                    firstChild[i] = candidate >= 0 && candidate < nextBoundary[i]
                        ? list[candidate].SpineIndex
                        : -1;
                }

                for (int i = 0; i < list.Count; i++)
                {
                    var (title, level, index, anchor) = list[i];
                    if (index < 0 || index >= SpineHrefs.Count) continue;
                    bool isGroup = firstChild[i] >= 0;
                    // 带锚点的是“同章小节”，链接通常正确；只有分组条目且指向的
                    // 是同组内容之前的文件（链接错位）时才需要下列校正
                    if (!string.IsNullOrEmpty(anchor) && (!isGroup || firstChild[i] <= index)) continue;
                    var want = NormalizeTocLabel(title);
                    if (want.Length == 0) continue;
                    if ((await GetChapterLabelsAsync(index)).Contains(want)) continue;

                    int found = -1;
                    // 先近后远、同距离先向后：错位多为“指向了后一章之前的文件”，
                    // 但个别书是反向偏移，所以两边都找
                    for (int d = 1; d <= TocAlignWindow && found < 0; d++)
                    {
                        int fwd = index + d;
                        if (fwd < SpineHrefs.Count && (await GetChapterLabelsAsync(fwd)).Contains(want))
                        {
                            found = fwd;
                            break;
                        }
                        int back = index - d;
                        if (back >= 0 && (await GetChapterLabelsAsync(back)).Contains(want))
                            found = back;
                    }
                    // 标题匹配不到时保持原 href，不猜测到子项：
                    // 分组标题常只存在于 NCX/NAV，前缀 8KB 提取不到是正常现象；
                    // 强行改指子项会让“第 X 部”跳入某个子章节，破坏目录语义。
                    if (found < 0) continue;

                    // 改指到别的章节后，原锚点属于旧文件，必须清空，否则会落到
                    // 新章节里一个无关的小节。普通小节条目不会走到这里。
                    list[i] = (title, level, found, isGroup ? "" : anchor);
                    App.Trace($"TOC align '{title}' ch{index} -> ch{found}");
                }
            }
            catch (Exception ex)
            {
                // 校正是增强：任何异常都整体退回原始目录，不能留下半校正状态
                for (int i = 0; i < original.Length && i < list.Count; i++)
                    list[i] = original[i];
                App.Trace($"TOC align failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 目录校正时补读章节前部的上限（字节）：前 8KB 里找不到标题时，
        /// 最多再读 256KB 找 &lt;title&gt;/首个 h1。够用且不会为核对目录
        /// 把整本书的章节全部完整解压一遍。
        /// </summary>
        private const long ChapterLabelScanBytes = 256 * 1024;

        private async Task<string[]> GetChapterLabelsAsync(int spineIndex)
        {
            // Dictionary 并发读写会抛异常/损坏结构：书库预热与阅读页可能同时触发目录校正
            lock (_chapterLabels)
                if (_chapterLabels.TryGetValue(spineIndex, out var cached)) return cached;
            var h = await RentAsync(_sizeAbortCts.Token);
            string[] labels;
            try
            {
                var entry = FindEntry(h, SpineHrefs[spineIndex]);
                if (entry == null)
                {
                    labels = Array.Empty<string>();
                }
                else
                {
                    labels = ExtractChapterLabels(await ReadEntryPrefixAsync(entry, 8192));
                    // 前 8KB 里没有 <title>/首个 h1 时，不能就此断定「这一章没有标题」：
                    // 章节开头有大段前言、内嵌封面图或长样式时很常见。目录校正把
                    // 「标题取不到」当成「标题不匹配」，会把本来正确的目录项改指到邻章
                    // （邻章恰好同名时目录就跳到错章）。这里补读章节前部再取一次标签，
                    // 仍然取不到才按「无标签」处理。
                    if (labels.Length == 0)
                    {
                        var head = await ReadEntryTextLimitedAsync(entry, ChapterLabelScanBytes);
                        if (!string.IsNullOrEmpty(head))
                            labels = ExtractChapterLabels(head);
                    }
                }
            }
            catch (Exception ex)
            {
                // 不能把空标签当作“读取成功”缓存：否则一次瞬时 IO 异常会被
                // SafeAlignTocAsync 当成“标题不匹配”，把正确目录错指到邻章。
                App.Trace($"EPUB chapter labels read failed ch{spineIndex}: {ex.Message}");
                throw;
            }
            finally
            {
                Release(h);
            }
            lock (_chapterLabels) _chapterLabels[spineIndex] = labels;
            return labels;
        }

        /// <summary>从章节文件开头的一段里取 &lt;title&gt; 与首个 h1/h2（标题都在文档前半段）。
        /// 三者都归一化后作为候选：有的转换把 &lt;title&gt; 写成英文（如 “Table of Contents”），
        /// 真正与目录一致的是正文 h1（“目录”）。</summary>
        private static string[] ExtractChapterLabels(string? html)
        {
            if (string.IsNullOrEmpty(html)) return Array.Empty<string>();
            var labels = new List<string>(3);
            foreach (var pattern in ChapterLabelPatterns)
            {
                var m = pattern.Match(html);
                if (!m.Success) continue;
                var label = NormalizeTocLabel(m.Groups[1].Value);
                if (label.Length > 0 && !labels.Contains(label)) labels.Add(label);
            }
            return labels.ToArray();
        }

        /// <summary>目录标题归一化：去标签、解实体、去掉全部空白（含全角空格），
        /// 使“Part 1　生命的周期”与“Part 1 生命的周期”可直接比较。</summary>
        private static string NormalizeTocLabel(string? s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            s = Regex.Replace(s, "<[^>]+>", " ");
            s = System.Net.WebUtility.HtmlDecode(s);
            var sb = new StringBuilder(s.Length);
            foreach (var ch in s)
                if (!char.IsWhiteSpace(ch)) sb.Append(ch);
            return sb.ToString();
        }

        /// <summary>只读条目开头的一段（不受总长度限制）：目录校正只需 &lt;title&gt;/首个
        /// 标题，不能为核对目录把整本书的章节全部完整解压一遍。</summary>
        private static async Task<string> ReadEntryPrefixAsync(ZipArchiveEntry entry, int maxBytes)
        {
            using var source = entry.Open();
            var buffer = ArrayPool<byte>.Shared.Rent(maxBytes);
            try
            {
                int total = 0, read;
                while (total < maxBytes &&
                       (read = await source.ReadAsync(buffer.AsMemory(total, maxBytes - total))) > 0)
                    total += read;
                // 复用 DecodeXmlText：跟随 BOM 与 XML 声明 / meta charset 解码
                //（GBK 章节按 UTF-8 读会让 <title> 变成替换字符，目录校正静默失效）。
                // 截断处可能切在多字节字符中间，产生一个替换字符，不影响标签匹配。
                var slice = new byte[total];
                Array.Copy(buffer, 0, slice, 0, total);
                return DecodeXmlText(slice);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        /// <summary>
        /// 选出目录用的 &lt;nav&gt;：优先 epub:type="toc"；其次 role="doc-toc"；
        /// 再次在排除 page-list / landmarks 后取条目最多者（这些辅助 nav 的条目数
        /// 常常最多，直接取“最多”会误把页码列表当目录）；最后才退回任意 nav。
        /// </summary>
        private static XElement? FindTocNav(XDocument doc)
        {
            static string Attr(XElement e, string localName) =>
                e.Attributes().FirstOrDefault(a => a.Name.LocalName == localName)?.Value ?? "";
            static bool HasToken(string value, string token) =>
                value.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                     .Any(t => t.Equals(token, StringComparison.OrdinalIgnoreCase));
            static bool IsAuxNav(XElement e) =>
                HasToken(Attr(e, "type"), "page-list") ||
                HasToken(Attr(e, "type"), "landmarks") ||
                HasToken(Attr(e, "role"), "doc-pagelist");

            var navs = doc.Descendants().Where(e => e.Name.LocalName == "nav").ToList();
            if (navs.Count == 0) return null;
            return navs.FirstOrDefault(e => HasToken(Attr(e, "type"), "toc"))
                ?? navs.FirstOrDefault(e => HasToken(Attr(e, "role"), "doc-toc"))
                ?? navs.Where(e => !IsAuxNav(e))
                       .OrderByDescending(e => e.Descendants().Count(d => d.Name.LocalName == "li"))
                       .FirstOrDefault()
                ?? navs.OrderByDescending(e => e.Descendants().Count(d => d.Name.LocalName == "li"))
                       .FirstOrDefault();
        }

        /// <summary>按 LocalName 取直接子元素（不依赖命名空间前缀，兼容不规范的 EPUB）。</summary>
        private static IEnumerable<XElement> ChildElements(XElement el, string localName) =>
            el.Elements().Where(e => e.Name.LocalName == localName);

        private void ParseNavList(XElement? ol, int level, string baseDir,
            List<(string, int, int, string)> list, int parentIdx = -1)
        {
            // 畸形/恶意 EPUB 可以嵌套上万层 <ol><li>；StackOverflowException
            // 在 .NET 中无法捕获，会直接终止进程。目录层级给一个宽松上限即可。
            if (ol == null || level > 64) return;
            foreach (var li in ChildElements(ol, "li"))
            {
                // 链接可能在 <div>/<span> 包裹里（<li><div><a>…</a></div></li>），
                // 只搜直接子元素会得到空标题、丢掉整条目录；但 Descendants 又会抓到
                // 子级 <li> 的链接，所以必须排除更深层 li 的后代。
                static bool NotNestedInLi(XElement e, XElement owner) =>
                    !e.Ancestors().TakeWhile(x => x != owner)
                        .Any(x => x.Name.LocalName == "li");

                var a = li.Descendants().FirstOrDefault(e =>
                    (e.Name.LocalName == "a" || e.Name.LocalName == "span") &&
                    NotNestedInLi(e, li));
                var title = a?.Value.Trim() ?? "";
                var href = a?.Attribute("href")?.Value ?? "";

                // 小节可能是纯锚点（#sec）、指向非 spine 页或与父级同文件：
                // 无法独立定位时继承最近的父章节索引，保证小节目录可见且可点击
                var idx = ResolveTocTarget(href, baseDir, parentIdx);

                // 嵌套小节列表：兼容被 div/nav 等容器包裹的写法，同样排除子级 li 的 ol
                var subOl = li.Descendants().FirstOrDefault(e =>
                    e.Name.LocalName == "ol" && NotNestedInLi(e, li));
                bool isGroup = subOl != null && ChildElements(subOl, "li").Any();

                // 无 href 的分组标题必须保留（SpineIndex = -1）：丢弃会让其子项以
                // “孤儿 Level”进入列表，被 BuildTocHierarchy 误挂到前一个兄弟下面。
                if (!string.IsNullOrEmpty(title) && (idx >= 0 || isGroup))
                    list.Add((NormalizeWs(title), level, idx, AnchorOf(href)));

                ParseNavList(subOl, level + 1, baseDir, list, idx);
            }
        }

        private void ParseNcxPoint(XElement navPoint, int level,
            List<(string, int, int, string)> list, string? baseDir, int parentIdx = -1)
        {
            if (level > 64) return;
            var label = navPoint.Elements().FirstOrDefault(e => e.Name.LocalName == "navLabel");
            var title = label?.Elements().FirstOrDefault(e => e.Name.LocalName == "text")?.Value.Trim() ?? "";
            var src = navPoint.Elements().FirstOrDefault(e => e.Name.LocalName == "content")
                ?.Attribute("src")?.Value ?? "";

            var idx = ResolveTocTarget(src, baseDir, parentIdx);

            // 子 navPoint：标准为直接子级；兼容中间多包了一层容器的非标准 NCX
            var children = ChildElements(navPoint, "navPoint").ToList();
            if (children.Count == 0)
                children = navPoint.Descendants()
                    .Where(e => e.Name.LocalName == "navPoint" &&
                                e.Ancestors().TakeWhile(a => a != navPoint)
                                    .All(a => a.Name.LocalName != "navPoint"))
                    .ToList();
            children = NcxPointsInOrder(children);

            // 与 NAV 一致：无 src 的分组标题保留（SpineIndex = -1），避免子项成为孤儿层级
            if (!string.IsNullOrEmpty(title) && (idx >= 0 || children.Count > 0))
                list.Add((NormalizeWs(title), level, idx, AnchorOf(src)));

            foreach (var child in children)
                ParseNcxPoint(child, level + 1, list, baseDir, idx);
        }

        /// <summary>
        /// NCX 同级条目按 playOrder 排序（规范语义：少数 NCX 的文档顺序并不等于
        /// 阅读顺序）。只要有一个同级条目缺失/非法 playOrder 就整体保持文档顺序，
        /// 避免“部分排序”把原本正确的目录打乱。
        /// </summary>
        private static List<XElement> NcxPointsInOrder(List<XElement> points)
        {
            if (points.Count < 2) return points;
            var orders = new int[points.Count];
            for (int i = 0; i < points.Count; i++)
            {
                if (!int.TryParse(points[i].Attribute("playOrder")?.Value, out var order) || order <= 0)
                    return points;
                orders[i] = order;
            }
            return points.Select((p, i) => (Point: p, Order: orders[i], Index: i))
                .OrderBy(t => t.Order).ThenBy(t => t.Index)
                .Select(t => t.Point).ToList();
        }

        private static string NormalizeWs(string s) =>
            string.Join(' ', s.Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries));

        /// <summary>从 href 提取 # 锚点片段（不含 #）；无锚点返回空串。</summary>
        private static string AnchorOf(string href)
        {
            if (string.IsNullOrEmpty(href)) return "";
            var cut = href.IndexOf('#');
            if (cut < 0 || cut + 1 >= href.Length) return "";
            var anchor = href[(cut + 1)..];
            var q = anchor.IndexOf('?');
            if (q >= 0) anchor = anchor[..q];
            // 非法百分号转义不该让整条目录解析失败：按原样保留锚点
            try { return Uri.UnescapeDataString(anchor).Trim(); }
            catch (UriFormatException) { return anchor.Trim(); }
        }

        /// <summary>目录条目 href → spine 索引；纯锚点/无法定位时回退到父章节索引。</summary>
        private int ResolveTocTarget(string href, string? baseDir, int parentIdx)
        {
            var direct = FindSpineIndex(href, baseDir);
            if (direct >= 0) return direct;
            if (parentIdx >= 0) return parentIdx;
            // 顶层纯锚点（href="#sec"，单文件 EPUB）：锚点由 AnchorOf 保留，
            // 章索引回退到第一个 spine 项；否则整条目录因 idx=-1 被丢弃，
            // 最终降级为自动生成的「第 1 节」。
            var hash = href.IndexOf('#');
            if (hash >= 0 && hash + 1 < href.Length && SpineHrefs.Count > 0) return 0;
            return -1;
        }

        private int FindSpineIndex(string href, string? baseDir, bool hrefAlreadyUnescaped = false)
        {
            // 与 ResolvePath 一致：部分转换工具会写出 Windows 反斜杠路径
            href = (href ?? "").Replace('\\', '/');
            // 同时去掉片段标识与查询串
            var cut = href.IndexOfAny(new[] { '#', '?' });
            var path = cut >= 0 ? href[..cut] : href;
            if (string.IsNullOrEmpty(path)) return -1;
            // 只对 href 本身解码一次：正文链接入口（ResolveLinkCore）已解码过，
            // 目录 / NCX 入口未解码。放在拼 baseDir 之前，也避免把 baseDir 里
            // 合法的 % 再解一遍导致路径被拆成子目录。
            if (!hrefAlreadyUnescaped)
            {
                // 与 ResolvePath 一致：非法百分号转义按原样使用，
                // 否则一个畸形目录项就会让整份目录解析降级
                try { path = Uri.UnescapeDataString(path); }
                catch (UriFormatException) { }
            }
            string resolved;
            // 以 / 开头的是相对压缩包根目录的写法（EPUB 规范不支持，但确实有书这么写）；
            // 此时不能再拼 baseDir，否则会得到重复前缀而解析失败
            bool rootRelative = path.StartsWith('/') || baseDir == null;
            if (rootRelative)
            {
                path = path.TrimStart('/');
                if (path.Length == 0) return -1;
            }
            else
            {
                path = (string.IsNullOrEmpty(baseDir) ? path : baseDir + "/" + path);
            }
            var parts = new List<string>();
            foreach (var p in path.Split('/'))
            {
                if (p == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); }
                else if (p != "." && p.Length > 0) parts.Add(p);
            }
            resolved = string.Join('/', parts);

            // 精确匹配走字典（O(1)）；宽松匹配仍线性（仅目录写法不规范时触发）
            if (SpineIndex.TryGetValue(resolved, out var exact)) return exact;
            // 宽松匹配（目录可能不带目录前缀）
            for (int i = 0; i < SpineHrefs.Count; i++)
                if (SpineHrefs[i].EndsWith("/" + resolved, StringComparison.OrdinalIgnoreCase) ||
                    resolved.EndsWith("/" + SpineHrefs[i], StringComparison.OrdinalIgnoreCase))
                    return i;
            return -1;
        }

        /// <summary>
        /// 正文链接解析入口：与目录解析共用 <see cref="FindSpineIndex"/> 的
        /// 相对路径/URL 解码/宽松匹配规则，避免两套逻辑对同一本书得出不同章节。
        /// 传入的 href 必须是仍未 URL 解码的原串：FindSpineIndex 会先切 #/? 再解码，
        /// 否则文件名里的 %23/%3F 解码成 #/? 后会被误当分隔符而截成另一条路径。
        /// </summary>
        public int FindSpineIndexForHref(string href, string? baseDir) =>
            FindSpineIndex(href, baseDir, hrefAlreadyUnescaped: false);

        /// <summary>该压缩包内路径是否为目录/导航文档（NAV、NCX，或名字像目录的文件）。</summary>
        public bool IsTocDocument(string? zipPath)
        {
            if (string.IsNullOrEmpty(zipPath)) return false;
            var path = zipPath.Replace('\\', '/');
            foreach (var item in Manifest)
            {
                if (!string.Equals(ResolvePath(item.Href).Replace('\\', '/'), path,
                        StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(item.MediaType, "application/x-dtbncx+xml",
                        StringComparison.OrdinalIgnoreCase)) return true;
                if (item.Properties.Split(' ', StringSplitOptions.RemoveEmptyEntries)
                    .Contains("nav", StringComparer.OrdinalIgnoreCase)) return true;
            }
            return LooksLikeTocName(path);
        }

        /// <summary>
        /// 文件名（或片段前缀）是否是「目录」语义。Calibre / Sigil 生成的
        /// 「返回目录」链接常写作 <c>#TOC.xhtml_a1</c>、<c>../toc.ncx</c>、
        /// <c>nav.xhtml#toc</c>；这里只认整名前缀，避免把
        /// <c>Section36.xhtml_sigil_toc_id_36</c> 这类正文锚点误判成目录。
        /// </summary>
        public static bool LooksLikeTocName(string? pathOrName)
        {
            if (string.IsNullOrWhiteSpace(pathOrName)) return false;
            var s = pathOrName.Replace('\\', '/');
            var slash = s.LastIndexOf('/');
            var name = slash >= 0 ? s[(slash + 1)..] : s;
            var query = name.IndexOfAny(new[] { '#', '?' });
            if (query >= 0) name = name[..query];
            if (name.EndsWith(".ncx", StringComparison.OrdinalIgnoreCase)) return true;
            var dot = name.LastIndexOf('.');
            var stem = (dot > 0 ? name[..dot] : name)
                .Replace("_", "").Replace("-", "").Replace(" ", "");
            return stem.Equals("toc", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("nav", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("contents", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("tableofcontents", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("catalog", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("mulu", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("目录", StringComparison.OrdinalIgnoreCase)
                || stem.Equals("目次", StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// 用书库持久化的尺寸表预热（重开同一本书时，全章图片取尺寸零解压）。
        /// 已命中的条目不覆盖——本次会话新解出的值更可信。
        /// </summary>
        public void SeedImageSizes(IEnumerable<KeyValuePair<string, (int Width, int Height)>>? sizes)
        {
            if (sizes == null) return;
            lock (_sizeGate)
            {
                if (_disposed) return;
                foreach (var kv in sizes)
                {
                    if (_sizeTable.Count >= MaxSizeTableEntries) break;
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value.Width <= 0 || kv.Value.Height <= 0) continue;
                    if (!_sizeTable.ContainsKey(kv.Key))
                    {
                        _sizeTable[kv.Key] = kv.Value;
                        _sizeTableOrder.Enqueue(kv.Key);
                    }
                }
            }
        }

        /// <summary>导出已积累的尺寸表（Dispose 前调用：Dispose 会清空表）。
        /// 运行时表本身受 MaxSizeTableEntries 限制，这里整份带走，不再截断——
        /// 旧实现只带最近 800 条并整体替换 sizes.json，导致尺寸表逐次缩水。
        /// 书源写盘时还会与磁盘旧表取并集，双重保证不丢条目。</summary>
        public Dictionary<string, (int Width, int Height)> SnapshotImageSizes()
        {
            lock (_sizeGate)
                return new Dictionary<string, (int Width, int Height)>(
                    _sizeTable, StringComparer.Ordinal);
        }

        public void Dispose()
        {
            // 先置释放标志：在途尺寸预取随后写入负缓存/尺寸表会被立即拒绝，
            // 否则刚清空的表会又被填回去（离页「立即归还内存」失效）。
            List<ZipHandle> snapshot;
            lock (_poolGate)
            {
                _disposed = true;
                // 不置空 _entryNameMap：在途租借的 FindEntry 仍可能用到它
                snapshot = new List<ZipHandle>(_handles);
                _handles.Clear();
            }
            // 中止在途尺寸解压的底层读取。不 Dispose CTS：在途任务可能仍在读它。
            try { _sizeAbortCts.Cancel(); } catch (ObjectDisposedException) { }
            // 立即释放全部 zip 句柄与文件流，并清掉尺寸表与原始字节缓存：
            // 书源离开阅读页即不可再用，清空不会影响任何功能，但能让大数组
            // 不必等待 GC 即可回收。
            lock (_sizeGate)
            {
                _sizeTable.Clear();
                _sizeTableOrder.Clear();
                _sizeFailures.Clear();
                _sizeFailureOrder.Clear();
            }
            // 章节标签（<title>/h1 提取结果）每章一份，千章书有数千个字符串；
            // Dispose 后书源不可再用，一并归还
            lock (_chapterLabels) _chapterLabels.Clear();
            ClearImageByteCache();
            foreach (var h in snapshot) h.Dispose();
        }
    }
}
