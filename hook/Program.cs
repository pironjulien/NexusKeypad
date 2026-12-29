// Note l'état d'une IA de la Trinité pour le pad (appelé par les hooks de Claude et d'Antigravity), sans Python.
//
// Usage : nexuskeypad-hook <agent> <evenement>   (le JSON du hook arrive sur stdin)
// Règles tenues cas par cas par tests/Hook (ExecutableTests) (relevées sur etat.py, la version Python d'origine) : écrit
// %USERPROFILE%\.nexus\trinite\<agent>\<session>.json = {"state", "at", "event"} sous un verrou par session, sans jamais
// remplacer un état noté par un événement parti après lui (la liste des sous-agents Claude en arrière-plan, « agents »,
// suit pourtant chaque événement) ; rend « {} » sur stdout (« {"decision": "allow"} » au
// PreToolUse d'Antigravity, qui refuse l'outil sans décision) ; ne lève jamais.
namespace NexusKeypad.Hook;

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

public static class Program
{
    private static readonly string Racine = Path.Combine(
        Environment.GetEnvironmentVariable("USERPROFILE") ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        ".nexus", "trinite");

    // Outils qui posent une question à l'utilisateur : le tour s'arrête sur lui (Claude, Antigravity).
    private static readonly HashSet<string> Questions = ["AskUserQuestion", "ask_question"];
    private static readonly string[] MotsDeLimite = ["rate limit", "rate_limit", "quota", "resource_exhausted", "429", "usage limit", "capacity"];

    // Boîte de fin de tour de l'appli : une question si « ask » est rempli.
    internal const string Choix = "mcp__ccd_turn__wrap_up";

    public static int Main(string[] args)
    {
        // Échecs du hook dans ~\.nexus\trinite\logs\hook.log (JournalHook), précédés de l'agent et de l'événement.
        Loupedeck.TrinitePlugin.JournalHook.Actif = true;
        Loupedeck.TrinitePlugin.JournalHook.Contexte = string.Join(' ', args.Take(2).Select(Loupedeck.TrinitePlugin.JournalHook.Nettoyer));
        try
        {
            if (args is ["connecteur", ..])
            {
                Loupedeck.TrinitePlugin.Connecteurs.Initialiser(Environment.ProcessPath!);
                return Loupedeck.TrinitePlugin.Connecteurs.Executer(args);
            }

            // Outils de get.ps1 (installation sans Python) : retrait des états en direct, pose ou retrait des touches.
            switch (args)
            {
                case ["--remove"]:
                    // hooks du pad et mod du quota, sans question (le retrait a été demandé)
                    Loupedeck.TrinitePlugin.Connecteurs.Initialiser(Environment.ProcessPath!);
                    return Loupedeck.TrinitePlugin.Connecteurs.RetirerInstallations()
                        && Loupedeck.TrinitePlugin.EtatsEnDirect.Appliquer(null, pose: false) ? 0 : 1;
                case ["keys", var profil, var plugin]:
                    return Touches.Executer(profil, plugin, retirer: false);
                case ["keys", var profil, var plugin, "--remove"]:
                    return Touches.Executer(profil, plugin, retirer: true);
                case ["--play-note", var note] when note is "claude" or "antigravity":
                    // Processus bref, sans fenêtre : le hook appelant a déjà rendu sa réponse JSON.
                    Son.Jouer(note);
                    return 0;
                case ["sidecar", "antigravity"]:
                    // Lancé et arrêté par Antigravity (sidecar du plugin nexus-keypad) : ne rend jamais la main seul.
                    return SidecarAntigravity.Executer(Racine);
                case ["logi-garder-allume", var journal]:
                    // Lancé par le plugin, par WMI, à l'extinction de l'écran (GarderAllume.cs).
                    return GarderAllume.Executer(journal);
            }

            var debut = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
            if (args.Length < 2)
            {
                Console.Out.Write("{}\n");
                return 0;
            }

            var (agent, evenement) = (args[0], args[1]);
            JsonObject charge;
            try
            {
                using var entree = Console.OpenStandardInput();
                using var lecteur = new StreamReader(entree, new UTF8Encoding(false));
                var texte = lecteur.ReadToEnd();
                charge = JsonNode.Parse(string.IsNullOrWhiteSpace(texte) ? "{}" : texte) as JsonObject ?? [];
            }
            catch (Exception ex)
            {
                charge = [];
                Loupedeck.TrinitePlugin.JournalHook.Ecrire("WARN", "entrée du hook illisible, lue vide : " + Loupedeck.TrinitePlugin.JournalHook.Cause(ex));
            }

            // Antigravity : son PreToolUse exige une décision (sans « allow », l'outil est REFUSÉ). Ailleurs, « {} ».
            Console.Out.Write(agent == "antigravity" && evenement == "PreToolUse" ? "{\"decision\": \"allow\"}\n" : "{}\n");
            Console.Out.Flush();
            if (!Loupedeck.TrinitePlugin.Connecteurs.EvenementsActifs(agent, out var echec))
            {
                if (echec is not null)
                {
                    Loupedeck.TrinitePlugin.JournalHook.Ecrire("WARN", "réglages de l'IA illisibles, événement perdu : " + Loupedeck.TrinitePlugin.JournalHook.Cause(echec));
                }

                return 0;
            }

            if (agent == "codex")
            {
                Codex.Noter(evenement, charge, debut, Racine);
                return 0;
            }

            var noter = Noter(agent, evenement, charge, debut, null, out var raison);
            Accuser(agent, Session(charge), evenement, debut, raison);
            if (noter && Son.AppartientAuPlugin(agent))
            {
                Son.Demander(agent);
            }
        }
        catch (Exception ex)
        {
            // un hook ne doit jamais gêner l'agent : l'échec est seulement noté
            Loupedeck.TrinitePlugin.JournalHook.Ecrire("ERROR", "hook interrompu : " + Loupedeck.TrinitePlugin.JournalHook.Cause(ex));
        }

        return 0;
    }

