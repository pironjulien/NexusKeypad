using Loupedeck.TrinitePlugin;
using static NexusKeypad.Tests.Commun;

namespace NexusKeypad.Tests;

// States noted by the hooks, alerts, order of a key, overall state of an AI and Claude's conversations.
public sealed class EtatsTests
{
    internal static readonly DateTime Maintenant = DateTime.UtcNow;

    [Fact]
    public void Tete_de_Codex_ouvre_l_alerte_nee_apres_sa_derniere_ouverture()
    {
        // Codex never says which chat it shows: the last one the pad opened stands for it, and the user may have left it since.
        var ouverture = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
        Conversation Codex(String id, Etat etat, Int32 minutes) =>
            new(1, id, id, etat, ouverture.AddMinutes(minutes), ouverture.AddMinutes(minutes), false);
        var (a, b) = (Codex("a", Etat.Autorisation, 5), Codex("b", Etat.Repos, -5));
        Assert.Equal(a, Moteur.Choisir([a], true, 0, ouverture)); // only chat: the press did nothing but bring Codex forward
        Assert.Equal(a, Moteur.Choisir([a, b], true, 0, ouverture)); // the other chat was opened instead
        // Opened by the press, still waiting: taken as shown, the next press goes on to the following chat.
        Assert.Null(Moteur.Choisir([a], true, 0, a.Depuis.AddSeconds(10)));
        Assert.Equal(b, Moteur.Choisir([a, b], true, 0, a.Depuis.AddSeconds(10)));
        // Claude and Antigravity say what they show: an alert already on screen is not opened again.
        Assert.Null(Moteur.Choisir([a], true, 0, null));
        Assert.Equal(b, Moteur.Choisir([a, b], true, 0, null));
        // The alert is shown nowhere: opened, whether the app is in front or not.
        Assert.Equal(a, Moteur.Choisir([a, b], true, 1, ouverture));
        Assert.Equal(a, Moteur.Choisir([a, b], false, -1, null));
        Assert.Null(Moteur.Choisir([b], false, -1, null));
    }

    internal static Conversation C(Int32 a, Etat e, Boolean vu = false, Boolean relais = false) =>
        new(a, "id", "titre", e, Maintenant, Maintenant, vu, relais);

    internal static readonly Quota[] SansQuota = [null, null, null];

    internal static Instantane Instantane() =>
        new([[C(0, Etat.Travaille)], [], []], [1, 0, 0], SansQuota, [true, true, false], false, null, -1);

    [Theory]
    [InlineData("NexusRelay: message from a peer for you, claude.", true)]
    [InlineData("NexusRelay : message d'un pair pour toi, antigravity.", true)]
    [InlineData("Nexus Relay: message from a peer for you, codex.", true)]
    [InlineData("Relais du jour", false)]
    [InlineData("NexusRelay : sujet Codex bloqué par un gros journal", false)]
    [InlineData("NexusRelay", false)]
    [InlineData("Ma conversation", false)]
    public void Les_conversations_du_relais_sont_reconnues_sous_ses_deux_noms(String titre, Boolean attendu)
    {
        // NexusRelay 1.13.2 writes its name without a space; conversations opened before keep "Nexus Relay".
        Assert.Equal(attendu, Observateur.TitreDuRelais(titre));
    }

    [Theory]
    [InlineData(@"C:\Program Files\WindowsApps\AnthropicPBC.Claude_4.23118.0.0_x64__fnn82j28hfe8t\app\Claude.exe", true)]
    [InlineData(@"C:\Users\u\AppData\Local\AnthropicClaude\app-1.0.0\claude.exe", true)]
    [InlineData(@"C:\Users\u\AppData\Local\Claude-Data\anthropicpbc.claude_x\claude-code\2.1.317\a33aa5518497\claude.exe", false)]
    [InlineData(@"C:\Users\u\.local\bin\claude.exe", false)]
    [InlineData(null, false)]
    public void Seule_l_appli_de_bureau_rend_Claude_lance(String? executable, Boolean attendu)
    {
        // Boot on 06/11: NexusSystem's logon maintenance ran the Claude Code engine (claude.exe plugin update): the pad lit
        // Claude's head and quota, app not launched yet. Only the Electron app (resources\app.asar beside it) counts.
        var electron = new[] { @"\app\resources\app.asar", @"\app-1.0.0\resources\app.asar" };
        Assert.Equal(attendu, Observateur.AppliClaude(executable, f => electron.Any(e => f.EndsWith(e, StringComparison.OrdinalIgnoreCase))));
    }

