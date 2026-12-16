# Usage data sources

| Provider | Source | Fields |
| --- | --- | --- |
| Codex | OMP in an already running WSL distribution when available; direct Windows [Codex App Server](https://learn.chatgpt.com/docs/app-server) fallback | Reported quota windows, percentage remaining, reset times, extra credit balance and free reset count. The free reset date is the earliest expiry in the returned credit details. Some accounts report a weekly window only. |
| Google Antigravity | [Antigravity CLI](https://antigravity.google/docs/cli/commands/usage/) via `agy usage --json` | Model-group quotas and reset times. Disabled windows appear as disabled, including when the weekly limit makes a five-hour window inapplicable. AI Premium credits are visible separately in Antigravity's [interactive credits panel](https://antigravity.google/docs/cli/commands/credits/). |
| Claude | OMP in an already running WSL distribution when available; Windows [Claude Code status line](https://code.claude.com/docs/en/statusline) fallback | OMP reports subscription windows and reset times, including model-specific limits and expiry such as Claude Fable. The status line supplies only standard subscription windows. Claude Code's [interactive usage panel](https://code.claude.com/docs/en/costs#check-your-usage-credits-spend) shows consumer usage credit spend when enabled. |
| DeepSeek | [DeepSeek API balance](https://api-docs.deepseek.com/api/get-user-balance/) | Total, granted and topped-up funds by currency. The granted balance aggregates unexpired grants. Individual expiry dates and quota windows are absent from the response. |

## Connections

The dashboard prefers the existing OMP installation in an already running WSL distribution for Claude and Codex. A single `omp usage` read can return Claude Fable limits and expiry plus Codex quota windows, reset times, and credit details. If OMP is unavailable, Codex uses the direct Windows Codex App Server fallback and Claude can use its optional Windows status-line snapshot. Each CLI manages its own sign-in; the accounts do not need to match. Antigravity requires `agy.exe` 1.5.22 or later and a Google account sign-in. The Windows CLIs can be found on PATH or in their standard per-user installation locations.

The Windows Claude status-line fallback is opt-in in **Settings > Connections**. It requires activity in a connected Claude Code session and supplies only the standard subscription windows; it does not include OMP's model-specific Fable limits or expiry. To connect a single session, put the following in a separate JSON settings file. Replace the example path with your built executable path and start Claude Code with `claude --settings <path-to-json-file>`. To connect future sessions, use the dashboard's Claude connection control.

```json
{
  "statusLine": {
    "type": "command",
    "command": "C:/path/to/ai-usage/bin/AiUsage.exe --claude-status"
  }
}
```

Use forward slashes in the executable path. For paths containing spaces, double-quote the executable path inside the command and escape those quotes in the JSON string. Claude Code supplies the first quota snapshot after an eligible API response. The dashboard reads that snapshot locally from `%LOCALAPPDATA%\AiUsage\claude-status.json`. The hook stores only the timestamp and supported quota fields, and the dashboard drops expired windows. When the source omits a reset time, the respective cache limits are five hours and seven days.

DeepSeek uses `DEEPSEEK_API_KEY` from the dashboard process environment, or the key saved through the dashboard's DeepSeek connection control. The adapter sends the key only to `https://api.deepseek.com/user/balance`. The balance client uses TLS 1.2 with normal Windows certificate validation and does not follow redirects. This client requires [.NET Framework 4.7.2 or later](https://learn.microsoft.com/en-us/dotnet/framework/whats-new/#net-framework-472).

Hover over the status on the DeepSeek card for details. For a TLS or certificate error, check Windows updates, the system clock, and your proxy settings. For a network error or timeout, check your connection and retry. If DeepSeek rejects the API key (HTTP 401), check the key in Connections or the value of `DEEPSEEK_API_KEY` if set. If DeepSeek denies access (HTTP 403), check your DeepSeek account and API access.

## Verification

The Windows Framework64 compiler built the adapters with C# 5. Codex CLI 0.178.0 and Antigravity CLI 1.5.32 both returned live quota data and exited without leaving new provider processes. A stalled CLI test also exited after the timeout without leaving a process behind. A redirected Windows GUI executable verified Claude's status-line input and output using simulated data. A live Claude status line response was unavailable during these Windows adapter tests.

DeepSeek balance parsing and missing-key reporting were verified with fixtures. In a separate Windows test, the original adapter reported a TLS handshake failure. With TLS 1.2 enabled on the balance client, the adapter successfully read the balance using the key saved through Connections. The isolated probe reported only connection status.
