# ChatGPTQuota — ChatGPT / Codex 额度悬浮窗

把本机 ChatGPT（Codex）账号的剩余额度做成一个常驻桌面的悬浮小窗：显示 **5 小时额度 / 周额度**、重置时间、用量历史与 HTML 报告，并附带 **额度恢复提醒**、**续航预估**、**灵感暂存**、**自动化任务中心**、**Codex 多模型网关** 和 **3D 橘猫桌宠**。

- Windows 版：C# / WPF，基于系统自带的 .NET Framework 4.8，`source/build.ps1` 一键重建，无需管理员权限。
- macOS 版：Swift + SwiftUI / AppKit 原生移植（已移植悬浮窗、迷你模式、详情、菜单栏、30 天用量历史与 HTML 报告、灵感暂存、演示模式；自动化任务中心、Codex 多模型与 3D 桌宠未移植）。

> 第三方公益性质工具，与 OpenAI 无关联。额度数据来自本机已登录的官方 Codex 运行时（ChatGPT 桌面版内置 CLI 或独立安装的 `codex`）。

## 下载

到仓库的 **Releases** 页面下载：

| 平台 | 文件 | 说明 |
|---|---|---|
| Windows 10/11 | `ChatGPTQuota-1.10.0-Windows-Portable.zip` | 便携包：EXE + 使用说明 + docs，解压即用 |
| Windows 10/11 | `ChatGPTQuota-1.10.0.exe` | 单文件 EXE |
| macOS 14.0+ | `ChatGPTQuota-1.0.0-macOS-universal.zip` | 通用二进制（Apple 芯片 / Intel），ad-hoc 签名，首次打开请右键 → 打开 |

## 功能概览

**额度悬浮窗**
- 通过本机 Codex App Server 读取当前登录账号的额度周期；界面只显示脱敏身份；周期到点未刷新时显示「待确认」。
- 标准 / 迷你两种模式（双击切换），悬浮显示详情（点击「详情」固定，Esc 关闭）；支持拖动、锁定位置、主题切换、隐藏到托盘。
- 顶部箭头、F5、右键菜单均可刷新。

**提醒与预估**
- 额度恢复提醒：某个周期剩余 20% 或更低且有重置时间时，可预约在重置时间重新读取额度，确认回升后弹一次本地提醒卡片。预约跨重启保留。
- 智能提醒中心：默认 50% / 20% / 5% 阈值（可自定义 1–100 的整数，最多十项），同账号 / 周期 / 阈值去重并跨重启保存；支持免打扰时段、静音低额度、模拟测试和近 30 天提醒历史。
- 续航预估：使用当前账号、工作区、额度类别、同一重置周期内近 2 小时的连续有效样本，判断按当前消耗速度是否预计能撑到重置（不是官方剩余运行时间，也不参与任务派发）。

**用量统计**
- 近 24 小时已用峰值与采样次数；HTML 报告支持 5 小时 / 24 小时 / 3 天 / 7 天 / 14 天 / 30 天及自定义起止时间，可切换额度周期、已用 / 剩余曲线、按日汇总、采样明细和 CSV 导出。
- 历史最多保留 30 天，样本保存在 `%LOCALAPPDATA%\ChatGPTQuota\history`（macOS 为 `~/Library/Application Support/ChatGPTQuota/`）。

**灵感暂存**
- 全局快捷键 `Ctrl+Alt+Shift+J`（macOS `⌃⌥⇧J`）打开；Ctrl+N 新建、Ctrl+S / Ctrl+Enter 保存、Ctrl+F 全文搜索、F6 切换专注写作 / 灵感列表。
- 上限 250 条，每条最多 16,000 个 UTF-16 代码单元；记录以明文保存在本机 `ideas.json`，请勿存敏感凭据。

**自动化任务中心（Windows）**
- 五种触发：额度恢复、指定日期时间、延迟执行、上一个任务完成后、每天定时；只有时间 / 依赖 / 额度全部满足才会派发。
- 队列串行、单实例原子写入；每次派发前核对账号、工作区、目录、线程与额度样本（超过 60 秒先刷新）；额度不足自动等待 / 续做（可设上限）。
- 默认只读权限；写入需列明限定目录；自动完成事件 / 检查交付物 / 人工复核三种验收；服务端审批请求不会自动同意，会暂停队列等人工处理。
- 执行记录位于 `%LOCALAPPDATA%\ChatGPTQuota\runs`（按月份 JSON，保留 30 天，仅脱敏摘要）；可导出当前任务的脱敏 HTML + CSV 报告。
- 提供演示模式（`演示模式.cmd`），与正式数据完全隔离，不发送真实消息。

**Codex 多模型（Windows，1.11.1 新增）**
- 悬浮窗内置一个本地网关（默认 `127.0.0.1:18790`，只监听回环地址），向 Codex 暴露名为 `codex-mux` 的 provider：选官方模型时连同 Codex 自己的登录头原样转发到 ChatGPT 后端；选自定义模型时转发到配置的上游。
- 右键菜单「Codex 多模型 → 模型配置…」可维护任意 OpenAI 兼容模型：模型 ID、上游 Base URL、API Key、协议（`responses` 直通或 `chat/completions` 桥接）、额外请求头与排序。桥接会把 Codex 的 Responses 请求（含工具调用）转成 Chat Completions，再把流式结果还原成 Responses 事件，第三方模型也能在 Codex 里调用工具。
- 「启用多模型（一键生效）」先备份 `~/.codex/config.toml` 为 `config.toml.bak-cqmux-<时间戳>`，再写入 `model_provider = "codex-mux"` 和 provider 段；「停用」还原 `model_provider` 并删除该段，不影响文件里的其他设置。改动需重启 Codex，菜单里可以直接重启。
- 模型清单保存在 `%LOCALAPPDATA%\ChatGPTQuota\models.json`（API Key 为明文），开关状态在 `mux-state.json`，请求摘要日志在 `mux.log`。
- 命令行：`ChatGPTQuota.exe --mux-enable [--port N]`、`--mux-disable`、`--mux-status`、`--mux-serve`（前台运行网关，便于排障）。
- 程序不内置任何模型：首次启用前需在「模型配置…」里自行添加至少一个模型。

