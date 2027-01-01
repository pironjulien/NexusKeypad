# Approves, in the background, the NexusKeypad version that Logi Options+ holds back after an update: the user's standing order
# of 2026-12-30 (AGENTS.md), for the stable release just installed by the maintenance and a plugin already approved on that PC.
# Drives Options+ with the installed NexusWindows, never the mouse nor the keyboard, then reads in the pad's log that the
# installed version started. PowerShell 7, in the user's own session (over SSH: an interactive scheduled task).
#   pwsh -NoProfile -File outils\approuver.ps1
# Exit code: 0 the installed version runs, 1 it does not (the reason is the last line).
$ErrorActionPreference = 'Stop'
$journal = Join-Path $env:LOCALAPPDATA 'NexusKeypad\logs\NexusKeypad.log'
$recu = Get-Content -Raw -LiteralPath (Join-Path $HOME '.nexus\status\nexussystem-update.json') | ConvertFrom-Json
$produit = @($recu.products | Where-Object key -EQ 'keypad')[0]
$version = $produit.installedVersion
if (-not $version -or $version -ne $produit.publishedVersion) { "Not approved: '$version' is not the published release '$($produit.publishedVersion)'."; exit 1 }
function Test-Demarre {
    $derniere = Get-Content -LiteralPath $journal -ErrorAction SilentlyContinue | Where-Object { $_ -match 'moteur d\S+ : NexusKeypadPlugin (\S+)' } | Select-Object -Last 1
    $derniere -match 'NexusKeypadPlugin (\S+)' -and $Matches[1] -eq $version
}
if (Test-Demarre) { "NexusKeypad $version already runs."; exit 0 }

$info = [Diagnostics.ProcessStartInfo]::new((Join-Path $HOME '.nexus\nexus-windows\NexusWindows.exe'))
'--mcp', '--agent', 'claude' | ForEach-Object { $info.ArgumentList.Add($_) }
$info.RedirectStandardInput = $info.RedirectStandardOutput = $info.CreateNoWindow = $true
$info.StandardOutputEncoding = [Text.Encoding]::UTF8
$info.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
$moteur = [Diagnostics.Process]::Start($info)
$script:numero = 0
function Send-Requete([string]$Methode, $Parametres) {
    $script:numero++
    $moteur.StandardInput.WriteLine((@{ jsonrpc = '2.0'; id = $script:numero; method = $Methode; params = $Parametres } | ConvertTo-Json -Depth 20 -Compress))
    $moteur.StandardInput.Flush()
    while ($ligne = $moteur.StandardOutput.ReadLine()) {
        $reponse = $ligne | ConvertFrom-Json -AsHashtable
        if ($reponse.id -eq $script:numero) { return $reponse }
    }
    throw 'NexusWindows stopped.'
}
function Invoke-Outil([string]$Nom, $Arguments) {
    ((Send-Requete 'tools/call' @{ name = $Nom; arguments = $Arguments }).result.content | Where-Object type -EQ 'text' | ForEach-Object text) -join "`n"
}
# The element of this id in the window, clicked; a click refused because the window still moves is asked again.
function Invoke-Clic([long]$Fenetre, [string]$Id, [string]$Nom = '', [int]$Essais = 12) {
    for ($i = 0; $i -lt $Essais; $i++) {
        $trouve = [regex]::Matches((Invoke-Outil 'look' @{ window = $Fenetre; show = 'elements' }), "(?m)^\[(\d+)\].* id=$Id(?: .*)?$") |
            Where-Object { $_.Value.Contains($Nom) } | Select-Object -First 1
        if ($trouve) {
            $pas = @{ kind = 'click'; target = "[$($trouve.Groups[1].Value)]"; confirm = $Id -eq 'nexuskeypad-support-url' }
            if ((Invoke-Outil 'act' @{ window = $Fenetre; steps = @($pas); then = 'none' }) -notmatch 'no input sent|Nothing was sent|"refused"') { return $true }
        }
        Start-Sleep -Milliseconds 1200
    }
    return $false
}
try {
    $null = Send-Requete 'initialize' @{ protocolVersion = '2025-06-18'; capabilities = @{}; clientInfo = @{ name = 'claude'; version = '1' } }
    $moteur.StandardInput.WriteLine('{"jsonrpc":"2.0","method":"notifications/initialized"}')
    if ((Invoke-Outil 'launch' @{ app = 'Logi Options+'; then = 'elements' }) -notmatch '"id":(\d+)') { throw 'Logi Options+ did not open.' }
    $fenetre = [long]$Matches[1]
    # Left on another page, Options+ reopens there: each step is skipped when a later one is already at hand.
    if (-not (Invoke-Clic $fenetre 'button-open-plugin-list' -Essais 1)) {
        $null = Invoke-Clic $fenetre 'device-list-device-item-anchor-image' '"MX Keypad"' 6
        $null = Invoke-Clic $fenetre 'btn-customise-config'
        if (-not (Invoke-Clic $fenetre 'button-open-plugin-list')) { throw 'The list of all actions was not found.' }
    }
    if (-not (Invoke-Clic $fenetre 'action-type-plugin-group-nexuskeypad')) { throw 'NexusKeypad is not in the list of plugins.' }
    if (-not (Invoke-Clic $fenetre 'nexuskeypad-support-url')) { throw 'The button that approves it was not found.' }
    for ($i = 0; $i -lt 30 -and -not (Test-Demarre); $i++) { Start-Sleep 1 }
    $null = Invoke-Outil 'window' @{ window = $fenetre; action = 'close' }
    if (-not (Test-Demarre)) { throw "NexusKeypad $version did not start within 30 s." }
    "NexusKeypad $version approved and running."
} catch {
    "Not approved: $($_.Exception.Message)"
    exit 1
} finally {
    $moteur.StandardInput.Close()
    if (-not $moteur.WaitForExit(8000)) { $moteur.Kill() }
}
