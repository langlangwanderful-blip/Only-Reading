using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media.Imaging;
using System.Threading.Tasks;

namespace 只是阅读.Services
{
    /// <summary>
    /// 书页排版样式：字号、字体、行距倍数统一从这里计算行高与段后距，
    /// 保证不同行距档位下行高与段落间距协调。
    /// </summary>
    public sealed record BookStyle(double FontSize, string FontFamily, double LineSpacing)
    {
        /// <summary>正文行高（DIP）。</summary>
        public double LineHeight => FontSize * LineSpacing;

        /// <summary>
        /// 段落后间距（DIP）：行距越宽松，段落之间的间隔也相应增大，
        /// 避免大行距档位下“行间比段落之间还空”的违和感。
        /// 基准 0.40em：各行距档位下段落分隔都清晰可辨，又不喧宾夺主。
        /// </summary>
        public double ParagraphGap => FontSize * (0.48 + (LineSpacing - 1.4) * 0.60);
    }

    /// <summary>目录页码估算的一次性输入：正文字符数与章内各锚点的正文偏移。</summary>
    public sealed class ChapterEstimateData
    {
        public int Chars { get; set; }
        /// <summary>锚点 id → 该锚点之前的正文字符数（0 起）。</summary>
        public Dictionary<string, int> AnchorOffsets { get; set; } =
            new(StringComparer.Ordinal);
    }

    public interface IBookSource
    {
        string Title { get; }
        string Author { get; }
        int ChapterCount { get; }
        IReadOnlyList<TocEntry> Toc { get; }
        string GetChapterTitle(int chapterIndex);

        /// <param name="maxImageWidth">当前栏可用宽度，用于把插图等比限定在栏内</param>
        /// <param name="maxImageHeight">当前栏可用高度，防止高于一整栏的插图被裁切</param>
        /// <param name="rasterizationScale">当前窗口 DPI 缩放比：图片按显示尺寸解码时
        /// 据此得到正确的物理解码像素，跨不同 DPI 显示器时需分别缓存</param>
        /// <param name="tableHeight">表格行带的高度预算：分页模式传当前栏高，
        /// 滚动模式传 <see cref="double.PositiveInfinity"/> 表示不限制、由滚动容器承载。
        /// 传 <see cref="double.NaN"/> 时沿用 <paramref name="maxImageHeight"/>。</param>
        /// <param name="maxTopLevelNodes">首屏解析预算：最多解析多少个正文元素。
        /// 预算会传入嵌套容器（body&gt;div 包整章时同样生效），不只看 body 的直接子节点。
        /// 首屏只需要前一两页的内容，先解析一小批可以让打开/切章立刻出页，
        /// 余下内容由 <see cref="ChapterContent.HasMoreTopLevel"/> 标记、随后整章补齐。
        /// 默认 int.MaxValue 表示整章解析。</param>
        Task<ChapterContent> GetChapterBlocksAsync(int chapterIndex, double maxImageWidth,
            double maxImageHeight, double rasterizationScale = 1.0,
            double tableHeight = double.NaN, CancellationToken ct = default,
            int maxTopLevelNodes = int.MaxValue);

        /// <summary>
        /// 分页模式专用：优先返回「可流式续解」的章节内容（段落级懒加载）。
        /// 返回值的 <see cref="ChapterContent.ParseMoreAsync"/> 非空时，排版流会在需要更多
        /// 段落时按需续解；为 null 时退回 <see cref="GetChapterBlocksAsync"/> 的原有行为
        /// （首屏前缀解析 + 后续整章补齐）。
        /// 默认实现直接按首屏预算转发。
        /// </summary>
        Task<ChapterContent> GetChapterBlocksStreamingAsync(int chapterIndex, double maxImageWidth,
            double maxImageHeight, double rasterizationScale, double tableHeight,
            CancellationToken ct, int initialTopLevelNodes, string? seekText = null)
            => GetChapterBlocksAsync(chapterIndex, maxImageWidth, maxImageHeight, rasterizationScale,
                tableHeight, ct, initialTopLevelNodes);

        Task<string> GetChapterPlainTextAsync(int chapterIndex, CancellationToken ct = default);

        /// <summary>
        /// 目录页码估算专用：一次返回与锚点偏移同口径的正文字符数与章内锚点偏移。
        /// EPUB 书源覆盖为「清洗后 body 节点」解析；TXT 等书源沿用纯文本口径（无锚点）。
        /// </summary>
        async Task<ChapterEstimateData> GetChapterEstimateDataAsync(int chapterIndex,
            CancellationToken ct = default)
            => new()
            {
                Chars = XhtmlBlockParser.CountEstimateChars(
                    await GetChapterPlainTextAsync(chapterIndex, ct).ConfigureAwait(false))
            };

