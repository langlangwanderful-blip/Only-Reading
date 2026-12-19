# 任务清单：修复审查确认问题

> 状态标记：`[ ]` 未开始，`[x]` 完成，`[!]` 部分修复，`[-]` 不修复（附原因）。
> 每个任务执行前必须先 Read 目标文件当前内容；改完 grep 引用 + 编译检查。
>
> **2026-12-11 说明**：本文件是上一轮修复的计划记录，其中的实现已并入代码
>（锚点 sidecar、FlowHeightLru、迁移锁、白名单清理等均可在现有代码中查到）。
> 复选框未随实现同步勾选，保留原计划文本作为过程记录。当前轮（标记/笔记留存、
> 备份元数据、解析器大小写、死代码等）的修复记录见文末「2026-12-11 复核轮」。

## 阶段 0：准备

- [ ] 0.1 备份待改文件到 `%TEMP%\yuedu-fix-backup\`（LibraryPage.xaml.cs、ReaderPage.xaml.cs、StorageService.cs、LibraryService.cs、LibraryBook.cs、EpubCss.cs、TxtBookSource.cs、FontFamilyCache.cs、PaginationIndexService.cs、TocEstimateService.cs、EpubBookSource.cs、App.xaml.cs）。
- [ ] 0.2 `grep` 确认 PaginationIndexService / 三个锚点属性 / ImageSizesGates / RemovedBookIds 的全部引用点，记入最终报告。

## 阶段 1：数据安全（#7 #8 #9）

- [ ] 1.1 StorageService：`DeleteTree` → `DeleteOwnedEntries(dir, isOwned)`；Library/PaginationCache/logs 使用白名单（先 grep 实际写入文件名）。
- [ ] 1.2 StorageService：`TryDeleteOldData` 改用白名单删除；混入用户内容时保留目录并 Trace。
- [ ] 1.3 StorageService：迁移成功后的后台清理持 `MigrationGate`，删除前复查 `DataRoot != 旧根`。
- [ ] 1.4 StorageService：`CopyTree` 扫描/复制失败始终 `failed++`；保留 `copied` 语义。
- [ ] 1.5 校验：legacy 升级路径复制失败不再删源；`skipped` 计数真实。

## 阶段 2：内存（#1 #2 #3）

- [ ] 2.1 LibraryPage：`_startupPreload` 改 `Task?` + 完成后清除；`GetStartupPreload` 返回 `Task`。
- [ ] 2.2 ReaderPage：#2 裁剪 `_anchorsByChapter`（32 章）+ SyncAll 边加边截断（3000）。
- [ ] 2.3 LibraryBook：三个锚点集合加 `[JsonIgnore]`；CreateSnapshot 去掉锚点深拷贝。
- [ ] 2.4 LibraryService：`ReadingAnchorsPayload` + `LoadReadingAnchors` / `RequestSaveReadingAnchors` / `SaveReadingAnchorsNow`；`FlushBeforeExit` 写脏书。
- [ ] 2.5 ReaderPage：打开书时 Load；Sync 时 Request；离页时 SaveNow。
- [ ] 2.6 校验：library.json 不再含锚点数组；reading-anchors.json 正常读写；删书无残留。

## 阶段 3：排版健壮性（#5 #6 #15 #16 #17）

- [ ] 3.1 ReaderPage `MeasureFlowHeight`：Margin 恢复与探针清空移入 finally。
- [ ] 3.2 ReaderPage `FlowHeightCache`：上限 8192，满时淘汰约 1/4，不整体清空。
- [ ] 3.3 ReaderPage `PaginateAsync` catch：同章失败清 PageStage、复位挂载游标、重试一次（带防重入标志）。
- [ ] 3.4 ReaderPage 尺寸稳定条件：`w > 0 && h > 0`。
- [ ] 3.5 ReaderPage `ExtendAsync`：2000 → 8000（部分修复，报告注明）。

## 阶段 4：目录交互（#11 #13 #14 #21）

- [ ] 4.1 读出 `RefreshTocHoverAfterChange`、收起动画、`RefreshTocPageNumbers` 调用链。
- [ ] 4.2 #13：跳过未实现容器继续扫描（上限 60 行）。
- [ ] 4.3 #14：动画代次 + 目标态，最终视觉等于最后一次点击意图。
- [ ] 4.4 #11/#21：删除 `SchedulePaginationIndexFill`；章末只置脏，面板可见时才刷新。

## 阶段 5：索引与估算（#10 #12）

- [ ] 5.1 grep 确认 PaginationIndexService 读写方；停止 Seed/Flush/Remember/Sweep 写入，保留 Begin/EndRootChange 与旧缓存清理。
- [ ] 5.2 读 TocEstimateService 与目录打开路径；按 §3.12 实现缓存/预构建，或如实降级为部分修复。

## 阶段 6：样式与文本（#18 #19 #20）

- [ ] 6.1 EpubCss：@media 条件解析；可判定按结果，不可判定整块跳过。
- [ ] 6.2 TxtBookSource：超长单行（>2000 字符）在句读/空白处拆分；校验文本无丢失。
- [ ] 6.3 EpubCss：子代选择器——解析结构支持则修，否则标记未修复并记录依据。

## 阶段 7：次要项（#22）

- [ ] 7.1 FontFamilyCache：`WrittenFontFiles.Add` 移入锁内。
- [ ] 7.2 LibraryService：ImageSizesGates / RemovedBookIds 清理。
- [ ] 7.3 EpubBookSource：取消异常不计失败。

## 阶段 8：验证与报告

- [ ] 8.1 `dotnet build` 编译；失败则记录真实错误。
- [ ] 8.2 grep 所有被删符号无残留、新方法有调用点。
- [ ] 8.3 汇总逐条修复表（已修复/部分修复/未修复 + 文件:行号 + 依据）。
- [ ] 8.4 说明未修复项（#4 架构限制；#20 视解析器能力；#12 视估算可缓存性）的真实原因。

## 2026-12-11 复核轮（标记/笔记留存、备份、解析器、死代码）

状态按本轮实际代码复核结果填写，详见最终报告。

- [x] 备份只复制书籍文件，书签/标记/笔记/进度留在 library.json（`LibraryService.BackupToFolderAsync` 增加 `yuedu-metadata\library.json` 导出；`LibraryPage.RunBackupAsync` 提示恢复方式）。
- [x] 笔记编辑卡片的未保存正文在轻点外部关闭/换章/重排/返回书架/关窗时丢失（新增 `CommitTextNoteDraft`，并在 `PaginateAsync`、`DetachStaticHandlers`、`MainWindow.Closed` 接入；关窗在 `FlushBeforeExit` 之前提交）。
- [x] 标记/笔记/书签写盘失败只有 trace（新增 `PersistAnnotationsInBackground` + 页面底部 `ReaderHintText` 提示）。
- [x] 旧坐标版本记录在重建缓存时被直接删除（改为保留记录、跳过绘制）。
- [x] 标记/笔记数量上限静默截断（新增上限提示，笔记卡片保持打开）。
- [x] 笔记正文保存时 `Trim()`（改为原样保存，只以 `IsNullOrWhiteSpace` 判空）。
- [x] FlowHeight 静态缓存键持有整段正文（改为 64 位散列 + 长度）。
- [x] 大写 `<TABLE>/<TR>/<TD>/<RT>/<RP>` 内容被丢弃（`NormalizeDocumentForReuse` 统一小写元素名）。
- [x] 笔记卡片 `bodyHeight` 下限与 presenter MaxHeight 矛盾（按剩余空间收敛，保留 60 最低输入高度）。
- [x] 关窗不触发 LibraryPage 标题栏退订（新增 `DetachOnWindowClose`，由 `MainWindow.Closed` 调用）。
- [x] 死代码：`DecodePendingImagesAsync`（接口+实现）、`HeaderPrefixBytes`/`HeaderMidPrefixBytes`、`MatchImageSize` 文档引用、`ScheduleFullChapterRebuild` 的 `page` 参数、ruby 不可达 flush、`XhtmlHelper` 无用 using、`LockScreenLogo` 内容项。
- [x] 菜单淡出无超时（新增 250ms 兜底收尾）。
- [x] 滚动解码 `decoded[i]` 越界防御（按 `Math.Min` 上限取值）。
- [x] 删除书籍的确认文案只写「阅读进度和书签将一并删除」，实际会连标记/笔记一起删（`LibraryPage.xaml.cs:1488-1489`、`:2112` 已补全为「阅读进度、书签、标记与笔记…且无法撤销」）。
- [x] `.editorconfig` 的 XAML 2 空格与实际 4 空格不一致；3 个文件带 BOM 与 `charset = utf-8` 冲突。
- [-] `FinishChapterLayoutAsync` 的 `generation` 参数：复核为实际使用，不删除。
- [-] `Task.WhenAll` 未观测：`titleBarFadeTask` 已由 `App.ObserveTask` 观察，`exitDone` 不会 fault。
- [-] `SaveVerifiedAsync` 未写盘即返回 true：该分支是「已有更新的快照写盘成功」，语义正确。
- [-] 排版键不含主题：主题只影响颜色，不影响折行几何，纳入反而会作废全部检查点。
- [-] `GoToState` 状态名：标准控件状态，缺失时返回 false，不影响功能。
- [-] 锚点片段首次命中歧义、嵌套 `PaginateAsync` 收尾跳过、`MapAllAnchorsAsync` 页数快照、TXT 整本驻留、全页常驻可视树：复核为可接受设计/架构前提，未改动（详见报告）。

