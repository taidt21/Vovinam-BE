@echo off
setlocal DisableDelayedExpansion
node "%~dp0scripts\publish.cjs"
exit /b %errorlevel%
