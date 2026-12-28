using System.Diagnostics;
using System.Reflection;

namespace NexusKeypad.Tests;

public sealed class LogiLifecycleTests
{
    [Theory]
    [InlineData("success")]
    [InlineData("bad-signature")]
    [InlineData("missing-tool")]
    [InlineData("foreign-process")]
    [InlineData("stop-failed")]
    [InlineData("stop-failed-after-stop")]
    [InlineData("stop-control-timeout")]
    [InlineData("stop-unconfirmed")]
    [InlineData("agent-restart")]
    [InlineData("agent-restart-ignores-stop")]
    [InlineData("agent-restart-never-stops")]
    [InlineData("agent-restart-forever")]
    [InlineData("start-refused")]
    [InlineData("start-unconfirmed")]
    [InlineData("copy-failed-existing")]
    [InlineData("copy-failed-new")]
    [InlineData("rollback-failed")]
    [InlineData("approval-needed")]
    [InlineData("other-edition")]
    [InlineData("other-edition-last")]
    [InlineData("load-unconfirmed")]
    public async Task OfficialPluginServiceLifecycleNeverTouchesTheKeyboardAgent(String scenario)
    {
        String Metadata(String key) => typeof(LogiLifecycleTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == key).Value;
        var depot = Metadata("NexusKeypad.Repository");
        var racine = Path.Combine(Metadata("NexusKeypad.Build"), "lifecycle", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(racine);
        try
        {
            var info = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe"))
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File",
                Path.Combine(depot, "tests", "Connecteurs", "LogiLifecycleFixture.ps1"), "-Installer", Path.Combine(depot, "get.ps1"), "-Root", racine, "-Case", scenario })
            {
                info.ArgumentList.Add(argument);
            }
            using var processus = Process.Start(info)!;
            var sortie = processus.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var erreur = processus.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            using var limite = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            limite.CancelAfter(TimeSpan.FromSeconds(30));
            try { await processus.WaitForExitAsync(limite.Token); }
            finally { if (!processus.HasExited) { processus.Kill(entireProcessTree: true); } }
            Assert.True(processus.ExitCode == 0, await sortie + await erreur);
        }
        finally { Directory.Delete(racine, recursive: true); }
    }

    // outils\relancer_logi.ps1 beside a made-up get.ps1: a refused stop or start was announced as a restart, exit code 0.
    [Theory]
    [InlineData("stop", 1, "stop")]
    [InlineData("start", 1, "stop start")]
    [InlineData("", 0, "stop start")]
    public async Task RestartToolReportsARefusedStopOrStart(String refused, Int32 expected, String calls)
    {
        String Metadata(String key) => typeof(LogiLifecycleTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == key).Value;
        var racine = Path.Combine(Metadata("NexusKeypad.Build"), "lifecycle", Guid.NewGuid().ToString("N"));
        var outil = Path.Combine(racine, "outils", "relancer_logi.ps1");
        Directory.CreateDirectory(Path.GetDirectoryName(outil)!);
        try
        {
            File.Copy(Path.Combine(Metadata("NexusKeypad.Repository"), "outils", "relancer_logi.ps1"), outil);
            // The plugin still loaded writes to its log at any time, a refusal included.
            // The pause: file times follow a coarser clock than Get-Date, and a real load takes seconds.
            await File.WriteAllTextAsync(Path.Combine(racine, "get.ps1"), $$"""
                param([string]$LogiService)
                Add-Content (Join-Path $PSScriptRoot 'calls.txt') $LogiService
                if ($LogiService -eq 'start') { Start-Sleep -Milliseconds 200; $null = New-Item -Force (Join-Path $env:LOCALAPPDATA 'Logi\LogiPluginService\Logs\plugin_logs\NexusKeypad.log') }
                if ($LogiService -eq '{{refused}}') { exit 1 }
                exit 0
                """, TestContext.Current.CancellationToken);
            var info = new ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-File", outil })
            {
                info.ArgumentList.Add(argument);
            }
            info.Environment["LOCALAPPDATA"] = racine;
            using var processus = Process.Start(info)!;
            var sortie = processus.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            using var limite = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            limite.CancelAfter(TimeSpan.FromSeconds(30));
            try { await processus.WaitForExitAsync(limite.Token); }
            finally { if (!processus.HasExited) { processus.Kill(entireProcessTree: true); } }
            Assert.Equal(expected, processus.ExitCode);
            Assert.Equal(calls, String.Join(' ', await File.ReadAllLinesAsync(Path.Combine(racine, "calls.txt"), TestContext.Current.CancellationToken)));
            Assert.Equal(expected == 0, (await sortie).Contains("Service de plugins Logi relanc", StringComparison.Ordinal));
        }
        finally { Directory.Delete(racine, recursive: true); }
    }
}
