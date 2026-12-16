# AiUsage

AiUsage tracks AI subscription quotas and local usage from a portable Windows tray app.

## Download and install

Requires x64 Windows and .NET Framework 4.8 or later.

1. [Download AiUsage.exe](https://github.com/risan/ai-usage/releases/latest/download/AiUsage.exe) from the latest GitHub release. Sign in to GitHub with access to the private repository to view the [release page](https://github.com/risan/ai-usage/releases/latest) and download its assets.
2. Download `SHA256SUMS.txt` from the same release. In PowerShell, run `Get-FileHash -LiteralPath .\AiUsage.exe -Algorithm SHA256` from the download folder. Check that the hash matches the `AiUsage.exe` entry in `SHA256SUMS.txt` before running the file.
3. Move `AiUsage.exe` to a permanent folder, such as `%LOCALAPPDATA%\Programs\AiUsage`, and double-click it.

To update, download and verify the new executable, right-click the AiUsage tray icon and choose **Exit**, then replace `AiUsage.exe` at the same path and launch it again. The Claude and Antigravity status-line hooks refer to that path.

From WSL, open the Windows folder containing `AiUsage.exe` and run:

```bash
./AiUsage.exe >/dev/null 2>&1 &
```

The dashboard starts a refresh automatically. Use **Refresh now** to refresh on demand. Closing the dashboard hides it in the notification area. Double-click the tray icon to reopen it. Launching the executable again focuses the existing instance.

## Quotas and local usage

- **Claude and Codex quotas** prefer `omp usage` from the existing OMP installation in an already running WSL distribution. A single OMP read can return Claude Fable limits and expiry plus Codex quota, reset, and credit details. If OMP is unavailable, Codex falls back to the Windows Codex App Server and Claude can use its optional Windows status-line feed.
- **Google Antigravity quota** comes from the signed-in Windows `agy` CLI. Live quota and reset data remain available whether conversation tracking is enabled or not.
- **Google Antigravity conversation tracking** is an opt-in, Windows-only setting in **Settings > Connections**. It installs AiUsage as an Antigravity status-line command, keeps the default status line stacked with `stack_with_default` set to `true`, and uses the built-in `--agy-status` command. See the [Google Antigravity CLI status-line documentation](https://antigravity.google/docs/cli/statusline/). AiUsage stores per-conversation input and output counter samples, timestamps, model names, and opaque hashed conversation IDs under `%LOCALAPPDATA%\AiUsage\agy\`. The first sample establishes a baseline. Later counter increases count as forward deltas, with no backfill for earlier usage. If a sample provides `cost.total_usd`, AiUsage records list-price deltas, including subagents, only between consecutive samples that provide the price. It does not estimate Antigravity cost from token counts.
- **DeepSeek** shows API balance when you save a key in **Settings > Connections** or set `DEEPSEEK_API_KEY` in the Windows environment. The saved key is encrypted for the current Windows account. Balance requests use TLS 1.2. OpenCode's local database can also contribute DeepSeek token history.

Analytics summarizes the last 30 local calendar days, with Today, 7 days, and 30 days views. It reads supported records from Claude Code, Codex, OMP, OpenCode, and optional Antigravity status-line samples on Windows and WSL. History scans local records independently of the live OMP quota read, so an unavailable quota command does not prevent history collection. Counts depend on the records each CLI provides, so some history can be missing or incomplete. AiUsage does not copy prompt text into its history index.

Estimated costs use embedded API rates to show equivalent API spend. They exclude subscription charges and do not indicate provider invoices or subscription quota use. Unknown models and unverified prices remain unpriced. Antigravity's reported `cost.total_usd` is kept only when the status line supplies it.

WSL is optional. When available, the app checks whether WSL is already running and avoids starting a stopped distribution. WSL quota reads use your existing OMP installation. WSL history uses a short-lived Python 3 helper embedded in `AiUsage.exe` and needs only WSL Python's standard library. `libzstd` is optional and enables reading compressed Codex history. To disable WSL reads for an app process, run these commands in PowerShell from the folder containing `AiUsage.exe`:

```powershell
$env:AIUSAGE_WSL = '0'
.\AiUsage.exe
```

Restart an existing instance after changing the variable.

## Settings and controls

Open **Settings** from the dashboard. Choose which providers to show, set automatic refresh (Manual, 5, 10, 15, 30, or 60 minutes), keep the dashboard on top, or add manual quota and credit notes. Dashboard buttons refresh, pin, switch to a compact widget, open settings, and hide to the tray.

Use **Settings > Connections** to save or remove the optional DeepSeek key, enable the optional Windows Claude Code feed, or enable Windows-only Antigravity conversation tracking. The Claude feed and Antigravity status line update their respective CLI settings and keep a backup. See [Connections](Connections.md) for details and [Providers](Providers.md) for quota sources and reported fields.

## Local data and privacy

AiUsage stores settings, quota cache, `dashboard.tsv`, the Windows history index, and Antigravity samples under `%LOCALAPPDATA%\AiUsage\`. The index is `history-v1.json`. Antigravity tracking uses the `agy` subfolder and opaque hashed conversation IDs. The optional Claude status-line snapshot is `claude-status.json`. A saved DeepSeek key is DPAPI-encrypted for the current Windows account in `deepseek-key.dpapi`. Running `AiUsage.exe --diagnose` writes `diagnostics.txt` there.

The WSL history helper keeps its index under `~/.cache/ai-usage/`. The app reads supported usage fields from local CLI history and keeps its indexes on the same machine. There is no AiUsage server or account. Live quota data comes from OMP or installed Windows CLIs. A DeepSeek key is sent to DeepSeek's official balance endpoint.

## Build and checks for contributors

The executable contains the native Win32 C tray and dashboard plus an embedded .NET Framework 4.8 worker. The native dashboard reads an atomic `dashboard.tsv` snapshot. The worker is staged under `%LOCALAPPDATA%\AiUsage\Worker`, starts when collection, refresh, provider CLI work, or Settings needs it, and exits when its task finishes. There is no persistent service. Refreshes, provider CLIs, and Settings can use more memory while active, depending on the work being done.

From the repository root in Windows PowerShell, bootstrap Zig into the local `.tools` folder and build the executable:

```powershell
.\tools\bootstrap-zig.ps1
.\build.ps1
```

This produces `bin\AiUsage.exe` as the only file in `bin`. `build.ps1` embeds the worker and `tools\wsl_history.py`. For a worker-only build, run:

```powershell
.\build.ps1 -WorkerOnly
```

That command writes `.build\AiUsage.Worker.exe` without building the native dashboard.

Run the build packaging, native renderer, Antigravity history, and status-line checks from Windows PowerShell:

```powershell
.\tools\smoke-test-build.ps1
.\tests\native-check.ps1
.\tests\AgyHistory.ps1
python .\tests\agy_status_test.py
```

`tests\Smoke.ps1` is the managed/legacy UI-only harness. Run `.\tests\Smoke.ps1`; its `-Diagnose` option additionally reads configured local sources.

Run the WSL history tests from inside the WSL distribution with:

```bash
python3 -m unittest discover -s tests -p 'test_wsl_history.py'
```

The build packaging check uses local fixtures. The diagnostic pass reads configured local sources.