    [Fact]
    public void Disponibilite_et_premiere_observation_de_Claude_sont_distinctes()
    {
        // Availability and first observation are two distinct proofs: no progress while Claude is idle.
        var preparationClaude = new DateTime(2026, 10, 28, 12, 0, 0, DateTimeKind.Utc);
        var connexionClaude = new Connexion(EtatConnexion.Pret, "configuration verified") { PrepareLe = preparationClaude };
        var sansEvenementClaude = ConnexionPad.AvecObservationClaude(connexionClaude, false);
        Vrai(sansEvenementClaude.Etat == EtatConnexion.Pret && sansEvenementClaude.PrepareLe == preparationClaude,
            "Claude au repos reste disponible sans progression d'une opération inexistante.");
        Vrai(sansEvenementClaude.PremierEvenementObserve == false && sansEvenementClaude.Detail.Contains("has not been observed"),
            "Le diagnostic conserve explicitement l'absence du premier callback réel.");
        var avecEvenementClaude = ConnexionPad.AvecObservationClaude(connexionClaude, true);
        Vrai(avecEvenementClaude.Etat == EtatConnexion.Pret && avecEvenementClaude.PremierEvenementObserve == true
            && avecEvenementClaude.PrepareLe == preparationClaude, "Une vraie observation est distinguée sans modifier la préparation.");
        Vrai(connexionClaude.PremierEvenementObserve is null, "Une configuration seule ne fabrique aucune observation.");
        var connexionClaudeAReparer = new Connexion(EtatConnexion.Reparer, "missing file");
        Vrai(ConnexionPad.AvecObservationClaude(connexionClaudeAReparer, true) == connexionClaudeAReparer,
            "Un callback ne transforme jamais une configuration à réparer en connexion prête.");
    }

    [Fact]
    public void Etats_notes_par_les_hooks_expirent()
    {
        // A question or a permission waits for the user (a night, a weekend); an end stays 12 h, work 2 h.
        Vrai(Observateur.Traduire("wait", Maintenant.AddHours(-13)) == Etat.Attend, "question de 13 h : attend toujours");
        Vrai(Observateur.Traduire("perm", Maintenant.AddHours(-60)) == Etat.Autorisation, "autorisation de deux jours et demi : attend toujours");
        Vrai(Observateur.Traduire("perm", Maintenant.AddDays(-4)) == Etat.Repos, "autorisation de 4 jours : oubliée");
        Vrai(Observateur.Traduire("wait", Maintenant.AddMinutes(-1)) == Etat.Attend, "wait récent → attend");
        Vrai(Observateur.Traduire("ask", Maintenant.AddMinutes(-1)) == Etat.Travaille, "ask → travaille (boîte de fin pas encore posée)");
        Vrai(Observateur.Traduire("run", Maintenant.AddMinutes(-30)) == Etat.Travaille, "run de 30 min → travaille (commande longue)");
        Vrai(Observateur.Traduire("run", Maintenant.AddHours(-3)) == Etat.Repos, "run de 3 h → repos");
        Vrai(Observateur.Traduire("done", Maintenant.AddHours(-1)) == Etat.Fini, "done d'1 h → fini");
        Vrai(Observateur.Traduire("done", Maintenant.AddHours(-13)) == Etat.Repos, "done de 13 h → repos");
    }

    [Fact]
    public void En_fond_seulement_apres_la_fin_du_tour()
    {
        // A turn in progress stays "working", even on a long command (Julien, 11/11); only Claude's Stop with
        // background tasks or agents is "in the background".
        Vrai(Observateur.Traduire("run", Maintenant.AddSeconds(-40)) == Etat.Travaille, "commande de 40 s pendant le tour → travaille");
        Vrai(Observateur.Traduire("run", Maintenant.AddMinutes(-30)) == Etat.Travaille, "commande de 30 min pendant le tour → travaille");
        Vrai(Observateur.Traduire("run", Maintenant.AddHours(-3)) == Etat.Repos, "outil de 3 h → repos");
        var outil = Maintenant.AddMinutes(-1);
        Vrai(Observateur.Traduire("run", outil, outil.AddSeconds(5)) == Etat.Repos, "tour arrêté (Échap) pendant l'outil → repos");
        // Claude's Stop with background tasks or agents: it resumes by itself at their end.
        Vrai(Observateur.Traduire("bg", Maintenant.AddMinutes(-10), Maintenant.AddMinutes(-9)) == Etat.EnFond, "Stop avec tâches en fond → en fond, même après le bord de fin de tour");
        Vrai(Observateur.Traduire("bg", Maintenant.AddHours(-3)) == Etat.Repos, "en fond depuis 3 h → repos");
        Vrai(Observateur.Rang(C(0, Etat.Travaille)) > Observateur.Rang(C(0, Etat.EnFond)), "une conversation qui travaille passe avant une autre en fond");
        Vrai(Observateur.Rang(C(0, Etat.EnFond)) > Observateur.Rang(C(0, Etat.Travaille, relais: true)), "en fond pour l'utilisateur avant le travail du relais");
        Vrai(Observateur.Rang(C(0, Etat.Fini)) > Observateur.Rang(C(0, Etat.Travaille)), "une fin à voir reste avant le travail");
    }

    [Theory]
    [InlineData("run", Etat.Travaille)]
    [InlineData("ask", Etat.Travaille)]
    [InlineData("bg", Etat.EnFond)]
    public void Un_travail_d_avant_le_lancement_de_l_appli_est_fini(String note, Etat vivant)
    {
        // The app was cut off in the middle of its work, then reopened: no hook ever ended it, and the key showed it for 2 h.
        var quand = Maintenant.AddMinutes(-10);
        Assert.Equal(Etat.Repos, Observateur.Traduire(note, quand, debutAppli: quand.AddMinutes(1)));
        Assert.Equal(Etat.Repos, Observateur.Traduire(note, quand, debutAppli: DateTime.MaxValue)); // app closed
        Assert.Equal(vivant, Observateur.Traduire(note, quand, debutAppli: quand.AddMinutes(-1)));
        Assert.Equal(vivant, Observateur.Traduire(note, quand, debutAppli: null)); // start time unreadable: the 2 h stay
        Assert.Equal(Etat.Repos, Observateur.Traduire(note, Maintenant.AddHours(-3), debutAppli: Maintenant.AddHours(-4)));
    }

