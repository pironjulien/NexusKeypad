@echo off
rem Marketplace hook: runs the NexusKeypad helper installed by the Logitech plugin; without it, the answer that changes
rem nothing: "{}", and an explicit "allow" at PreToolUse, where Antigravity refuses the tool when no decision comes back.
setlocal
set "HOOK=%LOCALAPPDATA%\NexusKeypad\hook\nexuskeypad-hook.exe"
if exist "%HOOK%" goto run
rem Sidecar without the helper: nothing to publish, stopped for good (restart_policy on-failure).
if /i "%~1"=="sidecar" exit /b 0
if /i "%~2"=="PreToolUse" goto allow
echo {}
exit /b 0
:allow
echo {"decision": "allow"}
exit /b 0
:run
if /i "%~1"=="sidecar" goto sidecar
"%HOOK%" %*
exit /b 0
:sidecar
rem Antigravity restarts the sidecar only after a failure: its exit code goes back to it.
"%HOOK%" %*
exit /b %errorlevel%
