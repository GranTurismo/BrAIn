# Changelog

All notable changes to BrAIn. Releases and installers: https://github.com/GranTurismo/BrAIn/releases

## 1.21.1 — 2026-12-24

**Scope:** **Windows** only.

### Fixed
- **Claude Desktop could not reach the BrAIn that was open.** Every tool call ended in *BrAIn could not be opened*, although
  BrAIn was running. Claude Desktop is installed as a Windows app package (MSIX), and Windows gives such an app, and every
  program it starts (so also its `BrAIn.exe mcp`), its own view of `%LOCALAPPDATA%`. BrAIn's control socket was a file in
  there (`%LOCALAPPDATA%\BrAIn\brain.sock`), and a Unix socket cannot be connected to through that view (`WSAEINVAL`, "An
  invalid argument was supplied"). The socket is now in `%USERPROFILE%\.brain\`, outside AppData, where a packaged app
  and everything else see the same file. That folder is as private as the old place: it is inside your own user folder.
- **No more hidden BrAIns left behind.** When the bridge could not reach BrAIn it started one, which could not reach the
  first one either and then started *next to it*: in the tray, with a temporary profile, signed out, and unreachable. Each
  failed tool call left one more. A BrAIn that is started for the tray while another one holds the profile now ends instead,
  and says why in the log. (Started by hand it still opens next to a stuck one, as before.)
- A BrAIn started in the moment the previous one was still closing now waits for it and takes over, instead of giving up on
  the profile after 20 seconds.

### Changed
- **The log says what the bridge did.** `%LOCALAPPDATA%\BrAIn\brain.log` now has a line when an AI app's bridge starts
  (whether it runs inside an app package, and which socket it uses), when it attaches, and when it cannot, with the socket
  error's name and number. The answer an AI app gets when BrAIn could not be opened carries the reason too.
- New in CI: `scripts/windows/packaged-attach-test.ps1` runs the AI app's side inside a throwaway app package, which is the
  case the 1.21.0 test did not cover.

## 1.21.0 — 2026-12-24

**Scope:** almost all of it is **Windows**. Two additions are for **every platform**: trusted sites, and what AI apps are
told when they connect. macOS and Linux are otherwise as they were.

### Added
- **Windows: one BrAIn, and your AI works in it.** Up to 1.20 every AI app started a BrAIn of its own. While your own BrAIn
  was open, that second one could not use your saved profile, so the AI got an empty browser: signed out of everything, none
  of your tabs. Now there is one BrAIn per profile and AI apps attach to it, as on macOS and Linux:
  - The AI has **your sign-ins and cookies**. A tab it opens is a tab in your window, already logged in where you are.
  - It can **use the tabs you opened yourself**: `browser_tabs` lists them all, and every tool takes a tab id.
  - **Several AI apps at once** share the same browser.
  - An entry made by an older version (the app runs `BrAIn.exe` with no `mcp`) now attaches too. Nothing has to be redone.
  - When BrAIn is closed or updated, the AI app's session stays alive: its next tool call opens BrAIn again.
- **Windows: BrAIn stays running, in the tray.** Closing the window (or its last tab) hides it; the tabs and their pages stay
  alive. Click the tray icon to get the window back, right-click for the menu: *Open*, *New tab*, *Connect Claude and my
  other AI apps*, *Sites where AI doesn't ask me first…*, *AI never asks me, on any site (full access)*, *Start with
  Windows*, *Keep running when I close the window*, *Quit*.
  An AI app that works while the window is hidden leaves it hidden: BrAIn never pops up by itself. Open it from the tray
  icon when you want to watch.
- **Windows: starts with Windows.** An installed BrAIn starts in the tray when you sign in. The tray menu, or Windows'
  own *Startup apps* page, turns that off.
- **Windows: connects itself to Claude.** The first time an installed BrAIn runs, it adds itself to Claude Desktop and Claude
  Code when they are on the computer (reopen Claude Desktop once afterwards). *Connect your AI* on the new tab page and the
  tray menu do the same for every other AI app, as before.
- **Windows: starting BrAIn again** while it runs brings its window to the front (also out of the tray), and
  `BrAIn.exe https://example.com` opens that address as a tab in it.
- **Every platform: trusted sites.** A list of sites where your AI acts without asking you first. Everywhere else BrAIn
  still shows its card before the AI pays, deletes, sends or agrees to something, and waits for you.
  - The list is a text file, `trusted-sites.txt` in the profile's data folder, one site per line. On Windows the tray menu
    opens it (*Sites where AI doesn't ask me first…*). Save it and BrAIn uses the new list at once.
  - `credo.ge` is that host only. `*.credo.ge` is credo.ge and everything under it. A `*` elsewhere stands for any
    characters (`mail*.credo.ge`). An address works too (`https://mail.credo.ge/inbox`).
  - A line with only `*`, or a whole top-level domain (`*.com`), is not accepted: every site is what full control is for.
  - No AI tool can read or change the list. What is only ever allowed once (showing a site's real login tokens) still asks
    on a trusted site, and saved passwords and credential files stay out of reach.
  - It says where the AI may act unasked, not what it read before: a misleading page elsewhere can still send it to a
    trusted site. List the sites where that is acceptable to you.
- **Full control stays off by default**, as before. On Windows the tray menu can turn it on (after the same warning as the
  toolbar's) and off.
- **Every platform: AI apps are told whose browser this is.** When an AI app connects, BrAIn now tells it that it is in your
  own browser, to look at your open tabs first, and to open a tab of its own for its work instead of navigating the tab you
  are looking at.
- **`brain show` / `brain hide`**: bring the window to the front, or (Windows) send it to the tray.
- **Windows: the `brain` command.** `BrAIn.exe mcp`, `start`, `stop`, `status`, `open`, `read`, `snap`, `click`, `tabs`, `call`
  and the rest now work on Windows. BrAIn is a windowed program, so a plain console shows their output only when it is piped
  or redirected (`BrAIn.exe status | more`). `brain view` stays on macOS and Linux.

### Changed
- **Windows: `BrAIn.exe` started by an AI app is a bridge**, not a browser. The pre-1.21 behaviour (a BrAIn of its own for
  that app, closed when the app disconnects) is `BrAIn.exe --standalone`.
- **Windows: the installer** quits a running BrAIn (and the bridges AI apps hold open) before it replaces the files.

### Notes
- `BRAIN_TRAY=0` runs BrAIn without the tray: closing the window closes BrAIn, as before.
- Other profiles' windows have no tray icon and close as before.

## 1.20.0 — 2026-12-24

**Scope:** the change is for **Windows** PCs that belong to a company. macOS, Linux and other Windows PCs get the new
version number and nothing else. Built but not run on Windows, and not yet tried against a company's sign-in.

### Added
- **Windows: signing in to work apps that only open on company PCs.** Some companies let Teams, Outlook and other
  Microsoft 365 apps open only on PCs joined to them. BrAIn never passed on which PC it runs on, so their sign-in ended
  with *You can't get there from here* (error 53001, "Device identifier: Not available"). On a PC joined to a company's
  domain or to Microsoft Entra ID, BrAIn now lets Microsoft's sign-in pages use the Windows account, as Edge does. The
  company still decides what it lets in.
- This also means that Microsoft sites can open already signed in on such a PC, for you and for an AI agent you let
  control BrAIn. To turn it off, set the environment variable `BRAIN_WORK_SIGNIN=0` and restart BrAIn. Private tabs don't
  use the Windows account. Home PCs, and personal PCs with only a work account added, are unchanged.

## 1.19.0 — 2026-12-18

**Scope:** **every platform** (macOS, Windows, Linux). Tried on macOS and Linux; Windows was built but not run this time.

### Added
- **BrAIn tells you when an update is waiting.** A few seconds after it starts, BrAIn looks for a newer release by itself.
  When there is one it can install, a card appears at the top right of the window: **Update now** downloads, verifies and
  installs it, then restarts BrAIn; **Later** closes the card and it comes back the next time BrAIn starts. Before, the
  check only put a *NEW* badge in the menu. You see nothing when you are up to date, offline, or on a build that can't
  update itself.
- **Connect your AI: Antigravity CLI.** Google's Antigravity CLI (`agy`, which took over from the Gemini CLI) is now one of
  the apps the button connects, with its own switch next to Gemini CLI. BrAIn adds itself to
  `~/.gemini/config/mcp_config.json` and leaves everything else in that file (your other servers, permissions) as it was;
  a `brain` server you set up yourself is never replaced.

### Fixed
- **An update card on screen no longer vanishes when the page changes behind it.** It was drawn only from the one message
  that raised it, so a new page loaded in the in-page toolbar mode (`--no-split`) wiped it.

## 1.18.0 — 2026-12-17

**Scope:** **every platform** (macOS, Windows, Linux), except where a line names one. Dragging on Windows was built but
not tried on Windows this time.

### Added
- **Agents can drag.** `browser_drag` presses, moves in small steps and releases: sliders, sortable lists and boards,
  maps, puzzle pieces. In a terminal it is `brain drag`. Like an agent's clicks it is genuine input that stays inside
  BrAIn: your mouse doesn't move and no other app is touched. Draggable list items (HTML5 drag and drop) are dropped on
  their target too. Where a drag ends on a pay, delete or send button, it is checked like a click on that button.

### Fixed
- **macOS: an agent working in a window you couldn't see got half a page.** When BrAIn's window was covered, on
  another Space or behind a full-screen app, macOS paused its pages: animations stopped at their first frame, so
  pop-ups and puzzles that fade in never showed up in the agent's screenshots. Now pages keep running while an agent
  works and for 90 seconds after its last action; then the usual power saving is back. A minimized window still sleeps.
  Linux pages kept running anyway; Windows is unchanged.

## 1.17.0 — 2026-12-16

**Scope:** **every platform** (macOS, Windows, Linux), except where a line names one. Windows was tested on Windows 11 in a
virtual machine.

### Added
- **Get help.** Stuck on a page? ⋮ → **Get help from someone…** makes a link for someone you trust. It opens in any
  browser, on a phone too, with nothing to install:
  - They see the tab you're on and point at things; their pointer, with their name, is on your page. If that isn't
    enough, **Give control** lets them click and type. **Stop** is in the toolbar the whole time.
  - You let them in: a card shows their name and a four-digit number to compare. The link works once, for ten minutes.
  - Password, card, code and account-number fields and frames from other sites are cut out of the picture before it
    leaves your computer. Your other tabs, history and files are never shown.
  - Control is for one site and isn't offered on bank and payment pages. Paying, deleting, sending and changing an
    account's protection wait for your own click; downloads and choosing files are off.
  - Encrypted end to end: the relay both sides meet at can't read anything. BrAIn connects to it only when you press
    *Get help*. No web page and no AI agent can start a session or say yes for you.
- **You can see where the agent acts.** An "AI" pointer glides to the spot before an agent clicks, types or hovers on
  the page in front of you, and fades afterwards. Websites can't see it and it isn't in the agent's screenshots.

### Changed
- **Windows: the toolbar is separate from the page**, as on macOS and Linux. Websites no longer run in the same page as
  BrAIn's buttons, so they can't press them or cover them, and the page sits below the toolbar instead of behind it. The
  Agent panel opens beside the page instead of over it.
- Windows: on a screen set to 150 or 200 % the window opens at a useful size instead of a very small one.

### Fixed
- **Find in page** took only the first letter: the first match took the keyboard away from the find bar. Now the whole
  word arrives and the match you're at is marked in orange.
- An agent's clicks landed beside their target when the page was zoomed in or out.
- Esc closes the right-click menus.
- The address field on the new tab page is empty again, instead of saying "newtab" and "Not secure".
- **Windows:** History, Passwords, Profiles and Flows stayed empty since 1.15.0.
- Windows: pages that set no background colour were black text on a dark background. They are white now, as in other
  browsers.
- Windows: pressing Alt stopped the page, and every AI tool with it, until the next click or Esc.
- Windows: the first F11 did nothing, and full screen left white strips at the edges. A video's full-screen button only
  filled the window. Both fill the screen now, and leaving brings back the same window.
- Windows: maximizing stops at the taskbar, and double-clicking the toolbar maximizes and restores.
- Windows: the address of a link under the mouse was shown twice, one over the other.
- Linux: the page jumped 8 pixels to the left behind an open menu or card.

## 1.16.1 — 2026-12-16

**Scope:** every platform gets 1.16.1. **macOS and Linux:** the fix below. **Windows:** only the version number; there an
AI app still opens BrAIn when it connects.

### Fixed
- **AI apps no longer open BrAIn just by starting.** After **Connect your AI** (or with `BrAIn mcp` set up by hand), every
  new session of Claude Code, Claude Desktop, Codex and the others opened BrAIn, even when the AI never browsed. Now
  BrAIn opens only when the AI first uses a browser tool. There is nothing to reconnect: updating is enough.
- Until then the AI still sees every tool, your saved flows and site APIs included.
- A script that pipes its whole request into `BrAIn mcp` and closes it now gets its answer even when BrAIn had to start.

## 1.16.0 — 2026-12-14

**Scope:** every platform gets 1.16.0. **macOS and Linux:** Watch this, below. **Windows:** only the version number;
Watch this isn't built there yet (the menu item doesn't appear).

### Added
- **Watch this.** Right-click a price, stock label, score or status and pick **Watch this for changes**:
  - BrAIn checks it in the background, signed in as you, in a hidden page: no tab, no history, no pop-ups, no
    downloads, muted. Every 5 minutes to once a day (every hour by default), one check at a time.
  - When it changes, a card drops in under the toolbar. The old value is struck through and the new one rolls in, with
    the change in % and a chart of the readings. **Open page** goes there and rings the value with what it was.
  - When BrAIn isn't in front, the Dock icon bounces once (Linux: the window asks for attention) and the card waits.
  - **about:watches** (⋮ → Library → Watching) lists everything watched: check now, open, pause, how often, stop.
  - It says so when the value is gone twice in a row, or when the page now opens another site (signed out?).
  - Spacing and letter case don't count as a change ("$ 99.00" is "$99.00").
- **`browser_watch`** MCP tool (add / list / check / remove) lets agents watch pages too; those are marked *added by
  AI*. Adding from the page menu needs a person's own click: an agent's synthetic click or a page's own script is
  refused. A selector that isn't valid CSS is refused without adding anything.

## 1.15.0 — 2026-12-14

**Scope:** **every platform** (macOS, Windows, Linux). Extra profiles on macOS need macOS 14 (Sonoma) or newer. Windows
was not run; it is compile-checked only.

### Added
- **Profiles.** Each profile is a separate you, with its own:
  - sign-ins, cookies and saved passwords;
  - history, bookmarks and session;
  - site scripts and camera/mic choices;
  - settings (search engine, toolbar, shortcuts) and colour.
- Each profile opens in a window of its own, and several can be open at once. Make, rename, recolour and delete them on
  **about:profiles** (⋮ → Profile → Manage profiles…). Switch with the round button next to the Agent sparkle.
- The window title names the profile, and the toolbar and BrAIn's pages take its colour. On macOS the Dock icon shows
  its name.
- What you had before becomes the main profile, **Personal**. Nothing moves.
- Command line: `brain profiles` lists them, and any command takes `--profile <name>`
  (`brain --profile Work open example.com`). `BrAIn --profile Work` opens that profile's window.
- AI apps connected with **Connect your AI** use the main profile. Another profile's new tab page says so; to let an AI
  drive that profile, give it `BrAIn --profile <name> mcp`.
- **Updating with several profiles open:** the window that installs the update closes the others first (they keep their
  tabs) and opens them all again afterwards. If one won't close, the update waits and says which.

### Changed
- **More room for tabs.** The toolbar's extras take less space, so more tabs fit beside the address bar (at 1280
  px wide with full control on: all 8 test tabs instead of 3):
  - Full control is a small red ⚠ badge with the time left (∞ when always on); its tooltip and the red line along the
    toolbar still say what it means.
  - The Agent button is just its sparkle; its dot still shows when an agent is working.
  - The Ghost pill shows the ghost and *Logged out* / *Logged in*, without the word Ghost.
  - The address bar rests at 300 px instead of 380 (it still widens over the tabs while you type), and the toolbar
    buttons are a little narrower.

### Security
A whole-code security review, fixed without adding any new questions: hard limits and hiding instead.

**Web pages and BrAIn**
- A web page can no longer send BrAIn commands by replacing a built-in JavaScript function, or by posing as one of
  BrAIn's own pages (`data:` pages no longer count as BrAIn's). BrAIn's pages are recognised by a secret mark that
  changes every launch.
- Each BrAIn page can use only its own commands: the history page can't touch passwords, the new tab page can't change
  site scripts.
- A page can't open `javascript:`, `data:` or local `file:` addresses through BrAIn.
- A page can't use the clipboard, Rewind or the flow recorder through BrAIn without a real click or key press from you.
- The toolbar and side panel can't be navigated away to another page (macOS and Linux).
- Linux: web pages can no longer read the clipboard without asking.
- DevTools scripts run in their own tab only.
- Rewind's timeline is drawn inside the page, so a page now gets only its own site's snapshots, not other sites you
  visited in that tab.
- A page's icon address can't make BrAIn fetch from your computer or local network (router pages, local services). A
  local site's own icon still shows.
- Console messages and network entries stay with the tab they came from. A private tab's never show up in another
  tab's DevTools or in an agent's general list.

**AI agents**
- Agents see a page the way you do. Text hidden from people (white on white, zero size, off screen, see-through,
  clipped away) is left out of what they read, so it can't steer them.
- Visible text on a page that is written to an AI ("ignore your previous instructions…") is passed on with a warning
  that it comes from the page, not from you.
- Password fields always show as hidden to agents.
- An agent can't approve its own work: turning on a site script, approving a flow or a site API, and revealing or
  deleting a saved password all need your own click. An agent's click or a page's script is refused, and the page says
  why. Agents can still read and use every other BrAIn page.
- Credential files of AI apps and developer tools (Codex, Gemini, Claude, GitHub CLI, Terraform, Cargo, Vault…) and
  macOS's cookie and WebKit folders are added to the files agents can never read.
- Every spelling of a `file:` address is checked.
- A tab that ends up showing a protected file (through a link or a script) can't be read by any tool.
- A local web page can read only the files in its own folder, and nothing at all when it sits directly in your home
  folder.
- Agent-run flows follow the same rules as the agent itself.
- Ask mode:
  - Return, Space and key combinations ending in Enter count as a press.
  - A long button label no longer skips the question.
  - `userscript_run` is judged like `browser_evaluate`.
  - Button labels in German, French, Spanish, Italian, Portuguese, Turkish and Polish count too (English, Russian and
    Georgian already did).
  - An agent's script can't click, or submit a form through, a pay / delete / send / confirm button. It is told to use
    `browser_click`, where you are asked as before.
- Script errors reach the agent with their message on macOS and Linux (they arrived as a stack trace or a generic error).
- HAR files an agent exports hide tokens, cookies and passwords. A private tab's network log is never written to
  disk.
- Secret-looking address parameters (`code`, `sig`, `token`, `X-Amz-Signature`…) are hidden in network lists.
- Script results and revealed secrets are no longer kept in the activity log on disk.
- Script errors a page reports for a site script are marked as the page's own text for agents.
- `browser_clipboard` refuses to read a password: one copied from BrAIn's password list, or one a password manager
  marked secret.

**Saved passwords**
- **Copy password** is now done by BrAIn itself after Touch ID or your system password.
- The copy is marked secret, so clipboard history apps and Universal Clipboard skip it.
- It is cleared after 90 seconds, unless you copied something else since.

**Your computer**
- Temporary files, update downloads and screenshots go to a private folder of yours, not the shared `/tmp`.
- An update is checked again right before it is installed.
- The `brain` command checks that its socket belongs to you before talking to it.
- Terminal output from pages can't carry terminal control codes.
- Downloads are marked as downloaded (macOS quarantine).
- "Show in Finder" / "Show in folder" can't be tricked by a file name.
- Logs keep only the site of an address, and nothing for private tabs.
- Linux: camera/mic answers are remembered per site and per private-or-not.
- A sign-in pop-up opened from a private tab stays private: links it opens become private tabs, and camera/mic answers
  given in it aren't remembered.
- A sign-in prompt from another site embedded in the page is cancelled.
- The Ollama default is `127.0.0.1`.
- Backups of AI app configs are readable only by you.

## 1.14.0 — 2026-12-14

**Scope:** **every platform** (macOS, Windows, Linux).

### Added
- **Connect your AI in one click.** The pill at the bottom of a new tab now offers **Connect your AI** when an AI app on
  your computer doesn't know BrAIn yet. One click adds BrAIn to every app it finds:
  - Claude Desktop and Claude Code.
  - Codex, which the ChatGPT desktop app shares.
  - Gemini CLI.
  - Cursor.
  - GitHub Copilot in VS Code and Copilot CLI.
  - Devin Desktop (formerly Windsurf) and older Windsurf installs.
- **Choose** next to the button lists the apps found, with a switch for each. BrAIn remembers an app you switch off and
  doesn't offer it again.
- On macOS and Linux the entry runs `BrAIn mcp`, which works in the BrAIn window you already have open.
- Reopen the desktop apps once to start using it. New command-line sessions have it at once.
- Your setup is kept safe:
  - A `brain` server you set up yourself is never replaced or removed.
  - A settings file BrAIn can't safely edit is left alone, and the pill says so.
  - Each file except `~/.claude.json` keeps a one-time backup.
  - Only BrAIn's own new tab page can do this, never a website.

## 1.13.1 — 2026-12-13

**Scope:** **every platform**. Fixes from a test of saved passwords, cookies and sessions. **Windows** gets the biggest
changes: sign-ins survive restarts, the password unlock really checks your Windows sign-in, and no web page can pass
itself off as BrAIn's Passwords page. Windows was not run for these; they are compile-checked only.

### Fixed
- **Windows: no longer signed out of every site after a restart, update or crash.** Site data lived in a folder per run
  that the next launch deleted. BrAIn now keeps one saved profile (`%LOCALAPPDATA%\BrAIn\webview-data`) and brings the
  last session's sign-ins over on the first start after the update. A second BrAIn running at the same time gets a
  temporary profile.
- **Windows: the password unlock prompt checks what you type.** Any text used to unlock the vault. It now signs the typed
  password or PIN in with Windows, checks that it is your account, and wipes it from memory afterwards.
- **No web page can pose as BrAIn's own pages.** A site could set a marker and be treated as the Passwords page, which
  on Windows let it list saved logins and ask to reveal them. BrAIn's pages now carry a secret only BrAIn writes, and
  the address of a tab always comes from the browser engine, never from the page.
- **Saved passwords:**
  - The "Save password?" card no longer carries the password into the page. After a sign-in that moves you to another
    site, that site sees only a masked user name.
  - A site can't offer to save a login for another site.
  - A vault BrAIn can't open (locked or refused keychain/keyring) is never written over. Logins saved meanwhile are kept
    until you quit and written as soon as the key is available, and the card says so instead of pretending.
  - A vault whose key is gone is kept aside as `passwords.dat.unreadable-…` (only when you save something new), never
    deleted.
  - macOS: BrAIn never replaces the shared Keychain key, which could make another profile's passwords unreadable.
  - Two BrAIn processes on one profile no longer erase each other's saved logins.
  - `passwords.dat` is readable by you only (macOS, Linux).
  - Importing passwords keeps the ones BrAIn already has and writes the vault once.
- **Private tabs:** links, pop-ups and duplicates opened from a private tab stay private. Where a tab can't be kept
  private (Windows on an old WebView2 runtime, or a single-view mode), BrAIn refuses to open one instead of opening a
  normal tab and calling it private.
- **Sessions:** "Restore last session" is no longer wiped a second after launch, and the last page you opened before
  quitting is saved.
- **Store files** (history, bookmarks, settings, session, site permissions) are written in one step, so a crash can't
  leave half a file, and one damaged file no longer blanks the others (it is kept aside as `….corrupt-…`).
- **AI agents and privacy:**
  - A password an agent types is masked in the tool's answer and in the activity log.
  - Agents can't read or click BrAIn's Passwords page.
  - Nothing an agent does in a private tab is written to the activity log.
  - An agent that disconnects while an approval card is open no longer keeps BrAIn running for 90 seconds.
- **`browser_cookies`** now works on the engine's real cookie store: HttpOnly cookies and cookies with a path are listed
  (values hidden) and really deleted, and `clear` clears only that site. On Windows it no longer wipes every site's
  cookies, and a private tab uses its own cookies.
- **macOS: sites that ask for a user name and password** (HTTP Basic/Digest sign-in) now show a sign-in dialog instead of
  an error page. Linux no longer shows that dialog for certificate checks.
- **Cookie import** keeps HttpOnly and SameSite, and always goes into your normal profile, even when started from a
  private tab.

### Changed
- Linux: the README now points MCP clients at `brain mcp`, which attaches to your open BrAIn window instead of starting a
  second BrAIn on the same profile.

## 1.13.0 — 2026-12-13

**Scope:** **every platform** (macOS, Windows, Linux) gets the new look: toolbar, command palette, new tab page and agent
panel. The floating page differs per platform: on **macOS** and **Linux** the page is a rounded card set in from the
window's edges; on **Windows** the page keeps the full width and gets rounded top corners under the toolbar (there the
window's minimize / maximize / close buttons and resize edges live inside the page, so an inset would move them).

### Added
- **A refined, calmer design.** One flat toolbar row:
  - The address field always keeps room (about 380 px) and slides over the tabs while you type. When tabs run out of
    space, the inactive ones shrink to their icons and the active one keeps its title; an overflowing tab strip scrolls
    and fades at its edges.
  - A **⌘K** (Ctrl K) button in the address field opens the command palette.
  - An **Agent** button opens the built-in agent side panel; its dot pulses while an agent is working. It can be hidden
    in Customize toolbar.
- **Floating page (macOS, Linux).** The page sits as a rounded card on the toolbar's colour, and the agent side panel
  is a second card beside it. A video in fullscreen is not rounded (macOS).
- **New tab page:** a large wordmark, a roomier search field, quick-action pills, Recent tiles and the MCP status pill.
- **Command palette and agent side panel** restyled to match: a quieter palette, and a panel with a header, solid
  message bubbles and a new message box and send button.
- Smoother motion: one set of easing curves across the toolbar, palette and panels; animations only move and fade.

### Changed
- The accent colour is always BrAIn's ember orange; it no longer changes with each website.
- Sites without a favicon show a soft-coloured tile with a dark letter instead of a saturated one.

### Fixed
- Hiding **Site scripts** in Customize toolbar now survives a restart.

## 1.12.1 — 2026-11-25

**Scope:** **macOS** only has a behaviour change (agent clicks); Windows and Linux already kept agent clicks inside the
browser and get only the new version number.

### Fixed
- **An AI agent's clicks no longer land in other apps (macOS).** `browser_click` and `browser_click_at` used to send a
  real mouse click through the operating system at the element's place on the screen. With another app in front, the
  click went into that app, the agent also moved your mouse pointer and pulled BrAIn forward. The click is now handed
  straight to the page inside BrAIn's own window: the web engine still sees a genuine user click (so passkeys and
  pop-ups opened by a click keep working), but your pointer stays where it is, BrAIn is not raised and nothing outside
  BrAIn receives it. The tool descriptions now say so.

