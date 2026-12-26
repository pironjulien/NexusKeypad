using System.Text.Json;
using System.Text.Json.Nodes;
using Loupedeck.TrinitePlugin;
using static NexusKeypad.Tests.Commun;

namespace NexusKeypad.Tests;

// Antigravity's quotas published by the connector's sidecar (synthetic JSON only, no profile or app read), and Claude's
// quota read from its desktop history (synthetic profiles only). QuotaAntigravity.Fichier and FichierApi are shared
// state: every test that redirects them lives in this class, whose tests never run in parallel with each other.
public sealed class QuotaTests
{
    // What the sidecar publishes (hook\SidecarAntigravity.cs), from the real summary of 14/12/2026.
    internal const String PageApi = """
        {"at":"2026-12-14T16:56:49.7013076Z","groups":[
          {"name":"Gemini Models","buckets":[{"window":"weekly","remaining":0.33,"reset":"2026-12-20T10:37:14Z"},{"window":"5h","remaining":0.03,"reset":"2026-12-14T20:31:25Z"}]},
          {"name":"Claude and GPT models","buckets":[{"window":"weekly","remaining":1,"reset":null},{"window":"5h","remaining":1,"reset":null}]}]}
        """;

    private static Boolean Proche(Double? valeur, Double attendu) => valeur is Double v && Math.Abs(v - attendu) < 1e-9;

    [Fact]
    public void Quota_d_Antigravity_publie_par_son_sidecar()
    {
        // Read as if at 17:00 on 14/12: Actuel only zeroes a window after its reset time.
        var qa = QuotaAntigravity.AnalyserApi(PageApi.Replace("2026-12-14T20:31:25Z", DateTime.UtcNow.AddHours(3).ToString("O"), StringComparison.Ordinal)
            .Replace("2026-12-20T10:37:14Z", DateTime.UtcNow.AddDays(5).ToString("O"), StringComparison.Ordinal), out var lu);
        Vrai(lu == new DateTime(2026, 12, 14, 16, 56, 49, 701, DateTimeKind.Utc).AddTicks(3076), "heure de la publication relue");
        Vrai(Proche(qa?.Cinq, 0.97) && Proche(qa?.Semaine, 0.67), "Gemini 3 % restants = 97 % utilisés en 5 h, 33 % restants = 67 % sur la semaine");
        Vrai(qa?.Groupes.Count == 4 && qa.Groupes.Count(g => g.Principal) == 2 && qa.Groupes.All(g => g.Groupe is "gemini" or "claude-gpt"),
            "chaque groupe et chaque fenêtre gardés, famille par le nom du groupe");
        var claude = QuotaAntigravity.AnalyserApi(PageApi, out _, "claude-gpt");
        Vrai(Proche(claude?.Cinq, 0) && Proche(claude?.Semaine, 0) && claude?.GroupeSelectionne == "claude-gpt", "modèle Claude choisi : son groupe seul");
        Vrai(QuotaAntigravity.AnalyserApi("{}", out _) is null && QuotaAntigravity.AnalyserApi("x", out _) is null && QuotaAntigravity.AnalyserApi(null, out _) is null,
            "publication illisible : rien");
        Vrai(QuotaAntigravity.AnalyserApi("""{"at":"2026-12-14T16:00:00Z","groups":[{"name":"Gemini Models","buckets":[{"window":"5h","remaining":1.5},{"window":"day","remaining":0.5}]}]}""", out _) is null,
            "part hors de 0 à 1 ou fenêtre inconnue ignorée");
        Vrai(QuotaAntigravity.FamilleGroupe("Gemini 4 Argon") == "argon" && QuotaAntigravity.FamilleGroupe("Gemini Models") == "gemini"
            && QuotaAntigravity.FamilleGroupe("Claude and GPT models") == "claude-gpt" && QuotaAntigravity.FamilleGroupe("Autre") is null, "familles des groupes");
        Vrai(QuotaAntigravity.FamilleModele("Gemini 4 Hydrogen Medium") == "gemini" && QuotaAntigravity.FamilleModele("Claude Opus 5.5 (High)") == "claude-gpt"
            && QuotaAntigravity.FamilleModele("GPT-OSS 120B") == "claude-gpt" && QuotaAntigravity.FamilleModele(null) is null, "familles des modèles lus sur le sélecteur");
        // Most used group reset: the next one takes the gauge (Gemini 80 % done, Claude and GPT 50 % for 4 more hours).
        var instant = DateTime.UtcNow;
        var groupes = new Quota(null, null)
        {
            Groupes = [new(true, 0.8, instant.AddMinutes(-1)), new(true, 0.5, instant.AddHours(4)), new(false, 0.6, null)],
        };
        var actuel = QuotaAntigravity.Actuel(groupes, instant.AddDays(-8));
        Vrai(actuel.Cinq == 0.5 && actuel.Semaine == 0, "remise à zéro par groupe ; sans heure, au bout de sa durée");
        Vrai(QuotaAntigravity.Actuel(groupes, instant).Semaine == 0.6, "semaine sans heure, lue à l'instant : gardée");
    }

