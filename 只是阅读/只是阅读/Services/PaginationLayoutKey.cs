using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace 只是阅读.Services
{
    /// <summary>一套排版几何：由窗口阅读区尺寸 + 阅读设置计算，与正式分页完全同源。</summary>
    public sealed record PaginationLayoutInfo(
        double CardWidth, double CardHeight, int ColumnsPerPage,
        double ColumnWidth, double ColumnHeight, string Key);

    /// <summary>
    /// 书架进度里的「排版几何键」。阅读页把当前几何键写进 library.json
    /// （LastPageLayoutKey / LastPageAnchorsLayoutKey / ChapterPageAnchorsLayoutKey /
    /// ChapterEndAnchorsLayoutKey），再用字符串严格相等判定已保存的按页检查点、
    /// 章末落点是否属于当前几何。因此这里的字段顺序、格式化精度和
    /// <see cref="KeyVersion"/> 一旦变化，存量书的所有检查点都会失配：回翻不再
    /// 直达读过的页，而是回到章首附近重排（不会丢书，也不会丢阅读进度）。
    /// 要改算法必须同步递增 KeyVersion，绝不能在原版本上悄悄改。
    /// </summary>
    public static class PaginationLayoutKey
    {
        // 保留历次换键的原因，改动前先读：
        // v6：排版加入“段首/段末孤行避让”（页底不切段），同一几何下页数会变。
        // v7：分章规则升级后旧索引的章节数不可信，整库按新规则重建一次。
        // v8：图片原子块的栏占用测量改为二分探针法，图片落栏位置变化，按页检查点
        //     随之变化；沿用旧键会让恢复位置“往回翻一页却跳过好几页”。
        // v9：只剩 <nav type="toc"> 的独立目录页不再被当成空章跳过，这类书从
        //     目录页起的页数与锚点落栏位置会变。
        private const string KeyVersion = "v9";

        /// <summary>
        /// 计算排版几何键：内容哈希 + 字号 / 字体 / 行距 / 双栏 / 栏距 / 四边距
        /// + 书页实际宽高 + 栏几何。任一排版参数、窗口阅读区尺寸或书籍内容变化都会
        /// 得到新 key，新旧检查点互不覆盖；章节数相同但内容被替换的书不会误用旧键。
        /// </summary>
        public static string Build(ReaderSettings settings, double cardW, double cardH,
            int columnsPerPage, double colW, double colH, string? contentHash = null)
        {
            var raw = string.Join("|",
                KeyVersion,
                contentHash ?? "",
                Fmt(settings.FontSize),
                settings.FontFamilyName,
                Fmt(settings.LineSpacing),
                settings.TwoColumn ? "2" : "1",
                Fmt(settings.ColumnGap),
                Fmt(settings.MarginLeft),
                Fmt(settings.MarginTop),
                Fmt(settings.MarginRight),
                Fmt(settings.MarginBottom),
                Fmt(cardW),
                Fmt(cardH),
                columnsPerPage.ToString(CultureInfo.InvariantCulture),
                Fmt(colW),
                Fmt(colH));
            // 滚动模式与单栏分页模式的几何可能完全相同，但“页”的语义不同：
            // 只给滚动模式追加后缀，页面模式的历史 key 保持不变，避免升级后
            // 一次性作废所有已保存的页锚点。
            if (settings.ScrollMode) raw += "|scroll";
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(raw));
            return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
        }

        private static string Fmt(double v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    }
}