## 1.12.0 — 2026-11-24

**Scope:** **macOS** and **Linux** get the camera / microphone memory; **every platform** (macOS, Windows, Linux) gets the
autofill menu and the login + password suggestions, because the toolbar code is shared. **Windows:** its web engine already
keeps camera / microphone answers, so nothing changes there for that part.

### Fixed
- **Camera and microphone are asked once per site, not at every call.** On macOS the web engine's own question came
  back at every page load, so a video-call site asked again for each call. BrAIn now asks itself — *Allow* or
  *Don't Allow*, with **Remember my choice for this site** ticked — and the same site gets the same answer, also after
  a restart, without a question. Quick controls (the sliders button) shows the remembered answer for the current site
  with a **Reset** link that makes it ask again. Private tabs and Ghost mode always ask and remember nothing.
  On Linux an *Allow* is now remembered across restarts too (a *Block* still holds until BrAIn closes).
  macOS' own camera / microphone switch (System Settings → Privacy & Security) still applies on top.

### Added
- **Autofill on right-click.** Right-click a login form's username / e-mail / phone box or its password box (or the page
  itself) and the menu lists **Autofill as …** for every login saved for that site; the page menu does the same when it
  has a login form. It goes through the same unlock (Touch ID / account password) as the dropdown. With nothing saved
  the menu says so instead of staying silent.
