# claude-for-lazyme

A minimal local UI for managing Claude Code sessions across all your projects. The window is called Claude Deck.

It reads the sessions Claude Code already keeps on your computer and shows which ones need you, which are running and which just finished.

## Features

- Filter by Needs you, Running, Finished or All, with live counts
- Sessions grouped by project folder, with search and pinned projects
- Archive finished sessions to tidy the list, and restore them any time
- Red and green file comparisons when Claude wants to edit a file
- Git branch and unsaved changes, plus buttons to open the folder or VS Code
- Chat: approve or deny tools, answer questions, review plans, paste images, run slash commands, switch model and permission mode
- Optional desktop alerts when a session starts waiting for you
- Light and dark, following your system

Sessions open in another Claude window are read-only here, so two programs never write to the same session. You can continue one as a copy.

## Start

You need Node.js 20 or newer and Claude Code. It has been run on Windows only.

```
npm install
claude auth login
```

Then double-click `start.cmd`, or run `npm start`. Keep its console window open: closing it stops chats running there.

Browsing sessions works without signing in. Chat needs it.

## Keys

| Key | Action |
|---|---|
| `/` | Search |
| `J` / `K` | Next / previous session |
| `N` | Next session that needs you |
| `Enter` / `Shift+Enter` | Send / new line |

## How it works

| File | Job |
|---|---|
| `server.js` | Local HTTP server, live updates and request guard |
| `sessions.js` | Session list, live status, transcripts and git info |
| `chat.js` | Chats through the Claude Agent SDK, approvals and questions |
| `public/` | The page: plain HTML, CSS and JavaScript, no build step |

The server can run commands on your computer, so it listens on `127.0.0.1` only, checks the host and origin of every request, and needs a key stored in `.token`. Never share or commit that file.

Run the tests with `npm test`.

## Status

The automated tests pass, and approvals, questions and plans were checked with a scripted stand-in engine. Chat has not yet been tested end to end with a signed-in account.

Live status comes from files Claude Code does not document, so an update could break it.

## Personal use

This uses your own Claude login on your own computer. Anthropic does not allow offering claude.ai login in a product for other people without approval. Not affiliated with Anthropic.
