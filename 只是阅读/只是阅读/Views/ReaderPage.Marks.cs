using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.ApplicationModel.DataTransfer;
using Windows.UI.ViewManagement;
using 只是阅读.Models;
using 只是阅读.Services;

namespace 只是阅读.Views
{
    /// <summary>
    /// 正文标记（选中文字 → 右键菜单「标记」）。
    ///
    /// 实现全部走 WinUI 原生文本能力，不引入任何自绘层：
    ///  · 菜单：把正文 RichTextBlock 的 SelectionFlyout / ContextFlyout 换成
    ///    <see cref="MenuFlyout"/>，条目即原生的「复制 / 全选」+ 新增的「标记」。
    ///    系统默认的 TextCommandBarFlyout 不允许追加命令（官方文档明确不可定制），
    ///    所以只能整体替换，复制/全选按同样的系统能力自行调用。
    ///  · 记号：<see cref="TextHighlighter"/>（WinUI 原生文本高亮），底色取系统强调色
    ///    （UISettings 的 Accent，即 Windows 主题色）加透明度，像荧光笔一样铺在文字后面，
    ///    字色显式跟随正文前景（不交给 TextHighlighter 的主题默认前景，否则夜间会变黑），
    ///    不打断排版，且在 RichTextBlockOverflow 的溢出栏里同样连续渲染。
    ///  · 定位：段落在章节正文里的起始字符偏移在排版时逐块记账，
    ///    选区换算成「章内字符区间」后写入 library.json，重排版后按区间复原。
    /// </summary>
    public sealed partial class ReaderPage
    {
        /// <summary>单本书的标记数量上限：纯防御，防止极端操作把 library.json 撑大。</summary>
        private const int MaxTextMarks = 2000;

        /// <summary>一次「标记」最多拆成多少段：整章全选也只会记下前若干段，
        /// 避免一次操作就写进上千条记录、把随后的重绘拖慢。</summary>
        private const int MaxMarkPiecesPerSelection = 200;

        /// <summary>单条标记最多记多少字原文（只用于重排后的校验与兜底定位）。
        /// 超出部分不落盘：library.json 是整库共用的元数据，不该被超长标记撑大。</summary>
        private const int MaxStoredMarkText = 1000;

        /// <summary>段落 → 在章节正文里的起点 / 长度 / 在所属 RichTextBlock 内的起点 / 所属控件。
        ///
        /// 两套偏移都必须用 TextRange 的字符口径（文档定义：StartIndex 与 Length 均按
        /// Unicode 字符计，从文本开头数起）：
        ///  · Run 的文字逐字符各计 1；
        ///  · <see cref="LineBreak"/> 计 1；
        ///  · <see cref="InlineUIContainer"/>（1×1 锚点标记、行内小图、注音列）计 **0**：
        ///    它承载的是 UIElement，不是字符，框架不会为它保留字符位置；
        ///  · 段落之间计 0（不插入任何分隔符）；
        ///  · 元素标签本身不计。
        /// 旧实现把行内对象按 1 个字符记账，而排版层会给带 id 的元素（目录锚点，最常见
        /// 是每章开头的 &lt;h1 id&gt;）在段首插一个 1×1 标记，于是标记之后的所有正文
        /// 在记账里都多出这个“假字符”：高亮下标比真实位置大 1，选中一个字就标到它
        /// 后面一个字，且整页越往后偏移越大（行内图、注音列同理）。
        ///  · 章内起点 → 写进 library.json，用于重排版后定位；
        ///  · 控件内起点 → 直接就是 TextHighlighter 的 TextRange 下标（见 <see cref="ApplyMarksToParagraphCore"/>）。
        /// 绝不能用 TextPointer.Offset——它是富文本符号偏移（每个元素标签各占 1 个单位），
        /// 拿它当 TextRange 下标会让高亮整体右移、并随选择累加，是更早一版的 bug。</summary>
        private readonly Dictionary<Paragraph, (int Start, int Length, int OwnerStart, RichTextBlock Owner)> _paragraphTextMap = new();

        /// <summary>本轮排版已累计的章节正文字符数（随段落入栏同步增长）。</summary>
        private int _paragraphTextCursor;

        /// <summary>各 RichTextBlock 内已累计的纯文本字符数（= 该控件 TextRange 的下一处下标）。</summary>
        private readonly Dictionary<RichTextBlock, int> _ownerTextCursor = new();

        /// <summary>被裁掉过正文前缀的那份块列表（重开书籍直达当前页 / 检查点回退时）。
        /// 排版若用的正是它，段落偏移就要从“整章”口径接续，先前记下的标记才不会整体错位；
        /// 换成新取到的完整列表时按 0 起算。用引用比对而不是布尔量：
        /// 书源可能缓存同一份已裁剪过的列表，跨轮排版也不会误判。</summary>
        private List<Block>? _markTrimmedBlocks;

        /// <summary>与 <see cref="_markTrimmedBlocks"/> 对应的“已被裁掉的正文字符数”。</summary>
        private int _markTrimmedBias;

        /// <summary><see cref="_markTrimmedBlocks"/> 属于哪一章：换章后立刻丢弃，
        /// 避免继续持有上一章已排版的块树（含插图元素）。</summary>
        private int _markTrimmedChapter = -1;

        /// <summary>当前章的标记（按章过滤后的缓存，排版每个段落都要查）。</summary>
        private readonly List<TextMark> _chapterMarks = new();

        /// <summary>打开右键菜单时快照下来的待标记范围（点击菜单项时选区可能已被收起）。</summary>
        private readonly List<TextMark> _pendingMarks = new();

        /// <summary>本次「标记」点击应当取消已有标记而不是新增。</summary>
        private bool _pendingUnmark;

