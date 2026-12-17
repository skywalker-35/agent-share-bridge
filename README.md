# AgentShareBridge（转发到 AI Agent）

[![Release](https://img.shields.io/github/v/release/skywalker-35/agent-share-bridge)](https://github.com/skywalker-35/agent-share-bridge/releases/latest)
[![Build](https://github.com/skywalker-35/agent-share-bridge/actions/workflows/build.yml/badge.svg)](https://github.com/skywalker-35/agent-share-bridge/actions/workflows/build.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-blue.svg)](LICENSE)
![Platform](https://img.shields.io/badge/platform-Windows%2010%2B-0078D4)
![WinUI 3](https://img.shields.io/badge/WinUI%203-MSIX-512BD4)
![.NET 8](https://img.shields.io/badge/.NET-8-512BD4)

**中文** | [English](README_EN.md)

Windows 系统分享桥：将自己注册为 Windows 系统级分享目标（Share Target），让微信 PC 4.0
「多选聊天记录 → 转发 → 转发到其他应用」以及资源管理器「右键文件 → 分享」的列表里出现本应用，
一键把聊天记录与附件交给 **OpenCode（v2）**、**Kimi Code**，或通过「仅复制」交给 **Claude Code / Codex / Cursor 等任意 AI Agent** 处理。

> **安全边界**：完全走 Windows 系统标准 `windows.shareTarget` 契约——**不 Hook 微信进程、不读微信数据库、不联网上传**，原理与系统自带转发一致，零封号风险，所有文件全程留在本地。

## 界面预览

<p align="center">
  <img src="docs/screenshots/demo.gif" width="680" alt="演示：微信转发到 AI Agent"><br>
  <sub>完整流程：微信转发 → 其他应用「转发到 AI Agent」→ 自动解压确认提示词 → 直发 OpenCode service</sub>
</p>

<br>

---

<br>

<p align="center">
  <img src="docs/screenshots/main-window.png" width="560" alt="主窗口"><br>
  <sub>主窗口：收到的内容 → 发送目标（agent / 目录 / 会话 / 模型）→ 提示词，三步确认后发送</sub>
</p>

<br>

---

<br>

<p align="center">
  <img src="docs/screenshots/model-search.png" width="560" alt="模型搜索浮出层"><br>
  <sub>会话与模型选择器：顶部搜索框即时过滤，30+ 模型也能快速定位</sub>
</p>

## 为什么做这个

日常工作里大量任务、文件、现场照片都从微信群进来，想让本地终端里的 AI Agent（OpenCode / Kimi Code 等）接着处理，过去只能手动「另存为 → 建文件夹 → 拖进终端 → 敲路径和提示词」。微信 PC 4.0 原生接入了 Windows Share Target，但 CLI 工具本身没法注册系统分享目标——于是写了这个轻量的 WinUI 3 MSIX 桥接小窗，把「转发」到「Agent 开干」压缩成一次点击。

## 原理

- 微信 PC 版 4.0 的「转发到其他应用」走 Windows 系统级 Share Target 契约，
  只有在系统里注册过分享目标的打包应用（MSIX）才会出现在列表里
  （WorkBuddy 5.5.0 就是这么接入的，Copilot 同理）。
- 本应用是一个 WinUI 3 单项目 MSIX 包，清单里声明
  `windows.shareTarget`（接受 Text 和任意文件）。
- 收到分享后：文本落成 `chat.txt`，文件（微信发的是 zip）自动解压。
  微信 ZIP 里的 `聊天记录.txt` 如果只包含发送人、时间和附件索引，则不解压；
  一旦出现真实聊天文字就完整保留。过滤后没有任何有效内容时直接提示并阻止发送。
  全部内容存到 `%USERPROFILE%\AgentShares\<时间戳>\`（不能用 AppData——
  MSIX 打包进程的 AppData 写入会被虚拟化到 Packages 私有目录，
  非打包的 agent CLI 进程看不到），
  弹出小窗确认工作目录与提示词、选 Agent，点「发送」。
- 分享激活进程只负责落盘，收尾即退出；确认窗口由独立的桌面进程显示，
  不受 Share Host 生命周期约束（避免被系统回收导致窗口一闪就消失）。

### OpenCode 通道（v2 service API 直发）

> 需要 **OpenCode v2**（带常驻后台 `opencode service` 的版本）；如果你在使用 v1 或其他 Agent，可先使用窗口左下角的「仅复制」按钮。

opencode v2 的默认形态是常驻后台服务（`opencode service`），TUI/CLI 都默认
连它。本应用走 API 直发，不再拉终端跑 CLI：

1. 发现服务：读 `~\.local\state\opencode\service.json`（url + Basic 认证密码），
   `GET /api/info` 健康检查；没在运行就自动 `opencode service start` 并轮询就绪
2. 列会话：`GET /api/session?archived=false&parentID=null`（客户端按工作目录
   规范化过滤，含 busy/idle 状态——下拉框里紫色暂停图标表示 agent 正在执行、绿色对勾图标表示空闲）
3. 列模型：`GET /api/model` + `/api/model/default`（enabled 过滤、默认模型标注）
4. 发送：新会话 `POST /api/session`（标题/工作目录/模型一次带齐）→
   `POST /api/session/{id}/prompt`；已有会话可先 `POST …/model` 切模型
5. 「自动批准权限」：新会话创建时带
   `permissions: [{action:"*", resource:"*", effect:"allow"}]`（对应 CLI `--auto`），
   服务端不认时自动降级为默认权限重发
6. 「发送后打开会话窗口」：勾选后弹 Windows Terminal 执行
   `opencode --server <url> -s <ses_id>`，直连该会话看 agent 执行、随时接力

### Kimi 通道（CLI 拉终端）

kimi 没有 service API，保持 CLI 两段式：先 `kimi -p <prompt> -S <id>` 出第一轮
回答，再 `kimi -S <id>` 接回同一会话进入交互模式。会话列表直读
`KIMI_CODE_HOME` 下 `sessions/wd_*/session_*/state.json`（毫秒级），
模型列表解析 `config.toml`。

### 其他 Agent（Claude Code / Codex / Cursor 等）

点窗口左下角「**仅复制**」，本应用会自动完成解压、过滤冗余索引并把渲染好的提示词（含本地路径与勾选文件清单）写入剪贴板，直接粘贴进任意正在运行的 AI Agent 会话即可。欢迎到 [Discussions](https://github.com/skywalker-35/agent-share-bridge/discussions) 投票你想优先原生接入的 Agent。

## 下载安装（免构建）

从 [Releases](https://github.com/skywalker-35/agent-share-bridge/releases/latest)
下载最新版的 `.msix` 和 `.cer`。MSIX 旁加载要求签名证书被系统信任，
首次安装先导入证书（管理员 PowerShell）：

```powershell
Import-Certificate -FilePath .\AgentShareBridge_<版本>_x64.cer -CertStoreLocation Cert:\LocalMachine\TrustedPeople
Add-AppxPackage .\AgentShareBridge_<版本>_x64.msix
```

之后升级新版本直接装 msix 即可（同一证书签名，无需重复导入）。

> **为什么需要导入 `.cer`？安全吗？**
> - Windows 要求所有 MSIX 包具备可信任签名。导入到 `LocalMachine\TrustedPeople` **仅**用于验证对应 MSIX 安装包的代码签名，**不会**进入「受信任的根证书颁发机构（Root）」，不影响浏览器 HTTPS 或系统网络证书链。
> - 仓库启用了 [GitHub Actions CI](https://github.com/skywalker-35/agent-share-bridge/actions/workflows/build.yml) 公开构建验证，每个 Release 均附 `SHA256SUMS.txt`。如果你不希望信任第三方自签名证书，可直接按下一节用源码在本机生成属于你自己的证书并编译安装（约 1 分钟）。

## 构建与安装

需要：Windows 10 17763+、.NET 8 SDK、Windows SDK 10.0.22621+（自带 makeappx
和 signtool）。

```powershell
# 管理员 PowerShell（首次需要把自签名证书导入「受信任人」）
pwsh -ExecutionPolicy Bypass -File scripts\build-and-install.ps1
```

脚本做的事：建/复用 `CN=AgentShareBridge` 自签名证书 → 导入
`LocalMachine\TrustedPeople` → `dotnet publish` 出 MSIX → 覆盖安装。

说明：

- MSIX 旁加载要求包必须签名且签名证书被系统信任，所以首次构建需要管理员
  权限导入证书；之后重复构建复用同一证书，普通权限即可。
- 证书只存在你本机的证书存储里，pfx 文件在构建时临时导出到 `build/`
  （已被 `.gitignore` 排除），口令每次构建随机生成，无需记忆。
- 可选参数：`-SkipInstall`（只构建不安装）、`-PfxPassword <口令>`（固定
  pfx 口令）、`-NugetPackages <目录>`（自定义 NuGet 缓存目录）。
- 没有管理员权限时可试 `scripts\sign-and-install-user.ps1`（证书放
  `CurrentUser\TrustedPeople` 的用户态试验方案；部分 Windows 默认策略下可能仍需管理员权限）。

## 使用

1. 微信电脑版多选聊天记录 → 转发 → 转发到其他应用 → 「转发到 AI Agent」（也可在资源管理器右键任意文件 → 分享）
2. 文件列表显示大小，支持全选/全不选，并汇总已选数量与总大小。
   有真实聊天文字时使用聊天总结提示词，纯附件时自动切换附件提示词。
3. 弹出窗口里可改「工作目录」（默认分享目录，可填项目路径，会记住上次选择）、
   选「目标会话」（opencode 走 service API 实时列出该目录会话；kimi 直读
   state.json）和「模型」，提示词支持 `{dir}` = 分享目录、
   `{files}` = 逐行相对路径清单（解压出来的文件带 `_extracted` 子目录层级，
   agent 拼上 `{dir}` 即可直接读）
4. opencode 专属选项：「发送后打开会话窗口」「自动批准权限（仅新会话）」
5. 点「发送」：opencode 直发 service（agent 立即开跑，开着的 TUI 能实时看到；
   勾了弹窗选项则自动打开该会话）；kimi 拉终端出第一轮回答后进交互模式。
   实际发送内容同时留存为 `prompt.txt`。
6. 发送期间「发送」按钮下方显示进度（转圈 + 连接 service → 创建会话 → 投递任务），
   超过 2 秒未完成时补充原因说明；「工作目录不存在」「请至少勾选一个文件」
   这类校验提示也显示在那里。发送成功后显示「已发送 ✓」并自动关闭窗口。

选择记录保存在 `%USERPROFILE%\.agent-share-bridge.json`
（含 `LastOpenTui`/`LastAutoApprove`）。

卸载：

```powershell
Get-AppxPackage -Name AgentShareBridge | Remove-AppxPackage
```

## 自动清理

`%USERPROFILE%\AgentShares\` 下超过 **7 天**的分享目录会在每次转发时自动删除
（目录只在转发时增长，所以"使用时清理"等价于定期清理，无需计划任务）。
保留天数是 `App.xaml.cs` 里的 `retentionDays` 常量，改完重新跑构建脚本即可。

## 参考

- 实现模式参考 [felipec84/SimpleMailShareHelper](https://github.com/felipec84/SimpleMailShareHelper)
  （WinUI 3 单项目 MSIX + Share Target 转发给 Thunderbird）
- [Microsoft Learn：在应用中接收共享内容](https://learn.microsoft.com/zh-cn/windows/apps/develop/windows-integration/integrate-sharesheet-receive)

## 许可证

[MIT](LICENSE)
