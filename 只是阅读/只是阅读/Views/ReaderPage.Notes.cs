using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using 只是阅读.Models;
using 只是阅读.Services;

namespace 只是阅读.Views
{
    /// <summary>
    /// 正文笔记：选中文字 → 右键菜单「笔记」→ 在点击处弹出原生 <see cref="Flyout"/> 卡片输入；
    /// 被批注的文字用 <see cref="TextHighlighter"/> 铺一层与「标记」不同的琥珀色底。
    /// 轻点这段文字只弹出「只读展示卡」——像脚注那样纯展示笔记内容、不带任何按钮；
    /// 要修改或删除，回到右键菜单的「笔记」（那里才会弹出可编辑卡片）。
    ///
    /// 全部使用 WinUI 原生能力，不引入自绘层：
    ///  · 命中：<see cref="RichTextBlock.GetPositionFromPoint"/> /
    ///    <see cref="RichTextBlockOverflow.GetPositionFromPoint"/>（文档：按坐标对文本做命中测试，
    ///    返回 TextPointer），再经本类既有的「控件字符口径」换算成章内偏移。
    ///    正文控件开着文字选择，轻点 / 右键会被它自己先处理掉，所以事件必须用
    ///    AddHandler(handledEventsToo: true) 订阅，普通 += 收不到（见 AttachTextNoteInteraction）。
    ///  · 卡片：<see cref="Flyout"/> + TextBox / Button 原生控件。定位复用脚注弹窗
    ///    已验证的做法——在 ReaderGrid 里放一个 1×1 透明锚点，按点击坐标摆位后再 ShowAt：
    ///    WinUI 3 里直接 ShowAt(大容器, Position) 会被忽略，上方空间不足时还会退回窗口角落。
    ///  · 卡片内容只有「标题 / 输入框 / 按钮」：被批注的原文不放进来（长选中会撑满卡片），
    ///    改为在正文里给这段文字铺一层更实的活动底色，卡片开着时一直看得见批注范围。
    ///  · 记号：第二个 <see cref="TextHighlighter"/>（与标记各用一个实例，互不覆盖）。
    ///
    /// 位置口径与标记完全一致（见 <see cref="TextMark"/>）：章号 + 章内正文字符区间，
    /// 重排版后按区间复原，Text 只用于校验兜底。
    /// </summary>
    public sealed partial class ReaderPage
    {
        /// <summary>单本书笔记数量上限：纯防御，避免 library.json 被极端操作撑大。</summary>
        private const int MaxTextNotes = 500;

        /// <summary>单条笔记保存的被批注原文上限（只用于重排后校验偏移）。</summary>
        private const int MaxNoteQuote = 400;

        /// <summary>笔记正文上限：library.json 是整库共用元数据，单条笔记不应无限增长。</summary>
        private const int MaxNoteBody = 2000;

        /// <summary>卡片宽度（窗口更窄时按这一侧的实际剩余空间收窄）。</summary>
        private const double NoteCardWidth = 320;

        /// <summary>卡片纵向占位估算（标题 + 原文摘要 + 输入框 + 按钮行），用于判断上下哪侧放得下。</summary>
        private const double NoteCardHeightEstimate = 224;

        /// <summary>只读展示卡的纵向占位估算（两三行文字），用于判断上下哪侧放得下。</summary>
        private const double ReadNoteCardHeightEstimate = 160;

        /// <summary>卡片与窗口四边至少留出的距离：不论内容多少，卡片都不会贴着屏幕边缘。</summary>
        private const double NoteCardWindowInset = 12;

        /// <summary>卡片自身占掉的宽度：原生 FlyoutPresenter 左右内边距各 16 + 边框各 1。</summary>
        private const double NoteCardChromeWidth = 34;

        /// <summary>卡片自身占掉的高度：原生 FlyoutPresenter 上 15 / 下 17 内边距 + 边框各 1。</summary>
        private const double NoteCardChromeHeight = 34;

        /// <summary>轻点命中笔记后稍等一拍再弹卡片：双击选词会在这一拍内把选区做出来，
        /// 此时让位给选区，避免「想选词却弹出笔记」。</summary>
        private const int NoteTapConfirmDelayMs = 180;

        /// <summary>当前章的笔记（按章过滤后的缓存，排版每个段落都要查）。</summary>
        private readonly List<TextNote> _chapterTextNotes = new();

        /// <summary>笔记底色画笔（琥珀色 + 透明度），首次使用时创建并复用。
        /// 与「标记」的系统强调色底明显区分。</summary>
        private static SolidColorBrush? _textNoteBackgroundBrush;

        /// <summary>当前打开的笔记卡片：同一时间只允许一张，重复点击先关旧卡。</summary>
        private Flyout? _textNoteCard;

        /// <summary>当前打开的是不是「只读展示卡」（轻点正文弹出）。
        /// 展示卡不带任何按钮，被下一次轻点直接替换；编辑卡开着时则不打断输入。</summary>
        private bool _textNoteCardIsReadOnly;

        /// <summary>笔记卡片的定位锚点（1×1 透明元素，加在 ReaderGrid 覆盖层里，不参与排版）。</summary>
        private Border? _textNoteAnchor;

        /// <summary>等右键菜单完全关闭后再执行的卡片显示动作。
        /// MenuFlyout 由系统关闭，期间再 ShowAt 另一个浮出会冲突，因此挂到 Closed 之后再弹。</summary>
        private Action? _pendingTextNoteCard;

        /// <summary>最近一次正文右键的位置（相对 ReaderGrid），用于把新建笔记的卡片放在点击处。</summary>
        private Point _lastTextMenuPoint;
        private long _lastTextMenuPointTicks;
        private bool _lastTextMenuPointValid;

        /// <summary>正在编辑的笔记区间（章号 + 章内字符区间）。卡片打开期间在正文里铺一层
        /// 更实的笔记底色，让读者始终看得见自己批注的是哪段文字——卡片本身不再显示原文。
        /// null 表示当前没有打开的卡片。</summary>
        private (int Chapter, int Start, int Length)? _activeNoteRange;

        /// <summary>是否有正在编辑的区间：排版期据此决定要不要多画一层活动底色。</summary>
        private bool HasActiveTextNoteRange => _activeNoteRange != null;

        /// <summary>编辑卡片里正在输入的输入框。关闭卡片时（点外面关闭、换章、重排版、
        /// 返回书架、关窗）据此把没点「保存」的正文提交成笔记：原来的实现只在
        /// 点「保存」时写 note.Body，卡片被系统关掉后输入的文字就没了。</summary>
        private TextBox? _noteEditorBody;

        /// <summary>编辑卡片对应的已有笔记（null 表示新建卡片）。</summary>
        private TextNote? _noteEditorNote;
        private int _noteEditorChapter;
        private int _noteEditorStart;
        private int _noteEditorLength;
        private string _noteEditorQuote = "";

        /// <summary>页面提示的代次：连续弹出多条时只让最后一条按时隐藏。
        /// 与笔记卡片无关，放在这里是因为提示主要服务于标记/笔记的写盘反馈。</summary>
        private int _readerHintSeq;

