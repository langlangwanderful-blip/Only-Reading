using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace 只是阅读.Models
{
    /// <summary>书签</summary>
    public class Bookmark
    {
        public int ChapterIndex { get; set; }
        /// <summary>书签位置键：Mode 为 "page" 时是真实页码；Mode 为 "scroll" 时是
        /// 章内滚动比例 ×1000 的量化值。旧数据无 Mode，按分页语义处理。</summary>
        public int PageIndex { get; set; }
        /// <summary>创建书签时的阅读模式："page" / "scroll"；空=旧数据（按分页处理）。</summary>
        public string Mode { get; set; } = "";
        /// <summary>创建书签时在章内的位置比例（0~1），用于在另一种阅读模式下
        /// 近似还原位置；旧数据为 -1（未知）。非有限值会让整库 JSON 序列化失败。</summary>
        private double _fraction = -1;
        public double Fraction
        {
            get => _fraction;
            set => _fraction = !double.IsFinite(value) ? -1 : Math.Clamp(value, -1, 1);
        }
        public string ChapterTitle { get; set; } = "";
        public string Excerpt { get; set; } = "";
        public DateTime CreatedAt { get; set; } = DateTime.Now;

        public string DisplayTitle =>
            string.IsNullOrWhiteSpace(ChapterTitle) ? $"第 {ChapterIndex + 1} 章" : ChapterTitle;
    }

    /// <summary>正文标记：选中文字后用右键菜单「标记」加上的记号。
    /// 位置以「章号 + 章内正文字符区间」记录，重排版（改字号 / 改窗口尺寸）
    /// 后仍能按字符区间复原；<see cref="Text"/> 兼作校验与定位兜底。</summary>
    public class TextMark
    {
        /// <summary>当前坐标口径版本。历史版本：
        ///  · 1（或缺失=0）：把 TextPointer.Offset（富文本符号偏移）当纯文本下标，整体错位；
        ///  · 2：按「纯文本」记账，但把 InlineUIContainer（1×1 锚点标记、行内小图、
        ///    注音覆盖层）算成了 1 个字符——实测 TextRange 里行内对象不占字符位，
        ///    于是每个行内对象之后的高亮整体右移，选中一个字却标到它后面一个字；
        ///  · 3：与 TextRange 字符口径一致（Run 逐字符、LineBreak 计 1、行内对象计 0、
        ///    段间计 0）。旧版本数据无法可靠换算（行内对象数量随解析/图片加载而变），
        ///    读回时直接丢弃。</summary>
        public const int CurrentVersion = 3;

        /// <summary>写入时的坐标口径版本（见 <see cref="CurrentVersion"/>）。</summary>
        public int Version { get; set; }
        public int ChapterIndex { get; set; }
        /// <summary>标记起点在章节正文（全部段落文字依次拼接）中的字符偏移。</summary>
        public int Start { get; set; }
        public int Length { get; set; }
        /// <summary>被标记的文字：重排后段落拆分/合并导致偏移漂移时用它重新定位。</summary>
        public string Text { get; set; } = "";
        public DateTime CreatedAt { get; set; } = DateTime.Now;
    }

    /// <summary>正文笔记：选中文字后用右键菜单「笔记」写下的批注。
    /// 位置口径与 <see cref="TextMark"/> 完全一致（章号 + 章内正文字符区间，
    /// Run 逐字符、LineBreak 计 1、InlineUIContainer 与段间分隔计 0），
    /// 因此改字号、改窗口尺寸重排版后仍能按字符区间复原；
    /// <see cref="Text"/> 存被批注的原文（截断），用于重排后校验偏移是否仍对得上。</summary>
    public class TextNote
    {
        /// <summary>当前坐标口径版本（与 <see cref="TextMark.CurrentVersion"/> 同一套字符口径）。
        /// 笔记是新增功能，没有历史数据；将来口径若再变，靠它识别旧记录。</summary>
        public const int CurrentVersion = 1;

        /// <summary>写入时的坐标口径版本（见 <see cref="CurrentVersion"/>）。</summary>
        public int Version { get; set; }
        public int ChapterIndex { get; set; }
        /// <summary>批注起点在章节正文（全部段落文字依次拼接）中的字符偏移。</summary>
        public int Start { get; set; }
        public int Length { get; set; }
        /// <summary>被批注的原文（只存有限长度，用于校验与兜底定位）。</summary>
        private string _text = "";
        public string Text { get => _text; set => _text = value ?? ""; }
        /// <summary>读者写的笔记正文。</summary>
        private string _body = "";
        public string Body { get => _body; set => _body = value ?? ""; }
        public DateTime CreatedAt { get; set; } = DateTime.Now;
        public DateTime UpdatedAt { get; set; } = DateTime.Now;
    }

    /// <summary>书库中的一本书</summary>
    public class LibraryBook : INotifyPropertyChanged
    {
        /// <summary>某页的页首正文索引。</summary>
        public class ChapterPageAnchor
        {
            public int Chapter { get; set; }
            public int Page { get; set; }
            public string Text { get; set; } = "";
        }

        /// <summary>某章最后停留页的正文锚点（页码 + 页首正文片段）。</summary>
        public class ChapterEndAnchor
        {
            public int Chapter { get; set; }
            public int Page { get; set; }
            public string Text { get; set; } = "";
        }
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        // System.Text.Json 遇到 "Title": null 会直接调 setter 覆盖初始化器，
        // 之后书架搜索的 Contains 会抛 NRE；与 Bookmarks 一样在 setter 里兜底。
        private string _title = "未命名";
        public string Title { get => _title; set => _title = value ?? "未命名"; }
        private string _author = "";
        public string Author { get => _author; set => _author = value ?? ""; }
        /// <summary>epub / txt</summary>
        public string Format { get; set; } = "epub";
        /// <summary>应用本地存储中的书文件路径</summary>
        public string FilePath { get; set; } = "";
        /// <summary>导入来源文件的原始完整路径（系统“打开方式”激活时用于去重；
        /// 通过应用内选择器导入的旧数据可能为空）</summary>
        public string SourcePath { get; set; } = "";
        /// <summary>书籍文件内容的 SHA256（小写十六进制）：同内容文件即使被复制/改名
        /// （如从备份文件夹重新导入）也能识别为同一本书；旧数据可能为空</summary>
        public string ContentHash { get; set; } = "";
        /// <summary>封面图片路径（可能为空）。目录迁移 / 启动路径修复会改写它，
        /// 需发通知让书架卡片的 OneWay 绑定刷新图片，否则复用缓存容器时封面停在旧路径。</summary>
        private string _coverPath = "";
        public string CoverPath
        {
            get => _coverPath;
            set
            {
                var v = value ?? "";
                if (_coverPath == v) return;
                _coverPath = v;
                OnPropertyChanged();
                // 文字封面只在「TXT 且没有图片封面」时显示：路径一旦补上，
                // 书架上缓存的卡片容器也要立刻切回图片封面。
                OnPropertyChanged(nameof(ShowTxtCover));
            }
        }

        /// <summary>TXT 文件没有可提取的内嵌封面，书架改用按书名生成的文字封面兜底。
        /// 仅限 txt：EPUB 没有内嵌封面时保持原来的空白卡片，不生成文字封面。
        /// 纯 UI 状态，不写盘。</summary>
        [JsonIgnore]
        public bool ShowTxtCover => Format == "txt" && string.IsNullOrEmpty(CoverPath);

        /// <summary>导入时元数据解析失败的说明（空 = 正常）。
        /// 书名退回文件名、作者与封面缺失时把原因记在这里，由导入界面明确提示用户：
        /// 只在日志里留一行的话，用户只看到一本「书名是文件名、封面空白」的书，
        /// 永远不知道是这本书本身损坏，还是软件的问题。
        /// 仅本次会话有效（不写盘）：提示只在导入当下有意义，避免每次打开都弹窗。</summary>
        [JsonIgnore]
        public string MetadataWarning { get; set; } = "";
        public DateTime AddedAt { get; set; } = DateTime.Now;
        public DateTime LastReadAt { get; set; } = DateTime.MinValue;

        private int _lastChapterIndex;
        public int LastChapterIndex
        {
            get => _lastChapterIndex;
            // 值未变化时不发通知：翻页会高频调用 SaveProgress，而同章内章节号不变，
            // 无谓的 PropertyChanged 会驱动书架卡片（缓存页仍在树里）重算文本布局
            set
            {
                if (_lastChapterIndex == value) return;
                _lastChapterIndex = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProgressText));
            }
        }

        private int _lastPageIndex;
        public int LastPageIndex
        {
            get => _lastPageIndex;
            // 与 LastChapterIndex 一致：值未变时不发通知。翻页会高频写这个字段，
            // 而缓存中的书架页仍在可视树里，无谓的通知会驱动所有可见卡片重算绑定。
            set
            {
                if (_lastPageIndex == value) return;
                _lastPageIndex = value;
                OnPropertyChanged();
            }
        }

        /// <summary>滚动阅读模式下保存的章内滚动进度比例（0~1）；
        /// 分页模式保存的是 LastPageIndex，两者互不影响。</summary>
        private double _lastScrollFraction;
        public double LastScrollFraction
        {
            get => _lastScrollFraction;
            set => _lastScrollFraction = double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;
        }

        /// <summary>上次阅读模式："page" 或 "scroll"。空字符串表示旧版本数据
        ///（旧版滚动模式会同时写 LastScrollFraction 与量化后的 LastPageIndex），
        /// 打开时用于避免把滚动比例当成页码、或把页码当成滚动比例还原。</summary>
        public string LastReadMode { get; set; } = "";

        /// <summary>上次阅读页起始处的正文片段（已去掉空白）。重新打开书籍时用它
        /// 在章节正文里直接定位当前页，从该处开始排版——不必再从章首排到目标页。
        /// 空字符串表示没有可用锚点，退回按页码顺序排版。</summary>
        public string LastPageTextAnchor { get; set; } = "";

        /// <summary>记录锚点时的排版键：只有窗口尺寸/字号等几何完全一致、
        /// 正文分页位置才可复用；不一致时忽略锚点按正常流程排版。</summary>
        public string LastPageLayoutKey { get; set; } = "";

        /// <summary>锚点对应的页码。页码变了（继续往后读）但锚点未及时更新时，
        /// 绝不能用旧锚点冒充新页——不一致就退回按页顺序排版。</summary>
        public int LastPageAnchorPage { get; set; } = -1;

        /// <summary>本章已读页的正文检查点（页码 → 页首正文片段）：往回翻时只要目标页
        /// 有检查点，就能直接排到那一页，不必从章首重排。只保存当前章节。
        /// 属于可重建的加速缓存：不写 library.json，改存每书目录下的
        /// reading-anchors.json（见 LibraryService.LoadReadingAnchors）。</summary>
        private Dictionary<int, string> _lastPageAnchors = new();
        [JsonIgnore]
        public Dictionary<int, string> LastPageAnchors
        {
            get => _lastPageAnchors;
            set => _lastPageAnchors = value ?? new();
        }

        /// <summary><see cref="LastPageAnchors"/> 所属章节（-1=无）。</summary>
        [JsonIgnore]
        public int LastPageAnchorsChapter { get; set; } = -1;

        /// <summary><see cref="LastPageAnchors"/> 记录时的排版键：几何变化后检查点作废。</summary>
        [JsonIgnore]
        public string LastPageAnchorsLayoutKey { get; set; } = "";

        /// <summary>各章“最后停留页”的正文锚点：往回进入上一章时可直接排到那一页，
        /// 不必把整章排完才知道末页。只保存当前排版几何下的记录。
        /// 与 <see cref="LastPageAnchors"/> 一样存 sidecar，不进 library.json。</summary>
        private List<ChapterEndAnchor> _chapterEndAnchors = new();
        [JsonIgnore]
        public List<ChapterEndAnchor> ChapterEndAnchors
        {
            get => _chapterEndAnchors;
            set => _chapterEndAnchors = value ?? new();
        }

        /// <summary><see cref="ChapterEndAnchors"/> 对应的排版键。</summary>
        [JsonIgnore]
        public string ChapterEndAnchorsLayoutKey { get; set; } = "";

        /// <summary>全书按页正文索引（章 + 页码 + 页首正文）：排版产出的每一页都记录，
        /// 任意页可随机直达，往前往后翻都走索引。按排版几何区分。
        /// 数据量最大（上限 3000 条），同样只存 sidecar。</summary>
        private List<ChapterPageAnchor> _chapterPageAnchors = new();
        [JsonIgnore]
        public List<ChapterPageAnchor> ChapterPageAnchors
        {
            get => _chapterPageAnchors;
            set => _chapterPageAnchors = value ?? new();
        }

        /// <summary><see cref="ChapterPageAnchors"/> 对应的排版键。</summary>
        [JsonIgnore]
        public string ChapterPageAnchorsLayoutKey { get; set; } = "";

        private double _progressPercent;
        public double ProgressPercent
        {
            get => _progressPercent;
            // 界面显示保留 0 位小数（"已读 xx%"）：整数位没变时不发通知，
            // 但值本身必须写入字段，否则书架进度会一直停在旧的整数百分比；
            // 非有限值会让 System.Text.Json 抛异常，整库元数据写盘失败。
            set
            {
                if (!double.IsFinite(value)) value = 0;
                value = Math.Clamp(value, 0, 100);
                var old = _progressPercent;
                _progressPercent = value;
                if (Math.Round(old) == Math.Round(value)) return;
                OnPropertyChanged();
                OnPropertyChanged(nameof(ProgressText));
            }
        }

        private List<Bookmark> _bookmarks = new();
        /// <summary>集合永不返回 null：System.Text.Json 遇到 "Bookmarks": null 时
        /// 会直接调用 setter，自动属性的初始化器挡不住它。</summary>
        public List<Bookmark> Bookmarks
        {
            get => _bookmarks;
            set => _bookmarks = value ?? new();
        }

        private List<TextMark> _marks = new();
        /// <summary>正文标记（选中文字后「标记」）：与书签一样随 library.json 持久化。
        /// 集合永不返回 null，理由同 <see cref="Bookmarks"/>。</summary>
        public List<TextMark> Marks
        {
            get => _marks;
            set => _marks = value ?? new();
        }

        private List<TextNote> _notes = new();
        /// <summary>正文笔记（选中文字后「笔记」）：与标记一样随 library.json 持久化。
        /// 集合永不返回 null，理由同 <see cref="Bookmarks"/>。</summary>
        public List<TextNote> Notes
        {
            get => _notes;
            set => _notes = value ?? new();
        }

        // 说明：图片尺寸表（zip 内路径 → 宽高）原先放在这里、随 library.json 落库。
        // 那是整库共用的元数据文件，每次翻页的防抖保存都要把它持有的所有书的
        // 尺寸表全量序列化 + 原子替换（大书库可达数 MB），既常驻内存又拖慢保存。
        // 现已改为每本书目录下的独立 sizes.json，只在该书打开/预分页时读写
        // （见 LibraryService.LoadImageSizesSync / SaveImageSizesInBackground）。

        public string ProgressText => ProgressPercent <= 0.5 ? "未读" : $"已读 {ProgressPercent:F0}%";

        /// <summary>
        /// 生成供后台序列化使用的独立快照：写盘在线程池进行，若直接序列化本对象，
        /// UI 线程同时翻页或增删书签会让枚举抛 InvalidOperationException（进度静默丢失），
        /// 或写出撕裂的中间值。只复制持久化字段，不携带 PropertyChanged 订阅。
        /// </summary>
        public LibraryBook CreateSnapshot() => new()
        {
            Id = Id,
            Title = Title,
            Author = Author,
            Format = Format,
            FilePath = FilePath,
            SourcePath = SourcePath,
            ContentHash = ContentHash,
            CoverPath = CoverPath,
            AddedAt = AddedAt,
            LastReadAt = LastReadAt,
            LastChapterIndex = LastChapterIndex,
            LastPageIndex = LastPageIndex,
            LastScrollFraction = LastScrollFraction,
            LastReadMode = LastReadMode,
            LastPageTextAnchor = LastPageTextAnchor,
            LastPageLayoutKey = LastPageLayoutKey,
            LastPageAnchorPage = LastPageAnchorPage,
            // 三个阅读锚点集合不进 library.json（带 [JsonIgnore]），
            // 由 LibraryService 单独写入每书目录下的 reading-anchors.json，
            // 因此快照不再深拷贝它们（长会话下这是每本书几 MB 的无谓复制）。
            ProgressPercent = ProgressPercent,
            Bookmarks = Bookmarks.Select(b => new Bookmark
            {
                ChapterIndex = b.ChapterIndex,
                PageIndex = b.PageIndex,
                Mode = b.Mode,
                Fraction = b.Fraction,
                ChapterTitle = b.ChapterTitle,
                Excerpt = b.Excerpt,
                CreatedAt = b.CreatedAt
            }).ToList(),
            Marks = Marks.Select(m => new TextMark
            {
                Version = m.Version,
                ChapterIndex = m.ChapterIndex,
                Start = m.Start,
                Length = m.Length,
                Text = m.Text,
                CreatedAt = m.CreatedAt
            }).ToList(),
            Notes = Notes.Select(n => new TextNote
            {
                Version = n.Version,
                ChapterIndex = n.ChapterIndex,
                Start = n.Start,
                Length = n.Length,
                Text = n.Text,
                Body = n.Body,
                CreatedAt = n.CreatedAt,
                UpdatedAt = n.UpdatedAt
            }).ToList()
        };

        /// <summary>书架多选态的瞬时选中标记：纯 UI 状态，不写盘、不进快照。
        /// 放在数据项上而不是容器上——GridView 的容器会被虚拟化回收复用，
        /// 直接改容器属性时「离开书库再回来」会残留旧视觉（容器没被重建、
        /// ContainerContentChanging 也不会重跑）；绑定到数据项后，
        /// 容器怎么复用都由 x:Bind 重新求值，值永远正确。</summary>
        [JsonIgnore]
        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                OnPropertyChanged();
            }
        }
        private bool _isSelected;

        public event PropertyChangedEventHandler? PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string? name = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
