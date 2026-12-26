@echo off
title Claude Deck - close this window to stop
cd /d "%~dp0"
node server.js --open
pause