        /// <summary>活动区间底色画笔（比笔记底更实一档，视觉上等同「这段文字正被选中处理」）。</summary>
        private static SolidColorBrush? _activeNoteBackgroundBrush;

        /// <summary>轻点 / 右键的固定委托实例：<see cref="UIElement.AddHandler"/> 只能按同一个
        /// 实例去重，同一栏目若被重复挂接，一次轻点会连弹两张卡片。</summary>
        private TappedEventHandler? _noteTappedHandler;
        private RightTappedEventHandler? _noteRightTappedHandler;

        #region 命中与点击

        /// <summary>给正文栏目挂上「点击笔记文字弹卡片」与「右键位置」跟踪。
        /// 分页模式下每个 RichTextBlock / RichTextBlockOverflow 都要挂（文字可能落在溢出栏）。</summary>
        private void AttachTextNoteInteraction(FrameworkElement element)
        {
            try
            {
                // 必须用 AddHandler(handledEventsToo: true) 订阅：
                // IsTextSelectionEnabled=true 的 RichTextBlock / RichTextBlockOverflow 会先在
                // 类处理里消费掉轻点与右键（选区、系统选区菜单都由它自己发起，事件被标记
                // Handled），普通 `Tapped +=` 的实例处理器根本不会被调用——这正是
                // 「点了被批注的文字毫无反应」「卡片不知道弹在哪、只好落在阅读区中央」的根因。
                // 同项目里 ReaderGrid 的 PointerPressed、TocList 的按键/点击也是这样订阅的。
                var tapped = _noteTappedHandler ??= new TappedEventHandler(OnTextColumnTapped);
                var rightTapped = _noteRightTappedHandler
                    ??= new RightTappedEventHandler(OnTextColumnRightTapped);
                // 重复挂接会让同一次轻点走两遍处理（旧页重排后元素可能被复用）
                try { element.RemoveHandler(UIElement.TappedEvent, tapped); } catch { }
                try { element.RemoveHandler(UIElement.RightTappedEvent, rightTapped); } catch { }
                element.AddHandler(UIElement.TappedEvent, tapped, true);
                element.AddHandler(UIElement.RightTappedEvent, rightTapped, true);
            }
            catch (Exception ex) { App.Trace($"note: attach interaction failed {ex.Message}"); }
        }

        /// <summary>轻点正文：只有正好点在已批注文字上才弹卡片，并把这次轻点标记为已处理，
        /// 阻止 PageStage_Tapped / ScrollHost_Tapped 把它当成翻页或切换栏位；
        /// 点在别处时完全放行，既有交互一字不改。</summary>
        private async void OnTextColumnTapped(object sender, TappedRoutedEventArgs e)
        {
            try
            {
                // 用真实打开状态判断（而不是引用非空）：浮层若异常未触发 Closed，
                // 陈旧引用不应永久吞掉正文的轻点
                if (_textNoteCard is { IsOpen: true })
                {
                    // 编辑卡片开着时不打断（用户正在输入）；纯展示卡片可以被下一次轻点直接替换
                    if (!_textNoteCardIsReadOnly) return;
                    CloseTextNoteCard();
                }
                if (sender is not FrameworkElement element) return;
                if (!TryResolveTextNoteSource(element, out var source) || source == null) return;
                // 已经选着字（拖选 / 双击选词）：把这次轻点留给选区
                if (source.SelectedText.Length > 0) return;

                Point hitPoint = e.GetPosition(element);
                if (!TryFindTextNoteAt(element, source, hitPoint, out var note) || note == null) return;

                e.Handled = true;   // 阻止外层把这次轻点当成翻页 / 切换栏位
                Point gridPoint = e.GetPosition(ReaderGrid);
                App.Trace($"note: tap hit ch={_chapterIndex} start={note.Start} " +
                          $"len={note.Length} pos={gridPoint.X:F1},{gridPoint.Y:F1}");

                await Task.Delay(NoteTapConfirmDelayMs);

                // 等待期间情况可能已变：卡片已开、开始选词、换章、重排版后控件离树
                if (_textNoteCard is { IsOpen: true }) return;
                if (source.SelectedText.Length > 0) return;
                if (element.XamlRoot == null) return;
                if (note.ChapterIndex != _chapterIndex) return;
                if (!_book.Notes.Contains(note)) return;
                // 轻点只「看」：纯展示卡片，没有任何操作按钮；要修改走右键菜单的「笔记」
                ShowTextNoteReadCard(note, gridPoint);
            }
            catch (Exception ex) { App.Trace($"note: tap failed {ex.Message}"); }
        }

        /// <summary>记录正文右键位置：菜单项点击时用它决定卡片弹在哪里。
        /// 不设置 Handled，右键菜单照常由系统与既有实现打开。</summary>
        private void OnTextColumnRightTapped(object sender, RightTappedRoutedEventArgs e)
        {
            try
            {
                if (sender is not FrameworkElement) return;
                _lastTextMenuPoint = e.GetPosition(ReaderGrid);
                _lastTextMenuPointTicks = Environment.TickCount64;
                _lastTextMenuPointValid = true;
            }
            catch (Exception ex) { App.Trace($"note: right tap failed {ex.Message}"); }
        }

        /// <summary>栏目元素 → 该段文字的源 RichTextBlock（溢出栏通过建页时记下的映射反查）。</summary>
        private bool TryResolveTextNoteSource(FrameworkElement element, out RichTextBlock? source)
        {
            if (element is RichTextBlock rtb)
            {
                source = rtb;
                return true;
            }
            if (_columnToSource.TryGetValue(element, out var mapped) && mapped != null)
            {
                source = mapped;
                return true;
            }
            source = null;
            return false;
        }

        /// <summary>点是否落在某条笔记的字符区间上。用文档化的坐标命中测试拿到 TextPointer，
        /// 再按本类既有的字符口径换算出章内偏移；偏移与存下来的原文对不上时不误开。</summary>
        private bool TryFindTextNoteAt(FrameworkElement element, RichTextBlock source, Point point,
            out TextNote? note)
        {
            note = null;
            TextPointer? pointer;
            try
            {
                pointer = element switch
                {
                    RichTextBlock rtb => rtb.GetPositionFromPoint(point),
                    RichTextBlockOverflow overflow => overflow.GetPositionFromPoint(point),
                    _ => null
                };
            }
            catch (Exception ex)
            {
                App.Trace($"note: hit test failed {ex.Message}");
                return false;
            }
            if (pointer == null) return false;

            foreach (var pair in _paragraphTextMap)
            {
                var info = pair.Value;
                if (!ReferenceEquals(info.Owner, source)) continue;
                var paragraph = pair.Key;
                if (pointer.Offset < paragraph.ContentStart.Offset ||
                    pointer.Offset > paragraph.ContentEnd.Offset) continue;

                // 脚注/尾注标记也是正文 Hyperlink：它的字符同样计入笔记区间，
                // 但这一击属于链接（注释卡优先），不能把它再当成「点了笔记文字」。
                if (IsPointerInsideHyperlink(paragraph, pointer)) return false;

                int local = CharOffsetOfPointer(paragraph, pointer);
                if (local < 0 || local > info.Length) return false;
                int offset = info.Start + local;

                string? plain = null;
                foreach (var candidate in _chapterTextNotes)
                {
                    if (offset < candidate.Start || offset >= candidate.Start + candidate.Length) continue;
                    int index = offset - candidate.Start;
                    if (index < candidate.Text.Length)
                    {
                        plain ??= ParagraphPlainText(paragraph);
                        if (local >= plain.Length || plain[local] != candidate.Text[index]) continue;
                    }
                    note = candidate;
                    return true;
                }
                return false;
            }
            return false;
        }

