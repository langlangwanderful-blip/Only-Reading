using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Windowing;
using 只是阅读.Services;
using 只是阅读.Views;
using Windows.UI;

namespace 只是阅读
{
    public sealed partial class MainWindow : Window
    {
        /// <summary>标准模式下自定义标题栏（系统最小化/最大化/关闭按钮所在行）的高度。
        /// 1.5 倍标准高（系统 Standard=32、Tall=48）：自绘行与系统按钮行同步取 Tall。</summary>
        public const double TitleBarHeight = 48;

        /// <summary>当前实际生效的标题栏高度：折叠模式（阅读器全屏沉浸）下为 0。</summary>
        public double EffectiveTitleBarHeight { get; private set; } = TitleBarHeight;

        /// <summary>
        /// 标题栏当前形态：false=书库（标题文字 + 搜索框 + 备份/添加/刷新），
        /// true=阅读页（返回书库 + 书名/章节 + 书签/设置/目录）。
        /// </summary>
        private bool _readerTitleBarActive;

        // —— 阅读页标题栏入场 ——
        // 标题栏属于窗口而非 ReaderPage，页面内的动画无法作用于它；
        // 进入阅读页时先把阅读页标题栏内容下移并隐藏，等首屏书页真正就绪后
        // 只做上滑、不做淡入，避免“标题栏先硬切出现、内容稍后才入场”的割裂感。
        private bool _readerTitleBarEntrancePending;
        private TitleBarAnimation? _readerTitleBarEntranceAnim;
        private FrameworkElement[]? _readerTitleBarEntranceItems;

        // 阅读页 → 书库的退场：标题栏内容先随阅读区一起淡出下滑，切换形态后再让
        // 书库标题栏内容淡入，避免返回瞬间标题栏硬切
        private TitleBarAnimation? _readerTitleBarExitAnim;
        private TaskCompletionSource? _readerTitleBarExitTcs;
        private TitleBarAnimation? _libraryTitleBarEntranceAnim;
        private FrameworkElement[]? _libraryTitleBarEntranceItems;
        // 冷启动整条标题栏（含分隔线）的淡入，与书库页根容器淡入并行。
        private Storyboard? _libraryTitleBarColdStartFadeStoryboard;
        // 进入阅读页时书库标题栏内容淡出：与书库页内容并行，避免切换时硬切。
        private TitleBarAnimation? _libraryTitleBarExitAnim;
        private TaskCompletionSource? _libraryTitleBarExitTcs;
        // 冷启动标题栏不再入场；从阅读页返回仍是从上方落下的原动画。
        private const double LibraryReturnEntranceOffset = -8;

        /// <summary>主导航帧：供 App 层“打开方式”文件激活时切换页面（XAML 生成的 RootFrame 字段为私有）。</summary>
        public Frame RootNavigation => RootFrame;

        /// <summary>导航代次：文件激活的异步导入期间若用户自己导航过，就不能再强制重置导航根。</summary>
        public long NavigationGeneration { get; private set; }

        /// <summary>书库首次导航完成信号。冷启动文件激活要等它完成，
        /// 否则会在 RootFrame 还没 Content 时误判并抢先导航，破坏首屏入场。</summary>
        private readonly TaskCompletionSource _libraryReadyTcs =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>供 App 层等待书库首次导航完成。</summary>
        public Task LibraryReady => _libraryReadyTcs.Task;

        /// <summary>窗口在首屏就绪前被关闭：取消等待，避免文件激活任务挂到超时。</summary>
        internal void CancelLibraryReadyWait() => _libraryReadyTcs.TrySetCanceled();

