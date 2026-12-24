# BrAIn

A real desktop browser that any MCP-capable AI agent can drive — built on
[Photino.NET](https://github.com/tryphotino/photino.NET) (native WebView2 on
Windows, WKWebView on macOS, WebKitGTK on Linux) with a first-class [Model Context
Protocol](https://modelcontextprotocol.io) server embedded in the same process.

One binary = a windowed browser + a stdio MCP server exposing ~35 tools for
navigation, DOM inspection (accessibility-tree snapshots with element refs),
input (click/type/keys/scroll), screenshots, tabs/windows, console & network
capture, cookies, PDF export and more.

Every window shows a persistent browser chrome bar at the top — tab strip,
back/forward/reload, home, and an omnibox — so it works as a normal browser
for a human while remaining fully agent-drivable.

## Requirements

| Platform | Runtime |
|----------|---------|
| Windows  | .NET 10 SDK to build, WebView2 Evergreen runtime (preinstalled on Win10/11) |
| macOS    | .NET 10 SDK to build, no extra dependencies (WKWebView is in the OS) |
| Linux    | .NET 10 SDK to build (the release archives are self-contained: nothing to install but the libraries below). x64 or arm64, GTK 3 and WebKitGTK 4.1 — `libwebkit2gtk-4.1-0 libgtk-3-0 libnotify4 libsecret-1-0` on Debian/Ubuntu — on X11 or Wayland. See [Linux](#linux). |

## Build & run

```bash
dotnet build
dotnet run --project BrAIn          # opens the browser window
dotnet run --project BrAIn -- --help
```

CLI options:

```
BrAIn [options] [url]
  url                 Initial URL (default: built-in new-tab page)
  --cdp-port <port>   Pin the DevTools port (Windows only; random otherwise)
  --no-toolbar        Don't inject the BrAIn toolbar into pages
  --background        (Windows) start in the tray, without showing the window
  --standalone        (Windows) a BrAIn of its own for the MCP client that started it
```

Publish for distribution:

```bash
dotnet publish -c Release -r win-x64    # Windows
dotnet publish -c Release -r osx-arm64  # Apple Silicon
dotnet publish -c Release -r osx-x64    # Intel Mac
dotnet publish -c Release -r linux-x64  # Linux (linux-arm64 for ARM)
```

`scripts/make-dist.sh` builds every installer, including the two Linux archives
(`scripts/make-linux-dist.sh` makes just those; it cross-publishes, so it runs on a Mac too).

## Linux

Linux is a first-class platform: the same browser as on macOS — toolbar, tabs, command palette, the
embedded MCP server and its tools — in a GTK 3 window with one WebKitGTK view per tab. Every
[release](https://github.com/GranTurismo/BrAIn/releases/latest) has an archive for **x64** and one for
**arm64** (`BrAIn-<version>-linux-x64.tar.gz`, `BrAIn-<version>-linux-arm64.tar.gz`; the download page shows the SHA-256 of each).

### Install

```bash
# 1. the system libraries (Debian / Ubuntu names; install.sh prints the right ones for your distribution)
sudo apt install libwebkit2gtk-4.1-0 libgtk-3-0 libnotify4 libsecret-1-0
#    Fedora: sudo dnf install webkit2gtk4.1 gtk3 libnotify libsecret
#            (BrAIn needs OpenSSL 3; Fedora 45+ ships OpenSSL 4, so the archive carries its own copy in openssl/ and uses it when needed)
#    Arch:   sudo pacman -S webkit2gtk-4.1 gtk3 libnotify libsecret

# 2. unpack the archive for your CPU (uname -m: x86_64 = x64, aarch64 = arm64) and run the installer
tar xzf BrAIn-*-linux-x64.tar.gz
cd BrAIn-*-linux-x64
./install.sh                    # for you only, no root needed
# sudo ./install.sh --system    # or for everybody: /opt/brain-browser
```

`install.sh` puts the program in `~/.local/share/brain-browser`, links it as `~/.local/bin/brain`, and adds an
application-menu entry with icons. No .NET is needed (the program is self-contained), and you can also just run
`./BrAIn` from the unpacked folder without installing anything. `uninstall.sh` (installed next to the program)
removes it again; your profile in `~/.local/share/BrAIn` stays unless you add `--purge`.

Point your MCP client at `brain mcp` (use the absolute path; the client needs to be started in your desktop
session, because BrAIn is a window). It attaches to the BrAIn window you already have open, or opens one:

```json
{ "mcpServers": { "brain": { "command": "/home/you/.local/bin/brain", "args": ["mcp"] } } }
```

(Pointing the client at the program itself also works, but then it starts a second BrAIn on the same profile while
your own window is open: the two share cookies and saved passwords, but each keeps its own tabs.)

On a machine with no display (a server, a container, an SSH login) BrAIn starts on an invisible screen of its own:
install `xvfb` as well, then use it through [the `brain` command](#the-brain-command--brain-in-a-terminal-and-on-servers)
(`brain open`, `brain read`, `brain view`, …) or point an MCP client at `brain mcp`.

### What works

- **The same MCP tools** as on macOS (the table below), with the two exceptions at the end of this list:
  navigation, snapshots, real mouse input (genuine GDK events delivered to the page, so clicks are trusted),
  typing, full-page screenshots, tabs and windows, cookies, clipboard, downloads, zoom, and the user agent and
  light/dark emulation.
- **The browser around it**: toolbar and tab strip, command palette, per-tab live views (switching tabs keeps
  scroll, form input and JS state), private tabs and Ghost mode, bookmarks and history, the downloads shelf,
  pop-up windows, permission and HTTP-auth prompts, element fullscreen (video players), the picture menu
  (copy / save image), printing (GTK print dialog), web notifications (libnotify), Watch this (page checks run
  in an offscreen WebKitGTK view) and Get help.
- **Password vault**: encrypted at rest. The key lives in the desktop keyring (libsecret: GNOME Keyring,
  KWallet, …) when one is running, otherwise in a key file only you can read. Revealing or filling a saved
  password asks for your account password first (checked through PAM, the way `sudo` does it; there is no
  Touch ID on Linux). Where that is not possible — an account without a password, a minimal system — it asks
  for a plain Allow / Cancel confirmation instead.
- **Importing from other browsers**: bookmarks, history, cookies and passwords from Chrome, Chromium, Brave,
  Edge, Vivaldi and Opera (also their Snap and Flatpak installs), and bookmarks, history and cookies from
  Firefox. Chromium's encrypted values are decrypted with the key from the desktop keyring; anything that
  cannot be read is skipped and the import page says why.
- **Not on Linux**: `browser_pdf` (Windows only, as on macOS) and `browser_emulate`'s offline / geolocation
  switches (WebKit has no override for them; user agent and light/dark do work).

### Updating

A few seconds after it starts, BrAIn looks for a newer release by itself (on every system). When there is one it can install,
a card appears at the top right of the window with **Later** and **Update now**; **Later** closes it (the menu keeps its
*NEW* badge, and the card comes back the next time BrAIn starts). Nothing is shown when you are up to date, offline, or on a
build that can't update itself.

A per-user install (`install.sh` without `--system`) updates itself, like the macOS and Windows builds: the toolbar
menu's **Check for updates** (also in the command palette, `Ctrl+K`) downloads the matching `-linux-<arch>.tar.gz` from the latest
GitHub release, verifies its SHA-256, unpacks it next to the install folder, checks that the new program starts,
swaps the two folders and restarts BrAIn; an update that cannot be unpacked or does not start leaves the installed
version untouched. Installs it must not replace — a `--system` install in `/opt`, a distro package, a read-only
folder, a folder that holds other files, a plain `dotnet publish` — say *Updates unavailable* and why; update
those by running `install.sh` from the new archive (with `sudo` for `--system`). What the update helper did is in
`~/.local/share/BrAIn/update.log`.

### Troubleshooting

- **Blank or black window** (seen with some NVIDIA / driver combinations): start it with
  `WEBKIT_DISABLE_DMABUF_RENDERER=1 brain`. To keep that, put `env WEBKIT_DISABLE_DMABUF_RENDERER=1` in front of the
  program in the `Exec=` line of `~/.local/share/applications/brain.desktop`.
- **X11 and Wayland**: BrAIn does not pick a GTK backend itself, so GTK uses native Wayland on a Wayland session
  and X11 otherwise. Both are exercised in testing (X11 on a virtual X server; Wayland on a headless compositor,
  without pointer input). If something misbehaves on Wayland, `GDK_BACKEND=x11 brain` runs it through XWayland.
- **No keyring** (a minimal window manager, a container): the vault key falls back to a file with `0600`
  permissions in `~/.local/share/BrAIn`. The vault is still encrypted, but the key then sits next to it, so anyone
  who can read your home folder can read both.
- **It does not start**: run `brain` from a terminal to see why. `install.sh` warns about missing libraries; the
  four above are all it needs. `BRAIN_LOG=1` also writes the log to `~/.local/share/BrAIn/brain.log`.
- **It opens fullscreen**: that is the default; `--no-fullscreen` turns it off.

Linux support is new: it is tested on Ubuntu 24.04 (WebKitGTK 2.52) in a virtual desktop, on x64 and arm64 builds
of the same code. Reports from real desktops and other distributions are welcome.

For contributors: `scripts/linux/test.sh` runs the Linux checks in Docker (the tab self-test, the installer and
the self-updater; see `scripts/linux/README.md`), and `.github/workflows/linux-selftest.yml` runs them on a CI runner.

## Windows — one BrAIn, always there, shared with your AI

On Windows BrAIn is one program that keeps running, and AI apps attach to it:

- **It lives in the tray.** Closing the window (or its last tab) only hides it: tabs and pages stay alive. Click the tray
  icon to bring the window back; right-click for *Open*, *New tab*, *Connect Claude and my other AI apps*, *Sites where AI
  doesn't ask me first…* (see [Trusted sites](#trusted-sites--where-your-ai-doesnt-have-to-ask)), *AI never asks me, on any
  site (full access)*, *Start with Windows*, *Keep running when I close the window* and *Quit*.
- **It starts with Windows** (an installed copy; `BrAIn.exe --background` is what Windows runs). Turn it off in the tray
  menu or on Windows' own *Startup apps* page.
- **AI apps work in your browser.** Their entry runs `BrAIn.exe mcp`, a small bridge to the BrAIn that is open, so the AI has
  your sign-ins and cookies, can use the tabs you opened (`browser_tabs`, then a tab id on any tool) and opens its own tabs
  in your window. Several AI apps share it. An older entry that runs `BrAIn.exe` alone attaches too.
- **The bridge outlives BrAIn.** Quit BrAIn or update it, and the AI app's session stays: the next tool call opens BrAIn
  again. While the window is in the tray, an AI app works in it without bringing it back; you open it when you want to watch.
- **Starting BrAIn again** brings the running one to the front; `BrAIn.exe https://example.com` opens the address in it.
- **It connects itself to Claude** the first time an installed copy runs (Claude Desktop and Claude Code). Reopen Claude
  Desktop once afterwards.

`BRAIN_TRAY=0` turns the tray off (closing the window closes BrAIn). `BrAIn.exe --standalone` is the old way: a BrAIn of
its own for the MCP client that started it, with a temporary profile while another BrAIn is open.

`scripts/windows/attach-test.ps1 -Exe <BrAIn.exe>` checks all of this the way an AI app uses it (CI runs it on every push).

## The `brain` command — BrAIn in a terminal and on servers

The same program is a command line. Each command drives the running browser (and starts one in the background when
none is running), so it works the same in a script, over SSH, or next to an AI agent:

```bash
brain open news.ycombinator.com      # go somewhere (words instead of an address search the web)
brain read                           # the page as Markdown
brain snap                           # what is on it; interactive parts are numbered
brain click 12                       # …click one of them (or: brain click "Sign in", brain click css:#submit)
brain type 7 "hello" --enter         # fill a field and press Enter
brain drag 4 9                       # press on one thing, release on another (or points: brain drag 120,300 480,300)
brain shot page.png                  # screenshot (no file: shown right in the terminal if it can show pictures)
brain tabs / brain tab 2 / brain new / brain close
brain view                           # the whole browser, live, in this terminal (see below)
brain help                           # everything else: wait, select, check, scroll, upload, eval, cookies, call …
```

Each command is one MCP tool call over a private Unix socket in BrAIn's data folder (only your account can open it), so
it has exactly the abilities, safety checks and activity log of an AI agent. `brain tools` lists every tool and
`brain call <tool> key=value …` calls any of them. (On Windows the command is `BrAIn.exe`: BrAIn is a windowed program,
so a plain console shows the output only when it is piped or redirected, as in `BrAIn.exe status | more`; `brain view` is
macOS and Linux only.) Commands go to the main profile; `brain --profile Work …` sends
them to another one (see [Profiles](#profiles--a-separate-you-for-work-home-or-a-client)). Exit status is 0 on success and 1 when the page said no (an
element that is not there, a `wait` that timed out). `brain start` / `brain stop` / `brain status` manage the
background browser; on macOS `brain start` opens the normal app with its window, and `brain start --headless` one
without a window, for `brain view`.

**On a Mac** the app sets the command up itself: a few seconds after BrAIn starts it links `brain` in a folder on
your PATH (`~/.local/bin`, `~/bin`, `/usr/local/bin` or `/opt/homebrew/bin`, whichever your shell uses and you can
write to). It never replaces a different program called `brain`, keeps the link pointing at BrAIn when you move the
app, and does not put it back if you delete it. To make it by hand:
`ln -s /Applications/BrAIn.app/Contents/MacOS/BrAIn ~/.local/bin/brain`.

**On a Linux server** (no display): `brain start` gives BrAIn an invisible screen of its own — an Xvfb on a free
display number, locked with a cookie only your account can read, plus a private session bus — so the same WebKit
engine and the same toolbar run there and sites see an ordinary desktop browser. It keeps running after you log out,
until `brain stop` (or `kill`, or a shutdown). Install `xvfb` for it (`sudo apt install xvfb`; Fedora
`xorg-x11-server-Xvfb`).

**`brain view`** mirrors that browser into the terminal and plays your mouse and keyboard into it as real input, so
everything works as on a desktop: the page, the tab strip, the address bar, menus and dialogs, and BrAIn's shortcuts
(`Ctrl+L` address bar, `Ctrl+T` / `Ctrl+W` tabs, `Ctrl+K` palette). The window is sized to the terminal, and after
the first picture only the parts that changed are sent again, so it is quick over SSH.

| Terminal | Pictures |
| --- | --- |
| kitty, Ghostty, WezTerm | full-resolution pictures (kitty graphics) |
| iTerm2 | full-resolution pictures (iTerm2 inline images) |
| xterm, foot, Windows Terminal, mlterm (sixel) | pictures at the terminal's pixel size |
| anything else (macOS Terminal, GNOME Terminal, inside tmux/screen) | **text mode**: the page's text as real, sharp characters (its colours, bold, links) laid out on a character grid, pictures and backgrounds as coloured blocks |

`Ctrl+O` switches to the **reader** (the Markdown of `brain read`, links numbered: type a number and Enter, or click
one; `o` types an address, Backspace goes back) and back. Copying in the browser (`Ctrl+C`) also
copies to your own computer's clipboard (OSC 52; iTerm2 asks you to allow it once), and pasting into the terminal
types into the browser. `Ctrl+Q` leaves the view; the browser keeps running. `brain view --gfx text|blocks|sixel|iterm|kitty`
overrides the detection, and `--width 1024` lays pages out narrower. In text mode the page is laid out in a monospace
font sized to the terminal's cells while you watch (what the browsh project does), so every letter lands on a cell; it
gets its own fonts back when you leave.

**`brain view` on a Mac** works the same way with a BrAIn that has no window: nothing appears on your screen or in
the Dock, and the terminal is its only view. `brain view` starts it when no BrAIn is running (if BrAIn is open with its
window, quit it first). The terminal's `Ctrl`+letter is `⌘`+letter there (`Ctrl+L` address bar, `Ctrl+T` new tab,
`Ctrl+C` copy — the clipboard is your Mac's own). A drop-down list opens as a list in the terminal (arrows and Enter,
or click) instead of a menu on your screen, sign-in popups appear over the page with a title bar and a close box, and a
right click does nothing (it would open a menu on the real screen).

**Sharing with an AI agent**: point the agent's MCP client at `brain mcp` (instead of the program itself). It then
drives the same browser you see in `brain view`, and when it hits a CAPTCHA or a login it can hand over with
`browser_ask_human`: you do that step in the view and press Done.

```json
{ "mcpServers": { "brain": { "command": "/home/you/.local/bin/brain", "args": ["mcp"] } } }
```

## Using it as an MCP server

**One click:** open a new tab and click **Connect your AI** at the bottom. BrAIn adds itself to every AI app it finds on
your computer. **Choose** next to the button lists them with a switch for each, and BrAIn remembers an app you switch off.

| App | Where BrAIn adds itself |
|---|---|
| Claude Desktop | `claude_desktop_config.json` |
| Claude Code | `claude mcp add --scope user brain` (`~/.claude.json` when the `claude` command can't be found) |
| Codex, and the ChatGPT desktop app | `~/.codex/config.toml` (`[mcp_servers.brain]`) |
| Gemini CLI | `~/.gemini/settings.json` (`gemini mcp add -s user` when the file has comments) |
| Antigravity CLI (`agy`, Google's successor to the Gemini CLI) | `~/.gemini/config/mcp_config.json` (`agy mcp add` when the file isn't plain JSON) |
| Cursor (and Grok Build) | `~/.cursor/mcp.json` |
| GitHub Copilot (VS Code and Copilot CLI) | `~/.copilot/mcp-config.json` |
| Devin Desktop (formerly Windsurf) | `~/.config/devin/mcp_config.json` (`%APPDATA%\devin` on Windows) |
| Windsurf | `~/.codeium/windsurf/mcp_config.json` |

The entry runs `BrAIn mcp`, which attaches to the BrAIn window you have open, on every system. When BrAIn is closed it
stays closed: AI apps start the entry with every session, and BrAIn opens only when the AI first uses a browser tool (on
Windows it opens in the tray and stays there until you open it). Some rules hold for every app:
- A `brain` server you set up yourself is never replaced or removed. Switching an app off removes only the entry that runs
  this BrAIn.
- A settings file that isn't plain JSON is left alone, and so is a `config.toml` that lists its servers in another layout.
  The app's own command makes the change instead when it can.
- Each file except `~/.claude.json` keeps a one-time backup (`<file>.before-brain`).

Reopen the desktop apps afterwards. New command-line sessions have BrAIn at once.

For other clients, or to set it up by hand: point your client at `BrAIn mcp` (stdio). It shares the BrAIn you have open.
On macOS and Linux, pointing a client at the executable alone gives it a browser of its own that closes when the client
disconnects; on Windows that is `BrAIn.exe --standalone`.

### Claude Desktop (`claude_desktop_config.json`)

```json
{
  "mcpServers": {
    "brain": {
      "command": "C:\\Program Files\\BrAIn\\BrAIn.exe",
      "args": ["mcp"]
    }
  }
}
```

macOS:

```json
{
  "mcpServers": {
    "brain": {
      "command": "/path/to/BrAIn"
    }
  }
}
```

Linux (after `install.sh`):

```json
{
  "mcpServers": {
    "brain": {
      "command": "/home/you/.local/bin/brain"
    }
  }
}
```

To open on a specific page at startup, add `"args": ["https://example.com"]`.

**Without a window** (macOS, and Linux on a machine without a display): add `"args": ["--headless"]`. It is the same
browser and the same tools — DOM, JavaScript, screenshots, clicks, cookies — with nothing on screen; on a Mac not even
a Dock icon. Pages still count as visible and animate at full speed, as in a normal tab. To share that browser between
an agent and yourself instead, start it once with `brain start --headless` and give the agent `brain` with
`"args": ["mcp"]`; `brain view` then shows what the agent is doing.

### Typical agent loop

1. `browser_navigate` — go to a URL
2. `browser_snapshot` — get the accessibility tree; interactive elements get
   refs like `e1`, `e2`, …
3. `browser_click` / `browser_type` / `browser_press_key` — act on refs
4. `browser_state` / `browser_screenshot` — verify the result

## Tool surface

| Area | Tools |
|------|-------|
| Navigation | `browser_navigate`, `browser_back`, `browser_forward`, `browser_reload` |
| Page read | `browser_snapshot`, `browser_find`, `browser_describe`, `browser_listeners`, `browser_text`, `browser_html`, `browser_state` |
| Interaction | `browser_click`, `browser_double_click`, `browser_click_at`, `browser_drag`, `browser_type`, `browser_type_text`, `browser_press_key`, `browser_hover`, `browser_scroll`, `browser_scroll_to`, `browser_select_option`, `browser_set_checked` |
| Waits | `browser_wait_for` (element / text / URL / readyState) |
| Capture | `browser_screenshot` (PNG, optional element clip / full page), `browser_pdf` (Windows) |
| Windows/tabs | `browser_tabs`, `browser_new_tab`, `browser_switch_tab`, `browser_close_tab`, `browser_window_resize`, `browser_window_state`, `browser_set_viewport`, `browser_zoom` |
| Diagnostics | `browser_evaluate`, `browser_console_log`, `browser_network_requests`, `browser_cookies` |
| Browser data | `browser_bookmark` (add / remove / toggle / check / list), `browser_history` (list / search / delete / clear), `browser_downloads` (list / wait / cancel / reveal / clear), `browser_import` (bookmarks + history from other browsers) |
| Tab chrome | `browser_tab` (pin / mute / duplicate / move / reopen closed) |
| Privacy | `browser_ghost` (status / on / off / toggle — Ghost mode: nothing saved, every tab private and logged out of all accounts — or, if the user chose "Stay logged in", with a copy of their cookies; the agent can turn it off only if it turned it on, and cannot change that choice) |
| Clipboard, find, save | `browser_clipboard` (read / write), `browser_find_in_page` (Ctrl+F style), `browser_save_page` (DOM to .html) |
| Emulation | `browser_emulate` (user agent, light/dark, offline, geolocation; Windows full, macOS and Linux user agent + colour scheme) |
| Page history | `browser_rewind` (list / read / search the tab's past states — opt-in, see Rewind below) |
| Site APIs | `browser_api_list`, `browser_api_learn` (on / off / status), `browser_api_run`, and one `api_<site>_<name>` tool per endpoint the user approved (see "Site APIs" below) |
| Watching | `browser_watch` (add / list / check / remove — watch part of a page for changes; see Watch this below) |
| Site scripts | `userscript_create`, `userscript_install_template`, `userscript_run`, `userscript_errors`, `userscript_get`, `userscript_list`, `userscript_templates`, `userscript_update`, `userscript_delete` (see Site scripts below) |

Element selectors accept: snapshot refs (`e5`), CSS (`css:#id` or bare
`#id`), text (`text:Sign in`), role+name (`role:button:Submit`), or XPath
(`xpath://button`).

## How it works

```
BrAIn.exe
├── main thread (STA) ── Photino window + OS message loop
└── background task ─── MCP host (stdio transport, logs → stderr)

IBrowserDriver
├── Windows: CdpDriver ─── Chrome DevTools Protocol over
│                          WebView2's --remote-debugging-port
├── macOS:   WebKitDriver ─ objc_msgSend → WKWebView evaluateJavaScript,
│                           results via window.external.sendMessage,
│                           screenshots via CGWindowListCreateImage
└── Linux:   WebKitDriver ─ P/Invoke → WebKitGTK evaluate_javascript (GTK 3),
                            results via window.external.sendMessage,
                            screenshots via webkit_web_view_get_snapshot
```

Notes on the design:

- **Script execution** — released Photino has no JS-eval API (PR
  tryphotino/photino.NET#276 is still open), so Windows uses CDP, macOS
  talks to the WKWebView through the Objective-C runtime directly, and Linux
  calls GTK 3 and WebKitGTK's C API through P/Invoke (`Browser/Linux/`).
- **`brain.js`** is injected into every document: it builds the
  accessibility-tree snapshot, keeps stable element refs between calls, and
  dispatches realistic input events.
- **`chrome.js`** is injected alongside it: a Shadow-DOM-isolated top bar with
  a tab strip (favicons + loading spinner), back/forward/reload/stop/home
  buttons, an editable omnibox with a history dropdown, a loading progress
  bar, a link-hover status bubble and a live security indicator. Every
  tab has its own native view — a WKWebView on macOS, a WebView2 controller on
  Windows, a WebKitWebView on Linux — so switching tabs just shows another view: scroll, form input, JS
  state, audio and in-flight work survive. (Photino itself embeds exactly one
  webview per window, so the extra views are created by BrAIn: `Browser/Mac/WkTabs.cs`,
  `Browser/Win/WinTabs.cs` and `Browser/Linux/LinuxTabs.cs`.) Every tab stays live; background tabs are only
  throttled (on macOS they also leave the window, so WebKit can free their drawing memory and caches). Machines short on RAM can opt in to `BRAIN_MAXLIVE=n` (older Windows
  views are then evicted and reload on demand, scroll restored) or `BRAIN_SUSPEND=1`
  (hidden Windows tabs freeze after 20 s). If per-tab
  views can't be created (or with `BRAIN_PERTAB=0`, or `--no-split` / `--no-toolbar`
  on macOS) all tabs fall back to sharing one view and a switch reloads the page.
  The toolbar has a view of its own too, where no web page runs (`WkBar.cs`, `LinuxBar.cs`; on Windows `WinBar.cs` draws
  it over the pages with DirectComposition, because a child window there can't be see-through).
  It talks to the host over Photino's
  `window.external` bridge (`sendMessage` commands out, `SendWebMessage` state
  pushes in) and auto-hides while screenshots are captured.

  Shortcuts: `Ctrl/Cmd+T` new tab, `Ctrl/Cmd+W` close tab, `Ctrl/Cmd+Shift+T`
  reopen closed tab, `Ctrl/Cmd+L` focus omnibox, `Ctrl+R`/`F5` reload,
  `Esc` stop loading, `Alt+←/→` back/forward, `Ctrl+Tab` cycle tabs,
  `Ctrl+Shift+Y` Rewind.
  Middle-click a tab or link closes it / opens it in a new tab; right-click a
  tab for the tab menu (reload, duplicate, close others/right); drag tabs to
  reorder them; scroll the strip with the wheel. Right-click a picture to
  copy it, save it to Downloads (original bytes), open it in a tab or copy its
  address — also for canvases, CSS backgrounds and pictures under an overlay.
  Pictures are identified from their bytes (PNG, JPEG, GIF, WebP, BMP, AVIF),
  the page's own request is limited to the active tab and ten per half minute,
  and the host-side download refuses addresses on your own network.
- **`[STAThread]` matters** — `Main` must be a synchronous STA entry point;
  WebView2 environment creation fails with `RPC_E_CHANGED_MODE` on an MTA
  thread, and `[STAThread]` on `async Main` is silently ignored.
- **One saved WebView2 profile** (`%LOCALAPPDATA%\BrAIn\webview-data`), claimed
  by the first BrAIn with a lock file, so sign-ins survive restarts, updates and
  crashes. WebView2 environments sharing a folder share a browser process (which
  would break the per-instance debug port), so there is one BrAIn per profile:
  a second start hands over to the running one, and AI apps attach to it through
  `BrAIn.exe mcp` (a Unix socket in `%USERPROFILE%\.brain\`: outside AppData, because an AI app
  installed as an app package, such as Claude Desktop, cannot connect to a socket in there). Only a
  `--standalone` copy running next to it still gets a temporary per-process
  profile (`profile-<pid>`).

## Profiles — a separate you for work, home or a client

A profile has its own **sign-ins and cookies**, **saved passwords**, **history**, **bookmarks**, **session**, **site
scripts**, **camera/mic choices**, **settings** (search engine, toolbar, shortcuts) and **colour**. Each profile opens
in a window of its own, and several can be open at once.

- **Make and manage them** on `about:profiles` (⋮ → Profile → Manage profiles…): add, rename, pick a colour, open,
  delete. A profile can't be deleted while its window is open. Deleting one removes everything it kept.
- **Switch** with the round button next to the Agent sparkle, or ⋮ → Profile. A profile that is already open comes to the front.
- **Tell them apart:** the window title says `BrAIn · Work`. The toolbar and BrAIn's pages take the profile's colour,
  and on macOS the Dock icon shows its name.
- **Where it lives:** what you had before profiles is the main profile, **Personal**, and stays where it was. Every
  other profile has a folder under `profiles/<id>` in BrAIn's data folder. On macOS its sign-ins are in a WebKit store
  of its own, which needs **macOS 14 (Sonoma)** or newer; on macOS 13 you get only the main profile.
- **From the command line:** `brain profiles` lists them, and every command takes `--profile <name>`:
  `brain --profile Work open mail.example.com`. `BrAIn --profile Work` opens that profile's window.
- **AI apps** connected with *Connect your AI* use the main profile. To let an AI drive another one, give it
  `BrAIn --profile Work mcp`.
- **Updates:** the window that installs an update closes the other profiles' windows first (they keep their tabs) and
  opens them all again afterwards.

## Watch this — know the moment a page changes

Right-click a price, a stock label, a score or a status on any page and pick **Watch this for changes**. A ring
around the value says BrAIn is watching it. When it changes, a card drops in under the toolbar: the old value is
struck through, the new one rolls in, with how much it went up or down and a small chart of every reading.
**Open page** takes you there and rings the value with what it was before.

- **Checks happen in the background**, signed in as you, in a hidden page that never becomes a tab, never shows up in
  history, can't open windows or download anything, and stays muted. One check at a time, every 5 minutes to once a
  day (every hour unless you change it).
- **`about:watches`** (⋮ → Library → Watching) lists everything watched with its last value, what it was before and a
  chart of its readings. Check now, open, pause, change how often, or stop watching from there.
- **When BrAIn is in the background**, the Dock icon bounces once (Linux: the window asks for attention) and the card
  waits until you come back.
- **AI agents** can watch pages too with `browser_watch`; those show *added by AI* on `about:watches`. A page's own
  script and an agent's synthetic clicks can't add a watch from the menu: that needs your own click.
- If the value disappears twice in a row, or the page now sends you to another site (signed out?), the card on
  `about:watches` says so. Private tabs and Ghost mode can't watch pages. macOS and Linux; not on Windows yet.

## Get help — show someone the tab you're on

Stuck on a page? ⋮ → **Get help from someone…** makes a link. Send it to someone you trust; it opens in any browser, on
a phone too, with nothing to install. They see your tab and point at things with a pointer that carries their name. If
pointing isn't enough, **Give control** lets them click and type. **Stop** is in the toolbar the whole time.

- **You let them in.** Their name and a four-digit number appear on a card; they read out the number on their screen,
  and if it matches you press **Allow**. The link works once, for ten minutes. A session ends after two hours at most.
- **They see one tab.** Password, card, one-time-code and account-number fields, frames from other sites and BrAIn's
  own cards are cut out of the picture on your computer, before anything is sent. `about:` pages and local files are
  never shown, and when you switch tabs the picture stops until you come back or press *Show them this tab*. Everything
  else on the page is visible to them, so think about which tab you share.
- **Looking comes first; control is a second decision**, for one site. It ends when you move to another site and isn't
  offered on bank and payment pages. While you use the mouse or keyboard yourself, the helper waits.
- **Some buttons stay yours.** What looks like paying, deleting, sending or changing how an account is protected isn't
  pressed for the helper, and neither is a small button that doesn't say what it does: BrAIn outlines it and you press
  it, or not. The check is made again at the moment of the press, so a page can't swap the button in between. It reads
  words, so it can miss one: watch what your helper does. Choosing files, downloads and links that open other apps are
  off for them.
- **Only your own click counts.** A web page or an AI agent can't start a session, let someone in or give control.
- **Encrypted end to end.** The key is in the part of the link after `#`, which browsers don't send to servers. Both
  sides meet at a small relay (`relay/` in this repository, at `brain.gtgroup.dev`) that passes on bytes it can't read
  and stores nothing. BrAIn connects to it only after you press *Get help*.

**If somebody contacts you** about a problem with your computer, your bank or an account and asks for a link, it is a
scam. Get help isn't available with `--no-split` or `--headless`.

To run your own relay: `docker build -t brainrelay relay`, put it behind a web server that serves `website/help/` at
`https://your.site/help/` and passes `/help/ws` on to port 8090 (see `website/nginx.conf`), set
`RELAY_ORIGINS=https://your.site`, and start BrAIn with `BRAIN_HELP_URL=https://your.site/help/`.

## Rewind — time travel for pages

**Off by default** — recording pages costs extra CPU and memory, so nothing
runs until the user turns it on (⋮ → *Rewind — page time travel*, the toolbar
rewind button, or `Ctrl+Shift+Y`; the first open explains the cost and asks
to confirm).

Once on, each page view keeps a compressed timeline of what the tab's page
looked like: a MutationObserver marks the document dirty, and a throttled
capture clones the DOM, strips scripts/iframes/media sources and any
secret-looking form values, bakes in live input state and CSSOM-only styles,
then gzips it (in-page `CompressionStream`, falling back to host-side gzip).
The throttle adapts to how expensive a capture is (~2.5% of a core worst
case), identical snapshots are deduplicated by hash, and the store evicts by
age, total bytes and per-tab count — all configurable from the ⚙ menu.

The Rewind bar has a scrubber (right end = Live), prev/next steppers, a text
search across snapshots, and a frozen `srcdoc` viewer (sandboxed,
script-less, links inert). Snapshots live **in memory only** — private tabs,
login pages and excluded sites are never recorded, and closing a tab drops
its history.

The agent can read the timeline through `browser_rewind` — but only if the
user separately allows it (⚙ → *Let the AI agent read this history*). When
allowed, action tool calls also leave `agent · <tool>`-tagged snapshots so
the timeline shows what the agent did.

## Activity log & flows

**Activity log.** Every MCP tool call is recorded (time, tool, arguments, result,
duration, page URL) in `calls.jsonl` in the app data folder, newest 1,000 kept.
Clicks and typing also store *stable locators* (`css:#id`, `role:button:Save`,
`text:Next`, …) next to the ref the agent used, because refs like `e7` change on
every page load. Password fields, `autocomplete="cc-*"` inputs and cookie values
are masked (`••••••`) and never written to disk.

**Flows** are saved, parameterised replays of a task. They appear to agents as
real tools named `flow_<name>`.

1. An agent finishes a task and calls `browser_activity` to see its call ids,
   then `browser_save_flow(name, description, callIds, parameters)` where each
   parameter gives the literal `example` value to replace with `{{name}}`.
   Read-only and failed calls are dropped; masked secrets become required
   arguments (`secret_1`, …) and are never stored.
2. This only creates a **proposal**. Nothing is callable until you open
   **⋮ → Flows & activity → Pending approval**, review/edit the steps, and approve.
3. Approved flows live in `flows/<name>.json` and are registered with the MCP
   server at runtime (clients are notified via `tools/list_changed`; if a client
   does not refresh its tool list, agents can use `browser_run_flow`).

You can also build one yourself: **Activity** tab → tick calls → *Make flow from
selected*, or *+ New flow*. The editor shows every step; use *Edit as JSON* for
full control. A step is `{ "tool": "browser_click", "args": {"element": "role:button:Save"},
"alts": ["css:#save"], "optional": false }`; strings may contain `{{param}}`.
When a step runs, `args.element` and then each `alts` locator are tried until one
resolves on the page. If a step fails, the flow stops and tells the agent which
step and what the page shows, so it can finish manually.

Allowed step tools: navigate/back/forward/reload, click, click_at, double_click,
hover, type, type_text, press_key, select_option, set_checked, scroll,
scroll_to, wait_for, text, evaluate, new_tab, switch_tab, upload. Cookies and
screenshots are deliberately excluded. Because an approved flow can run
`browser_evaluate`, only approve flows you have read.

### Site APIs — every website becomes an API

BrAIn can learn how a website talks to its own backend and turn that into tools an
agent calls directly: no clicking, no screenshots, and it works on sites with no
public API, because the calls run **as you, inside a tab on the site**.

1. **Learn.** Open the site, then **⋮ → Learn this site's API** (or `browser_api_learn`).
   The page reloads and BrAIn watches the JSON `fetch`/XHR requests the site's own
   scripts make, including GraphQL. Only while you let it learn that site, never in
   Ghost mode or a private tab.
2. **Compile.** Requests are grouped into endpoints: ids in the path become
   arguments, query strings, JSON bodies and GraphQL variables become typed
   arguments, and the answer's shape is recorded. Sign-in/token endpoints, analytics,
   third-party hosts and anything with a secret in the URL are never learned.
3. **Review.** Drafts appear in `about:apis` (⋮ → Site APIs). Nothing is callable until
   you approve it there: rename it, edit the description, path and arguments, read the
   masked example answer. Only that internal page can approve; a web page cannot.
4. **Use.** Approved endpoints are live MCP tools named `api_<site>_<name>` (clients are
   notified via `tools/list_changed`; otherwise agents can use `browser_api_run`).
   Calls that change data, and endpoints with a sensitive-looking path, **ask you every
   time** through the Seatbelt card.

5. **Document (optional).** **Export docs…** on a site in `about:apis` writes, for the boxes you tick,
   an **OpenAPI 3** file (`<site>-openapi.json`) with a summary and description on every
   operation, argument, field and security scheme, and/or a **full Markdown reference**
   (`<site>-api.md`: overview, a table of endpoints, per endpoint the arguments, an example
   agent tool call and `curl`, the GraphQL document, and the response fields with a masked
   example). Approved endpoints only, or drafts too. Files go to Downloads; they never
   contain a token or cookie value.

What is stored (`apis/<site>.json`, plain JSON you can read): URL templates, argument
types, harmless header values, and a trimmed, masked example answer. What is not: tokens,
CSRF values and cookies. Of a credential-like header only the *name* is kept; its value
stays in the page's memory, and a call made from that page sends the value the site
itself sent. If a call needs a token the page has not sent yet, BrAIn loads the site in a
helper tab (closed afterwards) so the site's own start-up requests provide it.

### Trusted sites — where your AI doesn't have to ask

By default BrAIn asks you before an AI pays, deletes, sends or agrees to something (the Seatbelt card), on every site.
For the sites where you don't want to be asked, keep a list: `trusted-sites.txt` in the profile's data folder
(`%LOCALAPPDATA%\BrAIn` on Windows, where the tray menu's *Sites where AI doesn't ask me first…* opens it;
`~/Library/Application Support/BrAIn` on macOS; `~/.local/share/BrAIn` on Linux). One site per line; BrAIn reads the file
again whenever you save it.

```
credo.ge            only credo.ge itself
*.credo.ge          credo.ge and everything under it: mail.credo.ge, a.b.credo.ge
mail*.credo.ge      a * elsewhere stands for any characters: mail.credo.ge, mail2.credo.ge
# a note
```

- On a listed site the questions are skipped for risky clicks and Enter, for scripts that do the same, and for learned site
  API calls that change data. A frame from another site inside a trusted page is not trusted.
- An address is accepted (`https://mail.credo.ge/inbox` means `mail.credo.ge`); ports are ignored. A line with only `*`, or
  a whole top-level domain (`*.com`), is refused: every site is what full control is for. Be careful with a `*` that is not
  at the start: `intranet.*` also matches `intranet.somebody-else.com`.
- What still asks or is refused there: showing a site's real login tokens and cookies (allowed once at a time), credential
  files, saved passwords.
- No AI tool can read or change the list.
- **What it does not protect against:** the list says where an AI may act unasked, not what it read before. A page on
  another site with hidden instructions can still send the AI to a trusted site and have it act there. Put sites on the
  list where that is acceptable; leave your bank off it.

**Full control** (the toolbar button, or the Windows tray menu) is the same for every site at once, plus agent scripts and
flows that are live at once. It is off unless you turn it on.

### Agent indicator & pause

Once an agent calls a tool, an **Agent** button appears in the toolbar. It pulses
(with a sweep along the toolbar's bottom edge) while a tool call runs. Click it,
use ⋮ → *Pause agent*, or press `Ctrl+Shift+.` to pause: action tools
(click, type, navigate, flows…) then return a `BLOCKED` error telling the agent to
wait, running flows stop before their next step, and read-only tools (state,
snapshot, text, screenshot…) keep working. The button turns amber and counts
blocked attempts. Click again to resume. Pause is per app run (not persisted).

**Agent cursor.** When an agent acts on the page in front of
you, an "AI" pointer glides to the spot first: a ring marks a click, an outline
marks the field being typed into, and it fades a couple of seconds later. BrAIn
draws it on top of the page, so websites cannot see or fake it and it is not in
the agent's screenshots. A background tab, a hidden window and headless mode get
none, and nothing waits for it there.

## Site scripts — JavaScript that runs itself

Open the **Personality** page (⋮ → Personality, or `about:personality`) to manage
scripts that BrAIn runs automatically every time a matching site loads.

- **Write your own** — a name, URL patterns (`example.com` covers subdomains,
  `*.site.com/blog/*`, `https://x.com/*`, or `*` for every site) and JavaScript. The
  code runs once per page load after the DOM is ready, with full DOM access.
- **Quick tweaks** — one-click templates: auto-reject cookie banners (rejects,
  or opens *Settings*, switches the optional categories off and saves; never
  presses Accept; leaves a panel you opened yourself alone), remove
  newsletter pop-ups, un-stick fixed bars, stop autoplaying video, unlock
  copy & right-click, dark mode, YouTube cleanup, grab video captions.
- **Let an agent write it** — `userscript_create` saves a script an agent wrote.
  Agent scripts are **drafts**: nothing an AI writes runs until you review the code
  and switch it on. Agents can test with `userscript_run`, debug with
  `userscript_errors`, and revise with `userscript_update`; they cannot modify or
  delete scripts you wrote.
- **See and control what runs** — a `</>` toolbar button lists the scripts
  matching the current page and pauses one per site. Errors (including ones thrown
  later from timers and observers) show on the script's row with a ready-to-paste
  fix prompt for your agent.

Scripts are stored in `userscripts.json` next to the other profile data.

## Page load vs Chrome

25 real sites opened as 25 tabs in a single window (tabs never closed), `loadEventEnd` timing per page.
macOS, Apple Silicon, same machine, same network, sequential runs, Chrome 131, October 2026.
Data and methodology: [BENCHMARK.md](BENCHMARK.md).

Page-load speed is competitive: BrAIn won 11 of 24 comparable sites and Chrome won 13, mostly within TTFB
variance. Notable BrAIn wins: GitHub −67%, NYT −64%, Cloudflare −43%, Forbes −28%.

<details>
<summary><b>Per-site load times</b> (ms, loadEventEnd — click to expand)</summary>

| Site | Chrome | BrAIn | Winner |
|---|---:|---:|---|
| example.com | **369** | 399 | Chrome +8% |
| news.ycombinator.com | 1,459 | **1,017** | BrAIn −30% |
| en.wikipedia.org | **1,120** | 1,346 | Chrome +20% |
| stackoverflow.com | 928 | **135** | BrAIn −85% |
| developer.mozilla.org | 937 | **921** | ≈ tie |
| github.com | 4,469 | **1,452** | BrAIn −67% |
| bing.com | **1,572** | 1,951 | Chrome +24% |
| arstechnica.com | **4,804** | —* | Chrome |
| apple.com | **2,072** | 2,948 | Chrome +42% |
| cloudflare.com | 3,857 | **2,206** | BrAIn −43% |
| reddit.com | **3,000** | 3,382 | Chrome +13% |
| amazon.com | **1,830** | 5,070 | Chrome 2.8× |
| youtube.com | 1,902 | **1,726** | BrAIn −9% |
| bbc.com | —* | **5,146** | BrAIn |
| cnn.com | —* | —* | n/a |
| nytimes.com | 7,120 | **2,580** | BrAIn −64% |
| twitch.tv | **2,721** | 2,925 | Chrome +8% |
| medium.com | **1,836** | 2,969 | Chrome +62% |
| forbes.com | 11,767 | **8,505** | BrAIn −28% |
| weather.com | —* | **6,941** | BrAIn |
| ebay.com | **2,751** | 3,430 | Chrome +25% |
| imdb.com | **2,046** | 2,667 | Chrome +30% |
| wordpress.com | 3,583 | **3,268** | BrAIn −9% |
| office.com | **1,603** | 2,467 | Chrome +54% |
| x.com | **2,236** | 2,614 | Chrome +17% |

*`*` = load event never fired inside the 30 s budget in that run.*
*Single samples; sub-~200 ms deltas are within noise. Full context in BENCHMARK.md.*

</details>

## Known limitations

- Windows PCs joined to a company (domain or Microsoft Entra ID): Microsoft's sign-in pages may use the Windows account, so
  work apps that only open on company PCs can recognise this one. Tabs then run in a browser process of their own.
  `BRAIN_WORK_SIGNIN=0` turns it off. Not yet tried on such a PC.
- Windows is tested on Windows 11 in a virtual machine only. The toolbar has a view of its own there since 1.17.0; if
  it misbehaves, `--no-split` puts it back into the page (without Get help), and `BRAIN_PERTAB=0` brings back one
  shared view for all tabs. Diagnostics go to `%LOCALAPPDATA%\BrAIn\brain.log`.
- `browser_pdf` is Windows-only (CDP `Page.printToPDF`).
- Agent clicks and drags (`browser_click`, `browser_click_at`, `browser_drag`) never touch your mouse or other apps:
  macOS hands genuine (trusted) mouse events to the page's own view, Linux delivers GDK mouse events to it, Windows uses
  the web engine's own input. The pointer does not move and BrAIn is not raised or clicked through. A drag presses,
  moves in small steps about a frame apart and releases, so sliders, sortable lists, maps and puzzle pieces follow it.
  HTML5 drag and drop (`draggable="true"`) can't be finished by input events on any system, so for those the page gets
  script-made drag-and-drop events instead.
- While an AI agent is working, and for 90 seconds after its last tool call, pages keep running on macOS even when
  nobody can see BrAIn's window (covered, on another Space, behind a full-screen app). Normally macOS treats such a
  page as hidden: animations stop at their first frame and timers slow down, so a pop-up or puzzle that fades in never
  appeared in the agent's screenshots. After that the usual power saving is back. A minimized window still sleeps.
  On Linux (tested on X11) such pages keep running anyway; Windows is unchanged.
- Linux is new: tested on Ubuntu 24.04 in a virtual desktop (X11, and Wayland without pointer input); there is
  no Touch ID (the password vault asks for your account password instead); see [Linux](#linux) for what to try when something is off.