    // Accusé passif du dernier événement reçu par session, comme celui de Codex (Codex.Noter) :
    // diagnostics\<agent>\<session>.json = {schema, event, at, published, reason}. Il distingue un hook absent d'un événement
    // reçu mais ignoré, sans rien garder du prompt, des arguments ni de la réponse. Claude et Antigravity seulement.
    public static void Accuser(string agent, string session, string evenement, double debut, string raison, string? racine = null)
    {
        if (agent is not ("claude" or "antigravity"))
        {
            return;
        }

        try
        {
            var dossier = Path.Combine(racine ?? Racine, "diagnostics", agent);
            Directory.CreateDirectory(dossier);
            var diagnostic = new JsonObject
            {
                ["schema"] = 1, ["event"] = Loupedeck.TrinitePlugin.JournalHook.Nettoyer(evenement), ["at"] = debut,
                ["published"] = raison == "state_written", ["reason"] = raison,
            };
            var fichier = Path.Combine(dossier, session + ".json");
            var temporaire = fichier + "." + Environment.ProcessId + ".tmp";
            try
            {
                File.WriteAllText(temporaire, diagnostic.ToJsonString(), new UTF8Encoding(false));
                Loupedeck.TrinitePlugin.JournalHook.Remplacer(temporaire, fichier);
            }
            finally
            {
                if (File.Exists(temporaire))
                {
                    File.Delete(temporaire);
                }
            }
        }
        catch (Exception ex)
        {
            Loupedeck.TrinitePlugin.JournalHook.Ecrire("WARN", "accusé de session non écrit : " + Loupedeck.TrinitePlugin.JournalHook.Cause(ex));
        }
    }

