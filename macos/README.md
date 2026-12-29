# ChatGPTQuota for macOS

把 ChatGPT / Codex 的剩余额度做成一个常驻桌面的悬浮小窗：读取本机已登录的 ChatGPT 桌面版（内置 Codex 运行时），显示 5 小时额度与周额度、重置时间、用量历史与 HTML 报告，并附带灵感暂存笔记本。

本目录是从 Windows 版 ChatGPTQuota 1.8.0（C# / WPF）移植出的 macOS 原生实现，使用 Swift + SwiftUI / AppKit，界面与交互按 macOS 习惯重写，但数据格式（`ideas.json`、历史采样 JSON）与 HTML 报告模板沿用 Windows 版，方便互拷。

## 1. 交付物

- `ChatGPTQuota.app`（由 `build.sh` 生成，默认编译 `arm64 + x86_64` 通用二进制）
- 可移植压缩包：`dist/ChatGPTQuota-1.0.0-macOS-universal.zip`（由 `package.sh` 生成，内含 `.app` 与 `使用说明_Mac.md`）
- 用户手册：`使用说明_Mac.md`

## 2. 系统要求

- macOS 14.0 或更新（Sonoma 及以上）；Apple 芯片或 Intel 均可（通用二进制）
- 本机已安装并登录 **ChatGPT 桌面版**（`/Applications/ChatGPT.app`，其内置 `codex` CLI 提供额度接口）。也可使用独立安装并已登录的 `codex` CLI（设置里可手动选择可执行文件）
- 不需要安装 Xcode；构建只需 CommandLineTools（`swiftc`）

## 3. 构建与自测

```bash
cd macos
bash build.sh         # 生成 build/ChatGPTQuota.app（默认通用二进制，UNIVERSAL=0 可只编本机架构）
bash package.sh       # 生成 dist/ChatGPTQuota-1.0.0-macOS-universal.zip 与 .sha256
```

自测（不触碰真实用户数据，使用临时数据目录）：

```bash
CHATGPTQUOTA_DATA_DIR=/tmp/cqselftest \
  build/ChatGPTQuota.app/Contents/MacOS/ChatGPTQuota --selftest
```

开发调试参数：

| 参数 | 作用 |
|---|---|
| `--demo` | 演示模式（示例账号与 30 天模拟采样，不调用 Codex） |
| `--snapshot <png> [--snapshot-delay 秒]` | 启动后把悬浮窗渲染成 PNG 并退出（用于无屏幕录制权限时做界面验收） |
| `--snapshot-compact <png>` / `--snapshot-details <png>` | 迷你模式 / 展开详情后的截图 |
| `--snapshot-ideas <png>` | 打开灵感窗口并截图 |
| `--selftest` | 运行内置模型级自测（解析、历史、报告、灵感存储等），打印 PASS/FAIL 并以退出码表示结果 |
| `CHATGPTQUOTA_DATA_DIR=<目录>` | 覆盖数据目录（默认 `~/Library/Application Support/ChatGPTQuota`） |

## 4. 代码结构

| 文件 | 职责 |
|---|---|
| `Sources/main.swift` | 入口（`--selftest` 分支 + NSApplication） |
| `Sources/Models.swift` | 身份、额度窗口、连接错误、恢复提醒模型与格式化 |
| `Sources/Preferences.swift` | `settings.json` 偏好、数据目录 `AppPaths` |
| `Sources/CodexClient.swift` | 发现本机 Codex、app-server JSON-RPC（`initialize` / `account/read` / `account/rateLimits/read`）、响应解析 |
| `Sources/QuotaStore.swift` | 刷新节流、账号切换保护、恢复提醒、低额度通知、用量报告入口、演示数据 |
| `Sources/History.swift` | 30 天 / 45000 样本历史，按账号哈希分桶，同分钟去重、过期清理 |
| `Sources/Report.swift` + `Resources/Report.html` | 复用 Windows 版 HTML 模板，Base64 注入数据 |
| `Sources/AppCoordinator.swift` | 悬浮窗（NSWindow/NSHostingView）、菜单栏、全局快捷键、主菜单、快照诊断 |
| `Sources/WidgetView.swift` + `Theme.swift` | 悬浮窗 / 迷你 / 详情 SwiftUI 视图与主题 |
| `Sources/Ideas.swift` + `IdeasView.swift` | 灵感暂存（最多 250 条、每条 16000 字、搜索、模板、未保存提示、原子写盘） |
| `Sources/Log.swift` | 诊断日志 `app.log`（不含账号凭据） |
| `Sources/SelfTest.swift` | 模型级自测 |
| `tools/up.sh` | 把文件上传到自有 file-share 并生成分享链接（内部工具，发布包不含） |
| `tools/sample_ideas.json` | 示例灵感数据（测试用） |

## 5. 已知差异（相对 Windows 1.8.0）

- **未移植**：自动化任务中心（`ThreadClient` / `QueueEngine` / `TaskCenter`，依赖 Codex `thread/*` / `turn/*` 接口与 DPAPI 加密提示词）、3D 橙猫桌宠（Windows `PetModel` / `PetScene` 的 WPF 3D 渲染）、夜间免打扰规则。`settings.json` 中保留了 `PetMode` 等字段以兼容旧设置文件，但 macOS 界面不提供入口。
- **已移植**：悬浮窗 / 迷你模式 / 展开详情、菜单栏菜单与右键菜单、置顶与锁定、低额度提醒、恢复提醒、30 天用量历史与 HTML 报告、灵感暂存（含模板和未保存确认）、演示模式。
- 快捷键按 macOS 习惯：刷新 F5、收起 Esc、灵感全局快捷键 `⌃⌥⇧J`、灵感窗口内 `⌘S` / `⌘↩` 保存、`⌘N` 新建、`⌘F` 搜索、`F6` 专注模式。
- 签名：本机 ad-hoc 签名（无 Apple Developer ID，不能公证）。拷到别的 Mac 首次打开需右键「打开」或在「系统设置 → 隐私与安全性」点「仍要打开」；也可在终端执行 `xattr -dr com.apple.quarantine /Applications/ChatGPTQuota.app`。
