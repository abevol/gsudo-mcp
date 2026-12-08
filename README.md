# gsudo-mcp

面向 AI Agent 的受控 Windows UAC 提权 MCP Server，基于 C# / .NET 10 与 `gerardog/gsudo` 构建。

## 设计原则与安全边界

- **语义隔离**：全部工具统一采用 `uac_` 前缀（`uac_status`、`uac_cache_start`、`uac_run`、`uac_cache_stop`），并在描述中显式禁止用于绕过 AI Agent 沙箱，避免与模型常见的沙箱 `elevate` 混淆。
- **单进程 PID 缓存锚点**：编译为独立原生可执行入口 `gsudo-mcp.exe`，`uac_cache_start` 仅向本服务自身 `Environment.ProcessId` 授权缓存（`gsudo cache on -p <pid> -d <duration>`），绝不使用 `-p 0` 开放全局缓存；宿主关闭或收到退出信号时由 `CacheCleanupHostedService` 自动执行 `cache off -p <pid>` 回收凭据。
- **结构化非交互执行**：`uac_run` 接收 `executable` 与 `args[]` 数组，通过 `ProcessStartInfo.ArgumentList`（`UseShellExecute = false`）直接调用 `gsudo.exe --direct --disableInput --loglevel Error`，并在启动后立即关闭 `StandardInput`，彻底规避 Shell 注入、引号剥离与管道阻塞。
- **确定性策略引擎**：硬拦截嵌套 `gsudo`/`sudo`（封堵 `--system`、`--ti`、`-p 0`、`config` 提权绕过）、`-EncodedCommand`、修改 UAC/Defender 注册表策略键、`bcdedit /delete`、`certutil -urlcache`、`vssadmin delete shadows`、`format`/`diskpart` 与系统根目录递归改权，并输出脱敏后的 JSONL 审计日志。

## 构建、测试与发布

```powershell
cd path\to\gsudo-mcp
dotnet build -c Release
dotnet test -c Release
dotnet publish src\GsudoMcp\GsudoMcp.csproj -c Release -o publish
```

发布后生成的可执行文件位于 `<repo>\publish\gsudo-mcp.exe`。

## 接入配置示例

### Antigravity

编辑 `~/.gemini/config/mcp_config.json`：

```json
{
  "mcpServers": {
    "gsudo": {
      "command": "C:\\path\\to\\gsudo-mcp\\publish\\gsudo-mcp.exe",
      "env": {
        "GSUDO_PATH": "C:\\Users\\<USER>\\scoop\\apps\\gsudo\\current\\gsudo.exe",
        "GSUDO_MCP_MODE": "guarded"
      }
    }
  }
}
```

### Claude Code / Cursor

```json
{
  "mcpServers": {
    "gsudo": {
      "command": "C:\\path\\to\\gsudo-mcp\\publish\\gsudo-mcp.exe",
      "env": {
        "GSUDO_MCP_MODE": "guarded"
      }
    }
  }
}
```

## 搭配 Antigravity PreToolUse 护栏

建议在 `~/.gemini/config/hooks.json` 中拦截 `run_command` 里的裸 `gsudo`/`sudo` 调用，强制所有 Windows 提权收敛到 `gsudo` MCP 工具通道，并对越权参数硬拒绝。

## 策略模式与自定义配置

可通过环境变量 `GSUDO_MCP_POLICY` 指定自定义 JSON 策略文件，参考 [policy.example.json](./policy.example.json)：

- **`guarded` 模式**：默认模式。允许内置的 Windows 系统管理与诊断命令白名单（`sc`、`netsh`、`fltmc`、`dism`、`reg`、`bcdedit`、`pnputil` 等）及 `extraAllowExecutables`，同时强制执行全部硬黑名单规则。
- **`strict` 模式**：严格白名单模式。仅允许 `allowExecutables` 中显式列出的可执行文件或完整路径，且仍受硬黑名单与 `extraDenyPatterns` 约束。

常用环境变量：

- `GSUDO_PATH`：显式指定 `gsudo.exe` 绝对路径
- `GSUDO_MCP_POLICY`：自定义策略 JSON 文件路径
- `GSUDO_MCP_MODE`：`guarded` 或 `strict`
- `GSUDO_MCP_AUDIT_LOG`：JSONL 审计日志输出路径（默认 `%LOCALAPPDATA%\gsudo-mcp\audit.jsonl`）
- `GSUDO_MCP_MAX_CACHE_SEC`：缓存会话最大空闲秒数（默认 `600`，上限 `1800`）
- `GSUDO_MCP_MAX_TIMEOUT_SEC`：单次命令最大超时秒数（默认 `300`）
- `GSUDO_MCP_MAX_OUTPUT_BYTES`：单路 stdout/stderr 最大缓存字节数（默认 `65536`）
