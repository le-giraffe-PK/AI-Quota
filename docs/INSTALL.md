# Installing AI Quota

AI Quota is a single small folder. There is no installer, no admin rights are needed, and nothing is written outside your user profile.

← [Back to the README](../README.md) · Next: [Connect your accounts](ACCOUNTS.md)

---

## 1. Requirements

| | |
|---|---|
| **Windows** | Windows 10 or 11, **64-bit** |
| **WebView2 runtime** | Built into Windows 11, and installed together with Microsoft Edge on Windows 10. If the widget opens blank, install the [Evergreen runtime](https://developer.microsoft.com/microsoft-edge/webview2/). |
| **At least one signed-in service** | [Claude Code](https://claude.com/claude-code) for Claude, the **Codex CLI** for ChatGPT, or **Antigravity** — see [ACCOUNTS.md](ACCOUNTS.md). You only need the ones you use. |

---

## 2. Option A — download the ready-made app (recommended)

1. Open **[Releases](https://github.com/le-giraffe-PK/AI-Quota/releases/latest)** and download **`AI-Quota.zip`**.
2. *(Optional but wise)* check that the file is the one that was published. In PowerShell:

   ```powershell
   Get-FileHash .\AI-Quota.zip -Algorithm SHA256
   ```

   The value must match the **SHA-256** printed in the release notes.
3. **Unzip it to a permanent folder**, for example `C:\Tools\AI-Quota`.
   Do *not* run it from *Downloads* or from inside the zip: the *Start with Windows* entry points at the exe's current location, so moving the folder later breaks it.
4. Double-click **`AIQuota.exe`**.

### The “Unknown publisher” warning

The app is not code-signed (a certificate costs money), so Windows SmartScreen will warn you the first time:

> **Windows protected your PC** → click **More info** → **Run anyway**

If you would rather not trust a binary, use Option B and build it from the source yourself.

---

## 3. Option B — build it from source

1. Install the free **[Build Tools for Visual Studio](https://visualstudio.microsoft.com/downloads/)** (scroll to *“Tools for Visual Studio”*). In the installer tick **“.NET desktop build tools”** and make sure the **.NET Framework 4.8 targeting pack** is included.
2. Get the code and build:

   ```bat
   git clone https://github.com/le-giraffe-PK/AI-Quota.git
   cd AI-Quota
   build.bat
   ```

3. Start it with **`1-Start-AI-Quota.bat`** (it also builds first if you have not yet), or run `dist\AI-Quota\AIQuota.exe`.

`build.bat` looks for the Roslyn compiler of Visual Studio 2022 (Build Tools, Community, Professional or Enterprise) or the 2019 Build Tools. If none is found it tells you what to install. If AI Quota is running, it asks you to exit it first (tray icon → **Exit**) because the running exe locks its files.

---

## 4. First start

1. The widget opens, **always on top** by default. If you have signed in to Claude Code, Codex or Antigravity before, their cards appear within a few seconds. If not, you will see *“No accounts found”* — go to [ACCOUNTS.md](ACCOUNTS.md).
2. Look for the **tray icon** next to the clock (it may be under the **^** arrow). Right-click it for the menu: show the widget, refresh, pick the active Claude account, always on top, start with Windows, exit. (The *“Pair Chrome extension”* entry belongs to an optional browser companion that is not part of this repository — ignore it.)
3. The window buttons, left to right: **refresh · 📌 pin (always on top) · settings · minimize · close**.

### Things worth knowing

* **Close hides the widget to the tray** — it keeps monitoring and alerting. To really quit: right-click the tray icon → **Exit**. (You can turn this off in Settings.)
* **`Ctrl`+`Alt`+`Q`** shows or hides the widget from anywhere.
* **It starts with Windows** by default (hidden, in the tray). Untick **Start with Windows** in Settings if you prefer to launch it yourself.
* Drag the title bar to move it, drag the edges to resize, drag a card header to reorder accounts.

---

## 5. Updating

1. Tray icon → **Exit**.
2. Download the new `AI-Quota.zip` and unzip it **over** your folder (or into a new folder, and then re-save *Start with Windows* in Settings so it points to the new place).
3. Start `AIQuota.exe` again.

Your settings live in `%APPDATA%\AI Quota\` and are not touched by an update.

---

## 6. Uninstalling

AI Quota only leaves a few small things behind. To remove them all:

1. In **Settings**: press **Remove hooks** (if you ever installed session hooks) and untick **Start with Windows**, then **Save**.
2. If you used **Make active** on a second Claude account, press **Make active** on your first account once, so the `CLAUDE_CONFIG_DIR` variable is removed. (See [ACCOUNTS.md](ACCOUNTS.md#switching-accounts--what-make-active-really-does).)
3. Tray icon → **Exit**.
4. Delete the app folder, `%APPDATA%\AI Quota` and `%LOCALAPPDATA%\AI Quota`.

Your Claude, Codex and Antigravity sign-ins belong to those tools; uninstalling AI Quota never touches them.

---

## 7. Command-line options

```text
AIQuota.exe [--hidden] [--port N] [--data-dir PATH] [--devtools]
AIQuota.exe --session-hook            (used by the Claude Code hooks)
```

| Option | Meaning |
|---|---|
| `--hidden` | Start in the tray (this is what the Windows startup entry uses). |
| `--port N` | Use another port for the local server (default `47821`). |
| `--data-dir PATH` | Keep settings and logs in another folder. With `--port`, this lets a second, separate copy run side by side. |
| `--devtools` | Allow F12 / right-click → Inspect inside the widget. |

---

## 8. Troubleshooting

| Problem | What to do |
|---|---|
| **The widget is blank or white** | Install the [WebView2 runtime](https://developer.microsoft.com/microsoft-edge/webview2/), then restart. |
| **Double-click does nothing** | It may already be running in the tray (it allows one copy). Press `Ctrl`+`Alt`+`Q`, or right-click the tray icon. |
| **“No accounts found”** | You have not signed in with the official tools yet. Follow [ACCOUNTS.md](ACCOUNTS.md). |
| **A card says the sign-in expired** | Press **Sign in** on that card and run `/login` — see [ACCOUNTS.md](ACCOUNTS.md#troubleshooting-accounts). |
| **`build.bat` says “No C# compiler found”** | Install the Build Tools as described in [Option B](#3-option-b--build-it-from-source). |
| **`build.bat` says “still running”** | Tray icon → **Exit**, then build again. |
| **Something else** | The log is `%APPDATA%\AI Quota\app.log` (kept small and trimmed automatically). The app does not write your tokens to it. |
