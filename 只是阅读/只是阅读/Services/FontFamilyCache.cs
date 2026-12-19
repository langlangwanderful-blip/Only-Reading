using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;

namespace 只是阅读.Services
{
    /// <summary>
    /// FontFamily 共享缓存：FontFamily 与画刷一样是可跨元素共享的 XAML
    /// 资源类型（StaticResource 本来就是同一实例挂在成千上万元素上）。
    /// 旧版每个段落/Run/注音列都 new 一个 FontFamily，整章产生数千个无谓的
    /// DependencyObject 分配；这里按族名全局复用，渲染结果完全一致。
    /// 解析与排版只在 UI 线程发生，锁仅为防御性保证字典不被并发破坏。
    /// </summary>
    public static class FontFamilyCache
    {
        private static readonly Dictionary<string, FontFamily> Cache =
            new(StringComparer.Ordinal);
        /// <summary>书内 @font-face 注册的字体：族名（忽略大小写）→ FontFamily。
        /// 只在 CSS 里真的出现该族名时才生效，找不到就回退到用户字体。</summary>
        private static readonly Dictionary<string, FontFamily> EmbeddedByFamily =
            new(StringComparer.OrdinalIgnoreCase);
        /// <summary>书内嵌字体按“族名+字重+样式”精确匹配，避免 bold/italic 相互覆盖。</summary>
        private static readonly Dictionary<string, FontFamily> EmbeddedVariants =
            new(StringComparer.OrdinalIgnoreCase);
        /// <summary>本次会话写过的字体文件；退出时统一清理，避免长期无界增长。</summary>
        private static readonly HashSet<string> WrittenFontFiles =
            new(StringComparer.OrdinalIgnoreCase);
        private const long MaxEmbeddedFontBytes = 16L * 1024 * 1024;
        /// <summary>族名缓存上限：键可能来自 EPUB CSS 的任意 font-family 字符串，
        /// 无限累积会让每本读过的书都留下一批常驻 FontFamily（DependencyObject）。
        /// 达到上限后只为本次调用创建实例，不再写回字典；已被 XAML 元素引用的
        /// 字体对象不受影响，只是下次同名查询会重新创建。</summary>
        private const int MaxCachedFamilies = 256;
        /// <summary>书内嵌字体的族名上限：键同样来自 EPUB CSS 的任意字符串，
        /// 不能像普通缓存那样只限制 Cache 而让这个字典无限增长。达到上限后
        /// 新族名诚实返回 false（回退用户字体），不再出现「注册成功却永远
        /// 找不到字体」；正常一本书的族名数量远低于该值。</summary>
        private const int MaxEmbeddedFamilies = 512;

        public static FontFamily Get(string familyName)
        {
            lock (Cache)
            {
                if (!Cache.TryGetValue(familyName, out var family))
                {
                    family = new FontFamily(familyName);
                    if (Cache.Count < MaxCachedFamilies) Cache[familyName] = family;
                }
                return family;
            }
        }

        private static string FontKey(string familyName, string weight, string style) =>
            familyName.ToLowerInvariant() + "\u0000" + weight + "\u0000" + style;

        /// <summary>CSS font-family 命中的书内嵌字体：先按字重+样式精确匹配，
        /// 再退到 regular，最后退到该族任意已注册字体；未注册返回 null。</summary>
        public static FontFamily? FindEmbedded(string familyName,
            string weight = "400", string style = "normal")
        {
            if (string.IsNullOrWhiteSpace(familyName)) return null;
            lock (Cache)
            {
                if (EmbeddedVariants.TryGetValue(FontKey(familyName, weight, style), out var font))
                    return font;
                if (EmbeddedVariants.TryGetValue(FontKey(familyName, "400", "normal"), out font))
                    return font;
                return EmbeddedByFamily.TryGetValue(familyName, out font) ? font : null;
            }
        }