    [Theory]
    [InlineData("wait", Etat.Attend)]
    [InlineData("perm", Etat.Autorisation)]
    [InlineData("done", Etat.Fini)]
    [InlineData("error", Etat.Erreur)]
    [InlineData("limit", Etat.Limite)]
    public void Le_lancement_de_l_appli_n_eteint_que_le_travail(String note, Etat attendu) =>
        Assert.Equal(attendu, Observateur.Traduire(note, Maintenant.AddMinutes(-10), debutAppli: Maintenant));

    [Fact]
    public void Heure_de_lancement_d_une_appli()
    {
        using var moi = System.Diagnostics.Process.GetCurrentProcess();
        Assert.Equal(moi.StartTime.ToUniversalTime(), Observateur.Demarrage(moi));
        Assert.Null(Observateur.Demarrage(null));
        Assert.Null(Observateur.Demarrage(new System.Diagnostics.Process())); // unreadable
    }

    [Fact]
    public void Vue_notee_par_Antigravity_lue_sans_son_port()
    {
        // annotations/<id>.pbtxt written by Antigravity when the user opens a conversation.
        var vue = Observateur.DerniereVueAgy("last_user_view_time:{seconds:1793867358 nanos:753000000}\n");
        Vrai(vue == DateTimeOffset.FromUnixTimeMilliseconds(1793867358753).UtcDateTime, "vue lue à la milliseconde");
        Vrai(Observateur.DerniereVueAgy("last_user_view_time: { seconds: 1793867358 }") == DateTimeOffset.FromUnixTimeSeconds(1793867358).UtcDateTime, "vue sans nanos");
        Vrai(Observateur.DerniereVueAgy("autre:{}") == DateTime.MinValue, "pas de vue → jamais vue");
        Vrai(Observateur.DerniereVueAgy(null) == DateTime.MinValue, "fichier vide → jamais vue");
    }

    [Fact]
    public void Note_d_Antigravity_titre_archive_et_vue()
    {
        var n = Observateur.LireNoteAgy("title:\"Caméra Logitech\"  archived:true  archival_status_timestamp:{seconds:1  nanos:2}  last_user_view_time:{seconds:1793622294  nanos:573000000}");
        Vrai(n.Titre == "Caméra Logitech" && n.Archivee && n.Vue == DateTimeOffset.FromUnixTimeMilliseconds(1793622294573).UtcDateTime, "titre UTF-8, archivée, vue");
        Vrai(Observateur.LireNoteAgy("last_user_view_time:{seconds:1}").Titre is null && !Observateur.LireNoteAgy("last_user_view_time:{seconds:1}").Archivee, "sans titre ni archive");
        Vrai(Observateur.TextePbtxt("Cam\\303\\251ra \\\"x\\\"") == "Caméra \"x\"", "octal et guillemets échappés");
        Vrai(!Observateur.LireNoteAgy("unarchived:true").Archivee, "un autre champ n'archive pas");
    }

    [Fact]
    public void Conversation_Antigravity_supprimee_ecartee_sans_port()
    {
        var racine = Directory.CreateTempSubdirectory("nexus-agy-presente").FullName;
        try
        {
            var conversations = Path.Combine(racine, "conversations");
            var annotations = Path.Combine(racine, "annotations");
            Vrai(Observateur.ConversationAntigravityPresente("id", conversations, annotations), "sans dossiers Antigravity : état conservé");
            Directory.CreateDirectory(conversations);
            Directory.CreateDirectory(annotations);
            Vrai(!Observateur.ConversationAntigravityPresente("supprimee", conversations, annotations), "conversation supprimée sans .db, .pb ni .pbtxt écartée");
            File.WriteAllText(Path.Combine(conversations, "avec-db.db"), "");
            Vrai(Observateur.ConversationAntigravityPresente("avec-db", conversations, annotations), "conversation avec .db gardée");
            File.WriteAllText(Path.Combine(conversations, "avec-pb.pb"), "");
            Vrai(Observateur.ConversationAntigravityPresente("avec-pb", conversations, annotations), "conversation avec .pb gardée");
            File.WriteAllText(Path.Combine(annotations, "avec-note.pbtxt"), "");
            Vrai(Observateur.ConversationAntigravityPresente("avec-note", conversations, annotations), "conversation avec .pbtxt gardée");
        }
        finally
        {
            Directory.Delete(racine, true);
        }
    }

