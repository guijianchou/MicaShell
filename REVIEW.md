# MicaShell 全项目审查与优化记录

## 七项审计修复与 Overview 状态 — 2026-12-01

本轮修复七项 P2 及 Overview 状态 P3。修复前审计与 FinalShell 参考快照保留在本地 `artifacts/review-finalshell-2026-12-01.md`，不随 Git 发布；其中“未修复”和旧测试数量属于修复前快照。以下记录当前实现，最终构建、协议与原生回归结果统一见 [VALIDATION.md](VALIDATION.md)，不把历史通过数量当作本轮结果。版本保持 **0.6.0**。

| 问题 | 当前实现 | 回归范围 |
| --- | --- | --- |
| 主机配置与凭据分步提交 | `ProfileRepository` 统一新建/编辑、删除、成功认证修正和清空凭据的配置快照；完整 baseline 比较拒绝覆盖较新的主机设置。App 只安装返回的最新列表，失败先重载恢复；恢复仍受阻时禁用工作区修改并显示重试 | 合成配置的两文件占用、编辑/删除、凭据来源切换、取消、并发轮换、损坏 manifest 与新实例恢复 |
| 旧配置迁移丢失恢复材料 | 来源存在 `.vault-rotation` 或 `.profile-transaction` 时直接拒绝迁移，未激活目标配置，也不修改旧目录；要求先在旧工作区完成恢复再重试 | 两类真实待恢复提交分别验证迁移拒绝、源字节保留及后续恢复 |
| 高速终端输出静默丢弃 | SSH 读取等待 `TerminalOutputFlow`；每次最多 64 KiB，经 WebView 交给 xterm，解析回调返回匹配 ACK 后继续。renderer 拒绝或 30 秒未确认显式失败 | 慢消费者、字节顺序、旧 ACK 隔离、取消/释放和 renderer 错误；真实 bundled xterm 回调；原生 harness 包含真实 SSH 后台输出突发 |
| 浏览新密钥仍使用旧导入内容 | 输入或浏览文件路径统一切到文件来源并清除旧导入标志；重新导入切回内容来源并清空路径，取消不写入，已保存口令保持留空保留语义 | 真实原生编辑对话框的取消、输入路径、浏览按钮和重新导入，保存后重新加载并以新密钥进行回环 SSH 鉴权 |
| 握手期间 PTY 尺寸丢失 | 当前连接准备完成后，在尺寸协调锁内补发最新列行，再发布 Connected；Connecting/Reconnecting 的尺寸变化保留到新连接 | 可控慢握手及重连期间 resize，核对最终远端模型 |
| 上传取消清理名单随服务重建丢失 | 清理 ledger 归属于 terminal，跨 `RemoteWorkspaceService` 替换保留；按主机、端口、用户名和已验证主机指纹隔离，只清理记录的精确暂存路径 | 取消活动上传后释放旧服务、建立新服务清理；其他账号、无关 `.partial` 与原目标保留 |
| SFTP 目录符号链接无法导航 | 列表保留链接身份并解析目录/普通文件/目标不存在/无权限等状态；目录链接可导航，已解析普通文件链接可下载；重命名和删除作用于链接本体，上传拒绝链接目标并在发布前复查 | 实际 SSH/SFTP 协议下的目录、文件、断链、无权限链接，导航、下载、拒绝上传、重命名及 unlink 后目标保留 |
| Overview 非 Connected 均显示断开 | Overview 与侧栏共用状态归约：Connected → Reconnecting → Connecting → Faulted → Disconnected；连接中、重连中和失败使用准确文案与语义色 | 原生状态渲染及多标签混合状态优先级 |

主机/凭据事务将完整密文及校验 manifest 发布到 `.profile-transaction` 后采用**向前恢复**：一旦发布，取消不会撤回新代次，文件占用解除后完成该次更改。所有保险库访问先完成已有恢复；恢复失败保留材料，App 不继续用旧内存列表覆盖磁盘。保险库密钥轮换同样完成新选保护设置；若本次设置了新主密码，恢复后使用新密码。该机制是可恢复多文件提交，不能将操作中的两个独立文件描述为操作系统级同时替换。

