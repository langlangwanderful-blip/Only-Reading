using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace 只是阅读.Services
{
    /// <summary>数据目录切换结果。</summary>
    public sealed class StorageMigrationResult
    {
        public bool Success { get; init; }
        /// <summary>成功迁移的文件总数（书籍、分页缓存、日志与旧版布局缓存合计），
        /// 不是书籍本数；目前仅用于诊断日志。</summary>
        public int CopiedFiles { get; init; }
        /// <summary>失败的书籍文件数（大于 0 时迁移已取消，目录设置保持不变）。</summary>
        public int FailedFiles { get; init; }
        public string Message { get; init; } = "";
    }

    /// <summary>
    /// 统一数据根目录：应用运行时产生的全部文件放在同一个目录下——
    /// Library（导入的书籍 + 书库元数据 + 封面）、PaginationCache（旧版分页索引，
    /// 现在只在数据迁移与旧格式清理时处理）、logs（诊断日志）。
    /// 默认根目录为应用本地存储 LocalState（与旧版本各路径完全一致）；用户在设置页选择
    /// 自定义目录后，三者一并迁移过去，之后所有读写都走新目录。
    /// </summary>
    public static class StorageService
    {
        public const string LibraryFolderName = "Library";
        public const string PaginationFolderName = "PaginationCache";
        public const string LogsFolderName = "logs";

        /// <summary>串行化目录切换：迁移期间不允许再次切换。</summary>
        private static readonly SemaphoreSlim MigrationGate = new(1, 1);
        private static volatile bool _migrating;
        private static int _legacyLayoutChecked;
        private static int _pendingCleanupChecked;
        /// <summary>串行化待清理目录的读改写，避免并发迁移丢失记录。</summary>
        private static readonly object PendingCleanupGate = new();

        /// <summary>书籍 Id 必须是 32 位十六进制 GUID（LibraryBook.Id 的生成格式）。
        /// library.json 可被外部编辑，含路径分隔符 / .. 的 Id 绝不能用于拼磁盘路径，
        /// 否则启动时的目录迁移会递归删除任意目录。</summary>
        public static bool IsSafeBookId(string? id)
        {
            if (id is null || id.Length != 32) return false;
            foreach (var c in id)
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                    return false;
            return true;
        }

        /// <summary>用书 Id 拼接数据根下的子目录；Id 非法时返回 null，调用方必须跳过。</summary>
        private static string? BookDir(string root, string? id) =>
            IsSafeBookId(id) ? Path.Combine(root, id!) : null;

        /// <summary>是否正在迁移数据：迁移期间缓存写入会被暂停，避免新旧目录同时被改写。</summary>
        public static bool IsMigrating => _migrating;

        /// <summary>
        /// 等待可能正在进行的数据目录迁移完成。所有会写入数据目录的外部操作
        ///（文件激活导入等）必须先调用它：迁移对话框只是视觉模态，系统“打开方式”
        /// 的文件激活仍会投递进来；若不等待，新书可能写进旧根目录（在复制快照之后），
        /// 随后旧目录被删除而永久丢失。等待迁移结束后再导入，一律写入新目录。
        /// </summary>
        public static async Task WaitForMigrationAsync()
        {
            await MigrationGate.WaitAsync();
            MigrationGate.Release();
        }

        /// <summary>获取迁移锁：持有期间数据目录不会被切换。
        /// 迁移进行中会等待其完成，返回后 <see cref="DataRoot"/> 已指向新目录。
        /// 调用方必须用 <c>using</c> 及时释放，否则后续迁移会被永久阻塞。</summary>
        public static async Task<IDisposable> AcquireMigrationLockAsync()
        {
            await MigrationGate.WaitAsync().ConfigureAwait(false);
            return new MigrationLockLease();
        }

        private sealed class MigrationLockLease : IDisposable
        {
            public void Dispose() => MigrationGate.Release();
        }

        /// <summary>应用数据不可用时的稳定回退目录（惰性求值，避免每次访问都重试失败路径）。</summary>
        private static string? _defaultRootFallback;

        /// <summary>应用本地存储目录（默认数据根目录）。</summary>
        public static string DefaultRoot
        {
            get
            {
                try { return ApplicationData.Current.LocalFolder.Path; }
                catch
                {
                    // 未打包运行 / 应用数据不可用时必须退回“用户级持久目录”。
                    // 旧实现退回 %TEMP%：系统清理临时目录会把书籍、进度、书签、日志一起删光，
                    // 而且用户完全看不到异常。这里不写 App.Trace——日志目录本身依赖
                    // DefaultRoot，在失败路径里记日志会形成无限递归。
                    return _defaultRootFallback ??= ResolveStableFallback();
                }
            }
        }

        private static string ResolveStableFallback()
        {
            var localAppData = Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData);
            return string.IsNullOrEmpty(localAppData)
                ? Path.Combine(Path.GetTempPath(), "Yuedu")
                : Path.Combine(localAppData, "Yuedu");
        }

        /// <summary>当前数据根目录：设置里选择的目录；未设置时使用应用本地存储。</summary>
        public static string DataRoot => NormalizeRoot(ReaderSettings.Current.DataDirectory);

        public static string LibraryRoot => Path.Combine(DataRoot, LibraryFolderName);
        public static string LogsRoot => Path.Combine(DataRoot, LogsFolderName);

        /// <summary>
        /// 把数据根目录切到 newRoot（空字符串 = 恢复默认本地存储），并把旧目录里的
        /// 书籍 / 分页缓存 / 日志完整迁移过去。只有书籍文件全部复制成功才切换设置；
        /// 任一关键文件失败都会保持原目录不变，不会出现“设置换了、书却没搬过去”的状态。
        /// </summary>
        public static async Task<StorageMigrationResult> ChangeDataRootAsync(string? newRoot)
        {
            var normalized = NormalizeRoot(newRoot);
            // 回滚 catch 也要用旧根目录，必须在 try 之外求值。
            var current = NormalizeRoot(ReaderSettings.Current.DataDirectory);
            // 全程保持在调用方（UI）上下文：本方法要枚举 Books、改写 LibraryBook 属性，
            // 二者都与书架绑定集合线程亲和；后台 Task.Run 只处理已取好的值快照。
            await MigrationGate.WaitAsync();
            string previousSetting = "";
            bool settingChanged = false;
            bool rebased = false;
            bool switched = false;
            try
            {
                if (SamePath(current, normalized))
                    return new StorageMigrationResult { Success = true, Message = "数据目录未变化" };

                if (!await Task.Run(() => CanUseAsRoot(normalized)))
                    return new StorageMigrationResult { Success = false, Message = "目标文件夹不可写，请选择其他位置" };

                // UI 线程取快照：后台 Task.Run 不再枚举 UI 绑定的集合，
                // 也便于统一过滤非法 Id。
                var bookIds = LibraryService.Books
                    .Select(b => b.Id)
                    .Where(IsSafeBookId)
                    .ToArray();

                _migrating = true;
                try
                {
                    // 先把书库元数据写入旧目录，保证迁移时旧目录数据是最新的。
                    // 这里必须确认写盘成功：旧目录数据若不完整，复制出去的新目录
                    // 也会缺书，后续即使切换成功也无法恢复。
                    if (!await LibraryService.SaveVerifiedAsync())
                        return new StorageMigrationResult
                        {
                            Success = false,
                            Message = "迁移前无法写入当前书库数据，已取消迁移（原目录保持不变）"
                        };
                    var (copied, failed, skipped) =
                        await Task.Run(() => CopyAllData(current, normalized, bookIds));
                    if (failed > 0)
                    {
                        return new StorageMigrationResult
                        {
                            Success = false,
                            CopiedFiles = copied,
                            FailedFiles = failed,
                            Message = $"有 {failed} 个书籍文件无法复制，已取消迁移（原目录保持不变）"
                        };
                    }

                    // 复制成功后切换设置，并把书库里记录的绝对路径改到新目录
                    previousSetting = ReaderSettings.Current.DataDirectory;
                    settingChanged = true;
                    var targetSetting = IsDefaultRoot(normalized) ? "" : normalized;
                    ReaderSettings.Current.DataDirectory = targetSetting;
                    // 设置必须真正保存成功，否则重启后会回到旧目录而旧数据可能已被清理
                    if (!SamePath(NormalizeRoot(ReaderSettings.Current.DataDirectory), normalized))
                    {
                        ReaderSettings.Current.DataDirectory = previousSetting;
                        settingChanged = false;
                        return new StorageMigrationResult
                        {
                            Success = false,
                            CopiedFiles = copied,
                            Message = "无法保存数据目录设置，已取消迁移（原目录保持不变）"
                        };
                    }
                    RebaseBookPaths(current, normalized);
                    rebased = true;
                    var metaSaved = await LibraryService.SaveVerifiedAsync();

                    // 元数据必须实际写进新目录才算迁移完成，否则回滚到旧目录
                    var newMetaFile = Path.Combine(normalized, LibraryFolderName, "library.json");
                    if (!metaSaved || !File.Exists(newMetaFile))
                    {
                        ReaderSettings.Current.DataDirectory = previousSetting;
                        settingChanged = false;
                        RebaseBookPaths(normalized, current);
                        rebased = false;
                        if (!await LibraryService.SaveVerifiedAsync())
                            App.Trace("storage migration rollback: 元数据回写原目录失败");
                        return new StorageMigrationResult
                        {
                            Success = false,
                            CopiedFiles = copied,
                            Message = "无法写入新目录中的书库数据，已恢复原目录"
                        };
                    }

                    switched = true;
                    if (skipped > 0)
                        App.Trace($"storage migration skipped {skipped} cache/log files");
                    return new StorageMigrationResult { Success = true, CopiedFiles = copied };
                }
                finally
                {
                    _migrating = false;
                    if (switched)
                        _ = Task.Run(async () =>
                        {
                            // 与 ChangeDataRootAsync / CleanupPendingRootsAsync 共用迁移锁：
                            // 后台清理期间不允许再次切换数据目录，删除前再确认一次
                            // 当前数据根不是旧根（用户可能已切回），避免误删刚迁回的数据。
                            await MigrationGate.WaitAsync();
                            try
                            {
                                if (SamePath(NormalizeRoot(ReaderSettings.Current.DataDirectory), current))
                                    return;
                                // 正在阅读的书句柄还开着，旧副本可能删不掉：记下来下次启动再清理
                                if (!TryDeleteOldData(current, normalized, bookIds))
                                    AddPendingCleanupRoot(current);
                            }
                            catch (Exception ex)
                            {
                                App.Trace($"storage old data cleanup failed: {ex.Message}");
                            }
                            finally { MigrationGate.Release(); }
                        });
                }
            }
            catch (Exception ex)
            {
                App.Trace($"storage migration failed: {ex}");
                // 迁移中途抛异常时，设置可能已指向新目录、书籍路径可能已 rebase。
                // 不回滚就会留下「设置与数据不一致」的状态：重启后书全是死链。
                if (!switched && (settingChanged || rebased))
                {
                    try
                    {
                        if (settingChanged)
                            ReaderSettings.Current.DataDirectory = previousSetting;
                        if (rebased)
                        {
                            RebaseBookPaths(normalized, current);
                            rebased = false;
                        }
                        // 回滚后的路径同步写回原目录，保证内存与磁盘一致
                        if (!await LibraryService.SaveVerifiedAsync())
                            App.Trace("storage migration rollback: 元数据回写原目录失败");
                    }
                    catch (Exception rollbackEx)
                    {
                        App.Trace($"storage migration rollback failed: {rollbackEx}");
                    }
                }
                return new StorageMigrationResult
                {
                    Success = false,
                    Message = "迁移数据时出错：" + ex.Message
                };
            }
            finally
            {
                MigrationGate.Release();
            }
        }

        /// <summary>
        /// 旧版自定义缓存目录把分页索引直接写在根目录下的书 id 子目录里；
        /// 新版统一放到 PaginationCache 子目录。启动时一次性迁移（仅在旧布局存在时执行）。
        /// </summary>
        public static async Task UpgradeLegacyCustomLayoutAsync(IEnumerable<string> knownIds)
        {
            if (Interlocked.Exchange(ref _legacyLayoutChecked, 1) != 0) return;
            if (string.IsNullOrWhiteSpace(ReaderSettings.Current.DataDirectory)) return;

            await MigrationGate.WaitAsync();
            try
            {
            var root = DataRoot;
            var paginationRoot = Path.Combine(root, PaginationFolderName);
            if (Directory.Exists(paginationRoot)) return;

            // 调用方已在 UI 线程取好快照；后台线程绝不枚举 UI 绑定集合，
            // 也只保留合法 Id，避免把带 .. 的 Id 拼进 Directory.Move / Delete。
            var ids = knownIds.Where(IsSafeBookId).ToArray();
            if (ids.Length == 0) return;

            await Task.Run(() =>
            {
                foreach (var id in ids)
                {
                    var legacy = BookDir(root, id);
                    if (legacy == null || !Directory.Exists(legacy)) continue;
                    try
                    {
                        Directory.CreateDirectory(paginationRoot);
                        var dest = Path.Combine(paginationRoot, id);
                        if (!Directory.Exists(dest))
                        {
                            Directory.Move(legacy, dest);
                        }
                        else
                        {
                            int copied = 0, failed = 0;
                            CopyTree(legacy, dest, critical: false, ref copied, ref failed);
                            // 复制失败（文件被占用/磁盘错误）时保留源目录：缓存可重建，
                            // 但若先删源再发现缺文件，索引就丢了且会触发长时间重新预分页。
                            if (failed == 0)
                                Directory.Delete(legacy, true);
                            else
                                App.Trace($"legacy pagination layout: {failed} file(s) failed to copy, keeping source '{id}'");
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"legacy pagination layout upgrade failed '{id}': {ex.Message}");
                    }
                }
            }).ConfigureAwait(false);
            }
            finally { MigrationGate.Release(); }
        }

        /// <summary>
        /// 复制旧根下的全部应用数据。返回（书籍文件成功数, 书籍文件失败数, 缓存/日志跳过数）。
        /// 书籍是关键数据，失败会中止迁移；分页缓存与日志可重新生成，失败只记录不阻断。
        /// library.json 也一并复制：切换设置后若在重写元数据前崩溃，新目录仍有可用书库。
        /// </summary>
        private static (int Copied, int Failed, int Skipped) CopyAllData(
            string oldRoot, string newRoot, IReadOnlyList<string> bookIds)
        {
            int copied = 0, failed = 0, skipped = 0;

            CopyTree(Path.Combine(oldRoot, LibraryFolderName),
                Path.Combine(newRoot, LibraryFolderName),
                critical: true, ref copied, ref failed);

            var paginationSource = Path.Combine(oldRoot, PaginationFolderName);
            var paginationDest = Path.Combine(newRoot, PaginationFolderName);
            var paginationFailed = 0;
            CopyTree(paginationSource, paginationDest, critical: false, ref copied, ref paginationFailed);
            skipped += paginationFailed;

            var logsFailed = 0;
            CopyTree(Path.Combine(oldRoot, LogsFolderName),
                Path.Combine(newRoot, LogsFolderName),
                critical: false, ref copied, ref logsFailed);
            skipped += logsFailed;

            // 旧版自定义缓存目录：分页索引曾直接放在根目录的书 id 子目录下。
            // bookIds 是调用方在 UI 线程取好的快照，后台线程不再枚举 UI 绑定集合。
            if (!Directory.Exists(paginationSource))
            {
                foreach (var id in bookIds)
                {
                    var legacy = BookDir(oldRoot, id);
                    if (legacy == null || !Directory.Exists(legacy)) continue;
                    var dest = BookDir(paginationDest, id);
                    if (dest == null) continue;
                    var legacyFailed = 0;
                    CopyTree(legacy, dest, critical: false, ref copied, ref legacyFailed);
                    skipped += legacyFailed;
                }
            }

            return (copied, failed, skipped);
        }

        /// <summary>
        /// 递归复制目录。目标文件先写成 .migrating 临时文件再原子替换，
        /// 避免复制中断留下半截文件。文件列表在创建目标目录前就先快照，
        /// 因此目标目录即使恰好位于源目录内部也不会被递归复制。
        /// 逐文件走流复制而不是 File.Copy：File.Copy 会沿用源文件的加密属性，
        /// 目标盘/文件夹不支持 EFS 时每个文件都会报“could not be encrypted”而全部失败。
        /// </summary>
        private static void CopyTree(string sourceDir, string destDir, bool critical,
            ref int copied, ref int failed)
        {
            if (!Directory.Exists(sourceDir)) return;
            if (SamePath(sourceDir, destDir)) return;

            string[] files;
            try
            {
                files = Directory.GetFiles(sourceDir, "*", SearchOption.AllDirectories);
            }
            catch (Exception ex)
            {
                // 计数不再区分 critical：调用方（legacy 升级）依赖 failed == 0 判断
                // “复制完整、可以删源”，非关键文件的失败同样意味着复制不完整。
                failed++;
                App.Trace($"storage migration scan failed '{sourceDir}': {ex.Message}");
                return;
            }

            foreach (var source in files)
            {
                var relative = Path.GetRelativePath(sourceDir, source);
                var dest = Path.Combine(destDir, relative);
                var tmp = dest + ".migrating";
                try
                {
                    var dir = Path.GetDirectoryName(dest);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    CopyFileContent(source, tmp);
                    File.Move(tmp, dest, overwrite: true);
                    if (critical) copied++;
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    // 失败一律计数：非关键目录的复制失败也会让 legacy 升级保留源目录。
                    failed++;
                    App.Trace($"storage migration copy failed '{source}': {ex.Message}");
                }
            }
        }

        /// <summary>
        /// 按内容逐字节复制到新文件（不继承源文件的加密/隐藏/只读等属性）。
        /// 源文件允许其他线程同时读写：迁移期间日志仍可能在追加。
        /// </summary>
        private static void CopyFileContent(string source, string dest)
        {
            using var src = new FileStream(source, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var dst = new FileStream(dest, FileMode.Create, FileAccess.Write,
                FileShare.None, 81920, FileOptions.SequentialScan);
            src.CopyTo(dst, 81920);
        }

        /// <summary>
        /// 启动自检的异步路径修复：书库里记录的路径若不在当前书籍目录（例如迁移途中崩溃、
        /// 元数据仍是旧路径），只要新书籍目录里存在对应文件就自动修正，避免书变成打不开的死链。
        /// 磁盘探测（每本书的 File.Exists）放线程池，UI 线程只应用结果。
        /// 冷启动时若遗留大量旧路径，同步逐本探测会卡住首屏数百毫秒到数秒。
        /// 必须在 UI 线程调用（集合与属性变更线程亲和）。
        /// </summary>
        public static async Task<bool> RepairBookPathsAsync()
        {
            var libraryRoot = LibraryRoot;
            var prefix = Path.TrimEndingDirectorySeparator(libraryRoot) + Path.DirectorySeparatorChar;

            // UI 线程取快照：只带值，不在后台枚举/改写绑定集合
            var snapshot = LibraryService.Books
                .Where(b => !string.IsNullOrEmpty(b.Id))
                .Select(b => (Book: b, b.Id, b.FilePath, b.CoverPath))
                .ToArray();

            // 后台逐本做 File.Exists 探测，只返回需要修正的结果
            var fixes = await Task.Run(() =>
            {
                var list = new List<(Models.LibraryBook Book, string? File, string? Cover)>();
                foreach (var s in snapshot)
                {
                    string? Repair(string? path)
                    {
                        if (string.IsNullOrEmpty(path)) return null;
                        if (!IsSafeBookId(s.Id)) return null;
                        if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
                        var fileName = Path.GetFileName(path);
                        if (fileName.Length == 0) return null;
                        var candidate = Path.Combine(libraryRoot, s.Id, fileName);
                        return File.Exists(candidate) ? candidate : null;
                    }
                    var f = Repair(s.FilePath);
                    var c = Repair(s.CoverPath);
                    if (f != null || c != null) list.Add((s.Book, f, c));
                }
                return list;
            }).ConfigureAwait(true);

            if (fixes.Count == 0) return false;
            bool changed = false;
            // 修复结果写回的是 UI 绑定对象，必须与 Books 一样在 UI 线程应用。
            bool applied = await LibraryService.RunOnUiThreadForBooksAsync(() =>
            {
                foreach (var fix in fixes)
                {
                    if (fix.File != null) { fix.Book.FilePath = fix.File; changed = true; }
                    if (fix.Cover != null) { fix.Book.CoverPath = fix.Cover; changed = true; }
                }
            }).ConfigureAwait(false);
            return applied && changed;
        }

        /// <summary>
        /// 迁移成功后清理旧目录里的应用数据；失败只记录，不影响已切换的新目录。
        /// 只删除能明确识别为应用自有的条目：数据目录由用户指定，用户可能把其他
        /// 文件/目录放进 Library、PaginationCache、logs（甚至与旧版同名），整目录
        /// 递归删除会误删用户数据。混杂用户内容的目录保留，应用自有条目照删。
        /// 返回是否已全部处理（无可删内容也算成功），false 时由调用方记录待下次重试。
        /// </summary>
        private static bool TryDeleteOldData(string oldRoot, string newRoot, IReadOnlyList<string> bookIds)
        {
            // 新旧根目录相同或互相嵌套（用户把数据目录设成了子目录）时绝不删除，
            // 否则可能把刚复制好的新数据一起删掉。
            if (IsSameOrNested(oldRoot, newRoot)) return true;

            var hadPaginationCache = Directory.Exists(Path.Combine(oldRoot, PaginationFolderName));
            var allDeleted = true;
            if (!DeleteOwnedEntries(Path.Combine(oldRoot, LibraryFolderName), IsOwnedLibraryEntry)) allDeleted = false;
            if (!DeleteOwnedEntries(Path.Combine(oldRoot, PaginationFolderName), IsOwnedPaginationEntry)) allDeleted = false;
            if (!DeleteOwnedEntries(Path.Combine(oldRoot, LogsFolderName), IsOwnedLogEntry)) allDeleted = false;

            // 旧版自定义缓存目录里的分页索引；只使用调用方在 UI 线程取好的合法 Id 快照
            if (!hadPaginationCache)
            {
                foreach (var id in bookIds)
                {
                    var dir = BookDir(oldRoot, id);
                    if (dir == null) continue;
                    if (!DeleteOwnedEntries(dir, IsOwnedPaginationEntry)) allDeleted = false;
                }
            }
            return allDeleted;
        }

        /// <summary>书库目录里的应用自有条目：library.json* 元数据文件，或 32 位十六进制书目录。</summary>
        private static bool IsOwnedLibraryEntry(FileSystemInfo entry) =>
            entry is DirectoryInfo
                ? IsSafeBookId(entry.Name)
                : entry.Name.StartsWith("library.json", StringComparison.OrdinalIgnoreCase);

        /// <summary>分页缓存目录里的应用自有条目：32 位十六进制书目录、16 位十六进制
        /// layoutKey.json，或写盘临时文件 {16hex}.json.{32hex}.tmp。</summary>
        private static bool IsOwnedPaginationEntry(FileSystemInfo entry)
        {
            if (entry is DirectoryInfo) return IsSafeBookId(entry.Name);
            var name = entry.Name;
            if (IsPaginationLayoutFileName(name)) return true;
            if (!name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) return false;
            var parts = Path.GetFileNameWithoutExtension(name).Split('.');
            return parts.Length == 3 &&
                   parts[0].Length == 16 && parts[0].All(Uri.IsHexDigit) &&
                   parts[1].Equals("json", StringComparison.OrdinalIgnoreCase) &&
                   parts[2].Length == 32 && parts[2].All(Uri.IsHexDigit);
        }

        /// <summary>旧版分页索引的文件名格式：16 位十六进制 + ".json"。</summary>
        private static bool IsPaginationLayoutFileName(string name)
        {
            if (name.Length != 21 || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                return false;
            for (int i = 0; i < 16; i++)
                if (!Uri.IsHexDigit(name[i])) return false;
            return true;
        }

        /// <summary>日志目录里的应用自有条目：*.log 文件。</summary>
        private static bool IsOwnedLogEntry(FileSystemInfo entry) =>
            entry is FileInfo && entry.Extension.Equals(".log", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// 删除 dir 顶层中满足 predicate 的条目；不认识的文件/目录原样保留。
        /// 删完为空则连目录一起删；仍留有用户内容时保留目录并记日志。
        /// 返回“所有应删条目都已删掉”（目录不存在或没有可删内容也返回 true）。
        /// </summary>
        private static bool DeleteOwnedEntries(string dir, Func<FileSystemInfo, bool> isOwned)
        {
            if (!Directory.Exists(dir)) return true;
            var allDeleted = true;
            FileSystemInfo[] entries;
            try
            {
                entries = new DirectoryInfo(dir).GetFileSystemInfos();
            }
            catch (Exception ex)
            {
                App.Trace($"storage cleanup scan failed '{dir}': {ex.Message}");
                return false;
            }
            foreach (var entry in entries)
            {
                if (!isOwned(entry)) continue;
                try
                {
                    if (entry is DirectoryInfo sub)
                    {
                        sub.Refresh();
                        if (!sub.Exists) continue;
                        sub.Delete(recursive: true);
                    }
                    else
                    {
                        entry.Refresh();
                        if (entry.Exists) entry.Delete();
                    }
                }
                catch (Exception ex)
                {
                    // 正在阅读的书文件被占用时删除会失败：保留旧副本不影响新目录使用
                    App.Trace($"storage cleanup failed '{entry.FullName}': {ex.Message}");
                    allDeleted = false;
                }
            }
            int kept;
            try { kept = Directory.EnumerateFileSystemEntries(dir).Count(); }
            catch (Exception ex)
            {
                App.Trace($"storage cleanup recheck failed '{dir}': {ex.Message}");
                return false;
            }
            if (kept == 0)
            {
                try { Directory.Delete(dir); }
                catch (Exception ex)
                {
                    App.Trace($"storage cleanup rmdir failed '{dir}': {ex.Message}");
                    allDeleted = false;
                }
            }
            else
            {
                App.Trace($"storage cleanup kept {kept} foreign entr{(kept == 1 ? "y" : "ies")} in '{dir}'");
            }
            return allDeleted;
        }

        /// <summary>
        /// 重试清理上次迁移残留的旧目录。启动时书籍句柄已释放，被占用的文件这时能删掉。
        /// 另外当数据目录已改到自定义位置时，默认本地存储里的旧数据也一并清理
        /// （旧版本迁移时被占用而遗留的副本）。每个进程只执行一次；仍删不掉就继续保留。
        /// </summary>
        public static async Task CleanupPendingRootsAsync(IEnumerable<string> knownIds)
        {
            if (Interlocked.Exchange(ref _pendingCleanupChecked, 1) != 0) return;
            // 与 ChangeDataRootAsync 同一把锁：否则这里按旧 DataRoot 判断出的“旧目录”
            // 可能在后台删除期间被用户重新切回，刚迁移进去的数据被误删。
            await MigrationGate.WaitAsync();
            try
            {
            List<string> pending;
            lock (PendingCleanupGate)
                pending = LoadPendingCleanupRoots();
            var current = DataRoot;
            var defaultRoot = NormalizeRoot(DefaultRoot);
            // 只有新目录里确实已有可用书库时才清理默认目录，避免误删唯一的数据
            var cleanDefault = !SamePath(current, defaultRoot)
                              && File.Exists(Path.Combine(current, LibraryFolderName, "library.json"));
            if (pending.Count == 0 && !cleanDefault) return;
            // 调用方已在 UI 线程取好快照，后台线程不再枚举 UI 绑定集合
            var bookIds = knownIds.Where(IsSafeBookId).ToArray();
            var processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                await Task.Run(() =>
                {
                    foreach (var raw in pending)
                    {
                        var oldRoot = NormalizeRoot(raw);
                        // 已回到该目录或新旧互相嵌套时不会真正删除，属于已处理完毕
                        if (TryDeleteOldData(oldRoot, current, bookIds))
                            processed.Add(oldRoot);
                        else
                            App.Trace($"storage pending cleanup failed '{oldRoot}'");
                    }
                    if (cleanDefault && TryDeleteOldData(defaultRoot, current, bookIds))
                        App.Trace($"storage legacy cleanup done '{defaultRoot}'");
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                App.Trace($"storage pending cleanup error: {ex.Message}");
            }
            finally
            {
                // 基于「当前」列表移除成功项，而不是覆盖写回自己读到的旧值：
                // 迁移后台任务可能在此期间追加了新的待清理目录。
                lock (PendingCleanupGate)
                {
                    var remaining = LoadPendingCleanupRoots()
                        .Where(p => !processed.Contains(NormalizeRoot(p)))
                        .ToList();
                    ReaderSettings.Current.PendingCleanupRoots = string.Join("\n", remaining);
                }
            }
            if (pending.Count > 0)
                App.Trace($"storage pending cleanup done: {pending.Count} processed: {processed.Count}");
            }
            finally { MigrationGate.Release(); }
        }

        private static List<string> LoadPendingCleanupRoots()
        {
            var raw = ReaderSettings.Current.PendingCleanupRoots;
            if (string.IsNullOrWhiteSpace(raw)) return new List<string>();
            return raw.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(s => s.Trim())
                .Where(s => s.Length > 0)
                .ToList();
        }

        private static void AddPendingCleanupRoot(string root)
        {
            lock (PendingCleanupGate)
            {
                var list = LoadPendingCleanupRoots();
                if (list.Any(p => SamePath(NormalizeRoot(p), root))) return;
                list.Add(root);
                ReaderSettings.Current.PendingCleanupRoots = string.Join("\n", list);
                App.Trace($"storage cleanup deferred to next launch '{root}'");
            }
        }

        /// <summary>把书库里记录的绝对路径从旧书籍目录改到新书籍目录。</summary>
        private static void RebaseBookPaths(string oldRoot, string newRoot)
        {
            var oldLibrary = Path.Combine(oldRoot, LibraryFolderName);
            var newLibrary = Path.Combine(newRoot, LibraryFolderName);
            foreach (var book in LibraryService.Books)
            {
                book.FilePath = RebasePath(book.FilePath, oldLibrary, newLibrary);
                book.CoverPath = RebasePath(book.CoverPath, oldLibrary, newLibrary);
            }
        }

        private static string RebasePath(string path, string oldPrefix, string newPrefix)
        {
            if (string.IsNullOrEmpty(path)) return path;
            try
            {
                var full = Path.GetFullPath(path);
                var prefix = Path.TrimEndingDirectorySeparator(oldPrefix) + Path.DirectorySeparatorChar;
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return path;
                return Path.Combine(newPrefix, Path.GetRelativePath(oldPrefix, full));
            }
            catch
            {
                return path;
            }
        }

        /// <summary>确认目录存在且可写：写一个探测文件再立即删除。</summary>
        private static bool CanUseAsRoot(string root)
        {
            if (IsDefaultRoot(root)) return true;
            // 唯一文件名：固定名字会与用户自己的同名文件冲突，探测完顺手删掉它就会误删用户数据
            var probe = Path.Combine(root, ".yuedu-write-test-" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(root);
                File.WriteAllText(probe, "ok");
                File.Delete(probe);
                return true;
            }
            catch (Exception ex)
            {
                App.Trace($"storage root not writable '{root}': {ex.Message}");
                try { if (File.Exists(probe)) File.Delete(probe); } catch { }
                return false;
            }
        }

        /// <summary>空字符串 / 空白 → 默认目录；否则取绝对路径并去掉结尾分隔符。</summary>
        private static string NormalizeRoot(string? configured)
        {
            var raw = configured?.Trim() ?? "";
            if (raw.Length == 0)
                return Path.TrimEndingDirectorySeparator(DefaultRoot);
            try
            {
                return Path.TrimEndingDirectorySeparator(Path.GetFullPath(raw));
            }
            catch
            {
                return Path.TrimEndingDirectorySeparator(raw);
            }
        }

        private static bool IsDefaultRoot(string root) => SamePath(root, DefaultRoot);

        private static bool SamePath(string a, string b) =>
            string.Equals(Path.TrimEndingDirectorySeparator(a),
                Path.TrimEndingDirectorySeparator(b), StringComparison.OrdinalIgnoreCase);

        /// <summary>两个目录相同，或其中一个是另一个的子目录。</summary>
        private static bool IsSameOrNested(string a, string b)
        {
            var pa = Path.TrimEndingDirectorySeparator(a) + Path.DirectorySeparatorChar;
            var pb = Path.TrimEndingDirectorySeparator(b) + Path.DirectorySeparatorChar;
            return pa.StartsWith(pb, StringComparison.OrdinalIgnoreCase) ||
                   pb.StartsWith(pa, StringComparison.OrdinalIgnoreCase);
        }
    }
}