        /// <summary>每个 MenuFlyout 独立持有自己的淡入淡出动画，
        /// 避免多个正文栏/快速连续右键时一份 Storyboard 被互相停掉。</summary>
        private readonly Dictionary<MenuFlyout, Storyboard> _menuFadeStoryboards = new();

        /// <summary>正在淡出、等待动画结束后真正关闭的菜单。</summary>
        private MenuFlyout? _menuFadeOutFlyout;

        /// <summary>淡出收尾的代次：新一次淡出/强制关闭会作废上一轮的超时兜底，
        /// 避免迟到的回调把刚打开的菜单再关掉。</summary>
        private int _menuFadeOutSeq;

        /// <summary>由动画代码主动 Hide 的菜单集合：只跳过这些菜单的 Closing，
        /// 不用全局 bool，避免误伤另一份菜单的关闭流程。</summary>
        private readonly HashSet<MenuFlyout> _suppressedFadeOuts = new();

        /// <summary>标记底色画笔（系统主题色 + 透明度），首次使用时创建并复用。</summary>
        private static SolidColorBrush? _markBackgroundBrush;

        /// <summary>高亮文字的前景画笔，必须与正文前景色一致。
        ///
        /// 根因：TextHighlighter.Foreground 未设置时，WinUI 不是让文字继承 RichTextBlock 的
        /// Foreground，而是取 TextControlHighlighterForeground 主题资源。本机 App SDK 1.8
        /// generic.xaml 里，Dark（Default）字典把它映射到 SystemControlForegroundAltHighBrush
        /// → SystemAltHighColor=#FF000000；Light 字典则映射到 SystemControlForegroundBaseHighBrush
        /// → SystemBaseHighColor=#FF000000，两种主题下默认字色都是黑。白天正文也是深色，
        /// 看不出分叉；夜间正文由 RichTextBlock.Foreground 显式设为 GetThemeColors().Foreground
        /// （#FFA8A8A8），于是只有被标记/批注的文字仍是黑色。显式设上同一个前景即可消除分叉。
        /// 按当前生效主题缓存：主题切换会触发重排并重建高亮器，届时自然取到新色。</summary>
        private static SolidColorBrush? _highlighterForegroundBrush;
        private static int _highlighterForegroundTheme = -1;

        private static SolidColorBrush HighlighterForegroundBrush
        {
            get
            {
                int theme = ReaderSettings.Current.ThemeIndex;
                if (_highlighterForegroundBrush is null || _highlighterForegroundTheme != theme)
                {
                    var (_, fg) = ReaderSettings.Current.GetThemeColors();
                    _highlighterForegroundBrush = new SolidColorBrush(Hex(fg));
                    _highlighterForegroundTheme = theme;
                }
                return _highlighterForegroundBrush;
            }
        }

        /// <summary>本轮排版中由本页加进各 RichTextBlock 的高亮器：重画时精确摘除，
        /// 不去动控件上可能存在的其他高亮器（也不依赖 TextHighlighters.Clear 的实现）。</summary>
        private readonly Dictionary<RichTextBlock, List<TextHighlighter>> _appliedHighlighters = new();

        #region 排版期登记

        /// <summary>排版开始时复位本轮的「段落 → 正文偏移」记账，并重建本章标记缓存。</summary>
        private void ResetTextMarkMap(List<Block> blocks)
        {
            _paragraphTextMap.Clear();
            _appliedHighlighters.Clear();
            _ownerTextCursor.Clear();
            // 从章中间续排：偏移接着“整章”口径往下记；从章首排则从 0 起算
            _paragraphTextCursor = ReferenceEquals(blocks, _markTrimmedBlocks) ? _markTrimmedBias : 0;
            try { RebuildChapterMarkCache(); }
            catch (Exception ex) { App.Trace($"mark: rebuild chapter cache failed {ex.Message}"); }
        }

        private void RebuildChapterMarkCache()
        {
            _chapterMarks.Clear();
            bool purged = false;
            for (int i = _book.Marks.Count - 1; i >= 0; i--)
            {
                var mark = _book.Marks[i];
                // 手工编辑/损坏的 JSON 可能出现 null 元素：直接清掉，
                // 与 RebuildChapterTextNoteCache 的口径一致，别让整章标记静默消失。
                if (mark == null)
                {
                    _book.Marks.RemoveAt(i);
                    purged = true;
                    continue;
                }
                // 旧版坐标口径写下的记录无法可靠换算成当前偏移：跳过绘制，
                // 但保留在 library.json 里——标记是读者亲手做的，不能因为一次
                // 版本升级就静默删除（后续版本/手工修复还有机会恢复）。
                if (mark.Version != TextMark.CurrentVersion) continue;
                if (mark.ChapterIndex == _chapterIndex && mark.Length > 0) _chapterMarks.Add(mark);
            }
            if (purged) LibraryService.RequestSave();
            // 笔记与标记共用同一次排版复位：本章笔记缓存也在这里重建（失败不影响标记）
            try { RebuildChapterTextNoteCache(); }
            catch (Exception ex) { App.Trace($"note: rebuild chapter cache failed {ex.Message}"); }
        }