输出按块等待解析 ACK，以上 64 KiB 指单块上限，30 秒指单次 ACK 等待；不据此承诺进程总内存、持续吞吐或所有后台标签的交互延迟上限。连接代次取消及旧 ACK 不得释放新写入。长期 WAN、大量后台标签和全屏 TUI 的持续压力仍需独立测量。

符号链接 fixture 在 Windows 上通过 SFTP 服务端模拟链接元数据和目标行为，客户端请求实际跨越 SSH/SFTP；它没有创建原生 Windows 链接，也不能代替真实 Linux 文件系统、ACL 或不同 SFTP 服务端验证。上传在传输前和发布前检查链接，但检查与 rename 之间仍存在 **TOCTOU** 窗口，不能保证远端其他进程并发替换路径时完全无竞态。取消上传 ledger 只保留在当前 terminal 内存中，不承诺关闭标签或重启应用后继续清理；不会扫描并批量删除所有 `.partial`。

私钥回归注入 chooser 返回的测试路径，实际执行原生浏览/导入按钮、保存和后续 SSH 鉴权；未自动操作 Windows 文件选择器。配置故障回归使用隔离合成目录及真实文件占用，未使用用户正式配置或真实服务器，也未模拟断电/存储硬件故障。

账号/云端与跨设备配置同步、终端与 SFTP 自动同步目录继续不在本轮范围；本机 Shell 和终端工具栏重复“更多”菜单保持移除。后续功能方向仍参考原审计的终端查找、传输进度、主机组织及本地恢复点建议。

## 终端冗余菜单移除与 Overview 配色 — 2026-12-01

按截图移除 Server 右侧“更多”按钮及完整菜单构造，删除仅该菜单持有的重连/断开 MenuFlyoutItem 字段、状态联动、事件回调；没有保留隐藏菜单。前端 `copy-selection` 和 `clear-selection` 已无生产调用者，也删除对应桥分支及冗余测试路径。终端右键菜单、复制粘贴快捷键、直接重连/断开/关闭、标签上下文菜单继续共用原逻辑。

Overview 将三张统计卡分别使用天蓝、靛紫和柔紫，主机卡片采用轻微灰蓝半透明底；认证与保存标签为靛紫，保活和自动重连为天蓝，tmux 为柔紫，分组和手动重连为中性灰。增加细边框，并为概览范围的 hover/pressed 定义低饱和填充，避免返回原生白色按钮块。新增资源在浅色、深色、高对比模式均有定义，业务逻辑不变。

原生检查确认工具栏以 Server 开关结束且无重复 Flyout，原有直接会话操作及右键菜单仍可用；Overview 实际统计卡底色彼此不同、标签半透明且有细边，并捕获 `overview-light.png`。本轮验证：JS **23** 通过，Debug 零警告零错误，中英文 native 各 **37** 项及正常退出通过。证据汇总于 `artifacts/toolbar-overview`；英文 `artifacts/ui-smoke-en-US-8a8e24dbe52d47e38824991e7eb91062`，中文 `artifacts/ui-smoke-zh-CN-60012337c943472cbdff1ac6dfef7fe7`，均含 `overview-light.png` 与实际色值 `overview-palette.json`。高对比悬停/按压使用系统窗口底色与窗口文字色，仅以系统高亮边框表达交互，避免显式子文字不跟随高亮文字的可读性问题；该最后资源调整经静态成对检查并纳入最终 Release 构建与实际启动验证，未切换用户 Windows 高对比设置。产物哈希/清理记录见 `artifacts/toolbar-overview/result.json`。版本保持 0.6.0，无 Git 提交或推送。

## 浅色 Mica 材质统一 — 2026-12-01

用户截图显示“白一块、Mica 一块”，本轮检查确认大面积浅色资源原本使用 A8/D8/C2/C6 等高 alpha 白色叠加，还带 F4F8FC/EFF4FA 蓝白 tint。现将工作区、工具栏、SFTP、监控底板、卡片、底栏、选中标签全部降为 alpha 12–60 的中性白轻叠层，让整体服从同一窗口 Mica；深色与高对比资源保持既有行为。

