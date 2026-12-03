# 每日工作台 · DailyWorkDeskDesktop

本地优先的 Windows 桌面工作台。用看板管理工作和阶段，在时间轴回看进展，在文件记录查找资料，并用本机队列保存交接内容和人工回执。

## 使用

解压 Windows x64 便携包后启动 `DailyWorkDesk.exe`。打开「项目看板」新建工作，从工作卡登记阶段、结果、里程碑和资料链接。在「要求交接」将内容存入本机队列，再用「登记回执」录入实际进度。接手方是本地标签，便于筛选历史记录。

公开版启动时无需账号。工作区没有后台归集、开机启动、模型投递、遥测或自动更新。主动点击 HTTPS 链接时，Windows 会在关联的浏览器中打开它。

工作、请求和人工反馈分别保存为 `data/events.jsonl`、`data/requests/events.jsonl` 和 `data/feedback/events.jsonl`。请求附件保存在 `data/requests/attachments/`。迁移时备份并复制整个 `data` 目录。界面上的导出仅包含工作时间轴日志，用于独立导入或审阅。

## 演示与独立工作区

在便携包目录运行以下命令，体验合成工作和本地附件。演示数据写入 `demo-data/`。

```powershell
.\samples\New-DemoData.ps1 -Directory .
.\DailyWorkDesk.exe --demo
```

已有日志可放进一个独立的本机目录。用公开版查看生产数据前，先复制日志及所需的本地附件。保留原始工作区及连接配置。

```powershell
.\DailyWorkDesk.exe --data-dir '.\独立 工作区'
.\DailyWorkDesk.exe --data-dir '.\独立 工作区' --export '.\工作日志.jsonl'
```

## 构建与验证

需要 Windows x64、.NET Framework 4.8 和 PowerShell。构建脚本使用系统中的 C# 编译器和 WPF 程序集。

```powershell
.\build.ps1
.\verify.ps1 -DataOnly
.\verify.ps1
```

`-DataOnly` 验证 JSONL、命令行、本机队列与回执。完整回归还检查 WPF 控件，需要有桌面会话的 Windows 环境。`src/Core` 保存数据模型、JSONL 持久化和本地队列。`src/Desktop` 保存启动入口、应用服务和 WPF 界面。两者编译成一个应用程序。

打包前运行 `scripts/Test-PublicSources.ps1`。在具备桌面会话的 Windows 环境运行 `scripts/New-WindowsPackage.ps1`，会先验证回归及零配置启动，再生成 ZIP 和 SHA-256 校验文件。启动检查采样核对刷新的进程树和 TCP 连接，并比较启动项。断网操作可另用演示工作区验证。

许可证为 [MIT](LICENSE)。系统组件及设计参考见 [第三方说明](THIRD_PARTY_NOTICES.md)。
