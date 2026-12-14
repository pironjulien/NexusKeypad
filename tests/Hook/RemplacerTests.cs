using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

// Atomic replacement of a hook state (temporary folder only): a reader that holds the target without delete sharing
// for a moment no longer loses the new state (06/12 and 14/12: "UnauthorizedAccessException … NoPathName").
public sealed class RemplacerTests : IDisposable
{
    private readonly String _dossier = Directory.CreateTempSubdirectory("nexuskeypad-remplacer-").FullName;

    public void Dispose() => Directory.Delete(this._dossier, recursive: true);

    [Fact]
    public void Lecteur_passager_sans_partage_de_suppression_attendu()
    {
        var cible = Path.Combine(this._dossier, "s.json");
        var source = cible + ".tmp";
        File.WriteAllText(cible, "ancien");
        File.WriteAllText(source, "nouveau");
        var lecteur = new FileStream(cible, FileMode.Open, FileAccess.Read, FileShare.Read);
        var pauses = 0;
        JournalHook.Remplacer(source, cible, ms =>
        {
            if (++pauses == 2) { lecteur.Dispose(); } // le lecteur finit sa lecture pendant les essais
        });
        Assert.Equal("nouveau", File.ReadAllText(cible));
        Assert.False(File.Exists(source));
        Assert.Equal(2, pauses);
    }

    [Fact]
    public void Refus_durable_garde_le_chemin_pour_le_journal()
    {
        var cible = Path.Combine(this._dossier, "s.json");
        var source = cible + ".tmp";
        File.WriteAllText(cible, "ancien");
        File.WriteAllText(source, "nouveau");
        using var lecteur = new FileStream(cible, FileMode.Open, FileAccess.Read, FileShare.Read);
        var pauses = 0;
        var ex = Assert.ThrowsAny<Exception>(() => JournalHook.Remplacer(source, cible, _ => pauses++));
        Assert.True(ex is IOException or UnauthorizedAccessException);
        Assert.Equal(cible, ex.Data[JournalHook.CleChemin]);
        Assert.Equal(JournalHook.EssaisRemplacer - 1, pauses);
    }
}