截图终端背景 #FAFBFD 和选区 #DCE6E9 与此前旧前端一致，但不能单靠截图命名用户实际运行版本或断言缓存是唯一根因。修复采用六个实际前端文件内容哈希派生独立 WebView origin，更新资源时不再共用旧 terminal.local 缓存；导航、消息来源及 CSP 仍限定当前终端页面。诊断记录版本、实际 EXE 路径、前端哈希和 ready revision，沿用诊断开关，不记录主机或终端文本。

应用状态消息先重置 SGR 背景和反色，再使用中性灰，避免远端 TUI 属性污染断开/错误提示；保留用户真实选区。真实 bundled xterm 回归从带红背景/反色状态验证默认背景和属性清零。原生新增全套浅色材质、当前资源 origin/revision 检查，以及真实 SSH 认证失败、修正后连接的截图。

版本保持 **0.6.0**，未提交或推送 Git。最终验证：终端 JS **23** 通过，Debug 零警告零错误；中英文 native 各 **37** 项及正常退出通过。英文 `artifacts/ui-smoke-en-US-b0170264125c42078e58893c9767874f/ui-result.json`，中文 `artifacts/ui-smoke-zh-CN-f72104f6783849b1bd22e493b7cb42ee/ui-result.json`，均含连接、认证失败、恢复连接的浅色截图及材质/资源版本信息。日志/元数据位于 `artifacts/mica-refinement`。原生新增材质检查最初误读框架资源优先级，已修正测试 lookup 后重跑通过，失败记录保留。Core/协议未改，不将历史 Core 数量当本轮新结果。最终 self-contained Release 及实际 EXE 启动通过，源码、Debug、Release 六个前端资产哈希一致，测试进程无残留。具体哈希见 `artifacts/mica-refinement/result.json`。

## 0.6.0 实机反馈修订 — 2026-12-01

按用户实测反馈，完整移除本机 CMD、PowerShell、WSL 及主界面“Open a local terminal”、侧栏与 `+` 菜单相关入口；删除 ConPTY 及其测试源码，保留历史验证证据。工作区恢复 SSH 专用定位。

字体选择改为“外观 → 界面字体”，控制原生 GUI 文本、控件、菜单与对话框，支持系统默认和 Noto Sans SC；保留图标字体与安全指纹等诊断文本的等宽字体。新设置使用 `GuiFontFamily`，旧 `TerminalFontFamily` 不再控制 SSH；旧文件仍可加载，下一次保存移除废弃字段。SSH 内容使用原 Consolas 等宽栈，字号仍由终端设置独立控制。

Light 终端让 WebView/xterm 及 WinUI 合成桥均透明，直接显示窗口的 Mica 材质；原生半透明中性白仅作加载衬底。原生回归发现外层主题已切 Light 时 WebView 仍可能保留 Dark，已改为跟随终端自身实际主题并延后同步。像素检查进一步发现网页透明但 WinUI WebView2 的 SystemVisualBridge 仍绘制 #F3F3F3；上游 `controls/dev/WebView2/WebView2.cpp` 的 GetThemeBackgroundColor / UpdateDefaultVisualBackgroundColor 独立读取 SolidBackgroundFillColorBase。因此只在终端 WebView 的局部主题资源覆盖该底色，保留高对比系统色；临时显色探针发现该跨进程合成桥透出的是窗口 Mica，并不混合 XAML 兄弟层的半白衬底；因此不再把网页 alpha=0 当作足够证据。最终像素验证终端空白区域与同一窗口外层 Mica 一致，旧 #F3F3F3 固色已消失。临时探针源码已移除，原始截图保留在测试证据目录。最终验证：Core **119**、终端 JS **22**、实际回环 SSH/SFTP/监控 **34** 全通过；Debug 零警告零错误，中英文 native 各 **37** 项及正常退出通过，self-contained Release 和实际发布 EXE 启动通过。新程序为 `x64/Release/MicaShell.exe`，版本 **0.6.0**。证据集中 `artifacts/0.6.0`；英文 `artifacts/ui-smoke-en-US-bd55575656fb4b6c8ff97185304d6c23`，中文 `artifacts/ui-smoke-zh-CN-a44855d53616407999446f4ae38c22f0`。中文测试从已保存的 Noto 偏好启动，GUI 控件和新对话框字体切换、图标字体保护、SSH 等宽及字号隔离均有断言与截图。最终像素对照记录于 `palette-pixels.json`；哈希与清理记录于 `result.json`。

