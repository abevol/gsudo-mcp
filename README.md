**English** | [简体中文](./README.zh-CN.md)

# gsudo-mcp

Controlled Windows UAC elevation MCP server for AI agents, built on .NET 10 and [gerardog/gsudo](https://github.com/gerardog/gsudo).

## Overview

Running an AI agent or terminal directly as Administrator exposes every plugin, browser tool, and subagent to High Integrity privileges. Conversely, calling raw `gsudo` inside short-lived agent shell invocations breaks `gsudo` PID-scoped credential caching and widens prompt-injection blast radius.

`gsudo-mcp` solves this by encapsulating `gsudo.exe` behind a dedicated stdio MCP server:

- **PID-scoped UAC cache**: `uac_cache_start` pins the gsudo credential cache strictly to this MCP server's `Environment.ProcessId` rather than `-p 0` and automatically revokes it on exit.
- **Explicit `uac_` tool namespace**: All tools are prefixed with `uac_` and explicitly warn against using them to bypass an AI agent's regular user sandbox.
- **Structured non-interactive execution**: `uac_run` accepts `executable` and `args[]` arrays with `UseShellExecute = false`, `--direct --disableInput --loglevel Error`, immediate stdin closure, bounded output buffers, and tree-kill timeouts.
- **Deterministic policy engine**: Hard-blocks nested `gsudo`/`sudo`, PowerShell `-EncodedCommand`, UAC/Defender registry tampering, `bcdedit /delete`, `vssadmin delete shadows`, `certutil -urlcache`, `format`/`diskpart`, and recursive permission changes on system root directories.

## Quick Start

### One-Line No-Clone Install

No `git` clone required. Downloads the verified self-contained release binary, adds it to User `PATH`, registers installed AI agent clients, and runs diagnostics:

```powershell
irm https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scripts/install.ps1 | iex
```

With custom parameters:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scripts/install.ps1))) -Client antigravity,codex -Mode strict
```

### Direct Install via Scoop

```powershell
scoop install https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scoop/gsudo-mcp.json; gsudo-mcp install
```

### Install From Local Clone

```powershell
git clone https://github.com/abevol/gsudo-mcp.git
cd gsudo-mcp
.\scripts\install.ps1
```

### Built-In Configuration CLI

If you already built or published `gsudo-mcp.exe`, manage client configurations directly with built-in subcommands:

```powershell
# Auto-detect and register in installed clients (Antigravity, Claude Code, Cursor, VS Code, Codex)
gsudo-mcp.exe install

# Preview changes without modifying any file
gsudo-mcp.exe install --client antigravity,codex --dry-run

# Print a copy-ready snippet for a specific client
gsudo-mcp.exe config --client antigravity
gsudo-mcp.exe config --client codex

# Verify gsudo.exe resolution, UAC CacheMode, and client registration status
gsudo-mcp.exe doctor

# Remove gsudo-mcp from configured clients
gsudo-mcp.exe uninstall --client all
```

Supported client identifiers for `--client`: `auto`, `all`, `antigravity`, `claude`, `cursor`, `vscode`, `codex`.

### Install as a Local .NET Global Tool

```powershell
dotnet pack src\GsudoMcp\GsudoMcp.csproj -c Release -o artifacts
dotnet tool install -g --add-source .\artifacts GsudoMcp
gsudo-mcp install
gsudo-mcp doctor
```

## Tools Reference

| Tool | Read-Only | Purpose |
| :--- | :--- | :--- |
| `uac_status` | Yes | Inspect integrity level, admin membership, `gsudo.exe` path, policy mode, and scoped UAC cache state |
| `uac_cache_start` | No | Trigger one desktop UAC prompt to start a time-bounded cache pinned strictly to this MCP server PID |
| `uac_run` | No | Run a structured command as Windows Administrator after deterministic safety policy validation |
| `uac_cache_stop` | No | Immediately close the scoped cache for this MCP server PID, or all sessions when `all=true` |

## Security Architecture

1. **No raw shell interpolation**: `uac_run` passes arguments directly via `ProcessStartInfo.ArgumentList` without invoking `cmd.exe` unless explicitly requested.
2. **Input isolation**: `--disableInput` and immediate `StandardInput.Close()` prevent hanging on interactive prompts and block keystroke injection into elevated consoles.
3. **Recommended gsudo CacheMode**: Run `gsudo config CacheMode Explicit` so regular terminals outside `gsudo-mcp` do not silently cache UAC tokens.
4. **Sanitized JSONL audit trail**: Every allowed and blocked invocation is logged to `%LOCALAPPDATA%\gsudo-mcp\audit.jsonl` with credential arguments redacted.

## Policy Modes and Environment Variables

Set `GSUDO_MCP_POLICY` to customize allowed executables and deny regexes; see [policy.example.json](./policy.example.json).

- **`guarded`**: Default mode. Allows built-in Windows diagnostics and administration tools such as `sc`, `netsh`, `fltmc`, `dism`, `reg`, `bcdedit`, `pnputil`, `icacls`, plus `extraAllowExecutables`, while enforcing all hard safety rules.
- **`strict`**: Strict allowlist mode. Allows only entries explicitly listed in `allowExecutables`, still subject to hard safety rules and `extraDenyPatterns`.

Environment variables:

- `GSUDO_PATH`: Explicit full path to `gsudo.exe`
- `GSUDO_MCP_POLICY`: Path to custom JSON policy file
- `GSUDO_MCP_MODE`: `guarded` or `strict`
- `GSUDO_MCP_AUDIT_LOG`: Audit JSONL path
- `GSUDO_MCP_MAX_CACHE_SEC`: Maximum cache idle timeout in seconds, default `600`, hard cap `1800`
- `GSUDO_MCP_MAX_TIMEOUT_SEC`: Maximum execution timeout in seconds, default `300`
- `GSUDO_MCP_MAX_OUTPUT_BYTES`: Per-stream capture cap in bytes, default `65536`

## Antigravity PreToolUse Guardrail Example

To ensure all Windows elevation flows exclusively through `gsudo-mcp` rather than raw terminal calls, configure a `PreToolUse` hook in `~/.gemini/config/hooks.json` matching `run_command` to deny naked `gsudo` or `sudo` invocations.

## Development and Testing

```powershell
dotnet build GsudoMcp.slnx -c Release
dotnet test GsudoMcp.slnx -c Release
```