        /// <summary>块进入正文 RichTextBlock 后调用：登记字符区间，并把落在它上面的标记画出来。
        /// 只能登记真正参与正文排版的段落（表格行带等原子块不算，它们的文字无法被拖选）。</summary>
        private void RegisterParagraphForMarks(Microsoft.UI.Xaml.Documents.Block block, RichTextBlock owner)
        {
            if (block is not Paragraph paragraph) return;
            try
            {
                int length = InlineTextLength(paragraph.Inlines);
                // 没有可拖选文字的段落（整段插图 / 表格行带 / 纯空白）：只占文本流位置，不上色
                if (length <= 0 || !HasTextInlines(paragraph.Inlines))
                {
                    _paragraphTextCursor += length;
                    _ownerTextCursor[owner] = (_ownerTextCursor.TryGetValue(owner, out var skipped) ? skipped : 0) + length;
                    return;
                }
                int ownerStart = _ownerTextCursor.TryGetValue(owner, out var used) ? used : 0;
                _paragraphTextMap[paragraph] = (_paragraphTextCursor, length, ownerStart, owner);
                if (_chapterMarks.Count > 0)
                    ApplyMarksToParagraph(paragraph, owner, _paragraphTextCursor, length, ownerStart);
                // 笔记与标记同一套字符口径、各自一个高亮器（见 ReaderPage.Notes.cs）
                // 卡片开着但本章还没有笔记时（正在新建第一条）也要走一遍：活动区间要铺临时底色
                if (_chapterTextNotes.Count > 0 || HasActiveTextNoteRange)
                    ApplyTextNotesToParagraph(paragraph, owner, _paragraphTextCursor, length, ownerStart);
                _paragraphTextCursor += length;
                _ownerTextCursor[owner] = ownerStart + length;
            }
            catch (Exception ex)
            {
                // 标记只是附加能力：任何异常都不能打断排版
                App.Trace($"mark: register paragraph failed {ex.Message}");
            }
        }

        #endregion

        #region 右键菜单

        /// <summary>给正文 RichTextBlock 挂上带「标记」的原生菜单。
        /// 选区菜单用于「选中文字后右键」，空白区右键菜单保证没有选区时行为不缺失。</summary>
        private void AttachTextMarkMenu(RichTextBlock rtb)
        {
            try
            {
                rtb.SelectionChanged += (_, _) => OnBodySelectionChanged(rtb);
                rtb.SelectionFlyout = CreateTextMenu(rtb);
                rtb.ContextFlyout = CreateTextMenu(rtb);
            }
            catch (Exception ex)
            {
                App.Trace($"mark: attach text menu failed {ex.Message}");
            }
        }

        private void OnBodySelectionChanged(RichTextBlock rtb)
        {
            // 只跟踪「有没有选区」：底栏显隐与页首锚点取样据此避让正在选字的读者
            _hasTextSelection = rtb.SelectedText.Length > 0;
        }

        /// <summary>复制 / 全选 / 标记：保持原生 MenuFlyout 的竖排样式不变。
        /// MenuFlyout 自带滑入动画且 WinUI 没有公开的动画样式开关，因此关掉自带动画，
        /// 在 Opened/Closing 时用 WinUI 原生 Storyboard + DoubleAnimation 直接动画 Opacity。</summary>
        private MenuFlyout CreateTextMenu(RichTextBlock rtb)
        {
            // SystemBackdrop 由 popup 外壳绘制、不随 presenter.Opacity 淡入；
            // 置空后卡片背景回到 presenter 自身的可视树，文字与卡片才能同步淡入淡出。
            var flyout = new MenuFlyout
            {
                AreOpenCloseAnimationsEnabled = false,
                SystemBackdrop = null
            };

            var copyItem = new MenuFlyoutItem
            {
                Text = "复制",
                Icon = new FontIcon { Glyph = "\uE8C8", FontSize = 16 }
            };
            copyItem.Click += (_, _) => CopySelectedText(rtb);

            var selectAllItem = new MenuFlyoutItem
            {
                Text = "全选",
                Icon = new FontIcon { Glyph = "\uE8B3", FontSize = 16 }
            };
            selectAllItem.Click += (_, _) =>
            {
                try { rtb.SelectAll(); } catch (Exception ex) { App.Trace($"mark: select all failed {ex.Message}"); }
            };

            var markItem = new MenuFlyoutItem
            {
                Text = "标记",
                Icon = new FontIcon { Glyph = "\uE7E6", FontSize = 16 }
            };
            markItem.Click += (_, _) => ApplyPendingMarkCommand(rtb);

            var noteItem = new MenuFlyoutItem
            {
                Text = "笔记",
                Icon = new FontIcon { Glyph = "\uE70F", FontSize = 16 },
                IsEnabled = false
            };
            noteItem.Click += (_, _) => ApplyPendingTextNoteCommand(rtb);

            flyout.Items.Add(copyItem);
            flyout.Items.Add(selectAllItem);
            flyout.Items.Add(new MenuFlyoutSeparator());
            flyout.Items.Add(markItem);
            flyout.Items.Add(noteItem);
            // 打开时才知道选区落在哪：此刻快照范围，并决定「标记 / 取消标记」与可用状态
            flyout.Opening += (_, _) => PrepareTextMenu(rtb, copyItem, markItem, noteItem);
            flyout.Opened += (_, _) => PlayMenuFadeIn(flyout, rtb);
            flyout.Closing += (_, e) => HandleMenuFadeOut(flyout, rtb, e);
            flyout.Closed += (_, _) =>
            {
                if (ReferenceEquals(_menuFadeOutFlyout, flyout)) _menuFadeOutFlyout = null;
                _suppressedFadeOuts.Remove(flyout);
                StopMenuFade(flyout);
                // 「笔记」要在菜单真正关闭后再弹卡片，避免两个浮出抢焦点
                RunPendingTextNoteCard();
            };
            return flyout;
        }