    [Fact]
    public void Publication_absente_ancienne_ou_demandee()
    {
        var dossier = Directory.CreateTempSubdirectory("nexus-quota-api").FullName;
        var precedent = QuotaAntigravity.FichierApi;
        QuotaAntigravity.FichierApi = Path.Combine(dossier, "antigravity-quota.json"); // never the real profile
        try
        {
            Vrai(QuotaAntigravity.Lire(out _) is null && QuotaAntigravity.Derniere == IssueQuota.SidecarAbsent, "aucune publication : sidecar absent");
            File.WriteAllText(QuotaAntigravity.FichierApi, PageApi.Replace("2026-12-14T16:56:49.7013076Z", DateTime.UtcNow.ToString("O"), StringComparison.Ordinal));
            Vrai(QuotaAntigravity.Lire(out var lu) is not null && QuotaAntigravity.Derniere == IssueQuota.Lu && DateTime.UtcNow - lu < TimeSpan.FromMinutes(1), "publication récente lue");
            File.WriteAllText(QuotaAntigravity.FichierApi, PageApi.Replace("2026-12-14T16:56:49.7013076Z", DateTime.UtcNow.AddMinutes(-30).ToString("O"), StringComparison.Ordinal));
            Vrai(QuotaAntigravity.Lire(out _) is null && QuotaAntigravity.Derniere == IssueQuota.Ancien, "publication de plus de 25 min : plus celle d'un sidecar vivant");
            // Antigravity closed: the old publication is expected, no warning (46 false alarms in 6 days, 21/12), and the
            // next good reading announces no recovery; open long enough, the same failure is logged.
            File.WriteAllText(QuotaAntigravity.FichierApi, PageApi.Replace("2026-12-14T16:56:49.7013076Z", DateTime.UtcNow.ToString("O"), StringComparison.Ordinal));
            QuotaAntigravity.Lire(out _);
            File.Delete(QuotaAntigravity.FichierApi);
            Vrai(QuotaAntigravity.Lire(out _, signaler: false) is null && QuotaAntigravity.Derniere == IssueQuota.SidecarAbsent
                && QuotaAntigravity.Signalee == IssueQuota.Lu, "Antigravity fermé : cause connue, rien au journal");
            Vrai(QuotaAntigravity.Lire(out _) is null && QuotaAntigravity.Signalee == IssueQuota.SidecarAbsent, "Antigravity ouvert : échec au journal");
            QuotaAntigravity.Demander();
            Vrai(File.Exists(Path.Combine(dossier, "antigravity-quota.request")), "relevé demandé au sidecar par un fichier à côté");
        }
        finally
        {
            QuotaAntigravity.FichierApi = precedent;
            Directory.Delete(dossier, true);
        }
    }

    [Fact]
    public void Ancien_cache_garde_ses_heures_de_remise_a_zero()
    {
        var instant = DateTime.UtcNow;
        var cache = Path.Combine(Directory.CreateTempSubdirectory("nexus-quota").FullName, "quota-antigravity.json");
        var vraiCache = QuotaAntigravity.Fichier;
        QuotaAntigravity.Fichier = cache; // temporary file: the running plugin's real cache is never touched
        try
        {
            File.WriteAllText(cache, JsonSerializer.Serialize(new
            {
                cinq = 0.97, semaine = 0.4, finCinq = instant.AddMinutes(-1), finSemaine = instant.AddDays(3), lu = instant.AddMinutes(-15),
            }));
            var garde = QuotaAntigravity.Garde(out _);
            Vrai(garde?.Cinq == 0 && garde?.Semaine == 0.4, "ancien cache : heure de remise à zéro gardée appliquée");
        }
        finally
        {
            QuotaAntigravity.Fichier = vraiCache;
            Directory.Delete(Path.GetDirectoryName(cache), true);
        }
    }

