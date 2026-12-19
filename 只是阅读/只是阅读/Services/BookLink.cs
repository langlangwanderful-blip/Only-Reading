using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml.Documents;

namespace 只是阅读.Services
{
    /// <summary>
    /// 解析阶段从正文 <a href> 记录下来的原始信息：href 原文 +
    /// 链接所在章节在压缩包内的路径（相对 href 需要它做基准）。
    /// 目标在点击时才解析，解析结果不进缓存、不依赖排版存活期。
    /// </summary>
    public sealed record BookLinkData(string Href, string? SourceHref);

    public enum BookLinkKind
    {
        /// <summary>不支持/无法定位：消费点击但不做任何跳转。</summary>
        Ignore,
        /// <summary>书内章节（可带章内锚点）。</summary>
        Chapter,
        /// <summary>「返回目录」类链接：打开阅读页侧栏目录面板。</summary>
        Toc,
        /// <summary>外部链接：交给系统默认浏览器/邮件客户端。</summary>
        External
    }

    public sealed class BookLinkTarget
    {
        public BookLinkKind Kind { get; init; } = BookLinkKind.Ignore;
        public int ChapterIndex { get; init; } = -1;
        public string Anchor { get; init; } = "";
        /// <summary>
        /// 同一个跳转目标的备选锚点名。工具导出的 id 有时带「文件名_」前缀、
        /// 有时不带（InDesign 写成 <c>id="TOC.xhtml_a1"</c>，Sigil 写成
        /// <c>id="sigil_toc_id_36"</c>），href 里给的形式未必与之一致。
        /// 定位时先用 <see cref="Anchor"/>，本章查不到再换用本字段。
        /// </summary>
        public string AltAnchor { get; init; } = "";
        public Uri? Uri { get; init; }
    }

    /// <summary>具备正文链接解析能力的书源（当前只有 EPUB；TXT 没有正文链接）。</summary>
    public interface IBookLinkSource
    {
        BookLinkTarget? ResolveLink(string href, string? sourceHref, int currentChapterIndex);
    }

    /// <summary>
    /// 正文 Hyperlink.Click → 当前阅读页的静态路由。
    ///
    /// 解析器产出的 Block/Inline 每次排版都是新对象、且会被后台预分页复用，
    /// 因此链接对象只捕获两个字符串，绝不持有阅读页；阅读页在导航进入时挂上
    /// Handler、离开时摘除。
    /// </summary>
    public static class BookLinkRouter
    {
        /// <summary>当前活动阅读页的处理器（全应用只有一个阅读页）。</summary>
        public static Func<BookLinkData, Task>? Handler { get; set; }

        /// <summary>
        /// 最近一次链接点击时间。Hyperlink 不是 UIElement，它的 Click 由
        /// RichTextBlock 在指针释放时触发，而 PageStage/ScrollHost 的 Tapped
        /// 仍会照常冒泡；用一次性标记让这次点击不再被当成「左右边缘翻页」。
        /// 窗口只覆盖同一次指针输入：键盘触发 Click 而没有伴随 Tapped 时，
        /// 400ms 内下一次正常点击会被误吞，因此收紧到 100ms。
        /// </summary>
        private static long _lastClickTicks;
        private const long ClickConsumeWindowMs = 100;

        public static void Attach(Hyperlink link, string href, string? sourceHref)
        {
            var data = new BookLinkData(href, sourceHref);
            link.Click += (_, _) => Invoke(data);
        }

        private static void Invoke(BookLinkData data)
        {
            // 即使没有阅读页在监听，链接点击也算已消费：绝不能落到翻页逻辑上
            Interlocked.Exchange(ref _lastClickTicks, Environment.TickCount64);
            var handler = Handler;
            if (handler == null) return;
            try
            {
                // OnBookLinkAsync 自身有完整 try/catch；此处再包一层防止
                // 同步抛出变成未处理异常（Click 事件没有全局兜底）。
                // 返回的 Task 也挂 OnlyOnFaulted 观察：若其 catch 块自身抛错，
                // 不至于变成无人观测的 UnobservedTaskException。
                App.ObserveTask(handler(data), "BookLinkRouter.OnBookLinkAsync");
            }
            catch (Exception ex)
            {
                App.LogCrash("BookLinkRouter.Invoke", ex);
            }
        }

        /// <summary>消费刚刚发生的链接点击（一次性）；返回 true 表示这次 Tapped 应被忽略。</summary>
        public static bool ConsumeRecentClick()
        {
            var ticks = Interlocked.Read(ref _lastClickTicks);
            if (ticks == 0 || Environment.TickCount64 - ticks > ClickConsumeWindowMs) return false;
            Interlocked.Exchange(ref _lastClickTicks, 0);
            return true;
        }
    }
}