        private void PrepareTextMenu(RichTextBlock rtb, MenuFlyoutItem copyItem,
            MenuFlyoutItem markItem, MenuFlyoutItem noteItem)
        {
            try
            {
                bool hasSelection = rtb.SelectedText.Length > 0;
                _hasTextSelection = hasSelection;
                copyItem.IsEnabled = hasSelection;

                _pendingMarks.Clear();
                _pendingUnmark = false;
                markItem.Text = "标记";
                markItem.IsEnabled = false;
                noteItem.IsEnabled = false;
                if (!hasSelection) return;

                CollectPendingMarks(rtb);
                if (_pendingMarks.Count == 0) return;
                // 自查留证：单段选区时，我们算出的字符长度应与控件自带的选中文字长度一致。
                // 不一致说明偏移换算与实际文本流仍有出入，trace 里能直接看到差多少。
                if (_pendingMarks.Count == 1)
                {
                    int selectedLength = rtb.SelectedText.Trim().Length;
                    if (selectedLength != _pendingMarks[0].Length)
                    {
                        App.Trace($"mark: length mismatch selected={selectedLength} " +
                                  $"computed={_pendingMarks[0].Length} ch={_chapterIndex}");
                    }
                }
                // 选区只要碰到已有标记就提供「取消标记」：点击时会先扣掉重合部分，
                // 尚未标记的残余仍会补上，见 ApplyPendingMarkCommand。
                _pendingUnmark = _pendingMarks.Any(piece =>
                    _book.Marks.Any(mark => MarkRangesOverlap(mark, piece)));
                markItem.IsEnabled = true;
                markItem.Text = _pendingUnmark ? "取消标记" : "标记";
                noteItem.IsEnabled = true;
            }
            catch (Exception ex)
            {
                App.Trace($"mark: prepare menu failed {ex.Message}");
            }
        }

        /// <summary>菜单出现时播放 WinUI 原生淡入，保持 MenuFlyout 原有竖排外观。</summary>
        private void PlayMenuFadeIn(MenuFlyout flyout, RichTextBlock rtb)
        {
            try
            {
                // 上一轮淡出若还没真正关闭，先强制关掉，避免两套菜单同时留在界面上。
                CancelPendingMenuFadeOut(flyout);
                if (ReferenceEquals(_menuFadeOutFlyout, flyout))
                {
                    _menuFadeOutFlyout = null;
                    StopMenuFade(flyout);
                }

                var presenter = FindMenuFlyoutPresenter(rtb, flyout);
                if (presenter != null) PlayMenuFade(flyout, presenter, fadeIn: true, onCompleted: null);
            }
            catch (Exception ex) { App.Trace($"mark: menu fade in failed {ex.Message}"); }
        }

        /// <summary>关闭时先取消，播完原生淡出再 Hide；Hide 触发的第二次 Closing 直接放行。</summary>
        private void HandleMenuFadeOut(MenuFlyout flyout, RichTextBlock rtb, FlyoutBaseClosingEventArgs e)
        {
            if (_suppressedFadeOuts.Remove(flyout)) return;
            if (ReferenceEquals(_menuFadeOutFlyout, flyout))
            {
                _menuFadeOutFlyout = null;
                StopMenuFade(flyout);
                return;
            }

            try
            {
                CancelPendingMenuFadeOut(flyout);
                var presenter = FindMenuFlyoutPresenter(rtb, flyout);
                if (presenter == null) return;

                e.Cancel = true;
                _menuFadeOutFlyout = flyout;
                int seq = ++_menuFadeOutSeq;
                PlayMenuFade(flyout, presenter, fadeIn: false, onCompleted: () =>
                    CompleteMenuFadeOut(flyout, seq));
                // Storyboard.Completed 在窗口最小化/系统关闭动画等情况下可能不触发：
                // 旧实现会一直取消关闭，菜单停在屏幕上且吞掉后续点击。这里加超时兜底，
                // 到点直接按终态收起（淡出只有 90ms，250ms 足够）。
                _ = ForceMenuFadeOutAfterAsync(flyout, seq);
            }
            catch (Exception ex)
            {
                _menuFadeOutFlyout = null;
                _suppressedFadeOuts.Remove(flyout);
                e.Cancel = false; // 动画失败时不能把关闭请求留下来
                App.Trace($"mark: menu fade out failed {ex.Message}");
            }
        }

        /// <summary>强制关闭仍在淡出的旧菜单；只跳过它自己的 Closing。</summary>
        private void CancelPendingMenuFadeOut(MenuFlyout? except)
        {
            var pending = _menuFadeOutFlyout;
            if (pending == null || ReferenceEquals(pending, except)) return;
            _menuFadeOutFlyout = null;
            // 作废这一轮的超时兜底：它不能再关掉之后打开的菜单
            _menuFadeOutSeq++;
            StopMenuFade(pending);
            _suppressedFadeOuts.Add(pending);
            try { pending.Hide(); }
            catch (Exception ex)
            {
                _suppressedFadeOuts.Remove(pending);
                App.Trace($"mark: menu force hide failed {ex.Message}");
            }
        }

        /// <summary>淡出动画的收尾（Completed 与超时兜底共用，幂等）。</summary>
        private void CompleteMenuFadeOut(MenuFlyout flyout, int seq)
        {
            if (seq != _menuFadeOutSeq) return;
            if (!ReferenceEquals(_menuFadeOutFlyout, flyout)) return;
            _menuFadeOutFlyout = null;
            StopMenuFade(flyout);
            _suppressedFadeOuts.Add(flyout);
            try { flyout.Hide(); }
            catch (Exception ex)
            {
                _suppressedFadeOuts.Remove(flyout);
                App.Trace($"mark: menu hide failed {ex.Message}");
            }
        }

        private async Task ForceMenuFadeOutAfterAsync(MenuFlyout flyout, int seq)
        {
            try
            {
                await Task.Delay(250);
                if (_left) return;
                void Run() => CompleteMenuFadeOut(flyout, seq);
                if (!DispatcherQueue.TryEnqueue(Run)) App.Trace("mark: menu fade timeout enqueue failed");
            }
            catch (Exception ex) { App.Trace($"mark: menu fade timeout failed {ex.Message}"); }
        }

