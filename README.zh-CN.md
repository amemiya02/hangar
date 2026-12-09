<div align="center">

<img src="assets/hangar-icon.png" width="128" height="128" alt="Hangar 图标" />

# Hangar

**生产级原生 Windows 统一包管理器、原子化便携软件运行时与声明式机器状态管理工具。**

<p>
  <a href="README.md">English</a> · <strong>简体中文</strong>
</p>

<p>
  <a href="https://github.com/amemiya02/hangar/releases/tag/v0.1.2">
    <img src="https://img.shields.io/badge/release-v0.1.2-0078D4?style=flat-square&logo=github" alt="版本 v0.1.2" />
  </a>
  <img src="https://img.shields.io/badge/platform-Windows%2010%20%2F%2011%20(x64%20%7C%20ARM64)-0078D4?style=flat-square&logo=windows11" alt="Windows 10/11" />
  <img src="https://img.shields.io/badge/.NET-10%20LTS-512BD4?style=flat-square&logo=dotnet" alt=".NET 10 LTS" />
  <img src="https://img.shields.io/badge/UI-WinUI%203%20%2F%20Mica-00A4EF?style=flat-square" alt="WinUI 3" />
  <img src="https://img.shields.io/badge/shims-C%2B%2B23%20(8.5%E2%80%9310%20KB)-00599C?style=flat-square&logo=cplusplus" alt="C++23 Shims" />
  <a href="LICENSE">
    <img src="https://img.shields.io/badge/license-MIT-2EA043?style=flat-square" alt="MIT 许可证" />
  </a>
</p>

</div>

---

**Hangar** 将 **WinGet**、**Scoop** 以及**任意 GitHub / GitLab Releases 压缩包软件**统一整合至原生 Windows 11 桌面应用与无头 CLI 中，专注实现**原子升级、毫秒级回滚、供应链安全校验、声明式 `hangar.toml` 环境重建**以及**零 `PATH` 污染**。

拒绝脆弱的 `winget.exe` 文本正则抓取，拒绝缓慢的 PowerShell 轮询，拒绝升级导致快捷方式失效或用户配置丢失。

## 应用截图

<table>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/01-installed.png" alt="统一已安装软件列表" />
      <br /><sub><b>统一已安装软件清单</b> — 通过官方 WinGet COM API、本地 Scoop 与便携运行时统一查看，并支持便携版历史版本毫秒级回滚</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/02-portable.png" alt="便携运行时与启发式资产评分器" />
      <br /><sub><b>便携软件运行时与启发式资产评分器</b> — 实时解析 GitHub/GitLab Release 资产评分，支持持久化正则 / Glob 覆盖规则</sub>
    </td>
  </tr>
  <tr>
    <td width="50%" align="center">
      <img src="docs/screenshots/03-rehydration.png" alt="声明式机器状态管理" />
      <br /><sub><b>声明式机器状态（<code>hangar.toml</code>）</b> — 一键导出本机软件清单、预览 <code>期望 − 实际</code> 差异计划并并发幂等重建</sub>
    </td>
    <td width="50%" align="center">
      <img src="docs/screenshots/04-settings.png" alt="设置、应用自动更新与安全凭据库" />
      <br /><sub><b>自动更新、安全与审计日志</b> — 一键校验并自动重启更新、Windows 凭据管理器令牌存储与 SQLite 完整审计记录</sub>
    </td>
  </tr>
</table>

---

## 核心特性

### 1. 原生多源 Provider — 彻底告别命令行文本抓取
| Provider | 原生实现方式 | 核心优势 |
| --- | --- | --- |
| **WinGet** | 官方 `Microsoft.Management.Deployment` COM API（OutOfProc `DllGetActivationFactory` + `.winmd` 封送） | 永不通过子进程抓取 `winget.exe` 文本输出，原生获取结构化进度与精确 COM 状态码。 |
| **Scoop** | C# 直接读取本地 Scoop Git 仓库与 JSON 清单，并通过原生 `git pull --ff-only` 同步 | 浏览、搜索、检查更新毫秒级响应，零 PowerShell 启动开销。 |
| **便携软件（GitHub / GitLab / 直链）** | GitHub REST v3 / GitLab Releases v4，内置 SQLite 持久化 `ETag` / `If-None-Match`（`304 Not Modified`）缓存 | 无更新时返回 `304`，**零 API 配额消耗**；支持自托管 GitLab 与任意直链归档。 |