        /// <summary>
        /// 把窗口恢复（最小化时）并强制带到前台最顶层。
        /// 单实例重定向时旧进程受 Windows 前台锁限制，单纯 Activate() 往往只能让
        /// 任务栏图标闪烁；需由资源管理器启动的新进程先 AllowSetForegroundWindow
        /// 授权（见 Program.Main），再在本进程调用 Win32 前置 API。
        /// </summary>
        public void BringToForeground()
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                if (IsIconic(hwnd))
                    ShowWindow(hwnd, SwRestore);
                SetForegroundWindow(hwnd);
                BringWindowToTop(hwnd);
                SetActiveWindow(hwnd);
            }
            catch (Exception ex)
            {
                App.Trace($"BringToForeground failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 用随包发布的 App.ico 设置窗口图标。图标经 csproj Content + 生成后复制目标
        /// 同时存在于打包安装目录与松散布局的 Assets 子目录下；AppContext.BaseDirectory
        /// 在两种部署方式下都指向该目录。
        /// </summary>
        private void SetWindowIconFromAsset()
        {
            try
            {
                var iconPath = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "App.ico");
                if (System.IO.File.Exists(iconPath))
                    AppWindow.SetIcon(iconPath);
            }
            catch (Exception ex)
            {
                App.Trace($"SetWindowIconFromAsset failed: {ex.Message}");
            }
        }

        private const int SwRestore = 9;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool BringWindowToTop(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr SetActiveWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool IsIconic(IntPtr hWnd);

        private MicaBackdrop? _micaBackdrop;
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _rescanTimer;
        // 冷启动标题栏按钮投影/窗口图标的延迟初始化计时器。必须用字段 + 命名方法持有：
        // 匿名 lambda 会捕获 this，若关闭窗口时不退订，DispatcherQueue 会连同闭包
        // 钉住整棵窗口可视树，反复重建窗口会逐份叠加（与 _rescanTimer 同理）。
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _deferredChromeTimer;
        // 启动期覆盖系统忙碌光标的计时器：必须持有并可在 Closed 中 Stop/退订，
        // 否则窗口在 1.5s 内关闭时它仍每 16ms 改一次光标。
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _startupCursorTimer;
        private Windows.Foundation.TypedEventHandler<
            Microsoft.UI.Dispatching.DispatcherQueueTimer, object>? _startupCursorTick;
        // SetClassLongPtr 返回的旧窗口类光标：关闭时恢复，避免把进程级光标永久改成箭头。
        private IntPtr _previousClassCursor;
        private bool _classCursorChanged;
        // AppWindow.Changed 的命名处理器：匿名订阅无法退订，会通过闭包持有整个窗口。
        private Windows.Foundation.TypedEventHandler<AppWindow, AppWindowChangedEventArgs>?
            _appWindowChangedHandler;

        /// <summary>窗口是否已关闭（App 据此重建窗口，而不是复用失效实例）。</summary>
        public bool IsClosed { get; private set; }

        // 最小窗口尺寸：WinUI 没有直接 API，尺寸稳定后把窗口拉回来。
        // 760×520 是阅读页两栏布局 + 设置卡片（350 宽）仍可用的下限。
        private const int MinWindowWidth = 760;
        private const int MinWindowHeight = 520;

        private void ApplyMinWindowSize()
        {
            var size = AppWindow.Size;
            int w = Math.Max(size.Width, MinWindowWidth);
            int h = Math.Max(size.Height, MinWindowHeight);
            if (w != size.Width || h != size.Height)
                AppWindow.Resize(new Windows.Graphics.SizeInt32(w, h));
        }

        private void RescanTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            if (IsClosed) return;
            ApplyMinWindowSize();
            // 尺寸已稳定：此时再提交一次拖拽区，位置才是最终值
            UpdateTitleBarDragRegions();
        }

        private void DeferredChromeTimer_Tick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
        {
            sender.Stop();
            if (IsClosed) return;
            InitTitleButtonHoverShadow();
            SetWindowIconFromAsset();
        }

        /// <summary>首次导航到书库：幂等，构造阶段直接调用，Loaded 事件只作兜底。</summary>
        private void NavigateLibraryOnStartup()
        {
            if (RootFrame.Content is LibraryPage) return;
            try
            {
                RootFrame.Navigate(typeof(LibraryPage), null,
                    new SuppressNavigationTransitionInfo());
                RootFrame.BackStack.Clear();
                App.Trace("MainWindow first LibraryPage Navigate (content-ready entrance) done");
                _libraryReadyTcs.TrySetResult();
            }
            catch (Exception ex)
            {
                // 构造阶段 Frame 尚未就绪时不致命：RootFrame.Loaded 会再试一次。
                App.Trace($"MainWindow first LibraryPage Navigate failed: {ex.Message}");
            }
        }

        private const int GclpHcursor = -12;

        [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "SetClassLongPtrW")]
        private static extern IntPtr SetClassLongPtr(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr LoadCursor(IntPtr hInstance, IntPtr lpCursorName);

        /// <summary>
        /// 窗口出现后的最初约 0.5–1 秒，XAML 输入站点尚未接管光标，
        /// DefWindowProc 会用 IDC_APPSTARTING（箭头+转圈）兜底：此时鼠标移到
        /// 窗口上或右键，光标就会转圈。把窗口类光标显式设为标准箭头，
        /// 让这段空窗期显示箭头而不是启动光标。
        /// </summary>
        private void SetStartupCursorFallback()
        {
            try
            {
                var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                _previousClassCursor = SetClassLongPtr(hwnd, GclpHcursor,
                    LoadCursor(IntPtr.Zero, (IntPtr)32512));
                _classCursorChanged = true;
            }
            catch (Exception ex)
            {
                App.Trace($"startup cursor fallback failed: {ex.Message}");
            }
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern IntPtr SetCursor(IntPtr hCursor);

        /// <summary>
        /// 窗口出现后的最初约 1.5 秒，XAML 输入站点尚未完全接管光标，系统会用
        /// IDC_APPSTARTING（箭头+转圈）兜底。这里在启动窗口期内每帧把光标设为
        /// 标准箭头，覆盖系统启动光标；窗口期结束后自动停止，不影响后续交互光标。
        /// </summary>
        private void SuppressStartupBusyCursor()
        {
            _startupCursorTimer = DispatcherQueue.CreateTimer();
            _startupCursorTimer.Interval = TimeSpan.FromMilliseconds(16);
            _startupCursorTimer.IsRepeating = true;
            long start = Environment.TickCount64;
            var arrow = LoadCursor(IntPtr.Zero, (IntPtr)32512);
            _startupCursorTick = (t, _) =>
            {
                if (Environment.TickCount64 - start > 1500)
                {
                    t.Stop();
                    return;
                }
                SetCursor(arrow);
            };
            _startupCursorTimer.Tick += _startupCursorTick;
            _startupCursorTimer.Start();
        }

        public MainWindow()
        {
            App.Trace("MainWindow.ctor begin");
            InitializeComponent();
            RootFrame.Navigated += (_, _) => NavigationGeneration++;
            App.Trace("MainWindow InitializeComponent done");

            // 主题必须在 XAML 树刚建好时立刻应用。
            // InitializeComponent 已经按「系统主题」解析过一遍 ThemeResource，若拖到
            // 构造函数末尾（原实现）再设 RequestedTheme，窗口会先以错误明暗合成首帧：
            // 冷启动表现为「白屏 → 搜索框变深 → 书架页变深」三段割裂。
            var initialTheme = ReaderSettings.Current.ThemeIndex == 1
                ? ElementTheme.Dark : ElementTheme.Light;
            if (Content is FrameworkElement themeRoot)
            {
                themeRoot.RequestedTheme = initialTheme;
                // 实际明暗确定后再同步标题栏按钮配色与背景；
                // 跟随系统模式下系统换肤会触发 ActualThemeChanged，这里一并联动
                themeRoot.ActualThemeChanged += (_, _) =>
                {
                    ApplyMica(ReaderSettings.Current.UseMica);
                    ApplyTitleBarTheme(themeRoot.ActualTheme);
                };
            }
            // 首帧兜底：先铺一层与主题一致的不透明底色，杜绝窗口默认底色（白色）
            // 在内容就绪前透出；ApplyMica 随后按设置保留纯色或改为云母材质。
            RootGrid.Background = new SolidColorBrush(initialTheme == ElementTheme.Dark
                ? Color.FromArgb(0xFF, 0x20, 0x20, 0x20)
                : Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3));
            ApplyMica(ReaderSettings.Current.UseMica, initialTheme);

            // 必须先把内容扩展到标题栏，才能设置 PreferredHeightOption；
            // 反序会抛 COMException 0x8007139F（组或资源的状态不正确）导致启动崩溃。
            ExtendsContentIntoTitleBar = true;
            // 标题栏按钮配色必须在上面的 ExtendsContentIntoTitleBar 之后设置，
            // 否则会被扩展标题栏的初始化重置掉。
            ApplyTitleBarTheme(initialTheme);
            // 不用 SetTitleBar：它会把整个元素划为非客户区，内部控件（搜索框/按钮）无法交互。
            // 拖拽区由 UpdateTitleBarChrome 用 SetDragRectangles 显式划分：
            // 标题文字+中部空白可拖拽，右侧命令区（搜索/备份等）保持可交互
            AppWindow.Resize(new Windows.Graphics.SizeInt32(1200, 800));

            // 标题栏 1.5 倍高：系统按钮行同步加高（Tall=48px），与自绘行高一致。
            if (AppWindowTitleBar.IsCustomizationSupported())
                AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;

            // 标题栏 chrome（命令区让位 + 拖拽区划分）随窗口尺寸变化重算
            RootGrid.Loaded += (_, _) => UpdateTitleBarChrome();

            RootGrid.SizeChanged += (_, _) =>
            {
                // 拖动窗口时本事件每帧触发：这里只做廉价部分（边距 / 响应式显隐）；
                // 拖拽区划分要多次 TransformToVisual 并调用 DWM SetDragRectangles，
                // 交给下面的防抖定时器在尺寸稳定后统一提交
                UpdateTitleBarChrome(deferDragRegions: true);
                // 尺寸稳定后：先兜住最小窗口尺寸，再（仅书库页）按新尺寸重建分页缓存。
                // 拖动窗口时 SizeChanged 每帧触发，原先每次都要 ToArray 全库书单并新建
                // CTS；几百本书的库足以把 UI 线程拖出可见卡顿。
                if (_rescanTimer == null)
                {
                    _rescanTimer = DispatcherQueue.CreateTimer();
                    _rescanTimer.Interval = TimeSpan.FromMilliseconds(350);
                    _rescanTimer.IsRepeating = false;
                    // 用命名方法而不是匿名 lambda：关闭窗口时必须能退订，
                    // 否则 DispatcherQueue 持有计时器、闭包又持有本窗口，整棵树收不掉。
                    _rescanTimer.Tick += RescanTimer_Tick;
                }
                _rescanTimer.Stop();
                _rescanTimer.Start();
            };
            TitleCommands.SizeChanged += (_, _) => UpdateTitleBarChrome();
            TitleSearchBox.SizeChanged += (_, _) => UpdateTitleBarChrome();

            // 命令按钮悬浮投影与窗口 HICON 都不参与首帧渲染/冷启动动画：
            // 延后到冷启动动画结束后再执行，既不占关键路径，也不会在淡入/上滑
            // 过程中插入 UI 工作造成掉帧。
            _deferredChromeTimer = DispatcherQueue.CreateTimer();
            _deferredChromeTimer.Interval = TimeSpan.FromMilliseconds(600);
            _deferredChromeTimer.IsRepeating = false;
            _deferredChromeTimer.Tick += DeferredChromeTimer_Tick;
            _deferredChromeTimer.Start();

            // 默认最大化启动：必须在 App 首次 Activate 之前设置原生窗口状态，
            // 窗口第一次出现即为最大化，不经过“普通尺寸→最大化”的可见跳变。
            // 1200×800 的 Resize 仍保留：用户点“还原”后回到该默认尺寸。
            if (AppWindow.Presenter is OverlappedPresenter overlapped)
                overlapped.Maximize();

            App.MainWindowInstance = this;
            Closed += (_, _) =>
            {
                // 首屏尚未就绪就关窗时，解除 App 层文件激活对 LibraryReady 的等待。
                CancelLibraryReadyWait();
                // 关窗不触发 OnNavigatedFrom：先让阅读页提交最后一次真正显示的位置，
                // 并把最新页锚点同步进 sidecar。否则 FlushBeforeExit 只写 library.json，
                // 重开时 LoadReadingAnchors 会用较旧的 sidecar 覆盖锚点并回退到较早页。
                if (RootFrame?.Content is Views.ReaderPage closingReaderForSave)
                {
                    // 笔记卡片的未保存正文必须先落到 _book.Notes：下面的
                    // FlushBeforeExit 是同步写盘，之后再提交就赶不上了。
                    try { closingReaderForSave.CommitPendingNoteDraftForClose(); }
                    catch (Exception ex) { App.Trace($"reader note draft on close failed: {ex.Message}"); }
                    try { closingReaderForSave.FlushProgressForWindowClose(); }
                    catch (Exception ex) { App.Trace($"reader save on close failed: {ex.Message}"); }
                }
                // 退出前同步冲刷：进度走 600ms 防抖，
                // 旧实现没有任何退出保存点——翻一页后立刻关窗，这次进度就丢了。
                // 此处仍在 UI 线程，快照与写盘都是安全时机。
                try { LibraryService.FlushBeforeExit(); }
                catch (Exception ex) { App.Trace($"FlushBeforeExit on close failed: {ex.Message}"); }
                // 内嵌字体按内容哈希落盘，进程退出统一清理，避免长期使用无界增长。
                try { FontFamilyCache.CleanupOnExit(); }
                catch (Exception ex) { App.Trace($"FontFamilyCache cleanup failed: {ex.Message}"); }
                // DispatcherQueue 持有计时器、Tick 委托又指向本窗口：不 Stop/退订，
                // 关闭后整棵窗口可视树仍被根引用，反复重建窗口会逐份叠加。
                if (_rescanTimer != null)
                {
                    _rescanTimer.Stop();
                    _rescanTimer.Tick -= RescanTimer_Tick;
                    _rescanTimer = null;
                }
                if (_deferredChromeTimer != null)
                {
                    _deferredChromeTimer.Stop();
                    _deferredChromeTimer.Tick -= DeferredChromeTimer_Tick;
                    _deferredChromeTimer = null;
                }
                if (_startupCursorTimer != null)
                {
                    _startupCursorTimer.Stop();
                    if (_startupCursorTick != null)
                        _startupCursorTimer.Tick -= _startupCursorTick;
                    _startupCursorTimer = null;
                    _startupCursorTick = null;
                }
                if (_appWindowChangedHandler != null)
                {
                    try { AppWindow.Changed -= _appWindowChangedHandler; }
                    catch (Exception ex) { App.Trace($"AppWindow.Changed unsubscribe failed: {ex.Message}"); }
                    _appWindowChangedHandler = null;
                }
                // 恢复窗口类光标，避免启动期把进程级光标永久改成箭头。
                // 旧值可能本来就是 0（类没有光标），不能用“非零”判断是否需要恢复。
                if (_classCursorChanged)
                {
                    try
                    {
                        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
                        SetClassLongPtr(hwnd, GclpHcursor, _previousClassCursor);
                    }
                    catch (Exception ex) { App.Trace($"restore class cursor failed: {ex.Message}"); }
                    _classCursorChanged = false;
                }
                // 关窗不触发导航：阅读页会继续挂在 App.SystemThemeChanged / BookLinkRouter
                // 两个进程级引用上，整页可视树（含 zip 句柄与位图缓存）无法回收，
                // 反复「开书→关窗→再开」会逐份叠加。这里补一次退订。
                if (RootFrame?.Content is Views.ReaderPage closingReader)
                {
                    try { closingReader.DetachStaticHandlers(); }
                    catch (Exception ex) { App.Trace($"reader detach on close failed: {ex.Message}"); }
                }
                // 书库页同样不会收到 OnNavigatedFrom：补一次标题栏事件退订，
                // 否则关闭后标题栏按钮仍持有书库页与整棵书架可视树。
                if (RootFrame?.Content is Views.LibraryPage closingLibrary)
                {
                    try { closingLibrary.DetachOnWindowClose(); }
                    catch (Exception ex) { App.Trace($"library detach on close failed: {ex.Message}"); }
                }
                // 标题栏动画全部是 FillBehavior.HoldEnd：不停掉的话故事板会一直
                // 持有目标元素（进而持有整棵可视树），窗口关闭后这些引用不会自然断开。
                // 退场等待中的 TCS 也要主动完成，避免 NavigateBackAsync 永久挂起。
                StopTitleBarStoryboardsOnClose();
                // 窗口销毁后全局引用必须置空：后续文件激活若继续用它取 hwnd，
                // 会操作已失效窗口（缓存的句柄甚至可能已被系统复用）
                App.MainWindowInstance = null;
                IsClosed = true;
                App.NotifyMainWindowClosed(this);
            };

            // 主题已在 InitializeComponent 之后立刻应用（见构造函数开头），
            // 这里不再重复设置，避免二次触发 ActualThemeChanged 造成可见闪烁。

            // 窄窗口下标题栏按钮会折叠成纯 FontIcon：屏幕阅读器必须仍有名字。
            // 统一取 ToolTip 作为可访问名称，避免 XAML 里逐按钮维护两份文案而漏项。
            foreach (var button in new[]
                     {
                         TitleReaderBackButton, TitleBackupButton, TitleAddButton,
                         TitleRefreshButton, TitleReaderBookmarkButton,
                         TitleReaderSettingsButton, TitleReaderTocButton
                     })
            {
                if (ToolTipService.GetToolTip(button) is string tip && tip.Length > 0)
                    Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(button, tip);
            }

            // 背景材质已在构造函数开头应用（与主题同一时刻），此处不再重复。
            // 标题栏整条（含分隔线）先透明，冷启动时与书库页一起淡入。
            AppTitleBar.Opacity = 0;

            // 首屏不播页面转场：此时骨架还是空的，原生 Entrance 会播在空书架上，
            // 用户只看到封面占位块闪一下。改由 LibraryPage 在元数据与首屏封面
            // 解码完成后，由 GridView 的原生 EntranceThemeTransition 播入场。
            // 不再等 RootFrame.Loaded（实测那会白等一百多毫秒）：构造结束前直接导航，
            // Loaded 里只留兜底，正常启动不会重复执行。
            NavigateLibraryOnStartup();
            RootFrame.Loaded += (_, _) =>
            {
                if (RootFrame.Content is LibraryPage) return;
                NavigateLibraryOnStartup();
            };
            SetStartupCursorFallback();
            SuppressStartupBusyCursor();
            App.Trace("MainWindow.ctor end");

            // 最大化↔还原 / 移动 / 尺寸变化后，客户区出血边框（最大化时每边约 8px）
            // 会改变：延后到 UI 线程通知布局方重新计算贴边安全间距
            _appWindowChangedHandler = (_, args) =>
            {
                // 尺寸变化 / 最大化还原时出血边框同样会变，也要重算贴边间距
                if (!args.DidPositionChange && !args.DidSizeChange &&
                    !args.DidPresenterChange) return;
                DispatcherQueue.TryEnqueue(() =>
                {
                    // 单纯移动窗口（每帧触发）不改变窗口内的相对坐标，拖拽区无需重算：
                    // 只立即更新命令宿主让位 / 响应式显隐，省掉每帧的
                    // TransformToVisual + SetDragRectangles。
                    // 尺寸变化、最大化还原、跨显示器缩放仍走完整重算，行为完全不变。
                    if (args.DidPositionChange &&
                        !args.DidSizeChange && !args.DidPresenterChange)
                        UpdateTitleBarChrome(deferDragRegions: true);
                    else
                        UpdateTitleBarChrome();
                    VisibleFrameChanged?.Invoke();
                });
            };
            AppWindow.Changed += _appWindowChangedHandler;
        }

        /// <summary>
        /// 窗口可见边框相对客户区发生变化（最大化、还原、跨显示器移动等）后触发。
        /// </summary>
        public event Action? VisibleFrameChanged;

        /// <summary>
        /// 客户区右边缘相对显示器“可见工作区”向右出血的宽度（DIP）。
        /// Windows 最大化窗口时 AppWindow 报告的窗口矩形比可见屏幕每边多出约一个
        /// resize 边框（物理像素，常见 8px），贴客户区右缘布局的元素会被裁到屏幕外；
        /// </summary>
        public double RightOverscanInDips
        {
            get
            {
                try
                {
                    var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest);
                    var work = area.WorkArea;
                    int windowRight = AppWindow.Position.X + AppWindow.Size.Width;
                    int overscanPhysical = Math.Max(0, windowRight - (work.X + work.Width));
                    double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
                    return overscanPhysical / scale;
                }
                catch
                {
                    return 0;
                }
            }
        }