        /// <summary>停掉某份菜单自己的动画，不影响其他菜单。</summary>
        private void StopMenuFade(MenuFlyout flyout)
        {
            if (!_menuFadeStoryboards.TryGetValue(flyout, out var storyboard)) return;
            _menuFadeStoryboards.Remove(flyout);
            storyboard.Stop();
        }

        /// <summary>找到本次 MenuFlyout 的 presenter。SystemBackdrop 已置空，
        /// 卡片背景、阴影和文字都在 presenter 可视树内，动画它即可整体淡入淡出。</summary>
        private static FrameworkElement? FindMenuFlyoutPresenter(RichTextBlock rtb, MenuFlyout flyout)
        {
            var root = rtb.XamlRoot;
            if (root == null) return null;

            MenuFlyoutPresenter? fallback = null;
            Popup? fallbackPopup = null;
            foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
            {
                if (popup.Child is not MenuFlyoutPresenter presenter) continue;
                fallback ??= presenter;
                fallbackPopup ??= popup;
                // 优先按菜单项实例确认归属，避免误动画另一栏的菜单
                if (PresenterBelongsTo(presenter, flyout))
                {
                    popup.Opacity = 1;
                    return presenter;
                }
            }
            // 某些 WinUI 版本 presenter.Items 与 flyout.Items 不是同一批实例：
            // 退回第一个 presenter，保证动画仍能触发，而不是完全消失。
            if (fallback != null && fallbackPopup != null) fallbackPopup.Opacity = 1;
            return fallback;
        }

        private static bool PresenterBelongsTo(MenuFlyoutPresenter presenter, MenuFlyout flyout)
        {
            if (flyout.Items.Count == 0 || presenter.Items.Count == 0) return false;
            return ReferenceEquals(flyout.Items[0], presenter.Items[0]);
        }

        /// <summary>用 WinUI 原生 Storyboard 动画 MenuFlyoutPresenter 的 Opacity。
        /// 每份菜单独立持有 Storyboard，Completed 只回调仍然有效的那一份。</summary>
        private void PlayMenuFade(MenuFlyout flyout, FrameworkElement target, bool fadeIn, Action? onCompleted)
        {
            StopMenuFade(flyout);
            var duration = TimeSpan.FromMilliseconds(fadeIn ? 120 : 90);
            var storyboard = new Storyboard();
            var animation = new DoubleAnimation
            {
                From = fadeIn ? 0 : 1,
                To = fadeIn ? 1 : 0,
                Duration = duration,
                FillBehavior = FillBehavior.HoldEnd
            };
            Storyboard.SetTarget(animation, target);
            Storyboard.SetTargetProperty(animation, "Opacity");
            storyboard.Children.Add(animation);
            storyboard.Completed += (_, _) =>
            {
                if (!_menuFadeStoryboards.TryGetValue(flyout, out var current) ||
                    !ReferenceEquals(current, storyboard)) return;
                _menuFadeStoryboards.Remove(flyout);
                onCompleted?.Invoke();
            };

            // 不改 IsHitTestVisible：WinUI 原生 light dismiss 会吞掉关闭手势，
            // 淡出期间放行点击会误触发下方正文/书卡。90ms 淡出足够短，不必穿透。
            if (fadeIn) target.Opacity = 0;

            _menuFadeStoryboards[flyout] = storyboard;
            App.Trace($"mark: menu fade {(fadeIn ? "in" : "out")} {duration.TotalMilliseconds:0}ms");
            try { storyboard.Begin(); }
            catch
            {
                _menuFadeStoryboards.Remove(flyout);
                target.Opacity = 1;
                target.IsHitTestVisible = true;
                throw;
            }
        }

        private static void CopySelectedText(RichTextBlock rtb)
        {
            try
            {
                var text = rtb.SelectedText;
                if (string.IsNullOrEmpty(text)) return;
                var package = new DataPackage { RequestedOperation = DataPackageOperation.Copy };
                package.SetText(text);
                Clipboard.SetContent(package);
            }
            catch (Exception ex) { App.Trace($"mark: copy failed {ex.Message}"); }
        }

        /// <summary>把当前选区按段落切成若干「章内字符区间」待办项。</summary>
        private void CollectPendingMarks(RichTextBlock rtb)
        {
            var selectionStart = rtb.SelectionStart;
            var selectionEnd = rtb.SelectionEnd;
            if (selectionStart == null || selectionEnd == null) return;
            int selStart = selectionStart.Offset;
            int selEnd = selectionEnd.Offset;
            if (selEnd <= selStart) return;

            foreach (var block in rtb.Blocks)
            {
                if (block is not Paragraph paragraph) continue;
                if (!_paragraphTextMap.TryGetValue(paragraph, out var info)) continue;
                int paragraphStart = paragraph.ContentStart.Offset;
                int paragraphEnd = paragraph.ContentEnd.Offset;
                // 段落与选区不相交（选区是同一控件内的连续文本，按偏移比较即可）
                if (selEnd <= paragraphStart || selStart >= paragraphEnd) continue;

                bool startInside = selStart >= paragraphStart && selStart <= paragraphEnd;
                bool endInside = selEnd >= paragraphStart && selEnd <= paragraphEnd;

                // 选区覆盖整段时两端都在段外：起点取段首、终点取段尾（下面两句的默认值）
                int from = startInside ? CharOffsetOfPointer(paragraph, selectionStart) : 0;
                int to = endInside ? CharOffsetOfPointer(paragraph, selectionEnd) : info.Length;
                if (from < 0 || to < 0)
                {
                    // 端点落在无法换算的位置（不认识的内联类型等）：宁可不标记，
                    // 也不要只标出选区的一部分
                    _pendingMarks.Clear();
                    return;
                }
                from = Math.Clamp(from, 0, info.Length);
                to = Math.Clamp(to, 0, info.Length);
                if (to <= from) continue;

                string text = ParagraphPlainText(paragraph);
                from = Math.Clamp(from, 0, text.Length);
                to = Math.Clamp(to, 0, text.Length);
                // 首尾空白不参与标记：否则行末/段末的大片空白也会被染色
                while (from < to && char.IsWhiteSpace(text[from])) from++;
                while (to > from && char.IsWhiteSpace(text[to - 1])) to--;
                if (to <= from) continue;

                _pendingMarks.Add(new TextMark
                {
                    Version = TextMark.CurrentVersion,
                    ChapterIndex = _chapterIndex,
                    Start = info.Start + from,
                    Length = to - from,
                    // 只留有限长度的原文：定位靠 Length + 字符区间，原文只做校验兜底
                    Text = text.Substring(from, Math.Min(to - from, MaxStoredMarkText))
                });
                if (_pendingMarks.Count >= MaxMarkPiecesPerSelection) break;
            }
        }