### 2. 原子化便携运行时、毫秒级回滚与持久化安全
- **不可变版本目录布局：**
  ```text
  %LocalAppData%\Hangar\
  ├── hangar.db                   # SQLite（WAL 模式，严格外键约束）
  ├── shims\                      # 唯一加入用户 PATH 的目录
  │   ├── rg.exe                  # 10 KB 原生 C++23 CLI Shim
  │   └── rg.shim                 # UTF-8 映射清单：path = ..\apps\ripgrep\current\rg.exe
  ├── apps\<app-id>\
  │   ├── 14.1.0\                 # 不可变历史版本目录
  │   ├── 14.1.1\                 # 不可变最新版本目录
  │   └── current -> 14.1.1       # NTFS 目录联接点（通过 FSCTL_SET_REPARSE_POINT 原地原子切换）
  └── persist\<app-id>\           # 持久化用户数据，通过目录联接点（目录）或硬链接（文件）映射回 current
  ```
- **Windows Restart Manager 占用检测：** 切换 `current` 联接点前自动调用 `RmStartSession` / `RmRegisterResources` / `RmGetList` 探测锁定进程，支持优雅关闭或延迟切换。
- **重解析点安全删除不变量：** 升级与卸载时严格检测 `FILE_ATTRIBUTE_REPARSE_POINT`，仅解除联接点本身（`FSCTL_DELETE_REPARSE_POINT`），**绝不递归删除** `persist\<app-id>\` 中的用户数据。
- **确定性单根目录剥离解压：** 支持 `.zip`、`.7z`（原生 `7z.dll` COM 绑定 + `SharpCompress` 自动回退）、`.tar.gz`、`.tar.xz` 与独立 `.exe`，解压前自动剥离单顶层版本目录并拦截 Zip-Slip / ADS 路径穿越攻击。
- **永不失效的开始菜单快捷方式：** 通过原生 Win32 `IShellLinkW` COM 接口创建，始终指向 `current\<exe>`。

### 3. 超轻量原生 C++23 Shim 启动器（8.5–10 KB）
- **`hangar-shim-cli.exe`（10.0 KB，控制台子系统）：** 干净继承标准输入输出、精确透传退出码，通过 Windows **作业对象**（`JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE`）杜绝孤儿进程，并注册 `SetConsoleCtrlHandler` 正确转发 `Ctrl+C` / `Ctrl+Break`。
- **`hangar-shim-gui.exe`（8.5 KB，Windows GUI 子系统）：** 启动图形界面便携软件**零黑框闪烁**，完整保留当前工作目录。
- **零外部运行时依赖：** PE 导入表仅依赖 `kernel32.dll`。
- **零 `PATH` 污染：** 仅以 Token 级别编辑 `HKCU\Environment\Path`（保留 `REG_EXPAND_SZ` 未展开环境变量），只添加 `%LocalAppData%\Hangar\shims` 并广播 `WM_SETTINGCHANGE`。

### 4. 供应链安全校验管线
- **自动校验和发现与强校验：** 自动识别 Release 中的 `SHA256SUMS`、`checksums.txt`、`*.sha256`、`*.sha256sum` 并使用恒定时间比对 SHA-256，校验失败立即中止解压。
- **Authenticode 数字签名审查：** 调用原生 Win32 `WinVerifyTrust` + `WTHelper*` + `CertGetNameStringW` 检查已解压 `.exe`/`.dll` 的签名信任状态与发布者证书。
- **可选本地 Windows Defender 扫描：** 支持按需调用 `MpCmdRun.exe -Scan -ScanType 3 -File <path> -DisableRemediation`。
- **Mark of the Web (MOTW) 合规策略：** 仅在所有校验通过**且**用户明确确认安装后，才移除 `Zone.Identifier` 备用数据流（ADS）。
- **凭据安全：** 可选 GitHub / GitLab 个人访问令牌仅存储于 **Windows 凭据管理器**（`CredWriteW` / `CredReadW` / `CredDeleteW`），绝不明文落盘。

### 5. 自动重启更新、按需单次 UAC 提权与双语 i18n
- **安全自动更新：** 自动检查 `amemiya02/hangar` GitHub Releases（复用 ETag `304` 缓存），自动下载并强制验证 `SHA256SUMS`，提取至隔离暂存区后启动独立原生更新进程（`hangar self-update-apply`），等待主程序安全退出、带重试回退替换程序文件，随后**自动重新启动 Hangar**。
- **按需单次 UAC 提权（启动零弹窗）：** 默认以标准用户权限运行，日常搜索、管理便携应用与 Scoop、拖放文件与开机自启均零干扰；当批量更新 WinGet 系统级软件时（或点击标题栏 / 更新页 / 系统托盘的 **「以管理员重启」**），仅需确认一次 UAC，重启后保留原用户数据目录（`--root`）与当前页面并自动继续完成整批更新，避免反复弹 UAC。
- **内置简体中文与英文国际化（i18n）：** 默认自动跟随 Windows 系统语言，支持在**设置 → 界面语言 / Language** 中无需重启即时切换，并持久化保存至 SQLite（命令行支持 `hangar lang auto|en-US|zh-CN` 或 `--lang` 临时覆写）。

---

## 快速开始

### 从 GitHub Releases 安装
1. 前往 [Releases](https://github.com/amemiya02/hangar/releases/tag/v0.1.2) 下载 `Hangar-0.1.2-win-x64.zip`（及 `SHA256SUMS`）。
2. 解压至本地工具目录（例如 `E:\Tools\Hangar`）。
3. 双击 **`Hangar.App.exe`** 打开 Windows 11 Fluent 桌面界面，或在终端中使用 **`hangar.exe`**：

```powershell
# 运行环境体检（SQLite WAL、WinGet COM、7z.dll、Windows Defender）
hangar doctor

