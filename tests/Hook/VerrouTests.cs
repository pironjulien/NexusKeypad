using Loupedeck.TrinitePlugin;
using NexusKeypad.Hook;

namespace NexusKeypad.Tests;

// Session lock of the hook (temporary folder only): a file held open by one call at a time, which Windows gives back by
// itself when that call ends, killed or not. Until 1.12.2 the lock was the file's mere existence: a deletion or creation
// refused for a moment lost a state (16/12 and 18/12), and a killed call blocked its session for 30 seconds.
public sealed class VerrouTests : IDisposable
{
    private readonly String _dossier = Directory.CreateTempSubdirectory("nexuskeypad-verrou-").FullName;

    private String Verrou => Path.Combine(this._dossier, "s1.lock");

    public void Dispose() => Directory.Delete(this._dossier, recursive: true);

    [Fact]
    public void Un_refus_d_acces_passager_est_attendu()
    {
        var (essais, pauses) = (0, 0);
        using var tenu = Program.PrendreVerrou(this.Verrou, chemin =>
            ++essais < 4 ? throw new UnauthorizedAccessException() : Program.OuvrirVerrou(chemin), _ => pauses++);
        Assert.NotNull(tenu);
        Assert.Equal((4, 3), (essais, pauses));
    }

    [Fact]
    public void Un_refus_d_acces_durable_rend_la_main_avec_son_chemin()
    {
        var pauses = 0;
        var ex = Assert.Throws<UnauthorizedAccessException>(() =>
            Program.PrendreVerrou(this.Verrou, _ => throw new UnauthorizedAccessException(), _ => pauses++));
        Assert.Equal(Program.RefusVerrou - 1, pauses);
        Assert.Equal(this.Verrou, ex.Data[JournalHook.CleChemin]);
    }

    [Fact]
    public void Un_verrou_tenu_est_attendu_puis_pris()
    {
        var premier = Program.PrendreVerrou(this.Verrou);
        Assert.NotNull(premier);
        var pauses = 0;
        using var second = Program.PrendreVerrou(this.Verrou, pause: _ =>
        {
            if (++pauses == 3) { premier.Dispose(); } // given back by its owner
        });
        Assert.NotNull(second);
        Assert.Equal(3, pauses);
    }

    [Fact]
    public void Un_fichier_laisse_par_un_appel_tue_ne_bloque_personne()
    {
        File.WriteAllText(this.Verrou, ""); // just now: until 1.12.2, 30 seconds of waiting and lost states
        using (var tenu = Program.PrendreVerrou(this.Verrou, pause: _ => Assert.Fail("Nobody holds it: no wait.")))
        {
            Assert.NotNull(tenu);
        }

        Assert.False(File.Exists(this.Verrou), "Given back: the file leaves with it.");
    }

    // The AI apps give a hook 10 seconds: it must give up, and say so in its log, before they cut it.
    [Fact]
    public void Un_verrou_jamais_rendu_est_abandonne_avant_le_delai_de_l_appli()
    {
        Assert.True(Program.AttenteVerrou <= TimeSpan.FromSeconds(8));
        using var tenu = Program.PrendreVerrou(this.Verrou);
        var chrono = System.Diagnostics.Stopwatch.StartNew();
        Assert.Null(Program.PrendreVerrou(this.Verrou, attente: TimeSpan.FromMilliseconds(200)));
        Assert.InRange(chrono.ElapsedMilliseconds, 150, 5000);
    }

    // The real race, on real files: one owner at a time, no call lost.
    [Fact]
    public async Task Des_appels_simultanes_passent_un_par_un_sans_perte()
    {
        var (dedans, ensemble, pris) = (0, 0, 0);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                using var tenu = Program.PrendreVerrou(this.Verrou, pause: _ => Thread.Sleep(1), attente: TimeSpan.FromSeconds(30));
                Assert.NotNull(tenu);
                if (Interlocked.Increment(ref dedans) != 1) { Interlocked.Increment(ref ensemble); }
                Interlocked.Increment(ref pris);
                Interlocked.Decrement(ref dedans);
            }
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        Assert.Equal((800, 0), (pris, ensemble));
    }
}
