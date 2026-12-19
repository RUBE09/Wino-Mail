# Agent Mail 使用指南

Agent Mail 是基于 Wino Mail 源码构建的 Windows 邮件客户端。本指南适用于仓库中的独立 Debug 身份 `AgentWork.AgentMail.Debug`。

## 环境与启动

- Windows 11
- .NET SDK 11.0.100 或兼容的更新补丁版本
- WinApp CLI 0.7 或更高版本
- Windows 开发者模式

开发者模式在 Windows 设置的「系统 → 开发者选项」中开启。

在 PowerShell 7 的仓库根目录运行：

```powershell
./scripts/development/windows/Run-AgentMail.ps1
```

该脚本以 Debug、x64 编译并启动独立的 Agent Mail 包。第一次构建需还原 NuGet 包。

启动前脚本会按 `src/Wino.Mail.WinUI/release-profile.Debug.json` 校验生成的清单包名和发布者，并检查已注册的同名包：发布者不一致、非开发模式或已签名的注册会被拒绝。若 Agent Mail 或其通知、小组件宿主仍在运行，脚本不会强制结束这些进程，而是提示先手动关闭后重试。

Agent Mail 不连接 Wino 在线中继，也不加载 Wino 账户或 Wino Intelligence 设置页；邮件按本地定时任务直接与邮箱服务商同步。Debug 自用构建不限制邮箱账户数量；邮箱容量仍由邮箱服务商决定，已缓存邮件占用本机磁盘空间。

## 添加邮箱

在欢迎页选择「开始添加账户」，输入邮箱地址并按界面引导登录。客户端已包含 QQ Mail、Foxmail、163 邮箱的 IMAP/SMTP 服务器预设。

- QQ 和 163 通常需要先在邮箱网页版设置中开启 IMAP/SMTP，再使用生成的授权码登录。
- Gmail、Outlook 和支持的组织账户可以选择浏览器 OAuth 登录。
- Gmail / Google Workspace 的浏览器 OAuth 登录需要浏览器和应用都能访问 Google 的授权、令牌、个人资料（profile）和 Gmail API 端点。在 Google 被屏蔽的网络中，请使用可用的系统代理或 VPN，或改用可用的 IMAP 邮箱服务商。
- 企业或自定义邮箱可以手动填写 IMAP/SMTP 服务器、端口和加密方式，具体参数由邮箱管理员提供。

账户可在侧栏切换。邮件和设置存储在当前用户的 Agent Mail 包数据目录中。

## 自动化工作台

工作台包含规则筛选、分类建议和附件归档。邮件正文不会用于规则匹配或确定性分类，分类只检查主题。

规则的定时执行默认关闭。只有保存并启用自动运行规则时，客户端才会在邮件窗口运行且未锁定期间，每五分钟检查各邮箱最近同步的 500 封收件邮件，并为匹配邮件创建本地待办。待办操作不修改服务器上的邮件。规则、待办和最近 50 条操作记录保存在包的 `LocalState\agent-automation-state.json`。

分类建议按主题关键字在本机生成。预览不修改服务器邮件。用户可以调整类别、勾选建议，然后明确确认创建本地待办。

附件归档可预览本机已缓存邮件中的 PDF、DOCX、XLSX 和 CSV 附件。预览只显示计数，选择目录并点击导出才会写入文件。重复文件会被跳过，现有文件不会被覆盖。独立脚本默认仅预演并输出计数；写入文件须同时指定 `--apply` 与 `--destination`。参见：

```powershell
python ./scripts/development/windows/Export-AgentMailAttachments.py --help
```

## 备份与恢复

应用运行时不要备份。关闭 Agent Mail 后执行：

```powershell
./scripts/development/windows/Backup-AgentMail.ps1 -DestinationDirectory D:\AgentMailBackups
```

密钥凭据目录 `secure` 不进入备份。自动化规则、待办和执行记录以 JSON 形式随其他白名单文件备份，不包含密钥；如果你在分类或规则中写入个人信息，应相应保护备份文件。

恢复时指定一个**尚不存在**的新目标目录进行检查：

```powershell
./scripts/development/windows/Restore-AgentMail.ps1 `
  -SnapshotDirectory D:\AgentMailBackups\AgentMail-Backup-时间戳-编号 `
  -DestinationDirectory D:\AgentMailRestoreReview
```

脚本校验快照清单和 SHA-256 后，恢复到新的本地目录。它不会直接覆盖正在运行的客户端数据。应用数据库备份文件本身不加密，妥善保护备份目标。

## 离线回归验证

仓库保留了不连接邮箱、不读取账户数据的离线探针，覆盖带引号搜索词和联系人解析、主别名与非主别名的发件人名称、Gmail 资料地址回退、附件归档安全，以及自动化规则、去重、历史限制和确定性分类：

```powershell
pwsh -NoProfile -File .\scripts\development\windows\validation\run-agentmail-probes.ps1
```

每个断言通过时输出 `PASS`；任一探针失败都会返回非零退出码。

## 项目和许可证

自用分支维护在 <https://github.com/RUBE09/Wino-Mail>，上游项目为 `bkaankose/Wino-Mail`。仓库采用 GPLv3。私用构建可在本机进行；发布修改版时应遵守该许可证对源码提供等义务。
