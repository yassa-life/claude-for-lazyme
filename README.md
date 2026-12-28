# Agent Tracker

A small Windows app that shows what every AI agent on this computer is doing, which ones need you, which are finished, and how many tokens each model and provider used. It includes a desktop widget and a small taskbar widget.

Run `AgentTracker.exe`. Nothing else has to be installed. Closing the window leaves the widgets and the tray icon running.

- **Chats:** every session with its state and its tokens split into new input, cache and output. Point at a chat to see its tokens per model. Filter by app, project, model or state; the first three also apply to the token totals on the right
- **Alerts:** a Windows notification when an agent starts waiting for you. The widget gets an orange outline and says which agent is waiting and why. Click the notification to open the chat. To silence it, turn off Agent Tracker in Windows Settings > System > Notifications
- **Desktop widget:** a preview, and a button to add the widget to the desktop or remove it. Its style can be Solid, Clear, Blur or Acrylic glass, in the Windows color or your own, with an adjustable color strength. It can shrink to three small counts that open into the full widget when you point at them. Keeping it above other windows and starting with Windows can be set here too, or by right-clicking the widget or the tray icon
- **Taskbar widget:** how many agents need you, how many are working and today's tokens, next to the tray icons on the main screen. Click it to open the window. It only uses the space your app buttons leave free: as that shrinks it drops the tokens, then shows one count, then hides. It can also stay shrunk to its counts and open the details above it when you point at it

## What it reads

| App | Sessions | Needs you / working | Tokens |
|---|---|---|---|
| Claude Code | yes | its own live status | yes |
| Codex | yes, also compressed ones | from its session log | yes |
| GitHub Copilot (CLI and VS Code agent) | yes | from its event log | yes |
| Gemini CLI | yes | working only | yes |
| Antigravity | yes | from its database | newer chats only, older ones are encrypted |
| Cursor | yes | from its database | not saved by Cursor on this computer |

Everything is read-only and stays on this computer. Totals are kept in `%LOCALAPPDATA%\AgentTracker`, so they survive an agent deleting its old logs. Tokens include text read from cache, which is usually most of the total.

These file formats are not documented by their makers, so an update can break one of them. The window says so when something cannot be read.

## Build

`build.cmd` uses the C# compiler that is part of Windows. `build.cmd test` runs the checks.

| File | Job |
|---|---|
| `Scanner.cs` | Finds sessions, states and tokens for each agent |
| `Native.cs` | Windows' own SQLite and archive libraries, and a small protobuf reader |
| `App.cs`, `*.xaml` | Dashboard, widgets and tray icon |
| `Test.cs` | Checks with made-up sessions |