    [Fact]
    public void Conversations_d_Antigravity_publiees_par_le_sidecar()
    {
        var maintenant = new DateTime(2026, 12, 14, 17, 0, 0, DateTimeKind.Utc);
        var json = """
            {"at":"2026-12-14T16:59:58Z","conversations":[
              {"id":"682e8271-45ad-4769-87ce-9793e361e7b5","title":"G2A Refund","runState":"RUN_STATE_IDLE","updateTime":"2026-12-14T16:15:53.8Z"},
              {"id":"","title":"sans id"},
              {"id":"e3be5c90-6efa-4b40-964c-756ab896036e","title":"","runState":"RUN_STATE_RUNNING"}]}
            """;
        var lignes = Observateur.LignesAgy(json, maintenant);
        Vrai(lignes is { Count: 2 } && lignes[0].Titre == "G2A Refund" && lignes[0].Activite == new DateTime(2026, 12, 14, 16, 15, 53, 800, DateTimeKind.Utc)
            && lignes[1].Titre == "Antigravity" && lignes[1].Activite == DateTime.MinValue && !lignes[0].Selection,
            "lignes lues, ligne sans identifiant écartée, titre vide remplacé");
        Vrai(Observateur.LignesAgy(json, maintenant.AddSeconds(30)) is null, "publication de plus de 20 s : sidecar arrêté, les hooks seuls font foi");
        Vrai(Observateur.LignesAgy("{}", maintenant) is null && Observateur.LignesAgy(null, maintenant) is null && Observateur.LignesAgy("x", maintenant) is null,
            "publication absente ou illisible : rien");
    }

    [Fact]
    public void Resume_de_fin_de_tour_de_Claude()
    {
        var fiche = "\"x\":1,\"postTurnSummary\":{\"status_category\":\"blocked\",\"status_detail\":\"d\",\"needs_action\":\"Choisir\",\"summarizes_uuid\":\"d8425fa8-1f9b-4e82\"},\"y\":2";
        Vrai(Observateur.ResumeClaude(fiche) == ("blocked", "d8425fa8-1f9b-4e82"), "catégorie et uuid lus");
        Vrai(Observateur.ResumeClaude("\"postTurnSummary\":null") is null, "pas de résumé");
        Vrai(Observateur.ResumeClaude("") is null, "fiche vide");
    }

    [Fact]
    public void Dictee_de_Codex_par_simple_appui()
    {
        var tienne = System.Text.Json.Nodes.JsonNode.Parse("""[{"command":"globalDictationHold","key":"Insert"}]""")!.AsArray();
        var pose = Connecteurs.ToucheDicteeCodex(tienne, actif: true)!;
        Vrai(pose.Count == 2 && pose[1]!["key"]!.GetValue<String>() == "F13" && pose[0]!["key"]!.GetValue<String>() == "Insert", "F13 ajoutée, Insert gardé");
        Vrai(Connecteurs.ToucheDicteeCodex(pose, actif: true) is null, "déjà posée : rien ne change");
        var retire = Connecteurs.ToucheDicteeCodex(pose, actif: false)!;
        Vrai(retire.Count == 1 && retire[0]!["command"]!.GetValue<String>() == "globalDictationHold", "retrait : seule notre F13 part");
        var sienne = System.Text.Json.Nodes.JsonNode.Parse("""[{"command":"globalDictationSingleTap","key":"Ctrl+M"}]""")!.AsArray();
        Vrai(Connecteurs.ToucheDicteeCodex(sienne, actif: true) is null && Connecteurs.ToucheDicteeCodex(sienne, actif: false) is null, "la touche de l'utilisateur n'est jamais touchée");
        Vrai(Gestes.Accelerateur("F13")!.SequenceEqual(new Byte[] { 0x7C }), "F13");
        Vrai(Gestes.Accelerateur("Ctrl+Shift+K")!.SequenceEqual(new Byte[] { 0x11, 0x10, 0x4B }), "combinaison");
        Vrai(Gestes.Accelerateur("Insert")!.SequenceEqual(new Byte[] { 0x2D }), "Insert");
        Vrai(Gestes.Accelerateur("Hyper+K") is null && Gestes.Accelerateur("Ctrl+Fn") is null, "inconnu : bouton micro");
    }

    [Fact]
    public void Non_lus_de_Codex()
    {
        var json = """{"electron-thread-read-state-v1":{"version":1,"unreadByIdentity":{"a":{"local:x":[],"durable:y":["t1","t2"]},"b":{"local:x":["t3"]}}}}""";
        var ids = Observateur.NonLusCodex(json);
        Vrai(ids is not null && ids.SetEquals(["t1", "t2", "t3"]), "toutes identités et hôtes réunis");
        Vrai(Observateur.NonLusCodex("{}") is null, "format absent : rien de déduit");
        // Une forme nouvelle, à n'importe quel niveau, n'est pas « tout est lu » : les alertes restent.
        foreach (var niveau in new[] { "[\"t1\"]", "{\"a\":[\"t1\"]}", "{\"a\":{\"local:x\":{\"t1\":true}}}", "{\"a\":{\"local:x\":[{\"id\":\"t1\"}]}}" })
        {
            Vrai(Observateur.NonLusCodex("{\"electron-thread-read-state-v1\":{\"version\":2,\"unreadByIdentity\":" + niveau + "}}") is null, "forme inconnue : rien de déduit, " + niveau);
        }

        Vrai(Observateur.NonLusCodex("{\"electron-thread-read-state-v1\":{\"version\":1,\"unreadByIdentity\":{}}}")!.Count == 0, "vraiment vide : tout est lu");
    }

