# Development instructions

## Pitfalls

- The Logi plugin (`plugin/src/TrinitePadPlugin.csproj`) and anything it loads stay on `net10.0`, while the rest of the
  repository (hook, apercu, tests) targets .NET 11: Logi's plugin service ships its own .NET 10 runtime
  and would not load a .NET 11 DLL (dark keypad). Move it only when that service ships a newer runtime; a test
  (`Le_plugin_Logi_reste_en_net10`) fails otherwise.
- Frame rate cost lives in the Logi plugin service (each image sent is processed there), not in our rendering: images
  already have the pad size (116 px) and an image whose pixels did not change is never encoded or sent. Above 12 frames
  per second nothing more is visible on these small pixel arts, while the service saturates near 65 images/s.
  `outils\pad.ps1 cadence [1-60]` changes the base rate live and counts the images sent.
- Logi Options+ started from an AI desktop app (a packaged MSIX app such as Claude) stays bound to that app's job and
  dies when the app restarts, even with `CREATE_BREAKAWAY_FROM_JOB`: the pad goes black. Always start it through WMI
  (`outils\relancer_logi.ps1`, `Start-Logi` in get.ps1), so its parent is WmiPrvSE, never the app.
- Never close an AI app with `taskkill /T`: the process tree can include the Logi agent restarted from it. After any
  forced restart of an AI app, check `LogiPluginService` and the end of the pad's log.
- Logi recreates `Logs\plugin_logs\NexusKeypad.log` on every load attempt: each service start, each update, and the
  refused second load ("already loaded") it tries a moment later. Its history stops at the last attempt; read the pad's
  own log, which survives them: `%LOCALAPPDATA%\NexusKeypad\logs\NexusKeypad.log` (`PluginLog`, `JournalDurable`).
- The pad sleeps on the `GoToSleep` order the Options+ agent sends when the screen turns off; a service restarted
  after that order misses it and the pad stays on. While the screen is off, the plugin only draws a slow night sky
  (`Moteur.cs`). Keep the pad awake through Logi or the plugin, never through Windows power settings or DDC/CI. The
  relaunch runs in `hook\GarderAllume.cs` and writes its outcome to the pad's own log (`pad gardé allumé : …`): a
  service that died with no such line and no `moteur arrêté` was killed from outside, not by the night mode.
- Claude's hooks (`connecteurs/hooks/hooks.json`) start `cmd.exe` with `args`, without a shell: `/v:on` and
  `!LOCALAPPDATA!`, never `%LOCALAPPDATA%` (a `&` or `^` in the profile folder cuts the line), and `.\` before the
  program (Claude sets `NoDefaultCurrentDirectoryInExePath`). NexusSystem's `CatalogTests` holds the exact arguments:
  update it in the commit that pins the first release carrying a change.
- When moving or rewriting a Claude plugin (status line, connector), never bring back a Nexus Relay line under the
  prompt (`ui.render` SessionMode, `$.ui.status`): it was dropped in 1.8.25 and came back with three migrations.

## Decisions

- Frame rates chosen by the user after a bench (1.8.40): heads of the AIs that work or call at 12 fps
  (`Moteur.AnimationMs`), everything else at 4 fps (`ToursLents`); screen off: AI heads at 4 fps, night sky at 2. Do
  not change them without the user's request.
- The pad staying lit while the PC screen is off is wanted: never "fix" it.
- The pixel-art heads stay; no key, row or pad behaviour is added or replaced without the user's explicit request.
- The keypad's purpose is the key that blinks when an AI waits for the user, above all while the PC screen is off: judge
  changes on that. Rejected (2026-12-22), not to be proposed again: the quota's consumption pace (it depends on the
  model and the plan) and approve/deny keys (three AIs share the pad: no free key). Rejected too (2026-12-23): more AIs
  than the three (Claude, Codex, Antigravity), and dropping the animations to please the Logitech Marketplace. The two
  plugins sent there stay in review: neither withdrawn nor sent again before Logitech answers.
- Logi Options+ 3.10 refused 1.12.1, then 1.12.2, until the user approved each in Options+: group fixes into few
  releases. The installer says when it is missing (exit code 3).
  The AI that ships an update approves it itself on the user's PCs, in the background (NexusWindows), without asking: the user's standing
  order of 2026-12-30. Only for NexusKeypad, already approved once on that PC, in the stable release the maintenance has just installed
  with every check green. Any other plugin, a first installation, or a build that is not that release still needs the user's yes. Way:
  `outils\approuver.ps1` (exit code 0: the installed version runs). By hand if Options+ changes: MX Keypad > Personnaliser les touches > Toutes les actions > NexusKeypad > Approuver et charger, then read in the pad's log that
  the new version started, and close the window.
  1.12.0 and earlier loaded without it: Logi Plugin Service 6.5, installed on 2026-12-17, came between the two.
  A release is finished once it is installed and approved on both of the user's PCs (the second was forgotten for 1.12.2
  and 1.12.3, yellow triangles on 2026-12-22); over SSH, act in the user's session (interactive task), never session 0.
- The AI tries a key itself, never the user: one short question if it changes something on the PC (the updates key installs them), then
  `outils\pad.ps1 --reel appui <place>` and the outcome read in the pad's log (the user's remark of 2027-01-01).
- Options+ stuck on `Initializing application`: its agent hangs, without its pipe `logitech_kiros_agent-…` (2026-12-22).
  Traced at a start on 2026-12-22: the pipe is there from sign-in and goes at the very second Remote Desktop takes over the
  session opened on the PC itself; an agent restarted inside Remote Desktop survives later reconnections. The pad keeps working.
  Restart the `OptionsPlusUpdaterService` service (elevated): it starts the agent again; killing the agent alone is not
  enough. After an approval, the preview keeps its yellow triangles until Options+ is reopened: trust `outils\pad.ps1`
  (`cadence`: images sent).
- Logitech's only developer channel is its Discord (https://discord.com/invite/etJCPZytHg); the `Logitech/actions-sdk`
  issues are closed. Posts there are prepared to the last detail and sent by the user.
