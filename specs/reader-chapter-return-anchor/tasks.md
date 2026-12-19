# 任务清单：修复返回上一章排版漂移 / 多一页 / 落位倒数第二页

## 前置

- [x] 用户确认规格（spec.md 第 6 节两个问题）

## 实施

- [x] 1. 在 `Views/ReaderPage.xaml.cs` 的 `TrimBlocksToAnchor` 附近新增私有静态方法 `TrimParagraphPrefix`
      （签名与行为见 spec.md 3.2；按 `AppendParagraphChars` 的计数规则精确裁掉段落前缀，
      保留段落对象与剩余行内格式，收集被删除的锚点标记名）。
- [x] 2. 修改 `TrimBlocksToAnchor`：
      - `hit.CharIndex == 0`：保持现有逻辑完全不变（含最多 6 个前置纯图片段）；
      - `hit.CharIndex > 0`：`keepStart = bi`，不保留前置纯图片段；删除锚点前块并收集锚点名；
        调用 `TrimParagraphPrefix` 精确裁剪；设置 `TextIndent = 0`；
        设置 `Margin.Top = 0`（保留其余 margin）。
      - 额外安全条件：前缀含图片等可见对象（非目录锚点标记）时退回整段保留，避免裁掉页首图片。
- [x] 3. 复核 `removedAnchorIds` 仍传入 `resumeByAnchor` 分支，
      确保 `_anchorPageBeforeStart` 对段内被裁掉的目录锚点照常登记。
- [x] 4. 检查不改变公开接口、不新增持久化字段、不改动锚点采集与占位页/落位逻辑。

## 验证

- [x] 5. 构建：`dotnet build "<仓库根目录>/只是阅读/只是阅读\只是阅读.csproj" -c Release -p:Platform=x64 -p:OutDir=<临时目录>`，0 警告 0 错误（已连续两次构建通过）。
- [x] 6. 静态核对：
      - `char==0` 路径与修改前等价；
      - `char>0` 路径不会再从段首开始排版；
      - 前缀含可见图片对象时退回原行为，不会缺图。
- [ ] 7. 运行验证（用户手动，需要部署本次构建；当前运行实例是已安装的 MSIX 1.1.0.2）：
      - 打开 TXT 书，找到章末页页首位于段中的章节；
      - 记录末页页码 / 页首第一行 → 翻到下一章 → 往回翻；
      - 预期页首第一行一致、页码仍为末页、本章页数不变。
- [ ] 8. 日志核对：`resume anchor hit ... char=N`（N>0）后的
      `PaginateAsync layout finished, pages=M` 与离开前一致，不再 +1。
- [ ] 9. 回归：
      - 段首命中（char=0）往返正常；
      - 页首为图片的页（无锚点）往返正常；
      - 修改字号 / 边距后保持阅读位置不退化。