- **Strong password suggestion.** Clicking a *new password* field (sign-up, change password, `autocomplete="new-password"`,
  password + confirm) offers **Suggest strong password** with the password it will fill in, shown in the dropdown; one
  click fills it (and the confirmation box), and BrAIn then offers to save it when the form is sent. Login fields keep
  showing the saved logins instead.
- **Login + password suggestions on sign-up forms.** The empty login box of a sign-up form offers **Suggest email &
  strong password** (or *phone number*, or *username*, to match the box). One click lists the logins you already use
  elsewhere that fit — e-mail addresses for an e-mail box, phone numbers for a phone box, usernames first for a
  username box — and picking one fills the login and the password (and its confirmation) together. BrAIn never invents
  an address or a number: with nothing saved of that kind it says so and offers the strong password alone. The web page
  is only shown a masked label for each suggestion (`a•••@example.com`, `+••• ••• •• 34 56`) and learns the full value
  of the one you pick, nothing else. Not offered in private tabs or Ghost mode, and never into a search box.

## 1.11.0 — 2026-11-15

**Scope:** new on **every platform** (macOS, Windows, Linux): the toolbar and the code behind it are shared.

### Added
- **Full control can be remembered** — the warning's *Turn it off* row has a new choice, **never**. Pick it and full
  control is on again every time BrAIn starts, until you turn it off: the red toolbar pill then says *always*, and
  turning full control off (the pill or ⋮ → AI agent → *Turn off full control*) forgets it. Only you can choose it, from
  the toolbar warning; no MCP tool can switch full control on or make it stay on. The other three choices behave as
  before and are still not remembered.

