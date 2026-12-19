using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using 只是阅读.Models;

namespace 只是阅读.Services
{
    /// <summary>
    /// 与排版无关的「目录估算页码表」。只按每章正文字符数分配页数：字号、字体、
    /// 行距、边距、栏数、窗口尺寸等任何版式变化都不会改变估算结果，因此目录页码
    /// 一旦算出就不再随排版重排，彻底消除「改边距/拖窗口 → 全书逐章重测」的卡顿。
    ///
    /// 估算只用于目录/进度等展示，跳转、锚点、书签仍走正文锚点，
    /// 不依赖这些数字。按书持久化为 <c>toc-estimate.json</c>，与 sizes.json 同目录，
    /// 仅在内容哈希（ContentHash）或章节数变化时重算；版式变化永不失效。
    /// </summary>
    public static class TocEstimateService
    {
        private const string FileName = "toc-estimate.json";
        /// <summary>字符计数口径变更后递增，旧缓存必须重算，不能因 ContentHash 未变而沿用。
        /// v2：EPUB 改为按清洗后 body 节点计数，与锚点偏移同口径。
        /// v3：缓存同时保存全部锚点偏移，未访问章节的目录页码也按正文位置估算。</summary>
        private const int CacheVersion = 3;

        private static readonly JsonSerializerOptions JsonOptions = new()
        {
            PropertyNameCaseInsensitive = true
        };

        private sealed class EstimateFile
        {
            public int Version { get; set; }
            public string ContentHash { get; set; } = "";
            public int ChapterCount { get; set; }
            /// <summary>每章估算页数（与下标同序），至少 1。</summary>
            public int[] ChapterPages { get; set; } = Array.Empty<int>();
            /// <summary>每章的锚点 id → 正文字符偏移，供目录按正文位置估算章内页。</summary>
            public Dictionary<int, Dictionary<string, int>> AnchorOffsets { get; set; } = new();
        }

        /// <summary>返回给阅读页的估算结果：章页数 + 全部锚点正文偏移。</summary>
        public sealed class EstimateResult
        {
            public int[] ChapterPages { get; init; } = Array.Empty<int>();
            public Dictionary<int, Dictionary<string, int>> AnchorOffsets { get; init; } = new();
        }

        /// <summary>每「页」的估算字符数。按中文默认字号/版心调校，仅决定数字量级，
        /// 不追求与任一具体版式的真实页数相等；各章按同一常量折算，比例保持稳定。</summary>
        private const int CharsPerPage = 750;

        /// <summary>把章节内某处的正文偏移折算成 0 起的估算页号，口径与
        /// <see cref="GetOrBuildAsync"/> 完全一致。目录据此按锚点的正文位置
        ///（而不是目录顺序）估算章内页：文件开头紧挨着的多个条目会落在同一页。</summary>
        public static int PageIndexAtCharOffset(int charOffset) =>
            charOffset <= 0 ? 0 : charOffset / CharsPerPage;

        private static string TablePath(LibraryBook book)
        {
            // 先校验再拼接：Id 含 NUL 时 Path.Combine 会先抛 ArgumentException。
            if (!StorageService.IsSafeBookId(book.Id)) return "";
            return Path.Combine(StorageService.LibraryRoot, book.Id, FileName);
        }