    [Fact]
    public void Non_lus_de_Codex_compares_d_un_demarrage_a_l_autre()
    {
        var dossier = Directory.CreateTempSubdirectory("nexuskeypad-garde-").FullName;
        try
        {
            Vrai(Observateur.ChargerNonLus(dossier) is null, "jamais gardés");
            Vrai(Observateur.EcartNonLus(null, new HashSet<String> { "a" }) is { Lues.Length: 0, Remises.Length: 0 }, "premier relevé sans mémoire : rien n'est rallumé");
            Observateur.GarderNonLus(dossier, new HashSet<String> { "lue-depuis", "toujours" });
            var (lues, remises) = Observateur.EcartNonLus(Observateur.ChargerNonLus(dossier), new HashSet<String> { "toujours", "remise" });
            Vrai(lues.SequenceEqual(["lue-depuis"]) && remises.SequenceEqual(["remise"]), "lue ou remise en non lue pendant l'arrêt du plugin");
            File.WriteAllText(Path.Combine(dossier, "non-lus-codex.json"), "{");
            Vrai(Observateur.ChargerNonLus(dossier) is null, "illisible : comme un premier démarrage");
        }
        finally
        {
            Directory.Delete(dossier, recursive: true);
        }
    }

    [Fact]
    public void Un_second_micro_ne_part_jamais_quand_celui_de_Codex_est_peut_etre_ouvert()
    {
        var minute = TimeSpan.FromMinutes(1);
        Vrai(Gestes.ArretDicteeCodex(lancee: true, ouvert: true, minute, touche: true) == true, "sa touche l'arrête");
        Vrai(Gestes.ArretDicteeCodex(lancee: true, ouvert: true, minute, touche: false) is null, "touche disparue : inconnu, rien d'autre n'est lancé");
        Vrai(Gestes.ArretDicteeCodex(lancee: false, ouvert: true, minute, touche: false) == false, "aucune dictée");
        Vrai(Gestes.ArretDicteeCodex(lancee: true, ouvert: false, minute, touche: true) == false, "Codex fermé : sa dictée aussi");
        Vrai(Gestes.ArretDicteeCodex(lancee: true, ouvert: true, TimeSpan.FromMinutes(31), touche: false) == false, "jamais bloqué pour toujours");
        Vrai(Gestes.ArretDicteeCodex(lancee: true, ouvert: true, TimeSpan.FromMinutes(31), touche: true) == true, "une longue dictée s'arrête encore par sa touche");
    }

    [Fact]
    public void Le_collage_reconnait_son_image_dans_le_presse_papiers()
    {
        var depot = PressePapiers.Depot(@"C:\Temp\capture-ia.webp");
        Vrai(PressePapiers.MemeDepot([.. depot, 0, 0, 0, 0], @"C:\Temp\capture-ia.webp"), "la nôtre, mémoire arrondie par Windows");
        Vrai(!PressePapiers.MemeDepot(depot, @"C:\Temp\capture-ia.web"), "un nom plus court");
        Vrai(!PressePapiers.MemeDepot(depot, @"C:\Temp\autre.webp") && !PressePapiers.MemeDepot([], @"C:\Temp\capture-ia.webp"), "un autre fichier, ou aucun");
    }

    [Fact]
    public void Non_lus_de_Codex_lus_dans_sa_base_plutot_que_dans_l_ancien_fichier()
    {
        // Codex moved its settings from .codex-global-state.json to .codex-global-state.sqlite and left the old file behind.
        var dossier = Directory.CreateTempSubdirectory("nexuskeypad-nonlus-").FullName;
        try
        {
            static String Etat(String id) => """{"version":1,"unreadByIdentity":{"a":{"local:x":["ID"]}}}""".Replace("ID", id);
            Vrai(Observateur.LireNonLusCodex(dossier) is null, "ni base ni fichier : rien de déduit");
            File.WriteAllText(Path.Combine(dossier, ".codex-global-state.json"), "{\"electron-thread-read-state-v1\":" + Etat("ancien") + "}");
            Vrai(Observateur.LireNonLusCodex(dossier)!.SetEquals(["ancien"]), "sans base : l'ancien fichier");

            var bdd = Path.Combine(dossier, ".codex-global-state.sqlite");
            BaseSqlite.Executer(bdd, "CREATE TABLE settings (scope TEXT NOT NULL, key TEXT NOT NULL, value TEXT NOT NULL, PRIMARY KEY (scope, key)) WITHOUT ROWID");
            Vrai(Observateur.LireNonLusCodex(dossier) is null, "base sans ce réglage : rien de déduit, jamais l'ancien fichier");
            BaseSqlite.Executer(bdd, $"INSERT INTO settings VALUES ('global','electron-thread-read-state-v1','{Etat("nouveau")}')");
            Vrai(Observateur.LireNonLusCodex(dossier)!.SetEquals(["nouveau"]), "la base fait foi");
            BaseSqlite.Executer(bdd, "UPDATE settings SET value='{\"version\":1,\"unreadByIdentity\":{}}'");
            Vrai(Observateur.LireNonLusCodex(dossier)!.Count == 0, "changement vu aussitôt");
        }
        finally
        {
            Directory.Delete(dossier, recursive: true);
        }
    }