        /// <summary>
        /// 只解码 <see cref="ChapterContent.PendingImages"/> 中指定下标的插图，
        /// 用于「只解当前页及其前后各一页」的按需解码——图多的章节打开时
        /// 不必等全部插图解码完，未解到的插图翻到附近时再补。
        /// 解码顺序沿用调用方给定的顺序（调用方按距当前页远近排序），重复下标只解一次。
        /// 默认空实现（无插图的书源）。
        /// </summary>
        Task DecodePendingRangeAsync(ChapterContent content, IEnumerable<int> indices,
            CancellationToken ct = default)
            => Task.CompletedTask;

        /// <summary>
        /// 后台预热相邻章节（XHTML / CSS / 图片头部尺寸），让翻章时的排版
        /// 阶段零 I/O。默认空实现；预取失败不影响任何功能。
        /// </summary>
        Task PrefetchNeighborAsync(int chapterIndex, CancellationToken ct = default)
            => Task.CompletedTask;

        /// <summary>
        /// 导出书源已积累的「zip 路径 → 像素尺寸」表（供书库持久化，重开同一本书时
        /// 免去全章图片头解压）。无插图概念的书源返回 null。
        /// 注意：必须在书源 Dispose 之前调用（Dispose 会释放尺寸表）。
        /// </summary>
        Dictionary<string, (int Width, int Height)>? SnapshotImageSizes() => null;

        /// <summary>
        /// 热更新排版样式（字号/字体/行距）。仅影响后续 GetChapterBlocksAsync
        /// 的产出，不重新打开容器、不重解目录、不清任何缓存，
        /// 供阅读设置变化时复用已打开的书源。
        /// </summary>
        void UpdateStyle(BookStyle style);

        void Dispose();
    }

    public class TocEntry
    {
        public string Title { get; set; } = "";
        public int Level { get; set; }
        /// <summary>所在章节（spine 索引）。-1 表示无链接的分组标题（如“第一部”），
        /// 仅用于目录层级展示与展开/收起，不可导航。</summary>
        public int ChapterIndex { get; set; }
        /// <summary>章内锚点（href 的 # 片段，如 page_18）；空表示章节开头。</summary>
        public string Anchor { get; set; } = "";
    }

    /// <summary>
    /// 一章的解析结果：可分页的 Block 列表，以及锚点表。
    /// 锚点是一个零尺寸可视元素（InlineUIContainer），挂入可视树后可沿视觉树
    /// 确定它落在哪个栏/页——用于目录定位“同一文件内的具体篇目”。
    /// </summary>
    public sealed class ChapterContent
    {
        public required List<Block> Blocks { get; set; }
        /// <summary>锚点名 → 零尺寸标记元素。</summary>
        public Dictionary<string, FrameworkElement> Anchors { get; init; } = new();
        /// <summary>
        /// 重开书籍 / 从章节中部恢复时，解析阶段为直达目标页把起点之前的顶层节点
        /// 整体跳过（不物化、也不登记锚点）。这里留下那些节点里的 id 集合：
        /// 它们必然位于排版起点之前，阅读页据此判定同页目录条目组中的当前位置，
        /// 否则「第一册」「第一部」这类共用章首页的条目会全部退化成章首条目。
        /// </summary>
        public HashSet<string> SkippedAnchorIdsBeforeStart { get; init; } =
            new(StringComparer.Ordinal);
        /// <summary>
        /// 被跳过的锚点 → 该锚点之前的正文字符数（0 起，只统计非空白字符）。
        /// 目录页码据此按“正文位置”估算章内页，而不是按目录顺序均摊：
        /// 「第一册」「第一部」这类紧挨在文件开头的条目字符位置相同，必须显示同一页。
        /// 只在重开书籍 / 从章中部恢复时由 seek 解析填充；未跳过的锚点不必登记，
        /// 它们会走物化标记元素的真实页映射。
        /// </summary>
        public Dictionary<string, int> SkippedAnchorOffsetsBeforeStart { get; init; } =
            new(StringComparer.Ordinal);
        /// <summary>
        /// 章节文件自身的标题（正文第一个 h1，没有则 h2 的文字）。目录元数据
        /// 不可靠时（同一文件被多个目录条目共用、条目指向别的文件）顶栏以它为准：
        /// 它描述的是“读者当前看到的这一章”，而不是目录声称的位置。
        /// </summary>
        public string? Heading { get; set; }
        /// <summary>
        /// 待延迟解码的插图（按文档顺序，同一 CacheKey 已合并为一项）。
        /// 布局阶段只解了图片头部拿到显示尺寸，像素解码由书源在后台按优先级补——
        /// 打开图多的章节不必等全部插图解码完才显示正文。无插图的书源留空。
        /// setter 供书源在解析完成后把待解码列表挂回。
        /// </summary>
        public List<PendingImage> PendingImages { get; set; } = new();
        /// <summary>
        /// 本章脚注/尾注定义：注释锚点名 → 注释正文（纯文本，保留开头的 [1] 编号）。
        /// 解析阶段从整章 XHTML 收集，不受首屏前缀限制——注释通常在章末，
        /// 正文只排了前几页时也能点击注释标记弹出内容。没有注释的章节为空。
        /// </summary>
        public Dictionary<string, string> Footnotes { get; init; } =
            new(StringComparer.Ordinal);

