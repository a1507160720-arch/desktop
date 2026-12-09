# 每日工作台 · DailyWorkDeskDesktop

本地优先的 Windows 桌面工作台。用看板管理工作和阶段，在时间轴回看进展，在文件记录查找资料，并用本机队列保存交接内容和人工回执。

## 使用

解压 Windows x64 便携包后启动 `DailyWorkDesk.exe`。打开「项目看板」新建工作，从工作卡登记阶段、结果、里程碑和资料链接。在「要求交接」将内容存入本机队列，再用「登记回执」录入实际进度。接手方是本地标签，便于筛选历史记录。

公开版首次启动无需账号。默认不开启后台归集和开机启动。需要模型协作时，可按下文配置本机连接，并在工作级绑定和授权后启用。主动点击 HTTPS 链接时，Windows 会在关联的浏览器中打开它。

工作、请求和人工反馈分别保存为 `data/events.jsonl`、`data/requests/events.jsonl` 和 `data/feedback/events.jsonl`。请求附件保存在 `data/requests/attachments/`。迁移时备份并复制整个 `data` 目录。界面上的导出仅包含工作时间轴日志，用于独立导入或审阅。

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

## Gemini 绑定与标签恢复

公开版包括 T3code 任务群聊、模型统一对话、消息折叠及复制、群聊附件及历史文件、可编辑的 Dot 须知。Codex 仅在手动选择后投递。此版本以已部署的 2026-12-08 工作台为基础，不含仅在候选版验证的功能。

工作台对话设置：对话历史的高度和宽度可调，并会记住上次的设置。公开版不附带生产数据、凭据或绑定。Dot 的 Slack 唤醒仅在配置专用 Webhook 后发 DWD-WAKE，可用 DAILY_WORK_DESK_SLACK_DOT_MEMBER 指定 Dot 成员 ID，不发送正文或附件。恢复时按绑定网址识别同一对话，确认旧页关闭后才重开。具有草稿、附件或正在输出的页面会保留，工作台中的来源入口使用受管连接。

如 WorkBuddy CLI 安装在非默认位置，可用 DAILYWORKDESK_WORKBUDDY_CLI 指向已安装入口。

准备本机 Python 3.11 或更高版本、Node.js、Playwright MCP 和已登录的日常 Chrome。使用本机 TOML 中的 `[mcp_servers.playwright_gemini]` 配置。`command` 指向你的 Node.js 可执行文件，`args` 的首项为 Playwright MCP `cli.js` 的绝对路径。日常 Chrome 模式还需要 Playwright 浏览器连接扩展，首次连接时按浏览器提示授权。可使用 `DAILY_WORK_DESK_PYTHON` 指定本机 Python。

```powershell
.\DailyWorkDesk.exe --conversation-enable '<本机 MCP 配置>' '<本机 Chrome 用户数据目录>'
```

在工作台的「绑定对话」中为当前工作设置 Gemini 原网址，再从「归集设置」连接日常 Chrome。显式使用 `--conversation-enable-startup` 可登记此安装的 Windows 开机启动项。使用 `--conversation-disable` 停用本工作区的后台归集，并移除指向此安装的启动项。账号、授权与绑定保存在本机。WorkBuddy CLI 可由系统安装信息发现，也可使用 `DAILY_WORK_DESK_WORKBUDDY_CLI` 指定安装入口。

运行 `scripts/Test-PublicSources.ps1` 可检查公开源码范围。`scripts/New-WindowsPackage.ps1` 用于重建 v0.1 离线便携包。启动检查采样核对进程树和 TCP 连接，并比较启动项。断网操作可另用演示工作区验证。

许可证为 [MIT](LICENSE)。系统组件及设计参考见 [第三方说明](THIRD_PARTY_NOTICES.md)。
