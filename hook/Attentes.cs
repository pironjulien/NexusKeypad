// Ce que Claude attend de l'utilisateur, une entrée par demande : celles de la conversation (« main ») et celles de ses
// sous-agents, dont les événements portent le même session_id avec leur agent_id. Un seul état pour tous perdait
// l'alerte : l'outil suivant d'un sous-agent en arrière-plan remplaçait la question ou l'autorisation en attente par « au
// travail », et la touche cessait de clignoter alors que Claude attendait toujours (21/12). Une demande ne part donc
// qu'avec sa propre réponse, la fin de son lot d'outils ou de son demandeur, ou un nouveau tour.
//
// Champ « pending » de l'état : {"main|toolu_1": {"by": "main", "state": "wait", "at": …}, "a1|3F…": {"by": "a1", …}}.
// Champ « closed » : ce qui vient de recevoir sa réponse (dix secondes), pour une demande écrite après elle.
// Charges vérifiées sur le vrai moteur (Claude Code 2.1.354, 22/12) : PermissionRequest n'a pas de tool_use_id, un refus
// ne donne ni PostToolUse ni PostToolUseFailure mais PostToolBatch clôt le lot, Elicitation n'a pas d'agent_id.
namespace NexusKeypad.Hook;

using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

public static class Attentes
{
    public const string Conversation = "main";

    private const string Boite = "ask"; // question de la boîte de fin de tour : elle tient jusqu'au Stop
    private const string Formulaire = "mcp:"; // formulaire d'un serveur MCP : seul son résultat le ferme
    private const double DureeCloture = 10;

    // De la plus pressante à la moins pressante : celle que montre la touche quand plusieurs attendent.
    private static readonly string[] Etats = ["perm", "wait", "ask", "error", "limit"];

    public static bool Demande(string? etat) => etat is not null && Etats.Contains(etat);

    // Qui parle : le sous-agent de l'événement, sinon la conversation.
    public static string Acteur(JsonObject charge) =>
        Program.IdAgent(Program.Texte(charge["agent_id"])) is { Length: > 0 } id ? id : Conversation;

    // Demandeurs qui attendent encore l'utilisateur.
    public static HashSet<string> Demandeurs(JsonObject attentes) => [.. attentes.Select(a => Par(a.Value))];

    // L'état de la plus pressante, et la date de la plus récente, quel que soit son rang : elle dit si l'utilisateur a tout
    // regardé. À la date de la plus pressante, une question posée derrière une autorisation déjà vue restait muette.
    public static (string Etat, double At)? Premiere(JsonObject attentes)
    {
        foreach (var etat in Etats)
        {
            if (attentes.Any(a => Program.Texte(Program.Objet(a.Value)["state"]) == etat))
            {
                return (etat, attentes.Max(a => Program.Nombre(Program.Objet(a.Value)["at"])));
            }
        }

        return null;
    }

    // État de la seule conversation, pour les règles d'EtatPour qui regardent l'état d'avant (une question tient jusqu'au
    // Stop) : jamais celui d'un sous-agent.
    public static JsonObject Principal(JsonObject precedent, JsonObject attentes)
    {
        if (attentes.Count == 0 && Program.Objet(precedent["pending"]).Count == 0)
        {
            return precedent;
        }

        var seul = (JsonObject)precedent.DeepClone();
        var siennes = new JsonObject(attentes.Where(a => Par(a.Value) == Conversation && !Cle(a.Key).StartsWith(Formulaire, StringComparison.Ordinal)).Select(a => KeyValuePair.Create(a.Key, a.Value?.DeepClone())));
        seul["state"] = Premiere(siennes)?.Etat ?? "run";
        return seul;
    }

    // Plus aucun sous-agent ne vit, sans SubagentStop pour le dire : le bouton Arrêter les tue, et un Claude relancé après
    // une coupure n'a plus ceux d'avant. La fin de tour donne la liste du moteur (background_tasks) : vide de tout
    // sous-agent ou workflow, leurs demandes n'ont plus personne derrière elles et faisaient taire toutes les fins de tour.
    // Refuser une autorisation en arrêtant le tour (permission_denied) laisse vivre ceux d'arrière-plan.
    public static bool SousAgentsFinis(string evenement, JsonObject charge) => evenement switch
    {
        "Interrupt" => Program.Texte(charge["reason"]) == "stop",
        "Stop" or "StopFailure" => charge["background_tasks"] is JsonArray taches
            && taches.All(t => Program.Texte(Program.Objet(t)["type"]) is "shell" or "monitor"),
        _ => false,
    };

    // Retire toutes les demandes d'un demandeur (sous-agent fini ou arrêté).
    public static void Oublier(JsonObject attentes, string demandeur) => Retirer(attentes, (par, _, _) => par == demandeur);

