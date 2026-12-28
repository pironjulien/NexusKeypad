using System.Text.Json.Nodes;
using NexusKeypad.Hook;

namespace NexusKeypad.Tests;

// Antigravity's sidecar (temporary folders and a fake server only, never Antigravity): what it publishes from the
// official ConversationService and from the usage summary, its pace, and that nothing of its token or account leaves it.
public sealed class SidecarAntigravityTests : IDisposable
{
    private readonly String _racine = Directory.CreateTempSubdirectory("nexuskeypad-sidecar-").FullName;

    public void Dispose() => Directory.Delete(this._racine, recursive: true);

    private static readonly DateTime Maintenant = new(2026, 12, 14, 17, 0, 0, DateTimeKind.Utc);

    private static JsonObject Liste() => JsonNode.Parse("""
        {"conversations":[
          {"id":"682e8271-45ad-4769-87ce-9793e361e7b5","metadata":{"createTime":"2026-12-14T16:13:41Z"},
           "annotations":{"title":"G2A Refund"},"state":{"summary":"long résumé","runState":"RUN_STATE_IDLE","updateTime":"2026-12-14T16:15:53Z"}},
          {"id":"e3be5c90-6efa-4b40-964c-756ab896036e","metadata":{"createTime":"2026-11-24T17:54:14Z"},
           "annotations":{"pinned":true},"state":{"summary":"Analyse du projet","runState":"RUN_STATE_RUNNING"}},
          {"id":"0f0c1d41-ed8e-4d1f-a99d-2d8a8c7eb52e","annotations":{"title":"Archivée","archived":true},"state":{}},
          {"annotations":{"title":"sans identifiant"}}]}
        """)!.AsObject();

    private static JsonObject Resume() => JsonNode.Parse("""
        {"response":{"groups":[
          {"displayName":"Gemini Models","description":"Models within this group: …","buckets":[
            {"bucketId":"gemini-weekly","window":"weekly","remainingFraction":0.88857573,"resetTime":"2026-12-20T10:37:14Z"},
            {"bucketId":"gemini-5h","window":"5h","remainingFraction":0.9785773,"resetTime":"2026-12-14T20:31:25Z"}]},
          {"displayName":"Claude and GPT models","buckets":[
            {"bucketId":"3p-weekly","window":"weekly","remainingFraction":1},
            {"bucketId":"3p-5h","window":"5h"},
            {"bucketId":"x","window":"daily","remainingFraction":0.5}]}]}}
        """)!.AsObject();

