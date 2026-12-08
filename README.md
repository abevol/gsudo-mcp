**English** | [简体中文](./README.zh-CN.md)

# gsudo-mcp

Controlled Windows UAC elevation MCP server for AI agents, built on .NET 10 and [gerardog/gsudo](https://github.com/gerardog/gsudo).

## Overview

### The Problem

- **Running the AI Agent as Administrator**: Grants every plugin, browser tool, and subagent Administrator privileges.
- **Calling native OS elevation or raw `gsudo` in Agent shells**: Breaks credential caching across short-lived shell calls, causing repeated UAC interruptions or forcing overly broad cache rules.

### The Solution

`gsudo-mcp` wraps `gsudo` behind a dedicated MCP server so agents can run Windows administrative tasks safely:

- **Least-privilege isolation**: Keeps your AI agent running as a standard user and elevates only explicitly approved operations.
- **Smooth UAC workflow**: Supports temporary, scoped elevation sessions to avoid repeated UAC popups within a task.
- **Unambiguous `uac_` tools**: Clearly distinguishes real Windows Administrator actions from regular agent sandbox elevation.
- **Built-in guardrails and auditing**: Validates commands against safety rules before execution and logs every call.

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

If you already built or published `gsudo-mcp`, manage client configurations directly with built-in subcommands:

```powershell
# Auto-detect and register in installed clients (Antigravity, Claude Code, Cursor, VS Code, Codex)
gsudo-mcp install

# Preview changes without modifying any file
gsudo-mcp install --client antigravity,codex --dry-run

# Print a copy-ready snippet for a specific client
gsudo-mcp config --client antigravity
gsudo-mcp config --client codex

# Verify gsudo.exe resolution, UAC CacheMode, and client registration status
gsudo-mcp doctor

# Remove gsudo-mcp from configured clients
gsudo-mcp uninstall --client all
```

Supported client identifiers for `--client`: `auto`, `all`, `antigravity`, `claude`, `cursor`, `vscode`, `codex`.

### Install as a Local .NET Global Tool

```powershell
dotnet pack src\GsudoMcp\GsudoMcp.csproj -c Release -o artifacts
dotnet tool install -g --add-source .\artifacts GsudoMcp
gsudo-mcp install
gsudo-mcp doctor
```

## Uninstall

### One-Line No-Clone Uninstall

Removes client entries, User `PATH`, and `%LOCALAPPDATA%\gsudo-mcp\bin`:

```powershell
irm https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scripts/uninstall.ps1 | iex
```

To also remove audit logs under `%LOCALAPPDATA%\gsudo-mcp` or preview first:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scripts/uninstall.ps1))) -PurgeData
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/abevol/gsudo-mcp/main/scripts/uninstall.ps1))) -DryRun
```

### Uninstall From Scoop

```powershell
gsudo-mcp uninstall --client all; scoop uninstall gsudo-mcp
```

### Uninstall .NET Global Tool

```powershell
gsudo-mcp uninstall --client all; dotnet tool uninstall -g GsudoMcp
```

### Remove Client Entries Only

```powershell
gsudo-mcp uninstall --client all
gsudo-mcp uninstall --client antigravity,codex
```

## Tools and Resources

| Kind | Name | Read-Only | Purpose |
| :--- | :--- | :--- | :--- |
| Tool | `uac_status` | Yes | Inspect integrity level, admin membership, `gsudo.exe` path, policy mode, and scoped UAC cache state |
| Tool | `uac_cache_start` | No | Trigger one desktop UAC prompt to start a time-bounded cache pinned strictly to this MCP server PID |
| Tool | `uac_run` | No | Run a structured command as Windows Administrator after deterministic safety policy validation |
| Tool | `uac_cache_stop` | No | Immediately close the scoped cache for this MCP server PID, or all sessions when `all=true` |
| Resource | `gsudo://policy` | Yes | Read-only JSON snapshot of the active policy mode, allowed executables, hard-blocked rules, and timeout limits |

During the MCP `initialize` handshake, the server also provides `instructions` guiding connected AI agents on when elevation is appropriate, the recommended `uac_status -> uac_cache_start -> uac_run -> uac_cache_stop` workflow, and how to inspect `gsudo://policy`.

## Security Architecture

1. **PID-scoped UAC cache**: `uac_cache_start` pins the gsudo credential cache strictly to this MCP server's `Environment.ProcessId` rather than `-p 0` and automatically revokes it via `CacheCleanupHostedService` on shutdown.
2. **Explicit `uac_` namespace**: All tools are prefixed with `uac_` and explicitly warn against using them to bypass an AI agent's regular user sandbox.
3. **Structured non-interactive execution**: `uac_run` accepts `executable` and `args[]` arrays with `UseShellExecute = false`, `ProcessStartInfo.ArgumentList`, `--direct --disableInput --loglevel Error`, immediate `StandardInput.Close()`, bounded output buffers, and full process-tree timeouts.
4. **Deterministic policy engine**: Hard-blocks nested `gsudo`/`sudo`, PowerShell `-EncodedCommand`, UAC/Defender registry tampering, `bcdedit /delete`, `vssadmin delete shadows`, `certutil -urlcache`, `format`/`diskpart`, and recursive permission changes on system root directories.
5. **Recommended gsudo CacheMode**: Run `gsudo config CacheMode Explicit` so regular terminals outside `gsudo-mcp` do not silently cache UAC tokens.
6. **Sanitized JSONL audit trail**: Every allowed and blocked invocation is logged to `%LOCALAPPDATA%\gsudo-mcp\audit.jsonl` with credential arguments redacted.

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
