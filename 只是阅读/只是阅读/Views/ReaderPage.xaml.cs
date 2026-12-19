using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Microsoft.UI.Xaml.Documents;
using Windows.System;
using Windows.Storage.Pickers;
using WinRT.Interop;
using 只是阅读.Models;
using 只是阅读.Services;

namespace 只是阅读.Views
{
    /// <summary>
    /// 阅读器页面：使用原生 RichTextBlock + RichTextBlockOverflow 溢出链实现分页，
    /// 全程不使用任何网页技术。
    /// </summary>
    public sealed partial class ReaderPage : Page
    {
        private LibraryBook _book = null!;
        private IBookSource? _source;
        private readonly List<Border> _pages = new();
        private int _chapterIndex;
        private int _currentPage;
        /// <summary>最后一次真正显示给读者的位置：排版中 _chapterIndex/_currentPage
        /// 会被提前改成新章/新页，离页保存只能用这份「已提交」位置。</summary>
        private int _committedChapter = -1;
        private int _committedPage;
        /// <summary>当前「预加载窗口」（闭区间，当前页 ±1），仅用于邻页解码与锚点分批扫描。
        /// 注意：所有页始终挂在 PageStage 上，只有显隐之别；一章正文是一条跨页的
        /// RichTextBlock 溢出链，摘掉任一中间页都会断链，章末最后一栏会拿不到文字。</summary>
        private int _attachedPageStart = int.MaxValue;
        private int _attachedPageEnd = int.MinValue;
        /// <summary>已挂进 PageStage 的页数（页只在尾部追加）：翻页时据此只补挂新增页，
        /// 不必每页都扫一遍 `_pages` 的 Parent。与可视树不一致时自动退回全量扫描。</summary>
        private int _attachedPageCount;
        /// <summary>锚点跳转（同章回链起点前锚点、跨章正文链接）的“延迟显示”状态：
        /// 旧页保持可见，新页隐藏挂树，等锚点页测出后一次性提交，避免先露章首。</summary>
        private sealed class BacklinkRevealState
        {
            public BacklinkRevealState(int fallbackPage)
            {
                FallbackPage = fallbackPage;
            }

            public CancellationTokenSource Cts { get; } = new();
            /// <summary>回链前真正显示的页；锚点始终测不到时退回这里，而不是露出章首。</summary>
            public int FallbackPage { get; }
            /// <summary>仍在异步建“锚点→页”映射的轮次；看门狗必须等它归零再兜底。</summary>
            public int ActiveMappings;
            /// <summary>本轮分页已产出首屏并挂树；此前看门狗不得兜底（新页尚不存在）。</summary>
            public int PaginationReady;
            public bool Finished;
        }
        private BacklinkRevealState? _backlinkReveal;
        private string _chapterPlainText = "";
        /// <summary>_chapterPlainText 已对应哪个章节（-1=需惰性生成）。
        /// 书签摘要才用得到纯文本，打开/翻章不再预先对整章跑去标签正则。</summary>
        private int _plainTextChapter = -1;
        /// <summary>当前章节文件自身的标题（正文第一个 h1/h2）：目录条目指错文件或
        /// 多个条目共用同一文件时，顶栏以它为准，保证“写的就是眼前这一章”。</summary>
        private string? _chapterHeading;
        /// <summary>各章最近一次完整排版得到的页数。改字号时用它按字号/行距比例
        /// 估算新页数，直接排到估算目标页显示，不再等整章排完才落位。</summary>
        private readonly Dictionary<int, int> _chapterFinalPageCounts = new();
        /// <summary>上一次分页实际使用的字号/行距（估算新页数的基准）。</summary>
        private double _lastTypographyFontSize = double.NaN;
        private double _lastTypographyLineSpacing = double.NaN;
        private bool _isPaginating;
        /// <summary>本轮排版异常后已经重试过一次：成功路径会复位，
        /// 避免同一章异常反复重排形成无限循环。</summary>
        private bool _paginateFailureRetried;
        /// <summary>本章锚点表（id → 零尺寸标记元素），用于目录定位同文件内篇目。</summary>
        private Dictionary<string, FrameworkElement> _currentAnchors = new();
        /// <summary>锚点名 → 页码（挂入可视树后建立），同章目录跳转直接查表，瞬时到达。</summary>
        private Dictionary<string, int> _anchorPageMap = new();
        /// <summary>本次排版从章中间开始（重开书籍 / 检查点回退 / 改版式）时，
        /// 落在起点之前的目录锚点 → 它在当前页码坐标系中的位置。
        /// 这些锚点在解析/裁块阶段就被跳过，没有物化标记元素，因此永远不会出现在
        /// <see cref="_anchorPageMap"/> 里；但「第一册」「第一部」这类共用章首页的
        /// 目录条目必须靠它们与当前页的相对顺序区分，否则会一律退化成章首条目。
        /// 值只是“起点前最后一页”附近的近似位置，因此目录页码只拿它当上限
        ///（锚点确定排在起点之前，页码不可能晚于它），不直接当作页码使用。</summary>
        private readonly Dictionary<string, int> _anchorPageBeforeStart = new(StringComparer.Ordinal);
        /// <summary>本次排版起点之前被 seek/裁块跳过的全部锚点（含脚注回链等非目录锚点）。
        /// 这些锚点同样没有物化标记，永远不会进入 <see cref="_anchorPageMap"/>；
        /// 与 <see cref="_anchorPageBeforeStart"/> 只登记目录条目不同，这里供正文链接
        /// 判断“目标确实存在，只是排在本次排版起点之前”，以便从章首重排重新登记。</summary>
        private readonly HashSet<string> _anchorIdsBeforeStart = new(StringComparer.Ordinal);
        /// <summary>排版起点之前被 seek/裁块跳过的目录锚点 → 它在章节正文中的字符偏移。
        /// 来自书源解析器的 SkippedAnchorOffsetsBeforeStart，与 TocEstimateService 的
        /// 折算口径一致。它不随重排版、锚点映射重建而失效：目录页码始终按锚点的
        /// 正文位置推算，紧挨章首的「第一册」「第一部」因此固定落在同一估算页，
        /// 不会因为真实页映射缺失而退化成按目录序号均摊（ chapterPages/2 → 70 页）。</summary>
        private readonly Dictionary<(int Chapter, string Anchor), int> _anchorCharOffsets = new();
        /// <summary>上次建立锚点映射时覆盖到的页窗口 [起, 止] 与当时的页总数：窗口没扩大、
        /// 页数也没增长时不必重扫（原先每翻一页都把全部目录锚点上溯一遍视觉树）。</summary>
        private int _anchorMapScannedStart = int.MaxValue;
        private int _anchorMapScannedEnd = int.MinValue;
        private int _anchorMapScannedPages = -1;
        /// <summary>本章目录条目引用到的锚点集合：锚点→页映射只需覆盖这些点，
        /// 不必为正文里全部 id（脚注、图片等）反复遍历视觉树。</summary>
        private readonly HashSet<string> _chapterTocAnchors = new(StringComparer.Ordinal);
        /// <summary>正文超链接指名要跳到的锚点。它通常不在目录里（脚注、目录页某一行），
        /// 但同样必须并入锚点映射与完整性判断，否则跨章点击永远等不到它、
        /// 只能停在新章首页，表现为「点了没反应」。</summary>
        private string? _linkAnchor;
        /// <summary>栏元素（RTB/Overflow）→ 页码，用于沿视觉树定位锚点所在页。</summary>
        private Dictionary<FrameworkElement, int> _columnToPage = new();
        /// <summary>栏元素 → 承载它的源 RichTextBlock：从溢出栏取文字位置时必须用它
        /// 调用 Select（TextPointer 属于整篇文档）。建页时随栏一起记账。</summary>
        private Dictionary<FrameworkElement, RichTextBlock> _columnToSource = new();
        /// <summary>重开书籍时按正文锚点直达目标页：0..N-1 是占位空页，
        /// 读者往回翻到这些页时退回正常排版（从章首重排）。0 表示未使用锚点直达。</summary>
        private int _resumePlaceholderCount;
        /// <summary>本轮打开书籍已经尝试过正文锚点直达（避免每次分页都尝试）。</summary>
        private bool _resumeAnchorTried;
        /// <summary>已记录正文锚点的页码（-1=未记录）：同一页不重复做选区取样。</summary>
        private int _pageAnchorCapturedPage = -1;
        /// <summary>本章已读页的正文检查点：页码 → 页首正文片段。往回翻时据此直达目标页。</summary>
        private Dictionary<int, string> _pageAnchors = new();
        /// <summary>同一会话内各章的按页检查点：切章后回到原章时仍能往回快速翻。
        /// 只保留当前章附近有限章数（见 <see cref="MaxChapterAnchorMaps"/>）：
        /// 这是可重建的加速缓存，长会话翻上千章时不能让它无界增长。</summary>
        private readonly Dictionary<int, Dictionary<int, string>> _anchorsByChapter = new();
        /// <summary>会话内保留的章锚点表上限（按距当前章的距离裁剪）。</summary>
        private const int MaxChapterAnchorMaps = 32;
        /// <summary>写进书籍进度的按页检查点总量上限（优先保留当前章附近）。</summary>
        private const int MaxBookChapterPageAnchors = 3000;
        private int _pageAnchorsChapter = -1;
        private string _pageAnchorsLayoutKey = "";
        /// <summary>后台为“已排版但没显示过”的页补录页首索引，供双向跳转使用。</summary>
        private CancellationTokenSource? _anchorCaptureCts;
        private bool _anchorCaptureScheduled;
        private bool _anchorCapturePending;
        /// <summary>各章“最后停留页”的正文锚点：往回进入上一章时直达那一页。</summary>
        private readonly Dictionary<int, (int Page, string Text)> _chapterEndAnchors = new();
        private string _chapterEndAnchorsLayoutKey = "";
        /// <summary>排版几何变化（边距/栏距/窗口尺寸/字号）时暂存的“当前页正文锚点”：
        /// 新布局下按它恢复同一段正文，避免改边距后页面内容整体跳走。</summary>
        private string? _pendingLayoutAnchor;
        /// <summary>取样正文锚点时临时使用的透明选中高亮，避免翻页瞬间闪一下选区。</summary>
        private readonly SolidColorBrush _anchorSelectionBrush =
            new(Microsoft.UI.Colors.Transparent);
        /// <summary>占位空页的 Tag：建页逻辑据此在当前页之后新开真实页，
        /// 而不是把正文塞进上一张占位页。</summary>
        private const string ResumePlaceholderTag = "resume-placeholder";
        /// <summary>待解码插图元素 → 页码（建页时按段记账，取代挂树后视觉树上溯）。
        /// 未覆盖到的图片在 <see cref="PreparePendingDecoding"/> 中回退视觉树上溯，
        /// 仍定位不到才按「总是需要解」处理。</summary>
        private Dictionary<Image, int>? _pendingImageToPage;

        // —— 滚动阅读模式相关状态 ——
        /// <summary>滚动模式下当前章内的滚动进度比例（0~1），用于进度条 / 进度保存 / 位置还原。</summary>
        private double _scrollFrac;
        /// <summary>进入章节或重排时“待恢复”的滚动比例；为 null 时 RenderScrollAsync 沿用当前 _scrollFrac。</summary>
        private double? _pendingScrollFrac;
        /// <summary>重排 / 跨阅读模式 / 按比例跳转时的章内比例：首屏仍走快路径只排一两页
        /// 立即出图，等本章流式排版把页数排全后再用<b>最终页数</b>换算页码落位。
        /// 不能拿首屏预热的一两页当分母（旧实现因此在改字号后跳回章首）。</summary>
        private double? _pendingLayoutFraction;
        /// <summary>精修前用户已主动翻页：放弃精修，尊重用户当前浏览位置。</summary>
        private bool _layoutFractionTurned;
        /// <summary>滚动模式下锚点名 → 滚动内容坐标偏移（相对 ScrollHost 内容原点），目录定位与“当前位置”高亮依赖它。</summary>
        private Dictionary<string, double> _anchorScrollMap = new();
        /// <summary>是否为滚动阅读模式（读取全局设置）。</summary>
        private bool IsScrollMode => ReaderSettings.Current.ScrollMode;
        /// <summary>把任意比例钳制到 [0,1]。</summary>
        private static double ClampFrac(double f) =>
            !double.IsFinite(f) ? 0 : f < 0 ? 0 : f > 1 ? 1 : f;
        /// <summary>当前滚动比例（基于 ScrollHost 可视高度）。</summary>
        private double ScrollableFrac() =>
            ScrollHost.ScrollableHeight > 0 ? ClampFrac(ScrollHost.VerticalOffset / ScrollHost.ScrollableHeight) : 0;

        /// <summary>目标偏移对应的滚动比例。ChangeView 的视口更新要下一帧才生效，
        /// 调用后立刻读 VerticalOffset 只会拿到旧值（进度条回弹、进度存错）。</summary>
        private double ScrollFracForOffset(double offset) =>
            ScrollHost.ScrollableHeight > 0 ? ClampFrac(offset / ScrollHost.ScrollableHeight) : 0;

        // —— 目录折叠（大章节 → 小章节层级）——
        /// <summary>目录层级的根行（大章节）。书源扁平 Toc 一次性组织，之后不再重建。</summary>
        private readonly List<TocRow> _tocRoots = new();
        /// <summary>目录列表的显示集合：组行展开时子行插在其后，收起时移除。</summary>
        private readonly System.Collections.ObjectModel.ObservableCollection<TocRow> _tocDisplay = new();
        /// <summary>扁平条目 → 层级行 的映射：选中同步时 O(1) 定位当前行。</summary>
        private readonly Dictionary<TocEntry, TocRow> _tocEntryToRow = new();

        // —— 目录行页码（全书连续页码；分页模式下按章累计）——
        /// <summary>各章页数：目录行据此累计全书页码。来自与排版无关的估算表
        ///（TocEstimateService），一旦载入便不随版式/窗口变化而失效或重测。</summary>
        private readonly Dictionary<int, int> _chapterPageCounts = new();
        // —— 页数前缀和缓存 ——
        // TotalBookPages / PagesBeforeChapter 在每次翻页的 UpdateStatus 里都会被调用
        // （进度条 + 底栏各一次），原来每次都线性遍历全部章节：千章书每翻一页要做
        // 2000+ 次字典查找。这里按版本号缓存一次前缀和，只有 _chapterPageCounts
        // 变化（换书清空 / 估算表套用）时才失效。
        private int _pageCountsVersion;
        private int _pagePrefixVersion = -1;
        private int _pagePrefixChapterCount = -1;
        /// <summary>prefix[i] = 第 i 章之前的总页数；-1 表示前面仍有章节页数未知。</summary>
        private int[] _pagePrefix = Array.Empty<int>();
        /// <summary>最后一个「前面章节页数全部已知」的章号（prefix 可安全取到该下标）。</summary>
        private int _pagePrefixKnownUpTo;
        /// <summary>估算页码表的载入序号：换书/离页后作废旧的后台载入结果。</summary>
        private int _tocEstimateLoadSeq;
        /// <summary>估算页码后台构建的专用取消源：换书/离页时中止逐章纯文本扫描。</summary>
        private CancellationTokenSource _tocEstimateCts = new();
        /// <summary>目录条目在所属章节内的顺序（0 基，同章条目总数）：锚点尚未定位时按顺序估算章内页偏移。</summary>
        private readonly Dictionary<TocEntry, (int Index, int Count)> _tocEntryOrdinal = new();
        /// <summary>当前排版几何的缓存键：阅读锚点 sidecar 与页数缓存的换算都按它区分。</summary>
        private string _currentLayoutKey = "";

        /// <summary>排版期间点击目录被暂存的目标行：本轮结束后再执行，避免点击被静默丢弃。</summary>
        private TocRow? _deferredTocJump;
        /// <summary>排版期间点击正文超链接被暂存的目标：本轮结束后再跳转。</summary>
        private BookLinkTarget? _deferredBookLink;
        /// <summary>排版期间暂存的翻页意图（±1 计数，反方向点击相互抵消，±4 封顶）：
        /// 本轮分页结束后按暂存次数重放。图多章节排版可达数百毫秒，此期间的连点
        /// 翻页原先被静默丢弃，主观上就是「卡了/没响应」。</summary>
        private int _deferredPageTurn;
        /// <summary>排版期间暂存的翻章意图（±1，后点击的覆盖先点击的）：
        /// 本轮分页结束后执行一次，与 _deferredTocJump 同理。</summary>
        private int _deferredChapterDelta;

        // —— 页面级懒加载：章节打开时只排“目标页 + 1 页缓冲”，余下页在后台流式补齐 ——
        /// <summary>本章排版流尚未跑完：页数还在增长，末尾页尚未生成。</summary>
        private bool _layoutStreaming;
        /// <summary>本轮后台流式排版异常中断：本章剩余内容没有排出来。
        /// 翻到末尾时必须重试本章，绝不能按“排版完成”的语义跳下一章（会跳过正文）。</summary>
        private bool _layoutStreamFailed;
        /// <summary>本章触发过分页栏数上限（8000 栏）而截断：只提示一次，
        /// 并引导用户切到滚动模式完整阅读。新一轮分页会复位。</summary>
        private bool _layoutTruncationNotified;
        /// <summary>后台补齐本章排版的完成任务；需要尚未生成的页时 await 它。</summary>
        private Task? _layoutCompletionTask;
        /// <summary>排版轮次代号：旧轮的后台任务不得改写新一轮的流式状态 / 章级缓存。</summary>
        private int _layoutGeneration;
        /// <summary>已在等待后台补页：期间的连点先暂存，避免并发翻页/误翻章。</summary>
        private bool _layoutStreamingWait;
        /// <summary>后台流每接上新页就置位：翻到缓冲区边缘时只等「再多一页」，
        /// 而不是等整章排完（真正的页面级懒加载）。</summary>
        private TaskCompletionSource<bool>? _layoutPageAvailable;
        /// <summary>本轮排版流的状态对象（翻页等不到新页时通过它请求“立刻延展一次”）：
        /// 只在流式排版期间有效，新一轮分页会换成新实例。</summary>
        private LayoutStreamState? _layoutStreamState;
        /// <summary>按需生产的页数前瞻：已经领先当前页这么多页时，后台排版主动暂停，
        /// 不再把整章排完——真正按阅读进度生产页面，打开大章节不再有后台长任务。</summary>
        private const int LayoutLookaheadPages = 3;
        /// <summary>后台排版暂停时的唤醒信号：翻页 / 锚点定位 / 按比例落位会触发。</summary>
        private TaskCompletionSource<bool>? _layoutDemand;
        /// <summary>本轮需要整章排完（锚点定位、保持比例落位等场景），不再按前瞻页数暂停。</summary>
        private bool _layoutDemandAll;
        /// <summary>待解码插图的“图 → 页码”映射是否已完整（未完整时暂不解码未映射的图）。</summary>
        private bool _pendingMappingComplete = true;

        // —— 插图按需解码（只解当前页附近，避免打开图多章节时长时间占满 CPU）——
        /// <summary>本次分页的解析结果（含待解码插图列表）。重排/翻章时整体替换。</summary>
        private ChapterContent? _currentContent;
        /// <summary>当前章的脚注定义（锚点名 → 注释正文）。注释在章末，正文首屏
        /// 只排了前几页时也能直接弹出，不依赖锚点是否已登记到可视树。</summary>
        private Dictionary<string, string> _chapterNotes = new(StringComparer.Ordinal);
        private int _chapterNotesIndex = -1;
        private Flyout? _noteFlyout;
        /// <summary>待解码插图下标 → 全部出现页码（空列表 = 未能定位，按“总是需要解”处理）。
        /// 同一 src 在一章内可能出现多次（问答框头像、题花等），只要任一出现位置进入
        /// 解码窗口就解码整组；只记最小页码会把后页出现的同图漏解，永久空白。</summary>
        private List<int>[]? _pendingPagesOf;
        /// <summary>待解码插图下标 → 是否已解码。</summary>
        private bool[]? _pendingDecoded;
        /// <summary>待解码插图下标 → 已尝试解码次数。坏图/超大图会一直解不出来，
        /// 不设上限就会每次翻页都重新解压+解码+写日志（trace.log 被刷屏）。</summary>
        private int[]? _pendingAttempts;
        /// <summary>单张插图的解码尝试上限：超过后本章内不再重试（重开书会重新计数）。</summary>
        private const int MaxDecodeAttempts = 3;
        private CancellationTokenSource _decodeCts = new();
        /// <summary>滚动模式：是否有新的视口解码请求待处理
        /// （合并连续滚动产生的重复请求，一次只跑一个批次）。</summary>
        private bool _scrollDecodeRequested;
        /// <summary>滚动模式的「待解码插图下标 → 内容坐标 Y」缓存：图片位置在同一版排版下
        /// 不变，量到一次就复用（原先每次滚动停下都要对每张图做一次 TransformToVisual）。</summary>
        private double?[]? _scrollImageOffsets;
        /// <summary>滚动模式视口解码带：视口上方多解 1 屏、下方多解 1.5 屏。</summary>
        private const double ScrollDecodeScreensAbove = 1.0;
        private const double ScrollDecodeScreensBelow = 1.5;

        // —— 目录折叠动画 ——
        /// <summary>收起淡出窗口内的组行：窗口内忽略该行的再次切换，防两阶段错序。</summary>
        private readonly HashSet<TocRow> _tocAnimating = new();
        /// <summary>列表默认容器过渡（面板入场重播依赖）。折叠/展开的插入与移除期间
        /// 临时换空：系统 AddDelete/Reorder 过渡在虚拟化下触发时机不定（动画时有时无
        /// 的根源），与显式合成动画叠加还会互相打架，操作完成后即恢复。</summary>
        private TransitionCollection? _tocContainerTransitions;

        /// <summary>收起第一阶段：子行原位淡出时长。</summary>
        private const int TocFadeMs = 140;
        /// <summary>收起淡出时相邻行之间的错峰间隔。</summary>
        private const int TocFadeStaggerMs = 8;
        /// <summary>收起淡出的最大错峰：行数很多时不再继续拉长总时长。</summary>
        private const int TocFadeStaggerMaxMs = 80;
        /// <summary>展开/收起第二阶段：子树推移与下方行归位时长。</summary>
        private const int TocMoveMs = 220;

        // —— 目录悬浮阴影保持 ——
        // 集合增删会使受影响行容器的视觉状态复位为 Normal；指针未离行时
        // PointerEntered 不会再次触发，悬浮阴影就此“卡死”消失（需移出再移回
        // 才恢复）。记下指针位置，折叠/展开后对指针所在行手动重放 PointerOver 态。
        private bool _tocPointerInList;
        private Windows.Foundation.Point? _tocPointerPos;
        private bool _tocHoverWired;

        // —— 目录标题完整提示 ——
        // 不再用 ToolTipService + IsTextTrimmedChanged：该事件只在“是否截断”翻转时
        // 触发，容器回收换标题（长→长）时不会重算，提示会残留上一行的旧标题；
        // 而且它在布局阶段才挂上 ToolTip，若指针此时已在控件上，系统不会再补弹，
        // 就是不手移出去再移回来就不出现的“经常不生效”。改为指针进入时按当前是否
        // 截断判断，延迟后手动打开 ToolTip，内容每次按当前文本重建。
        private ToolTip? _tocTitleTip;
        private TextBlock? _tocTitleTipText;
        private TextBlock? _tocTitleTipTarget;
        private TextBlock? _tocTitleTipPending;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _tocTitleTipTimer;
        /// <summary>目录标题提示延迟：与系统 ToolTip 的悬停延迟一致，鼠标划过大段目录时不闪烁。</summary>
        private const int TocTitleTipDelayMs = 450;

        /// <summary>首轮分页完成标记：完成前忽略 SizeChanged，避免导航动画期间二次重排闪烁。</summary>
        private bool _firstPaginationDone;
        /// <summary>导航后让出一帧再开始首屏排版（ms）：只避开"导航当帧"的布局/上屏工作，
        /// 不做整页转场避让（返回用原生 DrillIn，入场书库页的放大由系统播放）。
        /// 旧值 60ms 是整段转场时长，改成约一帧即可；后续 PaginateAsync 里的
        /// WaitLayoutAsync 才是真正的尺寸稳定判据，固定等待是纯串行延迟。</summary>
        private const int FrameEntranceSettleMs = 16;
        /// <summary>首屏入场动画（正文 250ms / 标题栏 220ms）收尾后再做字体下拉等重活，避免动画掉帧。</summary>
        private const int EntranceSettleMs = 300;

        /// <summary>
        /// 段落实测高度缓存：键 = 段落内容指纹的 64 位散列 + 栏宽 + 字号/字体/行距。
        /// 指纹本身包含整段正文；直接把指纹字符串当键会让这份静态缓存长期钉住
        /// 最多 8192 段全文（长段落每段上千字符，几十 MB）。这里只存散列与长度，
        /// 缓存条目大小与段落长度无关；FNV-1a 的 64 位散列在 8192 个键下碰撞概率
        /// 可以忽略，即使碰撞也只会复用一次高度，下次几何变化即换键。
        /// </summary>
        private readonly record struct FlowHeightKey(
            ulong FingerprintHash, int FingerprintLength,
            double ColW, double FontSize, string FontFamily, double LineSpacing);

        private static ulong HashFingerprint(string text)
        {
            ulong hash = 14695981039346656037UL;
            foreach (char c in text)
            {
                hash ^= c;
                hash *= 1099511628211UL;
            }
            return hash;
        }

        /// <summary>
        /// 段落高度缓存：真正的 LRU（命中即提升到队首，满了从队尾淘汰）。
        /// 原实现在满时用 <c>Dictionary.Keys.Take(n)</c> 淘汰「任意 1/4」——枚举顺序
        /// 与使用频率无关，长章重排时可能刚淘汰掉马上又要用的热点段落，命中率会
        /// 无谓退化。链表 + 字典的 LRU 把读、写、淘汰都保持 O(1)。
        /// 全部访问都在 <see cref="FlowHeightGate"/> 内，无需内部加锁。
        /// </summary>
        private sealed class FlowHeightLru
        {
            private sealed class Entry
            {
                public FlowHeightKey Key;
                public double Flow;
                public double Content;
            }

            private readonly Dictionary<FlowHeightKey, LinkedListNode<Entry>> _map = new();
            private readonly LinkedList<Entry> _order = new();
            private readonly int _capacity;

            public FlowHeightLru(int capacity) => _capacity = capacity;

            public bool TryGet(FlowHeightKey key, out (double Flow, double Content) value)
            {
                if (_map.TryGetValue(key, out var link))
                {
                    if (!ReferenceEquals(link, _order.First))
                    {
                        _order.Remove(link);
                        _order.AddFirst(link);
                    }
                    value = (link.Value.Flow, link.Value.Content);
                    return true;
                }
                value = default;
                return false;
            }

            public void Set(FlowHeightKey key, double flow, double content)
            {
                if (_map.TryGetValue(key, out var link))
                {
                    link.Value.Flow = flow;
                    link.Value.Content = content;
                    if (!ReferenceEquals(link, _order.First))
                    {
                        _order.Remove(link);
                        _order.AddFirst(link);
                    }
                    return;
                }
                while (_map.Count >= _capacity && _order.Last is { } stale)
                {
                    _order.RemoveLast();
                    _map.Remove(stale.Value.Key);
                }
                _map[key] = _order.AddFirst(new Entry { Key = key, Flow = flow, Content = content });
            }
        }

        private const int FlowHeightCacheMax = 8192;
        private static readonly FlowHeightLru FlowHeightCache = new(FlowHeightCacheMax);
        private static readonly object FlowHeightGate = new();

        /// <summary>首屏内容入场位移（DIP）：WinUI 原生 EntranceThemeTransition
        /// 的纵向起始偏移（原生过渡同时带淡入）。沉浸模式下整屏内容一起上滑
        /// 幅度不能过大，22 保留清晰方向感又不至于发晕。</summary>
        private const double FirstContentEntranceOffset = 22;

        /// <summary>
        /// 首屏快速路径一次解析的顶层块上限（约 4~6 页正文的量）。
        /// 拼音书整章解析要构造上万个注音容器，而首屏只要一两页——先解析这么多，
        /// 首屏显示后再整章补齐。调大更保险，调小更快。
        /// </summary>
        private const int FirstScreenTopLevelNodes = 24;

        /// <summary>
        /// 前缀解析按需放大的上限：24 → 96 → 384 → 1536，仍排不满「目标页 + 1 页」
        /// 就退回整章解析。倍数放大让重试轮数与总解析量都可控（约 1.3 倍于最终前缀）。
        /// </summary>
        private const int MaxPrefixTopLevelNodes = 1536;

        /// <summary>首屏显示后延迟多久开始整章补齐（先让入场动画与首帧渲染完成）。</summary>
        private const int FullChapterRebuildDelayMs = 350;

        /// <summary>本次进入是否由书库转场发起（ReaderLaunchArgs.FrameEntrance）：
        /// 为 true 时首屏排版先让出一帧，避开导航当帧的布局/上屏工作。</summary>
        private bool _frameEntrance;
        private bool _sliderDragging;
        private bool _sliderUpdating;
        /// <summary>进度条当前是否为“全书页码”模式：true 时 Value 是全书页索引，
        /// false 时是「章索引 + 章内比例」。全书页数测全后自动切换。</summary>
        private bool _sliderPageMode;
        /// <summary>拖动松手后的跳转进行中：抑制期间残留的 ValueChanged，
        /// 避免两个 async void 并发触发两次整章分页。</summary>
        private bool _sliderJumping;
        private bool _left;
        /// <summary>书签切换进行中：async void 处理器在 await 生成摘要期间会重入，
        /// 两次都查不到旧书签就会各加一条，导致同一位置重复书签。</summary>
        private bool _bookmarkToggleInProgress;
        private CancellationTokenSource _paginateCts = new();
        /// <summary>防抖用的单调时间戳（TickCount64，不受系统时间调整影响）。</summary>
        private long _lastSizeChangeTick;
        /// <summary>窗口尺寸变化序号：只让最后一次防抖重排生效，避免拖窗时
        /// 成百上千个挂起任务在延时后依次重排。</summary>
        private int _sizeChangeSeq;
        /// <summary>上一次真正触发过几何重排的有效客户区尺寸。窗口最小化时尺寸会缩到 0，
        /// 恢复时又变回原值——这两次都不是版式变化，不该重排整章。</summary>
        private double _lastLayoutWidth;
        private double _lastLayoutHeight;
        /// <summary>已订阅的 XamlRoot 与上次缩放：跨显示器移动时 DIP 尺寸可能不变，
        /// 只有 RasterizationScale 变化，必须单独触发一次图片/分页重排。</summary>
        private XamlRoot? _hookedXamlRoot;
        private double _lastRasterizationScale = 1.0;
        /// <summary>顶栏开关折叠/恢复标题栏的即时重排有效期（TickCount64）：
        /// 期间跳过 SizeChanged 的 400ms 防抖重排，避免同一几何变化排两次。</summary>
        private long _chromeToggleRepaginateUntil;
        private bool _chromeToggleRepaginatePending;
        private bool _repaginatePending;
        /// <summary>排版期间点击的书签意图：收尾后按最新位置补执行。</summary>
        private bool _deferredBookmarkToggle;
        /// <summary>排版期间点击书签列表某条记录：本轮结束后再跳转，避免操作丢失。</summary>
        private Bookmark? _deferredBookmarkJump;
        private bool _populatingFonts;
        private Windows.UI.ViewManagement.UISettings? _uiSettings;
        /// <summary>是否已订阅系统强调色变化事件（离页时退订）。</summary>
        private bool _accentColorTracking;
        /// <summary>系统强调色缓存（每页 UpdateStatus 都要用，避免重复 COM 调用）。</summary>
        private Windows.UI.Color? _accentColor;

        // 闲时自动隐藏顶栏 / 底栏：两个开关完全独立，可任意组合
        private bool _autoHideTopBar;
        /// <summary>闲时隐藏底栏：与顶栏开关互不影响。</summary>
        private bool _idleHideBottomBar;
        /// <summary>当前排版几何为底栏让出的底部高度：底栏常显时等于其高度，隐藏模式下为 0。
        /// 模式切换导致该值变化时必须按新几何重排当前章（见 ApplyChromeMode）。</summary>
        private double _bottomBarLayoutReserve;
        private bool _sidePaneOpen;
        /// <summary>侧栏目标态：滑入/滑出动画期间 _sidePaneOpen 仍为旧值，用它与连点去重。</summary>
        private bool _sidePaneOpenRequested;
        /// <summary>侧栏宿主的合成视觉：滑入/滑出与淡入淡出都在合成线程上跑。</summary>
        private Visual? _sidePaneVisual;
        /// <summary>侧栏宽度，与 XAML 中 SidePaneHost 的 Width 保持一致。</summary>
        private const float SidePaneWidth = 360f;
        /// <summary>展开 220ms；收起 60ms。</summary>
        private const int SidePaneOpenMs = 220;
        private const int SidePaneCloseMs = 60;
        /// <summary>侧栏动画代次：连点反向时旧动画批次的完成回调必须丢弃，
        /// 否则旧批次的收尾会把刚展开的面板又折叠掉。</summary>
        private int _sidePaneAnimSeq;
        /// <summary>已完成收尾的动画代次：窗口最小化时兜底计时器可能先行收尾，
        /// 恢复后迟到的动画完成通知不得再触发一次 PaneOpened / PaneClosed。</summary>
        private int _sidePaneFinishedSeq = -1;
        /// <summary>仅作超时兜底的计时器；正常收尾由 CompositionScopedBatch.Completed 驱动。</summary>
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _sidePaneTimer;
        /// <summary>侧栏计时器的 Tick 委托：DispatcherQueue 会持有计时器，
        /// 离页时必须用同一个委托实例退订，否则闭包会一直钉住整页可视树。</summary>
        private Windows.Foundation.TypedEventHandler<
            Microsoft.UI.Dispatching.DispatcherQueueTimer, object>? _sidePaneTimerTick;
        private bool _settingsOpen;
        /// <summary>设置卡片收起动画播放中：结束前保持可见，结束回调里才折叠。</summary>
        private bool _settingsCardClosing;
        /// <summary>收起代次。每次进入收起动画自增，完成回调与看门狗都凭它判定
        /// 「我还是最新一次的收起吗」。只有 bool 时，快速「关→开→关」会让上一次
        /// 收起的看门狗（1000ms 到点）作用到本次收起上，提前折叠卡片、打断动画。</summary>
        private int _settingsCardCloseSeq;
        private bool _pointerInside;
        private bool _pointerOverTitleBar;
        /// <summary>鼠标在窗口客户区中的 Y（含顶部 32px 系统标题栏行），用于判断是否碰到屏幕顶部。</summary>
        private double _clientY;
        /// <summary>阅读区当前是否存在文本选区（选中文字拖拽到底部时据此屏蔽底栏）。</summary>
        private bool _hasTextSelection;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _chromeTimer;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _layoutTimer;
        private Windows.Foundation.Point? _lastPointer;
        /// <summary>
        /// 注释弹窗专用锚点：只在 ReaderGrid 的 PointerPressed 中写入，
        /// 不会被顶栏显隐的 Win32 轮询（PollPointerPosition）覆盖。
        /// </summary>
        private Windows.Foundation.Point? _noteAnchorPointer;
        private long _noteAnchorPointerTicks;
        /// <summary>
        /// 注释弹窗的定位锚点：一个 1×1 透明元素，每次弹出时移动到脚注的点击坐标。
        /// Flyout 必须相对一个真实 UIElement 定位；直接 ShowAt(ReaderGrid) 会让
        /// WinUI 拿整个阅读区做锚点，Placement=Top 空间不足时回退到窗口左上角。
        /// </summary>
        private Border? _noteAnchorElement;
        private IntPtr _hwnd;

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint pt);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint pt);

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out NativeRect rect);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int vKey);

        private const int VkLButton = 0x01;

        private const double EdgeHotZone = 64; // 鼠标距上/下边缘多少像素内唤出对应栏

        /// <summary>主窗口（含沉浸标题栏控制），App.MainWindowInstance 静态类型为基类 Window。</summary>
        private static MainWindow? MainWin => App.MainWindowInstance as MainWindow;
        private const double MinCardWidth = 200;
        private const double MinCardHeight = 200;
        private const double MinColumnWidth = 160; // 双栏时单栏最小宽度，不足则退回单栏
        private static readonly TimeSpan ChromeEvalInterval = TimeSpan.FromMilliseconds(200);

        // —— 书签图标收藏态配色缓存 ——
        // 未收藏时不设置本地 Foreground：与设置/目录图标一样继承按钮的主题色，
        // 由系统按明暗主题自动取色，避免手工配色与实际视觉树主题不同步。
        // 收藏态跟随系统强调色；UpdateStatus 在翻页/滚动时高频执行，按颜色值缓存一份。
        // 必须是实例字段而非 static readonly：SolidColorBrush 是 DependencyObject，
        // 静态字段会在「类型首次被访问的线程」创建，若该线程恰好是后台线程
        // （例如在后台线程首次触达该类型），整个 ReaderPage 类型初始化就会失败。
        // 实例字段随页面在 UI 线程构造，彻底消除这一隐式线程约束。
        private SolidColorBrush? _bookmarkOnBrush;
        private Windows.UI.Color _bookmarkOnColor;

        private SolidColorBrush BookmarkOnBrush(Windows.UI.Color accent)
        {
            if (_bookmarkOnBrush != null && _bookmarkOnColor == accent)
                return _bookmarkOnBrush;
            _bookmarkOnColor = accent;
            return _bookmarkOnBrush = new SolidColorBrush(accent);
        }

        public ReaderPage()
        {
            InitializeComponent();

            // 捕获注释标记的按下位置：Flyout 需要以 ReaderGrid 为基准定位。
            // handledEventsToo=true —— RichTextBlock 可能已把 PointerPressed 标记为
            // 已处理，普通订阅收不到；这里只记录坐标，不改变任何点击行为。
            ReaderGrid.AddHandler(UIElement.PointerPressedEvent,
                new PointerEventHandler(ReaderGrid_PointerPressed), true);

            // 返回书库时阅读区的下滑淡出由 PlayReaderExitAnimation 用原生
            // Composition 动画组播放（见 NavigateBackAsync）：隐式过渡不提供
            // 完成通知，无法保证导航发生在淡出真正结束之后。

            // 悬浮顶栏命令按钮与窗口标题栏按钮共用同一套悬浮反馈（ThemeShadow）
            InitBarButtonHoverShadow();

            // 监听稳定的阅读区根网格（ReaderGrid）而不是 PageStage/ScrollHost：
            // 模式切换时两个子容器的 Visibility 翻转会各自触发 SizeChanged，
            // 造成切换后额外重排一次。ReaderGrid 尺寸只在窗口变化时改变。
            ReaderGrid.SizeChanged += ReaderArea_SizeChanged;

            // 阅读区根网格按自身边界裁剪：设置卡片下滑动画的初始态在页面顶端
            // 之上（Translation -55px），不裁剪时这段溢出会绘制到窗口标题栏区域，
            // 表现为“卡片浮在标题栏之上”。裁剪后超出页面顶端的部分被切掉，
            // 非自动隐藏模式下卡片即呈“从标题栏下沿滑出”，层级始终在标题栏之下；
            // 自动隐藏模式下页面顶端就是窗口顶端（窗口本身裁边），观感不变。
            ReaderGrid.SizeChanged += (_, e) =>
            {
                if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;
                // 复用同一个裁剪几何：拖动窗口时 SizeChanged 每帧触发，
                // 每帧新建 RectangleGeometry 会白白制造垃圾并让裁剪重新生效
                var rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
                if (ReaderGrid.Clip is RectangleGeometry geometry)
                    geometry.Rect = rect;
                else
                    ReaderGrid.Clip = new RectangleGeometry { Rect = rect };
                // 卡片高度由阅读区高度推出：拖动窗口时同步重算，
                // 否则卡片会停留在打开时刻的高度，拉高后留白、压低后压到底栏
                if (_settingsOpen) ApplySettingsCardPlacement();
            };

            // 指针在滑块外释放 / 被打断时也必须复位拖动标记，否则键盘与点击跳转会永久失效
            ProgressSlider.PointerCaptureLost += (_, _) => _sliderDragging = false;
            ProgressSlider.PointerCanceled += (_, _) => _sliderDragging = false;
            // 悬浮提示默认显示滑条原始值（章索引 + 章内比例，如 7.714），对读者没有意义：
            // 改为全书「第 x / y 页」；全书页数未测完时临时显示本章页码
            ProgressSlider.ThumbToolTipValueConverter = new ProgressPageTipConverter(FormatProgressTip);

            // 明暗主题切换时重建悬浮栏 / 面板 / 设置卡片的材质：
            // 悬浮层亚克力开启则按新主题重建亚克力画刷，关闭则重算不透明基面色
            ActualThemeChanged += (_, _) =>
            {
                // 无论当前是否开启亚克力都重建画刷：关闭期间主题若发生切换，
                // 此处不同步重建的话，之后重新开启会沿用上一主题的色调
                // （浅色界面套深色亚克力 / 反之），与界面明暗明显不匹配
                _acrylicBrush = CreateAcrylicBrush(ActualTheme);
                ApplyPanelMaterials(ReaderSettings.Current.UsePanelAcrylic);
            };

            // —— 进入阅读页的初始 chrome 状态 ——
            // 必须在页面加入可视树（导航转场首帧）之前完成：
            // 1. 顶栏闲时隐藏开启时折叠系统标题栏（原行为）：客户区高度在转场开始前
            //    就是最终值，转场全程一次排完，不会播到一半因标题栏消失而整体上移；
            // 2. 闲时隐藏的栏位直接以隐藏终态就位（透明、不参与命中测试），
            //    绝不"先显示两秒再滑走"。
            _autoHideTopBar = ReaderSettings.Current.AutoHideChrome;
            // 底栏按自己的设置独立决定，不再被顶栏开关取反
            _idleHideBottomBar = ReaderSettings.Current.HideBottomBarWhenIdle;
            // 首屏一次分页就按当前模式排版：先记下为底栏让出的高度，
            // 之后 ApplyChromeMode 只在模式真正变化时才补排
            _bottomBarLayoutReserve = BottomBarLayoutReserve(ReaderSettings.Current);
            // 点击书籍后导航当帧就折叠系统标题栏（不做前置淡出）：入场转场一开始
            // 就是最终客户区尺寸，阅读页入场动画不会被任何过渡动画拖慢
            MainWin?.SetFullBleedChrome(_autoHideTopBar);
            if (_autoHideTopBar)
            {
                TopBar.Opacity = 0;
                TopBar.IsHitTestVisible = false;
                _topBarShown = false;
            }
            if (_idleHideBottomBar)
            {
                // 底栏初始即以隐藏终态就位，避免首次入场时整条底栏先出现再收起
                BottomBar.Opacity = 0;
                BottomBar.IsHitTestVisible = false;
                _bottomBarShown = false;
            }

            // 两栏挂入可视树后准备 Composition 视觉对象，并把隐藏态栏位的位移
            // 静态写到终值（此时栏位透明，写入过程用户不可见）
            Loaded += (_, _) =>
            {
                EnsureChromeVisuals();
                if (!_topBarShown) SnapBarHidden(TopBar, _topBarVisual);
                if (!_bottomBarShown) SnapBarHidden(BottomBar, _bottomBarVisual);
                // 主题在挂入可视树后才最终确定：按当前悬浮层亚克力开关预置设置卡片材质
                ApplyOne(SettingsCard, ReaderSettings.Current.UsePanelAcrylic);
                // 卡片尚处 Collapsed 时就把动画初始态（透明 + 上移）写入 visual：
                // 之后无论何时首次显示，合成器读到的第一帧即为初始态，绝不会闪现终态
                EnsureSettingsCardVisual();
                // 按窗口可见边框补偿贴边间距，并在最大化 / 还原后实时重算
                ApplySettingsCardPlacement();
                if (MainWin is { } win)
                    win.VisibleFrameChanged += OnVisibleFrameChanged;
                // 指示条首次静默对齐“目录”（面板未打开，不产生可见滑动）
                PositionTabIndicator(TocTab);
            };
        }

        /// <summary>
        /// 导航进入。异常必须在本方法内兜住：async void 抛出的异常在发布版会被
        /// 全局处理器吞掉、调试版直接终止进程；而且方法前半段（标题栏命令订阅、
        /// 控件初始化）原本在 try 之外，一旦抛出，那些订阅就再也摘不掉，
        /// 窗口会长期持有本页，整章可视树无法回收。
        /// </summary>
        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            // 正文超链接的静态路由指向当前阅读页（离页时摘除）
            BookLinkRouter.Handler = OnBookLinkAsync;
            try
            {
                await OnNavigatedToCoreAsync(e);
            }
            catch (OperationCanceledException)
            {
                // 离页 / 被新一轮分页取代：正常退出，但仍需摘除静态路由与预热书源
                DetachStaticHandlers();
                DiscardLaunchSource(e.Parameter);
            }
            catch (Exception ex)
            {
                App.LogCrash("ReaderPage.OnNavigatedTo(outer)", ex);
                EndLoadingIndicator();
                DetachStaticHandlers();
                DiscardLaunchSource(e.Parameter);
            }
        }

        /// <summary>导航早期失败时释放书库页预热的书源，避免 zip 句柄靠 GC 才回收。</summary>
        private static void DiscardLaunchSource(object? parameter)
        {
            if (parameter is not ReaderLaunchArgs args) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var source = await args.SourceTask;
                    if (source is IDisposable disposable) disposable.Dispose();
                }
                catch (Exception ex) { App.Trace($"discard prewarmed source failed: {ex.Message}"); }
            });
        }

        private async Task OnNavigatedToCoreAsync(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            HookXamlRoot();
            // 导航参数支持两种：纯书 id（兼容其他入口），或书库转场携带的“后台预热书源 Task”
            Task<IBookSource>? preopenTask = null;
            string id;
            if (e.Parameter is ReaderLaunchArgs launch)
            {
                id = launch.Id;
                preopenTask = launch.SourceTask;
                _frameEntrance = launch.FrameEntrance;
            }
            else
            {
                id = e.Parameter as string ?? "";
                _frameEntrance = false;
            }
            var ct = _paginateCts.Token;
            // 每次进入阅读页换一代估算取消源：上一本书的逐章扫描必须立即停下。
            Interlocked.Exchange(ref _tocEstimateCts, new CancellationTokenSource())?.Cancel();
            _book = LibraryService.Find(id) ?? new LibraryBook { Title = "未知书籍" };
            BookTitleText.Text = _book.Title;
            // 阅读锚点存于每书目录的 reading-anchors.json（不进 library.json）：
            // 在恢复分页位置之前读入，命中排版键时仍可直达上次的页。
            // 读盘/解析在线程池完成（见 LibraryService），这里 await 只是等数据，
            // 不再用同步 IO 卡住打开阅读页的首帧。
            await LibraryService.LoadReadingAnchorsAsync(_book);
            // 这里新增了一个异步让出点：读者可能在读盘/解析期间就返回书架。
            // 不复核就会在已离页的实例上继续挂标题栏事件、建计时器、打开书源，
            // 造成事件重复订阅与书源无法释放。离页时同时丢弃书库页预热书源，
            // 避免 zip 句柄要等 GC 才回收。
            if (_left || ct.IsCancellationRequested)
            {
                DiscardLaunchSource(e.Parameter);
                return;
            }

            // 窗口标题栏切换为阅读页形态（返回书库 / 书名·章节 / 书签·设置·目录）；
            // 命令直接复用本页既有处理逻辑，离开阅读页时摘除
            if (MainWin is { } titleBarWin)
            {
                titleBarWin.EnterReaderTitleBar(_book.Title);
                titleBarWin.ReaderBackButton.Click += Back_Click;
                titleBarWin.ReaderBookmarkButton.Click += Bookmark_Click;
                titleBarWin.ReaderSettingsButton.Click += SettingsButton_Click;
                titleBarWin.ReaderTocButton.Click += ReaderToc_Click;
            }

            var settings = ReaderSettings.Current;
            FontSizeSlider.Value = settings.FontSize;
            // 进入阅读页时先读一次系统明暗（跟随系统模式下据此确定正文/界面配色）
            App.RefreshSystemThemeNow();
            if (settings.ThemeMode == 1) ThemeNight.IsChecked = true;
            else if (settings.ThemeMode == 2) ThemeFollowSystem.IsChecked = true;
            else ThemeDay.IsChecked = true;
            // 进入阅读页时确保全局明暗与当前生效主题一致（书库页改不了主题）
            App.ApplyAppTheme();
            // 跟随系统模式下系统换肤时重排正文（正文颜色在排版时写入，需重建）
            App.SystemThemeChanged += OnSystemThemeChanged;

            _chromeTimer = DispatcherQueue.CreateTimer();
            _chromeTimer.Interval = ChromeEvalInterval;
            _chromeTimer.Tick += ChromeTimer_Tick;
            // 仅同步开关状态（此时会触发 Toggled，但 _source 未就绪会被忽略）；
            // 计时模式在首次排版完成后再通过 ApplyChromeMode 启动
            // 两个开关互不禁用：顶栏/底栏可任意组合
            AutoHideToggle.IsOn = settings.AutoHideChrome;
            BottomIdleToggle.IsOn = settings.HideBottomBarWhenIdle;

            // 排版相关控件初始化（程序化赋值触发的事件在 _source==null 时会被忽略）
            LineSpacingSlider.Value = settings.LineSpacing;
            TwoColumnToggle.IsOn = settings.TwoColumn;
            ColumnGapSlider.Value = settings.ColumnGap;
            MarginLeftSlider.Value = settings.MarginLeft;
            MarginTopSlider.Value = settings.MarginTop;
            MarginRightSlider.Value = settings.MarginRight;
            MarginBottomSlider.Value = settings.MarginBottom;
            // 字体下拉（几百个 ComboBoxItem）延后到首屏排版完成后再填充：
            // 它与首屏排页抢同一个 UI 线程，属于“打开书时白屏更久”的次要来源。
            // 首次打开设置卡片时若仍未填充，会就地补一次（见 OpenSettingsCard）。
            WindowMicaToggle.IsOn = settings.UseMica;
            PanelAcrylicToggle.IsOn = settings.UsePanelAcrylic;
            ScrollModeToggle.IsOn = settings.ScrollMode;
            // 滚动模式固定单栏：进入阅读页即按当前模式设置双栏控件可用性
            TwoColumnToggle.IsEnabled = !settings.ScrollMode;
            ColumnGapSlider.IsEnabled = !settings.ScrollMode && settings.TwoColumn;
            UpdateMarginValueLabels();
            UpdateDataDirText();

            // 从书库转场进入时只让出一帧：首屏的 XHTML 解析和 RichTextBlock
            // 溢出链排版都是 UI 线程重活，避开导航当帧的布局/上屏工作；
            // 首屏内容就绪后再由挂好的原生 EntranceThemeTransition 播放入场。
            if (_frameEntrance)
            {
                await Task.Delay(FrameEntranceSettleMs);
                if (_left || ct.IsCancellationRequested)
                {
                    // 与锚点读取的让出点同样处理：转场等待期间离页也要释放预热书源
                    DiscardLaunchSource(e.Parameter);
                    return;
                }
            }

            // 书源打开（解压/目录解析）与分页期间，超过 80ms 就显示原生转圈；
            // 阅读区保持透明（透出云母），内容就绪后一次性出现，不闪烁。
            BeginLoadingIndicator();
            try
            {
                App.Trace($"ReaderPage.OnNavigatedTo: {_book.Title} format={_book.Format}");
                IBookSource opened;
                if (preopenTask != null)
                {
                    // 书库转场期间已在线程池预热打开：这里通常零等待，
                    // 打开耗时被进入阅读页的转场掩盖
                    opened = await preopenTask;
                }
                else
                {
                    // 非预热入口（外部激活等）也要与书库预开路径对齐：把同步
                    // FileStream/ZipArchive 打开与 sizes.json 反序列化放到线程池，
                    // 不让 UI 线程承担文件 IO。
                    opened = await Task.Run(async () =>
                    {
                        var bookStyle = settings.ToBookStyle();
                        var savedSizes = _book.Format == "txt"
                            ? null
                            : LibraryService.LoadImageSizesSync(_book);
                        return _book.Format == "txt"
                            ? (IBookSource)await TxtBookSource.OpenAsync(_book.FilePath, bookStyle)
                            : await EpubBookSource.OpenAsync(_book.FilePath, bookStyle, savedSizes);
                    });
                }

                // 打开期间用户已返回：立即释放新书源，避免文件句柄泄漏。
                // 关闭 zip 句柄可能等待在途解压，放到线程池，不阻塞导航
                if (_left || ct.IsCancellationRequested)
                {
                    _ = Task.Run(() =>
                    {
                        try { opened.Dispose(); }
                        catch (Exception ex)
                        {
                            // 句柄没关上会让随后删书/迁移失败，必须留下线索
                            App.Trace($"opened source dispose failed: {ex.GetType().Name}: {ex.Message}");
                        }
                    });
                    return;
                }
                _source = opened;
                _chapterFinalPageCounts.Clear();
                _lastTypographyFontSize = double.NaN;
                _lastTypographyLineSpacing = double.NaN;
                App.Trace($"ReaderPage source opened, chapters={_source.ChapterCount}");

                if (_source.ChapterCount <= 0)
                {
                    await ShowErrorAndGoBackAsync("无法打开书籍", "本书没有可阅读的章节。");
                    return;
                }

                // 把扁平目录组织成“大章节 → 小章节”层级（默认全展开，与旧版全量
                // 平铺视图一致），列表绑定显示集合，组行箭头可收起 / 展开小章节
                BuildTocHierarchy(_source.Toc);
                TocList.ItemsSource = _tocDisplay;
                // 载入与排版无关的估算页码表（纯文本长度折算，后台执行，不阻塞首屏）。
                // 命中缓存时目录页码立即可用；首次构建也在数秒内完成，且只做一次。
                _ = LoadTocEstimateAsync(opened);
                RefreshBookmarkList();
                // 预置目录“当前位置”高亮（首次分页完成后 UpdateStatus 还会再校准一次）
                SyncTocCurrentItem();
                // 进度条量程不再在这里写死为「章节数」：页码改用与排版无关的估算表后，
                // 量程会在 UpdateProgressSlider 里随「全书页码 / 章节比例」模式动态设置，
                // 确保与底栏数字始终同一坐标系。首次分页完成后 UpdateStatus 会立即校准。

                // 先按顶栏闲时隐藏设置折叠/恢复系统标题栏——必须在首次分页之前完成，
                // 否则折叠会改变客户区高度，导致分页后再重排一次（闪一下）
                MainWin?.SetFullBleedChrome(ReaderSettings.Current.AutoHideChrome);

                // 首次打开：分页等待布局期间透出背景、完成即显示，无遮罩不闪
                // 先判断上次的阅读模式：LastPageIndex 是分页页码，LastScrollFraction 是
                // 滚动比例，二者绝不能跨模式混用（旧版滚动模式每次都会把比例写进
                // LastPageIndex，分页模式打开时会被当成真实页码钳到最后一页）。
                bool lastScroll;
                if (string.Equals(_book.LastReadMode, "scroll", StringComparison.OrdinalIgnoreCase))
                    lastScroll = true;
                else if (string.Equals(_book.LastReadMode, "page", StringComparison.OrdinalIgnoreCase))
                    lastScroll = false;
                else
                {
                    // 旧数据没有模式字段：滚动模式当时同时写入了比例与量化页码，
                    // 按“量化值 == LastPageIndex”识别并迁移为显式滚动模式。
                    lastScroll = _book.LastScrollFraction > 0 &&
                        (int)Math.Round(_book.LastScrollFraction * 1000) == _book.LastPageIndex;
                    if (lastScroll) _book.LastReadMode = "scroll";
                }

                // 分页模式下待精修的章内比例（滚动→分页时才有）：首屏仍走快路径，
                // 页数排全后由 ApplyPendingLayoutFraction 换算成页码。
                double? startFraction = null;
                if (settings.ScrollMode)
                {
                    // 只有上次也是滚动模式时才用滚动比例还原；上次是分页模式时
                    // LastScrollFraction 不更新，不能拿旧值冒充当前位置。
                    _pendingScrollFrac = lastScroll ? ClampFrac(_book.LastScrollFraction) : 0;
                }
                else if (lastScroll)
                {
                    // 上次在滚动模式：页码无效，改用章内比例。比例不能直接当页码用
                    //（分母是整章页数），交给「保持阅读位置」的精修路径：首屏先出，
                    // 本章页数排全后再按比例精确落位（旧实现为此等整章排完才出首屏）。
                    startFraction = ClampFrac(_book.LastScrollFraction);
                }

                await PaginateAsync(Math.Clamp(_book.LastChapterIndex, 0, _source.ChapterCount - 1),
                    lastScroll ? 0 : _book.LastPageIndex, preserveFraction: startFraction);
                // 分页期间用户已返回：不再操作已经离树的页面（标题栏/动画计时器）
                if (_left) return;
                App.Trace("ReaderPage first paginate done");
                ApplyPanelMaterials(ReaderSettings.Current.UsePanelAcrylic);
                // 首屏正文的入场由元素自身的 WinUI 原生 EntranceThemeTransition
                // 在挂树时由框架自动播放（见 AttachNativeEntrance），这里只让两栏就位。
                PlayFirstChromeEntrance();
                ApplyChromeMode();
                // 窗口标题栏（返回 / 书名章节 / 书签·设置·目录）同帧上滑；
                // 自动隐藏模式下标题栏已折叠，此调用直接复位
                MainWin?.PlayReaderTitleBarEntrance();
                // 焦点仍在书架的卡片上：排队到本轮导航收尾后交回本页
                DispatcherQueue.TryEnqueue(FocusReaderSurface);
                // 字体下拉会 Clear + 批量 Add 数百项，压在动画窗口里会让标题栏的
                // UI 线程依赖动画掉帧；等入场动画收尾后再填。
                _ = PopulateFontComboAfterEntranceAsync();
            }
            catch (Exception ex)
            {
                App.LogCrash("ReaderPage.OnNavigatedTo", ex);
                await ShowErrorAndGoBackAsync("无法打开书籍", ex.Message);
            }
        }

        private async Task ShowErrorAndGoBackAsync(string title, string message)
        {
            // 失败路径也必须检查离页：否则会在已离树的页面上再退一次导航栈。
            if (_left) return;
            // 内容就绪前出错时标题栏入场尚未触发：先让标题栏正常显示，避免错误对话框
            // 出现时上方仍是一片空白（自动隐藏模式下标题栏折叠，此处为空操作）
            MainWin?.PlayReaderTitleBarEntrance();
            try
            {
                // 页面已离树时 XamlRoot 为 null，ShowAsync 必抛异常：直接跳过对话框，
                // 不要在错误路径上再吞一次异常、也不要静默吞掉错误提示。
                if (XamlRoot != null)
                {
                    var dialog = new ContentDialog
                    {
                        Title = title,
                        Content = message,
                        CloseButtonText = "返回",
                        XamlRoot = XamlRoot
                    };
                    await dialog.ShowAsync();
                }
            }
            catch (Exception ex2) { App.LogCrash("ReaderPage.Dialog", ex2); }
            if (_left) return;
            // 错误返回：书架静默呈现，不做滑动
            if (Frame.CanGoBack)
            {
                Frame.GoBack(new SuppressNavigationTransitionInfo());
                // 与正常返回一致：丢弃前进栈中携带书源 Task 的阅读页条目
                Frame.ForwardStack.Clear();
            }
        }

        /// <summary>
        /// 分页栏数触顶（8000 栏）后的提示：分页模式无法表示更多栏，但滚动模式
        /// 没有栏数上限，可完整呈现本章。只在每轮分页提示一次，避免反复打扰。
        /// </summary>
        private async Task NotifyLayoutTruncatedAsync()
        {
            if (_left || _layoutTruncationNotified) return;
            _layoutTruncationNotified = true;
            try
            {
                if (XamlRoot == null) return;
                var dialog = new ContentDialog
                {
                    Title = "本章内容超出分页上限",
                    Content = "本章内容过长，单段分页最多支持 8000 栏，剩余内容没有继续排版。"
                              + "切换到滚动模式可以完整阅读本章。",
                    PrimaryButtonText = "切换到滚动模式",
                    CloseButtonText = "继续分页阅读",
                    DefaultButton = ContentDialogButton.Primary,
                    XamlRoot = XamlRoot
                };
                var choice = await dialog.ShowAsync();
                if (choice != ContentDialogResult.Primary || _left || _source == null) return;
                // 优先交给设置面板的开关处理：它会同步设置并走统一的模式切换流程；
                // 面板尚未创建/已是开启状态时直接切，避免重复触发两次重排。
                if (ScrollModeToggle != null && !ScrollModeToggle.IsOn)
                    ScrollModeToggle.IsOn = true;
                else
                {
                    ReaderSettings.Current.ScrollMode = true;
                    await SwitchReadingModeAsync();
                }
            }
            catch (Exception ex)
            {
                App.LogCrash("ReaderPage.LayoutTruncatedDialog", ex);
            }
        }

        /// <summary>
        /// 摘除进程级订阅（静态事件 + 单例路由）。离页与关窗两条路径都必须走到：
        /// 关窗不触发导航，若只依赖 OnNavigatedFrom，整页可视树会被一直钉住
        ///（连同书源的 zip 句柄与位图缓存）。幂等，可重复调用。
        /// </summary>
        internal void DetachStaticHandlers()
        {
            _left = true;
            // 关窗不经过 OnNavigatedFrom：在这里同样取消在途分页，
            // 避免后台排版循环在窗口销毁后继续访问 XAML 对象。
            try { _paginateCts.Cancel(); } catch (ObjectDisposedException) { }
            try { _fullRebuildCts?.Cancel(); } catch (ObjectDisposedException) { }
            // 回链隐藏排版若仍在进行，先撤掉隐藏的新页；旧页留在屏上，
            // 离页/关窗后不会有迟到回调再把它们显示出来。
            AbortBacklinkReveal();
            App.SystemThemeChanged -= OnSystemThemeChanged;
            // UISettings.ColorValuesChanged 在后台线程触发，且 UISettings 会
            // 通过委托持有本页；离页/关窗必须退订，否则整页可视树无法回收。
            if (_uiSettings != null && _accentColorTracking)
            {
                try { _uiSettings.ColorValuesChanged -= OnSystemColorValuesChanged; }
                catch (Exception ex)
                {
                    App.Trace($"UISettings unsubscribe failed: {ex.GetType().Name}: {ex.Message}");
                }
                _accentColorTracking = false;
            }
            // 摘掉静态路由：否则它会一直强引用本页，整章可视树无法回收
            BookLinkRouter.Handler = null;
            // 关窗不走 OnNavigatedFrom：这里必须补上窗口边框变化订阅的退订，
            // 与正常离页路径（OnNavigatedFrom）保持对称。
            if (MainWin is { } win)
            {
                try { win.VisibleFrameChanged -= OnVisibleFrameChanged; }
                catch (Exception ex)
                {
                    App.Trace($"VisibleFrameChanged unsubscribe failed: {ex.Message}");
                }
            }
            HideNoteFlyout();
            // 关窗/离页同样要收掉笔记编辑卡：把没点保存的正文先提交，
            // 再丢弃待弹闭包，避免整页被浮出与闭包钉住。
            CloseTextNoteCard();
            UnhookXamlRoot();
            // 菜单未触发 Closed 就离页/关窗时，待弹卡片闭包会持有 rtb/note/页面；
            // 这里主动丢弃，避免整页被一个永远不会执行的 Action 钉住。
            _pendingTextNoteCard = null;
            _deferredBookLink = null;
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            DetachStaticHandlers();
            // 在途的侧栏动画批次回调立即失效：除了 _left，再用代次作第二道保险，
            // 避免迟到的 Completed 触碰已离树的覆盖层
            ++_sidePaneAnimSeq;
            _chromeTimer?.Stop();
            _layoutTimer?.Stop();
            _typographyTimer?.Stop();
            _tocTitleTipTimer?.Stop();
            _sidePaneTimer?.Stop();
            _tocTitleTipPending = null;
            _tocTitleTipTarget = null;
            // DispatcherQueue 会持有计时器，Tick 闭包又持有本页：退订后页面才能被回收
            if (_chromeTimer != null) _chromeTimer.Tick -= ChromeTimer_Tick;
            if (_layoutTimer != null) _layoutTimer.Tick -= LayoutTimer_Tick;
            if (_typographyTimer != null) _typographyTimer.Tick -= TypographyTimer_Tick;
            if (_loadingTimer != null) _loadingTimer.Tick -= LoadingTimer_Tick;
            if (_tocTitleTipTimer != null) _tocTitleTipTimer.Tick -= TocTitleTipTimer_Tick;
            if (_sidePaneTimer != null)
            {
                _sidePaneTimer.Stop();
                if (_sidePaneTimerTick != null) _sidePaneTimer.Tick -= _sidePaneTimerTick;
                _sidePaneTimerTick = null;
                _sidePaneTimer = null;
            }
            EndLoadingIndicator();
            // 只取消不释放：后台排版/锚点映射任务仍持有该 token，
            // 提前 Dispose 会让它们后续的取消回调抛 ObjectDisposedException。
            // 实例每页一个、无定时器，交由 GC 回收即可（与 RenewDecodeCts 同一口径）。
            try { _paginateCts.Cancel(); } catch (ObjectDisposedException) { }
            // 首屏之后的“整章补齐”任务一并作废：离页后它没有意义，且会持有本页
            try { _fullRebuildCts?.Cancel(); } catch (ObjectDisposedException) { }
            // 摘除仍在等待合成帧的一次性回调（窗口最小化/被遮挡时不再产生帧，
            // 只靠「下一帧自行退订」会把这些闭包永久挂在静态事件上，钉住整页可视树）
            DetachPendingFrameHandlers();
            // 离页前先保存当前位置：ReleaseChapterResources 会清空 _scrollFrac 依赖的
            // 可视树与页表，之后再 SaveProgress 只能保存到“章首”。
            // 分页进行中 _chapterIndex 已指向新章而屏幕仍是旧内容：改存「最后一次
            // 真正显示的位置」。原先直接跳过保存，翻章瞬间返回会整段丢掉进度。
            SaveCommittedProgress();

            // 离页前把待存的阅读锚点同步写盘（几十 KB）：防抖任务可能还没触发，
            // 不等它；写失败只影响下次打开时的直达速度。
            LibraryService.SaveReadingAnchorsNow(_book);

            // 图片原始尺寸表只在书源生命周期内维护：离页前快照到该书目录下的
            // sizes.json（后台写），下次打开该书可直接复用，不必重读图片头。
            // 不再挂回 LibraryBook：那会让整库元数据在每次翻页保存时全量重写。
            if (_source?.SnapshotImageSizes() is { Count: > 0 } sizes)
            {
                var table = new Dictionary<string, int[]>(sizes.Count, StringComparer.Ordinal);
                foreach (var kv in sizes)
                    table[kv.Key] = new[] { kv.Value.Width, kv.Value.Height };
                LibraryService.SaveImageSizesInBackground(_book, table);
            }

            // —— 主动释放本章全部重资源 ——
            // 页面离树后整章 XAML 树（所有 RichTextBlock 溢出栏、注音元素、
            // 图片）只剩本页字段在引用，GC 不立刻发生时会一直占着内存。
            // 此刻页面已由原生 Composition 退场动画带离屏幕，清空可视树用户无感知。
            ReleaseChapterResources();

            // 书源释放放到线程池：EpubBook.Dispose 要逐个等待 zip 句柄（最多 8 个，
            // 每个最多 200ms）退出临界区，图片解码仍在途时同步做等于把返回导航
            // 卡住 1 秒以上——正是"退回书架卡死"的直接来源。缓存清空只丢引用，
            // 不碰 UI 对象，后台执行完全安全。
            DisposeSourceInBackground();
            // 回到书库页：先摘除阅读页标题栏命令并恢复书库形态，再恢复系统标题栏与系统按钮
            if (MainWin is { } win)
            {
                win.ReaderBackButton.Click -= Back_Click;
                win.ReaderBookmarkButton.Click -= Bookmark_Click;
                win.ReaderSettingsButton.Click -= SettingsButton_Click;
                win.ReaderTocButton.Click -= ReaderToc_Click;
                win.ExitReaderTitleBar();
                win.SetFullBleedChrome(false);
                // 退订窗口边框变化，避免页面离树后仍被持有
                win.VisibleFrameChanged -= OnVisibleFrameChanged;
            }
            // 作废任何待揭面的标签切换帧等待，Rendering 回调下一帧自行退订
            _paneSwitchSeq++;
            // 离页保存也走观察者：fire-and-forget 的异常不能无人接管
            App.ObserveTask(LibraryService.SaveAsync(), "ReaderPage.OnNavigatedFrom.Save");
            // 离屏后后台强制回收一次（终结器释放 XAML/位图本机内存），
            // 并把工作集还给系统，避免“回书架后内存不降”
            MemoryReclaimer.RequestReclaim();
        }

        /// <summary>
        /// 在线程池释放当前书源并把字段置空：<see cref="EpubBookSource.Dispose"/> 会清空
        /// 文本/位图缓存并关闭 zip 句柄（每个句柄最多等 200ms），同步在导航路径上执行
        /// 会把返回书架卡住；置空字段后所有后台回调也不会再使用它。
        /// </summary>
        private void DisposeSourceInBackground()
        {
            var source = _source;
            _source = null;
            if (source == null) return;
            _ = Task.Run(() =>
            {
                try { source.Dispose(); }
                catch (Exception ex)
                {
                    App.Trace($"dispose book source failed: {ex.GetType().Name} " +
                              $"0x{ex.HResult:X8}: {ex.Message}");
                }
                finally
                {
                    // 缓存里的整章原文与已解码位图到此才真正可回收：补一轮回收，
                    // 否则慢一点才关掉的句柄会让第一次完整 GC 空跑
                    MemoryReclaimer.RequestReclaim();
                }
            });
        }

        /// <summary>
        /// 释放本章持有的全部可视对象与引用：书页树、锚点表、纯文本、列表绑定。
        /// 书库书籍元数据（LibraryBook）不在此列，其生命周期属于书库服务。
        /// </summary>
        private void ReleaseChapterResources()
        {
            PageStage?.Children.Clear();
            _pages.Clear();
            _attachedPageStart = int.MaxValue;
            _attachedPageEnd = int.MinValue;
            _attachedPageCount = 0;
            // 本章的后台排版任务随本章一起作废（ct 由调用方取消）
            _layoutStreaming = false;
            _layoutCompletionTask = null;
            _layoutStreamState = null;
            _layoutStreamingWait = false;
            SignalLayoutPageAvailable();
            _pendingMappingComplete = true;
            // 滚动模式内容随章释放，避免旧章节 RichTextBlock 被 ScrollCard 继续持有
            if (ScrollCard is not null) ScrollCard.Child = null;
            _scrollImageOffsets = null;
            _currentAnchors.Clear();
            _anchorPageMap.Clear();
            _anchorPageBeforeStart.Clear();
            _anchorIdsBeforeStart.Clear();
            _anchorCharOffsets.Clear();
            _anchorScrollMap.Clear();
            _anchorMapScannedStart = int.MaxValue;
            _anchorMapScannedEnd = int.MinValue;
            _anchorMapScannedPages = -1;
            _chapterTocAnchors.Clear();
            _linkAnchor = null;
            _tocEstimateCts.Cancel();
            _deferredTocJump = null;
            _deferredBookLink = null;
            _deferredBookmarkJump = null;
            _deferredPageTurn = 0;
            _deferredChapterDelta = 0;
            _columnToPage.Clear();
            // 该字典的键是全部栏 FrameworkElement、值是各栏所属 RichTextBlock（整章正文
            // 与解码位图都由它间接持有）。不清空会在离页期间钉住整章可视树，抵消
            // ReleaseChapterResources / MemoryReclaimer 的内存回收意图。
            _columnToSource.Clear();
            _pendingImageToPage = null;
            _scrollDecodeRequested = false;
            _decodeRequestedPage = -1;
            _decodeBatchTargetPage = -1;
            _chapterPlainText = "";
            _plainTextChapter = -1;
            // 待解码插图：旧列表里的 Image 元素已随旧排版对象一起失效，必须一并丢弃
            _currentContent = null;
            _pendingPagesOf = null;
            _pendingDecoded = null;
            _pendingAttempts = null;
            RenewDecodeCts();
            HideTocTitleTip();
            if (TocList is not null) TocList.ItemsSource = null;
            if (BookmarkList is not null) BookmarkList.ItemsSource = null;
            // 目录层级随书释放：清空层级行、映射与显示集合，不留旧书引用
            _tocRoots.Clear();
            _tocEntryToRow.Clear();
            _tocDisplay.Clear();
            _chapterPageCounts.Clear();
            InvalidatePagePrefixCache();
            _tocEntryOrdinal.Clear();
        }

        #region 顶栏 / 底栏闲时隐藏

        // —— 原生亚克力材质（仅在开启云母背景时挂在悬浮栏/面板/设置卡片上）——
        private AcrylicBrush? _acrylicBrush;
        /// <summary>设置卡片的合成视觉对象：开 / 关动画只动其 Opacity 与 Translation。</summary>
        private Visual? _settingsCardVisual;
        /// <summary>卡片内容区（文字/控件）visual：收起时淡出比卡片背景更快。</summary>
        private Visual? _settingsContentVisual;

        /// <summary>
        /// 关闭云母时铺的不透明系统基面色（与 SolidBackgroundFillColorBase 一致：
        /// 浅色 #F3F3F3 / 深色 #202020）。按元素实际明暗主题实时构造，避免使用
        /// Application.Resources 的静态快照（那会冻结成首次访问时的主题，导致夜间模式下面板仍是浅色）。
        /// </summary>
        private static Brush SolidBaseFor(FrameworkElement el) => SolidBase(el.ActualTheme);

        /// <summary>按明暗主题返回不透明系统基面色（浅色 #F3F3F3 / 深色 #202020）。</summary>
        private static Brush SolidBase(ElementTheme theme)
        {
            bool dark = theme == ElementTheme.Dark;
            return new SolidColorBrush(dark
                ? Windows.UI.Color.FromArgb(0xFF, 0x20, 0x20, 0x20)
                : Windows.UI.Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3));
        }

        /// <summary>
        /// 按“悬浮层亚克力”开关切换顶栏/底栏/目录面板/设置卡片的背景：
        /// 开启时用 WinUI 原生 AcrylicBrush（应用内亚克力，模糊其下阅读内容），
        /// 关闭时铺不透明系统基面色。与窗口背景云母（UseMica）互不影响。
        /// </summary>
        private void ApplyPanelMaterials(bool acrylicOn)
        {
            if (acrylicOn) _acrylicBrush ??= CreateAcrylicBrush(ActualTheme);
            ApplyOne(TopBar, acrylicOn);
            ApplyOne(BottomBar, acrylicOn);
            ApplyOne(SidePaneHost, acrylicOn);
            // 设置卡片常驻可视树：任何时候直接换刷即可（开关就在卡片内，
            // 展开状态下切换立即生效；Collapsed 时写入也无害，下次展开直接是新材质）
            ApplyOne(SettingsCard, acrylicOn);
        }

        /// <summary>构造跟随明暗主题的原生亚克力画刷（in-app acrylic，模糊控件背后内容）。</summary>
        private AcrylicBrush CreateAcrylicBrush(ElementTheme theme)
        {
            bool dark = theme == ElementTheme.Dark;
            var tint = dark
                ? Windows.UI.Color.FromArgb(0xFF, 0x24, 0x24, 0x24)
                : Windows.UI.Color.FromArgb(0xFF, 0xF5, 0xF6, 0xF7);
            return new AcrylicBrush
            {
                // WinUI 3 桌面端为应用内亚克力：自动模糊悬浮栏下方的正文内容
                TintColor = tint,
                TintOpacity = 0.62,
                FallbackColor = tint
            };
        }

        private void ApplyOne(Grid host, bool micaOn)
            => host.Background = micaOn ? _acrylicBrush : SolidBaseFor(host);

        private void ApplyOne(Border host, bool micaOn)
            => host.Background = micaOn ? _acrylicBrush : SolidBaseFor(host);

        // 两栏当前是否处于显示状态（初始即为显示），用于避免重复启动动画
        private bool _topBarShown = true;
        private bool _bottomBarShown = true;

        // 顶/底栏的合成视觉对象：显隐动画走 Composition（合成器线程），
        // 不占用 UI 线程，排版繁忙时也不掉帧
        private Visual? _topBarVisual;
        private Visual? _bottomBarVisual;

        // 悬浮顶栏命令按钮的悬浮投影：与窗口标题栏命令按钮（MainWindow 中挂接）
        // 同一套反馈语言——无高亮底色，只有 ThemeShadow 投影 + Z 抬升
        private ThemeShadow? _barButtonShadow;

        /// <summary>栏位上的命令按钮（顶栏返回 / 书签 / 设置 / 目录 + 底栏上一章 / 下一章）。</summary>
        private bool IsBarCommandButton(Button btn) =>
            ReferenceEquals(btn, TopBarBackButton) ||
            ReferenceEquals(btn, BookmarkButton) ||
            ReferenceEquals(btn, TopBarSettingsButton) ||
            ReferenceEquals(btn, TopBarTogglePaneButton) ||
            ReferenceEquals(btn, BarPrevChapterButton) ||
            ReferenceEquals(btn, BarNextChapterButton);

        /// <summary>给悬浮顶栏命令按钮挂接与窗口标题栏一致的悬浮投影。</summary>
        private void InitBarButtonHoverShadow()
        {
            var buttons = new[]
            {
                TopBarBackButton, BookmarkButton,
                TopBarSettingsButton, TopBarTogglePaneButton
            };
            foreach (var btn in buttons)
            {
                btn.PointerEntered += (s, _) => SetBarButtonHover((Button)s, true);
                btn.PointerExited += (s, _) => SetBarButtonHover((Button)s, false);
            }
        }

        private void SetBarButtonHover(Button btn, bool hover)
        {
            try
            {
                if (hover)
                {
                    _barButtonShadow ??= new ThemeShadow();
                    btn.Shadow = _barButtonShadow;
                    btn.Scale = Vector3.One;
                    btn.Translation = new Vector3(0, 0, 12);
                }
                else
                {
                    btn.Shadow = null;
                    btn.Scale = Vector3.One;
                    btn.Translation = Vector3.Zero;
                }
            }
            catch (Exception ex)
            {
                App.Trace($"bar button hover shadow failed: {ex.Message}");
            }
        }

        // 页面级入场不使用 Frame 转场；内容就绪后书页只做上滑，不再叠加淡入。
        // Fluent 贴边 chrome 的显隐仍用原位附近小位移 + 淡入淡出，
        // 而非整块 56px 笨重地滑出屏幕。显现位移略大于隐藏，入场更从容、退场更干脆
        private const float BarRevealOffset = 16f;
        private const float BarDismissOffset = 12f;
        private static readonly TimeSpan BarShowDuration = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan BarHideDuration = TimeSpan.FromMilliseconds(180);

        /// <summary>页面挂入可视树后获取两栏视觉对象并开启 Translation（只做一次）。</summary>
        private void EnsureChromeVisuals()
        {
            if (_topBarVisual == null)
                _topBarVisual = PrepareBarVisual(TopBar);
            if (_bottomBarVisual == null)
                _bottomBarVisual = PrepareBarVisual(BottomBar);
        }

        private static Visual PrepareBarVisual(FrameworkElement bar)
        {
            // 位移必须使用 Translation：它是 XAML 布局之外的附加偏移，
            // 直接动画 visual.Offset 会与 XAML 布局系统互相覆盖
            ElementCompositionPreview.SetIsTranslationEnabled(bar, true);
            return ElementCompositionPreview.GetElementVisual(bar);
        }

        /// <summary>隐藏态栏位的位移方向：顶栏向上、底栏向下。</summary>
        private float HiddenOffsetY(FrameworkElement bar, float distance) =>
            ReferenceEquals(bar, TopBar) ? -distance : distance;

        /// <summary>无动画地把栏位放到隐藏终态（仅用于进入阅读页时的初始就位）。</summary>
        private void SnapBarHidden(FrameworkElement bar, Visual? visual)
        {
            bar.Opacity = 0;
            bar.IsHitTestVisible = false;
            if (visual != null)
            {
                visual.Opacity = 0f;
                // 与隐藏动画终点一致的小位移，后续唤出时动画从该位置平滑起步
                visual.Properties.InsertVector3(
                    "Translation", new Vector3(0f, HiddenOffsetY(bar, BarDismissOffset), 0f));
            }
        }

        /// <summary>
        /// 首次内容就绪后让两栏进入可视树（只执行一次），不再叠加入场淡入：
        /// - 顶栏不闲时隐藏：系统标题栏已承担，悬浮顶栏保持收起；
        ///   顶栏闲时隐藏时直接 Visible，栏位已由 Composition 静态置于隐藏终态；
        /// - 底栏直接 Visible，闲时隐藏时保持隐藏终态。
        /// 此后两栏显隐由 FadeBar 接管。
        /// </summary>
        private bool _chromeEntered;
        private void PlayFirstChromeEntrance()
        {
            if (_chromeEntered) return;
            _chromeEntered = true;

            if (_autoHideTopBar)
                TopBar.Visibility = Visibility.Visible;

            BottomBar.Visibility = Visibility.Visible;
        }

        /// <summary>
        /// 首屏内容入场：挂上 WinUI 原生 EntranceThemeTransition（上滑 + 淡入），
        /// 由框架在元素加入可视树时自动播放，不再手写合成关键帧。
        /// 必须在元素挂树前调用；播完后摘除，避免回链中断等路径把同一元素
        /// 重新挂树时再次播放。
        /// </summary>
        private void AttachNativeEntrance(FrameworkElement element)
        {
            // 原生过渡自带透明度 0→1 与纵向位移，由框架在元素挂树时一并播放；
            // 元素自身 Opacity 的基值不会改变这段淡入。分页首页仍按 MakePage 的
            // Opacity=0 入树，随后由 GoToPage 在同一帧内设为 1；滚动模式首章默认
            // Opacity=1，淡入由过渡自身完成。
            var transitions = new TransitionCollection
            {
                new EntranceThemeTransition
                {
                    // 原生默认从右侧滑入；这里显式清零横向偏移，只保留纵向位移
                    FromHorizontalOffset = 0,
                    FromVerticalOffset = FirstContentEntranceOffset,
                    IsStaggeringEnabled = false
                }
            };
            element.Transitions = transitions;
            _ = ClearEntranceTransitionAsync(element, transitions);
        }

        /// <summary>
        /// 原生主题过渡没有完成事件：等它播完再从元素上摘除过渡。
        /// 摘除只影响之后的再次挂树，不会打断已经在播放的动画。
        /// </summary>
        /// <param name="owned">
        /// 本次挂上的过渡集合。600ms 内同一元素可能被重新挂树并挂上**新的**入场过渡
        /// （章内重排、切章都会复用同一批 Border），此时无条件清空会把新过渡一起摘掉，
        /// 入场动画静默丢失。只在集合仍是自己挂上的那一份时才摘除。
        /// </param>
        private static async Task ClearEntranceTransitionAsync(
            FrameworkElement element, TransitionCollection? owned)
        {
            await Task.Delay(600);
            try
            {
                if (ReferenceEquals(element.Transitions, owned)) element.Transitions = null;
            }
            catch { }
        }

        private void FadeBar(FrameworkElement bar, bool show, ref bool state)
        {
            if (state == show) return;
            state = show;

            if (show)
            {
                // 淡入前先确保可交互
                bar.IsHitTestVisible = true;
            }
            else
            {
                // 淡出的同时立刻停止命中测试，鼠标可直接穿透到阅读区翻页
                bar.IsHitTestVisible = false;
            }
            // 命中测试开关切换时按钮收不到 PointerExited / PointerEntered：
            // 隐藏前若指针正压在按钮上，悬浮底色会残留到下次唤出；显示时指针
            // 恰好压在按钮上也不会自动补上。这里按真实指针位置统一重放一次。
            SyncBarButtonHover(bar, show);

            var visual = ReferenceEquals(bar, TopBar) ? _topBarVisual : _bottomBarVisual;
            if (visual == null)
            {
                // 极端情况下页面尚未挂入可视树：直接落到目标态，不做动画
                bar.Opacity = show ? 1 : 0;
                return;
            }

            var comp = visual.Compositor;
            var duration = show ? BarShowDuration : BarHideDuration;
            // Fluent 标准曲线：显现用减速（快进慢出，收尾沉稳）；
            // 隐藏用加速曲线快速离场，没有拖泥带水的迟滞感
            var easing = show
                ? comp.CreateCubicBezierEasingFunction(
                    new Vector2(0.10f, 0.90f), new Vector2(0.20f, 1.00f))
                : comp.CreateCubicBezierEasingFunction(
                    new Vector2(0.70f, 0.00f), new Vector2(1.00f, 0.35f));

            float distance = show ? BarRevealOffset : BarDismissOffset;
            float targetY = show ? 0f : HiddenOffsetY(bar, distance);

            // 只写结束关键帧：从当前值（可能正处于上一次动画半途）平滑接续，
            // 鼠标快速来回边缘时也不会跳变
            var slide = comp.CreateVector3KeyFrameAnimation();
            slide.Target = "Translation";
            slide.Duration = duration;
            slide.InsertKeyFrame(1.0f, new Vector3(0f, targetY, 0f), easing);

            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.Duration = duration;
            fade.InsertKeyFrame(1.0f, show ? 1f : 0f, easing);

            var group = comp.CreateAnimationGroup();
            group.Add(slide);
            group.Add(fade);

            // 动画播完后把 XAML 本地 Opacity 同步到终态：初始隐藏时本地值为 0，
            // 动画期间由 Composition 接管渲染，结束后收敛两边，杜绝任何潜在的属性回推跳变。
            // 快速来回打断时只在栏位最终状态与本次方向一致时才同步。
            var batch = comp.CreateScopedBatch(CompositionBatchTypes.Animation);
            bool targetShow = show;
            void ReleaseBatch() { try { batch.Dispose(); } catch { } }
            batch.Completed += (_, _) =>
            {
                // TryEnqueue 失败时回调不会执行，必须在这里直接释放，
                // 否则 Completed 委托会一直持有本页引用（与 AnimateSidePane 同一口径）。
                if (!DispatcherQueue.TryEnqueue(() =>
                {
                    try
                    {
                        // 转场期间已离页：不要访问已离树控件，也不要再启动栏位动画
                        if (_left) return;
                        bool stillSame = ReferenceEquals(bar, TopBar) ? _topBarShown : _bottomBarShown;
                        if (stillSame == targetShow) bar.Opacity = targetShow ? 1 : 0;
                    }
                    finally { ReleaseBatch(); }
                })) ReleaseBatch();
            };
            visual.StartAnimationGroup(group);
            batch.End();
            // 合成器在 StartAnimation/StartAnimationGroup 时已复制动画参数，这些对象
            // 可以立即释放，不必等 GC 终结器排队回收 COM 引用（栏位显隐是高频路径）。
            group.Dispose();
            slide.Dispose();
            fade.Dispose();
            easing.Dispose();
        }

        /// <summary>
        /// 栏位显隐时同步栏内按钮的悬浮视觉状态。栏位淡出到不可命中后，指针即使
        /// 仍停在按钮上（位于按钮上但已离开顶部唤出热区很常见）也收不到
        /// PointerExited，悬浮底色会残留到下一次唤出；唤出时同理不会自动恢复。
        /// 此处按真实指针位置统一重放：隐藏即全部复位，显示时指针压在哪个按钮上
        /// 就重放哪个按钮的 PointerOver（指针不动也不会缺状态）。
        /// </summary>
        private void SyncBarButtonHover(FrameworkElement bar, bool show)
        {
            try
            {
                var pointer = (show && _pointerInside) ? _lastPointer : null;
                var queue = new Queue<DependencyObject>();
                queue.Enqueue(bar);
                while (queue.Count > 0)
                {
                    var node = queue.Dequeue();
                    if (node is Button btn && btn.FocusState == FocusState.Unfocused)
                    {
                        bool over = false;
                        if (pointer is { } p && btn.IsLoaded &&
                            btn.ActualWidth > 0 && btn.ActualHeight > 0)
                        {
                            // _lastPointer 为 ReaderGrid 坐标系，按钮边界同系换算后再判定
                            var bounds = btn.TransformToVisual(ReaderGrid).TransformBounds(
                                new Windows.Foundation.Rect(0, 0, btn.ActualWidth, btn.ActualHeight));
                            over = bounds.Contains(p);
                        }
                        VisualStateManager.GoToState(btn, over ? "PointerOver" : "Normal", false);
                        // 栏位上的命令按钮（顶栏 4 个 + 底栏上一章 / 下一章）的悬浮反馈
                        // 由投影承担：栏位隐藏 / 唤出时同步投影，避免残留或缺失
                        if (IsBarCommandButton(btn))
                            SetBarButtonHover(btn, over);
                    }
                    int count = VisualTreeHelper.GetChildrenCount(node);
                    for (int i = 0; i < count; i++)
                        queue.Enqueue(VisualTreeHelper.GetChild(node, i));
                }
            }
            catch (Exception ex)
            {
                App.Trace($"SyncBarButtonHover failed: {ex.Message}");
            }
        }

        private void SetChrome(bool top, bool bottom)
        {
            // 幂等兜底：若首次调用早于 Loaded（理论上不会），在此补建视觉对象
            EnsureChromeVisuals();

            // 顶栏不闲时隐藏：内容驻留系统标题栏，阅读区不显示悬浮顶栏，
            // 这里只维护底栏（进度/页码）；顶栏闲时隐藏时两栏都用 Opacity +
            // Translation 滑入滑出。底栏是否默认收起由 EvaluateChrome 决定，
            // 本方法只负责执行显隐动作。
            if (!_autoHideTopBar)
            {
                TopBar.Visibility = Visibility.Collapsed;
                TopBar.Opacity = 0; // 与自动隐藏模式切换回来时保持“隐藏终态”，避免闪现
                _topBarShown = false;
                BottomBar.Visibility = Visibility.Visible;
                FadeBar(BottomBar, bottom, ref _bottomBarShown);
                return;
            }

            // 始终保持 Visible：用 Opacity + Translation 做滑入滑出，避免闪现，也不影响悬浮布局
            TopBar.Visibility = Visibility.Visible;
            BottomBar.Visibility = Visibility.Visible;
            FadeBar(TopBar, top, ref _topBarShown);
            FadeBar(BottomBar, bottom, ref _bottomBarShown);
        }

        /// <summary>根据当前设置进入/退出顶栏或底栏的闲时隐藏（顶栏沿用原行为，底栏独立）。</summary>
        private void ApplyChromeMode()
        {
            bool autoHideBefore = _autoHideTopBar;
            _autoHideTopBar = ReaderSettings.Current.AutoHideChrome;
            // 必须在赋值之后再比较：之前写成 autoHideBefore != _autoHideTopBar
            // 是拿字段和它自己比，恒为 false——顶栏开关因此永远走不到
            // RepaginateForChromeToggleAsync，只剩 SizeChanged 的 400ms 防抖在排，
            // 表现为「标题栏先跳一下、正文 400ms 后再排一次」的两段式重排。
            bool topChanged = autoHideBefore != _autoHideTopBar;
            // 底栏按自己的设置独立决定，不再被顶栏开关取反
            _idleHideBottomBar = ReaderSettings.Current.HideBottomBarWhenIdle;
            // 底栏常显/隐藏决定正文版心是否让出栏高（下边距的量法随之变化）：
            // 模式变化后当前章要按新几何重排
            RepaginateForBottomBarReserve(autoHideChanged: topChanged);
            // 顶栏形态决定卡片顶距（57=悬浮顶栏下 1px / 2=标题栏下沿 2px），模式切换时重算
            ApplySettingsCardPlacement();
            if (_chromeTimer == null) return;

            // 顶栏闲时隐藏开启时折叠系统标题栏（原有行为）：标题栏整行消失，
            // 悬浮顶栏贴屏幕顶端；关闭时恢复标准标题栏。
            // 折叠/恢复会立刻改变客户区高度：先挂上「本次切换自行重排」的标记，
            // 让 ReaderArea_SizeChanged 的 400ms 防抖跳过这次尺寸变化，再由下面
            // RepaginateForChromeToggleAsync 按最终尺寸只排一次。
            // 只有确实会补排时才挂标记，否则 _chromeToggleRepaginatePending 会一直为真，
            // 把之后所有窗口尺寸变化都挡掉。
            bool repaginateAfterTopToggle = topChanged && _firstPaginationDone && !_left;
            if (repaginateAfterTopToggle)
            {
                _chromeToggleRepaginateUntil = Environment.TickCount64 + 3000;
                _chromeToggleRepaginatePending = true;
            }
            MainWin?.SetFullBleedChrome(_autoHideTopBar);

            if (_autoHideTopBar)
            {
                // 顶栏模式开启：底栏是否隐藏由它自己的设置决定，不再联动
                _lastPointer = null;
                _pointerInside = false;
                SetChrome(false, !_idleHideBottomBar);
                _chromeTimer.Start();
                EvaluateChrome();
            }
            else if (_idleHideBottomBar)
            {
                // 仅底栏闲时隐藏：顶栏由系统标题栏承担、始终可见
                _lastPointer = null;
                _pointerInside = false;
                SetChrome(false, false);
                _chromeTimer.Start();
                EvaluateChrome();
            }
            else
            {
                _chromeTimer.Stop();
                // 两种闲时隐藏都关闭：两栏常显
                SetChrome(true, true);
            }

            // 标题栏折叠/恢复会立刻改变客户区高度：不走 400ms 防抖，
            // 直接按最终尺寸重排一次，让"容器变化"和"正文重排"合成一次可见变化
            if (repaginateAfterTopToggle)
                _ = RepaginateForChromeToggleAsync();
        }

        /// <summary>
        /// 顶栏开关折叠/恢复标题栏后的即时重排：等布局落到最终尺寸就直接分页一次，
        /// 不经过 ReaderArea_SizeChanged 的 400ms 防抖。两者配合保证同一几何变化
        /// 只重排一次，也不再出现"容器先跳一下、正文 400ms 后再跳一下"的两段式观感。
        /// </summary>
        private async Task RepaginateForChromeToggleAsync()
        {
            try
            {
                if (_left || _source == null || !_firstPaginationDone) return;
                // 同步强制完成 TitleRow.Height 引起的布局，不必再等两帧异步 LayoutUpdated
                // （PaginateAsync 内部已有自己的尺寸稳定等待，这里重复等只会白拖 ~300ms）
                ReaderGrid.UpdateLayout();
                if (_left || _source == null) return;
                double w = ReaderGrid.ActualWidth, h = ReaderGrid.ActualHeight;
                if (w < 1 || h < 1) return;
                // 记录最终几何并作废所有已挂起的防抖重排
                _lastLayoutWidth = w;
                _lastLayoutHeight = h;
                _sizeChangeSeq++;
                // 滚动模式没有分页概念，容器高度变化由 ScrollHost 自然适配
                if (IsScrollMode) return;
                await RepaginateLayoutOnlyAsync();
            }
            catch (Exception ex)
            {
                App.Trace($"chrome toggle repaginate failed: {ex.Message}");
            }
            finally
            {
                _chromeToggleRepaginatePending = false;
            }
        }

        /// <summary>
        /// 底栏「贴边浮现 ↔ 常显」切换后，正文可用高度相差一整条底栏：
        /// 下边距随之改为量到底栏顶边（见 <see cref="BottomBarLayoutReserve"/>），
        /// 因此当前章要按新几何重排一次，否则末行文字会压在底栏底下或反过来留白。
        /// </summary>
        private void RepaginateForBottomBarReserve(bool autoHideChanged)
        {
            double reserve = BottomBarLayoutReserve(ReaderSettings.Current);
            if (Math.Abs(reserve - _bottomBarLayoutReserve) < 0.5) return;
            _bottomBarLayoutReserve = reserve;
            if (_left || _source == null) return;
            if (_isPaginating)
            {
                // 正在排版：本轮结束后按最新设置补排（几何已由上面的字段记录）
                if (!autoHideChanged) _repaginatePending = true;
                return;
            }
            if (!_firstPaginationDone) return;
            // 顶栏开关同时还会改变客户区高度（系统标题栏折叠/恢复）：
            // 那种情况由 ApplyChromeMode 末尾的 RepaginateForChromeToggleAsync
            // 按最终尺寸统一排一次，这里不重复排，避免同一改动排两遍
            if (autoHideChanged) return;

            if (IsScrollMode)
            {
                // 滚动模式不按页排版：只把卡片下边距改量到底栏顶边即可
                var settings = ReaderSettings.Current;
                ScrollCard.Margin = new Thickness(settings.MarginLeft, settings.MarginTop, 0,
                    settings.MarginBottom + reserve);
                return;
            }

            _ = RepaginateLayoutOnlyAsync();
        }

        /// <summary>
        /// 唯一的栏位显隐状态机。顶栏与底栏各自按自己的闲时隐藏设置判断：
        /// 未开启闲时隐藏的栏位始终显示；开启的栏位只在鼠标贴到对应边缘热区时唤出。
        /// 侧栏/设置浮层打开时顶栏一律收起；普通鼠标移动、翻页都不会唤醒隐藏中的栏位。
        /// </summary>
        private void EvaluateChrome()
        {
            if (!_autoHideTopBar && !_idleHideBottomBar)
            {
                // 常显模式：每次评估都顺手把两栏放回显示态。开关就在设置卡片里，
                // 当场关掉后若只依赖切换那一刻的那次调用，卡片收起等路径可能再无人恢复。
                SetChrome(true, true);
                return;
            }

            // 底栏未参与闲时隐藏时始终显示，不受顶栏开关影响
            bool bottomAlways = !_idleHideBottomBar;

            if (_sidePaneOpen)
            {
                // 目录/书签面板打开：顶栏收起（面板自带标签栏与返回按钮），
                // 底栏按自身设置决定是否保留
                SetChrome(false, bottomAlways);
                return;
            }

            if (_settingsOpen)
            {
                // 设置卡片占据右侧整列，闲时隐藏的底栏不随卡片唤出；
                // 顶栏闲时隐藏时仍需显示——设置按钮在顶栏内，卡片顶距按顶栏计算
                SetChrome(_autoHideTopBar, bottomAlways);
                return;
            }

            if (_lastPointer is Windows.Foundation.Point p && _pointerInside)
            {
                var h = ReaderGrid.ActualHeight;

                // 顶栏（56px，与屏幕顶端齐平）：隐藏时只有鼠标真正碰到屏幕最顶端
                // （顶部 3px 条带）才唤出，而不是进入上方区域就出现；
                // 一旦唤出，在顶栏高度内保持可见，鼠标下移离开后才隐藏，保证够得着按钮。
                const double topRevealEdge = 3;
                bool showTop = false;
                if (_autoHideTopBar)
                {
                    showTop = _topBarShown
                        ? _clientY <= 56
                        : _clientY <= topRevealEdge;
                }

                // 正在用鼠标左键选择正文文字并拖拽时，闲时隐藏的栏位都不唤醒：
                // 栏位弹出会抢走指针、打断选区。松开左键后唤醒功能恢复正常。
                bool selecting = _hasTextSelection &&
                    (GetAsyncKeyState(VkLButton) & 0x8000) != 0;
                bool showBottom = bottomAlways || p.Y >= h - EdgeHotZone;
                if (selecting && _idleHideBottomBar) showBottom = false;
                if (selecting) showTop = false;
                SetChrome(showTop, showBottom);
                return;
            }

            // 尚未取得鼠标位置或鼠标已离开阅读区：闲时隐藏的栏位收起，
            // 未参与闲时隐藏的栏位按自身设置常显
            SetChrome(false, bottomAlways);
        }

        /// <summary>
        /// 通过 Win32 查询全局鼠标位置：系统标题栏区域会拦截 XAML 指针事件，
        /// 只能用屏幕坐标判断鼠标是否位于窗口顶部标题栏 / 客户区内 / 已离开窗口。
        /// </summary>
        private void PollPointerPosition()
        {
            try
            {
                if (_hwnd == IntPtr.Zero && App.MainWindowInstance != null)
                    _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(App.MainWindowInstance);
                if (_hwnd == IntPtr.Zero) return;

                if (GetCursorPos(out var screen) && GetClientRect(_hwnd, out var rc) &&
                    ScreenToClient(_hwnd, ref screen))
                {
                    var scale = GetDpiForWindow(_hwnd) / 96.0;
                    if (scale <= 0) scale = 1.0;
                    var x = screen.X / scale;
                    var clientY = screen.Y / scale;
                    var w = (rc.Right - rc.Left) / scale;
                    var h = (rc.Bottom - rc.Top) / scale;
                    // 折叠模式下标题栏高度为 0，客户区已与屏幕顶端齐平
                    var titleH = MainWin?.EffectiveTitleBarHeight
                                 ?? MainWindow.TitleBarHeight;

                    if (x >= 0 && clientY >= 0 && x <= w && clientY <= h)
                    {
                        _pointerInside = true;
                        _clientY = clientY;
                        _pointerOverTitleBar = titleH > 0 && clientY < titleH - 0.5;
                        _lastPointer = new Windows.Foundation.Point(x, clientY - titleH);
                    }
                    else
                    {
                        _pointerInside = false;
                        _pointerOverTitleBar = false;
                    }
                }
            }
            catch (Exception ex)
            {
                App.Trace($"PollPointerPosition failed: {ex.Message}");
            }
        }

        private void ChromeTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            // 最小化时鼠标不可能进入边缘热区：跳过每节拍 4 次 P/Invoke 的空转。
            // 计时器不停止，恢复窗口后自动继续生效。
            if (MainWin?.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter
                { State: Microsoft.UI.Windowing.OverlappedPresenterState.Minimized })
                return;
            // 每个节拍先用全局坐标校正鼠标位置（含标题栏与窗口外区域），再评估显隐
            PollPointerPosition();
            EvaluateChrome();
        }

        private void ReaderGrid_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            // 注释弹窗按点击位置定位；RichTextBlock 内部可能已处理该事件，
            // AddHandler(..., handledEventsToo: true) 保证这里仍能拿到坐标。
            var pos = e.GetCurrentPoint(ReaderGrid).Position;
            _lastPointer = pos;
            // 注释弹窗必须用“这一次按下”的坐标：_lastPointer 之后可能被
            // PollPointerPosition 按 Win32 鼠标位置改写，导致弹窗跑到左上角。
            _noteAnchorPointer = pos;
            _noteAnchorPointerTicks = Environment.TickCount64;
            _pointerInside = true;
        }

        private void ReaderGrid_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            // 只记录鼠标位置：是否显示栏位完全由“是否处于边缘热区”决定
            _pointerInside = true;
            _pointerOverTitleBar = false;
            var pos = e.GetCurrentPoint(ReaderGrid).Position;
            var titleH = MainWin?.EffectiveTitleBarHeight
                         ?? MainWindow.TitleBarHeight;
            _clientY = pos.Y + titleH;
            _lastPointer = pos;
            if (_autoHideTopBar || _idleHideBottomBar) EvaluateChrome();
        }

        private void ReaderGrid_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            // 可能是移入系统标题栏（无 XAML 事件），不立即隐藏：
            // 由下一次计时器轮询（≤200ms）用全局鼠标坐标判定，避免顶栏闪烁
            _pointerInside = false;
        }

        /// <summary>
        /// 面板“开始打开”的瞬间：在此重建当前列表的条目容器，使其在面板滑入的
        /// 同一批布局中即以原生 EntranceThemeTransition 初始态（透明 + 下移偏移）
        /// 生成，随面板滑入一起逐项入场。绝不能放到 PaneOpened（滑入完成后）：
        /// 那时列表已完整渲染多帧，再清空重建会先闪一下完整文字，像卡顿。
        /// </summary>
        private void SidePane_PaneOpening(object sender, object e)
        {
            // 保险：上一次标签切换若被快速连点 / 立即关面板打断，列表可能残留透明态。
            // 两个面板都重置，避免再次打开时其中一个整片透明
            TocList.Opacity = 1;
            BookmarkPane.Opacity = 1;
            // 校准指示条到当前标签（DPI / 布局变化后位置可能漂移；值未变则不滑动）
            PositionTabIndicator(BookmarkTab.IsChecked == true ? BookmarkTab : TocTab);
            PlayPaneEntrance(BookmarkPane.Visibility == Visibility.Visible);
            // 打开面板时目录若在前台：滚动定位并高亮当前章节（容器已在入场重播中
            // 同步生成，ScrollIntoView 在面板滑入期间就位，用户看不到滚动过程）
            if (TocList.Visibility == Visibility.Visible)
                SyncTocCurrentItem(scrollIntoView: true);
        }

        private void SidePane_PaneOpened(object sender, object e)
        {
            _sidePaneOpen = true;
            // 滑入完成后布局必然就绪：若 SizeChanged 的首次定位因故未生效，这里兜底
            PositionTabIndicator(BookmarkTab.IsChecked == true ? BookmarkTab : TocTab);
            // 后台补测可能已经更新了页数但没刷新目录（关闭时不值得更新虚拟化行）
            RefreshTocPageNumbers();
            SchedulePageCountFill();
            // 无论是否自动隐藏，面板打开时顶栏与底栏一起隐藏
            if (_autoHideTopBar)
                EvaluateChrome();
            else
                SetChrome(false, false);
        }

        private void SidePane_PaneClosed(object sender, object e)
        {
            HideTocTitleTip();
            _sidePaneOpen = false;
            // 关面板会打断可能尚未揭面的标签切换帧等待：作废序号，下次打开由
            // PaneOpening 统一重置不透明度，杜绝透明残留
            _paneSwitchSeq++;
            // 面板打开期间键盘方向键可能移动过列表选中项：关闭时恢复为真实阅读位置
            SyncTocCurrentItem();
            if (_autoHideTopBar || _idleHideBottomBar)
                EvaluateChrome();
            else
                SetChrome(true, true);
            // 焦点随关闭按钮 / 列表一起消失（控件已折叠）：交回页面，方向键继续可翻页
            DispatcherQueue.TryEnqueue(FocusReaderSurface);
        }

        /// <summary>点击面板以外的阅读区收起侧栏（Grid 无按钮的悬停底色，不会把正文染白）。</summary>
        private void PaneDismissLayer_Tapped(object sender, TappedRoutedEventArgs e)
            => SetSidePaneOpen(false);

        /// <summary>
        /// 打开 / 收起侧栏（目录·书签）。侧栏是页面内的覆盖层，不再是 SplitView 弹层：
        /// 弹层展开期间会连窗口标题栏的指针事件一起吞掉，顶部的书签/设置/目录按钮
        /// 因此既没有悬浮反馈、点击也只会被当成“点面板外面”而先收起面板。
        /// 覆盖层只占阅读区，标题栏始终可交互。
        /// </summary>
        private void SetSidePaneOpen(bool open)
        {
            if (open == _sidePaneOpenRequested) return;
            _sidePaneOpenRequested = open;

            if (open)
            {
                // 与设置卡片互斥：都贴在右侧，同时展开会互相遮挡
                if (_settingsOpen) CloseSettingsCard();
                SidePaneOverlay.IsHitTestVisible = true;
                SidePaneOverlay.Visibility = Visibility.Visible;
                // 与 SplitView 的 PaneOpening / PaneOpened 时序对齐：
                // 开始滑入时重建列表容器（条目随面板一起入场），到位后再补测页数、整理 chrome
                SidePane_PaneOpening(this, EventArgs.Empty);
            }
            else
            {
                // 标签切换的「等 2 个合成帧再揭面」可能尚未完成、也可能因本次收起
                // 作废：列表会停在 Opacity=0，收起动画期间整块内容不可见，看起来
                // 就像没有播放收回动画。与 PaneOpening 的复位对称，这里补一次。
                TocList.Opacity = 1;
                BookmarkPane.Opacity = 1;
                // 收起途中立刻放开命中：动画万一没走完，覆盖层也不能继续挡住
                // 下面的设置卡片与正文点击
                SidePaneOverlay.IsHitTestVisible = false;
            }

            // 覆盖层先变为可见、再取合成视觉：首次打开时若还在 Collapsed 状态下
            // 取 Visual，可能与之后真正参与渲染的不是同一份，导致首次开合整段
            // 看不到动画。放在这里对收起路径同样安全（覆盖层本来就是 Visible）。
            var visual = EnsureSidePaneVisual();

            // 收尾不再由计时器按固定毫秒猜：动画是否播完，交给 WinUI Composition
            // 的动画批次完成通知；计时器只在合成器暂停等异常情况下超时兜底。
            var seq = ++_sidePaneAnimSeq;
            AnimateSidePane(visual, open, seq);
            ScheduleSidePaneFallback(open, seq);
        }

        /// <summary>
        /// 取侧栏宿主的合成视觉并放到屏外初始态。位移必须用 Translation：
        /// 它是布局之外的附加偏移，直接动画 visual.Offset 会被 XAML 布局覆盖；
        /// 也不用 RenderTransform——那条路只能做 UI 线程动画。
        /// </summary>
        private Visual EnsureSidePaneVisual()
        {
            if (_sidePaneVisual is { } existing) return existing;

            ElementCompositionPreview.SetIsTranslationEnabled(SidePaneHost, true);
            var visual = ElementCompositionPreview.GetElementVisual(SidePaneHost);
            visual.Properties.InsertVector3("Translation", new Vector3(SidePaneWidth, 0f, 0f));
            visual.Opacity = 0f;
            _sidePaneVisual = visual;
            return visual;
        }

        /// <summary>
        /// 侧栏滑入 / 滑出：位移与淡入淡出都用 WinUI Composition 原生动画，跑在合成线程。
        /// 收尾由 CompositionScopedBatch.Completed 通知（框架在动画真正结束时触发），
        /// 不再用固定毫秒的计时器猜：原先收起只有 60ms、计时器 80ms 就折叠覆盖层，
        /// 合成器忙、动画晚提交一帧就会被整个截断，表现就是“这次没有收回动画”。
        /// 收起时先滑出、后半段再整体渐隐（前 25% 保持完全不透明）。
        /// </summary>
        private void AnimateSidePane(Visual visual, bool open, int seq)
        {
            var comp = visual.Compositor;
            // 两个动画放进同一个批次：批次结束 = 动画真的播完了
            var batch = comp.CreateScopedBatch(CompositionBatchTypes.Animation);
            // 展开沿用 Fluent 的减速曲线；收起用“起步快、尾段微缓”的曲线，
            // 面板迅速离场但不硬切
            var easeOpen = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.10f, 0.90f), new Vector2(0.20f, 1.00f));
            var easeClose = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.20f, 0.00f), new Vector2(0.60f, 1.00f));
            var ease = open ? easeOpen : easeClose;

            var targetTranslation = new Vector3(open ? 0f : SidePaneWidth, 0f, 0f);
            float targetOpacity = open ? 1f : 0f;

            // 先停旧动画并把当前值取出来做第 0 帧：任意时刻反向连点都从
            // 当前位置续上，不会跳变。
            visual.StopAnimation("Translation");
            visual.StopAnimation("Opacity");
            visual.Properties.TryGetVector3("Translation", out var fromTranslation);
            float fromOpacity = visual.Opacity;

            // 但 StopAnimation 固化「当前动画值」的时机由合成器决定：偶尔这里读到的
            // 仍是 EnsureSidePaneVisual 写入的初始 base value（屏外位置 / 全透明）。
            // 于是起点恰好等于终点，整段动画没有任何可见位移，收尾计时器到点后
            // 覆盖层被直接折叠 —— 表现就是「这次完全没有收回动画」。
            // 只在读到无效起点时补正为另一端的稳定态：正常路径与中途反向连点
            // 都沿用读到的真实当前值，行为不变。
            if ((fromTranslation - targetTranslation).Length() < 0.5f)
                fromTranslation = new Vector3(open ? SidePaneWidth : 0f, 0f, 0f);
            if (Math.Abs(fromOpacity - targetOpacity) < 0.01f)
                fromOpacity = open ? 0f : 1f;

            var slide = comp.CreateVector3KeyFrameAnimation();
            slide.Target = "Translation";
            slide.Duration = TimeSpan.FromMilliseconds(open ? SidePaneOpenMs : SidePaneCloseMs);
            slide.InsertKeyFrame(0f, fromTranslation);
            slide.InsertKeyFrame(1f, targetTranslation, ease);
            visual.StartAnimation("Translation", slide);

            // 收起：前 25% 保持不透明，面板先滑出去再整体渐隐；被打断时
            // 起点不是 1，就直接从当前透明度淡出，避免先亮一下
            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.Duration = TimeSpan.FromMilliseconds(open ? 180 : SidePaneCloseMs);
            fade.InsertKeyFrame(0f, fromOpacity);
            if (!open && fromOpacity >= 0.99f)
                fade.InsertKeyFrame(0.25f, 1f);
            fade.InsertKeyFrame(1f, open ? 1f : 0f, ease);
            visual.StartAnimation("Opacity", fade);

            // 框架托管的完成通知：两个动画都播完后由合成器触发；若被下一次开合
            // 的 StopAnimation 提前结束，旧代次的回调会在 FinishSidePanePhase 里被丢弃。
            // Completed 来自合成器线程，必须切回 UI 线程再碰可视树。
            void ReleaseBatch() { try { batch.Dispose(); } catch { } }
            batch.Completed += (_, _) =>
            {
                // TryEnqueue 失败（页面队列已关闭）时回调不会执行，这里直接释放批次，
                // 避免事件委托一直持有本页引用。
                if (!DispatcherQueue.TryEnqueue(() =>
                {
                    try { FinishSidePanePhase(open, seq); }
                    finally { ReleaseBatch(); }
                })) ReleaseBatch();
            };
            batch.End();
            // 同 FadeBar：StartAnimation 已复制参数，动画与缓动函数可直接释放
            slide.Dispose();
            fade.Dispose();
            easeOpen.Dispose();
            easeClose.Dispose();
        }

        /// <summary>
        /// 一次开合动画真正结束（或兜底超时）时收尾。动画播完才折叠覆盖层，
        /// 所以不会再把收回动画中途截断；代次与目标态双重校验，保证连点反向、
        /// 离页、旧批次迟到的回调都不会误操作。
        /// </summary>
        private void FinishSidePanePhase(bool opened, int seq)
        {
            if (_left || seq != _sidePaneAnimSeq || seq == _sidePaneFinishedSeq) return;
            if (opened != _sidePaneOpenRequested) return; // 期间状态又变了
            _sidePaneFinishedSeq = seq;
            StopSidePaneFallback();
            if (opened)
            {
                SidePane_PaneOpened(this, EventArgs.Empty);
            }
            else
            {
                SidePaneOverlay.Visibility = Visibility.Collapsed;
                SidePaneOverlay.IsHitTestVisible = true;
                SidePane_PaneClosed(this, EventArgs.Empty);
            }
        }

        /// <summary>停止并退订兜底计时器，避免旧回调继续引用本页可视树。</summary>
        private void StopSidePaneFallback()
        {
            _sidePaneTimer?.Stop();
            if (_sidePaneTimer != null && _sidePaneTimerTick != null)
                _sidePaneTimer.Tick -= _sidePaneTimerTick;
            _sidePaneTimerTick = null;
        }

        /// <summary>
        /// 计时器只作异常兜底：窗口最小化 / 被遮挡时合成器不再推进动画，
        /// ScopedBatch 的 Completed 可能迟迟不来，此时仍要折叠覆盖层，否则点设置、
        /// 点正文全都没反应（这正是老实现完全依赖计时器的原因）。间隔远大于动画
        /// 时长，正常情况下一定先由 Completed 收尾，绝不会抢在动画前面。
        /// </summary>
        private void ScheduleSidePaneFallback(bool opened, int seq)
        {
            if (_left) return;
            StopSidePaneFallback();
            // 复用同一个计时器：每次 CreateTimer 都会产生一个被 DispatcherQueue
            // 持有的对象，旧实例只 Stop 不退订会持续引用本页可视树。
            var timer = _sidePaneTimer ?? DispatcherQueue.CreateTimer();
            // 兜底必须明显晚于动画最坏完成时间：宁可异常路径多等一会儿，也绝不
            // 抢在动画前面折叠覆盖层（那正是「收回动画时有时无」的老问题）。
            // 正常路径由 Completed 立即收尾并取消本计时器，这个间隔不会生效。
            timer.Interval = TimeSpan.FromMilliseconds(
                (opened ? SidePaneOpenMs : SidePaneCloseMs) + 600);
            timer.IsRepeating = false;
            Windows.Foundation.TypedEventHandler<
                Microsoft.UI.Dispatching.DispatcherQueueTimer, object> tick = (_, _) =>
            {
                timer.Stop();
                // 已离页 / 计时器已被换掉：不再触碰已离树的控件
                if (_left || !ReferenceEquals(timer, _sidePaneTimer)) return;
                FinishSidePanePhase(opened, seq);
            };
            _sidePaneTimerTick = tick;
            timer.Tick += tick;
            _sidePaneTimer = timer;
            timer.Start();
        }

        /// <summary>
        /// “目录 / 书签”标签点击：RadioButton 同组互斥，点击即切换对应面板。
        /// 标签头为自绘控件（原 Pivot 在 SplitView Overlay 浮层中头部点击不切换、
        /// Tapped 也不冒泡），鼠标 / 触摸 / 键盘均走标准 Click，交互闭环自控。
        /// </summary>
        private void PaneTab_Click(object sender, RoutedEventArgs e)
            => SelectSidePane(ReferenceEquals(sender, BookmarkTab) ? 1 : 0);

        /// <summary>指示条是否已完成首次静默就位（就位后才允许 Reposition 滑动）。</summary>
        private bool _tabIndicatorReady;

        /// <summary>
        /// 把共享指示条对齐到指定标签：宽度=按钮宽度（含左右 8px 内边距，与原下划线
        /// 等宽），左 Margin=按钮相对标签栏原点的 X。仅改 Margin/Width 两个布局属性，
        /// 滑动过程完全由指示条上的原生 RepositionThemeTransition 播放。
        /// 首次调用时过渡尚未挂载：直接静默就位，等一个合成帧（确保该位置已提交）
        /// 后再挂过渡，杜绝第一次显示时从 Margin=0 的左缘“飞出来”。
        /// </summary>
        private void PositionTabIndicator(RadioButton tab)
        {
            if (!tab.IsLoaded || tab.ActualWidth <= 0 || !TabSelectionIndicator.IsLoaded) return;
            Windows.Foundation.Point origin;
            try
            {
                origin = tab.TransformToVisual(TabIndicatorHost)
                    .TransformPoint(new Windows.Foundation.Point(0, 0));
            }
            catch
            {
                // 首次布局前两者可能尚不在同一可视树：等 SizeChanged / PaneOpened 再定位
                return;
            }

            TabSelectionIndicator.Width = tab.ActualWidth;
            TabSelectionIndicator.Margin = new Thickness(origin.X, 0, 0, 0);

            if (_tabIndicatorReady) return;

            // 首次就位：当前无任何 Transitions，可见后直接在终态，不播放滑动
            TabSelectionIndicator.Visibility = Visibility.Visible;
            _tabIndicatorReady = true;
            EventHandler<object>? attach = null;
            attach = (_, _) =>
            {
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= attach;
                if (ReferenceEquals(_tabIndicatorAttach, attach)) _tabIndicatorAttach = null;
                TabSelectionIndicator.Transitions = new TransitionCollection
                {
                    new RepositionThemeTransition { IsStaggeringEnabled = false }
                };
            };
            _tabIndicatorAttach = attach;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += attach;
        }

        /// <summary>
        /// 标签按钮首次获得实际尺寸（Overlay 面板由折叠变为参与布局）时静默就位；
        /// 已就位后尺寸再变化（DPI / 缩放改变）只校准位置，值不变则不产生滑动。
        /// </summary>
        private void Tab_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            // 任一标签尺寸变化（首次获得尺寸或 DPI 改变）：对齐到当前选中标签
            PositionTabIndicator(BookmarkTab.IsChecked == true ? BookmarkTab : TocTab);
        }

        /// <summary>标签切换序号：快速连点时，仅最后一次切换的延时揭面生效。</summary>
        private int _paneSwitchSeq;

        /// <summary>仍挂在 CompositionTarget.Rendering（<b>静态事件</b>）上的一次性回调。
        /// 保存引用是为了能在离页时强制摘除：窗口最小化/被遮挡时不再产生合成帧，
        /// 回调若只靠「下一帧自己退订」就会永久持有本页与整章可视树。</summary>
        private EventHandler<object>? _tabIndicatorAttach;
        private EventHandler<object>? _revealFrameHandler;

        private void DetachPendingFrameHandlers()
        {
            if (_tabIndicatorAttach is { } attach)
            {
                _tabIndicatorAttach = null;
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= attach;
            }
            DetachRevealFrameHandler();
        }

        /// <summary>只摘揭面等待回调；不能顺带摘掉标签指示条的一次性过渡挂载回调，
        /// 否则首次就位后、第一帧到来前的标签切换会让指示条永远失去滑动过渡。</summary>
        private void DetachRevealFrameHandler()
        {
            if (_revealFrameHandler is { } reveal)
            {
                _revealFrameHandler = null;
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= reveal;
            }
        }

        /// <summary>切换侧栏面板：0=目录，1=书签。对标签选中态与面板可见性幂等同步。</summary>
        private void SelectSidePane(int index)
        {
            bool bookmark = index == 1;

            // 幂等：目标面板已经是当前面板（含上一次切换的揭面动画进行中）时直接返回，
            // 不再清空重建整份 ItemsSource——快速连点同一个标签是列表卡顿的主要来源
            bool bookmarkShowing = BookmarkPane.Visibility == Visibility.Visible;
            if (bookmark == bookmarkShowing) return;

            // 目录即将隐藏或重建容器，先收起标题提示
            HideTocTitleTip();

            TocTab.IsChecked = !bookmark;
            BookmarkTab.IsChecked = bookmark;
            // 共享指示条滑到目标标签（原生 RepositionThemeTransition 自动播放）
            PositionTabIndicator(bookmark ? BookmarkTab : TocTab);
            // 使此前任何一次尚未揭面的帧等待立即作废
            int seq = ++_paneSwitchSeq;

            // 统一做法（两个方向一致，避免短列表“单帧生成完毕”的侥幸假设）：
            // 新面板先 Opacity=0（仍 Visible、照常参与布局并生成容器），在透明遮罩下
            // 重播原生逐项入场；旧面板立即收起并复位不透明度。容器由
            // ReplayListItemsEntrance 内的二次 UpdateLayout 同步生成，随后等 2 个
            // 真实合成帧，让“终态首帧”在不可见状态下确定地冲掉，再揭面——
            // 此时原生入场刚起步，随后平滑逐项入场。全程不改变入场动画本身。
            if (bookmark)
            {
                TocList.Opacity = 1;
                TocList.Visibility = Visibility.Collapsed;
                BookmarkPane.Opacity = 0;
                BookmarkPane.Visibility = Visibility.Visible;
                PlayPaneEntrance(true);
                RevealAfterFrames(BookmarkPane, seq, 2);
            }
            else
            {
                BookmarkPane.Opacity = 1;
                BookmarkPane.Visibility = Visibility.Collapsed;
                TocList.Opacity = 0;
                TocList.Visibility = Visibility.Visible;
                RefreshTocPageNumbers();
                SchedulePageCountFill();
                PlayPaneEntrance(false);
                // 容器重建会清空选中项：重新高亮当前章节并滚动定位（在透明遮罩下完成）
                SyncTocCurrentItem(scrollIntoView: true);
                RevealAfterFrames(TocList, seq, 2);
            }
        }

        /// <summary>
        /// 按真实合成帧（而非墙上时钟）延时揭面：第 1 帧在透明态下冲掉容器重建的
        /// “终态首帧”，第 2 帧提交前恢复不透明，此时入场动画仅进行一帧、观感为自然
        /// 起步。长帧 / 高刷新率显示器下也稳定；序号失效（又点了别的标签）时只退订，
        /// 绝不修改新一轮切换的状态。
        /// </summary>
        private void RevealAfterFrames(UIElement incoming, int seq, int frames)
        {
            int remaining = frames;
            EventHandler<object>? handler = null;
            handler = (_, _) =>
            {
                if (seq != _paneSwitchSeq)
                {
                    Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= handler;
                    if (ReferenceEquals(_revealFrameHandler, handler)) _revealFrameHandler = null;
                    return;
                }
                if (--remaining > 0) return;
                Microsoft.UI.Xaml.Media.CompositionTarget.Rendering -= handler;
                if (ReferenceEquals(_revealFrameHandler, handler)) _revealFrameHandler = null;
                incoming.Opacity = 1;
            };
            // 同一时刻只保留最后一次切换的等待回调：旧的立即摘除，
            // 避免连续切换标签在静态事件上堆积闭包。
            // 这里只摘揭面回调，不能摘标签指示条的首次过渡挂载回调。
            DetachRevealFrameHandler();
            _revealFrameHandler = handler;
            Microsoft.UI.Xaml.Media.CompositionTarget.Rendering += handler;
        }

        /// <summary>
        /// 重播侧栏当前面板的 WinUI 原生入场（EntranceThemeTransition：上移淡入、逐项交错）。
        /// </summary>
        private void PlayPaneEntrance(bool bookmark)
        {
            if (bookmark)
            {
                ReplayListItemsEntrance(BookmarkList);
                // 无书签时列表为空：让“暂无书签”提示自身重播原生入场
                if (NoBookmarkHint.Visibility == Visibility.Visible)
                    ReplayElementEntrance(NoBookmarkHint);
            }
            else
            {
                ReplayListItemsEntrance(TocList);
            }
        }

        /// <summary>
        /// 重播 ListView 列表项的原生逐项入场：条目容器上的 ItemContainerTransitions
        /// （默认含 EntranceThemeTransition）只在容器被生成并加入内部面板时播放。
        /// 置空 ItemsSource 后立即 UpdateLayout 同步清空全部容器，赋回数据源后
        /// 再 UpdateLayout 一次——同步强制生成视口内首批容器：这样“容器创建”不依赖
        /// 后续异步布局帧，紧接着的第 1 个合成帧必为其“终态首帧”（在透明遮罩下不可见），
        /// 第 2 帧入场动画进行中再揭面（见 RevealAfterFrames），时序完全确定、不闪。
        /// 否则 CPU 繁忙（面板滑入与重建同帧）时容器可能晚 1~N 帧才生成，固定帧数
        /// 等待就会早揭面而撞上终态首帧。
        /// </summary>
        private static void ReplayListItemsEntrance(ListView list)
        {
            object? items = list.ItemsSource;
            if (items is null) return;
            list.ItemsSource = null;
            list.UpdateLayout();
            list.ItemsSource = items;
            list.UpdateLayout();
        }

        /// <summary>
        /// 重播普通元素自身的原生入场：必须重挂元素本身（重挂祖先不会稳定触发
        /// 子元素的 EntranceThemeTransition）。原位取出再插回，布局位置不变。
        /// </summary>
        private static void ReplayElementEntrance(FrameworkElement element)
        {
            if (element.Parent is not Panel panel) return;
            int index = panel.Children.IndexOf(element);
            if (index < 0) return;
            panel.Children.RemoveAt(index);
            panel.Children.Insert(index, element);
        }

        // 设置卡片下滑距离 / 时长 / 缓动：位移 55px；
        // 展开 300ms、收起 400ms（收起更从容）；
        // 曲线沿用浮层淡入的 (0.1,0.9)→(0.2,1.0)；全部走合成器线程
        private const float SettingsCardSlideDistance = 55f;
        private static readonly TimeSpan SettingsCardDuration = TimeSpan.FromMilliseconds(300);
        private static readonly TimeSpan SettingsCardCloseDuration = TimeSpan.FromMilliseconds(400);
        // 收起时“内容文字”的淡出时长：150ms 内文字先消失，之后只剩卡片背景
        // 继续完成 400ms 的渐隐 + 上滑；展开方向仍用 300ms 不变
        private static readonly TimeSpan SettingsCardContentCloseFadeDuration =
            TimeSpan.FromMilliseconds(150);

        /// <summary>
        /// 首次取得卡片 visual，开启 Translation 并写入隐藏初始态（透明、上移）。
        /// 必须在卡片仍 Collapsed 时调用：初始态先于“可见”存在，显示首帧不闪现。
        /// 内容区 visual 的不透明度单独管理：收起时快速淡出，与卡片背景渐隐解耦。
        /// </summary>
        private void EnsureSettingsCardVisual()
        {
            if (_settingsCardVisual != null) return;
            ElementCompositionPreview.SetIsTranslationEnabled(SettingsCard, true);
            var visual = ElementCompositionPreview.GetElementVisual(SettingsCard);
            visual.Opacity = 0f;
            visual.Properties.InsertVector3("Translation",
                new Vector3(0f, -SettingsCardSlideDistance, 0f));
            _settingsCardVisual = visual;

            // 内容作为 Border 子级，随卡片 Translation 一起移动，自身只动 Opacity
            var content = ElementCompositionPreview.GetElementVisual(SettingsCardContent);
            content.Opacity = 0f;
            _settingsContentVisual = content;
        }

        /// <summary>设置卡片期望的视觉右边距（DIP）：与可见屏幕边缘保持 4px。</summary>
        private const double SettingsCardRightGap = 4.0;

        /// <summary>底栏高度（与 XAML 中 BottomBar.Height="56" 一致）。
        /// 卡片打开期间底栏必然可见，且其 Canvas.ZIndex(10) 高于卡片(5)：
        /// 卡片一旦压进底栏区域，最下方的「存储位置 / 恢复默认」会被整块盖住。</summary>
        private const double BottomBarHeight = 56.0;

        /// <summary>卡片 Border 自身的上下边框厚度：XAML 中 BorderThickness=1，
        /// 且 Padding 已去掉上下内边距（Padding="0,0,2,0"），内容区贴内边缘滚动，
        /// 因此算可用高度时只需让出这 2px 边框。</summary>
        private const double SettingsCardVerticalChrome = 2.0;

        /// <summary>卡片底边与底栏顶边之间保留的呼吸间距。</summary>
        private const double SettingsCardBottomGap = 8.0;

        /// <summary>卡片内容区高度上限：窗口再高也不铺满整屏，保持“浮层”的体量。</summary>
        private const double SettingsCardMaxHeight = 620.0;

        /// <summary>
        /// 按窗口当前“出血边框”设置卡片右 Margin。最大化时客户区比可见屏幕每边
        /// 多出数像素（resize 边框藏区），直接写 4 会落在屏幕外表现为贴边，
        /// 因此右 Margin = 4 + 出血宽度。
        /// 顶部：自动隐藏模式下悬浮顶栏（56px）压在页面顶端，卡片与栏位保持 1px
        /// 间距；非自动隐藏模式下顶栏内容驻留窗口标题栏、页面顶端即为标题栏下沿，
        /// 卡片只需 2px 间距，否则会空出一整条顶栏的高度显得过分靠下。
        /// 高度：同时让出顶栏、卡片上下边框与底栏（底栏恒在卡片之上），
        /// 并封顶 SettingsCardMaxHeight——高窗口下卡片不该铺满整屏。
        /// </summary>
        private void ApplySettingsCardPlacement()
        {
            double overscan = MainWin?.RightOverscanInDips ?? 0;
            double top = _autoHideTopBar ? 57 : 2;
            SettingsCard.Margin = new Thickness(0, top, SettingsCardRightGap + overscan, 0);
            // 旧实现只减顶部与 12px 余量：卡片下沿会一直伸到底栏底下，
            // 且窗口越高卡片越长（1080p 上几乎铺满全屏），最下方的
            // 「存储位置 / 恢复默认」被底栏整块盖住，内部也滚不出可视区。
            double available = ReaderGrid.ActualHeight - top - SettingsCardVerticalChrome
                               - BottomBarHeight - SettingsCardBottomGap;
            if (available > SettingsCardMaxHeight) available = SettingsCardMaxHeight;
            // 窗口极矮时也要给一个能滚动的可用高度，否则会退回 XAML 的 620 继续溢出
            if (available < 120) available = 120;
            SettingsCardContent.MaxHeight = available;
        }

        private void OnVisibleFrameChanged() => ApplySettingsCardPlacement();

        private void SettingsButton_Click(object sender, RoutedEventArgs e)
        {
            if (_settingsOpen) CloseSettingsCard();
            else OpenSettingsCard();
        }

        /// <summary>
        /// 展开卡片：材质先就位，再显示关闭层与卡片，同步启动 Opacity + 下滑
        /// 合成动画。动画第 0 帧显式取 visual 当前值——正常情况是初始态，
        /// 若发生在收起动画被打断时则从当前中间值平滑续上，绝不跳变。
        /// </summary>
        private void OpenSettingsCard()
        {
            if (_settingsOpen) return;
            // 侧栏与设置卡片互斥：两者都贴在阅读区右侧，同时展开会互相遮挡
            if (_sidePaneOpenRequested) SetSidePaneOpen(false);
            // 兜底：首屏排版极快时字体下拉可能还没机会填充，打开设置就现填一次
            if (FontCombo.Items.Count == 0)
                PopulateFontCombo(ReaderSettings.Current.FontFamilyName);
            EnsureSettingsCardVisual();
            var visual = _settingsCardVisual!;
            var comp = visual.Compositor;

            // 打断可能正在播放的收起动画；收起完成回调凭 _settingsCardClosing 判定后自动失效
            _settingsCardClosing = false;
            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            _settingsContentVisual?.StopAnimation("Opacity");

            _settingsOpen = true;
            ApplyOne(SettingsCard, ReaderSettings.Current.UsePanelAcrylic);
            // 展开瞬间再按当前窗口状态校准一次右边距（最大化 / 还原可能刚发生）
            ApplySettingsCardPlacement();
            SettingsDismissLayer.Visibility = Visibility.Visible;
            SettingsCard.Visibility = Visibility.Visible;

            visual.Properties.TryGetVector3("Translation", out var fromTranslation);
            PlaySettingsCardAnimation(visual, _settingsContentVisual!, comp,
                visual.Opacity, 1f,
                _settingsContentVisual!.Opacity, 1f,
                fromTranslation, new Vector3(0f, 0f, 0f),
                closing: false);

            EvaluateChrome();
        }

        /// <summary>
        /// 收起卡片：从当前值反向播放上滑 + 淡出；ScopedBatch 完成后才在 UI 线程
        /// 折叠元素。折叠时 visual 恰好停在初始态（透明、上移），下次展开天然无闪现。
        /// </summary>
        private void CloseSettingsCard()
        {
            if (!_settingsOpen) return;
            EnsureSettingsCardVisual();
            var visual = _settingsCardVisual!;
            var comp = visual.Compositor;

            visual.StopAnimation("Opacity");
            visual.StopAnimation("Translation");
            _settingsContentVisual?.StopAnimation("Opacity");

            _settingsOpen = false;
            _settingsCardClosing = true;
            visual.Properties.TryGetVector3("Translation", out var fromTranslation);
            PlaySettingsCardAnimation(visual, _settingsContentVisual!, comp,
                visual.Opacity, 0f,
                _settingsContentVisual!.Opacity, 0f,
                fromTranslation, new Vector3(0f, -SettingsCardSlideDistance, 0f),
                closing: true);

            EvaluateChrome();
        }

        /// <summary>
        /// 播放卡片单段开 / 关动画。第 0 帧取传入的当前值、第 1 帧为目标值，
        /// 因此任意时刻反向打断都连续无跳变。
        /// · 卡片 visual（背景 + 描边）：Opacity 与 Translation 展开 300ms、收起 400ms；
        /// · 内容 visual（文字 / 控件）：只动 Opacity，作为子元素随卡片一起上滑。
        ///   收起时用更短的 150ms——文字先快速淡出，背景继续按 400ms 渐隐；
        ///   展开时仍为 300ms，保持原观感。
        /// </summary>
        private void PlaySettingsCardAnimation(Visual card, Visual content, Compositor comp,
            float fromCardOpacity, float toCardOpacity,
            float fromContentOpacity, float toContentOpacity,
            Vector3 fromTranslation, Vector3 toTranslation,
            bool closing)
        {
            var easing = comp.CreateCubicBezierEasingFunction(
                new Vector2(0.10f, 0.90f), new Vector2(0.20f, 1.00f));
            // 收起用 400ms（更从容），展开保持 300ms
            var cardDuration = closing ? SettingsCardCloseDuration : SettingsCardDuration;

            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.Target = "Opacity";
            fade.Duration = cardDuration;
            fade.InsertKeyFrame(0f, fromCardOpacity);
            fade.InsertKeyFrame(1f, toCardOpacity, easing);

            var slide = comp.CreateVector3KeyFrameAnimation();
            slide.Target = "Translation";
            slide.Duration = cardDuration;
            slide.InsertKeyFrame(0f, fromTranslation);
            slide.InsertKeyFrame(1f, toTranslation, easing);

            var cardGroup = comp.CreateAnimationGroup();
            cardGroup.Add(fade);
            cardGroup.Add(slide);

            // 内容文字的独立淡出（不带上滑：位置由父卡片的 Translation 承载）
            var contentFade = comp.CreateScalarKeyFrameAnimation();
            contentFade.Target = "Opacity";
            contentFade.Duration = closing ? SettingsCardContentCloseFadeDuration : SettingsCardDuration;
            contentFade.InsertKeyFrame(0f, fromContentOpacity);
            contentFade.InsertKeyFrame(1f, toContentOpacity, easing);

            // 合成器在 StartAnimation/StartAnimationGroup 时已复制动画参数：本轮创建的
            // 动画、动画组与缓动函数都可立即释放（卡片开合是高频交互路径，靠 GC 终结器
            // 回收 COM 引用会把它们多留若干个 GC 周期）。
            void ReleaseAnimations()
            {
                cardGroup.Dispose();
                fade.Dispose();
                slide.Dispose();
                contentFade.Dispose();
                easing.Dispose();
            }

            if (closing)
            {
                // 批次同时覆盖卡片组与内容淡出：完成时刻取最长的 400ms，
                // 保证卡片背景渐隐 + 上滑完整播完后才折叠
                int seq = ++_settingsCardCloseSeq;
                var batch = comp.CreateScopedBatch(CompositionBatchTypes.Animation);
                void ReleaseBatch() { try { batch.Dispose(); } catch { } }
                batch.Completed += (_, _) =>
                {
                    if (!DispatcherQueue.TryEnqueue(() =>
                    {
                        try
                        {
                            // 已完成返回书库转场：回调不能再碰控件或驱动 EvaluateChrome
                            if (_left) return;
                            // 可能已被重新展开打断：本次收起结果作废，保持卡片可见
                            if (!_settingsCardClosing) return;
                            // 已被更新的一次收起取代：由那一次的完成回调负责折叠
                            if (seq != _settingsCardCloseSeq) return;
                            _settingsCardClosing = false;
                            SettingsCard.Visibility = Visibility.Collapsed;
                            SettingsDismissLayer.Visibility = Visibility.Collapsed;
                            EvaluateChrome();
                            // 卡片里的控件随折叠失去焦点：交回页面，方向键继续可翻页
                            FocusReaderSurface();
                        }
                        finally { ReleaseBatch(); }
                    })) ReleaseBatch();
                };
                card.StartAnimationGroup(cardGroup);
                content.StartAnimation("Opacity", contentFade);
                batch.End();
                ReleaseAnimations();

                // 后台 / 最小化时合成器不再推进动画，Completed 可能永不触发：
                // _settingsCardClosing 会永久为 true，Back_Click 与 Esc 因此再也
                // 进不去返回逻辑。超时强制复位；正常 400ms 动画完成后
                // _settingsCardClosing 已是 false，这里是个空操作。
                var queue = DispatcherQueue;
                async Task WatchdogAsync()
                {
                    try
                    {
                        await Task.Delay(1000).ConfigureAwait(false);
                        queue.TryEnqueue(() =>
                        {
                            if (_left || !_settingsCardClosing) return;
                            // 上一次收起的看门狗不得作用到本次收起上
                            if (seq != _settingsCardCloseSeq) return;
                            _settingsCardClosing = false;
                            SettingsCard.Visibility = Visibility.Collapsed;
                            SettingsDismissLayer.Visibility = Visibility.Collapsed;
                            // 与正常 Completed 路径一致：折叠后重算 chrome 并把焦点交回页面，
                            // 否则焦点留在已折叠控件上，方向键翻页会失灵。
                            EvaluateChrome();
                            FocusReaderSurface();
                        });
                    }
                    catch (Exception ex)
                    {
                        // 看门狗自身失效会让 _settingsCardClosing 永久为 true，
                        // 返回按钮与 Esc 随之失效：记录并尽最大努力复位，不能再
                        // 把异常丢给一个无人观察的 fire-and-forget 任务。
                        App.LogCrash("ReaderPage.SettingsWatchdog", ex);
                        try
                        {
                            queue.TryEnqueue(() =>
                            {
                                if (_left) return;
                                if (seq != _settingsCardCloseSeq) return;
                                _settingsCardClosing = false;
                                SettingsCard.Visibility = Visibility.Collapsed;
                                SettingsDismissLayer.Visibility = Visibility.Collapsed;
                                EvaluateChrome();
                                FocusReaderSurface();
                            });
                        }
                        catch (Exception enqueueEx)
                        {
                            App.LogCrash("ReaderPage.SettingsWatchdog", enqueueEx);
                        }
                    }
                }
                App.ObserveTask(WatchdogAsync(), "ReaderPage.SettingsWatchdog");
            }
            else
            {
                card.StartAnimationGroup(cardGroup);
                content.StartAnimation("Opacity", contentFade);
                ReleaseAnimations();
            }
        }

        /// <summary>无动画瞬时收起（返回书库转场开始时调用，卡片随整页一起淡出即可）。</summary>
        private void SnapSettingsCardClosed()
        {
            _settingsOpen = false;
            _settingsCardClosing = false;
            SettingsCard.Visibility = Visibility.Collapsed;
            SettingsDismissLayer.Visibility = Visibility.Collapsed;
            if (_settingsCardVisual is { } visual)
            {
                visual.StopAnimation("Opacity");
                visual.StopAnimation("Translation");
                visual.Opacity = 0f;
                visual.Properties.InsertVector3("Translation",
                    new Vector3(0f, -SettingsCardSlideDistance, 0f));
            }
            if (_settingsContentVisual is { } content)
            {
                content.StopAnimation("Opacity");
                content.Opacity = 0f;
            }
        }

        /// <summary>点击卡片以外的阅读区：收起卡片。</summary>
        private void SettingsDismiss_Tapped(object sender, TappedRoutedEventArgs e)
            => CloseSettingsCard();

        private void AutoHideChrome_Toggled(object sender, RoutedEventArgs e)
        {
            // 页面初始化期间会程序化赋值一次，此时 _source 尚未就绪，跳过
            if (_source == null) return;
            ReaderSettings.Current.AutoHideChrome = AutoHideToggle.IsOn;
            ApplyChromeMode();
        }

        private void IdleHideBottomBar_Toggled(object sender, RoutedEventArgs e)
        {
            // 页面初始化期间会程序化赋值一次，此时 _source 尚未就绪，跳过
            if (_source == null) return;
            ReaderSettings.Current.HideBottomBarWhenIdle = BottomIdleToggle.IsOn;
            ApplyChromeMode();
        }

        #endregion

        #region 分页引擎

        private static Windows.UI.Color Hex(string s)
        {
            s = s.TrimStart('#');
            return Windows.UI.Color.FromArgb(
                Convert.ToByte(s[..2], 16), Convert.ToByte(s[2..4], 16),
                Convert.ToByte(s[4..6], 16), Convert.ToByte(s[6..8], 16));
        }

        /// <summary>取消上一轮分页并重建取消令牌（旧令牌先 Cancel 再 Dispose）。</summary>
        private void RenewPaginateCts()
        {
            // 先换再取消（与 RenewDecodeCts 一致）：离页流程可能已经取消/释放过旧 CTS，
            // 而遗留的后台任务仍持有它的 token——提前 Dispose 后再 Cancel 会抛
            // ObjectDisposedException（在 async void 路径上等于崩溃）。旧实例交给 GC。
            var old = _paginateCts;
            _paginateCts = new CancellationTokenSource();
            try { old.Cancel(); } catch (ObjectDisposedException) { }
        }

        private void RenewDecodeCts()
        {
            // 先换再取消：新批次拿到新 token，旧批次被取消后自行退出。
            // 这里刻意不 Dispose 旧的 CTS——后台解压任务仍持有它的 token，
            // 提前 Dispose 会让后续的取消回调注册抛 ObjectDisposedException。
            // CancellationTokenSource 未使用定时器，交由 GC 回收即可。
            var old = _decodeCts;
            _decodeCts = new CancellationTokenSource();
            old.Cancel();
        }

        /// <summary>插图按需解码窗口：当前页前后各解多少页。</summary>
        private const int DecodeWindowPages = 1;

        /// <summary>
        /// 建立「待解码插图下标 → 全部出现页码」映射，供按需解码筛选。
        /// 建页时的段→页码记账（<see cref="_pendingImageToPage"/>，纯数据层）与
        /// 沿视觉树上溯承载栏（RTB/Overflow）的页码取并集：同一张图在章内可能
        /// 出现在多页（问答框头像、题花等），任一处进入解码窗口即解码整组。
        /// 仍定位不到的记为空列表，按「总是需要解」处理，避免出现永久空白的插图。
        /// </summary>
        private void PreparePendingDecoding(ChapterContent? content)
        {
            var previous = _currentContent;
            // 同一份解析结果重算映射（流式排版结束后补全页码）时沿用已解码标记，
            // 否则已经解好的图会被重新纳入下一批，白解一遍。
            var previousDecoded =
                previous != null && ReferenceEquals(previous, content) &&
                _pendingDecoded != null && _pendingDecoded.Length == content.PendingImages.Count
                    ? _pendingDecoded : null;
            // 失败计数同样沿用：映射重建若把它清零，坏图又能无限重试一轮
            var previousAttempts =
                previous != null && ReferenceEquals(previous, content) &&
                _pendingAttempts != null && _pendingAttempts.Length == content.PendingImages.Count
                    ? _pendingAttempts : null;
            _currentContent = content;
            // 注释表与内容同生命周期：换章/重排时同步更新，点击 [1] 时不会
            // 误用上一章的注释文本。
            _chapterNotes = content?.Footnotes ?? new Dictionary<string, string>(StringComparer.Ordinal);
            _chapterNotesIndex = content == null ? -1 : _chapterIndex;
            if (content == null)
            {
                _pendingPagesOf = null;
                _pendingDecoded = null;
                _pendingAttempts = null;
                return;
            }
            var items = content.PendingImages;
            _pendingPagesOf = new List<int>[items.Count];
            _pendingDecoded = previousDecoded ?? new bool[items.Count];
            _pendingAttempts = previousAttempts ?? new int[items.Count];
            // 页容器 → 页码：段记账与栏上溯都落空时（表格内嵌 RTB、行内小图等）用它兜底。
            // 页容器始终挂在 PageStage 上，上溯链一定能到它，比只认「已登记的栏」更稳。
            Dictionary<FrameworkElement, int>? pageIndexOf = null;
            if (_pages.Count > 0)
            {
                pageIndexOf = new Dictionary<FrameworkElement, int>(_pages.Count);
                for (int p = 0; p < _pages.Count; p++) pageIndexOf[_pages[p]] = p;
            }
            for (int i = 0; i < items.Count; i++)
            {
                // 同一 key（同 src）在章内可能出现在多个页面：逐个目标记页码，
                // 任一处进入解码窗口即解码整组（解码结果由组内所有 Image 共享）
                var pages = new List<int>();
                foreach (var img in items[i].Targets)
                {
                    // 首选：建页时按段直接记账的页码（无视觉树/布局时序依赖）；
                    // 段可能跨多页，记账给的是段首页码，长段末尾的图会偏早。
                    if (_pendingImageToPage != null &&
                        _pendingImageToPage.TryGetValue(img, out var bp) &&
                        !pages.Contains(bp))
                        pages.Add(bp);
                    // 兜底同时并记：沿视觉树上溯到承载栏，得到图片实际所在页。
                    // 两者取并集，任一处进入解码窗口即可（长段/重复出现的图不漏解）。
                    var host = FindColumnHost(img);
                    if (host != null && _columnToPage.TryGetValue(host, out var p))
                    {
                        if (!pages.Contains(p)) pages.Add(p);
                    }
                    else if (pageIndexOf != null &&
                             FindPageOfElement(img, pageIndexOf) is { } page &&
                             !pages.Contains(page))
                    {
                        // 栏未登记（嵌套栏/行内元素）时退一步：直接取承载它的书页
                        pages.Add(page);
                    }
                }
                _pendingPagesOf[i] = pages;
            }
            int unmapped = 0;
            foreach (var pages in _pendingPagesOf) if (pages.Count == 0) unmapped++;
            // 全部落空说明视觉树上溯整体失败：按需解码会退化成“打开即解码整章”，
            // 这里留下证据，便于定位（正常情况应为 0 或极少数）。
            // 流式排版尚未跑完时，尾部插图本来就没有页码，不计入告警。
            if (unmapped > 0 && _pendingMappingComplete)
                App.Trace($"PreparePendingDecoding: {unmapped}/{items.Count} images not mapped to a page");
        }

        /// <summary>是否有解码批次正在跑（用于合并翻页期间的重复请求）。</summary>
        private bool _decodeBatchRunning;
        /// <summary>连续空批次数（映射未完整时的少量重试计数）。</summary>
        private int _decodeEmptyRounds;
        /// <summary>最近一次请求的目标页（-1 表示无待处理请求）。</summary>
        private int _decodeRequestedPage = -1;
        /// <summary>当前解码批次的取消源（与 <see cref="_decodeCts"/> 联动）：目标页远离时
        /// 由 <see cref="RequestImagesAroundPage"/> 取消本批，让位给新目标。</summary>
        private CancellationTokenSource? _decodeBatchCts;
        /// <summary>当前（分页模式）批次的目标页；滚动模式批次或空闲时为 -1。</summary>
        private int _decodeBatchTargetPage = -1;

        /// <summary>
        /// 请求解码「指定页 ± <see cref="DecodeWindowPages"/> 页」内的插图。
        /// 已有批次在跑时只更新目标页，由该批次结束后自动接管，
        /// 避免快速翻页时叠加出多个并发批次。
        /// </summary>
        private void RequestImagesAroundPage(int page)
        {
            _decodeRequestedPage = page;
            if (_decodeBatchRunning)
            {
                // 目标页已远离正在解的那一批：取消它（已赋值的图由缓存兜住，不白解），
                // 批次结束后按最新目标重跑；否则快翻时时间全花在已经看不见的页上。
                if (_decodeBatchTargetPage >= 0 &&
                    Math.Abs(page - _decodeBatchTargetPage) > DecodeWindowPages)
                {
                    try { _decodeBatchCts?.Cancel(); } catch (ObjectDisposedException) { }
                }
                return;
            }
            if (_left) return;
            _ = RunDecodeLoopAsync();
        }

        /// <summary>把当前页 ±1 内实际挂载的插图登记到真实页码（段级记账只到段首页）。</summary>
        private void RefreshImagePagesInWindow(int target)
        {
            if (_pages.Count == 0) return;
            int from = Math.Max(0, target - 1);
            int to = Math.Min(_pages.Count - 1, target + 1);
            for (int p = from; p <= to; p++)
            {
                if (ReferenceEquals(_pages[p].Tag, ResumePlaceholderTag)) continue;
                MapImagesInPage(_pages[p], p);
            }
        }

        private void MapImagesInPage(DependencyObject element, int pageIndex)
        {
            if (element is Image img)
            {
                _pendingImageToPage ??= new Dictionary<Image, int>();
                _pendingImageToPage[img] = pageIndex;
                return;
            }
            int n = VisualTreeHelper.GetChildrenCount(element);
            for (int i = 0; i < n; i++)
            {
                var child = VisualTreeHelper.GetChild(element, i);
                if (child != null) MapImagesInPage(child, pageIndex);
            }
        }

        /// <summary>
        /// 解码循环：一次只跑一个批次；批次结束后若期间又收到新的翻页请求，
        /// 则用最新目标页再跑一批，直到窗口内没有待解码插图为止。
        /// 单次代价与「一页的插图数」成正比，而非与整章插图数成正比。
        /// </summary>
        private async Task RunDecodeLoopAsync()
        {
            _decodeBatchRunning = true;
            _decodeEmptyRounds = 0;
            try
            {
                while (!_left)
                {
                    var content = _currentContent;
                    var pages = _pendingPagesOf;
                    var decoded = _pendingDecoded;
                    var attempts = _pendingAttempts;
                    if (_source == null || content == null || pages == null || decoded == null) return;

                    int target = _decodeRequestedPage;
                    _decodeRequestedPage = -1;
                    if (target < 0) return;

                    var items = content.PendingImages;
                    // 流式排版会不断解析出新的插图：映射数组必须跟着增长，
                    // 否则新解析出来的图永远不在解码批次里（表现就是“等多久都不显示”）。
                    if (_pendingDecoded == null || decoded.Length < items.Count)
                    {
                        var grown = new bool[items.Count];
                        if (decoded != null) Array.Copy(decoded, grown, decoded.Length);
                        _pendingDecoded = grown;
                        decoded = grown;
                    }
                    if (_pendingAttempts == null || attempts == null || attempts.Length < items.Count)
                    {
                        var grownAttempts = new int[items.Count];
                        if (attempts != null) Array.Copy(attempts, grownAttempts, attempts.Length);
                        _pendingAttempts = grownAttempts;
                        attempts = grownAttempts;
                    }
                    if (pages == null || pages.Length < items.Count)
                    {
                        var grown = new List<int>[items.Count];
                        if (pages != null) Array.Copy(pages, grown, pages.Length);
                        for (int i = 0; i < grown.Length; i++) grown[i] ??= new List<int>();
                        _pendingPagesOf = grown;
                        pages = grown;
                    }
                    // 按需排版时页是陆续建出来的：把“当前页 ±1”里的插图现场登记到真实页码，
                    // 段级记账只记到段首页，长段里的图靠它才能进入解码窗口。
                    RefreshImagePagesInWindow(target);
                    int count = items.Count;
                    var batch = new List<int>();
                    for (int i = 0; i < count; i++)
                    {
                        if (decoded[i]) continue;
                        // 达上限的坏图不再进批次：否则每次翻页都会重新解压+解码+写日志
                        if (attempts != null && i < attempts.Length &&
                            attempts[i] >= MaxDecodeAttempts)
                            continue;
                        var list = pages[i] ??= new List<int>();
                        // 空列表且映射已完整：说明视觉树定位失败，按“总是需要解”兜底；
                        // 映射还没完整时先不解，等排版流把那一页排出来。
                        bool need = list.Count == 0 && _pendingMappingComplete;
                        for (int k = 0; k < list.Count && !need; k++)
                            if (Math.Abs(list[k] - target) <= DecodeWindowPages) need = true;
                        // 段→页记账随建页实时增长（_pendingPagesOf 只在首屏/整章排完时
                        // 重建）：直接查它，流式排版刚补出来的页上的插图也能立刻解码，
                        // 不必等整章排完再回头补。
                        if (!need && _pendingImageToPage != null)
                        {
                            foreach (var img in items[i].Targets)
                            {
                                if (_pendingImageToPage.TryGetValue(img, out var fresh) &&
                                    Math.Abs(fresh - target) <= DecodeWindowPages)
                                {
                                    need = true;
                                    break;
                                }
                            }
                        }
                        if (need) batch.Add(i);
                    }
                    if (batch.Count == 0)
                    {
                        // 页码映射尚未完整时，可能刚刚接上页、可视化还没完成：
                        // 稍等重试几轮，避免“图已解析但一直不进入解码批次”。
                        bool hasUndecoded = false;
                        for (int i = 0; i < decoded.Length && i < items.Count; i++)
                            if (!decoded[i]) { hasUndecoded = true; break; }
                        if (!_pendingMappingComplete && hasUndecoded && ++_decodeEmptyRounds <= 3)
                        {
                            if (_decodeRequestedPage < 0) _decodeRequestedPage = target;
                            await Task.Delay(120);
                            continue;
                        }
                        return;
                    }
                    _decodeEmptyRounds = 0;

                    // 距当前页近的先解：快翻时眼前这一页先浮出来，而不是按文档顺序排队
                    int DistanceOf(int index)
                    {
                        int best = int.MaxValue;
                        var list = pages[index];
                        for (int k = 0; k < list.Count; k++)
                        {
                            int d = Math.Abs(list[k] - target);
                            if (d < best) best = d;
                        }
                        return best;
                    }
                    batch.Sort((a, b) => DistanceOf(a).CompareTo(DistanceOf(b)));

                    var ct = _decodeCts.Token;
                    // 单批次取消源：父令牌（翻章/离页）联动，另外允许本页类在目标页
                    // 远离时把它取消掉，立刻改用新目标重跑
                    using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    _decodeBatchCts = batchCts;
                    _decodeBatchTargetPage = target;
                    try
                    {
                        await _source.DecodePendingRangeAsync(content, batch, batchCts.Token)
                            .ConfigureAwait(true);
                    }
                    catch (OperationCanceledException)
                    {
                        // 已解好的项照常记账，未解的留给下一批；父令牌取消（翻章/离页）
                        // 才真正退出，否则是目标页变了，继续按最新目标重算批次。
                        // 取消批次里没轮到的图不计失败次数（否则快翻几次就被当成坏图）。
                        if (ReferenceEquals(_pendingDecoded, decoded))
                            MarkDecodedSuccess(content, batch, decoded, attempts, countFailures: false);
                        if (ct.IsCancellationRequested) return;
                        continue;
                    }
                    catch (Exception ex)
                    {
                        // 解码失败绝不能标记完成：否则这批图永远不会再进入解码批次，
                        // 插图永久空白且不会重试
                        App.Trace($"decode pending images failed: {ex.Message}");
                        return;
                    }
                    finally
                    {
                        _decodeBatchCts = null;
                        _decodeBatchTargetPage = -1;
                    }
                    if (ct.IsCancellationRequested) return;

                    // 仅当期间没有被新一轮分页替换时才标记完成；书源层对单张失败是
                    // 静默跳过（不抛异常），因此按「目标元素是否真的拿到了位图源」判定，
                    // 否则一次临时失败就会让这张图在本章内永久空白。
                    if (ReferenceEquals(_pendingDecoded, decoded))
                        MarkDecodedSuccess(content, batch, decoded, attempts, countFailures: true);
                }
            }
            finally
            {
                _decodeBatchRunning = false;
                // 与滚动模式解码循环同构：本批次运行期间收到的请求不能在标志复位后
                // 无人处理（否则首屏插图停留在占位图，直到再次翻页/滚动）。
                // 分页→滚动切换的竞态：本批被父令牌取消时滚动分支已记下
                // _scrollDecodeRequested，但滚动循环当时因本批在跑没有启动，这里代为接管。
                if (_scrollDecodeRequested && IsScrollMode && !_left)
                    _ = RunScrollDecodeLoopAsync();
                // 仅在解码目标仍然有效时接管，避免被新一轮分页清空后空转递归。
                else if (_decodeRequestedPage >= 0 && !_left &&
                    _pendingPagesOf is not null && _currentContent is not null)
                    _ = RunDecodeLoopAsync();
            }
        }

        /// <summary>
        /// 只把「全部目标 Image 都真正拿到了位图源」的项标记为已解码。
        /// 书源层对单张读/解码失败是静默跳过（不计入完成、也不抛异常），
        /// 只按批次是否返回就记账，会把失败项也标记成完成——那张图在本章内
        /// 再也不会进入解码批次，表现为永久空白。
        /// </summary>
        private static void MarkDecodedSuccess(ChapterContent content, List<int> batch, bool[] decoded,
            int[]? attempts, bool countFailures)
        {
            var items = content.PendingImages;
            foreach (var i in batch)
            {
                if ((uint)i >= (uint)items.Count) continue;
                bool ok = true;
                foreach (var img in items[i].Targets)
                {
                    if (img.Source == null) { ok = false; break; }
                }
                if (ok)
                {
                    decoded[i] = true;
                }
                else if (countFailures && attempts != null && (uint)i < (uint)attempts.Length)
                {
                    // 失败计数：达到 MaxDecodeAttempts 后该图本章内不再进批次。
                    // 否则损坏条目会让每次翻页都重新解压+解码一遍并刷 trace.log。
                    // 批次被取消（快速翻页让位）时不计失败：那些图根本没轮到解码，
                    // 计进去会让正常图在几次快翻后被误判成坏图、永久空白。
                    attempts[i]++;
                }
            }
        }

        // —— 排版加载层：延迟 80ms 才出现，短章节秒排完时用户完全看不到，
        //    长注音章节则持续转圈；解析/分页每 ~40ms 泵一次帧，转圈不冻结 ——
        //    原为 200ms，等于首屏前 200ms 毫无反馈（“白屏”感的主要来源之一）
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _loadingTimer;
        private const int LoadingShowDelayMs = 80;

        private void BeginLoadingIndicator()
        {
            // 转圈已在显示（如“打开书源→分页”连续两个阶段）：保持显示，不重启计时，
            // 避免长加载途中闪烁或被重新延迟
            if (LoadingLayer.Visibility == Visibility.Visible) return;
            _loadingTimer ??= DispatcherQueue.CreateTimer();
            _loadingTimer.Interval = TimeSpan.FromMilliseconds(LoadingShowDelayMs);
            _loadingTimer.Tick -= LoadingTimer_Tick;
            _loadingTimer.Tick += LoadingTimer_Tick;
            _loadingTimer.Stop();
            _loadingTimer.Start();
        }

        private void LoadingTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            sender.Stop();
            // 到点仍在加载才显示：启动转圈
            LoadingRing.IsActive = true;
            LoadingLayer.Visibility = Visibility.Visible;
            App.Trace("LoadingIndicator shown");
        }

        private void EndLoadingIndicator()
        {
            _loadingTimer?.Stop();
            LoadingLayer.Visibility = Visibility.Collapsed;
            LoadingRing.IsActive = false;
        }

        /// <summary>
        /// 对指定章节进行分页排版。旧内容保留到新页就绪后一次性替换（章节切换无空白闪烁），
        /// 全程不显示“排版中”遮罩。
        /// </summary>
        /// <param name="anchor">目录锚点（# 片段），分页挂树后跳到锚点所在页。</param>
        /// <param name="allowPartialParse">允许首屏只解析前一小批块（随后整章补齐）。
        /// 后台整章重排时传 false，避免再次走快速路径。</param>
        private async Task PaginateAsync(int chapter, int targetPage, string? anchor = null,
            double? preserveFraction = null, bool allowPartialParse = true, int prefixNodes = 0,
            bool forceFullLayout = false, BacklinkRevealState? reveal = null)
        {
            if (_left || _source == null) return;
            // 新一轮分页若不是本次回链延迟显示专用轮次，先结束仍在等待的回链显示，
            // 避免旧回调把已废弃的页面树显示出来。
            if (reveal == null)
                AbortBacklinkReveal();
            else if (!ReferenceEquals(_backlinkReveal, reveal))
                reveal = null;
            // 排版失败时用于回滚：此刻屏幕仍是旧章内容，绝不能让 _chapterIndex
            // 停留在新章（否则一次异常会让“下一页”直接跳过一整章）。
            int chapterBeforeLayout = _chapterIndex;
            int pageBeforeLayout = _currentPage;
            RenewPaginateCts();
            var ct = _paginateCts.Token;
            // 换章/重排：关闭注释弹窗并作废旧章注释，防止点击落到上一章的文本
            HideNoteFlyout();
            // 笔记编辑卡也一样：先把未保存的正文提交，再收起浮出。
            // 否则卡片会浮在新章内容上，继续输入时引用的还是旧章的区间。
            CloseTextNoteCard();
            _chapterNotes = new Dictionary<string, string>(StringComparer.Ordinal);
            _chapterNotesIndex = -1;
            // 新一轮分页：上一轮的后台排版任务作废（ct 已取消），
            // 同时复位流式状态，避免旧轮的页数/完成回调串到本章。
            _layoutGeneration++;
            // 章内比例精修只对「显式要求保持阅读位置」的调用有效
            //（改字号 / 切阅读模式 / 拖进度条）；切章、目录跳转一律作废，
            // 否则旧章的比例会被套用到新章，造成莫名其妙的跳页。
            _pendingLayoutFraction = preserveFraction;
            _layoutFractionTurned = false;
            _layoutStreaming = false;
            _layoutStreamFailed = false;
            _layoutTruncationNotified = false;
            _layoutCompletionTask = null;
            // 唤醒上一轮可能暂停等待的后台排版，让它看到代次变化后退出
            _layoutDemand?.TrySetResult(false);
            _layoutDemand = null;
            // 保持阅读比例（拖动进度条 / 打开时按比例恢复）需要全章页数才能精确落位，
            // 本轮直接排完整章；普通翻章/打开走按需生产，不再后台排完。
            // forceFullLayout：整章重建改走"首屏快出 + 后台流式排完"，后台据此不中途暂停。
            _layoutDemandAll = preserveFraction != null || forceFullLayout;
            // 上一轮的锚点直达占位页作废：新分页会重新决定是否使用锚点直达
            _resumePlaceholderCount = 0;
            _pageAnchorCapturedPage = -1;
            SignalLayoutPageAvailable();
            _pendingMappingComplete = true;
            // 新一轮分页：作废上一轮的待解码列表（其中的 Image 元素即将被丢弃重建）
            RenewDecodeCts();
            _currentContent = null;
            _pendingPagesOf = null;
            _pendingDecoded = null;
            _pendingAttempts = null;
            _pendingImageToPage = null;
            _scrollDecodeRequested = false;
            _scrollImageOffsets = null;
            // 旧章遗留的待处理解码目标页一并作废（页码是章内坐标，跨章无意义）；
            // 批次级取消源随父令牌一起作废，这里只清掉目标页与引用
            _decodeRequestedPage = -1;
            _decodeBatchTargetPage = -1;
            // 上一轮（滚动模式）遗留的解码提示立即收起：翻章/切模式后不应残留
            ImageDecodeHint.Visibility = Visibility.Collapsed;

            // 启动加载指示器（延迟 LoadingShowDelayMs=80ms 显现；本轮被新一轮分页取代时由其重新计时）
            BeginLoadingIndicator();

            _isPaginating = true;
            // 排版期间发生的设置更改是否需要在本轮结束后补排（声明在 try 外，
            // 供 finally 复位 _isPaginating 之后执行）
            bool pendingRepaginate = false;
            try
            {
            // 等待阅读区拿到“已稳定”的可用尺寸：标题栏折叠/导航过渡会引起一两次布局变化，
            // 必须等连续两帧尺寸一致后再排版，否则会按中间高度排一版再重排（闪一下）。
            // 不显示加载遮罩：等待期间透出云母背景，完成后内容一次性出现。
            double pw = -1, ph = -1; int stableCount = 0;
            for (int i = 0; i < 40 && !ct.IsCancellationRequested; i++)
            {
                // 等待始终可见的阅读区容器（而非 PageStage：滚动模式下 PageStage 折叠，
                // 折叠元素不会触发 LayoutUpdated，改用承载两者的 ReaderGrid 才能稳定等到尺寸）
                await WaitLayoutAsync(ReaderGrid);
                var w = ReaderGrid.ActualWidth;
                var h = ReaderGrid.ActualHeight;
                // 只要求尺寸为正且连续两帧一致：旧条件 w>=400 && h>=500 在
                // 小窗口（<400×500）下永远不会满足，只能跑满 40 轮白等约 0.5 秒。
                if (w > 0 && h > 0 &&
                    Math.Abs(w - pw) < 0.5 && Math.Abs(h - ph) < 0.5 && ++stableCount >= 1)
                    break;
                stableCount = 0; pw = w; ph = h;
            }

            // 被更新的一轮分页取代时必须立刻退出，
            // 否则两轮分页会并发清空/填充同一个 PageStage
            if (ct.IsCancellationRequested) return;

            // 注意：此处不立即清空 PageStage——旧章节内容保留显示，直到新页全部
            // 在离屏构建完成后再一次性替换，避免章节切换时的空白与闪烁。
            // 换章前记录旧章最后停留页的锚点：往回进入这一章时直达该页
            if (chapter != _chapterIndex && _firstPaginationDone &&
                _book.LastChapterIndex == _chapterIndex &&
                _book.LastPageAnchorPage == _currentPage &&
                !string.IsNullOrEmpty(_book.LastPageTextAnchor))
            {
                _chapterEndAnchors[_chapterIndex] = (_currentPage, _book.LastPageTextAnchor);
                SyncChapterEndAnchorsToBook();
            }
            _pages.Clear();
            _chapterIndex = chapter;
            // 换了章：上一章“裁剪基数”的引用不再需要，及时放掉（它握着整章块树）
            if (_markTrimmedChapter != chapter)
            {
                _markTrimmedBlocks = null;
                _markTrimmedBias = 0;
                _markTrimmedChapter = -1;
            }
            // 旧章节的文本选区随旧排版对象一起失效，重置屏蔽状态
            _hasTextSelection = false;

            var settings = ReaderSettings.Current;
            var (_, fg) = settings.GetThemeColors();
            var fgBrush = new SolidColorBrush(Hex(fg));
            // 阅读区必须用 Transparent（不能是 null），否则无法命中测试、点击翻页失效。
            // 背景始终透明，透出窗口 Mica（随全局明暗变化），与书库等其他界面完全一致。
            PageStage.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            // 书页卡片区域：由四边边距设置直接决定相对阅读区的位置与大小。
            // 用始终可见的 ReaderGrid 取尺寸：滚动模式下 PageStage 处于折叠态，
            // 其 ActualWidth/Height 为 0，会导致卡片尺寸被钳到下限（320×240）。
            // 几何计算抽到 ComputePaginationLayout：分页、滚动、首屏兜底等入口共用
            // 同一套公式与几何键，保证各处按同一几何排版。
            var layout = ComputePaginationLayout(settings, ReaderGrid.ActualWidth,
                ReaderGrid.ActualHeight, _book.ContentHash);
            // 几何键随按页检查点一起写进书库进度：同一个键才认已保存的页锚点。
            var cardX = settings.MarginLeft;
            var cardY = settings.MarginTop;
            var cardW = layout.CardWidth;
            var cardH = layout.CardHeight;
            int columnsPerPage = layout.ColumnsPerPage;
            var colGap = columnsPerPage == 2 ? settings.ColumnGap : 0;
            var colW = layout.ColumnWidth;
            var colH = layout.ColumnHeight;
            _currentLayoutKey = layout.Key;
            // 按页检查点表按“章 + 排版几何”组织：换章或几何变化后旧检查点全部作废。
            // 同一章同一几何下从书库进度里恢复已保存的检查点，往回翻也能直达。
            if (_pageAnchorsChapter != chapter ||
                !string.Equals(_pageAnchorsLayoutKey, layout.Key, StringComparison.Ordinal))
            {
                bool changedLayout = !string.Equals(_pageAnchorsLayoutKey, layout.Key,
                    StringComparison.Ordinal);
                // 同一会话内切换章节：把上一章的检查点存起来，回来时还能用
                if (_pageAnchorsChapter >= 0 && _pageAnchorsChapter != chapter &&
                    _pageAnchors.Count > 0)
                {
                    _anchorsByChapter[_pageAnchorsChapter] = _pageAnchors;
                    SyncAllChapterAnchorsToBook();
                }
                if (changedLayout) _anchorsByChapter.Clear();
                // 从书库进度恢复全书按页索引（同一排版几何下才有效）
                if (!changedLayout && _anchorsByChapter.Count == 0 &&
                    string.Equals(_book.ChapterPageAnchorsLayoutKey, layout.Key,
                        StringComparison.Ordinal))
                {
                    foreach (var a in _book.ChapterPageAnchors)
                    {
                        if (a.Page < 0 || string.IsNullOrEmpty(a.Text)) continue;
                        if (!_anchorsByChapter.TryGetValue(a.Chapter, out var map))
                        {
                            map = new Dictionary<int, string>();
                            _anchorsByChapter[a.Chapter] = map;
                        }
                        map[a.Page] = a.Text;
                    }
                }
                _pageAnchorsChapter = chapter;
                _pageAnchorsLayoutKey = layout.Key;
                if (_anchorsByChapter.TryGetValue(chapter, out var cached) && !changedLayout)
                {
                    _pageAnchors = cached;
                }
                else
                {
                    _pageAnchors = new Dictionary<int, string>();
                    if (_book.LastPageAnchorsChapter == chapter &&
                        string.Equals(_book.LastPageAnchorsLayoutKey, layout.Key,
                            StringComparison.Ordinal))
                    {
                        foreach (var kv in _book.LastPageAnchors)
                            if (kv.Key >= 0 && !string.IsNullOrEmpty(kv.Value))
                                _pageAnchors[kv.Key] = kv.Value;
                    }
                }
            }
            _book.LastPageAnchors = _pageAnchors;
            _book.LastPageAnchorsChapter = _pageAnchorsChapter;
            _book.LastPageAnchorsLayoutKey = _pageAnchorsLayoutKey;
            // 各章最后停留页的锚点按排版几何缓存/恢复：往回进上一章时直达该页
            if (!string.Equals(_chapterEndAnchorsLayoutKey, layout.Key, StringComparison.Ordinal))
            {
                _chapterEndAnchors.Clear();
                _chapterEndAnchorsLayoutKey = layout.Key;
                if (string.Equals(_book.ChapterEndAnchorsLayoutKey, layout.Key,
                        StringComparison.Ordinal))
                {
                    foreach (var a in _book.ChapterEndAnchors)
                        if (a.Page >= 0 && !string.IsNullOrEmpty(a.Text))
                            _chapterEndAnchors[a.Chapter] = (a.Page, a.Text);
                }
            }
            // 目录页码改由与排版无关的估算表提供（在书源打开时异步载入），
            // 不再按 layoutKey 读取逐章实测索引——避免改版式后全书重测卡顿。

            ChapterContent? content = null;
            List<Microsoft.UI.Xaml.Documents.Block> blocks;
            Dictionary<string, FrameworkElement> anchors;
            // 本次排版起点（章内页索引）与“是否从起点之前裁掉了正文”：
            // 需要在 try 外保留，供后面把被跳过的目录锚点登记到起点之前。
            int resumeBasePage = targetPage;
            bool resumeByAnchor = false;
            List<string> trimmedAnchorIds = new();
            try
            {
                // 每次分页都向书源取“全新”的 Block/Inline 可视对象：
                // WinUI 元素不能重复挂到多个 RichTextBlock（否则空白）。
                // 书源层已缓存 XHTML/CSS 原文与解码后的位图源，这里只做轻量解析，速度很快。
                var dpiScale = XamlRoot?.RasterizationScale ?? 1.0;
                // 首屏快速路径：分页模式优先取「段落级流式」内容——只解析首屏需要的
                // 一小批顶层块，其余段落由排版流按需续解；滚动模式仍需整章内容一次排完。
                // 目标页靠后 / 目录锚点 / 保持比例的调用同样受益：不再为了首屏预先
                // 把整章 1000+ 段落物化成 UI 对象，解析耗时随阅读进度摊开。
                int initialNodes = allowPartialParse
                    ? (prefixNodes > 0 ? prefixNodes : FirstScreenTopLevelNodes)
                    : int.MaxValue;
                // 重开书籍直达当前页的候选判断要在取内容之前完成：
                // 解析阶段就能按锚点文本跳过锚点之前的节点，不再物化上千个段落。
                // 两个来源：①打开书籍时的“上次阅读页”锚点；②本章按页检查点
                //（往回翻到读过的页时直接排那一页，不再从章首重排）。
                string? storedAnchor = _pageAnchors.TryGetValue(targetPage, out var stored)
                    ? stored : null;
                resumeBasePage = targetPage;
                // 排版几何刚变过：优先用“排版前的当前页正文”作为起点。
                // 页码按目标页占位，正文位置保持不变；页数/目录页码由后台补测更新。
                string? layoutChangeAnchor = _pendingLayoutAnchor;
                _pendingLayoutAnchor = null;
                if (!settings.ScrollMode && !string.IsNullOrEmpty(layoutChangeAnchor) &&
                    preserveFraction == null && string.IsNullOrEmpty(anchor) && targetPage > 0)
                {
                    storedAnchor = layoutChangeAnchor;
                    resumeBasePage = targetPage;
                }
                bool openResume = !settings.ScrollMode && !_resumeAnchorTried &&
                    allowPartialParse && preserveFraction == null && string.IsNullOrEmpty(anchor) &&
                    targetPage > 0 && targetPage == _book.LastPageIndex &&
                    _book.LastPageAnchorPage == targetPage &&
                    chapter == _book.LastChapterIndex &&
                    !string.IsNullOrEmpty(_book.LastPageTextAnchor) &&
                    string.Equals(_book.LastPageLayoutKey, layout.Key, StringComparison.Ordinal);
                // 目标页已有精确锚点（自身的检查点，或排版变更/回翻章末设置的
                // _pendingLayoutAnchor）时必须从该点续排，绝不能被更早页的检查点覆盖：
                // 从更早页重排会重建中间页的索引，一旦测量有差异就会多出一页、
                // 落位漂到倒数第二页——正是回翻排版漂移的触发条件。
                // openResume 依赖 _book.LastPageTextAnchor 直达上次退出位置，同样不能覆盖。
                // 只有目标页确实没有检查点时，才退而从更早的检查点开始：一次多排几页，
                // 读者连续往回翻时这些页已在内存里，不会再逐页重排。
                if (!openResume && string.IsNullOrEmpty(storedAnchor))
                    ResumeNearbyEarlierAnchor(targetPage, ref storedAnchor, ref resumeBasePage);
                if (!openResume && string.IsNullOrEmpty(storedAnchor) && targetPage > 1)
                {
                    int best = -1;
                    foreach (var kv in _pageAnchors)
                    {
                        if (kv.Key <= 0 || kv.Key >= targetPage || kv.Key <= best) continue;
                        if (!string.IsNullOrEmpty(kv.Value)) best = kv.Key;
                    }
                    if (best > 0)
                    {
                        storedAnchor = _pageAnchors[best];
                        resumeBasePage = best;
                    }
                }
                bool checkpointResume = !settings.ScrollMode && allowPartialParse &&
                    preserveFraction == null && string.IsNullOrEmpty(anchor) &&
                    targetPage > 0 && !string.IsNullOrEmpty(storedAnchor);
                bool resumeCandidate = openResume || checkpointResume;
                string? seekText = storedAnchor ??
                    (openResume ? _book.LastPageTextAnchor : null);
                if (settings.ScrollMode)
                {
                    content = await _source.GetChapterBlocksAsync(chapter, colW, colH, dpiScale,
                        double.PositiveInfinity, ct, int.MaxValue);
                }
                else
                {
                    content = await _source.GetChapterBlocksStreamingAsync(chapter, colW, colH,
                        dpiScale, colH, ct, initialNodes, seekText);
                }
                // 纯导航 spine 条目（Calibre/Kindle 转制出来的 landmarks 页等）没有任何
                // 可读正文：其它阅读器不会把它翻成一页。这里按翻页方向落到相邻章节，
                // 不再为它单独排一张「本章节为空」的空白页。
                // 方向用本轮分页前的章节判定：往后翻继续向后，回翻则回到上一章末页。
                if (content is { NavigationOnly: true } && !ct.IsCancellationRequested)
                {
                    bool backward = chapter < chapterBeforeLayout;
                    int navTarget = backward ? chapter - 1 : chapter + 1;
                    if (navTarget >= 0 && navTarget < _source.ChapterCount)
                    {
                        App.Trace($"PaginateAsync skip navigation-only chapter {chapter} " +
                                  $"→ {navTarget} ({(backward ? "backward" : "forward")})");
                        if (backward)
                            await GoToChapterEndAsync(navTarget);
                        else
                            await PaginateAsync(navTarget, 0);
                        return;
                    }
                }
                // —— 重开书籍的正文锚点直达 ——
                // 上次退出时记录了“当前页起始的正文片段”。若排版几何完全一致，就在章节
                // 正文里找到该片段，从那里开始排版：当前页立即出现，之前/之后的内容
                // 分别按需重建，不再从章首顺序排到目标页。
                if (resumeCandidate)
                {
                    if (openResume) _resumeAnchorTried = true;
                    var hit = FindAnchorInBlocks(content.Blocks, seekText!, 0);
                    while (hit == null && !content.IsComplete && content.ParseMoreAsync != null &&
                           !ct.IsCancellationRequested)
                    {
                        int before = content.Blocks.Count;
                        await content.ParseMoreAsync(ct);
                        if (ct.IsCancellationRequested) return;
                        if (content.Blocks.Count == before) break;
                        hit = FindAnchorInBlocks(content.Blocks, seekText!, Math.Max(0, before - 2));
                    }
                    if (hit == null && seekText != null && !ct.IsCancellationRequested)
                    {
                        // 解析侧跳过头（文本匹配误命中或跨节点边界）：重新取完整内容再定位，
                        // 宁可慢也不能从错误的位置开始排版。
                        App.Trace($"resume seek missed, refetch full chapter {chapter}");
                        content = await _source.GetChapterBlocksStreamingAsync(chapter, colW, colH,
                            dpiScale, colH, ct, initialNodes);
                        hit = FindAnchorInBlocks(content.Blocks, seekText, 0);
                        while (hit == null && !content.IsComplete && content.ParseMoreAsync != null &&
                               !ct.IsCancellationRequested)
                        {
                            int before = content.Blocks.Count;
                            await content.ParseMoreAsync(ct);
                            if (ct.IsCancellationRequested) return;
                            if (content.Blocks.Count == before) break;
                            hit = FindAnchorInBlocks(content.Blocks, seekText, Math.Max(0, before - 2));
                        }
                    }
                    if (hit is { } h && !ct.IsCancellationRequested)
                    {
                        trimmedAnchorIds = TrimBlocksToAnchor(content.Blocks, h, colW, content.Anchors,
                            out int trimmedTextChars);
                        // 记下「这份列表被裁掉了多少正文字符」：用同一个列表排版时，
                        // 段落偏移要从“整章”口径接续，先前记下的标记才不会整体错位
                        _markTrimmedBlocks = content.Blocks;
                        _markTrimmedBias = trimmedTextChars;
                        _markTrimmedChapter = chapter;
                        resumeByAnchor = true;
                        App.Trace($"resume anchor hit ch={chapter} page={targetPage} " +
                                  $"block={h.BlockIndex} char={h.CharIndex}");
                    }
                    else
                    {
                        // 检查点失效（正文与记录不一致）：删掉它，别在每次翻到这里时重复失败
                        if (!openResume) _pageAnchors.Remove(targetPage);
                        App.Trace($"resume anchor miss ch={chapter} page={targetPage}");
                    }
                }
                // 就地规整：流式内容后续还会追加块，必须与首次内容使用同一份列表，
                // 排版流才能看到续解出来的新段落（图片段落会被拆成独立块）。
                NormalizeImageBlocksInPlace(content.Blocks, 0, colW, settings.FontSize * 0.5);
                blocks = content.Blocks;
                anchors = content.Anchors;
                if (resumeByAnchor && targetPage > 0)
                {
                    // 目标页之前的页保留绝对页码：放空占位页（不参与排版、不可见）。
                    // 从更早检查点开始时，检查点之前的页才放占位，中间页会真实排出来。
                    int placeholderCount = openResume ? targetPage : Math.Max(0, resumeBasePage);
                    for (int i = 0; i < placeholderCount; i++)
                    {
                        var placeholder = MakePage(cardW, cardH, cardX, cardY);
                        placeholder.Tag = ResumePlaceholderTag;
                        _pages.Add(placeholder);
                    }
                    _resumePlaceholderCount = placeholderCount;
                    // 锚点之后的页会按新排版重新产出：旧的页首索引可能对应切段前的
                    // 页边界，留着会让后续「往回翻」落到相邻页。清掉后由后台补录
                    // 按本次排版重新记录（锚点之前的页保持原索引不变）。
                    if (_pageAnchors.Count > 0)
                    {
                        var stale = _pageAnchors.Keys.Where(k => k >= placeholderCount).ToList();
                        foreach (var k in stale) _pageAnchors.Remove(k);
                    }
                }
                // 书签摘要纯文本改为加书签时惰性生成（见 GetChapterPlainTextAsync），
                // 每次分页不再对整章 XHTML 跑两遍去标签正则
                _plainTextChapter = -1;
                App.Trace($"PaginateAsync chapter={chapter} blocks={blocks.Count} " +
                          $"images={content.PendingImages.Count} " +
                          $"col={colW:F0}x{colH:F0} cols={columnsPerPage}");
            }
            catch (Exception ex)
            {
                blocks = new() { new Microsoft.UI.Xaml.Documents.Paragraph
                {
                    Inlines = { new Microsoft.UI.Xaml.Documents.Run { Text = "本章加载失败：" + ex.Message } }
                }};
                anchors = new();
                _chapterPlainText = "";
                _plainTextChapter = -1;
            }
            if (ct.IsCancellationRequested) return;
            _currentAnchors = anchors;
            // 本章自身标题随内容一起就位；被取消的轮次不会走到这里，不会串章
            _chapterHeading = content?.Heading;
            // 本章目录引用到的锚点集合：锚点→页映射只覆盖这些点（正文里的 id 可能成百上千，
            // 逐个上溯视觉树纯属浪费），同时作为“映射是否完整”的判据
            _chapterTocAnchors.Clear();
            foreach (var tocEntry in _source.Toc)
                if (tocEntry.ChapterIndex == chapter && !string.IsNullOrEmpty(tocEntry.Anchor))
                    _chapterTocAnchors.Add(tocEntry.Anchor);
            // 正文链接指名要跳的锚点（脚注、目录页某一行）不在目录里：
            // 单独记住并并入锚点映射，跨章点击才定位得到
            _linkAnchor = string.IsNullOrEmpty(anchor) ? null : anchor;
            // 同步作废旧章的“锚点→页 / 锚点→滚动偏移”映射：新映射分别在书页挂树、
            // 滚动内容布局后重建，空窗期当前位置回退到章首条目，绝不能拿上一章的
            // 锚点坐标参与本章的位置判定（只清 _anchorPageMap 会让滚动模式串章）。
            _anchorPageMap = new Dictionary<string, int>();
            _anchorScrollMap = new Dictionary<string, double>();
            _anchorMapScannedStart = int.MaxValue;
            _anchorMapScannedEnd = int.MinValue;
            _anchorMapScannedPages = -1;
            // 排版起点之前的目录锚点：重开书籍/检查点回退时 seek 跳过、或裁块时随段落
            // 一起被移除的锚点不会有标记元素，永远进不了 _anchorPageMap。若这里不登记，
            // 「第一册」「第一部」这种共用章首页的条目组会整体退化成章首条目，
            // 目录高亮与顶栏章节名都错成大章节。仅在本次确实从章中间开始时登记。
            _anchorPageBeforeStart.Clear();
            _anchorIdsBeforeStart.Clear();
            // 起点之前被跳过的锚点：记下它们在章节正文里的字符位置。该值由解析器
            // 与 TocEstimateService 同口径计算，后续无论锚点映射是否重建都能直接
            // 换算出目录页码，不必再退回「按目录序号均摊」的错误估算。
            if (content?.SkippedAnchorOffsetsBeforeStart != null)
                foreach (var kv in content.SkippedAnchorOffsetsBeforeStart)
                    _anchorCharOffsets[(chapter, kv.Key)] = kv.Value;
            if (resumeByAnchor && targetPage > 0)
            {
                var skippedIds = content?.SkippedAnchorIdsBeforeStart;
                // 正文链接的目标可能不是目录锚点：章末注释的回链指向章首正文里的 id，
                // 直达注释页时它会被 seek 跳过或随裁块移除。只登记目录锚点的话，
                // 点击回链会被误判成坏锚点（`missing in chapter`）而毫无反应。
                if (skippedIds != null)
                    foreach (var id in skippedIds) _anchorIdsBeforeStart.Add(id);
                foreach (var id in trimmedAnchorIds) _anchorIdsBeforeStart.Add(id);
                int basePage = Math.Max(0, resumeBasePage - 1);
                var beforeIds = new List<string>();
                foreach (var tocEntry in _source.Toc)
                {
                    if (tocEntry.ChapterIndex != chapter ||
                        string.IsNullOrEmpty(tocEntry.Anchor) ||
                        !_chapterTocAnchors.Contains(tocEntry.Anchor)) continue;
                    if ((skippedIds != null && skippedIds.Contains(tocEntry.Anchor)) ||
                        trimmedAnchorIds.Contains(tocEntry.Anchor))
                        beforeIds.Add(tocEntry.Anchor);
                }
                int n = beforeIds.Count;
                for (int i = 0; i < n; i++)
                {
                    // 同一页开头的多个条目按目录顺序贴着起点排：最后一条恰在起点前一页，
                    // 更靠前的依次向前，钳到第 0 页。判组时才能选中真正的小章节。
                    _anchorPageBeforeStart[beforeIds[i]] =
                        Math.Max(0, basePage - (n - 1 - i));
                }
                if (n > 0)
                    App.Trace($"resume toc anchors before start: n={n} base={basePage} " +
                              $"skipped={(skippedIds?.Count ?? 0)} trimmed={trimmedAnchorIds.Count}");
            }

            if (settings.ScrollMode)
            {
                // 滚动阅读模式：整章连续排版到单个可滚动容器，不分页、不翻页。
                // 旧章节内容在构建期间持续可见，此处先清空分页容器避免重叠与内存占用。
                _pages.Clear();
                PageStage.Children.Clear();
                _attachedPageStart = int.MaxValue;
                _attachedPageEnd = int.MinValue;
                _attachedPageCount = 0;
                // 滚动模式不再用「栏 → 页」映射；不清的话上一章整棵可视树
                //（连同每栏的 SelectionChanged 闭包）会被这个字典钉住无法回收
                _columnToPage.Clear();
                PageStage.Visibility = Visibility.Collapsed;
                ScrollHost.Visibility = Visibility.Visible;
                await RenderScrollAsync(blocks, anchors, ct, anchor);
                _firstPaginationDone = true;
                _committedChapter = _chapterIndex;
                UpdateStatus();
                SaveProgress();
                // 滚动模式：只解当前视口附近的插图，滚动停下时由
                // ScrollHost_ViewChanged 增量补齐——不再整章一次性解码
                // （图多的章节用户往往看不到底，整章解码纯属浪费，
                // 还会推迟下一章预热、与翻章解码抢资源）。
                if (content != null)
                {
                    _currentContent = content;
                    _pendingDecoded = new bool[content.PendingImages.Count];
                    // 失败计数必须同步换新：滚动循环只在「长度与插图数不一致」时重建
                    // 数组，新旧章插图数恰好相同时会复用旧数组——上一章坏图的计数会让
                    // 新章对应位置的插图一上来就被判成「已达重试上限」而永久空白。
                    _pendingAttempts = new int[content.PendingImages.Count];
                    RequestScrollImagesNearViewport();
                }
            }
            else
            {
                // 分页模式：恢复分页容器显隐（从滚动模式切回时可能处于相反状态）
                PageStage.Visibility = Visibility.Visible;
                ScrollHost.Visibility = Visibility.Collapsed;

            // 手工分段分页：文本块交给 RichTextBlock 溢出链自然按行断栏；
            // 插图是不可拆分的原子行，而溢出链不会因图片行超高就把它挪入下一栏
            // （实测引擎会直接把图片画出栏外裁切）。因此加入每张插图前先用探针
            // 实测当前栏已用高度，剩余空间放不下整图时封栏，从下一（页）栏开头排。
            //
            // 页面级懒加载：排版流只先跑到「目标页 + 1 页缓冲」就停下来立即建页显示，
            // 余下章节交给后台继续流式排版（页数、目录页码随后补齐）。首屏不再等待
            // 整章测量，长注音章节的打开/切章延迟从“排完整章”降到“排完一两页”。
            var segments = new List<LayoutSegment>();
            // 目标页靠后（恢复进度 / 目录锚点 / 上一章）时，首屏需要排到目标页，
            // 逐块整链延展会把打开时间推成 O(n²)。这里按更大批次延展，
            // 只在接近栏底（需要精确孤行判断）时提前延展。
            var streamState = new LayoutStreamState
            {
                PrefixMode = true,
                PrefixBlocksPerExtend = targetPage > 0 ? 16 : 2
            };
            // 供 NextPageCore 在等不到新页时请求「立刻延展一次」（见 ForceExtend）
            _layoutStreamState = streamState;
            var assembly = new PageAssemblyState
            {
                ColumnsPerPage = columnsPerPage,
                CardW = cardW,
                CardH = cardH,
                CardX = cardX,
                CardY = cardY,
                ColGap = colGap
            };
            _columnToPage = new Dictionary<FrameworkElement, int>();
            _columnToSource = new Dictionary<FrameworkElement, RichTextBlock>();
            _pendingImageToPage = new Dictionary<Image, int>();
            // 段落级懒加载：排版流把已解析的块排完、还需要更多内容时，由它按需续解
            Func<CancellationToken, Task<bool>>? fillMore = null;
            if (content is { ParseMoreAsync: { } parseMore })
            {
                var streamingContent = content;
                fillMore = async token =>
                {
                    int before = streamingContent.Blocks.Count;
                    int added = await parseMore(token);
                    if (token.IsCancellationRequested) return false;
                    if (streamingContent.Blocks.Count > before)
                    {
                        // 新段落同样要做图片段拆分，否则续解出来的插图不会按栏避让
                        NormalizeImageBlocksInPlace(streamingContent.Blocks, before, colW,
                            settings.FontSize * 0.5);
                        return true;
                    }
                    // 没有新增内容即视为结束（防御：完成标记异常时也不能空转）
                    return added > 0 && !streamingContent.IsComplete;
                };
            }
            var stream = BuildLayoutSegmentsStreamAsync(
                blocks, colW, colH, columnsPerPage, fgBrush, settings, segments, streamState,
                ct, fillMore);
            var enumerator = stream.GetAsyncEnumerator(ct);
            bool layoutDone = false;
            int layoutGeneration = _layoutGeneration;
            // 是否把枚举器交给后台 FinishChapterLayoutAsync 继续驱动：
            // 只有「首屏已够页且未被取消」才交接；异常/取消/已排完都在 finally 就地释放。
            bool handOff = false;
            try
            {
                // 章末目标页（上一章最后一页）必须整章排完才能确定页码，不能走首屏快路径。
                // 保持比例（preserveFraction）不再要求整章排完：先出首屏，页数排全后
                // 由 ApplyPendingLayoutFraction 按最终页数落位（与改字号同一套精修路径）。
                int desiredPages = targetPage >= int.MaxValue - 2
                    ? int.MaxValue
                    : Math.Max(0, targetPage) + 2;
                while (!layoutDone && _pages.Count < desiredPages)
                {
                    if (ct.IsCancellationRequested || layoutGeneration != _layoutGeneration) return;
                    if (!await enumerator.MoveNextAsync()) { layoutDone = true; break; }
                    // MoveNextAsync 会让出 UI 线程：恢复后必须复核代次，
                    // 否则旧章的栏会写进新章的 _pages 与图片/锚点映射表
                    if (ct.IsCancellationRequested || layoutGeneration != _layoutGeneration) return;
                    if (!enumerator.Current) { layoutDone = true; break; }
                    AssembleNewPages(segments, assembly);
                }
                handOff = !layoutDone && !ct.IsCancellationRequested;
            }
            finally
            {
                // 整章已排完 / 被取消 / 抛出异常 → 就地释放。
                // 原先只判 layoutDone||取消：MoveNextAsync 抛异常时枚举器（连同它
                // 持有的块树）既不 Dispose、也没交给后台任务，整条状态机被遗弃。
                if (!handOff)
                    await enumerator.DisposeAsync();
            }

            // 首屏已够：余下块改回“只在图片/章末延展”的批量模式，避免逐块重排整链
            streamState.PrefixMode = false;
            AssembleNewPages(segments, assembly);
            if (_pages.Count == 0)
                _pages.Add(MakePage(cardW, cardH, cardX, cardY));

            // 前缀解析（首屏只解析前 N 个顶层块）恰好切在「要显示的这一页」中间时，
            // 这一页会按半截内容排版：文字在某一段/某个标题后直接结束，下面整片空白，
            // 等 350ms 后的整章补齐重排才把余下段落补上——观感就是"先空白再闪出来"。
            // 判据：目标页就是最后一页（它后面没有更多页），即内容在解析边界被截断；
            // 解析自然结束（HasMoreTopLevel=false）的短章节不会命中。
            // 处理：按需放大前缀重新解析+重排（24 → 96 → 384 …），一直加到能排满
            // 「目标页 + 1 页」为止；仍不够才退回整章解析。既不会显示半截页，
            // 也不会为一两页的内容把拼音书整章的上万个注音容器全建出来。
            if (layoutDone && allowPartialParse && content?.HasMoreTopLevel == true &&
                !ct.IsCancellationRequested &&
                _pages.Count <= Math.Max(0, targetPage) + 1)
            {
                int nextPrefix = Math.Max(FirstScreenTopLevelNodes, prefixNodes) * 4;
                bool fullParse = nextPrefix > MaxPrefixTopLevelNodes;
                App.Trace($"PaginateAsync prefix cut at page {targetPage} (pages={_pages.Count}) " +
                          $"→ {(fullParse ? "整章" : nextPrefix + " 块")}重排");
                await PaginateAsync(chapter, targetPage, anchor, preserveFraction,
                    allowPartialParse: !fullParse, prefixNodes: fullParse ? 0 : nextPrefix,
                    forceFullLayout: forceFullLayout, reveal: reveal);
                return;
            }

            // 同步排完整章（章末直达等路径）也可能触顶截断：与后台收尾路径同一提示，
            // 由 _layoutTruncationNotified 去重，不会弹两次。
            if (!handOff && layoutDone && !ct.IsCancellationRequested &&
                streamState.Truncated && !_layoutTruncationNotified)
            {
                _ = NotifyLayoutTruncatedAsync();
            }

            // 整章内容已在手：取消可能已排队的「整章补齐重排」。否则 350ms 后
            // 会把刚排好的页整篇拆掉重排一遍，当前页文字会二次跳动。
            if (content?.HasMoreTopLevel != true && _fullRebuildCts != null)
            {
                _fullRebuildCts.Cancel();
                _fullRebuildCts = null;
            }

            App.Trace($"PaginateAsync first pages ready pages={_pages.Count} " +
                      $"segments={segments.Count} streaming={!layoutDone}");

            // 先无条件显示一页（章节开头）：保证任何情况下阅读区都不空白、进度条立即就位。
            // 需要「按章内比例落位」的场景（滚动→分页、改字号保持位置）由
            // ApplyPendingLayoutFraction 在页数排全后精修，首屏不再为此等整章排完。
            int initialPage = Math.Clamp(targetPage, 0, _pages.Count - 1);

            // 首次分页：首页挂上 WinUI 原生 EntranceThemeTransition（上滑 + 淡入），
            // 元素随后的挂树由框架自动播放该过渡。翻章重建的新页不挂过渡，
            // 翻页/翻章不会误播。
            if (!_firstPaginationDone && _pages.Count > 0)
                AttachNativeEntrance(_pages[initialPage]);

            // 新页元数据已备好：普通路径先清掉旧章的页，再由 AttachPageWindow 一次性挂回全部页。
            // 不能只挂当前页 ±1：跨页溢出链一旦在中间断开，章末最后一栏会拿不到文字。
            // 远处页仍以 Opacity=0 隐藏且不接收输入，首屏排版量依旧由渐进式分页控制。
            // 回链延迟显示路径是唯一例外：旧页保持可见，新页全部隐藏挂树，只参与布局测量。
            bool revealActive = reveal != null && ReferenceEquals(_backlinkReveal, reveal);
            if (!revealActive) PageStage.Children.Clear();
            _attachedPageStart = int.MaxValue;
            _attachedPageEnd = int.MinValue;
            _attachedPageCount = 0;
            AttachPageWindow(initialPage, revealMode: revealActive);

            _firstPaginationDone = true;
            // 映射完整前，未记账的插图先不解码（否则整章插图会在首屏一次性解码）；
            // 流式排版结束后会重建映射并解掉当前窗口内的图。
            _pendingMappingComplete = layoutDone;
            PreparePendingDecoding(content);

            // 首屏只排了前一小批块：等首屏稳定后由后台整章解析 + 整章排版补齐，
            // 页数、目录页码、锚点映射随后一并修正。期间用户已可正常阅读首屏。
            // forceFullLayout 的轮次，后台 FinishChapterLayoutAsync 已会流式排完整章
            //（并补齐页数/锚点/目录页码），不能再触发整章重建，否则两套任务互相重排。
            if (content?.HasMoreTopLevel == true && !forceFullLayout)
                ScheduleFullChapterRebuild(chapter);

            // 关键时序：整章还没排完时必须先立起「流式排版」标志，再显示第一页。
            // GoToPage 内部会立刻刷新底栏页码 / 进度条并落盘，此刻 _pages.Count 只是
            // 「首屏已经排出来的页数」（重开书籍按锚点直达时是占位页 + 一两页）。
            // 标志晚一步，它就等于宣告「整章页数已知」，那份残缺页数会被当成整章
            // 分母，进度直接算到章末——「刚打开书籍时进度（条+数字）错、一翻页就
            // 立刻正常」正是这个时间差：翻页后标志已是 true，分母改回估算页数。
            // 前缀解析被截断（HasMoreTopLevel）时页数同样是「未知」：容器包裹章与大 TXT
            // 章没有续解入口，整章补齐前 _pages.Count 只是前缀那几页。漏掉这一条时
            // totalKnown 会被判成 true，分母取残缺页数，进度直接算到章末并落盘。
            if (!layoutDone || content?.HasMoreTopLevel == true) _layoutStreaming = true;
            // 首屏新页已经挂树：看门狗从这一刻起才允许进入兜底判断。
            // 此前仍在解析/首屏排版，提前提交会清掉旧页而新页尚未产出，直接空白。
            if (revealActive && reveal != null) Volatile.Write(ref reveal.PaginationReady, 1);

            // 回链延迟显示阶段绝不调用 GoToPage：它会刷新底栏/进度并把“章首”落盘。
            // 普通路径保持原样；延迟显示只在 CommitBacklinkReveal 里显示最终目标页。
            if (!revealActive) GoToPage(initialPage);
            // 首屏页与锚点位置都已就绪：目录面板若正开着，立即按新数据重算页码。
            // 否则面板会停留在估算表载入时按目录序号均摊的值（「第一部 70 页」），
            // 要等整章排完或重新打开面板才更新。放在 GoToPage 之后，_pages 与
            // _layoutStreaming 都已就位，不会让底栏/进度条短暂读到空页表。
            if (_sidePaneOpen && TocList.Visibility == Visibility.Visible)
                RefreshTocPageNumbers();
            // 记录本次排版实际使用的字号/行距：下次改字号时据此估算新页数，
            // 直接排到估算页显示，不再等整章排完才把读者“跳”过去。
            _lastTypographyFontSize = settings.FontSize;
            _lastTypographyLineSpacing = settings.LineSpacing;
            // 后台为本次已排版的页补录索引：之后任意页都能随机直达
            ScheduleProducedPageAnchorsCapture(ct);

            // 章节短到首屏一次就排完：页数已是最终值，立即按比例精确落位
            if (layoutDone && _pendingLayoutFraction != null)
                ApplyPendingLayoutFraction();

            if (!layoutDone)
            {
                // _layoutStreaming 已在 GoToPage 之前立起：首屏刷新进度时它就必须是 true
                int generation = _layoutGeneration;
                // 带锚点的跳转：先在前几页已生产的页里定位——章首锚点（绝大多数目录条目）
                // 第一页就能命中，立刻落位，完全不需要为它把整章排完。
                if (!string.IsNullOrEmpty(anchor))
                    _ = JumpToAnchorInReadyPagesAsync(anchor, ct);
                _layoutCompletionTask = FinishChapterLayoutAsync(generation);
            }
            else
            {
                // 本章页数立即记入目录：目录页码不再等锚点定位。
                // 首屏只解析了一小批块时页数不是最终值，不能记录——它会污染
                // 目录页码；等后台整章重排完成后再记录。
                if (content?.HasMoreTopLevel != true)
                {
                    RecordChapterTocPages(chapter, _pages.Count);
                    _chapterFinalPageCounts[chapter] = _pages.Count;
                }
                // 挂树布局完成后建立本章“锚点→页”完整映射（目录“当前位置”高亮依赖它，
                // 普通翻章也要建，不能只在锚点跳转时建）；若指定了 anchor，顺带精修到该页。
                // 全程异步不阻塞首页显示，被新一轮分页取消时自行退出。
                if (_pages.Count > 0)
                {
                    var capturedAnchor = anchor;
                    _ = EnsureAnchorMapAndMaybeJumpAsync(capturedAnchor, ct, reveal);
                }
            }

            /// <summary>带锚点跳转的快速路径：按需排版先只产出了前几页，若目标锚点
            /// 就在这些页里就直接落位；几轮都找不到才请求整章排完（远端锚点）。</summary>
            async Task JumpToAnchorInReadyPagesAsync(string anchorName, CancellationToken token)
            {
                try
                {
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        await Task.Delay(30, token);
                        if (_left || token.IsCancellationRequested || IsScrollMode) return;
                        BuildAnchorPageMap();
                        if (_anchorPageMap.TryGetValue(anchorName, out var readyPage))
                        {
                            GoToAnchorPage(reveal, readyPage);
                            return;
                        }
                    }
                    // 前几页里没有：明确请求整章排完，由完成回调统一做精确跳转
                    RequestMoreLayout(all: true);
                }
                catch (OperationCanceledException) { }
            }

            /// <summary>后台把本章剩余块排完：每产出一栏就接进书页；
            /// 完成后补齐页数记录、锚点映射与目录页码。</summary>
            async Task FinishChapterLayoutAsync(int generation)
            {
                // catch 里需要判断“是否已经真的排完并记档”：排完后的收尾异常不应
                // 让下一轮翻页误以为本章内容缺失而重排。
                bool layoutCompleted = false;
                bool layoutRecorded = false;
                try
                {
                    while (!ct.IsCancellationRequested && generation == _layoutGeneration)
                    {
                        // 按需生产：只保持领先当前页 LayoutLookaheadPages 页。读者没翻到
                        // 缓冲区边缘时后台排版主动暂停，不再把整章排完（打开大章节后
                        // 约 1 秒的后台长任务消失），翻页/锚点/比例落位会重新唤醒。
                        if (!_layoutDemandAll &&
                            _pages.Count >= _currentPage + 1 + LayoutLookaheadPages)
                        {
                            await WaitLayoutDemandAsync(ct, generation);
                            if (ct.IsCancellationRequested || generation != _layoutGeneration) break;
                            continue;
                        }
                        if (!await enumerator.MoveNextAsync()) { layoutCompleted = true; break; }
                        // await 恢复后再次复核：期间可能已被新一轮分页取代
                        if (ct.IsCancellationRequested || generation != _layoutGeneration) break;
                        // 先消费本轮新产出的栏：最后一次 MoveNext 会在章末
                        // 一次性延展出余下所有栏（Current=false），同样要建页
                        AssembleNewPages(segments, assembly);
                        if (!enumerator.Current) { layoutCompleted = true; break; }
                    }
                    if (!ct.IsCancellationRequested && generation == _layoutGeneration)
                        AssembleNewPages(segments, assembly);
                    await enumerator.DisposeAsync();
                    if (ct.IsCancellationRequested || generation != _layoutGeneration ||
                        !layoutCompleted) return;

                    // 段落级懒加载全部结束：标题/锚点表此时才完整，补回顶栏与目录定位
                    if (content != null)
                    {
                        content.IsComplete = true;
                        if (!string.IsNullOrWhiteSpace(content.Heading))
                            _chapterHeading = content.Heading;
                    }
                    _layoutStreaming = false;
                    App.Trace($"PaginateAsync layout finished, pages={_pages.Count} " +
                              $"attached={PageStage.Children.Count}");
                    // 顺序很关键：页数确定后先重建「图片→页」完整映射，再按比例落位。
                    // 若先落位，ApplyPendingLayoutFraction 里的 GoToPage 会立刻请求解码，
                    // 而此刻 _pendingMappingComplete 已为 true、映射却还是首屏那一份
                    //（大量图片页码为空）→ 被当成「定位失败」一次性解开整章插图。
                    _pendingMappingComplete = true;
                    PreparePendingDecoding(content);
                    RecordChapterTocPages(chapter, _pages.Count);
                    _chapterFinalPageCounts[chapter] = _pages.Count;
                    // 页数与映射都已落定：此后即使收尾（锚点/进度/提示）异常，
                    // 本章内容也是完整的，不需要在翻到末尾时重排。
                    layoutRecorded = true;
                    // 整章排版结束，全部页都已实际布局：再补录一轮页首索引，
                    // 把续排期间“刚建页、来不及取样”的页也补齐。
                    ScheduleProducedPageAnchorsCapture(_paginateCts.Token);
                    // 整章页数此刻才确定：把「保持阅读位置」的比例精确换算成页码
                    //（此时 _layoutStreaming 已复位，GoToPage 不会再等待新页）
                    ApplyPendingLayoutFraction();
                    // 回链延迟显示期间旧页仍在屏幕上，绝不把隐藏中的章首/旧页码同步到状态栏或进度。
                    bool revealStillActive = reveal != null && ReferenceEquals(_backlinkReveal, reveal);
                    if (!revealStillActive)
                    {
                        UpdateStatus();
                        // 全章页数此刻才确定：补一次精确的阅读进度落盘
                        SaveProgress();
                        RequestImagesAroundPage(_currentPage);
                    }
                    if (_pages.Count > 0)
                    {
                        var capturedAnchor = anchor;
                        _ = EnsureAnchorMapAndMaybeJumpAsync(capturedAnchor, ct, reveal);
                    }
                    // 本章排版真正结束后刷新目录页码（面板可见时）
                    SchedulePageCountFill();
                    // 8000 栏防御上限触顶：本章剩余内容没有排出来。只提示一次，
                    // 并给出“切到滚动模式完整阅读”的出口，避免内容静默丢失。
                    if (streamState.Truncated && !_layoutTruncationNotified)
                    {
                        _ = NotifyLayoutTruncatedAsync();
                    }
                }
                catch (OperationCanceledException)
                {
                    // 切章/退出阅读取消：静默退出，不写任何章级缓存
                }
                catch (Exception ex)
                {
                    App.Trace($"FinishChapterLayoutAsync error: {ex}");
                    // 本章剩余内容没有排出来：标记失败，翻到末尾时重试本章，
                    // 不再按“排版完成”的语义跳到下一章（那会跳过未排出的正文）。
                    // 用 layoutRecorded 而非 layoutCompleted：最后一批栏的 AssembleNewPages
                    // 或页数记档若抛异常，同样属于“内容没排完”，必须覆盖。
                    if (!layoutRecorded && generation == _layoutGeneration)
                        _layoutStreamFailed = true;
                }
                finally
                {
                    if (generation == _layoutGeneration) _layoutStreaming = false;
                    // 排版结束（含取消/异常）：唤醒等待新页的翻页请求，由它复核页数
                    SignalLayoutPageAvailable();
                }
            }
            }

            // 方向5/6/7：分页已挂树、首屏可见。均不阻塞首屏；翻章取消时静默退出。
            // 分页模式只解「当前页 ±1 页」（GoToPage 已请求过），滚动模式只解
            // 视口附近（挂树后已请求）——两者都不再等待整章解码，直接预热下一章。
            if (_source != null)
            {
                _ = _source.PrefetchNeighborAsync(chapter, ct);
            }

            // 排版期间又发生了设置/尺寸变化：先记录，等 finally 复位 _isPaginating 后再补排。
            // 不能在此处直接调用——当前仍在 try 内、标志尚未复位，
            // RepaginateKeepingPositionAsync 开头会因 _isPaginating==true 直接返回，
            // 排版瞬间更改的字号/字体/行距/主题将静默丢失。
            if (_repaginatePending && !ct.IsCancellationRequested)
            {
                _repaginatePending = false;
                pendingRepaginate = true;
            }
            // 本轮排版成功结束：允许后续异常重新获得一次重试机会
            _paginateFailureRetried = false;
            }
            catch (Exception ex) when (ct.IsCancellationRequested)
            {
                // 被新一轮分页取代时产生的取消类异常，静默退出即可
                App.Trace($"PaginateAsync cancelled: {ex.Message}");
            }
            catch (Exception ex)
            {
                // 任何排版异常都不能让 _isPaginating 永久卡死，否则后续无法翻页
                App.Trace($"PaginateAsync error: {ex}");
                if (!ct.IsCancellationRequested && !_left)
                {
                    // _pages 已被清空，而 PageStage 里可能仍挂着旧版的页：
                    // 两者不一致会让翻页按空页表工作、旧页却留在屏幕上。
                    // 必须清空可视树并复位挂载游标，再走恢复/重排。
                    if (_pages.Count == 0)
                    {
                        PageStage.Children.Clear();
                        _attachedPageStart = int.MaxValue;
                        _attachedPageEnd = int.MinValue;
                        _attachedPageCount = 0;
                    }
                    bool canRetry = !_paginateFailureRetried;
                    // _pages 已被清空、_chapterIndex 已指向新章：不回滚的话，「下一页」
                    // 会因本章无页而直接跳到下一章，且本章内再也翻不动。
                    if (chapterBeforeLayout != chapter)
                    {
                        _chapterIndex = chapterBeforeLayout;
                        _currentPage = Math.Max(0, pageBeforeLayout);
                        // 兜底占位页：即使接下来的重排也失败，翻页逻辑仍有页可翻
                        if (_pages.Count == 0 && ReaderGrid.ActualWidth > 0 && ReaderGrid.ActualHeight > 0)
                        {
                            var rec = ComputePaginationLayout(ReaderSettings.Current,
                                ReaderGrid.ActualWidth, ReaderGrid.ActualHeight, _book.ContentHash);
                            _pages.Add(MakePage(rec.CardWidth, rec.CardHeight,
                                ReaderSettings.Current.MarginLeft, ReaderSettings.Current.MarginTop));
                            _currentPage = 0;
                        }
                        App.Trace($"PaginateAsync recovered: revert to chapter {chapterBeforeLayout}");
                    }
                    // 同章重排失败（改字号/边距等）原先只会留下空页表；
                    // 统一重试一次，成功即复位标志，异常章节不会无限循环。
                    if (canRetry)
                    {
                        _paginateFailureRetried = true;
                        App.Trace($"PaginateAsync retry: chapter {chapterBeforeLayout} " +
                                  $"page {_currentPage}");
                        _ = PaginateAsync(chapterBeforeLayout, _currentPage, null, preserveFraction);
                    }
                }
            }
            finally
            {
                // 被更新一轮分页取代（ct 已取消）时不归本轮回填标志：
                // 否则新一轮排版尚在进行，标志被旧轮提前清空，翻页/跳章可重入打断它。
                // 加载层同理：被取消时新一轮已重新 Begin，保持显示不闪烁；
                // 正常结束/异常时立即隐藏。
                if (!ct.IsCancellationRequested)
                {
                    _isPaginating = false;
                    EndLoadingIndicator();
                }
            }

            // 收尾段原先完全在 try/catch 之外，任何异常都会经 async void 冒泡为
            // 未处理异常终止应用；统一加异常边界。
            try
            {
            // 标志已复位，按最新设置补排（被取消的轮次不处理，新轮结束时会自行拾取挂起）
            if (pendingRepaginate)
                await RepaginateKeepingPositionAsync();

            // 排版期间点击的目录项：本轮已彻底结束且没有新一轮在跑时才执行；
            // 被取消的轮次交给接管的新轮在结束时处理，避免抢跑打断新分页
            if (!_isPaginating && !_left && _deferredTocJump is { } deferred)
            {
                _deferredTocJump = null;
                await NavigateToTocRowAsync(deferred);
            }

            // 排版期间点击的正文超链接：同样等本轮结束后再跳转
            if (!_isPaginating && !_left && _deferredBookLink is { } deferredLink)
            {
                _deferredBookLink = null;
                if (deferredLink.Kind == BookLinkKind.Chapter)
                {
                    await NavigateToBookLinkChapterAsync(
                        deferredLink.ChapterIndex, deferredLink.Anchor, deferredLink.AltAnchor);
                    // 同上：跳转重建书页后焦点已丢失，交回本页，方向键才能继续翻页
                    DispatcherQueue.TryEnqueue(FocusReaderSurface);
                }
            }

            // 排版期间点击了书签列表某条：先执行显式目标跳转，且此时才关闭面板。
            // 放在翻章/翻页暂存之前，避免泛化的翻页意图覆盖用户明确点选的位置。
            if (!_isPaginating && !_left && _deferredBookmarkJump is { } deferredBookmark)
            {
                _deferredBookmarkJump = null;
                SetSidePaneOpen(false);
                await JumpToBookmarkAsync(deferredBookmark);
            }

            // 排版期间点击的书签：按现在（真实显示）的位置补执行一次，
            // 避免用户在排版中点了书签却毫无反应
            if (!_isPaginating && !_left && _deferredBookmarkToggle)
            {
                _deferredBookmarkToggle = false;
                Bookmark_Click(this, new RoutedEventArgs());
            }

            // 排版期间暂存的翻章意图（按钮点击的跨章跳转）：执行一次
            if (!_isPaginating && !_left && _deferredChapterDelta != 0)
                await RunDeferredChapterJumpAsync();

            // 排版期间暂存的翻页意图（点击/翻页键的同章翻页或到边的翻章）：
            // 按暂存次数重放。任一次重放若触发翻章，PaginateAsync 的同步前缀会
            // 立即置 _isPaginating，循环随即停下，剩余次数留给下一轮分页结束后
            // 继续——连点 3 次表现为「翻一章 + 翻两页」，与不卡顿时逐次响应一致。
            // 取快照按固定次数重放：NextPageCore 在流式等待期间会把次数再加回来，
            // 若直接以 _deferredPageTurn 作为循环条件会形成 UI 线程死循环。
            int deferredTurns = _deferredPageTurn;
            _deferredPageTurn = 0;
            int forwardTurns = Math.Max(0, deferredTurns);
            int backwardTurns = Math.Max(0, -deferredTurns);
            while (!_left && !_isPaginating && forwardTurns-- > 0)
                NextPageCore();
            while (!_left && !_isPaginating && backwardTurns-- > 0)
                PrevPageCore();
            // 被新一轮分页打断（例如连点触发翻章）：剩余次数写回，交给下一轮收尾
            // 继续，否则注释承诺的「连点 3 次 = 翻一章 + 翻两页」会少翻。
            if (!_left && _isPaginating)
                _deferredPageTurn += Math.Max(0, forwardTurns) - Math.Max(0, backwardTurns);

            // 排版全部结束：目录若开着立即刷新页码
            SchedulePageCountFill();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.Trace($"PaginateAsync epilogue failed: {ex}");
            }
        }

        /// <summary>
        /// 滚动模式：请求解码当前视口附近的插图。合并重复请求——已有批次在跑时
        /// 只记录「还有新请求」，由该批次结束后自动接管，避免连续滚动叠加出
        /// 多个并发批次（与分页模式的 <see cref="RequestImagesAroundPage"/> 同构）。
        /// </summary>
        private void RequestScrollImagesNearViewport()
        {
            _scrollDecodeRequested = true;
            if (_decodeBatchRunning || _left) return;
            _ = RunScrollDecodeLoopAsync();
        }

        /// <summary>
        /// 滚动模式解码循环：一次只跑一个批次；滚动过程中产生的新请求由批次
        /// 结束后按最新视口再跑一批，直到窗口内没有待解码插图为止。
        /// 单次代价与「一屏半的插图数」成正比，而非与整章插图数成正比。
        /// </summary>
        private async Task RunScrollDecodeLoopAsync()
        {
            _decodeBatchRunning = true;
            try
            {
                while (!_left)
                {
                    var content = _currentContent;
                    var decoded = _pendingDecoded;
                    var attempts = _pendingAttempts;
                    if (_source == null || content == null || decoded == null) return;
                    if (!_scrollDecodeRequested) return;
                    _scrollDecodeRequested = false;

                    // 解码带：视口上方 1 屏 + 视口本身 + 下方 1.5 屏
                    double vh = Math.Max(1, ScrollHost.ViewportHeight);
                    double top = ScrollHost.VerticalOffset - vh * ScrollDecodeScreensAbove;
                    double bottom = ScrollHost.VerticalOffset + vh * (1 + ScrollDecodeScreensBelow);

                    // 偏移缓存：图片位置在同一版排版下不变，量到一次就复用。
                    // 但只有「滚动范围已就绪」时量到的值才可信：内容尚未测量时
                    // TransformToVisual 会给出接近 0 的偏移，若缓存下来，后面真正
                    // 滚到这些图时它们永远进不了解码带（永不重测）——表现为永久空白。
                    // 因此布局未就绪时只测不缓存（顶多下次再测一次）。
                    var items = content.PendingImages;
                    bool cacheable = ScrollHost.ScrollableHeight > 0;
                    var offsets = _scrollImageOffsets;
                    if (offsets == null || offsets.Length != items.Count)
                        _scrollImageOffsets = offsets = new double?[items.Count];
                    if (_pendingAttempts == null || attempts == null || attempts.Length != items.Count)
                    {
                        var grownAttempts = new int[items.Count];
                        if (attempts != null)
                            Array.Copy(attempts, grownAttempts, Math.Min(attempts.Length, items.Count));
                        _pendingAttempts = grownAttempts;
                        attempts = grownAttempts;
                    }

                    var batch = new List<int>();
                    // decoded 与 items 由同一轮内容准备一起替换（UI 线程上无中间态），
                    // 正常必然等长；这里仍按上限取值，避免任何内容替换时序造成越界。
                    int decodedCount = Math.Min(decoded.Length, items.Count);
                    for (int i = 0; i < items.Count; i++)
                    {
                        if (i < decodedCount && decoded[i]) continue;
                        // 达上限的坏图不再重试（同分页模式）
                        if (attempts != null && i < attempts.Length &&
                            attempts[i] >= MaxDecodeAttempts)
                            continue;
                        // 定位不到偏移的图一律纳入：绝不留下永久空白
                        var y = offsets[i];
                        if (y == null)
                        {
                            var measured = PendingImageOffsetY(items[i]);
                            if (cacheable) offsets[i] = measured;
                            y = measured;
                        }
                        // 按「图体区间与解码带相交」判定，而不是只看顶边：漫画长图的顶边
                        // 可能早已滚出解码带，图体却仍占满视口（恢复进度/锚点直接跳进图中段）。
                        // 只判顶边的话这块会一直空白，且向下滚动不会自愈。
                        if (y == null ||
                            (y.Value <= bottom &&
                             y.Value + PendingImageHeight(items[i]) >= top))
                            batch.Add(i);
                    }
                    if (batch.Count == 0) return;

                    // 批量较大时给出与分页模式一致的解码提示
                    if (batch.Count >= 4)
                    {
                        ImageDecodeHint.Text = $"正在解码插图 0/{batch.Count}";
                        ImageDecodeHint.Visibility = Visibility.Visible;
                    }

                    var ct = _decodeCts.Token;
                    try
                    {
                        await _source.DecodePendingRangeAsync(content, batch, ct)
                            .ConfigureAwait(true);
                    }
                    catch (OperationCanceledException) { return; }
                    catch (Exception ex)
                    {
                        // 解码失败不标记完成，否则这批插图永久空白且不再重试
                        App.Trace($"scroll decode pending images failed: {ex.Message}");
                        ImageDecodeHint.Visibility = Visibility.Collapsed;
                        return;
                    }
                    ImageDecodeHint.Visibility = Visibility.Collapsed;
                    if (ct.IsCancellationRequested) return;

                    // 仅当期间没有被新一轮分页替换时才标记完成；单张读/解码失败在
                    // 书源层是静默跳过的，必须按「目标元素是否真拿到位图源」判定，
                    // 失败项留空标记，下次滚动到附近会重新纳入（但受重试上限约束）。
                    if (ReferenceEquals(_pendingDecoded, decoded))
                        MarkDecodedSuccess(content, batch, decoded, attempts, countFailures: true);
                }
            }
            finally
            {
                _decodeBatchRunning = false;
                ImageDecodeHint.Visibility = Visibility.Collapsed;
                // 退出时若分页模式已有待处理的解码请求（如滚动→分页模式切换的
                // 竞态：本批次退出与新一轮 GoToPage 几乎同时发生），代为接管，
                // 避免首屏插图一直保持占位。滚动模式下 _pendingPagesOf 为 null，
                // 接管的循环会自行空转退出，不会造成任何影响。
                if (_decodeRequestedPage >= 0 && !_left)
                    _ = RunDecodeLoopAsync();
            }
        }

        /// <summary>
        /// 待解码插图首个目标元素相对滚动内容的 Y 偏移（DIP，内容坐标，与
        /// ScrollHost.VerticalOffset 同一坐标系）；元素尚未挂树或布局未就绪时
        /// 返回 null（调用方按「需要解」处理，保证不空白）。
        /// </summary>
        private double? PendingImageOffsetY(PendingImage item)
        {
            foreach (var img in item.Targets)
            {
                try
                {
                    var p = img.TransformToVisual(ScrollCard)
                        .TransformPoint(new Windows.Foundation.Point(0, 0));
                    if (!double.IsNaN(p.Y) && !double.IsInfinity(p.Y)) return p.Y;
                }
                catch (Exception)
                {
                    // 元素不在可视树（尚未挂载/已释放）：继续试下一个目标
                }
            }
            return null;
        }

        /// <summary>
        /// 待解码插图的显示高度（DIP）：解析时已按栏宽算好并写死 Width/Height，
        /// 因此无需等布局即可判定「图体是否仍与解码带相交」（长条插图会跨越多屏）。
        /// 取各目标的最大值，保证任意一处可见时整组都会解码。
        /// </summary>
        private static double PendingImageHeight(PendingImage item)
        {
            double h = 0;
            foreach (var img in item.Targets)
                if (double.IsFinite(img.Height) && img.Height > h) h = img.Height;
            return h;
        }

        /// <summary>
        /// 滚动模式渲染：把整章内容放入单个 RichTextBlock（不限制高度），
        /// 外裹边距卡片后装入 ScrollViewer，由原生滚动承载连续阅读。
        /// 复用分页模式已解析好的 blocks（图片已规范为独立原子行，自然流动不裁切）。
        /// </summary>
        private async Task RenderScrollAsync(List<Block> blocks, Dictionary<string, FrameworkElement> anchors, CancellationToken ct, string? anchor)
        {
            if (_left) return;
            var settings = ReaderSettings.Current;
            var (_, fg) = settings.GetThemeColors();
            var fgBrush = new SolidColorBrush(Hex(fg));

            // 阅读区尺寸：滚动模式下 PageStage 已折叠，改用始终可见的父容器 ReaderGrid
            var areaW = Math.Max(320, ReaderGrid.ActualWidth);
            var areaH = Math.Max(240, ReaderGrid.ActualHeight);
            // 滚动模式固定单栏（双栏开关已在滚动模式下禁用）
            var cardW = Math.Max(MinCardWidth, areaW - settings.MarginLeft - settings.MarginRight);
            // 与 ComputePaginationLayout 保持同一套 4px 量化：解析时用的栏宽
            // 必须与这里实际渲染的 RichTextBlock 宽度一致，否则折行会错位
            cardW = Math.Max(MinCardWidth,
                Math.Round(cardW / 4.0, MidpointRounding.AwayFromZero) * 4.0);
            var colW = cardW;

            // 释放上一次滚动内容（blocks 为本次全新对象，旧 RTB 直接丢弃即可）
            ScrollCard.Child = null;
            // 新排版 → 插图位置全部作废（下次滚动时按需重新测量并缓存）
            _scrollImageOffsets = null;

            // 整章放入单个 RichTextBlock：与分页栏同源的块对象，行距 / 字号已烘焙在块内，
            // 此处仅设置容器级属性，行为与分页栏完全一致
            var rtb = new RichTextBlock
            {
                Width = colW,
                Foreground = fgBrush,
                FontFamily = FontFamilyCache.Get(settings.FontFamilyName),
                FontSize = settings.FontSize,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            AttachTextMarkMenu(rtb);
            // 笔记：轻点已批注文字弹出卡片（滚动模式整章一个正文控件）
            AttachTextNoteInteraction(rtb);
            // 滚动模式的整章正文一次排完：复位偏移记账后逐块登记（标记随之复原）
            ResetTextMarkMap(blocks);
            foreach (var b in blocks)
            {
                rtb.Blocks.Add(b);
                RegisterParagraphForMarks(b, rtb);
            }

            var chapterStack = new StackPanel();
            chapterStack.Children.Add(rtb);

            // 首章入场：与分页模式首页同一套 WinUI 原生 EntranceThemeTransition
            //（上滑 + 淡入），挂树时由框架自动播放；后续翻章 / 重排重建的
            // chapterStack 不挂过渡，避免误播。
            if (!_firstPaginationDone)
                AttachNativeEntrance(chapterStack);

            ScrollCard.Width = cardW;
            ScrollCard.HorizontalAlignment = HorizontalAlignment.Left;
            // 下边距量到底栏顶边：底栏常显时额外让出它的高度，最后一行文字才能滚到栏上方
            ScrollCard.Margin = new Thickness(settings.MarginLeft, settings.MarginTop, 0,
                settings.MarginBottom + BottomBarLayoutReserve(settings));
            ScrollCard.Child = chapterStack;

            // 阅读区背景透明以透出窗口 Mica（与分页模式一致）
            PageStage.Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

            // 等待布局完成，确保 ScrollableHeight 已就绪，能够准确还原滚动位置
            await WaitLayoutAsync(ScrollHost);
            await YieldLowPriorityFrameAsync();
            if (ct.IsCancellationRequested) return;

            // 还原滚动位置：显式设置过则用之，否则沿用当前比例（重排时保持位置）
            double frac = _pendingScrollFrac ?? (_firstPaginationDone ? _scrollFrac : 0);
            _pendingScrollFrac = null;
            _scrollFrac = ClampFrac(frac);
            double maxOffset = Math.Max(0, ScrollHost.ScrollableHeight);
            ScrollHost.ChangeView(null, maxOffset * _scrollFrac, null, true);

            // 建立锚点 → 滚动偏移映射（目录“当前位置”高亮与同章跳转依赖它）
            _ = EnsureScrollAnchorMapAsync(anchor, ct);
        }

        /// <summary>
        /// 滚动模式下建立本章“锚点→滚动偏移”映射；若指定 anchor，映射就绪后顺带滚动到该锚点。
        /// 与分页模式的 EnsureAnchorMapAndMaybeJumpAsync 对应，但定位目标是滚动坐标而非页码。
        /// </summary>
        private async Task EnsureScrollAnchorMapAsync(string? anchor, CancellationToken ct)
        {
            if (_left || ct.IsCancellationRequested) return;
            int expected = 0;
            foreach (var name in AnchorsOfInterest())
                if (_currentAnchors.ContainsKey(name)) expected++;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (_left || ct.IsCancellationRequested) return;
                await YieldLowPriorityFrameAsync();
                if (_left || ct.IsCancellationRequested) return;

                BuildScrollAnchorMap();

                if (!string.IsNullOrEmpty(anchor) && expected > 0
                    && _anchorScrollMap.TryGetValue(anchor, out var off))
                {
                    ScrollHost.ChangeView(null, off, null, true);
                    _scrollFrac = ScrollableFrac();
                    UpdateStatus();
                    SaveProgress();
                    App.Trace($"Scroll anchor '{anchor}' -> {off:F0}");
                    break;
                }

                if (_anchorScrollMap.Count >= expected) break;
                await Task.Delay(30);
            }

            if (!_left && !ct.IsCancellationRequested)
            {
                BuildScrollAnchorMap();
                SyncTocCurrentItem();
            }
        }

        /// <summary>
        /// 需要建立「锚点 → 页码 / 纵向偏移」映射的锚点：本章目录引用到的，
        /// 加上本次正文链接指名要跳的。后者不在目录里，少了它跨章跳脚注、
        /// 跳目录行就定位不到（EnsureAnchorMapAndMaybeJumpAsync 只认这份集合）。
        /// </summary>
        private IEnumerable<string> AnchorsOfInterest()
        {
            foreach (var name in _chapterTocAnchors) yield return name;
            var link = _linkAnchor;
            if (!string.IsNullOrEmpty(link) && !_chapterTocAnchors.Contains(link!))
                yield return link!;
        }

        /// <summary>沿视觉树把每个锚点标记换算为相对 ScrollHost 内容原点的纵向偏移。</summary>
        private void BuildScrollAnchorMap()
        {
            var map = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var name in AnchorsOfInterest())
            {
                if (!_currentAnchors.TryGetValue(name, out var marker)) continue;
                // 元素可能刚被离树（切章/重排）：TransformToVisual 会抛 ArgumentException，
                // 未包住的异常会经 fire-and-forget 变成 UnobservedTaskException
                try
                {
                    var p = marker.TransformToVisual(ScrollCard)
                        .TransformPoint(new Windows.Foundation.Point(0, 0));
                    // 标记相对 ScrollCard 的 Y + ScrollCard 上边距 = 滚动内容坐标
                    map[name] = p.Y + ScrollCard.Margin.Top;
                }
                catch (Exception ex)
                {
                    App.Trace($"scroll anchor '{name}' not measurable: {ex.Message}");
                }
            }
            _anchorScrollMap = map;
        }

        /// <summary>
        /// 等可视树布局就绪后建立本章完整的“锚点→页”映射；若指定了 anchor，
        /// 映射就绪后顺带跳转到该锚点页。零尺寸标记在溢出栏中实例化可能晚一两帧，
        /// 故最多重试若干次，直到全部锚点定位成功；无锚点章节一轮即结束。
        /// 始终不阻塞首页显示；映射完成后刷新目录“当前位置”高亮。
        /// </summary>
        private async Task EnsureAnchorMapAndMaybeJumpAsync(string? anchor, CancellationToken ct,
            BacklinkRevealState? reveal = null)
        {
            // 看门狗不能只等整章排版：本方法本身就是独立的异步映射阶段。
            BacklinkRevealState? trackedReveal = reveal != null && ReferenceEquals(_backlinkReveal, reveal)
                ? reveal : null;
            if (trackedReveal != null) Interlocked.Increment(ref trackedReveal.ActiveMappings);
            try
            {
            int chapter = _chapterIndex;
            // 指定锚点：按需排版可能只生产了前几页，远端锚点还不在可视树上。
            // 这里明确要求整章排完，再建立“锚点→页”映射并跳转。
            if (!string.IsNullOrEmpty(anchor)) RequestMoreLayout(all: true);
            bool jumped = false;
            // 只统计“本章目录引用且正文确实登记过的锚点”：未被登记的目录锚点永远
            // 定位不到，若按全部 id 判断完整性会白跑满 5 轮（脚注多的大章节尤甚）
            int expected = 0;
            foreach (var name in AnchorsOfInterest())
                if (_currentAnchors.ContainsKey(name)) expected++;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                if (_left || ct.IsCancellationRequested) return;
                // 等到一个低优先级 UI 帧（布局已完成）
                await YieldLowPriorityFrameAsync();
                if (_left || ct.IsCancellationRequested) return;

                BuildAnchorPageMap();

                // 指定锚点：定位到即跳转（仅一次，之后继续等待其余锚点，保证映射完整）
                if (!jumped && !string.IsNullOrEmpty(anchor)
                    && expected > 0
                    && _anchorPageMap.TryGetValue(anchor, out var page))
                {
                    GoToAnchorPage(reveal, page);
                    jumped = true;
                    App.Trace($"Anchor '{anchor}' -> page {page} (attempt {attempt + 1})");
                }

                // 本章全部（目录引用的）锚点均已定位：映射完整，提前结束
                if (_anchorPageMap.Count >= expected) break;
                await Task.Delay(30);
            }

            // 最后一轮延迟后可能又有标记完成布局：再构建一次兜底，然后刷新高亮
            if (!_left && !ct.IsCancellationRequested)
            {
                BuildAnchorPageMap();
                RecordChapterTocPages(chapter, _pages.Count);
                // 用 UpdateStatus 而不是只同步高亮：顶栏章节名同样依赖锚点页映射
                // （同一文件内多个小节），映射此刻才完整，需一并刷新
                UpdateStatus();
            }

            // 懒挂载后，远端锚点所在页不在树上 → 前几轮必然定位不到。
            // 只有明确要跳转时才值得把全章分批挂树补全映射；日常翻章不付这份开销。
            if (!jumped && !string.IsNullOrEmpty(anchor) && !_left && !ct.IsCancellationRequested
                && _anchorPageMap.Count < expected)
            {
                App.Trace($"Anchor '{anchor}' needs full-page mapping, scanning {_pages.Count} pages");
                await MapAllAnchorsAsync(ct);
                if (!_left && !ct.IsCancellationRequested
                    && _anchorPageMap.TryGetValue(anchor, out var page))
                {
                    GoToAnchorPage(reveal, page);
                    jumped = true;
                    App.Trace($"Anchor '{anchor}' -> page {page} (full mapping)");
                }
            }
            if (!jumped && !string.IsNullOrEmpty(anchor))
            {
                App.Trace($"Anchor '{anchor}' not located, keep current page");
                // 回链隐藏排版已确认找不到锚点：退回进入回链前的页，
                // 不等待看门狗，也绝不露出刚从章首排出来的新页。
                if (reveal != null && ReferenceEquals(_backlinkReveal, reveal))
                    CommitBacklinkReveal(reveal, reveal.FallbackPage);
            }
            }
            finally
            {
                if (trackedReveal != null) Interlocked.Decrement(ref trackedReveal.ActiveMappings);
            }
        }

        /// <summary>
        /// 沿可视树确定每个锚点标记落在哪个页：标记 → 所在栏（RTB/Overflow）→ 页。
        /// 栏→页映射在组装书页时已建立（_columnToPage）。
        /// 只挂当前页 ±1 后，未挂树页里的锚点暂时定位不到；这里按“合并”语义写入，
        /// 不清掉之前已经定位到的条目，翻页后逐步补全。
        /// </summary>
        private void BuildAnchorPageMap()
        {
            // 只映射目录条目用到的锚点 + 本次链接指名的那一个：正文全部 id
            //（脚注、图片、表格等）既不参与目录跳转，也不参与位置高亮，
            // 遍历它们只会增加每次分页的开销
            int located = 0, pending = 0;
            _anchorPageMap ??= new Dictionary<string, int>();
            foreach (var name in AnchorsOfInterest())
            {
                if (!_currentAnchors.TryGetValue(name, out var marker)) continue;
                var host = FindColumnHost(marker);
                if (host != null && _columnToPage.TryGetValue(host, out var page))
                {
                    _anchorPageMap[name] = page;
                    located++;
                }
                else
                {
                    pending++;
                }
            }
            App.Trace($"BuildAnchorPageMap: located={located} pending={pending} " +
                      $"total={_anchorPageMap.Count}/{_chapterTocAnchors.Count}");
        }

        /// <summary>
        /// 需要精确页码时（远端锚点跳转）分批等布局稳定后建立完整锚点映射。
        /// 所有页常驻可视树（见 AttachPageWindow），锚点无需临时挂树即可定位；
        /// 分批 + 低优先级等帧只是为了避免长章节一次性遍历占满 UI 线程。
        /// 注意绝不能在这里把页摘树：那会打断跨页溢出链，章末页会变空白。
        /// </summary>
        private async Task MapAllAnchorsAsync(CancellationToken ct)
        {
            int total = _pages.Count;
            // 每批 32 页：所有页本来就常驻可视树、非当前页早已 Opacity=0，
            // 原先「每 4 页等一个低优先级帧」只是白等——200 页的章要等 50 帧，
            // 目录跳远端小节时肉眼可见地卡一下。
            const int batch = 32;
            for (int i = 0; i < total; i += batch)
            {
                if (ct.IsCancellationRequested || _left) return;
                // 等一个低优先级 UI 帧：此时布局已完成，标记已实例化
                await YieldLowPriorityFrameAsync();
                // 等帧期间可能已离页、换章或被新一轮分页清空 _pages
                if (ct.IsCancellationRequested || _left || total != _pages.Count) return;
                BuildAnchorPageMap();
            }
            BuildAnchorPageMap();
        }

        /// <summary>
        /// 从锚点标记元素沿视觉树上溯到承载它的“分页栏”（主溢出链上的
        /// RichTextBlock / RichTextBlockOverflow）。表格单元格内的标记位于嵌套的
        /// 单元格 RTB 中，该 RTB 不在栏→页映射里，需继续上溯到外层承载栏。
        /// </summary>
        private FrameworkElement? FindColumnHost(DependencyObject node) =>
            FindColumnHost(node, _columnToPage);

        /// <summary>
        /// 同上的可传映射版本：目录后台测量使用自己的「栏→页」表，
        /// 不能借用当前显示章节的 _columnToPage。
        /// </summary>
        private static FrameworkElement? FindColumnHost(DependencyObject node,
            IReadOnlyDictionary<FrameworkElement, int> columnToPage)
        {
            FrameworkElement? fallback = null;
            var cur = node;
            while (cur != null)
            {
                if (cur is RichTextBlock or RichTextBlockOverflow)
                {
                    var fe = (FrameworkElement)cur;
                    if (columnToPage.ContainsKey(fe)) return fe;
                    fallback ??= fe;
                }
                cur = VisualTreeHelper.GetParent(cur);
            }
            return fallback;
        }

        /// <summary>
        /// 沿可视树上溯到承载该元素的书页（页容器 → 页码）。用于栏未登记在
        /// <see cref="_columnToPage"/> 里的情况（表格内嵌 RTB、行内小图等）：
        /// 所有页都常驻可视树，这条链一定能走到页容器。
        /// 元素尚未实例化 / 不在可视树时返回 null。
        /// </summary>
        private static int? FindPageOfElement(DependencyObject node,
            IReadOnlyDictionary<FrameworkElement, int> pageIndexOf)
        {
            var cur = node;
            while (cur != null)
            {
                if (cur is FrameworkElement fe && pageIndexOf.TryGetValue(fe, out var page))
                    return page;
                cur = VisualTreeHelper.GetParent(cur);
            }
            return null;
        }

        /// <summary>
        /// 分页前规范化图片块：
        /// 1. 大图（高度超过 1.6em）与独占一段的图片拆成独立的图片段落，
        ///    图片前后的文字各自成段；图片段统一使用 MaxHeight 行高策略，
        ///    使其行盒高度等于图片真实高度。否则固定行高会把图片行压成普通
        ///    文字行高，分页引擎误判“页尾放得下”，图片便在栏底被裁切、
        ///    溢出屏幕，而不是整体移到下一页开头；
        /// 2. 夹在文字中间的行内小图（≤1.6em 的图标/公式图）保留在行内——
        ///    强行拆成独立居中段会把一行文字劈成两段、中间夹一个居中图标，
        ///    阅读节奏断裂；保留时该段行高策略切到 MaxHeight，行盒随图高
        ///    增长，高出部分不会被固定行高裁掉；
        /// 3. 锚点标记（1×1 全透明 Border）不单独成段：只含标记的片段若成段，
        ///    会在图片旁产生一整行看不见的空行（表现为“被不存在的图片挤压”），
        ///    改为随身携带、挂到下一个真实段落首位，锚点定位不受影响。
        /// </summary>
        /// <param name="colW">当前栏宽（DIP）：行内小图过宽时仍需拆为块级段。</param>
        /// <param name="imageVGap">图片段上下呼吸间距，与解析层解码预算同一基准。</param>
        /// <remarks>任何异常都退回预先构建的纯文字副本，绝不让整章空白。</remarks>
        private List<Block> NormalizeImageBlocksSafe(IEnumerable<Block> blocks,
            double colW, double imageVGap)
        {
            var source = blocks as IList<Block> ?? blocks.ToList();
            // NormalizeImageBlocks 会原地清空含图段落的 Inlines：异常后返回原列表
            // 只能得到一串空段落（整章正文消失）。因此先建立“纯文字副本”回退，
            // 副本不引用原 Inline，不会二次挂载，也不会被后续清理影响。
            var fallback = BuildTextOnlyFallback(source);
            try { return NormalizeImageBlocks(source, colW, imageVGap); }
            catch (Exception ex)
            {
                App.Trace($"NormalizeImageBlocks failed, fallback to text copy: {ex.Message}");
                return fallback;
            }
        }

        /// <summary>生成不依赖原 Inline 的纯文字回退块：只保留每个段落的文字，
        /// 图片段补“［插图］”占位，确保规范化异常时章节仍可阅读。</summary>
        private static List<Block> BuildTextOnlyFallback(IEnumerable<Block> blocks)
        {
            var fallback = new List<Block>();
            foreach (var block in blocks)
            {
                if (block is not Paragraph p)
                {
                    fallback.Add(block);
                    continue;
                }
                var sb = new System.Text.StringBuilder();
                bool hasImage = false;
                foreach (var inl in p.Inlines)
                {
                    if (inl is LineBreak) sb.Append('\n');
                    else if (inl is InlineUIContainer { Child: Image }) hasImage = true;
                    else AppendInlineText(inl, sb);
                }
                var np = new Paragraph
                {
                    FontSize = p.FontSize,
                    FontFamily = p.FontFamily,
                    FontStretch = p.FontStretch,
                    FontStyle = p.FontStyle,
                    FontWeight = p.FontWeight,
                    LineHeight = p.LineHeight,
                    LineStackingStrategy = p.LineStackingStrategy,
                    TextAlignment = p.TextAlignment,
                    TextIndent = p.TextIndent,
                    Margin = p.Margin
                };
                CopyExplicitForeground(p, np);
                var text = sb.ToString().Trim();
                if (text.Length == 0)
                    text = hasImage ? "［插图］" : "";
                np.Inlines.Add(new Run { Text = text });
                fallback.Add(np);
            }
            return fallback;
        }

        /// <summary>把原段落"显式设置过"的前景复制到新段落。
        ///
        /// 绝不能用 <c>if (p.Foreground != null)</c> 判断：Foreground 是依赖属性，
        /// 即便从未设置，getter 也会返回默认主题画刷 TextFillColorPrimaryBrush
        /// （浅色系统主题下即黑色 #E4000000），该判断永远成立，于是把默认黑色
        /// 显式写死到拆段后的新段落，覆盖了本应从 RichTextBlock 继承的主题前景——
        /// 运行时证据：含内联图片的段落 pFG/run0 均为 E4000000，深色下文字变黑。
        /// 普通段落不经过此重建路径，故仅"图文同行"段落发黑。
        /// 用 ReadLocalValue 读取本地值：未设置时为 UnsetValue，才真正代表"继承"。
        /// </summary>
        private static void CopyExplicitForeground(Paragraph from, Paragraph to)
        {
            if (from.ReadLocalValue(TextElement.ForegroundProperty) is Brush explicitBrush)
                to.Foreground = explicitBrush;
        }

        /// <summary>就地规整列表尾部新增的块（流式解析续解出来的段落）。
        /// 图片段会被拆成多个独立块，因此必须替换原区段而不是另建列表——
        /// 排版流持有的是同一份 Blocks 引用。</summary>
        private void NormalizeImageBlocksInPlace(List<Block> list, int start,
            double colW, double imageVGap)
        {
            if (start < 0) start = 0;
            if (start >= list.Count) return;
            // 常见情况是纯文字段：一次线性检查即可跳过整段规整，
            // 避免每批续解都白建一份纯文字副本（流式解析的主要新增开销）。
            bool hasImage = false;
            for (int i = start; i < list.Count; i++)
            {
                if (list[i] is Paragraph p && ContainsImageInline(p)) { hasImage = true; break; }
            }
            if (!hasImage) return;
            int count = list.Count - start;
            var normalized = NormalizeImageBlocksSafe(list.GetRange(start, count), colW, imageVGap);
            list.RemoveRange(start, count);
            list.InsertRange(start, normalized);
        }

        #region 正文锚点直达（重开书籍定位当前页）

        /// <summary>正文锚点命中位置：第几个顶层块、块内第几个字符（按行内内容计数）。</summary>
        private readonly record struct AnchorHit(int BlockIndex, int CharIndex);

        /// <summary>
        /// 关窗专用保存：窗口关闭不触发 OnNavigatedFrom，必须先提交最后一次真正显示的
        /// 页码，再把当前页锚点与按页索引同步进 sidecar 并立即落盘。否则 FlushBeforeExit
        /// 只写 library.json，重开时 LoadReadingAnchors 会用较旧的 sidecar 覆盖锚点，
        /// 导致恢复到较早页并把较早页写回进度。
        /// </summary>
        internal void FlushProgressForWindowClose()
        {
            // 返回书库路径已经设置 _left 并通过 OnNavigatedFrom 保存；这里不再重复。
            if (_left || _source == null) return;
            try
            {
                // 关窗前若有未提交的回链重排：撤掉隐藏的新页，继续保存旧页位置。
                AbortBacklinkReveal();
                SaveCommittedProgress();
                CaptureResumeAnchorBeforeLeave();
                LibraryService.SaveReadingAnchorsNow(_book);
            }
            catch (Exception ex)
            {
                App.Trace($"ReaderPage.FlushProgressForWindowClose failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 开始一次“旧页保持可见、新页隐藏挂树”的锚点重排，锚点页测出后一次性提交。
        /// <paramref name="fallbackPage"/> 为锚点始终测不到时的兜底页：同章回链沿用调用前旧页
        ///（默认）；跨章时页表已换成新章，旧页页码无意义，调用方须显式传新章章首 0。
        /// </summary>
        private BacklinkRevealState BeginBacklinkReveal(int? fallbackPage = null)
        {
            AbortBacklinkReveal();
            // 屏幕此刻显示的仍是旧页，默认记下它的页码作为超时兜底。
            var state = new BacklinkRevealState(fallbackPage ?? Math.Max(0, _currentPage));
            _backlinkReveal = state;
            PageStage.IsHitTestVisible = false;
            App.ObserveTask(BacklinkRevealWatchdogAsync(state), "ReaderPage.BacklinkRevealWatchdog");
            return state;
        }

        /// <summary>
        /// 兜底看门狗：每 3 秒在 UI 线程现场复核。首屏未挂树、整章排版未完或锚点映射
        /// 仍在进行时一律继续等；只有这些都空闲且回链仍未提交，才退回回链前页。
        /// 提交或取消都会结束循环，不会在循环外绕过这些条件。
        /// </summary>
        private async Task BacklinkRevealWatchdogAsync(BacklinkRevealState state)
        {
            while (true)
            {
                try
                {
                    await Task.Delay(3000, state.Cts.Token);
                }
                catch (OperationCanceledException) { return; }
                catch (ObjectDisposedException) { return; }
                if (state.Finished || !ReferenceEquals(_backlinkReveal, state)) return;

                var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                bool enqueued;
                try
                {
                    enqueued = DispatcherQueue.TryEnqueue(() =>
                    {
                        if (state.Finished || !ReferenceEquals(_backlinkReveal, state))
                        {
                            tcs.TrySetResult(false);
                            return;
                        }
                        // 首屏新页未挂树 / 整章排版未完 / 映射仍在进行：全部继续等。
                        if (Volatile.Read(ref state.PaginationReady) == 0 ||
                            _layoutStreaming ||
                            _layoutCompletionTask is { IsCompleted: false } ||
                            Volatile.Read(ref state.ActiveMappings) > 0)
                        {
                            tcs.TrySetResult(true);
                            return;
                        }
                        try
                        {
                            CommitBacklinkReveal(state, state.FallbackPage);
                        }
                        catch (Exception ex)
                        {
                            App.Trace($"BacklinkRevealWatchdog commit failed: {ex.Message}");
                        }
                        finally
                        {
                            tcs.TrySetResult(false);
                        }
                    });
                }
                catch (Exception ex)
                {
                    App.Trace($"BacklinkRevealWatchdog enqueue failed: {ex.Message}");
                    return;
                }
                if (!enqueued) return;
                bool keepWaiting;
                try
                {
                    // 入队成功但队列随后销毁时回调可能被丢弃：不能永久挂在 tcs 上。
                    keepWaiting = await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2));
                }
                catch (TimeoutException) { return; }
                if (!keepWaiting) return;
            }
        }

        /// <summary>锚点页就绪后一次性提交：清掉旧页与隐藏新页，只显示目标页。</summary>
        private void CommitBacklinkReveal(BacklinkRevealState state, int page)
        {
            if (state.Finished || !ReferenceEquals(_backlinkReveal, state)) return;
            state.Finished = true;
            try { state.Cts.Cancel(); state.Cts.Dispose(); }
            catch (ObjectDisposedException) { }
            PageStage.Children.Clear();
            _attachedPageStart = int.MaxValue;
            _attachedPageEnd = int.MinValue;
            _attachedPageCount = 0;
            PageStage.IsHitTestVisible = true;
            _backlinkReveal = null;
            if (_pages.Count > 0)
            {
                // 旧页页码属于上一棵树，先清零避免 GoToPage 误隐藏新树里的同名页。
                _currentPage = -1;
                GoToPage(Math.Clamp(page, 0, _pages.Count - 1));
            }
            // 真正的页面切换发生在这一刻，焦点必须在这里交回阅读页。
            DispatcherQueue.TryEnqueue(FocusReaderSurface);
        }

        /// <summary>
        /// 中止回链延迟显示：移除隐藏的新页，保留旧页可见。新一轮分页/离页/关窗
        /// 都会调用它，确保旧回调不会把已废弃的页面显示出来。
        /// </summary>
        private void AbortBacklinkReveal(BacklinkRevealState? state = null)
        {
            var target = state ?? _backlinkReveal;
            if (target == null) return;
            if (state != null && !ReferenceEquals(_backlinkReveal, state)) return;
            target.Finished = true;
            try { target.Cts.Cancel(); target.Cts.Dispose(); }
            catch (ObjectDisposedException) { }
            var hidden = new HashSet<UIElement>(_pages);
            for (int i = PageStage.Children.Count - 1; i >= 0; i--)
            {
                var child = PageStage.Children[i];
                if (child != null && hidden.Contains(child)) PageStage.Children.Remove(child);
            }
            _attachedPageStart = int.MaxValue;
            _attachedPageEnd = int.MinValue;
            _attachedPageCount = 0;
            PageStage.IsHitTestVisible = true;
            if (ReferenceEquals(_backlinkReveal, target)) _backlinkReveal = null;
        }

        /// <summary>普通锚点落位直接 GoToPage；回链延迟显示则走一次性提交。</summary>
        private void GoToAnchorPage(BacklinkRevealState? reveal, int page)
        {
            if (reveal == null)
            {
                GoToPage(page);
                return;
            }
            if (ReferenceEquals(_backlinkReveal, reveal)) CommitBacklinkReveal(reveal, page);
        }

        /// <summary>退出阅读页前记录当前页起始的正文片段与排版键，供下次打开直达该页。</summary>
        private void CaptureResumeAnchorBeforeLeave()
        {
            // 退出前强制刷新一次（即使刚才翻页时已经取过，也确保页号与锚点一致）
            _pageAnchorCapturedPage = -1;
            RememberPageAnchor();
            if (!string.IsNullOrEmpty(_book.LastPageTextAnchor) &&
                _book.LastPageAnchorPage == _currentPage)
            {
                _chapterEndAnchors[_chapterIndex] = (_currentPage, _book.LastPageTextAnchor);
                SyncChapterEndAnchorsToBook();
            }
            SyncAllChapterAnchorsToBook();
        }

        private void SyncChapterEndAnchorsToBook()
        {
            _book.ChapterEndAnchorsLayoutKey = _chapterEndAnchorsLayoutKey;
            _book.ChapterEndAnchors = _chapterEndAnchors
                .Select(kv => new LibraryBook.ChapterEndAnchor
                {
                    Chapter = kv.Key,
                    Page = kv.Value.Page,
                    Text = kv.Value.Text
                })
                .ToList();
            LibraryService.RequestSaveReadingAnchors(_book);
        }

        private void ResumeNearbyEarlierAnchor(int targetPage,
            ref string? storedAnchor, ref int resumeBasePage)
        {
            if (targetPage <= 1) return;
            int from = Math.Max(1, targetPage - 8);
            for (int p = targetPage - 1; p >= from; p--)
            {
                if (_pageAnchors.TryGetValue(p, out var near) && !string.IsNullOrEmpty(near))
                {
                    storedAnchor = near;
                    resumeBasePage = p;
                    return;
                }
            }
        }

        /// <summary>取上一章末页的页码：该章页数与页首索引都齐备时，往回翻可直达末页，
        /// 不必把整章从头排到尾。页数已知但索引未覆盖到末页（排版被中断）时返回 false，
        /// 宁可走正常排版，也不能把读者丢到章中间。</summary>
        private bool TryGetChapterLastPageAnchor(int chapter, out int lastPage)
        {
            lastPage = -1;
            if (chapter < 0) return false;
            var map = _pageAnchorsChapter == chapter ? _pageAnchors
                : _anchorsByChapter.TryGetValue(chapter, out var cached) ? cached : null;
            if (map == null || map.Count == 0) return false;
            // 末页锚点属于真实排版逻辑：必须用真实页数（估算表只服务目录展示）
            if (!_chapterFinalPageCounts.TryGetValue(chapter, out var count) || count <= 0) return false;
            int last = count - 1;
            if (!map.TryGetValue(last, out var text) || string.IsNullOrEmpty(text)) return false;
            lastPage = last;
            return true;
        }

        /// <summary>后台为“已排版但没显示过”的页补录页首索引：任意页可随机直达。</summary>
        private void ScheduleProducedPageAnchorsCapture(CancellationToken ct)
        {
            if (_left || IsScrollMode) return;
            if (_anchorCaptureScheduled)
            {
                // 正在补录时又产出了新页：结束后再补一轮
                _anchorCapturePending = true;
                return;
            }
            _anchorCaptureScheduled = true;
            _anchorCaptureCts?.Cancel();
            var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _anchorCaptureCts = cts;
            _ = CaptureProducedPageAnchorsAsync(cts.Token);
        }

        /// <summary>
        /// 异步补录途中「作用于哪一章」是否已经变了：换章或改动排版几何会把
        /// _pageAnchors 整体换成另一张表并改写 _pageAnchorsChapter。此时本轮快照
        /// 里的页已不属于当前章，必须立即收工，否则旧章页首文字会写进新章索引。
        /// </summary>
        private bool PageAnchorContextChanged(Dictionary<int, string> anchors, int chapter)
            => _pageAnchorsChapter != chapter || !ReferenceEquals(_pageAnchors, anchors);

        private async Task CaptureProducedPageAnchorsAsync(CancellationToken ct)
        {
            try
            {
                // 先让出一帧：刚接进可视树的溢出栏要等一次布局后才拿得到文字位置
                await Task.Delay(16, ct);
                // 快照本轮作用的页表与索引表：换章会整体替换这两个字段，
                // 而本方法在 await 处会让出 UI 线程。若继续按字段访问，旧章页首
                // 文字会被写进新章索引（随后被 SyncAllChapterAnchorsToBook 落盘），
                // 下次按页恢复就会落到错误正文。
                var pages = _pages;
                var anchors = _pageAnchors;
                int chapter = _pageAnchorsChapter;
                int captured = 0;
                for (int p = 0; p < pages.Count; p++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_left) return;
                    if (PageAnchorContextChanged(anchors, chapter)) return;
                    if (ReferenceEquals(pages[p].Tag, ResumePlaceholderTag)) continue;
                    if (anchors.ContainsKey(p)) continue;
                    // 用户正在选字时不抢选区，等它结束
                    while (_hasTextSelection && !ct.IsCancellationRequested)
                        await Task.Delay(150, ct);
                    if (PageAnchorContextChanged(anchors, chapter)) return;
                    var snippet = CapturePageStartSnippet(p);
                    if (!string.IsNullOrEmpty(snippet))
                    {
                        anchors[p] = snippet;
                        captured++;
                    }
                    if ((p & 3) == 3) await Task.Delay(16, ct);
                }
                if (captured > 0) SyncAllChapterAnchorsToBook();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.Trace($"page anchors capture failed: {ex.Message}");
            }
            finally
            {
                _anchorCaptureScheduled = false;
                if (_anchorCapturePending && !_left)
                {
                    _anchorCapturePending = false;
                    ScheduleProducedPageAnchorsCapture(_paginateCts.Token);
                }
            }
        }

        /// <summary>把“各章按页索引”同步到书籍进度（控制总量，优先保留当前章附近）。</summary>
        private void SyncAllChapterAnchorsToBook()
        {
            if (_pageAnchorsChapter >= 0) _anchorsByChapter[_pageAnchorsChapter] = _pageAnchors;
            PruneChapterAnchorCache();
            // 按“距当前章由近到远”遍历，边加边计数，达到上限立即停止：
            // 不再先把全部章节物化成 List 再排序取前 3000（长会话下会瞬时分配大量对象）。
            var list = new List<LibraryBook.ChapterPageAnchor>(
                Math.Min(MaxBookChapterPageAnchors, 512));
            foreach (var chapter in _anchorsByChapter.Keys
                         .OrderBy(c => Math.Abs(c - _chapterIndex)))
            {
                if (list.Count >= MaxBookChapterPageAnchors) break;
                foreach (var page in _anchorsByChapter[chapter])
                {
                    if (list.Count >= MaxBookChapterPageAnchors) break;
                    list.Add(new LibraryBook.ChapterPageAnchor
                    {
                        Chapter = chapter,
                        Page = page.Key,
                        Text = page.Value
                    });
                }
            }
            _book.ChapterPageAnchors = list;
            _book.ChapterPageAnchorsLayoutKey = _pageAnchorsLayoutKey;
            // 锚点已不在 library.json 里：单独登记 sidecar 防抖保存
            LibraryService.RequestSaveReadingAnchors(_book);
        }

        /// <summary>锚点表只保留当前章附近的 <see cref="MaxChapterAnchorMaps"/> 章。
        /// 被裁掉的章回退为正常排版：功能不变，只少一个往回翻的加速缓存。</summary>
        private void PruneChapterAnchorCache()
        {
            if (_anchorsByChapter.Count <= MaxChapterAnchorMaps) return;
            foreach (var chapter in _anchorsByChapter.Keys
                         .OrderByDescending(c => Math.Abs(c - _chapterIndex))
                         .Take(_anchorsByChapter.Count - MaxChapterAnchorMaps)
                         .ToList())
            {
                // 当前章必保留（距离 0 时理论上是最后被裁的，这里只做防御）
                if (chapter == _chapterIndex) continue;
                _anchorsByChapter.Remove(chapter);
            }
        }

        /// <summary>把当前显示页的起始正文片段记到书籍进度里（同页只取一次）。</summary>
        private void RememberPageAnchor()
        {
            try
            {
                if (_left || IsScrollMode || _source == null) return;
                if (_currentPage < 0 || _currentPage >= _pages.Count) return;
                if (_currentPage == _pageAnchorCapturedPage) return;
                if (ReferenceEquals(_pages[_currentPage].Tag, ResumePlaceholderTag)) return;
                // 用户正在选字：不要抢走选区，等下一次翻页再记录
                if (_hasTextSelection) return;
                var snippet = CapturePageStartSnippet();
                if (string.IsNullOrEmpty(snippet)) return;
                _book.LastPageTextAnchor = snippet;
                _book.LastPageAnchorPage = _currentPage;
                _book.LastPageLayoutKey = _currentLayoutKey;
                // 按页检查点：往回翻时用它的页首片段直达该页
                if (_pageAnchors.Count < 1200) _pageAnchors[_currentPage] = snippet;
                _pageAnchorCapturedPage = _currentPage;
            }
            catch (Exception ex)
            {
                App.Trace($"page anchor remember failed: {ex.Message}");
            }
        }

        /// <summary>取当前页起始的一段正文（供下次定位）。页首是图片时返回空，退回按页重排。</summary>
        private string CapturePageStartSnippet(int pageIndex = -1)
        {
            int page = pageIndex >= 0 ? pageIndex : _currentPage;
            if (page < 0 || page >= _pages.Count) return "";
            if (ReferenceEquals(_pages[page].Tag, ResumePlaceholderTag)) return "";
            if (_pages[page].Child is not Panel panel || panel.Children.Count == 0)
                return "";
            if (panel.Children[0] is not FrameworkElement column) return "";
            if (!_columnToSource.TryGetValue(column, out var source)) return "";
            TextPointer start = column is RichTextBlock rtb ? rtb.ContentStart
                : ((RichTextBlockOverflow)column).ContentStart;
            if (start == null) return "";
            var end = start.GetPositionAtOffset(64, LogicalDirection.Forward);
            if (end == null || end.Offset <= start.Offset) return "";
            string text;
            var originalHighlight = source.SelectionHighlightColor;
            // 取样必须借 RichTextBlock 的选区来读文字，但读者可能正拖选着正文：
            // 直接 Select 会清掉他自己的选区（复制工具条随之消失），
            // 旧实现在 finally 里一律 Select(ContentStart, ContentStart) 并置
            // _hasTextSelection=false，等于每次翻页都强行取消读者的选择。
            // 这里先记下原选区，取样结束后原样恢复。
            var savedStart = source.SelectionStart;
            var savedEnd = source.SelectionEnd;
            bool hadSelection = savedStart != null && savedEnd != null &&
                                savedStart.Offset != savedEnd.Offset;
            try
            {
                // 取样期间把选中高亮设为透明：Select 只用于读文字，不应在页面上闪选区
                source.SelectionHighlightColor = _anchorSelectionBrush;
                source.Select(start, end);
                text = source.SelectedText ?? "";
            }
            finally
            {
                // 收起取样选区并恢复高亮；读者原有的选区原样放回
                try
                {
                    if (hadSelection && savedStart != null && savedEnd != null)
                        source.Select(savedStart, savedEnd);
                    else
                        source.Select(source.ContentStart, source.ContentStart);
                }
                catch { }
                source.SelectionHighlightColor = originalHighlight;
                if (!hadSelection) _hasTextSelection = false;
            }
            // 页首是图片/图形（对象替换符）时不能用文本锚点，否则会跳过这张图
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c)) continue;
                if (c == '\uFFFC' || char.IsControl(c)) return "";
                break;
            }
            return NormalizeAnchorText(text);
        }

        private static string NormalizeAnchorText(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new System.Text.StringBuilder(24);
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c) || char.IsControl(c) || c == '\uFFFC') continue;
                sb.Append(c);
                if (sb.Length >= 24) break;
            }
            return sb.Length >= 4 ? sb.ToString() : "";
        }

        /// <summary>在已解析的块里查找锚点片段；先按单段匹配，再处理页首文字跨段的情况。</summary>
        private static AnchorHit? FindAnchorInBlocks(List<Block> blocks, string snippet,
            int startIndex)
        {
            if (string.IsNullOrEmpty(snippet)) return null;
            var target = new System.Text.StringBuilder(snippet.Length);
            foreach (char c in snippet)
                if (!char.IsWhiteSpace(c)) target.Append(c);
            if (target.Length < 4) return null;
            var key = target.ToString();
            int from = Math.Max(0, startIndex);

            // 1) 单段内命中（绝大多数页）
            for (int bi = from; bi < blocks.Count; bi++)
            {
                if (blocks[bi] is not Paragraph p) continue;
                var text = new System.Text.StringBuilder(512);
                var map = new List<(int Block, int Char)>(512);
                AppendParagraphChars(p, bi, text, map);
                if (TrySearchAnchor(text, map, key) is { } hit) return hit;
            }

            // 2) 页首文字跨段：把相邻最多 3 段拼起来再找（页首恰好落在短段落末尾时）
            for (int bi = from; bi + 1 < blocks.Count; bi++)
            {
                if (blocks[bi] is not Paragraph) continue;
                var text = new System.Text.StringBuilder(512);
                var map = new List<(int Block, int Char)>(512);
                for (int k = 0; k < 3 && bi + k < blocks.Count; k++)
                {
                    if (blocks[bi + k] is Paragraph pk)
                        AppendParagraphChars(pk, bi + k, text, map);
                }
                if (TrySearchAnchor(text, map, key) is { } hit) return hit;
            }
            return null;
        }

        private static AnchorHit? TrySearchAnchor(System.Text.StringBuilder text,
            List<(int Block, int Char)> map, string target)
        {
            if (map.Count < target.Length) return null;
            // 去空白后的字符串与原文索引一一对应（图片对象符不参与匹配）
            var norm = new System.Text.StringBuilder(text.Length);
            var normMap = new List<int>(text.Length);
            for (int i = 0; i < text.Length; i++)
            {
                if (char.IsWhiteSpace(text[i]) || text[i] == '\uFFFC') continue;
                norm.Append(text[i]);
                normMap.Add(i);
            }
            int idx = norm.ToString().IndexOf(target, StringComparison.Ordinal);
            if (idx < 0) return null;
            var hit = map[normMap[idx]];
            return new AnchorHit(hit.Block, hit.Char);
        }

        /// <summary>把段落展平成字符流，同时记录每个字符在段落内的原始索引。</summary>
        private static void AppendParagraphChars(Paragraph p, int blockIndex,
            System.Text.StringBuilder text, List<(int Block, int Char)> map)
        {
            int local = 0;
            void Walk(Inline inline)
            {
                switch (inline)
                {
                    case Run run:
                        var s = run.Text ?? "";
                        for (int i = 0; i < s.Length; i++)
                        {
                            text.Append(s[i]);
                            map.Add((blockIndex, local++));
                        }
                        break;
                    case Span span:
                        foreach (var child in span.Inlines) Walk(child);
                        break;
                    case LineBreak:
                        text.Append('\n');
                        map.Add((blockIndex, local++));
                        break;
                    case InlineUIContainer:
                        text.Append('\uFFFC');
                        map.Add((blockIndex, local++));
                        break;
                }
            }
            foreach (var inline in p.Inlines) Walk(inline);
        }

        /// <summary>去掉锚点之前的全部内容，并把命中的段落从锚点处切成后缀，作为排版起点。
        /// 返回被裁掉块里包含的锚点名：它们的标记元素随段落一起离树，永远不会被
        /// 定位到页码，调用方要把它们登记为“排在排版起点之前”。</summary>
        private static List<string> TrimBlocksToAnchor(List<Block> blocks, AnchorHit hit, double colW,
            Dictionary<string, FrameworkElement>? anchors, out int removedVisibleChars)
        {
            var removedAnchorIds = new List<string>();
            removedVisibleChars = 0;
            if (blocks.Count == 0) return removedAnchorIds;
            int bi = Math.Clamp(hit.BlockIndex, 0, blocks.Count - 1);
            Dictionary<FrameworkElement, string>? markerNames = null;
            if (anchors is { Count: > 0 })
            {
                markerNames = new Dictionary<FrameworkElement, string>(anchors.Count);
                foreach (var kv in anchors) markerNames[kv.Value] = kv.Key;
            }

            // 命中点落在段落中间：必须从该字符处精确续排。
            // 旧实现整段保留、从段首开始排版，续排页会在顶部重新排一遍上一页的
            // 段落前半截：内容整体下移，章末可能因此多出一页——返回上一章的末页
            // 就变成了倒数第二页（trace 中 char=95 / char=62 的命中即此情形）。
            // 这里只删掉段落的内联前缀、保留段落对象本身，字体/行高/行内强调不变。
            if (hit.CharIndex > 0 && blocks[bi] is Paragraph anchorParagraph)
            {
                // 前缀里有图片等可见对象时不能精确裁：页首可能正是从这个对象开始，
                // 裁掉会缺图。退回整段保留（与原行为一致，宁可重复文字也不丢图）。
                int probe = hit.CharIndex;
                if (!HasVisibleObjectBeforeChar(anchorParagraph.Inlines, ref probe, markerNames))
                {
                    // 锚点前的纯图片段属于更早的页，保留会把图片重复排到续排页顶部
                    for (int i = 0; i < bi; i++)
                    {
                        removedVisibleChars += BlockVisibleTextLength(blocks[i]);
                        if (markerNames != null)
                            CollectAnchorNamesInBlock(blocks[i], markerNames, removedAnchorIds);
                    }
                    if (bi > 0) blocks.RemoveRange(0, bi);
                    // 段内被裁掉的前缀也算进偏移基数（按本页正文的同一套计数规则实测差值）
                    int lengthBeforeTrim = InlineTextLength(anchorParagraph.Inlines);
                    TrimParagraphPrefix(anchorParagraph.Inlines, hit.CharIndex,
                        markerNames, removedAnchorIds);
                    removedVisibleChars += Math.Max(0,
                        lengthBeforeTrim - InlineTextLength(anchorParagraph.Inlines));
                    // 续排的这半段在原文里是跨页的续行，不能套用段落首行缩进
                    anchorParagraph.TextIndent = 0;
                    // 段前距属于原段落的起点（在上一页），续排页首不应再占一次
                    anchorParagraph.Margin = new Thickness(anchorParagraph.Margin.Left, 0,
                        anchorParagraph.Margin.Right, anchorParagraph.Margin.Bottom);
                    return removedAnchorIds;
                }
            }

            // 命中点就是段首：整段保留与精确起点等价。
            // 页面顶部往往是纯图片段：锚点取自“第一段文字”，若把前面的图片一起裁掉，
            // 恢复出来的页面就会缺图（表现为顶部留白、图永远不显示）。
            // 保留紧邻锚点、连续的纯图片段（最多 6 个）。
            int keepStart = bi;
            int kept = 0;
            while (keepStart > 0 && kept < 6 && IsPureImageBlock(blocks[keepStart - 1], colW))
            {
                keepStart--;
                kept++;
            }
            if (keepStart > 0)
            {
                for (int i = 0; i < keepStart; i++)
                {
                    removedVisibleChars += BlockVisibleTextLength(blocks[i]);
                    if (markerNames != null)
                        CollectAnchorNamesInBlock(blocks[i], markerNames, removedAnchorIds);
                }
                blocks.RemoveRange(0, keepStart);
            }
            return removedAnchorIds;
        }

        /// <summary>锚点前缀（前 count 个字符）里是否含“可见对象”（图片等 InlineUIContainer）。
        /// 目录锚点标记是零尺寸 Border、且能在 markerNames 里查到，不算可见对象。
        /// 页面可能正是从这个对象开始（锚点文本取自它后面的第一段文字），
        /// 命中时不能按字符精确裁剪，否则会把页首图片裁掉。</summary>
        private static bool HasVisibleObjectBeforeChar(IList<Inline> inlines, ref int count,
            Dictionary<FrameworkElement, string>? markerNames)
        {
            foreach (var inline in inlines)
            {
                if (count <= 0) return false;
                switch (inline)
                {
                    case Run run:
                        count -= (run.Text ?? "").Length;
                        break;
                    case LineBreak:
                        count--;
                        break;
                    case InlineUIContainer container:
                        if (markerNames == null || container.Child is not FrameworkElement fe ||
                            !markerNames.ContainsKey(fe))
                            return true;
                        count--;
                        break;
                    case Span span:
                        if (HasVisibleObjectBeforeChar(span.Inlines, ref count, markerNames))
                            return true;
                        break;
                }
            }
            return false;
        }

        /// <summary>从段落开头精确删除 count 个字符：Run 文本、LineBreak、InlineUIContainer
        /// 各按 <see cref="AppendParagraphChars"/> 的计数规则计 1 个字符。
        /// 保留段落对象与剩余行内格式（Span/Hyperlink 只删内容、不重建）；
        /// 被删掉的锚点标记元素名收集到 removedAnchorIds，供调用方登记为“起点之前”。</summary>
        private static int TrimParagraphPrefix(IList<Inline> inlines, int count,
            Dictionary<FrameworkElement, string>? markerNames, List<string> removedAnchorIds)
        {
            int i = 0;
            while (i < inlines.Count && count > 0)
            {
                switch (inlines[i])
                {
                    case Run run:
                        var text = run.Text ?? "";
                        if (text.Length <= count)
                        {
                            count -= text.Length;
                            inlines.RemoveAt(i);
                        }
                        else
                        {
                            run.Text = text.Substring(count);
                            count = 0;
                        }
                        break;
                    case LineBreak:
                        count--;
                        inlines.RemoveAt(i);
                        break;
                    case InlineUIContainer container:
                        if (markerNames != null && container.Child is FrameworkElement fe &&
                            markerNames.TryGetValue(fe, out var name))
                            removedAnchorIds.Add(name);
                        count--;
                        inlines.RemoveAt(i);
                        break;
                    case Span span:
                    {
                        int beforeRecursion = count;
                        count = TrimParagraphPrefix(span.Inlines, count, markerNames, removedAnchorIds);
                        if (span.Inlines.Count == 0) inlines.RemoveAt(i);
                        // 递归没有推进（内部只有未知内联）：跳过它，避免原地死循环
                        else if (count == beforeRecursion) i++;
                        break;
                    }
                    default:
                        // 未知内联类型与 AppendParagraphChars 一致：不参与字符计数
                        i++;
                        break;
                }
            }
            return count;
        }

        /// <summary>取一个块里包含的锚点名（与锚点表里的标记元素做引用比对）。</summary>
        private static void CollectAnchorNamesInBlock(Block block,
            Dictionary<FrameworkElement, string> markerNames, List<string> target)
        {
            if (block is not Paragraph p) return;
            void Walk(Inline inline)
            {
                switch (inline)
                {
                    case InlineUIContainer container:
                        if (container.Child is FrameworkElement fe &&
                            markerNames.TryGetValue(fe, out var name))
                            target.Add(name);
                        break;
                    case Span span:
                        foreach (var child in span.Inlines) Walk(child);
                        break;
                }
            }
            foreach (var inline in p.Inlines) Walk(inline);
        }

        /// <summary>纯图片段（没有正文文字、只含插图元素）。</summary>
        private static bool IsPureImageBlock(Block block, double colW)
        {
            if (block is not Paragraph p) return false;
            if (HasTextInlines(p.Inlines)) return false;
            var info = GetAtomicBlockInfo(block, colW);
            return info.HasValue && ContainsImageElement(info.Value.Element);
        }

        private static bool HasTextInlines(System.Collections.Generic.IEnumerable<Inline> inlines)
        {
            foreach (var inline in inlines)
            {
                if (inline is Run run && !string.IsNullOrWhiteSpace(run.Text)) return true;
                if (inline is Span span && HasTextInlines(span.Inlines)) return true;
            }
            return false;
        }

        #endregion

        private static List<Block> NormalizeImageBlocks(IEnumerable<Block> blocks,
            double colW, double imageVGap)
        {
            var result = new List<Block>();
            foreach (var block in blocks)
            {
                if (block is not Paragraph p || !ContainsImageInline(p))
                {
                    result.Add(block);
                    continue;
                }

                // 快照后必须先从原段落摘除全部 Inline：WinUI 元素不允许同时挂在两个
                // InlineCollection 下，直接把仍属于原段落的 Inline 加入新段落会抛
                // COMException 0x800F1000（No installed components）导致整章排版失败
                var snapshot = p.Inlines.ToList();
                p.Inlines.Clear();
                var segment = new List<Inline>();
                // 等待挂载的锚点标记：不单独成行，挂到下一个真实段落首位
                var carry = new List<Inline>();
                bool firstSegment = true;
                // 本段是否夹有正文文字：只有“文字中间夹着小图”才保留行内排版，
                // 独占一段的图片（无论大小）一律拆为独立居中段，保持插图版式统一
                bool paragraphHasText = snapshot.Any(IsTextInline);

                void FlushText()
                {
                    if (segment.Count == 0) return;
                    // 紧邻图片的 <br> 在图片拆出后残留在文字段首/尾，只会渲染出
                    // 空行（如 “<img><br>图注” 拆段后图注上方多一空行），去掉
                    while (segment.Count > 0 && segment[0] is LineBreak)
                        segment.RemoveAt(0);
                    while (segment.Count > 0 && segment[^1] is LineBreak)
                        segment.RemoveAt(segment.Count - 1);
                    if (segment.Count == 0) return;
                    // 图片拆出后残留的纯空白/纯锚点标记片段不成段：
                    // 空白直接丢弃；锚点标记随身携带，挂到下一个真实段落上，
                    // 否则会在图片旁产生一整行看不见的空行
                    if (segment.All(IsBlankRunOrMarker))
                    {
                        carry.AddRange(segment.Where(inl =>
                            inl is InlineUIContainer { Child: Border }));
                        segment.Clear();
                        return;
                    }
                    var np = new Paragraph
                    {
                        FontSize = p.FontSize,
                        FontFamily = p.FontFamily,
                        FontStretch = p.FontStretch,
                        FontStyle = p.FontStyle,
                        FontWeight = p.FontWeight,
                        LineHeight = p.LineHeight,
                        // 段内保留了行内小图：行盒必须能随图片高度增长（MaxHeight），
                        // 固定行高会把高出的一行裁掉（与注音块同一机制）
                        LineStackingStrategy = segment.Any(inl =>
                                inl is InlineUIContainer { Child: Image })
                            ? LineStackingStrategy.MaxHeight
                            : p.LineStackingStrategy,
                        TextAlignment = p.TextAlignment,
                        // 图片前的首段保留原首行缩进，图片后的续段不再缩进
                        TextIndent = firstSegment ? p.TextIndent : 0,
                        Margin = p.Margin
                    };
                    // 前景只能“有值才设”：赋 null 会清空从 RichTextBlock 继承的前景，
                    // 拆段后的文字照常占位却不绘制（整段内容“消失”）
                    CopyExplicitForeground(p, np);
                    foreach (var inl in carry) np.Inlines.Add(inl);
                    carry.Clear();
                    foreach (var inl in segment) np.Inlines.Add(inl);
                    result.Add(np);
                    segment.Clear();
                }

                for (int si = 0; si < snapshot.Count; si++)
                {
                    var inline = snapshot[si];
                    if (inline is InlineUIContainer { Child: Image img } container &&
                        ShouldExtractImage(img, p, colW, paragraphHasText, snapshot, si))
                    {
                        FlushText();
                        firstSegment = false;
                        var imageParagraph = new Paragraph
                        {
                            TextAlignment = TextAlignment.Center,
                            TextIndent = 0,
                            // 上下留出呼吸间距：图片紧贴文字显得局促
                            Margin = new Thickness(0, imageVGap, 0, imageVGap),
                            // 关键：行高随图片真实高度，页尾放不下时整图移到下一页开头
                            LineStackingStrategy = LineStackingStrategy.MaxHeight
                        };
                        // MaxHeight 只是“取行内最大”，必须同时把 LineHeight 撑到图片高度，
                        // 行盒才会真的等于图片高、成为不可分割整体；否则 WinUI 退回普通
                        // 字体行高，图片就会在栏底被切掉一半（溢出屏幕）。
                        double extractImgH = img.Height;
                        if (!double.IsNaN(extractImgH) && extractImgH > 0)
                            imageParagraph.LineHeight = extractImgH;
                        // 锚点标记并入图片段首位：1×1 不占位，锚点仍指向图片位置
                        foreach (var m in carry) imageParagraph.Inlines.Add(m);
                        carry.Clear();
                        imageParagraph.Inlines.Add(container);
                        result.Add(imageParagraph);
                    }
                    else
                    {
                        segment.Add(inline);
                    }
                }
                FlushText();
                // 收尾的锚点标记（如图片后的行内 id）：挂到本段最后一个段落末尾
                if (carry.Count > 0)
                {
                    if (result.Count > 0 && result[^1] is Paragraph last)
                    {
                        foreach (var m in carry) last.Inlines.Add(m);
                    }
                    else
                    {
                        var markerParagraph = new Paragraph
                        {
                            FontSize = p.FontSize,
                            LineHeight = p.LineHeight,
                            LineStackingStrategy = LineStackingStrategy.MaxHeight,
                            TextIndent = 0,
                            Margin = new Thickness(0)
                        };
                        foreach (var m in carry) markerParagraph.Inlines.Add(m);
                        result.Add(markerParagraph);
                    }
                }
            }
            CenterTextBetweenImages(result);
            return result;
        }

        /// <summary>夹在两张独立插图之间的短文本（图注/作者行）的最大可见字符数。</summary>
        private const int MaxCaptionChars = 20;

        /// <summary>
        /// 把夹在两张独立插图之间的短文本（图注、作者行、题花下的署名等）
        /// 改为居中：本引擎的插图一律居中成段（MakeImageBlock / 拆图路径都强制
        /// Center），若其间的短句仍靠左，就会出现“图居中、字靠左”的断裂版式，
        /// 与原书排版不符。
        /// 保护条件（避免误伤正文）：
        ///  · 只收可见文本 ≤ <see cref="MaxCaptionChars"/> 的短句——正文段远长于此；
        ///  · 作者显式居右 / 居中 / 两端对齐的段落不动（两端对齐即正文信号）；
        ///  · 章节首尾、只有单侧邻图的段落不动（不构成“夹在两图之间”）。
        /// </summary>
        private static void CenterTextBetweenImages(List<Block> blocks)
        {
            for (int i = 1; i < blocks.Count - 1; i++)
            {
                if (blocks[i] is not Paragraph tp) continue;
                // 只处理“未显式指定对齐”的段落（默认左对齐）；Justify 视为正文
                if (tp.TextAlignment is not TextAlignment.Left) continue;
                if (!IsStandaloneImageParagraph(blocks[i - 1])) continue;
                if (!IsStandaloneImageParagraph(blocks[i + 1])) continue;
                int len = VisibleTextLength(tp);
                if (len == 0 || len > MaxCaptionChars) continue;
                tp.TextAlignment = TextAlignment.Center;
                tp.TextIndent = 0;
            }
        }

        /// <summary>段落是否是“独立插图段”：只含图片（可含 1×1 锚点标记），无正文文字。</summary>
        private static bool IsStandaloneImageParagraph(Block b)
        {
            if (b is not Paragraph p) return false;
            bool hasImage = false;
            foreach (var inl in p.Inlines)
            {
                switch (inl)
                {
                    case Run r when !string.IsNullOrWhiteSpace(r.Text):
                        return false; // 含正文：流动块
                    case InlineUIContainer { Child: Image }:
                        hasImage = true;
                        break;
                    case InlineUIContainer { Child: Border }:
                        break; // 锚点标记不占位
                    case LineBreak:
                        break;
                    default:
                        return false;
                }
            }
            return hasImage;
        }

        /// <summary>段落可见文本长度（各 Run 文本合计，含超链接里的文字）。</summary>
        private static int VisibleTextLength(Paragraph p)
        {
            int n = 0;
            foreach (var inl in p.Inlines)
            {
                if (inl is Run r) { n += r.Text.Trim().Length; continue; }
                if (inl is not Span) continue;
                var sb = new System.Text.StringBuilder();
                AppendInlineText(inl, sb);
                n += sb.ToString().Trim().Length;
            }
            return n;
        }

        /// <summary>
        /// 判断行内图片是否应拆成独立段落：
        /// · 独占一段的图片（段落中没有正文文字）一律拆出，保持插图版式统一；
        /// · 文字行中间的小图（高度 ≤ 1.6em）保留行内，避免一行文字被居中图标劈断；
        /// · 超过 1.6em 或本行可用宽度（栏宽扣首行缩进与段落边距）放不下的图拆出；
        /// · 居中段落首/尾的装饰图（题花、分隔点、标题下的圆点等）拆出：文字只在
        ///   它的一侧，它并不是“文字行中间的小图”。留在行内会让标题行变成“文+图”
        ///   混合行——WinUI 对含 InlineUIContainer 的行不按 TextAlignment 居中
        ///   （实测按左对齐排），标题会莫名靠左；拆出后标题恢复纯文字行（正常居中），
        ///   图注/署名也重新形成“两图夹一文字”的格局，被居中逻辑照顾到。
        ///   仅对居中段落生效：正文段（左/两端对齐）行尾的行内小图（如 5px 间距条）
        ///   保持行内才与浏览器排版一致。
        /// </summary>
        private static bool ShouldExtractImage(Image img, Paragraph p,
            double colW, bool paragraphHasText, IReadOnlyList<Inline> snapshot, int index)
        {
            if (!paragraphHasText) return true;
            double em = p.FontSize > 0 ? p.FontSize : 14;
            double h = double.IsNaN(img.Height) ? double.PositiveInfinity : img.Height;
            double w = double.IsNaN(img.Width) ? 0 : img.Width;
            double avail = colW - p.TextIndent - p.Margin.Left - p.Margin.Right;
            // 解析阶段标记为“作者行内意图”的段首/段尾图片（问答框小头像、题花等）：
            // 它属于这一行文字，只要高度在 4.5em 以内且宽度放得下，就保留行内，
            // 绝不能拆成“图上文下”的独立插图段。
            if ((img.Tag as string) == XhtmlBlockParser.InlineImageIntent &&
                h <= em * 4.5 && (avail <= 8 || w <= avail))
                return false;
            if (h > em * 1.6) return true;
            if (avail > 8 && w > avail) return true;
            // 居中段落首/尾的装饰图独占一行；正文段的边界小图留在行内
            if (p.TextAlignment == TextAlignment.Center &&
                (!HasTextOnSide(snapshot, index, before: true) ||
                 !HasTextOnSide(snapshot, index, before: false)))
                return true;
            return false;
        }

        /// <summary>图片某一侧是否夹有正文文字（纯空白 Run 与 1×1 锚点标记不算文字）。</summary>
        private static bool HasTextOnSide(IReadOnlyList<Inline> inlines, int index, bool before)
        {
            if (before)
            {
                for (int i = index - 1; i >= 0; i--)
                    if (IsTextInline(inlines[i])) return true;
                return false;
            }
            for (int i = index + 1; i < inlines.Count; i++)
                if (IsTextInline(inlines[i])) return true;
            return false;
        }

        /// <summary>行内元素是否是正文文字（非空白 Run，或包着文字的超链接 / Span）。
        /// Hyperlink 派生自 Span、本身不是 Run：只看 Run 会把「整段都是链接」的段落
        /// （书内目录页条目、脚注行）判成没有文字。</summary>
        private static bool IsTextInline(Inline inl)
        {
            if (inl is Run r) return !string.IsNullOrWhiteSpace(r.Text);
            if (inl is Span s)
                foreach (var child in s.Inlines)
                    if (IsTextInline(child)) return true;
            return false;
        }

        /// <summary>把行内元素的文字（含超链接里的文字）追加到缓冲区。</summary>
        private static void AppendInlineText(Inline inl, System.Text.StringBuilder sb)
        {
            if (inl is Run r) { sb.Append(r.Text); return; }
            if (inl is Span s)
                foreach (var child in s.Inlines) AppendInlineText(child, sb);
        }

        private static bool ContainsImageInline(Paragraph p)
        {
            foreach (var inline in p.Inlines)
                if (inline is InlineUIContainer { Child: Image }) return true;
            return false;
        }

        /// <summary>空白 Run 或 1×1 锚点标记（全透明 Border 的行内容器）。</summary>
        private static bool IsBlankRunOrMarker(Inline inline) =>
            inline is Run r && string.IsNullOrWhiteSpace(r.Text) ||
            inline is InlineUIContainer { Child: Border };

        /// <summary>一个连续排版段：段内 Block 通过 RichTextBlock 溢出链自然按行流动；
        /// 段与段之间在栏边界断开，下一段从新栏（必要时新页）开头排。</summary>
        private sealed class LayoutSegment
        {
            public RichTextBlock Source = null!;
            public List<FrameworkElement> Columns = new();
            /// <summary>
            /// 本段内全部待延迟解码的 Image 元素（建段时按块收集）。
            /// 用于「图片 → 页码」建页时直接记账：段内图片记到段首页码，
            /// 不必等挂树后再沿视觉树上溯定位（上溯失败会退化为整章解码）。
            /// </summary>
            public List<Image> Images = new();
            public bool BreakBefore;
            /// <summary>
            /// 本段必须从“新页首栏”开始，而不是本页剩余的右栏。
            /// 用于整表能在一页内排完、但当前栏剩余空间放不下首行带的多行带表格：
            /// 若从剩余右栏开始，后续行带会被挤到下一页，出现“一行一页 + 页底大片留白”。
            /// </summary>
            public bool NewPage;
            /// <summary>
            /// 自上次 Extend 之后又追加了新内容。为 true 时才需要重排整条溢出链。
            /// </summary>
            public bool Dirty = true;
            /// <summary>本段首栏所在页（-1=尚未建页）：建页时写入，之后不再变化。
            /// 段内插图统一记账到它，也供图片解码按页筛选。</summary>
            public int FirstPage = -1;
            /// <summary>Images 中已记账过页码的数量：段只在尾部追加内容，据此增量记账。</summary>
            public int ImagesAccounted;
        }

        /// <summary>图片与栏底之间的安全余量，避免亚像素取整导致图片底边压线/被裁。</summary>
        private const double ImageFitEpsilon = 4;

        /// <summary>分页流式状态：PrefixMode=true 时按批延展溢出链（首屏快速路径）。</summary>
        private sealed class LayoutStreamState
        {
            public bool PrefixMode;
            /// <summary>PrefixMode 下每累积多少个文本块才延展一次溢出链。
            /// 旧实现逐块 Extend + 整链实测，目标页靠后时要处理上百个块，
            /// 每个块都重排 1~N 栏，纯文字章节打开因此呈 O(n²) 增长。
            /// 只有真正需要产出一页（或接近栏底要做孤行判断）时才延展。</summary>
            public int PrefixBlocksPerExtend = 2;
            public int PrefixBlocksSinceExtend;
            /// <summary>读者已翻到已排内容末尾在等新页：请排版流在下个块后立刻延展一次。
            /// 批量模式下页数只在图片/表格与章末才增长，不置位时「只等一页」会退化成
            /// 「等整章排完」。只在有人等待时置位，正常阅读的排版结果不受影响。</summary>
            public bool ForceExtend;
            /// <summary>触发了 8000 栏防御上限：本章剩余内容被截断，需要提示用户
            /// （分页模式无法表示更多栏，滚动模式可以完整呈现）。</summary>
            public bool Truncated;
        }

        /// <summary>
        /// 可恢复的分页流：每处理完一个块就 yield 一次，调用方可以随时停下来
        /// 组装/显示已经产生的栏（首屏路径），然后再驱动同一个枚举器把余下章节排完。
        /// 枚举器内部保存了全部排版状态（当前段、记账高度、探针模式等），
        /// 不需要像旧实现那样等整章排完才能拿到第一页。
        /// </summary>
        private async IAsyncEnumerable<bool> BuildLayoutSegmentsStreamAsync(
            List<Block> blocks, double colW, double colH, int columnsPerPage,
            Brush fgBrush, ReaderSettings settings, List<LayoutSegment> segments,
            LayoutStreamState streamState, [EnumeratorCancellation] CancellationToken ct,
            Func<CancellationToken, Task<bool>>? fillMore = null)
        {
            var measureSize = new Windows.Foundation.Size(colW, colH);
            // 本轮排版从头开始：复位「段落 → 章节正文偏移」记账（标记据此复原）
            ResetTextMarkMap(blocks);
            // 分页栏数硬上限：必须按“总栏数”判断，而不是每次延展各给 8000 栏。
            // 旧实现每轮 ExtendAsync 都允许再建 8000 栏，触顶后继续排下一批块时会
            // 再翻一倍，既违背“防御上限”的初衷，也会把内存推到不可控。
            const int MaxLayoutColumns = 8000;
            // 分页测量（Measure/Arrange 全链）也是 UI 线程同步重活，注音章节
            // 栏数很多时可能连续占用数百毫秒，按与解析相同的节奏周期让位。
            // 16ms 让位一次：翻页点击最多等一帧半，不会出现“卡好一会”的观感。
            long lastPump = Environment.TickCount64;
            async Task PumpIfNeededAsync()
            {
                long now = Environment.TickCount64;
                if (now - lastPump >= 16)
                {
                    lastPump = now;
                    await Task.Yield();
                }
            }

            LayoutSegment StartSegment(bool breakBefore)
            {
                var rtb = new RichTextBlock
                {
                    Width = colW,
                    Height = colH,
                    Foreground = fgBrush,
                    // 同一字体族全书共享一个 FontFamily 实例（图片多的章节会建大量段）
                    FontFamily = FontFamilyCache.Get(settings.FontFamilyName),
                    FontSize = settings.FontSize,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true
                };
                // 正文右键菜单：把默认菜单换成带「标记」的原生菜单，
                // 同时跟踪选区状态（左键拖选文字到底部时据此屏蔽底栏）
                AttachTextMarkMenu(rtb);
                // 笔记：每一栏（含后续溢出栏）都要能点开卡片
                AttachTextNoteInteraction(rtb);
                rtb.Measure(measureSize);
                rtb.Arrange(new Windows.Foundation.Rect(0, 0, colW, colH));
                var seg = new LayoutSegment { Source = rtb, BreakBefore = breakBefore };
                seg.Columns.Add(rtb);
                segments.Add(seg);
                return seg;
            }

            // 追加内容后延展溢出链，直到最后一栏不再有溢出内容。
            // 长章节末尾可能一次新建几十个溢出栏（每栏都触发布局），是分页阶段
            // 最长的同步突发：循环内按 40ms 预算让出 UI 线程，转圈才能持续转动。
            async Task ExtendAsync(LayoutSegment seg)
            {
                // 自上次延展后没有新增内容：各栏溢出状态仍是最新，无需重排整条链。
                // （连续插图之间没有正文时，这里能省掉一整轮全链 Measure/Arrange）
                if (!seg.Dirty) return;
                // 已经触顶截断：再追加的正文注定不可见，继续整链重排（最多 8000 栏）
                // 只会让每批解析都付出一次 O(栏数) 的 Measure，直接停止延展。
                if (streamState.Truncated)
                {
                    seg.Dirty = false;
                    // 复位批次计数，避免后续每个块都因为计数达标而再进来一次空调用。
                    streamState.PrefixBlocksSinceExtend = 0;
                    return;
                }

                // 必须从首栏开始逐栏重排：新内容一律追加到 Source（首栏）的块集合里，
                // 只 Measure 尾栏时引擎看不到首栏的新块——文字/图片会停留在旧分流位置，
                // 排到栏高之外被裁掉（HasOverflowContent 仍为 false，不再生成溢出栏），
                // 表现为整段、整节内容凭空消失。上游栏虽已排满，但加分栏是逐栏串行的，
                // 任何上游栏的溢出范围变化都会向下游传递，不能只重排末栏。
                for (int i = 0; i < seg.Columns.Count; i++)
                {
                    if ((i & 7) == 0) ct.ThrowIfCancellationRequested();
                    var c = seg.Columns[i];
                    c.Measure(measureSize);
                    c.Arrange(new Windows.Foundation.Rect(0, 0, colW, colH));
                    // 长章节的溢出链可达几十上百栏：逐栏测量本身就可能连续占用
                    // 数百毫秒。每两栏让位一次，翻页点击不必等整条链重排完。
                    if ((i & 1) == 1) await PumpIfNeededAsync();
                }
                await PumpIfNeededAsync();
                int guard = 0;
                while (HasOverflow(seg.Columns[^1]) && seg.Columns.Count < MaxLayoutColumns)
                {
                    // 后台预分页/切章取消时，不必等整条溢出链跑完才让路。
                    if ((guard++ & 1) == 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        await PumpIfNeededAsync();
                    }
                    var last = seg.Columns[^1];
                    var overflow = new RichTextBlockOverflow { Width = colW, Height = colH };
                    LinkOverflow(last, overflow);
                    // 溢出栏同样承载正文：补上笔记的轻点命中（只在真实入栏的溢出元素上挂，
                    // 下方二分测量用的探针栏不入树，不需要）
                    AttachTextNoteInteraction(overflow);
                    overflow.Measure(measureSize);
                    overflow.Arrange(new Windows.Foundation.Rect(0, 0, colW, colH));
                    seg.Columns.Add(overflow);
                }
                if (HasOverflow(seg.Columns[^1]))
                {
                    // 8000 栏是防御性上限（正常章节远达不到，约合 300 万字符以上）；
                    // 真的触顶说明章节异常，留下诊断记录，避免静默截断后无从排查。
                    // 同时置位截断标记：排版结束后提示用户切滚动模式，内容仍可完整阅读。
                    streamState.Truncated = true;
                    App.Trace($"ExtendAsync: 分页达到 {MaxLayoutColumns} 栏上限，本章剩余内容被截断");
                }
                seg.Dirty = false;
                streamState.PrefixBlocksSinceExtend = 0;
            }

            /// <summary>
            /// 实测当前段最后一栏已用高度：把该栏高度临时放开（Auto + 无界可用高度），
            /// 让它把上游溢出的剩余内容全部吸进来，此时 DesiredSize.Height 即本栏已用高度。
            /// 旧实现是收缩栏高做二分找溢出临界点，每栏要 ~27~48 次整栏文本重排；
            /// 本实现只需 1~2 次，图多的章节可省下数量级的排版时间。
            /// 结果不可信（NaN/无穷/非正）时自动回退到二分探针法，保证排版结果不变。
            /// </summary>
            double MeasureLastColumnUnbounded(LayoutSegment seg)
            {
                var last = seg.Columns[^1];
                double saved = last.Height;
                try
                {
                    last.Height = double.NaN;
                    last.Measure(new Windows.Foundation.Size(colW, double.PositiveInfinity));
                    double used = last.DesiredSize.Height;
                    if (double.IsNaN(used) || double.IsInfinity(used) || used <= 0)
                        return -1; // 触发回退
                    return used > colH ? colH : used;
                }
                finally
                {
                    // 末栏可能被孤行保护收窄过：恢复/排布必须使用它实际的高度，
                    // 与 MeasureLastColumnUsedByProbe 的 maxH 口径一致。若这里仍按
                    // 满栏高 Arrange，收窄状态会被悄悄撑回去，孤行保护失效。
                    last.Height = saved;
                    double restoreH = double.IsNaN(saved) ? colH : Math.Min(colH, saved);
                    last.Measure(measureSize);
                    last.Arrange(new Windows.Foundation.Rect(0, 0, colW, restoreH));
                }
            }

            // 兜底：高度可变的探针栏二分测量——当前段最后一栏内容实际占用的高度。
            // 收缩最后一栏高度为 h，直接读该栏自己的 HasOverflowContent 判断是否装不下
            // （不能读探针的 HasOverflowContent：少量溢出文字在探针里放得下时它会是
            // false，探针只作为溢出目标存在，让布局引擎真正完成分流）。
            // 起始下界用记账得到的 usedEstimate（已证实的占用下限），可省掉约一半迭代。
            double MeasureLastColumnUsedByProbe(LayoutSegment seg, double knownLowerBound)
            {
                var last = seg.Columns[^1];
                var probe = new RichTextBlockOverflow { Width = colW, Height = colH };
                LinkOverflow(last, probe);

                // 该栏可能被“孤行保护”收窄过：二分上限取它的实际高度。若仍按 colH 测，
                // 测量过程会把收窄的栏撑回满高，已经推到下一栏的那些行会被拉回来。
                double maxH = double.IsNaN(last.Height) ? colH : Math.Min(colH, last.Height);
                double lo = Math.Max(0, Math.Min(knownLowerBound, maxH));
                double hi = maxH;
                ApplyLastHeight(last, probe, hi);
                if (HasOverflow(last))
                {
                    // 满栏高仍溢出说明链还没延展够：按“整栏占满”处理，强制避让
                    LinkOverflow(last, null);
                    return maxH;
                }
                // 8px 精度足以支撑 ImageFitEpsilon 级别的判定，继续二分收益极低；
                // 有记账下界加持时通常 3~4 次即收敛。
                for (int i = 0; i < 16; i++)
                {
                    double mid = (lo + hi) / 2;
                    ApplyLastHeight(last, probe, mid);
                    if (HasOverflow(last)) lo = mid;
                    else hi = mid;
                    if (hi - lo < 8) break;
                }

                // 还原该栏原高度并断开探针，恢复该段内容的最终布局
                ApplyLastHeight(last, probe, maxH);
                LinkOverflow(last, null);
                last.Measure(measureSize);
                last.Arrange(new Windows.Foundation.Rect(0, 0, colW, maxH));
                return hi;
            }

            // 自校正：本章首次实测同时跑一遍二分探针法比对，偏差超过 8px 则
            // 整章回退到探针法——换用无界测量不会改变任何既有排版结果。
            bool probeOnly = false;
            bool verified = false;
            const double ProbeVerifyTolerance = 8;

            /// <summary>当前段最后一栏已用高度（无界实测，不可信时回退二分探针法）。</summary>
            double MeasureLastColumnUsed(LayoutSegment seg, double knownLowerBound)
            {
                if (probeOnly) return MeasureLastColumnUsedByProbe(seg, knownLowerBound);
                double fast = MeasureLastColumnUnbounded(seg);
                if (!verified)
                {
                    verified = true;
                    double probe = MeasureLastColumnUsedByProbe(seg, knownLowerBound);
                    if (Math.Abs(probe - fast) > ProbeVerifyTolerance)
                    {
                        probeOnly = true;
                        return probe;
                    }
                }
                return fast < 0 ? MeasureLastColumnUsedByProbe(seg, knownLowerBound) : fast;
            }

            void ApplyLastHeight(FrameworkElement last, RichTextBlockOverflow probe, double h)
            {
                last.Height = h;
                last.Measure(new Windows.Foundation.Size(colW, h));
                last.Arrange(new Windows.Foundation.Rect(0, 0, colW, h));
                // 探针必须参与布局，溢出分流才会真实发生
                probe.Measure(measureSize);
                probe.Arrange(new Windows.Foundation.Rect(0, 0, colW, colH));
                // 再重排一次 last：探针布局后回读 HasOverflowContent 才是最终状态
                last.Measure(new Windows.Foundation.Size(colW, h));
                last.Arrange(new Windows.Foundation.Rect(0, 0, colW, h));
            }

            // —— 孤行/孤字保护的离屏探针 ——
            // 复用同一个空 RichTextBlock：每次只放一个文本块，按真实栏宽、无界高度实测
            // 它在这个栏里占掉多少高度，测完立即取出（同一个 Block 不能同时挂在两个
            // RichTextBlock 上，否则渲染成空白）。
            RichTextBlock? blockProbe = null;

            /// <summary>
            /// 单个文本块在栏内占用的高度。返回 Flow = 含段距（栏高记账用）、
            /// Content = 只含文本自身（换算行数用——段距不是行，混进去会多算一行）。
            /// 测量时把上下段距清零、结果再补回：引擎的 DesiredSize 是否已含段距
            /// 没有稳定约定，这样取到的恒是「文本自身高度」，两边都不会多算或漏算
            /// （左右边距保留——它决定折行宽度）。
            /// </summary>
            (double Flow, double Content) MeasureFlowHeight(Block block)
            {
                // 同一章重复分页时段落内容不变：命中缓存就跳过整次离屏 Measure。
                // 键存指纹的散列而不是指纹字符串本身：指纹包含整段正文，
                // 静态缓存若直接持有字符串会把已读章节的全文长期留在内存里。
                var fingerprint = XhtmlBlockParser.GetParagraphFingerprint(block);
                FlowHeightKey? key = string.IsNullOrEmpty(fingerprint)
                    ? null
                    : new FlowHeightKey(HashFingerprint(fingerprint), fingerprint.Length,
                        Math.Round(colW, 3),
                        Math.Round(settings.FontSize, 3),
                        settings.FontFamilyName,
                        Math.Round(settings.LineSpacing, 3));
                if (key != null)
                {
                    lock (FlowHeightGate)
                        if (FlowHeightCache.TryGet(key.Value, out var hit)) return hit;
                }

                Thickness saved = default;
                bool marginCleared = false;
                try
                {
                    if (block is Paragraph p)
                    {
                        saved = p.Margin;
                        p.Margin = new Thickness(saved.Left, 0, saved.Right, 0);
                        marginCleared = true;
                    }
                    blockProbe ??= new RichTextBlock
                    {
                        Width = colW,
                        Foreground = fgBrush,
                        FontFamily = FontFamilyCache.Get(settings.FontFamilyName),
                        FontSize = settings.FontSize,
                        TextWrapping = TextWrapping.Wrap
                    };
                    blockProbe.Blocks.Clear();
                    blockProbe.Blocks.Add(block);
                    blockProbe.Measure(new Windows.Foundation.Size(colW, double.PositiveInfinity));
                    double content = blockProbe.DesiredSize.Height;
                    var result = (content + saved.Top + saved.Bottom, content);
                    if (key != null)
                    {
                        lock (FlowHeightGate)
                            FlowHeightCache.Set(key.Value, result.Item1, result.Item2);
                    }
                    return result;
                }
                finally
                {
                    // 成功与异常路径都要把段落摘出探针并恢复段距：同一个 Block
                    // 不能同时挂在两个 RichTextBlock 上（会渲染成空白），
                    // 残留的 Margin=0 也会改变后续真实排版。
                    try { blockProbe?.Blocks.Clear(); } catch { }
                    if (marginCleared && block is Paragraph measured) measured.Margin = saved;
                }
            }

            /// <summary>块的行高。解析层给每个段落都显式设了 LineHeight + BlockLineHeight
            /// 行堆叠策略，所以「块高 ÷ 行高」就是它要占几行；个别未设的按字号×行距兜底。</summary>
            double LineHeightOf(Block block)
            {
                if (block is Paragraph p)
                {
                    if (!double.IsNaN(p.LineHeight) && p.LineHeight > 0) return p.LineHeight;
                    double fs = !double.IsNaN(p.FontSize) && p.FontSize > 0 ? p.FontSize : settings.FontSize;
                    return fs * settings.LineSpacing;
                }
                return settings.FontSize * settings.LineSpacing;
            }

            /// <summary>
            /// 从 index 起，把同一张表的连续行带按“逐栏贪心装填”预演一遍：
            /// 返回该表需要几栏才排得完。用于判断整表能否在一页（全部栏）内放下：
            /// 能放下时，当前栏放不下的首行带应整表挪到新页，而不是孤零零占住本页右栏、
            /// 让后续行带散落到下一页；放不下时，本页右栏先排满更省页。
            /// </summary>
            int TableRunColumns(List<Block> list, int index, TableBandInfo first)
            {
                int cols = 1;
                double used = 0;
                for (int i = index; i < list.Count; i++)
                {
                    if (GetTableBandInfo(list[i]) is not { } bandInfo ||
                        !ReferenceEquals(bandInfo.TableKey, first.TableKey))
                        break;
                    if (GetAtomicBlockInfo(list[i], colW) is not { } blockInfo)
                        break;
                    double h = blockInfo.Height;
                    if (used > 0 && used + h + ImageFitEpsilon > colH)
                    {
                        cols++;
                        used = 0;
                    }
                    used += h;
                }
                return cols;
            }

            // 文本块只累积、不逐块重排（O(n²) 性能杀手）；仅在遇到图片或章节末尾
            // 时才 Extend 一次，让溢出链完成分流。
            var current = StartSegment(false);
            // 当前栏“已放置原子块（图片/表格）”的累计高度记账。
            // 不能只靠 MeasureLastColumnUsed：二分探针法对纯文本可靠，但栏内一旦含有
            // InlineUIContainer（图片），栏高收缩时图片不产生文本式溢出标志，实测值会
            // 偏小甚至接近 0——会导致连续两张图片时第二张被误判“放得下”而挤进同一栏。
            // 因此用“记账高度 + 实测高度取 max”：记账保证图片/表格高度绝不漏算，
            // 实测负责补上其间文字占用的高度。
            double usedEstimate = 0;
            // 本轮分页里已经自适应重建过的表格：同一张表只允许重建一次。
            // 重建结果本身不能再自适应，正常流程下不会重复；此集合作为兜底，
            // 防止任何扫描/替换异常导致同一张表被反复重建、blocks 无限增长。
            var adaptedTables = new HashSet<object>();
            // 记账对应的栏元素：溢出链中途长出新栏时，旧栏的占用记账立即作废。
            // 不归零会拿着旧栏（可能接近占满）的账去卡全新一栏——下一个图片被
            // 过早挤到新一页，当前栏底部却留着一大片空白，图文排版出现断裂感。
            FrameworkElement? accountedColumn = null;
            // 自上次记账以来是否又往当前段追加了文字块。为 false 时说明本栏
            // 自上次实测/记账后只放过固定尺寸的原子块（图片/表格）——栏已用高度
            // 就是记账值，无需再跑整链无界 Measure/探针实测（图多章节分页阶段
            // 最大的热点：「一张图一栏」时每张图都要实测一轮）。
            bool textSinceAccount = false;

            // —— 孤行/孤字保护用的“当前栏已用高度”模型 ——
            // 文本块按离屏实测高度累加，图片/表格按记账高度累加；每次整链实测
            // （图片前的 MeasureLastColumnUsed）后以实测值校准。
            // 它只回答一个问题：「再追加这一块，会不会正好在栏底把一段切开」，
            // 判断偏一行以内不影响观感，也不会丢内容，所以不必为它逐块重排整链。
            double columnUsed = 0;
            // columnUsed 对应的那一栏（真实溢出链的末栏）。只有模型与真实末栏对得上时
            // 才敢按模型去收窄栏高——否则会把已经排满的旧栏压短，切出新的孤行。
            FrameworkElement? modeledColumn = current.Columns[0];
            // 最近一次被“收紧一行”的栏：同一栏只收紧一次，避免连续几块把同一栏反复压短。
            FrameworkElement? guardedColumn = null;
            // 段末孤行：切走后只剩末行翻到下一栏时，最多允许本栏先空出几行再整段顺延。
            // 空行再多就不如让它自然断栏（超长段落本来就要跨栏）。
            const int WidowMaxFitLines = 2;
            // 孤行保护要求“模型”与真实末栏同步：每跨一栏就延展一次溢出链把模型校准过来。
            // 链还很短时这点成本可以忽略；超过这个栏数后停止延展，退回原来的批量排版
            // 速度——超长章节的打开时间优先，宁可页底退化成自然断行。
            const int OrphanGuardMaxColumns = 40;

            // 索引式遍历：流式解析会在排版过程中向 blocks 尾部追加新段落，
            // 排完当前批后自动续上；解析彻底结束时才退出循环。
            int blockIndex = 0;
            while (true)
            {
                while (blockIndex >= blocks.Count && fillMore != null)
                {
                    if (!await fillMore(ct)) { fillMore = null; break; }
                }
                if (blockIndex >= blocks.Count) break;
                // 上一轮 ExtendAsync 已触顶截断：继续把后续块加进 Source 只会
                // 构造永远不会进入布局的可视对象，白白增加内存与记账开销。
                if (streamState.Truncated) break;
                var block = blocks[blockIndex];
                if (ct.IsCancellationRequested) break;
                // 逐块检查让位预算（无 await 时 PumpIfNeededAsync 同步完成，开销极小）
                await PumpIfNeededAsync();

                var atomic = GetAtomicBlockInfo(block, colW);
                if (atomic.HasValue)
                {
                    var info = atomic.Value;
                    // 该块是否会落在“完全空白的新段首栏”：新段里没有任何前文，
                    // 块若仍排不进首栏，首栏就会整栏空白
                    bool segmentEmpty = current.Source.Blocks.Count == 0;
                    double used;
                    if (segmentEmpty && current.Columns.Count == 1)
                    {
                        // 全新空段的首栏：没有任何内容可延展，已用高度必然是 0，
                        // 无需再跑一轮整链重排 + 两次整链实测（实测对空栏恒返回 0）。
                        // 插图密集的章节里“一张图独占一栏”是最常见形态，这里直接
                        // 省掉旧实现每图固定付出的那两份 O(栏数) 开销。
                        used = 0;
                        usedEstimate = 0;
                        accountedColumn = current.Columns[0];
                        textSinceAccount = false;
                    }
                    else if (!textSinceAccount &&
                             ReferenceEquals(accountedColumn, current.Columns[^1]))
                    {
                        // 自上次记账以来本栏只放过图片（无新增文字）：图片是固定尺寸的
                        // 原子块，栏已用高度就是记账值。实测此时只会返回同样甚至更小的值
                        // （含 InlineUIContainer 的栏收缩测量时会少报），直接取记账值，
                        // 省掉整链无界 Measure + 可能的探针二分——连续插图章节的主要收益。
                        used = usedEstimate;
                    }
                    else
                    {
                        // 先排版原子块之前的全部内容，实测当前栏已用高度
                        await ExtendAsync(current);
                        // 自上次记账以来溢出链长出了新栏：账是旧栏的，归零后按新栏重算
                        // （必须在实测之前归零：探针法用记账值作为二分下界，
                        //  若拿着旧栏的账去卡新栏会把下界抬得过高，结果偏大）
                        if (!ReferenceEquals(accountedColumn, current.Columns[^1]))
                        {
                            usedEstimate = 0;
                            accountedColumn = current.Columns[^1];
                        }
                        // 图片块：栏占用必须用二分探针法精确测量。
                        // 无界测量（MeasureLastColumnUnbounded）在带拼音注音（ruby）等
                        // 大行高正文栏里会明显低估（实测 570，实际该栏已排满 828）：
                        // 低估会把图片误判“放得下”塞进文字栏底部，实际渲染超出栏高被裁，
                        // 而 WinUI 对 InlineUIContainer 图片的溢出检测不到
                        //（HasOverflowContent 仍为 false），没有任何兜底。
                        // 探针法按真实 HasOverflowContent 二分，能放就放、放不下才换栏，
                        // 既不会把图片排到栏外，也不会像“一律换栏”那样浪费空白。
                        double measured = info.Element is Image
                            ? MeasureLastColumnUsedByProbe(current, usedEstimate)
                            : MeasureLastColumnUsed(current, usedEstimate);
                        used = Math.Max(usedEstimate, measured);
                        // 刚做过整链实测：文本高度模型按真实已用高度校准
                        columnUsed = used;
                        modeledColumn = current.Columns[^1];
                        textSinceAccount = false;
                    }
                    // 表格首带放不下当前栏剩余空间时，按剩余高度重建该表的行带：
                    // 首带从当前栏空白处开始，后续带在下一栏重复表头续排，
                    // 避免整带跳到下一栏、把当前栏底部留空。
                    if (!segmentEmpty &&
                        used + info.Height + ImageFitEpsilon > colH &&
                        info.Element.Tag is TableBandInfo { CanAdapt: true, Rebuild: not null } bandInfo &&
                        adaptedTables.Add(bandInfo.TableKey))
                    {
                        double available = colH - used - ImageFitEpsilon;
                        // 剩余空间太小时不拆：首带连表头都放不下，拆了也会再跳栏。
                        if (available > 72)
                        {
                            var rebuilt = await bandInfo.Rebuild!(available);
                            if (rebuilt.Count > 0)
                            {
                                App.Trace($"table adaptive: available={available:F0} bands={rebuilt.Count}");
                                // 至少移除当前块：即便行带信息意外缺失，也不能把
                                // 重建结果插在原表格块之前却留下原块——原块在后续轮次
                                // 会再次触发自适应，blocks 每轮增长一批行带并卡死界面。
                                int tableEnd = blockIndex + 1;
                                while (tableEnd < blocks.Count &&
                                       GetTableBandInfo(blocks[tableEnd]) is { } tailInfo &&
                                       ReferenceEquals(tailInfo.TableKey, bandInfo.TableKey))
                                {
                                    tableEnd++;
                                }
                                blocks.RemoveRange(blockIndex, tableEnd - blockIndex);
                                blocks.InsertRange(blockIndex, rebuilt);
                                // 本轮实测的栏占用要写回记账：重建后紧接着重新处理首带，
                                // 期间没有放置过任何原子块，若沿用旧记账（可能是 0）会把首带
                                // 误判为“栏内还有整栏空白”，导致后续行带被塞进本栏底部裁切。
                                usedEstimate = used;
                                // 回退一格：下一轮重新测量并放置重建后的首带
                                // （while 循环不在 continue 时自增，天然停在同一索引）
                                continue;
                            }
                        }
                    }
                    if (used + info.Height + ImageFitEpsilon > colH)
                    {
                        // 剩余空间放不下整块：封栏，从下一（页）栏开头排
                        if (info.Element is Grid)
                            App.Trace($"table jump: h={info.Height:F0} used={used:F0} " +
                                      $"colH={colH:F0} " +
                                      $"canAdapt={info.Element.Tag is TableBandInfo { CanAdapt: true }}");
                        current = StartSegment(breakBefore: true);
                        // 多行带表格首带：若整表恰好能在一页内排完，而本页只剩最后一栏，
                        // 从这一栏起排会把后续行带全部挤到下一页（表现为“一行漫画一页 +
                        // 页底大片留白）。此时整表顺延到新页首栏，让各行带占满该页全部栏。
                        // 仅限图版表格（行带内含插图）：普通文字表格继续按原逻辑从本页
                        // 剩余栏起排，不改变其跨页行为。
                        if (ContainsImageElement(info.Element) &&
                            GetTableBandInfo(block) is { BandIndex: 0 } bandStart &&
                            blockIndex + 1 < blocks.Count &&
                            GetTableBandInfo(blocks[blockIndex + 1]) is { } nextBand &&
                            ReferenceEquals(nextBand.TableKey, bandStart.TableKey))
                        {
                            int colsNeeded = TableRunColumns(blocks, blockIndex, bandStart);
                            if (colsNeeded >= 2 && colsNeeded <= columnsPerPage)
                            {
                                current.NewPage = true;
                                App.Trace($"table new page: cols={colsNeeded} " +
                                          $"perPage={columnsPerPage}");
                            }
                        }
                        used = 0;
                        usedEstimate = 0;
                        textSinceAccount = false;
                        columnUsed = 0;   // 新栏：文本高度模型同步归零
                        modeledColumn = current.Columns[^1];
                    }
                    current.Source.Blocks.Add(block);
                    current.Dirty = true;
                    // 整段插图 / 表格行带不可拖选，但仍占文本流位置：推进偏移记账，
                    // 否则其后所有段落的 TextRange 下标都会整体左移
                    AdvanceTextCursorForUnmarkableBlock(block, current.Source);
                    CollectBlockImages(block, current.Images);
                    await ExtendAsync(current);
                    // 记账：该块放置后本栏的占用下限（文字部分仍由下次实测补充）。
                    accountedColumn = current.Columns[^1];
                    usedEstimate = used + info.Height;
                    columnUsed = used + info.Height;
                    modeledColumn = current.Columns[^1];
                    textSinceAccount = false;
                }
                else
                {
                    // —— 孤行/孤字保护（页底不切段）——
                    // 溢出链只按行盒贪心装填，会把一段切成「栏底只剩首行」（段首孤行）
                    // 或「切剩的末行单独翻到下一栏顶端」（段末孤行/孤字）这两种最难看的断法。
                    // 这里先实测该块要占几行，命中这两种形状就把本栏可用高度收紧一行：
                    // 紧掉的那一行正好让它首行排不下，整段随之落到下一栏开头。
                    // 收紧只把行往后推，不改变内容总量，也不会裁掉已有文字。
                    double blockLh = LineHeightOf(block);
                    double blockH = 0, blockContentH = 0;
                    if (blockLh > 0) (blockH, blockContentH) = MeasureFlowHeight(block);
                    if (blockLh > 0 && blockH > 0 && blockContentH > 0)
                    {
                        double blockTop = block is Paragraph bp && !double.IsNaN(bp.Margin.Top)
                            ? bp.Margin.Top : 0;
                        // 行数只按文本自身高度算：段距不是行，混进去会把 2 行算成 3 行
                        int blockLines = Math.Max(1, (int)Math.Round(blockContentH / blockLh));
                        double spaceLeft = colH - columnUsed - blockTop;
                        // 首屏按批延展时，模型与真实末栏之间可能攒了几个块；接近栏底
                        // 需要做孤行判断前先延展一次并实测校准，保证判断对象是最新栏。
                        if (streamState.PrefixMode && streamState.PrefixBlocksSinceExtend > 0 &&
                            spaceLeft <= blockLh * 4)
                        {
                            await ExtendAsync(current);
                            columnUsed = Math.Max(0, MeasureLastColumnUnbounded(current));
                            modeledColumn = current.Columns[^1];
                            spaceLeft = colH - columnUsed - blockTop;
                        }
                        int fitLines = spaceLeft > 0 ? (int)Math.Floor(spaceLeft / blockLh) : 0;
                        // 只有“真的会被切开”才谈得上孤行：整段放得下、或一行都放不下
                        // （整段从头就在下一栏）都不需要干预。
                        bool willSplit = fitLines > 0 && fitLines < blockLines;
                        bool leadingOrphan = willSplit && fitLines == 1;   // 栏底只剩该段首行
                        bool trailingOrphan = willSplit && fitLines <= WidowMaxFitLines &&
                                              blockLines - fitLines <= 1;   // 只剩末行翻到下一栏
                        if ((leadingOrphan || trailingOrphan) &&
                            ReferenceEquals(modeledColumn, current.Columns[^1]) &&
                            !ReferenceEquals(guardedColumn, current.Columns[^1]))
                        {
                            var tail = current.Columns[^1];
                            double fullH = double.IsNaN(tail.Height) ? colH : Math.Min(colH, tail.Height);
                            double shrinkTo = fullH - blockLh;
                            if (shrinkTo > 0)
                            {
                                // 这里只改高度不做重排：非前缀模式下这是批量排版的中间
                                // 状态，下一次 ExtendAsync 会按新高度重新分流整条链。
                                tail.Height = shrinkTo;
                                guardedColumn = tail;
                                columnUsed = colH;   // 本栏到此为止，后续块从下一栏起排
                                App.Trace($"orphan guard: {(leadingOrphan ? "段首" : "段末")}孤行 " +
                                          $"lines={blockLines} fit={fitLines} h={blockH:F0} " +
                                          $"used={colH - spaceLeft:F0}/{colH:F0} → 整段顺延到下一栏");
                            }
                        }
                    }

                    current.Source.Blocks.Add(block);
                    current.Dirty = true;
                    // 登记该段在章节正文里的字符区间，并把已有「标记」画上去
                    RegisterParagraphForMarks(block, current.Source);
                    // 行内小图（≤1.6em）也走延迟解码，一并收集记账
                    CollectBlockImages(block, current.Images);
                    // 追加了文字：其高度不在记账内，下一张图片前必须重新实测
                    textSinceAccount = true;
                    if (blockLh > 0 && blockH > 0)
                    {
                        // 模型记账：块跨栏时只把“落到新栏的那部分”计入当前栏
                        double total = columnUsed + blockH;
                        bool crossed = false;
                        // 防御：畸形控件可能量出 NaN/∞，NaN 会让记账永久污染、
                        // 栏高为 0 时 while 会死循环。异常值一律按“占满当前栏”处理。
                        if (!double.IsFinite(total)) total = colH;
                        if (colH > 0)
                        {
                            while (total > colH) { total -= colH; crossed = true; }
                        }
                        else
                        {
                            total = 0;
                        }
                        columnUsed = total;
                        // 模型跨过了一栏，而真实溢出链还没长出新栏（批量模式下排版是
                        // 攒一批再延展的）：此时模型与真实末栏已经错位，继续按模型收窄
                        // 会压到已排满的旧栏上。链还短时顺手延展一次把两者对齐，
                        // 后面每一栏的孤行判断都因此可用；链太长则放弃对齐（见上方常量）。
                        if (crossed && !streamState.PrefixMode &&
                            current.Columns.Count < OrphanGuardMaxColumns)
                        {
                            await ExtendAsync(current);
                            columnUsed = Math.Max(0, MeasureLastColumnUnbounded(current));
                            modeledColumn = current.Columns[^1];
                        }
                    }
                }

                // 首屏前缀阶段：按批延展溢出链，调用方才能拿到新页；不再逐块重排整链。
                // 目标页靠后时要处理上百个块，逐块 Extend 会让打开时间按 O(n²) 增长。
                // 接近栏底的孤行判断已在上方按需提前延展；这里只在攒够一批或
                // 当前栏接近排满时延展一次。
                if (streamState.PrefixMode && current.Dirty)
                {
                    streamState.PrefixBlocksSinceExtend++;
                    if (streamState.PrefixBlocksSinceExtend >= streamState.PrefixBlocksPerExtend ||
                        columnUsed >= colH * 0.9)
                    {
                        await ExtendAsync(current);
                        // 链是最新的：直接实测最后一栏的已用高度校准模型，
                        // 首屏（读者第一眼看到的那一页）的孤行判断因此是精确值而不是估算值。
                        // 实测返回 -1 表示这一栏还没有内容（或测量不可信）：按 0 处理，
                        // 模型落在“空栏”上最多是判断保守（不会去收窄），不会压坏已有内容。
                        columnUsed = Math.Max(0, MeasureLastColumnUnbounded(current));
                        modeledColumn = current.Columns[^1];
                    }
                }
                else if (streamState.ForceExtend)
                {
                    // 读者已翻到已排内容末尾在等新页：立刻延展一次，让“只等再多一页”
                    // 真正只等一个块，而不是等到图片/章末那一次批量延展（长章可达数秒）。
                    // 只在有等待者时触发，正常阅读流程拿到的排版结果与从前完全一致。
                    streamState.ForceExtend = false;
                    await ExtendAsync(current);
                    // 与上面「模型跨栏后对齐」同一处理：链已最新，用实测校准栏占用模型，
                    // 后续孤行判断仍按真实栏高做，不会因这次额外延展而漂移。
                    columnUsed = Math.Max(0, MeasureLastColumnUnbounded(current));
                    modeledColumn = current.Columns[^1];
                }

                blockIndex++;
                yield return true;
            }
            await ExtendAsync(current);
            yield return false;
        }

        /// <summary>
        /// 收集一个块内联 UI 容器中的全部 Image 元素（含 Span 嵌套、Viewbox/Border
        /// 包裹与表格 Panel 内的嵌套），供「图片 → 页码」建页时记账使用。
        /// 只走逻辑树，不依赖视觉树与布局，挂树前即可调用。
        /// </summary>
        private static void CollectBlockImages(Block block, List<Image> sink)
        {
            if (block is not Paragraph p) return;
            foreach (var inl in p.Inlines)
                CollectInlineImages(inl, sink);
        }

        private static void CollectInlineImages(Inline inline, List<Image> sink)
        {
            switch (inline)
            {
                case InlineUIContainer c:
                    CollectElementImages(c.Child, sink, 0);
                    break;
                case Span span:
                    foreach (var i in span.Inlines)
                        CollectInlineImages(i, sink);
                    break;
            }
        }

        /// <summary>该视觉元素内是否含插图（含 Viewbox/Border/Panel 嵌套）。</summary>
        private static bool ContainsImageElement(UIElement? el)
        {
            var sink = new List<Image>(1);
            CollectElementImages(el, sink, 0);
            return sink.Count > 0;
        }

        private static void CollectElementImages(UIElement? el, List<Image> sink, int depth)
        {
            // 防御性深度上限：结构异常时也不至于栈溢出
            if (el == null || depth > 8) return;
            switch (el)
            {
                case Image img:
                    sink.Add(img);
                    break;
                case Viewbox vb:
                    CollectElementImages(vb.Child, sink, depth + 1);
                    break;
                case Border b:
                    CollectElementImages(b.Child, sink, depth + 1);
                    break;
                case Panel panel:
                    foreach (var child in panel.Children)
                        CollectElementImages(child, sink, depth + 1);
                    break;
            }
        }

        private static void LinkOverflow(FrameworkElement from, RichTextBlockOverflow? to)
        {
            if (from is RichTextBlock r) r.OverflowContentTarget = to;
            else ((RichTextBlockOverflow)from).OverflowContentTarget = to;
        }

        /// <summary>
        /// 若块是“不可拆分的原子块”（纯图片段 或 表格块），返回其排版信息：
        /// 高度为“视觉元素高度 + 段落上下 Margin”（DIP）——溢出链按行盒+段距整体
        /// 判断能否容纳，漏算段距会误判“放得下”，引擎随后把整块推入下一栏而留空首栏。
        /// 图片有固定显示尺寸直接读取；表格按栏宽约束测量其实际高度。
        /// 同时回传视觉元素，供判断表格行带等用途。
        /// 注意：夹有正文文字的段落是流动块（可能含保留在行内的小图），绝不当原子块——
        /// 否则整段会被当成一张“图片高度”的块，放不下时连文字一起被推到下一栏。
        /// </summary>
        private static (double Height, FrameworkElement Element)?
            GetAtomicBlockInfo(Block block, double colWidth)
        {
            if (block is not Paragraph p) return null;
            foreach (var inl in p.Inlines)
                if (IsTextInline(inl))
                    return null; // 含正文文字（含链接文字）：流动块
            foreach (var inl in p.Inlines)
            {
                if (inl is not InlineUIContainer { Child: FrameworkElement el })
                    continue;

                double? h = null;
                if (el is Image img && !double.IsNaN(img.Height) && img.Height > 0)
                    h = img.Height;
                // 表格：宽度跟随栏宽（Stretch 时 InlineUIContainer 给到的就是栏宽），
                // 显式按栏宽 Measure 得到行高自适应后的真实高度，供避让分页使用。
                // 超高表格用 Viewbox 等比缩放包裹，其 DesiredSize.Height 即缩放后高度。
                else if (el is Grid or Microsoft.UI.Xaml.Controls.Viewbox)
                {
                    // 表格行带在解析组装时已实测过高度（栏宽相同、元素不变），
                    // 直接复用；旧实现每次判定都要把整带重新 Measure，长表在
                    // TableRunColumns 与主循环里会被重复测很多遍。
                    if (el.Tag is TableBandInfo { MeasuredHeight: > 0 } cached &&
                        double.IsFinite(cached.MeasuredHeight))
                    {
                        h = cached.MeasuredHeight;
                    }
                    else
                    {
                        el.Measure(new Windows.Foundation.Size(colWidth, double.PositiveInfinity));
                        var dh = el.DesiredSize.Height;
                        if (dh > 0 && !double.IsInfinity(dh) && !double.IsNaN(dh)) h = dh;
                    }
                }
                if (h.HasValue)
                    return (h.Value + p.Margin.Top + p.Margin.Bottom, el);
            }
            return null;
        }

        /// <summary>取表格行带的重建信息：解析层把它挂在行带可视元素的 Tag 上。
        /// 段落开头可能先插入了锚点标记（1×1 透明 Border，没有 Tag），必须跳过它
        /// 继续往后找——若直接返回第一个容器的 Tag（null），带锚点的表格就会被
        /// 误判成“普通块”，自适应重建后扫描不到同一张表的后续行带，原表格块
        /// 无法被移除，导致同一张表被反复重建、切换章节时 UI 卡死。</summary>
        private static TableBandInfo? GetTableBandInfo(Block block)
        {
            if (block is not Paragraph p) return null;
            foreach (var inline in p.Inlines)
            {
                if (inline is InlineUIContainer { Child: FrameworkElement el } &&
                    el.Tag is TableBandInfo info)
                    return info;
            }
            return null;
        }

        private static bool HasOverflow(FrameworkElement chain) =>
            chain is RichTextBlock r ? r.HasOverflowContent
            : ((RichTextBlockOverflow)chain).HasOverflowContent;

        private Border MakePage(double cardW, double cardH, double cardX, double cardY)
        {
            // 书页容器：无背景，底色由窗口 Mica 透出；按四边边距设置定位；
            // 内部横向排列 1 或 2 栏
            return new Border
            {
                Width = cardW,
                Height = cardH,
                Margin = new Thickness(cardX, cardY, 0, 0),
                Background = null,
                Child = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top
                },
                Opacity = 0,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
        }

        private static void AddColumn(Border page, FrameworkElement content, double trailingGap)
        {
            content.Margin = new Thickness(0, 0, trailingGap, 0);
            if (page.Child is Panel panel)
                panel.Children.Add(content);
        }

        private static async Task WaitLayoutAsync(FrameworkElement fe)
        {
            var tcs = new TaskCompletionSource<bool>();
            void Handler(object? s, object? e)
            {
                fe.LayoutUpdated -= Handler;
                tcs.TrySetResult(true);
            }
            fe.LayoutUpdated += Handler;
            fe.InvalidateMeasure();
            // 短超时即可：即使本轮没等到 LayoutUpdated，外层循环也会很快重试
            await Task.WhenAny(tcs.Task, Task.Delay(150));
            // 超时未触发时必须补一次注销（注销幂等）：否则每次等待都会在 PageStage 上
            // 残留一个 LayoutUpdated 委托，随重排次数不断累积
            fe.LayoutUpdated -= Handler;
        }

        /// <summary>等一个低优先级 UI 帧；队列已关闭（窗口销毁）时立即返回，
        /// 绝不让等待方永久挂在 TaskCompletionSource 上。</summary>
        private async Task YieldLowPriorityFrameAsync()
        {
            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!DispatcherQueue.TryEnqueue(
                    Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    () => tcs.TrySetResult()))
                return;
            // 入队成功但队列随后销毁时回调可能被丢弃：不能让等待方永久挂起。
            try { await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { }
        }

        private void GoToPage(int index)
        {
            if (_pages.Count == 0) return;
            // 回链隐藏排版期间若被其他路径（目录、进度条等）直接落位：
            // 先撤掉隐藏新页，再清掉仍显示的旧页，避免两组页同时挂在树上。
            // CommitBacklinkReveal 会先把 _backlinkReveal 置空，因此不会走到这里。
            if (_backlinkReveal != null)
            {
                AbortBacklinkReveal();
                PageStage.Children.Clear();
                _attachedPageStart = int.MaxValue;
                _attachedPageEnd = int.MinValue;
                _attachedPageCount = 0;
            }
            // 锚点直达留下的占位空页：目标是它们时不能显示空白，退回正常排版
            // （从章首排到目标页；只有往回翻才会付出这份代价）。
            if (_resumePlaceholderCount > 0 && index < _resumePlaceholderCount)
            {
                int target = Math.Max(0, index);
                _resumePlaceholderCount = 0;
                _ = PaginateAsync(_chapterIndex, target);
                return;
            }
            index = Math.Clamp(index, 0, _pages.Count - 1);
            if (_currentPage != index && _currentPage >= 0 && _currentPage < _pages.Count)
            {
                _pages[_currentPage].Opacity = 0;
                _pages[_currentPage].IsHitTestVisible = false;
            }
            // 所有页常驻可视树（跨页溢出链不能摘树），这里只切换显隐。
            AttachPageWindow(index);
            _pages[index].Opacity = 1;
            _pages[index].IsHitTestVisible = true;
            _currentPage = index;
            // 读者靠近已生产页的尾部：唤醒按需排版，继续产出后续页面
            if (_layoutStreaming) RequestMoreLayout();
            // 记录「真正显示给读者的位置」：排版被取消时 _chapterIndex 已指向新章，
            // 离页保存必须用这份已提交位置，而不是排版中的临时值
            _committedChapter = _chapterIndex;
            _committedPage = index;
            // 每次真正显示新页时更新正文锚点（供下次打开直达当前页），
            // 同一页只取一次，避免翻页路径上的重复开销。
            RememberPageAnchor();
            UpdateStatus();
            SaveProgress();
            // 翻页后增量补齐新窗口内的插图（映射未就绪时内部直接返回）
            RequestImagesAroundPage(index);
            // 懒挂载下远端锚点只能随页进窗才能定位：窗口推进（或后台又补出了新页）
            // 时把新范围内的锚点并入映射，目录“当前位置”高亮与后续小节跳转都能逐步
            // 用上精确页码；同一窗口内反复翻页不重扫，省掉每页一次的视觉树上溯。
            if (_anchorPageMap.Count < _chapterTocAnchors.Count &&
                (_attachedPageStart < _anchorMapScannedStart ||
                 _attachedPageEnd > _anchorMapScannedEnd ||
                 _pages.Count > _anchorMapScannedPages))
            {
                BuildAnchorPageMap();
                if (_attachedPageStart < _anchorMapScannedStart)
                    _anchorMapScannedStart = _attachedPageStart;
                if (_attachedPageEnd > _anchorMapScannedEnd)
                    _anchorMapScannedEnd = _attachedPageEnd;
                _anchorMapScannedPages = _pages.Count;
            }
        }

        /// <summary>
        /// 页面显隐窗口（当前页 ±1）。这里只切换 Opacity / IsHitTestVisible，
        /// 绝不把窗口外的页从 PageStage 摘掉：
        /// 一章正文是一条 RichTextBlock → RichTextBlockOverflow → … 的溢出链，
        /// 各栏分散在不同页，内容靠逐级布局分发。任何一栏不参与布局，下游
        /// （尤其是章末最后一栏）就拿不到文本，表现为「最后一页空白」。
        /// 章末的尾栏还是后台续排一次性补出来的，从未在链完整挂树时布局过，
        /// 摘树方案下它永远是空的。因此全部页常驻可视树，仅隐藏远处页。
        /// </summary>
        private void AttachPageWindow(int index, bool revealMode = false)
        {
            if (_pages.Count == 0) return;
            int start = Math.Max(0, index - 1);
            int end = Math.Min(_pages.Count - 1, index + 1);

            // 兜底补挂：换章时 PageStage.Children.Clear() 会摘掉全部页，
            // 后台续排新增的页也已由 AssembleNewPages 直接挂上。页只在尾部追加，
            // 因此从「已挂载页数」游标往后补即可，翻页时不再每页都扫一遍 Parent。
            // 游标与可视树不一致（外部清空过）时退回全量扫描，避免漏挂成空白页。
            if (_attachedPageCount > _pages.Count ||
                (_attachedPageCount > 0 && _pages[_attachedPageCount - 1].Parent == null))
                _attachedPageCount = 0;
            for (int i = _attachedPageCount; i < _pages.Count; i++)
                if (_pages[i].Parent == null) PageStage.Children.Add(_pages[i]);
            _attachedPageCount = _pages.Count;

            // 只更新「旧窗口 ∪ 新窗口」的显隐：原先每翻一页给全部书页写
            // Opacity/IsHitTestVisible（300 页的章一次 600 次属性写入），
            // 与「翻页 O(1)」的目标相反，也解释了大章节翻页的毛刺。
            if (revealMode)
            {
                // 回链延迟显示：新页只挂树参与布局，绝不能露出任何一页。
                for (int i = 0; i < _pages.Count; i++)
                {
                    _pages[i].Opacity = 0;
                    _pages[i].IsHitTestVisible = false;
                }
            }
            else
            {
                int prevStart = _attachedPageStart, prevEnd = _attachedPageEnd;
                if (prevStart > prevEnd) { prevStart = start; prevEnd = end; } // 尚未挂过窗口
                int from = Math.Max(0, Math.Min(start, prevStart));
                int to = Math.Min(_pages.Count - 1, Math.Max(end, prevEnd));
                for (int i = from; i <= to; i++)
                {
                    _pages[i].Opacity = i == index ? 1 : 0;
                    _pages[i].IsHitTestVisible = i == index;
                }
            }
            _attachedPageStart = start;
            _attachedPageEnd = end;
        }

        /// <summary>
        /// 增量建页游标：排版流每产出新的栏就把它接进书页，已经生成的页不会被重排。
        /// 段内的栏只增不减，因此可以安全地「消费到上次的位置，再接着消费新增栏」。
        /// </summary>
        private sealed class PageAssemblyState
        {
            public int SegmentIndex;
            public int ColumnIndex;
            public int ColumnsInPage;
            public int ColumnsPerPage;
            public double CardW;
            public double CardH;
            public double CardX;
            public double CardY;
            public double ColGap;
            /// <summary>已建页的段（按建页顺序）：段内图片统一记账到段首页。
            /// 用有序列表 + 游标增量处理，避免每次接新页都把全部段重扫一遍（O(段²)）。</summary>
            public readonly List<LayoutSegment> FirstPageSegments = new();
            /// <summary>FirstPageSegments 中「图片记账」已处理到的位置。</summary>
            public int ImageSegmentCursor;
        }

        private CancellationTokenSource? _fullRebuildCts;

        /// <summary>
        /// 首屏只解析并排版了前一小批块：显示稳定后由后台补一次“整章解析 + 整章排版”，
        /// 把页数、目录页码、锚点映射与图片映射修正为完整结果。
        /// 首屏与整章排版的前缀一致，所以当前页码不需要重算。
        /// </summary>
        private void ScheduleFullChapterRebuild(int chapter)
        {
            _fullRebuildCts?.Cancel();
            var cts = new CancellationTokenSource();
            _fullRebuildCts = cts;
            _ = RebuildFullChapterAsync(chapter, cts.Token);
        }

        private async Task RebuildFullChapterAsync(int chapter, CancellationToken ct)
        {
            try
            {
                // 让首屏先完成挂树、入场动画与首帧渲染，再启动后台补排
                await Task.Delay(FullChapterRebuildDelayMs, ct);
                if (ct.IsCancellationRequested || _left || _source == null) return;
                // 用户已经切章 / 正在排版 / 切到滚动模式：交给正常流程，不重复排
                if (_chapterIndex != chapter || _isPaginating || IsScrollMode) return;
                App.Trace($"full chapter rebuild start chapter={chapter} page={_currentPage}");
                // 有排版流（平坦章 / BeginParseAsync 提供了续解入口）：只唤醒它把本章
                // 剩余块排完，页边界不变，已显示的目录页码与锚点映射不会跳动。
                var completion = _layoutCompletionTask;
                if (completion != null)
                {
                    RequestMoreLayout(all: true);
                    await completion;
                    if (ct.IsCancellationRequested || _left) return;
                }
                else if (_currentContent?.HasMoreTopLevel == true)
                {
                    // 容器包裹章（<body><div>整章</div>）与超大 TXT 章没有续解入口，
                    // 这里无处可唤醒。整章重排虽然能补齐页数，但会重建全部书页、
                    // 改变页边界（正是上面注释要避免的跳动），而读者翻到前缀边界时
                    // NextPageCore 会自动扩容重排（24 → 96 → …），内容不会丢失。
                    // 因此这里只留证据，不做重排；进度分母已由 _layoutStreaming 兜住。
                    App.Trace($"full chapter rebuild skipped (no stream) chapter={chapter} " +
                              $"pages={_pages.Count}");
                    return;
                }
                App.Trace($"full chapter rebuild done chapter={chapter} pages={_pages.Count}");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                // 补齐失败不影响已显示的首屏内容，只是页数/目录页码暂不完整
                App.Trace($"full chapter rebuild failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 把排版流新产出的栏接进书页（可反复调用）。页索引一旦分配就不再变化：
        /// 页只会在列表尾部追加，当前页/书签/进度都不会因为后台补页而漂移。
        /// </summary>
        private void AssembleNewPages(List<LayoutSegment> segments, PageAssemblyState st)
        {
            _pendingImageToPage ??= new Dictionary<Image, int>();
            int pagesBefore = _pages.Count;
            if (_pages.Count == 0 && segments.Count > 0)
                _pages.Add(MakePage(st.CardW, st.CardH, st.CardX, st.CardY));
            else if (_pages.Count > 0 && ReferenceEquals(_pages[^1].Tag, ResumePlaceholderTag))
            {
                // 锚点直达留下的占位空页：真实内容必须从新页开始，
                // 不能塞进占位页（占位页没有任何栏，页码会错位）。
                _pages.Add(MakePage(st.CardW, st.CardH, st.CardX, st.CardY));
                st.ColumnsInPage = 0;
            }
            for (int si = st.SegmentIndex; si < segments.Count; si++)
            {
                var seg = segments[si];
                bool isLastSegment = si == segments.Count - 1;
                int startCol = si == st.SegmentIndex ? st.ColumnIndex : 0;

                if (startCol == 0 && seg.Columns.Count > 0)
                {
                    // 与整章建页完全相同的断页规则：NewPage/BreakBefore 只在段首生效一次
                    if ((seg.NewPage && st.ColumnsInPage > 0) ||
                        (seg.BreakBefore && st.ColumnsInPage >= st.ColumnsPerPage))
                    {
                        _pages.Add(MakePage(st.CardW, st.CardH, st.CardX, st.CardY));
                        st.ColumnsInPage = 0;
                    }
                }

                for (int ci = startCol; ci < seg.Columns.Count; ci++)
                {
                    if (st.ColumnsInPage >= st.ColumnsPerPage)
                    {
                        _pages.Add(MakePage(st.CardW, st.CardH, st.CardX, st.CardY));
                        st.ColumnsInPage = 0;
                    }
                    double trailingGap = st.ColumnsInPage + 1 < st.ColumnsPerPage ? st.ColGap : 0;
                    AddColumn(_pages[^1], seg.Columns[ci], trailingGap);
                    _columnToPage[seg.Columns[ci]] = _pages.Count - 1;
                    _columnToSource[seg.Columns[ci]] = seg.Source;
                    if (seg.FirstPage < 0)
                    {
                        seg.FirstPage = _pages.Count - 1;
                        st.FirstPageSegments.Add(seg);
                    }
                    st.ColumnsInPage++;
                }

                st.SegmentIndex = si;
                st.ColumnIndex = seg.Columns.Count;
                if (isLastSegment) break;
                st.SegmentIndex = si + 1;
                st.ColumnIndex = 0;
            }

            // 段内图片 → 段首页码（后补进来的图也会被补记；同一张图取最小页）。
            // 段只在尾部追加内容，所以只需从上次处理到的段继续；末尾段仍可能继续
            // 收集行内小图，把它留在游标内每轮补一遍（ImagesAccounted 保证不重复）。
            for (int si = st.ImageSegmentCursor; si < st.FirstPageSegments.Count; si++)
            {
                var seg = st.FirstPageSegments[si];
                for (int k = seg.ImagesAccounted; k < seg.Images.Count; k++)
                {
                    var img = seg.Images[k];
                    if (!_pendingImageToPage.TryGetValue(img, out var p0) || seg.FirstPage < p0)
                        _pendingImageToPage[img] = seg.FirstPage;
                }
                seg.ImagesAccounted = seg.Images.Count;
            }
            st.ImageSegmentCursor = Math.Max(0, st.FirstPageSegments.Count - 1);

            // 后台续排补出来的栏属于同一条跨页溢出链：新页必须立刻进可视树，
            // 否则该处不参与布局，链在这里断开，章末最后一栏仍是空的。
            // 但首屏阶段例外：此时首页的上滑初态还未写入，且紧随其后会有
            // PageStage.Children.Clear() + AttachPageWindow 全量挂回。若在这里提前
            // 挂树，首页会先以终态进入可视树，随后启动的位移动画便无从表现
            // （表现为入场动画消失）。
            if (_firstPaginationDone)
            {
                // 与 AttachPageWindow 共用同一个挂载游标：换章重排时 _pages 已清空
                // 而旧页还挂在 PageStage 上，游标与可视树不一致时先归零再补挂。
                if (_attachedPageCount > _pages.Count ||
                    (_attachedPageCount > 0 && _pages[_attachedPageCount - 1].Parent == null))
                    _attachedPageCount = 0;
                for (int i = _attachedPageCount; i < _pages.Count; i++)
                    if (_pages[i].Parent == null) PageStage.Children.Add(_pages[i]);
                _attachedPageCount = _pages.Count;
            }

            // 有新页接上：唤醒“翻到缓冲区边缘”的等待者（只等一页，不等整章）
            if (_pages.Count > pagesBefore)
            {
                SignalLayoutPageAvailable();
                // 当前页所在区域新接上页面：立刻补解这一幕的插图（不必等下一次翻页）
                if (_firstPaginationDone)
                {
                    RequestImagesAroundPage(_currentPage);
                    // 续排新产出的页也补录页首索引：整章所有已排版页都能随机直达
                    //（往回翻 / 从书库再次打开时不必从章首重排）。
                    ScheduleProducedPageAnchorsCapture(_paginateCts.Token);
                }
            }
        }

        /// <summary>唤醒正在等待新页的翻页请求（幂等；无等待者时无副作用）。</summary>
        private void SignalLayoutPageAvailable()
        {
            var signal = _layoutPageAvailable;
            _layoutPageAvailable = null;
            signal?.TrySetResult(true);
        }

        /// <summary>请求后台排版继续生产页面。<paramref name="all"/>=true 时不按前瞻页数暂停，
        /// 一直排完整章（锚点定位 / 按比例落位等需要全章页数的场景）。</summary>
        private void RequestMoreLayout(bool all = false)
        {
            if (all) _layoutDemandAll = true;
            _layoutDemand?.TrySetResult(true);
        }

        /// <summary>后台排版暂停：等读者翻页或显式请求更多页时唤醒，取消时立即退出。</summary>
        private async Task WaitLayoutDemandAsync(CancellationToken ct, int generation)
        {
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _layoutDemand = tcs;
            // 注册前复核：可能刚好翻页/请求过全量，避免把这一轮空等过去
            if (_layoutDemandAll || _pages.Count < _currentPage + 1 + LayoutLookaheadPages)
            {
                if (ReferenceEquals(_layoutDemand, tcs)) _layoutDemand = null;
                return;
            }
            using (ct.Register(() => tcs.TrySetResult(false)))
            {
                await tcs.Task;
            }
            if (ReferenceEquals(_layoutDemand, tcs)) _layoutDemand = null;
        }

        /// <summary>确保 UISettings 已创建并订阅系统强调色变化（幂等）。</summary>
        private void EnsureAccentColorTracking()
        {
            // 离页后绝不能再订阅：OnNavigatedFrom 已退订，此时若被迟到的
            // UpdateStatus 重新挂上委托，UISettings 会一直持有整页。
            if (_left) return;
            if (_uiSettings == null)
            {
                try { _uiSettings = new Windows.UI.ViewManagement.UISettings(); }
                catch (Exception ex)
                {
                    App.Trace($"UISettings create failed: {ex.GetType().Name}: {ex.Message}");
                    return;
                }
            }
            if (_accentColorTracking) return;
            try
            {
                _uiSettings.ColorValuesChanged += OnSystemColorValuesChanged;
                _accentColorTracking = true;
            }
            catch (Exception ex)
            {
                App.Trace($"UISettings.ColorValuesChanged subscribe failed: " +
                          $"{ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>系统强调色变化：清掉缓存并在 UI 线程重刷书签配色。
        /// 事件可能在任意线程触发，页面已离树时直接丢弃。</summary>
        private void OnSystemColorValuesChanged(
            Windows.UI.ViewManagement.UISettings sender, object args)
        {
            var dq = DispatcherQueue;
            if (dq == null) return;
            dq.TryEnqueue(() =>
            {
                _accentColor = null;
                if (_left || _source == null) return;
                UpdateStatus();
            });
        }

        /// <summary>取系统强调色；UISettings 不可用时退回系统默认蓝，避免取色异常中断翻页。</summary>
        private Windows.UI.Color GetAccentColor()
        {
            EnsureAccentColorTracking();
            if (_accentColor is { } cached) return cached;
            try
            {
                if (_uiSettings != null)
                {
                    var color = _uiSettings.GetColorValue(
                        Windows.UI.ViewManagement.UIColorType.Accent);
                    _accentColor = color;
                    return color;
                }
            }
            catch (Exception ex)
            {
                App.Trace($"UISettings accent read failed: {ex.GetType().Name}: {ex.Message}");
            }
            return Windows.UI.Color.FromArgb(255, 0, 120, 212);
        }

        private void UpdateStatus()
        {
            if (_source == null) return;
            // 顶栏章节名与目录高亮必须共用同一个判定：一个 XHTML 文件里可能包含
            // 多个目录条目（大章节章首 + 若干小节锚点，或多个“Part”条目共用一个
            // 分隔文件）。若按“该文件的第一条目录标题”显示，读者翻到第三小节时
            // 顶栏仍写着第一小节，看起来就是“当前章节显示不正确”。
            var current = ResolveCurrentTocEntry();
            var chapterTitle = PickChapterTitle(current);
            ChapterTitleText.Text = chapterTitle;
            // 窗口标题栏的章节名与阅读区顶栏共用同一判定结果
            MainWin?.SetReaderTitleBarChapter(chapterTitle);
            // 书签匹配键：滚动模式用“滚动比例×1000”整数量化，分页模式用真实页码
            int pageKey = IsScrollMode ? (int)Math.Round(_scrollFrac * 1000) : _currentPage;

            if (IsScrollMode)
            {
                PageLabel.Text = $"{Math.Min(100, (int)Math.Round(_scrollFrac * 100))}%";
            }
            else
            {
                // 与进度条悬浮提示同一套优先级，见 UpdatePageLabel
                UpdatePageLabel();
            }
            // 进度条与底栏页码共用同一套“全书页数优先”的判定：
            // 目录索引载入/后台补齐后也会调用本方法，进度条立即切到全书位置。
            UpdateProgressSlider();

            var bookmarked = FindBookmarkAtCurrentPosition(pageKey) != null;
            // Segoe MDL2 “Bookmarks”(E8A4)。未收藏时不设置本地 Foreground，
            // 与设置/目录图标一样继承按钮的主题色；只有收藏态才覆盖为强调色。
            // 这样主题切换由 XAML 的 ThemeResource 自动处理，不会再把浅色主题的
            // 近黑画刷套到深色标题栏上。强调色按值缓存，系统改色时清空重刷。
            var accentBrush = bookmarked ? BookmarkOnBrush(GetAccentColor()) : null;
            BookmarkIcon.Glyph = "\uE8A4";
            if (accentBrush != null)
                BookmarkIcon.Foreground = accentBrush;
            else
                BookmarkIcon.ClearValue(FontIcon.ForegroundProperty);

            // 窗口标题栏的书签按钮同步同一状态（自动隐藏模式下不可见，但保持就位）
            if (MainWin?.ReaderBookmarkIcon is { } titleBookmarkIcon)
            {
                titleBookmarkIcon.Glyph = "\uE8A4";
                if (accentBrush != null)
                    titleBookmarkIcon.Foreground = accentBrush;
                else
                    titleBookmarkIcon.ClearValue(FontIcon.ForegroundProperty);
            }

            // 目录列表的“当前位置”高亮跟随章节（同章内不重选，翻页零负担）
            SyncTocCurrentItem(current: current);
        }

        /// <summary>
        /// 底栏右侧页码：与进度条悬浮提示同一套优先级——全书各章页数都测完时显示
        /// 全书「第 x / y 页」，否则显示本章页数；本章页数仍在流式生成时用“…”占位。
        /// 目录估算页数载入补齐后也会调用，底栏不必等下一次翻页才切换。
        /// </summary>
        /// <summary>
        /// 全书进度展示的唯一数据源：底栏数字与进度条滑块都调用它，保证二者
        /// 100% 同一坐标系、同一公式，绝不再各自计算而出现「数字对、滑块错」。
        /// 返回 (显示页码, 全书总页数)，页数未知（估算表未载入）时返回 null。
        /// </summary>
        private (int Page, int Total)? ComputeBookProgress()
        {
            if (_source == null || IsScrollMode) return null;
            int bookTotal = TotalBookPages();
            int pagesBefore = bookTotal > 0 ? PagesBeforeChapter(_chapterIndex) : -1;
            if (bookTotal <= 0 || pagesBefore < 0) return null;

            // 当前章内比例：分页已排完时用真实页数 _pages.Count 作分母；仍在流式排版时
            // _pages.Count 只是“已经排出来的页数”，绝不能拿它当分母——重开书籍按锚点
            // 直达第 55 页时 _pages 只有 57 页，55/57≈97% 会把进度直接顶到章末，这正是
            // 「退出重开后进度条与页码一起错乱、实际内容却是对的」的根因。
            // 分页未完成时改用与排版无关的估算页数（见 ChapterProgressDenominator）。
            int estChapterPages = _chapterPageCounts.TryGetValue(_chapterIndex, out var ep) && ep > 0
                ? ep : 1;
            int denom = ChapterProgressDenominator(out _);
            double frac = denom > 0 ? ClampFrac((_currentPage + 0.5) / denom) : 0;
            int localEst = Math.Clamp((int)Math.Floor(frac * estChapterPages), 0, estChapterPages - 1);
            int page = Math.Clamp(pagesBefore + localEst + 1, 1, bookTotal);
            return (page, bookTotal);
        }

        /// <summary>
        /// 章内进度的分母：分页已排完（<see cref="_layoutStreaming"/> 为 false）时取真实
        /// 页数 <see cref="_pages.Count"/>；仍在流式排版时该值只是「已排出的页数」，
        /// 用作分母会把进度放大到章末（首屏 2 页时第 1 页就是 50%），因此优先取与排版
        /// 无关的估算页数 <see cref="_chapterPageCounts"/>，排完后自动切回真实页数。
        /// <paramref name="totalKnown"/> 为 false 表示分母尚不可信（只能当“已排页数”用）。
        /// </summary>
        private int ChapterProgressDenominator(out bool totalKnown)
        {
            int realPages = _pages.Count;
            totalKnown = !_layoutStreaming;
            if (!totalKnown && _chapterPageCounts.TryGetValue(_chapterIndex, out var est) && est > 0)
            {
                totalKnown = true;
                // 已排页数超过估算时以已排页数为准，避免比例 > 1 被钳成章末
                return Math.Max(est, realPages);
            }
            return realPages;
        }

        private void UpdatePageLabel()
        {
            if (_source == null || IsScrollMode) return;
            var progress = ComputeBookProgress();
            if (progress is { } p)
            {
                PageLabel.Text = $"{p.Page} / {p.Total}";
                return;
            }
            // 全书页数未知：退到本章口径（分页未排完时用估算页数，见 ChapterProgressDenominator）
            int totalPages = ChapterProgressDenominator(out var totalKnown);
            PageLabel.Text = totalKnown
                ? $"本章 {_currentPage + 1} / {totalPages}"
                : $"本章 {_currentPage + 1} / …";
        }

        /// <summary>
        /// 进度条位置：全书各章页数都已知时改为“全书页码”模式，Value = 全书页索引；
        /// 否则退回原来的「章索引 + 章内比例」模式。目录索引载入/后台补齐完成后
        /// 会再次调用，进度条立即从章节进度切换到全书进度（不会停留在章节比例上）。
        /// </summary>
        private void UpdateProgressSlider()
        {
            if (_source == null) return;
            // 跳转进行中不要写回“跳转前”的值：PointerCaptureLost 等事件会在
            // JumpToProgressAsync 期间调用 UpdateStatus，旧实现由此把滑块弹回去。
            if (_sliderJumping) return;
            // 拖动期间不要覆盖用户正在操作的值（松手跳转由 Slider_PointerReleased 负责
            // 写回真实位置）。但量程 Maximum 必须与底栏数字保持同一坐标系，任何时候都要同步：
            // 否则估算页码生效后 Maximum 仍停在章节量程，Value 却是全书页码，滑块就会显示
            // 错误比例（数字 55/457 对、滑块却跑到 95%）。Maximum 的同步不依赖拖动状态。
            var progress = ComputeBookProgress();
            bool pageMode = progress.HasValue;
            bool modeChanged = pageMode != _sliderPageMode;
            double oldMax = ProgressSlider.Maximum;
            _sliderPageMode = pageMode;

            double max = progress is { } pg
                ? Math.Max(1, pg.Total - 1)
                : Math.Max(1, (_source.ChapterCount - 1) + 0.999);

            // 量程与 Value 必须在同一个 _sliderUpdating 临界区内一起写：
            // 分开写时，设置 Maximum 会触发 WinUI 的 Value 钳制与 ValueChanged，
            // 若在两次写入之间被其它路径（估算载入/分页完成）重入，就会留下
            // 「Maximum 是页量程、Value 是章节值」的错配——这正是之前的 bug。
            // 拖动期间也要同步：不仅 Maximum 要切到新坐标系，Value 也要换成新坐标系下的
            // 当前真实位置。旧实现按「滑块值×量程比」线性缩放，但章节坐标与全书页坐标
            // 并不是同一比例尺（各章页数不同），缩放结果没有依据；直接取当前位置才准确。
            if (_sliderDragging)
            {
                if (Math.Abs(oldMax - max) > 0.0001 || modeChanged)
                {
                    double scaled;
                    if (progress is { } dragProgress)
                    {
                        scaled = dragProgress.Page - 1;
                    }
                    else if (IsScrollMode)
                    {
                        scaled = _chapterIndex + ClampFrac(_scrollFrac);
                    }
                    else
                    {
                        int totalPages = ChapterProgressDenominator(out var totalKnown);
                        var frac = totalKnown && totalPages > 0
                            ? ClampFrac((_currentPage + 1.0) / totalPages)
                            : (_pendingLayoutFraction is { } pending && double.IsFinite(pending)
                                ? ClampFrac(pending) : 0);
                        scaled = _chapterIndex + frac;
                    }
                    _sliderUpdating = true;
                    try
                    {
                        ProgressSlider.Maximum = max;
                        ProgressSlider.Value = Math.Clamp(scaled, ProgressSlider.Minimum, max);
                    }
                    finally { _sliderUpdating = false; }
                }
                return;
            }
            try
            {
                _sliderUpdating = true;
                if (Math.Abs(ProgressSlider.Maximum - max) > 0.0001)
                    ProgressSlider.Maximum = max;

                double value;
                if (progress is { } pp)
                {
                    // 与底栏数字同源：显示第 page 页 → 滑块 value = page - 1（0 基页索引）
                    value = pp.Page - 1;
                }
                else if (IsScrollMode)
                {
                    value = _chapterIndex + ClampFrac(_scrollFrac);
                }
                else
                {
                    // 分母与底栏数字同源（见 ChapterProgressDenominator）：分页未排完时
                    // 用估算页数，绝不拿「已排出的页数」当分母，否则重开书籍时进度会顶到章末。
                    int totalPages = ChapterProgressDenominator(out var totalKnown);
                    var frac = totalKnown && totalPages > 0
                        ? ClampFrac((_currentPage + 1.0) / totalPages)
                        : (_pendingLayoutFraction is { } pending && double.IsFinite(pending)
                            ? ClampFrac(pending) : 0);
                    value = _chapterIndex + frac;
                }

                ProgressSlider.Value = Math.Clamp(value, 0, max);
            }
            finally
            {
                _sliderUpdating = false;
            }
        }

        /// <summary>
        /// 顶栏章节名的取值优先级：
        /// 1) 当前条目是本章内的小节（带锚点）→ 用该小节标题，最精确；
        /// 2) 章节文件自身的标题（h1/h2）→ 目录条目指错文件或与正文不符时以它为准；
        /// 3) 当前目录条目 → “第 N 节”兜底。
        /// 注意 <paramref name="current"/> 可能是“前一个大章节的条目”（当前 spine
        /// 文件不在目录里时的回退高亮），这时不能拿它的标题冒充本章标题。
        /// </summary>
        private string PickChapterTitle(TocEntry? current)
        {
            bool sameChapter = current != null && current.ChapterIndex == _chapterIndex;
            if (sameChapter && !string.IsNullOrEmpty(current!.Anchor)) return current.Title;
            if (!string.IsNullOrWhiteSpace(_chapterHeading)) return _chapterHeading!;
            return sameChapter ? current!.Title : _source!.GetChapterTitle(_chapterIndex);
        }

        /// <summary>用「最后显示的位置」保存进度：排版进行中调用也不会把旧章位置
        /// 写进新章（_chapterIndex 此刻已指向正在排的新章）。</summary>
        private void SaveCommittedProgress()
        {
            if (_source == null || _source.ChapterCount == 0) return;
            // 还没有任何“真正显示过”的页时，_chapterIndex/_currentPage 仍是字段默认值 0，
            // 此时写盘会把用户上次的位置覆盖成章首。首屏 GoToPage 之前离页（含分页取消）
            // 必须放弃保存，而不是把默认值当成进度。
            if (_committedChapter < 0) return;
            _chapterIndex = _committedChapter;
            if (!IsScrollMode && _committedPage >= 0) _currentPage = _committedPage;
            SaveProgress();
        }

        private void SaveProgress()
        {
            if (_source == null || _source.ChapterCount == 0) return;
            // 分页模式下「按章内比例精修」还没落地（滚动→分页的首屏、改字号重排的首屏）：
            // 此刻 _currentPage 只是首屏占位页码，写进书库会把章首误存成阅读位置。
            // 等 ApplyPendingLayoutFraction 精确落位后自然会再存一次；用户自己翻过页
            //（_layoutFractionTurned）就不再等精修，按当前页存。
            if (!IsScrollMode && _pendingLayoutFraction is not null && !_layoutFractionTurned)
                return;
            _book.LastChapterIndex = _chapterIndex;
            if (IsScrollMode)
            {
                // 滚动比例与页码是两种量纲：只写 LastScrollFraction。
                // 旧实现同时把比例×1000 写进 LastPageIndex，导致下次用分页模式
                // 打开时把 0~1000 的比例当成页码，被钳到章节最后一页。
                _book.LastScrollFraction = _scrollFrac;
                _book.LastReadMode = "scroll";
            }
            else
            {
                _book.LastPageIndex = _currentPage;
                _book.LastReadMode = "page";
            }

            // 书库封面的「已读 N%」必须与底栏「14 / 1351」同一坐标系。
            // 旧公式按「章索引 ÷ 总章数」估算，章节长短不均时第 1 章就会被算成
            // 25%（4 章的书），而真实页码才 1% —— 用户看到的就是这个偏差。
            // 分页模式直接复用 ComputeBookProgress()，与底栏数字、进度条完全同源；
            // 滚动模式没有页码，改用全书页数估算表按「章前累计页 + 章内滚动比例」计算。
            var pageProgress = ComputeBookProgress();
            if (pageProgress is { } pg && pg.Total > 0)
            {
                _book.ProgressPercent = Math.Clamp((double)pg.Page / pg.Total * 100, 0, 100);
            }
            else if (IsScrollMode)
            {
                int bookTotal = TotalBookPages();
                int pagesBefore = bookTotal > 0 ? PagesBeforeChapter(_chapterIndex) : -1;
                if (bookTotal > 0 && pagesBefore >= 0)
                {
                    int chapterPages = Math.Max(1,
                        _chapterPageCounts.TryGetValue(_chapterIndex, out var cp) ? cp : 1);
                    double page = pagesBefore + ClampFrac(_scrollFrac) * chapterPages + 1;
                    _book.ProgressPercent = Math.Clamp(page / bookTotal * 100, 0, 100);
                }
                else
                {
                    _book.ProgressPercent = Math.Min(100,
                        (_chapterIndex + _scrollFrac) / _source.ChapterCount * 100);
                }
            }
            else
            {
                // 全书页数估算表尚未就绪：退回按住页比例的旧口径，等页数补齐后再存一次
                int totalPages = ChapterProgressDenominator(out var totalKnown);
                if (totalKnown)
                {
                    _book.ProgressPercent = Math.Min(100,
                        (_chapterIndex + (_currentPage + 1.0) / Math.Max(1, totalPages))
                        / _source.ChapterCount * 100);
                }
            }
            // 翻页 / 滚动非常高频，使用防抖保存，避免每次都全量重写 library.json
            LibraryService.RequestSave();
        }

        #endregion

        #region 翻页与章节切换

        /// <summary>
        /// 后台流式排版异常中断后的重试：保持当前页重排本章，并强制走流式续排，
        /// 让“首屏前缀”之外的块也重新有机会排出来。失败标记只清一次，
        /// 再次失败会重新置位，等用户下一次翻页再试，不会在后台无限重排。
        /// </summary>
        private async Task RetryFailedChapterLayoutAsync()
        {
            if (_left || _source == null) return;
            _layoutStreamFailed = false;
            App.Trace($"retry chapter layout after stream failure: chapter={_chapterIndex} " +
                      $"page={_currentPage} pages={_pages.Count}");
            await PaginateAsync(_chapterIndex, _currentPage, forceFullLayout: true);
        }

        private async void NextPageCore()
        {
          try
          {
            if (_isPaginating)
            {
                // 排版期间（图多章节可达数百毫秒）的翻页点击暂存到本轮结束后重放，
                // 避免被静默丢弃。同章内翻页此刻无意义（_pages 正在重建），
                // 重放时按最新排版结果重新判定「翻页 or 翻章」。
                _deferredPageTurn = Math.Clamp(_deferredPageTurn + 1, -4, 4);
                return;
            }
            // 用户已开始自己翻页：不再做「保持原位置」的精修，免得把他拉回去
            _layoutFractionTurned = true;
            if (IsScrollMode)
            {
                // 滚动模式：向下滚一屏；已到底部则进入下一章（从顶部开始）
                double step = ScrollHost.ViewportHeight * 0.9;
                if (ScrollHost.VerticalOffset + step < ScrollHost.ScrollableHeight - 1)
                    ScrollHost.ChangeView(null, ScrollHost.VerticalOffset + step, null, true);
                else if (_source != null && _chapterIndex < _source.ChapterCount - 1)
                {
                    _pendingScrollFrac = 0;
                    await PaginateAsync(_chapterIndex + 1, 0);
                }
                return;
            }
            // 翻页不唤醒顶/底栏（自动隐藏模式下栏位只由鼠标边缘位置控制）

            // 首屏前缀解析截断的章节：当前停在「解析边界页」上。此时
            // · 下一页可能还没内容（_pages 只有前缀那几页）→ 走下面的分支会直接
            //   跳到下一章，跳过本章余下正文；
            // · 即便有下一页，它也是按半截内容排的，翻过去会先看到一片空白、
            //   片刻后文字才"闪"出来。
            // 因此先重排一次并把目标页直接排出来（旧内容一直可见，不会白屏），
            // 重排后 HasMoreTopLevel 为 false，后续翻页走正常路径。
            // 用 forceFullLayout 走流式续排，避免 allowPartialParse:false 的整章
            // 一次性 XAML 物化在注音/表格多的章节把 UI 线程占死。
            if (_currentContent?.HasMoreTopLevel == true && _currentPage >= _pages.Count - 1)
            {
                await PaginateAsync(_chapterIndex, _currentPage + 1, forceFullLayout: true);
                return;
            }

            if (_currentPage < _pages.Count - 1) GoToPage(_currentPage + 1);
            else if (_layoutStreaming)
            {
                // 本章末尾页已显示，但后台排版流还没接上后面的页：
                // 只等「再多一页」——真正的页面级懒加载，而不是等整章排完。
                if (_layoutStreamingWait)
                {
                    _deferredPageTurn = Math.Clamp(_deferredPageTurn + 1, -4, 4);
                    return;
                }
                _layoutStreamingWait = true;
                try
                {
                    var completion = _layoutCompletionTask;
                    // 等待预算：正常补页在几十毫秒内完成，单轮 1500ms 已是数量级余量。
                    // 原实现只 await WhenAny(完成, 补页信号)，没有上限：若后台排版流
                    // 既不补页也不结束（ForceExtend 未生效、流被静默丢弃），这里会一直
                    // 空转等待，_layoutStreamingWait 长期为 true，此后每次翻页只累加
                    // _deferredPageTurn —— 用户看到的是「点了完全没反应」。
                    // 超预算即判定本章排版流停滞，置 _layoutStreamFailed，交给下面
                    // 已有的 RetryFailedChapterLayoutAsync 重排本章（不跳章、不丢正文）。
                    const int WaitSliceMs = 1500;
                    const int WaitSliceLimit = 2;
                    int starvedSlices = 0;
                    while (!_left && !_isPaginating && completion != null &&
                           _currentPage >= _pages.Count - 1 && !completion.IsCompleted)
                    {
                        int pagesBefore = _pages.Count;
                        var signal = new TaskCompletionSource<bool>(
                            TaskCreationOptions.RunContinuationsAsynchronously);
                        _layoutPageAvailable = signal;
                        // 注册后再复核：避免「注册前刚好补页/排完」的竞态导致空等
                        if (_pages.Count != pagesBefore || completion.IsCompleted) break;
                        // 批量模式下页数只在图片/表格与章末才增长：请求排版流在下个块之后
                        // 立刻延展一次溢出链，把「等整章排完」缩短为「等一个块」。
                        if (_layoutStreamState != null) _layoutStreamState.ForceExtend = true;
                        // 后台排版可能为省 CPU 已按需暂停：唤醒它继续生产下一页
                        RequestMoreLayout();
                        var timeout = Task.Delay(WaitSliceMs);
                        var winner = await Task.WhenAny(completion, signal.Task, timeout);
                        _layoutPageAvailable = null;
                        if (!ReferenceEquals(winner, timeout))
                        {
                            // 有补页或已排完：预算重新计
                            starvedSlices = 0;
                            continue;
                        }
                        if (++starvedSlices < WaitSliceLimit) continue; // 还在预算内：再等一轮
                        _layoutStreamFailed = true;
                        break;
                    }
                }
                finally
                {
                    _layoutPageAvailable = null;
                    _layoutStreamingWait = false;
                }
                if (_left) return;
                if (_isPaginating)
                {
                    // 等待期间后台整章补齐抢占了排版：这次翻页不能丢，
                    // 记录意图，等本轮 PaginateAsync 收尾后重放。
                    _deferredPageTurn = Math.Clamp(_deferredPageTurn + 1, -4, 4);
                    return;
                }
                // 这一次点击是否真的换来了一页：等待循环只在「已存在下一页」时退出，
                // 因此翻到的必然是**新生成的末页之后的**一页；只有一页都没等出来
                //（排版已结束）才谈得上进入下一章。原实现翻页后又用
                // `_currentPage >= _pages.Count - 1` 判章末，恰好把「刚翻到新生成的
                // 末页」误判成章末，直接把读者送进下一章、跳过本章剩余内容。
                bool advanced = _currentPage < _pages.Count - 1;
                if (advanced) GoToPage(_currentPage + 1);
                // 等待期间的连点在这里继续补（_pages 已齐，不会再进流式分支）
                if (_deferredPageTurn > 0) { _deferredPageTurn--; NextPageCore(); return; }
                if (!advanced && _currentPage >= _pages.Count - 1 && _layoutStreamFailed)
                {
                    // 后台排版异常中断：本章剩余正文还没排出来。重试本章而不是
                    // 跳下一章（旧行为会把未排出的内容整段跳过，且没有任何提示）。
                    await RetryFailedChapterLayoutAsync();
                    return;
                }
                if (!advanced && _currentPage >= _pages.Count - 1 && _source != null &&
                    _chapterIndex < _source.ChapterCount - 1)
                    await PaginateAsync(_chapterIndex + 1, 0);
            }
            else if (_layoutStreamFailed)
                await RetryFailedChapterLayoutAsync();
            else if (_source != null && _chapterIndex < _source.ChapterCount - 1)
                await PaginateAsync(_chapterIndex + 1, 0);
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.NextPageCore", ex); }
        }

        private async void PrevPageCore()
        {
          try
          {
            if (_isPaginating)
            {
                // 同 NextPageCore：排版期间暂存，本轮结束后重放
                _deferredPageTurn = Math.Clamp(_deferredPageTurn - 1, -4, 4);
                return;
            }
            // 同 NextPageCore：用户已主动翻页，放弃「保持原位置」的精修
            _layoutFractionTurned = true;
            if (IsScrollMode)
            {
                // 滚动模式：向上滚一屏；已到顶部则回到上一章（滚到底部）
                double step = ScrollHost.ViewportHeight * 0.9;
                if (ScrollHost.VerticalOffset - step > 1)
                    ScrollHost.ChangeView(null, ScrollHost.VerticalOffset - step, null, true);
                else if (_source != null && _chapterIndex > 0)
                {
                    await GoToPreviousChapterAsync();
                }
                return;
            }
            // 往回翻到上一章：若记录过该章最后停留页的正文锚点，直接定位到那一页；
            // 没有记录才退回“排完整章找末页”的慢路径。
            if (_currentPage > 0) GoToPage(_currentPage - 1);
            else if (_source != null && _chapterIndex > 0)
            {
                int prev = _chapterIndex - 1;
                if (_chapterEndAnchors.TryGetValue(prev, out var last))
                {
                    _pendingLayoutAnchor = last.Text;
                    await PaginateAsync(prev, Math.Max(0, last.Page));
                }
                else if (TryGetChapterLastPageAnchor(prev, out var lastPage))
                {
                    // 没有“最后停留页”记录，但有该章完整的页首索引：直接排到末页。
                    // PaginateAsync 会从章内索引里取出末页的正文锚点，跳过前面所有内容。
                    await PaginateAsync(prev, lastPage);
                }
                else
                {
                    // 无任何章末缓存：走统一入口的首屏快路径，不再整章前台排版
                    await GoToPreviousChapterAsync();
                }
            }
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.PrevPageCore", ex); }
        }

        /// <summary>
        /// 把键盘焦点交回阅读页自身。Page 的 PreviewKeyDown 只有在焦点位于页面子树
        /// 内时才会路由：进入阅读页时焦点还留在书架的卡片上；点窗口标题栏的书签 /
        /// 设置 / 目录后又停在窗口那排按钮上（它们不在本页子树里）；目录 / 设置
        /// 收起后，原来的焦点控件被折叠，焦点也丢了。这几种情况方向键都到不了
        /// 本页，表现就是“必须先点一下屏幕才能翻页”。
        /// Page 本身 IsTabStop=True、UseSystemFocusVisuals=False，取焦不会出现焦点框。
        /// </summary>
        private void FocusReaderSurface()
        {
            if (_left || !IsLoaded) return;
            // 面板 / 设置卡片还开着：焦点属于它们，不要抢
            if (_settingsOpen || _sidePaneOpenRequested) return;
            try { Focus(FocusState.Programmatic); } catch { }
        }

        /// <summary>
        /// 方向键翻页：使用隧道式 PreviewKeyDown —— 无论焦点落在页面哪个普通控件上
        /// （按钮、页面、空白处等），方向键都会先到达这里，翻页稳定可靠；
        /// 仅当焦点在进度滑块上时不拦截，交由滑块调节进度。
        /// 不使用 KeyboardAccelerator：系统会弹出“Left/Right”等按键提示卡片。
        /// </summary>
        protected override void OnPreviewKeyDown(KeyRoutedEventArgs e)
        {
            base.OnPreviewKeyDown(e);
            // 返回转场已经开始：不能再翻页改写「已提交位置」并保存到错误页码
            if (e.Handled || _left) return;
            // 设置卡片展开时 Esc 优先收起
            if (e.Key == VirtualKey.Escape && (_settingsOpen || _settingsCardClosing))
            {
                if (_settingsOpen) CloseSettingsCard();
                e.Handled = true;
                return;
            }
            // 注意：不再因 _isPaginating 丢弃按键——分页模式下方向键交由
            // NextPageCore/PrevPageCore 暂存到本轮结束后重放；滚动模式下
            // ScrollByPage 自带排版期守卫（滚动的是旧内容，无意义），行为不变。
            // 用目标态而非动画结束后的 _sidePaneOpen：侧栏滑入/收起的 220/60ms 内
            // 旧字段还是上一次状态，方向键会一边开面板一边翻正文。
            if (_sidePaneOpenRequested || _source == null) return;
            // 回链隐藏排版期间旧页仍在屏幕上：此时任何翻页/进度键都会露出尚未提交的新页并写错进度。
            if (_backlinkReveal != null)
            {
                e.Handled = true;
                return;
            }
            if (IsFocusOnProgressSlider()) return;

            if (IsScrollMode)
            {
                // 滚动模式：方向键 / 翻页键让阅读区滚动一屏（Space / PageDown 向下，PageUp 向上）
                switch (e.Key)
                {
                    case VirtualKey.Right:
                    case VirtualKey.Down:
                    case VirtualKey.PageDown:
                    case VirtualKey.Space:
                        ScrollByPage(1);
                        e.Handled = true;
                        break;
                    case VirtualKey.Left:
                    case VirtualKey.Up:
                    case VirtualKey.PageUp:
                        ScrollByPage(-1);
                        e.Handled = true;
                        break;
                }
                return;
            }

            switch (e.Key)
            {
                case VirtualKey.Right:
                case VirtualKey.Down:
                    NextPageCore();
                    e.Handled = true;
                    break;
                case VirtualKey.Left:
                case VirtualKey.Up:
                    PrevPageCore();
                    e.Handled = true;
                    break;
            }
        }

        /// <summary>滚动模式下按屏滚动阅读区（dir=+1 向下，-1 向上），并夹取到合法范围。</summary>
        private void ScrollByPage(int dir)
        {
            if (_isPaginating || !IsScrollMode) return;
            double step = ScrollHost.ViewportHeight * 0.9;
            double target = Math.Max(0, Math.Min(ScrollHost.VerticalOffset + dir * step, ScrollHost.ScrollableHeight));
            ScrollHost.ChangeView(null, target, null, true);
        }

        /// <summary>当前键盘焦点是否在进度滑块（含其内部 Thumb）上。</summary>
        private bool IsFocusOnProgressSlider()
        {
            if (this.XamlRoot == null) return false;
            if (FocusManager.GetFocusedElement(this.XamlRoot) is not DependencyObject d) return false;
            var node = d;
            while (node != null)
            {
                if (ReferenceEquals(node, ProgressSlider)) return true;
                node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
            }
            return false;
        }

        private void PageStage_Tapped(object sender, TappedRoutedEventArgs e)
        {
            // 正文里的 Hyperlink.Click 已消费这次点击：不能再当成左右边缘翻页
            if (BookLinkRouter.ConsumeRecentClick())
            {
                e.Handled = true;
                return;
            }

            // 点击两栏间隙 / 页边距等空白时，命中的是不可获焦的 PageStage，
            // 文本控件失焦后整棵树没有键盘焦点，方向键的 PreviewKeyDown 不再路由，
            // 表现为“点过空白后方向键翻页失灵，再点文字才恢复”。
            // 此时把键盘焦点收回到 Page 自身（IsTabStop=True、无系统焦点视觉），
            // 按键事件即以 Page 为目标路由，方向键翻页持续可用。
            // 点在正文（RichTextBlock / 溢出栏）上时不抢焦点，保留文字拖选能力。
            if (e.OriginalSource is not (RichTextBlock or RichTextBlockOverflow))
                Focus(FocusState.Programmatic);

            var pos = e.GetPosition(PageStage);
            var w = PageStage.ActualWidth;
            if (pos.X < w * 0.3) PrevPageCore();
            else if (pos.X > w * 0.7) NextPageCore();
            else ToggleChrome();
        }

        /// <summary>
        /// 滚动模式下的点击处理：左右边缘点击滚动一屏（类翻页），中央点击切换顶 / 底栏显隐；
        /// 正文上的拖选不受影响（Tapped 仅在轻点、不在拖拽时触发）。分页模式下 PageStage 已折叠，
        /// 本处理不会与之冲突。
        /// </summary>
        private void ScrollHost_Tapped(object sender, TappedRoutedEventArgs e)
        {
            // 正文里的 Hyperlink.Click 已消费这次点击：不能再当成左右边缘滚动
            if (BookLinkRouter.ConsumeRecentClick())
            {
                e.Handled = true;
                return;
            }

            // 点到章节末尾的“上一章 / 下一章”按钮时不拦截，交由按钮自身的 Click 处理
            if (e.OriginalSource is DependencyObject d && IsWithinButton(d)) return;

            // 点在正文（RichTextBlock）上时不抢焦点，保留文字拖选能力
            if (e.OriginalSource is not (RichTextBlock or RichTextBlockOverflow))
                Focus(FocusState.Programmatic);

            var pos = e.GetPosition(ScrollHost);
            var w = ScrollHost.ActualWidth;
            if (pos.X < w * 0.3) ScrollByPage(-1);
            else if (pos.X > w * 0.7) ScrollByPage(1);
            else ToggleChrome();
        }

        /// <summary>判断某个元素是否位于（章节末尾导航）按钮内部，避免点击按钮时触发滚动 / 切换栏。</summary>
        private static bool IsWithinButton(DependencyObject d)
        {
            var node = d;
            while (node != null)
            {
                if (node is Button) return true;
                node = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(node);
            }
            return false;
        }

        /// <summary>
        /// 滚动位置变化（用户拖拽或程序化滚动）时同步进度与保存。
        /// frac 通过 ScrollHost 当前偏移与可滚动高度即时算出，避免依赖外部记录。
        /// </summary>
        private void ScrollHost_ViewChanged(object sender, ScrollViewerViewChangedEventArgs e)
        {
            if (!IsScrollMode || _source == null || _left) return;
            // 分页/重排进行中，ScrollHost 里仍是旧章内容，而 _chapterIndex 已指向新章：
            // 此时记录偏移/保存会把旧章的滚动比例写进新章（打开即跳到末尾的典型原因）。
            // 分页结束后的 ChangeView 最终态会由 RenderScrollAsync / 本事件重新同步。
            if (_isPaginating) return;
            // 每个中间事件都刷新顶栏/书签状态并触发保存过于昂贵：惯性滚动一秒可产生
            // 上百次事件，而每次 UpdateStatus 都要扫描整份目录、刷新书签配色与滑块。
            // 偏移量每次都记录（书签/离开页面需要最新位置），界面与进度保存只做最终态。
            _scrollFrac = ScrollableFrac();
            if (e.IsIntermediate) return;
            UpdateStatus();
            SaveProgress();
            // 滚动停下时增量补齐新视口内的插图；滚动过程中（IsIntermediate）
            // 不触发，避免与惯性滚动抢解码资源（批次本身可被翻章取消）。
            RequestScrollImagesNearViewport();
        }

        private void ToggleChrome()
        {
            if (_autoHideTopBar || _idleHideBottomBar)
            {
                // 闲时隐藏模式下栏位只由鼠标边缘位置控制，点击中央不干预
                return;
            }
            // 非自动隐藏模式下顶栏已驻留窗口标题栏，点击阅读中央只切换底栏
            var show = !_bottomBarShown;
            SetChrome(show, show);
        }

        /// <summary>进入上一章末页（见 <see cref="GoToChapterEndAsync"/>）。</summary>
        private async Task GoToPreviousChapterAsync()
        {
            if (_left || _source == null || _chapterIndex <= 0) return;
            await GoToChapterEndAsync(_chapterIndex - 1);
        }

        /// <summary>
        /// 进入指定章节的末页（“上一章”按钮/翻页越界，以及跳过纯导航章节时的统一落位）：
        /// 所有"上一章"意图（按钮、暂存重放、翻页越界）的统一入口。
        /// 旧实现直接 PaginateAsync(ch-1, int.MaxValue)——章末目标页会被翻译成
        /// "整章前台排完才能确定页码"，复杂排版书（注音/表格/图片）会长时间独占
        /// UI 线程，窗口完全无响应且看不到任何新页。现在按已有数据分级落位：
        /// 最后停留页检查点 → 章末页检查点 → 首屏快出章首、后台排完再精修到末页。
        /// </summary>
        private async Task GoToChapterEndAsync(int prev)
        {
            if (_left || _source == null || prev < 0 || prev >= _source.ChapterCount) return;
            if (IsScrollMode)
            {
                // 滚动模式整章内容本来就要一次载入，位置由 _pendingScrollFrac 定位；
                // 用 int.MaxValue 当页码毫无意义，只会把前台排版拖进整章循环。
                _pendingScrollFrac = 1;
                await PaginateAsync(prev, 0);
                return;
            }
            // 读过上一章：用"最后停留页"正文锚点直达那一页（最快、最精确）
            if (_chapterEndAnchors.TryGetValue(prev, out var last) &&
                last.Page >= 0 && !string.IsNullOrEmpty(last.Text))
            {
                _pendingLayoutAnchor = last.Text;
                await PaginateAsync(prev, Math.Max(0, last.Page));
                return;
            }
            // 没读过但有完整页首索引：用章末页检查点直达，同样不必排整章
            if (TryGetChapterLastPageAnchor(prev, out var lastPage))
            {
                await PaginateAsync(prev, lastPage);
                return;
            }
            // 两者都没有：首屏只排一两页立即出图，后台把本章排完后由
            // ApplyPendingLayoutFraction 按最终页数精修到末页（改字号保持位置同一套机制）。
            await PaginateAsync(prev, 0, preserveFraction: 1.0);
        }

        private async void PrevChapter_Click(object sender, RoutedEventArgs e)
        {
          try
          {
            if (_source != null && _chapterIndex > 0)
            {
                if (_isPaginating)
                {
                    // 排版期间的翻章点击暂存到本轮结束后执行，避免被静默丢弃
                    _deferredChapterDelta = -1;
                    return;
                }
                await GoToPreviousChapterAsync();
            }
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.PrevChapter_Click", ex); }
        }

        private async void NextChapter_Click(object sender, RoutedEventArgs e)
        {
          try
          {
            if (_source != null && _chapterIndex < _source.ChapterCount - 1)
            {
                if (_isPaginating)
                {
                    // 排版期间的翻章点击暂存到本轮结束后执行，避免被静默丢弃
                    _deferredChapterDelta = 1;
                    return;
                }
                if (IsScrollMode) _pendingScrollFrac = 0; // 下一章从顶部开始
                await PaginateAsync(_chapterIndex + 1, 0);
            }
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.NextChapter_Click", ex); }
        }

        /// <summary>
        /// 执行暂存的翻章意图：边界检查后走与按钮点击完全相同的路径
        /// （滚动模式按章首/章末进入）。暂存计数先清零再执行，防止重入叠加。
        /// </summary>
        private async Task RunDeferredChapterJumpAsync()
        {
            int delta = _deferredChapterDelta;
            _deferredChapterDelta = 0;
            if (delta == 0 || _left || _source == null) return;
            int target = _chapterIndex + delta;
            if ((uint)target >= (uint)_source.ChapterCount) return;
            if (delta > 0)
            {
                if (IsScrollMode) _pendingScrollFrac = 0;
                await PaginateAsync(target, 0);
            }
            else
            {
                // 与"上一章"按钮走完全相同的落位路径，避免 int.MaxValue 触发整章前台排版
                await GoToPreviousChapterAsync();
            }
        }

        #endregion

        #region 进度条

        private void Slider_PointerPressed(object sender, PointerRoutedEventArgs e) => _sliderDragging = true;

        /// <summary>触摸被系统取消 / 指针捕获丢失时必须复位拖动标志，
        /// 否则进度条会永久停在“正在拖动”状态，后续跳转全部失效。</summary>
        private void Slider_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            _sliderDragging = false;
            // 松手后进入跳转时框架仍可能补发 CaptureLost：此时不能把滑块写回
            // 跳转前的位置，真正的值由 Slider_PointerReleased 在跳转结束后统一同步。
            if (_sliderJumping) return;
            // 取消拖动不跳转：立即把滑块写回当前阅读位置，
            // 避免「拖了没反应 / 进度条突然回弹」。
            try { UpdateStatus(); }
            catch (Exception ex) { App.Trace($"Slider cancel reset failed: {ex.Message}"); }
        }

        private async void Slider_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
          try
          {
            _sliderDragging = false;
            // 松手后框架可能还会补一次 ValueChanged（最终值量化提交）；若两次跳转
            // 并发，旧一轮会被取消并出现闪烁或跳错章。跳转期间统一抑制。
            _sliderJumping = true;
            try { await JumpToProgressAsync(ProgressSlider.Value); }
            finally { _sliderJumping = false; }
            // 无论跳转是否真正执行，结束后都把滑块同步到真实阅读位置：
            // 跳转期间 UpdateProgressSlider 被临时抑制，这里必须补一次，
            // 否则跳成功后滑块会留在拖动时的旧值。
            try { UpdateProgressSlider(); }
            catch (Exception ex) { App.Trace($"slider resync failed: {ex.Message}"); }
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.Slider_PointerReleased", ex); }
        }

        private async void ProgressSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
          try
          {
            if (_sliderJumping || _sliderDragging || _sliderUpdating ||
                _isPaginating || _source == null) return;
            // 点击 / 键盘产生的变化按整章跳转，保持「一次跨一章」的既有手感；
            // 拖动释放由 Slider_PointerReleased 直接传带章内小数比例的值。
            await JumpToProgressAsync(Math.Round(e.NewValue));
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.ProgressSlider_ValueChanged", ex); }
        }

        /// <summary>StepFrequency 改为 0.001 后，Slider 默认方向键只移动 0.001。
        /// 这里接管方向键 / Home / End，一次跨一章，避免微小步进反复触发整章分页。</summary>
        private async void ProgressSlider_KeyDown(object sender, KeyRoutedEventArgs e)
        {
          try
          {
            if (_source == null || _isPaginating) return;
            double delta = e.Key switch
            {
                VirtualKey.Right or VirtualKey.Up => 1,
                VirtualKey.Left or VirtualKey.Down => -1,
                VirtualKey.Home => -double.MaxValue,
                VirtualKey.End => double.MaxValue,
                _ => 0
            };
            if (delta == 0) return;
            e.Handled = true;
            if (_sliderPageMode)
            {
                // 全书页码模式：方向键一次一页，Home/End 到全书首/末页
                double target = e.Key switch
                {
                    VirtualKey.Right or VirtualKey.Up => ProgressSlider.Value + 1,
                    VirtualKey.Left or VirtualKey.Down => ProgressSlider.Value - 1,
                    VirtualKey.Home => ProgressSlider.Minimum,
                    VirtualKey.End => ProgressSlider.Maximum,
                    _ => ProgressSlider.Value
                };
                await JumpToProgressAsync(Math.Clamp(target,
                    ProgressSlider.Minimum, ProgressSlider.Maximum));
                return;
            }
            var chapter = Math.Round(ProgressSlider.Value) + delta;
            if (!double.IsFinite(chapter)) chapter = delta > 0 ? ProgressSlider.Maximum : ProgressSlider.Minimum;
            await JumpToProgressAsync(Math.Clamp(chapter,
                ProgressSlider.Minimum, ProgressSlider.Maximum));
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.ProgressSlider_KeyDown", ex); }
        }

        private async Task<bool> JumpToProgressAsync(double value)
        {
            if (_source == null) return false;
            if (_isPaginating)
            {
                // 分页进行中无法跳转：静默丢弃会把滑块留在用户拖到的错误位置。
                // 返回 false 让调用方把滑块写回真实位置（与底栏数字一致）。
                return false;
            }
            if (!IsScrollMode && _sliderPageMode)
            {
                int total = TotalBookPages();
                if (total > 0)
                {
                    int targetPage = Math.Clamp((int)Math.Round(value), 0, total - 1);
                    int chapter = FindChapterForBookPage(targetPage);
                    int before = PagesBeforeChapter(chapter);
                    int localEst = Math.Max(0, targetPage - before);
                    // 估算页 → 章内比例 → 由真实排版决定落点，绝不把估算页当真实页索引。
                    int estChapterPages = _chapterPageCounts.TryGetValue(chapter, out var ep) && ep > 0
                        ? ep : 1;
                    double estFrac = Math.Clamp((localEst + 0.5) / estChapterPages, 0, 0.999);
                    if (chapter == _chapterIndex)
                    {
                        // 同章：按比例落到当前章已排好的页（若比例极小按章首处理）
                        int realPage = Math.Clamp((int)Math.Floor(estFrac * _pages.Count), 0,
                            Math.Max(0, _pages.Count - 1));
                        if (realPage < _pages.Count)
                        {
                            GoToPage(realPage);
                            return true;
                        }
                    }
                    await PaginateAsync(chapter, 0,
                        preserveFraction: estFrac > 0.001 ? estFrac : (double?)null);
                    return true;
                }
            }
            var chapterIndex = (int)Math.Floor(value);
            chapterIndex = Math.Clamp(chapterIndex, 0, _source.ChapterCount - 1);
            var frac = ClampFrac(value - chapterIndex);
            if (IsScrollMode)
            {
                _pendingScrollFrac = frac;
                await PaginateAsync(chapterIndex, 0);
            }
            else
            {
                // 首屏先出页（不阻塞），章内比例等整章页数排全后再精确落位。
                // frac 接近 0 时按章首处理，保持与旧行为一致。
                await PaginateAsync(chapterIndex, 0,
                    preserveFraction: frac > 0.01 ? frac : (double?)null);
            }
            return true;
        }

        /// <summary>全书页码模式下，找到第 page 页（0 基）所属章节；页数已全部已知。</summary>
        private int FindChapterForBookPage(int page)
        {
            int acc = 0;
            for (int i = 0; i < _source!.ChapterCount; i++)
            {
                if (!_chapterPageCounts.TryGetValue(i, out var pages) || pages <= 0)
                    return i; // 索引不完整时保守落到该章，由 PaginateAsync 处理
                if (page < acc + pages) return i;
                acc += pages;
            }
            return Math.Max(0, _source.ChapterCount - 1);
        }

        /// <summary>
        /// 进度条悬浮提示文案：滚动模式显示章内百分比（与滑块量程一致）；
        /// 全书页码模式直接按页索引显示；章节模式优先显示全书「第 x / y 页」，
        /// 全书页数还未测完时临时退回本章页数。
        /// </summary>
        private string FormatProgressTip(double value)
        {
            if (_source == null || _source.ChapterCount <= 0) return "";
            if (IsScrollMode)
            {
                // 滚动模式没有页的概念，退回与底栏、滑块量程一致的章内百分比。
                // _scrollFrac 是当前章 ScrollHost 的滚动比例，不是全书比例，不能标成“全书”。
                var percent = Math.Clamp((int)Math.Round(_scrollFrac * 100), 0, 100);
                return $"本章 {percent}%";
            }
            if (_sliderPageMode)
            {
                int pageTotal = TotalBookPages();
                if (pageTotal > 0)
                {
                    int page = Math.Clamp((int)Math.Round(value) + 1, 1, pageTotal);
                    return $"第 {page} / {pageTotal} 页";
                }
            }

            int chapter = Math.Clamp((int)Math.Floor(value), 0, _source.ChapterCount - 1);
            var frac = ClampFrac(value - chapter);

            // 全书总页数 = 各章页数之和：只有所有章节都测过才成立
            int total = TotalBookPages();
            if (total > 0 && _chapterPageCounts.TryGetValue(chapter, out var chapterPages) &&
                chapterPages > 0)
            {
                int before = PagesBeforeChapter(chapter);
                int pageInChapter = Math.Clamp((int)Math.Round(frac * chapterPages) - 1,
                    0, chapterPages - 1);
                return $"第 {before + pageInChapter + 1} / {total} 页";
            }

            // 全书页数尚未测完：临时显示本章进度，不猜全书页码
            if (_chapterPageCounts.TryGetValue(chapter, out var localPages) && localPages > 0)
            {
                int pageInChapter = Math.Clamp((int)Math.Round(frac * localPages) - 1,
                    0, localPages - 1);
                return $"本章 {pageInChapter + 1} / {localPages} 页";
            }
            return $"本章 {Math.Clamp((int)Math.Round(frac * 100), 0, 100)}%";
        }

        /// <summary>第 chapter 章之前的累计页数；前面有章节页数未知时返回 -1（无法累计）。</summary>
        private int PagesBeforeChapter(int chapter)
        {
            if (chapter <= 0) return 0;
            EnsurePagePrefix();
            return chapter <= _pagePrefixKnownUpTo ? _pagePrefix[chapter] : -1;
        }

        /// <summary>全书总页数：所有章节页数都已测出时可用，否则返回 -1。</summary>
        private int TotalBookPages()
        {
            if (_source == null || _source.ChapterCount <= 0) return -1;
            EnsurePagePrefix();
            return _pagePrefixKnownUpTo == _source.ChapterCount
                ? _pagePrefix[_pagePrefixKnownUpTo] : -1;
        }

        /// <summary>页数表发生变化：作废前缀和缓存（下次读取时重建一次）。</summary>
        private void InvalidatePagePrefixCache() => _pageCountsVersion++;

        /// <summary>按需重建章节页数前缀和：O(章数) 只在页数表变化后执行一次，
        /// 之后的 TotalBookPages / PagesBeforeChapter 都是 O(1)。</summary>
        private void EnsurePagePrefix()
        {
            int chapterCount = _source?.ChapterCount ?? 0;
            if (_pagePrefixVersion == _pageCountsVersion &&
                _pagePrefixChapterCount == chapterCount) return;
            _pagePrefixVersion = _pageCountsVersion;
            _pagePrefixChapterCount = chapterCount;
            if (chapterCount <= 0)
            {
                _pagePrefix = Array.Empty<int>();
                _pagePrefixKnownUpTo = 0;
                return;
            }
            if (_pagePrefix.Length < chapterCount + 1)
                _pagePrefix = new int[chapterCount + 1];
            _pagePrefix[0] = 0;
            int i;
            for (i = 0; i < chapterCount; i++)
            {
                if (!_chapterPageCounts.TryGetValue(i, out var pages) || pages <= 0) break;
                _pagePrefix[i + 1] = _pagePrefix[i] + pages;
            }
            // 首个未知章之后的前缀和不再有意义，用 knownUpTo 限定可读范围
            _pagePrefixKnownUpTo = i;
        }

        #endregion

        #region 目录 / 书签

        private void TogglePane_Click(object sender, RoutedEventArgs e)
        {
            // 打开目录 / 书签前先收起设置卡片（点顶栏按钮时卡片在其下层，不拦截点击）
            if (_settingsOpen) CloseSettingsCard();
            SetSidePaneOpen(!_sidePaneOpenRequested);
        }

        /// <summary>
        /// 标题栏“目录”：打开侧栏并确保展示目录标签（上次停留在书签标签时也切回目录）。
        /// 与阅读区顶栏的目录/书签合并按钮不同，这里固定进入目录。
        /// </summary>
        private void ReaderToc_Click(object sender, RoutedEventArgs e)
        {
            if (_settingsOpen) CloseSettingsCard();
            // 再点一次收起：标题栏的“目录”是开关。
            // 旧实现只写“打开”，第二次点击能关掉其实是 SplitView 弹层的
            // light dismiss 顺手关的；换成页面内覆盖层后必须自己判断。
            if (_sidePaneOpenRequested)
            {
                SetSidePaneOpen(false);
                return;
            }
            SelectSidePane(0);
            SetSidePaneOpen(true);
        }

        /// <summary>
        /// 同步目录列表选中项到当前阅读位置（_chapterIndex + _currentPage），可选滚动定位。
        /// 选中项的计算见 ResolveCurrentTocEntry；值未变化时不重设，避免无谓的属性变更。
        /// 当前条目所在的大章节链被用户收起时：滚动定位前先展开到可见（打开目录即
        /// 看到当前章节）；否则高亮回退到最近可见祖先组行，不让高亮凭空消失。
        /// </summary>
        /// <param name="current">已解析好的当前条目（<see cref="UpdateStatus"/> 传入，
        /// 保证顶栏标题与高亮是同一个判定结果）；为 null 时内部自行解析。</param>
        private void SyncTocCurrentItem(bool scrollIntoView = false, TocEntry? current = null)
        {
            if (_source == null) return;
            var currentEntry = current ?? ResolveCurrentTocEntry();

            TocRow? row = currentEntry != null && _tocEntryToRow.TryGetValue(currentEntry, out var mapped)
                ? mapped : null;

            if (row != null && scrollIntoView)
            {
                // 展开当前行所有收起的祖先：必须自上而下（顶层祖先先展开，否则
                // 较近的祖先自身尚不可见，展开调用会被跳过，当前行无法露出）
                var ancestors = new List<TocRow>();
                for (var a = row.Parent; a != null; a = a.Parent) ancestors.Add(a);
                for (int i = ancestors.Count - 1; i >= 0; i--)
                    if (!ancestors[i].IsExpanded) SetTocGroupExpanded(ancestors[i], true);
            }
            else if (row != null && !IsTocRowVisible(row))
            {
                // 目前行被收起的祖先藏住：高亮回退到最近可见祖先组行
                var visible = row.Parent;
                while (visible != null && !IsTocRowVisible(visible)) visible = visible.Parent;
                row = visible;
            }

            if (!ReferenceEquals(TocList.SelectedItem, row))
                TocList.SelectedItem = row;
            if (row != null && scrollIntoView)
                TocList.ScrollIntoView(row);
        }

        /// <summary>行是否在目录显示集合中：其所有祖先组行都展开即可见。</summary>
        private bool IsTocRowVisible(TocRow row)
        {
            for (var a = row.Parent; a != null; a = a.Parent)
                if (!a.IsExpanded) return false;
            return true;
        }

        /// <summary>
        /// 把书源的扁平目录（Level 递增缩进）组织成层级行：Level 更小或相等的新条目
        /// 结束上一个组。默认全部展开，初始显示与旧版全量平铺一致，折叠是用户主动操作。
        /// </summary>
        private void BuildTocHierarchy(IReadOnlyList<TocEntry> toc)
        {
            // 捕获默认容器过渡（首次建树时）：折叠/展开期间临时抑制，操作后恢复
            _tocContainerTransitions ??= TocList.ItemContainerTransitions;

            // 跟踪指针在目录列表中的位置（仅挂一次）：供折叠/展开后恢复悬浮阴影。
            // 必须用 AddHandler 穿透已处理事件——列表项内部会把 PointerMoved 标记为
            // 已处理，普通订阅收不到，位置跟踪会完全失效。
            if (!_tocHoverWired)
            {
                _tocHoverWired = true;
                TocList.AddHandler(UIElement.PointerMovedEvent,
                    new Microsoft.UI.Xaml.Input.PointerEventHandler(TocList_PointerMoved),
                    handledEventsToo: true);
                TocList.AddHandler(UIElement.PointerExitedEvent,
                    new Microsoft.UI.Xaml.Input.PointerEventHandler(TocList_PointerExited),
                    handledEventsToo: true);
                // 滚动会使标题提示错位（提示锚定的是旧位置），滚轮一动立即收起
                TocList.AddHandler(UIElement.PointerWheelChangedEvent,
                    new Microsoft.UI.Xaml.Input.PointerEventHandler(TocList_PointerWheelChanged),
                    handledEventsToo: true);
            }

            _tocRoots.Clear();
            _tocEntryToRow.Clear();
            _tocDisplay.Clear();
            _chapterPageCounts.Clear();
            InvalidatePagePrefixCache();

            // 层级基准：书源个别条目的上级分组被跳过时，首批条目会从 Level = 1 起跳。
            // 若直接按原 Level 建树，同级兄弟会被误挂到前一个兄弟下面（形成假分组）。
            // 以最小 Level 为基准平移，保证首条必为根、同级条目必为同级。
            int baseLevel = toc.Count == 0 ? 0 : toc.Min(e => Math.Max(0, e.Level));

            var stack = new List<TocRow>();
            foreach (var entry in toc)
            {
                var row = new TocRow(entry);
                int level = Math.Max(0, Math.Max(0, entry.Level) - baseLevel);
                row.Level = level;
                while (stack.Count > level) stack.RemoveAt(stack.Count - 1);
                if (stack.Count == 0)
                {
                    _tocRoots.Add(row);
                }
                else
                {
                    row.Parent = stack[^1];
                    stack[^1].Children.Add(row);
                }
                stack.Add(row);
                _tocEntryToRow[entry] = row;
            }

            foreach (var root in _tocRoots) AppendVisibleSubtree(root);

            // 目录行页码：章首页码可立即确定；章内锚点页优先用已定位的真实页，
            // 未定位时按锚点顺序估算，排在本次排版起点之前的锚点再用已知上限收口。
            BuildTocOrdinals(toc);
            RefreshTocPageNumbers();
        }

        /// <summary>记录目录条目在所属章节内的顺序，供锚点尚未定位时按均匀分布估算章内页偏移。</summary>
        private void BuildTocOrdinals(IReadOnlyList<TocEntry> toc)
        {
            _tocEntryOrdinal.Clear();
            var totals = new Dictionary<int, int>();
            foreach (var entry in toc)
            {
                if (entry.ChapterIndex < 0) continue;
                totals[entry.ChapterIndex] = (totals.TryGetValue(entry.ChapterIndex, out var n) ? n : 0) + 1;
            }
            var seen = new Dictionary<int, int>();
            foreach (var entry in toc)
            {
                if (entry.ChapterIndex < 0) continue;
                int index = seen.TryGetValue(entry.ChapterIndex, out var s) ? s : 0;
                _tocEntryOrdinal[entry] = (index, totals[entry.ChapterIndex]);
                seen[entry.ChapterIndex] = index + 1;
            }
        }

        /// <summary>
        /// 后台载入「与排版无关」的章节估算页数表并套用到目录。结果按书缓存（内容哈希键），
        /// 首次打开按每章纯文本长度折算，成本远低于逐章 XAML 测量；此后换字号/边距/窗口
        /// 都不再重算。只有内容哈希或章节数变化才重建。
        /// </summary>
        private async Task LoadTocEstimateAsync(IBookSource opened)
        {
            int seq = Interlocked.Increment(ref _tocEstimateLoadSeq);
            var ct = _tocEstimateCts.Token;
            try
            {
                var result = await Task.Run(async () =>
                    await TocEstimateService.GetOrBuildAsync(_book, opened, ct).ConfigureAwait(false), ct);
                if (seq != Volatile.Read(ref _tocEstimateLoadSeq) || _left ||
                    !ReferenceEquals(_source, opened) || result == null)
                    return;

                var pages = result.ChapterPages;
                bool changed = false;
                for (int i = 0; i < pages.Length && i < opened.ChapterCount; i++)
                {
                    if (pages[i] <= 0) continue;
                    if (!_chapterPageCounts.TryGetValue(i, out var old) || old != pages[i])
                    {
                        _chapterPageCounts[i] = pages[i];
                        changed = true;
                    }
                }
                if (changed) InvalidatePagePrefixCache();
                // 全部章节的锚点正文偏移一次装入：未访问章节的目录条目也能按正文位置
                // 估算章内页，不再退化成按目录序号均摊。
                foreach (var kv in result.AnchorOffsets)
                {
                    if (kv.Key < 0 || kv.Key >= opened.ChapterCount) continue;
                    foreach (var anchor in kv.Value)
                        _anchorCharOffsets[(kv.Key, anchor.Key)] = anchor.Value;
                }
                if (changed || _tocEntryToRow.Count > 0)
                {
                    // RefreshTocPageNumbers 末尾已同步底栏页码与进度条，这里不重复调用
                    RefreshTocPageNumbers();
                }
                else if (_firstPaginationDone && !_isPaginating && !IsScrollMode)
                {
                    // 目录行还没建立（面板从未打开过）时 RefreshTocPageNumbers 不会被执行，
                    // 底栏与进度条就没人通知：估算表是「全书页码」模式的唯一数据源，
                    // 载入完成后必须立刻重算，否则进度条会一直停在章节比例，直到下次翻页。
                    // 首屏未就绪 / 排版进行中交给排版收尾时的 UpdateStatus。
                    UpdatePageLabel();
                    UpdateProgressSlider();
                }
                App.Trace($"TocEstimate applied chapters={pages.Length}");
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.Trace($"TocEstimate apply failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 刷新各目录行右侧页码：全书页码 = 前面各章「估算页数」之和 + 条目章内起始页 + 1。
        /// 章内起始页按条目在同章目录中的顺序估算；各章页数来自与排版无关的估算表
        ///（TocEstimateService）。页码纯展示，不参与跳转/锚点，故改版式无需重算。
        /// 估算表未载入时显示“…”。滚动模式没有页的概念，整列收起。
        /// </summary>
        private void RefreshTocPageNumbers()
        {
            if (_source == null) return;
            if (IsScrollMode)
            {
                foreach (var row in _tocEntryToRow.Values) row.SetPage(null, null);
                return;
            }

            int chapterCount = _source.ChapterCount;
            if (chapterCount <= 0)
            {
                foreach (var row in _tocEntryToRow.Values) row.SetPage(null, null);
                return;
            }
            // prefix[i] = 第 i 章之前的总页数；-1 表示前面仍有章节未测量，后续章无法累计
            var prefix = new int[chapterCount + 1];
            prefix[0] = 0;
            for (int i = 0; i < chapterCount; i++)
            {
                if (prefix[i] < 0)
                {
                    prefix[i + 1] = -1;
                    continue;
                }
                prefix[i + 1] = _chapterPageCounts.TryGetValue(i, out var pages) && pages > 0
                    ? prefix[i] + pages
                    : -1;
            }

            foreach (var (entry, row) in _tocEntryToRow)
            {
                if (entry.ChapterIndex < 0)
                {
                    row.SetPage(null, null);
                    continue;
                }
                int chapter = Math.Clamp(entry.ChapterIndex, 0, chapterCount - 1);
                if (prefix[chapter] < 0)
                {
                    // 估算表尚未载入（首次打开且缓存未命中）：先隐藏页码列，
                    // 不再显示永久的「正在计算页码…」占位；估算完成后
                    // LoadTocEstimateAsync 会再次调用本方法补上数字。
                    row.SetPage(null, null);
                    continue;
                }
                int chapterPages = _chapterPageCounts.TryGetValue(chapter, out var count) && count > 0
                    ? count : 0;
                int localPage;
                // 起点之前被 seek/裁块跳过的锚点：没有物化标记，真实页映射查不到。
                // 页码直接按解析时记下的正文字符位置折算（与 TocEstimateService 同
                // 口径），不依赖当前排版起点、章内进度分母或目录顺序。此前这类条目
                // 只记「起点前第几页」作上限，后续重排版清空该记录后会退回序号均摊：
                // 《战争与和平》第 6 章 120 估算页、两条目 → 「第一部」从 10 页跳成
                // 70 页，而同页的「第一册」仍是 10 页。
                if (chapterPages > 0 && !string.IsNullOrEmpty(entry.Anchor) &&
                    _anchorCharOffsets.TryGetValue((chapter, entry.Anchor), out var charOffset))
                {
                    localPage = Math.Clamp(
                        TocEstimateService.PageIndexAtCharOffset(charOffset), 0, chapterPages - 1);
                }
                // 本章目录项：锚点已在本章排版中定位到真实页时优先采用，而不是按目录
                // 序号均匀分摊。一章内含多个长短悬殊的小节时（如《吾辈是猫》11 节同
                // 在一个 XHTML 文件里），均匀分摊会把第 2 节估到 44 页、实际才 20 页。
                //
                // 关键：必须套用与底栏 ComputeBookProgress 完全相同的换算——
                // 真实页先按「章内分母」折算成比例，再乘到估算页数上。底栏展示的是
                // 换算后的估算页，而目录若直接拿真实页加前缀，同一位置就会出现
                // 「目录 55 页 / 底栏 67 页」的矛盾（排完章后真实页数 373 与估算 455
                // 不一致时差得更多）。两处同源同公式，页码才会一致。
                //
                // 必须是 else if：上面的正文字符位置是“锚点在章节里的绝对位置”，
                // 比这里的“页码近似值”和下面的“起点前页数上限”都精确。写成独立 if
                // 时，即使字符位置已把「第一部」算到第 10 页，只要 _anchorPageBeforeStart
                // 里还留着 resume 时的近似页数，后面的 else 链就会把结果覆盖成 13 页。
                else if (chapterPages > 0 && entry.ChapterIndex == _chapterIndex &&
                    !string.IsNullOrEmpty(entry.Anchor) &&
                    _anchorPageMap.TryGetValue(entry.Anchor, out var mapped))
                {
                    int denom = ChapterProgressDenominator(out _);
                    double frac = denom > 0 ? ClampFrac((mapped + 0.5) / denom) : 0;
                    localPage = Math.Clamp((int)Math.Floor(frac * chapterPages),
                        0, chapterPages - 1);
                }
                // 起点之前的锚点若没有留下正文偏移（例如随裁块被移除、解析器未给出
                // 偏移），仍可用 _anchorPageBeforeStart 作上限：锚点确定排在本次排版
                // 起点之前，页码不可能晚于起点前的最后一页，序号均摊超过上限时钳回。
                else if (chapterPages > 0 && entry.ChapterIndex == _chapterIndex &&
                    !string.IsNullOrEmpty(entry.Anchor) &&
                    _anchorPageBeforeStart.TryGetValue(entry.Anchor, out var beforeStart))
                {
                    int denom = ChapterProgressDenominator(out _);
                    int upper = denom > 0
                        ? Math.Clamp((int)Math.Floor(
                            ClampFrac((beforeStart + 0.5) / denom) * chapterPages),
                            0, chapterPages - 1)
                        : 0;
                    localPage = Math.Min(EstimatePageInChapter(entry, chapterPages), upper);
                }
                else if (chapterPages > 0)
                {
                    localPage = EstimatePageInChapter(entry, chapterPages);
                }
                else if (string.IsNullOrEmpty(entry.Anchor))
                {
                    localPage = 0; // 章首页：该章页数未知也能确定起始页
                }
                else
                {
                    // 该章页数未知且不是可立即确定的章首页：同样先隐藏页码列。
                    // 统一用空白而不是「正在计算页码…」，避免用户误以为计算卡死。
                    row.SetPage(null, null);
                    continue;
                }

                int pageNumber = prefix[chapter] + localPage + 1;
                // 真实锚点页可能与估算的全书总页数不同步：钳到总页数，
                // 避免目录出现「第 470 页 / 共 457 页」这种越界数字。
                int bookTotal = prefix[chapterCount];
                if (bookTotal > 0) pageNumber = Math.Min(pageNumber, bookTotal);
                // 页码为按字数折算的估算值（与排版无关），仅作展示。
                string tip = chapterPages > 0
                    ? $"全书第 {pageNumber} 页 · 本章第 {localPage + 1} 页 / 共 {chapterPages} 页"
                    : $"全书第 {pageNumber} 页";
                row.SetPage($"{pageNumber} 页", tip);
            }

            // 页数补齐后立即同步底栏页码与进度条：否则要等下一次翻页，
            // 底栏才会从「本章」切换成全书页码、进度条仍停在章节比例上。
            UpdatePageLabel();
            UpdateProgressSlider();
        }

        /// <summary>锚点尚未定位时的章内页偏移估算：按条目在本章目录中的顺序均匀分布。</summary>
        private int EstimatePageInChapter(TocEntry entry, int pageCount)
        {
            if (!_tocEntryOrdinal.TryGetValue(entry, out var ord) || ord.Count <= 1) return 0;
            return Math.Clamp((int)Math.Round((double)ord.Index / ord.Count * pageCount),
                0, pageCount - 1);
        }

        /// <summary>分页模式：本章排完版后仅刷新目录显示。真实页数只写入
        /// <see cref="_chapterFinalPageCounts"/> 供「回退上一章直达末页」等真实排版逻辑使用，
        /// 不再覆盖 <see cref="_chapterPageCounts"/>（目录展示统一用与排版无关的估算表），
        /// 也不再逐章写磁盘分页索引——目录页码不再依赖版式，无需按 layoutKey 缓存。</summary>
        private void RecordChapterTocPages(int chapter, int pageCount)
        {
            if (_source == null || pageCount <= 0) return;
            _chapterFinalPageCounts[chapter] = pageCount;
            // 目录未打开时不遍历全部目录行（长目录可达上千行，每章排完都刷新一次
            // 纯属浪费）；面板打开时会在 SidePane_PaneOpened / 切换标签时整体刷新。
            if (_sidePaneOpen && TocList.Visibility == Visibility.Visible)
                RefreshTocPageNumbers();
        }

        /// <summary>排版稳定后刷新目录页码：页码来自与排版无关的估算表，
        /// 面板可见时把已算好的页码刷进列表即可，不再逐章做 XAML 实测。</summary>
        private void SchedulePageCountFill()
        {
            if (_left || _source == null || IsScrollMode) return;
            if (_sidePaneOpen && TocList.Visibility == Visibility.Visible)
                RefreshTocPageNumbers();
        }



        /// <summary>底栏是否常显在阅读区底部：只看底栏自己的闲时隐藏设置。</summary>
        internal static bool IsBottomBarAlwaysVisible(ReaderSettings settings) =>
            !settings.HideBottomBarWhenIdle;

        /// <summary>
        /// 正文版心需要为底栏让出的底部高度。底栏常显时它整条压在阅读区底部，
        /// 必须从可用高度里扣掉，这样「下边距」才是文字底边到底栏顶边的间距；
        /// 隐藏模式下底栏只在鼠标贴边时浮现（悬在正文之上，不改变版心），因此为 0。
        /// </summary>
        internal static double BottomBarLayoutReserve(ReaderSettings settings) =>
            IsBottomBarAlwaysVisible(settings) ? BottomBarHeight : 0;

        /// <summary>
        /// 由阅读区尺寸 + 阅读设置计算书页几何与缓存键。分页与滚动两种排版入口
        /// 共用这一套公式，结果严格一致。
        /// </summary>
        internal static PaginationLayoutInfo ComputePaginationLayout(
            ReaderSettings settings, double stageWidth, double stageHeight,
            string? contentHash = null)
        {
            var stageW = Math.Max(320, stageWidth);
            var stageH = Math.Max(240, stageHeight);
            var cardW = Math.Max(MinCardWidth, stageW - settings.MarginLeft - settings.MarginRight);
            var cardH = Math.Max(MinCardHeight, stageH - settings.MarginTop
                                              - BottomBarLayoutReserve(settings) - settings.MarginBottom);
            // 拖动窗口会连续产生几百个略有差异的几何值，每个都生成一套新
            // layoutKey（已保存的按页检查点全部失配）。
            // 量化到 4px：书页宽高的档位变化肉眼几乎无感，各排版入口共用同一套
            // 量化几何，几何键与实际排版始终一致。
            cardW = Math.Max(MinCardWidth,
                Math.Round(cardW / 4.0, MidpointRounding.AwayFromZero) * 4.0);
            cardH = Math.Max(MinCardHeight,
                Math.Round(cardH / 4.0, MidpointRounding.AwayFromZero) * 4.0);
            // 滚动模式固定单栏整宽：RenderScrollAsync 的 RichTextBlock 宽度就是 cardW。
            // 若仍按双栏设置算成半宽栏，解析/分段会以半宽折行，而实际按整宽渲染，
            // 行数、锚点偏移和页数与真实排版全对不上（双栏开关在滚动模式下本就被禁用）。
            int columnsPerPage = !settings.ScrollMode &&
                                settings.TwoColumn &&
                                cardW - settings.ColumnGap >= MinColumnWidth * 2 ? 2 : 1;
            var colGap = columnsPerPage == 2 ? settings.ColumnGap : 0;
            var colW = (cardW - colGap * (columnsPerPage - 1)) / columnsPerPage;
            var colH = cardH;
            var key = PaginationLayoutKey.Build(settings, cardW, cardH,
                columnsPerPage, colW, colH, contentHash);
            return new PaginationLayoutInfo(cardW, cardH, columnsPerPage, colW, colH, key);
        }




        /// <summary>把 row 及其（递归）展开的子树按序追加到显示集合末尾。</summary>
        private void AppendVisibleSubtree(TocRow row)
        {
            _tocDisplay.Add(row);
            if (row.IsExpanded)
                foreach (var child in row.Children) AppendVisibleSubtree(child);
        }

        /// <summary>把 row 及其（递归）展开的子树按序插入显示集合的 pos 处，返回新末位。</summary>
        private int InsertVisibleSubtreeAt(TocRow row, int pos)
        {
            _tocDisplay.Insert(pos++, row);
            if (row.IsExpanded)
                foreach (var child in row.Children)
                    pos = InsertVisibleSubtreeAt(child, pos);
            return pos;
        }

        /// <summary>
        /// 切换组行展开态：只在显示集合中插入/移除该组的子树，其余行位置不动；
        /// 视觉推移全部由合成器动画显式驱动（初始态在集合变更的同一帧内写入，
        /// 每次必播），不依赖系统容器过渡的不定触发时机。
        /// </summary>
        private async void SetTocGroupExpanded(TocRow row, bool expanded)
        {
            // 行容器即将增删/位移，正在显示的标题提示会脱离原行，先收起
            HideTocTitleTip();
            if (!row.HasChildren || row.IsExpanded == expanded) return;
            if (_tocAnimating.Contains(row))
            {
                // 收起淡出窗口内再次点击：把「最后一次点击意图」立即写入展开态，
                // 收起流程在延时结束后按 IsExpanded 决定是取消收起还是继续移除。
                // 旧实现只处理「再次展开」，连点 展开→收起 时最后一次意图被丢弃，
                // 最终停在展开态；现在最终视觉始终等于最后一次点击。
                row.IsExpanded = expanded;
                return;
            }
            int index = _tocDisplay.IndexOf(row);
            if (index < 0) return; // 行本身被收起的祖先藏住：不可见即不可操作

            try
            {
                if (expanded)
                    AnimateTocExpand(row, index);
                else
                    await AnimateTocCollapseAsync(row, index);
            }
            catch (Exception ex)
            {
                // async void：不 catch 的话异常直接进事件分发，整页可能被终止
                App.Trace($"SetTocGroupExpanded failed: {ex}");
            }
        }

        /// <summary>
        /// 展开组行（同步，无等待阶段）：子树插入后同帧写入动画初始态——子行从父行
        /// 位置逐级“抽出”（透明 + 上方偏移，逐行错峰）淡入下滑到位，下方原有行从
        /// 上移 totalH 处平滑下推归位。容器未实际化（视口外）的行不做动画，滚入时自然呈现。
        /// </summary>
        private void AnimateTocExpand(TocRow row, int groupIndex)
        {
            row.IsExpanded = true;
            int insertStart = groupIndex + 1;

            SuppressTocTransitions();
            try
            {
                int pos = insertStart;
                foreach (var child in row.Children)
                    pos = InsertVisibleSubtreeAt(child, pos);
                int inserted = pos - insertStart;

                // 同步完成容器生成：动画初始态在本帧内写入，不会先闪现终态
                TocList.UpdateLayout();

                double rowH = MeasureTocRowHeight(insertStart);
                // 下推距离按“实际插入行的真实高度”累加：标题换行会让行高不一致，
                // 旧实现 inserted×rowH（首行高度）会让下方行多推/少推，末帧再被
                // 布局纠正，肉眼看到末尾“跳一下”。未实际化的行仍按 rowH 估算。
                double totalH = 0;
                for (int i = insertStart; i < insertStart + inserted; i++)
                {
                    totalH += TocList.ContainerFromIndex(i) is ListViewItem ic &&
                              ic.ActualHeight > 0
                        ? ic.ActualHeight
                        : rowH;
                }

                double acc = 0;
                int childIndex = 0;
                for (int i = insertStart; i < _tocDisplay.Count; i++)
                {
                    if (TocList.ContainerFromIndex(i) is not ListViewItem c) break;
                    if (i < insertStart + inserted)
                    {
                        // 子树行：从父行下方逐级抽出（累计偏移封顶，超长组不飞全程）
                        PlayTocRowIn(c, -Math.Min(acc, 240), childIndex);
                        acc += c.ActualHeight > 0 ? c.ActualHeight : rowH;
                        childIndex++;
                    }
                    else
                    {
                        // 下方原有行：从展开前的位置平滑下推归位
                        PlayTocRowShift(c, -totalH);
                    }
                }

                // 恢复选中高亮：若当前阅读位置在被展开的子树内（收起时高亮曾回退
                // 到本组行），现在该行已可见，重新对齐到原行
                SyncTocCurrentItem();
            }
            finally { RestoreTocTransitions(); }

            // 悬浮阴影恢复：集合变更、过渡恢复与选中变更都会把行容器视觉状态复位
            // 为 Normal，而指针未离行时 PointerEntered 不会再触发。必须等上述内部
            // 更新全部落定（延迟一拍）后再对指针所在行重放 PointerOver，否则会被
            // 后续复位覆盖。
            _ = DispatcherQueue.TryEnqueue(RefreshTocHoverAfterChange);
        }

        /// <summary>
        /// 收起组行（两阶段）：先原位淡出已实际化的子行（布局不动，下方行不跳）；
        /// 淡出完成后从显示集合移除该组子树，再把下方行从下移 totalH 处平滑上推归位。
        /// 等待期间列表若被并发修改（折叠其他组等），第二阶段按父链重新定位真正属于
        /// 该组的行再移除——只失去推移动画，绝不删错行。
        /// </summary>
        private async Task AnimateTocCollapseAsync(TocRow row, int groupIndex)
        {
            _tocAnimating.Add(row);
            try
            {
                row.IsExpanded = false; // 箭头立即转向；集合随淡出完成后收紧

                // 捕获本组已实际化的子行容器做淡出：必须止于子树边界，
                // 否则组下方仍在视口内的其他章节行也会被淡出再“弹回”，出现闪烁
                var fading = new List<ListViewItem>();
                for (int i = groupIndex + 1; i < _tocDisplay.Count; i++)
                {
                    if (!IsDescendantOf(_tocDisplay[i], row)) break;
                    if (TocList.ContainerFromIndex(i) is not ListViewItem c) break;
                    fading.Add(c);
                }
                double rowH = MeasureTocRowHeight(groupIndex + 1);
                // 先记下已实际化子行的真实高度：移除/回收容器后 ActualHeight 会归零，
                // 之后再算推移动画距离就只能退回统一行高（换行标题会算错）。
                double realizedH = 0;
                foreach (var c in fading)
                    realizedH += c.ActualHeight > 0 ? c.ActualHeight : rowH;
                PlayTocRowsOut(fading);

                // 等子行动画走完再移除容器，避免容器在仍可见时被复位/回收。
                await Task.Delay(TocFadeMs + 30);
                if (_left) return;
                if (row.IsExpanded)
                {
                    // 淡出窗口内用户又要求展开（见 SetTocGroupExpanded）：取消收起。
                    // 子树尚未从集合移除，只需把已淡出的子行恢复可见即可回到全展开态。
                    foreach (var c in fading) ResetTocRowOpacity(c);
                    SyncTocCurrentItem();
                    return;
                }

                SuppressTocTransitions();
                try
                {
                    // 按父链重新收集该组在显示集合中的全部后代行（位置可能已因并发
                    // 操作偏移，只能移除真正属于该组的行）
                    int idx = _tocDisplay.IndexOf(row);
                    if (idx < 0) return;
                    int removed = 0;
                    for (int i = idx + 1; i < _tocDisplay.Count;)
                    {
                        if (!IsDescendantOf(_tocDisplay[i], row)) break;
                        _tocDisplay.RemoveAt(i);
                        removed++;
                    }

                    // 复位淡出行的透明度（布局回收之前）：回收容器被复用时不得残留 0 透明度
                    foreach (var c in fading) ResetTocRowOpacity(c);

                    TocList.UpdateLayout();
                    if (removed > 0)
                    {
                        // 已实际化行用真实高度，未实际化（视口外、容器从未创建）
                        // 的行按首行高度估算，避免高矮行混排时推移动画错位。
                        double totalH = realizedH +
                            Math.Max(0, removed - fading.Count) * rowH;
                        for (int i = idx + 1; i < _tocDisplay.Count; i++)
                        {
                            if (TocList.ContainerFromIndex(i) is not ListViewItem c) break;
                            PlayTocRowShift(c, totalH);
                        }
                    }
                    // 选中行随子树移除后高亮会被 ListView 清空：重新对齐——当前阅读
                    // 位置在本组内时，高亮回退到本组行；再次展开时由展开流程恢复
                    SyncTocCurrentItem();
                }
                finally { RestoreTocTransitions(); }
            }
            finally { _tocAnimating.Remove(row); }

            // 悬浮阴影恢复：同 AnimateTocExpand —— 延迟一拍，等内部状态落定后重放
            _ = DispatcherQueue.TryEnqueue(RefreshTocHoverAfterChange);
        }

        /// <summary>node 是否为 ancestor 的后代行（沿父链回溯）。</summary>
        private static bool IsDescendantOf(TocRow node, TocRow ancestor)
        {
            for (var a = node.Parent; a != null; a = a.Parent)
                if (ReferenceEquals(a, ancestor)) return true;
            return false;
        }

        /// <summary>指针在目录内移动：记录位置（须穿透已处理事件，见挂接处）。</summary>
        private void TocList_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            _tocPointerPos = e.GetCurrentPoint(TocList).Position;
            _tocPointerInList = true;
        }

        /// <summary>指针离开目录：清除在列标记（Exited 为直接事件，只在离开列表时触发）。</summary>
        private void TocList_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            _tocPointerInList = false;
            HideTocTitleTip();
        }

        /// <summary>滚轮滚动目录：标题提示锚定在旧位置，立即收起避免错位。</summary>
        private void TocList_PointerWheelChanged(object sender, PointerRoutedEventArgs e) =>
            HideTocTitleTip();

        /// <summary>
        /// 折叠/展开后恢复悬浮阴影：集合增删会把行容器视觉状态复位为 Normal，而指针
        /// 未离行时不会再触发 PointerEntered，悬浮高亮就此丢失。此处按记录的指针位置
        /// 找到其所在行，手动重放 PointerOver 态（其余行本就已被复位，无需处理）。
        /// </summary>
        private void RefreshTocHoverAfterChange()
        {
            if (!_tocPointerInList || _tocPointerPos is not { } pos) return;
            // 目录行按视口虚拟化：滚动到中间时前面的行没有容器，旧实现遇到
            // ContainerFromIndex 返回 null 就 break，指针所在行永远扫描不到。
            // 改为直接遍历面板里已实际化的行容器，与索引无关，任意滚动位置都能命中。
            if (TocList.ItemsPanelRoot is not Panel panel) return;
            foreach (var child in panel.Children)
            {
                if (child is not ListViewItem c || c.ActualHeight <= 0) continue;
                var bounds = c.TransformToVisual(TocList)
                    .TransformBounds(new Windows.Foundation.Rect(0, 0, c.ActualWidth, c.ActualHeight));
                if (!bounds.Contains(pos)) continue;
                // 选中行须重放“选中+悬浮”组合态：直接放 PointerOver 会把选中行
                // 的背景换成普通悬浮灰，视觉上反而“变了”
                var state = ReferenceEquals(c.Content, TocList.SelectedItem)
                    ? "SelectedPointerOver" : "PointerOver";
                VisualStateManager.GoToState(c, state, useTransitions: false);
                return;
            }
        }

        /// <summary>
        /// 临时清空列表容器过渡：插入/移除时系统的 AddDelete/Reorder/Entrance 过渡
        /// 触发时机不定（虚拟化下经常不播），与显式合成动画叠加会互相打架；此时段
        /// 容器生成保持“哑”状态，操作完成后立即恢复默认（面板入场重播仍依赖它）。
        /// </summary>
        private void SuppressTocTransitions() =>
            TocList.ItemContainerTransitions = new TransitionCollection();

        private void RestoreTocTransitions() =>
            TocList.ItemContainerTransitions = _tocContainerTransitions;

        /// <summary>目录行高：取指定索引处已实际化容器的实际高度，未实际化时回退 44。</summary>
        private double MeasureTocRowHeight(int index)
        {
            if (TocList.ContainerFromIndex(index) is ListViewItem c && c.ActualHeight > 0)
                return c.ActualHeight;
            return 44;
        }

        /// <summary>把行容器的不透明度恢复为 1（取消淡出动画）：容器可能被回收复用，
        /// 必须 StopAnimation + 写回 1，否则会残留 0 透明度导致整行不可见。</summary>
        private static void ResetTocRowOpacity(ListViewItem container)
        {
            var visual = ElementCompositionPreview.GetElementVisual(container);
            visual.StopAnimation("Opacity");
            visual.Opacity = 1f;
        }

        /// <summary>
        /// 收起第一阶段：子行原位淡出（仅透明度，不位移——容器回收复用时无残留偏移），
        /// 从当前值开始，逐行小错峰；淡出期间布局不动，下方行不跳。
        /// </summary>
        private static void PlayTocRowsOut(List<ListViewItem> containers)
        {
            for (int i = 0; i < containers.Count; i++)
            {
                var visual = ElementCompositionPreview.GetElementVisual(containers[i]);
                var comp = visual.Compositor;
                var ease = comp.CreateCubicBezierEasingFunction(
                    new System.Numerics.Vector2(0.70f, 0.00f),
                    new System.Numerics.Vector2(1.00f, 0.35f));
                var anim = comp.CreateScalarKeyFrameAnimation();
                anim.Duration = TimeSpan.FromMilliseconds(TocFadeMs);
                anim.DelayTime = TimeSpan.FromMilliseconds(
                    Math.Min(i * TocFadeStaggerMs, TocFadeStaggerMaxMs));
                anim.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
                anim.InsertKeyFrame(1f, 0f, ease);
                visual.StartAnimation("Opacity", anim);
                // 一次收起可能上百行，逐行创建的动画/缓动函数当场释放，
                // 不让它们排队等 GC 终结器回收 COM 引用
                anim.Dispose();
                ease.Dispose();
            }
        }

        /// <summary>行入场（展开的子树行）：从 fromY 偏移淡入下滑到位，staggerIndex 控制错峰。
        /// 平移与淡出分别 StartAnimation，不走动画组——组内动画须各自设置 Target，
        /// 漏设会让整组静默失效（此前“展开无动效”的根因）。</summary>
        private static void PlayTocRowIn(ListViewItem container, double fromY, int staggerIndex)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(container, true);
            var visual = ElementCompositionPreview.GetElementVisual(container);
            var comp = visual.Compositor;
            var easing = comp.CreateCubicBezierEasingFunction(
                new System.Numerics.Vector2(0.10f, 0.90f),
                new System.Numerics.Vector2(0.20f, 1.00f));
            var delay = TimeSpan.FromMilliseconds(Math.Min(staggerIndex * 18, 180));

            var slide = comp.CreateVector3KeyFrameAnimation();
            slide.Duration = TimeSpan.FromMilliseconds(TocMoveMs);
            slide.DelayTime = delay;
            slide.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            slide.InsertKeyFrame(0f, new System.Numerics.Vector3(0, (float)fromY, 0));
            slide.InsertKeyFrame(1f, new System.Numerics.Vector3(0, 0, 0), easing);
            visual.StartAnimation("Translation", slide);

            var fade = comp.CreateScalarKeyFrameAnimation();
            fade.Duration = TimeSpan.FromMilliseconds(TocMoveMs);
            fade.DelayTime = delay;
            fade.DelayBehavior = AnimationDelayBehavior.SetInitialValueBeforeDelay;
            fade.InsertKeyFrame(0f, 0f);
            fade.InsertKeyFrame(1f, 1f, easing);
            visual.StartAnimation("Opacity", fade);
            slide.Dispose();
            fade.Dispose();
            easing.Dispose();
        }

        /// <summary>行推移：从 fromY 偏移平滑回到 0（展开=下方行下推，收起=下方行上推归位）。</summary>
        private static void PlayTocRowShift(ListViewItem container, double fromY)
        {
            ElementCompositionPreview.SetIsTranslationEnabled(container, true);
            var visual = ElementCompositionPreview.GetElementVisual(container);
            var comp = visual.Compositor;
            var ease = comp.CreateCubicBezierEasingFunction(
                new System.Numerics.Vector2(0.10f, 0.90f),
                new System.Numerics.Vector2(0.20f, 1.00f));
            var slide = comp.CreateVector3KeyFrameAnimation();
            slide.Target = "Translation";
            slide.Duration = TimeSpan.FromMilliseconds(TocMoveMs);
            slide.InsertKeyFrame(0f, new System.Numerics.Vector3(0, (float)fromY, 0));
            slide.InsertKeyFrame(1f, new System.Numerics.Vector3(0, 0, 0), ease);
            visual.StartAnimation("Translation", slide);
            slide.Dispose();
            ease.Dispose();
        }

        /// <summary>
        /// 箭头按下：标记 Handled 阻止事件冒泡到 ListViewBase——否则 ListView 会把这次
        /// 按下当成“调用所在项”的前半段而触发 ItemClick（跳转章节）。同时 Grid 不捕获
        /// 指针，祖先 ListViewItem 不会收到 PointerExited，悬浮底色 / 阴影全程不变。
        /// </summary>
        private void TocChevron_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            e.Handled = true; // 关键：拦住按下事件，ListViewBase 收不到 → 不触发 ItemClick
            if (sender is FrameworkElement fe) AnimateChevronScale(fe, 0.82f);
        }

        /// <summary>
        /// 箭头释放：等价于一次轻点，执行展开 / 收起该大章节下的小章节，仅折叠不跳转。
        /// 放在 PointerReleased（而非 Tapped）是因为 Tapped 路由事件并未参与 ListViewBase
        /// 的 ItemClick 判定，拦不住跳转；而按下已在 PointerPressed 拦住，此处安全执行动作。
        /// </summary>
        private void TocChevron_PointerReleased(object sender, PointerRoutedEventArgs e)
        {
            // 鼠标右键/中键释放不应触发展开；触摸与笔没有左键概念，不做过滤。
            // 注意判定方式：PointerReleased 触发时按键已经抬起，IsLeftButtonPressed
            // 恒为 false，用它过滤会把每一次鼠标左键释放都当成“非左键”而提前返回
            // （现象：箭头按下有缩放反馈，却从不折叠/展开）。必须用 PointerUpdateKind
            // 判断本次释放到底抬起的是哪一个键。
            if (e.Pointer.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse &&
                sender is UIElement chevron &&
                e.GetCurrentPoint(chevron).Properties.PointerUpdateKind
                    != Microsoft.UI.Input.PointerUpdateKind.LeftButtonReleased)
            {
                if (sender is FrameworkElement feCancel) AnimateChevronScale(feCancel, 1f);
                return;
            }
            if ((sender as FrameworkElement)?.DataContext is not TocRow row) return;
            SetTocGroupExpanded(row, !row.IsExpanded);
            if (sender is FrameworkElement fe) AnimateChevronScale(fe, 1f);
        }

        private void TocChevron_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (sender is FrameworkElement fe) AnimateChevronScale(fe, 1f);
        }

        /// <summary>触摸取消 / 捕获丢失时复位缩放，避免按下态被虚拟化容器复用后残留。</summary>
        private void TocChevron_PointerCanceled(object sender, PointerRoutedEventArgs e)
        {
            if (sender is FrameworkElement fe) AnimateChevronScale(fe, 1f);
        }

        /// <summary>用合成器把箭头绕中心平滑缩放到指定倍数。</summary>
        private static void AnimateChevronScale(FrameworkElement fe, float to)
        {
            var visual = ElementCompositionPreview.GetElementVisual(fe);
            visual.CenterPoint = new System.Numerics.Vector3(
                (float)fe.ActualWidth / 2f, (float)fe.ActualHeight / 2f, 0f);
            var anim = visual.Compositor.CreateVector3KeyFrameAnimation();
            anim.Duration = TimeSpan.FromMilliseconds(90);
            anim.Target = "Scale";
            anim.InsertKeyFrame(1f, new System.Numerics.Vector3(to, to, 1f));
            visual.StartAnimation("Scale", anim);
            anim.Dispose();
        }

        /// <summary>
        /// 计算当前阅读位置对应的目录条目，覆盖三种结构：
        /// 1) 本章在目录中有条目（含“一个 XHTML 文件 = 大章节章首 + 多个小章节锚点”
        ///    的常见 EPUB）：用分页时建立的“锚点→页码”映射，选起始页不晚于当前页
        ///    且最大的一组（章首条目视为第 0 页）；同一页的多个条目（如“第一册”
        ///    与紧随其后的“第一部”共用章首第 0 页）按目录顺序成组：当前页就是
        ///    该页时取组首条，每往后翻一页在组内推进一条，越过组尾停在最后一条；
        /// 2) 精确匹配 ChapterIndex 找不到任何条目（目录未覆盖的 spine 文件，如纯
        ///    标题大章节的扉页）：回退到 ChapterIndex 最接近且不大于当前章的目录条目，
        ///    即其所属大章节，而不是让高亮整片消失；
        /// 3) 当前位置在所有目录条目之前（封面 / 版权页等）：返回 null，不高亮。
        /// 锚点映射尚未建立（首次分页前）时退化为本章第一条，待 UpdateStatus 重算。
        /// </summary>
        private TocEntry? ResolveCurrentTocEntry()
        {
            if (_source == null) return null;
            var toc = _source.Toc;
            if (toc.Count == 0) return null;

            // 滚动模式：用“锚点 → 滚动偏移”映射判定当前小节，逻辑与分页模式同构
            if (IsScrollMode)
            {
                double cur = ScrollHost.VerticalOffset;
                TocEntry? sChapterFirst = null;
                TocEntry? sChapterBest = null;
                double sBestOff = double.MinValue;
                TocEntry? sPreceding = null;
                int sPrecedingChapter = -1;
                bool sMapUsable = _anchorScrollMap.Count > 0;

                foreach (var entry in toc)
                {
                    if (entry.ChapterIndex < 0) continue;
                    if (entry.ChapterIndex < _chapterIndex)
                    {
                        if (entry.ChapterIndex >= sPrecedingChapter)
                        {
                            sPreceding = entry;
                            sPrecedingChapter = entry.ChapterIndex;
                        }
                        continue;
                    }
                    if (entry.ChapterIndex > _chapterIndex) continue;

                    sChapterFirst ??= entry;

                    double startOff;
                    if (string.IsNullOrEmpty(entry.Anchor)) startOff = 0;
                    else if (!sMapUsable || !_anchorScrollMap.TryGetValue(entry.Anchor, out startOff)) continue;

                    // 起始偏移 <= 当前偏移中最大的那条；同一偏移（同一文件被多个条目
                    // 共用，如多个“Part”指向同一个分隔文件）取目录中靠前者——即该文件的
                    // 章首条目，而不是目录里排在后面的其他条目
                    if (startOff <= cur && startOff > sBestOff)
                    {
                        sChapterBest = entry;
                        sBestOff = startOff;
                    }
                }
                return sChapterBest ?? sChapterFirst ?? sPreceding;
            }

            TocEntry? sameChapterFirst = null;
            TocEntry? sameChapterBest = null;
            int sameBestPage = int.MinValue;
            // 起始页相同的一组目录条目（按目录顺序）。同一 XHTML 里多个标题
            // 锚点落在同一页时，靠“页”已无法区分，需在该组内按页推进。
            var samePageGroup = new List<TocEntry>();
            TocEntry? preceding = null;
            int precedingChapter = -1;

            foreach (var entry in toc)
            {
                // 无链接的分组标题（ChapterIndex = -1）只用于展示层级，不参与位置判定
                if (entry.ChapterIndex < 0) continue;
                if (entry.ChapterIndex < _chapterIndex)
                {
                    // 取索引最接近当前章的；同索引（同文件的其他锚点）取目录后者
                    if (entry.ChapterIndex >= precedingChapter)
                    {
                        preceding = entry;
                        precedingChapter = entry.ChapterIndex;
                    }
                    continue;
                }
                if (entry.ChapterIndex > _chapterIndex) continue;

                sameChapterFirst ??= entry;

                int startPage;
                if (string.IsNullOrEmpty(entry.Anchor))
                {
                    startPage = 0; // 章首条目：本章第 0 页
                }
                else if (!_anchorPageMap.TryGetValue(entry.Anchor, out startPage))
                {
                    // 重开书籍/检查点回退时，起点之前的正文没有物化，这些锚点不会
                    // 有真实页码；但它们已知排在本次排版起点之前，仍可参与“同页组”
                    // 判定。否则「第一册」「第一部」会整体退化到章首条目（第一册）。
                    if (!_anchorPageBeforeStart.TryGetValue(entry.Anchor, out startPage))
                    {
                        // 锚点页码未知（首轮分页前的瞬时状态）：不参与精确选择
                        continue;
                    }
                }

                // 起始页 <= 当前页的最大者（目录顺序即文档顺序）= 当前所在小节。
                // 同一 XHTML 里可能有多个标题锚点落在同一页：《战争与和平》
                // part0006.xhtml 的 a007「第一册」与 b001「第一部」都在章首第 0 页。
                // 旧规则 startPage > sameBestPage 对同页条目永远取靠前者，翻页后
                // 高亮仍停在「第一册」。改为把同页条目按顺序成组：
                // 当前页 == 该页 → 取组首条（第一册）；每往后翻一页推进一条，
                // 越过组尾则停在最后一条（第一部）。
                if (startPage <= _currentPage)
                {
                    if (startPage > sameBestPage)
                    {
                        sameChapterBest = entry;
                        sameBestPage = startPage;
                        samePageGroup.Clear();
                        samePageGroup.Add(entry);
                    }
                    else if (startPage == sameBestPage)
                    {
                        samePageGroup.Add(entry);
                        int offset = Math.Max(0, _currentPage - sameBestPage);
                        sameChapterBest = samePageGroup[Math.Min(offset, samePageGroup.Count - 1)];
                    }
                }
            }

            return sameChapterBest ?? sameChapterFirst ?? preceding;
        }

        /// <summary>
        /// 目录标题指针进入：仅当章节名被省略号截断时才延迟弹出完整标题。
        /// 每次悬停都重新判断截断状态并重建内容——容器回收复用后标题换成长文本时
        /// 不会因为“截断状态没翻转”而漏掉提示，也不会继续挂旧标题。
        /// </summary>
        private void TocTitle_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is not TextBlock tb || string.IsNullOrEmpty(tb.Text)) return;
            if (!tb.IsTextTrimmed)
            {
                // 标题完整可见：不打扰；顺带清掉可能残留的提示（容器刚被复用）
                HideTocTitleTip();
                return;
            }
            if (_tocTitleTipTarget == tb && _tocTitleTip is { IsOpen: true }) return;

            HideTocTitleTip();
            _tocTitleTipPending = tb;
            var timer = EnsureTocTitleTipTimer();
            timer.Stop();
            timer.Start();
        }

        private void TocTitle_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (ReferenceEquals(_tocTitleTipPending, sender) ||
                ReferenceEquals(_tocTitleTipTarget, sender))
                HideTocTitleTip();
        }

        /// <summary>容器回收/列表滚动出视口时收起：目标已离树，提示不能继续挂在那里。</summary>
        private void TocTitle_Unloaded(object sender, RoutedEventArgs e)
        {
            if (ReferenceEquals(_tocTitleTipPending, sender) ||
                ReferenceEquals(_tocTitleTipTarget, sender))
                HideTocTitleTip();
        }

        private Microsoft.UI.Dispatching.DispatcherQueueTimer EnsureTocTitleTipTimer()
        {
            if (_tocTitleTipTimer != null) return _tocTitleTipTimer;
            var timer = DispatcherQueue.CreateTimer();
            timer.Interval = TimeSpan.FromMilliseconds(TocTitleTipDelayMs);
            timer.IsRepeating = false;
            timer.Tick += TocTitleTipTimer_Tick;
            _tocTitleTipTimer = timer;
            return timer;
        }

        private void TocTitleTipTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            sender.Stop();
            var tb = _tocTitleTipPending;
            _tocTitleTipPending = null;
            // 延迟期间指针移走/容器被回收时，PointerExited / Unloaded 已取消本轮计时；
            // 这里再确认目标仍在树上（容器回收后 XamlRoot 为空）
            if (tb == null || tb.XamlRoot == null) return;
            if (string.IsNullOrEmpty(tb.Text) || !tb.IsTextTrimmed) return;
            ShowTocTitleTip(tb);
        }

        /// <summary>
        /// 手动打开完整标题提示：先关旧提示再挂到新目标，避免 PlacementTarget 残留。
        /// ToolTip 需经 ToolTipService 关联到目标元素才有 XamlRoot / 位置参照；
        /// 指针已在目标上，系统自身的延迟显示不会重复触发，这里直接打开。
        /// </summary>
        private void ShowTocTitleTip(TextBlock tb)
        {
            if (_tocTitleTip == null || _tocTitleTipText == null)
            {
                _tocTitleTipText = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 360 };
                _tocTitleTip = new ToolTip
                {
                    Placement = PlacementMode.Bottom,
                    Content = _tocTitleTipText
                };
            }

            if (_tocTitleTip.IsOpen) _tocTitleTip.IsOpen = false;
            _tocTitleTipText.Text = tb.Text;
            _tocTitleTipTarget = tb;
            ToolTipService.SetToolTip(tb, _tocTitleTip);
            _tocTitleTip.PlacementTarget = tb;
            _tocTitleTip.IsOpen = true;
        }

        /// <summary>收起标题提示并解除目标关联（含尚未到时的待显示请求）。</summary>
        private void HideTocTitleTip()
        {
            _tocTitleTipTimer?.Stop();
            _tocTitleTipPending = null;
            if (_tocTitleTip is { IsOpen: true } tip) tip.IsOpen = false;
            if (_tocTitleTipTarget is { } target)
            {
                _tocTitleTipTarget = null;
                // 解除关联：否则系统 ToolTipService 下次悬停该元素时会自动弹出，
                // 而容器复用时内容可能已经过期
                ToolTipService.SetToolTip(target, null);
            }
            if (_tocTitleTip != null) _tocTitleTip.PlacementTarget = null;
        }

        /// <summary>目录的键盘等价操作：折叠箭头 Grid 不可聚焦，纯键盘用户原先
        /// 无法展开/收起分组。在列表上用 ←/→ 作用于当前选中行（ListView 已是
        /// SelectionMode=Single，方向键可选中行）。</summary>
        private void TocList_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key is not (Windows.System.VirtualKey.Left or Windows.System.VirtualKey.Right)) return;
            if (TocList.SelectedItem is not TocRow row) return;
            if (row.ChevronVisibility != Visibility.Visible) return; // 叶子行没有折叠语义
            e.Handled = true;
            SetTocGroupExpanded(row, e.Key == Windows.System.VirtualKey.Right);
        }

        private async void TocList_ItemClick(object sender, ItemClickEventArgs e)
        {
          try
          {
            HideTocTitleTip();
            if (e.ClickedItem is not TocRow row) return;

            // 无链接的分组标题（如“第一部”）：只切换展开态，不跳转也不关面板
            if (row.Entry.ChapterIndex < 0)
            {
                if (row.HasChildren) SetTocGroupExpanded(row, !row.IsExpanded);
                return;
            }

            SetSidePaneOpen(false);

            if (_isPaginating)
            {
                // 排版期间点击不再静默丢弃：暂存到本轮结束后执行（见 PaginateAsync 末尾）
                _deferredTocJump = row;
                return;
            }
            await NavigateToTocRowAsync(row);
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.TocList_ItemClick", ex); }
        }

        /// <summary>
        /// 目录条目跳转：同一章内优先查“锚点→页”映射瞬时到达；跨章或章首走分页。
        /// 关键是任何失败路径都不能把读者甩回章首或覆盖阅读进度。
        /// </summary>
        private async Task NavigateToTocRowAsync(TocRow row)
        {
            var entry = row.Entry;
            if (entry.ChapterIndex < 0) return; // 防御：分组标题不导航

            // 分组行链接退化兜底：转换工具生成的“第 N 部 / Part N”可能指向前一部
            // 正文所在的文件（多个分组共用同一个分部文件与旧锚点）。这类目标要把
            // 读者送回已经读过的内容，点目录自然“跳错”；改用本组第一个可定位后代。
            var redirected = ResolveDegradedGroupTarget(row, entry);
            if (redirected != null) entry = redirected;

            if (IsScrollMode)
            {
                if (entry.ChapterIndex == _chapterIndex)
                {
                    if (string.IsNullOrEmpty(entry.Anchor))
                    {
                        ScrollHost.ChangeView(null, 0, null, true);
                        _scrollFrac = 0;
                        UpdateStatus();
                        SaveProgress();
                        return;
                    }
                    if (_anchorScrollMap.TryGetValue(entry.Anchor, out var off))
                    {
                        ScrollHost.ChangeView(null, off, null, true);
                        // 不能立刻读 VerticalOffset（下一帧才更新），否则进度条弹回原处、
                        // 离页时保存的也是跳转前的位置
                        _scrollFrac = ScrollFracForOffset(off);
                        UpdateStatus();
                        SaveProgress();
                        return;
                    }
                    if (_currentAnchors.ContainsKey(entry.Anchor))
                    {
                        // 锚点已登记但本次布局尚未定位到：重排一次，失败时停留在当前位置
                        await PaginateAsync(entry.ChapterIndex, _currentPage, entry.Anchor);
                        return;
                    }
                    // 本章正文中确实不存在该锚点：只有章首条目回到章首才符合其语义，
                    // 其余条目一律停留在当前位置（同章锚点跳转不得把读者甩回章首）
                    if (IsTocChapterStartEntry(entry))
                    {
                        ScrollHost.ChangeView(null, 0, null, true);
                        _scrollFrac = 0;
                        UpdateStatus();
                        SaveProgress();
                        return;
                    }
                    App.Trace($"TOC anchor '{entry.Anchor}' missing in chapter {entry.ChapterIndex}, " +
                              $"keep scroll offset {ScrollHost.VerticalOffset:F0}");
                    return;
                }
                // 跨章 / 章首：走分页（滚动模式按章首进入）
                _pendingScrollFrac = 0;
                await PaginateAsync(entry.ChapterIndex, 0, entry.Anchor);
                return;
            }

            if (entry.ChapterIndex == _chapterIndex)
            {
                if (string.IsNullOrEmpty(entry.Anchor))
                {
                    GoToPage(0);
                    return;
                }

                // 远端小节锚点（如长篇里靠后的"第九节"）要等流式解析推进到它所在
                // 位置才会登记到 _currentAnchors。若此刻还没登记、后台整章排版仍在跑，
                // 先等它排完再判定"锚点是否存在"——否则会把"还没解析到"误判成
                // "正文里没有"，直接停留在当前页，表现为点目录没反应/跳错位置。
                if (!_currentAnchors.ContainsKey(entry.Anchor) &&
                    _layoutStreaming && _layoutCompletionTask is { IsCompleted: false })
                {
                    BeginLoadingIndicator();
                    try
                    {
                        RequestMoreLayout(all: true);
                        await _layoutCompletionTask;
                    }
                    finally
                    {
                        EndLoadingIndicator();
                    }
                }

                // 映射尚未建立（刚打开本章的瞬时窗口）时按需补建一次，避免为一次
                // 小节跳转把整章重新排版
                if (_anchorPageMap.Count == 0 && _currentAnchors.Count > 0)
                    BuildAnchorPageMap();
                if (_anchorPageMap.TryGetValue(entry.Anchor, out var samePage))
                {
                    GoToPage(samePage);
                    return;
                }

                if (_currentAnchors.ContainsKey(entry.Anchor))
                {
                    // 流式排版还没跑到锚点所在页：等后台把整章排完再补一次映射
                    if (_layoutStreaming && _layoutCompletionTask != null)
                    {
                        // 按需排版可能已暂停：明确请求整章排完再等，避免一直等不到
                        RequestMoreLayout(all: true);
                        await _layoutCompletionTask;
                    }
                    BuildAnchorPageMap();
                    if (_anchorPageMap.TryGetValue(entry.Anchor, out var latePage))
                    {
                        GoToPage(latePage);
                        return;
                    }

                    // 目标页尚未挂树（懒加载窗口外的远端锚点）：临时分批挂树补全映射
                    await MapAllAnchorsAsync(_paginateCts.Token);
                    if (_anchorPageMap.TryGetValue(entry.Anchor, out latePage))
                    {
                        GoToPage(latePage);
                        return;
                    }

                    // 映射仍缺失：重排一次，失败时仍停留在当前页，绝不回退到章首
                    await PaginateAsync(entry.ChapterIndex, _currentPage, entry.Anchor);
                    return;
                }

                // 该锚点在本次排版的起点之前（重开书籍 / 检查点回退时被 seek 跳过或
                // 随裁块移除，正文里没有它的标记元素）：目录条目本身有效，必须从章首
                // 重排一次把它重新登记，否则点击会被误判成“正文没有这个锚点”而毫无反应。
                if (_anchorPageBeforeStart.ContainsKey(entry.Anchor))
                {
                    await PaginateAsync(entry.ChapterIndex, 0, entry.Anchor);
                    return;
                }

                // 本章正文中确实不存在该锚点（目录与正文不一致）：章首条目按“跳到本章
                // 开头”处理；其余条目停留在当前页——把读者甩回章首正是“跳错”的观感
                if (IsTocChapterStartEntry(entry))
                {
                    GoToPage(0);
                    return;
                }
                App.Trace($"TOC anchor '{entry.Anchor}' missing in chapter {entry.ChapterIndex}, " +
                          $"keep page {_currentPage}");
                return;
            }

            // 跨章/章首：走分页（旧内容保留到新页就绪，缓存命中时几乎瞬时）
            await PaginateAsync(entry.ChapterIndex, 0, entry.Anchor);
        }

        #region 正文超链接

        /// <summary>
        /// 正文 Hyperlink.Click 的统一入口（由 BookLinkRouter 静态路由投递）。
        /// 链接是正文排版的一部分：任何解析/导航失败都只能「原地不动」，
        /// 绝不能让阅读页崩掉，也不能把读者甩回章首。
        /// </summary>
        private async Task OnBookLinkAsync(BookLinkData data)
        {
            if (_left || _source == null) return;
            try
            {
                if (_source is not IBookLinkSource resolver) return;
                var target = resolver.ResolveLink(data.Href, data.SourceHref, _chapterIndex);
                App.Trace($"BookLink: href='{data.Href}' src='{data.SourceHref}' " +
                          $"=> {target?.Kind.ToString() ?? "null"}" +
                          $" chapter={target?.ChapterIndex} anchor='{target?.Anchor}'");
                if (target == null || target.Kind == BookLinkKind.Ignore)
                {
                    // 点到了没有去向的链接（坏锚点、spine 外文件等）：树没有重建，
                    // 但点击本身不会让 Page 拿到键盘焦点，方向键照样会失灵，
                    // 同样要把焦点交回本页
                    DispatcherQueue.TryEnqueue(FocusReaderSurface);
                    return;
                }

                // 脚注/尾注：本章注释表里有这个锚点就直接弹出注释，
                // 不跳章、也不要求注释段落已经排进可视树——注释通常在章末，
                // 正文只排了前几页时也能立即看到内容。普通正文链接不受影响。
                if (target.Kind == BookLinkKind.Chapter &&
                    target.ChapterIndex == _chapterIndex &&
                    _chapterNotesIndex == _chapterIndex &&
                    !string.IsNullOrEmpty(target.Anchor) &&
                    _chapterNotes.TryGetValue(target.Anchor, out var noteText) &&
                    !string.IsNullOrWhiteSpace(noteText))
                {
                    ShowNoteFlyout(noteText);
                    return;
                }

                if (target.Kind == BookLinkKind.Toc)
                {
                    // 「返回目录」：打开侧栏目录并定位到当前阅读位置
                    if (_settingsOpen) CloseSettingsCard();
                    SelectSidePane(0);
                    SetSidePaneOpen(true);
                    SyncTocCurrentItem(scrollIntoView: true);
                    return;
                }
                if (target.Kind == BookLinkKind.External)
                {
                    if (target.Uri != null) await Launcher.LaunchUriAsync(target.Uri);
                    return;
                }
                if (target.Kind == BookLinkKind.Chapter)
                {
                    if (_isPaginating)
                    {
                        // 排版期间的点击不静默丢弃：本轮结束后执行（见 PaginateAsync 末尾）
                        _deferredBookLink = target;
                        return;
                    }
                    await NavigateToBookLinkChapterAsync(target.ChapterIndex, target.Anchor, target.AltAnchor);
                    // 跨章跳转会重建整棵书页树：点击瞬间聚焦的 RichTextBlock 随之离树，
                    // 焦点落到“无处”，Page 的 OnPreviewKeyDown 不再被路由——表现为
                    // 「链接跳转后方向键翻不了页，必须再点一下屏幕」。跳完把焦点交回本页。
                    // 用 TryEnqueue 而非立即 Focus：此时可能还有一轮排版在收尾。
                    DispatcherQueue.TryEnqueue(FocusReaderSurface);
                }
            }
            catch (Exception ex)
            {
                App.LogCrash("ReaderPage.BookLink", ex);
            }
        }

        /// <summary>
        /// 注释 / 笔记卡片共用的浮出样式：基于原生 <c>DefaultFlyoutPresenterStyle</c> 派生。
        /// 背景、边框、圆角、内边距、深浅色适配全部继承原生（进入动画也保持原生），
        /// 这里只覆盖滚动与高度上限：
        ///  · 根因（generic.xaml 实据）：原生模板自带一层 ScrollViewer，其 HorizontalScrollMode /
        ///    HorizontalScrollBarVisibility 默认都是 Auto；文字宽度一旦超过内容区(456-32=424)
        ///    就会画出横向滚动条，故显式关掉横向。
        ///  · 高度上限 <paramref name="maxHeight"/> 由调用方按「这一侧到窗口边缘的实际剩余空间」
        ///    算出（见 ReaderPage.Notes 的 ResolveTextNoteCardVertical）：卡片绝不会顶到屏幕边缘，
        ///    超出部分由原生模板的纵向滚动承接。不用这里再写死窗口比例。
        /// </summary>
        private Style CreateNoteCardPresenterStyle(double maxHeight)
        {
            Style? presenterStyle = null;
            try
            {
                if (Application.Current.Resources.TryGetValue("DefaultFlyoutPresenterStyle", out var nativeRes) &&
                    nativeRes is Style nativeStyle)
                {
                    presenterStyle = new Style(typeof(FlyoutPresenter)) { BasedOn = nativeStyle };
                }
            }
            catch { presenterStyle = null; }

            if (presenterStyle == null)
            {
                // 兜底：万一运行时取不到原生样式，照抄原生 setter（用当前主题画笔），
                // 绝不硬编码白色，保证深浅色仍自适应。
                presenterStyle = new Style(typeof(FlyoutPresenter));
                presenterStyle.Setters.Add(new Setter(Control.BackgroundProperty,
                    Application.Current.Resources["FlyoutPresenterBackground"]));
                presenterStyle.Setters.Add(new Setter(Control.BorderBrushProperty,
                    Application.Current.Resources["FlyoutBorderThemeBrush"]));
                presenterStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
                presenterStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(16, 15, 16, 17)));
                if (Application.Current.Resources["OverlayCornerRadius"] is CornerRadius nativeRadius)
                    presenterStyle.Setters.Add(new Setter(Control.CornerRadiusProperty, nativeRadius));
            }

            presenterStyle.Setters.Add(new Setter(ScrollViewer.HorizontalScrollModeProperty, ScrollMode.Disabled));
            presenterStyle.Setters.Add(new Setter(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
            presenterStyle.Setters.Add(new Setter(ScrollViewer.VerticalScrollModeProperty, ScrollMode.Enabled));
            presenterStyle.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto));
            presenterStyle.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty,
                Math.Max(120, maxHeight)));
            return presenterStyle;
        }

        /// <summary>
        /// 在点击的注释标记附近弹出注释内容。使用 Flyout：
        /// 点击空白处/Esc 关闭，不阻塞阅读页；内容过长时内部滚动。
        /// </summary>
        private void ShowNoteFlyout(string noteText)
        {
            try
            {
                _noteFlyout?.Hide();
                var settings = ReaderSettings.Current;
                var (_, fg) = settings.GetThemeColors();
                double lineHeight = Math.Max(settings.FontSize, settings.FontSize * settings.LineSpacing);

                // 定位点：优先 PointerPressed 当场记下的坐标（本页内 ReaderGrid 坐标系）。
                // _lastPointer 同时服务于顶栏显隐，会被 Win32 轮询改写；用它定位
                // 就是注释卡片出现在窗口左上角的根因。
                Windows.Foundation.Point position;
                string anchorSource;
                if (_noteAnchorPointer is Windows.Foundation.Point pressed &&
                    Environment.TickCount64 - _noteAnchorPointerTicks < 10_000)
                {
                    position = pressed;
                    anchorSource = "press";
                }
                else if (_lastPointer is Windows.Foundation.Point p)
                {
                    position = p;
                    anchorSource = "lastPointer";
                }
                else
                {
                    position = new Windows.Foundation.Point(
                        Math.Max(1, ReaderGrid.ActualWidth * 0.5),
                        Math.Max(1, ReaderGrid.ActualHeight * 0.8));
                    anchorSource = "center";
                }

                // 尺寸与笔记卡片同一套算法（见 ReaderPage.Notes 的 ResolveNoteCard*）：
                //  · 宽度：原生 FlyoutPresenter 的 MaxWidth=456、左右 Padding 各 16 → 内容区仅 424 DIP。
                //    注释文字若比 424 宽，原生模板自带那层 ScrollViewer(Horizontal=Auto) 就会画出
                //    横向滚动条（generic.xaml 实据），故限到 400；再被这一侧的实际剩余空间压一遍，
                //    卡片左右都不会贴住窗口边缘。
                //  · 高度：上限取「锚点到窗口边缘的剩余空间」与阅读区 70% 的较小值。以前写死
                //    max(240, 窗口×0.7) 且永远向上展开，锚点靠上时必然溢出并被 clamp 到窗口顶边。
                double idealWidth = Math.Max(280, Math.Min(400, ReaderGrid.ActualWidth * 0.42));
                var horizontal = ResolveNoteCardHorizontal(position, idealWidth);
                double heightEstimate = EstimateCardTextHeight(noteText, horizontal.ContentWidth,
                    settings.FontSize, lineHeight);
                // 注释卡片保持「浮在标记上方」的既有观感，只有上方确实更局促时才翻到下方
                var vertical = ResolveNoteCardVertical(horizontal.Position, heightEstimate,
                    preferAbove: true);

                var text = new TextBlock
                {
                    Text = noteText,
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = horizontal.ContentWidth,
                    // 字体 / 字号 / 行距 / 文字颜色全部跟随正文，注释与书页观感一致。
                    FontFamily = FontFamilyCache.Get(settings.FontFamilyName),
                    FontSize = settings.FontSize,
                    LineHeight = lineHeight,
                    Foreground = new SolidColorBrush(Hex(fg))
                };
                // 不再包一层自己的 ScrollViewer。根因（用户实测 + 逐像素取证）：
                // 内层 scroller 设了 MaxHeight，其视口比外层卡片矮，卡片上下各留下
                // 一条与卡片同色的空白带；文字滚进这条带就被盖住，滚出来才完整。
                // 改由 FlyoutPresenter 自带的 ScrollViewer 统一约束高度——原生模板里
                // ContentPresenter 与视口是一体的（generic.xaml 实据），卡片边界即为
                // 滚动视口边界，不会再出现上下白边。内容太长时原生层仍提供纵向滚动。

                // 卡片外观（背景/边框/圆角/内边距/滚动）与笔记卡片共用一份样式；
                // 高度上限按这一侧到窗口边缘的实际剩余空间给出，超出部分由卡片内滚动承接。
                var flyout = new Flyout
                {
                    Content = text,
                    FlyoutPresenterStyle = CreateNoteCardPresenterStyle(vertical.MaxHeight)
                };

                // 关键修复：Flyout 必须相对一个真实 UIElement 定位。之前直接
                // ShowAt(ReaderGrid, Position=xxx) 时，WinUI 把整个阅读区当锚点，
                // Position 被忽略、Placement=Top 因上方空间不足回退到窗口左上角。
                // 这里在点击坐标放一个 1×1 透明元素作为真正的锚点，卡片就会贴着
                // 脚注标记弹出（参考图效果）。
                if (_noteAnchorElement == null)
                {
                    _noteAnchorElement = new Border
                    {
                        Width = 1,
                        Height = 1,
                        IsHitTestVisible = false,
                        Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0))
                    };
                    ReaderGrid.Children.Add(_noteAnchorElement);
                }
                // 只占 1 DIP：Margin 直接把锚点左上角放到定位点，不参与排版、
                // 不影响分页（ReaderGrid 是覆盖层，锚点绝对定位在脚注处）。
                _noteAnchorElement.Margin = new Thickness(
                    Math.Max(0, horizontal.Position.X), Math.Max(0, horizontal.Position.Y), 0, 0);
                _noteAnchorElement.HorizontalAlignment = HorizontalAlignment.Left;
                _noteAnchorElement.VerticalAlignment = VerticalAlignment.Top;
                // Margin 改动要等下一次 layout pass 才生效；ShowAt 只读元素的
                // 当前布局位置，不强制刷新就会拿到旧的 (0,0)，卡片又跑回左上角。
                _noteAnchorElement.UpdateLayout();

                // 展开方向同样由上面的空间计算给出：横向按左右剩余空间对齐，
                // 纵向按「上方是否放得下」决定浮在标记上方还是翻到下方。
                FlyoutPlacementMode placement = NoteCardPlacement(horizontal.AlignLeft,
                    vertical.OpenAbove);
                App.Trace($"NotePopup anchor={anchorSource} " +
                          $"pos={horizontal.Position.X:F1},{horizontal.Position.Y:F1} " +
                          $"grid={ReaderGrid.ActualWidth:F0}x{ReaderGrid.ActualHeight:F0} " +
                          $"maxW={horizontal.ContentWidth:F0} maxH={vertical.MaxHeight:F0} " +
                          $"placement={placement}");

                flyout.ShowAt(_noteAnchorElement, new FlyoutShowOptions { Placement = placement });
                _noteFlyout = flyout;
            }
            catch (Exception ex)
            {
                // 弹窗失败不能影响阅读：最简单的兜底是走原来的锚点跳转路径
                App.LogCrash("ReaderPage.NotePopup", ex);
            }
        }

        private void HideNoteFlyout()
        {
            try { _noteFlyout?.Hide(); } catch { }
            _noteFlyout = null;
        }

        /// <summary>页面底部的临时提示（几秒后自动消失）。只用于「需要知情但不该打断阅读」
        /// 的状态：标记/笔记写盘失败、数量达到上限等。必须在 UI 线程调用。</summary>
        private void ShowReaderHint(string message, int durationMs = 6000)
        {
            try
            {
                int seq = ++_readerHintSeq;
                ReaderHintText.Text = message;
                ReaderHintText.Visibility = Visibility.Visible;
                _ = HideReaderHintAfterAsync(seq, durationMs);
            }
            catch (Exception ex) { App.Trace($"hint: show failed {ex.Message}"); }
        }

        private async Task HideReaderHintAfterAsync(int seq, int durationMs)
        {
            try
            {
                await Task.Delay(durationMs);
                // 期间又弹了新提示：只让最后一条决定何时隐藏
                if (seq != _readerHintSeq) return;
                void Hide()
                {
                    try
                    {
                        if (seq != _readerHintSeq) return;
                        ReaderHintText.Visibility = Visibility.Collapsed;
                    }
                    catch (Exception ex) { App.Trace($"hint: hide failed {ex.Message}"); }
                }
                if (!DispatcherQueue.TryEnqueue(Hide)) Hide();
            }
            catch (Exception ex) { App.Trace($"hint: delay failed {ex.Message}"); }
        }

        /// <summary>标记/笔记/书签写入元数据失败时，除了 trace 还要让读者看到：
        /// 原来全部是 `_ = LibraryService.SaveAsync()`，磁盘满/目录只读时改动看似成功、
        /// 实际只在内存里，关窗后就没了。</summary>
        private void PersistAnnotationsInBackground(string what)
        {
            App.ObserveTask(PersistAnnotationsAsync(what), $"ReaderPage.Persist{what}");
        }

        private async Task PersistAnnotationsAsync(string what)
        {
            bool saved = false;
            try { saved = await LibraryService.SaveVerifiedAsync(); }
            catch (Exception ex) { App.Trace($"save {what} failed: {ex.Message}"); }
            if (saved) return;
            // 续体可能在线程池：提示控件只能在 UI 线程碰
            void Notify()
            {
                if (_left) return;
                ShowReaderHint($"{what}未能写入磁盘，本次改动可能不会保存。" +
                               "请检查磁盘空间与数据目录权限。", 8000);
            }
            if (!DispatcherQueue.TryEnqueue(Notify)) Notify();
        }

        /// <summary>
        /// 正文链接的章内 / 跨章跳转，复用既有分页与锚点定位能力。
        /// 首选锚点在本章查不到时改用 <paramref name="altAnchor"/>：同一目标的 id
        /// 可能带也可能不带「文件名_」前缀（见 <see cref="BookLinkTarget.AltAnchor"/>）。
        /// </summary>
        private async Task NavigateToBookLinkChapterAsync(int chapter, string anchor, string altAnchor = "")
        {
            if (_left || _source == null) return;
            if (chapter < 0 || chapter >= _source.ChapterCount) return;
            // 上一次回链若仍在隐藏排版，先撤销，避免旧回调把已废弃的新页显示出来。
            // 撤销后 _pages 是那轮隐藏的新页表，而屏幕仍是旧页；
            // 只有“不重新分页、直接 GoToPage”的路径需要先清掉旧页，避免两组页叠加。
            bool staleRevealAborted = _backlinkReveal != null;
            if (staleRevealAborted) AbortBacklinkReveal();

            void ClearStaleRevealVisuals()
            {
                if (!staleRevealAborted) return;
                staleRevealAborted = false;
                PageStage.Children.Clear();
                _attachedPageStart = int.MaxValue;
                _attachedPageEnd = int.MinValue;
                _attachedPageCount = 0;
            }

            if (chapter != _chapterIndex)
            {
                _pendingScrollFrac = 0;
                if (!IsScrollMode && !string.IsNullOrEmpty(anchor))
                {
                    // 跨章锚点跳转（如序言 [1] → 演讲章 note_1）：延迟显示，旧章页保持可见，
                    // 目标章新页隐藏挂树，等锚点页测出后一次性提交。不用普通路径是因为它先
                    // GoToPage(0) 显示章首、再异步跳锚点，出现「章首 → 注释」两段式跳转。
                    // 兜底页传 0：此刻 _pages 已换成目标章，旧章页码无意义，退到新章章首。
                    App.Trace($"BookLink cross-chapter deferred reveal: {_chapterIndex}->{chapter} " +
                              $"anchor='{anchor}'");
                    var reveal = BeginBacklinkReveal(fallbackPage: 0);
                    await PaginateAsync(chapter, 0, anchor, reveal: reveal);
                }
                else
                {
                    await PaginateAsync(chapter, 0, string.IsNullOrEmpty(anchor) ? null : anchor);
                }
                // 排版完成后才有目标章的锚点表：首选名字对不上时，
                // 换备选名字在同一章内再定位一次（不再翻章，只做章内跳转）
                if (chapter == _chapterIndex && !string.IsNullOrEmpty(anchor) &&
                    !string.IsNullOrEmpty(altAnchor) &&
                    !_currentAnchors.ContainsKey(anchor) && _currentAnchors.ContainsKey(altAnchor))
                    await NavigateToBookLinkChapterAsync(chapter, altAnchor);
                return;
            }

            // 同章：两个候选里挑本章真实登记过的那一个
            if (!string.IsNullOrEmpty(altAnchor) && !_currentAnchors.ContainsKey(anchor) &&
                _currentAnchors.ContainsKey(altAnchor))
                anchor = altAnchor;
            // 记住本次链接的锚点：它往往不在目录里（脚注、目录页某一行），
            // 必须并入锚点映射，重排 / 全页测量后的定位才找得到
            _linkAnchor = string.IsNullOrEmpty(anchor) ? null : anchor;

            if (string.IsNullOrEmpty(anchor))
            {
                ClearStaleRevealVisuals();
                if (IsScrollMode)
                {
                    ScrollHost.ChangeView(null, 0, null, true);
                    _scrollFrac = 0;
                }
                else
                {
                    GoToPage(0);
                }
                UpdateStatus();
                SaveProgress();
                return;
            }

            if (IsScrollMode)
            {
                ClearStaleRevealVisuals();
                if (_anchorScrollMap.TryGetValue(anchor, out var off) ||
                    TryMeasureScrollAnchor(anchor, out off))
                {
                    ScrollHost.ChangeView(null, off, null, true);
                    // 不能立刻读 VerticalOffset（下一帧才更新），否则进度条弹回原处
                    _scrollFrac = ScrollFracForOffset(off);
                    UpdateStatus();
                    SaveProgress();
                    return;
                }
                if (_currentAnchors.ContainsKey(anchor))
                {
                    await PaginateAsync(chapter, _currentPage, anchor);
                    return;
                }
                App.Trace($"book link anchor '{anchor}' missing in chapter {chapter}, keep offset");
                return;
            }

            if (TryLocateAnchorPage(anchor, out var page))
            {
                ClearStaleRevealVisuals();
                GoToPage(page);
                return;
            }
            if (_currentAnchors.ContainsKey(anchor))
            {
                if (_layoutStreaming && _layoutCompletionTask != null)
                {
                    // 按需排版可能已暂停：请求整章排完再定位远端锚点
                    RequestMoreLayout(all: true);
                    await _layoutCompletionTask;
                }
                if (TryLocateAnchorPage(anchor, out page))
                {
                    ClearStaleRevealVisuals();
                    GoToPage(page);
                    return;
                }
                await PaginateAsync(chapter, _currentPage, anchor);
                return;
            }
            // 锚点在本次排版起点之前（重开书籍的 seek 跳过）：正文里没有标记元素，
            // 但它确实存在。从章首重排一次重新登记，而不是把点击当作坏锚点丢掉。
            if (_anchorIdsBeforeStart.Contains(anchor) || _anchorPageBeforeStart.ContainsKey(anchor))
            {
                App.Trace($"book link anchor '{anchor}' before pagination start, repaginate " +
                          $"chapter {chapter} from head (deferred reveal)");
                var reveal = BeginBacklinkReveal();
                await PaginateAsync(chapter, 0, anchor, reveal: reveal);
                return;
            }
            // 正文中确实没有该锚点：保持当前页，绝不回退到章首。
            // 若刚撤销过回链隐藏排版，清掉旧页后必须把回链前页重新挂回，
            // 否则可视树为空，下一次翻页又把两组页叠在一起。
            bool restoreAbortedRevealPage = staleRevealAborted;
            ClearStaleRevealVisuals();
            if (restoreAbortedRevealPage) GoToPage(Math.Max(0, _currentPage));
            App.Trace($"book link anchor '{anchor}' missing in chapter {chapter}, keep page {_currentPage}");
        }

        /// <summary>只定位一个锚点的页码，不重建整章映射、不影响目录跳转行为。</summary>
        private bool TryLocateAnchorPage(string anchor, out int page)
        {
            page = -1;
            if (_anchorPageMap.TryGetValue(anchor, out page)) return true;
            if (!_currentAnchors.TryGetValue(anchor, out var marker)) return false;
            try
            {
                var host = FindColumnHost(marker);
                if (host != null && _columnToPage.TryGetValue(host, out page))
                {
                    _anchorPageMap[anchor] = page;
                    return true;
                }
            }
            catch (Exception ex)
            {
                App.Trace($"book link anchor '{anchor}' not measurable: {ex.Message}");
            }
            page = -1;
            return false;
        }

        /// <summary>滚动模式下只测量一个锚点的纵向偏移。</summary>
        private bool TryMeasureScrollAnchor(string anchor, out double offset)
        {
            offset = 0;
            if (_anchorScrollMap.TryGetValue(anchor, out offset)) return true;
            if (!_currentAnchors.TryGetValue(anchor, out var marker)) return false;
            try
            {
                var p = marker.TransformToVisual(ScrollCard)
                    .TransformPoint(new Windows.Foundation.Point(0, 0));
                offset = p.Y + ScrollCard.Margin.Top;
                _anchorScrollMap[anchor] = offset;
                return true;
            }
            catch (Exception ex)
            {
                App.Trace($"book link scroll anchor '{anchor}' not measurable: {ex.Message}");
                return false;
            }
        }

        #endregion

        /// <summary>
        /// 条目是否为其所在章的第一条目录条目（章首条目）。同章锚点在正文中
        /// 不存在时，只有章首条目“回章首”符合其本义；其余条目若也回章首，
        /// 就是读者所说的“点目录跳错”。
        /// </summary>
        private bool IsTocChapterStartEntry(TocEntry entry)
        {
            if (_source == null) return false;
            foreach (var e in _source.Toc)
            {
                if (e.ChapterIndex < 0) continue;
                if (e.ChapterIndex == entry.ChapterIndex) return ReferenceEquals(e, entry);
            }
            return false;
        }

        /// <summary>
        /// 分组行链接退化判定：分组自身的目标章不晚于“前一个带子项的同级分组”
        /// 覆盖到的最后一章时，说明该链接指向上一部已读过的内容（而不是它自己的
        /// 部分扉页），点它就会“跳错”。此时返回本组第一个可定位后代作为落点；
        /// 链接正常（指向前一同级分组之后的分部扉页/正文）时返回 null，保持原语义。
        /// </summary>
        private TocEntry? ResolveDegradedGroupTarget(TocRow row, TocEntry entry)
        {
            if (_source == null || !row.HasChildren || entry.ChapterIndex < 0) return null;
            var siblings = row.Parent?.Children ?? _tocRoots;
            int self = siblings.IndexOf(row);
            if (self <= 0) return null;

            int prevEnd = -1;
            for (int i = self - 1; i >= 0; i--)
            {
                if (!siblings[i].HasChildren) continue;
                prevEnd = MaxChapterInSubtree(siblings[i]);
                break;
            }
            if (prevEnd < 0 || entry.ChapterIndex > prevEnd) return null;

            var first = FirstLocatableDescendant(row);
            return first != null && !ReferenceEquals(first.Entry, entry) ? first.Entry : null;
        }

        /// <summary>子树覆盖到的最大章节索引（含分组自身的链接目标）。</summary>
        private static int MaxChapterInSubtree(TocRow row)
        {
            int max = row.Entry.ChapterIndex;
            foreach (var child in row.Children)
                max = Math.Max(max, MaxChapterInSubtree(child));
            return max;
        }

        /// <summary>目录顺序下第一个可定位（ChapterIndex ≥ 0）的后代行。</summary>
        private static TocRow? FirstLocatableDescendant(TocRow row)
        {
            foreach (var child in row.Children)
            {
                if (child.Entry.ChapterIndex >= 0) return child;
                var found = FirstLocatableDescendant(child);
                if (found != null) return found;
            }
            return null;
        }

        private void RefreshBookmarkList()
        {
            BookmarkList.ItemsSource = null;
            BookmarkList.ItemsSource = _book.Bookmarks.OrderByDescending(b => b.CreatedAt).ToList();
            NoBookmarkHint.Visibility = _book.Bookmarks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>惰性生成指定章的纯文本（书签摘要用）：只在实际加书签时执行一次，
        /// 同章重复取书签直接复用。<paramref name="chapter"/> 必须是调用方点击书签
        /// 瞬间捕获的章号：等待期间可能已翻章/离页，只有仍与页面一致时才写入缓存，
        /// 否则仅返回文本、不污染当前章的 _chapterPlainText。</summary>
        private async Task<string> GetChapterPlainTextAsync(int chapter)
        {
            if (_source == null) return "";
            if (_plainTextChapter == chapter) return _chapterPlainText;
            string text;
            try
            {
                text = await _source.GetChapterPlainTextAsync(chapter);
            }
            catch (Exception ex)
            {
                App.Trace($"EnsureChapterPlainText failed: {ex.Message}");
                text = "";
            }
            // 等待期间读者可能已翻章、离页或换书：只缓存仍与页面一致的章
            if (!_left && _source != null && _chapterIndex == chapter)
            {
                _chapterPlainText = text;
                _plainTextChapter = chapter;
            }
            return text;
        }

        /// <summary>书签是否属于滚动模式（旧数据无 Mode 字段，按分页语义处理）。</summary>
        private static bool IsScrollBookmark(Bookmark b) =>
            string.Equals(b.Mode, "scroll", StringComparison.OrdinalIgnoreCase);

        /// <summary>按当前模式查找“就在当前位置”的书签：分页模式用页码、滚动模式用
        /// 量化滚动比例，两者不可混用（同一 ChapterIndex+PageIndex 在两种模式下
        /// 指的不是同一个位置）。</summary>
        private Bookmark? FindBookmarkAtCurrentPosition(int pageKey) =>
            _book.Bookmarks.FirstOrDefault(b =>
                b.ChapterIndex == _chapterIndex &&
                b.PageIndex == pageKey &&
                IsScrollBookmark(b) == IsScrollMode);

        private async void Bookmark_Click(object sender, RoutedEventArgs e)
        {
          try
          {
            // 侧栏展开时先把面板切到「书签」标签：切标签是立刻可见的反馈，
            // 用户点书签后能马上看到当前书签列表，不会像是点了没反应。
            if (_sidePaneOpenRequested) SelectSidePane(1);
            // 分页/重排进行中 _chapterIndex 已指向新章而屏上仍是旧内容，位置不可信：
            // 暂存这次点击，排版收尾后按最新（真实显示）位置执行——与翻页/目录
            // 按钮的「暂存重放」策略一致，避免用户点了没反应。
            // 侧栏开着时不走暂存：此时的分页来自目录/布局变化而非读者翻页，
            // 当前位置可信；暂存下去要等本轮排版结束才补执行，表现为“点了没反应”。
            if (_isPaginating && !_sidePaneOpenRequested) { _deferredBookmarkToggle = true; return; }
            if (_source == null) return;
            // 上一次点击还在 await 生成摘要时，直接忽略这次重入：两次会同时查到
            // 「无旧书签」而各加一条，产生同位置重复书签。
            if (_bookmarkToggleInProgress) return;
            _bookmarkToggleInProgress = true;
            try
            {
            // 点击瞬间捕获位置：await 生成摘要期间可能翻章/离页，之后再读
            // _chapterIndex / _scrollFrac 会把书签落到错误章节或错误位置。
            int chapter = _chapterIndex;
            bool scrollMode = IsScrollMode;
            int pageKey = scrollMode ? (int)Math.Round(_scrollFrac * 1000) : _currentPage;
            // 章内位置比例：无论当前模式，都记录一份，供另一种模式跳转时近似还原
            // 流式排版中 _pages.Count 只有首屏的一两页，比例会严重偏大（1/2 = 50%）：
            // 已知全章页数时用它；仍未知则存 -1（跳转时按章首近似），不要存错值。
            int totalPages = _pages.Count;
            bool pagesKnown = !_layoutStreaming;
            if (!pagesKnown && _chapterPageCounts.TryGetValue(chapter, out var knownPages)
                && knownPages >= _pages.Count)
            {
                totalPages = knownPages;
                pagesKnown = true;
            }
            double fraction = scrollMode
                ? _scrollFrac
                : (pagesKnown && totalPages > 0 ? (_currentPage + 1.0) / totalPages : -1);
            string chapterTitle = _source.GetChapterTitle(chapter);
            var existing = FindBookmarkAtCurrentPosition(pageKey);
            if (existing != null)
            {
                _book.Bookmarks.Remove(existing);
            }
            else
            {
                var plainText = await GetChapterPlainTextAsync(chapter);
                // 等待期间读者已离页 / 换书 / 翻章：丢弃这次点击，不写入错误章节
                if (_left || _source == null || _chapterIndex != chapter) return;
                var excerpt = plainText.Length > 80 ? plainText[..80] + "…" : plainText;
                _book.Bookmarks.Add(new Bookmark
                {
                    ChapterIndex = chapter,
                    PageIndex = pageKey,
                    Mode = scrollMode ? "scroll" : "page",
                    // 「位置未知」必须存 -1（跳转时走退化路径），不能被 ClampFrac 钳成 0
                    Fraction = fraction < 0 ? -1 : ClampFrac(fraction),
                    ChapterTitle = chapterTitle,
                    Excerpt = excerpt
                });
            }
            PersistAnnotationsInBackground("书签");
            RefreshBookmarkList();
            UpdateStatus();
            // 从窗口标题栏点书签时焦点在窗口按钮上（不在本页子树）：交回页面
            FocusReaderSurface();
            }
            finally { _bookmarkToggleInProgress = false; }
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.Bookmark_Click", ex); }
        }

        private async void BookmarkList_ItemClick(object sender, ItemClickEventArgs e)
        {
          try
          {
            if (e.ClickedItem is not Bookmark bm) return;
            // 排版中先保留面板和点击意图，收尾后由 PaginateAsync 统一重放；
            // 旧实现在这里先关面板再因 _isPaginating 丢弃点击，用户只能重来一次。
            if (_isPaginating)
            {
                // 快照而非持有列表中的对象：排版期间书签可能被删除/改动，
                // 重放时用旧对象会跳到用户已经移除的位置。
                _deferredBookmarkJump = new Bookmark
                {
                    ChapterIndex = bm.ChapterIndex,
                    PageIndex = bm.PageIndex,
                    Mode = bm.Mode ?? "",
                    Fraction = bm.Fraction,
                    ChapterTitle = bm.ChapterTitle ?? "",
                    Excerpt = bm.Excerpt ?? "",
                    CreatedAt = bm.CreatedAt
                };
                return;
            }
            SetSidePaneOpen(false);
            await JumpToBookmarkAsync(bm);
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.BookmarkList_ItemClick", ex); }
        }

        /// <summary>跳转书签：优先在当前模式下按精确键还原；书签来自另一种模式时
        /// （旧数据无比例信息则退化为章首）用保存的章内比例换算。</summary>
        private async Task JumpToBookmarkAsync(Bookmark bm)
        {
            if (_left || _source == null) return;
            // 书签来自磁盘，可能因书籍替换 / 旧版本 / 手工编辑而越界或含非有限值
            int ch = Math.Clamp(bm.ChapterIndex, 0, Math.Max(0, _source.ChapterCount - 1));
            // 与 LibraryService.NormalizeBook 同上限：内存中的书签未必都经过磁盘
            // 归一化，跳转入口再挡一次，避免损坏页码被当成「章末」哨兵或溢出。
            int bookmarkPage = Math.Clamp(bm.PageIndex, 0, 1_000_000);
            double frac = double.IsFinite(bm.Fraction) && bm.Fraction >= 0
                ? ClampFrac(bm.Fraction)
                : (IsScrollBookmark(bm) ? ClampFrac(bookmarkPage / 1000.0) : -1);
            if (IsScrollBookmark(bm) == IsScrollMode)
            {
                if (IsScrollMode)
                {
                    _pendingScrollFrac = frac >= 0 ? frac : 0;
                    await PaginateAsync(ch, 0);
                }
                else
                {
                    await PaginateAsync(ch, bookmarkPage);
                }
                return;
            }
            // 跨模式：先排到目标章，再按章内比例近似定位
            if (IsScrollMode)
            {
                _pendingScrollFrac = frac >= 0 ? frac : 0;
                await PaginateAsync(ch, 0);
            }
            else
            {
                // 跨模式：首屏先出页，页数排全后再按最终页数把章内比例换算成页码
                await PaginateAsync(ch, 0, preserveFraction: frac >= 0 ? frac : (double?)null);
            }
        }

        private void DeleteBookmark_Click(object sender, RoutedEventArgs e)
        {
            if (sender is FrameworkElement fe && fe.Tag is Bookmark bm)
            {
                _book.Bookmarks.Remove(bm);
                PersistAnnotationsInBackground("书签");
                RefreshBookmarkList();
                UpdateStatus();
            }
        }

        #endregion

        #region 外观设置

        private void FontSizeSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_source == null) return;
            ReaderSettings.Current.FontSize = e.NewValue;
            if (_isPaginating) { _repaginatePending = true; return; }
            // 拖动过程高频触发：250ms 防抖，松手附近只完整重排一次
            ScheduleTypographyRepaginate();
        }

        /// <summary>首屏入场动画收尾后再填字体下拉：数百个 ComboBoxItem 的
        /// Clear/Add 都在 UI 线程，压在动画窗口里会让标题栏依赖动画掉帧。</summary>
        private async Task PopulateFontComboAfterEntranceAsync()
        {
            await Task.Delay(EntranceSettleMs);
            if (_left) return;
            PopulateFontCombo(ReaderSettings.Current.FontFamilyName);
        }

        /// <summary>
        /// 用系统已安装字体填充下拉框（后台线程扫描磁盘，避免阻塞 UI）；
        /// 显示中文本地化名称（宋体、黑体…），Tag 保存规范族名用于渲染；
        /// 当前字体即使枚举漏掉也强制加入。
        /// </summary>
        /// <summary>字体下拉填充的代次：只有最后一次调用可以写控件，
        /// 且 finally 只清自己那一代的标志，避免并发重入提前放行 SelectionChanged。</summary>
        private int _fontComboGeneration;

        private async void PopulateFontCombo(string selectedFamily)
        {
          try
          {
            int generation = ++_fontComboGeneration;
            _populatingFonts = true;
            try
            {
                FontCombo.Items.Clear();
                var families = await Task.Run(() =>
                {
                    var list = new List<FontFamilyInfo>(SystemFonts.Families);
                    bool missing = !list.Exists(f =>
                        string.Equals(f.FamilyName, selectedFamily, StringComparison.OrdinalIgnoreCase));
                    // 当前字体枚举遗漏时追加到末尾（正常情况下已在列表中且按 CJK 优先排序）
                    if (!string.IsNullOrWhiteSpace(selectedFamily) && missing)
                        list.Add(new FontFamilyInfo(selectedFamily, selectedFamily));
                    return list;
                });
                if (_left || generation != _fontComboGeneration) return;

                foreach (var info in families)
                {
                    // 已被更新的填充调用取代：立刻停手，不要写出交错的下拉项
                    if (_left || generation != _fontComboGeneration) return;
                    var item = new ComboBoxItem
                    {
                        Content = info.DisplayName,
                        Tag = info.FamilyName,
                        FontFamily = FontFamilyCache.Get(info.FamilyName)
                    };
                    FontCombo.Items.Add(item);
                    if (string.Equals(info.FamilyName, selectedFamily, StringComparison.OrdinalIgnoreCase))
                        FontCombo.SelectedItem = item;
                }
                if (FontCombo.SelectedIndex < 0 && FontCombo.Items.Count > 0)
                    FontCombo.SelectedIndex = 0;
            }
            finally
            {
                // 只有最后一代可以清标志：旧任务结束时若已有新填充在跑，
                // 提前清标志会让 SelectedItem 的赋值触发整章重排。
                if (generation == _fontComboGeneration) _populatingFonts = false;
            }
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.PopulateFontCombo", ex); }
        }

        /// <summary>窗口云母背景开关：仅作用于书架页 / 阅读页的窗口背景（MicaBackdrop）。</summary>
        private void WindowMicaToggle_Toggled(object sender, RoutedEventArgs e)
        {
            // 全局窗口材质，无需等待书源就绪；初始化时程序化赋值也会安全地应用一次
            ReaderSettings.Current.UseMica = WindowMicaToggle.IsOn;
            if (App.MainWindowInstance is MainWindow mw)
                mw.ApplyMica(WindowMicaToggle.IsOn);
        }

        /// <summary>悬浮层亚克力开关：顶 / 底栏、设置卡片、目录面板一起切换。</summary>
        private void PanelAcrylicToggle_Toggled(object sender, RoutedEventArgs e)
        {
            ReaderSettings.Current.UsePanelAcrylic = PanelAcrylicToggle.IsOn;
            ApplyPanelMaterials(PanelAcrylicToggle.IsOn);
        }

        /// <summary>
        /// 滚动阅读模式开关：切换设置并（在书源就绪后）重排当前章以切换渲染路径。
        /// 滚动模式下双栏排版无意义，联动禁用双栏与其间距控件。
        /// </summary>
        private async void ScrollModeToggle_Toggled(object sender, RoutedEventArgs e)
        {
          try
          {
            if (_source == null) return;
            bool on = ScrollModeToggle.IsOn;
            ReaderSettings.Current.ScrollMode = on;
            // 滚动模式固定单栏：禁用双栏相关控件，避免无意义的双栏设置
            TwoColumnToggle.IsEnabled = !on;
            ColumnGapSlider.IsEnabled = !on && TwoColumnToggle.IsOn;
            if (_isPaginating) { _repaginatePending = true; return; }
            await SwitchReadingModeAsync();
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.ScrollModeToggle_Toggled", ex); }
        }

        /// <summary>
        /// 在分页 / 滚动两种模式间切换时尽量保留阅读位置：
        /// 页→滚 把“页码比例”换算为滚动比例；滚→页 把“滚动比例”换算为页码。
        /// </summary>
        private async Task SwitchReadingModeAsync()
        {
            if (_left || _source == null) return;
            double frac = IsScrollMode
                ? (_pages.Count > 0 ? (_currentPage + 1.0) / _pages.Count : 0)
                : _scrollFrac;
            _pendingScrollFrac = ClampFrac(frac);
            if (IsScrollMode)
            {
                await PaginateAsync(_chapterIndex, 0);
            }
            else
            {
                // 滚 → 页：首屏快路径先出页，等页数排全后再把滚动比例换算成页码
                //（旧实现用首屏的一两页当分母，长章节会跳到章首）
                await PaginateAsync(_chapterIndex, 0, preserveFraction: ClampFrac(frac));
            }
        }

        private async void FontCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
          try
          {
            if (_left || _source == null || _populatingFonts) return;
            if (FontCombo.SelectedItem is ComboBoxItem item && item.Tag is string family)
            {
                ReaderSettings.Current.FontFamilyName = family;
                if (_isPaginating) { _repaginatePending = true; return; }
                await RepaginateKeepingPositionAsync();
            }
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.FontCombo_SelectionChanged", ex); }
        }

        /// <summary>字号/行距滑块重排防抖计时器（拖动时高频 ValueChanged 合并为一次重排）。</summary>
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _typographyTimer;

        private void ScheduleTypographyRepaginate()
        {
            _typographyTimer ??= DispatcherQueue.CreateTimer();
            _typographyTimer.Interval = TimeSpan.FromMilliseconds(250);
            _typographyTimer.Tick -= TypographyTimer_Tick;
            _typographyTimer.Tick += TypographyTimer_Tick;
            _typographyTimer.Stop();
            _typographyTimer.Start();
        }

        private async void TypographyTimer_Tick(
            Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
          try
          {
            sender.Stop();
            if (_left || _source == null) return;
            if (_isPaginating)
            {
                // 正在排版：标记挂起，本轮结束后会自动按最新设置补排
                _repaginatePending = true;
                return;
            }
            await RepaginateKeepingPositionAsync();
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.TypographyTimer_Tick", ex); }
        }

        private void LineSpacingSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_source == null) return;
            ReaderSettings.Current.LineSpacing = Math.Round(e.NewValue, 1);
            if (_isPaginating) { _repaginatePending = true; return; }
            ScheduleTypographyRepaginate();
        }

        private async void TwoColumnToggle_Toggled(object sender, RoutedEventArgs e)
        {
          try
          {
            if (_source == null) return;
            ReaderSettings.Current.TwoColumn = TwoColumnToggle.IsOn;
            ColumnGapSlider.IsEnabled = TwoColumnToggle.IsOn;
            await RepaginateLayoutOnlyAsync();
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.TwoColumnToggle_Toggled", ex); }
        }

        /// <summary>
        /// 边距 / 栏间距滑块：拖动过程高频触发，采用 250ms 防抖，
        /// 只重排当前章（不重开书源），松手附近再执行一次最终排版。
        /// </summary>
        private void LayoutSlider_ValueChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
        {
            if (_source == null) return;

            ReaderSettings.Current.MarginLeft = MarginLeftSlider.Value;
            ReaderSettings.Current.MarginTop = MarginTopSlider.Value;
            ReaderSettings.Current.MarginRight = MarginRightSlider.Value;
            ReaderSettings.Current.MarginBottom = MarginBottomSlider.Value;
            ReaderSettings.Current.ColumnGap = ColumnGapSlider.Value;
            UpdateMarginValueLabels();

            _layoutTimer ??= DispatcherQueue.CreateTimer();
            _layoutTimer.Interval = TimeSpan.FromMilliseconds(250);
            _layoutTimer.Tick -= LayoutTimer_Tick;
            _layoutTimer.Tick += LayoutTimer_Tick;
            _layoutTimer.Stop();
            _layoutTimer.Start();
        }

        private async void LayoutTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
          try
          {
            sender.Stop();
            await RepaginateLayoutOnlyAsync();
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.LayoutTimer_Tick", ex); }
        }

        private void PrepareLayoutChangeAnchor()
        {
            if (IsScrollMode) return;
            // 先取“当前页首正文”，新几何下按它恢复同一段内容，避免页面整体跳走
            var snippet = CapturePageStartSnippet();
            if (string.IsNullOrEmpty(snippet)) return;
            _pendingLayoutAnchor = snippet;
        }

        /// <summary>仅按当前几何设置重新分页（字体/字号/行距变化需重开书源，不走这里）。</summary>
        private async Task RepaginateLayoutOnlyAsync()
        {
            if (_left || _source == null) return;
            if (_isPaginating)
            {
                // 正在排版：标记挂起，本轮结束后会自动按最新设置补排
                _repaginatePending = true;
                return;
            }
            PrepareLayoutChangeAnchor();
            await PaginateAsync(_chapterIndex, _currentPage);
            // 新排版几何不产生新的页数缓存：目录页码来自估算表，面板可见时刷新一次即可
            SchedulePageCountFill();
        }

        private void UpdateDataDirText()
        {
            if (DataDirText == null) return;
            DataDirText.Text = StorageService.DataRoot;
        }

        /// <summary>选择数据存储目录：迁移书籍 / 缓存 / 日志。</summary>
        private async void PickDataFolder_Click(object sender, RoutedEventArgs e)
        {
          try
          {
            var picker = new FolderPicker
            {
                ViewMode = PickerViewMode.List,
                SuggestedStartLocation = PickerLocationId.Desktop
            };
            picker.FileTypeFilter.Add("*");
            var hwnd = WindowNative.GetWindowHandle(App.MainWindowInstance);
            InitializeWithWindow.Initialize(picker, hwnd);
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;

            await ApplyDataDirectoryAsync(folder.Path);
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.PickDataFolder_Click", ex); }
        }

        /// <summary>恢复默认数据目录（应用本地存储）。</summary>
        private async void ResetDataFolder_Click(object sender, RoutedEventArgs e)
        {
          try
          {
            if (string.IsNullOrWhiteSpace(ReaderSettings.Current.DataDirectory)) return;
            await ApplyDataDirectoryAsync("");
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.ResetDataFolder_Click", ex); }
        }

        /// <summary>
        /// 恢复外观 / 排版 / 界面三组的默认值。
        /// 先设控件、再显式补一遍设置：这些控件的事件处理器大多以
        /// <c>if (_source == null) return;</c> 开头，未打开书时只改了 UI、设置并未落盘，
        /// 不补的话重开书又回到旧值。
        /// 不改存储位置（会触发整库迁移）与正文字体（取决于系统已装字体，换字体属于主动选择）。
        /// </summary>
        private void ResetReaderSettings_Click(object sender, RoutedEventArgs e)
        {
            // 排版：先设各项，最后退出滚动模式——切回分页渲染最重，放最后只走一次。
            // 滚动模式下双栏控件被禁用，但程序化赋值不受 IsEnabled 影响，不必特意调整顺序。
            FontSizeSlider.Value = 22;
            LineSpacingSlider.Value = 1.7;
            TwoColumnToggle.IsOn = true;
            ColumnGapSlider.Value = 40;
            MarginLeftSlider.Value = 38;
            MarginTopSlider.Value = 20;
            MarginRightSlider.Value = 40;
            MarginBottomSlider.Value = 16;
            ScrollModeToggle.IsOn = false;

            // 外观
            ThemeFollowSystem.IsChecked = true;
            WindowMicaToggle.IsOn = false;
            PanelAcrylicToggle.IsOn = false;

            // 界面
            AutoHideToggle.IsOn = false;
            BottomIdleToggle.IsOn = true;

            // 补齐持久化：值本来就相同时各 setter 会自行跳过，不会产生多余通知
            var s = ReaderSettings.Current;
            s.FontSize = 22;
            s.LineSpacing = 1.7;
            s.TwoColumn = true;
            s.ColumnGap = 40;
            s.MarginLeft = 38;
            s.MarginTop = 20;
            s.MarginRight = 40;
            s.MarginBottom = 16;
            s.ScrollMode = false;
            s.ThemeMode = 2;
            s.UseMica = false;
            s.UsePanelAcrylic = false;
            s.AutoHideChrome = false;
            s.HideBottomBarWhenIdle = true;

            // 主题与材质属于「未打开书也必须立即生效」的项：
            // 它们的事件处理器在 _source == null 时会直接 return，这里手动应用一次
            App.RefreshSystemThemeNow();
            App.ApplyAppTheme();
            ApplyPanelMaterials(false);
            if (App.MainWindowInstance is MainWindow mw) mw.ApplyMica(false);

            UpdateMarginValueLabels();
            App.Trace("ReaderPage: reader settings reset to defaults");
        }

        /// <summary>
        /// 切换数据目录并迁移现有书籍 / 分页缓存 / 日志。
        /// 迁移失败或目录未变化时保持原目录，不会出现设置换了数据却没搬过去的情况。
        /// </summary>
        private async Task ApplyDataDirectoryAsync(string newRoot)
        {
            if (StorageService.IsMigrating) return;

            PickDataDirButton.IsEnabled = false;
            ResetDataDirButton.IsEnabled = false;
            DataDirText.Text = "正在迁移数据…";

            // 迁移期间用模态框挡住返回 / 其它操作：避免书架在复制过程中被同时改写
            ContentDialog? progress = null;
            try
            {
                progress = new ContentDialog
                {
                    Title = "正在迁移数据",
                    Content = "正在把书籍、缓存与日志移动到新目录，请稍候…",
                    XamlRoot = XamlRoot
                };
                // 等对话框真正显示出来（最多 250ms），确保结束时 Hide 一定作用在已打开的对话框上
                var shown = new TaskCompletionSource<bool>();
                progress.Opened += (_, __) => shown.TrySetResult(true);
                // 不等待对话框关闭，但必须观察其异常，与项目其他 fire-and-forget 一致。
                App.ObserveTask(progress.ShowAsync().AsTask(), "ReaderPage.ChangeDataRootDialog");
                await Task.WhenAny(shown.Task, Task.Delay(250));

                var result = await StorageService.ChangeDataRootAsync(newRoot);
                if (!result.Success)
                {
                    HideDialog(progress);
                    progress = null;
                    await ShowStorageDialogAsync("更换数据目录失败", result.Message);
                    return;
                }
                App.Trace($"data dir -> {StorageService.DataRoot} files={result.CopiedFiles}");
            }
            catch (Exception ex)
            {
                App.Trace($"change data dir failed: {ex}");
                HideDialog(progress);
                progress = null;
                await ShowStorageDialogAsync("更换数据目录失败", ex.Message);
            }
            finally
            {
                HideDialog(progress);
                UpdateDataDirText();
                PickDataDirButton.IsEnabled = true;
                ResetDataDirButton.IsEnabled = true;
            }
        }

        private static void HideDialog(ContentDialog? dialog)
        {
            if (dialog == null) return;
            try { dialog.Hide(); } catch { /* 对话框可能尚未完成显示 */ }
        }

        private async Task ShowStorageDialogAsync(string title, string message)
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = message,
                    CloseButtonText = "确定",
                    XamlRoot = XamlRoot
                };
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                App.Trace($"storage dialog failed: {ex.Message}");
            }
        }

        private void UpdateMarginValueLabels()
        {
            MarginLeftValue.Text = ((int)MarginLeftSlider.Value).ToString();
            MarginTopValue.Text = ((int)MarginTopSlider.Value).ToString();
            MarginRightValue.Text = ((int)MarginRightSlider.Value).ToString();
            MarginBottomValue.Text = ((int)MarginBottomSlider.Value).ToString();
            if (ColumnGapSlider != null)
                ColumnGapSlider.IsEnabled =
                    TwoColumnToggle != null && TwoColumnToggle.IsOn && !IsScrollMode;
        }

        private async void Theme_Checked(object sender, RoutedEventArgs e)
        {
          try
          {
            var settings = ReaderSettings.Current;
            if (ThemeFollowSystem.IsChecked == true)
            {
                // 跟随系统：先读一次系统当前明暗，再切到模式 2，避免沿用旧缓存的明暗
                App.RefreshSystemThemeNow();
                settings.ThemeMode = 2;
            }
            else
            {
                settings.ThemeMode = ThemeNight.IsChecked == true ? 1 : 0;
            }
            // 联动整个应用（含系统标题栏、书库、面板、浮层）切换明暗
            App.ApplyAppTheme();
            // 未打开书时设置与全局主题已经生效，只是没有正文需要重排。
            if (_source == null) return;
            if (_isPaginating) { _repaginatePending = true; return; }
            await RepaginateKeepingPositionAsync(geometryChanged: false);
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.Theme_Checked", ex); }
        }

        /// <summary>系统明暗变化且正在跟随系统时，重排正文以刷新代码写入的前景色。</summary>
        private async void OnSystemThemeChanged()
        {
          try
          {
            if (_left || _source == null || !ReaderSettings.Current.FollowSystemTheme) return;
            if (_isPaginating) { _repaginatePending = true; return; }
            await RepaginateKeepingPositionAsync(geometryChanged: false);
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.OnSystemThemeChanged", ex); }
        }

        /// <summary>
        /// 把「保持阅读位置」的章内比例换算成页码并定位。<b>只在本章页数已是最终值时调用</b>
        ///（首屏一次排完，或流式排版刚结束）——因此换算分母永远是整章页数，
        /// 不会出现「用预热的一两页当分母」导致跳回章首的问题。
        /// 用户在精修前已主动翻页时放弃，避免抢走他正在看的位置。
        /// </summary>
        private void ApplyPendingLayoutFraction()
        {
            if (_pendingLayoutFraction is not { } fraction) return;
            _pendingLayoutFraction = null;
            if (_left || _layoutFractionTurned || _pages.Count == 0) return;
            if (double.IsNaN(fraction)) return;
            int page = Math.Clamp((int)Math.Round(ClampFrac(fraction) * _pages.Count) - 1,
                0, _pages.Count - 1);
            if (page != _currentPage) GoToPage(page);
        }

        /// <summary>
        /// 字号/字体/行距/主题变化后重新分页，尽量保持阅读位置（按页码比例）。
        /// 书源支持样式热更新：只需把新 BookStyle 推给现有书源并重排当前章，
        /// 不再重开 zip、重解目录、清空章节/图片缓存。
        /// </summary>
        /// <param name="geometryChanged">字号/字体/行距是否变化。主题切换只改颜色、
        /// 不改排版几何，传 false 时直接按当前页码重排，避免走页数比例估算而换页。</param>
        private async Task RepaginateKeepingPositionAsync(bool geometryChanged = true)
        {
            if (_left || _source == null || _isPaginating) return;

            _source.UpdateStyle(ReaderSettings.Current.ToBookStyle());
            // 字号/字体变化也按“当前页首正文”恢复同一段内容，避免页码估算带来内容跳动
            PrepareLayoutChangeAnchor();

            if (IsScrollMode)
            {
                // 滚动模式：保持在当前章，RenderScrollAsync 默认沿用当前滚动比例，无需页码换算
                await PaginateAsync(_chapterIndex, 0);
                return;
            }

            // 主题切换不改排版几何：页数/每页内容都不变，直接按当前页码重排即可。
            // 证据：几何改变时 estPage 用 (currentPage+1)/_pages.Count × oldPages 估算，
            // 流式排版未排完时 _pages.Count < oldPages，estPage > currentPage —— 表现就是
            // 切换明暗后"换页"。传 false 强制直落当前页，杜绝该误差。
            if (!geometryChanged)
            {
                App.Trace($"theme repaginate: keep page {_currentPage} (no geometry change)");
                await PaginateAsync(_chapterIndex, Math.Max(0, _currentPage));
                return;
            }

            // 先把「当前阅读位置」换算成章内比例。流式排版还没排完整章时
            // _pages.Count 不是最终值，改用上一版完整页数做分母。
            double? keepFraction;
            if (_layoutStreaming)
                keepFraction = _layoutFractionTurned ? null : _pendingLayoutFraction;
            else
                keepFraction = _pages.Count > 0 ? (_currentPage + 1.0) / _pages.Count : 0;

            if (keepFraction is not double ratio)
            {
                // 没有可靠比例（用户在流式排版中翻过页）：保持当前页码近似落位，
                // 新字号下的页码与旧页码大致同量级，不会跳章。
                await PaginateAsync(_chapterIndex, Math.Max(0, _currentPage));
                return;
            }

            // 字号变化后页数近似按面积比例缩放：每行字数 ∝ 1/字号、行高 ∝ 字号×行距，
            // 所以页数 ∝ (旧字号/新字号)² × (新行距/旧行距)。行距/主题变化时其余因子为 1。
            // 用这个估算直接排到目标页显示，不再等整章排完再按比例“跳页”——
            // 估算误差只体现为落点差一两页，换来改字号立即响应。
            var s = ReaderSettings.Current;
            int oldPages = _chapterFinalPageCounts.TryGetValue(_chapterIndex, out var known) &&
                           known > 0
                ? known
                : Math.Max(1, _pages.Count);
            double oldFs = _lastTypographyFontSize > 0 ? _lastTypographyFontSize : s.FontSize;
            double oldLs = _lastTypographyLineSpacing > 0 ? _lastTypographyLineSpacing : s.LineSpacing;
            double scale = 1;
            if (oldFs > 0 && s.FontSize > 0)
                scale *= Math.Pow(oldFs / s.FontSize, 2);
            if (oldLs > 0 && s.LineSpacing > 0)
                scale *= s.LineSpacing / oldLs;
            scale = Math.Clamp(scale, 0.2, 5.0);
            int estPages = Math.Max(1, (int)Math.Round(oldPages * scale));
            int estPage = Math.Clamp((int)Math.Round(ratio * estPages) - 1, 0, estPages - 1);
            App.Trace($"typography repaginate: ratio={ratio:F3} oldPages={oldPages} " +
                      $"scale={scale:F3} target={estPage}");
            await PaginateAsync(_chapterIndex, estPage);
        }

        private void HookXamlRoot()
        {
            var root = XamlRoot;
            if (root == null || ReferenceEquals(root, _hookedXamlRoot)) return;
            if (_hookedXamlRoot != null)
                _hookedXamlRoot.Changed -= OnXamlRootChanged;
            _hookedXamlRoot = root;
            _lastRasterizationScale = root.RasterizationScale;
            root.Changed += OnXamlRootChanged;
        }

        private void UnhookXamlRoot()
        {
            if (_hookedXamlRoot == null) return;
            try { _hookedXamlRoot.Changed -= OnXamlRootChanged; }
            catch (Exception ex) { App.Trace($"XamlRoot.Changed unsubscribe failed: {ex.Message}"); }
            _hookedXamlRoot = null;
        }

        /// <summary>跨显示器移动时 DIP 尺寸可能不变、只有缩放变化：
        /// SizeChanged 不会触发，必须在这里补一次重排，否则图片仍按旧 DPI 解码。</summary>
        private async void OnXamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args)
        {
            try
            {
                if (_left || _source == null) return;
                double scale = sender.RasterizationScale;
                if (Math.Abs(scale - _lastRasterizationScale) < 0.001) return;
                _lastRasterizationScale = scale;
                if (!_firstPaginationDone) return;
                int seq = ++_sizeChangeSeq;
                await Task.Delay(400);
                if (seq != _sizeChangeSeq || _left) return;
                await RepaginateLayoutOnlyAsync();
            }
            catch (Exception ex)
            {
                App.LogCrash("ReaderPage.OnXamlRootChanged", ex);
            }
        }

        private async void ReaderArea_SizeChanged(object sender, SizeChangedEventArgs e)
        {
          try
          {
            if (_left) return;
            // OnNavigatedTo 时 XamlRoot 偶尔尚未挂上：尺寸变化是可靠的补挂点。
            HookXamlRoot();
            if (_source == null) return;
            // 首轮分页尚未完成：导航动画引起的尺寸变化由 PaginateAsync 内部等待布局稳定处理，
            // 此处不再触发重排，否则会“先小尺寸排一版→再重排”导致闪烁
            if (!_firstPaginationDone) return;
            // 最小化 / 被遮挡时客户区会缩到 0：用 0 宽高分页既得不出正确页数，
            // 恢复后还要再排一次。纯恢复（尺寸回到上一次有效值）版式根本没变，
            // 也不需要重排。这两类抖动是「放后台再切回来卡一下」的直接来源。
            double w = e.NewSize.Width, h = e.NewSize.Height;
            if (w < 1 || h < 1) return;
            if (Math.Abs(w - _lastLayoutWidth) < 1 &&
                Math.Abs(h - _lastLayoutHeight) < 1) return;
            // 顶栏开关折叠/恢复标题栏引起的几何变化由 RepaginateForChromeToggleAsync
            // 立即重排；这里跳过 400ms 防抖，避免同一变化排两次。1 秒时限自动失效，
            // 之后窗口拖动仍走原有防抖。
            if (_chromeToggleRepaginatePending ||
                Environment.TickCount64 < _chromeToggleRepaginateUntil)
            {
                _lastLayoutWidth = w;
                _lastLayoutHeight = h;
                return;
            }
            _lastLayoutWidth = w;
            _lastLayoutHeight = h;
            // 窗口尺寸变化时防抖重排。纯几何变化（栏宽/栏高）：走几何重排即可，
            // 不重开书源、不动样式；章节/图片缓存继续命中（不同栏宽的图片尺寸
            // 由书源按目标宽高键自行管理）。
            _lastSizeChangeTick = Environment.TickCount64;
            // 连续拖动窗口会为每次 SizeChanged 起一个 400ms 等待：旧实现全部挂起后
            // 依次重排，几百个 async void 叠加把 UI 线程压死。用序号让除最新一次外的
            // 全部立即退出（行为与「只有最后一次尺寸变化生效」完全一致）。
            int seq = ++_sizeChangeSeq;
            await Task.Delay(400);
            if (seq != _sizeChangeSeq) return;
            // 用单调时钟：系统时间被调整（NTP 校时/手动改）时 DateTime.Now 会跳变
            if (Environment.TickCount64 - _lastSizeChangeTick < 350) return;
            await RepaginateLayoutOnlyAsync();
          }
          catch (Exception ex) { App.LogCrash("ReaderPage.ReaderArea_SizeChanged", ex); }
        }

        #endregion

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            // 设置卡片展开时顶栏仍可点击：第一下先收卡片，不直接返回书库
            if (_settingsOpen || _settingsCardClosing)
            {
                if (_settingsOpen) CloseSettingsCard();
                return;
            }
            // 目录 / 书签侧栏同理：展开时第一下只收起侧栏，再点一次才返回书库。
            // 判定用 _sidePaneOpenRequested（目标态）而非 _sidePaneOpen（动画完成态）：
            // 收起动画播放期间覆盖层仍然可见，这一拍的点击也只能收侧栏。
            // _sidePaneOpen 为真而 requested 已为假 = 正在收起，直接吞掉本次点击，
            // 与设置卡片 _settingsCardClosing 期间的行为保持一致。
            if (_sidePaneOpenRequested || _sidePaneOpen)
            {
                if (_sidePaneOpenRequested) SetSidePaneOpen(false);
                return;
            }
            _ = NavigateBackAsync();
        }

        /// <summary>返回转场进行中标记：屏蔽动画期间的二次返回。</summary>
        private bool _navigatingBack;

        // —— 返回书库转场参数 ——
        /// <summary>阅读区退场下滑距离（DIP）。</summary>
        private const float ExitSlideDistance = 56f;
        /// <summary>阅读区退场下滑淡出时长：与窗口标题栏退场（180ms）对齐。</summary>
        private static readonly TimeSpan ExitSlideDuration = TimeSpan.FromMilliseconds(180);

        /// <summary>
        /// 选择退场动画的作用元素：只对屏幕上真正可见的书页做位移/淡出。
        /// PageStage 按章挂着全部书页（不可见页 Opacity=0，但必须留在树里维持
        /// RichTextBlock 溢出链，见 AssembleNewPages），所以对 PageStage 整体做
        /// 透明度/位移动画会把整章所有书页一起带进合成层，每帧成本随章节页数增长，
        /// 退场下滑因此掉帧。只动当前可见页画面完全等价，动画子树从 N 页降到 1 页。
        /// </summary>
        private FrameworkElement ResolveExitAnimationTarget()
        {
            if (PageStage.Visibility != Visibility.Visible) return ScrollHost;

            Border? visible = null;
            foreach (var page in _pages)
            {
                if (!ReferenceEquals(page.Parent, PageStage) || page.Opacity <= 0) continue;
                // 回链延迟显示等场景可能同时有多页可见：此时退回整页舞台，
                // 宁可多付一点合成成本，也不能让任何可见内容不参与退场。
                if (visible != null) return PageStage;
                visible = page;
            }
            return visible ?? (FrameworkElement)PageStage;
        }

        /// <summary>
        /// 返回书库的统一转场编排：
        /// 1. 阅读区以原生 Composition 动画组下滑 56px + 淡出（180ms），
        ///    动画真正结束后才导航（ScopedBatch.Completed），顶/底栏瞬时隐藏；
        /// 2. 窗口标题栏内容同步淡出下滑（MainWindow.FadeOutReaderTitleBarAsync，180ms）；
        /// 3. 阅读区离场后页面已全透明，再以原生 DrillIn 转场返回：
        ///    离场页的缩出不可见，入场书库页由 WinUI 播放原生钻取放大入场。
        /// </summary>
        private async Task NavigateBackAsync()
        {
            if (_navigatingBack || Frame == null || !Frame.CanGoBack) return;
            _navigatingBack = true;
            Action? restoreVisuals = null;
            try
            {
            // 退出前记录“当前页起始的正文片段”：下次打开同一本书、排版几何未变时
            // 可以直达当前页，不必从章首顺序排到目标页
            CaptureResumeAnchorBeforeLeave();
            // 立刻标记离开并停止闲时隐藏计时：标题栏恢复导致的 32px 尺寸变化
            // 不再触发任何分页重排，计时回调也不会在返回途中把两栏弹出
            _left = true;
            _chromeTimer?.Stop();
            // 设置卡片若仍展开/正在收起：瞬时收掉，随阅读区一起离场
            SnapSettingsCardClosed();
            ReaderGrid.IsHitTestVisible = false;

            // 进度与书库元数据统一由 OnNavigatedFrom 保存一次：这里再发一次会让
            // 两个写请求并发，后完成的旧快照可能覆盖新进度。

            // 原生 Composition 动画：下滑与淡出都在合成器线程上播放；用 ScopedBatch
            // 拿到真正的结束时刻再导航，不再用固定 180ms 延时去猜动画是否播完——
            // 提前导航会把淡出截断，半透明的阅读页会随 DrillIn 转场一起留在屏幕上
            // （残影）；UI 线程被后台任务占用时，固定延时还会继续被拉长（停顿）。
            var activeStage = ResolveExitAnimationTarget();
            // 位移交给 Composition 的 Translation 通道（与顶/底栏、目录行同一套），
            // 开启后不再使用 UIElement.Translation 属性，避免两套 API 互斥。
            ElementCompositionPreview.SetIsTranslationEnabled(activeStage, true);
            var stageVisual = ElementCompositionPreview.GetElementVisual(activeStage);
            // 记录原始视觉状态：外部导航清空返回栈或返回异常时，本页仍留在屏幕上，
            // 必须精确还原，不能只恢复命中测试而留下透明正文和不可见底栏。
            var stageTranslation = activeStage.Translation;
            var stageOpacity = activeStage.Opacity;
            var topOpacity = TopBar.Opacity;
            var topVisualOpacity = _topBarVisual?.Opacity;
            var topHitTest = TopBar.IsHitTestVisible;
            var bottomOpacity = BottomBar.Opacity;
            var bottomVisualOpacity = _bottomBarVisual?.Opacity;
            var bottomHitTest = BottomBar.IsHitTestVisible;
            // 加载遮罩与解码提示是 PageStage 的兄弟节点，不参与下滑淡出：若正在
            // 排版/解码插图时返回，它们会原样停在屏幕上直到页面销毁（残影）。
            // 只压透明度，不碰可见性/计时器/转圈状态，返回失败时可原样还原。
            var loadingOpacity = LoadingLayer.Opacity;
            var decodeHintOpacity = ImageDecodeHint.Opacity;
            LoadingLayer.Opacity = 0;
            ImageDecodeHint.Opacity = 0;
            restoreVisuals = () =>
            {
                stageVisual.StopAnimation("Translation");
                stageVisual.StopAnimation("Opacity");
                stageVisual.Properties.InsertVector3("Translation", stageTranslation);
                activeStage.Opacity = stageOpacity;
                LoadingLayer.Opacity = loadingOpacity;
                ImageDecodeHint.Opacity = decodeHintOpacity;
                if (_topBarVisual != null && topVisualOpacity.HasValue)
                {
                    _topBarVisual.StopAnimation("Opacity");
                    _topBarVisual.Opacity = topVisualOpacity.Value;
                }
                TopBar.Opacity = topOpacity;
                TopBar.IsHitTestVisible = topHitTest;
                if (_bottomBarVisual != null && bottomVisualOpacity.HasValue)
                {
                    _bottomBarVisual.StopAnimation("Opacity");
                    _bottomBarVisual.Opacity = bottomVisualOpacity.Value;
                }
                BottomBar.Opacity = bottomOpacity;
                BottomBar.IsHitTestVisible = bottomHitTest;
            };

            // 滑动与淡出同长同起止：只写结束关键帧，动画从当前值平滑接续。
            var compositor = stageVisual.Compositor;
            var slide = compositor.CreateVector3KeyFrameAnimation();
            slide.Target = "Translation";
            slide.Duration = ExitSlideDuration;
            slide.InsertKeyFrame(1f, new Vector3(0f, ExitSlideDistance, 0f));

            var fadeOut = compositor.CreateScalarKeyFrameAnimation();
            fadeOut.Target = "Opacity";
            fadeOut.Duration = ExitSlideDuration;
            fadeOut.InsertKeyFrame(1f, 0f);

            var exitGroup = compositor.CreateAnimationGroup();
            exitGroup.Add(slide);
            exitGroup.Add(fadeOut);

            var exitDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var exitBatch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
            exitBatch.Completed += (_, _) =>
            {
                // 回调可能不在 UI 线程：只做线程安全的结果通知，不触碰控件。
                try { exitBatch.Dispose(); } catch { }
                exitDone.TrySetResult();
            };
            stageVisual.StartAnimationGroup(exitGroup);
            exitBatch.End();
            // 合成器已复制参数：退出转场只用一次的动画对象当场释放
            exitGroup.Dispose();
            slide.Dispose();
            fadeOut.Dispose();

            // 顶/底栏瞬时隐藏（非动画，与其他显隐场景互不影响）
            SnapChromeInvisible(TopBar, _topBarVisual);
            SnapChromeInvisible(BottomBar, _bottomBarVisual);

            // 窗口标题栏内容与系统按钮同帧开始淡出下滑；自动隐藏模式下标题栏已折叠，
            // FadeOutReaderTitleBarAsync 内部直接返回。
            var titleBarFadeTask = MainWin?.FadeOutReaderTitleBarAsync() ?? Task.CompletedTask;
            // 下面的 WhenAny 只返回已完成任务，不会传播 WhenAll 内部的异常；
            // 这里显式挂一个 OnlyOnFaulted 观察，避免淡出任务在 try 之前抛错时
            // 变成无人观测的 UnobservedTaskException（不改变等待时序）。
            App.ObserveTask(titleBarFadeTask, "ReaderPage.ExitAnimation.FadeOutTitleBar");
            // 阅读区动画与标题栏故事板并行；后台时钟停摆或合成批次未完成时
            // Completed 可能不触发，用 600ms 超时兜底，避免返回流程永久停在
            // _left=true / IsHitTestVisible=false。
            await Task.WhenAny(
                Task.WhenAll(titleBarFadeTask, exitDone.Task),
                Task.Delay(600));

            // 导航前把视觉收敛到终态：正常结束时动画已到终点，这里只是幂等确认；
            // 超时兜底时立即补到位。保证 DrillIn 转场期间屏幕上不残留任何半透明的
            // 阅读页内容（否则离场页的缩出会变成可见的“残影”）。
            try
            {
                stageVisual.StopAnimation("Translation");
                stageVisual.StopAnimation("Opacity");
                stageVisual.Properties.InsertVector3("Translation",
                    new Vector3(0f, ExitSlideDistance, 0f));
                activeStage.Opacity = 0;
            }
            catch (Exception ex)
            {
                App.Trace($"converge reader exit visuals failed: {ex.Message}");
            }

            // 此刻阅读区已下滑淡出到全透明，再用原生 DrillIn 页面转场返回：
            // 离场页的缩出不可见，书库页由 WinUI 自己播原生放大入场，我们不写动画。
            // 标题栏动画在 MainWindow 中独立播放，不与页面转场叠加。
            // 过渡期间可能发生外部导航（系统“打开方式”激活会清空 BackStack 并改导航
            // 到书库页）：此时再 GoBack 会对空栈抛异常，直接放弃本次返回即可。
            if (Frame != null && Frame.CanGoBack)
            {
                Frame.GoBack(new DrillInNavigationTransitionInfo());
                // GoBack 会把阅读页条目（含携带预热书源 Task 的导航参数）压入
                // 前进栈；用户不会“向前进”回阅读页，清空它，断掉到书源缓存
                // （章节原文/位图/CSS）的最后一条持有链
                Frame.ForwardStack.Clear();
            }
            else
            {
                // 外部导航已清空返回栈：本次返回无目标，必须恢复刚置起的
                // 视觉状态 / _left / 命中测试 / 全屏标题栏，否则当前页面变成透明不可点。
                restoreVisuals?.Invoke();
                _navigatingBack = false;
                _left = false;
                ReaderGrid.IsHitTestVisible = true;
                MainWin?.SetFullBleedChrome(false);
            }
            }
            catch (Exception ex)
            {
                // 返回失败必须把交互状态恢复，否则页面停在透明、不可点的半退出态。
                App.LogCrash("ReaderPage.NavigateBackAsync", ex);
                restoreVisuals?.Invoke();
                _navigatingBack = false;
                _left = false;
                ReaderGrid.IsHitTestVisible = true;
                MainWin?.SetFullBleedChrome(false);
            }
        }

        /// <summary>悬浮栏瞬时隐藏：停止合成动画并立即置 0（非动画），仅用于返回书架场景。</summary>
        private static void SnapChromeInvisible(FrameworkElement bar, Visual? visual)
        {
            if (visual != null)
            {
                visual.StopAnimation("Opacity");
                visual.Opacity = 0f;
            }
            bar.Opacity = 0;
            bar.IsHitTestVisible = false;
        }
    }

    /// <summary>
    /// 进度条滑块悬浮提示的转换器：把 Slider.Value（章索引 + 章内比例）
    /// 交给页面提供的格式化委托，优先显示全书页码、未测完时显示本章页码。
    /// 格式化委托由本页实例方法构造，转换器只由本页滑块持有，与页面生命周期一致；
    /// 不要把它作为跨页面共享的静态转换器复用。
    /// </summary>
    internal sealed class ProgressPageTipConverter : IValueConverter
    {
        private readonly Func<double, string> _format;

        public ProgressPageTipConverter(Func<double, string> format) => _format = format;

        public object Convert(object value, Type targetType, object parameter, string language) =>
            value is double d ? _format(d) : "";

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotSupportedException();
    }

}
