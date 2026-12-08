[English](./README.md) | **简体中文**

# gsudo-mcp

面向 AI Agent 的受控 Windows UAC 提权 MCP Server，基于 .NET 10 与 [gerardog/gsudo](https://github.com/gerardog/gsudo) 构建。

## 概述

### 真实痛点

- **直接以管理员身份运行 AI Agent**：会让所有插件、浏览器工具和子代理都继承管理员权限，安全边界失守。
- **在 Agent Shell 中直接调用系统提权或 `gsudo`**：每次命令都运行在短生命周期进程中，导致凭据缓存无法复用，只能反复弹出 UAC 或被迫放开过高权限。

### 解决方案

`gsudo-mcp` 通过独立的 MCP 服务封装 `gsudo`，让 AI Agent 在可控边界内执行 Windows 管理任务：

- **最小权限隔离**：AI Agent 保持普通用户权限运行，仅对明确需要的操作临时提权。
- **减少重复弹窗**：支持受控的短期缓存会话，避免同一任务中反复弹出 UAC 确认框。
- **清晰的 `uac_` 命名**：与常见的 Agent 沙箱放行命令彻底区分，降低模型误触发概率。
- **内置护栏与审计**：执行前进行确定性策略校验，并记录完整操作日志。

## 快速开始

### 免克隆一行安装

无需克隆仓库，自动下载通过 SHA256 校验的自包含发布版、添加到用户 `PATH`、探测并写入已安装的 AI Agent 配置，并执行环境体检：

```powershell
irm https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scripts/install.ps1 | iex
```

带参数定制：

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scripts/install.ps1))) -Client antigravity,codex -Mode strict
```

### 通过 Scoop 直接安装

```powershell
scoop install https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scoop/gsudo-mcp.json; gsudo-mcp install
```

### 从本地仓库安装

```powershell
git clone https://github.com/abevol/gsudo-mcp.git
cd gsudo-mcp
.\scripts\install.ps1
```

### 内置配置管理命令行

发布或安装 `gsudo-mcp` 后，可直接通过内置子命令完成多客户端接入与检查，无需手动转义路径：

```powershell
# 自动检测并写入已安装的客户端配置（支持 Antigravity、Claude Code、Cursor、VS Code、Codex）
gsudo-mcp install

# 仅预览配置变更，不实际写入文件
gsudo-mcp install --client antigravity,codex --dry-run

# 打印指定客户端的可复制配置片段
gsudo-mcp config --client antigravity
gsudo-mcp config --client codex

# 检查 gsudo.exe 路径、UAC CacheMode 与各客户端接入状态
gsudo-mcp doctor

# 从已配置的客户端中移除 gsudo 条目
gsudo-mcp uninstall --client all
```

`--client` 支持：`auto`、`all`、`antigravity`、`claude`、`cursor`、`vscode`、`codex`。

### 本地打包安装为 .NET Global Tool

```powershell
dotnet pack src\GsudoMcp\GsudoMcp.csproj -c Release -o artifacts
dotnet tool install -g --add-source .\artifacts GsudoMcp
gsudo-mcp install
gsudo-mcp doctor
```

## 卸载

### 免克隆一行卸载

自动移除 AI 客户端中的 `gsudo` 配置、清理用户 `PATH` 并删除 `%LOCALAPPDATA%\gsudo-mcp\bin`：

```powershell
irm https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scripts/uninstall.ps1 | iex
```

如需连同 `%LOCALAPPDATA%\gsudo-mcp` 下的审计日志一并清理，或先预览操作：

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scripts/uninstall.ps1))) -PurgeData
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scripts/uninstall.ps1))) -DryRun
```

### 卸载 Scoop 安装版

```powershell
gsudo-mcp uninstall --client all; scoop uninstall gsudo-mcp
```

### 卸载 .NET Global Tool 版

```powershell
gsudo-mcp uninstall --client all; dotnet tool uninstall -g GsudoMcp
```

### 仅移除客户端配置

```powershell
gsudo-mcp uninstall --client all
gsudo-mcp uninstall --client antigravity,codex
```

## 工具与资源

