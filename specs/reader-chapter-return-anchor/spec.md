# 修复：返回上一章后排版漂移、章末多一页、落位变成倒数第二页

## 1. 现象

在阅读器中从第 N 章末页翻到第 N+1 章，再从第 N+1 章首页往回翻到第 N 章时：

- 第 N 章原来的末页内容发生变化（页首重复上一页末尾的一段文字）；
- 有时第 N 章总页数增加 1 页；
- 返回后停在第 N 章倒数第二页，而不是离开时的末页。

TXT / EPUB 均可能出现（只要该章末页的页首落在某个段落的中间）。

## 2. 根因（代码 + 运行日志已确认）

### 2.1 离开上一章时保存了什么

离开第 N 章进入第 N+1 章时，[ReaderPage.xaml.cs](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L3044-L3051) 记录：

```
_chapterEndAnchors[N] = (_currentPage, _book.LastPageTextAnchor)
```

`LastPageTextAnchor` 来自 [CapturePageStartSnippet](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L4694-L4731)：
取该页第一栏页首 64 个文本位置，去掉空白后保留前 24 个字符。

因此它是一个**纯文本片段**，记录的是“这一页从哪个字符开始”，但**不记录这个字符在段落内的偏移**。

### 2.2 返回上一章时怎样恢复

`PrevPageCore`（[L6879-L6884](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L6879-L6884)）与
`GoToPreviousChapterAsync`（[L7121-L7127](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L7121-L7127)）
都把这个片段作为排版锚点，调用 `PaginateAsync(prev, last.Page)`。

`PaginateAsync` 内：

1. 把它当成“续排锚点”（[L3185-L3193](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L3185-L3193)、[L3221-L3226](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L3221-L3226)）；
2. 用 `FindAnchorInBlocks` 在正文里找到这个文本片段所在的**段落及段内字符位置**（[L3244-L3279](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L3244-L3279)）；
3. 调用 `TrimBlocksToAnchor` 裁掉锚点之前的内容（[L3274](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L3274)）。

### 2.3 问题所在：裁块不裁段

[TrimBlocksToAnchor](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L4840-L4871) 的现有逻辑（注释也写明了）：

```
// 不从段落中间切开：直接保留命中原段落、从段首开始排版。
// 切开重建会让页首段落的字体/行高/强调与书内不一致；
// 段首开始最多重复上一页末尾的一小段文字，不会丢内容、不改样式。
int keepStart = bi;
...
blocks.RemoveRange(0, keepStart);
```

也就是说：

- 只删除锚点段落**之前**的整段；
- 锚点段落**整段保留**，排版从**段首**开始，而不是从页首那个字符开始；
- 若页首落在段落中间，恢复出来的第一页就会重新排版该段落的前半截（这段文字原本已经显示在上一页）；
- 这半截文字占掉新页顶部的行数，整页内容下移；当末页本来就接近排满时，章末内容溢出到新的一页。

### 2.4 为什么落位是“倒数第二页”

恢复排版时，占位页数量取 `resumeBasePage`（此处等于旧末页页码），真实内容从**旧末页页码**开始排
（[L3292-L3303](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L3292-L3303)）。
落位页码仍是 `targetPage`（[L3556](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L3556)），
但续排后章末可能多出 1 页，于是旧末页页码现在对应倒数第二页。

同时 [L3307-L3311](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L3307-L3311)
会删掉该页及之后的旧页首索引，再由后台按新排版重新补录 —— 排版漂移与页数变化被当成新事实写回索引。

### 2.5 为什么“有时候”才出现

只有页首落在**段落中间**（`hit.CharIndex > 0`）时才会重复文字。
页首正好是段首（`hit.CharIndex == 0`）时，整段保留等于精确起点，排版不变。

真实运行日志已经证实这种命中确实发生：

```
[19:57:06.973] resume anchor hit ch=6 page=6 block=0 char=95 | parse 96ms
[19:58:18.248] resume anchor hit ch=9 page=1 block=15 char=62 | parse 5ms
[19:54:34.463] resume anchor hit ch=6 page=2 block=0 char=0  | parse 9ms
```

`char=95`、`char=62` 是段内命中（会产生漂移）；`char=0` 是段首命中（不会漂移）。

### 2.6 TXT 的额外约束

