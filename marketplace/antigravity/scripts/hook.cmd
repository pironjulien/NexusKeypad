@echo off
rem Marketplace hook: runs the NexusKeypad helper installed by the Logitech plugin; without it, the answer that changes
rem nothing: "{}", and an explicit "allow" at PreToolUse, where Antigravity refuses the tool when no decision comes back.
setlocal
set "HOOK=%LOCALAPPDATA%\NexusKeypad\hook\nexuskeypad-hook.exe"
if exist "%HOOK%" goto run
if /i "%~2"=="PreToolUse" goto allow
echo {}
exit /b 0
:allow
echo {"decision": "allow"}
exit /b 0
:run
"%HOOK%" %*
exit /b 0