| 类型 | 名称 | 只读 | 用途说明 |
| :--- | :--- | :--- | :--- |
| Tool | `uac_status` | 是 | 查询当前完整性级别、管理员成员身份、`gsudo.exe` 路径、策略模式与缓存状态 |
| Tool | `uac_cache_start` | 否 | 触发一次桌面 UAC 确认，开启严格绑定到本 MCP Server PID 的短期缓存会话 |
| Tool | `uac_run` | 否 | 经安全策略校验后，以 Windows 管理员权限执行结构化命令 |
| Tool | `uac_cache_stop` | 否 | 立即关闭本 MCP Server PID 绑定的缓存，或当 `all=true` 时清理全部缓存 |
| Resource | `gsudo://policy` | 是 | 只读 JSON 快照，展示当前生效策略模式、允许列表、硬拦截摘要与超时边界 |

在 MCP `initialize` 握手阶段，服务端还会自动下发 `instructions` 使用指引，向连接的 AI Agent 声明禁止用于绕过普通沙箱，并指导按 `uac_status -> uac_cache_start -> uac_run -> uac_cache_stop` 流程配合 `gsudo://policy` 执行提权操作。

## 安全架构

1. **单进程 PID 缓存锚点**：`uac_cache_start` 仅向当前 MCP Server 自身的 `Environment.ProcessId` 授权缓存而非 `-p 0`，并在服务退出时由 `CacheCleanupHostedService` 自动回收。
2. **明确的 `uac_` 工具语义**：全部工具统一以 `uac_` 开头，并在工具描述中显式禁止用于绕过 AI Agent 的普通用户沙箱。
3. **结构化非交互执行**：`uac_run` 仅接收 `executable` 与 `args[]` 参数数组，通过 `ProcessStartInfo.ArgumentList`（`UseShellExecute = false`）直接启动 `gsudo.exe --direct --disableInput --loglevel Error`，立即关闭 `StandardInput` 防止交互阻塞与按键注入，并做有界输出截断与超时杀进程树。
4. **确定性策略引擎**：硬拦截嵌套 `gsudo`/`sudo`、PowerShell `-EncodedCommand`、修改 UAC/Defender 注册表键、`bcdedit /delete`、`vssadmin delete shadows`、`certutil -urlcache`、`format`/`diskpart` 与系统根目录递归改权。
5. **建议的 gsudo 缓存模式**：推荐执行 `gsudo config CacheMode Explicit`，避免普通终端在未授权时自动保留缓存。
6. **脱敏 JSONL 审计**：每次放行与拦截均记录到 `%LOCALAPPDATA%\gsudo-mcp\audit.jsonl`，并对敏感凭据参数自动掩码。

## 策略模式与环境变量

可通过 `GSUDO_MCP_POLICY` 指定自定义 JSON 策略文件，参考 [policy.example.json](./policy.example.json)：

- **`guarded`**：默认模式。允许内置的 Windows 系统管理与诊断工具及 `extraAllowExecutables`，同时强制执行所有硬黑名单规则。
- **`strict`**：严格白名单模式。仅允许 `allowExecutables` 中显式列出的可执行文件或完整路径，并继续受硬黑名单与 `extraDenyPatterns` 约束。

环境变量：

- `GSUDO_PATH`：显式指定 `gsudo.exe` 绝对路径
- `GSUDO_MCP_POLICY`：自定义策略 JSON 文件路径
- `GSUDO_MCP_MODE`：`guarded` 或 `strict`
- `GSUDO_MCP_AUDIT_LOG`：JSONL 审计日志输出路径
- `GSUDO_MCP_MAX_CACHE_SEC`：缓存会话最大空闲秒数，默认 `600`，上限 `1800`
- `GSUDO_MCP_MAX_TIMEOUT_SEC`：单次命令最大超时秒数，默认 `300`
- `GSUDO_MCP_MAX_OUTPUT_BYTES`：单路 stdout/stderr 最大捕获字节数，默认 `65536`

## 搭配 Antigravity PreToolUse 护栏

建议在 `~/.gemini/config/hooks.json` 中针对 `run_command` 拦截裸 `gsudo` 或 `sudo` 调用，使所有 Windows 提权收敛到 `gsudo-mcp` 受控通道。

## 开发与测试

```powershell
dotnet build GsudoMcp.slnx -c Release
dotnet test GsudoMcp.slnx -c Release
```
