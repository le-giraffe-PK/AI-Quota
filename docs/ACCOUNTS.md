# Connecting your accounts

AI Quota never asks for a password. It **borrows the sign-in that each official tool already keeps on your PC**. So "connecting an account" really means: *sign in with the official tool once — AI Quota then finds it.*

← [Back to the README](../README.md) · [Install guide](INSTALL.md)

**On this page**
[How it works](#how-it-works) ·
[Claude](#claude-one-or-many-accounts) ·
[ChatGPT · Codex](#chatgpt--codex) ·
[Antigravity](#antigravity) ·
[Session alerts](#session-alerts-optional) ·
[Where everything is stored](#where-everything-is-stored) ·
[Removing an account](#removing-an-account-or-everything) ·
[Troubleshooting](#troubleshooting-accounts)

---

## How it works

<p align="center">
  <img src="images/data-flow.png" alt="The official tools keep the sign-ins on your PC; AI Quota reads them locally and asks each provider for usage numbers" width="100%">
</p>

| Service | Official tool you sign in with | What AI Quota reads |
|---|---|---|
| Claude | **Claude Code** (`claude`) | `<account folder>\.credentials.json` |
| ChatGPT · Codex | **Codex CLI** (`codex login`) | `%USERPROFILE%\.codex\auth.json` |
| Antigravity | **Antigravity** IDE or the `agy` CLI | its sign-in in Windows Credential Manager, or the running IDE |

The rule of thumb: **one folder = one Claude account.** To use two Claude accounts, you keep two folders, and sign in to each once.

---

## Claude (one or many accounts)

You need **[Claude Code](https://claude.com/claude-code)** installed, so that the `claude` command works in a terminal. (AI Quota shows the limits of your Claude *subscription*; they are shared between claude.ai, Claude Desktop and Claude Code.)

### Account 1 — the one you already use

Nothing to do. If you have ever signed in to Claude Code, its sign-in is in `%USERPROFILE%\.claude`, which is exactly the folder AI Quota expects for **Account 1**. Its card appears automatically.

*Not signed in yet?* Open a terminal, run `claude`, and follow the login. Then press **Refresh** in the widget.

### Account 2 — a second (or third…) account

Each extra account gets its **own folder**, so the two sign-ins never overwrite each other.

1. Open **Settings** (the sliders icon) in the widget.
2. Under **Claude accounts**, give each account a name you will recognise, for example *Work* and *Personal*.
   The default folders are `%USERPROFILE%\.claude` (Account 1) and `%USERPROFILE%\.claude-account2` (Account 2). Press **+ Add Claude account** for a third (`.claude-account3`) and so on.
3. On the account you want to connect, press **Sign in (login)**. A terminal window opens, running Claude Code **for that folder only**.
4. Complete the login with the *other* Claude account:

   > ⚠️ **Use a private (Incognito/InPrivate) window for this step.**
   > The login page uses whichever account is already signed in to claude.ai in your browser. If your browser is signed in to Account 1, a normal window would sign you in to Account 1 *again*, and both cards would show the same account.
   >
   > Copy the link that Claude Code shows → open it in a **private window** → sign in with Account 2. If the page gives you a code, paste it back into the terminal.

   If the terminal does not ask you to log in by itself, type `/login`.
5. Close the terminal, press **Save** in Settings. The second card appears at the next refresh (or press **Refresh**).

You do this **once per account**. After that, the sign-in is kept by Claude Code and renewed automatically.

### Switching accounts — what “Make active” really does

On each card:

* **Make active** — makes that account the default for everything you start *next*: new terminals and **VS Code after a restart** will use it. Already-open terminals and sessions keep the account they started with.
* **Open Claude** — starts Claude Code right now **with that card's account**, even if it is not the active one. Handy when you only want one session on the other account.
* The tray icon menu has the same choice: **Active Claude: …**.

Technically, *Make active* sets the user environment variable `CLAUDE_CONFIG_DIR` to the account's folder. For Account 1 (`%USERPROFILE%\.claude`, Claude Code's own default) it **removes** the variable instead, because that is how Claude Code expects its default account to be used. Nothing is ever logged out.

> **Please don't click “Log out” inside Claude Code or claude.ai for an account you want to keep tracking.** Logging out invalidates the saved sign-in; you would have to sign in to that account again.

---

## ChatGPT · Codex

1. Install the **Codex CLI** (for example `npm install -g @openai/codex`).
2. Run `codex login` once and sign in with your ChatGPT account.
3. In AI Quota the **ChatGPT · Codex** card appears. If it does not, open **Settings** and make sure **ChatGPT · Codex → Show** is ticked.

AI Quota reads `%USERPROFILE%\.codex\auth.json` (or the folder in the `CODEX_HOME` environment variable if you set one). It shows the 5-hour and weekly **Codex** limits, and any free resets OpenAI has granted you. OpenAI does not publish ChatGPT chat message limits, so those cannot be shown.

---

## Antigravity

1. Install **Antigravity** (the IDE or its `agy` command-line tool) and sign in once.
2. The **Antigravity** card appears, with the 5-hour and weekly bars per model group (e.g. *Weekly (Gemini)*).

How it gets the numbers, in order:

1. **`agy` CLI** — AI Quota runs `agy -p /usage --output-format json`, so it works even while the IDE is closed. It does this **only if `agy` already has a stored sign-in** (a `gemini:antigravity` entry in Windows Credential Manager) — it never opens a browser or asks you to log in.
2. **The running IDE** — if the CLI is not usable, it asks the IDE's local language server on `127.0.0.1` (this needs the IDE to be open and shows the 5-hour limit).

Don't use it? Untick **Antigravity → Show** in Settings and AI Quota will not run `agy` at all.

---

## Session alerts (optional)

Claude Code can tell AI Quota when a session is *working*, *idle* or *needs you*. To enable it: **Settings → Sessions → Install hooks**, then restart any Claude sessions that are already running.

What this does, precisely:

* It adds a few **async hooks** to each account's `settings.json` (`SessionStart`, `UserPromptSubmit`, `PostToolUse`, `Notification`, `Stop`, `SessionEnd`). Each one runs `AIQuota.exe --session-hook`.
* Your other settings in that file are **left untouched**, and a file that is not valid JSON is never modified.
* The hook forwards the event to the running app on `127.0.0.1` and exits. If AI Quota is closed it silently does nothing.
* **Remove hooks** takes exactly those entries out again.

> If you later move the app folder, press **Install hooks** again so the hooks point to the new location.

---

## Where everything is stored

| What | Where | Written by | Sensitive? |
|---|---|---|---|
| Claude sign-in, Account 1 | `%USERPROFILE%\.claude\.credentials.json` | Claude Code (AI Quota only renews an expired token inside it) | **Yes** |
| Claude sign-in, Account 2, 3… | `%USERPROFILE%\.claude-account2\…` (the folder you chose) | Claude Code | **Yes** |
| Codex sign-in | `%USERPROFILE%\.codex\auth.json` | Codex CLI (same renewal rule) | **Yes** |
| Antigravity sign-in | Windows Credential Manager, entry `gemini:antigravity` | `agy` / Antigravity | **Yes** |
| AI Quota settings | `%APPDATA%\AI Quota\config.json` | AI Quota | Account names, folder paths, window position, and a random token for the local server. **No account credentials.** |
| AI Quota log | `%APPDATA%\AI Quota\app.log` | AI Quota | No tokens are written to it |
| Widget browser cache | `%LOCALAPPDATA%\AI Quota\webview` | WebView2 | No |
| Account selection | User environment variable `CLAUDE_CONFIG_DIR` (only while a non-default account is active) | *Make active* | No |
| Startup entry | `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | *Start with Windows* | No |

**Keep the sign-in files private.** Treat `.credentials.json` and `auth.json` like passwords: don't commit them to Git, don't email them, and keep these folders out of cloud-sync and backup tools you don't fully trust. AI Quota never needs them to leave your PC.

**What goes over the network.** AI Quota contacts only the providers' own endpoints, with the same requests their official tools use:

| Provider | Hosts |
|---|---|
| Claude | `api.anthropic.com` (usage, profile) · `console.anthropic.com` / `platform.claude.com` (renewing an expired token) |
| ChatGPT · Codex | `chatgpt.com` (usage) · `auth.openai.com` (renewing an expired token) |
| Antigravity | no direct requests from AI Quota — it runs the local `agy` CLI (which talks to Google itself) or asks the IDE on `127.0.0.1` |

Nothing else, and no analytics or telemetry. You can verify it in [`app/src`](../app/src).

**The local server.** The widget also runs a small server on `127.0.0.1:47821` (change it with `--port`). It only accepts requests from the same PC, and every request except pairing needs a secret token kept in `config.json`. It exists for an optional browser companion that is not part of this repository; you can ignore it.

---

## Removing an account (or everything)

* **Stop tracking an account:** *Settings → Remove* on that account → **Save**. This only removes the entry from AI Quota. The folder and its sign-in stay on disk.
* **Hide a card without removing it:** press **✕** on the card. Hidden accounts wait in a drawer at the bottom (*N hidden accounts*).
* **Sign out of an account for real:** do it with the official tool (`/logout` inside Claude Code for that account, or delete its folder, e.g. `%USERPROFILE%\.claude-account2`).
* **Undo “Make active”:** press **Make active** on Account 1 (this deletes `CLAUDE_CONFIG_DIR`).
* **Remove everything AI Quota added:** see [Uninstalling](INSTALL.md#6-uninstalling).

---

## Troubleshooting accounts

| What you see | Why and what to do |
|---|---|
| **“No accounts found”** | None of the tools is signed in yet. Sign in with `claude`, `codex login` or Antigravity, then press **Refresh**. |
| **“The sign-in expired … Click Sign in and run /login”** | The saved login is no longer valid (logged out elsewhere, or it expired). Press **Sign in** on that card and log in again. |
| **Both Claude cards show the same account** | Account 2 was signed in through a normal browser window that was already on Account 1. Remove Account 2's folder (or run `/logout` for it), then sign in again using a **private window**. |
| **“Make active” did not change VS Code or my terminal** | It only affects *new* processes. Open a new terminal, and **restart VS Code**. |
| **A card shows an error for a minute, then recovers** | The provider rate-limited the request (HTTP 429). AI Quota backs off automatically; nothing to do. |
| **Codex card missing** | Run `codex login`; check **Settings → ChatGPT · Codex → Show**. |
| **Antigravity card missing** | Antigravity must be installed *and* signed in at least once. Check **Settings → Antigravity → Show**. |
| **A card suddenly errors after weeks of working** | The usage endpoints are not publicly documented, so a provider may have changed them. Check the repo's [Issues](https://github.com/le-giraffe-PK/AI-Quota/issues) for an update. |
| **Claude Code asks me to log in again after using AI Quota** | AI Quota renews tokens the way Claude Code would, and re-reads the file first so it never overwrites a newer one. If you still see this, please [open an issue](https://github.com/le-giraffe-PK/AI-Quota/issues) with what happened. |
