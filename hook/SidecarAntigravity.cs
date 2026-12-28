// Sidecar d'Antigravity (sidecars.md : lancé et relancé par Antigravity, en principe arrêté avec lui) : ce qu'Antigravity donne
// à ses sidecars, l'adresse de son serveur local et son jeton (ANTIGRAVITY_LS_ADDRESS, ANTIGRAVITY_CSRF_TOKEN), sert
// à lire, par ses interfaces prévues, ce que le pad lisait avant sur son écran par le port de débogage 9227 :
// - la liste des conversations par l'API officielle ConversationService (skill intégrée « conversations ») ;
// - le quota par le résumé que sa page Settings › Models affiche (RetrieveUserQuotaSummary), au même rythme qu'avant.
// Le jeton n'est jamais écrit ni journalisé : seuls les deux fichiers ci-dessous sortent, sans e-mail ni texte de
// conversation au-delà du titre que la barre latérale montre déjà.
//   ~\.nexus\trinite\api\antigravity-conversations.json  {at, conversations:[{id, title, runState, updateTime, pinned}]}
//   ~\.nexus\trinite\api\antigravity-quota.json          {at, groups:[{name, buckets:[{window, remaining, reset}]}]}
// Un fichier antigravity-quota.request plus récent que le dernier relevé (le pad, touche d'utilisation) avance le
// relevé du quota, au plus un par minute.
namespace NexusKeypad.Hook;

using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;

public static class SidecarAntigravity
{
    public static readonly TimeSpan Tour = TimeSpan.FromSeconds(3);
    public static readonly TimeSpan PeriodeQuota = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan QuotaMinimum = TimeSpan.FromMinutes(1);

    // Refus de connexion sans interruption au-delà duquel le serveur local est tenu pour disparu.
    public static readonly TimeSpan ServeurPerdu = TimeSpan.FromMinutes(1);

    public static string Dossier(string racine) => Path.Combine(racine, "api");