## 1.10.1 — 2026-11-13

### Fixed
- An MCP client that called a tool within the first fraction of a second after launching BrAIn got a browser that never
  worked: the startup and that call each waited for the other, and after 25 s every tool failed for the rest of the
  session. Such a call now waits until the browser is ready, and its navigation is no longer replaced by the start page
  loading at the same moment. (All platforms: the code is shared; reproduced and fixed on macOS, with and without a window.)

### Docs
- README: running BrAIn as an MCP server without a window (`"args": ["--headless"]`).

## 1.10.0 — 2026-11-13

**Scope:** new on **macOS** (`brain view` and the automatic `brain` command). **Linux and Windows:** nothing new, only the version number.

### Added
- **`brain view` on a Mac** — BrAIn runs without a window (nothing on your screen, no Dock icon) and the terminal
  shows it: pictures in iTerm2, Ghostty, kitty and WezTerm, real-text mode in the macOS Terminal. Mouse, keyboard and
  wheel go into the browser; the terminal's `Ctrl`+letter is `⌘`+letter (`Ctrl+L` address bar, `Ctrl+T` new tab,
  `Ctrl+C` copy). A drop-down list opens as a list in the terminal instead of a menu on your screen, and sign-in
  popups appear over the page with a title bar and a close box. `brain view` starts that BrAIn when none is running;
  `brain start --headless` starts it without showing it.
- **The `brain` command sets itself up on macOS** — an app that is dragged into Applications or updated in place never
  runs an installer, so BrAIn now links `brain` itself, a few seconds after it starts, in a folder on your PATH
  (`~/.local/bin`, `~/bin`, `/usr/local/bin` or `/opt/homebrew/bin`, whichever your shell uses and you can write to).
  It never replaces a different program called `brain`, keeps its link pointing at BrAIn when the app is moved, and
  does not put the link back if you delete it.

### Fixed
- `brain shot` without a file name could crash on Apple Silicon Macs: the terminal's size was read with the wrong
  calling convention.

## 1.9.0 — 2026-11-13

**Scope:** the `brain` command and the headless mode are new on **Linux**; the `brain` command (without `view`) also
works on **macOS**. **Windows** is unchanged (it has no `brain` command yet).

### Added
- **The `brain` command: BrAIn from a terminal** — `brain open`, `read`, `snap`, `click`, `type`, `shot`, `tabs`,
  `wait`, `eval`, `call` (any tool) and more drive the running browser, and start one in the background when none
  is running. Each command is one MCP tool call over a private Unix socket, with the same safety checks and activity
  log as an AI agent. `brain help` lists them.
- **Linux servers without a display** — BrAIn starts on an invisible screen of its own (Xvfb, locked with a cookie
  only your account can read, plus a private session bus) and keeps running after you log out, until `brain stop`.
  Needs `xvfb` (`install.sh` says so when it is missing).
- **`brain view`: the browser live in a terminal** — the whole window mirrored as pictures (kitty, Ghostty, WezTerm,
  iTerm2, sixel terminals), with your mouse and keyboard played into it as real input: tabs, address bar, menus,
  dialogs and BrAIn's shortcuts work. Only what changed is sent again. Copying in the browser lands on your own
  clipboard; `Ctrl+Q` leaves.
- **Text mode for terminals without pictures** (macOS Terminal, GNOME Terminal, tmux, any SSH app) — the page's and
  the toolbar's text drawn as real, sharp characters with their colours, bold and links, on the colour really behind
  them, and pictures as coloured blocks. While you watch, the page is laid out on a character grid (a monospace font
  sized to the cells); it gets its own fonts back when you leave. Text that is clipped, covered or only for screen
  readers is left out; the focused field's caret is the terminal's cursor. `Ctrl+O` opens the reader: the page as
  Markdown with numbered links.
- **Sign-in popups on a server** — a sized popup ("Continue with Google", payment pages) opens over the browser window
  where `brain view` shows it, with a title bar and close button of its own, takes the keyboard, and gives it back when it
  closes; text mode draws its text on top. Clicking a window in the view gives it the keyboard.
- **`brain mcp`** — an MCP server on stdio that is the running browser, so an AI agent and you (in `brain view`)
  share one browser on a server. An agent on another machine can use it through SSH (`ssh server brain mcp`).

### Changed
- A BrAIn started without an MCP client (from the desktop, Finder or a terminal) no longer runs an MCP session on
  stdin that ends at once; SIGTERM and Ctrl+C now close the browser properly instead of leaving its window behind.

## 1.8.8 — 2026-11-10

**Scope:** **all platforms** (the MCP tool is shared code). Nothing else changes.

### Changed
- **`browser_upload` takes files up to 5 GB (was 64 MB)** — the file used to be read whole and sent as one text string, which cannot hold more than about 1–2 GB. It is now read and sent to the page in pieces of about 450 KB, and the page assembles them into the file.

### Known
- The page keeps the whole file in memory while it is attached, so a multi-GB file needs about that much free RAM, and attaching one takes a while: every byte goes through the page's JavaScript.

## 1.8.7 — 2026-11-07

**Scope:** a text-only release for **all platforms**: nothing changes in how BrAIn behaves.

### Changed
- **BrAIn no longer compares its RAM use with Chrome** — the comparison is gone from the welcome film, the Personality page, the README and the website. The film's slide now shows only the command palette and passwords.

## 1.8.6 — 2026-11-07

**Scope:** **macOS** gets the memory fix and the two smaller fixes below. **All platforms** get the corrected RAM comparison. 1.8.5 shipped only a Windows installer and was never offered as an update, so its changes also first reach people through the updater here: **Windows** gets its startup fixes, and **macOS and Linux** get the app logo on BrAIn's own tabs (details under 1.8.5).

### Fixed
- **Background tabs use less memory (macOS)** — background tabs stayed inside the window, only hidden, and WebKit frees a page's memory only once it has left the window. They now leave it, the way Safari's and Chrome's do. Pages keep running: audio, timers, downloads, agents and screenshots all still work. On 12 real sites this saves about 390–470 MB (8–12%). A tab that has been in the background for more than about 10 s needs 30–200 ms to repaint when you return; the old page stays on screen until the new one is ready, so there is no white flash.
- **A screenshot of a background tab can no longer hang (macOS)** — it could wait forever for a screen update that an out-of-window tab never produces.
- **The fullscreen memory readout counts only BrAIn (macOS)** — started from a terminal or by an MCP client, it also counted other apps' WebKit processes started from that terminal.

### Changed
- **The 81× RAM claim is withdrawn (all platforms)** — the welcome film, the Personality page and the README said BrAIn uses 81× less RAM than Chrome. That was wrong: it counted only BrAIn's app process, not the WebKit processes that hold the pages.

### Known
- What 1.8.5 lists as known is still open: WebView2 helper processes can outlive BrAIn on Windows, and the two Windows security gaps from 1.8.4 remain.

## 1.8.5 — 2026-11-05

**Scope:** a Windows fix release. **Windows** gets both fixes below. **macOS and Linux** change only in the tab logo (shared toolbar script, not run on either). The version number and the update feed are shared by every platform, which is why they also get a new installer.

### Fixed
- **Windows: the first tab opens on the start page again, not a black screen** — a new tab's view starts on a blank placeholder page titled `braintab-<id>`, and BrAIn took that page's address and title as the tab's own. The first tab then showed a black window with a `data:text/html…` address, a `braintab-…` title and a letter tile instead of the New Tab page, and startup "navigated" it back to the placeholder. BrAIn now ignores the placeholder.
- **Windows: BrAIn no longer loses about 8 s at startup on roughly half of launches** — BrAIn connects to WebView2's debugging endpoint by polling it from the first fraction of a second with one shared HTTP client and a 3 s timeout. A request that lands between the port opening and the server answering can hang for its whole timeout (reproduced with a minimal WebView2 host and a plain .NET client, so it is not BrAIn's own code), and the shared client kept hanging after it. Each attempt now gets its own connection, skips the system-proxy lookup and starts with a short timeout (300 ms, growing to 3 s). Measured on one machine: the New Tab page appeared in 9–14 s on about half of launches before, and in 1.8–2.6 s on 6 of 6 launches after.

### Changed
- **BrAIn's own pages show the app logo on their tab** (New Tab, Help, History, Passwords, Flows, Site APIs, Personality, Planned features, Ollama and the rest) instead of a coloured letter tile. The logo is the one in the app icon; it also shows in the command palette's tab list.

### Known
- **Windows: WebView2 helper processes can outlive BrAIn** — after closing BrAIn normally, its two WebView2 helper processes per launch were still running on the test machine (about 30 after a day of test launches, a couple of GB). Not investigated yet, so not fixed.
- The two Windows security gaps listed under 1.8.4 are still open.
- Verified on Windows 11 only (release build, six launches). macOS and Linux were not run for this release.