    [Fact]
    public void Conversations_publiees_sans_archivees_ni_resume_quand_un_titre_existe()
    {
        var publie = SidecarAntigravity.Conversations(Liste(), Maintenant);
        var liste = publie["conversations"]!.AsArray();
        Assert.Equal("2026-12-14T17:00:00.0000000Z", publie["at"]!.GetValue<String>());
        Assert.Equal(2, liste.Count);
        Assert.Equal("G2A Refund", liste[0]!["title"]!.GetValue<String>());
        Assert.Equal("RUN_STATE_IDLE", liste[0]!["runState"]!.GetValue<String>());
        Assert.Equal("Analyse du projet", liste[1]!["title"]!.GetValue<String>()); // sans titre : son résumé, comme la barre latérale
        Assert.Equal("RUN_STATE_RUNNING", liste[1]!["runState"]!.GetValue<String>());
        Assert.True(liste[1]!["pinned"]!.GetValue<Boolean>());
        Assert.Equal("2026-11-24T17:54:14Z", liste[1]!["updateTime"]!.GetValue<String>());
        Assert.DoesNotContain("long résumé", publie.ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Quota_publie_par_groupe_et_fenetre()
    {
        var publie = SidecarAntigravity.Quota(Resume(), Maintenant)!;
        var groupes = publie["groups"]!.AsArray();
        Assert.Equal(["Gemini Models", "Claude and GPT models"], groupes.Select(g => g!["name"]!.GetValue<String>()));
        var gemini = groupes[0]!["buckets"]!.AsArray();
        Assert.Equal(0.9785773, gemini.Single(b => b!["window"]!.GetValue<String>() == "5h")!["remaining"]!.GetValue<Double>(), 9);
        Assert.Equal("2026-12-20T10:37:14Z", gemini.Single(b => b!["window"]!.GetValue<String>() == "weekly")!["reset"]!.GetValue<String>());
        var tiers = groupes[1]!["buckets"]!.AsArray();
        Assert.Equal(2, tiers.Count); // fenêtre inconnue (« daily ») écartée
        Assert.Equal(0, tiers.Single(b => b!["window"]!.GetValue<String>() == "5h")!["remaining"]!.GetValue<Double>()); // proto3 omet un 0 : épuisée
        Assert.Null(SidecarAntigravity.Quota(JsonNode.Parse("""{"response":{"groups":[]}}""")!.AsObject(), Maintenant));
        Assert.Null(SidecarAntigravity.Quota(null, Maintenant));
    }

    [Fact]
    public void Boucle_publie_les_deux_fichiers_et_relit_le_quota_a_la_demande_seulement()
    {
        var appels = new List<String>();
        var t = Maintenant;
        JsonObject? Appeler(String service, String methode, JsonObject corps)
        {
            appels.Add(methode);
            return methode == "ListConversations" ? Liste() : Resume();
        }

        SidecarAntigravity.Boucle(this._racine, Appeler, _ => t = t.AddSeconds(3), () => t, CancellationToken.None, tours: 5);
        var dossier = SidecarAntigravity.Dossier(this._racine);
        Assert.True(File.Exists(Path.Combine(dossier, "antigravity-conversations.json")));
        Assert.True(File.Exists(Path.Combine(dossier, "antigravity-quota.json")));
        Assert.Equal(5, appels.Count(a => a == "ListConversations"));
        Assert.Equal(1, appels.Count(a => a == "RetrieveUserQuotaSummary")); // au plus toutes les 10 min

        // Une demande du pad, plus récente que le dernier relevé : relu au tour suivant, passé une minute.
        appels.Clear();
        var demande = Path.Combine(dossier, "antigravity-quota.request");
        File.WriteAllText(demande, "");
        File.SetLastWriteTimeUtc(demande, DateTime.UtcNow.AddYears(1));
        t = t.AddMinutes(2);
        SidecarAntigravity.Boucle(this._racine, Appeler, _ => t = t.AddSeconds(3), () => t, CancellationToken.None, tours: 1);
        Assert.Equal(1, appels.Count(a => a == "RetrieveUserQuotaSummary"));
        Assert.Empty(Directory.EnumerateFiles(dossier, "*.tmp"));
    }

    [Fact]
    public void Echec_d_appel_jamais_fatal()
    {
        var t = Maintenant;
        SidecarAntigravity.Boucle(this._racine, (_, _, _) => throw new HttpRequestException("refus"), _ => t = t.AddSeconds(3), () => t,
            CancellationToken.None, tours: 3);
        Assert.False(File.Exists(Path.Combine(SidecarAntigravity.Dossier(this._racine), "antigravity-conversations.json")));
    }

    // 22/12 : le serveur d'Antigravity disparu sans l'arrêter, le sidecar rappelait toutes les 3 s une adresse morte.
    [Theory]
    [InlineData(System.Net.Sockets.SocketError.ConnectionRefused, 21, 1)] // 1 min de refus, un tour toutes les 3 s ; 1 : relancé aussi par le plugin du Marketplace
    [InlineData(System.Net.Sockets.SocketError.TimedOut, 100, 0)]
    public void Sidecar_arrete_quand_son_serveur_a_disparu(System.Net.Sockets.SocketError erreur, Int32 tours, Int32 code)
    {
        var (t, appels) = (Maintenant, 0);
        var rendu = SidecarAntigravity.Boucle(this._racine, (_, methode, _) =>
            {
                appels += methode == "ListConversations" ? 1 : 0;
                throw new HttpRequestException("échec", new System.Net.Sockets.SocketException((Int32)erreur));
            },
            _ => t = t.AddSeconds(3), () => t, CancellationToken.None, tours: 100);
        Assert.Equal(tours, appels);
        Assert.Equal(code, rendu);
    }

    [Fact]
    public void Un_refus_passager_n_arrete_pas_le_sidecar()
    {
        var (t, appels) = (Maintenant, 0);
        SidecarAntigravity.Boucle(this._racine, (_, _, _) => ++appels % 10 == 0 ? [] : throw new HttpRequestException("refus",
                new System.Net.Sockets.SocketException((Int32)System.Net.Sockets.SocketError.ConnectionRefused)),
            _ => t = t.AddSeconds(3), () => t, CancellationToken.None, tours: 100);
        Assert.True(appels >= 100);
    }

    // 14/12 : le sidecar tenait le hook commun, toute mise à jour était remise et la connexion de Codex échouait. Le
    // programme en cours est mis de côté, le nouveau prend sa place et le sidecar s'arrête pour être relancé dessus.
    [Fact]
    public void Programme_en_cours_remplace_puis_sidecar_arrete()
    {
        var programme = Path.Combine(this._racine, "programme.exe");
        File.Copy(Path.Combine(Environment.SystemDirectory, "PING.EXE"), programme);
        var nouveau = Path.Combine(this._racine, "nouveau.exe");
        File.WriteAllBytes(nouveau, [1, 2, 3]);
        using var enCours = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(programme, "-n 30 127.0.0.1")
            { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
        try
        {
            var remplace = SidecarAntigravity.Remplace(programme)!;
            Assert.False(remplace());
            Assert.ThrowsAny<Exception>(() => File.Copy(nouveau, programme, overwrite: true)); // la cause du 14/12
            Loupedeck.TrinitePlugin.Connecteurs.RemplacerFichier(nouveau, programme, copier: true);
            Assert.Equal([1, 2, 3], File.ReadAllBytes(programme));
            Assert.Single(Directory.EnumerateFiles(this._racine, "programme.exe.nexuskeypad-*.old"));
            Assert.True(remplace());

            var appels = 0;
            var rendu = SidecarAntigravity.Boucle(this._racine, (_, _, _) => { appels++; return []; }, _ => { }, () => Maintenant, CancellationToken.None,
                tours: 3, remplace: remplace);
            Assert.Equal(0, appels);
            Assert.Equal(1, rendu); // un échec : le plugin du Marketplace ne le relance qu'ainsi
        }
        finally
        {
            enCours.Kill();
            enCours.WaitForExit();
        }

        Loupedeck.TrinitePlugin.Connecteurs.NettoyerAnciens(this._racine);
        Assert.Empty(Directory.EnumerateFiles(this._racine, "*.old"));
    }
}