    public static int Executer(string racine)
    {
        var adresse = Environment.GetEnvironmentVariable("ANTIGRAVITY_LS_ADDRESS")?.Trim();
        var jeton = Environment.GetEnvironmentVariable("ANTIGRAVITY_CSRF_TOKEN")?.Trim();
        if (string.IsNullOrEmpty(adresse) || string.IsNullOrEmpty(jeton) || adresse.Contains('/', StringComparison.Ordinal))
        {
            Loupedeck.TrinitePlugin.JournalHook.Ecrire("ERROR", "sidecar lancé hors d'Antigravity : adresse ou jeton absent");
            return 2;
        }

        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
        JsonObject? Appeler(string service, string methode, JsonObject corps)
        {
            using var requete = new HttpRequestMessage(HttpMethod.Post, $"http://{adresse}/{service}/{methode}")
            {
                Content = new StringContent(corps.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            requete.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            requete.Headers.Add("Connect-Protocol-Version", "1");
            requete.Headers.Add("x-antigravity-csrf-token", jeton);
            requete.Headers.Add("x-codeium-csrf-token", jeton);
            using var reponse = http.Send(requete);
            if (!reponse.IsSuccessStatusCode)
            {
                throw new HttpRequestException($"{methode} {(int)reponse.StatusCode}");
            }

            using var flux = reponse.Content.ReadAsStream();
            return JsonNode.Parse(flux) as JsonObject;
        }

        return Boucle(racine, Appeler, Thread.Sleep, () => DateTime.UtcNow, CancellationToken.None, remplace: Remplace(Environment.ProcessPath));
    }

    // Vrai quand une mise à jour du pad a mis un nouveau programme à la place de celui qui tourne (l'ancien, renommé à
    // côté, reste chargé) : le sidecar s'arrête alors pour qu'Antigravity le relance sur le nouveau (restart_policy always).
    public static Func<bool>? Remplace(string? programme)
    {
        if (string.IsNullOrEmpty(programme) || !File.Exists(programme))
        {
            return null;
        }

        var date = File.GetLastWriteTimeUtc(programme);
        var taille = new FileInfo(programme).Length;
        return () =>
        {
            var info = new FileInfo(programme);
            return info.Exists && (info.LastWriteTimeUtc != date || info.Length != taille);
        };
    }

    // Boucle sans fin (Antigravity arrête son sidecar) ; injectable pour les tests. Chaque échec est noté une fois par
    // cause, puis à son rétablissement. S'arrête si son programme a été remplacé, ou si le serveur qui l'a lancé a disparu
    // sans l'arrêter : son adresse est figée au lancement, il l'appelait sans fin (22/12, 34 min). Antigravity, s'il vit
    // encore, en relance un avec la nouvelle adresse. Rend alors 1 : le plugin du Marketplace n'est relancé qu'après un échec
    // (restart_policy on-failure).
    public static int Boucle(string racine, Func<string, string, JsonObject, JsonObject?> appeler, Action<TimeSpan> pause,
        Func<DateTime> maintenant, CancellationToken arret, int? tours = null, Func<bool>? remplace = null)
    {
        var dossier = Dossier(racine);
        Directory.CreateDirectory(dossier);
        var dernierQuota = DateTime.MinValue;
        string? erreurConversations = null, erreurQuota = null;
        DateTime? refusDepuis = null;
        JsonObject? Joindre(string service, string methode, JsonObject corps)
        {
            try
            {
                var reponse = appeler(service, methode, corps);
                refusDepuis = null;
                return reponse;
            }
            catch (Exception ex)
            {
                // Un délai dépassé ou une erreur du serveur n'est pas un refus : il est toujours là.
                refusDepuis = ex.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionRefused } ? refusDepuis ?? maintenant() : null;
                throw;
            }
        }

        for (var n = 0; !arret.IsCancellationRequested && (tours is null || n < tours); n++)
        {
            if (remplace?.Invoke() == true)
            {
                Loupedeck.TrinitePlugin.JournalHook.Ecrire("INFO", "sidecar : programme mis à jour, relancé par Antigravity");
                return 1;
            }

            erreurConversations = Essayer("conversations", erreurConversations, () =>
            {
                var reponse = Joindre("product.v1.ConversationService", "ListConversations", new JsonObject { ["pageSize"] = 50 });
                Ecrire(Path.Combine(dossier, "antigravity-conversations.json"), Conversations(reponse, maintenant()));
            });

            var demande = Path.Combine(dossier, "antigravity-quota.request");
            var demandeLe = File.Exists(demande) ? File.GetLastWriteTimeUtc(demande) : DateTime.MinValue;
            var t = maintenant();
            if (t - dernierQuota >= PeriodeQuota || (demandeLe > dernierQuota && t - dernierQuota >= QuotaMinimum))
            {
                dernierQuota = t;
                erreurQuota = Essayer("quota", erreurQuota, () =>
                {
                    var reponse = Joindre("exa.language_server_pb.LanguageServerService", "RetrieveUserQuotaSummary", []);
                    if (Quota(reponse, maintenant()) is { } quota)
                    {
                        Ecrire(Path.Combine(dossier, "antigravity-quota.json"), quota);
                    }
                    else
                    {
                        throw new InvalidDataException("résumé de quota sans groupe");
                    }
                });
            }

            if (maintenant() - refusDepuis >= ServeurPerdu)
            {
                Loupedeck.TrinitePlugin.JournalHook.Ecrire("INFO", "sidecar : serveur d'Antigravity disparu, arrêt");
                return 1;
            }

            pause(Tour);
        }

        return 0;
    }

    private static string? Essayer(string quoi, string? avant, Action action)
    {
        try
        {
            action();
            if (avant is not null)
            {
                Loupedeck.TrinitePlugin.JournalHook.Ecrire("INFO", $"sidecar : lecture {quoi} rétablie");
            }

            return null;
        }
        catch (Exception ex)
        {
            var cause = Loupedeck.TrinitePlugin.JournalHook.Cause(ex);
            if (cause != avant)
            {
                Loupedeck.TrinitePlugin.JournalHook.Ecrire("WARN", $"sidecar : lecture {quoi} impossible : {cause}");
            }

            return cause;
        }
    }

    private static string? Texte(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    // Réponse de ListConversations → ce que le pad montre : identifiant, titre (donné par l'utilisateur, sinon le résumé
    // automatique, comme la barre latérale), état d'exécution, dernière mise à jour, épinglée. Archivées écartées.
    public static JsonObject Conversations(JsonObject? reponse, DateTime maintenant)
    {
        var liste = new JsonArray();
        foreach (var c in (reponse?["conversations"] as JsonArray ?? []).OfType<JsonObject>())
        {
            if (Texte(c["id"]) is not { Length: > 0 and <= 80 } id || (c["annotations"]?["archived"] is JsonValue a && a.TryGetValue<bool>(out var archivee) && archivee))
            {
                continue;
            }

            var titre = Texte(c["annotations"]?["title"]) is { Length: > 0 } t ? t : Texte(c["state"]?["summary"]) ?? "";
            liste.Add((JsonNode)new JsonObject
            {
                ["id"] = id,
                ["title"] = titre.Length > 200 ? titre[..200] : titre,
                ["runState"] = Texte(c["state"]?["runState"]) ?? "",
                ["updateTime"] = Texte(c["state"]?["updateTime"]) ?? Texte(c["metadata"]?["createTime"]),
                ["pinned"] = c["annotations"]?["pinned"] is JsonValue p && p.TryGetValue<bool>(out var epinglee) && epinglee,
            });
        }

        return new JsonObject { ["at"] = Horodatage(maintenant), ["conversations"] = liste };
    }

    // Réponse de RetrieveUserQuotaSummary → groupes de modèles et fenêtres (5h, weekly) : part restante et remise à zéro.
    // Null si aucun groupe lisible.
    public static JsonObject? Quota(JsonObject? reponse, DateTime maintenant)
    {
        var groupes = new JsonArray();
        foreach (var g in ((reponse?["response"] ?? reponse)?["groups"] as JsonArray ?? []).OfType<JsonObject>())
        {
            var fenetres = new JsonArray();
            foreach (var b in (g["buckets"] as JsonArray ?? []).OfType<JsonObject>())
            {
                var fenetre = Texte(b["window"]);
                if (fenetre is not ("5h" or "weekly"))
                {
                    continue;
                }

                // JSON de proto3 : un champ à 0 est omis, donc une part absente est une fenêtre épuisée (une fenêtre
                // pleine s'écrit « remainingFraction »: 1). Une part illisible ou hors de [0, 1] : fenêtre ignorée.
                double reste;
                if (b["remainingFraction"] is null)
                {
                    reste = 0;
                }
                else if (b["remainingFraction"] is not JsonValue r || !r.TryGetValue(out reste) || reste is < 0 or > 1)
                {
                    continue;
                }

                fenetres.Add((JsonNode)new JsonObject { ["window"] = fenetre, ["remaining"] = reste, ["reset"] = Texte(b["resetTime"]) });
            }

            if (fenetres.Count > 0)
            {
                groupes.Add((JsonNode)new JsonObject { ["name"] = Texte(g["displayName"]) ?? "", ["buckets"] = fenetres });
            }
        }

        return groupes.Count == 0 ? null : new JsonObject { ["at"] = Horodatage(maintenant), ["groups"] = groupes };
    }

    private static string Horodatage(DateTime t) => t.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    private static void Ecrire(string fichier, JsonObject contenu)
    {
        var temporaire = fichier + "." + Environment.ProcessId.ToString(CultureInfo.InvariantCulture) + ".tmp";
        File.WriteAllText(temporaire, contenu.ToJsonString(), new UTF8Encoding(false));
        Loupedeck.TrinitePlugin.JournalHook.Remplacer(temporaire, fichier);
    }
}
