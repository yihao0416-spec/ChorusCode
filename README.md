# ChorusCode（多智能体协同与群聊桌面端）

基于 **C# / .NET 10 (WPF + WebView2 + 内嵌 ASP.NET Core + SQLite)** 构建的原生 Windows 桌面应用。参考 T3 Code 的核心多 Agent 编排机制，去掉冗余功能，专注于**本地 CLI 多 Agent 协同**与**群聊协作模式**。

## 目录结构

- `src/ChorusCode.Desktop/`：原生 WPF + WebView2 桌面端壳（暗色标题栏、原生目录选择框、内嵌 Kestrel 服务端）
- `src/AgentCollab.Server/`：后端引擎（SQLite 持久化、CLI 驱动、群聊路由器、任务委派、Git Worktree 与 SSE 推送、前端页面）
- `tests/AgentCollab.Tests/`：xUnit 单元测试

## 核心能力

- **原生桌面体验**：双击 `ChorusCode.exe` 或运行 `.\launch.ps1` 直接打开独立桌面窗口（无需手动开浏览器），数据持久化在 `%LOCALAPPDATA%\ChorusCode\data\agent-collab.db`。
- **本地 CLI 原生驱动**：自动识别 **Claude Code**、**Codex CLI**、**OpenCode**，以及基于 ACP（JSON-RPC 2.0 over stdio）的 **Kimi Code**、**CodeBuddy**、**DeepSeek Harness** 和任意自定义 ACP 智能体。
- **CLI 安装前置自检**：在智能体管理器执行 `npm` 安装/升级命令前，ChorusCode 会自动检测 Node.js 与 npm；缺失时从官方源或 npmmirror 下载经过 SHA-256 校验的 Node.js LTS 便携运行时并加入当前进程和用户 PATH，然后继续安装 CLI，无需管理员权限。
- **4 种群聊协作模式**：`@点名协作`、`全员并行`、`顺序圆桌`、`主持人调度`（支持自动 `@mention` 接力与 `MaxAutoHops` 防环上限；下拉可选 1–10 轮或自定义任意正整数轮，填 `0` 表示无限轮数）。
- **子任务委派与 Git Worktree 隔离**：支持 `<<<DELEGATE>>>` 自动派发与手动派发，支持独立分支与实时 Diff 查看。
- **上下文交接 (Handoff)**：一键将当前会话摘要交接给另一位智能体继续执行。

## 构建与启动

```powershell
cd E:\workspace\Agent\AgentCollaboration\ChorusCode
.\launch.ps1
```

首次运行或修改代码后可加 `-Rebuild`：

```powershell
.\launch.ps1 -Rebuild
```

## DeepSeek Harness

ChorusCode 会探测 PATH 中的 `dsh` 与 Windows 桌面版自带的 CLI。也可以在智能体管理器一键安装官方 `@deepseek-ai/dsh`：如果本机没有 Node.js/npm，安装流程会先自动准备 Node.js LTS（自带 npm；需要 Node.js 24.9 或以上版本），再执行官方安装命令。使用兼容 `dsh --profile acp` 的版本。

在 **设置 → 智能体管理 → DeepSeek Harness** 点 **刷新模型**，可同步本机 Harness 的 ACP 模型列表。选择模型时会保留供应商，同名模型可分别用于单聊或团队角色。若仅在 Harness 桌面版（`desktop` profile）配置了第三方供应商而 `acp` profile 未覆盖，ChorusCode 会自动通过 `--patch` 继承这些供应商配置。

已在 Harness ACP 配好供应商和凭据时，ChorusCode 的 API Key 和 Base URL 留空即可。也可以在 ChorusCode 填写并保存 DeepSeek API Key。自定义 Base URL 需兼容 DeepSeek Messages 接口。

留空 API Key 和 Base URL 时，由 Harness 读取本地 CLI 凭据或 `DEEPSEEK_API_KEY`。在 ChorusCode 配置覆盖项后，Harness 会在 ChorusCode 数据目录下使用独立的会话目录。关闭后再次打开同一会话时，如果原会话不可恢复，ChorusCode 会用保留的对话上下文新建 Harness 会话。

开启 **安全审批** 时，Harness 以只读模式启动。Harness 发出的权限请求会显示在会话中。切换审批模式后，下一轮会用最近的聊天上下文创建新的 Harness 会话。
