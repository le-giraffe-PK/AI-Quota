<div align="center">

<img src="docs/images/banner.png" alt="AI Quota — all your AI usage limits in one little Windows widget" width="100%">

<br>

[![Download](https://img.shields.io/github/v/release/le-giraffe-PK/AI-Quota?label=download&style=for-the-badge&color=e0794f)](https://github.com/le-giraffe-PK/AI-Quota/releases/latest)
![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011%20(x64)-5b6cff?style=for-the-badge&logo=windows11&logoColor=white)
![Size](https://img.shields.io/badge/size-under%202%20MB-19c39a?style=for-the-badge)
![License](https://img.shields.io/badge/license-MIT-lightgrey?style=for-the-badge)

**[Download](https://github.com/le-giraffe-PK/AI-Quota/releases/latest)** ·
**[Install guide](docs/INSTALL.md)** ·
**[Connect your accounts](docs/ACCOUNTS.md)** ·
**[Privacy](#-privacy--where-your-sign-ins-live)**

</div>

---

## Why AI Quota?

If you pay for **Claude**, **ChatGPT (Codex)** or **Antigravity**, you live under usage limits: a 5-hour window that refills, and a weekly one that quietly **expires with quota still unused**. Checking each service's own page, for each account, again and again, is tedious — and you only notice a wasted week after it is gone.

**AI Quota is a small desktop widget that puts every limit on one screen**, tells you when each one resets, and warns you *before* unused weekly quota is lost.

<p align="center">
  <img src="docs/images/overview.png" alt="The AI Quota widget: limits at a glance, running sessions, and the account setup screen" width="100%">
</p>

<sub>Screenshots show the real interface with demo data.</sub>

## What you get

| | |
|---|---|
| 📊 **Every limit, one screen** | 5-hour and weekly usage for each account, with a countdown *and* the exact reset time. Green → amber → red as you use more. |
| ⚡ **“Don't lose it” alerts** | A notification when a weekly limit is about to reset while you still have a lot left: within 6 h at under 75 % used, or within 3 h at under 85 % used. |
| 🎯 **“Use this account now”** | Picks the Claude account to use next: first the one whose weekly quota is about to expire, otherwise the one with the most headroom. |
| 🔁 **Switch Claude accounts in one click** | **Make active** changes the account for every new terminal and VS Code window. No logging out, no logging in. |
| 🔔 **Session alerts** | See which AI sessions are *working*, *idle* or *need you*: Claude Code (a permission prompt or a question), plus open **Codex** threads and recent **Antigravity** conversations. Click a row to bring that window to the front. |
| 🌗 **Light, dark or automatic** | Follows Windows by default; switch in Settings ▸ Appearance. |
| 🌱 **Reset almost here** | The countdown turns a little green in the last 30 minutes before a 5-hour or weekly reset, so you can see your quota is about to refill. |
| 🧲 **Drag to reorder** | Grab any card header to arrange your accounts. The order is remembered. |
| 🪶 **Tiny and quiet** | A native C# host (~170 KB exe, under 2 MB in total) around the WebView2 runtime that Windows already has. Lives in the tray. `Ctrl`+`Alt`+`Q` shows or hides it. |

### Works with

| Service | What is shown | Where the data comes from |
|---|---|---|
| **Claude** (any number of accounts) | 5-hour, weekly, and per-model weekly limits | Your **Claude Code** sign-in |
| **ChatGPT · Codex** | 5-hour and weekly Codex limits, plus free resets | Your **Codex CLI** sign-in |
| **Antigravity** | 5-hour and weekly limits per model group | The **`agy`** CLI, or the running IDE |

## Quick start

> **1 · Download** the latest `AI-Quota.zip` from **[Releases](https://github.com/le-giraffe-PK/AI-Quota/releases/latest)** and unzip it somewhere permanent, e.g. `C:\Tools\AI-Quota`.
>
> **2 · Run** `AIQuota.exe`. Windows may say *“Unknown publisher”* — the app is not code-signed. Choose **More info → Run anyway**.
>
> **3 · Sign in once per service** with the official tools you already use (`claude`, `codex login`, Antigravity). AI Quota finds those sign-ins by itself and the cards appear.

A second Claude account takes about a minute: **Settings → Sign in** on *Account 2*, log in (use a private window — see the guide), done.

👉 Full instructions: **[docs/INSTALL.md](docs/INSTALL.md)** · **[docs/ACCOUNTS.md](docs/ACCOUNTS.md)**

## 🔒 Privacy — where your sign-ins live

AI Quota has **no server and no account of its own**. It reads the sign-ins that the official tools already keep on your PC, asks each provider for your *usage* numbers, and shows them. That is all.

<p align="center">
  <img src="docs/images/data-flow.png" alt="Diagram: the official tools keep the sign-ins on your PC, AI Quota reads them locally and asks the providers' usage endpoints" width="100%">
</p>

* Your tokens are **never copied elsewhere or uploaded**.
* The app's own settings (`%APPDATA%\AI Quota\config.json`) contain account *names* and *folder paths* — never passwords or tokens.
* A small local server listens on `127.0.0.1` only. It is used by an optional companion and refuses everything that does not carry a secret token.
* The code is short and in this repo — read it: [`app/src`](app/src).

Details, exact file locations and how to remove everything: **[docs/ACCOUNTS.md](docs/ACCOUNTS.md#where-everything-is-stored)**.

## Build it yourself

You need Windows and the free **Build Tools for Visual Studio** (workload *“.NET desktop build tools”*, with the *.NET Framework 4.8 targeting pack*).

```bat
git clone https://github.com/le-giraffe-PK/AI-Quota.git
cd AI-Quota
build.bat
1-Start-AI-Quota.bat
```

`build.bat` compiles with the Roslyn compiler, copies the UI and libraries next to the exe, and writes `dist\AI-Quota\` plus `dist\AI-Quota.zip`.

<details>
<summary><b>Project layout</b></summary>

```
AI-Quota/
├── app/
│   ├── src/        C# source (providers, local server, tray, window shell)
│   ├── www/        the widget UI (HTML/CSS/JS) served inside WebView2
│   ├── lib/        Newtonsoft.Json and WebView2 libraries
│   └── assets/     app icon
├── shared/         source of the UI styles/script (build.bat copies them to app/www)
├── docs/           install guide, account guide, images
├── build.bat       build + zip
└── 1-Start-AI-Quota.bat
```

</details>

## Good to know

* **The numbers come from the same endpoints the official tools use.** They are not publicly documented, so if Anthropic, OpenAI or Google change them, a card may show an error until the app is updated.
* **Claude limits are shared** across claude.ai, Claude Desktop and Claude Code for the same account, so the widget reflects all of your Claude use.
* **ChatGPT:** the *Codex* limits are shown. OpenAI does not publish the chat message limits.
* **Terms of use:** using several subscriptions to get around limits may go against a service's terms. Please check them.

## Disclaimer

AI Quota is an independent hobby project. It is **not affiliated with, endorsed by, or sponsored by** Anthropic, OpenAI, Google or Microsoft. *Claude*, *ChatGPT*, *Codex*, *Gemini*, *Antigravity* and *Windows* are trademarks of their respective owners. The provider logos in the UI are simplified drawings, not the official artwork.

Bundled libraries: [Newtonsoft.Json](https://www.newtonsoft.com/json) (MIT) and Microsoft's [WebView2](https://developer.microsoft.com/microsoft-edge/webview2/) SDK, under their own licenses.

## License

[MIT](LICENSE)