        /// <summary>
        /// 取（或构建）该书的估算页数表与锚点偏移。返回 null 表示无法估算（书源为空/章节数为 0）。
        /// 计算纯文本长度与锚点位置，不涉及任何 XAML 物化或 Measure/Arrange，成本远低于逐章排版测量。
        /// </summary>
        public static async Task<EstimateResult?> GetOrBuildAsync(LibraryBook book, IBookSource source,
            CancellationToken ct = default)
        {
            ct.ThrowIfCancellationRequested();
            int chapterCount = source.ChapterCount;
            if (chapterCount <= 0) return null;

            string hash = book.ContentHash ?? "";

            // 1) 命中缓存：与写侧一样在迁移锁内重算路径，避免迁移窗口读到旧数据根。
            EstimateResult? cached = null;
            using (await StorageService.AcquireMigrationLockAsync().ConfigureAwait(false))
            {
                ct.ThrowIfCancellationRequested();
                var readPath = TablePath(book);
                if (readPath.Length > 0 && File.Exists(readPath))
                {
                    try
                    {
                        var cachedText = await File.ReadAllTextAsync(readPath, ct).ConfigureAwait(false);
                        var table = JsonSerializer.Deserialize<EstimateFile>(cachedText, JsonOptions);
                        if (table != null &&
                            table.Version == CacheVersion &&
                            string.Equals(table.ContentHash, hash, StringComparison.OrdinalIgnoreCase) &&
                            table.ChapterCount == chapterCount &&
                            table.ChapterPages != null && table.ChapterPages.Length == chapterCount &&
                            table.ChapterPages.All(p => p > 0) &&
                            table.AnchorOffsets != null)
                        {
                            cached = new EstimateResult
                            {
                                ChapterPages = table.ChapterPages,
                                AnchorOffsets = table.AnchorOffsets
                            };
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"TocEstimate: read cache failed: {ex.Message}");
                    }
                }
            }
            if (cached != null) return cached;

            // 2) 构建：逐章一次解析，同时取得同口径的正文字符数与全部锚点偏移
            //（无 XAML、无图片解码；EPUB 走清洗后 body DOM，不再把 head/title 和实体字面量算进来）
            var pages = new int[chapterCount];
            var anchorOffsets = new Dictionary<int, Dictionary<string, int>>();
            for (int i = 0; i < chapterCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                var data = await source.GetChapterEstimateDataAsync(i, ct).ConfigureAwait(false);
                pages[i] = Math.Max(1, (int)Math.Ceiling(data.Chars / (double)CharsPerPage));
                if (data.AnchorOffsets.Count > 0) anchorOffsets[i] = data.AnchorOffsets;
            }

            // 3) 落盘（后台、失败不影响展示）；迁移后路径已变，这里只判断当前根。
            if (TablePath(book).Length > 0)
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        // 与 sizes.json 同口径：迁移期间不得写盘，且迁移完成后必须
                        // 重新计算路径，否则会把缓存写回已被切换/清理的旧数据根。
                        using var migrationLock = await StorageService.AcquireMigrationLockAsync()
                            .ConfigureAwait(false);
                        var writePath = TablePath(book);
                        if (writePath.Length == 0) return;
                        var id = book.Id;
                        // 估算期间书可能已被删除：不得为它重建目录。
                        if (LibraryService.IsBookRemoved(id)) return;
                        var dir = Path.GetDirectoryName(writePath)!;
                        if (!Directory.Exists(dir)) return;

                        var table = new EstimateFile
                        {
                            Version = CacheVersion,
                            ContentHash = hash,
                            ChapterCount = chapterCount,
                            ChapterPages = pages,
                            AnchorOffsets = anchorOffsets
                        };
                        var json = JsonSerializer.Serialize(table, JsonOptions);
                        var bytes = Encoding.UTF8.GetBytes(json);
                        var tmp = writePath + $".{Guid.NewGuid():N}.tmp";
                        try
                        {
                            using (var stream = new FileStream(tmp, FileMode.Create,
                                FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
                            {
                                await stream.WriteAsync(bytes, 0, bytes.Length).ConfigureAwait(false);
                                await stream.FlushAsync().ConfigureAwait(false);
                                stream.Flush(flushToDisk: true);
                            }
                            File.Move(tmp, writePath, overwrite: true);
                        }
                        finally
                        {
                            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                        }
                    }
                    catch (Exception ex)
                    {
                        App.Trace($"TocEstimate: save cache failed: {ex.Message}");
                    }
                });
            }
            return new EstimateResult
            {
                ChapterPages = pages,
                AnchorOffsets = anchorOffsets
            };
        }
    }
}