        /// <summary>
        /// 解析被首屏预算截断，本章后面还有内容（首屏快速路径）。
        /// 为 true 时阅读页会在首屏显示后自动做一次整章解析与排版补齐。
        /// </summary>
        public bool HasMoreTopLevel { get; set; }

        /// <summary>
        /// 整个 spine 条目只有导航（landmarks / page-list 等非 toc 的 &lt;nav&gt;），
        /// 没有任何可读正文。Calibre、Kindle 转制的 EPUB 常把这类“导航页”当成
        /// 独立章节：其它阅读器直接跳过，阅读页也应跳过，而不是为它排一张
        /// 「本章节为空」的空白页。为 true 时 <see cref="Blocks"/> 只是占位段落。
        /// </summary>
        public bool NavigationOnly { get; set; }

        /// <summary>
        /// 章节解析是否已完整结束。为 false 时 <see cref="Blocks"/> 仍会在排版流
        /// 调用 <see cref="ParseMoreAsync"/> 后继续增长（段落级懒加载）。
        /// </summary>
        public bool IsComplete { get; set; } = true;

        /// <summary>
        /// 按需再解析一小批顶层块（段落级懒加载）。返回本次新增的 Block 数；
        /// 返回 0 表示解析已结束。为 null 表示本内容不支持流式续解。
        /// </summary>
        public Func<CancellationToken, Task<int>>? ParseMoreAsync { get; set; }
    }

    /// <summary>
    /// 一条待延迟解码的插图请求：布局阶段已按头部尺寸定好 Image 的显示宽高，
    /// 只差把解码后的位图源赋给 <see cref="Targets"/> 里的全部 Image 元素
    /// （同一 src 在一章内多次出现时共享一次解码）。
    /// </summary>
    public sealed class PendingImage
    {
        /// <summary>解码缓存键：书源据此判断是否已解码过、直接复用位图源。</summary>
        public required string CacheKey { get; init; }
        public required string Src { get; init; }
        public required int ChapterIndex { get; init; }
        /// <summary>解码宽度（DIP，Logical 解码模式）。setter：同一张图在一章内
        /// 被指定不同显示尺寸时，登记阶段取各项最大值（大尺寸那处不被拉模糊）。</summary>
        public required int TargetWidth { get; set; }
        /// <summary>解码高度（DIP，Logical 解码模式）。</summary>
        public required int TargetHeight { get; set; }
        /// <summary>同一张图在解码完成后又遇到更大的显示尺寸：缓存里的旧位图
        /// 不能直接复用，解码流水线必须忽略缓存并按新尺寸重解一次。</summary>
        public bool NeedsReDecode { get; set; }
        /// <summary>图片原始像素宽（从文件头解析得到，未经缩放）。
        /// 缓存里存的是像素尺寸，显示尺寸每次按当前栏宽高/字号重算，
        /// 以便改字号、改边距时复用同一份位图源而不重新解码。</summary>
        public required int PixelWidth { get; init; }
        /// <summary>图片原始像素高（从文件头解析得到，未经缩放）。</summary>
        public required int PixelHeight { get; init; }
        public required double RasterizationScale { get; init; }
        /// <summary>等待赋值的 Image 元素（显示尺寸已定，赋值后即刻渲染）。</summary>
        public required List<Image> Targets { get; init; } = new();
    }
}