        /// <summary>
        /// 按需注册 EPUB 内嵌字体：字节写到应用本地 Fonts 目录后用
        /// ms-appdata URI 构造 FontFamily。任何失败都静默降级到用户字体，
        /// 不影响章节渲染；同一个族名全书只解压/写盘一次。
        /// </summary>
        public static bool RegisterEmbeddedFont(string familyName, byte[] bytes,
            string weight = "400", string style = "normal")
        {
            if (string.IsNullOrWhiteSpace(familyName) || bytes.Length == 0 ||
                bytes.Length > MaxEmbeddedFontBytes) return false;
            // FontFamily 是 DependencyObject，只能在 UI 线程创建。调用方若从
            // 后台任务进入会抛 RPC_E_WRONG_THREAD 并被上层 catch 吞掉。
            // 用当前线程的 DispatcherQueue 判断，而不是 App.MainWindowInstance：
            // 后者在窗口未创建 / 已关闭时为 null，检查会被整段跳过。
            if (Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread() == null)
            {
                App.Trace($"embedded font '{familyName}': not on UI thread, fallback to user font");
                return false;
            }
            // 不能按族名提前返回：两本书可能声明同名族但字体字节不同，
            // 后打开的书必须能覆盖，否则会拿前一本书的字形做测量与渲染。
            try
            {
                // 容量检查必须在哈希/写盘之前：超限后仍先写 16MB 字体再 return false，
                // 会让磁盘持续增长且没有任何清理路径。同名族允许覆盖（不同书可能
                // 声明同名但字节不同），因此只在新族名且已满时提前拒绝。
                lock (Cache)
                {
                    if (!EmbeddedVariants.ContainsKey(FontKey(familyName, weight, style)) &&
                        EmbeddedVariants.Count >= MaxEmbeddedFamilies)
                    {
                        App.Trace($"embedded font '{familyName}': family cache full " +
                                  $"({MaxEmbeddedFamilies}), fallback to user font");
                        return false;
                    }
                }
                // 写盘目录必须与 ms-appdata:///local/ 指向的 LocalFolder 完全一致。
                // MSIX 打包时 Environment.GetFolderPath(LocalApplicationData) 会重定向到
                // 包私有的 LocalCache\Local，与 LocalState 不是同一目录，字体必然加载失败。
                if (!TryGetFontsDirectory(out var dir, out var dirError))
                {
                    // 拿不到 LocalFolder 时 ms-appdata URI 同样不可用：诚实返回 false，
                    // 让调用方降级到用户字体，而不是「注册成功却加载不到字体」。
                    App.Trace($"embedded font '{familyName}': LocalFolder unavailable: {dirError}");
                    return false;
                }
                Directory.CreateDirectory(dir);
                // 文件名用字体内容哈希：同名族的不同字节会落到不同文件，
                // 不会跨书串味，也不会因 File.Exists 跳过覆盖。
                var id = Convert.ToHexString(SHA256.HashData(bytes))[..16];
                string ext = bytes.Length > 4 && bytes[0] == 'O' && bytes[1] == 'T' &&
                             bytes[2] == 'T' && bytes[3] == 'O' ? ".otf" : ".ttf";
                var file = Path.Combine(dir, id + ext);
                if (!File.Exists(file))
                {
                    // 原子落盘：相邻章节可能并发注册同一个字体，两个线程同时
                    // WriteAllBytes 会让其中一个抛 IOException 并静默丢掉该字体。
                    var tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        File.WriteAllBytes(tmp, bytes);
                        File.Move(tmp, file, overwrite: true);
                    }
                    finally
                    {
                        try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                    }
                }
                // 文件已经落盘就纳入退出清理：若第二次容量检查失败，
                // 下面的返回不能让这个字体文件成为没人负责的孤儿。
                // 与 CleanupOnExit 的遍历共用 Cache 锁：HashSet 不是线程安全的，
                // 并发注册（相邻章节预取）时锁外 Add 可能损坏内部结构。
                var uri = $"ms-appdata:///local/Fonts/{id}{ext}#{familyName}";
                var font = new FontFamily(uri);
                lock (Cache)
                {
                    WrittenFontFiles.Add(file);
                    if (!EmbeddedVariants.ContainsKey(FontKey(familyName, weight, style)) &&
                        EmbeddedVariants.Count >= MaxEmbeddedFamilies)
                    {
                        App.Trace($"embedded font '{familyName}': family cache full " +
                                  $"({MaxEmbeddedFamilies}), fallback to user font");
                        return false;
                    }
                    EmbeddedVariants[FontKey(familyName, weight, style)] = font;
                    // 只有 regular 或首次注册才作为兜底：避免 bold 覆盖 regular 后
                    // 所有未指定字重的文本都变成粗体字形。
                    if ((weight == "400" && style == "normal") ||
                        !EmbeddedByFamily.ContainsKey(familyName))
                        EmbeddedByFamily[familyName] = font;
                    // Get(uri) 直接命中，避免为同一字体反复 new FontFamily；
                    // 同样服从缓存上限，内嵌字体的 ms-appdata URI 不能把字典撑破
                    if (Cache.Count < MaxCachedFamilies) Cache[uri] = font;
                }
                return true;
            }
            catch (Exception ex)
            {
                App.Trace($"embedded font '{familyName}' failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>解析内嵌字体落盘目录（与 ms-appdata:///local/ 指向的 LocalFolder 一致）。
        /// 未打包运行 / 应用数据尚未初始化时返回 false，调用方必须降级而不是写别的目录。</summary>
        private static bool TryGetFontsDirectory(out string dir, out string error)
        {
            dir = string.Empty;
            error = string.Empty;
            try
            {
                var localRoot = Windows.Storage.ApplicationData.Current.LocalFolder.Path;
                dir = Path.Combine(localRoot, "Fonts");
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        /// <summary>启动时清理上次异常退出遗留的内嵌字体文件。
        /// 正常退出走 <see cref="CleanupOnExit"/>；进程崩溃/强杀时 <see cref="WrittenFontFiles"/>
        /// 这份内存集合丢失，Fonts 目录里的文件就成了无人认领的孤儿，永不清理。
        /// 字体按内容哈希命名，本进程启动后内存字典为空，下次需要时 RegisterEmbeddedFont
        /// 会因 File.Exists 为 false 重新写盘，所以启动时清掉全部遗留文件是安全的。
        /// 只删除严格符合本服务命名规则的文件：字体本体（16 位十六进制 + .ttf/.otf）
        /// 与原子写崩溃残留的临时文件（16 位 hex + .ttf/.otf + 32 位 hex + .tmp），
        /// 不碰目录里的其他内容。
        /// 该清理在后台线程延迟执行（见 <see cref="ScheduleStartupCleanup"/>），可能与本
        /// 会话的 RegisterEmbeddedFont 并发，因此跳过本会话已登记的文件与最近写入的文件。
        /// </summary>
        public static void CleanupOrphanFilesOnStartup()
        {
            try
            {
                if (!TryGetFontsDirectory(out var dir, out _)) return;
                if (!Directory.Exists(dir)) return;
                // 本会话刚写的字体不算孤儿：WrittenFontFiles 与写盘共用 Cache 锁，
                // 这里先取快照再遍历，避免把正在使用（或即将使用）的字体删掉。
                HashSet<string> inUse;
                lock (Cache) inUse = new HashSet<string>(WrittenFontFiles, StringComparer.OrdinalIgnoreCase);
                // 与写盘流程的竞态兜底：写盘到登记之间存在极短窗口，
                // 最近 5 分钟内修改过的文件一律不碰（真孤儿都是上次进程留下的）。
                var recent = DateTime.UtcNow.AddMinutes(-5);
                int removed = 0;
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var name = Path.GetFileName(file);
                    var stem = Path.GetFileNameWithoutExtension(file);
                    var ext = Path.GetExtension(file);
                    bool ourFile;
                    if (ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) ||
                        ext.Equals(".otf", StringComparison.OrdinalIgnoreCase))
                    {
                        // 正常字体文件：{16 位 hex}.ttf/.otf
                        ourFile = stem.Length == 16 && stem.All(c => Uri.IsHexDigit(c));
                    }
                    else if (ext.Equals(".tmp", StringComparison.OrdinalIgnoreCase))
                    {
                        // 原子写崩溃残留：{16 位 hex}.{ttf|otf}.{32 位 hex}.tmp
                        //（RegisterEmbeddedFont 的 tmp = file + "." + Guid("N") + ".tmp"）
                        // 严格按段校验，绝不误删目录里其他 .tmp 文件
                        var parts = stem.Split('.');
                        ourFile = parts.Length == 3 &&
                            parts[0].Length == 16 && parts[0].All(c => Uri.IsHexDigit(c)) &&
                            (parts[1].Equals("ttf", StringComparison.OrdinalIgnoreCase) ||
                             parts[1].Equals("otf", StringComparison.OrdinalIgnoreCase)) &&
                            parts[2].Length == 32 && parts[2].All(c => Uri.IsHexDigit(c));
                    }
                    else ourFile = false;
                    if (!ourFile) continue;
                    if (inUse.Contains(file)) continue;
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) > recent) continue;
                    }
                    catch { continue; }
                    try { File.Delete(file); removed++; }
                    catch (Exception ex) { App.Trace($"embedded font startup cleanup failed for '{name}': {ex.Message}"); }
                }
                if (removed > 0)
                    App.Trace($"embedded font startup cleanup removed {removed} orphan file(s)");
            }
            catch (Exception ex)
            {
                // 拿不到 LocalFolder 时静默跳过：此时本进程也写不了字体，无孤儿可清
                App.Trace($"embedded font startup cleanup skipped: {ex.Message}");
            }
        }

