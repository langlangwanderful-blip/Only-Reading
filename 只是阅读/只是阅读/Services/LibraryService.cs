using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;
using 只是阅读.Models;

namespace 只是阅读.Services
{
    /// <summary>书库持久化服务：书籍文件复制到本地目录，元数据保存为 JSON。</summary>
    public static class LibraryService
    {
        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            // 缩进只影响可读性，却让整库 JSON 体积与序列化 CPU 增加三到五成。
            // 读取与容错恢复都走 JsonSerializer / JsonDocument，不依赖换行，
            // 历史带缩进的文件照常可读；这里只改写出格式，数据字段完全不变。
            WriteIndented = false,
            // 默认编码器把每个非 ASCII 字符写成 \uXXXX（6 字节）：书库元数据里的书名、
            // 作者、页首锚点片段几乎全是中文，实测 library.json 中非 ASCII 字符占比为零、
            // 全部是转义序列，整库 JSON 与 .bak 各被放大一倍。
            // 这份 JSON 只被本地 JsonSerializer 读回，从不嵌入 HTML/JS，
            // 因此放宽转义没有注入面；旧文件里的 \uXXXX 仍能正常反序列化（向后兼容）。
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            PropertyNameCaseInsensitive = true,
            AllowTrailingCommas = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            // 旧数据/手工编辑可能把数字写成字符串；只放宽「读」，不放宽写
            //（AllowNamedFloatingPointLiterals 会把 NaN 写进磁盘，反而制造坏数据）
            NumberHandling = JsonNumberHandling.AllowReadingFromString
        };

        /// <summary>Books 集合成员发生变化时自增。写盘快照是在 SaveGate 之外取的，
        /// 持锁后必须校验版本号，否则旧快照会后写覆盖新状态。</summary>
        private static long _revision;
        /// <summary>已从书库移除的 Id：后台 sizes.json 写盘不得为已删的书重建目录/文件。</summary>
        private static readonly ConcurrentDictionary<string, byte> RemovedBookIds =
            new(StringComparer.OrdinalIgnoreCase);
        /// <summary>每本书一个写盘门：sizes.json 的读-合并-写必须串形。</summary>
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> ImageSizesGates =
            new(StringComparer.OrdinalIgnoreCase);
        private const int MaxPersistedImageSizes = 4000;

        static LibraryService()
        {
            Books.CollectionChanged += (_, e) =>
            {
                Interlocked.Increment(ref _revision);
                if (e.OldItems == null) return;
                if (e.Action != NotifyCollectionChangedAction.Remove &&
                    e.Action != NotifyCollectionChangedAction.Replace) return;
                foreach (var item in e.OldItems)
                    if (item is LibraryBook old && !string.IsNullOrEmpty(old.Id))
                    {
                        MarkBookRemoved(old.Id);
                        // sizes.json 的写盘门按书保留：书已删除时移除，避免书库
                        // 长期增删后遗留大量永不使用的 SemaphoreSlim。
                        // 不 Dispose：可能仍有在途写盘持有引用并即将 Release。
                        ImageSizesGates.TryRemove(old.Id, out var removedGate);
                        _ = removedGate;
                    }
            };
        }

        /// <summary>RemovedBookIds 只用于阻止后台写盘给已删的书重建目录，
        /// 不需要永久保留。用插入顺序队列维护近似上限，避免长期运行/大量删书时无界增长。</summary>
        private const int MaxRemovedBookIds = 256;
        private static readonly Queue<string> RemovedBookIdOrder = new();
        private static readonly object RemovedBookGate = new();

        private static void MarkBookRemoved(string id)
        {
            RemovedBookIds.TryAdd(id, 0);
            lock (RemovedBookGate)
            {
                RemovedBookIdOrder.Enqueue(id);
                while (RemovedBookIdOrder.Count > MaxRemovedBookIds)
                    RemovedBookIds.TryRemove(RemovedBookIdOrder.Dequeue(), out _);
            }
        }

