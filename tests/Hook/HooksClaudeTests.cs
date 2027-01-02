using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace NexusKeypad.Tests;

// Claude's hooks as shipped (connecteurs\hooks\hooks.json), started the way Claude Code starts a command with "args": no
// shell, one argument each. A PowerShell per event cost about 200 ms, twice per tool.
public sealed class HooksClaudeTests : IDisposable
{
    // Spaces and signs that cmd.exe reads as its own, on purpose: a Windows profile folder can hold them.
    private readonly String _profil = Directory.CreateTempSubdirectory("nexuskeypad hooks a&b^c (d) %e ").FullName;

    public void Dispose() => Directory.Delete(this._profil, recursive: true);

    private static JsonObject Hooks => JsonNode.Parse(File.ReadAllText(Path.Combine(Entree.Depot, "connecteurs", "hooks", "hooks.json")))!["hooks"]!.AsObject();

    private (Int32 Code, String Erreurs) Lancer(String evenement)
    {
        var hook = Hooks[evenement]![0]!["hooks"]![0]!;
        var info = new ProcessStartInfo(hook["command"]!.GetValue<String>())
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), WorkingDirectory = this._profil,
        };
        foreach (var argument in hook["args"]!.AsArray())
        {
            info.ArgumentList.Add(argument!.GetValue<String>());
        }

        info.Environment["USERPROFILE"] = this._profil;
        info.Environment["LOCALAPPDATA"] = Path.Combine(this._profil, "local appdata");
        // Claude Code sets it: cmd.exe then no longer finds a program by its bare name in the current folder.
        info.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        using var processus = Process.Start(info)!;
        var sortie = processus.StandardOutput.ReadToEndAsync();
        var erreurs = processus.StandardError.ReadToEndAsync();
        processus.StandardInput.Write("""{"session_id":"s1","tool_name":"Bash"}""");
        processus.StandardInput.Close();
        Assert.True(processus.WaitForExit(30000), evenement);
        Assert.NotNull(sortie.Result);
        return (processus.ExitCode, erreurs.Result);
    }

    [Fact]
    public void Chaque_evenement_atteint_le_programme_sans_PowerShell()
    {
        var dossier = Directory.CreateDirectory(Path.Combine(this._profil, "local appdata", "NexusKeypad", "hook")).FullName;
        File.Copy(Entree.Hook, Path.Combine(dossier, "nexuskeypad-hook.exe"));
        Assert.Equal(14, Hooks.Count);
        foreach (var (evenement, groupes) in Hooks)
        {
            Assert.DoesNotContain("powershell", groupes![0]!["hooks"]!.ToJsonString(), StringComparison.OrdinalIgnoreCase); // the matcher names the PowerShell tool
            Assert.Equal((0, ""), this.Lancer(evenement));
            var accuse = JsonNode.Parse(File.ReadAllText(Path.Combine(this._profil, ".nexus", "trinite", "diagnostics", "claude", "s1.json")))!;
            Assert.Equal(evenement, accuse["event"]!.GetValue<String>());
        }
    }

    // In Bypass permissions, the Claude app opens the session Claude was asked for without a card only when no PreToolUse hook
    // could cover that tool. No matcher, or any sign beyond these, counts as covering every tool: exact names only.
    [Fact]
    public void Le_filtre_de_PreToolUse_ne_fait_pas_redemander_l_accord_d_ouvrir_une_session()
    {
        var filtre = Hooks["PreToolUse"]![0]!["matcher"]!.GetValue<String>();
        Assert.Matches("^[a-zA-Z0-9_|, -]+$", filtre);
        var outils = filtre.Split('|');
        // What the key reads before a tool: a question, the end-of-turn box, a sub-agent, and the tools a turn starts with.
        foreach (var outil in new[] { "AskUserQuestion", "mcp__ccd_turn__wrap_up", "mcp__ccd_turn__update_plan", "Agent", "Task", "Bash", "PowerShell", "Read", "ToolSearch" })
        {
            Assert.Contains(outil, outils);
        }

        Assert.DoesNotContain("mcp__ccd_session__start_session", outils);
        // The other tools (MCP servers) still show Claude at work when they end.
        Assert.Null(Hooks["PostToolUse"]![0]!["matcher"]);
        Assert.Null(Hooks["PostToolUseFailure"]![0]!["matcher"]);
    }

    [Fact]
    public void Programme_absent_reste_silencieux() => Assert.Equal((0, ""), this.Lancer("PreToolUse"));
}
