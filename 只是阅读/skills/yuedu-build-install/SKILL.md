---
name: yuedu-build-install
description: Build sign install and launch the 只是阅读 WinUI 3 MSIX app locally. Use when the user asks to build rebuild build again build and install or construct and install the project. Do not use for code changes design tweaks or unrelated shell tasks.
---

# 只是阅读构建安装流水线

本 Skill 固化只是阅读（WinUI 3 + .NET 8 + MSIX 旁加载）的完整构建→签名→安装→启动→日志验证链路。所有参数在本文件中硬编码，项目字段变动时只改一处。

## 固定参数（先读）

| 参数 | 值 | 备注 |
|---|---|---|
| 工作目录 | `<仓库根目录>\只是阅读\只是阅读` | .csproj 所在目录 |
| 解决方案根 | `<仓库根目录>\只是阅读` | 含 .slnx |
| 项目文件 | `只是阅读.csproj` | |
| 版本文件 | `Package.appxmanifest` | Identity 节点 |
| Identity Name | 从 `Package.appxmanifest` 的 `Identity/@Name` 读取 | 用于 Get-AppxPackage 查询 |
| Publisher | 从 `Package.appxmanifest` 的 `Identity/@Publisher` 读取 | 必须与签名证书主题一致 |
| PackageFamilyName | 由 `Get-AppxPackage` 查询得到 | explorer.exe 启动用 |
| signtool | `$env:USERPROFILE\.nuget\packages\microsoft.windows.sdk.buildtools\<版本>\bin\<版本>\x64\signtool.exe` | 或用 Windows SDK 自带的 signtool |
| 证书指纹 | `<你的证书SHA1指纹>` | SHA256，请替换为自己的证书 |
| 进程名匹配 | `只是阅读` | 程序集名已统一为「只是阅读」 |

## 执行步骤（按顺序）

### 1. 升版本号

读取 `Package.appxmanifest`，定位到：

```
    Version="x.y.z.w" />
```

将最后一位补丁号 +1（例如 `1.1.0.33` → `1.1.0.34`）。版本号必须每次递增，否则 Add-AppxPackage 会拒绝覆盖同版本包。

### 2. 构建

执行前先把占位符换成你自己的值：

```powershell
$thumbprint = '<你的证书SHA1指纹>'
$signtool   = '<你的签名工具路径>'
```

在工作目录执行：

```powershell
dotnet build "只是阅读.csproj" `
  -c Release `
  -p:Platform=x64 `
  -p:RuntimeIdentifier=win-x64 `
  -p:UapAppxPackageBuildMode=SideloadOnly `
  -p:GenerateAppxPackageOnBuild=true `
  -p:PackageCertificateThumbprint=$thumbprint `
  -p:AppxPackageDir="..\AppPackages\"
```

检查输出含 `已成功生成` 且 `0 个错误`，否则停止并报告错误摘要。

### 3. 签名

msix 输出路径：`bin\x64\Release\net8.0-windows10.0.19041.0\win-x64\只是阅读_<版本>_x64.msix`

```powershell
& $signtool sign /fd SHA256 /sha1 $thumbprint $msix
```

输出含 `Successfully signed` 才算成功。

### 4. 安装

```powershell
Add-AppxPackage -Path $msix -ForceApplicationShutdown
```

`ForceApplicationShutdown` 确保旧版本进程先退出再覆盖，避免 `0x80073CFB 包冲突`。

安装后查询确认：

```powershell
$pkg = Get-AppxPackage -Name (Select-Xml -Path Package.appxmanifest -XPath '//*[local-name()="Identity"]/@Name').Node.Value
$pkg | Select-Object PackageFamilyName, Version, Status
```

要求 Status = `Ok` 且 Version 等于刚设置的值。

### 5. 启动并验证

```powershell
& explorer.exe "shell:AppsFolder\$($pkg.PackageFamilyName)!App"
Start-Sleep -Seconds 6
Get-Process | Where-Object { $_.ProcessName -match "只是阅读" }
```

必须能看到进程 Id。然后读最新日志：

```powershell
Get-Content "$env:LOCALAPPDATA\Packages\$($pkg.PackageFamilyName)\LocalState\logs\trace.log" -Tail 3
```

应出现 LibraryPage 加载、内存回收等正常行。

## 已知故障与处理

| 错误码/现象 | 处理 |
|---|---|
| `0x80073CFB The package cannot be installed` | 同版本冲突，已通过升版本 + ForceApplicationShutdown 覆盖；若仍失败先 `Remove-AppxPackage -Package $pkg.FullName` |
| `0x800704C8` / 0x80070521 文件被占用 | `taskkill /f /im "只是阅读.exe"` 重试 |
| `0x800B0100` 未签名 | 检查 signtool 证书指纹是否仍有效 |
| `启动时 explorer.exe 找不到 AUMID` | AUMID 格式：`<FamilyName>!App`（不是短名），用 Get-AppxPackage 查询确认 |
| `mspdbcmf.exe 缺失告警` | 忽略，只影响符号包，不影响运行 |

## 输出格式

报告必须包含：版本号、签名状态、安装 Status、进程 Id（或未运行）、日志最后 3 行摘要。