历史失败保留：一次原生主机菜单超时，一次并行构建/界面活动期间焦点检查失败，独立最终复测均通过；未据此断言所有桌面激活时序无竞态。本轮未更改系统高对比设置，仅验证资源分支。用户正式配置和真实服务器未被测试使用。旧输出保留在 `x64/.previous-Release-ee3d23ef384f43abb49027af142f34c6`；未提交或推送 Git。

以下为此前审查历史，各历史记录中的本机 Shell 及终端字体家族功能不代表 0.6.0 当前行为。

## 历史：通用终端与本机 Shell 原型 — 已于 0.6.0 移除

在已通过字体、认证恢复和中性浅灰配色验证的基础上，加入本机 CMD、PowerShell 和 WSL 标签。侧栏、概览及标签栏 `+` 都可启动，已安装的 WSL 发行版进入菜单；本机终端与 SSH 可并存，共用字体、主题、输入、剪贴板及输出显示。本机标签提供启动、停止、重启、关闭，正常退出保留输出，不显示 SSH 认证、文件或监控面板，也不写入加密主机列表。Windows Shell 从用户目录启动，WSL 从 `~` 启动。

Core 抽取 `ITerminalSession`，新增 Windows ConPTY 传输。子进程先挂起、加入独立 Windows Job 后恢复；清理仅作用于本会话拥有的 Windows 进程树。输出持续读取直至 EOF，避免 `ClosePseudoConsole` 等待未排空输出造成死锁。取消、重复释放、普通退出、尾部大输出和重新启动均有真实进程回归。启动时排除父进程重定向句柄，避免终端输出绕过 ConPTY。

独立集成测试发现 Windows PowerShell 默认编码会将中文写成问号，已在两种 PowerShell 启动时初始化 UTF-8 输入、输出和管道编码，保留 profile、执行策略与信任行为。Codex 测试环境的私有 PowerShell 7 模块路径会影响 Windows PowerShell，fallback 测试仅在测试进程临时移除并恢复 `PSModulePath`；生产保持正常环境继承。CMD 编码仍遵循自身代码页。

当前最终源验证：Core **125**、JS **22**、实际 ConPTY **23**、实际回环 SSH/SFTP/监控 **34** 全通过，Debug 构建零警告零错误。证据集中在 `artifacts/local-shell`；真实本机结果为 `tools/local-shell-smoke/.runs/21c7ea0a98a64fbfa21e9eceb6d79be6/result.json`，SSH 为 `tools/ssh-smoke/.runs/0455bdd9985d4c8d8fda9162e703433e/result.json`。验证标记由 Shell 拼接生成，避免把命令回显当作执行成功。

中英文 native 各 **36** 项及正常退出均通过，包含真实本机启动按钮、三种本机 Shell 输入回传、多标签与 SSH 共存、停止/重启/普通退出保留历史及关闭。英文证据为 `artifacts/ui-smoke-en-US-e60d775547bf4368b5058acf23552e41/ui-result.json`，中文为 `artifacts/ui-smoke-zh-CN-c42af82566104cd5ab9e9252bf5c24e3/ui-result.json`，均附 `workspace-local-shells.png`。已生成 self-contained Release 并通过实际 EXE 启动检查：`x64/Release/MicaShell.exe`。上一个 Release 保留在 `x64/.previous-Release-7bcc6fc9985340fda08487cef7e90cea`，最终元数据见 `artifacts/local-shell/result.json`。

边界：WSL 脱离会话的 Linux 后台任务不在 Windows Job 完整清理保证内，不调用全局 `wsl --shutdown`；确认与提示文案只承诺结束本机终端会话。尚不能由这些测试证明所有第三方 profile 与长期全屏 TUI 兼容。版本仍为 **0.5.0**，保留此前改动，未提交或推送 Git。

## 字体无反应追查与中性配色 — 2026-11-30

