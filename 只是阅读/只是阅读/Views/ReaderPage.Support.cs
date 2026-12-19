using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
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
    /// 书库 → 阅读器的导航参数：除书籍 id 外，还携带点击书封瞬间即在线程池开始
    /// 打开的书源 Task。WinUI 原生 Entrance 转场窗口与书源 IO 解析并行进行，
    /// 阅读器让出转场窗口后再开始首屏排版，打开耗时被转场完全掩盖。
    /// </summary>
    internal sealed class ReaderLaunchArgs
    {
        public required string Id { get; init; }
        public required Task<IBookSource> SourceTask { get; init; }
        /// <summary>本次导航使用 WinUI 原生 Entrance 页面转场：首屏排版需让出转场窗口。</summary>
        public bool FrameEntrance { get; init; }
    }

    /// <summary>
    /// 目录层级行：把扁平 TocEntry 组织成“大章节 → 小章节”树供目录列表折叠显示。
    /// 有子节的行是可折叠组行（模板里渲染展开箭头），叶子行是普通条目；
    /// 行只包一层壳，跳转与选中计算仍以 Entry（TocEntry）为准。
    /// </summary>
    public sealed class TocRow : System.ComponentModel.INotifyPropertyChanged
    {
        public TocEntry Entry { get; }

        /// <summary>所属大章节行（Level 更小的最近前置条目）；根行为 null。</summary>
        public TocRow? Parent { get; internal set; }

        /// <summary>直属小章节行（目录顺序）。</summary>
        public List<TocRow> Children { get; } = new();

        public bool HasChildren => Children.Count > 0;

        private bool _isExpanded = true;
        /// <summary>组行展开态。默认全展开：与旧版全量平铺视图一致，收起是用户主动操作。</summary>
        public bool IsExpanded
        {
            get => _isExpanded;
            set
            {
                if (_isExpanded == value) return;
                _isExpanded = value;
                OnPropertyChanged(nameof(IsExpanded));
                OnPropertyChanged(nameof(ChevronGlyph));
                OnPropertyChanged(nameof(ChevronTip));
            }
        }

        public string Title => Entry.Title;

        private string _pageText = "";
        /// <summary>右侧全书页码文本（如“128 页”）。无链接的分组标题行为空串。</summary>
        public string PageText => _pageText;

        private string? _pageToolTip;
        /// <summary>悬停提示：全书页码 + 本章页数。</summary>
        public string? PageToolTip => _pageToolTip;

        public Visibility PageTextVisibility =>
            string.IsNullOrEmpty(_pageText) ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>由阅读页在页数测量 / 目录重建 / 版式失效时统一刷新，行本身不参与计算。</summary>
        internal void SetPage(string? label, string? tip)
        {
            label ??= "";
            if (_pageText == label && _pageToolTip == tip) return;
            _pageText = label;
            _pageToolTip = tip;
            OnPropertyChanged(nameof(PageText));
            OnPropertyChanged(nameof(PageToolTip));
            OnPropertyChanged(nameof(PageTextVisibility));
        }

        /// <summary>建树后的实际层级（已按基准平移，首层固定为 0）：缩进以它为准，
        /// 避免书源 Level 从 1 起跳时孤儿行仍多缩进一级。</summary>
        public int Level { get; internal set; }

        /// <summary>层级缩进（px）：每级 16，与旧版目录缩进一致。</summary>
        public double IndentWidth => Level * 16;

        public Visibility ChevronVisibility => HasChildren ? Visibility.Visible : Visibility.Collapsed;
        /// <summary>叶子行占一个与箭头等宽的空位，保证各层标题左缘对齐规则一致。</summary>
        public Visibility LeafSpacerVisibility => HasChildren ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>箭头字形：展开 = ChevronDown，收起 = ChevronRight（Segoe MDL2）。</summary>
        public string ChevronGlyph => _isExpanded ? "\uE70D" : "\uE76C";
        public string ChevronTip => _isExpanded ? "收起小章节" : "展开小章节";

        public TocRow(TocEntry entry)
        {
            Entry = entry;
            Level = Math.Max(0, entry.Level);
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged(string name) =>
            PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
    }

    /// <summary>
    /// 离开阅读器后的内存回收：在线程池上分两轮执行完整的强制 GC（含终结器，
    /// 释放 XAML 包装对象与 BitmapImage 占有的本机内存），把整章重资源真正还给系统。
    /// 只在离开阅读页时触发（此时整章可视树已解绑），阅读中不执行，不影响翻页性能。
    /// </summary>
    internal static class MemoryReclaimer
    {
        private static int _running;
        private static int _startupDone;
        /// <summary>托管堆低于此值时不值得为一次阻塞式全量 GC 停顿所有线程。</summary>
        private const long BlockingGcMinManagedBytes = 48L * 1024 * 1024;

        /// <summary>
        /// 一次真正“跑完”的回收：<c>blocking: true</c> 是阻塞式（非后台）GC，
        /// 回收期间会暂停所有托管线程，并不只是“阻塞执行它的线程池线程”。
        /// 因此它必须放在离页转场结束之后，且每次离页只做一轮完整回收；
        /// 旧实现三轮循环会在返回书架后反复暂停 UI 线程，直接造成动画掉帧。
        /// 第二轮只负责回收刚执行完终结器的对象，使用后台回收，避免再暂停 UI。
        /// </summary>
        /// <param name="compactLargeObjects">
        /// 压缩大对象堆。章节原文、图片原始字节、位图缓冲都是 &gt;85KB 的大对象，
        /// 全部落在 LOH；LOH 默认不压缩，反复解码/释放后留下大量空闲碎片，
        /// 托管已用内存不高但提交量（=进程内存）居高不下。离页时压一次即可，
        /// 它的代价是一次 LOH 复制，只在“已经离开阅读页”时发生。
        /// </param>
        private static void CollectFully(bool compactLargeObjects)
        {
            // 托管堆很小时不做阻塞式全量回收：一次 blocking GC + LOH 压缩会让所有
            // 托管线程（含 UI）停顿，而它能回收的东西与堆大小成正比。实测日志里
            // 回收后 managed=2MB、committed=12MB，进程 ws 仍是 254MB——真正占内存的是
            // XAML/BitmapImage 的本机内存，GC 碰不到。此时停顿只换来几毫秒的空转。
            long managed = GC.GetTotalMemory(forceFullCollection: false);
            if (managed < BlockingGcMinManagedBytes)
            {
                App.Trace($"MemoryReclaimer: skip blocking GC, managed={managed / (1024 * 1024)}MB");
                CollectBackground();
                return;
            }
            if (compactLargeObjects)
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode =
                    System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced,
                blocking: true, compacting: compactLargeObjects);
            GC.WaitForPendingFinalizers();
            // 终结器刚释放的本机资源已不可达，但对象还在终结队列；这里只请求
            // 一次后台回收，不再让 UI 线程为第二轮停顿。
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced,
                blocking: false, compacting: false);
        }

        /// <summary>只请求一次后台回收，不再暂停 UI；用于“回收期间又收到请求”的补收。</summary>
        private static void CollectBackground()
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced,
                blocking: false, compacting: false);
        }

        /// <summary>
        /// 不再主动收缩工作集（原先的 SetProcessWorkingSetSize(-1,-1) 已移除）。
        /// 它会把 XAML 框架 DLL、JIT 代码、字体与封面位图等热页一次性赶出工作集；
        /// 用户随后最小化一段时间，这些页被系统压缩或写入页面文件，切回来时全部
        /// 硬缺页重新调入，恢复首帧与首次交互必然卡几秒。这个代价只是为了
        /// 任务管理器里的数字好看，不值得。托管内存仍由下面的 GC 回收正常释放。
        /// 系统对后台进程自身的工作集管理保持默认，不做任何干预。
        /// </summary>

        /// <summary>后台书源释放完成后再次请求回收：正在跑的那一轮会多补一轮，
        /// 还没有跑则新开一轮（<c>_again</c> 只保留一次待办，不会堆积）。</summary>
        private static int _again;

        public static void RequestReclaim()
        {
            Interlocked.Exchange(ref _again, 1);
            // 已在回收中：只登记“再补一轮”，由正在运行的循环接着做完
            if (Interlocked.Exchange(ref _running, 1) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    // 等转场彻底结束：阅读页退出淡出约 180ms，之后还有返回书架的
                    // DrillIn 转场。阻塞式 GC 会暂停 UI 线程，必须等这些动画结束；
                    // 1200ms 给后台书源释放与在途解码留出收尾时间。
                    await Task.Delay(1200).ConfigureAwait(false);
                    // 只做一轮完整回收：反复三轮会在返回书架后多次暂停 UI 线程，
                    // 造成可感的动画卡顿。第一轮压缩 LOH（碎片是内存降不下来的主因）。
                    Interlocked.Exchange(ref _again, 0);
                    CollectFully(compactLargeObjects: true);
                    // 回收期间若后台书源刚好释放完、又登记了新请求，再补一轮；
                    // 这是最后一次，不再循环。
                    if (Interlocked.Exchange(ref _again, 0) == 1)
                        CollectBackground();
                    // 到此为止：不再主动收缩工作集（见上方说明），
                    // 让系统自己管理后台进程的页
                }
                catch (Exception ex)
                {
                    App.Trace($"MemoryReclaimer failed: {ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                }
                finally
                {
                    // 统一在收尾时释放运行标志：期间到达的请求只登记 _again，
                    // 不会并发启动第二个阻塞式 GC；这里检测到待办再补一轮。
                    Interlocked.Exchange(ref _running, 0);
                    if (Interlocked.Exchange(ref _again, 0) == 1)
                        CollectBackground();
                }
            });
        }

        /// <summary>
        /// 书架首屏呈现后的一次性托管内存回收：应用冷启动期间框架初始化/JIT/封面解码
        /// 产生大量临时对象，存活对象其实不多（封面位图等需保留）。延迟到封面解码
        /// 与首屏布局结束后做一次完整回收。这里只回收托管堆，不再收缩进程工作集
        /// （原因见上方说明）。每次进程生命周期只执行一次。
        /// </summary>
        public static void RequestStartupTrim()
        {
            if (Interlocked.Exchange(ref _startupDone, 1) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500).ConfigureAwait(false);
                    // 启动期同样会留下大量 LOH 碎片（封面解码、字体枚举），压一次
                    CollectFully(compactLargeObjects: true);
                }
                catch (Exception ex)
                {
                    App.Trace($"MemoryReclaimer startup trim failed: {ex.Message}");
                }
            });
        }
    }
}
