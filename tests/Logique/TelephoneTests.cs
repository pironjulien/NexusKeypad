using Loupedeck.TrinitePlugin;

namespace NexusKeypad.Tests;

// Finding the phone again over wireless debugging. When the phone's Wi-Fi drops, Android restarts wireless debugging on a
// new port and announces it over mDNS. On 2026-11-15 the pad waited out its 2-minute pause after a failed try, missed
// the port announced at 12:20:10 and showed the photo 77 s after it was taken.
public sealed class TelephoneTests
{
    private const String Serie = "ZX1TEST0001";

    private const String Mdns = """
        List of discovered mdns services
        adb-ZX1TEST0001-abc123	_adb-tls-connect._tcp	10.0.0.42:43333
        adb-ZX1TEST0001-abc123	_adb-tls-pairing._tcp	10.0.0.42:44444
        adb-9999000011112	_adb._tcp	10.0.0.77:5555
        """;

    [Fact]
    public void Annonces_du_seul_telephone_note_pour_la_connexion() =>
        Assert.Equal(["10.0.0.42:43333"], Telephone.Annonces(Mdns, Serie));

    [Fact]
    public void Hors_attente_l_adresse_notee_puis_les_annonces() =>
        Assert.Equal(["10.0.0.42:41111", "10.0.0.42:43333"],
            Telephone.AEssayer("10.0.0.42:41111", ["10.0.0.42:43333", "10.0.0.42:41111"], new HashSet<String>(), enAttente: false));

    [Fact]
    public void En_attente_un_port_nouvellement_annonce_est_essaye_tout_de_suite()
    {
        var echouees = new HashSet<String> { "10.0.0.42:41111", "10.0.0.42:42222" };
        Assert.Equal(["10.0.0.42:43333"], Telephone.AEssayer("10.0.0.42:41111", ["10.0.0.42:43333"], echouees, enAttente: true));
    }

    [Fact]
    public void En_attente_ni_l_adresse_notee_ni_un_port_deja_essaye_en_vain()
    {
        var echouees = new HashSet<String> { "10.0.0.42:42222" };
        Assert.Empty(Telephone.AEssayer("10.0.0.42:41111", ["10.0.0.42:42222"], echouees, enAttente: true));
        Assert.Empty(Telephone.AEssayer("10.0.0.42:41111", [], echouees, enAttente: true));
    }

    private static String Dossier() => Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "nexuskeypad-cache-" + Guid.NewGuid().ToString("N"))).FullName;

    private static String Poser(String dossier, String nom, DateTime ecrit)
    {
        var fichier = Path.Combine(dossier, nom);
        File.WriteAllText(fichier, "x");
        File.SetLastWriteTimeUtc(fichier, ecrit);
        return fichier;
    }

    [Fact]
    public void Un_rapatriement_abandonne_ne_reste_pas_dans_le_cache()
    {
        // The Logi service is restarted each time the screen turns off: an "adb pull" cut there left its .part forever
        // (5.5 MB found on 2026-11-30), since the pruning skipped every .part.
        var dossier = Dossier();
        try
        {
            var maintenant = DateTime.UtcNow;
            var orphelin = Poser(dossier, "a.jpg.0123.part", maintenant.AddHours(-1));
            var enCours = Poser(dossier, "b.jpg.4567.part", maintenant.AddSeconds(-20));
            var photos = Enumerable.Range(0, 7).Select(i => Poser(dossier, $"p{i}.jpg", maintenant.AddMinutes(-i))).ToArray();
            Telephone.Elaguer(dossier, [photos[6]], maintenant);
            Assert.False(File.Exists(orphelin), "An hour-old .part belongs to a stopped plugin: removed.");
            Assert.True(File.Exists(enCours), "A pull in progress is never touched.");
            Assert.Equal("p0.jpg p1.jpg p2.jpg p3.jpg p4.jpg p6.jpg",
                String.Join(' ', Directory.EnumerateFiles(dossier, "*.jpg").Select(f => Path.GetFileName(f)!).Order()));
        }
        finally
        {
            Directory.Delete(dossier, recursive: true);
        }
    }

    [Fact]
    public void Une_ancienne_capture_encore_ouverte_ne_fait_pas_echouer_la_capture()
    {
        // The sixth capture still open elsewhere (pasted, shown in a viewer): its refused deletion threw after the new
        // capture was written, and every press answered "copy failed" while the file stayed open.
        var dossier = Dossier();
        try
        {
            var noms = Enumerable.Range(1, 7).Select(i => Poser(dossier, $"ecran-2026113{i}.webp", DateTime.UtcNow)).ToArray();
            using (new FileStream(noms[0], FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Ecran.Elaguer(dossier);
            }

            Assert.True(File.Exists(noms[0]), "Still open: left for a later capture.");
            Assert.False(File.Exists(noms[1]), "The other old capture is removed.");
            Assert.Equal(5, noms[2..].Count(File.Exists));
        }
        finally
        {
            Directory.Delete(dossier, recursive: true);
        }
    }
}