        /// <summary>指针是否落在段内的正文超链接（脚注/尾注标记等）上。
        /// 遍历口径与 <see cref="FindCharOffset"/> 完全一致：Hyperlink 继承 Span，
        /// 进入 Span 时把「当前是否在链接内」带下去，命中 Run 时返回该状态。</summary>
        private static bool IsPointerInsideHyperlink(Paragraph paragraph, TextPointer pointer)
        {
            bool Walk(IEnumerable<Inline> inlines, bool insideLink)
            {
                foreach (var inline in inlines)
                {
                    switch (inline)
                    {
                        case Run run:
                            if (pointer.Offset >= run.ContentStart.Offset &&
                                pointer.Offset <= run.ContentEnd.Offset)
                            {
                                return insideLink;
                            }
                            break;
                        case Span span:
                            if (Walk(span.Inlines, insideLink || span is Hyperlink))
                            {
                                return true;
                            }
                            break;
                        case LineBreak lineBreak:
                            if (pointer.Offset >= lineBreak.ContentStart.Offset &&
                                pointer.Offset <= lineBreak.ContentEnd.Offset)
                            {
                                return false;
                            }
                            break;
                        case InlineUIContainer container:
                            // 行内对象不占字符位，Hyperlink 内也不允许放容器（见解析器
                            // AddTextRun 的说明）；命中它就按“不在链接内”处理。
                            if (pointer.Offset >= container.ContentStart.Offset &&
                                pointer.Offset <= container.ContentEnd.Offset)
                            {
                                return false;
                            }
                            break;
                    }
                }
                return false;
            }

            return Walk(paragraph.Inlines, false);
        }

        /// <summary>把「选区起点」换算成 ReaderGrid 坐标，作为卡片定位的兜底锚点：
        /// 右键位置没能记下时，卡片仍然贴着被批注的那行字，而不是落在阅读区中央。
        /// 字符矩形是相对承载该 TextPointer 的正文控件的坐标，再经 TransformToVisual 换算。</summary>
        private bool TryGetSelectionAnchorPoint(RichTextBlock rtb, out Point point)
        {
            point = default;
            try
            {
                var start = rtb.SelectionStart;
                if (start == null) return false;
                Rect rect = start.GetCharacterRect(LogicalDirection.Forward);
                if (rect.IsEmpty || (rect.Width <= 0 && rect.Height <= 0)) return false;
                // 选区可能被呈现到溢出栏里：以 TextPointer 自己所属的正文控件为准，
                // 认不出类型时退回源控件（同一套内容坐标）。
                UIElement host = start.Parent switch
                {
                    RichTextBlock rtbHost => rtbHost,
                    RichTextBlockOverflow overflowHost => overflowHost,
                    _ => rtb
                };
                Point mapped = host.TransformToVisual(ReaderGrid)
                    .TransformPoint(new Point(rect.X, rect.Y + rect.Height));
                if (double.IsNaN(mapped.X) || double.IsNaN(mapped.Y)) return false;
                point = mapped;
                return true;
            }
            catch (Exception ex)
            {
                App.Trace($"note: selection anchor failed {ex.Message}");
                return false;
            }
        }

        #endregion

        #region 排版期登记与高亮

        /// <summary>重建本章笔记缓存。正文为空的记录不参与绘制。</summary>
        private void RebuildChapterTextNoteCache()
        {
            _chapterTextNotes.Clear();
            bool purged = false;
            for (int i = _book.Notes.Count - 1; i >= 0; i--)
            {
                var note = _book.Notes[i];
                // 手工编辑/损坏的 JSON 可能出现 null 元素：直接清掉，别让它拖垮整次排版
                if (note == null)
                {
                    _book.Notes.RemoveAt(i);
                    purged = true;
                    continue;
                }
                // 旧坐标口径（Version < CurrentVersion）的记录无法可靠换算成当前偏移。
                // 这里只跳过绘制，绝不删除：正文是读者亲手写的内容，即便当前版本定位
                // 不了，也应保留在 library.json 里（后续版本或手工修复都还有机会）。
                if (note.Version != TextNote.CurrentVersion) continue;
                if (note.ChapterIndex == _chapterIndex && note.Length > 0 &&
                    !string.IsNullOrWhiteSpace(note.Body))
                {
                    _chapterTextNotes.Add(note);
                }
            }
            if (purged) LibraryService.RequestSave();
        }

        /// <summary>把与某段落相交的笔记画到这个段落所在的 RichTextBlock 上。
        /// 每段共用一个高亮器（多个 Range），与标记的高亮器互相独立。</summary>
        private void ApplyTextNotesToParagraph(Paragraph paragraph, RichTextBlock owner, int start,
            int length, int ownerStart)
        {
            try { ApplyTextNotesToParagraphCore(paragraph, owner, start, length, ownerStart); }
            catch (Exception ex) { App.Trace($"note: apply paragraph failed {ex.Message}"); }
        }

        private void ApplyTextNotesToParagraphCore(Paragraph paragraph, RichTextBlock owner, int start,
            int length, int ownerStart)
        {
            if (length <= 0) return;
            var active = _activeNoteRange;
            bool hasActive = active.HasValue && active.Value.Chapter == _chapterIndex;
            if (_chapterTextNotes.Count == 0 && !hasActive) return;

            TextHighlighter? highlighter = null;
            TextHighlighter? activeHighlighter = null;
            string? text = null;
            int end = start + length;

            foreach (var note in _chapterTextNotes)
            {
                int from = Math.Max(start, note.Start);
                int to = Math.Min(end, note.Start + note.Length);
                if (to <= from) continue;

                text ??= ParagraphPlainText(paragraph);
                int localStart = from - start;
                int localLength = to - from;
                if (localStart < 0 || localStart + localLength > text.Length) continue;

                // 只校验存下来的那段原文；偏移对不上（段落被拆分/合并过）时
                // 按批注文字在段内重新找一次，与标记的兜底一致。
                if (!string.IsNullOrEmpty(note.Text))
                {
                    int checkOffset = from - note.Start;
                    int checkLength = Math.Min(localLength, note.Text.Length - checkOffset);
                    if (checkLength > 0 &&
                        !string.Equals(text.Substring(localStart, checkLength),
                            Slice(note.Text, checkOffset, checkLength), StringComparison.Ordinal))
                    {
                        int found = text.IndexOf(note.Text, StringComparison.Ordinal);
                        if (found < 0) continue;
                        localStart = found;
                        localLength = Math.Min(note.Length, text.Length - found);
                    }
                }
                if (localLength <= 0) continue;

                int startIndex = ownerStart + localStart;
                if (startIndex < 0 || localStart + localLength > text.Length) continue;

                highlighter ??= new TextHighlighter
                {
                    Background = TextNoteBackgroundBrush,
                    Foreground = HighlighterForegroundBrush
                };
                highlighter.Ranges.Add(new TextRange
                {
                    StartIndex = startIndex,
                    Length = localLength
                });
            }

            // 正在编辑的那段：单独一层更实的底色。不改偏移、不动正文，
            // 卡片打开期间让读者一直看得见批注范围（卡片里不再重复显示原文）。
            if (hasActive)
            {
                var range = active!.Value;
                int from = Math.Max(start, range.Start);
                int to = Math.Min(end, range.Start + range.Length);
                if (to > from)
                {
                    text ??= ParagraphPlainText(paragraph);
                    int localStart = from - start;
                    int localLength = to - from;
                    if (localStart >= 0 && localStart + localLength <= text.Length)
                    {
                        activeHighlighter = new TextHighlighter
                        {
                            Background = ActiveNoteBackgroundBrush,
                            Foreground = HighlighterForegroundBrush
                        };
                        activeHighlighter.Ranges.Add(new TextRange
                        {
                            StartIndex = ownerStart + localStart,
                            Length = localLength
                        });
                    }
                }
            }

            Commit(highlighter);
            Commit(activeHighlighter);

            void Commit(TextHighlighter? candidate)
            {
                if (candidate == null || candidate.Ranges.Count == 0) return;
                try
                {
                    owner.TextHighlighters.Add(candidate);
                    if (!_appliedHighlighters.TryGetValue(owner, out var applied))
                    {
                        applied = new List<TextHighlighter>();
                        _appliedHighlighters[owner] = applied;
                    }
                    applied.Add(candidate);
                }
                catch (Exception ex) { App.Trace($"note: add highlighter failed {ex.Message}"); }
            }
        }