        private void ApplyPendingMarkCommand(RichTextBlock rtb)
        {
            try
            {
                if (_pendingMarks.Count == 0) return;

                // 先快照本章现有标记，遍历时不直接改原集合：
                // 同一条标记可能被多个子区间反复切割，边改边遍历会漏算或重复算。
                var existing = _book.Marks
                    .Where(m => m.ChapterIndex == _chapterIndex && m.Version == TextMark.CurrentVersion)
                    .ToList();

                // 现有标记扣掉选区后的残余：整段选中则消失，部分选中则拆成左右两段。
                var survivors = new List<TextMark>();
                foreach (var mark in existing)
                {
                    var parts = new List<TextMark> { mark };
                    foreach (var piece in _pendingMarks)
                        parts = parts.SelectMany(part => SubtractMarkRange(part, piece)).ToList();
                    survivors.AddRange(parts);
                }

                // 选区扣掉现有标记后剩下的才是真正要新增的区间：
                // 选中已标记文字再点一次只会移除，不会在后面补一条等长标记。
                var additions = new List<TextMark>();
                foreach (var piece in _pendingMarks)
                {
                    var remaining = new List<TextMark> { piece };
                    foreach (var mark in existing)
                        remaining = remaining.SelectMany(part => SubtractMarkRange(part, mark)).ToList();
                    additions.AddRange(remaining);
                }

                _book.Marks.RemoveAll(m => existing.Contains(m));
                _book.Marks.AddRange(survivors);
                bool limitHit = false;
                foreach (var add in additions)
                {
                    if (_book.Marks.Count >= MaxTextMarks) { limitHit = true; break; }
                    _book.Marks.Add(add);
                }
                if (limitHit)
                    ShowReaderHint($"标记数量已达上限（{MaxTextMarks} 条），" +
                                   "超出部分没有保存。请先删除一些旧标记。");

                App.Trace($"mark: apply ch={_chapterIndex} selected={_pendingMarks.Count} " +
                          $"existed={existing.Count} kept={survivors.Count} added={additions.Count} " +
                          $"unmark={_pendingUnmark}");
                RebuildChapterMarkCache();
                RefreshTextMarks();
                PersistAnnotationsInBackground("标记");
                // 收起选区：选中高亮盖在标记底色之上，留在原地会看不出效果
                try
                {
                    var caret = rtb.SelectionEnd;
                    if (caret != null) rtb.Select(caret, caret);
                }
                catch { }
            }
            catch (Exception ex) { App.LogCrash("ReaderPage.ApplyPendingMarkCommand", ex); }
        }

        /// <summary>两条标记是否相交（同一章的纯文本区间有重叠）。</summary>
        private static bool MarkRangesOverlap(TextMark a, TextMark b) =>
            a.Version == b.Version &&
            a.ChapterIndex == b.ChapterIndex &&
            a.Start < b.Start + b.Length &&
            b.Start < a.Start + a.Length;

        /// <summary>从 source 中扣掉 cut 覆盖的区间，返回 0/1/2 段残余。
        /// 纯文本区间运算，不混用 TextPointer.Offset。</summary>
        private static List<TextMark> SubtractMarkRange(TextMark source, TextMark cut)
        {
            if (source.ChapterIndex != cut.ChapterIndex || source.Length <= 0 || cut.Length <= 0)
                return new List<TextMark> { source };

            int sourceStart = source.Start;
            int sourceEnd = source.Start + source.Length;
            int cutStart = cut.Start;
            int cutEnd = cut.Start + cut.Length;
            if (cutEnd <= sourceStart || cutStart >= sourceEnd)
                return new List<TextMark> { source };

            var result = new List<TextMark>();
            if (sourceStart < cutStart)
                result.Add(SliceTextMark(source, sourceStart, cutStart - sourceStart));
            if (cutEnd < sourceEnd)
                result.Add(SliceTextMark(source, cutEnd, sourceEnd - cutEnd));
            return result;
        }

        /// <summary>按新区间裁一条标记；Text 只裁已存下的部分，
        /// 存不下时留空，重绘按 offsets 定位（见 ApplyMarksToParagraphCore）。</summary>
        private static TextMark SliceTextMark(TextMark source, int start, int length)
        {
            string text = "";
            int relative = start - source.Start;
            if (!string.IsNullOrEmpty(source.Text) && relative >= 0 && relative < source.Text.Length)
            {
                int take = Math.Min(length, source.Text.Length - relative);
                if (take > 0) text = source.Text.Substring(relative, take);
            }
            return new TextMark
            {
                Version = source.Version,
                ChapterIndex = source.ChapterIndex,
                Start = start,
                Length = length,
                Text = text,
                CreatedAt = source.CreatedAt
            };
        }