**额度小宠物**
- 桌面 3D 橘白小猫（CC0 模型，见 `source/Assets/OrangeCat-LICENSE.txt`），带待机 / 走路 / 坐下 / 睡觉 / 跳舞动画；空闲时跟随鼠标横向移动，可右键切换「完全自由行走」。

完整说明见 [`使用说明.txt`](使用说明.txt)（Windows）与 [`macos/使用说明_Mac.md`](macos/使用说明_Mac.md)（macOS）。

## 环境要求

- Windows 10 / 11，系统自带 .NET Framework 4.8；本机有已登录同一 ChatGPT 账号的 Codex 运行时（ChatGPT 桌面版内置 CLI，或独立安装的 `codex` CLI：<https://developers.openai.com/codex/cli/>）。
- Codex 多模型需要本机存在 `~/.codex/config.toml`（ChatGPT / Codex 桌面版首次启动后生成）；启用时会修改该文件并自动备份，停用可还原。
- macOS 14.0 Sonoma 或更新；本机装有 ChatGPT 桌面版或已登录的 `codex` CLI。

程序自带「连接诊断」，可区分找不到程序、启动失败、版本不支持、登录状态和额度接口错误。

## 从源码构建

Windows（PowerShell）：

```powershell
cd source
.\build.ps1            # 输出 source\bin\ChatGPTQuota.exe
```

macOS：

```bash
cd macos
bash build.sh          # 生成 build/ChatGPTQuota.app（默认 arm64 + x86_64 通用二进制）
bash package.sh        # 生成 dist/ChatGPTQuota-<version>-macOS-universal.zip 与 .sha256
bash build.sh && CHATGPTQUOTA_DATA_DIR=/tmp/cqselftest build/ChatGPTQuota.app/Contents/MacOS/ChatGPTQuota --selftest
```

## 测试

`tests/` 下为各模块测试脚本（PowerShell）。多数测试使用隔离的临时目录，不会读写正式数据，也不会发起真实任务：

| 脚本 | 覆盖内容 |
|---|---|
| `Run.ps1` | 灵感编辑器 |
| `RunNotice.ps1` | 额度提醒（手动关闭、真实 60 秒计时） |
| `RunForecast.ps1` | 续航预估 |
| `RunReminders.ps1` | 提醒中心与持久去重 |
| `RunQueue.ps1` | 自动化任务核心与任务中心 / 编辑器 / 报告范围窗口 |
| `RunQueueOverview.ps1` | 悬浮窗任务概览 |
| `RunExperience.ps1` | 模拟界面入口 |
| `RunPet.ps1` | 小猫行走 |
| `RunTaskWindowRender.ps1` / `RunTaskWorkflow.ps1` | 任务窗口渲染与工作流 |
| `RunRealE2E.ps1` | 真实 Codex 端到端验证（需显式传入本机 codex.exe 与全新空目录，使用隔离队列，不读写正式队列） |
| `RunMux.ps1` | Codex 多模型配置：在临时目录验证启用 / 停用对 `config.toml` 的改写、备份、重复启用与模型读写 |

## 目录结构

```
source/     Windows 版 C# 源码、XAML、Report.html 模板、图标、构建脚本
tests/      测试脚本与测试代码
docs/       设计方案、灵感暂存与自动化任务实施方案、可交互的 HTML 用量报告示例
macos/      macOS 原生移植版（Swift / SwiftUI）源码、构建与打包脚本、使用说明_Mac.md
使用说明.txt  Windows 版完整使用说明
```

## 数据与隐私

- 设置与数据都在本机：Windows 为 `%LOCALAPPDATA%\ChatGPTQuota\`（`settings.json`、`ideas.json`、`queue.json`、`history/`、`runs/`），macOS 为 `~/Library/Application Support/ChatGPTQuota/`。
- Codex 多模型的模型清单在 `models.json`，其中 API Key 为明文；`mux.log` 只记录模型、状态码、token 数和最多 180 字符的上游错误摘要，不记录对话正文。网关只监听 `127.0.0.1`。
- 自动化任务的提示词使用当前 Windows 用户的 DPAPI 加密保存，换用户或迁移设备后需要重新确认。
- 程序不上传任何数据；归档的执行记录只保留脱敏摘要（状态、时间、额度快照），不保存完整回复与提示词原文。

## 第三方资源

- `source/Assets/OrangeCat.glb`：Vuena 的 *Free Low-Poly Animals* 中的 `animal_cat.glb`（CC0 1.0），许可与出处见 [`source/Assets/OrangeCat-LICENSE.txt`](source/Assets/OrangeCat-LICENSE.txt)。

## 许可

本项目代码以 [MIT License](LICENSE) 发布。