## 1.8.4 — 2026-11-04

**Scope:** mainly a security release. **macOS and Linux** get everything below. **Windows** gets the shared parts (the update signature check, the agent protections, cookie scoping) — built, but not run on Windows — and **two Windows security problems are not fixed** (see Known). The version number and the update feed are shared by every platform, which is why Windows also gets a new installer.

### Security
- **A web page can no longer read BrAIn's own data or use its browser commands (macOS, Linux)** — BrAIn's toolbar scripts run inside every web page, and a hostile page could listen to everything BrAIn told them (your history, bookmarks, every open tab including private ones, downloads) and send commands the toolbar uses (for example "replay this request with my cookies", which also reached addresses on your local network). Four layers now stand between a page and BrAIn: every message from a page's view carries a secret token that only BrAIn's own scripts hold; a web page's view is only sent what it needs (its own tab, no history, bookmarks or other tabs); toolbar-only commands are refused from page views; and request replays only go to the same site, never to local-network addresses (also against DNS rebinding). DevTools cookies are limited to the inspected site with HttpOnly values hidden. Found by testing the released 1.8.3; a proof-of-concept page that read 68 of BrAIn's messages in 1.8.3 now sees only its own tab.
- **Updates must now be signed (all platforms)** — before, BrAIn installed whatever the update feed offered if GitHub's checksum matched (and skipped even that when the checksum was missing), so whoever took over the GitHub account or a release could have shipped code to every user. An update is now installed only if it comes from this repository's release folder, carries GitHub's SHA-256, **and** a signature (made with a private key that is not on GitHub) over the version, the file name and the file's hash, which the program checks against a public key built into it. A release without a valid signature is refused; nothing is installed. The macOS update script no longer builds shell commands from file names and checks that the new app is intact before replacing the old one.
- **An AI agent that a web page has talked into misbehaving can no longer leak your secrets or write where it likes** — credential and key files (`~/.ssh`, `.aws`, keychains, other browsers' profiles, `.env`, `*.pem`, BrAIn's own saved passwords and cookies, also behind links and `../`) can never be uploaded or opened as a `file:` address by an agent, in any mode, with no question asked; `save_page` and PDF export only write inside your Downloads folder; network traffic shown to an agent has tokens, cookies and passwords replaced by `[redacted]` (asking for the real values needs your OK; the HAR file you save keeps everything); `browser_cookies` lists only the current site's cookies and never HttpOnly values; a script that clicks, submits or sends *and* names a Buy / Delete / Send / Confirm word asks like the click would; Space on a button is checked like Enter; the file-upload helper variable is random and deleted at once.
- **Agent uploads ask once where from** — the first time an agent uploads a file, a card asks where agents may upload from: only from one folder (you pick how far up from the file, e.g. `~/Documents` or `~/Documents/taxes`), or anywhere (with a warning), or just this once. The choice is remembered; a file outside the chosen folder asks again; **Agent file uploads…** in the menu / command palette forgets it. Everyday agent work — clipboard, local pages, ordinary scripts — is never interrupted. For people who want every upload, clipboard read, cookie listing and script to ask, put `"strict": true` in `belt.json` in BrAIn's data folder.

### Fixed
- **Closing a tab while a video is fullscreen no longer leaves a black screen (macOS)** — with the Fullscreen API WebKit moves the video into its own window and takes BrAIn's off screen; closing the tab then left BrAIn invisible while the video kept playing, and closing it before the enter animation finished could crash BrAIn. BrAIn now leaves fullscreen first and defers tearing the view down. Linux no longer stays stuck in window fullscreen after closing or switching away from a fullscreen tab. (Windows has the same code path; not verified.)

### Added
- **Memory use in macOS fullscreen** — the empty space at the top left of a fullscreen window now shows BrAIn's live memory, updated each second, counting the app and its WebKit helper processes the way Activity Monitor's *Memory* column does.
- **DevTools Network recorder (macOS, Linux)** — Time and Waterfall columns, per-request tabs (Headers, Payload, Preview, Response, Timing, Messages for WebSockets), Copy as cURL / fetch, HAR export, and "Preserve log". It records only while DevTools is open or an agent asked. Agents get `browser_network_requests`, `browser_network_request`, `browser_network_har` and `browser_network_record`. Throttling is not offered (WebKit cannot really do it). Windows keeps its existing Network panel.

### Known
- **Windows is not fixed for two things:** the toolbar there lives inside the web page, so the page-vs-BrAIn protection above (macOS, Linux) does not apply to it; and WebView2's debugging port is open on `127.0.0.1` without a password, so any program on the same computer can control the browser. Both need the toolbar moved out of the page, which needs a Windows machine to build and test.
- **Updating from 1.8.3 or older installs this release the old way** (without the signature check, which only exists from this version on); every update after this one is signature-checked, and an update without a valid signature is refused.
- Not fixed yet: the downloads panel's "Open" has no warning for dangerous file types, and favicon fetches have no local-address guard.
- Verified on macOS (a sandboxed build, real WebKit) and in the Linux test container (full end-to-end suite, including real clicks on the approval cards). The upload-folder card was clicked through on Linux only, not on macOS; Windows builds were not run.

## 1.8.3 — 2026-11-04

**macOS and Windows:** nothing changes for you in this release — it is a Linux change. It still ships as a new version with rebuilt installers, because the version number and the update feed are shared by every platform.

