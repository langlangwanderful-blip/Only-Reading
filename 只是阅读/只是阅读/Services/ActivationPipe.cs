using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace 只是阅读.Services
{
    /// <summary>
    /// 单实例“打开方式 / 双击电子书”的转交通道。
    ///
    /// 背景：本应用是按 MSIX 打包的全信任 Win32 应用（Desktop AppX）。资源管理器
    /// 以文件激活方式拉起它时，系统会把文件路径直接作为命令行参数传给新进程，
    /// 而 <c>AppInstance.GetCurrent().GetActivatedEventArgs()</c> 在这条链路里会抛
    /// COMException 0x800706BA（RPC 服务器不可用），拿不到 AppActivationArguments，
    /// 也就无法用 RedirectActivationToAsync 转交给已运行的实例。
    ///
    /// 因此：新进程从命令行拿到路径后，用命名管道写给已在运行的主实例；
    /// 主实例收到后照常导入书架并打开阅读页，单实例语义与前台激活都不受影响。
    /// </summary>
    public static class ActivationPipe
    {
        /// <summary>管道名固定（PIPE_OPTIONS.CurrentUserOnly 保证只允许当前用户连接）。</summary>
        private const string PipeName = "yuedu-file-activation";

        /// <summary>连接等待上限：主实例刚启动/正忙时给足时间，超时则重试。</summary>
        private const int ConnectTimeoutMs = 1000;
        /// <summary>等待回执的上限。回执现在代表“书已真正打开”，包含导入与排版，
        /// 需要远大于原来的“仅入队”确认；超时后不再重发整批路径。</summary>
        private const int AckTimeoutMs = 130_000;
        /// <summary>
        /// 服务端处理单次激活的上限，必须小于客户端 AckTimeoutMs，且大于
        /// App.OpenPathsCoreAsync 各阶段上限之和（当前为 30+30+30+10=100s），
        /// 否则外层会先把底层打开判失败而内层仍继续导入。
        /// </summary>
        private static readonly TimeSpan HandlerTimeout = TimeSpan.FromSeconds(120);
        /// <summary>整批转交的连接重试次数：主实例的监听在 App 构造时才挂上，
        /// 应用正在启动时第一次连接必然失败，单次失败就退化自启会让用户
        /// 看到「又开了一个窗口」而不是「书被打开」。</summary>
        private const int SendAttempts = 4;
        /// <summary>重试间隔：给主实例留出完成初始化 / 处理上一条激活的时间。</summary>
        private const int RetryDelayMs = 250;

        private static readonly object Gate = new();
        /// <summary>返回“这批路径是否已真正导入并打开”，服务端据此写回执。</summary>
        private static Func<IReadOnlyList<string>, CancellationToken, Task<bool>>? _handler;
        private static int _started;
        private static int _listenErrors;
        /// <summary>
        /// 监听所有权互斥体：命名管道允许多个服务端并存，若转交失败退化自启的进程
        /// 也挂上监听，就会出现两个监听实例、激活被随机投递给状态不完整的那个进程。
        /// 用当前用户级的命名 Mutex 保证同一时刻只有一个进程持有监听权。
        /// 静态字段长期持有句柄，防止被 GC 释放后其他进程误以为所有权空闲。
        /// </summary>
        private static Mutex? _listenerOwnership;

        /// <summary>
        /// 主实例启动监听（幂等）。handler 会在后台线程被调用，调用方需自行切回 UI 线程。
        /// </summary>
        public static void StartListening(Func<IReadOnlyList<string>, CancellationToken, Task<bool>> handler)
        {
            lock (Gate) _handler = handler;
            if (Interlocked.Exchange(ref _started, 1) != 0) return;

            // 只有拿到监听所有权的进程才挂服务端。转交失败退化自启时，真正的主实例
            // 可能只是短暂繁忙、仍持有监听：此时本进程不能再开一个同名服务端，否则
            // 后续激活会被随机投递给它（书库尚未加载，表现为「书没打开」）。
            if (!TryAcquireListenerOwnership())
            {
                App.Trace("ActivationPipe: 已有监听实例，本进程不再重复挂监听");
                return;
            }

            var thread = new Thread(ListenLoop)
            {
                IsBackground = true,
                Name = "YueduActivationPipe",
                Priority = ThreadPriority.BelowNormal
            };
            thread.Start();
        }

        /// <summary>尝试取得唯一的监听所有权。失败表示已有主实例在监听，本进程不得再挂服务端。</summary>
        private static bool TryAcquireListenerOwnership()
        {
            try
            {
                // initiallyOwned=true：创建者立即持有所有权，无需再 WaitOne
                var mutex = new Mutex(true, @"Local\yuedu-activation-listener", out var createdNew);
                if (createdNew)
                {
                    _listenerOwnership = mutex; // 构造时即拥有，进程存活期间一直持有
                    return true;
                }
                try
                {
                    // 前任持有者若异常退出会留下 abandoned 状态，WaitOne 抛出此异常
                    // 但同时已获得所有权，必须视为成功并接管监听。
                    bool owned = false;
                    try { owned = mutex.WaitOne(0); }
                    catch (AbandonedMutexException) { owned = true; }
                    if (owned) { _listenerOwnership = mutex; return true; }
                    return false;
                }
                finally { if (!ReferenceEquals(_listenerOwnership, mutex)) mutex.Dispose(); }
            }
            catch (Exception ex)
            {
                // 互斥体不可用时不能再假定自己拥有监听权：若另有主实例，
                // 两个进程会同时创建同名管道服务端，激活被随机投递给状态
                // 不完整的进程。宁可本进程不监听、由 TrySend 失败后明确提示用户。
                App.Trace($"ActivationPipe mutex failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        /// <summary>把文件路径转交给已在运行的主实例；只有收到主实例回执才返回 true。
        /// 失败会重试：主实例恰好在启动（监听尚未挂上）时首连必然失败。</summary>
        public static bool TrySend(IReadOnlyList<string> paths)
        {
            if (paths == null || paths.Count == 0) return false;
            for (int attempt = 1; attempt <= SendAttempts; attempt++)
            {
                if (TrySendOnce(paths, out bool ackTimedOut, out bool ackRejected)) return true;
                // 超时或明确失败回执都说明服务端已收到整批路径：重发只会重复导入、
                // 制造重复的导航和置顶，必须停止；只有“连不上”才重试。
                if (ackTimedOut || ackRejected) break;
                if (attempt < SendAttempts)
                {
                    try { Thread.Sleep(RetryDelayMs); } catch { }
                }
            }
            global::只是阅读.Program.WriteStartupLog(
                $"ActivationPipe: {SendAttempts} 次连接尝试均未得到打开成功回执");
            return false;
        }

        private static bool TrySendOnce(IReadOnlyList<string> paths,
            out bool ackTimedOut, out bool ackRejected)
        {
            ackTimedOut = false;
            ackRejected = false;
            try
            {
                // 必须带 PipeOptions.Asynchronous：回执走异步读 + 限时等待。
                // 注意不能用 Stream.ReadTimeout/WriteTimeout——PipeStream 的
                // Stream.CanTimeout 恒为 false，赋值会抛 InvalidOperationException
                // （"Timeouts are not supported on this stream"），转交在拿到回执
                // 前就已失败，文件路径永远送不到主实例，用户看到的就是「双击
                // 电子书只把应用叫到前台、书既不导入也不打开」。
                using var client = new NamedPipeClientStream(
                    ".", PipeName, PipeDirection.InOut,
                    PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                client.Connect(ConnectTimeoutMs);
                using (var writer = new StreamWriter(client, new UTF8Encoding(false))
                       { AutoFlush = true })
                {
                    foreach (var path in paths)
                    {
                        if (string.IsNullOrWhiteSpace(path) ||
                            path.Contains('\n') || path.Contains('\r')) continue;
                        writer.WriteLine(path.Trim().Trim('"'));
                    }
                    // 空行 = 一批路径结束：服务端无需等客户端关闭管道就能写回执。
                    writer.WriteLine();
                    writer.Flush();
                    // 回执 = 主实例已完成导入与打开；只有 1 才算真正转交成功。
                    // 超时后 Dispose 会中止挂起的重叠读，不会留下卡死的线程。
                    var ack = new byte[1];
                    var readTask = client.ReadAsync(ack, 0, ack.Length);
                    if (!readTask.Wait(AckTimeoutMs))
                    {
                        ackTimedOut = true;
                        // 超时后客户端马上被 Dispose，挂起的读会以异常收尾；
                        // 提前观察掉，避免它变成全局 UnobservedTaskException 噪声
                        _ = readTask.ContinueWith(static t => _ = t.Exception,
                            TaskContinuationOptions.OnlyOnFaulted);
                        global::只是阅读.Program.WriteStartupLog("ActivationPipe: 等待打开回执超时");
                        return false;
                    }
                    bool opened = readTask.Result == 1 && ack[0] == 1;
                    if (!opened)
                    {
                        ackRejected = true;
                        global::只是阅读.Program.WriteStartupLog("ActivationPipe: 主实例返回打开失败回执");
                    }
                    return opened;
                }
            }
            catch (Exception ex)
            {
                // 本进程拿到失败回执后会很快退出，异步 trace 可能来不及刷盘；
                // 这里用独立同步日志保留首次连接失败等诊断信息。
                global::只是阅读.Program.WriteStartupLog($"ActivationPipe.TrySend failed: {ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        private static void ListenLoop()
        {
            while (true)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    server = new NamedPipeServerStream(
                        PipeName, PipeDirection.InOut,
                        NamedPipeServerStream.MaxAllowedServerInstances,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                    server.WaitForConnection();
                    // 立刻回到循环再挂一个监听实例：快速连续「打开方式」两本书时，
                    // 第二次连接不必等第一次的消息处理完。
                    var connected = server;
                    server = null;
                    ThreadPool.QueueUserWorkItem(_ =>
                        App.ObserveTask(HandleClientAsync(connected), "ActivationPipe.HandleClient"));
                }
                catch (Exception ex)
                {
                    // 任何异常都不能让监听线程退出，但要留下日志，否则「打开方式」
                    // 永久失效时完全无法诊断。
                    server?.Dispose();
                    // 管道名被占用 / 权限异常会持续重建失败：抽样记日志，别把 trace.log 刷爆。
                    if (Interlocked.Increment(ref _listenErrors) % 50 == 1)
                        App.Trace($"ActivationPipe listen error: {ex.GetType().Name}: {ex.Message}");
                    try { Thread.Sleep(200); } catch { }
                }
            }
        }

        private static async Task HandleClientAsync(NamedPipeServerStream server)
        {
            // 半开客户端（连上后既不发空行也不关闭）原先会让 ReadLine 永久阻塞，
            // 持续占用线程池工作项与管道实例，直到「打开方式」彻底失效。
            const int ReadTimeoutMs = 15000;
            const int WriteTimeoutMs = 5000;
            using (server)
            {
                bool accepted = false;
                try
                {
                    var paths = new List<string>(2);
                    bool oversized = false;
                    using (var readTimeout = new CancellationTokenSource(ReadTimeoutMs))
                    using (var reader = new StreamReader(server, Encoding.UTF8,
                               detectEncodingFromByteOrderMarks: false,
                               bufferSize: 1024, leaveOpen: true))
                    {
                        const int MaxPathsPerMessage = 64;
                        const int MaxPathChars = 32 * 1024;
                        while (true)
                        {
                            string? line;
                            try
                            {
                                line = await reader.ReadLineAsync(readTimeout.Token).ConfigureAwait(false);
                            }
                            catch (OperationCanceledException)
                            {
                                App.Trace("ActivationPipe: client read timed out");
                                return; // finally 仍会写失败回执，避免客户端空等
                            }
                            if (line == null) break;
                            line = line.Trim();
                            if (line.Length == 0) break; // 空行 = 消息结束
                            // 异常客户端可以持续写行或发超长行，让 paths 无上限增长：
                            // 超限就拒绝整批（回执 0，发起方给出明确提示），不影响正常的
                            // 「打开方式」消息（通常 1 条、几百字符）。
                            if (line.Length > MaxPathChars || paths.Count >= MaxPathsPerMessage)
                            {
                                oversized = true;
                                break;
                            }
                            paths.Add(line);
                        }
                    }
                    if (oversized)
                        App.Trace("ActivationPipe: oversized activation message rejected");
                    else if (paths.Count > 0)
                    {
                        Func<IReadOnlyList<string>, CancellationToken, Task<bool>>? handler;
                        lock (Gate) handler = _handler;
                        if (handler != null)
                        {
                            // 必须等真正打开完成再回执；超时则取消底层打开，
                            // 避免“已提示失败后又突然跳进阅读器”。
                            using var handlerCts = new CancellationTokenSource();
                            try
                            {
                                accepted = await handler(paths, handlerCts.Token)
                                    .WaitAsync(HandlerTimeout);
                            }
                            catch (TimeoutException)
                            {
                                handlerCts.Cancel();
                                App.Trace("ActivationPipe: handler timed out; underlying open canceled");
                                accepted = false;
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    App.Trace($"ActivationPipe client failed: {ex.GetType().Name}: {ex.Message}");
                }
                finally
                {
                    // 读超时、handler 异常等分支也必须给出明确回执；
                    // 否则 secondary 进程只能等满 90 秒超时才提示失败。
                    try
                    {
                        using var writeTimeout = new CancellationTokenSource(WriteTimeoutMs);
                        await server.WriteAsync(new[] { accepted ? (byte)1 : (byte)0 }, writeTimeout.Token)
                            .ConfigureAwait(false);
                        await server.FlushAsync(writeTimeout.Token).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"ActivationPipe ack failed: {ex.GetType().Name}: {ex.Message}");
                    }
                }
            }
        }
    }
}
