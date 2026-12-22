# AiUsage

A small Windows tray app that shows how much Claude, Codex and Google Antigravity you have left, when each limit resets, and where your tokens went. It also shows your DeepSeek and OpenRouter balances.

**[Download AiUsage.exe](https://github.com/risan/ai-usage/releases/latest/download/AiUsage.exe)** (free, no installer) or visit the [website](https://aiusage.risanb.com).

![AiUsage dashboard with remaining limits on the left and a daily token chart on the right](site/public/dashboard.png)

*Sample data.*

## Install

You need 64-bit (x64) Windows and .NET Framework 4.8 or later. Windows 11 already has it.

1. Download `AiUsage.exe`. It is not code-signed, so Windows may warn you. To check the file, run this in your download folder and compare the result with [`SHA256SUMS.txt`](https://github.com/risan/ai-usage/releases/latest/download/SHA256SUMS.txt):

   ```powershell
   Get-FileHash .\AiUsage.exe -Algorithm SHA256
   ```

2. Move it to a folder you will keep, then open it.
3. Connect your providers using the table below.

## Connect your providers

Connections are in **Settings → Connections**.

| Provider | What to do |
| --- | --- |
| Claude | Select **Enable Windows feed**, then use Claude Code on Windows. Limits show up after its first response. |
| Codex | Sign in to the Codex CLI on Windows. |
| Google Antigravity | Sign in to the Antigravity CLI (`agy` 1.5.22 or later). For token history, select **Enable token capture**. It counts from that point on. |
| DeepSeek | Paste your API key, or set `DEEPSEEK_API_KEY`. Token history comes from OpenCode. |
| OpenRouter | Paste your API key, or set `OPENROUTER_API_KEY`. Token history is not available. |

After you save an API key, choose **Save** in Settings to show its card.

**Using WSL?** If your default Ubuntu distribution is running, AiUsage reads Claude and Codex limits from OMP there first, so you can skip the Claude feed. Token history from WSL needs Python 3. To turn WSL off, set `AIUSAGE_WSL=0` in Windows and restart AiUsage.

## Use it

- Hover over the tray icon to see the tightest limit for each provider. Click it to open the dashboard.
- Closing the dashboard keeps AiUsage in the tray. To quit, right-click the icon and choose **Exit**.
- Limits refresh every 10 minutes. You can change that, and pick which providers to show, in **Settings**.
- Token history covers today, 7 days or 30 days, by provider or model. Select a model to see only that one.
- Costs are estimates at API prices, not what you pay. They leave out subscription fees and models without a known price.

## Updates

AiUsage checks GitHub once a day and shows an **Update** button when there is a new version. It installs only after you confirm, and checks the download against the SHA-256 digest on GitHub. You can turn off the daily check in Settings.

Version 0.2.1 and older cannot update themselves. Exit the app and replace `AiUsage.exe` in the same folder once.

## Privacy

AiUsage has no account and no server. Token history stays on your PC and does not include your prompts. API keys are encrypted for your Windows account and sent only to their own provider.

## More details

- [Providers](Providers.md): where each number comes from
- [Connections](Connections.md): what each connection changes, backups and API keys
- [History](History.md): what gets counted and how costs are estimated

## Build and test

Run these from the repository root in Windows PowerShell. The app is built to `bin\AiUsage.exe`.

```powershell
.\tools\bootstrap-zig.ps1
.\build.ps1

.\tools\smoke-test-build.ps1
.\tests\native-check.ps1
.\tests\AgyHistory.ps1
.\tests\KeyedProviders.ps1
python .\tests\agy_status_test.py
```

Run the WSL history tests inside WSL:

```bash
python3 -m unittest discover -s tests -p 'test_wsl_history.py'
```