用户生产配置当时为 `TerminalFontFamily=consolas`、诊断开关开启，但 `profiles/default/logs` 和 `app.log` 尚不存在。原日志仅记录异常，没有字体设置过程，因此不能从历史日志判断那次点击究竟保存了什么。源码、Debug、Release 的终端脚本 SHA256 一致，检查时没有运行中的 MicaShell。

本轮通过独立 native fixture 复现并修复：

- 字体原生下拉菜单提交期间，SelectionChanged 同步开始保存并禁用整个设置区，打断原生选项提交，UIA 报 `0x80040200`。现在先捕获最新选项，等菜单关闭后再排队保存。
- Settings 隐藏 WebView 时改变字体，xterm 的 DOM 字符测量会保留旧有效尺寸；返回终端后可能仍沿用旧尺寸。现在隐藏时仅缓存目标字体，恢复可见后再应用、测量、fit 和重绘。真实 bundled CharSizeService 测试中，修复前旧宽 8 保持不变，修复后正确变为新宽 11。
- 旧测试只读取隐藏字体测量元素，验证范围不足。本轮增加可见 `.xterm-rows`、实际平台字体（CDP）、各字体截图以及真实原生下拉菜单选择；明确本项目 xterm 使用 DOM renderer，之前的“rendered canvas”历史检查描述不够精确。

实测默认模式的英文由 Consolas、中文由 Noto fallback 渲染；System Default 的英文为 Segoe UI、中文为微软雅黑 UI；Noto 模式的样本全部由 Noto Sans SC 渲染。不能把此次发现外推为字体没有安装或桥接从未发送。

按用户选择，浅色终端由偏绿的 `#E4EAE7` 调整为低饱和中性浅灰 `#E7E8EA`，同步原生底色、xterm 和选区色。

诊断开启时新增 `Terminal font preference saved` 和 `Terminal font rendered` 记录，只包含字体选项、字体栈与字号，不包含终端文本、主机或凭据。默认诊断开关及用户配置没有改变。

最终验证：JS **22** 通过；中英文 native 各 **35** 项及正常退出通过；Debug 零警告零错误，Release 构建及实际程序启动通过。证据位于 `artifacts/font-investigation`、英文 `artifacts/ui-smoke-en-US-14e5ec7eec214daab713129125b880cd`、中文 `artifacts/ui-smoke-zh-CN-2e5bc797c322445aacc6a2a0d4a9cde6`。原生测试使用真实菜单与平台字体，已覆盖“在设置选择→返回终端”；还补充旧控件延迟提交不得覆盖导航后新选择的受控检查。该低概率调度检查没有执行旧版 mutation 红测，不作为用户实机直接根因证据。

## 实机反馈修复 — 2026-11-30

本轮针对三项实机反馈继续增量修复，保留此前工作区改动，版本号仍为 0.5.0。

1. **认证失败后的 Reconnect**：所有手动重连入口统一判断最近失败原因；密码、私钥来源/格式、私钥口令错误会打开可编辑的身份验证窗口，允许修正用户名、密码、认证方法与私钥路径。取消保留故障标签，确认后在同一标签中替换 SSH、SFTP 与监控凭据。网络错误直接重连，主机密钥拒绝继续执行原安全策略。明确勾选保存后，仅在成功连接且标签仍有效时更新保存配置；取消、关闭或主机配置已被其他操作更新时不覆盖。
2. **字体选项**：设置 → 终端新增 System Default 和 Noto Sans SC，默认 Consolas 字体栈与字号均保持不变。System Default 使用应用语言对应的 Windows UI 字体；Noto 未安装时回退到本地系统字体。本机已确认安装 Noto Sans SC。选择立即应用并重新计算终端尺寸；这两种比例字体可能影响终端表格对齐，设置中已有说明。
3. **浅色终端**：把接近纯白的 `#FAFBFD` 改为灰绿色 `#E4EAE7`，原生底色与 WebView/xterm 同步；默认文字为 `#263A36`，应用状态文字跟随终端主题色。默认文字对比度约 9.89:1，状态文字约 4.96:1。已有浅色 Mica 工作区结构保持原样。