        /// <summary>把启动清理排到后台并重试。
        /// OnLaunched 早期 ApplicationData 尚不可用（日志实测每次都抛
        /// "Operation is not valid due to the current state of the object"），
        /// 同步调用等于永远不清理，孤儿字体只会持续堆积。
        /// 这里在窗口激活后异步执行，并在数据层可用前做有限次退避重试。</summary>
        public static void ScheduleStartupCleanup()
        {
            _ = Task.Run(async () =>
            {
                for (int attempt = 0; attempt < 12; attempt++)
                {
                    if (TryGetFontsDirectory(out _, out _))
                    {
                        CleanupOrphanFilesOnStartup();
                        return;
                    }
                    try { await Task.Delay(500).ConfigureAwait(false); }
                    catch { return; }
                }
                App.Trace("embedded font startup cleanup skipped: LocalFolder still unavailable after retries");
            });
        }

        /// <summary>进程退出前清理本次会话写过的内嵌字体文件：
        /// 字体文件按内容哈希命名，长期不删会让本地数据目录无界增长。</summary>
        public static void CleanupOnExit()
        {
            lock (Cache)
            {
                EmbeddedByFamily.Clear();
                EmbeddedVariants.Clear();
                foreach (var file in WrittenFontFiles)
                {
                    try { if (File.Exists(file)) File.Delete(file); }
                    catch (Exception ex) { App.Trace($"embedded font cleanup failed: {ex.Message}"); }
                }
                WrittenFontFiles.Clear();
            }
        }
    }
}