        /// <summary>笔记底色：便签琥珀，与「标记」的系统强调色底明显不同。</summary>
        private static SolidColorBrush TextNoteBackgroundBrush
        {
            get
            {
                if (_textNoteBackgroundBrush != null) return _textNoteBackgroundBrush;
                _textNoteBackgroundBrush = new SolidColorBrush(
                    Windows.UI.Color.FromArgb(0x66, 0xFF, 0xC1, 0x07));
                return _textNoteBackgroundBrush;
            }
        }

        /// <summary>正在编辑区间的底色：同一支琥珀加深一点，明确「这段文字正在被批注」。</summary>
        private static SolidColorBrush ActiveNoteBackgroundBrush
        {
            get
            {
                if (_activeNoteBackgroundBrush != null) return _activeNoteBackgroundBrush;
                _activeNoteBackgroundBrush = new SolidColorBrush(
                    Windows.UI.Color.FromArgb(0xB4, 0xFF, 0xB3, 0x00));
                return _activeNoteBackgroundBrush;
            }
        }

        #endregion

        #region 卡片

        /// <summary>右键菜单「笔记」被点击：把当前选区（PrepareTextMenu 已算好的区间）做成一张卡片。
        /// 选区与已有笔记重叠时直接打开那条笔记，不产生重复记录。
        /// 菜单由系统关闭，这里只登记动作，等 Closed 之后再弹，避免两个浮出抢焦点。</summary>
        private void ApplyPendingTextNoteCommand(RichTextBlock rtb)
        {
            try
            {
                if (_pendingMarks.Count == 0) return;
                var pieces = _pendingMarks.ToList();
                int start = pieces.Min(p => p.Start);
                int end = pieces.Max(p => p.Start + p.Length);
                if (end <= start) return;

                string quote = BuildTextNoteQuote(pieces, start, end);
                var existing = _chapterTextNotes.FirstOrDefault(n => n.Start < end && start < n.Start + n.Length);
                int chapter = _chapterIndex;
                // 只认刚刚发生的右键：键盘打开菜单（Shift+F10）时没有新坐标，不能落到旧位置
                bool pointFresh = _lastTextMenuPointValid &&
                                  Environment.TickCount64 - _lastTextMenuPointTicks < 5000;
                Point? gridPoint = pointFresh ? _lastTextMenuPoint : null;
                _lastTextMenuPointValid = false;
                // 右键坐标拿不到时（菜单由框架打开、位置事件未送达）：用选区起点换算，
                // 卡片仍然贴着被批注的那行字，不再掉到阅读区中间。
                bool fromSelection = false;
                if (gridPoint == null)
                {
                    fromSelection = TryGetSelectionAnchorPoint(rtb, out var selectionPoint);
                    if (fromSelection) gridPoint = selectionPoint;
                }
                App.Trace($"note: card anchor={(pointFresh ? "rightTap" : fromSelection ? "selection" : "center")} " +
                          $"ch={chapter} start={start} len={end - start}");

                _pendingTextNoteCard = () =>
                {
                    // 收起选区（与标记一致）：焦点马上要移到卡片的输入框，选区高亮本来也会消失；
                    // 被批注的范围改由 ShowTextNoteCard 铺上的活动底色持续指明。
                    // 放在菜单关闭后做，避免折叠选区反过来影响菜单的关闭流程
                    try
                    {
                        var caret = rtb.SelectionEnd;
                        if (caret != null) rtb.Select(caret, caret);
                    }
                    catch { }

                    if (existing != null)
                    {
                        ShowTextNoteCard(existing, existing.ChapterIndex, existing.Start,
                            existing.Length, existing.Text, gridPoint);
                    }
                    else
                    {
                        ShowTextNoteCard(null, chapter, start, end - start, quote, gridPoint);
                    }
                };
            }
            catch (Exception ex) { App.Trace($"note: prepare card failed {ex.Message}"); }
        }

        /// <summary>在菜单真正关闭后执行待弹卡片动作（由菜单的 Closed 调用）。</summary>
        private void RunPendingTextNoteCard()
        {
            var action = _pendingTextNoteCard;
            _pendingTextNoteCard = null;
            if (action == null) return;

            void Invoke()
            {
                try { action(); }
                catch (Exception ex) { App.Trace($"note: show card failed {ex.Message}"); }
            }
            if (!DispatcherQueue.TryEnqueue(Invoke)) Invoke();
        }