    [Fact]
    public void Fin_sous_les_yeux_dans_Codex_est_vue()
    {
        var maintenant = DateTime.UtcNow;
        var fin = maintenant.AddSeconds(-10);
        HashSet<String> aucun = [], elle = ["c"];
        Vrai(Observateur.LuDansCodex(true, aucun, "c", Etat.Fini, fin, maintenant), "Codex devant, pas non lue → vue");
        Vrai(Observateur.LuDansCodex(true, aucun, "c", Etat.Attend, fin, maintenant), "une question aussi");
        Vrai(!Observateur.LuDansCodex(true, elle, "c", Etat.Fini, fin, maintenant), "non lue dans Codex → l'alerte reste");
        Vrai(!Observateur.LuDansCodex(false, aucun, "c", Etat.Fini, fin, maintenant), "Codex pas devant ou écran éteint → l'alerte reste");
        Vrai(!Observateur.LuDansCodex(true, null, "c", Etat.Fini, fin, maintenant), "non-lus inconnus → rien de déduit");
        Vrai(!Observateur.LuDansCodex(true, aucun, "c", Etat.Fini, maintenant.AddSeconds(-1), maintenant), "fin trop fraîche : Codex n'a pas encore noté");
        Vrai(!Observateur.LuDansCodex(true, aucun, "c", Etat.Autorisation, fin, maintenant), "un accord attend sa réponse, pas un regard");
    }

    [Fact]
    public void Fin_sous_les_yeux_dans_Claude_est_vue()
    {
        var maintenant = DateTime.UtcNow;
        var fin = maintenant.AddSeconds(-10);
        foreach (var etat in new[] { Etat.Fini, Etat.Attend, Etat.Erreur })
        {
            Vrai(Observateur.LuDansClaude(true, "c", "c", etat, fin, maintenant), "affichée devant → vue : " + etat);
        }

        Vrai(!Observateur.LuDansClaude(false, "c", "c", Etat.Fini, fin, maintenant), "Claude pas devant ou écran éteint → l'alerte reste");
        Vrai(!Observateur.LuDansClaude(true, "autre", "c", Etat.Fini, fin, maintenant), "autre conversation affichée → l'alerte reste");
        Vrai(!Observateur.LuDansClaude(true, null, "c", Etat.Fini, fin, maintenant), "affichage inconnu → rien de déduit");
        Vrai(!Observateur.LuDansClaude(true, "c", "c", Etat.Fini, maintenant.AddSeconds(-1), maintenant), "fin trop fraîche");
        Vrai(!Observateur.LuDansClaude(true, "c", "c", Etat.Autorisation, fin, maintenant), "un accord attend sa réponse, pas un regard");
    }

    [Fact]
    public void Un_regard_garde_son_heure_et_le_plus_recent_reste()
    {
        // Antigravity's displayed view is read every 3 s: marked at the time of that read, never after a newer press.
        var vues = new System.Collections.Concurrent.ConcurrentDictionary<String, DateTime>();
        var lue = DateTime.UtcNow;
        Vrai(Observateur.NoterRegard(vues, "2:a", lue) && vues["2:a"] == lue, "noté à l'heure de la lecture");
        Vrai(!Observateur.NoterRegard(vues, "2:a", lue), "même lecture au tour suivant : rien à garder");
        Vrai(Observateur.NoterRegard(vues, "2:a", lue.AddSeconds(2)), "appui plus récent");
        Vrai(!Observateur.NoterRegard(vues, "2:a", lue) && vues["2:a"] == lue.AddSeconds(2), "une lecture d'avant n'efface pas l'appui");
    }

    [Fact]
    public void La_dictee_ne_compte_que_les_applis_ouvertes()
    {
        // Claude Code in a terminal, or an Antigravity Node helper, with the app closed: counted by its name alone, it passed
        // for an app that does not answer, and every dictation was refused, Win+H included. Lanceurs.Ouverte tells the app from
        // them (LanceursTests); here, no app open: each one is asked for, and nothing holds the dictation back.
        var demandees = new List<Int32>();
        Vrai(Gestes.ArreterDicteeOuverte(agent => { demandees.Add(agent); return false; }) == false, "aucune appli ouverte : la dictée part");
        Assert.Equal([0, 1, 2], demandees.Order());
        var gestes = File.ReadAllText(Path.Combine(Commun.Depot, "plugin", "src", "Trinite", "Gestes.cs"));
        Vrai(gestes.Contains("ArreterDicteeOuverte(Lanceurs.Ouverte)", StringComparison.Ordinal)
            && !gestes.Contains("GetProcessesByName(Observateur.Processus", StringComparison.Ordinal), "ouverte se lit par Lanceurs.Ouverte");
    }

    [Fact]
    public void Une_vue_d_Antigravity_lue_en_arriere_plan_n_est_pas_un_regard()
    {
        // A asked while Antigravity was behind; the user came back straight to B: A, the last view read, went out unseen.
        var dossier = Directory.CreateTempSubdirectory("nexuskeypad-vues-").FullName;
        try
        {
            var observateur = new Observateur(dossier);
            observateur.NoterVueAgy(() => false, () => "a");
            Vrai(observateur.ConversationAffichee(2, relire: false) == "a", "la vue est connue");
            Vrai(!observateur.Vu(2, "a", DateTime.MinValue), "pas devant ou écran éteint : pas vue");
            var avant = DateTime.UtcNow.AddTicks(-1);
            observateur.NoterVueAgy(() => true, () => "b");
            Vrai(observateur.Vu(2, "b", avant) && !observateur.Vu(2, "a", DateTime.MinValue), "devant : la vue de cette lecture seule");
        }
        finally
        {
            Directory.Delete(dossier, recursive: true);
        }
    }