# 仅将 %LocalAppData%\Hangar\shims 添加至用户 PATH
hangar path ensure

# 预览任意 GitHub/GitLab 仓库的启发式 Release 资产评分
hangar inspect-release BurntSushi/ripgrep

# 安装便携版 GitHub Release（含 Shim、持久化配置目录、强制校验和与 MOTW 确认）
hangar install BurntSushi/ripgrep --provider portable --shim rg=rg.exe --persist config --require-checksum --confirm-motw

# 毫秒级回滚至历史版本
hangar rollback ripgrep 14.1.0

# 检查 Hangar 自身更新并自动重启应用更新
hangar self-update
```

---

## 声明式机器状态（`hangar.toml`）

将当前工作站状态导出为确定性、Git 友好的 `hangar.toml`，在新机器上实现并发、幂等的一键重建：

```toml
schema_version = 1
machine_name = "DEV-WORKSTATION"

[settings]
max_concurrency = 4
run_defender_scan = false
require_checksum_verification = true
prune_unmanaged_packages = false

[[winget]]
id = "Git.Git"
source = "winget"
scope = "machine"

[[scoop]]
bucket = "extras"
name = "lazygit"

[[portable]]
id = "ripgrep"
repo = "BurntSushi/ripgrep"
source = "github"
version = "14.1.1"
asset_match = ".*x86_64-pc-windows-msvc\\.zip$"
asset_match_mode = "regex"
strip_root = true
persist = ["config"]

[[portable.shims]]
name = "rg"
target = "rg.exe"
args = "--smart-case"