        /// <summary>弹出笔记卡片：新建时 note 为 null，编辑时为已有记录。
        /// 位置用 ReaderGrid 覆盖层里的 1×1 锚点确定（见类注释），宽高按点击点四周的实际
        /// 剩余空间收敛，卡片与窗口四边始终留出 <see cref="NoteCardWindowInset"/>。</summary>
        private void ShowTextNoteCard(TextNote? note, int chapter, int start, int length, string quote,
            Point? gridPoint)
        {
            CloseTextNoteCard();
            if (ReaderGrid.ActualWidth <= 0 || ReaderGrid.ActualHeight <= 0) return;

            var horizontal = ResolveNoteCardHorizontal(gridPoint, NoteCardWidth);
            var vertical = ResolveNoteCardVertical(horizontal.Position, NoteCardHeightEstimate,
                preferAbove: false);
            double cardWidth = Math.Max(240, horizontal.ContentWidth);

            // 卡片从上到下：标题 → 被批注的原文（最多两行，超出用省略号）→ 输入框 → 按钮行。
            // 按这一侧剩余空间反算输入框高度；超长正文仍由输入框自己的滚动承接。
            // 原文里的换行只用于排版对齐，放进单行摘要时换成空格，避免出现空白行。
            string rawQuote = (note?.Text ?? quote ?? "").Replace('\r', ' ').Replace('\n', ' ');
            bool showQuote = rawQuote.Length > 0;
            // 固定部件占掉的高度：FlyoutPresenter 上下内边距 33 + 上下边框 2 + 标题行 24
            // + StackPanel 三处 12 间距 + 底栏 38；显示原文时再多两行文字(约 34)和一处 12 间距。
            double chromeHeight = 133 + (showQuote ? 46 : 0);
            // MaxHeight 是「这一侧最多能放多高」。扣掉固定部件后剩余空间才是输入框高度：
            // 旧实现把下限写死成 132，空间不足时 cardHeight 会超过 MaxHeight，
            // presenter 再按 cardHeight 设上限，卡片就被窗口边缘裁掉底部按钮。
            // 现在输入框优先服从剩余空间，只有极端窄窗口才保留 60 的最低可输入高度。
            double bodyAvailable = Math.Max(0, vertical.MaxHeight - chromeHeight - 4);
            double bodyHeight = Math.Max(60, Math.Min(320, bodyAvailable));
            double cardHeight = bodyHeight + chromeHeight;

            var panel = new StackPanel { Spacing = 12, Width = cardWidth };

            var header = new TextBlock
            {
                Text = note != null ? "编辑笔记" : "添加笔记",
                FontSize = 18,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold
            };
            panel.Children.Add(header);

            // 被批注的原文只做摘要。TextBlock 的 CharacterEllipsis 会连同末尾的右引号一起裁掉，
            // 所以不能让控件自己截断：先用原生 TextBlock.Measure 按实际字体量出宽度，
            // 二分求出两行放得下的最长正文，再拼上省略号和右引号，让「…」始终成对。
            // 完整原文仍保存在 TextNote.Text 中，这里只影响显示。
            const double quoteFontSize = 13;
            int keepChars = 0;
            // 直接用摘要自己的 TextBlock 测量，不再额外保留一个测量用的临时控件
            var quoteBlock = new TextBlock { FontSize = quoteFontSize, TextWrapping = TextWrapping.NoWrap };
            double WidthOf(string s)
            {
                quoteBlock.Text = s;
                quoteBlock.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                return quoteBlock.DesiredSize.Width;
            }
            double openWidth = WidthOf("「");
            double tailWidth = WidthOf("…」");
            // CJK 禁则使每行行末可能空出至多一个字，两行共预留两个字的宽度。
            double budget = Math.Max(1, cardWidth * 2 - openWidth - tailWidth - 2 * quoteFontSize);
            if (openWidth > 0 && tailWidth > 0)
            {
                int lo = 1, hi = rawQuote.Length;
                while (lo <= hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (WidthOf(rawQuote.Substring(0, mid)) <= budget)
                    {
                        keepChars = mid;
                        lo = mid + 1;
                    }
                    else hi = mid - 1;
                }
            }
            else
            {
                // 测量不可用时的兜底：按每字 1.15 倍字号估算，宁短勿长，避免再次裁掉右引号
                keepChars = Math.Max(1, (int)(cardWidth * 2 / (quoteFontSize * 1.15)) - 3);
            }
            string quoteSummary = rawQuote.Length <= keepChars
                ? "「" + rawQuote + "」"
                : "「" + rawQuote.Substring(0, keepChars) + "…」";
            if (showQuote)
            {
                quoteBlock.Text = quoteSummary;
                quoteBlock.TextWrapping = TextWrapping.Wrap;
                quoteBlock.MaxLines = 2;
                // 兜底：若实际字体度量与测量时略有差异，仍不越出两行；正常不触发
                quoteBlock.TextTrimming = TextTrimming.CharacterEllipsis;
                if (Application.Current.Resources.TryGetValue("TextFillColorSecondaryBrush",
                        out var quoteObj) && quoteObj is Brush quoteBrush)
                {
                    quoteBlock.Foreground = quoteBrush;
                }
                panel.Children.Add(quoteBlock);
            }

            // WinUI 的 TextBox 对赋值顺序敏感：Text 在 AcceptsReturn 之前赋值时，控件只保留
            // 第一行，后面的段落会被丢掉（microsoft-ui-xaml#10956、windows-rs#5358）。
            // 笔记正文是带换行的多段文字，因此必须先建好控件、设好 AcceptsReturn，最后再赋 Text。
            // 白色遮挡的根因是 TextBox.Padding 被原生模板绑到内部 ScrollViewer：
            // 上下 Padding 一旦非 0，滚动时那条留白带就会盖住首尾行。
            // 因此这里上下 Padding 保持 0，只保留左右 12 的边距；不加外层边框，
            // 避免和 TextBox 自身的原生边框叠成两道边。
            var body = new TextBox
            {
                PlaceholderText = "写下你的想法…",
                AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap,
                Height = bodyHeight,
                Padding = new Thickness(12, 0, 12, 0),
                // 中文正文不需要拼写检查（行为设置，不改外观）
                IsSpellCheckEnabled = false,
                // MaxLength 同样要在 Text 之前设定：控件会按 MaxLength 截短已有文字。
                // 新笔记最多 2000 字；旧笔记若本来就更长，允许保持原长度但不能再增长，
                // 避免每次编辑都把上限放宽 2000 字、最终实际不封顶。
                MaxLength = Math.Max(MaxNoteBody, note?.Body?.Length ?? 0)
            };
            // 明确要求纵向滚动条：正文比输入区高时，读者能一眼看出「下面还有」并可滚动查看
            ScrollViewer.SetVerticalScrollBarVisibility(body, ScrollBarVisibility.Auto);
            body.Text = note?.Body ?? "";
            // 记录「这张卡片正在编辑什么」：关闭时若正文与已保存版本不一致，
            // 由 CommitTextNoteDraft 提交，避免输入被系统关闭浮出或换章冲掉。
            _noteEditorBody = body;
            _noteEditorNote = note;
            _noteEditorChapter = chapter;
            _noteEditorStart = start;
            _noteEditorLength = length;
            _noteEditorQuote = quote ?? "";
            panel.Children.Add(body);

            // 底栏不再画分隔线：高度收为 38，按钮组贴底对齐，缩小按钮到卡片底边的距离。
            var footer = new Grid { Height = 38 };
            var footerButtons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom
            };
            footer.Children.Add(footerButtons);

            var saveButton = new Button
            {
                Content = "保存",
                MinWidth = 88,
                MinHeight = 32,
                IsEnabled = !string.IsNullOrWhiteSpace(body.Text)
            };
            if (Application.Current.Resources.TryGetValue("AccentButtonStyle", out var styleObj) &&
                styleObj is Style accentStyle)
            {
                saveButton.Style = accentStyle;
            }

            // 编辑卡高度上限就是上面算出的确定卡片高度；背景保持原生 FlyoutPresenter
            var flyout = new Flyout
            {
                FlyoutPresenterStyle = CreateNoteCardPresenterStyle(cardHeight + 4)
            };

