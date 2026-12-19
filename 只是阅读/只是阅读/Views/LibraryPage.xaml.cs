using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Data;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Navigation;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.System;
using Windows.UI.Core;
using WinRT.Interop;
using 只是阅读.Models;
using 只是阅读.Services;

namespace 只是阅读.Views
{
    public sealed partial class LibraryPage : Page
    {
        private readonly ObservableCollection<LibraryBook> _shown = new();
        /// <summary>书库批量文件操作（导入 / 备份）进行中：屏蔽重复点击，避免并发。</summary>
        private bool _libraryBusy;
        /// <summary>进入阅读器的转场进行中：屏蔽期间的二次点击，杜绝动画/导航重入。</summary>
        private bool _navigating;
        /// <summary>进入阅读页时书库整页淡出；导航失败时用于停动画并复位。</summary>
        private Storyboard? _shelfExitStoryboard;
        /// <summary>冷启动整页淡入：离页淡出前先停掉，避免两条动画抢同一属性。</summary>
        private Storyboard? _coldStartPageFadeStoryboard;
        /// <summary>本页书库加载完成信号：供“打开方式”外部激活在加载完成后取书导航。</summary>
        private TaskCompletionSource _loadTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        /// <summary>ContentDialog 串行化门：导入提示、备份结果、删除确认可能交错触发，
        /// 同一时刻只能有一个对话框，否则 ShowAsync 会抛“已有对话框打开”。</summary>
        private readonly System.Threading.SemaphoreSlim _dialogGate = new(1, 1);
        /// <summary>冷启动首屏入场是否已播过（页面会被 NavigationCacheMode 复用）。</summary>
        private bool _firstRevealDone;
        /// <summary>交叠的 async OnNavigatedTo 只能有一个认领首次 Reveal，避免重复排程。</summary>
        private readonly object _revealGate = new();
        /// <summary>首批条目容器生成后统一触发冷启动淡入，避免整页与条目各跑一套时钟。</summary>
        private Action? _coldRevealAction;
        /// <summary>首屏预解码只覆盖第一行可见封面：数量再多只会拖慢冷启动，
        /// 其余封面等 GridView 虚拟化到时再解码，不影响首屏动画与观感。</summary>
        internal const int FirstScreenCoverCount = 12;
        /// <summary>封面解码最多等 200ms：超过就照常显示，不让慢盘把冷启动卡住。</summary>
        internal static readonly TimeSpan CoverPreloadTimeout = TimeSpan.FromMilliseconds(200);

        /// <summary>多选态：为 true 时单击卡片 = 切换选中，不再打开书籍。</summary>
        private bool _selectionMode;
        /// <summary>卡片按下瞬间的 Ctrl / Shift 状态。PointerPressed 先于 ItemClick，
        /// 而 ItemClickEventArgs 不带修饰键，只能在这里取一次供其决定「打开」还是「多选」。</summary>
        private bool _ctrlAtPress;
        private bool _shiftAtPress;
        /// <summary>批量增删选择期间抑制 SelectionChanged 刷新（全选上千本时避免重复计算）。</summary>
        private bool _suppressSelectionUi;


        public LibraryPage()
        {
            InitializeComponent();

            BooksGrid.ItemsSource = _shown;
            // 取 XAML 里声明的原生条目入场过渡（唯一实例），供导入时临时调参。
            _shelfEntranceTransition = BooksGrid.ItemContainerTransitions
                .OfType<EntranceThemeTransition>().FirstOrDefault();
            BooksGrid.ContainerContentChanging += (_, args) =>
            {
                // 悬停挂在容器上（而不是 DataTemplate 根）：卡片四周 9px 的边距也在容器里，
                // 悬浮层铺满整个 item，指针落在卡片之间的缝隙时同样应该亮起。
                // 先 -= 再 +=：容器会被回收复用，这里保证同一容器只挂一份处理器。
                if (args.Phase == 0 && args.ItemContainer is GridViewItem container)
                {
                    container.PointerEntered -= BookContainer_PointerEntered;
                    container.PointerEntered += BookContainer_PointerEntered;
                    container.PointerExited -= BookContainer_PointerExited;
                    container.PointerExited += BookContainer_PointerExited;
                }
                // 容器被回收复用时，模板里的 HoverOverlay 是同一块 Border，会连同
                // 旧的不透明度一起留下。若它亮着、而这张容器现在的书不是当前悬浮
                // 对象，必须清零，否则灰底会「粘」到滚动后换进来的另一本书上。
                // 没有悬浮对象时直接跳过，不给每一次容器生成都加一次可视化树遍历。
                if (args.Phase == 0 && _hoveredHost is not null &&
                    args.ItemContainer is GridViewItem reused)
                {
                    // 这里在 XAML 的容器生成回调里执行，读树失败不能向上抛。
                    try
                    {
                        var reusedOverlay = FindHoverOverlay(reused);
                        if (reusedOverlay != null && reusedOverlay.Opacity > 0 &&
                            !ReferenceEquals(_hoveredHost.DataContext, args.Item))
                        {
                            reusedOverlay.Opacity = 0;
                            // 原宿主元素已被移出可视化树，之后再也解析不到它所在的容器，
                            // 悬浮状态一并复位，避免停在一个永远点不亮的死引用上。
                            _hoveredHost = null;
                        }
                    }
                    catch (Exception ex) { App.Trace($"menu: reuse overlay check failed {ex.Message}"); }
                }
                // 批量导入时，新书容器真正生成才算入场动画拿到参数；
                // 恢复冷启动错峰必须发生在这之后，否则会出现「一张一张闪」的竞态。
                if (args.Phase == 0 && args.Item is LibraryBook book)
                    OnImportContainerRealized(book);
                if (args.ItemIndex != 0) return;
                var action = Interlocked.Exchange(ref _coldRevealAction, null);
                action?.Invoke();
            };
            // GridView 的 ScrollViewer 在模板里，首帧加载后才能取到；页面被
            // NavigationCacheMode 复用，Loaded 会多次触发，HookShelfScroll 幂等。
            BooksGrid.Loaded += (_, _) => HookShelfScroll();
            BooksGrid.SelectionChanged += BooksGrid_SelectionChanged;
            // 多选态 Esc 退出：此时焦点在 GridView 上，KeyDown 冒泡到页面；
            // handledEventsToo 保证即使被 GridView 内部标记为已处理也能收到。
            AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(LibraryPage_KeyDown), true);
        }

        /// <summary>搜索框驻留在窗口标题栏（MainWindow.TitleSearchBox）：
        /// 以属性转发，原有 SearchBox.Text 用法保持不变。</summary>
        private AutoSuggestBox? SearchBox => (App.MainWindowInstance as MainWindow)?.LibrarySearchBox;