本轮验证：Core **117** 通过，终端 JS **19** 通过，实际 SSH/SFTP 协议 **34** 通过；英文与中文原生 UI 各 **34** 项及正常退出通过。原生检查覆盖真实错误密码、缺失/无效私钥、错误加密私钥口令后的对话框修正、取消与重复点击、错误凭据不保存、正常重连不再弹框，以及实际 xterm 字体与背景。

Debug 构建为 0 警告、0 错误；真实 self-contained Release 构建及发布程序启动检查通过，更新后程序为 `x64/Release/MicaShell.exe`。旧 Release 保留在 `x64/.previous-Release-e8d5aa3ca4bc407c9c925fe099926ff8`。

证据：`artifacts/feedback-fixes/core.trx`、`terminal-tests.log`、`ssh-smoke.log`、`debug-build.log`；英文 `artifacts/ui-smoke-en-US-0c67f460c3dd48409bdf5a63a8ef4b22/ui-result.json`；中文 `artifacts/ui-smoke-zh-CN-0b3d801f9cde4d28b80ddba477091b2a/ui-result.json`。实际浅色效果与字体设置截图保存在同一 UI 目录。

以下保留此前全面 review 的范围与历史证据。

日期：2026-11-30。基线为 `248fde7`（0.5.0）及任务开始时已有的 9 个未提交文件；本轮在当前工作区上增量修改，原改动快照保存在 `artifacts/review-2026-11-30/baseline.patch`。不变更版本号，不提交或推送 Git。

## 审查分工与范围

| 工作线 | 已检查范围 | 重点 |
| --- | --- | --- |
| Core 与数据安全 | SSH 生命周期、认证、主机指纹、配置、偏好、迁移、加密保险库及测试 | 取消/重连/释放、文件完整性、并发与密钥轮换 |
| 终端与远端工作区 | WebView2/xterm 桥接、SFTP、服务器监控、协议 fixture | 输入和字节顺序、重连隔离、覆盖与取消、权限与路径 |
| App 与 UI/UX | 主窗口、设置、连接编辑、托盘、单实例、主题、本地化、原生 UI harness | 状态一致性、异步恢复、错误反馈、筛选、键盘焦点与可访问性 |
| 构建与验证 | 项目配置、发布脚本、依赖、单元/协议/原生 UI/发布检查与文档 | 可复现性、便携数据保护、测试边界 |

## 基线验证

- Core：101 通过；SSH/SFTP 协议：32 通过；单实例：9 通过。
- Debug x64：0 警告、0 错误；英文原生 UI：24 项及正常退出通过。
- JavaScript：15 通过、2 失败。两项失败是 Node VM 对象跨上下文的原型差异，并非这两项功能已经确认损坏。
- NuGet 含间接依赖的漏洞检查未报告已知漏洞，仅代表本次配置的数据源结果。
- 原生界面截图来自独立的回环 SSH fixture；未连接用户的真实服务器。

## 首批已确认问题与修复