### Changed
- **Linux: BrAIn works out of the box on Fedora 45 and newer — no extra package** — 1.8.2 told you what was missing when a system had no OpenSSL 3 (Fedora 45 ships OpenSSL 4, which BrAIn's .NET runtime cannot use). The Linux archives now carry OpenSSL 3.5 themselves, in an `openssl/` folder next to the program, and BrAIn loads it at start **only when the system has no OpenSSL it can use** — a system copy always wins, so the distribution's security updates still apply. The same dialog / stderr message as in 1.8.2 remains for the case where even the bundled copy cannot load (a glibc older than 2.38). `install.sh` no longer asks for `openssl3-libs`; it prints a note when it sees the system has none. The archives are about 2.8 MB larger. The libraries are Fedora's own `openssl3-libs-3.5.9` build, Apache-2.0 licensed, with the licence in `openssl/LICENSE.txt` and the provenance and checksums in `third_party/openssl/README.md`.

### Known
- GTK 3, WebKitGTK 4.1, libnotify and libsecret are still system packages (`sudo dnf install webkit2gtk4.1 gtk3 libnotify libsecret` on Fedora); they are too large and too tied to the graphics stack to ship inside the archive.
- Verified on Fedora 45 (WebKitGTK 2.54) in an arm64 container, not on a real desktop; the x64 library is the same package for x86-64 and was checked for architecture only.

## 1.8.2 — 2026-11-04

**macOS and Windows:** nothing changes for you in this release — it is a Linux fix. It still ships as a new version with rebuilt installers, because the version number and the update feed are shared by every platform.

### Fixed
- **Linux: BrAIn no longer dies a few seconds after start on systems without OpenSSL 3 (Fedora 45 and newer)** — BrAIn's .NET runtime needs OpenSSL 3 (`libssl.so.3`; 1.1 also works) for TLS and crypto: the update check, hashing, the password vault. Fedora 45 ships OpenSSL 4 and keeps OpenSSL 3 in a separate package, and when the runtime finds no version it knows it does not throw — it aborts the whole process ("No usable version of libssl was found"), about a second after the home screen appears. BrAIn now checks for the library first. If it is missing, a desktop launch shows a dialog that names the package for your distribution (Fedora: `sudo dnf install openssl3-libs`) and BrAIn exits cleanly; started by an MCP client over pipes it prints the same message to stderr and exits with status 1, without a dialog. Nothing changes when OpenSSL 3 is present.
- **Linux: `install.sh` warns about a missing OpenSSL 3** along with the other required libraries, with the right package name for Debian/Ubuntu, Fedora/RHEL, openSUSE and Arch; the README and the archive's README list it.

### Known
- On Fedora 45 and newer you still have to install OpenSSL 3 yourself once: `sudo dnf install openssl3-libs`. Setting `CLR_OPENSSL_VERSION_OVERRIDE=4` does not help. Bundling OpenSSL 3 so no extra step is needed is possible but not done.
- The self-updater needs TLS too, so a Linux system without OpenSSL 3 cannot update itself until the package is installed.
- Verified on Fedora 45 (WebKitGTK 2.54) in a container, not on a real desktop.

## 1.8.1 — 2026-11-04

**macOS and Windows:** nothing changes for you in this release — it is a Linux fix. It still ships as a new version with rebuilt installers, because the version number and the update feed are shared by every platform.

### Fixed
- **Linux: the welcome film no longer lags** — the first report from a real desktop said BrAIn "crashes and lags on the welcome screen". On Linux the toolbar (where the film plays) is painted on the CPU, and the full film — film grain, a drifting glow, a full-window neural-field canvas, large soft shadows and a dozen looping animations — ran at about 11 frames per second on a 1080p screen and under 4 on a HiDPI one, with the toolbar's web process at 100% CPU. On Linux the film now drops what only decorates (large soft shadows, blur filters, endlessly looping CSS animations, grain, the 3D tilt), draws its canvas at 1× and about 15 times a second, and sheds the canvas altogether when it still cannot hold 30 fps. Measured in the test container over the whole film: 11 → 47 fps at 1080p, 4 → 38 fps on a 3200×2000 HiDPI screen. The film looks the same otherwise.
- **Linux: a toolbar whose web process dies now comes back** — before, the window became a blank white rectangle (a frozen strip of the film, no toolbar, nothing to click) until you restarted BrAIn. The toolbar and the side panel now reload (up to three times in 30 seconds), and a welcome film that was playing is counted as seen so it cannot crash BrAIn again on every launch; **Welcome tour** in the command palette plays it on demand.

### Added
- `BRAIN_DEBUG_BAR=1` also reports the toolbar's frame rate (`FPS n worst-frame=…`) every two seconds, and a new Linux end-to-end test (`20_welcome_film`) checks the film's frame rate and the toolbar's recovery.

### Known
- We could not reproduce what kills the toolbar's web process on the reporting machine; if BrAIn still crashes, please send the output of running `brain` from a terminal, your distro, GPU, X11 or Wayland, and display scale.
- The "Flows & scripts" scene is the heaviest part of the film (about 15 fps on a HiDPI screen in the test container). Everything was measured in containers, not on real desktops.

## 1.8.0 — 2026-11-02

### Added
- **Linux is a full platform now (x64 and arm64)** — the experimental archive that only opened pages is replaced by the real browser: the same toolbar, tab strip, command palette and menus as on macOS, one WebKitGTK view per tab (switching tabs keeps scroll, form input and JS state), and the embedded MCP server with the same tools — navigation, snapshots, real mouse input (genuine GDK events, so clicks are trusted), typing, full-page screenshots, tabs and windows, cookies, clipboard, downloads, zoom, user-agent and light/dark emulation. Around it: private tabs and Ghost mode, the downloads shelf, pop-up windows, permission and HTTP-auth prompts, element fullscreen for video players, the picture menu (copy / save image), printing through the GTK print dialog, web notifications through libnotify, and the password vault — encrypted at rest, with its key in the desktop keyring (libsecret) when one is running and in a `0600` file otherwise, and your account password (checked through PAM) before a password is revealed or filled — a plain Allow / Cancel confirmation where PAM cannot be used (there is no Touch ID on Linux). The window is chromeless like the Windows one (minimise / maximise / close and drag / resize are drawn by the toolbar), opens straight into fullscreen like macOS (`--no-fullscreen` turns that off), and runs on X11 and, natively, on Wayland (`GDK_BACKEND=x11` forces X11). Needs GTK 3 and WebKitGTK 4.1: `libwebkit2gtk-4.1-0 libgtk-3-0 libnotify4 libsecret-1-0` on Debian / Ubuntu. Still Windows-only, as on macOS: `browser_pdf`; offline and geolocation emulation are not available on any WebKit build. Tested so far in containers only (X11 with software rendering on Ubuntu 24.04, x64 and arm64; Wayland on a headless compositor, keyboard and rendering but no mouse) — not yet across real desktops, GPUs and input-method frameworks, so reports are welcome.
- **Import from other browsers on Linux** — `about:import` and `browser_import` now read Chrome, Chromium, Brave, Edge, Vivaldi and Opera (also their Snap and Flatpak installs) and Firefox profiles: bookmarks, history, cookies and, for the Chromium family, saved passwords. Chromium's encrypted values (`v10`, and `v11` with the key from the desktop keyring) are decrypted; a value that cannot be read — a locked keyring, a Flatpak key held by the portal — is skipped and the page says why instead of importing garbage.
- **The browser-engine data is kept private and persists** — cookies, logins and web storage live in `~/.local/share/BrAIn/webkit` and survive a restart (session cookies still do not), and the app's data and cache folders are readable only by you.
- **Linux end-to-end tests** — `scripts/linux/e2e/run.sh` starts the real app in a container and drives it the way a user and an MCP client do, with real X input: window controls, popups, dialogs, fullscreen, private and Ghost tabs, the image menu and clipboard, notifications, a HiDPI display, shutdown behaviour, the importer and the PAM-gated vault. See `scripts/linux/e2e/README.md`.
- **Install on Linux** — the release now ships `BrAIn-<version>-linux-x64.tar.gz` and `BrAIn-<version>-linux-arm64.tar.gz`. Each unpacks to one folder, `BrAIn-<version>-linux-<arch>/`, holding the self-contained program, its native window library, `install.sh`, `uninstall.sh`, a menu entry and icons from 16 to 512 px. `./install.sh` installs for the current user without root (`~/.local/share/brain-browser`, the `brain` command in `~/.local/bin`, an application-menu entry; it also warns about missing system libraries and names the packages for apt, dnf, pacman and zypper); `sudo ./install.sh --system` installs to `/opt/brain-browser` for everybody; `uninstall.sh` removes it again and keeps your profile in `~/.local/share/BrAIn` unless you pass `--purge`. The menu entry does not register BrAIn as a handler for web links or files. `scripts/make-linux-dist.sh` builds both archives (it cross-publishes, so it runs on a Mac too) and `scripts/make-dist.sh` now calls it.
- **Self-update on Linux** — a per-user install updates itself like the macOS and Windows builds: **Check for updates** (toolbar menu or command palette) finds `BrAIn-<version>-linux-<x64|arm64>.tar.gz` in the latest GitHub release, downloads it into a private folder of yours (`~/.cache/BrAIn/update`, not a shared `/tmp`), verifies its SHA-256 and unpacks it next to the install folder. Before anything is replaced, the new program is run once (`--version`), so a damaged archive or a build for the wrong CPU is reported on the update card and the installed version is left exactly as it was. Then a detached helper waits for BrAIn to close, swaps the two folders (the old one stays as `.old` until the new one is in place, and is put back if the swap fails), starts the new version and cleans up; what it did is in `~/.local/share/BrAIn/update.log`. It only replaces a folder that holds nothing but what a release put there (the archive's `release.txt` lists it), so it can never delete files of yours that sit next to the program. A `--system` install in `/opt`, a distro package, a read-only folder, a folder with other files in it and a plain `dotnet publish` say *Updates unavailable* and why instead; update those by running `install.sh` from the new archive.
- **Linux tests: a Docker rig and CI** — `scripts/linux/test.sh` builds the rig image (Ubuntu 24.04: WebKitGTK 4.1, Xvfb, openbox) when it is missing and runs, inside it, the tab self-test (`--selftest-tabs`), the install / uninstall checks for both archives (per user and `--system`, including a path full of spaces and quotes) and the update tests: the helper script on its own (including a failed rename that must roll back) and the real app updating itself from a fake GitHub release served over TLS, plus the cases it must refuse. The new `linux-selftest.yml` workflow runs the self-test on an Ubuntu 24.04 runner, and builds both archives and install-checks the x64 one.

### Changed
- **Quitting is quicker (all platforms)** — BrAIn now ends about a second after its window closes, even while an AI agent still holds the MCP connection open. Before, it waited up to six seconds for that connection to wind down, and on Linux a windowless process could linger for good.
- **Update card wording** — the *Installing* text no longer talks about Windows permission prompts on Linux ("BrAIn is restarting and will reopen by itself"), and the menu row says plain *Updates unavailable* when an install cannot update itself; *(dev build)* is kept for dev builds.
- Docs: the README's requirements say .NET 10 (as the project has always required) and gain a Linux section; the website offers one download card per Linux CPU with install steps, a Linux MCP snippet and a corrected platform list.

## 1.7.0 — 2026-11-01

### Added
- **Every website becomes an API** — BrAIn learns the requests a site makes behind the scenes and compiles them into tools your agent can call directly, as you, with no clicking. Open a site, **⋮ → AI agent → Learn this site's API** (or `browser_api_learn`), and use it: the page reloads and BrAIn watches the JSON `fetch`/XHR calls (GraphQL included) the site's own scripts make. They become **drafts** in the new **Site APIs** page (`about:apis`, also in the command palette): path ids turn into arguments, query strings / JSON bodies / GraphQL variables become typed arguments, the answer's shape is recorded, each endpoint gets a name (`list_issues`, `create_issue`…) and a read/write verdict. Review one, rename it, edit its path and arguments, then switch it on: it becomes a live MCP tool `api_<site>_<name>` (plus `browser_api_list`, `browser_api_learn` and `browser_api_run`). A call is replayed **inside a tab on the site**, so your session cookie, the site's own CSRF token and its bearer token all apply; with no tab open BrAIn loads the site in a helper tab and closes it again. **Safety:** nothing is callable until you approve it, and only the `about:apis` page can approve (a web page cannot, nor switch learning off); calls that change data, or touch something sensitive, ask you every time through the Seatbelt; sign-in/token endpoints, analytics, third-party hosts and URLs with secrets are never learned; credential-like headers are recorded by *name* only — their values stay in the page's memory, and the page refuses to send them to any other site; sample answers are trimmed and masked; nothing is learned in Ghost mode or private tabs. Stored as readable JSON in `apis/<site>.json`. The planned-features page no longer lists it.
- **Export a site's API as documentation (optional)** — each site on the Site APIs page has an **Export docs…** button with two checkboxes, both off until you tick them: an **OpenAPI 3 file** (`<site>-openapi.json`; a summary and a description on every operation, argument and response field, the servers, the session and token headers each call needs, GraphQL operations listed as `/graphql#OperationName`, and masked example answers; it validates with swagger-parser and Redocly) and a **full Markdown reference** (`<site>-api.md`: overview and authentication notes, a table of endpoints, and per endpoint its description, arguments table, an example agent tool call and `curl`, the GraphQL document, the response fields and a masked example, and a note when BrAIn asks first). Choose approved endpoints only, or drafts too (marked as drafts). Files are saved in Downloads and appear on the downloads shelf; only the Site APIs page can trigger an export. They hold no token, cookie or password value.

- **Copy image and Save image** — right-click a picture: *Open image in new tab*, *Copy image*, *Save image to Downloads* and *Copy image address*. It works on `<img>` pictures (also ones with a transparent layer on top, as galleries do), `<canvas>`, CSS background images and `data:` pictures. *Copy image* puts the picture on the clipboard (the original PNG / JPEG / GIF bytes plus a version every app can paste on macOS; PNG on Windows); *Save* keeps the original file byte for byte, uses the picture's own name, never overwrites (`name (1).png`) and lists it on the downloads shelf; a small message on the page says what happened. SVG pictures are saved and copied as PNG. When a site doesn't let the page read its own picture (another site's CDN), BrAIn downloads it itself with the page as referrer, so hotlink-protected pictures work too. **Safety:** a web page can send these requests too, so BrAIn only accepts them from the tab you are looking at, at most ten in 30 seconds, identifies the picture from its bytes (PNG, JPEG, GIF, WebP, BMP or AVIF — not SVG, HTML or programs, whatever the page claims), gives the file the extension of what it really is (no `photo.exe`), caps size (40 MB) and pixels, and when it has to download a picture it refuses addresses on your own network and `file:` links unless the page is itself local. Windows: compile-checked only.

### Changed
- **Auto-reject cookie banners was rebuilt and now reaches the copy you installed** — the old script only pressed a button whose text was *exactly* "Reject all" (and a short list of known IDs), so most banners were missed. The new one: finds the consent pop-up (it has to talk about cookies / consent / tracking, so newsletter and "Decline" dialogs are left alone), presses *Reject all*, *Decline*, *Necessary only*, *Continue without accepting* and their many variants in English, German, French, Spanish, Italian, Portuguese, Dutch, Polish, Czech, Russian, Ukrainian, Georgian, Turkish, Greek, Nordic languages and more; reads the button's `aria-label` and works on links and `div` buttons; sees through shadow DOM (Usercentrics) and same-site iframes; and when a pop-up only offers *Settings* / *Manage preferences* it opens them, **switches every optional category off** (necessary ones stay), and presses *Save* — and presses a confirmation if one follows. It never presses an *Accept* button, never touches a "Cookie settings" link that has no consent prompt next to it, never presses a button that mixes "necessary *and* analytics", waits for pop-ups that appear late (up to 30 seconds), and **leaves alone a panel you opened yourself** (a pop-up that appears within 2.5 seconds of your own click or key press is yours, and it only flips switches during the first 8 seconds of a page or in a panel it opened itself). It logs what it did in `window.__brainCookies`. Copies of the old template that you never edited are upgraded automatically the next time BrAIn starts (name, sites and on/off stay as they were); a copy you changed is not touched — turn the template on again to get the new one. Limit: a consent pop-up that lives in another site's iframe (some Sourcepoint / consent-manager set-ups) can't be reached by a site script.
- **BrAIn now opens straight into fullscreen (macOS)** — it used to appear as a 1440×900 window, load the start page, and only then slide into fullscreen. Now the window stays invisible from the moment it is created until macOS reports that fullscreen is reached, and then fades in already full screen. It also asks for fullscreen as early as the window allows (it silently ignores the request for the first half second, so it asks again until it is accepted) and listens for macOS's own "entered fullscreen" notification instead of waiting a fixed time. If fullscreen is not accepted, or anything goes wrong, the window is shown anyway (a watchdog shows it after six seconds at the latest), and `--no-fullscreen` is unchanged. The first-run welcome film starts once the window is visible.
- **Ghost mode now logs you out of every account** — until you turn it off. Before, tabs that were already open kept their signed-in sessions, so only new tabs were clean. Now the tab you are looking at reloads logged out the moment Ghost mode goes on, and each other open tab does the same when you switch to it (a background tab with something half-typed is not touched until you look at it). Turning Ghost mode off puts every one of those tabs back on the page it was on before — never on what it showed in Ghost, so nothing browsed there reaches history or the session file — and your accounts are back. Per-tab views only (macOS, and Windows with its normal per-tab views).
- **“Stay logged in” has a proper place and name** — the switch used to be *Ghost: cookies & logins*, buried in ⋮ → Tabs. Now the Ghost pill beside the address bar says **Logged out** or **Logged in** and opens a small panel with the **Stay logged in** switch (and *Turn off Ghost mode*). It is still in the ⋮ menu and the command palette. With it on, ghost tabs start with a copy of your cookies and can autofill saved passwords, as before; flipping it while Ghost mode is on reloads your ghost tabs to match. Only the toolbar can change it — a web page can't.

### Fixed
- **The picture-in-picture button no longer looks disabled when it isn't (macOS)** — the toolbar lives in its own view, which has no videos of its own, so it always dimmed the button and said "No video on this page", while a click still worked because it is passed on to the page. The page now tells the toolbar whether it has a video (or one is already floating), so the button is lit on pages with a video, dimmed only on pages without one, and shows the "exit" state while floating. The ⋮ menu entry and `Ctrl/Cmd+Shift+P` follow the same state.
- **Updating now shows what it is doing** — *Check for updates* and *Update now* used to change one menu row and nothing else, so after you clicked there was no sign that anything was happening. An update card now drops down from the toolbar: a spinner while it checks, then *BrAIn is up to date* (it clears itself after a few seconds) or *BrAIn X is available* with *Later* / *Update now*. Downloading has a real progress bar with megabytes and percent and a *Cancel* button; after it come *Verifying the download* and *Installing* (BrAIn restarts by itself). A failure says why and has *Try again*, which carries on from wherever it stopped instead of making you check again first. While it checks, the card is alive: a morphing aurora orb with sonar rings and orbiting sparks, a light running round the card's border, a shimmering title, and a status line that decodes out of noise into a new line every moment (*Pinging GitHub's satellites…*); when you are up to date the check mark pops in with a burst of sparks, an available update gets a pinging ring and the download bar has a light sweeping along it. A check you start by hand keeps the *checking* card up for about two seconds so you can actually see it (the real request takes a fraction of that); *Reduce motion* turns all of it off. The quiet check at launch still only lights the *NEW* badge. Closing the card does not stop a download, and the menu row follows along (*Verifying update…*, *Installing update…*); clicking it while something is running brings the card back.

## 1.6.0 — 2026-10-31

### Added
- **Ghost mode: cookies & logins** — a new switch (⋮ → Tabs → *Ghost: cookies & logins*, or the command palette) chooses what a ghost tab starts with. Off (the default, as before): empty, so every site sees a visitor who isn't signed in. On: new ghost tabs start with a *copy* of your cookies, so signed-in sites open signed in, and saved passwords can be autofilled. The copy only goes one way — nothing a ghost tab sets or changes reaches your real profile, no new passwords are offered for saving, and everything is dropped when the last ghost tab closes. Only cookies are copied (sites that keep their sign-in in local storage still ask you to sign in), and tabs you open with *Private* during Ghost mode always start clean. The choice is remembered across launches (Ghost mode itself still isn't) and applies to tabs opened afterwards; the ghost button's tooltip says which kind new tabs will be. `browser_ghost` tells an agent which kind of ghost tabs it will get, but only you can change the setting.

## 1.5.0 — 2026-10-31

### Added
- **Grab video captions** site-script template — spots the subtitle files a video player loads (WebVTT, SRT, TTML, YouTube `timedtext`, HLS subtitle playlists, plus `<track>` elements and cues a player builds itself), reads them from the network and keeps the text. It watches `fetch`/XHR for new requests and the resource timeline for ones made before it ran. A small **CC** chip shows up on the page to copy the text or an `.srt`; an agent can read `window.__brainCaptions` (`list()`, `text(id)`, `srt(id)`, `vtt(id)`) with `browser_evaluate`. On sites that switch video without reloading (YouTube), only the current video's captions are listed, and the language comes from the caption file, not the page. Main frame only — a player inside an iframe is not covered.

## 1.4.0 — 2026-10-30

### Added
- **Welcome tour** — a short interactive film plays on first launch: an AI agent booking a flight while Seatbelt asks before it pays, Rewind scrubbing a page back in time, Ghost mode opening a private tab, a flow being approved, a site script written and run, and the memory benchmark against Chrome. The browser windows in it are BrAIn's own: the real toolbar, Seatbelt card, Rewind bar and new-tab page, and the real Flows and Personality pages running on demo data, so the tour always looks like the app. Every scene can be poked (pause the agent, answer Seatbelt, drag the Rewind slider, flip Ghost mode, press Run, pop the clutter). `Esc` skips; replay it any time from `Ctrl/Cmd+K` → *Welcome tour*, ⋮ → *Welcome tour* or the Help page. It steps aside the moment an agent starts working, and is only loaded when shown.
- **Ghost mode** — one switch for “leave no trace”: the ghost button in the toolbar, `Ctrl/Cmd+Shift+X`, ⋮ → Ghost mode, or the command palette. While it is on there is no history, no password saving or autofill, no Rewind snapshots, no session-restore state and no MCP call log on disk, and new tabs open as private tabs. It is never remembered across launches, and tabs that were already open keep their normal site data.
- **Quick controls** — a sliders button in the toolbar with five simple switches: *Block pop-ups*, *Block autoplay*, *Mute sound*, *Dark pages* and *Allow copy & right-click*. Each one can be set for **this tab**, **this site** or **everywhere**; the narrowest one that is set wins, so a site or tab can opt out of an everywhere setting. Site and everywhere settings are saved in `prefs.json`; tab settings last until the tab closes (the tab pill's speaker is the same mute, at tab scope). Private tabs and Ghost mode can't save a site. While pop-ups are blocked, every window a page tries to open is dropped (your own clicks on links that open a new tab still work), the button shows how many were blocked, and *Open last* opens the most recent one as a tab. *Dark pages* switches sites that have a dark theme to it and inverts the rest, keeping photos and video in their real colours; pages that are already dark are left alone. Autoplay waits until you click or type on the page.
- **Full control mode** — ⋮ → AI agent → *Full control mode…* (or the command palette) lets an AI agent connected over MCP act as you without asking first: *Ask before risky actions* stops asking, site scripts it writes run right away and it may change or delete yours, flows it saves are active without review, and it can turn Ghost mode off. Turning it on goes through a warning that spells out what the agent can do and why that is risky (your signed-in accounts, prompt injection from websites, actions that can't be undone), needs an "I understand" tick, and makes you choose when it ends: after 15 minutes, after an hour, or when BrAIn closes. It is never remembered across launches and no MCP tool can switch it on — nor can an agent click its way in through BrAIn's own toolbar: it won't turn on while an agent is using the mouse or keyboard, or for a few seconds after. Where the toolbar runs inside web pages (Windows), a native confirmation that page scripts can't click is required as well. While it is on, a red *Full control* pill in the toolbar counts down and turns it off with one click. Saved passwords stay out of reach, and Pause / Cancel agent keep working.
- **Planned features page** (`about:roadmap`, or type `planned`) — what's in development or planned now has its own page: *Every website becomes an API*, *Session hub*, *Swarm mode*, *Dark-pattern bodyguard* and *Goals, not tabs*. The Personality page keeps only what you can use today, with a card that links there. Also in the command palette as *Planned features*.
- **Suggestions in the start page's search box** — typing in the big "Search Google or type a URL" box now suggests like the address bar: a *Search …* / *Go to …* row, then matching bookmarks and history (older history too), with inline completion, ↑/↓, Enter, `Alt+Enter` for a new tab and `Esc`. The placeholder also names your chosen search engine.
- **`browser_ghost` MCP tool** — an agent can check Ghost mode and turn it on for a sensitive task. It can turn it off again only if it turned it on itself (or while you have full control mode on); if you switched it on, it stays on and the agent is told to ask you.

### Changed
- **Smoother transitions (macOS)** — switching tabs now crossfades from one page to the other instead of fading in over the dark window (no flash between two light sites), and closing a tab fades into its neighbour. The address bar's text settles in when it changes, the Rewind bar slides in, and menus, cards, the command palette, the find bar and the new-tab page fade out instead of vanishing (they already animated in). Everything is a short Core Animation or CSS animation that only runs during the change, and it is all skipped when *Reduce motion* is on.
- **Faster start page** — the start page now finishes loading in about 0.5 s instead of about 1.2 s, with no loading bar lingering after launch. The "Recent" tiles used to fetch each site's icon from the internet on every launch, and WebKit counts those fetches as the page still loading. Icons are now downloaded once, kept in `favicons.json` and shown from disk (a tile shows its letter until its icon has been downloaded). Built-in pages such as History and Help also stop waiting an extra 0.15 s after they load.
- Startup milestones are logged to stderr as `startup +NNNms …`, for measuring launch time.

### Fixed
- **Video players' fullscreen button works on every site (macOS)** — tabs had the web's Fullscreen API switched off (WebKit ships it off), so only a plain `<video>` could go fullscreen and players that make their own container fullscreen (most custom players) did nothing when the button was pressed. It is now on for every tab, and while a page is fullscreen BrAIn's layout leaves it alone. On Windows a video going fullscreen now takes the whole screen even when the window isn't fullscreen (it only filled the window before), and the window goes back to how it was when the video exits.
- **Option/Alt shortcuts no longer fire while typing in a field** — Option+← in a text box or the address bar moves the cursor by a word instead of going Back (same for Option+→, Option+Home and the rest). Cmd/Ctrl shortcuts are unchanged.

## 1.3.1 — 2026-10-21

### Fixed
- **macOS: crash after a page's popup window closed** — closing a popup (for example a sign-in window) released its web view twice, so the next run-loop turn touched freed memory and BrAIn quit with a segmentation fault, usually seconds after loading a page such as LinkedIn's sign-in. The popup window now owns its web view alone and is closed safely.

## 1.3.0 — 2026-10-20

### Added
- **MCP tools for your browser data and chrome** — `browser_bookmark` (add / remove / toggle / check / list, by URL or for the open page), `browser_history` (list / search / delete / clear), `browser_downloads` (list / wait / cancel / reveal / clear), `browser_tab` (pin, mute, duplicate, move, reopen closed tab), `browser_clipboard`, `browser_find_in_page`, `browser_save_page`, `browser_emulate` and `browser_import`.
  - Clipboard contents are never written to the activity log.
  - `browser_import` brings in bookmarks and history only; cookies and saved passwords stay a manual step on `about:import`, and saved passwords are not reachable through MCP at all.
  - Downloaded files can be revealed but never opened by an agent.

## 1.2.1 — 2026-10-20

### Fixed
- **YouTube showed "Sign in" after typing `youtube.com`** — the redirected first load could come back signed out (a refresh fixed it). A typed bare domain now goes straight to `www.` when your history shows the site lives there.
- Automated clicks, typing and scrolling could leave pages such as Google Play Console shifted sideways with no way to scroll back.
- Clicking **Skip** on YouTube ads uses a real input click, as YouTube ignores script-made ones.
- The address bar opens empty and focused on a new tab; the tab-audio indicator and the popover position in split mode are fixed.

### Added
- Two-finger trackpad swipe left/right goes back/forward (macOS).
- Passkey entitlements for Developer-ID builds (`BRAIN_SIGN_IDENTITY`, see `scripts/mac-permissions.sh`); the default ad-hoc build is unchanged.
- **Linux (experimental)** — a `linux-x64` archive that opens pages and navigates; in-page automation is not available there yet.

## 1.2.0 — 2026-10-18

### Added
- **Ollama agent** (⋮ → Ollama agent, or `ollama` in the address bar) — chat with a local Ollama model that drives the browser, no external MCP client needed.
  - Auto-detects the server (`localhost:11434`, `$OLLAMA_HOST`) and lists installed models; context size is configurable.
  - **Streams** the answer and, for thinking models (qwen3, gemma4, deepseek-r1…), the model's thinking.
  - **Side panel (macOS)** — docks to the right of the page so you can watch the page while it works; elsewhere it opens as a tab.
  - Runs through the same guards as any MCP client: Agent pause, "your turn" handoffs, seatbelt approvals and the activity log.
  - Enter or ⌘/Ctrl+Enter sends; Shift+Enter adds a new line.
- **Cancel AI agent** — a hard stop (Cancel button in the Ollama panel, or the command palette): aborts the current action, discards the task, declines open approvals, and refuses every further tool call from any agent until you resume.

### Fixed
- `browser_click`: reports whether the click reached the page and whether the page changed; falls back to a scripted click when the OS click is dropped; no longer clicks twice when a click navigates.
- `browser_type`: finds the real field inside wrappers, works with rich editors (Facebook, Lexical, Draft.js…), and reports when the text did not appear.
- `browser_snapshot`: honours `maxNodes`, lists open dialogs first, and includes clickable elements that have no role.
- `browser_press_key`: Enter in a text area adds a line instead of submitting; Backspace/Delete work; F1–F12; pages that handle Enter themselves are no longer double-triggered.
- `browser_set_checked`, `browser_select_option`, `browser_scroll` (inner scroll panels), `browser_find` (`text:` / `role:` selectors), `browser_wait_for` timing, and `browser_type_text` failing silently with nothing focused.
- Element refs could repeat after the page script was re-injected, sending clicks to the wrong element.

### Notes
- macOS build is ad-hoc signed (Apple Silicon only); right-click → Open on first launch.

## 1.1.0 — 2026-10-17

### Added
- **Personality page** (⋮ → Personality, `about:personality`) — a new home for BrAIn's headline features, with its own look.
- **Site scripts** — JavaScript that runs automatically whenever a matching site loads.
  - Write scripts with URL patterns (`example.com`, `*.site.com/blog/*`, `*`), turn them on/off, edit, delete.
  - **Quick tweaks** templates: auto-reject cookie banners, remove newsletter pop-ups, un-stick fixed bars, stop autoplaying video, unlock copy & right-click, dark mode, YouTube cleanup.
  - **Run now / Test on open tab** — try a script without reloading the page.
  - **`</>` toolbar badge** — shows which scripts match the current page, with a per-site pause switch (hideable via Customize toolbar).
  - **Error reporting** — errors, including ones thrown later from timers, animation frames and MutationObservers, show on the script with a "Copy fix prompt" for your agent.
- **MCP tools for agents** — `userscript_create`, `userscript_install_template`, `userscript_run`, `userscript_errors`, `userscript_update`, `userscript_get`, `userscript_list`, `userscript_templates`, `userscript_delete`.
  - Agent-written scripts are saved as **drafts and never run until you approve them**; agents cannot edit or delete scripts you wrote.

### Changed
- **Shorter ⋮ menu** — Library entries stay on top level; Tab actions, This page, AI agent, Settings and More tools now open as side panels. Personality is highlighted at the top.

### Fixed
- ⋮ menu flickered or "reloaded" when opening a submenu and for the first few seconds after launch (clicks inside the toolbar's shadow DOM were misread as outside clicks, and update-status pushes rebuilt the open menu).

### Notes
- macOS build is ad-hoc signed (Apple Silicon only); right-click → Open on first launch.

## 1.0.4 — 2026-10-15
- **Toolbar customization** — hide built-in buttons and add shortcuts (History, Passwords, Flows, Screenshot, Developer tools, Print).
- **History suggestions** — the address bar searches your whole history, including imported history.
- **Two-stage tab loading** — calm ring while connecting, glowing ring once content arrives.
- **Smoother tabs (macOS)** — new tabs wait until the page is ready; pages fade in on switch/close.

## 1.0.3 — 2026-10-12
- **Page theme** — sites render with their own background and theme instead of the app's dark window bleeding through.

## 1.0.2 — 2026-10-12
- **Popup windows (macOS)** — `window.open` / `target=_blank` work; sized popups (OAuth, payments) get a real window so `window.opener` survives.
- **Real input (macOS)** — agent clicks use OS-level events so gesture-gated flows (e.g. WebAuthn prompts) can be triggered.
- **Agent handoff** — `browser_ask_human` card shows on every tab; saved flows no longer race the user's manual step.

## 1.0.1 / 1.0.0 — 2026-10-11
- Initial releases: native browser (WebView2 / WKWebView) with an embedded MCP server, tab strip and omnibox, accessibility-tree snapshots, screenshots, console/network capture, password manager, history, downloads, Rewind, flows & activity log, self-updater.
