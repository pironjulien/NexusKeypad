---
name: nexus-keypad
description: Diagnose, enable or disable this AI app's NexusKeypad connection when the user asks about the Logitech keypad, its AI buttons or connection state.
---

# NexusKeypad

One keypad engine runs in Logitech Options+. This connector reports this AI app's live activity to the keypad
locally (and exact usage for Claude); it adds no second pad engine and no MCP server.

Read-only diagnostic, with this app's name (`claude`, `codex` or `antigravity`):

```powershell
& (Join-Path $env:LOCALAPPDATA 'NexusKeypad\hook\nexuskeypad-hook.exe') connecteur <app> status
```

On the user's explicit request, replace `status` with `enable` or `disable`. The installer preserves other plugins,
hooks and settings and never installs duplicate activity hooks. Disabling the connector stops activity reporting
and its completion note, including callbacks already loaded by a running app; the keypad then shows its setup icon.

`Pret` proves the connector files and their activation only, not that the running app has loaded them; the keypad
verifies the app connection separately. Respect the host's permission and reload flow and never interrupt a working
conversation. Never claim a microphone, usage view or conversation-opening action works from file presence alone.

Keypad dark, frozen or on the Logi logo: first read the keypad's own log, which survives every restart of Logi's
plugin service, before concluding anything: `%LOCALAPPDATA%\NexusKeypad\logs\` (one file per edition, such as
`NexusKeypad.log`; Logi's own plugin log restarts empty with each load). Lines starting `pad gardé allumé :` give the
outcome of each relaunch that keeps the keypad lit while the screen is off; a service gone with no such line and no
`moteur arrêté` was stopped from outside. If `LogiPluginService` is not running, start it only with the `get.ps1`
shipped in the keypad plugin's `bin` folder (`%LOCALAPPDATA%\Logi\LogiPluginService\Plugins\<plugin>\bin`):
`get.ps1 -LogiService start`, which creates it through WMI. Never start `LogiPluginService.exe` or its tool directly
from this app: the service would belong to the app's process job and die with the app, leaving the keypad dark again.

Where to look for a failure (`status` lists this app's paths under `logs`); all local, never sent anywhere, and none
holds conversation text:
- Keypad log, `%LOCALAPPDATA%\NexusKeypad\logs\<edition>.log` (`pad`): each load starts with `moteur démarré :` and
  the running version; key failures, keys ignored while the plugin stops, and keys that failed with no AI targeted.
- Hook failures, `%USERPROFILE%\.nexus\trinite\logs\hook.log` (`hook`, rotated to `hook.1.log` at 512 KB): one line
  per failure, with the agent and event, the exception type and a cleaned message start. Empty or absent means no
  failure, not that the hooks run.
- Live states, `%USERPROFILE%\.nexus\trinite\<app>\<session>.json` (`states`): what the keypad shows per session.
- Session receipts, `%USERPROFILE%\.nexus\trinite\diagnostics\<app>\<session>.json` (`sessionDiagnostics`): the last
  event the hook received for that session, whether it changed the state (`published`) and why not (`reason`). No
  receipt for a working session means this app is not calling the hook. States and receipts older than 7 days are
  removed when the keypad loads.
- Key presses (NexusKeypad edition only), `%USERPROFILE%\.nexus\journal\keypad\<app>\<YYYY-MM>.jsonl` (`keys`): one
  line per key aimed at this app, with its outcome and short cause.

Per app:
- Claude: a pre-existing complete `nexus-keypad@nexus` (private) or `nexus-keypad@nexus-plugins` (NexusSystem
  catalog) plugin is preserved and used as the connector instead of adding another one.
- Codex: a `nexus-keypad@nexus-plugins` plugin (NexusSystem catalog) is likewise preserved and used as the
  connector. The bundled lifecycle hooks run only after the user reviews and trusts them in Codex; never create trust
  entries or bypass that review. Until then, and in any case, Codex's session logs remain the source for history,
  names, quotas, asynchronous questions and conversation details; child events, concurrent tools and late callbacks
  must not mark a busy parent conversation finished. The completion sound stays Codex's own.
- Antigravity: activity hooks live in the plugin's root `hooks.json`; its Stop event plays the bundled completion
  note through the shared native program. The installer resolves the program path and migrates only former
  NexusKeypad global handlers. Use `disable` before removing the connector.
  Its `nexus-keypad/pad` sidecar (enabled with the connector) publishes the conversation list and the usage summary to
  `%USERPROFILE%\.nexus\trinite\api` through Antigravity's official API; no debugging port is used. Keypad shows
  no conversation or quota for Antigravity: check that this sidecar is enabled in Antigravity's customizations and
  that `antigravity-conversations.json` there is a few seconds old.