            if (note != null)
            {
                // 与「保存」同一种按钮、同一尺寸：删除只是次要操作（默认按钮的浅色底），
                // 不再是看起来像正文链接的一行文字
                var deleteButton = new Button
                {
                    Content = "删除",
                    MinWidth = 88,
                    MinHeight = 32
                };
                int deleteStep = 0;
                deleteButton.Click += (_, _) =>
                {
                    try
                    {
                        // 删除是不可撤销的：第一次点击只变成确认态，再点一次才真正删掉
                        if (deleteStep++ == 0)
                        {
                            deleteButton.Content = "确认删除";
                            // 确认态只把文字换成系统「危险」色，按钮本身仍是同一套样式
                            if (Application.Current.Resources.TryGetValue(
                                    "SystemFillColorCriticalBrush", out var criticalObj) &&
                                criticalObj is Brush criticalBrush)
                            {
                                deleteButton.Foreground = criticalBrush;
                            }
                            return;
                        }
                        _book.Notes.Remove(note);
                        // 删除是明确动作：先清掉草稿状态，Closed 里不能再把正文提交回来
                        _noteEditorBody = null;
                        _noteEditorNote = null;
                        RebuildChapterTextNoteCache();
                        RefreshTextMarks();
                        PersistAnnotationsInBackground("笔记删除");
                        flyout.Hide();
                    }
                    catch (Exception ex) { App.Trace($"note: delete failed {ex.Message}"); }
                };
                footerButtons.Children.Add(deleteButton);
            }

            footerButtons.Children.Add(saveButton);
            panel.Children.Add(footer);

            body.TextChanged += (_, _) =>
                saveButton.IsEnabled = !string.IsNullOrWhiteSpace(body.Text);

            saveButton.Click += (_, _) =>
            {
                try
                {
                    // 不再 Trim：正文首尾的换行/缩进可能是读者有意保留的排版，
                    // 是否算「空」用 IsNullOrWhiteSpace 判断，写盘时原样保存。
                    string content = body.Text ?? "";
                    if (string.IsNullOrWhiteSpace(content)) return;
                    if (note != null)
                    {
                        // 日志实据：保存前后的正文长度，用来判断内容是否在编辑/保存环节被截短
                        App.Trace($"note: save body old={note.Body?.Length ?? 0} new={content.Length}");
                        note.Body = content;
                        note.UpdatedAt = DateTime.Now;
                    }
                    else
                    {
                        if (_book.Notes.Count >= MaxTextNotes)
                        {
                            // 上限是防御性限制，但必须让读者知道这次没有保存
                            ShowReaderHint($"笔记数量已达上限（{MaxTextNotes} 条），" +
                                           "请先删除一些旧笔记再保存。");
                            return;
                        }
                        App.Trace($"note: save body new={content.Length} (new note)");
                        _book.Notes.Add(new TextNote
                        {
                            Version = TextNote.CurrentVersion,
                            ChapterIndex = chapter,
                            Start = start,
                            Length = length,
                            Text = quote ?? "",
                            Body = content
                        });
                    }
                    // 已由本次点击提交：清掉草稿状态，Closed 里不再重复提交
                    _noteEditorBody = null;
                    _noteEditorNote = null;
                    RebuildChapterTextNoteCache();
                    RefreshTextMarks();
                    PersistAnnotationsInBackground("笔记");
                    flyout.Hide();
                }
                catch (Exception ex) { App.Trace($"note: save failed {ex.Message}"); }
            };

            flyout.Opened += (_, _) =>
            {
                try
                {
                    body.Focus(FocusState.Programmatic);
                    body.SelectionStart = body.Text.Length;
                    // 日志实据：输入框实际高度与控件内文字长度，用于区分「显示不全」与「内容真的丢了」
                    App.Trace($"note: edit card opened text={body.Text.Length} box={body.ActualHeight:F0}");
                }
                catch (Exception ex) { App.Trace($"note: focus body failed {ex.Message}"); }
            };
            flyout.Closed += (_, _) =>
            {
                // 已经被新卡片接管时不要动状态：新卡片的活动底色正等着显示
                if (!ReferenceEquals(_textNoteCard, flyout)) return;
                // 轻点卡片外面由系统关闭浮出，不会走 CloseTextNoteCard：
                // 未点「保存」的正文在这里提交，否则输入的内容会随卡片一起消失。
                CommitTextNoteDraft();
                _textNoteCard = null;
                _textNoteCardIsReadOnly = false;
                ClearActiveTextNoteRange();
            };
            flyout.Content = panel;

            try
            {
                // 先点亮活动底色：卡片打开期间，正文里被批注的那段始终是可见的
                // 「处理中」状态（取代原来的选中高亮——焦点移到输入框后选区必然消失）
                _activeNoteRange = (chapter, start, length);
                RefreshTextMarks();

                _textNoteCardIsReadOnly = false;
                App.Trace($"note: edit card open body={note?.Body?.Length ?? 0} quote={rawQuote.Length} " +
                          $"box={body.Text.Length} h={bodyHeight:F0} cardH={cardHeight:F0} " +
                          $"maxH={vertical.MaxHeight:F0}");
                ShowTextNoteFlyout(flyout, horizontal.Position,
                    NoteCardPlacement(horizontal.AlignLeft, vertical.OpenAbove));
            }
            catch (Exception ex)
            {
                _textNoteCard = null;
                _textNoteCardIsReadOnly = false;
                // 卡片没显示成功：清掉草稿引用，避免 Close 时把空内容提交成笔记
                _noteEditorBody = null;
                _noteEditorNote = null;
                ClearActiveTextNoteRange();
                App.Trace($"note: show card failed {ex.Message}");
            }
        }

