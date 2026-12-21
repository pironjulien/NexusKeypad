using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

// Session lock of the hook (temporary folder only). While one call deletes its lock, Windows answers "access denied", not
// "file exists", to the next call's creation: that call stopped and its state was lost (16/12 and 18/12:
// "UnauthorizedAccessException 0x80070005 - UnauthorizedAccess_IODenied_Path").
public sealed class VerrouTests : IDisposable
{
    private readonly String _dossier = Directory.CreateTempSubdirectory("nexuskeypad-verrou-").FullName;

    private String Verrou => Path.Combine(this._dossier, "s1.lock");

    public void Dispose() => Directory.Delete(this._dossier, recursive: true);

    [Fact]
    public void Un_refus_d_acces_passager_est_attendu()
    {
        var (essais, pauses) = (0, 0);
        Assert.True(NexusKeypad.Hook.Program.PrendreVerrou(this.Verrou, _ =>
        {
            if (++essais < 4) { throw new UnauthorizedAccessException(); }
        }, _ => pauses++));
        Assert.Equal((4, 3), (essais, pauses));
    }

    [Fact]
    public void Un_refus_d_acces_durable_rend_la_main_avec_son_chemin()
    {
        var pauses = 0;
        var ex = Assert.Throws<UnauthorizedAccessException>(() =>
            NexusKeypad.Hook.Program.PrendreVerrou(this.Verrou, _ => throw new UnauthorizedAccessException(), _ => pauses++));
        Assert.Equal(NexusKeypad.Hook.Program.RefusVerrou - 1, pauses);
        Assert.Equal(this.Verrou, ex.Data[JournalHook.CleChemin]);
    }

    [Fact]
    public void Un_verrou_pris_est_attendu_et_un_verrou_mort_est_repris()
    {
        File.WriteAllText(this.Verrou, "");
        var pauses = 0;
        Assert.True(NexusKeypad.Hook.Program.PrendreVerrou(this.Verrou, pause: _ =>
        {
            if (++pauses == 3) { File.Delete(this.Verrou); } // released by its owner
        }));
        Assert.Equal(3, pauses);

        File.SetLastWriteTimeUtc(this.Verrou, DateTime.UtcNow.AddMinutes(-1)); // left by a dead call
        Assert.True(NexusKeypad.Hook.Program.PrendreVerrou(this.Verrou, pause: _ => { }));
    }

    // The real race, on real files: before the fix, about 4 % of the creations were refused and the call was lost.
    [Fact]
    public async Task Des_appels_simultanes_ne_se_perdent_plus()
    {
        var (dedans, ensemble, pris) = (0, 0, 0);
        await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Factory.StartNew(() =>
        {
            for (var i = 0; i < 200; i++)
            {
                Assert.True(NexusKeypad.Hook.Program.PrendreVerrou(this.Verrou, pause: _ => Thread.Yield()));
                if (Interlocked.Increment(ref dedans) != 1) { Interlocked.Increment(ref ensemble); }
                Interlocked.Increment(ref pris);
                Interlocked.Decrement(ref dedans);
                File.Delete(this.Verrou);
            }
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default)));
        Assert.Equal((800, 0), (pris, ensemble));
    }
}