    private static readonly DateTime MaintenantClaude = new(2026, 10, 29, 12, 0, 0, DateTimeKind.Utc);

    private static JsonObject Echantillon(String org, Double cinq, Double? semaine, DateTime? quand = null) => new()
    {
        ["org"] = org,
        ["t"] = new DateTimeOffset(quand ?? MaintenantClaude).ToUnixTimeMilliseconds(),
        ["u"] = semaine is { } s ? new JsonObject { ["fh"] = cinq, ["sd"] = s } : new JsonObject { ["fh"] = cinq },
    };

    private static String Historique(params JsonNode[] samples) => new JsonObject { ["version"] = 2, ["samples"] = new JsonArray(samples) }.ToJsonString();

    private static Boolean Egale(Quota q, Double? cinq, Double? semaine) => q is not null && q.Cinq == cinq && q.Semaine == semaine;

    [Fact]
    public void Quota_Claude_de_l_organisation_courante()
    {
        var maintenant = MaintenantClaude;
        var historique = Historique(Echantillon("current-org", 9, 21), Echantillon("other-org", 91, 87));
        Vrai(Egale(Observateur.QuotaHistoriqueClaude(historique, maintenant, "current-org"), .09, .21), "Le filtre retient l'organisation courante, pas le dernier autre compte.");
        Vrai(Observateur.QuotaHistoriqueClaude(historique, maintenant, "missing-org") is null, "Une organisation absente reste inconnue.");
        Vrai(Observateur.QuotaHistoriqueClaude(Historique(Echantillon("other-org", 91, 87)), maintenant, "current-org") is null,
            "Un historique d'une autre organisation ne sert jamais de secours.");
        var malforme = Echantillon("other-org", 91, 87);
        malforme["org"] = 7;
        Vrai(Egale(Observateur.QuotaHistoriqueClaude(Historique(Echantillon("current-org", 9, 21), malforme), maintenant, "current-org"), .09, .21),
            "Un identifiant d'organisation malformé est ignoré, sans masquer le bon échantillon.");
        Vrai(Egale(Observateur.QuotaHistoriqueClaude(Historique(Echantillon("current-org", 7, null), Echantillon("other-org", 91, 87)), maintenant, "current-org"), .07, null),
            "Une fenêtre absente reste inconnue, sans prendre celle d'une autre organisation.");
        Vrai(Egale(Observateur.QuotaHistoriqueClaude(Historique(Echantillon("current-org", 9, 21, maintenant.AddHours(-6)), Echantillon("other-org", 91, 87)), maintenant, "current-org"), 0, .21),
            "L'expiration porte sur l'organisation sélectionnée, pas le dernier autre échantillon.");
        var sansOrg = Echantillon("current-org", 9, 21);
        sansOrg.Remove("org");
        Vrai(Observateur.QuotaHistoriqueClaude(Historique(sansOrg), maintenant, "current-org") is null, "Un échantillon sans organisation ne prouve pas l'organisation courante.");
        Vrai(Egale(Observateur.QuotaHistoriqueClaude(Historique(Echantillon("single-org", 9, 21)), maintenant), .09, .21), "Le parseur sans filtre garde son contrat historique.");
    }