        /// <summary>轻点被批注文字时弹出的「只读展示卡」：只有笔记正文，没有任何按钮或输入框。
        /// 排版与脚注卡片完全一致：字体 / 字号 / 行距 / 文字色跟随正文，卡片外观共用
        /// <see cref="CreateNoteCardPresenterStyle"/>。宽高都按点击点四周的实际剩余空间收敛，
        /// 卡片与窗口四边始终留出 <see cref="NoteCardWindowInset"/>，超出高度由卡片内滚动承接。
        /// 要修改这条笔记，走右键菜单里的「笔记」——那里才弹可编辑卡片。</summary>
        private void ShowTextNoteReadCard(TextNote note, Point? gridPoint)
        {
            CloseTextNoteCard();
            if (ReaderGrid.ActualWidth <= 0 || ReaderGrid.ActualHeight <= 0) return;
            string content = note.Body ?? "";
            if (content.Length == 0) return;

            var settings = ReaderSettings.Current;
            double lineHeight = Math.Max(settings.FontSize, settings.FontSize * settings.LineSpacing);

            // 只读卡的显示文本：缩进只用来区分段落，所以只有两段以上才沿用正文
            //「段落首行缩进两字」，给每个非空段补两个全角空格；只有一段时（哪怕只有一个字）
            // 没有可区分的对象，顶格显示更自然。只影响显示，note.Body 原样保存，
            // 编辑卡（TextBox）与脚注卡（ReaderPage.xaml.cs）都不走这里。
            string normalized = content.Replace("\r\n", "\n").Replace('\r', '\n');
            string[] lines = normalized.Split('\n');
            int paragraphCount = lines.Count(line => !string.IsNullOrWhiteSpace(line));
            string display = paragraphCount > 1
                ? string.Join("\n", lines.Select(line =>
                    string.IsNullOrWhiteSpace(line) ? line : "\u3000\u3000" + line))
                : normalized;

            // 观感上的宽度上限：窗口宽度的 42%，最多 400（原生内容区 424，不会触发横向滚动）。
            // 真正用多少还要看这一侧到窗口边缘还剩多少（见 ResolveNoteCardHorizontal）。
            double idealWidth = Math.Max(280, Math.Min(400, ReaderGrid.ActualWidth * 0.42));
            var horizontal = ResolveNoteCardHorizontal(gridPoint, idealWidth);
            // 用真正落到卡片上的内容宽度估高：窄一点就多排几行，估准了就不会打开后再纠正位置。
            // 传显示文本（含缩进空格），估出来的高度才和实际排版一致。
            double heightEstimate = EstimateCardTextHeight(display, horizontal.ContentWidth,
                settings.FontSize, lineHeight);
            var vertical = ResolveNoteCardVertical(horizontal.Position, heightEstimate,
                preferAbove: false);

            var (_, fg) = settings.GetThemeColors();
            var text = new TextBlock
            {
                Text = display,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = horizontal.ContentWidth,
                // 字体 / 字号 / 行距 / 文字颜色全部跟随正文，注释与书页观感一致
                FontFamily = FontFamilyCache.Get(settings.FontFamilyName),
                FontSize = settings.FontSize,
                LineHeight = lineHeight,
                Foreground = new SolidColorBrush(Hex(fg))
            };

            // 高度上限 = 这一侧到窗口边缘的剩余空间（减留白与卡片内边距），
            // 不另包 ScrollViewer：超出部分由 FlyoutPresenter 原生模板的纵向滚动承接，
            // 卡片既不会顶到上下边缘，也不会出现内层视口造成的那圈白边。
            var flyout = new Flyout
            {
                Content = text,
                FlyoutPresenterStyle = CreateNoteCardPresenterStyle(vertical.MaxHeight)
            };
            flyout.Closed += (_, _) =>
            {
                if (!ReferenceEquals(_textNoteCard, flyout)) return;
                _textNoteCard = null;
                _textNoteCardIsReadOnly = false;
            };

            try
            {
                _textNoteCardIsReadOnly = true;
                ShowTextNoteFlyout(flyout, horizontal.Position,
                    NoteCardPlacement(horizontal.AlignLeft, vertical.OpenAbove));
            }
            catch (Exception ex)
            {
                _textNoteCard = null;
                _textNoteCardIsReadOnly = false;
                App.Trace($"note: show read card failed {ex.Message}");
            }
        }

        /// <summary>估算纯文字卡片的高度（只用来判断上下哪侧放得下）：中文按「一个字≈一个字号宽」
        /// 折算每行字数，换行符单独占一行，再加上原生 FlyoutPresenter 的上下内边距 32。
        /// 笔记卡片与注释卡片共用。</summary>
        private static double EstimateCardTextHeight(string content, double contentWidth,
            double fontSize, double lineHeight)
        {
            if (fontSize <= 0 || lineHeight <= 0) return ReadNoteCardHeightEstimate;
            double perLine = Math.Max(1, Math.Floor(contentWidth / fontSize));
            int hardBreaks = 0;
            foreach (char c in content)
            {
                if (c == '\n' || c == '\r') hardBreaks++;
            }
            double lines = Math.Ceiling(content.Length / perLine) + hardBreaks;
            return lines * lineHeight + 32;
        }

        /// <summary>横向：定位点（相对 ReaderGrid）+ 朝哪一侧展开 + 这条内容区实际能有多宽。
        /// 卡片左/右边缘与窗口边缘固定留出 <see cref="NoteCardWindowInset"/>，
        /// 宽度不够时宁可窄一点多排几行，也不贴着屏幕边。笔记卡片与注释卡片共用。</summary>
        private (Point Position, bool AlignLeft, double ContentWidth) ResolveNoteCardHorizontal(
            Point? gridPoint, double idealContentWidth)
        {
            Point position = gridPoint ?? new Point(
                Math.Max(1, ReaderGrid.ActualWidth * 0.5),
                Math.Max(1, ReaderGrid.ActualHeight * 0.8));
            position = new Point(
                Math.Clamp(position.X, 0, Math.Max(0, ReaderGrid.ActualWidth - 1)),
                Math.Clamp(position.Y, 0, Math.Max(0, ReaderGrid.ActualHeight - 1)));

            double rightSpace = Math.Max(0, ReaderGrid.ActualWidth - position.X);
            double leftSpace = Math.Max(0, position.X);
            // 右侧放得下整张卡片就用右侧；否则优先选空间更大的一侧
            bool alignLeft = rightSpace >= idealContentWidth + NoteCardChromeWidth + NoteCardWindowInset ||
                             rightSpace >= leftSpace;
            double sideSpace = alignLeft ? rightSpace : leftSpace;
            // 扣掉与窗口边缘的留白，以及卡片自身的边框 + 左右内边距
            double availableWidth = sideSpace - NoteCardWindowInset - NoteCardChromeWidth;
            double contentWidth = Math.Max(180, Math.Min(idealContentWidth, availableWidth));
            return (position, alignLeft, contentWidth);
        }

        /// <summary>纵向：向上还是向下展开，以及这一侧能给卡片的最大高度。
        /// 最大高度取两者较小值——该侧剩余空间（扣掉与窗口边缘的留白、卡片边框内边距），
        /// 以及阅读区高度的 70%。内容再多也只在这张卡里滚动：既不会把卡片撑到屏幕边缘，
        /// 也不会出现一张几乎占满整屏的卡片。
        /// <paramref name="preferAbove"/> 为 true 时优先浮在锚点上方（注释卡片的既有习惯），
        /// 只有上方确实更局促时才翻到下方；笔记卡片则优先向下。</summary>
        private (bool OpenAbove, double MaxHeight) ResolveNoteCardVertical(Point position,
            double heightEstimate, bool preferAbove)
        {
            double aboveSpace = Math.Max(0, position.Y);
            double belowSpace = Math.Max(0, ReaderGrid.ActualHeight - position.Y);
            // 估算值已含卡片上下内边距，这里只需再加与窗口边缘的留白
            double need = heightEstimate + NoteCardWindowInset;
            bool openAbove = preferAbove
                ? aboveSpace >= need || aboveSpace >= belowSpace
                : belowSpace < need && aboveSpace > belowSpace;
            double sideSpace = openAbove ? aboveSpace : belowSpace;
            double maxHeight = Math.Min(
                sideSpace - NoteCardWindowInset - NoteCardChromeHeight,
                ReaderGrid.ActualHeight * 0.7);
            return (openAbove, Math.Max(140, maxHeight));
        }