| 优先级 | 问题及实际影响 | 修复与回归 |
| --- | --- | --- |
| P1 | 原保险库轮换先替换 key，再逐个替换敏感文件；中途失败会留下跨代密文且删除恢复材料 | 完整密文暂存后原子发布恢复意图，密钥最后提交；失败保留新一代材料并在下次访问先恢复。真实 Windows 文件占用覆盖四个失败点，新实例可恢复 |
| P2 | 先读密文、后锁住密钥解密；轮换未协调各 store 文件锁，可能用新密钥解旧密文 | 完整读取/解密共用锁，轮换遵守固定文件锁顺序；密钥身份检查使其他实例缓存失效。并发读写与轮换回归 |
| P1 | 启动输错主密码后，把同一 TextBlock 加入第二个容器，违反 WinUI 单父级规则 | 每次重试创建独立视觉元素，只保留错误文本。连续两次输错后成功及取消回归 |
| P2 | 设置保存时仍允许修改控件，但 `_saving` 丢弃新事件，显示值与磁盘值不一致 | 保存期间禁用当前设置与导航，完成后恢复。延迟保存与连续两项持久化回归 |
| P2 | 清除凭据前读取数量在异常处理外，损坏文件可能引起未处理异常 | 完整操作统一处理错误并保留原文件。使用损坏的独立测试凭据仓库验证 |
| P1 | 退出开始后，正在读取凭据的连接请求仍可恢复并创建新标签，晚于清理快照的会话会漏释放 | 连接创建及对话等待绑定窗口生命周期，确认退出后取消；延迟凭据回归验证取消后不出现新会话或提示 |
| P2 | 保险库恢复失败时，启动流程可能抛出未处理异常，空工作区还可能继续接受修改 | 加载失败保留文件并禁用主机修改和连接，显示错误及“重试”；修复恢复材料后可正常重试 |
| P2 | 动态创建的状态、头像和认证标签直接使用 Light/Dark 色板，绕过 HighContrast 资源 | 高对比度优先解析系统资源；使用桌面 UISettings 颜色事件及激活刷新，避免不受支持的事件阻断启动；验证资源选择分支，不改变系统设置 |
| P2 | 剪贴板异步读取期间发生重连或切换标签，旧粘贴可能进入新会话 | 读取绑定连接及活动代次，返回后复查状态；使用延迟文本委托及真实回环自动重连、断开、离开再返回测试，不访问系统剪贴板 |
| P1 | xterm 输出异步排队，直接 reset 无法清除仍待解析的旧 TUI 输出，新 shell 会继承旧模式 | 取消未完成控制序列并将 RIS 重置排入同一写队列。使用真实 bundled xterm 验证旧输出未排空与半截 OSC/CSI/DCS/UTF-8 |
| P1 | SFTP 以新临时文件覆盖原文件时不保留 POSIX mode bits，可使脚本失去执行位，或让 0600 文件变为更宽松权限 | 写入内容前设置暂存文件模式，仅临时增加所有者写位以兼容只读目标，发布前恢复精确模式；通过真实 SFTP 协议及 fixture 元数据验证 |
| P2 | 临时文件名在完整目标名上加长后缀，使原本合法的长文件名传输失败 | 临时名限制为最多 24 个 Unicode rune 的前缀与 GUID；长文件名协议上传/下载回归 |
| P1 | `build.ps1 -Publish` 先递归删除输出，既会丢失便携 `Data`，也会在 SDK 失败时丢失旧程序 | 全部发布和文档写入暂存目录后再提升；保留 Data/portable.flag，迁移失败回滚。其他旧文件保留在 `.previous-*` 中，绝不自动清除 |
| P2 | 两项新的 JS 回归使用跨 VM 的 strict 对象比较，结构相同也失败 | 断言比较规范化的消息数据；保留对类型、坐标、选择内容和剪贴板命令的完整验证 |

保险库恢复 manifest 只允许三个敏感文件和 `vault-key.json`；所有材料通过完整性校验后才替换。完成后先原子改名再清理，避免清理失败时重放覆盖后续编辑。清空凭据先完成恢复，防止已清凭据重新出现。

## 最终验证

| 检查 | 最终结果 | 证据 |
| --- | --- | --- |
| Core 完整单元回归 | 111 通过，0 失败 | `artifacts/review-2026-11-30/final-core.trx` |
| 终端 JS / bundled xterm | 18 通过，0 失败 | `node --test src/TerminalSsh.App/Terminal/tests/terminal.test.cjs` |
| 实际 SSH/SFTP/监控协议 | 34 通过，0 失败；仅回环通信 | `tools/ssh-smoke/.runs/c1c353899de644e1ae6ea0db24587021/result.json` |
| 单实例与进程隔离 | 9 通过 | `tools/settings-smoke/.runs/c61284a97ac14119b5ec8228e40b49a7/result.json` |
| 英文原生 UI | 31 通过，正常退出通过 | `artifacts/ui-smoke-en-US-878b535ab13a4a50855853547ad11e45/ui-result.json` |
| 中文原生 UI | 31 通过，正常退出通过 | `artifacts/ui-smoke-zh-CN-c882955c333b495f90288c071682de9b/ui-result.json` |
| Debug x64 构建 | 0 警告、0 错误 | `x64/Debug/MicaShell.exe` |
| 发布脚本 SDK 故障/冲突/回滚/重复发布 | 6 通过；独立测试目录 | `artifacts/publish-script-37835a627946428e9005f999bee756d2/result.json` |
| 真实 self-contained Release publish | 通过，旧输出已保留 | `x64/Release/MicaShell.exe` |
| 发布资产与实际 EXE 启动 | 通过，窗口保持响应 | `artifacts/publish-result.json` |

