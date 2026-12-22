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

The dashboard refreshes on launch. Use **Refresh now** to check again or open **Settings** to change the refresh interval and choose which providers to show. Closing the dashboard hides it to the tray. Click the tray icon to reopen it, or hover over it to see the tightest limit for each provider.

### Updates

AiUsage asks GitHub for the latest release once a day and shows an **Update** button when a newer version is available. To check at any time, choose **Check for updates** from the tray menu or Settings. Nothing is installed until you confirm.

The updater downloads `AiUsage.exe` from this repository's GitHub release, compares it with the SHA-256 digest GitHub publishes for that file, swaps it in at the same path, and restarts. Status-line hooks keep working because the path stays the same. The digest catches a damaged or altered download. It can't prove who built the release, because the executable is unsigned.

To stop the daily check, clear **Check for updates daily** in Settings. To update by hand, verify the new download, choose **Exit** from the tray menu, replace `AiUsage.exe` at the same path, then relaunch it. Versions up to 0.2.1 have no updater, so they need this step once.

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
| OpenRouter | Save an API key in **Settings → Connections**, or set `OPENROUTER_API_KEY` in the Windows environment before launching AiUsage. The card shows account credits, the key's limit and reset time, and what the key spent today and this month. |

If you used AiUsage before 0.3.0, OpenRouter starts unchecked in **Settings → Providers**. Saving a key in Connections checks it for you. Choose **Save** in Settings to show the card.

WSL integration is optional. AiUsage reads from the default Ubuntu distribution when it is already running. WSL history needs Python 3, with optional `libzstd` support for compressed Codex logs. Set `AIUSAGE_WSL=0` in the Windows environment and restart AiUsage to disable WSL reads.

## History and privacy

The dashboard shows local usage for today, the last 7 days, or the last 30 days. Coverage depends on the records your tools provide. Cost estimates use known API rates or, for Antigravity, the reported list price when available. These figures exclude subscription charges.

Today ranks models by token use. The 7- and 30-day views can stack daily usage by provider or model. Select a Model mix row to filter analytics to that model. Select it again or choose **Clear model filter** to clear it. Choose **All providers** to clear a provider filter. The donut groups models outside the top five into one slice.

AiUsage has no account or server. The daily update check requests the latest release from the GitHub API and sends no usage data. History indexes stay on your device and omit prompt text. Live quota requests use your configured provider tools. If you connect DeepSeek or OpenRouter, AiUsage sends each key only to that provider and encrypts any saved copy for your Windows account.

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
.\tests\KeyedProviders.ps1
python .\tests\agy_status_test.py
```

Run the WSL history tests inside WSL.

```bash
python3 -m unittest discover -s tests -p 'test_wsl_history.py'
```

</details>