    [Fact]
    public void Un_regard_des_5_dernieres_secondes_est_garde_a_l_arret()
    {
        var dossier = Directory.CreateTempSubdirectory("nexuskeypad-vues-").FullName;
        try
        {
            var observateur = new Observateur(dossier);
            observateur.MarquerVu(0, "a");
            observateur.GarderVues();
            observateur.MarquerVu(0, "b");
            observateur.GarderVues();
            Vrai(!new Observateur(dossier).Vu(0, "b", DateTime.MinValue), "en marche : une écriture toutes les 5 s");
            observateur.GarderVues(arret: true);
            var relu = new Observateur(dossier);
            Vrai(relu.Vu(0, "a", DateTime.MinValue) && relu.Vu(0, "b", DateTime.MinValue), "à l'arrêt : tous gardés");
        }
        finally
        {
            Directory.Delete(dossier, recursive: true);
        }

        var moteur = File.ReadAllText(Path.Combine(Depot, "plugin", "src", "Trinite", "Moteur.cs"));
        Vrai(moteur[moteur.IndexOf("public void Dispose()", StringComparison.Ordinal)..].Contains("GarderVues(arret: true)", StringComparison.Ordinal), "l'arrêt du moteur les garde");
    }

    [Fact]
    public void Abonnement_a_l_ecran_retire_a_l_arret()
    {
        Observateur.SuivreEcran();
        Vrai(Observateur.ArreterEcran(), "abonnement rendu à Windows");
        Vrai(!Observateur.ArreterEcran(), "une seule fois");
        Observateur.SuivreEcran(); // plugin loaded again in the same service: the screen must not stay unknown
        Vrai(Observateur.ArreterEcran(), "réabonné au rechargement");
    }

    [Fact]
    public void Arret_par_echap_repasse_au_repos()
    {
        // Escape sends no hook; the app still moves lastTurnEdgeAt when the turn stops.
        var run = DateTime.UtcNow.AddMinutes(-1);
        Vrai(Observateur.Traduire("run", run, run.AddSeconds(5)) == Etat.Repos, "run puis bord de tour → repos");
        Vrai(Observateur.Traduire("ask", run, run.AddSeconds(5)) == Etat.Repos, "ask puis bord de tour → repos");
        Vrai(Observateur.Traduire("run", run, run.AddSeconds(-1)) == Etat.Travaille, "bord de début puis run → travaille");
        Vrai(Observateur.Traduire("wait", run, run.AddSeconds(5)) == Etat.Attend, "une question reste une question");
        Vrai(Observateur.Traduire("run", run, null) == Etat.Travaille, "sans bord connu → travaille");
    }

    [Fact]
    public void Clignotement_seulement_question_ou_fin_non_vues_hors_relais()
    {
        Vrai(C(1, Etat.Attend).Alerte, "question non vue → alerte");
        Vrai(C(1, Etat.Fini).Alerte, "fin non vue → alerte");
        Vrai(!C(1, Etat.Attend, relais: true).Alerte, "question du relais → pas d'alerte");
        Vrai(!C(1, Etat.Fini, vu: true).Alerte, "fin vue → pas d'alerte");
        Vrai(!C(1, Etat.Travaille).Alerte, "travail → pas d'alerte");
    }

    [Fact]
    public void Ordre_d_une_touche()
    {
        // Question, end, work for the user, relay work, the rest.
        Vrai(Observateur.Rang(C(0, Etat.Attend)) > Observateur.Rang(C(0, Etat.Fini)), "question avant fin");
        Vrai(Observateur.Rang(C(0, Etat.Fini)) > Observateur.Rang(C(0, Etat.Travaille)), "fin avant travail");
        Vrai(Observateur.Rang(C(0, Etat.Travaille)) > Observateur.Rang(C(0, Etat.Travaille, relais: true)), "travail de l'utilisateur avant relais");
    }

    [Fact]
    public void Une_seule_question_de_connexion_a_l_ecran()
    {
        // A second press while the disconnection question waits stacked an identical box.
        var empilee = true;
        Assert.True(ConnexionPad.UneQuestion(() => empilee = ConnexionPad.UneQuestion(() => { })));
        Assert.False(empilee);
        Assert.Throws<InvalidOperationException>(() => ConnexionPad.UneQuestion(() => throw new InvalidOperationException()));
        Assert.True(ConnexionPad.UneQuestion(() => { })); // free again, even after a failure
    }