    [Fact]
    public void Lire_les_fichiers_de_Claude_ne_le_gene_pas_et_ne_l_attend_pas()
    {
        // Claude keeps its files open while it writes them: the pad asked Windows for a read that no writer may share, so its
        // own read failed, and a write in place made during it was refused to Claude.
        var dossier = Directory.CreateTempSubdirectory("nexus-quota-partage").FullName;
        try
        {
            var org = Directory.CreateDirectory(Path.Combine(dossier, "claude-code-sessions", "compte", "org")).FullName;
            var fiche = Path.Combine(org, "local_a.json");
            var historique = Path.Combine(dossier, "plan-usage-history.json");
            File.WriteAllText(fiche, """{"sessionId":"local_a"}""");
            File.WriteAllText(historique, Historique(Echantillon("org", 9, 21)));
            using var ficheOuverte = new FileStream(fiche, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var historiqueOuvert = new FileStream(historique, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            Vrai(Egale(Observateur.QuotaHistoriqueClaudeCompte(dossier, "compte", MaintenantClaude, "local_a"), .09, .21),
                "L'historique reste lisible pendant que Claude l'a ouvert.");
        }
        finally
        {
            Directory.Delete(dossier, true);
        }
    }

    [Fact]
    public void Quota_Claude_historique_ancien_cede_a_la_lecture_en_direct()
    {
        // 06/11/2026 : l'historique de l'appli datait de 11 h 43 (35 %) quand le bouton Utilisation disait 51 % ; le pad
        // alternait entre les deux une lecture sur deux.
        var maintenant = MaintenantClaude;
        var historique = new Quota(.35, .20);
        var direct = new Quota(.51, .22);
        var lectures = 0;
        Quota Direct() { lectures++; return direct; }
        Vrai(Observateur.QuotaHistoriqueClaude(Historique(Echantillon("org", 35, 20, maintenant.AddMinutes(-20))), maintenant, "org", out var date) is not null
            && date == maintenant.AddMinutes(-20), "L'historique donne la date de son échantillon.");
        Vrai(Observateur.ChoisirQuotaClaude(null, historique, maintenant.AddMinutes(-20), maintenant, Direct) == direct,
            "Un historique vieux de 20 min cède la place à la lecture en direct.");
        Vrai(Observateur.ChoisirQuotaClaude(null, historique, maintenant.AddSeconds(-30), maintenant, Direct) == historique && lectures == 1,
            "Un historique récent suffit : pas de lecture en direct.");
        Vrai(Observateur.ChoisirQuotaClaude(null, historique, maintenant.AddMinutes(-20), maintenant, null) == historique,
            "Claude fermé : l'historique, même ancien, reste le secours.");
        Vrai(Observateur.ChoisirQuotaClaude(null, historique, maintenant.AddMinutes(-20), maintenant, () => null) == historique,
            "Lecture en direct impossible : l'historique reste le secours.");
        var publie = new Quota(.58, .23);
        Vrai(Observateur.ChoisirQuotaClaude(publie, historique, maintenant, maintenant, Direct) == publie && lectures == 1,
            "La publication acceptée du plugin Nexus Pad garde la priorité.");
    }

    [Fact]
    public void Quota_Claude_publie_par_toute_session_du_compte_et_de_l_organisation()
    {
        // Recent sessions of the connected account (cliSessionId → organisation folder); another account's sessions are
        // never in this map.
        var orgParCli = new Dictionary<String, String> { ["cli-shown"] = "org-a", ["cli-other"] = "org-a", ["cli-elsewhere"] = "org-b" };
        var org = Observateur.OrganisationQuotaClaude(orgParCli, "org-a");
        Vrai(org == "org-a", "The displayed conversation sets the organisation.");
        Vrai(Observateur.PublicationQuotaClaudeAcceptee("cli-shown", orgParCli, org), "The displayed session's publication is accepted.");
        Vrai(Observateur.PublicationQuotaClaudeAcceptee("cli-other", orgParCli, org),
            "Another session of the same organisation publishes the same account quota: accepted after a conversation switch.");
        Vrai(!Observateur.PublicationQuotaClaudeAcceptee("cli-elsewhere", orgParCli, org), "Another organisation of the account has its own quota.");
        Vrai(!Observateur.PublicationQuotaClaudeAcceptee("cli-other-account", orgParCli, org), "Another account's session is refused.");
        Vrai(!Observateur.PublicationQuotaClaudeAcceptee(null, orgParCli, org), "A publication without session is refused.");

        Vrai(Observateur.OrganisationQuotaClaude(orgParCli, null) is null, "No displayed conversation and two organisations: none guessed.");
        Vrai(!Observateur.PublicationQuotaClaudeAcceptee("cli-other", orgParCli, null), "Without an organisation nothing is accepted.");
        var uneOrg = new Dictionary<String, String> { ["cli-1"] = "org-a", ["cli-2"] = "org-a" };
        var seule = Observateur.OrganisationQuotaClaude(uneOrg, null);
        Vrai(seule == "org-a" && Observateur.PublicationQuotaClaudeAcceptee("cli-2", uneOrg, seule),
            "No displayed conversation and a single organisation among recent sessions: accepted.");
        Vrai(Observateur.OrganisationQuotaClaude(new Dictionary<String, String>(), null) is null, "No recent session: no organisation.");
    }

    [Fact]
    public void Quota_Claude_par_compte_et_perimetre()
    {
        var maintenant = MaintenantClaude;
        var historique = Historique(Echantillon("current-org", 9, 21), Echantillon("other-org", 91, 87));
        var racine = Directory.CreateTempSubdirectory("keypad-claude-quota-").FullName;
        try
        {
            var sessions = Path.Combine(racine, "claude-code-sessions");
            void Session(String compte, String org, String id)
            {
                var chemin = Path.Combine(sessions, compte, org);
                Directory.CreateDirectory(chemin);
                File.WriteAllText(Path.Combine(chemin, id + ".json"), new JsonObject { ["sessionId"] = id, ["cliSessionId"] = "cli-" + id }.ToJsonString());
            }

            Session("account-a", "current-org", "local_current");
            Session("account-b", "other-org", "local_other");
            File.WriteAllText(Path.Combine(racine, "plan-usage-history.json"), historique);
            Vrai(Egale(Observateur.QuotaHistoriqueClaudeCompte(racine, "account-a", maintenant, "local_current"), .09, .21),
                "Le chemin réel du lecteur transmet l'organisation prouvée par la fiche affichée.");
            Vrai(Egale(Observateur.QuotaHistoriqueClaudeCompte(racine, "account-b", maintenant, "local_other"), .91, .87), "Le second compte conserve son propre quota.");
            Vrai(Observateur.QuotaHistoriqueClaudeCompte(racine, "missing-account", maintenant, "local_current") is null, "Un compte absent n'emprunte pas le quota d'un autre.");
            Vrai(Observateur.QuotaHistoriqueClaudeCompte(racine, null, maintenant, "local_current") is null, "Un compte inconnu laisse les lecteurs courants décider.");
            Vrai(Observateur.QuotaHistoriqueClaudeCompte(racine, "..", maintenant, "local_current") is null, "Un nom de compte ne peut pas sortir de son dossier.");
            Vrai(Observateur.QuotaHistoriqueClaudeCompte(racine, "account-a", maintenant) is null,
                "Un dossier d'organisation unique ne prouve pas l'organisation affichée quand aucune conversation n'est identifiée.");
            Session("account-a", "second-org", "local_second");
            Vrai(Egale(Observateur.QuotaHistoriqueClaudeCompte(racine, "account-a", maintenant, "local_current"), .09, .21),
                "Avec plusieurs organisations, l'ID exact garde la bonne organisation.");
            Vrai(Observateur.QuotaHistoriqueClaudeCompte(racine, "account-a", maintenant, "local_other") is null,
                "Une fiche d'un autre compte ne prouve aucune organisation du compte courant.");
            Session("account-a", "second-org", "local_current");
            Vrai(Observateur.QuotaHistoriqueClaudeCompte(racine, "account-a", maintenant, "local_current") is null,
                "Deux fiches portant le même ID sont ambiguës et ne fournissent pas de quota historique.");
            Directory.CreateDirectory(Path.Combine(sessions, "account-empty"));
            Vrai(Observateur.QuotaHistoriqueClaudeCompte(racine, "account-empty", maintenant, "local_missing") is null, "Aucune fiche affichée ne produit pas de quota.");

            var perimetreA = Observateur.PerimetreQuotaClaudeCompte(racine, "account-b", "local_other");
            var perimetreB = Observateur.PerimetreQuotaClaudeCompte(racine, "account-a", "local_second");
            Vrai(perimetreA is not null && perimetreB is not null && perimetreA != perimetreB, "Compte et organisation définissent des périmètres distincts.");
            Session("account-a", "current-org", "local_current_unique");
            var autreOrg = Observateur.PerimetreQuotaClaudeCompte(racine, "account-a", "local_current_unique");
            Vrai(autreOrg is not null && autreOrg != perimetreB, "Changer d'organisation dans le même compte change le périmètre.");
            Vrai(Observateur.FusionnerQuotaClaude(new(.1, .2), null, perimetreB, autreOrg) is null,
                "Le changement d'organisation seul invalide la jauge du même compte.");
            Vrai(Egale(Observateur.FusionnerQuotaClaude(new(.1, .2), new(.3, null), perimetreA, perimetreA), .3, .2), "Une lecture partielle conserve la seconde fenêtre du même périmètre prouvé.");
            Vrai(Observateur.FusionnerQuotaClaude(new(.1, .2), null, perimetreA, perimetreB) is null, "Un changement de compte/org sans nouvelle lecture invalide l'ancienne jauge.");
            Vrai(Egale(Observateur.FusionnerQuotaClaude(new(.1, .2), new(.3, null), perimetreA, perimetreB), .3, null), "Une nouvelle lecture partielle ne récupère pas une fenêtre de l'ancien compte/org.");
            Vrai(Observateur.FusionnerQuotaClaude(new(.1, .2), null, perimetreA, null) is null, "Un périmètre inconnu ne conserve pas de jauge ancienne.");
            Vrai(Egale(Observateur.FusionnerQuotaClaude(new(.1, .2), new(null, .3), null, null), null, .3), "Un lecteur courant partiel en périmètre inconnu reste partiel.");
            Vrai(Egale(Observateur.FusionnerQuotaClaude(new(.1, .2), null, perimetreA, perimetreA), .1, .2), "Un lecteur muet du même périmètre prouvé peut garder sa mesure antérieure.");
            File.WriteAllText(Path.Combine(racine, "plan-usage-history.json"), "broken JSON");
            Vrai(Observateur.QuotaHistoriqueClaudeCompte(racine, "account-b", maintenant, "local_other") is null, "Un historique illisible reste inconnu.");
        }
        finally
        {
            Directory.Delete(racine, recursive: true);
        }
    }

    // 16/12/2026 : aucune appli n'est plus lancée ni lue par un port de débogage (Codex : ses journaux, sa base et ses
    // raccourcis officiels ; Antigravity : le sidecar du connecteur). Le code du pad n'en ouvre ni n'en lit aucun.
    [Fact]
    public void Aucun_port_de_debogage_ouvert_ni_lu()
    {
        String[] interdits = ["remote-debugging-port", "remote-debugging-address", "/json/list", "webSocketDebuggerUrl", "Runtime.evaluate"];
        foreach (var fichier in Directory.EnumerateFiles(Path.Combine(Depot, "plugin", "src"), "*.cs", SearchOption.AllDirectories)
            .Concat(Directory.EnumerateFiles(Path.Combine(Depot, "hook"), "*.cs", SearchOption.AllDirectories))
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)))
        {
            var texte = File.ReadAllText(fichier);
            foreach (var mot in interdits)
            {
                Assert.False(texte.Contains(mot, StringComparison.Ordinal), $"{fichier} contient {mot}");
            }
        }
    }

