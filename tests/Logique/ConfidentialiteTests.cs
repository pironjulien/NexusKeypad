using System.Reflection;
using System.Text.RegularExpressions;

namespace NexusKeypad.Tests;

// The privacy policies say what the code keeps. Reviewed whole on 2026-12-22: several files were missing from them, and a
// window title could reach the log, which the PC Dashboard policy rules out.
public sealed class ConfidentialiteTests
{
    private static String Racine => typeof(ConfidentialiteTests).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(a => a.Key == "NexusKeypad.Repository").Value!;

    private static IEnumerable<(String Nom, String Texte)> Sources() => new[] { Path.Combine("plugin", "src"), "hook" }
        .SelectMany(d => Directory.EnumerateFiles(Path.Combine(Racine, d), "*.cs", SearchOption.AllDirectories))
        .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
        .Select(f => (Path.GetFileName(f), File.ReadAllText(f)));

    [Fact]
    public void Chaque_fichier_garde_est_nomme_dans_la_politique()
    {
        var politique = File.ReadAllText(Path.Combine(Racine, "PRIVACY.md"));
        // Data files the sources name in full, wherever they are built.
        var connus = new[]
        {
            "antigravity-conversations.json", "antigravity-quota.json", "quota-antigravity.json", "vues.json", "logi-garde.txt",
            "hook.log", "keypad.json",
        };
        var sources = String.Join('\n', Sources().Select(s => s.Texte));
        Assert.All(connus, nom => Assert.True(sources.Contains(nom, StringComparison.Ordinal), $"{nom}: no longer written, remove it here and from PRIVACY.md."));
        Assert.All([.. connus, "etats-en-direct.json", "quota-claude.json", "diagnostics", "journal\\keypad"], nom =>
            Assert.True(politique.Contains(nom, StringComparison.Ordinal), $"PRIVACY.md does not name {nom}."));
    }

    [Fact]
    public void Aucun_titre_de_fenetre_au_journal()
    {
        foreach (var (nom, texte) in Sources())
        {
            Assert.False(Regex.IsMatch(texte, @"PluginLog\.\w+\([^;]*Uia\.Titre\w*\("), $"{nom} logs a window title.");
        }
    }

    [Fact]
    public void Aucune_adresse_entiere_du_site_au_journal()
    {
        // Its query and fragment can carry an identifier or a token: the host alone is enough for a diagnosis.
        foreach (var (nom, texte) in Sources())
        {
            Assert.False(Regex.IsMatch(texte, @"PluginLog\.\w+\([^;]*this\.Url\b"), $"{nom} logs the whole address of a key.");
        }
    }
}