        /// <summary>离开书库页（进阅读器）：摘除标题栏命令区事件，避免进入阅读后误触发。</summary>
        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            base.OnNavigatedFrom(e);
            // 页面被 NavigationCacheMode=Required 复用：离开时退出多选，
            // 否则从阅读器返回会带着上一次的选择状态与操作栏
            ExitSelectionMode();
            // 离开书库后不要再因一次未完成的搜索防抖去重排书架；
            // 同时退订 Tick：DispatcherQueue 持有计时器，闭包又会持有本页。
            if (_searchDebounce != null)
            {
                _searchDebounce.Stop();
                _searchDebounce.Tick -= SearchDebounce_Tick;
                _searchDebounce = null;
            }
            // 按压态可能没等到 PointerReleased 就进了阅读器：若不清，这两个字段会
            // 一直强引用已回收的书卡容器，容器被复用时还可能停留在缩小态。
            // 复用原有回弹逻辑（内部已有尺寸检查与异常保护），无按压态时是空操作。
            RestorePressedElements();
            ClearBookHoverState();
            // 若在导入动画尚未收尾时离开书库，立刻恢复冷启动的入场参数。
            RestoreImportEntranceNow();
            // 刷新提示可能还在淡出计时中，离开书库时立刻收起，
            // 免得从阅读器返回后看到一个过期的「已刷新」
            HideRefreshToast();
            DetachTitleBarHandlers();
        }

        /// <summary>摘除标题栏命令区的事件订阅。离页与关窗两条路径都要走：
        /// 关窗不触发 OnNavigatedFrom，旧实现只在离页时退订，关闭窗口时
        /// 标题栏按钮委托仍指向本页（连同整棵书架可视树）。幂等，可重复调用。</summary>
        private void DetachTitleBarHandlers()
        {
            if (App.MainWindowInstance is MainWindow mw)
            {
                mw.LibraryBackupButton.Click -= Backup_Click;
                mw.LibraryAddButton.Click -= AddBooks_Click;
                mw.LibraryRefreshButton.Click -= Refresh_Click;
                mw.LibrarySearchBox.TextChanged -= SearchBox_TextChanged;
            }
        }

        /// <summary>关窗专用：窗口关闭不触发导航，这里补一次标题栏退订与搜索防抖停止。</summary>
        internal void DetachOnWindowClose()
        {
            if (_searchDebounce != null)
            {
                _searchDebounce.Stop();
                _searchDebounce.Tick -= SearchDebounce_Tick;
                _searchDebounce = null;
            }
            DetachTitleBarHandlers();
        }

        /// <summary>当前处于按下缩放态的 item 内容根（判断指针是否真的离开 item）。</summary>
        private Grid? _pressedItem;

        /// <summary>当前处于按下缩放态的元素集合（封面 Border + 书名/作者/进度）。</summary>
        private List<FrameworkElement>? _pressedElements;

        /// <summary>
        /// item 按下反馈：item 根铺了透明背景，整块书卡区域（封面 + 书名 + 作者 + 进度）
        /// 按下都会触发。缩放按元素分别进行——封面 Border 是 ThemeShadow 的所有者，
        /// 系统阴影只跟随所有者自身的缩放，不跟随祖先（item 根）的缩放，因此必须
        /// 直接缩放封面本身，阴影才会跟着一起缩小；三个文字块各自缩放，合起来
        /// 视觉上等同整卡缩放。均以元素几何中心为锚点，120ms 缓出。
        /// 左键和右键都触发同一套按下回弹；不标记 Handled，不影响 ItemClick 与菜单。
        /// </summary>
        private void BookItem_PointerPressed(object sender, PointerRoutedEventArgs e)
        {
            if (sender is not Grid item) return;
            var pointer = e.GetCurrentPoint(item).Properties;
            bool isPrimary = pointer.IsLeftButtonPressed;
            bool isSecondary = pointer.IsRightButtonPressed;
            // 先记录按下瞬间的修饰键：Ctrl / Shift + 单击 = 进入多选（见 BooksGrid_ItemClick）。
            // 触摸/笔主触点同样适用——只要键盘上按住 Ctrl，点卡片就应进入多选，
            // 不能只认鼠标左键（那样触屏用户永远进不去）。
            _ctrlAtPress = IsVirtualKeyDown(VirtualKey.Control);
            _shiftAtPress = IsVirtualKeyDown(VirtualKey.Shift);
            // 右键与左键一样需要按下缩小、抬起回弹；触摸/笔主触点沿用主键路径。
            if (!isPrimary && !isSecondary) return;
            // 上一次按压尚未恢复（多点触控同时按住两本书等场景）时先弹回，
            // 否则那本书卡会一直停留在 95% 缩小态，直到再次被按下
            RestorePressedElements();
            _pressedItem = item;
            _pressedElements = CollectScalableElements(item);
            foreach (var element in _pressedElements)
                AnimateElementScale(element, 0.95f, pressed: true);
        }

        /// <summary>收集按下时要缩放的元素：封面（阴影所有者）与三个文字行。</summary>
        private static List<FrameworkElement> CollectScalableElements(Grid item)
        {
            var list = new List<FrameworkElement>();
            // 封面是 item 的第一个 Border 子元素（Grid.Row=0，带 ThemeShadow）
            var cover = item.Children.OfType<Border>().FirstOrDefault();
            if (cover is not null) list.Add(cover);
            // 书名 / 作者 / 进度（只取直接子节点，封面内部的文字不算）
            list.AddRange(item.Children.OfType<TextBlock>());
            return list;
        }

        /// <summary>
        /// 容器级悬停：整块 item（含卡片四周 9px 的边距）都算命中。悬浮层铺满容器，
        /// 若把事件挂在 DataTemplate 根（内缩 9px）上，指针落在卡片之间的缝隙里灰底
        /// 就会闪一下，范围也对不上。
        /// </summary>
        private void BookContainer_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            if (sender is not GridViewItem container) return;
            _pointerOverHost = HoverHostOf(container);
            UpdateBookHover();
        }

        private void BookContainer_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            if (sender is not GridViewItem container) return;
            // 进入子元素也会冒泡 PointerExited；指针仍在整块 item 内时不算离开。
            if (IsPointerInside(e, container)) return;
            if (ReferenceEquals(_pointerOverHost, container) ||
                ReferenceEquals(_pointerOverHost, HoverHostOf(container)))
                _pointerOverHost = null;
            // 菜单目标卡不随指针离开而熄灭：_menuHost 在 UpdateBookHover 里优先于指针。
            UpdateBookHover();
        }

        /// <summary>悬停状态里代表「这张卡」的对象：DataTemplate 根（取不到时退回容器）。</summary>
        private static FrameworkElement HoverHostOf(GridViewItem container) =>
            container.ContentTemplateRoot as FrameworkElement ?? container;

        private void BookItem_PointerReleased(object sender, PointerRoutedEventArgs e)
            => RestoreItemScale(e, requireOutside: false);

        /// <summary>只负责按下缩放的回弹；悬停由容器级处理器负责（见上）。</summary>
        private void BookItem_PointerExited(object sender, PointerRoutedEventArgs e)
            => RestoreItemScale(e, requireOutside: true);

        private void BookItem_PointerCanceled(object sender, PointerRoutedEventArgs e)
            => RestoreItemScale(e, requireOutside: false);

        private void BookItem_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
            => RestoreItemScale(e, requireOutside: false);

        /// <summary>GridView 级兜底：容器捕获指针时 item 根收不到释放事件，由冒泡事件恢复。</summary>
        private void BooksGrid_PointerReleased(object sender, PointerRoutedEventArgs e)
            => RestoreItemScale(e, requireOutside: false);

        private void BooksGrid_PointerExited(object sender, PointerRoutedEventArgs e)
            => RestoreItemScale(e, requireOutside: true);

        private void BooksGrid_PointerCaptureLost(object sender, PointerRoutedEventArgs e)
            => RestoreItemScale(e, requireOutside: false);

        /// <summary>
        /// 恢复按下缩放。<paramref name="requireOutside"/> 为 true 时（PointerExited），
        /// 先判断指针是否真的离开了 item——在封面与文字等子元素之间移动也会冒泡
        /// PointerExited，此时必须保持按下态，不能提前弹回。
        /// </summary>
        private void RestoreItemScale(PointerRoutedEventArgs e, bool requireOutside)
        {
            var item = _pressedItem;
            var elements = _pressedElements;
            if (item is null || elements is null) return;
            if (requireOutside && IsPointerInside(e, item))
                return; // 指针仍在 item 内：只是子元素间移动
            RestorePressedElements();
        }

        /// <summary>指针是否仍在整块书卡内（用于区分真实的移出与子元素间移动）。</summary>
        private static bool IsPointerInside(PointerRoutedEventArgs e, FrameworkElement item)
        {
            var pos = e.GetCurrentPoint(item).Position;
            return pos.X >= 0 && pos.Y >= 0 &&
                   pos.X <= item.ActualWidth && pos.Y <= item.ActualHeight;
        }

        /// <summary>把当前处于按压缩小态的元素全部弹回并清空按压状态（无按压态时为空操作）。</summary>
        private void RestorePressedElements()
        {
            var elements = _pressedElements;
            _pressedItem = null;
            _pressedElements = null;
            if (elements is null) return;
            foreach (var element in elements)
                AnimateElementScale(element, 1f, pressed: false);
        }

        /// <summary>
        /// 元素缩放动画（Composition 弹簧）：锚点取元素几何中心，否则默认锚点在左上角，
        /// 缩小时会向左上角偏移。缩放与封面 XAML 的 Translation 投影互不影响。
        /// 用原生的 <c>Compositor.CreateSpringVector3Animation</c>：不显式设 InitialValue 时
        /// 它从当前值起算，因此「按下动画还没播完就被抬起打断」也能平滑接管，不会跳变。
        /// 按下用临界阻尼（一次到位、不回弹，保证跟手），抬起用欠阻尼（有回摆，才有"弹"的手感）。
        /// </summary>
        private static void AnimateElementScale(FrameworkElement? element, float scale, bool pressed)
        {
            if (element is null) return;
            if (element.ActualWidth <= 0 || element.ActualHeight <= 0) return;
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(element);
                visual.CenterPoint = new Vector3(
                    (float)(element.ActualWidth / 2.0),
                    (float)(element.ActualHeight / 2.0),
                    0f);
                var comp = visual.Compositor;

                var spring = comp.CreateSpringVector3Animation();
                spring.Target = "Scale";
                spring.FinalValue = new Vector3(scale, scale, 1f);
                if (pressed)
                {
                    // 临界阻尼：不振荡、一次到位；Period 越短收得越快，按下才跟手
                    spring.DampingRatio = 1f;
                    spring.Period = TimeSpan.FromMilliseconds(22);
                }
                else
                {
                    // 欠阻尼 0.62：一次明显的过冲回摆后收敛；Period 决定回摆的快慢
                    spring.DampingRatio = 0.62f;
                    spring.Period = TimeSpan.FromMilliseconds(38);
                }
                visual.StartAnimation("Scale", spring);
                spring.Dispose();
            }
            catch (Exception ex)
            {
                App.Trace($"AnimateElementScale failed: {ex.Message}");
            }
        }

        // —— 书架显隐 ——
        // 冷启动先把首屏封面解码完，再把书单交给 GridView；条目容器上挂的是
        // WinUI 原生 EntranceThemeTransition，卡片（封面 + 文字）一次性淡入上滑。
        // 解码完成前不生成任何卡片，因此不存在先出占位再换图的阶段。

        /// <summary>
        /// 无动画地把书架内容置于指定不透明度（进入阅读器前隐去 / 返回时复位）。
        /// 先停掉合成层上可能仍在跑的动画，否则直接写属性会被动画覆盖。
        /// </summary>
        private void SnapShelfOpacity(double opacity)
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(ShelfContent);
                visual.StopAnimation("Opacity");
                visual.Opacity = (float)opacity;
            }
            catch (Exception ex)
            {
                App.Trace($"SnapShelfOpacity stop animation failed: {ex.Message}");
            }
            ShelfContent.Opacity = opacity;
        }

        /// <summary>冷启动整页淡入：由首批容器生成事件触发，与条目原生入场同起点。</summary>
        private void PlayColdStartPageFade()
        {
            LibraryRoot.Opacity = 0;
            var fade = new DoubleAnimation
            {
                From = 0,
                To = 1,
                // 容器比 ApplyFilter 晚约 30ms 生成；淡入相应缩短，首屏完成时刻不变。
                Duration = new Duration(TimeSpan.FromMilliseconds(150)),
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(fade, LibraryRoot);
            Storyboard.SetTargetProperty(fade, "Opacity");
            var storyboard = new Storyboard();
            storyboard.Children.Add(fade);
            _coldStartPageFadeStoryboard = storyboard;
            storyboard.Begin();
        }

        /// <summary>
        /// 离页时让书库整页（含元数据警告条与书架）淡出。
        /// 先停掉冷启动淡入，避免两条 Storyboard 同时抢 LibraryRoot.Opacity；
        /// 后台时钟停摆时用超时兜底，绝不把导航卡在动画上。
        /// 时长取 10ms：这已是实测确定的观感（等价于硬切），刻意不与标题栏的
        /// 180ms 同步 —— 读者从书架进书时希望内容立刻让位，慢淡出反而显得拖沓。
        /// </summary>
        private async Task FadeOutShelfAsync()
        {
            const int durationMs = 10;
            try { _coldStartPageFadeStoryboard?.Stop(); }
            catch (Exception ex) { App.Trace($"stop cold start fade failed: {ex.Message}"); }

            double from = LibraryRoot.Opacity;
            if (double.IsNaN(from) || from <= 0) from = 1;
            LibraryRoot.Opacity = from;

            var tcs = new TaskCompletionSource();
            try
            {
                var fade = new DoubleAnimation
                {
                    From = from,
                    To = 0,
                    Duration = new Duration(TimeSpan.FromMilliseconds(durationMs)),
                    FillBehavior = FillBehavior.HoldEnd,
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
                };
                Storyboard.SetTarget(fade, LibraryRoot);
                Storyboard.SetTargetProperty(fade, "Opacity");
                var storyboard = new Storyboard();
                storyboard.Children.Add(fade);
                storyboard.Completed += (_, _) => tcs.TrySetResult();
                _shelfExitStoryboard = storyboard;
                storyboard.Begin();
                await Task.WhenAny(tcs.Task, Task.Delay(600));
            }
            catch (Exception ex)
            {
                App.Trace($"FadeOutShelfAsync failed: {ex.Message}");
            }
            finally
            {
                try { _shelfExitStoryboard?.Stop(); }
                catch { }
                LibraryRoot.Opacity = 0;
                SnapShelfOpacity(0);
            }
        }

        /// <summary>冷启动 Reveal：与首个条目容器同帧启动整页淡入和标题栏淡入。</summary>
        private void RevealColdStart()
        {
            PlayColdStartPageFade();
            if (App.MainWindowInstance is MainWindow mainWindow)
                mainWindow.PlayLibraryTitleBarColdStartFade();
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);

            // 挂接标题栏命令区（搜索/备份/添加/刷新，与系统最小化/最大化/关闭按钮
            // 同高）的事件；离开时在 OnNavigatedFrom 摘除
            if (App.MainWindowInstance is MainWindow mw)
            {
                // 页面被 NavigationCacheMode 复用、且两次 async void OnNavigatedTo
                // 可能交叠：先退订再订阅，保证同一处理器至多挂接一次。否则一次
                // 「添加书籍 / 备份」会触发多个文件选择器并并发写 library.json。
                mw.LibraryBackupButton.Click -= Backup_Click;
                mw.LibraryBackupButton.Click += Backup_Click;
                mw.LibraryAddButton.Click -= AddBooks_Click;
                mw.LibraryAddButton.Click += AddBooks_Click;
                mw.LibraryRefreshButton.Click -= Refresh_Click;
                mw.LibraryRefreshButton.Click += Refresh_Click;
                mw.LibrarySearchBox.TextChanged -= SearchBox_TextChanged;
                mw.LibrarySearchBox.TextChanged += SearchBox_TextChanged;
            }

            // 从阅读器返回：同一页面实例被重新挂入可视树。进入阅读器前书库整页已淡出
            //（LibraryRoot / ShelfContent.Opacity = 0），这里必须在首帧绘制前同步复位；
            // 整页放大入场由 WinUI 原生 DrillIn 页面转场播放，标题栏淡入仍在 MainWindow 中。
            LibraryRoot.IsHitTestVisible = true;
            _navigating = false;
            SnapShelfOpacity(1);
            bool fadeStarted = false;
            bool alreadyRevealed;
            lock (_revealGate) alreadyRevealed = _firstRevealDone;
            if (alreadyRevealed)
            {
                // 从阅读页返回由 DrillIn 页面转场负责，不重播冷启动 Reveal。
                Interlocked.Exchange(ref _coldRevealAction, null);
                LibraryRoot.Opacity = 1;
            }
            // 每次进入书库都重置加载信号（页面实例可能被复用）。必须用局部量完成信号：
            // async void 的两次 OnNavigatedTo 交叠时，字段会被后一次覆盖，若 finally
            // 仍对「当前字段」设结果，旧 TCS 永不完成，外部激活会永久挂起。
            var loadTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var staleTcs = Interlocked.Exchange(ref _loadTcs, loadTcs);
            staleTcs.TrySetResult(); // 唤醒可能在等旧信号的调用方（它仍会等元数据，见下）

            try
            {
                App.Trace("LibraryPage.OnNavigatedTo begin");
                // 本会话只读一次元数据：从阅读器退回时内存集合就是最新状态
                //（阅读进度已由 LibraryService.SaveAsync 落盘并实时写回内存），
                // 重复 LoadAsync 会重建整库条目与封面位图，正是"退回书架卡、内存不降"
                // 的根源。强制重读只保留给外部激活找不到书等异常路径。
                await LibraryService.EnsureLoadedAsync();
                // 顺序以内存集合为准，但每次都按“最近活动时间”校准一遍：
                // 刚读完的书立刻回到第一位，退回书架时看到的就是最新打开的书在前
                LibraryService.SortByRecentActivity();
                App.Trace($"LibraryPage.EnsureLoaded done, books={LibraryService.Books.Count}");
                UpdateMetadataWarning();
                // 两次 async OnNavigatedTo 可能在 EnsureLoadedAsync 处交叠：
                // 用锁认领首次 Reveal，只有一个调用能设置 _firstRevealDone 并排程动画。
                bool firstReveal;
                lock (_revealGate)
                {
                    firstReveal = !_firstRevealDone;
                    if (firstReveal) _firstRevealDone = true;
                }
                if (firstReveal)
                {
                    // 预解码只负责尽早开始，绝不再 await 它：等待最后一张封面
                    // 会把动画起点整体后移，形成 0ms / 100ms 两档的偶发长尾。
                    // BitmapImage 已在 PreloadAsync 里同步创建并进入缓存，这里
                    // 立即 ApplyFilter，未解码完的封面由 Image 控件自行补上。
                    _ = CoverImageConverter.GetStartupPreload(
                        LibraryService.Books.Take(FirstScreenCoverCount).Select(b => b.CoverPath),
                        CoverPreloadTimeout);
                    ApplyFilter();
                    // 唯一触发点：第一个条目容器真正生成的那一刻。原生条目入场、
                    // 整页淡入、标题栏淡入全部由此刻启动，不再各跑一套时钟。
                    // 空书库没有容器，直接 Reveal（此时也没有封面动画可对齐）。
                    if (BooksGrid.Items.Count == 0) RevealColdStart();
                    else _coldRevealAction = RevealColdStart;
                    fadeStarted = true;
                }
                else
                {
                    ApplyFilter();
                }
                App.Trace("LibraryPage.ApplyFilter done");
                // 首屏（含按显示尺寸解码的封面）呈现后，一次性修剪冷启动临时内存
                MemoryReclaimer.RequestStartupTrim();
            }
            catch (Exception ex)
            {
                App.LogCrash("LibraryPage.OnNavigatedTo", ex);
            }
            finally
            {
                // 异常兜底：淡入没排程就立即恢复可见，避免整页永久透明
                if (!fadeStarted)
                {
                    Interlocked.Exchange(ref _coldRevealAction, null);
                    LibraryRoot.Opacity = 1;
                    // 标题栏在窗口构造时就置为 0，冷启动淡入没启动必须一起恢复，
                    // 否则整条标题栏永久透明。返回路径不走这里（已有自己的复位）。
                    if (!_firstRevealDone && App.MainWindowInstance is MainWindow mainWindow)
                        mainWindow.RestoreLibraryTitleBarAfterColdStartFailure();
                }
                loadTcs.TrySetResult();
            }

        }

        /// <summary>
        /// 系统“打开方式”激活入口：等待本页书库加载完成后，按 id 找到书并复用与
        /// 点击书封完全一致的转场进入阅读器。书由 App.OnFileActivated 完成导入去重。
        /// </summary>
        public async Task<bool> OpenExternalBookAsync(string bookId,
            CancellationToken ct = default)
        {
            // 元数据加载是会话内幂等的，先等它就绪：交叠导航时旧加载信号会被提前唤醒，
            // 仅靠信号不足以保证 Books 里能找到刚导入的书。两个等待都要有上限，
            // 否则一次加载异常会让文件激活任务永久挂在门外。
            try
            {
                await LibraryService.EnsureLoadedAsync().WaitAsync(TimeSpan.FromSeconds(10), ct);
                await Volatile.Read(ref _loadTcs).Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            catch (TimeoutException)
            {
                App.Trace("OpenExternalBookAsync: library ready wait timed out");
                return false;
            }
            ct.ThrowIfCancellationRequested();
            var book = LibraryService.Find(bookId);
            if (book == null)
            {
                // 极端时序兜底：导入刚完成，Books 集合可能晚一帧可见。
                // 只重试查找，绝不强制 LoadAsync 重读整库——那会重建全部
                // LibraryBook 实例，让正在阅读的书变成孤儿（进度不再落盘）。
                for (int attempt = 0; attempt < 3 && book == null; attempt++)
                {
                    await Task.Delay(100);
                    book = LibraryService.Find(bookId);
                }
                ApplyFilter();
            }
            if (book == null)
            {
                App.Trace($"OpenExternalBookAsync: book not found, id={bookId}");
                return false;
            }
            LibraryService.MarkOpened(book);
            LibraryService.RequestSave();
            // 「打开方式」激活时导入的书若元数据解析失败（书名退回文件名、
            // 无作者无封面），必须明确告知用户——不能让它静悄悄变成一个空卡片。
            if (!string.IsNullOrEmpty(book.MetadataWarning))
            {
                try
                {
                    await ShowInfo("打开提示", $"《{book.Title}》{book.MetadataWarning}");
                }
                catch (Exception ex)
                {
                    App.Trace($"metadata warning dialog failed: {ex.Message}");
                }
            }
            return await NavigateToReaderAsync(book);
        }

        /// <summary>元数据部分恢复时给出明确提示：进度/书签本次不会落盘，
        /// 重新导入任意一本书即可重建书库。正常状态隐藏提示条。</summary>
        private void UpdateMetadataWarning()
        {
            bool degraded = LibraryService.IsLibraryMetadataDegraded;
            MetadataWarningBar.Visibility = degraded ? Visibility.Visible : Visibility.Collapsed;
            if (degraded)
                MetadataWarningText.Text =
                    "书库元数据只能部分恢复：本次阅读的进度与书签不会保存到磁盘。" +
                    "请重新导入书籍以重建书库，或稍后手动修复 library.json。";
        }

        private void ApplyFilter()
        {
            var keyword = SearchBox?.Text?.Trim() ?? "";
            IEnumerable<LibraryBook> query = LibraryService.Books;
            if (keyword.Length > 0)
                query = query.Where(b =>
                    b.Title.Contains(keyword, StringComparison.OrdinalIgnoreCase) ||
                    b.Author.Contains(keyword, StringComparison.OrdinalIgnoreCase));

            var desired = query as IList<LibraryBook> ?? query.ToList();

            // 增量同步而不是 Clear+Add：清空会让 ItemsRepeater 回收全部容器，
            // 滚动位置归零、每张封面重新解码（搜索每敲一个字就闪一次）。
            // 归属判断用 HashSet（LibraryBook 按引用相等）：原来逐个 Contains 是 O(n²)，
            // 上千本书时搜索每敲一个字符都要做上百万次比较。
            var keep = new HashSet<LibraryBook>(desired);
            for (int i = _shown.Count - 1; i >= 0; i--)
                if (!keep.Contains(_shown[i])) _shown.RemoveAt(i);
            for (int i = 0; i < desired.Count; i++)
            {
                var book = desired[i];
                if (i < _shown.Count && ReferenceEquals(_shown[i], book)) continue;
                int existing = _shown.IndexOf(book);
                if (existing < 0) _shown.Insert(i, book);
                else if (existing != i) _shown.Move(existing, i);
            }
            EmptyHint.Visibility = _shown.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void Backup_Click(object sender, RoutedEventArgs e)
            => App.ObserveTask(RunBackupAsync(null), "LibraryPage.Backup_Click");

        /// <summary>
        /// 统一备份流程：<paramref name="books"/> 为 null 表示备份整库（标题栏按钮），
        /// 非 null 表示只备份选中的书（书架多选操作栏）。
        /// </summary>
        private async Task RunBackupAsync(IReadOnlyList<LibraryBook>? books)
        {
            if (_libraryBusy) return;
            if (App.MainWindowInstance == null) return;
            int total = books?.Count ?? LibraryService.Books.Count;
            if (total == 0)
            {
                await ShowInfo("无需备份", "书架空空如也，还没有可备份的书籍。");
                return;
            }
            // 选取文件夹期间也算“批处理进行中”：否则用户可在选择对话框打开时
            // 再次点击备份/导入，造成并发文件操作
            _libraryBusy = true;

            try
            {
                // picker 的构造 / InitializeWithWindow 也可能抛异常（窗口句柄失效、
                // COM 初始化失败等）。必须放进 try，否则 _libraryBusy 永远为 true，
                // 之后导入/备份/刷新全部被“正在忙”静默拦截。
                var picker = new FolderPicker
                {
                    ViewMode = PickerViewMode.List,
                    SuggestedStartLocation = PickerLocationId.Desktop
                };
                // FolderPicker 要求至少添加一个文件类型过滤，"*" 表示可选任意文件夹
                picker.FileTypeFilter.Add("*");
                var hwnd = WindowNative.GetWindowHandle(App.MainWindowInstance);
                InitializeWithWindow.Initialize(picker, hwnd);

                var folder = await picker.PickSingleFolderAsync();
                if (folder == null) return;

                LoadingRing.IsActive = true;
                var (success, failed, metadataSaved) =
                    await LibraryService.BackupToFolderAsync(folder, books);
                var msg = failed > 0
                    ? $"成功备份 {success} 本到所选文件夹，{failed} 本失败。"
                    : books == null
                        ? $"已把书架中的 {success} 本书全部备份到所选文件夹。"
                        : $"已把选中的 {success} 本书备份到所选文件夹。";
                // 书签、标记、笔记与阅读进度只存在于应用的 library.json：
                // 备份时必须一并导出，否则重装/换机后这些内容看起来像“丢失”了。
                msg += metadataSaved
                    ? "\n\n书签、标记、笔记与阅读进度也已导出到所选文件夹的" +
                      " yuedu-metadata\\library.json。" +
                      "恢复时先退出本应用，再把这个文件复制为数据目录里的 library.json" +
                      "（原文件建议先改名留档）。"
                    : "\n\n注意：本次未能导出书库元数据（书签/标记/笔记/进度），" +
                      "书籍文件已备份，但这些内容仍只保存在本机数据目录里。";
                await ShowInfo("备份完成", msg);
            }
            catch (Exception ex)
            {
                App.LogCrash("LibraryPage.Backup", ex);
                await ShowError($"备份失败：{ex.Message}");
            }
            finally
            {
                _libraryBusy = false;
                LoadingRing.IsActive = false;
            }
        }

        /// <summary>
        /// 导入转圈的「延迟亮起」：等待 <see cref="ImportLoadingRingDelayMs"/> 后才点亮，
        /// 期间若导入已结束（<paramref name="ct"/> 被取消）则什么都不做。
        /// 取消与点亮都在 UI 线程上执行且中间无 await，
        /// 因此调用方先 Cancel 再置 IsActive=false 一定是最终状态，不会残留转圈。
        /// </summary>
        private async Task ShowLoadingRingAfterDelayAsync(CancellationToken ct)
        {
            try
            {
                await Task.Delay(ImportLoadingRingDelayMs, ct);
                if (ct.IsCancellationRequested) return;
                LoadingRing.IsActive = true;
            }
            catch (OperationCanceledException)
            {
                // 导入提前结束：不亮转圈，属预期路径
            }
            catch (Exception ex)
            {
                App.Trace($"Import loading ring failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 在可视子树里广度优先找第一个 <typeparamref name="T"/>（GridView 的 ScrollViewer
        /// 藏在模板内部，只能这样取）。命中即返回，不会遍历整棵树。
        /// </summary>
        private static T? FindFirstDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            var queue = new Queue<DependencyObject>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var node = queue.Dequeue();
                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                {
                    var child = VisualTreeHelper.GetChild(node, i);
                    if (child is T match) return match;
                    queue.Enqueue(child);
                }
            }
            return null;
        }

        private async void AddBooks_Click(object sender, RoutedEventArgs e)
        {
            // 防止导入过程中重复点击，造成并发导入与书库文件并发写入
            if (_libraryBusy) return;
            if (App.MainWindowInstance == null) return;
            // 文件选择对话框期间也屏蔽重复触发（取消时在下方复位）
            _libraryBusy = true;

            IReadOnlyList<StorageFile>? files = null;
            try
            {
                // 与备份一致：picker 构造 / InitializeWithWindow 的错误也必须释放
                // _libraryBusy，否则整页的导入/备份入口会被永久锁死。
                var picker = new FileOpenPicker
                {
                    ViewMode = PickerViewMode.List,
                    SuggestedStartLocation = PickerLocationId.DocumentsLibrary
                };
                picker.FileTypeFilter.Add(".epub");
                picker.FileTypeFilter.Add(".txt");

                var hwnd = WindowNative.GetWindowHandle(App.MainWindowInstance);
                InitializeWithWindow.Initialize(picker, hwnd);

                files = await picker.PickMultipleFilesAsync();
            }
            catch (Exception ex)
            {
                App.LogCrash("LibraryPage.AddBooks.Picker", ex);
            }
            finally
            {
                // 未选到文件（取消/异常）时立即复位；选到文件则进入导入流程，
                // 由导入流程自己的 finally 复位。
                if (files == null || files.Count == 0) _libraryBusy = false;
            }
            if (files == null || files.Count == 0) return;

            // 目录页码已改「与排版无关的估算表」：导入不再做全书页解析/建索引，
            // 也不再有后台预分页，故移除 Suspend / 进度框 / Enqueue / 恢复调用。
            int imported = 0, skipped = 0, failed = 0;
            // 本批真正新入库的书：导入完成后用它把卡片滚进可视区，
            // 否则用户翻在书架中部时，新卡片的入场动画会在视野外播完
            var importedBooks = new List<LibraryBook>();
            // 元数据解析失败的书（书名退回文件名、无作者、无封面）：导入本身成功，
            // 但需要在导入结果里点名说明，不能只让它悄悄变成一个空卡片。
            var metadataIssues = new List<string>();
            // 每导入一本就立刻开始解码它的封面：解码与后面的导入重叠进行，
            // 等到书单刷新时封面已在缓存里，卡片第一次呈现就是完整封面。
            // 若等 ApplyFilter 之后才让 Image 自己去加载，入场动画会先演一张空卡，
            // 几十毫秒后真封面才闪出来。
            var coverTasks = new List<Task<List<ImageSource>>>();
            using var ringCts = new CancellationTokenSource();
            var ringDelay = ShowLoadingRingAfterDelayAsync(ringCts.Token);
            try
            {
                for (int i = 0; i < files.Count; i++)
                {
                    var file = files[i];
                    try
                    {
                        // 与系统“打开方式”共用同一去重口径（来源文件路径）：
                        // 已导入过的同一文件不重复入库，无论最初从哪个入口导入
                        var (book, duplicated) = await LibraryService.ImportIfNewAsync(file);
                        if (duplicated) skipped++;
                        else
                        {
                            imported++;
                            importedBooks.Add(book);
                            // 元数据解析失败的书照样入库（书名退回文件名、无作者无封面），
                            // 但必须让用户知道：否则只看到一个空白封面的「残缺」条目，
                            // 根本无从判断是书坏了还是软件坏了。
                            if (!string.IsNullOrEmpty(book.MetadataWarning))
                                metadataIssues.Add($"《{book.Title}》{book.MetadataWarning}");
                            coverTasks.Add(CoverImageConverter.PreloadAsync(
                                new[] { book.CoverPath }, CoverPreloadTimeout));
                        }
                    }
                    catch (Exception ex)
                    {
                        failed++;
                        App.LogCrash("LibraryPage.Import", ex);
                        await ShowError($"导入《{file.Name}》失败：{ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                // 循环本身出错也要走到下面的刷新，否则书架停在导入前的旧状态
                App.LogCrash("LibraryPage.Import.Loop", ex);
            }
            finally
            {
                // 先取消延迟点亮；_libraryBusy 必须保留到封面解码、书单刷新和
                // 完成提示全部结束，否则收尾阶段可以重入导入/删除（见方法末尾 finally）。
                ringCts.Cancel();
            }
            try
            {
                await ringDelay;

            // 封面解码收尾。绝大多数情况在导入循环里就已经完成，这里不会多等；
            // 最坏也只是 CoverPreloadTimeout。列表本身是「绑定完成前别被 GC 回收」
            // 的强引用载体（见 CoverImageConverter.PreloadAsync 注释）。
            var preloadedCovers = new List<ImageSource>();
            foreach (var coverTask in coverTasks)
            {
                try { preloadedCovers.AddRange(await coverTask); }
                catch (Exception ex) { App.Trace($"Import cover preload failed: {ex.Message}"); }
            }

            // 刷新书单必须兜底：异常不能从 async void 冒泡，
            // 更不能让 _libraryBusy 复位之后再被这里卡住。
            // 导入是一次性把几张新卡插到最前：先切成本批同时入场的原生参数，
            // 等这些新书容器真正生成后再恢复冷启动参数（见 BeginImportEntrance）。
            if (imported > 0) BeginImportEntrance(importedBooks);
            try { ApplyFilter(); UpdateMetadataWarning(); }
            catch (Exception ex) { App.LogCrash("LibraryPage.Import.Refresh", ex); }
            finally
            {
                // 转圈在这里才收：与卡片进树同一帧，读起来是「转圈 → 卡片入场」一次交接。
                // 原来在循环结束时（finally）就关，之后还要等封面解码收尾，
                // 中间会空一下；多本导入时就成了「转圈没了 → 空等 → 卡片才出来」两段。
                // 放在 finally 里，任何异常路径都不会留下一个永远转的圈。
                LoadingRing.IsActive = false;
            }

            // 新书由 Books.Insert(0, …) 插在书库最前，若用户此刻翻在书架中部，
            // 卡片会在视野外完成入场，看起来「什么都没发生」。这里把它滚进视野，
            // 让原生 EntranceThemeTransition 真正被看见。
            // 滚动本身也交给 ScrollViewer 自己的动画（ChangeView 的 disableAnimation:false），
            // 而不是 ScrollIntoView 的一次瞬移——入场在演、视野却在硬跳，很割裂。
            if (imported > 0)
            {
                try
                {
                    // 搜索过滤生效时新书可能不在 _shown 里，取第一个仍在展示的新书
                    var target = _shown.FirstOrDefault(b => importedBooks.Contains(b));
                    var shelfScroll = FindFirstDescendant<ScrollViewer>(BooksGrid);
                    if (shelfScroll is null)
                    {
                        // 模板还没套上（极端情况）：退回原来的一次性定位
                        if (target != null) BooksGrid.ScrollIntoView(target);
                    }
                    else if (shelfScroll.VerticalOffset > 0.5)
                    {
                        // 新书全在 0 号位，滚到顶部就是滚到新书。
                        // 返回 false = 视图没动（或已经在动），此时才退回瞬移兜底。
                        if (!shelfScroll.ChangeView(null, 0, null, false) && target != null)
                            BooksGrid.ScrollIntoView(target);
                    }
                    // 已经停在顶部：新书本来就在视野里，不必再动
                }
                catch (Exception ex)
                {
                    App.Trace($"Import scroll failed: {ex.Message}");
                }
            }
            App.Trace($"Import covers preloaded: {preloadedCovers.Count}");

            // 无论全部成功、有重复还是有失败，都给出明确的“已完成”提示：
            // 旧版只有存在重复时才弹框，全部成功时界面毫无反馈，用户不知道是否还在加载
            var parts = new List<string>();
            if (imported > 0) parts.Add($"新导入 {imported} 本");
            if (skipped > 0) parts.Add($"{skipped} 本已在书架中，已跳过");
            if (failed > 0) parts.Add($"{failed} 本导入失败");
            if (metadataIssues.Count > 0) parts.Add($"{metadataIssues.Count} 本元数据解析失败");
            if (parts.Count == 0) parts.Add("没有可导入的图书");
            var summary = string.Join("；", parts) + "。";
            try
            {
                if (failed > 0 || metadataIssues.Count > 0)
                {
                    // 有失败或元数据缺失必须让用户逐条确认（可能要看是哪一本），保留模态对话框
                    var detail = metadataIssues.Count > 0
                        ? summary + "\n\n" + string.Join("\n", metadataIssues)
                        : summary;
                    await ShowInfo("导入完成", detail);
                }
                else
                {
                    // 全部成功/重复：用底部轻提示而非模态框。模态框会立刻压暗并盖住
                    // 整页，新卡片的入场动画就白播了；轻提示不抢焦点、不挡命中测试。
                    await ShowRefreshToastAsync(summary);
                }
            }
            catch (Exception ex) { App.LogCrash("LibraryPage.Import.CompleteDialog", ex); }
            }
            finally
            {
                // 所有 await 与 UI 刷新结束后才释放并发保护。
                _libraryBusy = false;
            }
        }

        private async Task ShowError(string message, string title = "导入失败")
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "确定",
                XamlRoot = XamlRoot
            };
            await ShowDialogAsync(dialog);
        }

        private async Task ShowInfo(string title, string message)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = message,
                CloseButtonText = "确定",
                XamlRoot = XamlRoot
            };
            await ShowDialogAsync(dialog);
        }

        /// <summary>串行显示对话框；被关闭/导航打断导致的异常只记录，不向外抛。</summary>
        private async Task ShowDialogAsync(ContentDialog dialog)
        {
            await _dialogGate.WaitAsync();
            try
            {
                await dialog.ShowAsync();
            }
            catch (Exception ex)
            {
                App.LogCrash("LibraryPage.Dialog", ex);
            }
            finally
            {
                _dialogGate.Release();
            }
        }

        // —— 刷新反馈 ——
        /// <summary>图标转一圈的时长，同时也是「刷新中」状态的最短可见时长。</summary>
        private const int RefreshSpinMs = 600;
        /// <summary>完成提示停留时长。</summary>
        private const int RefreshToastHoldMs = 2200;

        /// <summary>
        /// 导入转圈的延迟亮起阈值。单本 EPUB 通常一两百毫秒就复制并算完哈希，
        /// 立刻亮转圈会「闪一下」，比没有更闹；超过该时长仍未结束才亮起。
        /// </summary>
        private const int ImportLoadingRingDelayMs = 250;

        /// <summary>多选操作栏占用的底部高度（栏高约 40 + 底距 20，再留 12 余量）：
        /// 多选态下作为 BooksGrid 的底部内边距，最后一排书卡不会被浮层盖住。</summary>
        private const double SelectionBarReserveHeight = 72;

        private bool _refreshing;
        private int _refreshToastVersion;
        /// <summary>书架条目原生入场过渡。冷启动沿用 XAML 里的错峰上滑；
        /// 批量导入时临时改成同时入场，避免一次入库被逐张延迟拖成很长的队列。</summary>
        private EntranceThemeTransition? _shelfEntranceTransition;
        /// <summary>本批导入后仍在等容器生成的新书。只有它们的容器都拿到了入场参数，
        /// 才能把过渡恢复成冷启动的错峰设置。</summary>
        private readonly HashSet<LibraryBook> _pendingImportReveal = new();
        /// <summary>导入入场参数恢复的取消源；同时兼作“当前正处于导入入场窗口”的标记。</summary>
        private CancellationTokenSource? _entranceRestoreCts;
        private double _entranceOffsetBeforeImport;
        private bool _entranceStaggerBeforeImport;

        /// <summary>
        /// 为一批新导入的书临时切到同时入场的原生参数。
        /// 之前在 ApplyFilter() 后同步恢复参数，结果取决于 GridView 是否恰好在
        /// 同一轮布局里生成了新容器：先恢复就变成逐张错峰，后恢复才是同时出现，
        /// 这正是“有时一本一本闪、有时一起出来”的根因。现在改为等容器生成后再恢复。
        /// </summary>
        private void BeginImportEntrance(IReadOnlyList<LibraryBook> books)
        {
            _entranceRestoreCts?.Cancel();
            _entranceRestoreCts = new CancellationTokenSource();
            _pendingImportReveal.Clear();
            var entrance = _shelfEntranceTransition;
            if (entrance == null) return;

            _entranceOffsetBeforeImport = entrance.FromVerticalOffset;
            _entranceStaggerBeforeImport = entrance.IsStaggeringEnabled;
            entrance.FromVerticalOffset = 20;
            entrance.IsStaggeringEnabled = false;
            foreach (var book in books) _pendingImportReveal.Add(book);
            App.Trace($"Import entrance tuning begin: books={books.Count} " +
                      $"offset={entrance.FromVerticalOffset} stagger={entrance.IsStaggeringEnabled}");

            // 搜索过滤等情况下新书可能永远不生成容器：超时后也必须恢复，
            // 不能把导入参数变成下一次冷启动的默认值。
            _ = RestoreImportEntranceAfterAsync(1200, _entranceRestoreCts.Token);
        }

        /// <summary>新书容器生成时回调；全部到齐后留一帧让原生动画取到参数再恢复。</summary>
        private void OnImportContainerRealized(LibraryBook book)
        {
            if (_entranceRestoreCts == null) return;
            if (!_pendingImportReveal.Remove(book)) return;
            if (_pendingImportReveal.Count != 0) return;
            _ = RestoreImportEntranceAfterAsync(200, _entranceRestoreCts.Token);
        }

        private async Task RestoreImportEntranceAfterAsync(int delayMs, CancellationToken ct)
        {
            try { await Task.Delay(delayMs, ct); }
            catch (OperationCanceledException) { return; }
            RestoreImportEntranceNow();
        }

        private void RestoreImportEntranceNow()
        {
            // 没有正在进行的导入入场窗口时不能写回字段：那会把 XAML 的冷启动默认值清掉。
            if (_entranceRestoreCts == null && _pendingImportReveal.Count == 0) return;
            var entrance = _shelfEntranceTransition;
            var cts = _entranceRestoreCts;
            _entranceRestoreCts = null;
            _pendingImportReveal.Clear();
            if (entrance != null)
            {
                entrance.FromVerticalOffset = _entranceOffsetBeforeImport;
                entrance.IsStaggeringEnabled = _entranceStaggerBeforeImport;
                App.Trace($"Import entrance tuning restored: " +
                          $"offset={entrance.FromVerticalOffset} stagger={entrance.IsStaggeringEnabled}");
            }
            cts?.Cancel();
        }

        /// <summary>
        /// 刷新书架：按最近活动重排 + 增量同步筛选结果。刻意不重读整库——
        /// EnsureLoadedAsync 在一个会话内只载入一次，强制 LoadAsync 会重建全部
        /// LibraryBook 与封面位图，正是「退回书架卡、内存不降」的根源。
        ///
        /// 旧实现只有一句 ApplyFilter()：书没变化时界面纹丝不动，用户以为按钮坏了。
        /// 现在补三层反馈：按钮图标旋转 + 强调色、书架一次轻微呼吸、完成提示条，
        /// 期间禁用按钮防连点，文字保持「刷新」以免标题栏宽度跳动。
        /// </summary>
        private async void Refresh_Click(object sender, RoutedEventArgs e)
        {
            if (_refreshing) return;
            if (App.MainWindowInstance is not MainWindow mw) return;
            _refreshing = true;

            var button = mw.LibraryRefreshButton;
            var icon = mw.LibraryRefreshIcon;
            var label = mw.LibraryRefreshLabel;
            var originalBrush = label.Foreground;

            try
            {
                button.IsEnabled = false;
                try
                {
                    if (Application.Current.Resources["AccentTextFillColorPrimaryBrush"] is Brush accent)
                        label.Foreground = accent;
                }
                catch { /* 主题资源缺失时保持原色 */ }
                StartRefreshSpin(icon);

                // 让按钮的新状态先绘制一帧，再做同步刷新
                await Task.Yield();

                LibraryService.SortByRecentActivity();
                ApplyFilter();
                PlayShelfRefreshPulse();

                // 整个刷新本身只要十几毫秒；保留这一段等待，
                // 反馈才不会一闪而过等于没有
                await Task.Delay(RefreshSpinMs);

                var keyword = SearchBox?.Text?.Trim();
                var message = string.IsNullOrEmpty(keyword)
                    ? $"书架已刷新 · 共 {_shown.Count} 本"
                    : $"书架已刷新 · 当前显示 {_shown.Count} 本";
                // 不 await：提示条的 2 秒展示不该继续占着按钮的禁用态
                _ = ShowRefreshToastAsync(message);
            }
            catch (Exception ex)
            {
                App.LogCrash("LibraryPage.Refresh", ex);
            }
            finally
            {
                StopRefreshSpin(icon);
                label.Foreground = originalBrush;
                button.IsEnabled = true;
                _refreshing = false;
            }
        }

        /// <summary>刷新按钮图标旋转一圈（Composition 层，不触发布局）。</summary>
        private static void StartRefreshSpin(FontIcon icon)
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(icon);
                // 图标可能还没量出实际尺寸（窄窗口下标题栏刚切换形态），按字号兜底
                float w = icon.ActualWidth > 0 ? (float)icon.ActualWidth : 16f;
                float h = icon.ActualHeight > 0 ? (float)icon.ActualHeight : 16f;
                visual.CenterPoint = new Vector3(w / 2f, h / 2f, 0f);

                var comp = visual.Compositor;
                var anim = comp.CreateScalarKeyFrameAnimation();
                anim.Target = "RotationAngleInDegrees";
                anim.Duration = TimeSpan.FromMilliseconds(RefreshSpinMs);
                anim.InsertKeyFrame(0f, 0f);
                anim.InsertKeyFrame(1f, 360f);
                visual.StartAnimation("RotationAngleInDegrees", anim);
                anim.Dispose();
            }
            catch (Exception ex)
            {
                App.Trace($"RefreshSpin failed: {ex.Message}");
            }
        }

        private static void StopRefreshSpin(FontIcon icon)
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(icon);
                visual.StopAnimation("RotationAngleInDegrees");
                visual.RotationAngleInDegrees = 0f;
            }
            catch { }
        }

        /// <summary>书架内容一次轻微呼吸：只动合成器上的不透明度，不重排、不重建封面。</summary>
        private void PlayShelfRefreshPulse()
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(BooksGrid);
                var comp = visual.Compositor;
                visual.StopAnimation("Opacity");
                var anim = comp.CreateScalarKeyFrameAnimation();
                anim.Target = "Opacity";
                anim.Duration = TimeSpan.FromMilliseconds(360);
                anim.InsertKeyFrame(0f, 1f);
                anim.InsertKeyFrame(0.40f, 0.78f);
                anim.InsertKeyFrame(1f, 1f);
                visual.StartAnimation("Opacity", anim);
                anim.Dispose();
            }
            catch (Exception ex)
            {
                App.Trace($"ShelfRefreshPulse failed: {ex.Message}");
            }
        }

        private async Task ShowRefreshToastAsync(string message)
        {
            var version = ++_refreshToastVersion;
            try
            {
                RefreshToastText.Text = message;
                RefreshToast.Visibility = Visibility.Visible;
                RefreshToast.Opacity = 0;
                FadeToast(0, 1, 160);

                await Task.Delay(RefreshToastHoldMs);
                if (version != _refreshToastVersion) return;
                FadeToast(1, 0, 200);

                await Task.Delay(220);
                if (version != _refreshToastVersion) return;
                RefreshToast.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex)
            {
                App.Trace($"RefreshToast failed: {ex.Message}");
                RefreshToast.Visibility = Visibility.Collapsed;
            }
        }

        /// <summary>
        /// 提示条淡入淡出：WinUI Composition 独立关键帧动画，Opacity 由合成器驱动。
        /// 原实现用 <c>EnableDependentAnimation=true</c> 的 Storyboard，强制回 UI 线程逐帧；
        /// 导入完成时 GridView 正在为新卡片布局，那条动画最容易掉帧。
        /// 先把视觉基值设为终值，避免动画结束后回落造成闪一下。
        /// </summary>
        private void FadeToast(double from, double to, int durationMs)
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(RefreshToast);
                visual.StopAnimation("Opacity");
                // XAML 属性与合成基值同步到终值：动画结束回落时不会闪回旧值。
                // 这两句与 StartAnimation 同步执行，中间不会绘制一帧终态。
                RefreshToast.Opacity = to;
                visual.Opacity = (float)to;
                var anim = visual.Compositor.CreateScalarKeyFrameAnimation();
                anim.Duration = TimeSpan.FromMilliseconds(durationMs);
                anim.InsertKeyFrame(0f, (float)from);
                anim.InsertKeyFrame(1f, (float)to);
                visual.StartAnimation("Opacity", anim);
                anim.Dispose();
            }
            catch (Exception ex)
            {
                App.Trace($"FadeToast composition failed: {ex.Message}");
                RefreshToast.Opacity = to;
            }
        }

        /// <summary>离开书库 / 再次刷新时收起提示并让旧的淡出计时失效。</summary>
        private void HideRefreshToast()
        {
            _refreshToastVersion++;
            try { ElementCompositionPreview.GetElementVisual(RefreshToast).StopAnimation("Opacity"); }
            catch { }
            RefreshToast.Visibility = Visibility.Collapsed;
            RefreshToast.Opacity = 0;
        }

        /// <summary>搜索防抖：连续击键时每次都全量过滤 + 逐项 Move/Insert，大书库会反复
        /// 驱动 GridView 布局。150ms 内只保留最后一次输入；ApplyFilter 读取的是搜索框
        /// 当前文本，延迟执行不会用到过期关键字。</summary>
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchDebounce;

        private void SearchBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
        {
            if (args.Reason != AutoSuggestionBoxTextChangeReason.UserInput) return;
            if (_searchDebounce == null)
            {
                _searchDebounce = DispatcherQueue.CreateTimer();
                _searchDebounce.Interval = TimeSpan.FromMilliseconds(150);
                _searchDebounce.IsRepeating = false;
                _searchDebounce.Tick += SearchDebounce_Tick;
            }
            _searchDebounce.Stop();
            _searchDebounce.Start();
        }

        private void SearchDebounce_Tick(
            Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args) => ApplyFilter();

        private async void BooksGrid_ItemClick(object sender, ItemClickEventArgs e)
        {
            if (e.ClickedItem is LibraryBook book)
            {
                // 多选态：选中状态已经由 GridView 的 SelectionMode=Multiple 切换过了
                // （ItemClick 在选择之后触发），这里只需要阻止打开书籍。
                // 绝不能再 toggle 一次——那会与内建切换相互抵消，表现为「点了没反应」。
                if (_selectionMode) return;

                // Ctrl / Shift + 单击：进入多选而不是打开书籍。
                // 修饰键在 PointerPressed 时取好（ItemClickEventArgs 不携带键盘状态）。
                bool ctrl = _ctrlAtPress;
                bool shift = _shiftAtPress;
                _ctrlAtPress = false;
                _shiftAtPress = false;
                if (ctrl || shift || IsVirtualKeyDown(VirtualKey.Control) ||
                    IsVirtualKeyDown(VirtualKey.Shift))
                {
                    EnterSelectionMode(book);
                    return;
                }

                App.Trace($"LibraryPage.ItemClick: {book.Title}");
                // 记为“最近打开”并移到书架第一位：退回书架时顺序才符合直觉
                LibraryService.MarkOpened(book);
                // 不再在此刻注册 1200ms 防抖写盘：它恰好落在新书首屏/整章补齐
                // 窗口，全量序列化 library.json + Flush(true) 会与排版抢 IO/UI。
                // 离页时 ReaderPage.OnNavigatedFrom 已有 SaveAsync 兜底。
                await NavigateToReaderAsync(book);
                App.Trace("LibraryPage.Navigate dispatched");
            }
        }

        /// <summary>当前线程的按键状态（比 KeyDown 订阅更可靠：不依赖焦点与窗口激活）。</summary>
        private static bool IsVirtualKeyDown(VirtualKey key) =>
            Microsoft.UI.Input.InputKeyboardSource
                .GetKeyStateForCurrentThread(key)
                .HasFlag(CoreVirtualKeyStates.Down);

        /// <summary>
        /// 进入多选态。<paramref name="book"/> 为空时只切换模式（例如从操作栏按钮进入）；
        /// 非空时把该卡加入选择集合。
        /// 用 Multiple 而不是 Extended：多选态内单击 = 切换该项，不会因为「忘了按 Ctrl」
        /// 而把已选中的其他书清空（Extended 的单击是单选语义，最容易踩这个坑）。
        /// </summary>
        private void EnterSelectionMode(LibraryBook? book)
        {
            if (!_selectionMode)
            {
                _selectionMode = true;
                // 先切模式再清空：SelectionMode=None 时 SelectedItems 不可写
                BooksGrid.SelectionMode = ListViewSelectionMode.Multiple;
                BooksGrid.SelectedItems.Clear();
                // 保留 IsItemClickEnabled：选择由 SelectionMode 处理，
                // ItemClick 里直接 return 就能保证不打开书籍。
                // 关掉它反而可能连带影响内建的点击选中行为。
                SelectionBar.Visibility = Visibility.Visible;
                App.Trace("LibraryPage: selection mode ON");
            }
            if (book != null)
            {
                // 注意时序：SelectionMode 刚从 None 切到 Multiple 时，GridView 内部
                // 的选择节点会在本帧稍后重建，此刻直接 Add 会被那次重建清掉，
                // 表现为「进入了多选、但一本都没选中」。放到下一轮 UI 队列再补，
                // 此时模式切换已完成，Add 才能留下来。
                var target = book;
                DispatcherQueue.TryEnqueue(() =>
                {
                    if (!_selectionMode) return;
                    if (!BooksGrid.SelectedItems.Contains(target))
                        BooksGrid.SelectedItems.Add(target);
                    UpdateSelectionUi();
                });
            }
            UpdateSelectionUi();
        }

        /// <summary>退出多选态并还原单击打开书籍的行为。可重复调用。</summary>
        private void ExitSelectionMode()
        {
            if (!_selectionMode) return;
            _selectionMode = false;
            // 先清选择再改模式：切回 None 之后 SelectedItems 不能再修改
            BooksGrid.SelectedItems.Clear();
            // 双保险：SelectedItems 与数据项标记本应同步，但本页被 NavigationCacheMode
            // 缓存复用，离开时宁可再全量清一遍，确保返回书架不会带着上一次的选中
            foreach (var book in _shown) book.IsSelected = false;
            BooksGrid.SelectionMode = ListViewSelectionMode.None;
            SelectionBar.Visibility = Visibility.Collapsed;
            UpdateSelectionUi();
            App.Trace("LibraryPage: selection mode OFF");
        }

        private void BooksGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 只改数据项上的标记，视觉交给 DataTemplate 的 x:Bind：
            // 容器被回收 / 复用时绑定会自动按当前值重绘，
            // 不存在「离开书库再回来还留着上一次选中」的情况
            foreach (var item in e.RemovedItems)
                if (item is LibraryBook removed) removed.IsSelected = false;
            foreach (var item in e.AddedItems)
                if (item is LibraryBook added) added.IsSelected = true;

            if (!_selectionMode || _suppressSelectionUi) return;
            UpdateSelectionUi();
        }

        private void UpdateSelectionUi()
        {
            // 兜底：可见性每次都与多选态对齐，任何一条路径漏设都会被这里纠正
            SelectionBar.Visibility = _selectionMode ? Visibility.Visible : Visibility.Collapsed;
            // 多选栏是贴底浮层（高约 40 + 底距 20）：给它留出底部内边距，
            // 否则滚到最后一排时书卡的进度文字会被整条盖住。
            // 只在状态真的变化时赋值，避免每次 SelectionChanged 都触发一次面板重排。
            double bottomPadding = _selectionMode ? SelectionBarReserveHeight : 16;
            if (Math.Abs(BooksGrid.Padding.Bottom - bottomPadding) > 0.5)
                BooksGrid.Padding = new Thickness(16, 16, 16, bottomPadding);
            int count = BooksGrid.SelectedItems.Count;
            SelectionCountText.Text = $"已选 {count} 本";
            SelectionBackupButton.IsEnabled = count > 0;
            SelectionDeleteButton.IsEnabled = count > 0;
            // 当前可见的书全部选中时，按钮语义翻转为「全不选」
            bool allSelected = _shown.Count > 0 && count >= _shown.Count;
            SelectionSelectAllButton.Content = allSelected ? "全不选" : "全选";
            SelectionSelectAllButton.IsEnabled = _shown.Count > 0;
        }

        private List<LibraryBook> SelectedBooks()
        {
            var list = new List<LibraryBook>(BooksGrid.SelectedItems.Count);
            foreach (var item in BooksGrid.SelectedItems)
                if (item is LibraryBook book) list.Add(book);
            return list;
        }

        private void SelectionSelectAll_Click(object sender, RoutedEventArgs e)
        {
            if (!_selectionMode) return;
            bool allSelected = _shown.Count > 0 && BooksGrid.SelectedItems.Count >= _shown.Count;
            // 全选上千本时逐项 Add 会触发同样多次 SelectionChanged：
            // 批量期间抑制刷新，结束后统一更新一次
            _suppressSelectionUi = true;
            try
            {
                BooksGrid.SelectedItems.Clear();
                if (!allSelected)
                {
                    // 只全选「当前可见」：搜索结果里点全选不应该把过滤掉的书也选中
                    foreach (var book in _shown)
                        BooksGrid.SelectedItems.Add(book);
                }
            }
            finally
            {
                _suppressSelectionUi = false;
            }
            UpdateSelectionUi();
        }

        private async void SelectionBackup_Click(object sender, RoutedEventArgs e)
        {
          try
          {
            if (!_selectionMode) return;
            var books = SelectedBooks();
            if (books.Count == 0) return;
            await RunBackupAsync(books);
          }
          catch (Exception ex) { App.LogCrash("LibraryPage.SelectionBackup_Click", ex); }
        }

        private async void SelectionDelete_Click(object sender, RoutedEventArgs e)
        {
            if (!_selectionMode) return;
            var books = SelectedBooks();
            if (books.Count == 0) return;
            if (_libraryBusy) return;
            // 删除与导入/备份同属批处理：占用期间屏蔽重复触发，
            // 否则第二次点击会在第一批写盘途中再取一遍选择集合（含已删引用）
            _libraryBusy = true;
            bool gateOwned = false;
            try
            {
                var dialog = new ContentDialog
                {
                    Title = $"删除 {books.Count} 本图书",
                    Content = books.Count == 1
                        ? $"确定要将《{books[0].Title}》从书库中删除吗？阅读进度、书签、标记与笔记都将一并删除，且无法撤销。"
                        : $"确定要将选中的 {books.Count} 本书从书库中删除吗？这些书的阅读进度、书签、标记与笔记都将一并删除，且无法撤销。",
                    PrimaryButtonText = "删除",
                    CloseButtonText = "取消",
                    DefaultButton = ContentDialogButton.Close,
                    XamlRoot = XamlRoot
                };
                await _dialogGate.WaitAsync();
                gateOwned = true;
                if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
                int removed = await LibraryService.RemoveManyAsync(books);
                if (removed == 0)
                {
                    // 已在 _dialogGate 内，直接 ShowAsync，不能再经 ShowError（会重复取门而死锁）
                    var fail = new ContentDialog
                    {
                        Title = "删除失败",
                        Content = "元数据写入失败，书籍已全部保留在书库中（通常为磁盘空间不足或目录被占用）。",
                        CloseButtonText = "确定",
                        XamlRoot = XamlRoot
                    };
                    try { await fail.ShowAsync(); }
                    catch (Exception ex) { App.LogCrash("LibraryPage.SelectionDeleteFailDialog", ex); }
                    return;
                }
                App.Trace($"LibraryPage: removed {removed} books in selection mode");
                // 删除后书已不在源集合里：退出多选并重算可见列表
                ExitSelectionMode();
                ApplyFilter();
            }
            catch (Exception ex)
            {
                App.LogCrash("LibraryPage.SelectionDelete", ex);
            }
            finally
            {
                if (gateOwned) _dialogGate.Release();
                _libraryBusy = false;
            }
        }

        private void SelectionExit_Click(object sender, RoutedEventArgs e) => ExitSelectionMode();

        private void LibraryPage_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (!_selectionMode) return;
            if (e.Key == VirtualKey.Escape)
            {
                e.Handled = true;
                ExitSelectionMode();
            }
        }

        /// <summary>
        /// 进入阅读器的统一转场编排：
        /// 1. 点击瞬间在线程池开始预热打开书源（纯 IO+解析，不碰 UI 线程）；
        /// 2. 书库整页内容与窗口标题栏内容并行淡出（150ms），两者都结束后
        ///    再折叠标题栏并导航：折叠引起的高度变化与书架重排发生在内容不可见之后；
        /// 3. 以无页面转场导航，阅读器内容就绪后自己播一次轻量原生元素入场，
        ///    书源打开耗时与入场并行，时序不依赖书的大小。
        /// </summary>
        private async Task<bool> NavigateToReaderAsync(LibraryBook book)
        {
            if (_navigating) return false;
            _navigating = true;
            LibraryRoot.IsHitTestVisible = false;
            // 先收起可能还开着的右键菜单：Frame 导航会卸载本页，如果让 popup 在
            // 可视树被拆的过程中关闭，它的 Closing 回调还要去读树（悬浮层、presenter），
            // 正是闪退的来源。这里树还完整，关起来最安全。
            CloseActiveMenu();

            // ③ 立即在线程池开始打开书源（含 TXT 大文件分章等 CPU 段，全部离开 UI 线程）
            var style = ReaderSettings.Current.ToBookStyle();
            var filePath = book.FilePath;
            var format = book.Format;
            Task<IBookSource> sourceTask = Task.Run<IBookSource>(async () =>
            {
                if (format == "txt") return await TxtBookSource.OpenAsync(filePath, style);
                // 该书目录下的 sizes.json 作为预热种子（图多的书免去全章图片头解压）：
                // 读盘也在线程池里做，点击到导航之间不碰磁盘
                return await EpubBookSource.OpenAsync(filePath, style,
                    LibraryService.LoadImageSizesSync(book));
            });

            try
            {
                // 书库页（含警告条/书架）与窗口标题栏同步渐隐；任一动画在后台卡住
                // 都有超时兜底，不会把导航永久卡在淡出上。
                Task shelfFade = FadeOutShelfAsync();
                Task titleBarFade = App.MainWindowInstance is MainWindow mwExit
                    ? mwExit.PlayLibraryTitleBarExitAsync()
                    : Task.CompletedTask;
                await Task.WhenAll(shelfFade, titleBarFade);

                if (ReaderSettings.Current.AutoHideChrome && App.MainWindowInstance is MainWindow mw)
                    mw.SetFullBleedChrome(true);

                // 不做整页级别的入场位移：EntranceNavigationTransitionInfo 会让整页
                // 上移 + 淡入，沉浸模式下整屏都是它，位移幅度大、观感发晕；叠加首屏内容
                // 自己的上滑入场后是"动两次"，更明显。改为无页面转场，只由阅读页内容
                // 就绪时播一次轻量的原生元素入场（EntranceThemeTransition，见 ReaderPage）。
                bool navigated = Frame.Navigate(typeof(ReaderPage),
                    new ReaderLaunchArgs { Id = book.Id, SourceTask = sourceTask, FrameEntrance = true },
                    new SuppressNavigationTransitionInfo());
                // 导航被拒绝（返回 false）时不会触发阅读器 OnNavigatedTo/书库 OnNavigatedTo：
                // 必须就地恢复书库视觉、标题栏并释放预热书源，
                // 否则 _navigating 与命中测试关闭状态会永久卡住书架页，
                // 书库还会停在淡出后的全透明态、系统标题栏保持折叠
                if (!navigated)
                {
                    RestoreAfterNavigationFailure(sourceTask);
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                App.LogCrash("LibraryPage.NavigateToReader", ex);
                RestoreAfterNavigationFailure(sourceTask);
                return false;
            }
        }

        /// <summary>
        /// 未成功进入阅读器时的统一回滚：复位书架视觉、恢复系统标题栏、
        /// 解除点击屏蔽，并释放后台已预热但不会被阅读器接收的书源（其持有书籍文件句柄）。
        /// </summary>
        private void RestoreAfterNavigationFailure(Task<IBookSource> sourceTask)
        {
            // 回滚是"点击没有成功"的静默复位，不播入场：书架必须立刻恢复可交互
            try { _shelfExitStoryboard?.Stop(); }
            catch { }
            LibraryRoot.Opacity = 1;
            SnapShelfOpacity(1);
            LibraryRoot.IsHitTestVisible = true;
            // 导航被拒绝时阅读页构造函数可能已经折叠了标题栏：
            // 先取消书库标题栏的淡出临时态，再展开；SetFullBleedChrome(false)
            // 幂等（标准模式下本就是展开态），其内部会一并 RestoreTitleBarOpacity。
            if (App.MainWindowInstance is MainWindow mw)
            {
                mw.CancelLibraryTitleBarExit();
                mw.SetFullBleedChrome(false);
            }
            _navigating = false;
            _ = DiscardPrewarmedSourceAsync(sourceTask);
        }

        /// <summary>预热书源可能仍在线程池打开中：等其完成后再释放；打开失败则无需处理。
        /// 释放本身（关闭 zip 句柄）也可能等待在途解压，放到线程池，避免卡住书架交互。</summary>
        private static async Task DiscardPrewarmedSourceAsync(Task<IBookSource> sourceTask)
        {
            try
            {
                var source = await sourceTask;
                _ = Task.Run(() =>
                {
                    try { source.Dispose(); }
                    catch (Exception ex)
                    {
                        // 释放失败通常意味着 zip/文件句柄没关上，随后删书、迁移会失败
                        App.Trace($"prewarmed source dispose failed: {ex.GetType().Name}: {ex.Message}");
                    }
                });
            }
            catch { /* 打开本来就失败，没有可释放对象；观察掉任务异常即可 */ }
        }

        private void BookItem_RightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.DataContext is not LibraryBook book) return;
            e.Handled = true;
            // 右键按下与左键共用同一套缩放；菜单弹出时确保回弹已经开始，
            // 不依赖 PointerReleased 是否被 flyout 吞掉。
            RestorePressedElements();
            ShowBookContextMenu(fe, book, e.GetPosition(fe));
        }

        /// <summary>键盘 Shift+F10 / 长按的等价入口：原先只有 RightTapped，
        /// 不使用指针的读者完全无法打开书卡菜单。</summary>
        private void BookItem_ContextRequested(object sender, ContextRequestedEventArgs e)
        {
            if (sender is not FrameworkElement fe || fe.DataContext is not LibraryBook book) return;
            e.Handled = true;
            // 键盘触发时没有指针坐标，用卡片中心作为菜单锚点
            if (!e.TryGetPosition(fe, out var position))
                position = new Windows.Foundation.Point(fe.ActualWidth / 2, fe.ActualHeight / 2);
            RestorePressedElements();
            ShowBookContextMenu(fe, book, position);
        }

        // —— 书卡悬浮与右键菜单 ——
        //
        // 视觉上只有一个事实：同一时刻最多一张书卡点亮 HoverOverlay。点亮谁由下面
        // 几个字段推导（UpdateBookHover），不依赖任何关闭/打开事件的先后顺序：
        //   1. _menuHost            菜单对应的书卡，菜单存在期间恒亮；
        //   2. _pointerOverHost     指针所在的书卡，菜单存在时不参与；
        //      菜单关闭的同一刻按真实光标位置重新命中测试（见 HandleMenuClosing），
        //      不再经历「先熄灭、等指针移动再点亮」的中间态，选中与悬浮不会分两次加深。
        //
        // 旧实现是「事件驱动补丁」：打开时点亮 _lastBookMenuHost，关闭时熄灭
        // _lastBookMenuHost。右键直接切到另一张卡时，旧菜单的关闭（可能是延迟投递的
        // Closed，或 light dismiss 与 RightTapped 的先后不同）会碰上 _lastBookMenuHost
        // 已被改写成新卡的时刻，于是旧卡再也没人把 Opacity 清零，灰底永久残留。
        // 改成推导式后，每次切换都先熄灭 _hoveredHost 再点亮新卡，既不会亮两张，
        // 也不存在「漏关」这条路径。
        private FrameworkElement? _pointerOverHost;
        private FrameworkElement? _menuHost;
        private FrameworkElement? _hoveredHost;
        private BookMenuSession? _activeMenu;

        /// <summary>
        /// 一次右键菜单的完整状态：flyout、它所属的书卡、它自己的淡出动画。
        /// 每次右键都新建实例，旧菜单迟到的关闭回调只会比对到自己这张卡，
        /// 不会像复用同一个 MenuFlyout 那样把新菜单的宿主或动画当成自己的。
        /// </summary>
        private sealed class BookMenuSession
        {
            public BookMenuSession(FrameworkElement host) => Host = host;

            public FrameworkElement Host { get; }
            public MenuFlyout Flyout { get; set; } = null!;
            /// <summary>切换菜单时立即关闭，跳过淡出。</summary>
            public bool SkipCloseFade { get; set; }
            public bool FadeOutInProgress { get; set; }
            /// <summary>淡出代次：Completed 与超时兜底靠它保证幂等，旧一轮的迟到收尾不能关掉新一轮菜单。</summary>
            public int FadeOutSeq { get; set; }
            public Storyboard? Fade { get; set; }
        }

        // 同一张卡的第二次请求（鼠标右键会同时投递 RightTapped 与 ContextRequested）
        // 只处理一次。判据必须是时间窗：ShowAt 之后 Flyout.IsOpen 在同一帧里仍为 false，
        // 拿它判断会漏掉第二次请求，于是先开一个 popup、紧接着又开第二个——
        // 第一个丢了归属，再没人关它，导航拆页时它才被框架收掉（崩溃现场就在这里）。
        private long _lastMenuRequestTick;
        private FrameworkElement? _lastMenuRequestHost;

        private void ShowBookContextMenu(FrameworkElement fe, LibraryBook book,
            Windows.Foundation.Point position)
        {
            long now = System.Environment.TickCount64;
            if (ReferenceEquals(_lastMenuRequestHost, fe) && now - _lastMenuRequestTick < 250)
                return;
            _lastMenuRequestTick = now;
            _lastMenuRequestHost = fe;

            // 旧菜单必须在下一条菜单出现前彻底关掉：立即关闭（不播淡出），
            // 它自己的关闭回调只会释放它自己那张卡的悬浮。
            CloseActiveMenu();

            var session = new BookMenuSession(fe);
            session.Flyout = BuildBookMenu(session, book);
            _activeMenu = session;
            // 先点亮菜单目标再弹出：菜单存在期间这张卡恒亮，与指针是否还压在卡上无关。
            _menuHost = fe;
            UpdateBookHover();

            App.Trace($"menu: show {book.Title}");
            try
            {
                session.Flyout.ShowAt(fe, position);
            }
            catch (Exception ex)
            {
                App.Trace($"menu: show failed {ex.Message}");
                if (ReferenceEquals(_activeMenu, session)) _activeMenu = null;
                if (ReferenceEquals(_menuHost, fe))
                {
                    _menuHost = null;
                    UpdateBookHover();
                }
            }
        }

        /// <summary>立即关掉当前菜单（不播淡出），并交还它的悬浮。</summary>
        private void CloseActiveMenu()
        {
            var session = _activeMenu;
            _activeMenu = null;
            if (session is null) return;
            session.SkipCloseFade = true;
            session.FadeOutInProgress = false;
            StopMenuFade(session);
            // 不判 IsOpen：刚 ShowAt 完它可能还是 false，而 popup 已经在路上，
            // 漏掉这次 Hide 就会留下一个没人管的菜单。对未打开的 flyout，Hide 是空操作。
            try { session.Flyout.Hide(); }
            catch (Exception ex) { App.Trace($"menu: hide failed {ex.Message}"); }
        }

        /// <summary>
        /// 构建一次右键菜单（每次右键都是新实例）。与阅读页标记菜单一致：
        /// 关掉 MenuFlyout 内置滑入动画和外置 SystemBackdrop，让卡片与文字同层；
        /// 用 WinUI 原生 Storyboard + DoubleAnimation 做 120ms 淡入 / 90ms 淡出。
        /// 生命周期回调只通过 <paramref name="session"/> 操作它自己那张卡。
        /// </summary>
        private MenuFlyout BuildBookMenu(BookMenuSession session, LibraryBook book)
        {
            var menu = new MenuFlyout
            {
                AreOpenCloseAnimationsEnabled = false,
                SystemBackdrop = null
            };
            // 三个生命周期回调都包一层：这些回调由 WinUI 通过 ABI 调进来，
            // 一旦有异常穿过边界就变成 stowed exception 直接终止进程（0xc000027b），
            // 而它们只做动画与悬浮记账，出错也不该让整个应用崩掉。
            menu.Opened += (_, _) =>
            {
                try
                {
                    // 复用同一个 session 重新打开：先停掉上一次没播完的淡出。
                    if (session.FadeOutInProgress)
                    {
                        session.FadeOutInProgress = false;
                        StopMenuFade(session);
                    }
                    PlayMenuFade(session, fadeIn: true, onCompleted: null);
                }
                catch (Exception ex) { App.Trace($"menu: opened handler failed {ex.Message}"); }
            };
            menu.Closing += (_, e) =>
            {
                try { HandleMenuClosing(session, e); }
                catch (Exception ex)
                {
                    // 不让异常穿过 ABI：放行原生关闭，菜单照常收掉。
                    e.Cancel = false;
                    App.Trace($"menu: closing handler failed {ex.Message}");
                }
            };
            menu.Closed += (_, _) =>
            {
                try
                {
                    StopMenuFade(session);
                    if (ReferenceEquals(_activeMenu, session)) _activeMenu = null;
                }
                catch (Exception ex) { App.Trace($"menu: closed handler failed {ex.Message}"); }
            };

            var open = new MenuFlyoutItem { Text = "打开", Icon = new FontIcon { Glyph = "\uE736" } };
            open.Click += async (_, _) =>
            {
                LibraryService.MarkOpened(book);
                LibraryService.RequestSave();
                await NavigateToReaderAsync(book);
            };
            var select = new MenuFlyoutItem { Text = "选择", Icon = new FontIcon { Glyph = "\uE73E" } };
            select.Click += (_, _) => EnterSelectionMode(book);
            var remove = new MenuFlyoutItem { Text = "从书库删除", Icon = new FontIcon { Glyph = "\uE74D" } };
            remove.Click += async (_, _) => await ConfirmDelete(book);
            menu.Items.Add(open);
            menu.Items.Add(select);
            menu.Items.Add(remove);
            return menu;
        }

        /// <summary>
        /// 唯一的悬浮入口：按「菜单优先、其次指针」推导出应该点亮的那张卡。
        /// 切换时先把上一张熄灭，因此同一时刻不可能有两张卡亮着，
        /// 也不存在某条关闭路径漏掉清零（旧实现里灰底永久残留的根因）。
        /// </summary>
        private void UpdateBookHover()
        {
            FrameworkElement? desired = _menuHost ?? _pointerOverHost;
            if (ReferenceEquals(desired, _hoveredHost)) return;
            if (_hoveredHost is { } previous) SetHoverOverlay(previous, false);
            _hoveredHost = desired;
            if (desired is { } current) SetHoverOverlay(current, true);
        }

        /// <summary>点亮 / 熄灭某张书卡的悬浮层；容器已被回收或正在随导航拆树时静默忽略。</summary>
        private static void SetHoverOverlay(FrameworkElement host, bool on)
        {
            try
            {
                var container = FindAncestor<GridViewItem>(host);
                if (container is null) return;
                var overlay = FindHoverOverlay(container);
                if (overlay != null) overlay.Opacity = on ? 1 : 0;
            }
            catch (Exception ex)
            {
                // 悬浮只是一层装饰：读树失败（元素正在被销毁）绝不能向上抛，
                // 否则会从弹出菜单的 Closing 回调穿过 ABI 变成进程级崩溃。
                App.Trace($"menu: hover apply failed {ex.Message}");
            }
        }

        /// <summary>离开书库时清掉悬浮与菜单，避免缓存页留下上一次的状态。</summary>
        private void ClearBookHoverState()
        {
            CloseActiveMenu();
            _pointerOverHost = null;
            _menuHost = null;
            // 防重窗口的宿主引用同样放开：容器可能已被回收，留着只会多拖一份已拆的可视树
            _lastMenuRequestHost = null;
            UpdateBookHover();
        }

        /// <summary>在容器模板中找到唯一的 HoverOverlay。</summary>
        private static Border? FindHoverOverlay(DependencyObject root)
        {
            if (root is Border border && border.Name == "HoverOverlay") return border;
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var found = FindHoverOverlay(VisualTreeHelper.GetChild(root, i));
                if (found != null) return found;
            }
            return null;
        }

        /// <summary>从任意元素沿可视化树向上找指定类型的祖先（书卡 → GridViewItem）。</summary>
        private static T? FindAncestor<T>(DependencyObject? node) where T : DependencyObject
        {
            while (node != null)
            {
                if (node is T match) return match;
                node = VisualTreeHelper.GetParent(node);
            }
            return null;
        }

        /// <summary>在可视化树里向下找第一个指定类型的元素（GridView 模板里的 ScrollViewer）。</summary>
        private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
        {
            int count = VisualTreeHelper.GetChildrenCount(root);
            for (int i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                if (child is T match) return match;
                if (FindDescendant<T>(child) is { } found) return found;
            }
            return null;
        }

        /// <summary>
        /// 按真实光标位置命中的书卡。菜单打开期间卡片收不到指针事件，任何缓存的
        /// 指针位置都可能已过期；WinUI 没有公开「当前指针位置」的 API，因此与
        /// ReaderPage 一样用 Win32 取屏幕坐标并换算成窗口 DIP 坐标，再走原生
        /// 命中测试。菜单关闭的同一刻调用，保证选中与悬浮同帧生效。
        /// </summary>
        private FrameworkElement? FindBookHostAtCursor()
        {
            try
            {
                if (App.MainWindowInstance is null) return null;
                var hwnd = WindowNative.GetWindowHandle(App.MainWindowInstance);
                if (hwnd == IntPtr.Zero || !GetCursorPos(out var screen)) return null;
                if (!ScreenToClient(hwnd, ref screen)) return null;
                var scale = GetDpiForWindow(hwnd) / 96.0;
                if (scale <= 0) scale = 1.0;
                // FindElementsInHostCoordinates 使用应用窗口坐标（客户区 DIP，含扩展
                // 标题栏），与 ReaderPage.PollPointerPosition 的口径一致。
                var point = new Windows.Foundation.Point(screen.X / scale, screen.Y / scale);
                foreach (var element in VisualTreeHelper.FindElementsInHostCoordinates(point, BooksGrid))
                {
                    if (FindAncestor<GridViewItem>(element) is { } container)
                        return HoverHostOf(container);
                }
            }
            catch (Exception ex) { App.Trace($"menu: cursor hit test failed {ex.Message}"); }
            return null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct NativePoint { public int X; public int Y; }

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out NativePoint pt);

        [DllImport("user32.dll")]
        private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint pt);

        [DllImport("user32.dll")]
        private static extern uint GetDpiForWindow(IntPtr hWnd);

        // —— 菜单随书架滚动收起 ——
        // MenuFlyout 锚定在卡片上，卡片滚走以后菜单会停在半空、和它指向的书对不上。
        // 滚动一开始就收起菜单（悬浮照常由 Closing 释放）。
        private ScrollViewer? _shelfScrollViewer;

        private void HookShelfScroll()
        {
            if (_shelfScrollViewer != null) return;
            _shelfScrollViewer = FindDescendant<ScrollViewer>(BooksGrid);
            if (_shelfScrollViewer is null) return;
            _shelfScrollViewer.ViewChanging += (_, _) =>
            {
                if (_activeMenu is null) return;
                CloseActiveMenu();
            };
        }

        /// <summary>
        /// 关闭菜单：先释放菜单对悬浮的占用——按真实光标位置重新命中，指针仍在卡上
        /// 则悬浮保持点亮（选中与悬浮同帧，避免二次加深）；Esc、点击菜单项、点别处
        /// light dismiss、切换菜单都要经过这里，任何路径都不会漏关。再决定要不要播 90ms 淡出。
        /// </summary>
        private void HandleMenuClosing(BookMenuSession session, FlyoutBaseClosingEventArgs e)
        {
            if (ReferenceEquals(_menuHost, session.Host))
            {
                _menuHost = null;
                // 菜单打开期间卡片收不到指针事件：在关闭的同一刻按真实光标位置
                // 重新命中测试，而不是先熄灭等指针移动。指针仍在这张卡上时悬浮保持
                // 点亮，选中的加深与悬浮的加深同一帧完成，不会出现二次加深的闪烁。
                _pointerOverHost = FindBookHostAtCursor();
                UpdateBookHover();
            }

            if (session.SkipCloseFade)
            {
                session.SkipCloseFade = false;
                return;
            }
            if (session.FadeOutInProgress)
            {
                // Hide() 触发的第二次 Closing：动画已经在播，直接放行。
                session.FadeOutInProgress = false;
                StopMenuFade(session);
                return;
            }

            session.FadeOutInProgress = true;
            int seq = ++session.FadeOutSeq;
            bool started = PlayMenuFade(session, fadeIn: false,
                onCompleted: () => CompleteMenuFadeOut(session, seq));

            if (started)
            {
                e.Cancel = true;
                // Storyboard.Completed 在窗口最小化/系统关闭动画等情况下可能不触发：
                // 旧实现会一直取消关闭，菜单以 Opacity=0 停在屏幕上吞掉后续点击。
                // 与阅读页标记菜单一致加超时兜底，到点按终态收起（淡出只有 90ms，250ms 足够）。
                _ = ForceMenuFadeOutAfterAsync(session, seq);
            }
            else session.FadeOutInProgress = false;
        }

        /// <summary>淡出动画的收尾：Completed 与超时兜底共用，按代次保证幂等。</summary>
        private void CompleteMenuFadeOut(BookMenuSession session, int seq)
        {
            if (seq != session.FadeOutSeq || !session.FadeOutInProgress) return;
            session.FadeOutInProgress = false;
            session.SkipCloseFade = true;
            StopMenuFade(session);
            try { session.Flyout.Hide(); }
            catch (Exception ex)
            {
                session.SkipCloseFade = false;
                App.Trace($"menu: hide failed {ex.Message}");
            }
        }

        private async Task ForceMenuFadeOutAfterAsync(BookMenuSession session, int seq)
        {
            try
            {
                await Task.Delay(250);
                // 回到 UI 线程收尾；代次与 FadeOutInProgress 双校验，保证只认当轮尚未收尾的淡出。
                void Run()
                {
                    if (seq == session.FadeOutSeq && session.FadeOutInProgress)
                        CompleteMenuFadeOut(session, seq);
                }
                if (!DispatcherQueue.TryEnqueue(Run))
                    App.Trace("menu: fade timeout enqueue failed");
            }
            catch (Exception ex) { App.Trace($"menu: fade timeout failed {ex.Message}"); }
        }

        private static void StopMenuFade(BookMenuSession session)
        {
            session.Fade?.Stop();
            session.Fade = null;
        }

        /// <summary>
        /// 找到指定 flyout 的 presenter。SystemBackdrop 已置空，卡片背景和文字都在
        /// presenter 内，因此只对 presenter 整层做淡入淡出，不会出现卡片与文字分层。
        /// </summary>
        private MenuFlyoutPresenter? FindMenuPresenter(MenuFlyout flyout)
        {
            if (XamlRoot == null) return null;
            MenuFlyoutPresenter? onlyCandidate = null;
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(XamlRoot))
            {
                if (popup.Child is not MenuFlyoutPresenter presenter) continue;
                popup.Opacity = 1; // Popup 级不透明度保持 1，只动 presenter
                if (PresenterBelongsTo(presenter, flyout)) return presenter;
                // 同时存在多个 MenuFlyoutPresenter 时不猜：宁可放弃动画，也不动别人的菜单。
                if (onlyCandidate != null) return null;
                onlyCandidate = presenter;
            }
            return onlyCandidate;
        }

        private static bool PresenterBelongsTo(MenuFlyoutPresenter presenter, MenuFlyout flyout)
        {
            if (flyout.Items.Count == 0 || presenter.Items.Count == 0) return false;
            return ReferenceEquals(flyout.Items[0], presenter.Items[0]);
        }

        /// <summary>
        /// 用 WinUI 原生 Storyboard 动画 presenter.Opacity（120ms 淡入 / 90ms 淡出）。
        /// 返回 false 表示动画没有启动，调用方据此决定是否放行原生关闭。
        /// </summary>
        private bool PlayMenuFade(BookMenuSession session, bool fadeIn, Action? onCompleted)
        {
            StopMenuFade(session);
            var presenter = FindMenuPresenter(session.Flyout);
            if (presenter is null) return false;

            var duration = TimeSpan.FromMilliseconds(fadeIn ? 120 : 90);
            var storyboard = new Storyboard();
            var animation = new DoubleAnimation
            {
                From = fadeIn ? 0 : 1,
                To = fadeIn ? 1 : 0,
                Duration = duration,
                FillBehavior = FillBehavior.HoldEnd
            };
            Storyboard.SetTarget(animation, presenter);
            Storyboard.SetTargetProperty(animation, "Opacity");
            storyboard.Children.Add(animation);
            storyboard.Completed += (_, _) =>
            {
                // 同一 session 只认当前这一份 Storyboard，旧的迟到 Completed 一律忽略。
                if (!ReferenceEquals(session.Fade, storyboard)) return;
                session.Fade = null;
                onCompleted?.Invoke();
            };

            // 不改 IsHitTestVisible：保持原生 light dismiss 的「首次点击只关菜单」。
            if (fadeIn) presenter.Opacity = 0;

            session.Fade = storyboard;
            try
            {
                storyboard.Begin();
                return true;
            }
            catch (Exception ex)
            {
                session.Fade = null;
                presenter.Opacity = 1;
                App.Trace($"menu: fade {(fadeIn ? "in" : "out")} failed {ex.Message}");
                return false;
            }
        }

        private async Task ConfirmDelete(LibraryBook book)
        {
            if (_libraryBusy) return;
            var dialog = new ContentDialog
            {
                Title = "删除图书",
                Content = $"确定要将《{book.Title}》从书库中删除吗？阅读进度、书签、标记与笔记都将一并删除，且无法撤销。",
                PrimaryButtonText = "删除",
                CloseButtonText = "取消",
                DefaultButton = ContentDialogButton.Close,
                XamlRoot = XamlRoot
            };
            await _dialogGate.WaitAsync();
            bool busyOwned = false;
            try
            {
                // 等门期间可能已有导入/备份开始；拿到门后再检查一次。
                if (_libraryBusy) return;
                _libraryBusy = true;
                busyOwned = true;
                if (await dialog.ShowAsync() == ContentDialogResult.Primary)
                {
                    bool removed = await LibraryService.RemoveAsync(book);
                    if (!removed)
                    {
                        // 已在 _dialogGate 内，直接 ShowAsync 不能再经 ShowError（会重复获取而死锁）
                        var fail = new ContentDialog
                        {
                            Title = "删除失败",
                            Content = "元数据写入失败，书籍已保留在书库中（通常为磁盘空间不足或目录被占用）。",
                            CloseButtonText = "确定",
                            XamlRoot = XamlRoot
                        };
                        try { await fail.ShowAsync(); }
                        catch (Exception ex) { App.LogCrash("LibraryPage.DeleteFailDialog", ex); }
                    }
                    ApplyFilter();
                }
            }
            catch (Exception ex)
            {
                App.LogCrash("LibraryPage.ConfirmDelete", ex);
            }
            finally
            {
                if (busyOwned) _libraryBusy = false;
                _dialogGate.Release();
            }
        }

    }

    /// <summary>
