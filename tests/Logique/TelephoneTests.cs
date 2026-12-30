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

    [Fact]
    public void Le_tour_de_3_s_ne_sonde_plus_quand_le_telephone_previent()
    {
        // While inotifyd listens, the phone announces each new image itself: the 3-second round ran "adb devices" and
        // "ls" on top of it, about 57,000 processes a day. It is now a 30-second safety net, and the 3-second round
        // again as soon as the link is lost.
        Assert.True(Telephone.FiletDu(ecoute: false, TimeSpan.FromSeconds(3)), "No listener: every round probes.");
        Assert.False(Telephone.FiletDu(ecoute: true, TimeSpan.FromSeconds(3)), "Listening: the round is skipped.");
        Assert.False(Telephone.FiletDu(ecoute: true, TimeSpan.FromSeconds(29)));
        Assert.True(Telephone.FiletDu(ecoute: true, TimeSpan.FromSeconds(30)), "Listening: one probe every 30 seconds.");
    }

    [Fact]
    public void La_photo_reste_pendant_une_coupure_courte_du_telephone()
    {
        // The phone's Wi-Fi drops for a few seconds several times a day: the key fell back to the clock, then took the same
        // photo again (152 times in 36 days), and a press in between opened the notification center.
        Assert.False(Telephone.Perdu(TimeSpan.FromSeconds(3)), "A short drop keeps the photo.");
        Assert.False(Telephone.Perdu(TimeSpan.FromMinutes(9)));
        Assert.True(Telephone.Perdu(TimeSpan.FromMinutes(10)), "The phone is gone: the key shows the time.");
        Assert.True(Telephone.Perdu(DateTime.UtcNow - DateTime.MinValue), "Never seen: the clock at once.");
    }

    [Fact]
    public void Un_adb_deplace_par_une_mise_a_jour_est_retrouve()
    {
        // 30/12/2026: scrcpy 5.0.1 became 5.1 while the pad ran. The adb.exe it had kept was gone with the old folder, every
        // call failed in silence, and no photo came until Logi's service was restarted.
        var dossier = Dossier();
        var (adb, photo) = ("scrcpy-5.0.1", 1);
        try
        {
            using var telephone = new Telephone
            {
                WifiNote = Path.Combine(dossier, "wifi.json"),
                Cache = Path.Combine(dossier, "photos"),
                Trouver = () => adb,
                Suivi = new(null),
                Maintenant = () => DateTime.UtcNow,
                Lancer = (exe, arguments, _) =>
                {
                    if (exe != adb)
                    {
                        return (-1, ""); // the file is no longer there
                    }

                    if (arguments.Contains(" pull ", StringComparison.Ordinal))
                    {
                        File.WriteAllText(arguments.Split('"')[3], $"image {photo}");
                    }

                    return (0, arguments == "devices" ? "List of devices attached\nUSB\tdevice\n"
                        : arguments.Contains("ls -t", StringComparison.Ordinal) ? $"USB\n1766000000 1000 /sdcard/DCIM/Camera/{photo}.jpg\n" : "");
                },
            };
            telephone.Rafraichir();
            Assert.Equal("image 1", File.ReadAllText(telephone.Derniere!.Fichier));
            (adb, photo) = ("scrcpy-5.1", 2);
            telephone.Rafraichir();
            Assert.Equal("image 2", File.ReadAllText(telephone.Derniere!.Fichier));
        }
        finally
        {
            Directory.Delete(dossier, recursive: true);
        }
    }

    [Fact]
    public void Une_image_modifiee_sous_le_meme_nom_est_rapatriee_de_nouveau()
    {
        // A screenshot cropped or masked on the phone, then saved over the original: the key kept showing and pasting the
        // version before the change, since only the path was compared.
        const String Chemin = "/sdcard/DCIM/Screenshots/Capture d'essai.jpg";
        var dossier = Dossier();
        var note = Path.Combine(dossier, "wifi.json"); // none yet: the first device
        var (version, rapatriements) = ("1766000000 1000", 0);
        try
        {
            using var telephone = new Telephone
            {
                WifiNote = note,
                Cache = Path.Combine(dossier, "photos"),
                Trouver = () => "adb",
                Suivi = new(null),
                Lancer = (_, arguments, _) =>
                {
                    if (arguments.Contains(" pull ", StringComparison.Ordinal))
                    {
                        File.WriteAllText(arguments.Split('"')[3], $"image {++rapatriements}");
                    }

                    return (0, arguments == "devices" ? "List of devices attached\nUSB\tdevice\n"
                        : arguments.Contains("ls -t", StringComparison.Ordinal) ? $"USB\r\n{version} {Chemin}\r\n" : "");
                },
            };
            telephone.Rafraichir();
            telephone.Rafraichir();
            var avant = telephone.Derniere!.Fichier;
            Assert.Equal(1, rapatriements);
            version = "1766000060 900";
            telephone.Rafraichir();
            Assert.Equal("image 2", File.ReadAllText(telephone.Derniere!.Fichier));
            Assert.Equal(".jpg", Path.GetExtension(telephone.Derniere.Fichier));
            Assert.Equal("image 1", File.ReadAllText(avant)); // perhaps still in the clipboard

            // Same second, same size: only the last change differs (a mask drawn at once, or a tool that keeps the date).
            version = "1766000060 900 2025-12-17 20:14:20.100000000 +0100";
            telephone.Rafraichir();
            version = "1766000060 900 2025-12-17 20:14:20.200000000 +0100";
            telephone.Rafraichir();
            Assert.Equal("image 4", File.ReadAllText(telephone.Derniere!.Fichier));
        }
        finally
        {
            Directory.Delete(dossier, recursive: true);
        }
    }

    [Fact]
    public void La_photo_d_un_telephone_ne_passe_pas_pour_celle_d_un_autre()
    {
        // Another phone chosen in NexusAndroid: the previous one's photo stayed on the key and pasted, 10 minutes if the new
        // phone was away, for ever if it had no photo; and two photos alike (path, second, size) shared one copy.
        const String Ligne = "1766000000 1000 2025-12-17 20:13:20.000000000 +0100 /sdcard/DCIM/Camera/20251217_201320";
        var dossier = Dossier();
        var note = Path.Combine(dossier, "wifi.json");
        void Noter(String serie, String adresse = "") => File.WriteAllText(note, $$"""{"serialno":"{{serie}}","address":"{{adresse}}"}""");
        Noter("A");
        var (appareils, photo, rapatries) = ("A\tdevice\n", Ligne + ".jpg\n", new List<String>());
        String? repond = null; // the phone that answers, when it is not the one adb names
        Action pendantLeRapatriement = () => { };
        var maintenant = DateTime.UtcNow;
        try
        {
            using var telephone = new Telephone
            {
                WifiNote = note,
                Cache = Path.Combine(dossier, "photos"),
                Trouver = () => "adb",
                Maintenant = () => maintenant,
                Suivi = new(null),
                Lancer = (_, arguments, _) =>
                {
                    if (arguments.Contains(" pull ", StringComparison.Ordinal))
                    {
                        rapatries.Add(arguments.Split(' ')[1]);
                        File.WriteAllText(arguments.Split('"')[3], "image de " + rapatries[^1]);
                        pendantLeRapatriement();
                    }

                    return (0, arguments == "devices" ? "List of devices attached\n" + appareils : arguments.Contains("ls -t", StringComparison.Ordinal) ? (repond ?? arguments.Split(' ')[1]) + "\n" + photo : "");
                },
            };
            telephone.Rafraichir();
            Assert.NotNull(telephone.Derniere);
            Noter("A", "10.0.0.42:43333");
            appareils = "";
            telephone.Rafraichir();
            Assert.NotNull(telephone.Derniere); // same phone, new port, short drop
            telephone._ecoute = true;
            Assert.False(telephone.FiletDu());
            Noter("B");
            Assert.True(telephone.FiletDu(), "A changed note is read at once, not after the 30-second safety net.");
            telephone._ecoute = false;
            telephone.Rafraichir();
            Assert.Null(telephone.Derniere); // B away

            (appareils, photo, maintenant) = ("B\tdevice\n", "", maintenant.AddSeconds(15));
            Assert.Equal("B", telephone.Connecter("adb"));
            telephone.Rafraichir();
            Assert.Null(telephone.Derniere); // B without a photo

            photo = Ligne + ".jpg\n";
            telephone.Rafraichir();
            Assert.Equal("image de B", File.ReadAllText(telephone.Derniere!.Fichier));

            // Same name and dates, another extension: their reduced copies, named without it, must differ too.
            var jpg = Path.GetFileNameWithoutExtension(telephone.Derniere.Fichier);
            photo = Ligne + ".png\n";
            telephone.Rafraichir();
            Assert.NotEqual(jpg, Path.GetFileNameWithoutExtension(telephone.Derniere!.Fichier));

            // A pull from B that ends once A is chosen again.
            photo = Ligne + "_2.jpg\n";
            pendantLeRapatriement = () => Noter("A");
            telephone.Rafraichir();
            Assert.Null(telephone.Derniere);

            // Chosen again once B's photo is on the key: it no longer pastes, even before the next round.
            pendantLeRapatriement = () => { };
            Noter("B");
            telephone.Rafraichir();
            var deB = telephone.Derniere!;
            Assert.True(telephone.Collable(deB));
            Noter("A");
            Assert.False(telephone.Collable(deB));

            // A note being written, emptied or removed keeps the last choice and lets no other device in.
            Noter("B");
            telephone.Rafraichir();
            (appareils, photo) = ("C\tdevice\n", Ligne + "_3.jpg\n");
            foreach (var abimee in new[] { "", "{\"serialno\":\"", "{}", "[]", null })
            {
                if (abimee is null) { File.Delete(note); } else { File.WriteAllText(note, abimee); }
                maintenant = maintenant.AddMinutes(3);
                Assert.Null(telephone.Connecter("adb"));
                telephone.Rafraichir();
                Assert.Equal(deB.Fichier, telephone.Derniere?.Fichier);
                Assert.True(telephone.Collable(deB));
            }

            // Another phone answers at the address noted for B: its photo is not B's.
            Noter("B", "10.0.0.42:43333");
            (appareils, repond) = ("10.0.0.42:43333\tdevice\n", "C");
            telephone.Rafraichir();
            Assert.Equal(deB.Fichier, telephone.Derniere?.Fichier);
            Assert.DoesNotContain("C", rapatries);
            Assert.DoesNotContain("10.0.0.42:43333", rapatries);

            // A chosen again, and linked by the watcher first: the round, which sees no change left, would wait 30 seconds.
            Noter("A");
            (appareils, repond) = ("A\tdevice\n", null);
            Assert.Equal("A", telephone.Connecter("adb"));
            var adb = Path.Combine(dossier, "adb.cmd");
            File.WriteAllText(adb, "@exit");
            telephone.Ecouter(adb, "A", "A", ["/x"], telephone.Rafraichir);
            Assert.Equal("image de A", File.ReadAllText(telephone.Derniere!.Fichier));
        }
        finally
        {
            Directory.Delete(dossier, recursive: true);
        }
    }

    [Fact]
    public void Une_note_illisible_des_le_demarrage_n_autorise_aucun_telephone()
    {
        var dossier = Dossier();
        try
        {
            var note = Poser(dossier, "wifi.json", DateTime.UtcNow);
            using var telephone = new Telephone
            {
                WifiNote = note,
                Suivi = new(null),
                Lancer = (_, _, _) => (0, "List of devices attached\nB\tdevice\n"),
            };
            Assert.Null(telephone.Connecter("adb"));
            File.Delete(note);
            Assert.Equal("B", telephone.Connecter("adb"));
        }
        finally
        {
            Directory.Delete(dossier, recursive: true);
        }
    }

    [Fact]
    public void Un_veilleur_lance_sur_l_ancien_telephone_s_arrete_aussitot()
    {
        // B chosen while the watcher checked A's folders: nothing was there to stop yet, and it then listened to A for as long
        // as A stayed linked. The made-up adb stays open, silent.
        var dossier = Dossier();
        var note = Path.Combine(dossier, "wifi.json");
        File.WriteAllText(note, """{"serialno":"B"}""");
        var adb = Path.Combine(dossier, "adb.cmd");
        File.WriteAllText(adb, "@ping -n 30 127.0.0.1 >nul");
        var telephone = new Telephone { WifiNote = note, Suivi = new(null) };
        try
        {
            var veille = new Thread(() => telephone.Ecouter(adb, "A", "A", ["/x"], () => { })) { IsBackground = true };
            veille.Start();
            Assert.True(veille.Join(TimeSpan.FromSeconds(10)));
        }
        finally
        {
            telephone.Dispose();
            Directory.Delete(dossier, recursive: true);
        }
    }

    [Theory]
    [InlineData("20261023_163347.jpg", true)]
    [InlineData("DSC_0001.JPG", true)]
    [InlineData("Screenshot_20261227_192223_App.png", true)]
    [InlineData("thumbnail_Screenshot_20261227_192223_App.jpg", false)] // written just before the real screenshot
    [InlineData(".pending-20261023_163347.jpg", false)]
    [InlineData("20261023_163347.mp4", false)]
    public void Seule_une_image_finie_est_une_photo(String nom, Boolean attendu) => Assert.Equal(attendu, Telephone.EstPhoto(nom));

    [Fact]
    public void La_derniere_photo_se_cherche_partout_ou_la_veille_ecoute()
    {
        // The watcher woke the key for .jpg files of Pictures/Screenshots that the search left out.
        foreach (var dossier in new[] { "DCIM/Camera", "DCIM/Screenshots", "Pictures/Screenshots" })
        {
            Assert.All(["[jJ][pP][gG]", "[jJ][pP][eE][gG]", "[pP][nN][gG]"],
                extension => Assert.Contains($" /sdcard/{dossier}/*.{extension} ", Telephone.CommandeDerniere, StringComparison.Ordinal));
        }

        Assert.Contains("stat -c '%Y %s %z %n'", Telephone.CommandeDerniere, StringComparison.Ordinal); // %z: last change, to the nanosecond
        Assert.Contains("| grep -v /thumbnail_ | head -1", Telephone.CommandeDerniere, StringComparison.Ordinal);
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern UInt32 GetConsoleOutputCP();

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern Boolean SetConsoleOutputCP(UInt32 page);

    [Fact]
    public void Un_nom_accentue_du_telephone_est_lu_tel_quel()
    {
        // adb writes UTF-8, whatever the Windows language; without a console (the Logi service), .NET read it with the ANSI
        // code page. A screenshot named after an app with an accent became "TÃ©lÃ©phone": its pull failed at every round and
        // the key kept the photo before it.
        var fichier = Path.Combine(Path.GetTempPath(), $"nexuskeypad-adb-{Guid.NewGuid():N}.txt");
        const String Chemin = "/sdcard/DCIM/Screenshots/Screenshot_20261221_105129_Téléphone_設定.jpg";
        File.WriteAllText(fichier, Chemin + "\n");
        var page = GetConsoleOutputCP(); // 0 without a console, as in the Logi service
        SetConsoleOutputCP(1252);
        try
        {
            var (code, sortie) = Telephone.Executer(Path.Combine(Environment.SystemDirectory, "cmd.exe"), $"/d /c type \"{fichier}\"", 10000);
            Assert.Equal(0, code);
            Assert.Equal(Chemin, sortie.Trim());
        }
        finally
        {
            SetConsoleOutputCP(page);
            File.Delete(fichier);
        }
    }

    [Fact]
    public void Les_etats_des_hooks_de_plus_de_7_jours_sont_retires()
    {
        // Nothing removed the per-session state files of the hooks: 772 files in five weeks on the author's PC.
        var racine = Dossier();
        try
        {
            var maintenant = DateTime.UtcNow;
            var (vieux, recent) = (maintenant.AddDays(-8), maintenant.AddDays(-6));
            foreach (var nom in new[] { "claude", "codex", "antigravity", Path.Combine("diagnostics", "claude"), Path.Combine("diagnostics", "codex"), Path.Combine("diagnostics", "antigravity"), "logs", "photos" })
            {
                Directory.CreateDirectory(Path.Combine(racine, nom));
            }

            var partis = new[]
            {
                Poser(racine, @"claude\a.json", vieux), Poser(racine, @"claude\a.123.tmp", vieux), Poser(racine, @"antigravity\b.json", vieux),
                Poser(racine, @"codex\c.json", vieux), Poser(racine, @"codex\c.lock", vieux), Poser(racine, @"codex\orphelin.lock", vieux),
                Poser(racine, @"diagnostics\codex\c.json", vieux),
                Poser(racine, @"diagnostics\claude\a.json", vieux), Poser(racine, @"diagnostics\antigravity\b.json", vieux),
            };
            var restes = new[]
            {
                Poser(racine, @"claude\d.json", recent), Poser(racine, @"codex\e.json", recent), Poser(racine, @"codex\e.lock", vieux),
                Poser(racine, @"photos\vieille.jpg", vieux), Poser(racine, "quota-claude.json", vieux), Poser(racine, @"claude\note.txt", vieux),
                Poser(racine, @"logs\hook.log", vieux), // the hook's failure log rotates by size, never purged by age
            };
            Assert.Equal(partis.Length, Observateur.PurgerEtats(racine, maintenant));
            Assert.DoesNotContain(partis, File.Exists);
            Assert.All(restes, f => Assert.True(File.Exists(f), f));
        }
        finally
        {
            Directory.Delete(racine, recursive: true);
        }
    }

    [Theory]
    [InlineData(0, "Mon titre privé", "lue")]
    [InlineData(0, null, "?")]
    [InlineData(1, "0196f2c4-aaaa", "0196f2c4-aaaa")]
    public void Le_titre_d_une_conversation_Claude_n_est_pas_ecrit_au_journal(Int32 agent, String? affichee, String attendu) =>
        Assert.Equal(attendu, Moteur.AfficheeAuJournal(agent, affichee));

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