        /// <summary>
        /// 沉浸模式开关：fullBleed=true 时折叠系统标题栏——最小化/最大化/关闭按钮整行
        /// 消失，客户区与屏幕顶端齐平（阅读器顶栏直接盖到最顶部）；
        /// false 恢复标准标题栏与系统窗口按钮（书库页等场景）。
        /// </summary>
        public void SetFullBleedChrome(bool fullBleed)
        {
            try
            {
                var titleBar = AppWindow.TitleBar;
                // 已经是折叠态：重复请求直接返回。改动 PreferredHeightOption 会让系统重新
                // 计算窗口框架（非客户区），在进入阅读页的关键路径上多做一次毫无意义
                if (fullBleed && EffectiveTitleBarHeight <= 0 &&
                    AppTitleBar.Visibility == Visibility.Collapsed)
                    return;
                if (fullBleed && AppWindowTitleBar.IsCustomizationSupported())
                {
                    titleBar.PreferredHeightOption = TitleBarHeightOption.Collapsed;
                    AppTitleBar.Visibility = Visibility.Collapsed;
                    TitleRow.Height = new GridLength(0);
                    EffectiveTitleBarHeight = 0;
                }
                else
                {
                    if (AppWindowTitleBar.IsCustomizationSupported())
                        titleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
                    AppTitleBar.Visibility = Visibility.Visible;
                    TitleRow.Height = new GridLength(TitleBarHeight);
                    EffectiveTitleBarHeight = TitleBarHeight;
                    RestoreTitleBarOpacity();
                }
                // 行高变化后重算命令宿主让位与拖拽区（折叠时清空拖拽区）
                UpdateTitleBarChrome();
                // 折叠/展开都可能在指针压在按钮上时发生：复位残留的悬浮投影与视觉态
                ResetTitleButtonHoverStates();
            }
            catch (Exception ex)
            {
                App.Trace($"SetFullBleedChrome({fullBleed}) failed: {ex.Message}");
            }
        }