    // Demandes en attente après un événement. etat : ce que l'événement dit de son demandeur. agents : sous-agents en
    // arrière-plan encore suivis, qui survivent à la fin du tour. ancien : parti avant l'état noté ; il ne touche alors que
    // les demandes de son demandeur, et n'efface jamais une demande partie après lui.
    public static void Suivre(JsonObject attentes, string evenement, JsonObject charge, string? etat, JsonObject agents,
        double debut, bool ancien = false)
    {
        var acteur = Acteur(charge);
        var question = Program.Texte(charge["tool_use_id"]);
        switch (evenement)
        {
            case "SessionEnd":
                attentes.Clear();
                return;
            case "UserPromptSubmit" or "Interrupt" or "Stop" or "StopFailure" when !ancien:
                // Le tour repart ou se termine : restent les demandes des sous-agents en arrière-plan.
                // Un formulaire MCP ne dit pas qui l'a ouvert : gardé tant qu'un sous-agent travaille.
                Retirer(attentes, (par, cle, _) => !agents.ContainsKey(par)
                    && (evenement == "Interrupt" || agents.Count == 0 || !cle.StartsWith(Formulaire, StringComparison.Ordinal)));
                if (Demande(etat))
                {
                    Noter(attentes, Conversation, "", etat!, debut);
                }

                return;
            case "SubagentStop":
                if (acteur != Conversation)
                {
                    Oublier(attentes, acteur);
                }

                return;
            case "PreToolUse" or "PostToolUse" or "PermissionRequest" or "Elicitation" when Demande(etat):
                // Plusieurs outils partent ensemble : chaque demande est tenue à part. Une question a son tool_use_id ; une
                // autorisation n'en donne pas, l'empreinte de l'appel en tient lieu.
                Noter(attentes, acteur, CleDemande(evenement, charge, etat!), etat!, debut);
                return;
            case "ElicitationResult":
                var formulaire = CleDemande("Elicitation", charge, "wait");
                Retirer(attentes, (_, cle, at) => cle == formulaire && at <= debut);
                return;
            case "PostToolBatch":
                // Tous les outils du lot ont leur réponse, refus compris (un refus ne donne pas toujours d'événement).
                Retirer(attentes, (par, cle, at) => par == acteur && at <= debut && cle != Boite
                    && (agents.Count == 0 || !cle.StartsWith(Formulaire, StringComparison.Ordinal)));
                return;
            case "PreToolUse" or "PostToolUse" or "PostToolUseFailure" when etat == "run":
                // La réponse de son outil efface sa demande ; un autre outil du même lot, non. La question d'une fin de tour ou
                // une erreur, sans appel, part dès que son demandeur reprend. Une autorisation notée sans agent_id mais dont
                // l'appel a tourné chez un sous-agent est donnée, elle aussi.
                var fini = evenement != "PreToolUse";
                var appel = fini ? Appel(charge) : "";
                var boite = Program.Outil(charge) == Program.Choix; // une autre boîte, sans question, remplace la première
                Retirer(attentes, (par, cle, at) => at <= debut && (par == acteur
                    ? cle.Length == 0 || (boite && cle == Boite) || (fini && (cle == question || cle == appel))
                    : fini && par == Conversation && cle == appel));
                return;
        }
    }

    // Ce que l'événement clôt : une demande partie avant lui mais écrite après (hooks en arrière-plan) a déjà sa réponse.
    public static void Clore(JsonObject closes, string evenement, JsonObject charge, double debut)
    {
        foreach (var cle in closes.Where(c => debut - Program.Nombre(c.Value) > DureeCloture).Select(c => c.Key).ToList())
        {
            closes.Remove(cle);
        }

        var acteur = Acteur(charge);
        string[] cles = evenement switch
        {
            "UserPromptSubmit" or "Interrupt" or "Stop" or "StopFailure" => [Conversation],
            "PostToolBatch" => [acteur],
            "SubagentStop" when acteur != Conversation => [acteur],
            "PostToolUse" or "PostToolUseFailure" => [acteur + "|" + Program.Texte(charge["tool_use_id"]), acteur + "|" + Appel(charge)],
            _ => [],
        };
        foreach (var cle in cles)
        {
            closes[cle] = Math.Max(debut, Program.Nombre(closes[cle]));
        }
    }

    public static bool Close(JsonObject closes, string evenement, JsonObject charge, string etat, double debut) =>
        Program.Nombre(closes[Acteur(charge)]) >= debut
        || Program.Nombre(closes[Acteur(charge) + "|" + CleDemande(evenement, charge, etat)]) >= debut;

    private static string CleDemande(string evenement, JsonObject charge, string etat) => evenement switch
    {
        "PermissionRequest" => Appel(charge),
        "Elicitation" => Formulaire + Program.Texte(charge["mcp_server_name"]),
        _ => etat == "ask" ? Boite : Program.Texte(charge["tool_use_id"]),
    };

    private static string Cle(string entree) => entree[(entree.IndexOf('|', StringComparison.Ordinal) + 1)..];

    private static string Par(JsonNode? demande) => Program.Texte(Program.Objet(demande)["by"]);

    private static void Retirer(JsonObject attentes, Func<string, string, double, bool> partie)
    {
        foreach (var (cle, demande) in attentes.ToList())
        {
            if (partie(Par(demande), Cle(cle), Program.Nombre(Program.Objet(demande)["at"])))
            {
                attentes.Remove(cle);
            }
        }
    }

    private static void Noter(JsonObject attentes, string par, string appel, string etat, double debut) =>
        attentes[par + "|" + appel] = new JsonObject { ["by"] = par, ["state"] = etat, ["at"] = debut };

    // Empreinte de l'appel (outil et paramètres) : jamais la commande ni le chemin dans le fichier d'état.
    private static string Appel(JsonObject charge) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
        Program.Texte(charge["tool_name"]) + "\n" + (charge["tool_input"]?.ToJsonString() ?? ""))))[..16];
}