        /// <summary>导入回滚时撤销“已删除”标记，同时从顺序队列移除，
        /// 避免残留条目占满 256 个名额、把仍需要保护的已删 Id 提前挤出去。</summary>
        private static void UnmarkBookRemoved(string id)
        {
            RemovedBookIds.TryRemove(id, out _);
            lock (RemovedBookGate)
            {
                if (RemovedBookIdOrder.Count == 0) return;
                var kept = RemovedBookIdOrder
                    .Where(x => !string.Equals(x, id, StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                RemovedBookIdOrder.Clear();
                foreach (var x in kept) RemovedBookIdOrder.Enqueue(x);
            }
        }

        /// <summary>串行化所有写盘操作，避免并发写同一文件造成 IOException 或内容截断。</summary>
        private static readonly SemaphoreSlim SaveGate = new(1, 1);
        /// <summary>串行化书库加载：文件激活首启时 App 与书库页可能同时触发加载，
        /// 并发执行 Clear/Add 会使同一本书在集合中出现两次</summary>
        private static readonly SemaphoreSlim LoadGate = new(1, 1);
        /// <summary>导入去重串行化：来源路径检查与真正导入必须在同一临界区，
        /// 否则两个并发同路径导入都会先看到“不存在”再各复制一份。</summary>
        private static readonly SemaphoreSlim ImportGate = new(1, 1);
        private static CancellationTokenSource? _debounceCts;
        /// <summary>写盘代次：元数据重建 / 重新加载会在 SaveGate 内递增；
        /// 在此之前取好快照的防抖保存若代次变化必须放弃，避免旧快照在禁令解除后写盘。</summary>
        private static long _saveEpoch;

        private static void BumpSaveEpoch()
        {
            long current;
            do
            {
                current = Volatile.Read(ref _saveEpoch);
            }
            while (Interlocked.CompareExchange(ref _saveEpoch, current + 1, current) != current);
        }
        /// <summary>本次会话的元数据读取失败过：此时禁止任何回写（含退出前冲刷），
        /// 否则会用内存里的空/残缺集合覆盖用户原文件。</summary>
        private static volatile bool _metadataCorrupted;
        /// <summary>磁盘元数据无法作为完整书库使用（完全不可读或部分条目可恢复）：
        /// 用户通过重新导入显式选择重建时，才隔离旧文件并解除写盘禁令。</summary>
        private static volatile bool _metadataUnreadable;
        /// <summary>重建已解除写盘禁令但首次保存尚未成功；失败时必须恢复禁令。</summary>
        private static bool _metadataRebuildInProgress;

        /// <summary>书库元数据只能部分恢复：本次会话禁止写盘，用户需要明确知晓
        /// 进度/书签不会落盘，可通过重新导入触发重建。</summary>
        public static bool IsLibraryMetadataDegraded =>
            _metadataCorrupted || _metadataUnreadable;
        /// <summary>退出冲刷期间在 UI 线程取好的一致快照：后台保存直接复用它，
        /// 避免关窗时为了枚举 Books 再切回已被同步等待占住的 UI 线程而互等超时。</summary>
        private static List<LibraryBook>? _exitSnapshot;
        /// <summary>退出快照对应的序号，供后台保存复用时参与新旧判断。</summary>
        private static long _exitSnapshotId;
        /// <summary>窗口已关闭、退出冲刷进行中：后台保存必须放弃写入，
        /// 否则会拿关闭前取的旧快照覆盖退出时写下的最新进度。
        /// 新窗口创建时由 <see cref="ResumeSavesAfterExit"/> 复位。</summary>
        private static bool _exitFlushRequested;
        /// <summary>快照序号：每次在 UI 线程完成一次枚举就递增。序号越大，
        /// 快照越新；写盘时用它阻止旧快照后写覆盖新进度。</summary>
        private static long _snapshotSequence;
        /// <summary>已经成功写盘的最大快照序号（CAS 只增不减）。</summary>
        private static long _lastWrittenSnapshotId;

        private static string RootFolder => StorageService.LibraryRoot;

        private static string MetaFile => Path.Combine(RootFolder, "library.json");
        /// <summary>启动预热用：只读取元数据中的封面路径，不必等整库反序列化完成。</summary>
        internal static string MetadataPath => MetaFile;
        /// <summary>上一版元数据备份：主文件被写坏/掉电截断时用它恢复整库，
        /// 否则用户会看到「书库被清空」而书籍文件全成孤儿。</summary>
        private static string BackupFile => MetaFile + ".bak";

        public static ObservableCollection<LibraryBook> Books { get; } = new();

        /// <summary>本会话是否已读过一次书库元数据。1 = 已加载（内容以内存集合为准）。</summary>
        private static int _loaded;

        /// <summary>书库元数据是否已在本会话载入（导入/删除等操作会实时维护内存集合）。</summary>
        public static bool IsLoaded => Volatile.Read(ref _loaded) == 1;

        /// <summary>
        /// 确保书库只在本会话载入一次：从阅读器退回书架、或书库页被重建时直接复用内存集合。
        /// 每次返回都调用 <see cref="LoadAsync"/> 会把几 MB 的 library.json（含每本书的
        /// 图片尺寸表）重新读盘、反序列化、归一化并重建整个 ObservableCollection——
        /// 书架容器与封面位图因此全部重建，是"退回书架卡一下、内存不降"的主要来源。
        /// </summary>
        public static async Task EnsureLoadedAsync()
        {
            if (Volatile.Read(ref _loaded) == 1) return;
            await LoadAsync();
        }

        /// <summary>正在导入中的书籍 Id：目录已建、book.epub 已写入，但尚未插入
        /// <see cref="Books"/>。孤儿清扫必须跳过它们，否则会把正在导入的书删掉。</summary>
        private static readonly HashSet<string> PendingImportIds =
            new(StringComparer.OrdinalIgnoreCase);
        private static readonly object PendingImportGate = new();

        public static async Task LoadAsync()
        {
            await LoadGate.WaitAsync();
            bool needBackfill = false;
            bool metadataCorrupted = false;
            bool partialRecovery = false;
            bool needRewrite = false;
            bool clearBooks = false;
            List<LibraryBook>? validated = null;
            try
            {
                // 拿到 LoadGate 后必须二次检查：冷启动时 App 文件激活与书库页会同时
                // 进入这里；不检查就会重读一次磁盘并重建全部 LibraryBook 实例，
                // 让阅读页/书库页正在引用的对象变成孤儿（进度再也不会被写盘）。
                if (Volatile.Read(ref _loaded) == 1) return;
                // 读入 + 替换内存集合期间也要与写盘互斥：否则可能在 SaveAsync 写新数据的
                // 同一时刻读到旧文件，随后一次防抖保存反过来用内存里的旧进度覆盖新进度。
                await SaveGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    // 写盘禁令的复位必须在 SaveGate 内：拿到写锁即说明此刻没有在途的
                    // 防抖保存，复位后才不会有旧快照趁机覆盖刚被隔离的损坏文件。
                    _metadataCorrupted = false;
                    _metadataUnreadable = false;
                    BumpSaveEpoch();
                    if (!File.Exists(MetaFile) && !File.Exists(BackupFile))
                    {
                        // 两个元数据文件都消失时，不能清空本会话已导入/已读的内存集合：
                        // 否则紧接着的任意一次保存都会把书库写成 []。仅冷启动（内存为空）
                        // 才允许清空；内存非空时保留集合，出锁后立即重建文件。
                        if (Books.Count == 0)
                        {
                            clearBooks = true;
                            // 损坏文件已被隔离、磁盘上不再有用户数据可覆盖：
                            // 解除本会话的写盘禁令，让用户能通过重新导入恢复书库。
                            _metadataCorrupted = false;
                            metadataCorrupted = false;
                        }
                        else needRewrite = true;
                    }
                    else
                    {
                        var meta = await ReadMetaListAsync().ConfigureAwait(false);
                        var parsed = meta.Books;
                        partialRecovery = meta.Partial;
                        if (partialRecovery)
                        {
                            // 只恢复了部分条目：残缺集合仅供本次会话展示。必须禁止回写
                            //（否则用残缺列表覆盖 library.json）和孤儿目录清扫
                            //（否则被跳过书籍的 book.epub 会被当成孤儿递归删除）。
                            // 原文件保持不动，用户可自行修复或从 .bak 恢复；
                            // 若选择重新导入，TryBeginMetadataRebuildForImportAsync 会
                            // 隔离旧文件并以新导入的书重建，避免残缺集合永久堵死写盘。
                            metadataCorrupted = true;
                            _metadataCorrupted = true;
                            _metadataUnreadable = true;
                            BumpSaveEpoch();
                            App.Trace("LibraryService: library.json 仅部分可恢复；" +
                                      "本次会话禁止写盘与孤儿清扫，重新导入可重建书库");
                        }
                        // 先完整校验 / 归一化到临时列表：解析或归一化中途失败时
                        // 内存集合保持原样，绝不能用残缺集合回写覆盖用户数据。
                        // 归一化（逐本字符串兜底）与排序都是纯 CPU 工作：书库大、
                        // 每本书又带图片尺寸表时可达数 MB，必须放在线程池，
                        // 否则冷启动/外部激活时会在 UI 线程上顿住整个窗口。
                        validated = await Task.Run(() =>
                        {
                            var list = new List<LibraryBook>(parsed.Count);
                            foreach (var b in parsed)
                            {
                                if (b is null) continue;
                                list.Add(NormalizeBook(b));
                            }
                            // 最近阅读 / 最近加入的书排在最前（统一使用“最近活动时间”排序）
                            return list.OrderByDescending(EffectiveTime).ToList();

                            static DateTime EffectiveTime(LibraryBook b) =>
                                b.LastReadAt > b.AddedAt ? b.LastReadAt : b.AddedAt;
                        }).ConfigureAwait(false);
                        // Books 是 UI 绑定集合，替换必须在 UI 线程；但绝不能在
                        // 持有 SaveGate 时等待 UI，否则关窗同步冲刷会与之互等。
                        // 这里只保存结果，出锁后再由 RunOnUiThreadForBooksAsync 替换。
                        // 部分恢复时不要触发哈希回填：它会请求写盘，而残缺集合
                        // 绝不能被写回 library.json。
                        needBackfill = !partialRecovery;
                    }
                }
                catch (Exception ex)
                {
                    // 元数据损坏（主文件与 .bak 都读不出来）：保留内存集合、禁止本次写盘，
                    // 并用唯一文件名备份原文件——绝不拿残缺集合回写覆盖用户数据
                    metadataCorrupted = true;
                    _metadataCorrupted = true;
                    _metadataUnreadable = true;
                    App.Trace($"LibraryService.Load failed: " +
                              $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                    // 隔离主文件，但保留 .bak 供下次启动尝试；完全损坏后的重建入口
                    // 在 TryBeginMetadataRebuildForImportAsync 中处理。
                    QuarantineCorruptedMetadataFile(MetaFile);
                }
                finally
                {
                    SaveGate.Release();
                }
                // 写锁已释放，再在 UI 线程替换集合；若窗口正在关闭导致调度失败，
                // 本次加载不提交内存集合，避免把 UI 绑定集合改到无窗口的线程上。
                if (validated != null)
                {
                    var swapped = await RunOnUiThreadForBooksAsync(() =>
                    {
                        Books.Clear();
                        foreach (var b in validated) Books.Add(b);
                    }).ConfigureAwait(false);
                    if (!swapped) return;
                }
                else if (clearBooks)
                {
                    if (!await RunOnUiThreadForBooksAsync(() => Books.Clear()).ConfigureAwait(false))
                        return;
                }
                // 哈希回填要读整本书文件（一本书几十到几百 MB），绝不能挡在书库首屏前面：
                // 只在线程池里逐个补算，补齐后再统一落盘。对象快照在 UI 线程取好，
                // 后台不再枚举绑定到书架的集合。
                if (needBackfill)
                {
                    var pending = new List<LibraryBook>();
                    await RunOnUiThreadForBooksAsync(() =>
                    {
                        foreach (var b in Books)
                            if (string.IsNullOrEmpty(b.ContentHash)) pending.Add(b);
                    }).ConfigureAwait(false);
                    if (pending.Count > 0) StartHashBackfill(pending);
                }
                // 只在 LoadGate 内置位：后续调用拿到锁会立即返回，不会再用磁盘
                // 旧数据重建内存集合。部分恢复也必须置位，否则每次 EnsureLoadedAsync
                // 都会重读并重建 Books，让书库页 / 阅读页正在引用的实例变成孤儿；
                // 写盘禁令由 _metadataCorrupted 独立保持。完全损坏时保持未加载状态，
                // 下次 EnsureLoadedAsync 会重试，可从 .bak 恢复或让书库重建。
                if (!metadataCorrupted || partialRecovery) Volatile.Write(ref _loaded, 1);
            }
            finally
            {
                LoadGate.Release();
            }
            // 元数据不完整时禁止一切自动清理 / 回写：此时内存里的 Books 缺了书，
            // 任何「按当前书库」的清扫都会把那些书的目录当成孤儿删掉。
            if (!metadataCorrupted)
            {
                // 两个元数据文件都丢失但内存里还有书：先重建文件，
                // 否则下次启动（或任何一次并发写盘）都会把书架当成空库
                if (needRewrite && !await SaveVerifiedAsync())
                    App.Trace("LibraryService: 元数据丢失后的重建写盘失败，启动维护继续但下次启动会重试");
                // 书库集合是可观察集合，只能在 UI 线程枚举；所有后台磁盘维护
                // 共用这一份快照，不能在 Task.Run 里直接访问 LibraryService.Books。
                var liveIds = SnapshotBookIds();
                var liveIdSet = liveIds == null
                    ? null
                    : new HashSet<string>(liveIds, StringComparer.OrdinalIgnoreCase);

                // 路径修正 / 旧缓存迁移 / 残留目录清理都不是首屏前置条件：
                // 放到后台串行执行，冷启动不再等这些逐本磁盘探测。
                if (liveIds != null)
                {
                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            if (await StorageService.RepairBookPathsAsync() &&
                                !await SaveVerifiedAsync())
                                App.Trace("LibraryService: 路径修复后的元数据写盘失败");
                            await StorageService.UpgradeLegacyCustomLayoutAsync(liveIds);
                            await StorageService.CleanupPendingRootsAsync(liveIds);
                        }
                        catch (Exception ex)
                        {
                            App.Trace($"LibraryService startup maintenance failed: {ex.Message}");
                        }
                    });
                }
                if (liveIdSet != null)
                {
                    // 孤儿书籍目录清扫（删书失败 / 导入中断遗留）：后台执行，不阻塞书库首屏。
                    // 书库为空同样要跑：它内部先清理写盘中断留下的 library.json.*.tmp 与
                    // 多余的 .corrupted-*.json，再按 ids.Count == 0 直接返回，不会误删目录。
                    _ = Task.Run(() => SweepOrphanDirectories(liveIdSet));
                }
            }
        }

        /// <summary>读取元数据：优先完整反序列化主文件，其次回退上一版 .bak。
        /// 只有两者都无法完整解析时，才用「逐条跳过坏条目」的残缺列表兜底，
        /// 并返回 Partial=true，让上层禁止写盘与孤儿目录清扫（残缺列表不能冒充完整书库）。</summary>
        private static async Task<(List<LibraryBook> Books, bool Partial)> ReadMetaListAsync()
        {
            Exception? primaryError = null;
            List<LibraryBook>? partial = null;
            for (int i = 0; i < 2; i++)
            {
                var path = i == 0 ? MetaFile : BackupFile;
                if (!File.Exists(path)) continue;
                try
                {
                    // ConfigureAwait(false)：读文件之后的 JSON 反序列化是纯 CPU 工作，
                    // 回到 UI 线程做会在大书库（library.json 数 MB）上挡住首帧
                    var json = await File.ReadAllTextAsync(path).ConfigureAwait(false);
                    List<LibraryBook>? parsed;
                    try
                    {
                        parsed = JsonSerializer.Deserialize<List<LibraryBook>>(json, JsonOptions);
                    }
                    catch (JsonException)
                    {
                        // 单个坏条目（字段类型不符、旧版本残留）不该让整库被隔离成空：
                        // 先记下可恢复的条目，再继续尝试 .bak；上一版往往是完整的。
                        var recovered = DeserializeTolerant(json, path);
                        if (recovered.Count > 0 &&
                            (partial == null || recovered.Count > partial.Count))
                            partial = recovered;
                        primaryError ??= new JsonException(
                            $"{Path.GetFileName(path)} 含无法反序列化的书籍条目");
                        continue;
                    }
                    if (parsed == null) continue;
                    if (i > 0)
                        App.Trace("LibraryService: metadata recovered from library.json.bak");
                    return (parsed, false);
                }
                catch (Exception ex)
                {
                    primaryError ??= ex;
                    App.Trace($"LibraryService: metadata unreadable at {Path.GetFileName(path)} " +
                              $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                }
            }
            if (partial is { Count: > 0 })
            {
                App.Trace("LibraryService: 主文件与 .bak 都只能部分恢复；" +
                          "保留残缺列表供展示，禁用写盘与孤儿清扫");
                return (partial, true);
            }
            throw primaryError ?? new FileNotFoundException("元数据文件缺失", MetaFile);
        }

        /// <summary>把彻底损坏的元数据文件改名隔离；失败只记日志，不动调用方流程。</summary>
        private static void QuarantineCorruptedMetadataFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return;
                var quarantined = path +
                    $".corrupted-{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid():N}.json";
                File.Move(path, quarantined, overwrite: false);
                App.Trace($"LibraryService: quarantined {Path.GetFileName(path)} -> " +
                          Path.GetFileName(quarantined));
            }
            catch (Exception ex)
            {
                App.Trace($"LibraryService: quarantine {Path.GetFileName(path)} failed: {ex.Message}");
            }
        }

        /// <summary>重建前先把损坏的旧文件复制一份留档，但不删除原文件：
        /// 首次写盘失败时原文件仍在，下次启动不会变成“无 library.json”的空库。</summary>
        private static void BackupCorruptedMetadataForRebuild()
        {
            foreach (var path in new[] { MetaFile, BackupFile })
            {
                try
                {
                    if (!File.Exists(path)) continue;
                    var backup = path +
                        $".corrupted-{DateTime.Now:yyyyMMddHHmmss}-{Guid.NewGuid():N}.json";
                    File.Copy(path, backup, overwrite: false);
                    App.Trace($"LibraryService: backed up corrupted " +
                              $"{Path.GetFileName(path)} -> {Path.GetFileName(backup)}");
                }
                catch (Exception ex)
                {
                    App.Trace($"LibraryService: backup corrupted {Path.GetFileName(path)} failed: {ex.Message}");
                }
            }
        }

        /// <summary>彻底损坏后的重建出口：在导入已准备好、即将提交时调用。
        /// 状态检查与解除禁令必须在同一 SaveGate 临界区内；旧文件只复制留档、不删除，
        /// 首次写盘失败时 ImportAsync 会恢复禁令，原文件仍在，不会变成无元数据的空库。</summary>
        private static async Task<bool> TryBeginMetadataRebuildForImportAsync()
        {
            // 快速路径：正常书库不需要写锁，避免每次导入都串行化。
            if (!_metadataUnreadable) return true;
            await SaveGate.WaitAsync().ConfigureAwait(false);
            try
            {
                // 二次检查：等锁期间另一次 LoadAsync 可能已从 .bak 完整恢复。
                if (!_metadataUnreadable) return true;
                CancelPendingSave(clear: false);
                BackupCorruptedMetadataForRebuild();
                BumpSaveEpoch();
                _metadataCorrupted = false;
                _metadataUnreadable = false;
                _metadataRebuildInProgress = true;
                Volatile.Write(ref _loaded, 1);
                App.Trace("LibraryService: rebuilding library from imported books; " +
                          "old corrupted metadata kept until first save succeeds");
                return true;
            }
            finally
            {
                SaveGate.Release();
            }
        }

        /// <summary>首次重建保存成功后调用：清掉重建中标记。</summary>
        private static void CompleteMetadataRebuild()
        {
            if (!_metadataRebuildInProgress) return;
            _metadataRebuildInProgress = false;
            App.Trace("LibraryService: metadata rebuild committed");
        }

        /// <summary>重建保存失败时恢复写盘禁令，保留磁盘上的旧文件。</summary>
        private static void AbortMetadataRebuild()
        {
            if (!_metadataRebuildInProgress) return;
            _metadataRebuildInProgress = false;
            _metadataCorrupted = true;
            _metadataUnreadable = true;
            App.Trace("LibraryService: metadata rebuild failed; write ban restored");
        }

        /// <summary>整份反序列化失败时的逐条兜底：坏条目跳过，可恢复的书全部保留。
        /// 整份 JSON 都无法解析时返回空列表而不是抛异常，让 ReadMetaListAsync 继续尝试 .bak。</summary>
        private static List<LibraryBook> DeserializeTolerant(string json, string path)
        {
            var list = new List<LibraryBook>();
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
                {
                    AllowTrailingCommas = true,
                    CommentHandling = JsonCommentHandling.Skip
                });
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    App.Trace($"LibraryService: {Path.GetFileName(path)} 根节点不是数组，跳过逐条恢复");
                    return list;
                }
                foreach (var el in doc.RootElement.EnumerateArray())
                {
                    try
                    {
                        var book = el.Deserialize<LibraryBook>(JsonOptions);
                        if (book != null) list.Add(book);
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"LibraryService: skipped corrupt book entry in " +
                                  $"{Path.GetFileName(path)}: {ex.Message}");
                    }
                }
            }
            catch (JsonException ex)
            {
                App.Trace($"LibraryService: {Path.GetFileName(path)} 无法做逐条恢复: {ex.Message}");
                return list;
            }
            return list;
        }

        /// <summary>取书库快照：ObservableCollection 不能在后台线程被枚举
        ///（UI 线程可能同时 Insert/Remove，会抛 InvalidOperationException 让写盘静默失败）。
        /// 调用方已在 UI 线程时直接取；否则切到 UI 线程取一次，最多等 5 秒。
        /// 超时由调用方重试，不能把一次繁忙直接当成“放弃保存”。</summary>
        /// <returns>一致快照；取不到时返回 <c>null</c>。调用方必须据此中止写盘——
        /// 绝不能退化成空列表，否则会把整库元数据覆盖成 <c>[]</c>。</returns>
        private static List<LibraryBook>? SnapshotBooks(out long snapshotId)
        {
            snapshotId = 0;
            var dq = App.MainWindowInstance?.DispatcherQueue;
            if (dq != null && !dq.HasThreadAccess)
            {
                // 关窗冲刷正同步等 SaveGate：此时绝不能再反过来等 UI 线程取快照，
                // 否则两边互等 2 秒、最后一次进度直接丢失。
                var exitSnapshot = Volatile.Read(ref _exitSnapshot);
                if (exitSnapshot != null)
                {
                    snapshotId = Volatile.Read(ref _exitSnapshotId);
                    return exitSnapshot;
                }
                List<LibraryBook>? snapshot = null;
                long capturedId = 0;
                var done = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                if (dq.TryEnqueue(() =>
                    {
                        try { snapshot = SnapshotOnUiThread(out capturedId); }
                        catch (Exception ex)
                        {
                            App.Trace($"LibraryService.SnapshotBooks: UI snapshot failed: {ex.Message}");
                        }
                        done.TrySetResult(true);
                    }))
                {
                    try { done.Task.Wait(5000); }
                    catch (Exception ex)
                    {
                        App.Trace($"LibraryService.SnapshotBooks: UI wait failed: {ex.Message}");
                    }
                }
                snapshotId = capturedId;
                return snapshot;
            }
            try { return SnapshotOnUiThread(out snapshotId); }
            catch (InvalidOperationException) { return null; }
        }

        /// <summary>在 UI 线程逐本深拷贝出独立快照：序列化在线程池进行，若直接枚举
        /// 原对象，UI 线程同时翻页（写 LastPageIndex/ProgressPercent）或增删书签会让
        /// 枚举抛 InvalidOperationException，被写盘的 catch 吞掉后进度就静默丢了；
        /// 即便不抛，也可能写出撕裂的中间值。快照不携带事件订阅，只含持久化字段。
        /// 序号在枚举完成后分配，保证“序号大 = 枚举时状态不旧于序号小的快照”。</summary>
        private static List<LibraryBook> SnapshotOnUiThread(out long snapshotId)
        {
            var list = Books.Select(b => b.CreateSnapshot()).ToList();
            snapshotId = Interlocked.Increment(ref _snapshotSequence);
            return list;
        }

        /// <summary>标记某快照已写盘（或已被退出冲刷取代）。CAS 只增不减，
        /// 避免并发路径把“已写入序号”回退，导致旧快照重新获得写盘资格。</summary>
        private static void MarkSnapshotWritten(long snapshotId)
        {
            if (snapshotId <= 0) return;
            long current;
            do
            {
                current = Volatile.Read(ref _lastWrittenSnapshotId);
                if (current >= snapshotId) return;
            }
            while (Interlocked.CompareExchange(
                       ref _lastWrittenSnapshotId, snapshotId, current) != current);
        }

        /// <summary>取书库 ID 快照：给后台磁盘清扫用（只需要 Id，不必深拷贝整库元数据）。
        /// 与 <see cref="SnapshotBooks"/> 同一口径——调用方不在 UI 线程时切过去取一次，
        /// 最多等 2 秒；返回 <c>null</c> 表示取不到一致快照，调用方必须跳过清理。</summary>
        private static List<string>? SnapshotBookIds()
        {
            var dq = App.MainWindowInstance?.DispatcherQueue;
            // 没有窗口时没有可证明一致的 UI 上下文：宁可跳过清理，也不能在
            // 线程池直接枚举绑定到书架的 ObservableCollection。
            if (dq == null) return null;
            if (!dq.HasThreadAccess)
            {
                List<string>? ids = null;
                var done = new TaskCompletionSource<bool>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                if (dq.TryEnqueue(() =>
                    {
                        try { ids = CollectIdsOnUiThread(); }
                        catch (Exception ex)
                        {
                            App.Trace($"LibraryService.SnapshotBookIds: UI snapshot failed: {ex.Message}");
                        }
                        done.TrySetResult(true);
                    }))
                {
                    try { done.Task.Wait(2000); }
                    catch (Exception ex)
                    {
                        App.Trace($"LibraryService.SnapshotBookIds: UI wait failed: {ex.Message}");
                    }
                }
                return ids;
            }
            try { return CollectIdsOnUiThread(); }
            catch (InvalidOperationException) { return null; }
        }

        /// <summary>把必须在 UI 线程完成的 Books 集合替换调度回 UI 线程；
        /// 无窗口时当前线程即为唯一合法线程。超时返回 false，调用方放弃本次替换。</summary>
        internal static async Task<bool> RunOnUiThreadForBooksAsync(Action action)
        {
            var dq = App.MainWindowInstance?.DispatcherQueue;
            if (dq == null || dq.HasThreadAccess)
            {
                action();
                return true;
            }
            var tcs = new TaskCompletionSource<bool>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (!dq.TryEnqueue(() =>
                {
                    try { action(); tcs.TrySetResult(true); }
                    catch (Exception ex)
                    {
                        App.Trace($"LibraryService UI books update failed: {ex.Message}");
                        tcs.TrySetResult(false);
                    }
                }))
                return false;
            try { return await tcs.Task.WaitAsync(TimeSpan.FromSeconds(2)); }
            catch (TimeoutException) { return false; }
        }

        private static List<string> CollectIdsOnUiThread()
        {
            var ids = new List<string>(Books.Count);
            foreach (var b in Books)
                if (!string.IsNullOrEmpty(b.Id)) ids.Add(b.Id);
            return ids;
        }

        /// <summary>临时文件 → 主文件的原子替换，并保留上一版为 .bak。
        /// 失败时退回 File.Move（至少不会留下半截文件）。</summary>
        private static void ReplaceAtomically(string tmp)
        {
            if (File.Exists(MetaFile))
            {
                try
                {
                    File.Replace(tmp, MetaFile, BackupFile, ignoreMetadataErrors: true);
                    return;
                }
                catch (Exception ex)
                {
                    App.Trace($"LibraryService.Replace failed, fallback to move: " +
                              $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                }
            }
            // File.Replace 不可用时至少手工保留上一版：直接 Move 会让 .bak
            // 停留在更早的版本，主文件损坏后回退点不是「上一版」。
            if (File.Exists(MetaFile))
            {
                try { File.Copy(MetaFile, BackupFile, overwrite: true); }
                catch (Exception ex)
                {
                    App.Trace($"LibraryService.Replace backup copy failed: " +
                              $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                }
            }
            File.Move(tmp, MetaFile, overwrite: true);
        }

        /// <summary>归一化外部持久化数据：null 字符串 / 集合、非法 Id、NaN 与越界数值
        /// 全部在替换内存集合之前处理，避免损坏的 library.json 在读、写路径上造成崩溃或破坏。</summary>
        private static LibraryBook NormalizeBook(LibraryBook b)
        {
            // 目录迁移会把 Id 拼进 Directory.Delete 路径，只接受合法 GUID 格式。
            // 换 Id 时把书籍目录一起改名，否则 FilePath 指向旧目录、删书时也删不掉。
            if (!StorageService.IsSafeBookId(b.Id ?? ""))
            {
                var oldId = b.Id ?? "";
                var newId = Guid.NewGuid().ToString("N");
                var migrated = false;
                if (oldId.Length > 0 &&
                    oldId.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 &&
                    oldId is not ("." or ".."))
                {
                    var oldDir = Path.Combine(RootFolder, oldId);
                    var newDir = Path.Combine(RootFolder, newId);
                    try
                    {
                        if (Directory.Exists(oldDir))
                        {
                            if (!Directory.Exists(newDir)) Directory.Move(oldDir, newDir);
                            if (!string.IsNullOrEmpty(b.FilePath))
                                b.FilePath = Path.Combine(newDir, Path.GetFileName(b.FilePath));
                            if (!string.IsNullOrEmpty(b.CoverPath))
                                b.CoverPath = Path.Combine(newDir, Path.GetFileName(b.CoverPath));
                            // 只有目录确实迁移成功才换 Id：否则 FilePath 仍指向旧目录，
                            // 换 Id 会制造一条永远打不开的死链。
                            migrated = true;
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"NormalizeBook: migrate dir '{oldId}' failed: {ex.Message}");
                    }
                }
                // 迁移失败时保留原 Id：目录名虽不合规，但清扫只处理 32 位 hex 目录，
                // 不会误删它；换成新 Id 反而会制造一条永远打不开的死链。
                if (migrated || oldId.Length == 0) b.Id = newId;
            }
            b.Title = string.IsNullOrWhiteSpace(b.Title) ? "未命名" : b.Title;
            b.Author ??= "";
            b.Format = b.Format is "epub" or "txt" ? b.Format : "epub";
            b.FilePath ??= "";
            b.SourcePath ??= "";
            b.ContentHash ??= "";
            b.CoverPath ??= "";
            b.LastReadMode ??= "";

            // 三个锚点集合（虽已移出 library.json，sidecar 反序列化仍可能写 null）
            // 与 Bookmarks 同样是外部可写的 auto-property：null 时初始化器挡不住，
            // 阅读页会直接解引用而抛异常，让翻页/保存一起失败。这里统一兜底。
            b.LastPageAnchors ??= new();
            b.ChapterEndAnchors ??= new();
            b.ChapterPageAnchors ??= new();
            b.Bookmarks ??= new();
            // 与 Bookmarks 一样要剔除元素级 null：JSON 中出现 [null] 时，
            // CreateSnapshot 和阅读页恢复锚点会直接解引用而抛 NRE。
            b.ChapterEndAnchors.RemoveAll(a => a is null);
            b.ChapterPageAnchors.RemoveAll(a => a is null);
            // 元素非 null 但 JSON 显式写 "Text": null 时自动属性初始化器不生效；
            // CreateSnapshot 会原样复制到新对象，这里统一兜底为空串。
            foreach (var a in b.ChapterEndAnchors) a.Text ??= "";
            foreach (var a in b.ChapterPageAnchors) a.Text ??= "";
            b.Bookmarks.RemoveAll(x => x is null);
            // Marks/Notes 与 Bookmarks 一样来自外部可编辑 JSON：集合 setter 已挡
            // "Marks": null，但挡不住数组里的 null 元素；CreateSnapshot 会直接解引用。
            b.Marks.RemoveAll(m => m is null);
            b.Notes.RemoveAll(n => n is null);
            foreach (var m in b.Marks) m.Text ??= "";
            foreach (var bm in b.Bookmarks)
            {
                bm.Mode ??= "";
                bm.ChapterTitle ??= "";
                bm.Excerpt ??= "";
                bm.ChapterIndex = Math.Max(0, bm.ChapterIndex);
                // 页码除了下限还要有物理上限：损坏数据里的 int.MaxValue 既是
                // 「上一章末页」哨兵，也会让目标页计算溢出/把书签错置到章末。
                // 100 万页已远超任何真实章节，滚动模式的量化比例(0~1000)不受影响。
                bm.PageIndex = Math.Clamp(bm.PageIndex, 0, 1_000_000);
                if (!double.IsFinite(bm.Fraction)) bm.Fraction = -1;
                else bm.Fraction = Math.Clamp(bm.Fraction, -1, 1);
            }
            // 旧数据/手工编辑可能留下完全重复的书签：toggle 一次只删一条，
            // 表现为「点了没反应」。按定位键去重，保留列表中最新的一条。
            var seenBookmarks = new HashSet<(int Chapter, int Page, string Mode)>();
            for (int i = b.Bookmarks.Count - 1; i >= 0; i--)
            {
                var bm = b.Bookmarks[i];
                if (!seenBookmarks.Add((bm.ChapterIndex, bm.PageIndex, bm.Mode ?? "")))
                    b.Bookmarks.RemoveAt(i);
            }
            b.LastChapterIndex = Math.Max(0, b.LastChapterIndex);
            b.LastPageIndex = Math.Max(0, b.LastPageIndex);
            b.ProgressPercent = double.IsFinite(b.ProgressPercent)
                ? Math.Clamp(b.ProgressPercent, 0, 100) : 0;
            b.LastScrollFraction = double.IsFinite(b.LastScrollFraction)
                ? Math.Clamp(b.LastScrollFraction, 0, 1) : 0;
            return b;
        }

        /// <summary>书籍的“最近活动时间”：最近读过用阅读时间，否则用加入时间。</summary>
        private static DateTime ActivityOf(LibraryBook b) =>
            b.LastReadAt > b.AddedAt ? b.LastReadAt : b.AddedAt;

        /// <summary>
        /// 记录“用户刚打开了这本书”：刷新最近阅读时间并把它移到书架最前面。
        /// 必须在 UI 线程调用（<see cref="Books"/> 绑定在书架上）。
        /// 之所以要显式前移：书库元数据只在会话开始时读一次，如果不在这里调整顺序，
        /// 读者翻完一本书退回书架时看到的仍是旧顺序（最新打开的书不在第一个）。
        /// </summary>
        public static void MarkOpened(LibraryBook book)
        {
            if (book == null) return;
            book.LastReadAt = DateTime.Now;
            int index = Books.IndexOf(book);
            if (index > 0) Books.Move(index, 0);
        }

        /// <summary>
        /// 按“最近活动时间”重排书架（稳定的插入顺序，只移动位置变化的条目）：
        /// 会话内顺序由 <see cref="MarkOpened"/> 维护，这里兜住外部改动 / 旧数据 /
        /// 时钟回拨等情况，保证每次进书架看到的都是最新打开的书在前。
        /// </summary>
        public static void SortByRecentActivity()
        {
            var ordered = Books.OrderByDescending(ActivityOf).ToList();
            for (int i = 0; i < ordered.Count; i++)
            {
                if (i < Books.Count && ReferenceEquals(Books[i], ordered[i])) continue;
                int existing = Books.IndexOf(ordered[i]);
                if (existing < 0) continue;
                if (existing != i) Books.Move(existing, i);
            }
        }

        /// <summary>每本书的插图尺寸缓存文件名（放在该书目录内，不进 library.json）。</summary>
        private const string ImageSizesFileName = "sizes.json";

        private static string ImageSizesPath(LibraryBook book) =>
            Path.Combine(RootFolder, book.Id, ImageSizesFileName);

        /// <summary>
        /// 读取某本书的插图尺寸表（zip 内路径 → 宽高）。同步版给线程池调用方用
        /// （预分页、以及打开前在 Task.Run 里取种子）。只在该书被打开时读取，
        /// 书架全程不持有——原来整库所有书的尺寸表都挂在 library.json 里驻留内存。
        /// </summary>
        public static Dictionary<string, (int Width, int Height)>? LoadImageSizesSync(LibraryBook? book)
        {
            if (book == null || !StorageService.IsSafeBookId(book.Id)) return null;
            try
            {
                var path = ImageSizesPath(book);
                if (!File.Exists(path)) return null;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
                return ReadImageSizes(fs);
            }
            catch (Exception ex)
            {
                App.Trace($"LoadImageSizes failed '{book.Title}': {ex.Message}");
                return null;
            }
        }

        private static Dictionary<string, (int Width, int Height)>? ReadImageSizes(Stream stream)
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, int[]>>(stream, JsonOptions);
            return ConvertImageSizes(raw);
        }

        private static Dictionary<string, (int Width, int Height)>? ConvertImageSizes(
            Dictionary<string, int[]>? raw)
        {
            if (raw is not { Count: > 0 }) return null;
            var seed = new Dictionary<string, (int Width, int Height)>(raw.Count, StringComparer.Ordinal);
            foreach (var kv in raw)
            {
                if (kv.Value is { Length: 2 } wh && wh[0] > 0 && wh[1] > 0)
                    seed[kv.Key] = (wh[0], wh[1]);
            }
            return seed.Count > 0 ? seed : null;
        }

        /// <summary>
        /// 后台写回插图尺寸表（离页时调用）。写入量只有几十 KB 且发生在一本书
        /// 关闭的时刻，不再像原来那样让整库元数据为它反复全量重写。
        /// </summary>
        public static void SaveImageSizesInBackground(LibraryBook? book,
            Dictionary<string, int[]>? sizes)
        {
            if (book == null || sizes is null || sizes.Count == 0) return;
            if (!StorageService.IsSafeBookId(book.Id)) return;
            var id = book.Id;
            var title = book.Title;
            _ = Task.Run(async () =>
            {
                // 与数据目录迁移互斥：迁移进行中先等它完成，写盘期间根目录不会切换，
                // 避免 sizes.json 写进即将被清理的旧目录。
                using var migrationLock = await StorageService.AcquireMigrationLockAsync()
                    .ConfigureAwait(false);
                // 同一本书的多次「打开→返回」会并发触发写盘，必须串行且用唯一 tmp
                var gate = ImageSizesGates.GetOrAdd(id, _ => new SemaphoreSlim(1, 1));
                await gate.WaitAsync().ConfigureAwait(false);
                var tmp = "";
                try
                {
                    var dir = Path.Combine(RootFolder, id);
                    // 书已被删除 / 目录还没建好：不要重建目录（会变成孤儿）
                    if (!Directory.Exists(dir) || RemovedBookIds.ContainsKey(id)) return;
                    var path = Path.Combine(dir, ImageSizesFileName);
                    // 先与磁盘旧表取并集：离页快照可能只带最近几百条，整体替换会让
                    // 尺寸表每打开一次就缩水一批；新值覆盖旧值。
                    var merged = new Dictionary<string, int[]>(StringComparer.Ordinal);
                    if (File.Exists(path))
                    {
                        try
                        {
                            using var oldStream = new FileStream(path, FileMode.Open, FileAccess.Read,
                                FileShare.ReadWrite | FileShare.Delete, 64 * 1024,
                                FileOptions.SequentialScan);
                            var previous = JsonSerializer.Deserialize<Dictionary<string, int[]>>(
                                oldStream, JsonOptions);
                            if (previous != null)
                            {
                                foreach (var kv in previous)
                                    if (kv.Value is { Length: 2 } oldWh && oldWh[0] > 0 && oldWh[1] > 0)
                                        merged[kv.Key] = oldWh;
                            }
                        }
                        catch (Exception ex)
                        {
                            App.Trace($"SaveImageSizes: old sizes unreadable '{title}': {ex.Message}");
                        }
                    }
                    foreach (var kv in sizes)
                        if (kv.Value is { Length: 2 } newWh && newWh[0] > 0 && newWh[1] > 0)
                            merged[kv.Key] = newWh;
                    if (merged.Count > MaxPersistedImageSizes)
                    {
                        // 本轮新值必须优先保留：Dictionary 在未删除元素时按插入顺序枚举，
                        // 旧表条目都排在前面，直接 Take 会把刚测得的尺寸全部截掉，
                        // 大图册每次打开都要重新解压图片头，缓存永远收敛不了。
                        var trimmed = new Dictionary<string, int[]>(StringComparer.Ordinal);
                        foreach (var kv in sizes)
                            if (kv.Value is { Length: 2 } fresh && fresh[0] > 0 && fresh[1] > 0 &&
                                trimmed.Count < MaxPersistedImageSizes)
                                trimmed[kv.Key] = kv.Value;
                        foreach (var kv in merged)
                        {
                            if (trimmed.Count >= MaxPersistedImageSizes) break;
                            if (!trimmed.ContainsKey(kv.Key)) trimmed[kv.Key] = kv.Value;
                        }
                        merged = trimmed;
                    }
                    tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write,
                               FileShare.None, 64 * 1024))
                    {
                        JsonSerializer.Serialize(fs, merged, JsonOptions);
                        // 与 library.json 一致：真正落盘后再原子替换，
                        // 掉电时不会留下只写了一半的 sizes.json
                        fs.Flush(flushToDisk: true);
                    }
                    // 写盘期间书可能已被删除：此时放弃替换，绝不重建目录
                    if (!Directory.Exists(dir) || RemovedBookIds.ContainsKey(id)) return;
                    // 原子替换：写到一半崩溃也不会留下半个 JSON
                    File.Move(tmp, path, overwrite: true);
                }
                catch (Exception ex)
                {
                    App.Trace($"SaveImageSizes failed '{title}': {ex.Message}");
                }
                finally
                {
                    try { if (tmp.Length > 0 && File.Exists(tmp)) File.Delete(tmp); } catch { }
                    gate.Release();
                }
            });
        }

        #region 阅读锚点 sidecar（reading-anchors.json）

        /// <summary>每本书的阅读锚点缓存文件名：三个可重建的加速索引集合原先随
        /// library.json 全量序列化，翻页保存时开销随书库大小线性增长，现改为
        /// 只在对应书籍目录内读写（与 sizes.json 同一思路）。</summary>
        private const string ReadingAnchorsFileName = "reading-anchors.json";

        /// <summary>reading-anchors.json 的持久化结构：字段与 LibraryBook 中带
        /// [JsonIgnore] 的三个锚点集合及其章节/排版键一一对应。</summary>
        private sealed class ReadingAnchorsPayload
        {
            public int Version { get; set; } = 1;
            public Dictionary<int, string> LastPageAnchors { get; set; } = new();
            public int LastPageAnchorsChapter { get; set; } = -1;
            public string LastPageAnchorsLayoutKey { get; set; } = "";
            public List<LibraryBook.ChapterEndAnchor> ChapterEndAnchors { get; set; } = new();
            public string ChapterEndAnchorsLayoutKey { get; set; } = "";
            public List<LibraryBook.ChapterPageAnchor> ChapterPageAnchors { get; set; } = new();
            public string ChapterPageAnchorsLayoutKey { get; set; } = "";
        }

        private static readonly object ReadingAnchorsGate = new();
        /// <summary>已尝试读过 sidecar 的书 Id：每会话每书最多读一次。</summary>
        private static readonly HashSet<string> ReadingAnchorsLoaded =
            new(StringComparer.OrdinalIgnoreCase);
        /// <summary>待写盘的锚点快照（按书 Id）。存的是调用方线程上取好的独立副本：
        /// 写盘在线程池进行，不能直接序列化阅读页仍在写入的集合。</summary>
        private static readonly Dictionary<string, ReadingAnchorsPayload> DirtyReadingAnchors =
            new(StringComparer.Ordinal);
        private static CancellationTokenSource? _readingAnchorsDebounce;

        private static string ReadingAnchorsPath(string id) =>
            Path.Combine(RootFolder, id, ReadingAnchorsFileName);

        /// <summary>
        /// 读取某本书的阅读锚点（每会话每书一次）。旧 library.json 里的锚点字段
        /// 因 [JsonIgnore] 不再反序列化：这些锚点是可重建的加速缓存，丢失只影响
        /// “任意页直达”的速度，不影响阅读位置（进度本身仍在 library.json）。
        /// 文件读取与 JSON 解析在线程池完成，写回仍在 UI 线程（书架绑定的对象）。
        /// </summary>
        public static async Task LoadReadingAnchorsAsync(LibraryBook? book)
        {
            if (book == null || !StorageService.IsSafeBookId(book.Id)) return;
            lock (ReadingAnchorsGate)
            {
                if (!ReadingAnchorsLoaded.Add(book.Id)) return;
            }
            try
            {
                var path = ReadingAnchorsPath(book.Id);
                if (!File.Exists(path)) return;
                // 单本 sidecar 最长约 1MB（3000 条页首索引），同步读会让打开阅读页
                // 在首屏排版前多一段磁盘等待；放线程池后与书源打开并行。
                var payload = await Task.Run(() =>
                {
                    try
                    {
                        return File.Exists(path)
                            ? JsonSerializer.Deserialize<ReadingAnchorsPayload>(
                                File.ReadAllText(path), JsonOptions)
                            : null;
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"LoadReadingAnchors read failed '{book.Title}': {ex.Message}");
                        return null;
                    }
                });
                if (payload == null)
                {
                    // 文件存在但读取/反序列化失败：不能把这次尝试当成“已加载”。
                    // 否则后续 RequestSave 会认为可以安全覆盖，用内存中的空锚点
                    // 把磁盘上仍可用的 sidecar 抹掉。移出集合，下次打开再重试。
                    ForgetReadingAnchorsLoad(book.Id);
                    return;
                }
                // sidecar 是外部可改写的边界文件，与 NormalizeBook 同一防御口径：
                // JSON 中出现 [null] 或 "Text": null 时，阅读页恢复锚点会直接
                // 解引用元素/字符串而抛 NRE（随后进入排版失败恢复，章节反复空白）。
                payload.ChapterEndAnchors?.RemoveAll(a => a is null);
                payload.ChapterPageAnchors?.RemoveAll(a => a is null);
                if (payload.ChapterEndAnchors != null)
                    foreach (var a in payload.ChapterEndAnchors) a.Text ??= "";
                if (payload.ChapterPageAnchors != null)
                    foreach (var a in payload.ChapterPageAnchors) a.Text ??= "";
                book.LastPageAnchors = payload.LastPageAnchors ?? new();
                book.LastPageAnchorsChapter = payload.LastPageAnchorsChapter;
                book.LastPageAnchorsLayoutKey = payload.LastPageAnchorsLayoutKey ?? "";
                book.ChapterEndAnchors = payload.ChapterEndAnchors ?? new();
                book.ChapterEndAnchorsLayoutKey = payload.ChapterEndAnchorsLayoutKey ?? "";
                book.ChapterPageAnchors = payload.ChapterPageAnchors ?? new();
                book.ChapterPageAnchorsLayoutKey = payload.ChapterPageAnchorsLayoutKey ?? "";
            }
            catch (Exception ex)
            {
                // 同上：写回 book 或后续校验失败时撤销“已加载”，避免下一次
                // RequestSave 用不完整的锚点覆盖磁盘 sidecar。
                ForgetReadingAnchorsLoad(book.Id);
                App.Trace($"LoadReadingAnchors failed '{book.Title}': {ex.Message}");
            }
        }

        private static void ForgetReadingAnchorsLoad(string id)
        {
            lock (ReadingAnchorsGate)
                ReadingAnchorsLoaded.Remove(id);
        }

        /// <summary>
        /// 登记一次锚点保存（2 秒防抖）。调用方必须是 UI 线程：这里会立即把
        /// 三个集合复制成独立快照，写盘不再触碰阅读页可能继续修改的原对象。
        /// 未 Load 过的书直接跳过，避免用空集合覆盖磁盘上的 sidecar。
        /// </summary>
        public static void RequestSaveReadingAnchors(LibraryBook? book)
        {
            if (book == null || !StorageService.IsSafeBookId(book.Id)) return;
            ReadingAnchorsPayload payload;
            try
            {
                lock (ReadingAnchorsGate)
                {
                    if (!ReadingAnchorsLoaded.Contains(book.Id)) return;
                }
                payload = new ReadingAnchorsPayload
                {
                    LastPageAnchors = new Dictionary<int, string>(book.LastPageAnchors),
                    LastPageAnchorsChapter = book.LastPageAnchorsChapter,
                    LastPageAnchorsLayoutKey = book.LastPageAnchorsLayoutKey ?? "",
                    ChapterEndAnchors = book.ChapterEndAnchors
                        .Where(a => a != null)
                        .Select(a => new LibraryBook.ChapterEndAnchor
                        {
                            Chapter = a.Chapter, Page = a.Page, Text = a.Text ?? ""
                        })
                        .ToList(),
                    ChapterEndAnchorsLayoutKey = book.ChapterEndAnchorsLayoutKey ?? "",
                    ChapterPageAnchors = book.ChapterPageAnchors
                        .Where(a => a != null)
                        .Select(a => new LibraryBook.ChapterPageAnchor
                        {
                            Chapter = a.Chapter, Page = a.Page, Text = a.Text ?? ""
                        })
                        .ToList(),
                    ChapterPageAnchorsLayoutKey = book.ChapterPageAnchorsLayoutKey ?? ""
                };
            }
            catch (Exception ex)
            {
                App.Trace($"RequestSaveReadingAnchors snapshot failed '{book.Title}': {ex.Message}");
                return;
            }
            lock (ReadingAnchorsGate)
                DirtyReadingAnchors[book.Id] = payload;
            ScheduleReadingAnchorsSave();
        }

        /// <summary>立即同步写掉一本书的待存锚点（离开阅读页时调用，文件只有几十 KB）。</summary>
        public static void SaveReadingAnchorsNow(LibraryBook? book)
        {
            if (book == null || !StorageService.IsSafeBookId(book.Id)) return;
            ReadingAnchorsPayload? payload;
            lock (ReadingAnchorsGate)
            {
                if (!DirtyReadingAnchors.Remove(book.Id, out payload)) return;
            }
            if (payload != null) TryWriteReadingAnchors(book.Id, payload);
        }

        /// <summary>退出前把全部待存锚点同步落盘（与 library.json 的退出冲刷同一时机）。</summary>
        public static void FlushReadingAnchorsBeforeExit()
        {
            List<KeyValuePair<string, ReadingAnchorsPayload>> batch;
            lock (ReadingAnchorsGate)
            {
                if (DirtyReadingAnchors.Count == 0) return;
                batch = DirtyReadingAnchors.ToList();
                DirtyReadingAnchors.Clear();
            }
            foreach (var kv in batch)
                TryWriteReadingAnchors(kv.Key, kv.Value);
        }

        private static void ScheduleReadingAnchorsSave()
        {
            CancellationTokenSource cts;
            lock (ReadingAnchorsGate)
            {
                _readingAnchorsDebounce?.Cancel();
                cts = new CancellationTokenSource();
                _readingAnchorsDebounce = cts;
            }
            _ = SaveReadingAnchorsDebouncedAsync(cts);
        }

        private static async Task SaveReadingAnchorsDebouncedAsync(CancellationTokenSource cts)
        {
            try
            {
                await Task.Delay(2000, cts.Token).ConfigureAwait(false);
                List<KeyValuePair<string, ReadingAnchorsPayload>> batch;
                lock (ReadingAnchorsGate)
                {
                    if (DirtyReadingAnchors.Count == 0) return;
                    batch = DirtyReadingAnchors.ToList();
                    DirtyReadingAnchors.Clear();
                }
                // 与数据目录迁移互斥：避免把 sidecar 写进即将被清理的旧目录
                using var migrationLock = await StorageService.AcquireMigrationLockAsync()
                    .ConfigureAwait(false);
                foreach (var kv in batch)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    TryWriteReadingAnchors(kv.Key, kv.Value);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.Trace($"SaveReadingAnchors failed: {ex.Message}");
            }
            finally
            {
                lock (ReadingAnchorsGate)
                {
                    if (ReferenceEquals(_readingAnchorsDebounce, cts))
                        _readingAnchorsDebounce = null;
                }
                cts.Dispose();
            }
        }

        /// <summary>写一份 reading-anchors.json：唯一临时文件 + fsync + 原子替换。
        /// 目录不存在（书已删除）时直接跳过，绝不重建目录。</summary>
        private static bool TryWriteReadingAnchors(string id, ReadingAnchorsPayload payload)
        {
            var dir = Path.Combine(RootFolder, id);
            var tmp = "";
            try
            {
                if (!Directory.Exists(dir) || RemovedBookIds.ContainsKey(id)) return true;
                var path = Path.Combine(dir, ReadingAnchorsFileName);
                tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write,
                           FileShare.None, 64 * 1024))
                {
                    JsonSerializer.Serialize(fs, payload, JsonOptions);
                    fs.Flush(flushToDisk: true);
                }
                // 写盘期间书可能已被删除：此时放弃替换，绝不重建目录
                if (!Directory.Exists(dir) || RemovedBookIds.ContainsKey(id)) return true;
                File.Move(tmp, path, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                App.Trace($"SaveReadingAnchors failed '{id}': {ex.Message}");
                return false;
            }
            finally
            {
                try { if (tmp.Length > 0 && File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        #endregion

        /// <summary>按导入来源路径查找已存在的书（系统“打开方式”重复打开同一文件时去重）。</summary>
        public static LibraryBook? FindBySourcePath(string sourcePath)
        {
            if (string.IsNullOrEmpty(sourcePath)) return null;
            return Books.FirstOrDefault(b =>
                !string.IsNullOrEmpty(b.SourcePath) &&
                string.Equals(b.SourcePath, sourcePath, StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>按文件内容哈希查找已存在的书：文件被复制/改名（如备份恢复）后
        /// 路径不同，但内容一致时仍可识别为同一本书。</summary>
        public static LibraryBook? FindByContentHash(string contentHash, string? excludeId = null)
        {
            if (string.IsNullOrEmpty(contentHash)) return null;
            return Books.FirstOrDefault(b =>
                !string.IsNullOrEmpty(b.ContentHash) &&
                string.Equals(b.ContentHash, contentHash, StringComparison.OrdinalIgnoreCase) &&
                (excludeId == null || b.Id != excludeId));
        }

        /// <summary>
        /// 一次性迁移：给旧版本导入、没有内容哈希的书补算 SHA256，
        /// 使“备份到别的文件夹后再导入/复制改名再导入”等同内容场景能去重。
        /// 哈希与更早的书冲突（历史遗留的重复条目）时仍记录哈希，但不合并/删除用户数据。
        /// </summary>
        /// <remarks>
        /// 完全在后台进行：整本书的 SHA256 是重磁盘 IO（一本几百 MB 的书要读满一遍），
        /// 挡在书库首屏之前会让"打开软件"变成读盘等几秒。书架已经用「来源路径」去重，
        /// 哈希只影响跨路径去重这种边角场景，晚一点补齐没有任何功能影响。
        /// </remarks>
        private static void StartHashBackfill(List<LibraryBook> pending)
        {
            _ = Task.Run(async () =>
            {
                // 先让书架首屏与封面解码把磁盘让出来
                await Task.Delay(1500).ConfigureAwait(false);
                foreach (var b in pending)
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(b.ContentHash)) continue;
                        if (string.IsNullOrEmpty(b.FilePath) || !File.Exists(b.FilePath)) continue;
                        await using var fs = new FileStream(b.FilePath, FileMode.Open,
                            FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                            64 * 1024, FileOptions.SequentialScan);
                        var hash = Convert.ToHexString(await SHA256.HashDataAsync(fs))
                            .ToLowerInvariant();
                        // 与已有书哈希冲突时也写入：这只是历史遗留的重复条目，
                        // 不合并/删除数据；不写入会导致每次启动都为它重新哈希整本书。
                        b.ContentHash = hash;
                        // 每算完一本就排一次防抖落盘：大书库补齐要几分钟，
                        // 只在最后统一保存的话，用户中途关窗就全部白算、下次重来
                        RequestSave();
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"BackfillContentHashes failed for '{b.Title}': " +
                                  $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                    }
                }
            });
        }

        /// <summary>立即把书库写入磁盘（关键操作使用：删除、导入、离开页面）。</summary>
        public static async Task SaveAsync()
        {
            CancelPendingSave(clear: false);
            await WriteSnapshotAsync();
        }

        /// <summary>保存并返回是否真正写盘成功：切换数据目录 / 导入后必须确认元数据已更新。</summary>
        public static async Task<bool> SaveVerifiedAsync()
        {
            CancelPendingSave(clear: false);
            return await WriteSnapshotAsync();
        }

        /// <summary>防抖保存：翻页等高频场景合并写盘请求（600ms 内只写一次）。</summary>
        public static void RequestSave()
        {
            CancelPendingSave(clear: true);
            var cts = new CancellationTokenSource();
            Volatile.Write(ref _debounceCts, cts);
            _ = DebouncedSaveAsync(cts);
        }

        /// <summary>取消尚未执行的防抖保存；CTS 可能已被任务 finally 释放，故只吞 ODE。</summary>
        private static void CancelPendingSave(bool clear)
        {
            var cts = clear ? Interlocked.Exchange(ref _debounceCts, null) : Volatile.Read(ref _debounceCts);
            if (cts is null) return;
            try { cts.Cancel(); }
            catch (ObjectDisposedException) { }
        }

        private static async Task DebouncedSaveAsync(CancellationTokenSource cts)
        {
            try
            {
                // 1.2s 防抖：翻页只改进度，没有必要每页都重写元数据
                //（离页/关窗另有立即保存）。图片尺寸表已移出 library.json，
                // 现在整库序列化只剩进度与书签，成本很低。
                await Task.Delay(1200, cts.Token);
                if (!cts.IsCancellationRequested) await WriteSnapshotAsync();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                App.Trace($"LibraryService.DebouncedSave failed: {ex.Message}");
            }
            finally
            {
                // fire-and-forget 任务的唯一持有者：释放 CTS，且不误清后来注册的新任务
                Interlocked.CompareExchange(ref _debounceCts, null, cts);
                cts.Dispose();
            }
        }

        private static async Task<bool> WriteSnapshotAsync()
        {
            long epoch = Volatile.Read(ref _saveEpoch);
            // 元数据曾读取失败（主文件与 .bak 都读不出）：内存集合是空的/不完整的，
            // 任何回写都会把用户原文件覆盖成 []，必须整体拒绝。
            if (_metadataCorrupted)
            {
                App.Trace("LibraryService.Save skipped: metadata corrupted in this session");
                return false;
            }
            // 退出冲刷已开始：后台保存拿到的都是关窗前取下的旧快照，写出去会
            // 覆盖 FlushBeforeExit 刚写下的最新进度。直接放弃，等新窗口恢复。
            if (Volatile.Read(ref _exitFlushRequested))
            {
                App.Trace("LibraryService.Save skipped: exit flush in progress");
                return false;
            }
            // 快照必须在拿 SaveGate「之前」取：后台发起的保存不在 UI 线程，
            // 持锁后再切 UI 线程取快照会与关窗路径互相等待。取完快照后必须校验
            // 集合版本号：期间若发生导入/删书，这份旧快照绝不能写盘覆盖新状态。
            for (int attempt = 0; attempt < 3; attempt++)
            {
                var rev = Volatile.Read(ref _revision);
                var books = SnapshotBooks(out long snapshotId);
                if (books == null || (books.Count == 0 && Books.Count > 0))
                {
                    // UI 线程可能正在排版/导入，短时取不到快照是暂时的：
                    // 旧实现直接 return false，导致这一轮翻页进度永久丢失。
                    // 给后续两次尝试留出 UI 恢复时间；仍失败才放弃，绝不写空列表。
                    if (attempt < 2)
                    {
                        App.Trace("LibraryService.Save: snapshot busy, retrying");
                        await Task.Delay(250 * (attempt + 1)).ConfigureAwait(false);
                        continue;
                    }
                    App.Trace("LibraryService.Save aborted: no consistent snapshot");
                    return false;
                }
                // 序列化放在拿 SaveGate 之前做：关窗冲刷会同步等这把锁，
                // 千章书在锁内序列化会让关窗多等数秒，甚至触发超时丢进度。
                string json;
                try
                {
                    json = await Task.Run(() => JsonSerializer.Serialize(books, JsonOptions))
                        .ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    App.Trace($"LibraryService.Save serialize failed: {ex}");
                    return false;
                }
                // 关窗时 UI 线程会同步等 SaveGate：持锁期间的异步 I/O 必须全部留在
                // 线程池，否则这段写盘要等 UI 线程恢复、UI 线程又在等锁，直接互等。
                await SaveGate.WaitAsync().ConfigureAwait(false);
                // 每次写盘用唯一临时文件：多实例 / 同步工具并发时不会互相删除对方的 tmp
                var tmp = MetaFile + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    // 等锁期间若发生过元数据重建 / 重新加载，这份快照属于旧会话，必须放弃。
                    // 必须在 try 内返回，确保下面的 finally 仍然释放 SaveGate。
                    if (Volatile.Read(ref _saveEpoch) != epoch)
                    {
                        App.Trace("LibraryService.Save aborted: metadata epoch changed while waiting");
                        return false;
                    }
                    // 等锁期间窗口可能已经关闭：退出冲刷写的是更新的快照，
                    // 这里必须放弃，绝不能后写覆盖。
                    if (Volatile.Read(ref _exitFlushRequested))
                    {
                        long exitId = Volatile.Read(ref _exitSnapshotId);
                        // 只有“枚举时间不晚于退出快照”的旧快照才必须放弃。
                        // 若本快照序号更大，说明它看到的是退出快照之后的状态，
                        // 允许它落盘可以保住关窗前最后一刻的进度。
                        if (exitId == 0 || snapshotId <= exitId)
                        {
                            App.Trace("LibraryService.Save aborted: exit flush requested");
                            return false;
                        }
                    }
                    if (Volatile.Read(ref _revision) != rev)
                    {
                        // 放开锁（finally）后重取快照，最多重试 3 次
                        App.Trace("LibraryService.Save: stale snapshot, retrying");
                        continue;
                    }
                    // 已经有更新的快照写盘：这份旧进度/旧书签不能再覆盖它。
                    // revision 只跟踪集合增删，拦不住并发保存下的旧进度。
                    if (snapshotId > 0 &&
                        snapshotId <= Volatile.Read(ref _lastWrittenSnapshotId))
                    {
                        App.Trace($"LibraryService.Save skipped: snapshot {snapshotId} " +
                                  $"superseded by {Volatile.Read(ref _lastWrittenSnapshotId)}");
                        return true;
                    }
                    Directory.CreateDirectory(RootFolder);
                    // 先写临时文件、落盘（flushToDisk）后再原子替换，并保留上一版为 .bak：
                    // 掉电/异常终止也不会得到 0 字节或截断的 library.json。
                    await using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write,
                                     FileShare.None, 64 * 1024, useAsync: true))
                    await using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                    {
                        await sw.WriteAsync(json).ConfigureAwait(false);
                        await sw.FlushAsync().ConfigureAwait(false);
                        fs.Flush(flushToDisk: true);
                    }
                    ReplaceAtomically(tmp);
                    MarkSnapshotWritten(snapshotId);
                    return true;
                }
                catch (Exception ex)
                {
                    App.Trace($"LibraryService.Save failed: {ex}");
                    return false;
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); }
                    catch (Exception ex)
                    {
                        App.Trace($"LibraryService: temp metadata cleanup failed: {ex.Message}");
                    }
                    SaveGate.Release();
                }
            }
            App.Trace("LibraryService.Save aborted: book list kept changing, retry exhausted");
            return false;
        }

        /// <summary>新窗口创建后恢复后台保存：窗口关闭期间的旧快照已由退出冲刷取代。</summary>
        public static void ResumeSavesAfterExit() => Volatile.Write(ref _exitFlushRequested, false);

        /// <summary>
        /// 窗口关闭 / 进程退出前的同步冲刷：丢弃防抖，立刻把当前进度与书签写盘。
        /// 旧实现没有任何退出保存点——翻一页后马上关窗，这次进度就丢了。
        /// 只在关闭时机调用，几十 KB 的同步写盘不会影响阅读交互。
        /// </summary>
        public static void FlushBeforeExit()
        {
            if (_metadataCorrupted) return;
            // 阅读锚点 sidecar 与元数据同一时机冲刷：两者互不依赖，
            // 锚点写失败只影响下次打开时的直达速度。
            FlushReadingAnchorsBeforeExit();
            long epoch = Volatile.Read(ref _saveEpoch);
            // 先置位再取快照：此后到达的后台保存不会再写盘，避免它用
            // 关闭前取下的旧快照覆盖下面写出的最新进度。新窗口创建时复位。
            // 同时清空上一次关窗留下的快照序号，防止本次发布前有后台保存
            // 拿旧序号做“比退出快照更新”的误判。
            Volatile.Write(ref _exitSnapshotId, 0);
            Volatile.Write(ref _exitFlushRequested, true);
            bool gateOwned = false;
            try
            {
                CancelPendingSave(clear: true);
                // 本方法由窗口 Closed 在 UI 线程调用：先在 UI 线程取一致快照，
                // 再等写盘门。共享给 SnapshotBooks 后，后台保存不再需要切回 UI 线程，
                // 也就不会与这里的同步等待互等（原先会卡住最长 4 秒并丢进度）。
                List<LibraryBook>? books = null;
                long snapshotId = 0;
                bool consistent = false;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    var rev = Volatile.Read(ref _revision);
                    var snap = SnapshotBooks(out long id);
                    if (snap != null && Volatile.Read(ref _revision) == rev)
                    {
                        books = snap;
                        snapshotId = id;
                        consistent = true;
                        break;
                    }
                }
                // 只有一致快照才能共享给后台保存：不一致时后台 SaveAsync 若拿到它
                // 反而会把过期集合写盘。先写序号再发布快照，后台读到快照时
                // 一定能读到配套序号。
                if (consistent && books != null && (books.Count > 0 || Books.Count == 0))
                {
                    Volatile.Write(ref _exitSnapshotId, snapshotId);
                    Volatile.Write(ref _exitSnapshot, books);
                    // 只发布快照，不在这里标记“已写盘”：下面真正写入成功后再标记。
                    // 写盘失败/超时时若提前标记，最新进度会永久丢失。
                }
                // 三次都没取到一致快照时绝不写盘：WriteSnapshotAsync 有同样的最终校验，
                // 旧实现漏掉它，会用过期集合覆盖掉刚导入 / 刚删除的书。
                if (!consistent || books == null || (books.Count == 0 && Books.Count > 0))
                {
                    App.Trace("LibraryService.FlushBeforeExit aborted: no consistent snapshot");
                    return;
                }
                // 序列化放在等锁之前：后台保存也已在锁外序列化，门内只剩文件写入。
                // 否则大书库在关门时会因为持锁序列化白等，甚至触发下面的超时。
                string json;
                try
                {
                    json = JsonSerializer.Serialize(books, JsonOptions);
                }
                catch (Exception ex)
                {
                    App.Trace($"LibraryService.FlushBeforeExit serialize failed: {ex}");
                    return;
                }
                // 后台保存已收到退出信号会尽快放弃；正常应在几十毫秒内释放。
                // 给 5 秒兜底（慢盘/杀软扫描），避免像旧实现那样 2 秒就直接丢进度。
                if (!SaveGate.Wait(5000))
                {
                    // 超时没有写盘，绝不能把序号标记为已写；否则这次进度永久丢失。
                    App.Trace("LibraryService.FlushBeforeExit skipped: save gate busy after 5s");
                    return;
                }
                gateOwned = true;
                // 等锁期间元数据可能被重新加载并判定为损坏 / 部分恢复；
                // 此时这份退出快照属于旧会话，必须放弃，否则会覆盖隔离后的状态。
                if (_metadataCorrupted || _metadataUnreadable ||
                    Volatile.Read(ref _saveEpoch) != epoch)
                {
                    App.Trace("LibraryService.FlushBeforeExit skipped: metadata changed while waiting");
                    return;
                }
                // 等锁期间可能已有“退出快照之后枚举”的后台快照先写盘；
                // 它比本次退出快照更新，绝不能用旧快照再覆盖回去。
                if (snapshotId > 0 &&
                    snapshotId < Volatile.Read(ref _lastWrittenSnapshotId))
                {
                    App.Trace($"LibraryService.FlushBeforeExit skipped: snapshot {snapshotId} " +
                              $"superseded by {Volatile.Read(ref _lastWrittenSnapshotId)}");
                    return;
                }
                var tmp = MetaFile + $".{Guid.NewGuid():N}.tmp";
                try
                {
                    Directory.CreateDirectory(RootFolder);
                    // 与正常写盘路径保持一致：写入后 fsync 再原子替换。
                    // 只 WriteAllText 时数据停在操作系统缓存里，进程正常退出会被刷盘，
                    // 但掉电 / 蓝屏 / 强制断电时会丢这一次进度（其余写盘路径都有 fsync）。
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write,
                               FileShare.None, 64 * 1024))
                    using (var sw = new StreamWriter(fs, new UTF8Encoding(false)))
                    {
                        sw.Write(json);
                        sw.Flush();
                        fs.Flush(flushToDisk: true);
                    }
                    ReplaceAtomically(tmp);
                    MarkSnapshotWritten(snapshotId);
                }
                finally
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); }
                    catch (Exception ex)
                    {
                        App.Trace($"LibraryService: temp metadata cleanup failed: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                App.Trace($"LibraryService.FlushBeforeExit failed: " +
                          $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
            }
            finally
            {
                // 只有真正拿到门才释放：超时分支误 Release 会让 SemaphoreSlim 计数越界。
                if (gateOwned) SaveGate.Release();
                Volatile.Write(ref _exitSnapshot, null);
            }
        }

        /// <summary>
        /// 导入一本书（复制文件并解析元数据）。
        /// sourcePath 为来源文件的原始完整路径时一并记录，供“打开方式”重复激活去重。
        /// </summary>
        public static async Task<LibraryBook> ImportAsync(StorageFile file, string? sourcePath = null,
            string? contentHash = null, CancellationToken ct = default)
        {
            // 与 LoadAsync 串行：加载会 Clear()+重建全部 LibraryBook 实例，
            // 若导入在加载途中插入条目，随后会被覆盖，写盘又因 epoch 变化放弃而回滚。
            await LoadGate.WaitAsync(ct).ConfigureAwait(false);
            try { return await ImportCoreAsync(file, sourcePath, contentHash, ct).ConfigureAwait(false); }
            finally { LoadGate.Release(); }
        }

        private static async Task<LibraryBook> ImportCoreAsync(StorageFile file, string? sourcePath,
            string? contentHash, CancellationToken ct)
        {
            var ext = Path.GetExtension(file.Name).ToLowerInvariant();
            var format = ext == ".txt" ? "txt"
                : ext == ".epub" ? "epub"
                : throw new NotSupportedException("仅支持 EPUB（.epub）与 TXT（.txt）文件");

            var book = new LibraryBook
            {
                Format = format,
                Title = Path.GetFileNameWithoutExtension(file.Name),
                SourcePath = sourcePath ?? "",
                ContentHash = contentHash ?? "",
                AddedAt = DateTime.Now
            };

            var dir = Path.Combine(RootFolder, book.Id);
            Directory.CreateDirectory(dir);
            lock (PendingImportGate) PendingImportIds.Add(book.Id);
            bool committed = false;
            try
            {
                book.FilePath = Path.Combine(dir, "book" + ext);
                using (var src = await file.OpenStreamForReadAsync())
                using (var dst = File.Create(book.FilePath))
                    await CopyAndHashAsync(src, dst, book, contentHash, ct);

                if (book.Format == "epub")
                {
                    try
                    {
                        using var epub = await Epub.EpubBook.OpenAsync(book.FilePath);
                        if (!string.IsNullOrWhiteSpace(epub.Title)) book.Title = epub.Title;
                        if (!string.IsNullOrWhiteSpace(epub.Author)) book.Author = epub.Author;
                        var cover = await epub.GetCoverBytesAsync();
                        if (cover != null)
                        {
                            book.CoverPath = Path.Combine(dir, "cover.img");
                            await File.WriteAllBytesAsync(book.CoverPath, cover);
                        }
                    }
                    catch (Exception ex)
                    {
                        // 解析失败时仍允许以文件名导入，但不能静默：书名退回文件名、
                        // 作者为空、封面永远空白，用户只会看到一本「残缺」的书，
                        // 却不知道是这本书本身有问题。把原因记在书上，由导入界面提示。
                        book.MetadataWarning = $"EPUB 元数据解析失败：{ex.Message}";
                        App.Trace($"ImportAsync parse epub failed: {ex.Message}");
                    }
                }

                // 若此前主文件与 .bak 都不可读，先隔离残留损坏文件并解除写盘禁令，
                // 让用户能通过重新导入重建书库；隔离失败则保持禁令并回滚本次导入。
                if (!await TryBeginMetadataRebuildForImportAsync())
                    throw new IOException("损坏的书库元数据无法隔离，导入已回滚");

                // LoadGate 争用会让本方法续体落在线程池：Books 是 UI 绑定集合，
                // 必须调度回 UI 线程插入，失败则回滚本次导入。
                if (!await RunOnUiThreadForBooksAsync(() => Books.Insert(0, book))
                        .ConfigureAwait(false))
                    throw new IOException("无法在 UI 线程更新书库集合，导入已回滚");
                // 元数据必须真正落盘；失败时抛错让 finally 回滚内存条目与已复制的文件
                if (!await SaveVerifiedAsync())
                    throw new IOException("书库元数据写入失败，导入已回滚");
                CompleteMetadataRebuild();
                committed = true;
                return book;
            }
            finally
            {
                lock (PendingImportGate) PendingImportIds.Remove(book.Id);
                // 导入失败时清理半成品文件，避免留下空目录 / 孤儿文件
                if (!committed)
                {
                    // 重建保存失败：恢复写盘禁令，磁盘上的旧文件仍完整保留。
                    AbortMetadataRebuild();
                    if (!await RunOnUiThreadForBooksAsync(() => Books.Remove(book))
                            .ConfigureAwait(false))
                        App.Trace("ImportAsync rollback: failed to remove book from Books on UI thread");
                    try { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
                    catch (Exception ex) { App.Trace($"ImportAsync cleanup failed: {ex.Message}"); }
                    // 并发导入时，另一次写盘的快照里可能已经包含这条未提交的条目：
                    // 回滚内存与目录还不够，必须再写一次盘清掉幽灵条目。
                    try
                    {
                        if (!await SaveVerifiedAsync())
                            App.Trace("ImportAsync rollback: 元数据写盘失败，幽灵条目可能残留到下次启动清扫");
                    }
                    catch (Exception ex) { App.Trace($"ImportAsync rollback save failed: {ex.Message}"); }
                }
            }
        }

        /// <summary>
        /// 边复制边算 SHA256：原先「先全量哈希、再全量复制」要读两遍源文件，
        /// 几百 MB 的书多耗一倍磁盘 IO。已知哈希时直接复制。
        /// </summary>
        private static async Task CopyAndHashAsync(Stream src, Stream dst, LibraryBook book,
            string? knownHash, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!string.IsNullOrEmpty(knownHash))
            {
                book.ContentHash = knownHash;
                await src.CopyToAsync(dst, 81920, ct);
                return;
            }
            using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            int read;
            while ((read = await src.ReadAsync(buffer, ct)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct);
                hasher.AppendData(buffer, 0, read);
            }
            ct.ThrowIfCancellationRequested();
            book.ContentHash = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
        }

        /// <summary>
        /// 导入一本书；若已在书架则不重复导入并返回已有书籍。两入口（书架“添加书籍”、
        /// 系统“打开方式”）必须统一走此方法。去重判据按优先级：
        /// 1. 来源文件路径相同（同一文件重复导入，免算哈希的快路径）；
        /// 2. 文件内容 SHA256 相同（文件被复制/改名，如备份到别的文件夹后再导入）。
        /// </summary>
        public static async Task<(LibraryBook Book, bool Duplicated)> ImportIfNewAsync(
            StorageFile file, CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            // 去重检查与导入必须串行：并发导入同一路径时，两个调用都可能在
            // 对方插入前看到“不存在”，随后各复制一份。导入本身不频繁，串行代价可接受。
            await ImportGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                LibraryBook? byPath = null;
                if (!await RunOnUiThreadForBooksAsync(() => byPath = FindBySourcePath(file.Path))
                        .ConfigureAwait(false))
                    throw new IOException("无法在 UI 线程检查书库");
                if (byPath != null)
                    return (byPath, true);

                // 复制时顺带算哈希（只读一遍源文件）。副本哈希命中已有书籍时，
                // 回滚这次导入并返回已有条目——与「先哈希去重再复制」的结果一致。
                var imported = await ImportAsync(file, file.Path, ct: ct);
                ct.ThrowIfCancellationRequested();
                // imported 已经被 Insert(0)，不排除自身的话 FirstOrDefault 永远命中它，
                // 去重分支不可达（复制改名再导入会整本复制出一份重复条目）。
                // 续体可能在线程池：枚举 ObservableCollection 必须在 UI 线程。
                LibraryBook? duplicate = null;
                if (await RunOnUiThreadForBooksAsync(
                        () => duplicate = FindByContentHash(imported.ContentHash, imported.Id))
                        .ConfigureAwait(false) &&
                    duplicate != null && duplicate.Id != imported.Id)
                {
                    await DiscardImportAsync(imported);
                    return (duplicate, true);
                }
                return (imported, false);
            }
            finally
            {
                ImportGate.Release();
            }
        }

        /// <summary>回滚一次「内容重复」的导入：移除内存条目、删目录、落盘。</summary>
        private static async Task DiscardImportAsync(LibraryBook book)
        {
            int index = -1;
            // ImportAsync 的续体可能在线程池：Books 是 UI 绑定集合，
            // 删除/恢复都必须切回 UI 线程，否则会抛 InvalidOperationException。
            if (!await RunOnUiThreadForBooksAsync(() =>
                {
                    index = Books.IndexOf(book);
                    if (index >= 0) Books.RemoveAt(index);
                }).ConfigureAwait(false))
            {
                App.Trace("LibraryService.DiscardImport: 无法在 UI 线程移除重复条目");
                return;
            }
            // 先确认写盘成功再删目录：与 RemoveAsync 同理，避免回滚后重启死链复活
            bool saved = await SaveVerifiedAsync();
            if (!saved)
            {
                await RunOnUiThreadForBooksAsync(() =>
                {
                    if (index >= 0 && index <= Books.Count) Books.Insert(index, book);
                    else Books.Add(book);
                }).ConfigureAwait(false);
                // 书已恢复，撤销 CollectionChanged 记录的“已删除”，避免后台缓存跳过它
                UnmarkBookRemoved(book.Id);
                App.Trace($"LibraryService.DiscardImport: 元数据写盘失败，已恢复《{book.Title}》");
                return;
            }
            if (StorageService.IsSafeBookId(book.Id))
                await TryDeleteDirectoryAsync(Path.Combine(RootFolder, book.Id));
        }

        /// <summary>备份目录里存放书库元数据的子目录名（进度/书签/标记/笔记都在 library.json，
        /// 只复制书籍文件等于把它们留在应用数据目录里，换机或重装后无法找回）。</summary>
        private const string BackupMetadataFolderName = "yuedu-metadata";

        /// <summary>备份指定书籍（<paramref name="books"/> 为 null 表示整库）。
        /// 书架多选备份走这里，避免把未选中的书一起复制出去。
        /// 除书籍文件外，还会把当前书库元数据快照写到目标目录的
        /// <c>yuedu-metadata\library.json</c>：书签、标记、笔记与阅读进度只存在于
        /// library.json，不导出的话「备份」会把它们悄悄留在本机数据目录里。</summary>
        public static async Task<(int Success, int Failed, bool MetadataSaved)> BackupToFolderAsync(
            StorageFolder target, IReadOnlyList<LibraryBook>? books)
        {
            int success = 0, failed = 0;
            var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 必须在 UI 线程取列表：books 为 null 时枚举 Books（可观察集合）
            var source = books ?? Books.ToList();
            // 元数据快照同样在 UI 线程取：备份过程可能持续数秒，期间翻页/加减书签
            // 仍在改 Books 里的对象，直接序列化原对象会得到撕裂的中间值。
            // 元数据降级（library.json 读不全）时绝不导出：那会把残缺集合写成一份
            // 看起来正常的备份，反而误导用户。
            List<LibraryBook>? metadataSnapshot = null;
            if (!IsLibraryMetadataDegraded)
            {
                try { metadataSnapshot = SnapshotOnUiThread(out _); }
                catch (Exception ex)
                {
                    App.Trace($"BackupToFolder: metadata snapshot failed: {ex.Message}");
                }
            }

            foreach (var book in source)
            {
                try
                {
                    if (string.IsNullOrEmpty(book.FilePath) || !File.Exists(book.FilePath))
                    {
                        failed++;
                        continue;
                    }

                    var ext = Path.GetExtension(book.FilePath);
                    var baseName = SanitizeFileName(book.Title);
                    var name = baseName + ext;
                    int seq = 2;
                    while (usedNames.Contains(name))
                        name = $"{baseName} ({seq++}){ext}";
                    usedNames.Add(name);

                    var dest = await target.CreateFileAsync(name, CreationCollisionOption.ReplaceExisting);
                    await using (var src = File.OpenRead(book.FilePath))
                    await using (var dst = await dest.OpenStreamForWriteAsync())
                    {
                        await src.CopyToAsync(dst);
                    }
                    success++;
                }
                catch (Exception ex)
                {
                    App.Trace($"BackupToFolderAsync failed for '{book.Title}': {ex.Message}");
                    failed++;
                }
            }

            // 只有确实复制出了书才导出元数据：全部失败时导出一份指向本机路径的
            // library.json 没有意义。导出的是整库快照（即便只备份了选中的书）：
            // library.json 是整库单文件，按书拆分会让恢复时的字段互相矛盾。
            bool metadataSaved = false;
            if (success > 0 && metadataSnapshot is { Count: > 0 })
            {
                try
                {
                    // 序列化放线程池：大书库 JSON 有几百 KB，避免备份完成时卡一下 UI
                    var json = await Task.Run(
                        () => JsonSerializer.Serialize(metadataSnapshot, JsonOptions))
                        .ConfigureAwait(false);
                    var folder = await target.CreateFolderAsync(BackupMetadataFolderName,
                        CreationCollisionOption.OpenIfExists);
                    var file = await folder.CreateFileAsync("library.json",
                        CreationCollisionOption.ReplaceExisting);
                    await using (var stream = await file.OpenStreamForWriteAsync())
                    await using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
                    {
                        await writer.WriteAsync(json).ConfigureAwait(false);
                        await writer.FlushAsync().ConfigureAwait(false);
                        if (stream is FileStream fileStream)
                            fileStream.Flush(flushToDisk: true);
                    }
                    metadataSaved = true;
                    App.Trace($"BackupToFolder: metadata exported, books={metadataSnapshot.Count}");
                }
                catch (Exception ex)
                {
                    App.Trace($"BackupToFolder: metadata export failed: {ex.Message}");
                }
            }
            return (success, failed, metadataSaved);
        }

        /// <summary>把书名转成合法的文件名：替换非法字符、去掉首尾空白与点。</summary>
        private static string SanitizeFileName(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return "未命名";
            foreach (var c in Path.GetInvalidFileNameChars())
                title = title.Replace(c, '_');
            title = title.Trim().TrimEnd('.');
            if (title.Length == 0) return "未命名";
            // Windows 保留设备名（CON/PRN/AUX/NUL/COM1…）即使带扩展名也无法创建
            var stem = title.Split('.')[0].TrimEnd();
            if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
                stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
                (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) && stem.Length == 4 &&
                 stem[3] >= '1' && stem[3] <= '9') ||
                (stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase) && stem.Length == 4 &&
                 stem[3] >= '1' && stem[3] <= '9'))
                title = "_" + title;
            // 留出扩展名与同批次重名序号的空间，避免超出 NTFS 单文件名上限
            const int maxStem = 120;
            if (title.Length > maxStem) title = title[..maxStem].TrimEnd('.', ' ');
            return title.Length == 0 ? "未命名" : title;
        }

        /// <summary>删除书籍。返回元数据是否真正写盘成功：失败时书籍会恢复到内存集合，
        /// 调用方据此提示用户，避免「内存已删、library.json 仍含该书」的死链复活。</summary>
        public static async Task<bool> RemoveAsync(LibraryBook book)
        {
            int index = Books.IndexOf(book);
            if (index >= 0) Books.RemoveAt(index);
            // 先确认元数据写盘成功，再删书籍目录：否则磁盘满/目录被占用时，
            // 书已从内存和磁盘删除但 library.json 仍含它，重启后变成打不开的死链。
            bool saved = await SaveVerifiedAsync();
            if (!saved)
            {
                // 写盘失败：恢复内存条目（尽量放回原位），不删书籍文件
                if (index >= 0 && index <= Books.Count) Books.Insert(index, book);
                else Books.Add(book);
                UnmarkBookRemoved(book.Id);
                App.Trace($"LibraryService.Remove: 元数据写盘失败，已恢复《{book.Title}》");
                return false;
            }
            // 写盘成功后再删目录。来自 library.json 的 Id 可能含路径分隔符，
            // 所有按 Id 拼路径的删除都必须在校验通过之后执行。
            // 目录删除放后台：一本数百 MB 的书同步递归删除会卡住 UI 数百毫秒到数秒，
            // 失败（文件被占用）的残留由启动时的孤儿清扫兜底。
            if (StorageService.IsSafeBookId(book.Id))
            {
                var dir = Path.Combine(RootFolder, book.Id);
                // 阅读页/预分页可能仍持有该书句柄（EpubBook 已改为允许 Delete 共享），
                // 删除失败先重试几次，仍失败则由下次启动的孤儿清扫兜底
                _ = TryDeleteDirectoryAsync(dir);
            }
            return true;
        }

        /// <summary>
        /// 批量删除：一次性从内存移除全部书籍、只写一次元数据，成功后再逐本删目录。
        /// 逐本调用 <see cref="RemoveAsync"/> 会为每本书全量重写 library.json（含 fsync），
        /// 删 20 本等于连续 20 次整库写盘；这里合并成一次，同时避免「删到一半失败」
        /// 留下半删状态——元数据写盘失败时整批回滚，书库保持原样。
        /// 返回真正删除的本数（0 表示没有可删项或写盘失败）。
        /// </summary>
        public static async Task<int> RemoveManyAsync(IReadOnlyList<LibraryBook> books)
        {
            if (books == null || books.Count == 0) return 0;
            // 去重：调用方可能传入含重复项的列表
            var unique = new List<LibraryBook>(books.Count);
            var seen = new HashSet<LibraryBook>();
            foreach (var b in books)
                if (b != null && seen.Add(b)) unique.Add(b);

            var removed = new List<(int Index, LibraryBook Book)>(unique.Count);
            // 先记录每本书在原始 Books 中的位置：Index 必须是「删除前」的下标，
            // 回滚时升序插回才能精确还原。删除仍按调用方顺序逐本 Remove(book)，
            // 保持与原先 RemoveAt(IndexOf(book)) 相同的移除顺序与事件行为。
            foreach (var book in unique)
            {
                int index = Books.IndexOf(book);
                if (index >= 0) removed.Add((index, book));
            }
            foreach (var (_, book) in removed)
                Books.Remove(book);
            if (removed.Count == 0) return 0;

            bool saved = await SaveVerifiedAsync();
            if (!saved)
            {
                // Index 是删除前的原始位置；升序插回时先插入的书会让后面的书自然后移，
                // 因此每本书都回到原来的位置（降序插回或按变化时下标插回都会错序）。
                foreach (var (index, book) in removed.OrderBy(r => r.Index))
                {
                    if (index <= Books.Count) Books.Insert(index, book);
                    else Books.Add(book);
                    UnmarkBookRemoved(book.Id);
                }
                App.Trace($"LibraryService.RemoveMany: 元数据写盘失败，已恢复 {removed.Count} 本书");
                return 0;
            }

            // 元数据已落盘，再删各书目录（放后台，失败由启动期孤儿清扫兜底）
            foreach (var (_, book) in removed)
            {
                if (StorageService.IsSafeBookId(book.Id))
                    _ = TryDeleteDirectoryAsync(Path.Combine(RootFolder, book.Id));
            }
            return removed.Count;
        }

        /// <summary>递归删除书籍目录，失败重试（文件句柄释放有延迟）。</summary>
        private static async Task TryDeleteDirectoryAsync(string dir)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    if (!Directory.Exists(dir)) return;
                    Directory.Delete(dir, true);
                    return;
                }
                catch (Exception ex)
                {
                    if (attempt == 2)
                    {
                        App.Trace("book dir delete failed (will be swept on next launch): " +
                                  $"{ex.GetType().Name} 0x{ex.HResult:X8}: {ex.Message}");
                        return;
                    }
                    await Task.Delay(150);
                }
            }
        }

        /// <summary>
        /// 清理写盘中断（崩溃 / 掉电 / 进程被结束）留下的元数据临时文件
        /// <c>library.json.&lt;guid&gt;.tmp</c>。正常路径在 finally 里删除，
        /// 异常终止则会永久残留；原子替换前的临时文件都是整库大小，越积越多很占磁盘。
        /// 只删一小时前的，绝不碰另一个实例正在写的那一份。
        /// </summary>
        private static void SweepStaleMetaTemps()
        {
            try
            {
                var dir = RootFolder;
                if (!Directory.Exists(dir)) return;
                var cutoff = DateTime.UtcNow - TimeSpan.FromHours(1);
                foreach (var tmp in Directory.GetFiles(dir, "library.json.*.tmp"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(tmp) > cutoff) continue;
                        File.Delete(tmp);
                        App.Trace($"library swept stale tmp '{Path.GetFileName(tmp)}'");
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"library tmp sweep failed '{Path.GetFileName(tmp)}': {ex.Message}");
                    }
                }

                // 元数据损坏时每次启动都会留一份整库大小的 .corrupted-*.json，
                // 只保留最近两份，避免反复损坏时把数据目录撑满
                try
                {
                    var backups = new DirectoryInfo(dir).GetFiles("library.json.corrupted-*.json");
                    if (backups.Length > 2)
                    {
                        Array.Sort(backups, (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                        for (int i = 2; i < backups.Length; i++)
                        {
                            try { backups[i].Delete(); }
                            catch (Exception ex)
                            {
                                App.Trace($"corrupted backup delete failed '{backups[i].Name}': {ex.Message}");
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    App.Trace($"corrupted backup sweep failed: {ex.Message}");
                }
            }
            catch (Exception ex)
            {
                App.Trace($"library tmp sweep failed: {ex.Message}");
            }
        }

        /// <summary>
        /// 清扫孤儿书籍目录：名字是 32 位 hex、但不在当前书库里的目录
        ///（删书时文件被占用、导入中断留下的半截目录）。
        /// 严格前置条件：本次元数据读取成功、且书库非空——避免在「library.json 丢失
        /// 导致读到空集合」时把用户全部书籍删掉。
        /// </summary>
        private static void SweepOrphanDirectories(HashSet<string> initialIds)
        {
            SweepStaleMetaTemps();
            if (_metadataCorrupted) return;
            if (initialIds.Count == 0) return;

            // 先收集候选目录，再统一取一次当前书库快照。SnapshotBookIds 在非 UI 线程
            // 需要切 UI 线程并最多等 2 秒；放在每个目录里重复取会把清扫时间放大 N 倍。
            var candidates = new List<(string Name, string Dir)>();
            try
            {
                foreach (var dir in Directory.GetDirectories(RootFolder))
                {
                    var name = Path.GetFileName(dir);
                    if (!StorageService.IsSafeBookId(name)) continue;
                    if (initialIds.Contains(name)) continue;
                    // 正在导入（目录已建、尚未插入 Books）的目录不能删
                    lock (PendingImportGate)
                        if (PendingImportIds.Contains(name)) continue;
                    // 只处理本应用的布局（含书籍文件或封面），不碰用户放进来的其他目录
                    if (!File.Exists(Path.Combine(dir, "book.epub")) &&
                        !File.Exists(Path.Combine(dir, "book.txt")) &&
                        !File.Exists(Path.Combine(dir, "cover.img"))) continue;
                    candidates.Add((name, dir));
                }
            }
            catch (Exception ex)
            {
                App.Trace($"sweep orphan dirs failed: {ex.GetType().Name}");
                return;
            }
            if (candidates.Count == 0) return;

            // 启动时快照之后可能已有导入提交；删除前以当前书库集合为准。
            // 取不到快照时宁可跳过本轮清扫，也不能冒险删除用户书籍目录。
            var idList = SnapshotBookIds();
            if (idList == null) return;
            var currentIds = new HashSet<string>(idList, StringComparer.OrdinalIgnoreCase);
            foreach (var (name, dir) in candidates)
            {
                if (currentIds.Contains(name)) continue;
                // 快照之后、删除之前又开始的导入同样要保护
                lock (PendingImportGate)
                    if (PendingImportIds.Contains(name)) continue;
                try
                {
                    Directory.Delete(dir, true);
                    App.Trace($"swept orphan book dir {name}");
                }
                catch (Exception ex)
                {
                    App.Trace($"sweep orphan dir {name} failed: {ex.GetType().Name}");
                }
            }
        }

        /// <summary>供 TocEstimateService 等后台缓存写盘校验：书已删除时不得重建目录。</summary>
        internal static bool IsBookRemoved(string id) => RemovedBookIds.ContainsKey(id);

        // 与 RemovedBookIds / ImageSizesGates / PendingImportIds 的 Id 口径一致：
        // 手工编辑过大小写的旧数据也能被找到，正常的 32 位小写 hex 结果不变。
        public static LibraryBook? Find(string id) =>
            Books.FirstOrDefault(b => string.Equals(b.Id, id, StringComparison.OrdinalIgnoreCase));
    }
}