        /// <summary>
        /// 标题栏命令区：搜索框与备份/添加/刷新按钮永久驻留标题栏行（不再跨视觉树搬移——
        /// WinUI 对未连接元素的重挂会抛 E_INVALIDARG）。点击/输入事件由 LibraryPage
        /// 导航进入时挂接、离开时摘除。
        /// </summary>
        public Button LibraryBackupButton => TitleBackupButton;
        public Button LibraryAddButton => TitleAddButton;
        public Button LibraryRefreshButton => TitleRefreshButton;
        /// <summary>刷新按钮内的图标与文字：点击时提供旋转 / 强调色反馈（见 LibraryPage.Refresh_Click）。</summary>
        public FontIcon LibraryRefreshIcon => TitleRefreshIcon;
        public TextBlock LibraryRefreshLabel => TitleRefreshText;
        public AutoSuggestBox LibrarySearchBox => TitleSearchBox;

        /// <summary>
        /// 阅读页标题栏形态：返回书库 / 书签 / 设置 / 目录按钮与书名、章节信息。
        /// ReaderPage 导航进入时切入、离开时恢复书库形态；开启“闲时隐藏顶栏、底栏”
        /// 时标题栏整行折叠，该形态保持就位但不可见，退出该模式后立即可用。
        /// </summary>
        public Button ReaderBackButton => TitleReaderBackButton;
        public Button ReaderBookmarkButton => TitleReaderBookmarkButton;
        public Button ReaderSettingsButton => TitleReaderSettingsButton;
        public Button ReaderTocButton => TitleReaderTocButton;
        public FontIcon ReaderBookmarkIcon => TitleReaderBookmarkIcon;

        /// <summary>把标题栏切到阅读页形态并写入书名；章节名随后由正文状态更新。</summary>
        public void EnterReaderTitleBar(string bookTitle)
        {
            // 若刚从阅读页返回、书库标题栏的淡入还在播，先收尾，避免带着未完成的动画切换
            ResetLibraryTitleBarEntrance();
            // 书库标题栏的离场淡出此时应已播完；复位临时态后立即切形态，
            // 同一帧内完成，淡出的元素不会在切换前闪回。
            ResetLibraryTitleBarExit();
            _readerTitleBarActive = true;
            TitleReaderBookText.Text = bookTitle ?? "";
            TitleReaderChapterText.Text = "";
            // 形态切换会显隐两组按钮：复位被隐藏按钮沿袭下来的悬浮投影/视觉态
            ResetTitleButtonHoverStates();
            UpdateTitleBarChrome();
            PrepareReaderTitleBarEntrance();
        }

        /// <summary>
        /// 阅读页首屏内容就绪、书页开始上滑入场时调用：
        /// 窗口标题栏内容只做上滑，透明度直接置于终态，不再淡入。
        /// 自动隐藏模式下系统标题栏已折叠，此处直接复位为终态。
        /// </summary>
        public void PlayReaderTitleBarEntrance()
        {
            if (!_readerTitleBarEntrancePending || _readerTitleBarEntranceItems is not { } items)
                return;
            _readerTitleBarEntrancePending = false;

            if (EffectiveTitleBarHeight <= 0 || AppTitleBar.Visibility == Visibility.Collapsed)
            {
                ResetReaderTitleBarEntrance();
                return;
            }

            foreach (var element in items)
            {
                element.IsHitTestVisible = true;
                element.Opacity = 1; // 无淡入：透明度直接置终态，只保留上滑
            }

            // 位移 + 透明度全部由合成器驱动（220ms 与曲线不变，仅换执行线程）。
            var anim = TitleBarAnimation.Create(
                DispatcherQueue, items, 1, 1, 10, 0, 220);
            if (anim == null)
            {
                SnapTitleBarContent(items, 0, 1);
                return;
            }
            // 播完即释放：合成批次与视觉引用都由句柄自己收敛，字段只剩“还持有谁”。
            anim.Settle = () =>
            {
                if (!ReferenceEquals(_readerTitleBarEntranceAnim, anim)) return;
                _readerTitleBarEntranceAnim = null;
                foreach (var element in items) element.Opacity = 1;
            };
            _readerTitleBarEntranceAnim = anim;
        }