    // Nom du fichier d'une session : l'identifiant fourni, réduit aux lettres, chiffres, « - » et « _ » (80 au plus).
    public static string Session(JsonObject charge)
    {
        var brut = Texte(charge["session_id"], charge["conversationId"], charge["cascadeId"]);
        var session = new string((brut.Length > 0 ? brut : "defaut").Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        session = session.Length > 80 ? session[..80] : session;
        return session.Length == 0 ? "defaut" : session;
    }

    // Vrai au sens de Python : ni absent, ni vide, ni zéro, ni faux.
    private static bool Vrai(JsonNode? n) => n switch
    {
        null => false,
        JsonObject o => o.Count > 0,
        JsonArray a => a.Count > 0,
        JsonValue v when v.TryGetValue<bool>(out var b) => b,
        JsonValue v when v.TryGetValue<string>(out var s) => s.Length > 0,
        JsonValue v when v.TryGetValue<double>(out var d) => d != 0,
        _ => true,
    };

    // « a or b or … » de Python, en texte (« str() » d'une valeur non textuelle).
    internal static string Texte(params JsonNode?[] noeuds)
    {
        foreach (var n in noeuds)
        {
            if (Vrai(n))
            {
                return n is JsonValue v && v.TryGetValue<string>(out var s) ? s : n!.ToJsonString();
            }
        }

        return "";
    }

    internal static JsonObject Objet(JsonNode? n) => n as JsonObject ?? [];

    internal static string Outil(JsonObject charge) => Texte(charge["tool_name"], Objet(charge["toolCall"])["name"]);

    // Texte du dernier message de l'assistant dans le journal du tour (fin du fichier seulement). Claude : lignes
    // {"type": "assistant", "message": {...}} ; Antigravity : {"type": "PLANNER_RESPONSE", "content": ...}, son
    // transcriptPath pouvant être un dossier de morceaux (le plus récent fait foi).
    // Avec l'uuid de la ligne (Claude) : le résumé de fin de tour que l'appli écrit ensuite dans sa fiche
    // (postTurnSummary.summarizes_uuid) se rattache ainsi à ce tour-ci, jamais à un ancien.
    public static (string Texte, string Id) DerniereReponseEtId(string journal)
    {
        if (string.IsNullOrEmpty(journal))
        {
            return ("", "");
        }

        var chemin = journal;
        if (Directory.Exists(chemin))
        {
            chemin = new DirectoryInfo(chemin).EnumerateFiles("*.jsonl", SearchOption.AllDirectories)
                .OrderBy(f => f.LastWriteTimeUtc).LastOrDefault()?.FullName;
            if (chemin is null)
            {
                return ("", "");
            }
        }

        string[] lignes;
        try
        {
            using var f = new FileStream(chemin, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            f.Seek(Math.Max(0, f.Length - 256 * 1024), SeekOrigin.Begin);
            using var lecteur = new StreamReader(f, new UTF8Encoding(false, false));
            lignes = lecteur.ReadToEnd().Split(["\r\n", "\n", "\r"], StringSplitOptions.None);
        }
        catch (Exception)
        {
            return ("", "");
        }

        for (var i = lignes.Length - 1; i >= 0; i--)
        {
            JsonObject entree;
            try
            {
                if (JsonNode.Parse(lignes[i]) is not JsonObject o)
                {
                    continue;
                }

                entree = o;
            }
            catch (Exception)
            {
                continue;
            }

            var type = Texte(entree["type"]);
            if (type == "PLANNER_RESPONSE" && Vrai(entree["content"]))
            {
                return (Texte(entree["content"]).Trim(), "");
            }

            var message = Objet(entree["message"]);
            if (type != "assistant" || Texte(message["role"]) != "assistant")
            {
                continue;
            }

            var textes = (message["content"] as JsonArray ?? [])
                .OfType<JsonObject>()
                .Where(b => Texte(b["type"]) == "text")
                .Select(b => Texte(b["text"]))
                .ToList();
            if (textes.Count > 0)
            {
                return (textes[^1].Trim(), Texte(entree["uuid"]));
            }
        }

        return ("", "");
    }

    // Fin de tour d'Antigravity en échec (terminationReason, error du Stop, doc des hooks 2.28) : limite d'usage ou
    // erreur ; null pour une fin normale.
    public static string? EchecAntigravity(JsonObject charge)
    {
        var raison = Texte(charge["terminationReason"]);
        var erreur = Texte(charge["error"]);
        if (erreur.Length == 0 && !raison.Contains("error", StringComparison.OrdinalIgnoreCase)
            && !raison.Contains("max_steps", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var texte = (raison + " " + erreur).ToLowerInvariant();
        return MotsDeLimite
            .Any(m => texte.Contains(m, StringComparison.Ordinal)) ? "limit" : "error";
    }

    // Session Claude lancée par une autre session (sa fiche porte « spawnedFrom ») : elle travaille pour Claude, qui rend
    // compte à l'utilisateur ; ses fins de tour ne le préviennent pas.
    private static bool LanceeParUneSession(string session)
    {
        if (string.IsNullOrEmpty(session))
        {
            return false;
        }

        var racine = new DirectoryInfo(Path.Combine(Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "", "Claude-Data"));
        if (!racine.Exists)
        {
            return false;
        }

        foreach (var compte in racine.EnumerateDirectories())
        {
            var sessions = new DirectoryInfo(Path.Combine(compte.FullName, "claude-code-sessions"));
            if (!sessions.Exists)
            {
                continue;
            }

            foreach (var fiche in sessions.EnumerateFiles("local_*.json", SearchOption.AllDirectories))
            {
                string texte;
                try
                {
                    texte = Loupedeck.TrinitePlugin.Connecteurs.LireTexte(fiche.FullName);
                }
                catch (Exception)
                {
                    continue;
                }

                if (!texte.Contains(session, StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    if (JsonNode.Parse(texte) is JsonObject donnees && Texte(donnees["cliSessionId"]) == session)
                    {
                        return Vrai(donnees["spawnedFrom"]);
                    }
                }
                catch (Exception)
                {
                }
            }
        }

        return false;
    }

    public static string? EtatPour(string evenement, JsonObject charge, JsonObject precedent) =>
        EtatPour(evenement, charge, precedent, out _);

    // reponse : uuid de la dernière réponse lue au Stop (Claude), sinon vide.
    public static string? EtatPour(string evenement, JsonObject charge, JsonObject precedent, out string reponse)
    {
        reponse = "";
        switch (evenement)
        {
            case "Notification":
            {
                var genre = Texte(charge["notification_type"]);
                var message = Texte(charge["message"]).ToLowerInvariant();
                if (genre is "agent_needs_input" or "elicitation_dialog")
                {
                    return "wait"; // un agent ou un serveur MCP attend une réponse (types de Claude Code 2.1.30x)
                }

                return genre == "permission_prompt" || message.Contains("permission", StringComparison.Ordinal) ? "perm" : null;
            }
            case "PermissionRequest":
                // la boîte d'autorisation s'affiche (hook officiel, avant toute notification) ; une question en passe aussi par là,
                // déjà notée par son PreToolUse, et sa réponse change ses paramètres
                return Questions.Contains(Outil(charge)) ? null : "perm";
            case "Elicitation":
                return "wait"; // un serveur MCP pose une question
            case "ElicitationResult":
                return "run";
            case "PreToolUse":
            {
                var outil = Outil(charge);
                if (Questions.Contains(outil))
                {
                    return "wait";
                }

                return outil == Choix && Vrai(Objet(charge["tool_input"])["ask"]) ? "ask" : "run";
            }
            case "PostToolUse" or "PostToolUseFailure":
                // la boîte de fin pose sa question : « ask » doit tenir jusqu'au Stop, même si cet événement s'écrit avant son
                // PreToolUse (hooks en arrière-plan, à quelques millisecondes l'un de l'autre)
                return Outil(charge) != Choix ? "run" : Texte(precedent["state"]) == "ask" ? null
                    : evenement == "PostToolUse" && Vrai(Objet(charge["tool_input"])["ask"]) ? "ask" : "run";
            case "UserPromptSubmit" or "PreInvocation" or "PostInvocation":
                return "run";
            case "Interrupt":
                return "repos"; // Claude : tour arrêté (Échap, refus, retour arrière), pas une tâche terminée
            case "StopFailure":
            {
                var erreur = Texte(charge["error"], charge["error_type"]);
                return erreur is "rate_limit" or "billing_error" ? "limit" : "error";
            }
            case "Stop":
            {
                if (charge["fullyIdle"] is JsonValue idle && idle.TryGetValue<bool>(out var b) && !b)
                {
                    return "bg"; // Antigravity : fin de tour, un sous-agent travaille encore pour lui (« en fond »)
                }

                if (Texte(charge["terminationReason"]) == "USER_CANCELED")
                {
                    return "repos"; // une annulation n'est pas une tâche terminée
                }

                if (Texte(precedent["event"]) == "Stop" && Texte(precedent["state"]) == "repos")
                {
                    return "repos"; // un doublon ne transforme pas une annulation en réussite
                }

                if (LanceeParUneSession(Texte(charge["session_id"])))
                {
                    return "repos";
                }

                if (EchecAntigravity(charge) is { } echec)
                {
                    return echec;
                }

                var (texte, id) = DerniereReponseEtId(Texte(charge["transcript_path"], charge["transcriptPath"]));
                reponse = id;
                if (Texte(precedent["state"]) is "ask" or "wait")
                {
                    return "wait";
                }

                // Claude Code donne la réponse finale au Stop (last_assistant_message, plus sûr qu'un journal en retard).
                if (Texte(charge["last_assistant_message"]) is { Length: > 0 } finale)
                {
                    texte = finale.Trim();
                }

                return texte.TrimEnd('*', '_', ' ', ')', '»', '"', '\'').EndsWith('?') ? "wait" : "done";
            }
            default:
                return null;
        }
    }

    internal static double Nombre(JsonNode? n) =>
        n is JsonValue v && v.TryGetValue<double>(out var d) ? d : 0;

    // Sous-agents Claude lancés en arrière-plan (outil Agent, « Task » de son ancien nom, run_in_background ou lancement
    // asynchrone dans sa réponse) : Claude peut finir son tour pendant qu'ils travaillent. Tenus par session dans
    // « agents » (id → départ), recopiés à chaque écriture. Le PreToolUse ne connaît que l'appel (« tool:<tool_use_id> »),
    // remplacé au PostToolUse par l'agentId que SubagentStop rend ensuite (agent_id). Un agent jamais vu finir s'efface
    // après 2 h, l'âge où le pad ne croit plus un « run ».
    private static readonly HashSet<string> OutilsAgent = ["Agent", "Task"];

    private const double DureeAgent = 2 * 3600;

    // Une demande attend l'utilisateur trois jours au plus, comme sur le pad (Observateur.Fenetre).
    private const double DureeDemande = 3 * 24 * 3600;

    internal static string IdAgent(string id) => id.StartsWith("agent-", StringComparison.Ordinal) ? id["agent-".Length..] : id;

    // Textes d'une réponse d'outil (objet, tableau de blocs ou texte), mis bout à bout.
    private static void Textes(JsonNode? n, StringBuilder sortie)
    {
        switch (n)
        {
            case JsonObject o:
                foreach (var (_, v) in o)
                {
                    Textes(v, sortie);
                }

                break;
            case JsonArray a:
                foreach (var v in a)
                {
                    Textes(v, sortie);
                }

                break;
            case JsonValue v when v.TryGetValue<string>(out var s):
                sortie.Append(s).Append('\n');
                break;
        }
    }

    // Réponse de l'outil Agent : lancement en arrière-plan ? et son agentId. Forme relevée dans les journaux de Claude
    // Code : {"isAsync": true, "status": "async_launched", "agentId": "…"} ; en texte : « Async agent launched
    // successfully. … agentId: … ».
    private static (bool Lance, string? Id) Lancement(JsonNode? reponse)
    {
        var o = Objet(reponse);
        var lance = Texte(o["status"]) == "async_launched" || (o["isAsync"] is JsonValue a && a.TryGetValue<bool>(out var b) && b);
        var id = Texte(o["agentId"]);
        var texte = new StringBuilder();
        Textes(reponse, texte);
        var t = texte.ToString();
        lance = lance || t.Contains("Async agent launched", StringComparison.OrdinalIgnoreCase);
        if (id.Length == 0 && t.IndexOf("agentId:", StringComparison.Ordinal) is var i and >= 0)
        {
            id = new string(t[(i + "agentId:".Length)..].TrimStart().TakeWhile(c => char.IsLetterOrDigit(c) || c is '-' or '_').ToArray());
        }

        return (lance, id.Length > 0 ? IdAgent(id) : null);
    }

    // Changement de la liste des sous-agents en arrière-plan qu'apporte un événement Claude : clés retirées, clé ajoutée.
    public static (string[] Retires, string? Ajoute) AgentsArrierePlan(string evenement, JsonObject charge)
    {
        if (evenement == "SubagentStop")
        {
            var id = Texte(charge["agent_id"]);
            if (id.Length == 0)
            {
                id = Path.GetFileNameWithoutExtension(Texte(charge["agent_transcript_path"]));
                id = id.StartsWith("agent-", StringComparison.Ordinal) ? id : "";
            }

            return (id.Length > 0 ? [IdAgent(id)] : [], null);
        }

        if (evenement == "PostToolUse" && Outil(charge) == "TaskStop")
        {
            // Sous-agent arrêté par Claude : sa demande part avec lui, qu'un SubagentStop suive ou non.
            var arrete = IdAgent(Texte(Objet(charge["tool_response"])["task_id"], Objet(charge["tool_input"])["task_id"]));
            return (arrete.Length > 0 ? [arrete] : [], null);
        }

        if (evenement is not ("PreToolUse" or "PostToolUse" or "PostToolUseFailure") || !OutilsAgent.Contains(Outil(charge)))
        {
            return ([], null);
        }

        var appel = Texte(charge["tool_use_id"]);
        string[] cleAppel = appel.Length > 0 ? ["tool:" + appel] : [];
        var demande = Objet(charge["tool_input"])["run_in_background"] is JsonValue v && v.TryGetValue<bool>(out var fond) && fond;
        switch (evenement)
        {
            case "PreToolUse":
                return ([], demande && cleAppel.Length > 0 ? cleAppel[0] : null);
            case "PostToolUseFailure":
                return (cleAppel, null);
            default:
            {
                var (lance, id) = Lancement(charge["tool_response"]);
                if (!lance && !demande)
                {
                    return (cleAppel, null); // sous-agent au premier plan : il a fini avec son outil
                }

                return id is null ? ([], cleAppel.Length > 0 ? cleAppel[0] : null) : (cleAppel, id);
            }
        }
    }

    // Tâches que Claude a lancées en arrière-plan (commande run_in_background) et dont le journal n'a pas encore noté la
    // fin : à leur fin, l'appli le réveille (<task-notification>), il n'a donc pas fini son travail. Lancement : réponse
    // d'outil « Command running in background with ID: <id> » ; fin : <task-id><id></task-id> d'une notification (file
    // d'attente ou message), quel que soit son statut. Seules les lignes de ces deux formes comptent (pas le texte d'une
    // commande qui citerait ces mots) ; un lancement de plus de 2 h ne compte plus, comme un « run » (08/11).
    private const string MarqueLancement = "Command running in background with ID: ";

    public static int TachesEnFond(string journal, DateTimeOffset maintenant)
    {
        if (string.IsNullOrEmpty(journal) || !File.Exists(journal))
        {
            return 0;
        }

        var lancees = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        var finies = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            using var flux = new FileStream(journal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var lecteur = new StreamReader(flux, new UTF8Encoding(false));
            while (lecteur.ReadLine() is { } ligne)
            {
                var lancement = ligne.Contains(MarqueLancement, StringComparison.Ordinal);
                // « task-id » seul : un journal peut échapper les chevrons (<), lus ensuite par le parseur JSON.
                if (!lancement && !ligne.Contains("task-id", StringComparison.Ordinal))
                {
                    continue;
                }

                // Une ligne illisible (la dernière, encore en cours d'écriture au Stop) ne vaut que pour elle : elle
                // faisait rendre 0 pour tout le journal, et un tour « en fond » passait pour fini, note comprise.
                JsonObject o;
                try
                {
                    if (JsonNode.Parse(ligne) is not JsonObject lu)
                    {
                        continue;
                    }

                    o = lu;
                }
                catch (JsonException)
                {
                    continue;
                }

                var type = Texte(o["type"]);
                if (type == "queue-operation")
                {
                    NoterFins(Texte(o["content"]), finies);
                    continue;
                }

                if (type != "user" || Objet(o["message"])["content"] is not { } contenu)
                {
                    continue;
                }

                if (contenu is JsonValue)
                {
                    NoterFins(Texte(contenu), finies);
                    continue;
                }

                if (contenu is not JsonArray blocs)
                {
                    continue;
                }

                var quand = DateTimeOffset.TryParse(Texte(o["timestamp"]), out var t) ? t : maintenant;
                foreach (var bloc in blocs.OfType<JsonObject>())
                {
                    var genre = Texte(bloc["type"]);
                    if (genre == "text")
                    {
                        NoterFins(Texte(bloc["text"]), finies); // notification jointe à un message
                        continue;
                    }

                    if (genre != "tool_result" || !lancement)
                    {
                        continue; // une réponse d'outil qui cite <task-id> n'est pas une fin
                    }

                    var texte = new StringBuilder();
                    Textes(bloc["content"], texte);
                    var s = texte.ToString();
                    if (s.StartsWith(MarqueLancement, StringComparison.Ordinal))
                    {
                        var id = new string(s[MarqueLancement.Length..].TakeWhile(char.IsLetterOrDigit).ToArray());
                        if (id.Length > 0)
                        {
                            lancees[id] = quand;
                        }
                    }
                }
            }
        }
        catch (Exception)
        {
            return 0; // journal illisible : rien n'est supposé en cours
        }

        return lancees.Count(l => !finies.Contains(l.Key) && maintenant - l.Value < TimeSpan.FromHours(2));
    }

    private static void NoterFins(string texte, HashSet<string> finies)
    {
        var i = 0;
        while ((i = texte.IndexOf("<task-id>", i, StringComparison.Ordinal)) >= 0)
        {
            i += "<task-id>".Length;
            var fin = texte.IndexOf("</task-id>", i, StringComparison.Ordinal);
            if (fin < 0)
            {
                return;
            }

            finies.Add(texte[i..fin].Trim());
        }
    }

    // Refus d'accès de suite admis avant de le croire durable (dossier interdit) : 1 s, un hook d'Antigravity étant attendu.
    public const int RefusVerrou = 50;

    // Les applis coupent un hook à 10 s : l'attente finit avant, pour que l'événement perdu soit au moins noté.
    public static readonly TimeSpan AttenteVerrou = TimeSpan.FromSeconds(8);

    public static FileStream OuvrirVerrou(string chemin) =>
        new(chemin, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);

    // Verrou d'une session : fichier tenu ouvert par un seul appel à la fois et supprimé à sa fermeture. Windows le rend
    // lui-même quand l'appel se termine, même tué : un fichier resté là ne bloque personne, et aucun âge n'est à deviner
    // (jusqu'à la 1.12.2, l'existence du fichier valait verrou ; un appel tué bloquait sa session 30 s). Pendant la
    // suppression, l'ouverture est refusée un instant par « accès refusé » : réessayée comme un verrou pris (16/12 et
    // 18/12) ; durable, le refus part au journal avec son chemin. Null : encore pris après l'attente. ouvrir, pause et
    // attente : posés par les tests.
    public static FileStream? PrendreVerrou(string verrou, Func<string, FileStream>? ouvrir = null, Action<int>? pause = null, TimeSpan? attente = null)
    {
        var chrono = System.Diagnostics.Stopwatch.StartNew();
        var refus = 0;
        while (true)
        {
            try
            {
                return (ouvrir ?? OuvrirVerrou)(verrou);
            }
            catch (UnauthorizedAccessException ex)
            {
                if (++refus >= RefusVerrou)
                {
                    ex.Data[Loupedeck.TrinitePlugin.JournalHook.CleChemin] = verrou;
                    throw;
                }
            }
            catch (IOException)
            {
                refus = 0;
            }

            if (chrono.Elapsed >= (attente ?? AttenteVerrou))
            {
                return null;
            }

            (pause ?? Thread.Sleep)(20);
        }
    }

    // Âge en secondes où l'outil d'un sous-agent rafraîchit encore la date de la touche (« at », comparée au bord de tour noté
    // par l'appli) et son propre signe de vie (compté en heures).
    private const double FraicheurTouche = 2;
    private const double FraicheurAgent = 60;

    // L'outil d'un sous-agent Claude ne change rien à l'état noté : lu sans verrou, l'événement s'arrête là. Une trentaine de
    // sous-agents partagent le verrou de leur conversation ; à près de 30 événements par seconde, certains attendaient 8 s et
    // étaient perdus (28/12). Une réponse d'outil se note toujours (« closed » écarte une autorisation écrite en retard), sauf si
    // la fin de son lot, déjà notée, vaut pour elle. Au moindre doute, fichier illisible compris : non, le verrou décide.
    private static bool SansEffet(string evenement, JsonObject charge, double debut, string fichier)
    {
        var acteur = Attentes.Acteur(charge);
        var outil = Outil(charge);
        if (acteur == Attentes.Conversation || evenement is not ("PreToolUse" or "PostToolUse" or "PostToolUseFailure")
            || outil is Choix or "TaskStop" || OutilsAgent.Contains(outil) || EtatPour(evenement, charge, []) != "run")
        {
            return false;
        }

        JsonObject note;
        try
        {
            // Lu d'un coup et refermé avant l'analyse : même en partage complet, un lecteur fait refuser le remplacement du
            // fichier tant qu'il le tient (réessayé, JournalHook.Remplacer).
            note = JsonNode.Parse(Loupedeck.TrinitePlugin.Connecteurs.LireTexte(fichier)) as JsonObject ?? [];
        }
        catch (Exception)
        {
            return false;
        }

        var agents = Objet(note["agents"]);
        if ((evenement != "PreToolUse" && Nombre(Objet(note["closed"])[acteur]) < debut)
            || (agents[acteur] is { } signe && debut - Nombre(signe) >= FraicheurAgent))
        {
            return false;
        }

        var attentes = (JsonObject)Objet(note["pending"]).DeepClone();
        Attentes.Suivre(attentes, evenement, charge, "run", agents, debut);
        if (!JsonNode.DeepEquals(attentes, Objet(note["pending"])))
        {
            return false; // il répond à une demande
        }

        return Attentes.Premiere(attentes) is { } premiere
            ? Texte(note["state"]) == premiere.Etat && Nombre(note["at"]) == premiere.At
            : Texte(note["state"]) == "run" && debut - Nombre(note["at"]) < FraicheurTouche;
    }

    // Écrit l'état sous son verrou ; ignore un événement parti avant celui déjà noté. Renvoie true uniquement
    // lorsqu'un nouveau Stop terminal Claude/AGY justifie sa note. La lecture/écriture seule ne joue aucun son.
    public static bool Noter(string agent, string evenement, JsonObject charge, double debut, string? racine = null) =>
        Noter(agent, evenement, charge, debut, racine, out _);

    // raison : state_written (état écrit), lock_busy (verrou de session encore pris après l'attente), older_event (un
    // événement parti après lui a déjà écrit) ou unchanged (rien à changer), pour l'accusé de session.
    public static bool Noter(string agent, string evenement, JsonObject charge, double debut, string? racine, out string raison)
    {
        raison = "unchanged";
        var dossier = Path.Combine(racine ?? Racine, agent);
        Directory.CreateDirectory(dossier);
        var brut = Texte(charge["session_id"], charge["conversationId"], charge["cascadeId"]);
        var session = Session(charge);

        var fichier = Path.Combine(dossier, session + ".json");
        var verrou = Path.Combine(dossier, session + ".lock");
        if (agent == "claude" && SansEffet(evenement, charge, debut, fichier))
        {
            return false;
        }

        var tenu = PrendreVerrou(verrou);
        if (tenu is null)
        {
            raison = "lock_busy";
            Loupedeck.TrinitePlugin.JournalHook.Ecrire("WARN", $"verrou de session pris depuis {AttenteVerrou.TotalSeconds:0} s : événement perdu");
            return false;
        }

        try
        {
            JsonObject precedent;
            try
            {
                precedent = JsonNode.Parse(File.ReadAllText(fichier, Encoding.UTF8)) as JsonObject ?? [];
            }
            catch (Exception)
            {
                precedent = [];
            }

            // Sous-agents en arrière-plan : la liste suit chaque événement, même parti avant l'état noté (elle ne fait
            // qu'ajouter ou retirer des agents) ; l'état, lui, n'est jamais remplacé par un événement plus ancien.
            var anciens = Objet(precedent["agents"]);
            var agents = new JsonObject();
            // Demandes en attente (Attentes.cs) : Claude seulement. Un sous-agent qui attend l'utilisateur ne donne plus signe :
            // il reste suivi aussi longtemps que sa demande.
            var attentes = agent == "claude" ? (JsonObject)Objet(precedent["pending"]).DeepClone() : [];
            var demandeurs = Attentes.Demandeurs(attentes);
            foreach (var (cle, quand) in anciens)
            {
                if (debut - Nombre(quand) < (demandeurs.Contains(cle) ? DureeDemande : DureeAgent))
                {
                    agents[cle] = agent == "claude" && cle == Attentes.Acteur(charge) ? Math.Max(debut, Nombre(quand)) : Nombre(quand); // dernier signe de vie
                }
            }

            var (retires, ajoute) = agent == "claude" ? AgentsArrierePlan(evenement, charge) : ([], null);
            foreach (var cle in retires)
            {
                agents.Remove(cle);
                if (cle != Attentes.Conversation)
                {
                    Attentes.Oublier(attentes, cle);
                }
            }

            if (agent == "claude" && Attentes.SousAgentsFinis(evenement, charge))
            {
                foreach (var demandeur in Attentes.Demandeurs(attentes).Where(d => d != Attentes.Conversation))
                {
                    Attentes.Oublier(attentes, demandeur);
                }

                agents.Clear();
            }

            if (agent == "claude" && evenement is "Stop" or "StopFailure" or "UserPromptSubmit")
            {                // Un appel d'Agent noté par son PreToolUse après sa réponse (hooks dans le désordre) restait suivi 2 h : au
                // bout du tour, tous les appels ont leur réponse et les sous-agents leur identifiant.
                foreach (var cle in agents.Select(a => a.Key).Where(c => c.StartsWith("tool:", StringComparison.Ordinal)).ToList())
                {
                    agents.Remove(cle);
                }

                // Le tour finit et un sous-agent attend encore : il travaille en arrière-plan, même lancé autrement que par
                // l'outil Agent (workflow, message à un agent fini).
                foreach (var demandeur in Attentes.Demandeurs(attentes).Where(d => d != Attentes.Conversation && !agents.ContainsKey(d)))
                {
                    agents[demandeur] = debut;
                }
            }

            if (ajoute is not null && !agents.ContainsKey(ajoute))
            {
                agents[ajoute] = debut;
            }

            if (evenement == "SessionEnd")
            {
                agents.Clear();
            }

            var attendait = Vrai(precedent["awaiting"]);
            var listeChangee = !JsonNode.DeepEquals(agents, anciens);
            // Commandes de Claude en arrière-plan, lues dans son journal seulement quand une fin de tour en dépend.
            int? taches = null;
            int Taches() => taches ??= agent == "claude"
                ? TachesEnFond(Texte(charge["transcript_path"]), DateTimeOffset.FromUnixTimeMilliseconds((long)(debut * 1000)))
                : 0;
            var closes = agent == "claude" ? (JsonObject)Objet(precedent["closed"]).DeepClone() : [];
            string? etat;
            var attend = attendait;
            JsonObject contenu;
            void Clore()
            {
                if (agent == "claude")
                {
                    Attentes.Clore(closes, evenement, charge, debut);
                }
            }

            bool Cloture() => !JsonNode.DeepEquals(closes, Objet(precedent["closed"]));
            // Ordre des événements : celui de la conversation ne se compare qu'aux siens (« main_at »). Les hooks s'écrivent dans
            // le désordre ; l'outil d'un sous-agent, parti juste après, faisait écarter une fin de tour ou une question.
            var acteur = agent == "claude" ? Attentes.Acteur(charge) : "";
            var datePrincipale = Nombre(precedent["main_at"]);
            var enOrdre = acteur == Attentes.Conversation && datePrincipale > 0 && datePrincipale <= debut;
            // « last » : dernier événement noté. « at » est la date de ce que montre la touche, celle de la demande en attente.
            var dernier = Nombre(precedent["last"] ?? precedent["at"]);
            if (dernier > debut && !enOrdre)
            {
                // Une demande écrite après un événement plus récent compte encore (hooks en arrière-plan, dans le désordre),
                // sauf si sa réponse est déjà passée ; de même, la suite d'une demande l'efface.
                var tardif = evenement is "PreToolUse" or "PermissionRequest" or "Elicitation" or "PostToolUse" or "PostToolUseFailure"
                    ? EtatPour(evenement, charge, Attentes.Principal(precedent, attentes)) : null;
                if (agent == "claude" && precedent["state"] is not null && Texte(precedent["state"]) != "end"
                    && (evenement is "SubagentStop" or "PostToolBatch" or "ElicitationResult" || tardif == "run" || (Attentes.Demande(tardif) && !Attentes.Close(closes, evenement, charge, tardif!, debut))))
                {
                    Attentes.Suivre(attentes, evenement, charge, tardif, agents, debut, ancien: true);
                }

                var changees = !JsonNode.DeepEquals(attentes, Objet(precedent["pending"]));
                Clore();
                if ((!listeChangee && !changees && !Cloture()) || precedent["state"] is null)
                {
                    raison = "older_event";
                    return false; // un événement parti après celui-ci a déjà écrit
                }

                etat = null;
                contenu = new JsonObject { ["state"] = precedent["state"]!.DeepClone(), ["at"] = precedent["at"]!.DeepClone(), ["event"] = precedent["event"]?.DeepClone() };
                if (attendait && agents.Count == 0 && attentes.Count == 0 && Taches() == 0)
                {
                    // Seule exception : l'état plus récent n'était « en fond » que pour ces agents (le tour de Claude est
                    // fini, un nouveau tour aurait effacé « awaiting ») ; sans eux ni commande en arrière-plan, la fin
                    // attendue est atteinte.
                    contenu["state"] = "done";
                    contenu["event"] = evenement;
                    attend = false;
                }

                if (changees)
                {
                    var reste = Attentes.Premiere(attentes);
                    contenu["state"] = reste?.Etat ?? (attend ? "bg" : attendait ? "done" : "run");
                    contenu["at"] = reste?.At ?? Nombre(precedent["at"]);
                }

            }
            else
            {
                var reponse = "";
                etat = evenement == "SessionEnd" ? "end" : EtatPour(evenement, charge, Attentes.Principal(precedent, attentes), out reponse);
                if (evenement is "Stop" or "StopFailure" or "Interrupt" or "UserPromptSubmit" or "SessionEnd")
                {
                    attend = false; // le tour (re)part ou se termine : la fin attendue est décidée ici
                }

                if (agent == "claude" && evenement == "Stop" && etat == "done" && (agents.Count > 0 || Taches() > 0))
                {
                    // Fin de tour, mais des sous-agents ou des commandes en arrière-plan travaillent encore pour Claude :
                    // il ne réfléchit pas, il reprendra seul à leur fin (« en fond »).
                    etat = "bg";
                    attend = true;
                }
                else if (evenement == "SubagentStop" && attendait && agents.Count == 0)
                {
                    // Le dernier a fini : Claude reprend aussitôt pour lire son rapport ; la fin de ce tour-là sonnera.
                    // Une commande en arrière-plan encore en cours le garde « en fond ».
                    (etat, attend) = Taches() > 0 ? ("bg", true) : ("done", false);
                }

                double? depuis = null; // date de la demande que montre la touche
                if (agent == "claude")
                {
                    var avant = Objet(precedent["pending"]).Count;
                    Attentes.Suivre(attentes, evenement, charge, etat, agents, debut);
                    if (Attentes.Premiere(attentes) is { } premiere)
                    {
                        // La touche montre la demande la plus pressante, à la date où elle a été faite : déjà regardée, elle ne
                        // se rallume pas. La question d'une fin de tour garde son état, donc sa note.
                        if (evenement != "Stop" || etat != "wait")
                        {
                            etat = premiere.Etat == Texte(precedent["state"]) && premiere.At == Nombre(precedent["at"]) ? null : premiere.Etat;
                            depuis = premiere.At;
                        }
                    }
                    else if (avant > 0 && etat is null)
                    {
                        etat = attend ? "bg" : "run"; // la dernière demande est partie avec son sous-agent
                    }
                }

                Clore();
                var suiviChange = listeChangee || Cloture() || attend != attendait || !JsonNode.DeepEquals(attentes, Objet(precedent["pending"]));
                if (etat is null && (!suiviChange || precedent["state"] is null))
                {
                    return false;
                }

                contenu = etat is null
                    ? new JsonObject { ["state"] = precedent["state"]!.DeepClone(), ["at"] = precedent["at"]?.DeepClone(), ["event"] = precedent["event"]?.DeepClone() }
                    : new JsonObject { ["state"] = etat, ["at"] = depuis ?? Math.Max(debut, dernier), ["event"] = evenement };
                if (agent == "claude" && evenement == "Stop" && reponse.Length > 0)
                {
                    contenu["reply"] = reponse; // rattache le résumé de fin de tour de l'appli à ce tour-ci
                }
            }

            if (agents.Count > 0)
            {
                contenu["agents"] = agents;
            }

            if (agent == "claude")
            {
                contenu["last"] = Math.Max(debut, dernier);
                if (acteur == Attentes.Conversation || datePrincipale > 0)
                {
                    contenu["main_at"] = acteur == Attentes.Conversation ? Math.Max(debut, datePrincipale) : datePrincipale;
                }
            }

            if (attentes.Count > 0)
            {
                contenu["pending"] = attentes;
            }

            if (closes.Count > 0)
            {
                contenu["closed"] = closes;
            }

            if (etat is null && precedent["reply"] is { } gardee)
            {
                contenu["reply"] = gardee.DeepClone(); // même état, même tour : son résumé vaut toujours
            }

            if (attend)
            {
                contenu["awaiting"] = true;
            }

            var temporaire = Path.Combine(dossier, $"{session}.{Environment.ProcessId}.tmp");
            File.WriteAllText(temporaire, contenu.ToJsonString(), new UTF8Encoding(false));
            Loupedeck.TrinitePlugin.JournalHook.Remplacer(temporaire, fichier);
            raison = "state_written";
            // Le son suit la même activation et le même verrou que l'état, une seule fois par fin de tour.
            // Un PreInvocation/outil du tour suivant réarme naturellement le son. Ne jamais annoncer une annulation
            // ou un arrêt laissant des sous-agents travailler ; une question terminale garde sa note d'attention.
            return agent is "claude" or "antigravity" && evenement == "Stop" && brut.Length > 0 && etat is "done" or "wait"
                && Texte(charge["terminationReason"]) != "USER_CANCELED"
                && !(Texte(precedent["event"]) == "Stop" && Texte(precedent["state"]) is "done" or "wait");
        }
        finally
        {
            tenu.Dispose(); // rendu et supprimé
        }
    }
}