        /// <summary>整段插图 / 表格行带这类“不可拖选”的段落同样占据文本流位置：
        /// 只推进两套偏移记账，不上色。漏掉它们会让后续段落的 TextRange 下标整体左移。</summary>
        private void AdvanceTextCursorForUnmarkableBlock(Block block, RichTextBlock owner)
        {
            if (block is not Paragraph paragraph) return;
            try
            {
                int length = InlineTextLength(paragraph.Inlines);
                if (length <= 0) return;
                _paragraphTextCursor += length;
                _ownerTextCursor[owner] = (_ownerTextCursor.TryGetValue(owner, out var used) ? used : 0) + length;
            }
            catch (Exception ex) { App.Trace($"mark: advance cursor failed {ex.Message}"); }
        }

        #endregion

        #region 原生高亮

        /// <summary>标记底色：Windows 主题色（系统强调色）加约 30% 透明度。</summary>
        private static SolidColorBrush MarkBackgroundBrush
        {
            get
            {
                if (_markBackgroundBrush != null) return _markBackgroundBrush;
                Windows.UI.Color accent;
                try
                {
                    accent = new UISettings().GetColorValue(UIColorType.Accent);
                }
                catch
                {
                    accent = Windows.UI.Color.FromArgb(255, 0, 120, 212);
                }
                _markBackgroundBrush = new SolidColorBrush(
                    Windows.UI.Color.FromArgb(0x4D, accent.R, accent.G, accent.B));
                return _markBackgroundBrush;
            }
        }

        /// <summary>按当前排版重画全部标记：先摘掉上一轮加的高亮器，再逐段重新应用。</summary>
        private void RefreshTextMarks()
        {
            foreach (var pair in _appliedHighlighters)
            {
                foreach (var highlighter in pair.Value)
                {
                    try { pair.Key.TextHighlighters.Remove(highlighter); }
                    catch (Exception ex) { App.Trace($"mark: remove highlighter failed {ex.Message}"); }
                }
            }
            _appliedHighlighters.Clear();
            foreach (var pair in _paragraphTextMap)
            {
                ApplyMarksToParagraph(pair.Key, pair.Value.Owner, pair.Value.Start,
                    pair.Value.Length, pair.Value.OwnerStart);
                ApplyTextNotesToParagraph(pair.Key, pair.Value.Owner, pair.Value.Start,
                    pair.Value.Length, pair.Value.OwnerStart);
            }
        }

        /// <summary>把与某段落相交的标记画到这个段落所在的 RichTextBlock 上。
        /// 一段里可能有多处标记，共用一个 TextHighlighter（多个 Range）。</summary>
        private void ApplyMarksToParagraph(Paragraph paragraph, RichTextBlock owner, int start,
            int length, int ownerStart)
        {
            try { ApplyMarksToParagraphCore(paragraph, owner, start, length, ownerStart); }
            catch (Exception ex) { App.Trace($"mark: apply paragraph failed {ex.Message}"); }
        }

        private void ApplyMarksToParagraphCore(Paragraph paragraph, RichTextBlock owner, int start,
            int length, int ownerStart)
        {
            if (_chapterMarks.Count == 0 || length <= 0) return;
            TextHighlighter? highlighter = null;
            string? text = null;
            int end = start + length;

            foreach (var mark in _chapterMarks)
            {
                int from = Math.Max(start, mark.Start);
                int to = Math.Min(end, mark.Start + mark.Length);
                if (to <= from) continue;

                text ??= ParagraphPlainText(paragraph);
                int localStart = from - start;
                int localLength = to - from;
                if (localStart < 0 || localStart + localLength > text.Length) continue;

                // 只校验存下来的那段原文（超长标记会截断，切割后也可能为空）；
                // 没有原文可校验时按 offsets 定位，不能因此跳过整条标记。
                if (!string.IsNullOrEmpty(mark.Text))
                {
                    int checkOffset = from - mark.Start;
                    int checkLength = Math.Min(localLength, mark.Text.Length - checkOffset);
                    if (checkLength > 0 &&
                        !string.Equals(text.Substring(localStart, checkLength),
                            Slice(mark.Text, checkOffset, checkLength), StringComparison.Ordinal))
                    {
                        // 偏移对不上（段落被拆分/合并过）：按标记文字在段内重新找一次
                        int found = text.IndexOf(mark.Text, StringComparison.Ordinal);
                        if (found < 0) continue;
                        localStart = found;
                        localLength = Math.Min(mark.Length, text.Length - found);
                    }
                }
                if (localLength <= 0) continue;

                int startIndex = ownerStart + localStart;
                if (startIndex < 0 || localStart + localLength > text.Length) continue;

                // TextHighlighter 的下标是控件的「纯文本字符」下标：
                // 控件内段落起点 + 段内偏移。不能用 TextPointer.Offset（那是符号偏移）。
                // 实锤：WinUI 1.8 的 TextRange 构造签名是 (int _StartIndex, int _Length)，
                // 第二个参数是“长度”而不是“终点”。用对象初始化器写死字段，避免再把
                // 起点+长度误当长度传进去（旧版正是这里把高亮放大了“起点”个字符）。
                highlighter ??= new TextHighlighter
                {
                    Background = MarkBackgroundBrush,
                    Foreground = HighlighterForegroundBrush
                };
                highlighter.Ranges.Add(new TextRange
                {
                    StartIndex = startIndex,
                    Length = localLength
                });
            }

            if (highlighter != null && highlighter.Ranges.Count > 0)
            {
                try
                {
                    owner.TextHighlighters.Add(highlighter);
                    if (!_appliedHighlighters.TryGetValue(owner, out var applied))
                    {
                        applied = new List<TextHighlighter>();
                        _appliedHighlighters[owner] = applied;
                    }
                    applied.Add(highlighter);
                }
                catch (Exception ex) { App.Trace($"mark: add highlighter failed {ex.Message}"); }
            }
        }