两个构建版本均为 `0.5.0+248fde7dc2f5463f70b20231af4b2f37b621c4e6`，包含本轮未提交工作区修改，版本号没有递增。旧 Release 保留于 `x64/.previous-Release-5ebb869b846d44e19a6d4677c06e261f`。

最终 UI 截图位于上述两个 UI 结果目录。已查看英文多标签浅色工作区、英文紧凑设置、中文紧凑工作区和中文紧凑设置，没有发现这些截图中的主要控件裁切；没有把它外推为 800px 最小窗宽、任意长名称或所有 DPI 均已验证。

中间验证曾捕获新增测试的资源字典匹配过宽，以及 unpackaged App 订阅 `AccessibilitySettings.HighContrastChanged` 抛出 `0x80070490` 的集成问题。前者已定位应用资源字典，后者改用 `UISettings.ColorValuesChanged` 并保留激活刷新回退；最终中英文全套重跑通过，没有放宽窗口可见性或截图断言。英文最终运行启用隔离诊断日志，其唯一异常记录为日志开关回归故意写入的 synthetic exception。

## 后续优化顺序

| 顺序 | 工作项 | 完成标准 |
| --- | --- | --- |
| 1 | 终端持续输出压力与交互预算 | 2026-12-01 已加入 SSH→xterm 的分块与解析 ACK；继续测长时吞吐、总内存、多后台标签和输入延迟，不把单块上限当作整体预算 |
| 2 | 静默断网检测与连接恢复策略 | 用仅丢弃流量、不发 FIN/RST 的 fixture 验证有界失效判断，避免误判正常空闲；分别验证终端、SFTP、监控 |
| 3 | SFTP 传输进度 | 显示已传/总量、速度和取消结果；进度节流，大文件不会淹没 UI 调度；保留原子覆盖语义 |
| 4 | 窄窗与长内容布局 | 在最小窗宽及较高 DPI 下检查长主机名、工具栏、密码操作按钮；超出时折叠次要操作并保留主要操作 |
| 5 | 现代旧配置迁移的深层校验 | 2026-12-01 已拒绝未恢复的轮换/主机事务；文件间密钥/密文关联及各字段的深层校验仍待完善，损坏时保留原目录 |
| 6 | KDF 元数据计算预算 | 对损坏的迭代次数和版本/算法字段给出有界错误，不让启动长期停在密钥计算 |
| 7 | SSH 功能扩展 | 按需要逐项设计跳板机、端口转发、多文件/目录传输；分别定义认证、取消和错误反馈后再实现 |

主机搜索已经支持名称、地址、用户名、分组；本轮补充匹配、无结果、清空恢复及保持同一活动会话的原生回归，不重复实现已有功能。

## 验证边界与操作说明

- 保险库故障验证采用真实文件占用和新实例恢复，未进行断电或存储硬件故障测试。发布提交意图后采用向前恢复：若新设了主密码，恢复后使用新密码；错误消息已明确告知。
- 同目录的多个 vault 实例在进程内协调；跨进程写入仍依赖 App 的单实例保护。
- Windows 回环 SFTP fixture 的 POSIX 权限是服务器合成并通过真实 stat/setstat/rename 协议验证的元数据；不等于证明实际 Linux 文件系统 ACL、所有权及各 SFTP 服务端行为。
- 发布脚本故障回归使用独立目录与 SDK 替身验证文件保护和回滚；另已完成真实 Release publish 与实际 EXE 启动。第二台干净机器验证尚未进行。
- 发布保留的 `x64/.previous-<Configuration>-<id>` 可能包含用户自行放入的文件，需要用户核实后手动清理。便携 Data 和 portable.flag 会移至当前有效输出，不在旧目录复制一份凭据。
- 真实 WAN 长时运行、实际系统高对比度切换、文件选择器与真实剪贴板操作仍需要相应环境验证；测试结果不外推为这些场景已通过。