[[dsc]]
name = "windows-dev-baseline"
configuration_file = "configs/windows-dev.dsc.yaml"
accept_agreements = true
```

```powershell
hangar export --output hangar.toml
hangar diff hangar.toml
hangar apply hangar.toml --confirm-motw
```

---

## CLI 命令一览

| 命令 | 说明 |
| --- | --- |
| `hangar search <query> [-p winget\|scoop\|portable]` | 跨 WinGet COM、Scoop 仓库与 GitHub 统一搜索 |
| `hangar list [-p ...] [--json]` | 列出所有来源的已安装软件包 |
| `hangar updates [-p ...] [--json]` | 检查所有来源的可用更新（GitHub/GitLab 走 ETag 304 缓存） |
| `hangar install <id> [选项]` | 安装 WinGet、Scoop 或便携软件包 |
| `hangar upgrade <id> [--force-close]` | 原子升级并集成 Restart Manager 进程占用处理 |
| `hangar rollback <app-id> <version>` | 通过 NTFS 联接点毫秒级回滚到保留版本 |
| `hangar uninstall <id> [--purge-persist]` | 重解析点安全卸载（默认保留 `persist\` 用户数据） |
| `hangar export [-o hangar.toml]` | 导出本机软件状态为确定性 TOML 清单 |
| `hangar diff <hangar.toml>` | 计算 `期望 − 实际` 变更计划而不执行修改 |
| `hangar apply <hangar.toml>` | 带并发上限、重试与可选 DSC 委派的幂等状态重建 |
| `hangar inspect-release <repo> [--match ...]` | 查看 Release 启发式资产评分并测试正则 / Glob 规则 |
| `hangar scan [目录]` | 扫描本机已有绿色软件目录（例如 `E:\Tools`）并自动识别 `.exe` 与版本号 |
| `hangar adopt <目录> [--repo <owner/repo>]` | 非破坏式纳管已有便携软件并绑定 GitHub/GitLab 仓库，支持安全原子原地升级 |
| `hangar portable-dir [目录\|--reset]` | 查看、设置或重置便携应用默认安装目录 |
| `hangar verify <file> [--sha256 ...] [--defender]` | 独立执行 SHA-256、`WinVerifyTrust`、MOTW 与 Defender 审查 |
| `hangar token set\|status\|delete <provider>` | 在 Windows 凭据管理器中管理 GitHub/GitLab 访问令牌 |
| `hangar path ensure\|remove` | Token 级安全维护用户环境变量 PATH |
| `hangar lang [auto\|en-US\|zh-CN]` | 查看或持久化界面显示语言（自动 / 英文 / 简体中文） |
| `hangar self-update [--check]` | 检查并自动下载校验、重启更新 Hangar 本体 |
| `hangar doctor` | 诊断 SQLite WAL、WinGet COM、7z.dll 与 Defender 状态 |

---

## 从源码构建

### 环境要求
- Windows 10 (2004+) 或 Windows 11（x64 / ARM64）
- [.NET 10 SDK](https://dotnet.microsoft.com/)（或更高版本）
- Visual Studio 2022+ Build Tools（含 C++23 MSVC 与 CMake，用于编译原生 Shim）

### 构建与测试
```powershell
# 1. 编译原生 C++23 Shim（hangar-shim-cli.exe 与 hangar-shim-gui.exe）
powershell -NoProfile -ExecutionPolicy Bypass -File src/Hangar.Shim/scripts/build-shims.ps1 -Configuration Release -Arch x64

# 2. 构建完整 .NET 10 解决方案（Core、Providers、CLI、WinUI 3 桌面端）
dotnet build Hangar.sln -c Release -p:Platform=x64

# 3. 运行全部单元测试、Provider 测试与集成测试
dotnet test Hangar.sln -c Release -p:Platform=x64 --no-build
```

更多底层架构设计与数据库 Schema 说明请参阅 [docs/architecture.md](docs/architecture.md)。

## 开源许可

本项目基于 [MIT License](LICENSE) 开源。
