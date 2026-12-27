# Agent Tracker

A small Windows app that shows what every AI agent on this computer is doing, which ones need you, which are finished, and how many tokens each model and provider used. It includes a desktop widget.

Run `AgentTracker.exe`. Nothing else has to be installed. Closing the window leaves the widget and the tray icon running. Right-click either one for the options: show the widget, keep it above other windows, start with Windows, exit.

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
| `App.cs`, `*.xaml` | Dashboard, widget and tray icon |
| `Test.cs` | Checks with made-up sessions |
