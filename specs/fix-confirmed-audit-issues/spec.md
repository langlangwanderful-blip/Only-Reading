# 修复：审查确认的问题（逐条复核 + 修复）

## 1. 目标与原则

- 对上一轮只读审查中「确认」的问题逐条复核并修复。
- 实事求是：每条结论必须有当前代码为依据；执行时先读文件再改，不凭记忆改。
- 不改变现有功能语义；锚点/索引类数据属于可重建缓存，丢失只影响跳转加速，不影响阅读位置。
- 最终输出中文逐条修复表：已修复（文件:行号）/ 部分修复 / 未修复（诚实原因）。

工程：`<仓库根目录>\只是阅读\只是阅读`（WinUI3，无 git）。
构建验证：`dotnet build "<仓库根目录>\只是阅读\只是阅读\只是阅读.csproj"`（若不支持则如实报告环境限制）。
修改前把待改文件备份到 `%TEMP%\yuedu-fix-backup\`（工作区外），便于回滚。

## 2. 逐条复核结论与处理

图例：✅ 本轮已复读代码确认；🔎 上轮结论，执行前必须复读确认后再改。

| # | 位置 | 状态 | 处理 |
|---|------|------|------|
| 1 | LibraryPage.xaml.cs:1593-1607 静态 `_startupPreload` 强引用 12 张封面 | ✅ | 已修复方案：任务完成即释放 |
| 2 | ReaderPage `_anchorsByChapter` 会话内无界增长；SyncAll 先全量物化再截断 | ✅ | 已修复方案：按章裁剪 + 直接截断构建 |
| 3 | 三个锚点集合写入 library.json；CreateSnapshot UI 线程深拷贝 | ✅ | 已修复方案：移入每书 sidecar |
| 4 | 所有已生成页常驻可视树 | ✅ | 不修复（架构前提，见 §4） |
| 5 | FlowHeightCache 满 4096 整体 Clear | ✅ | 已修复方案：部分淘汰 |
| 6 | MeasureFlowHeight 清 Margin 后无 finally 恢复 | ✅ | 已修复方案：try/finally |
| 7 | TryDeleteOldData 可能删用户同名目录 | ✅ | 已修复方案：内容归属白名单 |
| 8 | 迁移成功后后台删旧根与切回竞态 | ✅ | 已修复方案：清理任务持迁移锁并复查根目录 |
| 9 | CopyTree 非关键失败不计 failed；legacy 升级可能删源 | ✅ | 已修复方案：失败始终计数 |
| 10 | PaginationIndexService 只写不读，仍耗磁盘 | 🔎 | 停止写入/播种；保留旧缓存清理 |
| 11 | SchedulePaginationIndexFill 名不副实 | 🔎 | 与 #21 合并为「按需刷新目录页码」 |
| 12 | 首次打开目录显示“正在计算页码…” | 🔎 | 条件性修复（见 §3.12） |
| 13 | RefreshTocHoverAfterChange 遇未实现容器即 break | 🔎 | 跳过空容器继续扫描（有上限） |
| 14 | 收起动画期间连点丢失最后一次意图 | 🔎 | 代次 + 目标态，最终状态等于最后意图 |
| 15 | 同章重排异常后 _pages 空但旧页仍在树 | ✅ | 补同章失败恢复 + 重试一次 |
| 16 | 尺寸稳定循环要求 w≥400 && h≥500 | ✅ | 改为 w>0 && h>0 |
| 17 | ExtendAsync 2000 栏上限静默截断 | ✅ | 上限提高到 8000（部分修复） |
| 18 | @media 分支含 '(' 就无条件展开 | 🔎 | 不支持的媒体条件整块跳过 |
| 19 | 单行超长 TXT 生成单个巨型 Paragraph | 🔎 | 超长行按句读/空白拆分 |
| 20 | 子代选择器 '>' 被当后代选择器 | 🔎 | 解析器可低风险扩展则修，否则如实未修复 |
| 21 | 每章末无条件全量 RefreshTocPageNumbers | 🔎 | 目录未打开时置脏，打开时刷新 |
| 22 | FontFamilyCache 锁外 Add；ImageSizesGates/RemovedBookIds 不清理；Prefetch 取消当失败 | 🔎 | 逐项修复 |

## 3. 详细修复方案

### 3.1 首屏封面强引用（#1）

`Views/LibraryPage.xaml.cs`

- 字段改为 `private static Task? _startupPreload;`，注释说明「只保留在途任务，完成后清除，避免结果列表里的 12 张 ImageSource 被静态字段永久钉住」。
- 新增 `StartStartupPreload`：`var task = PreloadAsync(...); _startupPreload = task;`，用 `ContinueWith(..., ExecuteSynchronously)` + `Interlocked.CompareExchange(ref _startupPreload, null, t)` 在完成后清空。
- `BeginStartupPreload` / `GetStartupPreload` 均改走该方法；`GetStartupPreload` 返回 `Task`（唯一调用点 LibraryPage:375 以 `_ =` 丢弃返回值，无需改调用方）。
- 不改 `PreloadAsync`：位图在返回前已同步写入弱引用缓存，卡片绑定可命中。

验证：`grep -n "GetStartupPreload|BeginStartupPreload"` 仅 App.xaml.cs:504/541 与 LibraryPage:375；编译通过。

### 3.2 会话锚点表无界（#2）

`Views/ReaderPage.xaml.cs`

- 常量：`MaxChapterAnchorMaps = 32`（会话内保留的章数）、`MaxBookChapterPageAnchors = 3000`。
- 新增 `PruneChapterAnchorCache()`：当 `_anchorsByChapter.Count > 32` 时，按 `|chapter - _chapterIndex|` 从远到近移除多余项（当前章距离 0，必保留）。
- `SyncAllChapterAnchorsToBook()`：
  1. 写入当前章映射后先 `PruneChapterAnchorCache()`；
  2. 按章节距当前章由近到远遍历，边加边计数，达到 3000 即停；不再先构造全量 List 再 `OrderBy().Take()`。
- `TryGetChapterLastPageAnchor` 保持不变：被裁剪的章回退为正常排版，功能不变，只是失去一个加速缓存。

验证：grep `_anchorsByChapter` 全部读写点；编译；长会话（翻 100 章）时字典条目 ≤ 32 章。

### 3.3 锚点移出 library.json（#3）

文件：`Models/LibraryBook.cs`、`Services/LibraryService.cs`、`Views/ReaderPage.xaml.cs`

1. `LibraryBook`
   - `LastPageAnchors`、`ChapterEndAnchors`、`ChapterPageAnchors` 三个属性加 `[JsonIgnore]`。
   - `CreateSnapshot()` 不再复制这三个集合（快照只服务 library.json）。
2. `LibraryService`
   - 新增 sidecar：`<LibraryRoot>/<BookId>/reading-anchors.json`。
   - 新增 DTO `ReadingAnchorsPayload`（含 6 个持久字段：三个集合 + 各自的 Chapter/LayoutKey）。
   - `public static void LoadReadingAnchors(LibraryBook book)`：每个 Id 每会话只读一次（HashSet + 锁）；Id 非法或文件不存在直接返回；反序列化后写回 `book` 对应字段；异常只 Trace。
   - `public static void RequestSaveReadingAnchors(LibraryBook book)`：登记脏书 + 2s 防抖，在线程池以「临时文件 + 原子替换」写入；仅当该书已 Load 过（避免未加载状态覆盖磁盘）。目录不存在时直接跳过（书已删除）。
   - `public static void SaveReadingAnchorsNow(LibraryBook book)`：离页时同步写一次（文件小，几十 KB）。`FlushBeforeExit()` 内同步写掉所有脏书。
   - 写入失败只 Trace，不影响 library.json 保存。
3. `ReaderPage.xaml.cs`
   - `_book = ...`（:673）之后调用 `LibraryService.LoadReadingAnchors(_book)`。
   - `SyncAllChapterAnchorsToBook()`、`SyncChapterEndAnchorsToBook()` 末尾调用 `RequestSaveReadingAnchors(_book)`。
   - `OnNavigatedFrom` 在 `SaveCommittedProgress()` 之后调用 `SaveReadingAnchorsNow(_book)`。
- 兼容：旧 library.json 中的锚点字段会被忽略；首次保存后文件自然瘦身。锚点是可重建缓存，丢一次只影响跨会话“任意页直达”的加速。
- 删除书籍时 book 目录整体删除，sidecar 随之删除；备份功能不复制 sidecar（缓存，可重建）。

验证：grep 三个属性只被 ReaderPage 读写；打开书 → 翻章 → 退出 → 再打开，reading-anchors.json 生成且 library.json 不再含锚点数组；删书无残留。

### 3.5 段落高度缓存不整体清空（#5）

`FlowHeightCacheMax` 4096 → 8192；满时从字典中移除约 1/4 条目（`Take` 任意键，注释如实写“任意淘汰，不保证 LRU”），不再 `Clear()`，避免长章反复重排时整表失效。

### 3.6 MeasureFlowHeight 异常恢复（#6）

把 `blockProbe.Blocks.Clear()` 与 `Paragraph.Margin` 恢复放进 `finally`；`blockProbe` 用 `?.` 防御创建失败。异常路径不再把段落留在探针里、也不再残留“上下 Margin=0”。

### 3.7 旧数据清理只删应用自有内容（#7）

`Services/StorageService.cs`

- 不再直接 `DeleteTree(oldRoot/Library|PaginationCache|logs)`；改为 `DeleteOwnedEntries(dir, isOwned)`：
  - 逐项检查顶层目录/文件；属于应用自有命名的删除，不属于的保留；
  - 删除后目录为空则删目录；有不属于应用的条目时保留目录本身并 Trace。
- 归属白名单（执行前用 grep 核实实际写入名后定稿）：
  - `Library`：`library.json*` 文件、32 位十六进制书目录（`IsSafeBookId`）；
  - `PaginationCache`：32 位十六进制书目录或 `<id>.json` 文件（以 PaginationIndexService 实际文件名为准）；
  - `logs`：`*.log` 文件。
- 返回语义：无可删内容或只剩非应用内容都视为“已处理”（true），不再无限重试；只有删除失败返回 false。

验证：构造 `<书籍目录>\Library\用户资料\a.txt` 场景，迁移后该文件保留；应用自有 library.json 被清掉。

### 3.8 后台清理旧根竞态（#8）

`finally` 内 `switched` 分支改为：

```csharp
_ = Task.Run(async () =>
{
    await MigrationGate.WaitAsync();
    try
    {
        // 用户已把数据目录切回旧根：绝不能删
        if (SamePath(NormalizeRoot(ReaderSettings.Current.DataDirectory), current)) return;
        if (!TryDeleteOldData(current, normalized, bookIds))
            AddPendingCleanupRoot(current);
    }
    catch (Exception ex) { App.Trace(...); }
    finally { MigrationGate.Release(); }
});
```

外层 `finally` 仍会先释放锁；后台任务随后取锁，与下一次迁移串行。`CleanupPendingRootsAsync` 已持锁，语义一致。

### 3.9 复制失败计数（#9）

`CopyTree`：扫描失败与单文件复制失败都无条件 `failed++`（不再仅 `critical`）；`copied` 仍只统计关键文件（保持 `CopiedFiles` 现有含义）。这样 `CopyAllData` 的 `skipped` 为真实跳过数，`UpgradeLegacyCustomLayoutAsync` 的 `failed == 0` 才真正代表“全部复制成功”，复制失败时保留源目录。

### 3.10 PaginationIndexService（#10）

执行前 `grep -n "PaginationIndexService\."` 全仓引用。确认只写不读后：

- 删除 ReaderPage 中的 `SeedPaginationIndexFromMemory` 调用（:8086-8104）、离页 `FlushInBackground()`（:995）、启动 `Sweep` 调用、`RememberReaderLayout` 写入（:3180）。
- 保留 `BeginRootChange/EndRootChange`（迁移冻结语义，即使无写入也无害）。
- 服务降级为「旧 PaginationCache 清理器」：保留 Sweep 供迁移/启动清理旧缓存文件；不再产生新文件。
- 若发现仍有读取方（例如 TocEstimateService 复用），则只删除 Seed（把估算页当实测写入是错误数据），其余写入保留并在报告中如实说明。

### 3.11 / 3.21 目录页码刷新（#11、#21）

- 删除 `SchedulePaginationIndexFill`（名不副实），章末改为 `MarkTocPageNumbersDirty()`：仅置脏标志，不遍历目录。
- `RefreshTocPageNumbers` 只在目录面板可见时执行；面板打开时若脏则刷新一次。
- 与 #21 同一处实现，避免重复。

### 3.12 目录页码首次打开不等待估算（#12）

执行前读 `TocEstimateService` 与目录打开路径（ReaderPage:7940-8000）：

- 若估算表可独立序列化：新增 `<BookDir>/toc-estimate.json` 缓存，导入完成后的后台任务与打开书籍时后台构建，目录打开时同步读缓存；缓存缺失且未算完时，不再显示“正在计算页码…”占位，先用已有估算（或按章节文本长度比例）立即显示页码，后台算完后刷新。
- 若估算依赖运行期对象、无法低成本缓存：如实标注「部分修复（仅提前启动/去掉阻塞占位）」，并说明收益边界。

### 3.13 目录悬浮态恢复（#13）

`RefreshTocHoverAfterChange`：把「遇未实现容器 break」改为按下标循环 `ContainerFromIndex(i)`，跳过 null 继续，最多扫描 60 行；找到目标行才更新悬浮态。

### 3.14 收起动画连点（#14）

- 增加动画代次 `_tocCollapseAnimSeq` 与目标态 `_tocCollapseTarget`。
- 每次点击先更新目标态；`Completed` 回调只处理代次最新的一次，若当前视觉与目标态不一致则按目标态再播一次（或以 `Stop()` 后反向/直达目标态收尾）。
- 验收：快速点三次（收→展→收）后最终必须收起。

### 3.15 同章重排失败恢复（#15）

`PaginateAsync` 的通用 catch（:3915）在保留跨章回滚之外，补同章路径：

- 若 `_pages.Count == 0`：`PageStage.Children.Clear()`，复位 `_attachedPageStart/_attachedPageEnd/_attachedPageCount`；
- 用 `_paginateFailureRetried` 标志重试一次 `PaginateAsync(chapterBeforeLayout, Math.Max(0, pageBeforeLayout), null, preserveFraction)`；成功后清标志，避免异常章节无限重排。
- 跨章分支维持现有逻辑并同样清理可视树。

### 3.16 尺寸稳定循环（#16）

`w >= 400 && h >= 500` → `w > 0 && h > 0`。保持 40 轮上限作为兜底；小窗口下第二帧即可稳定退出。

### 3.17 栏数上限（#17）

`guard++ < 2000` → `guard++ < 8000`；注释与 Trace 同步改为 8000。**部分修复**：约 300 万字符以上的单章仍会触顶，报告中如实说明。

### 3.18 @media 处理（#18）

执行前读 `EpubCss.cs:355-392`。改为：

- 解析 `@media` 条件；
- 可判定条件（如 `prefers-color-scheme` 结合当前主题、可映射的 `min/max-width`）按结果决定是否展开；
- 无法判定的条件整块跳过，不再“只要分支含 '(' 就全部展开”。
- 风险：部分依赖桌面浏览器媒体查询的书样式会变化（更接近 CSS 规范）；报告中说明。

### 3.19 超长单行 TXT（#19）

`TxtBookSource.cs:321-341`：单行长度超过阈值（2000 字符）时，在 `[1000, 2000]` 内寻找最后的空白/中文句读/标点切分；找不到则硬切在 2000。逐段生成 Paragraph，首段保留原缩进，后续段不重复缩进。验证：拼接所有段落文本 == 原文（除换行处理）。

### 3.20 子代选择器（#20）

读 `EpubCss.cs:149、648-667`：若选择器解析结构保留每个复合选择器的组合符，则在匹配阶段区分后代/子代（`>` 要求直接父级）；若解析阶段已丢弃该信息、改动会波及全部匹配路径，则**不修复**并在报告中如实说明原因，不做猜测性改动。

### 3.22 次要项

- `FontFamilyCache.cs:159`：`WrittenFontFiles.Add` 移入同一把锁。
- `LibraryService`：`ImageSizesGates` 在书删除/失败后移除；`RemovedBookIds` 超过上限（如 256）时清理最旧项；执行前确认字段名与生命周期。
- `EpubBookSource.PrefetchNeighborAsync`：`catch (OperationCanceledException) when (ct.IsCancellationRequested) { }` 放在通用 catch 之前，取消不再记为失败。

## 4. 明确不修复项

- **#4（全页常驻可视树）**：一章正文是 `RichTextBlock → RichTextBlockOverflow → …` 的溢出链，任一中栏离树都会断链、章末最后一栏拿不到文字（代码 :6382-6390 已注明）。“页面级懒加载”受此架构限制，只能做显隐与解码懒加载。改动需重写分页引擎，超出本轮修复范围。

## 5. 验证清单

1. 编译：`dotnet build` 通过（环境不支持则如实记录错误，不伪造）。
2. 静态：每个删除符号 grep 无残留调用；每个新方法有调用点。
3. 运行场景（能起应用时）：
   - 冷启动 → 首屏封面正常；返回书架内存可回收（任务字段已清空）。
   - 迁移数据目录 → 旧目录只删应用文件；立即切回旧目录不丢数据。
   - 阅读：翻章/改字号/改边距/回上一章/目录跳转/退出重开；reading-anchors.json 生成；library.json 体积不再随翻页增长。
   - 目录：快速连点组行收/展；滚动后悬浮态恢复；目录页码不再卡“正在计算”。
   - 小窗口（<400×500）打开书籍不卡 0.5s。
   - 单行超长 TXT 正常分页；EPUB @media 不再把深色规则套到浅色主题。
4. 每条问题在最终报告中给出：已修复（文件:行号）/ 部分修复 / 未修复 + 依据。

## 6. 需要批准的关键决策

1. **#3**：锚点改为每书 `reading-anchors.json`；旧 library.json 锚点不再回读（可重建缓存）。是否接受？
2. **#7**：旧目录清理改为“仅删应用自有命名条目”，混有用户文件的目录保留。是否接受？
3. **#17**：仅把 2000 栏上限提高到 8000（极端单章仍可能截断），是否接受？
4. **#18**：无法判定的 `@media` 整块跳过（部分书排版会变化，更符合 CSS 规范），是否接受？
5. **#20**：若选择器解析已丢失组合符信息、无法低风险修复，则按“未修复”如实报告。
