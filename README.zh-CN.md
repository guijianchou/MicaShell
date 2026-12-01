# MicaShell

[English](README.md) | **简体中文**

[![CI](https://github.com/guijianchou/MicaShell/actions/workflows/ci.yml/badge.svg)](https://github.com/guijianchou/MicaShell/actions/workflows/ci.yml)

基于 **WinUI 3 和 MicaAlt** 构建的原生 Windows 11 **SSH 工作空间**，提供加密主机管理、集成式 SFTP 文件面板和实时服务器监控。

项目仓库：[guijianchou/MicaShell](https://github.com/guijianchou/MicaShell)。

**默认语言为英文。** 可在**设置**中选择英文或简体中文，下次启动生效，不会中断当前会话。各版本变更记录见 [CHANGELOG.md](CHANGELOG.md)。

## 构建与运行

环境要求：Windows 11 x64、安装了 Windows 应用开发工具的 Visual Studio 2026（或 Build Tools）、.NET SDK 10.0.403+，以及 Microsoft Edge WebView2 Runtime（Windows 11 预装）。在 Visual Studio 中打开 `TerminalSsh.slnx`，选择 **TerminalSsh.App**（`x64`）。

所有 `x64` 输出均直接放在项目根目录的 `x64\` 下：

```powershell
# 本地 Debug 构建 -> x64\Debug\MicaShell.exe
.\build.ps1 -Configuration Debug -Launch

# 自包含 Release 发布 -> x64\Release\MicaShell.exe
.\build.ps1 -Publish
# 运行 x64\Release\MicaShell.exe
```

复制或移动发布程序时，请保留完整的 `x64\Release\` 目录。WebView2 Runtime 是系统前置依赖，不随程序打包。终端 JavaScript 和 CSS 资源均在本地随附，运行时不请求 CDN。

发布时先在暂存目录完成完整构建，再替换输出，并保留便携模式的 `Data\` 和 `portable.flag`。上一次输出及其中由你放入的其他文件保留在 `x64\.previous-<Configuration>-<id>`，可用于回滚；手动清理前请先核对内容。

## 主要功能

- **多主机管理与快速切换**：在本地保存主机、分组、自定义端口和认证偏好。点击侧栏中已连接的主机会直接切换到其活动终端标签；点击未连接主机会切换到**概览**，显示该主机的详细信息和一键连接入口，同时让现有会话继续在后台运行。也可以通过侧栏行内按钮或标签栏的 **`+` 主机选择器**连接更多服务器。
- **加密配置与凭据保险库（`AES-256-GCM`）**：`config\` 中所有敏感文件均使用带身份验证的 AES-256-GCM 加密落盘，包括记录主机、用户名和 SSH 密钥路径的 `connections.json`、`known-hosts.json`，以及按需保存密码、私钥口令或导入的 SSH 私钥内容的 `credentials.vault`。默认使用 Windows DPAPI（`CurrentUser`）保护 256 位保险库密钥；可在**设置 → 存储与数据**中启用**主密码**，使用 PBKDF2-HMAC-SHA256（600,000 次迭代）及 DEK 轮换，防止同一 Windows 账户下的其他本地应用解密配置。
- **原生 WinUI 3 + MicaAlt 工作空间**：采用分层半透明的 `MicaKind.BaseAlt` 窗口界面，包含主机专属强调色徽章、多种语义色状态标签和会话状态栏、分别使用天蓝色和紫色的文件（`Files`）与服务器（`Server`）开关、按颜色区分的实时监控条、可折叠侧栏、概览/终端切换，以及浅色、深色和跟随系统主题。
- **多标签 xterm.js 终端**：支持 UTF-8、ANSI、备用屏幕、鼠标报告、避免底部裁切的准确 `FitAddon` 视口适配、跨标签自动恢复键盘焦点、原生 WinUI 3 右键菜单（**复制**、**粘贴**、**全选**、**清空终端**），以及终端剪贴板按键：`Ctrl+C` 复制选区或发送中断，`Ctrl+V` 粘贴，`Ctrl+Shift+C/V` 和 `Ctrl+Insert`/`Shift+Insert` 执行复制/粘贴。SSH 内容保留固定的 **Consolas** 等宽字体栈，终端字号可单独配置。**设置 → 外观 → 界面字体**可为原生 GUI 文字选择**系统默认**或 **Noto Sans SC**，即时应用并提供本地回退。浅色终端通过透明 WebView/xterm 与 WinUI 合成桥显示窗口 Mica 材质，工具栏、SFTP 和服务器面板采用轻微的中性半透明叠层。前端资源来源地址随内容变化，避免复用过时的缓存样式。应用级快捷键不会截获 Shell 按键。
- **一键会话操作**：每个会话工具栏、侧栏主机行和标签上下文菜单均直接提供实时状态及**重连**、**断开**和**关闭**操作。密码或私钥出错后，点击**重连**可在同一标签内修正用户名、认证方式、密钥来源或私钥口令；取消会保留该标签。选择更新已保存凭据时，必须先连接成功。
- **可恢复的主机更新**：主机及其已保存凭据的保存或删除通过同一加密、可恢复事务提交。拒绝过时的编辑；已发布但中断的更新会先完成恢复，再接受后续修改。选择或输入新的私钥文件会从旧导入密钥切换到文件来源，重新导入则切回加密内容来源。概览和侧栏一致区分连接中、重连中、已连接、失败和已断开状态。
- **SSH 安全与可靠性**：支持密码和 OpenSSH/PEM 私钥认证（包括加密私钥），Shell、SFTP 和监控通道共享 SHA-256 主机密钥指纹验证，拒绝已变更的主机密钥，提供可配置保活（默认 20 秒）、有次数上限的自动重连，以及可选的 `tmux new-session -A` 会话保留。
- **集成式 SFTP 文件面板**：SSH 连接成功后自动打开远端主目录。支持浏览、单文件上传/下载、新建目录、重命名、删除（仅空目录）、覆盖确认、取消传输和拖动调整面板大小。可进入目录链接、下载已解析目标的文件链接，并区分断链和无权访问的链接。重命名和删除作用于链接本体，上传拒绝链接目标。取消上传后保留暂存文件的精确路径；同一终端重新连接到相同的已验证主机和账户时，可据此清理。
- **实时 Linux 服务器监控**：可见时每 3 秒自动轮询一次，独立于 SFTP。WinUI 3 指标卡片显示主机名、操作系统/内核、CPU 使用率及历史迷你图、内存、swap（区分未配置 swap 的零值）、根分区、网络接收/发送速率、运行时间和平均负载。隐藏面板或查看设置/概览时暂停轮询，保留现有快照和历史。
- **Windows 11 设置与系统托盘**：提供分类设置（**常规**、**外观**、**终端**、**连接默认值**、**存储与数据**、**关于**）、**关闭到系统托盘**开关（关闭 `×` 隐藏到托盘，最小化 `-` 仍留在任务栏）、可选诊断日志，以及自动保存窗口大小。

## 连接可靠性与功能范围

- SSH 保活有助于避免中间网络设备的空闲超时，但无法阻止 VPN、代理、防火墙或网络切换重置连接。始终可一键手动重连。
- 重连会建立新的 SSH 会话，并重置终端解析器模式，避免旧会话的全屏/鼠标状态残留。远端进程要在断线后继续运行，需要服务端使用 `tmux` 等终端复用器。
- SSH 输出以每块最多 64 KiB 的大小等待 xterm 解析确认。渲染器拒绝输出，或 30 秒未收到确认时，会明确报告失败。握手期间发生的 PTY 尺寸变化会在该连接就绪后应用。
- 当前不支持跳板机、代理链、SSH agent 转发、端口转发、递归目录传输、拖放传输或内置远端文本编辑器。

## 本地数据隔离与自动迁移

每个配置档案分别存储配置、WebView2 缓存和可选诊断日志。首次启动 **MicaShell** 时，会自动迁移已有的 **`%LOCALAPPDATA%\TerminalSsh`** 配置档案，包括 AES-256-GCM 加密的连接、已保存凭据及主密码保险库，不修改原始备份目录。

如果来源存在未完成的保险库轮换（`.vault-rotation`）或主机/凭据事务（`.profile-transaction`），则拒绝迁移，保留来源和目标。请先打开旧工作区完成恢复，再重试迁移。恢复会完成新发布的更新，不会回滚该更新。若主密码更改中途被打断，恢复后请使用新选择的密码。

| 模式 | 当前工作区根目录 |
| --- | --- |
| Release，默认 | `%LOCALAPPDATA%\MicaShell\profiles\default` |
| Debug，默认 | `%LOCALAPPDATA%\MicaShell\Development\profiles\default` |
| 便携 Release | `<exe directory>\Data\profiles\default` |
| 自定义 Release | `<data-dir>\profiles\<profile>` |

```powershell
# 启动独立的工作区配置档案和实例
.\x64\Release\MicaShell.exe --profile work

# 使用明确的绝对数据目录
.\x64\Release\MicaShell.exe --data-dir D:\MicaShellData --profile personal
```

在 `MicaShell.exe` 旁放置空的 `portable.flag` 文件即可使用便携存储，`--data-dir` 优先于便携模式。Debug 构建始终将数据隔离在 `Development` 下，测试不会访问 Release 配置档案。

## 验证

```powershell
dotnet test tests\TerminalSsh.Tests\TerminalSsh.Tests.csproj
node --test src\TerminalSsh.App\Terminal\tests\terminal.test.cjs
.\tools\publish-smoke.ps1
.\tools\ssh-smoke\run.ps1
.\tools\settings-smoke\run.ps1
.\tools\run-ui-smoke.ps1 -Language en-US
.\tools\run-ui-smoke.ps1 -Language zh-CN
.\tools\verify-publish.ps1
```

自动化 SSH fixture 仅绑定 `127.0.0.1`，使用一次性的合成密钥和凭据。详细验证结果及已知限制见 [VALIDATION.md](VALIDATION.md)。

SFTP fixture 在 Windows 上通过协议层模拟符号链接，不要求创建原生 Windows 链接，也不能证明所有 Linux 服务器的文件系统行为。上传前的链接检查无法排除检查与发布之间远端路径发生变化的情况。原生私钥来源回归通过注入文件选择结果，执行实际对话框按钮及后续 SSH 鉴权；Windows 文件选择器本身不在该测试范围内。

项目审查、2026-12-01 七项问题的后续修复、验证边界和优化优先级见 [REVIEW.md](REVIEW.md)。

## CI 与发布

[CI](https://github.com/guijianchou/MicaShell/actions/workflows/ci.yml) 在分支推送、Pull Request 和手动触发时运行，使用 GitHub 托管的 Windows runner。它安装 `global.json` 选择的 SDK、Node.js 24 和 Python 3.12，执行 Core、终端 JavaScript、设置进程、真实回环 SSH/SFTP 及发布回滚检查，构建 Debug，并发布、校验自包含 Windows x64 安装包。可在运行记录的产物中下载测试结果和 ZIP。诊断产物仅包含指定日志和结果，不上传自动生成的测试凭据。

托管 CI 不替代本地 Windows 11 的原生 GUI 冒烟测试，Mica、键盘焦点、托盘交互和两种界面语言仍需本机验证。

[Release 工作流](https://github.com/guijianchou/MicaShell/actions/workflows/release.yml) 会先针对版本标签执行相同检查，再创建 **GitHub Release 草稿**。标签必须为 `v` 加 `TerminalSsh.App.csproj` 中的版本号，且 `CHANGELOG.md` 中有对应章节。以当前版本为例：

```powershell
git tag v0.6.0
git push origin v0.6.0
```

Release 附带 `MicaShell-0.6.0-win-x64.zip` 和 `SHA256SUMS.txt`，发布说明取自变更记录。ZIP 包含两种语言的 README、运行时依赖、XAML 和终端资源；打包时拒绝用户数据、配置、缓存、日志和测试输入，并排除调试符号。WebView2 Runtime 仍是前置依赖。维护者可在 GitHub 审阅后发布草稿，也可针对已有标签手动运行工作流，并取消勾选 **Keep the release as a draft**。重复运行可更新现有草稿，不会覆盖已正式发布的 Release。

## 项目结构

- `src/TerminalSsh.App`：WinUI 3 桌面应用（`MicaShell.exe`）、M1 堆叠云母图标生成流程、MicaAlt 主题资源及本地随附的 xterm 资源。
- `src/TerminalSsh.Core`：SSH 会话生命周期、AES-256-GCM 配置/凭据保险库、SFTP 工作区、Linux 监控、偏好设置及存储。
- `tests/TerminalSsh.Tests`：Core 单元测试与回归测试。
- `tools/`：自动化 SSH/SFTP 协议 fixture、单实例检查、原生 WinUI 冒烟测试运行器及发布验证。
- `x64/`：统一的 `Debug` 和 `Release` x64 构建输出，已由 Git 忽略。

第三方声明位于 `src/TerminalSsh.App/Terminal/THIRD-PARTY-NOTICES.md`。
