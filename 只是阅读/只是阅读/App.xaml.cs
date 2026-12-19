using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.Foundation;
using Windows.Storage;
using Microsoft.Windows.AppLifecycle;
using WinRT;
using 只是阅读.Services;
using 只是阅读.Views;
// 文件激活/单实例使用 Windows App SDK 的 AppInstance（与 Windows.ApplicationModel.AppInstance 区分）
using AppInstance = Microsoft.Windows.AppLifecycle.AppInstance;

// To learn more about WinUI, the WinUI project structure,
// and more about our project templates, see: http://aka.ms/winui-project-info.

namespace 只是阅读
{
    /// <summary>
    /// Provides application-specific behavior to supplement the default Application class.
    /// </summary>
    public partial class App : Application
    {
        private Window? _window;

        /// <summary>冷启动时的首个激活参数（可能是普通启动，也可能是“打开方式”文件激活）。</summary>
        private readonly AppActivationArguments? _initialActivation;

        /// <summary>
        /// 冷启动时从命令行拿到的电子书路径。打包应用由资源管理器以文件激活拉起时，
        /// 文件路径总是出现在命令行里；而 AppInstance 的激活参数在本机会抛
        /// 0x800706BA（RPC 服务器不可用），命令行是更可靠的来源。
        /// </summary>
        private readonly IReadOnlyList<string> _initialFiles;

        /// <summary>主窗口实例，供文件选择器等需要窗口句柄的 API 使用。</summary>
        public static Window? MainWindowInstance { get; set; }

        /// <summary>UI 线程的 DispatcherQueue：后台线程（单实例管道、激活回调）切线程用。</summary>
        private static DispatcherQueue? UiQueue { get; set; }
        /// <summary>文件激活串行门：连续“打开方式”必须一本接一本处理，
        /// 否则后一次激活会撞上前一次尚未结束的 LibraryPage._navigating 而被静默丢弃。</summary>
        private static readonly SemaphoreSlim OpenPathsGate = new(1, 1);

        /// <summary>
        /// Initializes the singleton application object.  This is the first line of authored code
        /// executed, and as such is the logical equivalent of main() or WinMain().
        /// </summary>
        public App(AppActivationArguments? initialActivation = null, IReadOnlyList<string>? initialFiles = null)
        {
            _initialActivation = initialActivation;
            _initialFiles = initialFiles ?? Array.Empty<string>();
            UiQueue = DispatcherQueue.GetForCurrentThread();
            InitializeComponent();

            UnhandledException += OnUnhandledException;
            System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (s, e) =>
            {
                LogCrash("UnobservedTaskException", e.Exception);
                e.SetObserved();
            };

            // 应用已运行时再次“打开方式”激活：单实例重定向后由该事件送达本主实例
            AppInstance.GetCurrent().Activated += OnAppInstanceActivated;

            // 激活参数不可用（0x800706BA）时，新进程改由命名管道把文件路径转交过来
            ActivationPipe.StartListening(OnActivationPipeFiles);

            InitializeSystemThemeTracking();
        }

        /// <summary>系统明暗真正变化时触发（UI 线程）；阅读页据此重排正文配色。</summary>
        public static event Action? SystemThemeChanged;

        /// <summary>系统明暗主题监听：跟随系统模式下驱动正文与界面同步换肤。</summary>
        private static Windows.UI.ViewManagement.UISettings? _systemThemeSettings;

        private static void InitializeSystemThemeTracking()
        {
            try
            {
                _systemThemeSettings ??= new Windows.UI.ViewManagement.UISettings();
                _systemThemeSettings.ColorValuesChanged -= OnSystemColorValuesChanged;
                _systemThemeSettings.ColorValuesChanged += OnSystemColorValuesChanged;
                UpdateSystemThemeFromSettings();
            }
            catch (Exception ex)
            {
                App.Trace($"system theme tracking init failed: {ex.Message}");
            }
        }

        private static void OnSystemColorValuesChanged(
            Windows.UI.ViewManagement.UISettings sender, object args)
        {
            // ColorValuesChanged 不在 UI 线程：切回 UI 线程更新缓存并应用主题
            PostToUi(() =>
            {
                if (UpdateSystemThemeFromSettings())
                {
                    ApplyAppTheme();
                    SystemThemeChanged?.Invoke();
                }
            });
        }

        /// <summary>读取系统当前明暗并刷新 ReaderSettings 缓存；UI 线程调用。</summary>
        internal static void RefreshSystemThemeNow()
        {
            UpdateSystemThemeFromSettings();
            ApplyAppTheme();
        }