    [Fact]
    public void Un_echec_ne_compte_qu_avec_Antigravity_ouvert_depuis_2_min()
    {
        var maintenant = DateTime.UtcNow;
        Assert.False(QuotaAntigravity.EchecSignificatif(null, maintenant), "Closed.");
        Assert.False(QuotaAntigravity.EchecSignificatif(maintenant.AddSeconds(-30), maintenant), "Its sidecar is starting.");
        Assert.True(QuotaAntigravity.EchecSignificatif(maintenant.AddMinutes(-2), maintenant));
    }

    [Fact]
    public void Issue_de_la_lecture_nommee_et_notee_a_son_changement_seulement()
    {
        var messages = Enum.GetValues<IssueQuota>().Select(QuotaAntigravity.Message).ToArray();
        Assert.Equal(messages.Length, messages.Distinct().Count());
        Assert.DoesNotContain("9227", String.Join(' ', messages), StringComparison.Ordinal);
        Assert.Null(QuotaAntigravity.Signal(IssueQuota.SidecarAbsent, IssueQuota.SidecarAbsent));
        Assert.Null(QuotaAntigravity.Signal(IssueQuota.Lu, IssueQuota.Lu));
        Assert.Contains("impossible : aucune publication du sidecar", QuotaAntigravity.Signal(IssueQuota.Lu, IssueQuota.SidecarAbsent), StringComparison.Ordinal);
        Assert.Contains("rétablie", QuotaAntigravity.Signal(IssueQuota.Ancien, IssueQuota.Lu), StringComparison.Ordinal);
    }
}