    [Fact]
    public void Fiche_de_Claude_illisible_un_instant_relue_au_tour_suivant()
    {
        // Kept with the file's date, the failed reading hid the conversation until Claude wrote its file again.
        var fichier = Path.GetTempFileName();
        try
        {
            File.WriteAllText(fichier, "{\"sessionId\":\"a\"}");
            var ecrit = File.GetLastWriteTimeUtc(fichier);
            var gardees = new Dictionary<String, (DateTime Ecrit, String Meta)>();
            using (new FileStream(fichier, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal("", Observateur.FicheClaude(gardees, fichier, ecrit));
            }

            Assert.Equal("{\"sessionId\":\"a\"}", Observateur.FicheClaude(gardees, fichier, ecrit));
            using (new FileStream(fichier, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                Assert.Equal("{\"sessionId\":\"a\"}", Observateur.FicheClaude(gardees, fichier, ecrit.AddSeconds(1))); // the previous one still serves
            }
        }
        finally
        {
            File.Delete(fichier);
        }
    }

    [Fact]
    public void Etat_d_ensemble_d_une_IA()
    {
        // App closed → closed; open without a conversation → idle.
        var instantane = Instantane();
        Vrai(instantane.EtatIA(0) == Etat.Travaille, "conversation qui travaille → travaille");
        Vrai(instantane.EtatIA(1) == Etat.Repos, "appli ouverte sans conversation → repos");
        Vrai(instantane.EtatIA(2) == Etat.Ferme, "appli fermée → fermé");
    }

    [Fact]
    public void Quota_de_Claude_lu_dans_son_historique_de_bureau()
    {
        // plan-usage-history.json
        var exempleClaude = """{"version":2,"samples":[{"t":1793221096102,"org":"e35395a4","u":{"fh":9,"sd":69}}]}""";
        var tClaude = DateTimeOffset.FromUnixTimeMilliseconds(1793221096102).UtcDateTime;
        var qClaude = Observateur.QuotaHistoriqueClaude(exempleClaude, tClaude);
        Vrai(qClaude?.Cinq == 0.09 && qClaude?.Semaine == 0.69, "historique Claude : 5 h à 9 % et semaine à 69 %");
        var qClaudeExpCinq = Observateur.QuotaHistoriqueClaude(exempleClaude, tClaude.AddHours(6));
        Vrai(qClaudeExpCinq?.Cinq == 0 && qClaudeExpCinq?.Semaine == 0.69, "historique Claude après 6 h : 5 h remise à 0 %, semaine conservée");
        var qClaudeExpSemaine = Observateur.QuotaHistoriqueClaude(exempleClaude, tClaude.AddDays(8));
        Vrai(qClaudeExpSemaine?.Cinq == 0 && qClaudeExpSemaine?.Semaine == 0, "historique Claude après 8 j : 5 h et semaine remises à 0 %");
    }

    [Fact]
    public void Conversations_actives_de_Claude_filtrees_par_ID()
    {
        var maintClaude = DateTime.UtcNow;
        var cTravaille = new Conversation(0, "c1", "Tâche en cours", Etat.Travaille, maintClaude.AddHours(-10), maintClaude.AddHours(-10), false);
        Vrai(Observateur.ConversationClaudeActive(cTravaille, "Autre", maintClaude), "Claude : tâche en cours toujours active");
        var cAffichee = new Conversation(0, "c2", "Tâche affichée", Etat.Repos, maintClaude.AddHours(-10), maintClaude.AddHours(-10), true);
        Vrai(Observateur.ConversationClaudeActive(cAffichee, cAffichee.Id, maintClaude), "Claude : session exacte affichée à l'écran toujours active");
        var cVieille = new Conversation(0, "c3", "Vieille tâche", Etat.Repos, maintClaude.AddHours(-8), maintClaude.AddHours(-8), true);
        Vrai(!Observateur.ConversationClaudeActive(cVieille, "Autre", maintClaude), "Claude : tâche au repos > 6 h ignorée");
        var cAutreProjet = new Conversation(0, "c4", "Tâche autre projet", Etat.Repos, maintClaude.AddMinutes(-30), maintClaude.AddMinutes(-30), true);
        Vrai(Observateur.ConversationClaudeActive(cAutreProjet, cAffichee.Id, maintClaude), "Claude : tâche au repos d'un autre dossier < 6 h retenue (09/11)");
        var cMemeProjet = new Conversation(0, "c5", "Tâche même projet récente", Etat.Repos, maintClaude.AddMinutes(-30), maintClaude.AddMinutes(-30), true);
        Vrai(Observateur.ConversationClaudeActive(cMemeProjet, cAffichee.Id, maintClaude), "Claude : tâche au repos du même projet < 6 h retenue");
        var cMemeTitre = cAffichee with { Id = "c6" };
        Vrai(!Observateur.ConversationClaudeActive(cMemeTitre, cAffichee.Id, maintClaude),
            "Claude : deux vieux chats de même titre, seul l'ID réellement affiché est retenu.");
        Vrai(!Observateur.ConversationClaudeActive(cAffichee, null, maintClaude),
            "Claude : titre connu sans ID affiché ne conserve pas une vieille session.");
        Vrai(Observateur.ConversationClaudeActive(cMemeTitre with { Activite = maintClaude.AddMinutes(-1) }, cAffichee.Id, maintClaude),
            "Claude : homonyme récent d'un autre dossier retenu (seul l'âge compte).");
        foreach (var etatUrgent in new[] { Etat.Travaille, Etat.Attend, Etat.Autorisation, Etat.Fini, Etat.Erreur, Etat.Limite })
        {
            Vrai(Observateur.ConversationClaudeActive(cMemeTitre with { Etat = etatUrgent }, cAffichee.Id, maintClaude),
                "Claude : état actif préservé indépendamment du titre, de l'âge et du projet : " + etatUrgent);
        }
    }
}