/// 封面路径 → BitmapImage。封面显示区 165×220 DIP，EPUB 内嵌封面源图常见
/// 1500×2000 以上像素；按原始分辨率解码每张要占约 10MB+ 原生位图，所以仍需限制
/// 解码尺寸。但卡片用 UniformToFill 铺满并裁剪，按下时还有缩放动画，若只按 1:1
/// 显示尺寸解码，放大与高 DPI 下没有任何余量，小字与线条就会发糊。
/// 这里按显示尺寸的 1.5 倍解码（比例保持 3:4，由 Logical 自动乘 DPI 缩放比），
/// 给裁剪/缩放留出超采样余量；面积约为 1:1 的 2.25 倍，单张在 200% 缩放下约
/// 1.4MB，配合下面的弱引用缓存，可见卡片的常驻内存仍在十几 MB 量级。
/// </summary>
public class CoverImageConverter : IValueConverter
{
    /// <summary>封面解码宽度（DIP）：显示宽 165 的 1.5 倍。高分屏由 Logical
    /// 模式自动放大到物理像素，任何 DPI 下都保持同样的超采样倍率。</summary>
    private const int CoverDecodeWidthDip = 248;
    /// <summary>封面解码高度（DIP）：显示高 220 的 1.5 倍，与宽度同为 3:4。
    /// 仍保留高度约束，极端长条封面（如 100×4000）不会被解成超高位图。</summary>
    private const int CoverDecodeHeightDip = 330;
    private const int MaxCachedCovers = 256;