TXT 每个正文段落都设置了 `TextIndent = FontSize * 2`
（[TxtBookSource.cs](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Services/TxtBookSource.cs#L331-L340)）。
因此修复不能采用“新建一个段落从锚点处切开”的做法，否则续排页首行会多出 2 字符缩进。
必须保留原 `Paragraph` 对象，只删掉它前面的行内内容，并把 `TextIndent` 置 0。

## 3. 修复方案（最小改动）

只修改 [ReaderPage.xaml.cs](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs) 中的 `TrimBlocksToAnchor`，并新增一个私有静态辅助方法。

### 3.1 `TrimBlocksToAnchor` 分支

- **`hit.CharIndex == 0`**：完全保持现有行为（含“保留紧邻锚点的最多 6 个纯图片段”）。
- **`hit.CharIndex > 0`**：
  1. `keepStart = hit.BlockIndex`，**不再保留**锚点前的纯图片段（这些图片属于更早的页，保留会造成重复）；
  2. 删除 `0..keepStart-1` 的块，并按现有逻辑收集这些块里的锚点名；
  3. 对锚点段落调用 `TrimParagraphPrefix(p, hit.CharIndex, markerNames, removedAnchorIds)`，精确删掉前 `hit.CharIndex` 个字符；
  4. 设置 `p.TextIndent = 0`；设置 `p.Margin = new Thickness(p.Margin.Left, 0, p.Margin.Right, p.Margin.Bottom)`（段前距属于原段落在上一页的起点，续排页首不应再占一次）；
  5. 其余段落属性（FontSize / LineHeight / TextAlignment / Inline 内格式）全部保持不变。

### 3.2 新增 `TrimParagraphPrefix`

```csharp
/// <summary>从段落开头精确删除 count 个字符（Run 文本、LineBreak、InlineUIContainer 各按
/// AppendParagraphChars 的计数规则计 1 个字符），保留段落对象与剩余行内格式；
/// 被删除的锚点标记元素名收集到 removedAnchorIds。</summary>
private static int TrimParagraphPrefix(IList<Inline> inlines, int count,
    Dictionary<FrameworkElement, string>? markerNames, List<string> removedAnchorIds)
{
    int i = 0;
    while (i < inlines.Count && count > 0)
    {
        switch (inlines[i])
        {
            case Run run:
                var text = run.Text ?? "";
                if (text.Length <= count) { count -= text.Length; inlines.RemoveAt(i); }
                else { run.Text = text.Substring(count); count = 0; }
                break;
            case LineBreak:
                count--; inlines.RemoveAt(i);
                break;
            case InlineUIContainer container:
                if (markerNames != null && container.Child is FrameworkElement fe &&
                    markerNames.TryGetValue(fe, out var name))
                    removedAnchorIds.Add(name);
                count--; inlines.RemoveAt(i);
                break;
            case Span span:
                count = TrimParagraphPrefix(span.Inlines, count, markerNames, removedAnchorIds);
                if (span.Inlines.Count == 0) inlines.RemoveAt(i);
                break;
            default:
                // 未知内联类型：按 1 字符保守处理，避免死循环
                count--; i++;
                break;
        }
    }
    return count;
}
```

说明：

- `Run.Text` 与 `AppendParagraphChars` 一样按 UTF-16 字符逐字计数，索引口径一致；
- `Span` 覆盖 `Hyperlink` / `Bold` / `Italic` / `Underline` 等所有子类；
- 被删除的锚点标记（InlineUIContainer + Border）仍会进入 `removedAnchorIds`，
  由调用方的 `_anchorPageBeforeStart` 逻辑登记为“排在起点之前”（[L3356-L3381](file:///<仓库根目录>/只是阅读/只是阅读/只是阅读/Views/ReaderPage.xaml.cs#L3356-L3381)）。

### 3.3 不改动的部分

- 锚点采集（`CapturePageStartSnippet` / `NormalizeAnchorText`）不变；
- `_chapterEndAnchors` / `_pageAnchors` / 占位页 / 落位页码逻辑不变；
- 无锚点（页首是图片等）时仍走原来的整章排版；
- 不新增持久化字段，不改变 library.json 结构。

## 4. 预期结果

- 返回上一章末页时，页首就是离开时看到的第一个字符，不再重复上一页的文字；
- 该章总页数与离开前一致，`targetPage` 仍是末页；
- 段首命中（`char=0`）的章节行为与现在完全一致；
- 页首为图片的页（锚点采集为空）仍按原有慢路径恢复，不会缺图。

## 5. 验证步骤

1. 构建：
   `dotnet build "<仓库根目录>/只是阅读/只是阅读\只是阅读.csproj" -c Release -p:Platform=x64 -p:OutDir=<临时目录>`
   要求 0 错误。
2. 静态核对：
   - `hit.CharIndex > 0` 时不再保留锚点前纯图片段，且 `TextIndent` 置 0；
   - `hit.CharIndex == 0` 的代码路径与修改前逐行等价。
3. 运行复现（用户手动，TXT 书即可）：
   - 找到章末页页首位于段中的章节（现有 trace 已证明 ch=6 page=6、ch=9 page=1 属于此类）；
   - 记下末页页码与页首第一行；
   - 翻到下一章，再往回翻；
   - 预期：页首第一行与离开时一致，页码仍是末页，总页数不变。
4. 日志核对：
   - `resume anchor hit ... char=N`（N>0）之后，`PaginateAsync layout finished, pages=M`
     应与离开前同一章的 M 相同；不再出现 +1。
5. 回归：
   - 页首为段首（char=0）的章节往返正常；
   - 页首为图片的页往返正常（无锚点，走整章排版）；
   - 字号 / 边距修改后的位置保持（同样走 `_pendingLayoutAnchor`）不退化。

## 6. 待确认

- 是否同意采用“按字符精确裁掉锚点段落前缀、保留段落对象与行内样式、仅清空 TextIndent 与段前距”的方案？
- 是否允许修改 `Views/ReaderPage.xaml.cs`（`TrimBlocksToAnchor` + 新增一个私有静态方法）？