        private static bool UpdateSystemThemeFromSettings()
        {
            try
            {
                var settings = _systemThemeSettings ??= new Windows.UI.ViewManagement.UISettings();
                var c = settings.GetColorValue(Windows.UI.ViewManagement.UIColorType.Background);
                // 系统背景接近黑（各通道都低）即深色模式
                bool dark = c.R + c.G + c.B < 3 * 96;
                return ReaderSettings.Current.RefreshSystemTheme(dark);
            }
            catch (Exception ex)
            {
                App.Trace($"read system theme failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>管道转交的电子书：切回 UI 线程后与“打开方式”走完全相同的流程。
        /// 返回“这批书是否真正打开”，供管道给发送方最终回执。</summary>
        private async Task<bool> OnActivationPipeFiles(IReadOnlyList<string> paths,
            CancellationToken ct)
        {
            // 收件先落日志：UI 队列还不可用（应用尚在启动）时也要能看出
            // 「文件确实交到了主实例」，否则线上只剩「书没打开」这一个现象
            App.Trace($"ActivationPipe: 收到 {paths.Count} 个文件");
            var queue = UiQueue;
            if (queue == null) return false;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            // 110s 超时后必须真正取消底层打开，否则 secondary 已按失败回执退出，
            // 主实例仍可能在 110~120s 之间突然导入并跳进阅读器。
            using var openCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            bool accepted = queue.TryEnqueue(async () =>
            {
                try
                {
                    BringMainWindowToFront();
                    tcs.TrySetResult(await OpenPathsAsync(paths, openCts.Token));
                }
                catch (OperationCanceledException)
                {
                    tcs.TrySetResult(false);
                }
                catch (Exception ex)
                {
                    LogCrash("ActivationPipe", ex);
                    tcs.TrySetResult(false);
                }
            });
            if (!accepted)
            {
                App.Trace("ActivationPipe: UI 队列拒绝本次激活");
                return false;
            }
            // 必须小于 ActivationPipe.HandlerTimeout(120s)，并大于 OpenPathsCoreAsync
            // 内部各阶段上限之和（30+30+30+10=100s），否则两层超时口径打架。
            try { return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(110)); }
            catch (TimeoutException)
            {
                // 回执已经失败，底层打开也必须停止；否则会在 110~120s 窗口内
                // 出现“提示失败后又突然跳进阅读器”的竞态。
                try { openCts.Cancel(); } catch (ObjectDisposedException) { }
                App.Trace("ActivationPipe: UI 打开结果等待超时，已取消底层打开");
                return false;
            }
        }

        /// <summary>fire-and-forget 任务的异常必须被观察，否则导入失败会静默无痕。</summary>
        internal static void ObserveTask(Task task, string source)
        {
            _ = task.ContinueWith(t => LogCrash(source,
                    t.Exception ?? new Exception("unknown async failure")),
                CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
                TaskScheduler.Default);
        }

        /// <summary>把动作切到 UI 线程执行（已在 UI 线程则直接执行）。
        /// 返回是否成功执行 / 入队：调用方可据此判断激活是否被真正受理。
        /// 动作本身的异常在这里兜住：激活回调抛到 COM 边界只会让「打开方式」
        /// 静默失效，既拿不到日志也回不了执。</summary>
        private static bool PostToUi(Action action)
        {
            var queue = UiQueue;
            if (queue == null) return false;
            if (queue.HasThreadAccess)
            {
                try { action(); return true; }
                catch (Exception ex) { LogCrash("PostToUi", ex); return false; }
            }
            return queue.TryEnqueue(() =>
            {
                try { action(); }
                catch (Exception ex) { LogCrash("PostToUi", ex); }
            });
        }

        private void OnUnhandledException(object sender, Microsoft.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            // 先同步落盘完整现场（LogCrash 内部会冲刷后台日志队列），再交给系统终止进程。
            // 旧实现在发布版把异常标为已处理并只复位当前页几个交互标志；异常若发生在
            // 导航、激活、后台释放等其它路径，会留下无法自愈的半成品状态且用户无感。
            LogCrash("UnhandledException", e.Exception);
            e.Handled = false;
        }

        public static void LogCrash(string source, Exception ex)
        {
            // 崩溃路径：先把后台队列里未落盘的记录冲刷掉，再同步写崩溃条目，
            // 保证进程随后退出时关键日志不丢（普通诊断仍走 Trace 异步入队）
            FlushPendingLogs();
            try
            {
                // 与后台写线程共用 LogWriteGate：冲刷结束后不能让 worker 的
                // 旧批次又在崩溃行之后写入，也不能与它同时打开文件。
                lock (LogWriteGate)
                    lock (LogGate)
                        WriteLogLines(new List<string>(1) { $"[{DateTime.Now:HH:mm:ss.fff}] {source}: {ex}" });
            }
            catch { }
        }

        /// <summary>
        /// 应用全局明暗主题。0=日间（浅色） 1=夜间（全局暗色）。
        /// 设置窗口根元素 RequestedTheme 后，所有 ThemeResource 画刷（含 Mica 亚克力）
        /// 与页面、面板、浮层、对话框都会联动切换。
        /// 保留 int 重载供「设置主题时按用户刚选的值立即换肤」等场景使用。
        /// </summary>
        public static void ApplyAppTheme(int readerThemeIndex)
        {
            var theme = readerThemeIndex == 1 ? ElementTheme.Dark : ElementTheme.Light;
            ApplyAppThemeCore(theme);
        }

        /// <summary>
        /// 按当前生效主题应用换肤（含跟随系统模式）。所有初始化与系统主题变化都走这里。
        /// </summary>
        public static void ApplyAppTheme()
        {
            var settings = ReaderSettings.Current;
            var theme = settings.ThemeIndex == 1 ? ElementTheme.Dark : ElementTheme.Light;
            ApplyAppThemeCore(theme);
        }

        private static void ApplyAppThemeCore(ElementTheme theme)
        {
            if (MainWindowInstance is MainWindow mw)
            {
                if (mw.Content is FrameworkElement root)
                    root.RequestedTheme = theme;
                mw.ApplyTitleBarTheme(theme);
            }
        }

        private static readonly object LogGate = new();
        /// <summary>串行化“出队 → 写盘”整段：崩溃冲刷必须等后台线程手里的批次
        /// 写完或回队，否则已出队但尚未写盘的日志会在进程退出时丢失。</summary>
        private static readonly object LogWriteGate = new();
        private const long MaxLogBytes = 2L * 1024 * 1024;

        // 日志改为“入队即返回 + 后台线程批量落盘”：Trace 在分页热路径上有 30+ 处调用，
        // 旧实现每次都在调用线程（多为 UI 线程）lock + 开关文件句柄，极端情况下放大卡顿。
        private static readonly ConcurrentQueue<string> LogQueue = new();
        private const int MaxQueuedLogLines = 2048;
        private static int _logWorkerStarted;
        private static int _droppedLogLines;
        /// <summary>有新日志时置位：写盘线程平时阻塞在这里，
        /// 不再像旧实现那样每 120ms 空转一次（一秒 8 次唤醒，长期占 CPU、
        /// 也让低功耗平台无法进入深度空闲）。</summary>
        private static readonly AutoResetEvent LogSignal = new(false);

        /// <summary>写入诊断跟踪日志（&lt;数据目录&gt;/logs/trace.log）；UI 线程只做一次入队。</summary>
        public static void Trace(string message)
        {
            try
            {
                EnsureLogWorker();
                // 有界队列：上限检查与入队必须在同一把锁内完成，否则并发突发时
                // Count 检查通过后多个线程同时 Enqueue，队列会短暂超过上限。
                lock (LogGate)
                {
                    if (LogQueue.Count >= MaxQueuedLogLines)
                    {
                        Interlocked.Increment(ref _droppedLogLines);
                        return;
                    }
                    LogQueue.Enqueue($"[{DateTime.Now:HH:mm:ss.fff}] {message}");
                }
                LogSignal.Set();
            }
            catch { }
        }

        /// <summary>懒启动一个后台守护线程：批量出队写盘，空闲时短暂休眠。</summary>
        private static void EnsureLogWorker()
        {
            if (Interlocked.CompareExchange(ref _logWorkerStarted, 1, 0) == 0)
            {
                var thread = new Thread(LogWorkerLoop)
                {
                    IsBackground = true,
                    Name = "YueduLogWriter",
                    Priority = ThreadPriority.BelowNormal
                };
                thread.Start();
            }
        }

        private static void LogWorkerLoop()
        {
            var batch = new List<string>(128);
            while (true)
            {
                // 每轮开始先清空：异常发生在出队之前时不会把上一批
                // 已成功写盘的日志错误地回队。
                batch.Clear();
                bool hadBatch = false;
                bool ok = true;
                try
                {
                    // 整段“出队 → 写盘”都在 LogWriteGate 内：FlushPendingLogs
                    // 取同一把锁，因此不会在后台线程手里还攥着一批日志时
                    // 只冲刷队列就返回（崩溃时那批日志原本会丢）。
                    lock (LogWriteGate)
                    {
                        if (LogQueue.TryDequeue(out var first))
                        {
                            hadBatch = true;
                            batch.Add(first);
                            while (batch.Count < 128 && LogQueue.TryDequeue(out var next))
                                batch.Add(next);
                            int dropped = Interlocked.Exchange(ref _droppedLogLines, 0);
                            if (dropped > 0)
                                batch.Add($"[{DateTime.Now:HH:mm:ss.fff}] (日志队列已满，丢弃 {dropped} 行)");
                            lock (LogGate) ok = WriteLogLines(batch);
                            // 写失败时在锁内回队，确保随后取锁的崩溃冲刷能看到这批日志
                            if (!ok) RequeueLogBatch(batch);
                        }
                    }
                    if (!hadBatch)
                    {
                        // 阻塞等待 Trace 置位；10s 兜底唤醒一次防止极端漏信号。
                        // 必须在 LogWriteGate 外等待，否则崩溃冲刷会被空闲线程卡住。
                        LogSignal.WaitOne(10_000);
                        continue;
                    }
                    if (!ok)
                    {
                        // 退避用 Sleep：不能用 WaitOne 消费掉 LogSignal 的 Set 信号，
                        // 那会让已入队日志最长等 10s 才落盘。
                        try { Thread.Sleep(300); } catch { }
                    }
                }
                catch
                {
                    // 异常可能发生在锁内/锁外；在锁内回队，保证批次要么已写盘，
                    // 要么重新进入队列，不会停留在无人可见的局部变量里。
                    lock (LogWriteGate) RequeueLogBatch(batch);
                    try { Thread.Sleep(300); } catch { }
                }
            }
        }

        /// <summary>把队列中尚未落盘的日志同步冲刷到文件（供崩溃路径在写崩溃行前调用）。</summary>
        private static void FlushPendingLogs()
        {
            try
            {
                // 先取 LogWriteGate：若后台线程正在写它手里那一批，必须等它
                // 写完/回队后再冲刷，否则进程退出时这批日志仍会丢。
                lock (LogWriteGate)
                {
                    var pending = new List<string>(128);
                    while (LogQueue.TryDequeue(out var line)) pending.Add(line);
                    bool ok = true;
                    if (pending.Count > 0)
                        lock (LogGate) ok = WriteLogLines(pending);
                    // 崩溃路径写盘失败也要回队，否则崩溃日志永久丢失
                    if (!ok) RequeueLogBatch(pending);
                }
            }
            catch { }
        }

        /// <summary>实际写盘（必须在 LogGate 内调用）：超限轮转为 trace.old.log，再批量追加。</summary>
        private static bool WriteLogLines(List<string> lines)
        {
            try
            {
                var dir = StorageService.LogsRoot;
                System.IO.Directory.CreateDirectory(dir);
                var file = System.IO.Path.Combine(dir, "trace.log");
                // 防止日志文件无限增长：超过上限后轮转为 trace.old.log（覆盖旧归档），
                // 不能直接停写，否则之后的崩溃日志会永久丢失
                if (System.IO.File.Exists(file) && new System.IO.FileInfo(file).Length > MaxLogBytes)
                {
                    bool rotated = false;
                    try
                    {
                        System.IO.File.Move(file,
                            System.IO.Path.Combine(dir, "trace.old.log"), overwrite: true);
                        rotated = true;
                    }
                    catch { }
                    if (!rotated)
                    {
                        // 旧归档被杀软/备份工具占用时改用唯一文件名重试。
                        // 先清掉更早的兜底归档：这些文件没有任何其他清理策略，
                        // 长期占用 trace.old.log 的环境下会无限累积（每份 2MB）
                        try
                        {
                            foreach (var old in System.IO.Directory.GetFiles(dir, "trace.old-*.log"))
                            {
                                try { System.IO.File.Delete(old); } catch { }
                            }
                        }
                        catch { }
                        try
                        {
                            System.IO.File.Move(file, System.IO.Path.Combine(dir,
                                $"trace.old-{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid():N}.log"));
                            rotated = true;
                        }
                        catch { }
                    }
                    // 仍失败就截断：绝不能让 trace.log 无限增长写满数据盘
                    if (!rotated) System.IO.File.WriteAllText(file, "");
                }
                System.IO.File.AppendAllLines(file, lines);
                return true;
            }
            catch { return false; }
        }

        /// <summary>写盘失败时把本批日志放回队列（受上限约束），避免整批丢失。</summary>
        private static void RequeueLogBatch(List<string> batch)
        {
            if (batch.Count == 0) return;
            // 上限检查与入队必须和 Trace 一样在同一把 LogGate 内完成，
            // 否则写盘失败回队时可能与并发 Trace 一起突破队列上限。
            lock (LogGate)
            {
                if (LogQueue.Count + batch.Count > MaxQueuedLogLines)
                {
                    Interlocked.Add(ref _droppedLogLines, batch.Count);
                    return;
                }
                foreach (var line in batch) LogQueue.Enqueue(line);
            }
        }

        /// <summary>封面预热最多同步读取的元数据大小：超出后改走异步读盘，
        /// 避免大书库在 UI 线程上同步读几 MB 文件反而拖慢首帧。</summary>
        private const long StartupMetadataPrefetchMaxBytes = 2L * 1024 * 1024;

        /// <summary>从 library.json 提取首屏封面路径：顺序与书架一致（最近活动优先），
        /// 否则预热到的封面可能根本不在首屏，LibraryPage 还要再解码一遍。</summary>
        private static List<string> ReadStartupCoverPaths(string json)
        {
            var result = new List<string>();
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return result;

            var candidates = new List<(string Path, DateTime Activity)>();
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (!item.TryGetProperty("CoverPath", out var prop) ||
                    prop.ValueKind != JsonValueKind.String) continue;
                var path = prop.GetString();
                if (string.IsNullOrEmpty(path)) continue;

                var activity = DateTime.MinValue;
                if (item.TryGetProperty("LastReadAt", out var last) &&
                    last.ValueKind == JsonValueKind.String &&
                    DateTime.TryParse(last.GetString(), out var readAt)) activity = readAt;
                if (item.TryGetProperty("AddedAt", out var added) &&
                    added.ValueKind == JsonValueKind.String &&
                    DateTime.TryParse(added.GetString(), out var addedAt) && addedAt > activity)
                    activity = addedAt;
                candidates.Add((path, activity));
            }
            // 只预热首屏真正要用的张数：多取的离屏封面也会被 GetStartupPreload
            // 一起 await，最慢一张会把首屏整体拖后，形成偶发长尾。
            int limit = LibraryPage.FirstScreenCoverCount;
            foreach (var (path, _) in candidates.OrderByDescending(c => c.Activity).Take(limit))
                result.Add(path);
            return result;
        }

        /// <summary>
        /// 窗口构造前启动封面预热。这里必须在 UI 线程同步完成：BitmapImage 是依赖对象，
        /// 异步 continuation 会排在 MainWindow 构造函数之后，等于把解码时间又串回冷启动。
        /// 小文件同步读一次（通常几 KB），大文件退回异步，避免在 UI 线程读几 MB。
        /// </summary>
        private static async void StartStartupPrefetch()
        {
            string? json = null;
            try
            {
                // 23KB 元数据 + JSON 解析在冷启动首次读盘可达 ~90ms：放到线程池，
                // 避免首帧后的 Low 优先级回调把 UI 线程再占住，与"窗口刚出现就右键"撞车。
                var meta = LibraryService.MetadataPath;
                json = await Task.Run(() =>
                {
                    var info = new FileInfo(meta);
                    return info.Exists && info.Length <= StartupMetadataPrefetchMaxBytes
                        ? File.ReadAllText(meta)
                        : null;
                }).ConfigureAwait(true);
            }
            catch (Exception ex)
            {
                Trace($"cover paths sync read failed: {ex.Message}");
            }

            if (json != null)
            {
                try
                {
                    var paths = await Task.Run(() => ReadStartupCoverPaths(json)).ConfigureAwait(true);
                    if (paths.Count > 0)
                    {
                        CoverImageConverter.BeginStartupPreload(paths, LibraryPage.CoverPreloadTimeout);
                        return;
                    }
                }
                catch (Exception ex)
                {
                    Trace($"cover startup sync prefetch failed: {ex.Message}");
                }
            }
            _ = PrefetchLibraryCoversAsync();
        }

        /// <summary>异步兜底：元数据缺失 / 过大 / 解析失败时，等整库载入后再取封面路径。</summary>
        private static async Task PrefetchLibraryCoversAsync()
        {
            try
            {
                var paths = new List<string>();
                try
                {
                    var json = await File.ReadAllTextAsync(LibraryService.MetadataPath);
                    paths = ReadStartupCoverPaths(json);
                }
                catch (Exception ex)
                {
                    Trace($"cover paths prefetch read failed: {ex.Message}");
                }

                if (paths.Count == 0)
                {
                    // 元数据损坏 / 缺失时退回整库加载后再取，保证空库也能正常启动。
                    await LibraryService.EnsureLoadedAsync();
                    paths = LibraryService.Books
                        .Take(LibraryPage.FirstScreenCoverCount)
                        .Select(b => b.CoverPath).ToList();
                }
                if (paths.Count > 0)
                    CoverImageConverter.BeginStartupPreload(paths, LibraryPage.CoverPreloadTimeout);
            }
            catch (Exception ex)
            {
                Trace($"cover startup prefetch failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Invoked when the application is launched.
        /// </summary>
        /// <param name="args">Details about the launch request and process.</param>
        protected override void OnLaunched(Microsoft.UI.Xaml.LaunchActivatedEventArgs args)
        {
            try
            {
                // 清掉上次崩溃/强杀遗留的内嵌字体孤儿文件。OnLaunched 阶段
                // ApplicationData 还不可用（实测每次都抛 "Operation is not valid..."），
                // 同步调用等于永远不清理；改为后台延迟 + 重试，并且清理逻辑会跳过
                // 本会话已登记 / 最近写入的文件，因此与字体注册并发也是安全的。
                FontFamilyCache.ScheduleStartupCleanup();
                // 元数据读盘 / 反序列化与首屏封面解码都在窗口构造前启动：
                // 这两件事各占几十到上百毫秒，放到 MainWindow 构造后再等就等于串行。
                // EnsureLoadedAsync 会话内幂等，书架页稍后的 await 会直接复用这里的结果。
                ObserveTask(LibraryService.EnsureLoadedAsync(), "OnLaunched.EnsureLoaded");
                EnsureWindow();
                _window!.Activate();
                // 首屏封面预热不参与首帧：实测它在窗口构造前同步执行约 104ms
                //（读元数据 + 创建 12 张 BitmapImage），直接把窗口出现往后推。
                // 封面绑定不依赖预热结果（只是提前解码），推迟到首帧之后执行。
                UiQueue?.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low,
                    StartStartupPrefetch);
                // 冷启动即由“打开方式”文件激活。优先用 Entry 从命令行解析出的路径：
                // 它一定是本次启动真正要打开的文件，而 AppInstance 的激活参数在这条
                // 链路上既可能整条失败（0x800706BA），也可能拿到上一次激活的旧文件。
                // 命令行没有路径时（例如由激活服务直接拉起）再退回激活参数。
                if (_initialFiles.Count > 0)
                    ObserveTask(OpenPathsAsync(_initialFiles), "OnLaunched.OpenPathsAsync");
                else if (_initialActivation is { Kind: ExtendedActivationKind.File })
                    HandleFileActivation(_initialActivation);
            }
            catch (Exception ex)
            {
                // 窗口构造失败（标题栏 API / 资源加载）必须留下日志并明确失败，
                // 不能留下“进程在跑却永远没有窗口”的静默假死
                LogCrash("OnLaunched", ex);
                throw;
            }
        }

        /// <summary>主窗口关闭时同步清空 _window：MainWindowInstance 已在 Closed 里置空，
        /// 但 _window 是另一份强引用，若不同步清理，旧窗口的可视树、Frame、页面与封面
        /// 位图会被 Application 一直持有到下次激活。</summary>
        internal static void NotifyMainWindowClosed(MainWindow window)
        {
            if (Current is App app && ReferenceEquals(app._window, window))
                app._window = null;
        }

        /// <summary>确保主窗口已创建（普通启动与文件激活共用）。</summary>
        private void EnsureWindow()
        {
            // 上一个窗口关闭时退出冲刷会暂停后台保存；新窗口创建意味着
            // 又要开始接受用户操作，必须先恢复保存，否则此后的进度只留在内存。
            LibraryService.ResumeSavesAfterExit();
            // 窗口关闭后 _window 仍非 null（MainWindowInstance 已置空），
            // 直接 ??= 会让再次激活时拿到一个已关闭的窗口 → 前置/导航全部静默失败
            if (_window is MainWindow { IsClosed: true }) _window = null;
            _window ??= new MainWindow();
        }

        /// <summary>把主窗口激活并置前（含最小化恢复）。所有二次激活入口共用。</summary>
        private void BringMainWindowToFront()
        {
            EnsureWindow();
            _window!.Activate();
            if (_window is MainWindow mw) mw.BringToForeground();
        }

        /// <summary>
        /// 应用运行中再次收到激活（资源管理器里又用“打开方式”点了书，
        /// 或用户又点了一次开始菜单 / 任务栏图标）。
        /// 重定向回调不保证在 UI 线程，统一转到主窗口的 DispatcherQueue 执行。
        /// </summary>
        private void OnAppInstanceActivated(object? sender, AppActivationArguments args)
        {
            // 普通 Launch 激活也必须把已运行的窗口带到前台：单实例下再点图标
            // 只收到 Launch，原先直接 return 会让用户看到「点了没反应」。
            if (args.Kind != ExtendedActivationKind.File)
            {
                PostToUi(BringMainWindowToFront);
                return;
            }
            // 重定向回调不保证在 UI 线程；窗口也可能尚未创建（启动竞态），
            // 因此不能因为 MainWindowInstance 为空就丢掉这次激活
            PostToUi(() => HandleFileActivation(args));
        }

        /// <summary>
        /// 通过系统“打开方式”以 .epub / .txt 文件激活：自动导入书架（同源文件去重）
        /// 并直接进入阅读器；应用已在运行时复用现有窗口并前置。
        /// </summary>
        private async void HandleFileActivation(AppActivationArguments args)
        {
            try
            {
                EnsureWindow();
                _window!.Activate();
                // 立即把窗口带到最顶层（含最小化恢复），不等导入完成，
                // 让用户在资源管理器操作后立刻看到应用
                if (_window is MainWindow mw)
                    mw.BringToForeground();

                var paths = new List<string>();
                try
                {
                    if (args.Data is FileActivatedEventArgs fileArgs)
                        paths.AddRange(fileArgs.Files.Select(f => f.Path));
                }
                catch (Exception ex)
                {
                    // 文件列表来自跨进程激活服务，读取本身也可能失败（RPC）
                    LogCrash("HandleFileActivation.ReadFiles", ex);
                }
                // 注意：这里不掺入 _initialFiles——那是本进程“冷启动那次”的文件，
                // 已经打开的窗口再收到新激活时把它并进来会打开一本旧书。
                await OpenPathsAsync(paths);
            }
            catch (Exception ex)
            {
                LogCrash("HandleFileActivation", ex);
            }
        }

        /// <summary>
        /// 把一组文件路径导入书架并打开第一本。所有入口（激活参数、命令行、
        /// 单实例管道）最终都汇聚到这里，保证导入去重与进入阅读器的行为一致。
        /// </summary>
        private async Task<bool> OpenPathsAsync(IEnumerable<string> rawPaths,
            CancellationToken ct = default)
        {
            // 连续激活必须串行：后一次不能撞上前一次尚未结束的 LibraryPage._navigating。
            // 但不能无限排队：前一次若卡在迁移对话框，后一次应在超时后明确放弃。
            try { await OpenPathsGate.WaitAsync(TimeSpan.FromSeconds(30), ct); }
            catch (TimeoutException)
            {
                App.Trace("OpenPathsAsync: gate wait timed out, drop this activation");
                return false;
            }
            catch (OperationCanceledException)
            {
                App.Trace("OpenPathsAsync: canceled while waiting for gate");
                return false;
            }
            try { return await OpenPathsCoreAsync(rawPaths, ct); }
            catch (OperationCanceledException)
            {
                App.Trace("OpenPathsAsync: canceled during import/navigation");
                return false;
            }
            finally { OpenPathsGate.Release(); }
        }

        private async Task<bool> OpenPathsCoreAsync(IEnumerable<string> rawPaths,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var files = rawPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p.Trim().Trim('"'))
                .Where(p =>
                {
                    var ext = System.IO.Path.GetExtension(p).ToLowerInvariant();
                    return (ext == ".epub" || ext == ".txt") && System.IO.File.Exists(p);
                })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (files.Count == 0)
            {
                App.Trace("OpenPathsAsync: 没有可打开的电子书文件");
                return false;
            }
            App.Trace($"OpenPathsAsync: {files.Count} 个文件");

            EnsureWindow();
            long navGeneration = _window is MainWindow startupWindow
                ? startupWindow.NavigationGeneration
                : -1;

            // 数据目录迁移对话框只是视觉模态，文件激活仍会被投递进来。
            // 先等迁移完成再导入，避免新书写进旧根目录后随旧目录一起被删除。
            // 同样设上限：迁移未完成时宁可放弃本次激活，也不能冒险写旧目录。
            try { await StorageService.WaitForMigrationAsync().WaitAsync(TimeSpan.FromSeconds(30), ct); }
            catch (TimeoutException)
            {
                App.Trace("OpenPathsAsync: migration wait timed out, skip import");
                return false;
            }

            // 首次文件激活时书库可能尚未加载（与书库页的加载经 LoadGate 串行，幂等）。
            // 已加载过则直接复用内存集合：强制重读会重建全部 LibraryBook 实例，
            // 而书库页仍绑定旧实例，导入/进度会出现两份不一致的状态。
            await LibraryService.EnsureLoadedAsync().WaitAsync(TimeSpan.FromSeconds(30), ct);
            ct.ThrowIfCancellationRequested();

            // 全部导入书架，第一本直接打开；同一来源路径不重复导入
            // （书架“添加书籍”导入过的同一文件也能正确识别为已存在）
            string? openBookId = null;
            foreach (var path in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var file = await StorageFile.GetFileFromPathAsync(path);
                    var (book, _) = await LibraryService.ImportIfNewAsync(file, ct);
                    openBookId ??= book.Id;
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    // 单个文件损坏不能拖垮整批：一次选中 5 本、1 本坏掉时，
                    // 原先直接跳到外层 catch，其余 4 本全都不导入也不打开。
                    LogCrash($"Import '{System.IO.Path.GetFileName(path)}'", ex);
                }
            }
            ct.ThrowIfCancellationRequested();
            if (openBookId == null) return false;

            if (_window is not MainWindow mw) return false;
            // 等 RootFrame.Loaded 里的首次书库导航完成，否则 Content 还是 null。
            // 必须有超时/关窗取消：任一步失败都不能让本次激活永久挂起。
            try
            {
                await mw.LibraryReady.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (OperationCanceledException)
            {
                App.Trace("OpenPathsAsync: LibraryReady canceled by window close");
                return false;
            }
            catch (TimeoutException)
            {
                App.Trace("OpenPathsAsync: LibraryReady timed out");
                return false;
            }
            ct.ThrowIfCancellationRequested();
            var frame = mw.RootNavigation;

            // 导入/等待期间用户可能已自行打开别的书：此时不得强制重置导航根并
            // 清空 BackStack，否则会覆盖用户操作。书已入库，直接交当前书库页打开即可。
            if (mw.NavigationGeneration != navGeneration)
            {
                if (frame.Content is LibraryPage userLibraryPage)
                    return await userLibraryPage.OpenExternalBookAsync(openBookId, ct);
                App.Trace("OpenPathsAsync: user navigated during import, keep current page");
                return false;
            }

            LibraryPage page;
            if (frame.Content is LibraryPage libraryPage)
            {
                page = libraryPage;
            }
            else
            {
                // 正停留在阅读器时，以书库作为新的导航根，避免返回栈堆叠旧书页
                frame.Navigate(typeof(LibraryPage), null, new SuppressNavigationTransitionInfo());
                // 必须在 Navigate 之后清：Navigate 会把当前 ReaderPage 压入 BackStack，
                // 先清后导航等于没清，旧书页（连同其 ReaderLaunchArgs 里已打开的书源、
                // zip 句柄）会一直挂在返回栈上
                frame.BackStack.Clear();
                // 导航可能因页面构造异常/取消而失败，强转 null 会把这个错误
                // 变成难以定位的空引用；失败时放弃本次自动打开即可
                if (frame.Content is not LibraryPage freshPage) return false;
                page = freshPage;
            }
            return await page.OpenExternalBookAsync(openBookId, ct);
        }
    }

    /// <summary>
    /// 应用程序显式入口点。WinUI 默认由构建目标自动生成等价 Main；
    /// 当 XAML 工具链未注入时会报 CS5001，故在此显式提供，
    /// 并通过 csproj 的 DISABLE_XAML_GENERATED_MAIN 关闭自动生成。
    /// </summary>
    public static class Program
    {
        /// <summary>单实例主键：同名键只有一个进程会被判定为“主实例”。</summary>
        private const string MainInstanceKey = "yuedu-main";

        [STAThread]
        private static void Main(string[] args)
        {
            ComWrappersSupport.InitializeComWrappers();

            // “打开方式 / 双击电子书”拉起本进程时，系统会把文件路径直接放进命令行
            // （实测：“只是阅读.exe” "C:\...\书.epub"）。这是打包应用最可靠的激活信道：
            // 即使下面的激活参数拿不到，也能照常打开书。
            var commandLineFiles = CollectFileArguments(args);

            AppInstance? mainInstance = null;
            try
            {
                // 单实例：注册固定主实例键。应用运行中再次被“打开方式”激活时，
                // 新进程把这次激活转交（重定向或命名管道）给已运行的主实例后自行退出。
                mainInstance = AppInstance.FindOrRegisterForKey(MainInstanceKey);
            }
            catch (Exception ex)
            {
                // 注册状态未知时不能再启动完整主程序：另一个进程可能已经持有主实例键，
                // 两个进程同时写 library.json 会造成覆盖/重复导入。明确提示并退出。
                WriteStartupLog("FindOrRegisterForKey failed; secondary instance exits", ex);
                MessageBoxW(IntPtr.Zero,
                    "「只是阅读」无法确认单实例状态，已停止启动以避免书库冲突。请稍后重试。",
                    "只是阅读", 0x40 | 0x10000);
                return;
            }

            AppActivationArguments? activation = null;
            try
            {
                activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            }
            catch (Exception ex)
            {
                // 关键修复点：资源管理器以文件激活拉起打包应用时，此调用会抛
                // COMException 0x800706BA（RPC 服务器不可用）。旧代码没有 try，
                // 异常直接冒出 Main → 进程在窗口出现前就终止，用户看到的就是
                // “双击 epub 毫无反应”。取不到时退回命令行传进来的文件路径。
                WriteStartupLog("GetActivatedEventArgs failed", ex);
            }

            if (mainInstance is { IsCurrent: false })
            {
                // 本进程由资源管理器启动、持有前台权限：授权目标主实例接管前台，
                // 否则已运行的窗口只能在任务栏闪烁，用户仍需手动点开窗口
                AllowSetForegroundWindow(AsfwAny);

                bool forwarded = false;

                if (commandLineFiles.Count > 0)
                {
                    // 有具体电子书时，命名管道是唯一“忠实”的转交通道：它能原样
                    // 带上文件路径。官方重定向在这条链路上要么拿不到激活参数
                    // （本机 0x800706BA），要么只拿到 Launch 激活——即使成功也只
                    // 等于「把已有窗口叫到前台」，书依旧不会打开。所以有文件时
                    // 绝不能把重定向成功当作转交成功。
                    forwarded = ActivationPipe.TrySend(commandLineFiles);
                    if (!forwarded)
                        WriteStartupLog("pipe forward failed", new Exception(
                            "main instance did not accept the file activation; secondary instance exits"));
                }
                else if (activation != null)
                {
                    // 没有可转交的文件（普通再次启动、协议激活等）才用官方重定向。
                    // 最多两次、每次 2 秒：STA 入口同步等待不能无限期卡住。
                    for (int attempt = 0; attempt < 2 && !forwarded; attempt++)
                    {
                        try
                        {
                            var redirect = mainInstance.RedirectActivationToAsync(activation).AsTask();
                            if (redirect.Wait(TimeSpan.FromSeconds(2))) forwarded = true;
                            else
                                WriteStartupLog("redirect timed out",
                                    new TimeoutException("RedirectActivationToAsync exceeded 2s"));
                        }
                        catch (Exception ex)
                        {
                            // STA 入口此时尚未构造 App，全局异常处理还没挂上：
                            // 必须落到独立兜底日志，否则崩溃零线索
                            WriteStartupLog("redirect failed", ex);
                        }
                    }
                }

                if (forwarded) return;

                // 绝不因为转交失败就再开一个主窗口：两个进程会同时写同一份
                // library.json（LoadGate/SaveGate 只是进程内锁），可能造成后写覆盖、
                // 进度丢失或重复导入。明确提示并退出，由用户稍后重试或切回已有窗口。
                WriteStartupLog("activation forward failed; secondary instance exits",
                    new InvalidOperationException("another primary instance is alive but did not accept activation"));
                string message = commandLineFiles.Count > 0
                    ? "无法把这本书交给正在运行的「只是阅读」，请稍后重试。"
                    : activation != null
                        ? "「只是阅读」已在运行，但暂时无法接收本次激活，请稍后重试。"
                        : "「只是阅读」已在运行，请切换到已打开的窗口。";
                // MB_SETFOREGROUND：进程尚未创建自己的窗口，提示框必须主动置前，
                // 否则可能被已有窗口盖住，用户只看到“双击没反应”。
                MessageBoxW(IntPtr.Zero, message, "只是阅读", 0x40 | 0x10000);
                return;
            }

            Application.Start(p =>
            {
                var context = new DispatcherQueueSynchronizationContext(
                    DispatcherQueue.GetForCurrentThread());
                SynchronizationContext.SetSynchronizationContext(context);
                try
                {
                    _ = new App(activation, commandLineFiles);
                }
                catch (Exception ex)
                {
                    // 启动回调里的异常此时还没有任何全局处理订阅，必须留下日志再终止，
                    // 避免变成“进程在跑但永远没有窗口”的静默假死
                    WriteStartupLog("startup failed", ex);
                    throw;
                }
            });
        }

        /// <summary>
        /// 从命令行里挑出可打开的电子书路径。系统在文件激活时传入的是
        /// <c>"只是阅读.exe" "C:\...\书.epub"</c>，CLR 已完成引号拆分，
        /// 这里只做扩展名 + 存在性校验，其余参数一律忽略。
        /// </summary>
        private static List<string> CollectFileArguments(string[] args)
        {
            var files = new List<string>();
            if (args == null) return files;
            foreach (var raw in args)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var candidate = raw.Trim().Trim('"');
                if (candidate.Length == 0) continue;
                try
                {
                    var ext = System.IO.Path.GetExtension(candidate).ToLowerInvariant();
                    if (ext != ".epub" && ext != ".txt") continue;
                    if (!System.IO.File.Exists(candidate)) continue;
                    if (!files.Any(f => string.Equals(f, candidate, StringComparison.OrdinalIgnoreCase)))
                        files.Add(candidate);
                }
                catch { }
            }
            return files;
        }

        /// <summary>写启动阶段兜底日志（此时 App 与日志目录都还没初始化）。</summary>
        internal static void WriteStartupLog(string message, Exception? ex = null)
        {
            try
            {
                var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "yuedu-activation.log");
                // 该文件不走后台日志的 2MB 轮转：启动反复失败时会无限追加，
                // 这里给一个硬上限，超过后重新开始并保留一条截断说明。
                var info = new System.IO.FileInfo(path);
                if (info.Exists && info.Length > 512 * 1024)
                    System.IO.File.WriteAllText(path,
                        DateTime.Now.ToString("o") + " startup log truncated (512KB cap)" + Environment.NewLine);
                System.IO.File.AppendAllText(path,
                    DateTime.Now.ToString("o") + " " + message + ": " + ex + Environment.NewLine);
            }
            catch { }
        }

        private const int AsfwAny = -1;

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int dwProcessId);

        [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
        private static extern int MessageBoxW(IntPtr hWnd, string text, string caption, uint type);
    }
}
