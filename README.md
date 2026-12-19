# 只是阅读

一个基于 WinUI 3 的本地 EPUB / TXT 阅读器，界面语言为简体中文。书籍、进度、书签和笔记全部保存在本机，无需登录，也没有云端同步依赖。

## 功能

* **书库管理**：批量导入 EPUB / TXT，按来源路径和内容哈希去重；封面、书名、作者、阅读进度一览；支持搜索、刷新、多选删除与整库/选中书籍备份。
* **阅读体验**：分页与滚动两种模式、双栏排版、点击翻页、上一章/下一章、跨章进度条、目录树（带页码估算）、可自动隐藏的顶栏与底栏。
* **标注**：选中正文可添加高亮标记、带标题的笔记，并可查看/删除已有批注。
* **阅读设置**：日间 / 夜间 / 跟随系统主题；Mica 背景与亚克力浮层；系统字体选择、字号 12–40、行距 1.3–2.4、分栏间距、上下左右页边距；一键恢复默认排版。
* **EPUB 支持**：OPF / NCX / nav 目录、CSS 样式、内嵌图片、注音与脚注/尾注；TXT 支持常见中文编码。
* **系统集成**：文件关联（`.epub` / `.txt`）以“打开方式”启动、单实例运行、命令行传参打开文件、可自定义数据目录并自动迁移。
* **诊断**：运行日志 `trace.log`，便于排障。

## 环境要求

* Windows 10 1809（build 17763）及以上，或 Windows 11。
* .NET SDK 8.0 或更高版本（CI 使用 `8.0.x`）。
* Visual Studio 2022（建议 17.9+，支持 `.slnx`），并勾选 “.NET 桌面开发” 与 “Windows 应用开发” 工作负载。
* 依赖通过 NuGet 自动还原：`Microsoft.WindowsAppSDK 1.8.260101001`、`System.Text.Encoding.CodePages 8.0.0`。
* 仅生成 MSIX 安装包时需要 Windows SDK 的 `signtool.exe` 与一个代码签名证书。

## 构建与运行

在仓库根目录执行：

    # 统一校验脚本：还原 + Release/x64 构建 + 清单/项目不变量检查
    pwsh ./tools/Verify.ps1

也可以直接构建项目或解决方案：

    dotnet build 只是阅读/只是阅读/只是阅读.csproj -c Release -p:Platform=x64
    dotnet build 只是阅读/只是阅读.slnx -c Release -p:Platform=x64

在 Visual Studio 中打开 `只是阅读/只是阅读.slnx`（或 `只是阅读/只是阅读/只是阅读.csproj`），调试配置提供两个启动 profile：

* `只是阅读 (Unpackaged)`：以非打包方式启动，适合快速调试；此模式下没有文件关联。
* `只是阅读 (Package)`：以 MSIX 包方式部署启动，功能完整。

项目启用了 `TreatWarningsAsErrors`，提交前请确保 0 警告、0 错误。

## 本地打包安装（旁加载）