    /// <summary>封面 ImageSource 复用：预解码在线程池写缓存，绑定在 UI 线程读缓存，
    /// 因此这里必须加锁。弱引用让仍在使用的封面直接复用，不再被引用的可正常回收。</summary>
    private static readonly object CacheLock = new();
    private static readonly Dictionary<string, WeakReference<ImageSource>> Cache =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>启动阶段就并行开始的封面预解码：与窗口构造、元数据读取重叠。
    /// 解码完全在线程池完成，不再等 UI 线程的 ImageOpened 事件。
    /// 只保留「在途」任务：完成后立即清除静态引用，否则结果列表里的 ImageSource
    /// 会被静态字段永久钉住；封面在返回前已同步写入上面的弱引用缓存，
    /// 绘制书架时仍能命中，不会重复解码。</summary>
    private static Task? _startupPreload;

    /// <summary>在 OnLaunched 里尽早启动首屏封面解码；绘制书架时直接取这一次的结果。</summary>
    internal static void BeginStartupPreload(IEnumerable<string> paths, TimeSpan timeout)
    {
        if (Volatile.Read(ref _startupPreload) != null) return;
        StartStartupPreload(paths, timeout);
    }

    /// <summary>取启动阶段已开始的预解码；没有则按需启动一次。
    /// 返回的 Task 仅供等待完成，不保证完成后仍可读取结果。</summary>
    internal static Task GetStartupPreload(IEnumerable<string> paths, TimeSpan timeout) =>
        Volatile.Read(ref _startupPreload) ?? StartStartupPreload(paths, timeout);

