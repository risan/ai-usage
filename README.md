# AiUsage

AiUsage is a portable Windows tray app for checking AI subscription limits, API balances, and recent token usage in one dashboard.

**[Download AiUsage.exe](https://github.com/risan/ai-usage/releases/latest/download/AiUsage.exe)** · [Website](https://aiusage.risanb.com) · [Latest release](https://github.com/risan/ai-usage/releases/latest)

Requires x64 Windows and .NET Framework 4.8 or later.

![AiUsage dashboard showing quota cards, a daily token chart, and usage by model](site/public/dashboard.png)

*Dashboard with sample data.*

## Get started

1. Download `AiUsage.exe` and [`SHA256SUMS.txt`](https://github.com/risan/ai-usage/releases/latest/download/SHA256SUMS.txt) from the same release. The executable is unsigned. In PowerShell, run the command below from your download folder and compare the hash with the `AiUsage.exe` entry before opening the file.

   ```powershell
   Get-FileHash -LiteralPath .\AiUsage.exe -Algorithm SHA256
   ```

2. Move the verified executable to a folder where you want to keep it, then double-click it.

The dashboard refreshes on launch. Use **Refresh now** to check again or open **Settings** to change the refresh interval and choose which providers to show. Closing the dashboard hides it to the tray. Double-click the tray icon to reopen it.

To update, verify the new download, choose **Exit** from the tray menu, replace `AiUsage.exe` at the same path, then relaunch it. The optional Claude and Antigravity status-line hooks use that path.

To launch from WSL, run this command in the Windows folder containing the executable.

```bash
./AiUsage.exe >/dev/null 2>&1 &
```

## Connect your providers

| Provider | Setup |
| --- | --- |
| Claude | AiUsage prefers OMP in your running default Ubuntu WSL distribution. For the Windows fallback, choose **Enable Windows feed** in **Settings → Connections**, then use Claude Code on Windows to generate the first snapshot. |
| Codex | AiUsage prefers OMP in your running default Ubuntu WSL distribution. The fallback uses the Codex App Server from your signed-in Windows Codex CLI. |
| Google Antigravity | Sign in to the Windows `agy` CLI (1.5.22 or later) for live quotas. To collect token history from then on, choose **Enable token capture** in **Settings → Connections**. |
| DeepSeek | Save an API key in **Settings → Connections** for balance checks, or set `DEEPSEEK_API_KEY` in the Windows environment before launching AiUsage. Local OpenCode records can supply DeepSeek token history. |

WSL integration is optional. AiUsage reads from the default Ubuntu distribution when it is already running. WSL history needs Python 3, with optional `libzstd` support for compressed Codex logs. Set `AIUSAGE_WSL=0` in the Windows environment and restart AiUsage to disable WSL reads.

## History and privacy

The dashboard shows local usage for today, the last 7 days, or the last 30 days. Coverage depends on the records your tools provide. Cost estimates use known API rates or, for Antigravity, the reported list price when available. These figures exclude subscription charges.

Today ranks models by token use. The 7- and 30-day views can stack daily usage by provider or model. Select a Model mix row to filter analytics to that model. Select it again or choose **Clear model filter** to clear it. Choose **All providers** to clear a provider filter. The donut groups models outside the top five into one slice.

AiUsage has no account or server. History indexes stay on your device and omit prompt text. Live quota requests use your configured provider tools. If you connect DeepSeek, AiUsage sends the key to DeepSeek's balance endpoint and encrypts any saved copy for your Windows account.

- [Providers](Providers.md) covers quota sources, fallbacks, and the fields each provider reports.
- [Connections](Connections.md) covers optional status-line hooks, settings backups, and API keys.
- [Local usage history](History.md) covers what gets counted, where data is stored, and how cost estimates work.

<details>
<summary>Build and test</summary>

Bootstrap Zig and build `bin\AiUsage.exe` from the repository root in Windows PowerShell.

```powershell
.\tools\bootstrap-zig.ps1
.\build.ps1
```

Use `.\build.ps1 -WorkerOnly` to build just the managed worker.

```powershell
.\tools\smoke-test-build.ps1
.\tests\native-check.ps1
.\tests\AgyHistory.ps1
python .\tests\agy_status_test.py
```

Run the WSL history tests inside WSL.

```bash
python3 -m unittest discover -s tests -p 'test_wsl_history.py'
```

</details>