打包前请先导入你自己的代码签名证书到 `当前用户\个人` 存储区，然后把 `Package.appxmanifest` 中的身份信息改成你自己的（见下方“发布者须知”）。

    dotnet build 只是阅读/只是阅读/只是阅读.csproj `
      -c Release `
      -p:Platform=x64 `
      -p:RuntimeIdentifier=win-x64 `
      -p:UapAppxPackageBuildMode=SideloadOnly `
      -p:GenerateAppxPackageOnBuild=true `
      -p:PackageCertificateThumbprint=<你的证书SHA1指纹> `
      -p:AppxPackageDir="..\AppPackages\"

产物位于 `只是阅读/只是阅读/只是阅读/bin/x64/Release/net8.0-windows10.0.19041.0/win-x64/`。用 `signtool sign /fd SHA256 /sha1 <你的证书SHA1指纹> <msix文件>` 签名后，再执行 `Add-AppxPackage -Path <msix文件> -ForceApplicationShutdown` 安装。

> 证书私钥（`.pfx`）、签名材料与安装包均不应提交到仓库。

## 数据存放

* 打包运行时默认使用应用本地存储；未打包运行或本地存储不可用时，回退到 `%LOCALAPPDATA%\Yuedu`。
* 可在阅读设置中指定其他数据目录，切换时会把书籍、缓存与日志一并迁移。
* 目录结构：`Library/library.json`（书籍元数据、进度、书签、标记、笔记）、`Library/<id>/`（书籍文件与图片尺寸）、`Pagination/`（排版缓存）、`Logs/trace.log`（诊断日志）。
* `library.json` 可能包含你本机的书籍绝对路径和笔记摘录，请勿把运行时数据目录提交到仓库。

## 目录结构

    .
    ├── .github/workflows/build.yml          # GitHub Actions：push / PR 时校验构建
    ├── tools/Verify.ps1                     # 本地与 CI 共用的构建校验脚本
    ├── specs/                               # 历史问题规格与验证记录
    └── 只是阅读/
        ├── 只是阅读.slnx                    # 解决方案（x86 / x64 / ARM64）
        ├── 只是阅读/
        │   ├── 只是阅读.csproj
        │   ├── Package.appxmanifest          # 包身份、版本、文件关联、权限
        │   ├── App.xaml.cs                   # 入口、单实例、文件激活、日志
        │   ├── MainWindow.xaml(.cs)          # 自定义标题栏与命令区
        │   ├── Models/                       # 书籍、书签、标记、笔记模型
        │   ├── Views/                        # 书库页与阅读页（含分部类）
        │   ├── Services/                     # 书库/存储/阅读设置/EPUB/TXT/字体等
        │   ├── Assets/                       # 图标、磁贴、启动屏
        │   └── Strings/zh-CN/Resources.resw
        └── .trae/skills/                     # 本地构建签名安装流水线说明

## 发布者须知

为保护隐私，原项目随 Visual Studio 商店关联生成的 `Package.StoreAssociation.xml` 已从仓库中移除，并在 `.gitignore` 中忽略；`Package.appxmanifest` 的 `Identity Name` / `Publisher` / `PhoneProductId` / `PublisherDisplayName` 也已替换为中性占位值，不再包含个人昵称或商店账号 ID。构建与校验脚本已同步适配。

如果你打算以**自己的名义**分发或上架：

1. 生成并使用你自己的 `Identity Name`（GUID）与 `Publisher`（`CN=...`，需与签名证书主题一致）。
2. 如需上架 Microsoft Store，用 Visual Studio 重新关联你的商店应用；该操作会重新生成 `Package.StoreAssociation.xml`（已被 git 忽略，不会提交）。
3. 同步更新 `.trae/skills/yuedu-build-install/SKILL.md` 里的证书指纹、签名工具路径等占位符。
4. 注意：更换 `Identity Name` / `Publisher` 后，新包不能作为旧版本的就地升级，需要用户先卸载旧版再安装新版。

## 参与贡献

欢迎提交 Issue 和 Pull Request。提交前请：

* 运行 `pwsh ./tools/Verify.ps1`，确保构建与清单校验通过。
* 不要提交 `bin/`、`obj/`、`AppPackages/`、签名证书、安装包、书籍文件或 `library.json`。
* 保持代码风格与 `.editorconfig` 一致，新增警告会导致构建失败。

## 已知限制

* 界面目前只有简体中文（`zh-CN`）。
* EPUB 使用项目自带的 XHTML/CSS 解析与排版实现，并非完整浏览器引擎，复杂版式可能与商业阅读器存在差异。
* 非打包（Unpackaged）模式下没有文件类型关联。
* 不提供账号、云同步或跨设备书签同步。

## 许可证

本项目采用 **GNU Affero General Public License v3.0 or later（AGPL-3.0-or-later）**，详见仓库根目录的 [`LICENSE`](LICENSE)。

你可以自由使用、复制、修改和分发本项目；若分发修改版或基于本项目的衍生作品，必须同样以 AGPL-3.0-or-later 授权、提供对应源代码、保留版权与许可证声明，并标明你所做的修改。

此外，如果你把修改后的程序运行在服务器上并允许其他用户通过网络与它交互，也必须向这些用户提供该修改版的对应源代码（AGPL 第 13 节）。本项目按“原样”提供，不提供任何担保。