        private static string Slice(string text, int start, int length)
        {
            if (text == null || start < 0 || length <= 0 || start + length > text.Length) return "";
            return text.Substring(start, length);
        }

        #endregion

        #region 段落实体文本 ↔ 字符偏移

        /// <summary>段落可见文字总长度（与 <see cref="ParagraphPlainText"/> 同口径，
        /// 也就是 TextRange 的字符口径：Run 文字逐字符各 1、<see cref="LineBreak"/> 计 1、
        /// <see cref="InlineUIContainer"/> 计 0（它不产生字符位置）。</summary>
        private static int InlineTextLength(IEnumerable<Inline> inlines)
        {
            int total = 0;
            foreach (var inline in inlines)
            {
                switch (inline)
                {
                    case Run run:
                        if (run.Text != null) total += run.Text.Length;
                        break;
                    case Span span:
                        total += InlineTextLength(span.Inlines);
                        break;
                    case LineBreak:
                        total += 1;
                        break;
                    case InlineUIContainer:
                        // 行内对象（1×1 锚点标记、行内小图、注音覆盖层）承载的是
                        // UIElement 而不是字符，TextRange 不会为它保留字符位置。
                        // 这里若计 1，标记之后的所有高亮都会整体右移一位，
                        // 表现为“标到的不是选中的那个字”。
                        break;
                }
            }
            return total;
        }

        /// <summary>一个正文块贡献的可见文字长度（非段落块——图片、表格行带——按 0 计，
        /// 与 <see cref="RegisterParagraphForMarks"/> 只登记段落的口径一致）。</summary>
        private static int BlockVisibleTextLength(Block block) =>
            block is Paragraph paragraph ? InlineTextLength(paragraph.Inlines) : 0;

        /// <summary>段落纯文本（换行写成 '\n'，行内对象不产生字符，
        /// 与 <see cref="InlineTextLength"/> 严格等长，也与 TextRange 的字符空间一致）。</summary>
        private static string ParagraphPlainText(Paragraph paragraph)
        {
            var builder = new StringBuilder(128);
            void Walk(IEnumerable<Inline> inlines)
            {
                foreach (var inline in inlines)
                {
                    switch (inline)
                    {
                        case Run run:
                            builder.Append(run.Text);
                            break;
                        case Span span:
                            Walk(span.Inlines);
                            break;
                        case LineBreak:
                            builder.Append('\n');
                            break;
                        case InlineUIContainer:
                            // 不占字符位：塞占位符会让段内偏移与 TextRange 下标错开
                            break;
                    }
                }
            }
            Walk(paragraph.Inlines);
            return builder.ToString();
        }

        /// <summary>某个文本位置在段落内的纯文本字符偏移（找不到返回 -1）。</summary>
        private static int CharOffsetOfPointer(Paragraph paragraph, TextPointer pointer)
        {
            int consumed = 0;
            return FindCharOffset(paragraph.Inlines, pointer, ref consumed, out int result) ? result : -1;
        }

        private static bool FindCharOffset(IEnumerable<Inline> inlines, TextPointer pointer,
            ref int consumed, out int result)
        {
            foreach (var inline in inlines)
            {
                switch (inline)
                {
                    case Run run:
                    {
                        int runLength = run.Text?.Length ?? 0;
                        if (pointer.Offset >= run.ContentStart.Offset &&
                            pointer.Offset <= run.ContentEnd.Offset)
                        {
                            result = consumed + CharIndexInRun(run, pointer, runLength);
                            return true;
                        }
                        consumed += runLength;
                        break;
                    }
                    case Span span:
                    {
                        if (FindCharOffset(span.Inlines, pointer, ref consumed, out result)) return true;
                        break;
                    }
                    case LineBreak lineBreak:
                    {
                        if (pointer.Offset >= lineBreak.ContentStart.Offset &&
                            pointer.Offset <= lineBreak.ContentEnd.Offset)
                        {
                            result = consumed;
                            return true;
                        }
                        consumed += 1;
                        break;
                    }
                    case InlineUIContainer container:
                    {
                        // 选区端点落在行内对象上：它不占字符位，直接按“对象之前”的
                        // 字符数算（consumed 不推进），与 TextRange 口径一致
                        if (pointer.Offset >= container.ContentStart.Offset &&
                            pointer.Offset <= container.ContentEnd.Offset)
                        {
                            result = consumed;
                            return true;
                        }
                        break;
                    }
                }
            }
            result = 0;
            return false;
        }

        /// <summary>在 Run 内二分定位文本位置对应的字符下标：只在 Run 内部做偏移比较，
        /// 不假设「1 个字符 = 1 个 TextPointer.Offset」，与本类的纯文本口径互不依赖。</summary>
        private static int CharIndexInRun(Run run, TextPointer pointer, int runLength)
        {
            int low = 0;
            int high = Math.Max(0, runLength);
            while (low < high)
            {
                int mid = (low + high + 1) / 2;
                var probe = run.ContentStart.GetPositionAtOffset(mid, LogicalDirection.Forward);
                if (probe != null && probe.Offset <= pointer.Offset) low = mid;
                else high = mid - 1;
            }
            return low;
        }

        #endregion
    }
}
