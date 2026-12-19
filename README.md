# 每日工作台 · DailyWorkDeskDesktop

Windows x64 桌面工作台。每个工作有独立的 T3code 群聊、成员绑定、知识库和历史记录。数据保存在本机。以下步骤适用于 v0.4.0。

## 安装与启动

### 直接使用 Windows 便携包

1. 在 [v0.4.0 发布页](https://github.com/a1507160720-arch/desktop/releases/tag/v0.4.0) 下载 `DailyWorkDeskDesktop-v0.4.0-win-x64.zip` 和同名的 `.sha256` 校验文件。需要 Windows x64 和 .NET Framework 4.8。
2. 在下载目录打开 PowerShell，核对压缩包。两行输出的散列值应一致。

   ```powershell
   Get-FileHash .\DailyWorkDeskDesktop-v0.4.0-win-x64.zip -Algorithm SHA256
   Get-Content .\DailyWorkDeskDesktop-v0.4.0-win-x64.zip.sha256
   ```
3. 将 ZIP 解压到有写入权限的文件夹，再双击 `DailyWorkDesk.exe`。GitHub 自动生成的 Source code 压缩包只包含源码。

### 从旧版升级

1. 另存重要草稿，检查排队中的消息和在途回执，再退出旧版窗口。关闭窗口后，后台进程可能仍在运行。
2. 如果启用过后台，先停用旧安装的开机启动。支持停用命令的版本可在旧目录运行 `.\DailyWorkDesk.exe --conversation-disable`。v0.3.0 未提供该命令，如后台仍在运行，保存所有工作后注销 Windows 并重新登录。确认旧目录的工作台进程已退出。
3. 备份旧程序和整个 `data` 目录。将 ZIP 解压到独立目录，把备份中的 `data` 复制到新程序旁。**首次打开新版前**，在新目录运行 `.\DailyWorkDesk.exe --conversation-disable`，清除副本中可能保留的后台启用标记。
4. 打开新版，核对工作、绑定和未决请求。确认没有重复投递后，再按需启用新目录的后台归集。保留备份，避免在新旧安装中同时处理同一批消息。

### 从源码构建

在可写目录检出对应的发布标签，使用 Windows PowerShell 或 PowerShell 7 构建。

```powershell
git clone --branch v0.4.0 https://github.com/a1507160720-arch/desktop.git
Set-Location desktop
.\build.ps1
.\DailyWorkDesk.exe
```

公开版首次启动无需账号。默认不开启后台归集和开机启动。需要模型协作时，可按下文配置本机连接，并在工作级绑定和授权后启用。主动点击 HTTPS 链接时，Windows 会在关联的浏览器中打开它。

工作、请求和人工反馈分别保存为 `data/events.jsonl`、`data/requests/events.jsonl` 和 `data/feedback/events.jsonl`。请求附件保存在 `data/requests/attachments/`。迁移时备份并复制整个 `data` 目录。界面上的导出仅包含工作时间轴日志，用于独立导入或审阅。

## 从 T3code 开始

打开工作台后，左上角的 **T3code** 直接进入群聊。一个工作对应一个群。先选工作，再绑定成员，最后核对收件人。工作空间默认收起，左侧上方选群聊，下方查看成员和知识库。拖动右边界可调整整栏宽度，拖动中间的横线可调整上下比例。红色数字代表未读消息，悬停可查看完整群名。点 T3code 旁的箭头展开工作空间，收起后保留当前群和草稿。工作助手和 Dot 不再占用主导航。

### 第一次使用

1. 点顶栏的「＋ 添加工作」。已有工作可直接在群聊选择器中切换。输入工作名称并点「添加工作」。工作台会尝试准备四个主对话，可能触发本机助手创建会话。等待结果后核对群名和已有绑定，缺少的再手动补齐。
2. 在成员区点「按成员绑定对话」。先看左侧成员名和服务名，区分本工作的主对话与另外建立的独立成员。主对话使用下表中的原始链接或编号，点「保存绑定」。
3. 本机对话用「打开对话」核对标题与最近的消息。网页对话用「打开原对话」检查账号和地址。若需检查浏览器连接，点「核对或恢复原对话」。绑定成功只说明目标已保存，成员状态不代表在线或已收到消息。
4. 回到群里，点收件人或输入 `@` 选择成员。确认群名、成员、正文和附件后再点发送。**群消息会同步给 Dot 管理员**，只希望交给一个对话的私密内容请直接在相应客户端处理。发送后按成员查看回执。只看到登记或排队时，请先查看原对话，避免重复发送。

| 成员 | 如何取得正确的目标 | 核对重点 |
| --- | --- | --- |
| Codex 主对话 | 在本机 Codex 打开该工作的对话，复制 `codex://threads/<对话编号>` 或填写对话编号 | 用专属线程，核对项目、标题和末条消息。不要填工作编号 |
| WorkBuddy | 在 WorkBuddy 打开原对话，使用 `workbuddy://chat/<会话编号>` 或会话编号 | 同一台电脑已登录对应账号，链接可以打开原会话 |
| Gemini | 登录 Chrome，在该工作对应的对话复制地址栏里的 `https://gemini.google.com/app/<对话编号>` | 需有具体对话编号，首页和分享页不能定位原对话 |
| DeepSeek | 登录网页版，从历史记录打开原对话，复制 `https://chat.deepseek.com/a/chat/s/<会话编号>` | 使用原会话页，核对当前账号和历史内容 |

### 给同一工作增加不同角色

点成员区的「＋」新建 bot，或展开工作空间进入「AI 队友」。先核对所属工作，再选服务、昵称和职责。需要在群里点名时选择加入群聊。每位独立成员使用各自的对话，主对话保持原绑定。

- **Codex 独立成员**可以在支持的环境下选「自动新建并绑定对话」。已有专属线程时，打开「按成员绑定对话」，选独立成员，点「选择已有对话」，选中正确线程后点「保存绑定」。
- **网页独立成员**粘贴各自的原对话网址并保存。点「核对成员绑定」只检查已存配置，需要核实网页内容时另点「打开原对话」。
- **换绑前**先核对待发送项，确认新旧目标。成员重名时同时核对服务名、职责和目标链接。成员不可选时检查是否加入本群、链接是否已保存、本机服务是否可用。

### 读消息、看监控和拖文件

- 切群时先核对标题，等「正在核对成员」消失再选收件人。切回原群可继续编辑草稿。退出程序前另存重要草稿。
- 点顶栏「群监控」查看当前群的记录、未读提示与设置。展开工作空间后，入口随 T3code 移到左栏。展开一条记录查看分派和回执，可从记录回到原帖。切群会关闭面板。
- 从「任务知识库」的最近文件或「管理知识库」的文件列表，把文件卡拖到**同一群**的输入框。单击卡片查看文件。拖入只会添加草稿附件，请核对文件版本后手动发送。若无法拖动，先保存或撤销未发布的编辑，再确认群名、文件状态与重复附件。

## 连接与故障排查

| 现象 | 先检查什么 |
| --- | --- |
| 只有群名，成员还不能点选 | 核对是否运行了演示模式，确认成员归属、客户端登录状态与当前工作绑定。自动创建不成功时可手动补绑 |
| 网页能打开，收不到新回复 | 确认在同一 Chrome 配置中登录，按下文启用后台归集。检查绑定的是具体会话，区分登录提示和仍在生成 |
| 同一服务有多位成员 | 展开「按成员绑定对话」，逐个核对原页。不要把不同角色都绑到同一个对话 |
| 文件拖入没有变化 | 将知识库窗口移到输入框上方。确保当前群与知识库标题一致，文件已发布且尚未在草稿中 |
| 需要迁移或协助排查 | 退出程序后备份完整数据目录。提交问题只提供系统版本、构建提交、脱敏步骤和错误提示，勿上传工作数据、原对话链接、登录信息或密钥 |

## 代码入口

| 功能 | 接口与职责 |
| --- | --- |
| [群聊](src/Workbench/MainWindow.TaskGroup.cs) | 读取所选工作的快照，切群时作废旧请求，按群保留阅读位置和草稿 |
| [成员绑定](src/Workbench/WorkBindings.cs) | 校验并规范化原对话目标。[收件规则](src/Workbench/TaskGroupAudience.cs)汇总点名成员和管理员，登记前核对目标 |
| [群监控](src/Workbench/GroupMonitorFeed.cs) | 按原帖组织通知和交办。[侧栏](src/Workbench/MainWindow.MonitorSidebar.cs)只显示当前群的分组与未读数，打开不自动标为已读 |
| [知识库拖放](src/Workbench/MainWindow.KnowledgeDrag.cs) | 核对群和草稿版本，固定文件版本，添加到当前草稿。拒绝跨群、失效和重复文件 |
| [后台归集](src/Workbench/ConversationWorker.cs) | 通过当前工作区的启用标记决定是否运行。公开版不带私人安装的专用中继 |

## 演示与独立工作区

在便携包目录运行以下命令，体验合成工作和本地附件。演示数据写入 `demo-data/`。

```powershell
.\samples\New-DemoData.ps1 -Directory .
.\DailyWorkDesk.exe --demo
```

离线版可指定独立的本机数据目录。用公开版查看生产数据前，先复制日志及所需的本地附件。保留原始工作区及连接配置。

```powershell
.\build.ps1 -Offline -OutputPath '.\DailyWorkDesk-Offline.exe'
.\DailyWorkDesk-Offline.exe --data-dir '.\独立 工作区'
.\DailyWorkDesk-Offline.exe --data-dir '.\独立 工作区' --export '.\工作日志.jsonl'
```

## 构建与验证

需要 Windows x64、.NET Framework 4.8 和 PowerShell。构建脚本使用系统中的 C# 编译器和 WPF 程序集。

```powershell
.\build.ps1
.\verify.ps1 -DataOnly
.\verify.ps1
.\scripts\Verify-Workbench.ps1
```

默认构建同步生产版的工作台，包括浏览器协作、绑定对话和来源链接入口。`-Offline` 可构建 v0.1 的本地交接界面。`verify.ps1` 验证离线版，`-DataOnly` 只运行数据与命令行回归。`Verify-Workbench.ps1` 构建新版，并使用 Python 3.11 或更高版本验证 Gemini 标签恢复。`-DesktopSmoke` 额外检查全新工作区的启动行为，需要 Windows 桌面会话。

## 网页对话与后台归集

Codex 需在本机安装并登录。群聊按收件人选择投递。网页模型需要登录后的浏览器连接，公开版不提供账号、凭据或预置对话。

工作台对话设置：对话历史的高度和宽度可调，并会记住上次的设置。公开版不附带生产数据、凭据或绑定。Dot 的 Slack 唤醒仅在配置专用 Webhook 后发 DWD-WAKE，可用 DAILY_WORK_DESK_SLACK_DOT_MEMBER 指定 Dot 成员 ID，不发送正文或附件。恢复时按绑定网址识别同一对话，确认旧页关闭后才重开。具有草稿、附件或正在输出的页面会保留，工作台中的来源入口使用受管连接。

工作台通常从系统注册的 WorkBuddy 安装目录查找 CLI。需要自定义时，将 `DAILYWORKDESK_WORKBUDDY_CLI` 指向 CLI 入口脚本，并确保系统 Node.js 位于 `%ProgramFiles%\nodejs\node.exe`。

准备本机 Python 3.11 或更高版本、Node.js、Playwright MCP 和已登录的日常 Chrome。使用本机 TOML 中的 `[mcp_servers.playwright_gemini]` 配置。`command` 指向你的 Node.js 可执行文件，`args` 的首项为 Playwright MCP `cli.js` 的绝对路径。日常 Chrome 模式还需要 Playwright 浏览器连接扩展，首次连接时按浏览器提示授权。可使用 `DAILY_WORK_DESK_PYTHON` 指定本机 Python。

```powershell
.\DailyWorkDesk.exe --conversation-enable '<本机 MCP 配置>' '<本机 Chrome 用户数据目录>'
```

在工作台的「绑定对话」中为当前工作设置 Gemini 原网址，再从「归集设置」连接日常 Chrome。显式使用 `--conversation-enable-startup` 可登记此安装的 Windows 开机启动项。使用 `--conversation-disable` 停用本工作区的后台归集，并移除指向此安装的启动项。账号、授权与绑定保存在本机。

运行 `scripts/Test-PublicSources.ps1` 可检查公开源码范围。`scripts/New-WindowsPackage.ps1` 在 `dist` 中生成 Windows 便携包和 SHA-256 校验文件。默认在独立目录启动程序，采样检查子进程、外部 TCP 连接和启动项。已有工作台窗口时，使用 `-CommandLineOnly` 只核对空工作区读取和启动项，桌面启动检查由 GitHub 的 Windows 环境执行。

许可证为 [MIT](LICENSE)。系统组件及设计参考见 [第三方说明](THIRD_PARTY_NOTICES.md)。
