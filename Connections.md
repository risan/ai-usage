# Connections

Open **Settings → Connections** in AiUsage.

## Claude and Codex in WSL

AiUsage can use `omp usage` in the default WSL distribution to read Claude and Codex usage automatically when OMP is available. If both providers report usage through OMP, the Windows Claude feed is unnecessary.

## Optional Windows Claude Code feed

Select **Enable Windows feed** and confirm the settings path. AiUsage adds a `statusLine` command to `%USERPROFILE%\.claude\settings.json`, or to `settings.json` inside the absolute Windows directory set by `CLAUDE_CONFIG_DIR`. Start or resume Claude Code on Windows and use it as usual. Claude reports subscription limits after the first response in the session. The feed runs locally and sends no prompts. [Claude Code status line](https://code.claude.com/docs/en/statusline)

AiUsage leaves a custom status line in place. **Disable Windows feed** removes the status line when its command still matches this copy of AiUsage. Disable the feed before moving the executable, then re-enable it from its new location. Project and organization settings can override the user setting. [Claude Code settings precedence](https://code.claude.com/docs/en/settings#settings-precedence)

## Optional Windows Antigravity CLI token capture

Token capture is off by default. Select **Enable token capture** and confirm the settings path. AiUsage adds a `statusLine` command to `%USERPROFILE%\.gemini\antigravity-cli\settings.json` that runs alongside the built-in status line. Connections leaves any existing custom status line in place. Start or resume Antigravity CLI on Windows to begin sampling. [Antigravity CLI status line](https://antigravity.google/docs/cli/statusline/)

AiUsage stores the sample time, cumulative input and output counts, model, and any reported cost estimate in a local file per hashed conversation ID under `%LOCALAPPDATA%\AiUsage\agy`. The first sample establishes a baseline. History assigns subsequent increases to the observed local day and model for the last 30 days, including today. Earlier Antigravity CLI usage cannot be backfilled or inferred from quota. The CLI supplies token totals without cache categories.

When consecutive samples include `cost.total_usd`, History counts new increases in the CLI's list-price estimate, which already includes subagents. Cost remains unknown when a sample omits the estimate or is the first priced sample after a gap. [Antigravity CLI status-line fields](https://antigravity.google/docs/cli/statusline/#available-json-fields)

**Disable token capture** removes the status line when it still matches the AiUsage entry and leaves samples already collected available in History. Disable capture before moving AiUsage, then re-enable it from the new location.

## Settings backups

Each successful edit of an existing file leaves a `settings.json.aiusage-….bak` backup beside it. If the file is busy or changed, close the settings editor or finish the other edit, reopen Connections, and try again. Connections requires UTF-8 JSON with unique property names in a regular file on a fixed Windows drive. Keep backups private because they contain your original settings. Review the current file and a backup before restoring it so you preserve any settings you changed since then.

## DeepSeek and OpenRouter API keys

Paste an API key into the masked field for its provider and select **Save key**. AiUsage encrypts it for the current Windows account with DPAPI and stores the result in `%LOCALAPPDATA%\AiUsage\deepseek-key.dpapi` or `openrouter-key.dpapi`. To replace it, paste the new key and save. **Remove key** deletes the local encrypted copy.

If `DEEPSEEK_API_KEY` or `OPENROUTER_API_KEY` is set in the environment that starts AiUsage, the app uses it first. Remove that environment variable and restart AiUsage to switch to the locally saved key.

Saving a key also checks that provider in Settings. Choose **Save** there to show its card.

An ordinary OpenRouter key is enough for its own limit and spending. In an organization, account credits need a management key or a key created by an organization admin. [OpenRouter limits](https://openrouter.ai/docs/limits)
