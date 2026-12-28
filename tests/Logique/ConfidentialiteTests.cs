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
    public void L_adresse_des_pages_de_Chrome_est_dans_chaque_politique()
    {
        // PRIVACY.md, the one of the complete edition, was the only one not to say it (2026-12-29).
        Assert.True(Sources().Any(s => s.Nom == "AppliWeb.cs" && s.Texte.Contains("Uia.AdresseDocument(", StringComparison.Ordinal)),
            "Page addresses are no longer read: remove them here, from the policies and from the README.");
        foreach (var nom in new[] { "README.md", "PRIVACY.md", "PRIVACY-AI-AGENTS-PC.md", "PRIVACY-PC-DASHBOARD.md" })
        {
            var texte = Regex.Replace(File.ReadAllText(Path.Combine(Racine, nom)), @"\s+", " ");
            Assert.True(Regex.IsMatch(texte, "addresses of (the pages shown in Google )?Chrome app windows", RegexOptions.IgnoreCase)
                && texte.Contains("neither kept nor logged", StringComparison.Ordinal), $"{nom} does not say that page addresses are read.");
        }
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