    private static Task StartStartupPreload(IEnumerable<string> paths, TimeSpan timeout)
    {
        var task = PreloadAsync(paths, timeout);
        _startupPreload = task;
        // 完成后清空静态字段：CompareExchange 只在字段仍指向本次任务时清除，
        // 不会误清后续启动的新任务。观察异常，避免 UnobservedTaskException。
        _ = task.ContinueWith(t =>
        {
            _ = t.Exception;
            Interlocked.CompareExchange(ref _startupPreload, null, t);
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        return task;
    }

    private static BitmapImage CreateImage() => new()
    {
        DecodePixelType = DecodePixelType.Logical,
        DecodePixelWidth = CoverDecodeWidthDip,
        DecodePixelHeight = CoverDecodeHeightDip
    };

    // 直接用本地绝对路径构造 Uri，由框架负责生成合法的 file:/// URI
    // （手动拼接无法正确转义中文、空格等字符，会导致封面加载失败）。
    // 必须先设好解码尺寸再赋 UriSource，解码开始后再改不生效。
    private static void SetSource(BitmapImage image, string path) =>
        image.UriSource = new Uri(path, UriKind.Absolute);

    private static bool TryGetCached(string path, out ImageSource source)
    {
        lock (CacheLock)
        {
            if (Cache.TryGetValue(path, out var weak) && weak.TryGetTarget(out var cached))
            {
                source = cached;
                return true;
            }
        }
        source = null!;
        return false;
    }

    private static void Remember(string path, ImageSource image)
    {
        lock (CacheLock)
        {
            if (Cache.Count >= MaxCachedCovers)
            {
                var dead = Cache.Where(kv => !kv.Value.TryGetTarget(out _))
                    .Select(kv => kv.Key).ToList();
                foreach (var key in dead) Cache.Remove(key);
                if (Cache.Count >= MaxCachedCovers) Cache.Clear();
            }
            Cache[path] = new WeakReference<ImageSource>(image);
        }
    }

    /// <summary>
    /// 首屏封面预解码：在把书单交给 GridView 之前先让 BitmapImage 加载完成，
    /// 这样卡片首次呈现时拿到的就是已解码的图，不会再先露出占位块（看上去像把
    /// 书名印在封面上的文字封面）再闪出真封面。返回的强引用须由调用方持有到
    /// 卡片完成绑定，否则弱引用缓存里的位图可能在这段时间被 GC 收走。
    /// </summary>
    public static async Task<List<ImageSource>> PreloadAsync(
        IEnumerable<string> paths, TimeSpan timeout)
    {
        var images = new List<ImageSource>();
        var pending = new List<Task>();
        foreach (var path in paths)
        {
            if (string.IsNullOrEmpty(path)) continue;
            if (TryGetCached(path, out var cached))
            {
                images.Add(cached);
                continue;
            }
            try
            {
                var image = CreateImage();
                var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                RoutedEventHandler? opened = null;
                ExceptionRoutedEventHandler? failed = null;
                opened = (_, _) =>
                {
                    image.ImageOpened -= opened;
                    image.ImageFailed -= failed;
                    tcs.TrySetResult();
                };
                failed = (_, _) =>
                {
                    image.ImageOpened -= opened;
                    image.ImageFailed -= failed;
                    tcs.TrySetResult();
                };
                image.ImageOpened += opened;
                image.ImageFailed += failed;
                SetSource(image, path);
                Remember(path, image);
                images.Add(image);
                pending.Add(tcs.Task);
            }
            catch (Exception ex)
            {
                App.Trace($"cover preload failed '{path}': {ex.GetType().Name}: {ex.Message}");
            }
        }
        if (pending.Count > 0)
        {
            var all = Task.WhenAll(pending);
            _ = await Task.WhenAny(all, Task.Delay(timeout));
        }
        return images;
    }

    public object? Convert(object value, Type targetType, object parameter, string language)
    {
        // 不做 File.Exists 探测：转换发生在 UI 线程，滚动书架时每项一次同步磁盘
        // 查询都是白花的时间；文件缺失时 BitmapImage 本来就会加载失败、什么也不显示。
        if (value is string path && path.Length > 0)
        {
            if (TryGetCached(path, out var cached))
                return cached;
            try
            {
                // 非首屏封面仍走原来的懒加载；首屏封面已被线程池预先解码进缓存。
                var image = CreateImage();
                SetSource(image, path);
                Remember(path, image);
                return image;
            }
            catch (Exception ex)
            {
                // 相对路径/非法 % 会让 new Uri 抛 UriFormatException：封面仍回退为
                // 占位图，但要能定位是哪本书的封面路径坏了
                App.Trace($"cover image failed '{path}': {ex.GetType().Name}: {ex.Message}");
            }
        }
        return null;
    }

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotImplementedException();
    }

    /// <summary>
    /// 文字封面背景：按书名稳定散列到一组深色渐变。同一本书在任何一次启动里
    /// 都得到同一个颜色，不会因为集合顺序变化而变化；渐变只由书名决定，
    /// 与明暗主题无关（相当于一张固定的封面图片）。
    /// </summary>
    public class TxtCoverBackgroundConverter : IValueConverter
    {
        /// <summary>深色底 + 白色书名：所有色组的亮度都足够低，白字在任何一组上都清晰。</summary>
        private static readonly (uint Start, uint End)[] Palette =
        {
            (0x1F3552, 0x2F5C86), // 藏蓝
            (0x4A2630, 0x7A4150), // 绛红
            (0x1E4038, 0x356B59), // 墨绿
            (0x3A2A52, 0x5E4680), // 深紫
            (0x5A3A22, 0x8A6038), // 棕铜
            (0x20323C, 0x3C5C6B), // 青灰
            (0x414126, 0x6B6A3E), // 橄榄
            (0x2A234E, 0x4A3D7C)  // 靛蓝
        };

        /// <summary>书名 → 画刷：书架上同一本书会反复绑定（容器回收复用），
        /// 复用画刷避免每次生成新的渐变对象。</summary>
        private const int MaxCachedCovers = 256;
        private static readonly object CacheLock = new();
        private static readonly Dictionary<string, Brush> Cache = new(StringComparer.Ordinal);

        public object Convert(object value, Type targetType, object parameter, string language)
        {
            var title = value as string ?? "";
            lock (CacheLock)
            {
                if (Cache.TryGetValue(title, out var cached)) return cached;
            }
            var (start, end) = Palette[IndexFor(title)];
            var brush = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 1)
            };
            brush.GradientStops.Add(new GradientStop { Color = FromRgb(start), Offset = 0 });
            brush.GradientStops.Add(new GradientStop { Color = FromRgb(end), Offset = 1 });
            lock (CacheLock)
            {
                // 与 CoverImageConverter 同一上限：书库标题来自文件名，长期大量导入
                // 会让这本是无界的静态字典随不同书名一直增长。
                if (Cache.Count >= MaxCachedCovers) Cache.Clear();
                Cache[title] = brush;
            }
            return brush;
        }

        /// <summary>FNV-1a：不依赖 string.GetHashCode（.NET 每次进程启动都会随机化，
        /// 同一本书的颜色会在重启后变化）。</summary>
        private static int IndexFor(string title)
        {
            uint hash = 2166136261;
            foreach (char c in title)
            {
                hash ^= c;
                hash *= 16777619;
            }
            return (int)(hash % (uint)Palette.Length);
        }

        private static Windows.UI.Color FromRgb(uint rgb) => Windows.UI.Color.FromArgb(
            255, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotImplementedException();
    }

    /// <summary>bool → Visibility：x:Bind 不保证所有版本都内置该转换，显式转换最稳。</summary>
    public class BoolToVisibilityConverter : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, string language) =>
            value is true ? Visibility.Visible : Visibility.Collapsed;

        public object ConvertBack(object value, Type targetType, object parameter, string language) =>
            throw new NotImplementedException();
    }
}