        /// <summary>
        /// 返回书库时调用：标题栏内容向下淡出（180ms），书库整页的放大入场
        /// 由 WinUI 原生 DrillIn 页面转场播放；自动隐藏模式下标题栏已折叠，直接返回完成。
        /// </summary>
        public async Task FadeOutReaderTitleBarAsync()
        {
            if (!_readerTitleBarActive || EffectiveTitleBarHeight <= 0 ||
                AppTitleBar.Visibility != Visibility.Visible)
                return;

            // 入场可能尚未播完：先停掉并回到完全可见的基础态，再从该态向下淡出
            ResetReaderTitleBarEntrance();

            var items = new FrameworkElement[]
            {
                TitleReaderBackHost, TitleReaderInfoPanel, TitleReaderCommands
            };
            foreach (var element in items)
            {
                element.Opacity = 1;
                // 退场期间屏蔽标题栏按钮，避免淡出途中被再次点击
                element.IsHitTestVisible = false;
            }
            SnapTitleBarContent(items, 0, 1);

            try
            {
                var tcs = new TaskCompletionSource();
                _readerTitleBarExitTcs = tcs;
                // 180ms / 1→0 / 0→10，与原故事板完全相同
                var anim = TitleBarAnimation.Create(DispatcherQueue, items, 1, 0, 0, 10, 180);
                if (anim == null)
                {
                    foreach (var element in items) element.IsHitTestVisible = true;
                    if (ReferenceEquals(_readerTitleBarExitTcs, tcs))
                        _readerTitleBarExitTcs = null;
                    tcs.TrySetResult();
                    return;
                }
                _readerTitleBarExitAnim = anim;
                anim.Settle = () =>
                {
                    if (ReferenceEquals(_readerTitleBarExitTcs, tcs))
                        _readerTitleBarExitTcs = null;
                    tcs.TrySetResult();
                };
                // 后台时合成器不再推进动画，Completed 可能永不触发；超时后
                // 恢复标题栏按钮命中并照常返回，避免状态永久卡住。
                if (await Task.WhenAny(tcs.Task, Task.Delay(600)) != tcs.Task)
                    foreach (var element in items) element.IsHitTestVisible = true;
            }
            catch (Exception ex)
            {
                App.Trace($"FadeOutReaderTitleBarAsync failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 进入阅读页时书库标题栏内容淡出，与书库页内容并行播放；
        /// 自动隐藏模式下标题栏马上要折叠，跳过动画。返回书架时的淡入仍由
        /// ExitReaderTitleBar 负责，两条路径互不干扰。
        /// </summary>
        public async Task PlayLibraryTitleBarExitAsync()
        {
            if (_readerTitleBarActive || EffectiveTitleBarHeight <= 0 ||
                AppTitleBar.Visibility != Visibility.Visible)
                return;

            ResetLibraryTitleBarEntrance();
            ResetLibraryTitleBarExit();

            var items = new FrameworkElement[] { TitleAppName, TitleSearchBox, TitleCommands };
            foreach (var element in items)
            {
                element.Opacity = 1;
                // 淡出期间不再接受点击，避免用户点到正在消失的书库按钮
                element.IsHitTestVisible = false;
            }
            SnapTitleBarContent(items, 0, 1);

            try
            {
                var tcs = new TaskCompletionSource();
                _libraryTitleBarExitTcs = tcs;
                // 10ms 硬切：实测确定的时长，此处只换执行线程，时长与曲线不变
                var anim = TitleBarAnimation.Create(DispatcherQueue, items, 1, 0, 0, 0, 10);
                if (anim == null)
                {
                    if (ReferenceEquals(_libraryTitleBarExitTcs, tcs))
                        _libraryTitleBarExitTcs = null;
                    tcs.TrySetResult();
                    return;
                }
                _libraryTitleBarExitAnim = anim;
                anim.Settle = () =>
                {
                    if (ReferenceEquals(_libraryTitleBarExitTcs, tcs))
                        _libraryTitleBarExitTcs = null;
                    tcs.TrySetResult();
                };
                // 后台时合成器不再推进动画，Completed 可能永不触发；
                // 超时后照常导航，状态由 ResetLibraryTitleBarExit 收尾。
                await Task.WhenAny(tcs.Task, Task.Delay(600));
            }
            catch (Exception ex)
            {
                App.Trace($"PlayLibraryTitleBarExitAsync failed: {ex.Message}");
            }
        }

        /// <summary>复位书库标题栏离场状态：切入阅读页 / 导航失败时调用。</summary>
        internal void CancelLibraryTitleBarExit() => ResetLibraryTitleBarExit();

        /// <summary>停止淡出并把书库标题栏内容恢复到可见基线，可重复调用。</summary>
        private void ResetLibraryTitleBarExit()
        {
            try { _libraryTitleBarExitAnim?.Stop(); }
            catch { }
            _libraryTitleBarExitAnim = null;
            var pending = _libraryTitleBarExitTcs;
            _libraryTitleBarExitTcs = null;
            pending?.TrySetResult();

            var items = new FrameworkElement[] { TitleAppName, TitleSearchBox, TitleCommands };
            SnapTitleBarContent(items, 0, 1);
            foreach (var element in items) element.IsHitTestVisible = true;
        }

        /// <summary>
        /// 把标题栏元素的「合成位移 + 透明度」直接落到指定状态（不播动画）。
        /// 位移走 <c>Visual.Translation</c>：WinUI 没有对应的 XAML 属性，也让这些元素
        /// 彻底摆脱 RenderTransform，不再与命令按钮上的 ScaleTransition 冲突
        ///（WinUI 禁止同一元素同时使用 ScaleTransition 与 RenderTransform）。
        /// </summary>
        private static void SnapTitleBarContent(
            FrameworkElement[] elements, float offsetY, float opacity)
        {
            foreach (var element in elements)
            {
                try
                {
                    // "Translation" 不是 Visual 的默认可动画属性：必须先显式开启，
                    // 否则 StartAnimation / Properties 写入都不产生任何位移
                    ElementCompositionPreview.SetIsTranslationEnabled(element, true);
                    var visual = ElementCompositionPreview.GetElementVisual(element);
                    // 先写基值再停动画：两条语句同帧执行，中间不绘制，不会闪回旧值
                    visual.Properties.InsertVector3("Translation", new Vector3(0f, offsetY, 0f));
                    visual.StopAnimation("Translation");
                    element.Opacity = opacity;
                    visual.Opacity = opacity;
                    visual.StopAnimation("Opacity");
                }
                catch (Exception ex)
                {
                    App.Trace($"title bar snap failed: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// 标题栏内容的「透明度 + 垂直位移」合成动画句柄。
        ///
        /// 原实现是 Storyboard + <c>(UIElement.RenderTransform).(TranslateTransform.Y)</c>
        /// 的 DoubleAnimation，并显式设了 <c>EnableDependentAnimation = true</c>：
        /// RenderTransform 不是独立动画属性，逐帧插值会被压回 UI 线程。进入阅读页时
        /// 整章 XAML 物化正好在进行，这类动画必然掉帧 —— 与 LibraryPage.FadeToast
        /// 当初改掉的是同一个根因（那里的注释写明「原实现强制回 UI 线程逐帧」）。
        /// 这里改为 <c>Visual.Translation</c> / <c>Visual.Opacity</c> 的关键帧动画，
        /// 在合成线程播放。
        ///
        /// 时长、起止值、曲线形状与原 Storyboard 逐项一致。原缓动是
        /// <c>CubicEase { EasingMode = EaseOut }</c>。按微软文档，CubicEase 的定义是
        /// <b>f(t) = t³</b>（不是三次贝塞尔），因此
        /// <c>EaseOut(t) = 1 - (1 - t)³</c>。把它写成三次贝塞尔：取 x 方向控制点
        /// 1/3、2/3 时 x(s) = s，y(s) 展开正好是 3s - 3s² + s³ = 1 - (1 - s)³，
        /// 即 (1/3, 1) / (2/3, 1) 与 CubicEase{EaseOut} 逐点等价，是精确换算而非拟合。
        /// </summary>
        private sealed class TitleBarAnimation
        {
            private readonly DispatcherQueue _queue;
            private readonly (FrameworkElement Element, Visual Visual,
                              float Opacity, float OffsetY)[] _targets;
            private CompositionScopedBatch? _batch;
            private bool _stopped;

            /// <summary>动画播完（或复位/超时）后在 UI 线程调用一次，供调用方清理状态。</summary>
            public Action? Settle;

            private TitleBarAnimation(DispatcherQueue queue,
                (FrameworkElement, Visual, float, float)[] targets,
                CompositionScopedBatch? batch)
            {
                _queue = queue;
                _targets = targets;
                _batch = batch;
            }

            public static TitleBarAnimation? Create(
                DispatcherQueue queue, FrameworkElement[] elements,
                double fromOpacity, double toOpacity,
                double fromY, double toY, double durationMs)
            {
                if (elements.Length == 0) return null;

                Compositor compositor;
                try
                {
                    // 同 SnapTitleBarContent：Translation 属性需先显式开启才可动画
                    ElementCompositionPreview.SetIsTranslationEnabled(elements[0], true);
                    compositor = ElementCompositionPreview.GetElementVisual(elements[0]).Compositor;
                }
                catch (Exception ex)
                {
                    // 极端情况（元素尚未进可视树）拿不到合成器：返回 null，
                    // 由调用方 Snap 到终态，不做动画
                    App.Trace($"title bar composition unavailable: {ex.Message}");
                    return null;
                }

                var ease = compositor.CreateCubicBezierEasingFunction(
                    new Vector2(1f / 3f, 1f), new Vector2(2f / 3f, 1f));
                var duration = TimeSpan.FromMilliseconds(durationMs);
                bool fading = Math.Abs(toOpacity - fromOpacity) > 0.001;

                var targets = new (FrameworkElement, Visual, float, float)[elements.Length];
                var batch = compositor.CreateScopedBatch(CompositionBatchTypes.Animation);

                for (int i = 0; i < elements.Length; i++)
                {
                    var element = elements[i];
                    ElementCompositionPreview.SetIsTranslationEnabled(element, true);
                    var visual = ElementCompositionPreview.GetElementVisual(element);
                    // 起跑前把基值写成初态并停掉上一轮动画：第 0 帧显式取 fromY，
                    // 快速打断（入场未播完就退场）时不会从残留的中间值跳变。
                    visual.Properties.InsertVector3(
                        "Translation", new Vector3(0f, (float)fromY, 0f));
                    visual.StopAnimation("Translation");
                    visual.Opacity = (float)fromOpacity;
                    visual.StopAnimation("Opacity");

                    var slide = compositor.CreateVector3KeyFrameAnimation();
                    slide.Target = "Translation";
                    slide.Duration = duration;
                    slide.InsertKeyFrame(1f, new Vector3(0f, (float)toY, 0f), ease);
                    visual.StartAnimation("Translation", slide);
                    slide.Dispose();

                    // 起止透明度相同（阅读页标题栏入场 1→1）时只播位移，不产生淡入
                    if (fading)
                    {
                        var fade = compositor.CreateScalarKeyFrameAnimation();
                        fade.Target = "Opacity";
                        fade.Duration = duration;
                        fade.InsertKeyFrame(0f, (float)fromOpacity);
                        fade.InsertKeyFrame(1f, (float)toOpacity, ease);
                        visual.StartAnimation("Opacity", fade);
                        fade.Dispose();
                    }

                    targets[i] = (element, visual, (float)toOpacity, (float)toY);
                }
                ease.Dispose();

                var anim = new TitleBarAnimation(queue, targets, batch);
                batch.Completed += anim.OnBatchCompleted;
                batch.End();
                return anim;
            }

            private void OnBatchCompleted(object? sender, CompositionBatchCompletedEventArgs args)
            {
                // 合成线程回调：控件与字段都必须在 UI 线程处理
                if (!_queue.TryEnqueue(() =>
                    {
                        var settle = Settle;
                        Stop();
                        settle?.Invoke();
                    }))
                {
                    // 队列已关（关窗）：委托不会执行，必须在这里释放批次，
                    // 否则 Completed 委托会一直持有本对象
                    ReleaseBatch();
                }
            }

            /// <summary>停止动画并把位移 / 透明度收敛到本次动画的终值。</summary>
            public void Stop()
            {
                if (_stopped) return;
                _stopped = true;
                Settle = null;

                foreach (var (element, visual, opacity, offsetY) in _targets)
                {
                    try
                    {
                        // 先写基值再停动画：两条语句同帧执行，中间不绘制，不会闪回旧值
                        visual.Properties.InsertVector3(
                            "Translation", new Vector3(0f, offsetY, 0f));
                        visual.StopAnimation("Translation");
                        element.Opacity = opacity;
                        visual.Opacity = opacity;
                        visual.StopAnimation("Opacity");
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"title bar animation settle failed: {ex.Message}");
                    }
                }
                ReleaseBatch();
            }

            private void ReleaseBatch()
            {
                var batch = _batch;
                _batch = null;
                if (batch == null) return;
                try
                {
                    batch.Completed -= OnBatchCompleted;
                    batch.Dispose();
                }
                catch { }
            }
        }

        /// <summary>进入阅读页时把标题栏内容置于入场初态（仅普通模式；自动隐藏模式整行已折叠）。</summary>
        private void PrepareReaderTitleBarEntrance()
        {
            ResetReaderTitleBarEntrance();

            if (EffectiveTitleBarHeight <= 0 || AppTitleBar.Visibility == Visibility.Collapsed)
                return;

            var items = new FrameworkElement[]
            {
                TitleReaderBackHost, TitleReaderInfoPanel, TitleReaderCommands
            };
            // 初态用合成位移表达（不再设 RenderTransform）：元素保持“透明 + 下移 10”，
            // 等首屏就绪后从该位置滑入，不会先闪一帧终态。
            foreach (var element in items)
            {
                element.IsHitTestVisible = false;
            }
            SnapTitleBarContent(items, 10, 0);
            _readerTitleBarEntranceItems = items;
            _readerTitleBarEntrancePending = true;
        }

        /// <summary>复位阅读页标题栏内容的入场/退场临时状态（离开阅读页 / 布局模式变化时）。</summary>
        private void ResetReaderTitleBarEntrance()
        {
            try
            {
                _readerTitleBarEntranceAnim?.Stop();
            }
            catch { }
            _readerTitleBarEntranceAnim = null;

            // 退场动画可能仍在等待完成（例如外部导航打断返回转场）：
            // 停止后主动完成等待任务，避免 NavigateBackAsync 永久挂起
            var pendingExit = _readerTitleBarExitTcs;
            _readerTitleBarExitTcs = null;
            try
            {
                _readerTitleBarExitAnim?.Stop();
            }
            catch { }
            _readerTitleBarExitAnim = null;
            pendingExit?.TrySetResult();

            if (_readerTitleBarEntranceItems is { } items)
            {
                SnapTitleBarContent(items, 0, 1);
                foreach (var element in items) element.IsHitTestVisible = true;
            }
            _readerTitleBarEntranceItems = null;
            _readerTitleBarEntrancePending = false;
        }

        /// <summary>关窗时停掉全部标题栏动画并完成等待任务：
        /// 合成动画会一直持有目标元素，窗口关闭后这些引用不会自然断开。</summary>
        private void StopTitleBarStoryboardsOnClose()
        {
            TitleBarAnimation?[] anims =
            {
                _readerTitleBarEntranceAnim, _readerTitleBarExitAnim,
                _libraryTitleBarEntranceAnim, _libraryTitleBarExitAnim
            };
            foreach (var anim in anims)
            {
                if (anim == null) continue;
                try { anim.Stop(); }
                catch (Exception ex) { App.Trace($"title bar animation stop on close failed: {ex.Message}"); }
            }
            _readerTitleBarEntranceAnim = null;
            _readerTitleBarExitAnim = null;
            _libraryTitleBarEntranceAnim = null;
            _libraryTitleBarExitAnim = null;
            _readerTitleBarEntranceItems = null;
            _readerTitleBarEntrancePending = false;

            try { _libraryTitleBarColdStartFadeStoryboard?.Stop(); }
            catch { }
            _libraryTitleBarColdStartFadeStoryboard = null;

            var pendingReaderExit = _readerTitleBarExitTcs;
            _readerTitleBarExitTcs = null;
            pendingReaderExit?.TrySetResult();
            var pendingLibraryExit = _libraryTitleBarExitTcs;
            _libraryTitleBarExitTcs = null;
            pendingLibraryExit?.TrySetResult();
        }

        /// <summary>更新标题栏章节名（与阅读区顶栏共用同一份章节判定结果）。</summary>
        public void SetReaderTitleBarChapter(string chapterTitle)
        {
            if (!_readerTitleBarActive) return;
            TitleReaderChapterText.Text = chapterTitle ?? "";
        }

        /// <summary>离开阅读页后恢复书库形态（标题文字 / 搜索框 / 备份·添加·刷新）。</summary>
        public void ExitReaderTitleBar()
        {
            _readerTitleBarActive = false;
            // 返回书库走原有的标题栏入场：先确保冷启动整条淡入不残留
            try { _libraryTitleBarColdStartFadeStoryboard?.Stop(); }
            catch { }
            AppTitleBar.Opacity = 1;
            ResetReaderTitleBarEntrance();
            // 极快返回时 EnterReaderTitleBar 可能还没走到：书库标题栏仍停在离场淡出态，
            // 先复位其透明度与命中，再布置书库入场初态。
            ResetLibraryTitleBarExit();
            // 点“返回书库”时指针常仍压在按钮上，按钮随即被隐藏收不到 PointerExited，
            // 悬浮投影会残留到下次进入阅读页——恢复书库形态前统一复位
            ResetTitleButtonHoverStates();
            // 趁书库标题栏元素仍折叠，先置于入场初态再显示，避免淡入前先闪一帧终态。
            // 返回路径沿用原来的从上方落下（-8 → 0 / 200ms），与冷启动上滑分开。
            PrepareLibraryTitleBarEntrance(LibraryReturnEntranceOffset);
            UpdateTitleBarChrome();
            // 阅读页标题栏已随阅读区淡出，这里让书库标题栏淡入补位；
            // 自动隐藏模式下系统标题栏仍折叠，保持原有恢复流程，不做额外动画
            PlayLibraryTitleBarEntrance(LibraryReturnEntranceOffset, 200);
        }

        /// <summary>
        /// 把书库标题栏内容置于入场初态：窗口首帧前、或从阅读页返回时（元素仍折叠）
        /// 调用。提前置初态，播放时就不用再"先可见、再退回透明"，不会闪一下。
        /// </summary>
        private void PrepareLibraryTitleBarEntrance(double fromY)
        {
            if (EffectiveTitleBarHeight <= 0 || AppTitleBar.Visibility == Visibility.Collapsed)
                return;

            var items = _libraryTitleBarEntranceItems ??= new FrameworkElement[]
            {
                TitleAppName, TitleSearchBox, TitleCommands
            };
            SnapTitleBarContent(items, (float)fromY, 0);
        }

        /// <summary>冷启动异常兜底：中止未播完的整条淡入并恢复可见。
        /// 只处理冷启动故事板，不触碰从阅读页返回的标题栏入场。</summary>
        internal void RestoreLibraryTitleBarAfterColdStartFailure()
        {
            try { _libraryTitleBarColdStartFadeStoryboard?.Stop(); }
            catch { }
            AppTitleBar.Opacity = 1;
        }

        /// <summary>
        /// 冷启动标题栏整条淡入：与书库页根容器淡入同时开始，纯 Opacity 动画，
        /// 不改变任何位移，也不影响从阅读页返回时的标题栏入场。
        /// </summary>
        internal void PlayLibraryTitleBarColdStartFade()
        {
            try { _libraryTitleBarColdStartFadeStoryboard?.Stop(); }
            catch { }
            if (EffectiveTitleBarHeight <= 0 || AppTitleBar.Visibility == Visibility.Collapsed)
            {
                AppTitleBar.Opacity = 1;
                return;
            }

            AppTitleBar.Opacity = 0;
            var fade = new DoubleAnimation
            {
                From = 0,
                To = 1,
                Duration = new Duration(TimeSpan.FromMilliseconds(180)),
                FillBehavior = FillBehavior.HoldEnd,
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
            };
            Storyboard.SetTarget(fade, AppTitleBar);
            Storyboard.SetTargetProperty(fade, "Opacity");
            var storyboard = new Storyboard();
            storyboard.Children.Add(fade);
            _libraryTitleBarColdStartFadeStoryboard = storyboard;
            storyboard.Begin();
        }

        /// <summary>
        /// 书库标题栏内容淡入：仅用于从阅读页返回（冷启动不再播标题栏动画）。
        /// 自动隐藏模式下标题栏整行仍折叠，跳过，由 SetFullBleedChrome(false) 恢复。
        /// </summary>
        private void PlayLibraryTitleBarEntrance(double fromY, int durationMs)
        {
            if (EffectiveTitleBarHeight <= 0 || AppTitleBar.Visibility != Visibility.Visible)
                return;

            // 初态由 PrepareLibraryTitleBarEntrance 提前设好；仅在异常路径补建。
            if (_libraryTitleBarEntranceItems is not { } items)
            {
                PrepareLibraryTitleBarEntrance(fromY);
                if (_libraryTitleBarEntranceItems is not { } prepared) return;
                items = prepared;
            }

            try { _libraryTitleBarEntranceAnim?.Stop(); }
            catch { }
            _libraryTitleBarEntranceAnim = TitleBarAnimation.Create(
                DispatcherQueue, items, 0, 1, fromY, 0, durationMs);
            // 拿不到合成器（元素尚未进树）时直接落到终态，不留半透明残影
            if (_libraryTitleBarEntranceAnim == null)
                SnapTitleBarContent(items, 0, 1);
        }

        /// <summary>复位书库标题栏的淡入临时状态（再次进入阅读页 / 重新播放前）。</summary>
        private void ResetLibraryTitleBarEntrance()
        {
            try
            {
                _libraryTitleBarEntranceAnim?.Stop();
            }
            catch { }
            _libraryTitleBarEntranceAnim = null;

            if (_libraryTitleBarEntranceItems is { } items)
                SnapTitleBarContent(items, 0, 1);
            _libraryTitleBarEntranceItems = null;
        }

        /// <summary>命令按钮共享的 ThemeShadow（一个实例可挂多个投影元素）。</summary>
        private ThemeShadow? _titleButtonShadow;

        /// <summary>标题栏命令按钮集合（书库形态 + 阅读页形态两组）。</summary>
        private Button[] TitleCommandButtons => new[]
        {
            TitleBackupButton, TitleAddButton, TitleRefreshButton,
            TitleReaderBackButton, TitleReaderBookmarkButton,
            TitleReaderSettingsButton, TitleReaderTocButton
        };

        /// <summary>
        /// 复位标题栏命令按钮的悬浮状态（投影 + 视觉状态）。标题栏切换形态、折叠
        /// 行高或淡出时，指针可能正压在按钮上：按钮被隐藏/移出命中区后收不到
        /// PointerExited，悬浮投影会残留到下次显示，表现为“鼠标没有悬浮在按钮上
        /// 但按钮仍是悬浮样式”。统一在这些时机复位。
        /// </summary>
        private void ResetTitleButtonHoverStates()
        {
            foreach (var btn in TitleCommandButtons)
            {
                try
                {
                    btn.Shadow = null;
                    // 按下态会同时改 Scale；只清 Translation 会让切换形态后的
                    // 按钮永久停在 0.94，必须一并复位。
                    btn.Scale = Vector3.One;
                    btn.Translation = Vector3.Zero;
                    if (btn.FocusState == FocusState.Unfocused)
                        VisualStateManager.GoToState(btn, "Normal", false);
                }
                catch { }
            }
        }

        /// <summary>
        /// 备份/添加/刷新按钮悬浮投影：进入时挂 ThemeShadow 并抬升 Z（0,0,12），
        /// 离开时清除。与书封同款投影模式（Translation + ThemeShadow，无需 receivers）。
        /// </summary>
        private void InitTitleButtonHoverShadow()
        {
            foreach (var btn in TitleCommandButtons)
            {
                // 隐式补间：Translation / Scale 赋值后自动补间，按压与悬浮都不会硬跳
                try
                {
                    btn.TranslationTransition = new Vector3Transition
                    {
                        Duration = TimeSpan.FromMilliseconds(120)
                    };
                    btn.ScaleTransition = new Vector3Transition
                    {
                        Duration = TimeSpan.FromMilliseconds(90)
                    };
                }
                catch (Exception ex) { App.Trace($"title btn transition init failed: {ex.Message}"); }

                btn.PointerEntered += (s, _) =>
                {
                    try
                    {
                        var b = (Button)s;
                        _titleButtonShadow ??= new ThemeShadow();
                        b.Shadow = _titleButtonShadow;
                        b.CenterPoint = new Vector3((float)(b.ActualWidth / 2), (float)(b.ActualHeight / 2), 0);
                        b.Scale = Vector3.One;
                        b.Translation = new Vector3(0, 0, 12);
                    }
                    catch (Exception ex) { App.Trace($"title btn shadow enter failed: {ex.Message}"); }
                };
                btn.PointerExited += (s, _) =>
                {
                    try
                    {
                        var b = (Button)s;
                        b.Shadow = null;
                        b.Scale = Vector3.One;
                        b.Translation = Vector3.Zero;
                    }
                    catch { }
                };
                // 按下：缩小并沉到悬浮抬升之下，松手回到悬浮态。
                // Button 内部会把 Pressed/Released 标记为已处理，普通 += 收不到松手，
                // 按下态就会一直挂着（表现为按钮保持缩小），所以用 handledEventsToo。
                btn.AddHandler(UIElement.PointerPressedEvent,
                    new PointerEventHandler((s, _) => SetTitleButtonPressed((Button)s, true)), true);
                btn.AddHandler(UIElement.PointerReleasedEvent,
                    new PointerEventHandler((s, _) => SetTitleButtonPressed((Button)s, false)), true);
                btn.AddHandler(UIElement.PointerCaptureLostEvent,
                    new PointerEventHandler((s, _) => SetTitleButtonPressed((Button)s, false)), true);
            }
        }

        /// <summary>
        /// 标题栏命令按钮的按压反馈：按下缩到 0.94、Z 从 12 沉到 3（有投影时就是
        /// “压下去”的手感），松开回到悬浮抬升态。走 Scale/Translation 的隐式补间，
        /// 不额外建 Storyboard，连点时也不会互相打断。
        /// </summary>
        private static void SetTitleButtonPressed(Button b, bool pressed)
        {
            try
            {
                b.CenterPoint = new Vector3((float)(b.ActualWidth / 2), (float)(b.ActualHeight / 2), 0);
                b.Scale = pressed ? new Vector3(0.94f, 0.94f, 1f) : Vector3.One;
                b.Translation = new Vector3(0, 0, pressed ? 3f : 12f);
            }
            catch { }
        }

        /// <summary>
        /// 标题栏 chrome 布局：命令宿主右边距让出系统按钮区（RightInset 物理px ÷ 缩放）；
        /// 按窗口宽度收纳标题栏元素；拖拽区 = 标题文字+左中部空白 与 搜索框~命令按钮间空隙
        /// 两段，命令区落在拖拽区外可正常交互。沉浸模式（行高 0）时清空拖拽区。
        /// </summary>
        private void UpdateTitleBarChrome(bool deferDragRegions = false)
        {
            try
            {
                // 窗口尚未挂载（XamlRoot 未建立）时跳过，Loaded/SizeChanged 后会再算
                if (!AppWindowTitleBar.IsCustomizationSupported() || RootGrid.XamlRoot is null) return;
                var tb = AppWindow.TitleBar;
                double scale = RootGrid.XamlRoot.RasterizationScale;

                int inset = tb.RightInset; // 系统按钮区宽度（物理像素）
                double rightMargin = inset > 0 ? inset / scale : 140;
                TitleCommands.Margin = new Thickness(0, 0, rightMargin, 0);
                TitleReaderCommands.Margin = new Thickness(0, 0, rightMargin, 0);

                // 窄窗口收纳：按当前标题栏形态（书库/阅读页）收起次要元素，避免任何重叠
                ApplyResponsiveTitleBar(RootGrid.ActualWidth);

                if (deferDragRegions) return; // 拖动窗口期间不逐帧提交拖拽区（见 SizeChanged）
                if (EffectiveTitleBarHeight <= 0)
                {
                    tb.SetDragRectangles(Array.Empty<Windows.Graphics.RectInt32>());
                    return;
                }
                UpdateTitleBarDragRegions();
            }
            catch (Exception ex)
            {
                App.Trace($"UpdateTitleBarChrome failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 提交可拖拽区域。需要多次 TransformToVisual 与一次 DWM 调用，
        /// 属"尺寸稳定后的收尾工作"，拖动窗口时由防抖定时器统一触发，
        /// 不在 SizeChanged 的每一帧里做。
        /// </summary>
        private void UpdateTitleBarDragRegions()
        {
            try
            {
                if (!AppWindowTitleBar.IsCustomizationSupported() || RootGrid.XamlRoot is null) return;
                var tb = AppWindow.TitleBar;
                double scale = RootGrid.XamlRoot.RasterizationScale;
                if (EffectiveTitleBarHeight <= 0)
                {
                    tb.SetDragRectangles(Array.Empty<Windows.Graphics.RectInt32>());
                    return;
                }

                // 拖拽区按形态划分：
                // 书库——标题文字+左中部空白 [0..搜索框左缘)，搜索框与命令按钮之间的空隙
                //        [搜索框右缘..命令区左缘)；
                // 阅读页——返回按钮之后到命令区左缘整段（书名/章节为纯文本，可拖拽）。
                // 搜索框、命令按钮本身落在拖拽区外可正常交互
                var cmdElement = _readerTitleBarActive ? TitleReaderCommands : TitleCommands;
                var cmdPos = cmdElement.TransformToVisual(RootGrid)
                                .TransformPoint(new Windows.Foundation.Point(0, 0));
                int height = (int)Math.Round(EffectiveTitleBarHeight * scale);
                int cmdLeft = Math.Max(0, (int)Math.Round(cmdPos.X * scale));

                var rects = new List<Windows.Graphics.RectInt32>(2);
                if (_readerTitleBarActive)
                {
                    var backPos = TitleReaderBackButton.TransformToVisual(RootGrid)
                                      .TransformPoint(new Windows.Foundation.Point(0, 0));
                    int backRight = Math.Max(0, (int)Math.Round((backPos.X + TitleReaderBackButton.ActualWidth) * scale));
                    if (backRight < cmdLeft)
                        rects.Add(new Windows.Graphics.RectInt32 { X = backRight, Y = 0, Width = cmdLeft - backRight, Height = height });
                }
                else if (TitleSearchBox.Visibility == Visibility.Visible && TitleSearchBox.ActualWidth > 0)
                {
                    var searchPos = TitleSearchBox.TransformToVisual(RootGrid)
                                        .TransformPoint(new Windows.Foundation.Point(0, 0));
                    int searchLeft = Math.Max(0, (int)Math.Round(searchPos.X * scale));
                    int searchRight = Math.Max(0, (int)Math.Round((searchPos.X + TitleSearchBox.ActualWidth) * scale));
                    if (searchLeft > 0)
                        rects.Add(new Windows.Graphics.RectInt32 { X = 0, Y = 0, Width = searchLeft, Height = height });
                    if (searchRight < cmdLeft)
                        rects.Add(new Windows.Graphics.RectInt32 { X = searchRight, Y = 0, Width = cmdLeft - searchRight, Height = height });
                }
                else if (cmdLeft > 0)
                {
                    // 搜索框已收起：左侧整段（标题文字 + 空白）都可拖拽
                    rects.Add(new Windows.Graphics.RectInt32 { X = 0, Y = 0, Width = cmdLeft, Height = height });
                }
                tb.SetDragRectangles(rects.ToArray());
            }
            catch (Exception ex)
            {
                App.Trace($"UpdateTitleBarDragRegions failed: {ex.Message}");
            }
        }

        /// <summary>标题栏自适应断点（DIP）：窗口窄于断点时依次收起对应元素。
        /// 必须高于 MinWindowWidth（760），否则窗口被强制拉回最小宽度后这些
        /// 分支永远不可达，只会在拖拽防抖窗口内闪一下。按“最小宽度 + 余量”
        /// 定义，既保持断点可达，也避免在合法宽度下把搜索框/文字挤到重叠。</summary>
        private const double CommandLabelMinWindowWidth = MinWindowWidth + 120; // 880
        private const double SearchBoxMinWindowWidth = MinWindowWidth + 100;    // 860
        private const double ReaderCommandLabelMinWindowWidth = MinWindowWidth + 80; // 840

        /// <summary>
        /// 按窗口宽度收纳当前形态的标题栏元素：
        /// 书库形态——图标与应用名常驻，按钮文字 → 搜索框依次让位；
        /// 阅读页形态——按钮文字让位，书名/章节保持在弹性中间列内截断。
        /// 元素之间由 Grid 列布局自然分隔，任何宽度下都不会互相重叠。
        /// </summary>
        private void ApplyResponsiveTitleBar(double windowWidth)
        {
            if (_readerTitleBarActive)
            {
                // 阅读页形态：书库元素整体收起，返回 / 书名章节 / 阅读命令就位
                TitleAppName.Visibility = Visibility.Collapsed;
                TitleSearchBox.Visibility = Visibility.Collapsed;
                TitleCommands.Visibility = Visibility.Collapsed;

                TitleReaderBackHost.Visibility = Visibility.Visible;
                TitleReaderInfoPanel.Visibility = Visibility.Visible;
                TitleReaderCommands.Visibility = Visibility.Visible;

                var readerLabelVisibility = windowWidth >= ReaderCommandLabelMinWindowWidth
                    ? Visibility.Visible : Visibility.Collapsed;
                TitleReaderBookmarkText.Visibility = readerLabelVisibility;
                TitleReaderSettingsText.Visibility = readerLabelVisibility;
                TitleReaderTocText.Visibility = readerLabelVisibility;
                return;
            }

            // 书库形态：阅读页元素整体收起
            TitleReaderBackHost.Visibility = Visibility.Collapsed;
            TitleReaderInfoPanel.Visibility = Visibility.Collapsed;
            TitleReaderCommands.Visibility = Visibility.Collapsed;

            TitleCommands.Visibility = Visibility.Visible;
            TitleAppName.Visibility = Visibility.Visible;

            var labelVisibility = windowWidth >= CommandLabelMinWindowWidth
                ? Visibility.Visible : Visibility.Collapsed;
            TitleBackupText.Visibility = labelVisibility;
            TitleAddText.Visibility = labelVisibility;
            TitleRefreshText.Visibility = labelVisibility;

            TitleSearchBox.Visibility = windowWidth >= SearchBoxMinWindowWidth
                ? Visibility.Visible : Visibility.Collapsed;
        }

        /// <summary>恢复标题栏不透明（从阅读器返回书库时调用）。</summary>
        private void RestoreTitleBarOpacity()
        {
            try
            {
                var visual = ElementCompositionPreview.GetElementVisual(AppTitleBar);
                visual.StopAnimation("Opacity");
                visual.Opacity = 1f;
            }
            catch { }
        }

        /// <summary>
        /// 切换窗口背景：mica=true 使用 MicaBackdrop 云母半透明材质；
        /// mica=false 移除材质并铺一层不透明系统基面纯色（无任何透明/模糊）。
        /// </summary>
        public void ApplyMica(bool mica, ElementTheme? theme = null)
        {
            // Mica 仅 Windows 11（build 22000+）支持；低版本系统上必须回退到不透明纯色，
            // 否则设置 MicaBackdrop 也不会渲染出材质，背景会发黑/发白。以 MicaController.IsSupported() 为准。
            if (mica && Microsoft.UI.Composition.SystemBackdrops.MicaController.IsSupported())
            {
                _micaBackdrop ??= new MicaBackdrop();
                if (!ReferenceEquals(SystemBackdrop, _micaBackdrop))
                    SystemBackdrop = _micaBackdrop;
                RootGrid.Background = null; // 让云母材质透出
            }
            else
            {
                SystemBackdrop = null;
                // 调用方可显式传主题：构造函数里刚设 RequestedTheme 时 ActualTheme
                // 未必已刷新，用它判断会取到上一帧的明暗，导致首帧底色不对。
                var effective = theme
                    ?? (Content is FrameworkElement fe ? fe.ActualTheme : ElementTheme.Light);
                bool dark = effective == ElementTheme.Dark;
                // 与系统 SolidBackgroundFillColorBase 一致的纯色，浅色 #F3F3F3 / 深色 #202020
                RootGrid.Background = new SolidColorBrush(dark
                    ? Color.FromArgb(0xFF, 0x20, 0x20, 0x20)
                    : Color.FromArgb(0xFF, 0xF3, 0xF3, 0xF3));
            }
        }

        /// <summary>
        /// 自定义标题栏下系统按钮（最小化/最大化/关闭）的颜色不随 ElementTheme 自动变化，
        /// 必须显式设置，否则暗色界面上仍是黑色图标。
        /// </summary>
        public void ApplyTitleBarTheme(ElementTheme theme)
        {
            // 与构造函数、SetFullBleedChrome、UpdateTitleBarChrome 的同类调用保持一致：
            // 不支持标题栏自定义的 Windows 版本上不能碰 TitleBar 属性。
            if (!AppWindowTitleBar.IsCustomizationSupported()) return;
            var titleBar = AppWindow.TitleBar;
            bool dark = theme == ElementTheme.Dark;

            Windows.UI.Color fg = dark
                ? Windows.UI.Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0xFF, 0x1A, 0x1A, 0x1A);
            Windows.UI.Color fgInactive = dark
                ? Windows.UI.Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x66, 0x00, 0x00, 0x00);
            Windows.UI.Color bg = Windows.UI.Color.FromArgb(0x00, 0, 0, 0);
            Windows.UI.Color hoverBg = dark
                ? Windows.UI.Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x0F, 0x00, 0x00, 0x00);
            Windows.UI.Color pressedBg = dark
                ? Windows.UI.Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)
                : Windows.UI.Color.FromArgb(0x1A, 0x00, 0x00, 0x00);

            titleBar.BackgroundColor = bg;
            titleBar.InactiveBackgroundColor = bg;
            titleBar.ForegroundColor = fg;
            titleBar.InactiveForegroundColor = fgInactive;

            titleBar.ButtonBackgroundColor = bg;
            titleBar.ButtonInactiveBackgroundColor = bg;
            titleBar.ButtonForegroundColor = fg;
            titleBar.ButtonInactiveForegroundColor = fgInactive;
            titleBar.ButtonHoverBackgroundColor = hoverBg;
            titleBar.ButtonPressedBackgroundColor = pressedBg;
            titleBar.ButtonHoverForegroundColor = fg;
            titleBar.ButtonPressedForegroundColor = fg;
        }
    }
}
