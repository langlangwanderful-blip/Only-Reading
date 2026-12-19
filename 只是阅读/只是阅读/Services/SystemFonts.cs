using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace 只是阅读.Services
{
    /// <summary>一个字体族：显示名（优先中文本地化名称）与用于渲染的规范字体族名。</summary>
    public sealed class FontFamilyInfo
    {
        public FontFamilyInfo(string displayName, string familyName)
        {
            DisplayName = displayName;
            FamilyName = familyName;
        }

        /// <summary>下拉列表中显示的名称（如“宋体”“微软雅黑”，无中文名时为英文名）。</summary>
        public string DisplayName { get; }

        /// <summary>用于 XAML FontFamily 的规范名称（如 SimSun、Microsoft YaHei）。</summary>
        public string FamilyName { get; }
    }

    /// <summary>
    /// 枚举本机已安装字体（直接解析 sfnt/ttc 文件的 name 表，
    /// 不依赖 WPF/System.Drawing 或额外 NuGet 包）。
    /// </summary>
    public static class SystemFonts
    {
        private static volatile IReadOnlyList<FontFamilyInfo>? _families;
        private static readonly object FamiliesGate = new();

        /// <summary>系统全部可用字体族（已按“中文优先、再字母序”排序），只扫描一次。
        /// 设置页会在线程池首次访问，加锁避免并发首访重复扫描并互相覆盖缓存。</summary>
        public static IReadOnlyList<FontFamilyInfo> Families
        {
            get
            {
                // 双重检查：命中缓存不加锁；未命中时在锁外扫描（几百个 ttf/otf，
                // 数百 ms 的盘 I/O），否则并发首访会全部阻塞在同一把锁上，
                // 设置页在 UI 线程首次打开时尤其明显。并发重复扫一次无害。
                var cached = _families;
                if (cached != null) return cached;
                var scanned = Enumerate();
                lock (FamiliesGate)
                    return _families ??= scanned;
            }
        }

        private static IReadOnlyList<FontFamilyInfo> Enumerate()
        {
            // 以规范字体族名去重（同一族的常规/粗体文件只保留一个）
            var byFamily = new Dictionary<string, FontFamilyInfo>(StringComparer.OrdinalIgnoreCase);

            var dirs = new List<string>();
            string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(winDir))
                dirs.Add(Path.Combine(winDir, "Fonts"));
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrEmpty(local))
                dirs.Add(Path.Combine(local, "Microsoft", "Windows", "Fonts"));
            // MSIX 下上面的 LocalApplicationData 会重定向到包私有目录，扫不到用户安装的字体。
            // 再补一条真实用户配置下的字体目录；非打包运行时两条路径相同，下面的去重会合并。
            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profile))
            {
                var realUserFonts = Path.Combine(profile, "AppData", "Local",
                    "Microsoft", "Windows", "Fonts");
                bool duplicate = false;
                foreach (var existing in dirs)
                    if (string.Equals(existing, realUserFonts, StringComparison.OrdinalIgnoreCase))
                    { duplicate = true; break; }
                if (!duplicate) dirs.Add(realUserFonts);
            }

            foreach (var dir in dirs)
            {
                if (!Directory.Exists(dir)) continue;
                string[] files;
                try { files = Directory.GetFiles(dir); }
                catch { continue; }

                foreach (var file in files)
                {
                    var ext = Path.GetExtension(file);
                    if (!ext.Equals(".ttf", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".otf", StringComparison.OrdinalIgnoreCase) &&
                        !ext.Equals(".ttc", StringComparison.OrdinalIgnoreCase))
                        continue;
                    try
                    {
                        using var fs = File.OpenRead(file);
                        foreach (var (display, family) in ReadFamilyNames(fs))
                        {
                            if (string.IsNullOrWhiteSpace(family)) continue;
                            if (!byFamily.ContainsKey(family))
                                byFamily[family] = new FontFamilyInfo(
                                    string.IsNullOrWhiteSpace(display) ? family : display, family);
                        }
                    }
                    catch (Exception ex)
                    {
                        // 记录但不影响整体枚举；只记文件名，避免日志带上完整本地路径
                        App.Trace($"SystemFonts: skip '{Path.GetFileName(file)}': {ex.Message}");
                    }
                }
            }

            var list = new List<FontFamilyInfo>(byFamily.Values);
            // 中文等 CJK 字体排前面（方便找宋体/黑体），其余按显示名字母序
            list.Sort((a, b) =>
            {
                bool ac = HasCjk(a.DisplayName), bc = HasCjk(b.DisplayName);
                if (ac != bc) return ac ? -1 : 1;
                return string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
            });
            return list;
        }

        private static bool HasCjk(string s)
        {
            foreach (char c in s)
            {
                // CJK 统一表意文字及扩展 A、兼容表意文字
                if ((c >= 0x4E00 && c <= 0x9FFF) ||
                    (c >= 0x3400 && c <= 0x4DBF) ||
                    (c >= 0xF900 && c <= 0xFAFF))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// 读取一个字体文件（可能是 ttc 集合）中的 (显示名, 规范族名)。
        /// 文件流按需跳转，只读目录与 name 表。
        /// </summary>
        private static IEnumerable<(string Display, string Family)> ReadFamilyNames(FileStream fs)
        {
            Span<byte> head = stackalloc byte[12];
            if (ReadExact(fs, head, 0) < 12) yield break;

            bool isTtc = head[0] == (byte)'t' && head[1] == (byte)'t' &&
                         head[2] == (byte)'c' && head[3] == (byte)'f';
            if (isTtc)
            {
                int count = ReadBE(head.Slice(8, 4));
                var offsets = new byte[Math.Min(Math.Max(count, 0), 64) * 4];
                if (ReadExact(fs, offsets, 12) < offsets.Length) yield break;
                int n = offsets.Length / 4;
                for (int i = 0; i < n; i++)
                {
                    long off = ReadBE(offsets.AsSpan(i * 4, 4));
                    var name = ReadFamilyName(fs, off);
                    if (name != null) yield return name.Value;
                }
            }
            else
            {
                var name = ReadFamilyName(fs, 0);
                if (name != null) yield return name.Value;
            }
        }

        /// <summary>从指定偏移的 sfnt 字体提取 (中文/英文显示名, 规范族名)。</summary>
        private static (string Display, string Family)? ReadFamilyName(FileStream fs, long baseOffset)
        {
            var dirHead = new byte[12];
            if (ReadExact(fs, dirHead, baseOffset) < 12) return null;
            int numTables = ReadBE(dirHead.AsSpan(4, 2));
            if (numTables <= 0 || numTables > 200) return null;

            var dir = new byte[numTables * 16];
            if (ReadExact(fs, dir, baseOffset + 12) < dir.Length) return null;

            // 表目录偏移是相对整个文件开头的绝对偏移（TTC 中也是如此）
            long nameOff = 0;
            int nameLen = 0;
            for (int i = 0; i < numTables; i++)
            {
                int rec = i * 16;
                if (dir[rec] == (byte)'n' && dir[rec + 1] == (byte)'a' &&
                    dir[rec + 2] == (byte)'m' && dir[rec + 3] == (byte)'e')
                {
                    // 按无符号 32 位解释，避免高位为 1 时被读成负数
                    nameOff = (uint)ReadBE(dir.AsSpan(rec + 8, 4));
                    nameLen = ReadBE(dir.AsSpan(rec + 12, 4));
                    break;
                }
            }
            if (nameOff == 0 || nameLen < 6 || nameLen > 1024 * 1024) return null;
            // 用 long 计算，避免 int 加法溢出绕过校验后 Seek 到非法偏移
            if (nameOff + (long)nameLen > fs.Length) return null;

            var t = new byte[nameLen];
            if (ReadExact(fs, t, nameOff) < nameLen) return null;

            int count = ReadBE(t.AsSpan(2, 2));
            int storageStartRel = ReadBE(t.AsSpan(4, 2));
            if (count <= 0 || 6 + count * 12 > t.Length ||
                storageStartRel < 6 || storageStartRel >= nameLen) return null;

            // 规范族名：Windows 平台英文名；显示名：优先简体/繁体中文名
            string? winEn = null, winZh = null, winAny = null, macAny = null;

            for (int i = 0; i < count; i++)
            {
                int r = 6 + i * 12;
                if (r + 12 > t.Length) break;
                int platform = ReadBE(t.AsSpan(r, 2));
                int language = ReadBE(t.AsSpan(r + 4, 2));
                int nameId = ReadBE(t.AsSpan(r + 6, 2));
                int len = ReadBE(t.AsSpan(r + 8, 2));
                int off = ReadBE(t.AsSpan(r + 10, 2));
                if (nameId != 1) continue; // 1 = Font Family
                int abs = storageStartRel + off;
                if (abs < 0 || abs + len > t.Length) continue;

                string value = platform switch
                {
                    3 or 0 => Encoding.BigEndianUnicode.GetString(t, abs, len),
                    1 => Encoding.ASCII.GetString(t, abs, len),
                    _ => ""
                };
                value = value.TrimTrimNull();
                if (string.IsNullOrWhiteSpace(value)) continue;

                if (platform == 3)
                {
                    if (language == 0x0409) winEn ??= value;
                    else if (language is 0x0804 or 0x1004 or 0x1404 or 0x0C04 or 0x0404) winZh ??= value;
                    winAny ??= value;
                }
                else if (platform == 1)
                {
                    macAny ??= value;
                }
            }

            string? family = winEn ?? winAny ?? macAny;
            if (family == null) return null;
            string display = winZh ?? family;
            return (display, family);
        }

        /// <summary>从流的指定偏移读取 buffer 长度，返回实际读取字节数。</summary>
        private static int ReadExact(FileStream fs, Span<byte> buffer, long offset)
        {
            fs.Seek(offset, SeekOrigin.Begin);
            int total = 0;
            while (total < buffer.Length)
            {
                int n = fs.Read(buffer[total..]);
                if (n <= 0) break;
                total += n;
            }
            return total;
        }

        private static int ReadBE(Span<byte> b)
        {
            uint v = 0;
            for (int i = 0; i < b.Length; i++)
                v = (v << 8) | b[i];
            return (int)v;
        }
    }

    internal static class StringTrimExtensions
    {
        /// <summary>去掉字体名中常见的结尾 NUL 与多余空白（UTF-16 解码可能带 \0）。</summary>
        public static string TrimTrimNull(this string s)
        {
            int end = s.Length;
            while (end > 0 && (s[end - 1] == '\0' || char.IsWhiteSpace(s[end - 1]))) end--;
            int start = 0;
            while (start < end && char.IsWhiteSpace(s[start])) start++;
            return start >= end ? "" : s.Substring(start, end - start);
        }
    }
}