        /// <summary>展开方向：左右对齐 + 上/下，组合成 FlyoutPlacementMode。</summary>
        private static FlyoutPlacementMode NoteCardPlacement(bool alignLeft, bool openAbove)
        {
            if (openAbove)
            {
                return alignLeft ? FlyoutPlacementMode.TopEdgeAlignedLeft
                                 : FlyoutPlacementMode.TopEdgeAlignedRight;
            }
            return alignLeft ? FlyoutPlacementMode.BottomEdgeAlignedLeft
                             : FlyoutPlacementMode.BottomEdgeAlignedRight;
        }

        /// <summary>把笔记浮出摆到算好的位置并显示：ReaderGrid 覆盖层里的 1×1 锚点 + 指定展开方向。
        /// WinUI 3 里 ShowAt(大容器, Position) 的 Position 会被忽略，必须相对真实元素定位。</summary>
        private void ShowTextNoteFlyout(Flyout flyout, Point position, FlyoutPlacementMode placement)
        {
            var anchor = EnsureTextNoteAnchor();
            anchor.Margin = new Thickness(position.X, position.Y, 0, 0);
            // Margin 改动要等下一次 layout pass 才生效；ShowAt 只读元素当前位置
            anchor.UpdateLayout();

            _textNoteCard = flyout;
            App.Trace($"note: card show pos={position.X:F1},{position.Y:F1} " +
                      $"placement={placement} grid={ReaderGrid.ActualWidth:F0}x{ReaderGrid.ActualHeight:F0}");
            flyout.ShowAt(anchor, new FlyoutShowOptions { Placement = placement });
        }

        /// <summary>笔记卡片的定位锚点：1×1、不可命中、绝对定位在 ReaderGrid 覆盖层里。</summary>
        private Border EnsureTextNoteAnchor()
        {
            if (_textNoteAnchor != null) return _textNoteAnchor;
            _textNoteAnchor = new Border
            {
                Width = 1,
                Height = 1,
                IsHitTestVisible = false,
                Background = new SolidColorBrush(Windows.UI.Color.FromArgb(0, 0, 0, 0)),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
            ReaderGrid.Children.Add(_textNoteAnchor);
            return _textNoteAnchor;
        }

        /// <summary>把编辑卡片里尚未点「保存」的正文提交成笔记。
        /// 触发时机：系统关闭浮出（轻点卡片外面）、换章 / 重排版、
        /// 返回书架 / 关闭窗口。用户主动点过保存或删除时草稿状态已清空，这里什么都不做。</summary>
        private void CommitTextNoteDraft()
        {
            var body = _noteEditorBody;
            if (body == null) return;
            var note = _noteEditorNote;
            int chapter = _noteEditorChapter;
            int start = _noteEditorStart;
            int length = _noteEditorLength;
            string quote = _noteEditorQuote;
            // 先清状态：提交过程中任何重入（Closed / CloseTextNoteCard）都不应再提交一次
            _noteEditorBody = null;
            _noteEditorNote = null;

            string content;
            try { content = body.Text ?? ""; }
            catch (Exception ex)
            {
                App.Trace($"note: read draft failed {ex.Message}");
                return;
            }
            if (string.IsNullOrWhiteSpace(content)) return;
            // 导航启动失败/被取消时 DetachStaticHandlers 也会走到这里：此时还没有书
            if (_book == null) return;

            try
            {
                if (note != null)
                {
                    // 正文没改过：不需要多余写盘
                    if (string.Equals(note.Body ?? "", content, StringComparison.Ordinal)) return;
                    // 卡片开着时笔记被删掉了：不要把它复活成一条新笔记
                    if (!_book.Notes.Contains(note)) return;
                    note.Body = content;
                    note.UpdatedAt = DateTime.Now;
                    App.Trace($"note: draft committed (edit) len={content.Length}");
                }
                else
                {
                    if (_book.Notes.Count >= MaxTextNotes)
                    {
                        ShowReaderHint($"笔记数量已达上限（{MaxTextNotes} 条），" +
                                       "这段未保存的正文没有被写入。");
                        App.Trace("note: draft dropped, note limit reached");
                        return;
                    }
                    _book.Notes.Add(new TextNote
                    {
                        Version = TextNote.CurrentVersion,
                        ChapterIndex = chapter,
                        Start = start,
                        Length = length,
                        Text = quote,
                        Body = content
                    });
                    App.Trace($"note: draft committed (new) ch={chapter} " +
                              $"start={start} len={length} body={content.Length}");
                }
                RebuildChapterTextNoteCache();
                RefreshTextMarks();
                PersistAnnotationsInBackground("笔记草稿");
            }
            catch (Exception ex)
            {
                App.Trace($"note: commit draft failed {ex.Message}");
            }
        }

        /// <summary>关窗专用：在 library.json 退出冲刷之前提交笔记卡片的未保存正文。
        /// 关窗路径的顺序是「先冲刷元数据、后摘静态订阅」，若等到 DetachStaticHandlers
        /// 才提交，这条笔记只留在内存里，进程退出即丢失。</summary>
        internal void CommitPendingNoteDraftForClose() => CommitTextNoteDraft();

        /// <summary>关掉仍打开的笔记卡片（重开、换章、删除后都要收干净）。</summary>
        private void CloseTextNoteCard()
        {
            // 先提交未保存的正文，再收起浮出：否则 CloseTextNoteCard 一 Hide，
            // Closed 回调里草稿状态已被清空，输入的内容就真的没了。
            CommitTextNoteDraft();
            var flyout = _textNoteCard;
            _textNoteCard = null;
            _textNoteCardIsReadOnly = false;
            // 先撤掉活动底色：旧卡片被新卡片替换时，新卡片会立刻重新点亮自己那一段
            ClearActiveTextNoteRange();
            if (flyout == null) return;
            try { flyout.Hide(); }
            catch (Exception ex) { App.Trace($"note: close card failed {ex.Message}"); }
        }

        /// <summary>撤掉活动区间的临时底色；没有活动区间时什么都不做（避免无谓重绘）。</summary>
        private void ClearActiveTextNoteRange()
        {
            if (_activeNoteRange == null) return;
            _activeNoteRange = null;
            RefreshTextMarks();
        }

        /// <summary>把选区各段的原文按“章内字符空间”放回同一字符串（限长）。
        /// 不能简单把各段文本首尾相接：CollectPendingMarks 会裁掉每段首尾空白，
        /// 段间空隙仍计入 note.Start/Length。拼接时必须保留这些空隙（用换行占位），
        /// 否则第二段之后 from - note.Start 的下标会整体前移，高亮与轻点都会失配。</summary>
        private static string BuildTextNoteQuote(IEnumerable<TextMark> pieces, int start, int end)
        {
            int length = Math.Min(Math.Max(0, end - start), MaxNoteQuote);
            if (length <= 0) return "";
            var chars = new char[length];
            Array.Fill(chars, '\n');
            foreach (var piece in pieces)
            {
                if (string.IsNullOrEmpty(piece.Text)) continue;
                int offset = piece.Start - start;
                if (offset < 0 || offset >= length) continue;
                int copy = Math.Min(piece.Text.Length, length - offset);
                if (copy > 0) piece.Text.CopyTo(0, chars, offset, copy);
            }
            return new string(chars);
        }

        #endregion
    }
}
